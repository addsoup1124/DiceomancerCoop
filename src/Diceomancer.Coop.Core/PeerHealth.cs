// PeerHealth —— 掉线判定的唯一权威。
//
// 背景（docs\DESIGN-AUDIT-20261022.md 的 D 类病灶）：
//   仓里曾有六个互不相干的"多久没消息就当对方没了"的阈值：
//     Waiter.StaleAfter=8f / PlayerStateSync.StaleAfter=8f / Waiter.NeverHeardGrace=20f
//     TurnGate.TimeoutSeconds=60f / LoadingGate=120f / RequestCast.TimeoutSeconds=1.5f
//   每一个的后果都是"放行"——把"没同步上"当成"对方做完了"。这是错的：
//   放行制造的是永久不一致，而等待只制造延迟。
//   **这六个阈值已全部删除（2026-10-23）**，本文件是它们唯一的替代品：
//   判断"他还在不在"从此只有一个来源，没有第二套说法。
//
// 语义分界（WORKORDER §1.2）：
//   Suspect —— 一段时间没听到包。**只允许**用来做界面提示与降级动效。
//   Gone    —— 传输层/大厅**事件**确认离开。**唯一**可以拿来跳过等待的判据。
//
// 因此：Gone 只能由事件置位，任何超时都不许置 Gone。
using System;
using System.Collections.Generic;

namespace Diceomancer.Coop
{
    /// <summary>对端存活状态。唯一权威，唯一出口。</summary>
    public static class PeerHealth
    {
        /// <summary>静默多久算"可疑"。只用于提示，不参与任何等待/放行决策。</summary>
        public const double SuspectSeconds = 8.0;

        private static readonly Dictionary<int, double> _heard = new Dictionary<int, double>();
        private static readonly HashSet<int> _gone = new HashSet<int>();

        /// <summary>某端被确认掉线。幂等：重复 MarkGone 不会重复触发。</summary>
        public static event Action<PeerId, string> OnGone;

        /// <summary>收到任何来自 p 的包时调用（由 CoopRuntime 统一挂钩）。</summary>
        public static void NoteHeard(PeerId p)
        {
            if (p.Value < 0) return;
            _heard[p.Value] = CoopClock.Seconds;
            if (_gone.Remove(p.Value))
            {
                // 又听到他了：说明之前是误判或他重连了。
                if (OnBack != null) OnBack(p);
            }
        }

        /// <summary>某端恢复（重连）。与 OnGone 对称，供界面与模块复位用。</summary>
        public static event Action<PeerId> OnBack;

        /// <summary>距上次听到的秒数；从未听到过返回 PositiveInfinity。</summary>
        public static double SilentFor(PeerId p)
        {
            if (p.Value < 0) return double.PositiveInfinity;
            double t;
            if (!_heard.TryGetValue(p.Value, out t)) return double.PositiveInfinity;
            return CoopClock.Since(t);
        }

        /// <summary>静默超过阈值但尚未确认掉线。仅用于提示。</summary>
        public static bool Suspect(PeerId p)
        {
            if (Gone(p)) return false;
            return SilentFor(p) >= SuspectSeconds;
        }

        /// <summary>已确认掉线。这是唯一允许拿来跳过等待的判据。</summary>
        public static bool Gone(PeerId p)
        {
            return p.Value >= 0 && _gone.Contains(p.Value);
        }

        /// <summary>由事件调用。绝不许由超时调用。</summary>
        public static void MarkGone(PeerId p, string why)
        {
            if (p.Value < 0) return;
            if (!_gone.Add(p.Value)) return;   // 已经记过了
            if (OnGone != null)
            {
                try { OnGone(p, why ?? "未知原因"); }
                catch (Exception e) { if (Error != null) Error("[PeerHealth] OnGone 回调抛异常：" + e); }
            }
        }

        /// <summary>该端回来了（重连成功）。</summary>
        public static void MarkBack(PeerId p)
        {
            if (p.Value < 0) return;
            _gone.Remove(p.Value);
            _heard[p.Value] = CoopClock.Seconds;
        }

        /// <summary>回主菜单 / 换一局时清空。</summary>
        public static void Reset()
        {
            // 只清状态，**不清订阅**：订阅是模块级的一次性挂钩，清掉会让之后的 MarkGone 静默失效。
            _heard.Clear();
            _gone.Clear();
        }

        /// <summary>日志出口，由插件侧挂钩。Core 不直接依赖 BepInEx。</summary>
        public static Action<string> Error;
    }
}
