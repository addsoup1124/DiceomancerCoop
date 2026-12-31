using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **商店进不去的真正病灶：`StoreInitialize` 里那句 `welcomeDialogue.Random()` 抛异常。**
    ///
    /// ── 实证（用户贴的完整托管栈）────────────────────────────────────
    /// <code>
    /// InvalidOperationException: Enumeration already finished
    ///   System.Array+InternalEnumerator`1[T].get_Current
    ///   Utilities.ShufflingExtension.Random[T](IList[T] list)      ← 就是 list[rng.Next(list.Count)]
    ///   Store.StoreManager.StoreInitialize()
    ///   Utilities.GameManager.TransitToStore()
    ///   Command.CommandTransitToSpecificScene.Execute()
    ///   Command.PlayerCommandHandler.ExecuteNewCommand()           ← 异步命令 faulted
    /// </code>
    /// 于是两种表象都是它：
    ///   · 主机：`命令队列已经忙了 20 秒以上（CommandTransitToSpecificScene, CommandSceneTransitAnimation,
    ///     CommandWorldPhase）` —— 队首那条命令的 UniTask faulted，永远不回来；
    ///   · 客机：主线程卡在 `OrderBook.ExecuteNewCommand（解队）`，Unity 再写崩溃转储。
    ///
    /// 位置也对得上：`StoreInitialize` 的 IL 里唯一一次 `Random&lt;T&gt;` 就是
    /// `welcomeDialogue.Random()`（IL_0077，结果直接喂给 `ShowStoreDialogue(dialogue, 6)`）。
    /// 也就是说 —— **整个商店初始化都跑完了，只差最后那句"欢迎语挑一句"**。
    ///
    /// ── 为什么不直接吞掉 ────────────────────────────────────────────
    /// 早先版本吞掉整个 `StoreInitialize` 的异常，得到的是**半初始化**（用户看到过俄语界面）。
    /// 但那次吞的是"本地化表还没加载完"之类的**早期**异常。这里抛出的位置在**最后一步**，
    /// 前面的商品/骰子/遗物/价格全都已经生成好了（日志里 11 个种子 + `关闭商店窗口` 都正常）。
    ///
    /// 所以这里做得比"吞"更精确：**接住这一条异常，然后自己把被跳过的那一步补上** ——
    /// 用同一个 `welcomeDialogue` 列表里**第 0 句**（确定、不随机）调一次 `ShowStoreDialogue`。
    /// 结果等于：商店完整打开，只是欢迎语固定为第一句。
    ///
    /// 只接 `InvalidOperationException` 且消息里带 `Enumeration already finished` 的那一种，
    /// 其它异常原样抛出（不做"万能吞"）。急停：`DICE_COOP_STOREWELCOME=0`。
    /// </summary>
    internal static class StoreWelcomeFix
    {
        private static readonly bool Disabled =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_STOREWELCOME"), "0", StringComparison.Ordinal);

        private static bool _installed;
        private static bool _failed;
        private static int _caught;
        private static int _repaired;

        private static FieldInfo _welcomeField;      // StoreManager.welcomeDialogue
        private static MethodInfo _showDialogue;     // StoreManager.ShowStoreDialogue(DialogueSo, int)
        private static bool _transitPatched;
        private static int _transitCaught;

        /// <summary>
        /// **命令边界隔离**：给 `CommandTransitToSpecificScene/&lt;Execute&gt;d__N::MoveNext` 挂 finalizer。
        ///
        /// 为什么必须在这一层再兜一次：`StoreInitialize` 那层的 finalizer 只能接住"从它自己体内抛出来"的异常；
        /// 只要有一条从别处冒出来（或者被 UniTask 包成 faulted 状态），队首命令就永远不返回 ——
        /// 主机"命令队列永久忙 20 秒+"、客机"主线程卡死在解队"，两种表象都是它。
        ///
        /// 一个**表现层**的异常不该有"让整局卡死"的权力，所以这里只接那一类（枚举器已结束），
        /// 接住后让这条 async 命令**正常完成**，队列继续跑。其它异常原样抛出。
        /// </summary>
        private static void PatchTransitCommand(Harmony harmony)
        {
            try
            {
                var t = StaticReferences.GameAssembly()?.GetType("Command.CommandTransitToSpecificScene");
                if (t == null) return;

                var fin = new HarmonyMethod(typeof(StoreWelcomeFix).GetMethod(
                    nameof(CatchTransit), BindingFlags.Static | BindingFlags.NonPublic));

                foreach (var nested in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (nested == null) continue;
                    if (!nested.Name.StartsWith("<Execute>d__", StringComparison.Ordinal)) continue;

                    var moveNext = nested.GetMethod("MoveNext",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                        BindingFlags.DeclaredOnly);
                    if (moveNext == null) continue;

                    harmony.Patch(moveNext, finalizer: fin);
                    _transitPatched = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][商店] 命令边界隔离已挂上：" +
                                                t.Name + "/" + nested.Name + "::MoveNext");
                    return;
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 命令边界隔离挂不上（不影响欢迎语那层）：" + e.Message);
            }
        }

        /// <summary>`CommandTransitToSpecificScene.Execute()` 的 finalizer：只接"枚举器已结束"，其它原样抛。</summary>
        private static Exception CatchTransit(Exception __exception)
        {
            if (__exception == null) return null;
            if (Disabled) return __exception;
            if (!IsEnumerationAlreadyFinished(__exception)) return __exception;

            _transitCaught++;
            DiceCoopPlugin.Log?.LogError(
                "[Coop][商店] ⚠ 进场景命令抛了「" + __exception.GetType().Name + "：" + __exception.Message +
                "」（第 " + _transitCaught + " 次）→ 在命令边界接住，**队列继续**（否则就是 20 秒+ 永久忙）");
            var st = __exception.StackTrace;
            if (!string.IsNullOrEmpty(st) && _transitCaught <= 2)
            {
                var lines = st.Split('\n');
                int n = Math.Min(lines.Length, 8);
                for (int i = 0; i < n; i++)
                    DiceCoopPlugin.Log?.LogError("[Coop][商店]   " + lines[i].Trim());
            }
            return null;   // 吞掉 → UniTask 正常完成 → 队首能返回 → 队列不死
        }

        /// <summary>
        /// **把 `ShufflingExtension.Random&lt;DialogueSo&gt;` 这个闭合实例整个换掉**。
        ///
        /// 为什么必须做到这一层：
        ///   · 崩溃是**原生**的（`0xC0000005` + `params[0]=8` 执行越权），栈顶正是 `Random&lt;T_REF&gt;`，
        ///     由 `DMD&lt;StoreInitialize&gt;` 直接调用 —— 也就是 `welcomeDialogue.Random()` 那一句；
        ///   · finalizer 只能接**托管异常**，接不住原生崩，所以"在边界兜住"对它无效；
        ///   · `Random<T>` 是泛型方法，**打开放泛型**会 `IL Compile Error`（上一版日志里那条），
        ///     必须 `MakeGenericMethod(元素类型)` 打**闭合实例**。
        ///
        /// 元素类型不靠猜：`StoreManager.welcomeDialogue` 的字段类型就是 `List&lt;DialogueSo&gt;`，
        /// 从 `FieldInfo.FieldType.GetGenericArguments()[0]` 直接取。
        ///
        /// 换掉之后的语义：**取第 0 句**（确定、不随机）。商店的欢迎语本来就是"随便挑一句"，
        /// 固定第 0 句在体验上没有区别，但**再也不会碰 `rng`** —— 那一下正是崩的地方。
        /// </summary>
        private static void PatchClosedRandom(Harmony harmony)
        {
            if (Disabled) return;

            try
            {
                var asm = StaticReferences.GameAssembly();
                var shuf = asm?.GetType("Utilities.ShufflingExtension");
                if (shuf == null) return;

                MethodInfo open = null;
                foreach (var m in shuf.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (!string.Equals(m.Name, "Random", StringComparison.Ordinal)) continue;
                    if (!m.IsGenericMethodDefinition) continue;
                    if (m.GetGenericArguments().Length != 1) continue;
                    if (m.GetParameters().Length != 1) continue;
                    open = m;
                    break;
                }
                if (open == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 找不到开放的 Random<T>，闭合实例补丁跳过");
                    return;
                }

                Type elem = null;
                if (_welcomeField != null)
                {
                    var ft = _welcomeField.FieldType;
                    if (ft.IsGenericType && ft.GetGenericArguments().Length == 1)
                        elem = ft.GetGenericArguments()[0];
                    else if (ft.IsArray)
                        elem = ft.GetElementType();
                }
                if (elem == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 推不出 welcomeDialogue 的元素类型，闭合实例补丁跳过");
                    return;
                }

                // ★ 2026-10-21 22:5x（用户："我无法保证下一次还是正常的"）：
                //   只修 `welcomeDialogue` 是不够的 —— 商店里还有 `cheatPriceDialogue`（钱不够点买）、
                //   `changeMoneyThenCanBuyNoGoodsDialogue`、`leaveDialogue` 等，**同一句 `Random<T>`**。
                //   用户这次没触发到它们，下次可能就触发。所以把 `StoreManager` 里**所有 Dialogue 类型的列表**
                //   全部按闭合实例换掉，并把覆盖清单打出来 —— 覆盖了哪些是看得见的，不靠"我觉得"。
                var done = new List<string>();
                var seen = new HashSet<Type>();
                seen.Add(elem);

                var storeType = _welcomeField.DeclaringType;
                if (storeType != null)
                {
                    foreach (var f in storeType.GetFields(BindingFlags.Instance | BindingFlags.Public |
                                                          BindingFlags.NonPublic))
                    {
                        Type e = null;
                        var ft = f.FieldType;
                        if (ft.IsGenericType && ft.GetGenericArguments().Length == 1) e = ft.GetGenericArguments()[0];
                        else if (ft.IsArray) e = ft.GetElementType();
                        if (e == null || e == elem) continue;
                        if ((e.Name ?? "").IndexOf("Dialogue", StringComparison.Ordinal) < 0) continue;
                        if (!seen.Add(e)) continue;
                        try
                        {
                            var c2 = open.MakeGenericMethod(e);
                            var p2 = typeof(StoreWelcomeFix).GetMethod(nameof(SafePick),
                                BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(e);
                            harmony.Patch(c2, prefix: new HarmonyMethod(p2));
                            done.Add(e.Name);
                        }
                        catch (Exception ex)
                        {
                            DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 换 Random<" + e.Name + "> 失败：" + ex.Message);
                        }
                    }
                }

                var closed = open.MakeGenericMethod(elem);
                var pre = typeof(StoreWelcomeFix).GetMethod(nameof(SafePick),
                    BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(elem);
                harmony.Patch(closed, prefix: new HarmonyMethod(pre));

                DiceCoopPlugin.Log?.LogInfo("[Coop][商店] ✔ 已换掉 Random<" + elem.Name + ">" +
                    (done.Count > 0 ? " 以及 " + string.Join("/", done.ToArray()) : "") +
                    "（商店里所有 Dialogue 抽取都改成取第 0 句）：不再访问 rng，原生崩那一跳被彻底绕开");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 闭合实例补丁失败：" + e.Message);
            }
        }

        /// <summary>闭合后的前缀：取第 0 句（列表为空给 default），不读 `rng`、不抛异常。</summary>
        private static bool SafePick<T>(System.Collections.Generic.IList<T> list, ref T __result)
        {
            try
            {
                if (list != null && list.Count > 0) __result = list[0];
                else __result = default(T);
            }
            catch { __result = default(T); }
            _closedPicked++;
            if (_closedPicked <= 5)
                DiceCoopPlugin.Log?.LogInfo("[Coop][商店] welcomeDialogue.Random() 已被接管：取第 0 句（第 " +
                                            _closedPicked + " 次）");
            return false;   // 不执行原方法
        }

        private static int _closedPicked;

        private static bool IsEnumerationAlreadyFinished(Exception e)        {
            if (e == null) return false;
            if (!(e is InvalidOperationException)) return false;
            return (e.Message ?? "").IndexOf("Enumeration already finished",
                StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static void Install(Harmony harmony)
        {
            if (_installed || _failed) return;
            if (Disabled)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] DICE_COOP_STOREWELCOME=0 → 不接管欢迎语那一步");
                return;
            }

            _installed = true;
            try
            {
                var t = StaticReferences.GameAssembly()?.GetType("Store.StoreManager");
                if (t == null) { _failed = true; DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 找不到 StoreManager"); return; }

                _welcomeField = t.GetField("welcomeDialogue",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                                               BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!string.Equals(m.Name, "ShowStoreDialogue", StringComparison.Ordinal)) continue;
                    if (m.GetParameters().Length != 2) continue;
                    _showDialogue = m;
                    break;
                }

                MethodInfo target = null;
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                                               BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!string.Equals(m.Name, "StoreInitialize", StringComparison.Ordinal)) continue;
                    if (m.IsAbstract) continue;
                    target = m;
                    break;
                }
                if (target == null) { _failed = true; DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 找不到 StoreInitialize"); return; }

                var fin = new HarmonyMethod(typeof(StoreWelcomeFix).GetMethod(
                    nameof(Catch), BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(target, finalizer: fin);

                // ── 第二层：**命令边界**的异常隔离 ─────────────────────────
                //   上面那层接不住的时候（比如异常从别的入口抛出来），这条 async 命令一旦 faulted，
                //   队首就永远不返回 → 主机"命令队列永久忙"、客机"主线程卡死在解队"。
                //   一个表现层的异常不该有这个权力，所以在这一层再兜一次：
                //   只接"枚举器已结束"这一条，接住后让 UniTask **正常完成**，队列继续跑。
                PatchTransitCommand(harmony);

                // ── 第三层（真正止血的一层）：**把 `welcomeDialogue.Random()` 那句话整个换掉** ──
                //   原生崩溃（`0xC0000005` 执行越权）就发生在它里面，finalizer 接不住原生崩。
                //   `Random<T>` 是泛型方法，打补丁必须打**闭合实例**（`Random<DialogueSo>`）；
                //   开放泛型那次的 `IL Compile Error` 正是这么来的。
                //   元素类型从字段元数据拿（`welcomeDialogue` 的字段类型），不靠猜。
                PatchClosedRandom(harmony);

                DiceCoopPlugin.Log?.LogInfo("[Coop][商店] ✔ 已接管「欢迎语」那一步：" +
                                            "welcomeDialogue=" + (_welcomeField != null ? "OK" : "✘") +
                                            " / ShowStoreDialogue(2参)=" + (_showDialogue != null ? "OK" : "✘") +
                                            "（接住 Enumeration already finished 后自己补一句欢迎语）" +
                                            "；命令边界隔离=" + (_transitPatched ? "OK" : "✘"));
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 接管欢迎语失败：" + e.Message);
            }
        }

        /// <summary>
        /// `StoreInitialize` 的 finalizer：只接"枚举器已结束"这一条，接住后自己补欢迎语，其它异常原样抛出。
        /// </summary>
        private static Exception Catch(object __instance, Exception __exception)
        {
            if (__exception == null) return null;
            if (Disabled) return __exception;

            bool isEnumeration = IsEnumerationAlreadyFinished(__exception);

            // 不是那一条：原样抛（绝不做万能吞，半初始化的教训在 StoreGuard.cs 里）
            if (!isEnumeration) return __exception;

            _caught++;
            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][商店] 接住「欢迎语挑一句」那一步的异常（第 " + _caught + " 次）：" +
                __exception.GetType().Name + "：" + __exception.Message +
                " —— 商品/骰子/遗物已经生成完，我们自己补欢迎语");

            try
            {
                if (__instance != null && _welcomeField != null && _showDialogue != null)
                {
                    var list = _welcomeField.GetValue(__instance) as IList;
                    if (list != null && list.Count > 0)
                    {
                        // 第 0 句：确定、不随机（随机那一跳就是崩的那一跳，这里必须绕开）
                        object first = list[0];
                        if (_showDialogue.GetParameters()[1].ParameterType == typeof(int))
                            _showDialogue.Invoke(__instance, new object[] { first, 6 });
                        else
                            _showDialogue.Invoke(__instance, new object[] { first, (byte)6 });

                        _repaired++;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][商店] 已补上欢迎语（第 0 句），商店继续打开");
                    }
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 补欢迎语失败（商店仍会打开，只是没有欢迎语）：" + e.Message);
            }

            return null;   // 吞掉这一条：后面的收尾（BGM 等）是纯表现，缺了不影响商店能用
        }

        internal static string Summary()
        {
            return "[Coop][商店] 欢迎语兜底：接住 " + _caught + " 次，补上 " + _repaired + " 次";
        }
    }
}
