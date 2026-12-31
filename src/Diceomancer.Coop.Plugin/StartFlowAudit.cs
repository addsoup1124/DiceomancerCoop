// -*- coding: utf-8 -*-
// 开局审计：把"谁把玩家推进职业选择"钉死成日志，不猜。
using System;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    internal static class StartFlowAudit
    {
        private static int _budget = 40;

        internal static void Install(Harmony harmony)
        {
            if (harmony == null) return;
            bool any = false;

            // ① 主菜单开新局的两条路
            any |= Hook(harmony, "MainMenu", "Play");
            any |= Hook(harmony, "MainMenu", "PlayNewGame");
            any |= Hook(harmony, "MainMenu", "StartNewGameButtonClicked");
            any |= Hook(harmony, "MainMenu", "ContinueGame");
            // ② 场景加载
            any |= Hook(harmony, "UI.LevelLoader", "LoadMainScene");
            any |= Hook(harmony, "UI.LevelLoader", "LoadMainSceneByContinue");
            // ③ 职业选择面板 / 准备房间子游戏
            any |= Hook(harmony, "UI.StartNewGamePanel", "ShowPanel");
            any |= Hook(harmony, "SmallGame.SmallGameMainMenu", "EnterSubGame");

            DiceCoopPlugin.Log?.LogInfo("[Coop][审计] 开局审计挂点 " + (any ? "已装上" : "一个都没挂上"));
        }

        private static bool Hook(Harmony harmony, string typeName, string method)
        {
            try
            {
                Type t = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    t = asm.GetType(typeName, false);
                    if (t != null) break;
                }
                if (t == null) return false;
                var m = t.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic
                    | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (m == null) return false;
                var prefix = new HarmonyMethod(typeof(StartFlowAudit)
                    .GetMethod(nameof(Log), BindingFlags.NonPublic | BindingFlags.Static));
                harmony.Patch(m, prefix: prefix);
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][审计] 挂 " + typeName + "." + method + " 失败：" + ex.Message);
                return false;
            }
        }

        private static void Log(MethodBase __originalMethod)
        {
            if (_budget-- <= 0) return;
            string name = (__originalMethod != null)
                ? __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name
                : "?";
            // 抓调用栈：跳过 Harmony 自己的帧
            string stack;
            try
            {
                var st = new StackTrace(2, false);
                var sb = new System.Text.StringBuilder();
                int n = 0;
                for (int i = 0; i < st.FrameCount && n < 6; i++)
                {
                    var mb = st.GetFrame(i)?.GetMethod();
                    if (mb == null) continue;
                    var dt = mb.DeclaringType;
                    if (dt != null && (dt.Name == "StartFlowAudit" || dt.Name == "HarmonyMethod"
                        || dt.Name == "MethodInvoker")) continue;
                    sb.Append(dt != null ? dt.Name : "?").Append('.').Append(mb.Name).Append(" <- ");
                    n++;
                }
                stack = sb.ToString();
            }
            catch { stack = "(栈取不到)"; }
            DiceCoopPlugin.Log?.LogInfo("[Coop][审计] " + name + " 调用栈: " + stack);
        }
    }
}
