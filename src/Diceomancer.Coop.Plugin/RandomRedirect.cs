using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 随机取值的"磁带挂点" —— 磁带真正贴在游戏上的地方。
    ///
    /// 为什么不另起一个叫 `RandomRedirect` 的类：那个名字已经被 `CoopHooks.cs` 里的
    /// 重定向逻辑占了（它挂的是同一批方法），再定义一个同名类会直接编译不过。
    /// 所以这里叫 `RandomTapeHooks`，但职责就是用户说的"复用并扩展 RandomRedirect"：
    ///   ① 复用：不重复挂 `UnityEngine.Random.Range` —— 前缀还在 `RandomRedirect` 里，
    ///      我们只在它那四个前缀的最前面加一句"磁带忙着呢，你让开"（见 CoopHooks.cs）。
    ///      同一个方法挂两次前缀会互相抢 `__result`，Harmony 不保证谁先谁后，那样磁带会被悄悄覆盖。
    ///   ② 扩展：补上 `InitState` / `Random.value` / `GetMapNodeUniqueSeed` 三个原来没人管的入口，
    ///      以及"录制"这一侧需要的 postfix（前缀拿不到返回值，只有 postfix 才看得到游戏真正取到什么数）。
    ///
    /// 录制 = 看 postfix 的 `__result`；回放 = 前缀里命中就 `return false` 并填好 `__result`。
    /// 两者互斥（录制期 `Replaying` 恒 false），所以不用防重。
    ///
    /// ⚠️ `UnityEngine.Random` 的 `value` / `Range` 在有些 Unity 版本里是 `extern`（没有托管方法体），
    /// Harmony 挂不上。挂不上的那一类**只是录不进磁带**，不会崩：这里逐项 try/catch 并报总数。
    /// </summary>
    internal static class RandomTapeHooks
    {
        internal static void Install(Harmony harmony)
        {
            int ok = 0, fail = 0;
            var rnd = typeof(UnityEngine.Random);

            // ① InitState：只记入参，回放时校验后跳过（它不产出随机数，只改状态）
            ok += Hook(harmony, AccessTools.Method(rnd, "InitState", new[] { typeof(int) }),
                       nameof(InitStatePre), null, ref fail);

            // ② Range(int,int)
            ok += Hook(harmony, AccessTools.Method(rnd, "Range", new[] { typeof(int), typeof(int) }),
                       nameof(RangeIntPre), nameof(RangeIntPost), ref fail);

            // ③ Range(float,float)
            ok += Hook(harmony, AccessTools.Method(rnd, "Range", new[] { typeof(float), typeof(float) }),
                       nameof(RangeFloatPre), nameof(RangeFloatPost), ref fail);

            // ④ Random.value（属性，取 getter）
            MethodInfo valueGetter = null;
            try { valueGetter = AccessTools.PropertyGetter(rnd, "value"); }
            catch { valueGetter = null; }
            ok += Hook(harmony, valueGetter, nameof(ValuePre), nameof(ValuePost), ref fail);

            // ⑤ WorldRandomSeedUtil.GetMapNodeUniqueSeed()：种子 + 静态自增计数，
            //    计数取决于"生成前被调过几次"，光清字段还不够 —— 返回值也得进磁带。
            try
            {
                var t = StaticReferences.GameAssembly()?.GetType("World.WorldRandomSeedUtil");
                var m = t?.GetMethod("GetMapNodeUniqueSeed",
                                     BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                ok += Hook(harmony, m, nameof(UniqueSeedPre), nameof(UniqueSeedPost), ref fail);
            }
            catch (Exception ex)
            {
                fail++;
                DiceCoopPlugin.Log?.LogWarning("[Coop][磁带] 找 GetMapNodeUniqueSeed 失败：" + ex.Message);
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][磁带] 随机取值挂点：" + ok + " 个成功 / " + fail +
                                        " 个失败（失败的那一类取值录不进磁带，两端可能因此分叉）");
        }

        private static int Hook(Harmony harmony, MethodInfo target, string preName, string postName, ref int fail)
        {
            if (target == null) { fail++; return 0; }

            try
            {
                HarmonyMethod pre = null, post = null;
                if (preName != null)
                {
                    var m = PatchMethod(preName);
                    if (m == null) { fail++; return 0; }
                    pre = new HarmonyMethod(m);
                }
                if (postName != null)
                {
                    var m = PatchMethod(postName);
                    if (m == null) { fail++; return 0; }
                    post = new HarmonyMethod(m);
                }

                harmony.Patch(target, pre, post);
                DiceCoopPlugin.Log?.LogInfo("[Coop][磁带] ✔ " + target.DeclaringType?.Name + "." + target.Name +
                                            " ← " + typeof(RandomTapeHooks).Name + "." + (preName ?? postName));
                return 1;
            }
            catch (Exception ex)
            {
                fail++;
                DiceCoopPlugin.Log?.LogWarning("[Coop][磁带] 挂 " + target.DeclaringType?.Name + "." + target.Name +
                                               " 失败（这类取值不进磁带）：" + ex.Message);
                return 0;
            }
        }

        private static MethodInfo PatchMethod(string name)
            => typeof(RandomTapeHooks).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        // ── InitState ───────────────────────────────────────────

        /// <summary>
        /// `InitState` 是"入参不是输出"：磁带里记它只为**定位**（一旦这里错位，后面就全歪）。
        /// 回放期照常放行到真实现 —— 它影响的是那些我们没接管的路径，跳掉反而是另一种不一致。
        /// </summary>
        private static bool InitStatePre(int seed)
        {
            if (RandomTape.Recording) { RandomTape.Record(RandomTape.KindInitState, seed); return true; }
            if (RandomTape.Replaying && RandomTape.WindowOpen) RandomTape.TrySkip(RandomTape.KindInitState, seed);
            return true;
        }

        // ── Random.Range(int,int) ───────────────────────────────

        private static bool RangeIntPre(ref int __result)
        {
            int v;
            if (!RandomTape.TakeInt(RandomTape.KindRangeInt, out v)) return true;
            __result = v;
            return false;
        }

        private static void RangeIntPost(ref int __result)
            => RandomTape.Record(RandomTape.KindRangeInt, __result);

        // ── Random.Range(float,float) ───────────────────────────

        private static bool RangeFloatPre(ref float __result)
        {
            float v;
            if (!RandomTape.TakeFloat(RandomTape.KindRangeFloat, out v)) return true;
            __result = v;
            return false;
        }

        private static void RangeFloatPost(ref float __result)
            => RandomTape.Record(RandomTape.KindRangeFloat, RandomTape.FloatToBits(__result));

        // ── Random.value ────────────────────────────────────────

        private static bool ValuePre(ref float __result)
        {
            float v;
            if (!RandomTape.TakeFloat(RandomTape.KindRangeFloat, out v)) return true;
            __result = v;
            return false;
        }

        private static void ValuePost(ref float __result)
            => RandomTape.Record(RandomTape.KindRangeFloat, RandomTape.FloatToBits(__result));

        // ── GetMapNodeUniqueSeed() ──────────────────────────────

        private static bool UniqueSeedPre(ref int __result)
        {
            // ★ 商店窗口优先（见 `StoreSeed`）：此时返回值由"节点压缩下标 + 座位号"决定，
            //   不再依赖那个被 `RandPin` 清零过的静态计数器 —— 商店抽卡种子因此是确定的。
            if (StoreSeed.Active)
            {
                __result = StoreSeed.NextValue();
                return false;
            }

            int v;
            if (!RandomTape.TakeInt(RandomTape.KindUniqueSeed, out v)) return true;
            __result = v;
            return false;
        }

        private static void UniqueSeedPost(ref int __result)
            => RandomTape.Record(RandomTape.KindUniqueSeed, __result);
    }
}
