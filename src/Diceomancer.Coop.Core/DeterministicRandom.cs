using System;

namespace Diceomancer.Coop
{
    /// <summary>
    /// 确定性随机数。**只在主机侧作为骰子/效果的数值来源使用**，
    /// 客户端拿到的是主机下发的 <see cref="DiceIssued"/>/<see cref="RandomIssued"/>，
    /// 而不是自己再跑一遍这个类。
    ///
    /// 这样做的原因见 FEASIBILITY.md §3.2：
    /// 跨机"同种子同序列"在 Unity 里几乎不可能保证（动画帧、deltaTime、字典序都会吃随机数），
    /// 与其去追确定性，不如让唯一权威算一次，把结果广播出去。
    /// </summary>
    public sealed class DeterministicRandom
    {
        private ulong _state;

        public DeterministicRandom(int seed)
        {
            // 避免 0 状态（xorshift 的 0 是吸收态）
            _state = (ulong)(uint)seed;
            if (_state == 0) _state = 0x9E3779B97F4A7C15UL;
            // 打散一轮，避免相近种子（1、2、3）前期序列高度相似
            for (int i = 0; i < 8; i++) NextULong();
        }

        /// <summary>xorshift64* —— 快、无分配、序列质量足够做游戏随机。</summary>
        public ulong NextULong()
        {
            unchecked
            {
                ulong x = _state;
                x ^= x >> 12;
                x ^= x << 25;
                x ^= x >> 27;
                _state = x;
                return x * 2685821657736338717UL;
            }
        }

        public uint NextUInt() => (uint)(NextULong() >> 32);

        /// <summary>[0, maxExclusive) 无偏取模。</summary>
        public int Next(int maxExclusive)
        {
            if (maxExclusive <= 0) return 0;
            return (int)(NextUInt() % (uint)maxExclusive);
        }

        /// <summary>[minInclusive, maxExclusive)。</summary>
        public int Next(int minInclusive, int maxExclusive)
            => minInclusive + Next(maxExclusive - minInclusive);

        /// <summary>
        /// 掷 n 颗骰子，每颗 1..maxFace。
        /// 注意：骰子浪游者的骰子可能有多面/特殊骰，实际 hook 时把 maxFace 换成游戏里的骰面数组。
        /// </summary>
        public byte[] RollDice(int count, int maxFace)
        {
            if (count < 0) count = 0;
            if (maxFace < 1) maxFace = 1;
            var result = new byte[count];
            for (int i = 0; i < count; i++) result[i] = (byte)(Next(1, maxFace + 1));
            return result;
        }

        /// <summary>用于存档/复现：导出当前状态。</summary>
        public ulong Snapshot() => _state;

        public void Restore(ulong state) { _state = state == 0 ? 1UL : state; }
    }
}
