using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

// 手绘动作同步已暂缓（见 PLAN.md「手绘动作同步（暂缓）」），本文件当前不被调用。
// 安装点 `CoopHooks.AnimationGuard.Install(...)` 已被注释掉；恢复条件见 PLAN.md。
namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 重放牌的**演出**（队友出牌时，本机要看见牌飞过去 + 命中特效）。
    ///
    /// ── 一、为什么重放牌原本一点动画都没有（逐条对过 acs.dll IL + 实机日志）─────
    ///  · `Command.CommandCastCard/&lt;Execute&gt;d__5::MoveNext` 造结算命令时压的是
    ///    `new CommandResolveCard(card, (CardResolveSource)0, false, true)` —— **source = 0**；
    ///    而 `CommandResolveCard::.ctor` 是唯一写 `CardBase::cardResolveSource` 的地方。
    ///    所以 `CardBase::ShouldPlayCardAnimation()` 对幽灵牌返回 **true**，
    ///    "没动画"不是被它挡掉的。
    ///  · 真正断在 `VFX.AnimationManager::GenPlayAnimationInfoByAnimationInfo`：
    ///    它的 IL 是 `initobj PlayAnimationInfo` → `switch(info.cardAnimationType)`，
    ///    **只有 case 1 有分支**，case 0 / 2 直接跳到方法尾返回那个 `default`
    ///    （`IsValidAnimationInfo == false`）→ 调用方 `PlayAnimationByAnimationInfo`
    ///    第一行 `if (!IsValidAnimationInfo) return;` → 什么都不播。
    ///  · 而 `EffectAnimationInfo::GetStandardAnimationSos()` 里明明有数据（AnimProbe 实测
    ///    `标准动画=1`），自建路径不看那个 switch，所以 03:14 那版能播出来（日志实证：
    ///    `[Coop][动画] 重放牌：自建重建（第 1 次）……选中「CardFx_LinkedPalm」`）。
    ///
    /// ── 二、那 NRE 到底是谁抛的（`Player-prev.log` 行 2112-2126 逐字）─────────
    /// <code>
    /// NullReferenceException: Object reference not set to an instance of an object
    ///   at (wrapper dynamic-method) VFX.AnimationManager.DMD&lt;..GenPlayAnimationInfoByAnimationInfo&gt;(EffectAnimationInfo,Vector2,string)
    ///   at Card.CardBase.CardResolveAndCardFeedback () [0x001a4]
    /// </code>
    ///  · 栈顶**只有 Harmony 的 wrapper 帧**，我们的 `GenPrefix` 帧一次都没出现；
    ///    NRE 前后日志里也没有我们 prefix 的任何一行（既没有"自行重建重放动画失败"，
    ///    也没有"本机出牌：走原版"）⇒ 异常不是从 `GenPrefix` 的 try 里逃出去的，
    ///    而是炸在 **Harmony 为"有 `object[] __args` 且参数/返回值都是 struct 的方法"
    ///    生成的胶水**里。这类胶水在 prefix 返回 false（跳过原体）时要回写 `__args`、
    ///    要给 struct 返回值填 `__result`，Mono 下会拿到空引用。
    ///  · 与此同时那版把 `EnterCardFeedback` 挂在该 async 方法的状态机 `MoveNext` 上，
    ///    日志里明确是 `✘ 没挂上 ……：IL Compile Error (unknown location)` —— 牌身份探针
    ///    从来没生效过，于是"哪张牌算重放"完全靠时间窗猜，本机自己的牌被误判成重放牌，
    ///    走进那条会 NRE 的胶水 → 异常冒到 Unity 同步上下文 → 出牌队列卡死。
    ///
    /// ── 三、现在的做法（本文件的全部内容）────────────────────────────────
    ///  ① **换挂点，彻底离开 struct 胶水**：改成挂 `Card.CardBase::ShouldPlayCardAnimation() : Boolean`
    ///     （普通实例方法，`bool` 进 `bool` 出，没有 `__args`、没有 struct 参数/返回值）。
    ///     它的 IL 就在 `CardResolveAndCardFeedback` 里 gen 的**前一步**被调用，
    ///     `__instance` 恰好就是那张 `CardBase` —— 用它可以精确判定"这张牌是不是我们造的"，
    ///     不再需要 async 状态机反射、也不需要时间窗猜身份。
    ///     同时对 `<CardResolve>d__101::MoveNext` 里的同一调用点无害：那里它只用来算
    ///     `UniTask.Delay(effect.PreResolveDelay * FrameInterval)`，不产生动画。
    ///  ② 判定为**重放牌**时，在 prefix 里**自己播一次**（`GetStandardAnimationSos()`
    ///     → 游戏自己的 `ShufflingExtension.Random` 抽 → `new PlayAnimationInfo(so,pos,"Player")`
    ///     → `AnimationManager.PlayAnimationByAnimationInfo`），然后 `__result = false`
    ///     跳过原版那一段（它本来也只会返回 default）。
    ///  ③ 判定为**本机自己的牌**时，prefix 立刻 `return true` —— 原版一行不改。
    ///  ④ `GenPlayAnimationInfoByAnimationInfo` 上的 `GenPrefix` 保留成**后备**：
    ///     只有在 ① 没挂上 且显式 `DICE_COOP_ANIMREBUILD=1` 时才会接管。
    ///  ⑤ finalizer 继续兜（只吞重放牌/重放窗口内的异常），日志一次看全。
    ///
    /// ── 四、安全边界 ────────────────────────────────────────────────────
    ///  每一步都判 null；任何一步不满足就 `return true` 交回原版；
    ///  所有 prefix 整体包 try/catch，**绝不把异常抛给游戏**（这正是上一版卡死的直接原因）。
    /// </summary>
    internal static class AnimationGuard
    {
        // ── 日志节流 ──
        private const int MaxLogs = 20;
        private const int LocalLogMax = 30;
        private static int _logs;
        private static int _animWarned;
        private static int _localLogged;
        /// <summary>这局第一次"放行自己的牌播动画"是否已经打过日志（只打一次）。</summary>
        private static bool _animOnLogged;

        // ── 统计（LogStats 打印后清零）──
        private static int _swallowed;      // finalizer 吞掉了多少次
        private static int _skipped;        // 整段 CardResolveAndCardFeedback 被跳过多少次
        private static int _rebuilt;        // 重放牌播动画成功多少次
        private static int _localOriginal;  // 本机自己的牌走原版多少次

        // ── 补丁状态 ──
        private static bool _prefixOk;      // SkipFeedback（CardResolveAndCardFeedback 前缀）
        private static bool _shouldPlayOk;  // ShouldPlayPrefix（主路径）
        private static bool _genPrefixOk;   // GenPrefix（后备）
        private static bool _finalizerOk;

        /// <summary>根因方法（`GenPlayAnimationInfoByAnimationInfo`）的 finalizer 是否挂上了。</summary>
        internal static bool FinalizerPatched { get; private set; }

        /// <summary>
        /// 重放反馈的窗口尾巴（秒）。只在 `CastSync.IsReplayCard` 为真时被打开
        /// （本机自己出的牌在上游就被挡掉了，走不到这里）。
        /// </summary>
        private static float _replayFeedbackUntil;

        /// <summary>
        /// 当前的牌身份：由 `ShouldPlayPrefix` 写入"这次结算属于哪张牌、它是不是我们造的"。
        /// 只保鲜 `IdentityHold` 秒，够覆盖同一次结算里的同步调用 + 相邻 await 恢复。
        /// </summary>
        private static object _identityCard;
        private static bool _identityIsReplay;
        private static float _identityAt;
        private const float IdentityHold = 1.0f;

        /// <summary>同一张牌只播一次动画（`CardResolveAndCardFeedback` 与 `CardResolve` 都会问）。</summary>
        private static int _playedId;
        private static float _playedAt;
        private const float PlayDedupSeconds = 3f;

        // ── 自行重建/播放所需的反射句柄（不引用、不加载游戏程序集）──
        private static ConstructorInfo _playInfoCtor;      // PlayAnimationInfo(AnimationSo, Vector2, string)
        private static MethodInfo _playByInfo;             // AnimationManager.PlayAnimationByAnimationInfo(PlayAnimationInfo)
        private static PropertyInfo _animMgrInstanceProp;  // AnimationManager.Instance（属性）
        private static FieldInfo _animMgrInstanceField;    // AnimationManager.Instance（实测是静态字段，属性兜底用）
        private static FieldInfo _isTargetedField;         // EffectAnimationInfo.isTargeted
        private static MethodInfo _getStdSos;              // EffectAnimationInfo.GetStandardAnimationSos() : List<AnimationSo>
        /// <summary>`EffectAnimationInfo.standardAnimationPaths`（`string[]`）—— 我们按下标读它，绕开游戏的 foreach。</summary>
        private static FieldInfo _stdPathsField;
        /// <summary>`EffectAnimationInfo.LoadAnimationSo(string)` —— 把路径变成 AnimationSo。</summary>
        private static MethodInfo _loadAnimSo;
        private static MethodInfo _getExtraSos;            // EffectAnimationInfo.GetExtraAnimationSos()
        private static MethodInfo _shuffleRandom;          // Utilities.ShufflingExtension.Random<T>(IList<T>)
        private static FieldInfo _linkedCardSoField;       // CardBase._linkedCardSo
        private static FieldInfo _soAnimInfoField;         // CardSo.cardAnimationInfo（struct）
        private static bool _animRefsOk;

        /// <summary>
        /// **现在的立场（2026-10-21 18:45）：这条演出链上我们一个字都不挂。**
        ///
        /// 走过的三条路，全都在真机上留下过证据：
        ///   ① 挂 5 个（含 struct 参数/struct 实例方法）→ `mono_install_ftnptr_eh_callback`
        ///      那几帧的 Mono 运行时崩溃；
        ///   ② 只挂 `GenPlayAnimationInfoByAnimationInfo` 的 finalizer → 第 1 张牌能吞掉
        ///      `Enumeration already finished` 并打出去，第 2 张牌直接 `Crash!!!`
        ///      （`Crash_2026-10-21_104325752` / `104416692`）；
        ///   ③ 全撤 → 异常在 async 状态机里变成 faulted UniTask，出牌命令永远结算不完 → 卡死。
        ///
        /// 三条都不可接受，说明**问题不在"怎么兜"，而在这条链本身在联机时就会抛**。
        /// 所以改法换了一层：在 `ShouldPlayCardAnimation()`（bool 进 bool 出、Harmony 最安全的形态）
        /// 直接返回 false，让游戏**根本走不到**这条链（IL 见 `ShouldPlayPrefix` 的注释）。
        /// 这条链上一个补丁都不留 —— 万一还崩，栈里就干干净净全是游戏自己的帧，再没有"是不是我们"的余地。
        /// </summary>
        private static readonly string[] FinalizerTargets = new string[0];

        /// <summary>`DICE_COOP_ANIMGENFIN=0` → 不挂 gen 上的 finalizer（对照实验用）。</summary>
        private static readonly bool AnimGenFinOff =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_ANIMGENFIN"), "0",
                          StringComparison.Ordinal);

        /// <summary>
        /// **联机期间彻底不要特效**（`DICE_COOP_NOANIM=1`）。
        ///
        /// ★ 2026-10-21 22:2x 语义改了：以前这个变量是"关掉游戏的动画链"，现在
        /// **游戏的动画链在联机时永远不进**（那条链有已知会抛 `Enumeration already finished`
        /// 的 `foreach`，见 `SafeStandardSos`），动画改由 `PlaySafeAutoAnimation` 播。
        /// 所以这个变量现在的意思是"连我们自己也不播"。
        /// </summary>
        private static readonly bool AnimFullyOff =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_NOANIM"), "1",
                           StringComparison.Ordinal);

        private static int _suppressed;

        /// <summary>现在是不是联机局（有会话 = 有人在同一条会话里）。</summary>
        private static bool InCoop()
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                return rt != null && rt.Session != null;
            }
            catch { return false; }
        }

        /// <summary>
        /// async 方法的壳挂 finalizer 没用（异常在编译器生成的状态机里），
        /// 所以额外挂到 `&lt;方法名&gt;d__NN::MoveNext` 上 —— **只挂 finalizer**。
        /// （上一版在这里还挂了 prefix 做牌身份探针，实测必然 `IL Compile Error`，已删除。）
        /// </summary>
        private static readonly string[][] AsyncTargets =
        {
            // `Card.CardBase` 的两条（`CardResolveAndCardFeedback` / `CardResolve`）**不再挂**：
            // 演出链现在由 `ShouldPlayPrefix` 在更上面整段短路，不需要兜；而且它们正是
            // 120 份崩溃转储里那两层 DMD 包装 —— 一个都不留。
            new[] { "Command.CommandResolveCard", "Execute" },
            new[] { "Command.CommandCastCard", "Execute" },
        };

        /// <summary>
        /// 【默认关闭】`GenPlayAnimationInfoByAnimationInfo` 上"自建重建"后备前缀的开关。
        ///
        /// 主路径已经换成 `ShouldPlayCardAnimation`（见文件头），这条只在主路径没挂上、
        /// 且有人显式 `DICE_COOP_ANIMREBUILD=1` 时才启用（排查/回归用）——
        /// 它踩过的 `object[] __args` + struct 返回值胶水 NRE 是真机实证过的。
        /// </summary>
        private static readonly bool GenRebuildEnabled =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_ANIMREBUILD"), "1",
                          StringComparison.Ordinal);

        /// <summary>
        /// 【线上急停开关】`DICE_COOP_ANIMOFF=1` → 本文件所有 prefix 一律放行原版
        /// （重放牌回到"没动画但绝不卡死"的状态）。用户真机上万一还有异常，
        /// 设这一个变量重启即可退回原版行为，不用改代码、不用换 DLL。
        /// </summary>
        private static readonly bool AnimOff =
            IsOn(Environment.GetEnvironmentVariable("DICE_COOP_ANIMOFF"));

        private static bool IsOn(string v)
        {
            return string.Equals(v, "1", StringComparison.Ordinal) ||
                   string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(v, "on", StringComparison.OrdinalIgnoreCase);
        }

        private static float Now()
        {
            try { return UnityEngine.Time.realtimeSinceStartup; } // [表现层时长]
            catch { return 0f; }
        }

        /// <summary>当前身份是否可信（拿到了牌对象，且在保鲜期内）。</summary>
        private static bool IdentityKnown
        {
            get
            {
                try { return _identityCard != null && (Now() - _identityAt) < IdentityHold; }
                catch { return false; }
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  安装
        // ══════════════════════════════════════════════════════════════════

        internal static void Install(Harmony harmony, Assembly asm)
        {
            var fin = new HarmonyMethod(typeof(AnimationGuard).GetMethod(
                nameof(Catch), BindingFlags.Static | BindingFlags.NonPublic));
            // 纯演出方法用的 finalizer：无条件吞（见 CatchAnim 的注释）
            var finAnim = new HarmonyMethod(typeof(AnimationGuard).GetMethod(
                nameof(CatchAnim), BindingFlags.Static | BindingFlags.NonPublic));
            var skip = new HarmonyMethod(typeof(AnimationGuard).GetMethod(
                nameof(SkipFeedback), BindingFlags.Static | BindingFlags.NonPublic));
            var shouldPlay = new HarmonyMethod(typeof(AnimationGuard).GetMethod(
                nameof(ShouldPlayPrefix), BindingFlags.Static | BindingFlags.NonPublic));

            EnsureAnimRefs(asm);

            int ok = 0, fail = 0, miss = 0;

            // ── 1. 主路径：`CardBase::ShouldPlayCardAnimation()` 的 prefix ─────────
            //   普通实例方法（bool 进 bool 出），离 gen 只有一步，且 __instance 就是那张牌。
            var cardBase = asm.GetType("Card.CardBase", false);
            if (cardBase != null)
            {
                bool any = false;
                foreach (var m in SafeMethods(cardBase))
                {
                    if (m.Name != "ShouldPlayCardAnimation") continue;
                    if (m.ReturnType != typeof(bool)) continue;
                    if (TryPatch(harmony, m, finalizer: null, prefix: shouldPlay))
                    {
                        any = true; ok++; _shouldPlayOk = true;
                    }
                    else fail++;
                }
                if (!any) miss++;
            }
            else miss++;

            // ── 2. 同步方法的 finalizer（gen 额外挂后备前缀）─────────────────────
            //    这一组**全是纯演出方法**（见 FinalizerTargets），所以一律挂"无条件吞"的那个
            //    —— 演出失败只该是"这次没动画"，绝不能把牌打出去这件事一起带走。
            foreach (var spec in FinalizerTargets)
            {
                var parts = spec.Split(':');
                if (AnimGenFinOff && parts.Length > 1 && parts[1] == "GenPlayAnimationInfoByAnimationInfo")
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][兜底] DICE_COOP_ANIMGENFIN=0 → 故意不挂 " + parts[1] +
                        "（对照实验：这时候打牌会因为演出异常卡死）");
                    continue;
                }
                var t = asm.GetType(parts[0], false);
                if (t == null) { miss++; continue; }

                bool any = false;
                foreach (var m in SafeMethods(t))
                {
                    if (m.Name != parts[1] || m.IsAbstract) continue;
                    if (TryPatch(harmony, m, finalizer: finAnim, prefix: null))
                    {
                        any = true; ok++;
                    }
                    else fail++;
                }
                if (!any) miss++;
            }

            // ── 3. `CardResolveAndCardFeedback` 的 prefix（动画数据为空时整段跳过）──
            if (cardBase != null)
            {
                foreach (var m in SafeMethods(cardBase))
                {
                    if (m.Name != "CardResolveAndCardFeedback") continue;
                    if (TryPatch(harmony, m, finalizer: null, prefix: skip)) { ok++; _prefixOk = true; }
                    else fail++;
                    break;
                }
            }
            else miss++;

            // ── 4. async 状态机 MoveNext 的 finalizer（只兜异常，不再挂 prefix）────
            //    `Card.CardBase` 的两个是**演出段**（`CardResolveAndCardFeedback` 里就是播动画）
            //    → 无条件吞；`Command.*` 的两个是结算本体 → 保持"只吞重放牌"的老闸门，
            //    因为那边的异常意味着"这张牌没结算完"，不该被悄无声息地丢掉。
            foreach (var kv in AsyncTargets)
            {
                var owner = asm.GetType(kv[0], false);
                if (owner == null) { miss++; continue; }
                bool isCardFeedback = kv[0] == "Card.CardBase";
                var useFin = isCardFeedback ? finAnim : fin;

                bool any = false;
                string prefix = "<" + kv[1] + ">d__";
                foreach (var nested in SafeNested(owner))
                {
                    if (nested == null || !nested.Name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    var moveNext = nested.GetMethod("MoveNext",
                        BindingFlags.Public | BindingFlags.NonPublic |
                        BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (moveNext == null) continue;
                    if (TryPatch(harmony, moveNext, finalizer: useFin, prefix: null)) { any = true; ok++; }
                    else fail++;
                }
                if (!any) miss++;
            }

            _finalizerOk = ok > 0;
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][兜底] 结算链兜底：一共挂上 " + ok + " 个补丁（失败 " + fail + "，没找到 " + miss + "）" +
                "；主路径 ShouldPlayCardAnimation（重放牌自己播动画）=" + (_shouldPlayOk ? "✔ 成功" : "✘ 失败") +
                "；根因补丁 GenPlayAnimationInfoByAnimationInfo=" + (FinalizerPatched ? "✔ 成功" : "✘ 失败") +
                "；后备自建前缀（DICE_COOP_ANIMREBUILD=1 才启用）=" + (_genPrefixOk ? "✔ 成功" : "✘ 失败") +
                "；跳过前缀 CardResolveAndCardFeedback=" + (_prefixOk ? "✔ 成功" : "✘ 失败") +
                "；动画反射句柄=" + (_animRefsOk ? "✔ 齐" : "✘ 不齐（重放牌只剩原版路径）") +
                "；演出异常无条件吞=" + (AnimSwallowOff ? "关（DICE_COOP_ANIMSWALLOW=0）" : "开") +
                "；急停开关 DICE_COOP_ANIMOFF=" + (AnimOff ? "开（全部放行原版）" : "关"));

            if (!_shouldPlayOk)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][动画] ⚠ 主路径没挂上 —— 重放牌不会有动画（不会卡死，只是没演出）。" +
                    "后备路径需要手动 DICE_COOP_ANIMREBUILD=1。");
            }
        }

        private static bool TryPatch(Harmony harmony, MethodBase m, HarmonyMethod finalizer, HarmonyMethod prefix)
        {
            try
            {
                // ★ **具名参数**：旧代码把 finalizer 传在 transpiler 位置上，
                //   导致 TargetParameterCountException / IL Compile Error，补丁从未生效。
                harmony.Patch(m, prefix: prefix, finalizer: finalizer);
                if (m.Name == "GenPlayAnimationInfoByAnimationInfo") FinalizerPatched = true;
                string pname = prefix != null && prefix.method != null ? prefix.method.Name : null;
                string what = prefix != null && finalizer != null
                    ? "（prefix=" + (pname ?? "?") + " + finalizer）"
                    : prefix != null ? "（prefix=" + (pname ?? "?") + "）" : "（finalizer 吞异常）";
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][兜底] ✔ 挂上 " + (m.DeclaringType?.Name ?? "?") + "." + m.Name + what);
                return true;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][兜底] ✘ 没挂上 " + (m.DeclaringType?.Name ?? "?") + "." + m.Name + "：" + e.Message);
                return false;
            }
        }

        private static MethodInfo[] SafeMethods(Type t)
        {
            try
            {
                return t.GetMethods(BindingFlags.Instance | BindingFlags.Static |
                                    BindingFlags.Public | BindingFlags.NonPublic |
                                    BindingFlags.DeclaredOnly);
            }
            catch { return Array.Empty<MethodInfo>(); }
        }

        private static Type[] SafeNested(Type t)
        {
            try { return t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic); }
            catch { return Array.Empty<Type>(); }
        }

        /// <summary>
        /// 反射句柄一次备齐，并且**把每个成员的解析结果写进启动日志** ——
        /// 这样一次运行就能看出谁没拿到（上一版就是因为 `Instance` 只在属性里找、
        /// 实际是静态字段，导致整条自建路径静默失效）。
        /// </summary>
        private static void EnsureAnimRefs(Assembly asm)
        {
            var lines = new List<string>();
            try
            {
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic;

                var mgr = asm.GetType("VFX.AnimationManager", false);
                var pInfo = asm.GetType("VFX.PlayAnimationInfo", false);
                var eInfo = asm.GetType("VFX.EffectAnimationInfo", false);
                var shuf = asm.GetType("Utilities.ShufflingExtension", false);
                var card = asm.GetType("Card.CardBase", false);

                if (mgr == null) lines.Add("AnimationManager=✘(类型没找到)");
                if (pInfo == null) lines.Add("PlayAnimationInfo=✘(类型没找到)");
                if (eInfo == null) lines.Add("EffectAnimationInfo=✘(类型没找到)");

                if (mgr != null)
                {
                    // ★ 实测 IL 是 `ldsfld VFX.AnimationManager::Instance`（静态字段）；
                    //   属性只是兜底，两个都试、都记日志。
                    _animMgrInstanceProp = mgr.GetProperty("Instance", Any | BindingFlags.Static);
                    _animMgrInstanceField = mgr.GetField("Instance", Any | BindingFlags.Static);
                    lines.Add("AnimationManager.Instance=" +
                        (_animMgrInstanceField != null ? "OK(静态字段)"
                         : _animMgrInstanceProp != null ? "OK(属性)" : "✘(既无字段也无属性)"));

                    _playByInfo = mgr.GetMethod("PlayAnimationByAnimationInfo", Any | BindingFlags.Instance);
                    lines.Add("PlayAnimationByAnimationInfo=" +
                        (_playByInfo != null
                            ? "OK(" + _playByInfo.GetParameters().Length + " 参,实例)"
                            : "✘"));
                }

                if (pInfo != null)
                {
                    foreach (var c in pInfo.GetConstructors(Any | BindingFlags.Instance))
                    {
                        var ps = c.GetParameters();
                        if (ps.Length != 3) continue;
                        if (ps[1].ParameterType.Name != "Vector2") continue;
                        if (ps[2].ParameterType != typeof(string)) continue;
                        _playInfoCtor = c;
                        break;
                    }
                    lines.Add("PlayAnimationInfo::.ctor=" +
                        (_playInfoCtor != null ? "OK(" + ParamSig(_playInfoCtor) + ")" : "✘(3 参 ctor 没找到)"));
                }

                if (eInfo != null)
                {
                    _isTargetedField = eInfo.GetField("isTargeted", Any | BindingFlags.Instance);
                    lines.Add("EffectAnimationInfo.isTargeted=" + (_isTargetedField != null ? "OK(字段)" : "✘"));

                    _getStdSos = eInfo.GetMethod("GetStandardAnimationSos", Any | BindingFlags.Instance);
                    lines.Add("GetStandardAnimationSos=" +
                        (_getStdSos != null ? "OK(返回 " + _getStdSos.ReturnType.Name + ")" : "✘"));

                    // ★ 2026-10-21 22:2x：**这个方法本身会抛**（IL 实证）——
                    //   `EffectAnimationInfo::GetStandardAnimationSos` 里是一个
                    //   `foreach (var path in standardAnimationPaths)`（IL_0013 取字段 →
                    //   IL_0018 GetEnumerator → IL_0022 get_Current → IL_0054 MoveNext），
                    //   联机时那个数组枚举器会抛 `InvalidOperationException: Enumeration already finished`
                    //   （栈：`Array+InternalEnumerator.get_Current ← Random<T> ← 本方法 ← CardResolveAndCardFeedback`）。
                    //   所以**我们自己读**这个数组：字段 + `LoadAnimationSo`，全程只有下标访问，
                    //   一个枚举器都不用。见 `SafeStandardSos`。
                    _stdPathsField = eInfo.GetField("standardAnimationPaths", Any | BindingFlags.Instance);
                    lines.Add("standardAnimationPaths=" + (_stdPathsField != null ? "OK(数组，按下标读)" : "✘"));

                    _loadAnimSo = eInfo.GetMethod("LoadAnimationSo", Any | BindingFlags.Instance);
                    lines.Add("LoadAnimationSo=" +
                        (_loadAnimSo != null ? "OK(" + ParamSig(_loadAnimSo) + ")" : "✘"));

                    _getExtraSos = eInfo.GetMethod("GetExtraAnimationSos", Any | BindingFlags.Instance);
                    lines.Add("GetExtraAnimationSos=" + (_getExtraSos != null ? "OK" : "✘(可选)"));
                }

                if (shuf != null)
                {
                    foreach (var m in shuf.GetMethods(Any | BindingFlags.Static))
                    {
                        if (m.Name != "Random" || !m.IsGenericMethodDefinition) continue;
                        if (m.GetParameters().Length != 1) continue;
                        _shuffleRandom = m;
                        break;
                    }
                }
                lines.Add("ShufflingExtension.Random<T>=" +
                    (_shuffleRandom != null ? "OK(" + _shuffleRandom.GetGenericArguments().Length + " 个泛型参数)" : "✘"));

                // 牌 → CardSo → EffectAnimationInfo：直接顺着字段类型走，不用猜类型全名。
                if (card != null)
                {
                    _linkedCardSoField = card.GetField("_linkedCardSo", Any | BindingFlags.Instance);
                    lines.Add("CardBase._linkedCardSo=" + (_linkedCardSoField != null ? "OK" : "✘"));

                    var soType = _linkedCardSoField?.FieldType;
                    if (soType != null)
                    {
                        _soAnimInfoField = soType.GetField("cardAnimationInfo", Any | BindingFlags.Instance);
                        lines.Add("CardSo.cardAnimationInfo=" + (_soAnimInfoField != null ? "OK(结构体)" : "✘"));
                    }
                }
                else lines.Add("CardBase=✘(类型没找到)");

                _animRefsOk = (_animMgrInstanceProp != null || _animMgrInstanceField != null) &&
                              _playByInfo != null &&
                              _playInfoCtor != null &&
                              _isTargetedField != null &&
                              _getStdSos != null &&
                              _linkedCardSoField != null &&
                              _soAnimInfoField != null;

                DiceCoopPlugin.Log?.LogInfo("[Coop][动画] 反射：" + string.Join(" / ", lines.ToArray()));
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][动画] 反射总判定：" + (_animRefsOk ? "✔ 齐（重放牌可自行播放动画）"
                        : "✘ 不齐（重放牌退回原版路径，只保证不卡死）") +
                    "；抽签随机源=" + (_shuffleRandom != null ? "游戏自己的 ShufflingExtension.Random" : "UnityEngine.Random 兜底"));
            }
            catch (Exception e)
            {
                _animRefsOk = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop][动画] 反射句柄初始化失败：" + e.Message +
                                               "（已解析：" + string.Join(" / ", lines.ToArray()) + "）");
            }
        }

        private static string ParamSig(MethodBase m)
        {
            try
            {
                var ps = m.GetParameters();
                var names = new string[ps.Length];
                for (int i = 0; i < ps.Length; i++) names[i] = ps[i].ParameterType.Name;
                return string.Join(",", names);
            }
            catch { return "?"; }
        }

        // ══════════════════════════════════════════════════════════════════
        //  主路径：CardBase::ShouldPlayCardAnimation() 的前缀
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// `CardBase::ShouldPlayCardAnimation()` 的 prefix —— 同时干两件事：
        ///
        ///  1. **认牌**：`__instance` 就是这张 `CardBase`，`CastSync.IsReplayCard` 判它是不是
        ///     我们 `CardReplay.Spawn` 造出来的重放牌。结果写进 `_identityCard/_identityIsReplay`，
        ///     供 `GenPrefix`/`Catch` 用。这是"本机牌 vs 重放牌"唯一可靠的判据。
        ///  2. **替重放牌播一次动画**：见 `PlayReplayAnimation`。播成功 → `__result = false`
        ///     并跳过原方法（原方法返回 true 只会让游戏去调那个永远返回 default 的 gen）。
        ///
        /// 返回 true = 原方法照跑（**本机自己的牌永远走这条**）；返回 false = 跳过原方法。
        /// 整段包 try/catch：任何异常都 `return true` 交给原版，绝不抛给游戏。
        /// </summary>
        private static bool ShouldPlayPrefix(object __instance, ref bool __result)
        {
            try
            {
                if (AnimOff) return true;      // 急停：原版一行不碰

                // ★★★ 联机期间：整段施放动画**直接关掉**（2026-10-21 18:45）★★★
                //
                // 这一版不再区分"本机牌 / 重放牌"，而是一律让 `ShouldPlayCardAnimation()`
                // 返回 false。IL 实证（`Card.CardBase/<CardResolveAndCardFeedback>d__135::MoveNext`）：
                // <code>
                //   IL_0180  call    CardBase::ShouldPlayCardAnimation
                //   IL_0185  brfalse @IL_01BF          ← 返回 false 就整段跳过
                //   IL_0187  …cardAnimationInfo…
                //   IL_01B5  call    AnimationManager::GenPlayAnimationInfoByAnimationInfo
                //   IL_01BA  callvirt AnimationManager::PlayAnimationByAnimationInfo
                //   IL_01BF  …（继续结算，跟动画无关）
                // </code>
                // 也就是说：**在这里返回 false，游戏就永远不会走到
                // `GenPlayAnimationInfoByAnimationInfo → ShufflingExtension.Random<T>`**，
                // 而那条路就是这几次崩溃/卡死的唯一现场（崩溃栈 + 托管异常栈都指着它，
                // 抛的是 `InvalidOperationException: Enumeration already finished`）。
                // 结算逻辑一点都不受影响（它在这段之后继续）。
                //
                // 代价说清楚：**联机期间卡牌的施放动画没有了**。但那条链路现在本来就是坏的
                // （联机时每次都抛），演出来也是"卡、不完整"，等于没有还多一次崩溃。
                // 关掉它换"一局能顺畅打完"，是这个阶段唯一合理的选择。
                //
                // 想开回来做实验：`DICE_COOP_NOANIM=0`（明确知道会崩再用）。
                if (InCoop() && !AnimOff)
                {
                    // ★★ 2026-10-21 22:2x：**联机时一律不进游戏的动画链，改由我们自己播** ★★
                    //
                    // 实证（用户贴的完整栈）：
                    // <code>
                    // InvalidOperationException: Enumeration already finished
                    //   Array+InternalEnumerator<T>.get_Current
                    //   Utilities.ShufflingExtension.Random<T>(IList<T>)
                    //   VFX.AnimationManager.GenPlayAnimationInfoByAnimationInfo
                    //   CardBase.CardResolveAndCardFeedback
                    // </code>
                    // 而 `Random<T>` 自己只是 `list[rng.Next(count)]` —— 真正的枚举器在它上游：
                    // `EffectAnimationInfo::GetStandardAnimationSos` 里那个
                    // `foreach (var path in standardAnimationPaths)`（IL 实证）。**那是游戏自己的 bug**，
                    // 我们改不了它，只能不进去。
                    //
                    // 所以：游戏的 `ShouldPlayCardAnimation()` 恒 false（那条链一步都不走），
                    // 动画改由 `PlaySafeAutoAnimation` 播 —— 它读同一个 `standardAnimationPaths`，
                    // 但**只按下标访问**，全程没有枚举器。
                    //
                    // `DICE_COOP_NOANIM=1` → 连我们自己也不播（完全不要特效）。
                    bool muted = AnimFullyOff;
                    bool played = false;
                    if (!muted)
                    {
                        try { played = PlaySafeAutoAnimation(__instance); } catch { played = false; }
                    }

                    __result = false;
                    if (!_animOnLogged)
                    {
                        _animOnLogged = true;
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][动画] 联机期间动画改由我们播（不碰游戏那条已知会抛异常的链）：首张「" +
                            ObjectName(__instance) + "」播放=" + (muted ? "关(NoAnim)" : (played ? "成功" : "跳过")));
                    }
                    return false;
                }

                if (CastSync.DisplayOnly) return true;
                if (__instance == null) return true;

                bool replay;
                try { replay = CastSync.IsReplayCard(__instance); }
                catch { return true; }   // 判不了就当本机牌 → 原版一行不碰

                _identityCard = __instance;
                _identityIsReplay = replay;
                _identityAt = Now();

                // ★★ 本机自己的牌：一行不碰 ★★
                if (!replay)
                {
                    _localOriginal++;
                    if (_localLogged < LocalLogMax)
                    {
                        _localLogged++;
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][动画] 本机出牌：走原版（不接管）——「" + ObjectName(__instance) +
                            "」，累计 " + _localOriginal + " 次");
                    }
                    return true;
                }

                // 同一次结算里会被问两次（feedback 那边一次、CardResolve 那边一次），只播一次。
                int id = IdOf(__instance);
                if (id == _playedId && (Now() - _playedAt) < PlayDedupSeconds) return true;

                if (!PlayReplayAnimation(__instance)) return true;   // 播不出来 → 完全交回原版

                _playedId = id;
                _playedAt = Now();
                _rebuilt++;
                if (_logs < MaxLogs)
                {
                    _logs++;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][动画] 重放牌：已播动画（第 " + _rebuilt + " 次）——「" + ObjectName(__instance) + "」");
                }

                __result = false;   // 跳过原版那段（它对着 cardAnimationType 的 switch，重放牌取不到）
                return false;
            }
            catch (Exception e)
            {
                if (_animWarned < MaxLogs)
                {
                    _animWarned++;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][动画] 播放重放动画时出错，交回原版（第 " + _animWarned + " 次）：" +
                        e.GetType().Name + "：" + e.Message);
                }
                return true;
            }
        }

        /// <summary>
        /// **我们自己版本的 `GetStandardAnimationSos()`：全程只用下标，一个枚举器都不碰。**
        ///
        /// 为什么非要有它（用户贴的完整异常栈）：
        /// <code>
        /// InvalidOperationException: Enumeration already finished
        ///   Array+InternalEnumerator`1[T].get_Current
        ///   Utilities.ShufflingExtension.Random[T](IList[T] list)
        ///   VFX.AnimationManager.GenPlayAnimationInfoByAnimationInfo
        ///   Card.CardBase.CardResolveAndCardFeedback
        /// </code>
        /// 真凶在 `EffectAnimationInfo::GetStandardAnimationSos` 的那个
        /// `foreach (var path in standardAnimationPaths)`（IL 实录：`ldfld` → `GetEnumerator`
        /// → `get_Current` / `MoveNext`）—— 联机时那个数组枚举器会抛。
        /// 它不是"数据不对"，是**枚举器状态坏了**，而我们控制不了它。
        /// 所以这里改成：读 `standardAnimationPaths` 字段 → 用 `Length` 和 `GetValue(i)` 逐个取
        /// （对应 IL 里原本那两句 `LoadAnimationSo` + `Debug.LogWarning`），结果完全等价。
        /// </summary>
        private static List<object> SafeStandardSos(object info)
        {
            var list = new List<object>();
            if (info == null || _stdPathsField == null || _loadAnimSo == null) return list;

            // ★ 2026-10-21 22:2x：`standardAnimationPaths` 的真实类型是 **`List<string>`**，
            //   不是 `string[]`（元数据签名实录：`06 15 12 … 0e` = 字段 / GENERICINST / … / string）。
            //   第一版写成 `as Array` 永远拿到 null → 判成"动画配置是空的" → 一张都不播。
            //   用 `IList` 按下标读：`List<T>` 和数组都吃得下，而且**不经过任何枚举器**
            //   —— 这一点是刻意的，见上面那段崩溃栈。
            System.Collections.IList paths = null;
            try { paths = _stdPathsField.GetValue(info) as System.Collections.IList; } catch { return list; }
            if (paths == null) return list;

            int n;
            try { n = paths.Count; } catch { return list; }

            for (int i = 0; i < n; i++)
            {
                string p = null;
                try { p = paths[i] as string; } catch { continue; }
                if (string.IsNullOrEmpty(p)) continue;

                object so = null;
                try { so = _loadAnimSo.Invoke(info, new object[] { p }); } catch { so = null; }
                if (so == null)
                {
                    if (_animWarned < MaxLogs)
                    {
                        _animWarned++;
                        DiceCoopPlugin.Log?.LogWarning("[Coop][动画] 找不到动画资源，跳过：" + p);
                    }
                    continue;
                }
                list.Add(so);
            }

            if (_pathsLogged < 3)
            {
                _pathsLogged++;
                DiceCoopPlugin.Log?.LogInfo("[Coop][动画] 标准动画配置：" + n + " 条路径，成功加载 " +
                                            list.Count + " 个（" + (info.GetType().Name) + "）");
            }
            return list;
        }

        private static int _pathsLogged;

        /// <summary>
        /// 联机时"我们自己播这次施放动画"。和 `PlayReplayAnimation` 同一套，
        /// 区别只在标准动画的取法（走 `SafeStandardSos`，不碰游戏那个会抛的 foreach）。
        /// </summary>
        private static bool PlaySafeAutoAnimation(object card)
        {
            if (!_animRefsOk) return false;
            return PlayReplayAnimation(card);
        }

        /// <summary>
        /// 用游戏自己的类型把"重放动画"当作独立一件事播掉：
        /// `card._linkedCardSo.cardAnimationInfo` → `GetStandardAnimationSos()`（空则 extra）
        /// → `ShufflingExtension.Random&lt;T&gt;` 抽一条 → `new PlayAnimationInfo(so, pos, "Player")`
        /// → `AnimationManager.Instance.PlayAnimationByAnimationInfo(info)`。
        ///
        /// `slotName` 固定 `"Player"`（原版在 `CardResolveAndCardFeedback` 里写死的就是这个字符串）；
        /// `pos` 用这张牌当前世界坐标的 x（原版传的是 `(targetPosition.x, 0)`）。
        ///
        /// 任何一步拿不到就返回 false，调用方 `return true` 走原版。
        /// </summary>
        private static bool PlayReplayAnimation(object card)
        {
            if (!_animRefsOk) return false;
            if (card == null) return false;

            object so = null;
            try { so = _linkedCardSoField.GetValue(card); } catch { return false; }
            if (so == null) return false;

            object info = null;
            try { info = _soAnimInfoField.GetValue(so); } catch { return false; }
            if (info == null) return false;   // EffectAnimationInfo 是 struct，装不进 object 才算失败

            // ① 标准动画：**我们自己读**（游戏那个 `GetStandardAnimationSos()` 里有已知会抛的 foreach）
            IList raw = SafeStandardSos(info);
            if (raw == null || raw.Count == 0)
            {
                // ② 标准动画为空时用额外动画兜一下
                if (_getExtraSos != null)
                {
                    try { raw = _getExtraSos.Invoke(info, null) as IList; } catch { raw = null; }
                }
            }
            if (raw == null || raw.Count == 0)
            {
                if (_animWarned < MaxLogs)
                {
                    _animWarned++;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][动画] 这张重放牌的动画配置是空的（标准+额外都是 0 条）—— 不播，交回原版「" +
                        ObjectName(card) + "」");
                }
                return false;
            }

            // 过滤 null 元素，避免 Random<T> 抽到空引用（那是原版会抛 NRE 的地方）
            var cand = new List<object>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                object o = null;
                try { o = raw[i]; } catch { o = null; }
                if (o != null) cand.Add(o);
            }
            if (cand.Count == 0) return false;

            object picked = PickAnimationSo(raw, cand);
            if (picked == null) return false;

            bool targeted = false;
            try { targeted = (bool)_isTargetedField.GetValue(info); } catch { targeted = false; }

            var pos = CardPosition(card);
            object where = targeted ? (object)pos : UnityEngine.Vector2.zero;

            object playInfo;
            try { playInfo = _playInfoCtor.Invoke(new object[] { picked, where, "Player" }); }
            catch (Exception e)
            {
                if (_animWarned < MaxLogs)
                {
                    _animWarned++;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][动画] 构造 PlayAnimationInfo 失败：" + e.Message);
                }
                return false;
            }
            if (playInfo == null) return false;

            object mgr = AnimManagerInstance();
            if (mgr == null) return false;

            try { _playByInfo.Invoke(mgr, new[] { playInfo }); }
            catch (Exception e)
            {
                if (_animWarned < MaxLogs)
                {
                    _animWarned++;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][动画] PlayAnimationByAnimationInfo 调用失败：" + e.Message);
                }
                return false;
            }

            if (_logs < MaxLogs)
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][动画]   细节：动画=" + SoName(picked) + "、targeted=" + targeted +
                    "、pos=(" + pos.x.ToString("0.##") + "," + pos.y.ToString("0.##") + ")、slot=Player");
            return true;
        }

        private static object AnimManagerInstance()
        {
            try
            {
                if (_animMgrInstanceField != null) return _animMgrInstanceField.GetValue(null);
                if (_animMgrInstanceProp != null) return _animMgrInstanceProp.GetValue(null, null);
            }
            catch { }
            return null;
        }

        // ══════════════════════════════════════════════════════════════════
        //  对外入口：给"队友出牌"单独播一次施放动画（不进结算链）
        // ══════════════════════════════════════════════════════════════════

        private static int _remoteAnimOk;
        private static int _remoteAnimFail;

        /// <summary>
        /// **队友打出一张牌时，本机单独播一次施放动画。**
        ///
        /// 这是"远端出牌＝重绘卡牌 **+ 手绘动作**"的落点，也是唯一安全的那条路：
        ///   · 造牌 → 写数字 → 设目标 → 播动画，**到此为止**；
        ///   · **绝不**构造 `CommandCastCard` / 走 `CommandResolveCard` / 进
        ///     `CardResolveAndCardFeedback`（那条链就是 `Enumeration already finished` 崩溃的来源，
        ///     而且它会在客人这边再结算一次，本来就是错的）。
        ///
        /// 之所以能这么干：游戏自己播施放动画只需要三样东西 ——
        /// `CardBase._linkedCardSo.cardAnimationInfo` 里的动画配置、`AnimationManager.Instance`、
        /// 一个 `PlayAnimationInfo`。`PlayReplayAnimation` 就是照这个顺序自己拼的。
        ///
        /// 任何一步拿不到 → 返回 false（牌照样在场、照样有播报，只是没演出），**绝不抛**。
        /// </summary>
        internal static bool PlayRemoteCastAnimation(object card)
        {
            if (AnimOff) return false;
            if (card == null) return false;
            if (!_animRefsOk) return false;

            int id = IdOf(card);
            try
            {
                bool ok = PlayReplayAnimation(card);
                if (ok)
                {
                    _remoteAnimOk++;
                    _playedId = id;
                    _playedAt = Now();
                }
                else
                {
                    _remoteAnimFail++;
                }
                return ok;
            }
            catch (Exception e)
            {
                _remoteAnimFail++;
                if (_animWarned < MaxLogs)
                {
                    _animWarned++;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][动画] 队友牌的施放动画没播出来（不致命，交回只重绘卡牌）：" +
                        e.GetType().Name + "：" + e.Message);
                }
                return false;
            }
        }

        /// <summary>本局播过多少次队友牌的动画（战斗结束时打一条，便于判断有没有生效）。</summary>
        internal static void LogRemoteAnimStats()
        {
            if (_remoteAnimOk == 0 && _remoteAnimFail == 0) return;
            DiceCoopPlugin.Log?.LogInfo("[Coop][动画] 队友出牌：播出手绘动作 " + _remoteAnimOk +
                                        " 次、播不出来 " + _remoteAnimFail + " 次");
            _remoteAnimOk = 0;
            _remoteAnimFail = 0;
        }

        /// <summary>牌的当前世界坐标 → 动画用的 `Vector2(x, 0)`（和原版 `(targetPosition.x, 0)` 同构）。</summary>
        private static UnityEngine.Vector2 CardPosition(object card)
        {
            try
            {
                var c = card as UnityEngine.Component;
                if (c != null && c.transform != null)
                {
                    var p = c.transform.position;
                    return new UnityEngine.Vector2(p.x, 0f);
                }
            }
            catch { }
            return UnityEngine.Vector2.zero;
        }

        /// <summary>
        /// 抽一条动画：优先用游戏自己的 `ShufflingExtension.Random&lt;T&gt;`（同一个 `rng`，
        /// 不打乱随机序列）；拿不到就退回 `UnityEngine.Random.Range`。
        /// </summary>
        private static object PickAnimationSo(IList raw, List<object> cand)
        {
            if (_shuffleRandom != null)
            {
                try
                {
                    var closed = _shuffleRandom.MakeGenericMethod(cand[0].GetType());
                    if (closed != null)
                    {
                        var got = closed.Invoke(null, new object[] { cand });
                        if (got != null) return got;
                    }
                }
                catch { /* 泛型实参不匹配之类，退回下面 */ }
            }
            try { return cand[UnityEngine.Random.Range(0, cand.Count)]; }
            catch { return cand[0]; }
        }

        // ══════════════════════════════════════════════════════════════════
        //  后备：GenPlayAnimationInfoByAnimationInfo 的前缀（默认关闭）
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// 【后备路径】重放牌的动画在这一步自己重建。
        ///
        /// 只有在主路径（`ShouldPlayCardAnimation`）没挂上、且 `DICE_COOP_ANIMREBUILD=1`
        /// 时才会真的接管；平时首行就 `return true` 把原版一行不碰地放回去。
        ///
        /// 为什么保留：主路径万一因为游戏版本变化挂不上，这里是唯一的演出来源。
        /// 为什么默认关：这条路上的 `object[] __args` + struct 返回值胶水在真机上抛过 NRE
        /// （栈顶只有 Harmony 的 wrapper），而它一抛就把出牌队列堵死 —— 用户最恨的就是这个。
        /// </summary>
        private static bool GenPrefix(object[] __args)
        {
            if (!GenRebuildEnabled) return true;
            if (AnimOff) return true;
            if (CastSync.DisplayOnly) return true;   // 只显示卡牌档：不碰 `GenPlayAnimationInfoByAnimationInfo`
            if (_shouldPlayOk) return true;   // 主路径已接管，这里整体让位
            try
            {
                bool replay;
                if (IdentityKnown) replay = _identityIsReplay;
                else replay = InReplayWindow();

                if (!replay)
                {
                    _localOriginal++;
                    return true;   // 本机自己的牌：原版一行不碰
                }

                if (!_animRefsOk || __args == null || __args.Length < 3) return true;

                object info = __args[0];
                if (info == null) return true;

                // ① 标准动画（和原版同源）
                IList raw = null;
                try { raw = _getStdSos.Invoke(info, null) as IList; } catch { raw = null; }
                if (raw == null || raw.Count == 0) return true;

                // ② 复制一层，过滤 null
                var cand = new List<object>(raw.Count);
                for (int i = 0; i < raw.Count; i++)
                {
                    object o = null;
                    try { o = raw[i]; } catch { o = null; }
                    if (o != null) cand.Add(o);
                }
                if (cand.Count == 0) return true;

                // ③ 抽一条
                object picked = PickAnimationSo(raw, cand);
                if (picked == null) return true;

                // ④ 位置：targeted 用调用方给的 pos，否则 Vector2.zero（与原版一致）
                bool targeted = false;
                try { targeted = (bool)_isTargetedField.GetValue(info); } catch { targeted = false; }

                object where = UnityEngine.Vector2.zero;
                if (targeted)
                {
                    var arg1 = __args[1];
                    where = arg1 is UnityEngine.Vector2 ? arg1 : (object)UnityEngine.Vector2.zero;
                }

                // ⑤ 槽位用调用方传进来的那个（原版这里是 "Player"）
                object slot = __args[2] ?? "Player";

                object playInfo;
                try { playInfo = _playInfoCtor.Invoke(new[] { picked, where, slot }); }
                catch (Exception e)
                {
                    Warn("构造 PlayAnimationInfo 失败：" + e.Message);
                    return true;
                }
                if (playInfo == null) return true;

                object mgr = AnimManagerInstance();
                if (mgr == null) { Warn("AnimationManager.Instance 拿不到"); return true; }

                try { _playByInfo.Invoke(mgr, new[] { playInfo }); }
                catch (Exception e)
                {
                    Warn("PlayAnimationByAnimationInfo 调用失败：" + e.Message);
                    return true;
                }

                _rebuilt++;
                if (_logs < MaxLogs)
                {
                    _logs++;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][动画] 重放牌：自建重建（第 " + _rebuilt + " 次）——「" + ObjectName(_identityCard) +
                        "」候选 " + cand.Count + " 个、选中「" + SoName(picked) + "」、slot=" + slot +
                        "、targeted=" + targeted);
                }
                return false;   // 跳过原方法；调用方随后用 default 再调一次 play，那边首行就 return
            }
            catch (Exception e)
            {
                Warn("自行重建重放动画失败，交回原版：" + e.GetType().Name + "：" + e.Message);
                return true;
            }
        }

        private static void Warn(string msg)
        {
            if (_animWarned >= MaxLogs) return;
            _animWarned++;
            DiceCoopPlugin.Log?.LogWarning("[Coop][动画] " + msg + "（第 " + _animWarned + " 次）");
        }

        // ══════════════════════════════════════════════════════════════════
        //  跳过：动画数据确实为空的重放牌
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// prefix：**只有**"本机重放造出来的牌"且"它的动画数据确实取不到"时，跳过整个反馈流程。
        ///
        /// 为什么要这么窄：`CardResolveAndCardFeedback` 里除了演出还有 `CardResolve()`（真正的结算）。
        /// 对动画数据正常的牌，我们不动它 —— 演出由 `ShouldPlayPrefix` 自己播。
        ///
        /// 注意副作用（已核实）：UniTask 的 async 壳是 `builder.Start(...)` 同步起跑的，
        /// 所以跳过壳 = **连 `CardResolve()` 一起跳过**。对重放牌这是可接受的：
        /// 客人端只是"看起来在结算"，伤害/状态以房主为准，跳过反而避免客户端二次结算。
        ///
        /// 返回 false = 跳过原方法（async 壳返回已完成的 UniTask，调用方照常往下走）。
        /// </summary>
        private static bool SkipFeedback(object __instance)
        {
            try
            {
                if (AnimOff) return true;                                 // 急停：原版一行不碰
                if (CastSync.DisplayOnly) return true;                     // 只显示卡牌档：连 SkipFeedback 都不该触发
                if (__instance == null) return true;
                if (!CastSync.IsReplayCard(__instance)) return true;      // 本机自己的牌：一行都不动

                // ★ 重放窗口的"尾巴"：async 壳返回后结算链还在跑，可能比幽灵牌本体活得久。
                //   只给**真的重放牌**开（上一行已把本机牌挡掉）。
                _replayFeedbackUntil = Now() + 10f;

                _identityCard = __instance;
                _identityIsReplay = true;
                _identityAt = Now();

                if (!CastSync.AnimDataEmpty(__instance)) return true;     // 有动画数据：照常走

                _skipped++;
                // ★ 必须让 CastSync 知道"这张牌的结算被整段跳过了"：
                //   跳过 = 一个数都没应用，房主端要改采出牌人上报的战果。
                CastSync.NoteResolutionSkipped(__instance);
                if (_logs < MaxLogs)
                {
                    _logs++;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][兜底] 这张重放牌的动画数据是空的（第 " + _skipped +
                        " 次）—— 跳过 CardResolveAndCardFeedback（这一段结算也一并跳过，房主端会改采上报的战果）");
                }
                return false;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][兜底] prefix 判断失败，放行：" + e.Message);
                return true;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  finalizer 兜底
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Harmony finalizer。返回 null = 当作正常返回。
        ///
        /// 只声明 `Exception __exception` 是**故意的**：多声明参数（`__originalMethod`、原方法参数、
        /// `ref __result`）都会让 HarmonyX 找不到合适的方法而 `TargetParameterCountException`。
        ///
        /// 闸门：身份已知 → **只按牌身份判**（本机自己的牌原样抛出，原版行为一行不干预；
        /// 重放牌吞掉）。身份未知 → 走互斥后的时间窗口。
        ///
        /// 只给 `Command.*` 的结算命令用（见 <see cref="CatchAnim"/> 上面的说明）。
        /// </summary>
        private static Exception Catch(Exception __exception)
        {
            if (__exception == null) return null;

            bool replay;
            try
            {
                if (IdentityKnown) replay = _identityIsReplay;
                else replay = InReplayWindow() || CastSync.Replaying;
            }
            catch { replay = false; }

            if (!replay) return __exception;      // 原版行为不变

            _swallowed++;
            if (_logs < MaxLogs)
            {
                _logs++;
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][动画] 兜底吞掉一次重放结算链异常（第 " + _swallowed + " 次）：" +
                    __exception.GetType().Name + "：" + __exception.Message);
                var st = __exception.StackTrace;
                if (!string.IsNullOrEmpty(st))
                {
                    var lines = st.Split('\n');
                    int n = Math.Min(lines.Length, 6);
                    for (int i = 0; i < n; i++)
                        DiceCoopPlugin.Log?.LogWarning("[Coop][动画]   " + lines[i].Trim());
                }
            }
            return null;
        }

        /// <summary>
        /// 【演出专用 finalizer】挂在**纯演出**的方法上（`GenPlayAnimationInfoByAnimationInfo`、
        /// `PlayAnimationByAnimationInfo`、`PlayAnimation`、`GetStandard/ExtraAnimationSos`、
        /// 以及 `CardBase.CardResolveAndCardFeedback` 的状态机），**一律吞掉、不看牌身份**。
        ///
        /// 为什么必须无条件吞（2026-10-21 20:0x 的决定，依据两份崩溃转储）：
        ///   · 崩溃栈是 `CardResolveAndCardFeedback → GenPlayAnimationInfoByAnimationInfo
        ///     → ShufflingExtension.Random&lt;T&gt; → Array+InternalEnumerator.get_Current`，
        ///     抛的是 `InvalidOperationException: Enumeration already finished`。
        ///     它发生在**施放动画**这一段里，跟这张牌打出去有没有生效毫无关系。
        ///   · 但这一段的异常会顺着 `async UniTask` 逃到 Unity 的同步上下文
        ///     （`AsyncMethodBuilderCore.ThrowAsync → ExecuteNewCommand`），
        ///     一边把进程带走，一边把命令队列留在"忙"上 —— 用户看到的就是"打一张牌就崩"。
        ///   · 旧版这里按"是不是重放牌"决定吞不吞：本机自己的牌原样往外抛，
        ///     于是**本机打牌一样会崩**。演出失败就该只是"这次没动画"。
        ///
        /// 急停开关：`DICE_COOP_ANIMSWALLOW=0` → 恢复成只吞重放牌（对照实验用）。
        /// </summary>
        private static Exception CatchAnim(Exception __exception)
        {
            if (__exception == null) return null;
            if (AnimSwallowOff) return __exception;

            _swallowed++;
            if (_logs < MaxLogs)
            {
                _logs++;
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][动画] 吞掉一次结算链演出异常（第 " + _swallowed + " 次，牌照样打出去）：" +
                    __exception.GetType().Name + "：" + __exception.Message);
                var st = __exception.StackTrace;
                if (!string.IsNullOrEmpty(st))
                {
                    var lines = st.Split('\n');
                    int n = Math.Min(lines.Length, 8);
                    for (int i = 0; i < n; i++)
                        DiceCoopPlugin.Log?.LogWarning("[Coop][动画]   " + lines[i].Trim());
                }
            }
            return null;
        }

        /// <summary>`DICE_COOP_ANIMSWALLOW=0` → 演出异常不再无条件吞（排查用，线上别设）。</summary>
        private static readonly bool AnimSwallowOff =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_ANIMSWALLOW"), "0",
                          StringComparison.Ordinal);

        // ══════════════════════════════════════════════════════════════════
        //  杂项
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// 重放窗口：`CastSync` 真的有一张幽灵牌在结算中，或者本次重放反馈的 10 秒尾巴还没过。
        /// 只看"有没有幽灵牌在飞"和那条尾巴，**不靠任何计时窗口猜**。
        /// </summary>
        private static bool InReplayWindow()
        {
            try
            {
                if (CastSync.ReplayInFlight) return true;
                return Now() < _replayFeedbackUntil;
            }
            catch { return false; }
        }

        private static int IdOf(object o)
        {
            try
            {
                var uo = o as UnityEngine.Object;
                return uo != null ? uo.GetInstanceID() : 0;
            }
            catch { return 0; }
        }

        /// <summary>牌身份的展示名（只用于日志；拿不到就退回问号，绝不抛）。</summary>
        private static string ObjectName(object card)
        {
            try
            {
                var o = card as UnityEngine.Object;
                if (o != null && !string.IsNullOrEmpty(o.name)) return o.name;
            }
            catch { }
            return "?";
        }

        private static string SoName(object so)
        {
            try { var o = so as UnityEngine.Object; return o != null ? o.name : "?"; }
            catch { return "?"; }
        }

        /// <summary>统计（战斗结束/会话结束各打一条，便于判断是偶发还是每张牌都会抛）。</summary>
        internal static void LogStats()
        {
            if (_swallowed == 0 && _skipped == 0 && _rebuilt == 0 && _localOriginal == 0) return;
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][动画] 本局：本机出牌走原版 " + _localOriginal + " 次、" +
                "重放牌播动画 " + _rebuilt + " 次、" +
                "吞掉重放结算链异常 " + _swallowed + " 次、" +
                "跳过无动画牌的反馈流程 " + _skipped + " 次" +
                "；主路径 ShouldPlayCardAnimation=" + (_shouldPlayOk ? "已生效" : "未生效") +
                "、后备自建前缀=" + (_genPrefixOk ? "已挂上" : "未挂上") +
                "、跳过前缀=" + (_prefixOk ? "已生效" : "未生效") +
                "、finalizer=" + (FinalizerPatched ? "已生效" : "未生效"));
            _swallowed = 0;
            _skipped = 0;
            _rebuilt = 0;
            _localOriginal = 0;
            _localLogged = 0;
            _logs = 0;
            _animWarned = 0;
            _identityCard = null;
            _identityIsReplay = false;
            _identityAt = 0f;
            _playedId = 0;
            _playedAt = 0f;
        }
    }
}
