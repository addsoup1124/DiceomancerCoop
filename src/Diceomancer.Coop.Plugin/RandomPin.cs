using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **商店窗口内的 `ShufflingExtension.Random&lt;T&gt;(IList&lt;T&gt;)` 接管**（二道兜底）。
    ///
    /// `Random&lt;T&gt;` 的原文就是 `list[rng.Next(list.Count)]`（23 字节 IL，见 HANDOFF）。
    /// 崩溃实证（`crash.dmp`：`0xC0000005` + `params[0]=8` 执行越权，栈顶 `Random&lt;T_REF&gt;`）
    /// 说明那一跳 `callvirt System.Random::Next(int)` 打到一个不可用的对象上。
    /// `RandPin` 侧的修法是"窗口外一律装全新的普通 Random"；这里再补一层：
    /// **在商店窗口内完全不读那个静态字段**，改用我们自己的一个 `System.Random` 取下标。
    ///
    /// 为什么只限商店窗口：
    ///   · 地图生成也走 `Random&lt;T&gt;`（`GenerateChildrenSections` / `GetRandomNodeInDirection` /
    ///     `SpecialGenerateSection`），那条链现在是两头对得上的（用户底线：地图一致），
    ///     一个字节都不许动 —— 所以窗口外 `return true`，原版一行不改。
    ///   · 商店里的 `Random&lt;T&gt;` 只用来挑「寒暄/砍价/没钱」这几句台词（`welcomeDialogue` /
    ///     `cheatPriceDialogue` / `changeMoneyThenCanBuyNoGoodsDialogue`），
    ///     挑哪句纯属表现，不需要和对面一致，也不需要和原版一致。
    ///
    /// 附带好处：列表为空时直接给 `default`，不会再有"空列表抽一张 → 抛异常 → 整局被带走"。
    ///
    /// 急停：`DICE_COOP_RANDOMPIN=0`。
    /// </summary>
    internal static class RandomPin
    {
        private static readonly bool Disabled =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_RANDOMPIN"), "0", StringComparison.Ordinal);

        private static bool _installed;
        private static bool _failed;

        /// <summary>窗口内使用的独立随机源（与游戏的 `rng` 无关）。</summary>
        private static System.Random _local = new System.Random(12345);

        private static int _taken;
        private static int _empties;

        internal static void Reseed(int seed)
        {
            try { _local = new System.Random(seed); } catch { }
        }

        internal static void Install(Harmony harmony)
        {
            if (_installed || _failed) return;

            if (Disabled)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] DICE_COOP_RANDOMPIN=0 → 不接管 Random<T>（隔离实验）");
                return;
            }

            _installed = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                var t = asm?.GetType("Utilities.ShufflingExtension");
                if (t == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][商店] ✘ 找不到 Utilities.ShufflingExtension");
                    return;
                }

                MethodInfo target = null;
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic |
                                               BindingFlags.DeclaredOnly))
                {
                    if (!string.Equals(m.Name, "Random", StringComparison.Ordinal)) continue;
                    if (!m.IsGenericMethodDefinition) continue;
                    if (m.GetGenericArguments().Length != 1) continue;
                    if (m.GetParameters().Length != 1) continue;
                    target = m;
                    break;
                }

                if (target == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][商店] ✘ 没找到 Random<T>(IList<T>)（商店仍走原版）");
                    return;
                }

                // 泛型方法必须用**同样泛型**的补丁方法，Harmony 会按目标实例闭包。
                var pre = typeof(RandomPin).GetMethod(nameof(Pre),
                    BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(target, prefix: new HarmonyMethod(pre));

                DiceCoopPlugin.Log?.LogInfo("[Coop][商店] ✔ 已接管 Random<T>(IList<T>)：商店窗口内不再读 " +
                                            "ShufflingExtension.rng，空列表也不会抛");
            }
            catch (Exception e)
            {
                _failed = true;
                _installed = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] ✘ 接管 Random<T> 失败（不影响其它逻辑）：" + e.Message);
            }
        }

        /// <summary>
        /// 前缀：只接管"商店窗口内"的调用，其它一切（尤其地图生成）原样放行。
        /// 返回 false = 不执行原方法（原方法只有 `list[rng.Next(count)]` 一句）。
        /// </summary>
        private static bool Pre<T>(IList<T> list, ref T __result)
        {
            if (!StoreSeed.Active) return true;     // 地图生成 / 战斗 / 其它：原版不动

            try
            {
                if (list == null)
                {
                    _empties++;
                    __result = default(T);
                    return false;
                }

                int n = list.Count;
                if (n <= 0)
                {
                    _empties++;
                    if (_empties <= 5)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][商店] ⚠ 商店里对**空列表**抽元素（第 " + _empties +
                                                       " 次）→ 返回默认值，不再抛异常");
                    }
                    __result = default(T);
                    return false;
                }

                int idx = _local.Next(n);
                if (idx < 0 || idx >= n) idx = 0;   // 双保险
                __result = list[idx];
                _taken++;
                return false;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 接管 Random<T> 时出错，交还原版：" +
                                               e.GetType().Name + "：" + e.Message);
                return true;
            }
        }
    }
}
