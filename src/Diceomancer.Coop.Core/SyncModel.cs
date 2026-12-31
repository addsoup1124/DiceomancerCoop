using System;
using System.Collections.Generic;

namespace Diceomancer.Coop
{
    /// <summary>
    /// 谁需要知道这份数据。
    ///
    /// ── 判据（这是整个联机设计里最重要的一条）────────────────────
    /// **一份数据需不需要同步，不取决于"它属于谁"，取决于"有没有别人看得见、有没有别人能改它"。**
    ///
    ///   · 自己的血量/手牌/金币，别人看不见也改不了 → **不同步**。
    ///     火堆给自己回血、给自己升级牌，就是这一类：它压根不需要进网络。
    ///   · 骰子数值、怪物血量/buff/意图 → 别人的界面要显示、别人的判定要用 → **必须同步**。
    ///   · 地图访问过哪些格子 → 布局是共享的，但"我打过这个格子没有"是纯私有 → **不同步**。
    ///   · 将来某张牌能改队友的血量/手牌 → 那一刻它就从"私有"变成了"可被子集观察" → **必须同步**。
    ///
    /// 所以每个玩家的资源都带一个"观察者集合"，动作执行后由游戏适配层刷新。
    /// 这个类就是那个集合的载体，联机层用它做两件事：
    ///   1. 校验所有动作的 Visibility 声明是否自洽（防止"改了别人却声明成本地"）；
    ///   2. 让上层能回答"我现在到底该不该把这份数据发出去"。
    /// </summary>
    [Flags]
    public enum Visibility
    {
        /// <summary>谁都看不见。纯本机数据。</summary>
        Nobody = 0,
        /// <summary>只有持有者自己看得见（默认值）。</summary>
        Owner = 1,
        /// <summary>队友看得见（他们的 UI 会读它）。</summary>
        Teammates = 2,
        /// <summary>主机需要它来做裁判（校验和、定序、怪物 AI）。</summary>
        Host = 4,
        /// <summary>所有参与者都能看见（骰子、怪物状态）。</summary>
        Everyone = Owner | Teammates | Host
    }

    /// <summary>
    /// 一份数据的可见性登记。游戏适配层在"某个效果可能改变可见性"之后调用 <see cref="Refresh"/>。
    /// </summary>
    public sealed class VisibilityMap
    {
        private readonly Dictionary<string, Visibility> _map = new Dictionary<string, Visibility>();

        public event Action<string, Visibility, Visibility> Changed;   // (key, old, new)

        /// <summary>登记/修改一份数据的可见性。</summary>
        public void Set(string key, Visibility visibility)
        {
            Visibility old;
            if (_map.TryGetValue(key, out old) && old == visibility) return;
            _map[key] = visibility;
            Changed?.Invoke(key, old, visibility);
        }

        public Visibility Get(string key)
        {
            Visibility v;
            return _map.TryGetValue(key, out v) ? v : Visibility.Owner;
        }

        public bool IsVisibleTo(string key, PeerId viewer, PeerId owner)
        {
            var v = Get(key);
            if (viewer == owner) return true;
            if (viewer.IsHost) return (v & Visibility.Host) != 0 || (v & Visibility.Teammates) != 0;
            return (v & Visibility.Teammates) != 0;
        }

        /// <summary>需要同步给别人的键。</summary>
        public List<string> SharedKeys(PeerId owner)
        {
            var list = new List<string>();
            foreach (var kv in _map)
            {
                if (kv.Value == Visibility.Nobody) continue;
                if (kv.Value == Visibility.Owner) continue;
                list.Add(kv.Key);
            }
            return list;
        }

        public void Clear() => _map.Clear();

        public string Describe()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _map) sb.AppendLine($"  {kv.Key} = {kv.Value}");
            return sb.Length == 0 ? "（空）" : sb.ToString();
        }
    }

    /// <summary>
    /// 难度/数值缩放。
    ///
    /// ⚠️ **这里的 PlayerCount 是"这次遭遇里实际有几个人"，不是"房间里有几个人"。**
    ///
    /// 你举的例子：原本"打出 5 张牌怪会主动攻击"，两人一起进战斗 → 10、三人 → 15。
    /// 但**一个人单独进战斗时，怪就是按单人算的** —— 所以阈值必须按"当时在场的玩家数"取，
    /// 不能按房间总人数取。这是很容易搞错的一点。
    ///
    /// 正确用法：
    ///     int n = runtime.Presence.CoLocated(LocalPeer).Count;      // 当时有几人在场
    ///     var d = runtime.Difficulty.ForEncounter(n);
    ///     int threshold = d.CardsPlayedToTriggerMonster;
    ///
    /// ── 为什么必须集中在这里 ────────────────────────────────────
    /// 这类数字一旦两端算得不一样，就会表现为"怪在一边动了、另一边没动"。
    /// 集中 + 由"在场人数"唯一决定，就不会有这个问题。
    /// </summary>
    public sealed class DifficultyProfile
    {
        /// <summary>每个玩家对难度的贡献系数。1.0 = 线性，0.8 = 人多了难度略降。还没定就留 1.0。</summary>
        public double PerPlayerCoefficient { get; }

        /// <summary>**这次遭遇里在场的玩家数**（1 = 单刷）。开局/遭遇开始时确定，中途有人掉线也不改。</summary>
        public int PlayerCount { get; }

        public int BaseCardsPlayedToTriggerMonster { get; set; } = 5;
        public int BaseCardsPlayedForAoE { get; set; } = 3;
        public int BaseEnemyHp { get; set; } = 100;

        public DifficultyProfile(int playersPresent, double perPlayerCoefficient = 1.0)
        {
            PlayerCount = Math.Max(1, playersPresent);
            PerPlayerCoefficient = perPlayerCoefficient <= 0 ? 1.0 : perPlayerCoefficient;
        }

        /// <summary>基于本次的人数再派生一份（保持系数与基数）。</summary>
        public DifficultyProfile ForEncounter(int playersPresent)
            => new DifficultyProfile(playersPresent, PerPlayerCoefficient)
            {
                BaseCardsPlayedToTriggerMonster = BaseCardsPlayedToTriggerMonster,
                BaseCardsPlayedForAoE = BaseCardsPlayedForAoE,
                BaseEnemyHp = BaseEnemyHp
            };

        private int Scale(int baseValue)
        {
            double v = baseValue * PerPlayerCoefficient * PlayerCount;
            return (int)Math.Round(v, MidpointRounding.AwayFromZero);
        }

        /// <summary>"打出 N 张牌后怪主动攻击"的 N。在场人越多 N 越大。</summary>
        public int CardsPlayedToTriggerMonster => Scale(BaseCardsPlayedToTriggerMonster);

        /// <summary>"打出 N 张牌触发一次 AoE"的 N。</summary>
        public int CardsPlayedForAoE => Scale(BaseCardsPlayedForAoE);

        /// <summary>敌人血量。要不要随人数涨由你决定 —— 想改就把系数调成 0。</summary>
        public int EnemyHp => Scale(BaseEnemyHp);

        public override string ToString()
            => $"难度档：{PlayerCount} 人在场 × {PerPlayerCoefficient:0.##}（{BaseCardsPlayedToTriggerMonster}→{CardsPlayedToTriggerMonster} 张牌触发）";
    }

    /// <summary>
    /// 位置感知。**这是"一起打 / 各打各的"能判断出来的唯一依据。**
    ///
    /// ── 为什么它必须进网络 ──────────────────────────────────────
    /// 地图**触发进度**是私有的（走过哪些格子，各自保存），
    /// 但"某人现在站在哪个节点"是**别人必须知道的** —— 因为：
    ///   · 两人同节点进战斗 → 怪的血量按两人算、共享同一个战斗
    ///   · 一人单独进战斗 → 独立战斗，按单人算
    ///   · 篝火只有两人都在场时才能给对方回血
    ///   · 商店交互（赠送等）同理
    ///
    /// 所以：`local.mapProgress = Owner`（私有），但 `shared.presence = Everyone`（可见）。
    /// 这两件事看起来像，其实完全不同。
    /// </summary>
    public sealed class PresenceTracker
    {
        private readonly Dictionary<int, int> _nodeOf = new Dictionary<int, int>();   // peer -> 地图节点
        private readonly Dictionary<int, bool> _inCombat = new Dictionary<int, bool>();

        public event Action<PeerId, int> PresenceChanged;      // (谁, 新节点)
        public event Action<PeerId, bool> CombatStateChanged;

        /// <summary>把某人放到某个地图节点上。</summary>
        public void SetNode(PeerId peer, int nodeIndex)
        {
            int old;
            if (_nodeOf.TryGetValue(peer.Value, out old) && old == nodeIndex) return;
            _nodeOf[peer.Value] = nodeIndex;
            PresenceChanged?.Invoke(peer, nodeIndex);
        }

        public int NodeOf(PeerId peer)
        {
            int v;
            return _nodeOf.TryGetValue(peer.Value, out v) ? v : -1;
        }

        private readonly Dictionary<int, string> _chapterOf = new Dictionary<int, string>();

        /// <summary>某人现在在哪张图上（章节名）。见 `PeerPresence.Chapter`。</summary>
        public void SetChapter(PeerId peer, string chapter)
        {
            string old;
            string v = chapter ?? "";
            if (_chapterOf.TryGetValue(peer.Value, out old) && old == v) return;
            _chapterOf[peer.Value] = v;
        }

        public string ChapterOf(PeerId peer)
        {
            string v;
            return _chapterOf.TryGetValue(peer.Value, out v) ? v : "";
        }

        /// <summary>两人是不是在同一张图上。任一方未知（空串）就按"同一张"处理，别把老版本挡在外面。</summary>
        public bool SameChapter(PeerId a, PeerId b)
        {
            if (a == b) return true;
            string ca = ChapterOf(a), cb = ChapterOf(b);
            if (ca.Length == 0 || cb.Length == 0) return true;
            return ca == cb;
        }

        /// <summary>是否已进入战斗（战斗中的玩家不再算"同节点可互动"）。</summary>
        public void SetInCombat(PeerId peer, bool inCombat)
        {
            bool old;
            if (_inCombat.TryGetValue(peer.Value, out old) && old == inCombat) return;
            _inCombat[peer.Value] = inCombat;
            CombatStateChanged?.Invoke(peer, inCombat);
        }

        public bool InCombat(PeerId peer)
        {
            bool v;
            return _inCombat.TryGetValue(peer.Value, out v) && v;
        }

        // ── 倒下 ──────────────────────────────────────────────────────
        // 和"在不在战斗里"一样，这也是**别人看得见的状态**，而且是回合闸门的输入
        // （用户 m00001：客机独自倒下后房主端打牌不结算，就是这里没有它）。

        private readonly Dictionary<int, bool> _downOf = new Dictionary<int, bool>();

        /// <summary>某人倒下了 / 站起来了。见 <c>PeerPresence.Down</c>。</summary>
        public void SetDown(PeerId peer, bool down)
        {
            bool old;
            if (_downOf.TryGetValue(peer.Value, out old) && old == down) return;
            _downOf[peer.Value] = down;
        }

        /// <summary>某人现在是不是倒下的。从没收到过 = 没倒。</summary>
        public bool DownOf(PeerId peer)
        {
            bool v;
            return _downOf.TryGetValue(peer.Value, out v) && v;
        }

        /// <summary>
        /// 和某人站在同一个地图节点上、且都没在战斗里。
        /// 这是"能不能互相动手"的判据：篝火给队友回血要求它为 true，商店赠送同理。
        /// </summary>
        public bool AreTogether(PeerId a, PeerId b)
        {
            if (a == b) return false;
            // 不在同一张图上，就算节点号一样也不是"在一起"：
            // 第 3 章的 4 号节点和第 2 章的 4 号节点毫无关系。
            if (!SameChapter(a, b)) return false;
            int na = NodeOf(a), nb = NodeOf(b);
            if (na < 0 || nb < 0 || na != nb) return false;
            return !InCombat(a) && !InCombat(b);
        }

        /// <summary>
        /// 和 <paramref name="me"/> 在一起的所有人（含自己）。
        /// **进战斗时用它来决定按几人算难度** —— 一个人单独进就是 1。
        /// </summary>
        public List<PeerId> CoLocated(PeerId me)
        {
            var list = new List<PeerId> { me };
            int myNode = NodeOf(me);
            foreach (var kv in _nodeOf)
            {
                var other = new PeerId(kv.Key);
                if (other == me) continue;
                // 跨图不算：否则两边各自的 4 号节点会被当成"同一场"，难度人数被算多。
                if (!SameChapter(me, other)) continue;
                if (myNode >= 0 && kv.Value == myNode) list.Add(other);
            }
            return list;
        }

        /// <summary>当时在场人数（含自己）。进战斗的那一刻调用它。</summary>
        public int GroupSizeAt(PeerId me) => CoLocated(me).Count;

        public string Describe()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _nodeOf)
                sb.AppendLine($"  {new PeerId(kv.Key)} @ 节点{kv.Value}{(InCombat(new PeerId(kv.Key)) ? " [战斗中]" : "")}");
            return sb.Length == 0 ? "（无位置数据）" : sb.ToString();
        }

        public void Clear()
        {
            _nodeOf.Clear();
            _inCombat.Clear();
        }
    }

    /// <summary>一场遭遇所处的阶段。</summary>
    public enum EncounterPhase
    {
        /// <summary>没有进行中的遭遇。</summary>
        None = 0,
        /// <summary>
        /// 集结阶段：**只在"附近真的有人可能来"时才进入**，且带可见倒计时。
        /// 没人可能来的话直接跳过这个阶段。
        /// </summary>
        Gathering = 1,
        /// <summary>进行中：人数与难度已锁定。</summary>
        Active = 2,
        /// <summary>已结束。</summary>
        Finished = 3
    }

    /// <summary>人数怎么定。</summary>
    public enum GroupScalingMode
    {
        /// <summary>
        /// 动态缩放（**默认**）：中途有人加入时，按"已损失生命比例"重新缩放最大生命。
        ///
        ///   1 人打，怪 100 血，已损失 30 → 剩 70
        ///   B 加入 → 上限变 200，剩余血量按同比例缩放 → 140
        ///
        /// 数学上是自洽的（已造成的伤害在 2 人尺度下等效 60，占比不变）。
        /// 而且在这个游戏里方向是**变爽**而不是变难：数值变动是最廉价的资源，
        /// 血池越大，"改骰子/改数值"这类卡的收益空间越大。
        ///
        /// ── 缩放的对象只有一类 ────────────────────────────────────
        /// **只缩放"怪因面对更多人而变强的部分"：最大生命、怪自身的强化。**
        /// **不要缩放玩家施加的 buff/debuff（中毒、易伤、虚弱…）** ——
        /// 那是玩家的输出成果，跟"来了几个人"无关；缩放它等于二次放大玩家输出。
        /// 纯进攻的敌人意图也不需要重新决策，两个人一起打就行了。
        /// 需要单独处理的只有**特殊意图**（例如"对没攻击它的玩家塞炸弹"），
        /// 那件事由带 TargetPeer 的 MonsterAction 解决，与缩放无关。
        ///
        /// ── 附带效果（重要）──────────────────────────────────────
        /// 人数随时可变 → **不再需要集结窗口** → "谁先进去"从**正确性问题**降级成**体验问题**。
        /// </summary>
        DynamicRescale = 0,

        /// <summary>
        /// 锁定快照：集结阶段结束时定死人数与难度，之后不再变。
        /// 代码路径更简单，但**需要集结窗口来保证正确性**（否则中途加入的人会改变数值），
        /// 而且会浪费一次一起玩的机会。
        /// </summary>
        LockedSnapshot = 1
    }

    /// <summary>地图节点的类型。用来决定"这个节点值不值得等人"。</summary>
    public enum NodeKind
    {
        Unknown = 0,
        /// <summary>战斗。**等不起** —— 雾在逼近，而且不参战的人进不来。</summary>
        Combat = 1,
        /// <summary>商店。等得起，甚至想一起逛。</summary>
        Shop = 2,
        /// <summary>篝火。等得起。</summary>
        Campfire = 3,
        /// <summary>事件。等得起。</summary>
        Event = 4,
        /// <summary>纯通道格（无内容）。等不等都行。</summary>
        Empty = 5
    }

    /// <summary>要不要集结、以及等多久。由游戏适配层按"节点类型 + 距离"给出。</summary>
    public readonly struct GatherDecision
    {
        public readonly bool Gather;
        public readonly int WindowMs;

        public GatherDecision(bool gather, int windowMs)
        {
            Gather = gather;
            WindowMs = windowMs;
        }

        public static readonly GatherDecision Immediate = new GatherDecision(false, 0);
        public static GatherDecision Wait(int ms) => new GatherDecision(true, ms);

        public override string ToString() => Gather ? $"集结 {WindowMs}ms" : "零延迟";
    }

    /// <summary>
    /// 一次多人遭遇。
    ///
    /// ── 先决定用哪种缩放，因为它决定了"要不要集结" ────────────
    ///
    /// | 缩放模式 | 人数可变吗 | 需要集结窗口吗 |
    /// |---|---|---|
    /// | <see cref="GroupScalingMode.LockedSnapshot"/> | 不可变 | **需要**。窗口是"最后一次能改人数的机会"，这是**正确性**要求 |
    /// | <see cref="GroupScalingMode.DynamicRescale"/>（默认） | 随时可变 | **不需要**。窗口只剩"让队友有条理汇合"的作用，是**体验**选项 |
    ///
    /// 所以在默认的 DynamicRescale 下，<see cref="GatherPolicy"/> 不注入就是正确答案 ——
    /// 玩家随时进来，数值随时跟着变，游戏不会出错。
    /// 只在实测觉得"想一起打但老是错开"很明显时，才按节点类型配一点等待。
    ///
    /// ── 分组硬约束（只在真的启用了集结时才需要遵守）──────────
    ///   · 集结期间必须拦输入（不能在"人数还没定"的状态上结算）
    ///   · 集结期间必须显示倒计时（否则玩家以为卡了）
    ///   · 怪行动前检查 <see cref="CanResolve"/>
    /// DynamicRescale + 零延迟的路径下，这三条自动满足（永远不会进入 Gathering）。
    /// </summary>
    public sealed class EncounterCoordinator
    {
        public sealed class Encounter
        {
            public int NodeIndex;
            public NodeKind Kind = NodeKind.Unknown;
            public int StartedBy;
            public EncounterPhase Phase = EncounterPhase.None;
            public DateTime OpenedUtc;
            public int WindowMs;
            public GroupScalingMode Scaling = GroupScalingMode.DynamicRescale;
            public readonly List<int> Members = new List<int>();

            /// <summary>锁定后的难度档。Gathering 期间为 null。</summary>
            public DifficultyProfile Locked;

            /// <summary>本次集结的实际时长（0 = 没有集结过）。</summary>
            public int ActualGatherMs;

            public bool IsOpen => Phase == EncounterPhase.Gathering
                                  && (DateTime.UtcNow - OpenedUtc).TotalMilliseconds < WindowMs;

            public int RemainingMs => Phase != EncounterPhase.Gathering
                ? 0
                : Math.Max(0, WindowMs - (int)(DateTime.UtcNow - OpenedUtc).TotalMilliseconds);

            /// <summary>**结算是否可以开始。** 游戏层在让怪行动之前必须检查它。</summary>
            public bool CanResolve => Phase == EncounterPhase.Active;

            public override string ToString()
                => $"节点{NodeIndex}({Kind}) [{Phase}] 由 P{StartedBy} 触发，{Members.Count} 人，" +
                   (Phase == EncounterPhase.Gathering ? $"还剩 {RemainingMs}ms" : "已锁定") +
                   (Scaling == GroupScalingMode.DynamicRescale ? "（动态缩放）" : "（锁定快照）");
        }

        private Encounter _current;

        /// <summary>集结窗口的最大长度上限（防止策略返回离谱的值）。</summary>
        public int MaxWindowMs { get; set; } = 6000;

        public GroupScalingMode Scaling { get; set; } = GroupScalingMode.DynamicRescale;

        /// <summary>
        /// **要不要集结、等多久。（默认 null = 不集结，零延迟）**
        ///
        /// ⚠ 注意：在 <see cref="GroupScalingMode.DynamicRescale"/> 下这个策略**不是必需的** ——
        /// 人数随时可以变，中途加入不会让游戏出错，所以等待只是一个体验选项。
        /// 只有在实测觉得"想一起打但老是错开"很明显时，才需要注入它。
        ///
        /// 真要注入，建议按节点类型分层：
        ///   · Combat：相邻 1 格内有未在战斗中的队友 → Wait(1200)
        ///   · Shop / Campfire / Event：2～3 格内有 → Wait(3000)
        ///   · 其余：Immediate
        /// </summary>
        public Func<int, NodeKind, PeerId, GatherDecision> GatherPolicy;

        /// <summary>难度档的来源。由上层注入（通常是 Runtime 的基准难度）。</summary>
        public Func<int, DifficultyProfile> DifficultyFor { get; set; }
            = n => new DifficultyProfile(n);

        public Encounter Current => _current;
        public EncounterPhase Phase => _current?.Phase ?? EncounterPhase.None;

        public event Action<Encounter> Opened;
        public event Action<Encounter, PeerId> MemberJoined;
        public event Action<Encounter, List<PeerId>> Locked;
        /// <summary>动态缩放模式下，中途有人加入导致数值重算。</summary>
        public event Action<Encounter, PeerId> Rescaled;

        /// <summary>
        /// 结算是否可以进行。**游戏层在让怪行动之前必须检查它。**
        /// </summary>
        public bool CanResolve => _current?.CanResolve ?? true;

        /// <summary>本地玩家现在能不能操作（集结期间应当禁用出牌，但要显示倒计时）。</summary>
        public bool LocalInputAllowed => Phase != EncounterPhase.Gathering;

        /// <summary>
        /// 有人走到了触发节点。
        /// **策略说不用等 → 直接进入 Active，零延迟。**
        /// </summary>
        public Encounter Open(int nodeIndex, NodeKind kind, PeerId trigger, IEnumerable<PeerId> presentNow)
        {
            var enc = new Encounter
            {
                NodeIndex = nodeIndex,
                Kind = kind,
                StartedBy = trigger.Value,
                Scaling = Scaling,
                OpenedUtc = DateTime.UtcNow
            };
            enc.Members.Add(trigger.Value);
            foreach (var p in presentNow)
            {
                if (!enc.Members.Contains(p.Value)) enc.Members.Add(p.Value);
            }

            GatherDecision decision = GatherPolicy != null
                ? GatherPolicy(nodeIndex, kind, trigger)
                : GatherDecision.Immediate;

            if (decision.WindowMs > MaxWindowMs) decision = GatherDecision.Wait(MaxWindowMs);

            enc.WindowMs = decision.Gather ? decision.WindowMs : 0;
            enc.ActualGatherMs = enc.WindowMs;

            _current = enc;

            if (decision.Gather && enc.WindowMs > 0)
            {
                enc.Phase = EncounterPhase.Gathering;
                Opened?.Invoke(enc);
            }
            else
            {
                // 不值得等 → 直接开打
                LockWith(DifficultyFor(enc.Members.Count), enc);
            }
            return enc;
        }

        /// <summary>有人在窗口期内走到了这个节点。</summary>
        public bool TryJoin(int nodeIndex, PeerId peer)
        {
            var enc = _current;
            if (enc == null) return false;
            if (enc.NodeIndex != nodeIndex) return false;
            if (enc.Members.Contains(peer.Value)) return false;

            // 集结中：并入
            if (enc.Phase == EncounterPhase.Gathering && enc.IsOpen)
            {
                enc.Members.Add(peer.Value);
                MemberJoined?.Invoke(enc, peer);
                return true;
            }

            // 已锁定 + 动态缩放：允许加入，但要重算数值
            if (enc.Phase == EncounterPhase.Active && enc.Scaling == GroupScalingMode.DynamicRescale)
            {
                enc.Members.Add(peer.Value);
                enc.Locked = DifficultyFor(enc.Members.Count);
                MemberJoined?.Invoke(enc, peer);
                Rescaled?.Invoke(enc, peer);
                return true;
            }

            return false;
        }

        /// <summary>窗口到期时由上层调用。返回是否发生了锁定。</summary>
        public bool CloseIfExpired()
        {
            var enc = _current;
            if (enc == null || enc.Phase != EncounterPhase.Gathering) return false;
            if ((DateTime.UtcNow - enc.OpenedUtc).TotalMilliseconds < enc.WindowMs) return false;

            LockWith(DifficultyFor(enc.Members.Count), enc);
            return true;
        }

        private void LockWith(DifficultyProfile profile, Encounter enc)
        {
            enc.Locked = profile ?? new DifficultyProfile(enc.Members.Count);
            enc.Phase = EncounterPhase.Active;
            var members = enc.Members.ConvertAll(v => new PeerId(v));
            Locked?.Invoke(enc, members);
        }

        /// <summary>战斗结束。</summary>
        public void Finish()
        {
            if (_current != null) _current.Phase = EncounterPhase.Finished;
        }

        public void Reset() => _current = null;
    }
}


