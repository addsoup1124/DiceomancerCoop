using System;
using System.Collections.Generic;
using System.Reflection;

namespace Diceomancer.Coop
{
    /// <summary>
    /// **数据报文的先后判定**（状态同步通道用）。
    ///
    /// ── 为什么数据也要排 ───────────────────────────────────────
    /// 用户的原话：「有些操作本身没有顺序，但是我们同步数据，需要做一个先后的排序，
    /// 然后一一落实」。血量、金币、牌数、意图这类"最新值覆盖"的字段，
    /// 本身不需要严格顺序，但**两个玩家几乎同时写同一个字段**时，
    /// 如果只按网络到达顺序，两台机器可能各自停在**不同的最终值**上 —— 那才是分叉。
    ///
    /// 所以给每个字段维护一个 <c>lastOrder = (时间戳, 座位号)</c>：
    ///   · <c>order &gt; lastOrder</c>  → 应用，并更新 lastOrder
    ///   · <c>order == lastOrder</c>  → 同一个毫秒：用**座位号**定先后（这就是"卡在同一时间点也能分出先后"）
    ///   · <c>order &lt; lastOrder</c>  → 丢弃（旧值盖新值会把两端分开）
    ///
    /// ── 为什么不设等待窗口 ─────────────────────────────────────
    /// 用户的底线是联机手感（m40660）。等一个窗口就是**白加延迟**，
    /// 而这些字段"丢一条旧值"完全没有代价（下一帧还会再发一次最新值）。
    /// 所以默认 <c>WindowMs = 0</c>（到达即判定）；只有显式设了
    /// <c>DICE_COOP_REORDERMS=N</c> 才开窗，且封顶 <see cref="MaxWindowMs"/>。
    ///
    /// ── 一键回退 ──────────────────────────────────────────────
    /// <c>DICE_COOP_ORDERGATE=0</c> → <see cref="Enabled"/> 为 false，回到"到达即用"。
    /// </summary>
    public sealed class ControlOrder
    {
        /// <summary>重排窗上限（毫秒）。再大就不像联机了。</summary>
        public const int MaxWindowMs = 50;

        private const string EnvGate = "DICE_COOP_ORDERGATE";
        private const string EnvWindow = "DICE_COOP_REORDERMS";

        /// <summary>开关。关掉 = 完全不管先后（旧行为）。</summary>
        public bool Enabled { get; set; } = ReadEnabled();

        /// <summary>收集窗（毫秒）。0 = 到达即判定（默认）。</summary>
        public int WindowMs
        {
            get => _windowMs;
            set => _windowMs = value < 0 ? 0 : (value > MaxWindowMs ? MaxWindowMs : value);
        }

        private int _windowMs = ReadWindowMs();

        /// <summary>累计应用了多少条。</summary>
        public int AppliedCount { get; private set; }

        /// <summary>累计丢弃了多少条旧序报文。</summary>
        public int DiscardedCount { get; private set; }

        /// <summary>累计"同一毫秒靠座位号分出先后"的次数。</summary>
        public int TieBreakCount { get; private set; }

        private struct Order : IComparable<Order>
        {
            public long Ms;
            public int Seat;

            public int CompareTo(Order other)
            {
                int c = Ms.CompareTo(other.Ms);
                return c != 0 ? c : Seat.CompareTo(other.Seat);
            }
        }

        private readonly Dictionary<string, Order> _last = new Dictionary<string, Order>(StringComparer.Ordinal);

        private static bool ReadEnabled()
        {
            try
            {
                var v = Environment.GetEnvironmentVariable(EnvGate);
                if (string.IsNullOrEmpty(v)) return true;
                if (v == "0") return false;
                if (string.Equals(v, "false", StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(v, "off", StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            }
            catch { return true; }
        }

        private static int ReadWindowMs()
        {
            try
            {
                var v = Environment.GetEnvironmentVariable(EnvWindow);
                int n;
                if (!string.IsNullOrEmpty(v) && int.TryParse(v, out n))
                    return n < 0 ? 0 : (n > MaxWindowMs ? MaxWindowMs : n);
            }
            catch { }
            return 0;
        }

        // ── 字段 key ──────────────────────────────────────────────

        /// <summary>
        /// 这些属性名用来**区分同一个字段的不同实体**（哪只怪、哪个座位、哪个格子）。
        /// 只认标识，不认数值 —— 名字里带 Delta/Value/Amount/Diff 的一律不参与，
        /// 否则每一条报文都会变成"新字段"，先后判定就永远不生效。
        /// </summary>
        private static readonly string[] IdentityNames =
        {
            "TargetPeer", "Peer", "Seat", "Owner", "Source",
            "EnemyId", "CharacterId", "MonsterId", "CardId", "RelicId", "ItemId", "DiceId",
            "NodeIndex", "Node", "Slot", "SourceSlot", "Index",
            "Key", "Field", "Path", "Name", "Stat", "Kind", "Type"
        };

        private static readonly Dictionary<Type, PropertyInfo[]> _identityCache =
            new Dictionary<Type, PropertyInfo[]>();

        /// <summary>
        /// 一条状态报文属于哪个「字段」。
        ///
        /// 取值方式：<c>类型名</c> + 若干 <c>标识属性=值</c>（白名单见 <see cref="IdentityNames"/>，
        /// 按属性名排序保证两端一致）。
        /// 例：<c>ModifyHpAction|TargetPeer=2</c>（某个座位的血量）、<c>FogStateMsg</c>（全局紫雾）。
        /// 认不出标识就退化成"整个类型一个字段" —— 宁可粗一点，也不能把字段拆散。
        /// </summary>
        public static string KeyOf(object action)
        {
            if (action == null) return "?";

            var t = action.GetType();
            string key = t.Name;

            PropertyInfo[] props;
            if (!_identityCache.TryGetValue(t, out props))
            {
                var list = new List<PropertyInfo>(4);
                try
                {
                    foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (!p.CanRead) continue;
                        if (Array.IndexOf(IdentityNames, p.Name) < 0) continue;
                        var pt = p.PropertyType;
                        if (pt != typeof(int) && pt != typeof(long) && pt != typeof(string)
                            && pt != typeof(byte) && !pt.IsEnum) continue;
                        list.Add(p);
                    }
                }
                catch { }
                list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                props = list.ToArray();
                _identityCache[t] = props;
            }

            if (props.Length == 0) return key;

            var sb = new System.Text.StringBuilder(key);
            for (int i = 0; i < props.Length; i++)
            {
                object v;
                try { v = props[i].GetValue(action, null); }
                catch { continue; }
                if (v == null) continue;
                sb.Append('|').Append(props[i].Name).Append('=').Append(v);
            }
            return sb.ToString();
        }

        // ── 判定 ──────────────────────────────────────────────────

        /// <summary>
        /// 这条报文该不该生效。返回 false = 丢弃（旧序）。
        ///
        /// 注意**本地自己的报文也要过这里**：本地先应用再广播，如果不记账，
        /// 远端一条更早时间戳的报文到了以后还会被应用一次，把本地盖回去。
        /// </summary>
        public bool Accept(object action, long timeMs, int seat)
        {
            if (!Enabled || action == null) return true;
            return AcceptKey(KeyOf(action), timeMs, seat);
        }

        /// <summary>同 <see cref="Accept"/>，但字段 key 已经算好。</summary>
        public bool AcceptKey(string key, long timeMs, int seat)
        {
            if (!Enabled) return true;
            if (string.IsNullOrEmpty(key)) return true;

            var incoming = new Order { Ms = timeMs, Seat = seat };

            Order last;
            if (!_last.TryGetValue(key, out last))
            {
                _last[key] = incoming;
                AppliedCount++;
                return true;
            }

            int cmp = incoming.CompareTo(last);
            if (cmp > 0)
            {
                _last[key] = incoming;
                AppliedCount++;
                return true;
            }

            if (cmp == 0)
            {
                // 同一毫秒同一座位 = 同一条报文（重传/回环），按"已应用"处理即可
                AppliedCount++;
                return true;
            }

            // 同一毫秒不同座位：座位号已经在比较里分出了先后（cmp != 0），
            // 所以走到这里一定是"真的更旧"。
            if (incoming.Ms == last.Ms) TieBreakCount++;

            DiscardedCount++;
            return false;
        }

        /// <summary>换一局 / 重连时清账。</summary>
        public void Reset()
        {
            _last.Clear();
            AppliedCount = 0;
            DiscardedCount = 0;
            TieBreakCount = 0;
        }

        /// <summary>一行汇总，方便贴进报告。</summary>
        public string Summary()
        {
            return $"[Coop][数据定序] 应用 {AppliedCount}，丢弃旧序 {DiscardedCount}，" +
                   $"同毫秒靠座位分先后 {TieBreakCount}（窗 {WindowMs}ms，启用 {Enabled}）";
        }
    }
}
