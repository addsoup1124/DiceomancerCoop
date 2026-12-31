using System;
using System.Collections.Generic;
using System.Reflection;
using Diceomancer.Coop;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>回合准备状态：每个同场座位一个（给 <see cref="TurnReadyUi"/> 画图标用）。</summary>
    internal struct TurnReadySeat
    {
        public int Seat;
        public bool Ready;      // 我已准备结束
        public bool Offline;    // 心跳断了（视为已准备，图标灰色）
        public bool Me;
    }

    /// <summary>
    /// 结束回合的多人闸门 + 可取消的「准备结束」（用户 m11605：联机的回合结束多人判定一点没落实）。
    ///
    /// ## 语义（验收标准）
    ///   · 点「结束回合」= 只表态「我这边结束了」，**不结算**，广播给同场所有人；
    ///   · 同一场战斗里**所有活着的座位**都表态了，每端才各自在自己这边结算一次；
    ///   · 有人还没点 → 拦住，并且在屏幕上画出「等谁」（<see cref="TurnReadyUi"/> + <see cref="Banner"/>）；
    ///   · 全员齐之前再点一次 = 撤回「已结束」（也广播）；
    ///   · 只有我一个人在这一场战斗 → 直接放行，一帧都不多等；
    ///   · **不再有"等 N 秒就放行"。** 只有 `PeerHealth.Gone`（**事件**确认掉线）的座位
    ///     才由房主代其表态；其余一律继续等（宁可卡住并打日志，也不偷偷结算两次）。
    ///
    /// ## 挂点依据（IL 实录，randscan.exe build\acs.dll --il）
    ///   按钮真正的 onClick 目标（level2 场景里序列化的字符串）＝
    ///     `Combat.BattleWorld.BattleManager::SendEndTurnCommand()`
    ///       → `newobj Command.CommandEndTurn::.ctor`（构造即入队）
    ///       → `CommandEndTurn.Execute`（async）→ `SubCommandChangeUI(0)`
    ///       → `BattleManager::PlayerEndTurnMainPhase()`
    ///           ldc.i4.1 / ldsfld CharacterPlayer::Instance
    ///           → `newobj Command.CommandEndBattlePhase(BattlePhase.Main, Character)`（构造即入队）
    ///   枚举 `Combat.BattleWorld.BattlePhase { Upkeep=0, Main=1, End=2, CleanUp=3 }`
    ///
    /// ⚠ 上一版为什么"一个人点就结算了"（本次修复的核心）：
    /// ① 闸门只挂在 `CommandEndBattlePhase` 的**构造函数**上 —— 那是链路的**最后一步**，
    ///    而 `SyncPolicy` 把 `CommandEndTurn` 设成"同步"，于是 A 点一下，B 的命令队列里
    ///    也被重放了一个 `CommandEndTurn`，两边的 `PlayerEndTurnMainPhase()` 都会跑 → 一人点、两边结算；
    /// ② `_player` 是在 `Install()` 时**读一次** `CharacterPlayer.Instance` 存进静态字段的，
    ///    而插件在进程启动（主菜单）时就加载了 —— 那时角色还不存在，字段是 null →
    ///    `IsPlayerMainEnd()` 永远返回 false → 闸门**静默放行**，日志里连一行都没打。
    /// 现在：把闸门提到**意图入口**（`SendEndTurnCommand`），角色实例每次实时解析，
    /// 并且 `CommandEndTurn` 不再镜像（每端必须自己点自己的）。
    /// </summary>
    internal static class TurnGate
    {
        private static bool _failed;

        private static Type _cmdType;
        private static Type _battleMgrType;
        private static Type _playerType;
        private static ConstructorInfo _ctor;
        private static MethodInfo _sendEndTurn;      // BattleManager::SendEndTurnCommand()
        private static MethodInfo _playerEndTurn;    // BattleManager::PlayerEndTurnMainPhase()
        private static MethodInfo _getTurnCount;     // BattleManager::GetTurnCount()
        private static MethodInfo _battleMgrInstance;
        private static FieldInfo _playerInstanceField;
        private static int _mainPhase = 1;           // BattlePhase.Main

        /// <summary>已经说"我结束了"的座位号（含自己）。</summary>
        private static readonly HashSet<int> Ready = new HashSet<int>();
        /// <summary>心跳断了、被当成"已准备"的座位（UI 画灰色）。</summary>
        private static readonly HashSet<int> Offline = new HashSet<int>();

        private static bool _blocked;
        private static double _blockedAt;
        private static bool _warned;

        // ── 「这一回合已经放行过一次」的记账 ──
        // 放行之后，原生链路还会在**后面的帧**里走到 PlayerEndTurnMainPhase / 构造函数，
        // 那两次必须放行，否则我们把自己刚放行的结算又拦住了（之前 Replay 用一次性 bool 的坑）。
        //
        // ★ 2026-10-22（WP4）：**只认回合号，不再有 10 秒 / 30 秒时间窗。**
        //   旧的时间窗在异常路径上（读不到回合号 / 结算没真的推进回合）会让**同一个回合被
        //   反复放行**——那是"拿时间当正确性判据"，E 类病灶
        //   （`docs\DESIGN-AUDIT-20261022.md` §2.5 E-2）。
        private static int _releasedTurn = int.MinValue;
        /// <summary>本端是否已经放行过（回合号读不到时，这是唯一还能依赖的记账）。</summary>
        private static bool _hasReleased;

        // ── F5：同一帧只算一次「该等谁」 ──────────────────────────────
        //    SeatsToWaitFor() 名义上是"读"，内部却会 `Offline.Clear()` / `Offline.Add()`
        //    并且往 `Ready` 里写（"倒下的人算已表态"）。而它过去被 `TurnReadyUi` 每帧经
        //    `Snapshot()` 调用 —— **界面帧率因此参与了闸门状态推进**，两个人的机器帧率不同，
        //    同一时刻算出来的名单就可能不同。现在改成：每帧只算一次、结果缓存，
        //    并且由 `Tick()` 在确定的位置先算，界面再来读就只是读缓存。
        private static List<int> _seatsCache;
        private static string _seatsWhy = "";
        private static int _seatsFrame = -1;



        /// <summary>正在由我们自己放行（同步 invoke 期间），不要再拦。</summary>
        private static bool _releasing;

        // ── 倒下时"这一端到底有没有真的结算"的看门狗 ──
        // 放行之后命令要是没进队列（守卫早退 / 队列被前面一条卡住），本端的怪就永远不动。
        // 所以记下"放行时是哪一回合"，超过 DownNudgeSeconds 还没推进就再推一次。
        // ★ 这两个数**只决定"要不要再推一次已经放行过的回合"**，不参与"要不要放行"的判定
        //   （补救用，不是正确性判据）。
        private static int _downReleasedTurn = int.MinValue;
        private static double _downReleasedAt;
        private static double _downNudgedAt;
        private const double DownNudgeSeconds = 6.0;
        private const double DownNudgeGap = 5.0;

        // ★ 原「等 60 秒 → 房主强制结算」的 60 秒常量已删除 —— 那是一条拿时间当判据的
        //   放行路径。现在：只有 `PeerHealth.Gone` 的座位才由房主代其表态。

        /// <summary>等这么久还没齐，就在屏幕上提示一句「还在等谁」。**仅提示，不改变流程。**</summary>
        private const double WarnSeconds = 20.0;

        private static int Me => DiceCoopPlugin.LocalPeerIndex;

        /// <summary>闸门正在拦着我（等别人）。</summary>
        internal static bool Waiting => _blocked;

        /// <summary>`CharacterPlayer.Instance` —— **每次实时读**，不缓存（见类注释 ⚠②）。</summary>
        private static object PlayerInstance()
        {
            try
            {
                if (_playerInstanceField == null) return null;
                return _playerInstanceField.GetValue(null);
            }
            catch { return null; }
        }

        private static object BattleManagerInstance()
        {
            try { return _battleMgrInstance?.Invoke(null, null); } catch { return null; }
        }

        /// <summary>
        /// 当前回合号（`BattleManager.GetTurnCount`）。读不到返回 <see cref="int.MinValue"/>。
        ///
        /// 公开给 <see cref="Broadcast"/> 填 `TurnReadyAction.Turn` 用（用户 m00401：
        /// 「联机多人回合结束的判定又消失了」—— 上一回合迟到的 ready 包会把对方记成已表态）。
        /// </summary>
        internal static int CurrentTurn()
        {
            try
            {
                var bm = BattleManagerInstance();
                if (bm == null || _getTurnCount == null) return int.MinValue;
                return Convert.ToInt32(_getTurnCount.Invoke(bm, null));
            }
            catch { return int.MinValue; }
        }

        internal static void Resolve()
        {
            if (_failed) return;
            try
            {
                var asm = StaticReferences.GameAssembly();

                var phaseType = asm.GetType("Combat.BattleWorld.BattlePhase");
                if (phaseType != null && Enum.IsDefined(phaseType, "Main"))
                    _mainPhase = (int)Enum.Parse(phaseType, "Main");

                _playerType = asm.GetType("Combat.CharacterPlayer");
                _playerInstanceField = _playerType?.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                _battleMgrType = asm.GetType("Combat.BattleWorld.BattleManager");
                if (_battleMgrType == null) throw new Exception("没找到 BattleManager");
                _battleMgrInstance = _battleMgrType.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetGetMethod()
                    ?? _battleMgrType.GetMethod("get_Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _sendEndTurn = _battleMgrType.GetMethod("SendEndTurnCommand",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _playerEndTurn = _battleMgrType.GetMethod("PlayerEndTurnMainPhase",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _getTurnCount = _battleMgrType.GetMethod("GetTurnCount",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                _cmdType = asm.GetType("Command.CommandEndBattlePhase");
                if (_cmdType == null) throw new Exception("没找到 CommandEndBattlePhase");

                foreach (var c in _cmdType.GetConstructors())
                {
                    var ps = c.GetParameters();
                    if (ps.Length == 2) { _ctor = c; break; }
                }
                if (_ctor == null) throw new Exception("CommandEndBattlePhase 没有 2 参构造");

                if (_sendEndTurn == null)
                    DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 没找到 SendEndTurnCommand，只能用 PlayerEndTurnMainPhase 兜底");

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop] ✔ 回合闸门：已就绪（SendEndTurnCommand=" + (_sendEndTurn != null ? "有" : "无") +
                    "，PlayerEndTurnMainPhase=" + (_playerEndTurn != null ? "有" : "无") +
                    "，构造函数=有；全员「准备结束」才结算，可取消）");
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 回合闸门不可用：" + ex.Message);
            }
        }

        internal static void Install(Harmony harmony)
        {
            Resolve();
            if (_failed) return;

            int ok = 0;
            ok += Patch(harmony, _sendEndTurn, nameof(SendEndTurnPrefix), "SendEndTurnCommand");
            ok += Patch(harmony, _playerEndTurn, nameof(PlayerEndTurnPrefix), "PlayerEndTurnMainPhase");
            ok += Patch(harmony, _ctor, nameof(CtorPrefix), "CommandEndBattlePhase..ctor");

            DiceCoopPlugin.Log?.LogInfo("[Coop][回合] 闸门挂钩数：" + ok + " / 3");
        }

        private static int Patch(Harmony harmony, MethodBase target, string prefixName, string label)
        {
            if (target == null) return 0;
            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(
                    typeof(TurnGate).GetMethod(prefixName,
                        BindingFlags.Static | BindingFlags.NonPublic)));
                return 1;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 挂钩 " + label + " 失败：" + ex.Message);
                return 0;
            }
        }

        // ────────────────────────── 三个入口 ──────────────────────────

        /// <summary>玩家点了「结束回合」（原生按钮的真实入口）。返回 false = 命令根本不构造。</summary>
        private static bool SendEndTurnPrefix()
        {
            try { return Gate("点击"); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 闸门出错，放行：" + ex.Message);
                return true;
            }
        }

        /// <summary>兜底：别的地方（或我们自己的放行链）走到这里也要过一遍闸门。</summary>
        private static bool PlayerEndTurnPrefix()
        {
            try { return Gate("主阶段结束"); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 闸门出错，放行：" + ex.Message);
                return true;
            }
        }

        /// <summary>最后一道保险：`new CommandEndBattlePhase(Main, CharacterPlayer.Instance)`。</summary>
        private static bool CtorPrefix(object[] __args)
        {
            try
            {
                if (!IsPlayerMainEnd(__args)) return true;   // 只管"玩家自己结束主阶段"
                return Gate("构造");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 闸门出错，放行：" + ex.Message);
                return true;
            }
        }

        // ────────────────────────── 闸门本体 ──────────────────────────

        /// <summary>返回 false 表示**拦下**（这一端先不结算）。</summary>
        private static bool Gate(string via)
        {
            if (_releasing) return true;                       // 我们自己正在放行
            if (CommandSync.ApplyingRemote) return true;       // 重放/重建的放行

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return true;
            if (rt.RosterCount <= 1) { Trace(via, "单人房间：直接结算"); return true; }

            if (AlreadyReleased()) { Trace(via, "本回合已放行过（原生链路续行）"); return true; }

            var seats = SeatsToWaitFor(out string why);
            if (seats.Count <= 1) { Trace(via, "放行 —— " + why); return true; }

            var vote = TurnGateDecision.Vote(Me, seats, Ready, false, out var missing);

            switch (vote)
            {
                // 已经表态过 → 这次点击 = 撤回（用户要求可取消）
                case TurnGateVote.Cancel:
                    Ready.Remove(Me);
                    Broadcast(Me, false, false);
                    _blocked = true;
                    _blockedAt = CoopClock.Seconds;
                    _warned = false;
                    Note("撤回「已结束」（" + Ready.Count + "/" + seats.Count + "，还差 " + Seats(missing) + "）");
                    Banner.Show("已撤回结束回合 · 还差 " + Seats(missing), 2.5f);
                    return false;

                // 我点完了，还有人没点 → 拦住，并说清楚在等谁
                case TurnGateVote.Waiting:
                    Ready.Add(Me);
                    Broadcast(Me, true, false);
                    _blocked = true;
                    _blockedAt = CoopClock.Seconds;
                    _warned = false;
                    Note("已结束（" + Ready.Count + "/" + seats.Count + "，等 " + Seats(missing) + "）");
                    Banner.Show("等 " + Seats(missing) + " 结束回合（" + Ready.Count + "/" + seats.Count + "）", 3f);
                    return false;

                // 我这一票凑齐了 → 本次点击直接结算
                case TurnGateVote.AllReady:
                    Ready.Add(Me);
                    Broadcast(Me, true, false);
                    Note("全员已结束（" + Seats(seats) + "）→ 本端结算本回合");
                    Release("点击凑齐");
                    // Release 已经调用 SendEndTurnCommand 推进了本回合；
                    // 当前这次调用必须拦下，否则同一次点击会再构造一遍 CommandEndTurn /
                    // CommandEndBattlePhase，客机会多进一个回合、多抽一次牌。
                    return false;

                default:
                    Trace(via, "放行 —— " + why);
                    return true;
            }
        }

        /// <summary>
        /// 这一回合是不是已经放行过。**只认回合号，不看秒数。**
        ///
        /// 回合号变了 → 一定是新回合，重新按闸门算；
        /// 回合号一样 → 已放行过（原生链路续行，直接放过去，但不再二次 Release）；
        /// 回合号读不到 → 维持"本回合已放行"，**绝不用秒数再放一次**
        ///   （旧实现在这里用 10 秒 / 30 秒窗口放行，是同一回合双结算的来源）。
        /// </summary>
        private static bool AlreadyReleased()
        {
            if (!_hasReleased) return false;

            int turn = CurrentTurn();
            if (turn == int.MinValue) return true;    // 读不到回合号：维持"已放行"，不放行第二次
            return turn == _releasedTurn;
        }



        private static void MarkReleased()
        {
            _hasReleased = true;
            _releasedTurn = CurrentTurn();
        }

        /// <summary>
        /// 本端真正结算这一回合。**幂等**：同一回合只放行一次（用户要求"不要重复触发"）。
        ///
        /// 为什么是"每端各结自己的"而不是"房主代所有人"：
        /// 两个人的战斗是两份**独立模拟**（各有一份 BattleManager / 敌人），房主的
        /// `CommandEndBattlePhase` 不会推进客人那边；而 `CommandEndBattlePhase` 本来
        /// 就不走命令镜像（`SyncPolicy` 设为不同步）。所以正确做法是：
        /// 房主只做**汇总判定**（全员齐 / 已确认掉线的座位代其表态），每端收到"齐了"之后在自己这边结算一次。
        /// </summary>
        private static void Release(string why)
        {
            if (AlreadyReleased()) return;
            MarkReleased();

            if (MeDown())
            {
                _downReleasedTurn = CurrentTurn();
                _downReleasedAt = CoopClock.Seconds;
                _downNudgedAt = 0.0;
            }

            Ready.Clear();
            Offline.Clear();
            _blocked = false;
            _warned = false;

            try { DiceBudget.OnNewPlayerTurn(); } catch { }

            DiceCoopPlugin.Log?.LogInfo("[Coop][回合] ★ 本端结算本回合（" + why + "）");

            if (_releasing) return;
            _releasing = true;
            try
            {
                var bm = BattleManagerInstance();
                if (bm == null) { DiceCoopPlugin.Log?.LogWarning("[Coop][回合] BattleManager 不在，结算跳过"); return; }

                // 放行时顺手压住命令镜像：这一条 CommandEndTurn 只属于我这一端。
                bool prev = CommandSync.ApplyingRemote;
                CommandSync.ApplyingRemote = true;
                try
                {
                    // ★ 用户 m04810／m04814：倒下之后本端画面不动了。
                    //
                    //   IL 实录 `BattleManager::SendEndTurnCommand`：
                    //     IL_0001 ldsfld PlayerCommandHandler::Instance
                    //     IL_0006 callvirt GetIsCommandBusy  → IL_000B brfalse / IL_000D **ret**
                    //     IL_000E ldsfld UIManager::Instance
                    //     IL_0013 callvirt GetUIShowingMenuState → IL_0018 brfalse / IL_001A **ret**
                    //     IL_001B newobj CommandEndTurn
                    //   两个静默早退。倒下的人正处在"观战/篝火界面 + 命令链收尾"状态，
                    //   这两道守卫极容易命中 ⇒ 我们记了"已放行"，但一条命令都没发出去，
                    //   于是本端的怪永远不出手、画面定格。
                    //
                    //   而 `PlayerEndTurnMainPhase` 没有任何守卫：
                    //     IL_0001 ldc.i4.1 / IL_0002 ldsfld CharacterPlayer::Instance / IL_0007 newobj CommandEndBattlePhase
                    //   所以倒下时改走这条路（构造即入队，和原生点按钮等价）。
                    bool down = MeDown();
                    if (down && _playerEndTurn != null)
                    {
                        _playerEndTurn.Invoke(bm, null);
                        DiceCoopPlugin.Log?.LogInfo("[Coop][回合] 我已倒下：绕过 SendEndTurnCommand 的两道守卫，"
                            + "直接用 PlayerEndTurnMainPhase 结算本端（观战画面才会继续）");
                    }
                    else if (_sendEndTurn != null) _sendEndTurn.Invoke(bm, null);
                    else _playerEndTurn?.Invoke(bm, null);
                }
                finally { CommandSync.ApplyingRemote = prev; }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 结算本回合失败，改走 PlayerEndTurnMainPhase：" + ex.Message);
                try { _playerEndTurn?.Invoke(BattleManagerInstance(), null); } catch { }
            }
            finally { _releasing = false; }
        }

        /// <summary>
        /// 「我这场战斗里还有谁」——闸门的判据。
        ///
        /// 判据（用户 m11061 第 1、5 条）：**同一节点 / 同一场战斗的所有活着的座位都要等**。
        ///   · 同一节点即同一场战斗（`NodeIndex == 我的节点` 或 `BattleId == 我的节点`），
        ///     不再要求对方 `InBattle == 1` —— 上一版就在这儿退化成"单人"然后静默放行；
        ///   · 已倒下（`Down == 1`）的人不会点，当成已表态；
        ///   · 心跳断了的人当成已表态（画灰色「离线」），不会把全队卡死。
        /// </summary>
        /// <summary>
        /// 带每帧缓存的入口：同一帧内多次调用只真正算一次，结果完全一致。
        /// **这是我们唯一的计算点**（副作用也只在这里发生一次）。
        /// </summary>
        private static List<int> SeatsToWaitFor(out string why)
        {
            if (_seatsCache != null && _seatsFrame == Time.frameCount)
            {
                why = _seatsWhy;
                return _seatsCache;
            }
            var list = new List<int>();
            var offline = new List<int>();
            var markReady = new List<int>();
            why = ComputeSeatsToWaitFor(list, offline, markReady);

            // ★ 2026-10-23（F5 余项）：**写副作用只在这里发生，每帧一次。**
            //   之前这几个写动作藏在 ComputeSeatsToWaitFor 里面，而那个方法会被
            //   Snapshot() 经 TurnReadyUi 每帧调用 —— 名义上的"读"在改状态。
            //   现在计算是纯的，写是显式的、集中的、时机固定的。
            Offline.Clear();
            for (int i = 0; i < offline.Count; i++) Offline.Add(offline[i]);
            for (int i = 0; i < markReady.Count; i++) Ready.Add(markReady[i]);

            _seatsCache = list;
            _seatsWhy = why;
            _seatsFrame = Time.frameCount;
            return list;
        }

        /// <summary>
        /// 把按帧的座位缓存作废。**只因"某人的倒下状态刚变过"而调用**（用户 m00001）。
        ///
        /// 正常情况下缓存活到本帧结束就自然重算了；但「倒下」是一个**事件**，
        /// 同一帧里先算出来的旧名单会让这一席白白多等一整帧。这里是那种"宁可多算一次"的地方。
        /// 注意：这**不是**超时判据 —— 时间从不参与对错，只是缓存的生命周期。
        /// </summary>
        internal static void InvalidateSeatCache()
        {
            _seatsCache = null;
            _seatsWhy = "";
            _seatsFrame = -1;
        }

        /// <summary>
        /// **纯函数：只算，不碰任何静态状态。**
        /// 结果通过 <paramref name="list"/>（要等的人）、<paramref name="offline"/>（不在同场的人）、
        /// <paramref name="markReady"/>（该算作"已表态"的人）带出去，由
        /// <see cref="SeatsToWaitFor"/> 统一落账。
        /// </summary>
        private static string ComputeSeatsToWaitFor(List<int> list, List<int> offline, List<int> markReady)
        {
            string why;
            var notes = new List<string>();

            int myNode = -1;
            try { myNode = PresenceSync.LocalNodeIndex(); } catch { }
            bool meInBattle = false;
            try
            {
                meInBattle = EnemySync.AnyEnemy;
            }
            catch { }

            // ★ 2026-10-21 19:2x（M2）：**这里原来还有一条判据**
            //   `if (meInBattle && !living) { why = "场上只剩尸体，按打完处理"; return list; }`
            //   它是错的，而且错得很隐蔽：`living` 来自 `EnemySync.AnyLivingEnemy`，
            //   而"敌人还活着"和"回合要不要等队友"**是两件事**（用户 19:0x 明确指出）。
            //   后果：只要怪血被同步成 0（哪怕还没走死亡流程），这条就会返回空表 = 谁都不等，
            //   回合验证于是被静默放行 —— 表现就是"多人回合验证没生效"。
            //   现在只看"我是不是在这场战斗里"，血量一条都不看。
            if (!meInBattle) { why = "我这边场上没有怪，不在战斗里"; return why; }
            if (myNode < 0) { why = "我读不到当前节点号"; return why; }

            // ★ 用户 m04670：倒下的人不会点「结束回合」，也不能被算作"还在等"的人；
            //   否则队友永远凑不齐票、怪的攻击动作不渲染（表现就是"挂机没动作"）。
            //   我倒了 → 等待名单里只留活着的队友；我自己由 AutoPassWhileDown() 自动表态。
            bool meDown = MeDown();
            if (!meDown) list.Add(Me);

            var roster = DiceCoopPlugin.Runtime?.Roster;
            if (roster == null) { why = "房间名单还没到"; return why; }

            for (int i = 0; i < roster.Count; i++)
            {
                int seat = roster[i];
                if (seat == Me) continue;

                var st = PlayerStateSync.StateOf(seat);   // 没被确认掉线就给最后一份；PeerHealth.Gone → null
                if (st == null)
                {
                    // ★ 2026-10-21 20:1x（用户截图报"没人点结束回合，主机却显示已结束"）：
                    //   这里原来 **既 `list.Add(seat)` 又 `Ready.Add(seat)`** —— 等于
                    //   "心跳没到 = 把他记成已经点过结束回合"，于是准备图标上那个座位亮成"已结束"，
                    //   而且一到投票就算他投过票。心跳在开局/s 切场景时本来就会缺几拍，这必然误报。
                    //   正确语义：**他不是我们要等的人**，既不进等待名单，也不冒充"已准备"。
                    //   （真的掉线了怎么办？→ 不属于"要等的人"，本来就不该拦；这和他点没点无关。）
                    notes.Add("P" + seat + " 心跳断了（不算同场，不等他）");
                    offline.Add(seat);
                    continue;
                }
                if (st.Down == 1)
                {
                    notes.Add("P" + seat + " 已倒下");
                    list.Add(seat);
                    markReady.Add(seat);
                    continue;
                }

                // ★ 2026-10-21 20:2x（用户："重点不是一起结束，而是点了之后，**只结束了自己**的回合"）★★
                //
                //   这里原来单方面相信心跳里的 `InBattle` 字段：
                //       if (st.InBattle != 1) { …; list.Add(seat); Ready.Add(seat); continue; }
                //   于是只要队友那一条心跳的 `InBattle` 采样到 0（切场景/进战斗的那几帧很容易），
                //   闸门就把他当成"不在战斗里、已经算结束了" → 剩下的座位只有我 → `seats.Count <= 1`
                //   → **直接放行**，敌人回合立刻开跑。用户看到的就是"一方点了结束，直接就结束"。
                //
                //   现在的规矩（简单、可解释）：
                //     · **同一节点 / 同一场战斗 → 一定要等**（不看 `InBattle` 字段）；
                //     · 只有"他根本不在这个节点"才不等（那是他自己在地图上别处）。
                bool sameBattle = st.NodeIndex == myNode || st.BattleId == myNode;
                if (!sameBattle)
                {
                    notes.Add("P" + seat + " 不在同一场战斗(" + st.NodeIndex + "/" + st.BattleId + "≠" + myNode + ")");
                    continue;
                }

                list.Add(seat);
            }

            why = list.Count > 1
                ? ("同场 " + list.Count + " 人；" + string.Join("；", notes.ToArray()))
                : ("没有人和我同场" + (notes.Count > 0 ? "；" + string.Join("；", notes.ToArray()) : ""));
            return why;
        }

        private static List<int> Missing(List<int> seats) => TurnGateDecision.Missing(seats, Ready);

        private static string Seats(List<int> seats)
        {
            if (seats == null || seats.Count == 0) return "无";
            var s = new string[seats.Count];
            for (int i = 0; i < seats.Count; i++) s[i] = "P" + seats[i] + (Offline.Contains(seats[i]) ? "(离线)" : "");
            return string.Join(",", s);
        }

        /// <summary>
        /// 把"静默过久、但**未确认**掉线"的座位压成一行，**只给提示用**。
        /// `PeerHealth.Suspect` 永远不参与"要不要放行"的判定。
        /// </summary>
        private static string SuspectSeats(List<int> seats)
        {
            if (seats == null || seats.Count == 0) return "";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < seats.Count; i++)
            {
                var id = new PeerId(seats[i]);
                if (PeerHealth.Gone(id)) continue;
                if (!PeerHealth.Suspect(id)) continue;
                if (sb.Length > 0) sb.Append('、');
                double silent = PeerHealth.SilentFor(id);
                sb.Append("P").Append(seats[i]);
                sb.Append(double.IsPositiveInfinity(silent) ? "(没听到过)" : "(" + (int)silent + "s)");
            }
            return sb.ToString();
        }

        private static void Note(string msg) =>
            DiceCoopPlugin.Log?.LogInfo("[Coop][回合] P" + Me + " 点了「结束回合」→ " + msg);

        private static void Trace(string via, string msg) =>
            DiceCoopPlugin.Log?.LogInfo("[Coop][回合] P" + Me + " 的结束回合（" + via + "）→ " + msg);

        private static void Broadcast(int seat, bool ready, bool force)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return;
            try
            {
                // ★ 2026-10-26（三人自检 AUDIT-3P 第 4 条）：表态改走**状态通道**（`NetMsg.Control`）。
                //   以前走 `SubmitForeignAction` = 进全局定序、占一个序号。于是"谁点过、点没点"这种
                //   集合语义被绑在序号连续性上：序号一出现空洞（失序/丢包缓存/换批），所有人的
                //   ready 票就全堵在缓冲区里 —— 表现是"谁点都不算，回合永远不结束"。
                //   `TurnReadyAction` 天生幂等（按座位加减 + 回合号校验），本来就该走状态通道，
                //   `Sync.cs` 开头与 `GameAdapterBridge.cs` 的注释要的也正是这个。
                Sync.Send(new TurnReadyAction { Seat = seat, Ready = ready, Force = force, Turn = CurrentTurn() });
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 广播准备状态失败：" + ex.Message);
            }
        }

        /// <summary>收到队友的「已结束 / 撤回」（来源未知 / 旧链路）。</summary>
        internal static void OnRemoteReady(TurnReadyAction act)
        {
            OnRemoteReady(act, PeerId.None);
        }

        /// <summary>这个座位在不在当前房间名单里（名单还没收到时不拦，宁可放行也不要把回合卡死）。</summary>
        private static bool InRoster(int seat)
        {
            try
            {
                var roster = DiceCoopPlugin.Runtime?.Roster;
                if (roster == null || roster.Count == 0) return true;
                for (int i = 0; i < roster.Count; i++) if (roster[i] == seat) return true;
                return false;
            }
            catch { return true; }
        }

        /// <summary>
        /// 收到队友的「已结束 / 撤回」—— 带**发送者**的重载。
        ///
        /// ★ 2026-10-26（三人自检 AUDIT-3P 第 5 条）：以前不校验发送者 ——
        ///   报文里自称"我是 P2"就按 P2 记账，`Force` 也不看是谁发的。结果是任一端都能
        ///   替别人表态（把队友算成"已经结束"），也能自己置 `Force` 把整个回合替所有人结算掉。
        ///   现在只认：发送者 == 报文里的座位（自己说自己）、或发送者 == 房主（唯一有权代别人/强制）。
        /// </summary>
        internal static void OnRemoteReady(TurnReadyAction act, PeerId from)
        {
            try
            {
                if (act == null || act.Seat < 0) return;
                if (act.Seat == Me) return;                    // 自己的回声

                // 房主是权威：它替"已确认掉线"的座位投票时（见 `Broadcast(gone[i], true, true)`），
                // 那个座位可能已经从房间名单里删掉了 —— 这时候拦它，剩下的队友就永远凑不齐。
                // 所以名单白名单只对"非房主"生效。
                bool fromHost = !from.IsNone && from.Value == 0;

                if (!fromHost && !InRoster(act.Seat))
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][回合] 丢弃一条表态：座位 P" + act.Seat + " 不在房间名单里（发送者 " + from + "）");
                    return;
                }

                if (act.Force && !fromHost)
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][回合] 丢弃一条「强制结束」：只有房主能强制，这条来自 " + from
                        + "（自称 P" + act.Seat + "）");
                    return;
                }

                if (!fromHost && !from.IsNone && from.Value != act.Seat)
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][回合] 丢弃一条冒名表态：发送者是 " + from + "，报文却自称 P" + act.Seat);
                    return;
                }

                // 回合号校验（用户 m00401）：`Ready` 是个只按座位记的集合，`Release()` 会清空它，
                // 而上一回合的包可能**在清空之后**才落地 —— 那一下就把对方记成"这一回合已经点过"。
                // 实测 03:57:07：B 侧 `全员已结束（P1,P0）`，A 侧同刻还是 `1/2，还差 P0`
                // （P0 的点击其实在 03:57:11）。带上回合号后，迟到的那条只影响它自己那一回合。
                //
                // `Turn` 为 0 / `int.MinValue` = 老版本或本端读不到回合号 → 判不出来，按"未知"放行。
                int curTurn = CurrentTurn();
                if (act.Turn != 0 && act.Turn != int.MinValue && curTurn != int.MinValue && act.Turn != curTurn)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][回合] 丢弃上一回合的 ready（Turn=" + act.Turn
                        + "，当前=" + curTurn + "，P" + act.Seat + (act.Ready ? " 结束" : " 撤回") + "）");
                    return;
                }

                if (act.Ready) Ready.Add(act.Seat); else Ready.Remove(act.Seat);

                var seats = SeatsToWaitFor(out string why);
                var missing = Missing(seats);

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][回合] P" + act.Seat + (act.Ready ? " 结束回合" : " 撤回结束") +
                    (act.Force ? "（房主强制）" : "") +
                    "（" + Ready.Count + "/" + seats.Count + "，还差 " + Seats(missing) + "；" + why + "）");

                if (seats.Count <= 1) return;

                if (missing.Count == 0)
                {
                    // 我自己表态过，或者房主强制 → 本端结算
                    if (Ready.Contains(Me) || act.Force || MeDown()) Release("同伴凑齐（P" + act.Seat + "）");
                    return;
                }

                // 别人结束了、我还没点：给一条看得见的提示（用户要求"看得到在等谁"）
                if (act.Ready && !Ready.Contains(Me) && !act.Force)
                    Banner.Show("P" + act.Seat + " 已结束回合，等你（还差 " + Seats(missing) + "）", 2.5f);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 处理准备状态失败：" + ex.Message);
            }
        }

        /// <summary>兼容旧报文（TurnEndAction）：等价于 Ready = true。</summary>
        internal static void OnRemote(TurnEndAction act)
        {
            if (act == null) return;
            OnRemoteReady(new TurnReadyAction { Seat = act.Peer, Ready = true });
        }

        /// <summary>给 UI 用的快照。</summary>
        internal static List<TurnReadySeat> Snapshot()
        {
            var result = new List<TurnReadySeat>();
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return result;

                var seats = SeatsToWaitFor(out _);
                if (seats.Count <= 1) return result;   // 单人：不显示图标

                for (int i = 0; i < seats.Count; i++)
                {
                    int seat = seats[i];
                    result.Add(new TurnReadySeat
                    {
                        Seat = seat,
                        Ready = Ready.Contains(seat),
                        Offline = Offline.Contains(seat),
                        Me = seat == Me,
                    });
                }
            }
            catch { }
            return result;
        }

        /// <summary>每帧调一次：回合号推进就清「已放行」账；等久了只提示；已确认掉线的座位由房主代其表态。</summary>
        internal static void Tick()
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return;

            // ★ F5：在**确定的位置**把「该等谁」算一次（顺带把 Offline 刷新干净）。
            //   下面所有分支和界面读到的都是这一份；界面不再驱动闸门状态。
            SeatsToWaitFor(out _);

            // 只有回合号真的推进了才清「已放行」（旧版按 10 秒时间窗清，会把同一回合
            // 「10 秒后再放行一次」放出来 —— 用户 m00401 报的判定消失就是这么来的）。
            if (_releasedTurn != int.MinValue)
            {
                int turnNow = CurrentTurn();
                if (turnNow != int.MinValue && turnNow != _releasedTurn)
                {
                    _releasedTurn = int.MinValue;
                    _hasReleased = false;
                }
            }

            // ★ 用户 m04810／m04814：我倒下之后本端画面就定住了。
            //   放行了但没真结算（或结算被前面的命令卡住）时，这里再推一把。
            if (MeDown() && DownWatchdog()) return;

            // ★ 用户 m04670：我倒下了 → 每回合像"已经点过结束回合"一样自动放行，
            //   好让本端的怪继续出手（观战才有动作）。只在活着的队友都表态之后才放行。
            if (MeDown() && AutoPassWhileDown()) return;

            if (!_blocked) return;

            bool inBattle = false;
            try { inBattle = EnemySync.AnyEnemy; } catch { }
            if (!inBattle) { Reset(); return; }

            double waited = CoopClock.Since(_blockedAt);
            var seats = SeatsToWaitFor(out _);
            if (seats.Count <= 1) { Reset(); return; }

            var missing = Missing(seats);
            if (missing.Count == 0) { Release("Tick 发现已凑齐"); return; }

            // 仅提示：告诉玩家在等谁、谁可能掉线了。**不改变任何流程。**
            if (!_warned && waited >= WarnSeconds && rt.IsHost)
            {
                _warned = true;
                string suspects = SuspectSeats(missing);
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][回合] ⏳ 已等 " + (int)waited + "s，还差 " + Seats(missing) + " 结束回合。"
                    + (suspects.Length > 0
                        ? "（静默过久、可能掉线：" + suspects + "；**未确认**掉线，继续等）"
                        : "")
                    + "（不再按超时放行，只有确认掉线的座位才跳过）");
                Banner.Show("还在等 " + Seats(missing) + " 结束回合", 3f);
            }

            // ★ 原「等满 60 秒 → 房主广播强制全员结束」已删除。
            //   判据换成 `PeerHealth.Gone`：只有**事件确认掉线**、永远不会再表态的座位，
            //   才由房主代其表态；其余一律继续等（宁可卡住并有日志，也不偷偷放过一个还活着的人）。
            if (!rt.IsHost) return;          // 房主是权威：客机没有本地强制，也没有本地超时

            List<int> gone = null;
            for (int i = 0; i < missing.Count; i++)
            {
                if (!PeerHealth.Gone(new PeerId(missing[i]))) continue;
                if (gone == null) gone = new List<int>();
                gone.Add(missing[i]);
            }
            if (gone == null) return;

            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][回合] ⚠ 已确认掉线：" + Seats(gone) + "（未表态的还差 " + Seats(missing)
                + "）→ 房主代其表态（这不是超时兜底，是事件确认）");

            for (int i = 0; i < gone.Count; i++)
            {
                Ready.Add(gone[i]);
                Broadcast(gone[i], true, true);
            }
            if (Missing(seats).Count == 0) Release("已确认掉线");
        }

        /// <summary>我是不是正倒着（死了在观战）。</summary>
        private static bool MeDown()
        {
            try { return DeathSync.SelfDown; }
            catch { return false; }
        }

        /// <summary>
        /// 倒下之后的"这一端真的推进了吗"看门狗。
        ///
        /// 为什么要它：`SendEndTurnCommand` 有两道静默早退（命令队列忙 / 有菜单在开），
        /// `CommandEndTurn` 的构造函数还会"队列里已经有一条同类型就直接不入队"。
        /// 倒下时任何一条命中，我们记了"已放行"但一个命令都没发 ⇒ 本端的怪不动、画面定格。
        /// 所以：放行后的回合号如果迟迟不变化，就再调一次**没有守卫**的 `PlayerEndTurnMainPhase`。
        ///
        /// 只推一次，间隔 <see cref="DownNudgeGap"/> 秒；回合号一变就重新记账。
        /// </summary>
        private static bool DownWatchdog()
        {
            // ★ 第 18 轮修复：**倒下的一方绝不再推回合。**
            //   旧版在 _downReleasedTurn == int.MinValue（本回合根本没 Release 过）时也会自己起计时，
            //   过了 6 秒就无守卫地调 PlayerEndTurnMainPhase()，并且每 5 秒重复一次。
            //   实测 r17 01:54:19 之后 A 倒下，这条看门狗每 5 秒刷一次“无守卫再推一次”，
            //   而真正的根因是原版 CheckWinOrLose 因 isDead 不断生成 CommandBattleOver(false)（已由
            //   DeathSync.CheckWinOrLosePrefix 拦掉）。继续推只会往队列里塞重复的 CommandEndBattlePhase，
            //   所以这里只保留**只读观察**：本端确实放行过（Release 记的 _downReleasedTurn == 当前回合）
            //   却过了很久回合号还没变，只打一条日志说明“不代推”，把诊断留给下一位接手的人。
            try
            {
                if (_downReleasedTurn == int.MinValue) return false;   // 本回合还没 Release 过：轮不到看门狗
                bool inBattle = false;
                try { inBattle = EnemySync.AnyEnemy; } catch { }
                if (!inBattle) return false;
                int turn = CurrentTurn();
                if (turn == int.MinValue || turn != _downReleasedTurn) return false;   // 回合已经推进或不是我们放行的那一回合
                double now = CoopClock.Seconds;
                if (now - _downReleasedAt < DownNudgeSeconds) return false;
                if (_downNudgedAt > 0.0 && now - _downNudgedAt < DownNudgeGap) return false;
                _downNudgedAt = now;
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][回合] 我已倒下，这一回合（" + turn + "）放行后已过 "
                    + (int)(now - _downReleasedAt) + " 秒仍未结算 —— 不代推（不再调用 PlayerEndTurnMainPhase；等待原生回合链/队友结算）");
                return false;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 倒下看门狗出错：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 倒下时的"自动结束回合"（用户 m04670）：倒下的玩家不会去点按钮，
        /// 但每回合必须有人替他收尾，否则本端的怪永远不出手、观战画面一动不动。
        ///
        /// 规则：活着的队友都表态了就放行；场上没有活着的同场队友（单人在场/自己打输）也直接放行。
        /// </summary>
        private static bool AutoPassWhileDown()
        {
            try
            {
                bool inBattle = false;
                try { inBattle = EnemySync.AnyEnemy; } catch { }
                if (!inBattle) return false;
                if (AlreadyReleased()) return false;

                var seats = SeatsToWaitFor(out _);
                var missing = Missing(seats);
                if (missing.Count > 0) return false;

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][回合] 我已倒下：按「已经结束回合」处理，让这一端的怪继续行动（等的人=" + Seats(seats) + "）");
                Release("我倒了，自动结束回合");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 倒下自动结束出错：" + ex.Message);
                return false;
            }
        }

        private static bool IsPlayerMainEnd(object[] args)
        {
            if (args == null || args.Length < 2) return false;

            object phase = args[0];
            if (phase == null) return false;
            if (Convert.ToInt32(phase) != _mainPhase) return false;   // 只要 Main

            object who = args[1];
            if (who == null) return false;

            object me = PlayerInstance();
            if (me != null) return ReferenceEquals(who, me);

            // 角色还没建出来：退一步按类型名认（CharacterPlayer 就是玩家自己）
            return who.GetType().Name == "CharacterPlayer";
        }

        internal static void Reset()
        {
            Ready.Clear();
            Offline.Clear();
            _blocked = false;
            _warned = false;
            _releasedTurn = int.MinValue;
            _hasReleased = false;
            _downReleasedTurn = int.MinValue;
            _downReleasedAt = 0.0;
            _downNudgedAt = 0.0;
            _seatsCache = null;
            _seatsWhy = "";
            _seatsFrame = -1;
        }

        internal static string DebugState()
        {
            var seats = SeatsToWaitFor(out string why);
            return "已结束=" + Seats(new List<int>(Ready)) + " / 同场=" + Seats(seats) + "  (" + why + ")" +
                   "  已放行回合=" + _releasedTurn + " 当前回合=" + CurrentTurn();
        }
    }
}
