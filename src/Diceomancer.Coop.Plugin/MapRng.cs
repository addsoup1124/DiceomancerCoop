using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 让地图生成用同一颗种子起跑。
    ///
    /// 为什么需要它（IL 实证，`build\randscan`）：
    /// - 地图骨架用 `Utilities.DitwUtil.RandomRange(min,max,seed)` —— 里面是
    ///   `Random.InitState(seed); return Random.Range(min,max);`，种子来自
    ///   `WorldRandomSeedUtil.GetChapterSeed()/GetCampaignSeed()`，这部分只要战役种子一致就一致。
    /// - 但**节点类型**走的是 `Utilities.DitwUtil/PoolElementWeight&lt;T&gt;.RandomByWeight()`，
    ///   IL 里第一件事就是 `UnityEngine.Random.Range(0, 权重和)` —— 读的是**当前全局随机状态**，
    ///   跟种子无关。谁在它之前多抽了几次（UI 动画、粒子、别的系统），节点类型就跟着变。
    /// 所以：在 `GenerateMap()` 进门时把全局随机状态按战役种子初始化一次，两端从同一点起跑。
    /// </summary>
    internal static class MapRng
    {
        private static bool _installed;
        private static int _pats;

        internal static int Installed => _installed ? _pats : 0;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                var baseT = asm.GetType("World.ChapterMapGenerator.ChapterMapGeneratorBase");
                if (baseT == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 没找到 ChapterMapGeneratorBase，地图随机不接管");
                    return;
                }

                var pre = typeof(MapRng).GetMethod(nameof(Before), BindingFlags.Static | BindingFlags.NonPublic);
                var post = typeof(MapRng).GetMethod(nameof(After), BindingFlags.Static | BindingFlags.NonPublic);
                var targets = new System.Collections.Generic.List<MethodInfo>();

                // 基类自己的一份（子类没重写时走它）
                var bm = baseT.GetMethod("GenerateMap", BindingFlags.Public | BindingFlags.Instance);
                if (bm != null) targets.Add(bm);

                // 子类如果重写了 GenerateMap，就逐个挂
                foreach (var t in asm.GetTypes())
                {
                    if (t == baseT || !baseT.IsAssignableFrom(t) || t.IsAbstract) continue;
                    var m = t.GetMethod("GenerateMap", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (m != null) targets.Add(m);
                }

                foreach (var m in targets.Distinct())
                {
                    try
                    {
                        harmony.Patch(m, new HarmonyMethod(pre), new HarmonyMethod(post));
                        _pats++;
                    }
                    catch (Exception ex)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 挂 " + m.DeclaringType?.Name + ".GenerateMap 失败：" + ex.Message);
                    }
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][地图] ✔ 生成前对齐全局随机：已挂 " + _pats + " 个 GenerateMap（节点类型取自全局随机，必须同起点）");

                InstallCampaignSeed(harmony, asm);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 对齐全局随机失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 生成结束：退出"随机定序"窗口，**把录下来的磁带交给握手流程**。
        ///
        /// 房主这一侧 `EndGeneration()` 返回的就是这一局生成的"大种子"（几万位），
        /// <see cref="MapTapeFlow"/> 负责广播它、并等客人回报"装好了"；
        /// 客人这一侧返回 null（它在回放，没有可发的东西），只需要打一份自检日志。
        /// </summary>
        private static void After()
        {
            // 和 Before 对称：单人局不记账、不收带子（0.4.6.3）
            if (DiceCoopPlugin.Runtime == null) return;
            int[] tape;
            try { tape = RandPin.EndGeneration(); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 收磁带失败：" + ex.Message);
                tape = null;
            }

            MapTapeFlow.OnGenerationEnd(tape);
        }

        /// <summary>本进程内第几次生成地图（从 1 开始）。诊断用：一次进程里可能生成两次图。</summary>
        internal static int GenerationIndex { get; private set; }

        /// <summary>生成前把全局随机按战役种子重置。两端战役种子一致 → 同一点起跑。</summary>
        private static void Before()
        {
            // 单人局一律不管随机（0.4.6.3）：联机层不许影响原生行为。
            if (DiceCoopPlugin.Runtime == null) return;
            try
            {
                GenerationIndex++;
                // 自测用：DICE_COOP_FORCE_SEED=12345 时强制这颗种子，用来验证
                // "同一个种子跑两次，图是否完全相同"（确定性实验）。
                string forced = Environment.GetEnvironmentVariable("DICE_COOP_FORCE_SEED");
                if (!string.IsNullOrEmpty(forced) && int.TryParse(forced, out int fs) && fs != 0)
                {
                    SetCampaignSeed(fs);
                    UnityEngine.Random.InitState(fs);
                    RandPin.BeginGeneration(fs);
                    DiceCoopPlugin.Log?.LogInfo("[Coop][地图] 自测强制种子 " + fs + "（生成前写入并重置全局随机）");
                    return;
                }

                int seed = CampaignSeed();
                if (seed == 0) return;
                UnityEngine.Random.InitState(seed);
                RandPin.BeginGeneration(seed);
                DiceCoopPlugin.Log?.LogInfo("[Coop][地图] 生成前把全局随机按战役种子 " + seed + " 重置");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 重置全局随机失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 本局该用的战役种子（0 = 不管）。
        /// 优先级：自测强制种子 → 本局随机流的种子（房主就是自己摇的那颗，客人是房主下发的）。
        /// </summary>
        internal static int PinnedSeed()
        {
            string forced = Environment.GetEnvironmentVariable("DICE_COOP_FORCE_SEED");
            if (!string.IsNullOrEmpty(forced) && int.TryParse(forced, out int fs) && fs != 0) return fs;
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt?.Random != null)
                {
                    int seed = rt.Random.RunSeed;
                    if (seed != 0) return seed;
                }
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// 战役种子补丁（决定性，见 docs/ENEMY-POOL-ORDER.md）：
        /// `GetChapterSeed(ch) = GetCampaignSeed() + 0/33333/66666/99999`，而 `GetCampaignSeed()`
        /// 只读 `CampaignManager._campaignRandomSeed`；正常进局走 `InitializeGame → DeserializeCampaignInfo`，
        /// 根本不经过 `GenerateNewSeed`（所以 SeedGate 那个前缀一次都没执行）。
        /// 因此：① 直接接管 `GetCampaignSeed()`；② `DeserializeCampaignInfo` 之后把字段改回来。
        /// </summary>
        private static void InstallCampaignSeed(Harmony harmony, Assembly asm)
        {
            var pre = typeof(MapRng).GetMethod(nameof(GetCampaignSeedPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            var post = typeof(MapRng).GetMethod(nameof(AfterDeserializeCampaign), BindingFlags.Static | BindingFlags.NonPublic);

            var util = asm.GetType("World.WorldRandomSeedUtil");
            var gc = util?.GetMethod("GetCampaignSeed", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
            if (gc != null && gc.GetParameters().Length == 0)
            {
                try
                {
                    harmony.Patch(gc, new HarmonyMethod(pre), null);
                    _seedPats++;
                }
                catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][种子] 挂 GetCampaignSeed 失败：" + ex.Message); }
            }
            else DiceCoopPlugin.Log?.LogWarning("[Coop][种子] 没找到 WorldRandomSeedUtil.GetCampaignSeed()");

            var cmT = CampaignManagerType(asm);
            var deser = cmT?.GetMethod("DeserializeCampaignInfo", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
            if (deser != null)
            {
                try
                {
                    harmony.Patch(deser, null, new HarmonyMethod(post));
                    _seedPats++;
                }
                catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][种子] 挂 DeserializeCampaignInfo 失败：" + ex.Message); }
            }
            else DiceCoopPlugin.Log?.LogWarning("[Coop][种子] 没找到 CampaignManager.DeserializeCampaignInfo");

            DiceCoopPlugin.Log?.LogInfo("[Coop][种子] ✔ 战役种子接管：" + _seedPats + "/2 个挂点（GetCampaignSeed 优先，读档后回写字段）");
        }

        private static bool GetCampaignSeedPrefix(ref int __result)
        {
            int seed = PinnedSeed();
            if (seed == 0) return true;
            __result = seed;
            return false;
        }

        private static void AfterDeserializeCampaign(object __instance)
        {
            int seed = PinnedSeed();
            if (seed == 0) return;
            WriteCampaignSeedField(__instance, seed);
        }

        /// <summary>战役管理器类型：真名是 `Combat.CampaignManager`（不是 `World.*`，早先写成 World 才一直 false）。</summary>
        private static Type CampaignManagerType(Assembly asm)
            => asm.GetType("Combat.CampaignManager") ?? asm.GetType("World.CampaignManager");

        private static bool WriteCampaignSeedField(object inst, int seed)
        {
            if (inst == null || seed == 0) return false;
            try
            {
                var t = inst.GetType();
                var f = t.GetField("_campaignRandomSeed", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? t.GetField("campaignRandomSeed", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? t.GetField("<CampaignRandomSeed>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return false;
                object v = f.FieldType == typeof(int) ? (object)seed : Convert.ChangeType(seed, f.FieldType);
                f.SetValue(inst, v);
                return true;
            }
            catch { return false; }
        }

        private static int _seedPats;

        /// <summary>把战役种子写进 CampaignManager（客人侧也用它，在生成地图之前）。</summary>
        internal static bool SetCampaignSeed(int seed)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var cmT = CampaignManagerType(asm);
                if (cmT == null) return false;
                var inst = cmT.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                        ?? cmT.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (inst == null) return false;
                return WriteCampaignSeedField(inst, seed);
            }
            catch { return false; }
        }

        private static int CampaignSeed()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var util = asm.GetType("World.WorldRandomSeedUtil");
                var gc = util?.GetMethod("GetCampaignSeed", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                if (gc != null && gc.GetParameters().Length == 0)
                    return Convert.ToInt32(gc.Invoke(null, null));

                // 退路：直接读战役管理器上的种子
                var cmT = CampaignManagerType(asm);
                var inst = cmT?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                        ?? cmT?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (inst == null) return 0;
                var f = cmT.GetField("_campaignRandomSeed", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? cmT.GetField("campaignRandomSeed", BindingFlags.NonPublic | BindingFlags.Instance);
                return f == null ? 0 : Convert.ToInt32(f.GetValue(inst));
            }
            catch { return 0; }
        }
    }
}
