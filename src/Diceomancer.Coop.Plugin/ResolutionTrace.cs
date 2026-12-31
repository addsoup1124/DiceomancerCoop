using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 第二轮架构定案的第一步：**只做诊断、不改同步行为**的 ResolutionTrace。
    /// 开 DICE_COOP_RESOLUTION_TRACE=1 才启用；日志前缀 `[Coop][追踪]`。
    ///
    /// 要回答的三个事实问题（见 docs/ARCH-REVIEW-FOLLOWUP.md / GPT 第二轮回复）：
    ///  1. 一次 CommandResolveCard 的边界在哪：Execute 开始 → CardResolveAndCardFeedback 完成
    ///     （正常路径以 `new CommandCardFinish(...)` 为完成标记，它在 await CardResolveAndCardFeedback() 之后）
    ///     → 反制早退分支（CommandCardFinish 不会构造，这里以 CardBeenCountered 前缀近似关闭）；
    ///  2. HP 设值 / 伤害批次是否都在该窗口内产生；有没有窗口外的共享写入（骰子、遗物、敌方回合、能力牌）；
    ///  3. 房主 EnemySync.Tick 的全量快照是否会在窗口内/外发送并与 HP 写入交错（Active 期间禁止覆盖的依据）。
    ///
    /// 注意：这是近似追踪，不是最终事务。async 方法在 Harmony 上的 Postfix 不代表完成，
    /// 这里用游戏代码里位于 await 之后的同步调用点（CommandCardFinish 构造）作为完成标记。
    /// </summary>
    internal static class ResolutionTrace
    {
        private static bool _enabled;
        private static FieldInfo _cardField;
        private static int _nextId;
        private static readonly List<Frame> _stack = new List<Frame>();
        private static int _encounterGen;
        private static int _lastNode = int.MinValue;
        private static bool _encounterClosed = true;
        private static string _encounterLabel = "?";

        private sealed class Frame
        {
            public int Id, Parent;
            public object Card;
            public string CardName;
            public double Start;
            public int HpOps, ControlSends;
            public bool FeedbackDone;
            public bool FinishExecuteStarted;
            public bool FinishCreated, FinishRunning, FinishCompleted, FinishCancelled;
            public bool Countered;
            public string Encounter = "?";
        }

        internal static bool Enabled => _enabled;

        internal static void Install(Harmony harmony)
        {
            try
            {
                if (!string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_RESOLUTION_TRACE"), "1", StringComparison.Ordinal))
                    return;

                var asm = StaticReferences.GameAssembly();
                if (asm == null) return;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var resolveT = StaticReferences.CommandResolveCardType ?? asm.GetType("Command.CommandResolveCard", false);
                var finishT = asm.GetType("Command.CommandCardFinish", false);
                var self = typeof(ResolutionTrace);
                int patched = 0;

                if (resolveT != null)
                {
                    _cardField = resolveT.GetField("_card", Any);
                    var valid = resolveT.GetMethod("CheckIsValid", Any, null, Type.EmptyTypes, null);
                    if (valid != null)
                    {
                        harmony.Patch(valid, postfix: new HarmonyMethod(self.GetMethod(nameof(CheckValidPostfix), BindingFlags.NonPublic | BindingFlags.Static)));
                        patched++;
                    }
                    var exec = resolveT.GetMethod("Execute", Any, null, Type.EmptyTypes, null);
                    if (exec != null)
                    {
                        harmony.Patch(exec, prefix: new HarmonyMethod(self.GetMethod(nameof(ExecutePrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                        patched++;
                    }
                    var countered = resolveT.GetMethod("CardBeenCountered", Any, null, Type.EmptyTypes, null);
                    if (countered != null)
                    {
                        harmony.Patch(countered, prefix: new HarmonyMethod(self.GetMethod(nameof(CounteredPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                        patched++;
                    }
                }
                if (finishT != null)
                {
                    var ctors = finishT.GetConstructors(Any);
                    if (ctors.Length > 0)
                    {
                        harmony.Patch(ctors[0], prefix: new HarmonyMethod(self.GetMethod(nameof(FinishCtorPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                        patched++;
                    }
                    var finishExec = finishT.GetMethod("Execute", Any, null, Type.EmptyTypes, null);
                    if (finishExec != null)
                    {
                        harmony.Patch(finishExec, prefix: new HarmonyMethod(self.GetMethod(nameof(FinishExecutePrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                        patched++;
                    }
                }
                // CardManager.CardUsed 对 Casted 牌的最后一步：TriggerManager.AddTrigger("CastCardFinished")
                var triggerBaseT = asm.GetType("Trigger.TriggerBase", false);
                var triggerMgrT = asm.GetType("Trigger.TriggerManager", false);
                var addTrigger = triggerBaseT == null ? null : triggerMgrT?.GetMethod("AddTrigger", Any, null, new[] { triggerBaseT }, null);
                if (addTrigger != null)
                {
                    harmony.Patch(addTrigger, prefix: new HarmonyMethod(self.GetMethod(nameof(TriggerAddPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                    patched++;
                }
                // 命令完成的统一同步标记：ExecuteNewCommand 在 await Execute() 之后 → CommandQueue.Remove → CommandFinished
                var pchT = asm.GetType("Command.PlayerCommandHandler", false);
                var finishedM = pchT?.GetMethod("CommandFinished", Any, null, Type.EmptyTypes, null);
                if (finishedM != null)
                {
                    harmony.Patch(finishedM, postfix: new HarmonyMethod(self.GetMethod(nameof(CommandFinishedPostfix), BindingFlags.NonPublic | BindingFlags.Static)));
                    patched++;
                }
                // 战斗收尾清队列：只取消仍在队列里、尚未执行的 CommandCardFinish（正在执行的保留）
                var boClean = pchT?.GetMethod("BattleOverResolveAndCleanAllCommand", Any, null, Type.EmptyTypes, null);
                if (boClean != null)
                {
                    harmony.Patch(boClean, prefix: new HarmonyMethod(self.GetMethod(nameof(BattleOverCleanupPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                    patched++;
                }
                var goClean = pchT?.GetMethod("GameOverAndCleanAllCommand", Any, null, Type.EmptyTypes, null);
                if (goClean != null)
                {
                    harmony.Patch(goClean, prefix: new HarmonyMethod(self.GetMethod(nameof(GameOverCleanupPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                    patched++;
                }
                // Win() 入口：记录 Encounter 终止时刻；不在这里取消 Finish（等收尾确认）
                var bmT = asm.GetType("Combat.BattleWorld.BattleManager", false);
                var winM = bmT?.GetMethod("Win", Any, null, Type.EmptyTypes, null);
                if (winM != null)
                {
                    harmony.Patch(winM, prefix: new HarmonyMethod(self.GetMethod(nameof(WinPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                    patched++;
                }
                _enabled = patched > 0;
                DiceCoopPlugin.Log?.LogInfo("[Coop][追踪] ResolutionTrace " + (_enabled ? "已启用（" + patched + " 个挂点，仅诊断）" : "未找到挂点，未启用"));
            }
            catch (Exception ex)
            {
                _enabled = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop][追踪] ResolutionTrace 安装失败：" + ex.Message);
            }
        }

        private static int CurrentId { get { return _stack.Count > 0 ? _stack[_stack.Count - 1].Id : -1; } }
        private static int CurrentParent { get { return _stack.Count > 0 ? _stack[_stack.Count - 1].Parent : -1; } }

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

        // ── 挂点 ──────────────────────────────────────────────

        private static void CheckValidPostfix(object __instance, bool __result)
        {
            if (!_enabled) return;
            Emit("check_valid", CurrentId, CurrentParent, "card=" + NameOf(CardOf(__instance)) + " valid=" + (__result ? "1" : "0"));
        }

        private static void ExecutePrefix(object __instance)
        {
            if (!_enabled) return;
            EnsureEncounter();
            // 清理超过 20 秒仍未关的残帧（反制/被跳过/异常路径的近似处理）
            double now = CoopClock.Seconds;
            for (int i = _stack.Count - 1; i >= 0; i--)
                if (now - _stack[i].Start > 20.0) _stack.RemoveAt(i);

            var card = CardOf(__instance);
            var f = new Frame
            {
                Id = ++_nextId, Parent = CurrentId, Card = card, CardName = NameOf(card), Start = now
                , Encounter = _encounterLabel
            };
            _stack.Add(f);
            Emit("execute_start", f.Id, f.Parent, "card=" + f.CardName + " enc=" + f.Encounter);
        }

        private static void CounteredPrefix(object __instance)
        {
            if (!_enabled) return;
            var card = CardOf(__instance);
            int idx = FindFrame(card);
            int id = idx >= 0 ? _stack[idx].Id : CurrentId;
            Emit("countered_start", id, idx >= 0 ? _stack[idx].Parent : CurrentParent,
                "card=" + NameOf(card) + " enc=" + (idx >= 0 ? _stack[idx].Encounter : _encounterLabel)
                + (idx >= 0 ? " dur=" + (CoopClock.Seconds - _stack[idx].Start).ToString("0.000") : ""));
            if (idx >= 0) _stack[idx].Countered = true;   // 不在这里弹出：等 CommandFinished 统一收尾
        }

        // CommandCardFinish 的构造位于 `await CardResolveAndCardFeedback()` 之后（正常路径的唯一完成标记）
        private static void FinishCtorPrefix(object[] __args)
        {
            if (!_enabled) return;
            object card = __args != null && __args.Length > 0 ? __args[0] : null;
            int idx = FindFrame(card);
            if (idx >= 0)
            {
                var f = _stack[idx];
                f.FeedbackDone = true;
                f.FinishCreated = true;
                Emit("feedback_complete", f.Id, f.Parent,
                    "card=" + f.CardName + " enc=" + f.Encounter + " dur=" + (CoopClock.Seconds - f.Start).ToString("0.000") +
                    " hpOps=" + f.HpOps + " controlSends=" + f.ControlSends + " finish=created");
            }
            else
            {
                Emit("feedback_complete", CurrentId, CurrentParent, "card=" + NameOf(card) + " (无对应 execute_start)");
            }
        }

        private static void FinishExecutePrefix(object __instance)
        {
            if (!_enabled) return;
            int idx = FindFeedbackFrame();
            if (idx >= 0) { _stack[idx].FinishExecuteStarted = true; _stack[idx].FinishRunning = true; }
            Emit("finish_execute_start", idx >= 0 ? _stack[idx].Id : CurrentId, idx >= 0 ? _stack[idx].Parent : CurrentParent,
                "card=" + (idx >= 0 ? _stack[idx].CardName : "?") + " enc=" + (idx >= 0 ? _stack[idx].Encounter : _encounterLabel));
        }

        // CardManager.CardUsed 对 Casted 牌的最后一步（放牌堆/耗竭等 await 之后）——只是内部里程碑，不是统一完成标记。
        private static void TriggerAddPrefix(object[] __args)
        {
            if (!_enabled || __args == null || __args.Length == 0 || __args[0] == null) return;
            try
            {
                var trig = __args[0];
                var tt = trig.GetType();
                var name = tt.GetField("TriggerName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(trig) as string
                           ?? tt.GetProperty("TriggerName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(trig) as string;
                if (!string.Equals(name, "CastCardFinished", StringComparison.Ordinal)) return;
                int idx = FindRunningOrFeedbackFrame();
                Emit("card_used_trigger", idx >= 0 ? _stack[idx].Id : CurrentId, idx >= 0 ? _stack[idx].Parent : CurrentParent,
                    "card=" + (idx >= 0 ? _stack[idx].CardName : "?") +
                    " enc=" + (idx >= 0 ? _stack[idx].Encounter : _encounterLabel) +
                    (idx >= 0 && _stack[idx].FinishRunning ? " finishRunning=1" : ""));
            }
            catch { }
        }

        // ExecuteNewCommand 在 await Execute() 完成、CommandQueue.Remove 之后同步调用 CommandFinished()
        // ——这才是 CommandCardFinish.Execute 异步最终完成的统一标记。
        private static void CommandFinishedPostfix()
        {
            if (!_enabled) return;
            for (int i = _stack.Count - 1; i >= 0; i--)
            {
                var f = _stack[i];
                if (f.FinishRunning && !f.FinishCompleted)
                {
                    f.FinishCompleted = true;
                    Emit("finish_complete", f.Id, f.Parent,
                        "card=" + f.CardName + " enc=" + f.Encounter +
                        " dur=" + (CoopClock.Seconds - f.Start).ToString("0.000") +
                        " hpOps=" + f.HpOps + " controlSends=" + f.ControlSends);
                    _stack.RemoveAt(i);
                    return;
                }
            }
            // 反制/无 Finish 的来源：CommandResolveCard 命令结束即 resolver 终止
            for (int i = _stack.Count - 1; i >= 0; i--)
            {
                var f = _stack[i];
                if (!f.FinishCreated)
                {
                    Emit("resolver_complete_no_finish", f.Id, f.Parent,
                        "card=" + f.CardName + " enc=" + f.Encounter +
                        " countered=" + (f.Countered ? "1" : "0") +
                        " dur=" + (CoopClock.Seconds - f.Start).ToString("0.000"));
                    _stack.RemoveAt(i);
                    return;
                }
            }
        }

        private static void WinPrefix(object __instance)
        {
            if (!_enabled) return;
            Emit("win_entered", CurrentId, CurrentParent, "enc=" + _encounterLabel + " openFrames=" + _stack.Count);
            _encounterClosed = true;
        }

        private static void BattleOverCleanupPrefix(object __instance) { CleanupQueuedFinishes(__instance, "battle_over_cleanup"); }

        private static void GameOverCleanupPrefix(object __instance) { CleanupQueuedFinishes(__instance, "gameover_cleanup"); }

        // 战斗收尾清队列前缀：只把“仍在 CommandQueue 且不是当前执行命令”的 CommandCardFinish 视为
        // 已确认弃置（Cancelled）；正在执行的 Finish（_executingCommand）保留 Running，必须等它自然完成。
        private static void CleanupQueuedFinishes(object handler, string reason)
        {
            if (!_enabled || handler == null) return;
            try
            {
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var t = handler.GetType();
                var q = t.GetField("CommandQueue", Any)?.GetValue(handler) as System.Collections.IList;
                var executing = t.GetField("_executingCommand", Any)?.GetValue(handler);
                int queuedFinishes = 0, cancelled = 0, runningFinishes = 0;
                if (q != null)
                {
                    foreach (var cmd in q)
                    {
                        if (cmd == null || !string.Equals(cmd.GetType().Name, "CommandCardFinish", StringComparison.Ordinal)) continue;
                        queuedFinishes++;
                        if (ReferenceEquals(cmd, executing))
                        {
                            runningFinishes++;
                            Emit("finish_keep_running", CurrentId, CurrentParent, "reason=" + reason + " enc=" + _encounterLabel);
                            continue;
                        }
                        for (int i = 0; i < _stack.Count; i++)
                        {
                            var f = _stack[i];
                            if (f.FinishCreated && !f.FinishRunning && !f.FinishCompleted && !f.FinishCancelled)
                            {
                                f.FinishCancelled = true;
                                Emit("finish_cancelled", f.Id, f.Parent,
                                    "card=" + f.CardName + " enc=" + f.Encounter + " reason=" + reason +
                                    " dur=" + (CoopClock.Seconds - f.Start).ToString("0.000") + " hpOps=" + f.HpOps);
                                _stack.RemoveAt(i);
                                cancelled++;
                                break;
                            }
                        }
                    }
                }
                Emit(reason, CurrentId, CurrentParent,
                    "queuedFinishes=" + queuedFinishes + " running=" + runningFinishes + " cancelled=" + cancelled +
                    " enc=" + _encounterLabel);
                _encounterClosed = true;
            }
            catch (Exception ex) { Emit("cleanup_error", CurrentId, CurrentParent, ex.Message); }
        }

        private static void EnsureEncounter()
        {
            int node = -1;
            try { node = PresenceSync.LocalNodeIndex(); } catch { }
            if (_encounterClosed || node != _lastNode || _encounterLabel == "?")
            {
                _encounterGen++;
                _lastNode = node;
                _encounterClosed = false;
                _encounterLabel = (node >= 0 ? node.ToString() : "?") + "#" + _encounterGen;
            }
        }

        private static int FindRunningOrFeedbackFrame()
        {
            for (int i = _stack.Count - 1; i >= 0; i--)
                if (_stack[i].FinishRunning && !_stack[i].FinishCompleted) return i;
            return FindFeedbackFrame();
        }

        private static int FindFeedbackFrame()
        {
            for (int i = _stack.Count - 1; i >= 0; i--)
                if (_stack[i].FeedbackDone && !_stack[i].FinishRunning && !_stack[i].FinishCompleted && !_stack[i].FinishCancelled) return i;
            return -1;
        }

        private static int FindFrame(object card)
        {
            if (card == null) return -1;
            for (int i = _stack.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_stack[i].Card, card)) return i;
            return -1;
        }

        // ── 由同步/请求代码调用的记录点 ─────────────────────────

        internal static void NoteRequest(string what, CommandPlayAction action, bool host)
        {
            if (!_enabled || action == null) return;
            Emit("request_" + what, CurrentId, CurrentParent,
                "req=" + action.ReqId + " cardId=" + action.CardId + " hand=" + action.HandIndex + " host=" + (host ? "1" : "0"));
        }

        internal static void NoteControlSend(object action)
        {
            if (!_enabled || action == null || _stack.Count == 0) return;
            var f = _stack[_stack.Count - 1];
            f.ControlSends++;
            Emit("control_send_in_resolve", f.Id, f.Parent, "type=" + action.GetType().Name);
        }

        internal static void NoteHostSnapshot(EnemyStateAction act)
        {
            if (!_enabled || act == null) return;
            Emit("host_snapshot_send", CurrentId, CurrentParent,
                "len=" + (act.Text == null ? 0 : act.Text.Length) + " inResolve=" + (_stack.Count > 0 ? "1" : "0"));
        }

        internal static void NoteHpDeltaBatch(int enemyId, int[] sections, int[] deltas, string cause)
        {
            if (!_enabled || sections == null || deltas == null) return;
            var f = _stack.Count > 0 ? _stack[_stack.Count - 1] : null;
            if (f != null) f.HpOps++;
            var sb = new System.Text.StringBuilder();
            int n = Math.Min(sections.Length, deltas.Length);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(';');
                sb.Append(sections[i]).Append(':').Append(deltas[i]);
            }
            Emit("hp_delta_batch_sent", f != null ? f.Id : CurrentId, f != null ? f.Parent : CurrentParent,
                "enemy=" + enemyId + " deltas=" + sb + " cause=" + (cause ?? ""));
        }

        internal static void NoteHpSetSent(int enemyId, int section, int value)
        {
            if (!_enabled) return;
            var f = _stack.Count > 0 ? _stack[_stack.Count - 1] : null;
            if (f != null) f.HpOps++;
            Emit("hp_set_sent", f != null ? f.Id : CurrentId, f != null ? f.Parent : CurrentParent,
                "enemy=" + enemyId + " section=" + section + " value=" + value);
        }

        internal static void NoteHpApply(string kind, int fromPeer, int enemyId, int count)
        {
            if (!_enabled) return;
            Emit("hp_apply_in_window", CurrentId, CurrentParent,
                "kind=" + kind + " from=" + fromPeer + " enemy=" + enemyId + " n=" + count);
        }
    }
}
