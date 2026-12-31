using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 队友详情页里那四个数字（血量 / 金币 / 抽牌堆 / 弃牌堆），做成**真的 `RNumber`**，
    /// 好让原生「至尊骰」能选中它们（用户 m00918）。
    ///
    /// ── 为什么必须是真 RNumber ─────────────────────────────────────
    /// 用户原话：「至尊骰点一下，屏幕上的可以修改的数字就会变成紫色扭动，你自己去调
    /// 看一下原生的效果」。反编译 `RollNumber.RollNumberManager::EnterChooseRNumberMod`
    /// 实测：它只做一件事 —— 遍历自己手里那份 `allRNumbers`，对每个 `RNumber` 调
    /// `EnterChooseMode()`（`RNumber.EnterChooseMode` IL：`StartShaking()` +
    /// `numberText.color = white` + `fontSharedMaterial = purpleMaterial`）。
    /// 所以**面板上画的一行纯文字，骰子永远看不见**；必须是一个正经的 `RNumber` 实例。
    ///
    /// ── 为什么改完由队友执行 ───────────────────────────────────────
    /// 这些数字代表的是**他的**血/钱/牌堆，本地没有对应对象。骰子最后一步是写
    /// `RNumber.SetNumberRegular(int, bool)`（全游戏唯一的数值写入口，
    /// 见 `EnemyHpSetSync` 顶部注释）。这里给那个写入口加一个 **prefix**：
    /// 被写的是我们这四个数字之一 → **不写本地**，改发 `TeammateResource.Ask(...)`
    /// 给那位队友，由他那台机器改完回报，回报到了再回来更新面板显示。
    ///
    /// ── 造数字的方式 ───────────────────────────────────────────────
    /// 不自己拼组件，直接实例化游戏自己的 `RollNumberManager.rNumberPrefab`，
    /// 再调 `RNumber.Initialize(...)`（它的 IL 里有 `allRNumbers.Add(this)`，
    /// 初始化完就自动进入骰子的可选名单）。任何一步拿不到，都**退回纯文字**并在日志里
    /// 说清是哪一步断了 —— 不许把"没做出来"装成"做出来了"。
    /// </summary>
    internal static class TeammateNumber
    {
        internal const int KindHp = TeammateResourceRequestMsg.KindHp;
        internal const int KindGold = TeammateResourceRequestMsg.KindGold;
        internal const int KindDraw = TeammateResourceRequestMsg.KindDraw;
        internal const int KindDiscard = TeammateResourceRequestMsg.KindDiscard;

        private const BindingFlags Any =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private static Type _rnType;
        private static MethodInfo _rnSetRegular;

        /// <summary>
        /// `SetNumberText()`：把内部数值刷到 TMP 文字上。
        /// **只调 `SetNumberRegular` 是不会出字的** —— 游戏自己在 `SetRNumberByRNumberInfo` 里
        /// 也是连着两句调（先 Regular 再 Text）。少这一句的表现就是"数字存在但屏幕上一个字都没有"。
        /// </summary>
        private static MethodInfo _rnSetText;
        private static MethodInfo _rnInt;

        /// <summary>我们自己造的那四个数字 → 它是哪一样（血量/金币/…）。</summary>
        private static readonly Dictionary<object, int> _kindOf = new Dictionary<object, int>();

        // 文字对象 → 资源种类。为什么还要单独留一份：`Unbind()` 会清 `_kindOf`，
        // 清完如果原生又碰到这几个数字，我们就认不出来，会走原生分支；
        // 原生会把字体材质换成它自己图集里的紫色材质，我们的字不在那张图集里
        // —— 真机上的表现就是"四个可改的数字一起消失"。
        private static readonly Dictionary<TMPro.TMP_Text, int> _kindForText =
            new Dictionary<TMPro.TMP_Text, int>();

        // 骰子改过、但对方还没回报的那一格：资源种类 → 想要的值。
        // 存在期间，面板刷新只写这个值，不写同步来的旧值（否则就是"改完又跳回去"）。
        private static readonly Dictionary<int, int> _pending = new Dictionary<int, int>();

        // 待确认值的登记时间：回报迟迟不来（对方掉线 / 包丢了）时要知道该放弃了。
        private static readonly Dictionary<int, float> _pendingAt = new Dictionary<int, float>();

        /// <summary>这一批数字属于谁（详情页同一时刻只开一个人的页）。</summary>
        private static int _seat = -1;

        private static readonly List<object> _live = new List<object>();

        // 每一格有两份克隆（用户 m01448）：
        //   _show —— 显示份：我们按队友真实数值驱动它，长得跟原生一样，骰子看不见它。
        //   _dice —— 可改份：只在骰子开界面时登记进 allRNumbers、才会变紫、才被我们拦截。
        // 分开之后"显示得准"和"能被点中"互不干扰：显示份永远不参与拦截，可改份永远不进显示。
        private static readonly List<object> _show = new List<object>();
        private static readonly List<object> _dice = new List<object>();

        /// <summary>自己更新显示时为真 —— 免得自己写自己又被 prefix 当成"骰子要改"发出去。</summary>
        private static bool _applying;

        /// <summary>每个数字建好时的字体材质 —— 骰子退选后要还回去（原生用 _originalMaterial）。</summary>
        private static readonly Dictionary<object, Material> _origMat = new Dictionary<object, Material>();

        private static bool _patched;
        private static bool _warned;

        // ── 安装：给唯一的数值写入口挂 prefix ──────────────────────────

        internal static void Install(Harmony harmony)
        {
            if (_patched) return;

            // 不在这里就置真：下面任何一步抛异常都会让"后半截补丁"永不重试，
            // 表现成"某个挂点偶尔没装上、重启才好"。全部装完再置真（见方法末尾）。

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 数字挂点：拿不到游戏程序集，关闭");
                    return;
                }

                foreach (var t in asm.GetTypes())
                {
                    if (t != null && string.Equals(t.Name, "RNumber", StringComparison.Ordinal))
                    {
                        _rnType = t;
                        break;
                    }
                }
                if (_rnType == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 数字挂点：找不到 RNumber 类型，关闭");
                    return;
                }

                foreach (var m in _rnType.GetMethods(Any))
                {
                    if (m != null && string.Equals(m.Name, "SetNumberRegular", StringComparison.Ordinal))
                    {
                        if (m.GetParameters().Length == 2) _rnSetRegular = m;
                        else if (_rnSetRegular == null) _rnSetRegular = m;
                    }
                    if (m != null && string.Equals(m.Name, "GetStableIntNumber", StringComparison.Ordinal))
                    {
                        _rnInt = m;
                    }
                }

                _rnSetText = _rnType.GetMethod("SetNumberText", Any, null, Type.EmptyTypes, null);
                if (_rnSetText != null)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][队友] ✔ 数字文字句柄：RNumber.SetNumberText");

                    // 改数动画会一路改写 numberText.text；我们拦下了本地写入，
                    // 没人还原就会看到"数字消失"。这里每次都按 number 字段把字写回来。
                    harmony.Patch(_rnSetText, postfix: new HarmonyMethod(
                        typeof(TeammateNumber).GetMethod(nameof(PostfixNumberText),
                            BindingFlags.Static | BindingFlags.NonPublic)));
                }

                var prefix = new HarmonyMethod(typeof(TeammateNumber)
                    .GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic));

                int patched = 0;
                foreach (var m in _rnType.GetMethods(Any | BindingFlags.DeclaredOnly))
                {
                    if (m == null || m.IsAbstract) continue;
                    if (!string.Equals(m.Name, "SetNumberRegular", StringComparison.Ordinal)) continue;
                    harmony.Patch(m, prefix: prefix);
                    patched++;
                }

                // 摇骰子的那条路不以 SetNumberRegular 为入口：各种改数指令
                // （SetNumberInstructionRoll / AddSub / AddPercent / ChangeToDiceNumber / Average）、
                // SubCommandChangeRNumber、卡牌效果，最后都是
                // SetRNumberByInfoWithChaos → SetRNumberByRNumberInfo(rNumberInfo) → SetNumberRegular(oriNumber)。
                // 两个入口都得挂：只挂第一个会漏掉"摇"这一路（值藏在 rNumberInfo.oriNumber 里），
                // 而且它在写之前会 Owner.GetOwnerCharacter() —— 我们造的数字 Owner 是空的。
                int patchedInfo = 0;
                var prefixInfo = new HarmonyMethod(typeof(TeammateNumber)
                    .GetMethod(nameof(PrefixInfo), BindingFlags.Static | BindingFlags.NonPublic));
                foreach (var m in _rnType.GetMethods(Any | BindingFlags.DeclaredOnly))
                {
                    if (m == null || m.IsAbstract) continue;
                    if (!string.Equals(m.Name, "SetRNumberByRNumberInfo", StringComparison.Ordinal)) continue;
                    // **别按参数个数筛**：真机跑出来 `SetRNumberByRNumberInfo × 0 个`，
                    // 就是因为我在这里写了 `Length != 1`，而它实际是
                    // `SetRNumberByRNumberInfo(RNumberInfo rNumberInfo, bool isPermanent)`。
                    // 名字对上就挂，值在 PrefixInfo 里从参数里找。
                    harmony.Patch(m, prefix: prefixInfo);
                    patchedInfo++;
                }

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][队友] ✔ 数字挂点：SetNumberRegular × " + patched +
                    " 个重载 / SetRNumberByRNumberInfo × " + patchedInfo +
                    " 个（骰子改到队友面板上的数字 → 不写本地，改成请他改）");

                // 骰子开界面那一刻再把我们的数字登记进可选名单 —— 地图里 manager 常常还不存在。
                Type mgrType = null;
                foreach (var t in asm.GetTypes())
                {
                    if (t != null && string.Equals(t.Name, "RollNumberManager", StringComparison.Ordinal))
                    {
                        mgrType = t;
                        break;
                    }
                }
                var enter = mgrType == null
                    ? null
                    : mgrType.GetMethod("EnterChooseRNumberMod",
                                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                                        null, Type.EmptyTypes, null);
                if (enter != null)
                {
                    harmony.Patch(enter, prefix: new HarmonyMethod(typeof(TeammateNumber)
                        .GetMethod(nameof(RegisterPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    DiceCoopPlugin.Log?.LogInfo("[Coop][队友] ✔ 骰子开界面前会把面板数字登记进可选名单");

                    
                    // 紫色扭动：不调原生 EnterChooseMode（它会 `_numberShakingEffects.StartShaking()`，
                    // 我们自造的数字没有那个组件，空引用会把整条骰子流程炸掉），挂前置自己刷。
                    var enterChoose = _rnType.GetMethod("EnterChooseMode", Any, null, Type.EmptyTypes, null);
                    if (enterChoose != null)
                    {
                        harmony.Patch(enterChoose, prefix: new HarmonyMethod(typeof(TeammateNumber)
                            .GetMethod(nameof(PrefixEnterChoose),
                                       BindingFlags.Static | BindingFlags.NonPublic)));
                        DiceCoopPlugin.Log?.LogInfo("[Coop][队友] ✔ 数字变紫：EnterChooseMode 已接管");

                        // 原生跑完之后，会把 numberText 的材质换成它自己那张图集的紫色材质；
                        // 我们的字用的是面板字体，两者图集不同 → 字直接消失。
                        // 所以只在"跑完之后"把材质换回我们自己的，颜色留着紫色。
                        harmony.Patch(enterChoose, postfix: new HarmonyMethod(
                            typeof(TeammateNumber).GetMethod(nameof(PostfixEnterChoose),
                                BindingFlags.Static | BindingFlags.NonPublic)));

                        // 退选同理：原生 LeaveChooseMode 里 `_numberShakingEffects.StopShaking()` 也没有空判断，
                        // 改完数字那一下会空引用（真机已见：一改就崩溃）。
                        var leaveChoose = _rnType.GetMethod("LeaveChooseMode", Any, null, Type.EmptyTypes, null);
                        if (leaveChoose != null)
                        {
                            harmony.Patch(leaveChoose, prefix: new HarmonyMethod(typeof(TeammateNumber)
                                .GetMethod(nameof(PrefixLeaveChoose),
                                           BindingFlags.Static | BindingFlags.NonPublic)));
                            DiceCoopPlugin.Log?.LogInfo("[Coop][队友] ✔ 数字退选：LeaveChooseMode 已接管");
                        }

                        // 面板数字在 ScreenSpaceOverlay 画布下，`transform.position` 是画布坐标，
                        // 原生拿它跟相机世界坐标算距离 ⇒ 永远"最远"（不高亮、点不中）。
                        // 把"这个数字在屏幕上的位置"换算成世界坐标还回去，距离比较才在同一空间。
                        var centerPos = _rnType.GetMethod("GetRNumberCenterPos", Any, null, Type.EmptyTypes, null);
                        if (centerPos != null)
                        {
                            harmony.Patch(centerPos, postfix: new HarmonyMethod(
                                typeof(TeammateNumber).GetMethod(nameof(PostfixCenterPos),
                                    BindingFlags.Static | BindingFlags.NonPublic)));
                            DiceCoopPlugin.Log?.LogInfo("[Coop][队友] ✔ 选数距离：GetRNumberCenterPos 已接管（面板数字才能被鼠标选中）");
                        }

                        // 选中谁 = `_highLightRNumber = GetCloseRNumber()`，然后 ChosenARNumber 读这个字段。
                        // 原生按世界坐标距离算，我们这四个在 overlay 画布上永远不达标。
                        // 不去动它的返回值（那是 ValueTuple，硬改会 InvalidCastException），
                        // 而是在 SetHighLightRNumber 跑完之后，鼠标落在我们某一行里就把字段改写成我们那个数字。
                        var managerType = FindTypeByName("RollNumberManager");
                        var highLight = managerType?.GetMethod("SetHighLightRNumber", Any, null, Type.EmptyTypes, null);
                        if (highLight != null)
                        {
                            harmony.Patch(highLight, postfix: new HarmonyMethod(
                                typeof(TeammateNumber).GetMethod(nameof(PostfixHighLight),
                                    BindingFlags.Static | BindingFlags.NonPublic)));
                            DiceCoopPlugin.Log?.LogInfo("[Coop][队友] ✔ 选数命中：SetHighLightRNumber 已接管（鼠标按行命中面板数字）");
                        }
                    }
                }
                _patched = true;   // 全部挂点都装上了才记：中途失败下次还试
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 数字挂点装不上：" + e.Message);
            }
        }

        /// <summary>
        /// 前置补丁：骰子/卡牌把数值写下来之前先看一眼 —— 是不是写在我们给队友做的那几个
        /// 数字上。是的话**本地不写**（本地没有那个资源的对象，写了就是假的），
        /// 改成给那位队友发一条"请把 X 改成 Y"，他那台机器执行，回报到了再更新显示。
        /// </summary>
        private static bool Prefix(object __instance, object[] __args)
        {
            try
            {
                if (_applying || __instance == null) return true;

                int kind;
                if (!_kindOf.TryGetValue(__instance, out kind)) return true;

                int seat = _seat;
                if (seat < 0 || seat == DiceCoopPlugin.LocalPeerIndex) return true;

                int value = -1;
                if (__args != null && __args.Length > 0 && __args[0] is int) value = (int)__args[0];
                if (value < 0) return true;

                // 摇骰子那一路会先走 PrefixInfo 再走这里（同一个目标值），别发两遍请求。
                int already;
                if (_pending.TryGetValue(kind, out already) && already == value) return true;

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][队友] 骰子要点 P" + seat + " 的" + TeammateResourceRequestMsg.KindName(kind) +
                    "，本地不写，改成请他改（目标 " + value + "）");

                _pending[kind] = value;          // 先记下"想要的值"，再发请求
                _pendingAt[kind] = (float)CoopClock.Seconds;
                if (!TeammateResource.Ask(seat, kind, value, "骰子")) _pending.Remove(kind);

                // 放行本地写入：原生改数动画要有"新值"才演得起来（拦掉就只剩数字消失）。
                // 真正的权威值在那台机器上，等他回报后按回报值纠正显示。
                return true;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 第二个入口：`SetRNumberByRNumberInfo(RNumberInfo)`。
        ///
        /// 摇骰子那一路（`SetRNumberByInfoWithChaos` → 这里）不把 SetNumberRegular 当入口，
        /// 而是拿 `rNumberInfo.oriNumber` 当目标值再往下写。挂在这一层有两个好处：
        ///   · 拿到的就是"这一摇要写成的数"，不用自己去算；
        ///   · 躲开它内部那句 `Owner.GetOwnerCharacter()` —— 我们造的数字 Owner 是空的。
        /// 拦下来之后的处理和 Prefix 一样：本地不写，请那位队友自己改。
        /// </summary>
        private static bool PrefixInfo(object __instance, object[] __args)
        {
            try
            {
                if (_applying || __instance == null) return true;

                int kind;
                if (!_kindOf.TryGetValue(__instance, out kind)) return true;

                int seat = _seat;
                if (seat < 0 || seat == DiceCoopPlugin.LocalPeerIndex) return true;

                int value = ValueOf(__args);
                if (value < 0) return true;

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][队友] 摇出来的数落在 P" + seat + " 的" + TeammateResourceRequestMsg.KindName(kind) +
                    " 上（" + value + "），本地不写，改成请他改");

                _pending[kind] = value;          // 先记下"想要的值"，再发请求
                _pendingAt[kind] = (float)CoopClock.Seconds;
                if (!TeammateResource.Ask(seat, kind, value, "骰子")) _pending.Remove(kind);

                // 同上：放行本地写入，动画才演得起来；权威值在他那台，回报到了再纠正。
                return true;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 在这一层的参数里找"这一摇要写成的数"：`SetRNumberByRNumberInfo` 的第一个参数是
        /// `Card.RNumberInfo`，里面那个 `oriNumber` 就是目标值（第二个参数是 isPermanent）。
        /// 不写死参数下标 —— 签名一改也不会悄悄失效。
        /// </summary>
        private static int ValueOf(object[] args)
        {
            if (args == null) return -1;
            for (int i = 0; i < args.Length; i++)
            {
                object info = args[i];
                if (info == null || info is int || info is bool) continue;
                try
                {
                    var f = info.GetType().GetField("oriNumber",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f == null) continue;
                    object v = f.GetValue(info);
                    if (v is int) return (int)v;
                }
                catch
                {
                }
            }
            return -1;
        }

        /// <summary>
        /// 自检：这个数字现在到底长什么样（给真机日志用）。
        /// 只报事实 —— 在不在层级里、位置尺寸、TMP 文字是什么、在不在 allRNumbers 里。
        /// </summary>
        internal static string Describe(object rn)
        {
            if (rn == null) return "空";
            try
            {
                var comp = rn as Component;
                var f = rn.GetType().GetField("numberText",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                object txt = f == null ? null : f.GetValue(rn);
                var tmp = txt as TMPro.TMP_Text;
                string body = tmp == null ? "numberText=null" : ("文字='" + tmp.text + "' 字号=" + tmp.fontSize);

                var rt = comp == null ? null : comp.GetComponent<RectTransform>();
                string geo = rt == null
                    ? "没有 RectTransform"
                    : ("屏幕坐标=" + rt.position.x.ToString("F0") + "," + rt.position.y.ToString("F0") +
                       " 尺寸=" + rt.sizeDelta.x.ToString("F0") + "x" + rt.sizeDelta.y.ToString("F0"));

                bool active = comp != null && comp.gameObject.activeInHierarchy;
                string detail = "";
                if (tmp != null)
                {
                    var par = tmp.canvas;
                    detail = "　组件=" + (tmp.enabled ? "启用" : "★禁用★") +
                             " 物体=" + (tmp.gameObject.activeInHierarchy ? "启用" : "★禁用★") +
                             " alpha=" + tmp.alpha.ToString("F2") +
                             " 颜色=" + tmp.color.r.ToString("F0") + "," + tmp.color.g.ToString("F0") +
                             "," + tmp.color.b.ToString("F0") + "," + tmp.color.a.ToString("F2") +
                             " 字体=" + (tmp.font == null ? "★缺★" : tmp.font.name) +
                             " 画布=" + (par == null ? "★没有★" : par.name) +
                             " 字形数=" + tmp.textInfo.characterCount +
                             " 文字位=" + (tmp.rectTransform == null
                                 ? "无"
                                 : tmp.rectTransform.position.x.ToString("F0") + "," +
                                   tmp.rectTransform.position.y.ToString("F0") +
                                   " 文字尺寸=" + tmp.rectTransform.sizeDelta.x.ToString("F0") + "x" +
                                   tmp.rectTransform.sizeDelta.y.ToString("F0"));
                }

                return (active ? "显示中" : "★没显示★") + "　" + geo + "　" + body + detail;
            }
            catch (Exception e)
            {
                return "自检失败：" + e.Message;
            }
        }

        // ── 造 / 更新 / 收 ─────────────────────────────────────────

        /// <summary>
        /// 在 `parent` 下面给 `seat` 造四个数字。返回 null = 没造出来（调用方退回纯文字）。
        /// </summary>
                internal static object Create(Transform parent, int seat, int kind, bool dice, out string why)
        {
            why = null;
            if (parent == null) { why = "没有父节点"; return null; }
            if (_rnType == null) { why = "没抓到 RNumber 类型"; return null; }
            try
            {
                // 优先：克隆场上正在显示的原生数字（材质/Canvas/抖动组件/字体全是游戏装好的）。
                object rn = null;   // 克隆原生那条路已证伪：克隆体自检"显示中"但屏幕上一个像素都没有
                if (rn == null)
                {
                    rn = BuildOwn(parent, out why);   // 兜底：自己拼一个
                }
                if (rn == null) return null;
                var comp = rn as Component;
                var go = comp == null ? null : comp.gameObject;
                if (go != null)
                {
                    go.name = "CoopNumber_" + kind + (dice ? "_dice" : "_show");
                    var rt0 = go.GetComponent<RectTransform>();
                    if (rt0 != null) rt0.localScale = Vector3.one;
                }
                StyleNumber(rn);
                Init(rn, dice);
                if (_live.Contains(rn)) _live.Remove(rn);
                _live.Add(rn);
                if (dice)
                {
                    _dice.Add(rn);
                    _kindOf[rn] = kind;   // 只有"给骰子改的那一份"才进拦截名单
                }
                else
                {
                    _show.Add(rn);        // 显示份：骰子看不见、也不会被拦
                }
                return rn;
            }
            catch (Exception e)
            {
                why = e.Message;
                Why("造数字失败：" + e.Message);
            }
            return null;
        }
        /// <summary>
        /// 从场上正在显示的原生数字里克隆一个。原生那个是游戏自己装配出来的，
        /// 材质、Canvas、抖动组件、字体都齐；比自己拼可靠得多。
        /// </summary>
        private static object CloneLive(Transform parent, out string why)
        {
            why = null;
            GameObject src = null;
            try
            {
                var mgr = Manager();
                System.Collections.IList list = null;
                if (mgr != null)
                {
                    var f = mgr.GetType().GetField("allRNumbers", Any);
                    list = f == null ? null : f.GetValue(mgr) as System.Collections.IList;
                }
                if (list != null)
                {
                    foreach (var item in list)
                    {
                        var c = item as Component;
                        if (c == null) continue;
                        var g = c.gameObject;
                        if (g == null || !g.activeInHierarchy) continue;
                        var nm = g.name ?? "";
                        if (nm.StartsWith("CoopNumber", StringComparison.Ordinal)) continue;
                        if (_live.Contains(item)) continue;
                        var txt = NumberText(item) as TMPro.TMP_Text;
                        if (txt == null) continue;
                        src = g;
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                why = "找原生数字失败：" + e.Message;
            }
            if (src == null)
            {
                why = "场上没有正在显示的原生数字可克隆";
                return null;
            }
            try
            {
                var copy = UnityEngine.Object.Instantiate(src, parent, false);
                if (copy == null) { why = "Instantiate 返回空"; return null; }
                var rn = copy.GetComponent(_rnType);
                if (rn == null) { why = "克隆体上没有 RNumber 组件"; return null; }
                // 原生那份在自己的 Canvas 里靠 CanvasGroup 之类控制显隐，克隆过来可能带着
                // "不可见"的设置：统一掰正（只掰我们这份的影响面）。
                var cg = copy.GetComponent<CanvasGroup>();
                if (cg != null) { cg.alpha = 1f; cg.blocksRaycasts = false; }
                return rn;
            }
            catch (Exception e)
            {
                why = "克隆原生数字失败：" + e.Message;
                return null;
            }
        }
private static object BuildOwn(Transform parent, out string why)
        {
            why = null;
            if (parent == null) { why = "没有父节点"; return null; }
            if (_rnType == null) { why = "没抓到 RNumber 类型"; return null; }

            try
            {
                // 用面板里"确定能显示"的那套造法（CoopStyle.NewText）：面板上的标签、
                // "50 / 50" 都是它造的、屏幕上看得见；自己拼 GameObject 的版本自检全正常却不出画，
                // 不再研究为什么，直接用能显示的这套。
                var tmp = CoopStyle.NewText(
                    parent,
                    "CoopNumber_own",
                    "0",
                    34f,
                    new Color32(240, 236, 225, 255),
                    TMPro.TextAlignmentOptions.Center,
                    new Vector2(0f, 1f),
                    new Vector2(0f, 1f),
                    Vector2.zero,
                    new Vector2(140f, 40f));

                var go = tmp.gameObject;
                go.transform.localScale = Vector3.one;

                var rn = go.AddComponent(_rnType);
                if (rn == null) { why = "往物件上挂 RNumber 组件失败"; return null; }

                SetField(rn, "numberText", tmp);
                SetField(rn, "isActive", true);
                SetField(rn, "number", 0);

                // 原生要的东西一次补齐：抖动组件 + 紫色材质 + 原色/原材质。
                // 补齐之后"变紫、字抖、退选还原"全走原生代码，我们不再接管任何一段。
                // 不补抖动组件：补齐之后原生 EnterChooseMode 会把我们的字换成原生的紫色材质，
                // 字体图集对不上，字直接消失。进/退选由 PrefixEnterChoose/PrefixLeaveChoose 接管。

                // `SetNumberText()` 会先问 `IsDiceRNumber()`（内部遍历骰子列表），
                // 列表是空引用就会抛 —— 给它一个空列表。
                var fDices = _rnType.GetField("_rNumberDices", Any);
                if (fDices != null && fDices.GetValue(rn) == null)
                {
                    var empty = Activator.CreateInstance(fDices.FieldType);
                    if (empty != null) fDices.SetValue(rn, empty);
                }

                // 位置由 PlaceCell 统一摆（四等分贴底），这里不再动 RectTransform。
                tmp.ForceMeshUpdate();

                return rn;
            }
            catch (Exception e)
            {
                why = e.Message;
                return null;
            }
        }


        /// <summary>
        /// 把 RNumber 直接挂到一个**已经存在、确定能显示**的文字上（面板四行数字就是这么来的）。
        ///
        /// 之前是"另外造一个对象挂 RNumber"，那个对象的自检一切正常却一个像素都画不出来；
        /// 而同一画布下 `CoopStyle.NewText` 造的字一直显示正常。所以不再造第二个对象，
        /// 让 RNumber 借用这个能显示的文字：`numberText` 指过去，骰子改的就是它。
        /// </summary>
        internal static object AttachTo(TMPro.TMP_Text tmp, int kind, out string why)
        {
            why = null;
            if (tmp == null) { why = "没有可用的文字对象"; return null; }

            _kindForText[tmp] = kind;
            if (_rnType == null) { why = "没抓到 RNumber 类型"; return null; }

            try
            {
                var go = tmp.gameObject;
                var rn = go.AddComponent(_rnType);
                if (rn == null) { why = "挂 RNumber 组件失败"; return null; }

                SetField(rn, "numberText", tmp);
                SetField(rn, "isActive", true);
                SetField(rn, "number", 0);

                // `SetNumberText()` 会先问 `IsDiceRNumber()`（内部遍历骰子列表），空引用会抛。
                var fDices = _rnType.GetField("_rNumberDices", Any);
                if (fDices != null && fDices.GetValue(rn) == null)
                {
                    var empty = Activator.CreateInstance(fDices.FieldType);
                    if (empty != null) fDices.SetValue(rn, empty);
                }

                tmp.raycastTarget = false;

                // 原生进出选数都会碰 `_numberShakingEffects`（StartShaking/StopShaking 都没有空判断）。
                // 不补这个组件，只要有任意一条原生路径走到它，就是空引用 → 报错卡死。
                // 补上之后抖动也是真的（用户要的就是"和原生一样会抖"）。
                AttachShake(go, rn, tmp);

                if (_live.Contains(rn)) _live.Remove(rn);
                _live.Add(rn);
                if (!_dice.Contains(rn)) _dice.Add(rn);
                _kindOf[rn] = kind;

                return rn;
            }
            catch (Exception e)
            {
                why = e.Message;
                Why("把数字挂到面板文字上失败：" + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 调 `RNumber.Initialize(...)`。签名不知道类型（4 个参数），所以按参数个数找，
        /// 每个参数给"该类型的默认值"（值类型 0/false，引用类型 null）。
        /// 它内部会把 this 加进 `RollNumberManager.allRNumbers` —— 加了才可能被骰子选中。
        /// </summary>
        private static void Init(object rn, bool dice)
        {
            // 只有"可改份"才登记进可选名单：显示份要是也登记，骰子会看见两份一样的数，
            // 点中其中一份时另一份不动，看着像 bug。
            if (dice) EnsureListed(rn);

            StyleNumber(rn);
        }

        /// <summary>
        /// 用**面板同款**字体。面板上那些字能正常显示，就是因为走的是 `CoopStyle.Font()`；
        /// 之前用 `TMP_Settings.defaultFontAsset` 的那个字体（Biko_Bold SDF）造出来的字，
        /// 自检一切正常、屏幕上一个像素都没有。
        /// </summary>
        private static void UseCoopFont(TMPro.TMP_Text tmp)
        {
            try
            {
                var f = CoopStyle.Font();
                if (f != null)
                {
                    tmp.font = f;
                    tmp.fontSharedMaterial = f.material;
                }
            }
            catch (Exception e)
            {
                Why("设定字体失败：" + e.Message);
            }
        }

        /// <summary>我们自己造的文字要指定字体，否则 TMP 会抱怨没有 font asset。</summary>
        private static void UseDefaultFont(TMPro.TMP_Text tmp)
        {
            try
            {
                var f = TMPro.TMP_Settings.defaultFontAsset;
                if (f != null) tmp.font = f;
            }
            catch (Exception e)
            {
                Why("取 TMP 默认字体失败：" + e.Message);
            }
        }

        /// <summary>反射写字段（类型是游戏里的，编译期拿不到）。</summary>
        private static void SetField(object target, string name, object value)
        {
            if (target == null) return;
            try
            {
                var f = target.GetType().GetField(name, Any);
                if (f != null) f.SetValue(target, value);
            }
            catch (Exception e)
            {
                Why("写字段 " + name + " 失败：" + e.Message);
            }
        }

        /// <summary>把数字文字改成"跟正文一个调子"的样式：34 号、居中、墨色、不自动缩放。</summary>
        private static void StyleNumber(object rn)
        {
            try
            {
                var tmp = NumberText(rn) as TMPro.TMP_Text;
                if (tmp == null)
                {
                    Why("克隆出来的数字上没有 TMP 文字");
                    return;
                }

                float was = tmp.fontSize;
                tmp.enableAutoSizing = false;
                tmp.fontSize = 34f;
                tmp.alignment = TMPro.TextAlignmentOptions.Center;
                tmp.color = new Color32(240, 236, 225, 255);   // 跟面板正文一个墨色
                tmp.raycastTarget = false;
                _origMat[rn] = tmp.fontSharedMaterial;         // 退选时原样还回去

                // 克隆来的东西可能带着"隐藏"状态（禁用组件 / 没启用的物体 / alpha 0 / CanvasGroup 半透明）。
                // 一律掰正，否则文字画不出来 —— 真机日志里它是"显示中"却一个像素都没有。
                tmp.enabled = true;
                tmp.gameObject.SetActive(true);
                tmp.alpha = 1f;

                var cg = tmp.GetComponent<CanvasGroup>();
                if (cg != null) { cg.alpha = 1f; cg.blocksRaycasts = false; }

                // 文字节点自己可能还带着"原来在 HUD 上"的偏移/尺寸：把它拉满它的父节点，
                // 免得我们摆好了 RNumber 根节点、文字却画到屏幕外去。
                var trt = tmp.rectTransform;
                if (trt != null && trt.parent != null)
                {
                    trt.anchorMin = Vector2.zero;
                    trt.anchorMax = Vector2.one;
                    trt.offsetMin = Vector2.zero;
                    trt.offsetMax = Vector2.zero;
                    trt.localScale = Vector3.one;
                }

                tmp.ForceMeshUpdate();

                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 数字样式已改成 34 号墨色（原来是 " +
                                            was + " 号）");
            }
            catch (Exception e)
            {
                Why("改数字样式失败：" + e.Message);
            }
        }

        /// <summary>RNumber 上的那个 TMP 文字字段。</summary>
        private static object NumberText(object rn)
        {
            if (rn == null) return null;
            try
            {
                var f = rn.GetType().GetField("numberText", Any);
                return f == null ? null : f.GetValue(rn);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>保险：万一 Initialize 没把它加进名单，这里补一次（不加就永远选不中）。</summary>
        private static void EnsureListed(object rn)
        {
            try
            {
                var mgr = Manager();
                if (mgr == null) return;
                var f = mgr.GetType().GetField("allRNumbers", Any);
                var list = f?.GetValue(mgr) as IList;
                if (list == null) return;
                if (!list.Contains(rn))
                {
                    list.Add(rn);
                    DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 数字已登记进 allRNumbers（骰子能选中它了）");
                }
            }
            catch (Exception e)
            {
                Why("登记 allRNumbers 失败：" + e.Message);
            }
        }

        /// <summary>把某个数字标成"这是 P{seat} 的某某资源"，并把当前值写上去（本地不触发请求）。</summary>
        internal static void Bind(object rn, int seat, int kind, int value)
        {
            if (rn == null) return;

            if (kind >= 0)
            {
                var t = NumberText(rn) as TMPro.TMP_Text;
                if (t != null) _kindForText[t] = kind;

                int pending;
                if (_pending.TryGetValue(kind, out pending))
                {
                    if (pending == value)
                    {
                        // 新快照已经跟上了（对方那一端真的改成了）：待确认值达成，交回同步值。
                        _pending.Remove(kind);
                        _pendingAt.Remove(kind);
                    }
                    else
                    {
                    // 待确认值一直留到"新快照真的变成这个数"为止，不设超时。
                    // （超时会让这一格在几十秒后自己跳回旧值，看起来就是"闪回"；
                    //   而"等够 N 秒就自己走"是我们明令禁止的写法。）
                    SetValue(rn, pending);   // 等对方回报：这一格先按"我要的那个值"画
                    return;
                    }
                }
            }

            SetValue(rn, value);

            // 显示份：只写值，不登记归属（登记了就会被当成"骰子要改"的那一份拦下来）。
            if (!_dice.Contains(rn)) return;

            _kindOf[rn] = kind;
            _seat = seat;
        }

        /// <summary>只改显示，不当成"骰子要改"（`_applying` 期间 prefix 放行）。</summary>
        internal static void SetValue(object rn, int value)
        {
            if (rn == null || value < 0 || _rnSetRegular == null) return;
            try
            {
                _applying = true;
                _rnSetRegular.Invoke(rn, new object[] { value, true });
            }
            catch (Exception e)
            {
                Why("写数字失败：" + e.Message);
            }
            finally
            {
                _applying = false;
            }

            EnsureLooksRight(rn);

            // 数值改了不等于字变了：必须再刷一次文字（见 _rnSetText 的注释）。
            try
            {
                if (_rnSetText != null) _rnSetText.Invoke(rn, null);
            }
            catch (Exception e)
            {
                Why("刷数字文字失败：" + e.Message);
            }
        }

        /// <summary>换人 / 关页面：清掉归属，免得旧数字还挂着上一位的座位号。</summary>
        internal static void Unbind()
        {
            _show.Clear();
            _pending.Clear();   // 换了看的人：上一个座位的"待确认值"不能赖着不走
            _pendingAt.Clear();
            _seat = -1;

            // 注意：`_kindOf` / `_dice` 不清。数字对象是复用的（RNumber 挂在面板那行文字上），
            // 面板重建分支看到 `_resRn` 非空就不会再 `AttachTo` —— 这里一清，
            // 这四个数字就再也没人登记回来：认不出 = 骰子改了也不发请求，
            // 真机上的表现就是"关一次详情页再打开，数字就改不动了"。

            // 注意：现在每个数字就是面板自己的那行文字（AttachTo 直接挂在 `_resValue[i]` 上），
            // 这里一旦 SetActive(false)，整行就空白了。所以只清归属，不动显示。
            _live.Clear();
        }

        /// <summary>平时：显示份露出来、可改份藏起来。</summary>
        internal static void ShowAll()
        {
            SetDiceMode(false);
        }

        /// <summary>
        /// 骰子开界面时换成"可改份"（紫色那份站台，显示份让位，避免同一个位置叠两份数字）。
        /// 只在 `EnterChooseRNumberMod` 前置和面板刷新时按状态调，没有定时器。
        /// </summary>
        internal static void SetDiceMode(bool on)
        {
            // 每格只有一个数字，而且它就是面板那行文字本身：**永远亮着**。
            // （以前"显示份/可改份"两套的时候才需要藏一份，现在藏了就等于把整行抹掉。）
            for (int i = 0; i < _dice.Count; i++)
            {
                var m = _dice[i] as MonoBehaviour;
                if (m == null) continue;
                if (!m.gameObject.activeSelf) m.gameObject.SetActive(true);
            }
        }

        /// <summary>
        /// 现在是不是"骰子正在让人挑一个数字"那一刻。读原生字段，不猜、不计时。
        /// 拿不到管理器就返回 false（那就按平时显示）。
        /// </summary>
        /// <summary>
        /// 骰子已经开着选数界面、我们这才把数字造出来：登记进名单并**调原生** EnterChooseMode，
        /// 让它自己变紫、自己抖（抖动组件和紫色材质都补齐了，不需要我们再涂一遍）。
        /// </summary>
        internal static void EnterChooseIfChoosing()
        {
            try
            {
                if (!ChoosingNow()) return;

                SetDiceMode(true);

                var mgr = Manager();
                System.Collections.IList list = null;
                if (mgr != null)
                {
                    var f = mgr.GetType().GetField("allRNumbers", Any);
                    list = f == null ? null : f.GetValue(mgr) as System.Collections.IList;
                }

                int added = 0;
                int turned = 0;
                for (int i = 0; i < _dice.Count; i++)
                {
                    var rn = _dice[i];
                    if (rn == null) continue;

                    if (list != null && !list.Contains(rn))
                    {
                        list.Add(rn);
                        added++;
                    }

                    if (EnterNativeChoose(rn)) turned++;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 骰子已在选数 → 补登记 " + added +
                                            " 个，原生变紫 " + turned + " 个（共 " + _dice.Count + " 个可改数字）");
            }
            catch (Exception e)
            {
                Why("补登记选数失败：" + e.Message);
            }
        }

        /// <summary>调原生 `RNumber.EnterChooseMode()`（我们补了抖动组件，原生那段能跑通了）。</summary>
        private static bool EnterNativeChoose(object rn)
        {
            try
            {
                if (_rnEnterChoose == null && _rnType != null)
                {
                    _rnEnterChoose = _rnType.GetMethod("EnterChooseMode", Any, null, Type.EmptyTypes, null);
                }
                if (_rnEnterChoose == null) return false;

                _rnEnterChoose.Invoke(rn, null);
                return true;
            }
            catch (Exception e)
            {
                Why("原生变紫失败：" + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 把"可改份"四个数字都上成紫色（白字 + 紫色材质），跟原生 EnterChooseMode 一样。
        /// 用在"骰子已经开着选数界面时，才打开详情"这种顺序上。
        /// </summary>
        internal static void PaintDice()
        {
            for (int i = 0; i < _dice.Count; i++)
            {
                var rn = _dice[i];
                if (rn == null) continue;

                try
                {
                    var tmp = NumberText(rn) as TMPro.TMP_Text;
                    if (tmp == null) continue;

                    tmp.color = Color.white;
                    var mat = PurpleMaterial();
                    if (mat != null) tmp.fontSharedMaterial = mat;
                }
                catch (Exception e)
                {
                    Why("变紫失败：" + e.Message);
                }
            }
        }

        /// <summary>管理器这会儿到底在不在（地图界面上时有时无）。</summary>
        internal static bool ManagerAlive()
        {
            return Manager() != null;
        }

        internal static bool ChoosingNow()
        {
            try
            {
                var mgr = Manager();
                if (mgr == null) return false;

                // 它是**属性**（IL 里是 get_isInChoosingNumberMode + <...>k__BackingField），
                // 按字段名取会永远拿到 null —— 之前就是这个原因，导致"选数中"一次都没判中。
                var t = mgr.GetType();
                var pi = t.GetProperty("isInChoosingNumberMode",
                                       BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (pi != null)
                {
                    var pv = pi.GetValue(mgr, null);
                    return pv is bool && (bool)pv;
                }

                var fi = t.GetField("isInChoosingNumberMode", Any)
                         ?? t.GetField("<isInChoosingNumberMode>k__BackingField", Any);
                object v = fi == null ? null : fi.GetValue(mgr);
                return v is bool && (bool)v;
            }
            catch
            {
                return false;
            }
        }

        private static object Manager()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return null;
                Type t = null;
                foreach (var x in asm.GetTypes())
                {
                    if (x != null && string.Equals(x.Name, "RollNumberManager", StringComparison.Ordinal))
                    {
                        t = x;
                        break;
                    }
                }
                if (t == null) return null;

                var pi = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (pi != null) return pi.GetValue(null, null);
                var fi = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                return fi?.GetValue(null);
            }
            catch { return null; }
        }

        /// <summary>
        /// 从管理器上按字段名拿预制体。字段类型是 **RNumber（组件）**，不是 GameObject ——
        /// 这里写成 `as GameObject` 会永远 null（踩过一次）。
        /// </summary>
        private static GameObject PrefabOf(object mgr, string field)
        {
            try
            {
                var f = mgr.GetType().GetField(field, Any);
                if (f == null) return null;
                object raw = f.GetValue(mgr);
                var comp = raw as Component;
                if (comp != null) return comp.gameObject;
                return raw as GameObject;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 场景里现成的一个 RNumber（HUD 上的血量数字之类）。地图界面没有 RollNumberManager，
        /// 但屏幕上一定有数字 —— 克隆一个过来，长得跟原生一模一样。
        /// </summary>
        private static GameObject LiveTemplate()
        {
            try
            {
                var all = UnityEngine.Resources.FindObjectsOfTypeAll(_rnType);
                if (all == null) return null;
                for (int i = 0; i < all.Length; i++)
                {
                    var c = all[i] as Component;
                    if (c == null || c.gameObject == null) continue;
                    if (string.Equals(c.gameObject.name, "CoopRNumber", StringComparison.Ordinal)) continue;
                    return c.gameObject;
                }
            }
            catch
            {
                // 拿不到就退回纯文字，不打警告（Why 只留第一条，别把真正的失败原因挤掉）
            }
            return null;
        }

        /// <summary>
        /// 把面板上这些数字登记进 `allRNumbers`。**只在骰子真要开界面那一刻调**
        /// （挂 `EnterChooseRNumberMod` 前置），不轮询：地图界面里 manager 可能还不存在，早登记也没用。
        /// </summary>
        private static void RegisterPrefix()
        {
            try
            {
                var mgr = Manager();
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 骰子开选数界面：管理器=" +
                                            (mgr == null ? "没拿到" : "在") +
                                            "，我们造的可改数字 " + _dice.Count + " 个");
                if (mgr == null) return;

                var f = mgr.GetType().GetField("allRNumbers", Any);
                if (f == null) return;
                var list = f.GetValue(mgr) as System.Collections.IList;
                if (list == null) return;

                SetDiceMode(true);

                int added = 0;
                foreach (var rn in _dice)
                {
                    if (rn == null || list.Contains(rn)) continue;
                    list.Add(rn);
                    added++;
                }
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 骰子开选数界面 → 可选名单里共 " +
                                            list.Count + " 个数字，本次新登记 " + added +
                                            " 个；面板上 " + _dice.Count + " 个已摆出来");
            }
            catch (Exception e)
            {
                Why("登记 allRNumbers 失败：" + e.Message);
            }
        }

        /// <summary>
        /// 数字变紫：原生 EnterChooseMode 对我们自造的数字只做两件事（文字刷白 + 换紫色材质），
        /// 抽动效果我们没有组件，所以整段替掉。
        /// </summary>
        private static bool PrefixEnterChoose(object __instance)
        {
            try
            {
                if (__instance != null)
                {
                    DiceCoopPlugin.Log?.LogInfo(_kindOf.ContainsKey(__instance)
                        ? "[Coop][队友] 骰子进入选数：面板数字已变紫"
                        : "[Coop][队友] 骰子进入选数：一个原生数字");
                }
            }
            catch { }
            return PrefixEnterChooseCore(__instance);
        }

        /// <summary>
        /// 原生 `EnterChooseMode` 跑完之后收个尾：把我们自己那些数字的字体材质换回来、颜色留紫。
        /// （换材质那一步是原生用来"变紫"的，但我们的字不在它那张图集里，照抄会看不见。）
        /// </summary>
        private static void PostfixEnterChoose(object __instance)
        {
            if (__instance == null || !IsOurs(__instance)) return;

            try
            {
                var tmp = NumberText(__instance) as TMPro.TMP_Text;
                if (tmp == null) return;

                var f = CoopStyle.Font();
                if (f != null && f.material != null) tmp.fontSharedMaterial = f.material;
                tmp.color = new Color32(198, 120, 255, 255);
            }
            catch (Exception e)
            {
                Why("选数收尾失败：" + e.Message);
            }
        }

        /// <summary>
        /// 这个数字是不是我们面板上的。认得出就把归属补回 `_kindOf`。
        /// （`_kindOf` 会被 `Unbind` 清空，但文字对象还是原来那个，从它认回来最稳。）
        /// </summary>
        private static bool IsOurs(object rn)
        {
            if (rn == null) return false;
            if (_kindOf.ContainsKey(rn)) return true;

            var t = NumberText(rn) as TMPro.TMP_Text;
            if (t != null && _kindForText.ContainsKey(t))
            {
                _kindOf[rn] = _kindForText[t];
                return true;
            }

            return false;
        }

        /// <summary>
        /// 把面板数字的外观强制摆正：字、颜色、字体材质、可见性。
        /// 为什么需要：改过一次以后，原生那条路（退选、改数动画）会把这几个数字的
        /// 材质/颜色/可见性改掉，我们这边就"四个数字一起不见"。与其追是哪条路弄的，
        /// 不如每次刷新都摆正一次。
        /// </summary>
        /// <summary>回报到了（或请求没发出去）：清掉"待确认值"，这一格恢复按同步状态画。</summary>
        internal static void ClearPending(int seat, int kind)
        {
            // 只清"我正在看的那一位"的回报：P3 的回报不该清掉 P5 的待确认值。
            if (seat >= 0 && _seat >= 0 && seat != _seat) return;

            _pending.Remove(kind);
            _pendingAt.Remove(kind);
        }

        internal static void EnsureLooksRight(object rn)
        {
            try
            {
                var tmp = NumberText(rn) as TMPro.TMP_Text;
                if (tmp == null) return;

                if (!tmp.gameObject.activeSelf) tmp.gameObject.SetActive(true);
                if (!tmp.enabled) tmp.enabled = true;
                if (tmp.color.a < 0.99f)
                {
                    Color c = tmp.color;
                    tmp.color = new Color(c.r, c.g, c.b, 1f);
                }

                Material m;
                Material want = _origMat.TryGetValue(rn, out m) && m != null ? m : null;
                if (want == null)
                {
                    var f = CoopStyle.Font();
                    want = f == null ? null : f.material;
                }
                if (want != null && tmp.fontSharedMaterial != want) tmp.fontSharedMaterial = want;

                var fNum = _rnType == null ? null : _rnType.GetField("number", Any);
                if (fNum != null)
                {
                    string wantText = ((int)fNum.GetValue(rn)).ToString();
                    if (tmp.text != wantText) tmp.text = wantText;
                }
            }
            catch { }
        }

        private static bool PrefixEnterChooseCore(object __instance)
        {
            if (__instance == null) return true;

            bool ours = IsOurs(__instance);

            // 抖动组件齐全 -> 原样交给原生（我们造的数字也已经补齐，所以这条对两边都成立）
            if (!ShakeMissing(__instance)) return true;

            try
            {
                // 原生会先问"这个数字能不能被选"，我们自己顶替时照样问一遍
                if (!ours && !SelectedValid(__instance)) return false;

                var tmp = NumberText(__instance) as TMPro.TMP_Text;
                if (tmp != null)
                {
                    // 只改颜色：换紫色材质会把字换到另一张图集上，字体对不上就看不见了
                    tmp.color = new Color32(198, 120, 255, 255);
                }
            }
            catch (Exception e)
            {
                Why("变紫失败：" + e.Message);
            }

            return false;
        }

        /// <summary>
        /// 鼠标落在我们哪一行的矩形里，就把"最近的那个数字"换成我们这一行的。
        /// 原生是按世界坐标距离算的，我们这四个在 overlay 画布上，距离永远不达标。
        /// </summary>
        /// <summary>
        /// 面板数字的字永远等于它的 `number` 字段。
        /// 原生改数动画会临时把文字清空/换材质；我们拦下了真正的写入，所以
        /// `number` 没变，这里把字和字体材质一起还原，避免动画期间"数字消失"。
        /// </summary>
        private static void PostfixNumberText(object __instance)
        {
            if (__instance == null || !IsOurs(__instance)) return;

            try
            {
                var tmp = NumberText(__instance) as TMPro.TMP_Text;
                if (tmp == null) return;

                var fNum = _rnType.GetField("number", Any);
                if (fNum == null) return;

                int n = (int)fNum.GetValue(__instance);
                string want = n.ToString();
                if (tmp.text != want) tmp.text = want;

                // 选数界面开着的时候一直是紫色（原生每写一次文字就把颜色刷回墨色，
                // 真机表现就是"偶尔不变紫"，用户 m04140）。
                if (ChoosingNow()) tmp.color = new Color32(198, 120, 255, 255);

                Material m;
                if (_origMat.TryGetValue(__instance, out m) && m != null)
                {
                    if (tmp.fontSharedMaterial != m) tmp.fontSharedMaterial = m;
                }
                else
                {
                    var f = CoopStyle.Font();
                    if (f != null && f.material != null && tmp.fontSharedMaterial != f.material)
                        tmp.fontSharedMaterial = f.material;
                }
            }
            catch (Exception e)
            {
                Why("还原数字文字失败：" + e.Message);
            }
        }

        private static FieldInfo _fHighLight;

        private static void PostfixHighLight(object __instance)
        {
            if (__instance == null || !ChoosingNow()) return;

            try
            {
                if (_fHighLight == null)
                    _fHighLight = __instance.GetType().GetField("_highLightRNumber", Any);
                if (_fHighLight == null) return;

                Vector2 mouse = Input.mousePosition;
                foreach (var rn in _dice)
                {
                    var tmp = NumberText(rn) as TMPro.TMP_Text;
                    if (tmp == null || tmp.rectTransform == null) continue;
                    if (!tmp.gameObject.activeInHierarchy) continue;
                    if (!RectTransformUtility.RectangleContainsScreenPoint(tmp.rectTransform, mouse, null)) continue;

                    var fieldType = _fHighLight.FieldType;
                    if (fieldType.IsGenericType && fieldType.GetGenericArguments().Length == 2)
                    {
                        object tuple = Activator.CreateInstance(fieldType, new object[] { true, rn });
                        _fHighLight.SetValue(__instance, tuple);
                    }
                    return;
                }
            }
            catch (Exception e)
            {
                Why("选数命中判定失败：" + e.Message);
            }
        }

        /// <summary>
        /// 我们造的数字：把"它在屏幕上的位置"换算成世界坐标当作中心点。
        /// 原生是拿这个中心点和鼠标世界坐标比距离的；不给它换算，我们的数字在画布坐标系里，
        /// 距离永远极大 —— 既不会变紫抖动，也点不中。
        /// </summary>
        private static void PostfixCenterPos(object __instance, ref Vector3 __result)
        {
            if (__instance == null || !IsOurs(__instance)) return;

            try
            {
                var tmp = NumberText(__instance) as TMPro.TMP_Text;
                if (tmp == null || tmp.rectTransform == null) return;

                var cam = Camera.main;
                if (cam == null) return;

                Vector3 screen = RectTransformUtility.WorldToScreenPoint(null, tmp.rectTransform.position);
                float depth = cam.ScreenToWorldPoint(Input.mousePosition).z;
                __result = cam.ScreenToWorldPoint(new Vector3(screen.x, screen.y, depth));
            }
            catch (Exception e)
            {
                Why("换算选数距离失败：" + e.Message);
            }
        }

        private static bool PrefixLeaveChoose(object __instance)
        {
            if (__instance == null) return true;

            bool ours = IsOurs(__instance);
            if (!ShakeMissing(__instance)) return true;            // 抖动组件在 → 原生自己会还原，走原生

            try
            {
                var tmp = NumberText(__instance) as TMPro.TMP_Text;
                if (tmp != null)
                {
                    if (ours)
                    {
                        tmp.color = new Color32(240, 236, 225, 255);
                        Material m;
                        if (_origMat.TryGetValue(__instance, out m)) tmp.fontSharedMaterial = m;
                    }
                    else
                    {
                        var fColor = _rnType.GetField("oriColor", Any);
                        if (fColor != null) tmp.color = (Color)fColor.GetValue(__instance);

                        var fMat = _rnType.GetField("_originalMaterial", Any);
                        if (fMat != null) tmp.fontSharedMaterial = fMat.GetValue(__instance) as Material;
                    }
                }
            }
            catch (Exception e)
            {
                Why("退出选数还原颜色失败：" + e.Message);
            }

            return false;
        }

        private static FieldInfo _fShake;
        private static bool _fShakeTried;
        private static System.Reflection.MethodInfo _rnEnterChoose;
        private static Type _shakeType;
        private static System.Reflection.MethodInfo _shakeInit;

        /// <summary>
        /// 给自造的数字补上原生件：`_numberShakingEffects`（抖动）+ `purpleMaterial`（变紫用的材质）
        /// + `oriColor` / `_originalMaterial`（退选时还原）。缺一样原生那两段就会空引用或变没字。
        /// </summary>
        private static Type FindTypeByName(string simpleName)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return null;
                foreach (var t in asm.GetTypes())
                {
                    if (t != null && string.Equals(t.Name, simpleName, StringComparison.Ordinal)) return t;
                }
            }
            catch (Exception e)
            {
                Why("找类型 " + simpleName + " 失败：" + e.Message);
            }
            return null;
        }

        private static void AttachShake(GameObject go, object rn, TMPro.TMP_Text tmp)
        {
            try
            {
                if (_shakeType == null)
                {
                    var st = FindTypeByName("NumberShakingEffects");
                    if (st != null)
                    {
                        _shakeType = st;
                        _shakeInit = st.GetMethod("Initialize", Any, null, Type.EmptyTypes, null);
                    }
                }

                if (_shakeType != null)
                {
                    var shake = go.AddComponent(_shakeType);
                    if (shake != null)
                    {
                        if (_shakeInit != null) _shakeInit.Invoke(shake, null);   // 让它抓住 numberText
                        SetField(rn, "_numberShakingEffects", shake);
                    }
                }

                var fPurple = _rnType.GetField("purpleMaterial", Any);
                var mat = PurpleMaterial();
                if (fPurple != null && mat != null) fPurple.SetValue(rn, mat);

                var fOri = _rnType.GetField("oriColor", Any);
                if (fOri != null) fOri.SetValue(rn, tmp.color);

                var fOrig = _rnType.GetField("_originalMaterial", Any);
                if (fOrig != null) fOrig.SetValue(rn, tmp.fontSharedMaterial);

                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 数字补齐原生件：抖动=" +
                    (ShakeMissing(rn) ? "★没有★" : "有") +
                    "　紫色材质=" + (fPurple == null ? "★没有这个字段★" :
                        (fPurple.GetValue(rn) == null ? "★没抄到★" : "有")));
            }
            catch (Exception e)
            {
                Why("补原生件失败：" + e.Message);
            }
        }

        /// <summary>
        /// 原生 <c>EnterChooseMode</c> 里 <c>_numberShakingEffects.StartShaking()</c> 没有空判断，
        /// 缺这个组件就会抛空引用（真机已见：按至尊骰直接弹红字）。
        /// 缺就说缺，由我们顶替，别让它进那个原方法。
        /// </summary>
        private static bool ShakeMissing(object rn)
        {
            try
            {
                if (!_fShakeTried)
                {
                    _fShakeTried = true;
                    _fShake = _rnType.GetField("_numberShakingEffects", Any);
                }

                // 字段没抓到，不能当成"组件在"：字段名一旦对不上，原生那句
            // `_numberShakingEffects.StartShaking()` 没有空判断，会直接空引用（真机已见红字）。
            if (_fShake == null) return true;
                return _fShake.GetValue(rn) == null;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>原生那套「这个数字能不能被选」的委托。拿不到就当能选。</summary>
        private static bool SelectedValid(object rn)
        {
            try
            {
                var mgr = Manager();
                if (mgr == null) return true;

                var f = mgr.GetType().GetField("IsSelectedRNumberValidOption", Any);
                if (f == null) return true;

                var del = f.GetValue(mgr) as Delegate;
                if (del == null) return true;

                object r = del.DynamicInvoke(new object[] { rn });
                return r is bool b && b;
            }
            catch
            {
                return true;
            }
        }

        private static Material _purple;
        private static bool _purpleTried;

        /// <summary>从场上任何一个现成的 RNumber 上抄一份紫色材质。</summary>
        private static Material PurpleMaterial()
        {
            if (_purpleTried) return _purple;
            _purpleTried = true;

            try
            {
                var f = _rnType.GetField("purpleMaterial", Any);
                if (f == null) return null;

                var all = Resources.FindObjectsOfTypeAll(_rnType);
                for (int i = 0; i < all.Length; i++)
                {
                    var m = f.GetValue(all[i]) as Material;
                    if (m != null) { _purple = m; break; }
                }
            }
            catch (Exception e)
            {
                Why("抄紫色材质失败：" + e.Message);
            }

            return _purple;
        }

        private static void Why(string s)
        {
            if (_warned) return;
            _warned = true;
            DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 数字做不成，退回纯文字：" + s);
        }
    }
}
