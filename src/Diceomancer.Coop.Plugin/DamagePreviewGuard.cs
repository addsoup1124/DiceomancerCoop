using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 拦住"全员倒下、战斗被拆掉之后，鼠标还压在怪身上"的那一下空引用。
    ///
    /// 用户 m04918 的堆栈（原文）：
    /// <code>
    /// NullReferenceException Combat.CombatEstDamagePreviewUI.HideDamagePreview ()
    ///   ← Combat.Enemy.CharacterEnemy.RefreshDamageTakenPreview ()
    ///   ← Combat.Enemy.CharacterEnemy.RefreshTickCalled ()
    ///   ← Utilities.GameManager.DispatchRefreshEvents (Action, Int32)
    ///   ← Utilities.GameManager.RefreshTick (Boolean)
    ///   ← Combat.ManaConverter.CancelConvert ()
    ///   ← Combat.ManaConverter.OnMouseExit ()
    /// </code>
    ///
    /// 成因：倒下收尾时我们先 `EnemyManager.CleanAllEnemies()` 把怪连同它的预览 UI 一起销毁，
    /// 而鼠标还停在原来那个位置；下一次 `OnMouseExit` 走到
    /// `RefreshTick → RefreshTickCalled → RefreshDamageTakenPreview → HideDamagePreview`
    /// 时，实例上的 `bgTransform`（IL：`ldfld bgTransform` → `callvirt get_gameObject`）
    /// 已经是"被销毁的 UnityEngine.Object"（C# 层不是 null，Unity 的 `==` 才是）⇒ 空引用。
    ///
    /// 这不是玩法逻辑，纯粹是"预览框要不要画"的显示路径 ⇒ 直接跳过即可，不需要修别的。
    /// </summary>
    internal static class DamagePreviewGuard
    {
        private static Type _type;
        private static FieldInfo _bg;
        private static bool _logged;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                _type = asm.GetType("Combat.CombatEstDamagePreviewUI");
                if (_type == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][伤害预览] 没找到 CombatEstDamagePreviewUI，跳过守卫");
                    return;
                }

                _bg = _type.GetField("bgTransform",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                var prefix = new HarmonyMethod(typeof(DamagePreviewGuard).GetMethod(
                    nameof(Guard), BindingFlags.Static | BindingFlags.NonPublic));

                int ok = 0;
                foreach (var name in new[] { "ShowDamagePreview", "HideDamagePreview" })
                {
                    var m = _type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (m == null) continue;
                    try { harmony.Patch(m, prefix: prefix); ok++; }
                    catch (Exception ex)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][伤害预览] 挂钩 " + name + " 失败：" + ex.Message);
                    }
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][伤害预览] ✔ 已接管 " + ok + " 个入口（怪被清掉后鼠标离开不再空引用）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][伤害预览] 安装失败：" + ex.Message);
            }
        }

        /// <summary>返回 false = 跳过这次显示/隐藏（预览框的锚点已经被销毁了）。</summary>
        private static bool Guard(object __instance)
        {
            return Safe(__instance);
        }

        private static bool Safe(object instance)
        {
            try
            {
                if (instance == null) return false;
                if (_bg == null) return true;

                var v = _bg.GetValue(instance) as UnityEngine.Object;
                if (v != null) return true;      // Unity 的 == 会把"已销毁对象"判成 null

                if (!_logged)
                {
                    _logged = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][伤害预览] 预览框锚点已被销毁，跳过绘制（全员倒下/怪被清空时会出现一次）");
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
