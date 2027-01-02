# HP Revision 协议设计稿（同步线，r49）— 只设计，不写实现

> 状态：**设计稿 / 待评审**。r49 未改任何同步代码；本文件只回答「全量快照（kind 23）与 HP 增量（kind 42）没有共享因果顺序」这个已实证问题的协议设计。
> 证据来源：`docs/RESOLUTION-TRACE-FINDINGS.md` 第十五次诊断（r47 §3，r45 日志时间线实证）、第十六次诊断（r48，HP 通道口径更正）。
> 约束：不改诊断主线；不启动 Ticket；不冻结 ResolutionGroup；不把 `EnemyStateAction` 全量简单改走 ActionLog。

## 0. 问题重述（已实证）

- 两条 HP 路径都在 **Control 通道**（`Sync.Send` → `CoopRuntime.SubmitStateChange`，不进 ActionLog、不占全局 seq）：
  - `EnemyStateAction`（kind 23）：**全量快照**，`IsValueKind(23)=true` → 走 `ControlOrder` LWW（按 `(ms, seat)` 比）。
  - `EnemyHpDeltaBatchAction`（kind 42）：**一次伤害的原子增量批**，`IsValueKind` 白名单**不含 42** → 连 LWW 都不经过。
  - `EnemyHpSetAction`（kind 39）：绝对值设值，`IsValueKind(39)=true`，自带 `OrderKey=(ms<<8)|seat`，接收端只认更大的序。
- 实测（r45 @#8）：A 23:00:50.306 发全量 `0,6,4`（A 当时 10/60）；B 23:00:50.321 自己发 Δ3（0,3,4→0,6,4）**同一毫秒**又应用了 A 的全量 → 被覆盖回 0,6,4；A 23:00:50.338 才收到 Δ3 变 7/60 → 两端 7/60 vs 10/60。
- 根因：kind 23 与 kind 42 之间**没有共享的 revision / 因果序号**；快照先发出不代表先于对方自己的伤害结果生效。
- 两道现有闸门无效：`CmdBusy()` 只看本地命令队列、看不到在途 Control 消息；`CommandSync.ApplyingRemote` 不覆盖 HP 增量应用路径。

## 1. 设计目标 / 非目标

**目标**
1. 任何一端收到「全量快照」或「HP 增量/设值」时，都能判定这份全量**是否已经包含**这条增量；若不包含，全量不得覆盖它。
2. 多玩家并发产生 HP 变化时，两端收敛到**同一个最终值**，且不需要额外等待窗口（不牺牲手感）。
3. 保持 Control 通道现有能力：新加入同场玩家的状态补齐（全量 LWW）、主机转发、自回声过滤、`_pendingHpOps` 暂存回放、`_hpSeen`/`_hpOrder` 现有语义。
4. 可一键回退（环境变量），不改 ActionLog 的 seq 语义。

**非目标**
- 不把 `EnemyStateAction` 全量统一进 ActionLog（会引入「只定序 HP、不定序根操作」的旧问题，r30 已证）。
- 不在 r49 写实现；不改 `ResolutionTrace`；不新增挂点。

## 2. 核心概念：遭遇内 HP revision

### 2.1 定义
- **作用域**：一场遭遇（`BattleId = 本地节点下标`，现有 `BattleScope.LocalBattleId`；换遭遇即重置）。**每只怪独立**还是「整场共享一个计数器」二选一——见 §3 的权衡，推荐**每怪独立**。
- **revision**：一个单调递增的整数，表示「这只怪（或这场遭遇）的 HP 状态版本」。
- **不变量**：对同一只怪，任意一条 HP 变更（设值 / 增量批）都携带它**应用后**的 revision；全量快照携带它**生成时已包含**的 revision（即该怪在快照里各段值对应的版本）。

### 2.2 语义规则（接收端）
对同一只怪，维护 `appliedRev[enemyId]`（本机已应用到的最高 revision）。收到消息时：
- **增量批（kind 42）**：若 `msg.rev <= appliedRev` → 丢弃（已包含）；否则应用增量，`appliedRev = msg.rev`。
- **设值（kind 39）**：若 `msg.rev <= appliedRev` → 丢弃；否则设值，`appliedRev = msg.rev`。（与现有 `OrderKey` 的关系见 §3.3）
- **全量（kind 23）**：若 `msg.rev < appliedRev` → **不得覆盖**该怪（快照比本机已知状态旧）——丢弃该怪这段全量，或只补齐本机没有的怪；若 `msg.rev >= appliedRev` → 应用全量，`appliedRev = msg.rev`。
- **乱序增量**：若 `msg.rev > appliedRev + 1`（中间缺了 revision），不直接应用；进「待补」缓冲，等缺的 revision 到达或全量补齐（见 §4.2）。若最终仍缺，走既有重同步。

## 3. 谁分配 revision（GPT 点名：不能各端各自递增）

### 3.1 三种候选

| 方案 | 分配者 | 并发写 | 客户端本地先结算 | 复杂度 | 评价 |
|---|---|---|---|---|---|
| **A. 主机权威**（推荐） | 主机（房主）为每条 HP 变更分配 revision | 主机串行分配，天然全序 | 客户端本地先算「乐观值」，发 `(enemyId, delta, baseRev)` 给主机；主机按到达顺序分配 rev 并广播 | 中 | 与现有「主机转发 + 房主权威」一致；客户端本地先结算的显示不阻塞 |
| B. 各端独立计数器 | 各端 `(seat, counter)` 复合 | 需比较 `(counter, seat)`，但两端 counter 起点/节奏不同 → 不同步 | 简单 | 低 | **不推荐**：并发时两端各自递增会分叉（GPT 指出的正是这点） |
| C. 全局逻辑时钟 | 各端 Lamport / 混合时钟 | 需要额外交换时钟 | 复杂 | 高 | 过重；Control 通道无同步时钟 |

### 3.2 推荐：主机权威 revision（方案 A）
- **主机**是唯一的 revision 分配者：`hostNextRev[enemyId]++`。
- **主机自己产生的 HP 变更**（伤害/设值）：本地应用后分配 `rev = ++hostNextRev[enemyId]`，广播 `(kind 42/39, rev, …)`。
- **客户端产生的 HP 变更**：客户端**本地先结算**（现有行为：本地游戏立即扣血/播动画），同时把「意图变更」发给主机：`ClientHpOp{enemyId, sections, deltas, localBaseRev}`（新报文或复用现有 `EnemyHpDeltaBatchAction` + 新增字段 `BaseRev`/`Rev=0` 表示待定序）。
  - 主机收到后：以主机当前 `hostNextRev[enemyId]` 为准，分配 `rev`，**在主机侧应用该变更**，再以权威 `rev` 广播 `(kind 42/39, rev, …)`。
  - 客户端收到自己的回声（`FromPeer==自己`）：不重复写本地值（现有自回声过滤），只把 `appliedRev` 推进到主机分配的 `rev`。
  - 若客户端本地乐观值因并发被主机权威值覆盖：以主机广播的权威值为准（可能有一次可见的回跳，属 LWW 语义，可接受）。

### 3.3 与现有 `EnemyHpSet.OrderKey` 的关系
- 现有 `OrderKey=(ms<<8)|seat` 是**按时间戳**的 LWW，只对 kind 39 生效、且**不覆盖 kind 42**（42 没序）。revision 是**逻辑版本**，比时间戳更可靠（不受时钟/到达顺序影响）。
- 迁移期：`OrderKey` 保留作诊断/兼容；接收端判定**优先用 rev**；`rev` 缺失（旧对端/未启用）时回退到现有 `OrderKey`/到达即用（可一键回退：`DICE_COOP_HPREV=0`）。

## 4. 全量快照如何携带 revision

### 4.1 快照字段
`EnemyStateAction` 新增（或复用）：
- `HpRev`：一个 `int`（单怪）或 `int[]`（每怪一个，按 `Text` 里怪的顺序）——推荐**每怪一个**：`EnemyStateAction` 文本里每只怪已有 `编号:段值/上限|意图|状态`，可在每怪段后加一个 `@rev` 或新增并行数组 `Revs[]`（与 `Count` 同长）。
- 生成时：主机 `Snapshot()` 对每只怪取当前 `hostNextRev[enemyId]`（主机已应用到的最新 revision）填入。
- 语义：**这份全量已经包含该怪 ≤ HpRev 的所有变更**。

### 4.2 接收端处理全量
- 对每只怪：`if (snap.HpRev[enemy] < appliedRev[enemy])` → 跳过该怪（本机已有更新的增量），**不覆盖**；否则应用该怪全量并把 `appliedRev` 推进到 `snap.HpRev`。
- 若本机有「待补」缓冲（缺失的中间 rev）：全量可把 `appliedRev` 直接推进到 `HpRev` 并丢弃 ≤ `HpRev` 的缓冲；缓冲里 > `HpRev` 的保留继续等待。
- **新加入同场玩家**：其 `appliedRev` 为 0（或 -1），任何全量都 ≥ 它 → 照常整份应用（补齐能力不变）。

### 4.3 客户端增量如何进入权威序列（关键设计点）
- 客户端本地先结算后，**乐观值**与 `appliedRev` 的推进：
  - 方案：客户端本地应用时 `appliedRev` **不前进**（保持主机上次广播的 rev），发 `ClientHpOp` 给主机；主机分配 `rev` 广播回来时客户端再推进 `appliedRev`。期间若收到主机全量（`HpRev >= 本地已见`）→ 以主机为准覆盖乐观值（可接受）。
  - 这样保证「`appliedRev` 永远等于主机权威序列的进度」，不会出现两端各自推进不同步。
- 主机收到 `ClientHpOp` 时若 `enemyId` 不在本机（分场/还没生成）：进 `_pendingHpOps` 暂存，等进战回放（沿用现有机制）。

## 5. 消息流示例（并发写）

设同一只怪 `appliedRev=5`，A=主机、B=客机：
1. B 本地伤害 Δ3 → 本地乐观应用（`appliedRev` 仍 5），发 `ClientHpOp{Δ3, baseRev=5}` 给 A。
2. 几乎同时 A 产生全量快照（含 A 当前值，`HpRev=5`）广播。
3. B 收到全量 `HpRev=5`：`5 >= appliedRev(5)` → 应用？——**注意**：B 本地已有乐观 Δ3 未入权威序列。设计：B 有未确认乐观操作时，收到 `HpRev >= baseRev` 的全量**不覆盖**（或覆盖后按待确认 op 重放）。见 §6 的「未确认乐观操作」规则。
4. A 收到 `ClientHpOp{Δ3}`：分配 `rev=6`，应用 Δ3，广播 `(kind 42, rev=6)`。
5. B 收到 `(kind 42, rev=6)`：`6 > appliedRev(5)` → 应用（幂等：本地已是乐观值则跳过写入），`appliedRev=6`。
6. 两端收敛到同一值（A 应用 Δ3 后 = B 的乐观值）。

## 6. 未确认乐观操作（必须明确，否则仍会分叉）
- 客户端本地先结算后，在收到主机权威 `rev` 前，本机 HP 是「乐观值」。此时收到主机全量快照：
  - 若全量 `HpRev < op.baseRev`：全量更旧，丢弃。
  - 若全量 `HpRev >= op.baseRev` 且不含本机 op：**不能直接用全量覆盖**（否则重演 r45 @#8）；应「先应用全量，再把未确认 op 重放到全量之上」（乐观重放），或保留乐观值等权威 `rev`。
  - 建议：**保留乐观值 + 记录 pending op**，等主机 `rev` 回声；若主机广播的权威值与本机乐观值不同（主机在中间应用了别人的变更），以主机 `rev` 的值为准。
- 未确认 op 要有超时/重发（复用现有重发/重同步路径），避免丢失。

## 7. 回退 / 兼容
- 环境变量 `DICE_COOP_HPREV=0` → 关闭 revision 判定，回到当前行为（到达即用 + 现有 `OrderKey`）。
- 新旧对端：`EnemyStateAction.HpRev` 缺省 0 / 数组长度不匹配 → 视为「无 revision」，接收端回退旧逻辑（不能因缺字段崩）。
- `ContentVersion` 是否要 bump：revision 是新增可选字段，旧端忽略即可；若协议解码严格，需在 `CoopSession.ContentVersion` 递增并在握手拒绝旧端（待评估）。

## 8. 待决问题（评审时要回答）
1. **revision 粒度**：每怪一个 `hostNextRev[enemyId]`，还是整场一个 `hostNextRev`？每怪更精确（不同怪的变更互不阻塞），但全量要带每怪的 rev 数组；整场简单但会把无关怪的变更串在一起。→ 倾向**每怪**。
2. **客户端乐观值的可见回跳**：允许主机权威值覆盖本机乐观值（一次回跳）是否可接受？若不可接受，需要「预测-确认」UI 层处理。
3. **客户端 `ClientHpOp` 走哪条通道**：现有 Control（`Sync.Send`）还是新报文？若走 Control，它也需要一个「不参与 LWW」的 kind（类似 42 不在白名单）并可靠送达/重发。
4. **`EnemyHpSet` 的 `OrderKey` 与 rev 并存**：迁移期以 rev 优先，`OrderKey` 仅诊断/回退；是否最终删除 `OrderKey`？
5. **`ContentVersion`**：新增字段是否需要 bump（影响旧端兼容/握手）。
6. **失败/丢包**：revision 缺口的补齐策略（缓冲等待上限、回退到全量重同步的时机）——不能无限等。
7. **重连/换遭遇**：`hostNextRev` 与 `appliedRev` 的复位时机（换遭遇、重连、重同步）。
8. **主机自己也本地先结算**：主机侧变更直接分配 rev，无需乐观确认；但主机 `Snapshot()` 取 `hostNextRev` 时要保证「已应用完当前所有变更」——现有 `CmdBusy()` 检查仍需保留（或改为「hostNextRev 稳定」条件）。

## 9. 下一步（r50+，仍先设计后实现）
1. 评审本设计稿，先定 §8 的 1/2/3/5。
2. 在**独立同步分支**（新开 `sync/hp-revision`，不混诊断线）上实现最小版本：每怪 `hostNextRev`、全量带 `HpRev[]`、kind 42 带 `Rev`、接收端按 rev 判定 + 缺口缓冲。
3. 单测（Core 层可测的 revision 比较/缓冲）+ 双开实机回归：先验证 r45 @#8 场景不再复现，再跑完整对局。
4. 诊断线保持不动；`ResolutionTrace` 最多在既有 `hp_event_*` 行加 `rev=` 字段（不新增挂点）。

---
*本稿只做设计，r49 未改任何同步代码、未新增挂点、未改 UniTask 模型；zip 仍为 r31。*
