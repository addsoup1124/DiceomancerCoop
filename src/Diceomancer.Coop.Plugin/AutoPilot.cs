using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 无人值守自测：让两个游戏实例**自己**从主菜单走进一场战斗，各打一张牌，
    /// 然后互相比对状态。
    ///
    /// 为什么要它：验证联机必须"进到战斗里"，而主菜单 → 开局 → 地图 → 战斗
    /// 这一串是要鼠标点的。人点两次还行，反复回归测试就没法做了。
    /// 所以把这段路也写进插件里，用环境变量打开：
    ///
    /// <code>
    /// $env:DICE_COOP_AUTO   = "1"                 # 打开自动驾驶
    /// $env:DICE_COOP_ROLE   = "host"              # host / client
    /// $env:DICE_COOP_PEER   = "127.0.0.1"         # client 连谁
    /// $env:DICE_COOP_PLAY   = "2"                 # 战斗里各打几张牌（默认 2）
    /// $env:DICE_COOP_TAG    = "A"                 # 日志标签，两个实例要不同
    /// </code>
    ///
    /// 设计上的两条硬约束：
    ///
    /// 1. **推进地图只由主机做。** 客户端的 AutoPilot 绝不自己选节点 ——
    ///    那样它会和主机各选一次，等于把"同一次决定"做两遍。
    ///    客户端只管跟着命令镜像走。
    /// 2. **每一步都有超时**，超时就记一行日志并原地等着，绝不无限重试、
    ///    也绝不"猜一个状态"跳过去 —— 卡在哪一步本身就是有用的诊断信息。
    /// </summary>
    internal static class AutoPilot
    {
        private enum Step
        {
            Off,
            WaitMenu,     // 等主菜单出现
            StartRun,     // 调 MainMenu.PlayNewGame
            WaitHome,     // 等准备房间（SmallGameMainMenu）出现
            CareerOpen,   // EnterSubGame(Powers)：打开职业选择
            CareerFill,   // 把 3 颗能量球放进槽
            CareerConfirm,// LeaveSubSmallGame()：就是「确认」
            CareerStart,  // EnterSubGame(Play)：真正开一局
            WaitRun,      // 等这一局真的开起来（地图可用）
            Net,          // 开房 / 加入
            WaitPeer,     // 等另一个实例连上
            WaitConfig,   // （仅客人）等主机把"这一局怎么开"发下来
            WaitGo,       // （仅客人）等主机宣布开局
            Lobby,        // 联机房间：开房/加入、等人、一起点开始
            Travel,       // （仅主机）在地图上往前走，直到进战斗
            WaitBattle,   // 等战斗开始（敌人列表非空）
            Play,         // 各打几张牌
            Settle,       // 等动画结算
            Compare,      // 互发摘要比对
            Done
        }

        private static Step _step = Step.Off;
        private static float _stepSince;
        private static float _nextProbe;
        private static int _played;
        private static int _travels;
        private static object _lastNode;
        private static int _sameNode;

        private static string _role = "host";
        private static string _peer = "127.0.0.1";
        private static int _wantCards = 2;
        private static bool _solo;
        private static bool _soloStarted;
        private static bool _departed;
        private static bool _careerConfirmed;
        private static object _lastPanel;

        private static Type _menuType;

        internal static bool Enabled { get; private set; }

        /// <summary>曾经因为“有真人队友”而熄火过（只报一次日志，之后不再尝试）。</summary>
        private static bool _coopBlocked;

        /// <summary>自测专用：`DICE_COOP_AUTO=force` 时有真人也照常自动驾驶（默认关闭）。</summary>
        private static readonly bool _forceWithPeers = string.Equals(
            Environment.GetEnvironmentVariable("DICE_COOP_AUTO"), "force", StringComparison.OrdinalIgnoreCase);
        private static bool _forceLogged;

        /// <summary>
        /// 联机自查专用：让**客机**也自己在地图上走。
        /// 正常玩法里两端「各自站在自己的节点上」（见位置同步的就绪日志），客机本来就该自己走，
        /// 只是原来的自驾脚本对客机直接跳进 WaitBattle、一步都不走 —— 那样两台永远进不了
        /// 同一场战斗，出牌重放根本没法自查。开启后客机走和房主同一套「固定挑第 0 个邻居 /
        /// 段号最小」的确定性选点，两端地图来自同一份磁带，所以会走到同一个节点。
        /// </summary>
        internal static bool ClientTravels
        {
            get { return Environment.GetEnvironmentVariable("DICE_COOP_AUTO_TRAVEL_CLIENT") == "1"; }
        }

        // ── 反射缓存（找不到就记住"找不到"，别每帧翻 2000 个类型）──
        private static bool _lookedUp;
        private static Type _enemyManagerType;
        private static MethodInfo _getAllEnemy;
        private static object _enemyManager;
        private static Type _mapManagerType;
        private static FieldInfo _mapManagerInstance;
        private static MethodInfo _getCurrentMapNode;
        private static MethodInfo _getNeighbours;
        private static Type _chooseNodeCmdType;

        internal static void Init(ManualLogSource log)
        {
            var autoMode = Environment.GetEnvironmentVariable("DICE_COOP_AUTO");
            if (autoMode != "1" && !string.Equals(autoMode, "force", StringComparison.OrdinalIgnoreCase))
                return;

            var role = Environment.GetEnvironmentVariable("DICE_COOP_ROLE");
            if (!string.IsNullOrEmpty(role)) _role = role.Trim().ToLowerInvariant();

            var peer = Environment.GetEnvironmentVariable("DICE_COOP_PEER");
            if (!string.IsNullOrEmpty(peer)) _peer = peer.Trim();

            var cards = Environment.GetEnvironmentVariable("DICE_COOP_PLAY");
            if (!string.IsNullOrEmpty(cards)) int.TryParse(cards, out _wantCards);
            if (_wantCards < 1) _wantCards = 1;

            _solo = Environment.GetEnvironmentVariable("DICE_COOP_SOLO") == "1";

            Enabled = true;
            SetStep(Step.WaitMenu);
            log?.LogInfo($"[Coop][自驾] 已开启：角色={_role} 对手={_peer} 每方打{_wantCards}张");
        }

        private static void SetStep(Step s)
        {
            _step = s;
            _stepSince = (float)CoopClock.Seconds;
            DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] → {s}（t={_stepSince:F1}s）");
        }

        private static float Age => (float)CoopClock.Seconds - _stepSince;

        internal static void Tick()
        {
            if (!Enabled || _step == Step.Off) return;
            if (_step == Step.Done)
            {
                // 因倒地而停止的自动流程：被队友在篝火救起后必须恢复，不能整局停摆。
                if (_stoppedByDown && !DeathSync.SelfDown && !IsGameOver())
                {
                    _stoppedByDown = false;
                    _battleClearAt = 0;
                    _playActs = 0;
                    if (InBattle()) SetStep(Step.WaitBattle); else SetStep(Step.Travel);
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 已复活，恢复自动流程");
                }
                return;
            }

            // 真人对局里绝不自动驾驶。
            //
            // 2026-10-21 事故：我给自测起的那个实例带着 `DICE_COOP_AUTO=1`，用户以为是自己在打，
            // 结果它每 1.2 秒自动打一张牌，和重放/同步撞在一起把局面卡死，看起来像“玩家出一张普通牌就死”。
            // 现在只要有真人连进来（名单 ≥ 2 人），自动驾驶立刻永久熄火，直到重开进程。
            if (!_coopBlocked)
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt != null && rt.RosterCount >= 2 && _forceWithPeers)
                {
                    if (!_forceLogged)
                    {
                        _forceLogged = true;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][自驾] DICE_COOP_AUTO=force → 房间里已经有 " + rt.RosterCount +
                            " 人，但**照常自动驾驶**（只给自测用，真人联机千万别这么开）");
                    }
                }
                else if (rt != null && rt.RosterCount >= 2)
                {
                    _coopBlocked = true;
                    Enabled = false;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][自驾] 检测到真人队友（" + rt.RosterCount + " 人），自动驾驶已自动关闭 —— " +
                        "自测请用单人（DICE_COOP_SOLO=1），不要和真人同房");
                }
            }
            if (!Enabled) return;

            // Defeat / 通关结算界面出现后，InBattle() 可能仍因为敌人对象还在而返回 true；
            // 必须优先看游戏的 GameOver 标志，立即停手，避免在结算页继续出牌、放音效。
            if (IsGameOver())
            {
                if (_step != Step.Done)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 检测到游戏结束/结算，停止自动出牌");
                    SetStep(Step.Done);
                }
                return;
            }
            if (DeathSync.SelfDown)
            {
                if (_step != Step.Done)
                {
                    _stoppedByDown = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 本端已倒下，停止自动出牌/结束回合");
                    SetStep(Step.Done);
                }
                return;
            }

            // 每 0.4 秒探一次场景，别每帧 FindObjectOfType
            if (CoopClock.Seconds < _nextProbe) return;
            _nextProbe = (float)CoopClock.Seconds + 0.4f;

            // 至尊骰等“选一个数字”效果：AutoPilot 只负责替测试玩家点中敌方血量，
            // 实际数值写入仍由游戏自己的 ChosenARNumber → SubmitChangeRNumber 执行。
            if (TryResolveNumberChoice()) return;
            if (TryResolveSmallGamePick()) return;
            if (TryResolveGenericPickCard()) return;
            if (TryResolveRestChoice()) return;
            if (TryResolveStoreChoice()) return;

            try
            {
                // 界面挡在路上时先处理掉，否则下面的每一步都会被它卡住：
                // 宝物（Loot.LootManager）和事件（Story.StoryManager）是两个不同的界面，长得却很像。
                // 立绘对话（TachiEDialogue）排在最前面 —— 它一出现，地图就完全不响应，
                // 实测鼠标点一下面板就能推过去，插件点不了屏，所以直接给它 set result。
                if (DialogueSkipper.Tick()) return;
                if (LootClicker.Tick()) return;
                if (TutorialSkipper.Tick()) return;
            if (StoryClicker.Tick()) return;

                // 单人自查：职业确认完、人还站在准备房间里 → 替自己按「出发」（那把剑）。
                //
                // 为什么放在开关之前、而不是放在 TickLobby 里：确认职业之后流程会直接跳到
                // `Travel`，TickLobby 的那段根本轮不到执行 —— 之前"选了职业却一直站在原地"
                // 就是这么来的（不是调用失败，是这段代码从来没跑到）。
                //
                // 判据用"准备房间还在不在"，**不能用 `MapReady()`**：准备房间里
                // `GetCurrentMapNode()` 就已经非空，那样会永远认为"已经进图了"。
                if (_solo && _careerConfirmed && !_departed &&
                    CareerPicker.HomeRoom() != null && TryDepartOnce()) return;

                switch (_step)
                {
                    case Step.WaitMenu: TickWaitMenu(); break;
                    case Step.StartRun: TickStartRun(); break;
                    case Step.WaitHome: TickWaitHome(); break;
                    case Step.CareerOpen: TickCareerOpen(); break;
                    case Step.CareerFill: TickCareerFill(); break;
                    case Step.CareerConfirm: TickCareerConfirm(); break;
                    case Step.CareerStart: TickCareerStart(); break;
                    case Step.WaitRun: TickWaitRun(); break;
                    case Step.Net: TickLobby(); break;
                    case Step.WaitPeer: TickLobby(); break;
                    case Step.WaitConfig: TickLobby(); break;
                    case Step.WaitGo: TickLobby(); break;
                    case Step.Lobby: TickLobby(); break;
                    case Step.Travel: TickTravel(); break;
                    case Step.WaitBattle: TickWaitBattle(); break;
                    case Step.Play: TickPlay(); break;
                    case Step.Settle: TickSettle(); break;
                    case Step.Compare: TickCompare(); break;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 某一步出错：" + ex.Message);
            }
        }

        // ── 各步 ─────────────────────────────────────────────────

        private static void TickWaitMenu()
        {
            if (FindMenu() == null)
            {
                if (Age > 3f) SetStep(Step.StartRun); // 已经在游戏里（比如热重载），直接往下走
                return;
            }
            SetStep(Step.StartRun);
        }

        private static void TickStartRun()
        {
            // 主菜单一出现就直接开房间 —— **不再自己 PlayNewGame**。
            // 进准备房间这一步由 LobbyFlow 在"两人都在 + 房主点开始"之后统一做，
            // 否则又会出现"一边已经进游戏、另一边还在主菜单"的错位。
            var menu = FindMenu();
            if (menu == null)
            {
                if (Age > 1f) SetStep(Step.Lobby); // 已经在游戏里（例如热重载）
                return;
            }

            SetStep(Step.Lobby);
        }

        /// <summary>
        /// 玩家在主菜单点了「联机游戏」。
        ///
        /// 这里只把状态机挪到房间那一步 —— 界面已经由点击动作打开了，
        /// 不能再 `LobbyFlow.Open()` 一遍（会重复计数），也不许顺手替玩家开一局。
        /// </summary>
        internal static void NoteLobbyFromMenu()
        {
            if (!Enabled) return;
            _lobbyOpened = true;
            SetStep(Step.Lobby);
        }

        private static bool _startCalled;

        private static void TickWaitHome()
        {
            var room = CareerPicker.HomeRoom();

            // 这里**不能**用 MapReady() 当作"已经开局"的捷径：准备房间刚加载出来的那几秒
            // MapManager 就已经有过期数据了，会让我们以为已经在局里、从而跳过选职业。
            // 正确判据只有一个 —— 准备房间在不在。
            if (room == null)
            {
                if (!_homeWarned && Age > 20f)
                {
                    _homeWarned = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 20 秒了还没看到准备房间，继续等；" +
                        $"职业模块可用={CareerPicker.Ready}");
                }
                if (Age > 60f)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 等了 60 秒没进准备房间，停在这里等人工处理");
                    SetStep(Step.Done);
                }
                return;
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 到准备房间了：" +
                (_role == "client" ? "先联机，进房间后按主机的职业选" : "先选职业，再开房间等人"));

            // 客人不自己开一局：先进房间连上主机，等主机说"用三个什么颜色、什么时候开"。
            if (_role == "client" && !_solo) { SetStep(Step.Lobby); return; }

            SetStep(Step.CareerOpen);
        }

        private static bool _homeWarned;

        private static void TickCareerOpen()
        {
            // ★ 2026-10-24（用户 m03925）：不做判断、不留开关 —— 直接把"打开职业选择"这个动作删掉。
            //   职业选择面板只能由玩家自己按「准备」打开（原生行为）。自动驾驶到这里就停下。
            SetStep(Step.WaitHome);
        }

        private static bool _filled;
        private static int _careerOpens;

        private static void TickCareerFill()
        {
            // ★ 2026-10-24（用户 m03960）：替玩家挑职业/按确认的动作已删除。
            SetStep(Step.WaitHome);
        }

        private static void TickCareerConfirm()
        {
            if (Age > 0.5f && !_confirmed)
            {
                _confirmed = true;
                _readySent = false;
                var panel = CareerPicker.Panel(CareerPicker.HomeRoom());

                // 面板已经关了 = 之前那次确认其实已经生效，别再重填重确认一遍。
                if (panel == null)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 职业面板已经关了，当作已确认");
                }
                else
                {
                    string note;
                    if (CareerPicker.Confirm(panel, out note))
{
                            _careerConfirmed = true;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] " + note);
                        }
                    else
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 确认没成：" + note + "，再填一次");
                        _filled = false;
                        _confirmed = false;
            _readySent = false;
                        SetStep(Step.CareerFill);
                        return;
                    }
                }
            }

            if (Age > 2.5f)
            {
                // 职业定了 → 打开联机房间。主机在里面等队友，客人进去连上。
                //
                // 注意：`DICE_COOP_STOP_AT=career`（测进阶）**不在这里**停 ——
                // 房主必须先开房间，客人才进得来；真正该停的地方是"两边都在准备房间、
                // 职业都确认完、正要一起进图"那一刻，那一步归 `LobbyFlow`（见那里的
                // `AutoPilot.StopAtCareer` 分支）。
                SetStep(Step.Lobby);
            }
        }

        private static bool _confirmed;
        private static bool _playCalled;

        /// <summary>
        /// 测“进阶以房主为准”专用：**停在选完职业**，不替玩家开房间、也不替玩家按「出发」。
        ///
        /// 用户 m03142 原话：「脚本得修改一下，停在选完职业，毕竟要我手操不同的进阶然后进入游戏」。
        /// 原因是进阶（右上角那个数字）是**进图前**在准备房间手动设的，自动脚本要是一路开到底，
        /// 就没有机会让两侧设成不同的值 —— 而这一局测的正是“两侧不一样时会不会被拉平”。
        ///
        /// 打开方式：`DICE_COOP_STOP_AT=career`（`tools\dualtest.ps1` 默认就带这个变量）。
        /// </summary>
        internal static bool StopAtCareer
        {
            get
            {
                var v = Environment.GetEnvironmentVariable("DICE_COOP_STOP_AT");
                return !string.IsNullOrEmpty(v) && v.Trim().Equals("career", StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void TickCareerStart()
        {
            var room = CareerPicker.HomeRoom();

            // 房间没了 = 已经离开准备房间（进去了，或者场景被关了）。
            // 注意**不能**用 MapReady() 直接当"已经开局"：准备房间里
            // GetCurrentMapNode() 就已经非空，那样会永远开不了局。
            if (room == null)
            {
                if (_playCalled || MapReady())
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 已经离开准备房间，进局了");
                    SetStep(Step.Travel);
                }
                else
                {
                    SetStep(Step.WaitHome);
                }
                return;
            }

            // ★ 2026-10-24（用户 m03925）：替玩家按「出发」的动作已删除。

            if (Age > 6f)
            {
                // 没进去就退回去重来一次，别死等
                _careerOpens++;
                if (_careerOpens > 3)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 点了几次开局都没进游戏，停在这里");
                    SetStep(Step.Done);
                    return;
                }
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 还没进游戏，重走一遍职业选择");
                _filled = false;
                _confirmed = false;
            _readySent = false;
                _playCalled = false;
                CareerPicker.ForgetRoom();
                SetStep(Step.CareerOpen);
            }
        }

        private static void TickWaitRun()
        {
            if (MapReady())
            {
                SetStep(Step.Lobby);
                return;
            }
            if (Age > 90f)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 等了 90 秒也没进到地图，停在这里等人工处理");
                SetStep(Step.Done);
            }
        }

        private static bool _readySent;
        private static bool _lobbyOpened;
        private static bool _autoFilled;
        private static bool _autoConfirmAtSet;
        private static bool _autoStartTried;
        private static bool _autoCareerOpened;
        private static float _autoConfirmAt;

        /// <summary>
        /// 自驾在联机这一段里的全部职责：**替玩家按按钮**，绝不替玩家决定状态。
        ///
        /// 真正的顺序和关卡都在 <see cref="LobbyFlow"/> 里，这里只做三件事：
        ///   · 没连上 → 开房 / 加入（等于点界面上那两个按钮）
        ///   · 两人都在、房主站着 → 点「开始游戏」（= `LobbyFlow.RequestStart`）
        ///   · 职业面板出来了 → 替这一侧填球并点「确认」
        ///
        /// 什么时候该往下走一律由 LobbyFlow 读真实界面状态决定，
        /// 所以"队友没就位就自己开局"这种事不会再发生。
        /// </summary>
        private static void TickLobby()
        {
            var rt = DiceCoopPlugin.Runtime;

            if (!_lobbyOpened)
            {
                _lobbyOpened = true;
                LobbyFlow.Open();
                DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 打开联机房间界面");
            }

            // 已经进游戏了 → 交给后面的步骤
            if (LobbyFlow.Started)
            {
                LobbyFlow.Close();
                SetStep(Step.Travel);
                return;
            }

            // 1) 连接
            if (rt == null)
            {
                if (Age > 2f)
                {
                    if (_role == "client" && !_solo) LobbyFlow.JoinRoom();
                    else LobbyFlow.HostRoom();
                }
                return;
            }

            int peers = rt.Session?.PlayerCount ?? 0;

            // 仅本地双开自动化测试：正常游玩仍由玩家自己按「开始游戏」。
            // 旧的双开脚本依赖这一步把两人送进职业房间；没有它 AutoPilot 会永远停在房间界面。
            if (_role == "host" && !_solo && peers >= 2 && !LobbyFlow.Started &&
                !_autoStartTried &&
                Environment.GetEnvironmentVariable("DICE_COOP_AUTOSTART") == "1")
            {
                _autoStartTried = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] DICE_COOP_AUTOSTART=1：代按「开始游戏」");
                LobbyFlow.RequestStart();
                return;
            }

            // 2) 单人自查：没人也要能走完整条路
            //    注意判据不能是 `Phase == Idle` —— 一开房 Phase 立刻变成 Waiting，
            //    那样就永远不会替自己按「开始游戏」，自驾会一直停在房间界面（实测踩过）。
            if (_solo)
            {
                if (!_soloStarted && !LobbyFlow.Started && Age > 2f)
                {
                    _soloStarted = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 单人自查：替自己点「开始游戏」");
                    LobbyFlow.StartSolo();
                }
            }
            // 3) ★ 2026-10-24（用户 m03925）：替房主点「开始游戏」的动作已删除。
            //    开始游戏只能由玩家自己点（客户端的"请房主开始"是另一条网络消息，不在这里）。

            // 4) 职业面板：替这一侧填球 + 确认（客人由 LobbyFlow 按房主三色填）
            var room = CareerPicker.HomeRoom();
            var panel = room != null ? CareerPicker.Panel(room) : null;

            // 4.5) 单人自查：职业确认完了、人还站在准备房间里 → 替他按「出发」
            //      （`SmallGameMainMenu.LeaveHomeAndNewRoundGameInitialize` 就是那把剑）
            if (_solo && _careerConfirmed && !_departed && room != null)
            {
                _departed = true;
                if (ClickDepart(room)) DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 单人自查：替自己按「出发」");
            }

            if (panel != null) _lastPanel = panel;
            if (panel == null) return;

            // 仅本地双开自动化测试：旧脚本会替玩家按「准备」打开职业选择；
            // 这个动作同样在正常游玩里被删除。没有它面板存在但能量球全部未激活。
            if (Environment.GetEnvironmentVariable("DICE_COOP_AUTOSTART") == "1" &&
                !_autoCareerOpened && !_careerConfirmed)
            {
                _autoCareerOpened = true;
                if (CareerPicker.EnterSubGame(room, "Powers"))
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] DICE_COOP_AUTOSTART=1：打开职业选择面板");
                    return;
                }
                _autoCareerOpened = false;
            }

            if (!_autoFilled)
            {
                _autoFilled = true;
                string note = "";
                bool ok;
                // 自动化测试（DICE_COOP_AUTO=force）：两端各挑不同颜色组合，避免同职业同种子同路线；
                // 正常联机仍保持原逻辑：客机跟房主三色。
                bool autoTest = Environment.GetEnvironmentVariable("DICE_COOP_AUTO") == "force";
                if (_role == "client" && !_solo && !autoTest)
                    ok = RunSync.ColorsArrived && CareerPicker.FillWith(panel, RunSync.HostColors, out note);
                else
                    ok = CareerPicker.Fill(panel, out note);

                DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 选职业：" + note);
                if (!ok) { _autoFilled = false; return; }

                _autoConfirmAt = (float)CoopClock.Seconds + 1.2f;
                _autoConfirmAtSet = true;
                return;
            }

            if (_autoConfirmAtSet && CoopClock.Seconds >= _autoConfirmAt)
            {
                _autoConfirmAtSet = false;
                string note;
                if (CareerPicker.Confirm(panel, out note))
{
                        _careerConfirmed = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 点确认：" + note);
                    }
                else
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 确认没成：" + note + "，重新填一次");
                    _autoFilled = false;
                }
            }
        }

        /// <summary>只有主机走这一步 —— 客户端跟着镜像走，不自己选节点。</summary>
        /// <summary>命令队列状态：卡在"忙"上时，任何旅行/结束回合命令都进不了队，看上去就像界面不响应。</summary>
        /// <summary>
        /// 命令队列现在是不是闲的（没有正在执行的命令、队列也是空的）。
        /// 用户 m07874 指出的问题：画面上还在打怪，脚本却已经把「移动」命令压进去了 ——
        /// 命令构造即入队，所以只要队列不空就绝对不能发新命令。
        /// </summary>
        private static bool CommandIdle()
        {
            try
            {
                var h = StaticReferences.CommandHandlerInstance?.Invoke();
                if (h == null) return true;

                var t = h.GetType();
                const System.Reflection.BindingFlags Any =
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance;

                var m = t.GetMethod("GetIsCommandBusy", Any);
                if (m != null && m.Invoke(h, null) is bool busy && busy) return false;

                var qf = t.GetField("CommandQueue", Any);
                if (qf != null && qf.GetValue(h) is System.Collections.IList q && q.Count > 0) return false;

                return true;
            }
            catch { return true; }
        }

        /// <summary>
        /// 现在能不能"再走一步"：不在战斗、命令队列闲、没有模态界面挡着。
        /// 每次发移动命令之前都要过这一关，发之前再判一次（0.4 秒里状态会变）。
        /// </summary>
        private static bool CanTravelNow()
        {
            if (InBattle()) return false;
            if (!CommandIdle()) return false;
            if (StoryClicker.InStory()) return false;
            if (LootClicker.Blocking()) return false;
            if (DialogueSkipper.Busy()) return false;
            return true;
        }

        private static string HandlerState()
        {
            try
            {
                var h = StaticReferences.CommandHandlerInstance?.Invoke();
                if (h == null) return "没有 PlayerCommandHandler";

                var t = h.GetType();
                object busy = null;
                var m = t.GetMethod("GetIsCommandBusy",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance);
                if (m != null) busy = m.Invoke(h, null);

                int count = -1;
                string names = "";
                var qf = t.GetField("CommandQueue",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance);
                if (qf != null)
                {
                    var q = qf.GetValue(h) as System.Collections.IList;
                    count = q?.Count ?? -1;
                    if (q != null)
                    {
                        var sb = new System.Text.StringBuilder();
                        for (int i = 0; i < q.Count && i < 8; i++)
                        {
                            sb.Append(q[i]?.GetType().Name ?? "null").Append(' ');
                        }
                        names = sb.ToString().Trim();
                    }
                }
                return $"忙={busy} 队列={count} [{names}]";
            }
            catch (Exception ex) { return "读了失败：" + ex.Message; }
        }

        private static void TickTravel()
        {
            if (_role == "client" && !ClientTravels)
            {
                // 客户端也进 WaitBattle，只是什么都不做，纯等主机把战斗带过来
                if (InBattle()) SetStep(Step.WaitBattle);
                else if (Age > 1f) SetStep(Step.WaitBattle);
                return;
            }

            if (InBattle()) { SetStep(Step.WaitBattle); return; }

            // 地图生成本身不保证两端一致（各跑各的随机器），所以走之前先把整张图推给同伴。
            // 同一章只会推一次，见 MapSync.PushIfNeeded 里的去重。
            // 客机自己跑自查（DICE_COOP_AUTO_TRAVEL_CLIENT=1）时绝不能反向推图，图只由房主发。
            if (_role != "client") MapSync.PushIfNeeded(false, "出发前");

            // 上限从 12 提到 40：这一局实测走到第 12 格还是空地（6000 段一开始全是商店/篝火），
            // 12 步就放弃等于永远打不到怪，出牌那条链路根本没机会跑。40 步足够撞上第一个敌人。
            if (_travels >= 40)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 走了 40 步还没进战斗，停在这里");
                SetStep(Step.Done);
                return;
            }

            if (Age < 2.5f) return; // 给一次移动留出动画时间

            // 上一步点了节点但人没动 —— 说明有模态界面（宝物/事件/商店）挡着，
            // 这时候继续狂点只会堆一串同样的命令、把日志刷满，还会让同步层误以为在推进。
            // **动一步之前先看状况**（用户 m07874 的要求）：战斗没结束、命令队列还没空、
            // 或者有模态界面挡着，就一步都不许走 —— 画面上还在打怪时压进去的移动命令
            // 会排在战斗后面，看起来就是"人没出来却已经强制移动了"。
            if (!CanTravelNow())
            {
                if (_travelBlockLogged++ % 15 == 0)
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 先不动：战斗=" + InBattle() +
                                                " 敌人数量=" + EnemyCount() +
                                                " 命令队列=" + HandlerState());
                return;
            }

            object now = CurrentNode();
            if (now != null && ReferenceEquals(now, _lastNode))
            {
                _sameNode++;
                if (_sameNode == 3)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 连着 3 次节点没变，可能有界面挡着，放慢重试");
                    // 把当时的界面状态一次性记下来，省得为了看一眼再开一个游戏
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] 挡路诊断：事件={StoryClicker.InStory()} " +
                                                $"对话={DialogueSkipper.Busy()} 宝物={LootClicker.Blocking()}");
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 对话状态：" + DialogueSkipper.DebugState());
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 命令队列：" + HandlerState());
                    UiDump.Dump("节点不前进");
                }
                if (Age < 8f) return;
            }
            else
            {
                _sameNode = 0;
            }

            // 发命令前再判一次：这 0.4 秒里可能刚好进战斗
            if (!CanTravelNow()) return;

            if (!TravelOnce())
            {
                if (Age > 20f)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 地图上找不到能走的节点");
                    SetStep(Step.Done);
                }
                return;
            }

            _lastNode = now;
            _travels++;
            SetStep(Step.Travel);
        }

        private static int _travelBlockLogged;

        private static void TickWaitBattle()
        {
            // 连续两次探到"有怪"才认定进了战斗：怪刚生成的那一两帧状态还不稳，
            // 以前直接判一次就跳走，导致"战斗在打、脚本已经在走下一格"（用户 m07874）。
            if (InBattle())
            {
                var rt = DiceCoopPlugin.Runtime;
                int roster = rt?.RosterCount ?? 1;
                // 同一个节点的战斗才是共享战斗；主机先到节点时不能先打怪，
                // 否则客机还在路上，进战后血量/怪物状态会被判分叉。
                if (roster > 1 && BattleScope.PlayersHere() > 1 && BattleScope.CountWithMe < BattleScope.PlayersHere())
                {
                    _battleSeenAt = 0;
                    if (!_battleTeamWaitLogged)
                    {
                        _battleTeamWaitLogged = true;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 已进战斗，等队友到同一场再开始：" +
                                                     BattleScope.CountWithMe + "/" + BattleScope.PlayersHere() + " 人");
                    }
                    return;
                }
                _battleTeamWaitLogged = false;
                if (++_battleSeenAt >= 2 && Age > 1f) SetStep(Step.Play);
                return;
            }
            _battleSeenAt = 0;
            _battleTeamWaitLogged = false;
            if (Age > 60f)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 等了 60 秒没进战斗");
                SetStep(Step.Done);
            }
        }

        private static int _battleSeenAt;
        private static int _battleClearAt;
        private static bool _stoppedByDown;
        private static bool _battleTeamWaitLogged;

        private static void TickPlay()
        {
            // 打完为止：能打牌就打牌，打不出来就点「结束回合」，直到场上没怪。
            // 每一步都先看状态（命令队列闲不闲），不硬塞命令。
            bool clear = !InBattle();
            if (clear) _battleClearAt++; else _battleClearAt = 0;

            if (clear && _battleClearAt >= 2)
            {
                DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] 这一场打完了（出牌 {_played} 次，结束回合 {_turnsEnded} 次）");
                _playActs = 0;
                SetStep(Step.Settle);
                return;
            }

            if (_playActs > 600)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 打了 600 次还没打死，停在这里（可能卡住了）");
                SetStep(Step.Done);
                return;
            }

            // 已经替这一端按过「结束回合」：等待回合闸门/敌人回合推进，避免每 1.2 秒重复提交。
            if (_endTurnRequested)
            {
                if (TurnGate.Waiting) return;
                if (CoopClock.Seconds < _nextEndTurnAt) return;
                _endTurnRequested = false;
            }

            if (Age < 1.2f || !CommandIdle()) return;

            _playActs++;
            // 第 16 轮：主动遗物（至尊骰）——在出牌前用游戏自己的 TryActiveRelic 点火。
            // 只有 RelicMainType.Active 且满充能的遗物能主动用；它的效果是让玩家选一个 RNumber 改成骰值，
            // 选数本身由 TryResolveNumberChoice → SelfTest.ChooseNumberByOutcome 按真实结算推演决定。
            if (TryActivateRelicBeforePlay()) return;
            // 出牌与能量转换进入同一次枚举（回合内小搜索）：普通牌能直接打就选收益最大的序列；
            // 若某个转换能让原本打不出的牌打出来、且整回合收益更高，规划器会先执行转换。
            // 至尊骰不进入普通牌最优解枚举，仍作为独立工具牌在规划后单独使用。
            bool planned = SelfTest.PlanAndAct();
            if (planned)
            {
                _played++;
                SetStep(Step.Play);
                return;
            }
            // 规划好的出牌被 TryToUseCard 拒绝（如 AI 费用/目标/悬停瞬间状态不对）时，
            // 不要马上点结束回合：等 0.9 秒重试，连续失败 3 次才当作真的打不出（SelfTest.Outcome 的 _outcomeCastFails）。
            if (SelfTest.OutcomeCastRetryPending)
            {
                SetStep(Step.Play);
                return;
            }
            if (TryPlayUtilityDice())
            {
                _played++;
                SetStep(Step.Play);
                return;
            }

            // 规划器没有可执行动作（没牌 / 没能量 / 转换也无法产生收益）→ 结束回合
            if (EndTurn())
            {
                _turnsEnded++;
                _endTurnRequested = true;
                _nextEndTurnAt = (float)CoopClock.Seconds + 2.5f;
            }
            SetStep(Step.Play);
        }

        private static int _playActs;
        private static int _turnsEnded;
        private static bool _endTurnRequested;
        private static float _nextEndTurnAt;
        private static double _nextDicePrecheckAt;
        private static string _lastDicePrecheckNote = "";

        /// <summary>
        /// 至尊骰保留为工具牌：不进入普通牌的最优解枚举，但在没有普通牌能出、
        /// 或敌人血量较高值得削血时单独使用。真正选数仍由 TryResolveNumberChoice 处理。
        /// </summary>
        private static bool TryPlayUtilityDice()
        {
            try
            {
                var cm = GameSingleton("Combat.CardManager");
                var cmType = cm?.GetType();
                if (cmType == null) return false;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var hand = cmType.GetField("cardHand", Any)?.GetValue(cm) as IList;
                if (hand == null || hand.Count == 0) return false;
                var check = StaticReferences.GameAssembly()?.GetType("Combat.CardManager")
                    ?.GetMethod("TryToUseCard", Any);
                if (check == null) return false;
                foreach (var card in hand)
                {
                    if (card == null) continue;
                    if (!string.Equals(CastSync.SoName(card), "Card_Dice", StringComparison.OrdinalIgnoreCase)) continue;
                    var canPay = card.GetType().GetMethod("CheckCanBePlayed", Any, null, new[] { typeof(bool) }, null);
                    if (canPay != null)
                    {
                        var pay = canPay.Invoke(card, new object[] { false });
                        var okField = pay?.GetType().GetProperty("CanBePaid")?.GetValue(pay)
                                      ?? pay?.GetType().GetField("CanBePaid")?.GetValue(pay);
                        if (okField is bool ok && !ok) continue;
                    }
                    // r18 的教训：不能「能打就打」。先用同一套真实结算推演看这张至尊骰是否存在严格更优的改数目标；
                    // 例如敌人只剩 2 血时掷骰 1..6（期望 3）只会把血改高，就不该打出去。
                    if (CoopClock.Seconds < _nextDicePrecheckAt) continue;
                    _nextDicePrecheckAt = CoopClock.Seconds + 2.5;
                    string preDetail;
                    if (!SelfTest.DiceCardWouldImprove(DiceCoopPlugin.Log, card, out preDetail))
                    {
                        var note = "skip:" + preDetail;
                        if (_lastDicePrecheckNote != note)
                        {
                            _lastDicePrecheckNote = note;
                            DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 工具牌：至尊骰当前没有更优的改数候选，暂不打｜" + preDetail);
                        }
                        continue;
                    }
                    _lastDicePrecheckNote = "";
                    if (check.Invoke(cm, new[] { card }) is bool used && used)
                    {
                        DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 工具牌：至尊骰单独使用（不参与普通牌评分）");
                        return true;
                    }
                }
            }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 至尊骰工具牌使用失败：" + ex.Message); }
            return false;
        }

        // 选数交互的防连点冷却（只约束 AutoPilot 的测试点击，不是游戏状态判据）。
        private static double _nextNumberChoiceAt;

        /// <summary>
        /// 自动测试用：遇到至尊骰的「选数字」交互时，选一个敌方 HealthPointRNumber 作为目标，
        /// 让游戏自己把数值改成牌面指定的 X。只对 AutoPilot 开启的测试进程生效。
        /// </summary>
        private static bool TryResolveNumberChoice()
        {
            try
            {
                if (CoopClock.Seconds < _nextNumberChoiceAt) return false;
                var mgr = GameSingleton("RollNumber.RollNumberManager");
                if (mgr == null) return false;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var mgrType = mgr.GetType();
                var choosing = mgrType.GetProperty("isInChoosingNumberMode", Any)?.GetValue(mgr) as bool?;
                if (choosing != true || CoopClock.Seconds < _nextNumberChoiceAt) return false;
                _nextNumberChoiceAt = CoopClock.Seconds + 1.5;
                var picked = mgrType.GetField("_pickedRNumbers", Any)?.GetValue(mgr) as IList;
                if (SelfTest.ChooseNumberByOutcome(DiceCoopPlugin.Log, mgr, picked)) return true;
                return false;
            }
            catch (Exception ex)
            {
                _nextNumberChoiceAt = CoopClock.Seconds + 1.5;
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 选数失败：" + ex.Message);
                return false;
            }
        }

        // ── 第 16 轮：主动遗物（至尊骰）────────────────────────────────────────
        // 游戏链路：RelicHolder.TryActiveRelic() → RelicBase.RelicActive() → ResetChargeAfterTriggered()
        //   → RelicHolderParent.SendTriggerCommand(MainRelicEffect, new TriggerBase("RelicActive"), causeBusy:true)
        //   → CommandTriggeredRelic → EffectSetNumber → SubCommandChooseAndChangeRNumberChaos → RollNumberManager 进入选数模式。
        // 我们只调用游戏自己的 CanBeActive()/RelicActive()，不自己改充能或数字；选哪个 RNumber 由选数模式交给
        // SelfTest.ChooseNumberByOutcome 的真实结算推演决定（含己方负伤、敌血段）。
        private static double _nextRelicActivateAt;
        private static string _lastRelicNote = "";

        private static bool TryActivateRelicBeforePlay()
        {
            try
            {
                if (CoopClock.Seconds < _nextRelicActivateAt) return false;
                var rm = GameSingleton("Relic.RelicManager");
                var holders = rm?.GetType().GetMethod("GetAllPlayerRelics", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    ?.Invoke(rm, null) as IList;
                if (holders == null || holders.Count == 0) return false;
                var mgr = GameSingleton("RollNumber.RollNumberManager");
                if (mgr == null) return false;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                object targetHolder = null, targetRelic = null, targetRollRn = null;
                var activeNames = new List<string>();
                foreach (var h in holders)
                {
                    if (h == null) continue;
                    var rel = h.GetType().GetField("Relic", Any)?.GetValue(h);
                    if (rel == null) continue;
                    var mt = FindFieldInHierarchy(rel.GetType(), "RelicMainType")?.GetValue(rel)
                             ?? rel.GetType().GetProperty("RelicMainType", Any)?.GetValue(rel);
                    if (mt == null || Convert.ToInt32(mt) != 0) continue; // RelicMainType.Active == 0
                    var name = (FindFieldInHierarchy(rel.GetType(), "RelicName")?.GetValue(rel)
                                ?? rel.GetType().GetProperty("RelicName", Any)?.GetValue(rel)) as string ?? "";
                    activeNames.Add(name);
                    if (!string.Equals(name, "TheOneDice", StringComparison.OrdinalIgnoreCase)) continue;
                    var canM = h.GetType().GetMethod("CanBeActive", Any, null, Type.EmptyTypes, null);
                    if (canM == null || !(canM.Invoke(h, null) is bool can && can)) continue;
                    var effect = FindFieldInHierarchy(rel.GetType(), "MainRelicEffect")?.GetValue(rel);
                    var effects = effect?.GetType().GetField("Effects", Any)?.GetValue(effect) as IList;
                    var firstFx = effects != null && effects.Count > 0 ? effects[0] : null;
                    var rns = firstFx?.GetType().GetField("rNumbers", Any)?.GetValue(firstFx) as IList;
                    var rollRn = rns != null && rns.Count > 0 ? rns[0] : null;
                    if (rollRn != null) { targetHolder = h; targetRelic = rel; targetRollRn = rollRn; }
                }
                if (targetHolder == null)
                {
                    if (activeNames.Count > 0 && !_lastRelicNote.Contains(string.Join(",", activeNames)))
                    {
                        _lastRelicNote = string.Join(",", activeNames);
                        DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 场上有主动遗物（" + _lastRelicNote + "），目前只建模了至尊骰（TheOneDice）的主动使用");
                    }
                    return false;
                }
                _nextRelicActivateAt = CoopClock.Seconds + 2.5;
                // 先预判：用遗物自己的骰子当因子，跑真实结算推演；只有确实存在让结算变好的候选才点火。
                string detail;
                if (!SelfTest.RollWouldImprove(DiceCoopPlugin.Log, mgr, targetRollRn, out detail))
                {
                    // 记录一次避免刷屏；冷却后若局面变了会再试。
                    if (_lastRelicNote != "skip:" + detail)
                    {
                        _lastRelicNote = "skip:" + detail;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 至尊骰遗物：真实推演没有变好的候选，本次不点火｜" + detail);
                    }
                    return false;
                }
                var activeM = targetRelic.GetType().GetMethod("RelicActive", Any, null, Type.EmptyTypes, null);
                if (activeM == null) return false;
                activeM.Invoke(targetRelic, null);
                _lastRelicNote = "";
                DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 主动遗物：点燃至尊骰（游戏原生 RelicActive）→ 进入选数｜" + detail);
                _playActs++;
                SetStep(Step.Play);
                return true;
            }
            catch (Exception ex)
            {
                _nextRelicActivateAt = CoopClock.Seconds + 2.5;
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 主动遗物使用失败：" + ex.Message);
                return false;
            }
        }

        private static FieldInfo FindFieldInHierarchy(Type t, string name)
        {
            for (var x = t; x != null; x = x.BaseType)
            {
                var f = x.GetField(name, BindingFlags.Public | BindingFlags.NonPublic |
                                        BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        private static object GameSingleton(string typeName)
        {
            var asm = StaticReferences.GameAssembly();
            var t = asm?.GetType(typeName, false);
            if (t == null) return null;
            const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            return t.GetProperty("Instance", StaticAny)?.GetValue(null)
                   ?? t.GetField("Instance", StaticAny)?.GetValue(null);
        }

        private static int ReadInt(object obj, string method)
        {
            try
            {
                if (obj == null) return -1;
                var m = obj.GetType().GetMethod(method,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                return m?.Invoke(obj, null) is int v ? v : -1;
            }
            catch { return -1; }
        }

        private static bool ActiveComponent(object obj)
        {
            var mb = obj as UnityEngine.MonoBehaviour;
            return mb != null && mb.gameObject != null && mb.gameObject.activeInHierarchy;
        }

        private static bool IsGameOver()
        {
            try
            {
                var gm = GameSingleton("Utilities.GameManager");
                var m = gm?.GetType().GetMethod("GetIsGameOver",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                return m != null && m.Invoke(gm, null) is bool over && over;
            }
            catch { return false; }
        }

        /// <summary>
        /// 篝火/事件里的「敲牌、删牌」小游戏：由 PickCardManager 选牌 + 小游戏自己的确认按钮提交。
        /// 自动玩家只负责走这两步，费用/生效/动画全都交给游戏原生流程。
        /// </summary>
        private static bool TryResolveSmallGamePick()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return false;
                object smallGame = null;
                string which = "";
                foreach (var name in new[] { "SmallGames.SmallGameUpgradeCard", "SmallGames.SmallGameRemoveCard" })
                {
                    var t = asm.GetType(name, false);
                    if (t == null) continue;
                    var all = UnityEngine.Object.FindObjectsOfType(t);
                    foreach (var o in all)
                    {
                        if (o is UnityEngine.MonoBehaviour mb && mb.gameObject != null && mb.gameObject.activeInHierarchy)
                        {
                            smallGame = o; which = name; break;
                        }
                    }
                    if (smallGame != null) break;
                }
                if (smallGame == null)
                {
                    _smallGameLastObject = null;
                    _smallGameWaitFreshPick = false;
                    return false;
                }
                if (!ReferenceEquals(smallGame, _smallGameLastObject))
                {
                    _smallGameLastObject = smallGame;
                    _smallGameWaitFreshPick = false;
                    _smallGameHasConfirmed = false;
                }
                // 小游戏开着时绝不能放行地图移动；命令忙/冷却只等待。
                if (!CommandIdle() || CoopClock.Seconds < _nextSmallGameAt) return true;

                var pmType = asm.GetType("Card.PickCardManager", false);
                var pm = GameSingleton("Card.PickCardManager");
                var mode = pmType?.GetMethod("GetPickCardMode",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pm == null || mode == null) return true;
                bool inMode = mode.Invoke(pm, null) is bool m && m;
                if (!inMode)
                {
                    // 选牌模式已结束但小游戏面板还在：游戏用 cancelButton 调 EndSmallGame 收尾。
                    // 还没确认过时不能点，避免刚打开就把小游戏关掉。
                    if (!_smallGameHasConfirmed) return true;
                    TryCloseSmallGame(smallGame);
                    _smallGameHasConfirmed = false;
                    _smallGameWaitFreshPick = false;
                    _nextSmallGameAt = CoopClock.Seconds + 1.5;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 小游戏结束：点击退出，回到地图路线");
                    return true;
                }

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var pool = pmType.GetField("_pickCardsPool", Any)?.GetValue(pm) as IList;
                var picked = pmType.GetField("_pickedCards", Any)?.GetValue(pm) as IList;
                if (pool == null || picked == null) return true;

                // 先看这一轮的实际费用和钱包余额；付不起就直接选择「不再选」并退出，
                // 不是等按钮很久不可点才超时放弃。费用/余额都来自游戏当前状态。
                try
                {
                    var costRn = FindFieldInHierarchy(smallGame.GetType(), "PickCostRNumber")?.GetValue(smallGame);
                    var costM = costRn?.GetType().GetMethod("GetStableIntNumber", Any, null, Type.EmptyTypes, null);
                    int cost = costM?.Invoke(costRn, null) is int c ? c : -1;
                    int money = ReadInt(GameSingleton("World.MoneyManager"), "GetMoney");
                    if (cost > 0 && money >= 0 && money < cost)
                    {
                        TryCloseSmallGame(smallGame);
                        _smallGameHasConfirmed = false;
                        _smallGameWaitFreshPick = false;
                        _nextSmallGameAt = CoopClock.Seconds + 1.5;
                        DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] 小游戏决策：费用 {cost} > 钱包 {money}，拒绝本轮并退出");
                        return true;
                    }
                }
                catch { }

                if (picked.Count == 0 && pool.Count > 0)
                {
                    _smallGameWaitFreshPick = false;
                    var add = pmType.GetMethod("TryAddCardToPickedCards", Any);
                    if (add != null)
                    {
                        // 升级选牌质最高，删牌选牌质最低；不再按场景顺序拿第一张。
                        bool remove = which.IndexOf("RemoveCard", StringComparison.OrdinalIgnoreCase) >= 0;
                        object chosen = null;
                        int chosenQuality = remove ? int.MaxValue : int.MinValue;
                        foreach (var c in pool)
                        {
                            if (c == null) continue;
                            int q = SelfTest.CardQuality(c);
                            if ((remove && q < chosenQuality) || (!remove && q > chosenQuality))
                            {
                                chosenQuality = q; chosen = c;
                            }
                        }
                        if (chosen == null) return true;
                        add.Invoke(pm, new[] { chosen });
                        _nextSmallGameAt = CoopClock.Seconds + 0.7;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 小游戏决策出牌：" + which + " 选「" +
                                                   CastSync.CardName(chosen) + "」（牌质分 " + chosenQuality + "，" +
                                                   (remove ? "选最低分删除" : "选最高分升级") + "）");
                        return true;
                    }
                }

                // 确认回调是 async：已经点过一次后，必须等新一轮选牌把 picked 清空
                // 才能再点，否则同一个已选牌会被重复提交、敲牌循环停不下来。
                if (_smallGameWaitFreshPick) return true;
                var buttonField = FindFieldInHierarchy(smallGame.GetType(), "pickConfirmButton");
                var button = buttonField?.GetValue(smallGame);
                if (button == null) return true;
                var interactable = button.GetType().GetProperty("interactable")?.GetValue(button);
                if (!(interactable is bool canClick && canClick))
                {
                    return true;
                }
                var onClick = button.GetType().GetProperty("onClick")?.GetValue(button);
                var invoke = onClick?.GetType().GetMethod("Invoke", Type.EmptyTypes);
                if (invoke != null)
                {
                    invoke.Invoke(onClick, null);
                    _smallGameWaitFreshPick = true;
                    _smallGameHasConfirmed = true;
                    _nextSmallGameAt = CoopClock.Seconds + 1.5;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 小游戏自动点确认：" + which);
                }
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 小游戏自动选择失败：" + ex.Message);
                return false;
            }
        }

        private static object _smallGameLastObject;
        private static bool _smallGameWaitFreshPick;
        private static bool _smallGameHasConfirmed;
        private static double _nextGenericPickAt;

        private static bool TryCloseSmallGame(object smallGame)
        {
            try
            {
                var cancelField = FindFieldInHierarchy(smallGame.GetType(), "cancelButton");
                var cancelButton = cancelField?.GetValue(smallGame);
                bool closed = false;
                if (cancelButton != null)
                {
                    var cancelOnClick = cancelButton.GetType().GetProperty("onClick")?.GetValue(cancelButton);
                    var cancelInvoke = cancelOnClick?.GetType().GetMethod("Invoke", Type.EmptyTypes);
                    if (cancelInvoke != null) { cancelInvoke.Invoke(cancelOnClick, null); closed = true; }
                }
                if (!closed)
                {
                    var end = smallGame.GetType().GetMethod("EndSmallGame",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    end?.Invoke(smallGame, null);
                }
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 退出小游戏失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 战斗中的「改装」等弹窗走通用 PickCardManager（不是地图上的敲牌/删牌小游戏）。
        /// AutoPilot 选一张当前可选牌，然后点击游戏自己的「提交」按钮；不改卡牌结算逻辑。
        /// </summary>
        private static bool TryResolveGenericPickCard()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var pmType = asm?.GetType("Card.PickCardManager", false);
                var pm = GameSingleton("Card.PickCardManager");
                if (pmType == null || pm == null) return false;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var getMode = pmType.GetMethod("GetPickCardMode", Any, null, Type.EmptyTypes, null);
                if (getMode == null || !(getMode.Invoke(pm, null) is bool inMode && inMode)) return false;
                var smallField = pmType.GetField("isInSmallGamePickCard", Any);
                if (smallField?.GetValue(pm) is bool isSmallGame && isSmallGame) return false;
                if (CoopClock.Seconds < _nextGenericPickAt) return true;

                var pool = pmType.GetField("_pickCardsPool", Any)?.GetValue(pm) as IList;
                var picked = pmType.GetField("_pickedCards", Any)?.GetValue(pm) as IList;
                if (pool == null || picked == null) return true;
                var countF = pmType.GetField("_pickCardCount", Any);
                int want = countF?.GetValue(pm) is int n && n > 0 ? n : 1;
                var modeF = pmType.GetField("_pickCardCountMode", Any);
                string countMode = modeF?.GetValue(pm)?.ToString() ?? "";

                if (picked.Count < want)
                {
                    object next = null;
                    foreach (var c in pool)
                    {
                        if (c != null && !picked.Contains(c)) { next = c; break; }
                    }
                    if (next != null)
                    {
                        var add = pmType.GetMethod("TryAddCardToPickedCards", Any);
                        if (add != null)
                        {
                            add.Invoke(pm, new[] { next });
                            _nextGenericPickAt = CoopClock.Seconds + 0.6;
                            DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 通用选牌：" + countMode + " 目标 " + want +
                                                        "，已选 " + (picked.Count) + "，提交按钮随后点击");
                            return true;
                        }
                    }
                }

                var submit = pmType.GetField("submitCardsButton", Any)?.GetValue(pm);
                if (submit == null) return true;
                var interactable = submit.GetType().GetProperty("interactable")?.GetValue(submit);
                if (!(interactable is bool can && can)) return true;
                var onClick = submit.GetType().GetProperty("onClick")?.GetValue(submit);
                var invoke = onClick?.GetType().GetMethod("Invoke", Type.EmptyTypes);
                if (invoke != null)
                {
                    invoke.Invoke(onClick, null);
                    _nextGenericPickAt = CoopClock.Seconds + 1.2;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 通用选牌提交：" + countMode + "，已选 " + picked.Count);
                }
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 通用选牌失败：" + ex.Message);
                return false;
            }
        }

        private static double _nextManaConvertAt;
        private static int _manaConvertedTurn = int.MinValue;

        /// <summary>
        /// 没有牌能直接支付时，利用虚空法力走游戏的「卡牌→法力」转换：
        /// 优先拿手里最后一张可转换的非至尊骰牌，把虚空法力变成它提供的颜色，再重新评估出牌。
        /// 每回合最多一次；真正转换/扣费/弃牌仍由 CommandConvertCardToMana 执行。
        /// </summary>
        private static bool TryConvertCardToMana()
        {
            try
            {
                if (CoopClock.Seconds < _nextManaConvertAt) return false;
                int turn = TurnGate.CurrentTurn();
                if (turn != int.MinValue && _manaConvertedTurn == turn) return false;

                var asm = StaticReferences.GameAssembly();
                var cmType = asm?.GetType("Combat.CardManager", false);
                var mcType = asm?.GetType("Combat.ManaConverter", false);
                var cm = GameSingleton("Combat.CardManager");
                var mc = GameSingleton("Combat.ManaConverter");
                if (cmType == null || mcType == null || cm == null || mc == null) return false;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                var hand = cmType.GetField("cardHand", Any)?.GetValue(cm) as IList;
                if (hand == null || hand.Count == 0) return false;
                var canConvert = mcType.GetMethod("CanCardBeConvertedIntoMana", Any);
                var exchange = cmType.GetMethod("TryToExchangeCardToMana", Any);
                if (canConvert == null || exchange == null) return false;

                object pick = null;
                for (int i = hand.Count - 1; i >= 0; i--)
                {
                    var card = hand[i];
                    if (card == null) continue;
                    if (string.Equals(CastSync.SoName(card), "Card_Dice", StringComparison.OrdinalIgnoreCase))
                        continue; // 至尊骰留给手动目标选择，不作为燃料
                    var result = canConvert.Invoke(mc, new object[] { card, false });
                    var ok = result?.GetType().GetField("Item1")?.GetValue(result);
                    if (ok is bool b && b) { pick = card; break; }
                }
                if (pick == null) return false;

                exchange.Invoke(cm, new[] { pick });
                _manaConvertedTurn = turn;
                _nextManaConvertAt = CoopClock.Seconds + 1.5;
                DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 能量转换：把「" + CastSync.CardName(pick) +
                    "」转为法力（消耗一枚虚空法力），再重新评估出牌");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 能量转换失败：" + ex.Message);
                return false;
            }
        }

        private static double _nextRestAt;
        private static double _nextStoreAt;
        private static int _storePriceRetries;
        private static double _nextSmallGameAt;
        private static string _restSkipLogged = "";
        private static string _storeSkipLogged = "";

        /// <summary>
        /// 篝火自动决策：残血先休息；血量够且骰子充能可用就充能。
        /// 走游戏自己的 RestOptionBase.OnPointerClick，仍然让 TurnGate/Command 正常跑。
        /// </summary>
        private static bool TryResolveRestChoice()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var restType = asm?.GetType("Rest.RestSceneManager", false);
                if (restType == null) return false;
                var scene = UnityEngine.Object.FindObjectOfType(restType) as UnityEngine.MonoBehaviour;
                if (scene == null || !scene.gameObject.activeInHierarchy) return false;
                if (!CommandIdle() || CoopClock.Seconds < _nextRestAt) return true;

                var options = restType.GetField("restOptions",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(scene) as Array;
                if (options == null) return true;

                var player = GameSingleton("Combat.CharacterPlayer");
                int hp = ReadInt(player, "GetHealthPoint");
                int maxHp = ReadInt(player, "GetMaxHealthPoint");
                bool wantHeal = hp < 0 || maxHp <= 0 || hp * 2 <= maxHp;

                object pick = null;
                string pickName = "";
                for (int pass = 0; pass < 2 && pick == null; pass++)
                {
                    foreach (var o in options)
                    {
                        if (o == null) continue;
                        var n = o.GetType().Name;
                        if (pass == 0)
                        {
                            bool match = wantHeal ? n == "RestOptionHeal" : n == "RestOptionChargeDice";
                            if (!match) continue;
                        }
                        var isOn = o.GetType().GetMethod("IsOn",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (isOn != null && isOn.Invoke(o, null) is bool on && !on) continue;
                        pick = o; pickName = n; break;
                    }
                    if (pick == null)
                    {
                        // 首选不可用（例如还没解锁充能）就退回休息
                        pickName = "RestOptionHeal";
                    }
                }
                if (pick == null)
                {
                    foreach (var o in options)
                    {
                        if (o == null) continue;
                        var n = o.GetType().Name;
                        if (n != "RestOptionHeal") continue;
                        pick = o; pickName = n; break;
                    }
                }
                if (pick == null)
                {
                    if (_restSkipLogged != "no-option")
                    {
                        _restSkipLogged = "no-option";
                        DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 篝火打开但找不到可用的原生休息选项");
                    }
                    return true;
                }

                var click = pick.GetType().GetMethod("OnPointerClick",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (click == null) return true;
                click.Invoke(pick, new object[] { null });
                _nextRestAt = CoopClock.Seconds + 1.5;
                _restSkipLogged = "";
                DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] 篝火选择：{pickName}（HP {hp}/{maxHp}，{(wantHeal ? "残血优先回血" : "血量足够，优先充能")}）");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 篝火自动选择失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 商店自动决策：先买遗物、再买卡；不再保留测试用的 8 金，买得起且值得买就买，买完/没得买就离开。
        /// 卡牌是否值得买：牌质分不低于当前牌组均价（牌组读不到时不拦截）。
        /// 只调用游戏自己的 CardBase.TryToBuyCard / Relic.TryToBuyRelic / StoreManager.LeaveStore。
        /// </summary>
        private static bool TryResolveStoreChoice()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var storeType = asm?.GetType("Store.StoreManager", false);
                if (storeType == null) return false;
                var store = GameSingleton("Store.StoreManager");
                if (!ActiveComponent(store)) return false;
                if (!CommandIdle() || CoopClock.Seconds < _nextStoreAt) return true;

                var moneyMgr = GameSingleton("World.MoneyManager");
                int money = ReadInt(moneyMgr, "GetMoney");
                int deckAvg = SelfTest.DeckAverageQuality();
                const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var tryBuy = asm.GetType("Store.StoreItemInitializer")?.GetMethod("TryToBuyItem",
                    AnyInstance, null, Type.EmptyTypes, null);
                var counterF = storeType.GetField("_storeItemCounter", AnyInstance);
                if (counterF?.GetValue(store) is int counter && counter == 0)
                {
                    // StoreManager 刚醒来但 StoreInitialize 还没 ShowGoods：先等，不把空店当“没要买的”。
                    _nextStoreAt = CoopClock.Seconds + 0.25;
                    return true;
                }

                var diag = new System.Text.StringBuilder();
                bool pricePending = false;
                foreach (var fieldName in new[] { "relicSlots", "cardSlots" })
                {
                    var slots = storeType.GetField(fieldName, AnyInstance)?.GetValue(store) as Array;
                    if (slots == null || tryBuy == null) continue;
                    diag.Append(fieldName).Append('=').Append(slots.Length).Append('[');
                    foreach (var slot in slots)
                    {
                        if (slot == null) continue;
                        var have = slot.GetType().GetField("haveItem", AnyInstance);
                        if (!(have?.GetValue(slot) is bool has && has)) { diag.Append("X,"); continue; }
                        var rn = slot.GetType().GetField("priceRNumber", AnyInstance)?.GetValue(slot);
                        // GetCollapsedNumber 的返回类型不一定是 int（实测全是 -1）；稳定整数值才是购买判据。
                        var getNum = rn?.GetType().GetMethod("GetStableIntNumber", AnyInstance, null, Type.EmptyTypes, null);
                        int price = getNum?.Invoke(rn, null) is int p ? p : -1;
                        diag.Append(price).Append(',');
                        if (price < 0) { pricePending = true; continue; }
                        if (money < 0 || price > money) continue;
                        // 卡牌价值门槛：只买牌质不低于当前牌组均价的卡（遗物直接买）。
                        int cardQuality = -1;
                        if (fieldName == "cardSlots")
                        {
                            var qualityCard = slot.GetType().GetField("card", AnyInstance)?.GetValue(slot);
                            cardQuality = SelfTest.CardQuality(qualityCard);
                            if (deckAvg > 0 && cardQuality < deckAvg) continue;
                        }
                        // 走原生购买入口：商店槽位自己的 TryToBuyItem 只扣钱、移除货架数据，
                        // 不会把卡塞进牌库/关掉屏幕上的卡牌对象；原生 CardBase.TryToBuyCard /
                        // RelicHolder.TryToBuyRelic 才是鼠标点击真正走完的流程。
                        bool bought = false;
                        if (fieldName == "cardSlots")
                        {
                            var card = slot.GetType().GetField("card", AnyInstance)?.GetValue(slot);
                            var nativeBuy = card?.GetType().GetMethod("TryToBuyCard",
                                AnyInstance, null, Type.EmptyTypes, null);
                            if (nativeBuy != null)
                            {
                                nativeBuy.Invoke(card, null);
                                bought = !(slot.GetType().GetField("haveItem", AnyInstance)?.GetValue(slot) is bool still && still);
                            }
                        }
                        else
                        {
                            var relic = slot.GetType().GetField("relic", AnyInstance)?.GetValue(slot);
                            var nativeBuy = relic?.GetType().GetMethod("TryToBuyRelic",
                                AnyInstance, null, Type.EmptyTypes, null);
                            if (nativeBuy != null)
                            {
                                nativeBuy.Invoke(relic, null);
                                bought = !(slot.GetType().GetField("haveItem", AnyInstance)?.GetValue(slot) is bool still && still);
                            }
                        }
                        // 不再回退到 StoreItemInitializer.TryToBuyItem：它只扣钱、从货架移除数据，
                        // 不把卡加入牌库也不关屏幕上的卡牌对象 → 用户看到的“买完卡还卡在屏幕上”。
                        // 原生入口失败（买不起/不可添加）就跳过这件商品。
                        if (bought)
                        {
                            _nextStoreAt = CoopClock.Seconds + 1.2;
                            DiceCoopPlugin.Log?.LogInfo(fieldName == "cardSlots"
                                ? $"[Coop][自驾] 商店购买 {fieldName} 价格 {price}（余钱 {money}→约 {money - price}，卡牌牌质 {cardQuality}，牌组均价 {deckAvg}）"
                                : $"[Coop][自驾] 商店购买 {fieldName} 价格 {price}（余钱 {money}→约 {money - price}，遗物优先）");
                            return true;
                        }
                    }
                    diag.Append("] ");
                }

                if (pricePending)
                {
                    // 商品刚生成、价格 RNumber 还没稳定：先等它稳定，不把 -1 当成“没东西可买”。
                    if (_storePriceRetries++ < 12)
                    {
                        _nextStoreAt = CoopClock.Seconds + 0.3;
                        return true;
                    }
                }
                _storePriceRetries = 0;

                var leave = storeType.GetMethod("LeaveStore", AnyInstance, null, Type.EmptyTypes, null);
                if (leave != null)
                {
                    leave.Invoke(store, null);
                    _nextStoreAt = CoopClock.Seconds + 1.5;
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] 商店：没有要买的东西，离开（余钱 {money}，诊断 {diag}，TryToBuy={tryBuy != null}）");
                }
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 商店自动决策失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 点「结束回合」。游戏自己的入口是 `BattleManager.PlayerEndTurnMainPhase()`——
        /// IL 实录它只做一件事：`new CommandEndBattlePhase(BattlePhase.Main, CharacterPlayer.Instance)`。
        /// 回合闸门会拦下它并等所有人就绪（单人时直接放行）。
        /// </summary>
        private static bool EndTurn()
        {
            try
            {
                if (_battleMgrType == null)
                {
                    foreach (var t in StaticReferences.GameAssembly().GetTypes())
                        if (t.Name == "BattleManager") { _battleMgrType = t; break; }
                    if (_battleMgrType == null) return false;

                    const System.Reflection.BindingFlags Any =
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Instance;
                    _endTurnMain = _battleMgrType.GetMethod("PlayerEndTurnMainPhase", Any);
                }

                if (_endTurnMain == null) return false;

                const System.Reflection.BindingFlags StaticAny =
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static;
                // BattleManager.Instance 是静态属性（不是字段）；同时兼容两种形态。
                var inst = _battleMgrType.GetProperty("Instance", StaticAny)?.GetValue(null)
                           ?? _battleMgrType.GetField("Instance", StaticAny)?.GetValue(null);
                if (inst is UnityEngine.Object uo && uo == null) inst = null;
                if (inst == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 找不到 BattleManager.Instance，无法结束回合");
                    return false;
                }

                _endTurnMain.Invoke(inst, null);
                DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 手牌打不出来，点了「结束回合」");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 结束回合失败：" + ex.Message);
                return false;
            }
        }

        private static Type _battleMgrType;
        private static System.Reflection.MethodInfo _endTurnMain;

        private static void TickSettle()
        {
            // 动画 + 命令队列排空要时间；给足 6 秒再比，不然比到一半的状态
            if (Age > 6f) SetStep(Step.Compare);
        }

        private static void TickCompare()
        {
            SelfTest.Run();
            DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 已互发摘要，比对结果看下面几行");
            // 自动玩家不是只打一场的测试：比完这一场继续走下一格，商店/篝火/下一场战斗都接着跑。
            _travels = 0;
            _lastNode = null;
            _sameNode = 0;
            _playActs = 0;
            _battleSeenAt = 0;
            SetStep(Step.Travel);
        }

        // ── 场景探测 ─────────────────────────────────────────────

        private static object FindMenu()
        {
            if (_menuType == null)
            {
                var asm = StaticReferences.GameAssembly();
                if (asm != null)
                {
                    foreach (var t in asm.GetTypes())
                        if (t.FullName == "MainMenu") { _menuType = t; break; }
                }
                if (_menuType == null) return null;
            }
            return Object.FindObjectOfType(_menuType);
        }

        private static void Lookup()
        {
            if (_lookedUp) return;
            _lookedUp = true;
            var asm = StaticReferences.GameAssembly();
            if (asm == null) return;

            _enemyManagerType = asm.GetType("Combat.EnemyManager");
            if (_enemyManagerType != null)
                _getAllEnemy = _enemyManagerType.GetMethod("GetAllEnemy",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            _mapManagerType = asm.GetType("World.MapManager");
            if (_mapManagerType != null)
            {
                _mapManagerInstance = _mapManagerType.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _getCurrentMapNode = _mapManagerType.GetMethod("GetCurrentMapNode",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _getNeighbours = _mapManagerType.GetMethod("GetNeighbourMapNodesForMapNode",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }

            _chooseNodeCmdType = asm.GetType("Command.CommandChooseMapNodeForTravel");
        }

        private static object EnemyManager()
        {
            Lookup();
            if (_enemyManagerType == null) return null;
            if (_enemyManager != null) return _enemyManager;

            var p = _enemyManagerType.GetProperty("Instance",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (p != null) _enemyManager = p.GetValue(null);
            if (_enemyManager == null)
            {
                var f = _enemyManagerType.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _enemyManager = f?.GetValue(null);
            }
            return _enemyManager;
        }

        private static bool InBattle()
        {
            return EnemyCount() > 0;
        }

        /// <summary>
        /// 场上还有几个敌人（没进战斗时是 0）。优先走 `StaticReferences` 那套已经验证过的入口
        /// —— `EnemySync` / `SelfTest` 用的就是它，日志里能直接和"敌=1:24/40"对上；
        /// 自己那套反射留作兜底。返回 -1 表示"读不出来"。
        /// </summary>
        private static int EnemyCount()
        {
            try
            {
                var em = StaticReferences.EnemyManager?.Invoke();
                var m = StaticReferences.EnemyManagerGetAllEnemy;
                if (em != null && m != null)
                {
                    var list = m.Invoke(em, null) as System.Collections.IList;
                    if (list != null) return list.Count;
                    var arr = m.Invoke(em, null) as Array;
                    if (arr != null) return arr.Length;
                }
            }
            catch { }

            var mgr = EnemyManager();
            if (mgr == null || _getAllEnemy == null) return -1;
            try
            {
                var list = _getAllEnemy.Invoke(mgr, null) as ICollection;
                if (list != null) return list.Count;
                var arr = _getAllEnemy.Invoke(mgr, null) as Array;
                return arr != null ? arr.Length : -1;
            }
            catch { return -1; }
        }

        private static object MapManagerInstance()
        {
            Lookup();
            return _mapManagerInstance?.GetValue(null);
        }

        private static bool MapReady()
        {
            var mm = MapManagerInstance();
            if (mm == null || _getCurrentMapNode == null) return false;
            return _getCurrentMapNode.Invoke(mm, null) != null;
        }

        /// <summary>当前站在哪个节点。只用来比较"有没有动"，所以直接拿对象引用比即可。</summary>
        private static object CurrentNode()
        {
            var mm = MapManagerInstance();
            if (mm == null || _getCurrentMapNode == null) return null;
            return _getCurrentMapNode.Invoke(mm, null);
        }

        /// <summary>
        /// 在地图上往前走一格。**构造命令就会入队**（游戏的约定），所以这里
        /// 不需要、也绝不能再去调 AddCommand。
        /// </summary>
        private static int _travelFailLogged;

        /// <summary>替自己按一次准备房间那把「出发」剑；成功调过一次就不再重复。</summary>
        private static bool TryDepartOnce()
        {
            var room = CareerPicker.HomeRoom();
            if (room == null) return false;

            _departed = true;
            bool ok = ClickDepart(room);
            DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 单人自查：替自己按「出发」→ " + (ok ? "已调用" : "调用失败"));
            return ok;
        }

        /// <summary>
        /// 单人自查：替自己按准备房间那把「出发」剑。
        /// 走的就是原生方法 `SmallGameMainMenu.LeaveHomeAndNewRoundGameInitialize`。
        /// </summary>
        private static bool ClickDepart(object room)
        {
            try
            {
                var m = room.GetType().GetMethod("LeaveHomeAndNewRoundGameInitialize",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance);
                if (m == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 找不到 LeaveHomeAndNewRoundGameInitialize");
                    return false;
                }
                m.Invoke(room, null);
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 按「出发」出错：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 找任意一个"现在就能走"的地图节点（`MapNode.attainable == true` 且不是当前站的那个）。
        /// 这是玩家在地图上能点的目标集合，用它绕开 `GetNeighbourMapNodesForMapNode`
        /// 在刚进场时为空的时序问题。
        /// </summary>
        private static object FindAttainable(object current)
        {
            try
            {
                var type = current.GetType();
                var f = type.GetField("attainable", System.Reflection.BindingFlags.Public |
                                                     System.Reflection.BindingFlags.NonPublic |
                                                     System.Reflection.BindingFlags.Instance);
                if (f == null) return null;

                var all = UnityEngine.Object.FindObjectsOfType(type) as Array;
                if (all == null) return null;

                object best = null;
                int bestSection = int.MaxValue;
                for (int i = 0; i < all.Length; i++)
                {
                    object n = all.GetValue(i);
                    if (n == null || ReferenceEquals(n, current)) continue;
                    if (!(f.GetValue(n) is bool ok) || !ok) continue;

                    // 多个可走时挑"最靠前的一段、段内最小号"，保证确定性（两端算出来的顺序一致）
                    int key = 0;
                    try
                    {
                        var info = type.GetMethod("GetMapNodeInfo")?.Invoke(n, null);
                        var idf = info != null ? info.GetType().GetField("nodeID") : null;
                        var id = idf != null ? idf.GetValue(info) : null;
                        var si = id != null ? id.GetType().GetField("sectionIndex")?.GetValue(id) : null;
                        var ni = id != null ? id.GetType().GetField("nodeIndex")?.GetValue(id) : null;
                        key = (si is int s ? s : 0) * 1000 + (ni is int m ? m : 0);
                    }
                    catch { }

                    if (key < bestSection) { bestSection = key; best = n; }
                }
                return best;
            }
            catch { return null; }
        }

        private static bool TravelOnce()
        {
            var mm = MapManagerInstance();
            if (mm == null || _getCurrentMapNode == null || _getNeighbours == null || _chooseNodeCmdType == null)
            {
                if (_travelFailLogged++ % 8 == 0)
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] 走不了：mm={mm != null} " +
                                                $"取当前={_getCurrentMapNode != null} 取邻居={_getNeighbours != null} " +
                                                $"命令类={_chooseNodeCmdType != null}");
                return false;
            }

            var cur = _getCurrentMapNode.Invoke(mm, null);
            if (cur == null)
            {
                if (_travelFailLogged++ % 8 == 0) DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 走不了：当前节点是空的（地图还没就绪）");
                return false;
            }

            var next = _getNeighbours.Invoke(mm, new[] { cur }) as Array;
            if (next == null || next.Length == 0)
            {
                // 地图刚进场时 `GetNeighbourMapNodesForMapNode` 常常还是空的（连线尚未登记），
                // 而玩家真正能点的是"attainable 的节点"。这里退一步：直接找任意一个可到达节点，
                // 和玩家自己在地图上点它的效果完全一样（同一个 CommandChooseMapNodeForTravel）。
                object reachable = FindAttainable(cur);
                if (reachable != null)
                {
                    var ctor2 = _chooseNodeCmdType.GetConstructor(new[] { reachable.GetType() });
                    if (ctor2 != null)
                    {
                        ctor2.Invoke(new object[] { reachable });
                        DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] 走向第 {_travels + 1} 个节点（按可到达节点挑的）");
                        return true;
                    }
                }

                if (_travelFailLogged++ % 8 == 0)
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] 走不了：当前节点没有邻居（节点={cur.GetType().Name}）");
                return false;
            }

            // 不再固定走第 0 个邻居：用地图图结构做一次确定性的路线规划。
            var node = ChooseRouteNode(cur) ?? next.GetValue(0);
            if (node == null) return false;

            var ctor = _chooseNodeCmdType.GetConstructor(new[] { node.GetType() });
            if (ctor == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] CommandChooseMapNodeForTravel 的构造函数签名变了");
                return false;
            }

            ctor.Invoke(new object[] { node });
            DiceCoopPlugin.Log?.LogInfo($"[Coop][自驾] 走向第 {_travels + 1} 个节点");
            return true;
        }

        private sealed class RouteProbe
        {
            public object Node;
            public object FirstStep;
        }

        private static string NodeTypeOf(object node)
        {
            try
            {
                var inner = FindFieldInHierarchy(node.GetType(), "node")?.GetValue(node);
                var v = inner?.GetType().GetField("nodeType",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(inner);
                return v?.ToString() ?? "";
            }
            catch { return ""; }
        }

        private static bool NodeFieldBool(object node, string field)
        {
            try
            {
                var inner = FindFieldInHierarchy(node.GetType(), "node")?.GetValue(node);
                var v = inner?.GetType().GetField(field,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(inner);
                return v is bool b && b;
            }
            catch { return false; }
        }

        private static string MistStatusOf(object node)
        {
            try
            {
                var v = FindFieldInHierarchy(node.GetType(), "nodeCorruptionStatus")?.GetValue(node);
                return v?.ToString() ?? "Clean";
            }
            catch { return "Clean"; }
        }

        private static bool NodeVisited(object node)
        {
            try
            {
                var v = FindFieldInHierarchy(node.GetType(), "visited")?.GetValue(node);
                return v is bool b && b;
            }
            catch { return false; }
        }

        /// <summary>紫雾：Corrupted 是不可进入；CorruptInNextStep 是高风险（扣分，不死封）。</summary>
        private static int MistPenalty(object node)
        {
            if (NodeFieldBool(node, "ignorePurpleMist")) return 0;
            var s = MistStatusOf(node);
            if (s == "Corrupted") return 100000;
            if (s == "CorruptInNextStep") return 60;
            return 0;
        }

        private static int RouteNodeScore(object node, int hp, int maxHp, int money)
        {
            string type = NodeTypeOf(node);
            int score;
            switch (type)
            {
                case "ChapterTransition": score = 700; break;
                case "Boss": score = 650; break;
                case "Treasure": score = 500; break;
                case "Upgrade": score = 450; break;
                case "RemoveCard": score = 420; break;
                case "SmallGame": score = 380; break;
                case "RestPoint": score = hp < 0 || maxHp <= 0 || hp * 2 <= maxHp ? 600 : 240; break;
                case "Store": score = money >= 25 ? 460 : money >= 10 ? 320 : 70; break;
                case "EliteEnemy": score = hp * 2 <= maxHp ? 160 : 330; break;
                case "Enemy": score = 300; break;
                case "Mystery": score = 270; break;
                case "EmptyNode": score = 20; break;
                default: score = 200; break;
            }
            // 章节分区 + 章节内深度：进度权重远大于节点类型，靠近终点的节点一定比靠前的得分高，
            // 后一章的起点不会输给前一章末尾。三张图（平原/森林/城市）明确分区。
            int chapter = CurrentChapterIndex();
            int chapterRank;
            switch (chapter)
            {
                case 2: chapterRank = 1; break;   // ChapterPlain
                case 3: chapterRank = 2; break;   // ChapterForest
                case 4: chapterRank = 3; break;   // ChapterCity
                case 6: chapterRank = 4; break;   // ChapterFishing
                default: chapterRank = 0; break;  // Prologue / TheWorldBetween / 未知
            }
            int depth = NodeDepthOf(node);
            int progress = chapterRank * 1000000 + depth * 10000;
            return progress + score - MistPenalty(node);
        }

        private static int NodeDepthOf(object node)
        {
            try
            {
                var inner = FindFieldInHierarchy(node.GetType(), "node")?.GetValue(node);
                if (inner == null) return 0;
                int depth = 0;
                try
                {
                    var d = inner.GetType().GetField("depth",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(inner);
                    if (d is int di && di > 0) depth = di;
                }
                catch { }
                if (depth <= 0)
                {
                    try
                    {
                        var ps = FindFieldInHierarchy(node.GetType(), "parentSection")?.GetValue(node);
                        var d = ps?.GetType().GetField("depth",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ps);
                        if (d is int pi && pi > 0) depth = pi;
                    }
                    catch { }
                }
                if (depth <= 0)
                {
                    try
                    {
                        var id = inner.GetType().GetField("nodeID",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(inner);
                        var si = id?.GetType().GetField("sectionIndex")?.GetValue(id);
                        if (si is int s && s > 0) depth = s;
                    }
                    catch { }
                }
                return depth;
            }
            catch { return 0; }
        }

        private static int CurrentChapterIndex()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var wmT = asm?.GetType("World.WorldManager", false);
                if (wmT == null) return -1;
                object wm = wmT.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                if (wm == null)
                {
                    var all = UnityEngine.Resources.FindObjectsOfTypeAll(wmT);
                    if (all != null && all.Length > 0) wm = all[0];
                }
                if (wm == null) return -1;
                foreach (var name in new[] { "loadedChapter", "currentGeneratedChapterMap" })
                {
                    var gen = wmT.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(wm);
                    if (gen == null) continue;
                    var v = gen.GetType().GetField("chapterMapName",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(gen);
                    if (v != null) return Convert.ToInt32(v);
                }
                var mm = MapManagerInstance();
                if (mm != null)
                {
                    var v = mm.GetType().GetField("currentChapter",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(mm);
                    if (v != null) return Convert.ToInt32(v);
                }
            }
            catch { }
            return -1;
        }

        private static object[] NeighboursOfMap(object mm, object node)
        {
            try
            {
                var arr = _getNeighbours?.Invoke(mm, new[] { node }) as Array;
                if (arr != null && arr.Length > 0)
                {
                    var result = new object[arr.Length];
                    for (int i = 0; i < arr.Length; i++) result[i] = arr.GetValue(i);
                    return result;
                }
            }
            catch { }
            try
            {
                var inner = FindFieldInHierarchy(node.GetType(), "node")?.GetValue(node);
                var list = inner?.GetType().GetMethod("GetNextNodeList",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(inner, null) as IList;
                if (list != null && list.Count > 0)
                {
                    var result = new object[list.Count];
                    for (int i = 0; i < list.Count; i++) result[i] = list[i];
                    return result;
                }
            }
            catch { }
            return new object[0];
        }

        private static object ChooseAttainableRouteNode(object cur, int hp, int maxHp, int money)
        {
            try
            {
                var all = UnityEngine.Object.FindObjectsOfType(cur.GetType()) as Array;
                if (all == null) return null;
                object best = null;
                int bestScore = int.MinValue;
                foreach (var n in all)
                {
                    if (n == null || ReferenceEquals(n, cur)) continue;
                    if (!(FindFieldInHierarchy(n.GetType(), "attainable")?.GetValue(n) is bool at && at)) continue;
                    if (MistPenalty(n) >= 100000) continue;
                    int score = RouteNodeScore(n, hp, maxHp, money);
                    if (score > bestScore) { bestScore = score; best = n; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>
        /// 路线决策：在游戏的邻接图上做逐层搜索。
        /// 已访问节点可作中转（允许回走）；未访问节点才是目标，取最近一层里分数最高的。
        /// 紫雾 Corrupted 节点不可进入；CorruptInNextStep 扣分；ignorePurpleMist 节点豁免。
        /// </summary>
        private static object ChooseRouteNode(object cur)
        {
            try
            {
                var mm = MapManagerInstance();
                if (mm == null) return null;
                int hp = ReadInt(GameSingleton("Combat.CharacterPlayer"), "GetHealthPoint");
                int maxHp = ReadInt(GameSingleton("Combat.CharacterPlayer"), "GetMaxHealthPoint");
                int money = ReadInt(GameSingleton("World.MoneyManager"), "GetMoney");

                var firsts = NeighboursOfMap(mm, cur);
                if (firsts.Length == 0) return ChooseAttainableRouteNode(cur, hp, maxHp, money);

                var seen = new HashSet<object>();
                var queue = new Queue<RouteProbe>();
                foreach (var n in firsts)
                {
                    if (n == null || !seen.Add(n)) continue;
                    queue.Enqueue(new RouteProbe { Node = n, FirstStep = n });
                }

                object bestTarget = null, bestFirst = null;
                int bestScore = int.MinValue;
                while (queue.Count > 0)
                {
                    var probe = queue.Dequeue();
                    if (MistPenalty(probe.Node) >= 100000) continue;
                    if (!NodeVisited(probe.Node) && !ReferenceEquals(probe.Node, cur))
                    {
                        int score = RouteNodeScore(probe.Node, hp, maxHp, money);
                        if (score > bestScore) { bestScore = score; bestTarget = probe.Node; bestFirst = probe.FirstStep; }
                    }
                    // 允许穿过未访问节点继续向深处搜索：进度最深的可达节点优先。
                    foreach (var nx in NeighboursOfMap(mm, probe.Node))
                    {
                        if (nx == null || !seen.Add(nx)) continue;
                        queue.Enqueue(new RouteProbe { Node = nx, FirstStep = probe.FirstStep });
                    }
                }
                if (bestFirst != null)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自驾] 路线规划：下一格 → " +
                        NodeTypeOf(bestFirst) + "（目标 " + NodeTypeOf(bestTarget) + "，章节=" +
                        CurrentChapterIndex() + "，深度=" + NodeDepthOf(bestTarget) +
                        "，紫雾=" + MistStatusOf(bestFirst) + "，评分=" + bestScore +
                        "，HP=" + hp + "/" + maxHp + "，钱=" + money + "）");
                    return bestFirst;
                }
                return ChooseAttainableRouteNode(cur, hp, maxHp, money);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自驾] 路线规划失败：" + ex.Message);
                return null;
            }
        }
    }
}
