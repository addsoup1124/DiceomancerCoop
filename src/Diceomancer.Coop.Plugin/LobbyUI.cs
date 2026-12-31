// 文件路径: Diceomancer.Coop.Plugin/LobbyUI.cs
using System;
using System.Collections.Generic;
using System.Reflection;
using Diceomancer.Coop;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 联机房间的整屏界面（双栏卡片 + 底部动作坞重构版）。
    ///
    /// 布局结构（1920×1080 参考分辨率）：
    ///   · 顶栏：左上「返回」 / 居中「联机房间」+ 状态与传输摘要 / 右上「接着上次」
    ///   · 左栏（同行伙伴）：可见 8 行座位滚动表，逐行显示 LinkState 图标与状态字；
    ///     房主对 Recovering/LinkDead 的客机可直接点击行末「探测」调 RetryPeerLink
    ///   · 右栏（连接与规则）：上半本机连接方式/加入地址/穿透模式；
    ///     下半房主规则（复活血量滑块 + 敌人血量/死锁改骰/复活对象分段按钮组）
    ///   · 底部动作坞：创建房间 / 加入房间 / 邀请好友 / 离开房间 / 开始游戏
    ///
    /// 保留全部既有回调、HideDeferred 防穿透、主菜单选项隐显与自测 PressForTest 接口。
    /// </summary>
    internal static class LobbyUI
    {
        private static Color Ink => CoopStyle.Ink;
        private static Color InkSoft => CoopStyle.InkSoft;
        private static Color Frame => CoopStyle.Frame;
        private static Color Accent => CoopStyle.Accent;
        private static Color Slate => CoopStyle.Slate;

        private const int MaxSeatRows = 32;
        private const int VisibleSeatRows = 8;
        private const float SeatRowH = 50f;
        private const float SeatGap = 6f;

        private static GameObject _root;
        private static Transform _panel;
        private static TextMeshProUGUI _status;
        private static TextMeshProUGUI _conn;

        private static readonly List<TextMeshProUGUI> _rows = new List<TextMeshProUGUI>();
        private static readonly List<Image> _dots = new List<Image>();
        private static readonly List<Image> _linkIcons = new List<Image>();
        private static readonly List<TextMeshProUGUI> _linkTexts = new List<TextMeshProUGUI>();
        private static readonly List<Button> _rowRetryBtns = new List<Button>();
        private static readonly int[] _rowSeats = new int[MaxSeatRows];

        private static RectTransform _seatContent;
        private static ScrollRect _seatScroll;
        private static Scrollbar _seatBar;

        private static Button _bCreate, _bJoin, _bInvite, _bStart, _bLeave, _bBack, _bResume;
        private static Slider _slRevive;
        private static Button _bScale1, _bScale2, _bScale3;
        private static TextMeshProUGUI _lblPool;
        private static Button _bPoolShared, _bPoolEach;
        private static Button _bReviveAllBtn, _bReviveOneBtn;
        private static TextMeshProUGUI _rulesHeader;

        private static Button _bTunnel;
        private static Button _bTransport;
        private static TMP_InputField _joinField;

        private static GameObject _blocker;
        private static float _hideAt = -1f;

        private static readonly List<Action> _refreshers = new List<Action>();

        internal static bool Visible => _root != null && _root.activeSelf;

        // ── 显示 / 隐藏 / 拆 ────────────────────────────────────

        internal static void Show()
        {
            if (_root == null) Build();
            if (_root == null) return;

            _root.SetActive(true);
            HideMenuOptions();
            Refresh();
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 打开联机房间界面");
        }

        internal static void Hide()
        {
            if (_root != null) _root.SetActive(false);
            AbandonDialogGuard.Arm();
            DestroyBlocker();
            RestoreMenuOptions();
        }

        internal static void HideDeferred()
        {
            if (!Visible) return;
            EnsureBlocker();
            _hideAt = Time.unscaledTime + 0.15f;
        }

        private static void EnsureBlocker()
        {
            if (_blocker != null && _blocker.activeSelf) return;
            if (_root == null) return;
            var img = CoopStyle.NewImage(_root.transform, "ClickBlocker",
                Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero,
                new Color(0f, 0f, 0f, 0f));
            img.raycastTarget = true;
            img.rectTransform.SetAsFirstSibling();
            _blocker = img.gameObject;
        }

        private static void DestroyBlocker()
        {
            if (_blocker != null) UnityEngine.Object.Destroy(_blocker);
            _blocker = null;
        }

        internal static void Toggle()
        {
            if (Visible) Hide();
            else Show();
        }

        internal static void Destroy()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
            _panel = null;
            _rows.Clear();
            _dots.Clear();
            _linkIcons.Clear();
            _linkTexts.Clear();
            _rowRetryBtns.Clear();
            _refreshers.Clear();
        }

        // ── 搭界面 ──────────────────────────────────────────────

        private static void Build()
        {
            try
            {
                _root = CoopStyle.NewCanvas("CoopLobbyCanvas");

                // 主羊皮纸面板：1920×1080 下留边 (120, 70) -> 1680×940
                Image bg = CoopStyleEx.NewFramedPanel(
                    _root.transform,
                    "Panel",
                    Vector2.zero,
                    Vector2.one,
                    Vector2.zero,
                    new Vector2(-240f, -140f),
                    null,
                    true
                );
                _panel = bg.transform;

                // ── 顶栏 ──
                _bBack = CoopStyleEx.NewButton(_panel, "Btn_返回", "返回", 22f, CoopStyle.ParchmentDark, Ink,
                    new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(114f, -54f), new Vector2(160f, 52f), OnBack);

                CoopStyle.NewText(_panel, "Title", "联机房间", 42f, Ink,
                    TextAlignmentOptions.Center, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(0f, -46f), new Vector2(640f, 52f));

                _bResume = CoopStyleEx.NewButton(_panel, "Btn_接着上次", "接着上次", 20f, CoopStyle.ParchmentDark, Ink,
                    new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-156f, -54f), new Vector2(244f, 52f), OnResume);

                CoopStyle.NewImage(_panel, "TitleRule",
                    new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(0f, -86f), new Vector2(680f, 2f),
                    new Color(Frame.r, Frame.g, Frame.b, 0.40f));

                _status = CoopStyle.NewText(_panel, "Status", "", 22f, Ink,
                    TextAlignmentOptions.Center, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(0f, -114f), new Vector2(1380f, 28f));

                _conn = CoopStyle.NewText(_panel, "Conn", "", 17f, InkSoft,
                    TextAlignmentOptions.Center, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(0f, -144f), new Vector2(1380f, 24f));

                // ── 中部双栏卡片 ──
                // 左栏：同行伙伴（宽 780，高 564，中心 x = -400）
                // y 从 -456 下移到 -480：卡片底边约 832，和上移后的 dock 顶边约 883 留 51px。
                Image leftCard = CoopStyleEx.NewFramedPanel(
                    _panel, "LeftCard",
                    new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(-400f, -480f), new Vector2(780f, 564f),
                    CoopStyle.ParchmentDark, true
                );

                CoopStyle.NewText(leftCard.transform, "LeftTitle", "同行伙伴", 24f, Ink,
                    TextAlignmentOptions.Left, new Vector2(0f, 1f), new Vector2(0f, 1f),
                    new Vector2(150f, -32f), new Vector2(240f, 32f));

                CoopStyle.NewText(leftCard.transform, "LeftHint", "显示实时连接状态 · 异常时房主可点探测", 16f, InkSoft,
                    TextAlignmentOptions.Right, new Vector2(1f, 1f), new Vector2(1f, 1f),
                    new Vector2(-240f, -32f), new Vector2(420f, 26f));

                BuildSeatScroll(leftCard.transform);

                // 右栏：连接与局内规则（宽 760，高 564，中心 x = +410）
                Image rightCard = CoopStyleEx.NewFramedPanel(
                    _panel, "RightCard",
                    new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(410f, -480f), new Vector2(760f, 564f),
                    CoopStyle.ParchmentDark, true
                );

                Transform rc = rightCard.transform;
                CoopStyle.NewText(rc, "ConnTitle", "连接设置（本机随时可调）", 22f, Ink,
                    TextAlignmentOptions.Left, new Vector2(0f, 1f), new Vector2(0f, 1f),
                    new Vector2(210f, -32f), new Vector2(360f, 30f));

                _bTransport = NewRightSetting(rc, "连接方式", -78f, OnToggleTransport, TransportText);
                BuildJoinRow(rc, -134f);
                _bTunnel = NewRightSetting(rc, "穿透模式", -190f, OnToggleTunnel, TunnelText);

                CoopStyle.NewImage(rc, "RightRule",
                    new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(0f, -234f), new Vector2(680f, 2f),
                    new Color(Frame.r, Frame.g, Frame.b, 0.35f));

                _rulesHeader = CoopStyle.NewText(rc, "RulesTitle", "局内协作规则", 22f, Ink,
                    TextAlignmentOptions.Left, new Vector2(0f, 1f), new Vector2(0f, 1f),
                    new Vector2(250f, -264f), new Vector2(440f, 30f));

                _slRevive = NewSlider(rc, "复活血量", -316f, 5, 100,
                    () => DeathSync.RevivePercent,
                    v => { DeathSync.RevivePercent = v; });

                BuildScaleSegments(rc, -376f);
                BuildPoolSegments(rc, -436f);
                BuildReviveAllSegments(rc, -496f);

                // ── 底部动作坞（五颗功能分离按钮，无二义性） ──
                // 从 66 上移到 96：只收紧卡片与动作坞之间的空白，其余样式/控件不动。
                float dockY = 96f;
                _bCreate = CoopStyleEx.NewButton(_panel, "Btn_创建房间", "创建房间", 22f, Accent, Ink,
                    new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(-580f, dockY), new Vector2(230f, 58f), OnCreate);

                _bJoin = CoopStyleEx.NewButton(_panel, "Btn_加入房间", "加入房间", 22f, CoopStyle.ParchmentDark, Ink,
                    new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(-320f, dockY), new Vector2(250f, 58f), OnJoinRoom);

                _bInvite = CoopStyleEx.NewButton(_panel, "Btn_邀请好友", "邀请好友", 22f, CoopStyle.ParchmentDark, Ink,
                    new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(-40f, dockY), new Vector2(230f, 58f), OnInvite);

                _bLeave = CoopStyleEx.NewButton(_panel, "Btn_离开房间", "离开房间", 22f, CoopStyle.ParchmentDark, Ink,
                    new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(220f, dockY), new Vector2(230f, 58f), OnLeave);

                _bStart = CoopStyleEx.NewButton(_panel, "Btn_开始游戏", "开始游戏", 24f, Accent, Ink,
                    new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(530f, dockY), new Vector2(310f, 62f), OnStart);

                _root.SetActive(false);
                DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 双栏房间界面已搭好");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 搭界面失败：" + ex);
                _root = null;
            }
        }

        private static void BuildSeatScroll(Transform parent)
        {
            float viewH = VisibleSeatRows * SeatRowH + (VisibleSeatRows - 1) * SeatGap; // 8*50 + 7*6 = 442

            var scrollGo = new GameObject("SeatScroll", typeof(RectTransform));
            var srt = (RectTransform)scrollGo.transform;
            srt.SetParent(parent, false);
            srt.anchorMin = new Vector2(0.5f, 1f);
            srt.anchorMax = new Vector2(0.5f, 1f);
            srt.pivot = new Vector2(0.5f, 1f);
            srt.anchoredPosition = new Vector2(0f, -66f);
            srt.sizeDelta = new Vector2(720f, viewH);

            var viewport = new GameObject("Viewport", typeof(RectTransform));
            var vrt = (RectTransform)viewport.transform;
            vrt.SetParent(srt, false);
            vrt.anchorMin = Vector2.zero;
            vrt.anchorMax = Vector2.one;
            vrt.offsetMin = Vector2.zero;
            vrt.offsetMax = new Vector2(-18f, 0f);
            viewport.AddComponent<RectMask2D>();

            var content = new GameObject("Content", typeof(RectTransform));
            _seatContent = (RectTransform)content.transform;
            _seatContent.SetParent(vrt, false);
            _seatContent.anchorMin = new Vector2(0f, 1f);
            _seatContent.anchorMax = new Vector2(1f, 1f);
            _seatContent.pivot = new Vector2(0.5f, 1f);
            _seatContent.anchoredPosition = Vector2.zero;
            _seatContent.sizeDelta = new Vector2(0f, viewH);

            for (int i = 0; i < MaxSeatRows; i++)
            {
                int rowIdx = i;
                float y = -(SeatRowH / 2f) - i * (SeatRowH + SeatGap);

                var row = CoopStyle.NewImage(_seatContent, "Seat" + i,
                    new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(0f, y), new Vector2(688f, SeatRowH),
                    CoopStyle.Parchment, CoopStyle.RoundSprite());

                var dot = CoopStyle.NewImage(row.transform, "Dot",
                    new Vector2(0f, 0.5f), new Vector2(0f, 0.5f),
                    new Vector2(22f, 0f), new Vector2(12f, 12f), Slate, CoopStyle.CircleSprite());

                var txt = CoopStyle.NewText(row.transform, "Text", "空位", 21f, Ink,
                    TextAlignmentOptions.Left, new Vector2(0f, 0f), new Vector2(0f, 1f),
                    new Vector2(215f, 0f), new Vector2(340f, 0f));

                var icon = CoopStyleEx.NewLinkIcon(row.transform, "LinkIcon", LinkIconKind.Connected,
                    CoopStyle.HpGreen, new Vector2(1f, 0.5f), new Vector2(1f, 0.5f),
                    new Vector2(-188f, 0f), new Vector2(24f, 24f));

                var linkTxt = CoopStyle.NewText(row.transform, "LinkText", "", 17f, InkSoft,
                    TextAlignmentOptions.Left, new Vector2(1f, 0.5f), new Vector2(1f, 0.5f),
                    new Vector2(-128f, 0f), new Vector2(88f, 28f));

                var retryBtn = CoopStyleEx.NewButton(row.transform, "RetryBtn", "探测", 16f, Accent, Ink,
                    new Vector2(1f, 0.5f), new Vector2(1f, 0.5f),
                    new Vector2(-46f, 0f), new Vector2(74f, 34f),
                    () => OnRetryRow(rowIdx));
                retryBtn.gameObject.SetActive(false);

                _rows.Add(txt);
                _dots.Add(dot);
                _linkIcons.Add(icon);
                _linkTexts.Add(linkTxt);
                _rowRetryBtns.Add(retryBtn);
                _rowSeats[i] = -1;
            }

            _seatScroll = scrollGo.AddComponent<ScrollRect>();
            _seatScroll.content = _seatContent;
            _seatScroll.viewport = vrt;
            _seatScroll.horizontal = false;
            _seatScroll.vertical = true;
            _seatScroll.movementType = ScrollRect.MovementType.Clamped;
            _seatScroll.scrollSensitivity = 24f;

            var barGo = new GameObject("SeatScrollbar", typeof(RectTransform));
            var brt = (RectTransform)barGo.transform;
            brt.SetParent(srt, false);
            brt.anchorMin = new Vector2(1f, 0f);
            brt.anchorMax = new Vector2(1f, 1f);
            brt.pivot = new Vector2(1f, 0.5f);
            brt.anchoredPosition = Vector2.zero;
            brt.sizeDelta = new Vector2(10f, 0f);

            var barBg = CoopStyle.NewImage(brt, "Bg", Vector2.zero, Vector2.one,
                Vector2.zero, Vector2.zero, new Color(Slate.r, Slate.g, Slate.b, 0.25f), CoopStyle.RoundSprite());
            barBg.rectTransform.offsetMin = Vector2.zero;
            barBg.rectTransform.offsetMax = Vector2.zero;

            var slidingArea = new GameObject("SlidingArea", typeof(RectTransform));
            var saRt = (RectTransform)slidingArea.transform;
            saRt.SetParent(brt, false);
            saRt.anchorMin = Vector2.zero;
            saRt.anchorMax = Vector2.one;
            saRt.offsetMin = new Vector2(1f, 2f);
            saRt.offsetMax = new Vector2(-1f, -2f);

            var handle = CoopStyle.NewImage(saRt, "Handle", Vector2.zero, Vector2.one,
                Vector2.zero, Vector2.zero, Slate, CoopStyle.RoundSprite());
            handle.rectTransform.offsetMin = Vector2.zero;
            handle.rectTransform.offsetMax = Vector2.zero;

            _seatBar = barGo.AddComponent<Scrollbar>();
            _seatBar.direction = Scrollbar.Direction.BottomToTop;
            _seatBar.handleRect = handle.rectTransform;
            _seatBar.targetGraphic = handle;

            _seatScroll.verticalScrollbar = _seatBar;
            _seatScroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.Permanent;
            _seatScroll.verticalScrollbarSpacing = 4f;
        }

        private static Button NewRightSetting(Transform parent, string label, float y,
            UnityEngine.Events.UnityAction onClick, Func<string> valueText)
        {
            CoopStyle.NewText(parent, "Lbl_" + label, label, 20f, InkSoft,
                TextAlignmentOptions.Right, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(-225f, y), new Vector2(190f, 30f));

            Button b = CoopStyleEx.NewButton(parent, "Btn_" + label, "", 19f, CoopStyle.Parchment, Ink,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(95f, y), new Vector2(360f, 42f), onClick);

            _refreshers.Add(() => SetLabel(b, valueText()));
            return b;
        }

        private static void BuildJoinRow(Transform parent, float y)
        {
            CoopStyle.NewText(parent, "Lbl_加入地址", "加入地址", 20f, InkSoft,
                TextAlignmentOptions.Right, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(-225f, y), new Vector2(190f, 30f));

            try
            {
                var box = CoopStyle.NewImage(parent, "JoinBox",
                    new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                    new Vector2(95f, y), new Vector2(360f, 42f),
                    new Color(1f, 1f, 1f, 0.72f), CoopStyle.RoundSprite());
                box.raycastTarget = true;

                var font = CoopStyle.Font();

                var textGo = new GameObject("Text", typeof(RectTransform), typeof(CanvasRenderer));
                textGo.transform.SetParent(box.transform, false);
                var text = textGo.AddComponent<TextMeshProUGUI>();
                if (font != null) text.font = font;
                text.fontSize = 18f;
                text.color = Ink;
                text.alignment = TextAlignmentOptions.Left;
                text.raycastTarget = false;
                text.textWrappingMode = TextWrappingModes.NoWrap;
                var trt = text.rectTransform;
                trt.anchorMin = Vector2.zero;
                trt.anchorMax = Vector2.one;
                trt.offsetMin = new Vector2(12f, 4f);
                trt.offsetMax = new Vector2(-12f, -4f);

                var phGo = new GameObject("Placeholder", typeof(RectTransform), typeof(CanvasRenderer));
                phGo.transform.SetParent(box.transform, false);
                var ph = phGo.AddComponent<TextMeshProUGUI>();
                if (font != null) ph.font = font;
                ph.fontSize = 17f;
                ph.color = new Color(InkSoft.r, InkSoft.g, InkSoft.b, 0.55f);
                ph.alignment = TextAlignmentOptions.Left;
                ph.raycastTarget = false;
                ph.textWrappingMode = TextWrappingModes.NoWrap;
                ph.text = "房主 IP 或 IP:端口";
                var prt = ph.rectTransform;
                prt.anchorMin = Vector2.zero;
                prt.anchorMax = Vector2.one;
                prt.offsetMin = new Vector2(12f, 4f);
                prt.offsetMax = new Vector2(-12f, -4f);

                var field = box.gameObject.AddComponent<TMP_InputField>();
                field.textViewport = box.rectTransform;
                field.textComponent = text;
                field.placeholder = ph;
                field.lineType = TMP_InputField.LineType.SingleLine;
                field.characterLimit = 64;
                field.onEndEdit.AddListener(OnJoinFieldEnd);
                field.text = DiceCoopPlugin.CfgJoin.Value ?? "";
                _joinField = field;
            }
            catch (Exception ex)
            {
                _joinField = null;
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 加入地址输入框搭不起来（只能改 cfg 的 Join）" + ex);
            }
        }

        private static void BuildScaleSegments(Transform parent, float y)
        {
            CoopStyle.NewText(parent, "Lbl_敌人血量", "敌人血量", 20f, InkSoft,
                TextAlignmentOptions.Right, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(-225f, y), new Vector2(190f, 30f));

            _bScale1 = CoopStyleEx.NewButton(parent, "Scale1", "1 倍", 18f, CoopStyle.Parchment, Ink,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(-25f, y), new Vector2(114f, 40f),
                () => SetEnemyMultiplier(1));
            _bScale2 = CoopStyleEx.NewButton(parent, "Scale2", "2 倍", 18f, CoopStyle.Parchment, Ink,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(95f, y), new Vector2(114f, 40f),
                () => SetEnemyMultiplier(2));
            _bScale3 = CoopStyleEx.NewButton(parent, "Scale3", "3 倍", 18f, CoopStyle.Parchment, Ink,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(215f, y), new Vector2(114f, 40f),
                () => SetEnemyMultiplier(3));
        }

        private static void BuildPoolSegments(Transform parent, float y)
        {
            _lblPool = CoopStyle.NewText(parent, "Lbl_死锁改骰", "死锁改骰", 20f, InkSoft,
                TextAlignmentOptions.Right, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(-225f, y), new Vector2(190f, 30f));

            _bPoolShared = CoopStyleEx.NewButton(parent, "PoolShared", "全队共用", 18f, CoopStyle.Parchment, Ink,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(2f, y), new Vector2(174f, 40f),
                () => SetSharedPool(true));
            _bPoolEach = CoopStyleEx.NewButton(parent, "PoolEach", "各人一份", 18f, CoopStyle.Parchment, Ink,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(188f, y), new Vector2(174f, 40f),
                () => SetSharedPool(false));
        }

        private static void BuildReviveAllSegments(Transform parent, float y)
        {
            CoopStyle.NewText(parent, "Lbl_复活对象", "复活对象", 20f, InkSoft,
                TextAlignmentOptions.Right, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(-225f, y), new Vector2(190f, 30f));

            _bReviveAllBtn = CoopStyleEx.NewButton(parent, "ReviveAll", "倒下的全救", 18f, CoopStyle.Parchment, Ink,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(2f, y), new Vector2(174f, 40f),
                () => SetReviveAll(true));
            _bReviveOneBtn = CoopStyleEx.NewButton(parent, "ReviveOne", "一次救一个", 18f, CoopStyle.Parchment, Ink,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(188f, y), new Vector2(174f, 40f),
                () => SetReviveAll(false));
        }

        private static Slider NewSlider(Transform parent, string label, float y, int min, int max,
                                        Func<int> get, Action<int> set)
        {
            CoopStyle.NewText(parent, "Lbl_" + label, label, 20f, InkSoft,
                TextAlignmentOptions.Right, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(-225f, y), new Vector2(190f, 30f));

            var readout = CoopStyle.NewText(parent, "Val_" + label, "", 20f, Ink,
                TextAlignmentOptions.Right, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(268f, y), new Vector2(84f, 30f));

            var trackRoot = new GameObject("Sld_" + label, typeof(RectTransform));
            var trt = (RectTransform)trackRoot.transform;
            trt.SetParent(parent, false);
            trt.anchorMin = new Vector2(0.5f, 1f);
            trt.anchorMax = new Vector2(0.5f, 1f);
            trt.pivot = new Vector2(0.5f, 1f);
            trt.anchoredPosition = new Vector2(56f, y + 13f);
            trt.sizeDelta = new Vector2(280f, 26f);

            var bg = CoopStyle.NewImage(trackRoot.transform, "Bg", new Vector2(0f, 0.5f), new Vector2(1f, 0.5f),
                Vector2.zero, new Vector2(0f, 14f),
                new Color(Slate.r, Slate.g, Slate.b, 0.35f), CoopStyle.RoundSprite());
            bg.rectTransform.sizeDelta = new Vector2(0f, 14f);
            bg.raycastTarget = true;

            var fillArea = new GameObject("FillArea", typeof(RectTransform));
            var fart = (RectTransform)fillArea.transform;
            fart.SetParent(trackRoot.transform, false);
            fart.anchorMin = new Vector2(0f, 0.5f);
            fart.anchorMax = new Vector2(1f, 0.5f);
            fart.pivot = new Vector2(0.5f, 0.5f);
            fart.offsetMin = new Vector2(7f, -7f);
            fart.offsetMax = new Vector2(-7f, 7f);

            var fill = CoopStyle.NewImage(fillArea.transform, "Fill", Vector2.zero, Vector2.one,
                Vector2.zero, Vector2.zero, Accent, CoopStyle.RoundSprite());
            fill.rectTransform.offsetMin = Vector2.zero;
            fill.rectTransform.offsetMax = Vector2.zero;
            fill.raycastTarget = false;

            var handleArea = new GameObject("HandleArea", typeof(RectTransform));
            var hart = (RectTransform)handleArea.transform;
            hart.SetParent(trackRoot.transform, false);
            hart.anchorMin = new Vector2(0f, 0.5f);
            hart.anchorMax = new Vector2(1f, 0.5f);
            hart.pivot = new Vector2(0.5f, 0.5f);
            hart.offsetMin = Vector2.zero;
            hart.offsetMax = Vector2.zero;

            var handle = CoopStyle.NewImage(handleArea.transform, "Handle", new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                Vector2.zero, new Vector2(26f, 26f), Ink, CoopStyle.CircleSprite());
            handle.raycastTarget = true;

            var slider = trackRoot.AddComponent<Slider>();
            slider.direction = Slider.Direction.LeftToRight;
            slider.fillRect = fill.rectTransform;
            slider.handleRect = handle.rectTransform;
            slider.targetGraphic = handle;
            slider.minValue = min;
            slider.maxValue = max;
            slider.wholeNumbers = true;
            slider.value = get();

            slider.onValueChanged.AddListener(v =>
            {
                set((int)v);
                readout.text = get() + "%";
            });
            readout.text = get() + "%";

            return slider;
        }

        // ── 刷新 ────────────────────────────────────────────────

        internal static void Refresh()
        {
            if (!Visible) return;

            var rt = DiceCoopPlugin.Runtime;
            bool connected = rt != null && rt.Session != null;
            int peers = connected ? Math.Max(rt.RosterCount, 1) : 0;

            if (!connected)
                _status.text = WantSteam()
                    ? "还没有房间　—— 点「创建房间」当房主；队友等房主在 Steam 里邀请你"
                    : "还没有房间　—— 点「创建房间」当房主；队友点「加入房间」连你的 IP";
            else if (peers < 2)
                _status.text = "房间已开，等队友进来……";
            else
                _status.text = $"{peers} 人都在了，可以开始";

            var seats = new List<int>();
            if (connected)
            {
                seats.Add(0);
                var roster = rt.Roster;
                if (roster != null)
                    for (int i = 0; i < roster.Count; i++)
                        if (!seats.Contains(roster[i])) seats.Add(roster[i]);

                int me = DiceCoopPlugin.LocalPeerIndex;
                if (!seats.Contains(me)) seats.Add(me);
                seats.Sort();
            }

            int needRows = Math.Max(Math.Min(VisibleSeatRows, _rows.Count), Math.Min(seats.Count, _rows.Count));

            for (int i = 0; i < _rows.Count; i++)
            {
                var rowGo = _rows[i].transform.parent.gameObject;
                if (i >= needRows)
                {
                    rowGo.SetActive(false);
                    _rowSeats[i] = -1;
                    continue;
                }
                rowGo.SetActive(true);

                bool occupied = connected && i < seats.Count;
                int seat = occupied ? seats[i] : -1;
                _rowSeats[i] = seat;

                _rows[i].text = occupied
                    ? (seat == 0 ? "P0（房主）" : $"P{seat}（队友）") + (IsLocal(seat) ? "　← 我" : "")
                    : "空位";
                _rows[i].color = occupied ? Ink : new Color(InkSoft.r, InkSoft.g, InkSoft.b, 0.55f);
                _dots[i].color = occupied
                    ? (seat == 0 ? Accent : Slate)
                    : new Color(Slate.r, Slate.g, Slate.b, 0.35f);

                UpdateSeatLinkCell(i, occupied, seat, rt);
            }

            if (_seatContent != null)
            {
                float h = needRows * SeatRowH + Math.Max(0, needRows - 1) * SeatGap;
                _seatContent.sizeDelta = new Vector2(0f, h);

                if (_seatScroll != null && _seatScroll.viewport != null &&
                    h > _seatScroll.viewport.rect.height + 0.5f)
                    _seatScroll.verticalNormalizedPosition = 1f;
            }

            bool canStart = connected && peers >= 1 && RunSync.AmHost;
            if (_bStart != null)
            {
                _bStart.interactable = canStart;
                Paint(_bStart, canStart, Accent);
            }

            bool canEdit = RunSync.AmHost;
            if (_rulesHeader != null)
                _rulesHeader.text = canEdit ? "局内协作规则" : "局内协作规则（仅房主可调整）";

            if (_slRevive != null) _slRevive.interactable = canEdit;
            RefreshSegment(_bScale1, RoomSettings.EnemyHpMultiplier == 1, canEdit);
            RefreshSegment(_bScale2, RoomSettings.EnemyHpMultiplier == 2, canEdit);
            RefreshSegment(_bScale3, RoomSettings.EnemyHpMultiplier == 3, canEdit);

            // 死锁改骰是最终 Boss「死锁」的可选限次规则；这一行固定显示，避免留下空档。
            RefreshSegment(_bPoolShared, RoomSettings.SharedDicePool, canEdit);
            RefreshSegment(_bPoolEach, !RoomSettings.SharedDicePool, canEdit);

            RefreshSegment(_bReviveAllBtn, RoomSettings.ReviveAll, canEdit);
            RefreshSegment(_bReviveOneBtn, !RoomSettings.ReviveAll, canEdit);

            if (_bTransport != null)
            {
                _bTransport.interactable = true;
                Paint(_bTransport, true, CoopStyle.Parchment);
            }

            if (_bTunnel != null)
            {
                bool tunnelUseful = !WantSteam();
                _bTunnel.interactable = tunnelUseful;
                Paint(_bTunnel, tunnelUseful, CoopStyle.Parchment);
            }

            RefreshJoinRow();

            if (_conn != null)
            {
                string line = ConnLine(connected, rt);
                if (!connected && SteamJoin.HasInvite)
                    line = "好友邀请：大厅 " + SteamJoin.PendingLobby + "（点「加入房间」进房） · " + line;
                _conn.text = line;
            }

            if (_bCreate != null)
            {
                _bCreate.interactable = !connected;
                Paint(_bCreate, !connected, Accent);
            }
            if (_bJoin != null)
            {
                _bJoin.interactable = !connected;
                Paint(_bJoin, !connected, CoopStyle.ParchmentDark);
                SetLabel(_bJoin, SteamJoin.HasInvite ? "加入房间（有邀请）" : "加入房间");
            }
            if (_bResume != null)
            {
                bool canResume = !connected && CoopSave.Has;
                _bResume.interactable = canResume;
                Paint(_bResume, canResume, CoopStyle.ParchmentDark);
                SetLabel(_bResume, canResume && CoopSave.Chapter >= 0
                    ? "接着上次（第" + CoopSave.Chapter + "章）" : "接着上次");
            }

            bool canInvite = connected && RunSync.AmHost;
            if (_bInvite != null)
            {
                _bInvite.interactable = canInvite;
                Paint(_bInvite, canInvite, CoopStyle.ParchmentDark);
            }
            if (_bLeave != null)
            {
                _bLeave.interactable = connected;
                Paint(_bLeave, connected, CoopStyle.ParchmentDark);
            }

            for (int i = 0; i < _refreshers.Count; i++)
            {
                try { _refreshers[i](); } catch { }
            }
        }

        private static void UpdateSeatLinkCell(int idx, bool occupied, int seat, CoopRuntime rt)
        {
            if (idx >= _linkIcons.Count) return;
            Image icon = _linkIcons[idx];
            TextMeshProUGUI txt = _linkTexts[idx];
            Button retry = _rowRetryBtns[idx];

            if (!occupied || rt == null)
            {
                icon.gameObject.SetActive(false);
                txt.text = string.Empty;
                retry.gameObject.SetActive(false);
                return;
            }

            if (IsLocal(seat))
            {
                icon.gameObject.SetActive(true);
                icon.sprite = CoopUiAssets.GetLinkIcon(LinkIconKind.Connected);
                icon.color = CoopStyle.HpGreen;
                txt.text = "本机";
                txt.color = InkSoft;
                retry.gameObject.SetActive(false);
                return;
            }

            LinkState state;
            PeerId peer = new PeerId(seat);
            if (!rt.IsHost && seat == 0) state = rt.HostLinkState;
            else state = rt.LinkStateOf(peer);

            icon.gameObject.SetActive(true);
            switch (state)
            {
                case LinkState.Connected:
                    icon.sprite = CoopUiAssets.GetLinkIcon(LinkIconKind.Connected);
                    icon.color = CoopStyle.HpGreen;
                    txt.text = "已连接";
                    txt.color = CoopStyle.HpGreen;
                    retry.gameObject.SetActive(false);
                    break;
                case LinkState.Connecting:
                    icon.sprite = CoopUiAssets.GetLinkIcon(LinkIconKind.Connecting);
                    icon.color = InkSoft;
                    txt.text = "连接中";
                    txt.color = InkSoft;
                    retry.gameObject.SetActive(false);
                    break;
                case LinkState.Recovering:
                    icon.sprite = CoopUiAssets.GetLinkIcon(LinkIconKind.Recovering);
                    icon.color = Accent;
                    txt.text = "探测中";
                    txt.color = Accent;
                    retry.gameObject.SetActive(rt.IsHost);
                    retry.interactable = rt.IsHost;
                    break;
                default:
                    icon.sprite = CoopUiAssets.GetLinkIcon(LinkIconKind.LinkDead);
                    icon.color = CoopStyleEx.DangerInk;
                    txt.text = "已断开";
                    txt.color = CoopStyleEx.DangerInk;
                    retry.gameObject.SetActive(rt.IsHost);
                    retry.interactable = rt.IsHost;
                    break;
            }
        }

        private static void OnRetryRow(int rowIdx)
        {
            if (rowIdx < 0 || rowIdx >= _rowSeats.Length) return;
            int seat = _rowSeats[rowIdx];
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || seat < 0) return;

            PeerId peer = new PeerId(seat);
            bool ok = rt.RetryPeerLink(peer);
            Banner.Show(ok ? ("已向 " + peer + " 发出探测请求") : ("当前暂不可对 " + peer + " 发起探测"), 3f);
            Refresh();
        }

        private static void RefreshSegment(Button b, bool selected, bool canEdit)
        {
            if (b == null) return;
            b.interactable = canEdit;
            Color activeBg = selected ? Accent : CoopStyle.Parchment;
            Paint(b, canEdit || selected, activeBg);
            if (!canEdit && !selected)
            {
                var img = b.GetComponent<Image>();
                if (img != null) img.color = new Color(Slate.r, Slate.g, Slate.b, 0.30f);
            }
        }

        private static void OnJoinFieldEnd(string value)
        {
            string v = (value ?? "").Trim();
            string old = (DiceCoopPlugin.CfgJoin.Value ?? "").Trim();
            if (v == old) return;

            DiceCoopPlugin.CfgJoin.Value = v;

            bool saved = true;
            try
            {
                var inst = DiceCoopPlugin.Instance;
                if (inst != null && inst.Config != null) inst.Config.Save();
                else saved = false;
            }
            catch (Exception ex)
            {
                saved = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 加入地址写盘失败：" + ex.Message);
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 加入地址 -> 「" + v + "」" +
                (saved ? "（已写盘）" : "（写盘失败，只在本次运行内有效）"));

            Banner.Show(v.Length == 0
                ? "加入地址已清空"
                : "加入地址：「" + v + "」" + (saved ? "" : "（没写进 config）"), 5f);
        }

        private static void RefreshJoinRow()
        {
            if (_joinField == null) return;

            bool steam = WantSteam();
            var rtNow = DiceCoopPlugin.Runtime;
            bool hosting = rtNow != null && rtNow.Session != null && RunSync.AmHost;

            _joinField.interactable = !steam && !hosting;

            if (!steam && !_joinField.isFocused)
            {
                string cfg = DiceCoopPlugin.CfgJoin.Value ?? "";
                if (_joinField.text != cfg) _joinField.text = cfg;
            }

            var ph = _joinField.placeholder as TMP_Text;
            if (ph != null)
                ph.text = steam ? "Steam 模式靠邀请进房"
                        : hosting ? "你是房主 · 这里不用填，把你的 IP 发给朋友"
                        : "房主 IP 或 IP:端口";
        }

        internal static bool WantSteam()
        {
            string mode = (DiceCoopPlugin.CfgSteamMode?.Value ?? "").Trim();
            return DiceCoopPlugin.CfgUseSteam.Value && !mode.Equals("Off", StringComparison.OrdinalIgnoreCase);
        }

        private static string TransportText()
        {
            return WantSteam() ? "Steam 好友大厅" : "局域网 · IP 直连";
        }

        private static void OnToggleTransport()
        {
            bool toSteam = !WantSteam();

            DiceCoopPlugin.CfgUseSteam.Value = toSteam;
            DiceCoopPlugin.CfgSteamMode.Value = toSteam ? "GameAppId" : "Off";

            bool saved = true;
            try
            {
                var inst = DiceCoopPlugin.Instance;
                if (inst != null && inst.Config != null) inst.Config.Save();
                else saved = false;
            }
            catch (Exception ex)
            {
                saved = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 连接方式写盘失败：" + ex.Message);
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 连接方式 -> " +
                (toSteam ? "Steam 好友大厅" : "局域网 · IP 直连") +
                "（UseSteam=" + DiceCoopPlugin.CfgUseSteam.Value +
                "，SteamMode=" + DiceCoopPlugin.CfgSteamMode.Value +
                (saved ? "，已写盘）" : "，写盘失败，只在本次运行内有效）"));

            var rtNow = DiceCoopPlugin.Runtime;
            bool connectedNow = rtNow != null && rtNow.Session != null;
            string mode = toSteam ? "Steam 好友大厅" : "局域网 IP 直连";
            string line1 = "已切换为 " + mode + (saved ? "" : "（未写盘）");
            string line2 = connectedNow ? "当前房间不变，重开房间后生效" : "下次创建/加入房间时生效";
            // 横幅只有 660 宽（Banner 是 NoWrap 单行布局），长说明一律留在日志，不往横幅里塞。
            Banner.Show(line1 + "\n" + line2, 5f);

            Refresh();
        }

        private static string TunnelText()
        {
            if (WantSteam()) return "—";
            return DiceCoopPlugin.CfgTunnelMode.Value ? "开" : "关";
        }

        private static void OnToggleTunnel()
        {
            if (WantSteam())
            {
                Banner.Show("Steam 模式不使用穿透\n切回局域网即可调整", 4f);
                return;
            }

            bool on = !DiceCoopPlugin.CfgTunnelMode.Value;
            DiceCoopPlugin.CfgTunnelMode.Value = on;

            bool saved = true;
            try
            {
                var inst = DiceCoopPlugin.Instance;
                if (inst != null && inst.Config != null) inst.Config.Save();
                else saved = false;
            }
            catch (Exception ex)
            {
                saved = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 穿透模式写盘失败：" + ex.Message);
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 穿透模式 -> " + (on ? "开" : "关") +
                "（TunnelMode=" + DiceCoopPlugin.CfgTunnelMode.Value +
                (on ? "；MTU 1200 / 断线 20000ms / 心跳 500ms / 重连 500ms"
                    : "；MTU 自动 / 断线 10000ms / 心跳 1000ms / 重连 300ms") +
                (saved ? "，已写盘）" : "，写盘失败，只在本次运行内有效）"));

            var rtNow = DiceCoopPlugin.Runtime;
            bool connectedNow = rtNow != null && rtNow.Session != null;
            string line2 = connectedNow ? "当前房间不变，重开房间后生效" : "下次创建/加入房间时生效";
            // MTU / 心跳 / 断线容忍的具体数值已经写进日志，这里只回显开关结果。
            Banner.Show((on ? "穿透模式：开" : "穿透模式：关")
                + (saved ? "" : "（未写盘）") + "\n" + line2, 4.5f);

            Refresh();
        }

        private static bool IsLocal(int seat) => DiceCoopPlugin.LocalPeerIndex == seat;

        private static ulong SteamLobby(Diceomancer.Coop.CoopRuntime rt)
        {
            try
            {
                var steam = rt?.Session?.Transport as Diceomancer.Coop.SteamTransport;
                return steam != null ? steam.LobbyId : 0UL;
            }
            catch { return 0UL; }
        }

        private static string ConnLine(bool connected, Diceomancer.Coop.CoopRuntime rt)
        {
            try
            {
                var steam = rt?.Session?.Transport as Diceomancer.Coop.SteamTransport;
                if (steam != null)
                {
                    ulong id = steam.LobbyId;
                    return id != 0
                        ? (RunSync.AmHost ? "Steam 房间（好友列表里点「加入游戏」）· 大厅号 " + id
                                          : "Steam 房间 · 大厅号 " + id)
                        : "Steam 已就绪，还没有房间";
                }

                var lite = rt?.Session?.Transport as Diceomancer.Coop.LiteNetTransport;
                if (lite != null)
                {
                    string note = DiceCoopPlugin.SteamFallback;
                    string suffix = string.IsNullOrEmpty(note) ? "" : "　（" + note + "）";
                    string link = lite.LinkSummary();
                    string linkSuffix = string.IsNullOrEmpty(link) ? "" : "　［" + link + "］";
                    if (RunSync.AmHost)
                        return "局域网 · 本机 " + lite.HostAddress + ":" + lite.HostPort + suffix + linkSuffix;
                    return "局域网 · 连到 " + (Reconnect.LastTarget ?? "?") + suffix + linkSuffix;
                }

                return connected ? "已连接" : "还没有房间";
            }
            catch (Exception ex)
            {
                return "连接信息读不到：" + ex.Message;
            }
        }

        private static void Paint(Button b, bool on, Color onColor)
        {
            try
            {
                var img = b.GetComponent<Image>();
                if (img != null) img.color = on ? onColor : new Color(Slate.r, Slate.g, Slate.b, 0.42f);
            }
            catch { }
        }

        private static void SetLabel(Button b, string text)
        {
            try
            {
                var t = b.GetComponentInChildren<TextMeshProUGUI>();
                if (t != null && t.text != text) t.text = text;
            }
            catch { }
        }

        internal static void Tick()
        {
            if (_hideAt > 0f)
            {
                if (Time.unscaledTime >= _hideAt)
                {
                    _hideAt = -1f;
                    Hide();
                }
                return;
            }

            if (!Visible) return;
            if (!Input.GetMouseButtonDown(0)) return;

            try
            {
                var es = UnityEngine.EventSystems.EventSystem.current;
                if (es == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 没有 EventSystem，UI 点不到");
                    return;
                }

                var data = new UnityEngine.EventSystems.PointerEventData(es);
                data.position = Input.mousePosition;

                var hits = new System.Collections.Generic.List<UnityEngine.EventSystems.RaycastResult>();
                es.RaycastAll(data, hits);

                var sb = new System.Text.StringBuilder("[Coop][房间] 点击命中：");
                if (hits.Count == 0) sb.Append("(没有)");
                for (int i = 0; i < hits.Count && i < 4; i++)
                    sb.Append(" | ").Append(hits[i].gameObject.name);
                DiceCoopPlugin.Log?.LogInfo(sb.ToString());
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 射线诊断失败：" + ex.Message);
            }
        }

        private static void OnCreate()
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 点「创建房间」");
            LobbyFlow.HostRoom();
            Refresh();
        }

        internal static void PressForTest(string which)
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][自测] 按下「" + which + "」（等价于真人点这颗按钮）");
            switch (which)
            {
                case "create": OnCreate(); break;
                case "join": OnJoinRoom(); break;
                case "invite": OnInvite(); break;
                case "resume": OnResume(); break;
                case "start": OnStart(); break;
                case "leave": OnLeave(); break;
                case "back": OnBack(); break;
                case "scale": OnScale(); break;
                case "pool": OnPool(); break;
                case "reviveall": OnReviveAll(); break;
                default: DiceCoopPlugin.Log?.LogWarning("[Coop][自测] 不认识的按钮 " + which); break;
            }
        }

        private static void OnJoinRoom()
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 点「加入房间」");
            LobbyFlow.JoinRoom();
            Refresh();
        }

        private static void OnInvite()
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 点「邀请好友」");

            var rtNow = DiceCoopPlugin.Runtime;
            ulong lobbyNow = SteamLobby(rtNow);
            if (lobbyNow == 0)
            {
                string mode = (DiceCoopPlugin.CfgSteamMode?.Value ?? "").Trim();
                bool steamOff = !DiceCoopPlugin.CfgUseSteam.Value || mode.Equals("Off", StringComparison.OrdinalIgnoreCase);

                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][房间] 邀请失败：当前没有 Steam 大厅（传输=" +
                    (rtNow?.Session?.Transport?.GetType().Name ?? "无") + "，UseSteam=" +
                    DiceCoopPlugin.CfgUseSteam.Value + "，SteamMode=" + mode + "）");

                Banner.Show(steamOff
                    ? "当前是局域网房间，无法邀请 Steam 好友\n请离开后切到 Steam 再建房"
                    : "Steam 大厅尚未建立，无法邀请\n请查看 BepInEx 日志",
                    7f);
                Refresh();
                return;
            }

            if (!SteamJoin.InviteFriends())
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 邀请打开失败：大厅还没建好，或 Steam 没跑起来");
                Banner.Show("邀请界面打不开：房间还没建好，或者 Steam 没连上", 5f);
            }
            Refresh();
        }

        private static void OnResume()
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 点「接着上次」：" + CoopSave.Describe());
            if (!CoopSave.Has)
            {
                Banner.Show("没有可接着打的记录", 4f);
                Refresh();
                return;
            }
            LobbyFlow.HostRoom(true);
            Refresh();
        }

        private static void OnStart()
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 点「开始游戏」");
            LobbyFlow.RequestStart();
            Refresh();
        }

        private static void OnLeave()
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 点「离开房间」");
            LobbyFlow.LeaveRoom();
            Refresh();
        }

        private static void OnBack()
        {
            LobbyFlow.LeaveRoom();
            HideDeferred();
        }

        private static void SetEnemyMultiplier(int mul)
        {
            RoomSettings.EnemyHpMultiplier = mul;
            DiceCoopPlugin.Log?.LogInfo($"[Coop][房间] 敌人血量 → {mul} 倍（乘人数）");
            Refresh();
        }

        private static void SetSharedPool(bool shared)
        {
            RoomSettings.SharedDicePool = shared;
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 死锁改骰 → " +
                (shared ? "全队共用" : "各人一份") + "（仅最终 Boss「死锁」的改骰限次）");
            Banner.Show("仅最终 Boss「死锁」的改骰次数\n" + (shared ? "全队共用" : "各人一份"), 4f);
            DiceBudget.BroadcastSharedRule();
            Refresh();
        }

        private static void SetReviveAll(bool all)
        {
            RoomSettings.ReviveAll = all;
            DiceCoopPlugin.Log?.LogInfo($"[Coop][房间] 复活对象 → {(all ? "全队一起" : "一次一个")}");
            Refresh();
        }

        private static void OnScale() { RoomSettings.CycleEnemyMultiplier(); Refresh(); }
        private static void OnPool()
        {
            RoomSettings.SharedDicePool = !RoomSettings.SharedDicePool;
            DiceBudget.BroadcastSharedRule();
            Refresh();
        }
        private static void OnReviveAll() { RoomSettings.ToggleReviveAll(); Refresh(); }

        // ── 主菜单选项的隐显 ────────────────────────────────────

        private static GameObject _menuOptions;

        private static void HideMenuOptions()
        {
            try
            {
                if (_menuOptions == null)
                {
                    var mm = UnityEngine.Object.FindObjectOfType(Type.GetType("MainMenu, Assembly-CSharp"));
                    if (mm != null)
                    {
                        var f = mm.GetType().GetField("optionMenu",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        var v = f?.GetValue(mm) as Transform;
                        if (v != null) _menuOptions = v.gameObject;
                    }
                }

                if (_menuOptions != null) _menuOptions.SetActive(false);
            }
            catch { }
        }

        private static void RestoreMenuOptions()
        {
            try { if (_menuOptions != null) _menuOptions.SetActive(true); }
            catch { }
        }
    }

    internal static class RoomSettings
    {
        internal static int EnemyHpMultiplier = 1;
        internal static bool SharedDicePool = true;
        internal static bool ReviveAll;

        internal static void ToggleReviveAll()
        {
            ReviveAll = !ReviveAll;
            DiceCoopPlugin.Log?.LogInfo($"[Coop][房间] 复活对象 → {(ReviveAll ? "全队一起" : "一次一个")}");
        }

        internal static void AddRevive(int delta)
        {
            int v = DeathSync.RevivePercent + delta;
            if (v < 5) v = 5;
            if (v > 100) v = 100;
            DeathSync.RevivePercent = v;
            DiceCoopPlugin.Log?.LogInfo($"[Coop][房间] 复活血量 → {v}%");
        }

        internal static void CycleEnemyMultiplier()
        {
            EnemyHpMultiplier = EnemyHpMultiplier >= 3 ? 1 : EnemyHpMultiplier + 1;
            DiceCoopPlugin.Log?.LogInfo($"[Coop][房间] 敌人血量 → {EnemyHpMultiplier} 倍（乘人数）");
        }

        internal static int AscensionLevel;

        internal static void CycleAscension()
        {
            int max = AscensionControl.MaxLevel;
            if (max < 0) max = 20;
            AscensionLevel = AscensionLevel >= max ? 0 : AscensionLevel + 1;
            DiceCoopPlugin.Log?.LogInfo($"[Coop][房间] 进阶等级 → {AscensionLevel}（本职业上限 {max}）");
        }
    }
}
