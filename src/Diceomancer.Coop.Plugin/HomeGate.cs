using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 准备房间（选职业 / 进阶 / 出发 那个画面）的开局闸门。
    ///
    /// 用户 m07060 定的规则，原话：
    ///   「统一开始的判定，从联机游戏进入到这个画面，要把所有玩家的"开始"锁住，
    ///     当所有人选完职业，大家才会统一显示，这时候任何人都可以点击开始游戏，
    ///     但是只有主客户端会生成种子并广播。也就是说主客户端自己点开始，就会生成地图种子并广播，
    ///     而且其他玩家点击开始，则是通过 mod 链路发送开始请求，然后自动帮主客户端进行
    ///     "生成地图种子并广播"的操作，然后所有人加载完成，统一进入地图。」
    ///
    /// 所以这里只做三件事：
    ///   ① 没全员确认职业 → 锁住「出发」（点不动，日志说明在等谁）
    ///   ② 全员确认后 → 谁都能点；房主点 = 直接开；客人点 = 发请求给房主
    ///   ③ 房主收到请求 = 自己开一局（种子/地图由 `RunBootstrap` 广播），然后通知所有人
    /// </summary>
    internal static class HomeGate
    {
        private static bool _failed;
        private static Type _roomType;
        private static MethodInfo _leaveHome;
        private static FieldInfo _playButtonField;

        /// <summary>客人点了「出发」，请求已发给房主，等房主开。</summary>
        internal static bool StartRequested;

        /// <summary>房主这一局已经把种子发下去了（发一次就够，别每帧发）。</summary>
        private static bool _hostSeedSent;

        /// <summary>正在替别人开局（收到房主口令后调游戏方法时置真，避免被自己拦下来）。</summary>
        private static bool _applying;

        private static float _next;

        /// <summary>调过开局的时间点；用来确认那次调用到底有没有生效。</summary>
        private static float _pendingAt;

        internal static void Install(Harmony harmony)
        {
            try
            {
                _roomType = FindType("SmallGameMainMenu");
                if (_roomType == null) { _failed = true; return; }

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _leaveHome = _roomType.GetMethod("LeaveHomeAndNewRoundGameInitialize", Any);
                _playButtonField = _roomType.GetField("playButton", Any);

                if (_leaveHome == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ⚠ 开局闸门：没找到 LeaveHomeAndNewRoundGameInitialize，闸门关闭");
                    return;
                }

                harmony.Patch(_leaveHome, new HarmonyMethod(typeof(HomeGate).GetMethod(
                    nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic)));

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 开局闸门：已就绪（全员确认职业后才能点「出发」；只有房主生成种子）");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 开局闸门初始化失败：" + e.Message);
            }
        }

        /// <summary>两端都确认过职业了，进入"自动进图"流程（由 `Tick` 驱动，不靠人点「出发」）。</summary>
        private static bool _autoLoad;
        private static bool _goLoadSent;
        private static bool _loaded;
        private static bool _hostGoneWarned;
        private static float _nextFollowLog;
        private static float _nextWaitLog;

        // ── W2/W3 的开局限时握手状态（`docs\HANDSHAKE-FIX.md`）──
        /// <summary>房主：种子是什么时候发下去的（-1 = 还没发）。用来算"等了多久"。</summary>
        private static float _seedSentAt = -1f;
        /// <summary>房主：10 秒台阶已经喊过第二次了。</summary>
        private static bool _seedResentOnce;
        /// <summary>房主：25 秒台阶已经强制推进过（只记日志，避免重复打）。</summary>
        private static bool _seedForced;
        /// <summary>客人：下一次催办的时间（-1 = 还没开始计时）。</summary>
        private static float _nextGuestAsk = -1f;
        /// <summary>客人：已经催过几次（最多 3 次，`docs\HANDSHAKE-FIX.md` §3）。</summary>
        private static int _guestAsks;

        /// <summary>房主有没有已经宣布过「一起进图」（给"重发整串口令"用）。</summary>
        internal static bool GoLoadAnnounced => _goLoadSent;

        /// <summary>
        /// **客人：还没收到种子 / 还没收到「一起进图」时，主动开口要。**（W3）
        ///
        /// 为什么必须主动要：`NetMsg.Control` 是"后到覆盖先到"，而"种子"/「一起进图」都是
        /// **一次性**状态，没有下一条可等 —— 丢一个包就永久停在准备房间。
        /// 10/20/30 秒各催一次（最多 3 次）；房主收到 `Step=14` 会把 **种子 + 已发过的口令** 重发一遍。
        /// 只记日志、不伪造任何口令：催不到就明确告诉玩家"房主可能掉线"，而不是假装完成了。
        /// </summary>
        private static void TickGuestAsk()
        {
            try
            {
                if (_failed || RunSync.AmHost) return;

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null || rt.RosterCount <= 1) return;

                // ★ 2026-10-22（用户 m03890）：**还在选职业的时候不许催、也不许弹"房主掉线"。**
                //   以前的漏洞：客人一进准备房间就发现"我有种子、还没有「一起进图」" →
                //   10/20/30 秒一路催到"房主可能掉线了，请重开房间"，
                //   可房主此刻正站在自己的职业界面里等自己选完 —— 根本没有人掉线。
                //   正确的语义是：**只有"全员都确认完职业、轮到房主开局"之后**，等待才算异常。
                if (!AllCareersConfirmed(rt))
                {
                    _nextGuestAsk = -1f;
                    _guestAsks = 0;
                    _guestAsksDone = false;
                    return;
                }

                bool needSeed = !RunSync.SeedArrived;
                bool needGo = RunSync.SeedArrived && !RunSync.GoLoadArrived;
                if (!needSeed && !needGo) { _nextGuestAsk = -1f; return; }

                float now = (float)CoopClock.Seconds;
                if (_nextGuestAsk < 0f) { _nextGuestAsk = now + 10f; return; }
                if (now < _nextGuestAsk) return;
                if (_guestAsks >= 3)
                {
                    if (!_guestAsksDone)
                    {
                        _guestAsksDone = true;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][开局] 已经催了 3 次还没等到" + (needSeed ? "种子" : "「一起进图」") +
                            " —— 房主可能掉线了，请重开房间");
                        Banner.Show("等不到房主的开局信号 —— 请让房主点一下「出发」", 10f);
                    }
                    return;
                }

                _guestAsks++;
                _nextGuestAsk = now + 10f;
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][开局] 等了 " + (10 * _guestAsks) + " 秒还没等到" +
                    (needSeed ? "种子" : "「一起进图」") + " → 请房主重发（Step=14，第 " + _guestAsks + " 次）");
                RunSync.RequestSeedResend();
            }
            catch { }
        }

        private static bool _guestAsksDone;

        /// <summary>还在等哪些人回报种子（只用于日志）。</summary>
        private static string WaitingForSeedAck()
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt?.Roster == null) return "名单为空";
                var sb = new System.Text.StringBuilder();
                for (int i = 1; i < rt.Roster.Count; i++)
                {
                    int seat = rt.Roster[i];
                    if (RunSync.IsSeedAcked(seat)) continue;
                    if (sb.Length > 0) sb.Append('、');
                    sb.Append('P').Append(seat).Append('(').Append(Waiter.Why(seat)).Append(')');
                }
                return sb.Length == 0 ? "都在了" : "等 " + sb;
            }
            catch { return "读不到"; }
        }

        /// <summary>
        /// 开始自动进图。用户 m09728 定的时序就是在这里落地的：
        /// 房主：定种子 → 广播 → 等所有人回报"收到" → 广播"一起进图" → 自己加载；
        /// 客人：收到种子（自动回报）→ 等"一起进图" → 加载。
        /// </summary>
        /// <summary>真的让本机离开交界地进图（走游戏原生的那条函数，`_applying` 跳过闸门自己）。</summary>
        private static void LoadNow()
        {
            object room = null;
            try { room = CareerPicker.HomeRoom(); } catch { }
            if (room == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][开局] 找不到交界地面板，进图交给玩家自己点");
                return;
            }
            StartLocalNative(room);
        }
        internal static void BeginLoad()
        {
            _autoLoad = true;
        }

        internal static void TickAutoLoad()
        {
            if (_loaded) return;

            // ★ 2026-10-22（用户 m03890）：**房主点了「出发」，客人必须自己跟上。**
            //   以前客人的 `_autoLoad` 只在"客人自己点过出发"时才置真 ⇒ 房主一按，
            //   房主自己进图了，客人还站在原地看"等房主说一起进图"（日志里能看到
            //   种子/口令/磁带都到了、就是没加载）。现在：只要在准备房间里、
            //   全员职业都确认了、房主也宣布了「一起进图」，客人自动接手。
            if (!_autoLoad && !RunSync.AmHost)
            {
                try
                {
                    var rt0 = DiceCoopPlugin.Runtime;
                    // ★ 2026-10-24（用户 m03637）：客机点了「出发」、房主立刻进图，客机却不动。
                    //   原因：这里原先还要求 `CareerPicker.HomeRoom() != null` 且
                    //   `AllCareersConfirmed(rt0)` —— 客人的职业确认一旦没登记上（或者准备房间
                    //   对象已经换过），条件永远不成立，客人就一直站在准备房间等。
                    //   房主那边"全员职业已确认"才是权威判据；客人只管收到「一起进图」就接手。
                    if (rt0 != null && rt0.RosterCount > 1 && RunSync.GoLoadArrived)
                    {
                        _autoLoad = true;
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][开局] 房主宣布了「一起进图」→ 客人自动跟进（不用自己再点出发）");
                    }
                    else if (rt0 != null && rt0.RosterCount > 1)
                    {
                        if (CoopClock.Seconds >= _nextFollowLog)
                        {
                            _nextFollowLog = (float)CoopClock.Seconds + 3f;
                            DiceCoopPlugin.Log?.LogInfo(
                                "[Coop][开局] 客人还在等「一起进图」（收到=" + RunSync.GoLoadArrived +
                                " 种子=" + RunSync.SeedArrived + " 房间=" +
                                (CareerPicker.HomeRoom() != null) + "）");
                        }
                    }
                }
                catch { }
            }

            if (!_autoLoad) return;
            try
            {
                var rt = DiceCoopPlugin.Runtime;

                // 自测专用（DICE_COOP_SOLO=1）：一个人也走"先定种子再加载"，用来做
                // "同一颗种子两次生成出来的图是否一样"的对照实验。正常游玩没有这个变量。
                // 注意要放在 rt 判空之前：单人自测时根本没有联机运行期。
                if (string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_SOLO"), "1", StringComparison.Ordinal)
                    && (rt == null || rt.RosterCount <= 1))
                {
                    _loaded = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 自测单人：先定种子再加载");
                    LoadNow();
                    return;
                }

                if (rt == null) return;
                if (rt.RosterCount <= 1)
                {
                    return;   // 一个人：走游戏原来的流程
                }

                if (RunSync.AmHost)
                {
                    if (!_hostSeedSent)
                    {
                        int seed = RunBootstrap.EnsureHostSeed();
                        _hostSeedSent = true;
                        _seedSentAt = (float)CoopClock.Seconds;
                        RunSync.BroadcastSeed(seed);
                        RunSync.BroadcastSeedOffer();
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][开局] 房主已下发种子 " + seed + "，等所有人确认收到再一起进图");
                        return;
                    }

                    if (!RunSync.AllSeedAcked)
                    {
                        // ★ 2026-10-21 20:0x（W2，`docs\HANDSHAKE-FIX.md` §2）：
                        //   丢一个回执就永远开不起来。所以给两个台阶：
                        //     · 10 秒：先"再喊一次"（Step=8），不改变任何判定；
                        //     · 25 秒：**强制推进** —— 但必须**先补种子（Step=5）再发「一起进图」（Step=10）**，
                        //       只发 10 会把一个没收到种子的客人永久甩在准备房间。
                        float waited = _seedSentAt > 0f ? (float)CoopClock.Seconds - _seedSentAt : 0f;

                        if (waited > 10f && !_seedResentOnce)
                        {
                            _seedResentOnce = true;
                            RunSync.BroadcastSeedOffer();
                            DiceCoopPlugin.Log?.LogWarning(
                                "[Coop][开局] 等了 " + waited.ToString("0") + " 秒没等到种子回执 → 再喊一次（Step=8）");
                        }

                        if (waited > 25f)
                        {
                            if (!_seedForced)
                            {
                                _seedForced = true;
                                RunSync.BroadcastSeed(RunSync.HostSeed);
                                RunSync.BroadcastSeedOffer();
                                DiceCoopPlugin.Log?.LogWarning(
                                    "[Coop][开局] 等了 " + waited.ToString("0") +
                                    " 秒仍没回执 → 先补种子再强制宣布「一起进图」（卡死比可能的不同步更糟）");
                                Banner.Show("队友没回应「收到种子」，先强行一起进图（必要时重开一局）", 8f);
                            }
                            // 落到下面正常的"宣布一起进图"路径，不再 return
                        }
                        else
                        {
                            if (CoopClock.Seconds >= _nextWaitLog)
                            {
                                _nextWaitLog = (float)CoopClock.Seconds + 3f;
                                DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 还有队友没回报收到种子，等着（" +
                                                            waited.ToString("0") + " 秒，" + WaitingForSeedAck() + "）");
                            }
                            return;
                        }
                    }

                    if (!_goLoadSent)
                    {
                        _goLoadSent = true;
                        RunSync.BroadcastGoLoad();
                        DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 所有人都收到种子了 → 一起进图（房主先加载）");
                    }

                    _loaded = true;
                    // 房主要负责生成地图 → 录磁带，这中间会有一两秒什么都没有；
                    // 先立起等待页，免得玩家以为卡住去点别的（点出来的命令会和生成撞车）。
                    LoadingGate.SetTitle("正在生成地图");
                    LoadingGate.SetBottom("房主生成中，稍后把地图磁带发给队友");
                    LoadingGate.Show();
                    LoadNow();
                    return;
                }

                if (!RunSync.SeedArrived || !RunSync.GoLoadArrived)
                {
                    // ★ 2026-10-24：口令现在要等房主发完带子才来（见 RunSync.BroadcastGoLoad）。
                    //   如果房主掉线了，这条口令就永远不会来 —— 按事件放行，不看计时。
                    if (RunSync.SeedArrived && PeerHealth.Gone(PeerId.Host))
                    {
                        if (!_hostGoneWarned)
                        {
                            _hostGoneWarned = true;
                            DiceCoopPlugin.Log?.LogWarning(
                                "[Coop][开局] 房主不在了，等不到「一起进图」→ 只能自己按种子开一局（地图可能不同）");
                        }
                        RunSync.GoLoadArrived = true;
                    }
                    return;
                }

                // 关键改动（随机磁带）：**「一起进图」到了也不许进**。
                // 进图 = 马上开始生成地图；而客人这时手里还没有房主那份随机序列，
                // 生成出来的就是"另一张图"（同种子也没用 —— 见 RandomTape 的注释）。
                // 所以在这里等磁带：拿到了就进；5 秒还没拿到就退回老流程并报警（卡死比不同步更糟）。
                if (!MapTapeFlow.GuestMayLoad()) return;

                _loaded = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 种子、「一起进图」和地图磁带都到了 → 本机加载");

                if (MapTapeFlow.TapeArrived)
                {
                    // 还站在交界地、马上就要进图 —— 这时候立等待页是对的。
                    // 进图之后由 `LoadingGate.Tick()` 的兜底收（图一出现就收），
                    // 所以这里**不需要**也**不应该**在 LoadNow 之后再管它。
                    LoadingGate.SetTitle("正在生成地图");
                    LoadingGate.SetBottom("磁带 " + RandomTape.Total + " 项，按房主的随机序列生成");
                    LoadingGate.Show();
                }
                // 超时回退（没磁带）那条路已经在 `GuestMayLoad()` 里 Hide() 过了，这里不再 Show，
                // 否则又会把「没等到磁带…」挂到地图上。

                LoadNow();
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][开局] 自动进图出错：" + e.Message);
            }
        }
        /// <summary>拦住「出发」：人没齐 / 职业没确认完不许走；客人点了就把请求转给房主。</summary>
        private static bool Prefix()
        {
            try
            {
                if (_failed) return true;
                if (_applying) return true;

                // 测进阶时（`DICE_COOP_STOP_AT=career`）LobbyFlow **不再自动开局**，
                // 进图改成"玩家自己点「出发」"：点一下就把原来的种子握手拉起来
                // （房主发种子 → 收齐回执 → 一起进图），玩家不用点第二次。
                //
                // ★ 2026-10-22（用户 m03411）：这一支只该拦**房主自己的**自动开局。
                //   以前连客人的「出发」也一起拦掉 ⇒ 客机点了开始什么都不发，看着就是"只发了个请求没人理"。
                if (AutoPilot.StopAtCareer && RunSync.AmHost)
                {
                    var rtc = DiceCoopPlugin.Runtime;
                    if (rtc != null && rtc.RosterCount > 1 && !AllCareersConfirmed(rtc))
                    {
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][开局] 房主按了「出发」，但还有人没确认职业 —— 先不放行（" + WaitingFor(rtc) + "）");
                        return false;
                    }
                    if (!_autoLoad)
                    {
                        _autoLoad = true;
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][开局] 你按了「出发」→ 走原来的握手：定种子 → 收齐回执 → 一起进图");
                    }
                    return false;
                }

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return true;   // 一个人：原来怎么走就怎么走

                if (!AllCareersConfirmed(rt))
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 还有人没确认职业，先不走（" + WaitingFor(rt) + "）");
                    return false;
                }

                if (RunSync.AmHost)
                {
                    // 房主这一侧的三步（用户 m09728 定的时序）：
                    //   ① 种子定下来 → 先发给所有人
                    //   ② 等所有人回报"收到"（`AllSeedAcked`）
                    //   ③ 再宣布"一起进图"，然后自己才加载
                    if (!_hostSeedSent)
                    {
                        int seed = RunBootstrap.EnsureHostSeed();
                        _hostSeedSent = true;
                        RunSync.BroadcastSeed(seed);
                        RunSync.BroadcastSeedOffer();
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][开局] 房主已下发种子 " + seed + "，等所有人确认收到再一起进图");
                        return false;   // 先不进图
                    }

                    if (!RunSync.AllSeedAcked)
                    {
                        DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 还有队友没回报收到种子，等一下（别连点）");
                        return false;
                    }

                    RunSync.BroadcastGoLoad();
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 所有人都收到种子了 → 一起进图");
                    return true;
                }

                // ★ 客人点「开始游戏」也等于"替房主按「出发」"（用户 m03411）。
                //   以前只在"种子还没到"时才发请求 —— 可房主的种子往往早就到了，
                //   于是客人点了开始什么都不发，只在本地干等「一起进图」。
                if (!StartRequested)
                {
                    StartRequested = true;
                    // 请求已经发出，接下来由 `TickAutoLoad` 接手本机的加载
                    // （房主的种子/「一起进图」/地图磁带一到就进图，不用再点第二次）。
                    _autoLoad = true;
                    RunSync.RequestStart();
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 我是客人，已请房主替他按「出发」（Step=7）；等种子/口令到了再进局");
                    Banner.Show("已请房主开始 —— 等它发种子和地图", 4f);
                }

                if (!RunSync.SeedArrived)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 还在等房主的种子，先不进局（别连点）");
                    return false;
                }

                // 种子到手了，但要等房主那句"一起进图"，两边才会同时加载（用户 m09728）
                if (!RunSync.GoLoadArrived)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 种子已收到，等房主说「一起进图」");
                    return false;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 房主宣布进图 → 本机加载，地图结构与房主同构");
                return true;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][开局] 闸门出错，放行：" + e.Message);
                return true;
            }
        }

        /// <summary>房主收到客人的开局请求：替他按「出发」，走完整的种子握手。</summary>
        internal static void HostStartByRequest()
        {
            try
            {
                if (!RunSync.AmHost) return;

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null) return;

                // 用户 m03411 的规则：**所有人选完职业之后**，任何人点「开始游戏」都算替房主点了「出发」。
                // 之前这里直接 `StartLocalNative`：既跳过了"定种子 → 收齐回执 → 一起进图"这段，
                // 又要求房主此刻正好站在交界地里 —— 房主在别处就只写一行"忽略"，客人看着像没反应。
                if (!AllCareersConfirmed(rt))
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 队友点了开始，但还有人没确认职业 —— 等选完再开");
                    Banner.Show("队友点了开始 —— 还有人没选完职业", 4f);
                    return;
                }

                if (_autoLoad)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 队友点了开始，房主已经在开局流程里了");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][开局] 队友点了「开始游戏」→ 房主替所有人按「出发」：定种子 → 收齐回执 → 一起进图");
                Banner.Show("队友点了开始 —— 房主正在开局", 4f);
                BeginLoad();
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][开局] 替队友开局失败：" + e.Message);
            }
        }

        /// <summary>房主宣布开局之后，客人按同一条路径进图。</summary>
        internal static void GuestStartByHost()
        {
            try
            {
                var room = CareerPicker.HomeRoom();
                if (room == null) return;
                DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 房主宣布开局 —— 跟着进图");
                StartLocalNative(room);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][开局] 跟着开局失败：" + e.Message);
            }
        }

        private static void StartLocalNative(object room)
        {
            try
            {
                // 开局前把进阶箱摆成"房间设置里的那个数"（房主读自己的设置就是原值；客人被拉到房主的数）。
                // 游戏是在 `LeaveHomeAndNewRoundGameInitialize()` 里读 `ascensionBox.GetAscensionLevel()`
                // 写进这一局的，所以必须**在离开房间之前**设好（见 AscensionControl 顶部注释）。
                //
                // ★ 2026-10-22（用户 m03411）：以前一律按 `RoomSettings.AscensionLevel` 覆盖，
                //   而玩家用游戏自带的「进阶」箱子改等级时 RoomSettings 不会跟着变 ⇒ 两边都被摁成 0。
                //   现在房主先读**场上那个箱子的真实值**，以它为准，并把它当房间设置发给客人。
                if (RunSync.AmHost && AscensionControl.TryRead(out int live) && live != RoomSettings.AscensionLevel)
                {
                    RoomSettings.AscensionLevel = live;
                    RunSync.BroadcastRoom();
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][进阶] 房主这边选的是 " + live + " 级 → 就按它开局（已通知队友）");
                }

                if (RunSync.RoomArrived || RunSync.AmHost)
                    AscensionControl.SetLevel(RoomSettings.AscensionLevel);

                _applying = true;
                _leaveHome.Invoke(room, null);
            }
            finally
            {
                _applying = false;
            }
            _pendingAt = (float)CoopClock.Seconds;
        }

        /// <summary>
        /// 调完开局之后要确认它**真的生效了**。
        /// 以前没有这一步：调用被静默吞掉（职业没确认、命令队列正忙、房间对象是未激活的）
        /// 时，界面上什么都不会发生，日志也只写"替队友开局"看不出失败 —— 用户 m07770 就是
        /// 从这个角度质疑"多人时别人发来的开始请求你是不是也执行不了"。
        /// </summary>
        internal static void VerifyStart()
        {
            if (_pendingAt <= 0f) return;
            if (CoopClock.Seconds - _pendingAt < 2f) return;

            _pendingAt = 0f;
            if (InMap())
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 开局生效，已经在地图上了");
                return;
            }

            var room = CareerPicker.HomeRoom();
            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][开局] ⚠ 开局调用没有生效：2 秒后还站在原地" +
                "（房间=" + (room != null) + "，多半是职业没全员确认或命令队列正忙）");
        }

        private static bool InMap()
        {
            try
            {
                var mmType = FindType("MapManager");
                if (mmType == null) return false;
                var instF = mmType.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                var mm = instF != null ? instF.GetValue(null) : null;
                if (mm == null) return false;
                var m = mmType.GetMethod("GetCurrentMapNode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return m != null && m.Invoke(mm, null) != null;
            }
            catch { return false; }
        }

        /// <summary>还没确认职业的人（用来在日志里说清在等谁）。</summary>
        private static string WaitingFor(Diceomancer.Coop.CoopRuntime rt)
        {
            try
            {
                var panel = CareerPicker.Panel(CareerPicker.HomeRoom());
                bool meDone = panel != null && CareerPicker.IsSubmitted(panel);

                var waiting = "";
                try
                {
                    foreach (var seat in rt.Roster)
                    {
                        if (seat == DiceCoopPlugin.LocalPeerIndex) continue;
                        if (!RunSync.IsPeerReady(seat)) waiting += (waiting.Length > 0 ? "、" : "") + "P" + seat;
                    }
                }
                catch { }

                if (!meDone) waiting += (waiting.Length > 0 ? "、" : "") + "我";
                return waiting.Length > 0 ? "等 " + waiting : "都在了";
            }
            catch { return "未知"; }
        }

        /// <summary>
        /// 全员（含自己）职业都确认完了吗。
        ///
        /// ★ 2026-10-21 19:5x（W1，`docs\HANDSHAKE-FIX.md` §1）：
        ///   旧版只认名单：队友掉线（尤其是房主掉线时名单不收缩）→ 这里**永远等不到**，
        ///   「出发」按钮永久禁用。现在：**已经不在的人按已确认处理**。
        ///
        ///   判据用 `Waiter.PeerGoneConservative`（不是 `PeerGone`）—— 它把"从没收到过心跳"
        ///   （准备房间可能还没有 `CharacterPlayer`，心跳根本没开始发）一律当成"还在"，
        ///   避免开局头两秒把所有人都判成走了、按钮提前放行。
        /// </summary>
        private static bool AllCareersConfirmed(Diceomancer.Coop.CoopRuntime rt)
        {
            try
            {
                var room = CareerPicker.HomeRoom();
                var panel = CareerPicker.Panel(room);
                if (panel != null && !CareerPicker.IsSubmitted(panel))
                {
                    return false;
                }

                bool all = true;

                foreach (var seat in rt.Roster)
                {
                    if (seat == DiceCoopPlugin.LocalPeerIndex) continue;
                    if (RunSync.IsPeerReady(seat)) continue;

                    if (Waiter.PeerGoneConservative(seat))
                    {
                        if (_goneLogged.Add(seat))
                            DiceCoopPlugin.Log?.LogInfo(
                                "[Coop][开局] P" + seat + " 已经不在（" + Waiter.Why(seat) +
                                "）→ 职业确认按已完成处理，不再等他");
                        continue;
                    }

                    all = false;
                    break;
                }

                return all;
            }
            catch { return false; }
        }


        private static readonly HashSet<int> _goneLogged = new HashSet<int>();

        /// <summary>
        /// 会话结束时复位。`HomeGate` 原来**没有** `Reset()`（`docs\HANDSHAKE-FIX.md` §6.3），
        /// 于是同一个进程开第二局时 `_loaded` 还是 true、`TickAutoLoad()` 第一行就 return ——
        /// W2/W3 的兜底（重发种子 / 强制推进）永远跑不到。
        /// </summary>
        internal static void Reset()
        {
            _goneLogged.Clear();
            _loaded = false;
            _goLoadSent = false;

            // ★ W2/W3 的兜底状态必须一起清（2026-10-22 补）：
            //   以前只清 `_loaded`/`_goLoadSent`，于是同一个进程开第二局时
            //   `_hostSeedSent` 还是 true（房主不再下发种子）、`_seedResentOnce`/`_seedForced`
            //   还是 true（10 秒重喊与 25 秒强推**再也不会跑**）、`_guestAsks` 还是 3（客人不再催），
            //   兜底等于只在第一局有效 —— 这正是"第二局偶尔又卡在准备房间"的来源。
            _hostSeedSent = false;
            _seedSentAt = -1f;
            _seedResentOnce = false;
            _seedForced = false;
            _nextWaitLog = 0f;

            _nextGuestAsk = -1f;
            _guestAsks = 0;
            _guestAsksDone = false;

            _autoLoad = false;
            StartRequested = false;
            _applying = false;
            _pendingAt = 0f;
        }

        /// <summary>每帧：把「出发」的可点状态跟着"全员确认"走（锁住就是按钮点不动）。</summary>
        internal static void Tick()
        {
            TickAutoLoad();
            TickGuestAsk();
            try
            {
                if (_failed) return;
                VerifyStart();
                if (CoopClock.Seconds < _next) return;
                _next = (float)CoopClock.Seconds + 0.4f;

                var room = CareerPicker.HomeRoom();
                if (room == null || _playButtonField == null) return;

                var go = _playButtonField.GetValue(room) as GameObject;
                if (go == null) return;

                var rt = DiceCoopPlugin.Runtime;
                bool solo = rt == null || rt.RosterCount <= 1;
                bool canGo = solo || AllCareersConfirmed(rt);

                SetInteractable(go, canGo);
            }
            catch { }
        }

        private static void SetInteractable(GameObject go, bool on)
        {
            try
            {
                // ★ 2026-10-22（用户 m03890）：**只要有人没选完职业，「出发」要在所有人屏幕上都锁住。**
                //   以前只对第一个带 `interactable` 的组件下手，按钮上一多半是
                //   `Selectable` + 一个自定义按钮类，漏掉哪个都还是能点；另外"锁住"不能只靠逻辑拦截 ——
                //   玩家看到的必须是灰的、点不动的。所以这里是"全部组件 + 半透明 + 不接收点击"三件套。
                int count = 0;
                var comps = Interactables(go);
                for (int i = 0; i < comps.Count; i++)
                {
                    var mb = comps[i];
                    if (mb == null) { _interactCache = null; continue; }
                    var p = InteractableProp(mb.GetType());
                    if (p != null)
                    {
                        try { if ((bool)p.GetValue(mb, null) != on) p.SetValue(mb, on, null); count++; } catch { }
                    }
                }

                var cg = go.GetComponent<CanvasGroup>();
                if (cg == null && !on) cg = go.AddComponent<CanvasGroup>();
                if (cg != null)
                {
                    cg.alpha = on ? 1f : 0.45f;
                    cg.interactable = on;
                    cg.blocksRaycasts = on;
                }

                if (count == 0 && !_noInteractableLogged)
                {
                    _noInteractableLogged = true;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][开局] ⚠ 「出发」按钮上没找到 interactable 属性：只能靠闸门拦，视觉上锁不住");
                }
            }
            catch { }
        }

        private static bool _noInteractableLogged;

        // 「出发」按钮上的组件缓存：原来每 0.4 秒做一次
        // `GetComponentsInChildren<MonoBehaviour>(true)`（每次新数组）+ 逐组件反射找
        // `interactable`。按钮在一局里不会换，把它缓存住；只有按钮对象换了、
        // 或者缓存里出现已销毁的组件时才重建。
        private static GameObject _interactOwner;
        private static List<Component> _interactCache;
        private static readonly Dictionary<Type, PropertyInfo> _interactProps =
            new Dictionary<Type, PropertyInfo>();

        private static List<Component> Interactables(GameObject go)
        {
            if (_interactCache != null && _interactOwner == go) return _interactCache;

            _interactOwner = go;
            _interactCache = new List<Component>(8);
            try
            {
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    if (InteractableProp(mb.GetType()) != null) _interactCache.Add(mb);
                }
            }
            catch { _interactCache = new List<Component>(0); }
            return _interactCache;
        }

        private static PropertyInfo InteractableProp(Type t)
        {
            PropertyInfo p;
            if (_interactProps.TryGetValue(t, out p)) return p;
            try
            {
                p = t.GetProperty("interactable",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.PropertyType != typeof(bool)) p = null;
            }
            catch { p = null; }
            _interactProps[t] = p;
            return p;
        }

        private static Type FindType(string name)
        {
            foreach (var t in StaticReferences.GameAssembly().GetTypes())
                if (t.Name == name || t.FullName == name) return t;
            return null;
        }
    }
}
