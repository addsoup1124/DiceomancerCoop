# REVIEW BRIEF — DiceomancerCoop 0.4.6.36（2027-01-03 快照，r48）

给外部审阅者（GPT）的一页版。完整历史在 `docs/HANDOFF-20261216-FULLAUTO-0.4.6.36.md`，重点 §24–§37。
源码对应：插件**诊断构建** `498923EE…`（r48，940,544 B，173 个挂点，含默认关闭的 ResolutionTrace、UniTask 自测入口与生命周期探针；同步修复与 r41 相同，已拆到 `sync/enemysync-scaling-fix` 分支（行为修复基线 `b8799ae`；当前 HEAD `d879302` 仅同步注释，无行为变化）+ `docs/SYNC-FIX-REVIEW.md`；非诊断打包版仍是 ED63BE93…）+ Core `FB98BE83…`（144,384 B）；141 tests passed。r32–r48 诊断结论见 `docs/RESOLUTION-TRACE-FINDINGS.md`，架构定案见 `docs/HANDOFF-20261216-FULLAUTO-0.4.6.36.md` §24–§44；同步线 HP revision 协议设计稿 v7 见 `docs/HP-REVISION-PROTOCOL-DESIGN.md`（过期 HpReject 防回退：>appliedRev 才更新、== 只核对、< 只终结 OpId 不回退；`TerminatePending(opId, authorityUpdate)` 统一封装（含重复/旧 HpCommit 自回声分支）；`WinConfirm` 权威胜利终态 + `RequiredRosterRevision` 屏障（appliedRosterRev >= required 且集合已完整应用 + deathCompleted + 无可能改变胜负的 Pending）；deathCompleted postfix 不得无条件置位；清理 v6 三处重复；只设计）；`sync/hp-revision` 分支第一阶段 Core 状态机与测试（`src/Diceomancer.Coop.Core/HpRevisionStateMachine.cs`，73 条新断言 → 214 passed；未接 Unity/Harmony、未合并 main）。r48 已落地：更正 HP 通道口径——`EnemyHpSet`（kind 39）与 `EnemyHpDeltaBatch`（kind 42）都走 `Sync.Send` → Control 通道（`SendOrdered` 全仓无调用方）；`IsValueKind` 白名单含 23/39、不含 40/42；kind 23 全量与 kind 42 增量之间无共享 revision。`Sync.SendOrdered()`/`ApplyHpDeltaBatch()` 注释已对齐实现；`lifecycle_probe_counter_inject` 移到回读验证之后；README 79→141 tests、REVIEW-BRIEF 标题已同步。r47 已用 r45 日志实证全量快照可覆盖在途 Δ 批（A 23:00:50.306 发全量、B 23:00:50.321 同毫秒发 Δ3 并应用全量、A 23:00:50.338 才收到 Δ3 → 本地 7/60 vs 对方 10/60）。未修同步（HP revision 方案待单独同步分支）。仍不宣布协议不变量定案，也不开始正式 ResolutionGroup。

## 1. 系统模型（务必先理解）

- 游戏是《Diceomancer》（Unity 2021 / BepInEx 5，单机卡牌）。本 mod 让**两个本地进程**（A=host、B=client，LAN/LiteNetLib 或 Steam）各自跑一份游戏，然后同步。
- **私有**：手牌/牌堆/金币/HP/遗物/能量/位置；**共享**：敌人（血量/分段/意图/状态）、地图节点、规则值等。
- 两个核心通道：
  - **有序动作通道（ActionLog）**：`CoopRuntime.SubmitAction(object)` → `GameAction`（seq 由房主权威分配）→ 两端按 seq 执行 → 每个动作 `Applied` 后 `PublishCheckpoint(seq)` 采指纹，client 发给 host，`DesyncDetector.Verify` 逐 seq 比对。`CommandPlay` 等走这里。
  - **Control 状态通道（`SubmitStateChange`/`Sync.Send`）**：不进 ActionLog、不占 seq、按“最新值/LWW + OrderKey”应用。敌人血量设值（`EnemyHpSet`）、伤害变化量（`EnemyHpDelta`/批）、玩家状态/位置/地图等走这里。
- 关键冲突：**校验和包含共享世界的敌人 HP**，但 HP 变更走 Control 异步通道；而且出牌结算是**本地先发生**（本地游戏立即扣血/播动画），然后才把结果同步出去。因此同一 seq 的校验和可能一端已包含某笔 HP 变更、另一端尚未包含。
- 本轮最终状态（r31，`ED63BE93…`）：HP 设值/变化量已**回退到 Control 通道**；保留 `EnemyHpDeltaBatch`（Kind 42：一次伤害事件的同一怪多段 delta 合成一条原子消息应用）；Core 新增 `BeforeCheckpointSample` 事件，插件在采样前 `ReplayPendingHpOps()` 回放“进战前暂存的 HP 操作”。

## 2. 当前失败/争议点与证据（r28–r31 双开，保存标签 STAGE1A28..31）

1. **逐动作校验不一致（核心问题）**——并非单一原因，至少四类：
   - **跨图拆图时点**：r29 23:22:15 @#179：A 本地 `敌=分场;图=39`（私有 HP -1/层 -1）vs B `敌=分场;图=46`（HP50）；下一动作对上。
   - **后进入场，暂存未回放完就采样**：r29 23:25:14 @#282：A 刚进 1:1 战斗（B 已把怪打到 89/126），A 先应用了 Δ4 → 本地 122/126 vs 对方 89/126；#283 又对上。为此加了 Core 采样前 flush。
   - **同场心跳滞后**：r28 23:13:43 @#23/#24：A `本地 敌=1:2/60` vs B `对方 敌=分场`。`SharedWorldSample.Enemies()` 只在 `BattleScope.CountWithMe == RosterCount` 时比较敌人，否则输出“分场”；同场判断依赖 `PlayerStateSync` 心跳（0.15s~2s 滞后），一端先进战斗就会一端比较数值、一端输出“分场”。文件：`SharedWorldSample.cs`、`BattleScope.cs`、`PlayerStateSync.cs`。
   - **本地先结算伤害 vs HP 设值交错（r30 新发现，导致回退有序 HP）**：r30 23:31:44 #76 A 的骰子 `EnemyHpSet`（第1段=4）先定序；B 的 GunBarrel 伤害已在 B 本地先结算（13→9）并发 `EnemyHpDeltaBatch`。A 按序：设 4 再 −4 → 0（总 14/150）；B 对有序回传的**自己的 delta 当自回声丢弃**，只应用设值 → 段值 4（总 18/150）。@#77/#78 连续 2 次 → 状态分叉+整份重对齐。这说明**只定序 HP 报文而不定序出牌结算**会制造非交换语义，比原瞬时误报更危险。→ r31 已把 `EnemySync.EmitHpSet` 与 `DamageEvents` 的发送回退为 `Sync.Send`（Control）。
2. **r31 回退后现状**：仅跑 3 场（截至 23:35:29），`状态不一致=0/分叉=0/重对齐=0`，批动作 Control 正常应用；样本不足，不能证明已回到/超过原水平。
3. **倒下观战看牌库偶发打不开**：`DownedUiHooks.cs` 用 Harmony prefix 挂 `UI.UIManager.TryToSendChangeUiCommand`（原版在 `PlayerCommandHandler.GetIsCommandBusy()` 为真时直接丢弃请求）；当 `DeathSync.SelfDown` 且请求 ShowCards/Book（或从它们关回 NoUIShowing）时，手动构造 `Command.SubCommandChangeUI(info, true)` 入队。r26/r27/r29 已部署并打印安装日志，但**从未有实际点击样本**（`已倒下且命令忙` 日志计数 0）。需要审阅：命令忙时入队 UI 子命令是否安全；是否应让 `TurnGate.AutoPassWhileDown` 在本地菜单打开时延后自动过回合；死亡/复活/领奖与菜单并存时的边界。
4. **其他旧账**：Scarecrow boss 未入推演；Construct/Loaded/Summon/能力牌未入推演；遗物选择=第一件；抓牌/删牌用 `CardQuality` 手工分；商店只做“去保留金+卡组均价门槛”。

## 3. 优先阅读的代码（带关键位置）

- Core：
  - `src/Diceomancer.Coop.Core/CoopRuntime.cs`：`SubmitAction`(≈L616)、`SubmitStateChange`(≈L859)、`Pump`(≈L351)、`PublishCheckpoint`(≈L1490，新增 `BeforeCheckpointSample` 事件在此触发)、`ExecuteHere`、`OnRemoteControl`。
  - `src/Diceomancer.Coop.Core/ActionLog.cs`：`SubmitLocal`(≈L260)、`ReceiveOrdered`(≈L293)、`NoteApplied`(≈L682，触发 `Applied`)、缓冲/空洞/Range。
  - `src/Diceomancer.Coop.Core/DesyncDetector.cs`（阈值 2、逐 seq 历史比对、OnDesync）。
- Plugin：
  - `EnemySync.cs`：`Tick`（≈L1160，含 `ReplayPendingHpOps()`）、`ApplyHpSet`、`ApplyHpDelta`/`ApplyHpDeltaBatch`（单段委托数组实现）、PendingHpOp 队列（≈L1940）、`EmitHpSet`（现 `Sync.Send`）。
  - `DamageEvents.cs`：伤害 postfix 生成 `EnemyHpDeltaBatchAction`（经 `Sync.Send` Control）。
  - `GameAdapterBridge.cs`：`ActionKind`（`EnemyHpSet=39`、`EnemyHpDelta=40`、`EnemyHpDeltaBatch=42`）、`GameActionCodec`、`GameActionExecutor`。
  - `Sync.cs`：`Send`（Control）与保留但未用的 `SendOrdered`（SubmitAction）。
  - `SharedWorldSample.cs`、`BattleScope.cs`、`PlayerStateSync.cs`。
  - `TurnGate.cs`（`Tick`≈L783、`Release`≈L373、`AutoPassWhileDown`≈L922、`DownWatchdog`≈L882）、`DeathSync.cs`（CheckWinOrLosePrefix、AutoRevive、ReviveSelf）。
  - `DownedUiHooks.cs`（r26 新增）、`LootClicker.cs`（每界面重置+熔断 15s 重试）、`AutoPilot.cs`、`SelfTest*.cs`。

## 4. 请 GPT 回答/评估的问题

1. **状态校验的根治方案**：在“各端本地先结算 + 私有手牌动画”的约束下，选哪条路：  
   (A) 把整条 CommandPlay→结算纳入同一权威序（两端同 seq 执行同一命令，不再本地先结算）；  
   (B) 行动端只发“已算出的结果”，由权威序在确定 seq 原子应用，接收端不重算本地伤害；  
   (C) 把共享世界指纹改成版本化/分离校验（例如只校验按 seq 提交的共享结果，HP 走单独带 revision 的主机权威通道 + 回执），不再在异步 Control 状态上做逐动作 checksum。  
   请给出具体最小重构边界、迁移顺序、如何避免 r30 的非交换问题、以及回归测试/双开验收指标。
2. **入场/跨图/同场心跳**：`SharedWorldSample` 的“分场”字符串与 `BattleScope.CountWithMe` 是否应改？是否应在过渡期不采样或采样“过渡态”？如何不掩盖真实分叉、又不无限调大阈值？
3. **DownedUiHooks**：忙时把 `SubCommandChangeUI` 入队是否与正在执行的命令链/自动过回合/复活/领奖冲突？建议的守卫与测试矩阵；`TurnGate.AutoPassWhileDown` 是否应在 ShowCards/Book 打开时暂停？
4. **TurnGate/DeathSync**：自动过回合、判负前缀、复活恢复、CommandBattleOver 队列在 2/3/4 人下的边界与风险。
5. **决策层**：用户明确要求不能用拍脑袋权重（×10、×8、+80 等）；当前 `SelfTest.Outcome` 是一回合真实数值 DFS（伤害/格挡/治疗/狂怒/负伤等），但选牌/遗物/商店仍是手工公式。给出从“规则/真实数值”过渡到“结果统计/学习”的具体可落地第一步（数据记录 schema、可复用评估器接口、离线评估方案），并指出现有决策代码最值得先修的三处。

## 5. 关键日志片段（原始日志未入库，体积大且含本机路径）

- r30（有序 HP 语义分叉）：
  ```
  [23:31:44.576] A #76 EnemyHpSet EnemyId=1 Section=0 Value=4 OrderKey=16367187943570432 FromPeer=0
  [23:31:44.604] B 己方动作已上报，等主机定序后执行：EnemyHpDeltaBatch EnemyId=1 Sections[0]=0 Deltas[0]=4 From[0]=13
  [23:31:44.616] A 应用 P1 的伤害：怪 1 第 1 段 4 → 0（Δ4）
  [23:31:44.650] A ⚠ 状态不一致 @#77 本地 敌=1:14/150 vs 对方 敌=1:18/150
  [23:31:45.583] A ⚠ 状态不一致 @#78（连续第 2/2 次）→ 状态分叉 + 整份重对齐
  ```
- r29（入场暂存未回放完）：
  ```
  [23:25:14.297] A 开战前对齐清单：P0 节点1001 战斗-1 在场0；P1 战斗1001 在场1；敌人 1:24,30,36,36/126
  [23:25:14.453] A 应用 P1 的伤害：怪1 第1段 24 → 20（Δ4）
  [23:25:14.486] A ⚠ 状态不一致 @#282 本地 敌=1:122/126 vs 对方 敌=1:89/126
  [23:25:17.273] A ✔ 状态又对上了 @#283（之前连续错过 1 次）
  ```
- r29（跨图）：
  ```
  [23:22:15.006] A ⚠ 状态不一致 @#179 本地 敌=分场;图=39（HP -1/层 -1）vs 对方 敌=分场;图=46
  [23:22:20.673] A ✔ 状态又对上了 @#180
  ```
- r28（同场心跳滞后）：
  ```
  [23:13:43.905] A ⚠ 状态不一致 @#23 本地 敌=1:2/60 vs 对方 敌=分场
  ```
- 更多历史：`docs/HANDOFF-20261216-FULLAUTO-0.4.6.36.md` §18–§23。

## 6. 当前仓库未包含

- 任何游戏文件/反编译源码/本地化表/游戏 DLL、BepInEx 二进制、构建产物、`build/incoming` 日志、截图、本地配置与存档。
- 原工作区路径：`D:\deepseek-harness\default-workspace\diceomancer-coop`（本仓库是其源码+文档+测试的干净子集，测试工程路径已改为仓库内相对路径）。
