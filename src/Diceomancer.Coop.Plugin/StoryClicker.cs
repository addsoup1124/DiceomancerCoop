using System;
using System.Collections;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 把挡在路上的事件（Story）界面点掉。
    ///
    /// 为什么自驾需要它：一局开始就可能直接弹事件（比如截图里那个「好东西 / 从1个宝物中选个宝物带走」），
    /// 事件不关掉，地图那一步就永远走不动，自驾会卡死在原地，看起来像"同步坏了"。
    ///
    /// 实现走的是游戏自己的入口（`Story.StoryManager`）：
    ///
    /// <code>
    /// field StoryManager Instance
    /// field Boolean isInStory
    /// field List`1 _choiceButtonList          // 每个选项一个 Story.StoryChoiceButton
    /// Story.StoryChoiceButton.button : Button // 选项按钮本体
    /// </code>
    ///
    /// 一律点**第一个能点的**选项 —— 两端选法一致，事件带来的副作用才可能一致
    /// （事件本身按设计不同步，是各走各的）。
    /// </summary>
    internal static class StoryClicker
    {
        private static bool _resolved;
        private static bool _failed;
        private static Type _mgrT;
        private static FieldInfo _instanceF;
        private static FieldInfo _inStoryF;
        private static FieldInfo _choicesF;
        private static FieldInfo _buttonF;
        private static FieldInfo _textF;

        private static int _clicks;
        private static float _lastClick;

        private static void Resolve()
        {
            if (_resolved || _failed) return;
            var asm = StaticReferences.GameAssembly();
            if (asm == null) return;

            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                   | BindingFlags.Static;

            _mgrT = asm.GetType("Story.StoryManager");
            if (_mgrT == null) { _failed = true; return; }

            _instanceF = _mgrT.GetField("Instance", F);
            _inStoryF = _mgrT.GetField("isInStory", F);
            _choicesF = _mgrT.GetField("_choiceButtonList", F);

            var btnT = asm.GetType("Story.StoryChoiceButton");
            if (btnT != null)
            {
                _buttonF = btnT.GetField("button", F);
                _textF = btnT.GetField("tmpText", F);
            }

            _resolved = _instanceF != null && _inStoryF != null && _choicesF != null && _buttonF != null;
            if (!_resolved)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][事件] StoryManager 结构对不上，自动点事件不可用");
            }
        }

        private static object Manager()
        {
            Resolve();
            if (!_resolved) return null;
            return _instanceF.GetValue(null);
        }

        internal static bool InStory()
        {
            var m = Manager();
            if (m == null) return false;
            try { return (bool)_inStoryF.GetValue(m); }
            catch { return false; }
        }

        /// <summary>
        /// 事件界面挡着就点一下并返回 true（这一帧别做别的事）。
        /// 没事可做返回 false。
        /// </summary>
        internal static bool Tick()
        {
            var m = Manager();
            if (m == null) return false;

            bool inStory;
            try { inStory = (bool)_inStoryF.GetValue(m); }
            catch { return false; }
            if (!inStory) return false;

            // 点得太快会把上一条的动画和这条的选项搅在一起
            if (CoopClock.Seconds - _lastClick < 1.2f) return true;

            if (_clicks >= 40)
            {
                if (_clicks == 40)
                {
                    _clicks++;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][事件] 已经点了 40 次事件选项，可能卡住了，不再点");
                }
                return true;
            }

            var list = _choicesF.GetValue(m) as IList;
            if (list == null || list.Count == 0) return true; // 事件在放动画，还没出选项

            foreach (var choice in list)
            {
                if (choice == null) continue;

                // 全部走反射：UnityEngine.UI / TMPro 的类型在这个编译环境里是拿不到的，
                // 目标类型直接写死会在编译期炸（CS0234 / CS0246）。
                var btn = _buttonF.GetValue(choice);
                if (btn == null) continue;

                var btnObj = btn as Object;
                if (btnObj == null) continue;

                var interactable = Prop(btn, "interactable");
                if (interactable is bool && !(bool)interactable) continue;

                string text = "";
                var t = _textF?.GetValue(choice);
                if (t != null) { var s = Prop(t, "text") as string; if (s != null) text = s; }

                try
                {
                    var evt = Prop(btn, "onClick");
                    if (evt == null) continue;
                    var invoke = evt.GetType().GetMethod("Invoke", Type.EmptyTypes);
                    if (invoke == null) continue;
                    invoke.Invoke(evt, null);

                    _lastClick = (float)CoopClock.Seconds;
                    _clicks++;
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][事件] 点了选项：{text}");
                    return true;
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][事件] 点选项出错：" + ex.Message);
                    return true;
                }
            }

            return true; // 在事件里但暂时没得点（动画/骰子判定中），等
        }

        /// <summary>换了一局就重置计数。</summary>
        internal static void ResetCounters()
        {
            _clicks = 0;
            _lastClick = 0f;
        }

        private static object Prop(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            while (t != null)
            {
                var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanRead) return p.GetValue(o, null);
                var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f.GetValue(o);
                t = t.BaseType;
            }
            return null;
        }
    }
}
