using System;
using System.Collections.Generic;

namespace Diceomancer.Coop
{
    /// <summary>
    /// HP revision 协议（设计稿 v7）的**纯逻辑**状态机 —— 不依赖 Unity / BepInEx / 网络。
    ///
    /// 这一层只回答「协议状态该怎么变」：host 侧定序（<see cref="HpRevisionHost"/>）与
    /// 客户端/主机本地视图（<see cref="HpRevisionEndpoint"/>）。真正的 Harmony 挂点、
    /// 游戏对象写血、消息收发留给后续集成阶段（`sync/hp-revision` 第一阶段只做 Core）。
    ///
    /// 覆盖的设计要点（docs/HP-REVISION-PROTOCOL-DESIGN.md v7）：
    ///   - 每怪独立 revision（EncounterEpoch + EnemyId），Set 可重基，DeltaBatch 在
    ///     BaseRev &lt; hostNextRev 时 HpReject(RebaseUnsafe)；
    ///   - 两层状态：authoritative state + Pending 本地操作重放；
    ///   - 死亡终态 DeathCommitted：全段归零后任何恢复正数的写入 → HpReject(TargetAlreadyDead)；
    ///   - 死亡状态机：authorityHpDead / deathReleased / deathCompleted，放行条件
    ///     authorityHpDead &amp;&amp; pending==0 &amp;&amp; !deathReleased；
    ///   - 统一封装 TerminatePending（删 Pending + 权威更新 + TryReleaseDeath 一体）；
    ///   - 过期 HpReject 不得覆盖较新的权威状态（&gt; / == / &lt; 三分支）；
    ///   - WinConfirm 权威胜利终态 + RequiredRosterRevision 屏障。
    /// </summary>
    public enum HpOpKind
    {
        Set = 0,
        DeltaBatch = 1,
        Internal = 2,
    }

    public enum HpRejectReason
    {
        None = 0,
        StaleEpoch = 1,
        StaleIncarnation = 2,
        TargetAlreadyDead = 3,
        RebaseUnsafe = 4,
        InvalidBaseRev = 5,
    }

    /// <summary>操作标识：(PeerId, PeerIncarnation, EnemyId, Seq)。</summary>
    public sealed class HpOpId : IEquatable<HpOpId>
    {
        public int Peer;
        public int Incarnation;
        public int EnemyId;
        public int Seq;

        public HpOpId()
        {
        }

        public HpOpId(int peer, int incarnation, int enemyId, int seq)
        {
            Peer = peer;
            Incarnation = incarnation;
            EnemyId = enemyId;
            Seq = seq;
        }

        public bool Equals(HpOpId other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Peer == other.Peer && Incarnation == other.Incarnation
                   && EnemyId == other.EnemyId && Seq == other.Seq;
        }

        public override bool Equals(object obj) => Equals(obj as HpOpId);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = Peer;
                h = (h * 397) ^ Incarnation;
                h = (h * 397) ^ EnemyId;
                h = (h * 397) ^ Seq;
                return h;
            }
        }

        public override string ToString() => "(" + Peer + "," + Incarnation + "," + EnemyId + "," + Seq + ")";
    }

    /// <summary>客户端 HP 请求（ClientHpOp）。</summary>
    public sealed class ClientHpOp
    {
        public int Epoch;
        public HpOpId OpId;
        public HpOpKind Kind;
        public int BaseRev;
        /// <summary>Set: 目标全段绝对值；DeltaBatch: 每段差量（after = before - delta）。</summary>
        public int[] Sections;
        /// <summary>可选：DeltaBatch 在 BaseRev == hostNextRev 时核对当前段值（不一致 → InvalidBaseRev）。</summary>
        public int[] From;
    }

    /// <summary>主机提交（HpCommit）。</summary>
    public sealed class HpCommit
    {
        public int Epoch;
        public int EnemyId;
        public int Rev;
        public HpOpId OriginOpId;
        public HpOpKind Kind;
        public int[] ResultSections;
        public bool DeathCommitted;
        public int RosterRevision;
    }

    /// <summary>主机拒绝（HpReject）。CurrentRev/AuthSections 是「主机当前权威值」。</summary>
    public sealed class HpReject
    {
        public int Epoch;
        public int EnemyId;
        public HpOpId OpId;
        public int CurrentRev;
        public int[] AuthSections;
        public HpRejectReason Reason;
    }

    /// <summary>单怪快照（HpSnapshot）。</summary>
    public sealed class HpSnapshot
    {
        public int Epoch;
        public int EnemyId;
        public int HpRev;
        public int[] Sections;
        public int Watermark;
        public int[] TerminatedSeqs;
        public int RosterRevision;
    }

    /// <summary>权威胜利终态确认（WinConfirm）：固定 EncounterEpoch + RequiredRosterRevision。</summary>
    public sealed class WinConfirm
    {
        public int Epoch;
        public int RequiredRosterRevision;
    }

    internal static class HpRevUtil
    {
        public static int[] Copy(int[] a) => a == null ? new int[0] : (int[])a.Clone();

        public static bool AllZero(int[] a)
        {
            if (a == null) return true;
            for (int i = 0; i < a.Length; i++) if (a[i] != 0) return false;
            return true;
        }

        public static bool HasPositive(int[] a)
        {
            if (a == null) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] > 0) return true;
            return false;
        }

        public static bool Equal(int[] a, int[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>原版 ApplyHpDeltaBatchArray 的逐段 after = before - delta，Clamp 到 0..cap（cap 缺省按 before）。</summary>
        public static int[] ApplyDelta(int[] state, int[] delta)
        {
            int n = state == null ? 0 : state.Length;
            var r = new int[n];
            for (int i = 0; i < n; i++)
            {
                int d = delta != null && i < delta.Length ? delta[i] : 0;
                int after = state[i] - d;
                if (after < 0) after = 0;
                if (after > state[i]) after = state[i]; // cap = 当前上限（不回血）
                r[i] = after;
            }
            return r;
        }
    }

    /// <summary>
    /// 主机侧权威状态：每怪 hostNextRev、authHp、DeathCommitted 终态、EnemyRosterRevision、WinConfirm。
    /// 定序规则：主机的接收顺序决定并发操作先后。
    /// </summary>
    public sealed class HpRevisionHost
    {
        public int Epoch { get; private set; }

        private readonly Dictionary<int, int> _hostNextRev = new Dictionary<int, int>();
        private readonly Dictionary<int, int[]> _authHp = new Dictionary<int, int[]>();
        private readonly HashSet<int> _deathCommitted = new HashSet<int>();
        private readonly Dictionary<int, int> _peerIncarnation = new Dictionary<int, int>();
        private int _enemyRosterRevision;
        private WinConfirm _winConfirm;

        public int EnemyRosterRevision => _enemyRosterRevision;
        public WinConfirm WinConfirm => _winConfirm;
        public bool WinTerminal => _winConfirm != null;

        public void BeginEncounter(int epoch)
        {
            Epoch = epoch;
            _hostNextRev.Clear();
            _authHp.Clear();
            _deathCommitted.Clear();
            _enemyRosterRevision = 0;
            _winConfirm = null;
        }

        public void RegisterPeer(int peer, int incarnation) => _peerIncarnation[peer] = incarnation;

        public void SetEnemy(int enemyId, int[] sections)
        {
            _authHp[enemyId] = HpRevUtil.Copy(sections);
            _hostNextRev[enemyId] = 0;
        }

        public int NextRevOf(int enemyId) => _hostNextRev.TryGetValue(enemyId, out var v) ? v : 0;

        public int[] AuthSectionsOf(int enemyId)
            => _authHp.TryGetValue(enemyId, out var v) ? HpRevUtil.Copy(v) : new int[0];

        public bool IsDeathCommitted(int enemyId) => _deathCommitted.Contains(enemyId);

        /// <summary>主机本地 Set（原版 TakeDamage 已改本地游戏对象之后，走同一提交路径）。终态后正数写入 → null（入口阻止）。</summary>
        public HpCommit HostLocalSet(int enemyId, int[] sections)
        {
            if (_deathCommitted.Contains(enemyId) && HpRevUtil.HasPositive(sections)) return null;
            return Commit(enemyId, null, HpOpKind.Set, HpRevUtil.Copy(sections));
        }

        /// <summary>
        /// 主机内部 HP 写入的唯一入口（v7）：难度缩放 / 人数变化重算 / 直接写段值 / SuppressHpEvents 写血段
        /// 都必须经过这里。死亡终态后正数写入在**入口**阻止（不写 authHp、不 bump rev、不广播）。
        /// </summary>
        public HpCommit HostInternalHpUpdate(int enemyId, int[] sections, string reason)
        {
            if (_deathCommitted.Contains(enemyId) && HpRevUtil.HasPositive(sections)) return null;
            return Commit(enemyId, null, HpOpKind.Internal, HpRevUtil.Copy(sections));
        }

        /// <summary>主机本地 Delta（原版结算的差量）：走同一提交路径。</summary>
        public HpCommit HostLocalDelta(int enemyId, int[] deltas)
        {
            var result = HpRevUtil.ApplyDelta(AuthSectionsOf(enemyId), deltas);
            if (_deathCommitted.Contains(enemyId) && HpRevUtil.HasPositive(result)) return null;
            return Commit(enemyId, null, HpOpKind.DeltaBatch, result);
        }

        /// <summary>
        /// 收到 ClientHpOp：验证 epoch/incarnation → 死亡终态 → baseRev 规则 → 定序提交或拒绝。
        /// 返回 <see cref="HpCommit"/> 或 <see cref="HpReject"/>。
        /// </summary>
        public object HandleClientOp(ClientHpOp op)
        {
            if (op == null) return null;
            if (op.Epoch != Epoch) return Reject(op, HpRejectReason.StaleEpoch);

            int inc;
            if (op.OpId == null
                || !_peerIncarnation.TryGetValue(op.OpId.Peer, out inc)
                || inc != op.OpId.Incarnation)
                return Reject(op, HpRejectReason.StaleIncarnation);

            int e = op.OpId.EnemyId;
            int cur = NextRevOf(e);

            if (_deathCommitted.Contains(e))
            {
                int[] would = op.Kind == HpOpKind.DeltaBatch
                    ? HpRevUtil.ApplyDelta(AuthSectionsOf(e), op.Sections)
                    : HpRevUtil.Copy(op.Sections);
                if (HpRevUtil.HasPositive(would)) return Reject(op, HpRejectReason.TargetAlreadyDead);
            }

            if (op.BaseRev > cur) return Reject(op, HpRejectReason.InvalidBaseRev);

            int[] result;
            if (op.Kind == HpOpKind.DeltaBatch)
            {
                if (op.BaseRev < cur) return Reject(op, HpRejectReason.RebaseUnsafe);
                if (op.From != null && !HpRevUtil.Equal(op.From, AuthSectionsOf(e)))
                    return Reject(op, HpRejectReason.InvalidBaseRev);
                result = HpRevUtil.ApplyDelta(AuthSectionsOf(e), op.Sections);
            }
            else
            {
                // Set 可重基：BaseRev < cur 也按绝对值覆盖（死亡终态已在上面拦掉）。
                result = HpRevUtil.Copy(op.Sections);
            }

            return Commit(e, op.OpId, op.Kind, result);
        }

        private HpCommit Commit(int enemyId, HpOpId origin, HpOpKind kind, int[] result)
        {
            int rev = NextRevOf(enemyId) + 1;
            _hostNextRev[enemyId] = rev;
            _authHp[enemyId] = HpRevUtil.Copy(result);

            if (HpRevUtil.AllZero(result)) _deathCommitted.Add(enemyId);

            return new HpCommit
            {
                Epoch = Epoch,
                EnemyId = enemyId,
                Rev = rev,
                OriginOpId = origin,
                Kind = kind,
                ResultSections = HpRevUtil.Copy(result),
                DeathCommitted = _deathCommitted.Contains(enemyId),
                RosterRevision = _enemyRosterRevision,
            };
        }

        private HpReject Reject(ClientHpOp op, HpRejectReason reason)
        {
            int e = op.OpId != null ? op.OpId.EnemyId : 0;
            return new HpReject
            {
                Epoch = Epoch,
                EnemyId = e,
                OpId = op.OpId,
                CurrentRev = NextRevOf(e),
                AuthSections = AuthSectionsOf(e),
                Reason = reason,
            };
        }

        public int BumpRosterRevision() => ++_enemyRosterRevision;

        /// <summary>生成权威胜利终态确认：固定当前 epoch 与 RequiredRosterRevision。</summary>
        public WinConfirm IssueWinConfirm()
        {
            _winConfirm = new WinConfirm { Epoch = Epoch, RequiredRosterRevision = _enemyRosterRevision };
            return _winConfirm;
        }

        /// <summary>胜利终态后，普通操作不得再增加参与胜负判定的敌人。</summary>
        public bool TryAddRosterParticipant(int enemyId)
        {
            if (_winConfirm != null) return false;
            ++_enemyRosterRevision;
            return true;
        }

        /// <summary>若游戏确实允许胜利确认后改变敌人集合：先撤销旧确认，改完必须重新生成。</summary>
        public void InvalidateWinConfirm() => _winConfirm = null;
    }

    /// <summary>死亡链完成上下文（对应 (EncounterEpoch, EnemyId) 的死亡链 + 三个完成前置）。</summary>
    public sealed class DeathChainContext
    {
        public int Epoch;
        public int EnemyId;
        public bool EnemyPerishDone;
        public bool DeathLogicDone;
        public bool SyncSideEffectsDone;
    }

    /// <summary>
    /// 客户端（以及主机本地视图）的 HP revision 状态机：
    /// Authoritative State + Pending 本地操作重放 + 死亡状态机 + 胜利确认屏障。
    /// </summary>
    public sealed class HpRevisionEndpoint
    {
        public int Epoch;
        public int LocalPeer;
        public int LocalIncarnation;

        private readonly Dictionary<int, int> _appliedRev = new Dictionary<int, int>();
        private readonly Dictionary<int, int[]> _authHp = new Dictionary<int, int[]>();
        private readonly Dictionary<int, List<ClientHpOp>> _pending = new Dictionary<int, List<ClientHpOp>>();
        private readonly Dictionary<int, List<HpCommit>> _commitBuffer = new Dictionary<int, List<HpCommit>>();

        private readonly HashSet<int> _authorityHpDead = new HashSet<int>();
        private readonly HashSet<int> _deathReleased = new HashSet<int>();
        private readonly HashSet<int> _deathCompleted = new HashSet<int>();
        private readonly HashSet<int> _deathCommitted = new HashSet<int>();
        private readonly HashSet<int> _releaseArmed = new HashSet<int>();
        private readonly Dictionary<int, int> _deathChainEpoch = new Dictionary<int, int>();

        public int DeathReleasedCount;
        public int DeathCompletedCount;
        public bool SnapshotRequested;
        public int KnownRosterRev;
        public int AppliedRosterRev;
        public WinConfirm ReceivedWinConfirm;

        public void ResetForEpoch(int epoch)
        {
            Epoch = epoch;
            _appliedRev.Clear();
            _authHp.Clear();
            _pending.Clear();
            _commitBuffer.Clear();
            _authorityHpDead.Clear();
            _deathReleased.Clear();
            _deathCompleted.Clear();
            _deathCommitted.Clear();
            _releaseArmed.Clear();
            _deathChainEpoch.Clear();
            DeathReleasedCount = 0;
            DeathCompletedCount = 0;
            SnapshotRequested = false;
            KnownRosterRev = 0;
            AppliedRosterRev = 0;
            ReceivedWinConfirm = null;
        }

        public void InitEnemy(int enemyId, int[] sections, int appliedRev = 0)
        {
            _authHp[enemyId] = HpRevUtil.Copy(sections);
            _appliedRev[enemyId] = appliedRev;
        }

        public int AppliedRevOf(int enemyId) => _appliedRev.TryGetValue(enemyId, out var v) ? v : 0;

        public int[] AuthSectionsOf(int enemyId)
            => _authHp.TryGetValue(enemyId, out var v) ? HpRevUtil.Copy(v) : new int[0];

        public int PendingCountOf(int enemyId) => PendingList(enemyId).Count;

        public bool IsDeathReleased(int enemyId) => _deathReleased.Contains(enemyId);

        public bool IsDeathCompleted(int enemyId) => _deathCompleted.Contains(enemyId);

        public bool IsAuthorityHpDead(int enemyId) => _authorityHpDead.Contains(enemyId);

        public bool IsDeathCommitted(int enemyId) => _deathCommitted.Contains(enemyId);

        public bool IsReleaseArmed(int enemyId) => _releaseArmed.Contains(enemyId);

        private List<ClientHpOp> PendingList(int enemyId)
        {
            List<ClientHpOp> list;
            if (!_pending.TryGetValue(enemyId, out list))
            {
                list = new List<ClientHpOp>();
                _pending[enemyId] = list;
            }
            return list;
        }

        private List<HpCommit> BufferList(int enemyId)
        {
            List<HpCommit> list;
            if (!_commitBuffer.TryGetValue(enemyId, out list))
            {
                list = new List<HpCommit>();
                _commitBuffer[enemyId] = list;
            }
            return list;
        }

        public bool IsMine(HpOpId id) => id != null && id.Peer == LocalPeer && id.Incarnation == LocalIncarnation;

        public bool HasPending(HpOpId id)
        {
            if (id == null) return false;
            var list = PendingList(id.EnemyId);
            for (int i = 0; i < list.Count; i++) if (list[i].OpId.Equals(id)) return true;
            return false;
        }

        /// <summary>本地乐观执行一个 HP 操作：加入 Pending（之后由 RecomputeLocalView 重放）。</summary>
        public void AddPending(ClientHpOp op)
        {
            if (op == null) return;
            PendingList(op.OpId.EnemyId).Add(op);
        }

        /// <summary>Authoritative State + Pending 重放（按本机顺序）。</summary>
        public int[] LocalViewOf(int enemyId)
        {
            var state = AuthSectionsOf(enemyId);
            var list = PendingList(enemyId);
            for (int i = 0; i < list.Count; i++) state = ApplyOp(state, list[i]);
            return state;
        }

        private static int[] ApplyOp(int[] state, ClientHpOp op)
        {
            if (op == null) return state;
            if (op.Kind == HpOpKind.DeltaBatch) return HpRevUtil.ApplyDelta(state, op.Sections);
            return HpRevUtil.Copy(op.Sections); // Set（及 Internal）: 绝对值
        }

        /// <summary>
        /// 统一封装 TerminatePending(opId, authorityUpdate)：
        /// 删除 Pending + 应用权威状态更新 + TryReleaseDeath(enemyId) —— 同一个操作。
        /// 所有减少 Pending 的路径（Commit 确认含重复/旧自回声、HpReject、快照水位线清理、opLog 淘汰）都走这里。
        /// </summary>
        public bool TerminatePending(HpOpId opId, Action authorityUpdate)
        {
            if (opId == null) return false;
            var list = PendingList(opId.EnemyId);
            int idx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].OpId.Equals(opId)) { idx = i; break; }
            }
            if (idx < 0) return false;

            list.RemoveAt(idx);
            if (authorityUpdate != null) authorityUpdate();
            TryReleaseDeath(opId.EnemyId);
            return true;
        }

        /// <summary>收到 HpCommit：乱序缓冲 + 应用 + 自回声确认 TerminatePending + 死亡状态更新。</summary>
        public bool ReceiveCommit(HpCommit c)
        {
            if (c == null || c.Epoch != Epoch) return false;
            int e = c.EnemyId;
            int applied = AppliedRevOf(e);

            if (c.Rev <= applied)
            {
                // 重复/旧 HpCommit：若 OriginOpId 是自己的 Pending → 自回声确认也要 TerminatePending（v7）。
                if (c.OriginOpId != null && IsMine(c.OriginOpId)) TerminatePending(c.OriginOpId, null);
                return false;
            }

            if (c.Rev > applied + 1)
            {
                var buf = BufferList(e);
                if (buf.Count < 64) buf.Add(c);
                return false;
            }

            ApplyCommit(c);
            while (true)
            {
                HpCommit next = TakeNext(e);
                if (next == null) break;
                ApplyCommit(next);
            }
            return true;
        }

        private HpCommit TakeNext(int e)
        {
            var buf = BufferList(e);
            int want = AppliedRevOf(e) + 1;
            for (int i = 0; i < buf.Count; i++)
            {
                if (buf[i].Rev == want)
                {
                    var c = buf[i];
                    buf.RemoveAt(i);
                    return c;
                }
            }
            return null;
        }

        private void ApplyCommit(HpCommit c)
        {
            int e = c.EnemyId;
            _authHp[e] = HpRevUtil.Copy(c.ResultSections);
            _appliedRev[e] = c.Rev;

            if (c.OriginOpId != null && IsMine(c.OriginOpId)) TerminatePending(c.OriginOpId, null);

            if (c.DeathCommitted || HpRevUtil.AllZero(c.ResultSections))
            {
                _authorityHpDead.Add(e);
                if (c.DeathCommitted) _deathCommitted.Add(e);
            }

            TryReleaseDeath(e);
        }

        /// <summary>
        /// 收到 HpReject（v7）：按 CurrentRev 与 appliedRev 比较，权威状态只向前不回退。
        ///   &gt;  → 才用 AuthSections 更新并推进 appliedRev
        ///   == → 只核对一致性（不一致 → SnapshotRequested）
        ///   &lt;  → 只终结 OpId / 移 Pending；不覆盖 authHp、不回退 appliedRev
        /// </summary>
        public void ReceiveReject(HpReject r)
        {
            if (r == null || r.Epoch != Epoch) return;
            int e = r.EnemyId;
            int applied = AppliedRevOf(e);

            if (r.CurrentRev > applied)
            {
                _authHp[e] = HpRevUtil.Copy(r.AuthSections);
                _appliedRev[e] = r.CurrentRev;
                BufferList(e).RemoveAll(x => x.Rev <= r.CurrentRev);
            }
            else if (r.CurrentRev == applied)
            {
                if (!HpRevUtil.Equal(AuthSectionsOf(e), r.AuthSections)) SnapshotRequested = true;
            }
            // else: CurrentRev < applied → 不覆盖 authHp、不回退 appliedRev

            TerminatePending(r.OpId, null);

            if (r.Reason == HpRejectReason.TargetAlreadyDead)
            {
                _authorityHpDead.Add(e);
                _deathCommitted.Add(e);
                TryReleaseDeath(e);
            }
        }

        /// <summary>收到全量快照 / HpSnapshot（单怪）：按 HpRev 门控 HP + 水位线清理 Pending → TryReleaseDeath。</summary>
        public void ReceiveSnapshot(HpSnapshot s)
        {
            if (s == null) return;
            if (s.Epoch != Epoch) ResetForEpoch(s.Epoch);

            int e = s.EnemyId;
            if (s.HpRev >= AppliedRevOf(e))
            {
                _authHp[e] = HpRevUtil.Copy(s.Sections);
                _appliedRev[e] = s.HpRev;
                if (HpRevUtil.AllZero(s.Sections)) _authorityHpDead.Add(e);
            }

            var list = PendingList(e);
            var victims = new List<HpOpId>();
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.OpId.Seq <= s.Watermark || ContainsSeq(s.TerminatedSeqs, p.OpId.Seq)) victims.Add(p.OpId);
            }
            for (int i = 0; i < victims.Count; i++) TerminatePending(victims[i], null);

            if (s.RosterRevision > 0) NoteRosterRevision(s.RosterRevision);
            TryReleaseDeath(e);
        }

        private static bool ContainsSeq(int[] seqs, int seq)
        {
            if (seqs == null) return false;
            for (int i = 0; i < seqs.Length; i++) if (seqs[i] == seq) return true;
            return false;
        }

        /// <summary>只收到「更大的版本号」（集合数据未应用）→ 仅记 KnownRosterRev，不推 AppliedRosterRev。</summary>
        public void NoteRosterRevision(int rev)
        {
            if (rev > KnownRosterRev) KnownRosterRev = rev;
        }

        /// <summary>完整应用某版本的权威敌人集合 → AppliedRosterRev。</summary>
        public void ApplyRosterRevision(int rev)
        {
            NoteRosterRevision(rev);
            if (rev > AppliedRosterRev) AppliedRosterRev = rev;
        }

        public void ReceiveWinConfirm(WinConfirm wc)
        {
            if (wc != null && wc.Epoch == Epoch) ReceivedWinConfirm = wc;
        }

        /// <summary>WinPrefix 最终门控的客户端条件（v7）：四条缺一不可。</summary>
        public bool CanReleaseWin()
        {
            var wc = ReceivedWinConfirm;
            if (wc == null || wc.Epoch != Epoch) return false;
            if (wc.RequiredRosterRevision <= 0) return false;
            if (AppliedRosterRev < wc.RequiredRosterRevision) return false;

            foreach (var e in _authorityHpDead)
                if (!_deathCompleted.Contains(e)) return false;

            foreach (var kv in _pending)
                if (kv.Value.Count > 0) return false;

            return true;
        }

        /// <summary>
        /// TryReleaseDeath：只做一次安全的条件重评估（不设 deathReleased）。
        /// 条件：authorityHpDead &amp;&amp; pending==0 &amp;&amp; !deathReleased → 置「可放行」标志（等第二层）。
        /// </summary>
        public bool TryReleaseDeath(int enemyId)
        {
            if (_deathReleased.Contains(enemyId)) return false;
            if (!_authorityHpDead.Contains(enemyId)) return false;
            if (PendingCountOf(enemyId) != 0) return false;
            _releaseArmed.Add(enemyId);
            return true;
        }

        /// <summary>
        /// 第二层：CommandEnemyDeath 构造 prefix —— 仅当已 armed 且未 released 时，原子地置
        /// deathReleased=true（一次性），返回 true 允许构造继续。真正 deathReleased 只在这里置位。
        /// </summary>
        public bool TryEnterCommandEnemyDeath(int enemyId)
        {
            if (_deathReleased.Contains(enemyId)) return false;
            if (!_releaseArmed.Contains(enemyId)) return false;
            _releaseArmed.Remove(enemyId);
            _deathReleased.Add(enemyId);
            _deathChainEpoch[enemyId] = Epoch;
            DeathReleasedCount++;
            return true;
        }

        /// <summary>
        /// deathCompleted 的实际完成点（v7 防护）：必须属于对应 (Epoch, EnemyId) 的死亡链，
        /// 且 EnemyPerish / DeathLogic / 必要同步副作用都已执行。不满足 → 不置位。
        /// </summary>
        public bool CompleteDeath(DeathChainContext ctx)
        {
            if (ctx == null) return false;
            if (ctx.Epoch != Epoch) return false;
            if (!_deathReleased.Contains(ctx.EnemyId)) return false;
            int chainEpoch;
            if (!_deathChainEpoch.TryGetValue(ctx.EnemyId, out chainEpoch) || chainEpoch != ctx.Epoch) return false;
            if (!ctx.EnemyPerishDone || !ctx.DeathLogicDone || !ctx.SyncSideEffectsDone) return false;
            if (_deathCompleted.Contains(ctx.EnemyId)) return false;
            _deathCompleted.Add(ctx.EnemyId);
            DeathCompletedCount++;
            return true;
        }
    }
}
