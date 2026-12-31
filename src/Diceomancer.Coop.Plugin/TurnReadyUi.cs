// 文件路径: Diceomancer.Coop.Plugin/TurnReadyUi.cs
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 「回合准备」指示器：
    ///   · 锚在原生「结束回合」按钮正上方 10px 处（不再遮挡按钮文字与点击）
    ///   · 每格 56×36，三态：已准备（亮色 + 手绘对勾）、未准备（暗羊皮纸）、离线（灰 + 断链标）
    ///   · 全组件 raycastTarget = false，不吃任何点击
    /// </summary>
    internal static class TurnReadyUi
    {
        private const float ChipW = 56f;
        private const float ChipH = 36f;
        private const float Gap = 6f;
        private const float AboveButtonPx = 10f;

        private static GameObject _canvas;
        private static RectTransform _canvasRt;
        private static RectTransform _row;
        private static TextMeshProUGUI _count;

        private static readonly List<Image> _chips = new List<Image>();
        private static readonly List<TextMeshProUGUI> _labels = new List<TextMeshProUGUI>();
        private static readonly List<Image> _badges = new List<Image>();
        private static int _seatSig = -1;
        private static bool _warned;

        private static System.Type _uiMgrType;
        private static System.Reflection.FieldInfo _fEndBtn;
        private static System.Reflection.FieldInfo _fEndBtnInst;
        private static System.Reflection.PropertyInfo _pEndBtnInst;
        private static bool _btnProbed;
        private static bool _btnProbed2;

        internal static void Tick()
        {
            try
            {
                var seats = TurnGate.Snapshot();
                if (seats.Count == 0)
                {
                    if (_canvas != null && _canvas.activeSelf) _canvas.SetActive(false);
                    return;
                }

                EnsureBuilt();
                if (_canvas != null && !_canvas.activeSelf) _canvas.SetActive(true);

                int sig = 0;
                for (int i = 0; i < seats.Count; i++) sig = sig * 31 + seats[i].Seat;
                if (sig != _seatSig) { Rebuild(seats); _seatSig = sig; }

                int ready = 0;
                for (int i = 0; i < seats.Count && i < _chips.Count; i++)
                {
                    var s = seats[i];
                    if (s.Ready) ready++;

                    Color baseColor = NativeSkin.SeatColor(s.Seat);
                    Image chip = _chips[i];
                    TextMeshProUGUI lb = _labels[i];
                    Image badge = _badges[i];

                    if (s.Offline)
                    {
                        chip.color = new Color(CoopStyle.Slate.r, CoopStyle.Slate.g, CoopStyle.Slate.b, 0.78f);
                        lb.text = "P" + s.Seat + "\n离线";
                        lb.color = new Color(0.92f, 0.90f, 0.88f, 0.95f);
                        badge.sprite = CoopUiAssets.GetLinkIcon(LinkIconKind.LinkDead);
                        badge.color = CoopStyleEx.DangerInk;
                        badge.gameObject.SetActive(true);
                    }
                    else if (s.Ready)
                    {
                        chip.color = new Color(baseColor.r, baseColor.g, baseColor.b, 1f);
                        lb.text = "P" + s.Seat + (s.Me ? "·我" : "");
                        lb.color = new Color(1f, 1f, 1f, 0.98f);
                        Sprite checkSp = CoopUiAssets.IconCheck;
                        if (checkSp != null)
                        {
                            badge.sprite = checkSp;
                            badge.color = new Color(1f, 1f, 1f, 0.96f);
                            badge.gameObject.SetActive(true);
                        }
                        else
                        {
                            badge.gameObject.SetActive(false);
                        }
                    }
                    else
                    {
                        chip.color = new Color(CoopStyle.ParchmentDark.r, CoopStyle.ParchmentDark.g, CoopStyle.ParchmentDark.b, 0.72f);
                        lb.text = "P" + s.Seat + (s.Me ? "\n我" : "");
                        lb.color = CoopStyle.InkSoft;
                        badge.gameObject.SetActive(false);
                    }
                }

                if (_count != null)
                {
                    _count.text = ready + "/" + seats.Count + (ready >= seats.Count ? " 回合结算" : " 已准备（再点取消）");
                    _count.color = ready >= seats.Count ? CoopStyle.Accent : CoopStyle.InkSoft;
                }

                FollowEndButton();
            }
            catch (System.Exception e)
            {
                if (!_warned) { _warned = true; DiceCoopPlugin.Log?.LogWarning("[Coop][回合] 准备图标刷新失败：" + e.Message); }
            }
        }

        private static void EnsureBuilt()
        {
            if (_canvas != null) return;

            _canvas = CoopStyle.NewCanvas("DiceomancerCoop.TurnReady");
            _canvasRt = _canvas.GetComponent<RectTransform>();
            var cr = _canvas.GetComponent<GraphicRaycaster>();
            if (cr != null) cr.enabled = false;

            var host = NativeSkin.New(_canvas.transform, "Row", new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                new Vector2(0f, 0f), new Vector2(ChipW, ChipH), new Color(1f, 1f, 1f, 0f), NativeSkin.Panel);
            host.raycastTarget = false;
            _row = host.rectTransform;
            _row.pivot = new Vector2(0.5f, 0f);
            _row.anchoredPosition = new Vector2(-130f, 240f);

            _count = NativeSkin.NewLabel(_canvas.transform, "Count", "", 15f, CoopStyle.InkSoft,
                TextAlignmentOptions.Center, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                new Vector2(-130f, 282f), new Vector2(260f, 22f));
            _count.rectTransform.pivot = new Vector2(0.5f, 0f);
            _count.raycastTarget = false;

            DiceCoopPlugin.Log?.LogInfo("[Coop][回合] 准备图标已建（" + NativeSkin.Source + "）");
        }

        private static void FollowEndButton()
        {
            var rt = EndButtonRect();
            if (rt == null || _canvasRt == null || _row == null) return;

            Vector3 topCenter = rt.TransformPoint(new Vector3(rt.rect.center.x, rt.rect.yMax, 0f));
            Vector2 screen = RectTransformUtility.WorldToScreenPoint(null, topCenter);
            Vector2 local;
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRt, screen, null, out local)) return;

            Vector2 rowPos = local + new Vector2(0f, AboveButtonPx);
            _row.anchoredPosition = rowPos;
            if (_count != null) _count.rectTransform.anchoredPosition = rowPos + new Vector2(0f, ChipH + 4f);
        }

        private static RectTransform EndButtonRect()
        {
            try
            {
                if (!_btnProbed)
                {
                    _btnProbed = true;
                    var asm = StaticReferences.GameAssembly();
                    _uiMgrType = asm != null ? asm.GetType("UI.UIManager", false) : null;
                    if (_uiMgrType == null)
                    {
                        foreach (var a in System.AppDomain.CurrentDomain.GetAssemblies())
                        {
                            var t = a.GetType("UI.UIManager", false);
                            if (t != null) { _uiMgrType = t; break; }
                        }
                    }
                    if (_uiMgrType != null)
                    {
                        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Public
                            | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
                            | System.Reflection.BindingFlags.Instance;
                        _fEndBtn = _uiMgrType.GetField("endTurnButton", F);
                        _fEndBtnInst = _uiMgrType.GetField("Instance", F);
                        _pEndBtnInst = _uiMgrType.GetProperty("Instance", F);
                    }
                }

                if (_uiMgrType == null || _fEndBtn == null) return null;

                object mgr = null;
                if (_pEndBtnInst != null) mgr = _pEndBtnInst.GetValue(null, null);
                if (mgr == null && _fEndBtnInst != null) mgr = _fEndBtnInst.GetValue(null);
                if (mgr == null) return null;

                var btn = _fEndBtn.GetValue(mgr) as UnityEngine.Component;
                if (btn == null) return null;
                if (!btn.gameObject.activeInHierarchy) return null;
                return btn.transform as RectTransform;
            }
            catch (System.Exception e)
            {
                if (!_btnProbed2) { _btnProbed2 = true; DiceCoopPlugin.Log?.LogInfo("[Coop][回合] 找原生结束回合按钮失败：" + e.Message); }
                return null;
            }
        }

        private static void Rebuild(List<TurnReadySeat> seats)
        {
            for (int i = 0; i < _chips.Count; i++)
                if (_chips[i] != null) Object.Destroy(_chips[i].gameObject);
            _chips.Clear();
            _labels.Clear();
            _badges.Clear();

            for (int i = 0; i < seats.Count; i++)
            {
                float x = i * (ChipW + Gap);
                var chip = NativeSkin.New(_row, "Seat" + seats[i].Seat, new Vector2(0f, 0.5f), new Vector2(0f, 0.5f),
                    new Vector2(x, 0f), new Vector2(ChipW, ChipH), Color.white, NativeSkin.Chip);
                chip.raycastTarget = false;
                _chips.Add(chip);

                var lb = NativeSkin.NewLabel(chip.transform, "Label", "P" + seats[i].Seat, 15f, CoopStyle.Ink,
                    TextAlignmentOptions.Center, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                lb.rectTransform.anchorMin = Vector2.zero;
                lb.rectTransform.anchorMax = Vector2.one;
                lb.rectTransform.offsetMin = new Vector2(2f, 2f);
                lb.rectTransform.offsetMax = new Vector2(-2f, -2f);
                lb.textWrappingMode = TextWrappingModes.NoWrap;
                lb.raycastTarget = false;
                _labels.Add(lb);

                var badge = CoopStyle.NewImage(chip.transform, "Badge",
                    new Vector2(1f, 1f), new Vector2(1f, 1f),
                    new Vector2(-4f, -4f), new Vector2(14f, 14f),
                    Color.white, CoopUiAssets.IconCheck ?? CoopStyle.CircleSprite(),
                    new Vector2(1f, 1f));
                badge.preserveAspect = true;
                badge.raycastTarget = false;
                badge.gameObject.SetActive(false);
                _badges.Add(badge);
            }

            if (_row != null)
            {
                float w = seats.Count * ChipW + (seats.Count - 1) * Gap;
                _row.sizeDelta = new Vector2(Mathf.Max(ChipW, w), ChipH);
            }
        }

        internal static void Hide()
        {
            _seatSig = -1;
            if (_canvas != null) _canvas.SetActive(false);
        }
    }
}
