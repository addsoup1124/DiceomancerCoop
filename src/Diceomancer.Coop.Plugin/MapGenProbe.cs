using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 地图生成"最后一公里"探针（0.4.6.4，只打日志，不改任何行为）。
    ///
    /// 为什么需要它：日志已经证明崩溃发生在**章节 2 那张图**的生成里，而且有两种形态——
    ///   ① 抛 `InvalidOperationException: Enumeration already finished`，栈是
    ///      `SpecialGenerateSection [0x00012] ← GenerateSection [0x00061] ← GenerateMap`；
    ///   ② 主线程卡住 11 秒后 `0xC0000005` 执行越权（`Shuffle` 里 `rng.Next` 那一跳）。
    /// 两者都指向"同一段代码里，洗牌用到的那个 `rng` 或那个集合，进入了不该有的状态"。
    ///
    /// 所以要回答的只有一个问题：**崩的那一刻，最后跑完的是哪一句、用的是哪个实例、第几次。**
    /// 于是这里挂三层：
    ///   - `MapSectionBase.GenerateSection`        每个分段的开始/结束（带实例 ID、第几次）
    ///   - `MapSectionPlainCity.SpecialGenerateSection`  平原城分段（异常就是它抛的）
    ///   - `ShufflingExtension.Shuffle&lt;T&gt;`（闭合泛型，逐类型）  洗牌的开始/结束（带 list.Count、rng 类型）
    ///
    /// 注意：临时对象用 `__result` 捕获前先判断 null；异常一律 `return __exception` 原样抛回，
    /// 探针不许吞异常、不许改返回值。
    /// </summary>
    internal static class MapGenProbe
    {
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic |
                                         BindingFlags.Instance | BindingFlags.Static |
                                         BindingFlags.DeclaredOnly;

        /// <summary>同一个实例第几次进来（Unity 实例 ID → 次数）。</summary>
        private static readonly Dictionary<int, int> _runs = new Dictionary<int, int>();

        private static int _installed;

        internal static void Install(Harmony harmony)
        {
            if (Environment.GetEnvironmentVariable("DICE_COOP_MAPPROBE") == "0") return;

            var asm = StaticReferences.GameAssembly();
            if (asm == null) return;

            var sec = asm.GetType("World.ChapterMapGenerator.MapSectionGenerator.MapSectionBase", false);
            var city = asm.GetType("World.ChapterMapGenerator.MapSectionGenerator.PlainSection.MapSectionPlainCity", false);
            var shuf = asm.GetType("Utilities.ShufflingExtension", false);

            Try(harmony, sec, "GenerateSection", new HarmonyMethod(M("SectionPre")), new HarmonyMethod(M("SectionPost")), "MapSectionBase.GenerateSection");
            Try(harmony, city, "SpecialGenerateSection", new HarmonyMethod(M("CityPre")), new HarmonyMethod(M("CityPost")), "MapSectionPlainCity.SpecialGenerateSection");

            if (shuf != null)
            {
                // 只挂闭合泛型：开放泛型 `Shuffle<T>` 挂不上（IL Compile Error，见 HANDOFF 0.4.9 A 节）。
                ShuffleType(harmony, shuf, asm, "World.NewMap.MapNode");
                ShuffleType(harmony, shuf, asm, "World.NewMap.Node");
            }

            ScanPools(harmony, asm);

            DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] ✔ 已装（" + _installed + " 处）");
        }

        /// <summary>
        /// 「卡死点」直击（0.4.6.6）。
        ///
        /// 反编译事实：`MapSectionPlainCity.SpecialGenerateSection` 全文只做两件事 ——
        /// 建一个节点类型池（`AddElement(type, 权重)` 共 7 个），然后 `for i in 0..Count-1`
        /// 逐个 `PopRandomElement()`。**它自己不可能卡**（有界循环）。
        /// `MapSectionBase.GenerateSection` 也只做「遍历子物体 + 调 SpecialGenerateSection」，同样有界。
        /// 所以 18:20:38 那次"洗牌正常返回之后再也不回来"，只可能落在池子那两个方法里面。
        ///
        /// 这两个方法的声明类型在 IL 里显示成 `?::`（解析不出来），所以这里**运行时按名字扫**：
        /// 全程序集里所有叫 `PopRandomElement` / `AddElement` 的方法，进出各打一行，
        /// 顺带把池子里每个集合的剩余数量打出来。卡住时最后一行就停在"进入"而没有"返回"。
        /// </summary>
        private static void ScanPools(Harmony h, Assembly asm)
        {
            int patched = 0;
            try
            {
                foreach (var t in asm.GetTypes())
                {
                    if (t == null) continue;
                    MethodInfo[] ms;
                    try { ms = t.GetMethods(All | BindingFlags.Instance | BindingFlags.Static); }
                    catch { continue; }

                    foreach (var m in ms)
                    {
                        if (m.Name != "PopRandomElement" && m.Name != "AddElement") continue;
                        if (m.IsAbstract || m.ContainsGenericParameters) continue;
                        if (m.GetMethodBody() == null) continue;
                        try
                        {
                            h.Patch(m,
                                prefix: new HarmonyMethod(M("PoolPre")),
                                postfix: new HarmonyMethod(M("PoolPost")));
                            patched++;
                        }
                        catch (Exception e)
                        {
                            DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 挂 " + t.Name + "." + m.Name + " 失败：" + e.Message);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 扫池子方法失败：" + e.Message);
            }

            // ★ 闭合泛型补扫（0.4.6.7）：`PoolElement<T>` 是泛型类型，开放定义上的方法
            //   `ContainsGenericParameters == true`，上面的循环会把它们全部跳过（实测 0 处）。
            //   这里先把类型用 `World.NodeType` 闭合，再挂 —— 崩溃栈里跑的就是这一份闭合实例。
            try
            {
                var poolDef = asm.GetType("Utilities.DitwUtil+PoolElement`1", false);
                var nodeType = asm.GetType("World.NodeType", false);
                if (poolDef == null) DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 找不到 PoolElement`1");
                else if (nodeType == null) DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 找不到 World.NodeType");
                else
                {
                    var closedPool = poolDef.MakeGenericType(nodeType);
                    foreach (var m in closedPool.GetMethods(All | BindingFlags.Instance | BindingFlags.Static))
                    {
                        if (m.Name != "PopRandomElement" && m.Name != "AddElement") continue;
                        if (m.ContainsGenericParameters || m.GetMethodBody() == null) continue;
                        try
                        {
                            h.Patch(m,
                                prefix: new HarmonyMethod(M("PoolPre")),
                                postfix: new HarmonyMethod(M("PoolPost")));
                            patched++;
                            DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] 池子已挂：" + closedPool.Name + "." + m.Name);
                        }
                        catch (Exception e)
                        {
                            DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 挂 " + closedPool.Name + "." + m.Name + " 失败：" + e.Message);
                        }
                    }

                    var elementDef = closedPool.GetNestedType("Element`1", All);
                    var shuffleType = asm.GetType("Utilities.ShufflingExtension", false);
                    if (elementDef != null && shuffleType != null)
                    {
                        var closedElement = elementDef.MakeGenericType(nodeType);
                        var randDef = shuffleType.GetMethod("Random", All | BindingFlags.Public | BindingFlags.Static);
                        if (randDef != null)
                        {
                            var randClosed = randDef.MakeGenericMethod(closedElement);
                            h.Patch(randClosed,
                                prefix: new HarmonyMethod(M("RandPre")),
                                postfix: new HarmonyMethod(M("RandPost")));
                            patched++;
                            DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] 崩溃点已挂：" + randClosed);
                        }
                        else DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 找不到 ShufflingExtension.Random");
                    }
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 闭合泛型扫描失败：" + e.Message);
            }

            if (patched == 0) DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 一个池子方法都没找到（PopRandomElement/AddElement）");
            else
            {
                _installed += patched;
                DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] 池子取元素已挂 " + patched + " 处（卡死就看这里最后一行的「进入」）");
            }
        }

        private static void PoolPre(object __instance, MethodBase __originalMethod, object[] __args)
        {
            try
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] " + __originalMethod.Name + " 进入 参数=" + Args(__args) + " 池=" + Dump(__instance));
            }
            catch { }
        }

        /// <summary>崩溃点 `ShufflingExtension.Random&lt;Element&lt;NodeType&gt;&gt;` 的进/出探针（只打日志）。</summary>
        private static int _randCalls;

        private static FieldInfo _rngFieldCached;
        private static bool _rngFieldTried;

        private static FieldInfo RngField()
        {
            if (_rngFieldTried) return _rngFieldCached;
            _rngFieldTried = true;
            try
            {
                var t = StaticReferences.GameAssembly()?.GetType("Utilities.ShufflingExtension", false);
                if (t != null) _rngFieldCached = t.GetField("rng", All | BindingFlags.Public | BindingFlags.Static);
            }
            catch { }
            return _rngFieldCached;
        }

        private static void RandPre()
        {
            _randCalls++;
            try
            {
                var sb = new System.Text.StringBuilder("[Coop][图探针] 池子取元素 #");
                sb.Append(_randCalls);
                var f = RngField();
                if (f != null)
                {
                    var rng = f.GetValue(null);
                    sb.Append(" rng=").Append(rng == null ? "null" : rng.GetType().Name);
                    if (rng != null)
                    {
                        sb.Append(" 代号=").Append(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(rng));
                        sb.Append(" 代龄=").Append(GC.GetGeneration(rng));
                    }
                }
                DiceCoopPlugin.Log?.LogInfo(sb.ToString());
            }
            catch { }
        }

        private static void RandPost()
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] 池子取元素 #" + _randCalls + " 返回");
        }

        private static void PoolPost(object __instance, MethodBase __originalMethod, object __result)
        {
            try
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] " + __originalMethod.Name + " 返回 " + (__result == null ? "null" : __result.ToString()) + " 池=" + Dump(__instance));
            }
            catch { }
        }

        private static string Args(object[] a)
        {
            if (a == null || a.Length == 0) return "()";
            var parts = new string[a.Length];
            for (int i = 0; i < a.Length; i++) parts[i] = a[i] == null ? "null" : a[i].ToString();
            return "(" + string.Join(",", parts) + ")";
        }

        /// <summary>把对象里所有集合字段的剩余数量打成一行（最多 6 个字段，避开大对象）。</summary>
        private static string Dump(object o)
        {
            if (o == null) return "null";
            try
            {
                var sb = new System.Text.StringBuilder();
                int n = 0;
                foreach (var f in o.GetType().GetFields(All | BindingFlags.Instance | BindingFlags.Static))
                {
                    if (n >= 6) break;
                    object v;
                    try { v = f.GetValue(f.IsStatic ? null : o); } catch { continue; }
                    if (v == null) continue;

                    int count = -1;
                    var col = v as ICollection;
                    if (col != null) count = col.Count;
                    else
                    {
                        var p = v.GetType().GetProperty("Count");
                        if (p != null) { try { count = Convert.ToInt32(p.GetValue(v, null)); } catch { } }
                    }
                    if (count < 0) continue;
                    sb.Append(f.Name).Append("=").Append(count).Append(' ');
                    n++;
                }
                return sb.Length == 0 ? "-" : sb.ToString().Trim();
            }
            catch { return "?"; }
        }

        private static MethodInfo M(string name) { return typeof(MapGenProbe).GetMethod(name, All | BindingFlags.Static); }

        private static void Try(Harmony h, Type t, string name, HarmonyMethod pre, HarmonyMethod post, string label)
        {
            if (t == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 找不到类型：" + label);
                return;
            }
            try
            {
                var m = t.GetMethod(name, All, null, Type.EmptyTypes, null);
                if (m == null || m.GetMethodBody() == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 找不到方法：" + label);
                    return;
                }
                h.Patch(m, prefix: pre, finalizer: post);
                _installed++;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 挂 " + label + " 失败：" + e.Message);
            }
        }

        /// <summary>`ShufflingExtension.Shuffle&lt;T&gt;(IList&lt;T&gt;)` 的闭合版本。</summary>
        private static void ShuffleType(Harmony h, Type shuffler, Assembly asm, string elementName)
        {
            try
            {
                var elem = asm.GetType(elementName, false);
                if (elem == null) return;

                MethodInfo open = null;
                foreach (var m in shuffler.GetMethods(All | BindingFlags.Static))
                {
                    if (m.Name != "Shuffle" || !m.IsGenericMethodDefinition) continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 1) { open = m; break; }
                }
                if (open == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 找不到 Shuffle<T>");
                    return;
                }

                var closed = open.MakeGenericMethod(elem);
                h.Patch(closed, prefix: new HarmonyMethod(M(nameof(ShufflePre))),
                              finalizer: new HarmonyMethod(M(nameof(ShufflePost))));
                _installed++;
                DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] 洗牌已挂：" + elementName);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 挂洗牌 " + elementName + " 失败：" + e.Message);
            }
        }

        // ---- 探针本体 -------------------------------------------------------

        private static int Bump(object instance)
        {
            int id = instance == null ? 0 : instance.GetHashCode();
            int n;
            _runs.TryGetValue(id, out n);
            n++;
            _runs[id] = n;
            return n;
        }

        private static void SectionPre(object __instance) { Note("分段", __instance, "开始"); }
        private static void SectionPost(object __instance, Exception __exception) { Note("分段", __instance, __exception == null ? "结束" : "异常"); }
        private static void CityPre(object __instance) { Note("平原城", __instance, "开始"); }
        private static void CityPost(object __instance, Exception __exception) { Note("平原城", __instance, __exception == null ? "结束" : "异常"); }

        private static void Note(string who, object instance, string what)
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] " + who + "#" + (instance == null ? -1 : instance.GetHashCode()) +
                                        " 第" + Bump(instance) + "次 " + what);
        }

        private static void ShufflePre(object __0)
        {
            string rngType = RandPin.CurrentRngType();
            object list = __0;
            int count = -1;
            try
            {
                var p = list == null ? null : list.GetType().GetProperty("Count");
                if (p != null) count = Convert.ToInt32(p.GetValue(list, null));
            }
            catch { }
            DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] 洗牌开始 count=" + count + " rng=" + rngType +
                                        " 窗口=" + (RandPin.PinnedNow ? "开" : "关"));
        }

        private static void ShufflePost(Exception __exception)
        {
            if (__exception == null)
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][图探针] 洗牌结束（正常）");
            }
            else
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][图探针] 洗牌抛异常：" + __exception.GetType().Name + " " + __exception.Message);
            }
        }
    }
}
