using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **让"场景淡入淡出"这条命令永远立刻返回**（过场动画卡死 → 整条命令队列停摆的根）。
    ///
    /// ── 实证 ────────────────────────────────────────────────────────
    /// 进商店时队列会同时挂着三条命令：
    /// `CommandTransitToSpecificScene` / `CommandSceneTransitAnimation` / `CommandWorldPhase`。
    /// 前两条的 IL 都看过了：
    ///   · `CommandTransitToSpecificScene.Execute()` 只 `await UniTask.NextFrame()` 一帧 —— 不会挂；
    ///   · `CommandSceneTransitAnimation.Execute()` 里有**唯一的真 await**：
    ///     <code>
    ///     if (LevelLoader.Instance.GetTransitState() == _targetState) return;   // ← 早退分支
    ///     case 0: await LevelLoader.Instance.EndTransitionTask();   break;     // 淡入
    ///     case 2: await LevelLoader.Instance.StartTransitionTask(); break;     // 淡出
    ///     </code>
    /// 那两个 UniTask 不回来，队首就永远不返回 —— 主机表现为"命令队列忙 20 秒+"，
    /// 客机表现为主线程卡死在解队（然后 Unity 写崩溃转储）。
    ///
    /// ── 修法 ────────────────────────────────────────────────────────
    /// 淡入淡出是**纯表现**，卡住它没有任何理由能拖垮整局。所以：
    ///   · 在 `CommandSceneTransitAnimation.Execute` 的 prefix 里记下这条命令的 `_targetState`；
    ///   · 在 `LevelLoader.GetTransitState()` 的 prefix 里，把返回值**冒充**成那个 targetState；
    ///   · 于是 `Execute` 第一句就命中早退分支 → 立刻返回 → 队列永不再被它拖住。
    ///
    /// 只冒充**一帧内**（`WindowSeconds`）的那一条，其它时间 `GetTransitState` 原样返回，
    /// 不影响游戏别处对过场状态的判断。补的是 `int` 返回值，Harmony 最安全的形态。
    ///
    /// 代价：进/出商店、战斗不再有黑屏淡入淡出（瞬间切换）。觉得突兀可以用
    /// `DICE_COOP_SKIPFADE=0` 关掉这个接管，回到原版过场（但要接受它可能卡住）。
    /// </summary>
    internal static class TransitFadeSkip
    {
        private static readonly bool Disabled =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_SKIPFADE"), "0", StringComparison.Ordinal);

        private static bool _installed;
        private static bool _failed;
        private static int _skipped;

        /// <summary>正在执行的过场命令想要的目标状态（-1 = 没有）。</summary>
        private static int _wanted = -1;
        private static float _wantedAt = -1f;
        private const float WindowSeconds = 1.0f;

        private static FieldInfo _targetStateField;

        internal static void Install(Harmony harmony)
        {
            if (_installed || _failed) return;
            if (Disabled)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop][过场] DICE_COOP_SKIPFADE=0 → 不过场接管（原版淡入淡出）");
                return;
            }

            _installed = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                var transit = asm?.GetType("Command.CommandSceneTransitAnimation");
                var loader = asm?.GetType("UI.LevelLoader");
                if (transit == null || loader == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][过场] 找不到 CommandSceneTransitAnimation / LevelLoader");
                    return;
                }

                _targetStateField = transit.GetField("_targetState",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                // ★★ 关键：`Execute()` 是 `async UniTask` 外壳，真正的 await 在 `<Execute>d__N::MoveNext` 里。
                //   我们**不执行** `Execute()`：prefix 返回 false ⇒ Harmony 让整个方法直接返回
                //   **返回类型的默认值**（`default(UniTask)`）—— 在 UniTask 里"没有 source 的默认值"
                //   就是**已完成**的任务。于是外面 await 它立刻拿到结果，命令瞬间完成，队列永不被拖住。
                //
                //   为什么不走 `GetTransitState()` 冒充（第一版做法）：它返回的是
                //   `20 00 11 94 a0` = **枚举结构体**，不是 `int`，prefix 的 `ref int` 装不上
                //   （客机日志里那条 `GetTransitState 不是无参 int，没接管` 就是这个）。
                var exec = transit.GetMethod("Execute",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, Type.EmptyTypes, null);
                var skip = typeof(TransitFadeSkip).GetMethod(nameof(SkipExecute),
                    BindingFlags.Static | BindingFlags.NonPublic);
                if (exec != null && skip != null)
                {
                    harmony.Patch(exec, prefix: new HarmonyMethod(skip));
                    DiceCoopPlugin.Log?.LogInfo("[Coop][过场] ✔ 已接管：" + transit.Name +
                                                ".Execute() 直接返回「已完成」，不再 await 淡入淡出");
                }
                else
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][过场] ✘ 没找到 " + transit.Name + ".Execute()，过场仍可能卡住");
                }
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][过场] 接管失败：" + e.Message);
            }
        }

        /// <summary>
        /// `CommandSceneTransitAnimation.Execute()` 的 prefix：**不执行**，直接返回。
        /// 返回值是 `default(UniTask)`（= 已完成），所以调用方 await 一下就拿结果。
        /// </summary>
        private static bool SkipExecute(object __instance)
        {
            try
            {
                int target = -1;
                if (_targetStateField != null && __instance != null)
                    target = Convert.ToInt32(_targetStateField.GetValue(__instance));

                _skipped++;
                if (_skipped <= 8)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][过场] 跳过过场动画（目标状态=" + target +
                                                "，第 " + _skipped + " 次）—— 队列不会在这里停住");
                }
            }
            catch { }
            return false;   // 不执行原方法 ⇒ 返回 default(UniTask) = 已完成
        }
    }
}
