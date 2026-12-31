using System;
using System.Collections.Generic;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **M3：客户端出牌先不结算 —— 请求 → 房主定序 → 才入队**（`SYNC2-PLAN.md` §2 的 M3）。
    ///
    /// ── 现在是什么样 ───────────────────────────────────────────────
    /// 客户端点了牌就**当场入队、当场结算**，然后才把动作广播给房主。房主事后按
    /// `(LocalTimeMs, 座位, ordinal)` 重排一遍对账（`OrderBook` 只记账、不拦）。
    /// 结果就是"本地抢跑"：两件事可能在两台机器上以不同先后发生，日志里那句
    /// `本地抢跑：…的序号是 5，但此刻才轮到 #3` 就是这个。
    ///
    /// ── 改成什么样（计划书原话："发请求 → 房主确认 → 才 AddCommand"）─────
    /// <code>
    /// 客户端：点牌 → CommandCastCard 构造（牌离手、支付信息齐） → **拦在入队**
    ///              ↓ 这条动作带 ReqId 广播出去（走已有的顺序通道）
    /// 房主：　收到 → 定序 → 同一条动作带着序号回到客户端
    /// 客户端：收到"自己那条"回来 ⇒ 这时才 AddCommand 入队结算
    /// 兜底：　房主**已确认掉线**（`PeerHealth.Gone`）⇒ 本机按请求顺序接管这些未确认请求
    ///         （其余情况一律继续等：**不再有"等 1.5 秒就自己入队"**）
    /// </code>
    ///
    /// ── 为什么拦截点必须是"入队"而不是"构造" ──────────────────────
    /// `CommandCastCard..ctor` 里有副作用：把牌移出手牌（`ChangeCardPlace(card,3,-1)`）
    /// **然后自己调 `AddCommand`**。如果在构造前拦，牌还在手里，但构造之后要重建一遍支付信息；
    /// 而在入队处拦，命令对象**已经是完整的**，确认回来时把它原样塞进队列即可 —— 不重建、不重算。
    /// 也不会卡住命令队列：这条命令根本没进队列，别的命令照常跑。
    ///
    /// 急停：`DICE_COOP_REQCAST=0` → 完全回到"本地先执行 + 事后对账"的老行为。
    /// </summary>
    internal static class RequestCast
    {
        /// <summary>
        /// ★ 2026-10-22 12:2x：**默认开**，急停开关反过来了（`DICE_COOP_REQCAST=0` 才关）。
        ///
        /// 为什么现在敢默认开（三条都成立才改的）：
        /// 1. 22:33 那次"卡在 `OrderBook.ExecuteNewCommand` 解队 + `0xE0000001`
        ///    `mono_unity_class_has_failure`"与 M3 **无关** —— 关掉 M3（22:36 对照实验）
        ///    同样卡；真正病灶是商店 `welcomeDialogue.Random()` 的闭合泛型调用
        ///    （见 `StoreWelcomeFix.cs`，已根治）。
        /// 2. 当年担心的"在解队过程中重入入队"已经在代码里消除：`Commit` **不直接**
        ///    `AddCommand`，只把命令排进 `_toEnqueue`，下一帧由 `Tick` 在解队之外入队。
        /// 3. 2026-10-21 23:5x 用 `DICE_COOP_REQCAST=1` 在真机跑通（出牌、结算、回合闸门、
        ///    进战斗/出战斗）。用户 2026-10-22 12:1x 明确要求默认开。
        /// </summary>
        private static readonly bool Disabled =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_REQCAST"), "0", StringComparison.Ordinal);



        private sealed class Pending
        {
            public int ReqId;
            public object Command;
            public int CardId;
            public int HandIndex;
            public double At;          // CoopClock.Seconds：只用于日志/提示，不再决定"要不要入队"
            public bool Hinted;        // 是否已经提示过一次"房主静默很久了"
        }

        private static readonly Dictionary<int, Pending> _pend = new Dictionary<int, Pending>();
        private static int _nextId;

        private static int _deferred;      // 被拦下来等确认的次数
        private static int _committed;     // 房主确认后入队的次数
        private static int _takenOver;     // 房主确认掉线后本机接管的次数
        private static int _orphan;        // 收到确认但找不到待定条目（重复确认等）

        internal static bool Enabled => !Disabled;

        /// <summary>还没等到房主确认的请求数（`OrderBook.StuckProbe` 诊断用）。</summary>
        internal static int PendingCount { get { return _pend.Count; } }

        /// <summary>
        /// 客户端：把这条出牌从"立即入队"拦下来。
        /// 返回 true = 已拦下（调用方应 `return false`，不要入队）。
        /// </summary>
        internal static bool Defer(CoopRuntime rt, object command, CommandPlayAction action)
        {
            if (Disabled || rt == null || action == null) return false;
            ResolutionTrace.NoteRequest("defer", action, rt.IsHost);
            if (rt.IsHost) return false;                 // 房主是权威：自己那条不排队
            if (CommandSync.ApplyingRemote) return false; // 远端重建/放行中：不是玩家这一下
            if (action.Private) return false;             // 只动自己的手牌/骰子：不进通道

            try
            {
                int id = ++_nextId;
                action.ReqId = id;
                _pend[id] = new Pending
                {
                    ReqId = id,
                    Command = command,
                    CardId = action.CardId,
                    HandIndex = action.HandIndex,
                    At = CoopClock.Seconds,
                };
                _deferred++;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][请求] 客户端出牌先不入队：请求 #" + id + "（卡" + action.CardId +
                    " 手牌#" + action.HandIndex + "）→ 等房主定序");
                return true;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][请求] 拦住出牌时出错，放行为本地先执行：" + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 客户端收到了"自己那条"动作（房主已经给它定了序）⇒ 现在才真正入队结算。
        /// 返回 true = 已处理（调用方不要再走重放/重建那条路）。
        /// </summary>
        internal static bool Commit(CommandPlayAction play)
        {
            if (Disabled || play == null || play.ReqId <= 0) return false;
            ResolutionTrace.NoteRequest("commit", play, false);

            Pending p;
            if (!_pend.TryGetValue(play.ReqId, out p))
            {
                // 本机已经接管先入队了（房主掉线那条路），这条后来的确认忽略即可
                _orphan++;
                return true;
            }

            _pend.Remove(play.ReqId);
            _committed++;
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][请求] 房主定序回来（请求 #" + play.ReqId + "，卡" + p.CardId + "）→ 入队结算");

            // ★ 2026-10-21 22:3x：**不要在这里直接 `AddCommand`**。
            //   这条确认是在 `ApplyRemote`（正处在"解队 / 顺序泵"的过程中）里回调进来的，
            //   在这里同步入队 = **在解队过程中重入入队**，队列的忙标志一卡就是永久卡死
            //   （客户机 22:33 进商店后卡在 `OrderBook.ExecuteNewCommand` 上就是这个形状）。
            //   所以只把命令排进我们自己的待入队表，下一帧由 `Tick` 在**解队之外**的时机入队。
            _toEnqueue.Add(p.Command);
            return true;
        }

        /// <summary>等待下一帧入队的命令（见 `Commit` 的注释：避免在解队过程中重入入队）。</summary>
        private static readonly List<object> _toEnqueue = new List<object>();

        /// <summary>
        /// 0.4.6.34：提交被门控拒绝（断链/身份不自洽/重对齐中）→ 撤销本次 pending。
        /// 注意：游戏侧的“把已离手的卡牌退回手牌”需要游戏具体 API，当前只撤销请求锁；
        /// 调用方已阻止 AddCommand 入队，并向玩家显示 Banner。
        /// </summary>
        internal static void AbortRejected(CommandPlayAction play)
        {
            if (play == null || play.ReqId <= 0) return;
            if (_pend.Remove(play.ReqId))
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][请求] 提交被拒 → 撤销请求 #" + play.ReqId + "（卡" + play.CardId +
                    "；退牌 UI 处理待补游戏 API）");
            }
        }

        /// <summary>
        /// 每帧：先把"已确认待入队"的命令塞进队列；再处理房主掉线接管。
        ///
        /// ★ 原「等 1.5 秒没确认就本地先入队」已删除（`docs\DESIGN-AUDIT-20261022.md` §2.5 E-1）。
        ///   那条兜底把"统一顺序"的理由亲手撤销了：本地先入队之后，房主定序的权威动作回来时
        ///   会被 `CommandSync.cs` 的 `OrderBook.HasPendingReplica` 判成"已入队"而丢弃
        ///   ⇒ 顺序**永久**错位。现在的取舍是"卡牌延迟"而不是"卡牌被吞/错序"。
        /// </summary>
        internal static void Tick()
        {
            if (Disabled) return;

            // ① 已确认的：在解队之外的时机入队（避免重入，见 `Commit` 的注释）
            if (_toEnqueue.Count > 0)
            {
                var batch = _toEnqueue.ToArray();
                _toEnqueue.Clear();
                for (int i = 0; i < batch.Length; i++) Enqueue(batch[i], "房主确认");
            }

            if (_pend.Count == 0) return;

            // ② 纯提示：房主静默太久 → 告诉玩家"在等房主确认"。不改变流程。
            HintSuspect();

            // ④ 房主**已确认掉线** → 本机是唯一的权威幸存者，按请求顺序接管这些未确认请求。
            //    这是唯一正当的"代执行"场景（房主不会再来给它们定序了）。
            if (!PeerHealth.Gone(PeerId.Host)) return;

            // ★ 2026-10-26（三人自检 AUDIT-3P 第 3 条）：接任要**排他**。
            //   以前房主一掉，每个客机都把自己那份未确认请求按**本机的** ReqId 排好入队。
            //   3 人房剩 B、C 两个客机时，B 的机器按 (B1,B2) 入队、C 的机器按 (C1) 入队 ——
            //   两台机器排出来的全局顺序不一样，状态从这一步起永久分叉。
            //   现在的规则：只有"房间名单里座位号最小的幸存者"接任，其余人继续等。
            //   座位号是确定值，两台机器算出来是同一个接任者，不需要额外协商。
            // ★ 只在**网状**（Steam 大厅，客人之间也通）下排他。
            //   星形（局域网 IP 直连）下客人之间本来就不通，房主一掉每个幸存者都是孤岛,
            //   各自入队不会造成"两端顺序分叉"（对面收不到）；那种情况若也排他，
            //   反而让座位号大的那个人手里的牌永远卡在"举着不打"的状态。
            bool mesh = false;
            try
            {
                var tr = DiceCoopPlugin.Runtime?.Session?.Transport;
                mesh = tr != null && tr.IsMesh;
            }
            catch { }

            string higherPriority;
            if (mesh && LowerSurvivorExists(out higherPriority))
            {
                if (!_takeoverWaitLogged)
                {
                    _takeoverWaitLogged = true;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][请求] 房主已掉线，但 " + higherPriority + " 座位号更小、由它接任 → 本机不接管，继续等");
                }
                return;
            }

            var takeover = new List<Pending>(_pend.Values);
            _pend.Clear();
            if (takeover.Count == 0) return;
            takeover.Sort((a, b) => a.ReqId.CompareTo(b.ReqId));   // 本地顺序 = 请求号顺序

            _takenOver += takeover.Count;
            DiceCoopPlugin.Log?.LogWarning(
                "[Coop] ⚠ 房主已掉线，本机接管 " + takeover.Count + " 条未确认请求（按请求号顺序入队）");
            for (int i = 0; i < takeover.Count; i++)
                Enqueue(takeover[i].Command, "房主掉线接管 #" + takeover[i].ReqId);
        }

        private static bool _takeoverWaitLogged;

        /// <summary>
        /// 房主掉线后，本机是不是应该把"接任"让给座位号更小的幸存者（见 `Tick` 第 ④ 段）。
        /// 判据只用**房间名单 + 已确认掉线**（`PeerHealth.Gone`），没有超时、没有猜测。
        /// 名单读不到时返回 false（没人比我更有资格 → 本机接任，维持旧行为）。
        /// </summary>
        private static bool LowerSurvivorExists(out string who)
        {
            who = "";
            try
            {
                var roster = DiceCoopPlugin.Runtime?.Roster;
                if (roster == null) return false;
                int me = DiceCoopPlugin.LocalPeerIndex;
                for (int i = 0; i < roster.Count; i++)
                {
                    int seat = roster[i];
                    if (seat <= 0 || seat >= me) continue;          // 只比"座位号比我小"的
                    if (PeerHealth.Gone(new PeerId(seat))) continue; // 他也掉了 → 不算
                    who = "P" + seat;
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 房主静默超阈值时的**纯提示**：让玩家知道"在等什么"，不改变任何流程。
        /// 用 `PeerHealth.Suspect`（可疑），**绝不**用它放行。
        /// </summary>
        private static void HintSuspect()
        {
            try
            {
                if (!PeerHealth.Suspect(PeerId.Host)) return;
                double silent = PeerHealth.SilentFor(PeerId.Host);
                string how = double.IsPositiveInfinity(silent) ? "很久" : ((int)silent) + " 秒";
                foreach (var kv in _pend)
                {
                    var p = kv.Value;
                    if (p.Hinted) continue;
                    p.Hinted = true;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][请求] 请求 #" + p.ReqId + "（卡" + p.CardId + "）还在等房主确认；房主已静默 "
                        + how + "（可疑，但**未确认**掉线 → 继续等，不再本地先入队）");
                }
            }
            catch { }
        }



        private static void Enqueue(object command, string why)
        {
            try
            {
                if (command == null) return;

                var inst = StaticReferences.CommandHandlerInstance?.Invoke();
                if (inst == null || StaticReferences.AddCommand == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][请求] 拿不到命令队列，无法入队（" + why + "）");
                    return;
                }

                // 入队时要让我们的 AddCommand 前缀**放行**，否则又被自己拦一次。
                bool prev = CommandSync.ApplyingRemote;
                CommandSync.ApplyingRemote = true;
                try
                {
                    StaticReferences.AddCommand.Invoke(inst, new object[] { command, true });
                }
                finally { CommandSync.ApplyingRemote = prev; }

                DiceCoopPlugin.Log?.LogInfo("[Coop][请求] 已入队（" + why + "）：" + command.GetType().Name);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][请求] 入队失败（" + why + "）：" + e.Message);
            }
        }

        internal static string Summary()
        {
            return "[Coop][请求] 出牌请求：拦下 " + _deferred + " 条，房主确认后入队 " + _committed +
                   "，房主掉线接管 " + _takenOver + "，多余确认 " + _orphan;
        }

        internal static void Reset()
        {
            _pend.Clear();
            _nextId = 0;
            _deferred = _committed = _takenOver = _orphan = 0;
        }
    }
}
