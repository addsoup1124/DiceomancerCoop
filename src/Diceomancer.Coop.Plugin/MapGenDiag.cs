using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 只做取证、不改行为的挂点：`ChapterMapGeneratorBase::GenerateMap` 的开始/结束/异常。
    ///
    /// 为什么要它：换章那次崩溃的栈被 Mono 归因到了内联进去的 `ShufflingExtension.Shuffle`，
    /// 真正抛点（`Array+InternalEnumerator.get_Current` → `Enumeration already finished`）
    /// 在 LINQ 内部，静态读 IL 已经无法再缩小。这里在生成入口装一个 finalizer，
    /// 异常经过时把真实异常全文 + 当时的战役种子/章节/节点数一起落盘。
    /// 正常返回时只打一行用时，不碰任何状态。
    /// </summary>
    internal static class MapGenDiag
    {
        private static bool _installed;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][图诊断] 拿不到游戏程序集，跳过");
                    return;
                }
                var t = asm.GetType("World.ChapterMapGenerator.ChapterMapGeneratorBase", false);
                var m = t == null ? null : t.GetMethod("GenerateMap",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, Type.EmptyTypes, null);
                if (m == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][图诊断] 找不到 GenerateMap()，跳过");
                    return;
                }
                var pre = new HarmonyMethod(typeof(MapGenDiag).GetMethod(nameof(Before),
                    BindingFlags.Static | BindingFlags.NonPublic));
                var fin = new HarmonyMethod(typeof(MapGenDiag).GetMethod(nameof(After),
                    BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(m, prefix: pre, finalizer: fin);
                DiceCoopPlugin.Log?.LogInfo("[Coop][图诊断] ✔ 已挂 GenerateMap（只打日志，不改行为）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][图诊断] 装不上：" + e.GetType().Name + " " + e.Message);
            }
        }

        [ThreadStatic] private static int _startMs;

        private static void Before()
        {
            try { _startMs = Environment.TickCount; } catch { }
        }

        private static Exception After(object __instance, Exception __exception)
        {
            int cost = 0;
            try { cost = unchecked(Environment.TickCount - _startMs); } catch { }
            try
            {
                string where = Describe(__instance);
                if (__exception != null)
                {
                    DiceCoopPlugin.Log?.LogError("[Coop][图诊断] ✘ 生成地图抛异常（" + where + "）：" +
                                                 __exception.GetType().FullName + ": " + __exception.Message);
                    DiceCoopPlugin.Log?.LogError("[Coop][图诊断] 异常栈：\n" + (__exception.StackTrace ?? "<无栈>"));
                    var inner = __exception.InnerException;
                    int depth = 0;
                    while (inner != null && depth++ < 5)
                    {
                        DiceCoopPlugin.Log?.LogError("[Coop][图诊断] 内层 " + depth + "：" +
                                                     inner.GetType().FullName + ": " + inner.Message +
                                                     "\n" + (inner.StackTrace ?? "<无栈>"));
                        inner = inner.InnerException;
                    }
                }
                else
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][图诊断] 生成完成（" + where + "），用时 " + cost + " ms");
                }
            }
            catch { }
            return __exception;   // 原样放回，绝不吞
        }

        private static string Describe(object inst)
        {
            string campaign = "?";
            int chapter = -999;
            int nodes = -1;
            int sections = -1;
            try
            {
                var asm = StaticReferences.GameAssembly();
                var util = asm?.GetType("World.WorldRandomSeedUtil", false);
                var getSeed = util?.GetMethod("GetCampaignSeed", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (getSeed != null) campaign = Convert.ToString(getSeed.Invoke(null, null));
            }
            catch { }
            try
            {
                if (inst != null)
                {
                    var ty = inst.GetType();
                    var f = ty.GetField("chapterMapName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f != null) chapter = Convert.ToInt32(f.GetValue(inst));
                    var all = ty.GetField("allMapNodes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (all != null)
                    {
                        var v = all.GetValue(inst);
                        var cnt = v as System.Collections.ICollection;
                        if (cnt != null) nodes = cnt.Count;
                    }
                    var sec = ty.GetField("mapSectionAll", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (sec != null)
                    {
                        var v = sec.GetValue(inst);
                        var cnt = v as System.Collections.ICollection;
                        if (cnt != null) sections = cnt.Count;
                    }
                }
            }
            catch { }
            return "战役种子=" + campaign + " 章节=" + chapter + " 节点数=" + nodes + " 分段数=" + sections;
        }
    }
}
