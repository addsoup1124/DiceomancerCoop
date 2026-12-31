using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Diceomancer.Coop;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 左上角的队友面板：一个队友一块，人多就往下长。
    ///
    /// 为什么要这块面板：这游戏是第一人称，队友的角色根本不在画面里，
    /// 你唯一的"看得见队友"的途径就是这块板子（参照 STS2 的队友信息栏）。
    ///
    /// 数据来源是 <see cref="PlayerStateSync"/> 的心跳（血/上限走 0.15 秒快档），
    /// 所以队友掉血这边几乎是实时的；人走了面板会立刻少一块 —— 判断依据是
    /// <see cref="PeerHealth"/>（唯一权威判定：静默才算掉线，不看别的计时）。
    /// </summary>
    internal static class TeammatePanel
    {
        // 尺寸（用户 m11042：「生命值之类的重叠，然后还把游戏本身的主动遗物框和骰子遮挡了，无法使用道具」）
        // 0.4.6.34：行高加至 60，血条与数字左右分栏不再叠字；顶部增加可点折叠耳标。
        private const float PanelW = 272f;
        private const float RowH = 60f;
        private const float HeadH = 30f;
        private const float PadX = 14f;

        private static GameObject _root;
        private static RectTransform _panel;
        private static TextMeshProUGUI _title;
        private static TextMeshProUGUI _collapseTxt;
        private static bool _collapsed;
        private static RectTransform _list;

        private static readonly List<Row> Rows = new List<Row>();
        private static bool _built;
        private static int _lastStamp = -1;   // 上次重画时的状态版本
        private static bool _visible = true;
        private static float _nextRefresh;

        private static readonly Color Parchment = new Color(0.949f, 0.898f, 0.788f, 0.96f);
        private static readonly Color Frame = new Color(0.412f, 0.298f, 0.180f, 1f);
        private static readonly Color Ink = new Color(0.235f, 0.180f, 0.125f, 1f);
        private static readonly Color InkSoft = new Color(0.400f, 0.330f, 0.245f, 1f);
        private static readonly Color HpFill = new Color(0.478f, 0.788f, 0.400f, 1f);
        private static readonly Color HpLow = new Color(0.878f, 0.376f, 0.310f, 1f);

        // 浮在场景上：字要用浅色 + 描边，否则深底上黑字看不见（底板已经去掉）
        private static readonly Color OnScene = new Color(1f, 0.976f, 0.933f, 1f);
        private static readonly Color OnSceneSoft = new Color(0.847f, 0.808f, 0.741f, 1f);

        private static readonly List<int> SeatOfRow = new List<int>();

        private static GameObject _detailGo;

        /// <summary>
        /// 详情页的全屏半透明遮罩：垫在卡片下面，吃掉点击、点它即关。
        /// 有它这一页才和游戏画面隔开（用户 m01229），卡的底色仍是羊皮纸，只是把不透明度调低
        /// （用户 m01239「做成透明背景板，只是色调调整」）。
        /// </summary>
        private static GameObject _detailVeil;

        // ── 详情页里那四个"能被至尊骰点中"的数字（见 TeammateNumber）──────────
        // 每一样一个真 RNumber（游戏自己的 rNumberPrefab 实例化），标签是普通文字。
        // 造不出来（拿不到 prefab / Initialize 抛了）就把数字留空、只留标签，
        // 并在日志里说清是哪一步断了 —— 绝不假装能点。
        private static TMPro.TextMeshProUGUI _resMax;    // 血量行右边那个"上限"
        private static object _resMaxRn;

        // 详情页下半个区域：遗物图标一行 + 卡牌格子（点开看说明）
        private static GameObject _inlineGo;
        private static TMPro.TextMeshProUGUI _inlineTip;
        private static int _cardPage;
        private static string _inlineStamp;

        /// <summary>面板诊断：上一次打出去的快照签名。</summary>
        private static string _dbgPanelSig;

        private const int InlineCols = 6;
        private const int InlineRows = 3;
        private const float DetailW = 1280f;
        private const float DetailH = 780f;
        private const float DetailPad = 28f;

        // 这一页正在看谁的牌组/遗物（给"完整牌组 / 全部遗物"两个按钮用）
        private static string _deckNames;
        private static string _relicNames;                 // 遗物名字，`\u001F` 分隔（对端发来的）
        private static string _relicDescs;                 // 每个名字对应的原生说明，同下标
        private static readonly object[] _resRn = new object[5];      // 可改份（骰子点得中）
        private static readonly object[] _resShow = new object[5];    // 显示份（原生外观，我们驱动）
        private static readonly TMPro.TextMeshProUGUI[] _resLabel = new TMPro.TextMeshProUGUI[5];

        /// <summary>
        /// 每个格子里"我们自己的文字"：RNumber 造不出来（或者画不出来）时，至少还能看见数值。
        /// RNumber 一旦可用就把它直接挂在这一行字上（同一对象）。
        /// </summary>
        private static readonly TMPro.TextMeshProUGUI[] _resValue = new TMPro.TextMeshProUGUI[5];
        private static int _resSeat = -1;

        private static readonly string[] ResNames = { "血量", "金币", "抽牌堆", "弃牌堆", "能量" };

        // RNumber 深胡桃凹槽与浅米色数字：保证常态（#F0ECE1）与至尊骰选数紫（#C678FF）都清晰醒目
        private static readonly Color PageText = new Color(0.941f, 0.925f, 0.882f, 1f);
        private static readonly Color PageTextSoft = new Color(0.84f, 0.80f, 0.72f, 1f);
        private static readonly Color StatWellBg = new Color(0.16f, 0.13f, 0.11f, 0.95f);
        private static readonly Color CardTileBg = new Color(0.985f, 0.955f, 0.885f, 0.98f);
        private static readonly Color RelicSlotBg = new Color(0.905f, 0.840f, 0.715f, 0.96f);

        private const float ResPad = DetailPad;
        private static bool _detailOpen;
        private static int _detailSeat = -1;
        private static TextMeshProUGUI _detailTitle;
        private static TextMeshProUGUI _detailBody;
        private static Image _detailLinkPill;
        private static Image _detailLinkIcon;
        private static TextMeshProUGUI _detailLinkText;
        private static Image _detailWherePill;
        private static TextMeshProUGUI _detailWhereText;
        private static TextMeshProUGUI _energyCapText;
        private static Button _bookRelicBtn;
        private static TextMeshProUGUI _bookRelicBtnLabel;
        private static Button _bookDeckBtn;
        private static TextMeshProUGUI _bookDeckBtnLabel;

        /// <summary>给浮在场景上的字加一圈细描边（TMP 老版本没有 outlineWidth 就直接跳过）。</summary>
        private static void TryOutline(TextMeshProUGUI t)
        {
            try
            {
                var p = t.GetType().GetProperty("outlineWidth");
                if (p != null && p.CanWrite) p.SetValue(t, 0.18f, null);
                var c = t.GetType().GetProperty("outlineColor");
                if (c != null && c.CanWrite) c.SetValue(t, new Color(0f, 0f, 0f, 0.85f), null);
            }
            catch { }
        }

        internal static bool Visible => _visible && !_userHidden && _root != null;

        /// <summary>界面里的开/关（不占热键，靠别处调用）。</summary>
        internal static void Toggle()
        {
            _visible = !_visible;
            if (_root != null) _root.SetActive(_visible && !_userHidden && !_bookOpen);
        }

        // ★ 2026-10-21 23:3x（用户截图：队友面板挡住了百科全书的左侧按钮）：
        //   两件事，都是"只改显示、不改逻辑"的最保守做法：
        //   ① **F8 手动收起/展开**（记在内存里，这局有效）；
        //   ② 打开图鉴/规则（`Collection.SubCollectionRules`）时**自动收起**，
        //      因为那个界面的左侧导航按钮正好在面板下面。
        private static bool _userHidden;
        private static bool _bookOpen;

        /// <summary>由 `BookWatch` 在"翻开/合上"时直接通知（见 `TeammatePanel.Install`）。</summary>
        internal static void NoteBookOpen(bool open)
        {
            _bookOpen = open;
        }

        /// <summary>
        /// **不再每帧/每半秒轮询** —— 改用事件：给百科那本书的 `OnEnable/OnDisable` 挂 prefix，
        /// 翻开的一瞬间就知道，零轮询成本（用户 2026-10-21 23:4x 明确问过这点）。
        ///
        /// 为什么要改：轮询版在"书还没翻开过"的时候，每 0.5 秒要做一次 `FindObjectOfType`
        /// （全场景搜索，毫秒级），而 `FindObjectOfType` 默认只找**激活**对象 ⇒ 永远找不到 ⇒ 一直搜下去。
        /// 事件版则是一次性挂补丁，之后每次翻页只是一次布尔赋值。
        ///
        /// 挂不上（类型改名等）就退回"每 2 秒找一次"的兜底，并且只在联机时找。
        /// </summary>
        internal static void Install(HarmonyLib.Harmony harmony)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var pre = new HarmonyLib.HarmonyMethod(typeof(TeammatePanel).GetMethod(
                    nameof(BookOn), BindingFlags.Static | BindingFlags.NonPublic));
                var post = new HarmonyLib.HarmonyMethod(typeof(TeammatePanel).GetMethod(
                    nameof(BookOff), BindingFlags.Static | BindingFlags.NonPublic));

                int ok = 0;

                // ★ 2026-10-21 23:4x：上一版挂 `OnEnable/OnDisable` 挂不上 ——
                //   这几个类型根本不是 MonoBehaviour（方法表里只有 ShowSubCollection / HideSubCollection 之类）。
                //   真正的入口是子集合管理器的这两个方法，外加 `CollectionManager.CloseBookButton`。
                var opens = new[] { "ShowSubCollection" };
                var closes = new[] { "HideSubCollection", "CloseBookButton" };

                foreach (var name in new[]
                {
                    "Collection.BaseSubCollectionManager",
                    "Collection.CollectionManager",
                    "Collection.SubCollectionRules",
                    "Collection.SubCollectionMenu",
                })
                {
                    var t = asm?.GetType(name);
                    if (t == null) continue;
                    foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                                                   BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (m == null || m.IsAbstract) continue;
                        bool isOpen = Array.IndexOf(opens, m.Name) >= 0;
                        bool isClose = Array.IndexOf(closes, m.Name) >= 0;
                        if (!isOpen && !isClose) continue;
                        try
                        {
                            harmony.Patch(m, prefix: isOpen ? pre : post);
                            ok++;
                        }
                        catch { }
                    }
                }

                _eventDriven = ok > 0;
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 百科隐藏改为事件驱动：" +
                                            (_eventDriven ? "✔ 挂了 " + ok + " 个 OnEnable/OnDisable（零轮询）"
                                                          : "✘ 没挂上，退回 2 秒轮询兜底"));
            }
            catch (Exception e)
            {
                _eventDriven = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 百科事件挂不上，退回轮询：" + e.Message);
            }
        }

        private static bool _eventDriven;
        private static void BookOn() { _bookOpen = true; }
        private static void BookOff() { _bookOpen = false; }

        // ── 兜底：事件没挂上时才用的低频轮询 ────────────────────────
        private static float _bookPollAt;
        private static Component _bookRef;
        private static Type[] _bookTypes;
        private static bool _bookTypesTried;

        private static bool BookOpen()
        {
            if (_eventDriven) return _bookOpen;
            return BookOpenByPoll();
        }

        /// <summary>兜底轮询（2 秒一次，只在联机时用；事件挂上后这条永远不会跑）。</summary>
        private static bool BookOpenByPoll()
        {
            try
            {
                if (_bookRef != null)
                {
                    var go = _bookRef.gameObject;
                    if (go != null) return go.activeInHierarchy;
                    _bookRef = null;
                }

                float now = (float)CoopClock.Seconds;
                if (now < _bookPollAt) return false;
                _bookPollAt = now + 2f;

                if (!_bookTypesTried)
                {
                    _bookTypesTried = true;
                    var asm = StaticReferences.GameAssembly();
                    _bookTypes = new[]
                    {
                        asm?.GetType("Collection.TopBookmarksParent"),
                        asm?.GetType("Collection.BaseBookmarksParent"),
                        asm?.GetType("Collection.SubCollectionRules"),
                    };
                }
                if (_bookTypes == null) return false;

                foreach (var t in _bookTypes)
                {
                    if (t == null) continue;
                    var found = UnityEngine.Object.FindObjectOfType(t) as Component;
                    if (found == null) continue;
                    _bookRef = found;
                    var go = found.gameObject;
                    return go != null && go.activeInHierarchy;
                }
            }
            catch { }
            return false;
        }

        internal static void Tick()
        {
            try
            {
                // F8：手动收起 / 展开；Esc：逐层关闭卡面预览 → 完整图鉴 → 队友详情页
                try
                {
                    if (Input.GetKeyDown(KeyCode.F8))
                    {
                        _userHidden = !_userHidden;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][队友] F8 → " +
                            (_userHidden ? "收起队友面板" : "展开队友面板"));
                        if (_root != null) _root.SetActive(_visible && !_userHidden && !_bookOpen);
                    }
                    if (Input.GetKeyDown(KeyCode.Escape))
                    {
                        if (_previewGo != null && _previewGo.activeSelf) CloseCardPreview();
                        else if (TeammateBook.IsOpen) TeammateBook.Close();
                        else if (_detailOpen) CloseDetail();
                    }
                }
                catch { }

                // 事件驱动时这里只是一次布尔读取；事件没挂上才走 2 秒一次的兜底轮询
                if (!_eventDriven) _bookOpen = BookOpen();

                var rt = DiceCoopPlugin.Runtime;

                // 遗物报文的两端都得绑：**被问的那一端也要绑**（别人点开我的详情时我得能答）。
                // 绑在这里而不是"打开详情时"：那样只有点过详情的人才会应答，先被问的人永远哑着。
                TeammateDetail.Bind(rt);
                TeammateResource.Bind(rt);

                // 三个条件缺一不可：
                //   ① 在房间里  ② 房里真有别人  ③ **最近 6 秒内真的收到过他的数据**
                // ③ 是用户 m09412 指出的问题：人已经回到主菜单/退出了，面板还挂着上一局的
                // 「P0 在路上 第1段·0号 50/50」—— 那不是预设值，是缓存；但没有心跳就不能显示。
                bool shouldShow = rt?.Session != null
                                  && rt.RosterCount >= 2
                                  && (PlayerStateSync.Fresh(6f) || RunSync.ColorsArrived);
                if (!shouldShow)
                {
                    if (_detailOpen) CloseDetail();
                    if (_root != null) _root.SetActive(false);
                    return;
                }

                if (!_built) Build();
                if (_root == null) return;

                // 图鉴/规则界面开着、或用户按了 F8 ⇒ 收起（只影响显示，不影响同步）
                _root.SetActive(_visible && !_userHidden && !_bookOpen);
                if (_list != null) _list.gameObject.SetActive(!_collapsed);

                // 只在真的收到新状态或链路状态/折叠状态变化时重画：没有新数据就不碰界面。
                int linkSig = 0;
                if (rt.Roster != null)
                    for (int i = 0; i < rt.Roster.Count; i++)
                        linkSig = linkSig * 7 + (int)((!rt.IsHost && rt.Roster[i] == 0)
                            ? rt.HostLinkState
                            : rt.LinkStateOf(new PeerId(rt.Roster[i])));
                int stamp = (PlayerStateSync.Version * 31 + rt.RosterCount) * 31 + linkSig * 3 + (_collapsed ? 1 : 0);
                if (stamp == _lastStamp) return;
                _lastStamp = stamp;

                Refresh();
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 刷新失败：" + ex.Message);
            }
        }

        private static void Build()
        {
            try
            {
                _root = new GameObject("DiceomancerCoopTeammate");
                UnityEngine.Object.DontDestroyOnLoad(_root);

                var canvas = _root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = CoopStyle.SortingOrder;
                var scaler = _root.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                scaler.matchWidthOrHeight = 0.5f;
                // 画布要挂 GraphicRaycaster，否则行上的 Button 收不到点击 ——
                // 点不开队友详情页，详情页里的四个数字就根本不会被造出来（用户 m01184 报的就是这个）。
                // 但"能点"只放开两处：行上的药丸、详情页底板；其余照旧 raycastTarget=false 穿透，
                // 游戏自己的遗物框/骰子/手牌照常点得到。详情页关掉就什么都没挡。
                _root.AddComponent<UnityEngine.UI.GraphicRaycaster>();

                // 位置：**左边缘、遗物竖列的下方**（纵向 64% 处开始，往下长）。
                // 用户实测（m10927）报过「把游戏本身的主动遗物框和骰子遮挡了，无法使用道具」，
                // 原因是原来落在 48%（屏幕 y≈561）之外——但游戏左侧那列遗物/骰子图标会随着
                // 遗物数量往下长，条数一多就压上来。改成从屏幕 y≈390 起（anchor 0.64），
                // 且留 x=18 的边距：遗物列 x 只到 ≈60，仍有余量；再多人往下长也不会顶到
                // 顶部栏（0~60）与左侧遗物列。宽度也从 300 收到 272，减少横向侵占。
                // 用户 m03239：正常就透明底子，像是一个按钮 —— 不再铺羊皮纸。
                // 底板会压住战斗画面里站在那个高度的怪，纯粹是遮挡。
                var panelGo = new GameObject("Panel", typeof(RectTransform));
                _panel = panelGo.GetComponent<RectTransform>();
                _panel.SetParent(_root.transform, false);
                _panel.localScale = Vector3.one;
                _panel.sizeDelta = new Vector2(PanelW, HeadH);
                // 锚定在左上角 y=-340（低于魔骰与主动遗物安全区 y=0..-280 并留有裕度）
                _panel.anchorMin = new Vector2(0f, 1f);
                _panel.anchorMax = new Vector2(0f, 1f);
                _panel.pivot = new Vector2(0f, 1f);
                _panel.anchoredPosition = new Vector2(18f, -340f);
                // 不描边（同上：透明底子）

                // 轻量可点击折叠耳标（独立 _collapsed 状态，收起时仅保留耳标、不遮挡底图）
                var ear = CoopStyle.NewImage(_panel, "CollapseEar",
                    new Vector2(0f, 1f), new Vector2(0f, 1f),
                    Vector2.zero, new Vector2(148f, HeadH - 4f),
                    new Color(0.10f, 0.08f, 0.06f, 0.34f), CoopStyle.RoundSprite(),
                    new Vector2(0f, 1f));
                ear.raycastTarget = true;
                var earBtn = ear.gameObject.AddComponent<Button>();
                earBtn.targetGraphic = ear;
                earBtn.transition = Selectable.Transition.None;
                earBtn.onClick.AddListener(delegate
                {
                    _collapsed = !_collapsed;
                    if (_list != null) _list.gameObject.SetActive(!_collapsed);
                    if (_collapseTxt != null)
                        _collapseTxt.text = "队友(" + SeatOfRow.Count + (_collapsed ? ") 展开" : ") 收起");
                    if (_panel != null)
                        _panel.sizeDelta = new Vector2(PanelW, _collapsed ? HeadH : HeadH + SeatOfRow.Count * RowH);
                });
                _collapseTxt = CoopStyle.NewText(ear.transform, "EarTxt", "队友 收起", 15f, OnScene,
                    TextAlignmentOptions.Center, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                TryOutline(_collapseTxt);

                var listGo = new GameObject("List", typeof(RectTransform));
                _list = listGo.GetComponent<RectTransform>();
                _list.SetParent(_panel, false);
                _list.anchorMin = new Vector2(0f, 1f);
                _list.anchorMax = new Vector2(1f, 1f);
                _list.pivot = new Vector2(0.5f, 1f);
                _list.anchoredPosition = new Vector2(0f, -HeadH);
                _list.sizeDelta = new Vector2(0f, 0f);

                // 兜底：面板下**所有** Image/Text 的 raycastTarget 都关掉，一个都不许吃点击
                foreach (var g in _root.GetComponentsInChildren<Graphic>(true))
                    if (g != null) g.raycastTarget = false;
                ear.raycastTarget = true;

                _built = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 状态面板已搭好（左边缘下三分之一，一个队友一块，人多往下长）");
            }
            catch (Exception ex)
            {
                _built = false;
                _root = null;
                DiceCoopPlugin.Log?.LogError("[Coop][队友] 搭面板失败：" + ex);
            }
        }

        private sealed class Row
        {
            public GameObject Go;
            public TextMeshProUGUI Name;
            public TextMeshProUGUI Hp;
            public TextMeshProUGUI Info;
            public Image LinkIcon;

            public Image Fill;
            public Image Pill;
        }

        /// <summary>按需要的块数增删行。多出来的人不影响已有块的位置。</summary>
        private static void EnsureRows(int n)
        {
            while (Rows.Count < n)
            {
                int i = Rows.Count;
                var go = new GameObject("Row" + i, typeof(RectTransform));
                var rt = go.GetComponent<RectTransform>();
                rt.SetParent(_list, false);
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(0.5f, 1f);
                rt.anchoredPosition = new Vector2(0f, -i * RowH);
                rt.sizeDelta = new Vector2(0f, RowH);

                var row = new Row { Go = go };

                // ── 一行 = 名字 + 职业 + 血量（用户 m03239：位置节点、职业「什么什么」这些都多余，
                // 地图上已经能看见对方小人了；金币/牌库/层 全部挪进二级界面）──
                // 药丸只做"点击区域 + 一点点底"，透明到不挡画面。
                var pill = CoopStyle.NewImage(rt, "Pill", Vector2.zero, Vector2.one,
                                              Vector2.zero, Vector2.zero,
                                              new Color(0.10f, 0.08f, 0.06f, 0.18f), CoopStyle.RoundSprite());
                var pillRt = pill.rectTransform;
                pillRt.offsetMin = new Vector2(0f, 4f);
                pillRt.offsetMax = new Vector2(0f, -2f);
                row.Pill = pill;
                // 一行 = 一个点击区：点开这个人的详情（详情里才有那四个能被骰子点中的数字）。
                pill.raycastTarget = true;

                var btn = go.AddComponent<UnityEngine.UI.Button>();
                btn.targetGraphic = pill;
                btn.transition = UnityEngine.UI.Selectable.Transition.None;
                int idx = i;
                btn.onClick.AddListener(delegate
                {
                    if (idx < SeatOfRow.Count)
                    {
                        int targetSeat = SeatOfRow[idx];
                        if (_detailOpen && _detailSeat == targetSeat) CloseDetail();
                        else OpenDetail(targetSeat);
                    }
                });

                row.LinkIcon = CoopStyle.NewImage(rt, "LinkIcon",
                    new Vector2(0f, 1f), new Vector2(0f, 1f),
                    new Vector2(PadX, -7f), new Vector2(16f, 16f),
                    HpFill, CoopUiAssets.GetLinkIcon(LinkIconKind.Connected),
                    new Vector2(0f, 1f));
                row.LinkIcon.preserveAspect = true;
                row.LinkIcon.raycastTarget = false;

                // 名字定宽：留出左侧链路小标与右侧职业/倒下态空间
                row.Name = CoopStyle.NewText(rt, "Name", "P1", 16f, OnScene, TextAlignmentOptions.Left,
                                             new Vector2(0f, 1f), new Vector2(0f, 1f),
                                             new Vector2(PadX + 20f, -4f), new Vector2(PanelW - PadX * 2f - 110f, 24f));
                row.Name.rectTransform.pivot = new Vector2(0f, 1f);
                row.Name.alignment = TextAlignmentOptions.Left;
                // 不换行（CoopStyle.NewText 已经设成 NoWrap），太长就省略号
                row.Name.overflowMode = TextOverflowModes.Ellipsis;

                TryOutline(row.Name);

                // 下排：血条与数值左右分栏（文字不再压在血条进度上方导致重叠）
                var barBg = CoopStyle.NewImage(rt, "HpBg", new Vector2(0f, 1f), new Vector2(0f, 1f),
                                               new Vector2(PadX, -33f), new Vector2(PanelW - PadX * 2f - 78f, 11f),
                                               new Color(0.10f, 0.08f, 0.06f, 0.55f), CoopStyle.RoundSprite(),
                                               new Vector2(0f, 1f));

                var fill = CoopStyle.NewImage(barBg.transform, "HpFill", Vector2.zero, Vector2.one,
                                              Vector2.zero, Vector2.zero, HpFill, CoopStyle.RoundSprite());
                row.Fill = fill;
                fill.rectTransform.pivot = new Vector2(0f, 0.5f);
                fill.rectTransform.offsetMin = Vector2.zero;
                fill.rectTransform.offsetMax = Vector2.zero;

                // 职业/倒下态：第一行右侧定宽（名字占了左边），超长省略
                row.Info = CoopStyle.NewText(rt, "Career", "", 14f, OnSceneSoft, TextAlignmentOptions.Right,
                                             new Vector2(1f, 1f), new Vector2(1f, 1f),
                                             new Vector2(-PadX, -4f), new Vector2(86f, 24f));
                row.Info.rectTransform.pivot = new Vector2(1f, 1f);
                row.Info.alignment = TextAlignmentOptions.Right;
                row.Info.overflowMode = TextOverflowModes.Ellipsis;
                TryOutline(row.Info);

                // 血量数字右栏（与血条同行、互不重叠）
                row.Hp = CoopStyle.NewText(rt, "HpText", "", 14f, OnScene, TextAlignmentOptions.Right,
                                           new Vector2(1f, 1f), new Vector2(1f, 1f),
                                           new Vector2(-PadX, -29f), new Vector2(74f, 20f));
                row.Hp.rectTransform.pivot = new Vector2(1f, 1f);
                row.Hp.alignment = TextAlignmentOptions.Right;
                TryOutline(row.Hp);

                Rows.Add(row);
            }

            for (int i = 0; i < Rows.Count; i++)
                Rows[i].Go.SetActive(i < n);
        }

        private static void Refresh()
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || _panel == null) return;

            int me = DiceCoopPlugin.LocalPeerIndex;
            PeerNames.SetLocalSeat(me);

            // 名单里的队友 + 还没进过名单但手上有状态的人（名单广播有延迟，别让人凭空消失）
            var seats = new List<int>();
            foreach (var seat in rt.Roster)
                if (seat != me) seats.Add(seat);
            foreach (var kv in PlayerStateSync.ByPeer)
                if (kv.Key != me && !seats.Contains(kv.Key) && PlayerStateSync.StateOf(kv.Key) != null)
                    seats.Add(kv.Key);
            seats.Sort();

            EnsureRows(seats.Count);
            _panel.sizeDelta = new Vector2(PanelW, _collapsed ? HeadH : HeadH + seats.Count * RowH);
            _list.sizeDelta = new Vector2(0f, seats.Count * RowH);
            if (_collapseTxt != null) _collapseTxt.text = "队友(" + seats.Count + (_collapsed ? ") 展开" : ") 收起");

            // 标题块在 m03239 换成"透明底、只要名字/职业/血量"时删掉了，
            // 这里可能为 null —— 不判空的话每帧空引用，后面整段都跑不完（m03631 日志刷屏）。
            if (_title != null)
                _title.text = seats.Count <= 0 ? "队友（等数据…）" : "队友 " + seats.Count + " 人";

            SeatOfRow.Clear();
            for (int i = 0; i < seats.Count; i++) SeatOfRow.Add(seats[i]);

            for (int i = 0; i < seats.Count; i++)
            {
                var row = Rows[i];
                int seat = seats[i];
                var s = PlayerStateSync.StateOf(seat);

                LinkState ls = (!rt.IsHost && seat == 0) ? rt.HostLinkState : rt.LinkStateOf(new PeerId(seat));
                if (row.LinkIcon != null)
                {
                    LinkIconKind kind = ls == LinkState.LinkDead ? LinkIconKind.LinkDead
                        : ls == LinkState.Recovering ? LinkIconKind.Recovering
                        : ls == LinkState.Connecting ? LinkIconKind.Connecting
                        : LinkIconKind.Connected;
                    row.LinkIcon.sprite = CoopUiAssets.GetLinkIcon(kind);
                    row.LinkIcon.color = ls == LinkState.LinkDead ? HpLow
                        : ls == LinkState.Recovering ? CoopStyle.Accent
                        : ls == LinkState.Connecting ? OnSceneSoft
                        : HpFill;
                }

                if (s == null)
                {
                    // 名单里有他、但一包状态都没收到（刚进来 / 还在加载 / 人已经不在了）。
                    // **绝不能再写"在交界地"**：那是拿不到数据时的瞎猜，用户反复抱怨的就是这句。
                    // 没数据就说没数据，血条保持空态。
                    var pre = RunSync.ColorsOf(seat);
                    row.Name.text = PeerNames.Of(seat) + "　等数据…";
                    row.Hp.text = "—";
                    row.Info.text = pre == null ? "" : CareerNames(pre);
                    row.Info.color = OnSceneSoft;
                    row.Pill.color = new Color(0.10f, 0.08f, 0.06f, 0.18f);
                    row.Fill.rectTransform.anchorMax = new Vector2(0f, 1f);
                    if (_detailOpen && _detailSeat == seat) FillDetail(seat, null, PresenceSync.PeerNodeIndex(seat));
                    continue;
                }

                var pick = RunSync.ColorsOf(seat);
                row.Name.text = PeerNames.Of(seat);
                bool isDown = IsDownState(s);
                row.Info.text = isDown ? "已倒下" : (pick == null ? "" : CareerNames(pick));
                row.Info.color = isDown ? HpLow : OnSceneSoft;
                row.Pill.color = isDown
                    ? new Color(CoopStyle.Slate.r, CoopStyle.Slate.g, CoopStyle.Slate.b, 0.36f)
                    : new Color(0.10f, 0.08f, 0.06f, 0.18f);

                int max = s.MaxHp > 0 ? s.MaxHp : 1;
                float ratio = Mathf.Clamp01((float)s.Hp / max);
                row.Hp.text = s.Hp + "/" + s.MaxHp;
                row.Fill.color = ratio <= 0.3f ? HpLow : HpFill;
                row.Fill.rectTransform.anchorMax = new Vector2(ratio, 1f);
                row.Fill.rectTransform.offsetMin = Vector2.zero;
                row.Fill.rectTransform.offsetMax = Vector2.zero;

                int peerNode = PresenceSync.PeerNodeIndex(seat);
                if (_detailOpen && _detailSeat == seat) FillDetail(seat, s, peerNode);
            }
        }


        // ───────────────────────── 二级界面：点队友看详情 ─────────────────────────

        /// <summary>
        /// 点一行队友 → 弹一块详情。
        ///
        /// 为什么要有这一层（用户 m03239）：一级只留"名字 / 职业 / 血量"，其余一律进来才看，
        /// 否则面板又变成一堵墙。金币、牌库、手牌、层·节点 这些现在就有数据；
        /// **遗物清单和卡组内容目前没有同步过**（`PlayerStateAction` 里只有数量，没有内容），
        /// 要显示它们必须"问那一端要一份"——那是协议侧的新活，等这一层先落地再接。
        /// </summary>
        internal static void OpenDetail(int seat)
        {
            try
            {
                if (seat < 0) return;
                if (_detailSeat != seat)
                {
                    _cardPage = 0;
                    _inlineStamp = null;
                }
                EnsureDetail();
                _detailOpen = true;
                _detailSeat = seat;
                if (_detailVeil != null) _detailVeil.SetActive(true);
                if (_detailGo != null) _detailGo.SetActive(true);
                // 遗物不常推：只有点开这一页的这一刻才向他要一份（见 TeammateDetail）。
                // 放在 FillDetail 之前 —— 万一对面回得极快，这一帧就能画出来。
                TeammateDetail.Request(seat);
                EnsureResNumbers(seat);
                FillDetail(seat, PlayerStateSync.StateOf(seat), PresenceSync.PeerNodeIndex(seat));
            }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][面板] 打开详情失败：" + ex.Message); }
        }

        internal static void CloseDetail()
        {
            HideHover();
            _detailOpen = false;
            _detailSeat = -1;
            if (_detailGo != null) _detailGo.SetActive(false);
            if (_detailVeil != null) _detailVeil.SetActive(false);
            // 数字不再属于任何人：清掉归属，否则下一次骰子点到它还会算到上一位头上。
            TeammateNumber.Unbind();
            _resSeat = -1;
        }

        private static float CardX(int i)
        {
            return i == 0 ? DetailPad : (356f + (i - 1) * 227f);
        }

        private static float CardW(int i)
        {
            return i == 0 ? 316f : 215f;
        }

        private static void EnsureDetail()
        {
            if (_detailGo != null) return;

            // 视觉压暗遮罩：**保持 raycastTarget = false**。
            // 详情页打开期间玩家需点击左上角主动遗物栏（含至尊骰）与右下角骰子托盘；
            // 若遮罩吃点击，会阻塞至尊骰激活与投骰交互（保留顶部手绘关闭按钮、Esc 及再次点击队友行关闭）。
            var veil = CoopStyle.NewImage(_root.transform, "DetailVeil",
                                          Vector2.zero, Vector2.one,
                                          Vector2.zero, Vector2.zero,
                                          new Color(0.03f, 0.025f, 0.02f, 0.34f), null);
            veil.raycastTarget = false;
            _detailVeil = veil.gameObject;
            _detailVeil.SetActive(false);

            // 居中偏右的手绘羊皮纸主卡（1280×780 @ (75, 20)）：
            // 左边留出 x=0..395 给左侧队友栏与左上角主动遗物/至尊骰，底部留出 y=0..150 给骰子条与结束回合按钮。
            var card = CoopStyleEx.NewFramedPanel(
                _root.transform,
                "Detail",
                new Vector2(0.5f, 0.5f),
                new Vector2(0.5f, 0.5f),
                new Vector2(75f, 20f),
                new Vector2(DetailW, DetailH),
                null,
                false);
            _detailGo = card.gameObject;
            var rt = card.rectTransform;
            rt.pivot = new Vector2(0.5f, 0.5f);

            // ── 顶部区：名字/职业 + 链路徽章 + 位置/战斗态 + 至尊骰提示 + 手绘关闭按钮 ──
            _detailTitle = CoopStyleEx.NewTmpText(
                rt, "Title", "", 32f, CoopStyle.Ink, TextAlignmentOptions.Left,
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(DetailPad, -18f), new Vector2(680f, 42f));
            _detailTitle.rectTransform.pivot = new Vector2(0f, 1f);
            _detailTitle.textWrappingMode = TextWrappingModes.NoWrap;

            _detailLinkPill = CoopStyleEx.NewPill(
                rt, "LinkPill", CoopStyle.ParchmentDark,
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(DetailPad, -64f), new Vector2(138f, 28f), false);
            _detailLinkPill.rectTransform.pivot = new Vector2(0f, 1f);
            _detailLinkIcon = CoopStyleEx.NewLinkIcon(
                _detailLinkPill.rectTransform, "Icon", LinkIconKind.Connected, CoopStyle.HpGreen,
                new Vector2(0f, 0.5f), new Vector2(0f, 0.5f),
                new Vector2(18f, 0f), new Vector2(18f, 18f));
            _detailLinkText = CoopStyleEx.NewTmpText(
                _detailLinkPill.rectTransform, "Text", "已连接", 15f, CoopStyle.Ink, TextAlignmentOptions.Left,
                Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            _detailLinkText.rectTransform.offsetMin = new Vector2(34f, 0f);
            _detailLinkText.rectTransform.offsetMax = new Vector2(-8f, 0f);
            _detailLinkText.textWrappingMode = TextWrappingModes.NoWrap;

            _detailWherePill = CoopStyleEx.NewPill(
                rt, "WherePill", CoopStyle.ParchmentDark,
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(DetailPad + 148f, -64f), new Vector2(460f, 28f), false);
            _detailWherePill.rectTransform.pivot = new Vector2(0f, 1f);
            _detailWhereText = CoopStyleEx.NewTmpText(
                _detailWherePill.rectTransform, "Text", "状态同步中…", 15f, CoopStyle.Ink, TextAlignmentOptions.Left,
                Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            _detailWhereText.rectTransform.offsetMin = new Vector2(12f, 0f);
            _detailWhereText.rectTransform.offsetMax = new Vector2(-12f, 0f);
            _detailWhereText.textWrappingMode = TextWrappingModes.NoWrap;

            var diceHintPill = CoopStyleEx.NewPill(
                rt, "DiceHintPill", new Color(0.91f, 0.84f, 0.70f, 0.92f),
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(740f, -24f), new Vector2(448f, 36f), false);
            diceHintPill.rectTransform.pivot = new Vector2(0f, 1f);
            var hintOutline = diceHintPill.gameObject.AddComponent<Outline>();
            hintOutline.effectColor = new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.35f);
            hintOutline.effectDistance = new Vector2(1f, -1f);
            var hintTxt = CoopStyleEx.NewTmpText(
                diceHintPill.rectTransform, "Text", "使用至尊骰时可直接点选下方 6 项数值", 16f, CoopStyle.InkSoft, TextAlignmentOptions.Center,
                Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            hintTxt.textWrappingMode = TextWrappingModes.NoWrap;

            var closeBtn = CoopStyleEx.NewHanddrawnCloseButton(
                rt, "Close",
                new Vector2(1f, 1f), new Vector2(1f, 1f),
                new Vector2(-24f, -22f), 52f,
                delegate { CloseDetail(); });
            if (closeBtn != null)
            {
                closeBtn.GetComponent<RectTransform>().pivot = new Vector2(1f, 1f);
            }

            var topDivider = CoopStyle.NewImage(
                rt, "TopDivider",
                new Vector2(0f, 1f), new Vector2(1f, 1f),
                new Vector2(DetailPad, -100f), new Vector2(-DetailPad * 2f, 2f),
                new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.28f), null,
                new Vector2(0f, 1f));
            topDivider.raycastTarget = false;

            // ── 主区：5 张英雄级 RNumber 卡片 + 深胡桃木数值凹槽（raycastTarget 全部关闭，绝不挡骰子选数） ──
            for (int i = 0; i < ResNames.Length; i++)
            {
                float cx = CardX(i);
                float cw = CardW(i);

                var cardBg = CoopStyle.NewImage(
                    rt, "StatCard" + i,
                    new Vector2(0f, 1f), new Vector2(0f, 1f),
                    new Vector2(cx, -112f), new Vector2(cw, 118f),
                    CoopStyle.ParchmentDark, CoopStyle.RoundSprite(),
                    new Vector2(0f, 1f));
                cardBg.raycastTarget = false;
                var cardOutline = cardBg.gameObject.AddComponent<Outline>();
                cardOutline.effectColor = new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.45f);
                cardOutline.effectDistance = new Vector2(1.2f, -1.2f);

                float wellW = cw - 28f;
                var well = CoopStyle.NewImage(
                    rt, "StatWell" + i,
                    new Vector2(0f, 1f), new Vector2(0f, 1f),
                    new Vector2(cx + 14f, -152f), new Vector2(wellW, 64f),
                    StatWellBg, CoopStyle.RoundSprite(),
                    new Vector2(0f, 1f));
                well.raycastTarget = false;

                if (i == 0)
                {
                    var slash = CoopStyleEx.NewTmpText(
                        rt, "HpSlash", "/", 28f, PageTextSoft, TextAlignmentOptions.Center,
                        new Vector2(0f, 1f), new Vector2(0f, 1f),
                        new Vector2(cx + 144f, -159f), new Vector2(28f, 50f));
                    slash.rectTransform.pivot = new Vector2(0f, 1f);
                }

                if (i == 4)
                {
                    _energyCapText = CoopStyleEx.NewTmpText(
                        rt, "EnergyCap", "", 16f, CoopStyle.InkSoft, TextAlignmentOptions.Right,
                        new Vector2(0f, 1f), new Vector2(0f, 1f),
                        new Vector2(cx + 112f, -122f), new Vector2(89f, 24f));
                    _energyCapText.rectTransform.pivot = new Vector2(0f, 1f);
                    _energyCapText.textWrappingMode = TextWrappingModes.NoWrap;
                }
            }

            // ── 次要信息摘要 + 图鉴（TeammateBook）入口 ──
            var infoPill = CoopStyleEx.NewPill(
                rt, "SummaryBar", CoopStyle.ParchmentDark,
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(DetailPad, -242f), new Vector2(764f, 46f), false);
            infoPill.rectTransform.pivot = new Vector2(0f, 1f);
            var infoOutline = infoPill.gameObject.AddComponent<Outline>();
            infoOutline.effectColor = new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.32f);
            infoOutline.effectDistance = new Vector2(1f, -1f);

            _detailBody = CoopStyleEx.NewTmpText(
                infoPill.rectTransform, "Body", "", 19f, CoopStyle.Ink, TextAlignmentOptions.Left,
                Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            _detailBody.rectTransform.offsetMin = new Vector2(16f, 4f);
            _detailBody.rectTransform.offsetMax = new Vector2(-16f, -4f);
            _detailBody.textWrappingMode = TextWrappingModes.NoWrap;

            _bookRelicBtn = CoopStyleEx.NewButton(
                rt, "BtnBookRelics", "查看全部遗物", 18f, CoopStyle.ParchmentDark, CoopStyle.Ink,
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(806f, -243f), new Vector2(216f, 44f),
                delegate { if (_detailSeat >= 0) TeammateBook.Open(_detailSeat, true); });
            if (_bookRelicBtn != null)
            {
                _bookRelicBtn.GetComponent<RectTransform>().pivot = new Vector2(0f, 1f);
                _bookRelicBtnLabel = _bookRelicBtn.GetComponentInChildren<TextMeshProUGUI>(true);
            }

            _bookDeckBtn = CoopStyleEx.NewButton(
                rt, "BtnBookDeck", "查看完整牌组", 18f, CoopStyle.ParchmentDark, CoopStyle.Ink,
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(1036f, -243f), new Vector2(216f, 44f),
                delegate { if (_detailSeat >= 0) TeammateBook.Open(_detailSeat, false); });
            if (_bookDeckBtn != null)
            {
                _bookDeckBtn.GetComponent<RectTransform>().pivot = new Vector2(0f, 1f);
                _bookDeckBtnLabel = _bookDeckBtn.GetComponentInChildren<TextMeshProUGUI>(true);
            }

            // 下方：内联遗物图标条 + 可翻页 6×3 牌组格
            BuildInline(rt);

            _detailGo.SetActive(false);
        }

        private static void FillDetail(int seat, PlayerStateAction s, int peerNode)
        {
            if (_detailTitle == null || _detailBody == null) return;
            TeammatePointer.Invalidate();   // 详情页要重建了 → 候选重扫

            var pick = RunSync.ColorsOf(seat);
            _detailTitle.text = PeerNames.Of(seat) + "　·　" + (pick == null ? "—" : CareerNames(pick));

            var runtime = DiceCoopPlugin.Runtime;
            if (runtime != null && _detailLinkPill != null && _detailLinkIcon != null && _detailLinkText != null)
            {
                LinkState ls = (!runtime.IsHost && seat == 0) ? runtime.HostLinkState : runtime.LinkStateOf(new PeerId(seat));
                LinkIconKind ik = ls == LinkState.LinkDead ? LinkIconKind.LinkDead
                    : ls == LinkState.Recovering ? LinkIconKind.Recovering
                    : ls == LinkState.Connecting ? LinkIconKind.Connecting
                    : LinkIconKind.Connected;
                _detailLinkIcon.sprite = CoopUiAssets.GetLinkIcon(ik);
                _detailLinkIcon.color = ls == LinkState.LinkDead ? CoopStyleEx.DangerInk
                    : ls == LinkState.Recovering ? CoopStyle.Accent
                    : ls == LinkState.Connecting ? CoopStyle.InkSoft
                    : CoopStyle.HpGreen;
                _detailLinkText.text = ls == LinkState.LinkDead ? "连接断开"
                    : ls == LinkState.Recovering ? "正在重连"
                    : ls == LinkState.Connecting ? "正在连接"
                    : "联机正常";
                _detailLinkText.color = ls == LinkState.LinkDead ? CoopStyleEx.DangerInk : CoopStyle.Ink;
                _detailLinkPill.color = ls == LinkState.LinkDead ? CoopStyleEx.RejectBg : CoopStyle.ParchmentDark;
            }

            if (s == null)
            {
                if (_detailWhereText != null)
                {
                    _detailWhereText.text = "尚未收到该队友本局状态（显示上次缓存）";
                    _detailWhereText.color = CoopStyle.InkSoft;
                }
                if (_detailWherePill != null) _detailWherePill.color = CoopStyle.ParchmentDark;
                if (_energyCapText != null) _energyCapText.text = "";
                _detailBody.text = "牌库：—　·　手牌：—　·　遗物：等待响应…";
                _detailBody.color = CoopStyle.InkSoft;
                if (_bookRelicBtnLabel != null) _bookRelicBtnLabel.text = "查看全部遗物";
                if (_bookDeckBtnLabel != null) _bookDeckBtnLabel.text = "查看完整牌组";
                UpdateResValues(seat, null);
                FillInline(seat);
                return;
            }

            bool isDown = IsDownState(s);
            if (_detailWhereText != null && _detailWherePill != null)
            {
                string whereStr = WhereText(s);
                string prog = s.Floor > 0 ? ("第 " + s.Floor + " 段") : "初始段";
                string nodeStr = peerNode >= 0 ? (" · " + PresenceSync.Describe(peerNode)) : "";
                _detailWhereText.text = isDown
                    ? ("已倒下（等队友在篝火救援） · " + prog + nodeStr)
                    : (whereStr + " · " + prog + nodeStr);
                _detailWhereText.color = isDown ? CoopStyleEx.DangerInk : CoopStyle.Ink;
                _detailWherePill.color = isDown ? CoopStyleEx.RejectBg : CoopStyle.ParchmentDark;
            }

            if (_energyCapText != null)
            {
                _energyCapText.text = s.EnergyMax > 0 ? ("上限 " + s.EnergyMax) : "";
            }

            // ── 遗物（TeammateDetail 懒请求） ──
            string relics;
            int relicCount;
            string relicSummary;
            if (TeammateDetail.TryGet(seat, out relics, out relicCount))
            {
                _relicNames = relicCount > 0 ? relics : null;
                _relicDescs = TeammateDetail.Descs(seat);
                if (relicCount < 0)
                {
                    relicSummary = "遗物：对端版本较旧暂不可读";
                    if (_bookRelicBtnLabel != null) _bookRelicBtnLabel.text = "全部遗物";
                }
                else
                {
                    relicSummary = "遗物：" + relicCount + " 个";
                    if (_bookRelicBtnLabel != null) _bookRelicBtnLabel.text = "全部遗物 (" + relicCount + ")";
                }
            }
            else
            {
                relicSummary = "遗物：请求同步中…";
                if (_bookRelicBtnLabel != null) _bookRelicBtnLabel.text = "全部遗物";
            }

            // ── 卡组 ──
            _deckNames = s.DeckNames;
            int deckNameCount = 0;
            if (!string.IsNullOrEmpty(s.DeckNames)) deckNameCount = s.DeckNames.Split('\u001F').Length;
            int showDeckCount = deckNameCount > 0 ? deckNameCount : s.DeckCount;
            if (_bookDeckBtnLabel != null)
            {
                _bookDeckBtnLabel.text = showDeckCount > 0 ? ("完整牌组 (" + showDeckCount + ")") : "完整牌组";
            }

            _detailBody.color = CoopStyle.Ink;
            _detailBody.text = "牌库：" + s.DeckCount + " 张　·　手牌：" + s.HandCount + " 张　·　" + relicSummary;

            UpdateResValues(seat, s);
            FillInline(seat);
        }

        // ───────────────────────── 队友详情页的数字（可被至尊骰点中） ─────────────────────────

        /// <summary>
        /// 给某一个队友把五项资源（+ 血量上限共 6 个 RNumber）备好，换人时重建归属。
        /// 绝不改为纯文本假数字：`RollNumberManager.EnterChooseRNumberMod` 只识别 `allRNumbers`。
        /// </summary>
        private static void EnsureResNumbers(int seat)
        {
            if (_resSeat == seat && _resRn[0] != null)
            {
                for (int i = 0; i < ResNames.Length; i++)
                {
                    if (_resRn[i] != null) TeammateNumber.Bind(_resRn[i], seat, KindOfRow(i), -1);
                }
                if (_resMaxRn != null) TeammateNumber.Bind(_resMaxRn, seat, TeammateResourceRequestMsg.KindMaxHp, -1);
                return;
            }

            TeammateNumber.Unbind();
            _resSeat = seat;

            for (int i = 0; i < ResNames.Length; i++)
            {
                float cx = CardX(i);

                if (_resLabel[i] == null)
                {
                    string lbl = i == 0 ? "血量 / 上限" : ResNames[i];
                    _resLabel[i] = CoopStyleEx.NewTmpText(
                        _detailGo.transform, "ResLabel" + i, lbl, 18f,
                        CoopStyle.InkSoft, TextAlignmentOptions.Left,
                        new Vector2(0f, 1f), new Vector2(0f, 1f),
                        new Vector2(cx + 14f, -122f), new Vector2(150f, 24f));
                    _resLabel[i].rectTransform.pivot = new Vector2(0f, 1f);
                    _resLabel[i].textWrappingMode = TextWrappingModes.NoWrap;
                }

                if (_resValue[i] == null)
                {
                    float vw = i == 0 ? 124f : 175f;
                    float vx = cx + 20f;
                    _resValue[i] = CoopStyle.NewText(
                        _detailGo.transform, "ResValue" + i, "—", 34f, PageText,
                        TextAlignmentOptions.Center,
                        new Vector2(0f, 1f), new Vector2(0f, 1f),
                        new Vector2(vx, -159f), new Vector2(vw, 50f));
                    _resValue[i].rectTransform.pivot = new Vector2(0f, 1f);
                }

                // 血量卡右侧独立凹槽位放置血量上限，彻底消除旧版重叠（x=200..324）
                if (i == 0)
                {
                    if (_resMax == null)
                    {
                        _resMax = CoopStyle.NewText(
                            _detailGo.transform, "ResMax", "—", 34f, PageText,
                            TextAlignmentOptions.Center,
                            new Vector2(0f, 1f), new Vector2(0f, 1f),
                            new Vector2(cx + 172f, -159f), new Vector2(124f, 50f));
                        _resMax.rectTransform.pivot = new Vector2(0f, 1f);
                    }

                    if (_resMaxRn == null)
                    {
                        string whyMax;
                        _resMaxRn = TeammateNumber.AttachTo(_resMax, TeammateResourceRequestMsg.KindMaxHp, out whyMax);
                        if (_resMaxRn != null) PlaceCell(_resMaxRn, 0, true);
                    }
                }

                if (_resRn[i] == null)
                {
                    string whyAttach;
                    _resRn[i] = TeammateNumber.AttachTo(_resValue[i], KindOfRow(i), out whyAttach);
                    if (_resRn[i] == null)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][面板] 第 " + i + " 格接不上骰子（" +
                                                       whyAttach + "），这一格点不了，但数值照常显示");
                    }
                    else
                    {
                        PlaceCell(_resRn[i], i, false);
                        DiceCoopPlugin.Log?.LogInfo("[Coop][面板] 数字自检 #" + i + "：" +
                                                    TeammateNumber.Describe(_resRn[i]));
                    }
                }
            }

            TeammateNumber.ShowAll();

            if (TeammateNumber.ChoosingNow())
            {
                TeammateNumber.EnterChooseIfChoosing();
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 打开详情时骰子正在选数 → 六个数字补登记变紫");
            }
        }

        private static int KindOfRow(int i)
        {
            switch (i)
            {
                case 0: return TeammateResourceRequestMsg.KindHp;
                case 1: return TeammateResourceRequestMsg.KindGold;
                case 2: return TeammateResourceRequestMsg.KindDraw;
                case 3: return TeammateResourceRequestMsg.KindDiscard;
                default: return TeammateResourceRequestMsg.KindEnergy;
            }
        }

        /// <summary>把挂了 RNumber 的文字精确对齐到对应的深胡桃木凹槽中。</summary>
        private static void PlaceCell(object rn, int i, bool isMaxHp = false)
        {
            var comp = rn as Component;
            var rt = comp == null ? null : comp.GetComponent<RectTransform>();
            if (rt == null) return;

            float cx = CardX(i);
            float x = isMaxHp ? (cx + 172f) : (cx + 20f);
            float w = i == 0 ? 124f : 175f;

            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -159f);
            rt.sizeDelta = new Vector2(w, 50f);
            rt.localScale = Vector3.one;
        }

        private static void UpdateResValues(int seat, PlayerStateAction s)
        {
            for (int i = 0; i < ResNames.Length; i++)
            {
                int kind = KindOfRow(i);
                int v = -1;
                if (s != null)
                {
                    switch (kind)
                    {
                        case TeammateResourceRequestMsg.KindHp: v = s.Hp; break;
                        case TeammateResourceRequestMsg.KindMaxHp: v = s.MaxHp; break;
                        case TeammateResourceRequestMsg.KindGold: v = s.Gold; break;
                        case TeammateResourceRequestMsg.KindDraw: v = s.DrawCount; break;
                        case TeammateResourceRequestMsg.KindDiscard: v = s.DiscardCount; break;
                        case TeammateResourceRequestMsg.KindEnergy: v = s.Energy; break;
                    }
                }

                if (kind == TeammateResourceRequestMsg.KindEnergy)
                {
                    string dsig = seat + "|" + (s == null ? "null" : (s.Hp + "," + s.MaxHp + "," + s.Gold + "," + s.DrawCount + "," + s.DiscardCount + "," + s.HandCount + "," + s.Energy));
                    if (dsig != _dbgPanelSig)
                    {
                        _dbgPanelSig = dsig;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][面板] 画 P" + seat + " 的快照：" + (s == null ? "null" : ("抽 " + s.DrawCount + " 弃 " + s.DiscardCount + " 手 " + s.HandCount + " 能 " + s.Energy)));
                    }
                }

                if (v < 0) v = TeammateResource.LastKnown(seat, kind);

                if (_resValue[i] != null)
                {
                    _resValue[i].text = v < 0 ? "—" : v.ToString();
                    _resValue[i].gameObject.SetActive(true);

                    if (i == 0 && _resMax != null)
                    {
                        int maxKnown = s != null ? s.MaxHp : TeammateResource.LastKnown(seat, TeammateResourceRequestMsg.KindMaxHp);
                        _resMax.text = maxKnown < 0 ? "—" : maxKnown.ToString();
                        if (_resMaxRn != null && maxKnown >= 0)
                            TeammateNumber.Bind(_resMaxRn, seat, TeammateResourceRequestMsg.KindMaxHp, maxKnown);
                    }
                }

                if (v < 0) continue;

                if (_resRn[i] != null) TeammateNumber.Bind(_resRn[i], seat, KindOfRow(i), v);
            }

            if (TeammateNumber.ManagerAlive()) TeammateNumber.SetDiceMode(TeammateNumber.ChoosingNow());
        }

        // ───────────────────────── 下方内联遗物条 + 可翻页 6×3 牌组格 ─────────────────────────

        private static void BuildInline(Transform page)
        {
            if (_inlineGo != null) return;

            _inlineGo = new GameObject("Inline", typeof(RectTransform));
            var art = _inlineGo.GetComponent<RectTransform>();
            art.SetParent(page != null ? page : _root.transform, false);
            art.anchorMin = new Vector2(0f, 1f);
            art.anchorMax = new Vector2(1f, 1f);
            art.pivot = new Vector2(0f, 1f);
            art.anchoredPosition = new Vector2(DetailPad, -304f);
            art.sizeDelta = new Vector2(-DetailPad * 2f, 452f);
            TeammatePointer.Attach(art);
        }

        private static void ClearInline()
        {
            _inlineTip = null;
            if (_inlineGo == null) return;
            for (int i = _inlineGo.transform.childCount - 1; i >= 0; i--)
            {
                var c = _inlineGo.transform.GetChild(i);
                if (c != null) UnityEngine.Object.Destroy(c.gameObject);
            }
        }

        private static TMPro.TextMeshProUGUI InlineTip()
        {
            if (_inlineTip != null) return _inlineTip;
            _inlineTip = CoopStyleEx.NewTmpText(
                _inlineGo.transform, "Tip", "悬停遗物查看说明，点击卡牌打开卡面大图与词条。", 17f,
                CoopStyle.InkSoft, TextAlignmentOptions.Left,
                new Vector2(0f, 0f), new Vector2(1f, 0f),
                new Vector2(0f, 6f), new Vector2(0f, 28f));
            _inlineTip.rectTransform.pivot = new Vector2(0f, 0f);
            _inlineTip.textWrappingMode = TextWrappingModes.NoWrap;
            return _inlineTip;
        }

        private static void FillInline(int seat)
        {
            BuildInline(_detailGo != null ? _detailGo.transform : null);
            if (_inlineGo == null) return;

            string stamp = seat + "|" + _cardPage + "|" + (_relicNames ?? "") + "|" + (_relicDescs ?? "") + "|" + (_deckNames ?? "");
            if (_inlineStamp == stamp && _inlineGo.transform.childCount > 0) return;
            _inlineStamp = stamp;

            ClearInline();
            TeammatePointer.Invalidate();

            // ── 遗物栏（最多 18 格，鼠标悬停即显浮窗） ──
            var relicCap = CoopStyleEx.NewTmpText(
                _inlineGo.transform, "RelicCap", "持有遗物（悬停图标看说明）", 18f,
                CoopStyle.InkSoft, TextAlignmentOptions.Left,
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(0f, 0f), new Vector2(420f, 24f));
            relicCap.rectTransform.pivot = new Vector2(0f, 1f);
            relicCap.textWrappingMode = TextWrappingModes.NoWrap;

            string relics = _relicNames;
            string[] relicArr = string.IsNullOrEmpty(relics) ? new string[0] : relics.Split('\u001F');
            string[] relicDescArr = string.IsNullOrEmpty(_relicDescs)
                                        ? new string[0]
                                        : _relicDescs.Split('\u001F');
            int shown = relicArr.Length > 18 ? 18 : relicArr.Length;
            DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 遗物行：名字=" + relicArr.Length
                + " 条（前缀=" + (string.IsNullOrEmpty(relics) ? "空" : relics.Substring(0, Mathf.Min(24, relics.Length)))
                + "）说明=" + relicDescArr.Length + " 条 画出格=" + shown);

            if (shown == 0)
            {
                var emptyRelic = CoopStyleEx.NewTmpText(
                    _inlineGo.transform, "RelicEmpty", "（当前暂无遗物数据或未持有遗物）", 18f,
                    CoopStyle.InkSoft, TextAlignmentOptions.Left,
                    new Vector2(0f, 1f), new Vector2(0f, 1f),
                    new Vector2(4f, -38f), new Vector2(560f, 36f));
                emptyRelic.rectTransform.pivot = new Vector2(0f, 1f);
                emptyRelic.textWrappingMode = TextWrappingModes.NoWrap;
            }
            else
            {
                for (int i = 0; i < shown; i++)
                {
                    string rawName = relicArr[i];
                    string nice = TeammateCodex.Relic(rawName);
                    var icon = TeammateCodex.RelicIcon(rawName);
                    Sprite sprite = icon;
                    string label = icon != null ? null : (string.IsNullOrEmpty(nice) ? "?" : nice.Substring(0, 1));

                    float rx = i * 64f;
                    var slotBg = CoopStyle.NewImage(
                        _inlineGo.transform, "RelicSlot" + i,
                        new Vector2(0f, 1f), new Vector2(0f, 1f),
                        new Vector2(rx, -28f), new Vector2(58f, 58f),
                        RelicSlotBg, CoopStyle.RoundSprite(),
                        new Vector2(0f, 1f));
                    slotBg.raycastTarget = false;
                    var slotOutline = slotBg.gameObject.AddComponent<Outline>();
                    slotOutline.effectColor = new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.45f);
                    slotOutline.effectDistance = new Vector2(1f, -1f);

                    var cell = CoopStyle.NewImage(
                        _inlineGo.transform, "Relic" + i,
                        new Vector2(0f, 1f), new Vector2(0f, 1f),
                        new Vector2(rx + 4f, -32f), new Vector2(50f, 50f),
                        sprite != null ? Color.white : new Color(0f, 0f, 0f, 0f),
                        sprite != null ? sprite : CoopStyle.RoundSprite(),
                        new Vector2(0f, 1f));
                    cell.preserveAspect = true;
                    cell.raycastTarget = true;

                    if (sprite == null && label != null)
                    {
                        var ch = CoopStyleEx.NewTmpText(
                            cell.rectTransform, "C", label, 22f, CoopStyle.Ink,
                            TextAlignmentOptions.Center, Vector2.zero, Vector2.one,
                            Vector2.zero, Vector2.zero);
                    }

                    string desc = i < relicDescArr.Length ? relicDescArr[i] : null;
                    if (string.IsNullOrEmpty(desc)) desc = TeammateCodex.RelicDesc(rawName);

                    var hover = cell.gameObject.AddComponent<TipHover>();
                    hover.Name = nice;
                    hover.Desc = desc;
                }
            }

            var midDivider = CoopStyle.NewImage(
                _inlineGo.transform, "MidDivider",
                new Vector2(0f, 1f), new Vector2(1f, 1f),
                new Vector2(0f, -98f), new Vector2(0f, 1.5f),
                new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.22f), null,
                new Vector2(0f, 1f));
            midDivider.raycastTarget = false;

            // ── 牌组：合并同名计数 + 支持内联 6×3 翻页 ──
            string deck = _deckNames;
            string[] cards = string.IsNullOrEmpty(deck) ? new string[0] : deck.Split('\u001F');

            var order = new System.Collections.Generic.List<string>();
            var counts = new System.Collections.Generic.Dictionary<string, int>();
            for (int i = 0; i < cards.Length; i++)
            {
                if (string.IsNullOrEmpty(cards[i])) continue;
                if (!counts.ContainsKey(cards[i])) { counts[cards[i]] = 0; order.Add(cards[i]); }
                counts[cards[i]] = counts[cards[i]] + 1;
            }

            const int cols = InlineCols;
            const int rows = InlineRows;
            const int perPage = cols * rows;
            int totalPages = Math.Max(1, (order.Count + perPage - 1) / perPage);
            if (_cardPage >= totalPages) _cardPage = totalPages - 1;
            if (_cardPage < 0) _cardPage = 0;

            var deckCap = CoopStyleEx.NewTmpText(
                _inlineGo.transform, "DeckCap", "牌组概览（点击卡名查看完整卡面与词条）", 18f,
                CoopStyle.InkSoft, TextAlignmentOptions.Left,
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(0f, -110f), new Vector2(560f, 26f));
            deckCap.rectTransform.pivot = new Vector2(0f, 1f);
            deckCap.textWrappingMode = TextWrappingModes.NoWrap;

            if (totalPages > 1)
            {
                var prevBtn = PagerButton("上一页", new Vector2(900f, -106f), delegate
                {
                    if (_cardPage > 0) { _cardPage--; FillInline(_detailSeat); }
                });
                if (prevBtn != null) prevBtn.interactable = _cardPage > 0;

                var pageTxt = CoopStyleEx.NewTmpText(
                    _inlineGo.transform, "InlinePageTxt", "第 " + (_cardPage + 1) + " / " + totalPages + " 页", 16f,
                    CoopStyle.InkSoft, TextAlignmentOptions.Center,
                    new Vector2(0f, 1f), new Vector2(0f, 1f),
                    new Vector2(1000f, -108f), new Vector2(120f, 28f));
                pageTxt.rectTransform.pivot = new Vector2(0f, 1f);
                pageTxt.textWrappingMode = TextWrappingModes.NoWrap;

                var nextBtn = PagerButton("下一页", new Vector2(1126f, -106f), delegate
                {
                    if (_cardPage < totalPages - 1) { _cardPage++; FillInline(_detailSeat); }
                });
                if (nextBtn != null) nextBtn.interactable = _cardPage < totalPages - 1;
            }

            const float cellH = 66f;
            const float gapY = 10f;
            const float top = -148f;

            int start = _cardPage * perPage;
            int end = Math.Min(order.Count, start + perPage);
            if (order.Count == 0)
            {
                var emptyDeck = CoopStyleEx.NewTmpText(
                    _inlineGo.transform, "DeckEmpty", "（尚未同步到牌组明细，稍候或点击右上角“完整牌组”查看）", 19f,
                    CoopStyle.InkSoft, TextAlignmentOptions.Left,
                    new Vector2(0f, 1f), new Vector2(0f, 1f),
                    new Vector2(4f, -158f), new Vector2(720f, 36f));
                emptyDeck.rectTransform.pivot = new Vector2(0f, 1f);
                emptyDeck.textWrappingMode = TextWrappingModes.NoWrap;
            }
            else
            {
                for (int idx = start; idx < end; idx++)
                {
                    int slot = idx - start;
                    string rawCard = order[idx];
                    int n = counts[rawCard];
                    string cn = TeammateCodex.Card(rawCard);
                    string shownText = n > 1 ? (n + "x " + cn) : cn;

                    int col = slot % cols;
                    int row = slot / cols;
                    float a0 = col / (float)cols;
                    float a1 = (col + 1) / (float)cols;
                    float y = top - row * (cellH + gapY);

                    var cell = CoopStyle.NewImage(
                        _inlineGo.transform, "Card" + slot,
                        new Vector2(a0, 1f), new Vector2(a1, 1f),
                        new Vector2(4f, y), new Vector2(-10f, cellH),
                        CardTileBg, CoopStyle.RoundSprite(),
                        new Vector2(0f, 1f));
                    cell.raycastTarget = true;

                    var cellOutline = cell.gameObject.AddComponent<Outline>();
                    cellOutline.effectColor = new Color(CoopStyle.Frame.r, CoopStyle.Frame.g, CoopStyle.Frame.b, 0.50f);
                    cellOutline.effectDistance = new Vector2(1.2f, -1.2f);

                    var line = CoopStyleEx.NewTmpText(
                        cell.rectTransform, "T", shownText, 20f, CoopStyle.Ink,
                        TextAlignmentOptions.Center, Vector2.zero, Vector2.one,
                        Vector2.zero, Vector2.zero);
                    line.rectTransform.offsetMin = new Vector2(10f, 4f);
                    line.rectTransform.offsetMax = new Vector2(-10f, -4f);
                    line.textWrappingMode = TextWrappingModes.NoWrap;
                    line.overflowMode = TextOverflowModes.Ellipsis;

                    var tip = cell.gameObject.AddComponent<TipHover>();
                    tip.Name = shownText;
                    tip.Desc = TeammateCodex.CardDesc(rawCard);
                    tip.Raw = rawCard;
                    tip.ClickToShow = true;

                    var btn = cell.gameObject.AddComponent<UnityEngine.UI.Button>();
                    btn.targetGraphic = cell;
                    ColorBlock cb = btn.colors;
                    cb.normalColor = Color.white;
                    cb.highlightedColor = new Color(1.04f, 1.02f, 0.96f, 1f);
                    cb.pressedColor = new Color(0.88f, 0.84f, 0.76f, 1f);
                    cb.fadeDuration = 0.08f;
                    btn.colors = cb;
                    var captured = tip;
                    btn.onClick.AddListener(delegate { ShowTip(captured); });
                }
            }

            InlineTip();
        }

        private static Button PagerButton(string label, Vector2 pos, UnityEngine.Events.UnityAction action)
        {
            var btn = CoopStyleEx.NewButton(
                _inlineGo.transform, "Pager_" + label, label, 16f,
                CoopStyle.ParchmentDark, CoopStyle.Ink,
                new Vector2(0f, 1f), new Vector2(0f, 1f),
                pos, new Vector2(96f, 32f), action);
            if (btn != null) btn.GetComponent<RectTransform>().pivot = new Vector2(0f, 1f);
            return btn;
        }

        // ── 卡牌预览页 + 悬停小浮窗（用户 m04210：遗物是悬浮反馈，卡牌是点开看图） ──
        private static GameObject _previewGo;
        private static UnityEngine.UI.Button _previewBlankBtn;   // 预览底板那个"点空白关闭"（只挂一次）
        private static string _hoverName;                        // 当前浮窗在说哪一件东西（去抖用）
        private static GameObject _hoverGo;
        private static TMPro.TextMeshProUGUI _hoverText;

        private static void ShowTip(TipHover tip)
        {
            if (tip == null) return;
            // 卡牌走"点开大图"，这里的提示行只留给遗物
            if (tip.ClickToShow) { OpenCardPreview(tip.Raw); return; }

            var line = InlineTip();
            if (line == null) return;
            string d = tip.Desc;
            if (string.IsNullOrEmpty(d)) d = "（没查到这一项的说明文字）";
            line.text = tip.Name + "　" + d;
        }

        /// <summary>光标旁边的小浮窗（遗物用）；移开就消失。</summary>
        private static void ShowHover(string name, string desc)
        {
            if (_root == null) return;
            // 同一样东西被反复触发"进出"（格子会被数字补齐挪位置、鼠标抖动都会）时，
            // 只跟着挪位置，不重建浮窗、也不再刷一行日志。
            if (_hoverGo != null && _hoverGo.activeSelf && _hoverName == name)
            {
                PositionHover();
                return;
            }
            _hoverName = name;
            DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 悬停：" + name);
            if (_hoverGo == null)
            {
                _hoverGo = new GameObject("HoverTip", typeof(RectTransform));
                var art = _hoverGo.GetComponent<RectTransform>();
                // **必须挂在画布根上**：以前挂的是 `_detailGo`（详情页），页面一关浮窗就跟着没了，
                // 表现就是"悬停遗物有日志、屏幕上什么也没有"（用户 m00803）。
                art.SetParent(_root.transform, false);
                art.anchorMin = Vector2.zero;
                art.anchorMax = Vector2.zero;
                art.pivot = new Vector2(0f, 1f);
                art.sizeDelta = new Vector2(360f, 96f);

                var bg = CoopStyle.NewImage(_hoverGo.transform, "Bg",
                                            Vector2.zero, Vector2.one,
                                            Vector2.zero, Vector2.zero,
                                            new Color(0.14f, 0.11f, 0.09f, 0.96f),
                                            CoopStyle.RoundSprite());
                if (bg != null)
                {
                    bg.rectTransform.offsetMin = Vector2.zero;
                    bg.rectTransform.offsetMax = Vector2.zero;
                    bg.raycastTarget = false;
                    var hoverOutline = bg.gameObject.AddComponent<Outline>();
                    hoverOutline.effectColor = CoopStyle.Frame;
                    hoverOutline.effectDistance = new Vector2(1.5f, -1.5f);
                }

                _hoverText = CoopStyle.NewText(_hoverGo.transform, "T", "", 19f, PageText,
                                               TextAlignmentOptions.TopLeft,
                                               new Vector2(0f, 0f), new Vector2(1f, 1f),
                                               Vector2.zero, Vector2.zero);
                var tr = _hoverText.rectTransform;
                tr.offsetMin = new Vector2(10f, 8f);
                tr.offsetMax = new Vector2(-10f, -8f);
                _hoverText.enableWordWrapping = true;
                _hoverText.raycastTarget = false;
            }

            string d = desc;
            if (string.IsNullOrEmpty(d)) d = "（没查到这一项的说明文字）";
            _hoverText.text = name + "\n" + d;

            // 高度按真实文本算：遗物说明有长有短（几行到十几行），写死 96/150 会被截掉。
            var rect = _hoverGo.GetComponent<RectTransform>();
            float h = 96f;
            try
            {
                _hoverText.ForceMeshUpdate();
                h = _hoverText.preferredHeight + 20f;
            }
            catch
            {
                h = _hoverText.text.Length > 60 ? 150f : 96f;
            }
            if (h < 60f) h = 60f;
            if (h > 420f) h = 420f;
            rect.sizeDelta = new Vector2(360f, h);

            _hoverGo.transform.SetAsLastSibling();
            _hoverGo.SetActive(true);
            PositionHover();
        }

        /// <summary>
        /// 把浮窗贴到鼠标右下角，再夹进屏幕里。
        ///
        /// 为什么单独有这个函数（用户 m00803）：旧代码把"画布中心的局部坐标"直接当"左上角锚点坐标"用，
        /// 鼠标在下半屏时算出来的 y 是负数（相对顶边往下几百像素），浮窗整块被摆到屏幕外面去了
        /// —— 于是"有悬停日志、屏幕上啥也没有"。这里改成左下角锚点 + 显式夹紧，不会再跑到框外。
        /// </summary>
        /// <summary>
        /// 去掉 TMP 的 `<sprite=…>`：那是游戏字体里的图标，我们借来的字体没有，
        /// 留着只会显示成方框。词条名/解释都过一遍。
        /// </summary>
        private static string KillSpriteTags(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            while (true)
            {
                int i = s.IndexOf("<sprite=", StringComparison.Ordinal);
                if (i < 0) return s;
                int j = s.IndexOf('>', i);
                if (j < 0) return s.Substring(0, i);
                s = s.Substring(0, i) + s.Substring(j + 1);
            }
        }

        private static void PositionHover()
        {
            if (_hoverGo == null || _root == null) return;
            var rootRt = _root.transform as RectTransform;
            var rt = _hoverGo.GetComponent<RectTransform>();
            if (rootRt == null || rt == null || !_hoverGo.activeSelf) return;

            Vector2 local;
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    rootRt, (Vector2)Input.mousePosition, null, out local))
                return;

            float w = rt.sizeDelta.x;
            float h = rt.sizeDelta.y;
            float cw = rootRt.rect.width;
            float ch = rootRt.rect.height;

            // 画布根的轴心在中心 → 平移到"左下角为原点"，再用左下锚点摆。
            float x = local.x + cw * 0.5f + 20f;
            float y = local.y + ch * 0.5f - 20f;

            x = Mathf.Clamp(x, 4f, Mathf.Max(4f, cw - w - 4f));
            y = Mathf.Clamp(y, Mathf.Min(ch - 4f, h + 4f), Mathf.Max(h + 4f, ch - 4f));
            rt.anchoredPosition = new Vector2(x, y);
        }

        private static void HideHover()
        {
            if (_hoverGo != null) _hoverGo.SetActive(false);
        }

        /// <summary>点一条卡 → 弹次级界面，正中放这张卡的卡面图。</summary>
        private static void OpenCardPreview(string raw)
        {
            // 外面兜一层：预览里任何一步出错都不该把游戏打断，写日志就行。
            try
            {
                OpenCardPreviewCore(raw);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 卡面预览出错：" + e);
            }
        }

        private static void OpenCardPreviewCore(string raw)
        {
            HideHover();
            if (string.IsNullOrEmpty(raw)) return;

            // 每一步都单独包起来并记日志：任何一步出错都不该让整页白掉，
            // 之前就是某个小步骤抛了空引用，结果连卡面都没画出来（用户 m04827）。
            if (_previewGo == null)
            {
                _previewGo = new GameObject("CardPreview", typeof(RectTransform));
                var art0 = _previewGo.GetComponent<RectTransform>();
                // 挂到面板画布根上（不是详情卡片里）：挂卡片里会被卡片的尺寸/层级吃掉，真机上一直看不见。
                art0.SetParent(_root.transform, false);
                art0.anchorMin = Vector2.zero;
                art0.anchorMax = Vector2.one;
                art0.offsetMin = Vector2.zero;
                art0.offsetMax = Vector2.zero;

                var veil0 = CoopStyle.NewImage(_previewGo.transform, "Veil",
                                               Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero,
                                               new Color(0f, 0f, 0f, 0.86f), CoopStyle.RoundSprite());
                if (veil0 != null)
                {
                    veil0.rectTransform.offsetMin = Vector2.zero;
                    veil0.rectTransform.offsetMax = Vector2.zero;
                    // 用户 m02818：写着「点空白处关闭」，实际只有右上角那块能点。
                    // 原因是 Button 挂在 _previewGo 上而那个物体没有 Graphic，收不到射线。
                    // 遮罩这块本身铺满全屏，让它成为真正的点击面。
                    veil0.raycastTarget = true;
                    var veilBtn = veil0.gameObject.AddComponent<UnityEngine.UI.Button>();
                    veilBtn.targetGraphic = veil0;
                    veilBtn.transition = UnityEngine.UI.Selectable.Transition.None;
                    veilBtn.onClick.AddListener(delegate { CloseCardPreview(); });
                }
            }

            for (int i = _previewGo.transform.childCount - 1; i >= 0; i--)
            {
                var c = _previewGo.transform.GetChild(i);
                if (c != null && c.name != "Veil") UnityEngine.Object.Destroy(c.gameObject);
            }

            string name = raw;
            UnityEngine.Sprite sprite = null;
            try { name = TeammateCodex.Card(raw); }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 步骤 卡名 出错：" + e.Message); }
            try { sprite = TeammateCodex.CardArt(raw); }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 步骤 卡面图 出错：" + e.Message); }

            // ── 页面底板（用户 m00789：要像百科条目那样排，而不是飘在战斗画面上的一张牌） ──
            Transform page = _previewGo.transform;
            try
            {
                var board = CoopStyle.NewImage(_previewGo.transform, "Page",
                                               new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                               Vector2.zero, new Vector2(1120f, 700f),
                                               new Color(0.10f, 0.095f, 0.088f, 0.99f),
                                               CoopStyle.RoundSprite());
                if (board != null)
                {
                    // 页面空白处也算「空白」，点它关掉（子物体上的文字/图都是 raycastTarget=false，
                    // 点击会落到这块底板上）。
                    board.raycastTarget = true;
                    var boardBtn = board.gameObject.AddComponent<UnityEngine.UI.Button>();
                    boardBtn.targetGraphic = board;
                    boardBtn.transition = UnityEngine.UI.Selectable.Transition.None;
                    boardBtn.onClick.AddListener(delegate { CloseCardPreview(); });
                    page = board.transform;

                    // 图框：一句"美术图"的底，卡图按比例缩在里面。
                    var frame = CoopStyle.NewImage(page, "ArtFrame",
                                                   new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                                   new Vector2(-280f, 0f), new Vector2(376f, 520f),
                                                   new Color(0.17f, 0.16f, 0.145f, 1f),
                                                   CoopStyle.RoundSprite());
                    if (frame != null) frame.raycastTarget = false;
                }
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 步骤 底板 出错：" + e); }

            // 1) 卡面：整张卡（卡框 + 卡名 + 美术图 + 印在卡上的说明 + 词条标记）。
            //    用户 m01029「你觉得这两个效果一样吗」—— 之前只贴一张 `cardArt` 的图，
            //    跟图鉴里那张真卡根本不是一个东西。现在改成把真卡渲成一张贴图（见 TeammateCardView.Shot）。
            bool drewArt = false;
            try
            {
                // 借游戏主相机把「克隆出来的那张真卡」整张拍成贴图：
                // 卡框/卡名/美术/印在卡上的说明/词条标记全都在真卡身上（SetByCardInfo 刷好的），
                // 拍下来就是游戏里那张卡本身。逐层搬 sprite 那条路已经整段删掉——
                // 它只会把整张卡糊成一块橙色（真机 0.3.2 实测）。
                int layers = 0;
                {
                    var shot = TeammateCardView.Shot(raw, 512, 720);
                    if (shot != null)
                    {
                        // 按图片自己的长宽比放进 352x496 的框里（拍完已经裁掉透明边，不再有黑框）。
                        float bw = 352f, bh = 496f;
                        float ar = (float)shot.width / Mathf.Max(1, shot.height);
                        float pw = bh * ar;
                        if (pw > bw) { pw = bw; bh = bw / Mathf.Max(0.01f, ar); }
                        var pic = CoopStyle.NewRawImage(page, "CardShot",
                                                        new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                                        new Vector2(-280f, 0f), new Vector2(pw, bh),
                                                        Color.white);
                        if (pic != null)
                        {
                            pic.texture = shot;
                            drewArt = true;
                        }
                    }
                }

                // 拍不出来就直接贴美术图（见下面「退路一」），不再搬 sprite 层。

                // 退路一：整卡渲不出来就贴那张美术图（至少能看见画）。
                if (!drewArt && sprite != null)
                {
                    var art = CoopStyle.NewImage(page, "Art",
                                                 new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                                 new Vector2(-280f, 0f), new Vector2(352f, 496f),
                                                 Color.white, sprite);
                    if (art != null)
                    {
                        art.preserveAspect = true;
                        art.raycastTarget = false;
                        drewArt = true;
                    }
                }

                // 退路二：占位框。
                if (!drewArt)
                {
                    CoopStyle.NewImage(page, "Art",
                                       new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                       new Vector2(-280f, 0f), new Vector2(352f, 496f),
                                       new Color(0.14f, 0.13f, 0.12f, 1f),
                                       CoopStyle.RoundSprite());
                    var noArt = CoopStyle.NewText(page, "NoArt", "（这张卡没有卡面图）", 22f, PageTextSoft,
                                                  TextAlignmentOptions.Center,
                                                  new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                                  new Vector2(-280f, 0f), new Vector2(340f, 40f));
                    if (noArt != null) noArt.enableWordWrapping = true;
                }
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 卡面预览：相机拍=" + (drewArt && layers == 0)
                                                  + " 分层=" + layers + " 画出来了=" + drewArt);
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 步骤 卡面 出错：" + e); }

            // 2) 标题（右栏顶格）
            try
            {
                var title = CoopStyle.NewText(page, "Name", name, 44f, PageText,
                                              TextAlignmentOptions.Left,
                                              new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                              new Vector2(-60f, 250f), new Vector2(580f, 70f));
                if (title != null)
                {
                    title.rectTransform.pivot = new Vector2(0f, 0.5f);
                    title.enableWordWrapping = true;
                    title.raycastTarget = false;
                }

                // 分隔线：百科条目的标题下面那道线。
                var line = CoopStyle.NewImage(page, "Line",
                                              new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                              new Vector2(-60f, 196f), new Vector2(580f, 3f),
                                              new Color(1f, 1f, 1f, 0.20f));
                if (line != null)
                {
                    line.rectTransform.pivot = new Vector2(0f, 0.5f);
                    line.raycastTarget = false;
                }
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 步骤 卡名文字 出错：" + e); }

            // 3) 词条解释（用户 m00925：卡牌上的说明文字本来就印在卡图上，再抄一遍是多余的；
            //    真正要拉出来的是"耗竭""增幅 N"这类词条各自的解释）
            try
            {
                var kws = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>();
                try { kws = TeammateCardView.Keywords(raw); }
                catch (Exception e2) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 取卡牌词条失败：" + e2.Message); }

                var cap = CoopStyle.NewText(page, "KwCap", "词条", 22f, new Color(1f, 1f, 1f, 0.45f),
                                            TextAlignmentOptions.Left,
                                            new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                            new Vector2(-60f, 168f), new Vector2(580f, 30f));
                if (cap != null)
                {
                    cap.rectTransform.pivot = new Vector2(0f, 1f);
                    cap.raycastTarget = false;
                }

                // 一条一条往下叠：每条一块深褐色圆角小牌，跟游戏里悬停词条弹出来的那个一个意思。
                // 一行文字的块撑不起一整栏，所以块高由文字自己量（preferredHeight），量完再给底板定高。
                const float kwWidth = 580f;
                const float kwGap = 8f;
                float y = 134f;
                float bottom = -300f;   // 到这儿就不画了（Hint 在 -310）

                int drawn = 0;
                // 先让游戏自己画（用户 m02038：词条要原生那种牌子，不要我们自己拼的文本）。
                try
                {
                    drawn = TeammateCardView.BuildKeywordTips(page, raw, -60f, 134f, 580f, 8f, -300f);
                }
                catch (Exception e3) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 原生词条出错：" + e3.Message); }

                if (kws != null && drawn == 0)
                {
                    // 底图借原生 tooltip 的 frame（用户 m02266：边框纹路要跟原生一样，不要自绘圆角块）
                    UnityEngine.UI.Image.Type frameType = UnityEngine.UI.Image.Type.Sliced;
                    float framePpm = 1f;
                    UnityEngine.Sprite frameSpr = null;
                    try { frameSpr = TeammateCardView.TipFrameSprite(out frameType, out framePpm); } catch { }
                    if (frameSpr == null) frameSpr = NativeSkin.Panel;
                    System.Collections.Generic.List<UnityEngine.Sprite> kwIcons = null;
                    try { kwIcons = TeammateCardView.KeywordIcons(raw); } catch { }

                    for (int i = 0; i < kws.Count; i++)
                    {
                        if (y < bottom) break;

                        string kn = KillSpriteTags(kws[i].Key);
                        string kd = KillSpriteTags(kws[i].Value);
                        if (string.IsNullOrEmpty(kn)) continue;

                        // 底色先摆（后摆的才在上面，所以底板必须比文字早建）
                        var box = CoopStyle.NewImage(page, "Kw" + i + "_bg",
                                                     new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                                     new Vector2(-60f, y), new Vector2(kwWidth, 40f),
                                                     Color.white, frameSpr != null ? frameSpr : CoopStyle.RoundSprite());
                        if (box == null) break;
                        box.rectTransform.pivot = new Vector2(0f, 1f);
                        box.raycastTarget = false;
                        if (frameSpr != null)
                        {
                            box.type = frameType;
                            if (framePpm > 0f) box.pixelsPerUnitMultiplier = framePpm;
                        }

                        // 词条小图标（原生牌子左上角那个）
                        UnityEngine.Sprite kicon = null;
                        if (kwIcons != null && i < kwIcons.Count) kicon = kwIcons[i];
                        if (kicon != null)
                        {
                            var ic = CoopStyle.NewImage(box.rectTransform, "Kw" + i + "_icon",
                                                        new Vector2(0f, 1f), new Vector2(0f, 1f),
                                                        new Vector2(14f, -12f), new Vector2(28f, 28f),
                                                        Color.white, kicon);
                            if (ic != null)
                            {
                                ic.rectTransform.pivot = new Vector2(0f, 1f);
                                ic.preserveAspect = true;
                                ic.raycastTarget = false;
                            }
                        }

                        string body = string.IsNullOrEmpty(kd)
                            ? "<color=#E6C27A><b>" + kn + "</b></color>"
                            : "<color=#E6C27A><b>" + kn + "</b></color>\n" + kd;

                        float padL = kicon != null ? 50f : 16f;
                        var txt = CoopStyle.NewText(box.rectTransform, "Kw" + i, body, 22f, PageTextSoft,
                                                    TextAlignmentOptions.TopLeft,
                                                    new Vector2(0f, 0f), new Vector2(1f, 1f),
                                                    new Vector2(padL, -12f), new Vector2(-16f, -10f));
                        if (txt == null) break;
                        txt.enableWordWrapping = true;
                        txt.raycastTarget = false;
                        txt.ForceMeshUpdate();

                        float h = txt.preferredHeight + 26f;
                        if (h < 56f) h = 56f;
                        if (y - h < bottom) h = y - bottom;      // 放不下就截到栏底

                        box.rectTransform.sizeDelta = new Vector2(kwWidth, h);
                        txt.rectTransform.sizeDelta = new Vector2(-(padL + 16f), -(h - 22f));

                        y -= h + kwGap;
                        drawn++;
                    }
                }

                if (drawn == 0)
                {
                    var none = CoopStyle.NewText(page, "Keywords", "（这张卡没有需要另外解释的词条）",
                                                 22f, PageTextSoft, TextAlignmentOptions.TopLeft,
                                                 new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                                 new Vector2(-60f, 134f), new Vector2(kwWidth, 40f));
                    if (none != null)
                    {
                        none.rectTransform.pivot = new Vector2(0f, 1f);
                        none.raycastTarget = false;
                    }
                }
                else
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 词条块：画了 " + drawn + " 块");
                }

                var hint = CoopStyle.NewText(page, "Hint", "点空白处关闭", 19f, PageTextSoft,
                                             TextAlignmentOptions.Left,
                                             new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                             new Vector2(-60f, -310f), new Vector2(580f, 34f));
                if (hint != null)
                {
                    hint.rectTransform.pivot = new Vector2(0f, 0f);
                    hint.raycastTarget = false;
                }
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 步骤 词条 出错：" + e); }

            // 4) 关闭按钮 + 点空白关闭
            try
            {
                CoopStyleEx.NewHanddrawnCloseButton(page, "Close",
                                                    new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                                    new Vector2(500f, 292f), 52f,
                                                    delegate { CloseCardPreview(); });

                // 底板那个"点空白关闭"的 Button **只挂一次**。
                // 旧写法每次打开都先 Destroy 再 AddComponent：Destroy 要等到帧末才真销毁，
                // 同一帧里再 AddComponent 拿到的是 null，接下去 `any.targetGraphic = null`
                // 就是真机日志里那条「步骤 关闭按钮 出错：NullReferenceException」。
                if (_previewBlankBtn == null)
                    _previewBlankBtn = _previewGo.gameObject.GetComponent<UnityEngine.UI.Button>();
                if (_previewBlankBtn == null)
                    _previewBlankBtn = _previewGo.gameObject.AddComponent<UnityEngine.UI.Button>();
                if (_previewBlankBtn != null)
                {
                    _previewBlankBtn.targetGraphic = null;
                    _previewBlankBtn.transition = UnityEngine.UI.Selectable.Transition.None;
                    _previewBlankBtn.onClick.RemoveAllListeners();
                    _previewBlankBtn.onClick.AddListener(delegate { CloseCardPreview(); });
                }
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 步骤 关闭按钮 出错：" + e); }

            _previewGo.transform.SetAsLastSibling();
            _previewGo.SetActive(true);
            DumpCardPreview(raw);
        }

        /// <summary>
        /// 卡面预览建完之后，把每个子物体的真实状态打进日志。
        /// 用户报的是"建了但看不见"：只能靠这些数字定位（激活/层级激活/alpha/颜色/贴图/屏幕角落），不许靠猜。
        /// </summary>
        private static void DumpCardPreview(string raw)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("[Coop][队友] 卡面预览诊断 ").Append(raw);
                if (_root != null)
                {
                    var cv = _root.GetComponent<Canvas>();
                    var rrt = _root.GetComponent<RectTransform>();
                    if (cv != null) sb.Append(" 画布=").Append(cv.renderMode.ToString()).Append(" 层=").Append(cv.sortingOrder);
                    else sb.Append(" 画布=无Canvas");
                    if (rrt != null)
                    {
                        sb.Append(" 画布尺寸=").Append(rrt.rect.width.ToString("F0")).Append("x").Append(rrt.rect.height.ToString("F0"));
                    }
                    sb.Append(" 根激活=").Append(_root.activeInHierarchy);
                }
                if (_previewGo == null)
                {
                    DiceCoopPlugin.Log?.LogInfo(sb.Append(" 预览体=null").ToString());
                    return;
                }
                var prt = _previewGo.GetComponent<RectTransform>();
                if (prt != null)
                {
                    var cs = new Vector3[4];
                    prt.GetWorldCorners(cs);
                    sb.Append(" 预览=").Append(prt.rect.width.ToString("F0")).Append("x").Append(prt.rect.height.ToString("F0"))
                      .Append(" 世界角=").Append(cs[0].x.ToString("F0")).Append(",").Append(cs[0].y.ToString("F0"))
                      .Append("->").Append(cs[2].x.ToString("F0")).Append(",").Append(cs[2].y.ToString("F0"));
                }
                int n = _previewGo.transform.childCount;
                sb.Append(" 子物体=").Append(n);
                for (int i = 0; i < n; i++)
                {
                    var ch = _previewGo.transform.GetChild(i);
                    if (ch == null) { sb.Append(" | ").Append(i).Append(":null"); continue; }
                    sb.Append(" | ").Append(i).Append(":").Append(ch.name)
                      .Append(" 自身激活=").Append(ch.gameObject.activeSelf)
                      .Append(" 层级激活=").Append(ch.gameObject.activeInHierarchy)
                      .Append(" 层=").Append(ch.GetSiblingIndex());
                    var crt = ch as RectTransform;
                    if (crt != null)
                    {
                        sb.Append(" 尺寸=").Append(crt.rect.width.ToString("F0")).Append("x").Append(crt.rect.height.ToString("F0"))
                          .Append(" 锚=").Append(crt.anchorMin.x.ToString("F2")).Append(",").Append(crt.anchorMin.y.ToString("F2"))
                          .Append("/").Append(crt.anchorMax.x.ToString("F2")).Append(",").Append(crt.anchorMax.y.ToString("F2"))
                          .Append(" 位置=").Append(crt.anchoredPosition.x.ToString("F0")).Append(",").Append(crt.anchoredPosition.y.ToString("F0"))
                          .Append(" 缩放=").Append(crt.localScale.x.ToString("F2"));
                    }
                    var cg2 = ch.GetComponent<CanvasGroup>();
                    if (cg2 != null) sb.Append(" 透明度组=").Append(cg2.alpha.ToString("F2"));
                    var img = ch.GetComponent<Image>();
                    if (img != null)
                    {
                        sb.Append(" 图[启用=").Append(img.enabled)
                          .Append(" 颜色=#").Append(UnityEngine.ColorUtility.ToHtmlStringRGBA(img.color))
                          .Append(" 类型=").Append(img.type.ToString())
                          .Append(" 材质=").Append(img.material != null ? img.material.name : "无");
                        if (img.sprite == null) sb.Append(" 贴图=无");
                        else
                        {
                            var tex = img.sprite.texture;
                            sb.Append(" 贴图=").Append(img.sprite.name).Append("(")
                              .Append(tex != null ? tex.width.ToString() + "x" + tex.height.ToString() : "无贴图").Append(")");
                        }
                        sb.Append("]");
                    }
                    var tmpTxt = ch.GetComponent<TextMeshProUGUI>();
                    if (tmpTxt != null)
                    {
                        string tt = tmpTxt.text == null ? "null" : tmpTxt.text.Replace("\n", " ");
                        if (tt.Length > 24) tt = tt.Substring(0, 24) + "...";
                        sb.Append(" 字[启用=").Append(tmpTxt.enabled)
                          .Append(" 长度=").Append(tmpTxt.text != null ? tmpTxt.text.Length : 0)
                          .Append(" 颜色=#").Append(UnityEngine.ColorUtility.ToHtmlStringRGBA(tmpTxt.color))
                          .Append(" 文本=").Append(tt).Append("]");
                    }
                }
                DiceCoopPlugin.Log?.LogInfo(sb.ToString());
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 卡面预览诊断出错：" + e.Message); }
        }

        private static void CloseCardPreview()
        {
            if (_previewGo != null) _previewGo.SetActive(false);
        }

        /// <summary>鼠标移上去 → 提示行显示名字和介绍（自己实现，免得依赖别的类的私有嵌套类型）。</summary>
        private class TipHover : UnityEngine.MonoBehaviour,
                                 UnityEngine.EventSystems.IPointerEnterHandler,
                                 UnityEngine.EventSystems.IPointerExitHandler
        {
            internal string Name;
            internal string Desc;
            internal string Raw;
            internal bool ClickToShow;

            public void OnPointerEnter(UnityEngine.EventSystems.PointerEventData eventData)
            {
                if (ClickToShow) return;          // 卡牌要"点了才看"，遗物是悬停就看
                ShowHover(Name, Desc);
            }

            public void OnPointerExit(UnityEngine.EventSystems.PointerEventData eventData)
            {
                HideHover();
            }

            // 遗物浮窗改成由这一格自己判断鼠标是否在里面：
            // 外层 TeammatePointer 的候选扫描（按类型名/直接子物体/手工矩形）任何一环出问题，
            // 都会让 pointerEnter 永远收不到；自己判命中就把那条链路彻底绕开。
            private bool _selfIn;
            private Vector3 _lastMouse;
            private void Update()
            {
                if (ClickToShow) return;                       // 卡牌保持点击才看大图
                var rt = transform as RectTransform;
                if (rt == null) return;
                Vector3 m = Input.mousePosition;
                bool inNow = RectTransformUtility.RectangleContainsScreenPoint(rt, (Vector2)m, null);
                if (inNow == _selfIn)
                {
                    // 已经在里面：只让浮窗跟着鼠标走，不重刷文本（重刷会把长说明闪一下）。
                    if (inNow && m != _lastMouse) { _lastMouse = m; PositionHover(); }
                    return;
                }
                _selfIn = inNow;
                _lastMouse = m;
                if (inNow) ShowHover(Name, Desc);
                else HideHover();
            }
        }

        private static string RelicText(string names)
        {
            if (string.IsNullOrEmpty(names)) return "—";
            var parts = names.Split('\u001F');
            if (parts.Length == 0) return "—";

            const int Max = 60;
            int n = System.Math.Min(parts.Length, Max);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append('、');
                sb.Append(TeammateCodex.Relic(parts[i]));
            }
            if (parts.Length > Max) sb.Append("…（还有 ").Append(parts.Length - Max).Append(" 个）");
            return sb.ToString();
        }

        /// <summary>
        /// 他的卡组内容（`PlayerStateAction.DeckNames`，`\u001F` 分隔）→ 一行"名字、名字…"。
        ///
        /// 为什么不用新报文：卡组名字**本来就在**队友状态里（`PlayerStateSync.Capture` 拼的
        /// `DeckNames`），以前只是面板没显示。遗物没这个待遇，所以遗物才要单独问。
        /// 上限 80 张：再多也不是"看卡组"，是一堵墙。
        /// </summary>
        private static string DeckText(string names)
        {
            if (string.IsNullOrEmpty(names)) return "";
            var parts = names.Split('\u001F');
            if (parts.Length == 0) return "";

            const int Max = 80;
            int n = System.Math.Min(parts.Length, Max);
            var sb = new System.Text.StringBuilder();
            sb.Append(parts.Length).Append(" 张 —— ");
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append('、');
                sb.Append(TeammateCodex.Card(parts[i]));
            }
            if (parts.Length > Max) sb.Append("…（还有 ").Append(parts.Length - Max).Append(" 张）");
            return sb.ToString();
        }

        /// <summary>
        /// `PlayerStateAction.Where` → 人话：0 = 交界地 / 1 = 在路上 / 2 = 战斗中。
        ///
        /// 为什么要这么绕：`Where` 的默认值就是 0，和"真的在交界地"分不开
        /// （旧对端根本不上报这个字段，收到的永远是 0）。所以先把 1/2 当真，
        /// 剩下的 0 再拿两个**铁证**交叉一遍：有战役进度、或站在某个节点上、或正在打
        /// —— 只要中一条，就一定不在交界地，不能显示「在交界地」。
        /// `InBattle` 只在 `Where` 说不清的时候当退路（用户 m00145 的要求）。
        /// </summary>
        private static string WhereText(PlayerStateAction s)
        {
            if (s == null) return "等数据…";
            if (s.Down == 1) return "倒下了";
            if (s.Where == 2) return "战斗中";
            if (s.Where == 1) return "在路上";

            // 走到这里 = Where 是 0（交界地）或者压根没上报（默认 0）。
            if (s.InBattle == 1) return "战斗中";
            if (s.Floor > 0 || s.NodeIndex >= 0) return "在路上";
            return "在交界地";
        }

        /// <summary>
        /// 队友是否“已倒下”。注意：PlayerStateAction 的默认值是 Hp=0/MaxHp=0/Where=0，
        /// 联机房间/主菜单阶段双方都还没进局，不能拿 Hp&lt;=0 直接判死（会显示“已倒下”）。
        /// 只有对方明确报 Down，或已进局且血量真的为 0，才算倒下。
        /// </summary>
        private static bool IsDownState(PlayerStateAction s)
        {
            if (s == null) return false;
            if (s.Down > 0) return true;
            bool inRun = s.Where > 0 || s.InBattle > 0 || s.Floor > 0 || s.NodeIndex >= 0;
            return inRun && s.MaxHp > 0 && s.Hp <= 0;
        }

        // ───────────────────── 三色 → 职业名（照搬游戏自己的做法） ─────────────────────

        // 证据（离线 IL，build\acs.dll）：
        //   · SmallGames.WorldBetween.ClassIntroCard::SetByKey(StartColorESDecks) 里
        //       classNameText.text = LocalizationSettings.StringDatabase.GetLocalizedString("Encyclopedia", classKey)
        //     → 职业名 = 本地化表 "Encyclopedia" 的 classKey 条目。
        //   · SmallGames.WorldBetween.SubSmallGameChooseColor::GetStartDeckByColorE(ColorE[]) 里
        //       CareerManager.Instance.GetCareerInformationForInitialize().allStartDeck
        //           .Find(x => DitwUtil.CheckTwoArraySame(x.colorEs, pickedArray))
        //     → 三色组合（顺序无关的集合比较）→ StartColorESDecks → 它的 classKey。
        // 所以这里老老实实走同一条链，**不硬编码任何中文表**。

        private const string EncyclopediaTable = "Encyclopedia";

        private const BindingFlags AnyFlag =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        /// <summary>颜色组合签名 → 职业名（只缓存命中的；游戏数据/本地化是只读的）。</summary>
        private static readonly Dictionary<string, string> CareerNameCache = new Dictionary<string, string>();

        /// <summary>签名 → 下次允许重试的时间。开局瞬间牌组表/本地化可能还没就绪，别一失败就永久放弃。</summary>
        private static readonly Dictionary<string, float> CareerMissUntil = new Dictionary<string, float>();

        private static Type _careerManagerType;
        private static Type _locSettingsType;
        private static Type _tableRefType;
        private static Type _entryRefType;
        private static MethodInfo _getLocalizedString;
        private static MethodInfo _tableRefFromString;
        private static MethodInfo _entryRefFromString;

        /// <summary>一次性把需要的反射成员都认出来（找不到就保持 null，下次再试）。</summary>
        private static void ResolveCareer()
        {
            try
            {
                if (_careerManagerType == null)
                {
                    var asm = StaticReferences.GameAssembly();
                    if (asm != null) _careerManagerType = asm.GetType("Career.CareerManager");
                }

                if (_locSettingsType == null)
                    _locSettingsType = FindTypeByName("UnityEngine.Localization.Settings.LocalizationSettings");
                if (_locSettingsType != null && _tableRefType == null)
                    _tableRefType = FindTypeByName("UnityEngine.Localization.Tables.TableReference");
                if (_locSettingsType != null && _entryRefType == null)
                    _entryRefType = FindTypeByName("UnityEngine.Localization.Tables.TableEntryReference");

                if (_tableRefType != null && _tableRefFromString == null)
                    _tableRefFromString = _tableRefType.GetMethod("op_Implicit", AnyFlag, null,
                                                                   new[] { typeof(string) }, null);
                if (_entryRefType != null && _entryRefFromString == null)
                    _entryRefFromString = _entryRefType.GetMethod("op_Implicit", AnyFlag, null,
                                                                   new[] { typeof(string) }, null);

                if (_getLocalizedString == null && _locSettingsType != null
                    && _tableRefType != null && _entryRefType != null)
                {
                    var dbProp = _locSettingsType.GetProperty("StringDatabase", AnyFlag);
                    if (dbProp != null)
                        _getLocalizedString = PickGetLocalizedString(dbProp.PropertyType,
                                                                     _tableRefType, _entryRefType);
                }
            }
            catch { }
        }

        /// <summary>从已加载的所有程序集里按全名找类型（本地化在 Unity.Localization 程序集，不在 Assembly-CSharp）。</summary>
        private static Type FindTypeByName(string fullName)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = null;
                    try { t = asm.GetType(fullName, false); } catch { }
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        /// <summary>在 LocalizedStringDatabase 上挑一个"表名 + 条目名 + 一堆可选参数"的重载。</summary>
        private static MethodInfo PickGetLocalizedString(Type dbType, Type tableRef, Type entryRef)
        {
            try
            {
                MethodInfo best = null;
                int bestParams = int.MaxValue;
                foreach (var m in dbType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != "GetLocalizedString") continue;
                    if (m.ReturnType != typeof(string)) continue;
                    var ps = m.GetParameters();
                    if (ps.Length < 2) continue;
                    bool ok0 = ps[0].ParameterType == tableRef || ps[0].ParameterType == typeof(string);
                    bool ok1 = ps[1].ParameterType == entryRef || ps[1].ParameterType == typeof(string);
                    if (!ok0 || !ok1) continue;
                    if (ps.Length < bestParams) { bestParams = ps.Length; best = m; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>查表拿职业名。失败（表没加载 / 没这个条目 / 没接口）返回 null。</summary>
        internal static string LocalizeByKey(string table, string key)
        {
            try
            {
                if (string.IsNullOrEmpty(table) || string.IsNullOrEmpty(key)) return null;
                if (_locSettingsType == null || _getLocalizedString == null) ResolveCareer();
                if (_locSettingsType == null || _getLocalizedString == null) return null;

                var dbProp = _locSettingsType.GetProperty("StringDatabase",
                                                          BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (dbProp == null) return null;
                object db = dbProp.GetValue(null, null);
                if (db == null) return null;

                var ps = _getLocalizedString.GetParameters();
                var args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    var pt = ps[i].ParameterType;
                    if (i == 0) args[i] = MakeRef(pt, table, _tableRefFromString);
                    else if (i == 1) args[i] = MakeRef(pt, key, _entryRefFromString);
                    else if (pt.IsArray) args[i] = Array.CreateInstance(pt.GetElementType(), 0);
                    else if (!pt.IsValueType) args[i] = null;
                    else args[i] = Activator.CreateInstance(pt);
                }

                string name = _getLocalizedString.Invoke(db, args) as string;
                if (string.IsNullOrEmpty(name)) return null;
                // 本地化缺条目时 Unity 会回一句 "No translation found for ..." —— 那不算拿到名字
                if (name.StartsWith("No translation found", StringComparison.OrdinalIgnoreCase)) return null;
                return name;
            }
            catch { return null; }
        }

        private static object MakeRef(Type paramType, string value, MethodInfo fromString)
        {
            if (paramType == typeof(string)) return value;
            if (fromString != null && paramType == fromString.ReturnType) return fromString.Invoke(null, new object[] { value });
            return null;
        }

        /// <summary>按字段名读一个反射字段（public/private 都认）。
        /// 传 <see cref="Type"/> 表示"读这个类上的静态字段"，传对象表示读它的实例字段。</summary>
        private static object ReadField(object obj, string name)
        {
            try
            {
                if (obj == null || string.IsNullOrEmpty(name)) return null;
                var owner = obj as Type;
                var f = owner != null ? owner.GetField(name, AnyFlag) : obj.GetType().GetField(name, AnyFlag);
                if (f == null) return null;
                return f.IsStatic ? f.GetValue(null) : f.GetValue(obj);
            }
            catch { return null; }
        }

        /// <summary>三色组合 → 职业名。走不通就返回 null（调用方退回颜色编号）。</summary>
        private static string CareerNameOf(int[] colors)
        {
            if (colors == null || colors.Length == 0) return null;

            string sig = ColorSignature(colors);
            string cached;
            if (CareerNameCache.TryGetValue(sig, out cached)) return cached;
            float until;
            if (CareerMissUntil.TryGetValue(sig, out until) && CoopClock.Seconds < until) return null;

            string name = null;
            try
            {
                ResolveCareer();
                if (_careerManagerType != null)
                {
                    object mgr = ReadField(_careerManagerType, "Instance");
                    if (mgr == null)
                    {
                        var p = _careerManagerType.GetProperty("Instance", AnyFlag);
                        if (p != null) mgr = p.GetValue(null, null);
                    }

                    if (mgr != null)
                    {
                        // CareerManager.careerInformationForGameInitialize（场景里序列化好的数据）
                        object info = ReadField(mgr, "careerInformationForGameInitialize");
                        var decks = info == null ? null : ReadField(info, "allStartDeck") as IEnumerable;
                        if (decks != null)
                        {
                            foreach (var deck in decks)
                            {
                                if (deck == null) continue;
                                if (!SameColorSet(deck, colors)) continue;
                                string classKey = ReadField(deck, "classKey") as string;
                                if (string.IsNullOrEmpty(classKey)) break;
                                name = LocalizeByKey(EncyclopediaTable, classKey);
                                if (string.IsNullOrEmpty(name))
                                    DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 三色 " + sig +
                                                                " → classKey " + classKey + "，但本地化没给出名字");
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 认职业名失败：" + ex.Message);
                name = null;
            }

            if (!string.IsNullOrEmpty(name))
            {
                CareerNameCache[sig] = name;
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 三色 " + sig + " → 职业 " + name);
                return name;
            }

            // 没认出来：3 秒后再试（开局那会儿牌组表 / 本地化可能还没加载完）
            CareerMissUntil[sig] = (float)CoopClock.Seconds + 3f;
            return null;
        }

        /// <summary>`3·水·火` 用的签名（颜色下标，顺序敏感 —— 只用来做缓存键）。</summary>
        private static string ColorSignature(int[] colors)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < colors.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(colors[i]);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 等价于游戏的 `Utilities.DitwUtil.CheckTwoArraySame`：
        /// **长度相等 + 每个元素在对方里都找得到** —— 顺序无关，所以三个槽怎么排都行。
        /// 空槽（-1）不参与匹配。
        /// </summary>
        private static bool SameColorSet(object deck, int[] colors)
        {
            try
            {
                var arr = ReadField(deck, "colorEs") as Array;
                if (arr == null || arr.Length != colors.Length) return false;

                var mine = new List<int>(arr.Length);
                foreach (var v in arr) mine.Add(Convert.ToInt32(v));

                for (int i = 0; i < colors.Length; i++)
                {
                    if (colors[i] < 0) return false;          // 有空槽 = 还没选完
                    if (!mine.Contains(colors[i])) return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 三色 → 显示用的职业名（`野蛮人` / `工匠` / `大聪明` …）。
        /// 拿不到就退回老格式 `3·水·火`，**永远不抛异常**。
        /// </summary>
        private static string CareerNames(int[] colors)
        {
            if (colors == null || colors.Length == 0) return "";
            try
            {
                string real = CareerNameOf(colors);
                if (!string.IsNullOrEmpty(real)) return real;
            }
            catch { }

            // 退路：颜色下标（原来的显示方式，什么都不猜）
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < colors.Length; i++)
            {
                if (i > 0) sb.Append('·');
                switch (colors[i])
                {
                    case 0: sb.Append("水"); break;
                    case 1: sb.Append("火"); break;
                    case 2: sb.Append("心"); break;
                    default: sb.Append(colors[i]); break;
                }
            }
            return sb.ToString();
        }

        /// <summary>给第二层页面（牌组/遗物清单）挂靠用的画布根。</summary>
        internal static Transform Root
        {
            get { return _root == null ? null : _root.transform; }
        }

        /// <summary>这一页正在看的牌组（`\u001F` 分隔的内部名），没数据时 null。</summary>
        internal static string DeckNamesOf(int seat)
        {
            return _deckNames;
        }

        /// <summary>这一页正在看的遗物（`\u001F` 分隔的内部名），没数据时 null。</summary>
        internal static string RelicNamesOf(int seat)
        {
            return _relicNames;
        }

        internal static void Destroy()
        {
            // 换场景时把详情页的引用全部放掉：留着它们会让下一次 `EnsureResNumbers`
            // 以为"数字已经造好了"而跳过挂接，结果是打开详情页却改不动数字。
            TeammateNumber.Unbind();
            TeammateBook.Destroy();
            _detailVeil = null;
            _detailGo = null;
            _detailTitle = null;
            _detailBody = null;
            _detailLinkPill = null;
            _detailLinkIcon = null;
            _detailLinkText = null;
            _detailWherePill = null;
            _detailWhereText = null;
            _energyCapText = null;
            _bookRelicBtn = null;
            _bookRelicBtnLabel = null;
            _bookDeckBtn = null;
            _bookDeckBtnLabel = null;
            _inlineGo = null;
            _inlineTip = null;
            _inlineStamp = null;
            _cardPage = 0;
            _hoverGo = null;
            _hoverText = null;
            _previewGo = null;
            _previewBlankBtn = null;
            _detailOpen = false;
            _detailSeat = -1;
            _resSeat = -1;
            _resMax = null;
            _resMaxRn = null;
            for (int i = 0; i < _resLabel.Length; i++) _resLabel[i] = null;
            for (int i = 0; i < _resRn.Length; i++) _resRn[i] = null;
            for (int i = 0; i < _resValue.Length; i++) _resValue[i] = null;

            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
            _collapseTxt = null;
            _collapsed = false;
            Rows.Clear();
            _built = false;
        }
    }
}
