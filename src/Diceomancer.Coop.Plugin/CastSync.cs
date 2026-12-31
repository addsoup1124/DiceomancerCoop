using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **A 方案：队友打出的牌，在本机用游戏自己的链路真正重放一次结算。**
    ///
    /// 为什么必须这么做（用户 m11042 的原话）：
    ///   「如果你说的同步结果是怪物连受击反馈都没有，就只有血条变动，那肯定是要 a 方案的，
    ///     因为我之前说过，即便死了，同一场战斗，队友还活着，也要显示队友打的牌，并调用动画的」
    ///
    /// 原来的 <see cref="CardReplay"/> 只做了一半：造一张真卡 + 调 `CardCasted()` 播关键字表现，
    /// **不结算**。于是屏幕上"牌飞过去"了，怪物却没有任何被打的反应 —— 血条是 `EnemySync` 直接改的。
    /// 这根子上是因为：这游戏**每个客户端各自模拟一份战斗**，别人打出的牌在我这台机器上
    /// 从来没有被"结算"过，只有血量被覆盖。
    ///
    /// 所以这里做的和队友本机做的是**同一件事**：把那张牌在本机造出来，把钱（数字）对上，
    /// 把目标对上，然后**构造一条游戏自己的出牌命令**，剩下的交给游戏 ——
    ///   `CommandCastCard` → `CommandResolveCard` → `CardResolveAndCardFeedback` → `CommandCardFinish`
    /// 动画、受击反馈、伤害数值、buff、结算顺序，全是游戏自己那一套，我们一个数都不算。
    ///
    /// ── 为什么是 `CommandCastCard` 的构造函数（IL 实测）──────────────────
    ///   `CardBase.CardCasted()` 只遍历 `CardKeywords` 播关键字表现，**不是**攻击动画本体；
    ///   `CommandCastCard.Execute()` 依次做：付钱 → 记 `CardInfoWhenCasted` → 触发 Trigger
    ///   → `CardCasted()` → `new CommandResolveCard(card, Casted, false, true)`。
    ///   也就是说：**只要构造出这条命令，卡面飞出、上堆、结算、收尾全部自动发生** ——
    ///   这正是"走游戏自己的正常链路"，自己再调一次 `CardCasted()` 反而会播两遍。
    ///
    /// ── 不去动 `EnemySync` 的原因 ──────────────────────────────────────
    ///   它传的是**绝对值**（`编号:血/上限|意图|状态`），客人收到就是覆盖写入，不是增量。
    ///   所以"重放扣一次 + 房主值覆盖一次"不会扣两次：重放扣完和房主的值本来就相等，
    ///   后到的绝对值只是把同一个数再写一遍。见报告 §3。
    /// </summary>
    internal static class CastSync
    {
        /// <summary>去重窗口：最近收到过多少条（座位:序号）。重发/超时重试时靠它挡住。</summary>
        private const int KeepSeen = 64;

        /// <summary>兜底回收时长（秒）：卡如果一直停在牌堆上没有收尾，最多留这么久，别成幽灵牌。</summary>
        private const float PurgeAfter = 12f;

        // `Card.CardPlace` 里我们关心的几个值（见 allt.txt 的枚举清单：
        // Library=0 Hand=1 Grave=2 Stack=3 Exerted=4 Viewed=5 Unassigned=6）
        private const int PlaceHand = 1;         // Hand：进了手牌 —— 这时候销毁会把牌面 UI 弄崩
        private const int PlaceStack = 3;        // Stack：正在结算，别碰
        private const int PlaceUnassigned = 6;   // Unassigned：刚造出来、命令还没执行

        private static bool _resolved;
        private static bool _failed;

        /// <summary>
        /// <summary>
        /// 远端出牌在本机的表现方式。**线上只有一种：<see cref="DisplayOnly"/>**
        /// （只重绘卡牌，不重绘手绘动作）。
        ///
        /// 其余三个值只为开发排查保留（`DICE_COOP_CASTREPLAY=full / 0 / off`），
        /// 不写进 PLAN.md、不出现在任何默认路径里。
        /// </summary>
        internal enum CastTier
        {
            /// <summary>完整重放：造牌 → 写数字 → 设目标 → 构造 `CommandCastCard` 走游戏自己的结算。**仅开发用**。</summary>
            Full = 0,

            /// <summary>保留给旧日志的编号（当前没有任何路径会产生它）。</summary>
            AnimationOnly = 1,

            /// <summary>完全关：连牌都不造，只播报一行。**仅开发用**。</summary>
            Off = 2,

            /// <summary>
            /// **只显示卡牌** —— 联机默认、也是线上唯一的行为（用户 m01960 / m02045：
            /// 「以后联机默认就只传输重绘卡牌，不重绘卡牌对应的手绘动作」）：牌已造好、数字写回去了、目标设好了，
            /// 造一张只用于展示的牌、写回数字、播报一行，然后 2.5 秒回收（回收前掐补间）。
            /// **不调 `CardCasted()`、不调 `ShouldPlayCardAnimation`、不调
            /// `GenPlayAnimationInfoByAnimationInfo`、不构造 `CommandCastCard`** ——
            /// 远端牌的伤害/状态一律以房主的绝对值报文为准。
            ///
            /// 为什么这么做：客机打出牌就崩，崩溃链是
            /// `CardResolveAndCardFeedback.MoveNext → GenPlayAnimationInfoByAnimationInfo → Array+InternalEnumerator.Current`）。
            /// ShufflingExtension.Random&lt;T&gt;`（3f1 的 `Random&lt;T&gt;` 在异常路径上会 `RaiseException`，
            /// 直接带走进程）。手绘动作同步暂缓（见 `PLAN.md`「手绘动作同步（暂缓）」）。
            /// </summary>
            DisplayOnly = 3,
        }

        /// <summary>
        /// 远端出牌的"幽灵牌"要不要造（默认**不造**，见 `ApplyRemote` 里 `SpawnGhost` 的注释）。
        /// 想复现旧表现设 `DICE_COOP_GHOST=1`。
        /// </summary>
        private static readonly bool SpawnGhost =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_GHOST"), "1", StringComparison.Ordinal);

        // ★ 2026-10-21 18:35：远端出牌的演出**退回「只重绘卡牌」**。
        //
        // 18:30 那版默认改成了 `AnimationOnly`（造牌后自己调
        // `AnimationGuard.PlayRemoteCastAnimation` 播一次施放动画），双开实测结果：
        //   · 队友的动画确实播出来了（客机日志 `动画=CardFx_Block2/NewStrike_B/PipeGunLoop`），
        //     但**不完整** —— 只有施放那一小段，没有弹道/命中/受击，因为那些是结算链里的事；
        //   · 而且客机随后**自己打牌时整个进程崩掉**（`Crash_2026-10-21_103042535`）。
        // 结论：在**演出段之外**调用游戏的动画加载/播放（`GetStandardAnimationSos` →
        // `ShufflingExtension.Random<T>` → `AnimationManager.PlayAnimationByAnimationInfo`）
        // 会踩到游戏自己那条链的共享状态（`LoadAnimationSo` 里的数组枚举器），
        // 一旦被我们"从旁边"调过一次，游戏自己再走就会抛
        // `InvalidOperationException: Enumeration already finished` → Mono 运行时直接带走进程。
        //
        // 所以线上默认回到 `DisplayOnly`（只重绘卡牌，绝不碰动画加载器）。
        // 要试动画：`DICE_COOP_CASTREPLAY=anim`（明确知道会崩再用）。
        private static CastTier _tier = CastTier.DisplayOnly;

        /// <summary>当前表现方式。</summary>
        internal static CastTier Tier => _tier;

        /// <summary>是否走完整结算链（只有开发用的 <see cref="CastTier.Full"/> 才进命令队列）。</summary>
        internal static bool Enabled => _tier == CastTier.Full;

        /// <summary>
        /// 线上唯一行为：只负责"让玩家看见队友打了这张牌"，不演手绘动作、不结算。
        ///
        /// <see cref="AnimationGuard"/> 的三道兜底 prefix 首行就看它（虽然那个文件现在整体不安装，
        /// 见 `CoopHooks.cs` 里被注释掉的安装点）—— 这个档位下**一条动画路径都不会为远端牌打开**。
        /// </summary>
        internal static bool DisplayOnly => _tier == CastTier.DisplayOnly;

        /// <summary>是否允许造牌（`Off` 连牌都不造；只看动画的档位也要造牌才有东西可播）。</summary>
        internal static bool SpawnCards => _tier != CastTier.Off;

        /// <summary>
        /// 本机有没有重放牌在飞 —— 结算链兜底（<see cref="AnimationGuard"/>）只在这个窗口里生效。
        ///
        /// **2026-10-21 修（用户报「自己出牌没有手绘动画」）**：这里原来是 `_pending.Count > 0`，
        /// 而幽灵牌结算完到被回收之间还会挂最多 `PurgeAfter = 12s`（而且"动画数据为空、反馈被整段跳过"
        /// 的牌会一直停在 Unassigned 到 12 秒回收为止）。于是**队友刚打完一张牌、或者刚开过 10 秒尾巴
        /// 的重放窗口**时，本机自己打出的「打击 / 防御」也被算进"重放中"，动画被 `AnimationGuard`
        /// 接管/吞掉。现在只认**真的还在结算中**的幽灵牌（Stack/Unassigned，且没被判跳过/卡死），
        /// 以前 <see cref="Replaying"/> 同一套判据。
        /// </summary>
        internal static bool AnyPending => ReplayInFlight;

        /// <summary>
        /// 真的有一张重放牌处在结算中（`CardPlace` 为 Stack/Unassigned），且没被判"跳过/卡死"。
        ///
        /// 只看 `_pending.Count` 会把"已经回收不了、躺在牌堆里等 12 秒兜底"的幽灵牌算成在飞，
        /// 那段时间本机出牌的任何动画补丁都会误命中。这个判据是 <see cref="AnimationGuard"/> 的闸门。
        /// </summary>
        internal static bool ReplayInFlight
        {
            get
            {
                if (_pending.Count == 0) return false;
                for (int i = 0; i < _pending.Count; i++)
                {
                    var p = _pending[i];
                    if (p == null || p.Card == null) continue;
                    if (p.Skipped || p.Abandoned) continue;   // 已经判过"这张牌我这边不算了"，不再算在飞
                    int place = PlaceOf(p.Card);
                    if (place == PlaceStack || place == PlaceUnassigned) return true;
                }
                return false;
            }
        }

        /// <summary>
        /// **正在重放队友的牌**（本机有幽灵牌在飞行中）。
        ///
        /// 用途：交互型牌（至尊骰这类打出后要弹「改成几」界面的牌）在观战者这边**不能再弹一次界面**。
        /// 否则队友被迫多做一次操作（用户 m11027）。`RollNumberManager.EnterChooseRNumberMod`
        /// 的前缀靠这个标志判断"这是重放，别开 UI，直接按广播值落地"。
        ///
        /// 判据用 `_pending.Count > 0`：从造牌一直覆盖到这张牌结算完被回收，
        /// 正好是重放命令在命令队列里活着的那段时间。命令都是主线程跑，不需要加锁。
        ///
        /// **2026-10-21 修**（用户报「打出一张牌直接报错卡死」）：这里原来只判 `_pending.Count > 0`，
        /// 而幽灵牌在结算完到被回收之间还会挂好几秒（兜底 `PurgeAfter = 12s`）。于是**本机玩家自己
        /// 打出的至尊骰**（要先弹「改成几」界面）也落进了这个窗口，界面被 `ReplayInteraction` 抑制掉，
        /// 而命令链在 await 那个永远不会来的选择 —— 面板上红字「2」停在半空、操作全无响应。
        /// 现在收紧成“真的有一张重放牌在结算中”（`Command.CardPlace` 为 Stack/Unassigned），
        /// 结算完（进 Grave/Library）立刻不再算重放，本机自己的交互照常弹。
        /// </summary>
        internal static bool Replaying
        {
            get
            {
                // 只认"真的还在结算中"的幽灵牌（Stack/Unassigned、且没被判跳过/卡死），
                // 旧版直接看 `_pending.Count > 0`，把等 12 秒兜底回收的幽灵牌也算成重放，
                // 本机自己打牌时被误判 —— 见 ReplayInFlight 的注释。
                return ReplayInFlight;
            }
        }

        /// <summary>
        /// **重放期间「状态写入抑制」的门控**（用户 m11153：队友的格挡又漏到我身上了）。
        ///
        /// 以前 <see cref="Replaying"/> 里还挂着一条"本机刚出过牌的 6 秒豁免"
        /// （WP3 已连同出牌播报那一整套死代码一起删除）。那条豁免被顺手当成了所有抑制的总开关，于是
        /// **两人同时操作时**（本机刚出过牌 + 队友的牌正在我这边重放），队友那张牌的
        /// `ApplyBlock` / `GainAbility` 整段豁免抑制 —— 实测日志（03:55:30 A 侧）：
        ///   `P1 打出 LinkedBlock … 结算完毕，已回收` 中间**一行跳过日志都没有**，格挡写到了本机玩家身上。
        /// 而 02:17 那次同样的牌是拦住的（`LinkedBlock 的演出结束：本机状态写入被跳过 1 次（ApplyBlock×1）`）。
        ///
        /// 所以：**状态写入**只认 `ReplayInFlight`（真的有幽灵牌处在 Stack/Unassigned、且没被判跳过/卡死），
        /// 交互仍然走 <see cref="Replaying"/>。判据是"有没有幽灵牌正在结算"，不是时间窗 —— 没有兜底计时。
        ///
        /// 代价（明确记录）：本机出牌的那一帧若恰好也有幽灵牌在飞，本机自己那张牌的
        /// `ApplyBlock` 等写入会被压掉一次。这比"队友的格挡永远漏过来"轻，且不影响原子能力
        /// （玩家血/能量/手牌有各自的权威同步）。
        /// </summary>
        internal static bool ReplayStateWindow => ReplayInFlight && !LocalCastInFlight;

        // ── "我自己那张牌还在结算中" ───────────────────────────────────────
        //
        // 用户 m00568 追问：拆掉 6 秒豁免以后，「我自己在这段时间里起防御会不会被无效？」
        // 会 —— 只要队友还有一张幽灵牌在 Stack 里，我这边 ApplyBlock 就会被拦。
        // 那就不能靠时间，也不能用"有幽灵在飞"单个条件，必须看**我自己的牌**是不是还在结算。
        //
        // 判据：本机 `PlayerCommandHandler.AddCommand` 收到 `CommandCastCard`
        // （`CommandSync.AddCommandPrefix`，且 `ApplyingRemote == false` ⇒ 是我自己打的），
        // 把那张牌记进 `_localCasting`；它的 `CardPlace` 变成 Stack/Unassigned 就说明正在结算。
        // 结算完（进 Grave/Library/Hand）就不再算 —— 和 `ReplayInFlight` 同一套判据，没有计时。
        private static readonly List<object> _localCasting = new List<object>();

        /// <summary>我自己打出去的牌（`CommandCastCard._card`）。</summary>
        internal static void NoteLocalCastCard(object card)
        {
            if (card == null) return;
            for (int i = _localCasting.Count - 1; i >= 0; i--)
            {
                var c = _localCasting[i] as Component;
                if (c == null) _localCasting.RemoveAt(i);
            }
            if (_localCasting.Count > 8) _localCasting.RemoveAt(0);
            _localCasting.Add(card);

            // 一眼能对上的证据行：这张牌登记上了，它结算期间本机状态写入不会被抑制。
            var comp = card as Component;
            DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 本机牌已登记（结算期间不抑制本机状态）：「"
                + (comp != null ? comp.name : card.GetType().Name) + "」");
        }

        private static float _mutualLoggedAt = -1f;

        /// <summary>
        /// 「我的牌和队友的幽灵牌同时在结算」——这时按用户 m00568 的要求**放行我的写入**，
        /// 并打一行日志说明为什么没抑制（验证 `LocalCastInFlight` 真的在起作用就看这行）。
        /// </summary>
        internal static void NoteMutualResolve()
        {
            float now = (float)CoopClock.Seconds;
            if (_mutualLoggedAt > 0f && now - _mutualLoggedAt < 0.5f) return;
            _mutualLoggedAt = now;
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][重放] 本机牌在结算（队友的幽灵牌同时在飞）→ 本机状态写入照常生效，不抑制");
        }

        /// <summary>我自己是不是有一张牌正处在 Stack/Unassigned（= 正在结算）。</summary>
        internal static bool LocalCastInFlight
        {
            get
            {
                for (int i = 0; i < _localCasting.Count; i++)
                {
                    var c = _localCasting[i] as Component;
                    if (c == null) continue;
                    int place = PlaceOf(c);
                    if (place == PlaceStack || place == PlaceUnassigned) return true;
                }
                return false;
            }
        }

        /// <summary>读一张牌当前在哪个牌堆（失败返回 -1，当“不在结算中”处理）。</summary>
        private static int PlaceOf(object card)
        {
            if (card == null || _getCardPlace == null) return -1;
            try
            {
                var v = _getCardPlace.Invoke(card, null);
                return v is int i ? i : -1;
            }
            catch { return -1; }
        }

        /// <summary>本局重放失败次数（含原因分布），供 `<see cref="LogStats"/>` 打印。</summary>
        private static int _fails;

        private static Type _cardManagerType;
        private static PropertyInfo _cardManagerInstance;
        private static FieldInfo _cardManagerInstanceField;
        private static MethodInfo _removeCardFromGame;
        private static MethodInfo _getCardPlace;
        /// <summary>`CardManager.allPlayerCards`（List&lt;CardBase&gt;）—— 改骰子崩溃的源头，见 <see cref="Unregister"/>。</summary>
        private static FieldInfo _allPlayerCardsField;
        /// <summary>`CardManager.cardStack` / `cardHand` 这些列表字段（销毁前用来确认没挂在堆里）。</summary>
        private static readonly Dictionary<string, FieldInfo> PileFields = new Dictionary<string, FieldInfo>();
        private static Type _rNumberType;
        private static FieldInfo _rNumberNumber;      // RNumber.number（当前看到的那个数）
        private static MethodInfo _stableInt;         // RNumber.GetStableIntNumber
        private static MethodInfo _setNumberRegular;  // RNumber.SetNumberRegular(int, bool)
        private static MethodInfo _collapseDice;      // RNumber.CollapseRNumberToCertainNumber(int)
        private static MethodInfo _isDiceNumber;      // RNumber.IsDiceRNumber()

        // ── 结算前体检用的反射句柄（见 TryPreflight）─────────────────
        private static Type _cardBaseType;
        private static FieldInfo _linkedCardSoField;      // CardBase._linkedCardSo
        private static FieldInfo _effectBasesField;       // CardBase.effectBases
        private static FieldInfo _cardKeywordsField;      // CardBase.CardKeywords
        private static FieldInfo _rollableNumbersField;   // CardBase.rollableNumbers
        private static FieldInfo _cardPlaceField;         // CardBase._cardPlace
        private static FieldInfo _soAnimInfoField;        // CardSo.cardAnimationInfo（struct）
        private static FieldInfo _animStandardPaths;      // EffectAnimationInfo.standardAnimationPaths
        private static FieldInfo _animExtraPaths;         // EffectAnimationInfo.extraAnimationPaths
        private static FieldInfo _animTypeField;          // EffectAnimationInfo.cardAnimationType
        private static MethodInfo _animStandardSos;       // EffectAnimationInfo.GetStandardAnimationSos()
        private static MethodInfo _animExtraSos;          // EffectAnimationInfo.GetExtraAnimationSos()
        private static bool _preflightSkipLogged;

        /// <summary>本机重放造出来的那些卡的 instanceID（给 <see cref="AnimationGuard"/> 的 prefix 认人）。</summary>
        private static readonly HashSet<int> _replayCards = new HashSet<int>();

        /// <summary>登记一张"这是我们造的牌"。</summary>
        internal static void MarkReplayCard(Component card)
        {
            if (card == null) return;
            try { _replayCards.Add(card.GetInstanceID()); } catch { }
        }

        /// <summary>回收时摘掉登记（instanceID 会被复用，留着会误伤本机自己的牌）。</summary>
        internal static void UnmarkReplayCard(Component card)
        {
            if (card == null) return;
            try { _replayCards.Remove(card.GetInstanceID()); } catch { }
        }

        /// <summary>这张牌是不是我们重放造出来的。</summary>
        internal static bool IsReplayCard(object card)
        {
            var c = card as Component;
            if (c == null) return false;
            try { return _replayCards.Contains(c.GetInstanceID()); } catch { return false; }
        }

        /// <summary>
        /// 这张牌的动画数据是不是**确实取不到**（`GetStandardAnimationSos()` + extra 都是空）。
        ///
        /// 这正是 `ShufflingExtension.Random&lt;T&gt;(IList&lt;T&gt;)` 空列表 → `InvalidOperationException`
        /// → 硬崩的触发条件，所以 <see cref="AnimationGuard"/> 的 prefix 用它决定要不要跳过整个反馈流程。
        ///
        /// 判不了（反射句柄缺失/抛异常）一律返回 false —— **不**跳过，让 finalizer 去兜。
        /// </summary>
        internal static bool AnimDataEmpty(object card)
        {
            if (card == null) return false;
            if (_linkedCardSoField == null || _soAnimInfoField == null) return false;
            if (_animStandardSos == null && _animExtraSos == null) return false;

            try
            {
                var so = _linkedCardSoField.GetValue(card);
                if (so == null) return false;       // 缺 CardSo 由预检负责拦，这里不越权

                var anim = _soAnimInfoField.GetValue(so);   // struct → boxed 副本（方法在副本上调，不影响原资源）
                if (anim == null) return true;

                int n = 0;
                bool probed = false;
                n += AnimCount(anim, _animStandardSos, ref probed);
                n += AnimCount(anim, _animExtraSos, ref probed);
                return probed && n == 0;
            }
            catch { return false; }
        }

        private static int AnimCount(object anim, MethodInfo m, ref bool probed)
        {
            if (m == null) return 0;
            try
            {
                var v = m.Invoke(anim, null) as ICollection;
                if (v == null) return 0;
                probed = true;
                return v.Count;
            }
            catch { return 0; }
        }

        /// <summary>本机出牌序号：和座位号一起构成去重键。</summary>
        private static int _seq;

        /// <summary>最近收到的重放（座位:序号），新的在后。</summary>
        private static readonly List<string> _seen = new List<string>();

        /// <summary>重放出来、还在等收尾的卡（收尾后必须从 CardManager 的两张表里摘掉）。</summary>
        private static readonly List<Pending> _pending = new List<Pending>();

        private sealed class Pending
        {
            public Component Card;
            public float At;
            public int Seat;
            public string Name;
            /// <summary>&gt;0 表示"只播了动画的兜底卡"：不管它停在哪个牌堆，到点就收。</summary>
            public float PurgeAt;
            /// <summary>已经把 `CommandCastCard` 构造出去了（命令应该会来认领这张牌）。</summary>
            public bool Commanded;
            /// <summary>已经判过失败、播报过了，别重复报。</summary>
            public bool Reported;
            /// <summary>这张牌的"原样"名字（给播报用，例如「至尊骰」）。</summary>
            public string SoName;
            /// <summary>广播里带过来的最终数字（交互抑制后要再钉一遍）。</summary>
            public int[] Numbers;

            /// <summary>广播里的序号（`CastReplayAction.Seq`）—— 战果上报要靠它跟这张牌对上号。</summary>
            public int Seq;

            /// <summary>
            /// 这张牌的**结算被跳过了**（`AnimationGuard` 判它动画数据为空、整段 `CardResolveAndCardFeedback` 跳过）。
            /// 它照样会被回收，但**状态一点都没被应用** —— 房主不能拿它当"我已经算过了"。
            /// </summary>
            public bool Skipped;

            /// <summary>
            /// 判定为"卡死在结算里，房主端不会应用这张牌了"（见 <see cref="StuckAfter"/>）。
            /// 判了以后就不再算"正在结算"，战果上报可以按上报值采纳，不用一直等。
            /// </summary>
            public bool Abandoned;

            /// <summary>这张牌的结算结局已经登记过了（见 <see cref="RecordOutcome(Pending, bool)"/>）。</summary>
            public bool Recorded;
        }

        /// <summary>
        /// 一张重放牌的**结算结局**：座位 + 序号 → 房主自己到底算没算过这张牌。
        ///
        /// 用途：客人打完牌会把"共享敌人的战果"上报给房主（<see cref="CastResultSync"/>），
        /// 房主得知道要不要采纳 ——
        ///   · 房主自己已经把这张牌完整结算过 → 不采纳（房主是权威，免得同一张牌应用两遍）；
        ///   · 房主没算成（跳过/降级/卡死/失败）→ 采纳客人的上报值。
        /// </summary>
        private sealed class Outcome
        {
            public int Seat;
            public int Seq;
            public bool Applied;
        }

        private static readonly List<Outcome> _outcomes = new List<Outcome>();

        /// <summary>本机最近一次广播出去的出牌序号（0 = 还没出过牌）。</summary>
        private static int _lastLocalSeq;

        /// <summary>本机最近一次出牌的序号，给战果上报当 `CastSeq` 用。</summary>
        internal static int LastLocalCastSeq => _lastLocalSeq;

        /// <summary>
        /// 本机玩家正在执行自己动作（用骰子改数）—— 判据是原生子命令的生命周期，不是计时。
        ///
        /// 骰子改数走的是 `Command.SubCommandChangeRNumber` / `SubCommandAddSubRNumber` 这条子命令，
        /// 不在“出牌结算”里（用户 m05905）。它同样会改到怪身上的特殊状态层数（比如把闪避从 3
        /// 改成 1），那属于玩家动作的后果，必须上报；而怪物 AI 每回合自己推状态时不走这条路。
        ///
        /// 状态/能力的增量上报只拿它当判据：进行中 = 玩家造成的（要报），
        /// 不在进行中 = 游戏自己结算出来的（每回合自增、结算扣层，不报）。
        /// 出牌那一半的 6 秒豁免（依赖一个从未被打开的窗口）已在 WP3 一并删除。
        ///
        /// “何时开始、何时结束”由 <see cref="NumberChangeWatch.ActionInProgress"/> 说清楚：它读的是
        /// `PlayerCommandHandler` 里那条改数子命令还排不排队、还在不在执行 —— 都是原生对象状态，
        /// 没有秒数。慢操作下（改完数进结算、连击、动画）不会提前判结束，快操作下也不会多算。
        /// </summary>
        internal static bool LocalNumberActionInProgress
            => NumberChangeWatch.ActionInProgress;

        /// <summary>有人（<see cref="ReplayInteraction"/>）要求下一帧把数字再钉一遍。</summary>
        private static bool _rewriteRequested;

        /// <summary>
        /// 请求在下一帧把广播里的数字重新钉到所有在飞的重放牌上。
        ///
        /// 为什么需要：混沌类子命令（`SubCommandChooseAndChangeRNumberChaos`）在 await 玩家选择之前
        /// 有可能重掷/改写过牌面数字；我们把界面抑制掉之后，必须保证最终落地的是房主选好的那个值。
        /// </summary>
        internal static void RequestNumberRewrite() => _rewriteRequested = true;

        /// <summary>重放命令构造出去后，多久还没被命令队列认领就判失败（秒）。</summary>
        private const float FailAfter = 3.5f;

        /// <summary>
        /// 已经进了牌堆（`Stack`）的重放牌，卡这么久还没收尾就判定"房主端这张牌永远结算不完"（秒）。
        ///
        /// 用户的实测（房主日志）：`[Coop][重放] P1 的「LinkedStrike」超时仍回收不了，改为隐藏（place=3）`
        /// —— 牌在 `Stack` 上挂了十几秒，结算链一动不动。那时房主这边的怪一点血都没掉，
        /// 而房主仍然以"权威"身份每 0.25 秒把自己的血量推给客人 → 客人的伤害被覆盖 = "回归"。
        /// 所以到了一个合理的时限就认定"这张牌我这边没算成"，让客人的上报战果接手
        /// （见 <see cref="CastResultSync"/>），
        /// </summary>
        private const float StuckAfter = 4f;

        /// <summary>登记一张牌的结算结局（最近 64 条）。</summary>
        private static void RecordOutcome(Pending p, bool applied)
        {
            if (p == null || p.Seat < 0) return;          // 座位 -1 是"仅动画"的兜底卡，跟网络序号无关
            if (p.Recorded) return;                       // 同一张牌只结案一次（后面可能还会被回收一次）
            p.Recorded = true;
            RecordOutcome(p.Seat, p.Seq, applied);
        }

        private static void RecordOutcome(int seat, int seq, bool applied)
        {
            if (seq <= 0) return;
            _outcomes.Add(new Outcome { Seat = seat, Seq = seq, Applied = applied });
            while (_outcomes.Count > KeepSeen) _outcomes.RemoveAt(0);
        }

        /// <summary>
        /// 房主端：查这张重放牌（座位 + 广播序号）的结算结局。
        /// 返回 `false` 表示"没有这张牌的任何结局记录"（没收到、或还没结案）。
        /// </summary>
        internal static bool TryGetReplayOutcome(int seat, int seq, out bool applied)
        {
            applied = false;
            if (seq <= 0) return false;
            for (int i = _outcomes.Count - 1; i >= 0; i--)
            {
                var o = _outcomes[i];
                if (o.Seat == seat && o.Seq == seq) { applied = o.Applied; return true; }
            }
            return false;
        }

        /// <summary>
        /// 房主端：这个座位还有没有"正在结算中、结局未定"的重放牌。
        /// 战果上报要等它，因为房主自己算一遍是首选，同一张牌不能应用两遍。
        /// </summary>
        internal static bool HasBusyReplayFrom(int seat)
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                var p = _pending[i];
                if (p == null || p.Seat != seat || p.Abandoned) continue;
                int place = PlaceOf(p.Card);
                if (place == PlaceStack || place == PlaceUnassigned) return true;
            }
            return false;
        }

        /// <summary>
        /// `AnimationGuard` 把这张重放牌的结算整段跳过了（动画数据为空）。
        ///
        /// 跳过 = **一个数都没应用**，必须让 <see cref="CastResultSync"/> 走"采纳客人上报的战果"，
        /// 否则房主仍然拿着旧血量当权威。
        /// </summary>
        internal static void NoteResolutionSkipped(object card)
        {
            if (card == null) return;
            for (int i = 0; i < _pending.Count; i++)
            {
                var p = _pending[i];
                if (p == null || p.Card == null) continue;
                if (!ReferenceEquals(p.Card, card)) continue;
                p.Skipped = true;
                return;
            }
        }

        internal static void Resolve()
        {
            try
            {
                _cardManagerType = FindType("CardManager");
                var cardType = FindType("CardBase");
                _rNumberType = FindType("RNumber");

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

                _cardManagerInstance = _cardManagerType?.GetProperty("Instance", AnyStatic);
                _cardManagerInstanceField = _cardManagerType?.GetField("Instance", AnyStatic);
                _removeCardFromGame = _cardManagerType?.GetMethod("RemoveCardFromGame", Any);
                _allPlayerCardsField = _cardManagerType?.GetField("allPlayerCards", Any);
                foreach (var name in new[] { "cardStack", "cardHand", "cardGrave", "cardLibrary", "cardExerted" })
                {
                    var f = _cardManagerType?.GetField(name, Any);
                    if (f != null) PileFields[name] = f;
                }

                _getCardPlace = cardType?.GetMethod("GetCardPlace", Any);

                _rNumberNumber = _rNumberType?.GetField("number", Any);
                _stableInt = _rNumberType?.GetMethod("GetStableIntNumber", Any);
                _setNumberRegular = _rNumberType?.GetMethod("SetNumberRegular", Any);
                _collapseDice = _rNumberType?.GetMethod("CollapseRNumberToCertainNumber", Any);
                _isDiceNumber = _rNumberType?.GetMethod("IsDiceRNumber", Any);

                // ── 结算前体检：把这些字段抓出来，构造命令**之前**就能验一遍 ──
                _cardBaseType = cardType;
                _linkedCardSoField = cardType?.GetField("_linkedCardSo", Any);
                _effectBasesField = cardType?.GetField("effectBases", Any);
                _cardKeywordsField = cardType?.GetField("CardKeywords", Any);
                _rollableNumbersField = cardType?.GetField("rollableNumbers", Any);
                _cardPlaceField = cardType?.GetField("_cardPlace", Any);

                var soType = FindType("CardSo");
                _soAnimInfoField = soType?.GetField("cardAnimationInfo", Any);
                if (_soAnimInfoField != null)
                {
                    var animType = _soAnimInfoField.FieldType;   // VFX.EffectAnimationInfo（struct）
                    _animStandardPaths = animType.GetField("standardAnimationPaths", Any);
                    _animExtraPaths = animType.GetField("extraAnimationPaths", Any);
                    _animTypeField = animType.GetField("cardAnimationType", Any);
                    _animStandardSos = animType.GetMethod("GetStandardAnimationSos", Any);
                    _animExtraSos = animType.GetMethod("GetExtraAnimationSos", Any);
                }

                _resolved = StaticReferences.CommandCastCardCtor != null;

                //    默认（不设变量）→ 只重绘卡牌：造牌 + 播报，**不演手绘动画、不结算**。
                //    其余值只为开发排查保留，不对外：
                //     DICE_COOP_CASTREPLAY=anim    → 造牌 + 我们自己在旁边播一次施放动画
                //                                    （**会崩**，18:30 实测，见 `_tier` 上面那段注释）
                //     DICE_COOP_CASTREPLAY=off     → 完全关（连牌都不造，只播报一行）
                //     DICE_COOP_CASTREPLAY=full    → 完整重放（走游戏自己的结算链，**已知会崩**）
                _tier = ParseTier(Environment.GetEnvironmentVariable("DICE_COOP_CASTREPLAY"));
                string rawTier = Environment.GetEnvironmentVariable("DICE_COOP_CASTREPLAY");
                if (string.IsNullOrEmpty(rawTier))
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][重放] 远端出牌＝只重绘卡牌（不播手绘动作、不结算；手绘动作同步暂缓，见 STATUS.md §0.0）");
                else
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][重放] ⚠ 开发变量 DICE_COOP_CASTREPLAY=" + rawTier +
                        " 生效，当前表现＝「" + TierName(_tier) + "」（线上默认是只重绘卡牌）");

                if (_resolved)
                {
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][重放] ✔ 已就绪（CommandCastCard " + (_resolved ? "√" : "×") +
                        " / 数字 " + (_rNumberNumber != null ? "√" : "×") +
                        " / 骰面 " + (_collapseDice != null ? "√" : "×") +
                        " / 回收 " + (_removeCardFromGame != null ? "√" : "×") + "）");
                }
                else
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][重放] 没找到 CommandCastCard 构造函数，重放只能退化成\"只播动画\"");
                }
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 初始化失败：" + e.Message);
            }
        }

        /// <summary>本机真的打出一张牌 —— 我在本机已经结算过了，这里只把"怎么重放"告诉别人。</summary>
        internal static void Broadcast(object card, CommandPlayAction act)
        {
            try
            {
                if (card == null || act == null) return;

                var rt = CoopHooks.Current;
                if (rt == null || rt.RosterCount <= 1) return;

                var msg = new CastReplayAction
                {
                    Seat = DiceCoopPlugin.LocalPeerIndex,
                    Seq = ++_seq,
                    CardSoName = SoName(card),
                    CardName = CardName(card),
                    Numbers = ReadNumbers(card),
                    TargetKind = (int)act.TargetKind,
                    TargetId = act.TargetId,
                };

                // 牌名反查不到就没法在本机重建，发过去也只会让对方记一条失败日志
                if (string.IsNullOrEmpty(msg.CardSoName))
                {
                    _lastLocalSeq = 0;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 这张牌没有百科资源名，不广播重放：" + msg.CardName);
                    return;
                }

                // 记下来：客人打完牌之后要把"共享敌人的战果"上报给房主（CastResultSync），
                // 上报里带着这个序号，房主才能判断"这张牌我自己算过没有"。
                _lastLocalSeq = msg.Seq;

                // 顺序通道已经接管出牌演出 → **不要**再发这条即时重放消息。
                // 为什么：同一条出牌动作现在会经 `CommandPlayAction` 走一遍权威定序，
                //   对端的演出改由「顺序通道轮到这条动作」时触发（CommandSync.ApplyRemote → CastSync.ApplyRemote）。
                //   如果这里还发一次，同一张牌会在对端播两遍，而且是在「没排队的时刻」播的，
                //   正好把刚接上的顺序又破坏掉。本地记账（_seq/_lastLocalSeq）照旧，只是不发包。
                if (CommandSync.BroadcastCast)
                {
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][重放] 出牌已交给顺序通道（DICE_COOP_ORDERCAST=0 可回退即时广播）：「" +
                        (msg.CardName ?? msg.CardSoName ?? "<未设置>") + "」");
                    return;
                }

                Sync.Send(msg);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 广播失败：" + e.Message);
            }
        }

        /// <summary>
        /// 登记一张"只播动画"的牌，到点按同一套规则收掉。
        ///
        /// 以前 <see cref="CardReplay.Play"/> 用的是 `Destroy(card.gameObject, 2.5f)` ——
        /// 那正是 `allPlayerCards` 里死引用的来源（改骰子崩溃的根）。现在统一走这里。
        /// </summary>
        internal static void Track(Component card, float afterSeconds)
        {
            if (card == null) return;
            MarkReplayCard(card);
            _pending.Add(new Pending
            {
                Card = card,
                At = (float)CoopClock.Seconds,
                Seat = -1,
                Name = "（仅动画）",
                PurgeAt = Mathf.Max(0.1f, afterSeconds),
            });
        }

        /// <summary>收到队友的出牌：在本机**真的打一次**。</summary>
        internal static ExecuteOutcome ApplyRemote(CastReplayAction act)
        {
            Watchdog.Beat(Watchdog.ApplyRemote);
            if (act == null) return ExecuteOutcome.Discarded;

            // 自己打的牌本地已经结算过了，再来一遍就是双份
            if (act.Seat == DiceCoopPlugin.LocalPeerIndex) return ExecuteOutcome.Discarded;

            // `DICE_COOP_CASTREPLAY=off`：只播报名字，**不造牌、不进结算链、不碰 VFX**。
            // 用来确认「打牌就崩」到底是不是重放引起的。
            if (_tier == CastTier.Off)
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][重放] P" + act.Seat + " 打出「" + act.CardName +
                                            "」（重放已关闭，只播报）");
                return ExecuteOutcome.Discarded;
            }

            // 不同一场战斗就别重放了（他那边有他的怪，我这边重放只会凭空掉血）。
            // 但**我自己倒下时必须收**：倒下的队友在看这场战斗，这正是 A 方案要的。
            if (!DeathSync.SelfDown && !BattleScope.SameBattleAs(act.Seat))
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][重放] 忽略 P" + act.Seat + " 的出牌（他在另一场战斗里）");
                return ExecuteOutcome.Discarded;
            }

            // ── 去重：同一条重放只允许生效一次 ──────────────────────
            string key = act.Seat + ":" + act.Seq;
            if (_seen.Contains(key))
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 重复的报文，丢弃：" + key);
                return ExecuteOutcome.Discarded;
            }
            _seen.Add(key);
            while (_seen.Count > KeepSeen) _seen.RemoveAt(0);

            // ★ 2026-10-21 20:2x（M7）：**默认不再造幽灵牌，只播报一行。**
            //
            // 为什么（这一整轮的事故都在这条路上）：
            //   · 造出来的幽灵牌会进 `allGameCards` / `allPlayerCards`，回收不及时就变成死引用
            //     （"改骰子时崩"）、牌堆里多一张牌、`ReplayInFlight` 一直为真把本机自己的
            //     交互/动画一起按下去；
            //   · 它历史上唯一的作用是"让队友那张牌在画面上出现一下"，而真正要看的
            //     **动画**已经证明会在联机时抛 `Enumeration already finished`（见 STATUS §0.0.1），
            //     早先为它写的抑制器 `ReplaySandbox/ReplayStateSuppress/ReplayRelicSuppress/
            //     ReplayInteraction` 全是为了给这张假牌擦屁股。
            //   · 现在的同步契约里，队友那张牌对**共享对象**的影响已经由
            //     `EnemyHpDelta`（M1）和设值事件承担 —— 不需要在本机再造一张牌。
            //
            // 所以：默认 = 不造牌、不登记、不回收，只打一行播报（信息量与原来等价）。
            // 想复现旧表现：`DICE_COOP_GHOST=1`。
            if (!SpawnGhost)
            {
                string nums0 = (act.Numbers == null || act.Numbers.Length == 0)
                    ? ""
                    : "（" + string.Join(",", Array.ConvertAll(act.Numbers, v => v.ToString())) + "）";
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][出牌] P" + act.Seat + " 打出「" + act.CardName + "」" +
                    (string.IsNullOrEmpty(act.CardName) ? act.CardSoName : act.CardName) + "」" + nums0 +
                    " —— 只播报（本机不造幽灵牌；对共享对象的影响走伤害/设值事件）");
                return ExecuteOutcome.Discarded;
            }

            Component card = null;
            try
            {
                card = CardReplay.Spawn(act.CardSoName);
                if (card == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 造不出这张牌：" + act.CardSoName);
                    Fail(act, "不合法（找不到这张卡的资源）");
                    return ExecuteOutcome.Discarded;
                }

                // 登记成"我们造的牌"：`AnimationGuard` 的两道兜底只对这个名单里的卡生效，
                // 本机玩家自己的牌一行行为都不变。
                MarkReplayCard(card);

                // 探针（DICE_COOP_ANIMPROBE=1 才生效）：把重放牌的动画配置体检一遍，
                // 与本机自己出牌那一行对比，就能区分「造卡没带动画配置」「加载失败」「过滤后为空」。
                AnimProbe.Dump("重放", card);

                // 一造出来就登记，**包括后面所有兜底/失败分支** —— 只要进了 `allGameCards`
                // 就必须有人负责把它摘掉，否则就是一张永远留在我牌库里的幽灵牌。
                var track = new Pending
                {
                    Card = card,
                    At = (float)CoopClock.Seconds,
                    Seat = act.Seat,
                    Name = act.CardName,
                    SoName = act.CardSoName,
                    Numbers = act.Numbers,
                    Seq = act.Seq,
                };
                _pending.Add(track);

                // ★ 数字必须在**结算之前**写回去：骰子改过的值就体现在这里。
                //   否则客人重放出来的是"这张牌的原始数值"，两声伤害就对不上了。
                WriteNumbers(card, act.Numbers);

                // ★ 目标：定向牌靠卡牌自己的 `_targetCharacter`，必须在构造命令之前放上去
                //   （`CommandCastCard.Execute` 里的结算直接读它）。
                ApplyTarget(card, act);

                // ★★ 线上默认到这里**只演不结算**：牌已造好、数字写回去了、目标设好了，
                //    然后自己播一次施放动画（`AnimationGuard.PlayRemoteCastAnimation`），
                //    但**绝不**调用 `CardCasted()` / `CommandCastCard` /
                //    `CardResolveAndCardFeedback` —— 那条链就是 `Enumeration already finished`
                //    崩溃的来源，而且它会让客人这边多算一次伤害/状态（本来就是错的）。
                //    伤害/状态一律以房主报文为准。牌 2.5 秒后由 Tick 统一回收。
                //    放在 `if (_failed)` 之前是有意的：这条路压根不需要命令链路，
                //    `CommandCastCard` 构造函数找不到也不该让这张牌立刻消失。
                if (_tier != CastTier.Full)
                {
                    string nums = (act.Numbers == null || act.Numbers.Length == 0)
                        ? ""
                        : "（" + string.Join(",", Array.ConvertAll(act.Numbers, v => v.ToString())) + "）";

                    if (_tier == CastTier.AnimationOnly)
                    {
                        bool played = AnimationGuard.PlayRemoteCastAnimation(card);
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][出牌] P" + act.Seat + " 打出「" + act.CardName + "」" +
                            (string.IsNullOrEmpty(act.CardName) ? act.CardSoName : act.CardName) + "」" + nums +
                            " —— " + (played
                                ? "重绘卡牌 + 播施放动画（不结算，伤害/状态以房主报文为准）"
                                : "重绘卡牌（这张牌没有可播的动画配置，只显示牌面）"));
                    }
                    else
                    {
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][出牌] P" + act.Seat + " 打出「" + act.CardName + "」" +
                            (string.IsNullOrEmpty(act.CardName) ? act.CardSoName : act.CardName) + "」" + nums +
                            " —— 仅显示，不播手绘动画、不结算（伤害/状态以房主报文为准）");
                    }

                    track.PurgeAt = 2.5f;
                    track.Commanded = false;
                    RecordOutcome(track, false);      // 没结算 = 一个数都没应用
                    return ExecuteOutcome.Discarded;
                }

                // ── 以下全部是开发用的完整重放（`DICE_COOP_CASTREPLAY=full`）──
                //    已知会崩（手绘动作同步暂缓，见 PLAN.md），线上不会走到这里。
                if (_failed)
                {
                    // 出牌命令这条路走不通：**别演半截动画**（用户 m11033），
                    // 造出来的牌立刻收掉，只弹一行播报。
                    Fail(track, "没找到 CommandCastCard 构造函数（命令链路起不来）");
                    return ExecuteOutcome.Discarded;
                }

                // ★★ 结算前体检（P0 硬崩的闸门，见 TryPreflight）★★
                //   不满足任何一条就"降级为只播动画"，并打一行说明原因的日志。
                //   宁可少演一次受击反馈，也绝不把一张来路不明的牌塞进游戏自己的结算链。
                if (!TryPreflight(card, out string why))
                {
                    Degrade(track, why);
                    return ExecuteOutcome.Discarded;
                }

                var payment = FreePayment(card);
                if (payment == null)
                {
                    Degrade(track, "交不出钱（造不出 CardPayment）");
                    return ExecuteOutcome.Discarded;
                }

                // ★★ 构造 = 入队（构造函数自己会调 `PlayerCommandHandler.AddCommand`）★★
                //   所以这里**绝不能**再调一次 AddCommand，否则这张牌打两遍。
                //   同时要挂上 `ApplyingRemote`：否则这次构造会被 `CommandSync.AddCommandPrefix`
                //   当成"我打出的牌"，再广播回网络 —— 无限回声。
                var cmd = Construct(card, payment);
                if (cmd == null)
                {
                    Fail(track, "命令没构造出来");
                    return ExecuteOutcome.Discarded;
                }
                track.Commanded = true;

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][重放] P" + act.Seat + " 打出「" + act.CardName + "」" +
                    (act.Numbers != null && act.Numbers.Length > 0 ? "（" + string.Join(",", ToStrings(act.Numbers)) + "）" : "") +
                    " —— 已入队，走游戏自己的结算链路");
                return ExecuteOutcome.Applied;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 失败：" + e.Message + "\n" + e.StackTrace);
                if (card != null) Fail(card, "异常: " + e.Message);
                return ExecuteOutcome.Failed;
            }
        }

        /// <summary>
        /// **结算前体检**：这张刚造出来的牌，塞进游戏自己的结算链会不会炸。
        ///
        /// 体检项全部来自 IL 实测（`CardManager.GenerateCardObjFromCardInfo` /
        /// `CardBase.SetByCardInfo` / `CardBase.CleanCard` / `CardBase.GetCardCoreInfo` /
        /// `CardBase.CardCasted` / `CardBase.CardResolve`），**每一条都是游戏自己无判空直接解引用的地方**：
        ///
        /// | 字段 | 游戏哪里裸用 | 后果 |
        /// |------|--------------|------|
        /// | `_linkedCardSo` | `ShouldPlayCardAnimation`、`SetArtRelatedByCardSo`、`extraTooltip` | NRE |
        /// | `CardKeywords` | `CleanCard`（GetEnumerator）、`GetCardCoreInfo`（ToArray）、`CardCasted`（foreach） | NRE |
        /// | `effectBases` | `CardResolve`（`new List&lt;EffectBase&gt;(effectBases)`、foreach） | NRE |
        /// | `rollableNumbers` | `CleanCard`（ToArray）、写数字 | NRE |
        /// | `EnemyManager` / `GetAllEnemy()` | `CardResolve` 首行 `EnemyManager.Instance.HasEnemy()` | NRE 或命令链永不结束 |
        ///
        /// 这些 NRE 全都发生在 `async UniTask` 状态机里 → 从 Unity 的 PlayerLoop 续体里逃出去 →
        /// `Crash!!! / RaiseException`。所以**必须在构造命令之前**挡住。
        ///
        /// 注意这里不把"动画路径为空"当致命项：`ShouldPlayCardAnimation` 对空列表是有保护的
        /// （`Count > 0` 才继续），空列表只会让这张牌没动画，不会崩 —— 但会打一行日志便于排查。
        /// </summary>
        internal static bool TryPreflight(Component card, out string reason)
        {
            reason = null;
            if (card == null) { reason = "牌是 null"; return false; }
            if (_cardBaseType != null && !_cardBaseType.IsInstanceOfType(card))
            {
                reason = "造出来的组件不是 CardBase（" + card.GetType().Name + "）";
                return false;
            }

            // 1) CardSo：动画、卡图、extraTooltip 的根资源
            object so = null;
            if (_linkedCardSoField != null)
            {
                so = SafeGet(_linkedCardSoField, card);
                if (so == null)
                {
                    reason = "缺 CardSo（_linkedCardSo == null，SetByCardInfo 没反查到资源）";
                    return false;
                }
            }

            // 2) 三个列表：游戏到处裸解引用
            if (!CheckList(card, _cardKeywordsField, "CardKeywords", out reason)) return false;
            if (!CheckList(card, _effectBasesField, "effectBases", out reason)) return false;
            if (!CheckList(card, _rollableNumbersField, "rollableNumbers", out reason)) return false;

            // 3) 游戏自己的核心信息：`CommandCastCard.Execute` 第一句就调它
            try
            {
                var core = StaticReferences.CardBaseGetCardCoreInfo?.Invoke(card, null);
                if (core == null)
                {
                    reason = "GetCardCoreInfo() 返回 null";
                    return false;
                }
                var nameField = core.GetType().GetField("CardName",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (nameField != null)
                {
                    var n = nameField.GetValue(core) as string;
                    if (string.IsNullOrEmpty(n))
                    {
                        reason = "GetCardCoreInfo().CardName 为空";
                        return false;
                    }
                }
            }
            catch (Exception e)
            {
                reason = "GetCardCoreInfo() 抛异常：" + Unwrap(e).Message;
                return false;
            }

            // 4) 场上得有敌人：`CardResolve` 首行 `if (!EnemyManager.Instance.HasEnemy()) return;`
            //    没有敌人时结算会直接返回，命令链就永远收不了尾（牌卡在半空）。
            string enemyWhy = EnemyCheck();
            if (enemyWhy != null)
            {
                reason = enemyWhy;
                return false;
            }

            // 5) 动画数据（非致命，只提示一次）
            WarnIfNoAnimation(so);
            return true;
        }

        private static bool CheckList(Component card, FieldInfo f, string name, out string reason)
        {
            reason = null;
            if (f == null)
            {
                // 反射句柄没拿到 → 这一项验不了，跳过（不因此禁用整个重放）
                if (!_preflightSkipLogged)
                {
                    _preflightSkipLogged = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 体检跳过一项：找不到字段 " + name);
                }
                return true;
            }

            object v;
            try { v = f.GetValue(card); }
            catch (Exception e) { reason = "读 " + name + " 失败：" + Unwrap(e).Message; return false; }

            if (v == null) { reason = "牌缺 " + name + "（null）"; return false; }

            var list = v as IEnumerable;
            if (list == null) return true;

            int i = 0;
            foreach (var item in list)
            {
                if (item == null) { reason = name + "[" + i + "] 是 null"; return false; }
                i++;
            }
            return true;
        }

        private static string EnemyCheck()
        {
            var getAll = StaticReferences.EnemyManagerGetAllEnemy;
            var inst = StaticReferences.EnemyManager;
            if (getAll == null || inst == null) return null;   // 验不了就不拦

            try
            {
                var mgr = inst();
                if (mgr == null) return "场上没有 EnemyManager（不在战斗里？）";
                var all = getAll.Invoke(mgr, null) as ICollection;
                if (all != null && all.Count == 0) return "场上没有敌人，结算会直接返回、命令链收不了尾";
            }
            catch (Exception e)
            {
                return "查敌人列表失败：" + Unwrap(e).Message;
            }
            return null;
        }

        private static void WarnIfNoAnimation(object so)
        {
            if (so == null || _soAnimInfoField == null || _animStandardPaths == null) return;
            try
            {
                var anim = _soAnimInfoField.GetValue(so);      // struct → boxed 副本
                if (anim == null) return;
                var paths = _animStandardPaths.GetValue(anim) as ICollection;
                var extra = _animExtraPaths?.GetValue(anim) as ICollection;
                int n = (paths?.Count ?? 0) + (extra?.Count ?? 0);
                if (n == 0)
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][重放] 这张牌没有动画数据（standard/extra 都为空）—— " +
                        "游戏会跳过演出直接结算，不影响正确性");
            }
            catch { /* 体检项，错了就跳过 */ }
        }

        private static object SafeGet(FieldInfo f, object obj)
        {
            try { return f.GetValue(obj); } catch { return null; }
        }

        private static Exception Unwrap(Exception e)
        {
            while (e is TargetInvocationException tie && tie.InnerException != null) e = tie.InnerException;
            return e;
        }

        /// <summary>
        /// **降级为"只播动画"**：牌已经造出来了，播一次 `CardCasted()` 让玩家看见，
        /// 然后交给回收流程（<see cref="Track"/>），**绝不进结算链**。
        ///
        /// 以前 <see cref="Fail"/> 的区别：Fail 是"连动画都不演、立刻收掉"，
        /// 降级是"动画照演，只是不结算"。用户的要求（m11033）是"打出来的牌要有表现"，
        /// 所以凡是"能演但不能安全结算"的情况都走这里。
        /// </summary>
        private static void Degrade(Pending track, string reason)
        {
            if (track == null) return;

            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][重放] P" + track.Seat + " 的「" + (string.IsNullOrEmpty(track.Name) ? track.SoName : track.Name) +
                "」降级为**只播动画**（不结算）：" + reason);

            if (track.Card != null)
            {
                try { CardReplay.Announce(track.Card, track.Seat, track.SoName); }
                catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 降级播动画失败：" + Unwrap(e).Message); }
            }

            // 交回给 Tick 统一回收（2.5 秒后从两张表里摘掉再销毁）
            track.PurgeAt = 2.5f;
            track.Commanded = false;
            // 降级 = 没走结算 = 一个数都没应用：房主不能算"我算过了"
            RecordOutcome(track, false);
        }

        /// <summary>
        /// 开发变量 `DICE_COOP_CASTREPLAY` → 表现方式。**不设就是线上行为（只重绘卡牌）**；
        /// 其余值只为排查保留，认不出来的一律退回线上行为。
        /// </summary>
        private static CastTier ParseTier(string flag)
        {
            if (string.IsNullOrEmpty(flag)) return CastTier.DisplayOnly;
            switch (flag.Trim().ToLowerInvariant())
            {
                case "full":
                case "1":
                case "settle":
                    return CastTier.Full;
                case "display":
                case "card":
                case "cards":
                    return CastTier.DisplayOnly;
                case "anim":
                case "animation":
                    return CastTier.AnimationOnly;
                case "off":
                case "none":
                case "false":
                    return CastTier.Off;
                default:
                    // 打错的变量值 → 落到线上行为，而不是偷偷变回完整重放
                    return CastTier.DisplayOnly;
            }
        }

        private static string TierName(CastTier t)
        {
            switch (t)
            {
                case CastTier.DisplayOnly: return "只重绘卡牌（不播手绘动画、不结算）";
                case CastTier.AnimationOnly: return "重绘卡牌 + 手绘动作（不结算）";
                case CastTier.Off: return "完全关闭（只播报）";
                default: return "完整重放（走游戏结算链）";
            }
        }

        /// <summary>
        /// 重放没能真正生效：**立刻截停动画、立刻回收**，只留一行播报。
        ///
        /// 用户 m11033 原话：「虽然这次操作是不生效的，但是动画能不能直接截停，对这张牌做额外的处理」。
        /// 所以这里不演半截动画、也不留幽灵牌。
        /// </summary>
        private static void Fail(Pending track, string reason)
        {
            _fails++;
            RecordOutcome(track, false);
            if (track != null && !track.Reported)
            {
                track.Reported = true;
                Banner.Show("P" + track.Seat + " 打出 " + (string.IsNullOrEmpty(track.Name) ? track.SoName : track.Name) +
                            " —— 你这边没能重放", 3f);
            }
            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][重放] 失败：" + reason + "，已截停动画并回收（本局失败 " + _fails + " 次）");

            if (track != null)
            {
                if (track.Card != null)
                {
                    StopAnimation(track.Card);
                    // 立刻收：先从 allPlayerCards 摘掉，再让游戏自己销毁；收不掉就先隐藏（绝不留死引用）
                    if (!Purge(track.Card)) Hide(track.Card);
                }
                _pending.Remove(track);
            }
        }

        /// <summary>还没造出牌就失败了（资源找不到之类）：只播报，没有牌要收。</summary>
        private static void Fail(CastReplayAction act, string reason)
        {
            _fails++;
            if (act != null)
                Banner.Show("P" + act.Seat + " 打出 " + act.CardName + " —— 你这边没能重放", 3f);
            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][重放] 失败：" + reason + "，已截停动画并回收（本局失败 " + _fails + " 次）");
        }

        /// <summary>异常路径：按牌找回它那条登记，走同一套失败处理。</summary>
        private static void Fail(Component card, string reason)
        {
            for (int i = 0; i < _pending.Count; i++)
                if (ReferenceEquals(_pending[i].Card, card)) { Fail(_pending[i], reason); return; }
            _fails++;
            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][重放] 失败：" + reason + "，已截停动画并回收（本局失败 " + _fails + " 次）");
            try { if (!Purge(card)) Hide(card); } catch { }
        }

        /// <summary>
        /// 把一张重放出来的牌的动画**立刻停掉**（不销毁，回收交给 <see cref="Purge"/>）。
        ///
        /// 只用确定存在、且不碰物理模块的 API：关掉所有 `Renderer`（卡面 / 3D 骰子 / 飘字都在子物体上），
        /// 再把 `Animator` 按类型名关掉（插件不引用 Unity.Animation 模块，只能反射）。
        /// </summary>
        private static void StopAnimation(Component card)
        {
            try
            {
                var go = card.gameObject;
                foreach (var r in go.GetComponentsInChildren<Renderer>(true)) r.enabled = false;
                foreach (var c in go.GetComponentsInChildren<Component>(true))
                {
                    if (c == null) continue;
                    var t = c.GetType();
                    if (t.Name != "Animator" && t.Name != "Animation") continue;
                    try
                    {
                        var p = t.GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
                        if (p != null && p.CanWrite) p.SetValue(c, false, null);
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// 每帧跑一次：把重放出来的那张"幽灵"收掉。
        ///
        /// 为什么要收：`GenerateCardObjFromCardInfo` 会把卡塞进 `allPlayerCards` / `allGameCards`
                /// 结算完 `CommandCardFinish` 又按 destination 把它丢进**弃牌堆**（`CardDiscardLogic`）。
        /// 这张牌本来就不该存在于我的牌库里 —— 不收就把我的弃牌数、以及所有
        /// "扫一遍玩家的牌"的逻辑全带脏了。`RemoveCardFromGame` 正是游戏自己的解绑+销毁。
        /// </summary>
        internal static void Tick()
        {
            // 全局保险：`allPlayerCards` 里的死引用是"改骰子必崩"的根源，每 2 秒清一次
            if (DiceCoopPlugin.Runtime != null) CardGuard.Sweep();

            if (_pending.Count == 0) return;

            // 交互被抑制之后：把广播里的数字再钉一遍（混沌子命令可能重掷过牌面）
            if (_rewriteRequested)
            {
                _rewriteRequested = false;
                try
                {
                    foreach (var q in _pending)
                    {
                        if (q.Card == null || q.Reported) continue;
                        WriteNumbers(q.Card, q.Numbers);
                    }
                    DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 已把广播里的数字重新钉到 " + _pending.Count +
                                                " 张重放牌上（交互界面已跳过）");
                }
                catch (Exception e)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 重钉数字失败：" + e.Message);
                }
            }

            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                var p = _pending[i];
                if (p.Card == null) { _pending.RemoveAt(i); continue; }

                float age = (float)CoopClock.Seconds - p.At;

                // 兜底路径（只播了动画、没走命令）：卡永远停在 Unassigned，只能按时间收
                if (p.PurgeAt > 0f)
                {
                    if (age < p.PurgeAt) continue;
                    if (Purge(p.Card)) _pending.RemoveAt(i);
                    else if (age > p.PurgeAt + PurgeAfter)
                    {
                        // 收不掉（还在堆里 / 还在结算）：**只隐藏，不销毁** —— 销毁了就是死引用
                        Hide(p.Card);
                        _pending.RemoveAt(i);
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][重放] P" + p.Seat + " 的「" + p.Name +
                            "」一直没法回收，改为隐藏（不销毁，避免 allPlayerCards 里留死引用）");
                    }
                    continue;
                }

                int place = PlaceOf(p.Card);

                // 命令构造出去了、但游戏一直没来认领（还停在 Unassigned）→ 重放没生效：
                // 立刻截停动画 + 回收 + 播报，别让观战者看半截动画（用户 m11033），
                if (p.Commanded && !p.Reported && place == PlaceUnassigned && age > FailAfter)
                {
                    Fail(p, "命令没有生效（等 " + FailAfter + "s 仍无人认领）");
                    continue;
                }

                // 进了牌堆就一动不动（实测量到的 place=3 = Stack，挂十几秒）：判定"我这边算不完这张牌了"。
                // 不销毁、只把它从"正在结算"里摘出去 —— 牌本体仍按下面的老时间线回收，
                // 但房主的血量得由客人上报的战果来对齐，否则就是"客人打了、房主没掉血、客人被改回去"。
                if (p.Commanded && !p.Abandoned && !p.Reported && place == PlaceStack && age > StuckAfter)
                {
                    p.Abandoned = true;
                    RecordOutcome(p, false);
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][重放] P" + p.Seat + " 的「" + p.Name + "」卡在结算里 " + StuckAfter +
                        " 秒没动静 —— 判定房主端没能应用这张牌，改由 P" + p.Seat +
                        " 上报的战果接手（牌本体照常回收）");
                }

                // 还在 Stack（正在结算）或 Unassigned（命令还没轮到）就别动它，动画还没播完
                bool busy = place == PlaceStack || place == PlaceUnassigned;
                if (age < 0.25f || (busy && age < PurgeAfter)) continue;

                if (Purge(p.Card))
                {
                    _pending.RemoveAt(i);
                    // 结局：跳过结算的（AnimationGuard 整段跳过）算"没应用"，其余算"房主自己算过了"
                    RecordOutcome(p, !p.Skipped);
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][重放] P" + p.Seat + " 的「" + p.Name + "」结算完毕，已回收（place=" + place + "）");
                    ReplaySandbox.EndOfCard("P" + p.Seat + " 的「" + p.Name + "」结算完毕，已回收（place=" + place + "）");
                }
                else if (age > PurgeAfter + 4f)
                {
                    Hide(p.Card);
                    _pending.RemoveAt(i);
                    RecordOutcome(p, false);
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][重放] P" + p.Seat + " 的「" + p.Name + "」超时仍回收不了，" +
                        "改为隐藏（place=" + place + "）");
                }
            }
        }

        // ── 内部 ────────────────────────────────────────────────────

        private static object Construct(Component card, object payment)
        {
            var ctor = StaticReferences.CommandCastCardCtor;
            if (ctor == null) return null;

            var ps = ctor.GetParameters();
            var args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                var t = ps[i].ParameterType;
                if (t.IsInstanceOfType(card)) args[i] = card;
                else if (t.IsInstanceOfType(payment)) args[i] = payment;
                else args[i] = null;
            }

            // 游戏自己的出牌入口也会清一次"被反制"标记，保持一致（IL：`TryToUseCard` 里那一步）
            try { StaticReferences.CardBaseResetCountered?.Invoke(card, null); } catch { }

            bool prev = CommandSync.ApplyingRemote;
            CommandSync.ApplyingRemote = true;
            try
            {
                return ctor.Invoke(args);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] CommandCastCard 构造失败：" + e.Message);
                return null;
            }
            finally
            {
                CommandSync.ApplyingRemote = prev;
            }
        }

        /// <summary>
        /// **免费的**支付信息。
        ///
        /// 为什么不用 `CardBase.CheckCanBePlayed()` 让游戏自己算（`CommandSync` 走的就是那条）：
        /// 那条路会返回一张**指向我自己的法力/血**的支付单，
        /// `PayThePayment()` 一执行就**把客人的魔力骰子扣掉** —— 观战重放凭什么花我的钱。
        /// `CardPaymentType == "Free"` 时 `PayThePayment()` 直接返回 true，一分钱不扣。
        ///
        /// 代价：`manaColorEUsedToCastThisCard` 会是空的。依赖"用了什么颜色法力"的少数效果
        /// 在重放这一侧会有差异 —— 未确认，需要实测（见报告）。
        /// </summary>
        private static object FreePayment(Component card)
        {
            var ctor = StaticReferences.CardPaymentCtor;
            if (ctor == null) return null;

            var ps = ctor.GetParameters();
            var args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                var t = ps[i].ParameterType;
                if (t == typeof(bool)) args[i] = true;
                else if (t == typeof(string)) args[i] = "Free";
                else if (t.IsArray) args[i] = Array.CreateInstance(t.GetElementType() ?? typeof(object), 0);
                else if (t.IsInstanceOfType(card)) args[i] = card;
                else args[i] = null;
            }

            try { return ctor.Invoke(args); }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] CardPayment 构造失败：" + e.Message);
                return null;
            }
        }

        private static void ApplyTarget(Component card, CastReplayAction act)
        {
            if (act.TargetKind != (int)TargetKind.Enemy || act.TargetId < 0) return;

            var ctor = StaticReferences.CardBaseSetTargetCharacter;
            if (ctor == null) return;

            var target = ResolveEnemy(act.TargetId);
            if (target == null)
            {
                // 解析不到就**不写**：写 null 只会把"本来指着的目标"清掉
                DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 找不到目标怪 " + act.TargetId + "，不设目标");
                return;
            }

            try { ctor.Invoke(card, new[] { target }); }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 设置目标失败：" + e.Message); }
        }

        /// <summary>用游戏自己的 `GetEnemyBattleUniqueID()` 找怪 —— 这个 ID 跨机稳定。</summary>
        private static object ResolveEnemy(int id)
        {
            var m = StaticReferences.EnemyManagerGetAllEnemy;
            if (m == null) return null;

            object mgr = null;
            try { mgr = StaticReferences.EnemyManager?.Invoke(); } catch { }
            if (mgr == null) return null;

            try
            {
                var list = m.Invoke(mgr, null) as IEnumerable;
                if (list == null) return null;
                foreach (var e in list)
                {
                    if (e == null) continue;
                    if (CommandPlayAction.StableIdOf(e) == id) return e;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 遍历敌人失败：" + ex.Message);
            }
            return null;
        }

        /// <summary>
        /// 把广播来的数字按顺序写回新造出来的那张牌。
        ///
        /// 两端用**同一个枚举方式**（`GetComponentsInChildren(RNumber)`）取"牌面上的数字"，
        /// 同一份 `CardInfo` 造出来的牌，子物体顺序是一致的，所以按下标一一对应就够。
        ///
        /// 骰子型的数字不能只改显示值：`CollapseRNumberToANumber` 会在结算时**重新掷一次**。
        /// 所以我把它直接**钉成**队友那个点数（`CollapseRNumberToCertainNumber` 内部就只是
        /// `_collapsedState.IsCollapsed = true; CollapsedResult = value`，不动别的状态）。
        /// </summary>
        private static void WriteNumbers(Component card, int[] numbers)
        {
            if (card == null || numbers == null || numbers.Length == 0) return;
            if (_rNumberType == null) return;

            Component[] arr;
            try { arr = card.GetComponentsInChildren(_rNumberType, true); }
            catch { return; }
            if (arr == null || arr.Length == 0) return;

            if (arr.Length != numbers.Length)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][重放] 数字个数对不上（本机 " + arr.Length + " 个，队友 " + numbers.Length +
                    " 个），按前 " + Mathf.Min(arr.Length, numbers.Length) + " 个写");
            }

            int n = Mathf.Min(arr.Length, numbers.Length);
            for (int i = 0; i < n; i++)
            {
                var r = arr[i];
                if (r == null) continue;
                try
                {
                    bool dice = false;
                    if (_isDiceNumber != null)
                    {
                        var v = _isDiceNumber.Invoke(r, null);
                        dice = v is bool b && b;
                    }

                    if (dice && _collapseDice != null)
                        _collapseDice.Invoke(r, new object[] { numbers[i] });
                    else if (_setNumberRegular != null)
                        _setNumberRegular.Invoke(r, new object[] { numbers[i], true });
                }
                catch (Exception e)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 写第 " + i + " 个数字失败：" + e.Message);
                }
            }
        }

        /// <summary>
        /// 广播用的数字：取 `RNumber.number`（玩家**实际看到的那个数**）。
        ///
        /// 为什么不用 `RNumber.GetStableIntNumber()`：那个方法对骰子型数字返回的是
        /// `(最小+最大)/2` 的中间值（"稳定比较值"），不是点数。用于文字播报够用，
        /// 用于**重放结算**就会把队友掷出来的 7 变成 (1+13)/2=7 之外的别的数。
        /// </summary>
        internal static int[] ReadNumbers(object card)
        {
            try
            {
                var comp = card as Component;
                if (comp == null || _rNumberType == null) return new int[0];

                var arr = comp.GetComponentsInChildren(_rNumberType, true);
                if (arr == null || arr.Length == 0) return new int[0];

                var list = new List<int>(arr.Length);
                foreach (var r in arr)
                {
                    if (r == null) continue;
                    object v = null;
                    try { v = _rNumberNumber != null ? _rNumberNumber.GetValue(r) : _stableInt?.Invoke(r, null); }
                    catch { }
                    if (v is int n) list.Add(n);
                }
                return list.ToArray();
            }
            catch { return new int[0]; }
        }

        /// <summary>
        /// 收掉一张重放出来的"幽灵"。返回 true 表示处理完了（可以不管它了），
        /// false 表示"现在还不能动"（还在结算链路里 / 刚进了手牌），下一帧再来。
        ///
        /// ── 为什么销毁前要这么多检查（用户 m11042 报的崩溃）──────────────
        /// <code>
        /// NullReferenceException at UnityEngine.GameObject.SetActive
        ///   at Card.CardBase.Open3DCollider
        ///   at RollNumber.RollNumberManager.Open3DCollidersOnCards   ← foreach (allPlayerCards) c.Open3DCollider()
        ///   at RollNumber.RollNumberManager.EnterChooseRNumberMod    ← 每次改骰子都走这里
        /// </code>
        /// IL 全扫 `Combat.CardManager` 的结论：`allPlayerCards` **从来没有被单张移除过**
        /// （只有开局初始化和战后清空会整体重建），而 `GenerateCardObjFromCardInfo` 会往里 AddCommand`）★★
        /// 所以我们只要 `Destroy` 一张造出来的牌，`allPlayerCards` 里就留下一个死引用，
        /// 之后每次改骰子都炸。现在我们**先从 allPlayerCards 摘掉**（<see cref="Unregister"/>），
        /// 再让游戏自己 `RemoveCardFromGame` 收尾。
        /// </summary>
        private static bool Purge(Component card)
        {
            int place = PlaceOf(card);

            // ① 还在结算链路里、或者已经进了手牌：这时候销毁会把牌面 UI / 结算动画弄崩，等下一轮
            if (place == PlaceStack || place == PlaceHand) return false;
            if (InPile("cardStack", card) || InPile("cardHand", card)) return false;

            // ② 先把它从 allPlayerCards 摘掉 —— 游戏自己从不做这件事，不做就会留下死引用
            bool wasRegistered = Unregister(card);

            //   同时从"这是我们造的牌"名单里摘掉：instanceID 会被 Unity 复用，
            //     留着会让本机以后打出的牌被 AnimationGuard 的 prefix 误判成重放牌。
            UnmarkReplayCard(card);

            // ②'' 销毁前先把它身上的 DOTween 补间掐掉 —— 否则牌没了、补间还在跑，
            //      下一帧读到已释放的 Transform 就是原生访问违例（用户 m00921：主机打牌即崩）。
            KillTweens(card);

            // ③ 再走游戏自己的解绑 + 扣缩动画 + Destroy
            try
            {
                var mgr = CardManagerInstance();
                if (mgr != null && _removeCardFromGame != null)
                {
                    _removeCardFromGame.Invoke(mgr, new object[] { card });
                    if (wasRegistered)
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][重放] 已先把这张牌从 allPlayerCards 摘掉（避免改骰子时崩）");
                    return true;
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] RemoveCardFromGame 失败，改直接销毁：" + e.Message);
            }

            // ④ 兜底：只有确认它已经不在 allPlayerCards / 任何牌堆里，才敢直接 Destroy
            if (StillListed(card))
            {
                Hide(card);
                return true;
            }
            try { UnityEngine.Object.Destroy(card.gameObject); }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 直接销毁失败：" + e.Message); }
            return true;
        }

        /// <summary>还挂在 allPlayerCards 或某个牌堆列表里吗 —— 是的话就绝不能 Destroy。</summary>
        private static bool StillListed(Component card)
        {
            if (InPile("cardStack", card) || InPile("cardHand", card) ||
                InPile("cardGrave", card) || InPile("cardLibrary", card) || InPile("cardExerted", card))
                return true;
            try
            {
                var mgr = CardManagerInstance();
                if (mgr == null || _allPlayerCardsField == null) return false;
                var list = _allPlayerCardsField.GetValue(mgr) as IList;
                return list != null && list.Contains(card);
            }
            catch { return false; }
        }

        /// <summary>
        /// 把这张牌从 `CardManager.allPlayerCards` 里摘掉。
        ///
        /// 取证（`build\acs.dll`，`Combat.CardManager` 全部方法的 IL 扫过一遍）：
        ///   · `GetAllPlayerCards()` = `allPlayerCards.ToArray()`
        ///   · `GenerateCardObjFromCardInfo` / `AddCardToPlayerCards` 会 `Add`
        ///   · `RemoveCardFromItsList` 只动 cardLibrary / cardHand / cardGrave / cardStack /
        ///     cardExerted / cardView —— **没有 allPlayerCards**
        ///   · 只有 `GameStartPlayerCardInitial` / `AfterBattleCleanAllCardsToLibrary` 整体重建它
        /// 也就是说：一张"造出来又销毁"的牌会**一直**留在里面，直到战斗结束。
        /// </summary>
        private static bool Unregister(Component card)
        {
            try
            {
                var mgr = CardManagerInstance();
                if (mgr == null || _allPlayerCardsField == null || card == null) return false;
                var list = _allPlayerCardsField.GetValue(mgr) as IList;
                if (list == null || !list.Contains(card)) return false;
                list.Remove(card);
                return true;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 已先把这张牌从 allPlayerCards 摘牌失败：" + e.Message);
                return false;
            }
        }

        private static int PlaceOf(Component card)
        {
            try
            {
                if (_getCardPlace == null || card == null) return -1;
                return Convert.ToInt32(_getCardPlace.Invoke(card, null));
            }
            catch { return -1; }
        }

        /// <summary>这张牌现在还挂在某个牌堆列表里吗（cardStack / cardHand …）。</summary>
        private static bool InPile(string field, Component card)
        {
            try
            {
                FieldInfo f;
                if (!PileFields.TryGetValue(field, out f) || f == null) return false;
                var mgr = CardManagerInstance();
                if (mgr == null || card == null) return false;
                var list = f.GetValue(mgr) as IList;
                return list != null && list.Contains(card);
            }
            catch { return false; }
        }

        /// <summary>收不掉时的退路：只把牌藏起来，绝不 Destroy —— 留着它至少不会变成死引用。</summary>
        private static void Hide(Component card)
        {
            try { if (card != null) card.gameObject.SetActive(false); }
            catch { }
        }

        // ── 幽灵牌身上的 DOTween 补间（用户 m00921 的崩溃）───────────────────
        //
        // 现象：客人打牌 → 主机重放正常；**主机自己打一张牌 → 主机进程直接崩**。
        // Player.log 里崩溃前一条是：
        //   DOTWEEN ► DEBUG MODE INFO ► [tween target: LinkedStrike]
        //   Target or field is missing/null
        //   at UnityEngine.Transform.get_position_Injected ...
        // 目标是**重放过的那张幽灵牌**，不是主机手里那张。
        //
        // 原因：幽灵牌是 `GenerateCardObjFromCardInfo` 现造的，入场/行走动画全是 DOTween
        // 补间（`DOMoveX` / `DOMoveY`）。我们销毁走 `RemoveCardFromGame`，那条链路只
        // `await` 它自己那个 `DOScale`，**别的补间没人收**。牌 Destroy 之后补间还在跑，
        // 下一帧去读已经释放的 Transform：DOTween 的 safe mode 只能接住托管异常，
        // 原生访问违例接不住 —— 直接 Crash!!!（`SymInit` 那段）。
        //
        // 所以销毁前把整棵子树的补间掐掉。用反射调 `DG.Tweening.DOTween.Kill`，
        // 不为这一点点功能给插件加一条 DOTween 程序集引用（游戏自己的 DLL，版本随游戏走）。
        private static MethodInfo _tweenKill;
        private static bool _tweenKillProbed;

        private static void KillTweens(Component card)
        {
            try
            {
                if (card == null) return;

                if (!_tweenKillProbed)
                {
                    _tweenKillProbed = true;
                    var dotween = Type.GetType("DG.Tweening.DOTween, DOTween");
                    if (dotween != null)
                    {
                        foreach (var m in dotween.GetMethods(BindingFlags.Public | BindingFlags.Static))
                        {
                            var ps = m.GetParameters();
                            if (m.Name == "Kill" && ps.Length == 2 &&
                                ps[0].ParameterType == typeof(object) &&
                                ps[1].ParameterType == typeof(bool))
                            {
                                _tweenKill = m;
                                break;
                            }
                        }
                    }
                    if (_tweenKill == null)
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][重放] 找不到 DG.Tweening.DOTween.Kill —— 幽灵牌的补间不会被掐，销毁后可能崩");
                }
                if (_tweenKill == null) return;

                var trs = card.GetComponentsInChildren<Transform>(true);
                int n = 0;
                for (int i = 0; i < trs.Length; i++)
                {
                    var t = trs[i];
                    if (t == null) continue;
                    try { _tweenKill.Invoke(null, new object[] { t, false }); n++; } catch { }
                    try { _tweenKill.Invoke(null, new object[] { t.gameObject, false }); } catch { }
                }
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][重放] 已掐掉幽灵牌「" + card.name + "」身上的补间（" + n + " 个节点）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 掐补间失败：" + e.Message);
            }
        }

        private static object CardManagerInstance()
        {
            try
            {
                if (_cardManagerInstance != null) return _cardManagerInstance.GetValue(null);
                if (_cardManagerInstanceField != null) return _cardManagerInstanceField.GetValue(null);
            }
            catch { }
            return null;
        }

        internal static string SoName(object card)
        {
            try
            {
                var comp = card as Component;
                if (comp == null) return "";
                var getSo = comp.GetType().GetMethod("GetLinkedCardSo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var so = getSo?.Invoke(card, null) as UnityEngine.Object;
                if (so == null) return "";
                return so.name;
            }
            catch { return ""; }
        }

        internal static string CardName(object card)
        {
            try
            {
                var p = card.GetType().GetProperty("CardName",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return p?.GetValue(card, null) as string ?? "";
            }
            catch { return ""; }
        }

        private static string[] ToStrings(int[] values)
        {
            var s = new string[values.Length];
            for (int i = 0; i < values.Length; i++) s[i] = values[i].ToString();
            return s;
        }

        private static Type FindType(string name)
        {
            foreach (var t in StaticReferences.GameAssembly().GetTypes())
                if (t.Name == name || t.FullName == name) return t;
            return null;
        }
    }
}
