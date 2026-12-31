using System;
using System.Collections.Generic;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **出牌战果上报**（客人 → 房主）的**接收侧**。
    ///
    /// ── 客人侧的"差分上报"已经整段删掉了（用户 m10903）─────────────────
    /// 用户原话：「改数值就是改成确切的数值，该怪物血量又不是改动血量上限，直接改成目标数值
    /// 就好了啊，你干什么要画蛇添足」，以及后面那句「骰子修改的数据……都是强制修改，
    /// 那么这个数据传输来传输去，都是会彼此覆盖的……重点在于执行顺序，谁先操作的，
    /// 和远程本地有什么关系」。
    ///
    /// 所以删掉的是（原来都在本文件的 `ClientTick` / `Report` / `ToHostTerms` 里）：
    ///   · `Settle` 0.3 秒稳定窗口 + `_base/_cand/_candSnap/_candAt` 这一整套差分状态机；
    ///   · `EchoGrace` 0.6 秒"回声期"（判"这段变化是不是房主刚说给我的"）；
    ///   · `ToHostTerms` 的 `RemoteMaxOf` 门槛、"还没收到过房主上限就先只报段值"的降级路径；
    ///   · `HasPendingLocalEdit`（`EnemySync.ApplyRemote` 曾用它在窗口内压住房主广播，
    ///     那是为"房主每 2 秒补发一包"准备的，两件东西一起没了）。
    ///
    /// 现在怪物血量走的是**带序的强制赋值事件**（`EnemyHpSetAction` + `EnemySync.ApplyHpSet`）：
    /// 骰子卡/卡牌写数值的那一刻就发出去，对端按 `OrderKey` 只应用更新的，幂等、无需回执。
    ///
    /// ── 这里保留的东西 ───────────────────────────────────────────
    /// 收到 `CastResultAction` 时的**采纳链路**：房主收到 → 去重（座位:序号）→ 自己那张重放
    /// 还没结算完就先压着（最多 `MaxDefer` 秒）→ `EnemySync.ApplyRemote` 写进去 → 立刻
    /// `InvalidateLastSent` 让权威状态再广播一遍（三个人以上也要对齐）。
    /// 保留它是为了兼容旧报文 / 三个人以上时别人转发过来的战果，不再是客人血量的主路径。
    /// </summary>
    internal static class CastResultSync
    {
        /// <summary>去重窗口：最近处理过多少条（座位:序号）。</summary>
        private const int KeepSeen = 64;

        /// <summary>房主最多为"自己那张重放"等多久（秒）。等超了就直接采纳上报（重放那边会自己在 <c>StuckAfter</c> 判死）。</summary>
        private const float MaxDefer = 5f;

        /// <summary>压着等结算的上报。</summary>
        private sealed class Deferred
        {
            public CastResultAction Act;
            public float At;
        }

        private static readonly List<string> _seen = new List<string>();
        private static readonly List<Deferred> _deferred = new List<Deferred>();

        private static int _adopted;
        private static int _dropped;

        /// <summary>房主采纳条数（诊断用）。</summary>
        internal static int Adopted => _adopted;

        internal static void Reset()
        {
            _seen.Clear();
            _deferred.Clear();
        }

        // ── 每帧 ────────────────────────────────────────────────────

        /// <summary>
        /// 每帧只做一件事：把房主那边"压着等结算"的上报放出来。
        /// **客人端不再轮询差分**（那是被删掉的旧机制；客人改血现在在写入那一刻就发事件了）。
        /// </summary>
        internal static void Tick()
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1)
                {
                    _deferred.Clear();
                    return;
                }

                if (rt.IsHost) HostTick();
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][战果] Tick 失败：" + e.Message);
            }
        }

        /// <summary>房主：把压着的上报放出来（那张牌已经结案了的）。</summary>
        private static void HostTick()
        {
            if (_deferred.Count == 0) return;
            for (int i = _deferred.Count - 1; i >= 0; i--)
            {
                var d = _deferred[i];
                if (d == null || d.Act == null) { _deferred.RemoveAt(i); continue; }
                // 自己那张重放还在牌堆里结算 → 再等等（最多 MaxDefer 秒）
                if (CastSync.HasBusyReplayFrom(d.Act.Seat) && CoopClock.Seconds - d.At < MaxDefer) continue;
                _deferred.RemoveAt(i);
                Adopt(d.Act);
            }
        }

        // ── 房主侧：采纳 ────────────────────────────────────────────

        /// <summary>收到一条战果上报（只有房主真正采纳；客人收到一律丢弃，房主会广播回来）。</summary>
        internal static ExecuteOutcome ApplyRemote(CastResultAction act)
        {
            if (act == null || string.IsNullOrEmpty(act.Text)) return ExecuteOutcome.Discarded;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.RosterCount <= 1) return ExecuteOutcome.Discarded;

            var log = DiceCoopPlugin.Log;

            // 只有房主采纳：敌人血量是房主唯一权威，客人采纳了也没地方用（房主下一次广播会覆盖）
            if (!rt.IsHost) return ExecuteOutcome.Discarded;

            // 自己发出去的（理论上不会收到，挡住以防回声）
            if (act.Seat == DiceCoopPlugin.LocalPeerIndex) return ExecuteOutcome.Discarded;

            string key = act.Seat + ":" + act.Seq;
            if (_seen.Contains(key))
            {
                log?.LogInfo("[Coop][战果] 重复的上报，丢弃：" + key);
                return ExecuteOutcome.Discarded;
            }
            _seen.Add(key);
            while (_seen.Count > KeepSeen) _seen.RemoveAt(0);

            // 我自己那张重放还在牌堆里结算 → 先压着，等它给结论
            if (CastSync.HasBusyReplayFrom(act.Seat))
            {
                _deferred.Add(new Deferred { Act = act, At = (float)CoopClock.Seconds });
                log?.LogInfo("[Coop][战果] P" + act.Seat + " 的上报先压着 —— 房主这边那张牌还在结算里");
                return ExecuteOutcome.Applied;
            }

            Adopt(act);
            return ExecuteOutcome.Applied;
        }

        /// <summary>
        /// 真正把上报的绝对值写进本机。
        /// **同一个座位 + 同一张牌只应用一次**：房主自己已经把这张牌结算成功的，这里直接丢掉。
        /// </summary>
        private static void Adopt(CastResultAction act)
        {
            var log = DiceCoopPlugin.Log;

            bool applied;
            if (act.CastSeq > 0 && CastSync.TryGetReplayOutcome(act.Seat, act.CastSeq, out applied) && applied)
            {
                _dropped++;
                log?.LogInfo(
                    "[Coop][战果] 房主自己已经把 P" + act.Seat + " 的这张牌（出牌#" + act.CastSeq +
                    "）结算过了 —— 丢弃上报，以房主为准（不重复应用）");
                return;
            }

            var state = new EnemyStateAction
            {
                Text = act.Text,
                Count = act.Count,
                FromPeer = act.Seat,
            };

            var outcome = EnemySync.ApplyRemote(state);
            if (outcome == ExecuteOutcome.Applied)
            {
                _adopted++;
                // 采纳完立刻按房主权威再广播一遍：三个人以上时其他人也得对齐
                EnemySync.InvalidateLastSent();
                log?.LogInfo(
                    "[Coop][战果] ✔ 采纳 P" + act.Seat + " 上报的战果（房主端没能自己结算那张牌），" +
                    "本次会话已采纳 " + _adopted + " 条 —— " + act.Text);
            }
            else
            {
                log?.LogWarning(
                    "[Coop][战果] P" + act.Seat + " 的战果没能采纳（" + outcome + "），房主继续用本机数值");
            }
        }
    }
}
