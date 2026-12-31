using System.Reflection;
using System;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 联机流程的推进器 —— 唯一的职责是**照着真实界面状态**往前走。
    ///
    /// 这一段是全部联机逻辑里最容易写歪的地方，所以规矩先写清楚：
    ///
    ///   · 每一步的"可以往下走了"都必须来自**读到的真实状态**
    ///     （房间里有几个人、职业面板在不在、三色填满了没有、对方的口令到没到），
    ///     绝不来自计时器，也绝不来自"我这边好了就当对面也好了"。
    ///   · 口令只有房主能发（一起去选职业 / 三色 / 开局）；客人只会回一句"我确认完了"。
    ///   · 任何时刻状态不对就**原地不动**，只刷新界面上的提示 ——
    ///     卡住是可诊断的，抢跑是不可救的。
    ///
    /// 一局的完整推进：
    ///   主菜单「联机游戏」→ 房间等人 → 两人都在 + 房主点「开始游戏」
    ///   → 两边各自加载准备房间 → 两边各自打开职业选择
    ///   → 房主选好三色并广播 → 客人按同样的三色填 → 双方各自确认
    ///   → 房主等到"同伴也确认了"才宣布开局 → 两边一起进游戏
    /// </summary>
    internal static class LobbyFlow
    {
        internal enum Phase
        {
            Idle,          // 还没开始
            Waiting,       // 房间开着，人没齐
            Seated,        // 两人都在，等房主点开始
            ToCareer,      // 已经点了开始，往准备房间走
            Career,        // 在职业选择界面
            Ready,         // 自己确认完了，等开出局
            Started        // 已经进游戏
        }

        internal static Phase Current { get; private set; } = Phase.Idle;

        /// <summary>房间界面开着的次数（诊断用）。</summary>
        internal static int Shown;

        private static float _next;
        private static bool _careerRequested;   // 已经点过「开始游戏」
        /// <summary>已经替玩家点过「进准备房间」。</summary>
        /// <remarks>
        /// 必须是"只做一次"：`Step()` 每 0.5 秒推一次，而进局要走游戏自己的
        /// `MainMenu.StartNewGameButtonClicked()` —— 它一旦发现有存档就会弹
        /// 「确定要放弃当前游戏吗？」，反复调用等于把那个确认框反复弹出来。
        /// </remarks>
        private static bool _enteredCareer;
        private static float _waitGoToCareerSince = -1f;   // W4：等「一起去选职业」的起点
        private static bool _forcedCareerOnce;             // W4：已经本地放行过一次
        private static float _lastRetry;        // 进准备房间的重试节流
        private static bool _announceCareer;    // 房主：还没把"种子+去选职业"发出去
        private static bool _careerAnnounced;
        private static float _lastWaitSeedLog;
        private static bool _careerOpened;      // 已经打开过职业选择
        private static bool _sawPanel;          // 真的看见过职业面板（没看见过就不能算确认）
        private static bool _colorsSent;
        private static bool _filledFromHost;
        private static bool _readySent;
        private static bool _goSent;
        private static bool _started;
        private static bool _warnedNoPeer;

        /// <summary>「停在选完职业」这条提示只报一次。</summary>
        private static bool _holdLogged;

        // ── W1 §1.7：客人确认完了但房主一直没放行 → 重播「我确认完了」────────────
        private static float _readyResentAt;   // 上一次重播「我确认完了」的时刻
        private static int _readyResend;       // 重播过几次

        // ── W4 §4.2：客人等「开局口令 / 种子」时的计时与催办 ──────────────────
        private static float _waitSeedAt;        // 开始等种子的时刻（0 = 没在等）
        private static float _seatedAt;          // 进"两人都在、等房主点开始"的时刻
        private static float _lastAskAt;         // 上一次发 Step=14 探针的时刻
        private static int _askCount;            // 探过几次（最多 3 次）
        private static float _askInterval = 20f; // 探针间隔（每次翻倍）
        private static bool _warnedHostSilent;   // "房主没回应"只提示一次

        /// <summary>房主已经宣布过「一起去选职业」了没有（给重发链路用）。</summary>
        internal static bool CareerAnnounced => _careerAnnounced;

        internal static bool Started => _started;

        // ── 界面按钮 ────────────────────────────────────────────

        internal static void Open()
        {
            Shown++;
            LobbyUI.Show();
        }

        internal static void Close()
        {
            LobbyUI.Hide();
        }

        /// <summary>建房。`resume=true` = 沿用上一局的种子和房间设置（接着上次打）。</summary>
        /// <summary>
        /// 本房间是「接着上次」（续局）：两端都按「继续游戏」载入各自存档，
        /// **不进交界地、不选职业**，直接落回地图上那个节点（用户 m03103）。
        /// </summary>
        internal static bool Resuming;

        internal static void HostRoom(bool resume = false)
        {
            var plugin = DiceCoopPlugin.Instance;
            Resuming = false;   // 先当新局，只有真的接上了才置真
            if (plugin == null) { Log("拿不到插件实例"); return; }
            // 用户 m03637：房主自己点「创建房间」开不了。
            // 原因：上一轮的实例还在（断开后只剩空壳），这里直接 return，点击等于没反应。
            // 处置：真正在房间里（已经有人 + 自己是房主）才拦；空壳先拆掉再重开。
            var alive = DiceCoopPlugin.Runtime;
            if (alive != null)
            {
                bool stillRoom = alive.IsHost && alive.RosterCount > 0;
                if (stillRoom) { Log("已经在房间里了"); return; }
                Log("上一次的房间实例还留着（没有连上）→ 先拆掉再重开");
                try { plugin.Disconnect(); } catch (Exception ex) { Log("拆旧实例失败：" + ex.Message); }
            }

            if (resume && CoopSave.Has)
            {
                Resuming = true;
                plugin.SeedOverride = CoopSave.Seed;
                Log("接着上次：种子 " + CoopSave.Seed + "（" + CoopSave.Describe() + "）");
            }
            else if (resume)
            {
                Log("没有可接着打的记录（或者协议版本变了）→ 按新开一局");
            }

            Reconnect.OnJoined();
            plugin.StartHost();

            if (resume && CoopSave.Has && DiceCoopPlugin.Runtime != null)
            {
                CoopSave.ApplySettings();
                // 说清「接着打」到底靠什么：地图由种子重建，血/钱/牌/遗物在游戏自己的存档里，
                // 所以两端都得用「继续游戏」载入上一次的进度，否则人还在上一章的起点。
                Banner.Show("接着上次：" + CoopSave.Describe() +
                            "。两端都要用「继续游戏」载入上一局的进度，位置才对得上。", 10f);
            }
            Log(DiceCoopPlugin.Runtime != null ? "房间已创建，等队友" : "创建失败，看日志");
            LobbyUI.Refresh();
        }

        /// <summary>
        /// 队友进房。
        ///
        /// **不是"输入地址连过去"** —— 走房主的 Steam 好友邀请：
        ///   房主点「邀请好友」→ Steam 弹好友列表 → 好友接受 → Steam 触发
        ///   `GameLobbyJoinRequested_t`（或命令行 +connect_lobby）→ 大厅号记进
        ///   <see cref="SteamJoin.PendingLobby"/> → 这里拿它进房。
        /// 没收到邀请就什么都不做，只提示一句。
        /// </summary>
        internal static void JoinRoom()
        {
            var plugin = DiceCoopPlugin.Instance;
            Resuming = false;   // 客人不可能是「接着上次」的发起方，等房主的口令
            if (plugin == null) { Log("拿不到插件实例"); return; }
            if (DiceCoopPlugin.Runtime != null) { Log("已经在房间里了"); return; }

            ulong lobby = SteamJoin.PendingLobby;
            if (lobby == 0)
            {
                // 没有 Steam 邀请时的第二条路：**IP 直连**。
                // 什么时候走这条：配置里关掉了 Steam（SteamMode=Off / UseSteam=false），
                // 或者本地双开自测（同一台机器两个实例、Steam 账号是同一个，大厅邀请走不通）。
                if (UsesIpDirect())
                {
                    string addr = plugin.CfgJoinAddress();
                    Log("按 IP 直连加入：" + addr);
                    Reconnect.OnJoined();
                    plugin.StartClient(addr);
                    Log(DiceCoopPlugin.Runtime != null ? "已进房间" : "加入失败，看日志");
                    LobbyUI.Refresh();
                    return;
                }

                Log("还没收到邀请：等房主在 Steam 里点「邀请好友」，你接受后会自动进房");
                LobbyUI.Refresh();
                return;
            }

            Reconnect.OnJoined();
            plugin.StartClient(lobby.ToString());
            Log(DiceCoopPlugin.Runtime != null ? "已进房间" : "加入失败，看日志");
            LobbyUI.Refresh();
        }

        /// <summary>是不是"IP 直连"模式（Steam 关掉时）。</summary>
        private static bool UsesIpDirect()
        {
            try
            {
                string mode = (DiceCoopPlugin.CfgSteamMode?.Value ?? "GameAppId").Trim();
                if (mode.Equals("Off", StringComparison.OrdinalIgnoreCase)) return true;
                return !DiceCoopPlugin.CfgUseSteam.Value;
            }
            catch { return false; }
        }

        internal static void LeaveRoom()
        {
            var plugin = DiceCoopPlugin.Instance;
            if (plugin == null) return;
            Reconnect.OnIntentionalLeave();
            try { DiceCoopPlugin.Runtime?.UnlockRunSeats(); } catch { }
            plugin.Disconnect();
            StatePusher.Reset();   // 登记表清空；必须排在 Reset() 之前（ForceAll 依赖它）
            Reset();
            Log("已离开房间");
            LobbyUI.Refresh();
        }

        /// <summary>
        /// 房主点「开始游戏」。
        ///
        /// 这里只做一件事：宣布"大家一起去选职业"，然后自己加载准备房间。
        /// **不看人数以外的东西，也不替客人做决定** —— 客人收到口令才动。
        /// </summary>
        internal static void RequestStart()
        {
            var rt = DiceCoopPlugin.Runtime;

            if (rt?.Session == null) { Log("还没连上，不能开始"); return; }
            // 一个人也要能开局：联机模式先自己跑一遍流程（用户 m06920）。
            if (rt.RosterCount < 1) { Log("还没连上，不能开始"); return; }
            if (rt.RosterCount < 2) Log("现在只有你一个人 —— 先自己开局看看流程，队友随时可以中途加入");

            if (!RunSync.AmHost)
            {
                Log("只有房主能开始游戏");
                return;
            }

            Current = Phase.ToCareer;
            _careerRequested = true;

            // 房间设置（进阶 / 敌人倍数 / 紫雾倍率）先发下去，客人拿到就不用自己的默认值
            RunSync.BroadcastRoom();

            if (Resuming)
            {
                // 续局：种子、地图都在各自存档里，不用等种子，也不用再选职业。
                _announceCareer = false;
                RunSync.BroadcastGoToCareer();
                EnterCareerLocal("房主点开始（续局）");
                return;
            }

            // 种子必须**先于**"一起去选职业"发出去（用户 m09603 定的规则）：
            // 客人要拿着房主的种子去生成自己那张图，而不是先按自己的种子生成、
            // 再被我们改一遍。但房主的种子要等它自己的战役建好才有 —— 所以这里
            // 只是立个旗，真正的"先发种子、再喊人来"在 Step() 里等种子就绪后做。
            _announceCareer = true;
            EnterCareerLocal("房主点开始");
        }

        /// <summary>
        /// 房主：种子一就绪就把「种子」和「一起去选职业」按这个顺序发下去。
        /// 顺序不能反 —— 见 `RunBootstrap.SeedGate` 的注释。
        /// </summary>
        private static void AnnounceCareerWhenSeedReady()
        {
            if (!_announceCareer || _careerAnnounced) return;
            if (!RunSync.AmHost) { _careerAnnounced = true; return; }

            var rt = DiceCoopPlugin.Runtime;
            int seed = rt?.Random?.RunSeed ?? 0;
            if (rt?.Random == null || seed == 0) return;   // 房主的战役还没建好，等

            _careerAnnounced = true;
            _announceCareer = false;
            RunSync.BroadcastSeed(seed);
            RunSync.BroadcastGoToCareer();
            Log("种子 " + seed + " 已先发出去，再喊队友一起去选职业");
        }

        /// <summary>单人自查（DICE_COOP_SOLO=1）：没有队友也要能走完整条流程。</summary>
        internal static void StartSolo()
        {
            Current = Phase.ToCareer;
            _careerRequested = true;
            EnterCareerLocal("单人自查");
        }

        /// <summary>
        /// 把"进准备房间"这一步做掉。只做本地场景加载，不管对面。
        ///
        /// **默认什么都不做。** 联机房间只负责"人凑齐"，进游戏用的是游戏本体那几个选项
        /// （继续 / 开始游戏 / 从序章开始）—— 那本来就是玩家自己点的地方。
        /// 之前这里替玩家调 `MainMenu.PlayNewGame(false)`，结果是：
        ///   · 把你正在进行的局覆盖掉（真出过事，`CampaignSave.xml` 就是这么没的）
        ///   · 新局没有你解锁的牌和遗物，看着像"进度归零"
        /// 只有我自测（`DICE_COOP_AUTO=1` + `DICE_COOP_LAUNCH=1`）才允许自动开局。
        /// </summary>
        /// <summary>读一个 bool 字段/属性（找不到就当 false）。</summary>
        private static bool ReadBool(object target, string name)
        {
            try
            {
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var t = target.GetType();
                var f = t.GetField(name, Any);
                if (f != null) return f.GetValue(target) is bool b && b;
                var p = t.GetProperty(name, Any);
                if (p != null) return p.GetValue(target, null) is bool b2 && b2;
            }
            catch { }
            return false;
        }

        /// <summary>调一个无参（或单个 bool 参数）的方法；不存在或抛异常返回 false。</summary>
        private static bool InvokeIfExists(object target, string name, bool arg = false, bool hasArg = false)
        {
            try
            {
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var m = target.GetType().GetMethod(name, Any);
                if (m == null) return false;
                var ps = m.GetParameters();
                if (ps.Length == 0)
                {
                    if (hasArg) return false;
                    m.Invoke(target, null);
                    return true;
                }
                if (ps.Length == 1 && ps[0].ParameterType == typeof(bool))
                {
                    m.Invoke(target, new object[] { arg });
                    return true;
                }
                return false;
            }
            catch (Exception e)
            {
                Log("调用 " + name + " 失败：" + e.Message);
                return false;
            }
        }

        private static Type FindType(string name)
        {
            foreach (var t in StaticReferences.GameAssembly().GetTypes())
                if (t.Name == name || t.FullName == name) return t;
            return null;
        }

        /// <summary>开局后要把「选职业」面板收掉，让玩家停在交界地（用户 m03410）。</summary>
        /// <summary>联机刚进交界地：把首次进入的 NPC 对话直接跳过，别让两台卡在不一样的界面（用户 m03467）。</summary>
internal static bool SkipHubDialogue;

internal static bool WantHideCareer;

        private static int _hideCareerFrames;

        /// <summary>
        /// 过关：`MainMenu.Play` 会 `SetModeToNewGame` 进 MainScene，同时 `UI.StartNewGamePanel.ShowPanel`
        /// 把选职业面板盖上来 —— 交界地本来就是那个场景，只是被面板挡住了。
        /// 这里把面板收掉，玩家自己点「准备」再选职业（跟原版一致）。
        /// 只试有限帧，找不到就放弃（不做无限轮询）。
        /// </summary>
        /// <summary>交界地首次对话：刚进场这一段一直按到结束（用户 m03467）。</summary>
private static void SkipHubDialogueTick()
{
    if (!SkipHubDialogue) return;
    try
    {
        if (!DialogueSkipper.Busy()) return;
        if (DialogueSkipper.Skip("联机开局：跳过交界地首次对话"))
            Log("已跳过交界地首次对话 —— 两台现在都该停在交界地界面");
    }
    catch (Exception e) { SkipHubDialogue = false; Log("跳过交界地对话失败：" + e.Message); }
}

private static void HideCareerPanelTick()
        {
            if (!WantHideCareer) return;

            if (++_hideCareerFrames > 600) { WantHideCareer = false; Log("收选职业面板：等太久了，放弃（可能已经手动选完）"); return; }

            try
            {
                var t = FindType("UI.StartNewGamePanel");
                if (t == null)
                {
                    if (_hideCareerFrames == 1) Log("收选职业面板：找不到 UI.StartNewGamePanel 类型");
                    return;
                }
                // FindObjectsOfType 只找「激活」的对象；面板刚被拉起来那一刻可能还没激活，
                // 实测用前者 600 帧都找不到（m03558 日志「收选职业面板：等太久了」）。
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(t);
                if (arr == null || arr.Length == 0) return;
                for (int i = 0; i < arr.Length; i++)
                {
                    var o = arr[i];
                    if (o == null) continue;
                    var m = t.GetMethod("HidePanel", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (m == null) { WantHideCareer = false; Log("收选职业面板：没有 HidePanel 方法"); return; }
                    m.Invoke(o, null);
                }
                WantHideCareer = false;
                _hideCareerFrames = 0;
                Log("已收起选职业面板 —— 现在停在交界地，请点「准备」再选职业");
            }
            catch { }
        }

        /// <summary>
        /// 续局进场：只做「继续游戏」那两句
        /// （`SystemManager.SetModeToContinue` + `UI.LevelLoader.LoadMainSceneByContinue`）。
        ///
        /// **不能**改调 `LoadMainScene(章)`：那样 `initializeGameMode` 停在 1，
        /// `GameManager.Start` 会 `GenerateNewWorld` 重新摇图并写盘，回档点当场被冲掉。
        /// 这一对的正确性已由快速SL 实测（0.4.6.3 起）。
        /// </summary>
        private static bool LoadSceneContinue()
        {
            try
            {
                object sm = InstanceOf(FindType("SystemManager"));
                if (sm == null) { Log("续局：SystemManager.Instance 为空"); return false; }

                var mMode = sm.GetType().GetMethod("SetModeToContinue",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (mMode == null) { Log("续局：找不到 SystemManager.SetModeToContinue"); return false; }
                mMode.Invoke(sm, null);
            }
            catch (Exception e) { Log("续局：SetModeToContinue 失败：" + e.Message); return false; }

            try
            {
                object ll = InstanceOf(FindType("UI.LevelLoader"));
                if (ll == null) { Log("续局：LevelLoader.Instance 为空"); return false; }

                var m = ll.GetType().GetMethod("LoadMainSceneByContinue",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null) { Log("续局：找不到 LevelLoader.LoadMainSceneByContinue"); return false; }
                m.Invoke(ll, null);
                Log("续局：已发出「继续游戏」重载（SetModeToContinue + LoadMainSceneByContinue）");
                return true;
            }
            catch (Exception e) { Log("续局：LoadMainSceneByContinue 失败：" + e.Message); return false; }
        }

        /// <summary>取某个游戏类型的 `Instance`（先属性、后字段）。</summary>
        private static object InstanceOf(Type t)
        {
            if (t == null) return null;
            try
            {
                const BindingFlags AnyStatic =
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                var p = t.GetProperty("Instance", AnyStatic);
                if (p != null) return p.GetValue(null, null);
                var f = t.GetField("Instance", AnyStatic);
                if (f != null) return f.GetValue(null);
            }
            catch { }
            return null;
        }

        /// <summary>只做 `MainMenu.Play` 真正做的两件事：设模式、加载主场景。</summary>
        private static bool LoadSceneDirect()
        {
            try
            {
                var smT = FindType("SystemManager");
                if (smT != null)
                {
                    object sm = null;
                    var pI = smT.GetProperty("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (pI != null) sm = pI.GetValue(null, null);
                    if (sm == null)
                    {
                        var fI = smT.GetField("Instance",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (fI != null) sm = fI.GetValue(null);
                    }
                    if (sm != null)
                    {
                        var mMode = sm.GetType().GetMethod("SetModeToNewGame",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (mMode != null) mMode.Invoke(sm, null);
                    }
                }
            }
            catch (Exception e) { Log("SetModeToNewGame 失败：" + e.Message); }

            try
            {
                var llT = FindType("UI.LevelLoader");
                if (llT == null) { Log("找不到 UI.LevelLoader"); return false; }
                object ll = null;
                var pI = llT.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (pI != null) ll = pI.GetValue(null, null);
                if (ll == null)
                {
                    var fI = llT.GetField("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (fI != null) ll = fI.GetValue(null);
                }
                if (ll == null) { Log("LevelLoader.Instance 为空"); return false; }

                var m = ll.GetType().GetMethod("LoadMainScene",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null) { Log("找不到 LevelLoader.LoadMainScene"); return false; }
                var ps = m.GetParameters();
                if (ps.Length == 0) { m.Invoke(ll, null); return true; }
                // 实测签名：`UniTask LoadMainScene(World.ChapterMapGenerator.ChapterMapName)`
                // 枚举值：Prologue=0, TheWorldBetween=1（交界地）, ChapterPlain=2 …
                if (ps.Length == 1 && ps[0].ParameterType == typeof(bool))
                {
                    m.Invoke(ll, new object[] { false });
                    return true;
                }
                if (ps.Length == 1 && ps[0].ParameterType.IsEnum)
                {
                    var chapter = Enum.ToObject(ps[0].ParameterType, 1);   // TheWorldBetween
                    m.Invoke(ll, new object[] { chapter });
                    Log("已加载交界地场景（" + ps[0].ParameterType.Name + "=1）");
                    return true;
                }
                Log("LoadMainScene 参数不认识（" + ps.Length + " 个：" +
                    (ps.Length > 0 ? ps[0].ParameterType.Name : "-") + "）");
                return false;
            }
            catch (Exception e) { Log("LoadMainScene 失败：" + e.Message); return false; }
        }

        private static void EnterCareerLocal(string why)
        {
            // 用户 m03375/m03377：**开局是房主专属动作**。
            // 以前两端都去点「开启新一局」，结果各生成一张图、两人从第一步就分家
            // （一个在交界地、一个已经落在自己的地图上）。
            // 客机在这里一律不动手：只发过「请房主开局」，然后等种子/磁带/「一起进图」。
            // 先把联机房间面板收起来：客机也要收，否则它会一直挂着房间界面（m03394）。
            try { LobbyUI.HideDeferred(); } catch { }
            AbandonDialogGuard.Disarm();

            // 用户 m03439：**两台要一起进交界地**，客机不再被挡在外面。
            // 客机进场的时机由 `RunSync.GoToCareerArrived`（房主宣布开始）控制，
            // 所以不会出现"各生成一张图"（种子由房主钉，见 RunSync）。
            Log((RunSync.AmHost ? "房主进交界地（" : "客人也进交界地（") + why + "）");

            // 走**游戏自己的入口**：`MainMenu.StartNewGameButtonClicked()`
            // —— 它会自己处理「序章没打完」和「当前有存档、要不要放弃」这两件事，
            //    所以既不会绕开游戏的确认，也不会像我以前那样直接把存档覆盖掉。
            // 一个人也走这条路（用户 m06920：联机模式单人也得能开局）。
            if (_enteredCareer)
            {
                Log("已经点过进准备了，等游戏加载（" + why + "）");
                return;
            }
            _enteredCareer = true;

            Log("进准备房间（" + why + "）");

            // 续局：两端各读各自的存档，直接回到地图上那个节点
            // （用户 m03103：不要进交界地选职业）。
            if (Resuming || RunSync.RoomIsResume)
            {
                if (LoadSceneContinue())
                {
                    Log("续局：已按「继续游戏」载入本机存档，不进交界地");
                    return;
                }
                Log("续局：载入失败 → 退回原先进交界地那条路");
            }
            try
            {
                var menuType = FindType("MainMenu");
                var menu = FindAnyMenu(menuType);

                if (menu != null)
                {
                    // 用户 m03359：「存档、重连都没做，你判断有没有存档干啥」
                    // —— 联机房间里点「开始游戏」就是**新开一局**，跟旧存档无关。
                    //
                    // 以前这里会先看 `_haveValidGameForContinue`，有旧档就去点
                    // 「放弃当前这局并重新开始」：那条捷径**跳过交界地**，而且地图在
                    // 我们录音窗口打开之前就生成掉了 —— 客机要带子时房主一份都拿不出，
                    // 全队卡在「等它发种子和地图」（m03349 就是这个）。
                    // 现在一律走开新局：交界地 → 选职业 → 出发，地图在「出发」时生成，
                    // 录制窗口正好架在那儿。
                    // 用户 m03397：开始游戏就该进交界地。所以点**主菜单自己的那个按钮**
                    // （StartNewGameButtonClicked = 玩家在主菜单点「开始新的一局」那一下），
                    // 它自己会处理序章/存档确认，然后把玩家送进交界地。
                    // 不要用 PlayNewGame(…) —— 那个直接把人推进选职业。
                    // 用户 m03439：**和原生「开始游戏」一样**。
                    // IL 实证：`MainMenu.Play` = `SystemManager.SetModeToNewGame` +
                    // `UI.LevelLoader.LoadMainScene`；把选职业面板 ShowPanel 的是
                    // `PlayNewGame` 那条路径。所以这里直接调 `Play`。
                    // 用户 m03597/m03605：**只做玩家自己会做的那一下** ——
                    // 调主菜单「开始新的一局」这个按钮的处理函数，和玩家手点完全一样。
                    // 不再调 PlayNewGame（那个会直接把选职业面板推出来），
                    // 也不再去收面板、不替玩家跳过交界地对话。
                    // ★ 2026-10-24（用户录像实证）：点「开始游戏」后我们直接落在
                    //   **职业选择已打开**的界面，原生却落在交界地（蓝半球关着、只有「准备」）。
                    //   审计栈：StartNewGameButtonClicked → AbandonRunPanel.ShowAbandonRunPanel
                    //   → StartNewGamePanel.ShowPanel。也就是说"放弃当前这局"那条弹窗链
                    //   会把职业选择拉起来。这里跳过整条弹窗链，只做 MainMenu.Play 的两件事。
                    if (LoadSceneDirect())
                    {
                        Log("直接进交界地（SetModeToNewGame + LoadMainScene）");
                        return;
                    }

                    if (InvokeIfExists(menu, "StartNewGameButtonClicked"))
                    {
                        Log("已按原生「开始新的一局」进交界地（不替玩家多按任何一下）");
                        return;
                    }
                }

                // ★ 2026-10-24（审计实证）：主菜单按钮找不到时，以前退回
                //   `Diagnostics.AutoplayNewGame` —— 那条路 = PlayNewGame → 直接把人推进
                //   职业选择面板（审计栈：PlayNewGame <- Play <- StartNewGameButtonClicked）。
                //   联机里唯一合法的入口是"玩家自己在主菜单点的那一下"，找不到就等下一帧，
                //   绝不自己开新局。
                Log("主菜单按钮还没出来，下一帧再试（不自己开新局）");
                // 主菜单当时可能还没激活（客人刚收完"一起去选职业"那一瞬），
                // 下一帧再试，而不是就这么把客人丢在主菜单上（用户 m09484 遇到的就是这个）。
                _enteredCareer = false;
            }
            catch (Exception ex) { Log("加载准备房间失败：" + ex.Message); _enteredCareer = false; }
        }

        /// <summary>
        /// 找主菜单。`FindObjectOfType` 只找**激活**的对象，而玩家点开联机房间时
        /// 主菜单常常被自己的界面盖住或临时关掉，所以这里用 `FindObjectsOfTypeAll`
        /// 连未激活的一起找（客人 21:52:08 就是因此没找到、留在主菜单上）。
        /// </summary>
        private static object FindAnyMenu(Type menuType)
        {
            if (menuType == null) return null;
            try
            {
                var all = UnityEngine.Resources.FindObjectsOfTypeAll(menuType);
                if (all != null)
                    for (int i = 0; i < all.Length; i++)
                    {
                        var o = all[i];
                        if (o == null) continue;
                        var comp = o as UnityEngine.Component;
                        if (comp == null || comp.gameObject == null) continue;
                        if (comp.gameObject.scene.IsValid()) return o;
                    }
            }
            catch (Exception ex) { Log("找主菜单出错：" + ex.Message); }
            return menuType != null ? UnityEngine.Object.FindObjectOfType(menuType) : null;
        }

        // ── 每帧推进 ────────────────────────────────────────────

        internal static void Tick()
        {
            HideCareerPanelTick();
            SkipHubDialogueTick();

            if (CoopClock.Seconds < _next) return;
            _next = (float)CoopClock.Seconds + 0.5f;

            try { Step(); }
            catch (Exception ex) { Log("推进出错：" + ex.Message); }

            if (LobbyUI.Visible) LobbyUI.Refresh();
        }

        private static void Step()
        {
            var rt = DiceCoopPlugin.Runtime;
            int peers = rt?.RosterCount ?? 0;

            AnnounceCareerWhenSeedReady();
            ResendReadyIfStuck();   // W1 §1.7：确认包丢了就再报一次，别让房主永远等下去

            // ★ 2026-10-21 20:0x（W4，`docs\HANDSHAKE-FIX.md` §4）：
            //   客人可能**根本没收到「一起去选职业」(Step=4)** —— `NetMsg.Control` 是后到覆盖先到，
            //   而这条口令是一次性的。旧版就永远停在房间界面，只打日志。
            //   现在：等够 20 秒就**本地先走**（自己去准备房间选职业），并明确写清"口令没到"。
            //   这不是伪造完成：真正的开局仍然要房主确认（`RunSync` 的确认/种子/进图一条都不能省）。
            if (!RunSync.AmHost && !RunSync.GoToCareerArrived && peers >= 2)
            {
                if (_waitGoToCareerSince < 0f) _waitGoToCareerSince = (float)CoopClock.Seconds;
                else if (CoopClock.Seconds - _waitGoToCareerSince > 20f && !_forcedCareerOnce)
                {
                    _forcedCareerOnce = true;
                    RunSync.GoToCareerArrived = true;      // 本地当作"该去选职业了"
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][房间] 等了 20 秒没收到「一起去选职业」→ 本地先进准备房间（开局仍要房主确认）");
                }
            }
            else if (RunSync.GoToCareerArrived)
            {
                _waitGoToCareerSince = -1f;
            }

            // 客人收到"一起去选职业"→ 自己也去加载准备房间。
            // 但客人**必须拿到房主的种子再进局**：先按自己的种子生成一张图、再改种子，
            // 结果是两张图（用户 m09603 指出的正是这个顺序错误）。种子没到就在这儿等。
            if (RunSync.GoToCareerArrived && !_careerRequested)
            {
                if (!RunSync.AmHost && !RunSync.SeedArrived)
                {
                    if (CoopClock.Seconds - _lastWaitSeedLog > 3f)
                    {
                        _lastWaitSeedLog = (float)CoopClock.Seconds;
                        Log("等房主的种子（拿到种子再生成自己那张图）");
                    }

                    // ★ W4 §4.2：光打日志永远等不到 —— 自己开口要（`Step=14` 幂等，房主有 10 秒限流）。
                    if (_waitSeedAt <= 0f) _waitSeedAt = (float)CoopClock.Seconds;
                    AskHostForStart("等种子");
                    return;
                }
                _careerRequested = true;
                Current = Phase.ToCareer;
                EnterCareerLocal(RunSync.AmHost ? "房主点开始" : "房主宣布开始");
            }
            else if (RunSync.GoToCareerArrived && !_enteredCareer
                     && CoopClock.Seconds - _lastRetry > 1.5f)
            {
                // 上一次没点进去（当时主菜单还没激活之类）→ 隔一会儿再试，
                // 绝不把客人丢在主菜单上等人来救（用户 m09484 报的就是这个）。
                _lastRetry = (float)CoopClock.Seconds;
                EnterCareerLocal("重试进准备房间");
            }

            if (!_careerRequested)
            {
                // 还没点开始：房间里等人。人数够了就只是把状态显示出来。
                if (rt?.Session != null && peers >= 2)
                {
                    if (Current != Phase.Seated)
                    {
                        Current = Phase.Seated;
                        _seatedAt = (float)CoopClock.Seconds;
                        Log("两人都在了，等房主点「开始游戏」");
                    }

                    // ★ W4 §4.2：客人没法知道"房主点了开始但 `Step=4` 没送到"，
                    //   只能探一下。房主还没开局时会回一句"还没定种子"、什么都不发，不会误推进。
                    if (!RunSync.AmHost && _seatedAt > 0f
                        && CoopClock.Seconds - _seatedAt > 20f)
                    {
                        if (_waitSeedAt <= 0f) _waitSeedAt = _seatedAt;
                        AskHostForStart("等开局口令", 20f);
                    }
                }
                else
                {
                    Current = rt?.Session == null ? Phase.Idle : Phase.Waiting;
                }
                return;
            }

            var room = CareerPicker.HomeRoom();

            // 1) ★ 2026-10-24（用户 m03925）：这里原来会**替玩家打开职业选择**（EnterSubGame(Powers)）。
            //    动作已删除 —— 职业选择面板只能由玩家自己按「准备」打开（原生行为）。
            //    我们只做观察：面板出现了就算"他正在选"，关掉了就算"他确认完了"。

            var panel = room != null ? CareerPicker.Panel(room) : null;
            if (panel == null)
            {
                // 面板消失只有两种可能：确认后回去了，或者根本没打开。
                // 我们记着"曾经打开过"，那就只能是确认后回去了 —— 这时候才算"我确认完了"。
                if (_sawPanel && !_readySent)
                {
                    _readySent = true;
                    Current = Phase.Ready;
                    RunSync.BroadcastReady();
                    Log("我这边职业确认完了（面板已关闭）");
                }
                else if (_sawPanel) Current = Phase.Ready;
                return;
            }

            _sawPanel = true;
            Current = Phase.Career;

            // 2) 职业颜色：**各挑各的**，只广播出去给队友面板看，不再拿房主的覆盖自己。
            //
            // 用户 m09168：“选职业貌似有 bug，会把所有人的职业同步掉，导致职业一致，
            // 并且选取完只有房主可以修改职业，其他人不可以。” 原因就在这里：
            // 以前是"房主定、客人跟"，客人自己的选择被 FillWith(HostColors) 抹平。
            // 现在：谁挑完谁广播自己的三色，别人的三色只用来显示"他选了哪个职业"。
            if (!_colorsSent)
            {
                var mine = CareerPicker.PickedColors(panel);
                if (Filled(mine))
                {
                    _colorsSent = true;
                    // 记住本机挑的三色：抽奖时要按它补卡池（那时准备房间的界面已经销毁，读不到槽位）
                    CareerPicker.LastFilled = mine;
                    RunSync.BroadcastColors(mine);
                    Log("我挑了职业：" + string.Join("", mine) + "（别人的选择不影响我）");
                }
            }

            // 3) 确认：玩家自己点（或自驾替玩家点），确认了就告诉对面一声
            bool confirmed = _sawPanel && CareerPicker.IsSubmitted(panel);
            if (confirmed && !_readySent)
            {
                _readySent = true;
                Current = Phase.Ready;
                RunSync.BroadcastReady();
                Log("我这边职业确认完了");
            }
            // 4) 开局：房主等到"同伴也确认"才发令；客人收到令才进
            if (!_started)
            {
                bool canGo = RunSync.AmHost
                    ? (_readySent && (RunSync.AllPeersReady || rt?.Session == null || peers < 2))
                    : (RunSync.GoArrived && RunSync.HostReady);

                // 测「进阶以房主为准」时**故意不自动开局**（用户 m03142：要手操两边不同的进阶再进）。
                // 这里只是把自动的那一步让出来 —— 进图仍然走游戏原生的「出发」按钮，
                // `HomeGate.Prefix` 里的种子/回执/「一起进图」一条都不少，不是绕过。
                if (canGo && AutoPilot.StopAtCareer)
                {
                    if (!_holdLogged)
                    {
                        _holdLogged = true;
                        // 不打横幅了（用户 m03509：想选就选，不选就直接开，提示纯多余）
                        Log("已停在选完职业（DICE_COOP_STOP_AT=career）：不自动开局，" +
                            "调好两侧进阶后点「出发」，走的是原生按钮 + 原来的种子握手");
                    }
                    return;
                }

                if (canGo)
                {
                    _started = true;
                    Current = Phase.Started;
                    if (RunSync.AmHost && peers >= 2 && !_goSent)
                    {
                        _goSent = true;
                        RunSync.BroadcastGo();
                    }
                    // 两边都进自动进图状态机（种子 → 全部回报 → 一起进图），不靠人点「出发」
                    HomeGate.BeginLoad();
                }
                return;
            }

            // 已经进游戏了 → 立刻收起房间界面。
            // 判据不能是 `room == null`：准备房间的 GameObject 进了局还在（只是不显示），
            // 那样面板会一直挂在地图上。开局这一刻收掉最干净。
            if (LobbyUI.Visible) LobbyUI.Hide();
        }

        private static void StartLocal()
        {
            try { DiceCoopPlugin.Runtime?.Random?.ResetWorld(); }
            catch (Exception ex) { Log("归零世界流失败：" + ex.Message); }

            // 不替玩家开新局（会同 PlayNewGame 覆盖存档）。两个人都就绪之后，
            // 各自用主菜单的「继续」或「开始游戏」进局；进了局房间界面自动收起。
            _started = true;
            HomeGate.BeginLoad();
            Log("两边都就绪了 —— 房主定种子、全员回报后一起进图");
        }

        private static bool Filled(int[] colors)
        {
            if (colors == null || colors.Length == 0) return false;
            foreach (int c in colors) if (c < 0) return false;
            return true;
        }

        /// <summary>
        /// 客人：我职业确认过了，但房主一直没放行 —— 每 5 秒把「我职业确认完了」再报一次（最多 6 次）。
        ///
        /// W1 §1.7。`Step=3` 是单向、幂等的口令（房主那边只往集合里加），所以重播安全；
        /// 它对付的是"人还活着、只是那一个包没送到"—— 这种情况靠心跳判活永远解不开。
        /// </summary>
        private static void ResendReadyIfStuck()
        {
            if (RunSync.AmHost || !_readySent || _started) return;
            // 房主已经回话了（收到「一起去选职业」）就说明它听见了，再念就是噪音
            if (RunSync.GoToCareerArrived || RunSync.SeedArrived) return;
            if (_readyResend >= 2) return;
            if (CoopClock.Seconds - _readyResentAt < 10f) return;

            _readyResentAt = (float)CoopClock.Seconds;
            _readyResend++;
            RunSync.BroadcastReady();
            Log("再报一次「我职业确认完了」（第 " + _readyResend + "/2 次）");
        }

        /// <summary>
        /// 客人：等不到房主的开局口令 / 种子 → 每 <paramref name="interval"/> 秒发一条 `Step=14`
        /// 探一下，最多 3 次；两次都没人应才敢说"房主可能掉线"。
        ///
        /// W4 §4.2。为什么复用 `Step=14`：房主侧早就实现了"客人说没收到 → 把开局那串补一遍"
        /// （`MapTapeFlow.OnResendRequested` → `ResendSeed`，同一 peer 10 秒最多回 2 次，天然防刷）。
        /// 房主**还没点开始**时会回"还没定种子"且什么都不发 —— 客人不会被误推进。
        /// </summary>
        private static void AskHostForStart(string reason, float interval = 10f)
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return;
                if (RunSync.AmHost) return;

                if (_waitSeedAt <= 0f) _waitSeedAt = (float)CoopClock.Seconds;
                float waited = (float)CoopClock.Seconds - _waitSeedAt;

                // 退避：20 秒 → 40 秒 → 80 秒，最多 3 次。房主还在挑进阶/翻卡的时候不去烦它。
                if (waited > _askInterval && _askCount < 3 && CoopClock.Seconds - _lastAskAt > _askInterval)
                {
                    _lastAskAt = (float)CoopClock.Seconds;
                    _askCount++;
                    _askInterval *= 2f;
                    RunSync.RequestSeedResend();
                    Log("⚠ " + reason + " " + (int)waited + " 秒没动静 → 请房主补一遍开局口令（第 "
                        + _askCount + "/3 次）");
                }

                // 只有"人真的不在了"才弹掉线横幅 —— 房主只是在慢慢挑东西的话，别冤枉它。
                if (waited > 90f && !_warnedHostSilent)
                {
                    _warnedHostSilent = true;
                    if (Waiter.PeerGone(0))
                    {
                        Log("⚠ " + (int)waited + " 秒了房主没回应（" + Waiter.Why(0) + "）—— 可能已掉线");
                        Banner.Show("房主已掉线（等不到开局的口令）—— 回主菜单重进", 8f);
                    }
                    else
                    {
                        Log("⚠ " + (int)waited + " 秒还没等到开局口令（房主还连着：" + Waiter.Why(0)
                            + "）—— 它可能还没点「开始游戏」");
                    }
                }
            }
            catch (Exception ex) { Log("催房主开局出错：" + ex.Message); }
        }

        internal static void Reset()
        {
            Current = Phase.Idle;
            _waitGoToCareerSince = -1f;
            _forcedCareerOnce = false;
            _careerRequested = false;
            _enteredCareer = false;
            _careerOpened = false;
            _colorsSent = false;
            _filledFromHost = false;
            _readySent = false;
            _goSent = false;
            _started = false;
            _warnedNoPeer = false;
            _holdLogged = false;
            _announceCareer = false;
            _careerAnnounced = false;
            _sawPanel = false;

            // W1 §1.7 / W4 §4.2 的计时状态：不清的话第二局"重播/催办"次数还是上一局用完的
            _readyResentAt = 0f;
            _readyResend = 0;
            _waitSeedAt = 0f;
            _seatedAt = 0f;
            _lastAskAt = 0f;
            _askCount = 0;
            _askInterval = 20f;
            _warnedHostSilent = false;

            RunSync.Reset();
            AscensionSync.Reset(); // 局内进阶同步的"已发过基线"也要清，否则第二局客人不认房主的数
            HomeGate.Reset();      // 开局握手的状态也要复位（否则第二局 `_loaded` 还是 true，W2/W3 兜底跑不到）
            CareerPicker.ForgetRoom();
            StatePusher.ForceAll(); // 整局重开：所有"变化才发"的状态重新对齐一遍（否则第二局客人以为没变过）
        }

        internal static string DebugState()
        {
            var rt = DiceCoopPlugin.Runtime;
            return $"阶段={Current} 人数={rt?.Session?.PlayerCount ?? 0} 开局={RunSync.DebugState()}";
        }

        private static void Log(string s) => DiceCoopPlugin.Log?.LogInfo("[Coop][房间] " + s);
    }
}
