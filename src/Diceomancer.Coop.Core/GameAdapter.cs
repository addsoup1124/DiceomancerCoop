using System;
using System.Collections.Generic;

namespace Diceomancer.Coop
{
    /// <summary>
    /// 游戏适配层：把动作编解码成字节，并真正执行它。
    ///
    /// 两条纪律（违反了就会分叉，别的都可以商量）：
    ///   1. <see cref="Encode"/> 必须写全动作需要的一切：目标 ID、数值、卡牌 ID。
    ///      **不要**在 <see cref="Execute"/> 里去读"当前选中的敌人"这类会被别人改的全局状态。
    ///   2. <see cref="Execute"/> 里不许出现本地随机（UnityEngine.Random / System.Random）。
    ///      要随机就用传入的 <see cref="ExecutionContext.Rng"/>，它由动作种子派生。
    /// </summary>
    public interface IGameActionCodec
    {
        /// <summary>动作类型分发。Core 不解释这个数字，只是原样传输。</summary>
        int KindOf(object action);

        byte[] Encode(object action);
        object Decode(int kind, byte[] payload);
        string Describe(int kind, byte[] payload);
    }

    /// <summary>动作执行的结果。</summary>
    public enum ExecuteOutcome
    {
        /// <summary>执行成功，状态已改变。</summary>
        Applied = 0,
        /// <summary>
        /// **动作轮到自己结算时，前置条件已经不成立了，整条退回。**
        ///
        /// ── 这解决的是什么问题 ────────────────────────────────────
        /// **不是排序问题**（顺序由广播定，永远是确定的），是**结算延迟问题**：
        /// 打牌要播动画、要一张张结算，所以从我出牌到它真正生效之间有一段时间。
        /// 这段时间里同伴的牌可能已经把目标打死了 ——
        /// 于是我的牌轮到执行时，「那只怪」已经不存在了。
        ///
        /// 这时正确行为是**退回**（牌留在手里 / 目标不可选 / 直接跳过），而不是硬结算。
        ///
        /// ── 为什么退回不会造成不一致 ──────────────────────────────
        /// 因为"能不能结算"取决于**状态**，而两端的状态本来就被同步成一样的；
        /// 加上动作顺序一致，所以在**同一位置**两端都会得到同样结论：
        /// 目标没了 → 都退回。退回本身是确定性的。
        /// </summary>
        Discarded = 1,
        /// <summary>执行时抛异常。只有一端出现就是真分叉，要报出来。</summary>
        Failed = 2
    }

    /// <summary>动作的执行者。游戏适配层实现它，真正把动作作用到游戏上。</summary>
    public interface IActionExecutor
    {
        /// <summary>
        /// 执行一个动作。**必须只依赖 <paramref name="ctx"/> 和游戏状态**，
        /// 不许读本地随机、不许读 UI 状态、不许依赖"这个动作是第几个被执行的"。
        ///
        /// 前置条件不成立时返回 <see cref="ExecuteOutcome.Discarded"/> —— 不要抛异常，
        /// 更不要"部分执行"。
        /// </summary>
        ExecuteOutcome Execute(object action, in ExecutionContext ctx);
    }

    /// <summary>一次执行附带的上下文。</summary>
    public struct ExecutionContext
    {
        /// <summary>发出这个动作的玩家。</summary>
        public PeerId Source;
        /// <summary>该玩家的第几个动作。</summary>
        public int Ordinal;
        /// <summary>动作种子（= RunRandom.SeedFor(source, ordinal)）。</summary>
        public int Seed;
        /// <summary>这个动作的随机数流。用它，不要用 UnityEngine.Random。</summary>
        public DeterministicRandom Rng;
        /// <summary>true = 本地玩家立刻触发的；false = 按权威顺序执行的（含自己的动作被回传）。</summary>
        public bool IsLocal;
        /// <summary>
        /// 难度/数值缩放。**所有"按人数缩放"的参数都从这里取**，
        /// 例如"打出几张牌怪会主动攻击"—— 见 <see cref="DifficultyProfile"/>。
        /// </summary>
        public DifficultyProfile Difficulty;
        /// <summary>可见性登记。效果改变了一份数据的可见性时，在这里刷新。</summary>
        public VisibilityMap Visible;
    }

    /// <summary>游戏状态采样。用于每个动作后的校验和比对。</summary>
    public interface IGameStateProvider
    {
        Checkpoint Sample(long seq, IReadOnlyList<GameAction> history);
        string Describe();
        /// <summary>可 diff 的完整状态转储，只在检测到分叉时才调用（可能很慢）。</summary>
        string Dump(long seq, IReadOnlyList<GameAction> history);
    }
}
