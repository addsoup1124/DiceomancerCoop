// 文件路径: Diceomancer.Coop.Plugin/LinkStatusHud.cs
using System.Collections.Generic;
using Diceomancer.Coop;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    internal sealed class LinkStatusHud : MonoBehaviour
    {
        private static LinkStatusHud _instance;

        private CoopRuntime _rt;
        private readonly Dictionary<PeerId, LinkState> _peerStates = new Dictionary<PeerId, LinkState>();

        private Canvas _canvas;
        private GameObject _panelGo;
        private Image _panelBg;
        private Outline _fallbackOutline;
        private Image _statusIcon;
        private TextMeshProUGUI _titleText;
        private TextMeshProUGUI _subText;
        private Button _retryBtn;
        private Button _leaveBtn;

        private PeerId _focusPeer = PeerId.None;
        private bool _subscribed;
        private bool _lastTerminated;
        private bool _lastApplyingResync;
        private bool _lastIdentityValid = true;

        internal static void Initialize(CoopRuntime rt)
        {
            if (rt == null)
            {
                Dispose();
                return;
            }

            if (_instance == null)
            {
                Canvas canvas = CoopStyleEx.CreateOverlayCanvas("CoopLinkHudCanvas", CoopStyle.SortingOrder + 5);
                LinkStatusHud hud = canvas.gameObject.AddComponent<LinkStatusHud>();
                hud._canvas = canvas;
                hud.BuildUi(canvas.transform);
                _instance = hud;
            }
            _instance.Bind(rt);
        }

        internal static void Refresh()
        {
            if (_instance != null) _instance.RefreshUi();
        }

        /// <summary>
        /// 供 DiceCoopPlugin.RunFrame() 调用：仅监测无事件通知的状态位边沿变化
        /// （IsApplyingResync / IdentityValid / Terminated），不轮询网络。
        /// </summary>
        internal static void SyncNonLinkFlags()
        {
            if (_instance == null || _instance._rt == null) return;
            CoopRuntime rt = _instance._rt;
            if (rt.Terminated != _instance._lastTerminated ||
                rt.IsApplyingResync != _instance._lastApplyingResync ||
                rt.IdentityValid != _instance._lastIdentityValid)
            {
                _instance.RefreshUi();
            }
        }

        internal static void Dispose()
        {
            if (_instance != null)
            {
                _instance.Unbind();
                if (_instance._canvas != null)
                {
                    UnityEngine.Object.Destroy(_instance._canvas.gameObject);
                }
                _instance = null;
            }
        }

        private void BuildUi(Transform root)
        {
            Image panel = CoopStyleEx.NewFramedPanel(
                root,
                "LinkStatusPanel",
                new Vector2(0.5f, 1f),
                new Vector2(0.5f, 1f),
                new Vector2(0f, -86f),
                new Vector2(580f, 84f),
                null,
                true
            );
            _panelGo = panel.gameObject;
            _panelBg = panel;
            _fallbackOutline = panel.GetComponent<Outline>();

            _statusIcon = CoopStyleEx.NewLinkIcon(
                panel.transform,
                "StateIcon",
                LinkIconKind.Connecting,
                CoopStyle.Ink,
                new Vector2(0f, 0.5f),
                new Vector2(0f, 0.5f),
                new Vector2(34f, 0f),
                new Vector2(36f, 36f)
            );

            _titleText = CoopStyleEx.NewTmpText(
                panel.transform,
                "Title",
                string.Empty,
                20f,
                CoopStyle.Ink,
                TextAlignmentOptions.Left,
                new Vector2(0f, 0.5f),
                new Vector2(0f, 0.5f),
                new Vector2(185f, 14f),
                new Vector2(246f, 28f)
            );

            _subText = CoopStyleEx.NewTmpText(
                panel.transform,
                "Subtitle",
                string.Empty,
                15f,
                CoopStyle.InkSoft,
                TextAlignmentOptions.Left,
                new Vector2(0f, 0.5f),
                new Vector2(0f, 0.5f),
                new Vector2(185f, -14f),
                new Vector2(246f, 24f)
            );

            _retryBtn = CoopStyleEx.NewButton(
                panel.transform,
                "RetryBtn",
                "重新探测",
                17f,
                CoopStyle.Accent,
                CoopStyle.Ink,
                new Vector2(1f, 0.5f),
                new Vector2(1f, 0.5f),
                new Vector2(-180f, 0f),
                new Vector2(118f, 44f),
                OnClickRetry
            );

            _leaveBtn = CoopStyleEx.NewButton(
                panel.transform,
                "LeaveBtn",
                "离开房间",
                17f,
                CoopStyle.ParchmentDark,
                CoopStyle.Ink,
                new Vector2(1f, 0.5f),
                new Vector2(1f, 0.5f),
                new Vector2(-64f, 0f),
                new Vector2(104f, 44f),
                OnClickLeave
            );

            _panelGo.SetActive(false);
        }

        private void Bind(CoopRuntime rt)
        {
            Unbind();
            _rt = rt;
            _peerStates.Clear();
            _focusPeer = PeerId.None;

            if (_rt == null)
            {
                if (_panelGo != null) _panelGo.SetActive(false);
                return;
            }

            _rt.PeerLinkStateChanged += OnPeerLinkStateChanged;
            _rt.LinkRestored += OnLinkRestored;
            _rt.RoomTerminated += OnRoomTerminated;
            _subscribed = true;

            RefreshUi();
        }

        private void Unbind()
        {
            if (_subscribed && _rt != null)
            {
                _rt.PeerLinkStateChanged -= OnPeerLinkStateChanged;
                _rt.LinkRestored -= OnLinkRestored;
                _rt.RoomTerminated -= OnRoomTerminated;
            }
            _subscribed = false;
            _rt = null;
            _peerStates.Clear();
            _focusPeer = PeerId.None;
        }

        private void OnDestroy()
        {
            Unbind();
        }

        private void OnPeerLinkStateChanged(PeerId peer, LinkState state)
        {
            if (_rt == null) return;
            _peerStates[peer] = state;
            RefreshUi();
        }

        private void OnLinkRestored(PeerId peer)
        {
            _peerStates[peer] = LinkState.Connected;
            Banner.ShowSuccess("联机连接已恢复", 3f);
            RefreshUi();
        }

        private void OnRoomTerminated(string reason)
        {
            // RoomExit 已订阅 RoomTerminated 并负责回主菜单，此处只做 HUD 隐藏与状态清理
            _peerStates.Clear();
            _focusPeer = PeerId.None;
            _lastTerminated = true;
            if (_panelGo != null) _panelGo.SetActive(false);
        }

        private void RefreshUi()
        {
            if (_panelGo == null) return;
            if (_rt == null || _rt.Terminated)
            {
                _lastTerminated = _rt != null && _rt.Terminated;
                _panelGo.SetActive(false);
                return;
            }

            _lastTerminated = _rt.Terminated;
            _lastApplyingResync = _rt.IsApplyingResync;
            _lastIdentityValid = _rt.IdentityValid;

            if (_lastApplyingResync)
            {
                ShowBannerState(
                    LinkIconKind.Recovering,
                    CoopStyle.Accent,
                    CoopStyleEx.WarnBg,
                    "正在对齐局内状态…",
                    "请稍候，期间出牌将暂缓提交",
                    false,
                    true
                );
                return;
            }

            if (!_lastIdentityValid)
            {
                ShowBannerState(
                    LinkIconKind.LinkDead,
                    CoopStyleEx.DangerInk,
                    CoopStyleEx.RejectBg,
                    "联机身份校验异常",
                    "建议离开房间后重新加入",
                    false,
                    true
                );
                return;
            }

            LinkState worstState;
            PeerId targetPeer = PeerId.None;

            if (!_rt.IsHost)
            {
                worstState = _rt.HostLinkState;
                targetPeer = PeerId.Host;
            }
            else
            {
                worstState = LinkState.Connected;
                int worstRank = 0;

                // ① 先全量扫描 Roster 中所有活跃座位（覆盖尚未收到首条事件的初始 Connecting 客机）
                IReadOnlyList<int> roster = _rt.Roster;
                if (roster != null)
                {
                    for (int i = 0; i < roster.Count; i++)
                    {
                        PeerId p = new PeerId(roster[i]);
                        if (!p.IsValid || p == _rt.LocalPeer) continue;

                        LinkState live = _rt.LinkStateOf(p);
                        _peerStates[p] = live;

                        int rank = SeverityRank(live);
                        if (rank > worstRank)
                        {
                            worstRank = rank;
                            worstState = live;
                            targetPeer = p;
                        }
                    }
                }

                // ② 补充扫描事件缓存中暂未进入 Roster 的早期 Peer
                List<PeerId> cachedKeys = new List<PeerId>(_peerStates.Keys);
                for (int i = 0; i < cachedKeys.Count; i++)
                {
                    PeerId p = cachedKeys[i];
                    if (!p.IsValid || p == _rt.LocalPeer) continue;

                    LinkState live = _rt.LinkStateOf(p);
                    _peerStates[p] = live;

                    int rank = SeverityRank(live);
                    if (rank > worstRank)
                    {
                        worstRank = rank;
                        worstState = live;
                        targetPeer = p;
                    }
                }
            }

            _focusPeer = targetPeer;

            switch (worstState)
            {
                case LinkState.Connected:
                    _panelGo.SetActive(false);
                    break;

                case LinkState.Connecting:
                    ShowBannerState(
                        LinkIconKind.Connecting,
                        CoopStyle.Ink,
                        CoopStyle.Parchment,
                        _rt.IsHost ? ("正在等待 " + targetPeer + " 接入…") : "正在建立联机通道…",
                        "已进入大厅，尚未收到对方首包",
                        false,
                        true
                    );
                    break;

                case LinkState.Recovering:
                    ShowBannerState(
                        LinkIconKind.Recovering,
                        CoopStyle.Accent,
                        CoopStyleEx.WarnBg,
                        _rt.IsHost ? (targetPeer + " 连接波动，探测中…") : "与房主连接中断，探测中…",
                        "可手动重新探测，或随时离开",
                        true,
                        true
                    );
                    break;

                case LinkState.LinkDead:
                    ShowBannerState(
                        LinkIconKind.LinkDead,
                        CoopStyleEx.DangerInk,
                        CoopStyleEx.RejectBg,
                        _rt.IsHost ? (targetPeer + " 连接已断开") : "与房主连接已断开",
                        "停止自动重连，请手动探测或退房",
                        true,
                        true
                    );
                    break;
            }
        }

        private void ShowBannerState(
            LinkIconKind iconKind,
            Color iconAndBorderTint,
            Color panelTint,
            string title,
            string subtitle,
            bool showRetry,
            bool showLeave)
        {
            _panelGo.SetActive(true);
            bool hasArt = _panelBg.sprite != null && _panelBg.sprite != CoopStyle.RoundSprite();
            _panelBg.color = hasArt ? TintOnArt(panelTint) : panelTint;

            if (_fallbackOutline != null)
            {
                _fallbackOutline.effectColor = iconAndBorderTint;
            }

            _statusIcon.sprite = CoopUiAssets.GetLinkIcon(iconKind);
            _statusIcon.color = iconAndBorderTint;
            _titleText.text = title;
            _subText.text = subtitle;

            _retryBtn.gameObject.SetActive(showRetry);
            _retryBtn.interactable = showRetry && _focusPeer.IsValid;
            _leaveBtn.gameObject.SetActive(showLeave);
            _leaveBtn.interactable = true;
        }

        private static Color TintOnArt(Color target)
        {
            if (target == CoopStyleEx.RejectBg) return new Color(1f, 0.90f, 0.88f, 0.98f);
            if (target == CoopStyleEx.WarnBg) return new Color(1f, 0.95f, 0.82f, 0.98f);
            return Color.white;
        }

        private static int SeverityRank(LinkState state)
        {
            switch (state)
            {
                case LinkState.LinkDead: return 3;
                case LinkState.Recovering: return 2;
                case LinkState.Connecting: return 1;
                default: return 0;
            }
        }

        private void OnClickRetry()
        {
            if (_rt == null || !_focusPeer.IsValid)
            {
                if (_subText != null) _subText.text = "未定位到目标连接，请尝试离开重进";
                return;
            }

            bool ok = _rt.RetryPeerLink(_focusPeer);
            if (ok)
            {
                _subText.text = "已向 " + _focusPeer + " 发出探测，等待回应…";
                _retryBtn.interactable = false;
            }
            else
            {
                _subText.text = "当前暂不可探测，请稍后再试或离开房间";
            }
        }

        private void OnClickLeave()
        {
            RoomExit.LeaveToMainMenu("已主动离开联机房间");
        }
    }
}
