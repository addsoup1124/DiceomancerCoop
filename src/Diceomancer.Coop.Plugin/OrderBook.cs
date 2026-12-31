using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **顺序账本**（不阻塞、只对账）。
    ///
    /// ── 为什么不是闸门 ─────────────────────────────────────────
    /// 游戏本来就有命令队列、本来就是一条一条结算的。缺的**不是**"拦住解队"，
    /// 而是"两台机器上的**先后**不一样"。所以这里绝不去挡 `ExecuteNewCommand`
    /// —— 挡解队会让玩家直接不能操作，而且一旦序号对不上就是永久卡死。
    ///
    /// 真正决定先后的是房主：每条动作都带 `(LocalTimeMs, 座位号, ordinal)`，
    /// 房主按这个 key **确定性重排**后再发 `ActionOrder`（见
    /// `CoopRuntime.Pump` / `FlushOrderWindow`），客户端严格按 Seq 走 `Log.ReceiveOrdered`。
    /// 同一毫秒也不会"一起发生"：座位号 + ordinal 就是那条兼容规则。
    ///
    /// ── 那这个类还做什么 ───────────────────────────────────────
    /// 1. 记「游戏队列里这条命令 ←→ 它的全局动作键 (source, ordinal)」。两个用处：
    ///    · `HasPendingReplica`：客户端那条命令**已经在队列里等着**了，
    ///      收到自己的权威动作时不能再重建一份（否则同一张牌打两次）；
    ///    · 对账：解队执行的那一刻，把「本条命令的 Seq」和「此刻该轮到第几个」
    ///      比一下，差多少就记多少 —— 这是唯一能说清"还剩多少交错"的数据。
    /// 2. 只**观察**，永远放行。prefix 恒返回 true。
    ///
    /// ── 一键回退 ──────────────────────────────────────────────
    /// `DICE_COOP_ORDERGATE=0` → 不装、不登记、不观察（回到完全不管的老行为）。
    /// </summary>
    internal static class OrderBook
    {
        private const string EnvName = "DICE_COOP_ORDERGATE";

        /// <summary>登记项最多留这么久（清理用，毫秒）。</summary>
        private const int EntryTtlMs = 120000;

        private static bool _enabled = ReadEnabled();

        /// <summary><c>DICE_COOP_ORDERGATE=0</c> 会把它关掉。</summary>
        internal static bool Enabled
        {
            get => _enabled;
            set { _enabled = value; if (!value) Clear(); }
        }

        private static bool ReadEnabled()
        {
            try
            {
                var v = Environment.GetEnvironmentVariable(EnvName);
                if (string.IsNullOrEmpty(v)) return true;   // 默认开（只对账，不改行为）
                if (v == "0") return false;
                if (string.Equals(v, "false", StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(v, "off", StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            }
            catch { return true; }
        }

        // ── 统计（只给报告/日志用） ───────────────────────────────

        /// <summary>执行时序号正好轮到的次数。</summary>
        internal static int InOrderCount { get; private set; }
        /// <summary>执行时序号**还没轮到**的次数（= 本地抢跑，真实交错）。</summary>
        internal static int EarlyCount { get; private set; }
        /// <summary>执行时序号**已经过去**的次数（迟到，通常是重建远端命令）。</summary>
        internal static int LateCount { get; private set; }
        /// <summary>执行时房主还没定序的次数。</summary>
        internal static int UnorderedCount { get; private set; }
        /// <summary>累计执行的对账次数。</summary>
        internal static int ObservedCount => InOrderCount + EarlyCount + LateCount + UnorderedCount;

        /// <summary>一行汇总，方便贴到报告里。</summary>
        internal static string Summary()
        {
            return $"[Coop][顺序账本] 共对账 {ObservedCount} 条：正好轮到 {InOrderCount}，" +
                   $"抢跑 {EarlyCount}，迟到 {LateCount}，未定序 {UnorderedCount}";
        }

        // ── 命令 → 动作键 ─────────────────────────────────────────

        private sealed class Entry
        {
            public object Command;
            public int Source;
            public int Ordinal;
            public long RegisteredMs;
        }

        /// <summary>按**对象身份**索引：同一个命令实例就是同一条队列项。</summary>
        private static readonly Dictionary<object, Entry> _entries =
            new Dictionary<object, Entry>(ReferenceComparer.Instance);

        /// <summary>当前正在「重建远端命令」的动作键（由 ApplyRemote 设置）。</summary>
        private static bool _replaying;
        private static int _replaySource = -1;
        private static int _replayOrdinal = -1;

        private static long NowMs() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

        /// <summary>
        /// 登记一条**已经在游戏队列里（或马上要进队列）**的命令，和它的全局动作键绑起来。
        /// 时机必须在命令被解队**之前**；回调由 `SubmitForeignAction` 在动作生效前给出。
        /// </summary>
        internal static void Register(object command, int source, int ordinal)
        {
            if (!_enabled || command == null || ordinal < 0) return;

            long now = NowMs();
            Prune(now);

            _entries[command] = new Entry
            {
                Command = command,
                Source = source,
                Ordinal = ordinal,
                RegisteredMs = now
            };
        }

        /// <summary>重建远端命令：接下来构造函数里那次 `AddCommand` 就是这条权威动作。</summary>
        internal static void BeginReplay(int source, int ordinal)
        {
            _replaying = true;
            _replaySource = source;
            _replayOrdinal = ordinal;
        }

        internal static void EndReplay()
        {
            _replaying = false;
            _replaySource = -1;
            _replayOrdinal = -1;
        }

        /// <summary>
        /// 这条刚入队的命令是不是「重建远端命令」的产物？是就登记并返回 true。
        /// 由 <see cref="CommandSync.AddCommandPrefix"/> 在第一行调用。
        /// </summary>
        internal static bool TryRegisterRebuilt(object command)
        {
            if (!_enabled || !_replaying || command == null) return false;
            Register(command, _replaySource, _replayOrdinal);
            return true;
        }

        /// <summary>
        /// 这个动作是不是**本机自己已经放进队列的那条命令**？
        ///
        /// 是 → 不要再重建一份：队列里那份会被游戏自己解队执行，那才是它的唯一一次。
        /// 客户端不再「先执行再对齐」，它的命令**已经**在队列里了（见
        /// `CoopRuntime.SubmitForeignAction` 客户端分支的注释）——
        /// 这条判据就是那套改动能成立的配套条件。
        /// </summary>
        internal static bool HasPendingReplica(int source, int ordinal)
        {
            if (!_enabled || ordinal < 0) return false;

            foreach (var kv in _entries)
            {
                var e = kv.Value;
                if (e.Source == source && e.Ordinal == ordinal) return true;
            }
            return false;
        }

        internal static void Forget(object command)
        {
            if (command == null) return;
            _entries.Remove(command);
        }

        internal static void Clear() => _entries.Clear();

        private static void Prune(long now)
        {
            if (_entries.Count == 0) return;
            if (_entries.Count > 512) { _entries.Clear(); return; }

            List<object> dead = null;
            foreach (var kv in _entries)
            {
                if (now - kv.Value.RegisteredMs < EntryTtlMs) continue;
                if (dead == null) dead = new List<object>(8);
                dead.Add(kv.Key);
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) _entries.Remove(dead[i]);
        }

        // ── 对账（不阻塞） ────────────────────────────────────────

        /// <summary>
        /// `PlayerCommandHandler.ExecuteNewCommand()` 的 prefix。
        ///
        /// **永远返回 true** —— 这里不做任何拦截。它只回答一个问题：
        /// 「这条命令要执行了，它的序号和此刻该轮到的序号差多少？」
        /// 差值为正 = 本地抢跑（真正的交错），为负 = 迟到（重建的远端命令）。
        /// </summary>
        internal static bool ExecuteNewCommandPrefix(object __instance)
        {
            Watchdog.Beat(Watchdog.OrderExec);

            // ★ 2026-10-21 22:4x（用户："这几次都是客机卡死，不是主机"）：
            //   卡点永远在"解队"上，但日志只知道"进了 ExecuteNewCommand 就没回来"，
            //   不知道是**哪一条命令**没回来。这里把队首命令记下来 + 打一条 3 秒的"还没回来"报告，
            //   下次卡死就能直接点名（客机独有路径：回放磁带 / 接收房主定序，见 `StuckReport`）。
            try
            {
                object h = HeadOf(__instance);
                if (h != null)
                {
                    _execHead = Describe(h);
                    _execEnteredAt = (float)CoopClock.Seconds;
                    if (_recent.Count >= 8) _recent.RemoveAt(0);
                    _recent.Add(_execHead);
                }
            }
            catch { }

            if (!_enabled || _entries.Count == 0) return true;

            var rt = CoopHooks.Current;
            if (rt == null || rt.Log == null) return true;

            object head = HeadOf(__instance);
            if (head == null) return true;

            Entry e;
            if (!_entries.TryGetValue(head, out e)) return true;   // 不在表里（怪的行动 / 回合结束 / 本地 UI）→ 不管

            _entries.Remove(head);   // 一条命令只执行一次，登记一次就够

            long expected = rt.Log.Count;
            long seq = -1;
            try
            {
                GameAction ga;
                if (rt.Log.TryGet(new PeerId(e.Source), e.Ordinal, out ga) && ga != null) seq = ga.Seq;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][顺序账本] 查序号失败：" + ex.Message);
                return true;
            }

            if (seq < 0)
            {
                UnorderedCount++;
                if (UnorderedCount <= 5)
                {
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop][顺序账本] 执行 {Describe(head)} 时房主还没定序（此刻轮到 #{expected}）");
                }
            }
            else if (seq > expected)
            {
                EarlyCount++;
                if (EarlyCount <= 5)
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        $"[Coop][顺序账本] 本地抢跑：{Describe(head)} 的序号是 {seq}，" +
                        $"但此刻才轮到 #{expected}（前面 {(int)(seq - expected)} 条还没结算）。" +
                        "这就是「同一时刻两件事一起发生」的来源");
                }
            }
            else if (seq < expected)
            {
                LateCount++;
            }
            else
            {
                InOrderCount++;
            }

            if (ObservedCount > 0 && ObservedCount % 200 == 0)
                DiceCoopPlugin.Log?.LogInfo(Summary());

            return true;   // ★ 永不阻塞
        }

        // ── 解队探针（2026-10-21 22:4x：卡死三次都说不出"卡在哪条命令上"）───────

        private static string _execHead = "";
        private static float _execEnteredAt = -1f;
        private static bool _stuckReported;
        private static float _stuckAt = -1f;
        private static readonly System.Collections.Generic.List<string> _recent =
            new System.Collections.Generic.List<string>();

        /// <summary>队首命令执行完回来了（`ExecuteNewCommand` 的 postfix）。</summary>
        internal static void ExecuteNewCommandPostfix()
        {
            _execEnteredAt = -1f;
            _stuckReported = false;
        }

        /// <summary>
        /// 主线程在 `ExecuteNewCommand` 里停留超过 3 秒 → 报一次「队首是哪条命令」。
        ///
        /// 看门狗只会说"最后一步是 `OrderBook.ExecuteNewCommand`"，而那个方法里真正跑的是
        /// **队首那条命令的 `Execute()`**。三次卡死都停在同一句，却没有一次说得出是哪条命令。
        /// 这个探针补的就是这一格，顺带把磁带状态 / 出牌请求未决数一起打出来
        /// （客机独有路径：回放磁带、接收房主定序）。
        /// </summary>
        internal static void StuckProbe()
        {
            if (_execEnteredAt <= 0f) return;
            float dwell = (float)CoopClock.Seconds - _execEnteredAt;
            if (dwell < 3f) return;
            if (_stuckReported && dwell < _stuckAt + 10f) return;

            _stuckReported = true;
            _stuckAt = dwell;
            string recent = _recent.Count > 0 ? string.Join(" → ", _recent.ToArray()) : "无";
            DiceCoopPlugin.Log?.LogError(
                "[Coop][解队] ⚠ 解队卡了 " + dwell.ToString("0.0") + " 秒，队首命令=" + _execHead +
                "；最近解队：" + recent +
                "；磁带 Replaying=" + RandomTape.Replaying + " WindowOpen=" + RandomTape.WindowOpen +
                " 生成中=" + RandPin.PinnedNow +
                "；出牌请求未决=" + RequestCast.PendingCount);
        }

        private static string Describe(object command)
        {
            if (command == null) return "<null>";
            try { return command.GetType().Name; }
            catch { return "<命令>"; }
        }

        // ── 队首 ──────────────────────────────────────────────────

        private static FieldInfo _queueField;
        private static bool _queueFieldFailed;

        private static readonly Dictionary<Type, MemberInfo> _insertByType = new Dictionary<Type, MemberInfo>();

        /// <summary>
        /// 算出「引擎下一步会执行哪条命令」，和 `ExecuteNewCommand` 的
        /// `d__22.MoveNext` 保持一致：
        /// `CommandQueue.FirstOrDefault(c =&gt; c.IsInsertCommand) ?? CommandQueue[0]`
        /// —— 插入型命令有优先权，不能只看 queue[0]。
        /// 取不到就返回 null（= 不对账）。宁可少一条数据，也不猜。
        /// </summary>
        private static object HeadOf(object handler)
        {
            if (handler == null) return null;

            try
            {
                if (_queueField == null && !_queueFieldFailed)
                {
                    _queueField = handler.GetType().GetField("CommandQueue",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_queueField == null)
                    {
                        _queueFieldFailed = true;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][顺序账本] 找不到 PlayerCommandHandler.CommandQueue，对账功能退化为关闭");
                    }
                }
                if (_queueField == null) return null;

                var queue = _queueField.GetValue(handler) as IList;
                if (queue == null || queue.Count == 0) return null;

                object first = null;
                for (int i = 0; i < queue.Count; i++)
                {
                    object c = queue[i];
                    if (c == null) continue;
                    if (first == null) first = c;
                    if (IsInsert(c)) return c;
                }
                return first;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][顺序账本] 读队首失败（本条不对账）：" + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// `ICommand.IsInsertCommand` 在 IL 里是**字段**
        /// （`ldfld Command.ICommand::IsInsertCommand`），不是属性。
        /// 所以按「具体类型字段 → 具体类型属性 → ICommand 接口字段」三档找；
        /// 全找不到就当 false（不抢优先级）。
        /// </summary>
        private static bool IsInsert(object command)
        {
            var t = command.GetType();

            MemberInfo m;
            if (!_insertByType.TryGetValue(t, out m))
            {
                m = t.GetField("IsInsertCommand",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? (MemberInfo)t.GetProperty("IsInsertCommand",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? (MemberInfo)(StaticReferences.ICommandType != null
                        ? StaticReferences.ICommandType.GetField("IsInsertCommand",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                        : null);
                _insertByType[t] = m;
            }

            if (m == null) return false;
            try
            {
                object v = m is FieldInfo f ? f.GetValue(command) : ((PropertyInfo)m).GetValue(command, null);
                return v is bool b && b;
            }
            catch { return false; }
        }

        // ── 装载 ──────────────────────────────────────────────────

        private static bool _installed;

        internal static bool Install(Harmony harmony)
        {
            if (_installed) return true;

            if (!_enabled)
            {
                DiceCoopPlugin.Log?.LogInfo($"[Coop][顺序账本] {EnvName}=0，顺序对账未启用");
                return false;
            }

            var type = StaticReferences.PlayerCommandHandlerType
                       ?? PlatformTypes.Find("Command.PlayerCommandHandler");
            if (type == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][顺序账本] 找不到 Command.PlayerCommandHandler，未安装");
                return false;
            }

            var target = type.GetMethod("ExecuteNewCommand",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (target == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][顺序账本] 找不到 ExecuteNewCommand，未安装");
                return false;
            }

            var prefix = typeof(OrderBook).GetMethod(nameof(ExecuteNewCommandPrefix),
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            var postfix = typeof(OrderBook).GetMethod(nameof(ExecuteNewCommandPostfix),
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(prefix),
                                      postfix: postfix != null ? new HarmonyMethod(postfix) : null);
                _installed = true;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][顺序账本] ✔ 挂在 ExecuteNewCommand 上（**只对账、不拦截**：" +
                    "解队顺序由房主的确定性排序负责）。关掉用 " + EnvName + "=0");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][顺序账本] 装补丁失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>对象身份比较器：命令是**引用**语义。</summary>
        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();

            public new bool Equals(object x, object y) => ReferenceEquals(x, y);

            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
