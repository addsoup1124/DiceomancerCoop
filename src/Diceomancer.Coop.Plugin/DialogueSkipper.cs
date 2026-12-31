using System;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 立绘对话（TachiEDialogue）要玩家一句一句点才结束，挡住整张地图。
    ///
    /// **关键事实（IL 实测）**：`TachiEDialogueManager.Initialize(so, tcs)` 干的事是
    /// `Object.Instantiate(tachiEDialogueBuilder, canvas)` —— 它**克隆**一份 builder，
    /// 完成信号 `_dialogueCompleteTcs` 存在**克隆体**上，管理器那个字段永远指向预制体（tcs 恒为 null）。
    /// 所以要在场景里找「tcs 不为空的 builder 实例」，再调它的 `EndDialogueScene()`
    /// （= `TrySetResult(true)` + `Destroy(gameObject)` + 记录已读，正是玩家点完最后一句的效果）。
    /// </summary>
    internal static class DialogueSkipper
    {
        private static bool _resolved;
        private static bool _failed;

        private static Type _mgrT;
        private static Type _builderT;
        private static FieldInfo _instF;
        private static FieldInfo _tcsF;
        private static MethodInfo _endM;
        private static MethodInfo _setResultM;

        private static float _next;
        private static int _count;
        private const int MaxSkips = 400;

        internal static int Skipped => _count;

        private static void Resolve()
        {
            if (_resolved || _failed) return;
            try
            {
                var asm = StaticReferences.GameAssembly();
                _mgrT = asm.GetType("TachiEDialogue.TachiEDialogueManager");
                _builderT = asm.GetType("TachiEDialogue.TachiEDialogueBuilder");
                if (_builderT == null) { _failed = true; return; }

                _tcsF = _builderT.GetField("_dialogueCompleteTcs",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _endM = _builderT.GetMethod("EndDialogueScene",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_mgrT != null)
                {
                    _instF = _mgrT.GetField("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }

                _resolved = true;
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][对话] 解析失败：" + ex.Message);
            }
        }

        internal static bool Ready => _resolved && !_failed && _tcsF != null && _endM != null;

        /// <summary>找正在等玩家点击的那个 builder 实例（tcs 非空），没有就返回 null。</summary>
        private static object Live()
        {
            Resolve();
            if (!Ready) return null;
            try
            {
                var all = UnityEngine.Object.FindObjectsOfType(_builderT);
                if (all == null) return null;
                object partial = null;
                for (int i = 0; i < all.Length; i++)
                {
                    var b = all[i];
                    if (b == null) continue;
                    var tcs = _tcsF.GetValue(b);
                    if (tcs == null) continue;
                    // 已经完成的先排除，否则会一直判成"忙"
                    var task = tcs.GetType().GetProperty("Task")?.GetValue(tcs);
                    var done = task?.GetType().GetProperty("IsCompleted")?.GetValue(task);
                    if (done is bool b2 && b2) { partial = b; continue; }
                    return b;
                }
                // 只剩下"已完成但面板还没收"的，也算它在挡路，返回去好把它收掉
                return partial;
            }
            catch { return null; }
        }

        /// <summary>有立绘对话正在等着被点掉吗（面板还在就算）。</summary>
        internal static bool Busy() => Live() != null;

        /// <summary>把当前这句对话直接推完（等价于点完最后一句）。返回 true 表示真的推了一次。</summary>
        internal static bool Skip(string why)
        {
            if (_count >= MaxSkips) return false;
            var b = Live();
            if (b == null) return false;

            try
            {
                var tcs = _tcsF.GetValue(b);
                var task = tcs?.GetType().GetProperty("Task")?.GetValue(tcs);
                var done = task?.GetType().GetProperty("IsCompleted")?.GetValue(task);

                if (done is bool completed && completed)
                {
                    // 命令早在等结果了但面板没收 —— 直接销毁它，不然永远挡着
                    UnityEngine.Object.Destroy((UnityEngine.Object)b);
                    _count++;
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][对话] 收掉一句已经完成的对话面板（{why}）第 {_count} 次");
                    return true;
                }

                try
                {
                    _endM.Invoke(b, null);
                    _count++;
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][对话] 推掉一句立绘对话（{why}）第 {_count} 次");
                    return true;
                }
                catch (TargetInvocationException)
                {
                    // EndDialogueScene 里有 DOTween / Destroy，偶尔会抛；退化成直接给信号
                    if (_setResultM == null)
                    {
                        _setResultM = tcs.GetType().GetMethod("TrySetResult",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                    if (_setResultM == null) return false;
                    _setResultM.Invoke(tcs, new object[] { true });
                    UnityEngine.Object.Destroy((UnityEngine.Object)b);
                    _count++;
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][对话] 强推一句立绘对话（{why}）第 {_count} 次");
                    return true;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][对话] 推对话出错：" + ex.Message);
                return false;
            }
        }

        /// <summary>AutoPilot 每帧调：有对话就推掉它，并告诉调用方这一帧被占用了。</summary>
        internal static bool Tick()
        {
            Resolve();
            if (!Ready) return false;
            if (CoopClock.Seconds < _next) return false;

            var b = Live();
            if (b == null) return false;

            _next = (float)CoopClock.Seconds + 0.6f;
            return Skip("自驾");
        }

        internal static void Reset()
        {
            _next = 0f;
            _count = 0;
        }

        /// <summary>诊断用一行：卡住时好判断到底是哪一环没对上。</summary>
        internal static string DebugState()
        {
            Resolve();
            var sb = new System.Text.StringBuilder();
            sb.Append("resolved=").Append(_resolved);
            sb.Append(" failed=").Append(_failed);
            sb.Append(" tcsField=").Append(_tcsF != null);
            sb.Append(" endMethod=").Append(_endM != null);
            try
            {
                var mgr = _instF?.GetValue(null);
                sb.Append(" manager=").Append(mgr != null);
                var all = _builderT == null ? null : UnityEngine.Object.FindObjectsOfType(_builderT);
                sb.Append(" builders=").Append(all?.Length ?? -1);
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        var tcs = _tcsF?.GetValue(all[i]);
                        sb.Append(" [").Append(i).Append(tcs == null ? ":无信号" : ":有信号").Append(']');
                    }
                }
            }
            catch (Exception ex) { sb.Append(" err=").Append(ex.Message); }
            return sb.ToString();
        }
    }
}
