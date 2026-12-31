using System;
using System.Collections.Generic;
using System.Text;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 「随机磁带」—— 不搬地图内容，搬**影响这次生成的每一个随机取值**。
    ///
    /// 为什么换这个思路：
    /// 以前是想"两端拿同一颗种子、各自生成”，结果同机两次生成都能差一个节点
    /// （`STATUS.md` 的 P0）。原因是地图生成吃的随机不只是一条 `UnityEngine.Random` 流：
    /// 还有 `Utilities.ShufflingExtension.rng` 这个静态 `System.Random`、
    /// 以及 `WorldRandomSeedUtil.GetMapNodeUniqueSeed()` 的静态自增计数。
    /// 只要有任意一处两端取数次数不同，后面就全错位 —— 而"次数"取决于 UI、粒子、
    /// 预览这些跟地图无关的东西，靠"对齐起跑点"永远对齐不完。
    ///
    /// 所以改成录音机：房主生成地图时把每一次取值按顺序抄下来（相当于一颗"大种子"），
    /// 客人拿到磁带后自己再跑一遍生成，但每一次取值都从磁带里念 —— 两端生成的图
    /// 逐字节一致，因为随机数序列是同一个，不是"推出来的"。
    ///
    /// 磁带格式（`int[]`）：
    /// <code>
    /// [0] 版本 = 1
    /// [1] 条目数（= 取值次数）
    /// [2] 来源种类数（用到了几类随机源，只用于核对）
    /// [3] 保留（留给以后加字段，现在恒 0）
    /// [4] 来源标记 1，[5] 值 1，[6] 来源标记 2，[7] 值 2 ……
    /// </code>
    /// 来源标记就是下面那六个常量；float 用 `BitConverter` 转成 int 存（同一颗 IEEE754 位模式，
    /// 不存在"文本精度"问题）。
    ///
    /// 两条铁律：
    ///   ① **来源标记不匹配就不推进下标** —— 一旦错位，后面整条带子都是垃圾，
    ///      宁可让调用方回落到真实随机（图会不一致，但至少不崩），也不要硬往下读。
    ///   ② 回放只在"生成窗口"里生效（`RandPin.BeginGeneration` 开门、`EndGeneration` 关门）。
    ///      否则客人在"磁带已到、还没开始生成"的那几秒里，UI 抽一次随机就把带子吃掉一项。
    /// </summary>
    internal static class RandomTape
    {
        // ── 来源标记（同时是磁带里的 kind 字节） ────────────────────

        /// <summary>`UnityEngine.Random.InitState(int)`。只记录入参，回放时校验后跳过。</summary>
        internal const byte KindInitState = 1;
        /// <summary>`UnityEngine.Random.Range(int,int)`。</summary>
        internal const byte KindRangeInt = 2;
        /// <summary>`UnityEngine.Random.Range(float,float)`（含 `Random.value`，同样是浮点取值）。</summary>
        internal const byte KindRangeFloat = 3;
        /// <summary>`Utilities.ShufflingExtension.rng` 的 `Next/Next(int)/Next(int,int)/NextDouble`。</summary>
        internal const byte KindShuffler = 4;
        /// <summary>`new System.Random(seed)` —— 记的是构造时的种子。</summary>
        internal const byte KindRandomCtor = 5;
        /// <summary>`WorldRandomSeedUtil.GetMapNodeUniqueSeed()`，以及生成开始时的计数器初值。</summary>
        internal const byte KindUniqueSeed = 6;

        private const int TapeVersion = 1;
        private const int HeaderSize = 4;
        private const int KindSlots = 8;

        private static readonly List<int> Buf = new List<int>(8192);
        private static readonly int[] Counts = new int[KindSlots];

        /// <summary>房主侧：正在录。</summary>
        internal static bool Recording { get; private set; }

        /// <summary>客人侧：已经装了一条磁带。</summary>
        internal static bool Replaying { get; private set; }

        /// <summary>生成窗口开没开（回放只在窗口内吃带子）。</summary>
        private static bool _windowOpen;

        /// <summary>已装载的磁带（含头，原样保存）。</summary>
        private static int[] _tape;

        /// <summary>回放游标（指向第几条取值，0 基）。</summary>
        private static int _cursor;

        /// <summary>最近一次录制/装载的条目数（`Total` 在录制期返回 0，所以另存一份给日志用）。</summary>
        private static int _lastTotal;

        /// <summary>不匹配/越界日志最多打这么多条，之后只累加计数（否则每帧一行会把日志刷爆）。</summary>
        private const int MaxBadLogs = 20;
        private static int _badLogs;

        internal static bool WindowOpen => _windowOpen;

        /// <summary>磁带机现在管不管闲事：录制中，或者"回放中且生成窗口开着"。</summary>
        internal static bool Active => Recording || (Replaying && _windowOpen);

        /// <summary>回放用掉了多少项。</summary>
        internal static int ConsumedSoFar => _cursor;

        /// <summary>这条带子一共多少项（没装载过磁带就是 0）。</summary>
        internal static int Total => _tape == null ? 0 : (_tape.Length - HeaderSize) / 2;

        /// <summary>
        /// 这次回放里"对不上"的次数（最多数到 <see cref="MaxBadLogs"/>）。
        /// 只要 &gt; 0，就说明这张图不是按房主的序列长出来的 —— 两端图会不一样。
        /// </summary>
        internal static int MismatchCount => _badLogs;

        /// <summary>日志用：这次录制/回放一共有多少项。</summary>
        internal static int LastTotal => Recording ? Buf.Count / 2 : _lastTotal;

        // ── 最近一条带子（重发用） ───────────────────────────────
        //
        // 为什么要留一份：实测网络抖一下，客人就会一直等到超时、退回"只靠种子"。
        // 所以客人可以在等待期间请求重发（Step=13/14），房主得能**立刻**把刚才那条再发一遍，
        // 而不是傻等"下次生成"——下一次生成可能是好几分钟以后，甚至这一章根本不会再生成。

        /// <summary>最近一条录好的磁带（`int[]` 原样，含 4 项头）。没有就是 null。</summary>
        internal static int[] LastTape { get; private set; }

        /// <summary>这条带子对应第几次生成（`MapRng.GenerationIndex`）。</summary>
        internal static int LastTapeGen { get; private set; }

        /// <summary>这条带子那一次长出了多少个节点。</summary>
        internal static int LastTapeNodes { get; private set; }

        /// <summary>把刚录好的带子记下来，供客人请求重发时原样再播一次。</summary>
        internal static void RememberTape(int[] tape, int gen, int nodes)
        {
            if (tape == null || tape.Length <= HeaderSize) return;
            LastTape = tape;
            LastTapeGen = gen;
            LastTapeNodes = nodes;
        }

        // ── 开录 / 收带 ──────────────────────────────────────────

        /// <summary>
        /// 开一条新带子（清空并开始录）。
        /// **回放期调用它 = 倒带重放**（客人重新生成一次同样的图时用得上），绝不覆盖已装载的磁带。
        /// </summary>
        internal static void StartRecording()
        {
            if (Replaying)
            {
                _cursor = 0;
                _windowOpen = true;
                DiceCoopPlugin.Log?.LogInfo("[磁带] 倒带回开头，从头重放（共 " + Total + " 项）");
                return;
            }

            Buf.Clear();
            Array.Clear(Counts, 0, Counts.Length);
            _badLogs = 0;
            Recording = true;
            _windowOpen = true;
        }

        /// <summary>录制已经在跑了就别重开（`MapRng.Before` 与 `RandPin.BeginGeneration` 会先后各叫一次）。</summary>
        internal static void EnsureRecording()
        {
            // 用户 m03175：「按章节留一条带子、要长新图时取出来」这套已删除。
            //   换图改成"全员报名才换"之后，客机开始长新图时手里那条带子**就是**房主刚发的那条
            //   （`LoadTape` 已经把游标归零），不需要再按章节去翻缓存。

            if (Replaying)
            {
                // 换章了：手里这条带子已经被**上一张图**念过（游标不在开头），
                // 再接着念就是把上一张图的取值灌进新图 —— 实测后果是
                // `MakeSureAtLeastOneNodeForCertainType` 里 `Shuffle` 越界，
                // 整张图生成失败（用户 m02303 的换地图崩溃）。
                // 这里直接丢带子、按种子生成；房主会为这张新图录一条新的。
                if (_cursor > 0)
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[磁带] 要生成新的一张图，但手里的带子已经用掉 " + _cursor + "/" + Total +
                        " 项（那是上一张图的）—— 旧带子作废，这次按种子生成");
                    _tape = null;
                    _cursor = 0;
                    _badLogs = 0;
                    Replaying = false;
                    _windowOpen = false;
                    // 落到下面：房主会开新录，客人啥都不做（靠种子）
                }
                else
                {
                // 客人这边不录，只**开窗**：从"这次生成开始"起才允许吃带子。
                // 窗口绝不能在 `LoadTape` 那会儿就开 —— 磁带已到、地图还没开始长的这段时间里，
                // UI/粒子随手抽一个随机数就会把带子啃掉一项，后面全错位。
                if (_windowOpen) return;
                _windowOpen = true;
                DiceCoopPlugin.Log?.LogInfo("[磁带] 回放窗口打开：从第 " + (_cursor + 1) + " 项开始念磁带");
                return;
                }
            }

            if (Recording) return;
            if (!RunSync.AmHost) return;   // 只有房主录 —— 客人的随机取值本来就该来自磁带
            StartRecording();
        }

        /// <summary>收带：把录下来的东西打包成 `int[]`；没在录（或回放期）返回 null。</summary>
        internal static int[] StopRecording()
        {
            _windowOpen = false;

            if (!Recording) return null;

            Recording = false;
            int entries = Buf.Count / 2;
            _lastTotal = entries;

            var tape = new int[HeaderSize + Buf.Count];
            tape[0] = TapeVersion;
            tape[1] = entries;
            tape[2] = KindCount();
            tape[3] = 0;                          // 保留

            // Buf 里本来就是 [kind, value, kind, value, …]，整段平移过去即可
            Buf.CopyTo(tape, HeaderSize);
            Buf.Clear();

            return tape;
        }

        /// <summary>装载一条磁带（客人侧）。头不合法就整条丢掉，返回 false。</summary>
        internal static bool LoadTape(int[] tape)
        {
            if (tape == null || tape.Length < HeaderSize)
            {
                DiceCoopPlugin.Log?.LogWarning("[磁带] 收到的磁带是空的，忽略");
                return false;
            }
            if (tape[0] != TapeVersion)
            {
                DiceCoopPlugin.Log?.LogWarning("[磁带] 版本不认（" + tape[0] + "，本机只认 " + TapeVersion + "），忽略");
                return false;
            }

            int entries = tape[1];
            int pairs = (tape.Length - HeaderSize) / 2;
            if (entries < 0 || pairs < entries)
            {
                DiceCoopPlugin.Log?.LogWarning("[磁带] 长度对不上（头说 " + entries + " 项，实际 " + pairs + " 项），忽略");
                return false;
            }

            _tape = tape;
            _cursor = 0;
            _lastTotal = entries;
            _badLogs = 0;
            Recording = false;
            Replaying = true;
            _windowOpen = false;   // 等真正开始生成再开门

            DiceCoopPlugin.Log?.LogInfo("[磁带] 已装载 " + entries + " 次取值（房主那一局）");
            return true;
        }

        // ── 录制 ────────────────────────────────────────────────

        /// <summary>记下一次取值。没在录就什么都不做（所以挂点可以无脑调用）。</summary>
        internal static void Record(byte kind, int value)
        {
            if (!Recording) return;
            if (kind < KindSlots) Counts[kind]++;
            Buf.Add(kind);
            Buf.Add(value);
        }

        /// <summary>`new System.Random(seed)`：种子本身也是"取值"，两端要是差一位，后面全歪。</summary>
        internal static void NoteRandomCtor(int seed) => Record(KindRandomCtor, seed);

        /// <summary>`GetMapNodeUniqueSeed()` 的计数器初值（生成开始前被清零，那是"第一个"取值）。</summary>
        internal static void NoteUniqueSeedCounterReset()
        {
            Record(KindUniqueSeed, 0);
            if (Replaying && _windowOpen) TrySkip(KindUniqueSeed, 0);
        }

        // ── 回放 ────────────────────────────────────────────────

        /// <summary>
        /// 取下一个值。**来源标记不匹配或越界时返回 false 且不推进下标** ——
        /// 调用方此时回落到真实随机（并记一条日志说明从第几项开始错的）。
        /// </summary>
        internal static bool TryNext(byte kind, out int value)
        {
            value = 0;
            if (!Replaying || _tape == null) return false;

            if (_cursor >= Total)
            {
                BadLog("[磁带] 越界（第 " + (_cursor + 1) + " 项：这条带子只有 " + Total + " 项，已经用完了）");
                return false;
            }

            int at = HeaderSize + _cursor * 2;
            int has = _tape[at];
            if (has != kind)
            {
                BadLog("[磁带] 序号/类型不匹配（第 " + (_cursor + 1) + " 项：期望 kind=" + kind + " 实际 " + has + "）");
                return false;
            }

            value = _tape[at + 1];
            _cursor++;
            return true;
        }

        /// <summary>取一个浮点（磁带里存的是位模式）。</summary>
        internal static bool TryNextFloat(byte kind, out float value)
        {
            value = 0f;
            int bits;
            if (!TryNext(kind, out bits)) return false;
            value = BitsToFloat(bits);
            return true;
        }

        /// <summary>
        /// 校验并跳过一项（`InitState` / 计数器初值这种"入参不是输出"的取值）。
        /// 它**要**推进下标 —— 磁带是严格按时间排的，跳过的项留在原地会把后面全部顶偏一格。
        /// 值对不上只记日志：`InitState` 只用来定位别错位，真值不参与结果。
        /// </summary>
        internal static bool TrySkip(byte kind, int expected)
        {
            if (!Replaying || _tape == null) return false;

            if (_cursor >= Total)
            {
                BadLog("[磁带] 越界（第 " + (_cursor + 1) + " 项：这条带子只有 " + Total + " 项）");
                return false;
            }

            int at = HeaderSize + _cursor * 2;
            int has = _tape[at];
            if (has != kind)
            {
                BadLog("[磁带] 序号/类型不匹配（第 " + (_cursor + 1) + " 项：期望 kind=" + kind + " 实际 " + has + "）");
                return false;
            }

            int val = _tape[at + 1];
            if (val != expected && _badLogs < MaxBadLogs)
            {
                _badLogs++;
                DiceCoopPlugin.Log?.LogInfo("[磁带] 第 " + (_cursor + 1) + " 项是定位项（kind=" + kind +
                                            "），值对不上（磁带 " + val + " / 本机 " + expected + "），照常跳过");
            }

            _cursor++;
            return true;
        }

        /// <summary>
        /// 取一个整数：**只有"回放中且生成窗口开着"才算数**。
        /// 窗口外面（磁带已到、还没开始生成）返回 false，让调用方照常用真实随机。
        /// </summary>
        internal static bool TakeInt(byte kind, out int value)
        {
            value = 0;
            if (!Replaying || !_windowOpen) return false;
            return TryNext(kind, out value);
        }

        internal static bool TakeFloat(byte kind, out float value)
        {
            value = 0f;
            if (!Replaying || !_windowOpen) return false;
            return TryNextFloat(kind, out value);
        }

        // ── 日志 ────────────────────────────────────────────────

        /// <summary>
        /// 一行说清这次录了多少、各类各多少：
        /// `[磁带] 录制 1234 次取值：InitState 3 / RangeInt 890 / RangeFloat 12 / Shuffler 320 / RandomCtor 1`
        /// </summary>
        internal static string Describe()
        {
            int n = LastTotal;
            string detail = Breakdown(Counts);
            return "[磁带] 录制 " + n + " 次取值：" + (detail.Length > 0 ? detail : "（空）");
        }

        internal static void Reset()
        {
            Recording = false;
            Replaying = false;
            _windowOpen = false;
            _tape = null;
            _cursor = 0;
            _lastTotal = 0;
            _badLogs = 0;
            LastTape = null;
            LastTapeGen = 0;
            LastTapeNodes = 0;
            Buf.Clear();
            Array.Clear(Counts, 0, Counts.Length);
        }

        // ── 小工具 ──────────────────────────────────────────────

        /// <summary>
        /// float ↔ int 的位模式转换。
        /// 不用 `BitConverter.SingleToInt32Bits`：Unity 2022 的 Mono 跑的是 netstandard2.0 面，
        /// 那个 API 是 2.1 才有的，写了这里会编译不过（试过）。
        /// </summary>
        internal static int FloatToBits(float v) => BitConverter.ToInt32(BitConverter.GetBytes(v), 0);
        internal static float BitsToFloat(int v) => BitConverter.ToSingle(BitConverter.GetBytes(v), 0);

        private static void BadLog(string text)
        {
            if (_badLogs >= MaxBadLogs) return;
            _badLogs++;
            DiceCoopPlugin.Log?.LogWarning(text);
            if (_badLogs == MaxBadLogs) DiceCoopPlugin.Log?.LogWarning("[磁带] 不匹配太多了，后面不再逐条打（两端从这一项起已经分叉）");
        }

        private static int KindCount()
        {
            int n = 0;
            for (int i = 1; i < KindSlots; i++) if (Counts[i] > 0) n++;
            return n;
        }

        private static string Breakdown(int[] c)
        {
            var sb = new StringBuilder();
            Add(sb, c, KindInitState, "InitState");
            Add(sb, c, KindRangeInt, "RangeInt");
            Add(sb, c, KindRangeFloat, "RangeFloat");
            Add(sb, c, KindShuffler, "Shuffler");
            Add(sb, c, KindRandomCtor, "RandomCtor");
            Add(sb, c, KindUniqueSeed, "UniqueSeed");
            return sb.ToString();
        }

        private static void Add(StringBuilder sb, int[] c, byte kind, string name)
        {
            if (kind >= c.Length || c[kind] == 0) return;
            if (sb.Length > 0) sb.Append(" / ");
            sb.Append(name).Append(' ').Append(c[kind]);
        }
    }

    /// <summary>
    /// 顶替 `Utilities.ShufflingExtension.rng` 的那个 `System.Random`。
    ///
    /// 为什么是"替换实例"而不是"挂实例方法"：Harmony 挂的是方法体，
    /// 而 `rng` 是一个**静态字段里的对象**，谁调它、什么时候调都拦不到；
    /// 把它换成自己的子类，四个取数入口就都落在我们手里了（`Next/Next(int)/Next(int,int)/NextDouble`）。
    ///
    /// 为什么全都基于 `base.Next()` / `base.NextDouble()` 自己算、不直接 `base.Next(max)`：
    /// `CoopHooks` 已经把 `System.Random.Next(int)` / `Next(int,int)` 挂上了"世界随机流"前缀，
    /// 直接调基类那两个方法会被那条前缀截走（返回的不是这条种子的序列）。
    /// 而 `Next()`（无参）和 `Sample()` 没人挂，用它算出来的序列只由构造种子决定 —— 这正是我们要的。
    ///
    /// 已知取舍：`NextDouble` 在磁带里按 float 位模式存（用户定的格式只有 int），
    /// 极端情况下会丢精度；地图生成不用 `NextDouble` 决定节点，影响面很小。
    /// </summary>
    internal sealed class TapeRandom : Random
    {
        internal TapeRandom(int seed) : base(seed)
        {
            // 「new System.Random(seed)」本身也是一个取值：种子差一位，后面全歪。
            // 两端必须**对称**处理：房主记一笔，客人就跳一笔，否则从第一个 rng 起就差一项。
            if (RandomTape.Replaying && RandomTape.WindowOpen)
                RandomTape.TrySkip(RandomTape.KindRandomCtor, seed);
            else
                RandomTape.NoteRandomCtor(seed);
        }

        public override int Next()
        {
            int v;
            if (RandomTape.TakeInt(RandomTape.KindShuffler, out v)) return v;

            v = base.Next();                       // 无参 Next 没被任何补丁接管，序列只由种子决定
            RandomTape.Record(RandomTape.KindShuffler, v);
            return v;
        }

        public override int Next(int maxValue)
        {
            if (maxValue < 0) throw new ArgumentOutOfRangeException(nameof(maxValue));

            // ★★ 2026-10-21 20:1x：**这个类永远不许抛。** ★★
            //   实证：`Slay`… 不对，是我们自己的 `Slay`… 也不对 —— 是 `Store.StoreManager.StoreInitialize()`
            //   进商店时崩在 `Utilities.ShufflingExtension.Random<T>(list)` 里，
            //   而那个方法只有一行 `list[rng.Next(list.Count)]`。也就是说：**只要 rng 还是我们
            //   的 TapeRandom**，一次干净的 `System.Random` 调用都不该失败；一旦磁带侧抛异常，
            //   整段商店初始化就被带走（客户端表现为"进商店就崩溃"）。
            //   所以这里把磁带读写全部包起来：出任何问题都退回 base（= 完全当成普通 Random）。
            int v;
            try
            {
                if (RandomTape.TakeInt(RandomTape.KindShuffler, out v))
                {
                    if (maxValue == 0) return 0;
                    if (v < 0 || v >= maxValue)
                    {
                        NoteShufflerOutOfRange(v, maxValue);
                        int m = v % maxValue;
                        if (m < 0) m += maxValue;
                        return m;
                    }
                    return v;
                }
            }
            catch
            {
                // 磁带侧任何异常都不许逃出去（见上）
            }

            // ⚠ 原来写的是 `(int)(base.Next() * (1.0 / maxValue))` —— 这是"除以 maxValue"，
            //   结果几乎必然 ≥ maxValue，被下面两行夹成 `maxValue - 1`，
            //   等于 `ShufflingExtension.Random<T>(list)` **永远取最后一项**（真 bug，已修）。
            //   正确写法是 `[0, maxValue)`：
            v = maxValue == 0 ? 0 : base.Next(maxValue);
            if (v >= maxValue) v = maxValue - 1;
            if (v < 0) v = 0;

            try { RandomTape.Record(RandomTape.KindShuffler, v); } catch { }
            return v;
        }

        private static int _shufflerOorLogged;

        /// <summary>磁带下标越界（= 战斗期间还在按地图磁带念数）的证据日志，最多打 8 次。</summary>
        private static void NoteShufflerOutOfRange(int v, int maxValue)
        {
            if (_shufflerOorLogged >= 8) return;
            _shufflerOorLogged++;
            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][定序] ⚠ 磁带下标越界：录下的值 " + v + " ≥ 列表长度 " + maxValue +
                "（第 " + _shufflerOorLogged + " 次）—— 已夹进范围。" +
                "出现这个说明**战斗期间 `ShufflingExtension.rng` 还是我们的 TapeRandom**，" +
                "本机该是游戏自己的实例；这就是「打牌卡死/崩溃」的直接来源。");
        }

        public override int Next(int minValue, int maxValue)
        {
            if (maxValue < minValue) throw new ArgumentOutOfRangeException(nameof(maxValue));

            int v;
            if (RandomTape.TakeInt(RandomTape.KindShuffler, out v))
            {
                // 和 `Next(int)` 同一个道理：录下来的区间可能和现在这个区间完全不同，必须夹
                long range = (long)maxValue - minValue;
                if (range <= 0) return minValue;
                long m = ((long)v - minValue) % range;
                if (m < 0) m += range;
                return (int)(minValue + m);
            }

            long span = (long)maxValue - minValue;
            if (span <= int.MaxValue)
            {
                return minValue + Next((int)span);   // 走上面那个重载，自己会记进磁带
            }

            // 超过 int 的区间（理论上不会出现，保险起见）
            double d = base.Next() / (double)int.MaxValue;
            long r = minValue + (long)(d * span);
            if (r >= maxValue) r = maxValue - 1L;
            RandomTape.Record(RandomTape.KindShuffler, unchecked((int)r));
            return unchecked((int)r);
        }

        public override double NextDouble()
        {
            float f;
            if (RandomTape.TakeFloat(RandomTape.KindShuffler, out f)) return f;

            double d = base.NextDouble();
            RandomTape.Record(RandomTape.KindShuffler, RandomTape.FloatToBits((float)d));
            return d;
        }
    }
}
