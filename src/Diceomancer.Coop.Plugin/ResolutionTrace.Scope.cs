using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// r37：ResolutionTrace 的 OperationScope（外层操作作用域）影子追踪。
    ///
    /// 背景（r36 实测）：Finish 终态只代表一张牌的 Finish 生命周期结束；一次出牌引起的
    /// `CommandTriggeredRelic` 等后续命令仍会产生共享 HP 事件。所以事务边界必须从
    /// ResolveFrame 迁移到 OperationScope。
    ///
    /// 本文件只做**影子追踪**：不改同步、不申请 Ticket、不做正式 ResolutionGroup。
    /// 因果归属全部来自对象身份与调用上下文，**从不按时间或"最近关闭的帧"猜归属**：
    ///   - 命令入队（PlayerCommandHandler.AddCommand / InsertCommand 的 Postfix）——
    ///     记录命令对象、当前 `_executingCommand`、当前 Trigger 派发、继承的 ScopeId；
    ///     `CommandCastCard` 是唯一由玩家输入入口（CardManager.TryToUseCard，要求 !GetIsCommandBusy()）
    ///     创建的命令，因此总是开启新 Scope；其余命令在有 Trigger 派发/执行中命令时继承其 Scope，否则也开启新 Scope。
    ///   - Trigger 派发（TriggerManager.AddTrigger 的 Prefix/Postfix）——
    ///     实测 `AddTrigger` 是**同步派发**（CallTriggerEvent 立即调用注册回调），TriggerManager 里没有队列。
    ///     回调里构造的命令（RelicEffect.TriggerThisRelicEffect → new CommandTriggeredRelic → InsertCommand）
    ///     因此继承该 Trigger 的 Scope 并把 Trigger 记为父节点。`PendingTriggers` 表示正在派发中的回调数；
    ///     "稍后才产生的工作"在本引擎里只可能来自异步命令（Execute 未完成时 PendingCommands>0）或
    ///     非命令上下文的异步回调（它会成为新的根/或 unscoped，不会被猜给上一张牌）。
    ///   - 命令终态（CommandFinished，按 r36 的命令身份）—— 完成/跳过/清队丢弃时递减 PendingCommands。
    ///   - HP writer 开/关（DamageEvents / EnemySync）—— 租约按唯一 lease ID 配对，并记录所属 Scope。
    ///   - HP 事件生成/发送 —— 归属到当前执行命令/当前 Trigger 派发的 Scope；找不到上下文就记 `unscoped_shared_write`。
    ///
    /// 影子 CloseReady（只用于诊断判断，不是协议）：
    ///   RootCompleted && PendingCommands==0 && PendingTriggers==0 && ActiveWriters==0 && PendingHpSend==0
    /// 条件第一次全部成立时记 `scope_close_ready` 并把 Scope 冻结；之后若再有同 Scope 的入队/Trigger/writer/HP 生成，
    /// 记 `scope_activity_after_close`（说明有未被前驱覆盖的因果路径，需要继续补挂点），不会重新打开。
    /// </summary>
    internal static partial class ResolutionTrace
    {
        private sealed class OpScope
        {
            public int Id;
            public string RootKind = "?";        // command | trigger
            public string RootType = "?";
            public string RootDetail = "";
            public object RootObj;
            public double StartedAt;
            public string Encounter = "?";
            public bool RootCompleted, Closed;
            public string CloseReason = "-";
            public double ClosedAt;
            public int PendingCommands, PendingTriggers, ActiveWriters, PendingHpSend;
            public int CommandsTotal, CommandsCompleted, CommandsCancelled, TriggersTotal;
            public int HpProduced, HpSent, HpSendFailed, HpAfterFrameClose;
            public string CloseBlockedReason = "";
            public readonly HashSet<object> Live = new HashSet<object>(new RefEq());
        }

        private sealed class CmdReg
        {
            public object Cmd;
            public string Type = "?";
            public OpScope Scope;
            public string ParentKind = "?";
            public int ParentTriggerId = -1;
            public string ParentCmdType = "-";
            public string Via = "?";
            public double EnqueuedAt;
            public bool Terminal;
            public string TerminalReason = "";
        }

        private sealed class TrigRec
        {
            public int Id;
            public string Name = "?";
            public OpScope Scope;
            public string ParentKind = "?";
            public int ParentTriggerId = -1;
            public string ExecType = "-";
            public double StartedAt;
            public int CmdsServed;
            public bool Root;
        }

        private static int _nextScopeId, _nextTriggerId;
        private static readonly List<OpScope> _liveScopes = new List<OpScope>();
        private static readonly List<OpScope> _closedScopes = new List<OpScope>();
        private const int ClosedScopeHistoryMax = 64;
        private static readonly Dictionary<object, CmdReg> _cmdRegs = new Dictionary<object, CmdReg>(new RefEq());
        private static readonly Dictionary<object, TrigRec> _triggerRegs = new Dictionary<object, TrigRec>(new RefEq());
        private static readonly List<TrigRec> _triggerStack = new List<TrigRec>();
        private static readonly Dictionary<int, OpScope> _hpEventScope = new Dictionary<int, OpScope>();

        // ── 上下文读取（反射只用于读游戏字段；不改任何游戏状态）──────────

        private static object HandlerInstance()
        {
            try
            {
                var pchT = StaticReferences.PlayerCommandHandlerType;
                if (pchT == null) return null;
                const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                return pchT.GetField("Instance", AnyStatic)?.GetValue(null)
                       ?? pchT.GetProperty("Instance", AnyStatic)?.GetValue(null, null);
            }
            catch { return null; }
        }

        private static object ExecutingCommand(object handler)
        {
            try
            {
                return handler == null ? null
                    : handler.GetType().GetField("_executingCommand", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(handler);
            }
            catch { return null; }
        }

        private static IList CommandQueueOf(object handler)
        {
            try
            {
                return handler == null ? null
                    : handler.GetType().GetField("CommandQueue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(handler) as IList;
            }
            catch { return null; }
        }

        private static string DescribeCommand(object cmd)
        {
            if (cmd == null) return "-";
            try
            {
                var t = cmd.GetType();
                string n = t.Name;
                string card = null;
                if (n == "CommandCastCard" || n == "CommandResolveCard" || n == "CommandCardFinish")
                {
                    var f = t.GetField("_card", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null) card = NameOf(f.GetValue(cmd));
                }
                return string.IsNullOrEmpty(card) || card == "?" ? n : n + "(" + card + ")";
            }
            catch { return cmd.GetType().Name; }
        }

        private static string DescribeTrigger(object trig)
        {
            try
            {
                if (trig == null) return "";
                var f = trig.GetType().GetField("Card", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var card = f != null ? f.GetValue(trig) : null;
                var cn = card != null ? NameOf(card) : null;
                return string.IsNullOrEmpty(cn) || cn == "?" ? "" : "card=" + cn;
            }
            catch { return ""; }
        }

        private static string ScopeTag(int scopeId)
        {
            return scopeId < 0 ? "-" : "#S" + scopeId;
        }

        /// <summary>只给 unscoped_shared_write 用的短调用栈提示（帮助判断是谁在命令/Trigger 之外写了共享 HP）。仅诊断。</summary>
        private static string StackHint()
        {
            try
            {
                var st = new System.Diagnostics.StackTrace(false);
                var sb = new System.Text.StringBuilder();
                int n = 0;
                for (int i = 0; i < st.FrameCount && n < 6; i++)
                {
                    var m = st.GetFrame(i)?.GetMethod();
                    if (m == null) continue;
                    var tn = m.DeclaringType != null ? m.DeclaringType.Name : "?";
                    if (tn.StartsWith("ResolutionTrace", StringComparison.Ordinal) || tn == "EnemySync" || tn == "Sync"
                        || tn == "GameActionExecutor" || tn == "EnemyHpSetSync" || tn == "DamageEvents") continue;
                    if (sb.Length > 0) sb.Append("<-");
                    sb.Append(tn).Append('.').Append(m.Name);
                    n++;
                }
                return sb.ToString();
            }
            catch { return "?"; }
        }

        /// <summary>该命令入队时登记的 Scope（没有登记返回 -1；绝不按类型猜测）。</summary>
        private static int ScopeIdOfCommand(object cmd)
        {
            CmdReg r;
            if (cmd != null && _cmdRegs.TryGetValue(cmd, out r) && r != null && r.Scope != null) return r.Scope.Id;
            return -1;
        }

        private static int ScopePendingCmds(int scopeId)
        {
            var s = FindScope(scopeId);
            return s == null ? -1 : s.PendingCommands;
        }

        private static int ScopeActiveWriters(int scopeId)
        {
            var s = FindScope(scopeId);
            return s == null ? -1 : s.ActiveWriters;
        }

        private static int ScopePendingHpSend(int scopeId)
        {
            var s = FindScope(scopeId);
            return s == null ? -1 : s.PendingHpSend;
        }

        private static bool IsScopeClosed(int scopeId)
        {
            var s = FindScope(scopeId);
            return s != null && s.Closed;
        }

        private static OpScope FindScope(int scopeId)
        {
            if (scopeId < 0) return null;
            for (int i = 0; i < _liveScopes.Count; i++) if (_liveScopes[i].Id == scopeId) return _liveScopes[i];
            for (int i = 0; i < _closedScopes.Count; i++) if (_closedScopes[i].Id == scopeId) return _closedScopes[i];
            return null;
        }

        /// <summary>
        /// HP 事件/writer 的因果上下文：优先当前 Trigger 派发（回调内最具体的因果父），
        /// 否则当前正在执行的命令所登记的 Scope。没有已登记上下文就返回 null（→ unscoped_shared_write）。
        /// </summary>
        private static OpScope CurrentScopeForHp()
        {
            for (int i = _triggerStack.Count - 1; i >= 0; i--)
            {
                var t = _triggerStack[i];
                if (t != null && t.Scope != null) return t.Scope;
            }
            try
            {
                var exec = ExecutingCommand(HandlerInstance());
                if (exec != null)
                {
                    CmdReg r;
                    if (_cmdRegs.TryGetValue(exec, out r) && r != null && r.Scope != null) return r.Scope;
                }
            }
            catch { }
            return null;
        }

        // ── Scope 生命周期（影子；不改变游戏行为）──────────────────────

        private static OpScope NewScope(string rootKind, string rootType, object rootObj, string why)
        {
            var s = new OpScope
            {
                Id = ++_nextScopeId,
                RootKind = rootKind,
                RootType = rootType,
                RootDetail = rootKind == "command" ? DescribeCommand(rootObj) : (rootType ?? "?"),
                RootObj = rootObj,
                StartedAt = CoopClock.Seconds,
                Encounter = _encounterLabel
            };
            _liveScopes.Add(s);
            Emit("scope_begin", -1, -1,
                "scope=" + ScopeTag(s.Id) + " rootKind=" + s.RootKind + " root=" + s.RootType + " rootDetail=" + s.RootDetail +
                " why=" + why + " enc=" + s.Encounter + " openScopes=" + _liveScopes.Count);
            return s;
        }

        /// <summary>影子 CloseReady：RootCompleted && PendingCommands==0 && PendingTriggers==0 && ActiveWriters==0 && PendingHpSend==0。</summary>
        private static void TryCloseScope(OpScope s, string why)
        {
            if (s == null || s.Closed) return;

            bool baseReady = s.RootCompleted && s.PendingCommands <= 0 && s.PendingTriggers <= 0 && s.ActiveWriters <= 0;
            if (!baseReady) return;

            if (s.PendingHpSend > 0)
            {
                // 本地已生成但 Sync.Send 尚未返回/发送失败 → 不能关；只记录一次，不按时间放行。
                string key = "pendingHpSend=" + s.PendingHpSend;
                if (s.CloseBlockedReason != key)
                {
                    s.CloseBlockedReason = key;
                    Emit("scope_close_blocked", -1, -1,
                        "scope=" + ScopeTag(s.Id) + " root=" + s.RootType + " reason=pendingHpSend pendingHpSend=" + s.PendingHpSend +
                        " why=" + why + " (不等固定时间；等 hp_event_sent)");
                }
                return;
            }

            s.Closed = true;
            s.ClosedAt = CoopClock.Seconds;
            s.CloseReason = why;
            _liveScopes.Remove(s);
            if (_closedScopes.Count >= ClosedScopeHistoryMax) _closedScopes.RemoveAt(0);
            _closedScopes.Add(s);
            Emit("scope_close_ready", -1, -1,
                "scope=" + ScopeTag(s.Id) + " rootKind=" + s.RootKind + " root=" + s.RootType + " rootDetail=" + s.RootDetail +
                " dur=" + (s.ClosedAt - s.StartedAt).ToString("0.000") +
                " RootOperationCompleted=1 PendingCausalCommands=0 PendingTriggerWork=0 ActiveHpWriters=0 PendingHpSend=0" +
                " cmds=" + s.CommandsTotal + " cmdsCompleted=" + s.CommandsCompleted + " cmdsCancelled=" + s.CommandsCancelled +
                " triggers=" + s.TriggersTotal + " hpProduced=" + s.HpProduced + " hpSent=" + s.HpSent +
                " hpAfterFrameClose=" + s.HpAfterFrameClose + " hpSendFailed=" + s.HpSendFailed +
                " enc=" + s.Encounter + " why=" + why + " liveScopes=" + _liveScopes.Count);
        }

        // ── 挂点：命令入队 Postfix ────────────────────────────────────

        private static void EnqueuePostfix(object __instance, object[] __args, MethodBase __originalMethod)
        {
            if (!_enabled || __args == null || __args.Length == 0) return;
            try
            {
                object cmd = __args[0];
                if (cmd == null) return;
                string via = __originalMethod != null ? __originalMethod.Name : "?";
                string type = cmd.GetType().Name;
                IList q = CommandQueueOf(__instance);
                if (q == null || !ContainsRef(q, cmd))
                {
                    // AddCommand/InsertCommand 在 isStopReceiveNewCommand 时会拒绝入队：没有进入队列就不算这条命令存在。
                    Emit("cmd_enqueue_rejected", -1, -1, "type=" + type + " via=" + via + " (未进入 CommandQueue)");
                    return;
                }

                CmdReg existing;
                if (_cmdRegs.TryGetValue(cmd, out existing))
                {
                    if (existing != null && !existing.Terminal)
                    {
                        Emit("cmd_enqueue_duplicate", -1, -1, "type=" + type + " via=" + via + " scope=" + ScopeTag(existing.Scope != null ? existing.Scope.Id : -1) + " (已登记且未终态)");
                        return;
                    }
                }

                object exec = ExecutingCommand(__instance);
                TrigRec top = _triggerStack.Count > 0 ? _triggerStack[_triggerStack.Count - 1] : null;
                CmdReg parentReg = null;
                if (exec != null) _cmdRegs.TryGetValue(exec, out parentReg);

                // CommandCastCard 的唯一创建点是 CardManager.TryToUseCard（玩家输入，且要求 !GetIsCommandBusy()）→ 新外层操作。
                bool forceRoot = string.Equals(type, "CommandCastCard", StringComparison.Ordinal);
                OpScope scope;
                string parentKind;
                int parentTrigger = -1;
                string parentType = "-";

                if (!forceRoot && top != null && top.Scope != null)
                {
                    scope = top.Scope;
                    parentKind = "trigger";
                    parentTrigger = top.Id;
                    top.CmdsServed++;
                }
                else if (!forceRoot && parentReg != null && parentReg.Scope != null)
                {
                    scope = parentReg.Scope;
                    parentKind = "command";
                    parentType = parentReg.Type;
                }
                else
                {
                    string why = forceRoot
                        ? (parentReg != null ? "CommandCastCard_root_while_exec=" + parentReg.Type : "CommandCastCard_root_idle")
                        : (exec != null ? "idle_root_while_exec_unregistered=" + exec.GetType().Name : "idle_root");
                    scope = NewScope("command", type, cmd, why);
                    parentKind = "root";
                }

                var reg = new CmdReg
                {
                    Cmd = cmd,
                    Type = type,
                    Scope = scope,
                    ParentKind = parentKind,
                    ParentTriggerId = parentTrigger,
                    ParentCmdType = parentType,
                    Via = via,
                    EnqueuedAt = CoopClock.Seconds
                };
                _cmdRegs[cmd] = reg;
                scope.PendingCommands++;
                scope.CommandsTotal++;
                scope.Live.Add(cmd);

                if (scope.Closed)
                    Emit("scope_activity_after_close", -1, -1, "scope=" + ScopeTag(scope.Id) + " phase=cmd_enqueue type=" + type + " via=" + via + " (Scope 已冻结，不计入)");

                Emit("cmd_enqueue", -1, -1,
                    "type=" + type + " via=" + via + " scope=" + ScopeTag(scope.Id) + " parent=" + parentKind +
                    (parentTrigger >= 0 ? "#T" + parentTrigger : "") + (parentType != "-" ? "(" + parentType + ")" : "") +
                    " exec=" + DescribeCommand(exec) + " detail=" + DescribeCommand(cmd) +
                    " queueDepth=" + q.Count + " scopePendingCmds=" + scope.PendingCommands + " scopeCmds=" + scope.CommandsTotal +
                    " trigDepth=" + _triggerStack.Count + " enc=" + scope.Encounter);
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=enqueue " + ex.Message); }
        }

        // ── 挂点：Trigger 派发（前缀/后缀由 ResolutionTrace.TriggerPrefix/TriggerPostfix 调用）──

        private static void OnTriggerBegin(object trig, string name)
        {
            if (!_enabled || trig == null) return;
            try
            {
                object exec = ExecutingCommand(HandlerInstance());
                CmdReg execReg = null;
                if (exec != null) _cmdRegs.TryGetValue(exec, out execReg);
                TrigRec top = _triggerStack.Count > 0 ? _triggerStack[_triggerStack.Count - 1] : null;

                OpScope scope;
                string parentKind;
                int parentTrigger = -1;
                bool isRoot = false;
                if (top != null && top.Scope != null)
                {
                    scope = top.Scope;
                    parentKind = "trigger";
                    parentTrigger = top.Id;
                }
                else if (execReg != null && execReg.Scope != null)
                {
                    scope = execReg.Scope;
                    parentKind = "command";
                }
                else
                {
                    // 没有任何正在执行的已登记命令 / Trigger 派发 → 这次 Trigger 自己是一个新的根操作
                    // （如回合开始、敌方行动、主动使用遗物的 "RelicActive" 等外部事件）。
                    scope = NewScope("trigger", name, trig, exec != null ? "trigger_root_while_exec_unregistered=" + exec.GetType().Name : "trigger_root_idle");
                    parentKind = "root";
                    isRoot = true;
                }

                var rec = new TrigRec
                {
                    Id = ++_nextTriggerId,
                    Name = name,
                    Scope = scope,
                    ParentKind = parentKind,
                    ParentTriggerId = parentTrigger,
                    ExecType = DescribeCommand(exec),
                    StartedAt = CoopClock.Seconds,
                    Root = isRoot
                };
                _triggerStack.Add(rec);
                _triggerRegs[trig] = rec;
                scope.PendingTriggers++;
                scope.TriggersTotal++;

                if (scope.Closed)
                    Emit("scope_activity_after_close", -1, -1, "scope=" + ScopeTag(scope.Id) + " phase=trigger_begin name=" + name + " (Scope 已冻结，不计入)");

                Emit("trigger_begin", -1, -1,
                    "trig=#T" + rec.Id + " name=" + name + " scope=" + ScopeTag(scope.Id) + " parent=" + parentKind +
                    (parentTrigger >= 0 ? "#T" + parentTrigger : "") + " exec=" + rec.ExecType + " root=" + (isRoot ? "1" : "0") +
                    " depth=" + _triggerStack.Count + " " + DescribeTrigger(trig) +
                    " scopePendingTrig=" + scope.PendingTriggers + " scopePendingCmds=" + scope.PendingCommands +
                    " note=TriggerManager.AddTrigger同步派发");
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=trigger_begin " + ex.Message); }
        }

        private static void OnTriggerEnd(object trig)
        {
            if (!_enabled) return;
            try
            {
                if (_triggerStack.Count == 0)
                {
                    Emit("trigger_end_unmatched", -1, -1, "note=AddTrigger Postfix 没有对应的 Prefix 记录");
                    return;
                }
                TrigRec rec = _triggerStack[_triggerStack.Count - 1];
                _triggerStack.RemoveAt(_triggerStack.Count - 1);
                OpScope scope = rec.Scope;
                if (scope != null)
                {
                    if (scope.PendingTriggers > 0) scope.PendingTriggers--;
                    if (rec.Root) scope.RootCompleted = true;   // 根 Trigger 的派发本身完成；后代命令仍由 PendingCommands 拦住
                    Emit("trigger_end", -1, -1,
                        "trig=#T" + rec.Id + " name=" + rec.Name + " scope=" + ScopeTag(scope.Id) + " parent=" + rec.ParentKind +
                        (rec.ParentTriggerId >= 0 ? "#T" + rec.ParentTriggerId : "") +
                        " cmdsServed=" + rec.CmdsServed + " dur=" + (CoopClock.Seconds - rec.StartedAt).ToString("0.000") +
                        " root=" + (rec.Root ? "1" : "0") + " scopePendingTrig=" + scope.PendingTriggers +
                        " scopePendingCmds=" + scope.PendingCommands + " scopeRootCompleted=" + (scope.RootCompleted ? "1" : "0"));
                    TryCloseScope(scope, "trigger_end");
                }
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=trigger_end " + ex.Message); }
        }

        // ── 命令终态（由 CommandFinishedPostfix 调用）──────────────────

        private static void OnCommandTerminal(object cmd, string reason)
        {
            if (!_enabled || cmd == null) return;
            try
            {
                CmdReg reg;
                if (!_cmdRegs.TryGetValue(cmd, out reg) || reg == null)
                {
                    Emit("cmd_terminal_unregistered", -1, -1, "type=" + cmd.GetType().Name + " reason=" + reason + " (没有入队登记)");
                    return;
                }
                if (reg.Terminal)
                {
                    Emit("cmd_terminal_duplicate", -1, -1, "type=" + reg.Type + " scope=" + ScopeTag(reg.Scope != null ? reg.Scope.Id : -1) + " reason=" + reason + " prev=" + reg.TerminalReason);
                    return;
                }
                reg.Terminal = true;
                reg.TerminalReason = reason;
                OpScope s = reg.Scope;
                if (s == null)
                {
                    Emit("cmd_terminal_no_scope", -1, -1, "type=" + reg.Type + " reason=" + reason);
                    return;
                }
                s.Live.Remove(cmd);
                if (s.PendingCommands > 0) s.PendingCommands--;
                if (string.Equals(reason, "completed", StringComparison.Ordinal)) s.CommandsCompleted++; else s.CommandsCancelled++;
                bool wasRoot = ReferenceEquals(s.RootObj, cmd);
                if (wasRoot) s.RootCompleted = true;

                Emit("cmd_terminal", -1, -1,
                    "type=" + reg.Type + " scope=" + ScopeTag(s.Id) + " reason=" + reason + " parent=" + reg.ParentKind +
                    (reg.ParentTriggerId >= 0 ? "#T" + reg.ParentTriggerId : "") + " via=" + reg.Via +
                    " scopePendingCmds=" + s.PendingCommands + " scopeCompleted=" + s.CommandsCompleted + " scopeCancelled=" + s.CommandsCancelled +
                    " scopePendingTrig=" + s.PendingTriggers + " rootTerminal=" + (wasRoot ? "1" : "0") +
                    " rootCompleted=" + (s.RootCompleted ? "1" : "0") + " dur=" + (CoopClock.Seconds - reg.EnqueuedAt).ToString("0.000"));
                TryCloseScope(s, "cmd_terminal:" + reason);
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=cmd_terminal " + ex.Message); }
        }

        /// <summary>
        /// CommandFinished 时没有 Log 身份（Execute 没运行，例如 CheckIsValid=false）：
        /// 用"已不在 CommandQueue 且不是 _executingCommand"反推刚被移除的命令并让它的 Scope 终态。只做队列成员判定，不用时间。
        /// </summary>
        private static void InferRemovedCommands(object handler)
        {
            if (!_enabled) return;
            try
            {
                IList q = CommandQueueOf(handler);
                object exec = ExecutingCommand(handler);
                List<CmdReg> removed = new List<CmdReg>();
                foreach (var kv in _cmdRegs)
                {
                    var r = kv.Value;
                    if (r == null || r.Terminal) continue;
                    if (ReferenceEquals(r.Cmd, exec)) continue;
                    if (q != null && ContainsRef(q, r.Cmd)) continue;
                    removed.Add(r);
                }
                for (int i = 0; i < removed.Count; i++)
                {
                    var r = removed[i];
                    Emit("cmd_terminal_inferred", -1, -1,
                        "type=" + r.Type + " scope=" + ScopeTag(r.Scope != null ? r.Scope.Id : -1) +
                        " reason=CheckIsValid_false_or_removed_by_owner (队列中已不存在且非执行中)");
                    OnCommandTerminal(r.Cmd, "skipped_or_removed");
                }
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=infer_removed " + ex.Message); }
        }

        /// <summary>清队（BattleOver/GameOver）后：队列里被丢弃且非执行中的登记命令 → Scope 终态 cleanup_dropped。</summary>
        private static void OnCleanupScopes(object handler)
        {
            if (!_enabled) return;
            try
            {
                IList q = CommandQueueOf(handler);
                object exec = ExecutingCommand(handler);
                List<CmdReg> dropped = new List<CmdReg>();
                foreach (var kv in _cmdRegs)
                {
                    var r = kv.Value;
                    if (r == null || r.Terminal) continue;
                    if (ReferenceEquals(r.Cmd, exec)) continue;
                    if (q != null && ContainsRef(q, r.Cmd)) continue;
                    dropped.Add(r);
                }
                for (int i = 0; i < dropped.Count; i++)
                {
                    var r = dropped[i];
                    Emit("cmd_terminal_cleanup", -1, -1,
                        "type=" + r.Type + " scope=" + ScopeTag(r.Scope != null ? r.Scope.Id : -1) + " reason=queue_cleared (清队后已不在队列且非执行中)");
                    OnCommandTerminal(r.Cmd, "cleanup_dropped");
                }
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=cleanup_scopes " + ex.Message); }
        }
    }
}
