using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 把「联机游戏」这一项的**调用路径导开**。
    ///
    /// 拦截点：`UI.Buttons.MainMenuButton::OnClick()` —— 原生实现是
    /// `if (!interactable) return; selectOptionDeco.DOKill(false); onClick.Invoke(); PlaySFXOnce("UIButtonClick");`
    ///
    /// 我们的克隆体如果按原生路径走 `onClick.Invoke()`，就会执行模板原来的回调
    /// （`StartPrologueButtonClicked` → 「确定要放弃当前游戏，从序章开始吗？」）。
    /// 而 `MainMenu` 又会按索引把监听重新绑回去，所以清监听列表治不干净。
    ///
    /// 这里在入口按**物体名**短路：是我们的那一项就换成打开联机房间，其余原生表现照旧
    /// （悬停动画、选中菱形、音效都在 `OnPointerEnter`/`Select` 里，不受影响）。
    /// </summary>
    internal static class MenuClickRedirect
    {
        private static bool _failed;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var btnType = FindType("UI.Buttons.MainMenuButton");
                if (btnType == null || harmony == null) { _failed = true; return; }

                var target = btnType.GetMethod("OnClick",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (target == null) { _failed = true; return; }

                harmony.Patch(target, prefix: new HarmonyMethod(typeof(MenuClickRedirect)
                    .GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static)));

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 主菜单点击导向：已挂 MainMenuButton.OnClick（「联机游戏」走我们自己的回调）");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 主菜单点击导向没装上：" + e.Message);
            }
        }

        /// <summary>返回 false = 不执行原生 OnClick。</summary>
        public static bool Prefix(object __instance)
        {
            try
            {
                if (_failed || __instance == null) return true;

                var comp = __instance as Component;
                if (comp == null) return true;

                var mine = MainMenuCoopEntry.CloneObject;
                if (mine == null) return true;

                // 只认我们这一份（名字相同即可，物体引用在菜单重建后可能变）
                bool isMine = comp.gameObject.name == MainMenuCoopEntry.CloneName ||
                              comp.gameObject == mine;

                // 不是我们这份、但指针就压在我们那几个字上 → 也当是点了我们。
                // 为什么需要这条：主菜单每一项的点击矩形比字大得多，上下相邻的矩形互相
                // 盖住一大半，Unity 射线只会给出"层级靠上的那个"。实测点「联机游戏」会
                // 落到「继续」上直接把存档读进去。所以以"字的位置"为准，而不是矩形。
                if (!isMine)
                {
                    if (!PointerOnOurLabel(out int dy)) return true;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][菜单] 点到了相邻项（" + comp.gameObject.name + "），但指针离「联机游戏」只有 " + dy + "px，按点我们处理");
                }

                MainMenuCoopEntry.OnCoopClicked();
                return false;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 指针是不是压在我们「联机游戏」那几个字上（±26px 竖直、±160px 水平）。
        /// 用字的位置而不是矩形：菜单项的矩形远比字高，相邻项互相重叠，矩形判不准。
        /// </summary>
        private static bool PointerOnOurLabel(out int dy)
        {
            dy = 9999;
            try
            {
                var tr = MainMenuCoopEntry.CloneLabelTransform;
                if (tr == null || !tr.gameObject.activeInHierarchy) return false;

                var canvas = tr.GetComponentInParent<Canvas>();
                Camera cam = null;
                if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                    cam = canvas.worldCamera;

                Vector2 sp = RectTransformUtility.WorldToScreenPoint(cam, tr.position);
                Vector2 mp = Input.mousePosition;
                dy = (int)Mathf.Abs(sp.y - mp.y);
                float dx = Mathf.Abs(sp.x - mp.x);
                return dy <= 26 && dx <= 160;
            }
            catch { return false; }
        }

        private static Type FindType(string name)
        {
            foreach (var t in StaticReferences.GameAssembly().GetTypes())
                if (t.Name == name || t.FullName == name) return t;
            return null;
        }
    }
}
