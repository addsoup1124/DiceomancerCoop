using System;
using System.Collections.Generic;
using System.Text;

// ⚠ Runtime 上有一个叫 Visibility 的属性（类型 VisibilityMap），会和同名枚举冲突。
// 用别名把枚举固定下来，属性名与文档保持一致。
using Visibility = Diceomancer.Coop.Visibility;

namespace Diceomancer.Coop
{
    // 注意：IActionExecutor 与 ExecutionContext 都定义在 GameAdapter.cs，这里不要重复定义。

    /// <summary>
    /// 联机中枢。把会话、动作日志、一局随机、分叉检测串起来。
    ///
    /// 与上一版的区别（就是你要的三条）：
    ///   · 随机数：一局一个种子，动作自带派生种子，**没有任何随机数网络往返**
    ///   · 时序：不是回合制、不是锁步。本地动作立即执行，主机负责定序，两端按序号收敛
    ///   · 传输：可换 LiteNetLib（IP 直连）或 Steam（好友大厅 P2P）
    /// </summary>
    public sealed class CoopRuntime
    {
        public CoopSession Session { get; }
        public ActionLog Log { get; }
        public RunRandom Random { get; private set; }
        public DesyncDetector Desync { get; }
        public ActionScopedRandom ScopedRandom { get; } = new ActionScopedRandom();

        /// <summary>全局世界流（见 <see cref="RunRandom.World"/>）。没有会话时为 null。</summary>
        public StreamRandom WorldRandom => Random?.World;

        /// <summary>
        /// 难度/数值缩放。开局按玩家数确定一次，**中途有人掉线也不改**。
        /// "打出 N 张牌怪会主动攻击"这类阈值的 N 从这里取。
        /// </summary>
        public DifficultyProfile Difficulty { get; private set; }

        /// <summary>
        /// 可见性登记。判据是"有没有别人看得见、有没有别人能改它"，
        /// 不是"属不属于我"。见 [SyncModel.cs](SyncModel.cs) 的注释。
        /// </summary>
        public VisibilityMap Visible { get; } = new VisibilityMap();

        /// <summary>
        /// 位置感知。**"一起打还是各打各的"、篝火能不能给对方回血、商店能不能交互，全靠它。**
        /// 位置是共享可见的；地图触发进度是私有的 —— 两者不是一回事。
        /// </summary>
        public PresenceTracker Presence { get; } = new PresenceTracker();

        /// <summary>多人遭遇的加入窗口。解决"一个人进去了、另一个还在路上"。</summary>
        public EncounterCoordinator Encounters { get; } = new EncounterCoordinator();

        /// <summary>游戏适配层。没接之前，联机会话能建立但动作只在本地执行。</summary>
        public IActionExecutor Executor { get; set; }
        public IGameActionCodec Codec { get; set; }
        public IGameStateProvider StateProvider { get; set; }

        public event Action<string> OnLog;
        public event Action<string> OnWarning;
        public event Action<string> OnError;

        /// <summary>
        /// 收到了一条**可靠通道**报上来的对端状态（<see cref="PeerPresence"/>）。
        ///
        /// 存在的理由只有一个：`Down` 必须能被回合闸门**当场**看到（用户 m00001）。
        /// 监听方必须是幂等的 —— 同一份报文可能被重发、也可能被主机转手。
        /// </summary>
        public event Action<PeerPresence> PresenceApplied;
        /// <summary>发生分叉。上层应当弹提示并断开。</summary>
        public event Action<Checkpoint, Checkpoint> OnDesync;
        /// <summary>
        /// 在采逐动作校验和（PublishCheckpoint）之前触发。插件在这里把“进战前暂存、还没回放”的
        /// 敌人 HP 操作全部落完，避免第一个动作的校验和采到“暂存只回放了一部分”的中间态
        /// （r29 @#282：A 刚生成敌人时本地 122/126，对方 B 已经是 89/126，下一动作才追上）。
        /// </summary>
        public event Action BeforeCheckpointSample;

        public bool IsHost => Session?.IsHost ?? false;
        public PeerId LocalPeer => Session?.LocalPeer ?? PeerId.None;

        /// <summary>
        /// 房间里现在有谁（座位号，含主机，已排序）。
        ///
        /// 三人以上时不能再用"自己 + 主机 = 2"来推人数 —— 客户端根本不知道第三个人存在，
        /// 所以名单统一由主机维护、每次有人进出的就广播一次。
        /// </summary>
        public readonly List<int> Roster = new List<int>();

        /// <summary>名单变了（有人进出）。UI 收到就重画。</summary>
        public event Action RosterChanged;

        /// <summary>主机侧已知的客户端座位号（不带自己）。</summary>
        private readonly HashSet<int> _hostPeers = new HashSet<int>();

        /// <summary>房间里的人数（含自己）。名单还没到时就退回传输层给的数字。</summary>
        public int RosterCount => Roster.Count > 0 ? Roster.Count : Math.Max(1, Session?.PlayerCount ?? 1);

        private void ApplyRoster(int[] peers)
        {
            if (peers == null) return;
            var sorted = new List<int>(peers);
            sorted.Sort();
            if (sorted.Count == Roster.Count)
            {
                bool same = true;
                for (int i = 0; i < sorted.Count; i++)
                    if (sorted[i] != Roster[i]) { same = false; break; }
                if (same) return;
            }

            Roster.Clear();
            Roster.AddRange(sorted);
            OnLog?.Invoke("房间名单：" + string.Join(",", sorted) + $"（{sorted.Count} 人）");
            RosterChanged?.Invoke();
        }

        /// <summary>主机把当前名单发给所有人（客户端靠它知道有几个人）。</summary>
        public void BroadcastRoster()
        {
            if (!IsHost) return;

            var ids = new List<int>(_hostPeers) { LocalPeer.Value };
            ids.Sort();

            ApplyRoster(ids.ToArray());

            var msg = new PeerRosterMsg { Peers = ids.ToArray() };
            Session.Broadcast(NetMsg.PeerRoster, msg);
        }


        private readonly List<GameAction> _pendingBroadcast = new List<GameAction>(8);
        /// <summary>本地下一个 ordinal。ActionLog 只校验远端来源的连续性，本地的由这里维护。</summary>
        private int _localOrdinal;

        public CoopRuntime(ITransport transport)
        {
            Session = new CoopSession(transport);
            Log = new ActionLog();
            Session.AppliedSeqProvider = () => Log.MaxAppliedSeq;
            Session.HeadSeqProvider = () => Log.HeadSeq;
            Session.MinRetainedSeqProvider = () => Log.MinRetainedSeq;
            Session.LastSentOrdinalProvider = () => Log.ExpectedOrdinalOf(LocalPeer.Value) - 1;
            Desync = new DesyncDetector(SampleCheckpoint);
            Random = new RunRandom(Session.Seed);

            Session.Log += s => OnLog?.Invoke(s);
            Session.Error += s => OnError?.Invoke(s);
            OnLog?.Invoke(transport.IsMesh
                ? "[Coop] 传输拓扑：网状（Steam 大厅 —— 客人之间直连；房主转发仅作兜底，接收侧按报文身份去重）"
                : "[Coop] 传输拓扑：星形（局域网 IP 直连 —— 客人只连房主，状态报文由房主转发）");

            // ── 掉线判定：唯一权威 PeerHealth（WORKORDER §1.2）──
            // 收到任何包 = 他还活着。这是"可疑/已确认"里的"听到"那一半。
            transport.PacketReceived += (from, payload, rel) => PeerHealth.NoteHeard(from);
            PeerHealth.Error = s => OnError?.Invoke(s);
            // 两端都必须接：历史上只有房主侧处理 PeerChanged，客机侧只打日志，
            // 于是客机永远不知道该跳过谁，只能靠各自的超时去猜。
            Session.PeerChanged += (id, name, joined) =>
            {
                if (joined) PeerHealth.MarkBack(id);
                else PeerHealth.MarkGone(id, "传输层报告离开");
            };

            Session.PeerChanged += (id, name, joined) =>
            {
                OnLog?.Invoke(joined ? $"{id} ({name}) 加入" : $"{id} 离开");
                if (IsHost)
                {
                    if (joined) _hostPeers.Add(id.Value);
                    else _hostPeers.Remove(id.Value);
                    BroadcastRoster();
                }
            };

            // 收到别人的动作
            Session.ActionReceived += OnRemoteAction;
            Session.RunSeedReceived += OnRunSeedReceived;

            // 0.4.6.34：房间被迫结束 / 链路恢复（四态机在 SteamTransport）。
            Session.RoomTerminated += reason =>
            {
                if (_terminated) return;
                _terminated = true;
                OnError?.Invoke("[Coop] 房间结束：" + reason);
                try { RoomTerminated?.Invoke(reason); } catch { }
            };
            Session.LinkRestored += OnLinkRestored;
            Session.SessionInfoReceived += OnSessionInfoReceived;
            Session.PeerLinkStateChanged += (id, state) =>
            {
                try { PeerLinkStateChanged?.Invoke(id, state); } catch { }
            };
            // 收到主机下发的权威顺序
            Session.OrderReceived += OnAuthoritativeOrder;
            // 收到校验和
            Session.CheckpointReceived += OnRemoteCheckpoint;
            Session.DumpReceived += dump => Desync.OnRemoteDump(PeerId.Host, dump);
            // 位置广播：走 Register 而不是内置分派，这样能在同一处做主机转发
            Session.Register<PeerPresence>(NetMsg.PeerPresence, (sender, msg) => OnRemotePresence(msg));
            Session.Register<PeerRosterMsg>(NetMsg.PeerRoster, (sender, msg) => ApplyRoster(msg.Peers));
            // 状态同步通道：不参与定序，收到就按最新值覆盖
            Session.Register<GameAction>(NetMsg.Control, (sender, action) => OnRemoteControl(action));


            Session.Register<EncounterOpenedMsg>(NetMsg.EncounterOpened, (sender, msg) => OnEncounterOpened(msg));
            Session.Register<EncounterLockedMsg>(NetMsg.EncounterLocked, (sender, msg) => OnEncounterLocked(msg));

            // ── 序号空洞的自愈通道 ────────────────────────────────────
            // 传输层是可靠有序的，所以"缺一格"不会平白发生：它来自重连、
            // 超过 Steam 单包上限被丢、以及旧版本把超长包堵死的那些路径。
            // 一旦缺了，后面的动作全都必须等着 —— **等，但不能白等**：
            // 客机点名要那一格，房主从最近 512 条历史里翻出来补上。
            //
            // 这是"问一句"，不是"定时重传"：只在确认缺了才发，补到就停，没有计时器。
            Session.Register<ActionGapMsg>(NetMsg.ActionGap, (sender, msg) => OnGapAnswer(sender, msg));
            Session.Register<OrdinalGapRequestMsg>(NetMsg.OrdinalGapRequest,
                (sender, msg) => OnOrdinalGapRequest(sender, msg));
            Session.Register<ActionRangeRequestMsg>(NetMsg.ActionRangeRequest,
                (sender, msg) => OnRangeRequest(sender, msg));
            Session.Register<ActionRangeBatchMsg>(NetMsg.ActionRangeBatch,
                (sender, msg) => OnRangeBatch(sender, msg));
            Session.Register<HeadSeqSyncMsg>(NetMsg.HeadSeqSync,
                (sender, msg) => OnHeadSeqSync(sender, msg));
            Session.Register<ResyncMsg>(NetMsg.Resync, (sender, msg) => OnResyncMsg(sender, msg));

            // 可重发历史被裁剪 => 那些序号以后再也补不回来。响过就说明"补不回"可能是被裁的锅。
            Log.HistoryTrimmed += (cut, removed) =>
                OnWarning?.Invoke("[Coop] ⚠ 可重发历史裁剪：低于 seq " + cut + " 的 " + removed +
                                  " 条已丢弃（上限 " + ActionLog.ResendHistoryLimit + " 条）。" +
                                  "之后若有人要补这些序号，会走整份重对齐。");

            Log.GapRepairRequested += seq =>
            {
                // 房主没有上游：它自己就是权威历史，它缺了说明真的没有。
                if (IsHost || Session.Role != SessionRole.Client) return;

                Session.SendGuaranteed(
                    NetMsg.ActionGap,
                    new ActionGapMsg { Kind = (byte)GapAskKind.Request, Seq = seq },
                    PeerId.Host);
            };

            Log.GapAbandoned += seq => AbandonedGap(seq);

            Desync.Log += s => OnWarning?.Invoke(s);
            Desync.OnDesync += (l, r) => OnDesync?.Invoke(l, r);
            Desync.DumpRequested += reason => RequestDumpExchange(reason);
        }

        // ── 生命周期 ──────────────────────────────────────────────

        public void Boot()
        {
            // 客户端在握手之前 Seed 还是 0，这时候建 RunRandom 会得到和主机完全不同的序列。
            // 所以客户端必须等 Session.RunSeedReceived 再真正 Boot。
            if (Session.Role == SessionRole.Client && Session.Seed == 0)
            {
                OnLog?.Invoke("[Coop] 尚未拿到主机下发的 runSeed，暂缓初始化随机流，等握手完成。");
                _bootPending = true;
                return;
            }
            BootCore();
        }

        private bool _bootPending;
        private bool _booted;

        /// <summary>握手完成（或主机建会话）后由 Session.RunSeedReceived 触发。</summary>
        private void OnRunSeedReceived(int seed)
        {
            OnLog?.Invoke($"[Coop] 收到 runSeed = {seed}");
            if (_bootPending || !_booted) BootCore();
        }

        private void BootCore()
        {
            if (_booted)
            {
                // 种子变了（不应该发生）→ 必须重建，否则两端随机流不一致
                if (Random != null && Random.RunSeed == Session.Seed) return;
                OnWarning?.Invoke($"[Coop] runSeed 发生变化（{Random?.RunSeed} → {Session.Seed}），重建随机流");
            }
            _booted = true;
            _bootPending = false;

            Random = new RunRandom(Session.Seed);
            Log.Reset();
            _lastSampledSeq = -1;
            _localOrdinal = 0;
            Log.SeedOrdinal(LocalPeer.Value, 0);

            // 难度按开局人数确定一次。中途掉线不改 —— 改了所有阈值都会变，等于制造分叉。
            // ⚠️ 真正进战斗时要用 Difficulty.ForEncounter(在场人数) 再派生一份，
            //    因为一个人单独进战斗时，怪必须按单人算。见 SyncModel.cs 的注释。
            Difficulty = new DifficultyProfile(Math.Max(1, Session.PlayerCount), _difficultyCoefficient);

            Visible.Set("shared.presence", Visibility.Everyone);   // 位置：别人必须知道
            Presence.SetNode(LocalPeer, -1);

            // 遭遇：只在"这个节点值得等"时才集结，否则零延迟开打
            Encounters.MaxWindowMs = _encounterJoinWindowMs;
            Encounters.Scaling = _groupScaling;
            Encounters.DifficultyFor = n => Difficulty.ForEncounter(n);
            Encounters.GatherPolicy = (node, kind, trigger) =>
            {
                var d = GatherPolicy != null ? GatherPolicy(node, kind, trigger) : GatherDecision.Immediate;
                if (d.Gather) OnLog?.Invoke($"[Coop] 节点 {node}({kind})：{d}（等待队友从附近赶来）");
                else OnLog?.Invoke($"[Coop] 节点 {node}({kind})：零延迟开打");
                return d;
            };

            Encounters.Opened += e => OnLog?.Invoke($"[Coop] 遭遇集结：{e}。**注意：结算还没开始**（CanResolve=false），" +
                                              $"本地输入暂时禁用，HUD 应显示倒计时");
            Encounters.MemberJoined += (e, p) => OnLog?.Invoke($"[Coop] {p} 并入节点 {e.NodeIndex} 的战斗，当前 {e.Members.Count} 人");
            Encounters.Rescaled += (e, p) => OnLog?.Invoke($"[Coop] ⚠ {p} 战斗中并入 → 按比例重算数值（{e.Locked}）。" +
                                                      "注意 buff 层数/敌人意图需要游戏层自己处理");
            Encounters.Locked += (e, members) =>
            {
                OnLog?.Invoke($"[Coop] 人数锁定：{members.Count} 人 → {e.Locked}（集结耗时 {e.ActualGatherMs}ms）");
                var msg = new EncounterLockedMsg
                {
                    NodeIndex = e.NodeIndex,
                    Members = members.ConvertAll(p => p.Value).ToArray(),
                    EnemyHp = e.Locked?.EnemyHp ?? 0,
                    CardsToTrigger = e.Locked?.CardsPlayedToTriggerMonster ?? 0
                };
                if (IsHost) Session.Broadcast(NetMsg.EncounterLocked, msg);
            };

            SeedDefaultVisibility();

            Log.OrdinalGapDetected += (peer, expected, actual) =>
            {
                OnError?.Invoke($"[Coop] ⚠ {peer} 的动作序号跳号（期待 {expected}，收到 {actual}）：" +
                                "已暂存高号动作，不推进 expected，等待缺失动作重发。");
                if (IsHost && peer.Value != 0)
                {
                    try
                    {
                        Session.SendTo(peer, NetMsg.OrdinalGapRequest,
                            new OrdinalGapRequestMsg { Expected = expected });
                    }
                    catch (Exception ex)
                    {
                        OnWarning?.Invoke("[Coop] 发送 ordinal 缺口 NACK 失败：" + ex.Message);
                    }
                }
            };
            OnLog?.Invoke($"[Coop] 一局随机已就绪：{Random}（内容版本 {CoopSession.ContentVersion}）");
            OnLog?.Invoke($"[Coop] {Difficulty}");
            OnLog?.Invoke("[Coop] 随机流约定：宿主生成 → RunRandom.Stream(HostOwned, …)；" +
                          "动作效果 → RunRandom.ForAction(source, ordinal)；本机表现 → RunRandom.Local()。" +
                          "详见 DESIGN.md §1。");
        }

        public void Pump()
        {
            Session.Pump();

            // 重对齐的回执等待：只用来提示，**从不阻塞任何流程**。
            // 判"还没回话"用的是唯一的权威 PeerHealth（静默 8 秒），不另立阈值。
            SweepResyncPending();

            // 这一帧收到的动作先排序再定序（同一帧内，延迟代价 0），
            // 必须在广播之前做 —— 排好序的顺序才是这一帧要发出去的权威顺序。
            DrainIncomingActions();

            // 遭遇集结窗口到期 → 锁定人数与难度。只有主机权威结算。
            if (IsHost && Encounters.CloseIfExpired())
            {
                var enc = Encounters.Current;
                OnLog?.Invoke($"[Coop] 遭遇锁定：{enc}。难度 = {enc.Locked}，" +
                              $"怪血量 {enc.Locked?.EnemyHp}，触发阈值 {enc.Locked?.CardsPlayedToTriggerMonster} 张");
            }

            // 主机侧：把这一帧攒到的权威动作一次性广播出去，省包
            if (_pendingBroadcast.Count > 0)
            {
                var batch = new ActionBatch(_pendingBroadcast.ToArray());
                Session.Broadcast(NetMsg.ActionOrder, batch);
                _pendingBroadcast.Clear();
                if (IsHost)
                {
                    // 不靠定时器：每次权威批次后随发 head；如果 ActionBatch 丢了而这条到达，
                    // 客机可以立刻发现尾缺口并走 Range，而不是等下一次有人操作。
                    Session.Broadcast(NetMsg.HeadSeqSync, new HeadSeqSyncMsg
                    {
                        HeadSeq = Log.HeadSeq,
                        MinRetainedSeq = Log.MinRetainedSeq
                    });
                }
            }

            // 数据报文的短重排窗到期（默认 WindowMs = 0，这一步什么都不做）
            DrainControlWindow();

            // 兜底采样：本地"直接执行"的动作如果没走 Applied 链，也在这里补一次。
            // 判据只有状态（MaxAppliedSeq），同一条 Seq 由 _lastSampledSeq 去重 ——
            // 没有任何"等多久算超时"的时间判据。
            PublishCheckpoint(Log.MaxAppliedSeq);
        }

        // ── 定序：严格按房主的接收顺序 ────────────────────────────

        /// <summary>
        /// 这一帧从网络上收下来的**待定序动作**。
        /// 0.4.6.36 起，房主按自己的接收顺序定序，不再按发送方墙钟 `LocalTimeMs` 重排；
        /// 跨机器时钟偏差不能决定谁先。`_incoming` 仍保留一帧缓冲：先收完这一帧，
        /// 再按到达顺序交给 ActionLog，不引入人工等待窗口。
        /// </summary>
        private readonly List<GameAction> _incoming = new List<GameAction>();

        /// <summary>这一帧的到达顺序（未排序前），用来统计"到底重排了几次"。</summary>
        private readonly List<int> _incomingArrivalOrder = new List<int>();

        /// <summary>发生过"到达顺序与时间顺序不一致"的批次数量。</summary>
        public int ReorderedBatchCount { get; private set; }

        /// <summary>最近一次被重排的动作：调试用，能看出到底是谁和谁撞了。</summary>
        public string LastReorderNote { get; private set; }

        private void DrainIncomingActions()
        {
            if (_incoming.Count == 0) return;
            int n = _incoming.Count;
            for (int i = 0; i < n; i++) Log.ReceiveFromPeer(_incoming[i]);
            _incoming.Clear();
        }

        /// <summary>
        /// 同一帧内两条动作的先后：**时间戳 → 座位号 → 序号**。
        ///
        /// 时间戳是发信方按下那一刻的本地时钟（`GameAction.LocalTimeMs`）——
        /// 两台机器的墙钟会有偏差，所以它只在"同一帧的几百微秒内"才有分辨力，
        /// 正好够用来判断"谁先按的"；真差得多的时候座位号兜底，保证**两端算出来的顺序一样**。
        /// </summary>
        private static int CompareIncoming(GameAction a, GameAction b)
        {
            int c = a.LocalTimeMs.CompareTo(b.LocalTimeMs);
            if (c != 0) return c;
            c = a.Source.CompareTo(b.Source);
            if (c != 0) return c;
            return a.Ordinal.CompareTo(b.Ordinal);
        }

        private string DescribeBatch()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < _incoming.Count && i < 6; i++)
            {
                if (i > 0) sb.Append(" → ");
                sb.Append(_incoming[i].SourcePeer.Value).Append('#').Append(_incoming[i].Ordinal)
                  .Append('@').Append(_incoming[i].LocalTimeMs);
            }
            if (_incoming.Count > 6) sb.Append(" …");
            return sb.ToString();
        }

        public void Shutdown() => Session.Dispose();

        /// <summary>
        /// 按"有没有别人看得见、有没有别人能改它"给默认可见性打个底。
        ///
        /// 注意这里的分类**不是**"我的/你的"，而是"共享的/私有的"：
        ///   · 自己面板里的血量金币手牌 → 别人默认看不见 → Owner（不同步）
        ///     **但如果将来加了队友状态 UI，或者有牌能改队友的血，就在那一刻把它改成 Teammates**
        ///   · 骰子、怪物状态、地图布局 → 两端都要显示 → Everyone
        ///   · 地图"我打过哪格" → 纯私有进度，各自保存 → Owner
        /// </summary>
        private void SeedDefaultVisibility()
        {
            Visible.Set("local.hp", Visibility.Owner);
            Visible.Set("local.gold", Visibility.Owner);
            Visible.Set("local.deck", Visibility.Owner);
            Visible.Set("local.hand", Visibility.Owner);
            Visible.Set("local.relics", Visibility.Owner);
            Visible.Set("local.mapProgress", Visibility.Owner);   // 走过哪些格子：私有进度

            Visible.Set("shared.dice", Visibility.Everyone);
            Visible.Set("shared.monsters", Visibility.Everyone);
            Visible.Set("shared.mapLayout", Visibility.Everyone);
            Visible.Set("shared.encounter", Visibility.Everyone);
        }

        /// <summary>
        /// 难度系数。1.0 = 阈值随人数线性增长（原本 5 张 → 两人 10 张、三人 15 张）。
        /// 通过 BepInEx 配置或构造参数设置；**默认 1.0，数值待你调**。
        /// </summary>
        public double DifficultyCoefficient
        {
            get => _difficultyCoefficient;
            set { _difficultyCoefficient = value; if (Difficulty != null) Difficulty = new DifficultyProfile(Difficulty.PlayerCount, value); }
        }

        private double _difficultyCoefficient = 1.0;
        private int _encounterJoinWindowMs = 4000;
        private GroupScalingMode _groupScaling = GroupScalingMode.DynamicRescale;

        /// <summary>
        /// 人数怎么定。默认 <see cref="GroupScalingMode.DynamicRescale"/> ——
        /// 人数随时可变，中途谁进来都不会让游戏出错，因此**不需要那个集结判定**。
        ///
        /// <see cref="GroupScalingMode.LockedSnapshot"/> 是另一条路：锁定后人数不变，
        /// 但那样就必须靠集结窗口来保证正确性。
        /// </summary>
        public GroupScalingMode GroupScaling
        {
            get => _groupScaling;
            set { _groupScaling = value; Encounters.Scaling = value; }
        }

        /// <summary>
        /// **"这个节点值不值得等人"的策略，由游戏适配层注入。**
        ///
        /// 联机层能拿到位置，但不知道地图拓扑，也不知道节点类型，所以这件事必须由游戏层回答。
        /// 默认 null：**没有注入就零延迟开打**，绝不无条件等待。
        ///
        /// 建议实现（见 DESIGN.md §4.6）：
        /// <code>
        /// runtime.GatherPolicy = (node, kind, trigger) =>
        /// {
        ///     int dist = NearestTeammateDistance(trigger);   // 游戏层自己算
        ///     switch (kind)
        ///     {
        ///         case NodeKind.Combat:
        ///             // 战斗等不起：雾在逼近，且不参战的人进不来
        ///             return dist &lt;= 1 ? GatherDecision.Wait(1200) : GatherDecision.Immediate;
        ///         case NodeKind.Shop:
        ///         case NodeKind.Campfire:
        ///         case NodeKind.Event:
        ///             // 这几个本身是"慢场合"，等一会儿没关系
        ///             return dist &lt;= 3 ? GatherDecision.Wait(3000) : GatherDecision.Immediate;
        ///         default:
        ///             return GatherDecision.Immediate;
        ///     }
        /// };
        /// </code>
        /// </summary>
        public Func<int, NodeKind, PeerId, GatherDecision> GatherPolicy { get; set; }

        /// <summary>遭遇加入窗口（毫秒）。0 = 关闭，谁先到谁打，后来的另开一场。</summary>
        /// <summary>
        /// 上限：集结窗口最长能有多久（毫秒）。
        /// **实际是否集结、等多久，由 <see cref="GatherPolicy"/> 按节点类型 + 距离决定。**
        /// </summary>
        public int EncounterJoinWindowMs
        {
            get => _encounterJoinWindowMs;
            set { _encounterJoinWindowMs = value; Encounters.MaxWindowMs = value; }
        }

        // ── 随机数门面（游戏适配层只应该通过这里拿随机）──────────

        /// <summary>
        /// 宿主独占的一次性内容生成：地图布局、遭遇池、商店库存、事件池、起手牌、战斗初始化。
        ///
        /// **只有主机调用它，然后把生成结果作为动作/消息广播出去。**
        /// 客户端不要去调它 —— 一旦调了，"内容和主机不同"这件事就会静默发生。
        /// </summary>
        public StreamRandom HostContentStream(RandomStream stream)
        {
            if (Session.Role != SessionRole.Offline && !IsHost)
            {
                OnError?.Invoke($"[Coop] 客户端调用了 HostContentStream({stream})。" +
                                "共享内容必须由主机生成后广播，客户端自己生成会分叉。");
            }

            var sr = Random.Stream(StreamOwner.HostOwned, stream);
            OnLog?.Invoke($"[Coop] 宿主内容流 {stream} 已取用（seed 由 runSeed 派生，两端一致）");
            return sr;
        }

        /// <summary>某个动作的随机流。游戏适配层应当优先用它，而不是宿主内容流。</summary>
        public DeterministicRandom ActionStream(PeerId source, int ordinal)
            => Random.ForAction(source, ordinal);

        /// <summary>纯表现层随机（粒子、音效变调）。各端可以不同，不参与同步。</summary>
        public DeterministicRandom LocalStream() => Random.Local();

        /// <summary>
        /// 将来接入"两端必须共同消费的随机序列"时，把实现赋给它即可 ——
        /// 调用点一个字都不用改。见 DESIGN.md §1.5 的升级 A。
        /// </summary>
        public ISyncedRandomServer SyncedRandomServer
        {
            get => Random.SyncedServer;
            set
            {
                Random.SyncedServer = value;
                OnLog?.Invoke(value == null
                    ? "[Coop] Synced 随机流：未接入（访问会抛异常，这是刻意的）"
                    : "[Coop] Synced 随机流：已接入");
            }
        }

        // ── 本地动作 ──────────────────────────────────────────────

        /// <summary>
        /// 玩家做了一个动作。
        ///
        /// ── 两条路径（这是本文件最需要理解的地方）─────────────────
        /// **主机**：自己就是定序者 → 立刻执行，然后广播权威顺序。
        /// **客户端**：先发给主机拿序号，**收到定序后才执行**。
        ///
        /// ── 为什么客户端不能"先执行、后对齐" ──────────────────────
        /// 本地先执行会占掉一个"它并不属于"的历史位置。举个真实的坑：
        /// 客户端动作在没有序号时就执行了，于是它的日志 count 变成 1；
        /// 主机真正的 #0 到达时，`Seq(0) < expected(1)` 被当成"过期动作"丢掉 ——
        /// **主机的第一个动作在客户端永久丢失**。
        ///
        /// 更根本的是：动作在游戏里**不可交换**。"先打 A 再打 B"和"先打 B 再打 A"
        /// 结果不同（例如 A 给怪上易伤、B 打伤害）。所以执行顺序必须一律等于权威顺序。
        ///
        /// ── 代价 ──────────────────────────────────────────────────
        /// 客户端出牌到生效延迟 = 一次往返（局域网 1～5ms，公网 30～80ms）。
        /// 回合制卡牌游戏里这是无感的；换来的是"执行顺序永远等于权威顺序"，
        /// 不需要回滚重放。杀戮尖塔 2 也是这个模型。
        ///
        /// <see cref="LocalActionLatencyMs"/> 会把实测值报出来，手感不对可以据此判断。
        /// </summary>
        public bool SubmitAction(object action)
        {
            if (Codec == null || action == null)
            {
                OnWarning?.Invoke("[Coop] Codec 未接入，动作只在本地发生，不会同步");
                return false;
            }

            // 集结阶段拦输入。**必须拦** —— 否则会在"人数还没定"的状态上开始结算，
            // 等锁定后难度变了，之前执行的动作就全错位了。
            if (!LocalInputAllowed)
            {
                OnWarning?.Invoke($"[Coop] 正在集结（{GatheringHint()}），本动作被拒绝。" +
                                  "游戏层应当在 UI 上禁用按钮并显示倒计时。");
                return false;
            }

            int source = LocalPeer.Value;
            if (!TryAllocateLocalOrdinal(out int ordinal, out string rejectReason))
            {
                OnWarning?.Invoke("[Coop] 本地动作被拒绝：" + rejectReason);
                return false;
            }
            int seed = Random.SeedFor(LocalPeer, ordinal);

            var ga = new GameAction(
                LocalPeer,
                ordinal,
                seed,
                Codec.KindOf(action),
                Codec.Encode(action));
            ga.LocalTimeMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            ga.Debug = Codec.Describe(ga.Kind, ga.Payload);

            if (IsHost)
            {
                // 主机自己定序：立刻执行（SubmitLocal 内部会触发 ActionOrdered 入广播队列）
                Log.SubmitLocal(ga, isHost: true);
                OnLog?.Invoke($"[Coop] 主机动作立即执行：#{(int)ga.Seq} {ga.Debug}");
            }
            else
            {
                // 客户端：**只登记、不执行**，等主机的权威序号回来再按序执行。
                //
                // ★ 2026-10-21 13:5x 修正（用户 m40582/m40585「一切操作都要按时间先后一一计算」）：
                //   这里原来是 `ExecuteHere(ga, LocalImmediate)` —— 本地先执行、再上报定序，
                //   等于**本机动作插在别人的动作前面**跑了，正是"同一时间交错发生"的来源。
                //   现在与 465-489 行的注释一致：客户端不抢跑，执行顺序恒等于主机的权威顺序。
                Log.SubmitLocal(ga, isHost: false);
                s_awaitingOrder[ga.IdKey] = ga.LocalTimeMs;
                Session.SendToHost(NetMsg.DoAction, ga);
                OnLog?.Invoke($"[Coop] 己方动作已上报，等主机定序后执行：{ga.Debug}");
            }

            return true;
        }

        /// <summary>
        /// **本地立即执行一个动作**（客户端用）。不等任何往返。
        ///
        /// 返回 true 表示动作真的生效了。返回 false 表示它被丢弃 ——
        /// 此时**不登记进日志**，因此主机也不会给它序号，两端自然一致地跳过它。
        /// </summary>
        private bool ExecuteHere(GameAction ga, ActionStage stage)
        {
            if (Executor == null || Codec == null) return false;

            object decoded;
            try { decoded = Codec.Decode(ga.Kind, ga.Payload); }
            catch (Exception ex)
            {
                OnError?.Invoke($"[Coop] 动作解码失败 {ga}: {ex.Message}");
                return false;
            }

            var ctx = new ExecutionContext
            {
                Source = ga.SourcePeer,
                Ordinal = ga.Ordinal,
                Seed = ga.Seed,
                Rng = Random.ForAction(ga.SourcePeer, ga.Ordinal),
                IsLocal = stage == ActionStage.LocalImmediate,
                Difficulty = Difficulty,
                Visible = Visible
            };

            ScopedRandom.Begin(ga.SourcePeer, ga.Ordinal, Random);
            ExecuteOutcome outcome;
            try
            {
                outcome = Executor.Execute(decoded, ctx);
            }
            catch (Exception ex)
            {
                outcome = ExecuteOutcome.Failed;
                OnError?.Invoke($"[Coop] 执行动作时抛异常（会导致分叉）：{ga}\n{ex}");
            }
            finally
            {
                ScopedRandom.End();
            }

            switch (outcome)
            {
                case ExecuteOutcome.Applied:
                    // 序号由 MarkLocallyExecuted 按权威水位线分配；它登记完会触发 Applied，
                    // 采样统一在那里做，所以这里不再自己调 PublishCheckpoint。
                    Log.MarkLocallyExecuted(ga);
                    return true;

                case ExecuteOutcome.Discarded:
                    // 前置条件不成立：目标死了 / 牌没了。这是正常情况，两边都会跳过。
                    OnLog?.Invoke($"[Coop] 动作失效，已跳过：{ga.Debug}");
                    return false;

                default:
                    OnError?.Invoke($"[Coop] 动作执行失败（Failed）：{ga.Debug}");
                    return false;
            }
        }

        /// <summary>某个动作的序号被主机安排完了（客户端侧）。只更新元数据。</summary>
        private void OnLocalOrderConfirmed(GameAction a)
        {
            long sentAt;
            if (s_awaitingOrder.TryGetValue(a.IdKey, out sentAt))
            {
                long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                LocalActionLatencyMs = (int)(now - sentAt);
                s_awaitingOrder.Remove(a.IdKey);
            }
            // 不要覆盖已经在用的序号：本地执行时它已经占了一位，主机给的序号若不同，
            // 只记日志不下发（真正对齐靠"按序丢弃"，见 ActionLog.ApplyOrdered 的注释）。
            Log.OnLocalOrderConfirmed(new PeerId(a.Source), a.Ordinal, a.Seq);
        }

        private static readonly Dictionary<long, long> s_awaitingOrder = new Dictionary<long, long>();

        /// <summary>己方动作的实测延迟（毫秒）。用于判断"等一个往返"是否影响手感。</summary>
        public int LocalActionLatencyMs { get; private set; }

        /// <summary>
        /// **把游戏自己产生的动作塞进联机流程。**
        ///
        /// 用途：游戏在内部会自己构造并执行命令（例如 `CardManager.TryToUseCard` 触发
        /// `PlayerCommandHandler.AddCommand(CommandCastCard)`）。我们拦在那个点上，
        /// 把这个命令作为一次"本地动作"广播出去。
        ///
        /// 与 <see cref="SubmitAction"/> 的区别：不走 <see cref="IActionExecutor"/> 里的
        /// `PlayCardAction` 那套，而是**直接把游戏原本要执行的命令对象交给上层去重建**。
        /// 见 `GameAdapterBridge.CoopCardPlayed`。
        /// </summary>
        public bool SubmitForeignAction(object action, long gameTick)
        {
            int source, ordinal;
            return SubmitForeignAction(action, gameTick, null, out source, out ordinal);
        }

        /// <summary>
        /// 同上，但把分配到的全局动作键 <c>(source, ordinal)</c> 交回给调用方，
        /// 并允许在**动作真正生效之前**先拿到一次回调。
        ///
        /// 为什么要这个回调：顺序闸门必须把「游戏队列里那条命令对象」和「这个动作的键」
        /// 绑在一起，而绑定的时机必须在命令执行**之前** —— 主机分支里
        /// <see cref="ActionLog.SubmitLocal"/> 会**同步**把自己的动作执行掉，
        /// 那时闸门已经在判断队首了。所以留给调用方一个"先登记"的窗口。
        /// 回调里抛异常不影响发送（只记一条告警）。
        /// </summary>
        public bool SubmitForeignAction(object action, long gameTick,
                                        Action<int, int> onOrdinalReserved,
                                        out int source, out int ordinal)
        {
            source = LocalPeer.Value;
            ordinal = -1;

            if (Codec == null || action == null) return false;
            if (!LocalInputAllowed) return false;

            source = LocalPeer.Value;
            if (!TryAllocateLocalOrdinal(out ordinal, out string rejectReason))
            {
                OnWarning?.Invoke("[Coop] 本地动作被拒绝：" + rejectReason);
                return false;
            }
            int seed = Random.SeedFor(LocalPeer, ordinal);

            var ga = new GameAction(LocalPeer, ordinal, seed, Codec.KindOf(action), Codec.Encode(action));
            ga.LocalTimeMs = gameTick;
            ga.Debug = Codec.Describe(ga.Kind, ga.Payload);

            // ★ 先登记（键已经定了，动作还没进场）：主机分支下面会同步执行自己，
            //   到那时闸门必须已经认识这条命令。
            if (onOrdinalReserved != null)
            {
                try { onOrdinalReserved(source, ordinal); }
                catch (Exception ex) { OnWarning?.Invoke("[Coop] 登记本地命令失败：" + ex.Message); }
            }

            if (IsHost)
            {
                Log.SubmitLocal(ga, isHost: true);
                OnLog?.Invoke($"[Coop] 主机命令立即入队：#{(int)ga.Seq} {ga.Debug}");
            }
            else
            {
                // 客户端：**不本地抢跑**，和 SubmitAction 完全一致 ——
                // 命令对象已经躺在游戏队列里了，但它**不会**被执行：
                //   · 顺序闸门（OrderGate）挡住 ExecuteNewCommand，直到权威顺序轮到它；
                //   · 轮到之后才由游戏自己解队执行，那一次就是它的唯一一次执行。
                // 所以这里只登记 + 上报定序，不 MarkLocallyExecuted（那一张旧账会让
                // 本地位置序号 ≠ 全局序号，正好是"两件事同时发生"的来源）。
                Log.SubmitLocal(ga, isHost: false);
                s_awaitingOrder[ga.IdKey] = gameTick;
                Session.SendToHost(NetMsg.DoAction, ga);
                OnLog?.Invoke($"[Coop] 己方命令已上报定序（等权威顺序再执行）：{ga.Debug}");
            }
            return true;
        }

        private readonly Dictionary<long, long> _awaitingOrder = new Dictionary<long, long>();

        // ── 数据报文的先后判定（见 ControlOrder 的注释） ──────────

        /// <summary>
        /// 状态同步通道的先后判定。**每个字段一个 `lastOrder`**，
        /// 旧值不会盖掉新值；同一毫秒靠座位号分先后。
        /// `DICE_COOP_ORDERGATE=0` 一键关掉，`DICE_COOP_REORDERMS=N` 开短窗（封顶 50ms）。
        /// </summary>
        public ControlOrder ControlOrder { get; } = new ControlOrder();

        /// <summary>开了重排窗时，等待窗口到期的报文。</summary>
        private readonly List<KeyValuePair<long, GameAction>> _controlWindow =
            new List<KeyValuePair<long, GameAction>>();

        // ── 状态同步通道（不走定序） ──────────────────────────────

        /// <summary>
        /// 发一条**状态同步**报文：本地先按最新值生效，再广播给其他人立刻生效。
        ///
        /// 与 <see cref="SubmitForeignAction"/> 的区别：不进 `ActionLog`、不占序号、不等定序。
        /// 见 `NetMsg.Control` 的注释 —— 定序通道一旦错一格就会永久堵死，而这些东西
        /// （房间设置 / 种子 / 职业确认 / 位置 / 血量 / 意图 / 规则 / 地图）都只需要"最新值"。
        /// </summary>
        public bool SubmitStateChange(object action)
        {
            if (Codec == null || action == null) return false;

            object copy = action;

            var ga = new GameAction(LocalPeer, 0, 0, Codec.KindOf(copy), Codec.Encode(copy));
            ga.Debug = Codec.Describe(ga.Kind, ga.Payload);
            ga.LocalTimeMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

            // 自己的报文也过一遍先后判定：不过的话，自己在 t=10 写了新值、
            // 远端一条 t=9 的旧值随后到达，还会被应用一次，把本地盖回去。
            // ★ 只对"值型"报文做，口令/事件类不参与（见 IsValueKind 注释）。
            if (IsValueKind(ga.Kind))
                ControlOrder.Accept(copy, ga.LocalTimeMs, LocalPeer.Value);

            ExecuteControl(copy);

            // 客户端之间不通（星形），所以由主机转发；主机的广播本来就覆盖所有客人。
            try { Session.Broadcast(NetMsg.Control, ga); }
            catch (Exception ex)
            {
                OnWarning?.Invoke("[Coop] 状态同步广播失败：" + ex.Message);
                return false;
            }
            return true;
        }

        // ── 网状下的状态报文去重（2026-10-26，三人房扣两次血）──────────
        //
        // 事故：3 人房（Steam）里第三个玩家会扣两次血。
        // Steam 传输是网状：`SteamTransport.Broadcast` 发给大厅里除自己外的所有人，
        // 客人 B 的状态报文同时到 A（房主）和 C；A 又按星形规则转发一遍 → C 收到两份。
        // 而 `ApplyHpDelta` 这类状态报文**没有**（座位:序号）幂等键，来两份就执行两次。
        //
        // 去重键 = 发送者 + 发送方时钟 + 种类 + 载荷哈希：同一条报文的重发/转发一定同键；
        // 而"同一毫秒、同一发送者、同一类型、同一载荷"的两条报文落到状态上本来就等价，
        // 丢掉一份不会少任何信息。
        //
        // 只在网状下启用 —— 星形下传输层可靠有序、同一报文不会到两次，不必多这一层。
        private readonly HashSet<string> _controlSeen = new HashSet<string>();
        private readonly Queue<string> _controlSeenOrder = new Queue<string>();
        private const int ControlSeenCap = 512;
        private int _controlDupDropped;

        /// <summary>这条状态报文是不是刚处理过的同一条（仅网状使用）。</summary>
        private bool IsDuplicateControl(GameAction action)
        {
            string key = action.Source + "|" + action.LocalTimeMs + "|" + action.Kind + "|"
                         + PayloadHash(action.Payload);

            if (_controlSeen.Contains(key)) return true;

            _controlSeen.Add(key);
            _controlSeenOrder.Enqueue(key);
            while (_controlSeenOrder.Count > ControlSeenCap)
                _controlSeen.Remove(_controlSeenOrder.Dequeue());
            return false;
        }

        /// <summary>载荷的稳定短哈希（FNV-1a；只给去重键用，不是安全用途）。</summary>
        private static string PayloadHash(byte[] payload)
        {
            if (payload == null) return "0|0";
            uint h = 2166136261u;
            for (int i = 0; i < payload.Length; i++)
            {
                h ^= payload[i];
                h *= 16777619u;
            }
            return h.ToString("x8") + "|" + payload.Length;
        }

        /// <summary>状态同步报文到达：过一遍先后判定再执行。</summary>
        private void OnRemoteControl(GameAction action)
        {
            if (action == null) return;
            // 主机转发时会回到发信人自己身上，丢掉（本地已经生效过了）
            if (action.Source == LocalPeer.Value) return;

            // ★ 网状（Steam）下同一条报文会到两份：客人直发一份、房主转发一份。
            // 星形（局域网）下客人的广播只到房主，房主转发的那份回到客人手上是唯一来源，
            // 到这里只可能有一份 —— 所以去重只在网状下做。
            if (Session.Transport != null && Session.Transport.IsMesh && IsDuplicateControl(action))
            {
                _controlDupDropped++;
                return;
            }

            if (IsHost && Session.Role == SessionRole.Host)
            {
                // 转发给其他客人。星形下这是**唯一**通路（客人之间不通）；
                // 网状下只是兜底（万一某两个客人之间建不起直连），重复的那份由上面挡掉。
                try { Session.Broadcast(NetMsg.Control, action); }
                catch (Exception ex) { OnWarning?.Invoke("[Coop] 状态同步转发失败：" + ex.Message); }
            }

            // 开了短窗就等窗到期再统一判定（默认 WindowMs = 0，这里直接判定）
            if (ControlOrder.Enabled && ControlOrder.WindowMs > 0)
            {
                long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                _controlWindow.Add(new KeyValuePair<long, GameAction>(now, action));
                return;
            }

            ApplyControlOrdered(action);
        }

        /// <summary>
        /// 只有**值型**（最新值覆盖）的报文才做字段级先后判定。
        ///
        /// ★ 2026-10-21 14:3x 修正（事故：房主点「开始游戏」后客人留在主菜单）：
        ///   `ControlOrder` 是「同一字段后来的赢」，**不适用于流程口令**。
        ///   `RunStartAction`（开局口令，Step=1/2/3/5/9…）是一串**有序事件**：
        ///   Step=2「进准备房间」发得最早，但完全可能比 Step=5「种子」晚到 ——
        ///   一旦被当成"旧值"丢掉，客人就永远进不去准备房间（实测就是这样）。
        ///   所以改成白名单：只有"最新值有意义"的类型才走先后判定，
        ///   口令/事件类报文一律**直接执行**，不参与 LWW。
        /// </summary>
        private static bool IsValueKind(int kind)
        {
            switch (kind)
            {
                case 23:  // EnemyState    敌人血量/意图（最新状态）
                case 24:  // PlayerState   玩家血量/金币/牌数
                case 26:  // Corruption    紫雾百分比
                case 28:  // SharedCheck   核对指纹
                case 31:  // RuleValues    规则数值
                case 32:  // NodeDone      节点已完成
                case 33:  // MapTape       地图磁带
                case 39:  // EnemyHpSet    带序设置血量
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>把一条数据报文交给先后判定，判定通过才真的落到游戏里。</summary>
        private void ApplyControlOrdered(GameAction action)
        {
            object decoded;
            try { decoded = Codec.Decode(action.Kind, action.Payload); }
            catch (Exception ex)
            {
                OnError?.Invoke($"[Coop] 状态同步解码失败 {action}: {ex.Message}");
                return;
            }

            if (IsValueKind(action.Kind)
                && !ControlOrder.Accept(decoded, action.LocalTimeMs, action.Source))
            {
                // 旧值：丢弃。**这是正常情况**（后发的最新值已经在路上了），
                // 不是丢包，所以只计数，不刷日志、不告警。
                return;
            }

            ExecuteControlBody(decoded, action.Source);
        }

        /// <summary>
        /// 短重排窗到期：窗口内的报文按 `(时间戳, 座位号)` 排一次再判定。
        /// 默认 `WindowMs = 0`，此时 `_controlWindow` 永远是空的，这个方法什么都不做。
        /// </summary>
        private void DrainControlWindow()
        {
            if (_controlWindow.Count == 0) return;

            int window = ControlOrder.WindowMs;
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (window > 0)
            {
                bool any = false;
                for (int i = 0; i < _controlWindow.Count; i++)
                {
                    if (now - _controlWindow[i].Key < window) { any = true; break; }
                }
                if (any) return;
            }

            var ready = new List<GameAction>(_controlWindow.Count);
            for (int i = 0; i < _controlWindow.Count; i++) ready.Add(_controlWindow[i].Value);
            _controlWindow.Clear();

            ready.Sort((a, b) =>
            {
                int c = a.LocalTimeMs.CompareTo(b.LocalTimeMs);
                if (c != 0) return c;
                return a.Source.CompareTo(b.Source);
            });

            for (int i = 0; i < ready.Count; i++) ApplyControlOrdered(ready[i]);
        }

        private void ExecuteControl(object action)
        {
            if (Executor == null || Codec == null) return;
            ExecuteControlBody(action, 0);
        }

        private void ExecuteControlDecoded(GameAction action)
        {
            if (Executor == null || Codec == null) return;

            object decoded;
            try { decoded = Codec.Decode(action.Kind, action.Payload); }
            catch (Exception ex)
            {
                OnError?.Invoke($"[Coop] 状态同步解码失败 {action}: {ex.Message}");
                return;
            }
            ExecuteControlBody(decoded, action.Source);
        }

        private void ExecuteControlBody(object decoded, int source)
        {
            var ctx = new ExecutionContext
            {
                Source = new PeerId(source),
                Ordinal = 0,
                Seed = 0,
                Rng = Random != null ? Random.ForAction(new PeerId(source), 0) : null,
                IsLocal = false,
                Difficulty = Difficulty,
                Visible = Visible
            };

            try { Executor.Execute(decoded, ctx); }
            catch (Exception ex)
            {
                OnError?.Invoke($"[Coop] 执行状态同步时抛异常：{ex.Message}\n{ex}");
            }
        }


        /// <summary>
        /// 主机下发的权威顺序。
        ///
        /// 客户端在这里做三件事：
        ///   1. 自己的动作被定序了 → 现在才执行（并记录往返延迟）
        ///   2. 别人的动作 → 在 MarkExecuted 里按权威顺序执行
        ///   3. 已经在本地执行过的（不会发生，因为客户端不提前执行）→ 幂等跳过
        /// </summary>
        private void OnAuthoritativeOrder(ActionBatch batch)
        {
            if (IsHost || batch?.Actions == null) return;

            OnLog?.Invoke($"[Coop] 收到权威顺序批次，共 {batch.Actions.Length} 条");

            for (int i = 0; i < batch.Actions.Length; i++)
            {
                GameAction a = batch.Actions[i];
                bool mine = a.Source == LocalPeer.Value;

                // ★ 一律走 `ReceiveOrdered`：它按 Seq 顺序提交并触发 ActionApplied → 执行。
                //   自己的动作也在这里才执行（客户端不再抢跑，见 SubmitAction 的注释）。
                Log.ReceiveOrdered(a);

                if (mine) OnLocalOrderConfirmed(a);   // 只记实测往返延迟
            }
        }

        private void OnRemoteAction(GameAction action)
        {
            if (action == null) return;
            if (action.Source == LocalPeer.Value) return;   // 自己的回环丢掉

            if (IsHost)
            {
                // 主机：先攒到本帧末尾，和同帧的其他动作按 `(时间戳, 座位号, 序号)` 排一次
                // 再定序（见 `_incoming` 的注释）。到达即定序会让「谁先按的」退化成「谁先解包」。
                // ordinal 的连续性由 ActionLog 校验：跳号会被拒绝并上报，不会在缺动作的状态上继续跑。
                _incoming.Add(action);
            }
            else
            {
                // 客户端：别人的动作是"通知"，真正的执行要等主机的权威顺序
                OnLog?.Invoke($"[Coop] 收到 {action.SourcePeer} 的动作，等待主机定序：{action.Debug}");
            }
        }

        // ── 位置 ──────────────────────────────────────────────────

        /// <summary>
        /// 我走到了某个地图节点。**这会广播出去** —— 因为别人需要知道
        /// "我们是不是在一起"，才能决定怪按几人算、能不能互相交互。
        ///
        /// 注意：地图的**触发进度**（这格我打过没）不在这里，它各自保存、不入网络。
        /// </summary>
        /// <param name="countAsStep">
        /// 保留这个参数只是为了不动调用点。紫雾退役后（2026-10-23，用户 m02612：雾是各看各的本地东西）
        /// 它已经没有任何用处 —— 没有任何人再按"步数"推进任何东西。
        /// </param>
        /// <param name="down">
        /// 「我现在倒下了没有」。不传 = 用本地已经记下的值。
        /// 传了会顺手更新本地记录 —— 在这条报文里位置和"倒没倒"本来就是同一个人的同一份状态。
        /// </param>
        public void PublishMyNode(int nodeIndex, bool countAsStep = true, string chapter = null, bool? down = null)
        {
            Presence.SetNode(LocalPeer, nodeIndex);
            Presence.SetChapter(LocalPeer, chapter);
            if (down.HasValue) Presence.SetDown(LocalPeer, down.Value);

            var msg = new PeerPresence
            {
                Peer = LocalPeer.Value,
                NodeIndex = nodeIndex,
                InCombat = Presence.InCombat(LocalPeer),
                Chapter = chapter ?? Presence.ChapterOf(LocalPeer),
                Down = down ?? Presence.DownOf(LocalPeer)
            };

            if (IsHost) Session.Broadcast(NetMsg.PeerPresence, msg);
            else Session.SendToHost(NetMsg.PeerPresence, msg);
        }

        /// <summary>
        /// 我走到的这个节点会触发一场战斗。
        ///
        /// **进入集结阶段（Gathering）**：战斗界面立刻显示、怪出现，但**结算还没开始**；
        /// 同时开一个加入窗口，窗口内走到同一节点的队友自动并入。
        /// 窗口关闭时人数与难度**锁定**，之后不再有任何变化。
        ///
        /// 注意 <see cref="EncounterCoordinator.CanResolve"/> ——
        /// **游戏层在让怪行动之前必须检查它**，否则就会出现"锁定前怪就打了一下"。
        /// </summary>
        public EncounterCoordinator.Encounter TriggerEncounter(int nodeIndex, NodeKind kind = NodeKind.Unknown)
        {
            var present = Presence.CoLocated(LocalPeer);
            var enc = Encounters.Open(nodeIndex, kind, LocalPeer, present);

            var msg = new EncounterOpenedMsg
            {
                NodeIndex = nodeIndex,
                Kind = (byte)kind,
                StartedBy = LocalPeer.Value,
                WindowMs = enc.ActualGatherMs,
                PresentNow = enc.Members.ToArray()
            };

            if (IsHost) Session.Broadcast(NetMsg.EncounterOpened, msg);
            else Session.SendToHost(NetMsg.EncounterOpened, msg);

            OnLog?.Invoke($"[Coop] 节点 {nodeIndex} 遭遇开始" +
                          (enc.ActualGatherMs > 0
                              ? $"（集结中 {enc.ActualGatherMs}ms，{enc.Members.Count} 人）"
                              : "（附近没人可能来，零延迟开打）"));
            return enc;
        }

        /// <summary>
        /// **本地现在能不能操作。** 集结阶段返回 false —— 这段时间要在屏幕上显示倒计时，
        /// 否则玩家会觉得"输入没反应"，那比多等 1 秒还糟。
        ///
        /// 游戏层应当在拦截输入时用它，而不是自己判断。
        /// </summary>
        public bool LocalInputAllowed => Encounters.LocalInputAllowed;

        /// <summary>集结期间的提示文本（给 HUD 用）。没在集结时返回 null。</summary>
        public string GatheringHint()
        {
            var e = Encounters.Current;
            if (e == null || e.Phase != EncounterPhase.Gathering) return null;
            return $"等待队友加入… {e.RemainingMs / 1000.0:0.0}s（{e.Members.Count} 人已就位）";
        }

        /// <summary>进/出战斗。进战斗时用 <see cref="GroupSizeNow"/> 决定按几人算。</summary>
        public void PublishCombatState(bool inCombat)
        {
            Presence.SetInCombat(LocalPeer, inCombat);

            var msg = new PeerPresence
            {
                Peer = LocalPeer.Value,
                NodeIndex = Presence.NodeOf(LocalPeer),
                InCombat = inCombat
            };

            if (IsHost) Session.Broadcast(NetMsg.PeerPresence, msg);
            else Session.SendToHost(NetMsg.PeerPresence, msg);
        }

        /// <summary>
        /// 「我倒了 / 我站起来了」→ **立刻**用可靠通道发出去（用户 m00001）。
        ///
        /// 为什么不能用普通广播：客机独自倒下后正好卡在半个战斗场景里，
        /// 那条"脏了才推"的状态包可能根本推不出去，房主端的回合闸门于是永远等下去
        /// （表现：房主打出的牌动画放了、牌进弃牌堆，但效果不结算）。
        /// 这里走 `SendGuaranteed`（带 ack，丢了自己重发）。
        ///
        /// 房主自己倒下不需要发给任何人：房主就是权威，本地改状态即可；
        /// 房主收到别人的倒下后由 <see cref="OnRemotePresence"/> 统一处理并转手给其他客机。
        /// </summary>
        public void PublishMyDown(bool down)
        {
            Presence.SetDown(LocalPeer, down);

            if (Session == null) return;

            var msg = new PeerPresence
            {
                Peer = LocalPeer.Value,
                NodeIndex = Presence.NodeOf(LocalPeer),
                InCombat = Presence.InCombat(LocalPeer),
                Chapter = Presence.ChapterOf(LocalPeer),
                Down = down
            };

            if (IsHost) Session.Broadcast(NetMsg.PeerPresence, msg);
            else Session.SendGuaranteed(NetMsg.PeerPresence, msg, PeerId.Host, null);
        }

        private void OnRemotePresence(PeerPresence msg)
        {
            if (msg == null) return;
            var peer = new PeerId(msg.Peer);

            Presence.SetNode(peer, msg.NodeIndex);
            Presence.SetInCombat(peer, msg.InCombat);
            Presence.SetChapter(peer, msg.Chapter);   // 他在哪张图上（换章后各走各的）
            Presence.SetDown(peer, msg.Down);         // 他倒了没有（回合闸门的输入，见 PeerPresence.Down）

            OnLog?.Invoke($"[Coop] 位置更新：{msg}");

            // 通知插件层把「倒下」并进它的状态镜像（回合闸门读的是那一份）。
            // 监听方幂等：同一条报文重发、或者主机转手，重复调用都没有副作用。
            try { PresenceApplied?.Invoke(msg); } catch { }

            // 窗口期内走到同一节点 → 并入当前遭遇
            if (Encounters.TryJoin(msg.NodeIndex, peer))
            {
                OnLog?.Invoke($"[Coop] {peer} 在窗口内到达节点 {msg.NodeIndex}，已并入本场战斗");
            }

            // 客户端只能发给主机，所以主机要转一手给其他人
            if (IsHost && msg.Peer != LocalPeer.Value)
            {
                Session.Broadcast(NetMsg.PeerPresence, msg);
            }
        }

        private void OnEncounterOpened(EncounterOpenedMsg msg)
        {
            if (msg == null) return;

            var present = new List<PeerId>();
            for (int i = 0; i < msg.PresentNow.Length; i++) present.Add(new PeerId(msg.PresentNow[i]));

            Encounters.Open(msg.NodeIndex, (NodeKind)msg.Kind, new PeerId(msg.StartedBy), present);
            // 主机转发给其他客户端
            if (IsHost && msg.StartedBy != LocalPeer.Value) Session.Broadcast(NetMsg.EncounterOpened, msg);

            OnLog?.Invoke($"[Coop] {new PeerId(msg.StartedBy)} 在节点 {msg.NodeIndex} 进入战斗（集结中），" +
                          $"{msg.WindowMs}ms 内到同一节点可参战");
        }

        private void OnEncounterLocked(EncounterLockedMsg msg)
        {
            if (msg == null) return;

            var enc = Encounters.Current;
            if (enc != null && enc.NodeIndex == msg.NodeIndex)
            {
                enc.Phase = EncounterPhase.Active;
                enc.Locked = (enc.Locked ?? Difficulty).ForEncounter(msg.Members.Length);
            }

            // 客户端只发主机 → 主机收到后要转给其他客户端
            if (IsHost) Session.Broadcast(NetMsg.EncounterLocked, msg);

            OnLog?.Invoke($"[Coop] 收到锁定：{msg.Members.Length} 人参战，怪血量 {msg.EnemyHp}，" +
                          $"触发阈值 {msg.CardsToTrigger} 张。**之后加入的人不会改变这些数值。**");
        }

        /// <summary>
        /// 现在和我在一起的人数（含自己）。**进战斗的那一刻调用它来定难度：**
        ///     1 人 → 独立战斗，怪按单人算
        ///     2 人 → 共享战斗，怪按两人算
        /// </summary>
        public int GroupSizeNow() => Presence.GroupSizeAt(LocalPeer);

        /// <summary>按当前在场人数取难度档。进战斗时用这个，不要用全局的 Difficulty。</summary>
        public DifficultyProfile DifficultyForCurrentGroup()
            => Difficulty.ForEncounter(GroupSizeNow());

        /// <summary>
        /// **跨玩家交互的统一闸门。** 只有"我和他都在场"才允许互相动手。
        ///
        /// 这条规则是玩法层面的：篝火只有两人都在才能给对方回血，商店赠送同理。
        /// 放在这里而不是散在各处，是为了让"什么时候能交互"只有一个定义。
        /// </summary>
        public bool CanInteractWith(PeerId target, out string reason)
        {
            if (target == LocalPeer) { reason = null; return true; }

            if (!Presence.AreTogether(LocalPeer, target))
            {
                reason = $"{target} 不在同一节点（我在 {Presence.NodeOf(LocalPeer)}，" +
                         $"他在 {Presence.NodeOf(target)}）" +
                         (Presence.InCombat(target) ? "，且他正在战斗中" : "");
                return false;
            }

            reason = null;
            return true;
        }

        public bool CanInteractWith(PeerId target) => CanInteractWith(target, out _);

        // ── 动作日志的执行回调 ────────────────────────────────────

        private bool _executorAttached;

        /// <summary>把日志挂到游戏中。必须在创建会话后、开始游戏前调用一次（重复调用无副作用）。</summary>
        public void AttachExecutor()
        {
            if (_executorAttached) return;
            _executorAttached = true;

            Log.ActionApplied += (action, stage) =>
            {
                if (Executor == null || Codec == null)
                {
                    OnWarning?.Invoke($"[Coop] 没有执行者，动作被丢弃：{action.Debug}");
                    return;
                }

                object decoded;
                try { decoded = Codec.Decode(action.Kind, action.Payload); }
                catch (Exception ex)
                {
                    OnError?.Invoke($"[Coop] 动作解码失败 {action}: {ex.Message}");
                    return;
                }

                var ctx = new ExecutionContext
                {
                    Source = action.SourcePeer,
                    Ordinal = action.Ordinal,
                    Seed = action.Seed,
                    Rng = Random.ForAction(action.SourcePeer, action.Ordinal),
                    // 自己的动作即使走"权威顺序"执行，对执行层来说仍然是"本机动作"。
                    IsLocal = stage == ActionStage.LocalImmediate || action.SourcePeer.Value == LocalPeer.Value,
                    Difficulty = Difficulty,
                    Visible = Visible
                };
                ScopedRandom.Begin(action.SourcePeer, action.Ordinal, Random);
                try
                {
                    Executor.Execute(decoded, ctx);
                }
                catch (Exception ex)
                {
                    // 异常会让本机的动作执行到一半就停，两端立刻分叉 —— 必须报出来
                    OnError?.Invoke($"[Coop] 执行动作时抛异常（会导致分叉）：{action}\n{ex}");
                }
                finally
                {
                    ScopedRandom.End();
                }

                // ★ 校验和**不在这里**采：ActionApplied 只是"这条动作开始执行"的通知，
                //   采样点必须在那之后，统一由下面的 Log.Applied 负责。
            };

            // ★ 逐动作校验和的**唯一**采样点。
            //   ActionLog 在动作真正执行完毕之后才触发 Applied，参数里的 Seq 就是
            //   这条动作的权威序号；两端因此落在同一个逻辑时刻上，不会再差一条。
            //   原来这里用的是 `Log.Count - 1`（"日志里最后一条"），它和"刚执行完的那条"
            //   并不是一回事，一旦错位，后面每条动作的指纹都跟着错一条。
            Log.Applied += action =>
            {
                if (action == null) return;
                PublishCheckpoint(action.Seq);
            };

            Log.ActionOrdered += action =>
            {
                if (IsHost) _pendingBroadcast.Add(action);
            };

            Log.BufferReleased += n => OnLog?.Invoke($"[Coop] 序号空洞填补，放行 {n} 个缓冲动作");
            Log.Log += s => OnLog?.Invoke(s);
        }

        // ── 校验和 ────────────────────────────────────────────────

        /// <summary>
        /// 按**指定的权威序号**采一次状态指纹。
        ///
        /// 序号必须是"这条动作已经在本地执行完毕"的那一条的 Seq：两端只有落在同一个
        /// 逻辑时刻上，指纹才可比。**不能**再用 `Log.Count - 1` 去猜 —— 那是"日志里
        /// 最后一条"，不等于"刚执行完的那条"（空洞、缓冲连锁放行、本地直接执行都会
        /// 让它俩错开），错一条就会让整条校验链永远差一步。
        /// </summary>
        private Checkpoint SampleCheckpoint(long seq)
        {
            if (StateProvider == null) return null;
            try { return StateProvider.Sample(seq, Log.Snapshot()); }
            catch (Exception ex) { OnError?.Invoke("[Coop] 状态采样失败：" + ex.Message); return null; }
        }

        /// <summary>
        /// 无参采样器，给 <see cref="DesyncDetector"/> 用：采"本地已经应用到的那一格"。
        /// 它只是把 <see cref="ActionLog.MaxAppliedSeq"/> 交给上面那个重载，
        /// 序号来源仍然是真实执行水位线，不是列表长度。
        /// </summary>
        private Checkpoint SampleCheckpoint() => SampleCheckpoint(Log.MaxAppliedSeq);

        /// <summary>最近一次采过校验和的序号。同一条序号绝不采第二次。</summary>
        private long _lastSampledSeq = -1;

        /// <summary>
        /// 每个动作**执行完毕**后调一次，参数是那条动作的权威序号。客户端发给主机比对。
        ///
        /// 按序号去重：同一条动作可能既有 Applied 回调、又被 Tick 末尾的兜底采样撞上
        /// （本地直接执行那条路），重复采会在历史里留下两份"同号不同时刻"的指纹，
        /// 反而制造假分叉。去重用的是序号，不是时间。
        /// </summary>
        private void PublishCheckpoint(long seq)
        {
            if (StateProvider == null) return;
            if (seq < 0) return;                  // 还没有权威序号：采了也没法对齐
            if (seq <= _lastSampledSeq) return;   // 这一格已经采过：不重复采

            // 采样前先让插件把共享世界的“待回放”状态落完（见事件注释）。
            try { BeforeCheckpointSample?.Invoke(); }
            catch (Exception ex) { OnWarning?.Invoke("[Coop] 采样前回调异常：" + ex.Message); }

            Checkpoint cp = SampleCheckpoint(seq);
            if (cp == null) return;
            _lastSampledSeq = seq;

            if (IsHost)
            {
                // 主机把自己的校验和存进历史，等客户端逐动作上报后查表比对。
                // 序号由调用方给（刚执行完的那一条），不再是 `Log.Count - 1`。
                Desync.RecordLocal(seq);
                return;
            }

            Session.SendToHost(NetMsg.Checkpoint, cp);
        }

        /// <summary>主机侧：收到客户端的校验和。</summary>
        private void OnRemoteCheckpoint(Checkpoint cp)
        {
            if (!IsHost) return;
            Desync.Verify(PeerId.Host, cp);
        }

        /// <summary>分叉时把完整状态转储发给对方，并把原因写进本地日志。</summary>
        // ── 序号空洞：问答两条腿 ──────────────────────────────────

        /// <summary>
        /// 空洞问答。
        ///
        /// 房主收到 <see cref="GapAskKind.Request"/> → 翻自己的历史，有就回
        /// <see cref="GapAskKind.Found"/>（带原样的 GameAction），没有就回
        /// <see cref="GapAskKind.Unknown"/>。
        ///
        /// 客机收到 Found → 直接塞回 <c>ActionLog.ReceiveOrdered</c>（补回来的一格
        /// 和正常到达完全同一条路，顺序/幂等/连锁放行都由它保证）；
        /// 收到 Unknown → 明确放弃那一格，队列继续走并大声告警。
        ///
        /// **只有"收到回答"才会放弃，永远不会因为等太久而放弃。**
        /// </summary>
        private void OnGapAnswer(PeerId from, ActionGapMsg msg)
        {
            if (msg == null) return;

            if (msg.Kind == (byte)GapAskKind.Request)
            {
                // 只有房主持有权威历史；客机收到别人的请求一律不理。
                if (!IsHost) return;
                if (Log.TryGetBySeq(msg.Seq, out var found) && found != null)
                {
                    Session.SendTo(from, NetMsg.ActionGap,
                        new ActionGapMsg { Kind = (byte)GapAskKind.Found, Seq = msg.Seq, Action = found });
                }
                else
                {
                    Session.SendTo(from, NetMsg.ActionGap,
                        new ActionGapMsg { Kind = (byte)GapAskKind.Unknown, Seq = msg.Seq });
                }
                return;
            }

            if (IsHost) return;   // 房主没有上游，不该收到回答

            if (msg.Kind == (byte)GapAskKind.Found)
            {
                Log.AcceptGapRepair(msg.Action);
            }
            else if (msg.Kind == (byte)GapAskKind.Unknown)
            {
                Log.AbandonGap(msg.Seq, "房主的历史里已没有这一格（超出保留窗口）");
            }
        }

        /// <summary>
        /// 客机收到房主的来源内 ordinal NACK：按原 Source/Ordinal 重发本地尚未定序的动作。
        /// 主机按 (source, ordinal) 幂等；重发不重新本地执行，也不消耗新的 ordinal。
        /// </summary>
        private void OnOrdinalGapRequest(PeerId from, OrdinalGapRequestMsg msg)
        {
            if (msg == null || IsHost) return;
            if (from != PeerId.Host) return;

            GameAction target = null;
            foreach (var ga in Log.PendingOrder)
            {
                if (ga == null) continue;
                if (ga.Source == LocalPeer.Value && ga.Ordinal == msg.Expected)
                {
                    target = ga;
                    break;
                }
            }
            if (target == null)
            {
                OnWarning?.Invoke($"[Coop] 房主请求补发 {LocalPeer}#{msg.Expected}，但本地 PendingOrder 里没有这条；" +
                                  "可能已经确认过或已被清理，未重发。");
                return;
            }

            Session.SendToHost(NetMsg.DoAction, target);
            OnLog?.Invoke($"[Coop] ordinal 缺口补发：{LocalPeer}#{msg.Expected} → 房主");
        }

        /// <summary>两端历史确定分叉了：这一格永远补不上。</summary>
        private void AbandonedGap(long seq)
        {
            OnWarning?.Invoke(
                $"[Coop] ✖✖ 空洞 seq {seq} 补不回来了：房主的历史里已经没有它。" +
                "两端从这一刻起各算各的，现在整份重对齐（见 WORKORDER §13）。");

            // 第二条路：放弃只是"别卡死"，分歧还在。立刻请房主把状态重推一遍。
            RequestResync("序号空洞 seq " + seq + " 已无法补齐");
        }

        // ── 整份重对齐 ────────────────────────────────────────────

        /// <summary>房主侧：某个客机报告历史对不上。</summary>
        public event Action<PeerId, string> ResyncRequested;

        /// <summary>所有端：整份重对齐开始 —— 各模块把自己的全部状态重推一遍。</summary>
        public event Action<string> ResyncStarting;

        private readonly HashSet<PeerId> _resyncPending = new HashSet<PeerId>();
        private readonly HashSet<PeerId> _resyncWarned = new HashSet<PeerId>();

        /// <summary>还没回话的端数（0 = 全员都对齐完了）。</summary>
        public int ResyncPendingCount => _resyncPending.Count;

        /// <summary>
        /// 客机侧：请求房主发起整份重对齐。房主侧调用等价于直接开始。
        /// </summary>
        public void RequestResync(string reason)
        {
            reason = reason ?? string.Empty;
            if (IsHost) { AnnounceResync(reason); return; }
            Session.SendGuaranteed(
                NetMsg.Resync,
                new ResyncMsg { Kind = (byte)ResyncKind.Request, Reason = reason },
                PeerId.Host);
        }

        /// <summary>
        /// 房主侧：广播"开始重对齐"，并让自己也走一遍。
        ///
        /// 为什么要广播而不是只回给请求者：整份重对齐是**全体**语义 ——
        /// 别人身上也可能已经累计了同样的分歧，只是还没到放弃空洞那一步。
        /// 顺手让所有人对齐，比逐个追查便宜得多。
        /// </summary>
        public void AnnounceResync(string reason)
        {
            if (!IsHost) return;
            reason = reason ?? string.Empty;
            OnWarning?.Invoke("[Coop] ⟳ 整份重对齐：" + reason);

            // 先点名单再广播：名单里的端没回 Done 之前，界面会一直显示"某某还在对齐"。
            // 座位号是稠密的 0..N-1，所以按 PlayerCount 枚举就行（不需要另存一份名单）。
            _resyncWarned.Clear();
            _resyncPending.Clear();
            // 0.4.6.34：座位表允许有空洞（局内锁定后不重排），不能再按 0..PlayerCount-1 枚举。
            // 用活跃 Roster + 本地座位作为待回执名单。
            var seats = new HashSet<PeerId>();
            foreach (var seat in Roster) seats.Add(new PeerId(seat));
            seats.Add(Session.LocalPeer);
            foreach (var seat in seats)
            {
                if (seat != Session.LocalPeer) _resyncPending.Add(seat);
            }

            Session.Broadcast(NetMsg.Resync, new ResyncMsg { Kind = (byte)ResyncKind.Begin, Reason = reason });
            ResyncStarting?.Invoke(reason);
        }

        /// <summary>
        /// 每帧看一眼"谁还没回对齐回执"。判据用 <see cref="PeerHealth.Suspect"/> ——
        /// 静默才是可疑，**时间本身不许当结论**，所以这里只提示、不改变任何状态。
        /// </summary>
        private void SweepResyncPending()
        {
            if (!IsHost || _resyncPending.Count == 0) return;

            List<PeerId> late = null;
            foreach (var p in _resyncPending)
            {
                if (_resyncWarned.Contains(p)) continue;
                if (!PeerHealth.Suspect(p)) continue;
                if (late == null) late = new List<PeerId>();
                late.Add(p);
            }
            if (late == null) return;

            foreach (var p in late)
            {
                _resyncWarned.Add(p);
                OnWarning?.Invoke("[Coop] ⚠ " + p + " 还没回重对齐回执（可能正在加载/卡住）。" +
                                  "不阻塞其他人，只是它那边的状态未必已经重新对齐。");
            }
        }

        private void OnResyncMsg(PeerId from, ResyncMsg msg)
        {
            if (msg == null) return;

            if (msg.Kind == (byte)ResyncKind.Request)
            {
                if (!IsHost) return;
                var reason = msg.Reason ?? string.Empty;
                ResyncRequested?.Invoke(from, reason);
                OnWarning?.Invoke("[Coop] ⟳ " + from + " 报告历史对不上，开始整份重对齐：" + reason);
                AnnounceResync(reason);
                return;
            }

            if (msg.Kind == (byte)ResyncKind.Begin)
            {
                if (IsHost) return;   // 房主已经在自己那次 AnnounceResync 里触发过
                ResyncStarting?.Invoke(msg.Reason ?? string.Empty);
                // 回执：房主不知道我这条吃没吃到，就永远不知道"到底对齐完了没有"。
                // 走必达通道（丢了会重发），结果只用来显示与告警，从不阻塞任何流程。
                Session.SendTo(PeerId.Host, NetMsg.Resync,
                               new ResyncMsg { Kind = (byte)ResyncKind.Done, Reason = string.Empty });
                return;
            }

            if (msg.Kind == (byte)ResyncKind.Done)
            {
                if (!IsHost) return;
                _resyncPending.Remove(from);
                _resyncWarned.Remove(from);
            }
        }

        /// <summary>连续多少次"整份重对齐"仍没把两端拉回来。新开一局时清零。</summary>
        private int _divergedRecoveries;

        /// <summary>
        /// 0.4.6.34：新局开始时由房主驱动（经 StartRun/开局确认消息）清零点。
        /// 目前源码里没有其它清零点；不调它跨局累计到 4 会让下一局直接停同步。
        /// </summary>
        public void ResetForNewRun()
        {
            if (IsHost) Session.BeginNewEpoch("new run");
            _divergedRecoveries = 0;
            _resyncPending.Clear();
            _resyncWarned.Clear();
            IsApplyingResync = false;
            OnLog?.Invoke("[Coop] 新局：重置校验和/重对齐计数与待对齐回执");
        }

        private void RequestDumpExchange(string reason)
        {
            if (StateProvider == null) return;
            string dump;
            try { dump = StateProvider.Dump(Log.Count - 1, Log.Snapshot()); }
            catch (Exception ex) { dump = "<转储失败：" + ex.Message + ">"; }

            // 分叉 ≠ 这局不能玩了。先整份重对齐（L2）：两端各自把状态整份重推一遍，
            // 绝大多数"某一端算错了一步"都能这样拉回来，玩家什么都感觉不到。
            // 连续 3 次都拉不回来，才承认是真分叉，停下来交日志（L3 的人工兜底）。
            _divergedRecoveries++;
            OnWarning?.Invoke($"⚠ 校验和连续不一致（{reason}）→ 整份重对齐一次（第 {_divergedRecoveries} 次）");

            var msg = new StringMsg { Text = dump };
            Session.Broadcast(NetMsg.StateDump, msg, reliable: true);

            if (_divergedRecoveries <= 3)
            {
                Desync.ClearStreak();
                RequestResync("校验和连续不一致");
                return;
            }

            OnError?.Invoke($"⚠ 连续 {_divergedRecoveries} 次重对齐后两端仍然不一致（{reason}）。" +
                            "双方完整状态已写进各自日志，请把所有日志提交给开发者。这一局已停止同步。");
            Session.Broadcast(NetMsg.Kick, new StringMsg { Text = "state-diverged" });
        }

        // ── 工具 ──────────────────────────────────────────────────

        /// <summary>0.4.6.34：最近一次整份重对齐是否正在应用（期间拒绝本地提交）。</summary>
        public bool IsApplyingResync { get; private set; }

        private bool _terminated;
        public bool Terminated => _terminated;
        public event Action<string> RoomTerminated;
        public event Action<PeerId> LinkRestored;
        public event Action<PeerId, LinkState> PeerLinkStateChanged;

        /// <summary>
        /// 0.4.6.34：Steam 链路从 Recovering/LinkDead 恢复 Connected。
        /// - 客机对 Host：把 `_pendingOrder` 里全部未定序本地动作按原 (Source, Ordinal) 重发；
        /// - 马上重发未确认的 Guaranteed 包（Close 清掉了可靠队列）；
        /// - 把 LinkRestored 抛给 Plugin（StatePusher.ForceAll / EnemySync.InvalidateLastSent）。
        /// </summary>
        private void OnLinkRestored(PeerId peer)
        {
            OnLog?.Invoke("[Coop] 链路恢复：" + peer);
            try
            {
                if (!IsHost && peer == PeerId.Host)
                {
                    int n = 0;
                    foreach (var ga in Log.PendingOrder)
                    {
                        if (ga == null) continue;
                        Session.SendToHost(NetMsg.DoAction, ga);
                        n++;
                    }
                    if (n > 0) OnLog?.Invoke("[Coop] 链路恢复：重发 " + n + " 条未定序本地动作");
                }
                Session.ResendPendingNow();
            }
            catch (Exception ex) { OnWarning?.Invoke("[Coop] LinkRestored 补偿失败：" + ex.Message); }
            try { LinkRestored?.Invoke(peer); } catch { }
        }

        /// <summary>
        /// 客机会话就绪/纪元前推：重建期间可能丢过报文，把尚未定序的本地动作按原
        /// (Source, Ordinal) 重发（房主按来源幂等）；若会话头领先本机，再显式要缺失的 Seq。
        /// </summary>
        private void OnSessionInfoReceived(SessionInfoMsg info)
        {
            if (IsHost || info == null) return;
            _rangeRequestedFor = -1;   // 新会话/重连信息：允许重新请求当前 head
            int resent = 0;
            foreach (var ga in Log.PendingOrder)
            {
                if (ga == null || ga.Source != LocalPeer.Value) continue;
                Session.SendToHost(NetMsg.DoAction, ga);
                resent++;
            }
            if (resent > 0)
                OnLog?.Invoke($"[Coop] 会话身份就绪（e{info.Epoch}）：重发 {resent} 条未定序本地动作");

            if (info.HeadSeq >= 0 && info.HeadSeq > Log.MaxAppliedSeq)
            {
                long missing = Log.NextExpectedSeq;
                RequestRange(missing, info.HeadSeq);
                OnLog?.Invoke($"[Coop] 会话头领先（head {info.HeadSeq} / applied {Log.MaxAppliedSeq}）：" +
                              $"请求补发 seq {missing}..{info.HeadSeq}");
            }
        }

        /// <summary>客机请求一段权威历史（不直接接受来自普通游戏逻辑的调用；仅恢复路径使用）。</summary>
        private long _rangeRequestedFor = -1;

        private void RequestRange(long fromSeq, long toSeq)
        {
            if (IsHost || fromSeq < 0 || toSeq < fromSeq) return;
            if (_rangeRequestedFor == toSeq) return;    // 同一个 head 只问一次；等回答改变状态
            _rangeRequestedFor = toSeq;
            Session.SendTo(PeerId.Host, NetMsg.ActionRangeRequest,
                new ActionRangeRequestMsg { FromSeq = fromSeq, ToSeq = toSeq });
        }

        /// <summary>房主：按窗口（最多 64 条）回答客机的历史补发请求；已裁掉则明确 NeedResync。</summary>
        private void OnRangeRequest(PeerId from, ActionRangeRequestMsg msg)
        {
            if (!IsHost || msg == null || from == PeerId.Host || from == LocalPeer) return;
            long head = Log.HeadSeq;
            long min = Log.MinRetainedSeq;
            long reqFrom = Math.Max(0, msg.FromSeq);

            if (reqFrom < min)
            {
                Session.SendTo(from, NetMsg.ActionRangeBatch, new ActionRangeBatchMsg
                {
                    FromSeq = reqFrom, ToSeq = msg.ToSeq, HeadSeq = head, MinRetainedSeq = min,
                    NeedResync = true, Reason = "历史窗口已裁掉请求起点", Actions = Array.Empty<GameAction>()
                });
                OnWarning?.Invoke($"[Coop] {from} 请求的历史起点 seq {reqFrom} 已低于 MinRetainedSeq {min} → NeedResync");
                return;
            }
            if (reqFrom > head)
            {
                Session.SendTo(from, NetMsg.ActionRangeBatch, new ActionRangeBatchMsg
                {
                    FromSeq = reqFrom, ToSeq = reqFrom, HeadSeq = head, MinRetainedSeq = min,
                    NeedResync = false, Reason = "request beyond head", Actions = Array.Empty<GameAction>()
                });
                return;
            }

            long to = Math.Min(Math.Min(msg.ToSeq, head), reqFrom + 63);
            if (to < reqFrom) to = reqFrom;
            var list = new List<GameAction>();
            Log.TryGetRange(reqFrom, to, list);
            Session.SendTo(from, NetMsg.ActionRangeBatch, new ActionRangeBatchMsg
            {
                FromSeq = reqFrom, ToSeq = to, HeadSeq = head, MinRetainedSeq = min,
                NeedResync = false, Actions = list.ToArray()
            });
            OnLog?.Invoke($"[Coop] Range 补发：{from} 请求 {msg.FromSeq}..{msg.ToSeq} → 实际补 " +
                          (list.Count == 0 ? "空" : (reqFrom + ".." + to)) + "（head " + head + "）");
        }

        /// <summary>客机：应用一批历史；若房主历史被裁掉，明确转交 Resync（不猜测）。</summary>
        private void OnRangeBatch(PeerId from, ActionRangeBatchMsg msg)
        {
            if (IsHost || msg == null || from != PeerId.Host) return;
            _rangeRequestedFor = -1;   // 回答已到，允许窗口分页/下一次请求
            if (msg.NeedResync)
            {
                OnWarning?.Invoke("[Coop] Range 补发失败：" + (msg.Reason ?? "历史已被裁掉") + " → 整份重对齐");
                RequestResync("Range 历史不可补：" + (msg.Reason ?? ""));
                return;
            }

            int n = 0;
            if (msg.Actions != null)
            {
                for (int i = 0; i < msg.Actions.Length; i++)
                {
                    var a = msg.Actions[i];
                    if (a == null) continue;
                    Log.ReceiveOrdered(a);
                    n++;
                }
            }
            OnLog?.Invoke($"[Coop] Range 收到：{n} 条，head {msg.HeadSeq}，applied {Log.MaxAppliedSeq}");

            if (msg.HeadSeq > Log.MaxAppliedSeq)
            {
                long next;
                if (msg.Actions != null && msg.Actions.Length > 0)
                    next = Math.Max(Log.NextExpectedSeq, msg.Actions[msg.Actions.Length - 1].Seq + 1);
                else
                    next = Log.NextExpectedSeq;
                if (next <= msg.HeadSeq) RequestRange(next, msg.HeadSeq);
            }
        }

        /// <summary>房主在每个 ActionBatch 后广播的 head；客机只在确认“没有待补的 gap”时请求 Range。</summary>
        private void OnHeadSeqSync(PeerId from, HeadSeqSyncMsg msg)
        {
            if (IsHost || msg == null || from != PeerId.Host) return;
            if (IsApplyingResync) return;
            if (msg.HeadSeq > Log.MaxAppliedSeq && Log.GapSize == 0)
            {
                long fromSeq = Log.NextExpectedSeq;
                if (fromSeq <= msg.HeadSeq)
                {
                    OnLog?.Invoke($"[Coop] HeadSeqSync 发现尾缺口：applied {Log.MaxAppliedSeq} / head {msg.HeadSeq}" +
                                  $" → 请求 Range {fromSeq}..{msg.HeadSeq}");
                    RequestRange(fromSeq, msg.HeadSeq);
                }
            }
            else if (msg.HeadSeq <= Log.MaxAppliedSeq)
            {
                _rangeRequestedFor = -1;   // 已追上，下次 head 可再次请求
            }
        }

        public bool RetryPeerLink(PeerId peer) => Session != null && Session.RetryPeerLink(peer);
        /// <summary>本机对房主的链路状态（房主恒 Connected；客机见传输实现）。</summary>
        public LinkState HostLinkState => Session?.HostLinkState ?? LinkState.LinkDead;
        public LinkState LinkStateOf(PeerId peer) => Session?.LinkStateOf(peer) ?? LinkState.Connecting;
        public void LockRunSeats() => Session?.LockRunSeats();
        public void UnlockRunSeats() => Session?.UnlockRunSeats();
        public void ResetRunSeats() => Session?.ResetRunSeats();

        /// <summary>
        /// 身份恒等式：房主必须是座位 0，客机必须是有效且非 0 的座位。
        /// 0.4.6.34 的最小自检；违反时提交门控会拒绝本地动作并给出原因。
        /// </summary>
        public bool IdentityValid
        {
            get
            {
                if (Session == null || Session.Role == SessionRole.Offline) return false;
                return Session.Role == SessionRole.Host
                    ? LocalPeer.Value == 0
                    : LocalPeer.Value > 0;
            }
        }

        /// <summary>
        /// 0.4.6.34 的统一本地 ordinal 分配入口（SubmitAction 与 SubmitForeignAction 共用）。
        /// 失败时**不消耗** _localOrdinal；调用方负责把 rejectReason 可见地告诉玩家并解锁 UI。
        /// 房主不检查客机 LinkState；客机必须与服务端 Connected 且本地 ordinal 与
        /// ActionLog 的 expectedOrdinal 对齐。
        /// </summary>
        public string LastLocalRejectReason { get; private set; }

        public bool TryAllocateLocalOrdinal(out int ordinal, out string rejectReason)
        {
            ordinal = -1;
            rejectReason = null;
            LastLocalRejectReason = null;

            if (Session == null)
            {
                rejectReason = "没有会话";
                LastLocalRejectReason = rejectReason;
                return false;
            }

            // 没有联机会话（离线/纯单机）时直接放行，不拦单机流程。
            if (Session.Role == SessionRole.Offline)
            {
                ordinal = NextOrdinal(LocalPeer.Value);
                return true;
            }

            if (IsHost != (Session.Role == SessionRole.Host))
            {
                rejectReason = "角色与身份不一致";
                LastLocalRejectReason = rejectReason;
                return false;
            }

            if (!IdentityValid)
            {
                rejectReason = "房间身份不一致（座位与角色不符），请重开房间";
                LastLocalRejectReason = rejectReason;
                return false;
            }

            if (_terminated)
            {
                rejectReason = "房间已结束";
                LastLocalRejectReason = rejectReason;
                return false;
            }

            if (IsApplyingResync)
            {
                rejectReason = "正在整份重对齐，请稍后再操作";
                LastLocalRejectReason = rejectReason;
                return false;
            }

            if (!IsHost && Session.HostLinkState != LinkState.Connected)
            {
                rejectReason = "与房主的连接尚未恢复（" + Session.HostLinkState + "）";
                LastLocalRejectReason = rejectReason;
                return false;
            }

            if (!IsHost)
            {
                int expected = Log.ExpectedOrdinalOf(LocalPeer.Value);
                if (_localOrdinal != expected)
                {
                    rejectReason = "本地动作序号未对齐（本地 " + _localOrdinal + "，期待 " + expected + "）";
                    LastLocalRejectReason = rejectReason;
                    return false;
                }
            }

            ordinal = NextOrdinal(LocalPeer.Value);
            return true;
        }

        private int NextOrdinal(int source) => _localOrdinal++;

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine("[Coop] 会话状态 ------------------------------------");
            sb.AppendLine($"  角色        : {(Session == null ? "Offline" : (IsHost ? "Host" : "Client"))}");
            sb.AppendLine($"  本地座位    : {LocalPeer}");
            sb.AppendLine($"  玩家数      : {Session?.PlayerCount ?? 0}");
            sb.AppendLine($"  一局随机    : {Random}");
            sb.AppendLine($"  已执行动作  : {Log.Count}");
            sb.AppendLine($"  待确认序号  : {Log.PendingOrderCount}");
            sb.AppendLine($"  缓冲/空洞   : {Log.BufferedCount} / {Log.GapSize}");
            sb.AppendLine($"  历史摘要    : {Log.HistoryHash():X16}");
            sb.AppendLine($"  分叉次数    : {Desync.DesyncCount}{(Desync.Diverged ? "（已停止联机）" : "")}");
            sb.AppendLine($"  我在场人数  : {GroupSizeNow()}（决定怪按几人算）");
            sb.AppendLine($"  位置        :\n{Presence.Describe()}");
            if (Encounters.Current != null)
                sb.AppendLine($"  进行中遭遇  : {Encounters.Current}");
            if (StateProvider != null) sb.AppendLine($"  游戏状态    : {StateProvider.Describe()}");
            sb.AppendLine($"  最近动作    :\n{Log.DumpRecent(8)}");
            sb.AppendLine("--------------------------------------------------");
            return sb.ToString();
        }

        public string DescribeShort()
        {
            string gap = Log.GapSize > 0 ? $" ⚠空洞{Log.GapSize}" : "";
            string pend = Log.PendingOrderCount > 0 ? $" 待确认{Log.PendingOrderCount}" : "";
            string hint = GatheringHint();
            return $"[COOP] {(IsHost ? "主机" : "客户端")} {LocalPeer} | 在场 {GroupSizeNow()} 人\n"
                 + $"动作 {Log.Count}{pend}{gap} | 分叉 {Desync.DesyncCount}\n"
                 + (hint != null
                        ? "⏳ " + hint + "\n"
                        : (Desync.Diverged ? "⚠ 已检测到分叉，联机停止" : "F9 面板 · F10 断开 · F11 详情"));
        }
    }

    /// <summary>日志的只读快照由 <see cref="ActionLog.Snapshot"/> 提供。</summary>
}
