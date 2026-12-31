using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 把"我在哪个地图节点"报给联机层。两个人可以站在不同的节点上 ——
    /// 这是异步走地图的前提，也是队友面板能写出"队友在 3:5"的前提。
    ///
    /// 节点用 `sectionIndex * 1000 + nodeIndex` 压成一个 int：
    ///   · 一节里不会有 1000 个节点（实测每节个位数到十几个）
    ///   · 两端的 `NodeID` 内容由主机的地图布局同步统一（`MapSync`），所以这个整数两端同一含义
    /// </summary>
    internal static class PresenceSync
    {
        private static bool _failed;
        private static Type _mapManager;
        private static object _instance;
        private static MethodInfo _getCurrentNode;
        private static MethodInfo _getInfo;
        private static FieldInfo _nodeIdField;
        private static FieldInfo _sectionField;
        private static FieldInfo _nodeField;
        private static int _lastIndex = int.MinValue;
        /// <summary>上一次上报时自己站在哪张图上。换章但没挪位置时，也得让队友知道（用户 m02528）。</summary>
        private static string _lastChapter = "";

        /// <summary>StatePusher 的键（const string，不拼串，零分配）。</summary>
        private const string Key = StatePusher.KeyPresence;

        internal static void Resolve()
        {
            if (_failed) return;
            try
            {
                var asm = StaticReferences.GameAssembly();

                _mapManager = asm.GetType("World.MapManager");
                _getCurrentNode = _mapManager?.GetMethod("GetCurrentMapNode", Type.EmptyTypes);
                _instance = _mapManager?.GetField("Instance",
                    BindingFlags.Public | BindingFlags.Static)?.GetValue(null);

                var mapNode = asm.GetType("World.NewMap.MapNode");
                _getInfo = mapNode?.GetMethod("GetMapNodeInfo", Type.EmptyTypes);

                var nodeId = asm.GetType("World.NewMap.NodeID");
                if (nodeId != null)
                {
                    _sectionField = nodeId.GetField("sectionIndex");
                    _nodeField = nodeId.GetField("nodeIndex");
                }

                if (_getCurrentNode == null || _getInfo == null || _sectionField == null || _nodeField == null)
                    throw new Exception("地图节点结构没对上");

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 位置同步：已就绪（各自站在自己的节点上，换节点才报）");
                StatePusher.MarkDirty(Key);   // 登记 key
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 位置同步不可用：" + ex.Message);
            }
        }

        internal static void Tick()
        {
            if (_failed) return;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.RosterCount <= 1) return;

            try
            {
                // 这一条本来就不是"到点上报"，是"节点变了才上报"（比较 _lastIndex）。
                // 唯一的改动是把 1 秒的闸门去掉：站在两个节点之间不用再白等一秒。
                int idx = LocalNodeIndex();
                string chapter = "";
                try { chapter = MapSync.CurrentKey; } catch { chapter = ""; }

                // 换了一张图（章节变了）也要立刻报一次 —— 否则会一直挂着"我还在上一张图的 4 号节点"。
                if (!string.Equals(chapter, _lastChapter, System.StringComparison.Ordinal))
                {
                    _lastChapter = chapter;
                    StatePusher.MarkDirty(Key);
                    NodeDoneSync.NoteLocalProgress();
                }

                if (idx >= 0 && idx != _lastIndex)
                {
                    _lastIndex = idx;
                    StatePusher.MarkDirty(Key);
                    NodeDoneSync.NoteLocalProgress();   // 换节点 = 我刚把上一格走完，进度集合该重报了
                }
                if (idx < 0) return;
                if (!StatePusher.Consume(Key)) return;
                rt.PublishMyNode(idx, true, chapter);
                DiceCoopPlugin.Log?.LogInfo($"[Coop][位置] 我走到 {Describe(idx)}");
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][位置] 上报失败：" + ex.Message);
            }
        }

        /// <summary>本机当前节点的压缩下标；拿不到返回 -1。</summary>
        internal static int LocalNodeIndex()
        {
            object mgr = _instance;
            if (mgr is UnityEngine.Object o && o == null) mgr = null;
            mgr = mgr ?? _mapManager?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (mgr == null) return -1;

            // `MapManager.GetCurrentMapNode()` 自己在没准备好时会抛 NullReferenceException
            // （用户 m09939 贴的就是这条），所以调用本身也得包起来。
            object node;
            try { node = _getCurrentNode.Invoke(mgr, null); }
            catch { return -1; }
            if (node == null) return -1;
            // 地图重建时当前节点可能已经被销毁：`GetMapNodeInfo()` 在死对象上会抛
            // NullReferenceException（用户 m09927 看到的红色报错就是它）。当"没有位置"处理。
            if (node is UnityEngine.Object uo && uo == null) return -1;

            object info;
            try { info = _getInfo.Invoke(node, null); }
            catch { return -1; }
            if (info == null) return -1;

            object id = info.GetType().GetField("nodeID")?.GetValue(info);
            if (id == null) return -1;

            int section = Convert.ToInt32(_sectionField.GetValue(id));
            int index = Convert.ToInt32(_nodeField.GetValue(id));
            return section * 1000 + index;
        }

        /// <summary>同伴现在在哪个节点（压缩下标），未知返回 -1。</summary>
        internal static int PeerNodeIndex(int peer)
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null) return -1;

                // ★ 不在同一张图上就没有"他的位置"这回事（用户 m02528 的串图）。
                //   两张图的 4 号节点都叫 4 号，照原样返回会把他的小人画到我这张图上。
                var pid = new Diceomancer.Coop.PeerId(peer);
                string mine = MapSync.CurrentKey;
                string his = rt.Presence.ChapterOf(pid);
                if (mine.Length > 0 && his.Length > 0 && !string.Equals(mine, his, System.StringComparison.Ordinal))
                    return -1;

                return rt.Presence.NodeOf(pid);

            }
            catch { return -1; }
        }

        internal static string Describe(int packed)
        {
            if (packed < 0) return "未知";
            int section = packed / 1000;
            int node = packed % 1000;
            return $"第{section + 1}段·{node}号";
        }

        /// <summary>
        /// 把自己挪到指定节点（**救人用**：复活发生在救人的那个篝火，不是自己倒下的地方）。
        ///
        /// **绝不能走 `SendPlayerToNodeByCommand`** —— IL 实录它最后会 `new CommandWorldPhase(...)`，
        /// 而所有命令的构造函数自己就入队（构造即入队）→ 会触发"进入节点"的世界阶段：
        /// 紫雾推进、踩到事件、进战斗都可能被引发（用户 m05558 提的就是这个风险）。
        ///
        /// 正确入口是 `MapPlayerTracker::RegisterTravelMapNode(MapNode)` —— 它只做纯位置登记：
        ///   `HeroManager.MoveHero(node)` → `MinimapManager.SetCurrentNode(node)` → `isMovingOnMap = true`
        ///   → `_currentPointID = nodeID` → `WorldManager.currentMapNode = node`
        ///   → `MapManager.CurrentMapPath.PathByID.Add(nodeID)`
        /// **没有任何命令、没有阶段切换、不触发紫雾/事件**。
        ///
        /// 全程 best-effort：任何一步失败只记日志，人留在原地走路过去，绝不让复活本身失败。
        /// </summary>
        internal static bool TeleportTo(int packed)
        {
            if (packed < 0) return false;
            try
            {
                var asm = StaticReferences.GameAssembly();
                int section = packed / 1000;
                int index = packed % 1000;

                // 1) NodeID 结构体
                var idType = asm.GetType("World.NewMap.NodeID");
                if (idType == null) return false;
                object nodeId = Activator.CreateInstance(idType, new object[] { section, index });

                // 2) MapView.GetMapNodeByID
                var viewType = asm.GetType("World.MapView");
                object view = viewType?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                              ?? viewType?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                var byId = viewType?.GetMethod("GetMapNodeByID", new[] { idType });
                object target = view == null || byId == null ? null : byId.Invoke(view, new[] { nodeId });

                if (target == null)
                {
                    DiceCoopPlugin.Log?.LogWarning($"[Coop][位置] 找不到 {Describe(packed)} 这个节点，复活后留在原地");
                    return false;
                }

                // 3) 只登记位置，不触发任何世界阶段
                var trackerType = asm.GetType("World.MapPlayerTracker");
                object tracker = trackerType?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                var register = trackerType?.GetMethod("RegisterTravelMapNode", new[] { target.GetType() });
                if (tracker == null || register == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][位置] 找不到 MapPlayerTracker，复活后留在原地");
                    return false;
                }

                register.Invoke(tracker, new[] { target });

                // 4) 把"正在移动"标记放掉，否则地图上的点击会被当成还在赶路。
                try
                {
                    var moving = trackerType.GetField("isMovingOnMap",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    moving?.SetValue(tracker, false);
                }
                catch { }

                _lastIndex = packed;
                DiceCoopPlugin.Log?.LogInfo($"[Coop][位置] 被救后挪到篝火所在节点 {Describe(packed)}（只登记位置，不触发紫雾/事件）");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][位置] 挪到篝火节点失败：" + ex.Message);
                return false;
            }
        }

        internal static void Reset()
        {
            _lastIndex = int.MinValue;
            StatePusher.MarkDirty(Key);   // 新一局要把位置重新报一遍
        }
    }
}
