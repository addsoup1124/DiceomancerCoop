using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 只做一件事：谁把「确定要放弃当前游戏」那个弹窗打开，就把调用栈记下来。
    ///
    /// 背景：点联机房间的「返回」之后，那个弹窗会冒出来。已经试过两种解释都不成立
    /// （当帧隐藏导致指针抬起穿透 / 挡板拦截），所以不再猜 —— 直接在真正弹窗的方法上挂日志，
    /// 看调用栈里到底是谁触发的。查到就删掉这个文件。
    /// </summary>
    internal static class UiTrace
    {
        internal static void Install(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                Type t = null;
                foreach (var x in StaticReferences.GameAssembly().GetTypes())
                    if (x.Name == "AbandonRunPanel") { t = x; break; }
                if (t == null) return;

                int hooked = 0;
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic |
                                       BindingFlags.Instance | BindingFlags.Static;
                foreach (var m in t.GetMethods(F))
                {
                    if (m.Name != "ShowAbandonRunPanel" && m.Name != "Show") continue;
                    var h = new HarmonyMethod(typeof(UiTrace).GetMethod("Log",
                        BindingFlags.Public | BindingFlags.Static));
                    harmony.Patch(m, prefix: h);
                    hooked++;
                }

                if (hooked > 0)
                    DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 弹窗追踪：已挂 " + hooked + " 个（查谁打开了放弃游戏弹窗）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 弹窗追踪没装上：" + e.Message);
            }
        }

        public static void Log(MethodBase __originalMethod)
        {
            try
            {
                string stack = Environment.StackTrace;
                var lines = stack.Split('\n');
                var sb = new System.Text.StringBuilder();
                int keep = 0;
                foreach (var l in lines)
                {
                    if (l.Contains("UiTrace")) continue;
                    sb.Append(l.Trim()).Append(" | ");
                    if (++keep >= 12) break;
                }
                DiceCoopPlugin.Log?.LogWarning("[Coop][弹窗追踪] 放弃游戏弹窗被打开："
                                               + __originalMethod.Name + " ← " + sb);
            }
            catch { }
        }
    }
}
