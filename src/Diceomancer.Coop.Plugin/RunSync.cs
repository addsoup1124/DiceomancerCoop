using System;
using System.Collections.Generic;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 开局协商 —— 联机流程的全部"跨机口令"都在这里。
    ///
    /// 一局的真实顺序（用户定的，也是唯一说得通的顺序）：
    ///
    ///   主菜单 ── 点「联机游戏」──▶ 房间（等人）── 两人都在 ──▶ 一起进准备房间
    ///        ──▶ 一起选职业 ── 双方都确认 ──▶ 一起进游戏
    ///
    /// 对应的口令（`RunStartAction.Step`）：
    ///   4 = 房主：大家一起去选职业（先加载准备房间）
    ///   1 = 房主：这是我的三色（客人照着选，起始牌组才一样）
    ///   3 = 任意一方：我这边职业确认完了
    ///   2 = 房主：现在开局
    ///
    /// 铁律：**任何一步都不许"猜"**。没收到口令就原地等着，
    /// 绝不靠计时器假装对面已经就位 —— 那样只会两边各走各的。
    /// </summary>
    internal static class RunSync
    {
        // ── 收到的口令 ──────────────────────────────────────────

        /// <summary>房主说：一起去选职业（先去准备房间）。</summary>
        internal static bool GoToCareerArrived;

        /// <summary>
        /// 本房间是续局（房主在「接着上次」里建的房）。
        /// 两端进场时走「继续游戏」载入各自存档，不进交界地（用户 m03103）。
        /// </summary>
        internal static bool RoomIsResume;

        /// <summary>房主的三色已经收到。`HostColors` 才有意义。</summary>
        internal static bool ColorsArrived;

        internal static int[] HostColors;

        /// <summary>房主说自己职业确认完了。</summary>
        internal static bool HostReady;

        /// <summary>
        /// 已经确认完职业的同伴（座位号集合）。
        ///
        /// 不能再用一个 bool：三个人以上时"有一个人确认了"不等于"所有人都确认了"，
        /// 房主必须等**每一个**还在房间里的人都确认，才能宣布开局。
        /// </summary>
        internal static readonly HashSet<int> ReadyPeers = new HashSet<int>();



        /// <summary>
        /// 每个座位选的三色（`Step=1`）。**谁都能发自己的**，所以在交界地就能看到队友选了什么职业，
        /// 不用等进局。0/1/2 对应游戏里的水/火/心，只用来显示。
        /// </summary>
        internal static readonly Dictionary<int, int[]> PeerColors = new Dictionary<int, int[]>();

        /// <summary>某个座位选的三色；还没选到就返回 null。</summary>
        internal static int[] ColorsOf(int seat)
        {
            int[] c;
            return PeerColors.TryGetValue(seat, out c) ? c : null;
        }

        /// <summary>房间里除房主以外的人是不是都确认完了。</summary>
        internal static bool AllPeersReady
        {
            get
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Roster.Count <= 1) return true;
                for (int i = 1; i < rt.Roster.Count; i++)
                    if (!ReadyPeers.Contains(rt.Roster[i])) return false;
                return true;
            }
        }

        /// <summary>房主说：现在开局。</summary>
        internal static bool GoArrived;

        /// <summary>已经收到房主的 runSeed。`HostSeed` 才有意义。</summary>
        internal static bool SeedArrived;

        /// <summary>收到过房主的房间设置（进阶 / 敌人倍数）。紫雾倍率已退役（2026-10-23，m02612），线序里那个槽位留着不用。</summary>
        internal static bool RoomArrived;

        /// <summary>房主这一局的种子。地图/遭遇/起手牌全靠它一致。</summary>
        internal static int HostSeed;

        /// <summary>房主说：种子已经定下来了（下一步只等大家确认收到）。</summary>
        internal static bool SeedOffered;

        /// <summary>房主说：一起进图。</summary>
        internal static bool GoLoadArrived;

        /// <summary>收到过种子的客人（房主的确认表）。</summary>
        private static readonly System.Collections.Generic.HashSet<int> _seedAcked = new System.Collections.Generic.HashSet<int>();

        /// <summary>
        /// 收到过**地图磁带**的客人（房主的确认表，`Step=12`）。
        ///
        /// 为什么单独一张表、不复用 `_seedAcked`：种子和磁带是两件事，而且顺序是反的 ——
        /// 种子先到（大家才好一起选职业），磁带要等房主先长完一张图才发得出来。
        /// 混在一起的话，"种子齐了"会被误判成"磁带也齐了"，房主就会在客人拿到带子之前放行。
        /// </summary>
        private static readonly System.Collections.Generic.HashSet<int> _tapeAcked = new System.Collections.Generic.HashSet<int>();

        /// <summary>某个座位是不是已经回报过"磁带已就绪"。</summary>
        internal static bool IsTapeAcked(int seat) => _tapeAcked.Contains(seat);

        /// <summary>这个座位回报过"收到种子"了吗（只用于日志/诊断）。</summary>
        internal static bool IsSeedAcked(int seat) => _seedAcked.Contains(seat);

        /// <summary>房间里所有人都回报过"磁带已就绪"了？一个人玩时恒 true。</summary>
        internal static bool AllTapeAcked
        {
            get
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Roster.Count <= 1) return true;
                for (int i = 1; i < rt.Roster.Count; i++)
                    if (!_tapeAcked.Contains(rt.Roster[i])) return false;
                return true;
            }
        }

        internal static int RosterSize => DiceCoopPlugin.Runtime?.RosterCount ?? 1;

        /// <summary>所有人都回报过"收到种子"了？一个人玩时恒 true。</summary>
        internal static bool AllSeedAcked
        {
            get
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Roster.Count <= 1) return true;
                for (int i = 1; i < rt.Roster.Count; i++)
                {
                    int seat = rt.Roster[i];
                    if (_seedAcked.Contains(seat)) continue;

                    // ★ 2026-10-21 20:0x（W2）：**已经不在的人不再等**。
                    //   旧版只认名单：房主掉线时名单不收缩 → 客人的回执永远不来 → 永久卡在准备房间。
                    //   用保守判据（`PeerGoneConservative`），以免开局头两秒心跳还没到就把人判成走了。
                    if (Waiter.PeerGoneConservative(seat)) continue;

                    return false;
                }
                return true;
            }
        }

        /// <summary>房主：宣布"种子已定"。</summary>
        internal static void BroadcastSeedOffer()
        {
            Send(8, -1, -1, -1, "种子已定");
        }

        /// <summary>房主：宣布"一起进图"。</summary>
        internal static void BroadcastGoLoad()
        {
            // ★ 2026-10-24（用户 m04091）：这里一度改成"带子没发出去就压着口令"。
            //   实测立刻死锁：房主要**先加载**才会生成地图、才会录出带子，
            //   口令被压住 → 两端口令等不来回合 → 谁也进不去。
            //   正确做法：口令照发，**由客机那边等带子**（GuestMayLoad 只认"磁带到达"）。
            Send(10, -1, -1, -1, "一起进图");
        }

        /// <summary>客人：回报"收到种子了"。</summary>
        private static void SeedAck()
        {
            Send(9, -1, -1, -1, "收到种子");
        }

        /// <summary>
        /// 房主：地图磁带在路上（`Step=11`）。这只是个旗子 —— 真正的带子随后由
        /// <see cref="MapTapeFlow"/> 用 <see cref="MapTapeAction"/> 单独发（`RunStartAction` 只有三个 int，
        /// 塞不下几十万位的序列）。
        /// </summary>
        internal static void BroadcastTapeReady(int gen, int entries, int nodes)
        {
            Send(11, gen, entries, nodes, "地图磁带：" + entries + " 项取值 / " + nodes + " 个节点");
        }

        /// <summary>客人：磁带已经装好了（`Step=12`）。房主收齐这张表才收起等待页、放行一起进图。</summary>
        internal static void TapeAck()
        {
            Send(12, -1, -1, -1, "磁带已就绪");
        }

        /// <summary>
        /// 客人：**还没收到磁带，请房主把刚才那条再发一遍**（`Step=13`）。
        /// 为什么要有这一步：`Sync` 走的 `NetMsg.Control` 是"后到覆盖先到"，丢一个包就永远
        /// 收不到了 —— 而磁带是**一次性**的状态，没有下一条可等。所以只能让客人开口要。
        /// </summary>
        internal static void RequestTapeResend()
        {
            Send(13, -1, -1, -1, "请求重发地图磁带");
        }

        /// <summary>客人：种子/「一起进图」也没到，请房主重发那两样（`Step=14`）。</summary>
        internal static void RequestSeedResend()
        {
            Send(14, -1, -1, -1, "请求重发种子");
        }
        // ── 发口令 ──────────────────────────────────────────────

        /// <summary>房主：宣布"大家一起去选职业"。</summary>
        internal static void BroadcastGoToCareer()
        {
            Send(4, -1, -1, -1, "一起去选职业");
        }

        /// <summary>房主：把自己的三色发下去。</summary>
        internal static void BroadcastColors(int[] colors)
        {
            if (colors == null || colors.Length == 0)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][开局] 职业颜色还没定，不广播");
                return;
            }

            Send(1,
                 colors.Length > 0 ? colors[0] : -1,
                 colors.Length > 1 ? colors[1] : -1,
                 colors.Length > 2 ? colors[2] : -1,
                 "职业配置");
        }

        /// <summary>任意一方：我这边职业确认完了。</summary>
        /// <summary>某个座位是不是已经确认完职业了。</summary>
        internal static bool IsPeerReady(int seat)
        {
            try { return seat == 0 ? HostReady : ReadyPeers.Contains(seat); }
            catch { return false; }
        }

        /// <summary>客人：我要开始了 —— 请房主替他开这一局（种子只能房主生成）。</summary>
        internal static void RequestStart()
        {
            Send(7, -1, -1, -1, "我想开始（请房主开局）");
        }

        internal static void BroadcastReady()
        {
            Send(3, -1, -1, -1, "我职业确认完了");
        }

        /// <summary>房主：宣布开局。</summary>
        internal static void BroadcastGo()
        {
            Send(2, -1, -1, -1, "现在开局");
        }

        /// <summary>
        /// 房主：把本局种子发下去。这是"两人同一张地图"的地基 ——
        /// 地图/遭遇/起手牌都由 `RunRandom.World` 这条流生成，而它按 `RunSeed` 播种。
        /// </summary>
        internal static void BroadcastSeed(int seed)
        {
            Send(5, seed, -1, -1, "本局种子 " + seed);
        }

        /// <summary>房主把房间设置发下来（进阶等级 / 敌人血量倍数）。</summary>
        internal static void BroadcastRoom()
        {
            int asc = RoomSettings.AscensionLevel;
            int enemy = RoomSettings.EnemyHpMultiplier;
            int shared = RoomSettings.SharedDicePool ? 1 : 0;
            // C2 原本空着（一直是 0），拿来带「本房间是续局」这个标志，
            // 这样不用动 Core 的协议结构（Core 一改，两端必须同时换 DLL）。
            int resume = LobbyFlow.Resuming ? 1 : 0;
            // ★ 2026-10-26：名单的补发口。历史上名单只在 `PeerChanged`（人来/人走）时广播一次，
            // 客机只要漏收一帧，就一直按"自己和房主 = 2 人"推算（`RosterCount` 的兜底值来自
            // `LiteNetTransport.PlayerCount`，客机侧那个值恒为 2），三人房会因此静默失效：
            // 回合闸门以为没有别人要等、难度倍数按 2 人算。房间设置是每次开局必发的一条，
            // 顺手把名单捎上，代价为零。
            try { DiceCoopPlugin.Runtime?.BroadcastRoster(); }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][开局] 名单补发失败：" + ex.Message); }
            Send(6, asc, enemy, resume,
                 $"房间设置 进阶{asc} 敌人{enemy}倍 死锁改骰={(shared != 0 ? "全队共用" : "各人一份")}" +
                 (resume != 0 ? "（续局）" : ""), shared);
        }

        private static void Send(int step, int c0, int c1, int c2, string what, int c3 = 0)
        {
            var act = new RunStartAction
            {
                Step = step,
                C0 = c0,
                C1 = c1,
                C2 = c2,
                C3 = c3,
                FromPeer = DiceCoopPlugin.LocalPeerIndex
            };

            DiceCoopPlugin.Log?.LogInfo($"[Coop][开局] → 发出口令：{what}（Step={step}）");

            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null) { DiceCoopPlugin.Log?.LogWarning("[Coop][开局] 还没连上，口令没发出去"); return; }
                Sync.Send(act);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][开局] 发送失败：" + ex.Message);
            }
        }

        // ── 收口令 ──────────────────────────────────────────────

        internal static ExecuteOutcome ApplyRemote(RunStartAction act)
        {
            if (act == null) return ExecuteOutcome.Discarded;

            switch (act.Step)
            {
                case 7:
                    if (act.FromPeer != 0)
                    {
                        DiceCoopPlugin.Log?.LogInfo("[Coop][开局] P" + act.FromPeer + " 请求开始");
                        HomeGate.HostStartByRequest();
                    }
                    return ExecuteOutcome.Applied;

                case 4:
                    GoToCareerArrived = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 房主说：一起去选职业");
                    return ExecuteOutcome.Applied;

                case 1:
                    PeerColors[act.FromPeer] = new[] { act.C0, act.C1, act.C2 };
                    if (act.FromPeer == 0)
                    {
                        HostColors = new[] { act.C0, act.C1, act.C2 };
                        ColorsArrived = true;
                        DiceCoopPlugin.Log?.LogInfo($"[Coop][开局] 收到房主的职业配置：{act.C0}/{act.C1}/{act.C2}");
                    }
                    else
                    {
                        DiceCoopPlugin.Log?.LogInfo($"[Coop][开局] P{act.FromPeer} 选了职业：{act.C0}/{act.C1}/{act.C2}");
                    }
                    return ExecuteOutcome.Applied;

                case 3:
                    if (act.FromPeer == 0)
                    {
                        HostReady = true;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 房主职业确认完了");
                    }
                    else
                    {
                        ReadyPeers.Add(act.FromPeer);
                        DiceCoopPlugin.Log?.LogInfo($"[Coop][开局] P{act.FromPeer} 职业确认完了");
                    }
                    return ExecuteOutcome.Applied;

                case 2:
                    GoArrived = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 收到开局通知");
                    // 0.4.6.34：房主本地与客机收到同一 Step=2 时同步清零 + 锁座
                    // （ResetForNewRun / LockRunSeats 都由这条既有口令驱动，不动线协议）。
                    try
                    {
                        var rt0 = DiceCoopPlugin.Runtime;
                        if (rt0 != null)
                        {
                            rt0.ResetRunSeats();
                            rt0.ResetForNewRun();
                            rt0.LockRunSeats();
                        }
                    }
                    catch (Exception ex)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][开局] Reset/Lock seats 失败：" + ex.Message);
                    }
                    return ExecuteOutcome.Applied;

                case 5:
                    HostSeed = act.C0;
                    if (!SeedArrived)
                    {
                        SeedArrived = true;
                        DiceCoopPlugin.Log?.LogInfo($"[Coop][开局] 收到房主的种子：{act.C0} —— 本机按它生成地图");
                    }
                    // 收到种子立刻回报一声，房主齐了才放大家一起进图（用户 m09728 的"等所有人都收到种子"）
                    if (!AmHost) SeedAck();
                    return ExecuteOutcome.Applied;

                case 8:
                    // 房主说"种子已定，准备进图"（这一步只是让客人把准备工作做完）
                    SeedOffered = true;
                    return ExecuteOutcome.Applied;

                case 9:
                    if (AmHost && act.FromPeer > 0)
                    {
                        _seedAcked.Add(act.FromPeer);
                        DiceCoopPlugin.Log?.LogInfo(
                            $"[Coop][开局] P{act.FromPeer} 说收到种子了（{_seedAcked.Count}/{RosterSize - 1}）");
                    }
                    return ExecuteOutcome.Applied;

                case 10:
                    GoLoadArrived = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 房主说：一起进图");
                    return ExecuteOutcome.Applied;

                case 11:
                    // 房主长完图了，带子正在路上。这一步只是提前告诉客人"别急，等一下就有"，
                    // 免得客人误以为磁带丢了、5 秒后自己按种子先跑。
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop][开局] 房主说：地图磁带在路上（第 {act.C0} 次生成，{act.C1} 项取值 / {act.C2} 个节点）");
                    return ExecuteOutcome.Applied;

                case 12:
                    if (AmHost && act.FromPeer > 0)
                    {
                        _tapeAcked.Add(act.FromPeer);
                        DiceCoopPlugin.Log?.LogInfo(
                            $"[Coop][开局] P{act.FromPeer} 说磁带已就绪（{_tapeAcked.Count}/{RosterSize - 1}）");
                    }
                    return ExecuteOutcome.Applied;

                case 13:
                    // 客人没收到磁带，请求重发。限流在 MapTapeFlow 里做（同一个 peer 10 秒最多 2 次）。
                    if (AmHost && act.FromPeer > 0) MapTapeFlow.OnResendRequested(act.FromPeer, true);
                    return ExecuteOutcome.Applied;

                case 14:
                    // 客人的种子/「一起进图」也没到（多半是开局那几个包就丢了）。
                    if (AmHost && act.FromPeer > 0) MapTapeFlow.OnResendRequested(act.FromPeer, false);
                    return ExecuteOutcome.Applied;

                case 6:
                    // 房间设置：进阶 / 敌人血量倍数（C2 以前是紫雾倍率×10，已退役，恒 0）
                    RoomSettings.AscensionLevel = act.C0;
                    RoomSettings.EnemyHpMultiplier = act.C1 < 1 ? 1 : act.C1;
                    RoomSettings.SharedDicePool = act.C3 != 0;
                RoomIsResume = act.C2 != 0;
                if (RoomIsResume)
                    DiceCoopPlugin.Log?.LogInfo("[Coop][开局] 房主说：这一局是续局 → 我也用「继续游戏」进场");
                    RoomArrived = true;
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop][开局] 收到房主的房间设置：进阶 {act.C0} / 敌人 ×{act.C1} / 死锁改骰={(act.C3 != 0 ? "全队共用" : "各人一份")}");

                    // **开局前的进阶听房主的**（用户 m02953）：把准备房间那个进阶箱拉到房主的数。
                    // 拉不动也没关系（客人自己没解锁那么高）—— 开局后 AscensionSync 会把局内数值钉成房主的。
                    if (!AmHost) AscensionControl.SetLevel(act.C0);
                    return ExecuteOutcome.Applied;
            }

            return ExecuteOutcome.Discarded;
        }

        /// <summary>我是房主吗？（`PeerId` 是 0）</summary>
        internal static bool AmHost => DiceCoopPlugin.LocalPeerIndex == 0;

        internal static void Reset()
        {
            DiceBudget.Reset();
            GoToCareerArrived = false;
            RoomIsResume = false;
            ColorsArrived = false;
            HostColors = null;
            HostReady = false;
            ReadyPeers.Clear();
            GoArrived = false;
            RoomArrived = false;
            _tapeAcked.Clear();

            // ★ 2026-10-21 19:5x：**开局握手的状态也必须清**（`docs\HANDSHAKE-FIX.md` §6.3）。
            //   不清的后果：同一进程开第二局时 `SeedArrived / GoLoadArrived` 还是上一局的 true，
            //   `HomeGate.TickAutoLoad()` 第一行就直接 return —— 于是 W2/W3 的兜底
            //   （重发种子 / 强制推进）永远跑不到，看起来像"改完没生效"。
            //   同局残留的 `_seedAcked` 也会骗过 `AllSeedAcked`。
            SeedArrived = false;
            SeedOffered = false;
            GoLoadArrived = false;
            HostSeed = 0;
            _seedAcked.Clear();
        }

        internal static string DebugState()
        {
            return $"选职业={GoToCareerArrived} 三色={ColorsArrived} 房主确认={HostReady} " +
                   $"同伴确认={ReadyPeers.Count}人 全员就绪={AllPeersReady} 开局={GoArrived}";
        }
    }
}
