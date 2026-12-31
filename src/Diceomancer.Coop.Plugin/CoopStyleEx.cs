// 文件路径: Diceomancer.Coop.Plugin/CoopStyleEx.cs
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    internal static class CoopStyleEx
    {
        internal static readonly Color WarnBg = new Color(0.953f, 0.867f, 0.678f, 0.98f);
        internal static readonly Color RejectBg = new Color(0.953f, 0.875f, 0.843f, 0.98f);
        internal static readonly Color DangerInk = new Color(0.620f, 0.165f, 0.169f, 1f);

        internal static Canvas CreateOverlayCanvas(string name, int sortingOrder)
        {
            GameObject go = new GameObject(name);
            UnityEngine.Object.DontDestroyOnLoad(go);

            Canvas canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = sortingOrder;

            CanvasScaler scaler = go.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            go.AddComponent<GraphicRaycaster>();
            return canvas;
        }

        internal static Image NewFramedPanel(
            Transform parent,
            string name,
            Vector2 aMin,
            Vector2 aMax,
            Vector2 pos,
            Vector2 size,
            Color? tint = null,
            bool raycastTarget = true)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);

            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;

            Image img = go.AddComponent<Image>();
            Sprite panelSprite = CoopUiAssets.PanelParchment;
            img.sprite = panelSprite;
            img.type = Image.Type.Sliced;
            bool hasArt = panelSprite != null && panelSprite != CoopStyle.RoundSprite();
            img.color = tint ?? (hasArt ? Color.white : CoopStyle.Parchment);
            img.raycastTarget = raycastTarget;

            if (!hasArt)
            {
                Outline outer = go.AddComponent<Outline>();
                outer.effectColor = CoopStyle.Frame;
                outer.effectDistance = new Vector2(2f, -2f);
            }
            return img;
        }

        internal static Button NewButton(
            Transform parent,
            string name,
            string label,
            float fontSize,
            Color bgTint,
            Color textColor,
            Vector2 aMin,
            Vector2 aMax,
            Vector2 pos,
            Vector2 size,
            UnityAction onClick)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);

            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;

            Image img = go.AddComponent<Image>();
            img.sprite = CoopUiAssets.ButtonHanddrawn;
            img.type = Image.Type.Sliced;
            img.color = bgTint;
            img.raycastTarget = true;

            if (img.sprite == CoopStyle.RoundSprite())
            {
                Outline border = go.AddComponent<Outline>();
                border.effectColor = CoopStyle.Frame;
                border.effectDistance = new Vector2(1.5f, -1.5f);
            }

            Button btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            ColorBlock cb = btn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.06f, 1.04f, 1.00f, 1f);
            cb.pressedColor = new Color(0.86f, 0.82f, 0.76f, 1f);
            cb.disabledColor = new Color(0.65f, 0.65f, 0.65f, 0.60f);
            cb.fadeDuration = 0.08f;
            btn.colors = cb;

            if (onClick != null) btn.onClick.AddListener(onClick);

            NewTmpText(go.transform, "Label", label, fontSize, textColor,
                TextAlignmentOptions.Center, Vector2.zero, Vector2.one, Vector2.zero, new Vector2(-12f, -6f));

            return btn;
        }

        internal static Image NewPill(
            Transform parent,
            string name,
            Color bgTint,
            Vector2 aMin,
            Vector2 aMax,
            Vector2 pos,
            Vector2 size,
            bool raycastTarget = false)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);

            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;

            Image img = go.AddComponent<Image>();
            img.sprite = CoopUiAssets.ButtonHanddrawn;
            img.type = Image.Type.Sliced;
            img.color = bgTint;
            img.raycastTarget = raycastTarget;
            return img;
        }

        internal static Image NewLinkIcon(
            Transform parent,
            string name,
            LinkIconKind kind,
            Color tint,
            Vector2 aMin,
            Vector2 aMax,
            Vector2 pos,
            Vector2 size)
        {
            return NewIconImage(parent, name, CoopUiAssets.GetLinkIcon(kind), tint, aMin, aMax, pos, size);
        }

        internal static Image NewCheckIcon(Transform parent, string name, Color tint, Vector2 pos, float size = 22f)
        {
            Sprite sp = CoopUiAssets.IconCheck;
            if (sp != null)
            {
                return NewIconImage(parent, name, sp, tint, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), pos, new Vector2(size, size));
            }
            GameObject root = new GameObject(name);
            root.transform.SetParent(parent, false);
            RectTransform rt = root.AddComponent<RectTransform>();
            rt.anchoredPosition = pos;
            rt.sizeDelta = new Vector2(size, size);
            Image dummy = root.AddComponent<Image>();
            dummy.color = new Color(0f, 0f, 0f, 0f);
            dummy.raycastTarget = false;

            CreateBar(root.transform, "Short", new Vector2(-size * 0.18f, -size * 0.08f), new Vector2(size * 0.38f, 3f), -42f, tint);
            CreateBar(root.transform, "Long", new Vector2(size * 0.14f, size * 0.02f), new Vector2(size * 0.68f, 3f), 48f, tint);
            return dummy;
        }

        internal static Image NewAlertIcon(Transform parent, string name, Color tint, Vector2 aMin, Vector2 aMax, Vector2 pos, float size = 28f)
        {
            Sprite sp = CoopUiAssets.IconAlert;
            if (sp != null && sp != CoopStyle.CircleSprite())
            {
                return NewIconImage(parent, name, sp, tint, aMin, aMax, pos, new Vector2(size, size));
            }
            GameObject root = new GameObject(name);
            root.transform.SetParent(parent, false);
            RectTransform rt = root.AddComponent<RectTransform>();
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.anchoredPosition = pos;
            rt.sizeDelta = new Vector2(size, size);
            Image bg = root.AddComponent<Image>();
            bg.sprite = CoopStyle.CircleSprite();
            bg.color = new Color(tint.r, tint.g, tint.b, 0.18f);
            bg.raycastTarget = false;

            CreateBar(root.transform, "Stem", new Vector2(0f, size * 0.12f), new Vector2(3.5f, size * 0.36f), 0f, tint);
            CreateBar(root.transform, "Dot", new Vector2(0f, -size * 0.22f), new Vector2(4f, 4f), 0f, tint);
            return bg;
        }

        internal static Button NewHanddrawnCloseButton(Transform parent, string name, Vector2 aMin, Vector2 aMax, Vector2 pos, float size, UnityAction onClick)
        {
            Sprite sp = CoopUiAssets.IconClose;
            if (sp == null)
            {
                return CoopStyle.NewCloseButton(parent, name, aMin, aMax, pos, new Vector2(size, size), onClick);
            }

            Button btn = NewButton(parent, name, string.Empty, 16f, CoopStyle.ParchmentDark, CoopStyle.Ink, aMin, aMax, pos, new Vector2(size, size), onClick);
            NewIconImage(btn.transform, "Cross", sp, CoopStyle.Ink, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(size * 0.56f, size * 0.56f));
            return btn;
        }

        internal static TextMeshProUGUI NewTmpText(
            Transform parent,
            string name,
            string text,
            float size,
            Color color,
            TextAlignmentOptions align,
            Vector2 aMin,
            Vector2 aMax,
            Vector2 pos,
            Vector2 sizeDelta)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);

            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.anchoredPosition = pos;
            rt.sizeDelta = sizeDelta;

            TextMeshProUGUI tmp = go.AddComponent<TextMeshProUGUI>();
            TMP_FontAsset font = CoopStyle.Font();
            if (font != null) tmp.font = font;
            tmp.text = text;
            tmp.fontSize = size;
            tmp.color = color;
            tmp.alignment = align;
            tmp.textWrappingMode = TextWrappingModes.Normal;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.raycastTarget = false;
            return tmp;
        }

        private static Image NewIconImage(Transform parent, string name, Sprite sprite, Color tint, Vector2 aMin, Vector2 aMax, Vector2 pos, Vector2 size)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);

            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;

            Image img = go.AddComponent<Image>();
            img.sprite = sprite;
            img.color = tint;
            img.preserveAspect = true;
            img.raycastTarget = false;
            return img;
        }

        private static void CreateBar(Transform parent, string name, Vector2 pos, Vector2 size, float zRot, Color color)
        {
            GameObject bar = new GameObject(name);
            bar.transform.SetParent(parent, false);
            RectTransform rt = bar.AddComponent<RectTransform>();
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            rt.localRotation = Quaternion.Euler(0f, 0f, zRot);
            Image img = bar.AddComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
        }
    }
}
