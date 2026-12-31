using System;
using System.Reflection;
using Diceomancer.Coop;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 黑鱼 Boss「死锁」的全队改骰次数（0.4.6.35）。
    ///
    /// 游戏本体在 `RelicTheOneDice.CanBeActive()` 里检查：
    ///   RuleManager.ContainSpecialStrategy("LimitedTheOneDiceRelic")
    ///   + battleTurnStoryMarkerInfoCollection.GetStoryMarkerProgress("UseTheOneDiceRelic")
    /// 每名玩家各自有一份计数；本类只处理联机房规「全队共用」：
    ///   · 仅当本地死锁策略 `LimitedTheOneDiceRelic` 激活、且队友同在这场战斗时才生效；
    ///   · 房主用 <see cref="DeadlockPool"/> 独占记账：整队本回合共 X 次（X = GetStrategyNumber()）；
    ///   · 客机不自己扣公共账，先向房主请求；Grant 后重新执行原本的点击入口；
    ///   · 新回合清空预算；若策略值 X 中途变化，只调整上限，不忘记已用次数。
    ///
    /// 不再拦截 `StartChangeNumberByChaosEffect` / `RNumberPlusSub` / `NumberSetterFinish`，
    /// 也不再读取 `DICE_COOP_DICE_CAP`；普通战斗与「各人一份」完全交给游戏原版。
    /// </summary>
    internal static class DiceBudget
    {
        private const string DeadlockStrategy = "LimitedTheOneDiceRelic";
        private const string UseMarker = "UseTheOneDiceRelic";

        // DiceBudgetAction.Op
        internal const int OpRequest = 1;
        internal const int OpGrant = 2;
        internal const int OpDeny = 3;
        internal const int OpRefund = 4;
        internal const int OpRule = 5;

        private static readonly DeadlockPool _pool = new DeadlockPool();
        private static bool _ready;
        private static bool _failed;

        private static Type _holderType;
        private static Type _oneDiceType;
        private static Type _ruleManagerType;
        private static Type _battleManagerType;
        private static FieldInfo _holderRelicField;
        private static FieldInfo _ruleInstanceField;
        private static MethodInfo _tryActiveRelic;
        private static MethodInfo _oneDiceActive;
        private static MethodInfo _containStrategy;
        private static PropertyInfo _battleInstanceProp;
        private static MethodInfo _getTurnMarkerCollection;
        private static MethodInfo _getMarkerProgress;
        private static MethodInfo _getTurnCount;
        private static MethodInfo _startWholeNewTurn;

        // 房主本回合账本对应的战斗 / 游戏内回合
        private static int _hostBattleId = int.MinValue;
        private static int _hostTurn = int.MinValue;

        // 客机等待房主答复的请求（一次只允许一个）
        private static bool _pending;
        private static int _nextRequestId;
        private static int _pendingRequestId;
        private static object _pendingHolder;
        private static bool _applyingGrant;

        internal static int Remaining => _pool.Remaining;
        internal static int Total => _pool.Limit;

        internal static void Resolve()
        {
            _failed = false;
            _ready = false;
            try
            {
                Assembly asm = StaticReferences.GameAssembly();
                _holderType = FindType(asm, "RelicHolder");
                _oneDiceType = FindType(asm, "RelicTheOneDice");
                _ruleManagerType = FindType(asm, "RuleManager");
                _battleManagerType = FindType(asm, "BattleManager");
                if (_holderType == null || _oneDiceType == null ||
                    _ruleManagerType == null || _battleManagerType == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][死锁改骰] ✘ 找不到类型：RelicHolder/RelicTheOneDice/RuleManager/BattleManager");
                    return;
                }

                const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic |
                                         BindingFlags.Instance | BindingFlags.Static;
                _holderRelicField = _holderType.GetField("Relic", any);
                _ruleInstanceField = _ruleManagerType.GetField("Instance", any);
                _tryActiveRelic = _holderType.GetMethod("TryActiveRelic", any);
                _oneDiceActive = _oneDiceType.GetMethod("RelicActive", any);
                _containStrategy = _ruleManagerType.GetMethod("ContainSpecialStrategy", any);

                _battleInstanceProp = _battleManagerType.GetProperty("Instance", any);
                if (_battleInstanceProp != null)
                {
                    _getTurnMarkerCollection = _battleManagerType.GetMethod(
                        "GetBattleTurnStoryMarkerInfoCollection", any);
                    if (_getTurnMarkerCollection != null)
                    {
                        Type markerType = _getTurnMarkerCollection.ReturnType;
                        _getMarkerProgress = markerType?.GetMethod("GetStoryMarkerProgress", any);
                    }
                    _getTurnCount = _battleManagerType.GetMethod("GetTurnCount", any);
                    _startWholeNewTurn = _battleManagerType.GetMethod("StartWholeNewTurn", any);
                }

                if (_holderRelicField == null || _ruleInstanceField == null ||
                    _tryActiveRelic == null || _oneDiceActive == null ||
                    _containStrategy == null || _battleInstanceProp == null ||
                    _getTurnMarkerCollection == null || _getMarkerProgress == null ||
                    _getTurnCount == null || _startWholeNewTurn == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][死锁改骰] ✘ 反射句柄不齐：TryActiveRelic=" + (_tryActiveRelic != null) +
                        " RelicActive=" + (_oneDiceActive != null) +
                        " ContainSpecialStrategy=" + (_containStrategy != null) +
                        " BattleManager.Instance=" + (_battleInstanceProp != null) +
                        " marker=" + (_getMarkerProgress != null) +
                        " StartWholeNewTurn=" + (_startWholeNewTurn != null));
                    return;
                }

                _ready = true;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][死锁改骰] ✔ 已就绪：按 LimitedTheOneDiceRelic 策略启用，只拦 TheOneDice 使用入口");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 初始化失败：" + e.Message);
            }
        }

        internal static void Install(Harmony harmony)
        {
            Resolve();
            if (_failed || harmony == null || !_ready) return;

            int ok = 0, bad = 0;
            try
            {
                var prefix = new HarmonyMethod(typeof(DiceBudget).GetMethod(
                    nameof(PrefixTryActiveRelic), BindingFlags.Public | BindingFlags.Static));
                harmony.Patch(_tryActiveRelic, prefix: prefix);
                ok++;
            }
            catch (Exception e)
            {
                bad++;
                DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 挂 TryActiveRelic 失败：" + e.Message);
            }
            try
            {
                var postfix = new HarmonyMethod(typeof(DiceBudget).GetMethod(
                    nameof(PostfixRelicActive), BindingFlags.Public | BindingFlags.Static));
                harmony.Patch(_oneDiceActive, postfix: postfix);
                ok++;
            }
            catch (Exception e)
            {
                bad++;
                DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 挂 RelicTheOneDice.RelicActive 失败：" + e.Message);
            }
            try
            {
                var postfix = new HarmonyMethod(typeof(DiceBudget).GetMethod(
                    nameof(PostfixWholeNewTurn), BindingFlags.Public | BindingFlags.Static));
                harmony.Patch(_startWholeNewTurn, postfix: postfix);
                ok++;
            }
            catch (Exception e)
            {
                bad++;
                DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 挂 BattleManager.StartWholeNewTurn 失败：" + e.Message);
            }
            DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 入口挂载：成功 " + ok + " / 失败 " + bad);
        }

        private static Type FindType(Assembly asm, string name)
        {
            foreach (var t in asm.GetTypes())
                if (t.Name == name || t.FullName == name) return t;
            return null;
        }

        private static object BattleManager()
        {
            try { return _battleInstanceProp?.GetValue(null); }
            catch { return null; }
        }

        private static int LocalTurnCount()
        {
            try
            {
                object bm = BattleManager();
                if (bm == null || _getTurnCount == null) return int.MinValue;
                return (int)_getTurnCount.Invoke(bm, null);
            }
            catch { return int.MinValue; }
        }

        /// <summary>本机游戏内的 UseTheOneDiceRelic 回合计数（只用于客机确认许可是否真的被使用）。</summary>
        private static int UseMarkerProgress()
        {
            try
            {
                object bm = BattleManager();
                if (bm == null || _getTurnMarkerCollection == null || _getMarkerProgress == null)
                    return 0;
                object collection = _getTurnMarkerCollection.Invoke(bm, null);
                if (collection == null) return 0;
                return (int)_getMarkerProgress.Invoke(collection, new object[] { UseMarker });
            }
            catch { return 0; }
        }

        /// <summary>
        /// 本机当前是否正处于黑鱼「死锁」：返回策略数值 X（每回合可用次数）。
        /// 只读游戏自己的策略与战斗状态，不修改游戏。
        /// </summary>
        private static bool TryGetDeadlockLimit(out int limit)
        {
            limit = 0;
            if (!_ready) return false;
            if (BattleScope.LocalBattleId < 0) return false;
            try
            {
                object rm = _ruleInstanceField?.GetValue(null);
                if (rm == null) return false;
                object[] args = { DeadlockStrategy, null };
                if (!(bool)_containStrategy.Invoke(rm, args)) return false;
                object strategy = args[1];
                if (strategy == null) return false;
                MethodInfo getNumber = strategy.GetType().GetMethod(
                    "GetStrategyNumber", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (getNumber == null) return false;
                int x = (int)getNumber.Invoke(strategy, null);
                if (x <= 0) return false;
                limit = x;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 「全队共用」此刻是否应接管：联机、房主选了共用、死锁生效。
        /// 是否真的同一场战斗由房主对请求里的 BattleId 再核对一次，不依赖队友状态是否已经同步到。
        /// </summary>
        private static bool IsSharedGateApplicable(out int limit)
        {
            limit = 0;
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return false;
                if (!RoomSettings.SharedDicePool) return false;
                return TryGetDeadlockLimit(out limit);
            }
            catch { return false; }
        }

        /// <summary>房主：战斗 / 回合切换时清账；同一回合 X 变化只调上限，不重置已用次数。</summary>
        private static void SyncHostPool(int limit)
        {
            int battleId = BattleScope.LocalBattleId;
            int turn = LocalTurnCount();
            if (battleId != _hostBattleId || turn != _hostTurn)
            {
                _hostBattleId = battleId;
                _hostTurn = turn;
                _pool.Reset();
            }
            _pool.SyncLimit(limit);
        }

        private static bool IsOneDiceHolder(object holder)
        {
            if (!_ready || holder == null || _holderRelicField == null || _oneDiceType == null)
                return false;
            try
            {
                object relic = _holderRelicField.GetValue(holder);
                return relic != null && _oneDiceType.IsInstanceOfType(relic);
            }
            catch { return false; }
        }

        /// <summary>
        /// RelicHolder.TryActiveRelic 的前缀（所有遗物鼠标点击都会过这里）。
        /// 非至尊骰 / 非共用 / 非死锁战斗 / 单人：直接放行原版。
        /// </summary>
        public static bool PrefixTryActiveRelic(object __instance)
        {
            try
            {
                if (_failed || !_ready || !IsOneDiceHolder(__instance)) return true;
                if (_applyingGrant) return true;                  // 房主已批准，放行这次重试
                int limit = 0;
                if (DiceCoopPlugin.LocalPeerIndex == 0)
                {
                    if (!IsSharedGateApplicable(out limit)) return true;
                    SyncHostPool(limit);
                    if (_pool.Remaining > 0) return true;
                    Banner.Show("本回合全队至尊骰次数已用完", 3.5f);
                    DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 房主被拒：全队本回合已用尽（" +
                        _pool.Used + "/" + _pool.Limit + "）");
                    return false;
                }

                if (!IsSharedGateApplicable(out limit)) return true;
                if (_pending)
                {
                    Banner.Show("正在等待房主确认至尊骰次数", 2f);
                    return false;
                }

                int id = ++_nextRequestId;
                if (_nextRequestId <= 0) { _nextRequestId = 1; id = 1; }
                _pending = true;
                _pendingRequestId = id;
                _pendingHolder = __instance;

                var act = new DiceBudgetAction
                {
                    Op = OpRequest,
                    FromPeer = DiceCoopPlugin.LocalPeerIndex,
                    RequestId = id,
                    BattleId = BattleScope.LocalBattleId
                };
                bool sent = Sync.Send(act);
                if (!sent)
                {
                    _pending = false;
                    _pendingRequestId = 0;
                    _pendingHolder = null;
                    return true; // 报文没发出：不把玩家卡死，退回原版判断
                }
                DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 向房主请求一次（req=" + id +
                    "，死锁上限=" + limit + "，战斗=" + act.BattleId + "）");
                return false;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 拦截出错，放行原版：" + e.Message);
                return true;
            }
        }

        /// <summary>房主本机真正使用一次至尊骰时扣公共账（客机的账在 Grant 时已扣）。</summary>
        public static void PostfixRelicActive()
        {
            try
            {
                if (_failed || !_ready || DiceCoopPlugin.LocalPeerIndex != 0) return;
                if (!IsSharedGateApplicable(out int limit)) return;
                SyncHostPool(limit);
                if (_pool.TryConsume())
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 房主使用一次，全队还剩 " +
                        _pool.Remaining + "/" + _pool.Limit);
                }
                else
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 房主使用时账本已空（应被前缀拦下）");
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 扣账出错：" + e.Message);
            }
        }

        /// <summary>游戏每个新回合（含额外回合）重建 UseTheOneDiceRelic 计数时，账本也一起清零。</summary>
        public static void PostfixWholeNewTurn()
        {
            _pool.Reset();
            _pending = false;
            _pendingRequestId = 0;
            _pendingHolder = null;
            _applyingGrant = false;
        }

        /// <summary>房主把当前 SharedDicePool 选择发给客机（房间界面点一下时调用）。</summary>
        internal static void BroadcastSharedRule()
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1 || DiceCoopPlugin.LocalPeerIndex != 0) return;
                Sync.Send(new DiceBudgetAction
                {
                    Op = OpRule,
                    FromPeer = DiceCoopPlugin.LocalPeerIndex,
                    Shared = RoomSettings.SharedDicePool ? 1 : 0
                });
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 广播房规失败：" + e.Message);
            }
        }

        /// <summary>房主控制回执（Grant/Deny）或客机请求（Request/Refund/Rule）的唯一入口。</summary>
        internal static ExecuteOutcome ApplyRemote(DiceBudgetAction act)
        {
            if (act == null) return ExecuteOutcome.Discarded;
            try
            {
                if (!_ready || _failed) return ExecuteOutcome.Discarded;
                // Sync.Send 会先本地执行一份；自己发出的报文在这里忽略。
                if (act.FromPeer == DiceCoopPlugin.LocalPeerIndex) return ExecuteOutcome.Applied;

                if (DiceCoopPlugin.LocalPeerIndex == 0) return HostReceived(act);
                return ClientReceived(act);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 应用报文出错：" + e.Message);
                return ExecuteOutcome.Discarded;
            }
        }

        private static ExecuteOutcome HostReceived(DiceBudgetAction act)
        {
            if (act.FromPeer <= 0) return ExecuteOutcome.Discarded;
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return ExecuteOutcome.Discarded;

            if (act.Op == OpRefund)
            {
                if (IsSharedGateApplicable(out int limit) && act.BattleId == BattleScope.LocalBattleId)
                {
                    SyncHostPool(limit);
                    if (_pool.Refund())
                        DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 退回一次，全队还剩 " +
                            _pool.Remaining + "/" + _pool.Limit + "（来自 P" + act.FromPeer + "）");
                }
                return ExecuteOutcome.Applied;
            }

            if (act.Op != OpRequest) return ExecuteOutcome.Discarded;

            // 只有房主自己也在这场黑鱼战斗里，才用同一份死锁策略给客机记账。
            int lim = 0;
            bool gate = RoomSettings.SharedDicePool &&
                        act.BattleId >= 0 &&
                        act.BattleId == BattleScope.LocalBattleId &&
                        TryGetDeadlockLimit(out lim);
            if (!gate)
            {
                SendGrant(act.FromPeer, act.RequestId, -1, -1);
                return ExecuteOutcome.Applied;
            }

            SyncHostPool(lim);
            if (!_pool.TryConsume())
            {
                Sync.Send(new DiceBudgetAction
                {
                    Op = OpDeny,
                    FromPeer = DiceCoopPlugin.LocalPeerIndex,
                    TargetPeer = act.FromPeer,
                    RequestId = act.RequestId,
                    Remaining = _pool.Remaining,
                    Total = _pool.Limit
                });
                DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 拒绝 P" + act.FromPeer +
                    "（req=" + act.RequestId + "）：全队本回合次数已用尽（" +
                    _pool.Used + "/" + _pool.Limit + "）");
                return ExecuteOutcome.Applied;
            }

            SendGrant(act.FromPeer, act.RequestId, _pool.Remaining, _pool.Limit);
            DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 批准 P" + act.FromPeer +
                "（req=" + act.RequestId + "），全队还剩 " + _pool.Remaining + "/" + _pool.Limit);
            return ExecuteOutcome.Applied;
        }

        private static void SendGrant(int peer, int requestId, int remaining, int total)
        {
            Sync.Send(new DiceBudgetAction
            {
                Op = OpGrant,
                FromPeer = DiceCoopPlugin.LocalPeerIndex,
                TargetPeer = peer,
                RequestId = requestId,
                Remaining = remaining,
                Total = total
            });
        }

        private static ExecuteOutcome ClientReceived(DiceBudgetAction act)
        {
            if (act.FromPeer != 0) return ExecuteOutcome.Discarded; // 只认房主的回执

            if (act.Op == OpRule)
            {
                bool shared = act.Shared != 0;
                if (RoomSettings.SharedDicePool != shared)
                {
                    RoomSettings.SharedDicePool = shared;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 房主设置：全队共用=" + shared);
                }
                return ExecuteOutcome.Applied;
            }

            if (act.Op != OpGrant && act.Op != OpDeny) return ExecuteOutcome.Discarded;
            if (act.TargetPeer != DiceCoopPlugin.LocalPeerIndex) return ExecuteOutcome.Applied;
            if (!_pending || act.RequestId != _pendingRequestId) return ExecuteOutcome.Applied;

            object holder = _pendingHolder;
            _pending = false;
            _pendingRequestId = 0;
            _pendingHolder = null;

            if (act.Op == OpDeny)
            {
                Banner.Show("本回合全队至尊骰次数已用完", 3.5f);
                DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 房主拒绝请求（req=" + act.RequestId + "）");
                return ExecuteOutcome.Applied;
            }

            int before = UseMarkerProgress();
            bool prevApplying = _applyingGrant;
            _applyingGrant = true;
            try
            {
                if (holder != null) _tryActiveRelic.Invoke(holder, null);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死锁改骰] 收到许可后重试使用失败：" + e.Message);
            }
            finally { _applyingGrant = prevApplying; }
            int after = UseMarkerProgress();

            if (after <= before)
            {
                if (act.Remaining >= 0)
                {
                    Sync.Send(new DiceBudgetAction
                    {
                        Op = OpRefund,
                        FromPeer = DiceCoopPlugin.LocalPeerIndex,
                        RequestId = act.RequestId,
                        BattleId = BattleScope.LocalBattleId
                    });
                }
                Banner.Show("至尊骰这次没有使用成功\n" + (act.Remaining >= 0 ? "本次次数已退回" : "请重新尝试"), 3f);
                DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 已获许可但本机未实际使用，已申请退款（req=" +
                    act.RequestId + "）");
            }
            else
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][死锁改骰] 请求已获批准并完成使用（req=" +
                    act.RequestId + "）");
            }
            return ExecuteOutcome.Applied;
        }

        /// <summary>新回合：清空公共账/待答复；客机清掉跨回合的挂起请求。</summary>
        internal static void OnNewPlayerTurn()
        {
            _pool.Reset();
            _pending = false;
            _pendingRequestId = 0;
            _pendingHolder = null;
            _applyingGrant = false;
        }

        /// <summary>离开房间 / 开新局时清干净（RunSync.Reset 调用）。</summary>
        internal static void Reset()
        {
            _pool.Reset();
            _hostBattleId = int.MinValue;
            _hostTurn = int.MinValue;
            _pending = false;
            _nextRequestId = 0;
            _pendingRequestId = 0;
            _pendingHolder = null;
            _applyingGrant = false;
        }

        internal static string DebugState()
        {
            return "共用=" + RoomSettings.SharedDicePool + " 已用=" + _pool.Used +
                   " 上限=" + _pool.Limit + " 待答复=" + _pending;
        }
    }
}
