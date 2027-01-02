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
            /// <summary>r39：三层模型中的"作用域层"标注。Operation=玩家操作；EnemyPhase=敌方意图/行动命令为根的 Scope（暂为标签，生命周期沿用同一诊断条件）。</summary>
            public string Layer = "Operation";
            public object RootObj;
            public double StartedAt;
            public string Encounter = "?";
            public bool RootCompleted, Closed;
            public string CloseReason = "-";
            public double ClosedAt;
            public int PendingCommands, PendingTriggers, ActiveWriters, PendingHpSend;
            /// <summary>r39：仍登记在案的 async void 后代数量（调用开始时登记、完成后释放；&gt;0 时 Scope 不得 close_ready）。</summary>
            public int PendingAsyncVoids;
            public int AsyncVoidsTotal;
            public int CommandsTotal, CommandsCompleted, CommandsCancelled, TriggersTotal;
            /// <summary>r38：明确经 CheckIsValid=false 跳过的命令数。</summary>
            public int SkippedInvalid;
            /// <summary>r38：原因不明的终态（队列里消失但既非明确跳过、也非清队确认）——存在时 Scope 不允许 close_ready。</summary>
            public int UnknownTerminals;
            public int HpProduced, HpSent, HpSendFailed, HpAfterFrameClose;
            public string CloseBlockedReason = "";
            public bool StaleWarned;
            public double LastStaleWarnAt;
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
            /// <summary>r38：Trigger 对象引用 —— OnTriggerEnd 必须核对栈顶就是这个对象，不能盲弹。</summary>
            public object Trigger;
            /// <summary>r38：已收尾（postfix / finalizer 只有一方生效）。</summary>
            public bool Ended;
        }

        // r39：async void 生命周期登记。调用开始时（MoveNext 首段，state == -1）按当时的因果上下文登记所属 Scope；
        // 后续 MoveNext 恢复继续携带同一 Lease；完成（postfix 看到 <>1__state == -2）或异常（finalizer）时释放。
        private sealed class AsyncLease
        {
            public int Id;
            public Type SmType;
            public string SmName = "?";
            public OpScope Scope;            // 可为 null（调用开始时就无因果上下文 → 其恢复期间写 HP 一律 unscoped）
            public double StartedAt;
            public bool Ended;
            public string EndWhy = "-";
            /// <summary>r40：callsite 的实例（owner）与类型，用于重叠实例诊断；MoveNext 无实例身份时仅作记录。</summary>
            public string Owner = "-";
            public string Kind = "asyncVoid";
            public int ChooseSessionId = -1;
            /// <summary>r41：只有 SubmitChangeRNumber 的 Lease 才允许结束 choose-session（其它 async void 即使 session 期间启动也不能结束它）。</summary>
            public bool EndsChooseSession;
            /// <summary>r40：重叠时压栈的占位帧（Scope=null，绝不用于归属）。</summary>
            public bool Ambiguous;
        }

        /// <summary>r40：UniTask 显式因果登记（Damage.DealDamage / Damage.AdjustDamage 调用点）。</summary>
        private sealed class UniLease
        {
            public int Id;
            public string Kind = "?";
            public OpScope Scope;
            public double StartedAt;
            public bool Ended;
            public string EndWhy = "-";
            /// <summary>r40：调用栈里必须出现这个标记（如 "&lt;DealDamage&gt;d__"）才按本 Lease 归属 —— 证明写入确实来自该 UniTask 链。</summary>
            public string MatchToken = "";
            /// <summary>r41：该 UniTask 状态机类型（从方法上取 AsyncStateMachineAttribute），终态按类型 + 欠账收尾。</summary>
            public Type SmType;
            /// <summary>r41：是否已由 AsyncUniTaskMethodBuilder.SetResult/SetException 记过完成欠账（避免重复计）。</summary>
            public bool CompletionSeen;
        }

        /// <summary>r41：UniTask 显式 Lease 的真实终态追踪 —— AsyncUniTaskMethodBuilder(.&lt;T&gt;).SetResult/SetException 前缀。
        /// 完成事件只能按状态机类型识别（类型级挂点、无 __instance）；同类型多 Lease 用欠账模型批量收尾，不猜实例。
        /// r42：欠账逻辑抽到纯类 <see cref="UniTaskLeaseDebtModel"/>（可单元测试）；并新增终态归属诊断计数。</summary>
        private static readonly UniTaskLeaseDebtModel _uniDebtModel = new UniTaskLeaseDebtModel();
        private static readonly Dictionary<Type, int> _uniPeakByType = new Dictionary<Type, int>();
        private static int _uniOverlapEvents, _uniPeakOverall, _uniAmbiguousCompletions;
        /// <summary>r42：SetResult/SetException 到达时最内层状态机不是被跟踪类型（子/无关 UniTask 完成）→ 忽略的次数。</summary>
        private static int _uniTermIgnored;
        /// <summary>r42：其中「r41 的 token 子串搜索会误命中存活 Damage Lease」的次数（父 Damage 帧仍在栈上）——即被本轮修掉的误归属风险。</summary>
        private static int _uniTermHazard;
        /// <summary>r42：栈里找不到状态机帧、退回 token 搜索的次数（极少数；有则说明需要复查）。</summary>
        private static int _uniTermFallback;

        // r39：EncounterBaseline 影子上下文（显式进入；目前只有 EnemySync.ApplyScalePayload —— 难度缩放/开战准备）。
        // 它不是 OperationScope：HP 写入归属 baseline 计数，不计入任何命令/Trigger 的 Scope，也不是 unscoped。
        private sealed class BaselineScope
        {
            public int Id;
            public string Kind = "?";
            public string Detail = "";
            public double StartedAt, EndedAt;
            public bool Ended;
            public string EndWhy = "-";
            public int HpProduced, HpSent, ActiveWriters, PendingHpSend, WritersOpened;
            public OpScope ParentScope;
        }

        private static int _nextScopeId, _nextTriggerId;
        private static readonly List<OpScope> _liveScopes = new List<OpScope>();
        private static readonly List<OpScope> _closedScopes = new List<OpScope>();
        private const int ClosedScopeHistoryMax = 64;
        private static readonly Dictionary<object, CmdReg> _cmdRegs = new Dictionary<object, CmdReg>(new RefEq());
        private static readonly List<TrigRec> _triggerStack = new List<TrigRec>();
        private static readonly Dictionary<int, OpScope> _hpEventScope = new Dictionary<int, OpScope>();
        // r39：async void 状态与 Baseline 状态
        private static int _nextAsyncId, _nextBaselineId;
        private static readonly List<AsyncLease> _asyncStack = new List<AsyncLease>();
        private static readonly Dictionary<Type, List<AsyncLease>> _asyncPendingByType = new Dictionary<Type, List<AsyncLease>>();
        private static readonly List<BaselineScope> _baselineStack = new List<BaselineScope>();
        private static readonly Dictionary<int, BaselineScope> _hpEventBaseline = new Dictionary<int, BaselineScope>();
        private static readonly Dictionary<Type, FieldInfo> _asyncStateFields = new Dictionary<Type, FieldInfo>();
        // r39：原 async void 方法（调用点）→ 它编译出的状态机类型；调用点前缀据此登记 Lease。
        private static readonly Dictionary<MethodBase, Type> _asyncCallsiteToSm = new Dictionary<MethodBase, Type>();
        // r40：async void 同类型重叠诊断（类型 → 当前存活数峰值 / 未决完成额度）
        private static readonly Dictionary<Type, int> _asyncPeakByType = new Dictionary<Type, int>();
        private static readonly Dictionary<Type, int> _asyncAmbiguousCredits = new Dictionary<Type, int>();
        private static int _asyncAmbiguousCount, _asyncOverlapEvents, _asyncPeakOverall;
        // r40：UniTask 显式因果 Lease（Damage.DealDamage / AdjustDamage）
        private static readonly List<UniLease> _uniLeases = new List<UniLease>();
        private static int _nextUniId, _uniLeaseBeginCount, _uniLeaseEndCount, _uniLeaseAmbiguous;
        // r40：SubmitChangeRNumber 的 choose-session 父链
        private static OpScope _chooseSessionScope;
        private static int _chooseSessionId, _nextChooseSessionId;
        private static bool _chooseSessionActive;
        private static string _chooseSessionDetail = "-";
        // r38：已终态命令的身份只保留在有上限的墓碑集合里（用于重复入队/重复终态检测），不再把 CmdReg/Scope 留在 _cmdRegs。
        private const int CmdTombstoneMax = 128;
        private static readonly HashSet<object> _cmdTombstones = new HashSet<object>(new RefEq());
        private static readonly Queue<object> _cmdTombOrder = new Queue<object>();
        // r38：所有 ICommand.CheckIsValid 覆写的 Postfix 记录"刚被检查的命令 + 结果"，用于显式区分 skipped_invalid 与 unknown_removal。
        private static object _lastCheckCommand;
        private static bool _lastCheckResult;
        private static double _lastCheckAt;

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
                for (int i = 0; i < st.FrameCount && n < 10; i++)
                {
                    var m = st.GetFrame(i)?.GetMethod();
                    if (m == null) continue;
                    var dt = m.DeclaringType;
                    string tn = dt != null ? dt.Name : "?";
                    // r39：编译器生成的状态机是嵌套类型（<Method>d__N）；带上声明它的类型名，才能看出是哪个类/命令的续体。
                    if (dt != null && dt.DeclaringType != null && tn.StartsWith("<", StringComparison.Ordinal))
                        tn = dt.DeclaringType.Name + "/" + tn;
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

        /// <summary>
        /// r38：从调用栈提示归类 HP 写入来源（仅诊断，用于区分"命令执行链内部"与"命令 await 期间的外部回调"）。
        ///   remoteControl = 我们自己的远端 Control 应用路径（CoopRuntime.ExecuteControlBody → Apply* → RNumber 写入）；
        ///   subcommand    = PlayerCommandHandler 的 SubCommand 执行循环（属于当前执行命令的结算链）；
        ///   commandExec   = 命令执行循环本身；  unityUpdate = 直接来自 Unity Update/Tick；  other = 其它/未知。
        /// </summary>
        private static string ClassifyOrigin(string hint)
        {
            if (string.IsNullOrEmpty(hint)) return "none";
            if (hint.Contains("CoopRuntime.ExecuteControlBody") || hint.Contains("CoopRuntime.ApplyControlOrdered") || hint.Contains("CoopRuntime.OnRemoteControl")) return "remoteControl";
            if (hint.Contains("<ExecuteNewSubCommand>d__") || hint.Contains(".ResolveSubCommand")) return "subcommand";
            if (hint.Contains("<ExecuteNewCommand>d__")) return "commandExec";
            if (hint.Contains("UnityEngine.") && (hint.Contains("Update") || hint.Contains("Tick"))) return "unityUpdate";
            if (hint.Contains("TriggerManager.")) return "trigger";
            return "other";
        }

        /// <summary>r39：已识别的本地命令执行链 = SubCommand 循环 / ExecuteNewCommand 循环 / 当前执行命令自己的 Execute 状态机续体。
        /// 仅凭 `_executingCommand` 非空不足以归属（other / unityUpdate / none 都不继承）。</summary>
        private static bool IsIdentifiedCommandChain(string origin, string hint, object exec)
        {
            if (string.Equals(origin, "subcommand", StringComparison.Ordinal) || string.Equals(origin, "commandExec", StringComparison.Ordinal)) return true;
            if (exec == null || string.IsNullOrEmpty(hint)) return false;
            try
            {
                string tn = exec.GetType().Name;
                // "<CommandX>/<Execute>d__N.MoveNext" 或 "<CommandX>/<SomeAsync>d__N" 的续体
                return hint.IndexOf(tn + "/<", StringComparison.Ordinal) >= 0;
            }
            catch { return false; }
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
        /// HP 事件/writer 的因果上下文（r38/r39 规则）：
        ///   0. 显式 EncounterBaseline 上下文（ApplyScalePayload 等开战准备）→ baseline（不是 unscoped，也不进任何 OperationScope）；
        ///   1. 先取调用栈分类 origin；origin=remoteControl（CoopRuntime.ExecuteControlBody 等）→ 一律 null（哪怕 Trigger 栈非空）；
        ///   2. 当前 async void 恢复上下文（MoveNext 内）→ 该 async void 启动时登记的 Scope（可为 null → 保持 unscoped）；
        ///   3. 当前 Trigger 同步派发栈顶 → 其 Scope；
        ///   4. 正在执行的已登记命令：只有已识别的本地命令执行链（commandExec / subcommand / 当前命令自己的 Execute 状态机续体）
        ///      才继承其 Scope；other / unityUpdate / none 等未识别来源不继承（返回 null → unscoped_shared_write）。
        /// </summary>
        private static OpScope CurrentScopeForHp(out string origin, out string stackHint, out BaselineScope baseline)
        {
            origin = "none";
            stackHint = "";
            baseline = null;
            if (_baselineStack.Count > 0)
            {
                baseline = _baselineStack[_baselineStack.Count - 1];
                origin = "baseline";
                return null;
            }
            try
            {
                stackHint = StackHint();
                origin = ClassifyOrigin(stackHint);
                // r39：remoteControl 必须在 Trigger / async / 命令归属之前排除（GPT 复审 §2）。
                if (string.Equals(origin, "remoteControl", StringComparison.Ordinal)) return null;
                // 2) async void 恢复上下文
                for (int i = _asyncStack.Count - 1; i >= 0; i--)
                {
                    var a = _asyncStack[i];
                    if (a == null || a.Ended) continue;
                    if (a.Ambiguous) { origin = "asyncVoid(ambiguous)"; return null; }   // r40：重叠歧义占位 → unscoped，不猜
                    origin = "asyncVoid";
                    return a.Scope;      // 可能为 null：启动时就无上下文 → 保持 unscoped
                }
                // 2b) r40：已识别的 UniTask 显式 Lease（Damage.DealDamage / AdjustDamage 的调用链内）——
                // 只有调用栈里确实出现该 Lease 的状态机标记才算命中（证明写入来自这条 UniTask 链）。
                bool uniAmbiguous;
                var ul = MatchUniLeaseByStack(stackHint, out uniAmbiguous);
                if (uniAmbiguous)
                {
                    origin = "uniTask(ambiguous)";
                    _uniLeaseAmbiguous++;
                    return null;
                }
                if (ul != null)
                {
                    origin = "uniTask:" + ul.Kind;
                    return ul.Scope;     // 可能为 null（调用点就无上下文）→ 保持 unscoped
                }
                // 3) Trigger 同步派发
                for (int i = _triggerStack.Count - 1; i >= 0; i--)
                {
                    var t = _triggerStack[i];
                    if (t != null && t.Scope != null) { origin = "trigger"; return t.Scope; }
                }
                // 4) 只有已识别的本地命令执行链才继承执行中命令的 Scope
                var exec = ExecutingCommand(HandlerInstance());
                if (exec != null && IsIdentifiedCommandChain(origin, stackHint, exec))
                {
                    CmdReg r;
                    if (_cmdRegs.TryGetValue(exec, out r) && r != null && r.Scope != null) return r.Scope;
                }
            }
            catch { }
            return null;
        }

        /// <summary>r39：async void 首次 MoveNext 时的启动上下文（调用开始时记录所属 Scope）。</summary>
        private static OpScope CurrentScopeForAsyncVoidStart(out string origin)
        {
            origin = "none";
            for (int i = _asyncStack.Count - 1; i >= 0; i--)
            {
                var a = _asyncStack[i];
                if (a != null && !a.Ended) { origin = "asyncVoidParent"; return a.Scope; }
            }
            for (int i = _triggerStack.Count - 1; i >= 0; i--)
            {
                var t = _triggerStack[i];
                if (t != null && t.Scope != null) { origin = "trigger"; return t.Scope; }
            }
            try
            {
                string hint = StackHint();
                string o = ClassifyOrigin(hint);
                if (string.Equals(o, "remoteControl", StringComparison.Ordinal)) { origin = "remoteControl"; return null; }
                var exec = ExecutingCommand(HandlerInstance());
                if (exec != null)
                {
                    CmdReg r;
                    if (_cmdRegs.TryGetValue(exec, out r) && r != null && r.Scope != null && IsIdentifiedCommandChain(o, hint, exec))
                    { origin = "command"; return r.Scope; }
                }
                origin = "idle:" + o;
            }
            catch { }
            return null;
        }

        // ── r39：async void 生命周期登记（MoveNext 首段登记、恢复沿用、完成/异常释放）────────

        private static FieldInfo GetAsyncStateField(Type t)
        {
            FieldInfo f;
            if (_asyncStateFields.TryGetValue(t, out f)) return f;
            try { f = t.GetField("<>1__state", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance); } catch { f = null; }
            _asyncStateFields[t] = f;
            return f;
        }

        private static int ReadAsyncState(object sm)
        {
            try
            {
                if (sm == null) return int.MinValue;
                var f = GetAsyncStateField(sm.GetType());
                if (f == null) return int.MinValue;
                return Convert.ToInt32(f.GetValue(sm));
            }
            catch { return int.MinValue; }
        }

        /// <summary>r41：按「声明类型名 + 方法名」识别编译器生成的状态机（忽略 &lt;Method&gt;d__NN 的编号），不依赖 d__61 这类易变编号。</summary>
        private static bool IsStateMachineOf(Type t, string declaringTypeName, string methodName)
        {
            try
            {
                if (t == null || t.DeclaringType == null) return false;
                if (!string.Equals(t.DeclaringType.Name, declaringTypeName, StringComparison.Ordinal)) return false;
                string n = t.Name ?? "";
                // 形如 "<SubmitChangeRNumber>d__61"：去掉尖括号与 d__NN 后缀
                int lt = n.IndexOf('<'), gt = n.IndexOf('>');
                if (lt == 0 && gt > 1) return string.Equals(n.Substring(1, gt - 1), methodName, StringComparison.Ordinal);
                return string.Equals(n, methodName, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        private static string DescribeAsyncSm(Type t)
        {
            try
            {
                if (t == null) return "?";
                return t.DeclaringType != null ? t.DeclaringType.Name + "/" + t.Name : t.Name;
            }
            catch { return t != null ? t.Name : "?"; }
        }

        private static AsyncLease FindPendingAsyncLease(Type t)
        {
            List<AsyncLease> list;
            if (!_asyncPendingByType.TryGetValue(t, out list)) return null;
            for (int i = list.Count - 1; i >= 0; i--) if (list[i] != null && !list[i].Ended) return list[i];
            return null;
        }

        /// <summary>r40：同类型当前未结束 Lease 数。</summary>
        private static int PendingAsyncCount(Type t)
        {
            List<AsyncLease> list;
            if (t == null || !_asyncPendingByType.TryGetValue(t, out list) || list == null) return 0;
            int n = 0;
            for (int i = 0; i < list.Count; i++) if (list[i] != null && !list[i].Ended) n++;
            return n;
        }

        private static AsyncLease CreateAsyncLease(object sm)
        {
            return CreateAsyncLeaseForType(sm.GetType());
        }

        private static AsyncLease CreateAsyncLeaseForType(Type t)
        {
            OpScope scope;
            string origin;
            // r41：稳定的状态机识别 —— 用「声明类型名 + 方法名（去掉编译器生成的 d__NN 后缀）」匹配，
            // 不再依赖 "RollNumberManager/<SubmitChangeRNumber>d__61" 这类带编号的字符串。
            bool isSubmit = IsStateMachineOf(t, "RollNumberManager", "SubmitChangeRNumber");
            if (isSubmit)
                scope = CurrentScopeForSubmitChangeRNumber(out origin);
            else
                scope = CurrentScopeForAsyncVoidStart(out origin);
            var lease = new AsyncLease
            {
                Id = ++_nextAsyncId, SmType = t, SmName = DescribeAsyncSm(t), Scope = scope, StartedAt = CoopClock.Seconds,
                Owner = "callsite", Kind = "asyncVoid",
                // r41：只有 SubmitChangeRNumber 的 Lease 才携带并结束 choose-session；其它 async void 不结束它。
                EndsChooseSession = isSubmit && _chooseSessionActive,
                ChooseSessionId = (isSubmit && _chooseSessionActive) ? _chooseSessionId : -1
            };
            List<AsyncLease> list;
            if (!_asyncPendingByType.TryGetValue(t, out list)) { list = new List<AsyncLease>(); _asyncPendingByType[t] = list; }
            list.Add(lease);
            if (scope != null) { scope.PendingAsyncVoids++; scope.AsyncVoidsTotal++; }
            int pending = PendingAsyncCount(t);
            int peak; _asyncPeakByType.TryGetValue(t, out peak); if (pending > peak) _asyncPeakByType[t] = pending;
            if (pending > _asyncPeakOverall) _asyncPeakOverall = pending;
            bool overlap = pending > 1;
            if (overlap) _asyncOverlapEvents++;
            Emit("async_void_begin", -1, -1,
                "av=#A" + lease.Id + " sm=" + lease.SmName + " scope=" + (scope != null ? ScopeTag(scope.Id) : "unscoped") +
                " startOrigin=" + origin + " scopePendingAsync=" + (scope != null ? scope.PendingAsyncVoids : 0) +
                " exec=" + DescribeCommand(ExecutingCommand(HandlerInstance())) + " pendingSameType=" + pending + " peak=" + _asyncPeakByType[t] +
                (overlap ? " OVERLAP=1" : "") + (lease.ChooseSessionId >= 0 ? " chooseSession=#C" + lease.ChooseSessionId : "") +
                " (async void 调用点登记；MoveNext 按类型+实例推断，无法唯一匹配时不归属)");
            return lease;
        }

        private static void CloseAsyncLease(AsyncLease lease, string why)
        {
            if (lease == null || lease.Ended) return;
            lease.Ended = true;
            lease.EndWhy = why;
            List<AsyncLease> list;
            if (_asyncPendingByType.TryGetValue(lease.SmType, out list))
            {
                list.Remove(lease);
                if (list.Count == 0) _asyncPendingByType.Remove(lease.SmType);
            }
            OpScope s = lease.Scope;
            // r41：只有 SubmitChangeRNumber 的 Lease（EndsChooseSession）结束才关闭 choose-session；
            // 其它 async void 即使在 session 期间启动并更早完成，也不会结束 session。
            if (lease.EndsChooseSession && lease.ChooseSessionId >= 0 && lease.ChooseSessionId == _chooseSessionId && _chooseSessionActive)
                NoteChooseSessionEnd("submit_completed:" + why);
            if (s != null)
            {
                if (s.PendingAsyncVoids > 0) s.PendingAsyncVoids--;
                Emit("async_void_end", -1, -1,
                    "av=#A" + lease.Id + " sm=" + lease.SmName + " scope=" + ScopeTag(s.Id) + " why=" + why +
                    " dur=" + (CoopClock.Seconds - lease.StartedAt).ToString("0.000") +
                    " scopePendingAsync=" + s.PendingAsyncVoids + " scopeClosed=" + (s.Closed ? "1" : "0"));
                TryCloseScope(s, "async_void_end:" + why);
            }
            else
            {
                Emit("async_void_end", -1, -1,
                    "av=#A" + lease.Id + " sm=" + lease.SmName + " scope=unscoped why=" + why +
                    " dur=" + (CoopClock.Seconds - lease.StartedAt).ToString("0.000"));
            }
        }

        // r40：同类型重叠时，SetResult/SetException 只能知道"该类型完成了一次"，无法知道是哪个实例。
        // 处理：完成事件先记"完成欠账"；欠账数 < 该类型存活 Lease 数时，**不关闭任何 Lease**（Scope 继续被 PendingAsyncVoids 拦住，
        // fail-closed）；欠账数 == 存活数时，说明该类型所有 Lease 都已完成，一次性关闭并释放各自 Scope。
        private static readonly Dictionary<Type, int> _asyncCompletionDebt = new Dictionary<Type, int>();

        // 挂在所有 async void 状态机的 MoveNext 上（PlayerCommandHandler 的命令驱动循环除外）。
        // r39/r40：值类型状态机的 MoveNext 只能用"类型级"前后缀（不注入 __instance，否则 HarmonyX 报 IL Compile Error）。
        // 身份模型：调用点登记 Lease；MoveNext 进入时——
        //   · 该类型只有 1 个存活 Lease → 唯一可判定，压入该 Lease；
        //   · 存活 Lease > 1（同类型重叠实例）→ 无法从类型级挂点区分是哪个实例，压入"歧义占位"（Scope=null），
        //     并记 async_lease_ambiguous；期间该续体里的 HP 写入一律 unscoped（不按 LIFO 猜）。
        private static void AsyncVoidMoveNextPrefix(MethodBase __originalMethod)
        {
            if (!_enabled || __originalMethod == null) return;
            try
            {
                Type t = __originalMethod.DeclaringType;
                if (t == null) return;
                int pending = PendingAsyncCount(t);
                if (pending == 1)
                {
                    AsyncLease lease = FindPendingAsyncLease(t);
                    if (lease == null) return;
                    _asyncStack.Add(lease);
                    return;
                }
                if (pending > 1)
                {
                    _asyncAmbiguousCount++;
                    Emit("async_lease_ambiguous", -1, -1,
                        "sm=" + DescribeAsyncSm(t) + " pendingSameType=" + pending +
                        " live=" + AsyncLeaseIdsOf(t) + " (同类型多个存活 Lease，类型级 MoveNext 无法判定实例身份；不按 LIFO 猜，压入歧义占位→unscoped)");
                    _asyncStack.Add(new AsyncLease { Id = -1, SmType = t, SmName = DescribeAsyncSm(t), Scope = null, Ambiguous = true, StartedAt = CoopClock.Seconds });
                    return;
                }
                // pending == 0：调用点未登记（或已完成）：不压栈
            }
            catch (Exception ex) { Emit("async_void_error", -1, -1, "phase=moveNextPrefix " + ex.Message); }
        }

        private static string AsyncLeaseIdsOf(Type t)
        {
            try
            {
                List<AsyncLease> list;
                if (!_asyncPendingByType.TryGetValue(t, out list) || list == null) return "-";
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < list.Count; i++)
                {
                    var l = list[i];
                    if (l == null || l.Ended) continue;
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append("#A").Append(l.Id).Append('(').Append(l.Scope != null ? ScopeTag(l.Scope.Id) : "unscoped").Append(')');
                }
                return sb.Length > 0 ? sb.ToString() : "-";
            }
            catch { return "?"; }
        }

        private static void AsyncVoidMoveNextPostfix(MethodBase __originalMethod)
        {
            if (!_enabled || __originalMethod == null) return;
            try
            {
                if (_asyncStack.Count == 0) return;
                Type t = __originalMethod.DeclaringType;
                var top = _asyncStack[_asyncStack.Count - 1];
                if (top != null && t != null && top.SmType == t) _asyncStack.RemoveAt(_asyncStack.Count - 1);
            }
            catch (Exception ex) { Emit("async_void_error", -1, -1, "phase=moveNextPostfix " + ex.Message); }
        }

        // async void 调用点（原方法）前缀：此时处于调用者的同步上下文中 → 登记 Lease（所属 Scope = 调用者当前因果上下文）。
        private static void AsyncVoidCallsitePrefix(MethodBase __originalMethod)
        {
            if (!_enabled || __originalMethod == null) return;
            try
            {
                Type sm;
                if (__originalMethod == null || !_asyncCallsiteToSm.TryGetValue(__originalMethod, out sm) || sm == null) return;
                CreateAsyncLeaseForType(sm);
            }
            catch (Exception ex) { Emit("async_void_error", -1, -1, "phase=callsitePrefix " + ex.Message); }
        }

        // AsyncVoidMethodBuilder.SetResult / SetException 前缀：async void 完成/异常时收尾（r40：重叠时走"完成欠账"fail-closed）。
        private static void AsyncVoidSetResultPrefix(MethodBase __originalMethod)
        {
            if (!_enabled) return;
            try { OnAsyncVoidCompleted("completed"); }
            catch (Exception ex) { Emit("async_void_error", -1, -1, "phase=setResult " + ex.Message); }
        }

        private static void AsyncVoidSetExceptionPrefix(MethodBase __originalMethod)
        {
            if (!_enabled) return;
            try { OnAsyncVoidCompleted("exception"); }
            catch (Exception ex) { Emit("async_void_error", -1, -1, "phase=setException " + ex.Message); }
        }

        private static void OnAsyncVoidCompleted(string why)
        {
            if (_asyncStack.Count == 0) return;
            var top = _asyncStack[_asyncStack.Count - 1];
            if (top == null || top.Ended) return;
            // 只有调用栈里确实出现这个状态机的 MoveNext 时才处理：避免"未登记的 async void 完成"把外层 Lease 误关。
            string hint = StackHint();
            string shortName = top.SmType != null ? top.SmType.Name : "";
            if (shortName.Length == 0 || hint.IndexOf(shortName, StringComparison.Ordinal) < 0) return;

            Type t = top.SmType;
            int pending = PendingAsyncCount(t);
            if (pending <= 1)
            {
                // 唯一存活 → 唯一可判定：直接关闭（含顶层歧义占位不算 Lease，跳过）
                if (top.Ambiguous) return;
                Emit("async_void_end_match", -1, -1, "av=#A" + top.Id + " sm=" + top.SmName + " match=unique why=" + why);
                CloseAsyncLease(top, why);
                _asyncCompletionDebt.Remove(t);
                return;
            }
            // 重叠：无法判定是哪一个实例完成 → 记完成欠账；欠账 == 存活数时全部完成，一次性关闭。
            // r40 修正：即使栈顶是"歧义占位"（Ambiguous）也必须记欠账 —— 否则该类型所有 Lease 全部完成时欠账永远到不了 pending，
            // Scope 会被 PendingAsyncVoids 永久拦住（B #S129 实证）。
            int debt;
            _asyncCompletionDebt.TryGetValue(t, out debt);
            debt++;
            _asyncCompletionDebt[t] = debt;
            Emit("async_lease_ambiguous", -1, -1,
                "sm=" + DescribeAsyncSm(t) + " phase=complete why=" + why + " pendingSameType=" + pending + " completionDebt=" + debt +
                " live=" + AsyncLeaseIdsOf(t) + " (无法判定哪个实例完成；暂不释放任何 Lease，Scope 继续被 PendingAsyncVoids 拦住)");
            if (debt >= pending)
            {
                List<AsyncLease> list;
                if (_asyncPendingByType.TryGetValue(t, out list) && list != null)
                {
                    var copy = new List<AsyncLease>(list);
                    for (int i = 0; i < copy.Count; i++)
                    {
                        var l = copy[i];
                        if (l == null || l.Ended) continue;
                        Emit("async_void_end_match", -1, -1, "av=#A" + l.Id + " sm=" + l.SmName + " match=batch_all_done why=" + why + " (该类型全部完成)");
                        CloseAsyncLease(l, why + "_batch");
                    }
                }
                _asyncCompletionDebt.Remove(t);
            }
        }


        // ── r40：UniTask 显式因果登记（只做 Damage.DealDamage / Damage.AdjustDamage 两个调用点）────────
        // 不照搬 async void 的 MoveNext 方案、不挂 445 个 UniTask 状态机；只在明确调用点登记 Lease，
        // 完成由调用点返回后的 postfix（await 结束后才执行）释放。父 Scope 取调用点当时的因果上下文。

        private static OpScope CurrentScopeForUniStart(out string origin)
        {
            origin = "none";
            // r41：与 CurrentScopeForHp 统一来源优先级 —— 先分类并排除 remoteControl，再允许继承 async / Trigger / 本地命令链。
            string hint = "";
            string o = "none";
            try
            {
                hint = StackHint();
                o = ClassifyOrigin(hint);
                if (string.Equals(o, "remoteControl", StringComparison.Ordinal)) { origin = "remoteControl"; return null; }
            }
            catch { }
            for (int i = _asyncStack.Count - 1; i >= 0; i--)
            {
                var a = _asyncStack[i];
                if (a != null && !a.Ended) { origin = a.Ambiguous ? "asyncVoid(ambiguous)" : "asyncVoid"; return a.Ambiguous ? null : a.Scope; }
            }
            for (int i = _triggerStack.Count - 1; i >= 0; i--)
            {
                var t = _triggerStack[i];
                if (t != null && t.Scope != null) { origin = "trigger"; return t.Scope; }
            }
            try
            {
                var exec = ExecutingCommand(HandlerInstance());
                if (exec != null)
                {
                    CmdReg r;
                    if (_cmdRegs.TryGetValue(exec, out r) && r != null && r.Scope != null && IsIdentifiedCommandChain(o, hint, exec))
                    { origin = "command"; return r.Scope; }
                }
                origin = "idle:" + o;
            }
            catch { }
            return null;
        }

        /// <summary>r41：UniTask 显式调用点 Lease 登记。返回 Lease ID（0=未登记）。smType = 该 async 方法的状态机类型。</summary>
        internal static int NoteUniLeaseBegin(string kind, string matchToken, Type smType)
        {
            if (!_enabled) return 0;
            try
            {
                string origin;
                OpScope scope = CurrentScopeForUniStart(out origin);
                var l = new UniLease { Id = ++_nextUniId, Kind = kind ?? "?", Scope = scope, StartedAt = CoopClock.Seconds, MatchToken = matchToken ?? "", SmType = smType };
                _uniLeases.Add(l);
                _uniLeaseBeginCount++;
                int live = UniLiveCountOf(smType);
                if (live > _uniPeakOverall) _uniPeakOverall = live;
                int peak; _uniPeakByType.TryGetValue(smType, out peak); if (live > peak) _uniPeakByType[smType] = live;
                if (live > 1) _uniOverlapEvents++;
                Emit("unilease_begin", -1, -1,
                    "ul=#U" + l.Id + " kind=" + l.Kind + " token=" + l.MatchToken + " sm=" + (smType != null ? smType.Name : "?") +
                    " scope=" + (scope != null ? ScopeTag(scope.Id) : "unscoped") +
                    " startOrigin=" + origin + " exec=" + DescribeCommand(ExecutingCommand(HandlerInstance())) +
                    " activeUniLeases=" + _uniLeases.Count + " liveSameType=" + live +
                    " note=UniTask 显式调用点登记（仅 Damage 两处；归属时需栈中出现 token；终态由 AsyncUniTaskMethodBuilder.SetResult/SetException 追踪）");
                return l.Id;
            }
            catch { return 0; }
        }

        private static int UniLiveCountOf(Type smType)
        {
            if (smType == null) return 0;
            int n = 0;
            for (int i = 0; i < _uniLeases.Count; i++)
            {
                var l = _uniLeases[i];
                if (l != null && !l.Ended && l.SmType == smType) n++;
            }
            return n;
        }

        /// <summary>r42：按状态机类型找被跟踪的 SmType（同一 Type 或全名相同）与存活 Lease 数。
        /// 供「最内层状态机帧」终态判定使用；找不到返回 null。</summary>
        internal static Type FindTrackedUniSmType(Type smType, out int live)
        {
            live = 0;
            if (smType == null) return null;
            Type found = null;
            for (int i = 0; i < _uniLeases.Count; i++)
            {
                var l = _uniLeases[i];
                if (l == null || l.Ended || l.SmType == null) continue;
                if (l.SmType == smType || string.Equals(l.SmType.FullName, smType.FullName, StringComparison.Ordinal))
                {
                    found = l.SmType;
                    live++;
                }
            }
            return live > 0 ? found : null;
        }

        /// <summary>r41：AsyncUniTaskMethodBuilder.SetResult/SetException 前缀 —— 按状态机类型记完成欠账；
        /// 欠账 == 存活数（r43 严格相等）时批量收尾（同类型多 Lease 时无法判实例，不猜）。
        /// r42：欠账逻辑在 <see cref="UniTaskLeaseDebtModel"/>；调用方已用「最内层状态机帧」证明该终态属于该类型。
        /// r43：存活数在批量收尾前变化 → 保守清账重来（unilease_debt_rebase）；欠账超过存活数 → fail-closed（unilease_debt_anomaly）。</summary>
        internal static void OnUniTaskCompleted(Type smType, string why, string via = "innermost_sm")
        {
            if (!_enabled || smType == null) return;
            try
            {
                int live = UniLiveCountOf(smType);
                if (live <= 0) return;
                bool liveChanged, anomaly;
                bool closeAll = _uniDebtModel.NoteCompletion(smType, live, out liveChanged, out anomaly);
                int debt = _uniDebtModel.DebtOf(smType);
                Emit("unilease_completion", -1, -1,
                    "sm=" + smType.Name + " why=" + why + " via=" + via + " liveSameType=" + live + " completionDebt=" + debt +
                    (liveChanged ? " liveChanged=1(清账重来)" : "") + (anomaly ? " ANOMALY=1(fail-closed)" : "") +
                    (live > 1 ? " (同类型多 Lease，无法判定实例；欠账满额才批量收尾)" : ""));
                if (anomaly)
                {
                    Emit("unilease_debt_anomaly", -1, -1,
                        "sm=" + smType.Name + " why=" + why + " liveSameType=" + live +
                        " note=r43 欠账超过存活数 → 不得批量关闭（fail-closed，已清该类型欠账）" +
                        " anomaliesTotal=" + _uniDebtModel.AnomalyCount);
                }
                if (liveChanged)
                {
                    Emit("unilease_debt_rebase", -1, -1,
                        "sm=" + smType.Name + " why=" + why + " liveSameType=" + live +
                        " note=r43 存活数与累计时快照不同 → 清空该类型旧欠账、重新计数；本次通知不计入" +
                        " rebasesTotal=" + _uniDebtModel.RebaseCount);
                }
                if (!closeAll) return;
                // 全部完成：批量关闭该类型所有存活 Lease
                var copy = new List<UniLease>();
                for (int i = 0; i < _uniLeases.Count; i++) { var l = _uniLeases[i]; if (l != null && !l.Ended && l.SmType == smType) copy.Add(l); }
                for (int i = 0; i < copy.Count; i++)
                {
                    var l = copy[i];
                    l.Ended = true;
                    l.EndWhy = "unilease_terminal:" + why;
                    _uniLeases.Remove(l);
                    _uniLeaseEndCount++;
                    Emit("unilease_end", -1, -1,
                        "ul=#U" + l.Id + " kind=" + l.Kind + " scope=" + (l.Scope != null ? ScopeTag(l.Scope.Id) : "unscoped") +
                        " why=" + l.EndWhy + " dur=" + (CoopClock.Seconds - l.StartedAt).ToString("0.000") +
                        " activeUniLeases=" + _uniLeases.Count + " match=" + (copy.Count > 1 ? "batch_all_done" : "unique"));
                }
                _uniDebtModel.Clear(smType);
            }
            catch { }
        }

        internal static void NoteUniLeaseEnd(int leaseId, string why)
        {
            if (!_enabled || leaseId <= 0) return;
            try
            {
                UniLease found = null;
                for (int i = _uniLeases.Count - 1; i >= 0; i--) if (_uniLeases[i].Id == leaseId) { found = _uniLeases[i]; break; }
                if (found == null) { Emit("unilease_end_unmatched", -1, -1, "ul=#U" + leaseId + " (无对应 Lease)"); return; }
                if (found.Ended) return;
                found.Ended = true;
                found.EndWhy = why ?? "?";
                _uniLeases.Remove(found);
                _uniLeaseEndCount++;
                Emit("unilease_end", -1, -1,
                    "ul=#U" + found.Id + " kind=" + found.Kind + " scope=" + (found.Scope != null ? ScopeTag(found.Scope.Id) : "unscoped") +
                    " why=" + found.EndWhy + " dur=" + (CoopClock.Seconds - found.StartedAt).ToString("0.000") +
                    " activeUniLeases=" + _uniLeases.Count);
                _uniDebtModel.Prune(UniLiveCountOf);
            }
            catch { }
        }

        /// <summary>r40：按调用栈证明的 UniTask 归属 —— 只有栈里出现某个存活 Lease 的 MatchToken 才算命中。
        /// 嵌套调用（DealDamage → AdjustDamage）时栈里同时出现两个 token：取**最内层**（栈中最先出现的 token 对应的方法）那个 Lease，
        /// 不是歧义；只有同一 token 命中多个 Lease 且它们的 Scope 不同才判歧义。</summary>
        private static UniLease MatchUniLeaseByStack(string stackHint, out bool ambiguous)
        {
            ambiguous = false;
            if (_uniLeases.Count == 0 || string.IsNullOrEmpty(stackHint)) return null;
            // 找栈中最内层的 token（hint 顺序是 最内层→最外层；取最早出现的 token）
            string innerToken = null; int innerPos = int.MaxValue;
            for (int i = 0; i < _uniLeases.Count; i++)
            {
                var l = _uniLeases[i];
                if (l == null || l.Ended || string.IsNullOrEmpty(l.MatchToken)) continue;
                int pos = stackHint.IndexOf(l.MatchToken, StringComparison.Ordinal);
                if (pos >= 0 && pos < innerPos) { innerPos = pos; innerToken = l.MatchToken; }
            }
            if (innerToken == null) return null;
            UniLease hit = null; int hits = 0;
            for (int i = _uniLeases.Count - 1; i >= 0; i--)
            {
                var l = _uniLeases[i];
                if (l == null || l.Ended) continue;
                if (!string.Equals(l.MatchToken, innerToken, StringComparison.Ordinal)) continue;
                if (hit == null) hit = l;
                hits++;
            }
            if (hits > 1)
            {
                // 同 token 多 Lease：若 Scope 不同才歧义；同 Scope 取最近（等价）。
                bool sameScope = true;
                for (int i = 0; i < _uniLeases.Count; i++)
                {
                    var l = _uniLeases[i];
                    if (l == null || l.Ended || !string.Equals(l.MatchToken, innerToken, StringComparison.Ordinal)) continue;
                    if (!ReferenceEquals(l.Scope, hit.Scope)) { sameScope = false; break; }
                }
                if (!sameScope) { ambiguous = true; _uniLeaseAmbiguous++; return null; }
            }
            return hit;
        }

        /// <summary>r41：兜底清理 —— 仅在 Scope 冻结（TeardownClosedScope）时调用，用于回收任何未收到终态的 UniTask Lease；
        /// 不再在单个命令终态（cmd_terminal）时调用：同一 Scope 内其它仍在执行的 Damage UniTask 不能被提前移除。</summary>
        private static void CloseUniLeasesForScope(OpScope s, string why)
        {
            if (s == null || _uniLeases.Count == 0) return;
            for (int i = _uniLeases.Count - 1; i >= 0; i--)
            {
                var l = _uniLeases[i];
                if (l == null || l.Ended) continue;
                if (l.Scope != s) continue;
                l.Ended = true;
                l.EndWhy = why;
                _uniLeases.RemoveAt(i);
                _uniLeaseEndCount++;
                Emit("unilease_end", -1, -1,
                    "ul=#U" + l.Id + " kind=" + l.Kind + " scope=" + ScopeTag(s.Id) + " why=" + why +
                    " dur=" + (CoopClock.Seconds - l.StartedAt).ToString("0.000") + " activeUniLeases=" + _uniLeases.Count + " fallback=1");
            }
            // r42：兜底关闭后，存活归零的类型欠账一并清掉，避免陈旧欠账让下一批同类型 Lease 被提前批量收尾。
            _uniDebtModel.Prune(UniLiveCountOf);
        }

        /// <summary>r40：Damage.DealDamage / Damage.AdjustDamage 的调用点登记（显式、只此两处；不挂 445 个 UniTask 状态机）。</summary>
        private static void DamageCallPrefix(MethodBase __originalMethod)
        {
            if (!_enabled || __originalMethod == null) return;
            try
            {
                string decl = __originalMethod.DeclaringType != null ? __originalMethod.DeclaringType.Name : "?";
                string kind = decl + "." + __originalMethod.Name;
                // 状态机嵌套类型名形如 "<DealDamage>d__1" / "<AdjustDamage>d__4"；栈里出现 "<DealDamage>d__" 即证明在该 UniTask 链内。
                string token = "<" + __originalMethod.Name + ">d__";
                // r41：取该方法的状态机类型（AsyncStateMachineAttribute），用于 SetResult/SetException 终态按类型收尾。
                Type smType = null;
                try
                {
                    var attrs = __originalMethod.GetCustomAttributes(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), false);
                    if (attrs != null && attrs.Length > 0)
                        smType = ((System.Runtime.CompilerServices.AsyncStateMachineAttribute)attrs[0]).StateMachineType;
                }
                catch { }
                if (smType == null)
                {
                    try
                    {
                        string nm = "<" + __originalMethod.Name + ">d__";
                        foreach (var nt in __originalMethod.DeclaringType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                            if (nt.Name != null && nt.Name.StartsWith(nm, StringComparison.Ordinal)) { smType = nt; break; }
                    }
                    catch { }
                }
                NoteUniLeaseBegin(kind, token, smType);
            }
            catch (Exception ex) { Emit("unilease_error", -1, -1, "phase=damagePrefix " + ex.Message); }
        }

        // r40：RollNumberManager.StartChangeNumberByChaosEffect 前缀/后缀 —— 记录 choose-session 的父操作。
        private static void ChooseSessionPrefix(MethodBase __originalMethod)
        {
            if (!_enabled) return;
            try { NoteChooseSessionBegin("StartChangeNumberByChaosEffect"); }
            catch (Exception ex) { Emit("choose_session_error", -1, -1, "phase=prefix " + ex.Message); }
        }

        private static void ChooseSessionPostfix(MethodBase __originalMethod)
        {
            // r40 注意：StartChangeNumberByChaosEffect 是 async UniTask —— Postfix 在**首次 await 返回时**就执行，
            // 不能在这里关 session（那会在玩家选数前就关掉，SubmitChangeRNumber 就继承不到父 Scope）。
            // session 的终点改为：SubmitChangeRNumber 的 Lease 完成（CloseAsyncLease），或下一次 session 开始时收尾。
            if (!_enabled) return;
            try
            {
                if (_chooseSessionActive)
                    Emit("choose_session_open", -1, -1,
                        "session=#C" + _chooseSessionId + " scope=" + (_chooseSessionScope != null ? ScopeTag(_chooseSessionScope.Id) : "unscoped") +
                        " note=StartChangeNumberByChaosEffect 已返回到首次 await（session 保持打开，等 SubmitChangeRNumber 完成）");
            }
            catch (Exception ex) { Emit("choose_session_error", -1, -1, "phase=postfix " + ex.Message); }
        }

        // ── r40：SubmitChangeRNumber 的 choose-session 父链 ──────────────────
        // 游戏：RollNumberManager.StartChangeNumberByChaosEffect 是 async UniTask，由 SubCommandChooseAndChangeRNumberChaos /
        // EffectSpEffectEquilibration 的 await 驱动；它在内部 new _chooseNumberTaskCompletionSource 并 await Task；
        // 玩家选数完成时由 ChosenARNumber/NumberSetterFinish 触发 async void SubmitChangeRNumber()。
        // 所以 SubmitChangeRNumber 的父操作 = 正在 await StartChangeNumberByChaosEffect 的那条命令/Scope。
        // 做法：StartChangeNumberByChaosEffect 前缀记录"当前正在执行的已登记命令的 Scope"为 choose-session；
        // SubmitChangeRNumber 调用点登记 Lease 时带上该 session 的 Scope；session 在 StartChangeNumberByChaosEffect 返回后清除。

        internal static void NoteChooseSessionBegin(string detail)
        {
            if (!_enabled) return;
            try
            {
                // 上一轮 session 未收到 SubmitChangeRNumber（玩家取消/直接离开）：在新 session 开始时收尾，不无限挂起。
                if (_chooseSessionActive) NoteChooseSessionEnd("superseded_by_next_session");
                _nextChooseSessionId++;
                _chooseSessionId = _nextChooseSessionId;
                _chooseSessionActive = true;
                _chooseSessionScope = null;
                _chooseSessionDetail = detail ?? "-";
                try
                {
                    var exec = ExecutingCommand(HandlerInstance());
                    if (exec != null)
                    {
                        CmdReg r;
                        if (_cmdRegs.TryGetValue(exec, out r) && r != null && r.Scope != null) _chooseSessionScope = r.Scope;
                    }
                }
                catch { }
                Emit("choose_session_begin", -1, -1,
                    "session=#C" + _chooseSessionId + " scope=" + (_chooseSessionScope != null ? ScopeTag(_chooseSessionScope.Id) : "unscoped") +
                    " exec=" + DescribeCommand(ExecutingCommand(HandlerInstance())) + " detail=" + _chooseSessionDetail);
            }
            catch { }
        }

        internal static void NoteChooseSessionEnd(string why)
        {
            if (!_enabled || !_chooseSessionActive) return;
            try
            {
                Emit("choose_session_end", -1, -1,
                    "session=#C" + _chooseSessionId + " scope=" + (_chooseSessionScope != null ? ScopeTag(_chooseSessionScope.Id) : "unscoped") + " why=" + why);
            }
            catch { }
            _chooseSessionActive = false;
            _chooseSessionScope = null;
        }

        /// <summary>r40：SubmitChangeRNumber 调用点（async void）的起始 Scope：优先 choose-session 的 Scope，其次按常规 async void 起始上下文。</summary>
        private static OpScope CurrentScopeForSubmitChangeRNumber(out string origin)
        {
            if (_chooseSessionActive && _chooseSessionScope != null)
            {
                origin = "chooseSession#C" + _chooseSessionId;
                return _chooseSessionScope;
            }
            return CurrentScopeForAsyncVoidStart(out origin);
        }

        // ── r39：EncounterBaseline 影子上下文（显式进入；目前只有难度缩放 ApplyScalePayload）────

        private static string BaselineTag(int id) { return id < 0 ? "-" : "#B" + id; }

        internal static int NoteBaselineBegin(string kind, string detail)
        {
            if (!_enabled) return 0;
            try
            {
                var b = new BaselineScope { Id = ++_nextBaselineId, Kind = kind ?? "?", Detail = detail ?? "", StartedAt = CoopClock.Seconds };
                _baselineStack.Add(b);
                Emit("baseline_begin", -1, -1,
                    "baseline=" + BaselineTag(b.Id) + " kind=" + b.Kind + " " + b.Detail + " enc=" + _encounterLabel +
                    " depth=" + _baselineStack.Count + " exec=" + DescribeCommand(ExecutingCommand(HandlerInstance())) +
                    " origin=" + ClassifyOrigin(StackHint()) + " note=显式进入 EncounterBaseline 影子上下文（不是 OperationScope）");
                return b.Id;
            }
            catch { return 0; }
        }

        internal static void NoteBaselineEnd(int baselineId, string why)
        {
            if (!_enabled || baselineId <= 0) return;
            try
            {
                int idx = -1;
                for (int i = _baselineStack.Count - 1; i >= 0; i--) if (_baselineStack[i].Id == baselineId) { idx = i; break; }
                if (idx < 0) { Emit("baseline_end_unmatched", -1, -1, "baseline=" + BaselineTag(baselineId) + " (不在 baseline 栈中)"); return; }
                while (_baselineStack.Count - 1 > idx)
                {
                    var inner = _baselineStack[_baselineStack.Count - 1];
                    _baselineStack.RemoveAt(_baselineStack.Count - 1);
                    Emit("baseline_end_out_of_order", -1, -1, "baseline=" + BaselineTag(inner.Id) + " kind=" + inner.Kind + " (内层未结束，按异常收尾)");
                }
                var b = _baselineStack[idx];
                _baselineStack.RemoveAt(idx);
                b.Ended = true;
                b.EndWhy = why ?? "?";
                b.EndedAt = CoopClock.Seconds;
                Emit("baseline_end", -1, -1,
                    "baseline=" + BaselineTag(b.Id) + " kind=" + b.Kind + " " + b.Detail + " dur=" + (b.EndedAt - b.StartedAt).ToString("0.000") +
                    " hpProduced=" + b.HpProduced + " hpSent=" + b.HpSent + " writersOpened=" + b.WritersOpened +
                    " activeWriters=" + b.ActiveWriters + " pendingHpSend=" + b.PendingHpSend + " why=" + b.EndWhy);
                if (b.ActiveWriters > 0 || b.PendingHpSend > 0)
                    Emit("baseline_close_blocked", -1, -1,
                        "baseline=" + BaselineTag(b.Id) + " reason=" + (b.ActiveWriters > 0 ? "activeWriters" : "pendingHpSend") +
                        " activeWriters=" + b.ActiveWriters + " pendingHpSend=" + b.PendingHpSend + " (Baseline 结束时仍有未完成写入)");
            }
            catch { }
        }

        private static string LayerOfRoot(string rootKind, string rootType)
        {
            if (string.Equals(rootKind, "command", StringComparison.Ordinal))
            {
                if (string.Equals(rootType, "CommandIntentionFulfill", StringComparison.Ordinal)
                    || string.Equals(rootType, "CommandIntentionTriggered", StringComparison.Ordinal)
                    || string.Equals(rootType, "CommandEnemyDeath", StringComparison.Ordinal)) return "EnemyPhase";
            }
            return "Operation";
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
                Layer = LayerOfRoot(rootKind, rootType),
                RootObj = rootObj,
                StartedAt = CoopClock.Seconds,
                Encounter = _encounterLabel
            };
            _liveScopes.Add(s);
            Emit("scope_begin", -1, -1,
                "scope=" + ScopeTag(s.Id) + " layer=" + s.Layer + " rootKind=" + s.RootKind + " root=" + s.RootType + " rootDetail=" + s.RootDetail +
                " why=" + why + " enc=" + s.Encounter + " openScopes=" + _liveScopes.Count);
            return s;
        }

        /// <summary>
        /// 影子 CloseReady（r39）：RootCompleted && PendingCommands==0 && PendingTriggers==0 && PendingAsyncVoids==0
        /// && ActiveWriters==0 && PendingHpSend==0 && UnknownTerminals==0。
        /// r38 新增 UnknownTerminals 门；r39 新增 PendingAsyncVoids 门（async void 后代未结束不得关闭）。
        /// </summary>
        private static void TryCloseScope(OpScope s, string why)
        {
            if (s == null || s.Closed) return;

            bool structuralReady = s.RootCompleted && s.PendingCommands <= 0 && s.PendingTriggers <= 0 && s.ActiveWriters <= 0 && s.PendingAsyncVoids <= 0;
            if (!structuralReady)
            {
                if (s.RootCompleted && s.PendingCommands <= 0 && s.PendingTriggers <= 0 && s.ActiveWriters <= 0 && s.PendingAsyncVoids > 0)
                {
                    string akey = "pendingAsyncVoids=" + s.PendingAsyncVoids;
                    if (s.CloseBlockedReason != akey)
                    {
                        s.CloseBlockedReason = akey;
                        Emit("scope_close_blocked", -1, -1,
                            "scope=" + ScopeTag(s.Id) + " root=" + s.RootType + " reason=pendingAsyncVoid pendingAsyncVoids=" + s.PendingAsyncVoids +
                            " why=" + why + " (等待 async void 后代完成；不按时间放行)");
                    }
                }
                return;
            }

            if (s.UnknownTerminals > 0)
            {
                string ukey = "unknownTerminals=" + s.UnknownTerminals;
                if (s.CloseBlockedReason != ukey)
                {
                    s.CloseBlockedReason = ukey;
                    Emit("scope_close_blocked", -1, -1,
                        "scope=" + ScopeTag(s.Id) + " root=" + s.RootType + " reason=unknownTerminal unknownTerminals=" + s.UnknownTerminals +
                        " why=" + why + " (有原因不明的命令终态；不把未知当正常结束)");
                }
                return;
            }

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
            TeardownClosedScope(s);
            if (_closedScopes.Count >= ClosedScopeHistoryMax) _closedScopes.RemoveAt(0);
            _closedScopes.Add(s);
            Emit("scope_close_ready", -1, -1,
                "scope=" + ScopeTag(s.Id) + " layer=" + s.Layer + " rootKind=" + s.RootKind + " root=" + s.RootType + " rootDetail=" + s.RootDetail +
                " dur=" + (s.ClosedAt - s.StartedAt).ToString("0.000") +
                " RootOperationCompleted=1 PendingCausalCommands=0 PendingTriggerWork=0 PendingAsyncVoids=0 ActiveHpWriters=0 PendingHpSend=0 UnknownTerminals=0" +
                " cmds=" + s.CommandsTotal + " cmdsCompleted=" + s.CommandsCompleted + " cmdsCancelled=" + s.CommandsCancelled +
                " cmdsSkippedInvalid=" + s.SkippedInvalid + " cmdsUnknown=" + s.UnknownTerminals +
                " triggers=" + s.TriggersTotal + " asyncVoids=" + s.AsyncVoidsTotal + " hpProduced=" + s.HpProduced + " hpSent=" + s.HpSent +
                " hpAfterFrameClose=" + s.HpAfterFrameClose + " hpSendFailed=" + s.HpSendFailed +
                " enc=" + s.Encounter + " why=" + why + " liveScopes=" + _liveScopes.Count + " " + MapStats(s.ClosedAt));
        }

        /// <summary>r38：Scope 冻结后切断对游戏对象的强引用（RootObj/Live），历史只保留计数与名字。</summary>
        private static void TeardownClosedScope(OpScope s)
        {
            try
            {
                // r40：Scope 关闭时释放仍挂在其名下的 UniTask Lease（不参与关闭门，只防止 _uniLeases 长期持有已关闭 Scope）。
                CloseUniLeasesForScope(s, "scope_closed");
                s.RootObj = null; s.Live.Clear();
            }
            catch { }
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
                // r38：已终态的命令对象若重新入队 → 只作废它的墓碑并重新登记，不保留旧 Scope/CmdReg 的强引用。
                if (_cmdTombstones.Contains(cmd)) _cmdTombstones.Remove(cmd);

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
                else if (!forceRoot && _asyncStack.Count > 0)
                {
                    // r39：在 async void 续体里入队的命令：继承该 async void 启动时登记的 Scope（即使当前另有命令在执行）；
                    // 若该 async void 启动时就无上下文（Scope==null），则开新根（不猜测给执行中的命令）。
                    var ale = _asyncStack[_asyncStack.Count - 1];
                    if (ale != null && ale.Scope != null) { scope = ale.Scope; parentKind = "asyncVoid"; }
                    else { scope = NewScope("command", type, cmd, "root_in_unscoped_asyncVoid"); parentKind = "root"; }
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
                else if (_asyncStack.Count > 0)
                {
                    // r39：async void 续体里派发的 Trigger 继承该 async void 的 Scope（优先于全局 _executingCommand）。
                    var ale = _asyncStack[_asyncStack.Count - 1];
                    if (ale != null && ale.Scope != null) { scope = ale.Scope; parentKind = "asyncVoid"; }
                    else { scope = NewScope("trigger", name, trig, "trigger_root_in_unscoped_asyncVoid"); parentKind = "root"; isRoot = true; }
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
                    Root = isRoot,
                    Trigger = trig
                };
                _triggerStack.Add(rec);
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
                    Emit("trigger_end_unmatched", -1, -1, "name=" + TriggerNameOf(trig) + " note=AddTrigger Postfix 没有对应的 Prefix 记录");
                    return;
                }
                // r38：不能直接弹栈顶 —— 必须核对栈顶记录的 Trigger 对象就是本次 Postfix 传入的 Trigger。
                int idx = -1;
                for (int i = _triggerStack.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(_triggerStack[i].Trigger, trig)) { idx = i; break; }
                if (idx < 0)
                {
                    var topRec = _triggerStack[_triggerStack.Count - 1];
                    Emit("trigger_end_unknown", -1, -1,
                        "name=" + TriggerNameOf(trig) + " (不在派发栈中；栈顶=#T" + topRec.Id + " " + topRec.Name + ") —— 不弹出任何记录");
                    return;
                }
                if (idx != _triggerStack.Count - 1)
                {
                    // 非 LIFO（异常/重复派发/Postfix 漏执行）：把压在其上的未收尾记录按异常路径明确收尾，不静默丢 PendingTriggers。
                    for (int k = _triggerStack.Count - 1; k > idx; k--)
                    {
                        var orphan = _triggerStack[k];
                        _triggerStack.RemoveAt(k);
                        AbandonTrigger(orphan, "out_of_order_end_of_other_trigger", null);
                    }
                    Emit("trigger_end_out_of_order", -1, -1,
                        "name=" + TriggerNameOf(trig) + " expectedTop=#T" + _triggerStack[_triggerStack.Count - 1].Id + " (栈顶之上的记录已按异常收尾)");
                    idx = _triggerStack.Count - 1;
                }
                TrigRec rec = _triggerStack[idx];
                _triggerStack.RemoveAt(idx);
                if (rec.Ended) { Emit("trigger_end_duplicate", -1, -1, "trig=#T" + rec.Id + " name=" + rec.Name + " (已收尾，忽略重复 Postfix)"); return; }
                rec.Ended = true;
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

        /// <summary>r38：异常路径的 Trigger 收尾 —— 显式释放 PendingTriggers 并记录原因，不让它永久挂起且无解释。</summary>
        private static void AbandonTrigger(TrigRec rec, string reason, string error)
        {
            if (rec == null || rec.Ended) return;
            rec.Ended = true;
            OpScope scope = rec.Scope;
            if (scope == null) return;
            if (scope.PendingTriggers > 0) scope.PendingTriggers--;
            if (rec.Root) scope.RootCompleted = true;
            Emit("trigger_abandoned", -1, -1,
                "trig=#T" + rec.Id + " name=" + rec.Name + " scope=" + ScopeTag(scope.Id) + " reason=" + reason +
                (string.IsNullOrEmpty(error) ? "" : " error=" + error) +
                " cmdsServed=" + rec.CmdsServed + " dur=" + (CoopClock.Seconds - rec.StartedAt).ToString("0.000") +
                " scopePendingTrig=" + scope.PendingTriggers + " scopePendingCmds=" + scope.PendingCommands);
            TryCloseScope(scope, "trigger_abandoned:" + reason);
        }

        /// <summary>r38：AddTrigger 回调抛异常（Postfix 不执行）时由 Harmony Finalizer 调用：记录异常并收尾该 Trigger 及其上的未收尾记录。</summary>
        private static void OnTriggerAborted(object trig, Exception ex)
        {
            if (!_enabled) return;
            try
            {
                string error = ex != null ? ex.GetType().Name + ": " + ex.Message : "?";
                Emit("trigger_dispatch_exception", -1, -1, "name=" + TriggerNameOf(trig) + " error=" + error + " (Finalizer；Postfix 未执行)");
                if (_triggerStack.Count == 0)
                {
                    Emit("trigger_aborted_unknown", -1, -1, "name=" + TriggerNameOf(trig) + " (派发栈为空；没有可收尾的记录)");
                    return;
                }
                int idx = -1;
                for (int i = _triggerStack.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(_triggerStack[i].Trigger, trig)) { idx = i; break; }
                if (idx < 0)
                {
                    Emit("trigger_aborted_unknown", -1, -1, "name=" + TriggerNameOf(trig) + " (不在派发栈中；不猜要弹哪条)");
                    return;
                }
                for (int k = _triggerStack.Count - 1; k >= idx; k--)
                {
                    var rec = _triggerStack[k];
                    _triggerStack.RemoveAt(k);
                    AbandonTrigger(rec, k == idx ? "dispatch_exception" : "orphaned_by_aborted_outer", k == idx ? error : null);
                }
            }
            catch { }
        }

        // ── 命令终态（由 CommandFinishedPostfix / 清队 Postfix 调用）──────────

        private static void OnCommandTerminal(object cmd, string reason)
        {
            if (!_enabled || cmd == null) return;
            try
            {
                CmdReg reg;
                if (!_cmdRegs.TryGetValue(cmd, out reg) || reg == null)
                {
                    bool retired = _cmdTombstones.Contains(cmd);
                    Emit(retired ? "cmd_terminal_after_retire" : "cmd_terminal_unregistered", -1, -1,
                        "type=" + cmd.GetType().Name + " reason=" + reason + (retired ? " (命令已终态并转入墓碑)" : " (没有入队登记)"));
                    return;
                }
                OpScope s = reg.Scope;
                // r38：终态即从活动映射移除并转入有上限的墓碑；CmdReg 不再被 _cmdRegs 长期持有，Scope.Live 也移除该命令。
                _cmdRegs.Remove(cmd);
                AddCmdTombstone(cmd);
                if (s == null)
                {
                    Emit("cmd_terminal_no_scope", -1, -1, "type=" + reg.Type + " reason=" + reason);
                    return;
                }
                s.Live.Remove(cmd);
                if (s.PendingCommands > 0) s.PendingCommands--;
                bool isCompleted = string.Equals(reason, "completed", StringComparison.Ordinal)
                                   || string.Equals(reason, "completed_late", StringComparison.Ordinal);   // completed_late：命令本身正常返回，只是帧已先关（击杀清队时序）
                if (isCompleted) s.CommandsCompleted++;
                else if (string.Equals(reason, "skipped_invalid", StringComparison.Ordinal)) s.SkippedInvalid++;
                else if (string.Equals(reason, "unknown_removal", StringComparison.Ordinal)) s.UnknownTerminals++;
                else s.CommandsCancelled++;          // cleanup_dropped 等已确认的取消路径
                bool wasRoot = ReferenceEquals(s.RootObj, cmd);
                if (wasRoot) s.RootCompleted = true;
                // r38：已无任何在途命令时，Scope 不再需要根对象引用（也包括被 unknown 阻塞、永不 close_ready 的 Scope）。
                if (s.PendingCommands <= 0 && s.Live.Count == 0) s.RootObj = null;
                // r41：不再在单个命令终态时清理 UniTask Lease（同一 Scope 内其它仍在执行的 Damage UniTask 会被提前移除）；
                // UniTask Lease 由 AsyncUniTaskMethodBuilder.SetResult/SetException 的真实终态收尾，Scope 冻结时兜底。

                Emit("cmd_terminal", -1, -1,
                    "type=" + reg.Type + " scope=" + ScopeTag(s.Id) + " reason=" + reason + " parent=" + reg.ParentKind +
                    (reg.ParentTriggerId >= 0 ? "#T" + reg.ParentTriggerId : "") + " via=" + reg.Via +
                    " scopePendingCmds=" + s.PendingCommands + " scopeCompleted=" + s.CommandsCompleted + " scopeCancelled=" + s.CommandsCancelled +
                    " scopeSkippedInvalid=" + s.SkippedInvalid + " scopeUnknown=" + s.UnknownTerminals +
                    " scopePendingTrig=" + s.PendingTriggers + " rootTerminal=" + (wasRoot ? "1" : "0") +
                    " rootCompleted=" + (s.RootCompleted ? "1" : "0") + " dur=" + (CoopClock.Seconds - reg.EnqueuedAt).ToString("0.000"));
                TryCloseScope(s, "cmd_terminal:" + reason);
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=cmd_terminal " + ex.Message); }
        }

        private static void AddCmdTombstone(object cmd)
        {
            if (cmd == null) return;
            if (_cmdTombstones.Add(cmd)) _cmdTombOrder.Enqueue(cmd);
            while (_cmdTombOrder.Count > CmdTombstoneMax)
            {
                var old = _cmdTombOrder.Dequeue();
                if (old != null) _cmdTombstones.Remove(old);
            }
        }

        /// <summary>
        /// CommandFinished 时没有 Log 身份（Execute 没运行）：
        /// 用"已不在 CommandQueue 且不是 _executingCommand"列出候选，但 r38 起**分别记录**：
        ///   · 最后一次 CheckIsValid 明确返回 false 的那条 → skipped_invalid（显式跳过）；
        ///   · 其它 → unknown_removal（未知终态；Scope 不允许 close_ready，不再自动解释成正常跳过）。
        /// 清队确认丢弃走 OnCleanupScopes 的 cleanup_dropped。只做队列成员判定，不用时间。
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
                    bool explicitSkip = ReferenceEquals(r.Cmd, _lastCheckCommand) && !_lastCheckResult;
                    string reason = explicitSkip ? "skipped_invalid" : "unknown_removal";
                    Emit("cmd_terminal_inferred", -1, -1,
                        "type=" + r.Type + " scope=" + ScopeTag(r.Scope != null ? r.Scope.Id : -1) + " reason=" + reason +
                        " lastCheck=" + (_lastCheckCommand != null ? _lastCheckCommand.GetType().Name + ":" + (_lastCheckResult ? "valid" : "invalid") : "none") +
                        " checkAge=" + (_lastCheckAt > 0 ? (CoopClock.Seconds - _lastCheckAt).ToString("0.000") : "-") +
                        (explicitSkip ? " (CheckIsValid=false，显式跳过)" : " (已不在队列且非执行中但原因不明；保留为未知终态，不当正常跳过)"));
                    OnCommandTerminal(r.Cmd, reason);
                }
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=infer_removed " + ex.Message); }
        }

        /// <summary>
        /// 清队（BattleOver/GameOver）后：只有"清队 Prefix 时还在队列、清队后已不在且非执行中"的登记命令 → cleanup_dropped；
        /// 清队前就已经不在队列的登记命令 → unknown_removal（不冒充清队丢弃）。
        /// </summary>
        private static void OnCleanupScopes(object handler, CleanupAttempt attempt)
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
                    bool wasQueuedAtPrefix = attempt != null && ContainsRef(attempt.QueueSnapshot, r.Cmd);
                    string reason = wasQueuedAtPrefix ? "cleanup_dropped" : "unknown_removal";
                    Emit("cmd_terminal_cleanup", -1, -1,
                        "type=" + r.Type + " scope=" + ScopeTag(r.Scope != null ? r.Scope.Id : -1) + " reason=" + reason +
                        " inQueueAtPrefix=" + (wasQueuedAtPrefix ? "1" : "0") +
                        (wasQueuedAtPrefix ? " (清队 Prefix 时在队列、清队后已不在且非执行中)" : " (清队前就已不在队列；不当清队丢弃)"));
                    OnCommandTerminal(r.Cmd, reason);
                }
            }
            catch (Exception ex) { Emit("scope_trace_error", -1, -1, "phase=cleanup_scopes " + ex.Message); }
        }

        // ── r38：所有 CheckIsValid 覆写的 Postfix（只记录，不改返回值）────────

        private static void AnyCheckValidPostfix(object __instance, bool __result)
        {
            if (!_enabled || __instance == null) return;
            _lastCheckCommand = __instance;
            _lastCheckResult = __result;
            _lastCheckAt = CoopClock.Seconds;
        }

        // ── r38：诊断映射/对象持有量统计（每 5 秒由 Tick 调用；也在 scope_close_ready 中输出）──

        private static string MapStats(double now)
        {
            int stale = 0;
            try
            {
                for (int i = 0; i < _liveScopes.Count; i++)
                {
                    var s = _liveScopes[i];
                    if (s == null || s.Closed) continue;
                    double age = now - s.StartedAt;
                    if (age > 60.0 && (!s.StaleWarned || now - s.LastStaleWarnAt > 120.0))
                    {
                        s.StaleWarned = true;
                        s.LastStaleWarnAt = now;
                        stale++;
                        Emit("scope_stale_warning", -1, -1,
                            "scope=" + ScopeTag(s.Id) + " root=" + s.RootType + " age=" + age.ToString("0.000") +
                            " pendingCmds=" + s.PendingCommands + " pendingTrig=" + s.PendingTriggers + " writers=" + s.ActiveWriters +
                            " pendingSend=" + s.PendingHpSend + " pendingAsync=" + s.PendingAsyncVoids +
                            " unknown=" + s.UnknownTerminals + " (仍保留：不删除、不关闭)");
                    }
                }
            }
            catch { }
            return "maps cmdRegs=" + _cmdRegs.Count + " cmdTombs=" + _cmdTombstones.Count +
                   " finishMap=" + _finishToFrame.Count + " resolveMap=" + _resolveToFrame.Count +
                   " finishTombs=" + _finishTombs.Count + " resolveTombs=" + _resolveTombs.Count +
                   " trigStack=" + _triggerStack.Count + " asyncStack=" + _asyncStack.Count + " asyncLeases=" + CountAsyncLeases() +
                   " asyncPeak=" + _asyncPeakOverall + " asyncOverlapEvents=" + _asyncOverlapEvents + " asyncAmbiguous=" + _asyncAmbiguousCount +
                   " uniLeases=" + _uniLeases.Count + " uniBegin=" + _uniLeaseBeginCount + " uniEnd=" + _uniLeaseEndCount +
                   " uniAmbiguous=" + _uniLeaseAmbiguous + " uniPeak=" + _uniPeakOverall + " uniOverlapEvents=" + _uniOverlapEvents +
                   " uniDebtTypes=" + _uniDebtModel.DebtTypeCount +
                   " uniDebtAnomalies=" + _uniDebtModel.AnomalyCount + " uniDebtRebases=" + _uniDebtModel.RebaseCount +
                   " uniTermIgnored=" + _uniTermIgnored + " uniTermHazard=" + _uniTermHazard + " uniTermFallback=" + _uniTermFallback +
                   " chooseSession=" + (_chooseSessionActive ? "#C" + _chooseSessionId : "-") +
                   " baselineStack=" + _baselineStack.Count + " writers=" + _writers.Count + " hpScopes=" + _hpEventScope.Count +
                   " hpBaselines=" + _hpEventBaseline.Count +
                   " liveScopes=" + _liveScopes.Count + " closedScopes=" + _closedScopes.Count + " openFrames=" + _open.Count +
                   " closedFrames=" + _closedSummaries.Count + " staleScopes=" + stale;
        }

        private static int CountAsyncLeases()
        {
            try
            {
                int n = 0;
                foreach (var kv in _asyncPendingByType) if (kv.Value != null) n += kv.Value.Count;
                return n;
            }
            catch { return -1; }
        }
    }
}
