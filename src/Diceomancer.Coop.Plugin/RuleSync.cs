using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>战斗百科里被骰子改过的规则值（`RuleChange_xx` 标记）。只在一场战斗内有效。</summary>
    [Serializable]
    internal class RuleValuesAction
    {
        public string Text = "";
        public int FromPeer = -1;
    }

    /// <summary>    /// 战斗百科（基本规则）里那些"能被骰子改的数字"的同步。
    ///
    /// 用户 m07309 用截图确认了机制：
    ///   · 卡牌图鉴里的「至尊骰」是死的，改不动
    ///   · **战斗百科**里带数字的条目（手牌上限 16 → 改成 2）是可以被骰子改的
    ///   · 这种修改**只持续一场战斗**
    ///
    /// 数据落点（`IlRefScan --dump-method 'Collection.Rules.RuleManager::GetCurrentValueOfRule'` 实测）：
    ///   `GetCurrentValueOfRule(name)` = 先读
    ///   `CampaignManager.Instance.GetStoryMarkerInfoCollection()
    ///        .GetStoryMarkerProgress("RuleChange_" + name)`，
    ///   读出来 ≤ 0 时退回静态默认表 `RuleManager.RuleIdAndItsDefaultRNumberValue[name]`。
    ///
    /// 也就是说规则值就是**战役标记**里的一串 `RuleChange_xxx`。
    /// 那同步就很好办了：谁改了，把这一批标记值发出去，别人照着写回，
    /// 再调 `RuleManager.RuleBeenChangedRefresh()` 让界面/判定刷新。
    /// 「只持续一场战斗」不用我管 —— 两端各自的 `RuleManager.BattleEnd()` 都会清。
    /// </summary>
    internal static class RuleSync
    {
        private const string Prefix = "RuleChange_";

        /// <summary>StatePusher 的键（const string，不拼串，零分配）。</summary>
        private const string Key = StatePusher.KeyRule;

        private static bool _failed;
        private static Type _ruleType;
        private static FieldInfo _defaults;
        private static object _ruleInstance;
        private static MethodInfo _refresh;

        private static object _campaign;      // CampaignManager.Instance
        private static MethodInfo _getCollection;
        private static MethodInfo _getMarker;
        private static MethodInfo _setMarker;

        private static string _lastSent = "";
        private static uint _lastPushedGen;
        private static readonly Dictionary<string, int> _last = new Dictionary<string, int>();

        internal static void Resolve()
        {
            try
            {
                _ruleType = FindType("RuleManager");
                if (_ruleType == null) { _failed = true; return; }

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
                _defaults = _ruleType.GetField("RuleIdAndItsDefaultRNumberValue", Any);
                _refresh = _ruleType.GetMethod("RuleBeenChangedRefresh", Any);

                var instField = _ruleType.GetField("Instance", Any);
                if (instField != null && instField.IsStatic) _ruleInstance = instField.GetValue(null);

                var campaignType = FindType("CampaignManager");
                if (campaignType == null) { _failed = true; DiceCoopPlugin.Log?.LogWarning("[Coop] ⚠ 规则同步：找不到 CampaignManager"); return; }

                var camInst = campaignType.GetField("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                _campaign = camInst?.GetValue(null);
                _getCollection = campaignType.GetMethod("GetStoryMarkerInfoCollection", Any);

                var collType = _getCollection?.ReturnType;
                if (collType != null)
                {
                    _getMarker = collType.GetMethod("GetStoryMarkerProgress", Any);
                    _setMarker = collType.GetMethod("SetMarkerProgress", Any);
                }

                if (_getCollection == null || _getMarker == null || _setMarker == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ⚠ 规则同步：标记接口没找全，规则同步关闭");
                    return;
                }

                // CampaignManager.Instance 在插件 Awake 这会儿可能还没赋值 —— 不在初始化时判死，等它出现。
                // （`CampaignManager` 里 `Instance` 是字段，`GetStoryMarkerInfoCollection()` 是实例方法）

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 规则同步：已就绪（战斗百科里被骰子改的数字会同步，一场战斗内有效）");

                // 登记 key（并置脏一次）：本局第一次同步不该等"下一次变化"。
                StatePusher.MarkDirty(Key);

                // 把覆盖范围写进日志：规则表里有多少条、都是哪些。
                // 这样"到底能抓多少字段"是日志里能看到的数字，不是我嘴上说的。
                try
                {
                    var ids = RuleIds();
                    string head = ids.Count <= 8
                        ? string.Join(",", ids.ToArray())
                        : string.Join(",", ids.GetRange(0, 8).ToArray()) + ",…";
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][规则] 规则表共 {ids.Count} 条，逐条按 `RuleChange_<id>` 读。前几条：{head}");
                }
                catch { }
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 规则同步初始化失败：" + e.Message);
            }
        }

        /// <summary>取 <c>CampaignManager.Instance</c>；不在局里时会是 null，每次都现取。</summary>
        private static object Campaign()
        {
            if (_campaign is UnityEngine.Object uo && uo == null) _campaign = null;
            if (_campaign != null) return _campaign;
            try
            {
                var t = FindType("CampaignManager");
                var f = t?.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _campaign = f?.GetValue(null);
            }
            catch { }
            return _campaign;
        }

        private static object Collection()
        {
            try
            {
                var cam = Campaign();
                if (cam == null) return null;
                return _getCollection.Invoke(cam, null);
            }
            catch { return null; }
        }

        private static List<string> RuleIds()
        {
            var list = new List<string>();
            try
            {
                var dict = _defaults?.GetValue(null) as IDictionary;
                if (dict == null) return list;
                foreach (var k in dict.Keys) if (k is string s) list.Add(s);
                list.Sort(StringComparer.Ordinal);
            }
            catch { }
            return list;
        }

        /// <summary>
        /// 规则表**全部条目**连当前值一起列（`id=默认值`，被改过的写成 `id*=新值(默认)`）。
        /// 监测用：只记"改过的"看不见基线，也判断不出某一条到底变没变。
        /// </summary>
        internal static string DumpAll()
        {
            if (_failed) return "";
            try
            {
                var coll = Collection();
                var dict = _defaults?.GetValue(null) as IDictionary;
                if (coll == null || dict == null) return "";

                var ids = RuleIds();
                var parts = new List<string>(ids.Count);
                foreach (var id in ids)
                {
                    int def = 0, cur = 0;
                    try { def = Convert.ToInt32(dict[id]); } catch { }
                    try
                    {
                        var v = _getMarker.Invoke(coll, new object[] { Prefix + id });
                        cur = v != null ? Convert.ToInt32(v) : 0;
                    }
                    catch { }

                    parts.Add(cur > 0 && cur != def
                        ? id + "*=" + cur + "(" + def + ")"
                        : id + "=" + def);
                }
                return string.Join(";", parts.ToArray());
            }
            catch (Exception ex)
            {
                return "读取失败：" + ex.Message;
            }
        }

        /// <summary>当前所有"被改过"的规则值：`id=值`，排序后用 `;` 连起来。</summary>
        internal static string Capture(out Dictionary<string, int> values)
        {
            values = new Dictionary<string, int>();
            if (_failed) return "";
            var coll = Collection();
            if (coll == null) return "";

            foreach (var id in RuleIds())
            {
                try
                {
                    var v = _getMarker.Invoke(coll, new object[] { Prefix + id });
                    int n = v != null ? Convert.ToInt32(v) : 0;
                    if (n > 0) values[id] = n;
                }
                catch { }
            }

            var parts = new List<string>(values.Count);
            foreach (var kv in values) parts.Add(kv.Key + "=" + kv.Value);
            parts.Sort(StringComparer.Ordinal);
            return string.Join(";", parts.ToArray());
        }

        internal static void Tick()
        {
            try
            {
                if (_failed) return;
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return;

                // 只在"可能被改过"的时候才读表 —— 读表要按规则表逐条反射，是全仓最贵的一次读。
                // 置脏的地方：RuleSync.NotePossibleChange()（由 RNumber 写入点转发过来）。
                if (!StatePusher.Consume(Key, out uint forceGen)) return;

                Dictionary<string, int> now;
                string sig = Capture(out now);
                // ForceAll/ForceKey 的代数变化必须真重发一次（旧代码只看 sig，重对齐时会被早退吞掉）。
                if (forceGen == _lastPushedGen && sig == _lastSent) return;

                _lastPushedGen = forceGen;
                _lastSent = sig;
                _last.Clear();
                foreach (var kv in now) _last[kv.Key] = kv.Value;

                if (sig.Length == 0) return;   // 没有改过的规则就不发（刚恢复默认时也一样）

                Sync.Send(new RuleValuesAction
                {
                    Text = Sig(now),
                    FromPeer = DiceCoopPlugin.LocalPeerIndex,
                });

                DiceCoopPlugin.Log?.LogInfo("[Coop][规则] 发现规则被改过，广播出去：" + sig);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][规则] 推送失败：" + e.Message);
            }
        }

        internal static ExecuteOutcome ApplyRemote(RuleValuesAction act)
        {
            try
            {
                if (_failed || act == null) return ExecuteOutcome.Discarded;
                var coll = Collection();
                if (coll == null) return ExecuteOutcome.Discarded;

                var want = Parse(act.Text);
                int changed = 0;

                // 1) 对齐对方有的
                foreach (var kv in want)
                {
                    try
                    {
                        var cur = _getMarker.Invoke(coll, new object[] { Prefix + kv.Key });
                        int n = cur != null ? Convert.ToInt32(cur) : 0;
                        if (n == kv.Value) continue;
                        _setMarker.Invoke(coll, new object[] { Prefix + kv.Key, kv.Value });
                        changed++;
                    }
                    catch { }
                }

                // 2) 自己这边多出来的清掉（规则值是共享的，两端必须一致）
                var mine = new Dictionary<string, int>();
                string mySig = Capture(out mine);
                if (mySig != act.Text)
                {
                    foreach (var kv in mine)
                    {
                        if (want.ContainsKey(kv.Key)) continue;
                        try { _setMarker.Invoke(coll, new object[] { Prefix + kv.Key, 0 }); changed++; } catch { }
                    }
                }

                if (changed > 0)
                {
                    try { _refresh?.Invoke(_ruleInstance ?? _ruleType, null); } catch { }
                    DiceCoopPlugin.Log?.LogInfo("[Coop][规则] 按对方的内容改写了 " + changed + " 条规则：" + act.Text);
                }

                // 别把自己刚应用的结果又发回去
                Dictionary<string, int> after;
                _lastSent = Capture(out after);

                return ExecuteOutcome.Applied;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][规则] 应用失败：" + e.Message);
                return ExecuteOutcome.Discarded;
            }
        }

        /// <summary>
        /// 可能有一条规则被改过。骰子改数值走的是唯一的写入点 `RNumber.SetNumberRegular`，
        /// 由 <see cref="AscensionSync.OnNumberWritten"/> 转发过来。
        /// 这里**只置脏**，读规则表留到 Tick 里做（读表贵，不能每帧跑）。
        /// </summary>
        internal static void NotePossibleChange()
        {
            if (_failed) return;
            StatePusher.MarkDirty(Key);
        }

        internal static void Reset()
        {
            _lastSent = "";
            _last.Clear();
            StatePusher.MarkDirty(Key);   // 新一局要重新对齐
        }

        private static string Sig(Dictionary<string, int> d)
        {
            var parts = new List<string>(d.Count);
            foreach (var kv in d) parts.Add(kv.Key + "=" + kv.Value);
            parts.Sort(StringComparer.Ordinal);
            return string.Join(";", parts.ToArray());
        }

        private static Dictionary<string, int> Parse(string sig)
        {
            var d = new Dictionary<string, int>();
            if (string.IsNullOrEmpty(sig)) return d;
            foreach (var part in sig.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                int v;
                if (int.TryParse(part.Substring(eq + 1), out v)) d[part.Substring(0, eq)] = v;
            }
            return d;
        }

        private static Type FindType(string name)
        {
            foreach (var t in StaticReferences.GameAssembly().GetTypes())
                if (t.Name == name || t.FullName == name) return t;
            return null;
        }
    }
}
