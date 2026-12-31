using System;
using System.Collections.Generic;
using System.Text;

namespace Diceomancer.Coop
{
    /// <summary>动作提交种类，决定它走哪条执行路径。</summary>
    public enum ActionStage
    {
        /// <summary>本地动作，已立即在本地生效，等主机确认序号。</summary>
        LocalImmediate = 0,
        /// <summary>主机按到达顺序定序后的权威动作。</summary>
        Ordered = 1,
        /// <summary>序号还没对上，先缓存（Steam P2P 可能乱序）。</summary>
        Buffered = 2
    }

    /// <summary>
    /// 动作日志 —— 取代原来的锁步输入队列。这是"打出去立刻生效"能成立的实现。
    ///
    /// ── 三条不变式 ────────────────────────────────────────────────
    /// 1. **顺序一致**：主机按接收顺序给动作分配序号；非主机严格按序号执行，
    ///    见到空洞就缓存（<see cref="Buffered"/>），绝不抢跑。
    /// 2. **随机一致**：动作自带 seed，由 (runSeed, source, ordinal) 派生，
    ///    **与它在全局序列里排第几位无关**。所以同一个动作在哪台机器、什么时候执行，
    ///    掷出来的骰子都是同一个。
    /// 3. **幂等**：按 (source, ordinal) 去重，重复投递不会执行两次。
    ///
    /// ── 为什么可以"本地先执行" ────────────────────────────────────
    /// 本地动作拿到手就执行，不等主机。它唯一的风险是"执行时看到的全局状态"
    /// 和主机执行时不完全相同。第 2 条把随机部分消掉了，剩下的是效果本身：
    /// 因此游戏适配层必须遵守一条纪律 ——
    /// **动作的负载里要写全它需要的一切（目标 ID、数值），不要在动作内部读取会被别人改的全局可变状态。**
    /// 只要满足这条，先执行、后对齐就是安全的。
    /// </summary>
    public sealed class ActionLog
    {
        private readonly List<GameAction> _applied = new List<GameAction>(256);
        private readonly Dictionary<long, GameAction> _byId = new Dictionary<long, GameAction>();
        /// <summary>按权威序号索引。用来判断"这一步到底执行过没有"。</summary>
        private readonly Dictionary<long, GameAction> _bySeq = new Dictionary<long, GameAction>();

        /// <summary>可重发历史的水位线：小于它的序号已经被裁掉（见 <see cref="ResendHistoryLimit"/>）。</summary>
        private long _oldestResendable;
        private readonly List<GameAction> _pendingOrder = new List<GameAction>(16);
        private readonly Dictionary<long, GameAction> _buffer = new Dictionary<long, GameAction>();
        /// <summary>
        /// 房主侧：按来源暂存 ordinal 跳号的入站动作。
        /// 某个来源缺 ordinal N 时，N+1/N+2… 先放这里，不分配全局 Seq、不提交；
        /// 等 N 真到达并提交后，再从这里按 ordinal 连续放行。不能用“推进 expected”跳过，
        /// 否则迟到的 N 会被当成重复直接提交，造成来源内顺序错乱。
        /// </summary>
        private readonly Dictionary<int, SortedDictionary<int, GameAction>> _ordinalBuffer
            = new Dictionary<int, SortedDictionary<int, GameAction>>();
        /// <summary>同一个来源、同一个 expected 只报一次 ordinal gap，避免重发时刷日志。</summary>
        private readonly HashSet<int> _ordinalGapReported = new HashSet<int>();

        // ── 空洞的显式状态（W9/W10）────────────────────────────────
        // 空洞不是"等一等就好"的东西：它是一格**不会自己到来的序号**。
        // 所以这里把它当成一条挂起的事务来管，生命周期只有两个出口 ——
        //   ① 房主把那一格重发过来 → 填上（AcceptGapRepair）
        //   ② 房主明确回答"我没有这一格" → 放弃，队列继续走（AbandonGap）
        // 两个出口都由**对方的回答**触发；没有任何时间判据参与，也不许有。

        /// <summary>
        /// 下一个期待的权威序号。正常等于 <see cref="Count"/>；
        /// 只有"已放弃的空洞"会让它超过 Count（那一格永远不会来，只能跨过去）。
        /// </summary>
        private long _expectSeq;

        /// <summary>见过的最大权威序号。它大于 _expectSeq ⇒ 中间一定有一格没到。</summary>
        private long _maxSeenSeq = -1;

        /// <summary>已经为哪些 seq 发过重发请求。这是**状态去重**（同一格只问一次），不是计时。</summary>
        private readonly HashSet<long> _gapRequested = new HashSet<long>();

        /// <summary>房主明确说"没有这一格"、被显式跳过的 seq（只留最近 64 条，用于报告/排查）。</summary>
        private readonly List<long> _abandonedSeqs = new List<long>();

        /// <summary>已执行的动作数。正常情况下等于下一个待执行序号。</summary>
        public int Count => _applied.Count;

        public GameAction this[int index] => _applied[index];

        /// <summary>动作落地时触发。<paramref name="stage"/> 告诉游戏层这次是"本地立即生效"还是"权威序对齐后执行"。</summary>
        public event Action<GameAction, ActionStage> ActionApplied;

        /// <summary>
        /// **动作真正执行完毕之后**触发（不是提交、不是入队、不是开始执行）。
        ///
        /// 为什么必须单独有它：<see cref="ActionApplied"/> 是"开始执行"的通知，
        /// 它的订阅者（游戏适配层）会在这里把动作交给游戏跑起来；只有等它**返回**，
        /// 这条动作才真的在本机生效。逐动作校验和必须挂在这个时刻之后采 ——
        /// 早一步采，取到的是"上一条动作执行完、这一条还没执行"的状态，
        /// 和对端（它等重放完才采）永远差一条。
        ///
        /// 参数就是刚执行完的那条动作，<see cref="GameAction.Seq"/> 是它的权威序号，
        /// 调用方不必再用"日志里最后一条"去猜。
        /// </summary>
        public event Action<GameAction> Applied;

        /// <summary>
        /// 本地**已经执行到**的权威序号（-1 = 一条都还没执行）。
        ///
        /// 用途：给"本地直接执行、没走 Applied 链"的动作做兜底采样，
        /// 以及给 <see cref="DesyncDetector"/> 的无参采样器做"当前该采哪一格"的判据。
        /// 这条水位线只跟着真实执行推进，和任何计时无关。
        /// </summary>
        public long MaxAppliedSeq { get; private set; } = -1;

        /// <summary>主机侧：新动作拿到权威序号时触发，用于向客户端下发。</summary>
        public event Action<GameAction> ActionOrdered;

        /// <summary>客户端侧：序号空洞被填上、缓冲区的动作开始放行时触发。</summary>
        public event Action<int> BufferReleased;

        public event Action<string> Log;

        /// <summary>已经本地执行但还没等到主机确认的动作数。</summary>
        public int PendingOrderCount => _pendingOrder.Count;

        /// <summary>0.4.6.34：LinkRestored 重发用（只读视图；元素就是原 GameAction）。</summary>
        public IReadOnlyList<GameAction> PendingOrder => _pendingOrder;

        /// <summary>因为序号对不上而暂存的动作数。持续大于 0 说明有丢包。</summary>
        public int BufferedCount => _buffer.Count;

        /// <summary>
        /// 序号空洞：队首最小的待执行序号 与 <see cref="NextExpectedSeq"/> 之间的距离。
        /// 注意不是 "<see cref="Count"/> 的差" —— 空洞被房主明确判"没有"而放弃之后，
        /// <see cref="NextExpectedSeq"/> 会越过 <see cref="Count"/>，那一段永远是空的。
        /// </summary>
        public int GapSize { get; private set; }

        /// <summary>缓冲区容量上限。没有上限的话，一个永不到来的空洞会把内存吃到 OOM。</summary>
        public const int MaxBuffered = 512;
        /// <summary>单个来源最多暂存多少个高于 expected 的 ordinal 动作（防 OOM）。</summary>
        public const int MaxOrdinalBuffered = 256;

        /// <summary>因缓冲已满而被拒收的动作数（累计，不是每秒计数）。</summary>
        public int BufferOverflowCount { get; private set; }
        /// <summary>房主侧暂存的 ordinal 缺口动作数。</summary>
        public int OrdinalBufferedCount
        {
            get
            {
                int n = 0;
                foreach (var kv in _ordinalBuffer) n += kv.Value.Count;
                return n;
            }
        }

        /// <summary>下一个期待的权威序号（&gt;= <see cref="Count"/>）。</summary>
        public long NextExpectedSeq => _expectSeq;

        /// <summary>
        /// 房主**还留着、能重发**的历史条数上限。
        ///
        /// 注意这和 <see cref="MaxBuffered"/> 不是一回事：那个是"堵在门口等前序"
        /// 的缓冲上限（512 条），这个是"事后还能倒查并重发"的历史深度。
        ///
        /// 为什么要有上限：`_bySeq` 原来是无界增长的，一局打几小时会把每条动作用的
        /// 对象和负载全留在内存里。上限之后，太老的格就问不到了，回答
        /// <see cref="GapAskKind.Unknown"/>，由上层走"整份重对齐"那条路 —— 那本来就
        /// 是比"翻出一条十年前的命令重放一遍"更靠谱的修法。
        ///
        /// 4096 条的余量非常大：正常的一次补洞在**下一个包到达时**就会发起（毫秒级），
        /// 要用掉 4096 格得是掉线几分钟之后才重连的场景，那种场景本来就该整份重对齐。
        /// </summary>
        public const int ResendHistoryLimit = 65536;

        /// <summary>还能从历史里翻到的最小序号（&lt; 它的都已被裁掉）。</summary>
        public long OldestResendableSeq => _oldestResendable;

        /// <summary>
        /// 历史被裁剪时触发（裁到、以及裁掉了多少条）。
        ///
        /// 为什么要报出来：裁剪是"这条序号以后再也补不回来"的唯一原因之一。
        /// 真实联机上如果出现"补不回某个洞"，第一件事就是查这个事件有没有响过 ——
        /// 响过就是被裁的锅（把上限调大），没响过就说明是房主那边真的重开过。
        /// 没有这条记录，这两种原因在日志里长得一模一样。
        /// </summary>
        public event Action<long, int> HistoryTrimmed;

        /// <summary>被房主明确判定"没有这一格"而跳过的空洞数。&gt; 0 = 历史已确定分叉。</summary>
        public int AbandonedGapCount => _abandonedSeqs.Count;

        /// <summary>已放弃的 seq，用于排查/上报（只保留最近 64 条）。</summary>
        public IReadOnlyList<long> AbandonedSeqs => _abandonedSeqs;

        /// <summary>
        /// 出现序号空洞、需要房主重发缺失的那一格时触发，参数是**缺失的 seq**。
        ///
        /// 会话层接上它即可（房主侧回答见 <see cref="TryGetBySeq"/>，客机侧收口见
        /// <see cref="AcceptGapRepair"/> / <see cref="AbandonGap"/>）：
        /// <c>Log.GapRepairRequested += seq =&gt; session.SendGuaranteed(NetMsg.ActionGap, ...)</c>
        /// </summary>
        public event Action<long> GapRepairRequested;

        /// <summary>房主明确回答"没有这一格"、空洞被放弃时触发，参数是 seq。这条必须上报。</summary>
        public event Action<long> GapAbandoned;

        /// <summary>
        /// 每个来源期待的下一个 ordinal。
        ///
        /// 用途是**检测"漏收/乱序/伪造"**：正常情况下收到 source=X 的动作时，
        /// ordinal 必须等于上一次收到的 +1。跳号说明中间的动作丢了 ——
        /// 这时不能假装无事发生（否则两端分叉而你不知道为什么）。
        /// 重复投递（ordinal 小于期待值）由幂等去重静默处理。
        /// </summary>
        private readonly Dictionary<int, int> _expectedOrdinal = new Dictionary<int, int>();

        /// <summary>检测到的 ordinal 跳号次数。</summary>
        public int OrdinalGapCount { get; private set; }

        /// <summary>ordinal 跳号时触发：(来源, 期待值, 实际值)。</summary>
        public event Action<PeerId, int, int> OrdinalGapDetected;

        /// <summary>当前期待的某个来源的下一个 ordinal。</summary>
        public int ExpectedOrdinalOf(int source)
        {
            int v;
            return _expectedOrdinal.TryGetValue(source, out v) ? v : 0;
        }

        /// <summary>登记一个"非网络"来源的 ordinal 起点（例如本地玩家）。</summary>
        public void SeedOrdinal(int source, int nextOrdinal) => _expectedOrdinal[source] = nextOrdinal;

        /// <summary>记录/校验 ordinal 的连续性。返回 true 表示连续（可以继续执行）。</summary>
        private bool TrackOrdinal(GameAction action)
        {
            int expected = ExpectedOrdinalOf(action.Source);

            if (action.Ordinal < expected)
            {
                // 比期待的小：重复投递，由 _byId 幂等处理
                return true;
            }

            if (action.Ordinal > expected)
            {
                OrdinalGapCount++;
                Log?.Invoke($"[ActionLog] ⚠ {action.SourcePeer} 的 ordinal 跳号：期待 {expected}，收到 {action.Ordinal}。" +
                            "中间的动作可能丢了 —— 两端即将分叉。");
                OrdinalGapDetected?.Invoke(action.SourcePeer, expected, action.Ordinal);
                _expectedOrdinal[action.Source] = action.Ordinal + 1;
                return false;
            }

            _expectedOrdinal[action.Source] = expected + 1;
            return true;
        }

        // ── 入口 ──────────────────────────────────────────────────

        /// <summary>
        /// 本地动作：立刻执行，同时返回它，交给调用方广播出去。
        /// 主机直接在本地定序；客户端先执行、等主机回填序号。
        /// </summary>
        public void SubmitLocal(GameAction action, bool isHost)
        {
            if (action == null) return;
            if (_byId.ContainsKey(action.IdKey)) return;   // 幂等

            if (isHost)
            {
                // 房主自己的来源 ordinal 也要推进 expectedOrdinal：
                // 否则它永远停在 SeedOrdinal 的 0，CoopRuntime 的本地 ordinal 前置校验
                // 在房主第二个动作起就会拒绝自己（0.4.6.34）。
                TrackOrdinal(action);
                action.Seq = _expectSeq;
                Commit(action);
                ActionApplied?.Invoke(action, ActionStage.Ordered);
                NoteApplied(action);
                ActionOrdered?.Invoke(action);
                ReleaseBuffer();
            }
            else
            {
                // 客户端：**只登记，不执行**。
                // 执行要等主机把权威序号发回来（见 ActionLog.ReceiveOrdered）。
                // 提前执行会占掉一个"并不属于它"的历史位置，把主机的动作挤掉。
                TrackOrdinal(action);
                action.Seq = -1;
                _byId[action.IdKey] = action;
                _pendingOrder.Add(action);
            }
        }

        /// <summary>
        /// 收到主机广播的权威动作。非主机必须严格按 seq 顺序执行。
        /// </summary>
        public void ReceiveOrdered(GameAction action)
        {
            if (action == null) return;

            // 已经在**权威序号**上执行过这一步 → 重复投递，丢掉。
            // ⚠ 注意：这里不能只查 _byId。客户端提交本地动作时只做"登记"、不执行，
            //   它已经在 _byId 里了；主机把定序回传时若按 _byId 判"已执行"就会永远不执行。
            //   所以判据是"这个序号上有没有执行过的动作"，而 _bySeq 只在真正执行时才写入。
            if (_bySeq.ContainsKey(action.Seq))
            {
                Log?.Invoke($"[ActionLog] 序号 {action.Seq} 已有动作，丢弃重复投递 {action}");
                return;
            }

            GameAction existing;
            if (_byId.TryGetValue(action.IdKey, out existing) && existing.Seq >= 0)
            {
                // 真正执行过的本地动作被回传 → 只更新序号元数据
                existing.Seq = action.Seq;
                _pendingOrder.RemoveAll(a => a.IdKey == action.IdKey);
                return;
            }

            // 这一格已经被放弃过（房主说过"我没有"）。它再迟到也不能往队尾塞 ——
            // _applied 的顺序就是历史，塞进去两端立刻分叉。
            if (action.Seq >= 0 && action.Seq < _expectSeq)
            {
                Log?.Invoke($"[ActionLog] ⚠ seq {action.Seq} 落在已放弃的空洞里，迟到到达也不再执行 {action}");
                return;
            }

            if (action.Seq > _expectSeq)
            {
                // 有空洞：先缓存，等前面的到齐。绝不抢跑，否则两端状态会分叉。
                BufferGap(action);
                return;
            }

            // 注意：不能用 action.Seq < expected 判"过期"。若本机有"尚未执行的本地登记"
            // （Seq = -1）占位，主机的第 0 步会小于 expected，会被误丢。
            // 真正的重复判断由上面的 _bySeq 负责。
            _pendingOrder.RemoveAll(a => a.IdKey == action.IdKey);
            Commit(action);
            ActionApplied?.Invoke(action, ActionStage.Ordered);
            NoteApplied(action);
            ReleaseBuffer();
        }

        /// <summary>
        /// 本地动作已执行完，通知日志它被**本地立即执行**了。
        ///
        /// 与 <see cref="ReceiveOrdered"/> 的区别：这条动作已经在游戏里生效，
        /// 日志只是登记它占的序号位置，**不会再触发一次执行**。
        /// </summary>
        public void MarkLocallyExecuted(GameAction action)
        {
            if (action == null) return;
            if (_byId.ContainsKey(action.IdKey)) return;
            action.Seq = _expectSeq;
            _byId[action.IdKey] = action;
            _bySeq[action.Seq] = action;
            _applied.Add(action);
            if (action.Seq >= _expectSeq) _expectSeq = action.Seq + 1;
            if (action.Seq > _maxSeenSeq) _maxSeenSeq = action.Seq;
            TrimResendHistory();

            // 调用方在进来之前就已经把动作交给游戏执行完了（见 CoopRuntime.ExecuteHere），
            // 所以这里登记完序号就可以通知采样：Seq 已经是权威序号，不是猜出来的位置。
            NoteApplied(action);
        }

        /// <summary>
        /// 执行一条远端动作。**这是远端动作的标准入口。**
        ///
        /// ── 为什么这里不需要"重排/回滚/重放" ──────────────────────
        /// 因为**排序是确定的**：动作顺序由主机分配并广播，广播正常就一定能定出先后。
        /// 接收即执行 —— **执行顺序就等于收到顺序**，主机按定序广播，两端自然一致。
        ///
        /// 真正会出问题的不是顺序，是**结算延迟**：打牌要播动画、要逐张结算，
        /// 所以一条动作可能等一段时间才生效，期间状态已经被别人的动作改了。
        /// 那件事由执行层的前置条件检查负责（返回 <c>ExecuteOutcome.Discarded</c> 退回）。
        ///
        /// 这里保留的"空洞缓存"只用于一种情况：包真的乱序到达（UDP 丢包/重发）。
        /// </summary>
        public void ApplyOrdered(GameAction action)
        {
            if (action == null) return;

            // 自己已经执行过的那条，只登记位置，不再执行
            if (_byId.ContainsKey(action.IdKey))
            {
                Log?.Invoke($"[ActionLog] {action} 已在本地执行过，跳过");
                return;
            }

            // 已经在这个序号上执行过 → 重复投递
            if (_bySeq.ContainsKey(action.Seq))
            {
                Log?.Invoke($"[ActionLog] 序号 {action.Seq} 已有动作，丢弃重复投递 {action}");
                return;
            }

            if (action.Seq >= 0 && action.Seq < _expectSeq)
            {
                Log?.Invoke($"[ActionLog] ⚠ seq {action.Seq} 落在已放弃的空洞里，迟到到达也不再执行 {action}");
                return;
            }

            if (action.Seq > _expectSeq)
            {
                BufferGap(action);
                return;
            }

            Commit(action);
            ActionApplied?.Invoke(action, ActionStage.Ordered);
            NoteApplied(action);
            ReleaseBuffer();
        }

        /// <summary>按 (来源, 序号) 取动作，用于客户端的"等定序再执行"路径。</summary>
        public bool TryGet(PeerId source, int ordinal, out GameAction action)
        {
            long key = ((long)source.Value << 32) ^ (uint)ordinal;
            return _byId.TryGetValue(key, out action);
        }

        /// <summary>
        /// 主机收到远端玩家的动作。主机的序号**就是接收顺序**，不需要任何协商。
        /// </summary>
        public void ReceiveFromPeer(GameAction action)
        {
            if (action == null) return;
            if (_byId.ContainsKey(action.IdKey)) return;
            int expected = ExpectedOrdinalOf(action.Source);
            if (action.Ordinal > expected)
            {
                BufferOrdinal(action, expected);
                return;
            }
            if (action.Ordinal < expected)
            {
                Log?.Invoke($"[ActionLog] ⚠ 丢弃迟到的 {action.SourcePeer}#{action.Ordinal}（期待 #{expected}）：" +
                            "高号动作已被接收，低号动作不能倒插提交");
                return;
            }

            AcceptFromPeer(action);
            DrainOrdinalBuffer(action.Source);
        }

        /// <summary>房主接受一条来源内 ordinal 连续的动作，并给它分配全局 Seq。</summary>
        private void AcceptFromPeer(GameAction action)
        {
            _expectedOrdinal[action.Source] = ExpectedOrdinalOf(action.Source) + 1;
            _ordinalGapReported.Remove(action.Source);
            action.Seq = _expectSeq;
            Commit(action);
            ActionApplied?.Invoke(action, ActionStage.Ordered);
            NoteApplied(action);
            ActionOrdered?.Invoke(action);
            ReleaseBuffer();
        }

        /// <summary>房主侧：暂存来源内 ordinal 跳号的动作，不提交、不分配 Seq。</summary>
        private void BufferOrdinal(GameAction action, int expected)
        {
            SortedDictionary<int, GameAction> perSource;
            if (!_ordinalBuffer.TryGetValue(action.Source, out perSource))
            {
                perSource = new SortedDictionary<int, GameAction>();
                _ordinalBuffer[action.Source] = perSource;
            }

            if (perSource.Count >= MaxOrdinalBuffered && !perSource.ContainsKey(action.Ordinal))
            {
                BufferOverflowCount++;
                Log?.Invoke($"[ActionLog] ✖ {action.SourcePeer} 的 ordinal 缺口缓冲已满" +
                            $"（{perSource.Count}/{MaxOrdinalBuffered}），拒收 #{action.Ordinal}；等待缺的 #{expected}");
                return;
            }

            perSource[action.Ordinal] = action;
            if (_ordinalGapReported.Add(action.Source))
            {
                OrdinalGapCount++;
                Log?.Invoke($"[ActionLog] ⚠ {action.SourcePeer} 的 ordinal 跳号：期待 #{expected}，收到 #{action.Ordinal}；" +
                            "已暂存高号动作，不推进 expected，等缺失动作到达或重连重发");
                OrdinalGapDetected?.Invoke(action.SourcePeer, expected, action.Ordinal);
            }
        }

        /// <summary>缺失动作到达后，按 ordinal 把暂存的连续动作放行。</summary>
        private void DrainOrdinalBuffer(int source)
        {
            SortedDictionary<int, GameAction> perSource;
            if (!_ordinalBuffer.TryGetValue(source, out perSource)) return;

            while (perSource.Count > 0)
            {
                int expected = ExpectedOrdinalOf(source);
                GameAction next;
                if (!perSource.TryGetValue(expected, out next)) break;
                perSource.Remove(expected);
                if (next == null || _byId.ContainsKey(next.IdKey)) continue;
                AcceptFromPeer(next);
            }
            if (perSource.Count == 0) _ordinalBuffer.Remove(source);
        }

        /// <summary>把缓冲区里连续的动作用链式放行。返回放行了几个。</summary>
        private int ReleaseBuffer()
        {
            int released = 0;
            while (_buffer.Count > 0)
            {
                GameAction next = null;
                foreach (var kv in _buffer)
                {
                    if (kv.Value.Seq == _expectSeq) { next = kv.Value; break; }
                }
                if (next == null) break;

                _buffer.Remove(next.IdKey);
                Commit(next);
                ActionApplied?.Invoke(next, ActionStage.Ordered);
                NoteApplied(next);
                released++;
            }

            if (released > 0) BufferReleased?.Invoke(released);

            // 放完之后再看一眼队首是不是还缺。空洞的判定与报告都集中在这里，
            // 这样"缓冲里一条都没有、只有 seq 跳过"（缓存上限拒收过）也不会被漏掉。
            CheckGap();
            return released;
        }

        /// <summary>
        /// 把一个"序号还不到"的动作放进缓冲，并立刻把空洞变成一条**显式事务**：
        /// 报告一次（同一格只报一次，不刷屏）+ 请房主重发缺失的那一格。
        /// </summary>
        private void BufferGap(GameAction action)
        {
            if (action.Seq > _maxSeenSeq) _maxSeenSeq = action.Seq;

            if (_buffer.Count >= MaxBuffered)
            {
                // 没有上限的话，一个永不到来的空洞会把后面所有动作攒到 OOM。
                // 拒收而不是丢最旧的：最旧的那条离空洞最近，正是最可能被连锁放行的那一格。
                BufferOverflowCount++;
                Log?.Invoke($"[Coop] ✖ 缓冲区已满（{_buffer.Count}/{MaxBuffered}，累计拒收 {BufferOverflowCount} 条）：" +
                            $"拒收 seq {action.Seq} {action}。空洞 {_expectSeq} 修好之前不放行任何东西");
                // 这一条没进缓冲，但它的序号已经"见过"了：空洞判定仍然成立，
                // 队列前几格补上之后，它会作为新的队首空洞被重新请求回来。
                CheckGap();
                return;
            }

            _buffer[action.IdKey] = action;
            CheckGap();
        }

        /// <summary>
        /// 把"当前空洞"算清楚并**报告一次**。
        ///
        /// 判据只有状态：<c>_maxSeenSeq &gt; _expectSeq</c> ⇒ 缺的就是 _expectSeq 这一格。
        /// 同一个空洞只请求/告警一次（<see cref="_gapRequested"/> 状态去重），
        /// 所以缓冲每多攒一条不会把日志刷屏，也不会每帧重发一次请求。
        /// </summary>
        private void CheckGap()
        {
            // 顺便找出缓冲里最小的一格，用来在日志里说明"缺的这格紧挨着谁"。
            long minBuffered = long.MaxValue;
            GameAction nearest = null;
            foreach (var kv in _buffer)
            {
                long s = kv.Value.Seq;
                if (s >= 0 && s < minBuffered) { minBuffered = s; nearest = kv.Value; }
            }

            long head = minBuffered == long.MaxValue
                ? (_maxSeenSeq < 0 ? _expectSeq : _maxSeenSeq + 1)
                : minBuffered;
            GapSize = head <= _expectSeq ? 0 : (int)(head - _expectSeq);

            if (_maxSeenSeq <= _expectSeq)
            {
                // 队首就是期待的那一格：没有空洞。顺手把已经越过的请求记录修剪掉。
                _gapRequested.RemoveWhere(s => s < _expectSeq);
                return;
            }

            long missing = _expectSeq;
            if (!_gapRequested.Add(missing)) return;   // 同一格已经问过：不重复问、不重复刷屏

            string where = nearest != null
                ? $"紧挨着的是 {nearest.SourcePeer} 的 #{nearest.Ordinal}（seq {nearest.Seq}）"
                : "后面没有可参照的动作";

            Log?.Invoke($"[Coop] ✖ 序号空洞：缺 seq {missing}，{where}，已缓冲 {_buffer.Count} 条 " +
                        $"→ 向房主显式请求重发这一格（在拿到回答之前不放行任何动作）");
            GapRepairRequested?.Invoke(missing);
        }

        /// <summary>房主侧：按权威序号取动作，用于回答客户端的重发请求。</summary>
        public bool TryGetBySeq(long seq, out GameAction action)
            => _bySeq.TryGetValue(seq, out action);

        /// <summary>房主当前已经分配过的最大全局 Seq（-1 = 还没有动作）。</summary>
        public long HeadSeq => _maxSeenSeq;

        /// <summary>仍可从历史补发的起点（别名，语义同 <see cref="OldestResendableSeq"/>）。</summary>
        public long MinRetainedSeq => _oldestResendable;

        /// <summary>
        /// 取一段连续全局序号的历史动作（用于 Reconnect/Range 补发）。
        /// 结果按 seq 升序；窗口为空、越界或已被裁掉的条目会跳过。
        /// 调用方负责限制窗口大小（例如一次最多 64 条）并按协议装进 Range 报文。
        /// </summary>
        public int TryGetRange(long fromSeq, long toSeq, List<GameAction> results)
        {
            if (results == null) throw new ArgumentNullException(nameof(results));
            results.Clear();
            if (fromSeq < 0) fromSeq = 0;
            long last = Math.Min(toSeq, _maxSeenSeq);
            if (last < fromSeq) return 0;
            for (long seq = fromSeq; seq <= last; seq++)
            {
                GameAction action;
                if (_bySeq.TryGetValue(seq, out action) && action != null) results.Add(action);
            }
            return results.Count;
        }

        /// <summary>
        /// 客机侧：房主把缺失的那一格重发过来了。
        ///
        /// 这里**不复制**接收逻辑，直接走 <see cref="ReceiveOrdered"/> ——
        /// 顺序、幂等、连锁放行都由它保证，补回来的一格和正常到达完全同一条路。
        /// </summary>
        public void AcceptGapRepair(GameAction action)
        {
            if (action == null) return;
            _gapRequested.Remove(action.Seq);
            Log?.Invoke($"[Coop] ✔ 空洞已补：收到房主重发的 seq {action.Seq} {action}");
            ReceiveOrdered(action);
        }

        /// <summary>
        /// 客机侧：房主**明确回答**它也没有这一格（已过保留窗口）。
        ///
        /// 这时候唯一的正确做法是放弃这一格并大声报告，让队列继续走 ——
        /// 否则就是一个"永远没人来修"的静默卡死。
        /// 放弃 = 历史从这里起**确定**分叉，所以必须同时抬高告警级别。
        /// 触发条件是"收到回答"，不是超时；反过来说，没收到回答就永远不放弃。
        /// </summary>
        public void AbandonGap(long seq, string reason)
        {
            if (seq != _expectSeq)
            {
                Log?.Invoke($"[ActionLog] 忽略对 seq {seq} 的放弃回答：当前队首空洞是 {_expectSeq}");
                return;
            }

            if (!_gapRequested.Contains(seq))
            {
                Log?.Invoke($"[ActionLog] ⚠ seq {seq} 的放弃回答来得很意外（本机没有发出过请求），仍按放弃处理");
            }

            _abandonedSeqs.Add(seq);
            if (_abandonedSeqs.Count > 64) _abandonedSeqs.RemoveAt(0);
            _expectSeq = seq + 1;          // 跨过这一格：队列从下一格继续
            _gapRequested.Remove(seq);

            Log?.Invoke($"[Coop] ✖ 序号空洞已放弃：房主回答没有 seq {seq}（{reason}）。" +
                        $"这一格永远不会补上，两端历史从这里起确定分叉（累计放弃 {_abandonedSeqs.Count} 格）；" +
                        "队列继续执行，但这条必须报给开发");
            GapAbandoned?.Invoke(seq);

            ReleaseBuffer();               // 让被堵住的整段立刻走起来
        }

        /// <summary>
        /// 记一笔"这条动作已经执行完毕"：推进水位线并通知采样方。
        ///
        /// 所有执行路径（本地提交、按序应用、缓冲放行、本地直接执行）都必须经过这里，
        /// 这样"采哪一格"只有一个答案 —— 刚执行完的那一条。
        /// </summary>
        private void NoteApplied(GameAction action)
        {
            if (action == null) return;
            if (action.Seq > MaxAppliedSeq) MaxAppliedSeq = action.Seq;
            Applied?.Invoke(action);
        }

        private void Commit(GameAction action)
        {
            _byId[action.IdKey] = action;
            _bySeq[action.Seq] = action;
            _applied.Add(action);
            if (action.Seq >= _expectSeq) _expectSeq = action.Seq + 1;
            if (action.Seq > _maxSeenSeq) _maxSeenSeq = action.Seq;
            TrimResendHistory();
        }

        /// <summary>
        /// 裁掉太老的可重发历史。**只动重发索引，不动执行历史** ——
        /// `_applied` / `HistoryHash()` 必须保持完整，否则两端摘要立刻不相等。
        ///
        /// 用"水位线往前扫"而不是"每次排序截断"：每条序号只会被删一次，
        /// 摊到每步就是 O(1)。只有 `_bySeq` 超出上限时才触发，正常一局碰不到几次。
        /// </summary>
        private void TrimResendHistory()
        {
            if (_bySeq.Count <= ResendHistoryLimit) return;

            long cut = _expectSeq - ResendHistoryLimit;
            if (cut <= _oldestResendable) return;

            for (long seq = _oldestResendable; seq < cut; seq++) _bySeq.Remove(seq);
            int removed = (int)(cut - _oldestResendable);
            _oldestResendable = cut;
            HistoryTrimmed?.Invoke(cut, removed);
        }

        /// <summary>动作是否已经在日志里（幂等判据）。</summary>
        public bool Contains(PeerId source, int ordinal)
            => _byId.ContainsKey(((long)source.Value << 32) ^ (uint)ordinal);

        /// <summary>
        /// 本地动作的序号被主机改写了。
        /// 只影响日志元数据与后续动作的显示位置，**不影响任何已执行的效果** ——
        /// 因为动作的随机结果由它自己的 seed 决定，与序号无关。
        /// </summary>
        public void OnLocalOrderConfirmed(PeerId source, int ordinal, long seq)
        {
            long key = ((long)source.Value << 32) ^ (uint)ordinal;
            GameAction a;
            if (!_byId.TryGetValue(key, out a)) return;
            if (a.Seq != seq)
            {
                Log?.Invoke($"[ActionLog] 本地动作 {source}#{ordinal} 被主机定序为 {seq}（本地曾按位置执行）");
            }
            a.Seq = seq;
            _pendingOrder.RemoveAll(x => x.IdKey == key);
        }

        /// <summary>当前历史的摘要。两端每一步都必须相等。</summary>
        public ulong HistoryHash()
        {
            var h = Checkpoint.Hasher.Create();
            for (int i = 0; i < _applied.Count; i++)
            {
                GameAction a = _applied[i];
                h.Add(i); h.Separator();
                h.Add(a.Source); h.Separator();
                h.Add(a.Ordinal); h.Separator();
                h.Add(a.Seed); h.Separator();
                h.Add(a.Kind); h.Separator();
                for (int j = 0; j < a.Payload.Length; j++) h.Add(a.Payload[j]);
                h.Separator();
            }
            return h.Finish();
        }

        /// <summary>导出最近 n 个动作，用于分叉排查。两端 diff 这个即可。</summary>
        public string DumpRecent(int n = 32)
        {
            var sb = new StringBuilder();
            int from = Math.Max(0, _applied.Count - n);
            sb.AppendLine($"# 动作日志（最后 {_applied.Count - from} / 共 {_applied.Count}）");
            for (int i = from; i < _applied.Count; i++)
            {
                sb.Append(i).Append(": ").Append(_applied[i]).AppendLine();
            }
            if (_buffer.Count > 0)
            {
                sb.AppendLine($"# 缓冲区（{_buffer.Count} 个待放行，上限 {MaxBuffered}）：");
                foreach (var kv in _buffer) sb.AppendLine("  " + kv.Value);
            }
            if (_abandonedSeqs.Count > 0)
            {
                sb.Append("# 已放弃的空洞（").Append(_abandonedSeqs.Count).AppendLine(" 格，历史从这些位置起确定分叉）：");
                for (int i = 0; i < _abandonedSeqs.Count; i++)
                    sb.Append("  seq ").Append(_abandonedSeqs[i]).AppendLine();
            }
            return sb.ToString();
        }

        public void Reset()
        {
            _applied.Clear();
            _byId.Clear();
            _bySeq.Clear();
            _pendingOrder.Clear();
            _buffer.Clear();
            _ordinalBuffer.Clear();
            _ordinalGapReported.Clear();
            _expectedOrdinal.Clear();
            OrdinalGapCount = 0;
            GapSize = 0;
            _expectSeq = 0;
            _maxSeenSeq = -1;
            _gapRequested.Clear();
            _abandonedSeqs.Clear();
            BufferOverflowCount = 0;
            MaxAppliedSeq = -1;
        }

        /// <summary>只读视图，给状态采样器用（避免每次采样都拷贝整个列表）。</summary>
        public IReadOnlyList<GameAction> Snapshot() => new ReadOnlyView(this);

        private sealed class ReadOnlyView : IReadOnlyList<GameAction>
        {
            private readonly ActionLog _log;
            public ReadOnlyView(ActionLog log) { _log = log; }
            public GameAction this[int index] => _log[index];
            public int Count => _log.Count;
            public IEnumerator<GameAction> GetEnumerator()
            {
                for (int i = 0; i < _log.Count; i++) yield return _log[i];
            }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
