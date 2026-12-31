using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 独自在战斗里倒下、怪还没清完 —— 把这场战斗**按失败收场**，并且不让那个节点显示成"已完成"。
    ///
    /// 用户 m02425 定的规则：
    ///   · 战斗还在 → 先把它清理掉（人已经死了，这场打不下去了）；
    ///   · 既然是**被打死**，那就是失败 ⇒ 对应节点**不能**打上"已完成"的勾。
    ///
    /// 原生是怎么结束的（IL 实录）：
    ///   `CharacterPlayer.CheckDeath` → `PlayerDie`（只把 `isDead` 设成 true）
    ///   → `BattleManager.CheckWinOrLose` 里 `isDead` → `new CommandBattleOver(false)`
    ///   → `CommandBattleOver/<Execute>d__2::MoveNext` → `battleFieldConfig.PlayerDeathConsequence()`
    ///   → `BattleFieldConfigStandard/<PlayerDeathConsequence>d__1::MoveNext` → `new CommandGameOver()`。
    ///   我们在 `CommandGameOver` 的构造函数上拦住了它（<see cref="DeathSync.GameOverPrefix"/>），
    ///   于是战斗就永远停在那里 —— 这就是要补的那一环。
    ///
    /// 为什么**不能**直接调 `BattleManager.Win()`：
    ///   `Win` 开头就有 `if (CharacterPlayer.Instance.isDead) return;` —— 死人是走不进去的；
    ///   而且 `Win` 会发战利品、加 `KillEnemy` 标记、刷成就、把节点标成已完成。
    ///   所以这里照抄 `Win` 的**清理段**（顺序一致），但不碰战利品/标记/成就，也不判胜。
    ///
    /// 节点"已完成"的来源（IL 实证，见 <see cref="SetVisitedPrefix"/> 的注释）：
    ///   `MapPlayerTracker.UpdateMap()` → `MapView.SetCurrentNodeAsVisited()` → `MapNode.SetVisited()`。
    ///   也就是**地图刷新时站在哪个节点上，那个节点就被打勾**，与胜负无关；
    ///   `ContinueOnMap`/`SetVisitedByPath` 只在 `InitializeGame`（读档进图）时被调用，和这一场无关。
    ///   所以这里挂 `MapNode.SetVisited()` 的 **prefix**，只在"我一个人打输了"这一次跳过它
    ///   （用户 m02652：队友同场打赢、我中途倒下又被救活 —— 那个节点是打赢的，必须照常打勾）。
    ///   判据用 <see cref="_pendingUnmark"/> 这个一次性标志，只有 <see cref="Abort"/> 会置位。
    /// </summary>
    internal static class BattleAbort
    {
        private static bool _resolved, _failed;
        private static Type _gmType, _wmType, _mapNodeType;

        private static MethodInfo _leaveBattle;
        private static MethodInfo _setCampaignState, _changeBattleUI, _cleanAllMana, _closeManaConverter;
        private static MethodInfo _afterBattleCards, _cardBattleEnd, _ruleBattleEnd, _relicBattleEnd;
        private static MethodInfo _removeAllAbilities, _characterBattleEnd, _cleanAllOrganism;
        private static MethodInfo _stopBgm, _restoreRNumber, _showTopHp;

        /// <summary>本场战斗是否已经按失败清理过（每场只做一次）。</summary>
        private static bool _aborted;
        private static bool _busyWaitLogged;
        private static float _readyAt;
        /// <summary>
        /// 待撤销"已完成"标记。**只有**"独自倒下、把战斗按失败收掉"这一种情况会置位。
        ///
        /// 用户 m02652 纠正：队友同场打赢、我中途倒下又被救活 —— 那个节点是**打赢的**，
        /// 必须正常打勾；只有"我一个人打输了"才不打勾。
        /// 所以这里不再看 `DeathSync.SelfDown`（那个状态两种情形都会是 true），
        /// 而是用 Abort 置的**一次性**标志：它只在失败收场后置位，下一次 `ContinueOnMap` 用掉即清。
        /// </summary>
        private static bool _pendingUnmark;

        /// <summary>
        /// 这一场是"打输了"的：怪被 <see cref="Abort"/> 清空之后，游戏的 `CheckWinOrLose` 会误判成赢
        /// （没有怪 + 人活着），于是复活起身时冒出击败奖励、节点被打勾（用户 m04009/m04033）。
        /// 这个标记从 Abort 起一直挂着，直到下一场 `BattleManager.BattleInitialize` 才清。
        /// </summary>
        private static bool _voidBattle;

        internal static bool Ready => !_failed && _resolved && _leaveBattle != null;

        /// <summary>
        /// 这一场是不是已经被我们按"失败"收掉了（= 我独自倒下、场上没人能扶我）。
        /// `RestHooks` 用它决定"要不要把视角切到篝火"：只有这种局面才切，队友在场打赢的不切
        /// （用户 m04534：队友打赢本来就会扶人，没扶起来是 bug，不该拿篝火兜）。
        /// </summary>
        internal static bool Aborted => _aborted;

        // ── 反射小工具 ───────────────────────────────────────────
        private static object Inst(Type t)
        {
            if (t == null) return null;
            try
            {
                var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (f != null) return f.GetValue(null);
                var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                return p?.GetValue(null, null);
            }
            catch { return null; }
        }

        private static MethodInfo Meth(Type t, string name, params Type[] args)
        {
            if (t == null) return null;
            try
            {
                return args != null && args.Length > 0
                    ? t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, args, null)
                    : t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                        Type.EmptyTypes, null);
            }
            catch { return null; }
        }

        /// <summary>调一个无参实例方法（拿不到实例/方法就静默跳过，逐个打日志）。</summary>
        private static void Call(Type t, MethodInfo m, string label)
        {
            if (m == null) { DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] 放弃战斗：" + label + " 拿不到，跳过"); return; }
            var o = Inst(t);
            if (o == null) { DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] 放弃战斗：" + label + " 没有实例，跳过"); return; }
            try { m.Invoke(o, null); }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] 放弃战斗：" + label + " 出错：" + ex.InnerException?.Message ?? ex.Message); }
        }

        internal static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) { _failed = true; return; }

                var bm = asm.GetType("Combat.BattleWorld.BattleManager");
                var bfm = asm.GetType("Combat.BattleWorld.BattleFieldManager");
                var wm = asm.GetType("World.WorldManager");
                var ui = asm.GetType("UI.UIManager");
                var mana = asm.GetType("Combat.ManaManager");
                var conv = asm.GetType("Combat.ManaConverter");
                var cards = asm.GetType("Combat.CardManager");
                var player = asm.GetType("Combat.CharacterPlayer");
                var summon = asm.GetType("Organism.SummonManager");
                var relic = asm.GetType("Relic.RelicManager");
                var rules = asm.GetType("Collection.Rules.RuleManager");
                var audio = asm.GetType("Utilities.Audio.AudioManager");
                var rn = asm.GetType("RollNumber.RollNumberManager");
                var topUi = asm.GetType("UI.TopUIItemManager");

                _gmType = asm.GetType("Utilities.GameManager");
                _wmType = wm;
                _mapNodeType = asm.GetType("World.NewMap.MapNode");

                _leaveBattle = Meth(bm, "LeaveBattle");
                _setCampaignState = Meth(wm, "SetCampaignState", typeof(int));
                _changeBattleUI = Meth(ui, "ChangeBattleUI", typeof(int));
                _cleanAllMana = Meth(mana, "CleanAllMana");
                _closeManaConverter = Meth(conv, "CloseManaConverter");
                _afterBattleCards = Meth(cards, "AfterBattleCleanAllCardsToLibrary");
                _cardBattleEnd = Meth(cards, "BattleEnd");
                _ruleBattleEnd = Meth(rules, "BattleEnd");
                _relicBattleEnd = Meth(relic, "BattleEnd");
                _removeAllAbilities = Meth(player, "RemoveAllAbilities");
                _characterBattleEnd = Meth(player, "BattleEnd");
                _cleanAllOrganism = Meth(summon, "CleanAllOrganism");
                _stopBgm = Meth(audio, "TryStopBattleBGM");
                _restoreRNumber = Meth(rn, "RestoreAllRNumberTempoState");
                _showTopHp = Meth(topUi, "ShowTopUIHealthAndHidePlayerInfo");

                // 这几项是"清理"的关键；`LeaveBattle` 是回地图的唯一出口，拿不到就整块放弃
                if (_leaveBattle == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] ✘ 放弃战斗：拿不到 BattleManager.LeaveBattle，这项没挂上");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] ✔ 放弃战斗：已就绪（独自倒下且怪没清完时，按失败收场）");
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] 放弃战斗解析异常：" + ex.Message);
            }
        }

        internal static void Install(Harmony harmony)
        {
            Resolve();
            try
            {
                // "已完成"标记的唯一来源（IL 实证，见 SetVisitedPrefix 的注释）：
                //   MapPlayerTracker.UpdateMap() → MapView.SetCurrentNodeAsVisited() → MapNode.SetVisited()
                // 所以真正要拦的是 `MapNode.SetVisited()` 本身。
                var m = _mapNodeType?.GetMethod("SetVisited",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m != null)
                {
                    harmony.Patch(m, prefix: new HarmonyMethod(typeof(BattleAbort).GetMethod(
                        nameof(SetVisitedPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] ✔ 节点打勾已接管：打输的那一场不给\"已完成\"");
                }
                else
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] 找不到 MapNode.SetVisited，节点“未完成”标记没挂上");
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] MapNode.SetVisited 挂载失败：" + ex.Message);
            }

            // 打输的那一场，怪被我们清掉之后游戏自己会算成"赢"（`CheckWinOrLose`：没有怪了 + 人活着 → Win()），
            // 于是复活起身时会冒出"击败奖励：卡牌 + 金币"，节点也会被打上勾（用户 m04009 报的就是这个）。
            // 所以 Win() 也要拦：这一场已经被 <see cref="Abort"/> 判负，就不许再判胜。
            try
            {
                var bm = _bmType();
                var win = bm?.GetMethod("Win", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (win != null)
                {
                    harmony.Patch(win, prefix: new HarmonyMethod(typeof(BattleAbort).GetMethod(
                        nameof(WinPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] ✔ 胜利判定已接管：按失败收场的那一场不会再发奖励");
                }

                var init = bm?.GetMethod("BattleInitialize",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (init != null)
                {
                    harmony.Patch(init, prefix: new HarmonyMethod(typeof(BattleAbort).GetMethod(
                        nameof(BattleInitPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] Win 判定挂载失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 打赢了的那一场照常放行；只有"已经被 <see cref="Abort"/> 判负、但怪被我们清空"的那一场才拦。
        /// </summary>
        private static bool WinPrefix()
        {
            if (!_voidBattle) return true;

            DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] 这一场已经按失败收场 → 跳过胜利结算（不发奖励、不标已完成）");
            return false;
        }

        /// <summary>新的一场开打：上一场的"判负"标记作废。</summary>
        private static bool BattleInitPrefix()
        {
            // ★ 用户 m04704：新的一场开打 = 上一场的"判负"作废。
            //   之前只清了 _voidBattle/_pendingUnmark，_aborted 留着 ⇒ 下一场里
            //   RestHooks 仍然读得到"这一场已经按失败收掉"，于是篝火界面在战斗中弹出来。
            _voidBattle = false;
            _pendingUnmark = false;
            _aborted = false;
            _readyAt = 0f;
            return true;
        }

        /// <summary>
        /// 让**下一次** `MapNode.SetVisited()` 直接不执行（一次性）。
        ///
        /// 现在的用途：篝火救人之后要离开篝火场景，而游戏的出口 `LeaveRestScene()`
        /// 里带着 `MapDisengage()` → 地图一刷新就把"我站着的这个节点"打上勾。
        /// 可那一格是被救的人倒下的地方，队友只是来拉他一把，并没有在这里休息/清怪
        /// —— 打勾等于白白消耗掉一个节点。所以离开之前在这里登记一次。
        /// </summary>
        internal static void SkipNextVisited(string why)
        {
            _pendingUnmark = true;
            _pendingUnmarkWhy = why;
        }

        private static string _pendingUnmarkWhy;

        /// <summary>
        /// 当前地图节点的 `nodeType`（`World.NodeType`）：Enemy=0 Boss=1 EliteEnemy=2 RestPoint=3 Store=4
        /// Mystery=5 EmptyNode=6 SmallGame=7 Upgrade=8 Treasure=9 RemoveCard=10 TachiEDialogue=11
        /// **ChapterTransition=12** TestType=13。取不到返回 -1。
        /// </summary>
        private static int CurrentNodeType()
        {
            try
            {
                var wm = Inst(_wmType);
                if (wm == null) return -1;

                var node = _wmType.GetField("currentMapNode",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(wm);
                if (node == null) return -1;

                var inner = node.GetType().GetField("node",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(node) ?? node;
                var f = inner.GetType().GetField("nodeType",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return -1;

                return Convert.ToInt32(f.GetValue(inner));
            }
            catch { return -1; }
        }

        /// <summary>
        /// `World.NewMap.MapNode.SetVisited()` 的 prefix —— 打输的那一场**跳过打勾**。
        ///
        /// ── "已完成"到底是谁打的（IL 实证，2026-10-22 13:2x）──────────────────
        /// 我第一版以为来自 `GameManager.ContinueOnMap`，**错了**：全库扫描后
        /// `SetVisitedByPath` / `ContinueOnMap` 只有一个调用点 —— `GameManager.InitializeGame`
        /// （也就是**读档进图**时把历史路径补上勾），与打完战斗无关。
        ///
        /// 真正的路径是：
        /// <code>
        /// World.MapPlayerTracker::UpdateMap()
        ///     IL_0007  callvirt  World.MapView::SetCurrentNodeAsVisited
        ///     IL_0013  callvirt  World.MapView::SetAttainableNodes
        ///     IL_001E  callvirt  World.MapView::SetLines
        ///
        /// World.MapView/&lt;SetCurrentNodeAsVisited&gt;d__50::MoveNext
        ///     if (WorldManager.Instance.currentMapNode.visited) return;      // IL_0022-002C
        ///     currentMapNode = GetMapNodeByID(currentMapNode.node.nodeID);
        ///     await currentMapNode.SetVisited();                             // IL_0057
        ///
        /// World.NewMap.MapNode/&lt;SetVisited&gt;d__32::MoveNext
        ///     if (visited) return;                                           // IL_0021-0028
        ///     visited = true;                                                // IL_002F
        ///     _visitedOverlay = Instantiate(MapView.nodeClearOverlayPrefab, transform);
        ///     DOScale(1, 0.1f) 并 await
        /// </code>
        /// 也就是说：**只要地图刷新时你站在哪个节点上，那个节点就被打勾** —— 与"有没有打赢"无关。
        /// 所以"独自打输、战斗被我按失败收掉"之后回到地图，游戏照样会把这个节点勾上（就是用户说的
        /// "打输了怎么会有已完成"——正常情况下确实不会有，是我们把它从必死的 Game Over 里救出来之后才出现的）。
        ///
        /// 这里用一次性标志 <see cref="_pendingUnmark"/> 拦掉那唯一一次 `SetVisited`：
        /// prefix 返回 false ⇒ 方法不执行 ⇒ Harmony 返回 `default(UniTask)`（= 已完成），
        /// 调用方 await 立刻拿到结果，而 `visited` 仍是 false、覆盖层也不会被造出来。
        /// </summary>
        private static bool SetVisitedPrefix(object __instance)
        {
            try
            {
                if (!_pendingUnmark) return true;     // 正常打勾：放行
                _pendingUnmark = false;

                string why = _pendingUnmarkWhy;
                _pendingUnmarkWhy = null;
                DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] 跳过打勾：" +
                    (string.IsNullOrEmpty(why) ? "这个节点就是我打输的那一场" : why) +
                    "（节点类型=" + CurrentNodeType() + "，节点ID=" + NodeIdOf(__instance) + "）");
                return false;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] 拦截节点打勾时出错（放行）：" + ex.Message);
                return true;
            }
        }

        /// <summary>`MapNode.node.nodeID`（`World.NewMap.Node::nodeID`）。取不到返回 -1。</summary>
        private static int NodeIdOf(object mapNode)
        {
            try
            {
                if (mapNode == null) return -1;
                var inner = mapNode.GetType().GetField("node",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(mapNode) ?? mapNode;
                var f = inner.GetType().GetField("nodeID",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f == null ? -1 : Convert.ToInt32(f.GetValue(inner));
            }
            catch { return -1; }
        }

        /// <summary>每场战斗开始时复位（由 <see cref="DeathSync"/> 在复活/换场时调）。</summary>
        internal static void Reset()
        {
            _aborted = false;
            _readyAt = 0f;
            _pendingUnmark = false;
        }

        /// <summary>
        /// 由 <see cref="DeathSync.Tick"/> 在"独自倒下、战斗里还有怪"时调用。
        /// 给一点宽限（1 秒），避免和游戏自己的收尾抢同一帧。
        /// </summary>
        internal static void Tick()
        {
            if (!Ready || _aborted) return;
            if (!DeathSync.SelfDown) return;
            if (!EnemySync.AnyEnemy) return;

            // ★ 用户 m04982：判据不能按"两个人"写。这里要问的是"这场战斗里还有没有**活着的**人"，
            //   而不是"还有没有人"（倒下的人也还在同场名单里）。
            //   · 同场还有人站着 → 这场由他们打下去，我只观战，**不能**替他们清场（清掉就是本地区域分叉）；
            //   · 同场一个活人都没有（含三人以上一起倒）→ 这场不可能打赢 ⇒ 按失败收场。
            int aliveHere = BattleScope.AliveWithMe;
            if (aliveHere > 0) return;

            // 必须等命令队列空闲再拆战斗：独自倒下时游戏会走 CommandBattleOver →
            // PlayerDeathConsequence。若此时直接 LeaveBattle 打断它正在 await 的 async 链，
            // CommandBattleOver 会永久留在队列里（实测 20:15:48 后地图队列忙 3 分钟以上不释放）。
            if (EnemySync.CmdBusy())
            {
                if (!_busyWaitLogged)
                {
                    _busyWaitLogged = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] 独自倒下，但命令队列还忙（CommandBattleOver 正在收尾）→ 等它释放后再清理战斗");
                }
                _readyAt = (float)CoopClock.Seconds + 0.5f;
                return;
            }
            _busyWaitLogged = false;

            float now = (float)CoopClock.Seconds;
            if (_readyAt <= 0f) { _readyAt = now + 1.0f; return; }
            if (now < _readyAt) return;

            Abort();
        }

        /// <summary>把这场战斗按"失败"收场：照抄 `BattleManager.Win()` 的清理段，但不给战利品、不算胜利。</summary>
        // ★ 用户 m03025：`LeaveBattle` 有时没把战斗世界收干净（我们随即把篝火盖在
        //   战斗场景上），复活以后就回不到地图。这里给它一个可重复调用的出口：
        //   只在"确实还在战斗里"时重放原生离场，别的什么都不做。
        internal static void EnsureLeftBattle()
        {
            try
            {
                if (!Ready || _leaveBattle == null) return;
                var bm = Inst(_bmType());
                if (bm == null) return;

                _leaveBattle.Invoke(bm, null);
                DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] 战斗世界还没退干净 → 再走一次原生离场（LeaveBattle）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] 补一次离场出错：" + (ex.InnerException?.Message ?? ex.Message));
            }
        }


        internal static void Abort()
        {
            if (_aborted) return;
            _aborted = true;
            _pendingUnmark = true;    // 回地图时把这一场的"已完成"取消掉（只此一次）
            _voidBattle = true;       // 这一场不许再判胜（复活后游戏会误判，见字段注释）

            try
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] 独自倒下且怪没清完（节点类型=" + CurrentNodeType()
                    + "，0=普通怪 1=Boss 2=精英）→ 这场按失败结束：不给战利品、这个节点不打勾");

                // 顺序照 `BattleManager.Win()`：先是数字/UI 的收拢，再清卡清增益，最后才是 LeaveBattle
                Call(_rnType(), _restoreRNumber, "RestoreAllRNumberTempoState");
                Call(_topUiType(), _showTopHp, "ShowTopUIHealthAndHidePlayerInfo");

                try { _setCampaignState?.Invoke(Inst(_wmType), new object[] { 2 }); } catch { }
                try { _changeBattleUI?.Invoke(Inst(_uiType()), new object[] { 2 }); } catch { }

                Call(_manaType(), _cleanAllMana, "CleanAllMana");
                Call(_convType(), _closeManaConverter, "CloseManaConverter");
                Call(_cardsType(), _afterBattleCards, "AfterBattleCleanAllCardsToLibrary");
                Call(_playerType(), _removeAllAbilities, "RemoveAllAbilities");
                Call(_summonType(), _cleanAllOrganism, "CleanAllOrganism");
                Call(_relicType(), _relicBattleEnd, "RelicManager.BattleEnd");
                Call(_cardsType(), _cardBattleEnd, "CardManager.BattleEnd");
                Call(_rulesType(), _ruleBattleEnd, "RuleManager.BattleEnd");
                Call(_audioType(), _stopBgm, "TryStopBattleBGM");

                // 最后一步：清怪 + 回地图（`MapDisengage`）。原来的节点不会因为我们"失败"而回血/回手牌。
                try { _leaveBattle.Invoke(Inst(_bmType()), null); }
                catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] LeaveBattle 出错：" + (ex.InnerException?.Message ?? ex.Message)); }

                Call(_playerType(), _characterBattleEnd, "Character.BattleEnd");

                DiceCoopPlugin.Log?.LogInfo("[Coop][战斗] 已按失败离开战斗；回地图时撤掉打勾，人留在原地等队友来救");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][战斗] 放弃战斗时出错：" + ex.Message);
            }
        }

        // ── 类型缓存（`Resolve` 里只解析成员，这里按名字取类型，避开字段爆炸） ──
        private static Assembly _asm;
        private static Type T(string name)
        {
            try { return (_asm ??= StaticReferences.GameAssembly())?.GetType(name); } catch { return null; }
        }
        private static Type _bmType() => T("Combat.BattleWorld.BattleManager") ?? null;
        private static Type _rnType() => T("RollNumber.RollNumberManager");
        private static Type _topUiType() => T("UI.TopUIItemManager");
        private static Type _uiType() => T("UI.UIManager");
        private static Type _manaType() => T("Combat.ManaManager");
        private static Type _convType() => T("Combat.ManaConverter");
        private static Type _cardsType() => T("Combat.CardManager");
        private static Type _playerType() => T("Combat.CharacterPlayer");
        private static Type _summonType() => T("Organism.SummonManager");
        private static Type _relicType() => T("Relic.RelicManager");
        private static Type _rulesType() => T("Collection.Rules.RuleManager");
        private static Type _audioType() => T("Utilities.Audio.AudioManager");
    }
}
