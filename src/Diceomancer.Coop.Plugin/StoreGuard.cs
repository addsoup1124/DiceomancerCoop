using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **商店初始化兜底 + 取证**（2026-10-21 20:2x）。
    ///
    /// ── 现场 ────────────────────────────────────────────────────────
    /// 进商店必定崩，栈头三帧（两次不同版本都一样）：
    /// <code>
    /// Utilities.ShufflingExtension:Random&lt;T_REF&gt;(IList`1&lt;T_REF&gt;)
    /// Store.StoreManager:StoreInitialize()
    /// Utilities.GameManager:TransitToStore()
    /// Command.CommandTransitToSpecificScene/&lt;Execute&gt;d__2:MoveNext()
    /// </code>
    /// 而 `ShufflingExtension.Random&lt;T&gt;(list)` 的实现只有一行 `list[rng.Next(list.Count)]`。
    /// 已经排除"随机源被我们换掉"这一条：`RandPin.Tick()` 会在生成窗口外把它换回普通 `Random`，
    /// 这一局的日志里**没有**任何 `还是 TapeRandom` 的警告 —— 也就是说 `rng` 是游戏自己的。
    ///
    /// 那剩下的可能是 `list` 本身（空表 / null / 被谁清过）。**但这只是推测**，所以这里不修它，
    /// 只做两件事：
    ///   ① 把这个异常**接住**，让商店还能开出来（而不是整局被带走）；
    ///   ② 把异常类型、消息、完整栈打进日志 —— 下一次进商店就能拿到"到底是什么异常"。
    ///
    /// 为什么这里可以挂 finalizer：`StoreInitialize` 是普通的同步方法（不是 async 状态机），
    /// 不存在之前动画链上那种"async 状态机把异常存进 UniTask、finalizer 看不到"的问题。
    /// 急停：`DICE_COOP_STOREGUARD=0`。
    /// </summary>
    internal static class StoreGuard
    {
        private static bool _installed;
        private static bool _failed;
        private static int _swallowed;
        private static int _logged;

        /// <summary>
        /// ★ 2026-10-21 20:4x：**默认关掉了**（`DICE_COOP_STOREGUARD=1` 才装）。
        ///
        /// 为什么撤：它把 `StoreInitialize` 的异常吞掉，商店确实能开，但**商店是半初始化的** ——
        /// 用户实测看到商店界面变成**俄语**（本地化表没加载完就走了后面那套流程）。
        /// 这比崩更糟：崩至少是明确的失败，半初始化会把错误状态写进这一局。
        ///
        /// 而且崩的栈里紧贴着 `Random<T>` 的下一条就是我们这个 DMD 包装
        /// （`DMD&lt;Store::StoreInitialize&gt;`）——它没能接住异常，只可能让 Mono 的
        /// 内联/异常展开更难处理。所以现在的策略是：
        ///   · 先**不挂任何补丁**在 StoreInitialize 上（把变量减少到一个）；
        ///   · 同时把 `rng` 换回游戏自己的 `System.Random(种子)`（见 RandPin），
        ///     于是商店那条 `ShufflingExtension.Random&lt;T&gt;` 链上再没有我们塞进去的东西。
        /// 如果这样商店就好了 ⇒ 结案；如果还崩 ⇒ 才说明与我们无关，再想别的办法。
        /// </summary>
        private static readonly bool Disabled =
            !string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_STOREGUARD"), "1", StringComparison.Ordinal);

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            // ★ 2026-10-21 22:1x：**`Disabled` 之前根本没被读过**（写是写了，Install 里没判）。
            //   后果：文档写着"默认关掉、先不挂任何补丁在 StoreInitialize 上（把变量减少到一个）"，
            //   实际每次进商店都在 `StoreInitialize` 上挂着一个 prefix —— 于是崩溃栈里
            //   永远有 `(wrapper dynamic-method) DMD<Store::StoreInitialize>` 这一帧。
            //   现在照文档执行：默认不装；`DICE_COOP_STOREGUARD=1` 才装纯探针。
            if (Disabled)
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][商店] StoreInitialize 探针：**默认不装**（DICE_COOP_STOREGUARD=1 才装）。" +
                    "商店种子/rng 由 StoreSeed 负责");
                return;
            }

            try
            {
                var asm = StaticReferences.GameAssembly();
                var t = asm?.GetType("Store.StoreManager");
                if (t == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][商店] ✘ 找不到 Store.StoreManager");
                    return;
                }

                var probe = new HarmonyMethod(typeof(StoreGuard).GetMethod(
                    nameof(Probe), BindingFlags.Static | BindingFlags.NonPublic));

                int patched = 0;
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                                              BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m == null || m.IsAbstract) continue;
                    if (!string.Equals(m.Name, "StoreInitialize", StringComparison.Ordinal)) continue;
                    try
                    {
                        // **只挂前缀探针**（不吞异常、不改逻辑）：进商店前把它内部的集合尺寸打出来。
                        // 崩不崩都会先看到这一行 —— 一次实测就能知道"是不是某个池子空了"。
                        harmony.Patch(m, prefix: probe);
                        patched++;
                    }
                    catch (Exception e)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 挂探针失败：" + e.Message);
                    }
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][商店] ✔ 已装初始化探针（" + patched +
                                            " 个入口）：进商店时打印内部集合尺寸，用于定位 " +
                                            "`Enumeration already finished`");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 探针装不上：" + e.Message);
            }
        }

        private static int _probes;

        /// <summary>
        /// 前缀探针：进商店之前，把这个 `StoreManager` 里所有集合/数组字段的**尺寸**打出来。
        ///
        /// 目的很单纯：`Enumeration already finished` = 在"已耗尽的枚举器"上取 `Current`，
        /// 而它发生在 `StoreInitialize` 内部的某个 `foreach`。如果那个 `foreach` 枚举的是
        /// 一个**空集合/null/长度为 0 的数组**，这里就会先暴露出来 —— 一次实测即可判定，
        /// 不需要反复开关补丁做二分。
        /// </summary>
        private static void Probe(object __instance)
        {
            if (_probes >= 6) return;
            _probes++;
            try
            {
                if (__instance == null) return;
                var t = __instance.GetType();
                var sb = new System.Text.StringBuilder();
                sb.Append("[Coop][商店] 初始化前的池子尺寸（").Append(t.Name).Append("）：");

                const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                foreach (var f in t.GetFields(Any))
                {
                    if (f == null) continue;
                    object v = null;
                    try { v = f.GetValue(__instance); } catch { continue; }

                    string desc = null;
                    if (v == null) desc = "null";
                    else
                    {
                        var vt = v.GetType();
                        if (v is System.Collections.ICollection c) desc = "count=" + c.Count;
                        else if (vt.IsArray) desc = "len=" + ((Array)v).Length;
                        else continue;
                    }
                    sb.Append(' ').Append(f.Name).Append('=').Append(desc).Append(';');
                }

                DiceCoopPlugin.Log?.LogInfo(sb.ToString());
            }
            catch { }
        }

        /// <summary>Harmony finalizer：只声明 `Exception __exception`（多声明会挂不上）。</summary>
        private static Exception Catch(Exception __exception)
        {
            if (__exception == null) return null;

            _swallowed++;

            // 前几次把完整栈都打出来 —— 这就是"到底是什么异常"的答案
            if (_logged < 5)
            {
                _logged++;
                DiceCoopPlugin.Log?.LogError(
                    "[Coop][商店] ⚠ 商店初始化抛异常（已接住，商店继续开；第 " + _swallowed + " 次）：" +
                    __exception.GetType().FullName + "：" + __exception.Message);

                var st = __exception.StackTrace;
                if (!string.IsNullOrEmpty(st))
                {
                    var lines = st.Split('\n');
                    int n = Math.Min(lines.Length, 14);
                    for (int i = 0; i < n; i++)
                        DiceCoopPlugin.Log?.LogError("[Coop][商店]   " + lines[i].Trim());
                }

                var inner = __exception.InnerException;
                if (inner != null)
                    DiceCoopPlugin.Log?.LogError("[Coop][商店]   inner: " + inner.GetType().FullName + "：" + inner.Message);
            }

            return null;    // 吞掉：商店能开出来，总比整局被带走好
        }
    }
}
