// 文件路径: Diceomancer.Coop.Plugin/CoopUiAssets.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    internal enum LinkIconKind
    {
        Connecting = 0,
        Connected = 1,
        Recovering = 2,
        LinkDead = 3
    }

    internal static class CoopUiAssets
    {
        private static readonly Dictionary<string, Sprite> _cache = new Dictionary<string, Sprite>(StringComparer.Ordinal);
        private static readonly Sprite[] _linkIcons = new Sprite[4];
        private static bool _linkSheetLoaded;
        private static string _uiDir;

        internal static string UiDirectory
        {
            get
            {
                if (_uiDir != null) return _uiDir;
                string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
                string candidate = Path.Combine(asmDir, "ui");
                if (Directory.Exists(candidate))
                {
                    _uiDir = candidate;
                    return _uiDir;
                }
                string baseCandidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? string.Empty, "ui");
                _uiDir = Directory.Exists(baseCandidate) ? baseCandidate : candidate;
                return _uiDir;
            }
        }

        internal static Sprite PanelParchment
        {
            get { return LoadOrFallback("ui_parchment_panel_9slice.png", new Vector4(28f, 28f, 28f, 28f), CoopStyle.RoundSprite()); }
        }

        internal static Sprite ButtonHanddrawn
        {
            get { return LoadOrFallback("ui_btn_handdrawn_9slice.png", new Vector4(18f, 16f, 18f, 16f), CoopStyle.RoundSprite()); }
        }

        internal static Sprite RibbonBanner
        {
            get { return LoadOrFallback("ui_ribbon_banner_9slice.png", new Vector4(48f, 16f, 48f, 16f), CoopStyle.RoundSprite()); }
        }

        internal static Sprite IconClose
        {
            get { return LoadOrFallback("ui_icon_close_handdrawn.png", Vector4.zero, null); }
        }

        internal static Sprite IconCheck
        {
            get { return LoadOrFallback("ui_icon_check_handdrawn.png", Vector4.zero, null); }
        }

        internal static Sprite IconAlert
        {
            get { return LoadOrFallback("ui_icon_alert_handdrawn.png", Vector4.zero, CoopStyle.CircleSprite()); }
        }

        internal static Sprite GetLinkIcon(LinkIconKind kind)
        {
            EnsureLinkSheetLoaded();
            int idx = (int)kind;
            if (idx >= 0 && idx < _linkIcons.Length && _linkIcons[idx] != null)
            {
                return _linkIcons[idx];
            }
            return CoopStyle.CircleSprite();
        }

        internal static Sprite LoadOrFallback(string fileName, Vector4 border, Sprite fallback)
        {
            if (_cache.TryGetValue(fileName, out Sprite cached) && cached != null)
            {
                return cached;
            }

            Texture2D tex = LoadTexture(fileName);
            if (tex == null) return fallback;

            Sprite sp = Sprite.Create(
                tex,
                new Rect(0f, 0f, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f,
                0u,
                SpriteMeshType.FullRect,
                border
            );
            sp.name = fileName;
            _cache[fileName] = sp;
            return sp;
        }

        private static void EnsureLinkSheetLoaded()
        {
            if (_linkSheetLoaded) return;
            _linkSheetLoaded = true;

            Texture2D tex = LoadTexture("ui_icon_link_states.png");
            if (tex == null || tex.width < 4) return;

            int cellW = tex.width / 4;
            int cellH = tex.height;
            for (int i = 0; i < 4; i++)
            {
                Sprite sp = Sprite.Create(
                    tex,
                    new Rect(i * cellW, 0f, cellW, cellH),
                    new Vector2(0.5f, 0.5f),
                    100f,
                    0u,
                    SpriteMeshType.FullRect,
                    Vector4.zero
                );
                sp.name = "ui_icon_link_" + i;
                _linkIcons[i] = sp;
            }
        }

        private static Texture2D LoadTexture(string fileName)
        {
            try
            {
                string path = Path.Combine(UiDirectory, fileName);
                if (!File.Exists(path)) return null;

                byte[] bytes = File.ReadAllBytes(path);
                Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!tex.LoadImage(bytes, false))
                {
                    UnityEngine.Object.Destroy(tex);
                    return null;
                }
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                tex.name = fileName;
                return tex;
            }
            catch
            {
                return null;
            }
        }
    }
}
