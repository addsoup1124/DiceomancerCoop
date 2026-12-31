using System;
using System.Collections.Generic;
using System.Text;
using TMPro;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 倒下之后的**观战面板**。
    ///
    /// 来自用户 m05484 的问题：「倒下的人是没有任何操作的，但这就涉及到另外一个问题，观战视角？」
    ///
    /// 结论（为什么不做"画面级观战"）：
    ///   这游戏是第一人称，队友的角色**根本不在画面里**，所以"切到队友的镜头"没有东西可看，
    ///   能看的只有**数据**：他身上多少血、站在哪个节点、在不在战斗、牌库长什么样。
    ///   与其去复制一份渲染，不如把数据按羊皮纸风格画出来 —— 信息一样全，还不会干扰游戏本体。
    ///
    /// 所以这个面板只做一件事：我倒下的时候，把同伴们的实时状态摆在我面前，
    /// 并且明确告诉我"要等别人在篝火救你"。数据全部来自 `PlayerStateSync.ByPeer`（每人 0.15 秒快档）。
    /// </summary>
    internal static class SpectatePanel
    {
        private static GameObject _canvas, _panel;
        private static TMP_Text _title, _body;
        private static bool _failed;
        private static bool _forced;

        /// <summary>手动开关（热键）。倒下时无论开关都会显示。</summary>
        internal static void Toggle()
        {
            _forced = !_forced;
            if (!_forced) Hide();
        }

        internal static void Tick()
        {
            // 用户 m03993 定案：倒下时**不要**盖这块居中面板。
            // 理由是他自己说的：人都已经挪到篝火界面了，再盖一层"你倒下了·正在观战"既没用、
            // 又把篝火界面和队友的战斗挡住（同节点观战时尤其碍事），而且复活后它还消不掉。
            // 现在倒下只有地图上那条一行提示（`RestHooks.ShowNote`），不再有整屏遮挡。
            if (_forced) return;      // 热键强制打开时才画（调试用）
            if (_failed) return;
            if (_canvas != null && _canvas.activeSelf) Hide();
        }



        private static void Refresh()
        {
            var sb = new StringBuilder();
            var rt = DiceCoopPlugin.Runtime;
            var roster = rt?.Roster;

            if (roster == null || roster.Count == 0)
            {
                sb.Append("还没有别的玩家进房间");
            }
            else
            {
                int me = DiceCoopPlugin.LocalPeerIndex;
                for (int i = 0; i < roster.Count; i++)
                {
                    int seat = roster[i];
                    if (seat == me) continue;

                    var st = PlayerStateSync.StateOf(seat);
                    if (st == null)
                    {
                        sb.Append("P").Append(seat).Append("　状态还没收到\n");
                        continue;
                    }

                    string where = st.NodeIndex < 0 ? "地图外" : PresenceSync.Describe(st.NodeIndex);
                    string doing;
                    if (st.Down == 1) doing = "也倒下了";
                    else if (st.InBattle == 1) doing = "战斗中";
                    else doing = "在路上";

                    sb.Append("P").Append(seat)
                      .Append("　").Append(st.Hp).Append("/").Append(st.MaxHp)
                      .Append("　").Append(where)
                      .Append("　").Append(doing)
                      .Append("　牌库 ").Append(st.DeckCount).Append(" 张")
                      .Append("\n");
                }
            }

            if (_body != null) _body.text = sb.ToString();
            if (_title != null)
                _title.text = "你倒下了 · 正在观战";
        }

        private static void Build()
        {
            try
            {
                _canvas = CoopStyle.NewCanvas("CoopSpectateCanvas");

                _panel = CoopStyle.NewImage(_canvas.transform, "Panel",
                    new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                    Vector2.zero, new Vector2(520f, 300f), CoopStyle.Parchment).gameObject;

                _title = CoopStyle.NewText(_panel.transform, "Title", "你倒下了 · 正在观战", 26f, CoopStyle.Ink,
                    TextAlignmentOptions.Center, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(0f, -18f), new Vector2(470f, 34f));

                _body = CoopStyle.NewText(_panel.transform, "Body", "", 20f, CoopStyle.InkSoft,
                    TextAlignmentOptions.TopLeft, new Vector2(0f, 1f), new Vector2(1f, 1f),
                    new Vector2(0f, -62f), new Vector2(-44f, 150f));
                if (_body != null) _body.textWrappingMode = TextWrappingModes.Normal;

                CoopStyle.NewText(_panel.transform, "Hint",
                    "等队友在篝火把你救起来（救你就不能休息 / 充能）", 17f, CoopStyle.InkSoft,
                    TextAlignmentOptions.Center, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f),
                    new Vector2(0f, 16f), new Vector2(470f, 40f));

                _canvas.SetActive(false);
                DiceCoopPlugin.Log?.LogInfo("[Coop][观战] 观战面板已就绪（倒下时显示同伴状态）");
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][观战] 面板搭建失败：" + ex.Message);
            }
        }

        private static void Hide()
        {
            if (_canvas != null && _canvas.activeSelf) _canvas.SetActive(false);
        }

        internal static void Destroy()
        {
            try { if (_canvas != null) UnityEngine.Object.Destroy(_canvas); }
            catch { }
            _canvas = null; _panel = null; _title = null; _body = null;
        }
    }
}
