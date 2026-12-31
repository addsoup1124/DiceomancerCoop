using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 主菜单「联机游戏」这一项的**交互诊断**：把悬浮/点击/选中/取消选中的每一次回调都记一行。
    ///
    /// 为什么要它：用户报"悬浮交互反馈失效"，但代码里 `MainMenuButton` 是留着的，
    /// 理论上 `OnPointerEnter → Select()` 该照常跑。光看截图分不清是"事件没进来"
    /// 还是"事件进来了但视觉没变"，所以两侧都记：
    ///   · 事件层：`OnPointerEnter` / `OnPointerExit` / `OnPointerClick` 有没有被调用
    ///   · 表现层：`Select` / `Deselect` 有没有跑、`text.color` 和 `selectOptionDeco.localScale` 变成了什么
    ///
    /// 只在环境变量 `DICE_COOP_MENU=1` 时安装，正常游玩不挂。
    /// </summary>
    internal static class MenuProbe
    {
        private static bool _done;
        private static Type _btnType;
        private static FieldInfo _decoField;
        private static FieldInfo _textField;

        internal static bool Enabled =>
            Environment.GetEnvironmentVariable("DICE_COOP_MENU") == "1";

        internal static void Install(Harmony harmony)
        {
            if (!Enabled || _done || harmony == null) return;
            _done = true;
            try
            {
                _btnType = StaticReferences.GameAssembly()?.GetType("UI.Buttons.MainMenuButton");
                if (_btnType == null) return;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _decoField = _btnType.GetField("selectOptionDeco", Any);
                _textField = _btnType.GetField("text", Any);

                int n = 0;
                foreach (var name in new[] { "OnPointerEnter", "OnPointerExit", "OnPointerClick", "Select", "Deselect" })
                {
                    var m = _btnType.GetMethod(name, Any);
                    if (m == null) continue;
                    try
                    {
                        harmony.Patch(m, postfix: new HarmonyMethod(typeof(MenuProbe)
                            .GetMethod(nameof(After), BindingFlags.Public | BindingFlags.Static)));
                        n++;
                    }
                    catch { }
                }
                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单探针] 已挂 " + n + " 个回调");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][菜单探针] 装不上：" + e.Message);
            }
        }

        /// <summary>所有被挂的回调都走这里；只关心我们自己那一项。</summary>
        public static void After(object __instance, MethodBase __originalMethod)
        {
            try
            {
                var comp = __instance as Component;
                if (comp == null || comp.gameObject.name != "CoopLobbyButton") return;

                var text = _textField?.GetValue(comp) as TMPro.TMP_Text;
                var deco = _decoField?.GetValue(comp) as Transform;

                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单探针] " + __originalMethod.Name +
                    " → 文字色=" + (text != null ? text.color.ToString() : "无") +
                    " 菱形=" + (deco != null ? deco.localScale.x.ToString("0.00") : "无") +
                    " 交互=" + (comp.GetComponent<UnityEngine.UI.Selectable>() != null));
            }
            catch { }
        }

        /// <summary>
        /// 不走鼠标地验证一遍表现层：直接把 `Select()` 调到我们自己那一项上，
        /// 看文字和金色菱形有没有真的变化（0.6 → 1、normalColor → selectColor）。
        /// </summary>
        internal static void SelfTest()
        {
            try
            {
                if (_btnType == null) return;
                foreach (var b in UnityEngine.Object.FindObjectsOfType(_btnType))
                {
                    var comp = b as Component;
                    if (comp == null || comp.gameObject.name != "CoopLobbyButton") continue;

                    var text = _textField?.GetValue(comp) as TMPro.TMP_Text;
                    var deco = _decoField?.GetValue(comp) as Transform;

                    string before = (text != null ? text.color.ToString() : "无") + " / " +
                                    (deco != null ? deco.localScale.x.ToString("0.00") : "无");

                    var sel = _btnType.GetMethod("Select", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    sel?.Invoke(comp, null);

                    string after = (text != null ? text.color.ToString() : "无") + " / " +
                                   (deco != null ? deco.localScale.x.ToString("0.00") : "无");

                    DiceCoopPlugin.Log?.LogInfo("[Coop][菜单探针] 直接调 Select()：调用前 " + before + " → 调用后 " + after);
                    return;
                }
                DiceCoopPlugin.Log?.LogWarning("[Coop][菜单探针] 场上没有 CoopLobbyButton");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][菜单探针] 自测失败：" + e.Message);
            }
        }
    }
}
