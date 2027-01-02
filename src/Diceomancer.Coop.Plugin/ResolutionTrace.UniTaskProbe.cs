using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cysharp.Threading.Tasks;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// r43：UniTask Lease 的**诊断自测入口**（仅当 `DICE_COOP_UNITASK_PROBE=1` 且 ResolutionTrace 已启用时运行一次）。
    ///
    /// 目的：r42 实机 uniPeak=1（同类型多 Lease 并发从未出现）、SetException 从未触发。
    /// 这里提供可控入口，**不改任何正式同步行为**：
    ///   A. 同类型两个 Lease 真实并发：自建的 `async UniTask<int>` 状态机（与 Damage.AdjustDamage 同一个
    ///      AsyncUniTaskMethodBuilder&lt;int&gt;）两个实例同时存活 → 第 1 次 SetResult 欠账 1/2 不关，
    ///      第 2 次欠账 2 == 2 → 批量关闭（match=batch_all_done）。
    ///   B. SetException：自建状态机抛异常 → AsyncUniTaskMethodBuilder&lt;int&gt;.SetException 前缀
    ///      → 按最内层状态机帧归属 → why=unilease_terminal:exception；await 方仍收到异常（不吞）。
    ///   C. 真实游戏状态机：反射调用 `Combat.Damage.AdjustDamage(null,null,0)` / `DealDamage(null)`，
    ///      在 MoveNext 里 NullReferenceException → 真实 SetException 路径（DamageCallPrefix 创建的 Lease 被
    ///      SetException 前缀以 why=exception 释放）。null 实参在第一次解引用就抛，不改游戏状态。
    ///
    /// 本文件是诊断代码，默认关闭（环境变量没设就一行都不执行）。
    /// </summary>
    internal static partial class ResolutionTrace
    {
        private static bool _uniProbeStarted, _uniProbeDone;

        private static async UniTask<int> ProbeYieldAsync(int id, int yields)
        {
            for (int i = 0; i < yields; i++) await UniTask.Yield();
            return id;
        }

        private static async UniTask<int> ProbeThrowAsync()
        {
            await UniTask.Yield();
            throw new InvalidOperationException("r43 probe exception");
        }

        internal static void TickUniTaskProbe()
        {
            if (!_enabled || _uniProbeStarted || _uniProbeDone) return;
            if (!string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_UNITASK_PROBE"), "1", StringComparison.Ordinal)) return;
            _uniProbeStarted = true;
            try { RunUniTaskProbeAsync().Forget(); }
            catch (Exception ex)
            {
                _uniProbeDone = true;
                Emit("unitask_probe_error", -1, -1, "phase=start " + ex.GetType().Name + ":" + ex.Message);
            }
        }

        private static async UniTask RunUniTaskProbeAsync()
        {
            try
            {
                await UniTask.Delay(1200);
                Emit("unitask_probe_begin", -1, -1,
                    "note=r44 诊断自测（DICE_COOP_UNITASK_PROBE=1）：A 同类型两 Lease 并发 / B 自建 SetException / C 真实状态机 SetException / D 存活数变化→通知丢弃→teardown 兜底；不改同步行为");

                // ── A. 同类型两个 Lease 真实并发 ─────────────────────────────
                try
                {
                    Type workSm = ProbeStateMachineType("ProbeYieldAsync");
                    int l1 = NoteUniLeaseBegin("probe.ProbeYieldAsync", "<ProbeYieldAsync>d__", workSm);
                    var t1 = ProbeYieldAsync(1, 2);
                    int l2 = NoteUniLeaseBegin("probe.ProbeYieldAsync", "<ProbeYieldAsync>d__", workSm);
                    var t2 = ProbeYieldAsync(2, 8);
                    Emit("unitask_probe_concurrent_start", -1, -1,
                        "l1=#U" + l1 + " l2=#U" + l2 + " sm=" + (workSm != null ? workSm.Name : "?") +
                        " note=期望 unilease_begin liveSameType=1→2，completion 1/2→2/2，unilease_end ×2 match=batch_all_done");
                    await t1;
                    Emit("unitask_probe_concurrent_after_first", -1, -1,
                        "l1=#U" + l1 + " l2=#U" + l2 + " note=第 1 条完成后应仍有两 Lease 存活（欠账 1/2 不关）");
                    await t2;
                    Emit("unitask_probe_concurrent_done", -1, -1,
                        "l1=#U" + l1 + " l2=#U" + l2 + " note=两条同类型 Lease 都完成（应 unilease_end ×2 match=batch_all_done）");
                }
                catch (Exception ex) { Emit("unitask_probe_error", -1, -1, "phase=A " + ex.GetType().Name + ":" + ex.Message); }

                // ── B. 自建状态机 SetException ────────────────────────────────
                try
                {
                    Type throwSm = ProbeStateMachineType("ProbeThrowAsync");
                    int l3 = NoteUniLeaseBegin("probe.ProbeThrowAsync", "<ProbeThrowAsync>d__", throwSm);
                    bool caught = false; string exName = "-";
                    try { await ProbeThrowAsync(); }
                    catch (Exception ex) { caught = true; exName = ex.GetType().Name; }
                    Emit("unitask_probe_exception_observed", -1, -1,
                        "lease=#U" + l3 + " caught=" + caught + " ex=" + exName +
                        " note=自建状态机异常：应见 unilease_completion why=exception、unilease_end why=unilease_terminal:exception；await 方仍收到异常");
                }
                catch (Exception ex) { Emit("unitask_probe_error", -1, -1, "phase=B " + ex.GetType().Name + ":" + ex.Message); }

                // ── C. 真实游戏状态机 SetException（反射 + null 实参 → MoveNext 内 NRE）──
                ProbeRealStateMachineThrow("Combat.Damage", "AdjustDamage");
                ProbeRealStateMachineThrow("Combat.Damage", "DealDamage");

                // ── D. r44：存活数变化 → 完成通知被丢弃 → 延迟回收 → Scope teardown 兜底 ──────
                try
                {
                    Type workSm2 = ProbeStateMachineType("ProbeYieldAsync");
                    var s = NewScope("probe", "ProbeScope", null, "r44-deferred-reclaim");
                    int d1 = NoteUniLeaseBegin("probe.ProbeYieldAsync", "<ProbeYieldAsync>d__", workSm2);
                    var u1 = ProbeYieldAsync(11, 2);
                    int d2 = NoteUniLeaseBegin("probe.ProbeYieldAsync", "<ProbeYieldAsync>d__", workSm2);
                    var u2 = ProbeYieldAsync(12, 8);
                    BindProbeLeaseScope(d1, s); BindProbeLeaseScope(d2, s);
                    Emit("unitask_probe_reclaim_start", -1, -1,
                        "l1=#U" + d1 + " l2=#U" + d2 + " scope=" + ScopeTag(s.Id) +
                        " note=r44 延迟回收：期望 2 live 第 1 次完成欠账 1/2 不关；再起第 3 个 Lease 使 live 2→3；下一次完成通知被 rebase 丢弃；最终 3 个 Lease 全部滞留到 scope teardown 兜底");
                    await u1;
                    int d3 = NoteUniLeaseBegin("probe.ProbeYieldAsync", "<ProbeYieldAsync>d__", workSm2);
                    var u3 = ProbeYieldAsync(13, 8);
                    BindProbeLeaseScope(d3, s);
                    Emit("unitask_probe_reclaim_third_started", -1, -1,
                        "l3=#U" + d3 + " scope=" + ScopeTag(s.Id) + " note=存活数 2→3（快照仍是 2）");
                    await u2;
                    Emit("unitask_probe_reclaim_after_second", -1, -1,
                        "l2=#U" + d2 + " note=第 2 条完成：live 3 != 快照 2 → rebase 丢弃本次通知；期望此时 3 个 Lease 仍全部存活");
                    await u3;
                    Emit("unitask_probe_reclaim_before_fallback", -1, -1,
                        "l1=#U" + d1 + " l2=#U" + d2 + " l3=#U" + d3 + " scope=" + ScopeTag(s.Id) +
                        " note=3 条状态机都已完成，但 Lease 仍存活（延迟回收）；下一步由 Scope teardown 兜底");
                    CloseUniLeasesForScope(s, "probe_scope_teardown");
                    try { s.Closed = true; _liveScopes.Remove(s); } catch { }
                    Emit("unitask_probe_reclaim_done", -1, -1,
                        "scope=" + ScopeTag(s.Id) + " note=r44 兜底后应见 3 条 unilease_end why=probe_scope_teardown fallback=1，随后欠账清零");
                }
                catch (Exception ex) { Emit("unitask_probe_error", -1, -1, "phase=D " + ex.GetType().Name + ":" + ex.Message); }

                Emit("unitask_probe_done", -1, -1, "note=r43/r44 诊断自测完成");
            }
            catch (Exception ex) { Emit("unitask_probe_error", -1, -1, "phase=run " + ex.GetType().Name + ":" + ex.Message); }
            finally { _uniProbeDone = true; }
        }

        /// <summary>r44：把探针 Lease 绑到探针 Scope（仅诊断，用于演示 teardown 兜底回收）。</summary>
        private static void BindProbeLeaseScope(int leaseId, OpScope scope)
        {
            try
            {
                for (int i = 0; i < _uniLeases.Count; i++)
                {
                    if (_uniLeases[i] != null && _uniLeases[i].Id == leaseId) { _uniLeases[i].Scope = scope; return; }
                }
            }
            catch { }
        }

        private static Type ProbeStateMachineType(string methodName)
        {
            try
            {
                var ms = typeof(ResolutionTrace).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                for (int i = 0; i < ms.Length; i++)
                {
                    if (!string.Equals(ms[i].Name, methodName, StringComparison.Ordinal)) continue;
                    var attrs = ms[i].GetCustomAttributes(typeof(AsyncStateMachineAttribute), false);
                    if (attrs != null && attrs.Length > 0) return ((AsyncStateMachineAttribute)attrs[0]).StateMachineType;
                }
            }
            catch { }
            return null;
        }

        private static void ProbeRealStateMachineThrow(string typeName, string methodName)
        {
            try
            {
                Type t = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        if (a == null) continue;
                        if (!string.Equals(a.GetName().Name, "Assembly-CSharp", StringComparison.Ordinal)) continue;
                        t = a.GetType(typeName, false);
                        if (t != null) break;
                    }
                    catch { }
                }
                if (t == null) { Emit("unitask_probe_real_skip", -1, -1, typeName + " type missing"); return; }

                MethodInfo mi = null;
                var ms = t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                for (int i = 0; i < ms.Length; i++)
                {
                    if (ms[i] == null || ms[i].Name != methodName) continue;
                    mi = ms[i]; break;
                }
                if (mi == null) { Emit("unitask_probe_real_skip", -1, -1, typeName + "." + methodName + " missing"); return; }

                var ps = mi.GetParameters();
                object[] args = new object[ps.Length];
                for (int i = 0; i < args.Length; i++)
                    args[i] = ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null;

                object ret = mi.Invoke(null, args);
                bool observed = false; string exName = "-";
                if (ret != null)
                {
                    var at = ret.GetType().GetMethod("GetAwaiter", Type.EmptyTypes);
                    if (at != null)
                    {
                        object aw = at.Invoke(ret, null);
                        var gr = aw.GetType().GetMethod("GetResult", Type.EmptyTypes);
                        try { if (gr != null) gr.Invoke(aw, null); }
                        catch (Exception ex) { observed = true; exName = ex.GetType().Name; }
                    }
                }
                Emit("unitask_probe_real_exception_observed", -1, -1,
                    "method=" + methodName + " observed=" + observed + " ex=" + exName +
                    " note=真实状态机 SetException 路径（DamageCallPrefix 建 Lease → SetException 前缀按最内层状态机帧 why=exception 释放）");
            }
            catch (Exception ex) { Emit("unitask_probe_real_error", -1, -1, methodName + " " + ex.GetType().Name + ":" + ex.Message); }
        }
    }
}
