using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 客人的地图种子 —— 在**生成之前**换成房主的那颗（用户 m09603 定的规则）。
    ///
    /// 为什么不能"先生成、再改种子"：
    /// 地图（章节 / 层数 / 节点 / 连线 / 每个节点的内容）是进局那一刻用战役种子派生的
    /// （`CampaignManager.GetCampaignSeed()` → `WorldRandomSeedUtil.GetChapterSeed/GetMapNodeSeed`）。
    /// 客人先按自己的种子把图生成出来，我们再把种子字段改掉 —— 图已经生成完了，
    /// 改字段不会让它重来。于是种子对、图还是两张，只能靠 `MapSync` 逐节点硬改内容兜底。
    ///
    /// 正确做法（就是这里）：挂 `CampaignManager.GenerateNewSeed()` 的前缀。
    /// 客人建战役、正要摇种子的时候，直接把这颗种子写成房主广播的那颗，
    /// 并跳过原来的随机 —— 于是"下一次生成地图"用的就是房主的种子。
    /// </summary>
    internal static class SeedGate
    {
        private static FieldInfo _seedField;
        private static bool _installed;
        private static bool _forcedLogged;
        private static bool _hostLogged;

        internal static void Install(Harmony harmony)
        {
            if (harmony == null || _installed) return;

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return;

                Type mgr = null;
                foreach (var t in asm.GetTypes())
                {
                    if (t.Name == "CampaignManager" && t.Namespace == "Combat") { mgr = t; break; }
                }
                if (mgr == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][种子] 没找到 Combat.CampaignManager，客人的图只能靠推送对齐");
                    return;
                }

                _seedField = mgr.GetField("_campaignRandomSeed",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                var method = mgr.GetMethod("GenerateNewSeed",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);

                if (_seedField == null || method == null)
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][种子] 没有 GenerateNewSeed 或 _campaignRandomSeed，改不了生成用的种子");
                    return;
                }

                harmony.Patch(method, new HarmonyMethod(
                    typeof(SeedGate).GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic)));

                _installed = true;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][种子] 已接：客人建战役时直接用房主的种子，不会再先按自己的种子生成一张图");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][种子] 接入失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 返回 false = 跳过游戏原来的随机，用我们写进去的种子。
        /// 只拦**客人**，房主照游戏原样摇种子（房主才是种子的来源）。
        /// </summary>
        private static bool Prefix(object __instance)
        {
            try
            {
                if (__instance == null) return true;

                // 房主：这一局的种子是我们先定下来再下发的那一颗（用户 m09728 的时序），
                // 所以房主自己生成战役时也必须用同一颗，否则发下去的种子和实际生成的对不上。
                if (RunSync.AmHost)
                {
                    int mine = RunBootstrap.HostSeedChoice;
                    if (mine == 0) return true;

                    _seedField.SetValue(__instance, mine);

                    var rtHost = DiceCoopPlugin.Runtime;
                    if (rtHost != null && rtHost.Random != null)
                    {
                        rtHost.Random.SetRunSeed(mine);
                        rtHost.Random.ResetWorld();
                    }

                    if (!_hostLogged)
                    {
                        _hostLogged = true;
                        DiceCoopPlugin.Log?.LogInfo(
                            $"[Coop][种子] 房主这一局用种子 {mine} 生成（就是发给队友的那一颗）");
                    }
                    return false;
                }

                if (!RunSync.SeedArrived) return true;   // 还没收到，交给游戏自己摇

                _seedField.SetValue(__instance, RunSync.HostSeed);

                var rt = DiceCoopPlugin.Runtime;
                if (rt != null && rt.Random != null)
                {
                    rt.Random.SetRunSeed(RunSync.HostSeed);
                    rt.Random.ResetWorld();
                }

                if (!_forcedLogged)
                {
                    _forcedLogged = true;
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop][种子] 客人建战役用的是房主种子 {RunSync.HostSeed}（在生成地图之前，跳过本地随机）");
                }
                return false;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][种子] 替换种子失败，退回游戏自己的随机：" + ex.Message);
                return true;
            }
        }
    }
}
