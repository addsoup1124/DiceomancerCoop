using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **商店生成窗口**：进商店时把"抽商品用的种子"接管成确定值，并把这个窗口里
    /// 唯一被我们改过的随机源（`ShufflingExtension.rng`）换成一个刚造出来的普通 `System.Random`。
    ///
    /// ── 为什么这么改（2026-10-21 22:0x，有 dmp 实证）───────────────────────
    ///
    /// 现场：`TransitToStore → StoreManager.StoreInitialize` 在 `Debug.Log(种子)` 之后立刻**原生崩溃**
    /// （客机则是命令队列永久 20 秒+）。`crash.dmp` 的异常记录：
    /// <code>
    /// exception code : 0xC0000005 (ACCESS_VIOLATION)
    /// params         : [8, 0x245E8F6A610]      ← 8 = EXECUTE：试图"执行"这段地址
    /// 管理栈          : Utilities.ShufflingExtension.Random&lt;T_REF&gt;(IList&lt;T_REF&gt;)
    ///                   (wrapper dynamic-method) Store.StoreManager::StoreInitialize
    /// </code>
    /// 而 `Random<T>` 的方法体（IL 实录）只有三个虚调用：
    /// <code>
    /// IL_0000 ldarg.0 ; IL_0001 ldsfld rng ; IL_0006 ldarg.0 ; IL_0007 callvirt get_Count
    /// IL_000C callvirt System.Random::Next(int) ; IL_0011 callvirt get_Item ; ret
    /// </code>
    /// 即 `list[rng.Next(list.Count)]`。`list` 是游戏自己的 `welcomeDialogue`（探针实测 count=4），
    /// **`rng` 是全场唯一被我们写过的静态字段**。"跳到堆上执行"正是 `callvirt` 拿到一个
    /// 不可用对象（对象头/vtable 里的代码指针是垃圾）时的典型症状。
    ///
    /// 结论与对策：`ShufflingExtension.rng` 在商店里必须是"一个刚造出来、类型正确的普通
    /// System.Random"，不许是历史遗留对象、不许是我们的子类、不许是 null。
    /// （配套改动见 `RandPin.RestoreShuffler` / `RandPin.Tick`：窗口外一律装新的。）
    ///
    /// ── 顺带做掉的第二件事：股票种子 ─────────────────────────────────────
    /// `StoreManager.GenerateCards` 的种子来自
    /// `World.WorldRandomSeedUtil.GetMapNodeUniqueSeed()`（实测值 `38165051`），
    /// 而那个静态计数器在 `RandPin.BeginGeneration` 里被我们清零过 ——
    /// 于是商店抽卡依赖了一个"被我们动过"的量。这里在窗口内把它接管成
    /// 「节点压缩下标 × 1000 + 座位号 × 37 + 1」这种**确定、且两端各自不同**的值
    /// （用户口径：商店不共享，各看各的）。
    ///
    /// 覆盖点是 `RandomRedirect.cs` 里**已经挂好的** `GetMapNodeUniqueSeed` 前缀
    /// （`RandomTapeHooks.UniqueSeedPre` 先问 `StoreSeed.Active`），所以这里**不新增任何补丁**，
    /// 只加一个 `StoreManager.ShowGoods` 的窗口开关。
    ///
    /// 急停：`DICE_COOP_STORESEED=0`。
    /// </summary>
    internal static class StoreSeed
    {
        private static readonly bool Disabled =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_STORESEED"), "0", StringComparison.Ordinal);

        private static bool _installed;
        private static bool _failed;

        /// <summary>嵌套深度（`ShowGoods` 理论上不嵌套，但异常路径可能重入，按计数处理）。</summary>
        private static int _depth;

        /// <summary>窗口基种子（一次窗口内不变）。</summary>
        private static int _base = 1;

        /// <summary>窗口内第几次取 `GetMapNodeUniqueSeed`。</summary>
        private static int _counter;

        private static int _windows;
        private static int _seedsTotal;

        /// <summary>窗口是否打开 —— `RandomTapeHooks.UniqueSeedPre` 用它决定要不要接管。</summary>
        internal static bool Active { get { return _depth > 0; } }

        internal static int BaseSeed { get { return _base; } }

        /// <summary>窗口内 `GetMapNodeUniqueSeed()` 的替代返回值：确定、递增、小范围。</summary>
        internal static int NextValue()
        {
            _counter++;
            _seedsTotal++;
            int v = unchecked(_base + _counter * 41);
            if (_counter <= 16)
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][商店] 种子 #" + _counter + " = " + v +
                                            "（基 " + _base + "，节点确定值）");
            }
            return v;
        }

        internal static void Install(Harmony harmony)
        {
            if (_installed || _failed) return;

            if (Disabled)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][商店] DICE_COOP_STORESEED=0 → 不接管商店种子/不换 rng（隔离实验）");
                return;
            }

            _installed = true;
            try
            {
                var t = StaticReferences.GameAssembly()?.GetType("Store.StoreManager");
                if (t == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][商店] ✘ 找不到 Store.StoreManager");
                    return;
                }

                var pre = new HarmonyMethod(typeof(StoreSeed).GetMethod(
                    nameof(Open), BindingFlags.Static | BindingFlags.NonPublic));
                var fin = new HarmonyMethod(typeof(StoreSeed).GetMethod(
                    nameof(CloseFinally), BindingFlags.Static | BindingFlags.NonPublic));

                int patched = 0;
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                                               BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m == null || m.IsAbstract) continue;
                    if (!string.Equals(m.Name, "ShowGoods", StringComparison.Ordinal)) continue;
                    try
                    {
                        // 只挂 prefix + finalizer（**不挂 postfix**）：finalizer 无论成功/异常都会跑，
                        // 用它收窗，永远不会漏关（这是"半初始化状态"的根，不能再来一次）。
                        harmony.Patch(m, prefix: pre, finalizer: fin);
                        patched++;
                    }
                    catch (Exception e)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 挂 ShowGoods 失败：" + e.Message);
                    }
                }

                if (patched == 0)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][商店] ✘ 没挂上 ShowGoods（商店种子仍是原版行为）");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][商店] ✔ 商店窗口已装（" + patched +
                                            " 个入口）：抽卡种子按「节点×1000+座位×37+1」接管，" +
                                            "并把 rng 换成全新的普通 System.Random");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 窗口装不上：" + e.Message);
            }
        }

        /// <summary>`StoreManager.ShowGoods` 前缀：开窗 + 固定种子 + 换一个干净的 rng。</summary>
        private static void Open()
        {
            try
            {
                _depth++;
                if (_depth > 1) return;

                _windows++;
                _counter = 0;

                int packed = -1;
                try { packed = PresenceSync.LocalNodeIndex(); } catch { }

                int seat = 0;
                try { seat = DiceCoopPlugin.LocalPeerIndex; } catch { }
                if (seat < 0) seat = 0;
                if (packed < 0) packed = 0;

                // 两端**各自不同**（座位号混进去），但同一座位每次进同一个商店是同一个值
                // （节点号决定）—— 刷新按钮的行为因此也可复现。
                _base = unchecked(packed * 1000 + seat * 37 + 1);

                DiceCoopPlugin.Log?.LogInfo("[Coop][商店] 打开商店窗口 #" + _windows +
                                            "：节点=" + (packed < 0 ? "未知" : PresenceSync.Describe(packed)) +
                                            " 座位=" + seat + " 基种子=" + _base);

                // 崩溃点就在这一跳：把 `ShufflingExtension.rng` 换成刚造出来的普通 Random。
                // `onlyIfInvalid: true` —— 已经是可用的 System.Random 就**不重写**这个字段：
                // 反射写静态字段可能没登记写屏障（见 `RandPin._rngRoot`），能不写就不写。
                RandPin.ForcePlainRandom(_base, true);

                // 二道兜底（见 `RandomPin`）：窗口内的 `Random<T>` 改用我们自己的随机源，
                // 连 `rng` 都不读 —— 万一上面那一跳仍然不可用，商店也不会崩。
                RandomPin.Reseed(_base);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][商店] 开窗失败：" + e.Message);
            }
        }

        /// <summary>
        /// Harmony finalizer：**只收窗，不吞异常**（返回原异常 → 该崩还是崩，但日志里能看到原因）。
        /// 之所以用 finalizer 而不是 postfix：`ShowGoods` 抛异常时 postfix 不会跑，窗口就永远开着，
        /// 之后所有 `GetMapNodeUniqueSeed` 都会被我们接管 —— 那就是"半初始化"。
        /// </summary>
        private static Exception CloseFinally(Exception __exception)
        {
            try
            {
                if (_depth > 0) _depth--;
                if (_depth == 0)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][商店] 关闭商店窗口：本次共接管 " + _counter +
                                                " 次节点种子（累计 " + _seedsTotal + " 次）" +
                                                (__exception == null ? "" : " ⚠ 期间有异常：" +
                                                    __exception.GetType().Name + "：" + __exception.Message));
                }
            }
            catch { }
            return __exception;
        }
    }
}
