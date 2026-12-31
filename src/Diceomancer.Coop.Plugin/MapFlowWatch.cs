using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 「打完一格 → 这一格被游戏判定为已完成 → 能点下一格」这条链路的**观察者 + 保险**。
    ///
    /// ── 为什么需要它（用户 m11800 / m11816） ────────────────────────
    /// 实测症状：房主打完一场、领完奖励、从战斗界面退回了地图，
    /// 但那一格**没有被游戏真正结束**，于是点下一个节点毫无反应（连提示都没有）。
    ///
    /// 原版这条链（`ilq dump` 实证）是：
    ///   `BattleManager::Win()`
    ///      → `if (WorldManager.GetCampaignState() != InsideBattle) return;`   ← 静默吞掉整场结算
    ///      → `SetCampaignState(Looting=2)` → `LootManager::StartLoot(...)`
    ///   `LootManager::EndLoot()` → `BattleManager::LeaveBattle()`
    ///   `LeaveBattle()` → `WorldManager::MapDisengage()`
    ///   `MapDisengage()` → `new CommandWorldPhase(DisEngage=1)`
    ///   `WorldPhaseManager::WorldPhaseBody(1)` → `WorldManager::MapDisengageByCommand()`
    ///      → `MapPlayerTracker::UpdateMap()` → `SetCurrentNodeAsVisited()`（本格标已完成）
    ///      → `SetCampaignState(Traveling=3)`
    /// 只有走到 `SetCampaignState(3)`，`MapNode::OnMouseUpAsButton` 里那三个闸门才全部放行：
    ///   `if (PauseMenu.Instance.isPauseMenuShowing) return;`
    ///   `if (PlayerCommandHandler.Instance.GetIsCommandBusy()) return;`     ← 静默
    ///   `if (GetCampaignState() == 3 && !MapPlayerTracker.Instance.isMovingOnMap) SelectNode(this);`
    ///
    /// 这条链上**任何一步断掉都是静默的**，玩家看到的只是"点了没反应"。
    /// 所以这个文件做两件事：
    ///   ① 把链上每一站都打进日志（`[Coop][节点]` / `[Coop][地图]`），下一轮日志能一眼看出断在哪
    ///   ② 两处**可证明安全**的自动解锁（只在"界面已经没了、状态还挂着"时动手）：
    ///      · 战役状态卡在 `Looting` 超过 <see cref="LootStuckSeconds"/> 秒且宝物界面已经不在
    ///        → 补调 `LootManager.EndLoot()`（正是结束节点缺的那一步）
    ///      · `isMovingOnMap` 挂着 true 超过 <see cref="TravelStuckSeconds"/> 秒且节点没变
    ///        → 手动放回 false（原版只在 `MapEngage` 里清它，走位中断就永远清不掉）
    /// </summary>
    internal static class MapFlowWatch
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic
                                       | BindingFlags.Instance | BindingFlags.Static;

        /// <summary>宝物界面已经不在、战役状态却还停在 Looting 多久之后补一刀（秒）。</summary>
        private const float LootStuckSeconds = 12f;

        /// <summary>`isMovingOnMap` 挂着多久之后判定走位中断（秒）。正常走一格 1~2 秒。</summary>
        private const float TravelStuckSeconds = 10f;

        private static bool _installed;
        private static int _patched;

        // ── 反射缓存 ──────────────────────────────────────────────
        private static Type _wmT;          // World.WorldManager
        private static Type _bmT;          // Combat.BattleWorld.BattleManager
        private static Type _trackerT;     // World.MapPlayerTracker
        private static Type _lootT;        // Loot.LootManager
        private static MethodInfo _getState;
        private static MethodInfo _endLoot;
        private static FieldInfo _movingF;
        private static bool _resolved, _resolveFailed;

        // ── 卡住计时 ──────────────────────────────────────────────
        private static float _lootSince = -1f;
        private static float _travelSince = -1f;
        private static float _busySince = -1f;
        private static int _lastNode = int.MinValue;
        private static string _lastLine = "";
        private static float _next;
        private static int _lootHeals, _travelHeals;

        internal static int HealCount => _lootHeals + _travelHeals;

        // ══════════════════════════════════════════════════════════
        //  安装
        // ══════════════════════════════════════════════════════════

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            var asm = StaticReferences.GameAssembly();
            if (asm == null) return;

            _wmT = asm.GetType("World.WorldManager");
            _bmT = asm.GetType("Combat.BattleWorld.BattleManager");
            _trackerT = asm.GetType("World.MapPlayerTracker");
            _lootT = asm.GetType("Loot.LootManager");
            var phaseMgrT = asm.GetType("World.WorldPhaseManager");
            var mapNodeT = asm.GetType("World.NewMap.MapNode");

            _patched = 0;
            _patched += PatchMethod(harmony, _wmT, "MapDisengage", nameof(DisengagePrefix), "MapDisengage");
            _patched += PatchMethod(harmony, _wmT, "MapDisengageByCommand", nameof(DisengageByCommandPrefix), "MapDisengageByCommand");
            _patched += PatchMethod(harmony, _wmT, "MapEngage", nameof(EngagePrefix), "MapEngage");
            _patched += PatchMethod(harmony, _bmT, "Win", nameof(WinPrefix), "BattleManager.Win");
            _patched += PatchMethod(harmony, _bmT, "LeaveBattle", nameof(LeaveBattlePrefix), "BattleManager.LeaveBattle");
            _patched += PatchMethod(harmony, phaseMgrT, "WorldPhaseBody", nameof(WorldPhasePrefix), "WorldPhaseBody");
            _patched += PatchMethod(harmony, _trackerT, "UpdateMap", nameof(UpdateMapPrefix), "MapPlayerTracker.UpdateMap");
            _patched += PatchMethod(harmony, _trackerT, "SelectNode", nameof(SelectNodePrefix), "MapPlayerTracker.SelectNode");
            _patched += PatchMethod(harmony, mapNodeT, "SetVisited", nameof(SetVisitedPrefix), "MapNode.SetVisited");
            _patched += PatchMethod(harmony, mapNodeT, "OnMouseUpAsButton", nameof(ClickPrefix), "MapNode.OnMouseUpAsButton");

            _installed = _patched > 0;
            DiceCoopPlugin.Log?.LogInfo("[Coop][节点] ✔ 完成链路观察点：" + _patched + " / 10");
        }

        private static int PatchMethod(Harmony harmony, Type owner, string method, string prefixName, string label)
        {
            if (owner == null) return 0;
            try
            {
                var m = owner.GetMethod(method, Any, null, Type.EmptyTypes, null);
                if (m == null)
                {
                    m = owner.GetMethod(method, Any);
                    if (m == null) return 0;
                }
                harmony.Patch(m, prefix: new HarmonyMethod(
                    typeof(MapFlowWatch).GetMethod(prefixName, Any)));
                return 1;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][节点] 挂钩 " + label + " 失败：" + ex.Message);
                return 0;
            }
        }

        // ══════════════════════════════════════════════════════════
        //  链路日志（前缀）
        // ══════════════════════════════════════════════════════════

        private static void WinPrefix()
        {
            try
            {
                int st = CampaignState();
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][节点] 战斗胜利判定的入口 Win()：战役状态=" + StateName(st) +
                    (st != 0 ? "（不是 InsideBattle → 原版会**直接 return**，整场结算和本格完成全被吞掉）" : ""));
            }
            catch { }
        }

        private static void LeaveBattlePrefix()
        {
            try
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][节点] LeaveBattle() → 紧接着会 MapDisengage（这一格开始收尾）");
            }
            catch { }
        }

        private static void DisengagePrefix()
        {
                        Watchdog.Beat(Watchdog.MapDisengage);
            try
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][节点] MapDisengage()：当前节点=" + NodeKeyOf(CurrentNode()) +
                    " 阶段=" + StateName(CampaignState()) + " 在途=" + (Moving() ? 1 : 0));
            }
            catch { }
        }

        private static void DisengageByCommandPrefix()
        {
                        Watchdog.Beat(Watchdog.MapDisengage);
            try
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][节点] ✔ MapDisengageByCommand()：本格即将被标成已完成、战役状态转 Traveling（当前节点=" +
                    NodeKeyOf(CurrentNode()) + "）");
            }
            catch { }
        }

        private static void EngagePrefix(object[] __args)
        {
                        Watchdog.Beat(Watchdog.MapEngage);
            try
            {
                var node = __args != null && __args.Length > 0 ? __args[0] : null;
                string key = NodeKeyOf(node);
                CoopSave.NoteNode(key);   // 落盘：重开以后知道上次停在哪一格
                bool visited = false;
                var nf = node?.GetType().GetField("visited", Any);
                if (nf != null) visited = nf.GetValue(node) is bool b && b;

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][节点] MapEngage(" + key + ")：visited=" + (visited ? 1 : 0) +
                    (visited ? " ⚠ 这一格已被标成已完成 → 原版只会 MapDisengage 退出去，不会进战斗/事件" : ""));
            }
            catch { }
        }

        private static void WorldPhasePrefix(object[] __args)
        {
                        Watchdog.Beat(Watchdog.WorldPhase);
            try
            {
                if (__args == null || __args.Length == 0) return;
                int phase = Convert.ToInt32(__args[0]);
                DiceCoopPlugin.Log?.LogInfo("[Coop][节点] 世界阶段 WorldPhaseBody(" + PhaseName(phase) + ")");
            }
            catch { }
        }

        private static void UpdateMapPrefix()
        {
                        Watchdog.Beat(Watchdog.Introspect);
            try
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][节点] UpdateMap()：标记已完成 + 重算可前往（当前节点=" + NodeKeyOf(CurrentNode()) + "）");
            }
            catch { }
        }

        private static void SetVisitedPrefix(object __instance)
        {
                        Watchdog.Beat(Watchdog.SetVisited);
            try
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][节点] 原版把节点 " + NodeKeyOf(__instance) + " 标成已完成（SetVisited）");
            }
            catch { }
        }

        /// <summary>
        /// 地图点击的三道静默闸门 —— 用户看到的"点了没反应"就死在这里。
        /// 这一步**只记日志**，不改任何判定。
        /// </summary>
        private static void ClickPrefix(object __instance)
        {
            try
            {
                int st = CampaignState();
                bool moving = Moving();
                bool busy = CommandBusy(out int qlen, out string qnames);
                bool paused = PauseShowing();
                string why = null;
                if (paused) why = "暂停菜单开着";
                else if (busy) why = "命令队列不空闲（队列里还有 " + qlen + " 条：" + qnames + "）";
                else if (st != 3) why = "战役状态是 " + StateName(st) + "（不是 Traveling）";
                else if (moving) why = "isMovingOnMap 还挂着 true（上一次走位没走完）";

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][地图] 点了节点 " + NodeKeyOf(__instance) +
                    "：状态=" + StateName(st) + " 命令忙=" + (busy ? 1 : 0) +
                    " 在途=" + (moving ? 1 : 0) + " 暂停=" + (paused ? 1 : 0) +
                    (why == null ? " → 交给原版 SelectNode" : " → ⚠ 原版会**静默吞掉**这次点击（" + why + "）"));
            }
            catch { }
        }

        /// <summary>
        /// `MapPlayerTracker.SelectNode` 的前缀（**能拦**）。
        ///
        /// ★ 2026-10-24（用户 m03066 / m03074）：换图节点的闸门就设在这里。
        ///   点到 `ChapterTransition`(12) 节点时，只记"本机已就绪 + 可靠广播"，然后
        ///   **不放行原版 SelectNode** —— 玩家原地留在自己这张图上，进新场景的过场一句都不播
        ///   （以前拦在命令入队那一步，那时 `MapDisengage` 已经跑完、过场也播完了，
        ///   于是房主一个人进了新章、客机留在旧界面）。
        /// </summary>
        private static bool SelectNodePrefix(object[] __args)
        {
            try
            {
                var clicked = __args != null && __args.Length > 0 ? __args[0] : null;
                var cur = CurrentNode();
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][地图] SelectNode(" + NodeKeyOf(clicked) + ")：当前节点=" + NodeKeyOf(cur) +
                    "，相邻=" + (Adjacent(cur, clicked) ? 1 : 0));

                int nt = MapSync.NodeTypeOf(clicked);
                if (nt == 12)
                    DiceCoopPlugin.Log?.LogInfo("[Coop][换章] 点的是换图节点（类型 12）→ 交给闸门判断");
                if (nt == 12 && ChapterMove.ShouldBlockClick())
                {
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][换章] 点的是换图节点 → **原地拦下**（只报名，等全员；" +
                        "不退出地图、不播进新场景的过场）");
                    return false;   // 跳过原版 SelectNode
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图] SelectNode 前缀出错（放行）：" + ex.Message);
            }
            return true;
        }

        // ══════════════════════════════════════════════════════════
        //  每秒体检 + 安全解锁
        // ══════════════════════════════════════════════════════════

        internal static void Tick()
        {
            if (CoopClock.Seconds < _next) return;
            _next = (float)CoopClock.Seconds + 1f;

            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null) { ResetTimers(); return; }

                int st = CampaignState();
                bool moving = Moving();
                bool busy = CommandBusy(out int qlen, out string qnames);
                int node = PresenceSync.LocalNodeIndex();
                bool lootUi = LootClicker.Blocking();

                string line = "阶段=" + StateName(st) + " 命令忙=" + (busy ? 1 : 0) +
                              (busy ? "(" + qlen + ")" : "") + " 在途=" + (moving ? 1 : 0) +
                              " 宝物界面=" + (lootUi ? 1 : 0) + " 节点=" + NodeKeyOf(node);
                if (line != _lastLine)
                {
                    _lastLine = line;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][地图] " + line);
                }

                // ① 领完奖励却没结束这一格：状态停在 Looting、宝物界面已经不在了
                if (st == 2 && !lootUi)
                {
                    if (_lootSince < 0f) _lootSince = (float)CoopClock.Seconds;
                    float held = (float)CoopClock.Seconds - _lootSince;
                    if (held > LootStuckSeconds && !busy)
                    {
                        _lootSince = -1f;
                        if (HealLoot()) _lootHeals++;
                    }
                }
                else _lootSince = -1f;

                // ② 走了一半停住了：isMovingOnMap 挂着、节点也没变
                if (moving && st == 3 && node == _lastNode)
                {
                    if (_travelSince < 0f) _travelSince = (float)CoopClock.Seconds;
                    float held = (float)CoopClock.Seconds - _travelSince;
                    if (held > TravelStuckSeconds)
                    {
                        _travelSince = -1f;
                        if (HealTravel(node)) _travelHeals++;
                    }
                }
                else _travelSince = -1f;

                // ③ 命令队列长期不空闲：只报，不动（硬捅队列只会更乱）
                if (busy)
                {
                    if (_busySince < 0f) { _busySince = (float)CoopClock.Seconds; }
                    else if (CoopClock.Seconds - _busySince > 20f)
                    {
                        _busySince = (float)CoopClock.Seconds;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][地图] ⚠ 命令队列已经忙了 20 秒以上（" + qlen + " 条：" + qnames +
                            "）—— 地图会完全不响应点击。多半是某条命令的 async 链断了。");
                    }
                }
                else _busySince = -1f;

                _lastNode = node;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][地图] 体检出错（忽略）：" + ex.Message);
            }
        }

        private static void ResetTimers()
        {
            _lootSince = _travelSince = _busySince = -1f;
            _lastNode = int.MinValue;
            _lastLine = "";
        }

        /// <summary>
        /// 补上「领完奖励的收尾」：`LootManager.EndLoot()` → `LeaveBattle()` → `MapDisengage()`，
        /// 正是让这一格被游戏判定为已完成、并放开地图点击的那一步。
        /// 只在**宝物界面已经不在**时调用，所以不会拿走玩家没领的东西。
        /// </summary>
        private static bool HealLoot()
        {
            try
            {
                if (!Resolve()) return false;
                var mgr = StaticOf(_lootT);
                if (mgr == null || _endLoot == null) return false;

                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][节点] ⚠ 领奖没走完：战役状态仍是 Looting 而宝物界面已经不在了 → 补调 LootManager.EndLoot()" +
                    "（第 " + (_lootHeals + 1) + " 次）");
                _endLoot.Invoke(mgr, null);
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][节点] 补 EndLoot 失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 放掉卡死的「正在地图上移动」标记。原版只在 `MapEngage` 里清它；
        /// 走位链断在任何一环，它会永远是 true，而 `OnMouseUpAsButton` 会因此静默吞掉所有点击。
        /// </summary>
        private static bool HealTravel(int node)
        {
            try
            {
                if (!Resolve()) return false;
                var tracker = StaticOf(_trackerT);
                if (tracker == null || _movingF == null) return false;

                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][节点] ⚠ 走位卡住了（第 " + NodeKeyOf(node) + " 格，isMovingOnMap 挂了 " +
                    TravelStuckSeconds + " 秒以上还没进 MapEngage）→ 手动清掉它，让地图能重新点（第 " +
                    (_travelHeals + 1) + " 次）");
                _movingF.SetValue(tracker, false);
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][节点] 清 isMovingOnMap 失败：" + ex.Message);
                return false;
            }
        }

        // ══════════════════════════════════════════════════════════
        //  反射小工具
        // ══════════════════════════════════════════════════════════

        private static bool Resolve()
        {
            if (_resolved) return true;
            if (_resolveFailed) return false;

            var asm = StaticReferences.GameAssembly();
            if (asm == null) return false;

            _wmT = _wmT ?? asm.GetType("World.WorldManager");
            _trackerT = _trackerT ?? asm.GetType("World.MapPlayerTracker");
            _lootT = _lootT ?? asm.GetType("Loot.LootManager");

            if (_wmT != null) _getState = _wmT.GetMethod("GetCampaignState", Any);
            if (_trackerT != null) _movingF = _trackerT.GetField("isMovingOnMap", Any);
            if (_lootT != null)
                _endLoot = _lootT.GetMethod("EndLoot", Any, null, Type.EmptyTypes, null)
                        ?? _lootT.GetMethod("EndLoot", Any);

            _resolved = _wmT != null && _getState != null && _trackerT != null && _movingF != null;
            _resolveFailed = !_resolved;
            return _resolved;
        }

        private static object StaticOf(Type t)
        {
            if (t == null) return null;
            try
            {
                return t.GetField("Instance", Any)?.GetValue(null)
                    ?? t.GetProperty("Instance", Any)?.GetValue(null);
            }
            catch { return null; }
        }

        private static string StateName(int st)
        {
            switch (st)
            {
                case 0: return "战斗内(0)";
                case 1: return "非战斗场景(1)";
                case 2: return "领奖(2)";
                case 3: return "地图上(3)";
                case -1: return "读不到(-1)";
                default: return st.ToString();
            }
        }

        private static string PhaseName(int phase)
        {
            switch (phase)
            {
                case 0: return "进入节点(0)";
                case 1: return "离开节点(1)";
                case 2: return "准备移动(2)";
                case 3: return "移动(3)";
                default: return phase.ToString();
            }
        }

        private static object CurrentNode()
        {
            try { return MapSync.CurrentMapNode(); } catch { return null; }
        }

        /// <summary>
        /// 现在是否"站在地图界面上"（战役状态 = 地图上(3)）。
        ///
        /// `MapMarkers` 用它决定**要不要动原生小人**：商店/战斗里地图节点是不可见的，
        /// 这时候把原生小人按"节点世界坐标"钉住，只会把人从商店/战场上拽走（=小人乱飞的一条）。
        /// </summary>
        internal static bool OnMapScreen()
        {
            return CampaignState() == 3;
        }

        private static int CampaignState()
        {
            try
            {
                if (!Resolve()) return -1;
                var wm = StaticOf(_wmT);
                if (wm == null) return -1;
                var v = _getState.Invoke(wm, null);
                return v == null ? -1 : Convert.ToInt32(v);            }
            catch { return -1; }
        }

        /// <summary>
        /// 游戏此刻是否正在**把小人从一格挪到另一格**（`MapPlayerTracker.isMovingOnMap`）。
        ///
        /// `MapMarkers` 用它避开这段：补间期间位置是游戏在写，我们去写就是两边抢，
        /// 表现就是"点过去人没了 / 落在旧格子上"。
        /// </summary>
        internal static bool Travelling()
        {
            return Moving();
        }

        private static bool Moving()
        {
            try
            {
                if (!Resolve()) return false;
                var t = StaticOf(_trackerT);
                return t != null && _movingF.GetValue(t) is bool b && b;
            }
            catch { return false; }
        }

        private static bool PauseShowing()
        {
            try
            {
                var t = StaticReferences.GameAssembly()?.GetType("UI.PauseMenu");
                var inst = StaticOf(t);
                if (inst == null) return false;
                var f = t.GetField("isPauseMenuShowing", Any);
                return f != null && f.GetValue(inst) is bool b && b;
            }
            catch { return false; }
        }

        /// <summary>命令队列是否不空闲（+ 队列里前几条是什么，直接点名）。</summary>
        private static bool CommandBusy(out int qlen, out string names)
        {
            qlen = -1;
            names = "";
            try
            {
                var h = StaticReferences.CommandHandlerInstance?.Invoke();
                if (h == null) return false;
                var t = h.GetType();

                var qf = t.GetField("CommandQueue", Any);
                if (qf?.GetValue(h) is IList q)
                {
                    qlen = q.Count;
                    if (q.Count > 0)
                    {
                        var sb = new StringBuilder();
                        for (int i = 0; i < q.Count && i < 4; i++)
                        {
                            if (i > 0) sb.Append(',');
                            sb.Append(q[i]?.GetType().Name ?? "null");
                        }
                        names = sb.ToString();
                    }
                }

                var m = t.GetMethod("GetIsCommandBusy", Any);
                if (m != null && m.Invoke(h, null) is bool busy) return busy;
                return qlen > 0;
            }
            catch { return false; }
        }

        private static string NodeKeyOf(object nodeOrPacked)
        {
            try
            {
                if (nodeOrPacked == null) return "?";
                if (nodeOrPacked is int packed)
                    return packed < 0 ? "?" : (packed / 1000) + ":" + (packed % 1000);
                var key = MapSync.NodeKey(nodeOrPacked);
                return string.IsNullOrEmpty(key) ? "?" : key;
            }
            catch { return "?"; }
        }

        private static bool Adjacent(object cur, object clicked)
        {
            try
            {
                if (cur == null || clicked == null) return false;
                if (ReferenceEquals(cur, clicked)) return true;

                var nodeF = cur.GetType().GetField("node", Any);
                var a = nodeF?.GetValue(cur);
                var b = nodeF?.GetValue(clicked);
                if (a == null || b == null) return false;

                var nextM = a.GetType().GetMethod("GetNextNodeList", Any, null, Type.EmptyTypes, null);
                if (nextM?.Invoke(a, null) is IEnumerable la)
                {
                    foreach (var x in la) if (ReferenceEquals(x, clicked)) return true;
                }
                if (nextM?.Invoke(b, null) is IEnumerable lb)
                {
                    foreach (var x in lb) if (ReferenceEquals(x, cur)) return true;
                }
                return false;
            }
            catch { return false; }
        }
    }
}
