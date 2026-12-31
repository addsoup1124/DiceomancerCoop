using System;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 暂停菜单里的「快速SL」按钮（原生玩法，不属于联机）。
    ///
    /// 为什么不再克隆原生卡：之前克隆 `abandonRunCard` 时，克隆体照抄的是**动画中间态**
    /// （原生卡正被 DOTween 从屏外移进来），而卡上的 `SettingCardWhichCanCenter` 又被我们
    /// 关掉了，没人再替它走位 ⇒ 卡停在屏幕外，玩家看不见（实测 local=(1872,200)、屏幕点=(19,2)）。
    ///
    /// 现在：**自己造一个按钮**，锚点写死（上中），位置不依赖任何会动的元素；
    /// 字模从原生 TMP 文字克隆（字体/材质一致），底是自己画的半透明图。
    /// 位置可以用环境变量 `DICE_COOP_QUICKSL_POS="anchoredX,anchoredY"` 临时挪，不用重编译。
    ///
    /// 事件来源仍然只有一个：`UI.PauseMenu.ShowPauseMenu` 的 postfix。没有 Update、没有定时检查。
    /// </summary>
    internal static class QuickSLMenu
    {
        private const string CardName = "CoopQuickSLCard";
        private const string TitleText = "快速SL";

        private static bool _installed;
        private static bool _failed;
        private static bool _dumped;

        private static object _owner;
        private static GameObject _card;
        private static Button _btn;
        private static CanvasGroup _group;
        private static TMP_Text _tmpTitle;
        private static TMP_Text _tmpDesc;
        private static bool _clicking;
        private static Component _tplCmp;
        private static bool _tplDumped;
        private static bool _closeHooked;
        private static QuickSLTextGuard _guard;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            if (Environment.GetEnvironmentVariable("DICE_COOP_QUICKSL") == "0") return;

            try
            {
                var t = AccessTools.TypeByName("UI.PauseMenu");
                if (t == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 没找到 UI.PauseMenu，暂停菜单按钮不装");
                    return;
                }

                var show = AccessTools.Method(t, "ShowPauseMenu");
                if (show == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 没找到 PauseMenu.ShowPauseMenu");
                    return;
                }

                harmony.Patch(show, postfix: new HarmonyMethod(
                    typeof(QuickSLMenu).GetMethod(nameof(ShowPostfix),
                        BindingFlags.Static | BindingFlags.NonPublic)));

                QuickSLCoop.Changed = () => { try { Refresh(); } catch { } };

                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] ✔ 暂停菜单按钮已挂（ShowPauseMenu postfix，自建按钮版）");
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 暂停菜单按钮安装失败：" + ex.Message);
            }
        }

        private static void ShowPostfix(object __instance)
        {
            if (_failed || __instance == null) return;

            try
            {
                _owner = __instance;

                // 任何非「局内」的场景都能开暂停菜单（主菜单里的设置、职业选择、房间…），
                // 原生 isInMainMenu 只能挡住主菜单那一个。用户 m03488：
                // 「主菜单这些场景，打开退出菜单栏，也可以看见快速sl按钮」。
                // 所以改成看「世界里有没有正在用的地图」——有才算局内。
                if (InMainMenu(__instance))
                {
                    if (_card != null) _card.SetActive(false);
                    GateLog("隐藏：在主菜单（isInMainMenu=true）");
                    return;
                }
                GateLog("显示");
                LogSignals(__instance);   // 只记录，不改行为：用来找出真正区分「局内/非局内」的那个信号

                // 场景重载后旧按钮是 Unity 的"假 null"：这时才重建。
                if (_card == null)
                {
                    BuildCard(__instance);
                }

                if (_card == null) return;

                // 关键：ShowPauseMenu 在"命令忙 / 过场动画中"会提前 return，菜单压根没打开，
                // 但 postfix 照样会跑 —— 这时候绝不能把按钮亮出来（战斗开场动画里也点得到就是这个原因）。
                bool showing = IsShowing(__instance);

                Refresh();
                _card.SetActive(showing);
                if (_btn != null) _btn.interactable = showing;

                if (showing)
                {
                    Place();
                    HookClose(__instance);
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 暂停菜单挂按钮失败：" + ex.Message);
            }
        }

        // 上一次闸门判定（只在变化时打日志，避免每帧刷屏）
        private static string _gateLast;

        private static void GateLog(string what)
        {
            if (string.Equals(_gateLast, what, StringComparison.Ordinal)) return;
            _gateLast = what;
            DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 暂停菜单按钮" + what);
        }

        /// <summary>在主菜单里吗（原生 PauseMenu.isInMainMenu）——为真时不显示快速SL。</summary>
        private static bool InMainMenu(object instance)
        {
            try
            {
                var c = instance as Component;
                if (c == null) return false;
                var f = AccessTools.Field(c.GetType(), "isInMainMenu");
                if (f == null) return false;
                return (bool)f.GetValue(c);
            }
            catch { return false; }
        }

        /// <summary>
        /// 把「现在到底在哪个场景 / 世界有没有载入」原样记进日志。
        /// 只读、不改行为；每次打开暂停菜单记一行，用来找真正的闸门条件。
        /// </summary>
        private static void LogSignals(object instance)
        {
            try
            {
                string scene = "?";
                try { scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name; } catch { }

                string main = "?", showing = "?";
                var c = instance as Component;
                if (c != null)
                {
                    var fm = AccessTools.Field(c.GetType(), "isInMainMenu");
                    if (fm != null) main = ((bool)fm.GetValue(c)) ? "真" : "假";
                    var fs = AccessTools.Field(c.GetType(), "isPauseMenuShowing");
                    if (fs != null) showing = ((bool)fs.GetValue(c)) ? "真" : "假";
                }

                string wm = "找不到类型", map = "-", camp = "-";
                var asm = StaticReferences.GameAssembly();
                var wt = asm == null ? null : asm.GetType("World.WorldManager", false);
                if (wt != null)
                {
                    object inst = null;
                    var pi = wt.GetProperty("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    if (pi != null) inst = pi.GetValue(null);
                    if (inst == null)
                    {
                        var fi = wt.GetField("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                        if (fi != null) inst = fi.GetValue(null);
                    }
                    if (inst == null) { wm = "没有实例"; }
                    else
                    {
                        wm = "有实例";
                        var fMap = AccessTools.Field(inst.GetType(), "currentGeneratedChapterMap");
                        if (fMap == null) map = "找不到字段";
                        else map = (fMap.GetValue(inst) == null) ? "空" : "有";
                    }
                }

                var ct = asm == null ? null : asm.GetType("Combat.CampaignManager", false);
                if (ct != null)
                {
                    object ci = null;
                    var pi = ct.GetProperty("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    if (pi != null) ci = pi.GetValue(null);
                    if (ci == null)
                    {
                        var fi = ct.GetField("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                        if (fi != null) ci = fi.GetValue(null);
                    }
                    camp = (ci == null) ? "没有实例" : "有实例";
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 信号：场景=" + scene + " 主菜单=" + main +
                    " 菜单开着=" + showing + " WorldManager=" + wm + " 章节地图=" + map + " CampaignManager=" + camp);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 记录信号失败：" + e.Message);
            }
        }

        /// <summary>原生暂停菜单真的开着吗——`isPauseMenuShowing` 是这个问题的唯一真相。</summary>
        private static bool IsShowing(object instance)
        {
            try
            {
                var c = instance as Component;
                if (c == null) return true;
                var f = AccessTools.Field(c.GetType(), "isPauseMenuShowing");
                if (f == null) return true;
                return (bool)f.GetValue(c);
            }
            catch { return true; }
        }

        /// <summary>接上原生「关面板」回调，菜单一收按钮就跟着消失（不轮询、不问时间）。</summary>
        private static void HookClose(object instance)
        {
            if (_closeHooked) return;
            var c = instance as Component;
            if (c == null) return;
            try
            {
                var f = AccessTools.Field(c.GetType(), "OnPauseMenuClose");
                if (f == null || f.FieldType != typeof(System.Action)) return;

                var cur = f.GetValue(c) as System.Action;
                var mine = new System.Action(OnNativeClose);
                f.SetValue(c, cur == null ? mine : (System.Action)System.Delegate.Combine(cur, mine));
                _closeHooked = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] ✔ 已接原生「关面板」回调（OnPauseMenuClose）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 接关面板回调失败：" + ex.Message);
            }
        }

        private static void OnNativeClose()
        {
            try { if (_card != null) _card.SetActive(false); } catch { }
            try { if (_btn != null) _btn.interactable = false; } catch { }
        }

        /// <summary>面板关掉时把按钮收起来（挂 PauseMenu.Resume postfix）。</summary>
        private static void HidePostfix()
        {
            try { if (_card != null) _card.SetActive(false); } catch { }
            try { if (_btn != null) _btn.interactable = false; } catch { }
        }

        internal static void InstallHide(Harmony harmony)
        {
            try
            {
                var t = AccessTools.TypeByName("UI.PauseMenu");
                var resume = t == null ? null : AccessTools.Method(t, "Resume");
                if (resume == null) return;

                harmony.Patch(resume, postfix: new HarmonyMethod(
                    typeof(QuickSLMenu).GetMethod(nameof(HidePostfix),
                        BindingFlags.Static | BindingFlags.NonPublic)));

                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] ✔ 关面板收起已挂（Resume postfix）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 收起挂点失败：" + ex.Message);
            }
        }

        private static void BuildCard(object menu)
        {
            try
            {
                var mcomp = menu as Component;
                if (mcomp == null) return;

                var canvas = mcomp.GetComponentInParent<Canvas>();
                if (canvas == null) canvas = mcomp.GetComponentInChildren<Canvas>(true);
                if (canvas == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 暂停菜单找不到 Canvas，按钮不建");
                    return;
                }

                if (!_dumped) { _dumped = true; DumpHierarchy(canvas.transform); }

                // ① 首选：整张克隆原生卡，外观（底图、图标、字体、描边）全都是游戏自己的美术。
                _tplCmp = NativeField(mcomp, "abandonRunCard");
                if (_tplCmp == null) _tplCmp = NativeField(mcomp, "exitGameCard");

                if (_tplCmp != null)
                {
                    var tplGo = _tplCmp.gameObject;
                    var parent = tplGo.transform.parent != null ? tplGo.transform.parent : canvas.transform;
                    var go = UnityEngine.Object.Instantiate(tplGo, parent, false);
                    go.name = CardName;

                    // 原生卡身上那个组件会把自己移回原位、关面板时收起 —— 必须关掉，
                    // 否则我们摆的位置会被它改回去（0.4.6 时代"卡在屏幕外"就是它干的）。
                    foreach (var b in go.GetComponentsInChildren<MonoBehaviour>(true))
                    {
                        if (b == null) continue;
                        if (b.GetType().Name == "SettingCardWhichCanCenter") b.enabled = false;
                    }

                    _card = go;

                    _group = go.GetComponent<CanvasGroup>();
                    if (_group == null) _group = go.AddComponent<CanvasGroup>();
                    _group.alpha = 1f;
                    _group.blocksRaycasts = true;
                    _group.interactable = true;

                    var img = go.GetComponent<Image>();
                    if (img == null) img = go.GetComponentInChildren<Image>(true);
                    if (img != null) img.raycastTarget = true;

                    _btn = go.GetComponent<Button>();
                    if (_btn == null) _btn = go.AddComponent<Button>();
                    _btn.onClick.RemoveAllListeners();
                    _btn.onClick.AddListener(OnClick);
                    _btn.transition = Selectable.Transition.ColorTint;
                    if (img != null) _btn.targetGraphic = img;

                    PickTexts(go, out _tmpTitle, out _tmpDesc);
                    if (_tmpTitle != null) _tmpTitle.text = TitleText;
                    if (_tmpDesc != null) _tmpDesc.text = "";

                    Place();
                    DumpTemplateOnce(go);

                    // 原生卡身上有东西会把文字改回原生文案 ⇒ 挂一个只看文字的守卫钉住它。
                    _guard = go.GetComponent<QuickSLTextGuard>();
                    if (_guard == null) _guard = go.AddComponent<QuickSLTextGuard>();
                    _guard.TitleRef = _tmpTitle;
                    _guard.enabled = true;

                    // 建完先藏起来：什么时候亮由 ShowPostfix 按原生 isPauseMenuShowing 决定。
                    go.SetActive(false);

                    DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 按钮改成原生卡外观（模板="
                        + _tplCmp.gameObject.name + "，父级=" + parent.name
                        + "，标题=" + (_tmpTitle == null ? "无" : _tmpTitle.text) + "）");
                    return;
                }

                // ② 兜底：拿不到原生卡就自己搭一个（至少还能点）。
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 找不到原生卡可克隆，退回自建按钮");
                DumpPauseMenuFields(mcomp);
                BuildFallback(canvas);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 建按钮失败：" + ex);
            }
        }

        private static void BuildFallback(Canvas canvas)
        {
            var mcomp = _owner as Component;

            var go = new GameObject(CardName, typeof(RectTransform), typeof(CanvasGroup),
                typeof(Image), typeof(Button));
            go.transform.SetParent(canvas.transform, false);
            go.transform.SetAsLastSibling();

            var rt = (RectTransform)go.transform;
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.sizeDelta = new Vector2(420f, 96f);
            rt.anchoredPosition = EnvPos(new Vector2(0f, -150f));

            var img = go.GetComponent<Image>();
            img.color = new Color(0.12f, 0.14f, 0.18f, 0.92f);
            img.raycastTarget = true;

            _group = go.GetComponent<CanvasGroup>();
            _group.blocksRaycasts = true;

            _btn = go.GetComponent<Button>();
            _btn.targetGraphic = img;
            _btn.transition = Selectable.Transition.ColorTint;
            _btn.onClick.RemoveAllListeners();
            _btn.onClick.AddListener(OnClick);

            if (mcomp != null)
            {
                _tmpTitle = MakeLabel(go.transform, mcomp, "Title", TitleText, 30f, new Vector2(0f, -10f));
                _tmpDesc = MakeLabel(go.transform, mcomp, "Desc", "", 20f, new Vector2(0f, -52f));
            }

            _card = go;
            go.SetActive(false);
        }

        /// <summary>把按钮摆到原生卡那一列里：用原生两张卡的真实落位字段，不自己算屏幕坐标。</summary>
        private static void Place()
        {
            if (_card == null) return;

            var rt = _card.transform as RectTransform;
            if (rt == null) return;

            var env = Environment.GetEnvironmentVariable("DICE_COOP_QUICKSL_POS");
            if (!string.IsNullOrEmpty(env)) { rt.anchoredPosition = EnvPos(rt.anchoredPosition); return; }

            var mcomp = _owner as Component;
            if (mcomp == null) return;

            var abandon = NativeField(mcomp, "abandonRunCard");
            var quit = NativeField(mcomp, "exitGameCard");

            bool okA, okQ;
            var pa = Vec(abandon, "inSettingPosition", out okA);
            var pq = Vec(quit, "inSettingPosition", out okQ);
            if (!okA && !okQ) return;

            var baseComp = okA ? abandon : quit;
            var pbase = okA ? pa : pq;

            bool okr;
            var rot = Vec(baseComp, "inSettingRotation", out okr);

            float w = rt.sizeDelta.x;
            float h = rt.sizeDelta.y;
            if (w < 1f) w = 402f;
            if (h < 1f) h = 558f;

            float pitch = (okA && okQ && Mathf.Abs(pa.x - pq.x) > 300f)
                ? Mathf.Abs(pa.x - pq.x)
                : 432f;

            float halfW = 960f;
            var canvas = _card.GetComponentInParent<Canvas>();
            if (canvas != null)
            {
                var crt = canvas.transform as RectTransform;
                if (crt != null && crt.rect.width > 1f) halfW = crt.rect.width * 0.5f;
            }

            // 用户实测：往左一格还是压在原生卡上，得再往左两格才空出来 ⇒ 先试 2 格。
            // 大小固定 1.0，不缩 —— 缩小会让字号比旁边的选项卡小一号。
            int[] order = new int[] { 2, 1, 3, 4 };
            float chosen = float.NaN;
            int chosenK = 0;

            for (int i = 0; i < order.Length; i++)
            {
                int k = order[i];
                float cx = pbase.x - pitch * k;
                if (Mathf.Abs(cx) + w * 0.5f > halfW - 12f) continue;
                if (OverlapsNative(mcomp, cx, pbase.y, w, h)) continue;
                chosen = cx;
                chosenK = k;
                break;
            }

            if (float.IsNaN(chosen))
            {
                chosen = pbase.x - pitch * 2f;
                chosenK = 2;
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] ⚠ 找不到完全不压原生卡的位置，先摆在左两格");
            }

            rt.localScale = Vector3.one;
            rt.localPosition = new Vector3(chosen, pbase.y, pbase.z);
            if (okr) rt.localRotation = Quaternion.Euler(rot);

            DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 落位：基准=" + baseComp.gameObject.name
                + " 原生=" + pbase.x.ToString("0.0") + "," + pbase.y.ToString("0.0")
                + " 间距=" + pitch.ToString("0.0")
                + " → 本卡 local=" + chosen.ToString("0.0") + "," + pbase.y.ToString("0.0")
                + " 缩放=1.00（左移 " + chosenK + " 格）");
        }

        /// <summary>
        /// 只和「放弃此局游戏 / 退出游戏」这两张真实原生卡比。
        /// （之前对所有兄弟比，全屏拉伸的容器 rect 就是 1920x1080，于是每一格都判成重叠，
        ///   才会出现「缩到 0.5 还压在原生卡上」。）
        /// </summary>
        private static bool OverlapsNative(Component mcomp, float cx, float cy, float w, float h)
        {
            try
            {
                string[] names = new string[] { "abandonRunCard", "exitGameCard" };
                for (int i = 0; i < names.Length; i++)
                {
                    var c = NativeField(mcomp, names[i]);
                    if (c == null) continue;

                    var crt = c.transform as RectTransform;
                    if (crt == null) continue;

                    bool ok;
                    var p = Vec(c, "inSettingPosition", out ok);
                    if (!ok) p = crt.localPosition;

                    float cw = Mathf.Abs(crt.sizeDelta.x);
                    float chh = Mathf.Abs(crt.sizeDelta.y);
                    if (cw < 1f) cw = 402f;
                    if (chh < 1f) chh = 558f;

                    const float margin = 10f;
                    float l = p.x - cw * 0.5f - margin;
                    float r = p.x + cw * 0.5f + margin;
                    float b = p.y - chh * 0.5f - margin;
                    float t = p.y + chh * 0.5f + margin;

                    if (cx + w * 0.5f > l && cx - w * 0.5f < r
                        && cy + h * 0.5f > b && cy - h * 0.5f < t) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 把 PauseMenu 组件上的字段全打一遍（名字 + 类型），只在"找不到原生卡"时打一次。
        /// 不同游戏版本的字段名可能不叫 abandonRunCard / exitGameCard，靠这份清单适配。
        /// </summary>
        private static void DumpPauseMenuFields(Component menu)
        {
            try
            {
                if (menu == null) { DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 菜单组件为空，没法列字段"); return; }
                var ty = menu.GetType();
                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 菜单组件类型=" + ty.FullName);
                var fs = ty.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                foreach (var f in fs)
                {
                    object v = null;
                    try { v = f.GetValue(menu); } catch { }
                    string extra = v == null ? "=null" : ("=" + v.GetType().Name);
                    DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL]   字段 " + f.Name + " : " + f.FieldType.Name + extra);
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 列菜单字段失败：" + e.Message);
            }
        }

        private static Component NativeField(Component menu, string name)
        {
            try
            {
                if (menu == null || string.IsNullOrEmpty(name)) return null;
                var f = AccessTools.Field(menu.GetType(), name);
                if (f == null) return null;
                return f.GetValue(menu) as Component;
            }
            catch { return null; }
        }

        private static Vector3 Vec(Component c, string field, out bool ok)
        {
            ok = false;
            try
            {
                if (c == null) return Vector3.zero;
                var f = AccessTools.Field(c.GetType(), field);
                if (f == null) return Vector3.zero;
                var v = f.GetValue(c);
                if (v is Vector3) { ok = true; return (Vector3)v; }
                if (v is Vector2) { var v2 = (Vector2)v; ok = true; return new Vector3(v2.x, v2.y, 0f); }
            }
            catch { }
            return Vector3.zero;
        }

        /// <summary>原生卡里挑"标题"（字号最大的那行），其余文字当说明位留着。</summary>
        private static void PickTexts(GameObject go, out TMP_Text title, out TMP_Text desc)
        {
            title = null;
            desc = null;
            try
            {
                var all = go.GetComponentsInChildren<TMP_Text>(true);
                float bestSize = -1f;
                foreach (var t in all)
                {
                    if (t == null) continue;
                    if (t.fontSize > bestSize) { bestSize = t.fontSize; title = t; }
                }

                foreach (var t in all)
                {
                    if (t == null || t == title) continue;
                    if (string.IsNullOrEmpty(t.text)) { desc = t; break; }
                    if (desc == null) desc = t;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 挑文字失败：" + ex.Message);
            }
        }

        /// <summary>一次性把模板卡里的文字与图片打印出来（换图标时不用再猜子物体叫什么）。</summary>
        private static void DumpTemplateOnce(GameObject go)
        {
            if (_tplDumped) return;
            _tplDumped = true;
            try
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] —— 模板卡内部（只打一次）——");
                foreach (var t in go.GetComponentsInChildren<TMP_Text>(true))
                {
                    if (t == null) continue;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL]   文字 " + t.name
                        + " 字号=" + t.fontSize.ToString("0") + " 内容=「" + (t.text ?? "") + "」");
                }
                foreach (var im in go.GetComponentsInChildren<Image>(true))
                {
                    if (im == null) continue;
                    var sp = im.sprite == null ? "null" : im.sprite.name;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL]   图片 " + im.name
                        + " sprite=" + sp + " 颜色=" + im.color + " raycast=" + im.raycastTarget);
                }
            }
            catch { }
        }

        /// <summary>克隆一个原生 TMP 文字当字模（兜底自建按钮用）。</summary>
        private static TMP_Text MakeLabel(Transform parent, Component menu, string name,
            string text, float size, Vector2 anchored)
        {
            try
            {
                var src = menu == null ? null : menu.GetComponentInChildren<TMP_Text>(true);
                if (src == null) return null;

                var go = UnityEngine.Object.Instantiate(src.gameObject, parent, false);
                go.name = name;
                go.SetActive(true);

                var t = go.GetComponent<TMP_Text>();
                if (t == null) return null;

                t.text = text ?? "";
                t.fontSize = size;
                t.alignment = TextAlignmentOptions.Center;
                t.raycastTarget = false;

                var rt = (RectTransform)go.transform;
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(0.5f, 1f);
                rt.anchoredPosition = anchored;
                return t;
            }
            catch { return null; }
        }

        private static Vector2 EnvPos(Vector2 fallback)
        {
            try
            {
                string s = Environment.GetEnvironmentVariable("DICE_COOP_QUICKSL_POS");
                if (string.IsNullOrEmpty(s)) return fallback;

                var parts = s.Split(',');
                if (parts.Length < 2) return fallback;

                float x, y;
                if (float.TryParse(parts[0], out x) && float.TryParse(parts[1], out y))
                    return new Vector2(x, y);
            }
            catch { }
            return fallback;
        }

        /// <summary>一次性把暂停菜单的可见元素打出来（位置/大小/激活），下次位置不对就不用猜了。</summary>
        private static void DumpHierarchy(Transform root)
        {
            try
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] —— 暂停菜单层级（只打一次，用来核对位置）——");
                var all = root.GetComponentsInChildren<RectTransform>(true);
                int n = 0;
                foreach (var r in all)
                {
                    if (r == null || n >= 60) break;
                    if (!r.gameObject.activeInHierarchy) continue;
                    if (r.parent != root && r.parent.parent != root) continue;
                    n++;
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][快速SL]   {r.name} pos={r.anchoredPosition} "
                        + $"size={r.sizeDelta} anchor={r.anchorMin}-{r.anchorMax}");
                }
            }
            catch { }
        }

        private static void Refresh()
        {
            if (_card == null) return;

            bool can = QuickSL.CanRestart;

            string desc;
            if (!QuickSLCoop.InRoom) desc = "回到本节点开始前";
            else if (QuickSLCoop.IsHost)
                desc = string.IsNullOrEmpty(QuickSLCoop.PendingFrom)
                    ? "点一下 = 两端一起回到本节点开始前"
                    : QuickSLCoop.PendingFrom + " 请求中 · 点一下 = 同意";
            else desc = "点一下 = 请求房主同意";

            // 一次把卡里**所有**文字都换掉：克隆来的原生卡带一句"确定要放弃当前游戏…"，
            // 只改我们挑中的两个元素会漏掉它（第一次打开看到旧文字就是这个原因）。
            string wanted = can ? desc : "没有存档，暂时用不了";
            SetAllTexts(wanted);

            if (_guard != null)
            {
                _guard.WantedTitle = TitleText;
                _guard.WantedDesc = wanted;
                _guard.Frames = 0;
                _guard.enabled = true;
            }

            if (_group != null)
            {
                _group.alpha = can ? 1f : 0.5f;
                _group.interactable = can;
                _group.blocksRaycasts = true;
            }

            if (_btn != null) _btn.interactable = can;
        }

        /// <summary>把卡里所有 TMP 文字统一改掉（标题用 TitleText，其余全用 desc）。</summary>
        private static void SetAllTexts(string descText)
        {
            if (_card == null) return;
            try
            {
                foreach (var t in _card.GetComponentsInChildren<TMP_Text>(true))
                {
                    if (t == null) continue;
                    t.text = (t == _tmpTitle) ? TitleText : descText;
                }
            }
            catch { }
        }

        private static void OnClick()
        {
            if (_clicking) return;
            _clicking = true;

            try
            {
                if (!QuickSL.HasSave)
                {
                    Banner.Show("还没有存档：快速SL 只能在游戏自己存过档之后用", 5f);
                    return;
                }

                // 先按暂停菜单**自己的**方式关面板，再动作 —— 不为玩家点任何游戏按钮
                var resume = _owner == null ? null : AccessTools.Method(_owner.GetType(), "Resume");
                if (resume != null) resume.Invoke(_owner, null);

                QuickSLCoop.Ask();
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 点击处理失败：" + ex);
                Banner.Show("快速SL 失败，看日志", 5f);
            }
            finally
            {
                _clicking = false;
            }
        }
    }
}


/// <summary>
/// 把「快速SL」卡上的标题/说明钉住。
/// 原生那张「放弃此局游戏」卡身上的东西会在我们写完之后把文字改回原生文案
/// （所以第一次打开看到的是"放弃此局游戏 / 确定要放弃当前游戏…"）。
/// 这里用 LateUpdate 只做"不一样就改回来"，不是定时器：Refresh 每次打开都会重置帧数。
/// </summary>
internal sealed class QuickSLTextGuard : UnityEngine.MonoBehaviour
{
    internal TMPro.TMP_Text TitleRef;
    internal string WantedTitle = "";
    internal string WantedDesc = "";
    internal int Frames;

    private void LateUpdate()
    {
        try
        {
            Frames++;

            if (TitleRef != null && TitleRef.text != WantedTitle) TitleRef.text = WantedTitle;

            var all = GetComponentsInChildren<TMPro.TMP_Text>(true);
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == null || t == TitleRef) continue;
                if (t.text != WantedDesc) t.text = WantedDesc;
            }

            if (Frames > 600) enabled = false;
        }
        catch { }
    }
}
