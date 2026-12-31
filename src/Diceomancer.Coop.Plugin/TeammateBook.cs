// 文件路径: Diceomancer.Coop.Plugin/TeammateBook.cs
using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 队友完整牌组 / 遗物图鉴浮窗（从队友详情页的「查看全部遗物 / 查看完整牌组」打开）。
    ///
    /// P2 改造要点：
    /// 1. 使用 CoopStyleEx.NewFramedPanel（手绘羊皮纸底板）与深墨字体（CoopStyle.Ink），与原生风格统一。
    /// 2. 修复旧版 叉号字形 TMP 缺字方框问题，改用 CoopStyleEx.NewHanddrawnCloseButton。
    /// 3. 翻页按钮改用 CoopStyleEx.NewButton + 中文文案（“上一页 / 下一页”），避免特殊符号缺字。
    /// 4. 保留全部原有内部 API（IsOpen / MakeButton / Open / Close / Destroy / SetTip / ClearTip / CoopHover）。
    /// </summary>
    internal static class TeammateBook
    {
        private const int CardCols = 5;
        private const int CardRows = 4;
        private const int RelicCols = 8;
        private const int RelicRows = 3;
        private const int RelicPerPage = RelicCols * RelicRows;
        private const int CardPerPage = CardCols * CardRows;

        private static readonly Color VeilColor = new Color(0.03f, 0.025f, 0.02f, 0.56f);
        private static readonly Color CardTileBg = new Color(0.985f, 0.955f, 0.885f, 0.98f);
        private static readonly Color RelicTileBg = new Color(0.905f, 0.840f, 0.715f, 0.96f);
        private static readonly Color TipBoxBg = new Color(0.895f, 0.830f, 0.700f, 0.92f);

        private static GameObject _go;
        private static Transform _content;
        private static TMP_Text _title;
        private static TMP_Text _tip;
        private static TMP_Text _pager;
        private static Button _prevBtn;
        private static Button _nextBtn;

        private static int _seat = -1;
        private static bool _relicMode;
        private static int _page;
        private static int _pages = 1;

        internal static bool IsOpen { get { return _go != null && _go.activeSelf; } }

        /// <summary>兼容旧签名的通用动作按钮（底层统一改走 CoopStyleEx.NewButton）。</summary>
        internal static GameObject MakeButton(Transform parent, string label, Vector2 pos, UnityEngine.Events.UnityAction onClick, float anchorY = 1f)
        {
            if (parent == null) return null;

            Button btn = CoopStyleEx.NewButton(
                parent,
                "Btn_" + label,
                label,
                20f,
                CoopStyle.ParchmentDark,
                CoopStyle.Ink,
                new Vector2(0f, anchorY),
                new Vector2(0f, anchorY),
                pos,
                new Vector2(148f, 44f),
                onClick);
            if (btn == null) return null;
            btn.GetComponent<RectTransform>().pivot = new Vector2(0f, anchorY);
            return btn.gameObject;
        }

        internal static void Open(int seat, bool relics)
        {
            if (seat < 0) return;

            var root = TeammatePanel.Root;
            if (root == null) return;

            Ensure(root);

            _seat = seat;
            _relicMode = relics;
            _page = 0;
            _go.transform.SetAsLastSibling();
            _go.SetActive(true);
            Refresh();
        }

        internal static void Close()
        {
            if (_go != null) _go.SetActive(false);
        }

        internal static void Destroy()
        {
            if (_go != null) UnityEngine.Object.Destroy(_go);
            _go = null;
            _content = null;
            _title = null;
            _tip = null;
            _pager = null;
            _prevBtn = null;
            _nextBtn = null;
            _seat = -1;
            _page = 0;
            _pages = 1;
        }

        internal static void SetTip(string title, string body)
        {
            if (_tip == null) return;
            if (string.IsNullOrEmpty(title))
            {
                _tip.text = "";
                return;
            }
            _tip.text = string.IsNullOrEmpty(body) ? title : (title + "\n" + body);
        }

        internal static void ClearTip()
        {
            if (_tip != null)
            {
                _tip.text = _relicMode
                    ? "将鼠标悬停在遗物图标上可查看完整说明。"
                    : "点击任意一张卡牌名称，可在下方查看该卡的效果说明。";
            }
        }

        // ───────────────────────────── 构建 ─────────────────────────────

        private static void Ensure(Transform root)
        {
            if (_go != null) return;

            // 全屏遮罩：图鉴浮窗为显式模态层，屏蔽穿透点击；点空白处或右上角关闭按钮退出。
            var veil = CoopStyle.NewImage(
                root,
                "BookVeil",
                Vector2.zero,
                Vector2.one,
                Vector2.zero,
                Vector2.zero,
                VeilColor,
                null);
            veil.raycastTarget = true;
            var veilBtn = veil.gameObject.AddComponent<Button>();
            veilBtn.targetGraphic = veil;
            veilBtn.transition = Selectable.Transition.None;
            veilBtn.onClick.AddListener(delegate { Close(); });
            _go = veil.gameObject;

            var card = CoopStyleEx.NewFramedPanel(
                _go.transform,
                "BookCard",
                new Vector2(0.5f, 0.5f),
                new Vector2(0.5f, 0.5f),
                Vector2.zero,
                new Vector2(1280f, 780f),
                null,
                true);
            var rt = card.rectTransform;
            rt.pivot = new Vector2(0.5f, 0.5f);

            _title = CoopStyleEx.NewTmpText(
                rt,
                "BookTitle",
                "",
                32f,
                CoopStyle.Ink,
                TextAlignmentOptions.Left,
                new Vector2(0f, 1f),
                new Vector2(1f, 1f),
                new Vector2(32f, -20f),
                new Vector2(-128f, 48f));
            _title.rectTransform.pivot = new Vector2(0f, 1f);

            // 修复旧版叉号缺字方框，改用 CoopStyleEx 手绘关闭按钮
            var closeBtn = CoopStyleEx.NewHanddrawnCloseButton(
                rt,
                "BookClose",
                new Vector2(1f, 1f),
                new Vector2(1f, 1f),
                new Vector2(-26f, -22f),
                50f,
                delegate { Close(); });
            if (closeBtn != null)
            {
                closeBtn.GetComponent<RectTransform>().pivot = new Vector2(1f, 1f);
            }

            var divider = CoopStyle.NewImage(
                rt,
                "BookDivider",
                new Vector2(0f, 1f),
                new Vector2(1f, 1f),
                new Vector2(32f, -76f),
                new Vector2(-64f, 2f),
                new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.28f));
            divider.rectTransform.pivot = new Vector2(0f, 1f);
            divider.raycastTarget = false;

            // 内容区（每次翻页重建格子）
            var contentGo = new GameObject("BookContent", typeof(RectTransform));
            var crt = (RectTransform)contentGo.transform;
            crt.SetParent(rt, false);
            crt.anchorMin = new Vector2(0f, 0f);
            crt.anchorMax = new Vector2(1f, 1f);
            crt.pivot = new Vector2(0.5f, 0.5f);
            crt.offsetMin = new Vector2(32f, 212f);
            crt.offsetMax = new Vector2(-32f, -88f);
            _content = contentGo.transform;

            // 翻页工具栏（放在说明框正上方，不挤占内容与说明文字）
            _prevBtn = CoopStyleEx.NewButton(
                rt,
                "Btn_Prev",
                "上一页",
                18f,
                CoopStyle.ParchmentDark,
                CoopStyle.Ink,
                new Vector2(0f, 0f),
                new Vector2(0f, 0f),
                new Vector2(32f, 162f),
                new Vector2(120f, 38f),
                delegate { Turn(-1); });
            _prevBtn.GetComponent<RectTransform>().pivot = new Vector2(0f, 0f);

            _nextBtn = CoopStyleEx.NewButton(
                rt,
                "Btn_Next",
                "下一页",
                18f,
                CoopStyle.ParchmentDark,
                CoopStyle.Ink,
                new Vector2(0f, 0f),
                new Vector2(0f, 0f),
                new Vector2(164f, 162f),
                new Vector2(120f, 38f),
                delegate { Turn(1); });
            _nextBtn.GetComponent<RectTransform>().pivot = new Vector2(0f, 0f);

            _pager = CoopStyleEx.NewTmpText(
                rt,
                "BookPager",
                "",
                20f,
                CoopStyle.InkSoft,
                TextAlignmentOptions.Right,
                new Vector2(1f, 0f),
                new Vector2(1f, 0f),
                new Vector2(-32f, 164f),
                new Vector2(240f, 34f));
            _pager.rectTransform.pivot = new Vector2(1f, 0f);

            // 底部说明容器
            var tipBox = CoopStyleEx.NewPill(
                rt,
                "BookTipBox",
                TipBoxBg,
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(32f, 24f),
                new Vector2(-64f, 128f),
                false);
            tipBox.rectTransform.pivot = new Vector2(0f, 0f);
            var tipOutline = tipBox.gameObject.AddComponent<Outline>();
            tipOutline.effectColor = new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.35f);
            tipOutline.effectDistance = new Vector2(1f, -1f);

            _tip = CoopStyleEx.NewTmpText(
                tipBox.rectTransform,
                "BookTip",
                "",
                20f,
                CoopStyle.Ink,
                TextAlignmentOptions.TopLeft,
                Vector2.zero,
                Vector2.one,
                Vector2.zero,
                Vector2.zero);
            _tip.rectTransform.offsetMin = new Vector2(16f, 12f);
            _tip.rectTransform.offsetMax = new Vector2(-16f, -12f);
            _tip.textWrappingMode = TextWrappingModes.Normal;

            _go.SetActive(false);
        }

        private static void Turn(int delta)
        {
            int next = _page + delta;
            if (next < 0) next = 0;
            if (next >= _pages) next = _pages - 1;
            if (next == _page) return;
            _page = next;
            Fill();
        }

        private static void Refresh()
        {
            var list = Split(_relicMode ? TeammatePanel.RelicNamesOf(_seat) : TeammatePanel.DeckNamesOf(_seat));
            int per = _relicMode ? RelicPerPage : CardPerPage;
            _pages = Math.Max(1, (list.Count + per - 1) / per);

            _title.text = (_relicMode ? "全部遗物 · " : "完整牌组 · ") + PeerNames.Of(_seat) +
                          "（" + list.Count + (_relicMode ? " 个）" : " 张）");

            ClearTip();
            Fill();
        }

        private static void Fill()
        {
            if (_content == null) return;

            for (int i = _content.childCount - 1; i >= 0; i--)
            {
                UnityEngine.Object.Destroy(_content.GetChild(i).gameObject);
            }

            var list = Split(_relicMode ? TeammatePanel.RelicNamesOf(_seat) : TeammatePanel.DeckNamesOf(_seat));
            int per = _relicMode ? RelicPerPage : CardPerPage;
            int start = _page * per;
            int end = Math.Min(list.Count, start + per);

            if (list.Count == 0)
            {
                var empty = CoopStyleEx.NewTmpText(
                    _content,
                    "Empty",
                    "（当前暂无可展示内容：对方状态尚未到达，或此行本局为空）",
                    22f,
                    CoopStyle.InkSoft,
                    TextAlignmentOptions.TopLeft,
                    new Vector2(0f, 1f),
                    new Vector2(1f, 1f),
                    new Vector2(12f, -16f),
                    new Vector2(-24f, 80f));
                empty.rectTransform.pivot = new Vector2(0f, 1f);
            }
            else
            {
                for (int i = start; i < end; i++)
                {
                    if (_relicMode) AddRelic(i - start, list[i]);
                    else AddCardTile(i - start, list[i]);
                }
            }

            if (_pager != null)
            {
                _pager.text = "第 " + (_page + 1) + " / " + _pages + " 页";
            }
            if (_prevBtn != null) _prevBtn.interactable = _page > 0;
            if (_nextBtn != null) _nextBtn.interactable = _page < _pages - 1;
        }

        private static void AddCardTile(int slot, string raw)
        {
            string cn = TeammateCodex.Card(raw);

            int col = slot % CardCols;
            int row = slot / CardCols;
            float a0 = col / (float)CardCols;
            float a1 = (col + 1) / (float)CardCols;
            float y = -8f - row * 112f;

            var bg = CoopStyle.NewImage(
                _content,
                "Card" + slot,
                new Vector2(a0, 1f),
                new Vector2(a1, 1f),
                new Vector2(6f, y),
                new Vector2(-12f, 96f),
                CardTileBg,
                CoopStyle.RoundSprite());
            bg.rectTransform.pivot = new Vector2(0f, 1f);
            bg.raycastTarget = true;

            var border = bg.gameObject.AddComponent<Outline>();
            border.effectColor = new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.55f);
            border.effectDistance = new Vector2(1.2f, -1.2f);

            var name = CoopStyleEx.NewTmpText(
                bg.rectTransform,
                "Name",
                cn,
                20f,
                CoopStyle.Ink,
                TextAlignmentOptions.Center,
                Vector2.zero,
                Vector2.one,
                Vector2.zero,
                Vector2.zero);
            name.rectTransform.offsetMin = new Vector2(10f, 8f);
            name.rectTransform.offsetMax = new Vector2(-10f, -8f);
            name.textWrappingMode = TextWrappingModes.Normal;

            var btn = bg.gameObject.AddComponent<Button>();
            btn.targetGraphic = bg;
            ColorBlock cb = btn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.04f, 1.02f, 0.96f, 1f);
            cb.pressedColor = new Color(0.88f, 0.84f, 0.76f, 1f);
            cb.fadeDuration = 0.08f;
            btn.colors = cb;

            string captured = raw;
            btn.onClick.AddListener(delegate { ShowCard(captured); });
        }

        private static void ShowCard(string raw)
        {
            string cn = TeammateCodex.Card(raw);
            string desc = TeammateCodex.CardDesc(raw);
            if (string.IsNullOrEmpty(desc))
            {
                desc = "（未查到该卡牌的详细说明文字）";
            }
            SetTip(cn, desc);
        }

        private static void AddRelic(int slot, string raw)
        {
            int col = slot % RelicCols;
            int row = slot / RelicCols;
            float x = 14f + col * 150f;
            float y = -8f - row * 154f;

            string cn = TeammateCodex.Relic(raw);
            Sprite icon = TeammateCodex.RelicIcon(raw);

            var bg = CoopStyle.NewImage(
                _content,
                "Relic" + slot,
                new Vector2(0f, 1f),
                new Vector2(0f, 1f),
                new Vector2(x, y),
                new Vector2(114f, 114f),
                RelicTileBg,
                CoopStyle.RoundSprite());
            bg.rectTransform.pivot = new Vector2(0f, 1f);
            bg.raycastTarget = true;

            var border = bg.gameObject.AddComponent<Outline>();
            border.effectColor = new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.50f);
            border.effectDistance = new Vector2(1.2f, -1.2f);

            if (icon != null)
            {
                var ic = CoopStyle.NewImage(
                    bg.rectTransform,
                    "Icon",
                    Vector2.zero,
                    Vector2.one,
                    Vector2.zero,
                    Vector2.zero,
                    Color.white,
                    icon);
                ic.rectTransform.offsetMin = new Vector2(10f, 10f);
                ic.rectTransform.offsetMax = new Vector2(-10f, -10f);
                ic.preserveAspect = true;
                ic.raycastTarget = false;
            }
            else
            {
                var initial = CoopStyleEx.NewTmpText(
                    bg.rectTransform,
                    "Initial",
                    string.IsNullOrEmpty(cn) ? "?" : cn.Substring(0, 1),
                    38f,
                    CoopStyle.Ink,
                    TextAlignmentOptions.Center,
                    Vector2.zero,
                    Vector2.one,
                    Vector2.zero,
                    Vector2.zero);
                initial.raycastTarget = false;
            }

            var hover = bg.gameObject.AddComponent<CoopHover>();
            hover.Title = cn;
            hover.Body = TeammateCodex.RelicDesc(raw);

            var label = CoopStyleEx.NewTmpText(
                _content,
                "RelicName" + slot,
                cn,
                16f,
                CoopStyle.Ink,
                TextAlignmentOptions.Center,
                new Vector2(0f, 1f),
                new Vector2(0f, 1f),
                new Vector2(x - 8f, y - 118f),
                new Vector2(130f, 26f));
            label.rectTransform.pivot = new Vector2(0f, 1f);
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = TextOverflowModes.Ellipsis;
        }

        private static List<string> Split(string names)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(names)) return list;
            var parts = names.Split('\u001F');
            for (int i = 0; i < parts.Length; i++)
            {
                if (!string.IsNullOrEmpty(parts[i])) list.Add(parts[i]);
            }
            return list;
        }
    }

    /// <summary>悬停回调：遗物图标移上去就把说明写到下面那行。</summary>
    internal class CoopHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        internal string Title;
        internal string Body;

        public void OnPointerEnter(PointerEventData eventData)
        {
            TeammateBook.SetTip(Title, Body);
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            TeammateBook.ClearTip();
        }
    }
}
