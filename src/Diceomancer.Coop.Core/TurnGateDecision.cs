using System.Collections.Generic;

namespace Diceomancer.Coop
{
    /// <summary>回合闸门的裁决（纯逻辑，插件侧 <c>TurnGate</c> 直接照这个执行）。</summary>
    public enum TurnGateVote
    {
        /// <summary>不拦：单人、或者本回合已经放行过（原生链路续行）。</summary>
        PassThrough,
        /// <summary>点第二次 = 撤回「已结束」。</summary>
        Cancel,
        /// <summary>我表态了，但同场还有人没表态 → 拦住。</summary>
        Waiting,
        /// <summary>我这一票凑齐了全部座位 → 本次点击直接结算。</summary>
        AllReady,
    }

    /// <summary>
    /// 「结束回合」多人判定的**纯逻辑**部分（用户 m11605）。
    ///
    /// 为什么单独拎出来放在 Core：这条判定是联机最容易出事的地方（少一票就多结算一次），
    /// 放在这里就能被 <c>TestHarness</c> 用真实断言覆盖，不依赖 Unity / 游戏本体。
    /// 插件侧的 <c>TurnGate</c> 只负责"拿到同场座位表 / 广播 / 真正结算"这三件脏活。
    ///
    /// 不变式（TestHarness [7] 逐条断言）：
    ///   1. 同场只有自己一个座位 → 立刻放行（一帧都不等）；
    ///   2. 只要还有**一个活着的座位**没表态 → 拦住；
    ///   3. 全部座位都表态 → 本次点击放行（每端各自结算一次）；
    ///   4. 本回合已经放行过 → 之后任何回调都直接放行，不会重复结算；
    ///   5. 已经表态的人再点一次 → 撤回，回到"等所有人"；
    ///   6. 倒下的 / 心跳断了的座位由调用方预先塞进 ready（他们点不了，不能把全队卡死）。
    /// </summary>
    public static class TurnGateDecision
    {
        /// <summary>还没表态的座位（按 <paramref name="seats"/> 顺序）。</summary>
        public static List<int> Missing(IReadOnlyList<int> seats, IReadOnlyCollection<int> ready)
        {
            var missing = new List<int>();
            if (seats == null) return missing;
            for (int i = 0; i < seats.Count; i++)
            {
                int seat = seats[i];
                if (!Contains(ready, seat)) missing.Add(seat);
            }
            return missing;
        }

        /// <summary>
        /// 投票裁决。
        /// <paramref name="seats"/> 必须**包含自己**（<paramref name="me"/>）。
        /// </summary>
        public static TurnGateVote Vote(int me, IReadOnlyList<int> seats, IReadOnlyCollection<int> ready,
                                        bool alreadyReleased, out List<int> missing)
        {
            missing = new List<int>();
            if (alreadyReleased) return TurnGateVote.PassThrough;
            if (seats == null || seats.Count <= 1) return TurnGateVote.PassThrough;

            // 已经表态过 → 这次点击是"撤回"
            if (Contains(ready, me))
            {
                for (int i = 0; i < seats.Count; i++)
                    if (seats[i] != me && !Contains(ready, seats[i])) missing.Add(seats[i]);
                return TurnGateVote.Cancel;
            }

            // 这一票投出去之后，还差谁
            for (int i = 0; i < seats.Count; i++)
            {
                int seat = seats[i];
                if (seat == me) continue;
                if (!Contains(ready, seat)) missing.Add(seat);
            }
            return missing.Count == 0 ? TurnGateVote.AllReady : TurnGateVote.Waiting;
        }

        private static bool Contains(IReadOnlyCollection<int> set, int value)
        {
            if (set == null) return false;
            if (set is HashSet<int> hash) return hash.Contains(value);
            if (set is ISet<int> iset) return iset.Contains(value);
            foreach (var v in set) if (v == value) return true;
            return false;
        }
    }
}
