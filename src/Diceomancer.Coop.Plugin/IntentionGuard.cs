using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 敌人意图的「预估伤害」提示框守卫。
    ///
    /// ── 用户手测崩溃（最高优先级）─────────────────────────────────
    /// 一方点「结束回合」就弹：
    /// <code>
    /// NullReferenceException
    ///   Combat.Enemy.EnemyIntention.EnemyIntentionAttack.HideEstimatedDamage ()
    ///   Combat.Enemy.EnemyIntention.EnemyIntentionAttack.CommandClearRefresh ()
    ///   Utilities.GameManager.DispatchRefreshEvents (System.Action, Int32)
    ///   Utilities.GameManager.CommandCleanTick ()
    ///   Command.PlayerCommandHandler.AllCommandAndSubCommandCleaned ()
    ///   Command.PlayerCommandHandler.CommandFinished ()
    ///   Command.PlayerCommandHandler.ExecuteNewCommand ()
    /// </code>
    ///
    /// ── IL 实据（`randscan --il Combat.Enemy.EnemyIntention.EnemyIntentionAttack`）──
    /// `HideEstimatedDamage` (86B)：
    ///   `ldfld EnemyIntentionBase::intentionVisualLinker`
    ///   → `ldfld IntentionVisualLinker::combatEstDamagePreviewUI`
    ///   → `DOKill` → `DOScale` → `newobj TweenCallback(...)`
    ///   **一个 null 检查都没有。**
    /// `ShowEstimatedDamage` (110B) 一上来就是同样的两句 `ldfld`，再
    ///   `combatEstDamagePreviewUI.ShowDamagePreview(...)` + `selfRectTransform.anchoredPosition`。
    /// `CommandClearRefresh` (91B)：`target` → `HideEstimatedDamage()` →
    ///   `GetNonAdjustedDamagePackage` → `GetOwnerCharacter` →
    ///   `DamagePreviewManager.GetDamagePreviewByPackageOnAttackerAndDefender(...)` →
    ///   `AdjustedDamagePreview.MaxDamage/MinDamage` → `GetDamagePreviewWithoutAdjust` →
    ///   `EqualTo` → `HideEstimatedDamage()` / `ShowEstimatedDamage()`。
    ///
    /// 结论：**炸点是 `intentionVisualLinker` 或它的 `combatEstDamagePreviewUI`
    /// 变成了 null / Unity 假 null**（意图的视觉对象已经被销毁，
    /// 但 `RefreshTick` 里还挂着一条针对它的 `CommandClearRefresh` 回调）。
    /// 我们不重建意图对象（<see cref="IntentionSync"/> 只是把同伴选中的**候选意图对象**
    /// 从本地候选表里取出来、走同一个 `PickedAIntention` 入口），所以能做的、
    /// 也是唯一安全的做法：**这两个方法在前置条件不成立时直接跳过，不要抛**。
    ///
    /// ── 根因（后续补的 IL 实证）───────────────────────────────────
    /// 谁把这些字段弄成"假 null"的：**我们自己**。`CharacterEnemy::RemoveIntention` 的 IL
    /// 只有 `enemyIntentions.Remove(arg1); ret`，而 `EnemySync.ClearIntentions` 走的就是它 +
    /// 自己 `Destroy`，于是跳过了游戏唯一的完整收尾 `IntentionRemove`（解绑
    /// `CommandCleanTickEvent` / `OnStartChooseAndChangeNumber` / trigger target）。
    /// 真正修根因的是 <see cref="IntentRefreshLeak"/>：销毁前同步解绑 + 每 0.5 秒扫残留委托。
    /// 本文件只是最后一道兜底，并且已经把范围收窄成"意图对象已销毁，或联机会话在跑"——
    /// 原版单人局里的正常意图一条都不会被拦。
    /// </summary>
    internal static class IntentionGuard
    {
        private static bool _installed;
        private static Type _attack;        // EnemyIntentionAttack
        private static FieldInfo _linkerF;  // EnemyIntentionBase.intentionVisualLinker
        private static FieldInfo _previewF; // IntentionVisualLinker::combatEstDamagePreviewUI

        private static int _skipped;
        private static float _lastLogAt = -100f;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return;

                _attack = asm.GetType("Combat.Enemy.EnemyIntention.EnemyIntentionAttack");
                var baseT = asm.GetType("Combat.Enemy.EnemyIntention.EnemyIntentionBase");
                var linkT = asm.GetType("Combat.Enemy.EnemyIntention.IntentionVisualLinker");
                if (_attack == null || baseT == null || linkT == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][意图] 找不到 EnemyIntentionAttack/Base/Linker，预估伤害守卫关闭");
                    return;
                }

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _linkerF = baseT.GetField("intentionVisualLinker", Any);
                _previewF = linkT.GetField("combatEstDamagePreviewUI", Any);

                var prefix = new HarmonyMethod(typeof(IntentionGuard)
                    .GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic));

                int patched = 0;
                foreach (var name in new[] { "HideEstimatedDamage", "ShowEstimatedDamage", "CommandClearRefresh" })
                {
                    var m = _attack.GetMethod(name, Any);
                    if (m == null) continue;
                    harmony.Patch(m, prefix: prefix);
                    patched++;
                }

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][意图] ✔ 已装预估伤害守卫：" + patched + "/3 个方法（" +
                    "HideEstimatedDamage / ShowEstimatedDamage / CommandClearRefresh），" +
                    "视觉对象失效时跳过而不是抛 NRE" +
                    "（字段 " + (_linkerF != null ? "√" : "×") + "/" + (_previewF != null ? "√" : "×") + "）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][意图] 守卫装不上：" + e.Message);
            }
        }

        /// <summary>返回 false = 跳过原方法。</summary>
        private static bool Prefix(object __instance, MethodBase __originalMethod)
        {
            // 总开关（`DICEOMANCER_COOP_INTENT_GUARD=0` 关）。真正的根因修复在
            // <see cref="IntentRefreshLeak"/>：销毁意图前把 refresh 委托解绑干净、并周期扫残留。
            // 这里只是**最后一道兜底**，防止摘不干净的窗口期里异常抛到 DispatchRefreshEvents。
            if (!IntentRefreshLeak.Enabled) return true;

            if (__instance == null) return false;

            // ── 把范围收窄到"本 mod 制造的异常路径" ──────────────────────
            // 原版正常战斗里，意图活着 → 下面两条都不成立 → 一律放行（绝不改变原版行为）。
            // ① 意图自己已经是 Unity 假 null：只可能是我们 Destroy 过（或被我们摘掉后
            //    Initialize 的续体又把它挂回了 refresh 队列）；
            // ② 联机会话正在跑：意图重建/销毁只发生在联机同步里。
            bool instanceDead = !Alive(__instance);
            if (!instanceDead && CoopHooks.Current == null)
            {
                return true;
            }

            // CommandClearRefresh 只看视觉对象在不在：视觉没了就整段跳过（原方法后半段
            // 还会 ShowEstimatedDamage，一样会炸）。
            try
            {
                if (_linkerF == null)
                {
                    return true;   // 拿不到字段就别乱拦
                }

                object linker = _linkerF.GetValue(__instance);
                if (!Alive(linker))
                {
                    Skip(__originalMethod, instanceDead ? "意图对象已销毁" : "intentionVisualLinker 为空");
                    return false;
                }

                if (_previewF != null)
                {
                    object preview = _previewF.GetValue(linker);
                    if (!Alive(preview))
                    {
                        Skip(__originalMethod, instanceDead ? "意图对象已销毁（预览 UI 也失效）" : "combatEstDamagePreviewUI 为空");
                        return false;
                    }
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][意图] 守卫读字段失败，放行：" + e.Message);
            }

            return true;
        }

        private static bool Alive(object o)
        {
            if (o == null) return false;
            // **Unity 假 null 的坑**：`as UnityEngine.Object` 是纯引用转换，对象被 Destroy 之后
            // 这里仍然拿得到非 null 的引用；真正判生死的是 Unity 重载过的 `==`。
            // 所以必须直接 `return uo == null 的取反`，不能先 `if (uo != null)` 再判断
            // ——那样已销毁的对象会被第一个比较判成 false，直接掉到 `return true`。
            if (o is UnityEngine.Object uo) return uo != null;
            return true;
        }

        private static void Skip(MethodBase m, string why)
        {
            _skipped++;
            if (CoopClock.Seconds - _lastLogAt < 6f) return;
            _lastLogAt = (float)CoopClock.Seconds;
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][意图] 跳过 " + (m?.Name ?? "预估伤害刷新") + "（" + why +
                "）—— 累计 " + _skipped + " 次，已避免一次 NullReferenceException");
        }
    }
}
