using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// "从交界地进图那一刻卡死"的分段取证（0.4.6.5，只打日志）。
    ///
    /// 2026-10-25 18:09:59 的日志实证：单人新开局 → 进交界地（章节=1，1 个节点）→
    /// `MainMenu` 里点「开启新一局」后 5 秒，游戏自己排了一条
    /// `CommandMoveToNewChapter` → `CampaignManager.MoveToNewChapter` → `LevelLoader.LoadMainScene`，
    /// 然后**连一行地图生成日志都没有**，11 秒后主线程卡死、`0xC0000005` 执行越权。
    ///
    /// 也就是说：这次根本没走到 `GenerateMap`（图探针一行没打），死在它**前面**——
    /// 世界信息/战役信息的读取、或者 `InitializeGame` 选错了模式。
    /// 所以这里给这条链上的每一跳都挂一对"进/出"日志，最后一行停在哪，就是哪一步没回来。
    /// </summary>
    internal static class SaveProbe
    {
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic |
                                         BindingFlags.Instance | BindingFlags.Static |
                                         BindingFlags.DeclaredOnly;

        internal static void Install(Harmony harmony)
        {
            if (Environment.GetEnvironmentVariable("DICE_COOP_SAVEPROBE") == "0") return;

            var asm = StaticReferences.GameAssembly();
            if (asm == null) return;

            int n = 0;
            n += Pair(harmony, asm, "SaveLoad.SaveLoadManager", "LoadWorldInfo", "读世界信息");
            n += Pair(harmony, asm, "SaveLoad.SaveLoadManager", "LoadCampaignInfo", "读战役信息");
            n += Pair(harmony, asm, "SaveLoad.SaveLoadManager", "SaveGame", "写盘");
            n += Pair(harmony, asm, "World.WorldManager", "GenerateChapterWorldAndGetChapterInfo", "生成世界");
            n += Pair(harmony, asm, "Combat.CampaignManager", "DeserializeCampaignInfo", "还原战役");

            // InitializeGame 的模式是决定性判据：0=新档 1=新世界 2=读档。
            try
            {
                var gm = asm.GetType("Utilities.GameManager", false);
                var m = gm?.GetMethod("InitializeGame", All);
                if (m != null)
                {
                    harmony.Patch(m,
                        prefix: new HarmonyMethod(typeof(SaveProbe).GetMethod("InitPre", All | BindingFlags.Static)),
                        finalizer: new HarmonyMethod(typeof(SaveProbe).GetMethod("InitPost", All | BindingFlags.Static)));
                    n++;
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][存档探针] 挂 InitializeGame 失败：" + e.Message);
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][存档探针] ✔ 已装（" + n + " 处）");
        }

        private static int Pair(Harmony h, Assembly asm, string typeName, string methodName, string label)
        {
            try
            {
                var t = asm.GetType(typeName, false);
                var m = t?.GetMethod(methodName, All);
                if (m == null || m.GetMethodBody() == null) return 0;
                h.Patch(m,
                    prefix: new HarmonyMethod(typeof(SaveProbe).GetMethod("Enter", All | BindingFlags.Static)),
                    finalizer: new HarmonyMethod(typeof(SaveProbe).GetMethod("Leave", All | BindingFlags.Static)));
                DiceCoopPlugin.Log?.LogInfo("[Coop][存档探针] ✔ " + label + "（" + typeName + "." + methodName + "）");
                return 1;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][存档探针] 挂 " + label + " 失败：" + e.Message);
                return 0;
            }
        }

        private static string Label(MethodBase m)
        {
            return m == null ? "?" : (m.DeclaringType == null ? "?" : m.DeclaringType.Name) + "." + m.Name;
        }

        private static void Enter(MethodBase __originalMethod)
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][存档探针] → " + Label(__originalMethod));
        }

        private static void Leave(MethodBase __originalMethod, Exception __exception)
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][存档探针] ← " + Label(__originalMethod) +
                                        (__exception == null ? "（正常返回）" : "（抛 " + __exception.GetType().Name + "）"));
        }

        private static void InitPre(object __0)
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][存档探针] → InitializeGame(模式=" + (__0 == null ? "null" : __0.ToString()) +
                                        ")，SystemManager 里待用模式=" + PendingMode());
        }

        private static void InitPost(object __0, Exception __exception)
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][存档探针] ← InitializeGame(模式=" + (__0 == null ? "null" : __0.ToString()) + ")" +
                                        (__exception == null ? "（正常返回）" : "（抛 " + __exception.GetType().Name + "）"));
        }

        /// <summary>`SystemManager.initializeGameMode` 的当前值（诊断用，读不到就报 ?）。</summary>
        private static string PendingMode()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var t = asm?.GetType("SystemManager", false) ?? asm?.GetType("Utilities.SystemManager", false);
                if (t == null) return "?";
                object inst = null;
                var fi = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (fi != null) inst = fi.GetValue(null);
                var f = t.GetField("initializeGameMode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return "?";
                var v = inst == null ? null : f.GetValue(inst);
                return v == null ? "null" : v.ToString();
            }
            catch { return "?"; }
        }
    }
}
