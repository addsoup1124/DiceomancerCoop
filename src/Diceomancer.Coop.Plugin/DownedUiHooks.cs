using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 倒下/观战者也要能看牌库、图鉴这些**不影响对局**的界面。
    ///
    /// 2026-12-31 实测（r25）：A 倒下后本端仍替观战画面跑每回合的敌方行动链，
    /// `PlayerCommandHandler.GetIsCommandBusy()` 约 18 秒一循环里忙 10–13 秒、只空闲约 8 秒。
    /// 原版 `UIManager.TryToSendChangeUiCommand` 第一行就是
    ///     if (!PlayerCommandHandler.Instance.GetIsCommandBusy()) new SubCommandChangeUI(info);
    /// 忙的时候**直接把点击丢掉**（连队列都不进）—— 所以玩家在敌方行动/回合展开时点“看牌库”会
    /// 没反应，只有轮到自己、队列刚闲下来（还没出牌）时又能打开；关闭牌库同样会被丢，看起来像卡死。
    ///
    /// 这里只在“本地已倒下”且是 ShowCards / Book 打开（或从这两个界面关回 NoUIShowing）时，
    /// 忙也照样构造 `SubCommandChangeUI(info, isEnqueue:true)` 入队，等当前动作收尾立刻执行；
    /// 不忙 / 其它 UI / 活着时完全走原版。不涉及出牌、回合、伤害或网络同步。
    /// </summary>
    internal static class DownedUiHooks
    {
        private static Type _uiChangeType;
        private static bool _failed;
        private static double _lastLogAt;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var uiType = asm?.GetType("UI.UIManager", false);
                _uiChangeType = asm?.GetType("UI.UIChangeInfo", false);
                var subType = asm?.GetType("Command.SubCommandChangeUI", false);
                if (uiType == null || _uiChangeType == null || subType == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][界面] 倒下观战 UI 未接线：缺少 UIManager/UIChangeInfo/SubCommandChangeUI");
                    return;
                }
                var target = uiType.GetMethod("TryToSendChangeUiCommand",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { _uiChangeType }, null);
                if (target == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][界面] 倒下观战 UI 未接线：找不到 TryToSendChangeUiCommand");
                    return;
                }
                var prefix = typeof(DownedUiHooks).GetMethod(nameof(Prefix),
                    BindingFlags.NonPublic | BindingFlags.Static);
                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 界面：倒下观战时看牌库/图鉴的请求不再因命令忙被丢弃（忙时排队执行）");
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][界面] 倒下观战 UI 接线失败：" + ex.Message);
            }
        }

        private static bool Prefix(object __instance, object __0)
        {
            try
            {
                if (_failed || __instance == null || __0 == null || !DeathSync.SelfDown) return true;

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var state = _uiChangeType.GetField("UIShowingMenuState", Any)?.GetValue(__0);
                if (state == null) return true;
                string want = state.ToString();

                bool allow = want == "ShowCards" || want == "Book";
                if (!allow && want == "NoUIShowing")
                {
                    // 只接管“从牌库/图鉴关回去”；其它 NoUIShowing 是战斗流程命令，绝不能越过忙守卫。
                    var current = __instance.GetType().GetField("_uiShowingMenuState", Any)?.GetValue(__instance);
                    string cur = current == null ? "" : current.ToString();
                    allow = cur == "ShowCards" || cur == "Book";
                }
                if (!allow) return true;

                var asm = StaticReferences.GameAssembly();
                var handlerT = asm?.GetType("Command.PlayerCommandHandler", false);
                object handler = handlerT?.GetField("Instance", Any | BindingFlags.Static)?.GetValue(null)
                                 ?? handlerT?.GetProperty("Instance", Any | BindingFlags.Static)?.GetValue(null);
                var busyM = handlerT?.GetMethod("GetIsCommandBusy", Any, null, Type.EmptyTypes, null);
                bool busy = handler != null && busyM != null && busyM.Invoke(handler, null) is bool b && b;
                if (!busy) return true;   // 不忙：原样交给游戏

                var subType = asm?.GetType("Command.SubCommandChangeUI", false);
                var ctor = subType?.GetConstructor(new[] { _uiChangeType, typeof(bool) });
                if (ctor == null) return true;
                ctor.Invoke(new[] { __0, (object)true });   // 构造即入队；当前子命令链收尾后执行

                double now = CoopClock.Seconds;
                if (now - _lastLogAt > 1.5)
                {
                    _lastLogAt = now;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][界面] 已倒下且命令忙：UI 切换（" + want + "）进队，等当前动作收尾后打开/关闭");
                }
                return false;   // 跳过原版（原版在忙时直接丢弃）
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][界面] 倒下观战 UI 排队失败：" + ex.Message);
                return true;
            }
        }
    }
}
