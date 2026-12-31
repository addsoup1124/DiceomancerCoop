using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;
using TMPro;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 篝火复活队友。
    ///
    /// 规则（用户 m05196 / m01969 / m02072）：
    ///   · 一个人在某个地点打怪、其他人都不在，他倒下了 → 暂时死亡，这局不结束；
    ///   · 别人可以在**任意一个篝火**把他复活，没有固定复活点；
    ///   · 复活和「休息回血 / 骰子充能」相斥：一次篝火只能做一件事；
    ///   · 大原则：**不自动复活**（那等于死亡机制失效，永远输不了）。
    ///
    /// 界面（用户 m02072 定的做法，取代原来的自绘面板 + 0.5 秒轮询）：
    ///   · 进篝火时（`RestSceneManager.OpenRestScene` 的后置事件）**克隆一张原生选项卡**，
    ///     改成本联机的「复活队友」—— 卡面 / 字体 / 位置全是原生的；
    ///   · 没人倒下 → 卡在，但**变灰且点不动**；有队友倒下 → 点亮，点一下就在这个篝火救人；
    ///   · 没有轮询：状态变化来自 `PlayerStateSync.Changed`，篝火关闭来自 `RestSceneManager.Close`。
    ///
    /// 怎么算"占用了这次篝火"：游戏的篝火选项点击 = `new CommandRest(RestType, 数值)` + `WorldManager.LeaveRestScene()`
    /// （IL 实录 `Rest.RestOptionHeal::OnPointerClick`）。复活走"离开篝火但不做任何休息"。
    /// </summary>
    internal static class ReviveSync
    {
        private static bool _failed, _resolved;

        private static Type _restSceneType, _optionType;
        private static object _restScene;               // 当前开着的 RestSceneManager
        private static Type _worldManagerType;
        private static MethodInfo _leaveRest;
        private static object _worldManager;

        // 克隆出来的那张卡
        private static GameObject _card;                 // 克隆体根节点
        private static GameObject _source;               // 克隆来源（原生卡）
        private static CanvasGroup _group;               // 变灰 / 点亮
        private static Button _btn;                      // 点击（原生卡的点击行为已禁掉）
        private static TMP_Text _label;                  // 卡面标题文字
        private static int _downCount = -1;              // 上次刷新时的倒下人数（只用于日志）

        internal static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                var asm = StaticReferences.GameAssembly();

                _restSceneType = asm.GetType("Rest.RestSceneManager");
                _optionType = asm.GetType("Rest.RestOptionBase");

                _worldManagerType = asm.GetType("World.WorldManager");
                _worldManager = _worldManagerType?.GetField("Instance",
                    BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                _leaveRest = _worldManagerType?.GetMethod("LeaveRestScene", Type.EmptyTypes);

                if (_restSceneType == null || _leaveRest == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ✘ 篝火复活：解析失败（找不到 RestSceneManager / LeaveRestScene）");
                    return;
                }
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 篝火复活解析异常：" + ex.Message);
            }
        }

        /// <summary>
        /// 挂上事件：篝火关闭（`RestSceneManager.Close`）+ 对端状态变化（`PlayerStateSync.Changed`）。
        /// 打开那一侧由 `RestHooks.OpenPostfix` 直接转进来（它本来就挂在这个方法上）。
        /// </summary>
        internal static void Install(HarmonyLib.Harmony harmony)
        {
            Resolve();
            if (_failed) return;

            try
            {
                var close = _restSceneType.GetMethod("Close", Type.EmptyTypes);
                if (close != null)
                {
                    // 前置：**在场景被销毁之前**把卡收进停靠场（关闭后置里再做就晚了 ——
                    // 那时卡已经是"待销毁"的层级成员，跟着场景一起没）。
                    harmony.Patch(close, prefix: new HarmonyLib.HarmonyMethod(
                        typeof(ReviveSync).GetMethod(nameof(ClosePrefix),
                            BindingFlags.NonPublic | BindingFlags.Static)));
                    harmony.Patch(close, postfix: new HarmonyLib.HarmonyMethod(
                        typeof(ReviveSync).GetMethod(nameof(ClosePostfix),
                            BindingFlags.NonPublic | BindingFlags.Static)));
                }

                PlayerStateSync.Changed += OnPlayerStateChanged;

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 篝火复活：事件驱动（进篝火克隆一张原生卡；没人倒下就变灰）");
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][复活] 事件挂载失败：" + ex.Message);
            }
        }

        // ── 谁是"需要被救的人" ─────────────────────────────────────

        /// <summary>找一个已倒下、还没被复活的队友座位号；没有返回 -1。</summary>
        internal static int FindDownTeammate()
        {
            var list = DownTeammates();
            return list.Count > 0 ? list[0] : -1;
        }

        /// <summary>所有倒下的队友（座位号）。房间设置「倒下的全救」时一次救这么多个。</summary>
        internal static List<int> DownTeammates()
        {
            var list = new List<int>();
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return list;
                if (DeathSync.SelfDown) return list;          // 我自己都躺了，没法救人

                var roster = rt.Roster;
                if (roster == null) return list;

                int me = DiceCoopPlugin.LocalPeerIndex;
                for (int i = 0; i < roster.Count; i++)
                {
                    int seat = roster[i];
                    if (seat == me) continue;
                    var st = PlayerStateSync.StateOf(seat);
                    if (st != null && st.Down == 1) list.Add(seat);
                }
            }
            catch { }
            return list;
        }

        // ── 发起复活 ───────────────────────────────────────────────

        /// <summary>把队友救起来：广播 + 占用这次篝火。</summary>
        internal static bool Revive(int seat)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || seat < 0) return false;

            // 原生卡在命令忙碌时是直接忽略点击的（`RestOptionHeal::OnPointerClick` 开头
            // 就查 `PlayerCommandHandler.Instance.GetIsCommandBusy()` 并 ret）。这里照抄，
            // 但必须在**发报文之前**查 —— 不然人会复活、篝火却没被关掉。
            if (IsCommandBusy())
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][复活] 有命令正在结算，这次没执行（等它结束再点）");
                return false;
            }

            int pct = DeathSync.RevivePercent < 1 ? 1 : (DeathSync.RevivePercent > 100 ? 100 : DeathSync.RevivePercent);
            bool all = RoomSettings.ReviveAll;

            try
            {
                if (all)
                {
                    // 一次把倒下的全救起来：报文只带"百分比"，每个人按自己的上限算血量
                    // （各自的 MaxHp 只有自己最清楚，传百分比才不会有取整偏差）。
                    var actAll = new ReviveAction
                    {
                        Target = -1,
                        All = 1,
                        Pct = pct,
                        NodeIndex = PresenceSync.LocalNodeIndex(),
                        FromPeer = DiceCoopPlugin.LocalPeerIndex
                    };
                    Sync.Send(actAll);
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop][复活] 在篝火把**所有**倒下的队友救起来（每人 {pct}%）—— 这次篝火不再休息");
                }
                else
                {
                    var st = PlayerStateSync.StateOf(seat);
                    int max = st != null && st.MaxHp > 0 ? st.MaxHp : 1;
                    int hp = Mathf.Max(1, max * pct / 100);

                    var act = new ReviveAction
                    {
                        Target = seat,
                        Hp = hp,
                        Pct = pct,
                        NodeIndex = PresenceSync.LocalNodeIndex(),
                        FromPeer = DiceCoopPlugin.LocalPeerIndex
                    };
                    Sync.Send(act);
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop][复活] 在篝火把 P{seat} 救起来（{hp} / {max}，{pct}%）—— 这次篝火不再休息");
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][复活] 广播失败：" + ex.Message);
                return false;
            }

            // 占用这次篝火：直接离开篝火场景，不做任何休息。
            // 相斥就体现在这里 —— 离开之后这一处篝火已经用掉了，休息/充能都点不到了。
            //
            // 和原生卡走的是同一条出口（`RestOptionHeal::OnPointerClick` 的 IL_0021~IL_0026）：
            //   `WorldManager.LeaveRestScene()` → `RestSceneManager.Close()` + `WorldManager.MapDisengage()`
            // 区别只是原生卡会先 `new CommandRest(restType, 数值)` 把休息效果入队，我们不入队。
            // IL 依据（`CommandRest/<Execute>d__3::MoveNext`）：restType 0=短休 40%（至尊 30%）、
            // 1=指定数值、2=长休 75%；篝火节点离开走 `MapDisengage` 的 else 分支 → `CommandWorldPhase(1)`，
            // 也就是"这处篝火被用掉了"，但没有任何回血 —— 正好是"复活但不休息"。
            try
            {
                // 这一格就是**被用掉的篝火**：救完人离开，它跟"休息完离开"是同一种结局，
                // 地图上要正常打勾（用户 m05448 实测：以前这里跳过打勾，结果篝火用完还是"没完成"）。
                // 所以不再登记 `SkipNextVisited` —— 让 `MapDisengage` 那条原版路径把这一格标完。
                _leaveRest.Invoke(_worldManager ?? CurrentWorldManager(), null);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][复活] 离开篝火失败：" + ex.Message);
            }

            UiRecycle.Park(_card);   // 收起来留着，下次进篝火直接挂回去
            return true;
        }

        /// <summary>命令队列是否正忙（原生卡同一套判断：`PlayerCommandHandler.Instance.GetIsCommandBusy()`）。</summary>
        private static bool IsCommandBusy()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var t = asm.GetType("Command.PlayerCommandHandler");
                var inst = t?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (inst == null) return false;
                var m = t.GetMethod("GetIsCommandBusy", Type.EmptyTypes);
                return m != null && (bool)m.Invoke(inst, null);
            }
            catch { return false; }
        }

        private static object CurrentWorldManager()        {
            try
            {
                return _worldManagerType?.GetField("Instance",
                    BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            }
            catch { return null; }
        }

        /// <summary>收到别人的复活报文：如果目标是我（或"救全体"），就把自己救起来。</summary>
        internal static ExecuteOutcome ApplyRemote(int target, int hp, int pct, int all, int nodeIndex, int from)
        {
            try
            {
                int me = DiceCoopPlugin.LocalPeerIndex;

                if (all == 1)
                {
                    // 全队一起救：血量按**自己的**上限算，报文里只有百分比
                    if (!DeathSync.SelfDown) return ExecuteOutcome.Applied;

                    int max = DeathSync.MaxHpNow();
                    int p = pct < 1 ? 1 : (pct > 100 ? 100 : pct);
                    int want = max > 0 ? max * p / 100 : 1;
                    if (want < 1) want = 1;

                    DeathSync.ReviveSelf(want);
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][复活] 被 P{from} 在篝火救起来了（全队一起，{p}% → {want}）");
                    // 复活发生在**救人的那个篝火**，不是自己倒下的地方
                    if (nodeIndex >= 0) PresenceSync.TeleportTo(nodeIndex);
                    return ExecuteOutcome.Applied;
                }

                if (target != me)
                {
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][复活] P{from} 在篝火复活了 P{target}");
                    return ExecuteOutcome.Applied;
                }

                DeathSync.ReviveSelf(hp);
                DiceCoopPlugin.Log?.LogInfo($"[Coop][复活] 被 P{from} 在篝火救起来了，血量 {hp}");
                // 复活发生在**救人的那个篝火**，不是自己倒下的地方
                if (nodeIndex >= 0) PresenceSync.TeleportTo(nodeIndex);
                return ExecuteOutcome.Applied;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][复活] 处理失败：" + ex.Message);
                return ExecuteOutcome.Discarded;
            }
        }

        // ── 界面：进篝火克隆一张原生卡 ─────────────────────────────

        /// <summary>篝火打开了（`RestHooks.OpenPostfix` 转发）。</summary>
        internal static void OnRestOpened(object scene)
        {
            if (_failed) return;
            _restScene = scene;

            var src = RestHooks.FirstCardObject(scene);
            if (src == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][复活] 篝火里没有可克隆的原生卡（restOptions 是空的）");
                return;
            }

            try
            {
                // 只在**这一局第一次进篝火**时克隆一次；之后每次进篝火都只是把
                // 已经做好的那张卡挂回去（换父级 + 对齐位置），不重建。
                if (_card == null) BuildCard(src, scene);
                else AttachCard(src, scene);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][复活] 挂复活卡失败：" + ex.Message);
            }
            Refresh("进篝火");
        }

        /// <summary>
        /// 篝火要关了：**趁场景还没被销毁**先把卡收进停靠场（挂到 `DontDestroyOnLoad` 的父级下，
        /// 就脱离了即将被销毁的那棵层级），下次进篝火再挂回去 —— 不重新克隆。
        /// </summary>
        private static void ClosePrefix()
        {
            try { UiRecycle.Park(_card); } catch { }
        }

        private static void ClosePostfix()
        {
            // 前置已经收走了；这里只做状态清理（万一前置没跑到，再收一次，`Park` 是幂等的）
            try { UiRecycle.Park(_card); } catch { }
            _restScene = null;
        }

        /// <summary>对端状态变了 —— 只刷新卡面状态，不做任何轮询。</summary>
        private static void OnPlayerStateChanged(int peer)
        {
            if (_card == null) return;
            Refresh("队友状态变化");
        }

        /// <summary>
        /// **只调用一次**：把原生选项卡克隆成我们自己的"复活队友"卡（剥掉原生点击行为、接上我们的）。
        /// 之后这张卡一直留在 `UiRecycle` 的停靠场里，进篝火时只挂回去，不再克隆。
        /// </summary>
        private static void BuildCard(GameObject src, object scene)
        {
            _source = src;
            var go = UnityEngine.Object.Instantiate(src, src.transform.parent);
            go.name = "CoopReviveCard";
            go.transform.SetAsLastSibling();   // 第一次挂上时也在末尾，和之后 Attach 的位置一致
            _card = go;

            // ① 原生卡的点击行为全部禁掉：Behaviour.enabled=false 之后 Unity 的
            //    ExecuteEvents 不会再往它派发点击（ShouldSendToComponent 会检查 enabled），
            //    卡面视觉仍由它自己的子物体保留 —— 这就是"原生卡面 + 我们自己的行为"。
            int disabled = 0;
            foreach (var c in go.GetComponentsInChildren<Behaviour>(true))
            {
                if (c == null || !c.enabled) continue;
                if (_optionType != null && _optionType.IsInstanceOfType(c)) { c.enabled = false; disabled++; }
            }

            // ①b 原生卡上驱动"能不能点 / 亮还是灰"的那个按钮组件（`Selectable`、`SimpleSpriteButton`）
            //     也必须一起关掉：留着它，第一它会抢先吃掉点击（我们的 Button 就永远收不到），
            //     第二克隆出来的实例没走 `Initialize`，它会把自己画成**禁用色**（用户 m03709：
            //     「选项是灰色的，点不动」）。
            int disabledBtn = 0;
            foreach (var c in go.GetComponentsInChildren<Behaviour>(true))
            {
                if (c == null || !c.enabled) continue;
                if (c is Selectable || c.GetType().Name == "SimpleSpriteButton") { c.enabled = false; disabledBtn++; }
            }

            // ①c 卡面颜色照抄**此刻亮着的原生卡**（关掉按钮组件不会把已经刷灰的颜色还原回来）
            CopyLook(src, go);

            // ② 变灰/点亮用的透明层（不挡点击，只调 alpha）
            _group = go.GetComponent<CanvasGroup>();
            if (_group == null) _group = go.AddComponent<CanvasGroup>();
            _group.alpha = 0.45f;
            _group.blocksRaycasts = true;
            _group.interactable = false;

            // ③ 我们的点击：Button 挂在卡根上，点卡任意位置都算。
            _btn = go.GetComponent<Button>();
            if (_btn == null) _btn = go.AddComponent<Button>();
            var rootImg = go.GetComponent<Image>();
            if (rootImg == null)
            {
                // 卡根上没有接收射线的图形时补一层全透明面（不然点不到）
                rootImg = go.AddComponent<Image>();
                rootImg.color = new Color(0f, 0f, 0f, 0f);
            }
            rootImg.raycastTarget = true;
            _btn.targetGraphic = rootImg;
            _btn.interactable = false;
            _btn.onClick.AddListener(OnClick);

            // ④ 改标题：取卡面里位置最高的那行 TMP 文字
            _label = PickTitle(go);
            if (_label != null) _label.text = "复活队友";
            SetDescription(go, "把倒下的队友拉起来");

            // ⑤ 摆到原生卡序列的末尾（此刻已经在原生父级下，按原生间距推一格）
            try { PlaceCard(src, scene); } catch { }

            _downCount = -1;
            DiceCoopPlugin.Log?.LogInfo("[Coop][复活] 已克隆原生卡作为「复活队友」（原生点击行为禁用 " + disabled
                + " 个 / 按钮组件禁用 " + disabledBtn + " 个）—— 这张卡只做一次，之后进篝火只挂回去");
        }

        /// <summary>把卡上的第二段文字（原生卡写的是效果，比如"恢复12点生命值"）改成本卡真正干的事。</summary>
        private static void SetDescription(GameObject go, string text)
        {
            try
            {
                var texts = go.GetComponentsInChildren<Text>(true);
                for (int i = 0; i < texts.Length; i++)
                {
                    if (texts[i] == null || texts[i] == _label) continue;
                    if (string.IsNullOrEmpty(texts[i].text)) continue;
                    texts[i].text = text;
                    return;
                }
            }
            catch { }
        }

        /// <summary>
        /// 把原生卡此刻的**亮色**照抄到克隆体上（按层级顺序一一对应）。
        /// 关掉按钮组件之后，颜色不会自己回弹，所以必须显式抄一遍。
        /// </summary>
        private static void CopyLook(GameObject src, GameObject go)
        {
            try
            {
                var a = src.GetComponentsInChildren<SpriteRenderer>(true);
                var b = go.GetComponentsInChildren<SpriteRenderer>(true);
                int n = Math.Min(a.Length, b.Length);
                for (int i = 0; i < n; i++)
                    if (a[i] != null && b[i] != null) b[i].color = a[i].color;

                var ia = src.GetComponentsInChildren<Image>(true);
                var ib = go.GetComponentsInChildren<Image>(true);
                n = Math.Min(ia.Length, ib.Length);
                for (int i = 0; i < n; i++)
                    if (ia[i] != null && ib[i] != null) ib[i].color = ia[i].color;

                // 文字也照抄：原生卡被关成"不可用"时会把标题刷成灰色，克隆体上要还原。
                var ta = src.GetComponentsInChildren<Text>(true);
                var tb = go.GetComponentsInChildren<Text>(true);
                n = Math.Min(ta.Length, tb.Length);
                for (int i = 0; i < n; i++)
                    if (ta[i] != null && tb[i] != null) tb[i].color = ta[i].color;
            }
            catch { }
        }

        /// <summary>把已经做好的复活卡挂进当前这个篝火界面（换父级 + 对齐位置），不克隆、不反射。</summary>
        private static void AttachCard(GameObject src, object scene)
        {
            var parent = src.transform.parent;
            if (parent == null) { return; }

            // 位置固定：永远是最后一个。用户 m02273「篝火的卡牌位置也不固定，应该要固定好」。
            // 以前这里是 `src.GetSiblingIndex() + 1`（src = 第一张原生卡 ⇒ 第 2 位），
            // 而第一次进篝火时 `Instantiate` 是把卡挂在末尾的 —— 同一张卡前后出现在两个位置。
            UiRecycle.Attach(_card, parent, -1);
            PlaceCard(src, scene);
            if (_label != null) _label.text = "复活队友";   // 文字可能被收起来时改过
            DiceCoopPlugin.Log?.LogInfo("[Coop][复活] 复活卡挂回篝火（同一张卡，未重建）");
        }

        /// <summary>
        /// 摆位置：父节点有 LayoutGroup 就交给它重排；否则按原生卡之间的**实际间距**往后推一格。
        /// 不再假设"一格 = 160px"之类的常数（格子大小随分辨率/缩放变）。
        /// </summary>
        private static void PlaceCard(GameObject src, object scene)
        {
            var rt = _card.transform as RectTransform;
            if (rt == null) return;

            var parent = src.transform.parent;

            // 跟着原生卡一起被布局排（Horizontal / Vertical / Grid 都会把它当成第 N 个子项）
            if (parent.GetComponent<LayoutGroup>() != null)
            {
                var prt = parent as RectTransform;
                if (prt != null) LayoutRebuilder.ForceRebuildLayoutImmediate(prt);
                return;
            }

            // 没有布局组：按原生卡的实际排布往后推
            var cards = RestHooks.CardObjects(scene);
            var srcRt = src.transform as RectTransform;
            if (cards.Count >= 2 && srcRt != null)
            {
                var a = cards[cards.Count - 2].transform as RectTransform;
                var b = cards[cards.Count - 1].transform as RectTransform;
                if (a != null && b != null)
                {
                    var step = b.anchoredPosition - a.anchoredPosition;
                    rt.anchoredPosition = b.anchoredPosition + step;
                    return;
                }
            }

            if (srcRt != null)
            {
                float w = srcRt.rect.width;
                if (w <= 0f) w = 240f;
                rt.anchoredPosition = srcRt.anchoredPosition + new Vector2(w + 24f, 0f);
            }
        }

        private static TMP_Text PickTitle(GameObject card)
        {
            TMP_Text best = null;
            float bestY = float.NegativeInfinity;
            foreach (var t in card.GetComponentsInChildren<TMP_Text>(true))
            {
                if (t == null) continue;
                float y = t.rectTransform.anchoredPosition.y;
                if (y > bestY) { bestY = y; best = t; }
            }
            return best;
        }

        /// <summary>刷新卡面：有人倒下就点亮，没有就变灰并且点不动。</summary>
        private static void Refresh(string why)
        {
            if (_card == null) return;

            var down = DownTeammates();
            bool can = down.Count > 0;
            bool all = RoomSettings.ReviveAll;

            if (_btn != null) _btn.interactable = can;
            // `CanvasGroup.interactable=false` 会让整棵子树里的 `Selectable` 全部收不到事件 ——
            // 这就是「选项是灰色的，点不动」的真正原因（创建时把它关着，之后忘了打开）。
            if (_group != null) { _group.interactable = can; _group.alpha = can ? 1f : 0.45f; }

            if (_label != null)
            {
                _label.text = can
                    ? (all && down.Count > 1 ? $"复活全体（{down.Count} 人）"
                        : (down.Count > 1 ? $"复活队友（{down.Count} 人）" : "复活队友"))
                    : "复活队友";
            }

            if (down.Count != _downCount)
            {
                _downCount = down.Count;
                DiceCoopPlugin.Log?.LogInfo("[Coop][复活] 复活卡" + (can ? "点亮" : "变灰")
                    + "（" + why + "）：倒下 " + down.Count + " 人");
                if (can) DiceCoopPlugin.Log?.LogInfo("[Coop][复活] " + DescribeCard());
            }
        }

        /// <summary>自查用：把这张卡此刻的实际状态打出来（亮度、能不能点、挂在哪、有没有被隐藏）。</summary>
        internal static string DescribeCard()
        {
            if (_card == null) return "卡=空";
            try
            {
                return "卡=在" + (_card.transform.parent != null ? _card.transform.parent.name : "?")
                    + " 激活=" + _card.activeSelf
                    + " 亮度=" + (_group != null ? _group.alpha.ToString("0.00") : "无")
                    + " 可点=" + (_btn != null ? _btn.interactable.ToString() : "无")
                    + " 停靠=" + UiRecycle.IsParked(_card)
                    + " 倒下人数=" + _downCount;
            }
            catch { return "卡=读取失败"; }
        }

        private static void OnClick()
        {
            int seat = FindDownTeammate();
            if (seat < 0) return;
            DiceCoopPlugin.Log?.LogInfo($"[Coop][复活] 点了「复活 P{seat}」");
            Revive(seat);
        }

        private static void DestroyCard()
        {
            try { if (_card != null) UnityEngine.Object.Destroy(_card); } catch { }
            _card = null; _group = null; _btn = null; _label = null; _downCount = -1;
        }

        internal static void Destroy()
        {
            DestroyCard();
        }
    }
}
