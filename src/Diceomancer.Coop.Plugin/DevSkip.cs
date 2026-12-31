using System;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 开发自测用的"跳关"（用户 m03225：`能不能用自动驾驶，用代码直接帮我挪到 boss 打完的节点`）。
    ///
    /// 不碰任何游戏数据，只用游戏**自带**的调试开关 + 自带的入口：
    ///   · `Test.DitwTest.isDebugCheatCommandActive = true`
    ///     —— `World.MapPlayerTracker.SelectNode` 里就有这个分支：
    ///        `if (Test.DitwTest.Instance.isDebugCheatCommandActive) { Debug.Log("Debug模式直接进入任何点");
    ///         new Command.CommandChooseMapNodeForTravel(mapNode); }`
    ///        打开后可以点任意节点，不用一格一格走。
    ///     顺便游戏自己的调试键也生效了：F7 = 立刻判定胜利（`new Command.CommandVictory()`），
    ///     这样打完 boss 不用真打。
    ///   · F9 = 跳到当前这张图上**最深的普通节点**（通常就是 boss）。
    ///
    /// 只在 `DICE_COOP_DEV=1` 时注册，正常游玩完全不出现，也不占按键。
    /// 注意：`isDebugCheatCommandActive` 每次进游戏都要重新打开（这是内存里的一个 bool）。
    /// </summary>
    internal static class DevSkip
    {
        private const BindingFlags Any =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private static bool _inited;
        private static bool _on;
        private static Type _ditwT;
        private static FieldInfo _fCheatOn;
        private static Type _mapNodeT;
        private static Type _trackerT;
        private static MethodInfo _mSelectNode;
        private static FieldInfo _fNode;
        private static FieldInfo _fVisited;
        private static FieldInfo _fDepth;
        private static FieldInfo _fNodeType;
        private static object _tracker;
        private static bool _cheatReported;
        private static int _jumps;

        private static void Probe()
        {
            _inited = true;
            try
            {
                _on = Environment.GetEnvironmentVariable("DICE_COOP_DEV") == "1";
                if (!_on) return;

                var asm = StaticReferences.GameAssembly();
                if (asm == null) return;

                _ditwT = asm.GetType("Test.DitwTest", false);
                if (_ditwT != null)
                    _fCheatOn = _ditwT.GetField("isDebugCheatCommandActive", Any);

                _mapNodeT = asm.GetType("World.NewMap.MapNode", false);
                if (_mapNodeT == null) _mapNodeT = asm.GetType("World.MapNode", false);
                if (_mapNodeT != null)
                {
                    _fNode = _mapNodeT.GetField("node", Any);
                    _fVisited = _mapNodeT.GetField("visited", Any);
                }
                // World.NewMap.Node 上的 nodeType / depth
                _fNodeType = null;
                _fDepth = null;

                _trackerT = asm.GetType("World.MapPlayerTracker", false);
                if (_trackerT != null)
                    _mSelectNode = _trackerT.GetMethod("SelectNode", Any, null, new Type[] { _mapNodeT ?? typeof(object) }, null);

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][跳关] 开发模式已开（F9 = 跳到本图最深的普通节点；F7 = 游戏自带的立刻胜利）" +
                    " DitwTest=" + (_ditwT != null) + " MapNode=" + (_mapNodeT != null) + " Tracker=" + (_trackerT != null));
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][跳关] 初始化失败：" + e.Message);
            }
        }

        internal static void Tick()
        {
            if (!_inited) Probe();
            if (!_on) return;

            try
            {
                EnableCheat();
                if (Input.GetKeyDown(KeyCode.F9)) JumpToDeepest();
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][跳关] Tick 出错：" + e.Message);
            }
        }

        /// <summary>把游戏自带的调试作弊打开（每进一次场景可能被重置，所以每帧检查一次，开销可忽略）。</summary>
        private static void EnableCheat()
        {
            if (_fCheatOn == null || _ditwT == null) return;
            try
            {
                object inst = null;
                var fInst = _ditwT.GetField("Instance", Any);
                if (fInst != null) inst = fInst.GetValue(null);
                if (inst == null)
                {
                    var all = Resources.FindObjectsOfTypeAll(_ditwT);
                    if (all != null && all.Length > 0) inst = all[0];
                }
                if (inst == null) return;

                if (!(bool)_fCheatOn.GetValue(inst))
                {
                    _fCheatOn.SetValue(inst, true);
                    if (!_cheatReported)
                    {
                        _cheatReported = true;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][跳关] 已打开游戏自带的调试作弊（可以点任意节点）");
                    }
                }
                _tracker = _trackerT != null ? _trackerT.GetField("Instance", Any)?.GetValue(null) : null;
            }
            catch { }
        }

        /// <summary>跳到当前这张图上最深的**普通**节点（boss 也算普通节点；换图节点不跳）。</summary>
        private static void JumpToDeepest()
        {
            if (_mapNodeT == null || _mSelectNode == null) { Say("没有 MapNode / MapPlayerTracker，跳不了"); return; }

            var all = Resources.FindObjectsOfTypeAll(_mapNodeT);
            object best = null;
            int bestDepth = int.MinValue;
            string bestKey = "?";

            for (int i = 0; i < all.Length; i++)
            {
                var mn = all[i];
                if (mn == null) continue;
                var c = mn as Component;
                if (c == null || c.gameObject == null || c.gameObject.scene.name == null) continue;

                var node = _fNode != null ? _fNode.GetValue(mn) : null;
                if (node == null) continue;
                if (_fNodeType == null) _fNodeType = node.GetType().GetField("nodeType", Any);
                if (_fDepth == null) _fDepth = node.GetType().GetField("depth", Any);
                if (_fNodeType == null || _fDepth == null) continue;

                int nt = Convert.ToInt32(_fNodeType.GetValue(node));
                if (nt == 12) continue;                        // 换图节点：跳过

                bool visited = _fVisited != null && (bool)_fVisited.GetValue(mn);
                if (visited) continue;                          // 走过了的不跳

                int depth = Convert.ToInt32(_fDepth.GetValue(node));
                if (depth <= bestDepth) continue;

                best = mn;
                bestDepth = depth;
                bestKey = nt + ":" + depth + " " + c.gameObject.name;
            }

            if (best == null) { Say("这张图上已经没有没走过的普通节点了"); return; }

            var tracker = _tracker;
            if (tracker == null && _trackerT != null)
            {
                var fi = _trackerT.GetField("Instance", Any);
                if (fi != null) tracker = fi.GetValue(null);
            }
            if (tracker == null)
            {
                var tr = Resources.FindObjectsOfTypeAll(_trackerT);
                if (tr != null && tr.Length > 0) tracker = tr[0];
            }
            if (tracker == null) { Say("找不到 MapPlayerTracker"); return; }

            try
            {
                _mSelectNode.Invoke(tracker, new object[] { best });
                _jumps++;
                Say("第 " + _jumps + " 次跳关 → " + bestKey);
            }
            catch (Exception e)
            {
                Say("跳关失败：" + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void Say(string s)
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][跳关] " + s);
        }
    }
}
