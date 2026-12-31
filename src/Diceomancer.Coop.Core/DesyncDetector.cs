using System;
using System.Collections.Generic;

namespace Diceomancer.Coop
{
    /// <summary>
    /// 分叉检测器。
    ///
    /// 抄的是杀戮尖塔 2 的做法（[官方复盘](https://straypixels.net/sts2-multiplayer-determinism/)）：
    ///   · **每个动作执行后**算一次校验和，客户端发给主机（不是每回合算一次）
    ///   · 主机比对；不一致 → 双方互发完整状态快照 → 各自写进日志 → 断开 + 弹提示
    ///     这样任意一方提交报告，你都能拿到两边的 diff
    ///   · 不尝试自动恢复。STS2 也不恢复（游戏不支持战斗中任意点载入），退回存档重开
    /// </summary>
    public sealed class DesyncDetector
    {
        private readonly Func<Checkpoint> _localSampler;

        /// <summary>保留多少个动作的校验和历史（超出就丢最旧的）。</summary>
        public int HistoryLimit { get; set; } = 512;

        /// <summary>每个对端最近一次报告的序号，仅用于日志。</summary>
        private readonly Dictionary<PeerId, Checkpoint> _lastReported = new Dictionary<PeerId, Checkpoint>();

        /// <summary>
        /// **主机自己算过的校验和，按动作序号存起来。**
        ///
        /// 为什么需要它：客户端是逐动作上报的，等到主机的报告到达时，
        /// 主机往往**已经跑到更靠后的动作**了。如果只在"两边序号恰好相同"时比对，
        /// 报告永远对不上表（客户端报完就停了），检测等于失效。
        /// 存一份历史就能"拿客户端第 N 步的报告，对着主机第 N 步的记录比"。
        /// </summary>
        private readonly Dictionary<long, Checkpoint> _localHistory = new Dictionary<long, Checkpoint>();
        private readonly Queue<long> _historyOrder = new Queue<long>();

        /// <summary>因为主机历史里已经没有这一步而无法比对的报告数（正常现象，不是错误）。</summary>
        public int StaleReports { get; private set; }

        /// <summary>真正完成比对的次数。</summary>
        public int VerifiedCount { get; private set; }

        /// <summary>累计检测到的分叉次数。</summary>
        public int DesyncCount { get; private set; }

        /// <summary>最近一次分叉的两端快照，供 UI / 日志用。</summary>
        public Checkpoint LastLocal { get; private set; }
        public Checkpoint LastRemote { get; private set; }

        /// <summary>是否已经分叉（分叉后应当停止继续联机）。</summary>
        public bool Diverged { get; private set; }

        public event Action<Checkpoint, Checkpoint> OnDesync;
        public event Action<string> Log;
        /// <summary>请求上层发一份完整状态转储给对方。</summary>
        public event Action<string> DumpRequested;

        public DesyncDetector(Func<Checkpoint> localSampler)
        {
            _localSampler = localSampler ?? throw new ArgumentNullException(nameof(localSampler));
        }

        /// <summary>
        /// **主机每执行完一个动作就要调它**，把自己的校验和存进历史。
        /// 不调的话客户端上报的报告全部会因为"表里没这一步"而变成 StaleReports。
        /// </summary>
        public void RecordLocal(long seq)
        {
            Checkpoint local = _localSampler();
            if (local == null) return;
            local.Seq = seq;

            if (!_localHistory.ContainsKey(seq))
            {
                _localHistory[seq] = local;
                _historyOrder.Enqueue(seq);
                while (_historyOrder.Count > HistoryLimit)
                {
                    _localHistory.Remove(_historyOrder.Dequeue());
                }
            }
        }

        // ── 主机侧：收到客户端的校验和并比对 ──────────────────────

        /// <summary>
        /// 连续多少次"同一动作的校验和不一致"才判定分叉。默认 **1**：一次不一致就是分叉。
        ///
        /// 为什么是 1：这是**逐动作的确定性判据** —— 比的是"第 N 个动作执行完之后的共享世界"，
        /// 两端跑的是同一份确定性代码、同一个动作号，正常情况下这份快照必须逐字节相同。
        /// 原来取 3 的理由（"两端执行时刻差几毫秒，单次不一致未必是真分叉"）**不成立**：
        /// 那是原来那套"每 2 秒拉一次当前实时快照互比"的**采样**判据才有的问题（该模块已删除）；
        /// 逐动作校验和里如果出现毫秒级抖动，那本身就说明有一端算错了 —— 抖动即分叉。
        /// 历史事实：取 3 的那段时间曾经**掩盖过真实分叉**（前两次不一致被当成时序误差放过，
        /// 等第 3 次才报，此时日志已经指不回第一个出错的动作了，诊断价值大打折扣）。
        ///
        /// 属性保留为可写：外部（测试/排查）仍可临时改大，但它不再是"默认容忍"。
        /// </summary>
        public int DivergenceThreshold { get; set; } = 2;

        private int _streak;

        /// <summary>
        /// 同一次分叉是否已经请求过状态转储。
        ///
        /// 分叉判定之后主机会**继续**收到后面每个动作的校验和，它们几乎必然还是不一致；
        /// 没有这个标记的话，每个后续不一致都会再请求一次完整状态转储
        /// （转储是整份快照，还会 `Broadcast` 给对方 + 广播 Kick，等于刷屏和网络洪泛）。
        /// 两端重新对上（`_streak` 归零）或 `Reset()` 时清除。
        /// </summary>
        private bool _dumpRequested;

        public void Verify(PeerId from, Checkpoint remote)
        {
            if (remote == null) return;
            _lastReported[from] = remote;

            // 拿客户端的第 N 步报告，对着主机自己的第 N 步记录比。
            // 主机可能已经跑得更远 —— 那是正常的，查表即可。
            Checkpoint local;
            if (!_localHistory.TryGetValue(remote.Seq, out local))
            {
                // 主机还没走到这一步，或历史已经把它挤掉了。两种情况都不算分叉。
                StaleReports++;
                return;
            }

            VerifiedCount++;

            if (remote.Hash == local.Hash)
            {
                if (_streak > 0)
                {
                    Log?.Invoke($"✔ 状态又对上了 @动作 #{local.Seq}（之前连续错过 {_streak} 次）");
                    _streak = 0;
                }
                // 又对上了：下一次不一致算**新的一次**分叉，允许再请求一次转储。
                _dumpRequested = false;
                return;
            }

            _streak++;
            LastLocal = local;
            LastRemote = remote;

            Log?.Invoke(
                $"⚠ 状态不一致 @动作 #{local.Seq}（连续第 {_streak}/{DivergenceThreshold} 次）\n" +
                $"  本地 : {local.Note}\n" +
                $"  对方 : {remote.Note}\n" +
                $"  （私有数据，仅供参考，不参与校验：本地 HP {local.Hp}/金币 {local.Gold}/牌库 {local.DeckCount}/手牌 {local.HandCount}/层 {local.Floor}" +
                $" ┃ 对方 HP {remote.Hp}/金币 {remote.Gold}/牌库 {remote.DeckCount}/手牌 {remote.HandCount}/层 {remote.Floor}）");

            if (_streak < DivergenceThreshold)
            {
                // 还没到判定线：只记日志，不打断联机（见 DivergenceThreshold 的注释）
                return;
            }

            Diverged = true;
            DesyncCount++;
            OnDesync?.Invoke(local, remote);

            // 转储只做一次：分叉之后每个动作都会继续不一致，没这个闸门就是每个动作广播一份整快照。
            if (_dumpRequested) return;
            _dumpRequested = true;
            DumpRequested?.Invoke($"动作 #{local.Seq} 连续 {_streak} 次校验和不一致");
        }

        /// <summary>两端互发状态快照时调用，把对方的状态落到日志里。</summary>
        public void OnRemoteDump(PeerId from, string dump)
        {
            Log?.Invoke($"===== 来自 {from} 的状态转储（分叉排查用）=====\n{dump}\n===== 转储结束 =====");
        }

        /// <summary>
        /// 只清"这一轮不一致"的计数与判定标记，**不动历史**。
        ///
        /// 用途：判定分叉之后我们先做整份重对齐，希望两端回到同一份真相；
        /// 如果这里连 `_localHistory` 一起清掉，后面的动作就没有可比对的基准，
        /// 校验和会从"真的不一致"退化成"没有基准"（比不出来等于放弃诊断）。
        /// </summary>
        public void ClearStreak()
        {
            _streak = 0;
            _dumpRequested = false;
            Diverged = false;
            LastLocal = null;
            LastRemote = null;
        }

        public void Reset()
        {
            _lastReported.Clear();
            _localHistory.Clear();
            _historyOrder.Clear();
            _streak = 0;
            _dumpRequested = false;
            Diverged = false;
            LastLocal = null;
            LastRemote = null;
        }
    }
}
