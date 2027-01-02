# HP Revision 协议设计稿 v2（同步线，r50）— 只设计，不写实现

> 状态：**设计稿 v2 / 待评审**。r49 的 v1 见 git 历史（提交 `d15d82e`）；本版按 GPT 对 r49 的复审补全：
> EncounterEpoch、客户端 Pending 层与 OpId、独立请求/提交通道、baseRev 冲突规则、快照水位线与 HpRev 只管 HP、
> 主机内部缩放纳入 revision、ContentVersion 8。**r50 未改任何代码、未新增挂点、未改同步行为。**
> 证据：`docs/RESOLUTION-TRACE-FINDINGS.md` r47 §3（r45 日志时间线实证）、r48（HP 通道口径更正）。

---

## 0. 问题重述（已实证）

- HP 两条路径都在 **Control 通道**（`Sync.Send` → `CoopRuntime.SubmitStateChange`，不进 ActionLog、不占 seq）：
  - `EnemyStateAction`（kind 23）全量快照：`IsValueKind(23)=true` → `ControlOrder` LWW（`(ms, seat)`）。
  - `EnemyHpDeltaBatchAction`（kind 42）增量批：`IsValueKind` 白名单**不含 42** → 连 LWW 都不经过。
  - `EnemyHpSetAction`（kind 39）设值：`IsValueKind(39)=true`，自带 `OrderKey=(ms<<8)|seat`，接收端只认更大的序。
- 实测（r45 @#8）：A 23:00:50.306 发全量 `0,6,4`（A 当时 10/60）；B 23:00:50.321 自己发 Δ3（0,3,4→0,6,4）**同一毫秒**又应用 A 的全量被覆盖回 0,6,4；A 23:00:50.338 才收到 Δ3 变 7/60 → 两端 7/60 vs 10/60。
- 根因：kind 23 与 kind 42 之间**没有共享 revision / 因果序号**；`CmdBusy()` 只看本地命令队列、`CommandSync.ApplyingRemote` 不覆盖 HP 增量路径，两道闸门都无效。

---

## 1. 目标 / 非目标

**目标**
1. 任何一端收到全量快照 / HP 增量 / 设值时，都能判定「这份全量是否已包含这条变更」；未包含则不得覆盖。
2. 多玩家并发产生 HP 变化（含 Set 与 Delta 混用、回血、分段归零）时，两端收敛到**同一个最终 HP**，不靠等待窗口。
3. 保留客户端**即时乐观反馈**（本地先结算），且乐观值与权威值可正确合并（见 §6 Pending 层）。
4. 保持 Control 通道现有能力：新加入同场玩家的状态补齐、主机转发、自回声过滤、`_pendingHpOps` 暂存回放、`_hpSeen`/`_hpOrder` 语义。
5. 可回退、可版本门控、可测试；不把 `EnemyStateAction` 全量统一进 ActionLog。

**非目标**
- 不把全量快照统一进 ActionLog（只定序 HP、不定序产生 HP 的根操作会引入新语义分叉，r30 已证）。
- 不在 r50 写实现；不改 `ResolutionTrace`；不新增挂点。

---

## 2. 术语与状态模型

### 2.1 三个标识（GPT 复审 §2.1 / §2.2）
| 标识 | 定义 | 分配者 | 说明 |
|---|---|---|---|
| **EncounterEpoch** | 一场遭遇的版本号（int，单调递增，run 内唯一） | **主机** | **不是节点下标**；同一节点重新进入战斗会得到新 epoch。旧 epoch 的迟到消息一律丢弃。 |
| **EnemyId** | 战斗内敌人唯一编号（现有 `GetEnemyBattleUniqueID`） | 游戏 | 只在同一 epoch 内有意义。 |
| **Revision** | 每只怪在该 epoch 内的 HP 版本号（int，从 1 起单调递增） | **主机** | 键 = `(EncounterEpoch, EnemyId)`。revision 只在同一 epoch 内单调；换遭遇靠新 epoch 隔离，**不是清空计数器复用**。 |
| **OpId** | 一笔客户端操作的唯一 ID = `(PeerId, LocalOpSeq)` | **客户端**（本机单调递增 seq） | 主机据此去重（重发/重复请求）、客户端据此识别自己的 Pending 是否已被确认。 |

- revision 粒度：**每怪独立**（`hostNextRev[(epoch, enemyId)]`）。不相关的怪互不等待。若将来出现「一个根操作必须原子改多只怪」，再引入遭遇级操作组（本期不做）。

### 2.2 客户端的两层状态（GPT 复审 §2.2，本版核心）
```
Authoritative State   ← 主机已确认的 HP 状态（authHp[enemyId]，分段绝对值）+ appliedRev[enemyId]
Pending Local Operations ← 本机已执行、主机尚未确认的操作（按本机创建顺序，带 OpId / baseRev）
本地显示值 = Apply(Authoritative State, Pending Operations)
```
- **Authoritative State** 只由主机权威消息更新：`HpCommit`（含主机算好的分段结果 `ResultSections[]`）、全量快照（含 `HpRev[]`）、`HpReject`。
- **Pending** 只包含「本机已经本地执行但未确认」的操作；被确认/拒绝/被快照水位线覆盖后移除。
- **本地 HP** 永远由 `Apply(authHp, pending)` 合成，而不是「先写本地值、等主机回来再决定覆盖」。

### 2.3 主机侧状态
| 表 | 内容 |
|---|---|
| `epoch` | 当前遭遇的 EncounterEpoch（主机在开战时 `++hostEpoch` 分配） |
| `hostNextRev[enemyId]` | 每怪最新 revision（从 0 起，每次提交 +1） |
| `authHp[enemyId]` | 主机权威分段血量（含内部缩放后的值） |
| `opLog` | 近期已处理 `OpId → {rev, resultSections, epoch}`（有界环，如 512 条）用于去重 |
| `peerWatermark[peer]` | 该 peer 已提交的**最大连续** `LocalOpSeq`（每 peer 可靠有序 → 前缀水位线） |
| `commitBuffer[enemyId]` | 仅客户端用：乱序到达的 `HpCommit` 暂存（有界） |

---

## 3. 消息与通道（GPT 复审 §2.3 / §2.4）

> 现状：`OnRemoteControl()`（`CoopRuntime.cs` 939）收到 Control 消息后**先把原消息转发给其他玩家，再本地处理**。
> 所以「等待主机确认的客户端 HP 请求」**不能**走普通 Control，否则其他客户端会先收到未定序的原始请求。

| 消息 | 方向 | 通道 | 内容 | 说明 |
|---|---|---|---|---|
| `ClientHpOp` | 客户端 → **主机**（定向 `SendToHost`） | 新 `NetMsg`（建议 35），**可靠有序** | `OpId{Peer,Seq}, EncounterEpoch, EnemyId, Kind(Set/DeltaBatch), Sections[], Deltas[]/Values[], BaseRev, Cause` | **不广播**给其他客户端；主机验证/定序/提交后才广播 `HpCommit`。 |
| `HpCommit` | **主机 → 所有**（`Broadcast`） | 新 `NetMsg`（建议 36），可靠有序 | `EncounterEpoch, EnemyId, Rev, OriginOpId, Kind, ResultSections[]（主机算好的分段绝对值）, BaseRev, Rebased, Cause, FromPeer` | 所有参与者按 `Rev` 应用；**不走 ControlOrder LWW**。客户端从不发 `HpCommit`。 |
| `HpReject` | 主机 → 发起客户端（定向） | 新 `NetMsg`（建议 37），可靠 | `OpId, EncounterEpoch, EnemyId, Reason, CurrentRev, AuthSections[]` | 客户端移除 Pending 并按 `AuthSections` 重算。 |
| `HpSnapshotRequest` | 客户端 → 主机（定向） | 新 `NetMsg`（建议 38），可靠 | `EncounterEpoch, EnemyId` | 缺口超过缓冲上限/超时后请求权威快照。 |
| `HpSnapshot` | 主机 → 请求方（定向） | 新 `NetMsg`（建议 39），可靠 | `EncounterEpoch, EnemyId, Rev, AuthSections[], PeerWatermark[]` | 或复用 `EnemyStateAction` 扩展字段；本稿建议独立消息，语义清晰。 |
| `EnemyStateAction`（kind 23，现有全量） | 主机 → 所有（Control） | 现有 `Sync.Send` | 扩展 `HpEpoch`、每怪 `HpRev[]`、`PeerWatermark[]` | **只对 HP 字段用 HpRev 门控**；意图/特殊状态沿用原判据（§7）。 |

- 新增 `NetMsg` 编号从 35 起（现有枚举到 `HeadSeqSync = 34`）；是否新编号还是复用 `Control` 子类型，评审可定；但**语义必须区分「客户端请求」与「主机提交」**。
- 通道可靠性：`ClientHpOp` 每 peer 必须可靠有序（重发同一 `OpId` 由主机去重）；`HpCommit` 主机广播可靠有序（LiteNetLib reliable ordered），客户端仍按 `Rev` 缓冲乱序。
- 现有 `EnemyHpSet`/`EnemyHpDeltaBatch`（kind 39/42）在 revision 模式下**不再直接用于跨端应用**：客户端本地执行后只发 `ClientHpOp`，主机用 `HpCommit` 广播；旧 kind 保留用于回退模式（`DICE_COOP_HPREV=0`）与诊断。

---

## 4. 主机状态机

### 4.1 开战 / 换遭遇
1. 主机开战时 `epoch = ++hostEpoch`，`hostNextRev[enemyId] = 0`，`authHp[enemyId] = 初始分段`，`peerWatermark[*] = 0`，清 `opLog` 中旧 epoch。
2. 广播的首个全量快照带 `HpEpoch = epoch`、每怪 `HpRev = 0`。
3. 旧 epoch 的 `ClientHpOp` 到达 → 直接 `HpReject(StaleEpoch)`（或丢弃并计数），绝不应用到新遭遇。

### 4.2 收到 `ClientHpOp`（核心流程）
```
收到 ClientHpOp(msg)
 1. if msg.EncounterEpoch != epoch:                → HpReject(StaleEpoch)
 2. if opLog 命中 msg.OpId:                        → 重发已存的 HpCommit（不重复应用）   ← 去重
 3. if msg.BaseRev > hostNextRev[enemyId]:         → HpReject(BadBaseRev)
 4. if enemy 不存在 / 已死 / 段越界:                → HpReject(TargetGone / BadSection)
 5. 冲突分类（§5）：BaseRev == hostNextRev → 无并发；
                    BaseRev <  hostNextRev → 存在先行提交，按 §5 规则（Delta/Set 均可重基到最新权威状态，Rebased=1）
 6. 在 host 当前 authHp 上应用该操作（主机接收顺序 = 权威顺序）
 7. rev = ++hostNextRev[enemyId]
 8. 计算 ResultSections[]（主机算好的分段绝对值）
 9. opLog[OpId] = {rev, ResultSections, epoch}
10. peerWatermark[FromPeer] = max(peerWatermark, msg.OpId.Seq)
11. Broadcast HpCommit{epoch, enemyId, rev, OriginOpId=OpId, ResultSections[], Rebased, ...}
```

### 4.3 主机自己的操作
- 主机本地的伤害/设值：本地游戏已应用 → 直接走同一「提交」路径（`OpId=(hostPeer, ++hostSeq)`，无需请求/确认），`rev = ++hostNextRev`，`ResultSections` = 主机当前值，广播 `HpCommit`。

### 4.4 主机内部写入（GPT 复审 §2.3 C）
- **所有会改变 HP 的主机内部写入**都必须纳入 revision，不能只统计玩家操作：
  - `ApplyScalePayload`（难度包）、`ScaleSections`/`FillSections`（`ScaleNewEnemiesCore`、`RescaleOnRosterChange`）、开战初始化、任何 `SuppressHpEvents` 包住的写血段。
- 统一入口 `HostInternalHpUpdate(enemyId, newSections, reason)`：写 authHp → `rev = ++hostNextRev[enemyId]` → 广播 `HpCommit{OriginOpId=0, Kind=Internal, ResultSections=newSections, Cause=reason}`。
- 若内部缩放跨越整个遭遇（如人数变化导致全怪重算）：对每只怪各 bump 一次 rev（或定义「遭遇基线」= 新 epoch；本稿建议**同 epoch 内逐怪 bump**，避免无谓换 epoch 使客户端 pending 失效）。
- **快照一致性边界**：`Snapshot()` 读 HP 与 `HpRev` 必须在同一一致性点——读前/读后各取一次 `hostNextRev`，若变化则重读；且只在 `CmdBusy()==false` 且无在途 `ClientHpOp` 处理中时生成（沿用现有 `EnemySync.Tick` 的 `CmdBusy()`/`ApplyingRemote` 闸门，但把它们从「正确性依赖」降级为「减少重读」）。
- 开战初始化：`epoch` 新开，`hostNextRev=0`，基线即 epoch 0 的快照。

---

## 5. baseRev 冲突规则（GPT 复审 §2.3 A）

`BaseRev` 是客户端创建操作时的 `appliedRev[enemyId]`，**不是日志字段**，参与主机验证与分类：

| 情况 | 主机处理 | 客户端结果 |
|---|---|---|
| `BaseRev == hostNextRev` | 无先行提交：直接应用，`rev=++hostNextRev` | 收到 `HpCommit`，`ResultSections` 与乐观预测一致（或按主机结果覆盖） |
| `BaseRev < hostNextRev`，**Delta** | **接受**：在主机当前权威状态上应用 delta（主机接收顺序），`Rebased=1`，`ResultSections` 为主机算好的值 | 收到 `HpCommit` 后以 `ResultSections` 为准（不自己再算） |
| `BaseRev < hostNextRev`，**Set** | **接受**：主机接收顺序仲裁（覆盖写），`Rebased=1`，`ResultSections` 为主机算好的值 | 同上 |
| `BaseRev > hostNextRev` | `HpReject(BadBaseRev)` | 移除 Pending、按 `AuthSections` 重算 |
| 目标不存在/已死/段越界 | `HpReject(TargetGone / BadSection)` | 移除 Pending、按 `AuthSections` 重算 |
| epoch 不匹配 | `HpReject(StaleEpoch)` | 丢弃该 Pending（旧遭遇） |
| 重复 `OpId` | 重发已存 `HpCommit`（不重复应用） | 按已确认处理（若 Pending 还在则移除） |

**为什么 Delta/Set 都可在主机重基**：主机的 `HpCommit` 携带**主机算好的分段绝对值 `ResultSections[]`**，客户端不做「在自己乐观值上再加 delta」——直接采用主机结果作为新的 `Authoritative State`，再重放剩余 Pending（§6）。因此即使 Set 与 Delta 非交换（如 Set 7 与 Δ3、回血、分段归零），两端也收敛到主机结果。

**不可安全应用的操作**（如目标已消失、段越界）→ 必须 `HpReject`，客户端 Pending 回滚到 `Authoritative State` 重算，不能静默丢弃。

---

## 6. 客户端状态机（Pending 层 + 重放）

### 6.1 本地执行一个 HP 操作（乐观）
1. 本地游戏原生执行该操作（伤害/设值/回血）——**即时反馈不变**。
2. 生成 `OpId=(本机Peer, ++localOpSeq)`，记 `baseRev = appliedRev[enemyId]`。
3. 加入 `pending[enemyId]`（按本机顺序）。
4. **`appliedRev` 不前进**（仍是主机上次确认的 rev）；`authHp` 不变。
5. 发送 `ClientHpOp{OpId, epoch, enemyId, kind, payload, baseRev}` 给主机（`SendToHost`，可靠有序）；超时未确认可重发**同一 OpId**（主机去重）。

### 6.2 收到 `HpCommit`（来自主机）
```
收到 HpCommit(c)
 1. if c.epoch != 当前 epoch: 丢弃（旧遭遇）
 2. if c.Rev <= appliedRev[enemyId]: 重复/旧 → 若 OriginOpId 是自己则确保 Pending 已移除；否则忽略
 3. if c.Rev > appliedRev[enemyId] + 1: 进 commitBuffer（有界，如 16 条/怪）→ 等缺口；超限/超时 → 发 HpSnapshotRequest（§9）
 4. c.Rev == appliedRev + 1:
      a. authHp[enemyId] = c.ResultSections[]          ← 直接采用主机算好的绝对值
      b. appliedRev[enemyId] = c.Rev
      c. 若 c.OriginOpId == 本机某 Pending：从 pending 移除它（自己的确认）
      d. 重放 pending[enemyId]（按本机顺序）到 authHp 上，得 localView
      e. 若 localView != 当前游戏段值 → **静默写回**（§6.4）；否则不写
      f. 从 commitBuffer 取连续下一条继续（循环 4）
```

**GPT 例子走查（Set 7 与 Δ3 并发）**：初值 10、`appliedRev=5`。
1. B 本地设值 7（原生执行）；`pending=[Set 7 (baseRev=5)]`；`authHp=10`，`appliedRev=5`；本地显示 = Apply(10, Set7)=7。
2. 主机收到他人 Δ3 → `rev=6`，`ResultSections=7`（10−3），广播 `HpCommit(rev6)`。
3. B 收 `rev6`：`authHp=7`、`appliedRev=6`；重放 `pending`：Apply(7, Set7)=**7**；本地显示 7（**不是 4**）。
4. 主机处理 B 的 `ClientHpOp(Set7, baseRev=5)`：`BaseRev<hostNextRev(6)` → 重基：在 auth=7 上 Set 7 → `rev=7`，`ResultSections=7`，广播。
5. B 收 `rev7`：`authHp=7`、`appliedRev=7`；`OriginOpId` 是自己的 → 移除 Pending；重放空 → 本地显示 7。
6. 主机 7、B 7 —— **收敛**。（旧草案「先写本地值、收到 Δ3 直接应用」会得 4，已由 Pending 层消除。）

### 6.3 收到 `HpReject`
1. 移除对应 Pending。
2. `authHp = reject.AuthSections`（或等该 enemy 下一条 `HpCommit`/快照），`appliedRev = reject.CurrentRev`（若更大）。
3. 重放剩余 Pending，静默写回差异。

### 6.4 静默写回（不重复副作用）
- 重放/重算只改**分段数值**：`SuppressHpEvents(true)` + `_applying=true` + 直接 `SetSectionValue`，**不触发** `OnNumberWritten` 广播、不调 `CheckDeath`、不播受击/死亡 VFX、不产生 `hp_event_*` 业务事件。
- 仅当 `localView != 当前段值` 时才写；相同不写（避免无谓刷新）。
- **死亡/胜负判定只认主机权威**：客户端本地乐观把某段打到 0 时，不自行触发 `CheckDeath`/胜利结算；由 `HpCommit` 的权威结果驱动（否则主机重基后回血会出现「本地已死、主机未死」）。→ 列为实现期必须处理的语义点（§12 待决 6）。

### 6.5 收到全量快照（`EnemyStateAction` 或 `HpSnapshot`）
1. 若 `snap.HpEpoch != 当前 epoch` → 换遭遇：清空该 epoch 全部 `pending`、`commitBuffer`、`appliedRev`，以快照建立 `authHp`/`appliedRev`（`HpRev`）。
2. 同 epoch：对每只怪
   - 若 `snap.HpRev[e] < appliedRev[e]` → **跳过该怪的 HP 部分**（本机已有更新增量），但**意图/特殊状态仍按原判据应用**（§7）。
   - 否则 `authHp[e] = snap 的段值`、`appliedRev[e] = snap.HpRev[e]`；丢弃 `commitBuffer` 中 `≤ HpRev` 的项。
3. **Pending 是否已被快照包含**：用快照的 `PeerWatermark[]`：
   - 对本机 peer：移除所有 `OpId.Seq <= peerWatermark[本机]` 的 Pending（这些已被主机提交并包含在快照里）。
   - 其余 Pending 保留，重放到快照的 `authHp` 上，静默写回差异。
4. 其他 peer 的 watermark 仅用于清理本机对其 Pending 的引用（本机不会有别人的 Pending）。

### 6.6 缺口与恢复（有限等待）
- `commitBuffer` 上限（如每怪 16 条 / 全局 64 条）或缺口年龄上限（如 1.0s）→ 发 `HpSnapshotRequest`，期间该怪**冻结预测**（保留当前显示，不再重放新 commit，直到快照/缺口补齐）；不能无限等待。
- 快照到达后按 §6.5 重建；若仍不一致 → 走现有重同步/`Resync` 路径（不新增协议不变量）。

---

## 7. 全量快照：HpRev 只门控 HP（GPT 复审 §2.3 B）

- 现有 `EnemyStateAction.Text` 每怪 = `编号:段值/上限|意图签名|状态签名`。**不能**因为 `HpRev < appliedRev` 就跳过整只怪——那会丢掉本来更新的意图/特殊状态。
- 规则：
  - **HP 部分**（段值/上限）用 `HpRev` 门控：`snap.HpRev[e] < appliedRev[e]` → 不覆盖 HP；`>=` → 覆盖 HP 并推进 `appliedRev`。
  - **意图签名 / 状态签名**：沿用现有判据（`ApplyIntents` / `StatesOnly` 增量 / LWW），**不受 HpRev 影响**。
- 快照新增字段（实现时）：`HpEpoch`（int）、`HpRev[]`（与 `Count` 同长，每怪一个）、`PeerWatermark[]`（每 peer 最大连续已提交 `LocalOpSeq`）。
- 备选：把 HP 快照拆成独立消息 `HpSnapshot`（本稿已为缺口恢复定义了 `HpSnapshot`；全量 `EnemyStateAction` 仍保留扩展字段用于常规快照）。两者语义一致。

---

## 8. 协议版本与开关（GPT 复审 §2.4）

- **`CoopSession.ContentVersion`：7 → 8**。理由：不是单纯加字段，而是**改变语义**——旧端认为 kind 42 可直接应用，新端只认主机 `HpCommit`；新旧端对同一条消息处理不同。第一阶段要求**双方协议版本一致**（握手拒绝旧端）。
- **`DICE_COOP_HPREV`**：保留为**会话级模式**，由**主机决定**并在握手（`SessionInfo`/`HelloAck` 新增 `HpRevMode`）里下发；所有客户端服从同一模式。**禁止** A 开、B 关仍正常联机。`0` = 全部回退到现有 Control 行为（kind 39/42 直接应用）。
- 回退模式下 revision 字段可缺省/忽略；新协议启用时字段必填（缺省视为非法/拒绝）。

---

## 9. 与现有代码的映射（实现期参考，r50 不改）

| 现有位置 | 变更（实现期） |
|---|---|
| `Protocol.cs` `NetMsg`（到 34） | 新增 35 `ClientHpOp`、36 `HpCommit`、37 `HpReject`、38 `HpSnapshotRequest`、39 `HpSnapshot`（编号可评审调整） |
| `GameAdapterBridge.cs` `EnemyStateAction` / `EnemyHpDeltaBatchAction` / `EnemyHpSetAction` | 新增字段 `HpEpoch`/`HpRev[]`/`PeerWatermark[]`；`EnemyHpDeltaBatchAction` 增 `OpId`/`Rev`/`BaseRev`（回退模式忽略） |
| `CoopRuntime.cs` | 新增 `SubmitHpOp`（→ `SendToHost(ClientHpOp)`）、`OnClientHpOp`（仅主机）、`BroadcastHpCommit`、`OnHpCommit`（按 Rev 缓冲/应用）、`OnHpReject`；**不**把 `ClientHpOp` 放进 `OnRemoteControl` 的转发路径 |
| `EnemySync.cs` | 新增 `authHp`/`pending`/`appliedRev`/`commitBuffer`/`peerWatermark` 表；`ApplyHpSet/ApplyHpDeltaBatchArray` 在 revision 模式下改为「生成 Pending + 发 ClientHpOp」；新增 `ApplyHpCommit`、`RecomputeLocalView`（静默写回）、`HostInternalHpUpdate`（缩放/初始化纳入 rev） |
| `DamageEvents.cs` | 客户端：不再直接 `Sync.Send(EnemyHpDeltaBatchAction)`；改为 `SubmitHpOp(DeltaBatch)`（主机本地仍直接提交） |
| `Sync.cs` | `SendOrdered` 仍为死代码；不新增对它的依赖 |
| `EnemySync.Snapshot` / `Tick` | 读 HP 与 `HpRev` 同边界；快照带 `HpEpoch`/`HpRev[]`/`PeerWatermark[]` |
| `CoopRuntime.IsValueKind` | 新增 `HpCommit` 不走 ControlOrder LWW（独立消息）；若快照仍走 Control 则 23 保持 LWW 但 HP 字段另受 HpRev 门控 |

---

## 10. 已冻结的决策（按 GPT r49 复审 §四）

| # | 项 | 决策 |
|---|---|---|
| 1 | Revision 粒度 | **每怪独立**，键 `(EncounterEpoch, EnemyId)`；EncounterEpoch 由主机分配，不是节点下标 |
| 2 | 乐观值 | 保留即时乐观反馈；`Authoritative State + Pending Local Operations` 两层；收到权威操作先更新 auth、再重放 Pending；**禁止**直接把权威操作叠加到乐观值上 |
| 3 | 请求/提交通道 | `ClientHpOp` 走**独立的主机定向请求**（不广播）；主机验证/定序/应用后广播 `HpCommit`（带主机算好的 `ResultSections[]`） |
| 4 | OpId | 每条客户端操作带 `OpId=(PeerId, LocalOpSeq)`；主机 `opLog` 去重并重发同一 `HpCommit` |
| 5 | ContentVersion | **7 → 8**；第一阶段要求双方协议一致；`DICE_COOP_HPREV` 为**主机决定的会话级模式** |
| 6 | 快照 | 带 `HpEpoch`、每怪 `HpRev[]`、每 peer `PeerWatermark[]`；**HpRev 只门控 HP**，意图/状态沿用原判据 |
| 7 | 内部写入 | 缩放/初始化等所有改 HP 的主机内部写入纳入 revision（`HostInternalHpUpdate` → `HpCommit{Internal}`），HP 与 rev 同边界读取 |
| 8 | 缺口 | 有限缓冲；超限/超时请求 `HpSnapshotRequest`；不能无限等待 |

## 11. 仍待评审/实现前必须回答的问题

1. **Delta 在 `BaseRev < hostNextRev` 时接受并重基**——是否所有 Delta 都可重基？若某些 delta 语义依赖「base 时刻的段上限/是否已归零」（如破段、溢出伤害），是否要改为拒绝并让客户端重算？本稿默认接受并由主机 `ResultSections` 定稿。
2. **死亡/胜负副作用**：客户端乐观把怪打到 0 时，是否完全不触发本地 `CheckDeath`（等主机 commit）？还是本地先演、主机否决时「复活」？本稿倾向**只认主机权威**，需实现确认游戏侧是否允许延迟死亡表现。
3. **`ClientHpOp` 的可靠有序假设**：若底层不保证 per-peer 有序（重连/重发），`peerWatermark` 的前缀语义是否仍成立？需要显式确认 LiteNetLib reliable ordered 语义或改为「显式已提交 OpId 集合」。
4. **`HpCommit` 编号与 `ContentVersion`**：新 `NetMsg` 编号 35–39 是否与其它待加消息冲突？`HpSnapshot` 是否复用 `EnemyStateAction` 扩展而非独立消息？
5. **主机自身乐观**：主机本地操作直接提交（无 pending）；但主机本地游戏已先改血，若随后 `ClientHpOp` 到达并重基，主机本地显示是否要静默回写？本稿：主机 `authHp` 即主机当前值，`ClientHpOp` 应用后若与游戏当前不同需静默写回（同 §6.4）。
6. **快照与 `HpCommit` 的竞争**：主机在广播 `HpCommit(rev)` 与生成快照之间若交错，快照的 `HpRev`/`PeerWatermark` 必须反映「已包含」的提交；用 `hostNextRev` 前后读一致性校验（§4.4）。
7. **`EnemyHpSet.OrderKey` 去留**：revision 模式启用后 `OrderKey` 是否只留诊断？回退模式仍需它。
8. **`HpSnapshotRequest` 的节流/风暴**：多客户端同时缺口时的请求合并与主机限流。

## 12. 测试计划（实现期）

**Core 层单测（无 Unity）**
- revision 比较/缓冲：乱序 `HpCommit` 按 `Rev` 重排；缺口上限触发 snapshot 请求。
- Pending 层状态机：本地 Set + 他人 Delta 并发（GPT 例子：10→7、Δ3→7、最终 7/7）；本地 Delta + 他人 Set；连续两次相同 Δ3（靠 OpId 区分）；重发同一 OpId（去重，不重复应用）；拒绝后 Pending 回滚。
- `peerWatermark`：快照包含部分 Pending 时只移除 `Seq ≤ watermark` 的项，其余重放不重复计算。
- `EncounterEpoch`：旧 epoch 的 `ClientHpOp`/`HpCommit` 被拒/丢；换 epoch 清 pending。
- 内部缩放 bump rev：`HostInternalHpUpdate` 后 `HpRev` 递增、`HpCommit{Internal}` 可被客户端应用。

**双开实机（独立同步分支 `sync/hp-revision`，不混诊断线）**
1. 复现 r45 @#8 场景（全量快照与在途 Δ 批交错）→ 验证不再出现 7/60 vs 10/60。
2. 双人同时出牌（Set 与 Delta 交错）、回血、分段归零、死亡边界。
3. 网络抖动/重发/重连：OpId 去重、缺口快照请求。
4. 完整对局回归：`状态不一致=0/分叉=0`、`unscoped_shared_write=0`、UniTask/choose-session 不回归。
5. 回退开关：`DICE_COOP_HPREV=0` 两端回旧行为仍可联机；一端开一端关 → 握手拒绝。

## 13. 下一步

1. 评审本 v2：先回答 §11 的 1/2/3/4。
2. 评审通过后新开独立同步分支 `sync/hp-revision`（从 main 切出，不混诊断线）做最小实现：`EncounterEpoch` + 每怪 `hostNextRev` + `ClientHpOp`/`HpCommit`/`HpReject` + Pending 层 + 快照字段 + `HostInternalHpUpdate` + `ContentVersion 8`。
3. 先跑 Core 单测（§12），再双开验证 r45 @#8 场景。
4. 诊断线保持不动；`ResolutionTrace` 最多在既有 `hp_event_*` 行加 `rev=`（不新增挂点）。

---
*v2 只做设计：r50 未改任何代码、未新增挂点（173）、未改同步行为、未改 UniTask 模型；zip 仍为 r31。*
