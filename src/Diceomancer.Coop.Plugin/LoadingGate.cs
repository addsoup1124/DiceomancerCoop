// 文件路径: Diceomancer.Coop.Plugin/LoadingGate.cs
using System;
using System.Collections.Generic;
using Diceomancer.Coop;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 「正在生成地图」等待页。
    ///
    /// 保留 0.4.6.34 既有全部自动收起条件（地图已生成 / 离开交界地 / 断链 / 身份异常 /
    /// 重对齐 / 房间终止 / WaitedForPeer 掉线），并在卡片底部增加可主动逃生的「离开房间」按钮，
    /// 防止网络异常但未触发掉线时玩家被全屏遮罩困死。
    /// </summary>
    internal static class LoadingGate
    {
        private const int MaxRows = 8;
        private const float RowH = 40f;

        private static GameObject _root;
        private static Transform _card;
        private static TextMeshProUGUI _title;
        private static TextMeshProUGUI _bottom;
        private static Button _leaveBtn;
        private static readonly List<TextMeshProUGUI> _rows = new List<TextMeshProUGUI>();
        private static readonly List<string> _rowText = new List<string>();

        internal static bool Visible => _root != null && _root.activeSelf;

        internal static void Show()
        {
            if (LeftHome())
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][等待] 已经不在交界地，不显示等待页");
                return;
            }

            if (_root == null) Build();
            if (_root == null) return;

            if (!_root.activeSelf)
            {
                _root.SetActive(true);
                Refresh();
                DiceCoopPlugin.Log?.LogInfo("[Coop][等待] 显示「正在生成地图」");
            }
            _root.transform.SetAsLastSibling();
        }

        internal static void Hide()
        {
            try
            {
                if (_root == null) return;
                if (!_root.activeSelf) return;
                _root.SetActive(false);
                DiceCoopPlugin.Log?.LogInfo("[Coop][等待] 收起等待页");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][等待] 收起等待页出错（忽略）：" + ex.Message);
            }
        }

        internal static void Destroy()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
            _card = null;
            _title = null;
            _bottom = null;
            _leaveBtn = null;
            _rows.Clear();
            _rowText.Clear();
        }

        internal static void SetStatus(int seat, string text)
        {
            if (seat < 0) return;
            if (seat >= MaxRows) return;

            while (_rowText.Count <= seat) _rowText.Add("");
            if (_rowText[seat] == text && Visible) return;
            _rowText[seat] = text ?? "";

            if (_root == null) return;
            Refresh();
        }

        internal static void SetBottom(string text)
        {
            if (_root == null) return;
            if (_bottom != null) _bottom.text = text ?? "";
        }

        internal static void SetTitle(string text)
        {
            _titleText = text ?? "";
            if (_title != null) _title.text = _titleText;
        }

        private static string _titleText = "正在生成地图";

        private static void Refresh()
        {
            if (_root == null) return;

            if (_title != null) _title.text = _titleText;
            for (int i = 0; i < _rows.Count; i++)
            {
                string t = i < _rowText.Count ? _rowText[i] : "";
                var row = _rows[i];
                if (row == null) continue;
                row.text = t;
                row.gameObject.SetActive(t.Length > 0);
            }
        }

        internal static void Tick()
        {
            if (Visible)
            {
                try
                {
                    var live = DiceCoopPlugin.Runtime;
                    bool abortWait = live != null && (live.Terminated || live.IsApplyingResync);
                    if (live != null && !live.IsHost)
                    {
                        if (live.LocalPeer.Value == 0 || !live.IdentityValid ||
                            live.Session == null || live.Session.HostLinkState != LinkState.Connected)
                            abortWait = true;
                    }
                    if (abortWait)
                    {
                        DiceCoopPlugin.Log?.LogInfo("[Coop][等待] 断链/身份异常/重对齐中 → 收起等待页（不再全屏挡点击）");
                        Hide();
                        return;
                    }
                }
                catch { }

                if (CoopClock.Since(_checkedAt) >= 0.5)
                {
                    _checkedAt = CoopClock.Seconds;
                    if (MapAlreadyThere())
                    {
                        DiceCoopPlugin.Log?.LogInfo("[Coop][等待] 地图已经出现/已经离开交界地 → 强制收起等待页");
                        Hide();
                        return;
                    }
                }

                int waitingFor = WaitedForPeer();
                if (waitingFor >= 0 && PeerHealth.Gone(new PeerId(waitingFor)))
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][等待] ⚠ P" + waitingFor
                        + " 已确认掉线 → 不会再有地图/磁带过来了，收起等待页");
                    Hide();
                }
                return;
            }
        }

        private static int WaitedForPeer()
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null) return -1;
                if (rt.IsHost) return -1;
                if (rt.LocalPeer.Value == 0) return -1;
                if (!rt.IdentityValid) return -1;
                if (rt.Terminated || rt.IsApplyingResync) return -1;
                if (rt.Session.HostLinkState != LinkState.Connected) return -1;
                return 0;
            }
            catch { return -1; }
        }

        private static double _checkedAt;

        private static bool MapAlreadyThere()
        {
            try
            {
                if (MapRng.GenerationIndex > 0) return true;

                var nodes = MapSync.NodesSnapshot();
                if (nodes != null && nodes.Length >= 5) return true;
            }
            catch { }

            return LeftHome();
        }

        private static bool LeftHome()
        {
            try
            {
                if (!CareerPicker.Ready) return false;

                var room = CareerPicker.HomeRoom() as UnityEngine.Object;
                if (room == null) return true;

                var c = room as Component;
                if (c == null) return true;
                return !c.gameObject.activeInHierarchy;
            }
            catch { return false; }
        }

        private static void OnClickLeave()
        {
            Hide();
            RoomExit.LeaveToMainMenu("等待地图期间主动离开房间");
        }

        private static void Build()
        {
            try
            {
                var ink = CoopStyle.Ink;
                var inkSoft = CoopStyle.InkSoft;
                var frame = CoopStyle.Frame;
                var accent = CoopStyle.Accent;

                _root = CoopStyle.NewCanvas("CoopLoadingGateCanvas");

                // ① 全屏半透明黑幕：生成期间挡住底图输入
                var veil = CoopStyle.NewImage(_root.transform, "Veil",
                    Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero,
                    new Color(0f, 0f, 0f, 0.55f));
                veil.raycastTarget = true;

                // ② 中间的手绘羊皮纸卡片（回退 RoundSprite 时自动加描边）
                Image card = CoopStyleEx.NewFramedPanel(
                    veil.transform,
                    "Card",
                    new Vector2(0.5f, 0.5f),
                    new Vector2(0.5f, 0.5f),
                    Vector2.zero,
                    new Vector2(760f, 540f),
                    null,
                    true
                );
                _card = card.transform;

                _title = CoopStyle.NewText(_card, "Title", _titleText, 40f, ink,
                    TextAlignmentOptions.Center, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(0f, -52f), new Vector2(700f, 54f));

                CoopStyle.NewImage(_card, "TitleRule",
                    new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(0f, -92f), new Vector2(540f, 2f),
                    new Color(frame.r, frame.g, frame.b, 0.45f));

                // ③ 座位行
                for (int i = 0; i < MaxRows; i++)
                {
                    var row = CoopStyle.NewText(_card, "Seat" + i, "", 24f, inkSoft,
                        TextAlignmentOptions.Center, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                        new Vector2(0f, -126f - i * RowH), new Vector2(680f, RowH));
                    row.gameObject.SetActive(false);
                    _rows.Add(row);
                }

                // ④ 底部状态提示 + 安全退出按钮
                _bottom = CoopStyle.NewText(_card, "Bottom", "", 18f, accent,
                    TextAlignmentOptions.Center, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f),
                    new Vector2(0f, 92f), new Vector2(680f, 28f));

                _leaveBtn = CoopStyleEx.NewButton(
                    _card,
                    "LeaveBtn",
                    "放弃等待，离开房间",
                    18f,
                    CoopStyle.ParchmentDark,
                    ink,
                    new Vector2(0.5f, 0f),
                    new Vector2(0.5f, 0f),
                    new Vector2(0f, 42f),
                    new Vector2(240f, 46f),
                    OnClickLeave
                );

                Refresh();
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][等待] 建界面失败（流程照走，只是没有提示页）：" + ex.Message);
                _root = null;
            }
        }
    }
}
