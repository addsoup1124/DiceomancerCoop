// 文件路径: Diceomancer.Coop.Plugin/Banner.cs
using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    internal enum BannerTone
    {
        Normal = 0,
        Success = 1,
        Reject = 2
    }

    /// <summary>
    /// 顶部中间的羊皮纸丝带横幅：统一承接状态提示（Normal/Success）与操作被拒提示（Reject）。
    ///
    /// 纯表现层淡出，由 <see cref="Tick"/> 按 <see cref="Time.unscaledTime"/> 推进，不依赖 Coroutine，
    /// 因此无论调用源处于何种 active 状态都不会失效，也不会与其它顶部弹窗重叠抢占。
    /// 始终保持 blocksRaycasts = false，绝不截断鼠标/点击操作。
    /// </summary>
    internal static class Banner
    {
        private const float Width = 660f;
        private const float Height = 58f;

        private static GameObject _root;
        private static CanvasGroup _group;
        private static Image _panel;
        private static Outline _fallbackBorder;
        private static Image _icon;
        private static TextMeshProUGUI _text;
        private static float _hideAt;
        private static bool _built;

        /// <summary>兼容既有调用：挂一条普通消息，<paramref name="seconds"/> 秒后淡出。</summary>
        internal static void Show(string text, float seconds = 4f)
        {
            Show(text, BannerTone.Normal, seconds);
        }

        internal static void ShowSuccess(string text, float seconds = 3f)
        {
            Show(text, BannerTone.Success, seconds);
        }

        internal static void ShowReject(string text, float seconds = 3.5f)
        {
            Show(text, BannerTone.Reject, seconds);
        }

        internal static void Show(string text, BannerTone tone, float seconds = 4f)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) return;
                if (!_built) Build();
                if (_root == null) return;

                ApplyTone(tone);
                _text.text = text;
                _root.SetActive(true);
                _hideAt = Time.unscaledTime + (seconds <= 0.1f ? 4f : seconds);
                if (_group != null) _group.alpha = 1f;

                DiceCoopPlugin.Log?.LogInfo("[Coop][提示] " + text);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][提示] 显示失败：" + ex.Message);
            }
        }

        internal static void Tick()
        {
            if (!_built || _root == null || !_root.activeSelf) return;

            float left = _hideAt - Time.unscaledTime;
            if (left <= 0f)
            {
                _root.SetActive(false);
                return;
            }
            if (_group != null) _group.alpha = left < 0.6f ? Mathf.Clamp01(left / 0.6f) : 1f;
        }

        private static void ApplyTone(BannerTone tone)
        {
            bool hasRibbonArt = _panel.sprite != null && _panel.sprite != CoopStyle.RoundSprite();

            switch (tone)
            {
                case BannerTone.Success:
                    _panel.color = hasRibbonArt ? new Color(0.94f, 1f, 0.94f, 0.98f) : CoopStyle.Parchment;
                    if (_fallbackBorder != null) _fallbackBorder.effectColor = CoopStyle.HpGreen;
                    _text.color = CoopStyle.Ink;
                    if (_icon != null)
                    {
                        _icon.sprite = CoopUiAssets.IconCheck ?? CoopStyle.CircleSprite();
                        _icon.color = CoopStyle.HpGreen;
                        _icon.gameObject.SetActive(true);
                    }
                    break;

                case BannerTone.Reject:
                    _panel.color = hasRibbonArt ? new Color(1f, 0.90f, 0.88f, 0.98f) : CoopStyleEx.RejectBg;
                    if (_fallbackBorder != null) _fallbackBorder.effectColor = CoopStyleEx.DangerInk;
                    _text.color = CoopStyleEx.DangerInk;
                    if (_icon != null)
                    {
                        _icon.sprite = CoopUiAssets.IconAlert ?? CoopStyle.CircleSprite();
                        _icon.color = CoopStyleEx.DangerInk;
                        _icon.gameObject.SetActive(true);
                    }
                    break;

                default:
                    _panel.color = hasRibbonArt ? Color.white : CoopStyle.Parchment;
                    if (_fallbackBorder != null) _fallbackBorder.effectColor = CoopStyle.Frame;
                    _text.color = CoopStyle.Ink;
                    if (_icon != null) _icon.gameObject.SetActive(false);
                    break;
            }
        }

        private static void Build()
        {
            try
            {
                _root = new GameObject("DiceomancerCoopBanner");
                UnityEngine.Object.DontDestroyOnLoad(_root);

                Canvas canvas = _root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = CoopStyle.SortingOrder + 10;
                CanvasScaler scaler = _root.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                scaler.matchWidthOrHeight = 0.5f;

                _group = _root.AddComponent<CanvasGroup>();
                _group.blocksRaycasts = false;
                _group.interactable = false;

                Sprite ribbon = CoopUiAssets.RibbonBanner;
                Image img = CoopStyle.NewImage(
                    _root.transform,
                    "Panel",
                    Vector2.zero,
                    Vector2.zero,
                    Vector2.zero,
                    new Vector2(Width, Height),
                    Color.white,
                    ribbon
                );
                _panel = img;
                RectTransform rt = img.rectTransform;
                rt.anchorMin = new Vector2(0.5f, 1f);
                rt.anchorMax = new Vector2(0.5f, 1f);
                rt.pivot = new Vector2(0.5f, 1f);
                rt.anchoredPosition = new Vector2(0f, -18f);
                img.raycastTarget = false;

                if (ribbon == CoopStyle.RoundSprite())
                {
                    CoopStyle.Feather(rt, 3f, CoopStyle.Frame);
                    _fallbackBorder = rt.GetComponent<Outline>();
                }

                _icon = CoopStyle.NewImage(
                    rt,
                    "ToneIcon",
                    new Vector2(0f, 0.5f),
                    new Vector2(0f, 0.5f),
                    new Vector2(46f, 0f),
                    new Vector2(26f, 26f),
                    CoopStyle.Ink,
                    CoopUiAssets.IconAlert ?? CoopStyle.CircleSprite()
                );
                _icon.preserveAspect = true;
                _icon.gameObject.SetActive(false);

                _text = CoopStyle.NewText(
                    rt,
                    "Text",
                    string.Empty,
                    20f,
                    CoopStyle.Ink,
                    TextAlignmentOptions.Center,
                    Vector2.zero,
                    Vector2.one,
                    new Vector2(10f, 0f),
                    new Vector2(-116f, -6f)
                );
                _text.alignment = TextAlignmentOptions.Center;
                _text.raycastTarget = false;

                _root.SetActive(false);
                _built = true;
            }
            catch (Exception ex)
            {
                _built = false;
                _root = null;
                DiceCoopPlugin.Log?.LogWarning("[Coop][提示] 搭横幅失败：" + ex.Message);
            }
        }

        internal static void Destroy()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
            _panel = null;
            _fallbackBorder = null;
            _icon = null;
            _text = null;
            _built = false;
        }
    }
}
