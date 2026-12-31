using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 地图上的玩家位置标记：**原生小人代表我，只为其它座位各克隆一个原生小人**。
    ///
    /// ## 一、IL 实录：原版只有一个"位置小人"在节点间移动
    ///
    /// `World.HeroManager` 只有 `MoveHero` / `ShowHero` / `HideHero` / `.ctor` / `.cctor`，
    /// 三个动作方法**全都只操作 `MapView::hero` 这一个 GameObject**：
    ///     MoveHero: hero.SetActive(true)
    ///               hero.transform.position = 节点.transform.position + HeroManager.OffsetToTheCenter
    ///               hero.transform.localScale = 0 → DOScale(原生值, tween)
    ///               hero.transform.position → DOMove(节点 + 偏移, tween)
    ///     ShowHero: SetActive(true) + localScale=0 → DOScale
    ///     HideHero: DOScale(0)
    /// `MapView::AddHero` 里 `hero = Instantiate(HeroManager.heroPrefab, mapParent.transform)`。
    ///
    /// => **游戏本身只有一个小人实例，代表"当前玩家"；它会在节点间移动、会先缩到 0 再涨回来。**
    ///    游戏没有"每个玩家一个小人"的现成支持，所以联机侧要为**其它座位**各造一个。
    ///
    /// ## 二、三条铁律
    ///
    ///  1. **自己不克隆** —— 原生小人就是我。为"我"再克隆一个 = 一局里凭空多一个人（用户 m11086 的 3 个图标）。
    ///  2. **每个其它座位恰好 1 个常驻克隆体**，克隆源是 `MapView.hero` 的**真实实例**（不是 prefab），
    ///     父级 = **原生小人自己的父级** `MapView.mapParent`（IL `AddHero`：`Instantiate(heroPrefab, mapParent.transform)`；
    ///     mapParent = `mapManager.mapObject` 地图纸根节点，位置 `(0,0,-50)`，地图滚动靠它身上的 `ScrollNonUI`）。
    ///
    ///     **不再挂到节点上**（这是"客人那边小人飘在节点外"的根因）：挂节点要过一遍 `node.lossyScale`（实测 0.75）
    ///     做"世界→本地"换算，节点的缩放/朝向一变（当前节点高亮放大、章节缩放不同），克隆体的渲染尺寸与朝向
    ///     就跟着变，而原生小人**从不会跟着变**。父级跟原生一致 ⇒ 位置/缩放/朝向/渲染层级**逐项同源**，
    ///     只有"哪个节点"来自网络。世界→本地的换算也就彻底不需要了（坐标系本来就是同一个）。
    ///  3. **尺寸基准只有一个：原生小人的本地缩放恒 1**（IL 硬事实，见 `HeroNativeLocal`）。
    ///     父级与原生相同时，克隆体 `localScale = 1 × shrink` 就是"原生尺寸 × shrink"，
    ///     不需要再除以 `node.lossyScale`。
    ///
    /// ## 三、同节点多人（用户 m11101 / m11162）
    ///
    ///   N 人挤同一节点时，**原生那个"我"也一起缩、一起排**，避免一大一小：
    ///   缩放 1→1.00、2→0.72、3→0.60、4→0.52（用户 m11176 要求比 1/sqrt(N) 宽松一点）；
    ///   相邻间隔 = 缩放后宽度 × 0.6，整体在节点中心左右居中。
    ///   离开时把原生小人的 localScale 写回进入前的值，并打自查日志。
    ///   所有变化都是**同一个实例**上的平滑过渡，绝不"先冒出一个新的、再取消旧的"。
    ///
    /// ## 四、曾被踩过的坑（别再踩）
    ///
    ///  * 用 `localScale × 父级lossy ÷ 节点lossy` 推尺寸 → 两机父级/节点缩放不同，差一个量级
    ///    （用户 m11176：一边正常、一边小到看不见）。现在只读 **world** 缩放。
    ///  * 直接用 `Instantiate` 出来的渲染器会继承原生小人**补间中途的 alpha / enabled=false**，
    ///    克隆体就整只透明（用户 m11162：客人那边一个小人都没有）。现在创建后强制 alpha=1 + enabled=true。
    ///  * 拿不到 `MapView.hero` 时不能永远退化成画点，否则"原生小人=我"这条承诺就断了；改成等它出现。
    /// </summary>
    internal static class MapMarkers
    {
        private static bool _failed, _resolved, _heroProbed;
        private static Type _viewType, _nodeIdType;
        private static MethodInfo _getById;
        private static object _view;
        private static FieldInfo _sectionField, _nodeField;
        private static FieldInfo _heroField;        // MapView::hero —— 真实实例，代表"我"
        private static FieldInfo _mapParentField;   // MapView::mapParent —— 原生小人的父级（地图纸根节点）
        private static FieldInfo _camField;         // MapView::cam —— 地图相机（只用于屏幕坐标核对日志）

        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static float _next;
        private static float _nextVerify;
        private static float _nextTrace;
        private static float _lastGoodWidth;

        /// <summary>换位置时的平滑时间（用户要求 0.15~0.2 秒）。</summary>
        private const float MoveSeconds = 0.2f;

        /// <summary>间隔 = 缩放后宽度 × 这个系数（用户指定的 0.6）。</summary>
        private const float SpacingRatio = 0.6f;

        /// <summary>超过这个跨度（换章节/换段）就不插值，直接归位，免得小人横穿整张地图。</summary>
        private const float SnapDistance = 5f;

        /// <summary>N 人同节点的缩放系数（用户 m11176：比 1/sqrt(N) 宽松）。</summary>
        private static float ShrinkFactor(int n)
        {
            switch (n)
            {
                case 1: return 1f;
                case 2: return 0.72f;
                case 3: return 0.60f;
                case 4: return 0.52f;
                default: return n <= 0 ? 1f : 0.45f;
            }
        }

        /// <summary>座位 → 颜色：明亮、低饱和、暖调，配羊皮纸地图（用户 m11162 指定）。</summary>
        private static Color ColorOf(int seat)
        {
            switch (((seat % 4) + 4) % 4)
            {
                case 0: return Hex(0xFF, 0xC4, 0x6B);   // P0 暖橙黄
                case 1: return Hex(0x7F, 0xE0, 0xC0);   // P1 薄荷青
                case 2: return Hex(0xFF, 0xA8, 0xB8);   // P2 淡粉
                default: return Hex(0xC9, 0xA8, 0xFF);  // P3 淡紫
            }
        }

        private static Color Hex(int r, int g, int b)
        {
            return new Color(r / 255f, g / 255f, b / 255f, 1f);
        }

        private sealed class Marker
        {
            public GameObject Go;
            public Transform Tr;
            public Transform Parent;          // 原生小人那个父级（= MapView.mapParent；地图纸重建 = 这个小人跟着没了）
            public int NodeIndex = int.MinValue;
            public Vector3 LocalTarget;
            public Vector3 LocalScaleTarget;
            public bool HasTarget;
            public int InstanceId;
            /// <summary>当前所在格子（打包坐标）与这格的人数 —— 每帧按它们重算缩放用。</summary>
            public int Packed = -1;
            public int GroupCount = 1;
            public SpriteRenderer[] Srs = new SpriteRenderer[0];
        }

        private static readonly Dictionary<int, Marker> _markers = new Dictionary<int, Marker>();
        private static readonly Dictionary<int, int> _lastLoggedId = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> _lastLayoutKey = new Dictionary<int, int>();

        // ── 原生小人（代表"我"）在多人同格时的临时形变 ───────────────────────
        private static bool _heroAdjusted;          // 现在是否正被我们改着
        private static float _heroShrink = 1f;      // 我们给它乘上的系数
        private static int _heroNode = int.MinValue;
        private static Vector3 _heroScaleTarget;

        /// <summary>
        /// 原版小人"原生大小"的 local scale —— **恒为 1**，这是从 IL 里读出来的硬事实，不是采样：
        ///     HeroManager::MoveHero  → hero.transform.localScale = 0; DOScale(1, 0.2)   // 0x005B / 0x0066
        ///     HeroManager::ShowHero  → hero.transform.localScale = 0; DOScale(1, 0.8)   // 0x001C / 0x0026
        ///     HeroManager::HideHero  → DOScale(0)
        /// 曾经在这里"采样当前 localScale 当原值"导致踩坑：客人开场时正好在读秒补间里被抓到 0.23，
        /// 我们把它当原值写回 → 小人被永久钉在 0.23 倍，看起来就像"客人那边一个小人都没有"（用户 m11162）。
        /// </summary>
        private static readonly Vector3 HeroNativeLocal = Vector3.one;

        // ── 解析 ──────────────────────────────────────────────────────────

        internal static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                _viewType = asm.GetType("World.MapView");
                _nodeIdType = asm.GetType("World.NewMap.NodeID");

                _getById = _viewType?.GetMethod("GetMapNodeByID", new[] { _nodeIdType });
                _sectionField = _nodeIdType?.GetField("sectionIndex");
                _nodeField = _nodeIdType?.GetField("nodeIndex");

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _heroField = _viewType?.GetField("hero", Any);
                _mapParentField = _viewType?.GetField("mapParent", Any);
                _camField = _viewType?.GetField("cam", Any);

                if (_viewType == null || _getById == null || _sectionField == null || _heroField == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop] X 地图标记：解析失败（MapView/NodeID/GetMapNodeByID/hero 缺失）");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop] OK 地图标记：已就绪（原生小人=我；只为其它座位各克隆一个，挂在原生小人的父级下、只把位置设到它自己的节点）");
                ProbeHero();
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 地图标记解析异常：" + ex.Message);
            }
        }

        // ── 每 0.4 秒重算一次布局 ─────────────────────────────────────────

        internal static void Tick()
        {
            if (_failed) return;
            if (CoopClock.Seconds < _next) return;
            _next = (float)CoopClock.Seconds + 0.4f;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.RosterCount <= 1) { ClearAll(); RestoreNativeHero(); RestoreNativeColor(); return; }

            int me = LocalSeat();
            var roster = rt.Roster;
            if (roster == null) return;

            int meNode = PresenceSync.LocalNodeIndex();
            // 先记下"我在哪一格"：克隆体的缩放要判断"原生是不是也在这格"（是的话它已经缩过了，
            // 不能再乘一次 ShrinkFactor），这个值必须在下面的 Place 循环之前就位。
            _heroNode = meNode;
            // ★ 2026-10-21 20:1x（用户要求"按节点绘制"）：**不再采样"原生小人相对节点偏了多少"**。
            //   那一段是相对量，换节点/补间途中会采到脏值 → 两个小人"乱飞"。
            //   位置只用两样东西：节点自己的 `transform.position` + 原版 `OffsetToTheCenter` 常量。
            //   `RefreshAnchor` 保留在文件里（诊断/回退用），但常态不再调用。
            int hostSeat = HostSeat(rt);

            // (1) 每个座位在哪个节点 —— **我**来自本机，**队友**来自对方心跳，两个独立来源
            var seatNode = new Dictionary<int, int>();
            var perNode = new Dictionary<int, List<int>>();
            for (int i = 0; i < roster.Count; i++)
            {
                int seat = roster[i];
                int packed = seat == me ? meNode : PresenceSync.PeerNodeIndex(seat);
                if (packed < 0) continue;
                seatNode[seat] = packed;
                List<int> list;
                if (!perNode.TryGetValue(packed, out list)) { list = new List<int>(); perNode[packed] = list; }
                list.Add(seat);
            }
            foreach (var pn in perNode) pn.Value.Sort();   // 排名按座位号，谁左谁右可预期

            var seen = new HashSet<int>();
            int meCount = 0, meSlot = 0;
            foreach (var kv in seatNode)
            {
                int seat = kv.Key;
                int packed = kv.Value;

                List<int> sharing;
                perNode.TryGetValue(packed, out sharing);
                int count = sharing != null ? sharing.Count : 1;
                int slot = sharing != null ? sharing.IndexOf(seat) : 0;

                if (seat == me) { meCount = count; meSlot = slot; _heroNode = packed; continue; }

                seen.Add(seat);
                Place(seat, packed, slot, count, hostSeat);
            }

            // (2) 原生小人：**外观**永远按我的座位色剪影（两端同座位必然同色）；
            //     **尺寸/位置**只在多人同格时缩小排开
            //     ★ 2026-10-21 21:4x：只在**地图界面**上做这件事。商店/战场里地图节点不可见，
            //       把人按节点世界坐标钉住 = 把人从当前画面里拖走（用户报的"小人乱飞"的另一条）。
            ApplyNativeSeatColor(me);
            if (meCount > 1 && MapFlowWatch.OnMapScreen()) AdjustNativeHero(meNode, meSlot, meCount);
            else RestoreNativeHero();

            // (3) 名单里已经没有的座位（含"我自己"的历史残留），把小人收掉
            var gone = new List<int>();
            foreach (var kv in _markers) if (!seen.Contains(kv.Key)) gone.Add(kv.Key);
            for (int i = 0; i < gone.Count; i++)
            {
                if (gone[i] == me)
                    DiceCoopPlugin.Log?.LogWarning("[Coop][位置] 清掉我自己（P" + me + "）的克隆体：" +
                                                   "原生小人已经代表我了，不能有第二个");
                Destroy(gone[i]);
            }

            // (4) 房主/客人只体现在日志里（用户 m11327：不要任何额外装饰/贴片）
            LogNodes(perNode, hostSeat);
            if (CoopClock.Seconds >= _nextVerify) { _nextVerify = (float)CoopClock.Seconds + 2f; Verify(seen, me); }
            if (CoopClock.Seconds >= _nextTrace) { _nextTrace = (float)CoopClock.Seconds + 6f; Trace(seatNode, me, hostSeat); }
        }

        /// <summary>每帧把小人插值挪到目标（父级是节点，所以地图滑动时自动跟随，不会飞）。</summary>
        internal static void Animate()
        {
            if (_failed) return;

            if (_markers.Count > 0)
            {
                float step = Mathf.Clamp01(Time.unscaledDeltaTime / MoveSeconds);
                foreach (var kv in _markers)
                {
                    var m = kv.Value;
                    if (m?.Tr == null || !m.HasTarget || m.Go == null) continue;

                    // ★ 2026-10-21 20:5x（用户："拖拽的时候小人就会乱飞，他可以在半空中"）：
                    //   克隆体是从**原生小人**实例化来的，那个 prefab 身上带 `Animator`
                    //   （走路/呼吸动画）甚至 DOTween 补间，它**会自己改 transform**；
                    //   跟着节点走的同时又被动画拽偏，拖拽地图时就表现为"飘在半空、不在任何节点上"。
                    //   这里每帧把本地坐标**强行按回节点**（不是插值，是赋值），
                    //   动画再怎么改都会被下一帧纠正；节点动，人就跟着动，位置永远等于节点+固定偏移。
                    m.Tr.localPosition = m.LocalTarget;

                    // 每帧跟住原生小人的世界缩放（`HeroLiveWorld` 内部 0.1 秒采样一次）：
                    // 原生被 `AdjustNativeHero` 缩到 0.72 / 回 1.0 / 出场补间，克隆体同步跟。
                    m.LocalScaleTarget = MarkerScale(m, m.Tr.parent, m.Packed);

                    var cs = m.Tr.localScale;
                    if ((cs - m.LocalScaleTarget).sqrMagnitude > 1e-10f)
                        m.Tr.localScale = Vector3.Lerp(cs, m.LocalScaleTarget, step);

                    // 颜色在 LateUpdate 再压一次：原版小人身上带 Animator，动画每帧会重写 SpriteRenderer.color，
                    // 只在创建时染一次会被它盖掉（实测：克隆体一直是原生配色，只有头顶金点变了）。
                    EnsureRenderersVisible(m, kv.Key, false);
                }
            }

            // 原生小人被我们缩小/挪开时，每帧重申一次，压过游戏自己的 DOScale/DOMove 补间
            if (_heroAdjusted) ApplyHeroTarget();

            // 双端配色统一（用户 m11373「双端颜色不太统一」）：
            // 原来只给**克隆体**染色，原生小人（=我）保留游戏自带配色 —— 而自带配色跟职业/存档走，
            // 于是两台机器上「同一个座位」颜色不一样。现在连原生小人一起按 ColorOf(我的座位) 染，
            // 于是 P0 永远是橙、P1 永远是青，无论在哪台机器上看。
            TintNativeHero();
        }

        private static float _nextNativeTint;

        /// <summary>把"我自己那个原生小人"也按座位色染一遍（0.2 秒一次，够跟住 Animator 的重写）。</summary>
        private static void TintNativeHero()
        {
            if (CoopClock.Seconds < _nextNativeTint) return;
            _nextNativeTint = (float)CoopClock.Seconds + 0.2f;
            try
            {
                var go = RealHero();
                if (go == null) return;
                var c = ColorOf(DiceCoopPlugin.LocalPeerIndex);
                // 同样走缓存：这条每 0.2 秒跑一次，原来每次都分配一个数组
                var srs = HeroSrs(go);
                if (srs == null) return;
                for (int i = 0; i < srs.Length; i++)
                {
                    var sr = srs[i];
                    if (sr == null) continue;
                    if (Mathf.Abs(sr.color.r - c.r) > 0.01f || Mathf.Abs(sr.color.g - c.g) > 0.01f ||
                        Mathf.Abs(sr.color.b - c.b) > 0.01f || sr.color.a < 0.99f)
                        sr.color = c;
                }
            }
            catch { }
        }

        // ── 队友小人 ──────────────────────────────────────────────────────

        private static void Place(int seat, int packed, int slot, int count, int hostSeat)
        {
            object nodeObj = FindNode(packed);
            var node = nodeObj as Component;
            if (node == null)
            {
                Marker hidden;
                if (_markers.TryGetValue(seat, out hidden) && hidden != null)
                {
                    if (hidden.Go != null && hidden.Go.activeSelf)
                        DiceCoopPlugin.Log?.LogInfo("[Coop][位置] P" + seat + " 节点=" + packed + "（" +
                            PresenceSync.Describe(packed) + "）找不到节点→先隐藏");
                    if (hidden.Go != null) hidden.Go.SetActive(false);
                    hidden.HasTarget = false;
                }
                else
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][位置] P" + seat + " 节点=" + packed + "（" +
                        PresenceSync.Describe(packed) + "）找不到节点→先隐藏（还没有克隆体）");
                }
                return;
            }

            Marker m;
            if (!_markers.TryGetValue(seat, out m) || m == null)
            {
                m = new Marker { NodeIndex = int.MinValue };
                _markers[seat] = m;
            }

            // ★★ 2026-10-21 20:2x（用户："地图人物偏移还是严重…应该把人物固定在对应地点上"）★★
            //
            // 现在把克隆体**直接挂到节点对象下面**（`node.transform`），而不是挂在地图纸根节点、
            // 每帧自己算世界坐标。这样：
            //   · 节点在哪，人就在哪 —— 拖拽/缩放/相机过场带动节点时，人**天然跟着走**；
            //   · 不需要任何"相对节点偏移"的采样（之前那套相对量就是"乱飞"的来源）；
            //   · 换节点 = 把同一个实例挪到新节点下，不销毁不重建。
            // 缩放用 `MarkerScale` 算：它会除以自己父级链的 lossyScale，所以挂到被缩放过
            // 的节点下面，最终世界大小仍然等于原生小人 —— 不用额外补。
            Transform frame = MapFrame();
            Transform parent = node.transform;
            if (parent == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][位置] P" + seat + " 节点对象没有 Transform，这一轮跳过");
                return;
            }

            // ★ 2026-10-21 21:1x（用户："那个小人在初始节点上，偏离得非常远"）：
            //   位置公式已经证明是对的（日志里 `相对节点=(0.0,0.0)`，完全贴在算出来的那个点上），
            //   所以问题只可能在**算出来的那个节点对象本身找错了** ——
            //   `FindNode(packed)` 用 `(packed/1000, packed%1000)` 造一个 NodeID 去问 View，
            //   一旦它返回的不是画面上那个节点（比如空容器/起点），克隆体就会站到别处。
            //   这里加一行对照日志：**我要的 packed ↔ 实际找到的对象名/坐标**，一次就能分清楚。
            if (_nodeTraceAt < 0f || CoopClock.Seconds - _nodeTraceAt > 3f)
            {
                _nodeTraceAt = (float)CoopClock.Seconds;
                string objName = node.name;
                int objId = node.GetInstanceID();
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][位置] 节点对照：要 packed=" + packed + "（" + PresenceSync.Describe(packed) +
                    "，段=" + (packed / 1000) + " 号=" + (packed % 1000) + "）→ 找到对象「" + objName +
                    "」InstanceID=" + objId + " 世界位置=" + Fmt(node.transform.position) +
                    " localScale=" + Fmt(node.transform.localScale));
            }

            bool created = false;
            if (m.Go == null)
            {
                // 旧实例没了（地图纸重建时父级一起被销毁）；重建一个（不是"先冒一个再取消"）
                bool rebuilding = m.InstanceId != 0;
                if (!Create(m, seat, parent, frame, rebuilding)) return;
                created = true;
            }
            else if (m.Parent != parent)
            {
                // **换节点：同一个实例原地搬家，不销毁、不新建**
                m.Go.transform.SetParent(parent, false);
                m.Parent = parent;
            }

            var tr = m.Go.transform;
            float shrink = ShrinkFactor(count);
            m.Packed = packed;
            m.GroupCount = count;

            // 世界缩放 = **当期原生小人**的世界缩放（每 0.1 秒采样一次 `hero.lossyScale`），
            // 再除以克隆自己父级链的 lossyScale 得到 localScale。见 MarkerScale 的注释。
            Vector3 scale = MarkerScale(m, frame, packed);
            m.LocalScaleTarget = scale;

            // ★ 2026-10-21 21:0x（用户："我要的是节点上"）：
            //   之前这里加了 `Anchor()`（= 原版 `HeroManager.OffsetToTheCenter`，给**原生小人**
            //   用来"站在节点图标上方"的偏移）。实测日志里 `相对节点=(10.3,26.7)` 屏素 ——
            //   图标才 ~40 像素，26 像素往下就掉到图标外面去了，看起来就是"飘在节点旁边/半空"。
            //   克隆体要的是**站在节点上**，所以这里不再加任何游戏偏移，直接落在节点原点；
            //   多人同格时才加一点点横向错开。
            // ★ 2026-10-21 21:4x（用户截图："为啥是斜着排列的，原本不是统一高度吗？就是一排过去"）：
            //   同格多人时，**原生小人**的位置是 `节点 + Anchor() + dx`，而**克隆体**之前只有
            //   `节点 + dx` —— 少加了 `Anchor()`（= `HeroManager.OffsetToTheCenter`，竖直方向那段
            //   约 27 像素）。于是两个人一个高一个低、横向又错开半个间距 ⇒ 摆出来是**斜的**。
            //   现在两边用**同一个**锚点常量，就自然并排成一行（高度一致，只横向错开）。
            //   `Anchor()` 只跟节点走，不含任何"实测相对量"，所以拖地图/换节点都不会带来脏值。
            float d = Spacing(count);
            float dx = count > 1 ? (slot - (count - 1) * 0.5f) * d : 0f;
            Vector3 world = node.transform.position + Anchor() +
                            (dx != 0f ? FrameRight(frame) * dx : Vector3.zero);
            // 父级就是节点自己，所以本地坐标 = 把世界坐标反算到节点空间（dx=0 时就是 0）
            Vector3 localPos = parent.InverseTransformPoint(world);
            m.LocalTarget = localPos;
            m.HasTarget = true;

            // ★ 2026-10-21 20:1x（用户要求）：**直接按节点落位，不再自己插值**。
            //
            // 位置只在两处来源：① 节点自己的 `transform`（现在人就是它的子物体）；
            // ② 原版的 `HeroManager.OffsetToTheCenter` 常量。**不再**去实测
            // "原生小人相对节点偏了多少"（那一段会在换节点/补间途中采到脏值，两个小人就"乱飞"）。
            //
            // 移动也不再由我们 `Lerp`：地图纸/节点/相机的过场本来就是游戏自己在播，
            // 我们挂在节点下 ⇒ 天然跟着游戏自己的过渡走；自己再插一层 0.3 秒的 Lerp
            // 反而会和它打架（跨格时从旧节点一路飞过去，看起来就是"乱飞"）。
            tr.localPosition = localPos;
            if (created) tr.localScale = scale;
            if (created) tr.localRotation = NativeLocalRotation();


            if (!m.Go.activeSelf) m.Go.SetActive(true);
            EnsureRenderersVisible(m, seat);

            if (m.NodeIndex != packed)
            {
                m.NodeIndex = packed;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][位置] P" + seat + RoleTag(seat, hostSeat) + " 小人 " + m.InstanceId + " 移到 " +
                    PresenceSync.Describe(packed) +
                    (count > 1 ? "（同格 " + count + " 人，第 " + slot + " 位，缩放=" + shrink.ToString("0.00") + "）"
                               : "（独占，缩放=1.00）") +
                    " 世界位置=" + Fmt(world) + " localScale=" + Fmt(scale) +
                    "（同一实例，只改父级/位置/缩放，不重建）" +
                    " ｜ 缩放核对：原生worldScale=" + Fmt(Abs3(HeroLiveWorld())) +
                    " 克隆父级worldScale=" + Fmt(Abs3(frame.lossyScale)) +
                    " → 克隆worldScale=" + Fmt(new Vector3(scale.x * frame.lossyScale.x,
                                                           scale.y * frame.lossyScale.y,
                                                           scale.z * frame.lossyScale.z)));
            }
            LogSelfCheck(seat, m);
        }

        /// <summary>
        /// 「净化过的模板」：从一个原生小人实例上剥掉 Animator / Collider 之后的静态占位小人，
        /// **只做一次**，之后永远从它 `Instantiate`（每张地图、每个座位各一次）。
        ///
        /// 为什么不"开局就把所有座位的小人都建好"：这个模组是运行时注入的插件，没有自己的
        /// AssetBundle，小人的 Sprite / 材质 / 动画参数只存在于**游戏当前这张地图上的原生小人实例**里；
        /// 地图没加载出来之前，那份素材根本不在这（`MapView.hero` 为空）。
        /// 所以能做到的是：素材出现的**第一次**把它净化成模板并留起来（`UiRecycle` 停靠场），
        /// 之后每次重建都只是 `Instantiate` 一个已经处理好的对象 —— 不再逐组件反射、不再改层。
        /// </summary>
        private static GameObject _template;

        private static GameObject EnsureTemplate(GameObject heroGo)
        {
            if (_template != null) return _template;
            try
            {
                var go = UnityEngine.Object.Instantiate(heroGo);
                go.name = "CoopMarkerTemplate";
                StripForMarker(go);
                go.SetActive(false);
                UiRecycle.Park(go);
                _template = go;
                DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 已做好小人模板（剥 Animator/Collider 只做这一次），" +
                                            "之后各座位小人从模板实例化");
                return go;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][位置] 做小人模板失败，退回逐个现剥：" + ex.Message);
                return null;
            }
        }

        /// <summary>把克隆来的小人剥成静态占位：关掉会自己改 transform 的动画/导演，关掉所有碰撞体。</summary>
        private static void StripForMarker(GameObject go)
        {
            // ★ 2026-10-21 20:5x（用户："拖拽的时候小人乱飞，能飘在半空"）：
            //   克隆体身上带着原生小人的 **Animator / Animation / 早期 DOTween 补间**，
            //   它们会自己改 transform —— 于是"挂在节点下"也照样被拽走。
            //   这里把动画组件全部关掉：我们只要一个静态的"占位小人"，
            //   位置由 `Animate()` 每帧按节点强行赋值（双保险）。
            foreach (var c in go.GetComponentsInChildren<Component>(true))
            {
                if (c == null) continue;
                var n = c.GetType().Name;
                if (n != "Animator" && n != "Animation" && n != "PlayableDirector") continue;
                try
                {
                    var p = c.GetType().GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
                    if (p != null && p.CanWrite) p.SetValue(c, false, null);
                }
                catch { }
            }

            // 不挡节点点击：原版小人身上可能带 Collider/Collider2D，全部关掉
            // （插件不引用 Physics 模块，泛型会 CS1069，所以按类型名反射设 enabled）
            foreach (var c in go.GetComponentsInChildren<Component>(true))
            {
                if (c == null) continue;
                var n = c.GetType().Name;
                if (n != "Collider" && n != "Collider2D" && n != "BoxCollider" && n != "BoxCollider2D" &&
                    n != "CapsuleCollider" && n != "CapsuleCollider2D" && n != "CircleCollider2D" &&
                    n != "PolygonCollider2D" && n != "SphereCollider") continue;
                try
                {
                    var p = c.GetType().GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
                    if (p != null && p.CanWrite) p.SetValue(c, false, null);
                }
                catch { }
            }
        }

        /// <summary>造这个座位唯一的小人：从"净化模板"实例化（模板不存在时先用原生小人现剥一份）。</summary>
        private static bool Create(Marker m, int seat, Transform node, Transform frame, bool rebuilding)
        {
            ProbeHero();
            var heroGo = RealHero();
            if (heroGo == null)
            {
                // 拿不到原生小人就**先不造**（否则会留下一个和原生不一样大小的假小人），等它出现再补。
                DiceCoopPlugin.Log?.LogWarning("[Coop][位置] P" + seat + " 还没有原生小人（MapView.hero 为空），" +
                                               "这一轮先不创建，等它就绪");
                return false;
            }

            GameObject go;
            try
            {
                var tpl = EnsureTemplate(heroGo);
                if (tpl != null)
                {
                    go = UnityEngine.Object.Instantiate(tpl);   // 从净化好的模板实例化（不再逐组件反射）
                    go.SetActive(true);
                }
                else
                {
                    go = UnityEngine.Object.Instantiate(heroGo);
                    StripForMarker(go);
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][位置] P" + seat + " 克隆原生小人失败：" + ex.Message);
                return false;
            }

            go.name = "CoopMarker_P" + seat;
            go.transform.SetParent(node, false);   // ★ 父级必须是**节点自己**（原来这里是 frame，克隆体因此不跟着节点走）

            // 和节点同 layer，保证地图相机看得见
            int layer = node.gameObject.layer;
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
                if (t != null) t.gameObject.layer = layer;

            m.Go = go;
            m.Tr = go.transform;
            m.Parent = node;   // ★ 记成节点（原来记的是 frame，导致 Place 里误判"父级没变"）
            m.InstanceId = go.GetInstanceID();
            m.NodeIndex = int.MinValue;
            m.HasTarget = false;

            m.Srs = go.GetComponentsInChildren<SpriteRenderer>(true);
            Tint(m, seat);
            EnsureRenderersVisible(m, seat);
            RaiseSorting(m);

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][位置] P" + seat + (rebuilding ? " 小人重建（地图纸被重建，旧实例随之销毁）：" : " 小人已克隆：") +
                "InstanceID=" + m.InstanceId +
                " 父级=" + frame.name + "（与原生小人同一父级，世界缩放恒=" + Fmt(HeroCanonicalWorld()) +
                "；hero当前localScale=" + Fmt(heroGo.transform.localScale) + " 仅作参考，不参与计算）" +
                " 宿主节点=" + node.name + " 节点worldScale=" + Fmt(Abs3(node.lossyScale)) +
                " 渲染器=" + m.Srs.Length + "（此后一直复用这一个）");
            return true;
        }

        /// <summary>
        /// 克隆体的 localScale = **当期原生小人的世界缩放** ÷ 克隆父级的 lossyScale。
        ///
        /// 用户 m00369「地图人物，主客机都坏了」的根因：原生小人的缩放不是常量。
        /// `AdjustNativeHero` 在**多人同格**时会把它按 `ShrinkFactor(n)` 缩小（n=2 → 0.72），
        /// 而克隆体这边原来写死 `HeroNativeLocal × shrink`，父级又与原生相同时
        /// ⇒ 克隆体**不跟着缩**。实测：A 侧原生 `localScale=(0.72,…)`、P1 克隆 `(1,1,1)`
        /// ⇒ 队友比我大一圈，看起来就是"飘/偏"。另一端 B 独占节点，原生 1.0，于是两机对不上。
        ///
        /// 现在改成"跟住原生"：
        ///   · `HeroLiveWorld()` = 原生 `transform.lossyScale`，0.1 秒采样一次（补间中也不跳）；
        ///   · 再除以克隆父级链的 `lossyScale` 得到 localScale（父级和原生不同也不会差量级）；
        ///   · **原生不在这格**时才给克隆乘它自己那格的 `ShrinkFactor(count)`
        ///     （原生在这格时，它已经被 `AdjustNativeHero` 缩过，采样值里就带着这个系数，不能乘第二次）。
        /// 结果：屏幕上所有小人**同一时刻一样大**，两端同一座位也一样大。
        /// </summary>
        private static Vector3 MarkerScale(Marker m, Transform frame, int packed)
        {
            Vector3 want = HeroLiveWorld();

            if (packed != _heroNode && m != null && m.GroupCount > 1)
                want *= ShrinkFactor(m.GroupCount);

            Vector3 p = frame != null ? frame.lossyScale : Vector3.one;
            return new Vector3(
                Mathf.Abs(p.x) > 1e-4f ? want.x / p.x : want.x,
                Mathf.Abs(p.y) > 1e-4f ? want.y / p.y : want.y,
                Mathf.Abs(p.z) > 1e-4f ? want.z / p.z : want.z);
        }

        private static Vector3 _heroLiveWorld = Vector3.one;
        private static float _heroLiveAt = -1f;
        private static bool _heroLiveValid;
        private const float HeroScaleSampleSeconds = 0.1f;

        /// <summary>
        /// 原生小人**当期**的世界缩放（0.1 秒采样）。
        ///
        /// 三种情况保上一个好值，不跟着乱跳：
        ///   · `HideHero` 把它 DOScale 到 0 / 正在补间出来（任一分量 &lt; 0.05）—— 拿它算会把克隆体缩没；
        ///   · 原生小人还没出现；
        ///   · 采样到 NaN。
        /// </summary>
        private static Vector3 HeroLiveWorld()
        {
            float now = (float)CoopClock.Seconds;
            if (_heroLiveValid && now - _heroLiveAt < HeroScaleSampleSeconds) return _heroLiveWorld;

            _heroLiveAt = now;
            var hero = RealHero();
            if (hero == null) return _heroLiveWorld;

            Vector3 s = hero.transform.lossyScale;
            if (float.IsNaN(s.x) || float.IsNaN(s.y) || float.IsNaN(s.z)) return _heroLiveWorld;
            if (Mathf.Abs(s.x) < 0.05f || Mathf.Abs(s.y) < 0.05f ||
                Mathf.Abs(s.z) < 0.05f) return _heroLiveWorld;   // 隐藏/出场补间：沿用上一个好值

            _heroLiveWorld = s;
            _heroLiveValid = true;
            return _heroLiveWorld;
        }

        /// <summary>
        /// 原生小人所在的变换帧 = `MapView.hero.transform.parent`（= `MapView.mapParent`，
        /// 即 `mapManager.mapObject` 地图纸根节点，位置 (0,0,-50)，地图滚动由它的 `ScrollNonUI` 驱动）。
        /// 克隆体必须挂在**同一个父级**下，位置/缩放/朝向/层级才能和原生逐项同源。
        /// </summary>
        private static Transform MapFrame()
        {
            var hero = RealHero();
            if (hero != null && hero.transform.parent != null) return hero.transform.parent;
            var view = GetView();
            if (view == null) return null;
            try
            {
                var go = _mapParentField != null ? _mapParentField.GetValue(view) as GameObject : null;
                if (go != null) return go.transform;
            }
            catch { }
            return null;
        }

        /// <summary>父级帧里的"屏幕右方向"（世界单位）。地图纸若被旋转/倾斜，世界 +X 就不再是屏幕左右。</summary>
        private static Vector3 FrameRight(Transform frame)
        {
            if (frame == null) return Vector3.right;
            Vector3 r = frame.TransformDirection(Vector3.right);
            return r.sqrMagnitude > 1e-8f ? r.normalized : Vector3.right;
        }

        private static Quaternion NativeLocalRotation()
        {
            var hero = RealHero();
            return hero != null ? hero.transform.localRotation : Quaternion.identity;
        }

        /// <summary>
        /// 原版小人的"标准世界尺寸" = 本地的 1 × 父级 lossyScale。
        /// 不看 hero 自己的 localScale（那是补间/被我们改过的值）。
        /// </summary>
        private static Vector3 HeroCanonicalWorld()
        {
            var hero = RealHero();
            if (hero == null) return HeroNativeLocal;
            var p = hero.transform.parent;
            if (p == null) return HeroNativeLocal;
            Vector3 w = Abs3(p.lossyScale);
            if (w.x < 1e-4f || w.y < 1e-4f || w.z < 1e-4f) return HeroNativeLocal;
            return w;
        }

        /// <summary>相邻两人的**世界**间距 = 原生小人当前渲染宽度 × 0.6（宽度本身就含 shrink）。</summary>
        private static float Spacing(int count)
        {
            if (count <= 1) return 0f;
            float w = RenderedWidth();
            if (w > 0.001f) _lastGoodWidth = w; else w = _lastGoodWidth;
            if (w <= 0.001f) w = 0.4f;
            return Mathf.Max(0.02f, w * SpacingRatio);
        }

        /// <summary>
        /// 原生小人的**标准世界宽度**：(当前 bounds 宽 / 当前世界缩放) × 标准世界缩放。
        /// 先把渲染缩放除掉再乘标准缩放 ⇒ 原版 DOScale 补间途中（日志里出现过
        /// `hero当前localScale=(0.23)/(0.658)/(0.987)`）读出来也是同一个宽度。
        /// 旧实现直接拿 `sr.bounds.size.x` 当宽度：补间读数会让同一台机器 0.4 秒内间距从 0.05 跳到 0.450，
        /// 两台机器各读各的补间 ⇒ 同一座位左右偏移不一致。
        /// </summary>
        private static float RenderedWidth()
        {
            var hero = RealHero();
            if (hero == null) return 0f;
            var sr = hero.GetComponentInChildren<SpriteRenderer>(true);
            if (sr == null || sr.sprite == null) return 0f;

            Vector3 canon = HeroCanonicalWorld();
            Vector3 live = Abs3(sr.transform.lossyScale);
            float w = sr.bounds.size.x;
            if (w > 1e-4f && live.x > 1e-3f) w = w / live.x * canon.x;
            else w = sr.sprite.bounds.size.x * canon.x;
            return w > 0.0001f ? w : 0f;
        }

        // ── 原生小人：多人同格时也一起缩、一起排 ───────────────────────────

        private static void AdjustNativeHero(int packed, int slot, int count)
        {
            var hero = RealHero();
            if (hero == null) return;

            // 原版 HideHero 会把它 DOScale 到 0；补间途中（|<35%|）先别抢，等它回来
            if (!_heroAdjusted)
            {
                if (Mathf.Abs(hero.transform.localScale.x) < 0.35f) return;
                _heroAdjusted = true;
            }

            var nodeObj = FindNode(packed) as Component;
            if (nodeObj == null) { RestoreNativeHero(); return; }

            float shrink = ShrinkFactor(count);
            float d = Spacing(count);
            float dx = count > 1 ? (slot - (count - 1) * 0.5f) * d : 0f;

            _heroShrink = shrink;
            _heroScaleTarget = HeroNativeLocal * shrink;
            // 只记"横向错开量"。**目标坐标不再预先算好**：每帧由 `ApplyHeroTarget`
            // 在"游戏自己放的位置"上加这个偏移（见 `_heroBaseLocal` 的注释）。
            _heroDx = dx;
            _heroNode = packed;

            if (!_heroLogged || Mathf.Abs(_heroLoggedShrink - shrink) > 1e-4f)
            {
                _heroLogged = true;
                _heroLoggedShrink = shrink;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][位置] 节点 " + PresenceSync.Describe(packed) + " 上有 " + count + " 人，缩放=" +
                    shrink.ToString("0.00") + "，偏移=" + dx.ToString("+0.00;-0.00") +
                    "（我的原生小人也一起缩小排开，第 " + slot + " 位；间距=" + d.ToString("0.000") + "）");
            }
        }

        private static bool _heroLogged;
        private static float _heroLoggedShrink = -1f;

        // 原生小人这一路踩过的两个坑，留在这里防回退（两次都真机复现过）：
        //
        // ① "他保持在界面的相对位置，我一拖世界地图他就往右飞"
        //    以前存的是 Tick 那一刻算出来的**世界坐标**（0.4 秒才更新一次），再每帧把它写回小人。
        //    地图在动、目标坐标不动 ⇒ 小人被钉在"世界上那个点"，看起来就是钉在屏幕上乱飞。
        // ② "点过去，人物消失了 / 站到别的格子上"（客机）
        //    客机日志里 `原生小人 位置=(-4.731,0.27,-52)` 是**第1段**的坐标，而人在**第7段**。
        //    因为世界坐标是从一个**过期的节点句柄**算出来的 —— 每帧按它写 = 每帧把人甩回旧格子。
        //
        // 结论：**永远不写世界坐标、也不缓存节点句柄**。只记"游戏自己放的位置"（局部坐标）
        // 加上一个横向偏移，见 `_heroBaseLocal` / `ApplyHeroTarget`。

        /// <summary>同格多人时的横向错开量（世界单位，沿地图纸的"屏幕右"方向）。</summary>
        private static float _heroDx;

        /// <summary>
        /// **游戏自己**把原生小人放在哪（局部坐标，不含我们加的 `dx`）。
        /// ★ 2026-10-21 21:5x：我们只做"在它自己的位置上平移半个间距"，**绝不写世界坐标**。
        ///   见 `ApplyHeroTarget` 的注释。
        /// </summary>
        private static Vector3 _heroBaseLocal;

        /// <summary>上一帧我们写进去的局部坐标（用来判断"这一帧是不是游戏自己动了人"）。</summary>
        private static Vector3 _heroLastLocal;
        private static bool _heroBaseValid;
        private static Transform _heroBaseParent;

        /// <summary>每帧重申原生小人的位置/缩放（压过游戏的 DOScale/DOMove 补间）。</summary>
        private static void ApplyHeroTarget()
        {
            var hero = RealHero();
            if (hero == null) return;
            var tr = hero.transform;

            // 被藏起来（进房间/过场 HideHero）时一个字都别动
            if (Mathf.Abs(tr.lossyScale.x) < 0.05f || !hero.activeInHierarchy) return;

            Vector3 cs = tr.localScale;
            bool tweening = Mathf.Abs(cs.x) < Mathf.Abs(_heroScaleTarget.x) * 0.35f;
            if (!tweening) tr.localScale = _heroScaleTarget;

            // 独占节点：位置完全交给游戏
            if (_heroNode == int.MinValue || tr.parent == null) return;
            if (MapFlowWatch.Travelling()) return;      // 游戏正在跨格移动：别抢

            // ★ 2026-10-21 23:0x（用户截图：主机自己的小人在别的格子上）：
            //   不再维护任何"基准坐标"。**每帧用活的节点现算**：
            //     目标 = FindNode(我所在节点).position + Anchor() + 横向错开
            //   节点是现找的（不会过期），坐标是现算的（不会吃到旧值），
            //   写进去的是**世界坐标**（不依赖我们保存过什么），
            //   所以不存在"甩回旧格子"这条路径。
            // ★ 2026-10-21 23:1x（性能）：`FindNode` 是反射（`Activator.CreateInstance` +
            //   `MethodInfo.Invoke`），**每帧调一次是纯粹的浪费**，而且会体现在帧时间上。
            //   这里缓存节点对象：只有"换了节点"或"缓存对象没了/失活"才重新找，
            //   失活检查也限流到 0.3 秒一次（不是每帧）。
            if (_heroNodeObjIdx != _heroNode || _heroNodeObj == null ||
                (CoopClock.Seconds - _heroNodeCheckAt > 0.3f && !HeroNodeAlive()))
            {
                _heroNodeObjIdx = _heroNode;
                _heroNodeObj = FindNode(_heroNode) as Component;
                _heroNodeCheckAt = (float)CoopClock.Seconds;
            }
            var nodeObj = _heroNodeObj;
            if (nodeObj == null) return;

            Vector3 target = nodeObj.transform.position + Anchor();
            if (_heroDx != 0f) target += FrameRight(tr.parent) * _heroDx;

            float dist = (tr.position - target).magnitude;
            if (dist > 0.05f) tr.position = target;

            if (dist > 0.8f && Mathf.Abs((float)CoopClock.Seconds - _heroBigDiagAt) > 2f)
            {
                _heroBigDiagAt = (float)CoopClock.Seconds;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][位置] 原生小人纠正了 " + dist.ToString("0.00") + " 单位的偏差：原=" + Fmt(tr.position) +
                    " → 目标=" + Fmt(target) + "（节点=" + PresenceSync.Describe(_heroNode) + " dx=" +
                    _heroDx.ToString("0.000") + "）");
            }
        }

        private static float _heroBigDiagAt;

        /// <summary>原生小人所在节点的缓存（避免每帧走反射找节点）。</summary>
        private static Component _heroNodeObj;
        private static int _heroNodeObjIdx = int.MinValue;
        private static float _heroNodeCheckAt;

        private static bool HeroNodeAlive()
        {
            try
            {
                var c = _heroNodeObj;
                return c != null && c.transform != null && c.gameObject.activeInHierarchy;
            }
            catch { return false; }
        }

        private static float _nextHeroDiag;
        private static float _heroDiagAt;

        /// <summary>原生小人定位的自检日志（每 3 秒最多一条，避免刷屏）。</summary>
        private static void HeroDiag(string msg)
        {
            float now = (float)CoopClock.Seconds;
            if (now < _nextHeroDiag) return;
            _nextHeroDiag = now + 3f;
            DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 原生小人 " + msg);
        }

        /// <summary>回到独占节点：把我们加的东西撤掉（缩放回原值、位置回基准）。</summary>
        private static void RestoreNativeHero()
        {
            if (!_heroAdjusted) { _heroLogged = false; return; }
            _heroAdjusted = false;
            _heroLogged = false;
            _heroLoggedShrink = -1f;
            _heroShrink = 1f;

            var hero = RealHero();
            if (hero == null) { ClearHeroBase(); return; }
            try
            {
                var tr = hero.transform;
                if (Mathf.Abs(tr.localScale.x) > 0.05f)   // 正在被 HideHero 补间到 0 时不抢
                    tr.localScale = HeroNativeLocal;

                // ★ 只撤**我们加的局部偏移**：把位置写回"游戏自己给的那个基准"。
                //   以前这里写的是 `节点世界坐标 + Anchor()`，而节点句柄可能来自上一格 ——
                //   客机"点过去人消失"就是被这一句甩回旧格子的。
                // ★ 2026-10-21 23:1x：**这里一个字都不写位置**。
                //   位置永远由 `ApplyHeroTarget` 每帧按"活的节点"现算，恢复时不需要"写回旧值" ——
                //   之前那套"记基准再写回"就是把人甩到旧格子的来源。
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][位置] 我已经独占节点了：原生小人写回原值 localScale=" + Fmt(HeroNativeLocal) + "（自查）");

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][位置] 我已经独占节点了：原生小人写回原值 localScale=" + Fmt(HeroNativeLocal) + "（自查）");
            }
            catch { }
            ClearHeroBase();
            _heroNode = int.MinValue;
        }

        private static void ClearHeroBase()
        {
            _heroBaseValid = false;
            _heroBaseParent = null;
            _heroDx = 0f;
            _heroLastLocal = new Vector3(float.NaN, float.NaN, float.NaN);   // 让"没动过"的判据失效
        }

        // ── 颜色：只有一条路径 —— 绝对赋值 sr.color = ColorOf(seat) ──────────

        private static readonly Dictionary<int, Color> _heroOrigColor = new Dictionary<int, Color>();

        /// <summary>座位色：纯函数，只由 seat 决定。**不读职业、不读任何同步下来的配色数据。**</summary>
        private static Color SeatColor(int seat)
        {
            var c = ColorOf(seat);
            c.a = 1f;
            return c;
        }

        /// <summary>
        /// 原生小人和克隆体**共用这一个函数**、且都是**绝对赋值**（不是叠加、不是乘）：
        ///     sr.color = 座位色；材质 _Color 一律拉回白（否则 顶点色 × 材质色 = 座位色² ，就是"被乘了两遍"）。
        /// 所以同一个座位，无论走"原生路径"还是"克隆路径"，最终生效的 color 都是同一个值。
        /// </summary>
        private static void ApplySeatColor(SpriteRenderer sr, int seat)
        {
            if (sr == null) return;
            var c = SeatColor(seat);
            if (sr.color != c) sr.color = c;              // 绝对写，不叠加
            try
            {
                var mat = sr.material;                    // 每实例材质，不污染共享资源
                if (mat != null && mat.HasProperty(ColorId) && mat.GetColor(ColorId) != Color.white)
                    mat.SetColor(ColorId, Color.white);   // 清掉克隆体从预制体/上一次带过来的乘算底色
            }
            catch { }
        }

        /// <summary>原生小人身上的 SpriteRenderer 缓存（`GetComponentsInChildren` 会分配数组，不能每帧/每 0.2 秒调）。</summary>
        private static SpriteRenderer[] _heroSrs;
        private static int _heroSrsOwner = int.MinValue;
        private static float _heroSrsAt;

        private static SpriteRenderer[] HeroSrs(GameObject hero)
        {
            if (hero == null) return null;
            int id = hero.GetInstanceID();
            float now = (float)CoopClock.Seconds;
            bool stale = _heroSrs == null || _heroSrsOwner != id || now - _heroSrsAt > 5f;
            if (stale)
            {
                _heroSrs = hero.GetComponentsInChildren<SpriteRenderer>(true);
                _heroSrsOwner = id;
                _heroSrsAt = now;
            }
            return _heroSrs;
        }

        /// <summary>我自己的原生小人走**同一个** ApplySeatColor（不另写一套逻辑），退出时写回原色。</summary>
        private static void ApplyNativeSeatColor(int seat)
        {
            try
            {
                var hero = RealHero();
                if (hero == null) return;

                // ★ 2026-10-21 23:2x（用户："体感的掉帧，时好时坏"）：
                //   `GetComponentsInChildren<SpriteRenderer>(true)` **每次调用都分配一个数组**，
                //   而这里原来每帧（以及染色那条每 0.2 秒）都在调 —— 分配 → GC → 尖峰，
                //   表现就是"不固定地偶尔卡一下"。改成缓存，只在换人/5 秒后刷新。
                var srs = HeroSrs(hero);
                if (srs == null) return;
                for (int i = 0; i < srs.Length; i++)
                {
                    var sr = srs[i];
                    if (sr == null) continue;
                    int id = sr.GetInstanceID();
                    if (!_heroOrigColor.ContainsKey(id)) _heroOrigColor[id] = sr.color;
                    ApplySeatColor(sr, seat);
                }
            }
            catch { }
        }

        /// <summary>退出联机：原生小人的颜色写回原样。</summary>
        private static void RestoreNativeColor()
        {
            if (_heroOrigColor.Count == 0) return;
            try
            {
                var hero = RealHero();
                if (hero != null)
                {
                    var srs = hero.GetComponentsInChildren<SpriteRenderer>(true);
                    for (int i = 0; i < srs.Length; i++)
                    {
                        var sr = srs[i];
                        if (sr == null) continue;
                        Color c;
                        if (_heroOrigColor.TryGetValue(sr.GetInstanceID(), out c)) sr.color = c;
                    }
                }
            }
            catch { }
            _heroOrigColor.Clear();
        }

        private static void Tint(Marker m, int seat)
        {
            for (int i = 0; i < m.Srs.Length; i++)
                ApplySeatColor(m.Srs[i], seat);
        }

        /// <summary>
        /// 克隆体可能继承了原生小人**补间中途**的状态（alpha=0 / renderer.enabled=false / 对象失活），
        /// 那就是"客人那边一个小人都没有"的直接原因（用户 m11162）。这里每次都拉回可见状态，
        /// 并且每帧重申座位色（原版 Animator 会写 color）。
        /// </summary>
        private static void EnsureRenderersVisible(Marker m, int seat, bool forceEnable = true)
        {
            for (int i = 0; i < m.Srs.Length; i++)
            {
                var sr = m.Srs[i];
                if (sr == null) continue;
                if (forceEnable && !sr.enabled) sr.enabled = true;
                if (!sr.gameObject.activeSelf) sr.gameObject.SetActive(true);
                ApplySeatColor(sr, seat);
            }
        }

        /// <summary>压在节点图标之上（照抄原生小人的 sortingOrder 再抬 20）。</summary>
        private static void RaiseSorting(Marker m)
        {
            try
            {
                var heroGo = RealHero();
                int baseOrder = 0;
                SpriteRenderer hsr = null;
                if (heroGo != null)
                {
                    hsr = heroGo.GetComponentInChildren<SpriteRenderer>(true);
                    if (hsr != null) baseOrder = hsr.sortingOrder;
                }
                for (int i = 0; i < m.Srs.Length; i++)
                {
                    var sr = m.Srs[i];
                    if (sr == null) continue;
                    sr.sortingOrder = baseOrder + 20;
                    if (hsr != null && hsr.sortingLayerID != 0) sr.sortingLayerID = hsr.sortingLayerID;
                }
            }
            catch { }
        }

        // ── 自查日志 ──────────────────────────────────────────────────────

        private static string RoleTag(int seat, int hostSeat)
        {
            return seat == hostSeat ? "（房主）" : "（客人）";
        }

        private static void LogNodes(Dictionary<int, List<int>> perNode, int hostSeat)
        {
            LogPalette();
            foreach (var kv in perNode)
            {
                var list = kv.Value;
                int key = (kv.Key * 31) ^ list.Count;
                int old;
                if (_lastLayoutKey.TryGetValue(kv.Key, out old) && old == key) continue;
                _lastLayoutKey[kv.Key] = key;

                float shrink = ShrinkFactor(list.Count);
                float d = Spacing(list.Count);
                float off = list.Count > 1 ? d * 0.5f : 0f;
                string who = "";
                for (int i = 0; i < list.Count; i++)
                    who += (i > 0 ? "," : "") + "P" + list[i] + RoleTag(list[i], hostSeat);
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][位置] 节点 " + PresenceSync.Describe(kv.Key) + " 上有 " + list.Count + " 人，缩放=" +
                    shrink.ToString("0.00") + "，偏移=±" + off.ToString("0.00") + "（" + who + "）");
            }
        }

        private static bool _paletteLogged;

        /// <summary>把座位色表打一次：两端日志里这两行必须一模一样（这就是"两端同座位同色"的证据）。</summary>
        private static void LogPalette()
        {
            if (_paletteLogged) return;
            _paletteLogged = true;
            var sb = new System.Text.StringBuilder();
            for (int s = 0; s < 4; s++)
            {
                var c = SeatColor(s);
                sb.Append(s > 0 ? "  " : "").Append("P").Append(s).Append("=").Append(HexOf(c));
            }
            DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 座位色表（只由 seat 决定，原生/克隆同一段代码绝对赋值）" + sb);
        }

        private static string HexOf(Color c)
        {
            return "#" + Mathf.RoundToInt(c.r * 255f).ToString("X2") +
                   Mathf.RoundToInt(c.g * 255f).ToString("X2") +
                   Mathf.RoundToInt(c.b * 255f).ToString("X2");
        }

        private static void LogSelfCheck(int seat, Marker m)
        {
            int id = m.InstanceId;
            int last;
            if (_lastLoggedId.TryGetValue(seat, out last) && last == id) return;
            _lastLoggedId[seat] = id;
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][位置] 自查：座位 P" + seat + " -> InstanceID=" + id +
                "，该座位在本表内实例数=1（我自己由原生小人代表，不在此表）");
        }

        /// <summary>周期性追踪：每个座位的节点/可见性/尺寸，出问题时能直接从日志定位（用户 m11162）。</summary>
        private static void Trace(Dictionary<int, int> seatNode, int me, int hostSeat)
        {
            try
            {
                var hero = RealHero();
                string heroInfo = hero == null
                    ? "原生小人=<空>"
                    : "原生小人=" + hero.GetInstanceID() + " 可见=" + (hero.activeInHierarchy ? 1 : 0) +
                      " localScale=" + Fmt(hero.transform.localScale) +
                      " worldScale=" + Fmt(Abs3(hero.transform.lossyScale)) +
                      " 基准world=" + Fmt(HeroCanonicalWorld()) +
                      " 位置=" + Fmt(hero.transform.position) +
                      " P" + me + "（我）原生渲染器色=" + HeroRendererColor();
                DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 追踪 " + heroInfo);

                int myNode;
                if (hero != null && seatNode.TryGetValue(me, out myNode))
                {
                    var myNodeObj = FindNode(myNode) as Component;
                    if (myNodeObj != null)
                        DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 追踪 P" + me + "（我，原生基线）节点=" +
                                                    PresenceSync.Describe(myNode) +
                                                    ScreenDiff(myNodeObj.transform, hero.transform));
                }

                foreach (var kv in seatNode)
                {
                    int seat = kv.Key;
                    if (seat == me) continue;
                    Marker m;
                    if (!_markers.TryGetValue(seat, out m) || m == null || m.Go == null)
                    {
                        DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 追踪 P" + seat + RoleTag(seat, hostSeat) +
                                                    " 节点=" + PresenceSync.Describe(kv.Value) + " 克隆体=<无>");
                        continue;
                    }
                    int alpha = 0;
                    for (int i = 0; i < m.Srs.Length; i++)
                        if (m.Srs[i] != null && m.Srs[i].enabled && m.Srs[i].color.a >= 0.99f) alpha++;
                    var teammateNode = FindNode(kv.Value) as Component;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 追踪 P" + seat + RoleTag(seat, hostSeat) +
                        " 节点=" + PresenceSync.Describe(kv.Value) + " 父级=" + (m.Parent != null ? m.Parent.name : "<无>") +
                        " 可见=" + (m.Go.activeInHierarchy ? 1 : 0) + " 亮渲染器=" + alpha + "/" + m.Srs.Length +
                        " 世界位置=" + Fmt(m.Tr.position) + " worldScale=" + Fmt(Abs3(m.Tr.lossyScale)) +
                        DescribeTint(m.Srs) +
                        (teammateNode != null ? ScreenDiff(teammateNode.transform, m.Tr) : " 屏幕=<无节点>"));
                }
            }
            catch { }
        }

        /// <summary>地图相机（`MapView.cam`，拿不到就退回主相机；只用于核对日志）。</summary>
        private static Camera MapCamera()
        {
            try
            {
                var view = GetView();
                if (view != null && _camField != null)
                {
                    var cam = _camField.GetValue(view) as Camera;
                    if (cam != null) return cam;
                }
            }
            catch { }
            return Camera.main;
        }

        /// <summary>
        /// 【验收用的核对指标】小人屏幕位置 与 它所在节点屏幕位置 之差。
        ///
        /// 两台机器的相机各自跟着自己滚动，**绝对屏幕坐标本来就不该相同**；
        /// 但"小人相对自己节点的屏幕偏移"必须一模一样 —— 这才是"同一座位在两台机器上视觉一致"的定义。
        /// 独占一个节点时这个偏移应当等于原生小人的基线（同一个座位在任何节点上都一样）。
        /// </summary>
        private static string ScreenDiff(Transform node, Transform target)
        {
            var cam = MapCamera();
            if (cam == null || node == null || target == null) return " 屏幕=<无相机>";
            Vector3 a = cam.WorldToScreenPoint(target.position);
            Vector3 b = cam.WorldToScreenPoint(node.position);
            return " 屏幕=(" + a.x.ToString("0.0") + "," + a.y.ToString("0.0") + ")" +
                   " 节点屏幕=(" + b.x.ToString("0.0") + "," + b.y.ToString("0.0") + ")" +
                   " 相对节点=(" + (a.x - b.x).ToString("0.0") + "," + (a.y - b.y).ToString("0.0") + ")";
        }

        /// <summary>原生小人**自己那个 renderer** 的最终 color（不是父级的），用来和另一端同座位对比。</summary>
        private static string HeroRendererColor()
        {
            try
            {
                var hero = RealHero();
                if (hero == null) return "<无>";
                var sr = hero.GetComponentInChildren<SpriteRenderer>(true);
                if (sr == null) return "<无渲染器>";
                return Fmt3(sr.color);
            }
            catch { return "<异常>"; }
        }

        private static string DescribeTint(SpriteRenderer[] srs)
        {
            if (srs == null || srs.Length == 0) return " 渲染器色=<无>";
            var first = srs[0];
            if (first == null) return " 渲染器色=<空>";
            return " 渲染器色=" + Fmt3(first.color) + " order=" + first.sortingOrder;
        }

        private static string Fmt3(Color c)
        {
            return "(" + c.r.ToString("0.00") + "," + c.g.ToString("0.00") + "," + c.b.ToString("0.00") + ")";
        }

        /// <summary>自查：一个座位只该有 1 个实例，且我自己一个都不该有；发现多余的立刻销毁并告警。</summary>
        private static void Verify(HashSet<int> seats, int me)
        {
            try
            {
                var all = UnityEngine.Object.FindObjectsOfType<GameObject>();
                var bySeat = new Dictionary<int, List<GameObject>>();
                foreach (var go in all)
                {
                    if (go == null) continue;
                    if (!go.name.StartsWith("CoopMarker_P", StringComparison.Ordinal)) continue;
                    int seat;
                    if (!int.TryParse(go.name.Substring("CoopMarker_P".Length), out seat)) continue;

                    List<GameObject> list;
                    if (!bySeat.TryGetValue(seat, out list)) { list = new List<GameObject>(); bySeat[seat] = list; }
                    list.Add(go);
                }

                foreach (var kv in bySeat)
                {
                    Marker m;
                    _markers.TryGetValue(kv.Key, out m);
                    bool keepOne = m != null && m.Go != null && kv.Key != me;

                    foreach (var go in kv.Value)
                    {
                        if (keepOne && go == m.Go) continue;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][位置] 多余的 P" + kv.Key + " 小人（InstanceID=" + go.GetInstanceID() +
                            (kv.Key == me ? "，那是我自己：原生小人已经代表我" : "，同座位只应有 1 个") +
                            "），销毁；保留 " + (keepOne ? m.InstanceId.ToString() : "无"));
                        UnityEngine.Object.Destroy(go);
                    }
                }
            }
            catch { }
        }

        // ── 反射工具 ──────────────────────────────────────────────────────

        private static int HostSeat(CoopRuntime rt)
        {
            try
            {
                var s = rt?.Session;
                if (s != null && s.IsHost) return LocalSeat();
            }
            catch { }
            return 0;   // 房主默认坐 0 号
        }

        /// <summary>「节点对照」日志的节流（3 秒一次）。</summary>
        private static float _nodeTraceAt = -1f;

        private static object FindNode(int packed)        {
            try
            {
                var view = GetView();
                if (view == null) return null;
                object id = Activator.CreateInstance(_nodeIdType, new object[] { packed / 1000, packed % 1000 });
                return _getById.Invoke(view, new[] { id });
            }
            catch { return null; }
        }

        private static object GetView()
        {
            try
            {
                if (_view is UnityEngine.Object vo && vo == null) _view = null;
                if (_view == null)
                    _view = _viewType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                             ?? _viewType.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                return _view;
            }
            catch { return null; }
        }

        /// <summary>原版小人（`World.MapView.hero`）的真实实例 —— 不是预制体。</summary>
        private static GameObject RealHero()
        {
            try
            {
                var view = GetView();
                if (view == null || _heroField == null) return null;
                var go = _heroField.GetValue(view) as GameObject;
                return go != null ? go : null;
            }
            catch { return null; }
        }

        // ── 锚点：原生小人相对节点的偏移（克隆体照抄，不自己编数字） ──────

        private static Vector3 _anchor = new Vector3(float.NaN, 0f, 0f);
        private static Vector3 _anchorPrevHero;
        private static bool _anchorPrevValid;
        private static bool _anchorRejected;

        /// <summary>
        /// 记下原生小人**坐在节点上的那一段偏移**（世界空间）= 原生实例位置 − 它所在节点的位置。
        /// 只在小人静止（0.4 秒内几乎没动）时采样，补间途中和被我们排开时不采。
        /// 这样克隆体的落点 = 节点位置 + 这段偏移，和原生**同一基线**，不会有 y+0.42 这种手编魔数。
        /// </summary>
        private static void RefreshAnchor(int myPacked)
        {
            try
            {
                var hero = RealHero();
                if (hero == null) return;

                Vector3 p = hero.transform.position;
                bool stable = _anchorPrevValid && (p - _anchorPrevHero).sqrMagnitude < 1e-4f;
                _anchorPrevHero = p;
                _anchorPrevValid = true;

                if (!stable || _heroAdjusted) return;

                var node = FindNode(myPacked) as Component;
                if (node == null) return;

                Vector3 a = p - node.transform.position;
                if (a.sqrMagnitude < 1e-8f) return;

                // 兜底校验：`myPacked` 可能比小人晚/早一拍（刚换节点的那一帧），此时"静止"的是旧节点上的小人，
                // 采样值会离谱到"把克隆体扔到两个节点之间、下面没有节点"。官方常量是硬编码的 IL 事实，
                // 实测值只允许在它附近做细调，偏太远说明采到的是脏样本 —— 丢掉，继续用常量。
                Vector3 official = Offset();
                if (official.sqrMagnitude > 1e-8f && (a - official).sqrMagnitude > 0.5625f)
                {
                    if (!_anchorRejected)
                    {
                        _anchorRejected = true;
                        DiceCoopPlugin.Log?.LogWarning("[Coop][位置] 丢弃一次离谱的锚点采样 " + Fmt(a) +
                                                       "（官方常量 " + Fmt(official) + "），继续用官方常量");
                    }
                    return;
                }

                if (float.IsNaN(_anchor.x) || (a - _anchor).sqrMagnitude > 0.0025f)
                {
                    _anchor = a;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 原生小人相对节点的偏移=" + Fmt(a) +
                                                "（克隆体照抄这一段，和原生同一基线）");
                }
            }
            catch { }
        }

        /// <summary>
        /// 克隆体该用的锚点 = **原版自己的常量** `HeroManager.OffsetToTheCenter`（世界空间）。
        ///
        /// ★ 2026-10-21 20:1x（用户要求"按节点绘制，不要相对距离"）：这里原来优先返回
        /// **实测**的"原生小人相对节点的偏移"（`RefreshAnchor` 采样）。那是个相对量，
        /// 换节点那一帧、原生小人正在补间时都会采到脏值，落点于是偏到两个节点之间 ——
        /// 表现就是"两个玩家生成的默认小人乱飞"。现在只用节点位置 + 官方常量。
        /// </summary>
        private static Vector3 Anchor()
        {
            return Offset();
        }

        /// <summary>`HeroManager.OffsetToTheCenter`：原版把小人从节点中心抬高/平移的那一段（世界空间）。</summary>
        private static Vector3 Offset()
        {
            try
            {
                if (_offsetField == null) return Vector3.zero;
                var v = _offsetField.GetValue(null);
                return v is Vector3 vv ? vv : Vector3.zero;
            }
            catch { return Vector3.zero; }
        }

        private static FieldInfo _offsetField;
        private static Type _heroManagerType;

        /// <summary>`OffsetToTheCenter` 的字段在 `World.HeroManager` 上（静态），延迟解析一次。</summary>
        private static void ProbeHero()
        {
            if (_heroProbed) return;
            _heroProbed = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                foreach (var t in asm.GetTypes())
                    if (t.Name == "HeroManager") { _heroManagerType = t; break; }
                _offsetField = _heroManagerType?.GetField("OffsetToTheCenter",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                var heroGo = RealHero();
                if (heroGo != null)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 找到原版小人实例：路径=" + PathOf(heroGo.transform) +
                        " 父级=" + (heroGo.transform.parent != null ? heroGo.transform.parent.name : "<无>") +
                        " localScale=" + Fmt(heroGo.transform.localScale) +
                        " worldScale=" + Fmt(Abs3(heroGo.transform.lossyScale)) +
                        " 偏移=" + Fmt(Offset()));
                }
                else
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][位置] 原版小人实例还没出现（MapView.hero 为空），等它就绪再克隆");
                }
            }
            catch { }
        }

        // ── 小工具 ────────────────────────────────────────────────────────

        private static int LocalSeat()
        {
            try { return DiceCoopPlugin.LocalPeerIndex; } catch { return 0; }
        }

        private static Vector3 Abs3(Vector3 v)
        {
            return new Vector3(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
        }

        private static string Fmt(Vector3 v)
        {
            return "(" + v.x.ToString("0.###") + "," + v.y.ToString("0.###") + "," + v.z.ToString("0.###") + ")";
        }

        private static string PathOf(Transform t)
        {
            try
            {
                var sb = new System.Text.StringBuilder(t.name);
                var p = t.parent;
                int guard = 0;
                while (p != null && guard++ < 24) { sb.Insert(0, p.name + "/"); p = p.parent; }
                return sb.ToString();
            }
            catch { return "?"; }
        }

        private static void Destroy(int seat)
        {
            Marker m;
            if (!_markers.TryGetValue(seat, out m)) return;
            if (m?.Go != null) UnityEngine.Object.Destroy(m.Go);
            _lastLoggedId.Remove(seat);
            _lastLayoutKey.Remove(seat);
            _markers.Remove(seat);
        }

        private static void ClearAll()
        {
            foreach (var kv in new List<int>(_markers.Keys)) Destroy(kv);
        }

        internal static void Destroy()
        {
            ClearAll();
            RestoreNativeHero();
            RestoreNativeColor();      // 原生小人贴图/颜色写回原样
            _paletteLogged = false;
            // 克隆源身上**只有原版自己的东西**：我们从不给原生小人挂任何贴片/光圈（用户 m11327）
        }
    }
}
