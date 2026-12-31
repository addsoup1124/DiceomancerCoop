using System;
using System.Collections.Generic;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **统一判据：这个座位的人"还在不在"。**（M6a，见 `docs\WAITERS.md` §6）
    ///
    /// ── 为什么要这个类 ─────────────────────────────────────────────
    /// 全仓原来有三套互不相通的"掉线"定义：
    ///   ① `PlayerStateSync.StateOf(seat) == null`（心跳断，8 秒）—— 只有 `TurnGate` /
    ///      `BattleScope` / `ReviveSync` / `DeathSync` 用；
    ///   ② `rt.Roster.Contains(seat)` —— `HomeGate` / `RunSync` / `MapTapeFlow` / `EnemySync` 用；
    ///   ③ `Reconnect.Suppressed`。
    ///
    /// 问题在 ②：**房主掉线时，客人侧的名单永远不会收缩**（名单是房主下发的）。
    /// 于是凡只遍历 `Roster` 判断"全员齐了吗"的地方，对房主掉线**全部失效** ——
    /// 表现就是"出发按钮永久禁用 / 客人永久停在房间界面 / Game Over 被永久拦下"。
    ///
    /// 这里把判据收敛成一条：**不在名单，或者 `PeerHealth.Gone`（事件确认掉线）→ 就当他不在了。**
    /// 然后在各个等待点上"视为已完成"，而不是继续等一个永远不会来的包。
    ///
    /// ★ 2026-10-22（WP4，`docs\WORKORDER-FRAMEWORK.md` §1.2）：
    ///   **"多久没收到心跳"不再是"他不在了"的判据。** 静默超阈值只说明"可疑"
    ///   （`PeerHealth.Suspect`），只配拿来做界面提示；能拿来跳过等待的只有"已确认掉线"
    ///   （`PeerHealth.Gone`，由传输层/大厅事件置位）。理由：超时放行制造的是**永久不一致**，
    ///   而等待只制造延迟。
    ///
    /// </summary>
    internal static class Waiter
    {


        /// <summary>
        /// 这个座位上的人**确认**掉线了吗？（名字保留 `PeerGone`，语义已改：不再看时间）
        ///
        /// 返回 true = **可以当他走了**（不在名单 / `PeerHealth.Gone` 已确认掉线）。
        /// 拿不准的时候一律返回 **false**（当作还在）—— 宁可多等一会儿，也不要误判把人踢掉。
        ///
        /// ★ **"一段时间没心跳"不再返回 true。** 那只是 `Suspect`，只能拿去提示
        /// （见 <see cref="PeerSuspect"/>），不能拿来跳过任何等待点。
        /// </summary>
        internal static bool PeerGone(int seat)
        {
            try
            {
                if (seat < 0) return true;

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null) return true;

                // 名单里有他吗？（房主掉线时客人侧名单不会收缩，所以这一步只能"排除已被移除的"）
                var roster = rt.Roster;
                bool inRoster = roster == null;
                if (roster != null)
                {
                    for (int i = 0; i < roster.Count; i++)
                    {
                        if (roster[i] == seat) { inRoster = true; break; }
                    }
                }
                if (!inRoster) return true;

                // 已确认掉线（传输层/大厅**事件**置位）—— 唯一允许跳过等待的判据。
                if (PeerHealth.Gone(new PeerId(seat))) return true;

                // 他只是没消息（Suspect），不是确认掉线 → 继续等。
                return false;
            }
            catch
            {
                return false;   // 判不了就当还在，绝不因为这里误杀
            }
        }

        /// <summary>
        /// 这个座位"可能掉线了"吗？—— **只配拿来做界面提示/降级动效**，
        /// 绝不允许用它跳过任何等待点（跳过只认 <see cref="PeerGone"/> 的 `Gone`）。
        /// </summary>
        internal static bool PeerSuspect(int seat)
        {
            if (seat < 0) return false;
            try { return PeerHealth.Suspect(new PeerId(seat)); }
            catch { return false; }
        }

        /// <summary>
        /// **开局握手**阶段专用的保守判据：这个座位可以当"已经走了"吗？
        ///
        /// 默认口径下它只剩两条"走了"：
        ///   · 不在名单 → 走了；
        ///   · `PeerHealth.Gone` 已确认掉线 → 走了；
        ///   · **其余一律"还在"**——包括"从没收到过他的包"。
        ///
        /// 为什么必须这么保守：准备房间/交界地里可能还没有 `CharacterPlayer`，
        /// `PlayerStateSync` 在 `Ready == false` 时**整段不发心跳**，无条件判定会把
        /// 开局头两秒的所有人都判成走了 → 出发按钮提前放行、种子握手直接跳过
        /// （`docs\HANDSHAKE-FIX.md` 风险 1）。
        ///
        /// **等得久不等于走了。**
        /// </summary>
        internal static bool PeerGoneConservative(int seat)
        {
            try
            {
                if (seat < 0) return true;

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null) return true;

                var roster = rt.Roster;
                if (roster != null)
                {
                    bool found = false;
                    for (int i = 0; i < roster.Count; i++)
                    {
                        if (roster[i] == seat) { found = true; break; }
                    }
                    if (!found) return true;
                }

                // 只认"已确认掉线"。没听到过 ≠ 走了。
                return PeerHealth.Gone(new PeerId(seat));
            }
            catch
            {
                return false;   // 判不了就当还在
            }
        }



        /// <summary>给日志用的一句话理由。</summary>
        internal static string Why(int seat)        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null) return "没有会话";
                var roster = rt.Roster;
                if (roster != null)
                {
                    bool found = false;
                    for (int i = 0; i < roster.Count; i++) if (roster[i] == seat) { found = true; break; }
                    if (!found) return "不在名单里";
                }
                // 措辞跟着语义走："静默"只是可疑，不是已确认掉线。
                var id = new PeerId(seat);
                if (PeerHealth.Gone(id)) return "已确认掉线";
                double silent = PeerHealth.SilentFor(id);
                if (double.IsPositiveInfinity(silent)) return "还没听到过他的包（未确认掉线）";
                if (PeerHealth.Suspect(id)) return "已静默 " + ((int)silent) + " 秒（可疑，未确认掉线）";
                return "还在";
            }
            catch { return "判不了"; }
        }

        /// <summary>除了我自己，还有几个"在名单里且未确认掉线"的人（看 `PeerHealth.Gone`，不看秒数）。</summary>
        internal static int OthersPresent()
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt?.Session == null) return 0;
                var roster = rt.Roster;
                if (roster == null) return 0;

                int me = DiceCoopPlugin.LocalPeerIndex;
                int n = 0;
                for (int i = 0; i < roster.Count; i++)
                {
                    int seat = roster[i];
                    if (seat == me) continue;
                    if (!PeerGone(seat)) n++;
                }
                return n;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 把名单压成一行，给"在等人"的日志用：`P0(还没职业),P1(心跳断了)`。
        /// 这样一眼就能看出在等谁、为什么等不到。
        /// </summary>
        internal static string Describe(IEnumerable<int> seats)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                if (seats != null)
                {
                    foreach (int seat in seats)
                    {
                        if (sb.Length > 0) sb.Append('、');
                        sb.Append('P').Append(seat).Append('(').Append(Why(seat)).Append(')');
                    }
                }
                return sb.Length == 0 ? "（没有人）" : sb.ToString();
            }
            catch { return "（读不到）"; }
        }
    }
}
