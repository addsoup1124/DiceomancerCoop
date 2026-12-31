// StatePusher —— 状态推送脏标记。
//
// 为什么要它：这 8 个同步模块原来都靠"每 N 秒重推一遍"保证对端最终能拿到状态。
// 那既占掉每帧 3.5~6.9ms 的大头，本身也是"用周期去盖住不确定性"的补丁。
// 正确的形态是：**值真的变了才发，没变就一个字节都不发**。
//
// 用法（三步）：
//   ① 值变化的那一刻（游戏事件回调 / Harmony 补丁入口 / 模块自己的 Note*/On* 方法）→ MarkDirty(key)
//   ② Tick() 里 → if (!StatePusher.Consume(key)) return;  然后照原样发
//   ③ 新端加入 / 整局重开 → ForceAll()（所有登记过的 key 一起置脏，各模块自然各发一次全量）
//
// 硬约束：
//   · key 必须是 const string 常量（见下面的 Key*），**不许拼字符串** —— 那等于每帧分配；
//   · 内部只用 HashSet<string>，Add/Remove 都不分配、不装箱；
//   · 纯本地簿记：不碰网络、不碰 Unity API、不读时钟（所以它自己也没有周期概念）。
using System;
using System.Collections.Generic;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>状态推送脏标记。值真的变了才发，没变就一个字节都不发。</summary>
    internal static class StatePusher
    {
        // ── 全部 key 都在这里，都是 const string（模块引用常量，不拼串）──────────
        internal const string KeyRule = "Rule";               // RuleSync：战斗百科里被骰子改的规则值
        internal const string KeyPresence = "Presence";        // PresenceSync：我在哪个地图节点
        internal const string KeyNodeDone = "NodeDone";        // NodeDoneSync：哪些节点已经走完
        internal const string KeyAscension = "Ascension";      // AscensionSync：局内进阶等级
        internal const string KeyPlayerState = "PlayerState";  // PlayerStateSync：队友面板上的那几个数

        /// <summary>本帧要发的 key（同一个 key 连着置脏一百次也只发一次）。</summary>
        private static readonly HashSet<string> _dirty = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// 每个 key 的“强制重发”代数。只有 ForceAll/ForceKey 才 ++（初值 0）。
        /// 模块用 Consume(key, out gen) 取出当前代数，与上次发送时的代数比较：
        /// 代数变了 = 必须跳过“签名没变就不发”的早退，真正重发一次。
        /// </summary>
        private static readonly Dictionary<string, uint> _forceGen = new Dictionary<string, uint>(StringComparer.Ordinal);

        /// <summary>
        /// 曾经登记过的 key（ForceAll 用）。
        /// `Reset` 刻意**不清**它：回主菜单再开一局之后 ForceAll 还要能置脏，
        /// 否则"新端加入"这条路径会在 Reset 之后静默失效。
        /// </summary>
        private static readonly HashSet<string> _known = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>值变了时调用。幂等。</summary>
        public static void MarkDirty(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            _known.Add(key);
            _dirty.Add(key);
        }

        /// <summary>Tick 里调用；true 表示本帧该发，并自动清脏。</summary>
        public static bool Consume(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            return _dirty.Remove(key);
        }

        /// <summary>
        /// 带强制代数的 Consume。key 未脏返回 false；forceGen 输出该 key 当前代数
        /// （初值 0，只有 ForceAll/ForceKey 才递增）。
        /// </summary>
        public static bool Consume(string key, out uint forceGen)
        {
            forceGen = 0;
            if (string.IsNullOrEmpty(key)) return false;
            _forceGen.TryGetValue(key, out forceGen);
            return _dirty.Remove(key);
        }

        /// <summary>某个 key 当前的强制代数（诊断/测试用）。</summary>
        public static uint ForceGenerationOf(string key)
        {
            uint g;
            if (string.IsNullOrEmpty(key) || !_forceGen.TryGetValue(key, out g)) return 0;
            return g;
        }

        /// <summary>新端加入 / 整局重开 / Restored：全部置脏并递增代数，强制各模块真重发。</summary>
        public static void ForceAll()
        {
            if (_known.Count == 0) return;
            foreach (var k in _known)
            {
                _dirty.Add(k);
                uint g;
                _forceGen.TryGetValue(k, out g);
                _forceGen[k] = g + 1;
            }
        }

        /// <summary>只强制某一个 key（LinkRestored / 定向重对齐用）。</summary>
        public static void ForceKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            _known.Add(key);
            _dirty.Add(key);
            uint g;
            _forceGen.TryGetValue(key, out g);
            _forceGen[key] = g + 1;
        }

        /// <summary>断开 / 回主菜单：清掉待发标记（登记表保留，见 _known 的注释）。</summary>
        public static void Reset()
        {
            _dirty.Clear();
        }

        /// <summary>诊断用：还有几个 key 没发出去。</summary>
        public static int PendingCount
        {
            get { return _dirty.Count; }
        }
    }
}
