using System;
using System.Collections.Generic;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// r42：UniTask Lease 的「类型 + 完成欠账」模型（纯逻辑，无 Unity 依赖，可单元测试）。
    ///
    /// 背景：AsyncUniTaskMethodBuilder.SetResult/SetException 是类型级挂点，拿不到状态机实例，
    /// 只能按状态机**类型**记完成。规则：
    ///   - 同类型存活 N 个 Lease 时，收到一次该类型的真实终态 → 欠账 +1；
    ///   - 欠账 &lt; N：不关闭任何 Lease（不猜实例，避免把仍在运行的另一个 Lease 提前关掉）；
    ///   - 欠账 == N：批量关闭该类型全部存活 Lease，欠账清零；
    ///   - 存活数 ≤ 0 时的完成事件忽略（迟到/多余终态不会产生负欠账）。
    ///
    /// 明确的能力边界：这不是精确的实例生命周期追踪。同类型多 Lease 并发时，谁先完成不可知，
    /// 只有在全部完成后才一起收尾；期间 Lease 仍在（归属仍可继续用栈证明），不会被提前清理。
    /// </summary>
    internal sealed class UniTaskLeaseDebtModel
    {
        private readonly Dictionary<Type, int> _debt = new Dictionary<Type, int>();

        /// <summary>当前欠账类型数（诊断用）。</summary>
        public int DebtTypeCount => _debt.Count;

        /// <summary>某类型当前欠账；无记录返回 0。</summary>
        public int DebtOf(Type smType)
        {
            if (smType == null) return 0;
            int d;
            return _debt.TryGetValue(smType, out d) ? d : 0;
        }

        /// <summary>
        /// 记一次该类型的真实终态。返回 true 表示欠账已达到存活数 → 调用方应批量关闭该类型全部存活 Lease，
        /// 然后调用 <see cref="Clear"/>。liveCount ≤ 0 时忽略并返回 false。
        /// </summary>
        public bool NoteCompletion(Type smType, int liveCount)
        {
            if (smType == null || liveCount <= 0) return false;
            int d;
            _debt.TryGetValue(smType, out d);
            d++;
            _debt[smType] = d;
            return d >= liveCount;
        }

        /// <summary>清零某类型的欠账（批量收尾后 / 兜底关闭后存活归零时）。</summary>
        public void Clear(Type smType)
        {
            if (smType == null) return;
            _debt.Remove(smType);
        }

        /// <summary>
        /// 清理存活数已归零的类型的欠账（兜底关闭、外部回收之后调用），避免陈旧欠账让下一批 Lease 被提前批量收尾。
        /// 返回被清理的类型数。
        /// </summary>
        public int Prune(Func<Type, int> liveOf)
        {
            if (liveOf == null || _debt.Count == 0) return 0;
            List<Type> dead = null;
            foreach (var kv in _debt)
            {
                if (kv.Value <= 0 || liveOf(kv.Key) <= 0)
                {
                    if (dead == null) dead = new List<Type>();
                    dead.Add(kv.Key);
                }
            }
            if (dead == null) return 0;
            for (int i = 0; i < dead.Count; i++) _debt.Remove(dead[i]);
            return dead.Count;
        }
    }
}
