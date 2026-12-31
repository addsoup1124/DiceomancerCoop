using System;
using System.Reflection;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 在主菜单里加一项「联机游戏」。
    ///
    /// 做法（按用户 m07558 的要求，最简单的路子）：
    ///   1. **照原样克隆**一个原生菜单项 —— 组件、子物体、字体、描边、金色菱形、悬停动画全都在里面；
    ///   2. 只把文字改成「联机游戏」；
    ///   3. **把调用路径导开** —— 点击不走它原来的回调，改走我们的（`MenuClickRedirect`）。
    ///
    /// 为什么点击要在 `MainMenuButton.OnClick` 上拦，而不是改 `onClick` 上的监听列表：
    /// `MainMenu` 会遍历自己那一列按钮、按索引重新绑 `onClick`，克隆体在同一个父节点里
    /// 被当成"第 N 项"，我们清掉的监听过一会儿就被它加回来了（点「联机游戏」会弹出
    /// 「确定要放弃当前游戏，从序章开始吗？」的调用栈就是这么抓到的）。
    /// 在 `OnClick()` 入口按物体名短路最稳，也不影响悬停/"选中"那一整套原生表现。
    /// </summary>
    internal static class MainMenuCoopEntry
    {
        internal const string Label = "联机游戏";
        internal const string CloneName = "CoopLobbyButton";

        private static bool _failed;
        private static Type _menuType;
        private static Type _btnType;
        private static FieldInfo _textField;

        private static GameObject _clone;
        private static Component _cloneComp;
        private static TMP_Text _cloneText;

        /// <summary>原生「从序章开始」那一项的文字（本地化表没就绪时显示的是英文占位符）。</summary>
        private static TMP_Text _prologueText;
        private static FieldInfo _isSelectedField;
        private static MethodInfo _selectMethod;
        private static MethodInfo _deselectMethod;
        private static bool _hovered;
        private static float _nextSelectAt;
        private static float _nextTry;
        private static float _nextReconcile;
        private static float _nextDebug;
        private static bool _checkedOnce;
        private static bool _seenMenu;     // 第一次在主菜单里跑到 Tick（证明每帧监视活着）
        private static bool _tickLogged;   // 第一次跑 Tick 时打过一行"我还活着"（取证用）
        private static bool _dumped;       // 找不到可克隆项时只 dump 一次主菜单层级
        private static readonly bool _debug =
            Environment.GetEnvironmentVariable("DICE_COOP_MENU") == "1";

        /// <summary>`OnClick()` 里用来判定"这一下是我们那一项"。</summary>
        internal static GameObject CloneObject => _clone;

        /// <summary>
        /// 主菜单是不是已经出来了（我们的「联机游戏」按钮挂上去了就算）。
        /// 自动进房要用它当"可以动界面"的判据 —— 主菜单还没出来时推房间界面等于白推。
        /// </summary>
        internal static bool MenuReady => _clone != null;

        /// <summary>克隆体上那行字（用来判断"指针是不是压在联机游戏上"）。</summary>
        internal static Transform CloneLabelTransform
        {
            get
            {
                if (_cloneText == null && _clone != null) _cloneText = FindText(_clone);
                return _cloneText != null ? _cloneText.transform : null;
            }
        }

        internal static void Resolve()
        {
            try
            {
                _menuType = FindType("MainMenu");
                _btnType = FindType("UI.Buttons.MainMenuButton");
                _textField = _btnType?.GetField("text",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (_menuType == null || _btnType == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] 找不到 MainMenu / MainMenuButton，主菜单入口关掉");
                }
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] 初始化失败：" + e.Message);
            }
        }

        internal static void Tick()
        {
            if (_menuType == null && !_failed) Resolve();   // 没人调 Resolve()，自己补上
            if (_failed) return;

            bool onMenu = false;
            int menuCount = -1;
            try
            {
                var found = UnityEngine.Object.FindObjectsOfType(_menuType);
                menuCount = found == null ? 0 : found.Length;
                onMenu = menuCount > 0;
            }
            catch { }

            // 只打一次：证明每帧监视活着，并把当时的场景名和 MainMenu 实例数记下来。
            // 朋友那台一条 [Coop][菜单] 都没有，靠这一行才能分清是"没跑到主菜单"还是"类型对不上"。
            if (!_tickLogged)
            {
                _tickLogged = true;
                string scene = "?";
                try { scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name; } catch { }
                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 主菜单监视第一次跑：场景=" + scene +
                    " MainMenu 类型=" + (_menuType == null ? "没找到" : _menuType.FullName) +
                    " 场上实例=" + menuCount);
            }

            if (!onMenu)
            {
                // 离开主菜单（进了一局 / 准备房间）时把克隆体收进停靠场，不销毁：
                // 回来时直接挂回去（用户 m02241：不要每次当场克隆）。
                if (_clone != null && !UiRecycle.IsParked(_clone)) UiRecycle.Park(_clone);
                _checkedOnce = false;
                return;
            }

            if (!_seenMenu)
            {
                _seenMenu = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 检测到主菜单（菜单项监视在跑）→ 准备克隆「" + Label + "」");
            }

            if (_clone != null)
            {
                // 上次收起来了 → 挂回主菜单这一列（不重建）
                if (UiRecycle.IsParked(_clone))
                {
                    try { Build(); } catch (Exception e)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] 挂回菜单项失败：" + e.Message);
                        return;
                    }
                }

                EnsureLabel();
                PollHover();
                SyncSelection();

                // 联机界面是全屏的，开着的时候把这一项藏起来，免得透在下面
                if (_clone.activeSelf == LobbyUI.Visible) _clone.SetActive(!LobbyUI.Visible);

                if (_debug && CoopClock.Seconds >= _nextDebug)
                {
                    _nextDebug = (float)CoopClock.Seconds + 1f;
                    DebugState();
                }

                if (CoopClock.Seconds >= _nextReconcile)
                {
                    _nextReconcile = (float)CoopClock.Seconds + 0.5f;
                    Reconcile();
                }
                return;
            }

            if (CoopClock.Seconds < _nextTry) return;
            _nextTry = (float)CoopClock.Seconds + 1f;

            try { Build(); }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] 加菜单项失败：" + e.Message);
            }
        }

        /// <summary>
        /// 把「联机游戏」放进主菜单这一列。
        /// 第一次是克隆原生项（`Instantiate`）；之后离开主菜单只是收进停靠场，
        /// 回来时这一支只做 `SetParent` + `SetSiblingIndex`（不克隆、不重建）。
        /// </summary>
        private static void Build()
        {
            var template = FindTemplate();
            if (template == null)
            {
                // 以前这里是静默 return：玩家看不到「联机游戏」，日志里也一个字都没有，
                // 只能靠猜。现在把"有几个 MainMenuButton、主菜单长什么样"直接打进日志。
                if (!_dumped)
                {
                    _dumped = true;
                    var m = UnityEngine.Object.FindObjectOfType(_menuType) as Component;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] ✘ 主菜单里找不到可克隆的菜单项（MainMenuButton 数="
                        + CountButtons(m) + "）—— 下面把主菜单层级打出来");
                    DumpMenu(m);
                }
                return;
            }

            var parent = template.transform.parent;
            bool created = false;

            if (_clone == null)
            {
                var go = UnityEngine.Object.Instantiate(template.gameObject, parent);
                go.name = CloneName;
                _clone = go;
                _cloneComp = go.GetComponent(_btnType);
                created = true;

                var text = FindText(go);
                if (text != null) text.text = Label;
                _cloneText = text;
            }

            // 位置固定：**插在「从序章开始」前面**。
            // 想要的样子（用户 m02375 指定）：继续 / 开启新一局 / 联机游戏 / 从序章开始 / 设置 / 退出。
            // 注意 `Instantiate` 已经把克隆挂进 parent 了，所以这里的 `parent.childCount`
            // 是"原有几项 + 1"，不能拿它推位置（上一版就是这么错到最后一行的）。
            int anchor = SlotBefore(parent, "从序章");
            if (anchor < 0) anchor = SlotBefore(parent, "设置");
            if (anchor < 0) anchor = parent.childCount - 1;
            if (anchor < 0) anchor = 0;
            UiRecycle.Attach(_clone, parent, anchor);

            var prt = parent as RectTransform;
            if (prt != null) LayoutRebuilder.ForceRebuildLayoutImmediate(prt);

            if (created)
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 插在第 " + anchor + " 位（从 0 数，共 " + parent.childCount + " 项）");
                DumpRects(parent);
                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 已在主菜单加入「" + Label + "」（克隆原生项，点击由 OnClick 短路转到联机房间）");
            }
            else
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 「" + Label + "」挂回主菜单（同一份，未重建）");
            }

            _checkedOnce = true;
        }

        /// <summary>
        /// 名字含 <paramref name="needle"/> 的那一项在第几个兄弟位；找不到返回 -1。
        /// 克隆自己不算（它此刻已经在 parent 里了）。
        /// </summary>
        private static int SlotBefore(Transform parent, string needle)
        {
            try
            {
                for (int i = 0; i < parent.childCount; i++)
                {
                    var ch = parent.GetChild(i);
                    if (ch == null || ch.gameObject == _clone) continue;
                    var t = FindText(ch.gameObject);
                    if (t != null && t.text != null && t.text.Contains(needle)) return i;
                }
            }
            catch { }
            return -1;
        }

        /// <summary>主菜单下挂了几个 MainMenuButton（找不到时用来判断到底是类型不对还是层级不对）。</summary>
        private static int CountButtons(Component menu)
        {
            try
            {
                if (menu == null || _btnType == null) return -1;
                var b = menu.GetComponentsInChildren(_btnType, false);
                return b == null ? -1 : b.Length;
            }
            catch { return -2; }
        }

        /// <summary>一次性把主菜单层级打进日志（只在找不到可克隆项时用，一行一个元素，最多 40 行）。</summary>
        private static void DumpMenu(Component menu)
        {
            try
            {
                if (menu == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] 主菜单对象本身也没找到（MainMenu 类型="
                        + (_menuType == null ? "null" : _menuType.FullName) + "）");
                    return;
                }

                var rt0 = menu.transform as RectTransform;
                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 主菜单=" + menu.gameObject.name
                    + " 子物体=" + menu.transform.childCount
                    + (rt0 != null ? " size=" + rt0.sizeDelta.x.ToString("0") + "x" + rt0.sizeDelta.y.ToString("0") : ""));

                int n = 0;
                foreach (var tr in menu.GetComponentsInChildren<Transform>(true))
                {
                    if (tr == null || n >= 40) break;
                    n++;
                    var rt = tr as RectTransform;
                    string s = n.ToString("00") + " " + tr.name;
                    if (rt != null)
                        s += " pos=" + rt.anchoredPosition.x.ToString("0") + "," + rt.anchoredPosition.y.ToString("0")
                           + " size=" + rt.sizeDelta.x.ToString("0") + "x" + rt.sizeDelta.y.ToString("0");
                    var tmp = tr.GetComponent<TMP_Text>();
                    if (tmp != null && !string.IsNullOrEmpty(tmp.text))
                        s += " 文本=「" + tmp.text.Replace("\n", " ") + "」";
                    if (_btnType != null && tr.GetComponent(_btnType) != null) s += "  <-MainMenuButton";
                    DiceCoopPlugin.Log?.LogInfo("[Coop][菜单]   " + s);
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] 打主菜单层级失败：" + e.Message);
            }
        }

        /// <summary>
        /// 热键后路：主菜单里那一项没能插上时（玩家报过"装了插件但主菜单没有联机游戏"），
        /// 至少还能用热键把联机界面叫出来。默认 F12，配置项在「3-热键 / LobbyKey」。
        /// 只认主菜单里按；界面已经开着再按一次就关掉。
        /// </summary>
        internal static void HotkeyTick()
        {
            try
            {
                var cfg = DiceCoopPlugin.CfgLobbyKey;
                if (cfg == null) return;
                if (!UnityEngine.Input.GetKeyDown(cfg.Value)) return;

                if (LobbyUI.Visible)
                {
                    LobbyFlow.Close();
                    DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 按热键 " + cfg.Value + " 收起联机界面");
                    return;
                }

                var mt = _menuType;
                if (mt == null) { mt = FindType("MainMenu"); _menuType = mt; }
                if (mt == null) return;
                if (UnityEngine.Object.FindObjectOfType(mt) == null) return;   // 不在主菜单就不响应

                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 按热键 " + cfg.Value + " 打开联机界面（主菜单按钮失灵时的后路）");
                LobbyFlow.Open();
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] 热键打开联机界面出错：" + e.Message);
            }
        }

        /// <summary>主菜单里用来当模板的那一项（优先「开始游戏」）。</summary>
        private static Component FindTemplate()
        {
            var menu = UnityEngine.Object.FindObjectOfType(_menuType) as Component;
            if (menu == null) return null;

            var buttons = menu.GetComponentsInChildren(_btnType, false);
            if (buttons == null || buttons.Length == 0) return null;

            Component template = null;
            foreach (var b in buttons)
            {
                if (b == null || b.gameObject == _clone) continue;
                var t = TextOf(b);
                if (t != null && t.text != null && t.text.Contains("开始游戏")) { template = b; break; }
            }
            if (template == null)
            {
                foreach (var b in buttons)
                {
                    if (b != null && b.gameObject != _clone) { template = b; break; }
                }
            }
            return template;
        }

        /// <summary>
        /// 把这一列每一项的「点击矩形」和「文字位置」打出来。
        /// 起因：主菜单项上下相邻，点「联机游戏」时射线常落到别的项上；
        /// 必须看清每项矩形的真实上下边界，才能判断该掐哪一次点击。
        /// </summary>
        private static void DumpRects(Transform parent)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("[Coop][菜单] 一列共 ").Append(parent.childCount).Append(" 项：");
                for (int i = 0; i < parent.childCount; i++)
                {
                    var ch = parent.GetChild(i);
                    var rt = ch as RectTransform;
                    if (rt == null) continue;
                    var c = new Vector3[4];
                    rt.GetWorldCorners(c);
                    Camera cam = null;
                    var cv = rt.GetComponentInParent<Canvas>();
                    if (cv != null && cv.renderMode != RenderMode.ScreenSpaceOverlay) cam = cv.worldCamera;
                    Vector2 p0 = RectTransformUtility.WorldToScreenPoint(cam, c[0]);
                    Vector2 p2 = RectTransformUtility.WorldToScreenPoint(cam, c[2]);
                    var t = FindText(ch.gameObject);
                    string label = t != null ? (t.text ?? "") : "";
                    label = label.Replace("\n", " ");
                    if (label.Length > 8) label = label.Substring(0, 8);
                    sb.Append("\n  [").Append(i).Append("] ").Append(ch.name)
                      .Append(" y=").Append((int)c[0].y).Append("..").Append((int)c[2].y)
                      .Append(" 屏幕y=").Append((int)p0.y).Append("..").Append((int)p2.y)
                      .Append(" 屏幕x=").Append((int)p0.x).Append("..").Append((int)p2.x)
                      .Append(" 文字@").Append(t != null ? (int)((RectTransform)t.transform).position.y : -1)
                      .Append(" \"").Append(label).Append("\"");
                }
                DiceCoopPlugin.Log?.LogInfo(sb.ToString());

                // ── 诊断：原生「从序章开始」那行字到底哪来的 ─────────────────────────
                // 游戏自己用 Unity Localization 表 "UI" 的两个键去取（IL 实测见
                // MainMenu.ReorderAndRenamePlayPrologueButton）。我们插件不写它。
                // 把「TMP 里实际是什么」和「两个键当前取到什么」并排打出来 → 一次定性。
                try
                {
                    string shown = null, who = null;
                    for (int i = 0; i < parent.childCount; i++)
                    {
                        var ch = parent.GetChild(i);
                        if (ch == null) continue;
                        if (ch.name.IndexOf("Prologue", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var tt = FindText(ch.gameObject);
                        shown = tt != null ? tt.text : null;
                        who = ch.name;
                        break;
                    }
                    DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 序章项文案诊断：物体=" + (who ?? "(没找到)")
                        + " TMP实际=「" + (shown ?? "(无)") + "」"
                        + " 键=UI/StartPrologue → 「" + (TeammatePanel.LocalizeByKey("UI", "StartPrologue") ?? "(空)") + "」"
                        + " 键=UI/StartPrologueAgain → 「" + (TeammatePanel.LocalizeByKey("UI", "StartPrologueAgain") ?? "(空)") + "」");
                }
                catch { }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] 打矩形失败：" + e.Message);
            }
        }

        /// <summary>
        /// 文字会被游戏按存档状态重写（写回模板原来的「开始游戏」），每帧比一下。
        /// 字段 `text` 在组件上（不是物体上），所以必须用 `_cloneText` 或现找。
        /// </summary>
        private static void EnsureLabel()
        {
            try
            {
                if (_cloneText == null) _cloneText = FindText(_clone);
                if (_cloneText != null && _cloneText.text != Label) _cloneText.text = Label;

                // 克隆体经常带着模板当时的 `interactable = false` 过来（主菜单开场会
                // `DisableAllButtonInteractive()`），而 `OnClick()` 和 `Select()` 都以它为准：
                // 不可交互 → 点不动、悬浮也不变色。这一项我们自己负责，所以每帧确认它是可交互的。
                var sel = _cloneComp as Selectable;
                if (sel != null && !sel.interactable) sel.interactable = true;

                RepairPrologueLabel();
            }
            catch { }
        }

        /// <summary>
        /// 原生「从序章开始」那一行字如果还是英文占位符 `TUTORIAL`（或空），替它补一次。
        ///
        /// ★ 2026-10-24（用户 m03066：`主页还是偶尔出现这个不正常的`）：
        ///   那行字是游戏自己写的（IL 实证：`MainMenu.ReorderAndRenamePlayPrologueButton` 调
        ///   `LocalizationSettings.StringDatabase.GetLocalizedString("UI", "StartPrologue" / "StartPrologueAgain")`）。
        ///   B 端实测那一刻两个键**都取到空串**，于是预制体自带的 `TUTORIAL` 留在屏幕上。
        ///   我们只在"它明显还是占位符"时补：等表就绪再取一次，取到真值写回去；
        ///   还取不到就什么都不做（不猜、不写死中文），等下一帧再看。
        /// </summary>
        private static void RepairPrologueLabel()
        {
            try
            {
                var parent = _clone != null ? _clone.transform.parent : null;
                if (parent == null) return;

                if (_prologueText == null)
                {
                    for (int i = 0; i < parent.childCount; i++)
                    {
                        var ch = parent.GetChild(i);
                        if (ch == null) continue;
                        if (ch.name.IndexOf("Prologue", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        _prologueText = FindText(ch.gameObject);
                        break;
                    }
                    if (_prologueText == null) return;
                }

                var cur = _prologueText.text;
                if (!string.IsNullOrEmpty(cur) &&
                    cur.IndexOf("TUTORIAL", StringComparison.OrdinalIgnoreCase) < 0) return;

                string want = TeammatePanel.LocalizeByKey("UI", "StartPrologue");
                if (string.IsNullOrEmpty(want)) want = TeammatePanel.LocalizeByKey("UI", "StartPrologueAgain");
                if (string.IsNullOrEmpty(want)) return;

                _prologueText.text = want;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][菜单] 序章项当时是占位符「" + cur + "」→ 表就绪后补成「" + want + "」");
            }
            catch { }
        }

        /// <summary>
        /// 主菜单可能被重新初始化（从准备房间 / 一局游戏退回来），多出来的克隆体归我们管：
        /// 名字对的留着（多份就删多余的），文字是「联机游戏」但名字不对的认回来。
        /// </summary>
        private static void Reconcile()
        {
            try
            {
                if (_clone == null) return;
                var parent = _clone.transform.parent;
                if (parent == null) return;

                int ours = 0;
                foreach (Transform child in parent)
                {
                    var go = child.gameObject;
                    if (go.name == CloneName)
                    {
                        if (go == _clone) { ours++; continue; }
                        DiceCoopPlugin.Log?.LogWarning("[Coop][菜单] 删掉多余的「" + Label + "」");
                        UnityEngine.Object.Destroy(go);
                        continue;
                    }

                    // 游戏自己不会写这四个字，写出来就是我们的孤儿（名字被改掉的那种）
                    var t = FindText(go);
                    if (t != null && t.text == Label)
                    {
                        go.name = CloneName;
                        if (_clone != go) { UnityEngine.Object.Destroy(_clone); _clone = go; _cloneText = t; }
                        ours++;
                    }
                }

                if (ours == 1 && !_checkedOnce)
                {
                    _checkedOnce = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 自查通过：主菜单里「" + Label + "」只有 1 份");
                }
            }
            catch { }
        }

        /// <summary>
        /// 鼠标在不在我们这一行上。用屏幕矩形判，不依赖 UGUI 的 PointerEnter/Exit。
        ///
        /// 为什么不靠事件：`MainMenu` 每次指针动一下都会 `DeselectAllButtons()`，
        /// 我们这一项在它的遍历范围里，于是"点亮一下马上被按回去" ——
        /// 用户体验就是"有时候有反馈，有时候没有"（用户 m07636）。
        /// 矩形判定是干净的：只要布局给了正确高度，判定范围就等于看起来那一行。
        /// </summary>
        private static void PollHover()
        {
            try
            {
                var rt = _clone != null ? _clone.transform as RectTransform : null;
                if (rt == null) { _hovered = false; return; }

                var canvas = _clone.GetComponentInParent<Canvas>();
                var cam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay
                    ? canvas.worldCamera : null;

                // 判定用「那行字的屏幕位置」而不是整块矩形：
                // 菜单项的矩形比字高得多，相邻项的矩形互相盖住一大半，
                // 用矩形会出现"鼠标明明在下一项、上一项却亮了"。
                _hovered = PointerNearLabel(cam);
            }
            catch { _hovered = false; }
        }

        /// <summary>指针是否压在我们那行字上（±26px 竖直、±160px 水平）。</summary>
        internal static bool PointerNearLabel(Camera cam)
        {
            var tr = CloneLabelTransform;
            if (tr == null || !tr.gameObject.activeInHierarchy) return false;
            Vector2 sp = RectTransformUtility.WorldToScreenPoint(cam, tr.position);
            Vector2 mp = Input.mousePosition;
            return Mathf.Abs(sp.y - mp.y) <= 26f && Mathf.Abs(sp.x - mp.x) <= 160f;
        }

        /// <summary>
        /// 把"该不该亮"这件事按原生方式落实：调 `MainMenuButton.Select()` / `Deselect()`。
        /// 这样箭头缩放动画、文字变色、音效全部是原生的那一套，我们只负责重新叫醒它。
        /// 只在状态真的不对时才调（否则每帧重放动画会抖），并且限速，避免音效连发。
        /// </summary>
        private static void SyncSelection()
        {
            try
            {
                if (_cloneComp == null) return;

                if (_isSelectedField == null)
                {
                    _isSelectedField = _btnType.GetField("_isSelected",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _selectMethod = _btnType.GetMethod("Select",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _deselectMethod = _btnType.GetMethod("Deselect",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                if (_isSelectedField == null || _selectMethod == null || _deselectMethod == null) return;

                bool selected = _isSelectedField.GetValue(_cloneComp) is bool b && b;
                if (selected == _hovered) return;
                if (CoopClock.Seconds < _nextSelectAt) return;

                _nextSelectAt = (float)CoopClock.Seconds + 0.12f;
                var m = _hovered ? _selectMethod : _deselectMethod;
                m.Invoke(_cloneComp, null);
            }
            catch { }
        }

        private static TMP_Text TextOf(Component btn)
        {
            try
            {
                if (_textField != null) return _textField.GetValue(btn) as TMP_Text;
            }
            catch { }
            return FindText(btn != null ? btn.gameObject : null);
        }

        private static TMP_Text FindText(GameObject go)
        {
            try
            {
                if (go == null) return null;
                foreach (var t in go.GetComponentsInChildren<TMP_Text>(true))
                    if (t != null) return t;
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 悬浮诊断（`DICE_COOP_MENU=1`）：把这一项的激活状态、交互状态、屏幕矩形、
        /// 以及鼠标位置上的射线命中都打出来 —— 用来判断"事件收不到"是热区问题还是组件被停用。
        /// </summary>
        private static void DebugState()
        {
            try
            {
                var rt = _clone.transform as RectTransform;
                var btn = _cloneComp as Selectable;
                string hit = "";
                try
                {
                    var es = UnityEngine.EventSystems.EventSystem.current;
                    if (es != null)
                    {
                        var ped = new UnityEngine.EventSystems.PointerEventData(es) { position = Input.mousePosition };
                        var results = new System.Collections.Generic.List<UnityEngine.EventSystems.RaycastResult>();
                        es.RaycastAll(ped, results);
                        for (int i = 0; i < results.Count && i < 3; i++)
                            hit += results[i].gameObject.name + "/";
                    }
                }
                catch (Exception e) { hit = "err:" + e.Message; }

                bool inside = false;
                try
                {
                    var canvas = _clone.GetComponentInParent<Canvas>();
                    var cam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
                    inside = rt != null && RectTransformUtility.RectangleContainsScreenPoint(rt, Input.mousePosition, cam);
                }
                catch { }

                DiceCoopPlugin.Log?.LogInfo("[Coop][菜单诊断] 激活=" + _clone.activeInHierarchy
                    + " 组件启=" + (_cloneComp != null && (_cloneComp as Behaviour) != null ? ((Behaviour)_cloneComp).enabled : false)
                    + " 可交互=" + (btn != null && btn.interactable)
                    + " 高度=" + (rt != null ? rt.rect.height.ToString("0") : "?")
                    + " 鼠标在内=" + inside
                    + " 射线=" + hit);
            }
            catch { }
        }

        internal static void OnCoopClicked()        {
            DiceCoopPlugin.Log?.LogInfo("[Coop][菜单] 点了「" + Label + "」");
            AutoPilot.NoteLobbyFromMenu();
            LobbyFlow.Open();
        }

        private static Type FindType(string name)
        {
            foreach (var t in StaticReferences.GameAssembly().GetTypes())
                if (t.Name == name || t.FullName == name) return t;
            return null;
        }
    }
}
