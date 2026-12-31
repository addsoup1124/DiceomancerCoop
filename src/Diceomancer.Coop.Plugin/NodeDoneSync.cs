using System;
using System.Collections.Generic;
using System.Reflection;
using Diceomancer.Coop;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// "哪些地图节点已经被走过了"的同步（用户 m09652 指出的真正该同步的东西）。
    ///
    /// 地图**内容**不需要同步：章节/节点/连线/里面是什么，全都由战役种子派生，
    /// 种子一致两边就一模一样（`SeedGate` 负责让客人用房主的种子生成）。
    /// 需要同步的是**进度**：队友把某个节点打完了，我这边那个节点也得显示成"已完成"，
    /// 否则两人看到的"还剩哪些能走"不一样，路线就会分叉。
    ///
    /// 语义：`MapNode.visited == true`。谁走完谁广播整份集合（幂等，丢一两个包也能自愈）。
    /// </summary>
    internal static class NodeDoneSync
    {
        private static string _lastSig = "";
        private static uint _lastPushedGen;
        private static int _applied;
        private static bool _registered;

        /// <summary>StatePusher 的键（const string，不拼串，零分配）。</summary>
        private const string Key = StatePusher.KeyNodeDone;

        /// <summary>
        /// "本地进度大概刚变了"（我换了节点 / 这一格打完了 / 新端加入）。
        ///
        /// 本模块没有 Resolve、也没有 RNumber 那样的写入点可挂，而 `Collect()` 要
        /// `FindObjectsOfType` 把整张图的节点捞一遍再逐格读 `visited` —— **绝对不能每帧跑**
        /// （每帧分配一个对象数组，GC 就是性能问题的一部分）。
        /// 所以改成"事件置脏，Tick 里只在脏的时候才收一遍"。
        /// </summary>
        internal static void NoteLocalProgress()
        {
            StatePusher.MarkDirty(Key);
        }

        /// <summary>本地此刻"已完成"的节点集合（`段号:节点号`）。</summary>
        internal static List<string> Collect()
        {
            var list = new List<string>();
            try
            {
                var nodes = MapSync.NodesSnapshot();
                var f = MapSync.VisitedField;
                if (nodes == null || f == null) return list;

                for (int i = 0; i < nodes.Length; i++)
                {
                    var n = nodes[i];
                    if (n == null) continue;
                    if (!(f.GetValue(n) is bool b) || !b) continue;
                    var key = MapSync.NodeKey(n);
                    if (!string.IsNullOrEmpty(key) && !list.Contains(key)) list.Add(key);
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][进度] 收集已完成节点失败：" + ex.Message);
            }
            return list;
        }

        /// <summary>每帧推进：集合变了就把整份集合发出去。</summary>
        internal static void Tick()
        {
            // 第一次跑：登记 key 并置脏一次（本局开头把已有进度对齐给对端）
            if (!_registered) { _registered = true; StatePusher.MarkDirty(Key); }

            try { MapSync.PruneRemoteMarks(); } catch { }   // 换图/原版自己补遮罩时收掉我们的克隆

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.Session == null) return;

            if (!StatePusher.Consume(Key, out uint forceGen)) return;

            var done = Collect();
            if (done.Count == 0) return;

            done.Sort(StringComparer.Ordinal);
            string sig = string.Join(",", done.ToArray());
            if (forceGen == _lastPushedGen && sig == _lastSig) return;
            _lastPushedGen = forceGen;
            _lastSig = sig;

            try
            {
                var act = new NodeDoneAction { Done = done.ToArray(), FromPeer = DiceCoopPlugin.LocalPeerIndex };
                Sync.Send(act);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][进度] 广播失败：" + ex.Message);
            }
        }

        /// <summary>本机此刻所在节点的 `段:节点`；读不到返回空串。</summary>
        internal static string LocalKey()
        {
            try
            {
                int packed = PresenceSync.LocalNodeIndex();
                if (packed < 0) return "";
                return (packed / 1000) + ":" + (packed % 1000);
            }
            catch { return ""; }
        }

        /// <summary>
        /// 把对端报上来的"已完成"节点在本机落地。
        ///
        /// **口径（用户 m05448 定的）**：
        ///   · 战斗节点（Enemy / Boss / EliteEnemy）：**共享**。队友在这场打完了，我这格也必须
        ///     真标成已完成，否则我走过去会再打一遍同样的怪。
        ///     这里直接调 `MapNode.SetVisited()` —— 它自己会生成原版的已完成遮罩并写 `visited`。
        ///   · 事件 / 篝火 / 删牌 / 升级 / 商店：**各算各的**。队友走过不影响我这一格，
        ///     所以一律不写 `visited`、也不画"已完成"遮罩（画了就是骗自己：那格对我还没完成）。
        ///
        /// 唯一硬约束：**绝不标脚下这一格**（人站着说明我这边还没打完/还没走完）。
        /// </summary>
        internal static ExecuteOutcome ApplyRemote(NodeDoneAction act)
        {
            if (act?.Done == null || act.Done.Length == 0) return ExecuteOutcome.Discarded;

            int synced = 0, already = 0, skippedMe = 0, notBattle = 0, failed = 0;
            string myKey = LocalKey();
            try
            {
                var nodes = MapSync.NodesSnapshot();
                var f = MapSync.VisitedField;
                var setVisited = MapSync.SetVisitedMethod;
                if (nodes == null || f == null || setVisited == null) return ExecuteOutcome.Discarded;

                var want = new HashSet<string>(act.Done);
                for (int i = 0; i < nodes.Length; i++)
                {
                    var n = nodes[i];
                    if (n == null) continue;
                    string key = MapSync.NodeKey(n);
                    if (string.IsNullOrEmpty(key)) continue;
                    if (!want.Contains(key)) continue;

                    // 本机真走过（原版自己标的）：什么都不用做
                    if (f.GetValue(n) is bool b && b) { already++; continue; }

                    // 我正站在这格：说明这一格在我这边还没打完，不能标
                    if (key == myKey) { skippedMe++; continue; }

                    // 非战斗节点：本地语义，不跟着对端走
                    if (!MapSync.IsBattleNodeType(MapSync.NodeTypeOf(n))) { notBattle++; continue; }

                    try { setVisited.Invoke(n, null); synced++; }
                    catch (Exception ex)
                    {
                        failed++;
                        if (failed == 1)
                            DiceCoopPlugin.Log?.LogWarning("[Coop][进度] 标战斗节点 " + key + " 失败：" + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][进度] 应用失败：" + ex.Message);
                return ExecuteOutcome.Discarded;
            }

            _applied++;
            DiceCoopPlugin.Log?.LogInfo(
                $"[Coop][进度] 队友走过的节点：战斗格真标完成 {synced} 个（本机已走过 {already}，" +
                $"跳过我脚下 {skippedMe}，非战斗格不跟 {notBattle}，失败 {failed}；" +
                $"对端报了 {act.Done.Length} 个），第 {_applied} 次");
            return synced > 0 ? ExecuteOutcome.Applied : ExecuteOutcome.Discarded;
        }
    }
}
