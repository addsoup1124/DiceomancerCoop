using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **从游戏原生 UI 里取素材**，不许自绘色块（用户 m11067）：
    /// 「UI 美术要贴合游戏原生态，不要做粗糙的」「不要纯色圆点、纯色方块、默认字体」。
    ///
    /// 做法：扫场景里游戏自己的 `Image`，按"有没有 9-slice 边框 / 是不是按钮底"分类，
    /// 缓存起来重复用；字体一律走 <see cref="CoopStyle.Font"/>（从原生 TMP 上取的 font asset）。
    /// 取不到就退化成"只有原生 TMP 文字"（也比自绘色块好），并写一行日志说明退化。
    /// </summary>
    internal static class NativeSkin
    {
        private static bool _resolved;
        private static Sprite _panel;      // 9-slice 羊皮纸/卷轴底
        private static Sprite _chip;       // 按钮底（小块）
        private static string _panelFrom = "（没找到，退化）";
        private static string _chipFrom = "（没找到，退化）";

        /// <summary>9-slice 面板底（羊皮纸/卷轴框）。</summary>
        internal static Sprite Panel
        {
            get { Resolve(); return _panel; }
        }

        /// <summary>小方块底（原生按钮/药丸的那种）。</summary>
        internal static Sprite Chip
        {
            get { Resolve(); return _chip; }
        }

        internal static string Source => "面板=" + _panelFrom + "；小块=" + _chipFrom;

        /// <summary>座位配色：全部在游戏原生色系里（橙 / 蓝 / 绿 / 紫）。</summary>
        internal static Color SeatColor(int seat)
        {
            switch (((seat % 4) + 4) % 4)
            {
                case 0: return new Color(0.945f, 0.545f, 0.180f, 1f);   // 原生橙（能量球/高亮）
                case 1: return new Color(0.357f, 0.541f, 0.780f, 1f);   // 原生蓝
                case 2: return new Color(0.435f, 0.710f, 0.420f, 1f);   // 原生绿
                default: return new Color(0.604f, 0.420f, 0.753f, 1f);  // 原生紫
            }
        }

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;

            try
            {
                var all = Resources.FindObjectsOfTypeAll<Image>();
                Sprite bestPanel = null;
                Sprite bestChip = null;
                int bestPanelScore = -1;

                for (int i = 0; i < all.Length; i++)
                {
                    var img = all[i];
                    if (img == null) continue;
                    var sp = img.sprite;
                    if (sp == null) continue;

                    var go = img.gameObject;
                    if (go == null) continue;
                    var n = go.name ?? "";
                    if (n.StartsWith("DiceomancerCoop", StringComparison.Ordinal)) continue;   // 别抄自己的

                    bool sliced = sp.border != Vector4.zero;
                    string sn = (sp.name ?? "").ToLowerInvariant();

                    if (sliced)
                    {
                        int score = 1;
                        if (sn.Contains("panel") || sn.Contains("frame") || sn.Contains("parch") ||
                            sn.Contains("scroll") || sn.Contains("paper") || sn.Contains("banner") ||
                            sn.Contains("book") || sn.Contains("plate")) score += 4;
                        if (img.type == Image.Type.Sliced) score += 2;
                        if (score > bestPanelScore) { bestPanelScore = score; bestPanel = sp; _panelFrom = n + "/" + sn; }
                    }
                    else if (bestChip == null && sp.rect.width <= 200f && sp.rect.height <= 200f)
                    {
                        bestChip = sp;
                        _chipFrom = n + "/" + sn;
                    }
                }

                _panel = bestPanel;
                _chip = bestChip != null ? bestChip : bestPanel;

                DiceCoopPlugin.Log?.LogInfo("[Coop][美术] 原生素材：" + Source);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][美术] 取原生素材失败（退化成纯文字）：" + e.Message);
            }
        }

        /// <summary>按原生 sprite 造一个 Image（保留 Sliced / pixelsPerUnitMultiplier / 材质）。</summary>
        internal static Image New(Transform parent, string name, Vector2 aMin, Vector2 aMax,
                                  Vector2 pos, Vector2 size, Color color, Sprite sprite)
        {
            var img = CoopStyle.NewImage(parent, name, aMin, aMax, pos, size, color, sprite);
            if (sprite != null)
            {
                img.type = sprite.border != Vector4.zero ? Image.Type.Sliced : Image.Type.Simple;
                img.preserveAspect = sprite.border == Vector4.zero;
            }
            img.raycastTarget = false;
            return img;
        }

        /// <summary>原生小字（TMP + 原生 font asset）。</summary>
        internal static TextMeshProUGUI NewLabel(Transform parent, string name, string text, float size,
                                                 Color color, TextAlignmentOptions align,
                                                 Vector2 aMin, Vector2 aMax, Vector2 pos, Vector2 sizeDelta)
        {
            var t = CoopStyle.NewText(parent, name, text, size, color, align, aMin, aMax, pos, sizeDelta);
            t.raycastTarget = false;
            return t;
        }
    }
}
