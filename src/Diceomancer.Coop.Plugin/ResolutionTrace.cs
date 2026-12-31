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
    /// ResolutionTrace —— **只读诊断**（`DICE_COOP_RESOLUTION_TRACE=1` 才启用；默认关闭时所有 Note 立即返回）。
    ///
    /// r36 按 GPT 对 r35 的复审修正了四类问题（全部只影响诊断，不改同步/游戏行为）：
    ///  1. 不再有 20 秒自动删帧。未知状态只记 `stale_frame_warning`，保留挂起、不递减、不取消。
    ///  2. 关联靠**对象身份**：
    ///       - `CommandResolveCard` 实例 → Frame：`Execute` 前缀 `__instance`；
    ///       - `CommandCardFinish` 实例 → 它所属的 Resolve Frame：构造函数 **Postfix** 的 `__instance`
    ///         （游戏里只有 `CommandResolveCard.Execute` 一处 `new CommandCardFinish`，按"同一卡牌引用且尚未绑定 Finish"
    ///         找 Resolve 帧；游戏对象为 null 时退化为取队尾刚插入的那个 Finish 对象）。
    ///       不再使用 "最新一个等待中的帧"。
    ///  3. `CommandFinished` 只处理**具体完成的那条命令**：
    ///       - 实测游戏在 `CommandFinished()` 之前已经把 `_executingCommand = null`（ExecuteNewCommand 内），
    ///         所以改为在 `LogManager.AddLogByCommandEnd(command, isStart=false)` 前缀捕获命令对象引用
    ///         （它在 `await Execute()` 返回之后同步调用，早于出队；`isStart=true` 时清掉未消费的身份）。
    ///       - 完成对象 == 已登记 Finish → finish_complete；== 已登记 Resolve → resolver_complete（无 Finish 则关帧）；
    ///         其它 → command_finished_other，不改变任何 Frame。
    ///  4. 清队取消改为**两阶段**：Prefix 只登记队列里的 Finish 对象快照；原方法执行清队后，
    ///     Postfix 重新检查每个对象是否 "已不在 CommandQueue 且不是 _executingCommand"，确认后才标 Cancelled
    ///     并记 `cleanup_confirmed`。仍在队列 / 无法确认的保留 Pending，只记 `cleanup_unconfirmed`。
    ///     正在执行（`_executingCommand`）的 Finish 即使被 `CommandQueue.Clear()` 移出队列也不算取消 —— 它保持 Running，
    ///     等它自己的 `Execute` 完成后的 `CommandFinished` 收口。
    ///
    /// HP drain 证据（r36 新增；全部是记录，不是屏障）：
    ///   - 生产者租约：`DamageEvents` 的敌人伤害窗口 Prefix/Postfix → hp_writer_open/hp_writer_close；
    ///     `EnemySync.EmitHpSet` 的设值发送也被记为短暂 writer。
    ///   - 四个阶段：produced（生成事件、分配 he 编号）→ sent（Sync.Send 返回）→ received（GameActionExecutor 收到）
    ///     → applied（Apply* 返回的 ExecuteOutcome）。
    ///   - 帧关闭时 `frame_closed` 带 `frameWritersOpen / activeWriters / pendingSend / pendingApply` 与计数；
    ///     帧关闭后（没有打开帧时）再出现的 HP 事件记 `hp_event_after_close`；
    ///     帧已关闭时仍有该帧名下的 writer 才关闭 → `hp_writer_close_after_frame`。
    ///   - 注意：`pendingSend/pendingApply` 是**本进程**的 produced−sent / received−applied，不是跨机 ACK；
    ///     ActiveHpWriters 只覆盖已挂接的生产者（敌人伤害窗口 + HP 设值发送），不代表游戏里全部 HP 写入源。
    ///
    /// 事件前缀 `[Coop][追踪] ev=… id=… parent=… peer=… t=…`；`enc=node#gen` 只是**本地诊断标签**
    /// （`EnsureEncounter` 按节点/上一场终止递增），不是最终网络协议的权威 EncounterId。
    /// </summary>
    internal static partial class ResolutionTrace
    {
        private static bool _enabled;
        private static FieldInfo _cardField;
        private static FieldInfo _sourceField;
        private static int _nextId;

        // 只保留"打开"的帧（按创建顺序）；关闭后的帧进入 _closed 历史，仍保留在身份映射里用于识别迟到事件。
        private static readonly List<Frame> _open = new List<Frame>();
        private static readonly List<Frame> _closed = new List<Frame>();
        private const int ClosedHistoryMax = 64;
        private static readonly Dictionary<object, Frame> _finishToFrame = new Dictionary<object, Frame>(new RefEq());
        private static readonly Dictionary<object, Frame> _resolveToFrame = new Dictionary<object, Frame>(new RefEq());

        private static int _encounterGen;
        private static int _lastNode = int.MinValue;
        private static bool _hasEncounter;
        private static bool _encounterEnded;             // Win() 已进入（独立事实）
        private static bool _encounterCleanupConfirmed;  // 清队 Postfix 已确认（独立事实）
        private static string _encounterLabel = "?";

        private static double _nextStaleCheck;
        private const double StaleWarnSeconds = 20.0;
        private const double StaleRewarnSeconds = 60.0;

        // Execute 完成后的命令身份（LogManager.AddLogByCommandEnd(isStart=false) 前缀捕获，CommandFinished 消费）。
        private static object _pendingExecuted;

        private sealed class RefEq : IEqualityComparer<object>
        {
            public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
            public int GetHashCode(object o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }
        }

        private sealed class Frame
        {
            public int Id, Parent;
            public object Resolve, Finish, Card;
            public string CardName = "?";
            public string Source = "?";
            public double Start;
            public int HpOps, HpSet, HpDelta, HpApply, ControlSends;
            public bool FeedbackDone;
            public bool FinishExecuteStarted, FinishRunning, FinishCompleted, FinishCancelled;
            public bool ResolveCompleted, Countered, Closed, StaleWarned, CleanupKeepLogged;
            public double LastStaleWarnAge;
            public string Encounter = "?";
            public string Terminal = "";
            public double ClosedAt;
            /// <summary>r37：Frame 只是事务追踪的子结构，不承担事务边界；这是它所属的 OperationScope（-1=未登记）。</summary>
            public int ScopeId = -1;
            public int HpEvents { get { return HpSet + HpDelta; } }
        }

        private sealed class CleanupAttempt
        {
            public string Reason = "?";
            public double Time;
            public readonly List<object> Finishes = new List<object>();
        }

        private sealed class WriterLease
        {
            public int Id, FrameId, Parent;
            public string Source = "?";
            public double OpenedAt;
            /// <summary>r37：writer 租约按唯一 ID 配对（不再按 source 反查），并记录开租约时的 OperationScope。</summary>
            public OpScope Scope;
        }

        private static readonly List<CleanupAttempt> _cleanupStack = new List<CleanupAttempt>();
        private static readonly List<WriterLease> _writers = new List<WriterLease>();
        private static int _nextWriter;
        private static int _hpNextEvent;
        private static int _hpProduced, _hpSent, _hpSendFailed, _hpPendingSend;
        private static int _hpReceived, _hpApplied, _hpRejected, _hpPendingApply;
        private static int _hpAfterClose;
        private static int _lastClosedFrameId = -1;
        private static double _lastClosedAt = -1;

        internal static bool Enabled { get { return _enabled; } }

        // ── 安装 ────────────────────────────────────────────────

        internal static void Install(Harmony harmony)
        {
            try
            {
                if (!string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_RESOLUTION_TRACE"), "1", StringComparison.Ordinal))
                    return;

                var asm = StaticReferences.GameAssembly();
                if (asm == null) return;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

                var resolveT = StaticReferences.CommandResolveCardType ?? asm.GetType("Command.CommandResolveCard", false);
                var finishT = asm.GetType("Command.CommandCardFinish", false);
                var pchT = asm.GetType("Command.PlayerCommandHandler", false);
                var logT = asm.GetType("Utilities.LogManager", false);
                var self = typeof(ResolutionTrace);
                Func<string, MethodInfo> hook = n => self.GetMethod(n, AnyStatic);
                int patched = 0;

                if (resolveT != null)
                {
                    _cardField = resolveT.GetField("_card", Any);

                    var valid = resolveT.GetMethod("CheckIsValid", Any, null, Type.EmptyTypes, null);
                    if (valid != null) { harmony.Patch(valid, postfix: new HarmonyMethod(hook(nameof(CheckValidPostfix)))); patched++; }

                    var exec = resolveT.GetMethod("Execute", Any, null, Type.EmptyTypes, null);
                    if (exec != null) { harmony.Patch(exec, prefix: new HarmonyMethod(hook(nameof(ExecutePrefix)))); patched++; }

                    var countered = resolveT.GetMethod("CardBeenCountered", Any, null, Type.EmptyTypes, null);
                    if (countered != null) { harmony.Patch(countered, prefix: new HarmonyMethod(hook(nameof(CounteredPrefix)))); patched++; }
                }

                if (finishT != null)
                {
                    // 构造函数 Postfix：拿到"已经创建的 Finish 实例"（__instance），这是 Finish↔Frame 身份映射的根。
                    ConstructorInfo ctor = null;
                    var ctors = finishT.GetConstructors(Any);
                    for (int i = 0; i < ctors.Length; i++)
                        if (ctor == null || ctors[i].GetParameters().Length >= 1) ctor = ctors[i];
                    if (ctor != null)
                    {
                        harmony.Patch(ctor, postfix: new HarmonyMethod(hook(nameof(FinishCtorPostfix))));
                        patched++;
                    }

                    var finishExec = finishT.GetMethod("Execute", Any, null, Type.EmptyTypes, null);
                    if (finishExec != null) { harmony.Patch(finishExec, prefix: new HarmonyMethod(hook(nameof(FinishExecutePrefix)))); patched++; }

                    // 清队时游戏对队列里每个命令（含正在执行的）调用 BattleOverImmediateResolve() —— 单独标记，
                    // 说明这个 Finish 走了"战斗结束立即结算"的替代路径，而不是普通 Execute。
                    var battleOver = finishT.GetMethod("BattleOverImmediateResolve", Any, null, Type.EmptyTypes, null);
                    if (battleOver != null) { harmony.Patch(battleOver, prefix: new HarmonyMethod(hook(nameof(BattleOverResolvePrefix)))); patched++; }
                }

                // CardManager.CardUsed 对 Casted 牌的最后一步 AddTrigger("CastCardFinished") —— 仅是内部里程碑。
                // r37：TriggerManager.AddTrigger 是**同步派发**（CallTriggerEvent 立刻调用注册回调），没有触发队列。
                // Prefix/Postfix 夹住这次派发的整个调用栈，回调里构造的命令/打开的 writer 继承该 Trigger 的 Scope。
                var triggerBaseT = asm.GetType("Trigger.TriggerBase", false);
                var triggerMgrT = asm.GetType("Trigger.TriggerManager", false);
                var addTrigger = triggerBaseT == null ? null : triggerMgrT?.GetMethod("AddTrigger", Any, null, new[] { triggerBaseT }, null);
                if (addTrigger != null)
                {
                    harmony.Patch(addTrigger, prefix: new HarmonyMethod(hook(nameof(TriggerPrefix))), postfix: new HarmonyMethod(hook(nameof(TriggerPostfix))));
                    patched += 2;
                }

                if (pchT != null)
                {
                    // r37：命令入队后置。AddCommand/InsertCommand 可能因 isStopReceiveNewCommand 拒绝入队，所以 Postfix 里
                    // 确认命令真的在 CommandQueue 里才登记；登记时记录：命令对象、当前执行命令、当前 Trigger 派发、继承的 ScopeId。
                    MethodInfo addCmd = StaticReferences.AddCommand;
                    if (addCmd == null)
                    {
                        var pchMethods = pchT.GetMethods(Any);
                        for (int i = 0; i < pchMethods.Length; i++)
                            if (pchMethods[i].Name == "AddCommand" && pchMethods[i].GetParameters().Length == 2) { addCmd = pchMethods[i]; break; }
                    }
                    if (addCmd != null) { harmony.Patch(addCmd, postfix: new HarmonyMethod(hook(nameof(EnqueuePostfix)))); patched++; }
                    var iCmdT = asm.GetType("Command.ICommand", false);
                    var insertCmd = iCmdT == null ? null : pchT.GetMethod("InsertCommand", Any, null, new[] { iCmdT, typeof(bool) }, null);
                    if (insertCmd != null) { harmony.Patch(insertCmd, postfix: new HarmonyMethod(hook(nameof(EnqueuePostfix)))); patched++; }

                    // CommandFinished：出队后的收口回调。本身不带命令参数，且此时 _executingCommand 已被置空，
                    // 因此用 _pendingExecuted（Log 前缀捕获）来知道"刚完成的是哪条命令"。
                    var finishedM = pchT.GetMethod("CommandFinished", Any, null, Type.EmptyTypes, null);
                    if (finishedM != null) { harmony.Patch(finishedM, postfix: new HarmonyMethod(hook(nameof(CommandFinishedPostfix)))); patched++; }

                    var boClean = pchT.GetMethod("BattleOverResolveAndCleanAllCommand", Any, null, Type.EmptyTypes, null);
                    if (boClean != null)
                    {
                        harmony.Patch(boClean, prefix: new HarmonyMethod(hook(nameof(CleanupPrefix))), postfix: new HarmonyMethod(hook(nameof(CleanupPostfix))));
                        patched += 2;
                    }
                    var goClean = pchT.GetMethod("GameOverAndCleanAllCommand", Any, null, Type.EmptyTypes, null);
                    if (goClean != null)
                    {
                        harmony.Patch(goClean, prefix: new HarmonyMethod(hook(nameof(CleanupPrefix))), postfix: new HarmonyMethod(hook(nameof(CleanupPostfix))));
                        patched += 2;
                    }
                }

                // `await _executingCommand.Execute()` 返回后的第一个同步调用：AddLogByCommandEnd(_executingCommand, isStart:false)。
                // 这时命令对象还活着、还没出队，是身份最可靠的捕获点。
                if (logT != null)
                {
                    MethodInfo logEnd = null;
                    var methods = logT.GetMethods(Any);
                    for (int i = 0; i < methods.Length; i++)
                        if (methods[i].Name == "AddLogByCommandEnd" && methods[i].GetParameters().Length == 2) { logEnd = methods[i]; break; }
                    if (logEnd != null) { harmony.Patch(logEnd, prefix: new HarmonyMethod(hook(nameof(LogCommandPrefix)))); patched++; }
                }

                var bmT = asm.GetType("Combat.BattleWorld.BattleManager", false);
                var winM = bmT?.GetMethod("Win", Any, null, Type.EmptyTypes, null);
                if (winM != null) { harmony.Patch(winM, prefix: new HarmonyMethod(hook(nameof(WinPrefix)))); patched++; }

                _enabled = patched > 0;
                DiceCoopPlugin.Log?.LogInfo("[Coop][追踪] ResolutionTrace r37 " + (_enabled ? "已启用（" + patched + " 个挂点，仅诊断）" : "未找到挂点，未启用"));
            }
            catch (Exception ex)
            {
                _enabled = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop][追踪] ResolutionTrace 安装失败：" + ex.Message);
            }
        }

        // ── 每帧（只做过期提醒；不删除/不递减/不取消任何帧）────────────

        internal static void Tick()
        {
            if (!_enabled) return;
            double now = CoopClock.Seconds;
            if (now < _nextStaleCheck) return;
            _nextStaleCheck = now + 0.5;
            WarnStale(now);
        }

        private static void WarnStale(double now)
        {
            for (int i = 0; i < _open.Count; i++)
            {
                var f = _open[i];
                double age = now - f.Start;
                if (age <= StaleWarnSeconds) continue;
                if (f.StaleWarned && age - f.LastStaleWarnAge < StaleRewarnSeconds) continue;
                f.StaleWarned = true;
                f.LastStaleWarnAge = age;
                Emit("stale_frame_warning", f.Id, f.Parent,
                    "card=" + f.CardName + " enc=" + f.Encounter + " age=" + age.ToString("0.000") +
                    " state=" + StateOf(f) + " hpOps=" + f.HpOps + " (仍保留：不删除、不递减、不取消)");
            }
        }

        // ── 基础 ────────────────────────────────────────────────

        private static Frame TopFrame { get { return _open.Count > 0 ? _open[_open.Count - 1] : null; } }
        private static int CurrentId { get { var f = TopFrame; return f != null ? f.Id : -1; } }
        private static int CurrentParent { get { var f = TopFrame; return f != null ? f.Parent : -1; } }

        private static void Emit(string ev, int id, int parent, string extra)
        {
            if (!_enabled) return;
            try
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][追踪] ev=" + ev + " id=" + id + " parent=" + parent +
                    " peer=" + DiceCoopPlugin.LocalPeerIndex + " t=" + CoopClock.Seconds.ToString("0.000") +
                    (string.IsNullOrEmpty(extra) ? "" : " " + extra));
            }
            catch { }
        }

        private static object CardOf(object resolve)
        {
            try { return resolve == null ? null : _cardField?.GetValue(resolve); }
            catch { return null; }
        }

        private static string NameOf(object card)
        {
            try
            {
                var n = card == null ? null : CastSync.CardName(card);
                if (!string.IsNullOrEmpty(n)) return n.Replace(' ', '_');
            }
            catch { }
            return "?";
        }

        private static string SourceOf(object card)
        {
            try
            {
                if (card == null) return "?";
                if (_sourceField == null)
                {
                    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    for (var t = card.GetType(); t != null && _sourceField == null; t = t.BaseType)
                        _sourceField = t.GetField("cardResolveSource", Any);
                }
                var v = _sourceField?.GetValue(card);
                return v == null ? "?" : v.ToString();
            }
            catch { return "?"; }
        }

        private static string StateOf(Frame f)
        {
            if (f == null) return "unmapped";
            if (f.FinishCancelled) return "finish_cancelled";
            if (f.FinishCompleted) return "finish_completed";
            if (f.FinishRunning) return "finish_running";
            if (f.Finish != null) return "finish_queued";
            if (f.Countered) return "resolve_countered";
            if (f.ResolveCompleted) return "resolve_completed_no_finish";
            return f.FeedbackDone ? "feedback_done" : "resolve_executing";
        }

        private static string FinishStateOf(Frame f)
        {
            if (f == null || f.Finish == null) return "none";
            if (f.FinishCancelled) return "cancelled";
            if (f.FinishCompleted) return "completed";
            if (f.FinishRunning) return "running";
            if (f.FinishExecuteStarted) return "running";
            return "queued";
        }

        private static bool IsFinishType(object cmd)
        {
            return cmd != null && string.Equals(cmd.GetType().Name, "CommandCardFinish", StringComparison.Ordinal);
        }

        private static Frame FrameOfFinish(object finish)
        {
            Frame f;
            if (finish != null && _finishToFrame.TryGetValue(finish, out f)) return f;
            return null;
        }

        // ── 挂点 ────────────────────────────────────────────────

        private static void CheckValidPostfix(object __instance, bool __result)
        {
            if (!_enabled) return;
            var name = NameOf(CardOf(__instance));
            Emit("check_valid", CurrentId, CurrentParent, "card=" + name + " valid=" + (__result ? "1" : "0"));
            // CheckIsValid=false：Execute 不会被调用，因此没有 Frame；只记录跳过，不创建/关闭任何帧。
            if (!__result) Emit("resolver_skipped", -1, -1, "card=" + name + " reason=CheckIsValid_false");
        }

        private static void ExecutePrefix(object __instance)
        {
            if (!_enabled) return;
            EnsureEncounter();
            double now = CoopClock.Seconds;
            WarnStale(now);

            var card = CardOf(__instance);
            var f = new Frame
            {
                Id = ++_nextId,
                Parent = CurrentId,
                Resolve = __instance,
                Card = card,
                CardName = NameOf(card),
                Source = SourceOf(card),
                Start = now,
                Encounter = _encounterLabel,
                ScopeId = ScopeIdOfCommand(__instance)
            };
            _open.Add(f);
            if (__instance != null) _resolveToFrame[__instance] = f;
            Emit("execute_start", f.Id, f.Parent, "card=" + f.CardName + " enc=" + f.Encounter + " source=" + f.Source + " open=" + _open.Count + " scope=" + ScopeTag(f.ScopeId));
        }

        private static void CounteredPrefix(object __instance)
        {
            if (!_enabled) return;
            Frame f = null;
            if (__instance != null) _resolveToFrame.TryGetValue(__instance, out f);
            if (f != null)
            {
                f.Countered = true;
                Emit("countered_start", f.Id, f.Parent, "card=" + f.CardName + " enc=" + f.Encounter + " dur=" + (CoopClock.Seconds - f.Start).ToString("0.000") + " (等 CommandFinished 收口)");
            }
            else
            {
                Emit("countered_start", CurrentId, CurrentParent, "card=" + NameOf(CardOf(__instance)) + " (无对应 resolve 帧)");
            }
        }

        // CommandCardFinish 构造函数 **Postfix**：__instance 即刚创建、已 InsertCommand 的 Finish 对象。
        private static void FinishCtorPostfix(object __instance, object[] __args)
        {
            if (!_enabled) return;
            object card = __args != null && __args.Length > 0 ? __args[0] : null;
            object finish = __instance;
            bool viaQueue = false;
            if (finish == null)
            {
                // 退化路径（构造函数的 __instance 不可用）：从玩家命令队列取刚插入的队尾 Finish。
                finish = LastQueuedFinish();
                viaQueue = finish != null;
            }
            if (finish == null)
            {
                Emit("finish_ctor_unmatched", CurrentId, CurrentParent, "card=" + NameOf(card) + " (既无 __instance 也无队尾 Finish)");
                return;
            }

            // 只在"同一卡牌引用、还没有绑定 Finish、未被反制"的打开帧里找创建者。
            // 游戏里 new CommandCardFinish 唯一调用点在 CommandResolveCard.Execute 的 await 之后。
            Frame owner = null;
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                var f = _open[i];
                if (f.Finish != null || f.Closed || f.Countered) continue;
                if (ReferenceEquals(f.Card, card)) { owner = f; break; }
            }
            if (owner == null)
            {
                Emit("finish_ctor_unmatched", CurrentId, CurrentParent, "card=" + NameOf(card) + " finish=" + ObjId(finish) + " (无未绑定 Finish 的 Resolve 帧)");
                return;
            }

            owner.FeedbackDone = true;
            owner.Finish = finish;
            _finishToFrame[finish] = owner;
            Emit("feedback_complete", owner.Id, owner.Parent,
                "card=" + owner.CardName + " enc=" + owner.Encounter + " source=" + owner.Source +
                " dur=" + (CoopClock.Seconds - owner.Start).ToString("0.000") +
                " hpOps=" + owner.HpOps + " controlSends=" + owner.ControlSends +
                " finish=created finishObj=" + ObjId(finish) + (viaQueue ? " via=queueTail" : ""));
        }

        private static void FinishExecutePrefix(object __instance)
        {
            if (!_enabled) return;
            Frame f = FrameOfFinish(__instance);
            if (f != null)
            {
                f.FinishExecuteStarted = true;
                f.FinishRunning = true;
                Emit("finish_execute_start", f.Id, f.Parent,
                    "card=" + f.CardName + " enc=" + f.Encounter + " finishObj=" + ObjId(__instance) +
                    (f.Closed ? " frameClosed=1" : "") + " state=" + FinishStateOf(f) + " scope=" + ScopeTag(ScopeIdOfCommand(__instance)));
            }
            else
            {
                Emit("finish_execute_start_unmapped", CurrentId, CurrentParent,
                    "finishObj=" + ObjId(__instance) + " (未登记的 Finish，不改变任何帧)");
            }
        }

        private static void BattleOverResolvePrefix(object __instance)
        {
            if (!_enabled) return;
            Frame f = FrameOfFinish(__instance);
            Emit("finish_battleover_resolve", f != null ? f.Id : -1, f != null ? f.Parent : -1,
                "finishObj=" + ObjId(__instance) + " state=" + (f != null ? StateOf(f) : "unmapped") +
                (f != null ? " enc=" + f.Encounter : "") + " (战斗结束立即结算的替代路径)");
        }

        // TriggerManager.AddTrigger(trigger) 的 Prefix：同步派发的开始。
        // 1) 保留 r34/r36 的 CastCardFinished 里程碑（card_used_trigger，不用于关闭）；
        // 2) r37：为这次派发建 Trigger 记录（对象身份、父 Trigger/当前执行命令、继承的 ScopeId），并压栈。
        private static void TriggerPrefix(object[] __args)
        {
            if (!_enabled || __args == null || __args.Length == 0 || __args[0] == null) return;
            try
            {
                var trig = __args[0];
                string name = TriggerNameOf(trig);
                if (string.Equals(name, "CastCardFinished", StringComparison.Ordinal))
                {
                    Frame f = null;
                    for (int i = _open.Count - 1; i >= 0; i--)
                        if (_open[i].FinishRunning && !_open[i].FinishCompleted) { f = _open[i]; break; }
                    Emit("card_used_trigger", f != null ? f.Id : CurrentId, f != null ? f.Parent : CurrentParent,
                        "card=" + (f != null ? f.CardName : "?") + " enc=" + (f != null ? f.Encounter : _encounterLabel) +
                        (f != null ? " finishObj=" + ObjId(f.Finish) : ""));
                }
                OnTriggerBegin(trig, name);
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=trigger_prefix " + ex.Message); }
        }

        // AddTrigger 的 Postfix：同步派发结束（TriggerManager 没有触发队列，回调返回即派发完成）。
        private static void TriggerPostfix(object[] __args)
        {
            if (!_enabled || __args == null || __args.Length == 0 || __args[0] == null) return;
            try { OnTriggerEnd(__args[0]); }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=trigger_postfix " + ex.Message); }
        }

        private static string TriggerNameOf(object trig)
        {
            try
            {
                var tt = trig.GetType();
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var n = tt.GetField("TriggerName", Any)?.GetValue(trig) as string;
                if (n == null) n = tt.GetProperty("TriggerName", Any)?.GetValue(trig, null) as string;
                return n ?? "?";
            }
            catch { return "?"; }
        }

        // LogManager.AddLogByCommandEnd(command, isStart)：Execute 返回后同步调用。
        private static void LogCommandPrefix(object[] __args)
        {
            if (!_enabled || __args == null || __args.Length < 2) return;
            try
            {
                object cmd = __args[0];
                bool isStart = __args[1] is bool && (bool)__args[1];
                NoteCommandLog(cmd, isStart);
            }
            catch { }
        }

        private static void NoteCommandLog(object cmd, bool isStart)
        {
            if (!_enabled || cmd == null) return;
            bool interesting = _finishToFrame.ContainsKey(cmd) || _resolveToFrame.ContainsKey(cmd)
                               || IsFinishType(cmd) || string.Equals(cmd.GetType().Name, "CommandResolveCard", StringComparison.Ordinal);
            if (isStart)
            {
                if (_pendingExecuted != null)
                {
                    Emit("completed_identity_dropped", -1, -1, "type=" + _pendingExecuted.GetType().Name + " (上一条命令的 CommandFinished 未消费)");
                    _pendingExecuted = null;
                }
                if (interesting) Emit("command_exec_begin", CurrentId, CurrentParent, "type=" + cmd.GetType().Name);
                return;
            }
            _pendingExecuted = cmd;
            if (interesting)
                Emit("command_exec_returned", CurrentId, CurrentParent,
                    "type=" + cmd.GetType().Name + " finish=" + (_finishToFrame.ContainsKey(cmd) ? "1" : "0") +
                    " resolve=" + (_resolveToFrame.ContainsKey(cmd) ? "1" : "0"));
        }

        // ExecuteNewCommand 在 await Execute() 完成、CommandQueue.Remove 之后同步调用 CommandFinished()（此时 _executingCommand 已为 null）。
        // 只按捕获到的完成命令身份处理；其它命令不改变任何 Frame。
        private static void CommandFinishedPostfix(object __instance)
        {
            if (!_enabled) return;
            object completed = _pendingExecuted;
            _pendingExecuted = null;
            if (completed == null)
            {
                Emit("command_finished_no_identity", CurrentId, CurrentParent, "note=Execute 未运行(CheckIsValid=false)或无 Log 捕获；不改帧");
                // r37：没有 Log 身份时，用"已在队列/正在执行"反推刚被移除的命令（通常是 CheckIsValid=false 被跳过的命令），
                // 只做队列成员判定，不用时间。让它的 Scope 也能正确终态。
                InferRemovedCommands(__instance);
                return;
            }

            Frame f;
            if (_finishToFrame.TryGetValue(completed, out f))
            {
                if (f.FinishCompleted || f.FinishCancelled || f.Closed)
                {
                    Emit("finish_complete_contradiction", f.Id, f.Parent,
                        "card=" + f.CardName + " enc=" + f.Encounter + " terminal=" + f.Terminal +
                        " state=" + StateOf(f) + " (迟到的 Finish 完成，不改终态)");
                    OnCommandTerminal(completed, "completed");
                    return;
                }
                f.FinishCompleted = true;
                Emit("finish_complete", f.Id, f.Parent,
                    "card=" + f.CardName + " enc=" + f.Encounter + " source=" + f.Source +
                    " dur=" + (CoopClock.Seconds - f.Start).ToString("0.000") +
                    " hpOps=" + f.HpOps + " hpSet=" + f.HpSet + " hpDelta=" + f.HpDelta + " hpApply=" + f.HpApply +
                    " controlSends=" + f.ControlSends + " finishObj=" + ObjId(completed) +
                    " scope=" + ScopeTag(f.ScopeId) + " scopePendingCmds=" + ScopePendingCmds(f.ScopeId));
                CloseFrame(f, "finish_complete");
                OnCommandTerminal(completed, "completed");   // 只关闭 Frame；OperationScope 要等后代命令/Trigger/writer/pendingSend 全清零
                return;
            }

            if (_resolveToFrame.TryGetValue(completed, out f))
            {
                f.ResolveCompleted = true;
                if (f.Finish == null)
                {
                    Emit("resolver_complete_no_finish", f.Id, f.Parent,
                        "card=" + f.CardName + " enc=" + f.Encounter + " source=" + f.Source +
                        " countered=" + (f.Countered ? "1" : "0") +
                        " dur=" + (CoopClock.Seconds - f.Start).ToString("0.000") + " hpOps=" + f.HpOps +
                        " scope=" + ScopeTag(f.ScopeId));
                    CloseFrame(f, f.Countered ? "resolver_countered" : "resolver_no_finish");
                }
                else
                {
                    Emit("resolver_complete_with_finish", f.Id, f.Parent,
                        "card=" + f.CardName + " enc=" + f.Encounter + " finishState=" + FinishStateOf(f) + " (等 Finish 终态再关帧)" +
                        " scope=" + ScopeTag(f.ScopeId));
                }
                OnCommandTerminal(completed, "completed");
                return;
            }

            Emit("command_finished_other", -1, -1, "type=" + completed.GetType().Name + " (不计入 Resolve/Finish)" +
                " scope=" + ScopeTag(ScopeIdOfCommand(completed)));
            OnCommandTerminal(completed, "completed");
        }

        private static void WinPrefix(object __instance)
        {
            if (!_enabled) return;
            bool canAttribute = _hasEncounter && _open.Count == 0;
            Emit("win_entered", CurrentId, CurrentParent,
                "enc=" + _encounterLabel + " openFrames=" + _open.Count +
                " attributed=" + (canAttribute ? "1" : "0") + " (不在这里取消 Finish)");
            // Win() 进入是独立事实；只在当前 encounter 没有未决帧时归属到当前标签。
            // 若已有新一场的帧打开，这次 Win 无法归属（只记日志），不去误伤新 encounter。
            if (canAttribute) _encounterEnded = true;
        }

        // ── 清队：Prefix 只登记；Postfix 重新检查后确认 ────────────

        private static void CleanupPrefix(object __instance, MethodBase __originalMethod)
        {
            if (!_enabled) return;
            string reason = ReasonOf(__originalMethod);
            var attempt = new CleanupAttempt { Reason = reason, Time = CoopClock.Seconds };
            _cleanupStack.Add(attempt);
            try
            {
                if (__instance == null) return;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var t = __instance.GetType();
                var q = t.GetField("CommandQueue", Any)?.GetValue(__instance) as IList;
                var executing = t.GetField("_executingCommand", Any)?.GetValue(__instance);
                int finishes = 0, queuedUnstarted = 0, running = 0;
                if (q != null)
                {
                    for (int i = 0; i < q.Count; i++)
                    {
                        var cmd = q[i];
                        if (cmd == null || !IsFinishType(cmd)) continue;
                        finishes++;
                        attempt.Finishes.Add(cmd);
                        bool isExec = ReferenceEquals(cmd, executing);
                        if (isExec) running++; else queuedUnstarted++;
                        Frame f = FrameOfFinish(cmd);
                        Emit("cleanup_candidate", f != null ? f.Id : -1, f != null ? f.Parent : -1,
                            "reason=" + reason + " finishObj=" + ObjId(cmd) + " executing=" + (isExec ? "1" : "0") +
                            " inQueue=1 state=" + (f != null ? StateOf(f) : "unmapped") +
                            (f != null ? " enc=" + f.Encounter : ""));
                    }
                }
                Emit("cleanup_begin", CurrentId, CurrentParent,
                    "reason=" + reason + " finishes=" + finishes + " queuedUnstarted=" + queuedUnstarted +
                    " running=" + running + " queueLen=" + (q != null ? q.Count : -1) + " enc=" + _encounterLabel);
            }
            catch (Exception ex) { Emit("cleanup_error", CurrentId, CurrentParent, "phase=prefix " + ex.Message); }
        }

        private static void CleanupPostfix(object __instance, MethodBase __originalMethod)
        {
            if (!_enabled) return;
            CleanupAttempt attempt = null;
            if (_cleanupStack.Count > 0)
            {
                attempt = _cleanupStack[_cleanupStack.Count - 1];
                _cleanupStack.RemoveAt(_cleanupStack.Count - 1);
            }
            string reason = attempt != null ? attempt.Reason : ReasonOf(__originalMethod);
            if (attempt == null || __instance == null)
            {
                Emit("cleanup_unconfirmed", CurrentId, CurrentParent, "reason=" + reason + " note=无 Prefix 记录");
                return;
            }
            try
            {
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var t = __instance.GetType();
                var q = t.GetField("CommandQueue", Any)?.GetValue(__instance) as IList;
                var executing = t.GetField("_executingCommand", Any)?.GetValue(__instance);
                int cancelled = 0, keepRunning = 0, stillQueued = 0, alreadyTerminal = 0, unmapped = 0;

                for (int k = 0; k < attempt.Finishes.Count; k++)
                {
                    object finish = attempt.Finishes[k];
                    Frame f = FrameOfFinish(finish);
                    if (f == null) { unmapped++; continue; }               // 未登记的 Finish：不推断它属于哪一帧
                    if (f.FinishCompleted || f.FinishCancelled || f.Closed) { alreadyTerminal++; continue; }

                    bool inQueue = ContainsRef(q, finish);
                    bool isExec = ReferenceEquals(finish, executing);

                    if (isExec)
                    {
                        // 正在执行的 Finish：即使队列已被 Clear 也不取消，等它自己的 Execute 完成后的 CommandFinished。
                        keepRunning++;
                        if (!f.CleanupKeepLogged)
                        {
                            f.CleanupKeepLogged = true;
                            Emit("finish_keep_running", f.Id, f.Parent,
                                "card=" + f.CardName + " enc=" + f.Encounter + " reason=" + reason +
                                " inQueue=" + (inQueue ? "1" : "0") + " executing=1 finishObj=" + ObjId(finish));
                        }
                        continue;
                    }

                    if (!inQueue)
                    {
                        // 后置确认：原方法执行完之后，该 Finish 已不在 CommandQueue，且不是当前执行命令 → 它确实被丢弃。
                        f.FinishCancelled = true;
                        Emit("finish_cancelled", f.Id, f.Parent,
                            "card=" + f.CardName + " enc=" + f.Encounter + " source=" + f.Source + " reason=" + reason +
                            " dur=" + (CoopClock.Seconds - f.Start).ToString("0.000") +
                            " hpOps=" + f.HpOps + " confirmed=1 inQueue=0 executing=0" + (f.FinishRunning ? " wasRunning=1" : "") +
                            " finishObj=" + ObjId(finish));
                        CloseFrame(f, "finish_cancelled");
                        cancelled++;
                    }
                    else
                    {
                        // 清队返回后它居然还在队列里 → 不能当作已丢弃；保持 Pending。
                        stillQueued++;
                        Emit("finish_cleanup_unconfirmed", f.Id, f.Parent,
                            "card=" + f.CardName + " enc=" + f.Encounter + " reason=" + reason +
                            " inQueue=1 executing=0 finishObj=" + ObjId(finish) + " (保持原状态)");
                    }
                }

                Emit(stillQueued == 0 ? "cleanup_confirmed" : "cleanup_unconfirmed", CurrentId, CurrentParent,
                    "reason=" + reason + " observed=" + attempt.Finishes.Count + " cancelled=" + cancelled +
                    " keepRunning=" + keepRunning + " stillQueued=" + stillQueued + " alreadyTerminal=" + alreadyTerminal +
                    " unmapped=" + unmapped + " queueLenAfter=" + (q != null ? q.Count : -1) +
                    " executingIsFinish=" + (IsFinishType(executing) ? "1" : "0") + " enc=" + _encounterLabel +
                    " openFrames=" + _open.Count);

                if (stillQueued == 0)
                {
                    // CleanupConfirmed 是后置事实：原清队方法已经跑完，所有它登记的 Finish 要么已终态、要么被确认丢弃。
                    _encounterCleanupConfirmed = true;
                }

                // r37：清队同样是被丢弃命令的终态（队列已无且非执行中 → cleanup_dropped）；正在执行的命令保持。
                OnCleanupScopes(__instance);
            }
            catch (Exception ex) { Emit("cleanup_error", CurrentId, CurrentParent, "phase=postfix " + ex.Message); }
        }

        private static string ReasonOf(MethodBase m)
        {
            var n = m != null ? m.Name : "";
            if (string.Equals(n, "BattleOverResolveAndCleanAllCommand", StringComparison.Ordinal)) return "battle_over_cleanup";
            if (string.Equals(n, "GameOverAndCleanAllCommand", StringComparison.Ordinal)) return "gameover_cleanup";
            return n ?? "cleanup";
        }

        private static bool ContainsRef(IList list, object item)
        {
            if (list == null || item == null) return false;
            for (int i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], item)) return true;
            return false;
        }

        private static object LastQueuedFinish()
        {
            try
            {
                var pchT = StaticReferences.PlayerCommandHandlerType;
                if (pchT == null) return null;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                object handler = pchT.GetField("Instance", AnyStatic)?.GetValue(null)
                                 ?? pchT.GetProperty("Instance", AnyStatic)?.GetValue(null, null);
                if (handler == null) return null;
                var q = pchT.GetField("CommandQueue", Any)?.GetValue(handler) as IList;
                if (q == null) return null;
                for (int i = q.Count - 1; i >= 0; i--)
                    if (IsFinishType(q[i])) return q[i];
            }
            catch { }
            return null;
        }

        private static string ObjId(object o)
        {
            try { return o == null ? "null" : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o).ToString("x8"); }
            catch { return "?"; }
        }

        // ── 帧关闭 ──────────────────────────────────────────────

        private static void CloseFrame(Frame f, string terminal)
        {
            if (f == null || f.Closed) return;
            f.Closed = true;
            f.Terminal = terminal;
            f.ClosedAt = CoopClock.Seconds;
            _open.Remove(f);

            int under = 0;
            for (int i = 0; i < _writers.Count; i++)
            {
                var w = _writers[i];
                if (w.FrameId != f.Id) continue;
                under++;
                Emit("frame_closed_with_active_writer", f.Id, f.Parent,
                    "w=" + w.Id + " source=" + w.Source + " writerAge=" + (CoopClock.Seconds - w.OpenedAt).ToString("0.000") +
                    " (该 writer 开在此帧名下，帧关闭时尚未结束)");
            }

            if (_closed.Count >= ClosedHistoryMax) _closed.RemoveAt(0);
            _closed.Add(f);
            _lastClosedFrameId = f.Id;
            _lastClosedAt = f.ClosedAt;

            Emit("frame_closed", f.Id, f.Parent,
                "terminal=" + terminal + " card=" + f.CardName + " enc=" + f.Encounter + " source=" + f.Source +
                " dur=" + (f.ClosedAt - f.Start).ToString("0.000") +
                " hpEvents=" + f.HpEvents + " hpSet=" + f.HpSet + " hpDelta=" + f.HpDelta + " hpApply=" + f.HpApply +
                " controlSends=" + f.ControlSends + " frameWritersOpen=" + under +
                " activeWriters=" + _writers.Count + " pendingSend=" + _hpPendingSend + " pendingApply=" + _hpPendingApply +
                " hpAfterCloseSoFar=" + _hpAfterClose + " openFrames=" + _open.Count +
                " encounterEnded=" + (_encounterEnded ? "1" : "0") + " cleanupConfirmed=" + (_encounterCleanupConfirmed ? "1" : "0") +
                " scope=" + ScopeTag(f.ScopeId) +
                " scopeClosed=" + (IsScopeClosed(f.ScopeId) ? "1" : "0") + " scopePendingCmds=" + ScopePendingCmds(f.ScopeId) +
                " scopeWriters=" + ScopeActiveWriters(f.ScopeId) + " scopePendingSend=" + ScopePendingHpSend(f.ScopeId));
        }

        // ── Encounter 标签（本地诊断用；不是协议 EncounterId）────────

        private static void EnsureEncounter()
        {
            int node = -1;
            try { node = PresenceSync.LocalNodeIndex(); } catch { }

            bool needNew = !_hasEncounter || node != _lastNode || _encounterEnded || _encounterCleanupConfirmed;
            if (!needNew) return;

            if (_hasEncounter)
            {
                Emit("encounter_end_state", -1, -1,
                    "enc=" + _encounterLabel + " ended=" + (_encounterEnded ? "1" : "0") +
                    " cleanupConfirmed=" + (_encounterCleanupConfirmed ? "1" : "0") +
                    " openFrames=" + _open.Count + " lastNode=" + _lastNode + " nextNode=" + node);
            }

            _encounterGen++;
            _lastNode = node;
            _hasEncounter = true;
            _encounterEnded = false;
            _encounterCleanupConfirmed = false;
            _encounterLabel = (node >= 0 ? node.ToString() : "?") + "#" + _encounterGen;
        }

        // ── HP writer 租约（由 DamageEvents / EnemySync 调用；仅诊断计数）────
        // r37：按唯一 lease ID 配对（Prefix 的返回值交给 Postfix），不再按 source 反查；并记录开租约时的 Scope/执行命令。

        internal static int NoteHpWriterOpen(string source)
        {
            if (!_enabled) return 0;
            try
            {
                Frame f = TopFrame;
                OpScope s = CurrentScopeForHp();
                var w = new WriterLease
                {
                    Id = ++_nextWriter,
                    FrameId = f != null ? f.Id : -1,
                    Parent = f != null ? f.Parent : -1,
                    Source = source ?? "?",
                    OpenedAt = CoopClock.Seconds,
                    Scope = s
                };
                _writers.Add(w);
                if (s != null)
                {
                    s.ActiveWriters++;
                    if (s.Closed)
                        Emit("scope_activity_after_close", -1, -1, "scope=" + ScopeTag(s.Id) + " phase=hp_writer_open w=" + w.Id + " source=" + w.Source);
                }
                Emit("hp_writer_open", f != null ? f.Id : -1, f != null ? f.Parent : -1,
                    "w=" + w.Id + " source=" + w.Source + " frame=" + w.FrameId + " activeWriters=" + _writers.Count +
                    " scope=" + (s != null ? ScopeTag(s.Id) : "unscoped") + (s != null ? " scopeWriters=" + s.ActiveWriters : "") +
                    " exec=" + DescribeCommand(ExecutingCommand(HandlerInstance())));
                return w.Id;
            }
            catch { return 0; }
        }

        internal static void NoteHpWriterClose(int leaseId)
        {
            if (!_enabled || leaseId <= 0) return;
            try
            {
                int idx = -1;
                for (int i = 0; i < _writers.Count; i++)
                    if (_writers[i].Id == leaseId) { idx = i; break; }
                if (idx < 0)
                {
                    Emit("hp_writer_close_unmatched", CurrentId, CurrentParent, "w=" + leaseId + " (没有对应的打开记录)");
                    return;
                }
                var w = _writers[idx];
                _writers.RemoveAt(idx);

                Frame owner = null;
                for (int i = 0; i < _open.Count; i++) if (_open[i].Id == w.FrameId) { owner = _open[i]; break; }
                bool frameStillOpen = w.FrameId < 0 || owner != null;
                OpScope s = w.Scope;
                if (s != null && s.ActiveWriters > 0) s.ActiveWriters--;
                string ev = frameStillOpen ? "hp_writer_close" : "hp_writer_close_after_frame";
                Emit(ev, owner != null ? owner.Id : w.FrameId, owner != null ? owner.Parent : w.Parent,
                    "w=" + w.Id + " source=" + w.Source + " frame=" + w.FrameId +
                    " dur=" + (CoopClock.Seconds - w.OpenedAt).ToString("0.000") +
                    " frameStillOpen=" + (frameStillOpen ? "1" : "0") + " activeWriters=" + _writers.Count +
                    " scope=" + (s != null ? ScopeTag(s.Id) : "unscoped") +
                    (s != null ? " scopeWriters=" + s.ActiveWriters + " scopeClosed=" + (s.Closed ? "1" : "0") : ""));
                if (s != null) TryCloseScope(s, "hp_writer_close");
            }
            catch { }
        }

        // ── HP 事件四阶段（生成 → 发送 → 接收 → 应用）────────────────

        private static int NoteHpProduced(string kind, string detail)
        {
            int he = ++_hpNextEvent;
            _hpProduced++;
            _hpPendingSend++;
            Frame f = TopFrame;
            OpScope s = CurrentScopeForHp();
            if (f != null)
            {
                f.HpOps++;
                if (string.Equals(kind, "set", StringComparison.Ordinal)) f.HpSet++; else f.HpDelta++;
            }
            if (f == null && _lastClosedFrameId >= 0) _hpAfterClose++;

            if (s != null)
            {
                // 归属来自**当前执行命令/当前 Trigger 派发**的 Scope，不来自时间或"最近关闭的帧"。
                s.HpProduced++;
                s.PendingHpSend++;
                _hpEventScope[he] = s;
                if (f == null && _lastClosedFrameId >= 0) s.HpAfterFrameClose++;
                Emit("hp_event_produced", f != null ? f.Id : -1, f != null ? f.Parent : -1,
                    "he=" + he + " kind=" + kind + " " + detail + " frame=" + (f != null ? f.Id : -1) +
                    " scope=" + ScopeTag(s.Id) + " exec=" + DescribeCommand(ExecutingCommand(HandlerInstance())) +
                    " trigDepth=" + _triggerStack.Count +
                    (f == null && _lastClosedFrameId >= 0
                        ? " afterFrameClose=1 lastClosedFrame=" + _lastClosedFrameId + " frameCloseAge=" + (CoopClock.Seconds - _lastClosedAt).ToString("0.000")
                        : "") +
                    " scopePendingSend=" + s.PendingHpSend + " globalPendingSend=" + _hpPendingSend + " enc=" + s.Encounter);
                if (s.Closed)
                    Emit("scope_activity_after_close", -1, -1, "scope=" + ScopeTag(s.Id) + " phase=hp_produced he=" + he + " kind=" + kind);
            }
            else
            {
                // 没有可证明的因果上下文：标 unscoped_shared_write，绝不按时间归到上一张牌。
                Emit("unscoped_shared_write", f != null ? f.Id : -1, f != null ? f.Parent : -1,
                    "he=" + he + " kind=" + kind + " " + detail + " frame=" + (f != null ? f.Id : -1) +
                    " exec=" + DescribeCommand(ExecutingCommand(HandlerInstance())) + " trigDepth=" + _triggerStack.Count +
                    (_lastClosedFrameId >= 0 ? " lastClosedFrame=" + _lastClosedFrameId + " (仅记录，不据此归属)" : "") +
                    " globalPendingSend=" + _hpPendingSend + " note=no_executing_registered_command_and_no_trigger_dispatch" +
                    " stack=" + StackHint());
            }
            return he;
        }

        // 生成阶段（由 EnemySync.EmitHpSet / DamageEvents 的伤害批发送调用；返回 he 供 NoteHpSent 使用）
        internal static int NoteHpSetSent(int enemyId, int section, int value)
        {
            if (!_enabled) return -1;
            int he = NoteHpProduced("set", "enemy=" + enemyId + " section=" + section + " value=" + value);
            Frame f = TopFrame;
            Emit("hp_set_sent", f != null ? f.Id : -1, f != null ? f.Parent : -1,
                "he=" + he + " enemy=" + enemyId + " section=" + section + " value=" + value + (f != null ? "" : " frame=-1"));
            return he;
        }

        internal static int NoteHpDeltaBatch(int enemyId, int[] sections, int[] deltas, string cause)
        {
            if (!_enabled || sections == null || deltas == null) return -1;
            var sb = new StringBuilder();
            int n = Math.Min(sections.Length, deltas.Length);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(';');
                sb.Append(sections[i]).Append(':').Append(deltas[i]);
            }
            int he = NoteHpProduced("deltaBatch", "enemy=" + enemyId + " deltas=" + sb + " cause=" + (cause ?? ""));
            Frame f = TopFrame;
            Emit("hp_delta_batch_sent", f != null ? f.Id : -1, f != null ? f.Parent : -1,
                "he=" + he + " enemy=" + enemyId + " deltas=" + sb + " cause=" + (cause ?? "") + (f != null ? "" : " frame=-1"));
            return he;
        }

        // 发送阶段：Sync.Send 的返回结果（true=已本地生效并广播，false=没发出去）。
        internal static void NoteHpSent(int he, bool ok)
        {
            if (!_enabled || he <= 0) return;
            OpScope scoped;
            _hpEventScope.TryGetValue(he, out scoped);
            _hpEventScope.Remove(he);
            if (ok)
            {
                _hpSent++;
                if (_hpPendingSend > 0) _hpPendingSend--;
                if (scoped != null) { scoped.HpSent++; if (scoped.PendingHpSend > 0) scoped.PendingHpSend--; }
                Emit("hp_event_sent", CurrentId, CurrentParent, "he=" + he + " ok=1 pendingSend=" + _hpPendingSend + " sentTotal=" + _hpSent +
                    (scoped != null ? " scope=" + ScopeTag(scoped.Id) + " scopePendingSend=" + scoped.PendingHpSend : ""));
                if (scoped != null) TryCloseScope(scoped, "hp_sent");
            }
            else
            {
                _hpSendFailed++;
                if (scoped != null) scoped.HpSendFailed++;
                Emit("hp_send_failed", CurrentId, CurrentParent, "he=" + he + " ok=0 pendingSend=" + _hpPendingSend + " failedTotal=" + _hpSendFailed +
                    (scoped != null ? " scope=" + ScopeTag(scoped.Id) + " scopePendingSend=" + scoped.PendingHpSend : ""));
            }
        }

        // 接收阶段：GameActionExecutor 收到动作（本地回声也走这里，回声单独标 echo=1，不计入远端统计）。
        internal static void NoteHpReceived(string kind, int fromPeer, int enemyId, int count)
        {
            if (!_enabled) return;
            if (fromPeer == DiceCoopPlugin.LocalPeerIndex)
            {
                Emit("hp_echo_received", CurrentId, CurrentParent, "kind=" + kind + " enemy=" + enemyId);
                return;
            }
            _hpReceived++;
            _hpPendingApply++;
            Emit("hp_event_received", CurrentId, CurrentParent,
                "kind=" + kind + " from=" + fromPeer + " enemy=" + enemyId + " n=" + count +
                " pendingApply=" + _hpPendingApply + " receivedTotal=" + _hpReceived + " openFrames=" + _open.Count);
        }

        // 应用阶段结束：Apply* 的 ExecuteOutcome（Applied / Discarded / Failed）。
        internal static void NoteHpApplyResult(string kind, int fromPeer, int enemyId, ExecuteOutcome outcome, int count)
        {
            if (!_enabled) return;
            if (fromPeer == DiceCoopPlugin.LocalPeerIndex)
            {
                Emit("hp_echo_result", CurrentId, CurrentParent, "kind=" + kind + " outcome=" + outcome);
                return;
            }
            if (outcome == ExecuteOutcome.Applied)
            {
                _hpApplied++;
                if (_hpPendingApply > 0) _hpPendingApply--;
            }
            else _hpRejected++;
            Frame f = TopFrame;
            if (f != null && outcome == ExecuteOutcome.Applied) f.HpApply++;
            Emit("hp_event_applied", CurrentId, CurrentParent,
                "kind=" + kind + " from=" + fromPeer + " enemy=" + enemyId + " n=" + count + " outcome=" + outcome +
                " pendingApply=" + _hpPendingApply + " appliedTotal=" + _hpApplied + " rejectedTotal=" + _hpRejected +
                " openFrames=" + _open.Count);
        }

        // 应用开始（ApplyHpSet / ApplyHpDeltaBatchArray 内部、回声过滤之后）；只记录，不改变行为。
        internal static void NoteHpApply(string kind, int fromPeer, int enemyId, int count)
        {
            if (!_enabled) return;
            Emit("hp_apply_begin", CurrentId, CurrentParent,
                "kind=" + kind + " from=" + fromPeer + " enemy=" + enemyId + " n=" + count + " openFrames=" + _open.Count);
        }

        // ── 由同步/请求代码调用的记录点（保持 r35 语义）────────────

        internal static void NoteRequest(string what, CommandPlayAction action, bool host)
        {
            if (!_enabled || action == null) return;
            Emit("request_" + what, CurrentId, CurrentParent,
                "req=" + action.ReqId + " cardId=" + action.CardId + " hand=" + action.HandIndex + " host=" + (host ? "1" : "0"));
        }

        internal static void NoteControlSend(object action)
        {
            if (!_enabled || action == null) return;
            Frame f = TopFrame;
            if (f == null) return;
            f.ControlSends++;
            Emit("control_send_in_resolve", f.Id, f.Parent, "type=" + action.GetType().Name);
        }

        internal static void NoteHostSnapshot(EnemyStateAction act)
        {
            if (!_enabled || act == null) return;
            Emit("host_snapshot_send", CurrentId, CurrentParent,
                "len=" + (act.Text == null ? 0 : act.Text.Length) + " inResolve=" + (_open.Count > 0 ? "1" : "0"));
        }
    }
}
