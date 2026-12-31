using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 联机侧自绘 UI 的共用零件：羊皮纸配色、圆角九宫格贴图、文字/图片工厂。
    ///
    /// 画风对齐游戏本身：羊皮纸底 + 深棕描边 + 手写体标题 + 圆角按钮。
    /// 字体**必须借游戏自己的 TMP 字体资源** —— 用系统 Arial 的话中文会全变成方块。
    ///
    /// 面板一律：
    ///   · 不铺全屏遮罩（否则游戏就点不动了）；
    ///   · `sortingOrder = 100`（浮在游戏普通 UI 之上一点点，不是最上层）；
    ///   · 只在自己的矩形里吃点击。
    /// </summary>
    internal static class CoopStyle
    {
        internal static readonly Color Parchment = new Color(0.949f, 0.898f, 0.788f, 0.98f);
        internal static readonly Color ParchmentDark = new Color(0.878f, 0.808f, 0.667f, 1f);
        internal static readonly Color Ink = new Color(0.235f, 0.180f, 0.125f, 1f);
        internal static readonly Color InkSoft = new Color(0.400f, 0.330f, 0.245f, 1f);
        internal static readonly Color Frame = new Color(0.412f, 0.298f, 0.180f, 1f);
        internal static readonly Color Accent = new Color(0.945f, 0.545f, 0.180f, 1f);
        internal static readonly Color Slate = new Color(0.376f, 0.435f, 0.470f, 1f);
        internal static readonly Color HpGreen = new Color(0.404f, 0.729f, 0.400f, 1f);
        internal static readonly Color HpRed = new Color(0.827f, 0.353f, 0.294f, 1f);

        internal const int SortingOrder = 100;

        private static Sprite _round;
        private static TMP_FontAsset _font;

        // ── 画布 ────────────────────────────────────────────────

        /// <summary>建一个不挡操作的 overlay 画布。</summary>
        internal static GameObject NewCanvas(string name)
        {
            var root = new GameObject(name);
            UnityEngine.Object.DontDestroyOnLoad(root);

            var canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = SortingOrder;

            var scaler = root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            root.AddComponent<GraphicRaycaster>();
            return root;
        }

        // ── 零件 ────────────────────────────────────────────────

        internal static Image NewImage(Transform parent, string name, Vector2 aMin, Vector2 aMax,
                                       Vector2 pos, Vector2 size, Color color, Sprite sprite = null,
                                       Vector2? pivot = null)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.transform.SetParent(parent, false);

            var img = go.GetComponent<Image>();
            img.color = color;
            if (sprite != null) { img.sprite = sprite; if (sprite.border != Vector4.zero) img.type = Image.Type.Sliced; }
            img.raycastTarget = false;

            var rt = img.rectTransform;
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.pivot = pivot ?? new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return img;
        }

        /// <summary>
        /// 自己画的关闭叉：两根 45° 斜条拼起来。
        /// 用户 m02818：借来的 TMP 字体里没有 ✕ 这个字形，屏幕上显示成一个方框（豆腐），
        /// 所以别再用文字画叉。返回的是那个吃点击的透明方块（Button 挂在它身上）。
        /// </summary>
        internal static Button NewCloseButton(Transform parent, string name, Vector2 aMin, Vector2 aMax,
                                              Vector2 pos, Vector2 size, UnityEngine.Events.UnityAction onClick)
        {
            var hit = NewImage(parent, name, aMin, aMax, pos, size, new Color(1f, 1f, 1f, 0f), null);
            if (hit == null) return null;
            hit.raycastTarget = true;

            var btn = hit.gameObject.AddComponent<Button>();
            btn.targetGraphic = hit;
            btn.transition = Selectable.Transition.None;
            if (onClick != null) btn.onClick.AddListener(onClick);

            var ink = new Color(0.88f, 0.85f, 0.79f, 0.95f);
            float side = Mathf.Min(size.x, size.y);
            float len = side * 0.58f;
            float thick = Mathf.Max(2.5f, side * 0.075f);
            for (int i = 0; i < 2; i++)
            {
                var bar = NewImage(hit.transform, "Bar" + i,
                                   new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                   Vector2.zero, new Vector2(len, thick), ink, null);
                if (bar == null) continue;
                bar.rectTransform.localRotation = Quaternion.Euler(0f, 0f, i == 0 ? 45f : -45f);
            }
            return btn;
        }

        /// <summary>和 <see cref="NewImage"/> 一样，只是贴的是 RenderTexture 而不是 Sprite。</summary>
        internal static RawImage NewRawImage(Transform parent, string name, Vector2 aMin, Vector2 aMax,
                                            Vector2 pos, Vector2 size, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage));
            go.transform.SetParent(parent, false);

            var img = go.GetComponent<RawImage>();
            img.color = color;
            img.raycastTarget = false;

            var rt = img.rectTransform;
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return img;
        }

        internal static TextMeshProUGUI NewText(Transform parent, string name, string text, float size, Color color,
                                                TextAlignmentOptions align, Vector2 aMin, Vector2 aMax,
                                                Vector2 pos, Vector2 sizeDelta)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer));
            go.transform.SetParent(parent, false);

            var t = go.AddComponent<TextMeshProUGUI>();
            var font = Font();
            if (font != null) t.font = font;
            t.text = text;
            t.fontSize = size;
            t.color = color;
            t.alignment = align;
            t.raycastTarget = false;
            t.textWrappingMode = TextWrappingModes.NoWrap;

            var rt = t.rectTransform;
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = sizeDelta;
            return t;
        }

        internal static void Feather(RectTransform rt, float inset, Color color)
        {
            var outline = rt.gameObject.AddComponent<Outline>();
            outline.effectColor = color;
            outline.effectDistance = new Vector2(inset, inset);
        }

        /// <summary>圆角九宫格贴图（64×64，圆角 20）。</summary>
        internal static Sprite RoundSprite()
        {
            if (_round != null) return _round;

            const int s = 64, r = 20;
            var tex = new Texture2D(s, s, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;

            var px = new Color32[s * s];
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    float fx = Mathf.Min(x, s - 1 - x);
                    float fy = Mathf.Min(y, s - 1 - y);
                    float a;
                    if (fx >= r || fy >= r) a = 1f;
                    else
                    {
                        float dx = r - fx, dy = r - fy;
                        a = Mathf.Clamp01(r - Mathf.Sqrt(dx * dx + dy * dy) + 0.5f);
                    }
                    px[y * s + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
            }

            tex.SetPixels32(px);
            tex.Apply(false, false);

            var border = new Vector4(r, r, r, r);
            _round = Sprite.Create(tex, new Rect(0f, 0f, s, s), new Vector2(0.5f, 0.5f), 100f, 0,
                                   SpriteMeshType.FullRect, border);
            return _round;
        }

        internal static TMP_FontAsset Font()
        {
            if (_font != null) return _font;

            try
            {
                foreach (var t in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
                    if (t != null && HasGlyph(t, '联') && HasGlyph(t, '机')) { _font = t; return _font; }

                foreach (var t in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
                    if (t != null) { _font = t; return _font; }
            }
            catch { }

            _font = TMP_Settings.defaultFontAsset;
            return _font;
        }

        private static bool HasGlyph(TMP_FontAsset font, char c)
        {
            try { return font.characterLookupTable != null && font.characterLookupTable.ContainsKey(c); }
            catch { return false; }
        }
        /// <summary>实心圆（滑块把手用）。64×64，边缘做过抗锯齿。</summary>
        internal static Sprite CircleSprite()
        {
            const int n = 64;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
            float r = (n - 1) / 2f;
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float dx = x - r, dy = y - r;
                float d = Mathf.Sqrt(dx * dx + dy * dy);
                float a = Mathf.Clamp01(r - d);
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
            }
            tex.Apply();
            tex.wrapMode = TextureWrapMode.Clamp;
            return Sprite.Create(tex, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f));
        }
    }
}
