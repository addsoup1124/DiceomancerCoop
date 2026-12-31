using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 把"不自己定种子"的随机入口固定下来（**这是地图两端不一致的真凶**）。
    ///
    /// IL 审计结论（`docs\MAP-RANDOM-AUDIT.md`）：
    /// - `Utilities.DitwUtil.Shuffle/GetRandomElement/RandomRange` 都会先
    ///   `UnityEngine.Random.InitState(seed)` → 给定种子就确定。
    /// - **但地图生成真正的随机源是第二个：`Utilities.ShufflingExtension`**
    ///   里的静态字段 `System.Random rng`，`.cctor` 里用 `new System.Random()`
    ///   （= 时间种子）构造，进程内只建一次。`UnityEngine.Random.InitState` 管不到它。
    ///   地图的分区生成（`Plain.GenerateChildrenSections`）、连线选择
    ///   （`MapSectionBase.GetRandomNodeInDirection`，经 `ConnectSection`）、
    ///   节点抽签（`PoolElement.PopRandomElement`、`GetRandomElements`）全走它。
    /// - 另有 `PoolElementWeight&lt;T&gt;.RandomByWeight()` 直接吃全局 `UnityEngine.Random.Range`
    ///   （城市/森林的逐格节点类型）。
    /// - `WorldRandomSeedUtil.GetMapNodeUniqueSeed()` = 种子 + 静态自增计数，
    ///   计数取决于生成前的调用次数，也必须清零。
    ///
    /// 修法：生成窗口内，每个地图生成方法进门时同时
    /// ① `UnityEngine.Random.InitState(派生值)` ② 重设 `ShufflingExtension.rng = new System.Random(派生值)`。
    /// 派生值 = 战役种子 + 调用序号，两端调用顺序一致 → 结果一致，且不受之前消耗了多少随机影响。
    ///
    /// 只在 `RandPin.Pinned` 为 true（即正在生成地图）时生效，其余时间行为完全不变。
    /// </summary>
    internal static class RandPin
    {
        private static bool _installed;
        private static int _counter;
        private static int _baseSeed;
        private static FieldInfo _shuffleRng;

        /// <summary>是否正处于"被固定"的生成窗口。</summary>
        internal static bool Pinned { get; private set; }

        /// <summary>`Utilities.ShufflingExtension.rng`（静态 System.Random，时间种子）。</summary>
        private static FieldInfo ShuffleRng
        {
            get
            {
                if (_shuffleRng != null) return _shuffleRng;
                try
                {
                    var t = StaticReferences.GameAssembly()?.GetType("Utilities.ShufflingExtension");
                    _shuffleRng = t?.GetField("rng", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                }
                catch { }
                return _shuffleRng;
            }
        }

        /// <summary>
        /// 静态 `ShufflingExtension.rng` 的写锁。
        ///
        /// **为什么要锁**：`Utilities.ShufflingExtension.Random&lt;T&gt;(IList&lt;T&gt;)` 的实现就是
        /// `list[rng.Next(list.Count)]`（23 字节，IL 实录），**战斗里也在用**（VFX 抽卡面动画：
        /// `AnimationManager.GenPlayAnimationInfoByAnimationInfo → GetStandardAnimationSos`）。
        /// 我们如果在生成窗口外、或者恰好在别人取数时把 `rng` 换掉，就会踩到共享静态状态。
        /// 所以：**只在生成窗口内（`Pinned`）写，且写的时候加锁**；窗口外一次都不碰。
        /// </summary>
        private static readonly object _rngLock = new object();

        /// <summary>被我们换掉之前，游戏自己那个 `System.Random` 实例（生成结束后原样还回去）。</summary>
        private static object _origRng;
        private static bool _origSaved;

        /// <summary>
        /// **隔离开关**：`DICE_COOP_RANDPIN=0` → 完全不去替换 `ShufflingExtension.rng`（不装 TapeRandom）。
        ///
        /// 为什么要它（2026-10-21 20:3x）：进商店的崩溃反复落在
        /// `Store.StoreManager.StoreInitialize() → Utilities.ShufflingExtension.Random&lt;T&gt;(list)`
        /// 这一条上，而那个方法就是 `list[rng.Next(list.Count)]` —— `rng` 是我们唯一会改的输入。
        /// 加了兜底 finalizer 之后，**有时不崩、有时又崩**（同一版 DLL），说明这不是"某个异常没被接住"，
        /// 而是更底层的东西（Mono 运行时/内联）在特定条件下炸。
        /// 所以给一个"完全不碰 rng"的开关，用它做一次干净的对照：
        ///   · 关掉之后商店稳定 → 问题确实来自"我们把 rng 换成了自己的子类"；
        ///   · 关掉之后商店照样崩 → 与我们无关，得往游戏本身/Mono 查。
        /// </summary>
        private static readonly bool Disabled =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_RANDPIN"), "0", StringComparison.Ordinal);

        /// <summary>把"第二个随机源"重设成给定的确定序列（只在生成窗口内生效）。</summary>
        private static void ReseedShuffler(int seed)
        {
            // 门闩：生成窗口外（战斗 / VFX / 主菜单 / 结算）**绝不写**
            if (!Pinned) return;

            // 隔离开关：完全不替换（见 Disabled 的注释）
            if (Disabled)
            {
                if (!_disabledLogged)
                {
                    _disabledLogged = true;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][定序] DICE_COOP_RANDPIN=0 → **不替换** ShufflingExtension.rng（隔离实验）；" +
                        "地图只用 UnityEngine.Random 的种子对齐");
                }
                return;
            }

            try
            {
                var f = ShuffleRng;
                // 换成我们自己的子类（`TapeRandom`），不是普通 `System.Random`：
                // 地图生成里 `ShufflingExtension.rng` 是个**静态字段里的对象**，
                // Harmony 挂方法体拦不到"谁在调它"，只有把这个对象换掉，
                // 四个取数入口（Next/Next(int)/Next(int,int)/NextDouble）才都落在磁带手里。
                if (f != null)
                {
                    lock (_rngLock)
                    {
                        if (!_origSaved) { _origRng = f.GetValue(null); _origSaved = true; }

                        // ★★ 2026-10-21 20:4x：**不再用我们自己的子类** ★★
                        //
                        // 以前这里是 `new TapeRandom(seed)` —— 一个 `System.Random` 的**子类**。
                        // 而进商店崩的调用链是
                        //   `StoreManager.StoreInitialize → ShufflingExtension.Random<T> → rng.Next(...)`，
                        // `rng` 就是这一个静态字段（我们唯一会改的输入）。反复出现"同一版 DLL 时而崩时而好"，
                        // 指向 Mono 对这个"被换过的子类实例"的处理，而不是某个异常。
                        //
                        // 但**地图一致性不能丢**（用户明确：地图不一致就背离了联机的意义）。
                        // 好消息是：一致性需要的只是"两端拿到同一条随机序列"，
                        // 而 `new System.Random(同一个种子)` **本来就是确定性的** ——
                        // 根本不需要子类，也不需要磁带。
                        //
                        // 所以：这里改成**普通 `System.Random(派生种子)`**。
                        //   · 确定性：保留（两端种子相同 ⇒ 序列相同）；
                        //   · `rng` 的类型：回到游戏自己的 `System.Random`，商店那条链不再遇到我们的子类。
                        // `TapeRandom` 类保留在文件里（`RandomTape` 的地图磁带仍用它录放别的随机源），
                        // 但**不再挂到 `ShufflingExtension.rng` 上**。
                        SetShuffler(f, seed);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 生成结束：把 `ShufflingExtension.rng` 换回一个**全新的普通 `System.Random`**。
        ///
        /// ★ 2026-10-21 21:4x：**不再把它"还原成原来那个对象"**（这是商店崩溃的关键改动）。
        ///
        /// 崩溃实证（`crash.dmp` 异常记录）：
        ///   `0xC0000005` 访问冲突，`params[0]=8` = **执行**越权，
        ///   故障地址 `0x00000245E8F6A610` 落在 Mono 堆（JIT 代码区附近）。
        ///   管理栈最内层是 `Utilities.ShufflingExtension.Random&lt;T_REF&gt;(IList&lt;T_REF&gt;)`，
        ///   而它的方法体只有三个虚调用：`list.get_Count` / `rng.Next(count)` / `list.get_Item`。
        ///   前两个接收者里，`list` 是游戏自己的列表（我们从不碰），
        ///   **`rng` 是我们唯一写过的那个静态字段** —— "跳到堆上"正是 vtable 里那个
        ///   代码指针不可用时的典型症状：`callvirt Next` 拿到的对象头不是有效的 `System.Random`。
        ///
        /// 也就是说：**"借出去再还回来"这个动作本身有风险** —— 还回去的是我们保存下来的一份
        /// 旧对象引用，它在 Mono 那边不一定还是可用的（多次生成 / 换章 / 我们的子类实例残留）。
        /// 既然这个静态字段的用途只是"给抽卡、VFX、商店取一个伪随机数"，而它在生成窗口内
        /// 完全由我们指定（`ReseedShuffler`），那么**窗口外没有任何理由必须是"原来那一个实例"**：
        /// 只要类型正确、状态有效，行为就和游戏自己的一样。
        ///
        /// 所以：窗口结束 → 装一个**新造的** `new System.Random(派生种子)`。
        /// 这一步彻底消灭了"静态字段里躺着一个来历不明的对象"这一整类故障。
        /// </summary>
        private static void RestoreShuffler()
        {
            try
            {
                var f = ShuffleRng;
                if (f == null) return;
                lock (_rngLock)
                {
                    object cur = null;
                    try { cur = f.GetValue(null); } catch { }
                    SetShuffler(f, NextPlainSeed());
                    _origSaved = false;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][定序] 生成结束，ShufflingExtension.rng 换成**全新** System.Random" +                        "（不再还原旧对象；原来是 " + (cur == null ? "null" : cur.GetType().Name) + "）");
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][定序] 换回 rng 失败：" + e.Message);
            }
        }

        private static int _plainSeedTicket;

        /// <summary>
        /// 我们写进 `ShufflingExtension.rng` 的那个对象的**强根**。
        ///
        /// ★ 2026-10-21 22:3x —— 商店崩溃的真正机理（第二次崩在同一处，签名完全一致）：
        ///   `crash.dmp`：`0xC0000005` + `params[0]=8`（执行越权），栈顶
        ///   `Utilities.ShufflingExtension.Random&lt;T_REF&gt;`，而日志显示**种子全部跑完、窗口已关**，
        ///   所以崩在 `StoreInitialize` 自己那句 `welcomeDialogue.Random()` = `list[rng.Next(count)]`。
        ///   可我们那时装进去的是**刚 new 出来的** `System.Random`，不可能是"旧对象"。
        ///
        ///   唯一说得通的：**通过 `FieldInfo.SetValue` 写进静态字段的新对象，Mono 没有登记写屏障**，
        ///   于是它只被一个"GC 看不见的引用"指着 → 增量 GC 把它当垃圾收掉 → 字段成了悬空指针
        ///   → 下一次 `callvirt Next` 跳到堆上 → 执行越权。
        ///   这也解释了为什么它**一直时好时坏**（看 GC 什么时候跑），
        ///   以及单人为什么从不出事（单人我们根本不写这个字段）。
        ///
        /// 修法：每写一次，就给我们写进去的那个对象加一个 `GCHandle` 强根（先加新的、再放旧的），
        /// 这样它**永远**在 GC 的根集里，跟写屏障有没有生效无关。
        /// </summary>
        private static System.Runtime.InteropServices.GCHandle _rngRoot;

        /// <summary>
        /// **第二道强根（2026-10-25）**：我们自己的普通静态字段。
        ///
        /// `_rngRoot`（GCHandle）是给那次"反射写静态字段"兜底的。但反射写进别人静态区的引用
        /// 到底有没有被 Mono 看见，取决于运行时实现细节；而**我们自己字段的赋值是普通 C# 赋值，
        /// 写屏障一定生效、GC 一定扫得到**。所以每次写 `ShufflingExtension.rng` 时同时把它挂在这里，
        /// 两个根互不依赖：任何一个生效，字段里那个对象就不会被收掉。
        ///
        /// 崩溃实证（`Crash_2026-10-25_102040919`，栈顶就是这一跳）：
        ///   `Utilities.ShufflingExtension.Random&lt;Element&lt;NodeType&gt;&gt;` ← `PoolElement&lt;NodeType&gt;.PopRandomElement()`
        ///   `Random&lt;T&gt;` 的方法体只有 `list[rng.Next(list.Count)]`；`list` 是刚 `ToArray()` 出来的
        ///   （活着的局部变量），所以唯一可能是 `rng` 那一跳的 `callvirt` 拿到了坏地址。
        /// </summary>
        internal static object KeepAliveRng;

        /// <summary>
        /// **唯一允许写 `ShufflingExtension.rng` 的地方**：写字段 + 给新对象加强根 + 释放旧的强根。
        /// 顺序是刻意的：先给新对象上根，再写字段，最后放旧根 —— 任何时刻都不会出现"字段里有引用、GC 看不见"的窗口。
        /// </summary>
        /// <summary>
        /// **总闸（0.4.6.7）**：`DICE_COOP_RNGWRITE=0` 时整支插件一次都不写 `ShufflingExtension.rng`。
        ///
        /// 存在的意义是**归因**，不是功能：崩溃点被转储钉死在
        /// `ShufflingExtension.Random&lt;Element&lt;NodeType&gt;&gt; → rng.Next()`，
        /// 而"GC 把我们的对象收掉"这个解释已经在 2026-10-21 的商店崩溃上用过一次 GCHandle 兜底，
        /// 现在又崩在同一处 —— 那就先用总闸把"我们写没写过这个字段"这一维彻底切开：
        /// 不写还崩 ⇒ rng 冤枉，别再往这儿修；不崩 ⇒ 问题就在这一跳，再上"单实例 + 内部重播种"。
        /// </summary>
        private static readonly bool NoRngWrite =
            Environment.GetEnvironmentVariable("DICE_COOP_RNGWRITE") == "0";

        private static bool _noWriteLogged;

        private static void SetShuffler(FieldInfo f, int seed)
        {
            if (f == null) return;

            if (NoRngWrite)
            {
                if (!_noWriteLogged)
                {
                    _noWriteLogged = true;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][定序] DICE_COOP_RNGWRITE=0 → 本局**完全不写** ShufflingExtension.rng（归因实验）");
                }
                return;
            }

            // ★ 2026-10-25 定案：**不再替换对象**，改成"就地重播种"。
            //
            // 归因实验（0.4.6.7）实证：`DICE_COOP_RNGWRITE=0`（一次都不写这个字段）时，
            // 「联机 → 退房 → 单人进图」不崩；写了就崩，崩点恒为
            // `ShufflingExtension.Random<Element<NodeType>> → rng.Next()`（callvirt 打到垃圾地址）。
            // 而且 GCHandle 强根 + 普通静态字段强根**都没能挡住** ⇒ 不是"对象被 GC 收掉"这么简单，
            // 是"字段里的对象被我们换过"这件事本身。
            //
            // 所以：字段里那个 `System.Random`（游戏 `.cctor` 自己 new 的）**从进程启动到退出都不换**，
            // 我们只重写它内部的 `_seedArray/_inext/_inextp` —— 等价于 `new System.Random(seed)`
            // 之后的状态，序列完全一致（两端种子相同 ⇒ 序列相同，联机一致性照旧）。
            object cur = null;
            try { cur = f.GetValue(null); } catch { return; }

            var r = cur as System.Random;
            if (r != null && ReseedInPlace(r, seed))
            {
                KeepAliveRng = r;
                return;
            }

            // 兜底：字段里没有可用实例（null / 类型不对 / 重写内部状态失败）→ 只能写一次，
            // 之后就一直固定在它上面，不再换。
            var fresh = new System.Random(seed);
            ReseedInPlace(fresh, seed);
            KeepAliveRng = fresh;
            if (_rngRoot.IsAllocated)
            {
                try { _rngRoot.Free(); } catch { }
            }
            _rngRoot = System.Runtime.InteropServices.GCHandle.Alloc(
                fresh, System.Runtime.InteropServices.GCHandleType.Normal);
            try { f.SetValue(null, fresh); } catch { }
            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][定序] ⚠ 字段里没有可用 System.Random，已写入一个固定实例（只此一次，之后不再换）");
        }

        private static FieldInfo _fSeedArray, _fInext, _fInextp;
        private static bool _reseedTried, _reseedWarned;

        /// <summary>
        /// 把 `System.Random` 的内部状态重写成 `new System.Random(seed)` 之后的等价状态。
        /// 参考实现（.NET Framework / Mono 一路沿用）：`_seedArray` 56 项 + `_inext=0` + `_inextp=21`。
        /// 字段名对不上就返回 false，由调用方走"写一次"的兜底。
        /// </summary>
        private static bool ReseedInPlace(System.Random r, int seed)
        {
            try
            {
                if (!_reseedTried)
                {
                    _reseedTried = true;
                    var t = typeof(System.Random);
                    const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                    _fSeedArray = t.GetField("_seedArray", F);
                    _fInext = t.GetField("_inext", F);
                    _fInextp = t.GetField("_inextp", F);
                    DiceCoopPlugin.Log?.LogInfo("[Coop][定序] 就地重播种字段：_seedArray=" +
                        (_fSeedArray != null) + " _inext=" + (_fInext != null) + " _inextp=" + (_fInextp != null));
                }
                if (_fSeedArray == null || _fInext == null || _fInextp == null) return false;

                _fSeedArray.SetValue(r, BuildSeedArray(seed));
                _fInext.SetValue(r, 0);
                _fInextp.SetValue(r, 21);
                return true;
            }
            catch (Exception e)
            {
                if (!_reseedWarned)
                {
                    _reseedWarned = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][定序] 就地重播种失败：" + e.Message);
                }
                return false;
            }
        }

        /// <summary>`System.Random(int)` 构造函数算出来的那个 56 项数组（与参考实现逐行等价）。</summary>
        private static int[] BuildSeedArray(int seed)
        {
            var arr = new int[56];
            int subtraction = (seed == int.MinValue) ? int.MaxValue : Math.Abs(seed);
            int mj = 161803398 - subtraction;
            arr[55] = mj;
            int mk = 1;
            for (int i = 1; i < 55; i++)
            {
                int ii = (21 * i) % 55;
                arr[ii] = mk;
                mk = mj - mk;
                if (mk < 0) mk += int.MaxValue;
                mj = arr[ii];
            }
            for (int k = 1; k < 5; k++)
            {
                for (int i = 1; i < 56; i++)
                {
                    arr[i] -= arr[1 + (i + 30) % 55];
                    if (arr[i] < 0) arr[i] += int.MaxValue;
                }
            }
            return arr;
        }

        /// <summary>给"全新的普通 Random"派一个种子（同类内单调递增，不会两头一致也不需要一致）。</summary>
        private static int NextPlainSeed()
        {
            _plainSeedTicket++;
            // 常数写成 int（`2654435761` 是 uint 字面量，直接乘会变成 long → CS0266）
            const int Golden = unchecked((int)2654435761u);
            return unchecked(_baseSeed * 31 + _plainSeedTicket * Golden);
        }

        /// <summary>
        /// **商店/战斗等"生成窗口外"的兜底**：把这个静态字段换成一个全新的普通 `System.Random`。
        ///
        /// 用途见 `StoreSeed`：进商店前先把它换成"确定、类型正确、刚造出来"的实例，
        /// 这样 `StoreInitialize → welcomeDialogue.Random() → rng.Next(count)` 这条链上
        /// 再没有任何来历不明的对象（崩溃实际就发生在这一跳）。
        /// </summary>
        internal static void ForcePlainRandom(int seed, bool onlyIfInvalid = false)
        {
            try
            {
                var f = ShuffleRng;
                if (f == null) return;
                lock (_rngLock)
                {
                    object cur = null;
                    try { cur = f.GetValue(null); } catch { }

                    // ★ 2026-10-21 22:3x：**能不写就不写**。
                    //   崩就崩在 `rng.Next(count)` 这一跳，而"写这个静态字段"本身是唯一有风险的动作用
                    //   （见 `_rngRoot` 的注释：反射写静态字段可能没登记写屏障 → 新对象被 GC 收掉）。
                    //   所以商店这种"只要它是个能用的 Random 就行"的场合，发现已经是普通 `System.Random`
                    //   就**原样留着**：不分配、不写字段，也就没有可被收掉的对象。
                    if (onlyIfInvalid && cur is System.Random && !(cur is TapeRandom))
                    {
                        if (_forceSkipLogged < 3)
                        {
                            _forceSkipLogged++;
                            DiceCoopPlugin.Log?.LogInfo(
                                "[Coop][定序] rng 已是可用的 System.Random → 商店里不重写这个字段" +
                                "（少一次反射写，就少一次被 GC 收掉的机会）");
                        }
                        return;
                    }

                    SetShuffler(f, seed);
                    _origSaved = false;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][定序] ShufflingExtension.rng → 全新 System.Random(" + seed +
                        ")（原来是 " + (cur == null ? "null" : cur.GetType().Name) + "）");
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][定序] 强制换 rng 失败：" + e.Message);
            }
        }

        private static int _forceSkipLogged;

        /// <summary>
        /// 当前 `ShufflingExtension.rng` 里**实际**装的是哪个类型（诊断用）。
        ///
        /// 正常情况下：生成窗口内是 `TapeRandom`，生成结束之后必须还回去、变成 `System.Random`。
        /// 战斗里还读到 `TapeRandom` 就是 bug —— 那会让 VFX 抽卡面动画按地图磁带念数（见
        /// `RandomTape.TapeRandom.Next(int)` 的越界注释）。
        /// </summary>
        internal static string CurrentRngType()
        {
            try
            {
                var f = ShuffleRng;
                if (f == null) return "无字段";
                var o = f.GetValue(null);
                return o == null ? "null" : o.GetType().Name;
            }
            catch (Exception e) { return "读不到(" + e.GetType().Name + ")"; }
        }

        /// <summary>生成窗口是否还开着（诊断用）。</summary>
        internal static bool PinnedNow => Pinned;

        /// <summary>
        /// **每帧兜底：不在生成窗口里，就一定不能是 `TapeRandom`。**（2026-10-21 20:1x）
        ///
        /// 实证：进商店崩在 `Store.StoreManager.StoreInitialize() → Utilities.ShufflingExtension.Random&lt;T&gt;(list)`，
        /// 而那个方法就是 `list[rng.Next(list.Count)]` —— 它读的是**静态字段 `rng`**。
        /// 只要 `rng` 在生成窗口外还挂着我们的 `TapeRandom`，商店抽商品就会按"地图磁带"念数，
        /// 行为不可控（越界/异常/进程被带走）。
        ///
        /// `RestoreShuffler()` 只在 `EndGeneration()` 里调；一旦某个生成路径没走到 `EndGeneration`
        /// （异常、二次生成、换章），`rng` 就会一直留着。所以这里加一道**与生成流程无关的哨兵**：
        /// 窗口关了还看到 `TapeRandom`，就立刻换回普通 `System.Random` 并记一行日志。
        /// </summary>
        internal static void Tick()
        {
            // 0.4.6.4：单人局一律不管这个静态字段。不在房间里就没有"生成窗口"要守，
            // 每帧读/写 `ShufflingExtension.rng` 只会在游戏自己长图时插一手。
            if (DiceCoopPlugin.Runtime == null) return;
            if (Pinned) return;                     // 生成窗口内：正常，什么都不做

            // 这里没有周期：每帧读一次这个静态字段（一次反射读 + 一次类型判断，纳秒级），
            // 只在"它不该是 TapeRandom / 不该是 null"的时候才动它。
            // 原来 1 秒一拍，等于"出问题到被发现"最多晚一秒；每帧看一次更早发现，也不比以前贵。
            var f = ShuffleRng;
            if (f == null) return;

            object cur = null;
            try { cur = f.GetValue(null); } catch { return; }

            // ★ 2026-10-25：每帧把字段里那个对象拉进我们自己的静态字段当"活根"。
            //   这样不管这个对象是谁写进去的（我们 / 游戏 / 上一版插件），
            //   只要它还在这条 Tick 里被看到过，就有一个普通静态引用指着它，不会被 GC 收成悬空。
            if (!ReferenceEquals(cur, KeepAliveRng)) KeepAliveRng = cur;

            // ★ 2026-10-21 21:4x：**null 也要兜底**。
            // `ShufflingExtension.Random<T>` 的第一件事就是 `ldsfld rng; callvirt Next(...)`，
            // 字段是 null 时那一跳直接崩（没有任何机会被 managed 捕获）。
            // 所以我们离开生成窗口之后，这个字段必须是"一个真实存在的普通 System.Random"。
            if (cur == null)
            {
                _forcedRestores++;
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][定序] ⚠ ShufflingExtension.rng 是 null（第 " + _forcedRestores +
                    " 次）→ 立刻装一个全新的 System.Random");
                ForcePlainRandom(NextPlainSeed());
                return;
            }

            if (!(cur is TapeRandom))
            {
                if (cur != null && !_restoreLogged)
                {
                    _restoreLogged = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][定序] 生成窗口已关，ShufflingExtension.rng = 游戏自己的 " +
                                                cur.GetType().Name + "（正常）");
                }
                return;
            }

            _forcedRestores++;
            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][定序] ⚠ 生成窗口早就关了，但 ShufflingExtension.rng 还是 TapeRandom" +
                "（第 " + _forcedRestores + " 次）→ 强制换回普通 System.Random。");
            try
            {
                // **不还原旧对象**（旧对象可能已不可用，见 `RestoreShuffler` 的崩溃实证）：
                // 直接装一个新的普通 System.Random。
                ForcePlainRandom(NextPlainSeed());
                _origSaved = false;                  // 下次生成重新保存"当时那个"
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][定序] 强制换回 rng 失败：" + e.Message);
            }
        }

        private static int _forcedRestores;
        private static bool _restoreLogged;
        private static bool _disabledLogged;

        /// <summary>
        /// 退房/回主菜单时把定序层彻底复位。
        ///
        /// 存在的理由（0.4.6.3）：这一层原本假设"一个进程只有一个联机会话"，退房时没人清，
        /// 于是 `Pinned/_counter/_baseSeed` 与 `RandomTape` 的 Recording/Replaying/磁带游标
        /// 会活到下一局（单人新局也一样）—— 下一张图就贴着上一局的带子和随机序列长出来。
        /// </summary>
        internal static void ResetAll()
        {
            try
            {
                Pinned = false;
                _counter = 0;
                _baseSeed = 0;
                _origSaved = false;
                RestoreShuffler();   // 换成全新的普通 System.Random（本来就是这个策略）
                DiceCoopPlugin.Log?.LogInfo("[Coop][定序] 已复位（Pinned=false，计数器归零，rng 换成全新普通 Random）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][定序] 复位失败：" + e.GetType().Name + " " + e.Message);
            }
        }

        internal static void BeginGeneration(int seed)
        {
            _baseSeed = seed;
            _counter = 0;
            Pinned = true;

            // 磁带机先叫醒，**再**动随机状态 —— 下面这几行本身也是"生成期取值"
            // （InitState 的入参、rng 的构造种子、节点种子计数器的初值），
            // 顺序必须两端一致，所以录制就从这里开始，不能更早也不能更晚。
            RandomTape.EnsureRecording();

            try { UnityEngine.Random.InitState(seed); } catch { }
            ReseedShuffler(seed);

            // `World.WorldRandomSeedUtil.GetMapNodeUniqueSeed()` 是「种子 + 静态自增计数」，
            // 计数从上次 Clean 起累加。两人（或同机两次启动）在生成前被调用的次数不一定相同
            // （预览/UI 也会调），所以生成开始前必须把它清零，否则节点种子必然分叉。
            try
            {
                var t = StaticReferences.GameAssembly()?.GetType("World.WorldRandomSeedUtil");
                var f = t?.GetField("_mapNodeUniqueSeed", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (f != null) f.SetValue(null, 0);
            }
            catch { }

            // 清零这件事本身也要进磁带：它是"第一个"节点种子取值的起点，漏了后面全歪一项
            RandomTape.NoteUniqueSeedCounterReset();
        }

        /// <summary>
        /// 生成结束：关门，把这次录下来的带子交出去。
        /// 返回值 = 磁带（`int[]`）；没在录（比如客人侧回放）或种子没定序时是 null。
        /// </summary>
        internal static int[] EndGeneration()
        {
            Pinned = false;
            // 先把借来的随机源还回去，再关门收带子
            RestoreShuffler();
            try { return RandomTape.StopRecording(); }
            catch { return null; }
        }

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][定序] 拿不到游戏程序集，随机定序关闭");
                    return;
                }

                var pre = new HarmonyMethod(typeof(RandPin).GetMethod(nameof(Pre), BindingFlags.Static | BindingFlags.NonPublic));
                int ok = 0, fail = 0;

                // ① 首选：挂"不带种子的随机入口"。但它们是**泛型方法**（PoolElementWeight<T>.RandomByWeight），
                //    Harmony 不能直接挂开放泛型定义，实测两个都挂不上——保留代码，挂上了更好。
                foreach (var name in new[] { "Utilities.DitwUtil+PoolElementWeight`1", "Utilities.DitwUtil+PoolElement`1" })
                {
                    var t = asm.GetType(name);
                    if (t == null) continue;
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (m.Name != "RandomByWeight" && m.Name != "PopRandomElement") continue;
                        try { harmony.Patch(m, pre, null); ok++; }
                        catch { fail++; }
                    }
                }

                // ② 已删除：原来这里遍历 World.ChapterMapGenerator.* 的每个方法挂前缀，
                //    进任何生成方法都把 UnityEngine.Random 与 ShufflingExtension.rng 重设一遍。
                //    2026-10-25 IL 取证后判定这才是伤口：
                //      · 章节种子是纯函数（GetChapterSeed = 战役种子 + 章节常量），本来自动一致；
                //      · 游戏自己在 DitwUtil.Shuffle(list, seed) 里就 InitState(seed) 了；
                //      · InitState 管不到、唯一必须接管的只有 ShufflingExtension.rng（时间种子）。
                //    所以现在只在 RandPin.BeginGeneration 里设一次 rng，生成过程中不再插手中途状态。
                int gen = 0;
                if (ok + gen > 0)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 随机定序：只在生成开始时设一次 rng（另 " + ok + " 个随机入口 / 失败 " + fail + "），生成过程中不再逐方法重设随机");
                }
                else
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ⚠ 随机定序：一个都没挂上（失败 " + fail + "）");
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][定序] 装不上：" + e.Message);
            }
        }

        private static void Pre()
        {
            if (!Pinned) return;
            try
            {
                _counter++;
                // 用一个和主种子不相关、但两端一致的派生值：不会和"种子本身就等于这个值"的调用撞车。
                int s = unchecked(_baseSeed * 73856093 ^ _counter * 19349663);
                UnityEngine.Random.InitState(s);
                ReseedShuffler(s);   // 第二个随机源（ShufflingExtension.rng）同步重设
            }
            catch { }
        }
    }
}
