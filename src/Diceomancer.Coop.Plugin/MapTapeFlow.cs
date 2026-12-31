using System;
using System.Collections.Generic;
using UnityEngine;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 地图磁带的握手 —— 把"房主录制 → 广播 → 客人装载 → 回报 → 一起进图"这一串钉在一起。
    ///
    /// 时序（用户定的，也是唯一不打架的顺序）：
    /// <code>
    /// 房主：定种子 → 广播种子 → 等全员回报 → 宣布「一起进图」→ 自己进图、生成地图
    ///         ↓（地图长完，随机取值全录进磁带）
    ///       Step=11 磁带在路上 → 广播 MapTapeAction(int[] Tape)
    ///         ↓
    ///       Step=12 全员回报「磁带已就绪」→ 收起等待页
    ///
    /// 客人：收种子 → 收「一起进图」→ **不进图**（这时候进图就会用自己的随机生成一张不一样的图）
    ///         ↓ 等磁带
    ///       收到 MapTapeAction → RandomTape.LoadTape → Step=12 回报 → **这时才进图**
    ///         ↓（生成期每个随机取值都念磁带）
    ///       生成结束 → 结构自检 → 收起等待页
    /// </code>
    ///
    /// 为什么客人不能"先自己长图，等磁带到了再改"：地图是**长出来就定死**的结构
    /// （节点类型在生成时就按随机数选完了），事后改只会变成两张图的缝合 —— 这正是
    /// `STATUS.md` P0 里"差 1 个节点"的来源。所以宁可晚两秒进图。
    /// </summary>
    internal static class MapTapeFlow
    {
        /// <summary>客人侧：磁带已经装进 `RandomTape` 了，可以开始生成。</summary>
        internal static bool TapeArrived { get; private set; }

        /// <summary>
        /// 每收下一条带子就 +1。换章时要等的就是"来了一条新的"（见 <c>CommandSync.ChapterMove</c>）。
        /// 用它当判据而不是用时间：带子到了就是到了，没到就是没到。
        /// </summary>
        internal static int TapeSeq { get; private set; }

        // ★ 用户 m03175：「按章节缓存多条带子 / 客机自己取出缓存带子」这一整套**已删除**。
        //   换图改成"全员报名才换"以后，客机不可能在自己还没走到下一章的时候收到下一章的新带子 ——
        //   房主的带子是"人齐了、图长完了"那一刻才发的，发的时候客机已经站在令上了。
        //   所以只需要**一条当前带子 + 等待**，不需要按章节存多份
        //   （多份那套的唯一后果就是客机在错误时机把手里的带子换掉，长出一张缝合图）。

        /// <summary>房主侧：磁带已经发出去（发过就不再发）。</summary>
        private static bool _tapeSent;

        /// <summary>房主侧：已经播报过"全员都拿到磁带了"。</summary>
        private static bool _allAcked;

        /// <summary>客人什么时候开始等磁带的（0 = 还没开始等）。</summary>
        private static float _waitTapeAt;

        /// <summary>等太久已经告警过（只告警一次）。</summary>
        private static bool _fallbackWarned;

        /// <summary>本次生成结束的时刻，用来给"等回报"设个上限。</summary>
        private static float _genEndedAt;

        /// <summary>
        /// 客人等磁带期间"第几次开口要"（0 = 还没要过）。没有上限，一直到收到为止。
        /// 为什么是 3 / 8 / 15 秒三档而不是匀速重试：
        /// 3 秒覆盖"包丢了"这种一次就好的情况；8 秒给房主还在长图的正常情况留余地；
        /// 15 秒兜住"房主生成特别慢"；过了 15 秒还不到，基本就是房主那边根本没发出磁带
        /// （它还在长图，或者压根没生成），再要也是白发，只会占带宽 —— 交给 30 秒的超时兜底。
        /// </summary>
        private static int _requests;


        /// <summary>
        /// 客人已经真的开始生成地图了（`RandomTape` 的窗口打开过）。
        /// 之后迟到的磁带一律丢掉 —— 半张图按旧序列、半张按新序列比不同步更糟。
        /// </summary>
        private static bool _genStarted;

        /// <summary>房主：按 peer 记"上次给他的重发时间"，用来限流（见 <see cref="ResendWindow"/>）。</summary>
        private static readonly Dictionary<int, List<float>> _resendTapeAt = new Dictionary<int, List<float>>();
        private static readonly Dictionary<int, List<float>> _resendSeedAt = new Dictionary<int, List<float>>();

        /// <summary>限流窗口（秒）与窗口内最多回应次数 —— 10 秒 2 次。</summary>
        private const float ResendWindow = 10f;
        private const int ResendMax = 2;

        /// <summary>客人每隔这么久就再喊一次"请重发"（没有次数上限，收到为止）。</summary>
        private const float RequestEvery = 5f;

        // ★ 2026-10-24（用户 m03993/m04024）：这里原来有 `TapeWaitSeconds = 30f` ——
        //   "客人最多等 30 秒，超了就按种子自己长一张"。实测它和房主生成耗时（30.4 秒）赛跑，
        //   客机先放弃，于是两个人不是同一张图。**常量与用法一起删除**：
        //   现在的顺序是"房主发完带子才喊一起进图"，客人根本不需要等，也就没有超时这回事。

        /// <summary>房主发完磁带后等回报的上限（秒）。超了不再挡着，避免永远卡在等待页。</summary>
        private const float AckWaitSeconds = 10f;

        internal static void Reset()
        {
            TapeArrived = false;
            _tapeSent = false;
            HostTapeSent = false;
            HostGoPending = false;
            _allAcked = false;
            _waitTapeAt = 0f;
            _fallbackWarned = false;
            _genEndedAt = 0f;
            _requests = 0;
            _genStarted = false;
            _resendTapeAt.Clear();
            _resendSeedAt.Clear();
            RandomTape.Reset();
            LoadingGate.Hide();
        }

        // ── 生成结束（两端都会走到） ───────────────────────────────

        /// <summary>
        /// 一次地图生成跑完了。房主这边 `tape` 是新录的带子；客人这边是 null（它在回放，没有可发的）。
        /// 顺带打一次结构自检 —— "第 N 次生成、共 X 个节点、磁带用了多少项"一眼可见。
        /// </summary>
        internal static void OnGenerationEnd(int[] tape)
        {
            // ★ 无条件先收等待页。
            // 实测踩过：客人没等到磁带、超时回退进图、长完 44 个节点，那块挡点击的黑板还挂着不走 ——
            // 因为下面那条"没有磁带就只打结构"的早退分支**跳过了** Hide()。
            // 生成结束 = 一定不需要再等了，所以收面板这件事放在所有判断之前，谁也别想绕过。
            LoadingGate.Hide();

            // 本机这辈子生成过一次了 —— 以后迟到的磁带一律当"过期"，不许换序列。
            _genStarted = true;

            try
            {
                int gen = MapRng.GenerationIndex;
                int nodes = NodeCount();

                // 没定序、没磁带（比如单人、或者种子都没定的预览生成）：只打结构，别假装有磁带
                if (tape == null && !RandomTape.Replaying)
                {
                    MapSync.LogStructureOnce("生成后自检");
                    ChapterMove.NoteMapGenerated();
            ChapterMove.OnHostGenerationEnd();
                    return;
                }

                if (tape != null)
                {
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][磁带] 第 " + gen + " 次生成结束：共 " + nodes + " 个节点，录下 " +
                        RandomTape.LastTotal + " 项取值（全部）");
                    DiceCoopPlugin.Log?.LogInfo(RandomTape.Describe());

                    var rt = DiceCoopPlugin.Runtime;
                    if (rt != null && rt.RosterCount > 1 && nodes >= 5)
                    {
                        SendTape(tape, gen, nodes);
                    }
                    else if (rt != null && rt.RosterCount > 1)
                    {
                        // 节点太少 = 这次只是残影/预览（实测房主进交界地时会先生成一张 1 个节点的空图），
                        // 发出去只会让客人拿错带子。
                        DiceCoopPlugin.Log?.LogInfo("[Coop][磁带] 第 " + gen + " 次生成只长出 " + nodes +
                                                    " 个节点，判定为残影，不广播（等真正那张图）");
                        LoadingGate.Hide();
                    }
                    else
                    {
                        // 一个人玩：没人接收音机，照样把结构打出来（自测用）
                        LoadingGate.Hide();
                    }
                }
                else
                {
                    int used = RandomTape.ConsumedSoFar;
                    int total = RandomTape.Total;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][磁带] 第 " + gen + " 次生成结束（回放）：共 " + nodes + " 个节点，磁带用了 " +
                        used + "/" + total + " 项" + (total > 0 && used == total ? "（正好用完，两端同序列）" : ""));
                    LoadingGate.Hide();

                    // 磁带没对上 = 这张图不是按房主的序列长出来的，本机这张图和房主不一样。
                    // 不报出来就会一路玩到某个命令撞上空对象才崩（历史现象见 m02303）。
                    int bad = RandomTape.MismatchCount;
                    if (bad > 0)
                    {
                        DiceCoopPlugin.Log?.LogError(
                            "[Coop][磁带] ⚠ 这张图不是按房主的磁带长出来的（不匹配 " + bad + " 处）—— " +
                            "本机这张图很可能和房主不同。这是磁带错位，不是网络问题。");
                    }
                }

                _genEndedAt = (float)CoopClock.Seconds;

                // 一致性自检：两端各打一份，结构行能直接对比
                MapSync.LogStructureOnce("生成后自检");

                // ★ 换图闸门（用户 m03175）：房主等的就是这一刻 —— 带子已经发下去了，现在才发令。
                //   抢在这次生成结束之前发令，客机手里就会是上一张图的旧带子（m02425 那张坏图）。
                //   反过来"带子先到、命令后到"完全没问题：客机只是先把带子装进手里，等令。
                ChapterMove.NoteMapGenerated();
            ChapterMove.OnHostGenerationEnd();
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][磁带] 生成结束处理出错：" + ex.Message);
            }
        }

        /// <summary>房主：带子是否已经真的广播出去了（「一起进图」要等它）。</summary>
        internal static bool HostTapeSent;
        /// <summary>房主：口令被压住了，带子发完要补喊一声。</summary>
        internal static bool HostGoPending;

        private static void SendTape(int[] tape, int gen, int nodes)
        {
            int seed = MapRng.PinnedSeed();
            string chapter = "";
            try { chapter = MapSync.CurrentKey ?? ""; } catch { }

            int entries = (tape.Length - 4) / 2;

            // 先记下来：客人要是没收到、开口要（Step=13），房主得能原样再播一遍。
            RandomTape.RememberTape(tape, gen, nodes);

            RunSync.BroadcastTapeReady(gen, entries, nodes);   // Step=11：磁带在路上

            var act = new MapTapeAction
            {
                Tape = tape,
                CampaignSeed = seed,
                Chapter = chapter,
                Nodes = nodes
            };

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][磁带] → 广播地图磁带：种子 " + seed + "，章节 " + (chapter.Length > 0 ? chapter : "?") +
                "，" + nodes + " 个节点，" + entries + " 项取值");
            Sync.Send(act);

            _tapeSent = true;
            HostTapeSent = true;
        }

        // ── 客人：收到磁带 ──────────────────────────────────────

        internal static ExecuteOutcome ApplyRemote(MapTapeAction act)
        {
            try
            {
                if (act == null || act.Tape == null || act.Tape.Length == 0)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][磁带] 收到的磁带是空的，忽略");
                    return ExecuteOutcome.Discarded;
                }

                // 房主会收到自己那份（Sync 是"本地先生效再广播"），不能自己装自己的带子
                if (RunSync.AmHost) return ExecuteOutcome.Discarded;

                // ★ 用户 m03175：这里**不再**按章节缓存、也不再"压住换章时特殊处理"。
                //   换图闸门在 `ChapterMove` 里：客机手里没有"装好还没用过"的带子时会先压住那条换章，
                //   带子一到就由 `ChapterMove.Tick` 放行。所以走到本方法的带子只有两种身份：
                //   ① 本机正在等它换图 —— 装进来就行（`TapeSeq` 一变，闸门立刻放行）；
                //   ② 本机已经在生成了 —— 迟到的丢掉（下面那个分支）。

                if (TapeArrived)
                {
                    // 房主一局里可能生成两次（`STATUS.md` 的 P0 就是"房主进程内生成两次"）。
                    // 客人只要**还没开始长图**，就以最新那条为准 —— 后到的那条对应房主最终留在场上的图。
                    // 已经开始生成（或已经在生成窗口里）就不能换：换到一半会让前一项按旧带子、后一项按新带子。
                    // 判据只有一条：**这一次长图开始了没有**。
                    // 以前还要求 `MapRng.GenerationIndex == 0`，等于"只认第一张图的带子"：
                    // 换章时房主发来的新带子被当成迟到丢掉，客人继续拿上一张图的带子往下念，
                    // 第 13 项起全错，地图被长坏（用户 m02303 / m02425 的换图崩溃）。
                    if (!RandomTape.WindowOpen)
                    {
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][磁带] 收到新一张图的带子（第 " + MapRng.GenerationIndex +
                            " 次生成；上一张已经长完=" + _genStarted + "）→ 换掉手里那条");
                        RandomTape.LoadTape(act.Tape);
                        TapeSeq++;
                        LoadingGate.SetBottom("磁带 " + RandomTape.Total + " 项（以房主最后一次生成为准）");
                        RunSync.TapeAck();
                        return ExecuteOutcome.Applied;
                    }

                    DiceCoopPlugin.Log?.LogInfo("[Coop][磁带] 已经在生成了，迟到的磁带忽略");
                    return ExecuteOutcome.Applied;
                }

                if (!RandomTape.LoadTape(act.Tape))
                {
                    // 头不合法：不回报 Step=12，让房主那边超时放行，别把两边卡死
                    DiceCoopPlugin.Log?.LogWarning("[Coop][磁带] 磁带装载失败，按「只靠种子」继续（图可能不一致）");
                    return ExecuteOutcome.Discarded;
                }

                TapeArrived = true;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][磁带] 收到房主的地图磁带：种子 " + act.CampaignSeed + "，章节 " +
                    (string.IsNullOrEmpty(act.Chapter) ? "?" : act.Chapter) + "，" + act.Nodes +
                    " 个节点，" + RandomTape.Total + " 项取值 —— 现在开始生成，随机全按磁带念");

                LoadingGate.SetTitle("正在生成地图");
                LoadingGate.SetBottom("磁带 " + RandomTape.Total + " 项，来自房主");
                LoadingGate.Show();
                UpdateRows();

                RunSync.TapeAck();    // Step=12：我准备好了，房主可以放行
                return ExecuteOutcome.Applied;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][磁带] 处理磁带出错：" + ex.Message);
                return ExecuteOutcome.Discarded;
            }
        }

        /// <summary>
        /// 房主收到客人的"请重发"（`Step=13` 磁带 / `Step=14` 种子）。
        /// 限流：同一个 peer、同一类请求，<see cref="ResendWindow"/> 秒内最多回应
        /// <see cref="ResendMax"/> 次。为什么限流 —— 磁带是好几十 KB 的一坨，
        /// 一群客人在同一秒喊"没收到"就能把带宽吃满，然后所有人都更收不到。
        /// </summary>
        internal static void OnResendRequested(int peer, bool tape)
        {
            try
            {
                if (!RunSync.AmHost) return;
                if (peer <= 0) return;

                var hist = tape ? _resendTapeAt : _resendSeedAt;
                if (!hist.TryGetValue(peer, out var times))
                {
                    times = new List<float>();
                    hist[peer] = times;
                }

                float now = (float)CoopClock.Seconds;
                times.RemoveAll(t => now - t > ResendWindow);

                // ★ 2026-10-24（用户 m04066）：不再"请求太频繁就忽略"。
                //   客人在那儿干等是因为它真的没收到；房主有带子就必须补发。
                //   只保留 1 秒的最低间隔，纯粹防止同一帧风暴，不是"次数上限"。
                if (times.Count > 0 && now - times[times.Count - 1] < 1f) return;

                times.Add(now);

                if (tape) ResendTape(peer);
                else ResendSeed(peer);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][磁带] 处理重发请求出错：" + ex.Message);
            }
        }

        private static void ResendTape(int peer)
        {
            var tape = RandomTape.LastTape;
            if (tape == null || tape.Length <= 4)
            {
                // 房主还没录过带子（比如它还卡在进图/长图里）：明确说一句，
                // 免得客人以为是网络问题一直等。
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][磁带] P" + peer + " 要磁带，但我还没有录好的带子（本机还没生成完）");
                return;
            }

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][磁带] P" + peer + " 说没收到 → 把第 " + RandomTape.LastTapeGen + " 次生成的那条再发一遍（" +
                ((tape.Length - 4) / 2) + " 项 / " + RandomTape.LastTapeNodes + " 个节点）");
            SendTape(tape, RandomTape.LastTapeGen, RandomTape.LastTapeNodes);
        }

        private static void ResendSeed(int peer)
        {
            int seed = RunSync.HostSeed;
            if (seed == 0) seed = MapRng.PinnedSeed();

            if (seed == 0)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][磁带] P" + peer + " 要种子，但我还没定种子（还没开局）");
                return;
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][磁带] P" + peer + " 说没收到种子 → 种子 " + seed + " 与「准备进图」重发一遍");
            RunSync.BroadcastSeed(seed);
            RunSync.BroadcastSeedOffer();

            // ★ W4 §4.2（2026-10-22）：客人可能连「一起去选职业」(Step=4) 都没收到 —— 它这会儿
            //   人还卡在准备房间里，喊"没收到种子"其实是在等那条口令。补发是幂等的。
            if (LobbyFlow.CareerAnnounced)
            {
                RunSync.BroadcastGoToCareer();
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][磁带] P" + peer + " 可能连「一起去选职业」都没收到 → 把 Step=4 也补一遍");
            }

            // ★ 2026-10-21 20:0x（W3，`docs\HANDSHAKE-FIX.md` §3 的唯一硬指标）：
            //   客人可能**只丢了「一起进图」(Step=10)**，这时它喊多少次"没收到"都进不去 ——
            //   所以房主如果已经宣布过进图，必须把那条也补一遍。否则 W3 等于没改。
            if (HomeGate.GoLoadAnnounced)
            {
                RunSync.BroadcastGoLoad();
                DiceCoopPlugin.Log?.LogInfo("[Coop][磁带] P" + peer + " 可能只丢了「一起进图」→ 把 Step=10 也补一遍");
            }
        }


        /// <summary>
        /// 客人这边"要不要现在进图"。
        /// 磁带到了 → 放行（进图后马上开始生成，随机念磁带）；
        /// 一直没到 → 最多等 5 秒，然后退回"只靠种子"的老流程并报警（卡死比图不一致更糟）。
        /// </summary>
        internal static bool GuestMayLoad()
        {
            if (TapeArrived) return true;

            if (_waitTapeAt <= 0f)
            {
                _waitTapeAt = (float)CoopClock.Seconds;
                LoadingGate.SetTitle("等待房主的地图");
                LoadingGate.SetBottom("房主正在生成地图，磁带还没发下来…");
                LoadingGate.Show();
                UpdateRows();
                DiceCoopPlugin.Log?.LogInfo("[Coop][磁带] 种子和「一起进图」都到了，但磁带还没到 —— 先不进图（进了就会生成另一张）");
            }

            // ★ 2026-10-24（用户 m03993，日志核对结论）：原来这里"等 TapeWaitSeconds 秒就按种子先走"。
            //   实测日志（A/B 两份）证明它就是两端地图不一样的直接原因：
            //     客机 00:59:15.902「等了 30 秒还没收到地图磁带，退回只靠种子」
            //     房主 00:59:16.298「广播地图磁带：种子 44641718，46 个节点，238 项取值」
            //   —— 差 1.4 秒。客人已经按种子自己长了一张，房主那张晚了一秒才到。
            //   按"时间不能当正确性判据"的口径，这段兜底**整段删除**：磁带没到就一直等，
            //   只有「房主确实不在了」（PeerHealth 事件，不是计时）才允许按种子自己长。
            if (PeerHealth.Gone(PeerId.Host))
            {
                if (!_fallbackWarned)
                {
                    _fallbackWarned = true;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][磁带] 房主不在了，磁带不会再来了 → 只能按种子自己长（这张图可能和房主的不同）");
                    LoadingGate.SetBottom("房主掉线了，按种子先走（可能不同步）");
                    LoadingGate.Hide();
                }
                return true;
            }
            return false;
        }

        // ── 每帧 ────────────────────────────────────────────────

        internal static void Tick()
        {
            LoadingGate.Tick();

            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null) return;

                UpdateRows();

                TickResendRequests();

                if (RunSync.AmHost && _tapeSent && !_allAcked)
                {
                    if (RunSync.AllTapeAcked)
                    {
                        _allAcked = true;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][磁带] 全员都拿到磁带 → 放行，一起进图");
                        LoadingGate.Hide();
                    }
                    else if (_genEndedAt > 0f && CoopClock.Seconds - _genEndedAt > AckWaitSeconds)
                    {
                        _allAcked = true;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][磁带] ⚠ 等回执超时（" + AckWaitSeconds + " 秒），不再挡着，先收起等待页");
                        LoadingGate.Hide();
                    }
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][磁带] 每帧处理出错：" + ex.Message);
            }
        }

        /// <summary>
        /// 客人：没收到磁带就**一直**请房主重发 —— 每 5 秒一次，没有次数上限。
        /// ★ 2026-10-24（用户 m04066）：原来"喊 3 次就停、剩下的交给 30 秒超时兜底"。
        ///   超时兜底已经删了（它就是两端地图不一样的原因），所以这里也不能停：
        ///   没收到就一直要，房主那边有带子就补发。
        /// </summary>
        private static void TickResendRequests()
        {
            if (RunSync.AmHost) return;                  // 房主自己不用要
            if (TapeArrived) return;                     // 已经拿到了
            if (_waitTapeAt <= 0f) return;               // 还没开始等

            float waited = (float)CoopClock.Seconds - _waitTapeAt;
            if (waited < RequestEvery * (_requests + 1)) return;

            _requests++;
            DiceCoopPlugin.Log?.LogInfo("[Coop][磁带] 还没收到（第 " + _requests + " 次请求房主重发）");

            // 种子都没到的话，光有磁带也进不去 —— 两样一起要，房主那边各自限流。
            if (!RunSync.SeedArrived) RunSync.RequestSeedResend();
            RunSync.RequestTapeResend();
        }

        /// <summary>刷新等待页上每个座位那一行。</summary>
        private static void UpdateRows()
        {
            if (!LoadingGate.Visible) return;

            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null) return;

                int me = DiceCoopPlugin.LocalPeerIndex;
                foreach (var seat in rt.Roster)
                {
                    if (seat == me)
                    {
                        if (RunSync.AmHost)
                            LoadingGate.SetStatus(seat, "P" + seat + "（我）　" + (_tapeSent ? "磁带已发" : "正在录制"));
                        else
                            LoadingGate.SetStatus(seat, "P" + seat + "（我）　" + (TapeArrived ? "磁带已收到，生成中" : "等待房主…"));
                        continue;
                    }

                    if (RunSync.AmHost)
                        LoadingGate.SetStatus(seat, "P" + seat + "　" + (RunSync.IsTapeAcked(seat) ? "已就绪" : "等待回执…"));
                    else if (seat == 0)
                        LoadingGate.SetStatus(seat, "P0（房主）　" + (TapeArrived ? "已就绪" : "正在生成地图…"));
                    else
                        LoadingGate.SetStatus(seat, "P" + seat + "　等待中…");
                }
            }
            catch { }
        }

        private static int NodeCount()
        {
            try
            {
                var nodes = MapSync.NodesSnapshot();
                return nodes == null ? 0 : nodes.Length;
            }
            catch { return 0; }
        }
    }
}
