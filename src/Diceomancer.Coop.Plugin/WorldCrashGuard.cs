using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// `Combat.BattleWorld.BattleManager.CheckWinOrLose()` 的空引用兜底。
    ///
    /// 实测崩溃栈（用户 m02425 / m03544，两次同一个）：
    ///   NullReferenceException
    ///   Combat.BattleWorld.BattleManager.CheckWinOrLose()
    ///   Command.PlayerCommandHandler.ExecuteNewCommand()
    ///   AsyncMethodBuilderCore.ThrowAsync → UnitySynchronizationContext
    ///
    /// 意思是：战斗世界已经被收掉（换章 / 放弃当前这局 / 回交界地），
    /// 但队列里还留着一条战斗命令，执行到"判胜负"这一步时，它依赖的
    /// 敌人列表/玩家列表已经是 null。这不是联机逻辑算错了，而是**命令和场景的
    /// 生命周期对不上**，异常从 async 链里抛回 Unity 主循环，直接把这一帧打断。
    ///
    /// 这里只做一件事：吞掉这一个空引用，记一行日志，让这一帧继续跑。
    /// 判胜负本身在"没有战斗世界"时没有任何意义，跳过它不会改变任何游戏结果。
    /// </summary>
    internal static class WorldCrashGuard
    {
        private static bool _installed;
        private static int _count;
        private static double _lastLogAt = -999.0;

        internal static void Install(Harmony harmony)
        {
            if (_installed || harmony == null) return;
            try
            {
                var t = AccessTools.TypeByName("Combat.BattleWorld.BattleManager");
                if (t == null) { DiceCoopPlugin.Log?.LogWarning("[Coop] 世界兜底：找不到 BattleManager 类型"); return; }
                var m = AccessTools.Method(t, "CheckWinOrLose");
                if (m == null) { DiceCoopPlugin.Log?.LogWarning("[Coop] 世界兜底：找不到 CheckWinOrLose"); return; }

                harmony.Patch(m, finalizer: new HarmonyMethod(
                    typeof(WorldCrashGuard).GetMethod(nameof(Finalizer),
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)));
                _installed = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 世界兜底：判胜负时的空引用不再打断这一帧（只在战斗世界已经收掉时才会命中）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 世界兜底安装失败：" + e.Message);
            }
        }

        private static Exception Finalizer(Exception __exception)
        {
            if (__exception == null) return null;
            if (!(__exception is NullReferenceException)) return __exception;

            _count++;
            double now = CoopClock.Seconds;
            if (now - _lastLogAt > 5.0)
            {
                _lastLogAt = now;
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop] 判胜负时撞到空引用（第 " + _count + " 次）—— 战斗世界已经收掉了，这条命令作废，这一帧照常跑");
            }
            return null;
        }
    }
}
