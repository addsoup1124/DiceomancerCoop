using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 地图内容的同步。
    ///
    /// **为什么必须有这一步**：两台机器各跑各的 `ChapterMapGenerator`，
    /// 同一个 `NodeID`（比如「节点5:3」）在两边是**完全不同的地方** ——
    /// 实测就是主机那边是乌鸦、客户端那边是青苔怪，走同一个节点却进了两场不同的战斗。
    /// 命令镜像只能保证"两台都执行了『去5:3』"，保证不了"5:3 是同一个地方"。
    ///
    /// **做法（IL 实测确认）**：`MapNode.GetMapNodeInfo()` / `MapNode.SetByMapNodeInfo(info)`
    /// 是这对读写方法，`MapNodeInfo` 里就是节点类型的全部内容（nodeType / isHome / isChapterEnd /
    /// 可能遭遇的敌人 `string[]` / 可能遭遇的剧情 `string[]` / 特殊图标名 / 小游戏名 / 颜色 / 深度 /
    /// 连接关系 `NodeID[]`）。所以按 `NodeID` 对号入座、把主机的 info 灌进客户端的节点即可。
    ///
    /// **两条硬教训**：
    ///   1. **绝不销毁节点对象重建。** 销毁之后 `MapManager` / `MapPlayerTracker` / `HeroManager`
    ///      手里还握着旧 `MapNode` 引用，下一次旅行 `HeroManager.MoveHero(currentNode)` 就
    ///      `NullReferenceException`（实测报过整条栈）。
    ///   2. **不要依赖 `ChapterMapGeneratorBase`。** 地图生成完它经常已经不在场景里了，
    ///      抓不到就是 null，日志里一行都不会有 —— 之前"推送地图"从来没真的跑过就是这个原因。
    ///      节点组件一直挂在场上，按节点走最稳。
    /// </summary>
    internal static class MapSync
    {
        private static bool _resolved;
        private static bool _failed;

        private static Type _mapNodeT;      // World.NewMap.MapNode
        private static Type _infoT;         // World.NewMap.MapNodeInfo
        private static Type _nodeIdT;       // World.NewMap.NodeID
        private static MethodInfo _getInfoM;
        private static MethodInfo _setNodeM;
        private static FieldInfo _niNodeIdF;   // MapNodeInfo.nodeID
        private static FieldInfo _idSectionF;  // NodeID.sectionIndex
        private static FieldInfo _idNodeF;     // NodeID.nodeIndex

        // —— 只用来看"两端地图到底哪一项不同"的字段（不参与同步）——
        private static FieldInfo _niTypeF;      // nodeType
        private static FieldInfo _niNextF;      // nextNodeIDs
        private static FieldInfo _niIconF;      // specialIconName
        private static FieldInfo _niColorF;     // nodeColorE
        private static FieldInfo _niPosF;       // localPosition
        private static FieldInfo _niEnemiesF;   // possibleEncounterEnemies

        private static string _lastPushed;
        private static int _applied;

        internal static int Applied => _applied;

        internal static bool Ready
        {
            get
            {
                Resolve();
                return !_failed && _mapNodeT != null && _infoT != null && _getInfoM != null && _setNodeM != null;
            }
        }

        private static void Resolve()
        {
            if (_resolved || _failed) return;
            try
            {
                var asm = StaticReferences.GameAssembly();
                _mapNodeT = asm.GetType("World.NewMap.MapNode");
                _infoT = asm.GetType("World.NewMap.MapNodeInfo");
                _nodeIdT = asm.GetType("World.NewMap.NodeID");

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                if (_mapNodeT != null)
                {
                    _getInfoM = _mapNodeT.GetMethod("GetMapNodeInfo", F);
                    _setNodeM = _mapNodeT.GetMethod("SetByMapNodeInfo", F);
                }
                if (_infoT != null)
                {
                    _niNodeIdF = _infoT.GetField("nodeID", F);
                    _niTypeF = _infoT.GetField("nodeType", F);
                    _niNextF = _infoT.GetField("nextNodeIDs", F);
                    _niIconF = _infoT.GetField("specialIconName", F);
                    _niColorF = _infoT.GetField("nodeColorE", F);
                    _niPosF = _infoT.GetField("localPosition", F);
                    _niEnemiesF = _infoT.GetField("possibleEncounterEnemies", F);
                }
                if (_nodeIdT != null)
                {
                    _idSectionF = _nodeIdT.GetField("sectionIndex", F);
                    _idNodeF = _nodeIdT.GetField("nodeIndex", F);
                }

                if (_mapNodeT == null || _infoT == null || _getInfoM == null || _setNodeM == null ||
                    _niNodeIdF == null || _idSectionF == null || _idNodeF == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 解析类型失败（游戏版本变了？）");
                    return;
                }

                _resolved = true;
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 解析失败：" + ex.Message);
            }
        }

        /// <summary>`NodeID` → `段号:节点号`，这是两端唯一能对上的身份。</summary>
        private static string KeyOf(object nodeInfo)
        {
            try
            {
                var id = _niNodeIdF.GetValue(nodeInfo);
                if (id == null) return null;
                return _idSectionF.GetValue(id) + ":" + _idNodeF.GetValue(id);
            }
            catch { return null; }
        }

        /// <summary>
        /// 场上所有地图节点（不区分在哪一段）。
        ///
        /// 地图**内容**不靠这里同步 —— 内容由战役种子派生，种子一致内容就一致
        /// （用户 m09652：种子本身就是游戏的内容，不需要按坐标逐个写过去）。
        /// 这里只给"哪些节点已完成"用。
        /// </summary>
        /// <summary>
        /// 本机地图节点的**去重键表**（按 NodeKey 排好序）。
        ///
        /// 为什么不能直接数对象：场景里会残留没有 NodeID 的节点对象（一端 44、另一端 45
        /// 就是这么来的），按对象数比永远"不一致"。按 `段号:节点号` 去重才是真正的地图结构。
        /// </summary>
        internal static System.Collections.Generic.List<string> DistinctKeys()
        {
            var list = new System.Collections.Generic.List<string>();
            try
            {
                var nodes = NodesSnapshot();
                if (nodes == null) return list;
                foreach (var n in nodes)
                {
                    string k = NodeKey(n);
                    if (!string.IsNullOrEmpty(k) && !list.Contains(k)) list.Add(k);
                }
                list.Sort(string.CompareOrdinal);
            }
            catch { }
            return list;
        }
        /// <summary>本机地图节点的键（排序后逗号连），用来和队友逐个比谁多了谁少了。</summary>
        internal static string KeysText()
        {
            try
            {
                return string.Join(",", DistinctKeys());
            }
            catch { return ""; }
        }

        private static bool _structureLogged;
        private static int _structureLoggedGen = -1;

        /// <summary>
        /// 把本机每个节点的**内容**打出来（类型/图标/后继/怪表/坐标），只写日志、不同步。
        ///
        /// 用途：两端同种子却"看起来不一样"时，靠这一行能判断到底是
        /// ① 节点类型不同（种子没生效）② 后继不同（连线不同）③ 只是图标/坐标不同。
        /// </summary>
        internal static void LogStructureOnce(string why)
        {
            if (_structureLoggedGen == MapRng.GenerationIndex) return;
            try
            {
                var nodes = NodesSnapshot();
                if (nodes == null) return;   // 地图还没长出来，下次再看

                var lines = new System.Collections.Generic.List<string>();
                foreach (var n in nodes)
                {
                    string key = NodeKey(n);
                    if (string.IsNullOrEmpty(key)) continue;
                    var info = _getInfoM.Invoke(n, null);
                    if (info == null) continue;

                    string type = Str(_niTypeF, info);
                    string icon = Str(_niIconF, info);
                    string color = Str(_niColorF, info);
                    string next = NextKeys(_niNextF, info);
                    string foes = Arr(_niEnemiesF, info);
                    string pos = Pos(_niPosF, info);
                    lines.Add(key + "=" + type + "|icon=" + icon + "|c=" + color +
                              "|next=" + next + "|foes=" + foes + "|pos=" + pos);
                }
                if (lines.Count < 5) return;    // 还只是残影，等整张图

                _structureLogged = true;
                _structureLoggedGen = MapRng.GenerationIndex;
                lines.Sort(string.CompareOrdinal);

                DiceCoopPlugin.Log?.LogInfo("[Coop][地图结构] " + why + "，第 " + MapRng.GenerationIndex + " 次生成，共 " + lines.Count + " 个节点");
                DiceCoopPlugin.Log?.LogInfo("[Coop][地图结构] 种子现场：" + SeedInfo());
                foreach (var l in lines) DiceCoopPlugin.Log?.LogInfo("[Coop][地图结构] " + l);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图结构] 导出失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 打一次“种子现场”：战役种子、当前章节种子、章名。
        ///
        /// 两端这三项如果完全一样，而地图内容仍然不同，就说明地图生成不（只）吃这个种子，
        /// 得换方向查；如果不一样，就是种子还没真正对齐。
        /// </summary>
        private static string SeedInfo()
        {
            string campaign = "?", chapter = "?", name = "?";
            try
            {
                var asm = StaticReferences.GameAssembly();
                var util = asm.GetType("World.WorldRandomSeedUtil");
                if (util != null)
                {
                    var gc = util.GetMethod("GetCampaignSeed", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                    if (gc != null && gc.GetParameters().Length == 0)
                        campaign = "" + gc.Invoke(null, null);
                    name = CurrentChapter() ?? "?";
                    var gch = util.GetMethod("GetChapterSeed", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                    if (gch != null)
                    {
                        var ps = gch.GetParameters();
                        var args = new object[ps.Length];
                        for (int i = 0; i < ps.Length; i++)
                            args[i] = ps[i].ParameterType == typeof(string) ? (object)name :
                                      (ps[i].ParameterType == typeof(int) ? (object)0 : null);
                        chapter = "" + gch.Invoke(null, args);
                    }
                }
            }
            catch (Exception ex) { chapter = "读失败(" + ex.GetType().Name + ")"; }
            return "战役=" + campaign + " 章节=" + chapter + " 章名=" + name;
        }

        private static string Str(FieldInfo f, object info)
        {
            try { return f == null ? "?" : ("" + f.GetValue(info)); } catch { return "?"; }
        }

        private static string Pos(FieldInfo f, object info)
        {
            try
            {
                if (f == null) return "?";
                var v = f.GetValue(info);
                if (v == null) return "?";
                var t = v.GetType();
                var x = t.GetField("x"); var y = t.GetField("y");
                if (x == null || y == null) return "" + v;
                return Convert.ToSingle(x.GetValue(v)).ToString("0.##") + "," +
                       Convert.ToSingle(y.GetValue(v)).ToString("0.##");
            }
            catch { return "?"; }
        }

        private static string Arr(FieldInfo f, object info)
        {
            try
            {
                if (f == null) return "?";
                var a = f.GetValue(info) as System.Array;
                if (a == null) return "";
                var sb = new System.Text.StringBuilder();
                foreach (var e in a)
                {
                    var s = e as string;
                    s = s ?? ("" + e);
                    if (sb.Length > 0) sb.Append('>');
                    sb.Append(s);
                }
                return sb.ToString();
            }
            catch { return "?"; }
        }

        private static string NextKeys(FieldInfo f, object info)
        {
            try
            {
                if (f == null) return "?";
                var a = f.GetValue(info) as System.Array;
                if (a == null) return "";
                var parts = new System.Collections.Generic.List<string>();
                foreach (var id in a)
                {
                    if (id == null) continue;
                    parts.Add(_idSectionF.GetValue(id) + ":" + _idNodeF.GetValue(id));
                }
                parts.Sort(string.CompareOrdinal);
                return string.Join(",", parts);
            }
            catch { return "?"; }
        }
        internal static object[] NodesSnapshot()
        {
            Resolve();
            if (_failed) return null;
            return AllNodes();
        }

        /// <summary>节点的身份：`段号:节点号`。</summary>
        internal static string NodeKey(object node)
        {
            try
            {
                if (node == null || _getInfoM == null) return null;
                var info = _getInfoM.Invoke(node, null);
                return info == null ? null : KeyOf(info);
            }
            catch { return null; }
        }

        /// <summary>
        /// 节点类型（`World.NodeType` 的整数值）。读不到返回 -1。
        ///
        /// `py -3 tools\enumdump.py build\acs.dll Node` 的实测值：
        ///   Enemy=0 Boss=1 EliteEnemy=2 RestPoint=3 Store=4 Mystery=5 EmptyNode=6
        ///   SmallGame=7 Upgrade=8 Treasure=9 RemoveCard=10 TachiEDialogue=11 ChapterTransition=12
        /// </summary>
        internal static int NodeTypeOf(object node)
        {
            try
            {
                Resolve();
                if (node == null || _getInfoM == null || _niTypeF == null) return -1;
                var info = _getInfoM.Invoke(node, null);
                if (info == null) return -1;
                var v = _niTypeF.GetValue(info);
                return v == null ? -1 : Convert.ToInt32(v);
            }
            catch { return -1; }
        }

        /// <summary>
        /// 只有**战斗**节点需要多人共享"已完成"（用户 m05448：后来者不该重复打同一场）。
        /// 事件 / 篝火 / 删牌 / 升级 / 商店这些是"谁走谁的"，完成情况只看本机，
        /// 队友走过不影响我这一格能不能进。
        /// </summary>
        internal static bool IsBattleNodeType(int t) => t == 0 || t == 1 || t == 2;

        /// <summary>`MapNode.SetVisited()`（生成遮罩 + 写 `visited`）。找不到返回 null。</summary>
        internal static MethodInfo SetVisitedMethod
        {
            get
            {
                Resolve();
                if (_mapNodeT == null) return null;
                if (_setVisitedM == null || _setVisitedM.DeclaringType != _mapNodeT)
                    _setVisitedM = _mapNodeT.GetMethod("SetVisited",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                return _setVisitedM;
            }
        }
        private static MethodInfo _setVisitedM;

        /// <summary>`MapNode.visited` 字段（读/写都走它）。</summary>
        internal static FieldInfo VisitedField
        {
            get
            {
                Resolve();
                if (_mapNodeT == null) return null;
                if (_visitedF == null || _visitedF.DeclaringType != _mapNodeT)
                    _visitedF = _mapNodeT.GetField("visited",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return _visitedF;
            }
        }

        /// <summary>
        /// 玩家此刻所在的 `MapNode` 对象（读 `WorldManager.currentMapNode`）。
        /// 只给日志和"别把脚下这格画成已完成"用；读不到返回 null。
        /// </summary>
        internal static object CurrentMapNode()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var wmT = asm?.GetType("World.WorldManager");
                if (wmT == null) return null;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic
                                       | BindingFlags.Instance | BindingFlags.Static;
                var wm = wmT.GetField("Instance", Any)?.GetValue(null)
                      ?? wmT.GetProperty("Instance", Any)?.GetValue(null);
                if (wm == null) return null;
                return wmT.GetProperty("currentMapNode", Any)?.GetValue(wm)
                    ?? wmT.GetField("currentMapNode", Any)?.GetValue(wm);
            }
            catch { return null; }
        }

        /// <summary>
        /// 给"队友走过"的节点挂一个**纯视觉**的已完成遮罩。
        ///
        /// **为什么绝不能写 `visited`**（IL 实证，`ilq dump World.WorldManager::MapEngage`）：
        ///   `MapEngage` 第一件事就是把 `isMovingOnMap=false`，然后
        ///   `if (mapNode.visited) { 如果整章被紫雾盖住 → EnterMapNodeWhenChapterFullyCorrupted();
        ///                         否则 MapDisengage(); return; }`
        ///   —— 也就是"走进一个已完成格子"= 不触发战斗 / 不触发剧情 / 不推进紫雾，直接退出去。
        /// 于是把队友的进度写成 `visited=true` 就等于：把本机还没打过的格子提前注销掉，
        /// 走进去什么都不发生，之后的阶段回退还会把人卡在地图上（用户 m11781 / m11788）。
        ///
        /// 所以这里只克隆原版的 `nodeClearOverlayPrefab` 当标识用，
        /// 不碰 `visited` / `attainable` / `locked` / `nodeCorruptionStatus`，也不改导航。
        /// </summary>
        internal static void ShowRemoteDoneMark(object node)
        {
            try
            {
                var comp = node as UnityEngine.Component;
                if (comp == null) return;
                if (_marks.ContainsKey(node)) return;              // 已经挂过
                if (NativeOverlayOf(node) != null) return;         // 原版自己挂过 = 真完成，别抢

                if (!TryMapView()) return;
                var prefabF = _mapViewT.GetField("nodeClearOverlayPrefab",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var prefab = prefabF?.GetValue(_mapView) as UnityEngine.Component;
                if (prefab == null)
                {
                    if (!_prefabWarned)
                    {
                        _prefabWarned = true;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][进度] 拿不到 nodeClearOverlayPrefab，队友的已完成标识只能不画");
                    }
                    return;
                }

                var go = UnityEngine.Object.Instantiate(prefab.gameObject, comp.transform);
                go.name = "CoopRemoteDone";
                var t = go.transform;
                t.localPosition = prefab.transform.localPosition;
                t.localScale = Vector3.one;    // 原版是 DOScale 0→1，我们直接到位
                go.SetActive(true);
                _marks[node] = go;
            }
            catch (Exception ex)
            {
                if (!_prefabWarned)
                {
                    _prefabWarned = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][进度] 画队友的已完成标识失败：" + ex.Message);
                }
            }
        }

        /// <summary>我们挂的"队友已完成"标识（MapNode → 克隆出来的遮罩）。</summary>
        private static readonly Dictionary<object, GameObject> _marks = new Dictionary<object, GameObject>();
        private static bool _prefabWarned;

        private static object NativeOverlayOf(object node)
        {
            try
            {
                var f = node.GetType().GetField("_visitedOverlay",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f?.GetValue(node);
            }
            catch { return null; }
        }

        /// <summary>
        /// 清账：节点被销毁（换图 / 换章）就收掉；原版自己补上真正的已完成遮罩了也收掉。
        /// 每秒一次，只在真挂过的时候走。
        /// </summary>
        internal static void PruneRemoteMarks()
        {
            if (_marks.Count == 0) return;
            List<object> drop = null;
            foreach (var kv in _marks)
            {
                bool dead;
                bool native = false;
                try
                {
                    dead = (kv.Key as UnityEngine.Object) == null;
                    if (!dead) native = NativeOverlayOf(kv.Key) != null;
                }
                catch { dead = true; }

                if (!dead && !native) continue;
                try { if (kv.Value != null) UnityEngine.Object.Destroy(kv.Value); } catch { }
                (drop ?? (drop = new List<object>())).Add(kv.Key);
            }
            if (drop == null) return;
            foreach (var k in drop) _marks.Remove(k);
        }

        private static Type _mapViewT;
        private static object _mapView;
        private static bool _mapViewFailed;

        private static bool TryMapView()
        {
            if (_mapView is UnityEngine.Object uo && uo != null) return true;
            if (_mapViewFailed) return false;
            try
            {
                _mapViewT = StaticReferences.GameAssembly().GetType("World.MapView");
                if (_mapViewT == null) { _mapViewFailed = true; return false; }
                _mapView = _mapViewT.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                    ?? _mapViewT.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                if (_mapView == null) { _mapViewFailed = true; return false; }
                return true;
            }
            catch { _mapViewFailed = true; return false; }
        }

        private static FieldInfo _visitedF;

        /// <summary>场上所有地图节点（不区分在哪一段）。</summary>
        private static object[] AllNodes()
        {
            try { return UnityEngine.Object.FindObjectsOfType(_mapNodeT); }
            catch { return null; }
        }

        /// <summary>把本机这张图的内容抓成一条可发送的动作。拿不到就返回 null。</summary>
        internal static MapLayoutAction Capture()
        {
            if (!Ready) return null;

            var nodes = AllNodes();
            if (nodes == null || nodes.Length == 0) return null;

            var keys = new List<string>(nodes.Length);
            var texts = new List<string>(nodes.Length);
            for (int i = 0; i < nodes.Length; i++)
            {
                var comp = nodes[i] as UnityEngine.Component;
                if (comp == null) continue;
                try
                {
                    var info = _getInfoM.Invoke(nodes[i], null);
                    if (info == null) continue;
                    var key = KeyOf(info);
                    if (string.IsNullOrEmpty(key)) continue;
                    var text = WireCodec.Write(info);
                    if (string.IsNullOrEmpty(text)) continue;
                    keys.Add(key);
                    texts.Add(text);
                }
                catch { }
            }

            if (keys.Count == 0) return null;

            return new MapLayoutAction
            {
                Chapter = CurrentChapter(),
                Keys = keys.ToArray(),
                Nodes = texts.ToArray(),
                NodeCount = keys.Count
            };
        }

        /// <summary>
        /// 当前这张地图的指纹（章名 / 节点数）。给 <see cref="RunBootstrap"/> 判断"换图了没有"用 ——
        /// 换章、或者客人刚进来时要重推一次。
        /// </summary>
        internal static string CurrentKey
        {
            get
            {
                try
                {
                    if (!Ready) return null;
                    var act = Capture();
                    return act == null ? null : act.Chapter + "/" + act.NodeCount;
                }
                catch { return null; }
            }
        }

        /// <summary>当前章节名，只用来判断"是不是同一章"，取不到就空串。</summary>
        internal static string CurrentChapter()
        {
            try
            {
                var mm = StaticReferences.MapManager?.Invoke();
                if (mm == null) return "";
                var f = mm.GetType().GetField("currentChapter",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var v = f != null ? f.GetValue(mm) : null;
                return v?.ToString() ?? "";
            }
            catch { return ""; }
        }

        /// <summary>
        /// 主机侧：**已停用**。"按节点坐标把主机那份内容写过去"这条路不要再走。
        ///
        /// 用户 m09652 的原话：种子本身就是游戏的内容，压根不需要按节点坐标逐个写过去。
        /// 种子一致 → 章节种子、节点种子、事件/敌人抽取全部一致，图自然一样；
        /// 再逐节点改写只会把客人的图改坏（实测把 46 个节点的图改成了 1 个节点）。
        /// 现在真正要同步的是"哪个节点已经被队友走过了"，见 `NodeDoneSync`。
        /// 代码留着，只在显式打开 `MapSync.PushContentEnabled` 时才推（排查用）。
        /// </summary>
        internal static bool PushContentEnabled;

        internal static void PushIfNeeded(bool force, string why)
        {
            if (!PushContentEnabled) return;
            if (!Ready) return;

            var act = Capture();
            if (act == null)
            {
                DiceCoopPlugin.Log?.LogWarning($"[Coop][地图] 抓不到地图内容（场上没有节点？），这次不推 —— {why}");
                return;
            }

            string key = act.Chapter + "/" + act.NodeCount;
            if (!force && key == _lastPushed) return;
            _lastPushed = key;

            int bytes = 0;
            for (int i = 0; i < act.Nodes.Length; i++) bytes += act.Nodes[i].Length;

            DiceCoopPlugin.Log?.LogInfo(
                $"[Coop][地图] 推送地图内容（{act.Chapter}，{act.NodeCount} 个节点，{bytes} 字节）—— {why}");
            try
            {
                Sync.Send(act);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 推送失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 客户端侧：把主机的地图内容灌进来。
        ///
        /// **只改内容，不碰对象身份**：`SetByMapNodeInfo` 会把 nodeType / 遭遇敌人 / 剧情 /
        /// 连接关系 / 颜色 / 深度全部重写一遍，而 GameObject 还是原来那个，
        /// 所以 `MapManager` / `HeroManager` 握着的引用依然有效。
        /// 对方有、自己没这个 NodeID 的节点，记一笔跳过。
        /// </summary>
        internal static ExecuteOutcome ApplyRemote(MapLayoutAction act)
        {
            if (act == null || act.Keys == null || act.Nodes == null) return ExecuteOutcome.Discarded;
            if (!Ready)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 收到地图内容，但本机解析不了地图类型，忽略");
                return ExecuteOutcome.Discarded;
            }

            var nodes = AllNodes();
            if (nodes == null || nodes.Length == 0)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 收到地图内容时本机还没有节点，忽略");
                return ExecuteOutcome.Discarded;
            }

            // NodeID → 本机节点对象
            var byKey = new Dictionary<string, object>();
            for (int i = 0; i < nodes.Length; i++)
            {
                try
                {
                    var info = _getInfoM.Invoke(nodes[i], null);
                    if (info == null) continue;
                    var key = KeyOf(info);
                    if (string.IsNullOrEmpty(key)) continue;
                    if (!byKey.ContainsKey(key)) byKey[key] = nodes[i];
                }
                catch { }
            }

            int rewritten = 0, missing = 0, broken = 0;
            for (int i = 0; i < act.Keys.Length; i++)
            {
                object local;
                if (act.Keys[i] == null || !byKey.TryGetValue(act.Keys[i], out local) || local == null)
                {
                    missing++;
                    continue;
                }

                try
                {
                    var info = WireCodec.Read(_infoT, act.Nodes[i]);
                    if (info == null) { broken++; continue; }
                    _setNodeM.Invoke(local, new[] { info });
                    rewritten++;
                }
                catch (TargetInvocationException tie)
                {
                    broken++;
                    if (broken == 1)
                        DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 改写节点时游戏抛异常：" +
                                                       (tie.InnerException?.Message ?? tie.Message));
                }
                catch { broken++; }
            }

            _applied++;
            DiceCoopPlugin.Log?.LogInfo(
                $"[Coop][地图] 已按主机内容改写 {rewritten} 个节点（第 {_applied} 次）；" +
                $"本机没有的 {missing} 个，坏掉的 {broken} 个");
            return rewritten > 0 ? ExecuteOutcome.Applied : ExecuteOutcome.Discarded;
        }

        /// <summary>换章了：允许下一次再推一遍。</summary>
        internal static void ResetChapter()
        {
            _lastPushed = null;
        }
    }
}
