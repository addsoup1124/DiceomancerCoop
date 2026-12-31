using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 牌堆数字变了就补一次状态上报。
    ///
    /// 为什么需要它：`Card.DrawPile::RefreshRNumber` 的 IL 是
    ///   `rNumber.SetNumberRegular( CardManager.Instance.GetCardLibrary().Length )`
    /// 也就是说"抽牌堆显示几"由游戏自己在逻辑帧里刷新，而我们的状态推送是按别的时机采样的，
    /// 于是出现"改动确实生效了、回报也对，但队友面板上的数字停在旧值"（用户多次报的"闪回"）。
    /// 这里挂一个 postfix：只要牌堆自己刷新过，就把本机状态标脏，下一次推送自然带上新数字。
    /// 事件驱动、不轮询、不加秒数。
    /// </summary>
    internal static class TeammateStateFlush
    {
        private static bool _patched;

        public static void Install(Harmony harmony)
        {
            if (_patched || harmony == null) return;
            _patched = true;

            int hooked = 0;
            hooked += HookPile(harmony, "Card.DrawPile");
            hooked += HookPile(harmony, "Card.DiscardPile");

            DiceCoopPlugin.Log?.LogInfo("[Coop][队友] ✔ 牌堆刷新补推送：已挂 " + hooked + " 处（抽牌堆/弃牌堆数字变了就补一次状态上报）");
        }

        private static int HookPile(Harmony harmony, string typeName)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var type = asm == null ? null : asm.GetType(typeName);
                var m = type == null
                    ? null
                    : type.GetMethod("RefreshRNumber",
                                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                                     null, Type.EmptyTypes, null);
                if (m == null) return 0;

                harmony.Patch(m, postfix: new HarmonyMethod(
                    typeof(TeammateStateFlush).GetMethod(nameof(PostfixRefresh),
                        BindingFlags.Static | BindingFlags.NonPublic)));
                return 1;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 牌堆刷新补推送没挂上（" + typeName + "）：" + e.Message);
                return 0;
            }
        }

        private static void PostfixRefresh()
        {
            try { StatePusher.MarkDirty(StatePusher.KeyPlayerState); }
            catch { }
        }
    }
}
