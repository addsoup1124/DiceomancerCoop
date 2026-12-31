using System;
using System.Collections.Generic;

namespace Diceomancer.Coop
{
    /// <summary>
    /// 随机流的归属。决定"这条流的随机数由谁产生、要不要跨机一致"。
    ///
    /// 划分的依据见 DESIGN.md §1：**随机数不是一个全局序列，是一组命名空间隔离的流。**
    /// 混用两条流是同源分叉的最常见原因。
    /// </summary>
    public enum StreamOwner
    {
        /// <summary>只影响本机、不影响任何人的状态。粒子、音效变调、UI 抖动。不参与同步。</summary>
        Local = 0,
        /// <summary>属于某个玩家动作的效果与数值。纯函数派生，与全局顺序无关。</summary>
        Action = 1,
        /// <summary>全局共享、生成一次广播出去。地图布局、遭遇池、商店库存、事件池、起手牌。</summary>
        HostOwned = 2,
        /// <summary>
        /// 需要多次求值且必须两端一致的流。
        /// **未实现** —— 现在被访问会抛异常，避免有人误以为它是同步的。
        /// 接入方式见 DESIGN.md §1.5 的"升级 A"。
        /// </summary>
        Synced = 3
    }

    /// <summary>命名流。新增随机来源时先在这里登记，再使用。</summary>
    public enum RandomStream
    {
        /// <summary>默认流。别的地方想不到用哪条时用它，但**不要**把它当成共享流。</summary>
        Default = 0,
        Map = 1,
        Encounter = 2,
        Shop = 3,
        Event = 4,
        CardReward = 5,
        BattleSetup = 6,
        MonsterAi = 7,
        Loot = 8,
        Count = 9
    }

    /// <summary>
    /// 已同步随机流的服务端。**只有主机实现它**；客户端实现是"发请求 + 等待应答"。
    ///
    /// 现在没有任何实现 —— 这是给"随机数深化"预留的接口，见 DESIGN.md §1.5。
    /// </summary>
    public interface ISyncedRandomServer
    {
        /// <summary>求值并保证两端拿到同一个数。</summary>
        int Next(int streamIndex, int minInclusive, int maxExclusive, string tag);
    }

    /// <summary>
    /// 一条独立的随机流。内部是一个独立的 xorshift 状态。
    /// </summary>
    public sealed class StreamRandom
    {
        private readonly DeterministicRandom _rng;
        private long _drawCount;

        public StreamOwner Owner { get; }
        public RandomStream Stream { get; }
        /// <summary>这条流被取过多少次。**不要用它做分支判断** —— 那就等于把随机变回顺序相关了。</summary>
        public long DrawCount => _drawCount;

        internal StreamRandom(StreamOwner owner, RandomStream stream, int seed)
        {
            Owner = owner;
            Stream = stream;
            _rng = new DeterministicRandom(seed);
        }

        public int Next(int maxExclusive) { _drawCount++; return _rng.Next(maxExclusive); }
        public int Next(int minInclusive, int maxExclusive) { _drawCount++; return _rng.Next(minInclusive, maxExclusive); }
        public byte[] RollDice(int count, int maxFace) { _drawCount++; return _rng.RollDice(count, maxFace); }
        public float NextFloat(float min, float max, int scale = 100000)
        {
            _drawCount++;
            if (max <= min) return min;
            int lo = (int)Math.Round((double)min * scale);
            int hi = (int)Math.Round((double)max * scale);
            if (hi <= lo) return min;
            return _rng.Next(lo, hi) / (float)scale;
        }

        public ulong Snapshot() => _rng.Snapshot();

        /// <summary>存档/复现用。</summary>
        public override string ToString() => $"{Owner}/{Stream} draws={_drawCount}";
    }

    /// <summary>
    /// 一局游戏的随机数门面。**所有随机都必须经过这里。**
    ///
    /// ── 三层结构 ────────────────────────────────────────────────
    ///   RunSeed（一局一个整数，主机在握手下发）
    ///     └─ RandomStream（命名流）
    ///          ├─ HostOwned 流：生成一次、广播结果（地图、遭遇、商店、事件）
    ///          ├─ Action 流：seed = f(runSeed, 玩家, 序号)，与全局顺序无关
    ///          └─ Synced 流：预留，未实现
    ///
    /// ── 为什么这么分 ────────────────────────────────────────────
    /// 如果全局只有一个随机序列，那么"谁做了什么"会改变别人取到的随机数。
    /// 例：怪"给没攻击它的玩家塞炸弹"，B 是否被塞会取决于 A 的动作消费了几个随机数 ——
    /// 两端只要对消费次数有一丝分歧就分叉。所以必须按归属隔离。
    ///
    /// ── 现在用哪条 ──────────────────────────────────────────────
    ///   RunRandom.Stream(StreamOwner.HostOwned, RandomStream.Map)
    ///   RunRandom.Action(source, ordinal)
    ///   RunRandom.Local()
    /// </summary>
    public sealed class RunRandom
    {
        /// <summary>本局固定种子。主机在 StartRun 里下发，两端必须相同。</summary>
        public int RunSeed { get; private set; }

        /// <summary>
        /// 采用主机发下来的种子（客人用）。
        ///
        /// 这是"两人走同一张地图"的地基：地图/遭遇/起手牌都是靠 <see cref="World"/> 这条流生成的，
        /// 而这条流的种子就是 `RunSeed`。各端自己随机出来的种子必然不同，所以客人必须被改写成主机的。
        /// 改写后所有已建的命名流作废（连带世界流），下次取用时按新种子重新播种。
        /// </summary>
        public void SetRunSeed(int runSeed)
        {
            if (RunSeed == runSeed) return;
            RunSeed = runSeed;
            _streams.Clear();
        }

        /// <summary>已同步随机流的服务端。null 表示"Synced 流不可用"。</summary>
        public ISyncedRandomServer SyncedServer { get; set; }

        private readonly Dictionary<int, StreamRandom> _streams = new Dictionary<int, StreamRandom>();
        // DOTween / Unity 的某些回调会在别的线程里碰 Random —— 字典必须加锁，
        // 否则就是"Operations that change non-concurrent collections must have exclusive access"崩溃。
        private readonly object _streamsLock = new object();

        public RunRandom(int runSeed)
        {
            RunSeed = runSeed;
        }

        private static int Key(StreamOwner owner, RandomStream stream) => ((int)owner << 16) | (int)stream;

        /// <summary>
        /// **全局世界流。** 把游戏自己的 `UnityEngine.Random` / `System.Random` 整体接到这一条上：
        /// 只要两端按同样的顺序取数，地图、遭遇池、起手牌、怪物意图就全都一致 ——
        /// 这才是"广播种子，单局内所有生成结果自然相同"的那条设计（DESIGN.md §1）。
        ///
        /// 用 `HostOwned/Default` 这个名字而不是 `Local`：它确实是"全局共享、与具体动作无关"的语义。
        /// 注意它**按取用顺序**推进，所以两端必须在同一处归零（见 <see cref="ResetWorld"/>）。
        /// </summary>
        public StreamRandom World => Stream(StreamOwner.HostOwned, RandomStream.Default);

        /// <summary>开局前把全局世界流归零，两端从同一个计数开始。</summary>
        public void ResetWorld()
        {
            lock (_streamsLock) _streams.Remove(Key(StreamOwner.HostOwned, RandomStream.Default));
        }

        // ── 命名流 ────────────────────────────────────────────────

        /// <summary>
        /// 取一条命名流。同一条流在本机的生命周期内是同一个实例（状态连续）。
        /// **不要用 HostOwned 流去做逐帧随机** —— 它是"生成一次"的语义。
        /// </summary>
        public StreamRandom Stream(StreamOwner owner, RandomStream stream)
        {
            if (owner == StreamOwner.Action)
                throw new InvalidOperationException(
                    "Action 流不能这样取：动作随机必须用 ForAction(source, ordinal)，它与动作一一对应、可重入、与全局顺序无关。");

            if (owner == StreamOwner.Synced)
                throw new InvalidOperationException(
                    SyncedServer == null
                        ? "Synced 流尚未接入（SyncedServer 为 null）。见 DESIGN.md §1.5 的升级 A；在此之前请不要使用它。"
                        : "Synced 流不走 StreamRandom 接口，请用 NextSynced(stream, min, max, tag)。");

            int key = ((int)owner << 16) | (int)stream;
            // 加锁：DOTween 等回调会在别的线程取随机数，裸字典会崩
            // （"Operations that change non-concurrent collections must have exclusive access"）。
            lock (_streamsLock)
            {
                StreamRandom r;
                if (!_streams.TryGetValue(key, out r))
                {
                    r = new StreamRandom(owner, stream, SeedFor(RunSeed, key, (int)stream));
                    _streams[key] = r;
                }
                return r;
            }
        }

        /// <summary>
        /// **已同步随机流的唯一入口。** 现在没有任何实现，所以会抛异常 ——
        /// 这是刻意的：宁可炸，也不要让人误以为"这条流两端一致"。
        ///
        /// 将来接入时，只需要给 <see cref="SyncedServer"/> 赋一个实现，
        /// 这里的代码**一个字都不用改**。见 DESIGN.md §1.5 的升级 A。
        /// </summary>
        public int NextSynced(RandomStream stream, int minInclusive, int maxExclusive, string tag = null)
        {
            var server = SyncedServer;
            if (server == null)
            {
                throw new InvalidOperationException(
                    $"Synced 流（{stream}）尚未接入：SyncedServer 为 null。\n" +
                    "这说明有代码请求了\"需要两端共同消费的随机序列\"，但同步后端还没实现。\n" +
                    "要么改用 ForAction / HostOwned 流，要么按 DESIGN.md §1.5 接入 ISyncedRandomServer。");
            }
            return server.Next((int)stream, minInclusive, maxExclusive, tag ?? stream.ToString());
        }

        /// <summary>Synced 流是否可用（UI/诊断用，避免靠 try/catch 判断）。</summary>
        public bool SyncedAvailable => SyncedServer != null;

        /// <summary>本机专用随机：粒子、音效变调、UI 抖动。不参与同步，各端可以不同。</summary>
        public DeterministicRandom Local()
        {
            var r = Stream(StreamOwner.Local, RandomStream.Default);
            return new DeterministicRandom((int)(r.Snapshot() ^ (ulong)Environment.TickCount));
        }

        // ── 动作级（与全局顺序无关）──────────────────────────────

        /// <summary>
        /// 某个动作的随机流。纯函数：不推进任何全局状态。
        /// 两端对同一个 (source, ordinal) 永远算出同一个值 ——
        /// 这是"本地先执行、之后再对齐顺序"能成立的根本原因。
        /// </summary>
        public DeterministicRandom ForAction(PeerId source, int ordinal)
            => new DeterministicRandom(SeedFor(source, ordinal));

        public int SeedFor(PeerId source, int ordinal)
            => SeedFor(RunSeed, source.Value, ordinal);

        /// <summary>
        /// 与全局序列无关的随机选择（玩家开局选角色、AI 决策、给某人的随机奖励）。
        /// salt 由调用方给一个**稳定值**（选项数量、事件 ID、货架槽位），不要传时间戳或随机数。
        /// </summary>
        public DeterministicRandom ForChoice(PeerId peer, int salt)
            => new DeterministicRandom(SeedFor(RunSeed, peer.Value, salt));

        /// <summary>
        /// 给"私有数据、但用主机流生成"的场合用：
        /// 同一个种子 + 玩家索引，保证每人的内容由共享种子确定却各不相同。
        /// 例：商店货架 —— 每个人都有一份，但内容不同。
        /// </summary>
        public DeterministicRandom ForPlayerFrom(RandomStream stream, PeerId peer, int salt = 0)
        {
            int baseSeed = SeedFor(RunSeed, ((int)StreamOwner.HostOwned << 16) | (int)stream, (int)stream);
            return new DeterministicRandom(SeedFor(baseSeed, peer.Value, salt));
        }

        // ── 派生核心 ──────────────────────────────────────────────

        /// <summary>三段混合的纯函数。Public 是为了让测试能直接验证"位置无关"。</summary>
        public static int SeedFor(int runSeed, int source, int ordinal)
        {
            unchecked
            {
                uint h = (uint)runSeed * 2654435761u;
                h ^= (uint)source * 2246822519u;
                h = (h << 13) | (h >> 19);
                h ^= (uint)ordinal * 3266489917u;
                h = (h << 17) | (h >> 15);
                h ^= h >> 16;
                return h == 0 ? unchecked((int)0x9E3779B9u) : unchecked((int)h);
            }
        }

        /// <summary>整局可复现。</summary>
        public override string ToString() => $"RunSeed={RunSeed} streams={_streams.Count}";
    }

    /// <summary>
    /// 保险丝：即使有人不小心在动作结算里用了全局随机（例如 `UnityEngine.Random`），
    /// 也把它换成一个**只依赖当前动作种子**的可复现流。
    ///
    /// 这一层的作用是容错而不是主路径。正确做法是所有随机都走 RunRandom；
    /// 但真实游戏里总有漏网之鱼，有一个兜底比一个都不抓强。
    /// </summary>
    public sealed class ActionScopedRandom
    {
        private DeterministicRandom _current;
        private PeerId _source = PeerId.None;
        private int _ordinal = -1;

        public bool Active => _current != null;

        public (PeerId source, int ordinal) Context => (_source, _ordinal);

        public void Begin(PeerId source, int ordinal, RunRandom run)
        {
            _source = source;
            _ordinal = ordinal;
            _current = run?.ForAction(source, ordinal);
        }

        public void End()
        {
            _current = null;
            _source = PeerId.None;
            _ordinal = -1;
        }

        public int Next(int minInclusive, int maxExclusive)
        {
            if (_current == null || maxExclusive <= minInclusive) return minInclusive;
            return _current.Next(minInclusive, maxExclusive);
        }

        public float NextFloat(float min, float max, int scale = 100000)
        {
            if (_current == null || max <= min) return min;
            int lo = (int)Math.Round((double)min * scale);
            int hi = (int)Math.Round((double)max * scale);
            if (hi <= lo) return min;
            return _current.Next(lo, hi) / (float)scale;
        }
    }
}
