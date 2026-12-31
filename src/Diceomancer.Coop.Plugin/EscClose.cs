// ESC 关房间界面（用户 m00681）。
//
// 现象：房间界面开着的时候按 ESC，界面不动，反而把游戏自己的暂停菜单（退出菜单栏）叫了出来。
//
// 根因（IL 取证，`py -3 tools/ildump.py build/tmp/Assembly-CSharp.dll UI.PauseMenu Update`）：
//   UI.PauseMenu::Update
//     IL_0001  ldc.i4.s 27                      // KeyCode.Escape
//     IL_0003  call     Input::GetKeyDown
//     ...      if (!isPauseMenuShowing) { ShowPauseMenu(); return; }
//     IL_0019  ldc.i4.s 27
//     IL_001B  call     Input::GetKeyDown
//     ...      if (isPauseMenuShowing) { Resume(); }
// 全程序集里读 ESC(27) 的只有这一个方法（`tools/_find_escape.py` 扫出来的 90 个输入调用点中
// 只有这两处 ldc.i4.s=27）。它完全不看我们的界面开没开。
//
// 做法：给 Update 挂 prefix。房间界面开着 + 这一帧正好按下 ESC → 我们自己收界面，
// 然后 return false 把原方法整个跳过（这一下就不会弹暂停菜单）。
// 界面收掉之后再按 ESC：LobbyUI.Visible 为 false，直接放行 → 恢复原生行为（弹暂停菜单）。
//
// 为什么是 Hide() 不是 HideDeferred()：HideDeferred 是给「鼠标点击」用的
// （pointer-up 会漏到底下菜单项上，见 LobbyUI.HideDeferred 注释）。键盘没有抬起穿透的问题，
// 当场收更跟手。
using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    internal static class EscClose
    {
        private static bool _installed;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                var t = asm == null ? null : asm.GetType("UI.PauseMenu", false);
                var m = t == null ? null : t.GetMethod("Update",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, Type.EmptyTypes, null);
                if (m == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 找不到 UI.PauseMenu.Update()，ESC 关不掉房间界面");
                    return;
                }
                var pre = new HarmonyMethod(typeof(EscClose).GetMethod(nameof(BeforeUpdate),
                    BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(m, prefix: pre);
                DiceCoopPlugin.Log?.LogInfo("[Coop][房间] ✔ ESC 关界面 已挂（UI.PauseMenu.Update prefix）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] ESC 关界面装不上：" + e.GetType().Name + " " + e.Message);
            }
        }

        /// <summary>返回 false = 跳过 PauseMenu.Update 原方法（这一下 ESC 被我们吃掉）。</summary>
        private static bool BeforeUpdate()
        {
            try
            {
                if (!LobbyUI.Visible) return true;
                if (!Input.GetKeyDown(KeyCode.Escape)) return true;

                DiceCoopPlugin.Log?.LogInfo("[Coop][房间] ESC → 收起房间界面（这一下不弹暂停菜单）");
                LobbyUI.Hide();
                return false;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] ESC 处理出错（放行给游戏）：" + e.Message);
                return true;
            }
        }
    }
}
