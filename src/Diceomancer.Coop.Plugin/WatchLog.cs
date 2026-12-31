using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 被动监测器：**不驱动游戏**，只把"你打一局时到底发生了什么"记成一份可读的日志。
    ///
    /// 开关：环境变量 <c>DICE_COOP_WATCH=1</c>（不设就什么也不做）。
    /// 产物：<c>BepInEx\coop-watch.log</c>（追加写，一行一件事）。
    ///
    /// 记什么：
    ///   · 战斗开始 / 结束（场上几个怪、各自上限）
    ///   · 敌人快照变化（血量、意图、状态 —— 都是从 `EnemySync.SnapshotForCheck()` 拿的同一份格式）
    ///   · 每张被打出的牌（牌名 + 牌面数字）
    ///   · 战斗百科里"被改过的规则值"变化（手牌上限、能量槽容量这些）
    ///
    /// 为什么只做"记录而不驱动"：意图是数据驱动的闭包（`EnemyIntentionSpecial`），
    /// 光靠反射列不全；只有真打起来才知道这一局到底出现了哪些意图、它们改了什么。
    /// </summary>
    internal static class WatchLog
    {
        private static bool _on;
        private static string _path;
        private static readonly object _Gate = new object();

        private static float _nextEnemy;
        private static float _nextRule;
        private static float _nextPlayer;
        private static string _lastPlayer = "";
        private static string _lastEnemy = "";
        private static string _lastRules = "";
        private static bool _inBattle;
        private static int _battleNo;

        private static MethodInfo _cardCasted;
        private static FieldInfo _fName;          // CardBase._cardName / CardCoreInfo.CardName
        private static bool _cardProbed;

        internal static bool Enabled => _on;

        internal static void Install(Harmony harmony)
        {
            try
            {
                if (Environment.GetEnvironmentVariable("DICE_COOP_WATCH") != "1") return;

                // 目录直接用 InstanceLog 算好的那个（BepInEx 根），不要自己往上猜
                string dir = InstanceLog.Folder;
                if (string.IsNullOrEmpty(dir)) dir = AppDomain.CurrentDomain.BaseDirectory;
                _path = Path.Combine(dir, "coop-watch." + InstanceLog.Tag + ".log");

                _on = true;
                Line("===== 监测开始（被动记录，不操作游戏）=====");

                // 每打出一张牌记一行
                foreach (var t in StaticReferences.GameAssembly().GetTypes())
                {
                    if (t.Name != "CardBase" || t.Namespace != "Card") continue;
                    _cardCasted = t.GetMethod("CardCasted",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    break;
                }
                if (_cardCasted != null)
                {
                    harmony.Patch(_cardCasted,
                        postfix: new HarmonyMethod(typeof(WatchLog).GetMethod(nameof(OnCardCasted),
                            BindingFlags.NonPublic | BindingFlags.Static)));
                    DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 监测程序：已开（日志 → " + _path + "）");
                }
                else
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ⚠ 监测程序：找不到 CardBase.CardCasted，只能记战斗与规则");
                }
            }
            catch (Exception ex)
            {
                _on = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop] ⚠ 监测程序没装上：" + ex.Message);
            }
        }

        // ── 记录入口 ───────────────────────────────────────────────

        private static void OnCardCasted(object __instance)
        {
            if (!_on) return;
            try
            {
                string name = CardName(__instance);
                string nums = CardNumbers(__instance);
                Line("[出牌] " + name + (nums.Length > 0 ? "（" + nums + "）" : ""));
            }
            catch { }
        }

        internal static void Tick()
        {
            if (!_on) return;
            try
            {
                float now = (float)CoopClock.Seconds;

                // 战斗起止 + 敌人快照：每 0.5 秒看一次，变了才写
                if (now >= _nextEnemy)
                {
                    _nextEnemy = now + 0.5f;

                    bool fighting = EnemySync.AnyEnemy;
                    if (fighting && !_inBattle)
                    {
                        _inBattle = true;
                        _battleNo++;
                        Line("=== 战斗 " + _battleNo + " 开始 ===  " + EnemySync.SnapshotForCheck());
                        // 百科全表（基线 + 被改的）：每场战斗开始记一次，确认"哪条变了/哪条本来是多少"
                        Line("[百科] " + RuleSync.DumpAll());
                        Line("[牌堆] " + ProbePiles());
                    }
                    else if (!fighting && _inBattle)
                    {
                        _inBattle = false;
                        Line("=== 战斗 " + _battleNo + " 结束 ===");
                        _lastEnemy = "";
                    }

                    if (fighting)
                    {
                        string snap = EnemySync.SnapshotForCheck();
                        if (snap != _lastEnemy)
                        {
                            Line("[敌人] " + Diff(_lastEnemy, snap));
                            _lastEnemy = snap;
                        }
                    }
                }

                // 战斗百科规则值：每秒看一次
                if (now >= _nextRule)
                {
                    _nextRule = now + 1f;
                    Dictionary<string, int> values;
                    string sig = RuleSync.Capture(out values);
                    if (sig != _lastRules)
                    {
                        Line("[规则] " + RuleDiff(_lastRules, sig));
                        Line("[百科全表] " + RuleSync.DumpAll());
                    }
                }

                // 玩家自己：血 / 金 / 手牌 / 抽牌堆 / 弃牌堆 —— 每 0.5 秒看一次。
                // 之前完全没记玩家，导致"怪打了你多少"这种最关键的信息全丢了。
                if (now >= _nextPlayer)
                {
                    _nextPlayer = now + 0.5f;
                    var st = PlayerStateSync.Capture();
                    if (st != null)
                    {
                        string sig = st.Hp + "/" + st.MaxHp + " 金" + st.Gold +
                                     " " + PileNumbers() +
                                     (st.Down != 0 ? " 已倒下" : "");
                        if (sig != _lastPlayer)
                        {
                            Line("[玩家] " + sig);
                            _lastPlayer = sig;
                        }
                    }
                }
            }
            catch { }
        }

        // ── 差异描述（让日志能直接读懂） ─────────────────────────────

        /// <summary>
        /// 把两份敌人快照的差异说成人话：`怪 3 血 12/20 → 8/20`、`怪 3 意图变了`。
        /// 快照格式见 `EnemySync.SnapshotForCheck()`：`编号:血/上限/意图条数|状态`，外层用 record separator 连。
        /// </summary>
        private static string Diff(string before, string after)
        {
            if (before.Length == 0) return after;

            var a = Split(before);
            var b = Split(after);
            var parts = new List<string>();

            foreach (var kv in b)
            {
                if (!a.TryGetValue(kv.Key, out string old)) { parts.Add("怪 " + kv.Key + " 出现：" + kv.Value); continue; }
                if (old == kv.Value) continue;

                var o = old.Split('/', '|');
                var n = kv.Value.Split('/', '|');
                if (o.Length >= 2 && n.Length >= 2 && o[0] != n[0])
                    parts.Add("怪 " + kv.Key + " 血 " + o[0] + "/" + o[1] + " → " + n[0] + "/" + n[1]);
                else if (o.Length >= 3 && n.Length >= 3 && o[2] != n[2])
                    parts.Add("怪 " + kv.Key + " 意图变了（" + o[2] + " → " + n[2] + " 条）");
                else
                    parts.Add("怪 " + kv.Key + " 状态变了");
            }

            foreach (var kv in a)
                if (!b.ContainsKey(kv.Key)) parts.Add("怪 " + kv.Key + " 不在了");

            return parts.Count == 0 ? "（无变化）" : string.Join("；", parts.ToArray());
        }

        private static Dictionary<string, string> Split(string snap)
        {
            var d = new Dictionary<string, string>();
            foreach (var item in snap.Split('\u001E'))
            {
                if (item.Length == 0) continue;
                int c = item.IndexOf(':');
                if (c <= 0) continue;
                d[item.Substring(0, c)] = item.Substring(c + 1);
            }
            return d;
        }

        private static string RuleDiff(string before, string after)
        {
            if (before.Length == 0 && after.Length == 0) return "（没有改过的规则）";
            if (after.Length == 0) return "全部恢复默认（" + before + "）";

            var old = ParseKv(before);
            var cur = ParseKv(after);
            var parts = new List<string>();
            foreach (var kv in cur)
            {
                if (!old.TryGetValue(kv.Key, out int v)) parts.Add(kv.Key + " " + kv.Value);
                else if (v != kv.Value) parts.Add(kv.Key + " " + v + " → " + kv.Value);
            }
            foreach (var kv in old)
                if (!cur.ContainsKey(kv.Key)) parts.Add(kv.Key + " " + kv.Value + " → 默认");

            return parts.Count == 0 ? "（无变化）" : string.Join("；", parts.ToArray());
        }

        private static Dictionary<string, int> ParseKv(string sig)
        {
            var d = new Dictionary<string, int>();
            foreach (var item in sig.Split(';'))
            {
                int eq = item.IndexOf('=');
                if (eq <= 0) continue;
                int v;
                if (int.TryParse(item.Substring(eq + 1), out v)) d[item.Substring(0, eq)] = v;
            }
            return d;
        }

        // ── 读牌面 ─────────────────────────────────────────────────

        private static string CardName(object card)
        {
            try
            {
                EnsureCardRefs(card.GetType());
                if (_fName != null)
                {
                    var v = _fName.GetValue(card);
                    if (v is string s && s.Length > 0) return s;
                }

                // 备用路线：GetCardCoreInfo() → CardName；再不行找 CardSo
                var t = card.GetType();
                var gi = t.GetMethod("GetCardCoreInfo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var info = gi?.Invoke(card, null);
                if (info != null)
                {
                    var fi = info.GetType().GetField("CardName",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (fi?.GetValue(info) is string n2 && n2.Length > 0) return n2;
                }

                foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (!f.Name.ToLowerInvariant().Contains("cardso")) continue;
                    var so = f.GetValue(card);
                    if (so == null) continue;
                    foreach (var nf in so.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (nf.FieldType != typeof(string)) continue;
                        var low = nf.Name.ToLowerInvariant();
                        if (!low.Contains("name")) continue;
                        if (nf.GetValue(so) is string n3 && n3.Length > 0) return n3;
                    }
                }

                return t.Name;   // 实在读不到就把类型名写出来，下次好查
            }
            catch { return "?"; }
        }

        private static Type _cmType;
        private static object _cmCached;

        private static object CardManagerInstance()
        {
            try
            {
                if (_cmType == null)
                {
                    var asm = StaticReferences.GameAssembly();
                    _cmType = asm?.GetType("Combat.CardManager");
                }
                if (_cmType == null) return null;

                if (_cmCached is UnityEngine.Object uo && uo == null) _cmCached = null;
                if (_cmCached != null) return _cmCached;

                var fld = _cmType.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (fld != null) _cmCached = fld.GetValue(null);
                if (_cmCached == null)
                {
                    var prp = _cmType.GetProperty("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (prp != null) _cmCached = prp.GetValue(null, null);
                }
                return _cmCached;
            }
            catch { return null; }
        }

        private static object FieldOf(object cm, string name)
        {
            try
            {
                if (cm == null || _cmType == null) return null;
                var f = _cmType.GetField(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f?.GetValue(cm);
            }
            catch { return null; }
        }

        /// <summary>对象里那个能被骰子改的数字（`rNumber.GetStableIntNumber()`）。</summary>
        private static string RNumberOf(object obj)
        {
            try
            {
                if (obj == null) return "-";
                var rf = obj.GetType().GetField("rNumber",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var rn = rf?.GetValue(obj);
                if (rn == null) return "-";

                var gm = rn.GetType().GetMethod("GetStableIntNumber",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (gm != null) return Convert.ToString(gm.Invoke(rn, null));

                var gi = rn.GetType().GetProperty("RNumberValue",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (gi != null) return Convert.ToString(gi.GetValue(rn, null));
                return "?";
            }
            catch { return "!"; }
        }

        /// <summary>列表类字段的元素个数（手牌 / 坟场 / 消耗 / 牌堆残留）。</summary>
        private static string CountOf(object obj)
        {
            try
            {
                if (obj == null) return "-";
                if (obj is System.Collections.ICollection c) return c.Count.ToString();
                var p = obj.GetType().GetProperty("Count",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null) return Convert.ToString(p.GetValue(obj, null));
                return "-";
            }
            catch { return "!"; }
        }

        /// <summary>
        /// 紧凑版：每 0.5 秒跟着 `[玩家]` 行一起写。`抽`/`弃`是那两个能被骰子改的 rNumber，
        /// `耗`/`坟`/`手`/`栈`是列表长度。改一次弃牌堆，这里就会出现变化。
        /// </summary>
        internal static string PileNumbers()
        {
            var cm = CardManagerInstance();
            if (cm == null) return "牌堆=?";
            return "抽" + RNumberOf(FieldOf(cm, "drawPile")) +
                   " 弃" + RNumberOf(FieldOf(cm, "discardPile")) +
                   " 耗" + CountOf(FieldOf(cm, "cardExerted")) +
                   " 坟" + CountOf(FieldOf(cm, "cardGrave")) +
                   " 手" + CountOf(FieldOf(cm, "cardHand")) +
                   " 栈" + CountOf(FieldOf(cm, "cardStack"));
        }

        /// <summary>
        /// 把 `CardManager` 上跟"堆"有关的东西全部原样列出来：字段名 / 对象类型 / 子物体数 /
        /// 里面的 `rNumber` 值。目的：搞清"抽牌堆 / 弃牌堆"那两个能改的数字到底挂在哪个对象上，
        /// 而不是我猜一个字段名就去读（`discardPile` 读出来一直是 0 就是这个原因）。
        /// </summary>
        private static string ProbePiles()
        {
            try
            {
                // 单人测试时没有联机运行时，这里不依赖 rt，直接用游戏程序集。
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return "（拿不到游戏程序集）";

                var cmType = asm.GetType("Combat.CardManager");
                if (cmType == null) return "（找不到 CardManager）";

                object cm = null;
                var fld = cmType.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (fld != null) cm = fld.GetValue(null);
                if (cm == null)
                {
                    var prp = cmType.GetProperty("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (prp != null) cm = prp.GetValue(null, null);
                }
                if (cm == null) return "（CardManager 还没实例）";

                string[] names = { "drawPile", "discardPile", "cardGrave", "cardExerted", "cardHand", "cardStack" };
                var parts = new List<string>();
                foreach (var name in names)
                {
                    var f = cmType.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f == null) { parts.Add(name + "=无此字段"); continue; }

                    object v;
                    try { v = f.GetValue(cm); } catch { parts.Add(name + "=读不出"); continue; }
                    if (v == null) { parts.Add(name + "=null"); continue; }

                    var sb = new System.Text.StringBuilder();
                    sb.Append(name).Append(":").Append(v.GetType().Name);

                    // 子物体数（手牌 / 坟场这种是容器物体，数量 = 子物体个数）
                    try
                    {
                        var comp = v as UnityEngine.Component;
                        if (comp != null) sb.Append("/子").Append(comp.transform.childCount);
                        else
                        {
                            var go = v as UnityEngine.GameObject;
                            if (go != null) sb.Append("/子").Append(go.transform.childCount);
                        }
                    }
                    catch { }

                    // 里面有没有 rNumber（能被骰子改的数字）
                    try
                    {
                        var rf = v.GetType().GetField("rNumber",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (rf != null)
                        {
                            var rn = rf.GetValue(v);
                            if (rn != null)
                            {
                                var gm = rn.GetType().GetMethod("GetStableIntNumber",
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                object n = gm != null ? gm.Invoke(rn, null) : null;
                                if (n == null)
                                {
                                    var gi = rn.GetType().GetProperty("RNumberValue",
                                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                    if (gi != null) n = gi.GetValue(rn, null);
                                }
                                sb.Append("/rNumber=").Append(n ?? "?");
                            }
                        }
                    }
                    catch { }

                    parts.Add(sb.ToString());
                }
                return string.Join("  ", parts.ToArray());
            }
            catch (Exception ex)
            {
                return "探测失败：" + ex.Message;
            }
        }

        /// <summary>牌面上当前显示的数字（骰子改过就是改后的值）。</summary>
        private static string CardNumbers(object card)
        {
            try
            {
                var getInfo = card.GetType().GetMethod("GetCardCoreInfo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var info = getInfo?.Invoke(card, null);
                if (info == null) return "";
                return NumbersOf(info, 0);
            }
            catch { return ""; }
        }

        private static string NumbersOf(object obj, int depth)
        {
            if (obj == null || depth > 2) return "";
            var parts = new List<string>();
            try
            {
                foreach (var f in obj.GetType().GetFields(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    string n = f.Name.ToLowerInvariant();
                    if (!(n.Contains("number") || n.Contains("value") || n.Contains("amount") ||
                          n.Contains("damage") || n.Contains("block"))) continue;

                    object v = f.GetValue(obj);
                    if (v is int i) { parts.Add(i.ToString()); continue; }
                    if (v is float fl) { parts.Add(fl.ToString("0.##")); continue; }
                    if (v == null) continue;

                    var inner = NumbersOf(v, depth + 1);
                    if (inner.Length > 0) parts.Add(inner);
                }
            }
            catch { }
            return string.Join(",", parts.ToArray());
        }

        private static void EnsureCardRefs(Type cardType)
        {
            if (_cardProbed) return;
            _cardProbed = true;
            try
            {
                // 先找 CardBase 自己身上的牌名字段（`cardName` / `_cardName`）
                foreach (var f in cardType.GetFields(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (f.FieldType != typeof(string)) continue;
                    var low = f.Name.ToLowerInvariant();
                    if (low == "cardname" || low == "_cardname") { _fName = f; return; }
                }

                var getInfo = cardType.GetMethod("GetCardCoreInfo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var infoType = getInfo?.ReturnType;
                _fName = infoType?.GetField("CardName",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fName != null && _fName.FieldType != typeof(string)) _fName = null;
            }
            catch { }
        }

        // ── 输出 ───────────────────────────────────────────────────

        private static void Line(string text)
        {
            try
            {
                lock (_Gate)
                {
                    File.AppendAllText(_path,
                        "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + text + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch { }
        }

        internal static void Reset()
        {
            _lastEnemy = "";
            _lastRules = "";
            _inBattle = false;
            _battleNo = 0;
        }
    }
}
