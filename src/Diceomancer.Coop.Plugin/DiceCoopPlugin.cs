using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 插件入口。职责很窄：装配联机会话 + 一个极简 UI + 调试热键。
    /// 所有联机逻辑都在 Diceomancer.Coop.Core 里，本文件不含任何游戏内部知识。
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class DiceCoopPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "diceomancer.coop";
        public const string PluginName = "Diceomancer Coop (experimental)";
        /// <summary>
        /// 把「这台机器跑的是哪个游戏版本」打成一行日志。
        /// 用户朋友那台的暂停菜单里找不到原生卡、主菜单也认不出来，怀疑游戏 Assembly-CSharp 不同，
        /// 所以先取证：程序集路径 / 大小 / 修改时间 / 版本号 / Unity Application.version。
        /// </summary>
        private static void LogEnvironment()
        {
            try
            {
                string asmInfo = "拿不到游戏程序集";
                var asm = StaticReferences.GameAssembly();
                if (asm != null)
                {
                    string loc = "";
                    try { loc = asm.Location ?? ""; } catch { }
                    long len = -1;
                    string mtime = "?";
                    try
                    {
                        if (!string.IsNullOrEmpty(loc) && System.IO.File.Exists(loc))
                        {
                            var fi = new System.IO.FileInfo(loc);
                            len = fi.Length;
                            mtime = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
                        }
                    }
                    catch { }
                    string ver = "?";
                    try { ver = asm.GetName().Version.ToString(); } catch { }
                    asmInfo = loc + "  大小=" + len + "  改时间=" + mtime + "  程序集版本=" + ver;
                }

                string appVer = "?";
                try { appVer = UnityEngine.Application.version; } catch { }
                string unity = "?";
                try { unity = UnityEngine.Application.unityVersion; } catch { }

                Log.LogInfo("[Coop] 运行环境：游戏版本=" + appVer + " Unity=" + unity);
                Log.LogInfo("[Coop] 运行环境：Assembly-CSharp → " + asmInfo);
            }
            catch (Exception e)
            {
                Log?.LogWarning("[Coop] 打运行环境失败：" + e.Message);
            }
        }

        public const string PluginVersion = "0.4.6.36";

        internal static DiceCoopPlugin Instance;
        internal static ManualLogSource Log;
        private static bool _frameLogged;   // 第一次跑每帧时打过一行（证明循环活着）
        internal static CoopRuntime Runtime;

        private Harmony _harmony;

        // ── 配置 ──────────────────────────────────────────────────
        internal static ConfigEntry<bool> CfgAutoStart;
        internal static ConfigEntry<string> CfgMode;              // host / client / off
        internal static ConfigEntry<string> CfgJoin;              // ip 或 steamid 或 lobbyid
        internal static ConfigEntry<int> CfgPort;
        internal static ConfigEntry<int> CfgSeed;

        /// <summary>
        /// 建房时临时顶替配置种子的值。「接着上次」用它把上一局的 runSeed 塞回来，
        /// 用完立刻清 0 —— 绝不写进配置文件，玩家下次新开一局还是随机的。
        /// </summary>
        internal int SeedOverride;
        internal static ConfigEntry<string> CfgName;
        internal static ConfigEntry<bool> CfgUseSteam;
        /// <summary>GameAppId / Spacewar / Off。见 STEAM.md §3。</summary>
        internal static ConfigEntry<string> CfgSteamMode;
        internal static ConfigEntry<int> CfgSteamAppIdOverride;

        // ── 内网穿透（Radmin VPN / ZeroTier / Tailscale / frp / 花生壳 …）──
        // 只动物理链路参数，不碰任何同步逻辑。0 = 自动，自动值由 TunnelMode 决定，
        // 所以不打开 TunnelMode 的人拿到的仍然是 0.4.6.23 的那套默认值。
        internal static ConfigEntry<bool> CfgTunnelMode;
        internal static ConfigEntry<int> CfgMtu;
        internal static ConfigEntry<int> CfgJoinPort;
        internal static ConfigEntry<int> CfgDisconnectTimeoutMs;
        internal static ConfigEntry<int> CfgPingIntervalMs;
        internal static ConfigEntry<int> CfgConnectAttempts;
        internal static ConfigEntry<bool> CfgLogLink;
        internal static ConfigEntry<bool> CfgForceDeterministicRandom;
        internal static ConfigEntry<bool> CfgLogTraffic;
        internal static ConfigEntry<KeyCode> CfgHostKey;
        internal static ConfigEntry<KeyCode> CfgJoinKey;
        internal static ConfigEntry<KeyCode> CfgLobbyKey;
        internal static ConfigEntry<KeyCode> CfgSpectateKey;
        internal static ConfigEntry<KeyCode> CfgTeammateKey;
        internal static ConfigEntry<KeyCode> CfgDisconnectKey;
        /// <summary>诊断：自动开一局并进战斗（用来验证敌人编号计数器行为）。</summary>
        internal static ConfigEntry<KeyCode> CfgAutoplayKey;
        internal static ConfigEntry<KeyCode> CfgStatusKey;
        internal static ConfigEntry<KeyCode> CfgSelfTestKey;
        internal static ConfigEntry<KeyCode> CfgAutoPlayKey;
        /// <summary>难度系数：阈值随人数线性增长就是 1.0（原本 5 张 → 两人 10 张、三人 15 张）。</summary>
        internal static ConfigEntry<float> CfgDifficultyCoefficient;
        /// <summary>遭遇：集结窗口最大长度。</summary>
        internal static ConfigEntry<int> CfgEncounterWindowMs;
        /// <summary>遭遇：战斗中有人加入时人数怎么处理。</summary>
        internal static ConfigEntry<string> CfgGroupScaling;
        /// <summary>是否显示队友状态 UI。**开了它，队友的血量就必须同步。**</summary>
        internal static ConfigEntry<bool> CfgShowTeammateStatus;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            // 第一件事：把 BepInEx 的管理器对象钉住。
            // BepInEx 5.4 的 Chainloader.HideManagerGameObject 默认是 false，默认值下游戏会在启动
            // 过程中把这个对象销毁掉（2026-10-25 实测：每帧循环刚开跑、主菜单项刚插上就被销毁，
            // 之后整个插件等于没装）。这里自己做等价处理，不再指望玩家去改 BepInEx 配置。
            HardenManagerObject();

            // 版本号要在握手之前就告诉 Core —— 两端版本不同的话，Transport 会在
            // StartRun / 大厅数据那一步直接拒绝连接，而不是让两人各跑各的。
            CoopSession.CoopVersion = PluginVersion;

            // 这一行必须在最前面：BepInEx 5.4 不会把插件 Awake 抛的异常写进日志，
            // 所以只要它没出现，就说明 Awake 一开始就炸了。
            Log.LogInfo("[Coop] ===== Diceomancer Coop 正在初始化 =====");
            LogEnvironment();
            Ticker.Ensure();
            Log.LogInfo("[Coop] 本版为 Diag04623：Awake 里自己把管理器对象钉住（DontDestroyOnLoad + HideAndDontSave，填补 BepInEx 默认 HideManagerGameObject=false 会被游戏销毁的坑）；自建 DontDestroyOnLoad 驱动（插件对象被销毁时仍保主菜单项与 F12）+ 每帧首次运行留痕 + OnDestroy 明确报错；初始化时记录游戏程序集指纹；主菜单监视第一次跑就说明场景与实例数量；找不到原生卡时把 PauseMenu 字段全列出来；快速SL 显示条件退回「非主菜单」，每次开暂停菜单记一行场景/世界信号；快速SL 只在「真的在一局游戏里」出现（非局内场景一律不显示，并记录原因）；快速SL 按钮在主菜单（原生 isInMainMenu）里不再出现；主菜单项插不上时可按 F12 打开联机界面（后路）；「找不到可克隆的主菜单项」不再静默（会报 MainMenuButton 个数并打一次主菜单层级）；卡面调试截图默认不落盘；卡面调试截图默认不落盘（要抓设 DICE_COOP_CARDSHOT=1，玩家目录不再多出 shot_*.png）；Steam 初始化失败不再静默（房间界面与横幅会说明已退回局域网）；续局（房主建房后两端按「继续游戏」载入各自存档，不进交界地）；快速SL 按钮＝克隆原生暂停菜单卡（外观接近原生），摆在「放弃此局游戏」左两格、原尺寸、文字用守卫钉住；只在原生 isPauseMenuShowing 为真时才显示；删掉了「重载窗口吞一次 SaveGame」的旧拦截（实测它会误吞真实存档）");

            // 双开实测时两个实例会抢同一个 LogOutput.log，所以先挂独立日志。
            // 它内部吞掉所有异常：装不上只是日志混，不能让插件起不来。
            InstanceLog.Install(Log);

            try
            {
                AwakeCore();
            }
            catch (Exception ex)
            {
                Log.LogError("[Coop] 初始化失败（插件将不可用）：" + ex);
            }
        }

        /// <summary>
        /// 等价于 BepInEx 的 Chainloader.HideManagerGameObject = true：
        /// 管理器对象进 DontDestroyOnLoad 并打上 HideAndDontSave，场景切换/游戏清理都带不走它。
        /// </summary>
        private void HardenManagerObject()
        {
            try
            {
                var go = gameObject;
                if (go == null) return;

                bool alreadyHidden =
                    (go.hideFlags & UnityEngine.HideFlags.HideAndDontSave) == UnityEngine.HideFlags.HideAndDontSave;

                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = UnityEngine.HideFlags.HideAndDontSave;

                if (alreadyHidden)
                    Log?.LogInfo("[Coop] ✔ 管理器对象已加固（原本就隐藏着；DontDestroyOnLoad 已确保）");
                else
                    Log?.LogInfo("[Coop] ✔ 管理器对象已加固（原来没隐藏 → 默认配置下游戏正是这样把插件销毁的；现在已补上）");
            }
            catch (System.Exception e)
            {
                Log?.LogWarning("[Coop] ✘ 管理器对象加固失败：" + e.Message);
            }
        }

        private void AwakeCore()
        {
            _devMode = Environment.GetEnvironmentVariable("DICE_COOP_DEV") == "1";

            CfgAutoStart = Config.Bind("1-联机", "AutoStart", false,
                "启动游戏就自动按下面的模式联机。默认关闭，用主菜单「联机游戏」手动开。");
            CfgMode = Config.Bind("1-联机", "Mode", "off", "off / host / client（AutoStart 打开时才生效）");
            CfgJoin = Config.Bind("1-联机", "Join", "127.0.0.1", "client 模式的目标：IP 地址，或 Steam 好友的 LobbyId");
            CfgPort = Config.Bind("1-联机", "Port", LiteNetTransport.DefaultPort, "IP 直连时的 UDP 端口");
            CfgSeed = Config.Bind("1-联机", "RunSeed", 0, "一局的固定随机种子。0 = 主机随机取一个。**两端不需要手动对齐，握手时自动下发**");
            CfgName = Config.Bind("1-联机", "PlayerName", "Player", "显示名");
            CfgUseSteam = Config.Bind("1-联机", "UseSteam", true,
                "true = 走 Steam 好友大厅（需要 STEAM_BUILD 编译 + steam_appid.txt）；false = IP 直连。\n" +
                "这一项和下面的 SteamMode 是**与**关系：任一项关掉就走 IP 直连。");
            CfgSteamMode = Config.Bind("1-联机", "SteamMode", "GameAppId",
                "Steam 联机用哪个身份：\n" +
                "  GameAppId = 游戏自己的 AppId（2501600）。好友列表显示 Diceomancer，邀请稳定。推荐。\n" +
                "  Spacewar  = 借 Valve 的未上架测试项目（480）。你自己和好友都要先执行 steam://install/480。\n" +
                "              适合 GameAppId 下无法创建大厅的情况。见 STEAM.md §3 路 2。\n" +
                "  Off       = 不用 Steam。");
            CfgSteamAppIdOverride = Config.Bind("1-联机", "SteamAppIdOverride", 0,
                "非 0 时覆盖上面的 Steam AppId（高级用法，一般不用动）");

            CfgTunnelMode = Config.Bind("4-穿透", "TunnelMode", false,
                "走内网穿透（Radmin VPN / 蒲公英 / ZeroTier / Tailscale / frp / 花生壳 …）时打开。\n" +
                "它只做三件物理层的事，不改任何同步逻辑：\n" +
                "  MTU 压到 1200 —— 穿透封装吃掉 60~80 字节，1400+ 的大包会静默丢（日志里不报错，只看到卡）\n" +
                "  断线容忍 10s → 20s —— 穿透链路的抖动经常越过 10s 级阈值，然后就被判掉线\n" +
                "  心跳 1000ms → 500ms —— NAT 映射表几分钟不活动就回收，掉的不是包是整条路\n" +
                "⚠ 它不会替你换连接方式：UseSteam 还是得自己改成 false、SteamMode 改成 Off。");
            CfgMtu = Config.Bind("4-穿透", "Mtu", 0,
                "0 = 自动（TunnelMode 开时 1200；关时不覆盖，交给 LiteNetLib 探测）。\n" +
                "填了就按填的值，并关掉自动探测。frp/花生壳 这类多一跳的封装可以试 1100。");
            CfgJoinPort = Config.Bind("4-穿透", "JoinPort", 0,
                "客机要连的 UDP 端口。0 = 跟 Port 一样。\n" +
                "frp / 花生壳 这种端口映射：房主本地仍是 25016，公网暴露的是别的端口，填这里。\n" +
                "也可以直接写进 Join，例如 \"1.2.3.4:25565\" 或 \"xxx.frp.example.com:25565\"。");
            CfgDisconnectTimeoutMs = Config.Bind("4-穿透", "DisconnectTimeoutMs", 0,
                "0 = 自动（TunnelMode 开时 20000；关时 10000 = 0.4.6.23 的行为）");
            CfgPingIntervalMs = Config.Bind("4-穿透", "PingIntervalMs", 0,
                "0 = 自动（TunnelMode 开时 500；关时 1000 = 0.4.6.23 的行为）");
            CfgConnectAttempts = Config.Bind("4-穿透", "ConnectAttempts", 0,
                "0 = 自动（TunnelMode 开时 40；关时 10 = 0.4.6.23 的行为）。首次连接的尝试次数。");
            CfgLogLink = Config.Bind("4-穿透", "LogLink", false,
                "每 5 秒往日志打一行 RTT / MTU / 丢包。对比 Steam 和穿透链路谁更好时打开它 ——\n" +
                "游戏内实测的数字比任何 ping 都准。");

            CfgForceDeterministicRandom = Config.Bind("2-高级", "ForceDeterministicRandom", true,
                "把 UnityEngine.Random / System.Random 重定向到「当前动作的种子流」。\n" +
                "这是**容错**开关：正确做法是游戏逻辑用 ExecutionContext.Rng，但真实项目总有漏网的随机调用，\n" +
                "开着它能避免这类调用直接导致分叉。");

            CfgLogTraffic = Config.Bind("2-高级", "LogTraffic", false, "打印每条网络消息（很吵）");

            CfgDifficultyCoefficient = Config.Bind("2-高级", "DifficultyCoefficient", 1.0f,
                "难度系数：按人数缩放的阈值用它相乘。\n" +
                "  1.0 = 线性（原本「打出 5 张牌怪会主动攻击」→ 两人 10 张、三人 15 张）\n" +
                "  0.8 = 人多了难度略降；0 = 完全不随人数缩放\n" +
                "机制已经写好（DifficultyProfile），数值待你调。");

            CfgShowTeammateStatus = Config.Bind("2-高级", "ShowTeammateStatus", false,                "是否显示队友的血量/手牌数等状态。\n" +
                "⚠ 这个开关就是「队友血量要不要同步」的分界线：\n" +
                "  关闭 = 各自的回血/升级牌纯本地，不进网络（推荐先这样）\n" +
                "  打开 = 必须把队友的血量等改成可见状态，否则 UI 显示的是过期数据\n" +
                "判据见 DESIGN.md §2：需不需要同步，看的是「有没有别人看得见」，不是「属不属于我」。");

            CfgEncounterWindowMs = Config.Bind("2-高级", "EncounterMaxWindowMs", 4000,
                "集结窗口的长度**上限**（毫秒）。\n" +
                "⚠ 实际要不要等、等多久，由 CoopRuntime.GatherPolicy 按「节点类型 + 距离」决定：\n" +
                "   战斗节点等不起（雾在逼近，且不参战的人进不来）→ 建议相邻 1 格内有人才等，窗口 1200ms\n" +
                "   商店/篝火/事件是慢场合 → 建议 2～3 格内有人就等，窗口 3000ms\n" +
                "   没注入策略 → 一律零延迟开打，绝不无条件等待\n" +
                "   这个配置只是上限，防止策略返回离谱的值。\n" +
                "   集结期间游戏层必须拦输入并显示倒计时（CoopRuntime.GatheringHint）。");

            CfgGroupScaling = Config.Bind("2-高级", "GroupScaling", "DynamicRescale",
                "战斗中途有人加入时，人数怎么处理：\n" +
                "  DynamicRescale = 默认。按「已损失生命比例」重新缩放最大生命。\n" +
                "     1 人打，怪 100 血，已损失 30 → 剩 70；B 加入 → 上限 200，剩余缩放到 140。\n" +
                "     ⚠ 缩放的对象**只有**「怪因面对更多人而变强的部分」：最大生命、怪自身的强化。\n" +
                "       不要缩放玩家施加的 buff/debuff（中毒、易伤…）—— 那是玩家的输出成果，\n" +
                "       跟来了几个人无关，缩放它等于二次放大玩家输出。\n" +
                "     纯进攻的敌人意图不需要重新决策；只有特殊意图（如丢炸弹那只怪）要单独处理，\n" +
                "       那件事由带 TargetPeer 的 MonsterAction 解决，与缩放无关。\n" +
                "  LockedSnapshot = 战斗开始后人数不再变，后来的人打自己的独立战斗。\n" +
                "     代码路径更简单，但会浪费一次一起玩的机会。");

            CfgHostKey = Config.Bind("3-热键", "HostKey", KeyCode.F8, "开房（同时打开联机房间界面）");
            CfgJoinKey = Config.Bind("3-热键", "JoinKey", KeyCode.F9, "加入房间（同时打开联机房间界面）");
            CfgLobbyKey = Config.Bind("3-热键", "LobbyKey", KeyCode.F12, "只打开联机房间界面");
            CfgSpectateKey = Config.Bind("3-热键", "SpectateKey", KeyCode.F4, "显示/隐藏观战面板（倒下时自动显示）");
            CfgTeammateKey = Config.Bind("3-热键", "TeammateKey", KeyCode.F11, "显示/隐藏队友状态面板");
            CfgDisconnectKey = Config.Bind("3-热键", "DisconnectKey", KeyCode.F10, "断开");
            CfgAutoplayKey = Config.Bind("3-热键", "AutoplayKey", KeyCode.F7,
                "【诊断】自动新开一局并进主菜单（用来验证敌人编号计数器）。\n" +
                "只用于自测，正常联机不用管它。");
            CfgStatusKey = Config.Bind("3-热键", "StatusKey", KeyCode.F11, "打印详细状态");
            CfgSelfTestKey = Config.Bind("3-热键", "SelfTestKey", KeyCode.F6,
                "自检：算一份本机状态摘要发给队友，两边自动比对并把结果打进日志。");
            CfgAutoPlayKey = Config.Bind("3-热键", "AutoPlayKey", KeyCode.F5,
                "自测：用游戏自己的入口自动打出第一张打得出的手牌（不用鼠标）。");
            StaticReferences.Resolve(new ManualLogSourceShim(Log));
            StaticReferences.ReportCandidates(new ManualLogSourceShim(Log), "RollDice", "Roll", "PlayCard", "UseCard", "EndTurn");

            // 敌人是两端唯一的共享战斗对象（各自的手牌/遗物/血量都是私有的），
            // 所以它是同步层继地图之后的第二块基石。见 PLAN.md §2.7。
            EnemySync.Resolve();
            PlayerStateSync.Resolve();
            RunBootstrap.Resolve();
        CardReplay.Resolve();
        CastSync.Resolve();   // A 方案：队友打出的牌在本机真结算一遍
        RuleSync.Resolve();
        AbandonDialogGuard.Install();
            DeathSync.Resolve();
            ReviveSync.Resolve();
            PresenceSync.Resolve();
            MapMarkers.Resolve();

            _harmony = new Harmony(PluginGuid);
            int n = CoopHooks.InstallAll(_harmony);
        MenuProbe.Install(_harmony);
            CardGuard.Install(_harmony);
            WorldCrashGuard.Install(_harmony);
            StartFlowAudit.Install(_harmony);   // 改骰子崩溃：3D 碰撞体开关 + allPlayerCards 死引用
            LootDiag.Install(_harmony);    // 客机奖励全是 404：把「奖励卡池」在生成那一刻打一行快照（只诊断，不改行为）
            ReplayInteraction.Install(_harmony);   // 重放时不许弹「改成几」界面（用户 m11027）
            IntentionGuard.Install(_harmony);   // 「结束回合」崩：敌人意图的预估伤害 UI 失效时不抛 NRE（用户 m11046）
            EnemyHpSetSync.Install(_harmony);
            NumberChangeWatch.Install(_harmony);  // 骰子改数 = 本地动作窗口（用户 m05905）
            EnemySync.Install(_harmony);          // 怪身上状态层数的写入口（易伤/闪避被削层）   // 骰子改怪血＝「设成 X」事件（用户 m10903：不要差分，直接改目标数值）
            IntentRefreshLeak.Install();        // 同上那个 NRE 的**根因**：销毁意图前把 refresh 委托解绑干净
            ReplaySandbox.Install(_harmony);    // 重放＝演出：不许改本机玩家的血/格挡/能量/牌堆（用户 m11079）
            ReplayRelicSuppress.Install(_harmony);  // 重放时遗物/主动遗物一律不触发、不扣充能（用户 m11217）
            ReplayStateSuppress.Install(_harmony);  // 重放时不许写本机玩家的特殊状态（用户 m11217）
            ReviveSync.Install(_harmony);       // 「复活队友」卡：进篝火克隆一张原生卡，有人倒下才点亮（用户 m02072）
            CombatAlign.Install(_harmony);      // M4：开战前把起点逐项打一行，并让两端重发一次敌人全量（用户 m05138）
            SteamJoin.Install();
            EscClose.Install(_harmony);   // ESC 关房间界面（用户 m00681）
            Log.LogInfo($"[Coop] 已安装 {n} 个 Harmony 补丁");

            if (CfgForceDeterministicRandom.Value) CoopHooks.EnableRandomRedirect(true);

            // 双开自测时两个进程默认共写同一份存档 → IOException: Sharing violation。
            // 设了 DICE_COOP_SAVE_TAG 就把存档挪到 *_{tag} 子目录。
            SaveIsolation.Install(_harmony, Log);
            CoopSave.Load();   // 上一局的种子/章号/节点（没有就是新开一局）

            if (CfgAutoStart.Value) ApplyConfiguredMode();
            else Log.LogInfo("[Coop] 按 F8 开房 / F9 加入 / F12 只看房间界面。");

            // 无人值守自测：开局 → 联机 → 走进战斗 → 各打几张牌 → 比对。
            // 只有设了 DICE_COOP_AUTO=1 才启用，平时完全空转。
            AutoPilot.Init(Log);
            UiDump.Init();
        }

        internal void ApplyConfiguredMode()
        {
            string mode = (CfgMode.Value ?? "off").Trim().ToLowerInvariant();
            try
            {
                if (mode == "host") StartHost();
                else if (mode == "client") StartClient(CfgJoin.Value);
            }
            catch (Exception ex)
            {
                Log.LogError("[Coop] 启动会话失败：" + ex);
            }
        }

        // ── 会话启停 ──────────────────────────────────────────────

        internal void StartHost()
        {
            if (Runtime != null) { Log.LogWarning("[Coop] 已有会话在运行"); return; }

            // 联机存档与单机存档分开（用户 m04389）：联机走 *_Coop，单机仍是原生路径。
            // 放在建房之前 —— 这一刻还没开始任何一局，改目录不会丢东西。
            SaveIsolation.UseCoopFolder();

            ITransport transport = CreateTransport(isHost: true, address: null);
            if (transport == null) return;

            Runtime = new CoopRuntime(transport);
            WireRuntime();
            Runtime.DifficultyCoefficient = CfgDifficultyCoefficient.Value;
            Runtime.EncounterJoinWindowMs = CfgEncounterWindowMs.Value;
            Runtime.GroupScaling = ParseGroupScaling(CfgGroupScaling.Value);
            ApplyVisibilityConfig();
            Runtime.Boot();
            CoopHooks.Bind(Runtime);
            GameAdapterBridge.Install(Runtime);

            if (transport is LiteNetTransport lite)
            {
                Log.LogInfo($"[Coop] 房间已开。把这行告诉队友：{lite.HostAddress}:{lite.HostPort}（也可用 Steam 邀请）");
            }
            Log.LogInfo($"[Coop] runSeed = {Runtime.Random.RunSeed}（两端由握手自动对齐，不需要手动填）");
            SeedOverride = 0;                       // 只顶替这一次建房
            CoopSave.NoteSeed(Runtime.Random.RunSeed);
        }

        internal void StartClient(string target)
        {
            if (Runtime != null) { Log.LogWarning("[Coop] 已有会话在运行"); return; }
            if (string.IsNullOrEmpty(target)) { Log.LogError("[Coop] 没填 Join 目标"); return; }

            // 掉线重连要用它：IP 直连没有大厅号，只能靠这个字符串回去
            Reconnect.LastTarget = target;

            // 客机也要有自己的联机存档目录：它得能点「继续游戏」把本地镜像载回来。
            // 权威状态仍在房主那边，这里只保证"不跟单机存档混在一起"。
            SaveIsolation.UseCoopFolder();

            ITransport transport = CreateTransport(isHost: false, address: target);
            if (transport == null) return;

            Runtime = new CoopRuntime(transport);
            WireRuntime();
            Runtime.DifficultyCoefficient = CfgDifficultyCoefficient.Value;
            Runtime.EncounterJoinWindowMs = CfgEncounterWindowMs.Value;
            Runtime.GroupScaling = ParseGroupScaling(CfgGroupScaling.Value);
            ApplyVisibilityConfig();
            Runtime.Boot();
            CoopHooks.Bind(Runtime);
            GameAdapterBridge.Install(Runtime);
        }

        private static GroupScalingMode ParseGroupScaling(string text)
        {
            if (string.Equals(text, "DynamicRescale", StringComparison.OrdinalIgnoreCase)) return GroupScalingMode.DynamicRescale;
            return GroupScalingMode.LockedSnapshot;
        }

        /// <summary>
        /// 按配置调整可见性。**这是"哪些数据要进网络"的唯一开关点。**
        ///
        /// 队友血量/手牌数默认是 Owner（不同步）。一旦打开队友状态 UI，
        /// 它们就变成 Teammates（必须同步）—— 因为别人的界面在读它们。
        /// </summary>
        private void ApplyVisibilityConfig()
        {
            if (Runtime == null) return;

            if (CfgShowTeammateStatus.Value)
            {
                Runtime.Visible.Set("local.hp", Visibility.Teammates);
                Runtime.Visible.Set("local.gold", Visibility.Teammates);
                Runtime.Visible.Set("local.deck", Visibility.Teammates);
                Runtime.Visible.Set("local.hand", Visibility.Teammates);
                Runtime.Visible.Set("local.relics", Visibility.Teammates);
                Log.LogInfo("[Coop] 队友状态 UI 已开启 → 血量/金币/牌库/手牌/遗物改为需要同步。");
                Log.LogInfo("[Coop] 注意：这一步会把它们从「纯私有」变成「可被别人观察」，动作里必须带上这些数据的变更。");
            }

            Log.LogInfo("[Coop] 当前可见性登记：\n" + Runtime.Visible.Describe());
        }

        /// <summary>
        /// 上一次建传输时走了哪条路、为什么没走成 Steam。
        /// 房间界面把它显示出来 —— 免得「以为在用 Steam，其实已经退回局域网」。
        /// </summary>
        internal static string SteamFallback;

        private ITransport CreateTransport(bool isHost, string address)
        {
            SteamFallback = null;
#if STEAM_BUILD
            string mode = (CfgSteamMode.Value ?? "GameAppId").Trim();
            // 或 -> 与：UseSteam=false 和 SteamMode=Off 现在都真的能关掉 Steam。
            // （老的 || 让 UseSteam=false 被 SteamMode 的默认值吃掉，见本补丁脚本头部说明）
            bool wantsSteam = CfgUseSteam.Value && !mode.Equals("Off", StringComparison.OrdinalIgnoreCase);

            if (wantsSteam && !mode.Equals("Off", StringComparison.OrdinalIgnoreCase))
            {
                uint appId = ResolveSteamAppId(mode);
                if (appId == 0)
                {
                    SteamFallback = "Steam 模式被关掉了（SteamMode=Off）";
                    Log.LogWarning("[Coop] SteamMode=Off，改用 IP 直连");
                }
                else if (!SteamTransport.TryInit(appId))
                {
                    SteamFallback = "Steam 初始化失败（AppId " + appId + "），已退回局域网";
                    Log.LogError($"[Coop] Steam 初始化失败（AppId {appId}），退回 IP 直连。" +
                                 "常见原因：缺少 steam_appid.txt、未登录 Steam、" +
                                 (appId == SteamTransport.AppIdSpacewar ? "未执行 steam://install/480。" : "。"));
                    try { Banner.Show("Steam 不可用，本局改为局域网（端口 " + CfgPort.Value + "）", 5f); }
                    catch { }
                }
                else
                {
                    Log.LogInfo($"[Coop] Steam 模式：{mode}（AppId {appId}）");
                    var steam = new SteamTransport();
                    int hostSeed = SeedOverride != 0 ? SeedOverride : CfgSeed.Value;
                    if (isHost) steam.StartHost(hostSeed, CfgName.Value);
                    else
                    {
                        ulong lobbyId;
                        if (!ulong.TryParse(address, out lobbyId))
                        {
                            Log.LogError($"[Coop] {address} 不是合法的 Steam LobbyId");
                            return null;
                        }
                        steam.JoinLobby(lobbyId, CfgName.Value);
                    }
                    return steam;
                }
            }
#endif
            LiteNetOptions liteOpts = BuildLiteOptions();
            var lite = new LiteNetTransport(liteOpts);
            if (isHost)
            {
                lite.StartHost(CfgPort.Value, SeedOverride != 0 ? SeedOverride : CfgSeed.Value, CfgName.Value);
            }
            else
            {
                // 支持 "host" / "host:port" / "域名:port"
                string joinHost;
                int joinPort;
                SplitJoinTarget(address, out joinHost, out joinPort);
                if (!string.Equals(joinHost, address, StringComparison.Ordinal) || joinPort != CfgPort.Value)
                    Log.LogInfo($"[Coop] 加入目标解析：\"{address}\" → {joinHost}:{joinPort}");
                lite.StartClient(joinHost, joinPort, CfgName.Value);
            }
            return lite;
        }

        /// <summary>
        /// 把 [4-穿透] 那几项配置翻译成传输层参数。
        ///
        /// 约定：配置里 0 = 自动，自动值只由 TunnelMode 决定。
        /// 没打开 TunnelMode 的人拿到的就是 0.4.6.23 那套默认值（10000 / 1000 / 300 / 10 / 探测 MTU）。
        /// </summary>
        internal static LiteNetOptions BuildLiteOptions()
        {
            bool tunnel = CfgTunnelMode != null && CfgTunnelMode.Value;
            var o = new LiteNetOptions();

            int mtu = CfgMtu != null ? CfgMtu.Value : 0;
            if (mtu <= 0) mtu = tunnel ? 1200 : 0;
            if (mtu > 0)
            {
                o.MtuOverride = mtu;
                o.MtuDiscovery = false;   // 我们自己给了值，就别让 LiteNetLib 再探一遍把它盖回去
            }

            int disc = CfgDisconnectTimeoutMs != null ? CfgDisconnectTimeoutMs.Value : 0;
            o.DisconnectTimeoutMs = disc > 0 ? disc : (tunnel ? 20000 : 10000);

            int ping = CfgPingIntervalMs != null ? CfgPingIntervalMs.Value : 0;
            o.PingIntervalMs = ping > 0 ? ping : (tunnel ? 500 : 1000);

            int tries = CfgConnectAttempts != null ? CfgConnectAttempts.Value : 0;
            o.MaxConnectAttempts = tries > 0 ? tries : (tunnel ? 40 : 10);

            o.ReconnectDelayMs = tunnel ? 500 : 300;

            o.LinkLogIntervalMs = (CfgLogLink != null && CfgLogLink.Value) ? 5000 : 0;

            o.Describe = tunnel
                ? ("内网穿透（MTU " + (o.MtuOverride > 0 ? o.MtuOverride.ToString() : "自动")
                   + "，断线容忍 " + o.DisconnectTimeoutMs + "ms）")
                : "局域网 / IP 直连";

            if (tunnel && CfgUseSteam != null && CfgUseSteam.Value)
            {
                Log?.LogWarning("[Coop] ⚠ TunnelMode 开着，但 [1-联机] UseSteam 还是 true —— 本局仍然会走 Steam 大厅。"
                                + "要走穿透，请把 UseSteam 改成 false、SteamMode 改成 Off。");
            }

            return o;
        }

        /// <summary>
        /// 解析「连到哪」。三种写法都认：
        ///   192.168.1.5             → 端口取 JoinPort，否则取 Port
        ///   192.168.1.5:25565       → 端口取 25565
        ///   名字.frp.example.com:25565 → 域名交给 LiteNetLib 做 DNS
        /// </summary>
        internal static void SplitJoinTarget(string target, out string host, out int port)
        {
            host = (target ?? string.Empty).Trim();
            port = (CfgJoinPort != null && CfgJoinPort.Value > 0) ? CfgJoinPort.Value : CfgPort.Value;

            if (host.Length == 0) { host = "127.0.0.1"; return; }

            int colon = host.LastIndexOf(':');
            if (colon <= 0 || colon == host.Length - 1) return;

            int p;
            if (!int.TryParse(host.Substring(colon + 1), out p)) return;
            if (p <= 0 || p > 65535) return;

            string h = host.Substring(0, colon).Trim();
            if (h.Length == 0) return;

            host = h;
            port = p;
        }

        /// <summary>把配置里的模式翻译成 AppId。见 STEAM.md §3。</summary>
        internal uint ResolveSteamAppId(string mode)
        {
            if (CfgSteamAppIdOverride.Value != 0) return (uint)CfgSteamAppIdOverride.Value;
            if (mode.Equals("Spacewar", StringComparison.OrdinalIgnoreCase)) return SteamTransportSpacewar;
            if (mode.Equals("GameAppId", StringComparison.OrdinalIgnoreCase)) return SteamTransportGameAppId;
            return 0;
        }

        // 这两个常量在 #if STEAM_BUILD 之外也要可用，否则非 Steam 构建编不过
        private const uint SteamTransportGameAppId = 2501600u;
        private const uint SteamTransportSpacewar = 480u;

        private void WireRuntime()
        {
            Runtime.OnLog += s =>
            {
                if (CfgLogTraffic.Value || (s.IndexOf('→') < 0 && s.IndexOf('←') < 0)) Log.LogInfo(s);
            };
            Runtime.OnWarning += s => Log.LogWarning(s);
            Runtime.OnError += s => Log.LogError(s);
            // 采逐动作校验和之前先把进战前暂存的 HP 操作回放完（r29 @#282 入场窗口不一致）
            Runtime.BeforeCheckpointSample += EnemySync.FlushPendingHpOpsForSample;

            // 「某人倒下 / 站起来」经**可靠通道**（PeerPresence）报上来 → 立刻并进队友状态镜像，
            // 让回合闸门当场把这一席算成"已结束回合"（用户 m00001：客机独自倒下后房主打出的牌不结算）。
            Runtime.PresenceApplied += PlayerStateSync.OnReliablePresence;
            Runtime.OnDesync += (l, r) =>
            {
                Log.LogError("[Coop] ⚠ 状态分叉！双方完整状态已通过日志交换。请把 LogOutput.log 提交给开发者。");
                Log.LogError($"[Coop] 本地 #{l.Seq} {l.Hash:X16} | 远端 #{r.Seq} {r.Hash:X16}");
            };

            // 整份重对齐：客机放弃补不回来的空洞之后，让所有端把全部状态重推一遍
            CoopResync.Install(Runtime);

            // 自检复用聊天通道 —— 不需要为它加任何新的网络消息类型
            if (Runtime.Session != null)
                Runtime.Session.ChatReceived += (peer, text) => SelfTest.OnChat(peer, text);

            // 不要接管全局随机流。
            //
            // 曾经的思路是"广播种子 → 让两端的 UnityEngine.Random 都走同一条 runSeed 派生的流"，
            // 结果证明这条路是错的：流是有位置的——两端在生成地图之前，UI/粒子/我们自己的代码
            // 消耗随机数的次数根本不同，于是同一个种子在两端落在流的不同位置，地图也就不同
            // （实测 45 个节点里有 36 个类型/后继/坐标不同，房主还多一个 8:3）。
            // 真正的种子在游戏自己手上：CampaignManager 的战役种子 → WorldRandomSeedUtil.GetChapterSeed()
            // → ChapterMapGenerator。把它对齐（SeedGate / RunBootstrap.ApplyCampaignSeed 已经做了）
            // 就够了，多余的接管只会破坏它。
            CoopHooks.EnableWorldRandom(false);
            ConnectionEstablishedAt = CoopClock.Seconds;

            // 这里刻意什么都不弹。
            //
            // 版本号这种东西属于"装机时该确认的事"，写在对外的安装说明里就够了；
            // 屏上闪一串 v0.2.3 / 协议 2 / 我是房主，是给开发者看的，不是给玩家看的。
            // 版本不一致的连接在 Transport 握手阶段就已经被拒了 —— 那件事该由
            // 安装说明保证不发生，而不是靠进游戏之后提醒玩家。
        }

        /// <summary>会话建立时刻（自检/自驾用来判断"是否已过握手"）。</summary>
        private static double _menuTestAt;
        internal static double ConnectionEstablishedAt { get; private set; }

        /// <summary>开发模式（环境变量 DICE_COOP_DEV=1）：只用来开放诊断键，正常游玩是 false。</summary>
        private static bool _devMode;

        internal void Disconnect()
        {
            try { Runtime?.Shutdown(); } catch (Exception ex) { Log.LogWarning("[Coop] 断开时异常：" + ex.Message); }
            Runtime = null;
            CoopHooks.Bind(null);
            GameAdapterBridge.Uninstall();
            Log.LogInfo("[Coop] 已断开");
        }

        // ── 诊断：自动开一局 ──────────────────────────────────────
        //
        // 目的很窄：**验证敌人编号计数器是不是每场战斗重置**。
        // 手动从主菜单点进一局要过好几层界面，所以这里直接调游戏自己的入口
        // `MainMenu.PlayNewGame(bool)` —— 游戏怎么开的局，我们就怎么开。

        internal static class Diagnostics
        {
            /// <summary>
            /// 进游戏：**一律开新局。**
            ///
            /// 曾经为了躲教程和 RelicManager 的空引用，这里优先走 `MainMenu.ContinueGame()`。
            /// 那是错的：ContinueGame 载入的是**上一局的中途存档**，职业、起始遗物、骰子
            /// 全都在存档里 —— 于是职业选择界面根本不出现，而且再初始化一次起始遗物
            /// 就变成 HUD 上两个骰子两个护符。
            ///
            /// 联机必须从"新局 + 选职业"开始（这是用户定的顺序），所以：
            ///   · 只用 `PlayNewGame(false)`，绝不 ContinueGame；
            ///   · 教程由 `TutorialSkipper` 推掉；
            ///   · 存档由 `SaveIsolation` 隔离到 `*_autoA / *_autoB`，玩家的真存档不动。
            /// </summary>
            internal static void AutoplayNewGame(ManualLogSource log)
            {
                try
                {
                    var asm = StaticReferences.GameAssembly();
                    if (asm == null) { log.LogWarning("[Coop][自测] 找不到游戏程序集"); return; }

                    Type menuType = null;
                    foreach (var t in asm.GetTypes())
                        if (t.FullName == "MainMenu") { menuType = t; break; }
                    if (menuType == null) { log.LogWarning("[Coop][自测] 找不到 MainMenu"); return; }

                    var menu = UnityEngine.Object.FindObjectOfType(menuType);
                    if (menu == null)
                    {
                        log.LogWarning("[Coop][自测] 当前场景里没有 MainMenu（可能已经在游戏里了）");
                        return;
                    }

                    const System.Reflection.BindingFlags Any =
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Instance;

                    // 开新局。**不走 ContinueGame** —— 见上面注释。
                    // PlayNewGame 自己会调 SystemManager.SetModeToNewGame() 并载入第一章地图场景，
                    // 也就是"准备房间"；职业选择在那个房间里，符合联机要求的顺序。
                    var play = menuType.GetMethod("PlayNewGame", Any);
                    if (play != null && play.GetParameters().Length == 1)
                    {
                        play.Invoke(menu, new object[] { false });
                        log.LogInfo("[Coop][自测] 已调用 MainMenu.PlayNewGame(false) —— 开新局（会进准备房间选职业）");
                        return;
                    }

                    // 有存档时游戏自己会弹"放弃进度"面板，这里退一步点它的"开始游戏"按钮
                    var clicked = menuType.GetMethod("StartNewGameButtonClicked", Any);
                    if (clicked != null)
                    {
                        clicked.Invoke(menu, null);
                        log.LogInfo("[Coop][自测] 已调用 MainMenu.StartNewGameButtonClicked()");
                        return;
                    }

                    log.LogWarning("[Coop][自测] MainMenu 上没有可用的开局方法");
                }
                catch (Exception ex)
                {
                    log.LogWarning("[Coop][自测] 进游戏失败：" + ex.Message);
                }
            }
        }

        // ── S1 调度隔离（2026-10-23）──────────────────────────────
        //
        // 这 34 个子系统原先是一条串行链：任何一个抛异常，后面的全部不执行。
        // 症状不是崩溃，是"某功能从此不动了"，而且日志里看不出来是谁先挂的。
        //
        // 现在每个各自 try/catch：挂了照样往下跑，并且**点名**是谁挂的、
        // 挂了多少次。前 3 次每次都报，之后每 50 次报一次（防刷屏）。
        //
        // 注意：这里只隔离异常，不改执行顺序、不改各模块自己的节流。
        private static readonly Dictionary<string, int> _tickFails = new Dictionary<string, int>();

        private static void Safe(string name, Action tick)
        {
            try
            {
                tick();
            }
            catch (Exception e)
            {
                int n;
                _tickFails.TryGetValue(name, out n);
                n++;
                _tickFails[name] = n;
                if (n <= 3 || n % 50 == 0)
                {
                    Log.LogError("[Coop] 子系统 " + name + " 抛异常（第 " + n + " 次）：" + e);
                }
            }
        }

        /// <summary>给 /coop 状态用的：哪些子系统挂过、挂了几次。</summary>
        internal static string TickFailSummary()
        {
            if (_tickFails.Count == 0) return "无";
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _tickFails)
            {
                if (sb.Length > 0) sb.Append('、');
                sb.Append(kv.Key).Append('×').Append(kv.Value);
            }
            return sb.ToString();
        }

        // ── 每帧 ──────────────────────────────────────────────────

        private void Update()
        {
            // 插件自己的 Update 和自建的 Ticker 共用同一个帧号：一帧只让一个干活。
            // （朋友那台插件对象被销毁后，插件 Update 彻底不跑，靠 Ticker 兜住主菜单项。）
            if (!Ticker.Claim()) return;
            RunFrame();
        }

        /// <summary>真正的每帧正文（插件 Update 与 Ticker 都走这里）。</summary>
        internal void RunFrame()
        {
            if (!_frameLogged)
            {
                _frameLogged = true;
                Log?.LogInfo("[Coop] 每帧循环已开始（第 " + UnityEngine.Time.frameCount + " 帧）");
            }

            // 看门狗面包屑：每个子系统调用前记一笔，主线程真卡住时日志最后一行就是答案
            // （见 Watchdog.cs；两个整数赋值，开销可以忽略）
            Watchdog.Beat(Watchdog.Update);
            PerfProbe.Begin();
            HeavyFrame.Reset();   // 新的一帧：又有一个"重活"名额
            Watchdog.Install();

            Watchdog.Beat(Watchdog.Pump);
            Runtime?.Pump();

            // ── 玩家会用到的功能一律走游戏自己的界面 ─────────────────────
            // 用户 m05829：「要做到原生游戏的水准，而不是当做 mod，你写 f3 什么的来打开游戏，
            //              完全就是一种廉价的偷懒思想。」
            //
            // 所以：开房 / 加房 / 开始 / 离开 = 主菜单「联机游戏」里的按钮；
            //       队友状态 = 常驻 HUD（不再需要开关）；
            //       倒下后的视角 = 自动切到篝火界面，小游戏是篝火上的一张卡。
            // 下面留下的几个键**只给自测/诊断用**，正常游玩完全不需要按，也不会出现在任何玩家可见的地方。

            if (Input.GetKeyDown(CfgAutoplayKey.Value)) Diagnostics.AutoplayNewGame(Log);
            if (Input.GetKeyDown(CfgSelfTestKey.Value)) SelfTest.Run();
            if (Input.GetKeyDown(CfgAutoPlayKey.Value)) SelfTest.PlayOneCard();
            Safe("DevSkip.Tick", DevSkip.Tick);   // DICE_COOP_DEV=1 时才有：F9 跳关、自动打开游戏自带调试作弊
            // r36：ResolutionTrace 的过期帧提醒（默认关闭时立即返回；只提醒，不删除/不递减/不取消帧）
            Safe("ResolutionTrace.Tick", ResolutionTrace.Tick);
            if (Input.GetKeyDown(CfgStatusKey.Value))
                Log.LogInfo(Runtime?.Describe() ?? "[Coop] 当前没有会话");

            // 开发自测专用（DICE_COOP_DEV=1 才存在）：F8 = 往当前篝火界面加卡片，不走到篝火也能看效果

            // 敌人共享状态：变了就广播（自己节流，1.5 秒一次）
            Watchdog.Beat(Watchdog.EnemyTick);
            Safe("EnemySync.Tick", EnemySync.Tick);

            // 意图 refresh 队列清账：摘掉指向已销毁意图的残留委托（内部 0.5 秒节流）
            Safe("IntentRefreshLeak.Tick", IntentRefreshLeak.Tick);

            // A 方案：回收重放出来的那张"幽灵牌"（结算完要从玩家的牌表里摘掉）
            Watchdog.Beat(Watchdog.CastTick);
            Safe("CastSync.Tick", CastSync.Tick);

            // 出牌的战果上报 / 房主采纳：客人打的牌必须在房主那边落地，否则房主的权威血量会把它覆盖回去
            Safe("CastResultSync.Tick", CastResultSync.Tick);
            Safe("CardGuard.SelfTestTick", CardGuard.SelfTestTick);   // DICE_COOP_GUARD_TEST=1 时复现"改骰子崩溃"，看保护有没有接住

            // 自己的可见状态：字段变了才推（StatePusher），没有周期、没有心跳
            //
            // ★ 2026-10-21 23:3x（用户："性能用最保守、最不可能出 bug 的方式优化"）：
            //   实测这三个周期任务各自 1.2~2.5ms，**偶尔撞在同一帧**就叠出 5~7ms（体感掉帧）。
            //   最保守的做法是**不改它们做什么、只改它们什么时候做**：
            //   一帧最多放一个"重活"进去，其余的顺延到下一帧
            //   （顺延一帧对"变化才发"的模块完全等价：脏标记不会丢）。
            Watchdog.Beat(Watchdog.PlayerState);
            if (HeavyFrame.Take(0))
            {
                Safe("PlayerStateSync.Tick", PlayerStateSync.Tick);
            }
            Safe("RunBootstrap.Tick", RunBootstrap.Tick);
            Watchdog.Beat(Watchdog.NodeDone);
            Safe("NodeDoneSync.Tick", NodeDoneSync.Tick);
            Watchdog.Beat(Watchdog.MapFlow);
            Safe("MapFlowWatch.Tick", MapFlowWatch.Tick);   // 地图/节点完成链路体检 + 两处安全解锁
            Safe("WatchLog.Tick", WatchLog.Tick);
            Safe("DeathSync.Tick", DeathSync.Tick);
            Watchdog.Beat(Watchdog.MapMarkers);
            if (HeavyFrame.Take(2))
            {
                Safe("MapMarkers.Tick", MapMarkers.Tick);
            }
            Safe("MapMarkers.Animate", MapMarkers.Animate);   // 每帧把小人插值挪过去（0.3 秒），不再"先造新的再毁旧的"
            Safe("RequestCast.Tick", RequestCast.Tick);     // M3：被拦下的出牌等房主定序；只有房主确认掉线才本机接管（见 RequestCast.cs）
            Safe("OrderBook.StuckProbe", OrderBook.StuckProbe);
            Safe("ChapterMove.Tick", ChapterMove.Tick); // 解队卡住时点名"队首是哪条命令"
            Safe("RestHooks.Tick", RestHooks.Tick);
            Safe("CareerDiag.Tick", CareerDiag.Tick);   // DICE_COOP_DUMP_CAREERS=1 时打印全部职业资料
            Safe("HomeGate.Tick", HomeGate.Tick);
            Safe("MapTapeFlow.Tick", MapTapeFlow.Tick);   // 地图磁带握手：等回报、刷等待页、超时放行（内部还会 Tick 等待页）
            Safe("RuleSync.Tick", RuleSync.Tick);
            Safe("AscensionSync.Tick", AscensionSync.Tick);   // 脏了才发；新端加入由 StatePusher.ForceAll 兜住
            Safe("SpectatePanel.Tick", SpectatePanel.Tick);
            Watchdog.Beat(Watchdog.TurnGate);
            Safe("TurnGate.Tick", TurnGate.Tick);     // 回合准备：等齐；只对 PeerHealth.Gone 的座位由房主代其表态
            Safe("TurnReadyUi.Tick", TurnReadyUi.Tick);  // 「准备结束」图标（原生 Sprite 克隆，不挡点击）
            Safe("PresenceSync.Tick", PresenceSync.Tick);
            Safe("TeammatePanel.Tick", TeammatePanel.Tick);
            // 0.4.6.34 UI 交付（Gemini）：横幅淡出 + 链路状态/状态位刷新。
            Safe("Banner.Tick", Banner.Tick);
            Safe("LinkStatusHud.SyncFlags", LinkStatusHud.SyncNonLinkFlags);
            Safe("Reconnect.Tick", Reconnect.Tick);
            // SteamJoin.Tick 已删（用户 m04040：收到邀请不自动进房，由玩家自己点「加入房间」）
            Safe("AbandonDialogGuard.Tick", AbandonDialogGuard.Tick);

            // 无人值守自测（环境变量 DICE_COOP_AUTO=1 才动）。默认完全空转。
            Watchdog.Beat(Watchdog.AutoPilot);
            Safe("AutoPilot.Tick", AutoPilot.Tick);
            Watchdog.Beat(Watchdog.LobbyUi);
            Safe("LobbyFlow.Tick", LobbyFlow.Tick);
            Safe("AutoLink.Tick", AutoLink.Tick);      // 仅在 DICE_COOP_AUTOLINK=1 时动：同机双开时代替 Steam 邀请
            Safe("LobbyUI.Tick", LobbyUI.Tick);
            Safe("MainMenuCoopEntry.Tick", MainMenuCoopEntry.Tick);
            Safe("MainMenuCoopEntry.Hotkey", MainMenuCoopEntry.HotkeyTick);   // F12 后路：主菜单按钮没插上也能进联机界面
            Safe("LobbyRoleProbe.Tick", LobbyRoleProbe.Tick);
            if (MenuProbe.Enabled && _menuTestAt <= 0.0) _menuTestAt = CoopClock.Seconds + 6.0;
            if (MenuProbe.Enabled && _menuTestAt > 0.0 && CoopClock.Seconds >= _menuTestAt) { _menuTestAt = -1.0; MenuProbe.SelfTest(); }
            Safe("UiDump.Tick", UiDump.Tick);
            Safe("RandPin.Tick", RandPin.Tick);        // 兜底：不在生成窗口里就别让 ShufflingExtension.rng 还是 TapeRandom（进商店崩的就是它）
            Safe("ProbeShufflerRng", ProbeShufflerRng);    // 诊断：战斗期间 ShufflingExtension.rng 是不是还挂着我们的 TapeRandom
            Watchdog.BeatIdle();   // 这一帧我们全部跑完了（卡住时日志会停在上面某一步，而不是这里）

            // ★ 2026-10-21 23:1x（用户："同一台机器还感觉有延迟，肯定不是网络"）：
            //   把我们这一帧的花销量出来。超过 3 毫秒就记一行（每秒最多一行），
            //   这样"卡顿来自我们的代码"这件事有数据，而不是靠感觉。
            PerfProbe.End();
        }

        /// <summary>
        /// 每帧只放**一个**"重活"（实测 1~2.5ms 的周期任务），用**轮转**分配名额。
        ///
        /// ★ 2026-10-21 23:4x（用户："现在地图上只能看到自己的小人"）：
        ///   第一版是"谁先调用谁占名额"，这会把后面的任务**饿死** ——
        ///   `PlayerStateSync` 排在前面，即使它内部没到期（直接 return），名额也已经被它吃掉，
        ///   于是 `MapMarkers.Tick()` 永远轮不到 ⇒ 克隆体不再 Place() ⇒ 只剩自己的小人。
        ///
        /// 改成按帧号取模轮转：每个槽位每 3 帧必得一次机会（约 50ms），
        /// 对"脏了才发"的模块完全够（只是给它们多几次机会），也不可能有任务被饿死。
        /// </summary>
        internal static class HeavyFrame
        {
            private const int Slots = 3;
            private static int _frame;

            internal static void Reset()
            {
                _frame++;
                if (_frame >= Slots * 100000) _frame = 0;
            }

            internal static bool Take(int slot)
            {
                return (_frame % Slots) == slot;
            }
        }

        /// <summary>每帧耗时探针：只量**我们自己的 Update** 花了多久。</summary>
        internal static class PerfProbe
        {
            /// <summary>
            /// 性能探针开关：**默认关**（`DICE_COOP_PERF=1` 才开）。
            ///
            /// 探针本身有成本（每帧一个 Stopwatch + 分段字典），不能常开着占性能 ——
            /// 用户 2026-10-21 23:2x 明确要求："修好后要把探测写进去的东西去掉"。
            /// 改成开关 = 默认零成本，需要取证时再打开。
            /// </summary>
            internal static readonly bool Enabled =
                string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_PERF"), "1", StringComparison.Ordinal);

            private static readonly System.Diagnostics.Stopwatch Sw = new System.Diagnostics.Stopwatch();
            private static double _nextReport;
            private static float _worstMs;
            private static int _frames;

            internal static void Begin()
            {
                if (!Enabled) return;
                try { Sw.Reset(); Sw.Start(); } catch { }
            }

            internal static void End()
            {
                if (!Enabled) return;
                try
                {
                    Sw.Stop();
                    double ms = Sw.Elapsed.TotalMilliseconds;
                    _frames++;
                    if (ms > _worstMs) _worstMs = (float)ms;

                    double now = CoopClock.Seconds;
                    if (now < _nextReport) return;
                    _nextReport = now + 1.0;

                    if (_worstMs >= 3f)
                    {
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][性能] 本机联机层每帧耗时峰值 " + _worstMs.ToString("0.0") +
                            " ms（最近 " + _frames + " 帧）；分段：" + Prof.Report());
                    }
                    _worstMs = 0f;
                    _frames = 0;
                    Prof.Reset();
                }
                catch { }
            }
        }

        /// <summary>
        /// 分段计时：把"我们这一帧的 5~8ms 到底花在谁身上"量出来。
        /// 用法 `Prof.W("名字"); …; Prof.End();`，每秒汇总一次，按耗时排序取前三。
        /// </summary>
        internal static class Prof
        {
            private static readonly System.Collections.Generic.Dictionary<string, double> Ms =
                new System.Collections.Generic.Dictionary<string, double>();
            private static string _cur;
            private static long _t0;

            internal static void Begin(string name)
            {
                if (!PerfProbe.Enabled) return;          // 探针关着就零成本
                _cur = name;
                _t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            internal static void End()
            {
                if (!PerfProbe.Enabled) return;
                if (_cur == null) return;
                long dt = System.Diagnostics.Stopwatch.GetTimestamp() - _t0;
                double ms = dt * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double old;
                Ms.TryGetValue(_cur, out old);
                Ms[_cur] = old + ms;
                _cur = null;
            }

            internal static void Reset()
            {
                try { Ms.Clear(); } catch { }
            }

            internal static string Report()
            {
                if (Ms.Count == 0) return "无";
                var list = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, double>>(Ms);
                list.Sort((a, b) => b.Value.CompareTo(a.Value));
                var sb = new System.Text.StringBuilder();
                int n = Math.Min(3, list.Count);
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) sb.Append(" / ");
                    sb.Append(list[i].Key).Append(' ').Append(list[i].Value.ToString("0.0")).Append("ms");
                }
                return sb.ToString();
            }
        }

        /// <summary>
        /// 每 30 秒看一次 `Utilities.ShufflingExtension.rng` 的实际类型。
        ///
        /// 为什么要盯它：`ShufflingExtension.Random&lt;T&gt;(list)` 只有一行
        /// `list[rng.Next(list.Count)]`，而**战斗里也在用它**抽卡面动画。
        /// 生成结束后我们必须把它还回游戏自己的实例（`RandPin.RestoreShuffler`）；
        /// 万一没还成功（例如第二次生成没走到 `EndGeneration`），战斗里就会按地图磁带念数 →
        /// 下标越界 → 出牌结算链断掉（打牌卡死/崩溃）。
        /// 这条日志就是那个假设的判决书：战斗里读到 `TapeRandom` = 假设成立。
        /// </summary>
        private static double _rngProbeAt;

        private static void ProbeShufflerRng()
        {
            try
            {
                if (CoopClock.Seconds < _rngProbeAt) return;
                _rngProbeAt = CoopClock.Seconds + 30.0;

                var rt = Runtime;
                if (rt == null || rt.Session == null) return;

                string t = RandPin.CurrentRngType();
                if (t == "TapeRandom" || t == "null")
                {
                    if (!RandPin.PinnedNow)
                        Log?.LogWarning("[Coop][定序] ⚠ ShufflingExtension.rng = " + t +
                                        "（生成窗口已关，本该是游戏自己的实例）—— 战斗里抽动画会越界");
                }
                else if (!_rngProbeSaidOk)
                {
                    _rngProbeSaidOk = true;
                    Log?.LogInfo("[Coop][定序] ShufflingExtension.rng = " + t + "（正常：已还给游戏）");
                }
            }
            catch { /* 诊断代码绝不抛 */ }
        }

        private static bool _rngProbeSaidOk;

        private void OnDestroy()
        {
            // 这一行就是"插件被谁拆了"的证据：有它 ⇒ 每帧循环到此为止。
            // 2026-10-25 朋友那台就是它：初始化成功、Harmony 全在，但对象 0.3~2 秒后没了。
            Log?.LogError("[Coop] ✘ 插件对象被销毁（OnDestroy）——每帧循环到此结束；主菜单项/F12 交给 Ticker 兜底");
            Disconnect();
            LobbyUI.Destroy();
            LoadingGate.Destroy();
            Banner.Destroy();
            _harmony?.UnpatchSelf();
        }

        // ── 给房间界面用的小接口 ─────────────────────────────────

        /// <summary>自己是第几个座位（0 = 房主）。没会话时返回 0。</summary>
        internal static int LocalPeerIndex
        {
            get
            {
                var p = Runtime?.Session?.LocalPeer;
                return p.HasValue ? p.Value.Value : 0;
            }
        }

        /// <summary>「加入房间」要连到哪：配置里的地址，空就本机回环。</summary>
        internal string CfgJoinAddress()
        {
            string s = CfgJoin?.Value;
            return string.IsNullOrEmpty(s) ? "127.0.0.1" : s.Trim();
        }
    }
}
