using System;
using System.Collections;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 兜住游戏自己的「确定要放弃当前游戏，从序章开始吗？」弹窗。
    ///
    /// 为什么需要它：那个弹窗是主菜单「从序章开始（重置教程）」的后果
    /// （`UiTrace` 抓到的调用栈：`MainMenu.StartPrologueButtonClicked` →
    /// `UI.AbandonRunPanel.ShowAbandonRunPanel`）。房间界面收起来的那一瞬间，
    /// 鼠标抬起有可能被这一项接手 —— 于是"关个界面顺手就把这一局放弃了"。
    /// 已经在 `LobbyUI` 里用延迟收起 + 挡板压掉大部分情况；这里再兜一层：
    /// **只要房间界面刚关过（3 秒内），这个弹窗一冒出来就自动按「否」**。
    ///
    /// 注意：只在"刚关过房间界面"这个窗口里动手，玩家自己正常点「从序章开始」
    /// 的时候不会拦。所以既不会误伤，也不会让这个弹窗变成联想。
    /// </summary>
    internal static class AbandonDialogGuard
    {
        private static bool _failed;
        private static float _armedUntil = -1f;

        private static Type _panelType;
        private static Type _buttonType;
        private static GameObject _instance;

        /// <summary>房间界面关掉之后调一下，给兜底开个 3 秒的窗口。</summary>
        internal static void Arm()
        {
            _armedUntil = (float)CoopClock.Seconds + 3f;
        }

        /// <summary>取消警戒：这次弹窗是玩家自己点「开始游戏」引出来的，得让玩家自己回答。</summary>
        internal static void Disarm()
        {
            _armedUntil = -1f;
        }

        internal static void Install()
        {
            try
            {
                foreach (var t in StaticReferences.GameAssembly().GetTypes())
                {
                    if (t.Name == "AbandonRunPanel") _panelType = t;
                    else if (_buttonType == null && t.FullName == "UnityEngine.UI.Button") _buttonType = t;
                }
                if (_buttonType == null) _buttonType = Type.GetType("UnityEngine.UI.Button, UnityEngine.UI");
                if (_panelType == null || _buttonType == null) { _failed = true; return; }
                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 放弃游戏弹窗：已接管（房间刚关掉时自动选「否」）");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 放弃游戏弹窗兜底没装上：" + e.Message);
            }
        }

        internal static void Tick()
        {
            if (_failed) return;
            if (_armedUntil < 0f || CoopClock.Seconds > _armedUntil) return;

            try
            {
                if (_instance == null)
                    _instance = UnityEngine.Object.FindObjectOfType(_panelType) as GameObject;
                if (_instance == null) return;
                if (!_instance.activeInHierarchy) return;

                // 已经处理过这一次：收起窗口，等下次
                _armedUntil = -1f;

                var no = FindNo();
                if (no == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][弹窗] 找到放弃游戏弹窗，但没找到「否」按钮");
                    return;
                }

                var onClick = no.GetType().GetProperty("onClick")?.GetValue(no, null)
                              ?? no.GetType().GetField("onClick", BindingFlags.Public | BindingFlags.NonPublic |
                                                                BindingFlags.Instance)?.GetValue(no);
                var invoke = onClick?.GetType().GetMethod("Invoke", Type.EmptyTypes);
                if (invoke == null) return;
                invoke.Invoke(onClick, null);
                DiceCoopPlugin.Log?.LogInfo("[Coop][弹窗] 自动按了「否」—— 刚才是关房间界面时的误点");
            }
            catch { }
        }

        /// <summary>在弹窗里找「否」那个按钮：先按子节点名，再退回"第一个按钮"。</summary>
        private static Component FindNo()
        {
            if (_instance == null || _buttonType == null) return null;

            var all = _instance.GetComponentsInChildren(_buttonType, true);
            if (all == null || all.Length == 0) return null;

            foreach (var b in all)
            {
                string n = b.gameObject.name;
                if (n != null && (n.Contains("否") || n.Contains("No") || n.Contains("Cancel"))) return b;
            }

            // 名字不可靠时：游戏那个弹窗是「否」在左、「是」在右，取 x 小的那个
            Component best = null;
            float bestX = float.MaxValue;
            foreach (var b in all)
            {
                var tr = b.transform;
                if (tr == null) continue;
                if (tr.position.x < bestX) { bestX = tr.position.x; best = b; }
            }
            return best;
        }
    }
}
