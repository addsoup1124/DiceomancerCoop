# HP Revision 协议设计稿 v3（同步线，r51）— 只设计，不写实现

> 状态：**设计稿 v3 / 待评审**。v1 = r49（`d15d82e`），v2 = r50（`e1fea35`）；本版按 GPT 对 v2 的复审修订：
> ① **Delta 重基语义分类**（不再默认所有 Delta 可重基）；② **原版 TakeDamage 死亡链的延迟触发机制**（不是只在静默写回处禁 CheckDeath）；
> ③ 水位线/重连契约（PeerIncarnation、终结含 HpReject、opLog 淘汰后按水位线禁止重放）；④ NetMsg 35–39 与独立 `HpSnapshot`。
> **r51 未改任何代码、未新增挂点、未改同步行为、未动诊断线与 `sync/enemysync-scaling-fix`。**
> 证据：`docs/RESOLUTION-TRACE-FINDINGS.md` r47 §3（r45 日志时间线实证）、r48（HP 通道口径更正）。

---

## 0. 问题重述（已实证）

- HP 两条路径都在 **Control 通道**（`Sync.Send` → `CoopRuntime.SubmitStateChange`，不进 ActionLog、不占 seq）：
  - `EnemyStateAction`（kind 23）全量快照：`IsValueKind(23)=true` → `ControlOrder` LWW（`(ms, seat)`）。
  - `EnemyHpDeltaBatchAction`（kind 42）增量批：`IsValueKind` 白名单**不含 42** → 连 LWW 都不经过。
  - `EnemyHpSetAction`（kind 39）设值：`IsValueKind(39)=true`，自带 `OrderKey=(ms<<8)|seat`，接收端只认更大的序。
- 实测（r45 @#8）：A 23:00:50.306 发全量 `0,6,4`（A 当时 10/60）；B 23:00:50.321 自己发 Δ3（0,3,4→0,6,4）**同一毫秒**又应用 A 的全量被覆盖回 0,6,4；A 23:00:50.338 才收到 Δ3 变 7/60 → 两端 7/60 vs 10/60。
- 根因：kind 23 与 kind 42 之间**没有共享 revision / 因果序号**；`CmdBusy()` 只看本地命令队列、`CommandSync.ApplyingRemote` 不覆盖 HP 增量路径，两道闸门都无效。
- **v3 新增的关键事实（GPT 复审）**：`DamageEvents` 的 DeltaBatch 是**原版伤害执行完之后**按前后段血差算出来的逐段变化量（`delta = snap.Values[i] - now[i]`，`From`/`To` 仅诊断），不是原始伤害意图；因此旧 Delta 直接套到新权威状态上会改变伤害语义（见 §5）。

---

## 1. 目标 / 非目标

**目标**
1. 任何一端收到全量快照 / HP 增量 / 设值时，都能判定「这份全量是否已包含这条变更」；未包含则不得覆盖。
2. 多玩家并发产生 HP 变化（含 Set 与 Delta 混用、回血、分段归零）时，两端收敛到**同一个最终 HP**。
3. 收敛后的 HP 必须**仍然符合游戏原本的伤害与死亡语义**：旧 Delta 不得被错误重基；客户端不得因乐观 HP=0 提前进入死亡/胜利结算。
4. 保留客户端**即时乐观反馈**（本地先结算），由 `Authoritative State + Pending Local Operations` 两层合成。
5. 保持 Control 通道现有能力：新加入同场玩家的状态补齐、主机转发、自回声过滤、`_pendingHpOps` 暂存回放、`_hpSeen`/`_hpOrder` 语义。
6. 可回退、可版本门控、可测试；不把 `EnemyStateAction` 全量统一进 ActionLog。

**非目标**
- 不把全量快照统一进 ActionLog（只定序 HP、不定序产生 HP 的根操作会引入新语义分叉，r30 已证）。
- 不在 r51 写实现；不改 `ResolutionTrace`；不新增挂点。
- 不在本期实现「主机按原始伤害意图重新结算」（见 §5 的未来工作）。

---

## 2. 术语与状态模型

### 2.1 标识（GPT 复审 §2.1 / §2.2 / §3）
| 标识 | 定义 | 分配者 | 说明 |
|---|---|---|---|
| **EncounterEpoch** | 一场遭遇的版本号（int，run 内单调递增） | **主机** | **不是节点下标**；同一节点重新进入战斗得到新 epoch。旧 epoch 的迟到消息一律拒绝/丢弃。 |
| **EnemyId** | 战斗内敌人唯一编号（现有 `GetEnemyBattleUniqueID`） | 游戏 | 只在同一 epoch 内有意义。 |
| **Revision** | 每只怪在该 epoch 内的 HP 版本号（int，从 1 起单调递增） | **主机** | 键 = `(EncounterEpoch, EnemyId)`；每怪独立；换遭遇靠新 epoch 隔离，**不是清空计数器复用**。 |
| **PeerIncarnation** | 同一 PeerId 每次重连/重启的新实例号（主机在握手时分配或确认；run 内单调递增） | 主机 | 防止「客户端重启后 PeerId 不变、LocalOpSeq 从头」与旧 OpId 冲突。 |
| **OpId** | 一笔客户端 HP 操作的唯一 ID = `(PeerId, PeerIncarnation, EnemyId, Seq)` | 客户端 | `Seq` 按 **(peer, enemy)** 连续递增，**只对实际发出的 HP 操作 +1**，不因其他事件产生空洞。 |
| **PeerWatermark** | 主机对某 `(peer, incarnation, enemyId)` **已终结**（HpCommit 或 HpReject 二者都算）的最大**连续** Seq | 主机 | 用于快照清理 Pending；`Seq ≤ watermark` 的操作一定已被主机终结过。 |

- revision 粒度：**每怪独立**（`hostNextRev[(epoch, enemyId)]`）。不相关的怪互不等待。若将来出现「一个根操作必须原子改多只怪」，再引入遭遇级操作组（本期不做）。
- **OpId 与水位线按怪**：`Seq` 每 (peer, enemy) 独立递增，所以每怪的水位线连续；`HpSnapshot`（单怪）只携带该怪的水位线，**只能清理该怪的 Pending**，不会误清其他敌人。

### 2.2 客户端的两层状态（GPT 复审 §2.2，本版核心）
```
Authoritative State     ← 主机已确认的 HP 状态（authHp[enemyId] 分段绝对值）+ appliedRev[enemyId]
Pending Local Operations ← 本机已执行、主机尚未终结的操作（按本机创建顺序，带 OpId / baseRev / 语义类别）
本地显示值 = Apply(Authoritative State, Pending Operations)
```
- **Authoritative State** 只由主机权威消息更新：`HpCommit`（含主机算好的 `ResultSections[]`）、全量快照 / `HpSnapshot`（含 `HpRev`）、`HpReject`。
- **Pending** 只包含「本机已经本地执行但未终结」的操作；被确认（HpCommit 含其 OpId）、被拒绝（HpReject）、被快照水位线覆盖（`Seq ≤ watermark`）后移除。
- **本地 HP** 永远由 `Apply(authHp, pending)` 合成，而不是「先写本地值、等主机回来再决定是否覆盖」。

### 2.3 主机侧状态
| 表 | 内容 |
|---|---|
| `epoch` | 当前 EncounterEpoch（主机开战时 `++hostEpoch` 分配） |
| `hostNextRev[enemyId]` | 每怪最新 revision（从 0 起，每次提交 +1） |
| `authHp[enemyId]` | 主机权威分段血量（含内部缩放后的值） |
| `opLog` | 近期已终结 `OpId → {rev, resultSections, rejected?}`（有界环，如 512 条）；**淘汰后不重放旧 HpCommit**（见 §4.5） |
| `terminatedWatermark[peer][incarnation][enemyId]` | 该 (peer, enemy) 已终结（Commit 或 Reject）的最大连续 Seq |
| `peerIncarnation[peer]` | 该 peer 当前有效的 incarnation（重连时更新；旧 incarnation 的请求一律拒绝） |
| `commitBuffer[enemyId]` | 仅客户端用：乱序到达的 `HpCommit` 暂存（有界） |

---

## 3. 消息与通道（GPT 复审 §2.3 / §2.4 / §3 / §4）

> 现状：`OnRemoteControl()`（`CoopRuntime.cs` 939）收到 Control 消息后**先把原消息转发给其他玩家，再本地处理**。
> 所以「等待主机确认的客户端 HP 请求」**不能**走普通 Control，否则其他客户端会先收到未定序的原始请求。

| 编号 | 消息 | 方向 | 通道 | 内容 |
|---|---|---|---|---|
| **35** | `ClientHpOp` | 客户端 → **主机**（`SendToHost`） | 可靠有序（LiteNet `ReliableOrdered` / Steam `k_EP2PSendReliable`），**不广播** | `OpId{Peer, Incarnation, EnemyId, Seq}, EncounterEpoch, EnemyId, OpKind(Set / DeltaBatch / DamageIntent?), Sections[], Deltas[]/Values[], BaseRev, Cause` |
| **36** | `HpCommit` | **主机 → 所有**（`Broadcast`） | 可靠有序 | `EncounterEpoch, EnemyId, Rev, OriginOpId, OpKind, ResultSections[]（主机算好的分段绝对值）, BaseRev, Rebased, Cause, FromPeer, Internal(0/1)` |
| **37** | `HpReject` | 主机 → 发起客户端（定向） | 可靠 | `OpId, EncounterEpoch, EnemyId, Reason, CurrentRev, AuthSections[]` |
| **38** | `HpSnapshotRequest` | 客户端 → 主机（定向） | 可靠 | `EncounterEpoch, EnemyId`（单怪缺口恢复） |
| **39** | `HpSnapshot` | 主机 → 请求方（定向） | 可靠 | `EncounterEpoch, EnemyId, Rev, AuthSections[], Watermark（仅该 peer 该怪的连续已终结 Seq）, TerminatedOpIds[]（可选，用于清理不连续/已被拒绝的 Pending）` |
| 现有 23 | `EnemyStateAction`（全量快照） | 主机 → 所有（Control） | 现有 `Sync.Send` | 扩展 `HpEpoch`、每怪 `HpRev[]`、每 peer 每怪 `PeerWatermark`；**只对 HP 字段用 HpRev 门控**；意图/特殊状态沿用原判据（§7） |

- **`NetMsg` 35–39 当前空闲**（`Protocol.cs` 最后已定义 `HeadSeqSync = 34`）；合并实现前需检查其它并行分支是否占用。
- **`HpSnapshot` 独立、不复用 `EnemyStateAction`**：`EnemyStateAction` 仍承担「HP + 意图 + 特殊状态」的常规全量；`HpSnapshot` 只用于 revision 缺口恢复的**单怪**权威 HP。两条路径责任清晰。
- 通道可靠性：`ClientHpOp` 每 peer 走同一条可靠有序连接、主机按接收顺序串行处理 → per-peer 前缀水位线成立（GPT 复审 §3 已核对：`SendToHost` 默认 reliable、LiteNet `ReliableOrdered`、Steam `k_EP2PSendReliable` 固定 channel 0）。
- 现有 `EnemyHpSet`/`EnemyHpDeltaBatch`（kind 39/42）在 revision 模式下**不再直接用于跨端应用**：客户端本地执行后只发 `ClientHpOp`，主机用 `HpCommit` 广播；旧 kind 保留用于回退模式（`DICE_COOP_HPREV=0`）与诊断。

---

## 4. 主机状态机

### 4.1 开战 / 换遭遇
1. 主机开战时 `epoch = ++hostEpoch`，`hostNextRev[enemyId] = 0`，`authHp[enemyId] = 初始分段`，`terminatedWatermark[*][*][*] = 0`，清 `opLog` 中旧 epoch。
2. 广播的首个全量快照带 `HpEpoch = epoch`、每怪 `HpRev = 0`、`PeerWatermark = 0`。
3. 旧 epoch 的 `ClientHpOp` 到达 → `HpReject(StaleEpoch)`；绝不应用到新遭遇。

### 4.2 收到 `ClientHpOp`（核心流程）
```
收到 ClientHpOp(msg)
 1. if msg.EncounterEpoch != epoch:                    → HpReject(StaleEpoch)
 2. if msg.OpId.Peer != sender / incarnation 非当前:    → HpReject(StaleIncarnation)
 3. if msg.OpId.Seq <= terminatedWatermark[peer][inc][enemy]:
        → 已终结过（即使 opLog 已淘汰）：不得重新应用；
          若 opLog 命中 → 重发已存 HpCommit（或 HpReject 结论）；
          否则（已淘汰）→ 回 HpSnapshot（当前权威 HP + 水位线），让客户端清 Pending
 4. if opLog 命中 msg.OpId（同 incarnation）:           → 重发已存的 HpCommit / HpReject（去重，不重复应用）
 5. if msg.BaseRev > hostNextRev[enemyId]:             → HpReject(BadBaseRev)
 6. if enemy 不存在 / 已死 / 段越界:                    → HpReject(TargetGone / BadSection)
 7. 冲突分类（§5）：
      BaseRev == hostNextRev → 校验 From 与权威状态一致（Delta 必须逐段 From == authHp）→ 直接应用
      BaseRev <  hostNextRev → 按 §5 语义分类：
          Set（绝对赋值）           → 可重基：在当前 authHp 上 Set，Rebased=1
          DeltaBatch（已结算差量）   → **不可重基** → HpReject(RebaseUnsafe) + AuthSections（除非转为 DamageIntent，本期不做）
 8. 在 host 当前 authHp 上应用（主机接收顺序 = 权威顺序）
 9. rev = ++hostNextRev[enemyId]
10. ResultSections[] = 主机算好的分段绝对值（含 clamp / 归零 / 破段）
11. opLog[OpId] = {rev, ResultSections, rejected=false}
12. terminatedWatermark[peer][inc][enemy] 推进（连续前缀）
13. Broadcast HpCommit{epoch, enemyId, rev, OriginOpId, OpKind, ResultSections[], Rebased, ...}
    （若 Reject：SendTo 发起者 HpReject{OpId, Reason, CurrentRev, AuthSections}，并同样推进 terminatedWatermark 与 opLog）
```

### 4.3 主机自己的操作
- 主机本地伤害/设值：本地游戏已应用 → 直接走同一「提交」路径（`OpId=(hostPeer, inc, enemy, ++seq)`，无需请求/确认），`rev = ++hostNextRev`，`ResultSections` = 主机当前值，广播 `HpCommit`（`FromPeer=host`，客户端不产生 Pending）。
- 主机本地操作的 `OpKind` 也按 §5 分类（主机自己的 Delta 是原生结算，无重基问题）。

### 4.4 主机内部写入（GPT 复审 §2.3 C）
- **所有会改变 HP 的主机内部写入**都必须纳入 revision：`ApplyScalePayload`（难度包）、`ScaleSections`/`FillSections`（`ScaleNewEnemiesCore`、`RescaleOnRosterChange`）、开战初始化、任何 `SuppressHpEvents` 包住的写血段。
- 统一入口 `HostInternalHpUpdate(enemyId, newSections, reason)`：写 authHp → `rev = ++hostNextRev[enemyId]` → 广播 `HpCommit{OriginOpId=0, OpKind=Internal, ResultSections=newSections, Cause=reason}`。
- 若内部缩放跨越整个遭遇（人数变化重算全怪）：同 epoch 内**逐怪 bump rev**（不换 epoch，避免客户端 Pending 失效）。
- **快照一致性边界**：`Snapshot()` 读 HP 与 `HpRev` 同一一致性点——读前/读后各取一次 `hostNextRev`，变化则重读；只在 `CmdBusy()==false` 且无在途 `ClientHpOp` 处理中时生成（`CmdBusy()`/`ApplyingRemote` 从「正确性依赖」降级为「减少重读」）。

### 4.5 opLog 淘汰与重放（GPT 复审 §3）
- `opLog` 有界（如 512 条环）。淘汰后：
  - 若 `msg.OpId.Seq <= terminatedWatermark`（同 incarnation）→ **不得重新应用**；因原始 `HpCommit` 已不在，回 **`HpSnapshot`**（当前权威 HP + 该怪水位线）让客户端清 Pending 并校准。
  - 若 `msg.OpId.Seq > terminatedWatermark`（说明该 Seq 从未被终结，是迟到/重发的新请求）→ 按正常流程验证并处理（或按 baseRev 规则拒绝）。
- `terminatedWatermark` 与 `opLog` 独立：watermark 只记连续前缀，保证「已终结的绝不重复应用」。

### 4.6 重连 / PeerIncarnation（GPT 复审 §3）
- 客户端重连/重启时向主机申请/确认新的 `PeerIncarnation`（握手字段）；主机更新 `peerIncarnation[peer]`，并清空/隔离该 peer 旧 incarnation 的水位线与 opLog 匹配（按 OpId 含 incarnation 自然隔离）。
- 旧 incarnation 的迟到 `ClientHpOp` → `HpReject(StaleIncarnation)`；客户端以新 incarnation 重新发送当前 Pending（新 OpId），主机按新请求处理。
- 同一会话内 `Seq` 持续递增（按 (peer, enemy)），不因重连清零；跨 incarnation 允许从头开始，因为 OpId 含 incarnation。

---

## 5. 操作语义分类与 baseRev 冲突规则（GPT 复审 §1，本版核心修订）

### 5.1 事实：当前 DeltaBatch 是「已结算的逐段差量」，不是可重放的意图
- `DamageEvents.Postfix`：原版 `TakeDamage` 执行完毕后，`delta = snap.Values[i] - now[i]`（每段前后差），发送 `EnemyHpDeltaBatchAction{Sections, Deltas, From, To}`。
- `EnemySync.ApplyHpDeltaBatchArray`：对每段 `after = before - delta` 再逐段 `Clamp(0, cap)`；**`From`/`To` 不参与计算**，也不会按新状态重新分配跨段伤害。
- 反例（GPT 复审）：基准 `[1,5]`，B 受 3 点伤害 → 结算后 `[0,3]`，Delta=`[−1,−2]`；主机先有他人操作把第一段打到 0 → 当前 `[0,5]`。直接重基旧 Delta：`[0−1→0, 5−2=3] = [0,3]`；但若对当前状态重新结算 3 点伤害应为 `[0,2]`。**数值收敛 ≠ 语义正确**。

### 5.2 分类表
| `OpKind` | 语义 | `BaseRev == hostNextRev` | `BaseRev < hostNextRev`（存在先行提交） |
|---|---|---|---|
| **Set**（绝对值赋值） | 「把某段/总血设为 X」，幂等、与基准无关 | 应用（主机 clamp 到上限；可顺带校验当前值） | **可重基**：在当前 authHp 上 Set，`Rebased=1`，`ResultSections` 定稿 |
| **DeltaBatch**（当前 kind 42：已结算的逐段差量） | 「这些段各扣多少」，隐含了基准时刻的分段布局 | 应用前**校验** `From[i] == authHp[段]`（与基准一致）；不一致视为陈旧 → `HpReject(RebaseUnsafe)` | **不可重基** → `HpReject(RebaseUnsafe)` + `AuthSections`；客户端移除 Pending、回滚到权威状态并重算显示 |
| **DamageIntent**（未来工作：原始意图，如「对怪 X 造成 N 点伤害，类型/来源/是否命中」） | 可由主机在**当前**权威状态上重新结算（含分段/破防/溢出） | 主机直接结算 | 主机在当前状态上重新结算（真正的语义重基）——本期**不实现**，仅保留扩展位 |
| **Internal**（主机内部缩放/初始化） | 主机权威写入 | 主机直接 bump rev + HpCommit | 不适用（主机自身） |

- **规则**：`BaseRev` 必须真正参与验证：`BaseRev > hostNextRev` → `HpReject(BadBaseRev)`；`BaseRev == hostNextRev` 但 `From` 与权威段值不符 → `HpReject(StaleBase)`；`BaseRev < hostNextRev` 的 `DeltaBatch` → `HpReject(RebaseUnsafe)`。
- **客户端收到 `HpReject(RebaseUnsafe)`**：移除该 Pending，`authHp = reject.AuthSections`、`appliedRev = reject.CurrentRev`，重放剩余 Pending（§6），静默写回。**不重发**旧 Delta（旧差量已无意义）；若玩家仍要造成该伤害，由游戏后续重新发起（重新结算会产生新的 Delta 与新 baseRev）。
- 说明：为什么不让主机直接重算旧 Delta——因为 DeltaBatch 丢失了「跨段如何分配、是否命中、破防顺序」等原始信息，且 `TakeDamage` 内部会触发 `TriggerManager`、`CharacterLoseLife` 等副作用；重算需要完整意图与确定性条件（随机/骰子），属后续 `DamageIntent` 工作。

---

## 6. 客户端状态机（Pending 层 + 重放 + 死亡延迟，GPT 复审 §2）

### 6.1 本地执行一个 HP 操作（乐观）
1. 本地游戏原生执行该操作（伤害/设值/回血）——**即时反馈不变**（但死亡/胜利结算被延迟，见 §6.5）。
2. 生成 `OpId=(本机Peer, 本机Incarnation, enemyId, ++localOpSeq[enemyId])`，记 `baseRev = appliedRev[enemyId]`，按 §5.2 标 `OpKind`。
3. 加入 `pending[enemyId]`（按本机顺序）。
4. **`appliedRev` 不前进**；`authHp` 不变。
5. 发送 `ClientHpOp{OpId, epoch, enemyId, OpKind, payload, baseRev}` 给主机（`SendToHost`，可靠有序）；超时未终结可重发**同一 OpId**（主机去重/水位线判定）。

### 6.2 收到 `HpCommit`（来自主机）
```
收到 HpCommit(c)
 1. if c.epoch != 当前 epoch: 丢弃（旧遭遇）
 2. if c.Rev <= appliedRev[enemyId]: 重复/旧 → 若 OriginOpId 是自己则确保 Pending 已移除；否则忽略
 3. if c.Rev > appliedRev[enemyId] + 1: 进 commitBuffer（有界，如 16 条/怪）→ 等缺口；超限/超时 → HpSnapshotRequest（§9）
 4. c.Rev == appliedRev + 1:
      a. authHp[enemyId] = c.ResultSections[]          ← 直接采用主机算好的绝对值
      b. appliedRev[enemyId] = c.Rev
      c. 若 c.OriginOpId == 本机某 Pending：从 pending 移除它（自己的确认）
      d. 重放 pending[enemyId]（按本机顺序）到 authHp 上，得 localView
      e. 若 localView != 当前游戏段值 → **静默写回**（§6.4）；否则不写
      f. 若 authHp 全段为 0 且 c 为权威 → 触发本地死亡链（§6.5，只一次）；否则保持延迟
      g. 从 commitBuffer 取连续下一条继续（循环 4）
```

**GPT 例子走查（Set 7 与 Δ3 并发）**：初值 10、`appliedRev=5`。
1. B 本地设值 7（原生执行）；`pending=[Set 7 (baseRev=5)]`；`authHp=10`，`appliedRev=5`；本地显示 = Apply(10, Set7)=7。
2. 主机收到他人 Δ3 → `rev=6`，`ResultSections=7`（10−3），广播 `HpCommit(rev6)`。
3. B 收 `rev6`：`authHp=7`、`appliedRev=6`；重放 `pending`：Apply(7, Set7)=**7**；本地显示 7（不是 4）。
4. 主机处理 B 的 `ClientHpOp(Set7, baseRev=5)`：`BaseRev<hostNextRev(6)` → 重基：在 auth=7 上 Set 7 → `rev=7`，`ResultSections=7`，广播。
5. B 收 `rev7`：`authHp=7`、`appliedRev=7`；`OriginOpId` 是自己的 → 移除 Pending；重放空 → 本地显示 7。
6. 主机 7、B 7 —— 收敛。

**Delta 重基被拒例子**：B 本地伤害（基准 `[1,5]`→`[0,3]`，Delta `[−1,−2]`，baseRev=5）；主机先有他人操作到 `[0,5]`（rev6）。主机收 B 的 Delta：`BaseRev<6` 且 `OpKind=DeltaBatch` → `HpReject(RebaseUnsafe, AuthSections=[0,5], CurrentRev=6)`。B 移除 Pending → 本地显示回到 `[0,5]`（静默写回）；**不会**得到 `[0,3]`。若玩家继续攻击，新的 `TakeDamage` 会重新结算（新 Delta、新 baseRev=6）。

### 6.3 收到 `HpReject`
1. 移除对应 Pending。
2. `authHp = reject.AuthSections`、`appliedRev = reject.CurrentRev`（若更大）。
3. 重放剩余 Pending，静默写回差异。
4. 若该怪的乐观 HP 曾为 0 且死亡被延迟（§6.5）→ 清除「待确认归零」标记，不触发死亡。

### 6.4 静默写回（不重复副作用）
- 重放/重算只改**分段数值**：`SuppressHpEvents(true)` + `_applying=true` + 直接 `SetSectionValue`，**不触发** `OnNumberWritten` 广播、不调 `CheckDeath`、不播受击/死亡 VFX、不产生 `hp_event_*` 业务事件。
- 仅当 `localView != 当前段值` 时才写；相同不写。
- `SyncSectionFlags`/`RefreshHealthBar` 可调用（纯 UI 状态，不触发死亡链）。

### 6.5 死亡 / 胜利结算：只认主机确认的 HP（GPT 复审 §2，本版核心新增）

**事实：原版死亡链不止在 `TakeDamage` 里触发。**
- `Character.TakeDamage` → `TakeDamageWithoutDefence` → `LoseLife` → `CharacterEnemy.SetHealthPoint` → `HealthSectionSubNumber` → `BreakEnemyCurrentHealthBar` → `CheckDeath()`（当 `CurrentHealthBarIndex >= sections.Count`）。
- `CharacterEnemy.CheckDeath()`：`if (!isDead && GetHealthPoint() <= 0) new CommandEnemyDeath(this);`
- `CommandEnemyDeath` 构造：`PlayLoseLifeAnimation()` → `EnemyDieStart()`（async：`EnemyPerish` → `DeathLogic()`（设 `isDead=true`）→ `RemoveAllAbilities` → 1s → `Destroy`）。
- **`Character` 构造函数里 `GameManager.Instance.LogicTickEvent += CheckDeath`**；`GameManager.LogicTick()`（`SubCommandFinished`/`AllCommandAndSubCommandCleaned` 等会调）会**周期性**对所有敌人调 `CheckDeath`。
- 插件 `EnemySync.CheckDeathIfDead(enemy)` 在远端 HP 应用后也会主动调 `CheckDeath()`（`ApplyHpDeltaBatchArray` 末尾、`ApplyHpSet` 末尾）。
- 之后 `BattleManager.CheckWinOrLose()` → `CommandBattleOver(true)` → `BattleManager.Win()`（插件 `BattleAbort.WinPrefix` 有拦截）。

**所以：客户端在本地执行原版 `TakeDamage` 时，`CheckDeath` 可能在发送 `ClientHpOp` 之前就已经跑了**——只在 `RecomputeLocalView`/`ApplyHpCommit` 的静默写回处「不调 CheckDeath」远远不够。必须**在死亡触发点做门控**。

**v3 规则（死亡延迟机制）**
1. **客户端可以即时显示乐观 HP 变化**（包括乐观归零的段值/血条）。
2. **客户端预测归零时，不允许提前进入最终死亡/胜利结算链**：在 `CharacterEnemy.CheckDeath()` 上做门控（Harmony prefix 或等价拦截）：当「本机对该怪存在未终结的 Pending 且 `authHp` 尚未全段为 0」时，`CheckDeath` 直接返回（不 `new CommandEnemyDeath`）。
   - 覆盖所有触发源：`TakeDamage` 内部、`GameManager.LogicTickEvent` 周期、插件 `CheckDeathIfDead`、`SetHealthPoint` 路径——统一在 `CheckDeath` 这一处门控。
   - 同时门控 `CommandEnemyDeath` 构造（双保险）：仅当该怪「主机确认死亡」（见 3）时放行。
3. **死亡判定依据 = 主机确认的 HP 状态**：维护 `authorityDead[enemyId]`（由 `HpCommit` 的 `ResultSections` 全段为 0 或权威全量快照/`HpSnapshot` 确认全段 0 置位；由后续权威恢复 >0 或新 epoch 清除）。
   - 客户端收到 `HpCommit` 且 `ResultSections` 全段为 0 → 置 `authorityDead[enemyId]=true` → 允许 `CheckDeath` → 本地走一次原版死亡链（`CommandEnemyDeath` → `EnemyDieStart` → `DeathLogic` → `EnemyPerish` → …）→ 之后 `BattleManager.CheckWinOrLose()` 若判胜则 `Win()`。
   - 主机侧：主机本地 `TakeDamage` 即时走原版链（它是权威）；主机提交 `HpCommit` 后客户端各自执行本地死亡链。
4. **各端执行本地死亡链，但由同一份权威结果驱动、且只执行一次**：不改成「只有主机调用 CheckDeath」（现有设计需要各端维护自己的游戏实例；现有远端 HP 应用也调本地 `CheckDeathIfDead`，改成只主机执行会让客户端敌人对象/战斗结束/后续表现脱节，需另行证明）。用 `authorityDead` + 现有 `isDead` + `CommandEnemyDeath` 门控保证**每怪每 epoch 只触发一次**。
5. **乐观归零被否决（HpReject / 后续权威 >0）**：`authorityDead` 保持 false、`CheckDeath` 一直被门控 → 死亡从未发生；`RecomputeLocalView` 静默写回恢复 HP，清除「乐观归零」状态。
6. **胜利/战斗结束**：`BattleManager.CheckWinOrLose()` 判胜前应要求「所有敌人已 `authorityDead`（或权威确认已清场）」；否则客户端可能因本地乐观把怪打到 0 而提前 `Win()`。→ 在 `CheckWinOrLose`（或 `CommandBattleOver(true)` 构造）门控：仅当权威确认全部敌人死亡/胜利条件成立时放行（`BattleAbort.WinPrefix` 已有拦截点可复用）。
7. **表现层**：客户端乐观归零可播受击/破段 VFX（不触发死亡），死亡动画/`EnemyDieStart`/`CommandEnemyDeath`/`Win` 等只在权威确认后执行。
8. **实现期需核对**：`CharacterEnemy.SetHealthPoint`/`BreakEnemyCurrentHealthBar` 内直接调 `CheckDeath()`（我们门控的是 `CheckDeath` 本身，所以覆盖）；`EnemyPerish`/`DeathLogic` 的副作用（`EnemyManager.EnemyPerish`、`CampaignManager` 计数）只在权威确认后跑一次；`_pendingHpOps` 暂存回放后的 `CheckDeathIfDead` 同样要服从 `authorityDead`。

### 6.6 收到全量快照（`EnemyStateAction` 或 `HpSnapshot`）
1. 若 `snap.HpEpoch != 当前 epoch` → 换遭遇：清空该 epoch 全部 `pending`、`commitBuffer`、`appliedRev`、`authorityDead`，以快照建立 `authHp`/`appliedRev`（`HpRev`）；若快照显示某怪全段 0 → `authorityDead=true`（允许本地死亡链一次）。
2. 同 epoch：对每只怪
   - 若 `snap.HpRev[e] < appliedRev[e]` → **跳过该怪的 HP 部分**（本机已有更新增量），但**意图/特殊状态仍按原判据应用**（§7）。
   - 否则 `authHp[e] = snap 段值`、`appliedRev[e] = snap.HpRev[e]`；丢弃 `commitBuffer` 中 `≤ HpRev` 的项；若全段 0 → `authorityDead[e]=true`（触发一次死亡链）。
3. **Pending 是否已被快照包含**：用快照的 `PeerWatermark[peer][enemy]`：对本机 peer，移除该怪所有 `Seq <= watermark` 的 Pending；其余 Pending 保留，重放到 `authHp` 上，静默写回差异。
4. `HpSnapshot`（单怪）：只按该怪的 `Watermark`/`TerminatedOpIds` 清理该怪 Pending，**不影响其他敌人**。

### 6.7 缺口与恢复（有限等待）
- `commitBuffer` 上限（如每怪 16 条 / 全局 64 条）或缺口年龄上限（如 1.0s）→ 发 `HpSnapshotRequest`，期间该怪**冻结预测**（保留当前显示，不再重放新 commit，直到快照/缺口补齐）；不能无限等待。
- 快照到达后按 §6.6 重建；若仍不一致 → 走现有重同步/`Resync` 路径（不新增协议不变量）。

---

## 7. 全量快照：HpRev 只门控 HP（GPT 复审 §2.3 B）

- 现有 `EnemyStateAction.Text` 每怪 = `编号:段值/上限|意图签名|状态签名`。**不能**因为 `HpRev < appliedRev` 就跳过整只怪——那会丢掉本来更新的意图/特殊状态。
- 规则：
  - **HP 部分**（段值/上限）用 `HpRev` 门控：`snap.HpRev[e] < appliedRev[e]` → 不覆盖 HP；`>=` → 覆盖 HP 并推进 `appliedRev`。
  - **意图签名 / 状态签名**：沿用现有判据（`ApplyIntents` / `StatesOnly` 增量 / LWW），**不受 HpRev 影响**。
- 快照新增字段（实现时）：`HpEpoch`（int）、`HpRev[]`（与 `Count` 同长）、`PeerWatermark[peer][enemy]`（每 peer 每怪的连续已终结 Seq）。
- `HpSnapshot`（新消息 39）：单怪 `{epoch, enemyId, rev, authSections[], watermark, terminatedOpIds[]}`；只门控该怪 HP、只清理该怪 Pending。

---

## 8. 协议版本与开关（GPT 复审 §2.4）

- **`CoopSession.ContentVersion`：7 → 8**。理由：不是单纯加字段，而是**改变语义**——旧端认为 kind 42 可直接应用，新端只认主机 `HpCommit`；新旧端对同一条消息处理不同。第一阶段要求**双方协议版本一致**（握手拒绝旧端）。
- **`DICE_COOP_HPREV`**：保留为**会话级模式**，由**主机决定**并在握手（`SessionInfo`/`HelloAck` 新增 `HpRevMode`）下发；所有客户端服从同一模式。**禁止** A 开、B 关仍正常联机。`0` = 全部回退到现有 Control 行为（kind 39/42 直接应用）。
- 回退模式下 revision 字段可缺省/忽略；新协议启用时字段必填（缺省视为非法/拒绝）。

---

## 9. 与现有代码的映射（实现期参考，r51 不改）

| 现有位置 | 变更（实现期） |
|---|---|
| `Protocol.cs` `NetMsg`（到 34） | 新增 35 `ClientHpOp`、36 `HpCommit`、37 `HpReject`、38 `HpSnapshotRequest`、39 `HpSnapshot` |
| `GameAdapterBridge.cs` `EnemyStateAction` / `EnemyHpDeltaBatchAction` / `EnemyHpSetAction` | 新增字段 `HpEpoch`/`HpRev[]`/`PeerWatermark`；`EnemyHpDeltaBatchAction` 增 `OpId`/`Rev`/`BaseRev`（回退模式忽略） |
| `CoopRuntime.cs` | 新增 `SubmitHpOp`（→ `SendToHost(ClientHpOp)`）、`OnClientHpOp`（仅主机）、`BroadcastHpCommit`、`OnHpCommit`、`OnHpReject`、`OnHpSnapshotRequest`/`OnHpSnapshot`；**不**把 `ClientHpOp` 放进 `OnRemoteControl` 的转发路径 |
| `EnemySync.cs` | 新增 `authHp`/`pending`/`appliedRev`/`commitBuffer`/`terminatedWatermark`/`authorityDead`/`peerIncarnation` 表；`ApplyHpSet/ApplyHpDeltaBatchArray` 在 revision 模式下改为「生成 Pending + 发 ClientHpOp」；新增 `ApplyHpCommit`、`RecomputeLocalView`（静默写回）、`HostInternalHpUpdate`（缩放/初始化纳入 rev） |
| `DamageEvents.cs` | 客户端：不再直接 `Sync.Send(EnemyHpDeltaBatchAction)`；改为 `SubmitHpOp(DeltaBatch)`（主机本地仍直接提交）；Delta 的 `From`/`To` 在 `BaseRev == hostNextRev` 时用于校验 |
| `EnemySync.CheckDeathIfDead` | 改为受 `authorityDead` 门控：客户端只在权威确认死亡时调用 `CheckDeath()` |
| `CharacterEnemy.CheckDeath` / `CommandEnemyDeath` ctor / `BattleManager.CheckWinOrLose` | 客户端在「有未终结 Pending 且 `authorityDead` 为 false」时门控 `CheckDeath`/`CommandEnemyDeath`/`CheckWinOrLose`（Harmony prefix；现有 `BattleAbort.WinPrefix` 可复用） |
| `EnemySync.Snapshot` / `Tick` | 读 HP 与 `HpRev` 同边界；快照带 `HpEpoch`/`HpRev[]`/`PeerWatermark` |
| `Sync.cs` | `SendOrdered` 仍为死代码；不新增对它的依赖 |
| `CoopRuntime.IsValueKind` | 新增 `HpCommit` 不走 ControlOrder LWW（独立消息）；若快照仍走 Control 则 23 保持 LWW 但 HP 字段另受 HpRev 门控 |

---

## 10. 已冻结的决策（按 GPT r49/r50 复审）

| # | 项 | 决策 |
|---|---|---|
| 1 | Revision 粒度 | **每怪独立**，键 `(EncounterEpoch, EnemyId)`；EncounterEpoch 主机分配，不是节点下标 |
| 2 | 乐观值 | `Authoritative State + Pending Local Operations` 两层；收到权威操作先更新 auth、再重放 Pending；**禁止**把权威操作直接叠加到乐观值上 |
| 3 | 请求/提交通道 | `ClientHpOp` 主机定向请求（不广播）→ 主机验证/定序/应用 → 广播 `HpCommit`（带 `ResultSections[]`）；`HpReject`/`HpSnapshotRequest`/`HpSnapshot` 独立消息 |
| 4 | OpId | `(PeerId, PeerIncarnation, EnemyId, Seq)`；主机 `opLog` 去重 + `terminatedWatermark` 防重放；淘汰后回 `HpSnapshot` |
| 5 | ContentVersion | **7 → 8**；第一阶段要求双方协议一致；`DICE_COOP_HPREV` 为主机决定的会话级模式 |
| 6 | 快照 | `EnemyStateAction` 带 `HpEpoch`、每怪 `HpRev[]`、`PeerWatermark`；**HpRev 只门控 HP**；`HpSnapshot` 独立用于单怪缺口恢复（只清该怪 Pending） |
| 7 | 内部写入 | 缩放/初始化等所有改 HP 的主机内部写入纳入 revision（`HostInternalHpUpdate` → `HpCommit{Internal}`），HP 与 rev 同边界读 |
| 8 | 缺口 | 有限缓冲；超限/超时请求 `HpSnapshotRequest`；不能无限等待 |
| 9 | **Delta 重基**（r51） | **不默认接受**：`Set` 可重基；`DeltaBatch`（已结算差量）在 `BaseRev < hostNextRev` 时 **`HpReject(RebaseUnsafe)`**；只有未来的 `DamageIntent` 才可在主机当前状态重算 |
| 10 | **死亡/胜利**（r51） | 客户端乐观 HP 可即时显示，但 `CheckDeath`/`CommandEnemyDeath`/`CheckWinOrLose` 在「有未终结 Pending 且 `authorityDead=false`」时门控；权威 `HpCommit` 全段 0 后各端各执行一次本地死亡链；不改成「只有主机 CheckDeath」 |
| 11 | **水位线/重连**（r51） | `Seq` 按 (peer, enemy) 连续、只对实际发出 HP 操作递增；`terminatedWatermark` 含 HpCommit 与 HpReject；`PeerIncarnation` 防重连 OpId 冲突；opLog 淘汰后按 watermark 禁止重放、回 `HpSnapshot` |

## 11. 仍待评审/实现前必须回答的问题

1. **`DamageIntent` 是否要做**：本期用 `HpReject(RebaseUnsafe)` 回退旧 Delta；未来若要「主机重算」，需定义意图字段（攻击者/目标/伤害量/类型/命中/随机种子/骰子）与主机重放是否允许触发 `TriggerManager` 等副作用。
2. **`CheckDeath` 门控的实现方式**：Harmony prefix 在 `CharacterEnemy.CheckDeath` 上（`protected override`，需按类型/方法名匹配）还是 `CommandEnemyDeath` 构造前缀？两者都做双保险；需确认 `CharacterEnemy` 是否被其它子类重写 `CheckDeath`（如 `EnemySkeleton` 有 override 且调 base）。
3. **`BattleManager.CheckWinOrLose` 门控**：是否要等所有敌人 `authorityDead`；与 `BattleAbort.WinPrefix` 的关系；`CommandEnemyDeath` 是 async（`EnemyDieStart` 延迟 1s 销毁），`CheckWinOrLose` 在 `EnemyPerish` 后是否已能看到怪消失。
4. **`HpReject(RebaseUnsafe)` 后本地游戏状态**：B 本地 `TakeDamage` 已结算、怪可能已被乐观打到 0 但死亡被延迟；reject 后静默写回 `[0,5]`，此时 B 本地的 `Damage` 结果/动画已经播过——是否需要撤销表现或接受一次显示回跳。
5. **`PeerIncarnation` 的分配/持久化**：主机分配（`SessionInfo`）还是客户端随机；重连同一进程是否复用；`opLog`/watermark 是否按 incarnation 隔离存储。
6. **`PeerWatermark` 的数据量**：每 peer 每怪一个 int；全量快照里 N peer × M 怪的矩阵是否过大（可只带本机 peer 的 + 每怪汇总）。
7. **主机 `authHp` 与游戏对象**：主机本地 `TakeDamage` 直接改游戏对象；`authHp` 是镜像还是实时读？内部缩放 `HostInternalHpUpdate` 与游戏写血的一致性边界。
8. **回退开关与 ContentVersion 8**：`DICE_COOP_HPREV=0` 是否仍要求 ContentVersion 8（建议是，握手版本与模式分离）。

## 12. 测试计划（实现期）

**Core 层单测（无 Unity）**
- revision 比较/缓冲：乱序 `HpCommit` 按 `Rev` 重排；缺口上限触发 snapshot 请求。
- Pending 层状态机：本地 Set + 他人 Delta 并发（GPT 例子 10→7、Δ3→7、最终 7/7）；本地 Delta + 他人 Set；连续两次相同 Δ3（OpId 区分）；重发同一 OpId（去重）；拒绝后 Pending 回滚。
- **Delta 重基分类**：`BaseRev < hostNextRev` 的 `DeltaBatch` → `HpReject(RebaseUnsafe)`，客户端回滚到 `[0,5]`；`BaseRev == hostNextRev` 但 `From` 不符 → `HpReject(StaleBase)`；`Set` 可重基。
- **死亡门控**：乐观归零不触发 `CheckDeath`/`CommandEnemyDeath`/`Win`；权威 `HpCommit` 全段 0 后恰好触发一次；被 reject 恢复后不触发；`LogicTickEvent` 周期 `CheckDeath` 也被门控。
- `PeerWatermark`：`Seq` 连续（无空洞）；`HpReject` 也推进水位线；`HpSnapshot` 只清该怪 Pending；opLog 淘汰后 `Seq <= watermark` 不重放、回 `HpSnapshot`。
- `EncounterEpoch` / `PeerIncarnation`：旧 epoch / 旧 incarnation 请求被拒；换 epoch 清 pending 与 `authorityDead`。
- 内部缩放 bump rev：`HostInternalHpUpdate` 后 `HpRev` 递增、`HpCommit{Internal}` 可被客户端应用。

**双开实机（独立同步分支 `sync/hp-revision`，不混诊断线）**
1. 复现 r45 @#8 场景（全量快照与在途 Δ 批交错）→ 验证不再出现 7/60 vs 10/60。
2. 双人同时出牌（Set 与 Delta 交错）、回血、分段归零、死亡边界（乐观归零被 reject 后回血、权威归零后只死一次）。
3. 网络抖动/重发/重连：OpId 去重、缺口快照请求、PeerIncarnation。
4. 完整对局回归：`状态不一致=0/分叉=0`、`unscoped_shared_write=0`、UniTask/choose-session 不回归。
5. 回退开关：`DICE_COOP_HPREV=0` 两端回旧行为仍可联机；一端开一端关 → 握手拒绝。

## 13. 下一步

1. 评审本 v3：先回答 §11 的 1–4（`DamageIntent` 范围、`CheckDeath` 门控点、`CheckWinOrLose` 门控、reject 后表现回跳）。
2. 评审通过后新开独立同步分支 `sync/hp-revision`（从 main 切出，不混诊断线）做最小实现：`EncounterEpoch` + 每怪 `hostNextRev` + `ClientHpOp`/`HpCommit`/`HpReject` + Pending 层 + Delta 重基分类 + 死亡门控 + 快照字段 + `HostInternalHpUpdate` + `ContentVersion 8`。
3. 先跑 Core 单测（§12），再双开验证 r45 @#8 场景与死亡边界。
4. 诊断线保持不动；`ResolutionTrace` 最多在既有 `hp_event_*` 行加 `rev=`（不新增挂点）。

---
*v3 只做设计：r51 未改任何代码、未新增挂点（173）、未改同步行为、未改 UniTask 模型；zip 仍为 r31。*
