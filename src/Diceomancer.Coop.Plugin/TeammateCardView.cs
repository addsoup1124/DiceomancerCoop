using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 用游戏自己的卡牌来显示一张卡（图鉴就是这么干的）：把场上的一张真卡牌克隆一份，
    /// 然后用它自己的 <c>SetByCardInfo(CardInfo)</c> 把名字/卡面/说明/词条全部刷出来。
    ///
    /// 为什么不用逐个 setter：IL 实证 <c>Card.CardBase::SetByCardInfo</c> 才是"从数据刷一张卡"的正门
    /// （它自己会 GetCardSoByName → 设 _linkedCardSo → SetCardVisual → AddCardEffectToCard →
    /// AddKeywordToCard → set_CardName → UpdateNumberTextInDescriptionAndRNumberPosition）。
    /// 只调四个 setter 的话 effectBases 还是源卡的那套，说明文字和"耗竭/增幅 N"这类词条会串味。
    /// </summary>
    internal static class TeammateCardView
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static bool _probed;
        private static Type _cardBaseType;
        private static Type _cardSoType;
        private static Type _cardInfoType;
        private static FieldInfo _fLinkedSo;
        private static FieldInfo _fSoName;
        private static FieldInfo _fCardInfo;
        private static PropertyInfo _pCardInfo;
        private static FieldInfo _fDescTmp;
        private static MethodInfo _mSetByInfo;
        private static MethodInfo _mArt;
        private static MethodInfo _mName;
        private static MethodInfo _mDesc;
        private static Type _cardDataManager;
        private static MethodInfo _mGetCardSo;
        private static object _manager;

        // 词条（"耗竭""增幅 N"…）：走游戏自己的 CardKeyWordUtil，拿到的就是 tooltip 上那两句
        private static Type _cardKeywordType;
        private static Type _kwInfoType;
        private static Type _keywordUtilType;
        private static FieldInfo _fKeywords;
        private static FieldInfo _fCardKeywordName;
        private static FieldInfo _fKwInfoName;
        private static FieldInfo _fKwInfos;
        private static FieldInfo _fTipName;
        private static FieldInfo _fTipContent;
        private static MethodInfo _mKeyTip;

        private static readonly Dictionary<string, List<KeyValuePair<string, string>>> _kwCache =
            new Dictionary<string, List<KeyValuePair<string, string>>>();

        private static readonly Dictionary<string, string> _descCache = new Dictionary<string, string>();
        private static readonly HashSet<object> _ours = new HashSet<object>();

        private static void Probe()
        {
            if (_probed) return;
            _probed = true;
            try
            {
                _cardBaseType = FindType("Card.CardBase");
                if (_cardBaseType == null) { Why("找不到 Card.CardBase"); return; }

                _cardSoType = FindType("Card.CardSo");
                _cardInfoType = FindType("Card.CardInfo");

                _fLinkedSo = _cardBaseType.GetField("_linkedCardSo", Any);
                _fDescTmp = _cardBaseType.GetField("cardDescriptionTMP", Any);
                _mArt = _cardBaseType.GetMethod("SetArtRelatedByCardSo", Any, null, Type.EmptyTypes, null);
                _mName = _cardBaseType.GetMethod("SetCardNameTMP", Any, null, new[] { typeof(string) }, null);
                _mDesc = _cardBaseType.GetMethod("SetCardDescriptionByEffectDescription", Any, null, Type.EmptyTypes, null);
                if (_cardInfoType != null)
                {
                    _mSetByInfo = _cardBaseType.GetMethod("SetByCardInfo", Any, null, new[] { _cardInfoType }, null);
                    if (_mSetByInfo == null) Why("没有 SetByCardInfo(CardInfo)");
                }
                else Why("找不到 Card.CardInfo");

                if (_cardSoType != null)
                {
                    _fSoName = _cardSoType.GetField("cardName", Any);
                    _fCardInfo = _cardSoType.GetField("cardInfo", Any);
                    _pCardInfo = _cardSoType.GetProperty("CardInfo", Any);
                }

                // 词条：CardKeyword 是运行期挂在卡上的那个对象，它的名字/说明都由 CardKeyWordUtil 出
                _cardKeywordType = FindType("Keyword.CardKeyword");
                _kwInfoType = FindType("Keyword.CardKeyWordInfo");
                _keywordUtilType = FindType("Keyword.CardKeyWordUtil");
                if (_cardBaseType != null) _fKeywords = _cardBaseType.GetField("CardKeywords", Any);
                if (_cardInfoType != null) _fKwInfos = _cardInfoType.GetField("cardKeyWordInfos", Any);
                if (_kwInfoType != null) _fKwInfoName = _kwInfoType.GetField("keywordName", Any);
                if (_cardKeywordType != null)
                {
                    _fCardKeywordName = _cardKeywordType.GetField("KeywordName", Any);
                    if (_keywordUtilType != null)
                    {
                        _mKeyTip = _keywordUtilType.GetMethod("GetTooltipInfoFromCardKeyWord",
                                                              BindingFlags.Static | BindingFlags.Public |
                                                              BindingFlags.NonPublic,
                                                              null, new[] { _cardKeywordType }, null);
                    }
                }
                var tipType = FindType("UI.Tooltip.TooltipInfo");
                if (tipType != null)
                {
                    _fTipName = tipType.GetField("tooltipName", Any);
                    _fTipContent = tipType.GetField("content", Any);
                }

                _cardDataManager = FindType("GameData.CardDataManager");
                if (_cardDataManager != null)
                {
                    _mGetCardSo = _cardDataManager.GetMethod("GetCardSoByName", Any);
                }
                else Why("找不到 GameData.CardDataManager");
            }
            catch (Exception e) { Why("probe:" + e.Message); }
        }

        internal static GameObject Build(Transform parent, string cardName, Vector2 pos, Vector2 size)
        {
            Probe();
            if (parent == null || _cardBaseType == null || string.IsNullOrEmpty(cardName)) return null;

            try
            {
                Behaviour card = null;
                var clone = Spawn(cardName, out card, false);
                if (clone == null) return null;

                clone.name = "NativeCard";
                var rt = clone.GetComponent<RectTransform>();
                if (rt == null) rt = clone.AddComponent<RectTransform>();
                rt.SetParent(parent, false);
                rt.anchorMin = new Vector2(0.5f, 0.5f);
                rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.anchoredPosition = pos;
                rt.sizeDelta = size;
                rt.localScale = Vector3.one;

                clone.SetActive(true);
                try
                {
                    foreach (var g in clone.GetComponentsInChildren<UnityEngine.UI.Graphic>(true)) g.raycastTarget = false;
                    var cg = clone.GetComponent<CanvasGroup>();
                    if (cg == null) cg = clone.AddComponent<CanvasGroup>();
                    cg.alpha = 1f;
                }
                catch (Exception e) { Why("收尾:" + e.Message); }
                return clone;
            }
            catch (Exception e)
            {
                Why("build:" + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 这张卡的说明文字（原生拼接出来的，带 "&lt;br&gt;" 和颜色标记，显示时直接用 TMP 渲染）。
        /// 拿不到就返回 null，调用方退回查表/占位文字。结果按卡名缓存。
        /// </summary>
        // ── 原生 tooltip 预制体（用户 m02038：词条别自己写文本，照原生的来） ──
        // 游戏里悬停词条弹出来的那一块，本身就是 UI.Tooltip.TooltipSystem 的一个 TooltipBuilder：
        // 内容由 Keyword.CardKeyWordUtil.GetTooltipInfoFromCardKeyWord 给出（名字 + 图标 + 彩色数字 +
        // 加粗 + 圆角底板全在里面）。这里直接实例化游戏自己那份预制体，填进去就是原样。
        private static Type _tipSysType;
        private static Type _tipBuilderType;
        private static System.Reflection.FieldInfo _fTipInstance;
        private static System.Reflection.FieldInfo _fTipBuilderPrefab;
        private static System.Reflection.FieldInfo _fTipWidth;
        private static System.Reflection.FieldInfo _fTipDetails;
        private static System.Reflection.MethodInfo _mSetupTip;
        private static System.Reflection.FieldInfo _fTipIcon;
        private static System.Reflection.FieldInfo _fTipFrame;
        private static System.Reflection.FieldInfo _fTipTitle;
        private static System.Reflection.FieldInfo _fNameTmp;
        private static readonly System.Collections.Generic.Dictionary<string, string> _names
            = new System.Collections.Generic.Dictionary<string, string>();
        private static System.Reflection.FieldInfo _fTipIconImage;
        private static Type _tipInfoType;
        private static bool _tipProbed;
        private static bool _tipOk;

        private static bool ProbeTips()
        {
            if (_tipProbed) return _tipOk;
            _tipProbed = true;
            try
            {
                var asm = _cardBaseType != null ? _cardBaseType.Assembly : typeof(DiceCoopPlugin).Assembly;
                _tipSysType = asm.GetType("UI.Tooltip.TooltipSystem");
                _tipBuilderType = asm.GetType("UI.Tooltip.TooltipBuilder");
                if (_tipSysType == null || _tipBuilderType == null) { Why("原生词条：找不到 TooltipSystem/TooltipBuilder"); return false; }

                _fTipInstance = _tipSysType.GetField("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                _fTipBuilderPrefab = _tipSysType.GetField("tooltipBuilder", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                _fTipWidth = _tipSysType.GetField("TooltipWidth", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                _fTipDetails = _tipBuilderType.GetField("details", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                _fTipFrame = _tipBuilderType.GetField("frame", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                _fNameTmp = _cardBaseType.GetField("cardNameTextMeshPro",
                                                   BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                _fTipTitle = _tipBuilderType.GetField("title", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                _fTipIconImage = _tipBuilderType.GetField("icon", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                var tipInfoType = asm.GetType("UI.Tooltip.TooltipInfo");
                _tipInfoType = tipInfoType;
                if (tipInfoType != null)
                    _fTipIcon = tipInfoType.GetField("tooltipIcon", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                _mSetupTip = _tipBuilderType.GetMethod("SetupTooltip", BindingFlags.Public | BindingFlags.Instance, null,
                                                       new Type[] { asm.GetType("UI.Tooltip.TooltipInfo") }, null);
                if (_mSetupTip == null) _mSetupTip = _tipBuilderType.GetMethod("SetupTooltip", BindingFlags.Public | BindingFlags.Instance);

                _tipOk = _fTipInstance != null && _fTipBuilderPrefab != null && _mSetupTip != null && _mKeyTip != null;
                if (!_tipOk)
                {
                    Why("原生词条：字段没找全 Instance=" + (_fTipInstance != null)
                        + " 预制体=" + (_fTipBuilderPrefab != null)
                        + " SetupTooltip=" + (_mSetupTip != null)
                        + " 词条信息=" + (_mKeyTip != null));
                }
            }
            catch (Exception e) { Why("原生词条：反射出错 " + e.GetType().Name + " " + e.Message); }
            return _tipOk;
        }


        private static UnityEngine.Sprite _frameSprite;
        private static bool _frameProbed;

        /// <summary>
        /// 原生 tooltip 那块牌子的底图（<c>UI.Tooltip.TooltipBuilder.frame</c> 的 sprite）。
        /// 用户 m02266：词条块要跟原生一样有边框纹路，所以直接借它的图，不自绘圆角块。
        /// </summary>
        internal static UnityEngine.Sprite TipFrameSprite(out UnityEngine.UI.Image.Type type, out float ppm)
        {
            type = UnityEngine.UI.Image.Type.Sliced;
            ppm = 1f;
            try
            {
                if (!_frameProbed || _frameSprite == null)
                {
                    _frameProbed = true;
                    if (!ProbeTips()) return null;
                    var sys = _fTipInstance.GetValue(null);
                    if (sys == null) return null;
                    var prf = _fTipBuilderPrefab.GetValue(sys) as Component;
                    if (prf == null || _fTipFrame == null) return null;
                    // 字段 frame 的类型是 RectTransform（不是 Image），得从它身上取图。
                    var frameRt = _fTipFrame.GetValue(prf) as UnityEngine.RectTransform;
                    var img = frameRt != null
                        ? frameRt.GetComponent<UnityEngine.UI.Image>()
                        : (_fTipFrame.GetValue(prf) as UnityEngine.UI.Image);
                    if (img == null) return null;
                    _frameSprite = img.sprite;
                    type = img.type;
                    ppm = img.pixelsPerUnitMultiplier;
                }
            }
            catch (Exception e) { Why("原生词条底图:" + e.Message); }
            return _frameSprite;
        }

        private static readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<UnityEngine.Sprite>> _kwIcons
            = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<UnityEngine.Sprite>>();


        /// <summary>
        /// 这张卡在游戏里显示的名字（就是卡面上印的那串字）。
        ///
        /// IL 实证 `CardBase::SetCardNameTMP`：查 `CardName` 表得 `_cardName` 的译文；
        /// 若 `cardUpgradeInfo.isUpgraded`：`specialUpgradedCardName` 非空就用它再查一次，
        /// 否则译文后面拼一个 "+"。所以别自己拼表名/加号 —— Spawn 一张真卡读它的
        /// `cardNameTextMeshPro.text`，得到的就是游戏自己那串字。
        /// 取不到返回 null（调用方自己退回查表/内部名）。
        /// </summary>
        internal static string NameOf(string cardName)
        {
            if (string.IsNullOrEmpty(cardName)) return null;
            string hit;
            if (_names.TryGetValue(cardName, out hit)) return hit;

            string result = null;
            Behaviour card = null;
            var go = Spawn(cardName, out card);
            try
            {
                if (go != null && card != null && _fNameTmp != null)
                {
                    var tmp = _fNameTmp.GetValue(card) as TMPro.TMP_Text;
                    if (tmp != null)
                    {
                        var text = tmp.text;
                        if (!string.IsNullOrEmpty(text) && text.Trim().Length > 0) result = text.Trim();
                    }
                }
            }
            catch (Exception e) { Why("读卡名出错：" + e.GetType().Name + " " + e.Message); }
            finally
            {
                if (go != null) { try { UnityEngine.Object.Destroy(go); } catch { } }
            }

            if (!string.IsNullOrEmpty(result)) _names[cardName] = result;
            return result;
        }

        /// <summary>
        /// 和 <see cref="Keywords"/> 一一对应的词条小图标（`TooltipInfo.tooltipIcon`）。
        /// 原生牌子左上角那个小图就是它；取不到就是 null，调用方别硬塞。
        /// </summary>
        internal static System.Collections.Generic.List<UnityEngine.Sprite> KeywordIcons(string cardName)
        {
            var list = new System.Collections.Generic.List<UnityEngine.Sprite>();
            if (string.IsNullOrEmpty(cardName)) return list;
            System.Collections.Generic.List<UnityEngine.Sprite> cached;
            if (_kwIcons.TryGetValue(cardName, out cached)) return cached;

            try
            {
                Probe();
                if (_cardBaseType != null && _fKeywords != null)
                {
                    Behaviour card = null;
                    var go = Spawn(cardName, out card);
                    if (go != null)
                    {
                        try
                        {
                            var rt = go.GetComponent<RectTransform>();
                            if (rt != null) rt.anchoredPosition = new Vector2(100000f, 100000f);
                            var raw = _fKeywords.GetValue(card) as System.Collections.IEnumerable;
                            if (raw != null)
                            {
                                foreach (var item in raw)
                                {
                                    if (item == null) continue;
                                    UnityEngine.Sprite sp = null;
                                    try
                                    {
                                        var tip = _mKeyTip != null ? _mKeyTip.Invoke(null, new[] { item }) : null;
                                        if (tip != null && _fTipIcon != null) sp = _fTipIcon.GetValue(tip) as UnityEngine.Sprite;
                                    }
                                    catch (Exception e) { Why("取词条图标:" + e.Message); }
                                    list.Add(sp);
                                }
                            }
                        }
                        finally { UnityEngine.Object.Destroy(go); }
                    }
                }
            }
            catch (Exception e) { Why("KeywordIcons:" + e.Message); }

            _kwIcons[cardName] = list;
            return list;
        }

        /// <summary>
        /// 用游戏自己的 tooltip 预制体，把一张卡的词条一条条画进给定父级。
        /// 返回画出来的条数（0 = 一条都没成，调用方退回旧画法）。
        /// 坐标系：父级是居中锚点的 RectTransform，leftX/topY 是第一条的左上角，往下叠，越过 bottomY 就停。
        /// </summary>
        /// <summary>
        /// 自己往原生 tooltip 牌子里填内容，不调游戏的 <c>SetupTooltip</c>。
        /// 用户 m02142/m02784：SetupTooltip 里那个 RebuildLayoutWithUniTask 会起协程，
        /// 牌子还没激活（或者父级没激活）就报
        /// "Coroutine couldn't be started ... 'Tooltip(Clone)' is inactive!"。
        /// 我们只要它的样子，不要它每帧重建，所以直接写字段再自己量一次布局。
        /// </summary>
        private static bool ApplyTip(Component tip, object info)
        {
            if (tip == null || info == null || _tipInfoType == null) return false;
            try
            {
                var det = _fTipDetails != null ? _fTipDetails.GetValue(tip) as TMPro.TMP_Text : null;
                if (det == null) return false;

                var fName = _tipInfoType.GetField("tooltipName", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                var fContent = _tipInfoType.GetField("content", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                var title = _fTipTitle != null ? _fTipTitle.GetValue(tip) as TMPro.TMP_Text : null;
                if (title != null && fName != null) title.text = (fName.GetValue(info) as string) ?? "";
                det.text = fContent != null ? ((fContent.GetValue(info) as string) ?? "") : "";

                var frameRt = _fTipFrame != null ? _fTipFrame.GetValue(tip) as UnityEngine.RectTransform : null;
                if (frameRt != null) frameRt.gameObject.SetActive(true);

                var iconImg = _fTipIconImage != null ? _fTipIconImage.GetValue(tip) as UnityEngine.UI.Image : null;
                if (iconImg != null)
                {
                    var sp = _fTipIcon != null ? _fTipIcon.GetValue(info) as UnityEngine.Sprite : null;
                    if (sp != null)
                    {
                        iconImg.gameObject.SetActive(true);
                        iconImg.sprite = sp;
                        iconImg.SetNativeSize();
                    }
                    else iconImg.gameObject.SetActive(false);
                }
                return true;
            }
            catch (Exception e)
            {
                Why("原生词条：填内容出错 " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        internal static int BuildKeywordTips(Transform parent, string cardName,
                                            float leftX, float topY, float width, float gap, float bottomY)
        {
            if (parent == null) return 0;
            Behaviour card = null;
            GameObject go = null;
            try
            {
                if (!ProbeTips()) return 0;
                if (_fKeywords == null) return 0;

                var sys = _fTipInstance.GetValue(null);
                if (sys == null) { Why("原生词条：TooltipSystem.Instance 是空的"); return 0; }
                var prf = _fTipBuilderPrefab.GetValue(sys) as Component;
                if (prf == null) { Why("原生词条：TooltipSystem.tooltipBuilder 是空的"); return 0; }

                // 宽度直接用游戏自己的常量，画出来和原生一模一样宽。
                if (_fTipWidth != null)
                {
                    float ww = 0f;
                    try { ww = Convert.ToSingle(_fTipWidth.GetValue(sys)); } catch { }
                    if (ww > 120f) width = ww;
                }

                go = Spawn(cardName, out card);
                if (go == null) return 0;

                var kws = _fKeywords.GetValue(card) as System.Collections.IEnumerable;
                if (kws == null) return 0;

                int drawn = 0;
                float y = topY;
                foreach (var kw in kws)
                {
                    if (kw == null || y < bottomY) break;

                    string kwName = "?";
                    try
                    {
                        if (_fCardKeywordName != null)
                        {
                            var nv = _fCardKeywordName.GetValue(kw) as string;
                            if (!string.IsNullOrEmpty(nv)) kwName = nv;
                        }
                    }
                    catch { }

                    object info = null;
                    try { info = _mKeyTip.Invoke(null, new object[] { kw }); }
                    catch (Exception e)
                    {
                        Say("原生词条[" + cardName + "]取词条信息出错（" + kwName + "）：" + e.GetType().Name + " " + e.Message);
                        continue;
                    }
                    if (info == null) { Say("原生词条[" + cardName + "]这条没信息：" + kwName); continue; }

                    Component tip = null;
                    try { tip = UnityEngine.Object.Instantiate(prf, parent, false); }
                    catch (Exception e) { Why("原生词条：实例化出错 " + e.GetType().Name); break; }
                    if (tip == null) break;

                    // 游戏里这个预制体是「关着的」，只有弹 tooltip 时才打开。
                    // 不先打开就调 SetupTooltip，它内部那个 RebuildLayoutWithUniTask 起协程会失败：
                    //   Coroutine couldn't be started because the the game object 'Tooltip(Clone)' is inactive!
                    try { tip.gameObject.SetActive(true); }
                    catch { }
                    try
                    {
                        var cg = tip.GetComponent<CanvasGroup>();
                        if (cg == null) cg = tip.gameObject.AddComponent<CanvasGroup>();
                        cg.alpha = 1f;
                        cg.interactable = false;
                        cg.blocksRaycasts = false;
                    }
                    catch { }

                    // 先自己填（不起协程，不会有 'Tooltip(Clone)' is inactive 报错），
                    // 填不了才退回游戏的 SetupTooltip。
                    // ★ 2026-10-25（用户 m02142 / m02784 反复报
                    //   `Coroutine couldn't be started because the the game object 'Tooltip(Clone)' is inactive!`）：
                    //   游戏自己的 `SetupTooltip` 内部用 UniTask 起协程排版，在我们这种克隆体上必然炸。
                    //   我们已经把 title / details / icon 直接写好了，够了 —— 写不进去就跳过这一条，绝不退回。
                    bool applied = false;
                    try { applied = ApplyTip(tip, info); }
                    catch (Exception e) { Why("原生词条：写文字出错 " + ErrText(e)); }
                    if (!applied)
                    {
                        Say("[Coop][队友] 原生词条：这条没写进去，跳过（" + tip.name + "）");
                        UnityEngine.Object.Destroy(tip.gameObject);
                        continue;
                    }

                    var rt = tip.GetComponent<RectTransform>();
                    if (rt == null) { UnityEngine.Object.Destroy(tip.gameObject); continue; }

                    rt.anchorMin = new Vector2(0.5f, 0.5f);
                    rt.anchorMax = new Vector2(0.5f, 0.5f);
                    rt.pivot = new Vector2(0f, 1f);
                    rt.sizeDelta = new Vector2(width, 60f);
                    rt.anchoredPosition = new Vector2(leftX, y);
                    rt.localScale = Vector3.one;

                    // ★ 2026-10-25（用户 m03757：词条小牌上下重叠）：高度不能只信布局组。
                    //   我们把宽度改成了 580（比原生 TooltipWidth 宽），而 details 的换行是
                    //   按**旧宽度**算的，布局组给的高度偏小，下一块就压上来了。
                    //   这里自己按文字量算：标题高度 + 正文 preferredHeight + 上下留白，
                    //   再跟布局组给的高度取较大值。ForceMeshUpdate 之前的顺序很关键 ——
                    //   先改宽度（上面已改），再让 TMP 按新宽度重新换行，最后读 preferredHeight。
                    float h = 0f;
                    try
                    {
                        var ttl = _fTipTitle != null ? _fTipTitle.GetValue(tip) as TMPro.TMP_Text : null;
                        var det = _fTipDetails != null ? _fTipDetails.GetValue(tip) as TMPro.TMP_Text : null;
                        if (ttl != null)
                        {
                            ttl.enableWordWrapping = false;
                            ttl.ForceMeshUpdate();
                        }
                        if (det != null)
                        {
                            det.enableWordWrapping = true;
                            det.ForceMeshUpdate();
                        }

                        float th = ttl != null ? Mathf.Max(ttl.preferredHeight, ttl.fontSize + 8f) : 0f;
                        float dh = det != null ? det.preferredHeight : 0f;
                        if (dh > 0f) h = th + dh + 48f;      // 48 ≈ 原生框上下边距 + 标题与正文之间那条线

                        UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
                        if (rt.rect.height > h) h = rt.rect.height;
                    }
                    catch (Exception e) { Why("原生词条：量高度出错 " + ErrText(e)); }
                    if (h < 20f) h = 60f;
                    if (y - h < bottomY) h = y - bottomY;
                    try
                    {
                        rt.sizeDelta = new Vector2(width, h);
                        UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
                    }
                    catch { }

                    // 别让它挡住"点空白关闭"，也别让它自己弹悬停。
                    try
                    {
                        foreach (var g in tip.GetComponentsInChildren<UnityEngine.UI.Graphic>(true))
                            if (g != null) g.raycastTarget = false;
                        foreach (var tb in tip.GetComponentsInChildren<MonoBehaviour>(true))
                            if (tb != null && tb.GetType().Name == "TooltipTrigger") tb.enabled = false;
                    }
                    catch { }

                    y -= h + gap;
                    drawn++;
                }

                Say("原生词条：" + cardName + " 画了 " + drawn + " 条（宽 " + width.ToString("F0") + "）");
                return drawn;
            }
            catch (Exception e) { Why("原生词条：整体出错 " + e.GetType().Name + " " + e.Message); return 0; }
            finally { if (go != null) UnityEngine.Object.Destroy(go); }
        }

        internal static string Describe(string cardName)
        {
            if (string.IsNullOrEmpty(cardName)) return null;
            string cached;
            if (_descCache.TryGetValue(cardName, out cached)) return cached;

            string text = null;
            try
            {
                Probe();
                if (_cardBaseType != null && _fDescTmp != null)
                {
                    Behaviour card = null;
                    var go = Spawn(cardName, out card);
                    if (go != null)
                    {
                        try
                        {
                            // 扔到屏幕外面去，免得这一帧在界面里闪一下
                            var rt = go.GetComponent<RectTransform>();
                            if (rt != null) rt.anchoredPosition = new Vector2(100000f, 100000f);
                            var tmp = card != null ? _fDescTmp.GetValue(card) : null;
                            if (tmp != null)
                            {
                                var p = tmp.GetType().GetProperty("text", Any);
                                if (p != null) text = p.GetValue(tmp, null) as string;
                            }
                        }
                        finally { UnityEngine.Object.Destroy(go); }
                    }
                }
            }
            catch (Exception e) { Why("Describe:" + e.Message); }

            if (text != null) text = text.Trim();
            if (string.IsNullOrEmpty(text)) text = null;
            _descCache[cardName] = text;
            return text;
        }

        /// <summary>
        /// 这张卡身上的词条（"耗竭""增幅 N"这类），每项 = 词条名 + 它自己的解释。
        /// 走游戏自己的 <c>CardKeyWordUtil.GetTooltipInfoFromCardKeyWord</c>，拿到的就是鼠标悬停词条时那两句；
        /// 数字/复数都已经被它替换好，不用自己拼。拿不到就退回 CardInfo.cardKeyWordInfos + 本地化表 "KeyWord"。
        /// 结果按卡名缓存（连"空"也缓存，免得每开一次页都克隆一张卡）。
        /// </summary>
        internal static List<KeyValuePair<string, string>> Keywords(string cardName)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (string.IsNullOrEmpty(cardName)) return list;
            List<KeyValuePair<string, string>> cached;
            if (_kwCache.TryGetValue(cardName, out cached)) return cached;

            try
            {
                Probe();
                if (_cardBaseType != null && _fKeywords != null)
                {
                    Behaviour card = null;
                    var go = Spawn(cardName, out card);
                    if (go != null)
                    {
                        try
                        {
                            // 扔到屏幕外面去，免得这一帧在界面里闪一下
                            var rt = go.GetComponent<RectTransform>();
                            if (rt != null) rt.anchoredPosition = new Vector2(100000f, 100000f);
                            CollectKeywordsFromCard(card, list);
                        }
                        finally { UnityEngine.Object.Destroy(go); }
                    }
                }
                if (list.Count == 0) CollectKeywordsFromInfo(cardName, list);
            }
            catch (Exception e) { Why("Keywords:" + e.Message); }

            _kwCache[cardName] = list;
            if (list.Count == 0) Why("这个词条的卡没拉到词条：" + cardName);
            return list;
        }

        private static void CollectKeywordsFromCard(object card, List<KeyValuePair<string, string>> list)
        {
            if (card == null || _fKeywords == null) return;
            object raw;
            try { raw = _fKeywords.GetValue(card); }
            catch (Exception e) { Why("读 CardKeywords:" + e.Message); return; }
            var seq = raw as System.Collections.IEnumerable;
            if (seq == null) return;

            foreach (var item in seq)
            {
                if (item == null) continue;
                string kn = null;
                string kd = null;
                if (_mKeyTip != null)
                {
                    try
                    {
                        var tip = _mKeyTip.Invoke(null, new[] { item });
                        if (tip != null)
                        {
                            if (_fTipName != null) kn = _fTipName.GetValue(tip) as string;
                            if (_fTipContent != null) kd = _fTipContent.GetValue(tip) as string;
                        }
                    }
                    catch (Exception e) { Why("取词条 tooltip:" + e.Message); }
                }
                if (string.IsNullOrEmpty(kn) && _fCardKeywordName != null)
                {
                    try { kn = _fCardKeywordName.GetValue(item) as string; } catch { }
                }
                AddKeyword(list, CleanText(kn), CleanText(kd));
            }
        }

        private static void CollectKeywordsFromInfo(string cardName, List<KeyValuePair<string, string>> list)
        {
            try
            {
                if (_fKwInfos == null) return;
                var so = GetCardSo(cardName);
                if (so == null) return;
                var info = ReadCardInfo(so);
                if (info == null) return;
                var seq = _fKwInfos.GetValue(info) as System.Collections.IEnumerable;
                if (seq == null) return;

                foreach (var item in seq)
                {
                    if (item == null) continue;
                    string kn = null;
                    try { if (_fKwInfoName != null) kn = _fKwInfoName.GetValue(item) as string; } catch { }
                    if (string.IsNullOrEmpty(kn)) continue;
                    string nm = TeammatePanel.LocalizeByKey("KeyWord", kn);
                    if (string.IsNullOrEmpty(nm)) nm = kn;
                    string ds = TeammatePanel.LocalizeByKey("KeyWord", kn + "Description");
                    AddKeyword(list, CleanText(nm), CleanText(ds));
                }
            }
            catch (Exception e) { Why("从 CardInfo 取词条:" + e.Message); }
        }

        private static void AddKeyword(List<KeyValuePair<string, string>> list, string name, string desc)
        {
            if (string.IsNullOrEmpty(name)) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Key == name) return;
            }
            list.Add(new KeyValuePair<string, string>(name, desc));
        }

        /// <summary>游戏文案里的 &lt;br&gt; 换成换行，顺便压掉首尾空白。</summary>
        private static string CleanText(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            s = s.Replace("<br>", "\n").Replace("<br/>", "\n").Replace("<br />", "\n");
            s = s.Trim();
            return s.Length == 0 ? null : s;
        }

        /// <summary>
        /// 克隆一张展示用卡牌并刷成 cardName 的数据。失败返回 null。
        /// `useFactory = false` 时不走游戏的预览卡工厂 —— 画图必须走这条：
        /// `GeneratePreviewCard` 内部带出现动画（`GenerateCardObjFromCardInfo(..., 1.0f, 0.2f)`），
        /// 刚生成时 renderer 还在动画第一帧（alpha≈0），我们又立刻 `enabled = false`，
        /// 动画永远停在第一帧 ⇒ 拍出来是一块黑（用户 m03652）。
        /// </summary>
        private static GameObject Spawn(string cardName, out Behaviour card, bool useFactory = true)
        {
            card = null;

            // ★ 2026-10-25：先让游戏自己造 —— `CardManager.GeneratePreviewCard(CardInfo, Vector3)`
            //   （IL：`GenerateCardObjFromCardInfo(info, pos, OwnerShip=4, 1.0, 0.2)` + `SetCollider(true)`）。
            //   这是游戏"预览一张卡"的官方入口：名字 / 说明 / 词条 / 费用 / 美术 / 强化装饰
            //   全由它自己刷，不用我们再手动 SetByCardInfo 一遍（那条路还要 cardTemplate，
            //   而 `CardManager.Instance` 的 getter 在非战斗场景会抛异常，永远拿不到）。
            if (useFactory)
            {
                GameObject byGame = PreviewByGame(cardName, out card);
                if (byGame != null) return byGame;
            }

            // ★ 照抄游戏自己造卡的做法（Combat.CardManager.GenerateCardObjFromCardInfo）：
            //   Instantiate(cardTemplate) → SetByCardInfo(info)。cardTemplate 是一张空卡，
            //   身上没有费用数字、没有 RNumber、没有词条标记。
            //   以前是从场上那张活卡（手牌里的 StoneAxe）克隆再刷数据，活卡上残留的东西
            //   会一起被带过来 —— 真机表现就是队友的至尊骰多出一颗能量数，而对方牌库里没有。
            GameObject clone = null;
            var tpl = CardTemplate();
            if (tpl != null)
            {
                try { clone = UnityEngine.Object.Instantiate(tpl, (Transform)null, false) as GameObject; }
                catch (Exception e) { Why("克隆 cardTemplate 失败:" + e.Message); }
            }
            if (clone == null)
            {
                var source = FindLiveCard();
                if (source == null) { Why("既没有 cardTemplate，场上也没有现成的卡牌可以克隆"); return null; }
                clone = UnityEngine.Object.Instantiate(((Component)source).gameObject, (Transform)null, false) as GameObject;
                if (clone == null) { Why("克隆失败"); return null; }
            }

            // 别让游戏把我们这张"展示用"的卡当成真卡：关掉碰撞，停掉卡牌逻辑
            foreach (var c in clone.GetComponentsInChildren<Component>(true))
            {
                if (c == null) continue;
                var tn = c.GetType().Name;
                if (tn == null || tn.IndexOf("Collider", StringComparison.Ordinal) < 0) continue;
                var cb = c as Behaviour;
                if (cb != null) cb.enabled = false;
            }
            card = clone.GetComponent(_cardBaseType) as Behaviour;
            if (card != null)
            {
                card.enabled = false;
                _ours.Add(card);          // 让 OnDestroy 跳过游戏自己的清理（见 SkipDestroy）
            }

            ApplyCardData(clone.GetComponent(_cardBaseType), cardName);
            return clone;
        }

        /// <summary>
        /// 用游戏自己的预览卡工厂造一张卡，成功返回卡物体（已登记进 `_ours`），失败返回 null。
        /// 这条路上卡面的一切都是游戏刷的，我们只负责摆位置、关碰撞、关逻辑。
        /// </summary>
        private static GameObject PreviewByGame(string cardName, out Behaviour card)
        {
            card = null;
            try
            {
                var mgr = FindCardManager();
                if (mgr == null) { Say("[Coop][队友] 预览卡工厂：拿不到 CardManager"); return null; }

                var info = CardInfoFor(cardName);
                if (info == null) { Say("[Coop][队友] 预览卡工厂：读不到 CardInfo（" + cardName + "）"); return null; }

                if (_mPreviewCard == null)
                {
                    var ms = _cardMgrType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    for (int i = 0; i < ms.Length; i++)
                    {
                        if (ms[i].Name != "GeneratePreviewCard") continue;
                        if (ms[i].GetParameters().Length != 2) continue;
                        _mPreviewCard = ms[i];
                        break;
                    }
                }
                if (_mPreviewCard == null) { Say("[Coop][队友] 预览卡工厂：找不到 GeneratePreviewCard(CardInfo, Vector3)"); return null; }

                var cb = _mPreviewCard.Invoke(mgr, new object[] { info, new Vector3(20000f, 20000f, 0f) }) as Behaviour;
                if (cb == null) { Say("[Coop][队友] 预览卡工厂：GeneratePreviewCard 返回 null"); return null; }

                var go = cb.gameObject;
                foreach (var c in go.GetComponentsInChildren<Component>(true))
                {
                    if (c == null) continue;
                    var tn = c.GetType().Name;
                    if (tn == null || tn.IndexOf("Collider", StringComparison.Ordinal) < 0) continue;
                    var mx = c as Behaviour;
                    if (mx != null) mx.enabled = false;
                }

                card = cb;
                cb.enabled = false;
                // ★ 不登记进 `_ours`：这张卡是游戏自己造的预览卡，它自己的 OnDestroy 是安全的
                //   （游戏平时就在造/销毁预览卡）。让它走原生清理，免得多半张卡留在战斗场地的卡表里。
                //   `_ours` 只保护我们手动克隆出来的那类卡（见 SkipDestroy）。
                Say("[Coop][队友] 用游戏的预览卡工厂造卡：" + cardName);
                return go;
            }
            catch (Exception e) { Why("预览卡工厂失败:" + ErrText(e)); card = null; return null; }
        }

        /// <summary>把对端报上来的卡名换成一份 CardInfo（`xxx+` 就走游戏自己的升级算法）。</summary>
        private static object CardInfoFor(string cardName)
        {
            try
            {
                bool up = cardName != null && cardName.EndsWith("+", StringComparison.Ordinal);
                string baseName = up ? cardName.Substring(0, cardName.Length - 1) : cardName;

                var so = GetCardSo(baseName);
                if (so == null) return null;
                var info = ReadCardInfo(so);
                if (info == null) return null;
                if (!up) return info;

                var upInfo = UpgradedInfo(info);
                return upInfo != null ? upInfo : info;
            }
            catch (Exception e) { Why("取 CardInfo 失败:" + ErrText(e)); return null; }
        }

        /// <summary>取 Combat.CardManager.cardTemplate（游戏用来现做一张卡的空卡预制体）。</summary>
        private static GameObject CardTemplate()
        {
            try
            {
                if (_cardMgrType == null)
                {
                    var asm = _cardBaseType != null ? _cardBaseType.Assembly : null;
                    if (asm == null) asm = typeof(DiceCoopPlugin).Assembly;
                    _cardMgrType = asm.GetType("Combat.CardManager", false);
                }
                if (_cardMgrType == null) return null;

                // ★ 2026-10-24：`Instance` 属性 getter 会抛 TargetInvocationException，
                //   以前这一抛把整个方法打断 → 后面的字段 / Resources 兜底全都不执行，
                //   于是永远拿不到 cardTemplate、永远退回克隆场上的活卡（升级牌卡面文字全空）。
                object mgr = FindCardManager();
                if (mgr == null) return null;

                if (_fCardTemplate == null)
                    _fCardTemplate = mgr.GetType().GetField("cardTemplate", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fCardTemplate == null) return null;

                Component c = null;
                try { c = _fCardTemplate.GetValue(mgr) as Component; }
                catch (Exception e2) { Why("cardTemplate 字段读不了:" + ErrText(e2)); }
                return c != null ? c.gameObject : null;
            }
            catch (Exception e) { Why("取 cardTemplate 出错:" + e.Message); return null; }
        }

        /// <summary>Combat.CardManager 实例（`Instance` 属性会抛异常，所以逐层兜底）。</summary>
        private static object FindCardManager()
        {
            if (_cardMgr != null) return _cardMgr;
            try
            {
                if (_cardMgrType == null)
                {
                    var asm = StaticReferences.GameAssembly();
                    if (asm != null) _cardMgrType = asm.GetType("Combat.CardManager", false);
                }
                if (_cardMgrType == null) return null;

                try
                {
                    var pInst = _cardMgrType.GetProperty("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (pInst != null) _cardMgr = pInst.GetValue(null, null);
                }
                catch (Exception e0) { Why("CardManager.Instance 属性读不了:" + ErrText(e0)); }

                if (_cardMgr == null)
                {
                    try
                    {
                        var fInst = _cardMgrType.GetField("Instance",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (fInst != null) _cardMgr = fInst.GetValue(null);
                    }
                    catch (Exception e1) { Why("CardManager.Instance 字段读不了:" + ErrText(e1)); }
                }
                if (_cardMgr == null)
                {
                    var all = Resources.FindObjectsOfTypeAll(_cardMgrType);
                    if (all != null && all.Length > 0) _cardMgr = all[0];
                }
            }
            catch (Exception e) { Why("找 CardManager 失败:" + ErrText(e)); }
            return _cardMgr;
        }

        /// <summary>
        /// 拿这张卡**强化后**的 `Card.CardInfo`（走游戏自己的 `CardManager.GetUpgradeCardInfo`）。
        ///
        /// 用户 m03365：`卡面强化变动的不只是数值，还有卡面样式。`
        /// 所以不能只把 `isUpgraded` 标上：升级会改费用颜色 / 卡牌颜色 / 词条数字 / 效果，
        /// 而 `SetCardVisual` 最后是按 `info.cardUpgradeInfo.isUpgraded` 决定升级装饰
        /// （`upgradeDeco.SetActive`）。游戏自己算完的那份 info 里这些全都对。
        ///
        /// 配方（`CardInfo.cardUpgradeInfo`）就在本地卡库里，不用跟对端同步。
        /// </summary>
        private static object UpgradedInfo(object baseInfo)
        {
            if (baseInfo == null) return null;
            try
            {
                var mgr = FindCardManager();
                if (mgr == null) { Why("算强化卡面拿不到 CardManager"); return null; }

                if (_mGetUpgradeInfo == null)
                {
                    var ms = _cardMgrType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    for (int i = 0; i < ms.Length; i++)
                    {
                        if (ms[i].Name != "GetUpgradeCardInfo") continue;
                        if (ms[i].GetParameters().Length != 3) continue;
                        _mGetUpgradeInfo = ms[i];
                        break;
                    }
                }
                if (_mGetUpgradeInfo == null) { Why("找不到 GetUpgradeCardInfo"); return null; }

                var fiRecipe = baseInfo.GetType().GetField("cardUpgradeInfo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fiRecipe == null) { Why("CardInfo 里没有 cardUpgradeInfo"); return null; }
                var recipe = fiRecipe.GetValue(baseInfo);
                if (recipe == null) { Why("这份 CardInfo 没有升级配方"); return null; }

                var pair = _mGetUpgradeInfo.Invoke(mgr, new object[] { baseInfo, recipe, false });
                if (pair == null) { Why("GetUpgradeCardInfo 返回 null"); return null; }

                var fItem = pair.GetType().GetField("Item2");
                if (fItem == null) { Why("返回值不是 ValueTuple<,>"); return null; }
                var upgraded = fItem.GetValue(pair);
                if (upgraded == null) { Why("强化结果 Item2 是 null"); return null; }
                return upgraded;
            }
            catch (Exception e) { Why("算强化卡面失败:" + ErrText(e)); return null; }
        }

        /// <summary>把 `CardBase.cardUpgradeInfo` 写成给定的那份（struct，改完要写回）。</summary>
        private static void SetUpgradeInfoField(object inst, object infoWithUpgrade)
        {
            try
            {
                if (inst == null || infoWithUpgrade == null) return;
                var fiInfo = infoWithUpgrade.GetType().GetField("cardUpgradeInfo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fiInfo == null) return;
                var up = fiInfo.GetValue(infoWithUpgrade);
                if (up == null) return;

                var fi = inst.GetType().GetField("cardUpgradeInfo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fi == null) return;
                fi.SetValue(inst, up);
            }
            catch (Exception e) { Why("写 cardUpgradeInfo 失败:" + ErrText(e)); }
        }

        private static bool ApplyCardData(object inst, string cardName)
        {
            if (inst == null) return false;

            // ★ 2026-10-24（用户 m03199：`卡牌名字正确了，但是绘制没正常生效，是不是强化过的卡，绘图失效？`）：
            //   升级牌的键是 `名字+`（`PlayerStateSync.CardName` 拼的），而 `CardDataManager.GetCardSoByName`
            //   只认基名 → 查不到 CardSo 就什么都不刷，卡上文字区整片空白（只剩底图）。
            //   现在：剥掉末尾 '+' 再查，刷完把克隆卡标成"已强化"，名字/说明才会带 '+'。
            //   注意：强化后的**数值**只有对端才有（`CardUpgradeInfo` 还没同步），所以说明里是基础数值。
            bool up = cardName != null && cardName.EndsWith("+", StringComparison.Ordinal);
            string baseName = up ? cardName.Substring(0, cardName.Length - 1) : cardName;

            var so = GetCardSo(baseName);
            if (so != null)
            {
                var info = ReadCardInfo(so);
                if (up && info != null)
                {
                    // 升级牌：先让游戏算一份升级后的 CardInfo（数值和卡面样式都在里面），
                    // 再把这份直接塞进 SetByCardInfo —— 和游戏自己造一张升级卡走的是同一条路。
                    var upInfo = UpgradedInfo(info);
                    if (upInfo != null)
                    {
                        if (_mSetByInfo != null)
                        {
                            try
                            {
                                SetUpgradeInfoField(inst, upInfo);   // 名字带 '+' 靠它
                                _mSetByInfo.Invoke(inst, new object[] { upInfo });
                                Say("[Coop][队友] 按强化卡刷（游戏自己的升级算法）：" + cardName);
                                return true;
                            }
                            catch (Exception e) { Why("SetByCardInfo(强化) 失败:" + ErrText(e)); }
                        }
                    }
                    else
                    {
                        Why("算不出强化卡面，退回基础卡面：" + cardName);
                    }
                }
                if (info != null && _mSetByInfo != null)
                {
                    try
                    {
                        _mSetByInfo.Invoke(inst, new object[] { info });
                        if (up) MarkUpgraded(inst);
                        return true;
                    }
                    catch (Exception e) { Why("SetByCardInfo 失败:" + ErrText(e)); }
                }
                if (_fLinkedSo != null)
                {
                    try { _fLinkedSo.SetValue(inst, so); } catch { }
                }
            }
            // 退回逐个 setter（至少卡面图和名字是对的）
            SafeCall(_mArt, inst, "SetArtRelatedByCardSo");
            SafeCall(_mName, inst, "SetCardNameTMP");
            SafeCall(_mDesc, inst, "SetCardDescriptionByEffectDescription");
            if (up) MarkUpgraded(inst);
            return false;
        }

        /// <summary>剥掉 `TargetInvocationException` 外壳，拿到真正的那句话。</summary>
        private static string ErrText(Exception e)
        {
            if (e == null) return "";
            var x = e;
            while (x.InnerException != null) x = x.InnerException;
            return x.GetType().Name + ": " + x.Message;
        }

        /// <summary>
        /// 把克隆出来的卡标成"已强化"：`CardBase.cardUpgradeInfo.isUpgraded = true`。
        /// ★ `Card.CardUpgradeInfo` 是 **struct**（反编译 `[struct]`），反射拿到的是一份装箱副本，
        ///   改完必须 `SetValue` 写回 `CardBase` 才生效。
        /// </summary>
        private static void MarkUpgraded(object inst)
        {
            try
            {
                if (inst == null) return;
                var fi = inst.GetType().GetField("cardUpgradeInfo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fi == null) { Why("没有 cardUpgradeInfo 字段"); return; }

                object box = fi.GetValue(inst);
                if (box == null && fi.FieldType.IsValueType)
                    box = Activator.CreateInstance(fi.FieldType);
                if (box == null) { Why("cardUpgradeInfo 是 null"); return; }

                var fu = box.GetType().GetField("isUpgraded",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fu == null || fu.FieldType != typeof(bool)) { Why("isUpgraded 字段找不到"); return; }
                fu.SetValue(box, true);
                if (fi.FieldType.IsValueType) fi.SetValue(inst, box);

                SafeCall(_mName, inst, "SetCardNameTMP");
                SafeCall(_mDesc, inst, "SetCardDescriptionByEffectDescription");
                Say("[Coop][队友] 已按强化牌刷：" + inst.GetType().Name);
            }
            catch (Exception e) { Why("标已强化失败:" + ErrText(e)); }
        }

        private static object ReadCardInfo(object so)
        {
            try
            {
                if (_pCardInfo != null)
                {
                    var v = _pCardInfo.GetValue(so, null);
                    if (v != null) return v;
                }
                if (_fCardInfo != null) return _fCardInfo.GetValue(so);
            }
            catch (Exception e) { Why("读 CardInfo 失败:" + e.Message); }
            return null;
        }

        private static void SafeCall(MethodInfo m, object inst, string what)
        {
            if (m == null || inst == null) { Why("没有 " + what); return; }
            try { m.Invoke(inst, null); }
            catch (Exception e) { Why(what + " 失败:" + e.Message); }
        }

        // ── 整张卡的截图（用户 m01029：只贴一张 cardArt 跟真卡完全不是一回事）──────────
        //
        // 真卡是**世界空间**的：`CardBase` 身上是 `principleSpriteRenderer` / `cardNameSpriteRender`
        // 这些 SpriteRenderer（反编译实锤），塞进 ScreenSpaceOverlay 画布必然看不见 —— 这正是
        // 之前"克隆进面板却不显示"的根本原因。所以换条路：在很远的地方克隆一张真卡，用一台私有
        // 正交相机把它渲进 RenderTexture，面板里用 RawImage 贴出来。卡框、稀有度配色、印在卡上的
        // 说明、词条标记，全部由游戏自己画，跟图鉴里那一张长得一模一样。
        private static readonly Dictionary<string, Texture> _shots = new Dictionary<string, Texture>();
        private static Type _cardMgrType;          // Combat.CardManager
        private static object _cardMgr;            // Combat.CardManager 实例（惰性）
        private static MethodInfo _mGetUpgradeInfo;  // GetUpgradeCardInfo(CardInfo, CardUpgradeInfo, bool)
        private static FieldInfo _fCardTemplate;    // CardManager.cardTemplate（做卡用的空卡预制体）
        private static MethodInfo _mPreviewCard;    // CardManager.GeneratePreviewCard(CardInfo, Vector3)

        /// <summary>最近一次整卡截图的「非透明像素占比」，0..1。给面板判断这张图是不是空的。</summary>
        internal static float LastCoverage;

        /// <summary>整张卡的贴图（已渲好，直接塞给 RawImage）。取不到返回 null。</summary>
        internal static Texture Shot(string cardName, int w, int h)
        {
            if (string.IsNullOrEmpty(cardName)) return null;
            Texture hit;
            if (_shots.TryGetValue(cardName, out hit)) return hit;

            Texture tex = null;
            try { tex = ShotCore(cardName, w, h); }
            catch (Exception e) { Why("Shot:" + e.GetType().Name + " " + e.Message); }
            if (tex != null) _shots[cardName] = tex;
            return tex;
        }

        private static Texture ShotCore(string cardName, int w, int h)
        {
            Probe();
            if (_cardBaseType == null) { Why("Shot：没找到 CardBase 类型"); return null; }
            if (w <= 0) w = 512;
            if (h <= 0) h = 720;

            Behaviour card = null;
            var go = Spawn(cardName, out card, false);
            if (go == null) { Why("Shot：克隆不出卡（场上没有活卡可当模板）：" + cardName); return null; }

            try
            {
                // 挪到很远：主相机拍不到，别的射线也打不中。
                go.transform.position = new Vector3(20000f, 20000f, 0f);

                Bounds bounds = new Bounds(go.transform.position, new Vector3(4f, 6f, 0f));
                bool any = false;
                var rendLog = new System.Text.StringBuilder();
                var rends = go.GetComponentsInChildren<Renderer>(true);
                int rendN = 0;
                foreach (var r in rends)
                {
                    if (r == null) continue;
                    if (!r.enabled) continue;
                    if (!any) { bounds = r.bounds; any = true; }
                    else bounds.Encapsulate(r.bounds);

                    // 诊断：这张卡到底有没有"东西"可画。空图基本都出在这一段。
                    if (rendN < 14)
                    {
                        if (rendN > 0) rendLog.Append(" | ");
                        var sr = r as SpriteRenderer;
                        string spriteName = sr != null && sr.sprite != null ? sr.sprite.name : "-";
                        rendLog.Append(r.GetType().Name).Append(':').Append(r.name)
                               .Append("[启用=").Append(r.enabled)
                               .Append(" 层=").Append(r.gameObject.layer)
                               .Append(" 贴图=").Append(spriteName)
                               .Append(" 尺寸=").Append(r.bounds.size.x.ToString("0.##")).Append('x')
                               .Append(r.bounds.size.y.ToString("0.##"))
                               .Append(']');
                    }
                    rendN++;
                }
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 整卡截图诊断 " + cardName
                    + " 渲染器=" + rendN + "/" + rends.Length
                    + " 包围盒=" + bounds.size.x.ToString("0.##") + "x" + bounds.size.y.ToString("0.##")
                    + " | " + rendLog.ToString());

                float aspect = (float)w / Mathf.Max(1, h);
                float halfH = Mathf.Max(bounds.extents.y, bounds.extents.x / Mathf.Max(0.01f, aspect));
                if (halfH <= 0.001f) halfH = 3f;

                // 借游戏自己的主相机来拍。自己新建的相机在 URP 下渲染出来是空的
                // （真机覆盖率 < 0.02，用户 m01188 那块空灰框），而主相机的管线数据是游戏配好的。
                var cam = Camera.main;
                if (cam == null)
                {
                    var all = Camera.allCameras;
                    if (all != null && all.Length > 0) cam = all[0];
                }
                if (cam == null) { Why("整卡截图：场上没有相机"); return null; }

                var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32);
                rt.filterMode = FilterMode.Bilinear;

                // 这些全部要在 finally 里原样还回去，一帧都不能留错。
                var oldTex = cam.targetTexture;
                var oldFlags = cam.clearFlags;
                var oldBg = cam.backgroundColor;
                var oldMask = cam.cullingMask;
                var oldOrtho = cam.orthographic;
                var oldSize = cam.orthographicSize;
                var oldFov = cam.fieldOfView;
                var oldAspect = cam.aspect;
                var oldPos = cam.transform.position;
                var oldRot = cam.transform.rotation;
                bool borrowed = false;
                // 解析算出来的「卡到底占哪一块像素」，见下面 cam.Render() 之后的注释。
                Rect exactRect = new Rect(0f, 0f, 0f, 0f);
                try
                {
                    cam.targetTexture = rt;
                    cam.clearFlags = CameraClearFlags.SolidColor;
                    cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
                    cam.cullingMask = ~0;
                    cam.orthographic = true;
                    cam.orthographicSize = halfH * 1.06f;
                    cam.aspect = aspect;
                    cam.nearClipPlane = 0.01f;
                    cam.farClipPlane = 100f;
                    cam.transform.position = bounds.center + new Vector3(0f, 0f, -20f);
                    cam.transform.rotation = Quaternion.identity;
                    borrowed = true;

                    cam.Render();

                    // 为什么不用"扫 alpha"来裁（用户 m01936 说大黑框还在）：主相机的
                    // SolidColor 清屏在 URP 下会把 alpha 一起写成不透明，于是"非透明像素的
                    // 最小外接矩形"就是整张 512x720，裁边等于没裁 —— 贴进面板就是一圈黑。
                    // 这里改成按相机参数解析地投影包围盒的八个角，直接算出卡占的像素矩形。
                    {
                        Vector3 a = cam.WorldToViewportPoint(bounds.min);
                        Vector3 c = cam.WorldToViewportPoint(bounds.max);
                        float ax = Mathf.Min(a.x, c.x), bx = Mathf.Max(a.x, c.x);
                        float ay = Mathf.Min(a.y, c.y), by = Mathf.Max(a.y, c.y);
                        int px0 = Mathf.Clamp(Mathf.FloorToInt(ax * w) - 2, 0, w - 1);
                        int py0 = Mathf.Clamp(Mathf.FloorToInt(ay * h) - 2, 0, h - 1);
                        int px1 = Mathf.Clamp(Mathf.CeilToInt(bx * w) + 2, px0 + 1, w);
                        int py1 = Mathf.Clamp(Mathf.CeilToInt(by * h) + 2, py0 + 1, h);
                        if (px1 - px0 < w - 1 || py1 - py0 < h - 1)
                        {
                            exactRect = new Rect(px0, py0, px1 - px0, py1 - py0);
                        }
                    }
                }
                finally
                {
                    if (borrowed)
                    {
                        try
                        {
                            cam.targetTexture = oldTex;
                            cam.clearFlags = oldFlags;
                            cam.backgroundColor = oldBg;
                            cam.cullingMask = oldMask;
                            cam.orthographic = oldOrtho;
                            cam.orthographicSize = oldSize;
                            cam.fieldOfView = oldFov;
                            cam.aspect = oldAspect;
                            cam.transform.position = oldPos;
                            cam.transform.rotation = oldRot;
                        }
                        catch { }
                    }
                }

                float cov = ReadCoverage(rt, w, h);
                LastCoverage = cov;
                string png = DumpPng(rt, w, h, cardName);

                // 裁掉四周透明边：RenderTexture 按包围盒拍，四周总会留白，
                // 贴进面板就是一圈黑框（真机被指出「卡牌周围留空一圈黑色」）。
                var cropped = exactRect.width > 2f ? CropRect(rt, w, h, exactRect, cardName) : null;
                if (cropped == null) cropped = CropTransparent(rt, w, h, cardName);
                if (cropped != null) return cropped;
                Say("整卡截图 " + cardName
                    + " png=" + png
                    + " 相机=" + cam.name
                    + " 正交=" + (halfH * 1.06f).ToString("0.###")
                    + " 覆盖率=" + cov.ToString("0.###"));

                if (cov < 0.02f)
                {
                    Why("整卡截图基本是空的（覆盖率=" + cov.ToString("0.###") + "）：" + cardName);
                    UnityEngine.Object.Destroy(rt);
                    return null;
                }
                return rt;
            }
            finally
            {
                UnityEngine.Object.Destroy(go);
            }
        }

        /// <summary>
        /// 把一张真卡的每一层 sprite 搬进 UI 画布，返回画出来的层数（0 = 失败）。
        ///
        /// 卡牌本体是「一堆世界空间 SpriteRenderer 叠出来的」——卡框、美术图、卡名图、升级装饰，
        /// 各自有 `sortingOrder`。相机截图那条路要跨 URP / 渲染层 / 卡牌出现动画（克隆出来的卡第 0
        /// 帧 alpha 常常还是 0）好几道坎，一旦哪道不对，用户看到的就是一块空框（真机 m01188）。
        /// 这里改成：按每层在卡片包围盒里的**相对位置 / 相对大小**把 sprite 摆成 UI Image，
        /// 严格按 `sortingOrder` 叠 —— 结果是同一张卡，但完全不依赖相机和动画帧。
        /// </summary>
        internal static int BuildCardUI(Transform parent, string cardName, Vector2 pos, Vector2 size)
        {
            if (parent == null || string.IsNullOrEmpty(cardName)) return 0;
            Probe();

            Behaviour card = null;
            var go = Spawn(cardName, out card, false);
            if (go == null) { Why("卡面分层：克隆不出卡：" + cardName); return 0; }

            GameObject box = null;
            try
            {
                var rs = go.GetComponentsInChildren<SpriteRenderer>(true);
                var layers = new List<SpriteRenderer>();
                Bounds b = default(Bounds);
                bool any = false;
                foreach (var r in rs)
                {
                    if (r == null || r.sprite == null) continue;   // 没贴图的层画不出来，也不算进包围盒
                    layers.Add(r);
                    if (!any) { b = r.bounds; any = true; }
                    else b.Encapsulate(r.bounds);
                }

                if (!any || layers.Count == 0)
                {
                    Why("卡面分层：这张卡没有带贴图的 SpriteRenderer：" + cardName);
                    return 0;
                }

                if (b.size.x < 0.0001f || b.size.y < 0.0001f)
                {
                    Why("卡面分层：包围盒是扁的（" + b.size.x + "x" + b.size.y + "）：" + cardName);
                    return 0;
                }

                // 叠放顺序照游戏自己的 sortingOrder，同序按名字稳定排。
                layers.Sort(delegate (SpriteRenderer x, SpriteRenderer y)
                {
                    int c = x.sortingOrder.CompareTo(y.sortingOrder);
                    if (c != 0) return c;
                    return string.CompareOrdinal(x.name, y.name);
                });

                box = new GameObject("CardLayers", typeof(RectTransform));
                var crt = (RectTransform)box.transform;
                crt.SetParent(parent, false);
                crt.anchorMin = crt.anchorMax = new Vector2(0.5f, 0.5f);
                crt.pivot = new Vector2(0.5f, 0.5f);
                crt.anchoredPosition = pos;
                crt.sizeDelta = size;

                int n = 0;
                foreach (var sr in layers)
                {
                    Bounds sb = sr.bounds;

                    float nx = (sb.center.x - b.min.x) / b.size.x;
                    float ny = (sb.center.y - b.min.y) / b.size.y;
                    float w = sb.size.x / b.size.x;
                    float h = sb.size.y / b.size.y;
                    if (w < 0.001f || h < 0.001f) continue;

                    // 卡牌出现动画会把颜色从透明渐变上来，克隆体停在第 0 帧 —— 一律按不透明画。
                    var col = sr.color;
                    if (col.a < 0.05f) col.a = 1f;

                    var img = CoopStyle.NewImage(crt, "L" + n,
                                                 new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                                 new Vector2((nx - 0.5f) * size.x, (ny - 0.5f) * size.y),
                                                 new Vector2(w * size.x, h * size.y),
                                                 col, sr.sprite);
                    if (img == null) continue;
                    img.preserveAspect = false;
                    img.raycastTarget = false;
                    Say("卡面层[" + n + "] " + sr.name
                        + " 世界=" + sb.size.x.ToString("F2") + "x" + sb.size.y.ToString("F2")
                        + " 归一=" + w.ToString("F3") + "x" + h.ToString("F3")
                        + " 像素=" + (w * size.x).ToString("F0") + "x" + (h * size.y).ToString("F0")
                        + " 位置=" + ((nx - 0.5f) * size.x).ToString("F0") + "," + ((ny - 0.5f) * size.y).ToString("F0")
                        + " order=" + sr.sortingOrder
                        + " 贴图=" + (sr.sprite != null ? sr.sprite.name + "(" + sr.sprite.rect.width + "x" + sr.sprite.rect.height + ")" : "无")
                        + " 色=" + ColorUtility.ToHtmlStringRGBA(col));
                    n++;
                }

                // ── 文字层 ──────────────────────────────────────────────
                // 真卡上的卡名 / 说明 / 费用都是世界空间的 TMP_Text。只搬 SpriteRenderer
                // 会得到一张没有字的空卡，所以这里按同一套"包围盒 → 归一化 → 像素"映射把文字也搬过来。
                int tn = 0;
                try
                {
                    foreach (var t in go.GetComponentsInChildren<TMPro.TMP_Text>(true))
                    {
                        if (t == null || !t.enabled) continue;
                        string s = t.text;
                        if (string.IsNullOrEmpty(s)) continue;
                        if (t.color.a < 0.05f) continue;

                        var trt = t.rectTransform;
                        if (trt == null) continue;
                        var c4 = new Vector3[4];
                        trt.GetWorldCorners(c4);
                        float x0 = Mathf.Min(Mathf.Min(c4[0].x, c4[1].x), Mathf.Min(c4[2].x, c4[3].x));
                        float x1 = Mathf.Max(Mathf.Max(c4[0].x, c4[1].x), Mathf.Max(c4[2].x, c4[3].x));
                        float y0 = Mathf.Min(Mathf.Min(c4[0].y, c4[1].y), Mathf.Min(c4[2].y, c4[3].y));
                        float y1 = Mathf.Max(Mathf.Max(c4[0].y, c4[1].y), Mathf.Max(c4[2].y, c4[3].y));

                        float wpx = (x1 - x0) / b.size.x * size.x;
                        float hpx = (y1 - y0) / b.size.y * size.y;
                        if (wpx < 2f || hpx < 2f) continue;

                        float cxp = ((x0 + x1) * 0.5f - b.min.x) / b.size.x - 0.5f;
                        float cyp = ((y0 + y1) * 0.5f - b.min.y) / b.size.y - 0.5f;

                        var txt = CoopStyle.NewText(crt, "T" + tn, s, 24f, t.color,
                                                    t.alignment,
                                                    new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                                                    new Vector2(cxp * size.x, cyp * size.y),
                                                    new Vector2(wpx, hpx));
                        if (txt == null) continue;

                        // 让 TMP 自己贴着这个像素框排版，省掉世界单位/点/canvasScale 三层换算。
                        txt.textWrappingMode = t.textWrappingMode;
                        txt.enableAutoSizing = true;
                        txt.fontSizeMin = 6f;
                        txt.fontSizeMax = 160f;
                        txt.raycastTarget = false;
                        tn++;
                    }
                }
                catch (Exception e)
                {
                    Why("卡面文字层出错：" + e.GetType().Name + " " + e.Message);
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 卡面分层：" + cardName
                    + " 层数=" + n + "/" + layers.Count
                    + " 包围盒=" + b.size.x.ToString("0.##") + "x" + b.size.y.ToString("0.##")
                    + " 文字层=" + tn);
                return n;
            }
            catch (Exception e)
            {
                Why("卡面分层出错：" + e.GetType().Name + " " + e.Message);
                return 0;
            }
            finally
            {
                // **只删临时克隆出来的那张真卡**。
                // `box`（CardLayers）是我们要留在面板上的东西，千万不能在这里删 ——
                // 0.2.9 就是在这里把它删了，于是日志报"分层=8/8"、屏幕上却只有灰底
                // （层数是在删之前数完的，所以日志看着一切正常）。用户 m01407 / m01422 看到的就是这个。
                UnityEngine.Object.Destroy(go);
            }
        }

        /// <summary>把渲染结果读回来，算非透明像素占比（0..1）。纯诊断用，读一次就扔。</summary>
        /// <summary>把贴图裁到「非透明像素的最小外接矩形」，返回新贴图（失败返回 null）。</summary>
        private static Texture2D CropTransparent(RenderTexture rt, int w, int h, string cardName)
        {
            var prev = RenderTexture.active;
            Texture2D src = null;
            try
            {
                RenderTexture.active = rt;
                src = new Texture2D(w, h, TextureFormat.RGBA32, false);
                src.ReadPixels(new Rect(0f, 0f, w, h), 0, 0);
                src.Apply(false, false);
                var px = src.GetPixels32();

                int x0 = w, y0 = h, x1 = -1, y1 = -1;
                for (int y = 0; y < h; y++)
                {
                    int row = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        if (px[row + x].a <= 6) continue;
                        if (x < x0) x0 = x;
                        if (x > x1) x1 = x;
                        if (y < y0) y0 = y;
                        if (y > y1) y1 = y;
                    }
                }
                if (x1 < x0 || y1 < y0) { Say("裁边：整张都是空的 " + cardName); return null; }

                int cw = x1 - x0 + 1, ch = y1 - y0 + 1;
                if (cw < 8 || ch < 8) { Say("裁边：内容太小 " + cw + "x" + ch); return null; }

                var dst = new Texture2D(cw, ch, TextureFormat.RGBA32, false);
                var crop = src.GetPixels(x0, y0, cw, ch);
                var crop32 = new Color32[crop.Length];
                for (int i = 0; i < crop.Length; i++) crop32[i] = crop[i];
                dst.SetPixels32(crop32);
                dst.Apply(false, false);
                dst.wrapMode = TextureWrapMode.Clamp;
                dst.filterMode = FilterMode.Bilinear;
                Say("裁边 " + cardName + "：" + w + "x" + h + " → " + cw + "x" + ch);
                return dst;
            }
            catch (Exception e)
            {
                Why("裁边出错：" + e.GetType().Name + " " + e.Message);
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                if (src != null) UnityEngine.Object.Destroy(src);
            }
        }

        /// <summary>
        /// 按给定矩形裁一刀（坐标原点在左下角，和 ReadPixels 一致）。
        /// 和 CropTransparent 的区别：这里不猜内容在哪，矩形是相机投影算出来的，一定准。
        /// </summary>
        private static Texture2D CropRect(RenderTexture rt, int w, int h, Rect r, string cardName)
        {
            var prev = RenderTexture.active;
            Texture2D src = null;
            try
            {
                int x0 = Mathf.Clamp(Mathf.FloorToInt(r.x), 0, w - 1);
                int y0 = Mathf.Clamp(Mathf.FloorToInt(r.y), 0, h - 1);
                int cw = Mathf.Clamp(Mathf.FloorToInt(r.width), 1, w - x0);
                int ch = Mathf.Clamp(Mathf.FloorToInt(r.height), 1, h - y0);
                if (cw < 8 || ch < 8) { Say("裁边(解析)：区域太小 " + cw + "x" + ch); return null; }

                RenderTexture.active = rt;
                src = new Texture2D(w, h, TextureFormat.RGBA32, false);
                src.ReadPixels(new Rect(0f, 0f, w, h), 0, 0);
                src.Apply(false, false);

                var dst = new Texture2D(cw, ch, TextureFormat.RGBA32, false);
                var crop = src.GetPixels(x0, y0, cw, ch);
                var crop32 = new Color32[crop.Length];
                for (int i = 0; i < crop.Length; i++) crop32[i] = crop[i];
                dst.SetPixels32(crop32);
                dst.Apply(false, false);
                dst.wrapMode = TextureWrapMode.Clamp;
                dst.filterMode = FilterMode.Bilinear;
                Say("裁边(解析) " + cardName + "：" + w + "x" + h + " → " + cw + "x" + ch);
                return dst;
            }
            catch (Exception e)
            {
                Why("裁边(解析)出错：" + e.GetType().Name + " " + e.Message);
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                if (src != null) UnityEngine.Object.Destroy(src);
            }
        }

        /// <summary>把拍出来的贴图存成 PNG，放在 BepInEx 根目录，方便直接看文件判断拍成了什么。</summary>
        internal static string DumpPng(RenderTexture rt, int w, int h, string cardName)
        {
            // 默认一个字节都不写：这些 PNG 只是当初调卡面时的取证产物，从来没有被读回来用，
            // 却会在每个玩家的 plugins\DiceomancerCoop\ 里堆一堆 DiceomancerCoop.shot_卡名.png。
            // 要抓卡面截图排查时设环境变量 DICE_COOP_CARDSHOT=1。
            if (Environment.GetEnvironmentVariable("DICE_COOP_CARDSHOT") != "1") return null;
            var prev = RenderTexture.active;
            Texture2D t = null;
            try
            {
                RenderTexture.active = rt;
                t = new Texture2D(w, h, TextureFormat.RGBA32, false);
                t.ReadPixels(new Rect(0f, 0f, w, h), 0, 0);
                t.Apply(false, false);

                string root = null;
                try
                {
                    var asm = typeof(DiceCoopPlugin).Assembly;
                    var paths = asm.GetType("BepInEx.Paths");
                    if (paths != null)
                    {
                        var f = paths.GetField("BepInExRootPath", BindingFlags.Public | BindingFlags.Static);
                        if (f != null) root = f.GetValue(null) as string;
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(root))
                    root = System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);

                string safe = cardName == null ? "null" : cardName.Replace('/', '_').Replace('\\', '_');
                string path = System.IO.Path.Combine(root, "DiceomancerCoop.shot_" + safe + ".png");
                System.IO.File.WriteAllBytes(path, t.EncodeToPNG());
                return path;
            }
            catch (Exception e)
            {
                Why("存截图 PNG 出错：" + e.GetType().Name + " " + e.Message);
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                if (t != null) UnityEngine.Object.Destroy(t);
            }
        }

        private static bool _autoDumped;

        /// <summary>战场里自动拍一张（只拍一次），不需要人去点面板。</summary>
        internal static void AutoDump(string cardName)
        {
            if (_autoDumped) return;
            _autoDumped = true;
            try
            {
                var tex = Shot(cardName, 512, 720);
                Say("自动拍卡面 " + cardName + " → " + (tex == null ? "失败（贴图为空）" : "成功"));
            }
            catch (Exception e) { Why("自动拍卡面出错：" + e.GetType().Name + " " + e.Message); }
        }

        private static float ReadCoverage(RenderTexture rt, int w, int h)
        {
            var prev = RenderTexture.active;
            Texture2D t = null;
            try
            {
                RenderTexture.active = rt;
                t = new Texture2D(w, h, TextureFormat.RGBA32, false);
                t.ReadPixels(new Rect(0f, 0f, w, h), 0, 0);
                t.Apply(false, false);
                var px = t.GetPixels32();
                int step = Mathf.Max(1, px.Length / 4096);
                int total = 0, solid = 0;
                for (int i = 0; i < px.Length; i += step)
                {
                    total++;
                    if (px[i].a > 8) solid++;
                }
                return total == 0 ? 0f : (float)solid / total;
            }
            catch (Exception e)
            {
                Why("读截图覆盖率出错：" + e.GetType().Name + " " + e.Message);
                return 1f;   // 读不出来就当能用，不要因为诊断把功能关掉
            }
            finally
            {
                RenderTexture.active = prev;
                if (t != null) UnityEngine.Object.Destroy(t);
            }
        }

        private static object GetCardSo(string cardName)
        {
            if (_cardDataManager == null || _mGetCardSo == null) return null;
            var mgr = FindManager();
            if (mgr == null) { Why("拿不到 CardDataManager 实例"); return null; }
            try
            {
                var so = _mGetCardSo.Invoke(mgr, new object[] { cardName });
                if (so == null) { Why("GetCardSoByName 返回 null：" + cardName); return null; }
                // 查不到时游戏会回一张 EmptyCard，名字对不上就不认
                if (_fSoName != null)
                {
                    var got = _fSoName.GetValue(so) as string;
                    if (!string.IsNullOrEmpty(got) && got != cardName)
                    {
                        Why("卡库里没有这张：" + cardName);
                        return null;
                    }
                }
                return so;
            }
            catch (Exception e) { Why("GetCardSo:" + e.Message); return null; }
        }

        /// <summary>CardDataManager 是 MonoBehaviour：先找静态 Instance，再全场扫一遍。</summary>
        private static object FindManager()
        {
            if (_manager != null) return _manager;
            try
            {
                var t = _cardDataManager;
                var p = t.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (p != null) _manager = p.GetValue(null, null);
                if (_manager == null)
                {
                    var f = t.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f != null) _manager = f.GetValue(null);
                }
                if (_manager == null)
                {
                    var all = Resources.FindObjectsOfTypeAll(t);
                    if (all != null)
                    {
                        for (int i = 0; i < all.Length; i++)
                        {
                            if (all[i] != null) { _manager = all[i]; break; }
                        }
                    }
                }
            }
            catch (Exception e) { Why("FindManager:" + e.Message); }
            return _manager;
        }

        private static object FindLiveCard()
        {
            try
            {
                var all = Resources.FindObjectsOfTypeAll(_cardBaseType);
                if (all == null) return null;
                for (int i = 0; i < all.Length; i++)
                {
                    var c = all[i] as Component;
                    if (c == null) continue;
                    var go = c.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    if (go.scene.name == null) continue;      // 预制体资源不算
                    return c;
                }
            }
            catch (Exception e) { Why("FindLiveCard:" + e.Message); }
            return null;
        }

        /// <summary>我们克隆出来的展示用卡牌：销毁时跳过游戏自己的清理逻辑（战斗外它是 null，会空引用）。</summary>
        internal static void Install(HarmonyLib.Harmony harmony)
        {
            try
            {
                Probe();
                if (_cardBaseType == null) return;
                var onDestroy = _cardBaseType.GetMethod("OnDestroy", Any, null, Type.EmptyTypes, null);
                if (onDestroy == null) { Why("没有 CardBase.OnDestroy 可挂"); return; }
                var prefix = typeof(TeammateCardView).GetMethod(nameof(SkipDestroy),
                    BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(onDestroy, prefix: new HarmonyLib.HarmonyMethod(prefix));
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] ✔ 卡牌销毁：展示用克隆跳过游戏清理");
            }
            catch (Exception e) { Why("Install:" + e.Message); }
        }

        /// <summary>返回 false = 跳过游戏原本的 OnDestroy。顺手把展示用卡牌移出登记表，不留引用。</summary>
        private static bool SkipDestroy(object __instance)
        {
            if (__instance == null) return true;
            return !_ours.Remove(__instance);
        }

        private static Type FindType(string fullName)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return null;
                var t = asm.GetType(fullName, false);
                if (t != null) return t;
                var all = asm.GetTypes();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].Name == fullName) return all[i];
                }
            }
            catch { }
            return null;
        }

        private static bool _warned;

        private static void Why(string s)
        {
            if (_warned) return;
            _warned = true;
            try { DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 原生卡面用不了：" + s); } catch { }
        }

        /// <summary>诊断专用：**每条都打**。`Why` 只打第一条，逐层/逐次的信息不能用它。</summary>
        internal static void Say(string s)
        {
            try { DiceCoopPlugin.Log?.LogInfo("[Coop][队友] " + s); } catch { }
        }
    }
}
