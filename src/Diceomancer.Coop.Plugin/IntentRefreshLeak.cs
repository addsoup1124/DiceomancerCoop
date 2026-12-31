using System;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 敌人意图的「refresh 队列」清账器：把指向已销毁意图的委托从
    /// <c>GameManager.CommandCleanTickEvent</c> / <c>RollNumberManager.OnStartChooseAndChangeNumber</c>
    /// 上摘掉。
    ///
    /// ── 根因（全部来自真实 IL，`py -3 tools/ildump.py build/acs.dll …`）──────
    /// 1. `EnemyIntentionBase::Initialize`（async，`&lt;Initialize&gt;d__31::MoveNext`）在
    ///    **`await SetDescribe()` 之后**才注册回调：
    ///    <code>
    ///    IL_01AB ldloc.1; ldsfld GameManager::Instance; newobj Action::.ctor(ldvirtftn CommandClearRefresh)
    ///    IL_01B6 callvirt GameManager::add_CommandCleanTickEvent
    ///    </code>
    /// 2. 游戏自己完整的收尾只有一条路 `IntentionRemove`（`&lt;IntentionRemove&gt;d__50::MoveNext`）：
    ///    <code>
    ///    isRemoved=true → intentionOwnerEnemy.RemoveIntention(this) → DOScale(0,0.2) → await
    ///    → (intentionType 0/1) TriggerManager.UnregisterTriggerTarget(triggerTargetInfo, Action(IntentionTriggered))
    ///    → GameManager.CommandCleanTickEvent -= Action(CommandClearRefresh)
    ///    → Destroy(gameObject)
    ///    </code>
    /// 3. `Combat.Enemy.CharacterEnemy::RemoveIntention` 的 IL **只有**
    ///    `enemyIntentions.Remove(arg1); ret` —— 不解绑、不销毁、不置 isRemoved。
    /// 4. 我们（`EnemySync.ClearIntentions` / `KillIntentionObject` / `SweepOrphanIntentions`）
    ///    走的正是 3 + 自己 `Destroy`，完全绕过 2。于是：
    ///    - `OnDestroy` 虽然会 `-=`，但如果 `Initialize` 的续体在**我们 Destroy 之后**才跑完，
    ///      它照样把一条委托挂到 `GameManager` 上，而 OnDestroy 不会再跑第二次 → 永久残留；
    ///      这种"建了一半/已销毁"的意图，`intentionVisualLinker` 是 null 或"假 null"。
    /// 5. 命令清理阶段：`CommandCleanTick` → `DispatchRefreshEvents`（**没有任何 try/catch**，
    ///    见 IL：直接 `callvirt Action::Invoke`）→ `CommandClearRefresh` → `target==0` 分支
    ///    `callvirt HideEstimatedDamage` → `ldfld intentionVisualLinker` →
    ///    `ldfld combatEstDamagePreviewUI` → `callvirt get_transform`，**一个 null 检查都没有**
    ///    → NullReferenceException 直穿命令清理 → 整局崩/房间被踢（用户贴的栈）。
    ///
    /// ── 修法 ────────────────────────────────────────────────────────────
    /// 1. <see cref="Detach"/>：销毁意图前**同步**把它从上面两个事件里摘掉，并把 `isRemoved`
    ///    置真（让游戏后续任何 `<c>IntentionRemove</c>` 直接早退），顺带尽力反注册
    ///    TriggerManager 的 trigger target（type 0/1 才注册过）。
    /// 2. <see cref="Tick"/>：每 0.5 秒扫一遍这两个事件，把 **Target 已是 Unity 假 null**
    ///    的委托摘掉 —— 兜住"Initialize 续体在我们 Destroy 之后才注册"的竞态窗口。
    ///
    /// 为什么不会影响原版正常战斗：两件事都只动「目标对象已经被销毁」或「调用方明确告诉我们要
    /// 扔掉这条意图」的条目；原版正常意图的 Target 永远活着，扫不到也摘不到。另外
    /// `DICEOMANCER_COOP_INTENT_GUARD=0` 可以整体关掉。
    /// </summary>
    internal static class IntentRefreshLeak
    {
        // ── 环境开关（出问题时一键关掉，不用重编译）─────────────────
        private const string EnvKey = "DICEOMANCER_COOP_INTENT_GUARD";
        private static bool _enabled = true;
        private static bool _enabledRead;

        /// <summary>守卫总开关（默认开；环境变量 `DICEOMANCER_COOP_INTENT_GUARD=0` 关）。</summary>
        internal static bool Enabled
        {
            get
            {
                if (!_enabledRead)
                {
                    _enabledRead = true;
                    try
                    {
                        string v = Environment.GetEnvironmentVariable(EnvKey);
                        if (v != null)
                        {
                            v = v.Trim();
                            _enabled = !(v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                                         v.Equals("off", StringComparison.OrdinalIgnoreCase));
                        }
                    }
                    catch { }
                }
                return _enabled;
            }
        }

        internal static int Detached { get; private set; }
        internal static int Swept { get; private set; }

        private static bool _resolved;

        private static FieldInfo _tickF;          // Utilities.GameManager.CommandCleanTickEvent (Action)
        private static FieldInfo _rollF;          // RollNumber.RollNumberManager.OnStartChooseAndChangeNumber
        private static Func<object> _gmInstance;  // GameManager.Instance
        private static Func<object> _rollInstance;
        private static Func<object> _triggerInstance;  // Trigger.TriggerManager.Instance

        private static Type _baseT;
        private static FieldInfo _isRemovedF;
        private static FieldInfo _launchF;          // EnemyIntentionBase.intentionLaunchInfo
        private static FieldInfo _launchTypeF;      // IntentionLaunchInfo.intentionType
        private static FieldInfo _launchTriggerF;   // IntentionLaunchInfo.triggerTargetInfo
        private static MethodInfo _unregTriggerM;   // TriggerManager.UnregisterTriggerTarget

        private static int _loggedDetach;
        private static int _loggedSweep;
        private static float _lastLogAt = -100f;
        private static float _nextSweep;

        private const BindingFlags AnyInstance =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private const BindingFlags AnyStatic =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        internal static void Install()
        {
            Resolve();
            if (_tickF == null)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][意图] 找不到 GameManager.CommandCleanTickEvent，意图 refresh 清账器关闭");
                return;
            }
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][意图] ✔ refresh 清账器就绪：销毁意图前同步解绑 CommandCleanTickEvent" +
                (_rollF != null ? " + OnStartChooseAndChangeNumber" : "") +
                (_unregTriggerM != null ? " + trigger target" : "") +
                "；每 0.5 秒扫一次死委托（开关 " + EnvKey + "）");
        }

        private static void Resolve()
        {
            if (_resolved) return;
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return;

                var gmT = asm.GetType("Utilities.GameManager");
                var rollT = asm.GetType("RollNumber.RollNumberManager");
                var trigT = asm.GetType("Trigger.TriggerManager");
                _baseT = asm.GetType("Combat.Enemy.EnemyIntention.EnemyIntentionBase");
                var launchT = asm.GetType("Combat.Enemy.EnemyIntention.IntentionLaunchInfo");

                if (gmT == null || _baseT == null) return;   // 下次 Tick 再试

                _tickF = gmT.GetField("CommandCleanTickEvent", AnyStatic | AnyInstance);
                _gmInstance = InstanceGetter(gmT);

                if (rollT != null)
                {
                    _rollF = rollT.GetField("OnStartChooseAndChangeNumber", AnyStatic | AnyInstance);
                    _rollInstance = InstanceGetter(rollT);
                }

                _isRemovedF = _baseT.GetField("isRemoved", AnyInstance);
                _launchF = _baseT.GetField("intentionLaunchInfo", AnyInstance);
                if (launchT != null)
                {
                    _launchTypeF = launchT.GetField("intentionType", AnyInstance);
                    _launchTriggerF = launchT.GetField("triggerTargetInfo", AnyInstance);
                }

                if (trigT != null)
                {
                    _triggerInstance = InstanceGetter(trigT);
                    _unregTriggerM = trigT.GetMethod("UnregisterTriggerTarget", AnyInstance);
                }

                _resolved = _tickF != null;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][意图] 清账器解析失败：" + e.Message);
            }
        }

        /// <summary>取单例访问器：`Instance` 优先静态字段，其次静态属性。</summary>
        private static Func<object> InstanceGetter(Type t)
        {
            var f = t.GetField("Instance", AnyStatic);
            if (f != null) return () => { try { return f.GetValue(null); } catch { return null; } };

            var p = t.GetProperty("Instance", AnyStatic);
            if (p != null && p.GetIndexParameters().Length == 0)
                return () => { try { return p.GetValue(null, null); } catch { return null; } };

            return null;
        }

        // ── 对外：销毁前同步解绑 ────────────────────────────────────

        /// <summary>
        /// 我们马上要销毁这条意图：先把它的 refresh / roll-number / trigger 注册全部摘掉，
        /// 再把 `isRemoved` 置真。**必须在 Destroy 之前调用**（Destroy 是帧末延迟销毁，
        /// 迟了就会漏掉本帧新挂上的委托）。
        /// </summary>
        internal static void Detach(object intention)
        {
            if (!Enabled || intention == null) return;
            Resolve();
            if (_tickF == null) return;

            try
            {
                int n = 0;
                object gm = _gmInstance?.Invoke();
                n += Prune(gm, _tickF, d => SameTarget(d, intention));

                if (_rollF != null)
                {
                    object roll = _rollInstance?.Invoke();
                    n += Prune(roll, _rollF, d => SameTarget(d, intention));
                }

                TryUnregisterTrigger(intention);

                if (_isRemovedF != null && _isRemovedF.FieldType == typeof(bool))
                {
                    // 让游戏自己的 IntentionRemove 早退：我们已经替它做完了收尾
                    _isRemovedF.SetValue(intention, true);
                }

                if (n > 0)
                {
                    Detached += n;
                    Log("[Coop][意图] 销毁前解绑：摘掉 " + n + " 条指向该意图的委托（累计 " + Detached + " 条）");
                }
            }
            catch (Exception e)
            {
                Log("[Coop][意图] 解绑失败（不影响销毁）：" + e.Message);
            }
        }

        // ── 对外：每帧（内部 0.5 秒节流）扫死委托 ────────────────────

        /// <summary>
        /// 兜住 `Initialize` 续体在我们 Destroy **之后**才注册的竞态：把 Target 已经被销毁的
        /// 委托从事件里摘掉。原版正常意图 Target 都活着，一条都扫不到。
        /// </summary>
        internal static void Tick()
        {
            if (!Enabled) return;
            float now = (float)CoopClock.Seconds;
            if (now < _nextSweep) return;
            _nextSweep = now + 0.5f;

            Resolve();
            if (_tickF == null) return;

            try
            {
                int n = 0;
                n += Prune(_gmInstance?.Invoke(), _tickF, IsDeadTarget);
                if (_rollF != null) n += Prune(_rollInstance?.Invoke(), _rollF, IsDeadTarget);

                if (n > 0)
                {
                    Swept += n;
                    Log("[Coop][意图] 清掉 " + n + " 条指向已销毁意图的残留委托（累计 " + Swept +
                        " 条）—— 这就是「结束回合」NRE 的来源");
                }
            }
            catch (Exception e)
            {
                Log("[Coop][意图] 扫残留委托失败：" + e.Message);
            }
        }

        // ── 内部 ───────────────────────────────────────────────────

        private static bool SameTarget(Delegate d, object intention)
        {
            var t = d?.Target;
            return t != null && ReferenceEquals(t, intention);
        }

        /// <summary>Target 是 Unity 对象、但已经被销毁（Unity 假 null）。</summary>
        private static bool IsDeadTarget(Delegate d)
        {
            var t = d?.Target;
            if (t == null) return false;                 // 静态委托不归我们管
            if (!(t is UnityEngine.Object uo)) return false;
            // 注意：这里必须直接问 `uo == null`（Unity 重载过的那个）。写成
            // `uo != null && uo == null` 会永远是 false —— 第一个比较已经是"活没活"的判断了。
            return uo == null;
        }

        /// <summary>摘掉事件里所有满足条件的委托；返回摘掉几条。</summary>
        private static int Prune(object owner, FieldInfo f, Func<Delegate, bool> drop)
        {
            if (owner == null || f == null || drop == null) return 0;

            Delegate cur;
            try { cur = f.GetValue(owner) as Delegate; }
            catch { return 0; }
            if (cur == null) return 0;

            Delegate[] list;
            try { list = cur.GetInvocationList(); }
            catch { return 0; }

            Delegate keep = null;
            int removed = 0;
            foreach (var d in list)
            {
                if (d == null) continue;
                bool dropIt;
                try { dropIt = drop(d); } catch { dropIt = false; }
                if (dropIt) { removed++; continue; }
                keep = keep == null ? d : Delegate.Combine(keep, d);
            }

            if (removed == 0) return 0;

            try { f.SetValue(owner, keep); }
            catch (Exception e)
            {
                Log("[Coop][意图] 写回事件失败（已放弃本次清理）：" + e.Message);
                return 0;
            }
            return removed;
        }

        /// <summary>
        /// 尽力反注册 TriggerManager 的 trigger target（只有 intentionType 0/1 注册过）。
        /// 等价于 `IntentionRemove` 里那句 `UnregisterTriggerTarget(triggerTargetInfo, Action(IntentionTriggered))`。
        /// 任何一步对不上就安静放弃 —— 这条只是锦上添花，不该拖累主流程。
        /// </summary>
        private static void TryUnregisterTrigger(object intention)
        {
            if (_unregTriggerM == null || _launchF == null ||
                _launchTypeF == null || _launchTriggerF == null || _triggerInstance == null)
                return;

            try
            {
                object launch = _launchF.GetValue(intention);
                if (launch == null) return;

                object typeObj = _launchTypeF.GetValue(launch);
                int type = typeObj == null ? -1 : Convert.ToInt32(typeObj);
                if (type != 0 && type != 1) return;

                object info = _launchTriggerF.GetValue(launch);
                if (info == null) return;

                object mgr = _triggerInstance();
                if (mgr == null) return;

                var ps = _unregTriggerM.GetParameters();
                if (ps.Length != 2) return;

                var mi = intention.GetType().GetMethod("IntentionTriggered", AnyInstance);
                if (mi == null) return;

                Delegate del;
                try { del = Delegate.CreateDelegate(ps[1].ParameterType, intention, mi); }
                catch { return; }

                _unregTriggerM.Invoke(mgr, new object[] { info, del });
            }
            catch
            {
                // 意图可能是"半初始化"的（triggerTargetInfo 还没写），这里失败完全正常
            }
        }

        private static void Log(string msg)
        {
            if (CoopClock.Seconds - _lastLogAt < 6f) return;
            _lastLogAt = (float)CoopClock.Seconds;
            DiceCoopPlugin.Log?.LogInfo(msg);
        }
    }
}
