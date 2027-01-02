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
    ///   - 欠账 == N（**严格相等**，r43）：批量关闭该类型全部存活 Lease，欠账清零；
    ///   - 存活数 ≤ 0 时的完成事件忽略（迟到/多余终态不会产生负欠账）。
    ///
    /// r43 修正（GPT 复审 P0）：
    ///   - 每条欠账记录**累计时对应的存活数**（LiveAtLastNote）。若存活数在批量收尾前发生变化
    ///     （外部兜底关闭、Scope teardown 等），旧欠账不能继承 → 清空该类型欠账，重新开始计数；
    ///     触发这次变化的完成通知也不计入新批次（保守，避免把仍在运行的 Lease 提前关掉）。
    ///   - 欠账数量**超过**存活数时不得批量关闭：记异常（AnomalyCount）并 fail-closed（清账、不关 Lease）。
    ///   - Prune 不再只看存活归零：存活数 != 累计时快照 → 一并清账。
    ///
    /// r44 明确的代价（GPT 复审要求写入模型边界）：
    ///   存活数变化时**丢弃当前完成通知**，可能**延迟 Lease 回收**——如果这条通知恰好就是剩余 Lease 自己的终态，
    ///   它不会立即 unilease_end，而要等 Scope teardown 等后续回收路径（`CloseUniLeasesForScope` → fallback=1）。
    ///   这是有意的取舍：宁可暂时留账，也不猜"是谁完成了"。该延迟回收路径有单测
    ///   （TestUniTaskDebtDroppedCompletionDelaysUntilFallback）与运行期探针 D 覆盖。
    ///
    /// 明确的能力边界：这不是精确的实例生命周期追踪。同类型多 Lease 并发时，谁先完成不可知，
    /// 只有在全部完成后才一起收尾；期间 Lease 仍在（归属仍可继续用栈证明），不会被提前清理。
    /// </summary>
    internal sealed class UniTaskLeaseDebtModel
    {
        private struct Entry
        {
            public int Debt;
            /// <summary>累计这笔欠账时该类型的存活 Lease 数（r43：用于发现存活数变化）。</summary>
            public int LiveAtLastNote;
        }

        private readonly Dictionary<Type, Entry> _entries = new Dictionary<Type, Entry>();

        /// <summary>当前欠账类型数（诊断用）。</summary>
        public int DebtTypeCount => _entries.Count;

        /// <summary>r43：欠账超过存活数（fail-closed）的累计次数（诊断用）。</summary>
        public int AnomalyCount { get; private set; }

        /// <summary>r43：存活数变化导致清账重来的累计次数（诊断用）。</summary>
        public int RebaseCount { get; private set; }

        /// <summary>某类型当前欠账；无记录返回 0。</summary>
        public int DebtOf(Type smType)
        {
            if (smType == null) return 0;
            Entry e;
            return _entries.TryGetValue(smType, out e) ? e.Debt : 0;
        }

        /// <summary>某类型当前记录的「累计时存活数」；无记录返回 0。</summary>
        public int LiveAtLastNoteOf(Type smType)
        {
            if (smType == null) return 0;
            Entry e;
            return _entries.TryGetValue(smType, out e) ? e.LiveAtLastNote : 0;
        }

        /// <summary>便捷重载（不关心状态变化标志）。</summary>
        public bool NoteCompletion(Type smType, int liveCount)
        {
            bool liveChanged, anomaly;
            return NoteCompletion(smType, liveCount, out liveChanged, out anomaly);
        }

        /// <summary>
        /// 记一次该类型的真实终态。返回 true 表示欠账 == 存活数（严格相等）→ 调用方应批量关闭该类型全部存活 Lease，
        /// 然后调用 <see cref="Clear"/>。liveCount ≤ 0 时忽略并返回 false。
        ///
        /// out liveChanged：存活数与累计时快照不同 → 已保守清账重来，本次通知不计入新欠账，返回 false。
        /// out anomaly：欠账超过存活数 → fail-closed（清账、不关 Lease），调用方应记录异常事件。
        /// </summary>
        public bool NoteCompletion(Type smType, int liveCount, out bool liveChanged, out bool anomaly)
        {
            liveChanged = false;
            anomaly = false;
            if (smType == null || liveCount <= 0) return false;

            Entry e;
            if (_entries.TryGetValue(smType, out e))
            {
                if (e.LiveAtLastNote != liveCount)
                {
                    // r43：存活数在批量收尾前发生变化 → 旧欠账不能继承。清账重来，本次通知不计入。
                    _entries.Remove(smType);
                    if (e.Debt > liveCount)
                    {
                        // 欠账已超过当前存活数：异常，fail-closed。
                        anomaly = true;
                        AnomalyCount++;
                    }
                    else
                    {
                        liveChanged = true;
                        RebaseCount++;
                    }
                    return false;
                }

                int d = e.Debt + 1;
                if (d > liveCount)
                {
                    // r43：欠账超过存活数 → 不得批量关闭；记异常并清账（fail-closed）。
                    _entries.Remove(smType);
                    anomaly = true;
                    AnomalyCount++;
                    return false;
                }
                if (d == liveCount)
                {
                    // 严格相等才批量收尾。
                    _entries[smType] = new Entry { Debt = d, LiveAtLastNote = liveCount };
                    return true;
                }
                _entries[smType] = new Entry { Debt = d, LiveAtLastNote = liveCount };
                return false;
            }

            // 新类型 / 新批次：这是第 1 次完成。
            _entries[smType] = new Entry { Debt = 1, LiveAtLastNote = liveCount };
            return liveCount == 1;
        }

        /// <summary>清零某类型的欠账（批量收尾后 / 兜底关闭后存活归零时）。</summary>
        public void Clear(Type smType)
        {
            if (smType == null) return;
            _entries.Remove(smType);
        }

        /// <summary>
        /// 清理失效欠账（兜底关闭、外部回收之后调用）：
        ///   - 存活数归零；或
        ///   - 存活数与累计时快照不一致（r43：存活数变了，旧欠账不能继承）。
        /// 返回被清理的类型数。
        /// </summary>
        public int Prune(Func<Type, int> liveOf)
        {
            if (liveOf == null || _entries.Count == 0) return 0;
            List<Type> dead = null;
            foreach (var kv in _entries)
            {
                int live = 0;
                try { live = liveOf(kv.Key); } catch { live = 0; }
                if (live <= 0 || live != kv.Value.LiveAtLastNote)
                {
                    if (dead == null) dead = new List<Type>();
                    dead.Add(kv.Key);
                }
            }
            if (dead == null) return 0;
            for (int i = 0; i < dead.Count; i++) _entries.Remove(dead[i]);
            return dead.Count;
        }
    }
}
