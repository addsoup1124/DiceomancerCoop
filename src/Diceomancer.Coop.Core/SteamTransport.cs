#if STEAM_BUILD
using System;
using System.Collections.Generic;
using Steamworks;

namespace Diceomancer.Coop
{
    /// <summary>
    /// Steam 好友联机传输层（真·Steamworks.NET，用的就是游戏自带那份
    /// `com.rlabrecque.steamworks.net.dll`，不额外打包任何 Steam 库）。
    ///
    /// ── 怎么实现"从 Steam 好友列表直接加入" ──────────────────────
    ///   房主：`SteamMatchmaking.CreateLobby(FriendsOnly, 250)`（Steam 大厅的上限，不自己另设）
    ///         → `SetLobbyData("runSeed"/"contentVersion"/"hostName")`
    ///         → `SteamFriends.SetRichPresence("connect", "+connect_lobby <id>")`
    ///           （好友列表里因此出现「加入游戏」，点了 Steam 会带 `+connect_lobby <id>` 拉起游戏）
    ///
    ///   好友：接受邀请后 Steam 触发 `GameLobbyJoinRequested_t`（或命令行带 +connect_lobby），
    ///         我们拿到 lobbyId → `SteamMatchmaking.JoinLobby` → `LobbyEnter_t` 里读 runSeed。
    ///
    /// ── 数据通道 ─────────────────────────────────────────────
    ///   老式 Steam P2P（`SendP2PPacket` / `ReadP2PPacket`，通道 0）。
    ///   帧格式：`[发送者座位号 1 字节][协议负载]`。
    ///   收包要求先 `AcceptP2PSessionWithUser`，所以要处理 `P2PSessionRequest_t`。
    ///   单包上限 512 KiB。超过就发不出去（`SendP2PPacket` 直接返回 false），
    ///   所以我们自己先量一遍长度、并把发送失败记下来，不允许静默丢。
    ///
    /// ── 可靠性 ───────────────────────────────────────────────
    ///   按**消息**选，不按连接选：
    ///     指令/事件 → `k_EP2PSendReliable`（可靠有序）
    ///     状态快照 → `k_EP2PSendUnreliableNoDelay`（会丢、会覆盖）
    ///   用普通的 `k_EP2PSendUnreliable` 会让旧状态包排在队列里挡住新的，
    ///   表现就是"越卡越旧"，所以状态一律走 NoDelay。
    ///
    /// ── 掉线 ─────────────────────────────────────────────────
    ///   订阅 `P2PSessionConnectFail_t`：这是 Steam 官方给的对端失联信号，
    ///   比"自己数多久没收到包"准，也不违反"不要轮询"的规矩。
    ///
    /// ── 座位号 ───────────────────────────────────────────────
    ///   `GetLobbyMemberByIndex` 的顺序 Steam **不保证**两端一致，
    ///   所以座位号不能两边各自算。改成：房主把座位表写进大厅数据（键 `seats`），
    ///   其他人只读。两端读同一份字符串，结果必然一致。
    /// </summary>
    public sealed class SteamTransport : ITransport
    {
        /// <summary>骰子浪游者正式版 AppId。用它时好友列表显示"正在玩 Diceomancer"。</summary>
        public const uint AppIdGame = 2501600;

        /// <summary>Spacewar（Valve 官方的未上架测试项目，AppId 480），GameAppId 下建不了大厅时兜底。</summary>
        public const uint AppIdSpacewar = 480;

        /// <summary>收到 Steam 的"加入某房间"请求（+connect_lobby 或 GameLobbyJoinRequested）。</summary>
        public static event Action<ulong> LobbyInviteReceived;

        private const string LobbyKeySeed = "runSeed";
        private const string LobbyKeyVersion = "contentVersion";
        private const string LobbyKeyCoopVersion = "coopVersion";
        private const string LobbyKeyHost = "hostName";
        /// <summary>0.4.6.34：会话房主的 SteamID（不可变）。座位 0 永远只映射给它；与 GetLobbyOwner 解耦。</summary>
        private const string LobbyKeyHostId = "host_id";

        /// <summary>
        /// 房主权威的座位表，形如 `0:76561198000000001;1:76561198000000002`（按座位升序）。
        /// 只有房主写，客户端只读。已有成员的座位永不改动（只增不减不重排），
        /// 新来的人拿最小空位，走的人的座位自然释放。
        /// </summary>
        private const string LobbyKeySeats = "seats";

        // 不做人为上限：Steam 大厅本身的最大值就是 250，模组的意义之一就是别自己再卡一遍。
        private const int MaxMembers = 250;
        private const int P2PChannel = 0;
        private const int MaxPacket = 512 * 1024;

        private CSteamID _lobby = CSteamID.Nil;
        private readonly Dictionary<ulong, PeerId> _ids = new Dictionary<ulong, PeerId>();
        private readonly Dictionary<PeerId, ulong> _steamIds = new Dictionary<PeerId, ulong>();
        /// <summary>0.4.6.34：会话房主 SteamID（创建时写入 LobbyData host_id，之后只读）。</summary>
        private ulong _hostId;
        /// <summary>0.4.6.34：局内锁定座位表；LockRunSeats 后不删缺席者、不重排。</summary>
        private bool _seatsLocked;
        private bool _terminated;
        /// <summary>0.4.6.34：每个 peer 的链路四态。初值连接中；收过包后 Connected。</summary>
        private readonly Dictionary<ulong, LinkState> _linkStates = new Dictionary<ulong, LinkState>();

        private int _runSeed;
        private PeerId _local = PeerId.None;
        private string[] _names = Array.Empty<string>();
        private string _localName = "Player";

        private CallResult<LobbyCreated_t> _createResult;
        private CallResult<LobbyEnter_t> _enterResult;
        private Callback<P2PSessionRequest_t> _p2pRequest;
        private Callback<LobbyChatUpdate_t> _chatUpdate;
        private Callback<GameLobbyJoinRequested_t> _joinRequested;
        private Callback<LobbyDataUpdate_t> _lobbyData;
        private Callback<P2PSessionConnectFail_t> _sessionFail;

        private readonly byte[] _recvBuffer = new byte[MaxPacket];

        /// <summary>已经上报过"失联"的对端；再收到它的包就说明通了，从这里清掉。</summary>
        private readonly HashSet<ulong> _sessionDown = new HashSet<ulong>();

        /// <summary>自己调过 `SteamAPI.Init()`（说明游戏没接管 Steam，只有这种情形才由我们泵回调）。</summary>
        private static bool _weInitialized;

        private int _sendFailures;
        private int _sendTooBig;
        private int _recvTooBig;

        public int RunSeed => _runSeed;
        public PeerId LocalPeer => _local;
        public bool IsHost { get; private set; }
        /// <summary>
        /// 0.4.6.34：客机对房主的真实链路状态（四态）。房主恒 Connected；
        /// 未终止时默认 Connecting，终止后 LinkDead。
        /// </summary>
        public LinkState HostLinkState
        {
            get
            {
                if (IsHost) return LinkState.Connected;
                if (_terminated) return LinkState.LinkDead;
                LinkState s;
                if (_hostId != 0 && _linkStates.TryGetValue(_hostId, out s)) return s;
                return LinkState.Connecting;
            }
        }

        /// <summary>0.4.6.34：任意 peer 的链路状态（UI 用）。</summary>
        public LinkState LinkStateOf(PeerId peer)
        {
            if (peer == _local) return LinkState.Connected;
            if (peer == PeerId.Host && !IsHost) return HostLinkState;
            ulong who;
            if (!_steamIds.TryGetValue(peer, out who)) return LinkState.Connecting;
            LinkState s;
            if (_linkStates.TryGetValue(who, out s)) return s;
            return LinkState.Connecting;
        }
        /// <summary>
        /// 网状：`Broadcast` 发给大厅里除自己外的**所有**成员，客人之间也直连
        /// （收到任意大厅成员的 P2PSessionRequest 都会 Accept）。
        /// → 房主再转发一遍时，第三个玩家会收到两份同一条状态报文。
        /// </summary>
        public bool IsMesh => true;
        public int PlayerCount => _ids.Count;
        public string[] PlayerNames => _names;
        public ulong LobbyId => _lobby.m_SteamID;

        /// <summary>`SendP2PPacket` 返回 false 的次数（会话没建好 / 对端不可达）。</summary>
        public int SendFailures => _sendFailures;

        /// <summary>超过单包上限、没发出去的次数。</summary>
        public int SendTooBig => _sendTooBig;

        /// <summary>收到超长包并丢弃的次数。</summary>
        public int RecvTooBig => _recvTooBig;

        /// <summary>
        /// 游戏自己的 `SteamManager.Update` 每帧已经在跑 `SteamAPI.RunCallbacks()`（反编译证实），
        /// 我们默认不再泵一次 —— 再泵一遍会让每个回调在一帧里派发两次。
        /// </summary>
        public static bool GamePumpsCallbacks { get; set; } = true;

        public event Action<PeerId, byte[], bool> PacketReceived;
        /// <summary>0.4.6.34：成员进出大厅（大厅成员表变了才发；链路恢复不再伪装成这个）。</summary>
        public event Action<PeerId, string, bool> PeerChanged;
        public event Action<PeerId, LinkState> PeerLinkStateChanged;
        public event Action<PeerId> LinkRestored;
        public event Action<string> RoomTerminated;
        public event Action<int> RunSeedReceived;
        public event Action<string> Log;
        public event Action<string> Error;

        // ── 初始化 ────────────────────────────────────────────────

        /// <summary>
        /// 复用游戏自己已经初始化好的 Steam 客户端（不要重复 Init，否则 SteamAPI 会拒绝）。
        /// 返回 false = Steam 不可用，上层应退回 LiteNet。
        /// </summary>
        public static bool TryInit(uint appId)
        {
            try
            {
                if (!SteamAPI.IsSteamRunning())
                {
                    Log2("SteamAPI.IsSteamRunning()=false（Steam 未启动 / steam_appid.txt 不对）");
                    return false;
                }

                // 游戏自己会在启动时 Init 过；这里只在确实没初始化时补一次。
                if (SteamUser.GetSteamID().IsValid())
                {
                    Log2($"Steam 已由游戏初始化，直接复用（AppId {SteamUtils.GetAppID().m_AppId}）");
                    return true;
                }

                if (!SteamAPI.Init())
                {
                    Log2("SteamAPI.Init() 失败");
                    return false;
                }

                _weInitialized = true;
                Log2($"SteamAPI.Init() 成功（AppId {appId}）—— 游戏没接管，回调由我们自己泵");
                return true;
            }
            catch (Exception ex)
            {
                Log2("Steam 初始化异常：" + ex.Message);
                return false;
            }
        }

        private static void Log2(string s) => Console.WriteLine("[Coop/Steam] " + s);

        // ── 全局「加入游戏」监听 ───────────────────────────────────────
        //
        // 实例上的 `HookCallbacks()` 只有在 StartHost / StartClient 之后才挂，
        // 而好友点「加入游戏」的时机恰恰是"我还没开房、也没进房"（人在主菜单）。
        // 所以必须有一个**不依赖实例**的监听器，插件一加载就挂上。

        private static Callback<GameLobbyJoinRequested_t> _globalJoin;

        /// <summary>开始监听 Steam 的「加入游戏」请求（幂等，插件加载时调一次）。</summary>
        public static void ListenInvites()
        {
            if (_globalJoin != null) return;
            try
            {
                _globalJoin = Callback<GameLobbyJoinRequested_t>.Create(OnGlobalJoin);
                Log2("已开始监听 Steam「加入游戏」请求");
            }
            catch (Exception ex)
            {
                Log2("监听「加入游戏」失败：" + ex.Message);
            }
        }

        private static void OnGlobalJoin(GameLobbyJoinRequested_t cb)
        {
            ulong lobby = cb.m_steamIDLobby.m_SteamID;
            if (lobby == 0) return;
            Log2("收到 Steam「加入游戏」请求（全局监听）：大厅 " + lobby);
            LobbyInviteReceived?.Invoke(lobby);
        }

        /// <summary>关房之后必须清掉，否则好友列表里那个「加入游戏」永远亮着。</summary>
        private static void ClearRichPresence()
        {
            try
            {
                SteamFriends.SetRichPresence("connect", "");
                SteamFriends.SetRichPresence("steam_player_group", "");
                SteamFriends.SetRichPresence("steam_player_group_size", "");
            }
            catch { }
        }

        private void HookCallbacks()
        {
            if (_p2pRequest != null) return;

            _p2pRequest = Callback<P2PSessionRequest_t>.Create(OnP2PSessionRequest);
            _chatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _joinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnLobbyJoinRequested);
            _lobbyData = Callback<LobbyDataUpdate_t>.Create(OnLobbyDataUpdate);
            _sessionFail = Callback<P2PSessionConnectFail_t>.Create(OnP2PSessionConnectFail);

            // 允许走 Steam 中继（NAT 打不通时全靠它）
            SteamNetworking.AllowP2PPacketRelay(true);
        }

        // ── 主机 ──────────────────────────────────────────────────

        public void StartHost(int runSeed, string localName, string lobbyName = null)
        {
            IsHost = true;
            _localName = string.IsNullOrEmpty(localName) ? "Host" : localName;
            _runSeed = runSeed != 0 ? runSeed : Environment.TickCount;
            _local = PeerId.Host;

            HookCallbacks();

            _createResult = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            var call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, MaxMembers);
            _createResult.Set(call);
        }

        private void OnLobbyCreated(LobbyCreated_t cb, bool ioFailure)
        {
            if (ioFailure || cb.m_eResult != EResult.k_EResultOK)
            {
                Error?.Invoke($"创建 Steam 大厅失败：{cb.m_eResult}（FriendsOnly 失败常见于未登录 Steam 或 AppId 不匹配）");
                return;
            }

            _lobby = new CSteamID(cb.m_ulSteamIDLobby);
            _terminated = false;
            _seatsLocked = false;
            _hostId = SteamUser.GetSteamID().m_SteamID;
            SteamMatchmaking.SetLobbyData(_lobby, LobbyKeyHostId, _hostId.ToString());
            SteamMatchmaking.SetLobbyData(_lobby, LobbyKeySeed, _runSeed.ToString());
            SteamMatchmaking.SetLobbyData(_lobby, LobbyKeyVersion, CoopSession.ContentVersion.ToString());
            SteamMatchmaking.SetLobbyData(_lobby, LobbyKeyHost, _localName);
            SteamMatchmaking.SetLobbyData(_lobby, LobbyKeyCoopVersion, CoopSession.CoopVersion ?? "");

            HostRewriteSeats();
            RebuildPeerMap();
            ResetLinkStatesFromLobby();
            RefreshRichPresence();

            RunSeedReceived?.Invoke(_runSeed);
            Log?.Invoke($"[Coop] Steam 大厅已创建：{LobbyId}（好友列表里应出现「加入游戏」）");
        }

        // ── 客户端 ────────────────────────────────────────────────

        public void JoinLobby(ulong lobbyId, string localName)
        {
            IsHost = false;
            _localName = string.IsNullOrEmpty(localName) ? "Client" : localName;

            HookCallbacks();

            _enterResult = CallResult<LobbyEnter_t>.Create(OnLobbyEnter);
            var call = SteamMatchmaking.JoinLobby(new CSteamID(lobbyId));
            _enterResult.Set(call);
            Log?.Invoke($"[Coop] 正在加入 Steam 大厅 {lobbyId} …");
        }

        private void OnLobbyEnter(LobbyEnter_t cb, bool ioFailure)
        {
            if (ioFailure || cb.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                Error?.Invoke($"加入 Steam 大厅失败：{cb.m_EChatRoomEnterResponse}");
                return;
            }

            _lobby = new CSteamID(cb.m_ulSteamIDLobby);
            _terminated = false;
            _seatsLocked = false;

            // 0.4.6.34：会话房主身份来自 LobbyData 的 host_id，不再看 GetLobbyOwner
            // （Steam 会把大厅 owner 转给幸存者，那会把客机变成座位 0）。
            string hostIdText = SteamMatchmaking.GetLobbyData(_lobby, LobbyKeyHostId);
            ulong hostId;
            if (!ulong.TryParse(hostIdText, out hostId) || hostId == 0)
            {
                Error?.Invoke("房间缺少 host_id（房主插件版本过旧或大厅数据损坏），已退出");
                SteamMatchmaking.LeaveLobby(_lobby);
                _lobby = CSteamID.Nil;
                return;
            }
            _hostId = hostId;

            string seedText = SteamMatchmaking.GetLobbyData(_lobby, LobbyKeySeed);
            string verText = SteamMatchmaking.GetLobbyData(_lobby, LobbyKeyVersion);

            int seed;
            if (!int.TryParse(seedText, out seed))
            {
                Error?.Invoke($"大厅缺少 {LobbyKeySeed}，房主可能不是本 MOD 创建的房间");
                SteamMatchmaking.LeaveLobby(_lobby);
                return;
            }

            int contentVersion;
            if (!int.TryParse(verText, out contentVersion) || contentVersion != CoopSession.ContentVersion)
            {
                Error?.Invoke($"内容版本不一致（本地 {CoopSession.ContentVersion} / 主机 {contentVersion}），联机必然分叉，已退出");
                SteamMatchmaking.LeaveLobby(_lobby);
                return;
            }

            string hostCoop = SteamMatchmaking.GetLobbyData(_lobby, LobbyKeyCoopVersion);
            if (!string.Equals(hostCoop ?? "", CoopSession.CoopVersion, StringComparison.Ordinal))
            {
                Error?.Invoke($"MOD 版本不一致（本地 {CoopSession.CoopVersion} / 主机 {hostCoop ?? "未知"}）—— " +
                              "两人装的不是同一份，请都用压缩包里的那份重新装一次，已退出");
                SteamMatchmaking.LeaveLobby(_lobby);
                return;
            }

            _runSeed = seed;

            HostRewriteSeats();
            RebuildPeerMap();
            ResetLinkStatesFromLobby();

            RunSeedReceived?.Invoke(_runSeed);
            Log?.Invoke($"[Coop] 已加入 Steam 大厅 {LobbyId}，runSeed {_runSeed}，host_id {_hostId}");
        }

        /// <summary>
        /// 大厅成员 → 座位号。三段拼起来：
        ///   ① 房主恒为 0；
        ///   ② 房主写在大厅数据里的座位表（`LobbyKeySeats`）；
        ///   ③ 表里还没有的（房主刚收到他进房、还没写回）→ 本地补最小空位，只在本轮有效。
        /// 座位表是全房共用的一份字符串，所以两端算出来的结果必然相同。
        /// </summary>
        private void RebuildPeerMap()
        {
            _ids.Clear();
            _steamIds.Clear();

            if (!_lobby.IsValid())
            {
                _local = PeerId.None;
                _names = Array.Empty<string>();
                return;
            }

            // 0.4.6.34：hostId 来自创建时写入大厅的 host_id，不再使用 GetLobbyOwner
            // （Steam 把 owner 转给幸存者时，座位 0 绝不能跟着变）。
            ulong hostId = _hostId;
            ulong me = SteamUser.GetSteamID().m_SteamID;

            var present = new List<ulong>();
            int n = SteamMatchmaking.GetNumLobbyMembers(_lobby);
            for (int i = 0; i < n; i++)
                present.Add(SteamMatchmaking.GetLobbyMemberByIndex(_lobby, i).m_SteamID);
            present.Sort();   // 只为第 ③ 段"补最小空位"在两端确定性一致

            var table = ParseSeats(SteamMatchmaking.GetLobbyData(_lobby, LobbyKeySeats));

            var seatOf = new Dictionary<ulong, int>();
            var used = new HashSet<int>();

            if (present.Contains(hostId))
            {
                seatOf[hostId] = 0;
                used.Add(0);
            }

            for (int i = 0; i < present.Count; i++)
            {
                ulong id = present[i];
                if (id == hostId) continue;

                int s;
                if (!table.TryGetValue(id, out s)) continue;
                if (s <= 0 || used.Contains(s)) continue;

                seatOf[id] = s;
                used.Add(s);
            }

            for (int i = 0; i < present.Count; i++)
            {
                ulong id = present[i];
                if (seatOf.ContainsKey(id)) continue;

                int s = 1;
                while (used.Contains(s)) s++;
                seatOf[id] = s;
                used.Add(s);
            }

            int maxSeat = 0;
            foreach (var v in seatOf.Values) if (v > maxSeat) maxSeat = v;

            var nameBySeat = new string[maxSeat + 1];
            foreach (var kv in seatOf)
            {
                var pid = new PeerId(kv.Value);
                _ids[kv.Key] = pid;
                _steamIds[pid] = kv.Key;
                nameBySeat[kv.Value] = kv.Key == me
                    ? _localName
                    : (kv.Value == 0 ? "Host" : ("P" + kv.Value));
            }

            var names = new List<string>(nameBySeat.Length);
            for (int i = 0; i < nameBySeat.Length; i++)
                names.Add(nameBySeat[i] ?? ("P" + i));

            _local = _ids.ContainsKey(me) ? _ids[me] : PeerId.None;
            _names = names.ToArray();
        }

        /// <summary>解析座位表字符串 `0:765…;1:765…` → {steamId: 座位号}。</summary>
        private static Dictionary<ulong, int> ParseSeats(string text)
        {
            var map = new Dictionary<ulong, int>();
            if (string.IsNullOrEmpty(text)) return map;

            var parts = text.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                var kv = parts[i].Split(':');
                if (kv.Length != 2) continue;

                int seat;
                ulong id;
                if (!int.TryParse(kv[0], out seat)) continue;
                if (!ulong.TryParse(kv[1], out id)) continue;

                map[id] = seat;
            }
            return map;
        }

        /// <summary>
        /// 房主专用：把当前座位分配合成一份字符串写回大厅数据。
        /// 不是房主就什么都不做。内容没变就不写（避免无意义的 LobbyDataUpdate 风暴）。
        /// </summary>
        private void HostRewriteSeats()
        {
            if (!_lobby.IsValid()) return;

            ulong me = SteamUser.GetSteamID().m_SteamID;
            // 0.4.6.34：只有创建时确定的会话房主（且现在仍是本机）才写座位表；
            // 大厅 owner 转移给客机时，客机绝不能自封座位 0。
            if (!IsHost || _hostId != me) return;

            var present = new List<ulong>();
            int n = SteamMatchmaking.GetNumLobbyMembers(_lobby);
            for (int i = 0; i < n; i++)
                present.Add(SteamMatchmaking.GetLobbyMemberByIndex(_lobby, i).m_SteamID);
            present.Sort();

            var old = ParseSeats(SteamMatchmaking.GetLobbyData(_lobby, LobbyKeySeats));

            var seatOf = new Dictionary<ulong, int>();
            var used = new HashSet<int>();

            if (_seatsLocked)
            {
                // 局内：保留缺席者的旧座位（留空洞、不递补、不重排）。
                foreach (var kv in old)
                {
                    if (kv.Key == me) continue;
                    if (kv.Value <= 0 || used.Contains(kv.Value)) continue;
                    seatOf[kv.Key] = kv.Value;
                    used.Add(kv.Value);
                }
                seatOf[me] = 0;
                used.Add(0);

                for (int i = 0; i < present.Count; i++)
                {
                    ulong id = present[i];
                    if (seatOf.ContainsKey(id)) continue;
                    int s = 1;
                    while (used.Contains(s)) s++;
                    seatOf[id] = s;
                    used.Add(s);
                }
            }
            else
            {
                // 大厅准备阶段：只保留在场成员的旧座位；离席者释放，允许稠密重排。
                seatOf[me] = 0;
                used.Add(0);

                for (int i = 0; i < present.Count; i++)
                {
                    ulong id = present[i];
                    if (id == me) continue;
                    int s;
                    if (!old.TryGetValue(id, out s)) continue;
                    if (s <= 0 || used.Contains(s)) continue;
                    seatOf[id] = s;
                    used.Add(s);
                }

                for (int i = 0; i < present.Count; i++)
                {
                    ulong id = present[i];
                    if (seatOf.ContainsKey(id)) continue;
                    int s = 1;
                    while (used.Contains(s)) s++;
                    seatOf[id] = s;
                    used.Add(s);
                }
            }

            var ordered = new List<KeyValuePair<ulong, int>>(seatOf);
            ordered.Sort((a, b) => a.Value.CompareTo(b.Value));

            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < ordered.Count; i++)
            {
                if (i > 0) sb.Append(';');
                sb.Append(ordered[i].Value).Append(':').Append(ordered[i].Key);
            }

            string str = sb.ToString();
            if (str == SteamMatchmaking.GetLobbyData(_lobby, LobbyKeySeats)) return;

            SteamMatchmaking.SetLobbyData(_lobby, LobbyKeySeats, str);
            Log?.Invoke($"[Coop] 座位表已更新：{str}");
        }

        // ── 回调 ──────────────────────────────────────────────────

        private void OnP2PSessionRequest(P2PSessionRequest_t req)
        {
            ulong from = req.m_steamIDRemote.m_SteamID;

            // 只接受同一个大厅里的人。直接问大厅，不查我们自己的座位表 ——
            // 座位表可能还没刷到他，那样会把队友刚发来的请求错杀掉。
            if (IsLobbyMember(from))
            {
                SteamNetworking.AcceptP2PSessionWithUser(new CSteamID(from));
            }
            else
            {
                Log?.Invoke($"[Coop] 拒绝非大厅成员的 P2P 请求 {from}");
            }
        }

        private bool IsLobbyMember(ulong steamId)
        {
            if (!_lobby.IsValid()) return false;

            int n = SteamMatchmaking.GetNumLobbyMembers(_lobby);
            for (int i = 0; i < n; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(_lobby, i).m_SteamID == steamId) return true;

            return false;
        }

        /// <summary>大厅数据变了（房主刚写好座位表 / 版本号）。只关心大厅级数据，不关心某个成员自己的数据。</summary>
        private void OnLobbyDataUpdate(LobbyDataUpdate_t cb)
        {
            if (!_lobby.IsValid() || cb.m_ulSteamIDLobby != _lobby.m_SteamID) return;
            if (cb.m_ulSteamIDMember != cb.m_ulSteamIDLobby) return;

            RebuildPeerMap();
            RefreshRichPresence();
        }

        /// <summary>
        /// Steam 告诉我们"和对端的 P2P 会话断了"（超时 / 对方退了 / 对方掉网）。
        /// 这是官方给的权威掉线信号，比自己数秒猜准，也不违反"不要轮询"。
        /// </summary>
        private void OnP2PSessionConnectFail(P2PSessionConnectFail_t cb)
        {
            ulong who = cb.m_steamIDRemote.m_SteamID;
            var err = (EP2PSessionError)cb.m_eP2PSessionError;

            PeerId pid;
            bool known = _ids.TryGetValue(who, out pid);

            Log?.Invoke($"[Coop] ⚠ Steam P2P 会话断了：{who}（{err}）");

            // 会话断 ≠ 人走了：他可能只是短暂断网，人还在这个大厅里。
            // 0.4.6.34：不再静默 return —— 走四态链路机（Connected/Connecting → Recovering）。
            if (!IsLobbyMember(who))
            {
                try { SteamNetworking.CloseP2PSessionWithUser(new CSteamID(who)); } catch { }
                if (known) ReportPeerGone(who, "会话失败，且已不在大厅");
                if (!IsHost && who == _hostId) TerminateRoom("房主已离开大厅（" + err + "）");
                return;
            }

            if (!known) return;

            LinkState st;
            _linkStates.TryGetValue(who, out st);

            if (st == LinkState.LinkDead) return;

            if (st == LinkState.Recovering)
            {
                // 已经主动探测过一次，又收到同一个会话的失败 → 判定重建失败。
                SetLinkState(who, LinkState.LinkDead);
                if (!IsHost && who == _hostId)
                    TerminateRoom("与房主的 P2P 连接失败（" + err + "）");
                return;
            }

            EnterRecovering(who, "P2PConnectFail:" + err);
        }

        /// <summary>0.4.6.34：进入 Recovering —— Close 旧会话 + 发一次探测包；发包失败立刻 LinkDead。</summary>
        private void EnterRecovering(ulong who, string why)
        {
            if (!_lobby.IsValid()) return;
            SetLinkState(who, LinkState.Recovering);
            Log?.Invoke($"[Coop][链路] {who} → Recovering（{why}）：CloseP2P + 发 1 次探测");
            try { SteamNetworking.CloseP2PSessionWithUser(new CSteamID(who)); } catch { }
            SendProbe(who);
        }

        /// <summary>0.4.6.34：探测包（现有 NetMsg.Ping，不新增线协议）。发送失败直接 LinkDead。</summary>
        private void SendProbe(ulong who)
        {
            try
            {
                var probe = new byte[] { (byte)_local.Value, (byte)NetMsg.Ping };
                bool ok = SteamNetworking.SendP2PPacket(new CSteamID(who), probe, (uint)probe.Length,
                    EP2PSend.k_EP2PSendReliable, P2PChannel);
                if (!ok)
                {
                    SetLinkState(who, LinkState.LinkDead);
                    if (!IsHost && who == _hostId)
                        TerminateRoom("与房主的 P2P 重建探测发包失败");
                }
            }
            catch (Exception ex)
            {
                Log?.Invoke("[Coop][链路] 探测包发送异常：" + ex.Message);
                SetLinkState(who, LinkState.LinkDead);
                if (!IsHost && who == _hostId)
                    TerminateRoom("与房主的 P2P 重建探测异常");
            }
        }

        private void SetLinkState(ulong who, LinkState next)
        {
            LinkState old;
            if (!_linkStates.TryGetValue(who, out old))
            {
                _linkStates[who] = next;
                old = LinkState.Connecting;
            }
            if (old == next) return;
            _linkStates[who] = next;

            PeerId pid;
            if (!_ids.TryGetValue(who, out pid)) return;

            Log?.Invoke($"[Coop][链路] {pid} {old} → {next}");
            try { PeerLinkStateChanged?.Invoke(pid, next); } catch { }

            if (next == LinkState.Connected && (old == LinkState.Recovering || old == LinkState.LinkDead))
            {
                try { LinkRestored?.Invoke(pid); } catch { }
            }
        }

        private void TerminateRoom(string reason)
        {
            if (_terminated) return;
            _terminated = true;
            Log?.Invoke("[Coop][房间] 终止：" + reason);
            try { RoomTerminated?.Invoke(reason); } catch { }
        }

        /// <summary>0.4.6.34：欢迎/加入/建房后把当前成员的链路状态初始化为 Connecting。</summary>
        private void ResetLinkStatesFromLobby()
        {
            _linkStates.Clear();
            if (!_lobby.IsValid()) return;
            ulong me = SteamUser.GetSteamID().m_SteamID;
            int n = SteamMatchmaking.GetNumLobbyMembers(_lobby);
            for (int i = 0; i < n; i++)
            {
                ulong id = SteamMatchmaking.GetLobbyMemberByIndex(_lobby, i).m_SteamID;
                if (id != me) _linkStates[id] = LinkState.Connecting;
            }
        }

        /// <summary>0.4.6.34：UI「重新探测」按钮：LinkDead/Connecting 都可以手动触发一次。</summary>
        public bool RetryPeerLink(PeerId peer)
        {
            ulong who;
            if (!_steamIds.TryGetValue(peer, out who)) return false;
            if (!IsLobbyMember(who)) return false;
            LinkState st;
            _linkStates.TryGetValue(who, out st);
            if (st == LinkState.Connected) return false;
            if (st == LinkState.Recovering)
            {
                // 手动再试一次也算一次探测
                SendProbe(who);
                return true;
            }
            EnterRecovering(who, "用户手动重新探测");
            return true;
        }

        public void LockRunSeats() { _seatsLocked = true; }
        public void UnlockRunSeats() { _seatsLocked = false; }

        public void ResetRunSeats()
        {
            _seatsLocked = false;
            if (!IsHost || !_lobby.IsValid()) return;
            ulong me = SteamUser.GetSteamID().m_SteamID;
            if (_hostId != me) return;
            try
            {
                SteamMatchmaking.SetLobbyData(_lobby, LobbyKeySeats, "");
                HostRewriteSeats();
                RebuildPeerMap();
            }
            catch (Exception ex) { Log?.Invoke("[Coop][座位] ResetRunSeats 失败：" + ex.Message); }
        }

        /// <summary>宣布"这个人不在了"。同一个人的同一段断线只报一次。</summary>
        private void ReportPeerGone(ulong who, string why)
        {
            PeerId pid;
            if (!_ids.TryGetValue(who, out pid)) return;
            if (!_sessionDown.Add(who)) return;

            Log?.Invoke($"[Coop] ✖ {pid} 不在了（{why}）");
            PeerChanged?.Invoke(pid, null, false);
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t cb)
        {
            if (!_lobby.IsValid() || cb.m_ulSteamIDLobby != _lobby.m_SteamID) return;

            // 这个版本的 Steamworks.NET 里 m_ulSteamIDUserChanged 就是 ulong，不是 CSteamID
            ulong who = cb.m_ulSteamIDUserChanged;
            uint mask = cb.m_rgfChatMemberStateChange;
            var change = (EChatMemberStateChange)mask;

            // 先记下他变动之前坐哪。RebuildPeerMap 之后查不到走掉的人，
            // 原来的写法就会拿到默认座位号（= 房主 0），把"某人离开"报成"房主变化"。
            PeerId before;
            bool hadBefore = _ids.TryGetValue(who, out before);

            HostRewriteSeats();   // 只有会话房主真的会写；不是房主直接返回
            RebuildPeerMap();
            RefreshRichPresence();

            PeerId after;
            bool nowPresent = _ids.TryGetValue(who, out after);

            if (nowPresent && !hadBefore)
            {
                _sessionDown.Remove(who);          // 断线又回来了
                if (!_linkStates.ContainsKey(who)) _linkStates[who] = LinkState.Connecting;
                try { PeerChanged?.Invoke(after, null, true); } catch { }
            }
            else if (!nowPresent && hadBefore)
            {
                _sessionDown.Add(who);             // 记一笔，别让后面的会话失败重复报
                _linkStates.Remove(who);
                Log?.Invoke($"[Coop] ✖ {before} 不在了（离开了大厅）");
                try { PeerChanged?.Invoke(before, null, false); } catch { }
            }

            Log?.Invoke($"[Coop] 大厅成员变动（{change}，mask=0x{mask:X}），当前 {PlayerCount} 人");

            // 0.4.6.34：终局依据不是 mask 本身，而是回调后“权威 host_id 是否仍在大厅成员表”。
            // Steam 把大厅 owner 转给幸存者不代表会话房主换了人。
            if (!IsHost && _hostId != 0 && !IsLobbyMember(_hostId))
            {
                TerminateRoom("房主已离开大厅（" + change + "）");
            }
        }

        /// <summary>好友在 Steam 里点了「加入游戏」。</summary>
        private void OnLobbyJoinRequested(GameLobbyJoinRequested_t cb)
        {
            ulong lobby = cb.m_steamIDLobby.m_SteamID;
            Log?.Invoke($"[Coop] 收到 Steam 加入房间请求：{lobby}");
            LobbyInviteReceived?.Invoke(lobby);
        }

        // ── 数据通道 ──────────────────────────────────────────────

        public void Pump()
        {
            // 游戏自己的 SteamManager.Update 每帧已经在泵回调（反编译证实），
            // 再泵一遍只会让每个回调在一帧里派发两次。只有"是我们自己 Init 的 Steam"才由我们泵。
            if (!GamePumpsCallbacks || _weInitialized) SteamAPI.RunCallbacks();

            uint size;
            CSteamID from;
            while (SteamNetworking.IsP2PPacketAvailable(out size, P2PChannel))
            {
                if (size == 0) break;

                // 包比缓冲还大时也必须把它读掉再丢：留在队列里会永远堵住后面的正常包。
                byte[] buf = size <= _recvBuffer.Length ? _recvBuffer : new byte[size];

                uint read;
                if (!SteamNetworking.ReadP2PPacket(buf, (uint)buf.Length, out read, out from, P2PChannel))
                    break;
                if (read < 1) continue;

                PeerId sender;
                if (!_ids.TryGetValue(from.m_SteamID, out sender)) continue;

                // 0.4.6.34：收到对端有效 P2P 包 → 链路 Connected。
                // 不再走 PeerChanged(true)（那是“成员重新加入”，会重排座位/改名单）。
                _sessionDown.Remove(from.m_SteamID);
                LinkState oldState;
                if (!_linkStates.TryGetValue(from.m_SteamID, out oldState) || oldState != LinkState.Connected)
                    SetLinkState(from.m_SteamID, LinkState.Connected);

                if (size > MaxPacket)
                {
                    _recvTooBig++;
                    Log?.Invoke($"[Coop] ⚠ 收到 {size}B 的超长包（上限 {MaxPacket}B），已丢弃");
                    continue;
                }

                var payload = new byte[read - 1];
                Buffer.BlockCopy(buf, 1, payload, 0, payload.Length);

                // 发送端选的可靠性 Steam 不回报，所以这里如实报 false：
                // 协议层不该依赖这个标志（`CoopSession.OnPacket` 目前也没用它的值）。
                PacketReceived?.Invoke(sender, payload, false);
            }
        }

        public void Broadcast(byte[] data, bool reliable)
        {
            if (data == null || !_lobby.IsValid()) return;
            foreach (var kv in _steamIds)
            {
                if (kv.Key == _local) continue;
                Send(kv.Value, data, reliable);
            }
        }

        public void SendTo(PeerId target, byte[] data, bool reliable)
        {
            ulong steamId;
            if (data == null) return;
            if (!_steamIds.TryGetValue(target, out steamId)) return;
            if (target == _local) return;
            Send(steamId, data, reliable);
        }

        private void Send(ulong steamId, byte[] data, bool reliable)
        {
            var framed = new byte[data.Length + 1];
            framed[0] = (byte)_local.Value;
            Buffer.BlockCopy(data, 0, framed, 1, data.Length);

            if (framed.Length > MaxPacket)
            {
                _sendTooBig++;
                Log?.Invoke($"[Coop] ⚠ 报文 {framed.Length}B 超过 Steam 单包上限 {MaxPacket}B，没发出去");
                return;
            }

            // 可靠性按消息选：指令走可靠；状态快照走 UnreliableNoDelay ——
            // 用普通的 Unreliable 会让旧状态包排在队列里挡住新的（"越卡越旧"）。
            var send = reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliableNoDelay;

            if (!SteamNetworking.SendP2PPacket(new CSteamID(steamId), framed, (uint)framed.Length, send, P2PChannel))
            {
                _sendFailures++;   // 静默丢是最难查的，至少记下次数
                // 0.4.6.34：只有“已确认连接”的可靠发送失败才触发恢复；
                // 初始握手期（Connecting）的 false 不 Close（见 4 态机规范）。
                LinkState st;
                if (reliable && _linkStates.TryGetValue(steamId, out st) && st == LinkState.Connected)
                    EnterRecovering(steamId, "SendP2PPacket returned false");
            }
        }

        // ── 邀请入口 ──────────────────────────────────────────────

        /// <summary>打开 Steam 好友邀请弹窗（好友点接受即进房，房主不用报任何地址）。</summary>
        public bool InviteFriends()
        {
            if (!_lobby.IsValid()) return false;
            SteamFriends.ActivateGameOverlayInviteDialog(_lobby);
            Log?.Invoke($"[Coop] 已打开 Steam 好友邀请弹窗（大厅 {LobbyId}）");
            return true;
        }

        /// <summary>解析进程命令行里的 +connect_lobby &lt;id&gt;。</summary>
        public static ulong ParseConnectLobbyArg(string[] args)
        {
            if (args == null) return 0;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase)) continue;

                ulong id;
                if (ulong.TryParse(args[i + 1], out id)) return id;
            }
            return 0;
        }

        /// <summary>让好友列表里出现「加入游戏」。</summary>
        private void RefreshRichPresence()
        {
            if (!_lobby.IsValid()) return;
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + LobbyId);
            SteamFriends.SetRichPresence("steam_player_group", LobbyId.ToString());
            SteamFriends.SetRichPresence("steam_player_group_size", PlayerCount.ToString());
        }

        public void Dispose()
        {
            try { if (_lobby.IsValid()) SteamMatchmaking.LeaveLobby(_lobby); } catch { }
            ClearRichPresence();
            _lobby = CSteamID.Nil;
            _ids.Clear();
            _steamIds.Clear();
            _sessionDown.Clear();
            _linkStates.Clear();
            _hostId = 0;
            _seatsLocked = false;
            _terminated = false;

            UnhookCallbacks();
        }

        /// <summary>
        /// 摘掉 Steam 回调。不摘的话，重新开一次房间就会叠上第二套回调，
        /// 每个事件被处理两遍，而且旧的那套还指着已经没人用的对象。
        /// </summary>
        private void UnhookCallbacks()
        {
            try { if (_createResult != null) { _createResult.Dispose(); _createResult = null; } } catch { }
            try { if (_enterResult != null) { _enterResult.Dispose(); _enterResult = null; } } catch { }
            try { if (_p2pRequest != null) { _p2pRequest.Dispose(); _p2pRequest = null; } } catch { }
            try { if (_chatUpdate != null) { _chatUpdate.Dispose(); _chatUpdate = null; } } catch { }
            try { if (_joinRequested != null) { _joinRequested.Dispose(); _joinRequested = null; } } catch { }
            try { if (_lobbyData != null) { _lobbyData.Dispose(); _lobbyData = null; } } catch { }
            try { if (_sessionFail != null) { _sessionFail.Dispose(); _sessionFail = null; } } catch { }
        }

        /// <summary>外部（插件）拿到加入请求时也走这里。</summary>
        internal static void RaiseInvite(ulong lobbyId) => LobbyInviteReceived?.Invoke(lobbyId);
    }
}
#endif
