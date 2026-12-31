using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
namespace Diceomancer.Coop
{
    /// <summary>
    /// LiteNetLib（UDP）传输层。
    ///
    /// 用途有两个：
    ///   1. **本机双开调试** —— 一台机器上开两个实例，走 127.0.0.1，不用 Steam 也能测。
    ///   2. **没有 Steamworks 权限时的兜底** —— 直接报 IP 给队友，一样能联。
    ///
    /// 协议：每个包 = [1 字节发送者座位][负载]。发送者由主机在握手时分配。
    /// </summary>
    public sealed class LiteNetTransport : ITransport
    {
        public const string ProtocolId = "DICEOMANCER_COOP_V2";
        public const int DefaultPort = 25016;

        private readonly NetManager _net;
        private readonly EventBasedNetListener _listener;
        private readonly NetDataWriter _writer = new NetDataWriter(true, 1024);
        private readonly Dictionary<int, NetPeer> _peers = new Dictionary<int, NetPeer>();
        private readonly Dictionary<NetPeer, int> _ids = new Dictionary<NetPeer, int>();
        private readonly LiteNetOptions _opts;
        private int _nextLinkLog;

        private int _runSeed;
        private PeerId _local = PeerId.None;
        private string[] _names = Array.Empty<string>();

        public int RunSeed => _runSeed;
        public PeerId LocalPeer => _local;
        public bool IsHost { get; private set; }
        /// <summary>0.4.6.34：LiteNet 还没有四态链路机（Steam 先做），对房主恒视作 Connected。</summary>
        public LinkState HostLinkState => LinkState.Connected;
        public LinkState LinkStateOf(PeerId peer) => LinkState.Connected;
        /// <summary>星形：客人只和房主建连接，客人之间不通（所以房主必须转发状态报文）。</summary>
        public bool IsMesh => false;
        /// <summary>
        /// 已连接玩家数。**客户端侧这个值永远是 2**（它只认识房主一个 peer），
        /// 三人以上时它不代表房间人数 —— 房间人数只能信 `CoopRuntime.Roster`。
        /// </summary>
        public int PlayerCount => IsHost ? _peers.Count + 1 : 1 + 1;   // 客户端视角：自己 + 主机
        public string[] PlayerNames => _names;
        public string HostAddress { get; private set; } = "127.0.0.1";
        public int HostPort { get; private set; } = DefaultPort;

        public event Action<PeerId, byte[], bool> PacketReceived;
        public event Action<PeerId, string, bool> PeerChanged;
        public event Action<PeerId, LinkState> PeerLinkStateChanged;
        public event Action<PeerId> LinkRestored;
        public event Action<string> RoomTerminated;
        public event Action<int> RunSeedReceived;
        public event Action<string> Log;
        public event Action<string> Error;

        // 0.4.6.34：LiteNet 还没有四态链路机/座位锁定；接口先满足，行为保持原样。
        public bool RetryPeerLink(PeerId peer) => false;
        public void LockRunSeats() { }
        public void UnlockRunSeats() { }
        public void ResetRunSeats() { }

        public LiteNetTransport() : this(null) { }

        /// <summary>
        /// 带链路参数的构造。穿透模式走这个：MTU / 断线容忍 / 心跳都能配。
        /// 传 null 等于老行为（局域网的默认值）。
        /// </summary>
        public LiteNetTransport(LiteNetOptions options)
        {
            _opts = options ?? new LiteNetOptions();
            _listener = new EventBasedNetListener();
            _net = new NetManager(_listener)
            {
                AutoRecycle = true,
                UpdateTime = 10,
                DisconnectTimeout = _opts.DisconnectTimeoutMs,
                ReconnectDelay = _opts.ReconnectDelayMs,
                PingInterval = _opts.PingIntervalMs,
                MaxConnectAttempts = _opts.MaxConnectAttempts,
                MtuOverride = _opts.MtuOverride,
                MtuDiscovery = _opts.MtuDiscovery,
                EnableStatistics = true
            };

            _listener.ConnectionRequestEvent += req =>
            {
                if (!IsHost) { req.Reject(); return; }
                if (_peers.Count + 1 >= 4) { req.Reject(); return; }
                req.AcceptIfKey(ProtocolId);
            };

            _listener.PeerConnectedEvent += peer =>
            {
                if (IsHost) OnClientJoined(peer);
                else Log?.Invoke("[Coop] 已连接主机，等待分配座位…");
            };

            _listener.PeerDisconnectedEvent += (peer, info) =>
            {
                int id;
                if (_ids.TryGetValue(peer, out id))
                {
                    _peers.Remove(id);
                    _ids.Remove(peer);
                    PeerChanged?.Invoke(new PeerId(id), NameOf(id), false);
                    Log?.Invoke($"[Coop] {new PeerId(id)} 断开（{info.Reason}）");
                    BroadcastPeerList();
                }
                else
                {
                    Error?.Invoke($"[Coop] 与主机断开：{info.Reason}");
                }
            };

            // LiteNetLib 1.3.5 的委托是 4 个参数：(peer, reader, channel, deliveryMethod)
            _listener.NetworkReceiveEvent += (peer, reader, channel, method) =>
            {
                if (reader.AvailableBytes < 1) return;
                int sender = reader.GetByte();
                byte[] payload = reader.GetRemainingBytes();

                // 握手包在传输层就地吃掉，不往上抛
                if (payload.Length > 0 && payload[0] == (byte)NetMsg.StartRun)
                {
                    var inner = new NetDataReader(payload);
                    inner.GetByte();                       // 跳过 opcode
                    var start = new StartRunMsg();
                    start.Deserialize(inner);
                    ApplyStartRun(start);
                    return;
                }

                PacketReceived?.Invoke(new PeerId(sender), payload, method != DeliveryMethod.Unreliable);
            };

            _listener.NetworkErrorEvent += (ep, err) => Error?.Invoke($"网络错误 {ep}: {err}");
        }

        // ── 启动 ──────────────────────────────────────────────────

        public void StartHost(int port, int runSeed, string localName, int maxPlayers = 64)
        {
            IsHost = true;
            _runSeed = runSeed != 0 ? runSeed : Environment.TickCount;
            _local = PeerId.Host;
            HostPort = port;
            _names = new[] { localName ?? "Host" };
            HostAddress = LocalIPv4();
            _net.Start(port);
            Log?.Invoke($"[Coop] 主机已启动：0.0.0.0:{port}，runSeed {_runSeed}。本机 IP {LocalIPv4()}");
            // 穿透工具的客户端里要填的就是下面这串地址（Radmin 会给 26.x.x.x 这种）
            Log?.Invoke($"[Coop] 本机所有 IPv4：{LocalIPv4List()}");
            Log?.Invoke($"[Coop][链路] {_opts.Describe}｜监听 UDP {port}｜MTU {MtuText()}｜"
                        + $"断线容忍 {_opts.DisconnectTimeoutMs}ms｜心跳 {_opts.PingIntervalMs}ms｜连接尝试 {_opts.MaxConnectAttempts} 次");
            RunSeedReceived?.Invoke(_runSeed);
        }

        public void StartClient(string address, int port, string localName)
        {
            IsHost = false;
            HostAddress = address;
            HostPort = port;
            _names = new[] { localName ?? "Client" };
            _net.Start();
            _net.Connect(address, port, ProtocolId);
            Log?.Invoke($"[Coop] 正在连接 {address}:{port} …（{_opts.Describe}｜MTU {MtuText()}｜"
                        + $"断线容忍 {_opts.DisconnectTimeoutMs}ms｜心跳 {_opts.PingIntervalMs}ms）");
        }

        private void OnClientJoined(NetPeer peer)
        {
            int id = AllocateId();
            _peers[id] = peer;
            _ids[peer] = id;

            var names = new List<string>(_names);
            while (names.Count <= id) names.Add("Player" + names.Count);
            _names = names.ToArray();

            BroadcastPeerList();
            PeerChanged?.Invoke(new PeerId(id), _names[id], true);
            Log?.Invoke($"[Coop] {new PeerId(id)} 加入，当前 {PlayerCount} 人");
        }

        /// <summary>主播发座位表 + runSeed。新加入的人拿全量，老玩家拿增量。</summary>
        private void BroadcastPeerList()
        {
            var msg = new StartRunMsg
            {
                Seed = _runSeed,
                ContentVersion = CoopSession.ContentVersion,
                MaxPlayers = 64,
                Names = _names,
                AssignedId = 0,
                CoopVersion = CoopSession.CoopVersion
            };
            foreach (var kv in _peers)
            {
                msg.AssignedId = (byte)kv.Key;
                _writer.Reset();
                _writer.Put((byte)0);                 // 发送者恒为主机
                _writer.Put((byte)NetMsg.StartRun);
                msg.Serialize(_writer);
                kv.Value.Send(_writer, DeliveryMethod.ReliableOrdered);
            }
        }

        private int AllocateId()
        {
            int id = 1;
            while (_peers.ContainsKey(id)) id++;
            return id;
        }

        // ── ITransport ────────────────────────────────────────────

        public void Pump()
        {
            _net.PollEvents(0);
            TickLinkLog();
        }

        /// <summary>当前往返延迟（毫秒）。没连上或还没测到就是 0。</summary>
        public int LatencyMs
        {
            get
            {
                var peer = _net.FirstPeer;
                return peer == null ? 0 : peer.RoundTripTime;
            }
        }

        /// <summary>对端实际生效的 MTU（LiteNetLib 探测或我们覆盖之后的值）。</summary>
        public int PeerMtu
        {
            get
            {
                var peer = _net.FirstPeer;
                return peer == null ? 0 : peer.Mtu;
            }
        }

        /// <summary>
        /// 一行链路摘要，房间界面和日志共用。
        /// 只写拿得到的部分：没连上就只有一个连接方式，不编数字。
        /// </summary>
        public string LinkSummary()
        {
            var sb = new System.Text.StringBuilder();
            if (!string.IsNullOrEmpty(_opts.Describe)) sb.Append(_opts.Describe);

            int rtt = LatencyMs;
            if (rtt > 0) sb.Append("｜").Append(rtt).Append(" ms");

            int mtu = PeerMtu;
            if (mtu > 0) sb.Append("｜MTU ").Append(mtu);

            long loss = 0;
            try { loss = _net.Statistics.PacketLossPercent; }
            catch { /* 统计没开或还没数据 */ }
            if (loss > 0) sb.Append("｜丢包 ").Append(loss).Append('%');

            return sb.ToString();
        }

        private string MtuText()
        {
            return _opts.MtuOverride > 0 ? _opts.MtuOverride.ToString() : "自动";
        }

        private void TickLinkLog()
        {
            if (_opts.LinkLogIntervalMs <= 0) return;
            if (_net.ConnectedPeersCount == 0) return;
            int now = Environment.TickCount;
            if (_nextLinkLog == 0)
            {
                _nextLinkLog = now + _opts.LinkLogIntervalMs;
                return;
            }
            // 用减法比较，绕开 TickCount 回绕
            if ((now - _nextLinkLog) < 0) return;
            _nextLinkLog = now + _opts.LinkLogIntervalMs;
            Log?.Invoke("[Coop][链路] " + LinkSummary());
        }

        public void Broadcast(byte[] data, bool reliable)
        {
            if (data == null) return;
            _writer.Reset();
            _writer.Put((byte)_local.Value);
            _writer.Put(data);
            _net.SendToAll(_writer, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }

        public void SendTo(PeerId target, byte[] data, bool reliable)
        {
            if (data == null) return;

            if (IsHost)
            {
                NetPeer peer;
                if (!_peers.TryGetValue(target.Value, out peer)) return;
                _writer.Reset();
                _writer.Put((byte)0);
                _writer.Put(data);
                peer.Send(_writer, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            }
            else
            {
                var peer = _net.FirstPeer;
                if (peer == null || peer.ConnectionState != ConnectionState.Connected) return;
                _writer.Reset();
                _writer.Put((byte)_local.Value);
                _writer.Put(data);
                peer.Send(_writer, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            }
        }

        /// <summary>客户端侧：处理主机发来的 StartRun（分配座位、拿种子）。</summary>
        public void ApplyStartRun(StartRunMsg msg)
        {
            _runSeed = msg.Seed;
            _names = msg.Names;
            _local = new PeerId(msg.AssignedId);
            Log?.Invoke($"[Coop] 握手完成：我是 {_local}，runSeed {_runSeed}，内容版本 {msg.ContentVersion}");
            if (msg.ContentVersion != CoopSession.ContentVersion)
            {
                Error?.Invoke($"[Coop] 内容版本不一致（本地 {CoopSession.ContentVersion} / 主机 {msg.ContentVersion}），联机必然分叉，已断开");
                Dispose();
                return;
            }

            // 协议版本一致还不够：业务逻辑改了但协议没变的情况很常见。
            // 这里认的是"是不是同一份构建"，不一致就明确拒绝，而不是让两端各跑各的。
            if (!string.Equals(msg.CoopVersion ?? "", CoopSession.CoopVersion, StringComparison.Ordinal))
            {
                Error?.Invoke($"[Coop] MOD 版本不一致（本地 {CoopSession.CoopVersion} / 主机 {msg.CoopVersion ?? "未知"}）。" +
                              "两人装的不是同一份，请都用压缩包里的那份重新装一次，已断开");
                Dispose();
                return;
            }
            // 顺序很重要：先让上层用真种子把随机流建起来，再放行后续消息
            RunSeedReceived?.Invoke(_runSeed);
        }

        private string NameOf(int id)
            => id >= 0 && id < _names.Length ? _names[id] : ("P" + id);

        public void Dispose()
        {
            try { _net.Stop(); } catch { /* 关闭期异常忽略 */ }
            _peers.Clear();
            _ids.Clear();
        }

        /// <summary>
        /// 本机所有非回环 IPv4。穿透工具（Radmin / ZeroTier / 蒲公英…）里要填的
        /// 就是这串里的那个虚拟网卡地址，所以直接打进日志，省得玩家去 ipconfig。
        /// </summary>
        private static string LocalIPv4List()
        {
            try
            {
                var host = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName());
                var list = new List<string>();
                foreach (var ip in host.AddressList)
                {
                    if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                        && !System.Net.IPAddress.IsLoopback(ip))
                        list.Add(ip.ToString());
                }
                return list.Count == 0 ? "无" : string.Join(" / ", list.ToArray());
            }
            catch { return "读取失败"; }
        }

        private static string LocalIPv4()
        {
            try
            {
                var host = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName());
                foreach (var ip in host.AddressList)
                {
                    if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        return ip.ToString();
                }
            }
            catch { /* 拿不到就给占位 */ }
            return "127.0.0.1";
        }
    }
}
