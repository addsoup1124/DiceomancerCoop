using System;
using System.Collections.Generic;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 「同一场战斗」的判定 —— 这是联机的核心，不是"猜"。
    ///
    /// 战斗身份 = **所在节点的压缩下标**（`PresenceSync.LocalNodeIndex()`，`section*1000+node`）。
    ///   · 两个人在**同一个节点**遇到同一批怪 → 身份相同 → 是同一场战斗：
    ///     共血（`EnemySync` 广播绝对值）、互相等「结束回合」（`TurnGate`）、意图一致（主机权威）
    ///   · 两个人在**不同节点**各打各的 → 身份不同 → 两场独立战斗：
    ///     不共血、不等对方、互相的怪掉血不会串
    ///
    /// 以前这里是"我场上有怪就算在和所有人一起打"，那是错的：队友在别处打怪时
    /// 会被算成同一场，于是两个人互相等结束回合、怪的掉血还串场。
    ///
    /// 判据来源：`PlayerStateAction.BattleId`（每人每 0.15 秒随血量心跳报一次）。
    /// </summary>
    internal static class BattleScope
    {
        /// <summary>我这边正在战斗里吗（场上还有怪）。</summary>
        internal static bool LocalInBattle
        {
            get
            {
                try { return EnemySync.AnyEnemy; }
                catch { return false; }
            }
        }

        /// <summary>我这场战斗的身份；我不在战斗里返回 -1。</summary>
        internal static int LocalBattleId
        {
            get
            {
                try { return LocalInBattle ? PresenceSync.LocalNodeIndex() : -1; }
                catch { return -1; }
            }
        }

        /// <summary>
        /// 和我**同一场战斗**的座位号（含我自己）。不在战斗里 / 单人时只返回一个我。
        /// </summary>
        internal static List<int> InBattleSeats()
        {
            var list = new List<int>();
            int me = DiceCoopPlugin.LocalPeerIndex;
            int myId = LocalBattleId;

            if (myId < 0) return list;          // 我不在战斗里：谁也不等
            list.Add(me);

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.RosterCount <= 1) return list;

            var roster = rt.Roster;
            if (roster == null) return list;

            for (int i = 0; i < roster.Count; i++)
            {
                int seat = roster[i];
                if (seat == me) continue;

                var st = PlayerStateSync.StateOf(seat);
                if (st == null || st.InBattle != 1) continue;
                if (st.BattleId != myId) continue;   // 不同节点 = 不同战斗，不叫队友一起等

                if (!list.Contains(seat)) list.Add(seat);
            }
            return list;
        }

        /// <summary>和我同一场战斗的人数（含我自己）。</summary>
        internal static int CountWithMe => InBattleSeats().Count;

        /// <summary>
        /// **这个节点上站了几个人**（含我自己）。组队难度按这个数放大，不是按房间人数。
        ///
        /// 理由（用户 m05327）：房间里四个人，一个人独自走进一个节点打怪，就该按一个人的血量；
        /// 两个人一起走进同一个节点，才按两个人的血量。这是"自己的路自己走"的必然结果。
        ///
        /// 判据用每个人心跳里的 `NodeIndex`（不在战斗里也有值）。
        /// 一个同伴的状态都还没收到时按 1 人算 —— 宁可少算，也不要凭空把怪血翻倍。
        /// </summary>
        internal static int PlayersHere()
        {
            try
            {
                int here = 1;                                  // 我自己
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return here;

                int myNode = PresenceSync.LocalNodeIndex();
                if (myNode < 0) return here;

                var roster = rt.Roster;
                if (roster == null) return here;

                int me = DiceCoopPlugin.LocalPeerIndex;
                for (int i = 0; i < roster.Count; i++)
                {
                    int seat = roster[i];
                    if (seat == me) continue;
                    var st = PlayerStateSync.StateOf(seat);
                    if (st == null) continue;
                    if (st.NodeIndex == myNode) here++;
                }
                return here;
            }
            catch { return 1; }
        }

        /// <summary>是否需要等别人（同一场战斗里超过我一个人）。</summary>
        internal static bool ShouldWaitForOthers => CountWithMe > 1;

        /// <summary>
        /// 和我同一场战斗、而且**还站着**的人数（含我自己）。
        ///
        /// 为什么不能拿 <see cref="CountWithMe"/> 顶：那个人倒下时仍然 `InBattle == 1`、`BattleId` 也不变，
        /// 所以他也被算在"同场"里。但"我能不能等这场打完被拉起来"只取决于**有没有活着的人把这场打赢**。
        /// 两人房里这两种数一样，三人以上就不一样了（用户 m04982：判据不能只按两个人写）。
        ///
        /// N 人语义：
        ///   · 我倒了，同场哪怕只剩一个活人 → 他打赢就自动复活我（`DeathSync._downHadCompany`）；
        ///   · 我倒了，同场所有人也都倒了 → 这场不可能打赢 ⇒ 按"分离节点倒下"处理，
        ///     由 `DeathSync.Tick` 走"没人能来救 / 全员倒下就结束这一局"。
        /// </summary>
        internal static int AliveWithMe
        {
            get
            {
                try
                {
                    int me = DiceCoopPlugin.LocalPeerIndex;
                    int myId = LocalBattleId;
                    if (myId < 0) return 0;                 // 我不在战斗里，谈不上"同场"

                    // 我算不算活着（调用点都在"我已经倒了"之后，这里保留通用性，不写死 0）
                    int alive = 0;
                    try
                    {
                        var self = PlayerStateSync.StateOf(me);
                        alive = (self == null || (self.Hp > 0 && self.Down == 0)) ? 1 : 0;
                    }
                    catch { alive = 1; }

                    var rt = DiceCoopPlugin.Runtime;
                    if (rt == null || rt.RosterCount <= 1) return alive;

                    var roster = rt.Roster;
                    if (roster == null) return alive;

                    for (int i = 0; i < roster.Count; i++)
                    {
                        int seat = roster[i];
                        if (seat == me) continue;

                        var st = PlayerStateSync.StateOf(seat);
                        if (st == null) continue;                        // 还没收到心跳：不能算他活着
                        if (st.Hp <= 0 || st.Down != 0) continue;        // 他也倒了
                        if (st.InBattle == 1 && st.BattleId == myId) alive++;   // 同一场
                        else if (st.NodeIndex == myId) alive++;          // 刚进这场、心跳还没带 InBattle
                    }
                    return alive;
                }
                catch { return 0; }
            }
        }

        /// <summary>
        /// 指定那场战斗里**还站着**的人数。
        ///
        /// 为什么不直接用 <see cref="AliveWithMe"/>：那个是从 `LocalBattleId` 推的，而 `LocalBattleId`
        /// 取自"我场上还有没有怪"。人一倒下，自己那边的战斗会被收掉（`BattleAbort` / 原生收尾），
        /// `LocalBattleId` 立刻变成 -1 ⇒ `AliveWithMe` 返回 0 ⇒ "同场倒下、打完自动复活"这个承诺
        /// 当场作废，人只能等篝火 —— 这正是用户 m05296 实测到的「同一场打完没扶起来」。
        /// 所以倒下的那一刻要把战斗身份记下来（`DeathSync._downBattleId`），之后一直问"那场里还有谁"。
        /// </summary>
        internal static int AliveIn(int battleId)
        {
            try
            {
                if (battleId < 0) return 0;

                int me = DiceCoopPlugin.LocalPeerIndex;
                int alive = 1;                                  // 含我自己（调用点都在"我已经倒了"之后）

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return alive;

                var roster = rt.Roster;
                if (roster == null) return alive;

                for (int i = 0; i < roster.Count; i++)
                {
                    int seat = roster[i];
                    if (seat == me) continue;

                    var st = PlayerStateSync.StateOf(seat);
                    if (st == null) continue;
                    if (st.Hp <= 0 || st.Down != 0) continue;
                    if (st.InBattle == 1 && st.BattleId == battleId) alive++;
                    else if (st.NodeIndex == battleId) alive++;
                }
                return alive;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 那场战斗里**还有几个人在场内**（不含我自己；只数队友）。
        /// 用来回答"这场打完了没有"：我自己那侧的战斗已经被收掉，所以只能看别人还在不在打。
        /// </summary>
        internal static int StillInBattle(int battleId)
        {
            try
            {
                if (battleId < 0) return 0;

                int me = DiceCoopPlugin.LocalPeerIndex;
                int count = 0;

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return 0;

                var roster = rt.Roster;
                if (roster == null) return 0;

                for (int i = 0; i < roster.Count; i++)
                {
                    int seat = roster[i];
                    if (seat == me) continue;

                    var st = PlayerStateSync.StateOf(seat);
                    if (st == null) continue;
                    if (st.InBattle == 1 && st.BattleId == battleId) count++;
                }
                return count;
            }
            catch { return 0; }
        }

        /// <summary>这条敌人报文是不是来自"和我同一场战斗"的那个人。</summary>
        internal static bool SameBattleAs(int peer)
        {
            try
            {
                int myId = LocalBattleId;
                if (myId < 0) return false;
                var st = PlayerStateSync.StateOf(peer);
                if (st == null) return false;
                if (st.InBattle == 1 && st.BattleId == myId) return true;

                // **竞态放行**（真机 P0 的另一半）：对方"刚进战斗"和"心跳里带上 InBattle=1"
                // 之间最多差一个心跳周期（0.15~2 秒）。房主开战那一包（带着组队难度放大后的
                // 上限）正好落在这个缝里 → 客人把整包当成"他在另一场战斗里"丢掉，
                // 而房主那边键没变就不再重发，客人就永远停在旧上限上
                // （实测 03:32:29.104 客人 `忽略 P0 的敌人状态` 一次，此后整场再没收到敌人状态）。
                //
                // 补的判据用 `NodeIndex`：它每个心跳都带、且**不在战斗里也有值**，
                // 所以"同一节点"在任何时刻都判得出来。不同节点的两个人 NodeIndex 不同，
                // 仍然被挡在门外 —— 分场战斗的语义没变。
                return st.NodeIndex == myId;
            }
            catch { return false; }
        }

        internal static string DebugState()
        {
            var seats = InBattleSeats();
            return "我的战斗=" + (LocalBattleId < 0 ? "无" : PresenceSync.Describe(LocalBattleId)) +
                   " 同场的人=[" + string.Join(",", seats.ConvertAll(s => s.ToString()).ToArray()) + "]";
        }
    }
}
