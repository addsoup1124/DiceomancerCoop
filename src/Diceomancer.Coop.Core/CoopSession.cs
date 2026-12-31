using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;

namespace Diceomancer.Coop
{
    /// <summary>会话角色。</summary>
    public enum SessionRole { Offline, Host, Client }

    /// <summary>
    /// 单个对端的链路状态（0.4.6.34）。Steam/LiteNet 各自实现；语义：
    /// Connecting = 还没确认首包；Connected = 收到过对端包且可用；
    /// Recovering = 已 CloseP2P 并发出过一次探测；LinkDead = 重建失败，等用户操作。
    /// </summary>
    public enum LinkState { Connecting = 0, Connected = 1, Recovering = 2, LinkDead = 3 }

    /// <summary>传输层抽象。实现有两个：LiteNetLib（IP 直连/调试）和 Steam（好友 P2P）。</summary>
    public interface ITransport : IDisposable
    {
        /// <summary>本局固定的 runSeed（由主机决定）。</summary>
        int RunSeed { get; }
        /// <summary>本机座位号。</summary>
        PeerId LocalPeer { get; }
        /// <summary>是否为主机。</summary>
        bool IsHost { get; }
        /// <summary>
        /// 本机对房主（host）的链路状态。房主端恒为 Connected；客户端用来在提交本地动作前
        /// 判断是否被允许（0.4.6.34）。LiteNet 目前恒为 Connected；Steam 走四态。
        /// </summary>
        LinkState HostLinkState { get; }
        /// <summary>0.4.6.34：查询任意 peer 的链路状态（UI 渲染连接状态用）。</summary>
        LinkState LinkStateOf(PeerId peer);
        /// <summary>
        /// 传输拓扑：<c>true</c> = 网状（Steam 大厅，客人之间也能直连）；
        /// <c>false</c> = 星形（LiteNetLib IP 直连，客人只连房主）。
        ///
        /// ★ 2026-10-26（三人房扣两次血）：这个标记决定两件事 ——
        ///   ① 星形下客人之间不通，房主**必须**转发状态报文；网状下不需要，转发只是兜底；
        ///   ② 网状下同一条报文会到两次（客人直发一份 + 房主转发一份），接收侧必须去重。
        /// 2 人房两种情况都碰不到（客人的广播只到房主，房主转发回来的那份被自回声判定丢掉），
        /// 所以这个缺陷只在 3 人及以上暴露。
        /// </summary>
        bool IsMesh { get; }
        /// <summary>已连接玩家数（含主机）。</summary>
        int PlayerCount { get; }
        string[] PlayerNames { get; }

        void Pump();
        void Broadcast(byte[] data, bool reliable);
        void SendTo(PeerId target, byte[] data, bool reliable);

        event Action<PeerId, byte[], bool> PacketReceived;   // (sender, payload, reliable)
        event Action<PeerId, string, bool> PeerChanged;       // (peer, name, joined) —— 只表示成员进出，不表示链路恢复
        /// <summary>0.4.6.34：单个 peer 的链路状态变化（Connecting/Connected/Recovering/LinkDead）。</summary>
        event Action<PeerId, LinkState> PeerLinkStateChanged;
        /// <summary>0.4.6.34：链路从 Recovering/LinkDead 恢复为 Connected 时触发一次（用于重发/重推）。</summary>
        event Action<PeerId> LinkRestored;
        /// <summary>0.4.6.34：房间被迫终止（房主离场、房主 P2P 失败等）。reason 给用户看。</summary>
        event Action<string> RoomTerminated;
        /// <summary>手动重新探测某 peer 的链路（UI 的“重新探测”按钮用）。</summary>
        bool RetryPeerLink(PeerId peer);
        void LockRunSeats();
        void UnlockRunSeats();
        void ResetRunSeats();
        /// <summary>
        /// 一局的 runSeed 确定了（主机建会话时、或客户端握手完成时）。
        ///
        /// **客户端必须等到这个事件再初始化随机流** —— 在它之前 <see cref="RunSeed"/> 还是 0，
        /// 这时候建 RunRandom 会得到和主机完全不同的序列。这是真实踩过的 bug：
        /// 两端动作种子不同、掷骰结果不同、但历史摘要看起来还"一致"（因为摘要里存的是各自算的种子）。
        /// </summary>
        event Action<int> RunSeedReceived;
        event Action<string> Log;
        event Action<string> Error;
    }

    /// <summary>
    /// 会话：负责握手、座位表、消息分帧，把字节发给传输层。
    ///
    /// 与上一版的区别：**没有随机数消息了。**
    /// 一局的种子在握手时下发一次，之后每个动作自带派生种子，各端各算。
    /// </summary>
    public sealed class CoopSession : IDisposable
    {
        /// <summary>内容版本。两端不一致必然分叉，直接拒绝连接。</summary>
        public const int ContentVersion = 7;   // 7：所有帧带 SessionId/Epoch/Incarnation 会话封包
        /// <summary>每帧在 opcode 之后的会话封包字节数：long+int+uint = 16。</summary>
        public const int EnvelopeBytes = 16;

        /// <summary>
        /// 本 MOD 的版本号（`DiceomancerCoop.dll` 的版本），由插件在 Awake 里赋值。
        ///
        /// 为什么 Core 里要留这么一个字段：握手是 Core 的事，而版本号只有插件知道。
        /// 两端版本不同 = 对同一条命令的理解可能不同 = 必然分叉，所以必须**在握手阶段**
        /// 就拒绝，而不是让两端各算各的然后靠校验和事后发现。
        ///
        /// 默认值 "0" 表示"没人告诉过我版本"——这种情况也按不一致处理（宁可拒绝也不放行）。
        /// </summary>
        public static string CoopVersion = "0";

        private readonly ITransport _transport;

        /// <summary>底层传输层（插件要拿它问 Steam 大厅号之类的信息）。</summary>
        public ITransport Transport => _transport;
        private readonly NetDataWriter _writer = new NetDataWriter(true, 1024);
        private readonly Dictionary<byte, Action<PeerId, NetDataReader>> _handlers
            = new Dictionary<byte, Action<PeerId, NetDataReader>>();

        // ── 送达确认（只服务一次性事件，见 WORKORDER §1.3）──────────
        private sealed class PendingSend
        {
            public uint Seq;
            public NetMsg Msg;
            public byte[] Data;
            public PeerId Target;
            public double NextAt;
            public int Tries;
            public Action<bool> Done;
        }

        private readonly Dictionary<uint, PendingSend> _pending = new Dictionary<uint, PendingSend>();
        private readonly List<uint> _sweepIds = new List<uint>(32);
        private readonly Dictionary<int, uint> _maxSeen = new Dictionary<int, uint>();
        private readonly HashSet<long> _seen = new HashSet<long>();
        private readonly Dictionary<int, uint> _peerIncarnation = new Dictionary<int, uint>();
        private bool _isHostSession;
        private long _sessionId;
        private int _epoch;
        private uint _localIncarnation;
        private uint _hostIncarnation;
        private long _lastHelloSessionId = long.MinValue;
        private int _lastHelloEpoch = int.MinValue;
        private uint _seqOut;
        private static readonly bool _ackOff =
            Environment.GetEnvironmentVariable("DICE_COOP_ACK") == "0";
        /// <summary>Guaranteed 事件最多重发几次；到上限必须注销并通知失败，不能无限重发。</summary>
        public const int MaxGuaranteedTries = 8;

        /// <summary>已发出但还没被确认的事件条数（诊断用）。</summary>
        public int PendingAckCount => _pending.Count;

        /// <summary>某个事件最终确认送达（ok=true）或确认送不到（ok=false）。</summary>
        public event Action<uint, bool> AckResolved;

        public event Action<string> Traffic;
        public event Action<string> Log;
        public event Action<string> Error;
        public event Action<PeerId, string, bool> PeerChanged;
        public event Action<PeerId, LinkState> PeerLinkStateChanged;
        public event Action<PeerId> LinkRestored;
        public event Action<string> RoomTerminated;
        /// <summary>转发自传输层：一局的 runSeed 确定了。</summary>
        public event Action<int> RunSeedReceived;
        /// <summary>客机收到/房主广播的会话身份与水位（重连补发可据此决定范围）。</summary>
        public event Action<SessionInfoMsg> SessionInfoReceived;
        /// <summary>已确认的会话纪元发生变化（客机从房主帧/Info 前推时触发）。</summary>
        public event Action<int> EpochChanged;

        public SessionRole Role { get; private set; } = SessionRole.Offline;
        /// <summary>0.4.6.34：房主恒 0、客机必须是有效非 0 座位的身份自检。</summary>
        public bool IdentityValid
        {
            get
            {
                if (Role == SessionRole.Offline) return false;
                return Role == SessionRole.Host ? LocalPeer.Value == 0 : LocalPeer.Value > 0;
            }
        }
        /// <summary>本机对房主的链路状态（房主恒 Connected；客机见实现）。</summary>
        public LinkState HostLinkState => _transport?.HostLinkState ?? LinkState.LinkDead;
        public LinkState LinkStateOf(PeerId peer) => _transport?.LinkStateOf(peer) ?? LinkState.Connecting;
        public PeerId LocalPeer => _transport?.LocalPeer ?? PeerId.None;
        public int Seed => _transport?.RunSeed ?? 0;
        public bool IsHost => Role == SessionRole.Host;
        public int PlayerCount => _transport?.PlayerCount ?? 0;
        public string[] PlayerNames => _transport?.PlayerNames ?? Array.Empty<string>();
        /// <summary>当前已确认的会话 id；客机在首次 SessionInfo 之前为 0。</summary>
        public long SessionId => _sessionId;
        /// <summary>当前会话纪元；房主从 1 起，每次新局/重置递增。</summary>
        public int Epoch => _epoch;
        /// <summary>本进程本次连接的化身编号（重连/新进程会变）。</summary>
        public uint LocalIncarnation => _localIncarnation;
        /// <summary>宿主化身；客机从 SessionInfo 得到。</summary>
        public uint HostIncarnation => _hostIncarnation;
        /// <summary>由 CoopRuntime 填：本机已应用的 ActionLog 水位。</summary>
        public Func<long> AppliedSeqProvider { get; set; }
        public Func<long> HeadSeqProvider { get; set; }
        public Func<long> MinRetainedSeqProvider { get; set; }
        public Func<int> LastSentOrdinalProvider { get; set; }

        /// <summary>收到对端动作。</summary>
        public event Action<GameAction> ActionReceived;
        /// <summary>收到主机下发的权威顺序。</summary>
        public event Action<ActionBatch> OrderReceived;
        /// <summary>收到状态校验和。</summary>
        public event Action<Checkpoint> CheckpointReceived;
        /// <summary>收到状态快照（分叉排查）。</summary>
        public event Action<string> DumpReceived;
        /// <summary>收到某人的位置/战斗状态。</summary>
        public event Action<PeerPresence> PeerPresenceReceived;
        /// <summary>紫雾推进（主机权威）。**已退役**（2026-10-23 F6）：世界层已不再订阅，保留只为解码老报文。</summary>
        public event Action<FogStepMsg> FogStepReceived;
        /// <summary>有人在某节点开战了。</summary>
        public event Action<EncounterOpenedMsg> EncounterOpenedReceived;
        /// <summary>聊天。</summary>
        public event Action<PeerId, string> ChatReceived;

        public CoopSession(ITransport transport)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            Role = _transport.IsHost ? SessionRole.Host : SessionRole.Client;
            _isHostSession = Role == SessionRole.Host;
            _localIncarnation = NewIncarnation();
            if (_isHostSession)
            {
                _sessionId = NewSessionId();
                _epoch = 1;
            }

            _transport.PacketReceived += OnPacket;
            _transport.Log += s => Log?.Invoke(s);
            _transport.Error += s => Error?.Invoke(s);
            _transport.PeerChanged += (id, name, joined) =>
            {
                PeerChanged?.Invoke(id, name, joined);
                if (joined) OnPeerJoinedForHandshake(id);
                else _peerIncarnation.Remove(id.Value);
            };
            _transport.PeerLinkStateChanged += (id, state) => PeerLinkStateChanged?.Invoke(id, state);
            _transport.LinkRestored += id =>
            {
                LinkRestored?.Invoke(id);
                if (_isHostSession) SendSessionInfoTo(id);
                else if (id == PeerId.Host) SendSessionHello();
            };
            _transport.RoomTerminated += reason => RoomTerminated?.Invoke(reason);
            _transport.RunSeedReceived += s => RunSeedReceived?.Invoke(s);

            Log?.Invoke($"[Coop] 会话建立：角色 {Role}，座位 {LocalPeer}，runSeed {Seed}，内容版本 {ContentVersion}");
            if (Role == SessionRole.Host && Seed != 0) RunSeedReceived?.Invoke(Seed);
            if (!_isHostSession && PlayerCount > 1) SendSessionHello();
        }

        public void Pump()
        {
            _transport.Pump();
            SweepPending();
        }
        public void Dispose() => _transport.Dispose();

        public bool RetryPeerLink(PeerId peer) => _transport != null && _transport.RetryPeerLink(peer);
        public void LockRunSeats() => _transport?.LockRunSeats();
        public void UnlockRunSeats() => _transport?.UnlockRunSeats();
        public void ResetRunSeats() => _transport?.ResetRunSeats();

        /// <summary>
        /// 0.4.6.34：LinkRestored 后把还没确认的 Guaranteed 包立即重发一次
        /// （CloseP2PSessionWithUser 会清掉 Steam 的可靠队列，不能等原来的 NextAt）。
        /// </summary>
        public void ResendPendingNow()
        {
            if (_pending.Count == 0) return;
            double now = CoopClock.Seconds;
            foreach (var p in _pending.Values)
            {
                if (p == null) continue;
                _transport.SendTo(p.Target, p.Data, true);
                p.NextAt = now + 0.25;
            }
            Log?.Invoke($"[Coop] 链路恢复：立即重发 {_pending.Count} 条未确认的 Guaranteed 包");
        }

        /// <summary>注册某类消息的处理者。</summary>
        public void Register<T>(NetMsg msg, Action<PeerId, T> handler) where T : INetSerializable, new()
        {
            _handlers[(byte)msg] = (sender, reader) =>
            {
                var value = new T();
                value.Deserialize(reader);
                handler(sender, value);
            };
        }

        // ── 发送 ──────────────────────────────────────────────────

        public void SendToHost<T>(NetMsg msg, T value, bool reliable = true) where T : INetSerializable
        {
            if (IsHost) { Broadcast(msg, value); return; }
            _transport.SendTo(PeerId.Host, Frame(msg, value), reliable);
            Traffic?.Invoke($"→ {msg}");
        }

        public void Broadcast<T>(NetMsg msg, T value, bool reliable = true) where T : INetSerializable
        {
            _transport.Broadcast(Frame(msg, value), reliable);
            Traffic?.Invoke($"→ {msg} (all)");
        }

        public void SendTo<T>(PeerId target, NetMsg msg, T value, bool reliable = true) where T : INetSerializable
        {
            if (target == LocalPeer) return;
            _transport.SendTo(target, Frame(msg, value), reliable);
            Traffic?.Invoke($"→ {msg} → {target}");
        }

        public void SendChat(string text) => Broadcast(NetMsg.Chat, new StringMsg { Text = text });

        private byte[] Frame<T>(NetMsg msg, T value) where T : INetSerializable
        {
            _writer.Reset();
            _writer.Put((byte)msg);
            WriteEnvelope(_writer);
            value.Serialize(_writer);
            return _writer.CopyData();
        }

        private void WriteEnvelope(NetDataWriter writer)
        {
            writer.Put(_sessionId);
            writer.Put(_epoch);
            writer.Put(_localIncarnation);
        }

        // ── 接收 ──────────────────────────────────────────────────

        private void OnPacket(PeerId sender, byte[] payload, bool reliable)
        {
            if (payload == null || payload.Length < 1) return;
            var reader = new NetDataReader(payload);
            byte opcode = reader.GetByte();
            if (reader.AvailableBytes < EnvelopeBytes)
            {
                // SteamTransport 的链路探测是裸 Ping（不走会话帧）；它是传输级活性探测，
                // 仍要回一个带当前会话封包的 Pong，否则重连方收不到回包、链路无法回到 Connected。
                if ((NetMsg)opcode == NetMsg.Ping) { SendPong(sender); return; }
                Error?.Invoke($"[Coop] 收到旧协议/缺封包的 {(NetMsg)opcode}（{payload.Length}B），已丢弃；两端需同为 0.4.6.36+");
                return;
            }
            long sid = reader.GetLong();
            int epoch = reader.GetInt();
            uint incarnation = reader.GetUInt();
            Traffic?.Invoke($"← {(NetMsg)opcode} ← {sender} (sid {sid}, e{epoch}, inc{incarnation}, {payload.Length}B)");

            // 会话握手消息本身不受封包过滤，否则首次交换身份会被鸡生蛋挡住。
            if ((NetMsg)opcode == NetMsg.SessionHello) { OnSessionHello(sender, reader); return; }
            if ((NetMsg)opcode == NetMsg.SessionInfo) { OnSessionInfo(sender, reader); return; }
            if (!AcceptEnvelope(sender, sid, epoch, incarnation)) return;

            // 回执与外包装在"业务处理者"之前拦下来，业务代码完全看不到它们。
            if ((NetMsg)opcode == NetMsg.Guaranteed) { OnGuaranteed(sender, reader); return; }
            if ((NetMsg)opcode == NetMsg.Ack) { OnAckPacket(sender, reader); return; }

            Action<PeerId, NetDataReader> handler;
            if (_handlers.TryGetValue(opcode, out handler))
            {
                try { handler(sender, reader); }
                catch (Exception ex) { Error?.Invoke($"处理 {(NetMsg)opcode} 失败：{ex.Message}"); }
                return;
            }
            DispatchBuiltin(opcode, sender, reader);
        }

        /// <summary>统一入站过滤：会话/纪元/化身不匹配的包在进入任何业务处理器前丢掉。</summary>
        private bool AcceptEnvelope(PeerId sender, long sid, int epoch, uint incarnation)
        {
            if (_isHostSession)
            {
                if (sid != _sessionId || epoch != _epoch)
                {
                    // 可能是客机还在用旧会话/旧纪元；把当前身份发回去让它更新，而不是放行。
                    if (sender != PeerId.Host && sender != LocalPeer) SendSessionInfoTo(sender);
                    return false;
                }
                uint known;
                if (_peerIncarnation.TryGetValue(sender.Value, out known))
                {
                    if (known != incarnation)
                    {
                        Log?.Invoke($"[Coop] 丢弃 {sender} 的旧化身包（已知 {known}，收到 {incarnation}）");
                        SendSessionInfoTo(sender);
                        return false;
                    }
                }
                else _peerIncarnation[sender.Value] = incarnation;   // 首次见到，先登记
                return true;
            }

            if (_sessionId == 0 || sid != _sessionId)
            {
                SendSessionHello();
                return false;
            }
            if (sender == PeerId.Host)
            {
                if (epoch < _epoch) return false;           // 旧 epoch：丢弃
                if (epoch > _epoch) SetEpoch(epoch);        // 房主前推：接受新 epoch
                if (_hostIncarnation != 0 && incarnation != _hostIncarnation) return false;
                return true;
            }
            if (epoch != _epoch) return false;
            uint knownPeer;
            if (_peerIncarnation.TryGetValue(sender.Value, out knownPeer))
            {
                if (knownPeer != incarnation) return false;
            }
            else _peerIncarnation[sender.Value] = incarnation;
            return true;
        }

        private void SetEpoch(int epoch)
        {
            if (_epoch == epoch) return;
            _epoch = epoch;
            _lastHelloSessionId = long.MinValue;
            _lastHelloEpoch = int.MinValue;
            Log?.Invoke($"[Coop] 会话纪元 → {epoch}");
            try { EpochChanged?.Invoke(epoch); } catch { }
        }

        private void OnPeerJoinedForHandshake(PeerId peer)
        {
            if (peer == LocalPeer) return;
            if (_isHostSession) SendSessionInfoTo(peer);
            else if (peer == PeerId.Host) SendSessionHello();
        }

        private void SendSessionInfoTo(PeerId target, bool accepted = true, string reason = null)
        {
            if (!_isHostSession || target == LocalPeer) return;
            SendTo(target, NetMsg.SessionInfo, BuildSessionInfo(accepted, reason, target));
        }

        private SessionInfoMsg BuildSessionInfo(bool accepted, string reason, PeerId target)
        {
            uint clientInc = 0;
            if (target.Value != LocalPeer.Value) _peerIncarnation.TryGetValue(target.Value, out clientInc);
            return new SessionInfoMsg
            {
                Accepted = accepted,
                Reason = reason,
                SessionId = _sessionId,
                Epoch = _epoch,
                HostIncarnation = _localIncarnation,
                AcceptedClientIncarnation = clientInc,
                HeadSeq = ReadLong(HeadSeqProvider),
                MinRetainedSeq = ReadLong(MinRetainedSeqProvider)
            };
        }

        private void OnSessionHello(PeerId sender, NetDataReader reader)
        {
            if (!_isHostSession) return;
            var hello = new SessionHelloMsg();
            try { hello.Deserialize(reader); }
            catch (Exception ex) { Error?.Invoke("[Coop] SessionHello 解码失败：" + ex.Message); return; }

            if (hello.ContentVersion != ContentVersion ||
                !string.Equals(hello.CoopVersion ?? "", CoopVersion ?? "", StringComparison.Ordinal))
            {
                SendSessionInfoTo(sender, false,
                    $"版本不一致（内容 本地 {ContentVersion}/对方 {hello.ContentVersion}；" +
                    $"MOD 本地 {CoopVersion}/对方 {hello.CoopVersion ?? "?"}）");
                return;
            }

            _peerIncarnation[sender.Value] = hello.Incarnation;
            Log?.Invoke($"[Coop] {sender} 会话 hello：sid {hello.SessionId} e{hello.Epoch} inc{hello.Incarnation}" +
                        $" applied {hello.AppliedSeq} head {hello.HighestContiguousSeq}");
            SendSessionInfoTo(sender);
        }

        private void OnSessionInfo(PeerId sender, NetDataReader reader)
        {
            if (_isHostSession || sender != PeerId.Host) return;
            var info = new SessionInfoMsg();
            try { info.Deserialize(reader); }
            catch (Exception ex) { Error?.Invoke("[Coop] SessionInfo 解码失败：" + ex.Message); return; }
            if (!info.Accepted)
            {
                Error?.Invoke("[Coop] 会话握手被拒：" + (info.Reason ?? "未知原因"));
                return;
            }

            bool changed = _sessionId != info.SessionId || _epoch != info.Epoch ||
                           _hostIncarnation != info.HostIncarnation;
            _sessionId = info.SessionId;
            _hostIncarnation = info.HostIncarnation;
            _peerIncarnation[PeerId.Host.Value] = info.HostIncarnation;
            if (_epoch != info.Epoch) SetEpoch(info.Epoch);
            Log?.Invoke($"[Coop] 会话已确认：sid {info.SessionId} e{info.Epoch} hostInc {info.HostIncarnation} " +
                        $"head {info.HeadSeq} minRetained {info.MinRetainedSeq}");

            // 房主可能先广播 Info（尚不知道我的化身）：收到后回一条 hello 登记；
            // 若 Info 就是对我 hello 的答复，则身份/纪元未变，不再回 hello，避免乒乓。
            if (changed || _lastHelloSessionId != _sessionId || _lastHelloEpoch != _epoch)
            {
                _lastHelloSessionId = long.MinValue;
                _lastHelloEpoch = int.MinValue;
                SendSessionHello();
            }
            try { SessionInfoReceived?.Invoke(info); } catch { }
        }

        private void SendSessionHello()
        {
            if (_isHostSession) return;
            bool unsynced = _sessionId == 0;
            if (!unsynced && _lastHelloSessionId == _sessionId && _lastHelloEpoch == _epoch) return;
            _lastHelloSessionId = _sessionId;
            _lastHelloEpoch = _epoch;
            int lastOrd = -1;
            if (LastSentOrdinalProvider != null)
            {
                try { lastOrd = LastSentOrdinalProvider(); } catch { lastOrd = -1; }
            }
            var hello = new SessionHelloMsg
            {
                ContentVersion = ContentVersion,
                CoopVersion = CoopVersion,
                SessionId = _sessionId,
                Epoch = _epoch,
                Incarnation = _localIncarnation,
                AppliedSeq = ReadLong(AppliedSeqProvider),
                HighestContiguousSeq = ReadLong(AppliedSeqProvider),
                LastSentOrdinal = lastOrd
            };
            SendTo(PeerId.Host, NetMsg.SessionHello, hello);
        }

        private static long ReadLong(Func<long> provider)
        {
            if (provider == null) return -1;
            try { return provider(); } catch { return -1; }
        }

        private static uint NewIncarnation()
        {
            var bytes = Guid.NewGuid().ToByteArray();
            uint v = BitConverter.ToUInt32(bytes, 0);
            return v == 0 ? 1u : v;
        }

        private static long NewSessionId()
        {
            var bytes = Guid.NewGuid().ToByteArray();
            long v = BitConverter.ToInt64(bytes, 0);
            if (v == 0) v = 1;
            return v;
        }

        /// <summary>房主：新局/重置/快速 SL 后前推会话纪元，并广播新身份（旧 epoch 报文入站即丢）。</summary>
        public void BeginNewEpoch(string reason = null)
        {
            if (!_isHostSession) return;
            _epoch++;
            Log?.Invoke($"[Coop] 会话纪元 → {_epoch}" + (string.IsNullOrEmpty(reason) ? "" : "（" + reason + "）"));
            try { Broadcast(NetMsg.SessionInfo, BuildSessionInfo(true, reason, PeerId.None)); }
            catch (Exception ex) { Error?.Invoke("[Coop] 广播新纪元失败：" + ex.Message); }
        }

        // ── 送达确认 ──────────────────────────────────────────────

        /// <summary>
        /// 发一个**需要回执**的事件。只有一次性事件用；周期性状态绝不用。
        /// </summary>
        /// <returns>分配给这条事件的 seq（0 表示没发出去/回退模式）。</returns>
        public uint SendGuaranteed<T>(NetMsg msg, T value, PeerId target = default(PeerId), Action<bool> done = null)
            where T : INetSerializable
        {
            if (target == PeerId.None) target = PeerId.Host;

            if (target == LocalPeer) { done?.Invoke(true); return 0; }

            if (PeerHealth.Gone(target))
            {
                Log?.Invoke($"[Coop] ✖ {msg} → {target} 没发：该端已确认掉线");
                done?.Invoke(false);
                return 0;
            }

            // 回退模式：只发一次，不登记、不重发。用于排查"是不是确认层引入的问题"。
            if (_ackOff)
            {
                _transport.SendTo(target, Frame(msg, value), true);
                Traffic?.Invoke($"→ {msg} → {target} (no-ack)");
                done?.Invoke(true);
                return 0;
            }

            uint seq = ++_seqOut;
            byte[] inner = Frame(msg, value);

            var qw = new LiteNetLib.Utils.NetDataWriter(true, inner.Length + 8);
            qw.Put(seq);
            qw.Put(inner[0]);                       // 内层 opcode
            qw.Put(inner, 1 + EnvelopeBytes, inner.Length - 1 - EnvelopeBytes); // 内层载荷（去掉内层封包）
            byte[] outer = new byte[qw.Length + 1 + EnvelopeBytes];
            outer[0] = (byte)NetMsg.Guaranteed;
            Array.Copy(inner, 1, outer, 1, EnvelopeBytes);          // 外层封包取同一次身份
            Array.Copy(qw.Data, 0, outer, 1 + EnvelopeBytes, qw.Length);

            _pending[seq] = new PendingSend
            {
                Seq = seq,
                Msg = msg,
                Data = outer,
                Target = target,
                NextAt = CoopClock.Seconds + 0.25,
                Tries = 0,
                Done = done,
            };
            _transport.SendTo(target, outer, true);
            Traffic?.Invoke($"→ {msg} → {target} (seq {seq}, 等确认)");
            return seq;
        }

        private void SweepPending()
        {
            if (_pending.Count == 0) return;
            double now = CoopClock.Seconds;

            _sweepIds.Clear();
            foreach (var kv in _pending) _sweepIds.Add(kv.Key);

            for (int i = 0; i < _sweepIds.Count; i++)
            {
                PendingSend p;
                if (!_pending.TryGetValue(_sweepIds[i], out p)) continue;

                // 目标被确认掉线：这条永远到不了，立刻注销，别让上层一直等。
                if (PeerHealth.Gone(p.Target))
                {
                    _pending.Remove(p.Seq);
                    Log?.Invoke($"[Coop] ✖ {p.Msg} seq {p.Seq} → {p.Target} 送不到：该端已掉线");
                    p.Done?.Invoke(false);
                    AckResolved?.Invoke(p.Seq, false);
                    continue;
                }

                if (now < p.NextAt) continue;

                p.Tries++;
                _transport.SendTo(p.Target, p.Data, true);
                double backoff = 0.25 * Math.Pow(1.6, Math.Min(p.Tries, 5));
                p.NextAt = now + Math.Min(1.0, backoff);

                if (p.Tries >= MaxGuaranteedTries)
                {
                    Log?.Invoke($"[Coop] ⚠ {p.Msg} seq {p.Seq} → {p.Target} 还没确认（已重发 {p.Tries} 次，判定送不到）");
                    _pending.Remove(p.Seq);
                    p.Done?.Invoke(false);
                    AckResolved?.Invoke(p.Seq, false);
                }
            }
        }

        private void OnAckPacket(PeerId sender, NetDataReader reader)
        {
            int n = reader.GetUShort();
            for (int i = 0; i < n; i++)
            {
                uint seq = reader.GetUInt();
                PendingSend p;
                if (!_pending.TryGetValue(seq, out p)) continue;
                if (p.Target != sender) continue;     // 别人替他确认的不算
                _pending.Remove(seq);
                p.Done?.Invoke(true);
                AckResolved?.Invoke(seq, true);
            }
        }

        private void OnGuaranteed(PeerId sender, NetDataReader reader)
        {
            uint seq = reader.GetUInt();
            byte innerOpcode = reader.GetByte();

            // 重发会让我们收到同一个 seq 多次；业务只能看见一次。
            long key = ((long)sender.Value << 32) | seq;
            bool fresh = _seen.Add(key);
            if (fresh)
            {
                uint maxSeen;
                _maxSeen.TryGetValue(sender.Value, out maxSeen);
                if (seq > maxSeen) _maxSeen[sender.Value] = seq;
                if (_seen.Count > 2048) PruneSeen();
            }

            // 不管是不是重复，都要回执 —— 否则对端会一直重发。
            SendAck(sender, seq);
            if (!fresh) return;

            NetDataReader inner = new NetDataReader(reader.RawData, reader.Position, reader.AvailableBytes);
            Action<PeerId, NetDataReader> handler;
            if (_handlers.TryGetValue(innerOpcode, out handler))
            {
                try { handler(sender, inner); }
                catch (Exception ex) { Error?.Invoke($"处理 {(NetMsg)innerOpcode} 失败：{ex.Message}"); }
                return;
            }
            DispatchBuiltin(innerOpcode, sender, inner);
        }

        private void PruneSeen()
        {
            List<long> dead = null;
            foreach (var k in _seen)
            {
                int who = (int)(k >> 32);
                uint seq = (uint)(k & 0xFFFFFFFFu);
                uint maxSeen;
                if (_maxSeen.TryGetValue(who, out maxSeen) && seq + 512 < maxSeen)
                {
                    if (dead == null) dead = new List<long>(64);
                    dead.Add(k);
                }
            }
            if (dead != null) for (int i = 0; i < dead.Count; i++) _seen.Remove(dead[i]);
        }

        private void SendAck(PeerId to, uint seq)
        {
            _writer.Reset();
            _writer.Put((byte)NetMsg.Ack);
            WriteEnvelope(_writer);
            _writer.Put((ushort)1);
            _writer.Put(seq);
            _transport.SendTo(to, _writer.CopyData(), false);   // 回执用不可靠通道：丢了会被重发补上
        }

        private void SendPong(PeerId to)
        {
            _writer.Reset();
            _writer.Put((byte)NetMsg.Pong);
            WriteEnvelope(_writer);
            _transport.SendTo(to, _writer.CopyData(), false);
        }

        private void DispatchBuiltin(byte opcode, PeerId sender, NetDataReader reader)
        {
            switch ((NetMsg)opcode)
            {
                case NetMsg.DoAction:
                    {
                        var a = new GameAction();
                        a.Deserialize(reader);
                        ActionReceived?.Invoke(a);
                        break;
                    }
                case NetMsg.ActionOrder:
                    {
                        var batch = new ActionBatch();
                        batch.Deserialize(reader);
                        OrderReceived?.Invoke(batch);
                        break;
                    }
                case NetMsg.Checkpoint:
                    {
                        var cp = new Checkpoint();
                        cp.Deserialize(reader);
                        CheckpointReceived?.Invoke(cp);
                        break;
                    }
                case NetMsg.StateDump:
                    DumpReceived?.Invoke(reader.GetString(ushort.MaxValue));
                    break;
                case NetMsg.PeerPresence:
                    {
                        var presence = new PeerPresence();
                        presence.Deserialize(reader);
                        PeerPresenceReceived?.Invoke(presence);
                        break;
                    }
                case NetMsg.FogStep:
                    {
                        var fog = new FogStepMsg();
                        fog.Deserialize(reader);
                        FogStepReceived?.Invoke(fog);
                        break;
                    }
                case NetMsg.EncounterOpened:
                    {
                        var enc = new EncounterOpenedMsg();
                        enc.Deserialize(reader);
                        EncounterOpenedReceived?.Invoke(enc);
                        break;
                    }
                case NetMsg.Chat:
                    ChatReceived?.Invoke(sender, reader.GetString(200));
                    break;
                case NetMsg.Ping:
                    SendPong(sender);
                    break;
                case NetMsg.Pong:
                case NetMsg.Ack:
                case NetMsg.Guaranteed:
                case NetMsg.PeerChanged:
                case NetMsg.Hello:
                case NetMsg.HelloAck:
                case NetMsg.StartRun:
                case NetMsg.Kick:
                    break;
                default:
                    Log?.Invoke($"[Coop] 未知消息 {opcode}");
                    break;
            }
        }
    }

    /// <summary>只装一个字符串的消息，给聊天之类用。</summary>
    public class StringMsg : INetSerializable
    {
        public string Text;
        public void Serialize(NetDataWriter writer) => writer.Put(Text ?? string.Empty, 200);
        public void Deserialize(NetDataReader reader) => Text = reader.GetString(200);
    }

    /// <summary>回执：我收到了这些 seq。</summary>
    public class AckMsg : INetSerializable
    {
        public uint[] Seq = Array.Empty<uint>();

        public void Serialize(NetDataWriter writer)
        {
            int n = Seq == null ? 0 : Seq.Length;
            writer.Put((ushort)n);
            for (int i = 0; i < n; i++) writer.Put(Seq[i]);
        }

        public void Deserialize(NetDataReader reader)
        {
            int n = reader.GetUShort();
            Seq = new uint[n];
            for (int i = 0; i < n; i++) Seq[i] = reader.GetUInt();
        }
    }
}
