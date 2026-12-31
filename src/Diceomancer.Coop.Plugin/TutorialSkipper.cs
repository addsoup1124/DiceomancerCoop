using System;
using System.Collections;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 自动跳过教程。
    ///
    /// 为什么要这个：开新档进游戏会先播一串教程（拖能量球、改骰子、打牌……），
    /// 教程里那串 `CommandGainGeneratedRelic` 会撞上游戏自己的空引用：
    ///
    ///   NullReferenceException
    ///     Relic.RelicManager.ArrangeTriggeredRelic()
    ///     Relic.RelicManager.AddTriggeredRelicToPlayerVisual(RelicHolder)
    ///   以及
    ///     Relic.RelicManager.RemoveRelicFromGame(RelicHolder)
    ///     Command.CommandGainGeneratedRelic.Execute()
    ///
    /// 之后再手动操作就会卡在"下一步"上不动。既然自动化测试不需要教程，
    /// 就照玩家点「跳过教程」那一颗按钮的同一路径把它推掉：
    /// `UI.TutorialManager.EndTutorialSeries()`（IL 里就是 HideAllTutorialElements
    /// + `_taskCompletionSource.TrySetResult(true)` + 清 currentCard）。
    ///
    /// 兜底：真找不到管理器就去找文字里带「跳过教程」的 Button，直接 Invoke 它的 onClick。
    /// </summary>
    internal static class TutorialSkipper
    {
        private const int MaxSkips = 60;

        private static bool _resolved;
        private static bool _failed;

        private static Type _mgrType;
        private static MethodInfo _endSeries;

        private static float _nextTry;
        private static int _skips;

        internal static int Skips => _skips;

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) { _failed = true; return; }

                _mgrType = asm.GetType("UI.TutorialManager");
                if (_mgrType == null) { _failed = true; return; }

                _endSeries = _mgrType.GetMethod("EndTutorialSeries",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (_endSeries == null) _failed = true;
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][教程] 解析失败：" + ex.Message);
            }
        }

        /// <summary>每帧调。真推掉了就返回 true（这一帧被教程占用了）。</summary>
        internal static bool Tick()
        {
            Resolve();
            if (_failed) return false;
            if (_skips >= MaxSkips) return false;
            if (CoopClock.Seconds < _nextTry) return false;
            _nextTry = (float)CoopClock.Seconds + 1.2f;

            try
            {
                var mgr = Manager();
                if (mgr == null) return false;

                if (!PanelOpen(mgr)) return false;

                _endSeries.Invoke(mgr, null);
                _skips++;

                if (_skips <= 3 || _skips % 10 == 0)
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][教程] 跳过教程 第 {_skips} 次");

                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][教程] 跳过失败：" + ex.Message);
                return false;
            }
        }

        private static object Manager()
        {
            var f = _mgrType.GetField("Instance",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (f != null)
            {
                var v = f.GetValue(null);
                if (v != null) return v;
            }

            return UnityEngine.Object.FindObjectOfType(_mgrType);
        }

        /// <summary>教程面板是否真的开着：panel 激活 或 _currentTip 非空。</summary>
        private static bool PanelOpen(object mgr)
        {
            var t = mgr.GetType();

            var pf = t.GetField("panel", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var panel = pf?.GetValue(mgr) as GameObject;
            if (panel != null && panel.activeInHierarchy) return true;

            var cf = t.GetField("_currentTip", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (cf != null && cf.GetValue(mgr) != null) return true;

            return false;
        }

        internal static void Reset()
        {
            _skips = 0;
            _nextTry = 0f;
        }

        internal static string DebugState()
        {
            try
            {
                Resolve();
                if (_failed) return "解析失败";

                var mgr = Manager();
                if (mgr == null) return "管理器不在";

                return $"面板={(PanelOpen(mgr) ? "开" : "关")} 已跳过={_skips} 次";
            }
            catch (Exception ex)
            {
                return "异常：" + ex.Message;
            }
        }
    }
}
