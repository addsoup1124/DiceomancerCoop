# HANDOFF 2026-12-16 — 0.4.6.36 自动玩家 / 联机修复

## 0. 先看这里

- 项目根：`D:\deepseek-harness\default-workspace\diceomancer-coop`
- 源码唯一基准：`build\baseline\0.4.6-src\`（不要编旧 `src\`）
- 游戏 A：`D:\SteamLibrary\steamapps\common\DICEOMANCER`
- 第二实例 B：`D:\DICEOMANCER_B`（`Diceomancer_Data` / `MonoBleedingEdge` 是 junction，不可删）
- 当前最新源码构建：`DiceomancerCoop.dll` **940,544 B / SHA256 `498923EEDAD1139E73E989E34A1DA5BCEB660F8ACB784347B0697E47CDC1509C`**（r48 诊断构建，**r49–r54 未改 main 代码；r55 只在 `sync/hp-revision` 分支加 Core 状态机与测试**；见 §38–§44 与 `docs/HP-REVISION-PROTOCOL-DESIGN.md`；main 141 tests passed / 分支 214 passed）
  - r55（**文档 v7 + 独立分支 `sync/hp-revision` 第一阶段：只 Core 状态机与测试，不接 Unity/Harmony、不合并 main**）：HP revision 协议设计稿 **v7**（`docs/HP-REVISION-PROTOCOL-DESIGN.md`）按 GPT 对 v6 的复审补三条协议边界——**① 过期 `HpReject` 不得覆盖较新权威状态**（`> appliedRev` 才更新并推进；`==` 只核对，不一致 → `HpSnapshotRequest`；`<` 只终结 OpId/移 Pending、不覆盖 authHp、不回退 appliedRev，然后重放 Pending）；**② `TerminatePending(opId, authorityUpdate)` 统一封装**（删 Pending + 权威更新 + `TryReleaseDeath` 一体；含 §6.2 重复/旧 HpCommit 自回声确认分支）；**③ `WinConfirm` 为权威胜利终态确认**（固定 `EncounterEpoch`+`RequiredRosterRevision`；终态后不许普通操作增加参与胜负判定的敌人；客户端需匹配 epoch 的 WinConfirm + 完整应用对应权威集合版本 `appliedRosterRev >= RequiredRosterRevision` + 全部权威死亡敌人 `deathCompleted` + 无可能改变胜负的 Pending）；④ `deathCompleted` 的 `RemoveAllAbilities` postfix 不得无条件置位；⑤ 清理 v6 三处文档重复；⑥ 主机 HP 写入源全部经过入口；⑦ 验收分 Core 层/游戏集成层。**Core 状态机**：新增 `src/Diceomancer.Coop.Core/HpRevisionStateMachine.cs`（`HpRevisionHost` + `HpRevisionEndpoint`），**73 条新断言 → 214 passed**（141→214）；分支提交 `f78c2db`。
  - r55 未改：**main 源码 0 改动、挂点仍 173、二进制仍 r48 `498923EE…`、zip 仍 r31**；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）未动；**未接 Unity/Harmony**、未合并 main、未冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；`sync/hp-revision` 分支（HEAD `f78c2db`）只有 Core 状态机 + `tests/Program.cs` 新测试。
  - r54（**不改代码、不新增挂点、不改同步、不动诊断线与同步分支**）：HP revision 协议设计稿 **v6**（`docs/HP-REVISION-PROTOCOL-DESIGN.md`）——按 GPT 对 v5 的复审：**① 主机本地死亡链同样遵守 `DeathCommitted`**（主机本地 `TakeDamage → CheckDeath → CommandEnemyDeath` 在正式提交 `HpCommit{DeathCommitted=1}` 前也被拦；提交后本机更新 `deathCommitted`/`authorityHpDead` 并 `TryReleaseDeath`；终态后主机正数 Set/内部写入在写入入口阻止，不先改游戏对象）；**② 所有减少 Pending 的路径统一调用 `TryReleaseDeath`**（Commit、HpReject、快照/`HpSnapshot` 水位线清理、opLog 淘汰回 `HpSnapshot`）；`TryReleaseDeath` 只重评估，`deathReleased=true` 仍只由第二层 `CommandEnemyDeath` 构造 prefix 原子置位；**③ `RequiredRosterRevision` 最终版本屏障**（主机决定战斗结束时生成权威胜利确认 `WinConfirm` 带 `EncounterEpoch`+`RequiredRosterRevision`；客户端只有收到的权威集合版本达到该要求且 `deathCompleted`/Pending 满足才放行 `WinPrefix`，不能只比较客户端已知最新版本）；**④ `deathCompleted` 若 `DeathLogic` override 异步/提前返回以实际完成点为准**；**⑤ Reject 后共享逻辑副作用升级为实现验收门槛**（逐项追踪动画/伤害数字、HP 血条、根操作副作用、能力意图死亡计数、依赖归零的副作用；发现无法恢复不得当偶发视觉差异接受）；**⑥ 实现顺序：先做独立 Core 状态机测试**（全段归零 → 跨客户端在途 Set → Reject → Pending 清空 → 死亡放行 → 死亡完成 → 胜利确认），再接入 Unity/Harmony 与双开实机。
  - r54 未改：代码 0 改动、挂点仍 173、二进制仍 r48 `498923EE…`、zip 仍 r31；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）未动；BattleScope 竞态未修；未冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；下一步：新开独立同步分支 `sync/hp-revision`，从 Core 状态机测试做起。
  - r53（**不改代码、不新增挂点、不改同步、不动诊断线与同步分支**）：HP revision 协议设计稿 **v5**（`docs/HP-REVISION-PROTOCOL-DESIGN.md`）——按 GPT 对 v4 的复审：**① 死亡终态 `DeathCommitted`**（同一 `(EncounterEpoch, EnemyId)` 内主机正式提交全段归零即不可逆；后续任何恢复正数的 Set/内部写入 → `HpReject(TargetAlreadyDead)`，旧 BaseRev 不能绕过；换 epoch 才重置；主机接收顺序决定并发先后；解决「C 因全段 0 启动死亡链、B 在途 Set 7 又被接受」）；**② 第二层 `CommandEnemyDeath` 构造 prefix 原子置 `deathReleased` 一次**（第一层只判断不置位；`deathReleased`/`deathCompleted` epoch 内单调不复位）；**③ `deathCompleted` 实际完成点**（`EnemyPerish → DeathLogic → _dieMmfPlayer → RemoveAllAbilities` 同步完成后置位，不等 1s 后 Destroy、不单凭 `isDead=true`）；**④ `EnemyRosterRevision`**（权威有效敌人集合版本，主机 bump 带 epoch 下发；`WinPrefix` A 条件依据权威集合版本而非客户端观察；检查 `CommandBattleOver(true)` 到 `Win()` 前的其他不可逆副作用）；**⑤ Reject 后共享逻辑副作用核查项**（`TriggerManager`/`CharacterLoseLife`/能力意图等，实现前逐项分类）；**⑥ §6.2 更正**：收到零血 Commit 只更新 `authorityHpDead` 并调用 `TryReleaseDeath`，不直接触发死亡链。
  - r53 未改：代码 0 改动、挂点仍 173、二进制仍 r48 `498923EE…`、zip 仍 r31；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）未动；BattleScope 竞态未修；未冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；下一步：v5 短复审 → 通过后新开 `sync/hp-revision` 最小实现。
  - r52（**不改代码、不新增挂点、不改同步、不动诊断线与同步分支**）：HP revision 协议设计稿 **v4**（`docs/HP-REVISION-PROTOCOL-DESIGN.md`）——按 GPT 对 v3 的复审：**① 死亡状态机三状态拆分**（`authorityHpDead` 主机确认权威 HP 全段归零 / `deathReleased` 满足放行条件并已启动本地死亡链 / `deathCompleted` 本地死亡生命周期完成；**放行 = `authorityHpDead && pending[e].Count == 0 && !deathReleased`**，有 Pending 先等终结、权威恢复 >0 撤销待死亡）；**② CheckDeath 三层门控**（核实反编译：`EnemySkeleton.CheckDeath` 仅 NoHead 调 base、`EnemyBlankLayer.CheckDeath` 直接 `new CommandEnemyDeath` 不调 base → 只 patch 基类会漏；第一层运行时盘点所有 `CheckDeath` override 逐个 prefix、第二层 `CommandEnemyDeath` 构造最终门控、第三层按 `(epoch,enemyId)` 幂等）；**③ 胜利判定**（`WinPrefix` 为最终权威门控、`CheckWinOrLose` 只防过早反复发起；放行 = A 权威 HP/有效敌人集合条件（含逃离/移除/召唤物清理等非死亡离场，不机械要求 `authorityHpDead`）+ B 本地死亡生命周期 `deathCompleted`（不依赖 Destroy）+ 无未终结 Pending）；**④ Reject 后表现分层**（接受 HP/血条一次回跳、不做不可逆回滚；纯视觉破段可先播、逻辑性破段副作用须权威确认；死亡链/胜利结算乐观阶段不启动）；**⑤ `DamageIntent` 本期不实现、不预留半成品协议枚举值**。
  - r52 未改：代码 0 改动、挂点仍 173、二进制仍 r48 `498923EE…`、zip 仍 r31；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）未动；BattleScope 竞态未修；未冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；下一步：对 v4 死亡链状态机短复审 → 通过后新开 `sync/hp-revision` 最小实现。
  - r51（**不改代码、不新增挂点、不改同步、不动诊断线与同步分支**）：HP revision 协议设计稿 **v3**（`docs/HP-REVISION-PROTOCOL-DESIGN.md`）——按 GPT 对 v2 的复审修订：**① Delta 重基语义分类**（`DamageEvents` 的 DeltaBatch 是原版 `TakeDamage` 后按段前后差算出的已结算差量，不是可重放意图；`Set` 可重基、`DeltaBatch` 在 `BaseRev < hostNextRev` 时 **`HpReject(RebaseUnsafe)`**，`BaseRev == hostNextRev` 须校验 `From` 与权威段值一致，未来 `DamageIntent` 才可主机重算）；**② 死亡/胜负延迟门控**（原版 `TakeDamage → CheckDeath → CommandEnemyDeath → EnemyDieStart`、`Character` 构造 `LogicTickEvent += CheckDeath`、插件 `CheckDeathIfDead` 都会在发 `ClientHpOp` 之前触发死亡；v3 在 `CharacterEnemy.CheckDeath`/`CommandEnemyDeath`/`CheckWinOrLose` 门控，客户端乐观归零只显示不死亡，`authorityDead` 由主机 `HpCommit` 全段 0 置位后各端各执行一次本地死亡链）；**③ 水位线/重连契约**（`Seq` 按 (peer,enemy) 连续只对实际发出 HP 操作递增；`PeerWatermark` 含 `HpCommit` 与 `HpReject` 终结；`PeerIncarnation` 防重连 OpId 冲突；opLog 淘汰后按 watermark 禁止重放、回 `HpSnapshot`）；**④ NetMsg 35–39 与独立 `HpSnapshot`**（不复用 `EnemyStateAction`；`HpSnapshot` 只清单怪 Pending）。
  - r51 未改：代码 0 改动、挂点仍 173、二进制仍 r48 `498923EE…`、zip 仍 r31；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）未动；BattleScope 竞态未修；未冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；下一步：评审 v3 §11 → 通过后新开 `sync/hp-revision` 做最小实现。
  - r50（**不改代码、不新增挂点、不改同步、不动诊断线与同步分支**）：HP revision 协议设计稿 **v2**（`docs/HP-REVISION-PROTOCOL-DESIGN.md`）——补全「请求—提交—确认—快照—重放」状态机：**EncounterEpoch**（主机分配，键 `(Epoch, EnemyId, Rev)`，每怪独立）、**Pending 层**（Authoritative State + Pending Local Operations；本地显示=Apply(auth,pending)；收到他人 commit 先更新 auth 再重放 Pending；GPT 的 Set7+Δ3 例子走查最终 7/7）、**OpId=(Peer,Seq)** 去重、**独立通道**（`ClientHpOp` 主机定向请求 → `HpCommit` 广播带 `ResultSections[]`；`HpReject`/`HpSnapshotRequest`/`HpSnapshot`；建议 `NetMsg` 35–39）、**baseRev 冲突规则**（`==` 直接应用、`<` 时 Delta/Set 主机重基、`>`/目标消失/越界/epoch 不匹配 → `HpReject` 回滚）、**快照**带 `HpEpoch`+每怪 `HpRev[]`+每 peer `PeerWatermark[]` 且 **HpRev 只门控 HP**（意图/状态沿用原判据）、**内部缩放/初始化纳入 revision**（`HostInternalHpUpdate` → `HpCommit{Internal}`；HP 与 rev 同边界读）、**ContentVersion 7→8**、`DICE_COOP_HPREV` 为主机决定的会话级模式；§11 列 8 个待评审问题、§12 测试计划。
  - r50 未改：代码 0 改动、挂点仍 173、二进制仍 r48 `498923EE…`、zip 仍 r31；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）未动；BattleScope 竞态未修；未冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；下一步：评审 v2 §11 → 通过后新开 `sync/hp-revision` 做最小实现。
  - r48 实测（`498923EE…`）：counter 轮（23:56:38–23:58:18，A 开探针/B 不开，各 2 胜；归档 `...-20270103-2356-r48-counter/`，A 686,453 B `4E1AB1A9…`、B 746,212 B `4D5F9485…`）`lifecycle_probe_counter_inject`（在回读之后）→ `lifecycle_probe_counter_verify` → `countered_start id=1` → `resolver_complete_no_finish countered=1` → `frame_closed terminal=resolver_countered`；A `unilease` 20/20、B 16/16；0 不一致。最终回归（23:58:40–00:01:15，探针全关；归档 `...-20270103-2358-r48-final/`，A 1,104,775 B `7143A67C…`、B 1,113,010 B `F4D0EB12…`）：`ResolutionTrace r48`、173 挂点、0 probe；A/B 各 3 胜；`unilease` A 31/31、B 19/19 全 completed；choose_session 9/9 与 8/8；unscoped 0/0；状态不一致 0/0、分叉 0/0。
  - r49（**不改代码、不新增挂点、不改同步、不扩展 ResolutionTrace**）：① 修正 r48 findings 标题时间 → `2027-01-02 23:56–2027-01-03 00:01`；② README 阅读指引 → 「架构定案看 §18–§23；最新诊断与实测看 §24–§37」；③ README/REVIEW-BRIEF/HANDOFF 顶部同步分支说明 → `sync/enemysync-scaling-fix`（行为修复基线 `b8799ae`；当前 HEAD `d879302` 仅同步注释，无行为变化）；④ 新增 `docs/HP-REVISION-PROTOCOL-DESIGN.md`（HP revision 协议设计稿：主机权威 revision 每怪一个、全量带 `HpRev[]`、kind 42 带 `Rev`、接收端按 `appliedRev` 判定、乐观操作规则、回退开关、待决问题；只设计不写实现）。
  - r49 未改：代码 0 改动、挂点仍 173、zip 仍 r31；BattleScope 竞态未修（设计稿是其协议化方向）；未冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup。
  - 上一个诊断构建（r47）：`B8A82F62…`，940,544 B，2027-01-02 23:32–23:39；`_isCountered` 逐级 BaseType + 回读、InBattleSeats/SameBattleAs 更正、BattleScope 竞态日志实证；141 tests passed。见 §36 与 findings 第十五次诊断。
  - 上一个诊断构建（r46）：`8457A042…`，939,520 B，2027-01-02 23:11–23:21；反制探针改为仅置 `_isCountered`、注释修正、BattleScope 分析；141 tests passed。见 §35 与 findings 第十四次诊断。
  - 上一个诊断构建（r45）：`F1D64191…`，939,520 B，2027-01-02 22:59–23:02；生命周期 P1 定向取样（反制 + Running-at-cleanup）、更正 r44 盘点口径；141 tests passed。见 §34 与 findings 第十三次诊断。
  - 上一个诊断构建（r44）：`CFCD0F06…`，936,960 B，2027-01-02 22:28–22:31；延迟回收边界单测 + 探针 D、P1 样本盘点；141 tests passed。见 §33 与 findings 第十二次诊断。
  - 上一个诊断构建（r43）：`96C0878E…`，933,888 B，2027-01-02 22:03–22:06；欠账模型严格 == / 存活数变化清账 / 超额 fail-closed、UniTask 自测入口（并发两 Lease + SetException）；127 tests passed。见 §32 与 findings 第十一次诊断。
  - 上一个诊断构建（r42）：`B3061972…`，925,184 B，2027-01-02 21:29–21:34；UniTask 终态「最内层 async 状态机帧」、`UniTaskLeaseDebt` 纯类 + 20 断言、EnemySync 修复拆出独立分支；`unilease_terminal` A89/89、B73/73。见 §31 与 findings 第十次诊断。
  - 上一个诊断构建（r41）：`C5F4ACF7…`，922,112 B，2027-01-02 21:07–21:12（r41final）；UniTask Lease 真实终态（`SetResult/SetException`）、choose-session 仅由 Submit 结束、来源优先级统一、`FillSections` 兜底；`unilease_terminal` A90/90、B46/46，unscoped 0。见 §30 与 findings 第九次诊断。
  - 上一个诊断构建（r40）：`78695217…`，917,504 B，2027-01-02 20:26–20:45（r40a–r40d 四轮）；async void 同类型重叠 fail-closed + 完成欠账、`Damage.DealDamage/AdjustDamage` 显式 UniTask 因果（token）、`SubmitChangeRNumber` choose-session 父链、`ApplyScalePayload` 二次 HP 广播同步修复（B 6 轮 `baseline_end hpProduced=0`）；r40d `unscoped=0`。见 §29 与 findings 第八次诊断。
  - 上一个诊断构建（r38）：`63A8909C…`，896,000 B，2027-01-02 00:10–00:27（r38a/r38b/r38c/r38d 四轮）；确认并排除远端 Control 应用在本地命令等待期间的误归（`origin=remoteControl`→unscoped）、定位 unscoped 写者为 `EnemySync.ApplyScalePayload`（难度缩放二次 HP 设值广播）、Trigger 栈身份核对 + AddTrigger Finalizer、CheckIsValid 全类型记录与终态三分类、诊断映射有界化（`_cmdRegs` 终态即移除，墓碑/摘要上限 128/64）。见 §27 与 findings 第六次诊断。
  - 上一个诊断构建（r37）：`6B8EE68B…`，886,272 B，2027-01-01 00:58–01:02；OperationScope 影子追踪（r37a/r37b 共 550 个 Scope 开始、548 闭合；B 端 14 个出牌 Scope 重现 Finish 后遗物 HP 归回原 Scope；B 端 4 条 unscoped 写入后来在 r38 定位为难度缩放应用）。见 §26 与 findings 第五次诊断。
  - 上一个诊断构建（r36）：`6954AFC1…`，871,424 B，2027-01-01 00:39–00:43；去掉 20 秒硬删帧、Finish/Resolve 对象身份关联、CommandFinished 按命令身份处理、清队两阶段确认、HP 四阶段/writer 租约；57 帧 0 误配，抓到 Finish 后 CommandTriggeredRelic 写 HP 反例（见 §25 与 findings 第四次诊断）。
  - 上一个非诊断完整包构建：`ED63BE93…`（第 31 轮，857…→847,360 B；含 HP 有序回退 Control、原子批动作 + 采样前 flush；已打进完整包）。诊断构建 `1C7B439D` / `1DFAAB04` / `17A282A4` / `60A3F534` / `6954AFC1` / `6B8EE68B` / `A01DBF54` / `24B5C69E` / `C8CFF54E` / `63A8909C` / `DF94F096` / `F10194A3` / `86382998` 都**没有进完整包**。
  - 第 28 轮 `2BC37EA7…`：HP 设值/单段变化量改走有序动作（验证发现单段有序仍会在多段伤害时错位，见 §22.3）
  - 第 26 轮 `6AE0A76D…`：倒下观战看牌库/图鉴的 UI 排队补丁（r26/r27 已跑，钩子安装成功但缺手动点击样本）
  - 第 24 轮 `7E07DD94…`：进战前 HP 设值+伤害变化量暂存回放（设值路径已在 r23/r26 实测，变化量路径尚未实测命中）、商店去保留金、LootClicker 每界面重置+15s 重试；见 §20
  - 第 23 轮 `A843F6F0…`：LootClicker 修复 + HP 设值暂存（双开 r23 已验证：33 次宝物动作 0 熔断、HP 设值暂存回放命中；伤害变化量暂存未含）
  - 第 21 轮 `D983C566…`：商店去掉保留金 8（双开 r21 两端自然金币购买成功）
  - 第 19 轮 `0E604302…`：选数原生兜底 + 至尊骰出牌预判 + DeathSync 判负修复实测验收，见 §19
  - 第 18 轮：DeathSync 判负前缀 + TurnGate DownWatchdog（`9CC0AC31…`，r18 只卡在骰子选数、未考到死亡；修复已在第 19 轮实测通过，见 §18/§19）
  - 第 12 轮（已验证）：职业机制决策（狂野/复仇/召唤/耗竭/保留/装载/建造）；见 §13
  - 第 11 轮（已验证）：职业机制决策（狂野/复仇/召唤/耗竭/保留/装载/建造）+ 战损/格挡估值；见 §12
  - 第 10 轮：CareerDiag 诊断 + UnityPy 本地化表见 §11
  - `Diceomancer.Coop.Core.dll` **144,384 B / `FB98BE8380BC4F548DFF0B3978C231CDBD367C61C03408F7F74E49C91E77A744`**（第 30 轮新增 `BeforeCheckpointSample` 事件，见 §23；Core 已变，两端与包内一致）
- **GitHub 仓库**：https://github.com/addsoup1124/DiceomancerCoop （账号 **addsoup1124**，id 304727122；不是重名的 `Addsoup`）。对交接时 main = `c18efba9a08731a30288a75a1686e0b76e8bf0d9`（提交作者/提交者均已是 `addsoup1124 <304727122+addsoup1124@users.noreply.github.com>`）。仓库只含我们自己的源码、tests、docs、7 张 UI PNG、第三方 `lib/LiteNetLib.dll`；**不含**游戏 DLL/反编译/本地化/日志/cfg/存档/zip。详见 §24.8。
- 最新 `843B…`（第 9 轮）已部署 A/B 并跑过 21:17–21:20 双开：规划器/目标/骰子血段决策均生效，规划出牌失败 0 次、状态分叉 0 次（详见 §10）；A/B 已关闭、A 配置已恢复。
  `ADBE…` 21:12–21:16 跑过（规划目标生效；骰子 Roll 估值当时有 bug 已修；B 侧规划失败 2 次已修）；`ABFA…` 20:54–20:58 跑过（规划器首次运行成功，见 §9.9）；
  `F386…` 只编译+79 tests，随后部署跑过 20:31–20:34 双开（发现复活后不恢复、CommandBattleOver 卡队列）；
  `ADF0…` / `F120…` 在 20:11–20:22 部署运行过；
  **更早的 20:12 版本实测：商店原生购买能成功**（日志“商店购买 relicSlots…/cardSlots…”，20:12 那版因价格读回 Collapsed 全是 -1 又变空，后已修）；
  `F386…` 包含复活恢复、BattleAbort 等队列、章节评分、原生商店购买、职业错开、骰子工具牌等改动，已部署验证过一部分；
  `2FB0…` 在 01:40–01:43 部署过（分路/同节点难度/商店修复未完成最终验证）；
  `CC55…` 在 01:10–01:17 跑过长测；
  `C35D…` 在 01:07–01:09 验证座位变化重发全量（残余一次不一致）；
  `7D0B…` 在 01:03–01:04 验证失败（血量不一致）；
  `7EAB…` 在 00:57–01:01 真双开验证过失败停手/不再复活；
  `485B…` 在 00:49–00:51 验证过快照门；
  79 tests passed。A/B 实例已正常关闭，A 配置已恢复。
- 当前完整包 `build\dist\DiceomancerCoop-0.4.6.36-full.zip` **已于第 31 轮重打**：1,184,455 B / zip SHA256 `240AA5F81A303E9CC3E4715DBC8F6E6819A7DDFEE433581CB20988C0689813FF`，内含插件 `ED63BE93…` + Core `FB98BE83…`；备份：`build/backups/DiceomancerCoop-0.4.6.36-full.pre-r31-20261231.zip`（第 29 轮包），更早见 §22.7 / §20.7。
  - **r32–r42 只加诊断（ResolutionTrace，默认关闭）；r40/r41 另含同步修复（`ApplyScalePayload`/`ScaleSections` 的抑制与 `_hpSeen` 时机、r41 补齐 `FillSections` 分支；已拆到 `sync/enemysync-scaling-fix` 分支 `b8799ae` 与 `docs/SYNC-FIX-REVIEW.md`），未重打 zip**；要出包需等架构改动落地并验证后再打（或单独把诊断开关一起打进包）。
- A 配置已恢复正常（`UseSteam=true / SteamMode=GameAppId`）；B 保持 LAN。
  下次测试若临时改 A，测试后仍要恢复 `build\tmp\dualtest-stage1-20261215\diceomancer.coop.cfg.A.before`。
- 长跑的两个 Diceomancer 进程已正常关闭；下次部署前仍应检查。

## 1. 用户最新要求

1. 自动玩家要像正常玩家一样打完整局，不只打第一场。
2. 战斗：尊重能量/法力颜色、合法目标、至尊骰紫色选数、自己回合结束、**所有人结束才进入下一回合**。
3. 奖励：战斗后决定抓哪张/是否跳过（目前已做“抓第一张”，还没做价值评分）。
4. 商店：考虑是否花钱；篝火：残血回血 / 血量够给骰子充能。
5. 敲牌、删牌：小游戏 `PickCardManager` 自动选牌 + 原生确认。
6. 至尊骰必须会用；但用户也提醒：能不用至尊骰、靠普通牌和能量转换打牌才是基本功。
7. 程序完成后可以考虑让它成为联机 mod 里的 AI 队友（一个人也能玩联机模式）——这是产品方向，暂未开工。

## 2. 本轮已改代码（文件/行为）

### `Diceomancer.Coop.Plugin/TurnGate.cs`
- **重要根因修复**：`Gate(...)` 的 `AllReady` 分支调用 `Release()` 后改为 `return false`。
  - 旧行为：最后一个点结束的人既走了原 `PlayerEndTurnMainPhase` / `Construct` 链路，又让
    `Release()` 里的 `SendEndTurnCommand` 再推进一次 → **同一回合结算两次**。
  - 实测客机多进一个回合、多抽一次牌；客户端 Turn=3、房主 Turn=2，之后双方互相丢弃
    “上一回合的 ready”，各自等待 → 结束回合永久卡住。
  - 修复后在 00:06 的测试里两端同一回合只结算一次，日志出现“P0/P1 全员已结束 → 本端结算本回合”，
    之后不再出现 Turn 号错位。**已真实验证。**

### `Diceomancer.Coop.Plugin/SelfTest.cs`
- `PlayOneCard()` 改为只读 `CardManager.cardHand`，不再把抽牌堆/弃牌堆当手牌。
- 需要敌人的普通牌先调用 `CardBase.SetCardTargetCharacter(enemy)` 选第一个敌人，再 `TryToUseCard`。
  - `CardManager.TryToUseCard` 的真实规则：`IsCardHasTargetOpponent && GetCardTargetCharacter()==null`
    会直接返回 false；这是之前“手牌都合法但打不出去”的根因，不是能量。
- 移除了错误的 `DICE_COOP_SKIP_CARD` 跳过牌实验（用户否决：会抛掉可转换能量的牌）。

### `Diceomancer.Coop.Plugin/AutoPilot.cs`
- `EndTurn()` 从 `BattleManager.Instance` **属性或字段**同时解析；旧代码只 `GetField`，
  而 Instance 是静态属性，导致结束回合静默返回 false。
- `EndTurn` 成功后 `_endTurnRequested` 防重入，等 `TurnGate.Waiting` 解除/2.5 秒冷却再继续。
- `TickLobby` 的测试环境变量：
  - `DICE_COOP_AUTOSTART=1`：房主两人到齐调用 `LobbyFlow.RequestStart()`，
    并调用 `CareerPicker.EnterSubGame(room,"Powers")` 打开职业选择。
- `AutoPilot.Init` 现在接受 `DICE_COOP_AUTO=force`（之前只接受 `1`，force 永远不启动）；
  有真人队友时 force 才继续，正常 `1` 仍然会为真人关闭。
- 自动选数（至尊骰紫色界面）：
  - 检测 `RollNumber.RollNumberManager.isInChoosingNumberMode`；
  - 遍历 `Combat.EnemyManager.GetAllEnemy()`；
  - 敌人是**分段血条** `CharacterEnemy.healthSections[i].rNumber`（不是 `HealthPointRNumber`）；
  - 选第一个可见血段，反射设置 `_highLightRNumber` / `_mouseDownRNumber`，再调用
    `ChosenARNumber()`；实际改数仍走游戏 `SubmitChangeRNumber`。
  - **已真实验证**：00:06 主机和客机都出现“选数：用敌方 HP RNumber 作为至尊骰目标”，
    随后牌结算、继续出牌、能正常结束回合。
- 战斗后不再 `Compare → Done` 结束，而是 `Compare → Travel` 继续下一格；
  `_travels/_lastNode/_sameNode/_playActs/_battleSeenAt` 重置。
- 自动玩家可以在战斗外处理：
  - `TryResolveRestChoice`：残血（HP*2<=MaxHP）选 `RestOptionHeal`，血量够选 `RestOptionChargeDice`，
    调原生 `OnPointerClick(null)`。**已编进旧长跑；真实到过篝火，但因角色 HP0 还执行，见下面问题。**
  - `TryResolveStoreChoice`：商店中先买遗物再看卡牌（保留 30 金，买不起就 `LeaveStore`）。
    **尚未在真实长跑里验证到商店。**
  - `TryResolveSmallGamePick`：遇到 `SmallGameUpgradeCard` / `SmallGameRemoveCard` 时，
    在 `PickCardManager` 里选第一张可用牌，再点小游戏的 `pickConfirmButton`。
    **尚未真实触发验证。**
- 新增 `IsGameOver()` 检查 `Utilities.GameManager.GetIsGameOver()`，
  以及 `DeathSync.SelfDown` 时立即 `SetStep(Step.Done)`；
  - 旧长跑中角色 Defeat/0 HP 后仍会出牌/放音效，因为 `InBattle()` 只看 `EnemyCount()>0`。
  - 这两条是最新构建 `718099D0…`，**尚未部署验证**。
- 新增 `TryConvertCardToMana()`：没有牌可出时候，如果
  `ManaConverter.CanCardBeConvertedIntoMana(card,false)` 为真（需要虚空法力且不是 Malady/Void-only），
  把手里最后一张非至尊骰牌交给 `CardManager.TryToExchangeCardToMana(card)` 转成法力颜色；
  每回合最多一次，随后重新评估出牌。
  - **尚未部署验证，也还没有真正的出牌价值排序。**

### `Diceomancer.Coop.Plugin/LootClicker.cs`
- 战斗奖励三张牌现在会先于 `LootPackages` 按钮处理，否则旧循环每轮都点包裹、永远抓不到牌。
- **重要**：自动抓牌改为调用 `CardBase.TryToAddToPlayerDeckAsLoot()`（私有原生入口），
  不再直接调用 `LootManager.ALootCardBeenTaken(card)`。
  - 旧错法跳过：`CardManager.AddCardToPlayerCards(this)`、`ownerShip=Player`、`SetCollider(false)`，
    会导致选牌后奖励牌**留在画面上**，且可能没真正加入牌组。
  - 这一步是 `LootClicker` 自己的错误，不是卡牌数据同步；`LootClicker` 只在 AutoPilot 开启时运行
    （`AutoPilot.Tick` 调用），所以人类纯手动联机不应走到这条代码。
  - **此修复尚未部署验证**；最新构建里的入口已改为原生 `TryToAddToPlayerDeckAsLoot`。

### 既有小改动（仍保留）
- `DICE_COOP_ALLOW_DIRECT=1` 时 Harmony 前缀 `SteamAPI.RestartAppIfNecessary` 返回 false，
  仅测试直启，不设变量不安装。
- `DICE_COOP_AUTO=force` 允许 AutoPilot 在本地双开有两个测试实例时继续。
- 测试用 `DICE_COOP_AUTOSTART=1` 打开职业、自动开局。

### 后续一批（在 `718099D0` 之后，最新 `8FC3…`）

- `AutoPilot.IsGameOver()/DeathSync.SelfDown` 停手、`TryConvertCardToMana()` 能量转换、
  `TryResolveSmallGamePick()` 敲牌/删牌、`TryResolveRestChoice()`、`TryResolveStoreChoice()`。
  这些在 `FC7805…` 的首轮运行时里已编译，但只有部分被执行到，仍需要逐项确认。
- `SelfTest.PlayOneCard()` 改为**候选评分层**：
  - 只遍历手牌；给目标牌设合法目标；用 `CardBase.CheckCanBePlayed(false)` 做可支付筛选；
  - 至尊骰 `Card_Dice` 只在最高血敌人 HP>4 时作为高优先动作；
  - 目标牌优先于非目标牌，同分低费优先（极简规则，还没有伤害/格挡/意图估值）；
  - 失败时不盲出，交给 AutoPilot 的转换/结束回合层。
- `SharedWorldSample` 临时改为只比较 `SnapshotHpForCheck()`（敌人编号、当前血量、上限），
  **暂不比较意图**。原因是 `FC7805` 运行时主机看到意图 1 条、客机 2 条，触发
  “状态分叉”并停止同步；而 `EnemySync` 对结构不同的意图本来就有
  “条件意图触发后消失，属正常，按口径不动它”的例外分支。
  - 这是**临时避免误报**，不是最终设计。用户确认：**敌人本体全部是共享的（不是每人一份）**；`SnapHpForCheck` 只临时把意图从校验里拿掉。用户最新倾向是：意图应作为共享动作契约，
    包含“目标座位（作用于谁）”、来源座位、特殊意图参数，由房主权威；
    否则当前 `EnemySync` 的“结构相同就同步、不同就不动”是混合策略，长期有风险。
  - 若要完成同步：需要把意图变化纳入全局动作序/房主权威快照、序列化特殊意图参数、
    定好“共享敌人唯一意图 + 效果目标座位”模型（敌人不按玩家分份，只有效果指向座位），再恢复 checksum 对意图的校验。
    不能只把 checksum 改回去而不管实际同步。
- 路线规划（新增 `AutoPilot.ChooseRouteNode` 等，已编译未运行验证）：
  - 在游戏 `GetNeighbourMapNodesForMapNode` / `MapNode.node.GetNextNodeList` 图上做逐层 BFS；
  - 已访问节点可作中转（允许回走），未访问节点作为目标；
  - 紫雾：`MapNode.nodeCorruptionStatus == Corrupted` 且 `Node.ignorePurpleMist == false`
    视为不可进入；`CorruptInNextStep` 扣分，`ignorePurpleMist` 豁免；
  - 目标分：ChapterTransition/Boss > Treasure/Upgrade/RemoveCard > 残血 RestPoint /
    钱多 Store > Elite/Enemy > Mystery；最后退回 `attainable` 节点选择；
  - **已知缺口**：`TravelOnce` 在“没有 neighbours”的早期时序仍走旧的 `FindAttainable`，
    没有跑新规划；普通 neighbours 分支才调用 `ChooseRouteNode`；
  - 紫雾是否两端相同尚未确认（旧 `SharedWorldSample` 注释说紫雾是本地、2026-10-23 已退役）；
    如果各端雾/已访问不同，路线必须由房主广播或在同一共享状态上决定，否则两端会走不同路线。
- 当前未验证的测试日志已归档到
  `build/incoming/fullauto-0.4.6.36-20261216-0015-decision/`；
  该轮决策出牌/能量转换确实运行，但奖励抓牌被两端选了不同牌、意图数量差异触发了误报分叉。

### 最新一轮验证（`B43E…`，00:44–00:47，证据 `build/incoming/fullauto-0.4.6.36-20261216-0044-choice/`）

- 路线：`Enemy → Upgrade → Enemy → Mystery → RemoveCard → Mystery → Store → Enemy`，紫雾均 Clean；
  00:46:45 出现“已进战斗，等队友到同一场再开始：1/2 人”，说明进战前等待队友的门已生效。
- 奖励：`决策抓牌：WildMight（牌质 120，牌库 10）`、`ScorchedEarth（120，牌库 11）`、
  `CounterHelix（220，牌库 13）`；没遇到“牌库 ≥18 且最高牌质 <100”的跳过低品质奖励分支。
- 升级小游戏：先选 `WildMight（牌质 120）`，第二轮选 `StoneAxe（牌质 10）`，两次确认后退出；
  删牌小游戏：连续两轮选牌质最低的 `StoneAxe（10）`，两次确认后退出，余钱 5→0。
  - 说明“按顺序选第一张”的代码局限已改掉；现在是牌质分数决策。
  - “付不起费用 → 拒绝本轮”已用 `PickCostRNumber.GetStableIntNumber()` 对比钱包实现，
    去掉了 `_nextSmallGameUnpaidCheckAt` 的 2 秒超时；这一轮钱够用，未触发拒绝分支。
- 商店：钱 0 时选择离开；尚未在钱足够时验证实际购买。
- 通用选牌（战斗内“改装”/Mystery 选牌）：此前 00:36 轮已验证 `通用选牌：Upto 目标 1 → 提交`，
  不再卡在 PickCardManager；这一轮 Mystery 也通过。
- 遗物：`LootClicker` 已改为先处理已展开的 `LootRelicOption`，再点 `LootPackages`；
  且 `_gaveUp` 在新的 Loot 界面会复位。**遗物重排修复本轮未实际触发，仍需一个遗物奖励样本。**
- **仍未解决**：00:45:22–00:45:24、00:45:58–00:45:59 仍有真实校验不一致：
  `本地 敌=1:17/40` vs `对方 敌=1:21/40`，随后 `5/40` vs `9/40`，`37/60` vs `41/60`
  （固定差 4 血）。这不是意图/分场/奖励 UI，是**伤害事件在动作序或采样时点上的漏/迟**。
  需要继续抓动作号、`DamageEvents` 的广播/应用顺序与 `GameStateSampler` 采样时点。

### 快照时序修复后的验证（`485B…`，00:49–00:51，证据 `build/incoming/fullauto-0.4.6.36-20261216-0049-snapshotgate/`）

- 根因已从对照日志确认：主机在 StoneAxe 伤害尚未结算时广播了旧全量 `0,21/40`；
  客机本地刚把血算到 `0,17/40`，收到旧全量后覆盖回 `21`，此后双方固定差 4 血。
- 修复：`EnemySync.Tick` 的房主全量广播前检查 `CmdBusy() || CommandSync.ApplyingRemote`，
  命令/远端效果结算中不发快照；等命令空闲后再发当前快照。没有改伤害公式或决策。
- 结果：110 秒双开覆盖三场战斗、升级、抓牌、多次“等队友到同一场再开始”；
  **两份日志 `状态不一致/状态分叉/[ERROR]/Exception` 计数都是 0**；79 tests passed。
- 本轮升级决策日志：`ScorchedEarth（牌质 120）` 然后 `StoneAxe（牌质 10）`；
  抓牌 `ScorchedEarth（120）/FastForward（120）`；没有出现固定 4 血差。
- 仍未覆盖：遗物奖励样本、商店有钱时购买、篝火回血/充能、失败/结算停手、完整通关，
  以及用户提出的“用胜率经验/遥测改进决策层”尚未开始。

### 失败后又被自动复活（`7EAB…` 修复，证据 `build/incoming/fullauto-0.4.6.36-20261216-0053-deathrevivebug/`）

- 现象：P0 先倒下；P1 还剩 6 HP；随后 P1 归零触发失败。约 1 秒后 P0 又出现
  `战斗结束，自动复活 25 / 50`、`被队友在篝火 复活`，UI 上出现“一机有血但游戏结束”。
- 根因：`BattleScope.AliveIn(battleId)` **固定把倒下的自己算 1**。
  倒下瞬间的调用点减了 1，但 `DeathSync.Tick` 自动复活分支和 `RecheckCompany` 没减，
  于是 `aliveNow=1` 永远成立；`StillInBattle==0` 时便误以为“队友打赢了”，在失败后复活自己。
- 修复：这两处都改为 `AliveIn(...) - 1`（下限 0）；`ReviveSelf(want, "战斗结束自动复活")`
  使用明确原因。`GameOverPrefix` 的 `AllDown()`/TeammateAlive 逻辑未改。
- **已验证**：`7EAB…` 的 00:57–01:01 双开中，01:00:04 两边先后记录
  `全员倒下`、`检测到游戏结束/结算，停止自动出牌`；此后 1 分钟没有再出现
  `战斗结束自动复活` / `被队友在篝火复活`。证据：
  `build/incoming/fullauto-0.4.6.36-20261216-0057-revivefix/`。
- **残余（未解决）**：同一轮 00:58:17 / 00:59:01 仍有敌人血量不一致
  `14/40 vs 18/40`、`28/40 vs 34/40`（固定 4/6 血差）。这说明
  `485B` 的“命令忙时不发全量快照”门还不够——仍存在旧快照/事件跨过空闲窗口或
  全量快照未带版本。下一轮必须继续查并证明修掉，不能宣称网络同步完成。

### 稳定状态发送尝试（`7D0B…`，01:03–01:04，证据 `build/incoming/fullauto-0.4.6.36-20261216-0103-stablesnapshot/`）

- 改了 `EnemySync.Tick`：敌人全量签名要连续两次 0.25s 轮询都相同才发送，避免读到
  “自己的伤害已应用、远端伤害还没应用”的中间态（16.480 读到 18、16.496 变成 14）。
- 120 秒双开后 **仍然失败**：同一局出现
  `本地 24/40 vs 对方 40/40`（刚进战）、`47/60 vs 40/60`、`33/60 vs 29/60`。
- 结论：问题不只在全量快照的旧值覆盖；**进战后主机在客机尚未完成敌方初始对齐/清空旧快照前
  就开始出牌**，需要显式的进战对齐完成屏障（或带版本/确认的敌人状态协议），不能再靠时间窗。
  证据日志与死亡修复证据分开归档。

### 同场座位变化重发（`C35D…`，01:07–01:09，证据 `build/incoming/fullauto-0.4.6.36-20261216-0107-seatresend/`）

- 新增：房主 `EnemySync.Tick` 检测 `BattleScope.InBattleSeats()` 的座位集合变化；有客机加入/离开时
  清空 `_lastSent`，下一轮强制重发敌人全量。日志实际出现
  `同场座位变化（0,1）→ 下一轮重发敌人全量`，并覆盖三场战斗的开战。
- 结果：先前反复出现的 `24/40 vs 40/40` 满血覆盖不再出现；110 秒双开中仅剩一次
  `01:08:48 @动作 #39：本地 敌=1:21/40 vs 对方 敌=1:15/40`。已大幅减少，但**还不能宣称修完**。
- 79 tests passed；本轮仍未覆盖遗物、商店有钱购买、篝火、完整通关。

### 商店策略与死亡停手验证（`CC55…`，01:10–01:12，证据 `build/incoming/fullauto-0.4.6.36-20261216-0110-shopspend/`）

- 测试自动玩家的商店策略改为：保留 8 金（仅测试用，不是正式游戏行为）；钱 ≥10 时商店评分提高、
  钱 ≥25 时商店优先；卡牌槽只买牌质分 ≥100 的牌，遗物优先；买完/没有值得买的就离开。
  - 用户质疑“替程序保留金币”：已确认这只是 AutoPilot 的测试策略，正常游玩不启用。
  - 这轮 200 秒内没走到收银；仍未拿到 `商店购买` 的运行时日志。
- 死亡停手再次验证：客机 01:12:02 达到 `HP 0/50`，记录“本地角色倒下了（同场还有 1 个队友活着）”
  并停止自动出牌；主机当时 27/50，独自继续，01:12:22 主机归零，随后两端都记录全员倒下并停止。
  **“某一台不打牌”是它已经死了，不是漏决策。**
- 这轮日志未见新的 `状态不一致/状态分叉`（以归档文件为准）；仍未覆盖遗物、商店实际购买、篝火、
  完整通关，以及用户提出的胜率经验层。

### 长测补齐：遗物、商店到访、全灭（`CC55…`，01:15–01:17）

- 证据：`build/incoming/fullauto-0.4.6.36-20261216-0115-longrun/`。
- 01:17:27 两端均记录 `拿起第 1 件宝物`：**遗物重排修复已真实验证**；
  之后继续走到 EliteEnemy。
- 01:16:24 路线到过 `Store`（钱 5），执行了 `商店：没有要买的东西，离开（余钱 5）`；
  但**没有出现 `商店购买`**，有钱时真实购买仍未验证。
- 01:17:50 全员倒下，两端都进入原生失败并停止自动出牌；失败后再无自动复活。
- 仍未覆盖：商店实际购买、篝火回血/充能、通关胜利；用户提出的胜率经验层也没开始。
- **联机残余**：本轮 01:16:34 `@#29`、01:16:59 `@#44/#45` 再次出现状态下一致并触发一次
  `状态分叉`。这说明“等队友/重发座位变化”还不能消除全部血量覆盖，需要显式版本/order key
  才能从根本上保证。当前最新构建仍是 `CC55…`，79 tests passed；实例已关闭、A 配置已恢复。

### 用户追加：分路后不做/怪物双倍/商店有钱不买（`2FB0…`，未最终验证）

- 01:40–01:43 证据：`build/incoming/fullauto-0.4.6.36-20261216-0140-split-store/`。
- 已改：
  - `AutoPilot.TickWaitBattle`：从“等 roster 全员”改为只等**同节点**队友
    （`BattleScope.PlayersHere() > 1` 且 `CountWithMe < PlayersHere()`）；不同路线不再互等。
  - `EnemySync.DifficultyPeople`：从 `max(同节点, 房间)` 改为**同节点人数**，
    两个人分处不同节点时各自按 1 人难度，不再继承 ×2。
  - 商店：去掉卡牌品质过滤；价格读 `GetStableIntNumber`；`_storeItemCounter==0`
    （`StoreInitialize.ShowGoods` 尚未生成商品）时等待，不立即离开；离开前输出槽位诊断。
  - 测试专用 `DICE_COOP_TEST_GOLD`：每次路线规划前用当前 `MoneyManager.SetMoney` 重设；
    仅测试环境变量，正常游玩不启用。
- 验证现状：
  - 主机带 100 金时，路线确实选了 `Store`（01:36:47，`评分=460`），但当时仍是旧构建且
    `商店：没有要买的东西，离开（余钱 100）`；随后已按上面修改，**还没有测到新的成功购买日志**。
  - 主机带 100 金、客机只在部分节点加金的运行里曾出现路线分歧（主机 Store / 客机 Upgrade），
    但随后又汇合；没拿到“不同节点同时战斗各自继续”的完整样本，且分路初期的残余不一致仍在。
  - 最新 130 秒运行在节点 8003 卡住：`[地图] 命令队列已经忙了 20 秒以上（0 条）`，
    没有到商店，因此商店购买诊断也没有打印；此卡死需单独排查。
  - 联机校验仍偶发 `状态不一致/状态分叉`（01:41:41 `@#29` 等）；未根治。
- 79 tests passed；用户实例已关闭、A 配置已恢复。下一步优先级：
  1. 先查地图节点 `命令队列已经忙了 20 秒以上（0 条）`；
  2. 用成功进入的商店样本确认购买（诊断会给出 `X`/价格/TryToBuy）；
  3. 复测分路独立战斗与同节点难度；再给敌人状态加显式版本/order key。

### 2026-12-16 晚：决策层转向 + 联机新 bug（源码 F386…，编译通过，待部署验证）

#### 已改（待验证）
- **路线进度分区**（AutoPilot.RouteNodeScore / ChooseRouteNode / CurrentChapterIndex）：
  章节权重 1000000 + 深度权重 10000，节点类型分只作细分；章节从
  WorldManager.loadedChapter/currentGeneratedChapterMap.chapterMapName 读取（CommandSync.ChapterFromWorld 同款），
  深度读 Node.depth→parentSection.depth→nodeID.sectionIndex。BFS 改为全图搜索最深可达节点。
- **战斗出牌**（SelfTest.PlayOneCard）：至尊骰不参与普通牌评分枚举；普通牌用游戏
  GetCardDamageDamagePreviewPackage 的 MaxDamage 做真实伤害估值（伤害*10+目标60/非目标50-费用*10）。
  新增 AutoPilot.TryPlayUtilityDice：普通牌打不出时单独用至尊骰（仍走原生 TryToUseCard、选数照旧）。
- **测试职业错开**：DICE_COOP_AUTO=force 时客机走 CareerPicker.Fill，不复制房主三色；
  Fill 里客机从颜色列表末尾取，主客不同组合；正常联机仍跟房主。
- **移除测试加金** DICE_COOP_TEST_GOLD / TestTopUpGold。商店保留 8 金仍然是测试策略。
- **商店原生购买**（TryResolveStoreChoice）：分别调用 CardBase.TryToBuyCard / RelicHolder.TryToBuyRelic
  原生入口（含 AddCardToPlayerCards/SetCollider(false)/TryAddRelicToPlayer），取代只扣钱的 TryToBuyItem；
  价格用 GetStableIntNumber，价格未就绪先等（12 次*0.3s），离开前打印诊断。
- **倒地篝火全灰**（RestHooks）：ApplyDownedState 用 SelfDown/_downedView 判定，
  给原生选项加 CanvasGroup alpha=0.35/interactable=false，Tick 每帧落实；另给
  RestOptionHeal/RestOptionChargeDice.OnPointerClick 挂前缀，倒地时直接拒绝。
- **难度包串场**（EnemySync）：房主本节点只有 1 人时直接不发难度包；
  客机在不同节点的战斗中直接拒收；ScaleClientPump 对过期节点包直接丢弃。
- **回合/命令**：EnergySync 中 CommandConvertCardToMana 改为不同步（私有状态），不再刷警告。
- **倒地后恢复自动流程**（AutoPilot）：新增 _stoppedByDown；因倒地进 Done 的，复活后回 Travel 或 WaitBattle。
- **独自倒下拆战斗等队列空闲**（BattleAbort.Tick）：CmdBusy 时不 Abort，避免打断 CommandBattleOver 的异步链。

#### 实测证据（20:11–20:22，证据 build/incoming/fullauto-0.4.6.36-20261216-2011-revive-not-resumed/）
- 商店真实购买已修通：运行确认原生入口加分 3 遗物 6 卡（19:39:18-29）；但 20:12 的版本因价格读回 Collapsed 全是 -1 又变空，已修。
- **打赢没选奖励**：主机 20:14:40 自动复活 25/50 后 20:14:41 进入领奖界面（阶段=领奖，宝物界面=1），
  AutoPilot 已因倒地置 Done 不恢复，一直没人点奖励。→ 本轮已加 _stoppedByDown 恢复（待验证）。
- **有一方死了另一方不动**：客机 20:15:46 独自倒下，20:15:48 BattleAbort 调 LeaveBattle，
  CommandBattleOver 永久卡在队列（命令队列已经忙了 20 秒以上，重复到 20:22，命令忙=1）。
  → 本轮给 BattleAbort.Tick 加 CmdBusy 等待（待验证）。
- **不在同一节点**：主机停在 9000 的领奖界面，客机走到 9004 独自战斗；属连锁结果。
- **分路后客机仍套难度包**：19:40 主机 1 人战斗发出的难度包被另一场战斗的客机连续应用 4 次，
  触发回执 3 次不符放弃。→ 本轮已加同节点/同战斗过滤（待验证）。
- **职业已错开**：20:12 双开日志，A 用 StoneAxe/Javelin，B 用 Strike/Block/PipeGun；骰子工具牌日志出现。
- **章节读取失败**：20:12 日志 章节=-1（MapManager.currentChapter 读不到），已换成 WorldManager 读法（待验证）。
- 联机残余：20:13:01 @#28/#29 仍有 5/60 vs 8/60 的状态不一致并触发一次状态分叉；未根治。

#### 用户设计口径（继续推进）
- 决策层倾向：路线要按三张图明确分区、越靠近终点分越高，第二章第二三个节点不能低于第一章末尾。
- 选牌等胜率会积累；单局战斗出牌另走一种方式：枚举最优解**不含骰子**，骰子仍要用（单独工具牌），
  不把骰子分支放进穷举。


## 8. 联机意图 / 负面状态的用户口径（2026-12-16 追加）

- **敌人本体全部共享**：一份敌人、血量、分段、位置、状态、意图；不存在“每个玩家一份敌人”。
  需要区分的只是**效果的目标座位**（P0 / P1 / 全体 / 来源自己），不是敌人对象。
- 意图不应只被当成“游戏 AI 的预览”或普通攻击：它是共享动作契约，
  至少要有敌人战斗 ID、槽位、行动类型/资源、参数、**目标座位**、来源座位、回合/修订号。
  玩家出牌造成的意图变化应走全局动作序/房主权威，不能各端本地改共享意图。
- **特殊意图是特殊机制**，区别于普通进攻：条件触发、持续效果、目标选择、反制方式、
  多人乐趣/平衡都属于联机 mod 要考虑的问题；**不是只按人数乘条件触发数值**。
  应分类处理（普通攻击 / 单体·多体特殊目标 / 条件触发 / 环境·增益减益 / 召唤·持续），
  每类单独规定目标集合、触发评估、上限/预算/反制，再谈数值平衡。
- **用户之前故意没有同步怪物的负面状态叠层数值，只同步了血量**：
  因为全队负面状态叠加会显著降低难度、破坏平衡；这是有意的难度取舍，不是简单漏同步。
  - 若保留这个设计：共享血量是全局；负面状态/由此派生的伤害计算要按座位/行动端归属，
    行动端把**已算出的结果**（伤害绝对值、设值、状态获得等）送进权威序列，
    不能让两端拿着不同的本地负面状态各自重算同一结果。
  - 特殊意图若依赖负面状态触发，必须明确是“共享条件”还是“按座位分别评估”；
    这是意图共享范围的一部分，不能先写一个全局意图、再让本地状态决定它是否消失。
  - 平衡上优先考虑每座位上限、非叠加上限、行动预算、条件/冷却/反制、共享血量缩放等，
    不要简单把特殊意图的条件数值乘人数。

## 3. 已真实验证（证据）

### 3.1 长跑（旧 DLL `D724…`，00:09–00:12）
- 命令：A=host、B=client，LAN，`DICE_COOP_AUTO=force`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、
  `DICE_COOP_AUTOSTART=1`、`DICE_COOP_PLAY=2`、`SAVE_TAG=STAGE1A16/B16`。
- A/B 自动开局、选职业、进图。
- 第一场战斗：A 出牌 6 次/B 6 次，结束回合一次，正常胜利。
- 双方都抓到第一张奖励 `Instinct`，随后 `Compare → Travel`，进入第二场战斗（节点 5:4/9:4），
  说明 **TurnGate 修复后可以连续两场**、奖励界面不再是每轮硬点 `LootPackages`。
- 第二场打至角色倒下，之后出现 **Defeat 结算/0 HP**；旧 DLL 尚未有 GameOver/SelfDown 停手，
  所以用户观察到 Defeat 后仍出牌/有动作音效。
- 主机日志在 00:12:34 还出现 `篝火选择：RestOptionHeal（HP 0/37，残血优先回血）`，
  说明旧构建在已倒下的情况下仍会处理篝火；最新 `DeathSync.SelfDown` 停手就是为这个。
- 该轮证据已归档：`build/incoming/fullauto-0.4.6.36-20261216-0009-longrun/`
  （A-host.log、B-client.log）。

### 3.2 较早验证（同 Stage 1）
- 编译 0 error；最新 `718099D0` 构建后测试 **79 passed / 0 failed**。
- UI 修复 `IsDownState`：本地双开主菜单 P1 显示 0/0，不再显示“已倒下”。
- 至尊骰紫色界面：已在 00:06 测试中由 AutoPilot 自动选敌方血段，游戏继续结算。
- TurnGate 修复：00:06 后两端同一回合只推进一次，不再各自等待。

## 4. 明确尚未验证 / 未做

- 最新 `718099D0…` 动态部署后的测试：奖励卡原生入口、GameOver/SelfDown 停手、能量转换、
  小游戏升级/删除、商店购买、篝火充能、`Compare → Travel` 后多场连续、真实对局同步摘要。
- **出牌策略仍很初级**：`SelfTest.PlayOneCard` 目前按手牌顺序选第一张游戏判定可出的牌；
  没有伤害/格挡/费用/敌人意图/卡牌价值评分。用户已明确不满“只是能出就出”。
  能量转换仅加了一个最低限度的“有虚空法力时转一张非至尊骰牌”的回退。
- 手动纯联机奖励卡卡住尚未单独复现；目前代码证据指向 `LootClicker`（只在 AutoPilot 时运行）
  旧错误入口。若人类手动联机仍卡，需要抓同一时刻两端 `[Coop][宝物]`/卡牌数据同步日志，
  再判断是否是 `DeckSync`/奖励数据同步问题。
- 三人及以上、Steam 真跨机、Range/NACK 真实时序、旧 epoch、`CoopSave` ContentVersion 7 兼容。
- 最新 zip 未重打；`VERSION.txt` 与 docs 还引用旧 `2E6F…/C0C7…`。
- 用户提出的“做成联机 mod 的 AI 队友”尚未开始；未来可把 AutoPilot 抽成可选 bot 席位。

## 5. 参考（用户要求找的 STS2 自动打牌 mod）

- **SpireAdvisor — AI 决策顾问 & 自动打牌**：Steam 创意工坊 ID `3845124339`，应用 2868840；
  作者 Dianava；GitHub `YuuLuo/spire-advisor`。
  - 设计：公开局面只读、实时策略估值；自动出牌走游戏正常 UI 入口；带 `CardSelect` 防卡死、
    失败/重试/冷却；可选 F10 自动爬塔。它是学出来的模型（SpireNet），不是简单的 TryUse 循环。
  - 参考链接：https://github.com/YuuLuo/spire-advisor ，
    创意工坊搜索页 https://steamcommunity.com/app/2868840/workshop 。
  - 另有 `CharTyr/STS2-Agent`（状态/动作暴露 + MCP，带 3 次失败熔断）。
- 我们的方向不是照搬模型，而是先做确定性规则：
  只读当前手牌/能量/敌人/意图 → 枚举合法动作（含结束回合）→ 评分选一张 → 处理目标/选数 →
  失败熔断，之后才考虑接入模型或外部 AI。

## 6. 下一轮建议（按优先级）

1. 关掉残留进程；恢复 A 配置；用最新 `718099D0` 部署 A/B，重跑：
   至少确认「抓奖励牌后卡确实进牌组+界面消失」「Defeat 后无动作/无音效」「能量转换日志」。
2. 加出牌 AI：基于敌人血量/意图、手牌费用和卡牌类型评分；先确保能打满伤害并留防御，
   再把奖励第一张改为按同样分数挑选（或低质量就跳过）。
3. 观察真实商店/篝火/小游戏节点；目前这些代码只有静态编译通过，没有真实样本。
4. 归档日志/截图，重打 0.4.6.36 包，更新 `VERSION.txt` 与 docs 的插件/包 SHA。
5. 全部验证后再考虑把 AutoPilot 作为联机 mod 的可选 AI 队友，而不是现在改正常房间逻辑。

## 7. 编译 / 测试命令（绝对路径）

```powershell
dotnet build D:\deepseek-harness\default-workspace\diceomancer-coop\build\baseline\0.4.6-src\Diceomancer.Coop.Plugin\Diceomancer.Coop.Plugin.csproj -c Release -p:GameDir="D:\SteamLibrary\steamapps\common\DICEOMANCER" -p:BEPINEX_CORE_DIR="D:\deepseek-harness\default-workspace\diceomancer-coop\build\incoming\bepinex-5.4.23.6\extracted\BepInEx\core" --nologo -v:minimal
dotnet run --project D:\deepseek-harness\default-workspace\diceomancer-coop\build\tests\0.4.6.34\Diceomancer.Coop.Tests.csproj -c Release --nologo
```

测试部署步：关闭 Diceomancer → 复制 Release 的 `DiceomancerCoop.dll` 与 `Diceomancer.Coop.Core.dll`
到 A/B 的 `BepInEx\plugins\DiceomancerCoop\` → 校验两端 SHA → A 目录设置 LAN 配置 →
清空 A/B 的 `BepInEx\DiceomancerCoop.*.log` → 启动 A(host)，16 秒后 B(client)。
测试结束必须恢复 A 的 Steam 配置并正常关闭两个实例。

## 9. 2026-12-16 夜场追加（20:10–21:00）：决策层转向 + 联机 bug 清单（最新 ABFA…）

### 9.1 用户最新口径 / 需求（按时间顺序，务必按此继续）
1. **决策层转向**：要按“三张图明确分区”的路线评分，越靠近终点分越高，第二章第二三个节点不能低于第一章末尾。选牌等胜率会累积；单局战斗出牌另走一种方式。
2. **骰子处理**：穷举最优解**不含骰子**（骰子选数分支太复杂），但骰子仍要用——作为独立工具牌，不把骰子放进穷举。
3. **能量转换必须进决策**：不能“无牌可出了才转换”，而是把“出牌”和“能量转换”都作为枚举里的动作，算整回合最大价值序列（当前已实现回合内 DFS 联合规划，见 9.2）。
4. **职业机制不同要纳入决策**（新，未做）：不同职业的机制有区别，出牌/选牌/路线决策都要能区分职业。
5. **至尊骰选血条要作决策**（新，未做）：现在永远选“最右边可见血段”，即使那段只剩 1 血也改它；应该评估改哪段最合适（详见 9.4）。
6. **打哪只怪 / 减战损估计要进决策层**（新，未完整做）：不只是自己打多少输出，还要估计减少战损、目标选择（详见 9.5）。
7. **测试职业要错开**（已做）：每次野蛮人→同一随机数→同一条路→出牌一致；现双开测试时引擎按座位取不同颜色组合。
8. **去掉测试加金**（已移除 DICE_COOP_TEST_GOLD/TestTopUpGold）；之前加 100 金只为覆盖商店购买。
9. **商店买完卡要消失**（已改原生入口）；用户报“商店卡牌卡在屏幕上，界面还是卡的”。
10. **不要把测试窗口改大小**：用户要“错开点，偶尔看效果”；但**改窗口大小会导致部分内容显示不出**——现在 A 在 (0,0) 1298x765、B 在 (622,315) 1298x765（原始大小，只挪位置，A 左上/B 右下）。
11. **确认**：一起死了直接结算是对的，不要改死亡终局；一方死了另一方继续打（已做，但见 9.3 残余）。

### 9.2 已实现并编译进 ABFA…
- **回合内联合规划器** SelfTest.PlanAndAct（+ AutoPilot.TickPlay 调用它，替换了旧的 PlayOneCard+TryConvertCardToMana 顺序）：
  - 状态 = 手牌集合(mask) + 依色法力池计数（6 色）；动作 = 打一张可支付的牌（按费用颜色回溯匹配 ManaCost.GetColorEs()）或把一张可转换手牌转成它提供的颜色（消耗一枚 Void，CanCardBeConvertedIntoMana / GetPossibleColorEs）；收益 = 伤害估计*10 + 目标/非目标分 - 费用*10；DFS 记忆化，预算 20000 节点。
  - 行动选择：先看是否有“直接出牌”能达到总收益最优；否则看是否有“转换”能达到最优；然后执行（TryToUseCard / TryToExchangeCardToMana）。
  - 日志：[Coop][自驾] 规划出牌：X（整回合总收益 N，已把能量转换纳入枚举） / 规划转换能量：把「X」转为 绿色（为整回合最优序列服务，总收益 N） / 规划出牌执行未成功。
  - 已有实测日志证明它在跑；**但出现了多次“规划出牌执行未成功”**：可能是 TryToUseCard 需要先选目标/先设 SetCardTargetCharacter（规划器里已按敌方最低血设定目标），或 GetMethod("TryToUseCard", Any) 私有方法签名，或费用判定与真实 CheckCanBePlayed 不一致，需要查。
  - **未做**：转移目标/不同职业机制、格挡/减战损价值、敌人意图、目标选择策略、骰子选血条最优——目前所有牌按同一套伤害分。
- **骰子工具牌**：AutoPilot.TryPlayUtilityDice，当规划器无可执行动作时才用；SelfTest.PlayOneCard 已跳过至尊骰。
- **路线评分**：AutoPilot.RouteNodeScore 改为章节权重 1000000 + 深度 10000 + 节点类型分；CurrentChapterIndex() 读 WorldManager.loadedChapter/currentGeneratedChapterMap.chapterMapName（成功读出 章节=1）；NodeDepthOf 读 Node.depth→parentSection.depth→nodeID.sectionIndex；ChooseRouteNode 改为全图 BFS 取最深可达节点。日志已见 目标 ChapterTransition，章节=1，深度=4。
  - 注意：第一章是 Prologue(0)/TheWorldBetween(1)/ChapterPlain(2)，三张正式图的映射为 Plain→1, Forest→2, City→3；若 chapterMapName 实际返回 1/2/3 需再核对 ChapterMapName 枚举值（当前 mapping 用 2/3/4/6，与日志 章节=1 相符：1 = TheWorldBetween）。
- **职业错开**：AutoPilot.TickCareerFill 在 DICE_COOP_AUTO=force 时客机也走 CareerPicker.Fill（不再 FillWith(HostColors)）；CareerPicker.Fill 在 force 模式下客机从颜色列表末尾取。实测 A 用 StoneAxe/Javelin，B 用 Strike/Block/PipeGun。
- **商店原生购买** TryResolveStoreChoice：卡走 CardBase.TryToBuyCard、遗物走 RelicHolder.TryToBuyRelic（含 AddCardToPlayerCards/SetCollider(false)/TryAddRelicToPlayer）；价格读 GetStableIntNumber（GetCollapsedNumber 读回 int 全是 -1）；StoreInitialize 未完成（_storeItemCounter==0）或价格未就绪先等，不立即离开；诊断日志 商店：没有要买的东西，离开（余钱 X，诊断 relicSlots=3[… ] cardSlots=6[…] ，TryToBuy=True）。
- **倒地篝火全灰** RestHooks：ApplyDownedState 按 SelfDown || _downedView；加 CanvasGroup alpha 0.35/interactable false；Tick 每帧落实；给 RestOptionHeal/RestOptionChargeDice.OnPointerClick 加前缀，倒地时直接 false。用户截图确认灰显生效。
- **难度包只发同节点** EnemySync：房主本节点 people<=1 时不发难度包；客机在另一场战斗直接拒收；ScaleClientPump 丢弃过期节点包。修了 19:40 客机连续 4 次应用主机难度包的串场。
- **能量转换命令** SyncPolicy 中 CommandConvertCardToMana 改 false（私有状态，不跨机同步）；日志不再刷“没截到构造实参”。
- **复活恢复** AutoPilot：新增 _stoppedByDown；因倒地进 Done 的，!SelfDown && !IsGameOver() 时回到 Travel/WaitBattle，日志 已复活，恢复自动流程。这是为本轮发现“主机 20:14:40 被救 25/50、进领奖界面，但 AutoPilot 已 Done 不恢复、没人点奖励”而加的（F386 构建，ABFA 也含）。
- **BattleAbort 等队列** BattleAbort.Tick：EnemySync.CmdBusy() 时不 Abort（避免打断 CommandBattleOver 的 async 链）；日志 独自倒下，但命令队列还忙（CommandBattleOver 正在收尾）→ 等它释放后再清理战斗。ABFA 20:58 日志已出现该行，但**还需验证队列是否最终释放**。
- 删掉了 _testGoldGranted/TestTopUpGold。

### 9.3 本轮实测发现但**未确认修好**的问题（最高优先）
- **客机独自倒下后 CommandBattleOver 卡在队列 3 分钟以上**（B 20:15:46 倒地 → 20:15:48 BattleAbort.Abort → 日志“命令队列已经忙了 20 秒以上（1 条：CommandBattleOver）”反复到 20:22，命令忙=1）。ABFA 的 BattleAbort 等队列是为此加的，但 ABFA 20:58 那局两端在 20:58:04 全灭，没有验证到“客机独自倒下能恢复”。
- **“打赢了没选奖励”**：主机 20:14:40 自动复活进领奖（阶段=领奖，宝物界面=1）→ AutoPilot 已 Done 不恢复 → 没人点。_stoppedByDown 恢复已加，但 **20:31 那局没打到领奖后复活，尚未验证**。
- **20:34 那局**主机倒下后客机在 20:34:35 倒下 → 正常全灭；A 侧日志出现 命令队列已经忙了 20 秒以上（0 条）（0 条也忙），原因未查。
- **状态不一致/状态分叉仍偶发**：19:40 分路那次、20:31:30/20:31:43（A 首场两次）、20:32:27、20:34:09 等；一度 本地 5/60 vs 对方 8/60。之前加的快照门/稳定发送/座位重发都不够，根因可能仍是全量快照或伤害事件无版本号；**建议改成带单调版本/order key 的敌人状态协议**（尚未做）。
- **ABFA 规划器 规划出牌执行未成功**：B 侧 20:57:14 Block、20:57:27 Strike 等都出现失败；需要查原因（TryToUseCard 反射方法 or 目标设置 or CanPayCost 与 CheckCanBePlayed 不一致），否则规划器会浪费回合并可能被误判。
- **商店购买后卡牌残留/界面卡顿**：原生入口已改，但用户最新提交的截图中仍有“商店卡牌卡在屏幕上”的看到/报告；需要一次实际购买后截图确认。另：之前日志里出现过“原生合并回退 if (!bought) bought = tryBuy.Invoke(slot, null)”，会重复购买——**ABFA 代码仍保留该回退**（当卡片/遗物用原生入口失败时会回退 TryToBuyItem，可能造成卡留在屏幕）→ 应删掉该回退或只在原生方法缺失时用。
- 测试加金已移除；无加金时一局约 4 分钟、0 金居多，商店真实购买要等有钱。

### 9.4 至尊骰选血条的现状与待办（用户新要求）
- AutoPilot.TryResolveNumberChoice（L944 起）当前逻辑：遍历敌人→healthSections→取每段 
Number→IsVisible→**取第一个可见段**（即日志里的“用敌方 HP RNumber”；实际是遍历顺序，不是按价值），然后设 _highLightRNumber=(true,targetRn)、_mouseDownRNumber=targetRn、调 ChosenARNumber()。
- 原生机制：RollNumberManager.ChosenARNumber()（L164）会校验 _highLight.rNumber==_mouseDownRNumber && IsVisible，再把该 RNumber 加入/移出 _pickedRNumbers；NumberSetterFinish() 完成任务；EnterChooseRNumberMod() 清空已选、allRNumbers 等。选择的具体数字由游戏 SetNumberInstruction/CommandConvertCardToMana 等完成；要改哪段血、改成什么数字是骰子效果决定（目前“简化方案”把所选 RNumber 当目标）。
- **待做**：选择目标血段时做收益估计（不要只看“最右边可见段”）：例如排除只剩 1 血的段、优先改高血量段或能造成更多削减的段；需要看 RNumber 当前值（GetCollapsedNumber/GetStableIntNumber）、段上限（sectionOriHealthPoint）、总血/段数、以及改数效果是“设为固定值/减 X/翻倍”等（读 DiceAlterAddSub/DiceAlterMaxMin/SetNumberInstructionChangeToDiceNumber/EffectSpEffectSetTheOneDiceToDice 等实现）。用户原话：“每次只会修改有血量的最右边血条，不会考虑修改哪个血条合适。导致就算那个血条只有一滴血，它们也修改那个。”——**当前代码其实是“第一个可见段”，但效果同属“固定取一段”**，要改为按收益选择血段。
- 注意 ChosenARNumber 是 toggle（已选则移出），所以每轮只需选一次正确 RNumber。

### 9.5 出牌目标/减战损（用户新问题）
- 当前 SelfTest.PlanAndAct 对需要目标的牌只选 TargetEnemy（敌方最低血量）作为目标；没有估计“打哪只怪更优/减少战损/挡格/敌人意图”。PlayOneCard 旧逻辑也是 lowHp 目标。用户问“打那只怪有没有在决策层里，因为不只是自己打多少输出合适，还要做减少战损的估计，难道杀戮尖塔2的mod没有这个考虑吗？”
- **答案/口径**：SpireAdvisor 的 SpireNet 观测里包含战斗状态（敌人 HP/意图/格挡、我方 HP、能量等），由强化学习估值（P(Win)、V、战后 HP 预测）体现战损；UXGuard 另有“毒杀必死立即结束回合”等零损规则。我们目前的规则版**没有**战损/意图估值，只有伤害*10+目标分，需要补：敌人意图伤害（读取 EnemyIntention 攻击数值/类型）、格挡牌价值（Block/护盾）、斩杀/回合数估计、目标选择（例如优先能击杀/高威胁目标），以及“打哪只怪”的枚举（每目标一个动作）。
- CardDamageEstimate 只读 GetCardDamageDamagePreviewPackage().MaxDamagePreviews[].MaxDamage，不含格挡牌（Block 得分为 0）；格挡/治疗/增益牌需另估值。

### 9.6 参考：SpireAdvisor / SpireNet（已下载到本地）
- 用户让下载杀戮尖塔2 AI mod 学习设计思路；已从 GitHub 下载官方仓库（不是创意工坊包，创意工坊包只有 dll/vocab）：
  - build/incoming/spire-advisor-main.zip、build/incoming/spire-advisor-src/spire-advisor-main/（README 27KB、mod/src C#、server/ Python、mod/HostSrc 观测编码器）；build/incoming/spire-advisor-README.md。
  - **创意工坊条目**：SpireAdvisor — AI 决策顾问 & 自动打牌 (AI Advisor & Auto-Play)，作者 Dianava，ID 3845124339，App 2868840，用户已订阅，Steam 下载到 D:\SteamLibrary\steamapps\workshop\content\2868840\3845124339\（SpireAdvisor.dll 333,824 B、SpireAdvisor.json、vocab/catalog.json、vocab/vocab.json，约 2MB；**不含 server/ 推理脚本**）。
  - 官方 GitHub：YuuLuo/spire-advisor（mod 前端/推理服务/UXGuard），模型 YuuLuo/spirenet（PPO 实体 transformer 6 角色）。Star/README 说明：不是穷举，是学习型策略；C# 端 AutoPlay.Tick（mod/src/Game/AutoPlay.cs L157 起）每帧扫描决策→取 Top-1→延迟→防连点→Assist.Apply 走游戏 UI；Decisions/Rooms.cs 枚举合法动作（每张牌每个合法目标、药水、结束回合）；UXGuard（server/ux_guard.py）做零损启发式（毒杀必死自动结束回）；带 CardSelect 防卡死、5 次失败熔断、商店先开库存再买、防重复点击签名。
  - 设计借鉴：①先枚举全部合法动作再交给评分/模型；②决策（只读/编码/推理）与执行（延迟/防连点/熔断）分层；③确定性规则兜底 + 学习模型主策略；④公开状态、不改存档/RNG；⑤每个决策点输出 ranked actions + 概率/胜率/局面估值（我们规则版可对应：动作枚举 + 整回合收益 + 战损估值）。

### 9.7 至尊骰/骰子相关游戏实现线索（方便下一轮）
- RollNumber.RollNumberManager（dump 在 build/tmp/game-decomp/RollNumber.RollNumberManager.cs）：_pickedRNumbers、_highLightRNumber=(bool,RNumber)、_mouseDownRNumber、isInChoosingNumberMode；ChosenARNumber() L164 是 toggle；NumberSetterFinish() 完成任务；EnterChooseRNumberMod() L214 清列表。
- 改数指令相关类：RollAbleNumber.DiceAlterAddSub / DiceAlterMaxMin / DiceMultiBonus / SetNumberInstructionChangeToDiceNumber；效果类 Effects.Special.CardEffect.EffectSpEffectSetTheOneDiceToDice / EffectSpEffectSetAllEnemyIntentionNumber / EffectSpEffectExchangeNumber；骰子相关遗物 RelicTheOneDice / MagneticDice。
- 卡牌伤害/费用：CardBase.GetCostManaColorEArray() → ManaCost[]，ManaCost.GetColorEs() → ColorE[]；ColorE 枚举顺序 Red=0,Green=1,Blue=2,Purple=3,Void=4,Black=5；ManaManager.GetManaArray()、Mana.manaColor、Mana.GetIsOccupied()；CheckCanBePlayed(bool) 返回 CardPayment（CanBePaid、CardPaymentType：Mana/Wild/Free/Life、ExtraInt）。

### 9.8 下一步建议（按优先级）
1. 先查 规划出牌执行未成功（B 侧多次）→ 修 TryToUseCard/目标/费用判定；若无法修好则回退到旧 PlayOneCard 但保留规划日志诊断。
2. 验证 _stoppedByDown 复活后恢复自动流程（拿到“主机被救起后继续选奖励/走图”日志）与 BattleAbort 等队列是否消除 CommandBattleOver 永久忙。
3. 给敌人状态/伤害加显式版本/order key，根治死亡/分路场景的状态不一致。
4. **骰子选血段决策**：读 RNumber 值/段上限/改数效果，选收益最高段（不要固定第一可见段）；再做“骰子工具牌何时用”的时机判断。
5. 出牌目标枚举 + 战损估值（格挡、敌人意图伤害、斩杀、目标威胁）；不同职业机制（如 Defender/Striker 等）纳入评分；让规划器对不同职业有不同权重/规则。
6. 路线分区映射核对（章节枚举 1/2/3 vs 2/3/4/6）与实际 chapterMapName 值；确保三章权重正确。
7. 补：商店真实购买后截图确认卡不再残留；删除 if (!bought) bought = tryBuy.Invoke(...) 回退以免重复购买/残留。
8. 更新完整包 build/dist/DiceomancerCoop-0.4.6.36-full.zip、VERSION、docs SHA（目前仍为旧 2E6F…/C0C7…）。

### 9.9 本轮测试记录（证据归档）
- 20:12–20:15：旧 F120…/ADF0…（职业错开+路线章节+骰子工具牌首版）→ build/incoming/fullauto-0.4.6.36-20261216-2012-decision-r3/。
- 20:11–20:22（旧 F120/ADF0 运行）：build/incoming/fullauto-0.4.6.36-20261216-2011-revive-not-resumed/（包含复活后不恢复、CommandBattleOver 卡队列、客机独倒、难度包串场、状态分叉等证据）。
- 20:31–20:34：F386 部署 build/incoming/fullauto-0.4.6.36-20261216-2031-f386-run/（证实章节=1/伤害评分/工具牌/职业错开；主机 20:34:09 倒下客机独自继续到 20:34:35 全灭；A 侧 命令队列已经忙了 20 秒以上（0 条））。
- 20:54–20:58：ABFA 部署 planner build/incoming/fullauto-0.4.6.36-20261216-2054-planner/（规划出牌/规划转换能量实际运行；仍有 规划出牌执行未成功；20:58:01 A 倒下、20:58:04 B 倒下全灭；A 出现“独自倒下但命令队列还忙”）。
- 当前实例状态：20:59 已关闭 A/B，A 配置恢复为 UseSteam=true / SteamMode=GameAppId。**下一轮测试前需要重新把 A 改回 LAN（R5 backup = build/tmp/R5.cfg.A.before 是恢复后的 Steam 配置备份；R4/R3/R2 备份同理；LAN 配置可复制 B 的 cfg 到 A）。**
- 待改文件：AutoPilot.cs（TickPlay、TryResolveNumberChoice、TryResolveStoreChoice 回退、TickCareerFill）、SelfTest.cs（PlanAndAct 目标/估值）、RestHooks.cs、EnemySync.cs、BattleAbort.cs、CareerPicker.cs、SyncPolicy.cs。


## 10. 第 9 轮（21:05–21:20）结果：目标/战损初版 + 至尊骰血段决策 + 规划失败修复

### 10.1 最终构建
- DiceomancerCoop.dll **814,080 B / SHA256 843B1134EC302A5BC131AF1CE67A8C148A611F187B174C324864A17494D18C7C**（0 error，79 tests passed，已部署 A/B 并跑过 21:17–21:20 双开）
- Core 未变：D45761C0D2E5198758AC275E79594BECBF769E40E6E7F13051DC150A143A6FA0

### 10.2 本轮改了什么
1. **规划器执行失败修复**（SelfTest.PlanAndAct）
   - TryToUseCard 第一行 if (CardSelector.Instance.isMouseInHandArea) return false;——鼠标悬停在手牌区（一直如此，自动玩家没在动鼠标）会让调用直接失败。现在调用前临时把 CardSelector.Instance.isMouseInHandArea=false，调用后恢复原值（finally）。
   - 失败日志升级为带诊断：规划出牌执行未成功：Name（鼠标悬停手牌=False，命令队列忙=False，目标=需要/无）。
   - 实测结果：ADBE 那轮 规划出牌 61 次、失败 2 次（B 侧，都是鼠标悬停被拦）；843B 本轮 A+B 合计失败 **0 次**（22:xx 的 A-host / B-client 都计数 0）。本轮日志：A 0 失败、B 0 失败。
2. **出牌目标选择 + 战损初版**（SelfTest）
   - 新增 EnemyThreat(enemy)：读 CharacterEnemy.enemyIntentions 中名字含 "Attack" 的意图，累加其 
Numbers[].GetCollapsedNumber(true) 作为该怪本回合威胁伤害。
   - PlanAndAct 需要目标的牌不再只选最低血：评分 (可一击击杀 ? 100000 : 0) + 威胁*100 - 当前HP，选最高分目标；日志 规划目标：Name → 击杀=True/False 威胁=N 血=H。
   - 实测日志：规划目标：GoodStrike → 击杀=True 威胁=5 血=3、规划目标：StoneAxe → 击杀=False 威胁=7 血=58 等。
   - 局限（未做）：格挡牌（Block 等）仍只有 
eedsTarget?60:50 - cost*10 的保底分，没有按格挡值/预期减伤估值；没有“每目标一个动作的枚举”（现在仍是先选最优目标再出牌）；没有多段/特殊意图/中毒/斩杀线以外战损；没有职业差异。
3. **至尊骰选血段按收益决策**（AutoPilot.TryResolveNumberChoice）
   - 读当前改数指令 RollNumberManager.GetNumberInstruction() 的类型/因子/_isPositive：
     - SetNumberInstructionRoll：按该骰 GetRNumberPossibleRange() 的 Min/Max 取中点做期望改后值（d6 ⇒ 3；日志“因子=6 预期 3”），收益 = 原HP − 期望值；
     - SetNumberInstructionAddSub：按 _isPositive：加则 HP+factor，减则 HP−factor；
     - SetNumberInstructionAddPercent：ceil(HP*(1+factor/100))；
     - 其它（Average/ChangeToDiceNumber/Special）：退回 hp*10 且 hp<=1 扣 100000。
     - 收益最高者被选中；日志 选数：已按收益选出敌血段（HP=18/22 → 预期 3 指令=SetNumberInstructionRoll 因子=2 收益=15 分值=15）。
   - 实测：A 选 18/22→3、B 选 28/28→3（放弃 5/22 残段）——不再固定选第一可见段，也不再把残血段改高。
   - 局限：只对敌人 HP 段估值；未考虑段被打碎/总血上限/特殊意图；SetNumberInstructionSpecial 用统一兜底；按 _isPositive 的方向只对 AddSub 做了精确区分。
4. **商店购买回退删除**（AutoPilot.TryResolveStoreChoice）
   - 删掉 if (!bought) bought = tryBuy.Invoke(slot, null) 回退；原生 TryToBuyCard/TryToBuyRelic 失败就跳过该商品，避免只扣钱不出货/卡留屏幕。该改动在 ADBE/843B 之后未再遇到真实购买（本轮钱不够），需后续验证。
5. **窗口摆放（用户要求，不要缩放）**
   - 两个窗口原始大小 1298×765 不变：A 左上 (0,0)、B 右下 (622,315)。测试脚本在启动后 5 秒用 SetWindowPos 按 PID 路径定位（注意 Get-Process 同名会有两个条目，要用 MainWindowHandle != 0 且按 Path 区分 SteamLibrary / DICEOMANCER_B）。

### 10.3 本轮运行记录
- 21:12–21:16 ADBE…：build/incoming/fullauto-0.4.6.36-20261216-2112-adbe/
  - 规划器运行：A 规划目标 多次；选数：已按收益选出敌血段（HP=2/24 指令=Roll 因子=6 分值=42）——当时估值还有 bug（Roll 取 hp*10 把 2 血残段当最优），已在本轮修正成预期改后值。
  - 该局打到较久（A 21:13–21:16 一直在打，Boss 出现），说明规划出牌+目标+能量转换确实在推进战斗。
  - B 侧 规划出牌执行未成功 2 次，经查为鼠标悬停手牌区被 TryToUseCard 拒绝 → 已修。
- 21:17–21:20 843B…：build/incoming/fullauto-0.4.6.36-20261216-2116-843b/
  - 规划出牌 / 规划转换能量 / 规划目标 / 工具牌（至尊骰）均运行；A fail=0 dice=1 fork=0、B fail=0 dice=3 fork=0；
  - A 有 1 条 状态不一致 @#9 内容为 本地 敌=1:2/40 vs 对方 敌=分场（分场设计预期内，不是真分叉）。
  - 选数日志：A HP=18/22 → 预期 3；B HP=5/22 → 预期 3 收益=2（此时残段已不值改，收益仅 2）、HP=28/28 → 3 收益=25 等。
  - 结束时（21:20）A/B 均仍存活；之后脚本关闭 A/B，A 配置已恢复 UseSteam=true / SteamMode=GameAppId。

### 10.4 仍待解决 / 下一轮优先
- **复活后恢复自动流程** _stoppedByDown 仍未拿到“主机被救起后继续”的实测证据（本轮没人中途复活救起）。
- **CommandBattleOver 卡队列** 等队列修复仍未在“客机独自倒下”路径上复现验证。
- **职业差异**：用户明确要求把不同职业的机制区别纳入决策；目前所有职业共用一个估值（伤害预览+威胁+目标+能量转换）。需要：按职业/起始牌组/机制（如格挡流/连击/召唤/毒等）调整权重，至少把格挡牌、能力牌估值补上。
- **战损估计**：现在是意图攻击×100 威胁 + 击杀优先 + 选低血；还没有“本回合敌人总伤害 vs 我方格挡量”的减伤计算、格挡牌估值、防御优先/斩杀线回合数。
- **血量/状态同步**仍有偶发真实分叉（参见 9.3）。
- **商店真实购买**：本轮无钱；之前 ADBE/843B 删除回退后的原生入口未在真实购买时复验；建议后续用带钱的开局或事件给钱再验。
- **完整通关**、**篝火实际选择**、**骰子其它类型改数**（AddSub/AddPercent/Special 等指令的真实形态）还没样本。
- 完整发布包仍是旧的；需重打更新 VERSION/zip/SHA。

## 11. 第 10 轮（21:05–21:50）：职业机制资料 + 格挡/威胁估值初版

### 11.1 最新构建
- DiceomancerCoop.dll **819,200 B / SHA256 D4781D2EEC909E5017441F417E8FF1867751659625002086C5ED993BAA14162C**
  （最后只多加了 CareerDiag 诊断/本地化修复；含 B887 的战损+职业权重规划器）
- 注意：D478 **只编译过，未再跑双开验证**；B8874771…(816,128 B) 是带格挡/威胁/职业权重的新规划器，也未单独部署跑，只经 D478 的构建链。
- Core 未变：D45761C0D2E5198758AC275E79594BECBF769E40E6E7F13051DC150A143A6FA0

### 11.2 新增代码
1. **规划器 战损/格挡/职业权重**（SelfTest.PlanAndAct）：
   - PlanCard 新字段 Block/Heal/IsDefensive/IsPower/Value；
   - 读 CardBase.GetEffectsList()：EffectBlock.rNumbers[0] → Block；EffectHeal/EffectRecover → Heal；EffectApplyAbility/Prim/Util → IsPower；
   - 敌人总威胁 TotalThreat = Σ EnemyThreat(+HP>0)；我方 GetSpecialStateNumber("Block")=myBlock；unblocked = totalThreat - myBlock；
   - defenseUrgency = totalThreat>0 ? min(2.5, unblocked/max(8,maxHp)*4.0) : 0.6；
   - 职业配色：CareerPicker.LastFilled（含红无蓝=offensive → 攻击×1.15；含蓝=defensive → 格挡×1.2）；
   - 每张牌 Value = (Damage*10 + 目标60/无目标50) * attackMult + Block*8*blockMult*max(1,defenseUrgency) + Heal*7*(残血×1.5 否则×0.8) + (IsPower?40:0)；
   - DFS 里用 pc.Value 替代原来的 pc.Damage*10+…。
   - **注意**：这里“按配色给权重”是粗粒度初版，与用户最新要求「不是配色而是特色机制，要先理解机制再写策略」还有差距，需要按机制重写（见 11.3）。
2. **CareerDiag 诊断**（新文件 CareerDiag.cs，DICE_COOP_DUMP_CAREERS=1 启用，已接入 DiceCoopPlugin Tick）：
   - 启动约 2 秒后打印 CareerManager.careerInformationForGameInitialize.allStartDeck 里全部 6 个职业：classKey、三色、起始牌组（含 CardName 本地化中文名）、关键词、效果枚举；同时打印关键词释义（TeammatePanel.LocalizeByKey("KeyWord", kw+"Description")，回退 Encyclopedia）。
   - 修复 TeammatePanel.LocalizeByKey：原先未 ResolveCareer() 时直接 null，现补调用。
   - 诊断日志：[Coop][职业资料] … / [Coop][职业资料-详情] … / [Coop][职业资料-关键词] …。**
   - 诊断证据：build/incoming/career-diag-20261216-2130/（基础版）；…2143 版带关键词；build/incoming/game-zh-stringtable.txt 是直接解串的中间产物（乱码不可读，已无用）。
3. **UnityPy 解包本地化**（build/tmp/loc_tables.json，含 KeyWord 118 条 / Encyclopedia 172 条 / Helper 47 条，中文原文）：
   - 安装 UnityPy 1.25.4；解包 Diceomancer_Data/StreamingAssets/aa/StandaloneWindows64/localization-string-tables-chinese(simplified)(zh-hans)_assets_all.bundle；脚本 build/tmp/dump_loc.py、show_mech.py。

### 11.3 六个职业的真实机制（来自游戏本地化原文）
- classKey / 三色 / 起始牌组（中文名）：
  - **Berserker 狂战士**（Purple/Red/Void）：打击×3、打击+×1、膏药(Pack)×3、膏药+×1、狠狠打击(HeavyStrike)×1、至尊骰×1。
  - **Sage 智者**（Blue/Purple/Void）：格挡×4、打击×4、十字弩(CrossBow)×1、至尊骰×1。
  - **Pro 专业人士**（Purple/Red/Blue）：连还打击 LinkedStrike×3、连还格挡 LinkedBlock×3、连还手 LinkedPalms×2、盾击 ShieldAttack×1、至尊骰×1。
  - **Druid 德鲁伊**（Purple/Green/Void）：打击×4、格挡×4、火元素 FireElement×1、至尊骰×1。
  - **Builder 建造者**（Purple/Green/Blue）：打击×4、格挡×4、铁管 Pipe×1、至尊骰×1。
  - **Barbarian 野蛮人**（Purple/Red/Green）：石斧头 StoneAxe×4、大排骨 BigMeat×4、标枪 Javelin×1、至尊骰×1。
- **关键词/机制原文（游戏百科）**：
  - **狂野 Wild**：能量不足时也可以打出此牌。若是以此法打出，打出时每点能量需求会对你造成{RuleNumber}（默认 2）伤害。——即石斧头可以“透支生命”打出，当前我们的规划器只检查 CanPayCost，不会把 Wild 当合法动作，也没算代价。
  - **负伤 Injury（红球机制）**：若你带红球，战斗中受到伤害不会立刻掉血，而是记录负伤；回合结束时失去等于负伤的生命值，然后负伤减半；战斗后保留、时间流逝减半。——红球的战损是延迟结算的，格挡/回血的时机价值不同。
  - **复仇 Vengeance**：打出此牌时若你的负伤 ≥ N，触发此效果（标枪）。
  - **召唤 Summon**：结算时生成召唤物。召唤物初始有 N 点生命，你的回合结束时，召唤物会失去 RuleNumber 点生命并触发行动；召唤物死亡后会把对应卡牌加入手中。（德鲁伊火元素）
  - **牺牲**：若你有召唤物，牺牲生命最少的召唤物并复制结算该牌效果。
  - **建造需求 Construct**：打出相邻手牌时建造进度增加，达到需求（N）时转变此卡；战斗开始时重置进度。**建造完成**：战斗结束后卡牌恢复转变前状态。（Builder 铁管：所以手牌顺序/相邻牌是它的机制）
  - **保留 Keep**：回合结束时保留在手中。（Pro 盾击 ShieldAttack）
  - **装载 Loaded**：打出此牌后弹药减少，弹药用尽时需要重新装弹。（Sage 十字弩）
  - **耗竭 Exert**：结算后从本场战斗中移除此牌（Pack 膏药、BigMeat 大排骨、连还手、至尊骰、标枪等都有）。
  - **连还 LinkedStrike/LinkedBlock**：连还打击有两次 DealDamage；连还格挡是 Block；连还手是 SpecialEffect——Pro 的核心是“连还”体系（需进一步查 LinkedPalms/SpecialEffect 具体实现）。
  - **膏药 Pack**：Exert + Recover（Recover 是回复？需查 EffectRecover）。
  - **狠狠打击 HeavyStrike**：DealDamage + ApplyAbility（附加能力）。
  - **铁管 Pipe**：DealDamage + ApplyAbility，kw Construct（需知道相邻牌规则）。

### 11.4 已知缺口（下一步要按“职业特色机制”重写决策）
- 现在规划器只是“伤害×10 + 格挡×8 + 治疗×7 + 能力+40”，并对四色只做了粗暴权重；**没有**处理：
  - Wild 牌（能量不足可透支生命打出：应作为合法动作，代价=每缺 1 点能量×2 生命，并受当前 HP/负伤影响）；
  - 复仇牌（负伤 ≥ N 时额外效果，应在负伤够时提高价值）；
  - 召唤物（Summon/牺牲：需要读召唤物血量与行动，估算其每回合收益）；
  - 建造进度（相邻手牌顺序影响：出牌顺序应安排相邻来达成 Construct）；
  - 耗竭牌（本场移出，有一场一次性价值，残局/长战时价值不同；不应简单按普通牌算）；
  - 保留牌（跨回合保留，不打出去没坏处，可延后到合适时机）；
  - 弹药 Loaded/重装（需读弹药数量，弹药耗尽前价值高，耗尽后需要重装动作）；
  - 连还体系的 SpecialEffect/ApplyAbility 具体数值目前 CardDamageEstimate 只读到 DealDamage 预览，可能漏算。
- **还没做**：职业选择/路线决策的职业差异；只有战斗出牌层有 Part 的粗权重。

### 11.5 本轮其它情况
- 用户提示“有些机制比如狂野、负伤可以直接在游戏百科查”——已照做，用 UnityPy 读到了中文本地化原文（上述）。
- 用户说窗口错开但别改大小——已验证：A (0,0) 1298×765、B (622,315) 1298×765（原尺寸）。
- 测试状态：本轮只跑了 A+B 到职业选择（诊断），没有做完整对局验证；A/B 已关闭、A 配置已恢复 UseSteam=true。
- 待办优先：
  1. 部署 D478（或重建后的版本）跑一次双开，验证新规划器（格挡/威胁/职业权重）没有崩、日志正常；
  2. 按 11.3 的机制实现 Wild/复仇/召唤/建造/保留/装载/耗竭 等特色机制的价值与合法性；
  3. 规划出牌执行未成功 已修（鼠标悬停），需在部署后确认 0 次；
  4. 复活恢复自动流程 / CommandBattleOver 等队列 的复验。

## 12. 第 11 轮（21:50–22:05）：按职业机制写决策 + 狂野透支实跑

### 12.1 最新构建（已验证）
- DiceomancerCoop.dll **821,248 B / SHA256 E6BEFBABAEC90F0936D52CF0479D1AD6CC5C179F1F689FEC5F1671A95DA8B1D8**
- 已部署 A/B，并在 21:57–22:00 双开实跑（日志 2600+ 行，推进到第 10 层「节点9000」多敌人战斗）；
- 79 tests passed；A/B 已关闭，A 配置已恢复 UseSteam=true / SteamMode=GameAppId。

### 12.2 本轮代码（SelfTest.PlanAndAct + PlanCard 按游戏百科原文的职业机制）
- PlanCard 新增 Wild / Exert / Keep / Summon / Vengeance(+VengeanceNeed) / Loaded / Construct / StandardCost，从 CardBase.CardKeywords（KeywordName）读取。
- **狂野（Wild）**：能量不足也可打出（合法动作）。DFS 与首步选择里新增 else if (pc.Wild) 分支：价值 = pc.Value − 自伤*4，条件 myHp > 自伤；自伤 = StandardCost × RuleManager.GetCurrentValueOfRule("Wild")（默认 2）。执行走同一条 TryToUseCard（游戏 CardPayment.WildPayment 自己会扣血）；日志 规划出牌：StoneAxe（…；狂野透支：能量不足，自伤 2 点）。
- **负伤（Injure）**：读 CharacterPlayer.GetSpecialStateNumber("Injure")（SpecialStateEffectInjure，specialNumberName="Injure"）；**复仇（Vengeance）**：负伤≥阈值 → +80 价值。
- 其它机制初版价值：Summon +120、Exert −25、Keep +8、Loaded +15、Construct +12（仅标记+粗估，未做精确建模，见 12.4）。
- 既有：格挡 EffectBlock +威胁加权、治疗、能力牌；目标选择 击杀>威胁>残血；EnemyThreat 读攻击意图；TotalThreat/myBlock/defenseUrgency。

### 12.3 实测证据（build/incoming/fullauto-0.4.6.36-20261216-2157-e6be/）
- A（野蛮人 Barbarian）：21:58:59–21:59:03 连续 3 次 规划出牌：StoneAxe（整回合总收益 415/246/139，已把能量转换纳入枚举；狂野透支：能量不足，自伤 2 点），对应 PayType=s:Wild。
  - HP：21:59:06 仍 50/50（红球 → 伤害先记负伤），21:59:22 变 45/50 → 三次透支的自伤在回合末按负伤结算生效（5 血≈3×2 扣半等机制）。
  - 全程 狂野透支 16 次、规划出牌执行未成功 **0 次**（上轮鼠标悬停修复有效）。
- B（Builder）规划出牌：Block（收益 279/258…）、Pipe（152）、Strike… 等正常，失败 0。
- 全程推进：从 5004 → 第 10 层节点 9000，遇到稻草人/鸟多敌人战斗；22:00:34 仍在打（StoneAxe 狂野透支击杀鸟 6→2）。
- 残余：A 端 2 次 状态不一致→状态分叉（21:59:02 #11~#12 本地 3/40 vs 对方 7/40、22:00:17 #32 本地 37/38 vs 对方 38/38），随即 整份重对齐 后恢复继续打。仍是之前未彻底解决的状态采样/覆盖问题（§9.3），不是狂野逻辑出错。

### 12.4 仍缺（按用户要求“理解机制→再写策略”还差的）
- **建造 Construct**：需按相邻手牌顺序安排出牌（目前 PlanCard 只 +12 常量，且 DFS 状态没有记录手牌邻接/建造进度）。
- **召唤 Summon / 牺牲**：未读召唤物数量/血量/行动伤害；只给 +120 常量；未建模回合结束召唤物掉血与死亡回手牌。
- **装载 Loaded / 弹药**：未读弹药数；重装动作未入枚举。
- **保留 Keep**：未在回合结束/跨回合搜索中体现（仅 +8）。
- **耗竭 Exert**：仅 −25；没有“一次性 vs 常驻”的精确回合数建模。
- **连还 LinkedStrike/LinkedBlock/LinkedPalms、狠打 HeavyStrike、膏药 Recover、交叉弓 CrossBow**：只靠 CardDamageEstimate/EffectBlock 读到的数值，特别效果（SpecialEffect）未单独估值。
- **负伤**仅用于复仇阈值；没有把“红球下战损延后”纳入防御紧迫度（defenseUrgency 仍按总威胁−格挡算）。
- 状态同步残余（上条）；复活恢复 _stoppedByDown 与 CommandBattleOver 等队列复验仍未拿到样本。

## 13. 第 12 轮（22:02–22:09）：职业机制按真实数据细化（弹药/建造/召唤）+ 零分叉实跑

### 13.1 最新构建（已验证）
- DiceomancerCoop.dll **821,760 B / SHA256 D77114C23D067CA9C78F98CEF0F1560BF1E67F600D0D30813A0EE55E1B33FA82**
- 已部署 A/B 并跑 22:04–22:07 双开：**A 狂野透支=13、规划出牌执行未成功=0、状态分叉=0、状态不一致=0；B 同全部 0**（本轮无状态告警）。
- 79 tests passed；日志归档 build/incoming/fullauto-0.4.6.36-20261216-2204-d771/；A/B 已关闭、A 配置已恢复。

### 13.2 本轮改动（SelfTest.cs）
- **装载 Loaded**：从关键词实例读 RNumber.GetStableIntNumber() → PlanCard.Ammo。
  价值：Ammo>0 ? +15+min(Ammo,3)*5 : -40（弹药耗尽牌会变未装弹牌，等重新装弹）。
- **建造 Construct**：读私有 _constructCount 与 RNumber.GetCollapsedNumber()（阈值）→ ConstructCount/ConstructNeed。
  价值：12 + max(0, 40 − 剩余需求*8)（越接近完成越值钱）。
  - 游戏机制：CardKeywordConstruct.NeighbourCardBeenCasted → new CommandConstructCard(OwnerCard)，每次 +1，达标触发 SubCommandConstructAlter。
  - **仍未做**：相邻关系（哪两张牌在手牌序列里相邻）没有进入 DFS 状态，目前只是按进度给牌加分，不是真正安排相邻顺序。
- **召唤 Summon**：读 Organism.SummonManager.GetOrganisms().Length → mySummons；价值 max(40, 120 − mySummons*45)（场上越多边际越低）。
  - 仍未读每只召唤物的生命/行动伤害。
- 上一轮已做：Wild 合法动作+透支自伤、Vengeance 负伤阈值、Exert/Keep 标记。
- 未做保留：Keep 跨回合、Exert 一次性、HeavyStrike/Linked/Special 效应数值。

### 13.3 本轮实测摘录（A=野蛮人，B=Builder）
- A：规划出牌：StoneAxe（…；狂野透支：能量不足，自伤 2 点） 多次；规划转换能量：把「BigMeat」转为 红色；工具牌：至尊骰单独使用；路线到 Upgrade（章节=1，深度=4…）。
- B：Block / Strike / Pipe 正常，规划转换能量：把「Block」转为 蓝色，至尊骰工具牌；同样到 Upgrade。
- 本轮 0 分叉 / 0 状态不一致（上轮有 2 次）。

### 13.4 仍然待办
1. **完整对局验证**（本轮只跑到第 6-7 段 Upgrade，未通关/未到 Boss/商店购买/篝火选择）。
2. 复活恢复 _stoppedByDown、CommandBattleOver 等队列仍未拿到样本。
3. 建造相邻顺序、召唤物血量/行动伤害、Keep/Exert 的跨回合/一次性建模。
4. 状态同步残余：本轮 0 告警，但历史失败模式仍在；建议给敌人快照/伤害事件加显式版本或 order key。
5. 发布包 build/dist 仍是旧插件，需重打并更新 VERSION / docs SHA。

## 14. 第 13 轮（22:10–23:26）：颜色机制查证 + 规划器纳入 + 实跑 + 新问题清单
### 14.1 本轮查证依据（工具/文件）
- 全量反编译 `build\tmp\game-decomp-full\`（1207 个 .cs，由 `ilspycmd -p` 解 `Assembly-CSharp.dll`）。
- 全表本地化 `build\tmp\loc_tables_all.json`（29 张表）：Tutorials/Strategy/CareerUpgrade/UI/Encyclopedia/KeyWord。
### 14.2 六色机制（以源码为准，不是只看颜色口号）
- **红**：不是“攻击牌颜色”万能。`CharacterPlayer.CheckHasInjure()` 看 `CampaignManager.GetCampaignUsedColorE().Contains(ColorE.Red)`——本局带红球才启用**负伤**；`TakeDamageWithoutDefence` 把伤害记成 `Injure`；`SpecialStateEffectInjure.EndPhaseStart` 回合末失去等于负伤的 HP 再 `floor(n/2)`；`EffectRecover→TakeRecover` **只降负伤**，不是回血；`Wild` 的 `WildPayment` 也走 `IndirectDamage`→有红球时进负伤。红魔力回报：红球/红能量越多越强（MultiStrike 每枚红魔力打一次、DoubleRedMana、FlamesOfFury 等）。
- **绿**：生命/回复向：`EffectHeal` 真回血；`Recover` 降负伤；`Summon` 初始生命=RNumber，回合末失去 `RuleManager("Summon")` 点并触发效果，死亡回手牌；`Swarm/协同` 推动召唤物。
- **蓝**：`Block` 是蓝色特殊状态（`SpecialStateEffectBlock`），`Character.TakeDamage` 先扣格挡，主回合开始移除；抽牌/知识向。
- **紫**：骰子/改数/随机；至尊骰是紫；`Random` 变色/换能等随机效果。
- **虚空**：回合开始给 3 枚（`TurnStartGainMana`）；`CommandConvertCardToMana`/`ManaConverter.CanCardBeConvertedIntoMana`：右键非 Void-only 非疫病牌花 1 虚空染成牌色（多色随机）；`CardPayment` 永远先用有色、保留虚空；`CardKeywordVirtue` 被转换返 1 虚空+抽 1 张+耗竭；`CanConvert…` 对 Malady 默认拦截，策略 `CanExchangeMaladyCard` 才放开。
- **黑**：诅咒/疫病色（`Malady` 不可转能量）；黑魔法费用可由黑魔力支付；`ConvertAllManaToBlack`、`BlackStone` 等会污染/转化魔力池。
- 关键词与颜色联动：`Flow`（上一张打出牌颜色与本牌完全不重叠才触发）、`Rainbow`（能量池不同有色魔力种类≥N，虚空不算，且含本牌花掉的有色）、`Resonance`（手中每张牌都与此牌有共同颜色）、`Storm`（付牌后池中可配出几套 ManaString，每套复制一次）。`Reload` 牌打空后变回装填形态；`Virtue` 见上。
### 14.3 本轮代码（SelfTest.cs）
- `PlanCard` 新增 CardColors/ColorMask/Recover/Flow/Rainbow/Resonance/Storm/Reload/Virtue 及对应估值字段；`KeywordEffectsEstimate` 读关键词 `EffectBases` 估条件效果价值（流转/共鸣/虹彩此前完全漏算）。
- 规划器读取 `CampaignManager.GetCampaignUsedColorE()` 判 `redActive`；`Recover` 仅在红球启用且 `myInjure>0` 时按降低负伤估值（不再当回血）。
- `PlayValue` 动态按付牌前后魔力池/上一张牌颜色/手牌颜色集合判断：Flow/Resonance/Rainbow/Storm 加成；DFS key 扩为 mask+池+lastMask；狂野透支惩罚在有红球（负伤延迟）时 3、无红球时 4。
- 日志：`颜色机制：风暴×3(+252)（红球负伤启用）` 等。
### 14.4 构建与实跑（已归档）
- 构建：`DiceomancerCoop.dll` 826,880 B / SHA256 `4403683076C50749A7459E6DD317BE5A93A9E9E0313615C051B8E8ED0B147501`；Core 未变；79 tests passed。
- 证据：`build\incoming\fullauto-0.4.6.36-20261216-2311-r13-color\`（A-host.log、B-client.log、build.log、SHA256.txt）。
- 实跑 23:11:23–23:18:27：A=Berserker(Wild/Injure)，B=Builder/PipeGun 一侧。连续多场胜利（出牌 5/29/46/67 次），到 RestPoint 9/50 后补到 29/50 进 Boss（节点 3000），A 23:17:49 先倒，B 独自打到 23:18:27 倒，两端均正确停手（无复活）。
- 颜色机制命中（A）：`风暴×3(+252)` ×4、`风暴×2(+126)` ×1、`流转+50` ×1；未出现 规划出牌执行未成功、ERROR、Exception。
- **联机残余（新证据，A 主）**：A 报 3 次 `状态不一致`（均为连续第1/2次，未升级分叉）；B 0 次。致命尾巴：A 倒下后 `TurnGate` 反复 `我已倒下，但这一回合（5）过了 6/11/16/21/26/31/36 秒还没结算 → 再推一次（PlayerEndTurnMainPhase，无守卫）`，同时 `丢弃上一回合的 ready（Turn=6/7，当前=5）`，随后 `命令队列已经忙了 20 秒以上（1 条：CommandBattleOver）`，之后 0 条也忙——主机先倒/回合数分叉场景下 TurnGate+CommandBattleOver 仍会卡。需按显式版本/order key+倒下玩家不再推回合来修。
- 跑完：A/B 进程已杀，A 配置已还原 Steam（UseSteam=true/SteamMode=GameAppId）。
### 14.5 用户新提出待办（本轮未做，下一轮按此）
1. **原地休息（左下）**：源码 `OnSpotRestManager`/`WorldManager.TakeOnSpotRest`/`CommandRest(OnSpotShortRest)`；每章节一次（标记 `<ChapterMapName>_RestOnSpot`），需升级项 CanRestOnSpot；恢复 `floor(MaxHP*0.4)`（进阶折减 0.3），并触发 `WorldManager.ShortRest()`+`SubCommandTimeMove()`（紫雾前进/时间流逝）。自动玩家需在 Travel 前根据 HP/稻草人/紫雾评估：残血/团灭风险 → 用；否则保留（因为推进紫雾）。待实现 `AutoPilot.TryResolveOnSpotRest`。
2. **商店突然不买**：根因是 `AutoPilot.TryResolveStoreChoice` 仍保留测试策略 `const int reserve = 8; if (price > money - reserve) continue;`，余钱 5 时 4/6/8 的商品全部被跳过。需去掉测试保留金、改为按商品价值（遗物效果/卡牌契合度）决策，而不是只看价格；并补“有钱时成功购买”日志与 UI 无残留验证。
3. **遗物收益未进战斗决策**：规划器目前完全没读遗物（SelfTest 无 Relic 引用），初始遗物与获得遗物都不进价值；仅伤害预览可能间接含游戏内的伤害计算。需要读遗物效果/触发（已见 `RelicManager.GetAllPlayerRelics()`、`RelicBase.MainRelicEffect`、充能 `relicChargeRNumber`），至少建模初始遗物与主动遗物（TheOneDice 等）可用时机。主动遗物自动使用未做（用户说可放计划）。
4. **至尊骰目标范围扩大**：现在只遍历敌方 healthSections；`RollNumberManager.allRNumbers` 含所有可选 RNumber（含自己 Injure 特殊状态 rNumber、意图倒计时、卡牌数字等）。需按指令类型（Roll 是随机值、AddSub 才可定向减）评估各候选目标收益：负伤过高时优先降负伤（或者用 Recover 牌）；还要评估“用骰子本身占一次出牌/耗竭”的机会成本。待实现。
5. **抓牌/跳过逻辑**：现为 `CardQuality=rarity*100+cost*10(+Dice1000)`，仅 `deck>=18 且 best<100` 才跳过，没有卡组综合强度/稳定性/攻防上限/协同评估。需重写：基于当前牌组特征（费用曲线、平均伤害/格挡、职业机制协同、已有同类牌边际、颜色/能量供给）给每张候选打分，低边际/卡组已厚可跳过；并记录每张牌抓取后的胜率统计以供后续向学习型估值过渡（未抓过牌用先验分，不是 50% 胜率）。参考 SpireAdvisor：SpireNet 学习型策略对每张奖励牌与跳过动作直接用网络输出评估（无 50% 默认胜率）；另附 `removal-ratings.json` 作为删牌先验。
6. 其它既有待办：建造相邻顺序、召唤物生命/行动估值、Keep/Exert 建模、完整通关、发布包重打与 VERSION/SHA 更新（本轮 zip 仍未动）。

### 14.6 用户纠正（2026-12-16 23:30）：不要把打法写成权重
- 用户实战（野蛮人进阶20）：**野蛮人自带大量狂野牌**；红色系带负伤机制，所以正确打法是**用狂野疯狂丢牌、少考虑能量、速杀怪物进下一回合**；在地图上**每走一格负伤减半**（积累的负伤会被路程消耗）；真要大额负伤也能**用骰子调低**。
- 因此 14.3 里 `wildPenaltyWeight = redActive ? 3 : 4` 是拍脑袋的“教打法”，且忽略了：速杀带来的回合/tempo 收益、地图行走的负伤减半（跨战斗状态）、骰子调低负伤的保底手段、狂野是该职业引擎而非单纯代价。这类权重可能把正确的激进打法惩罚掉。
- **设计原则修正（后续必须遵守）**：机制知识只用于①合法动作判定 ②状态转移/效果预测（累计到 Injure、回合末结算与半衰、走图减半、骰子可改哪些 RNumber 等）；**不得把“应该怎么打”的手工偏好写进价值函数**。价值/胜率由统一评估器给出（理想：对局结果训练的价值/胜率模型；过渡：真实对局累计结果统计）。同一评估器用于战斗、选牌/跳过、商店、路线；手工分只能是显式标注的冷启动先验，随时可被数据覆盖。
- 需清理的同类手工偏好：SelfTest.cs 的 `wildPenaltyWeight`(L1092)、伤害×10/格挡×8 及 `defenseUrgency`(L886,L968)、复仇+80+、职业配色 attackMult/blockMult、各类 +45/+40 保底等。
- 骰子决策待办补充：候选目标必须包含己方负伤 RNumber（负伤过高时调低），并与“用 Recover 牌/结束回合/让走图半衰”比较；骰子选数本身是动作枚举的一部分，不是只服务敌血。跨战斗状态（负伤随走图减半）需进入长期估值而不是战斗内局部分。

### 14.7 用户纠正（23:37）：估算数值本身就不对，×10 是虚假鼓励
- 用户指出：手工价值函数不只是“教打法”，更严重是**数值估算不正确**——伤害并没有真的 ×10（那是我拍的换算率），不等价于游戏里的收益；要“让她自己比较真实的数值”。
- 审计（SelfTest.cs 当前 4403… 构建，仍未改）：
  - `CardDamageEstimate`（L454）只把 `GetCardDamageDamagePreviewPackage().MaxDamagePreviews[].MaxDamage` 求和——是骰子**最大值**不是期望值；`EffectDealDamage.GetEffectDamagePreview` 只取 rNumber possible range，未计敌方格挡/易伤/减伤、特殊效果伤害（SpecialEffect、Vengeance 的 EffectBases、召唤伤害等）。
  - `pc.Value`（L~900-1010）：伤害项 `Damage*10 + 目标60/无目标50`；格挡 `Block*8*blockMult*max(1,defenseUrgency)`；治疗 `Heal*7*阈值1.5/0.8`；复仇满足 `+80`；能力 `+40`；召唤 `max(40,120-45*已有)`；耗竭 `-25`；保留 `+8`；装载 `15+min(Ammo,3)*5`/`-40`；重装 `+25`；建造 `12+max(0,40-余量*8)`；配色 `attackMult 1.15 / blockMult 1.2`；`defenseUrgency`（L886）把未挡伤害按 maxHp 比例折成 0.6–2.5 倍——全是拍出来的交换率，不是游戏数值。
  - `KeywordEffectsEstimate`（L536）：伤害×10、格挡×8、回血/负伤一律 +45、加能量/抽牌一律 +30。
  - `wildPenaltyWeight`（L1092）：3/4 拍脑袋（见 14.6）。
  - `CardQuality`（L1345）：稀有度×100 + 费用×10 + 骰子1000，与胜率/卡组强度无关。
- **改造原则**：比较的货币必须是游戏真实量——使用游戏原生伤害/格挡/治疗预览的期望值（或直接读结算后的真实增减），统一折算到共同状态量：敌方 HP/是否死亡、己方 HP、负伤（含回合末减半、走图减半）、格挡、剩余手牌/能量、回合数；候选序列之间比“谁先用真实数值杀死敌人且自己剩余状态更好”。不再用伤害×10、格挡×8 等拍脑袋汇率把不同量混在一起；若某些量需折算（如 1 点伤害 vs 1 点格挡），折算系数只能来自对局结果的统计/学习，而不是手填。待把所有权重清单清理并按真实数值重写估值。

## 15. 第 14 轮（23:37–00:40）：拆掉手工汇率估值，改为「真实数值结算推演」+ 修掉野蛮人不出牌
### 15.1 构建
- 最终 `DiceomancerCoop.dll` **829,952 B / SHA256 `4FC975566F74B3CD22BC51A7ABBDAAD5D8750218AEDFDD35C23820CAE5964BE5`**（已部署 A/B 并实跑 00:36–00:40）；79 tests passed。
- 中间版本：`0B580299…`（14a 首版推演，有 bug）、`7252A2CC…`（14b 修比较顺序+重试，仍有目标丢失 bug）。
### 15.2 代码改动
- **删除** `SelfTest.cs` 中整套手工汇率估值（伤害×10、格挡×8、defenseUrgency、attackMult/blockMult、复仇+80、召唤/耗竭/保留/装载/建造保底常数、`KeywordEffectsEstimate`、`wildPenaltyWeight`、`pc.Value`）以及旧 DFS/目标选择；`PlanAndAct` 末尾改为 `return PlanAndActByOutcome(log, cm, cards, energy);`。
- **新增 `SelfTest.Outcome.cs`**（`SelfTest` 改 partial）：
  - 从 `CardBase.GetEffectsList()` 读真实效果：EffectDealDamage（取 `GetRNumberPossibleRange` 的 Min/Max 均值）、EffectBlock、EffectHeal、EffectRecover，带 `effectTargetEnum`（Self/TargetOpponent/AllOpponents/All/RandomOpponent）；关键词 Flow/Rainbow/Resonance/Vengeance 的 `EffectBases` 同样读真实数值，按真实条件（上一张牌颜色掩码、池中不同有色数、手牌颜色交集、负伤≥阈值）触发；Storm 按 `ManaString` 算真实复制次数。
  - 状态推演 `OutcomeSearch.Search`：枚举出牌（正常/狂野透支）、每个存活敌人各一个目标、能量转换；狂野自伤 = 费用×RuleManager("Wild")，先扣格挡再按红球进负伤/否则掉血；红球负伤在玩家结束阶段先结算（掉=负伤的血、负伤/2），再是敌人攻击意图数值扣格挡。敌人全灭（Win）时不再结算负伤与挨打。
  - 落点用**真实量字典序比较** `RealBetter`：胜 > 活 > 敌方剩余总 HP 更少 > 自己 HP 更高 > 负伤更低 > 打出的牌数更多。**注意**：这仍是透明优先级而非学出来的胜率；代价与收益的量化交换留给后续结果数据训练。
  - 执行：按推演首选动作走原生 `TryToUseCard`；失败时记录完整诊断（place/targetObj/decisionTarget/CanBePaid/PayType）。
- **AutoPilot.TickPlay**：`PlanAndAct` 返回 false 但处于「出牌失败重试窗口」（`SelfTest.OutcomeCastRetryPending`，0.9s 冷却、连续 3 次才放弃）时不再立即 `EndTurn`，避免一次瞬时失败直接跳过整回合。
- 过程中修掉的真实 bug：
  1. `RealBetter` 原先把 HP/负伤排在敌方剩余血之前 → 带红球时任何狂野自伤都被判比“什么都不做”差，且 DFS 把“结束回合”当最优 → 整回合零动作（用户看到的“野蛮人刚抽牌就结束”）。14b 改为敌血优先。
  2. 转换分支递归时把 `firstTarget/FirstColor` 写死成 `-1`，覆盖了首个出牌动作已选好的目标 → 推演说“先转换再出牌”，执行时 `decisionTarget=-1`、`targetObj=False` → `TryToUseCard` 拒绝。14c 改为沿用第一次动作参数。修复后实跑执行未成功 = 0。
  3. 狂野预检不再禁止“负伤+自伤≥HP”的玩法（若该牌能终结战斗，结束阶段不结算负伤）；无红球才做即死预检。狂野自伤改为先扣格挡。
- `CardQuality`（抓牌/小游戏）、`TryResolveNumberChoice` 的收益分、路线评分等仍是旧的启发式，本轮未动。
### 15.3 实测（证据 `build\incoming\fullauto-0.4.6.36-20261217-0036-r14c\`）
- A=Berserker(Purple/Red/Void)，B=Builder。00:36–00:40 约 4 分钟：A 推演出牌 33、转换 17、**狂野透支 13 次**、胜=True 10、执行未成功 0；B 出牌 41、转换 12、执行未成功 0。四场胜利（A 出牌 8/22/46/69 次），截断时双方存活（HP 20/50、21/50），正在走向新 Enemy；无 ERROR/Exception。
- 联机监测：A 报 1 次 `状态不一致 @#25`（连续1/2，敌2 13/40 vs 17/40），B 0；两端 `状态分叉=0`、`命令队列已经忙了=0`、`丢弃上一回合的ready=0`。本轮是截断而非死亡结算，上一轮“倒下后 TurnGate 再推回合+CommandBattleOver 卡队列”问题本轮未复现也未被验证修复。
- 已关闭 A/B 进程，A 配置已恢复 Steam。中间轮日志归档：`…-20261217-0005-r14-outcome\`（14a）、`…-20261217-0030-r14b\`（14b）。
### 15.4 仍待办（原清单保留 + 本轮暴露）
- 真实数值推演目前只覆盖一回合、直接伤害/格挡/治疗/负伤；未建模能力、抽牌、召唤物、建造转变、特殊效果伤害（SpecialEffect 类）、易伤/减伤等。带标签的“多回合/终局胜率”评估（先真实对局采样统计，再考虑训练）尚未做。
- 骰子目标仍只遍历敌方血段（未扩到负伤/意图/卡牌数字等）；商店测试保留金 8 未删；原地休息未接；遗物/主动遗物未进决策；抓牌/跳过未重做。用户前几轮指出的这些都在待办里。

## 16. 第 15 轮（00:40–01:02）：能量转换语义修正 + 复活后节奏差异分析 + 最新用户指出的核心缺口
### 16.1 用户指出（01:02 及前）：能量转换 = 弃牌换色（不是白拿能量）
- 游戏 `CommandConvertCardToMana`（源码实读）：花 1 枚虚空→染色→`CardDiscardLogic(_card)` 把该牌移出本回合手牌进弃牌堆（Perishable 则耗竭）；多色牌 `Execute()` 里先 `Shuffle(_possibleColorEs)` 再取第一个（随机，不能当自选），只有规则 `ExtraManaWhenConvertMultiColorCard` 才给其他颜色各+1，否则只染第一色。
- 修正 `SelfTest.Outcome.cs` 转换分支：转换即 `mask|(1<<i)` 消耗该牌（不能打出也不能二次转换，模型里一直如此）；多色无额外策略时**不枚举**（游戏随机，旧代码给每个可能色各开分支=虚假自选）；单色按真实色+1；`ExtraManaWhenConvertMultiColorCard` 时其余色也各 +1（读 `RuleManager._alterStrategies`）。
- 构建：**`DiceomancerCoop.dll` 830,464 B / SHA256 `67AC4B3DBB274844133A7D35295D012BD99BCD7C0FDFC40E49D9850FE8DDAD9C`**；79 tests passed。部署 A/B 实跑 00:55:20–00:59:40。
- 实跑证据 `build\incoming\fullauto-0.4.6.36-20261217-0055-r14d\`：
  - A(Berserker)：推演出牌 23、转换 2、狂野 18、胜=True 4、执行未成功 0；B：出牌 40、转换 4、执行未成功 0。中途 3 场胜利，之后又进新战；截断在战斗内（A 最后 HP 9，负伤 25，Oregon 掉到负的日志），未全灭。
  - **联机告警回归**：A 端 `状态不一致=3`、`状态分叉=1`（@#5/#6 连续 2 次，敌血 9/40 等差异），触发一次 `整份重对齐` 后继续；B 端 0。两端队忙=0。说明状态不一致仍偶发（本轮没有改同步层）。
  - 进程已关，A 配置已恢复 Steam。
### 16.2 用户观察：被复活者立刻走，另一个“复活他的队友”原地停一会——是否硬性设定？
- 结论：**不是“救人有后摇/惩罚”的硬性设定**；是自动玩家 `AutoPilot` 状态机节奏不同（源码 `AutoPilot.cs`）：
  - **倒下的 A** 在 `Step.Done` 被 `DeathSync` 撤销倒下后，Tick 直接 `SetStep(Travel)`（L151–157），绕过了 `Settle` 和 `Compare`，也不受 `Age<2.5s` 的移动冷却影响（它刚进 Travel 时节点/奖励界面还需要处理，实际被 LootClicker 点奖励后才走）。
  - **活着的 B（完成击杀、真正把 A 救起来的人）** 走的是正常的 `TickPlay → 这一场打完了 → Settle（L1758：等 6 秒）→ Compare（发摘要/等互发）→ Travel（再等 2.5 秒冷却，L743）`。日志实测：B 00:58:39.459 进胜利结算，00:58:42.492 才 Settle，00:58:48.591 Compare，00:58:51.867 才“走向第1个节点”；A 00:58:39.24 撤销倒下后直接 Travel，00:58:43.461 就先走了。差约 8.4 秒 ≈ 6s Settle + 2.5s 冷却 + 抓奖励/互发。
  - 并且 `SelfTest.Run/Compare` 只是日志比对，不阻止走路；**没有**任何“等队友先走/必须同节点”的门（`TickWaitBattle` 只在本节点 `BattleScope.PlayersHere()>1` 才等；分路时不会互等）。所以这个时间差是纯程序节奏遗留（复活路径绕过冷却/结算步），不是游戏机制。
  - 待办：复活恢复时走与正常胜利一致的节奏或统一去掉这部分不对齐（若用户觉得停太久，可把 Settle 6s 改为只等真实结算即可，不必要等满 6s 才算摘要；复活者也应像被救者那样及时醒来）。
### 16.3 用户核心指出的最大战损漏洞（尚未修，下一轮必做）
- **没主动用骰子遗物**：`RelicTheOneDice` 是特殊主动遗物（`RelicMainType` 可能有专门的 Active 枚举；`RelicHolder.OnMouseUpAsButton→TryActiveRelic→Relic.RelicActive→SendTriggerCommand("RelicActive", causeBusy:true)`，前置 `CanBeActive()` 含充能`relicChargeRNumber>=relicChargeRequirement`、`WorldManager chapterMapName!=TheWorldBetween`、非 busy、UI=NoUIShowing、`CanBeActiveNotInBattle` 和 `LimitedTheOneDiceRelic` 策略下标记次数；`RelicActive()` 内部会进度 `UseTheOneDiceRelic`）。`SelfTest`/`AutoPilot` 目前**完全没调用**任何遗物主动入口。
- **没用骰子改自己的负伤**：`TryResolveNumberChoice` 目前只遍历敌 `healthSections.rNumber`，从不看己方 `SpecialState.Injure` 的 rNumber；用骰子把过高负伤改低是“红球狂野流”压战损/防回合末掉血的关键主动手段，没有它推演就认为“透支→回合末掉大血→不如不打”，用户实测“战损降不下来”。
- **骰子选数没有进战斗推演**：现推演只把至尊骰当工具牌排除（`pc.IsDice continue`）；`TryPlayUtilityDice` 只在普通牌打不出时或 `PlanAndAct` 返回 false 时才用，且选数由 `TryResolveNumberChoice` 事后独立按血量收益挑。正确方向：把“使用骰子卡/骰子遗物（主动/被动）+ 修改哪个 RNumber（敌血/己方负伤/意图/费用等）及改成什么”纳入枚举或至少纳入战损评估：估值=改后真实状态（负伤降低意味着回合末少掉血；敌人血改低意味着更快斩杀），而不是只按回合内收益。
- 用户指出的其它已有待办（交接 14.5/14.6/15.4 仍在）：原地休息、商店保留金、遗物收益入决策、抓牌/跳过重做、倒下后 TurnGate 推回合+CommandBattleOver、状态不一致。
### 16.4 本轮部署/验证状态
- 目前 A/B 游戏内插件是最新 `67AC…`；前几轮 `4FC…`/`7252…` 不再部署。A 配置已还原；无残留游戏进程。

## 17. 第 16–17 轮（01:04–01:56）：骰子选数真实推演 + 主动至尊骰遗物 + 难度包把客人怪血写满的根因修复
### 17.1 已落地代码（源码 `build\baseline\0.4.6-src\Diceomancer.Coop.Plugin\`）
- `SelfTest.NumberChoice.cs`（新，约 430 行）：
  - `EvaluateNumberScenario`：解析当前骰子指令（`SetNumberInstructionRoll`：范围 `GetRNumberPossibleRange.MinValue/MaxValue` 取中点；`SetNumberInstructionAddSub` ±factor；`SetNumberInstructionAddPercent` ceil(hp*(1+pct/100))；Average/ChangeToDiceNumber/Special 未建模）；候选来自 `RollNumberManager.allRNumbers` 中「敌人 healthSections.rNumber」+「己方 SpecialState("Injure").rNumber」，按 `IsRNumberActive/FitRNumberRequirement(config)/当前 IsSelectedRNumberValidOption 委托` 过滤。
  - 把每个候选改动后的真实状态交给与出牌同一套 `OutcomeSearch.EvalEndTurn`（终局结算）与 `Search`（若此刻有手牌/能量则重算一回合最优），`RealBetter` 同序（胜>活>敌血>HP>负伤）。候选只有**严格更优**才 BestWins=true（用于遗物点火预判）；已经进入选数模式时即使都不如不改也选其中最好者（否则游戏卡住等选数）。
  - `ChooseNumberByOutcome`：自动点选，日志“选数（真实推演）：选「…」 old→预期 new｜不改→…；改→…”。已实跑出现选「己方负伤」的日志。
  - `RollWouldImprove`：用遗物自己的骰子 RNumber 构造 Roll 指令预判。
- `SelfTest.cs`：`PlanAndAct` 拆出 `BuildCurrentCards(out energy, out cm)`，供选数时现场重新读手牌/能量并解析真实效果（不再依赖上一次 PlanAndAct 缓存）。
- `AutoPilot.cs`：
  - `TryResolveNumberChoice` 重写为只调用 `SelfTest.ChooseNumberByOutcome`（1.5s 冷却），删除旧“只看敌血段、手工收益分”的 190 行。
  - 新增 `TryActivateRelicBeforePlay()`（TickPlay 在 `Age>=1.2f && CommandIdle` 后、PlanAndAct 前调用）：枚举 `RelicManager.GetAllPlayerRelics()`，筛 `RelicMainType.Active(0)` 且 `CanBeActive()` 的 `TheOneDice`，先 `RollWouldImprove`，只有真实推演存在变好候选才调用游戏原生 `RelicActive()`；未变好则记“至尊骰遗物：真实推演没有变好的候选，本次不点火”（2.5s 冷却）；日志“主动遗物：点燃至尊骰（游戏原生 RelicActive）→ 进入选数”。其它主动遗物（Abacus/BlackStone/DeepThought… 多为被动特效类，只有 DeepThought/WritOfMandate 另 override RelicActive）未处理。
- `SelfTest.Outcome.cs`：修 Resonance 条件——`ApplyPlay(..., int handMask)`，只对手牌中仍在的牌（`~mask & ((1<<Count)-1)`）判定共振，不再把已打出的牌算进手牌；`Plays` 不参与选数候选比较（清零）。
### 17.2 两个关键 bug 的排查结论（实测）
- **骰子遗物误点火**（r16a→r16b 已修）：候选评分里 `Search` 返回的获胜路径 Plays>0 被透传，导致“不改（Plays 0）vs 改（Plays 3）”永远是“改更好”，遗物把 8 血的怪 8→3 后又把 3 血怪往 3 改（实际无效）。后把选数路径的 Plays 清零，只有 EvalEndTurn 真实结果严格更优才点火；r16b 起出现“没有变好的候选，不点火”。
- **联机“一边先打完、另一边没打完”（用户观察打大鹅）：根因找到 = 难度包把客人被打掉的怪血写成满血上限！**
  - 证据（r16b `build\incoming\fullauto-0.4.6.36-20261217-0133-r16b\B-client.log`）：01:37:53.794 `怪 1 段血 0,7,4,1 → 6,8,10,14（总 38/38）（上限已改，重排血条）`、`怪 3 段血 4,2 → 18,22（总 40/40）`，紧接着 `已应用房主第 4 轮难度包：指纹=1:6,8,10,14/38;3:18,22/40`；此时房主那边怪 1 已被打到 11/38、怪 3 已死。随后房主 01:37:54.982 起报 `状态不一致 @#18/#19`（本地敌 12/38,8/40 vs 对方 38/38,22/40）。
  - 代码根因：`EnemySync.ApplyScalePayload` 收到 `EnemyScaleAction.Payload`（内容是 `ScaleFingerprint`=仅各段上限，见 `JoinSectionCaps` 注释“回执只比上限不比当前血量”）却用 `ApplyHpSegments(enemy,id,hpText,…,want,true)` 把它当**当前血量**写回客人；于是每次难易度包（房间人数组变化、敌人集合变化触发 `ScaleEventTick`）就把客人身上的怪回满，而房主没有。之前把它当“状态不一致/异步”是误诊，**不是延迟，是客机 HP 被覆盖**。
  - 修复（`EnemySync.cs ApplyScalePayload`）：先 `SectionValuesOf` 记下客人当前各段，`SetMaxHpOf(enemy,want)` 后 `ScaleSections(enemy, curBefore, oldMax, want)`（与房主 `ScaleNewEnemiesCore` 同语义：按当前值比例搬），再 `SyncSectionFlags/RefreshHealthBar`；不再把上限当当前值。**客人不再被奶满**。
- **打稻草人的“不理解 boss 机制”**（`EnemyScareCrow.cs` 源码）：
  - 开场 `BattleStart`：`SummonEnemyInSummonSlot(birdSlotsList, 2)` 召 2 只乌鸦；`HasCertainAbility("LifeLink")`；注册 `EnemyDieStart` 回调 `CrowDead`：**每死一只乌鸦，稻草人 `SetHealthPoint(GetHealthPoint()-3)`**（这是好事，杀鸟让 boss 掉血）；`SetHealthPoint` 被 override：改值时先 `base.SetHealthPoint(HP±1)`，然后 `_abilityLifeLock.trigger.ImmediateTriggerWithOutEffect()`（LifeLock 保护具体效果需看 Ability 数据）。
  - `NonFirstTurnStart`：偶数回合 `TryToAddSummonBirdIntention()`（按强度 1–3 只，受空槽数限制）；每回合 `InsertIntention(spreadFear, rNumberInfo=clamp(floor(turnCount/2),1,2))`→ 往你手牌塞 `Card_Curse_Fear` 诅咒（意图 `EnemyIntentionAddCard Key_ScareCrow_SpreadFear`）；高进阶（`DifferentIntentionForEnemy`）并且空槽≥2 时还会加 `plusAllAlly` 全敌加数值意图（`AddNumberToAllAllyNumber` 对所有敌人 RNumber 做 `RNumberPlusSub`，临时 ChaosTemp）。
  - 乌鸦 `EnemyBird`：多只在场时 `_maxStrikeCount=4`、单独 1 只时 `_strikeCount=3/_maxStrikeCount=6`；≥4 敌有概率进 Distraction 状态。
  - 我们的 `SelfTest.Outcome` 目前完全没建模：`SummonBIrd` 新召唤乌鸦、`SpreadFear` 塞诅咒、乌鸦死亡让 boss 掉 3 血、LifeLink 能力；所以推演会把召唤/诅咒当没发生，攻防估算偏乐观/错位。这是下一步要做进“真实机制”的部分（至少：每回合召唤数量、鸟死 boss −3、诅咒入牌堆对抽牌/费用的影响）。
- **r17 实跑**（`build\incoming\fullauto-0.4.6.36-20261217-0148-r17\`，SHA `13316BEB…` 837,120 B）：A 出牌28、转换3、狂野18、点燃至尊骰12、选数14、胜=True 9、执行未成功0；B 出牌65、转换6、点燃12、选数15、执行未成功0；**两端 状态不一致=0、状态分叉=0**。B 收到第 8 轮难度包后日志显示客人当前血保留（第 8 轮前 157/260→包后 177/520，并非满血 520；`按同伴的状态改上限`=0 因为客人早已是 520 上限无需再改；`上限已改，重排血条`=0）。但注意 r17 只走到节点 3000 的 Boss_PigKing 战，没打到 Scarecrow，**尚需再测一局带稻草人的验证**。
- **r17 末尾仍暴露旧 bug**：A 在 01:54:19 血量归零倒下后，TurnGate 仍反复“我已倒下，但这一回合（5）过了 N 秒还没结算 → 再推一次（无守卫）”，01:54:34/59 报 `命令队列已经忙了 20 秒以上（1 条：CommandBattleOver）`；B 仍在正常出牌。用户要的“另一边结束战斗”可能与这个 A 端卡死有关（A 倒下后本地 CommandBattleOver async 断链、不再推进）；根因尚未修。r17 A 的日志还有 2 次队忙、0 次丢弃 ready。
- r16a 归档 `...-20261217-0133-r16a`（SHA 87F9…，废弃，含误点火 bug）；r16b 归档 `...-20261217-0133-r16b`（SHA 62C3C6…，含难度包奶满 bug 现场）；r17 归档 `...-20261217-0148-r17`（SHA 13316B…）。
- **部署/配置**：当前 A/B 部署 `13316BEB…`；A 配置已还原 Steam；所有 Diceomancer 进程已关闭。测试运行脚本会临时把 A 改 LAN 并在结束后还原 `build\tmp\dualtest-stage1-20261215\diceomancer.coop.cfg.A.before`；若中途手动 kill 进程需手动恢复（本次已恢复）。
- 备注：运行中用 `[IO.File]::ReadAllText` 读正在被写入的日志会抛占用异常，用 `Get-Content -Encoding UTF8` 即可。
### 17.3 用户最新消息（01:35–01:47，待回应/处理）
1. “联机层异步了，一遍已经结束了战斗，另一边还没有，说明同步存在问题；打大鹅的时候；打稻草人更是不理解 boss 机制” → 已定位大鹅那场：不是延迟，是难度包把客人怪血写回满（详见 17.2），已修并 r17 验证不再出现；同时指出 r17 A 倒下后仍有“我已倒下仍推回合/CommandBattleOver 队忙”的旧 bug。
2. 稻草人 boss 机制已读源码，但规划器未建模（17.2 末）；下一步应把召唤乌鸦、鸟死 boss−3、塞诅咒、LifeLink 纳入推演/策略，并复测带稻草人的战斗。
3. 其它未做仍挂账：联机 TurnGate 倒下推回合/CommandBattleOver 卡队列、状态不一致的根因回归测试、遗物只接了 TheOneDice、原地休息、商店不买、抓牌/跳过重做、Construct/Loaded/Summon/能力等未入推演、发布包重打。

## 18. 第 18 轮（2026-12-17 11:33–14:16；交接补记于 2026-12-31）：倒下后判负循环的修复 + r18 在骰子选数早卡（死亡修复仍未验证）

> 本节优先于 §17 的部署与状态描述。§17.2 把 A 倒下后卡队列写成「CommandBattleOver async 断链」并不准确，真正的循环机制见 18.1。r18 之后没有新的构建或部署：A/B 当前仍部署 `9CC0AC31…`，A 的配置仍是测试用的 LAN。

### 18.1 第 18 轮已落地的代码（已构建部署，但未通过实测验证）

- **根因（比上一轮判断更准确）**：玩家 HP 归零后 `CharacterPlayer.isDead = true`；原版 `CheckWinOrLose()` 在每个命令完成后都会被调用，`isDead` 分支会 `new CommandBattleOver(false)` → 执行 4 帧 → `PlayerDeathConsequence()` → `new CommandGameOver()`，但被 `DeathSync.GameOverPrefix` 拦下（不构造、不执行）。于是 `_isGameOver` 永远为 false，`CommandBattleOver` 完成后 `CheckWinOrLose()` 又再造一个新的；每轮构造还调用 `BattleOverResolveAndCleanAllCommand()` 清队列，把正在进行的阶段链全部清掉。结果：回合号停在死亡时的 5，队列永远 1 条 `CommandBattleOver`，`GetIsCommandBusy` 永远 true。r17 证据：01:54:19–01:55:07 A 端命令忙一直 `1(1)`，`丢弃上一回合的 ready（Turn=6/7/8，当前=5）`，而 B 仍正常出牌。
- **修复 1（`DeathSync.cs`）**：新增 `internal static bool CheckWinOrLosePrefix()`，并在 `DeathSync.Install` 里用 Harmony prefix 挂到 `BattleManager.CheckWinOrLose`。逻辑：`!Ready || !InRun()` 放行；`Hp() > 0` 放行；`rt == null || RosterCount <= 1` 放行；`!TeammateAlive()`（全员倒了或只剩自己）放行；其余情况（自己已倒且还有活着的队友）返回 false 跳过原版判负，节流日志为 `[Coop][死亡] 我已倒下但队友还活着 → 跳过原版判负（不再生成 CommandBattleOver；继续本端阶段推进，等队友打完后自动复活）`。**「继续本端阶段推进 / 回合会前进 / 队友打完后自动复活」是设计意图，尚未实测确认。**
- **修复 2（`TurnGate.cs` 的 `DownWatchdog`）**：旧版在 `_downReleasedTurn == int.MinValue`（本回合根本没 Release 过）时也会自行起计时，6 秒后无守卫调用 `PlayerEndTurnMainPhase()` 再每 5 秒重复一次（r17 01:54:19 起日志实证）。新版：只有 `_downReleasedTurn != int.MinValue`、`_downReleasedTurn == CurrentTurn()`、且还在战斗中才检查；超时后只打一条 warning：`我已倒下，这一回合（turn）放行后已过 N 秒仍未结算 —— 不代推（不再调用 PlayerEndTurnMainPhase；等待原生回合链/队友结算）` 并返回 false，不再推回合。**遗留待复查**：回合推进后是否应在新回合清掉 `_downReleasedTurn`（`Tick()` 里清 `_releasedTurn` 的地方）未确认，可能导致下回合重复 warning，不影响主逻辑但不要当成已修。
- **构建/部署**：`DiceomancerCoop.dll` **837,632 B，SHA256 `9CC0AC31E5AA8F683B8805241D5A3E05ADF3E8CBBFB8016FE9CD23588EDE346F`**；0 errors / 78 warnings；79 tests passed。A/B 两端部署一致。`Diceomancer.Coop.Core.dll` 未变：143,872 B，SHA256 `D45761C0D2E51987…`，mtime 2026-12-15 23:11:45，两端一致。
- 两端启动日志都确认新前缀已装：`[Coop] ✔ 死亡语义：CheckWinOrLose 判负分支已接管（倒下但队友活着时不生成 CommandBattleOver）`（A 11:33:44.541，B 11:33:57.326）。

### 18.2 r18 实跑结果：没走到死亡，早卡在骰子选数

- 运行：`tools\_run_round13.ps1 -SaveA STAGE1A18 -SaveB STAGE1B18`，A host / B client，11:33:58 启动；B 握手日志 `runSeed 19762203`。
- 11:34:24–25 双方打完第一场（A 日志「这一场打完了（出牌 1 次，结束回合 0 次）」）。随后第二场 A 只出了 4 次牌就卡住：
  - 11:34:54.550 B 最后一条实质日志：`按顺序重放同伴出牌：座位0 第4步「Dice」→ Discarded`；此前 B 已 `P1 点了「结束回合」→ 已结束（1/2，等 P0）`，之后一直等 A。
  - 11:34:54.672–673 A 出现十余条同一毫秒的 `[Coop][队友] 骰子进入选数：一个原生数字`（原因未查）。
  - **11:34:54.926 起 A 反复 `[Coop][自驾] 选数：没有候选，本轮不自动选`，约每 1.65 秒一条，一直持续到 14:15:55.029，共 5918 次。**
  - 11:35:15.528 起 A 反复 `[Coop][地图] ⚠ 命令队列已经忙了 20 秒以上（2 条：CommandResolveCard,CommandCardFinish）`，到 14:15:47.480 共 480 次。
  - A 全日志计数：推演出牌 4、胜=True 3、**状态不一致 2**（11:34:52.137 @#5、11:34:53.347 @#7，均为「连续第 1/2 次」，没有连续第二次，所以没触发重对齐）、**跳过原版判负 0**、没有 `本端已倒下` / `自动复活` 记录。B：推演出牌 4、胜=True 2、状态不一致 0、队忙 0。
  - 两端日志最后均为 `[Coop] 已断开`（A 14:15:55.544，B 14:15:55.592 与 14:15:58.363）。此后查进程为 0 个。
- **结论**：本局 A 从未倒下，修复 1 的日志一次没出现，修复 2 也没被触发；**不能用 r18 声称倒下修复已验证，也不能说它失败——根本没考到。**
- **卡住原因未查清**：第 18 轮只改了 `DeathSync` 和 `TurnGate`，理论上不碰选数；r17 有 14 次选数且没卡。不能直接归因于本次补丁，也不能排除。已确认的只是 `ChooseNumberByOutcome` 在选数模式里反复给出「没有候选」并返回 false，原生命令 `CommandResolveCard,CommandCardFinish` 因此一直不完成、B 等 P0。
- **下一步排查方向（未执行）**：在 `SelfTest.NumberChoice.cs` 选数入口打详情——当前选数指令类型（Dice 卡 / 至尊骰遗物 / 其它）、`RollNumberManager.allRNumbers` 的每个 RNumber、敌 `healthSections`、己方 `SpecialState("Injure")`、`IsRNumberActive/FitRNumberRequirement/IsSelectedRNumberValidOption` 各自过滤掉谁，以及触发源为什么在 11:34:54 同时刷了十几条「骰子进入选数」。若确认是「没有可建模候选」，应给一个**兜底选择**（选游戏当前允许的原生候选里至少一个，而不是一直返回 false 把回合卡死）；不能简单恢复旧的手工收益逻辑。不要在没打日志前猜死因。
- **归档**：`build\incoming\fullauto-0.4.6.36-20261217-1133-r18\`。原先是 11:37 的截断快照，本次交接时已用原始完整日志覆盖：`A-host.log` 3,218,392 B（17,138 行，至 14:15:55.544）、`B-client.log` 2,362,918 B（10,713 行，至 14:15:58.363）。

### 18.3 死亡修复的验收标准（下一步必须做）

要找一个「A 血量归零、B 还活着」的实战场景（r17 是 A 约 01:54:19 在 Boss_PigKing 战自然倒下；目前没有测试自杀钩子或读档续玩，需自然打到或另加默认关闭的测试开关）。至少确认：
1. A 日志出现 `跳过原版判负`，且不是刷屏；`CommandBattleOver` 不再反复入队，命令队列不再持续忙。
2. A 的回合号能越过死亡回合（r17 卡在 5）、原生阶段链继续走；B 能正常打完本场（不再因为 A 端本地卡住而永远等不到）。
3. B 清场后 A 出现 `战斗结束自动复活`、人真的起来，并完成 `Win()` / 领奖 / 去下一格；不能只看到复活日志就结束验证。
4. 反向用例：两人都倒 / 单人时仍走原版 GameOver，不被新前缀误拦（`!TeammateAlive()` 放行分支）。单测 79 条没有覆盖这次插件改动（只测 Core），需要补。

### 18.4 当前现场（2026-12-31 21:35 交接写入时）

- **没有 Diceomancer 进程在跑**（查过为 0）。
- **A 的配置仍是 LAN**：`UseSteam = false` / `SteamMode = Off`（r18 测试留下，尚未还原）。正常使用前用备份 `build\tmp\dualtest-stage1-20261215\diceomancer.coop.cfg.A.before` 还原（Steam true / GameAppId）；B 的配置本次未动。
- A/B 部署插件仍为 `9CC0AC31…`；Core 仍为 `D45761C0D2E51987…`。
- 测试存档标签 `STAGE1A18` / `STAGE1B18` 留在 `%USERPROFILE%\AppData\LocalLow\UltraPiggyStudio\Diceomancer\FULLVERSAVE_*`；AutoPilot 只开新局，没有读档续玩逻辑，别指望直接重放。
- 工作目录提醒：当前会话 cwd 是 `D:\游戏\文游`（别的项目），项目根是 `D:\deepseek-harness\default-workspace\diceomancer-coop`；命令请用绝对路径或 `workdir`。

### 18.5 仍然挂账（第 18 轮末更新）

1. **r18 骰子选数早卡**（当前最高优先，修不了它就无法自然跑到死亡场景）：见 18.2。
2. **倒下后判负循环修复未验证**：代码已部署，验收标准见 18.3。
3. **状态不一致**（r18 A @#5/#7 各 1 次，B 0；r17 全称 0）：Core `ActionLog` 在动作派发/入队时采样 `GameStateSampler.SafeFingerprint()`，而敌血等状态走 `EnemySync` 异步通道，两端时序不同就会瞬时不一致；要不要改成静止/收敛后采样未做。涉及 Core/CoopRuntime.cs、DesyncDetector.cs、GameAdapterBridge.cs，改 Core 要重新构建并部署 `Diceomancer.Coop.Core.dll` 到两端。
4. **Scarecrow boss 机制未入推演**（召唤 2 只乌鸦、偶数回合再召、每死一只乌鸦 boss −3、SpreadFear 塞 `Card_Curse_Fear`、LifeLink、高进阶全敌 RNumber+、EnemyBird 多敌/单独攻击数差异）：源码读过，`SelfTest.Outcome` 的 DealDamage/Block/Heal/Recover 模型完全没算这些；难度包奶满修复在 r17 没遇到 Scarecrow，所以这个 boss 也还没实测。
5. 其它旧账：主动遗物只接了 TheOneDice；原地休息 `OnSpotRest` 未实现；商店 `TryResolveStoreChoice` 仍有 `reserve = 8` 且无商品价值评估；抓牌/跳过仍是旧卡质公式；Construct/Loaded/Summon/能力效果未入推演；复活者与救人者节奏不一致（§16.2：复活路径绕过 Settle/Compare/Travel 冷却）；发布包 VERSION/SHA/zip 未更新。
6. 文档卫生：§16.4/§17.2 的部署哈希被本节取代；前面章节若把「已修」写得过于乐观，一律以本节和实测日志为准。

## 19. 第 19 轮（2026-12-31 21:36–22:05）：r18 骰子选数卡死修复 + 死亡判负修复实测验收

> 本节优先于 §18 的部署/验证状态。最新构建 `0E604302…` 已部署 A/B 并双开实跑；A 配置已还原 Steam（UseSteam=true / SteamMode=GameAppId），无残留进程。

### 19.1 构建
- `DiceomancerCoop.dll` **840,192 B / SHA256 `0E604302C6C2274EA684F0A3A9AF083F5477F2E672EBBECF6EC53BA657602ED0`**；0 errors / 78 warnings；79 tests passed。
- `Diceomancer.Coop.Core.dll` 未变（143,872 B / `D45761C0…`）。A/B 两端部署一致。
- 只改了 `SelfTest.NumberChoice.cs` 与 `AutoPilot.cs`（TryPlayUtilityDice 及两个新静态冷却字段）。

### 19.2 r18 卡死根因（已从代码+日志确认）
- r18 11:34:54 A 使用至尊骰卡（`Card_Dice`，掷骰 1..6、期望 3）。当时日志 `结算推演` 显示 `敌血合计 2→2`（场上只剩 2 血敌人），所有候选改数（敌血改到 3/4、己方负伤改高）都不如“不改”。
- `EvaluateNumberScenario` 里 `bestChoice` 只在“严格优于不改”时赋值，于是 `sc.Ok=true` 但 `sc.Best==null`；`ChooseNumberByOutcome` 把这句日志打成「选数：没有候选，本轮不自动选」并返回 false → `isInChoosingNumberMode` 永远为 true，`CommandResolveCard,CommandCardFinish` 一直不完成 → 之后每秒重复、队列一直忙。
- 另一条同样会卡死的路径：至尊骰把最后一个敌人打死/场上已无存活敌人时，`EvaluateNumberScenario` 直接返回「没有存活敌人」（sc.Ok=false）；旧代码同样返回 false。

### 19.3 本轮代码修复
1. **`EvaluateNumberScenario` 增加“候选里最好”兜底**：除严格更优的 `bestChoice` 外，同时记录 `fallbackChoice`（候选之间按 `OutcomeSearch.RealBetter` 取最好，哪怕不如不改）。若没有严格更优候选，`sc.Best` 取 `fallbackChoice`（不再为 null），`sc.BestWins` 仍只在严格更优时为 true（所以 `RollWouldImprove` 的遗物预判语义不变）。
2. **`ChooseNumberByOutcome` 原生兜底 `TryChooseNativeFallback`**：当模型无可用候选（未建模指令/没有存活敌人/候选评估为空）或首选 RNumber 当前不可见时，遍历游戏自己的 `RollNumberManager.allRNumbers`，按原生条件 `IsRNumberActive` + `FitRNumberRequirement(cfg)` + `IsSelectedRNumberValidOption` + `IsVisible` 过滤，优先非 CardBase 拥有的数字；然后设 `_highLightRNumber=(true,rn)`、`_mouseDownRNumber=rn`、调原生 `ChosenARNumber()`，把流程交还游戏。日志：
   - `[Coop][自驾] 选数：模型无可用候选（<原因>），改走游戏原生兜底`
   - `[Coop][自驾] 选数（原生兜底）：选 <owner 类型> 列表#i（当前值=N，指令 …）`
3. **工具牌出牌前预判 `SelfTest.DiceCardWouldImprove`**（AutoPilot.TryPlayUtilityDice 调用）：读 `Card_Dice` 的 `EffectSetNumber.rNumbers[0]` 当掷骰因子，构造 `SetNumberInstructionRoll`（并复制 `SetterRNumberConfig`），跑同一套真实结算推演；只有存在严格更优候选才打出。没有更优目标时日志 `[Coop][自驾] 工具牌：至尊骰当前没有更优的改数候选，暂不打｜…`（同文案不刷屏，2.5s 冷却）。若模型评估失败（`!sc.Ok`）则不拦，交给出牌后的选数兜底。
   - 注意：`DiceCardWouldImprove` 只对带 `EffectSetNumber` 的至尊骰卡生效；其它改数牌仍按原逻辑，进入选数后必有兜底。

### 19.4 实测（证据 `build/incoming/fullauto-0.4.6.36-20261231-2154-r19/`）
- 运行：`tools/_run_round13.ps1 -SaveA STAGE1A20 -SaveB STAGE1B20`；A host 21:54:35、B client 21:54:51，LAN；21:59:41 双方全灭后按失败收场，22:00 左右关闭。
- 日志：`A-host.log` 572,149 B、`B-client.log` 655,891 B + `SHA256.txt`。中途 21:42 的一轮启动被会话机内存爆炸带走过一次（看门狗卡 5s 后进程被杀，非插件路径），21:54 重跑环境内存稳定（空闲 4.2–4.7 GB）。
- **选数修复已验证**：
  - A 21:55:46 打出至尊骰把最后敌人清掉后仍进入选数：21:55:47.125 `选数：模型无可用候选（没有存活敌人），改走游戏原生兜底` → 21:55:47.130 `选数（原生兜底）：选 CharacterPlayer 列表#2（当前值=6，指令 SetNumberInstructionRoll）` → 21:55:52 `这一场打完了（出牌 5 次，结束回合 0 次）`，之后 21:55:48 领奖、21:56:06 走向下一个节点。**旧版在此会永久卡死，新版已打通。**
  - A：推演出牌 27、选数（真实推演）13、原生兜底 2、模型无可用候选 1；B：推演出牌 54、选数 13、原生兜底 0。
  - 两端 `选数：没有候选，本轮不自动选` = **0**、`丢弃上一回合的 ready` = **0**、`命令队列已经忙了` = **0**、`再推一次` = **0**、`状态分叉` = **0**。
  - 状态不一致：A 1 次（21:56:35 @#25，连续第 1/2 次，未升级分叉），B 0 次。
  - 工具牌“暂不打”分支本轮未触发；`工具牌：至尊骰单独使用` 正常出现。
- **§18.3 死亡修复验收（全部拿到实测）**：
  1. **跳过原版判负**：A 21:57:15.760 第一次出现 `我已倒下但队友还活着 → 跳过原版判负…`，到 21:59:39.177 共 **14 次**（每次回合约间隔 2–7 秒，非刷屏）；全程 `命令队列已经忙了`=**0**、`队忙`=**0**，`CommandBattleOver` 不再反复入队。
  2. **回合链继续**：A 21:57:16.174 记录 `本端已倒下，停止自动出牌/结束回合`；之后日志持续出现 `我已倒下：绕过 SendEndTurnCommand 的两道守卫，直接用 PlayerEndTurnMainPhase 结算本端（观战画面才会继续）`（21:59:17/29/39）。没有 `再推一次`、没有卡在死亡回合的 `丢弃上一回合的 ready`。
  3. **队友清场后真实复活并恢复流程**：21:57:27.851 A `战斗结束自动复活 3 / 6（50%）` → `已从"死"撤回到"活"` → 21:57:27.854 `已复活，恢复自动流程` → 21:57:31 `Win()` → 21:57:31 领奖界面 → 继续战斗/走图；21:58:14 再次 `Win()`，21:58:57 进 Boss 节点 3000。
  4. **反向用例（全灭走原版失败、不复活）**：21:59:06 A 再次倒下，21:59:41.671 B 也归零 → A 21:59:41.598 / B 21:59:41.671 两端均 `全员都倒下了（没有活着的队友）→ 这一局结束`；B 21:59:42.165 `检测到游戏结束/结算，停止自动出牌`；A 因已因倒下置 Done 不再有自驾日志。**21:59:42 之后两端无任何复活/跳过判负/再推回合**（A 0 条，B 1 条仅为 21:59:42 的停止自动出牌）。
  5. 本局最终在节点 3000 附近团灭，**未通关**；这是 4–5 场战斗 + 复活 + 失败收场的一局，不是单场脚本验证。

### 19.5 仍未完成（原 §18.5 挂账继续）
1. **状态不一致**偶发仍在（本轮 A 1 次、未升级；Core `ActionLog` 在派发/入队时采样的时序问题未改）。根因方向仍是“等收敛/静止后采样”或敌人状态显式版本/order key；涉及 Core 改动。
2. **Scarecrow boss 机制**未入推演（本轮日志终点是节点 3000，无法确认是否遇到稻草人；难度包奶满修复的 r17 结论也未在 Scarecrow 场景复测）。
3. 商店 `reserve=8` 与商品价值评估未改；原地休息 `OnSpotRest` 未实现；主动遗物仅 TheOneDice；抓牌/跳过仍是旧 CardQuality 公式；Construct/Loaded/Summon/能力牌未入真实结算推演；复活者与救人者节奏差异（§16.2）未对齐。
4. **发布包已重打**（见 §19.6）；Steam 跨机、三人及以上、旧 CoopSave 兼容仍未验证；12-15 的两份历史文档保留当时的 `2E6F…/C0C7…` 记录，已在文首标注以 §19 为准。

### 19.6 完整包重打（2026-12-31 22:05 之后）
- 目录 `build/dist/DiceomancerCoop-0.4.6.36-full/` 的 `DiceomancerCoop.dll` 已替换为 `0E604302…`（840,192 B）；`Diceomancer.Coop.Core.dll` 仍为 `D45761C0…`（143,872 B）。
- `VERSION.txt` 已重写：Built 2026-12-31、包含最新插件/Core/LiteNetLib/BepInEx 哈希、r19 双开验证摘要、自 12-15 包以来的主要改动与仍存问题（明说不是完整通关证明、Steam 双机未复测）。
- 新 `build/dist/DiceomancerCoop-0.4.6.36-full.zip`：**1,179,886 B / SHA256 `e78c7c4d7a23c54c28b5432e028137a88a1e5de1402a455af23287f122fdefa7`**；zip 内 27 个文件与目录完全一致（无漏文件），包内 `DiceomancerCoop.dll` 哈希核对为 `0E604302…`。`DiceomancerCoop-0.4.6.36-full.zip.sha256.txt` 已同步更新。
- 旧包备份：`build/backups/DiceomancerCoop-0.4.6.36-full.pre-r19-20261231.zip`（1,154,228 B，原 `C0C7…`）。

## 20. 第 20–24 轮（2026-12-31 22:05–22:40）：商店去保留金 + 遗物界面卡死修复 + 后进战 HP 设值/伤害变化量暂存回放

> 本节优先于 §19 的构建/包/验证状态。最新源码构建 `7E07DD94…` 已部署 A/B 并跑过 r24；A/B 已关闭，A 配置已还原 Steam（UseSteam=true / SteamMode=GameAppId）。

### 20.1 构建（按时间）
- `D983C566B4C93C0C11F0C1BBB08E49D662E20A1C6F11156C4A81C26E7E88412B`，840,704 B：商店去保留金 + 卡牌牌质门槛（r21 用）。
- `A843F6F01D0CEEFB68FCA14DD4A76F3229AF2C9889C28FF0FB1F1D008F194E68`，842,752 B：再加 LootClicker 每界面重置/15s 重试 + HP 设值暂存回放（r23 用）。
- **`7E07DD941826083BCFBB3D16A04E519F4BDA95BF039A0FB3073FB0102E843538`，843,776 B**：再加伤害变化量（EnemyHpDeltaAction）暂存回放，统一装进一个按到达顺序的队列（r24 用；当前最新）。
- Core 未变：143,872 B / `D45761C0…`；79 tests passed；A/B 部署哈希与源码 Release 一致。

### 20.2 商店：删掉测试保留金 + 卡牌按牌组均价过滤（代码 + 实测）
- `AutoPilot.TryResolveStoreChoice` 删掉 `const int reserve = 8`，改为 `price <= money` 即可买；遗物优先，卡牌仅当 `SelfTest.CardQuality(card) >= 牌组均价` 时买（`SelfTest.DeckAverageQuality()` 新方法，读 `CardManager.GetAllPlayerCards()` 的牌质均值；读不到时不拦截）。日志：`商店购买 relicSlots 价格 8（余钱 13→约 5，遗物优先）`、`商店购买 cardSlots 价格 3（余钱 5→约 2，卡牌牌质 120，牌组均价 110）`。
- **r21 实测**（`build/incoming/fullauto-0.4.6.36-20261231-2210-r21-shop/`）：A 22:12:20 买 relic 8 金、22:12:21 买 card 3 金（牌质 120/均价 110），余钱 13→5→2 后离开；B 22:12:17/18 同样买 relic 8 + card 3（牌质 110/均价 110）。**自然金币（无测试加金）真实购买成功**。r24 也各出现 1 次商店购买。

### 20.3 遗物/奖励界面卡死（用户报告“没有选遗物”）—— 控制流 bug，不是接口/识别问题
- 现象：r22 A 在 22:22:30 报 `[Coop][宝物] 试了 30 次宝物界面还没走完，放弃自动处理` + `侦察（宝物卡住）`；当时 22:20:50 之后没有任何 `点了宝物包裹按钮` 日志。UI 转储：`LootScene/LootPackages/LootPackage(Clone)` 下有 2 个 `Loot.LootOption`，另有 `CardPickPanel/SkipButton`；阶段=领奖，宝物界面=1，节点=1:17。B 同时正常领奖/抓牌/离开。
- **根因**：`LootClicker._acts` 只在“界面已关闭且之前放弃过” (`if (scene inactive) { if (_gaveUp) { _gaveUp=false; _acts=0; } }`) 时清零；正常走完的界面从不清零，于是**整局累计**的动作数到 30 后，新界面第一帧就命中 `_acts>=30` → `_gaveUp=true`，而 `_gaveUp` 在界面仍活动时永远 `return true`，不会重试。也就是“放弃判断做了，但没接回行为”。不是点不到/选不了：同一局 22:20:31 `点了宝物包裹按钮` → 22:20:33 `拿起第 1 件宝物` → 22:20:35 `决策抓牌：BloodRain（牌质 220）` 说明这条 UI 链路可用（`LootOption.ChooseLootOption` → `GenerateLootOption` → `LootRelicOption.OnMouseUpAsButton`，拿第一件遗物）。
- **修复**（`LootClicker.cs`）：加 `_sceneActive` 锁存；界面每次变为不活动或从非活动变活动时，`_acts/_lastAction/_gaveUp/_retryAt` 全部清零（每界面独立计数）；`_acts>=30` 只进入 15 秒熔断（`_retryAt = now+15`），到时自动 `熔断等待结束，重新尝试自动处理宝物界面` 并继续重试，不再永久停手；`ResetCounters` 同步重置。日志从“放弃自动处理”改为“暂停 15 秒后重试（不放弃）”。
- **r23 实测**（`build/incoming/fullauto-0.4.6.36-20261231-2224-r23-lootbuf/`）：A 宝物动作=**33**、`遗物拿取=3`、`暂停 15 秒/放弃自动处理` = **0**；32 次时仍在 `22:30:38 点包裹→22:30:40 拿起第 1 件宝物`，之后到第二章（章节=1，深度=2）继续领奖/抓牌。旧阈值 30 已越过且不再放弃，修复生效。
- 仍待做：遗物间**价值比较**（当前仍是“拿第一件”）；这是决策层增强，与卡死无关。

### 20.4 后进战窗口丢血量变更（正常联机就会遇到）—— 设值与变化量都要暂存回放
- **r21 证据（绝对值设值丢失）**：B 22:11:57 在节点 5004 先开打；A 22:11:59 才到、22:12:00.47 才生成敌人。B 22:12:00.005 广播 `本机把怪 1 第 3 段血设成 5/12（怪总 23/30）`，A 22:12:00.007 记 `忽略 P1 的血量设置（他在另一场战斗里）`（此时 A `LocalBattleId=-1`）→ A 以 30/30 开战，与 B 的 23/30 差 7 血，@#4/#5 不一致后整份重对齐。根因：`BattleScope.SameBattleAs` 在“还没进战”时返回 false，`ApplyHpSet` 直接丢弃；不是采样时序。
- **r23 证据（伤害变化量丢失）**：只给 HP 设值加暂存后，22:31:23.477 A 成功 `P1 的血量设置先到、本机还没进战（同节点 1014）→ 暂存怪 1 第 1 段 = 6`，22:31:24.620 回放（72→42）+ 下一条设值把血打到 14/72，这段对上了。但 22:32 又出现 @#155：A 300/300 vs B 292/300（Boss 节点，B 22:32:12 已开打、A 22:32:33 才生成敌人）。查代码：伤害窗口内 `EnemySync.OnNumberWritten` 因 `DamageEvents.InDamage` 不发放绝对值设值，发的是 `EnemyHpDeltaAction`（变化量）；`ApplyHpDelta` 同样因 `SameBattleAs` false 直接丢。**只接绝对值不够**。
- **修复 v2（`7E07DD94…`，`EnemySync.cs`）**：统一 `PendingHpOp` 队列（`_pendingHpOps`，字段 IsDelta/Set/Delta/Node/FromPeer/到达 Seq/At；60s 过期、上限 256）。`ApplyHpSet` 与 `ApplyHpDelta`：若 `FromPeer` 不满足 `SameBattleAs`，但对方状态在“我的当前节点”（`NodeIndex==myNode || BattleId==myNode`）且本地 `!AnyEnemy`（敌人尚未生成），就把操作入队而不是丢。`EnemySync.Tick` 开头（全量广播之前）调 `ReplayPendingHpOps()`：本地敌人一出现，按 Seq 顺序回放；`ApplyHpSet/ApplyHpDelta` 入口在本地已进战且队列非空时也先回放再处理实时新操作（保证不出现“新的先应用、旧的又补一遍”）。日志：`P1 的伤害变化先到、本机还没进战（同节点 N）→ 暂存…` / `回放暂存的伤害变化：… ΔN`（设值同理）。`Reset()` 清队列。
- **验证状态**：
  - HP 设值暂存回放：r23 `A843F6F0` 实测通过（22:31:23→24，节点 1014；回放后 72→42 再→14，与 B 一致，之后无该动作不一致）。
  - 伤害变化量暂存回放：`7E07DD94` 仅编译 + 79 tests；r24 双开中**未命中该窗口**（全程 `伤害变化先到=0 / 血量设置先到=0 / 回放暂存=0`），尚未实测；下一轮需专门等“一人先打 1–2 秒、另一人后进同节点”的场景验证。

### 20.5 r24 实测与仍存的状态不一致（不是进战竞态）
- 证据归档：`build/incoming/fullauto-0.4.6.36-20261231-2234-r24-hpdeltabuf/`（A 418,694 B / B 537,408 B，至 22:39:16 关闭）。
- 22:37:16.673 @#26：本地 `敌1 36/38,敌2 21/40,敌3 21/40` vs 对方 `敌1 36/38,敌2 24/40,敌3 21/40`（差在敌2 3 血）；22:37:17.199 @#27：本地 `敌1 36/38` vs 对方 `敌1 35/38`。
- 时序：A 在 22:37:16.422 已应用 B 的 Δ3（敌2 18→15），17.167 应用 Δ1（敌1 4→3）；而 B 同一动作的校验和采样仍是旧值（24/40、35/38）。这是**异步伤害事件与“动作完成即采校验和”的时点差**（旧问题，本轮未改 Core/采样逻辑），不是 20.4 的进战丢包（r24 没触发暂存）。连续 2 次后 22:37:17.205 触发一次整份重对齐，之后双方继续打到 22:39:16 未再报不一致；当时是第 3 场打完后的长战斗（节点 9000），A/B 仍存活，**非团灭/通关**。
- 该问题仍在 §19.5 挂账：方向是“收敛后采样”或给敌人状态/校验加快照版本，涉及 Core 与 CoopRuntime，尚未做。

### 20.6 r22/r23/r24 归档与现场
- 归档：`...-20261231-2215-r22-loot/`（A 761,037 B / B 872,521 B，22:23:46 复制，含遗物卡死现场与用户手动跳过后的续跑）；`...-20261231-2224-r23-lootbuf/`（22:34:50 复制，含宝物 33 次 0 熔断 + 暂存回放命中 + @#155 变化量丢失证据）；`...-20261231-2234-r24-hpdeltabuf/`（22:39:51 复制）。
- 22:40 左右已关闭 A/B（`remaining=0`）；A 配置已还原 Steam/GameAppId；B 仍 LAN。
- 尚未完成仍为：变化量暂存路径实测；状态不一致根治；Scarecrow 机制入推演；原地休息、TheOneDice 以外主动遗物、抓牌/跳过重做、遗物价值比较、Construct/Loaded/Summon/能力牌入推演、复活/救人节奏；Steam 跨机与完整通关。

### 20.7 完整包重打（第 24 轮）
- `build/dist/DiceomancerCoop-0.4.6.36-full/` 内插件已换为 `7E07DD94…`（843,776 B）；VERSION.txt 重写（Built 2026-12-31，含 r21/r23/r24 验证边界与已知残余问题）；Core 仍 `D45761C0…`。
- 新 zip：**1,182,044 B / SHA256 `aab713e08e0766bf456211e825399dfcc5b0b63c9bfc6b65af161cbfb9c5e19a`**；27 个文件与目录一致、无漏文件；`.sha256.txt` 同步更新。
- 备份：`build/backups/DiceomancerCoop-0.4.6.36-full.pre-r24-20261231.zip`（第 19 轮包 1,179,886 B / `E78C…`）；`...pre-r19-20261231.zip`（原 12-15 包 `C0C7…`）。

## 21. 第 25–26 轮（2026-12-31 22:46–23:00）：倒下队友看牌库被“命令队列忙”静默丢弃 → 倒下观战 UI 排队

> 本节优先于 §20 的构建/包/现场状态。r26 双开已于 23:00:24 团灭收场，23:01 已关闭并归档（`build/incoming/fullauto-0.4.6.36-20261231-2254-r26-downuihook/`）；**r27 自 23:02:24 起用同一构建再次双开，截至 23:08:19 仍在运行**（见 §21.6）。A 配置仍为 Steam。

### 21.1 构建
- **`DiceomancerCoop.dll` 845,824 B / SHA256 `6AE0A76DC751D4B6223715098D35B367C74291B61708140DEBBA9896988262B8`**；0 errors；79 tests passed；`Diceomancer.Coop.Core.dll` 未变 `D45761C0…`。
- 新文件 `DownedUiHooks.cs`；在 `CoopHooks.InstallAll` 中 `RestHooks.Install` 之后调用 `DownedUiHooks.Install(harmony)`。A/B 两端已部署一致。
- r25（22:46–22:53，部署 `7E07DD94…`）只用于复现/取证；r26（22:54:49 启动，部署 `6AE0A76D…`）运行中。

### 21.2 现象与根因（r25 证据）
- 用户：“手动查看一台倒下机子的牌库，好像会卡住，偶尔”；补充：“似乎是回合开始后不能动，开始时，还没打牌的时候能重新动”。
- r25：A 22:49 左右倒下后，进程没有卡死（日志时间戳最大间隙 < 2.1s，`主线程卡住=0`，`命令队列已经忙了=0`）。但 A 的 `[地图]` 采样在最后 200 条里 **148 条 `命令忙=1`、0 条 busy=0**（直到采样时点）；细看节奏每约 18 秒循环：忙 10–13 秒、空闲约 8 秒，例：`22:51:25–38 忙 → 22:51:38 空闲 → 22:51:45–56 忙 → 22:51:56 空闲 → 22:52:05–15 忙 → 22:52:15 空闲 → 22:52:24–29 忙 → 22:52:29 空闲`。
- 游戏源码 `UI/UIManager.cs:168 TryToSendChangeUiCommand(UIChangeInfo)`：
  ```
  if (!PlayerCommandHandler.Instance.GetIsCommandBusy())
      new SubCommandChangeUI(uiChangeInfo);
  ```
  **忙时直接丢弃请求，不入队**；`PlayerDeckButton()`（L350）与 `ShowPlayerDeck()`（L374）都走它，关闭牌库（ShowCards→NoUIShowing）也走它。`Command.SubCommandChangeUI` 构造即 `EnqueueSubCommand`。
- 所以：A 倒下后本端仍要替观战画面跑每回合的敌方行动链（`TurnGate.AutoPassWhileDown` → `Release` → `PlayerEndTurnMainPhase`），队列忙时玩家点“看牌库/关牌库”被原版静默丢掉，只有空闲窗口（即“开局还没出牌/轮到自己空闲”）才能生效。**这是倒下观战 UI 被命令忙守卫挡住，不是主线程卡死、不是牌库数据损坏。**

### 21.3 修复（`DownedUiHooks.cs`）
- Harmony prefix 挂 `UI.UIManager.TryToSendChangeUiCommand(UIChangeInfo)`。
- 仅当 `DeathSync.SelfDown == true`，且请求状态为 `ShowCards` / `Book`（或当前 `_uiShowingMenuState` 是 `ShowCards`/`Book` 且请求为 `NoUIShowing` 用于关闭），且 `PlayerCommandHandler.GetIsCommandBusy()` 为真时：跳过原版，手动构造 `Command.SubCommandChangeUI(uiChangeInfo, isEnqueue:true)` 入队，等当前子命令链收尾后执行；日志（1.5s 节流）：`[Coop][界面] 已倒下且命令忙：UI 切换（ShowCards）进队，等当前动作收尾后打开/关闭`。
- 不忙时：走原版；活着时：完全走原版；其它 UI 状态（Map/Tutorial/战斗流程用的 NoUIShowing）：完全走原版。**不碰出牌、回合、伤害、网络同步。**
- r26 启动日志两端都确认安装：A `22:54:51.961`、B `22:55:08.535`：
  `[Coop] ✔ 界面：倒下观战时看牌库/图鉴的请求不再因命令忙被丢弃（忙时排队执行）`
- **验证状态（截至 r26 结束仍为 0 次点击样本）**：`已倒下且命令忙` 仍=0。r26 中 A 22:57:59 倒过一次、22:58:07 `已复活，恢复自动流程`；22:59:20 再次倒下，23:00:24 双方全灭收场。下一步：A 倒下且命令忙时手动点牌库/图鉴，确认 ①日志出现 `已倒下且命令忙：UI 切换（ShowCards）进队…`；②牌库在当前动作收尾后能打开；③关闭牌库也能在忙时生效；然后才能说修复已验证。

### 21.4 r26 其它实测
- **进战前 HP 设值暂存回放再次命中**：22:56:22.078 A `P1 的血量设置先到、本机还没进战（同节点 1002）→ 暂存怪 1 第 3 段 = 5`；22:56:22.650 `回放暂存的血量设置：P1 怪 1 第 3 段 = 5`、`怪 1 第 1 段 = 7`（同节点 1002，进战前已暂存）。这说明 §20.4 的设值暂存路径在 6AE0A76D 构建仍工作，且该动作未报不一致。
- `伤害变化先到` / `回放暂存的伤害变化` 仍=0：**伤害变化量暂存路径仍未在真实运行中命中**（上轮未验、本轮也未验）；代码保留，需专门找“双方几乎同时进战、先到者用纯伤害削减”样本。
- 到 22:59:24：两端 `状态不一致=0`、`状态分叉=0`、`暂停 15 秒=0`；A 22:57:59 倒 → 22:58:07 复活 → 22:59:20 再倒；节点 9000 战斗内；未团灭、未通关。
- r25 归档：`build/incoming/fullauto-0.4.6.36-20261231-2246-r25-downdeck/`（含倒下后队列忙的完整证据）。
- r26 结束：23:00:24 两端 `全员都倒下了 → 这一局结束`（团灭，不是通关）；全程 `状态不一致=0、状态分叉=0`。已归档：`build/incoming/fullauto-0.4.6.36-20261231-2254-r26-downuihook/`（A 507,389 B / B 652,330 B）；23:01 已关闭 A/B（remaining=0），A 配置已还原 Steam/GameAppId。

### 21.5 完整包重打（第 26 轮）
- 包内插件换为 `6AE0A76D…`（845,824 B）；VERSION.txt 已更新（含 r26 验证状态与“牌库 UI 钩子待手动确认 / 变化量暂存未实测”的明示）；zip **1,183,176 B / SHA256 `3738c39805b3ca9387627d39cef82c926352a13fb6eaa78db2d249f6b5ec98e0`**；27 个文件与磁盘一致；`.sha256.txt` 已更新。
- 备份：`build/backups/DiceomancerCoop-0.4.6.36-full.pre-r26-20261231.zip`（第 24 轮包）；更早的 `pre-r24-…`、`pre-r19-…` 仍在。

### 21.6 r27（23:02:24 起，同一构建 6AE0A76D）运行中记录（截至 23:08:19）
- 双开 A 23:02:24 / B 23:02:40，保存标签 `STAGE1A27 / STAGE1B27`；**仍在运行**，未关闭未归档。A 配置仍为 Steam/GameAppId。
- 到 23:08:19：6 场胜利，双方跨入下一张图（章节=1，深度=1）；A 50/50、B 50/50 均存活，正在走向 Enemy；A 的 `本端已倒下=0`。
- **HP 设值暂存回放再次命中**：23:03:28.638 A `P1 的血量设置先到、本机还没进战（同节点 5004）→ 暂存怪 1 第 3 段 = 1`；23:03:28.770 回放 `怪 1 第 3 段 = 1`、`怪 1 第 1 段 = 8`；该动作无状态不一致（这是设值路径第 3 次实测，r23/r26/r27）。
- **伤害变化量暂存仍未命中**：r27 `伤害变化先到=0 / 回放暂存的伤害变化=0`。
- **旧的状态不一致又出现**：A 到 23:08:19 累计 `状态不一致=3、状态分叉=1`（B 0）。23:06:26.900 @#62 与 23:06:27.315 @#63：本地 `敌1 1/60,敌2 34/40` vs 对方 `敌1 5/60,敌2 34/40`（差在敌1 4 血，连续 2 次后 23:06:27.320 整份重对齐）；之后 23:08:09.996 @#93 又有 1 次未升级。时序证据：B 23:06:26.267 `广播变化量：怪1 第3段 5→1（Δ4）`，A 23:06:26.278 已应用；而 A 在 #62 采样时本地已是 1，B 同序号校验仍给 5（异步伤害事件与逐动作校验采样的时点错位，非进战暂存失败）。这再次说明“采校验和的时点”是下一步要根治的重点。
- **倒下看牌库 UI 钩子仍未实测**：`已倒下且命令忙=0`（A 在 r27 还没倒下，也没人点）。r27 保持运行，可直接用来验证：等 A 倒下且命令队列忙时在 A 端点牌库/图鉴，看日志是否出现 `已倒下且命令忙：UI 切换（ShowCards）进队…`。

## 22. 第 28–29 轮（2026-12-31 23:11–23:25）：敌人 HP 变化量纳入动作序 + 多段伤害批动作（Kind 42）→ 状态不一致大减（剩跨图/入场瞬时）

> 本节优先于 §21 的运行/构建/包状态。r27 已于 23:09:52 团灭收场并归档关闭；r29 自 23:17:01 起用最新构建运行中（截至 23:25:12 仍在跑）。

### 22.1 构建
- 中间版 `2BC37EA776BB60D99CA0A704B34507DEA4221E8BA4D498D625872FC9FEC684D9`（846,336 B）：只把 HP 设值/单段变化量改走有序动作（r28）。
- **当前版 `092A0EE0DA77423EA6C797C1730EBBC1AA26C49232708DDF1479A89FAB5FDFB9`（847,360 B）**：再加 `EnemyHpDeltaBatchAction`（Kind 42）多段原子批动作（r29 用，仍在运行）。
- 79 tests passed、0 errors；Core 未变（`D45761C0…`）；A/B 两端已部署一致。

### 22.2 根因与改动（为什么“数值型不一致”/ r28 @#54 会出现）
- 逐动作校验和挂在 `ActionLog.Applied`（有序动作）上采；但敌人血量变更原走 `Sync.Send → rt.SubmitStateChange`（**Control 通道，不进 ActionLog、不占 seq**）。两端各自按收到 Control 的时间应用，于是同一 seq 的校验和可能一边已含这笔血量、一边还没含。r27 的 @#62/#63（敌1 本地 1/60 vs 对方 5/60）即此类。
- **改动 1（`Sync.cs`）**：新增 `SendOrdered(action)` → `rt.SubmitAction(action)`（失败才退回旧状态通道）。`EnemySync.EmitHpSet`（EnemyHpSet，Kind 39）与 `DamageEvents`（EnemyHpDelta，Kind 40）改走它；两种 Kind 的编解码/执行器分支原本就存在，无需改 Core。
- **改动 2（`EnemySync.cs` + `GameAdapterBridge.cs` + `DamageEvents.cs`）**：r28 实测说明“单段有序”还不够——一次伤害事件可同时打掉同一只怪的多段（例：StoneAxe 2 段）。发送端本地两段同时变化，接收端逐段应用，第一段 delta 的校验和会是 5/40 vs 6/40（r28 @#54 实测；@#55 才追上并“对上”）。因此：
  - 新增 `ActionKind.EnemyHpDeltaBatch = 42` 与 `EnemyHpDeltaBatchAction { EnemyId, int[] Sections, int[] Deltas, int[] From, int[] To, Cause, FromPeer }`；`GameActionCodec.KindOf/KindType` 与 `GameActionExecutor` 各加分支 → `EnemySync.ApplyHpDeltaBatch`。
  - `EnemySync.ApplyHpDeltaBatchArray` 在同一 `_applying`/Suppress 窗口里一次性应用所有段、夹到 `[0, 段上限]`、更新 `_hpSeen`、刷新血条，之后只调用一次 `CheckDeathIfDead`/`PlayHitFeedback`；`ApplyHpDelta(single)` 改为委托同一数组实现（旧报文兼容）。未进战窗口的批内各段会拆成单段 `PendingHpOp` 暂存（沿用 §20.4 的回放机制）。
  - `DamageEvents` 的后置钩子现在把同一怪一次伤害产生的所有非零 delta 合并成**一条**有序批动作发出，并逐段打日志 `广播变化量（批量 N 段）…`；单段时也走批动作（日志标“单段”）。

### 22.3 r28 实测（2BC37EA7，仅有序单段；已被 r29 取代）
- 归档：`build/incoming/fullauto-0.4.6.36-20261231-2312-r28-orderedhp/`。
- 证实“单段有序”仍不够：23:14:31.539 A `#53 CommandPlay`（StoneAxe）→ 31.734 `#54 EnemyHpDelta 怪2 第1段 Δ1`、31.736 `#55 EnemyHpDelta 怪2 第2段 Δ1`；A 的 `#54` 校验和已是 5/40（本地两段都变了），B 的 `#54` 还是 6/40（只应用第一段），`#55` 才“又对上了”。另 23:13:43 @#23/#24：A `本地 敌=1:2/60` vs B `对方 敌=分场` —— 与血量数值无关，是 `PlayerStateSync` 心跳还没把对方标成同场，`SharedWorldSample` 一端算敌人、一端算“分场”（r28 前 2 分钟的 6 次不一致/2 次分叉里包含这一类）。

### 22.4 r29 实测（092A0EE0，批动作；截至 23:25:12 仍在运行）
- 启动 A 23:17:01 / B 23:17:17，保存标签 `STAGE1A29 / STAGE1B29`；A/B 仍存活（A 29/50、B 33/50，章节=1 深度=1 走向 Enemy），**未关闭未归档**；A 配置 Steam/GameAppId。
- 到 23:25:14：**9 场胜利**；A `批量应用完毕=10`、B `=11`；`未处理的动作类型=0`、`有序发送被拒=0`、`执行动作时抛异常=0`、`整份重对齐=0`、`状态分叉=0`；`状态不一致=2`（都是连续 1/2，均在下一动作“又对上了”，未升级）。
  - @#179（23:22:15.006）：`本地 敌=分场;图=39`（私有 HP -1/金币0/牌库0/层-1，跨图拆图瞬间）vs `对方 敌=分场;图=46`（HP50/层18）——**章节切换采样时点**。
  - @#282（23:25:14.486）：A 刚进入 1:1 战斗（节点 1:1，A 本地开战前对齐时敌人满血 1:24,30,36,36/126；B 早已在打，已把怪打到 89/126），A 先应用了 P1 的 Δ4（24→20），本地 122/126 vs 对方 89/126；23:25:17.273 @#283 `✔ 状态又对上了`。这说明**入场窗口的暂存/历史伤害在第一个动作采样前还没全部回放**——数值型不一致仍会以瞬时 1/2 形式出现，只是不再连续升级。修法方向：在 `Log.Applied → PublishCheckpoint` 采样前先 flush 暂存的 HP 操作（需 Core 加一个 pre-sample 回调或等价机制），而不是等到 Tick 或下一次 HP 操作才回放。
- 结论：多段批动作修复已生效（批动作两端正常应用、无未知类型/异常）；r27 曾连续升级的 `1/60 vs 5/60` 类多段差值在 r29 9 场里没有再出现；但**“状态不一致”整体尚未根治**，仍剩跨图与后进入场两类瞬时误报/真实滞后。
- `本端已倒下=0`、`已倒下且命令忙=0`、`先到、本机还没进战=0`：r29 尚无倒下，也无进战前暂存/纯变化量暂存样本；`DownedUiHooks` 点击分支仍未实测；伤害变化量暂存（进战前）仍未实测。**但注意：本版已经不再使用 Control 发 EnemyHpDelta/EnemyHpSet，旧的“变化量暂存”路径只在有序动作到达时本地未进战（同节点）才可能触发；如果有序动作到达时本机还没进战，`ApplyHpDeltaBatchArray` 仍会走暂存回放。**

### 22.5 r27 收尾（补记）
- r27 于 23:09:52 两端 `全员都倒下了 → 这一局结束`（8 场胜利，A 生前 1 次倒下未复活，0 次 UI 点击）；归档：`build/incoming/fullauto-0.4.6.36-20261231-2302-r27-deltawait/`（A 744,747 B / B 845,359 B）；随后已关闭并还原 A 配置。

### 22.6 仍待解决 / 下一步
1. **章节切换/入场“同场心跳”瞬时不一致**：@#179（拆图时图数 39 vs 46）、r28 @#23/#24（敌 vs 分场）。根因是 `SharedWorldSample.Enemies()` 用 `BattleScope.CountWithMe`（依赖 `PlayerStateSync` 心跳）把敌人折成“分场”，且拆图/切章时一端的世界已换、一端还没换。方向：采样器在“切图/战斗过渡”期间不参与或带过渡态，或把同场判断改成不依赖滞后心跳的节点+战斗身份；不要简单调大 DivergenceThreshold。
2. **纯伤害变化量/进战前暂存的实测样本** 仍未拿到（本版改动后更少走这条路）；需要专门样本验证。
3. **倒下看牌库 UI 钩子** 仍需手动点击样本（`DownedUiHooks` 已装，r26/r27/r29 均无点击）：r29 正运行，A 倒下且命令队列忙时点牌库/图鉴，日志应出 `已倒下且命令忙：UI 切换（ShowCards）进队…`。
4. 其余旧账：Scarecrow 机制入推演、原地休息、TheOneDice 以外主动遗物、抓牌/跳过/遗物选择价值重做、Construct/Loaded/Summon/能力牌入推演、Steam 跨机、完整通关。

### 22.7 完整包重打（第 29 轮）
- 包内插件换为 `092A0EE0…`（847,360 B）；VERSION.txt 已更新并**改正为准确表述**（through round 29；状态不一致大减但未消除：@#179 跨图、@#282 后进入场，均 1/2 未升级；UI 钩子/纯变化量暂存未实测）；zip **1,184,156 B / SHA256 `613486de55fbd4b3804871723b4ee5a9db02ccb348ddf9e742a35f5a1eac0647`**；27 个文件与磁盘一致；`.sha256.txt` 已更新。
- 备份：`build/backups/DiceomancerCoop-0.4.6.36-full.pre-r29-20261231.zip`（第 26 轮包）；更早 `pre-r26-…`、`pre-r24-…`、`pre-r19-…` 仍在。

## 23. 第 30–31 轮（2026-12-31 23:28–23:35）：采样前 flush + “有序 HP”方案回退（保留原子批动作）

> 本节优先于 §22 的构建/Core/包/验证状态。r29 已于 23:27:11 团灭收场并归档；r31 自 23:32:48 起用最终构建运行中（截至 23:34:24 仍在跑）。

### 23.1 构建
- 中间版 r30：`DiceomancerCoop.dll 85CB4C2A823F2218F10321E46902E8F810F664BEBD2A0D2D063ADBB1DDFDB8AD`（847,360 B）+ Core `FB98BE83…`；即“有序 HP + 批动作 + 采样前 flush”，用于 r30 并**发现问题后回退**。
- **最终构建 r31：`DiceomancerCoop.dll ED63BE930EA440A3B156455EC7A18EFDEE25C62FFE568417A0EC8B47BCA07B4E`（847,360 B）；`Diceomancer.Coop.Core.dll FB98BE8380BC4F548DFF0B3978C231CDBD367C61C03408F7F74E49C91E77A744`（144,384 B，已变）。** 79 tests passed、0 errors；A/B 两端已部署一致。

### 23.2 Core 采样前 flush（保留）
- `CoopRuntime.cs` 新增事件 `BeforeCheckpointSample`；在 `PublishCheckpoint(long seq)` 里、`SampleCheckpoint(seq)` 之前触发（异常只 warning，不阻断采样）。
- `DiceCoopPlugin.WireRuntime()` 订阅：`Runtime.BeforeCheckpointSample += EnemySync.FlushPendingHpOpsForSample;`。
- `EnemySync.FlushPendingHpOpsForSample()`：若 `_pendingHpOps` 非空且 `AnyEnemy`，立即 `ReplayPendingHpOps()`——让入场前暂存的 HP 操作在第一个动作校验和采样前全部回放完（针对 r29 @#282 的 122/126 vs 89/126）。
- 注意：Core 变化只加了一个事件，不改动作/序号/协议；但两端必须同时换新 Core DLL（旧 Core 无该事件，插件会绑定不到——实际通过编译期引用保证）。

### 23.3 r30 实测：有序 HP 方案的语义分叉（为何回退）
- 归档：`build/incoming/fullauto-0.4.6.36-20261231-2328-r30-orderedsample/`。
- 23:31:44：A `#76 EnemyHpSet 怪1 第1段 = 4`（骰子改数）先入序并应用；B 的 GunBarrel 伤害在 B 本地先结算（第1段 13→9，44.604 发有序 `EnemyHpDeltaBatch`，随后入序）；A 按权威序应用：先设成 4、再 −4 → 0（总血 14）；B 对权威回的**自己的 delta 当自回声丢弃**，只应用了设值 → 段值 4（总血 18）。于是 @#77/#78：本地 14/150 vs 对方 18/150，连续 2 次→状态分叉+整份重对齐。
- 结论：**只把 HP 报文（设值/变化量）纳入动作序、而不把“出牌结算本身”纳入同一顺序，会制造非交换语义**：本地先结算的伤害与中途插入的 HP 设值在不同端得到不同结果。这比原来的瞬时采样不一致更糟（可造成需要重对齐的真实偏差）。故 r31 把 `EnemySync.EmitHpSet` 和 `DamageEvents` 的发送**回退为 `Sync.Send`（Control）**。
- 保留的部分：① `EnemyHpDeltaBatchAction`（Kind 42）仍把一次伤害的全部段合成一条 Control 消息、接收端一次性应用；② Core 采样前 flush；③ `Sync.SendOrdered` 与 Kind 39/40 编解码/执行器保留但当前未用（未来若要定序整条命令链可再用）。

### 23.4 r31 实测（ED63BE93 + FB98BE83，Control 批动作 + 采样前 flush；运行中）
- 启动 A 23:32:48 / B 23:33:04，保存标签 `STAGE1A31 / STAGE1B31`；A/B 两端部署哈希一致；启动无 MissingMethod/异常。
- 到 23:34:24：**2 场胜利**，双方 50/50 存活，正走向 Mystery/EliteEnemy；B `批量应用完毕=2`（Control 批动作正常应用），A `=0`（尚未收到含段变化的消息）；`状态不一致=0、状态分叉=0、整份重对齐=0、未处理动作类型=0、有序发送被拒=0、执行动作时抛异常=0、采样前回调异常=0`。
- r31 只是回退后的初步 sanity（2 场），**不足以证明状态不一致已恢复到 r29 之前的水平或更好**；需要更长的回归。r31 保持运行，未归档未关闭；A 配置仍 Steam/GameAppId。
- r31 中 `本端已倒下=0`、`已倒下且命令忙=0`：UI 钩子仍无手动点击样本；`伤害变化先到/回放暂存的伤害变化` 仍无样本（批动作现在走 Control，与旧路径类似）。

### 23.5 结论与下一步（重要）
1. **状态不一致的真正根治不是只定序 HP 报文**：要么把整条“出牌→结算→HP 结果”纳入同一权威序（每个端按同一 seq 执行同一命令，不再本地先结算），要么由行动端发送**已算出的完整结果**并让它在一个确定 seq 上原子应用（接收端不再本地重算）。当前“各自本地先算伤害 + Control 同步 HP”的架构下，混用有序 HP 设值会产生非交换分歧（r30 已实测）。这一方向需作为独立重构处理，不能再打补丁式地把部分 HP 报文定序。
2. 现有瞬时不一致仍有多源：跨图拆图采样（@#179）、同场心跳滞后（r28 @#23/#24）、入场暂存回放前采样（@#282）、并发设值/伤害交错（@#331）。Core 采样前 flush 只针对 @#282 类，效果需更长回归验证。
3. 仍需：DownedUiHooks 手动点击验证；纯变化量进战前暂存样本；Scarecrow 机制入推演、原地休息、其它主动遗物、抓牌/跳过/遗物选择价值、Construct/Loaded/Summon/能力牌入推演、Steam 跨机与完整通关。

### 23.6 完整包重打（第 31 轮）
- 包内插件 `ED63BE93…`（847,360 B）+ Core `FB98BE83…`（144,384 B）；VERSION.txt 已更新（through round 31；记录有序 HP 回退原因、r31 只做 2 场 sanity、残余问题）；zip **1,184,455 B / SHA256 `240aa5f81a303e9cc3e4715dbc8f6e6819a7ddfee433581cb20988c0689813ff`**；27 文件与磁盘一致；`.sha256.txt` 已更新。
- 备份：`build/backups/DiceomancerCoop-0.4.6.36-full.pre-r31-20261231.zip`（第 29 轮包，含旧 Core `D457…` 与插件 `092A…`）；更早 `pre-r29-…`、`pre-r26-…` 等仍在。

## 24. 第 32–35 轮（2027-01-01 00:08–00:30）：共享结算架构定案 + ResolutionTrace 只读诊断 + GitHub 仓库

> 本节优先于 §23。**目前只做诊断，没有开始 ResolutionGroup/Ticket 收集器，也没有再改同步行为**；诊断构建均默认关闭，不带 `DICE_COOP_RESOLUTION_TRACE=1` 时与 r31 行为一致。

### 24.1 架构定案（与 GPT 两轮讨论后的结论；后续实现照此）
- **不能只把 HP 报文塞回有序动作**（r30 实测：B 本地先结算伤害 + A 的骰子设值交错 → A 0、B 4，真实分叉）。最终方向：**B 为主（来源端本地实时结算，只把已算出的共享结果提交）+ C 为辅（按事务/Revision 校验）+ 每 Encounter 串行化共享结算（Ticket）**；不选 A（整条 CommandCastCard 两端重放，私有手牌/动画/幽灵牌问题多）。
- **四个概念严格分开**：`RequestId`（请求去重）、`TicketId`（房主按 Encounter 发的执行许可，FIFO）、`ActionLog seq`（房主对 Commit 分配的全局提交序）、`WorldRevision`（房主独占的 Encounter 共享状态版本）。Ticket 在结算前发，Commit seq 在结果上传+房主验证后才分配。
- **房主本地出牌也必须排队**（`RequestCast.Defer` 现在对 `rt.IsHost` 直接返回 false → 要改）；不同 Encounter 可并行持不同 Ticket。**客户端当前是拦截等待型**（`RequestCast.Defer` 拦下 → 房主确认才入队执行），不是本地先执行；不要改错方向。
- **高层操作一个 Ticket**（主动出牌、主动遗物、至尊骰/数值界面、敌方回合等各有入口）；`EnemyHpSetSync`/`DamageEvents` 只是低层收集器，不能自己发 Ticket/Control。一笔操作的根 `CommandResolveCard` 与它产生的所有子结算（复制/生成/连锁）同属一个 `ResolutionGroup`；不同玩家独立点击的连续两张牌仍是两个 Ticket。
- **反制/早退/嵌套**：反制需等 `CardBeenCountered()` 异步完成；`CheckIsValid=false` 直接标跳过（不启动执行、不建 Frame）；异常但已有共享写入要提交部分结果或强制恢复；子 `CommandResolveCard` 计入 `PendingResolvers`，根操作结束后全部子结算也完成才可密封。`CommandCardFinish` 只做私有收尾。
- **严格 CloseReady（当前定案）**：
  ```
  CloseReady = AllResolversTerminal && AllFinishTokensTerminal
            && ActiveHpWriters == 0 && PendingHpEvents == 0
            && (OuterOperationCompleted || (EncounterEnded && EncounterCleanupConfirmed))
  ```
  - `AllResolversTerminal`：所有关联 `CommandResolveCard` 异步任务已完成或确认取消；
  - `AllFinishTokensTerminal`：每个预期 Finish 都完成或确认不可能执行；
  - `EncounterCleanupConfirmed`：战斗收尾**确认清掉/丢弃**未执行的 Finish 命令，不只是开始播胜利流程；
  - `ActiveHpWriters==0`：无仍可能产生 HP 事件的生产者（用登记/lease，**不要固定延迟**）；`PendingHpEvents==0`：已产生 HP 事件全部收集；
  - **EncounterEnded 不是无条件清零**：Finish 生命周期 `Created → Queued → Running → Completed`（Queued 可 `Cancelled`）；Win 时只有清队确认丢弃的 Queued 才能取消；Running 必须等完成；不知为何没执行的保留 Pending、阻止提交。
- **校验语义（C）**：只在共享事务 Commit + Revision 推进后校验（`CombatResolutionAction` 触发 Checkpoint）；`CommandPlay`/`TurnReady`/纯表现动作**不再采共享世界 checkpoint**；Checkpoint 增加 EncounterId / WorldRevision / Comparable / Phase；仅当双方同 Encounter、同 Revision、都 Active 且完成该 Revision 才比较；拆 `CombatCheckpoint`（敌人）与 `MapCheckpoint`（地图）；`DivergenceThreshold` 注释写 1、默认 2 要统一（revision 语义落地后可取 1，同 revision 一次不一致就保留完整转储）。`BeforeCheckpointSample` 保留作采样前 flush 挂点。
- **Encounter 身份与过渡**：`EncounterId = RunId + NodeKey + Generation`（房主签发/维护 generation）；显式阶段 `Entering / Active / Exiting / Transitioning / Outside`；Entering 等双方建立身份+敌人基线+Initial Revision 后才 Active；Active 期**禁止房主 EnemySync.Tick 全量 HP 覆盖**（快照只允许用于进入/恢复，带 EncounterId+Revision/RecoveryEpoch，旧 Revision 拒收）；跨图拆图期间不比较地图/敌人。迟到者：等当前 Ticket 完成+暂停发券 → Coordinator（必须有敌人对象的参与者）发基线 → 新玩家 ACK → 加入 Active → 恢复队列。
- **共享写入者归属**：EnemyHpSet/EnemyHpDeltaBatch/敌人状态/意图/敌人 Buff-Debuff/召唤-死亡/IntentionPick 等进 Encounter Transaction；EnemyScale（开局基线 / 战斗中人变用系统事务）、EnemyScaleAck 仅回执；Ascension/RuleValues 走 RunRevision + Run 屏障；Map/MapTape/NodeDone 走 RunProgress/Map 独立版本；PlayerState/位置/TurnReady 保持 Control；Revive 独立协议但复活后必须重新完成 Encounter 注册/基线；**EnemyPhaseTicket + EncounterDriver/ReplicaMode**：Driver 负责共享敌方 AI 状态并提交，客户端保留本地玩家侧敌方回合效果（玩家 HP/格挡/负伤/受击动画）——**敌方 AI 如何拆共享/私人结果尚未定案，未验证前不能直接关闭客户端敌方回合**。
- **`Sync.SendOrdered` 保持不用作新事务提交入口**（它失败会回退 Control；Commit 必须失败即保持租约/拒绝/重同步，不能静默降级）。

### 24.2 ResolutionTrace 诊断器（`ResolutionTrace.cs`，只读、默认关闭）
- 开关：环境变量 `DICE_COOP_RESOLUTION_TRACE=1`；日志前缀 `[Coop][追踪]`，格式 `ev=… id=… parent=… peer=… t=… enc=… card=…`。默认关闭时各 Note 函数直接返回，**不改变同步/游戏逻辑**。
- 当前挂点（r35 起 10 个）：
  1. `CommandResolveCard.CheckIsValid` postfix → `check_valid`
  2. `CommandResolveCard.Execute` prefix → `execute_start`（建帧、绑定 Encounter）
  3. `CommandResolveCard.CardBeenCountered` prefix → `countered_start`（标记 Countered，不弹帧）
  4. `CommandCardFinish` 构造函数 prefix → `feedback_complete`（Frame：FeedbackDone/FinishCreated）
  5. `CommandCardFinish.Execute` prefix → `finish_execute_start`（FinishRunning）
  6. `Trigger.TriggerManager.AddTrigger` prefix（仅 `TriggerName=="CastCardFinished"`）→ `card_used_trigger`（**只记里程碑，不再作关闭**；`TriggerName` 是字段不是属性）
  7. `Command.PlayerCommandHandler.CommandFinished` postfix → `finish_complete`（**统一 Finish 完成标记**；它在 `await Execute()` 完成且 `CommandQueue.Remove` 后同步调用）；无 Finish 的 resolver 记 `resolver_complete_no_finish`
  8. `BattleOverResolveAndCleanAllCommand` prefix → `battle_over_cleanup`（扫描 CommandQueue：非当前 `_executingCommand` 的 `CommandCardFinish` 帧 → `finish_cancelled reason=battle_over_cleanup`；正在执行的 → `finish_keep_running`）
  9. `GameOverAndCleanAllCommand` prefix → 同上 `reason=gameover_cleanup`
  10. `Combat.BattleWorld.BattleManager.Win` prefix → `win_entered`（标记 Encounter 关闭；不在这里取消 Finish）
- 记录点（由同步代码调用）：`RequestCast.Defer/Commit`（request_defer/commit）、`Sync.Send`（仅帧内记 `control_send_in_resolve`）、`EnemySync.EmitHpSet`（hp_set_sent）、`DamageEvents` 批发送（hp_delta_batch_sent）、`ApplyHpSet/ApplyHpDeltaBatch`（hp_apply_in_window）、`EnemySync.Tick` 房主全量快照（host_snapshot_send）。
- Encounter 标签：`node#gen`（`EnsureEncounter` 在 Execute 时按当前节点/是否 closed 递增）；HP 事件只归当前帧的 Encounter；跨场后 `enc` 变化。

### 24.3 r32–r35 实测证据（全部 2 人 LAN 双开，日志归档在 `build/incoming/`）
- **r32（插件 `1C7B439D6C6FC5DBC3E7DF14C4333DC17392D4EA429F7D6B2B0BF23FA036CEE4`，852,480 B；归档 `...-20260101-0008-r32-trace/`）**：以 `CommandCardFinish` 构造为 `feedback_complete` 关闭帧 → **HP 批次延迟 17–253ms 才发出，id=-1 脱离原帧**：
  - A StoneAxe：feedback_complete 40.986 → hp_delta_batch 41.007（+21ms，deltas=0:4）；A Javelin：72.277 → 72.530（+253ms，deltas=2:2）；B Strike：54.917 → 54.934（+17ms，deltas=2:4）。
  - 客户端 B Strike 在 resolve 帧内发的是 `EnemyHpSet`（hp_set_sent x2 + EnemyHpSetAction x2），同帧还夹着 EnemyScaleAckAction（回执，不是变更）。
  - 帧外 HP 写入：A 在首张 execute_start 之前已有 hp_set_sent id=-1（骰子/遗物/敌方回合/初始化来源）→ Ticket 必须在高层入口申请。
  - r32 也有一次旧类不一致 @#4：本地 `敌=1:2/40` vs 对方 `敌=分场`（同场心跳问题，未解）。
  - 该轮空闲内存降到 ~600MB 后主动关闭，仅约 80 秒样本。
- **r33（`1DFAAB0400C4CD96CABC29EF7527DD32B7FE408ADA4CBCEFE26DAB16D1464AEE`，854,016 B；归档 `...-20260101-0016-r33-trace/`）**：新增 `CommandCardFinish.Execute` 前缀 + `AddTrigger("CastCardFinished")`；但 `TriggerBase.TriggerName` 是字段、用 GetProperty 读成 null → `card_used_complete` 从未触发、帧永不弹出、26 秒后的 HP Set 被错归旧帧（诊断器 bug，已修）。
- **r34（`17A282A48F018E68CCB894D9DBA40749DAC3F5EFCCBF9DB1C6366DEEF0234B5B`，854,016 B；归档 `...-20260101-0018-r34-trace2/`）**：修正字段读取并保留帧到 `finish_execute_start`/`card_used_complete`：
  - 正常牌顺序：`feedback_complete → HP 事件 → finish_execute_start ≈ card_used_complete`；A StoneAxe feedback 39.504 → hp_delta 39.528（id=1）→ finish_execute_start 39.593 → card_used_complete 39.595；A Dice feedback 70.528 → hp_set 70.806（id=3）→ finish 71.233 → used 71.269；B Strike feedback 22.593 → hp_delta 22.617 → finish 22.682 → used 22.684。**⇒ 正常路径最后由 `CommandCardFinish.Execute` 完成（或 CardUsed 完成）覆盖 HP 事件；r32 的延迟批次在 Finish.Execute 之前已发出。**
  - **击杀路径没有 Finish.Execute**：B 第 3 张 Strike 击杀最后敌人：execute_start 25.463 → feedback 25.530 → hp_delta 25.557（id=3）→ `Win()` 25.986 → 领奖 26.425；无 finish_execute_start/card_used_complete。r34 计数 A 4/4/4/4，B 10/10/8/8 → 2 个 resolve 被战斗结束跳过 Finish。残留帧导致 26 秒后新战斗 hp_set 被错归 id=3（诊断局限）。
  - r34 约 90 秒内无 `状态不一致`/`状态分叉` 日志。
- **r35（当前诊断构建 `60A3F534A8D321FEAAE473A7F59716A00408A5FB7A9FAB867164EF02474A4D00`，857,088 B；归档 `...-20260101-0027-r35-fixlifecycle/`）**：按严格版实现 Finish 生命周期 + 清队取消 + CommandFinished 完成 + Encounter 标签：
  - 计数：A `execute_start=5 / feedback=5 / finish_execute_start=4 / finish_complete=4 / finish_cancelled=1 / finish_keep_running=0 / win_entered=2 / battle_over_cleanup=2`；B `7/7/6/6/1/0/2/2`；`resolver_complete_no_finish=0`；无状态不一致/分叉。
  - 正常牌 `finish_complete` 带正确 enc/hpOps，例 A `id=1 StoneAxe enc=5000#1 dur=0.205 hpOps=1 controlSends=2`；B `id=2 Strike enc=5000#1 dur=0.198 hpOps=1 controlSends=2`。
  - 击杀牌：B `finish_cancelled id=3 Strike enc=5000#1 reason=battle_over_cleanup dur=0.140 hpOps=1`，随后 `battle_over_cleanup queuedFinishes=1 running=0 cancelled=1 enc=5000#1`；`win_entered enc=5000#1 openFrames=0`。A 同样：`id=5 StoneAxe enc=5004#2 ... hpOps=1`；`queuedFinishes=1 running=0 cancelled=1`。
  - **清队先于 Win 日志约 0.38 秒**（B 25.508 cleanup → 25.890 win；A 80.541 → 80.924）→ `EncounterEnded`/`EncounterCleanupConfirmed` 不能要求“先 Win 再取消”，只要求二者最终成立。
  - 跨战斗：旧帧清队后 `openFrames=0`，下一场新帧用新 `enc`（如 5004#2），未见 HP 事件归到下一场。
  - **未覆盖**：`finish_keep_running=0`（Running 中清队）；非 Casted（Spawn/Copy/Util）牌未出现；反制 0；GameOver 清队未出现；嵌套/连续多帧未出现。仍需 r36 专门样本，**在此之前不实现正式 ResolutionGroup 收集器/Ticket**。
- r31 最终结果补记：23:32–23:39 共 5 场胜利；A 23:37:33 倒下，B 23:38:59 也倒 → 全灭；全程 `状态不一致=0 / 状态分叉=0`；`已倒下且命令忙=0`（UI 钩子仍无点击样本）。日志 `...-20261231-2332-r31-revert5/`。

### 24.4 接下来（r35 后的优先顺序）
1. **r36 只做诊断（已完成，见 §25）**：补 Running-at-cleanup、非 Casted（Spawn/Copy/Util）、反制、GameOver 清队、嵌套/连续多帧五类样本；确保 Finish 生命周期闭合且不误取消。可考虑对 `CheckIsValid=false` 也记 `resolver_skipped`。
2. 通过后把这些事实写进协议不变量文档（CloseReady / Finish 状态机 / HP drain 定义 / Encounter 终止顺序），再开始 `ResolutionGroup` Shadow 收集器（只收集、不改发送）；按 GPT 顺序：TicketCoordinator → CombatResolutionAction → 收集器化 EnemySync/Active 禁快照覆盖 → EnemyPhaseTicket/ReplicaMode → EncounterJoin/Baseline/Revision → 停旧 HP Control。**当前禁止直接改同步行为**。
3. 旧账仍挂：DownedUiHooks 手动点击样本；纯变化量进战前暂存样本；状态不一致的显式 EncounterId/心跳改造；3/4 人、Steam 跨机、完整通关；Scarecrow/Construct/Loaded/Summon/能力牌入推演；遗物/抓牌/商店价值决策（DecisionRecord + Shadow Mode，P2）。

### 24.5 当前构建、部署与现场（写交接时）
- A/B 部署：插件 `60A3F534…`（857,088 B，诊断构建，默认关闭 trace）+ Core `FB98BE83…`（144,384 B）；79 tests passed；无残留 Diceomancer 进程；A 配置已还原 Steam/GameAppId；r35 已关闭并归档（`...-20260101-0027-r35-fixlifecycle/`）。
- 完整包/zip 仍为 r31：插件 `ED63BE93…`（847,360 B）+ Core `FB98BE83…`；zip 1,184,455 B / `240aa5f8...`；**r32–r35 诊断构建未打 zip**。后备备份见 §23.6。
- 诊断构建哈希：r32 `1C7B439D…`、r33 `1DFAAB04…`、r34 `17A282A4…`、r35 `60A3F534…`（完整值见 §24.3）。

### 24.6 GitHub 仓库与账号（重要）
- 正确账号：**addsoup1124**（显示名 addsoup，id 304727122）；**`Addsoup`（id 8295617）只是重名的陌生人账号，不是用户的老号**。
- 仓库：https://github.com/addsoup1124/DiceomancerCoop （public，2026-12-31 建，描述 "Unofficial Diceomancer co-op + autopilot BepInEx mod (0.4.6.36 review snapshot)"）。
- 初始错误：本地 git 用了 `8295617+Addsoup@users.noreply.github.com` → 4 个提交被 GitHub 归到陌生人 `Addsoup`。已把全部提交作者/提交者改写为 `addsoup1124 <304727122+addsoup1124@users.noreply.github.com>` 并 `--force-with-lease` 强推；GitHub commits API 已核对 author/committer 均为 addsoup1124。**contributors 统计/侧栏曾仍显示缓存里的 Addsoup（contributions:1）**，属 GitHub 统计缓存；若长期不刷新需再处理。
- r55 提交：`a4ca0b1765eb56aa869bdd7208ee2646fd434840`（docs r55：设计稿 v7 + `sync/hp-revision` 分支第一阶段 Core 状态机与 73 条新断言）；`sync/hp-revision` 分支提交：`f78c2db112164720aa3de4097549fd4fcea860b5`（Core 状态机 + tests，仅分支、未合并 main）
- r54 提交：`a67dc252427caf631d2a06ef0828183632c3bfc8`（docs r54：HP revision 协议设计稿 v6；无代码改动；其后的 main 仅追加本节状态更新）；r53 提交：`da9ab2444f338357992305f06965525ac2073474`（docs r53：HP revision 协议设计稿 v5；无代码改动；其后的 main 仅追加本节状态更新）；r52 提交：`0a19a8919e307d3313f2b607246f0bf20bcad1b6`（docs r52：HP revision 协议设计稿 v4；无代码改动；其后的 main 仅追加本节状态更新）；r51 提交：`d95bc88f508128fde532aca1d9d2b43644ffe644`（docs r51：HP revision 协议设计稿 v3；无代码改动；其后的 main 仅追加本节状态更新）；r50 提交：`e1fea35045e00683924bea403445e67323a65b80`（docs r50：HP revision 协议设计稿 v2；无代码改动；其后的 main 仅追加本节状态更新）；r49 提交：`d15d82edfc4a3a7177741862900d4a04222b85bd`（docs r49：文档修正 + HP revision 协议设计稿；无代码改动；其后的 main 仅追加本节状态更新）；r48 提交：`a53a7ed20c5ef6ef9f09337c0fec9bc80a3337c2`（diag r48 + HP 通道口径更正 + 注释对齐 + 探针时序 + findings/文档；其后的 main 仅追加本节状态更新）；r47 提交：`9025087bb6a80e4578cce6589c58b7dff611d96a`（diag r47 + 探针加固 + 文档修复 + findings/文档；其后的 main 仅追加本节状态更新）；r46 提交：`3d3b8f15c3c4a8d132ef64d20ec1505f72a9cce6`（diag r46 + 探针收紧 + 注释修正 + BattleScope 分析 + findings/文档；其后的 main 仅追加本节状态更新）；r45 提交：`4699cae21091aafbc76ee584499a3c0aacd6eb19`（diag r45 + 生命周期探针 + P1 取样 + 更正盘点 + findings/文档；其后的 main 仅追加本节状态更新）；r44 提交：`4bce05abd80f6076907d6c9779f5ad95422d797d`（diag r44 + 延迟回收单测/探针 D + P1 盘点 + findings/文档；其后的 main 仅追加本节状态更新）；r43 提交：`69b33802cf312a5bd1fe3ad9fbb1be4eef43db43`（diag r43 + 欠账模型修正 + UniTask 自测入口 + findings/文档；其后的 main 仅追加本节状态更新）；r42 提交：`99b8d0601cecd594f4565e26f05869acff64005b`（diag r42 + 欠账模型单测 + findings/文档；其后的 main 仅追加本节状态更新）；r41 提交：`c7963b857c333ea186aa45ea9a80c1731e8fd7bd`（diag r41 + 同步修复补齐 + findings/文档；其后的 main 仅追加本节状态更新）；r40 提交：`8f5ff84`；r39 提交：`ee58057`；r38 提交：`3ad6c39`；r37 提交：`075a22b`；r36 提交：`0f46610`；更早历史：`c18efba` diag r35、`70d2908` diag r34、`7963ef7` diag r32、`5b7acb2` 第二轮追问、`2c9c2c3` 初始源码快照。本地干净仓库：`D:\deepseek-harness\default-workspace\diceomancer-coop\github-export\DiceomancerCoop`（remote `https://github.com/addsoup1124/DiceomancerCoop.git`，git config user.name=addsoup1124 / user.email=304727122+addsoup1124@users.noreply.github.com）；推送使用本机 Git Credential Manager 缓存的凭据，无需 gh CLI。
- 仓库内容：`src/Diceomancer.Coop.Core`、`src/Diceomancer.Coop.Plugin`（含 ui PNG、ResolutionTrace.cs 等）、`tests`（79 passed）、`lib/LiteNetLib.dll/xml`（MIT 第三方）、`docs/HANDOFF-20261216-FULLAUTO-0.4.6.36.md`、`docs/REVIEW-BRIEF.md`、`docs/ARCH-REVIEW-FOLLOWUP.md`、`docs/RESOLUTION-TRACE-FINDINGS.md`、`DESIGN.md`、`README.md`、`VERSION.txt`、`.gitignore`。**不含**游戏文件/反编译/本地化/游戏 DLL/BepInEx 二进制/日志/cfg/存档/截图/zip。未选开源许可证（README 注明公开仅供审阅）。
- 给 GPT 的关键文档：`README.md` → `docs/REVIEW-BRIEF.md` → `docs/HANDOFF…` §18–§31 → `docs/SYNC-FIX-REVIEW.md` → `docs/ARCH-REVIEW-FOLLOWUP.md` → `docs/RESOLUTION-TRACE-FINDINGS.md`（r32–r42 证据、三层边界、async void 重叠、UniTask 终态归属（最内层状态机帧）、choose-session、难度缩放同步修复）。
- 维护：以后在干净仓库提交前确认 `git config user.name`/`user.email` 是 addsoup1124 的 noreply；push 用 `git push origin main`（重写历史才用 --force-with-lease）。

## 25. 第 36 轮（2027-01-01 00:39–00:43）：r36 诊断器身份修正 + 双开实测

> 只改诊断器，**不改同步/游戏行为**；`DICE_COOP_RESOLUTION_TRACE=1` 才启用。详细事件、计数与日志片段见 `docs/RESOLUTION-TRACE-FINDINGS.md` 的"第四次诊断（r36…）"。

### 25.1 构建 / 部署 / 现场
- 插件 `DiceomancerCoop.dll` **871,424 B / `6954AFC1119DF12BD582B0924BB076552888D5555578B98E2C8E1CBF26F8DE53`**（14 个挂点）；Core `FB98BE83…`（144,384 B，未改）；79 tests passed。
- A/B 两端 `BepInEx\plugins\DiceomancerCoop\DiceomancerCoop.dll` 均已部署并校验同哈希；r35 DLL 备份在 `build/backups/r35-dlls/`。
- 运行：A(host) 00:39:09 启动、B(client) 00:39:25 启动、00:43:17 两端正常关闭（约 4 分钟，5 场胜利；结束时无残留进程）。
- 环境：两端都设 `DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_RESOLUTION_TRACE=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`；A=`DICE_COOP_TAG=A` / `DICE_COOP_SAVE_TAG=R36A`，B=`TAG=B` / `SAVE_TAG=R36B`，直接启动 `Diceomancer.exe`。
- 证据：`build/incoming/fullauto-0.4.6.36-20270101-0039-r36-lifecycle/`（`A-host.log` 665,707 B、`B-client.log` 814,796 B；未入仓库）。
- A 配置跑前临时改 LAN（`UseSteam=false / SteamMode=Off`），跑完已从 `build/tmp/dualtest-stage1-20261215/diceomancer.coop.cfg.A.before` 还原为 `UseSteam=true / SteamMode=GameAppId`。
- 完整包/zip 仍为 r31（插件 `ED63BE93…` + zip `240AA5F8…`）；r32–r36 诊断构建**未打 zip**。

### 25.2 改了什么
- `ResolutionTrace.cs`（r36 重写）：
  - 删除 `ExecutePrefix` 的 20 秒硬删除 → `WarnStale`（`Tick` 每 0.5s 节流 + `ExecutePrefix`）只记 `stale_frame_warning`（20s 首次、之后每 60s），帧保留挂起。
  - 身份映射：`_resolveToFrame[CommandResolveCard]`（Execute 前缀 `__instance`）、`_finishToFrame[CommandCardFinish]`（**构造函数 Postfix `__instance`**，按同卡牌引用 + 未绑定 Finish 的打开帧归属；`__instance` 不可用时取队尾刚插入的 Finish 并标 `via=queueTail`）；`FinishExecutePrefix`/清队/`CommandFinished` 全部用 `__instance`/对象查表。
  - `CommandFinished` 身份化：**实测 `_executingCommand` 在 `CommandFinished()` 前已被置空**，故在 `LogManager.AddLogByCommandEnd(cmd, isStart=false)` 前缀捕获完成命令引用，`isStart=true` 清残留身份；Postfix 只处理 `_finishToFrame`/`_resolveToFrame` 命中的命令，其它记 `command_finished_other` 不改帧。
  - 清队 `CleanupPrefix` 只登记队列里的 Finish 对象快照（`cleanup_candidate/cleanup_begin`）；`CleanupPostfix` 重新检查 `not in CommandQueue && not _executingCommand` 才标 `finish_cancelled confirmed=1` 并关帧；`_executingCommand` 记 `finish_keep_running`；只有全部确认才记 `cleanup_confirmed` 并置 `EncounterCleanupConfirmed`。
  - Encounter：`_encounterEnded`（`WinPrefix`）与 `_encounterCleanupConfirmed`（清队 Postfix）分开置位；`EnsureEncounter` 在下一个 `execute_start` 才换标签，并记 `encounter_end_state ended=… cleanupConfirmed=…`。
  - HP：`NoteHpWriterOpen/Close`（damage/set 租约）、`NoteHpProduced`（`hp_event_produced` / 无打开帧时 `hp_event_after_close`）、`NoteHpSent`、`NoteHpReceived`、`NoteHpApplyResult`；`frame_closed` 带 writer/pending/after-close 汇总。
  - `NoteControlSend` 不再对无帧的 Control 发送记账；`NoteHpSetSent/NoteHpDeltaBatch` 改为返回 `he` 编号。
- `DamageEvents.cs`：敌人伤害窗口 Prefix（`SnapshotSections` 成功后）`NoteHpWriterOpen("damage")`、Postfix finally `NoteHpWriterClose("damage")`（`Snap.TraceWriter` 配对）；`NoteHpDeltaBatch` 返回 `he`，`Sync.Send` 返回后 `NoteHpSent(he, ok)`。未改伤害计算/发送通道/时机。
- `EnemySync.cs`：`EmitHpSet` 用 `NoteHpWriterOpen("set")`/`try-finally` 包住 `NoteHpSetSent → Sync.Send → NoteHpSent`；`ApplyHpSet`/`ApplyHpDeltaBatchArray` 的 `NoteHpApply` 保留为 `hp_apply_begin`。未改应用逻辑。
- `GameAdapterBridge.cs`：`EnemyHpSetAction` / `EnemyHpDeltaAction` / `EnemyHpDeltaBatchAction` 三个 case 调 `NoteHpReceived` → 原 `EnemySync.Apply*` → `NoteHpApplyResult`，返回值不变。
- `DiceCoopPlugin.cs`：`RunFrame` 增加 `Safe("ResolutionTrace.Tick", ResolutionTrace.Tick)`（关闭时立即返回）。

### 25.3 实测结果
- 计数：A `execute_start=23 / feedback_complete=23 / finish_execute_start=22 / finish_complete=22 / finish_cancelled=1 / finish_keep_running=0 / win_entered=5 / cleanup_begin=5 / cleanup_confirmed=5 / command_finished_other=380 / frame_closed=23`；B `34 / 34 / 31 / 31 / 3 / 0 / 5 / 5 / 5 / 455 / 34`。全部 57 帧闭合；`finishObj` 创建时与后续事件逐一相同（0 mismatch）；`finish_ctor_unmatched=0`、`finish_execute_start_unmapped=0`、`finish_complete_contradiction=0`、`stale_frame_warning=0`。
- 清队 4 次取消（A：`id=14 BentDriedFish enc=9000#4 source=Util`；B：`id=2/4/9 Strike enc=5000#1、5004#2、1002#3`，Casted）全部走 `cleanup_begin finishes=1 queuedUnstarted=1 running=0 → finish_battleover_resolve → finish_cancelled confirmed=1 inQueue=0 executing=0 → cleanup_confirmed observed=1 cancelled=1 stillQueued=0 queueLenAfter=0`。`cleanup_unconfirmed=0`、`cleanup_error=0`、`finish_keep_running=0`。
- `CommandFinished` 身份化：B 有 6 次 `CommandTriggeredRelic` 在其他命令完成时仍有 Resolve 帧打开（帧 7/12/17/22/27/32，Finish 为 queued），均未误关，随后各自正常 `finish_complete`（例：帧 7 `Pipe` 80.586→81.446）。
- 非 Casted：A `BentDriedFish(Util)` 被清队取消（同一路径 `feedback_complete → finish created → finish_cancelled`）；B `Ponder(Copy)` 帧 26、`BentDriedFish(Util)` 帧 34 均经 `resolver_complete_with_finish → finish_execute_start → finish_complete` 关闭。`Spawn/AutoPlay` 未出现。
- HP：A `produced 15 + after_close 8 = sent 23`、B `produced 26 + after_close 46 = sent 72`；两端 `hp_send_failed=0`、echo 对等、远端 `received=applied`（A 72、B 23）；writer 开=关（A 38/38、B 109/109）；57 个 `frame_closed` 当时均为 `frameWritersOpen=0、activeWriters=0、pendingSend=0、pendingApply=0`。
- **关键反例**：B 有 18 个 `hp_event_after_close` 在帧关闭后 1 秒内出现（`closeAge=0.067–0.606s`；17 个 deltaBatch + 1 个 set），其后紧跟完成的命令全部是 `CommandTriggeredRelic`（例：帧 5 于 t=78.325 `finish_complete`；t=78.391 writer 以 frame=-1 打开；t=78.392 `hp_event_after_close he=20 kind=deltaBatch` 并发送；t=78.442 `command_finished_other type=CommandTriggeredRelic`）。⇒ Finish 终态不是 HP drain 屏障，`AllFinishTokensTerminal` 单独不足以保证外层操作的所有共享写入结束。
- 残留联机：A 00:40:16.828 一次 `状态不一致 @动作 #4`（本地 `敌=1:20/62` vs 对方 `敌=1:16/62`，连续 1/2 次，无分叉）；B 无。已知 HP/校验时点残余，未改。
- 未覆盖：Running-at-cleanup、反制、`CheckIsValid=false`、GameOver 清队、嵌套帧（`parent>=0` 为 0）、20 秒过期帧、Spawn/AutoPlay 来源。**仍不宣布协议不变量定案，不开始正式 ResolutionGroup/Ticket。**

### 25.4 下一步（r37，仍先诊断）
1. 定义**外层操作作用域**：一笔根出牌操作的全部共享写入生产者（含其 Finish 之后的 `CommandTriggeredRelic`/子解析），在作用域边界而非 Finish 边界统计 `ActiveHpWriters/PendingHpEvents`，并让 `hp_event_after_close` 能归属到该作用域；证明"作用域内不再有 producer lease 打开、且当前无 pending"后再讨论 CloseReady。
2. 专门样本补齐：Running-at-cleanup（清队时 Finish 正在执行）、反制（无 Finish 的 Resolver）、`CheckIsValid=false`（`resolver_skipped`）、GameOver 清队路径、真正嵌套（`parent>=0`）、>20s 未关帧（验证只提醒不改状态）。
3. 以上通过后才把事实写进协议不变量文档，再开始 `ResolutionGroup` Shadow 收集器（只收集、不改发送）。
4. 旧账不变：完整包重打、3/4 人/Steam 跨机、显式 EncounterId/Revision 根治状态不一致、地图/奖励/商店决策等。

## 26. 第 37 轮（2027-01-01 00:54–01:02）：OperationScope 影子追踪（r37，只诊断）

> 只加诊断，不改同步、不申请 Ticket、不做正式 ResolutionGroup；`DICE_COOP_RESOLUTION_TRACE=1` 才启用。详细事件、计数、日志摘录见 `docs/RESOLUTION-TRACE-FINDINGS.md` 的"第五次诊断（r37…）"。

### 26.1 构建 / 部署 / 现场
- 最终插件 `DiceomancerCoop.dll` **886,272 B / `6B8EE68BBF85DA873990BF550C208DB8A2A7CDCA9E84528670F9A22D67F20E70`**（17 个挂点）；Core `FB98BE83…` 未变；79 tests passed。
- **r37a**：`B6054A6FCCD910BB93BC7B77DE3A62411EBCF1DEE7F71942C6ED4DA765736992`（885,760 B），00:54:06–00:58:10，A/B 各 5 场胜利；归档 `build/incoming/fullauto-0.4.6.36-20270101-0054-r37-first/`（`A-host.log` 1,360,584 B SHA `496EA122…`；`B-client.log` 1,635,714 B SHA `6C74C1FA…`）。
- **r37b**：最终构建 `6B8EE68B…`，00:58:38–01:02:06，A/B 各 4 场胜利；归档 `build/incoming/fullauto-0.4.6.36-20270101-0058-r37-final/`（`A-host.log` 1,199,661 B SHA `06DBB2CF…`；`B-client.log` 1,450,077 B SHA `8DDAF03A…`）。
  - r37a→最终构建只差：`hp_event_sent` 的 scope 计数字段改为递减后取值；`unscoped_shared_write` 附加 `stack=` 调用栈提示。Scope 评估逻辑不变。
- 环境：同 r36（`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`）；r37a 用 SAVE_TAG R37A/R37B，r37b 用 R37C/R37D。A 跑前临时 LAN、跑完已还原 Steam/GameAppId；两端均已正常关闭，无残留进程。
- 完整包/zip 仍为 r31（插件 `ED63BE93…` + zip `240AA5F8…`）；r32–r37 诊断构建**未打 zip**。

### 26.2 改了什么（只诊断）
- 新增 `ResolutionTrace.Scope.cs`（`ResolutionTrace` 改为 partial）：`OpScope / CmdReg / TrigRec`；`scope_begin / scope_close_ready / scope_close_blocked / scope_activity_after_close`；`cmd_enqueue / cmd_terminal / cmd_terminal_inferred / cmd_terminal_cleanup`；`trigger_begin / trigger_end`；`unscoped_shared_write`（含 `StackHint()`）。
- 归属规则（对象身份 + 创建时上下文，**不按时间/最新帧**）：
  - 命令入队 Postfix（确认命令真的进入 `CommandQueue` 才登记）：`CommandCastCard`（唯一创建点 `CardManager.TryToUseCard`，玩家输入且要求 `!GetIsCommandBusy()`）→ 新 Scope；否则有 Trigger 派发 → 继承该 Trigger 的 Scope（`parent=trigger#T…`）；否则 `_executingCommand` 已登记 → 继承其 Scope（`parent=command(type)`）；否则 → 新 Scope（root=该命令）。
  - Trigger 派发（`AddTrigger` Prefix+Postfix）：栈顶 Trigger 的 Scope → 否则执行中命令的 Scope → 否则新 Scope（root=Trigger）。
  - 命令终态：`CommandFinished` 按 r36 的完成身份标 completed；没有 Log 身份（CheckIsValid=false 等）时用"已不在 CommandQueue 且不是 `_executingCommand`"反推（`cmd_terminal_inferred`）；清队 → `cleanup_dropped`。
  - HP：`CurrentScopeForHp()` = 当前 Trigger 栈顶或当前执行命令登记的 Scope；找不到 → `unscoped_shared_write`（`lastClosedFrame` 仅参考）。writer 租约改为唯一 lease ID（`NoteHpWriterOpen` 返回 ID、`NoteHpWriterClose(int)` 按 ID 关闭；`Snap.TraceLease`）。
  - 影子关闭：`RootCompleted && PendingCommands==0 && PendingTriggers==0 && ActiveWriters==0 && PendingHpSend==0` → `scope_close_ready` 并冻结；`PendingHpSend>0` 记 `scope_close_blocked`（不按时间放行）；冻结后同 Scope 再有活动 → `scope_activity_after_close`。
- 挂点（r36 的 14 → **17**）：新增 `AddCommand` Postfix、`InsertCommand` Postfix；`AddTrigger` 由 Prefix 改为 Prefix+Postfix；`CommandFinished` Postfix 增加 `__instance` 参数并在无 Log 身份时调用 `InferRemovedCommands`；`CleanupPostfix` 追加 `OnCleanupScopes`；`TriggerAddPrefix` 改名 `TriggerPrefix`（保留 r34 的 `CastCardFinished` 里程碑）。
- `ResolutionTrace.cs`：Frame 增 `ScopeId`；execute_start/finish_complete/frame_closed 带 scope 信息；`NoteHpProduced`/`NoteHpSent`/`NoteHpWriterOpen/Close` 接 Scope；`command_finished_no_identity` 分支调用推断；`command_finished_other` 等所有完成路径调用 `OnCommandTerminal`。
- `DamageEvents.cs`：`Snap.TraceWriter` → `TraceLease`（Prefix 取 lease ID，Postfix finally 按 ID 关闭）。
- `EnemySync.cs`：`EmitHpSet` 的 set writer 用 `hpLease` 局部变量按 ID 关闭。
- **引擎事实（核对反编译）**：`TriggerManager.AddTrigger` 同步派发（`CallTriggerEvent` 立即调用注册回调），没有触发队列；`TriggerManagerAgent` 只有 `List<TriggerTargetPack>` 注册表。`RelicEffect.TriggerThisRelicEffect` 在回调里直接 `new CommandTriggeredRelic(...)` → `InsertCommand`。因此本引擎 PendingTriggerWork 只有派发中的回调。
- 只读诊断，未改同步/发送/时序；`GameAdapterBridge.cs`/`DiceCoopPlugin.cs` 本轮无改动。

### 26.3 实测结果
- 计数表见 findings 第五节。要点：两轮共 **550 个 Scope 开始、548 个闭合**（r37a A 140/139、B 163/162；r37b A 107/107、B 140/140）；r37a 结束时两端各剩 1 个 `CommandWorldPhase` Scope（A `#S140` / B `#S163`，`enc=2001#5`，各 2 条 WorldPhase 后代 pending）——是关闭游戏时章节过渡仍在进行，不是追踪异常。
- 出牌/Finish：r37a A/B `execute_start=17/29`、`finish_complete=15/24`、`finish_cancelled=2/5`、`win=5/5`；r37b `20/34`、`17/33`、`3/1`、`4/4`。`finish_keep_running=0`（未覆盖）。
- 因果链实证（r37a B `#S44`）：`CommandCastCard(Strike)` 根 → `CastCardFinished` 的 `CommandTriggeredRelic`（`parent=trigger#T97`，派发时执行命令 `CommandCardFinish(Strike)`）→ Frame 4 在 t=52.661 关闭（`scopeClosed=0 scopePendingCmds=1`）→ t=52.730 HP 事件 `scope=#S44 afterFrameClose=1 frameCloseAge=0.069` → t=53.044 遗物命令 completed → t=53.045 `scope_close_ready #S44 cmds=6/6 triggers=9 hpProduced=2 hpAfterFrameClose=1`。归属来自入队/派发身份，不按时间。
- 规模：r37a B 有 29 个 `root=CommandCastCard` 且含 trigger-parented `CommandTriggeredRelic` 的 Scope，其中 **14 个** `hpAfterFrameClose>0`；A 3 个（`hpAfterFrameClose=0`）。r37b 的 34 个同类 Scope 没有 `hpAfterFrameClose`（种子不同、未重现该反例）。
- `unscoped_shared_write`：r37a B 4 条（t=84.295–84.296，he=12..15，`kind=set`，enemy=1 段 0..3 = 24/30/36/40），发生在 `CommandStartBattlePhase` 的 Scope `#S62` 于 t=84.178 关闭后 117ms，当时 `exec=-`、`trigDepth=0`；紧邻日志为 `[敌人] 本机把怪 1 第 1 段血设成 24/24…` → 新战斗敌人初始 HP 写入，未按时间归到上一张牌/Scope。r37b 未出现（0）。
- 异常全 0：`scope_trace_error`、`trigger_end_unmatched`、`cmd_terminal_unregistered`、`cmd_enqueue_duplicate`、`hp_writer_close_unmatched`、`finish_complete_contradiction`、`cleanup_error`、`hp_send_failed`、`scope_activity_after_close`、`scope_close_blocked`。`cmd_terminal_inferred=1`（r37a A，`CommandIntentionTriggered scope=#S110`）。`cmd_enqueue_rejected`：r37a B 29、r37b B 34（AddCommand 因 `isStopReceiveNewCommand` 拒绝，未登记）。
- 残留联机：r37a A 在 00:57:40/43 连续两次 `状态不一致 @#38/#39`（本地 `敌=1:27/132` vs 对方 `30/132`）并触发 1 次 `状态分叉`；r37b 两端 0。仍是 r28–r31 的 HP/校验时点残余，与本轮只读诊断无关。

### 26.4 下一步（r38，仍先诊断）
1. 用 `unscoped_shared_write` 的 `stack=`（r37b 已加但未命中）定位命令/Trigger 之外的共享写者（r37a 的新战斗初始化 4 条），决定它归入 Encounter 初始化/基线还是一个新的操作 Scope；在此之前不冻结任何 CloseReady。
2. 补样本：Running-at-cleanup、反制（无 Finish 的 Resolver）、GameOver 清队、真正嵌套帧、**遗物→Trigger→孙命令**（两轮 `exec=CommandTriggeredRelic` 的 trigger-parented 入队为 0）、Spawn/AutoPlay、>20s 未关帧。
3. 明确 PendingTriggerWork 的协议定义（本引擎 `AddTrigger` 同步派发、无触发队列）；远端 ACK 仍属之后 Commit ACK 屏障。
4. 通过后才讨论把 OperationScope 关闭条件写进协议不变量，再开始 `ResolutionGroup` Shadow 收集器（只收集、不改发送）。旧账（完整包重打、3/4 人/Steam 跨机、EncounterId/Revision、决策层等）不变。

## 27. 第 38 轮（2027-01-02 00:10–00:27）：异步因果边界、显式终态、诊断映射生命周期（r38，只诊断）

> 只改诊断器，不改同步/发送/时序；`DICE_COOP_RESOLUTION_TRACE=1` 才启用。详细事件/计数/日志摘录见 `docs/RESOLUTION-TRACE-FINDINGS.md` 的"第六次诊断（r38…）"。

### 27.1 构建 / 部署 / 现场
- 最终插件 `DiceomancerCoop.dll` **896,000 B / `63A8909C2607BF7018343FB76E037D8B55E73F6A945D4E7801349D50E45D8A1A`**（**59 个挂点** = 18 个固定挂点 + 41 个 `ICommand.CheckIsValid` 覆写 Postfix）；Core `FB98BE83…` 未变；79 tests passed。
- **r38a** `A01DBF54…`（894,464 B）：00:10:49–00:15:56，各 3 胜；归档 `build/incoming/fullauto-0.4.6.36-20270102-0010-r38-first/`（A 1,937,973 B、B 2,400,316 B）。**r38b** `24B5C69E…`（895,488 B）：00:16:17–00:20:17，各 3 胜；归档 `...-20270102-0016-r38-final/`（A 1,540,261 B、B 2,036,287 B）。**r38c** `C8CFF54E…`（896,000 B）：00:21:45–00:24，各 3 胜；归档 `...-20270102-0021-r38-verify/`。**r38d（最终）** `63A8909C…`：00:24:56–00:27:21，各 3 胜；归档 `...-20270102-0024-r38-final/`（A 869,312 B SHA `81AD2091…`；B 953,824 B SHA `A69D8076…`）。
  - 构建演进：r38a = 墓碑 + 显式 CheckIsValid 记录 + AddTrigger Finalizer + 映射统计（无 remoteControl 排除）；r38b = 加 `origin` 来源分类与 remoteControl 排除；r38c = `completed_late` 计入 Completed；r38d = `exec=null` 时也采集 origin/stack。主证据 r38b，最终复核 r38d。
- 环境：同 r37（`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`）；SAVE_TAG R38A..R38H。A 跑前 LAN、跑完已还原 Steam/GameAppId；无残留进程；完整包/zip 仍为 r31（r32–r38 未打 zip）。

### 27.2 改了什么
- `ResolutionTrace.Scope.cs`：
  - **A 异步因果**：`CurrentScopeForHp(out origin, out stackHint)` 先 `StackHint()`（10 帧，跳过自身类）→ `ClassifyOrigin`（remoteControl / subcommand / commandExec / unityUpdate / trigger / other / none）。`origin=remoteControl`（栈含 `CoopRuntime.ExecuteControlBody/ApplyControlOrdered/OnRemoteControl`）→ **返回 null，不归入执行中命令的 Scope**；`exec==null` 也采集 origin/stack。`hp_writer_open`/`hp_event_produced`/`unscoped_shared_write` 带 `origin=… stack=…`。
  - **B Trigger 身份/异常**：`TrigRec.Trigger` + `Ended`；`OnTriggerEnd(trig)` 用 `ReferenceEquals` 查栈，不再盲弹栈顶；`trigger_end_unknown` / `trigger_end_out_of_order`（上方孤立记录 `AbandonTrigger`）/ `trigger_end_duplicate`；`OnTriggerAborted` 供 Finalizer 使用（`trigger_dispatch_exception` + `trigger_abandoned`，释放 PendingTriggers）。删除只写不读的 `_triggerRegs`。
  - **C 终态分类**：`AnyCheckValidPostfix` 记录 `_lastCheckCommand/_lastCheckResult`（Resolve 由 `CheckValidPostfix` 记录；`Log isStart` 时清空）；`InferRemovedCommands`：仅最后 CheckIsValid=false 的对象 → `skipped_invalid`，其余 → `unknown_removal`；`OnCleanupScopes(handler, attempt)` 用 CleanupPrefix 的 `QueueSnapshot`：Prefix 时在队列、清队后不在且非执行 → `cleanup_dropped`，否则 `unknown_removal`。`OnCommandTerminal` 计数 Completed（含 `completed_late`）/SkippedInvalid/Cancelled/UnknownTerminals；`TryCloseScope` 增加 `UnknownTerminals==0` 门（`scope_close_blocked reason=unknownTerminal`）。
  - **D 映射生命周期**：`_cmdRegs` 终态即 Remove → `_cmdTombstones`（上限 128，FIFO）；Scope 关闭 `TeardownClosedScope` 清 RootObj/Live；`PendingCommands==0 && Live.Count==0` 时清 RootObj（含永不 close 的 unknown 菜单 Scope）；`_closedScopes` 上限 64；`MapStats(now)` + `scope_stale_warning`。
- `ResolutionTrace.cs`：
  - `FrameSummary`/`_closedSummaries`（轻量，64）取代 `_closed` 的 Frame 历史；`_finishTombs/_resolveTombs`（各上限 128，只存 id/名字/终态）；`RetireFrameIdentities` 在 `CloseFrame` 移除活动映射、写墓碑、清空 `Frame.Finish/Resolve/Card`；迟到事件识别 `finish_complete_contradiction` / `resolver_complete_after_close` / `finish_execute_start_after_terminal` / `countered_after_close`。
  - Install：`AddTrigger` 增加 Finalizer（+1 固定挂点）；遍历程序集给 41 个 `ICommand` 具体类型的 `CheckIsValid` 覆写挂 Postfix（+41 → 59）；启动日志 "ResolutionTrace r38 … 59 个挂点"。
  - Tick：每 5 秒 `trace_map_stats`（`MapStats`）。`NoteHpWriterOpen`/`NoteHpProduced`/`NoteHpSent` 接 origin/stack；`hp_event_sent` 的 scope 计数沿用 r37 修正。
  - `CleanupAttempt` 增 `QueueSnapshot`；`CleanupPrefix` 记录清队前完整队列；`CleanupPostfix` 调 `OnCleanupScopes(__instance, attempt)`。
- `DamageEvents.cs` / `EnemySync.cs` 本轮**无改动**（r37 的 lease ID / writer 记录保持）；`DiceCoopPlugin.cs` / `GameAdapterBridge.cs` 无改动。

### 27.3 实测结果（r38b 主证据；r38d 最终复核）
- r38b 计数：A `execute_start=21 / finish_complete=19 / finish_cancelled=2 / win=3 / scope_begin=109 / scope_close_ready=106 / scope_close_blocked=3 / cmd=479 / trigger=711 / hp_produced=27 / hp_sent=27 / unscoped=0`；B `48 / 47 / 1 / 3 / 164 / 161 / 3 / 647 / 861 / 31 / 43 / 12`（B 43 = 31 scoped + 12 unscoped）。
- r38d 最终构建：A `scope=101/98/3blocked`、`cmd 236`、`trigger 332`、`hp 15/15`、`unscoped 0`、3 胜；B `scope=111/107/3blocked`、`cmd 275`、`trigger 335`、`hp sent 25 = 14 scoped + 11 unscoped（全部 origin=remoteControl）`、3 胜；两端 0 状态不一致。末尾 A/B 各 3 个未关 Scope 均是被 unknown 阻塞的菜单 `#S1 CommandPlot / #S2 CommandSceneTransitAnimation / #S3 CommandSpecialAction`（预期，见下）。
- **异步因果（GPT A 已确认并修正）**：r38a B 有 **18 条** remoteControl 调用栈的 HP writer 被旧逻辑 viaExec=1 误归给执行中命令（`CommandStartBattlePhase×12`、`CommandTriggeredRelic×4`、`CommandCardEffectNoCast×2`）；r38b 起这些写入全部为 `unscoped_shared_write origin=remoteControl`（12 条，含 exec 非空时）。正常来源仍归属：r38b A subcommand 34 / other 12；B subcommand 40 / other 14。`other` 栈例为 `…AsyncVoidMethodBuilder.Start ← RollNumberMa…`（async void 改数），`subcommand` 栈例为 `<ExecuteNewSubCommand>d__21.MoveNext ← … ← SubCommandDealDamage.ResolveSubCommand`。
- **`unscoped_shared_write` 生产者已定位**：栈全部为 `RNumber.SetNumberRegular ← RuntimeMethodInfo.InternalInvoke ← … ← CoopRuntime.ExecuteControlBody ← ApplyControlOrdered ← OnRemoteControl ← … ← CoopSession.OnPacket`；与日志 `[敌人] 本机把怪 N 第 i 段血设成 …，广播设置指令` + `[难度] 已应用房主第 N 轮难度包：… 指纹=…` 同时刻。源码：`EnemySync.ApplyScalePayload`（`EnemyScaleAction` 房主难度包）→ `ScaleSections → SetSectionValue → _rnSetRegular.Invoke → RNumber.SetNumberRegular`；该路径只设 `_applying=true`，**没有** `SuppressHpEvents(true)`，也没先把新值写进 `_hpSeen`，`OnNumberWritten` 拦不住 → `EmitHpSet` 把缩放后的各段当前值再广播成 `EnemyHpSetAction`。→ 它是**我们自己的难度缩放应用（Encounter 开战准备）在 Control 接收回调中写 HP 触发的二次 HP 设值事件**，不是游戏初始化，也不是上一张牌的触发链；按 GPT 三层边界应归 **EncounterBaseline / Encounter Entering**，r38 在诊断上按 `origin=remoteControl` 从执行中命令的 Scope 排除并标 unscoped。
  - 备注（未在 r38 改，属同步行为）：可在 `ApplyScalePayload` 写血段参照 `ApplyHpDeltaBatchArray` 加 `SuppressHpEvents(true)` 并写前更新 `_hpSeen`，或把难度缩放做成 Encounter 基线事务；需单独评估对远端 HP 同步/回执的影响。
- **终态三分类（GPT C）**：`skipped_invalid` 两轮均无样本（`cmd_terminal_inferred=0`）；`cleanup_dropped` 正常（Finish/EnemyDeath，`inQueueAtPrefix=1`）；`unknown_removal` 仅 3 个菜单命令（`CommandPlot`/`CommandSceneTransitAnimation`/`CommandSpecialAction`，`inQueueAtPrefix=0`）。原因：它们走 `PlayerCommandHandler.ExecuteCommandNotInGame()`，Execute 后只 `CommandQueue.Remove`，不调 `LogManager.AddLogByCommandEnd` 也不调 `CommandFinished`；r38 不把它们当 skipped/cleanup，而是保留 unknown → `scope_close_blocked reason=unknownTerminal`，每 120s `scope_stale_warning`（r38b 各 6 次；r38d 各 3 次）。这是有意的 fail-closed。
- **Trigger 身份/异常（GPT B）**：机制已实现；四轮 `trigger_end_unknown=0`、`trigger_end_out_of_order=0`、`trigger_end_unmatched=0`、`trigger_abandoned=0`、`trigger_dispatch_exception=0`（未出现异常样本）。
- **映射有界（GPT D）**：r38b `trace_map_stats`：A `cmdRegs 0–5（末0）`、B `0–6（末0）`；`cmdTombs` 均封顶 128 后不再增长；`finishMap/resolveMap` 0–1；`liveScopes` 0–4（末 3）；`closedScopes` 封顶 64。r38d 结束时 A/B `cmdRegs=0、finishMap=0、resolveMap=0、trigStack=0、writers=0、hpScopes=0、liveScopes=3、closedScopes=64、cmdTombs=128、finishTombs/resolveTombs=9(A)/13(B)`。
- **`resolver_complete_after_close`**：r38b A2/B1、r38d A1/B3（各轮有差异）。含义：击杀清队时 Resolve 命令仍在执行，其排队 Finish 已被取消、帧已关闭，随后 Resolve 正常返回 → 记 `resolver_complete_after_close`，`completed_late` 计入 Completed。**不是错配**；是 r35 以来击杀路径的同一时序。
- 其它异常均为 0（`finish_complete_contradiction`、`finish_execute_start_after_terminal`、`countered_after_close`、`cmd_terminal_after_retire`、`cmd_terminal_unregistered`、`hp_writer_close_unmatched`、`cleanup_error`、`scope_activity_after_close`、`finish_keep_running`、`countered_start`、`resolver_complete_no_finish`、`win_entered` 正常 3/3）。

### 27.4 残留 / 未覆盖
- **联机旧账**：r38b A 有 7 次状态不一致、3 次状态分叉（00:18:00 @#9：本地 `敌=1:22/60,2:24/40` vs 对方 `2:40/40`；00:18:47/49 @#27/#28 连续两次后分叉）；B 0；r38a A 1 次不一致/0 分叉；r38c、r38d 两端均 0。仍是 r28–r31 的 HP/校验时点残余；只读诊断未改同步，事务边界进展≠旧 HP 时序问题解决。
- 未覆盖：Running-at-cleanup、反制、GameOver 清队、真正嵌套帧、Spawn/AutoPlay、遗物→Trigger→孙命令、>20s 未关帧、Trigger 异常路径、`skipped_invalid` 样本；`stale_frame_warning=0`。

### 27.5 结论与下一步
- r38 完成 GPT 的 P0 验证/修正：异步因果边界（远端 Control 应用误归）**已确认并由 origin=remoteControl 排除**；`unscoped_shared_write` **已定位到 `EnemySync.ApplyScalePayload`（难度缩放/Encounter 开战准备）**；终态三分类与未知终态 fail-closed 已生效；诊断映射已改为有界墓碑/摘要并在长样本中有数据。
- **仍不冻结协议边界、不做正式 ResolutionGroup/Ticket**。下一步：按 GPT 三层边界先定义 **EncounterBaseline（含难度缩放）/ OperationScope / EnemyPhaseScope** 的诊断模型（难度缩放归 EncounterBaseline，不归出牌 Scope）；再补 Running-at-cleanup、反制、GameOver、嵌套、遗物孙命令、Trigger 异常路径、`skipped_invalid` 样本；之后才谈把 Scope 关闭条件写进协议不变量并开始 `ResolutionGroup` Shadow 收集器。
- 旧账：完整包重打、3/4 人/Steam 跨机、显式 EncounterId/Revision 根治状态不一致、决策层等不变。

## 28. 第 39 轮（2027-01-02 03:21–03:36）：origin 提前、async void 生命周期、EncounterBaseline（r39，只诊断）

> 只改诊断器；`DICE_COOP_RESOLUTION_TRACE=1` 才启用。唯一非纯诊断文件改动是 `EnemySync.ApplyScalePayload` 里加了两个 `ResolutionTrace.NoteBaselineBegin/End` 调用（无行为变化）。详细事件/计数/日志摘录见 `docs/RESOLUTION-TRACE-FINDINGS.md` 的"第七次诊断（r39…）"。

### 28.1 构建 / 部署 / 现场
- 最终插件 `DiceomancerCoop.dll` **908,288 B / `86382998D522F92C6EAE9CF90AA490E98AF07F6A11B17B066F20397E433D2EA9`**（**163 个挂点** = r38 的 59 + 34 个 async void 状态机 `MoveNext` 前后缀 ×2（68）+ 34 个 async void 调用点前缀 + 2 个 `AsyncVoidMethodBuilder.SetResult/SetException` 前缀）；Core `FB98BE83…` 未变；79 tests passed。
- 最终运行：A 03:31:40 / B 03:31:56 启动、03:36:07 两端关闭（约 4.5 分钟，各 4 胜）；归档 `build/incoming/fullauto-0.4.6.36-20270102-0331-r39-final/`（A-host 1,913,744 B SHA `5ADCC16C…`；B-client 2,251,650 B SHA `64479C4F…`）。
- 前期试验：`DF94F096…`（首轮：origin+Baseline 已生效、async 未挂上）归档 `...-20270102-0321-r39-first/`（A 753,039 B / B 747,951 B）；`F10194A3…` 归档 `...-20270102-0324-r39-second/`；随后为 HarmonyX 值类型补丁问题做了几次诊断构建（`686F1F79` / `846C40E7` / `ECFB5952`，未单独归档），最终 `86382998…`。
- 环境：同 r38（`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`）；SAVE_TAG R39A..R39J；A 跑前 LAN、跑完已还原 Steam/GameAppId；无残留进程；完整包/zip 仍为 r31（r32–r39 未打 zip）。

### 28.2 改了什么
- **A. origin 提前/收紧**（`ResolutionTrace.Scope.cs`）：`CurrentScopeForHp(out origin, out stackHint, out baseline)` 新顺序：baseline → 调用栈分类（`remoteControl` 立即 unscoped，**先于** Trigger/async/命令）→ async void 上下文 → Trigger 栈 → 仅已识别命令链继承（`IsIdentifiedCommandChain`：`subcommand` / `commandExec` / 栈中出现当前执行命令的 `<ExecType>/<…>d__` 状态机续体）；`other`/`unityUpdate`/`none` 不继承。`ClassifyOrigin` 修正为 `<ExecuteNewSubCommand>d__`/`.ResolveSubCommand`/`<ExecuteNewCommand>d__`；`StackHint` 对编译器生成嵌套状态机输出 `声明类/状态机名`。
- **B. async void Lease**（`ResolutionTrace.Scope.cs` + Install）：
  - 扫描 34 个 async void 状态机（`<>t__builder` 类型 `AsyncVoidMethodBuilder`；排除 `PlayerCommandHandler` 的 3 个命令驱动循环；445 个其他 builder 字段是 `AsyncUniTaskMethodBuilder`，不跟踪）。
  - **HarmonyX 实测限制**：对值类型（struct）`MoveNext` 用普通 Prefix/Postfix + `object __instance` 注入会 `HarmonyException: IL Compile Error`（`UpdateWrapper`）；改用**类型级**前后缀（只取 `MethodBase __originalMethod`）→ 34/34 可挂。Lease 在**原 async void 方法调用点前缀**登记（`AsyncVoidCallsitePrefix`，34/34 成功，`_asyncCallsiteToSm` 映射）；`MoveNext` 前缀按类型取最近未结束 Lease 压 `_asyncStack`、后缀弹栈；`AsyncVoidMethodBuilder.SetResult()/SetException(Exception)` 前缀按调用栈核对状态机名后关闭栈顶 Lease（`async_void_end why=completed/exception`）。`CreateAsyncLeaseForType` 用 `CurrentScopeForAsyncVoidStart`（父 async Lease → Trigger → 已识别命令链 → 否则 unscoped）登记归属。遗留的旧 `__instance` 版前后缀/finalizer 已删除。
  - `OpScope` 新增 `PendingAsyncVoids / AsyncVoidsTotal`；`TryCloseScope` 增加 `PendingAsyncVoids==0`（且 `scope_close_blocked reason=pendingAsyncVoid`）；`OnTriggerBegin`/`EnqueuePostfix` 在 Trigger 栈之后、命令 Scope 之前加入 `_asyncStack` 继承（Lease Scope 为 null 时开新根或 unscoped，不猜给执行中命令）。
- **C. EncounterBaseline 影子上下文**（`BaselineScope`/`NoteBaselineBegin/End`/`BaselineTag`；`ResolutionTrace.cs` 的 `NoteHpWriterOpen/Close`、`NoteHpProduced/NoteHpSent` 接 baseline）：仅 `EnemySync.ApplyScalePayload` 显式 `NoteBaselineBegin("EnemyScale", round/node/mult)` + 既有 `finally` 里 `NoteBaselineEnd(…,"apply_done")`；baseline 生效时 HP writer/事件归 `#B…` 计数（`baseline=` 字段），不进 Scope、不标 unscoped；结束时报告 `hpProduced/hpSent/writersOpened/activeWriters/pendingHpSend`，异常残留记 `baseline_close_blocked`。
- **D. 三层模型标签**：`OpScope.Layer`（默认 `Operation`；根命令为 `CommandIntentionFulfill/CommandIntentionTriggered/CommandEnemyDeath` → `EnemyPhase`，暂为标签）；Baseline 为独立对象/栈；`scope_begin`/`scope_close_ready` 输出 `layer=`。`MapStats` 增加 `asyncStack/asyncLeases/baselineStack/hpBaselines`，`scope_stale_warning` 带 `pendingAsync`。
- 只读诊断；`DamageEvents.cs`/`GameAdapterBridge.cs`/`DiceCoopPlugin.cs` 无改动；`EnemySync.cs` 仅上述两处诊断调用。

### 28.3 实测（r39final）
- 计数：A `execute_start=31 / finish_complete=29 / finish_cancelled=2 / win=4`；B `43 / 41 / 2 / 4`。`scope_begin / scope_close_ready`：A `189 / 186`；B `247 / 244`；末尾 A/B 各剩 **3** 个 Scope —— 均为 `unknown_removal` 的菜单 `#S1 CommandPlot / #S2 CommandSceneTransitAnimation / #S3 CommandSpecialAction`（与 r38 相同，fail-closed、`scope_stale_warning` 各 6 次）。
- `scope_close_blocked`：A 6 事件（`pendingAsyncVoid×3` + `unknownTerminal×3`）；B 9（`pendingAsyncVoid×6` + `unknownTerminal×3`）；被 `pendingAsyncVoid` 拦住的 Scope 之后由 `async_void_end` 关闭（A `why=async_void_end` 3 次、B 5 次）。
- async void：A `begin/end=190/190`（关闭时 0 pending）；B `171/170`（关闭时 1 个 pending：`#A171 NumberPopOff/<PopOffAndDie>d__3`，scope=unscoped、startOrigin=idle:other——不阻塞任何 Scope）。`async_void_error/exception` 均 0。
- Hallmark：A `#S10 root=CommandGainGeneratedRelic` 在 t=27.190 被 `pendingAsyncVoids=1` 拦住（Lease `#A14 RelicManager/<AddTriggeredRelicToPlayerVisual>d__34`，t=27.156 begin、startOrigin=command，t=27.442 end）→ 同刻 `scope_close_ready #S10 … why=async_void_end`；A `#S109 CommandCastCard(StoneAxe) dur=0.605 asyncVoids=2`；B `#S89 CommandEndTurn dur=5.672 why=async_void_end`、`#S103 CommandEndTurn dur=5.367`（被 `DialogueSystem/<ShowDialogue>`、`Character/<RemoveSpecialState>` 等拦住）。
- Baseline：B 5 轮难度包 `baseline_begin/end #B1..#B5`（EnemyScale round 1–5，`exec` 可为 CommandStartBattlePhase / CommandTriggeredRelic / CommandCardEffectNoCast / -，origin=remoteControl），每次 `hpProduced=hpSent=writersOpened=2/4/5/4/6`、`activeWriters=0、pendingHpSend=0`；`hp_writer_open origin=baseline×21`。A 无 baseline（host）。
- writer origin：A `asyncVoid 9 / subcommand 33 / other 8`（共 50）；B `baseline 21 / asyncVoid 10 / subcommand 36 / other 4`（共 71）。
- HP 守恒：A `scoped+baseline produced 16 + unscoped 13 = sent 29`；B `39 + 12 = 51`。**unscoped 仅两类**：`origin=asyncVoid`（A9/B10）与 `origin=other`（A4/B2）；`remoteControl` unscoped **0**（全部进 baseline）。
  - asyncVoid unscoped 例（B）：`he=3 kind=set exec=CommandTriggeredRelic origin=asyncVoid asyncDepth=1 note=no_causal_context`，栈 `RNumber…SetRNumberByNumberInfo ← … SetNumberInstructionRoll/<SubmitRNumberChange> ← … RollNumberManager/<SubmitChangeRNumber>`；对应 Lease `sm=RollNumberManager/<SubmitChangeRNumber>d__61 scope=unscoped startOrigin=idle:other`（调用点栈是 UniTask 续体，无法证明属于正在执行的 CommandTriggeredRelic）→ 保守 unscoped。
  - other unscoped 例（B）：`he=28 kind=deltaBatch exec=CommandResolveCard(Strike) origin=other asyncDepth=0 note=unrecognized_origin`，栈 `Character.TakeDamage ← Damage/<DealDamage>d__1.MoveNext ← AsyncUniTask`2.Run ← AwaiterActions.Continuation ← … ← Damage/<AdjustDamage>d__4.MoveNext`（UniTask 异步伤害续体，调用栈看不到命令/driver）→ 按 GPT "other 不继承"标 unscoped；这很可能是合法的当前命令异步链，后续需把 UniTask 续体纳入因果传播。
- 残留联机：A 1 次 `状态不一致`、0 分叉；B 0。仍是 r28–r31 的 HP/校验时点残余。

### 28.4 未覆盖 / 未证明
- `EnemyPhaseScope` 目前仅 `Layer` 标签（无独立生命周期/样本）；`Running-at-cleanup`、反制、GameOver 清队、真正嵌套帧、Spawn/AutoPlay、遗物→Trigger→孙命令、>20s 未关帧、`skipped_invalid`、Trigger 异常路径仍未覆盖。
- `remoteControl` 先于 Trigger 的排除在 r39 样本中未被直接压测（所有 remoteControl HP 写入都在显式 baseline 内，baseline 优先）；代码顺序已保证，但"remoteControl 在 Trigger 栈非空时"的单独反例未取得。
- `other`/asyncVoid-null-Scope 两类 unscoped 是保守结果而非最终归属；需要后续把 UniTask 异步链（`AsyncUniTaskMethodBuilder` 状态机 / Damage 链）也做 Lease 传播或显式调用点登记，才能判断它们是否真属于当前命令。
- `async void` 同类型并发时 `FindPendingAsyncLease` 取最近未结束 Lease（LIFO），重叠实例可能错配；r39 样本中 `SubmitChangeRNumber` 等 `pendingSameType=1`，未见冲突。
- `ApplyScalePayload` 的二次 HP 广播（诊断已定位）**仍未修**——属同步行为改动，按 GPT 建议单独评估/测试（`SuppressHpEvents(true)` + 写前更新 `_hpSeen`），不混入只读诊断提交。

### 28.5 结论 / 下一步
- r39 完成 GPT 对 r38 复审的三项 P0：origin 提前与收紧（`other`/`unityUpdate` 不再继承）、async void 生命周期（`PendingAsyncVoids` 真实拦门并释放，A#S10/B#S89 实证）、`ApplyScalePayload` 的 EncounterBaseline 影子边界（B 5 轮、21 条 HP 写入归 baseline）。三层模型（EncounterBaseline / OperationScope / EnemyPhaseScope 标签）已在诊断中建立。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。下一步（r40）：① 给 UniTask 异步链（Damage/<DealDamage>…、SubmitRNumberChange…）做因果 Lease 或显式调用点登记，把 `other`/asyncVoid-null 两类 unscoped 收敛；② 补 P1 覆盖（Running-at-cleanup、反制、GameOver、嵌套、Spawn/AutoPlay、遗物孙命令）；③ 同步修复（单独提交/测试）：`ApplyScalePayload` 期间 `SuppressHpEvents(true)` + 写前 `_hpSeen`，并双开验证难度包/回执指纹/段血比例/真实玩家改血。

## 29. 第 40 轮（2027-01-02 20:26–20:45）：async void 重叠、UniTask 显式因果、choose-session、难度缩放同步修复（r40）

> 诊断部分仍默认关闭（`DICE_COOP_RESOLUTION_TRACE=1`）。**本轮另含一处独立同步修复**（`ApplyScalePayload` 二次 HP 广播），按 GPT 要求单独标注，见 §29.2；不启动 Ticket、不做正式 ResolutionGroup。

### 29.1 构建 / 运行 / 现场
- 最终插件 `DiceomancerCoop.dll` **917,504 B / `786952178F5FDC81CDF442992311D51F15516BA144F43A9A7D4C97090D9A2790`**（**167 个挂点** = r39 的 163 + `Damage.DealDamage/AdjustDamage` 前缀 2 + `StartChangeNumberByChaosEffect` 前后缀 2）；Core `FB98BE83…` 未变；79 tests passed。
- r40a `B88C69F7…`（首版 UniTask + 重叠，无同步修复）归档 `build/incoming/fullauto-0.4.6.36-20270102-2027-r40-first/`（A 1,207,954 B / B 1,300,951 B）。
- r40b `8C9944DC…`（最内层 token + 同步修复 + choose-session 修正）归档 `...-20270102-2032-r40-syncfix/`（A 1,095,860 B / B 1,152,789 B）。
- r40c `4037031A…`（choose-session 终点改为 Submit 完成）归档 `...-20270102-2037-r40-final/`（A 1,352,663 B / B 1,458,729 B）。
- **r40d（最终）`78695217…`**：A 20:42:20 / B 20:42:36 启动、20:45:07 关闭；归档 `...-20270102-2042-r40-verify/`（A-host 1,126,583 B SHA `A890C386…`；B-client 1,285,912 B SHA `076DFD07…`）。
- 环境同 r39（`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`）；SAVE_TAG R40A..R40J；A 跑前 LAN、跑完已还原 Steam/GameAppId；无残留进程；zip 仍为 r31。

### 29.2 改了什么
- **诊断（`ResolutionTrace.Scope.cs` / `ResolutionTrace.cs`，默认关闭）**：
  - `AsyncLease` 增 `Owner/Kind/ChooseSessionId/Ambiguous`；`UniLease`、`BaselineScope` 保持；`CreateAsyncLeaseForType` 记录 `pendingSameType/peak/OVERLAP`；`AsyncVoidMoveNextPrefix`：`pending==1` 唯一压入、`pending>1` 压歧义占位 + `async_lease_ambiguous`；`OnAsyncVoidCompleted`：唯一关闭 / 重叠欠账（`_asyncCompletionDebt`，欠账==存活数批量 `completed_batch`）；`_asyncPeakByType/_asyncPeakOverall/_asyncOverlapEvents/_asyncAmbiguousCount`。
  - UniTask：`NoteUniLeaseBegin(kind, matchToken)` / `NoteUniLeaseEnd` / `MatchUniLeaseByStack`（最内层 token，同 token 多 Lease 同 Scope 取最近、不同 Scope 才 `uniTask(ambiguous)`）；`DamageCallPrefix` 挂 `Combat.Damage.DealDamage/AdjustDamage` 前缀（按名称扫描，不用 `Type.EmptyTypes`）；`CloseUniLeasesForScope` 在 `cmd_terminal` / `TeardownClosedScope` 释放；`CurrentScopeForHp` 顺序新增 2b `uniTask`。
  - choose-session：`NoteChooseSessionBegin/End`、`CurrentScopeForSubmitChangeRNumber`；`StartChangeNumberByChaosEffect` 前后缀（`ChooseSessionPrefix/Postfix`，Postfix 只记 `choose_session_open`，不关 session）；`CloseAsyncLease` 在 Submit Lease 结束时 `submit_completed`；下一 session 开始收尾上一轮。
  - Install：新增 `uniPatched`（2）、`choosePatched`（2），启动日志 "ResolutionTrace r40 … 167 个挂点"；`MapStats` 增 `asyncPeak/asyncOverlapEvents/asyncAmbiguous/uniLeases/uniBegin/uniEnd/uniAmbiguous/chooseSession`。
- **同步修复（`EnemySync.cs`，独立于诊断；请单独审阅/提交）**：
  - `ApplyScalePayload`：`_applying = true;` 后加 `SuppressHpEvents(true);`，`finally` 里 `SuppressHpEvents(false);`（在 `_applying=false` 前）。
  - `ScaleSections`：内部 `needSuppress = !HpEventsSuppressed; if (needSuppress) SuppressHpEvents(true);` → `try { … SetSectionValue(sec, wantInt); _hpSeen[enemyId+":"+i] = wantInt; … } finally { if (needSuppress) SuppressHpEvents(false); }`；`_hpSeen` 从"写前登记"改为**写入成功后**登记；`enemyId = BattleIdOf(enemy)`。
  - 原因与验证见 §29.3；影响：难度缩放不再二次广播 `EnemyHpSetAction`；`ScaleFingerprint`（只读段上限）/`EnemyScaleAckAction` 未改；`SetMaxHpOf`/比例搬运未改。
- `DamageEvents.cs`/`GameAdapterBridge.cs`/`DiceCoopPlugin.cs` 无改动。

### 29.3 实测（r40d 最终 + 前几轮）
- **async void 重叠**：r39final 日志已有同类型重叠（`OrbHolderForSubGame/<PutOrb>` 峰值 7、`EnemyIntentionBase/<Initialize>` 峰值 4、`NumberPopOff` 峰值 4）；r40d `asyncPeak=7`、`asyncOverlapEvents` A 35 / B 31、`async_lease_ambiguous` A 154 / B 113；A/B `async_void_begin/end` 108/108、102/102。**r39 的 LIFO 在重叠类型上不成立**；r40 重叠时不归属（歧义占位→unscoped），完成按类型欠账批量收口（`completed_batch` A 59 / B 42；`completed` A 49 / B 60）。
- **UniTask**：`unilease_begin/end` A 36/36、B 28/28（r40d）；`hp_writer_open` origin `uniTask:Damage` A 14 / B 12；`unilease` 绝大多数 `startOrigin=command`（如 `Damage.DealDamage scope=#S76/#S72/#S58`）。`AdjustDamage` 有 idle 调用（`scope=unscoped startOrigin=idle:other` A4/B4）。`uniAmbiguous=0`（r40b 修正后）。r40a 曾因父级 token 误判 `uniTask(ambiguous)` A6/B10。
- **SubmitChangeRNumber**：r40a 全部 `scope=unscoped startOrigin=idle:other`（r39 行为）；r40c/r40d 全部 `scope=#S… origin=chooseSession#C…`（r40d A 6/6、B 6/6；r40c A 5/5、B 6/6）；`choose_session_end why=submit_completed`（r40d A 8 / B 9）。`choose_session_begin` 的 `scope` 例：A `#S16/#S30/#S34/#S54/#S60/#S69`，B `#S16/#S28/#S51/#S55/#S61/#S70`。
- **同步修复**：r40b B 4 轮、r40d B 6 轮难度包 `baseline_end … hpProduced=0 hpSent=0 writersOpened=0 activeWriters=0 pendingHpSend=0`；`hp_set_sent` 仅真实玩家改血（r40b B 5 条）；`[难度] 已应用房主第 N 轮难度包：… 指纹=…` 正常；后续真实伤害仍广播（`hp_event_produced/sent` 中 `uniTask:Damage`、`asyncVoid` 正常）。
- **r40d 计数**：A `scope_begin=111 / close_ready=108`、B `129 / 125`；`scope_close_blocked` A 12（`pendingAsyncVoid×9 + unknownTerminal×3`）、B 15（`pendingAsyncVoid×12 + unknownTerminal×3`）；`closedByAsyncVoidEnd` A 9/9、B 12/12；`unscoped_shared_write` **A 0 / B 0**；状态不一致/分叉 **A 0 / B 0**（r40b A 3/1）。
- **末尾未关闭**：A 仅 `#S1/#S2/#S3` 三个 unknown 菜单 Scope；B 多一个 `#S129 CommandCastCard(Block)` 关闭瞬间 `pendingAsyncVoid=1`（`NumberPopOff` 重叠 batch-close 时间窗，r40c 已实证；r40d 中 `closedByAsyncVoidEnd` 12/12 全匹配，属进程关闭截断，非泄漏；`asyncLeases` 关前 map 0–1）。
- 异常计数均 0（`async_void_error/exception`、`unilease_error`、`unilease_end_unmatched`、`choose_session_error`、`baseline_close_blocked`、`cleanup_error`、`finish_complete_contradiction`、`trigger_end_unknown/out_of_order` 等）。

### 29.4 未覆盖 / 限制
- 重叠 async void 无实例身份（HarmonyX 对值类型 `MoveNext` 不能注入 `__instance`）：r40 是 fail-closed（歧义→unscoped、完成欠账批量），不是精确匹配；`#S129` 的 pending 窗口是证据。
- `EnemyPhaseScope` 仍仅 `Layer` 标签；Running-at-cleanup、反制、GameOver 清队、真正嵌套帧、Spawn/AutoPlay、遗物→Trigger→孙命令、>20s 未关帧、`skipped_invalid`、Trigger 异常路径未覆盖；`ChooseSession` 假设单层。
- r40d `hp_writer_open` 仍有 `asyncVoid` 4/7 条（Scope 为 null 的 asyncVoid 续体）；本样本未产生对应 HP 事件，`unscoped=0` 不是"不存在"的保证。
- 同步修复与诊断在同一构建/提交中，但改动点已在 §29.2 明确标注；回退时仅需还原 `EnemySync.cs` 两处（`ApplyScalePayload` 的 Suppress 两行、`ScaleSections` 的 Suppress 包裹与 `_hpSeen` 时机）。

### 29.5 结论 / 下一步
- r40 完成 GPT 对 r39 复审的 P0/P1：重叠验证（发现并 fail-closed）、UniTask 显式因果（只挂两处，token 证明）、SubmitChangeRNumber 父链（choose-session）、难度缩放同步修复（独立验证）。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。下一步 r41：收敛剩余未识别异步来源（`AdjustDamage` idle 调用、asyncVoid 无上下文写入）；补 P1 覆盖；把同步修复拆出单独提交/回归测试；对重叠实例身份承认边界或探索替代注入方案（如 `AsyncVoidMethodBuilder.Start` 泛型包装）。

## 30. 第 41 轮（2027-01-02 21:01–21:12）：UniTask 真实终态、choose-session 仅由 Submit 结束、来源优先级统一、FillSections 兜底（r41）

> 诊断部分仍默认关闭（`DICE_COOP_RESOLUTION_TRACE=1`）。本轮**只修生命周期与优先级边界**，未扩大挂点范围（仅 +6 个 UniTask 终态挂点）。同步修复仅补齐 r40 已引入的抑制范围（`FillSections` 回退分支）。不启动 Ticket、不做正式 ResolutionGroup。

### 30.1 构建 / 运行 / 现场
- 最终插件 `DiceomancerCoop.dll` **922,112 B / `C5F4ACF70F9335C8EE015DF1006E563A4970EBFECFDB375596360C66C286266D`**（**173 个挂点** = r40 的 167 + `AsyncUniTaskMethodBuilder` 非泛型 `SetResult/SetException` 2 + 封闭泛型 `<int>`/`<Damage.DamageResult>` 各 2）；Core `FB98BE83…` 未变；79 tests passed。
- 前期：`445B9AA0…`（921,600 B，只挂非泛型 builder）归档 `...-20270102-2101-r41-first/`；`5F1840D3…`（对开放泛型 `AsyncUniTaskMethodBuilder<T>` 直接 Patch 报 `ArgumentNullException`）未归档；最终 `C5F4ACF7…` 对封闭构造逐个挂。
- 最终运行：A 21:07:09 / B 21:07:25 启动、21:11:59 关闭（约 4.8 分钟，各 5 胜）；归档 `...-20270102-2107-r41-final/`（A-host 2,479,011 B SHA `A2864D85…`；B-client 2,475,371 B SHA `59E55A68…`）。
- 环境同 r40（`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`）；SAVE_TAG R41A..R41F；A 跑前 LAN、跑完已还原 Steam/GameAppId；无残留进程；zip 仍为 r31。

### 30.2 改了什么
- **诊断（`ResolutionTrace.Scope.cs` / `ResolutionTrace.cs`，默认关闭）**：
  - **UniTask 真实终态**：`UniLease` 增 `SmType/CompletionSeen`；`DamageCallPrefix` 通过 `AsyncStateMachineAttribute`（回退按 `<Method>d__` 找嵌套类型）取状态机类型，`NoteUniLeaseBegin(kind, token, smType)` 记录；`_uniCompletionDebt/_uniPeakByType/_uniOverlapEvents/_uniPeakOverall`；`OnUniTaskCompleted(smType, why)` 按类型记欠账、欠账==存活数时批量收尾（`unilease_end … why=unilease_terminal:completed match=unique|batch_all_done`）。
  - Install 新增 `UniTaskSetResultPrefix/UniTaskSetExceptionPrefix`（`OnUniTaskBuilderTerminal`：从栈取最内层 token → `SmType` → `OnUniTaskCompleted`）：非泛型 builder + 封闭泛型 `AsyncUniTaskMethodBuilder<int>` / `<Damage.DamageResult>` 共 6 个挂点。
  - **删除 `cmd_terminal` 处的 `CloseUniLeasesForScope`**：仅在 `TeardownClosedScope`（Scope 冻结）兜底（`fallback=1`）；`Scope==null` 的 Lease 也由真实终态释放。
  - **choose-session 仅由 Submit 结束**：`AsyncLease.EndsChooseSession`；`CreateAsyncLeaseForType` 用 `IsStateMachineOf(t, "RollNumberManager", "SubmitChangeRNumber")`（按声明类型名+方法名，去 `d__NN`）识别；仅 `EndsChooseSession && ChooseSessionId == _chooseSessionId && _chooseSessionActive` 才 `NoteChooseSessionEnd("submit_completed:…")`。
  - **来源优先级统一**：`CurrentScopeForUniStart` 先 `StackHint()`→`ClassifyOrigin`，`remoteControl` 立即 null，再按 async 栈 → Trigger 栈 → 已识别命令链继承。
  - `MapStats` 增 `uniPeak/uniOverlapEvents/uniDebtTypes`。
- **同步修复补齐（`EnemySync.cs` `ScaleSections`，沿用 r40 的独立修复）**：`needSuppress` 判定与 `SuppressHpEvents(true)` **前移到方法开头**，`try { if (before == null || oldMax <= 0) { FillSections(enemy, newMax); return; } … } finally { if (needSuppress) SuppressHpEvents(false); }`；`FillSections` 回退分支现在也被抑制包裹；`_hpSeen` 仍在写入成功后更新。
- `DamageEvents.cs`/`GameAdapterBridge.cs`/`DiceCoopPlugin.cs` 无改动。

### 30.3 实测（r41 最终 `C5F4ACF7…`）
- 计数：A `execute_start=37 / finish_complete=34 / finish_cancelled=3 / win=5`；B `42 / 39 / 2 / 5`。`scope_begin / scope_close_ready`：A `181 / 178`、B `204 / 201`；末尾 A/B 各剩 `#S1/#S2/#S3` 三个 unknown 菜单 Scope。`scope_close_blocked` A 18（`pendingAsyncVoid×15 + unknownTerminal×3`）、B 23（`pendingAsyncVoid×20 + unknownTerminal×3`）。
- async void：`async_void_begin/end` A 207/207、B 183/182（关闭时 1 个 pending 为 unscoped `NumberPopOff`，不阻塞 Scope）；`async_lease_ambiguous` A 321 / B 185。
- **UniTask 生命周期闭合**：`unilease_begin/end` A **90/90**、B **46/46**；`unilease_completion` A 90（`<DealDamage>d__1` 58、`<AdjustDamage>d__4` 32）、B 46（23/23）；`unilease_end` **全部 `unilease_terminal:completed`**（非 terminal 计数 0、`scope_closed` 兜底 0）；`unilease_completion` 的 `liveSameType` 全为 1（`uniPeak=1、uniOverlapEvents=0、uniDebtTypes=0、uniAmbiguous=0`）。
- **choose-session**：`choose_session_begin/end` A 9/9、B 9/9，全部 `submit_completed:completed`；`SubmitChangeRNumber` Lease 全部继承 `#S…`（`chooseSession#C…`）。
- **归属**：`hp_writer_open` origin：A `uniTask:Damage 61 / asyncVoid 10`，B `uniTask:Damage 40 / asyncVoid 15`；**`unscoped_shared_write` A 0 / B 0**；`unilease_error/unilease_end_unmatched/choose_session_error/async_void_error/async_void_exception` 均 0。
- **同步修复**：B 6 轮难度包 `baseline_end … hpProduced=0 hpSent=0 writersOpened=0 activeWriters=0 pendingHpSend=0`。
- **A 的 @#31/#32 不一致/分叉非 r41 引入**：`[21:09:46.940] [敌人] 忽略 P1 的血量设置（他在另一场战斗里）` → `[21:09:48.896] 同场座位变化（0,1）→ 下一轮重发敌人全量` → A 本地 `75/75` vs B `54/75`（B 已把自己那侧打到 54/75）。属 r28–r31 已记录的 `BattleScope` 同场心跳滞后残余；B 侧 0 不一致。r41 诊断改动只读，同步改动仅在 `ScaleSections` 抑制范围，不涉及该路径。
- **未直接压测（GPT 点名的专项）**：同 Scope 两条 Damage 链并发（`uniPeak=1、uniOverlapEvents=0`）、UniTask 同类型多 Lease 欠账批量（`liveSameType` 全 1）、`FillSections`（`before==null`）分支、`SetException` 路径（`unilease_completion` 全 `why=completed`）。"先完成一条不影响另一条"与"多 Lease 欠账批量"目前只由代码结构 + r40 async void 欠账模型类比支持，**没有实机样本**。

### 30.4 未覆盖 / 限制
- 未直接验证：同 Scope 两条 Damage 链并发、UniTask 同类型多 Lease 欠账批量、`FillSections` 回退分支、`SetException` 路径。
- `EnemyPhaseScope` 仍仅 `Layer` 标签；Running-at-cleanup、反制、GameOver 清队、真正嵌套帧、Spawn/AutoPlay、遗物→Trigger→孙命令、>20s 未关帧、`skipped_invalid`、Trigger 异常路径未覆盖；`ChooseSession` 假设单层。
- 重叠 async void 仍无实例身份（fail-closed + 完成欠账）；`async_lease_ambiguous` A 321 / B 185。
- 同步修复（r40 的 `SuppressHpEvents` + `_hpSeen` 时机 + r41 的 `FillSections` 兜底）仍与诊断在同一构建/提交中；建议后续拆出单独提交与回归测试。
- 联机旧账：r41 A 2 次不一致/1 次分叉（BattleScope 同场心跳残余），B 0。

### 30.5 结论 / 下一步
- r41 完成 GPT 对 r40 复审的 P0/P1：UniTask Lease 改为真实终态追踪（`SetResult/SetException`，`unilease_terminal` 90/90 与 46/46，兜底 0，`cmd_terminal` 提前清理已删除）；choose-session 仅由 SubmitChangeRNumber 的 Lease 结束（`EndsChooseSession`，状态机按类型名+方法名识别，不再依赖 `d__61`）；`CurrentScopeForUniStart` 来源优先级与 `CurrentScopeForHp` 统一；`ScaleSections` 的 `FillSections` 回退分支纳入抑制。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。下一步 r42：补 GPT 点名的两个 UniTask 专项样本（同 Scope 并发两条 Damage 链；idle AdjustDamage 后再 scoped 调用），补 P1 覆盖（Running-at-cleanup、反制、GameOver 等），并继续把同步修复拆出独立提交。

## 31. 第 42 轮（2027-01-02 21:29–21:34）：UniTask 终态「最内层状态机帧」、欠账模型单测、EnemySync 修复独立分支（r42）

> 诊断部分仍默认关闭（`DICE_COOP_RESOLUTION_TRACE=1`）。**未新增挂点（173 个，与 r41 相同）**。不启动 Ticket、不做正式 ResolutionGroup。

### 31.1 构建 / 运行 / 现场
- 最终插件 `DiceomancerCoop.dll` **925,184 B / `B3061972BF23D3DBDD59CAA8B878A6569E7540D5F7CDCBA70E2D75209CFADA60`**（173 个挂点；新增 `UniTaskLeaseDebt.cs` 纯类，无新挂点；`unilease_completion` 多 `via=` 字段）；Core `FB98BE83…` 未变；**99 tests passed**（79 + 20 新断言）。中间构建 `851E1B82…`（924,672 B，加 `via`/单测前）未部署。
- 运行：A 21:29:42 / B 21:29:59 启动，21:34:20 关闭（约 4.6 分钟，各 5 胜）；归档 `build/incoming/fullauto-0.4.6.36-20270102-2129-r42-final/`（A-host 2,319,919 B SHA `1FF12D33…`；B-client 2,642,195 B SHA `F39EC0E5…`）。
- 环境同 r41（`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`）；SAVE_TAG R42A/R42B；A 跑前 LAN、跑完已还原 Steam/GameAppId；无残留进程；zip 仍为 r31。部署前 r41 DLL 备份 `build/backups/r41-dlls/`。

### 31.2 终态归属（GPT 复审 P0 §1）
- 问题（r41）：`OnUniTaskBuilderTerminal` 用 `StackHint()` 里的 token 子串（`<DealDamage>d__`）认定完成者 → 父 `DealDamage.MoveNext` 等待子 UniTask、子先完成时，栈里仍有 DealDamage 帧 → 误记父完成。
- r42：从调用栈最内层往上扫，跳过本插件与 `Cysharp.Threading.Tasks` 帧，取**第一个实现 `IAsyncStateMachine` 的声明类型**为「最内层状态机」；该类型 == 存活 Lease 的 SmType → `OnUniTaskCompleted`（`via=innermost_sm`）；最内层不是被跟踪类型 → 忽略（`uniTermIgnored`），若外层还有存活被跟踪帧 → `uniTermHazard` + `unilease_terminal_reject`；无状态机帧才退回 token 搜索（`uniTermFallback` + `unilease_terminal_fallback`）。仍是类型级（值类型状态机/builder 无实例可用），不是实例级。
- 实测：`unilease_begin/end` A **89/89**、B **73/73**，`why=unilease_terminal:completed` 全部；`via=innermost_sm` 全部（`uniTermFallback=0`）；`unilease_completion`：DealDamage A59/B37、AdjustDamage A30/B36；`uniTermIgnored` A 2 / B 0；`uniTermHazard` 0/0；`uniTermFallback` 0/0；`uniPeak=1、uniOverlapEvents=0、uniDebtTypes=0`。
- 其余：`choose_session_begin/end` 10/10、11/11（全 `submit_completed:completed`）；`hp_writer_open` origin A `uniTask:Damage 42 / asyncVoid 11`、B `52 / 12`；`unscoped_shared_write` 0/0；`scope_begin/close_ready` A 148/144、B 185/181；结束剩 4 个未关 Scope（`#S1/#S2/#S3` unknown 菜单 + A `#S148` / B `#S185` 战斗收尾瞬间仍有 2 条在途命令，属正常截断）；A 状态不一致 1 / 分叉 0（@#57，`同场座位变化(0,1)→重发敌人全量`，r28–r31 BattleScope 旧账，非 r42 引入）。

### 31.3 欠账模型单测（GPT 复审 P0 §2）
- `UniTaskLeaseDebt.cs`（新增，纯逻辑无 Unity 依赖）：`NoteCompletion(type, live)` / `DebtOf` / `Clear` / `Prune`。同类型存活 N：欠账 < N 不关任何 Lease；== N 批量关该类型全部并清零；live≤0 的完成忽略。`CloseUniLeasesForScope` / `NoteUniLeaseEnd` / 批量收尾后 `Prune`（防兜底关闭后陈旧欠账提前收尾下一批）。
- 单测 6 个方法（20 断言）：单 Lease 一次关闭；2 同类型并发第 1 次不关、第 2 次批量关；类型隔离；迟到/重复不产生负欠账；Prune 清陈旧欠账；Clear 后新批次不提前关。**同类型多 Lease 并发实机仍未出现（`uniPeak=1`），只由单测覆盖**。

### 31.4 EnemySync 同步修复拆出（GPT 复审 P1 §4）
- 新分支 `origin/sync/enemysync-scaling-fix` @ `b8799ae`，基线 `7649713`（r40 前），只改 `src/Diceomancer.Coop.Plugin/EnemySync.cs`（+35/−11），与 main 的 EnemySync.cs 完全一致；审阅文档 `docs/SYNC-FIX-REVIEW.md`。
- **`SuppressHpEvents` 是计数式**：`HpEventsSuppressed => _hpSuppress > 0`，`on ? ++ : --`（不是布尔，嵌套安全）；7 个调用点全部 `true … try { … } finally { false }` 配对，内层 `needSuppress = !HpEventsSuppressed` 不会误减外层。当前无独立单测（依赖 Unity 对象）。

### 31.5 未覆盖 / 下一步
- **未在实机出现**：同 Scope 两条 Damage 链并发、同类型多 Lease 欠账批量、子 UniTask 先完成误归属（`uniTermHazard=0`）、`SetException`、`FillSections`（`before==null`）、idle AdjustDamage→scoped。
- 仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；旧账同前（A 端 BattleScope 心跳、重叠 async void 无实例身份、EnemyPhase 仅 Layer、ChooseSession 单层）。
- 下一步 r43：继续找能触发并发/异常路径的实机样本；补 P1 覆盖（Running-at-cleanup、反制、GameOver 等）。

## 32. 第 43 轮（2027-01-02 21:53–22:06）：欠账模型严格 == / 存活数变化清账、UniTask 自测入口（并发两 Lease + SetException）

> 诊断部分仍默认关闭（`DICE_COOP_RESOLUTION_TRACE=1`）；自测入口 `DICE_COOP_UNITASK_PROBE=1` 默认关闭，只在诊断启用时运行一次，不改正式同步行为。**173 个挂点，未新增**。不启动 Ticket、不做正式 ResolutionGroup。

### 32.1 欠账模型修正（GPT 复审 P0 §1）
- `UniTaskLeaseDebtModel` 每条记录 `Debt` + `LiveAtLastNote`（累计时存活数快照）。
- `NoteCompletion`：严格 `d == liveCount` 才返回 true（批量关闭）；`d > liveCount` → 不关闭、`AnomalyCount++`、清该类型欠账（fail-closed）；`LiveAtLastNote != liveCount` → 清账重来、本次通知不计入（`RebaseCount++`，返回 false）。
- `Prune`：存活 0 或存活 != 快照都清。
- 诊断：`unilease_debt_rebase`（`rebasesTotal`）、`unilease_debt_anomaly`（`anomaliesTotal`）；`trace_map_stats` 增 `uniDebtAnomalies/uniDebtRebases`；`unilease_completion` 可带 `liveChanged=1` / `ANOMALY=1`。
- 单测新增 4 组 / 28 断言：`LiveDropRebaseThenNewBatch`、`LiveDropWithoutPruneRebases`、`ExcessDebtFailsClosed`、`StrictEqualityOnly`；**127 passed**。

### 32.2 UniTask 自测入口（GPT 复审 §2/§3）
- 新增 `ResolutionTrace.UniTaskProbe.cs`（编译期引用 `$(GameDir)/Diceomancer_Data/Managed/UniTask.dll`，`Private=false`）：仅 `DICE_COOP_UNITASK_PROBE=1` 且诊断启用时运行一次。
  - **A** 自建 `async UniTask<int> ProbeYieldAsync` 两实例并发：`#U1/#U2`，`liveSameType 1→2`；第 1 次完成欠账 1/2（不关）；第 2 次 2/2 → `unilease_end ×2 match=batch_all_done`。
  - **B** 自建 `ProbeThrowAsync`：`unilease_completion … why=exception via=innermost_sm` → `unilease_end #U3 why=unilease_terminal:exception match=unique`；`caught=True ex=InvalidOperationException`（await 方仍收到异常）。
  - **C** 真实状态机：反射 `Combat.Damage.AdjustDamage(null,null,0)` / `DealDamage(null)`（NRE 在 MoveNext 第一次解引用，不改游戏状态）→ `unilease_completion … why=exception via=innermost_sm` → `unilease_end #U4/#U5 why=unilease_terminal:exception match=unique`；`observed=True ex=TargetInvocationException`。

### 32.3 实机（探针运行版 `AAB65B7D…`，933,888 B，21:53:12 启动、22:02:06 关闭，约 9 分钟）
归档 `build/incoming/fullauto-0.4.6.36-20270102-2153-r43-probe/`（A-host 2,387,376 B `0CC3D21E…`；B-client 2,821,475 B `33C07CD5…`）；A 开 `DICE_COOP_UNITASK_PROBE=1`，B 不开：
- A：`unilease_begin/end` 87/87 = 探针自建 3 条（`#U1/#U2` completed、`#U3` exception）+ 探针触发的真实 Damage 状态机 2 条（`#U4/#U5` exception）+ 正常 Damage 82 条（全 `completed`）；`uniPeak=2、uniOverlapEvents=1`、`uniDebtAnomalies=0、uniDebtRebases=0`、`uniTermIgnored=5`、`uniTermHazard=0`、`uniTermFallback=0`；choose_session 8/8；`unscoped_shared_write` 0；状态不一致 2（@#6/#28）/ 分叉 0。
- B：`unilease_begin/end` 124/124 全 `completed`；`uniPeak=1`；choose_session 7/7；unscoped 0；不一致/分叉 0/0。

### 32.4 最终版验证（`96C0878E…`，933,888 B，22:03:12 启动、22:06:16 关闭，约 3 分钟）
- 安装日志 `ResolutionTrace r43 已启用（173 个挂点…）`；两端探针未开 → **0 条 `unitask_probe_` 事件**。
- A win3：`unilease` 53/53 全 `completed`；B win3：52/52 全 `completed`；`uniPeak=1、overlap=0、debt=0、anomalies=0、rebases=0`；`termIgnored` A2/B0；unscoped 0/0；不一致 0/0、分叉 0/0。归档 `...-20270102-2203-r43-final/`（A 1,478,011 B `75FFF9EF…`、B 1,662,457 B `2E8D6844…`）。

### 32.5 未覆盖 / 下一步
- 真实 Damage 的 `SetException` 只在探针 null 实参路径触发（反射包装 `TargetInvocationException`），不是正常对局中的真实异常；自建异常为探针自身 `InvalidOperationException`。
- 真实对局同类型多 Lease 并发仍无样本（`uniPeak=1`）；`unilease_debt_rebase` / `unilease_debt_anomaly` 实机计数 0，仅单测覆盖。
- `FillSections`（`before==null`）、Running-at-cleanup、反制、GameOver 清队、ChooseSession 嵌套仍未测。`EnemySync` 修复分支不变（`sync/enemysync-scaling-fix` @ `b8799ae`）。
- 仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；zip 仍为 r31。

## 33. 第 44 轮（2027-01-02 22:18–22:31）：延迟回收边界测试与探针 D、生命周期 P1 样本盘点（r44）

> 诊断部分仍默认关闭（`DICE_COOP_RESOLUTION_TRACE=1`）；自测入口 `DICE_COOP_UNITASK_PROBE=1` 默认关闭。**未扩展 UniTask 追踪、未新增挂点（173 个）**。不启动 Ticket、不做正式 ResolutionGroup。

### 33.1 延迟回收边界（GPT 复审 §1）
- `UniTaskLeaseDebt.cs` 注释新增 r44 段：明确「存活数变化时丢弃当前完成通知 → 可能延迟 Lease 回收；若该通知是剩余 Lease 自己的终态，不会立即 unilease_end，要等 Scope teardown（`CloseUniLeasesForScope` → `fallback=1`）」。取舍：宁可暂时留账，也不猜谁完成。
- 单测 +2 组 / +14 断言（127 → **141 passed**）：`TestUniTaskDebtDroppedCompletionDelaysUntilFallback`（2→3 触发 rebase 丢弃、后续 1/3、2/3 均不关、teardown 后 Prune 清账、新批次正常）、`TestUniTaskDebtExternalCloseThenRemainingCompletes`（外部关闭 + Prune 清账后剩余 Lease 终态按新批次 live=1 立即收尾）。

### 33.2 探针 D（运行期实测）
A 开探针：`#S1` 绑定 `#U6/#U7` 两个同类型 Lease → 第 1 条完成欠账 1/2 → 起 `#U8` 使 live 2→3 → 第 2 条完成 `completionDebt=0 liveChanged=1` + `unilease_debt_rebase rebasesTotal=1`（通知丢弃）→ 第 3 条完成欠账 1/3（不关）→ 3 条状态机全完成但 Lease 全滞留 → `CloseUniLeasesForScope(s,"probe_scope_teardown")` 兜底 3 条 `why=probe_scope_teardown fallback=1`，`uniDebtTypes=0`。

### 33.3 实机（探针版 `54863734…`，22:18:02 启动、22:22:49 关闭，A/B 各 5 胜）
归档 `build/incoming/fullauto-0.4.6.36-20270102-2218-r44-probe/`（A 2,146,938 B `F6B1D5F1…`；B 2,739,681 B `902A0E30…`）：
- A `unilease` 64/64（completed 58 + exception 3 + probe_scope_teardown 3）；B 64/64 全 completed；A `uniPeak=3、overlap=3、rebase=1、anomaly=0`；B `uniPeak=1`。
- 新增真实清队样本：A/B `cleanup_begin=5`（全 `battle_over_cleanup`，finishes=1 queued=1 running=0），`finish_cancelled` A1/B5。
- choose_session 13/13；unscoped 0/0；A 状态不一致 1（@#14，本地 4/132 vs 对方 5/132，前后 `同场座位变化（0,1）→ 重发敌人全量`）/ 分叉 0。

### 33.4 生命周期 P1 盘点（65 归档 / 136 日志 / 73 种事件）
- 有样本：`cleanup_begin/confirmed=141`、`finish_cancelled=73`、`finish_battleover_resolve=71`、`battle_over_cleanup=4`、`encounter_end_state=113`、`choose_session_begin/end=133/133`。
- **零样本**：`countered_start`、`finish_keep_running`、`gameover_cleanup`、`cleanup_dropped`、`unknown_removal`、`skipped_invalid`。
- 结论：Running-at-cleanup、反制、GameOver 清队、`skipped_invalid` 至今无真实对局样本；本轮未为 P1 新增挂点/探针。

### 33.5 最终版验证（`CFCD0F06…`，936,960 B，22:28:46 启动、22:31:28 关闭，两端探针未开）
- 安装日志 `ResolutionTrace r44 已启用（173 个挂点…）`；0 条 probe 事件；A win3 `unilease` 30/30、B win3 36/36 全 completed；`uniPeak=1、overlap=0、debt=0、anomalies=0、rebases=0`；choose_session 8/8 与 8/8；unscoped 0/0；不一致 0/0、分叉 0/0。归档 `...-20270102-2228-r44-final2/`（A 1,153,959 B `89BEDCB6…`；B 1,392,068 B `708C7AFE…`）。
- 前一版 `FC8A01D3…`（缺注释，同源码）22:23:57–22:27:18 跑过：A 49/49、B 52/52，探针 0；A 1 次不一致 @#28（P1 批量伤害之后，本地 9/60 vs 对方 5/60）无分叉；归档 `...-20270102-2223-r44-final/`。

### 33.6 未覆盖 / 下一步
- 延迟回收的自然对局样本未出现（`unilease_debt_rebase` 正常对局 0 次）；探针 D 的 teardown 直接调用真实 `CloseUniLeasesForScope`。
- 同类型并发仅探针 A/D；类型级 + 欠账，非实例级身份。
- P1：Running-at-cleanup、反制、GameOver、`skipped_invalid` 仍零样本；ChooseSession 单层假设未测。
- BattleScope 旧问题仍在（r44 探针轮 A 1 次不一致）；`EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`。
- 仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；zip 仍为 r31。

## 34. 第 45 轮（2027-01-02 22:52–23:02）：生命周期 P1 定向取样（反制、Running-at-cleanup）；更正 r44 盘点口径（r45）

> 诊断默认关闭（`DICE_COOP_RESOLUTION_TRACE=1`）；探针 `DICE_COOP_UNITASK_PROBE=1` / `DICE_COOP_LIFECYCLE_PROBE=counter_at_resolve|gameover_at_finish` 均默认关闭。**未改 UniTask 模型、未新增挂点（173 个）、未改同步行为**。不启动 Ticket、不做正式 ResolutionGroup。

### 34.1 更正 r44 的 P1 盘点口径
r44 只按事件名聚合，漏了 `reason=` 字段。按 `ev|reason` 重新聚合 65 归档 / 136 日志：
- **有真实样本**：`skipped_invalid` 8（`cmd_terminal_inferred|skipped_invalid=4` + `cmd_terminal|skipped_invalid=4`，均为 `CommandIntentionTriggered` 的 CheckIsValid=false）、`cleanup_dropped` 415、`gameover_cleanup` 14（`cleanup_begin|gameover_cleanup=7` + `cleanup_confirmed` 7，均 running=0 finishes=0）、`unknown_removal` 230、`finish_cancelled|battle_over_cleanup=84`、`finish_battleover_resolve=71`。
- **r45 前零样本**：`countered_start`、`finish_keep_running`、`resolver_complete_no_finish`。

### 34.2 反制路径（`countered_start`）
- 新增 `ResolutionTrace.LifecycleProbe.cs`（默认关闭）：token `counter_at_resolve` 在 `CommandResolveCard.Execute` 前缀（resolve 帧建立后）调用真实 `CardBase.CardBeenCountered()` → `Execute` 自己检查 `IsCardCountered()` 为真 → 走真实反制分支（`await CardBeenCountered()`，不创建 `CommandCardFinish`）。
- 实测（`C5D8D8AA…`，22:52:01–22:53:58，A 开探针/B 不开，各 2 胜；归档 `...-20270102-2252-r45-counter/`）：`lifecycle_probe_counter_inject card=StoneAxe` → `countered_start id=1` → `resolver_complete_no_finish id=1 countered=1 scope=#S18` → `frame_closed id=1 terminal=resolver_countered` → `cmd_terminal type=CommandResolveCard reason=completed`；A/B 0 不一致，unilease 16/16、12/12。

### 34.3 Running-at-cleanup（`finish_keep_running`）
- token `gameover_at_finish` 在 `CommandCardFinish.Execute` 前缀调用真实 `PlayerCommandHandler.GameOverAndCleanAllCommand()`（`CommandGameOver.GameOver()` 内部那一句；`new CommandGameOver()` 被插件 `DeathSync.GameOverPrefix` 在联机队友活着时有意拦截）。
- 实测（`5DEC3843…`，22:56:52–22:58:38，各 2 胜；归档 `...-20270102-2256-r45-gameover/`）：`finish_execute_start id=1 state=running` → `cleanup_candidate executing=1 state=finish_running` → `cleanup_begin reason=gameover_cleanup finishes=1 running=1` → `finish_keep_running id=1 inQueue=0 executing=1` → `cleanup_confirmed keepRunning=1` → 该 Finish 继续 `finish_complete id=1` → `frame_closed terminal=finish_complete` → `cmd_terminal completed`。A `cleanup_begin=3`（gameover×1 + battle_over×2）、`finish_keep_running=1`、`finish_complete=4`、`finish_cancelled=1`；B `finish_keep_running=0`；A 状态不一致 1（@#8 本地 3/60 vs 对方「敌=分场」）/ 分叉 0。

### 34.4 最终版验证（`F1D64191…`，939,520 B，22:59:39–23:02:21，两端探针均未开）
- 安装日志 `ResolutionTrace r45 已启用（173 个挂点…）`；0 条 probe 事件；A/B 各 3 胜；`unilease` A 53/53、B 48/48 全 completed；choose_session 8/8 与 6/6；unscoped 0/0；A 状态不一致 1（@#8，本地 7/60 vs 对方 10/60）/ 分叉 0，B 0/0。归档 `...-20270102-2259-r45-final/`（A 1,390,155 B `058DCCB3…`；B 1,477,191 B `8D53420C…`）。

### 34.5 未覆盖 / 下一步
- 反制与 Running-at-cleanup 均为**探针注入**的受控样本；正常对局自然出现频率未知（历史归档 `EnemyIntentionCounterSpell` 仅 3 次提及、未产生 countered_start）。
- `gameover_at_finish` 调真实 `GameOverAndCleanAllCommand()`，绕过被 `DeathSync.GameOverPrefix` 有意拦截的 `new CommandGameOver()` 构造链。
- BattleScope 旧问题仍在；`EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`。
- 仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；zip 仍为 r31。

## 35. 第 46 轮（2027-01-02 23:11–23:21）：反制探针收紧为仅置 `_isCountered` 标记、注释对齐实现、BattleScope 旧账独立分析（r46）

> 诊断默认关闭；探针默认关闭。**未改 UniTask 模型、未新增挂点（173 个）、未改同步行为**。不启动 Ticket、不做正式 ResolutionGroup。

### 35.1 反制探针重复调用核查
- 游戏源码里两个同名不同类方法：`CardBase.CardBeenCountered()`（`public void`，只设 `_isCountered=true`，或 `CardCantBeCountered` 时 `AlterFeedBack()`）；`CommandResolveCard.CardBeenCountered()`（`private async UniTask`，反制动画/音效/换位/`ResetCountered`）。`Execute` 里 `await CardBeenCountered()` 调的是后者；r45 探针反射的是 `card.GetType()`（`CardBase`）的 void 版本——**没有重复执行同一方法**，也没有未观察的 awaitable。
- r46 仍收紧：`counter_at_resolve` 只反射置 `CardBase._isCountered=true`（`private bool`），不调用任何游戏方法；原始 `Execute` 自己走一次真实反制分支。实测（`8457A042…`，23:11:03–23:12:43，各 2 胜，归档 `...-20270102-2311-r46-counter/`）：`lifecycle_probe_counter_inject`（仅置标记）→ `countered_start id=1` → `resolver_complete_no_finish countered=1` → `frame_closed terminal=resolver_countered` → `cmd_terminal completed`；A 13/13、B 12/12，0 不一致。

### 35.2 注释修正
- `ResolutionTrace.LifecycleProbe.cs` 顶部 XML 与 `ResolutionTrace.cs` 两处调用点注释改为实际实现：`gameover_at_finish` 直接调 `PlayerCommandHandler.GameOverAndCleanAllCommand()`，**不经过** `new CommandGameOver()`。回归（23:13:03–23:14:40，各 2 胜，归档 `...-20270102-2313-r46-gameover/`）行为不变：`finish_keep_running=1`、`cleanup_confirmed keepRunning=1`、`finish_complete id=1`；A 1 次不一致（@#3，本地 3/40 vs 对方「敌=分场」）/ 分叉 0。

### 35.3 最终回归（`8457A042…`，939,520 B，23:19:13–23:21:39，探针均未开）
- 安装日志 `ResolutionTrace r46`、173 挂点、0 条 probe 事件；A/B 各 2 胜；`unilease` A 37/37、B 25/25 全 completed；choose_session 6/6 与 6/6；unscoped 0/0；状态不一致 0/0、分叉 0/0。归档 `...-20270102-2319-r46-final/`（A 1,124,904 B `80F6550A…`；B 1,229,875 B `359A7542…`）。

### 35.4 BattleScope 旧账独立分析（未修）
- 链路：`PlayerStateSync.Capture` 的 `InBattle = EnemySync.AnyEnemy ? 1 : 0`、`BattleId = AnyEnemy ? SafeNodeIndex() : -1` 是瞬时快照 → 开战/收尾/换节点瞬间 B 侧 `AnyEnemy` 短暂为 false → A 的 `BattleScope.InBattleSeats()`（严格按 `InBattle==1 && BattleId==myId` 过滤，无 NodeIndex 兜底；`SameBattleAs()` 才有）座签 `(0,1)→(0)→(0,1)` 抖动 → `EnemySync.Tick` 每次 `_lastSent=""` 触发**非定序 Control** 的 `EnemyStateAction` 全量重发 → 与定序的 HP 增量（`SendOrdered`）交错 → 采样时刻两端 HP 不同 → 「状态不一致」/`敌=分场`。
- r46 未修；可能方向：座签去抖/迟滞、全量重发也走定序、或「刚离开战斗」心跳宽限一拍。留待单独同步修复。

### 35.5 未覆盖 / 下一步
- 反制/Running-at-cleanup 仍为探针注入的受控样本；BattleScope 旧账未修（r46 gameover 轮仍复现 1 次）。
- `EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`。
- 仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；zip 仍为 r31。

## 36. 第 47 轮（2027-01-02 23:32–23:39）：`_isCountered` 反射定位加固（逐级 BaseType + 回读）、更正 InBattleSeats/SameBattleAs 混写、BattleScope 竞态日志实证（r47）

> 诊断默认关闭；探针默认关闭。**未改 UniTask 模型、未新增挂点（173 个）、未改同步行为**。不启动 Ticket、不做正式 ResolutionGroup。

### 36.1 `_isCountered` 反射定位加固（GPT 复审 §1）
- r46 的 `card.GetType().GetField("_isCountered", NonPublic|Instance)` 不返回基类 private 字段。r47 新增 `FindInstanceFieldInHierarchy`：从 `card.GetType()` 逐级 `BaseType`（`DeclaredOnly`）查找，记录声明类型 `declType`；`SetValue(card,true)` 后 `GetValue` 回读确认 true，失败记 `lifecycle_probe_error` 并中止；成功多打一条 `lifecycle_probe_counter_verify`。
- 实测（`B8A82F62…`，23:32:18–23:34:40，A 开探针/B 不开，各 3 胜；归档 `...-20270102-2332-r47-counter/`，A 1,117,270 B `9AE57EDE…`、B 1,092,774 B `DD392ECE…`）：`lifecycle_probe_counter_inject card=Javelin runtimeType=CardBase declType=CardBase` → `lifecycle_probe_counter_verify … _isCountered=true (readback ok)` → `countered_start id=1` → `resolver_complete_no_finish countered=1` → `frame_closed terminal=resolver_countered` → `cmd_terminal completed`；A `unilease` 26/26、B 17/17；0 不一致。
- 注：本轮运行时类型即 `CardBase`，未实际走派生类分支；查找已不依赖具体类型，`declType` 可核对。

### 36.2 更正 `InBattleSeats()` 与 `SameBattleAs()`（GPT 复审 §3）
- `BattleScope.InBattleSeats()` 严格按 `InBattle==1 && BattleId==myId` 过滤，**没有** `NodeIndex` 兜底；`NodeIndex` 兜底只在 `SameBattleAs()`（报文接收路径）。r46 findings 与 §35.4 的混写已在 r47 改正。

### 36.3 BattleScope 竞态：全量快照覆盖在途增量（日志实证）
r45 最终版 @#8（A 本地 7/60 vs 对方 10/60）时间线（A=房主、B=客机）：
- A 23:00:50.306 `host_snapshot_send len=84`，`广播敌人状态：1:0,6,4/60`（A 当时 10/60）；
- B 23:00:50.321 自己的 `CommandTriggeredRelic` 伤害：`hp_event_produced he=9 kind=deltaBatch deltas=1:3` → `hp_delta_batch_sent` → 本地 `段血 0,3,4 → 0,6,4（总 10/60）`；**同一毫秒**应用 A 的全量快照（`段血 0,3,4 → 0,6,4`）——B 刚写下的 `0,6,4` 被 A 的旧快照覆盖；
- A 23:00:50.338 才收到 B 的 Δ3 并应用：`hp_event_received kind=deltaBatch from=1 … Applied`，A 变 7/60；
- A 23:00:50.721 报 `状态不一致 @#8`：本地 7/60 vs 对方 10/60。
- 两道闸门：`CmdBusy()` 发全量时必为 false（`EnemySync.Tick` 1251 行，否则不发；A 23:00:50.321 日志 `命令忙=0 在途=0`）；`CommandSync.ApplyingRemote` 只在命令/出牌/意图/镜像时置位（`CastSync`、`CommandMirror`、`CommandSync`、`IntentionSync`、`RequestCast`、`TurnGate`），**HP 增量（kind 40/42）不经过它**。
- 全量走 `Sync.Send`（Control 通道，`IsValueKind(23)=true` LWW）；HP 增量同样走 `Sync.Send`（Control 通道；`SendOrdered` 无调用方，见 r48 更正）。r47/r48 未改同步；修法方向：遭遇内共享 HP revision（全量携带已包含的 revision，接收端按 revision 判断先后/重放），不要简单把 `EnemyStateAction` 全改定序。

### 36.4 最终回归（`B8A82F62…`，940,544 B，23:36:49–23:39:22，约 2.5 分钟，两端探针均未开）
- 安装日志 `ResolutionTrace r47`、173 挂点、**0 条 probe 事件**；A/B 各 3 胜；`unilease` A **18/18**、B **24/24** 全 `unilease_terminal:completed`；choose_session 8/8 与 11/11；`unscoped_shared_write` 0/0；状态不一致 0/0、分叉 0/0。归档 `...-20270102-2336-r47-final/`（A 1,066,932 B `F263A414…`；B 1,350,993 B `B8C3DE94…`）。

### 36.5 未覆盖 / 下一步
- `_isCountered` 未走派生类分支；BattleScope 竞态未修（仅日志实证 + 修法方向，待单独同步分支）。
- 反制/Running-at-cleanup 仍为探针注入；`EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`。
- 仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；zip 仍为 r31。


## 37. 第 48 轮（2027-01-03）：HP 通道口径更正（两条路径都在 Control 通道）；`SendOrdered`/`ApplyHpDeltaBatch` 注释对齐；探针 inject 后移；README/REVIEW-BRIEF 同步（r48）

> 诊断默认关闭；探针默认关闭。**未改 UniTask 模型、未新增挂点（173 个）、未改同步行为**（`Sync.cs`/`EnemySync.cs` 仅注释行变化）。不启动 Ticket、不做正式 ResolutionGroup。

### 37.1 更正 HP 通道口径（GPT 复审 §1，关键）
- `DamageEvents.cs` 213–215：`Sync.Send(new EnemyHpDeltaBatchAction{…})`（注释明写「仍走 Control 通道」）；`EnemySync.EmitHpSet` 2132：`Sync.Send(new EnemyHpSetAction{…})`；`Sync.SendOrdered` **全仓无调用方**；`IsValueKind()` 白名单 `23,24,26,28,31,32,33,39`（含 23/39，**不含 40/42**）。
- 结论：kind 23 全量 与 kind 42 增量都在 Control 通道，**没有共享 revision / 因果序号**；kind 42 连 LWW 都不经过。r47 的覆盖现象不因此被推翻，反而更准确：快照先发出不代表先于客机自己的伤害结果生效。
- 修法方向：遭遇内共享 HP revision（全量携带已包含的 revision，接收端按 revision 判断先后/重放）；不要只加 `CmdBusy()` 等待；不建议把全量统一进 ActionLog。r48 未改同步，留待单独同步分支。

### 37.2 注释对齐
- `Sync.SendOrdered()` XML 注释改为「历史方法（当前无调用方）」；`EnemySync.ApplyHpDeltaBatch()` 注释改为「一条原子 Control 消息（Kind 42，不是有序动作），不在 IsValueKind 白名单、与 kind 23 无共享 revision」。

### 37.3 探针时序
- `ResolutionTrace.LifecycleProbe.cs`：`lifecycle_probe_counter_inject` 移到 `SetValue` + `GetValue` 回读确认之后（失败时只出 `lifecycle_probe_error`）。

### 37.4 文档同步
- README 目录说明 `79 tests` → `141 tests`；REVIEW-BRIEF 标题 `（2026-12-31 快照）` → `（2027-01-03 快照，r48）`；findings r46/r47 与 §36 的 HP 通道口径已按 §37.1 更正。

### 37.5 回归与限制
- 最终构建 `498923EEDAD1139E73E989E34A1DA5BCEB660F8ACB784347B0697E47CDC1509C`（940,544 B，173 挂点；安装日志 r48）；Core `FB98BE83…` 未变；**141 tests passed**。
- 探针全关回归：见本轮日志归档；反制探针复跑确认 inject 在 verify 之前相邻出现、链路不变。
- 未修同步（HP revision 待单独分支）；反制/Running-at-cleanup 仍为探针注入；BattleScope 竞态未修；`EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`；仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；zip 仍为 r31。


## 38. 第 49 轮（2027-01-03）：文档整理（r48 标题时间、README 阅读指引、同步分支 HEAD 说明）；HP revision 协议设计稿（r49，只设计不改代码）

> r49 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不扩展 ResolutionTrace**。不启动 Ticket、不做正式 ResolutionGroup。

### 38.1 三处文档修正（GPT 复审 §4）
- `RESOLUTION-TRACE-FINDINGS.md` 第十六次诊断标题：`2027-01-03 00:xx` → `2027-01-02 23:56–2027-01-03 00:01`（实际测试跨午夜）。
- `README.md` 阅读指引：`重点读 §18–§23` → `架构定案看 §18–§23；最新诊断与实测看 §24–§37`。
- `README.md` / `docs/REVIEW-BRIEF.md` / HANDOFF 顶部当前状态：同步分支说明改为 `sync/enemysync-scaling-fix`（行为修复基线 `b8799ae`；当前 HEAD `d879302` 仅同步注释，无行为变化）。历史记录里的旧 SHA 不改；`docs/SYNC-FIX-REVIEW.md` 与 VERSION 的 r40 历史行保留 `b8799ae`（行为修复基线）。

### 38.2 HP revision 协议设计稿（新增 `docs/HP-REVISION-PROTOCOL-DESIGN.md`）
- 问题：kind 23 全量 与 kind 42 增量都在 Control 通道、无共享 revision/因果序号（r47 实证、r48 口径更正）。
- 推荐**主机权威 revision**（每怪一个 `hostNextRev[enemyId]`）：主机为所有 HP 变更分配单调 rev；客户端本地先结算为乐观值并发 `ClientHpOp{baseRev}`；主机分配 rev、应用、广播 `(kind 42/39, rev)`；接收端按 `appliedRev` 判定：增量 `rev <= appliedRev` 丢弃、全量 `HpRev < appliedRev` 不覆盖、`HpRev >= appliedRev` 应用并推进；缺口缓冲待补。**不推荐**各端独立计数器。
- 未确认乐观操作：客户端本地先结算但 `appliedRev` 不前进；收到主机全量 `HpRev >= baseRev` 不得直接覆盖（否则重演 r45 @#8）——保留乐观值+pending op 等权威 rev，或应用全量后重放未确认 op。
- 与 `EnemyHpSet.OrderKey`（`(ms<<8)|seat`）：revision 优先，`OrderKey` 保留诊断/回退；`DICE_COOP_HPREV=0` 一键回退。
- 待决问题（评审回答）：revision 粒度（每怪 vs 整场）、乐观值回跳是否可接受、`ClientHpOp` 走哪条通道、`OrderKey` 是否最终删、`ContentVersion` 是否 bump、缺口补齐上限、重连/换遭遇复位、主机 `Snapshot()` 取 rev 与 `CmdBusy()` 的关系。
- 下一步：先评审定 §8 的 1/2/3/5 → 新开独立同步分支 `sync/hp-revision` 实现最小版本（不混诊断线）→ Core 单测 + 双开回归验证 r45 @#8 场景。

### 38.3 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31；BattleScope 竞态未修（设计稿是其协议化方向）；反制/Running-at-cleanup 仍为探针注入；`EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix`（HEAD `d879302`）。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。


## 39. 第 50 轮（2027-01-03）：HP revision 协议设计稿 v2（请求—提交—确认—快照—重放状态机）（r50，只设计不改代码）

> r50 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**。不启动 Ticket、不做正式 ResolutionGroup。

### 39.1 v2 补全（对照 GPT r49 复审）
- **EncounterEpoch**：主机分配、随遭遇递增；revision 键 `(EncounterEpoch, EnemyId, Revision)`，每怪独立；旧 epoch 迟到消息一律拒绝（不依赖节点下标/敌人 ID）。
- **Pending 层**：`Authoritative State（authHp + appliedRev）` + `Pending Local Operations`；本地显示 = `Apply(authHp, pending)`；收到他人 `HpCommit` → 更新 auth、推进 appliedRev、重放剩余 Pending、静默写回；收到自己的确认 → 移除 Pending 再重放。GPT 的 Set7+Δ3 例子走查：最终主机 7 / B 7（旧草案会得 4）。
- **OpId=(PeerId, LocalOpSeq)**：主机 `opLog` 去重并重发同一 `HpCommit`；客户端凭 OpId 移除 Pending。
- **独立请求/提交通道**：`ClientHpOp` 主机定向请求（`SendToHost`，不广播——现有 `OnRemoteControl` 会先转发后处理）；主机验证/定序/应用后广播 `HpCommit`（带主机算好的 `ResultSections[]`）；另有 `HpReject`、`HpSnapshotRequest`、`HpSnapshot`；建议新 `NetMsg` 35–39。
- **baseRev 冲突规则**：`==` 直接应用；`<` 时 Delta/Set 均可在主机权威状态上重基（`Rebased=1`，以 `HpCommit.ResultSections` 定稿）；`>`/目标消失/段越界/epoch 不匹配 → `HpReject`，客户端回滚重算。
- **快照**：`HpEpoch` + 每怪 `HpRev[]` + 每 peer `PeerWatermark[]`；**HpRev 只门控 HP**，意图/特殊状态沿用原判据；Pending 是否已包含由 `PeerWatermark` 判定。
- **主机内部缩放纳入 revision**：`HostInternalHpUpdate`（缩放/初始化/`SuppressHpEvents` 包住的写血）→ bump rev + `HpCommit{Internal}`；快照 HP 与 rev 同一一致性边界读取。
- **ContentVersion 7 → 8**；`DICE_COOP_HPREV` 为**主机决定的会话级模式**（握手下发，禁止 A 开 B 关）。
- **缺口恢复**：commitBuffer 有界 + 超时/超限 → `HpSnapshotRequest`。
- **待评审问题**（§11）：Delta 重基语义边界、死亡/胜负副作用是否只认主机权威、per-peer 可靠有序假设、NetMsg 编号/是否复用 EnemyStateAction、主机自身乐观、快照与 commit 竞争、`OrderKey` 去留、快照请求风暴。
- **测试计划**（§12）：Core 单测（Pending 状态机、OpId 去重、watermark、epoch、内部缩放 bump）+ 双开实机（r45 @#8 场景、并发 Set/Delta、回血、分段归零、死亡边界、抖动重连、回退开关）。

### 39.2 已冻结决策（按 GPT r49 复审 §四）
1. 每怪独立，键 `EncounterEpoch + EnemyId`；2. 乐观反馈 + Pending 重放，禁止直接覆盖；3. `ClientHpOp` 主机定向请求 → `HpCommit` 广播；5. `ContentVersion 8` 先要求双方一致；另：OpId、主机去重、`HpCommit` 带 `ResultSections[]`、快照 `HpRev` + `PeerWatermark`、缺口有限缓冲、内部写入纳入 revision、HpRev 只门控 HP。

### 39.3 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- BattleScope 竞态未修（本设计稿是其协议化方向）；反制/Running-at-cleanup 仍为探针注入。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；下一步：评审 v2 §11 → 通过后新开独立分支 `sync/hp-revision` 做最小实现。


## 40. 第 51 轮（2027-01-03）：HP revision 协议设计稿 v3（Delta 重基语义分类、死亡链延迟门控、水位线/重连契约、NetMsg 独立消息）（r51，只设计不改代码）

> r51 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**。不启动 Ticket、不做正式 ResolutionGroup。

### 40.1 Delta 重基：不默认接受（GPT 复审 §1）
- 事实：`DamageEvents.Postfix` 是原版 `TakeDamage` 后按段前后差算出的**已结算逐段差量**（`From`/`To` 仅诊断）；`ApplyHpDeltaBatchArray` 逐段 `before - delta` clamp，不按新状态重算跨段伤害。
- GPT 反例：基准 `[1,5]`→`[0,3]`（Delta `[−1,−2]`）；主机先有他人操作到 `[0,5]`；直接重基得 `[0,3]`，而按当前状态重算 3 点伤害应为 `[0,2]`。
- v3 §5 分类：`Set` 在 `BaseRev < hostNextRev` 可重基；`DeltaBatch` 不可重基 → `HpReject(RebaseUnsafe)`（`BaseRev == hostNextRev` 时须校验 `From` 与权威段值，不符 `HpReject(StaleBase)`）；`DamageIntent` 为未来工作（主机可重算，本期不实现）；`BaseRev > hostNextRev` → `HpReject(BadBaseRev)`。

### 40.2 死亡/胜负延迟门控（GPT 复审 §2）
- 原版链：`Character.TakeDamage` → … → `CharacterEnemy.SetHealthPoint` → `BreakEnemyCurrentHealthBar` → `CheckDeath()` → `CommandEnemyDeath` → `EnemyDieStart`（`EnemyPerish`/`DeathLogic`/`RemoveAllAbilities`/1s/Destroy）；`Character` 构造 `LogicTickEvent += CheckDeath`（周期）；插件 `CheckDeathIfDead` 也会调 `CheckDeath()`；`BattleManager.CheckWinOrLose` → `CommandBattleOver(true)` → `Win()`。
- v3 §6.5：客户端乐观 HP 可即时显示；在 `CharacterEnemy.CheckDeath()`（+`CommandEnemyDeath` 构造双保险）门控——有未终结 Pending 且 `authorityDead=false` 时直接返回；`authorityDead` 由主机 `HpCommit` 全段 0（或权威快照/`HpSnapshot`）置位后各端各执行一次本地死亡链；`CheckWinOrLose`/`CommandBattleOver(true)` 要求权威确认；不改成「只有主机 CheckDeath」；乐观归零被 `HpReject` 否决时死亡从未发生、静默写回恢复 HP。

### 40.3 水位线与重连契约（GPT 复审 §3）
- 传输保证成立（`SendToHost` reliable；LiteNet `ReliableOrdered`；Steam `k_EP2PSendReliable` channel 0）。
- 定义：`Seq` 按 (peer, enemy) 连续、只对实际发出 HP 操作 +1；`PeerWatermark` = 主机已**终结**（`HpCommit` 与 `HpReject` 都算）的最大连续 Seq；`PeerIncarnation` 防重连 OpId 冲突（旧 incarnation → `HpReject(StaleIncarnation)`）；`opLog` 淘汰后 `Seq <= watermark` 禁止重放——命中 opLog 重发结论、已淘汰回 `HpSnapshot`；`HpSnapshot` 只清该怪 Pending。

### 40.4 NetMsg 35–39 与独立 HpSnapshot（GPT 复审 §4）
- `Protocol.cs` 最后已定义 `HeadSeqSync = 34` → 35 `ClientHpOp`、36 `HpCommit`、37 `HpReject`、38 `HpSnapshotRequest`、39 `HpSnapshot`（合并前检查并行分支）。
- `HpSnapshot` 独立、不复用 `EnemyStateAction`（后者常规全量含 HP+意图+状态，扩展 `HpEpoch`/`HpRev[]`/`PeerWatermark`，**HpRev 只门控 HP**）。

### 40.5 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- v3 仍为设计稿：§11 列 8 个待评审问题；§12 测试计划含 Delta 重基分类与死亡门控用例。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；下一步：评审 v3 §11 → 通过后新开 `sync/hp-revision` 做最小实现。


## 41. 第 52 轮（2027-01-03）：HP revision 协议设计稿 v4（死亡状态机三状态拆分、CheckDeath 三层门控、WinPrefix 最终门控、表现分层）（r52，只设计不改代码）

> r52 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**。不启动 Ticket、不做正式 ResolutionGroup。

### 41.1 死亡状态机拆分（GPT 复审关键修订）
- `authorityHpDead[e]`（主机确认权威 HP 全段归零）/ `deathReleased[e]`（满足放行条件并已启动本地死亡链）/ `deathCompleted[e]`（本地死亡生命周期完成）。
- **放行条件**：`authorityHpDead && pending[e].Count == 0 && !deathReleased[e]`；有 Pending 先等终结；权威恢复 >0 撤销待死亡。反例（B 有未确认 Set 7、主机先提交全段 0）不再误放行。

### 41.2 CheckDeath 三层门控
- 反编译盘点：`EnemySkeleton.CheckDeath` 仅 `_headState==NoHead` 才调 base；`EnemyBlankLayer.CheckDeath` **直接 `new CommandEnemyDeath(this)`、不调 base**；`SummonBase` 独立；`EnemyPigKing`/`EnemyScareCrow`/`EnemySuperGoose` 覆写 `DeathLogic`。→ 只 patch 基类 `CharacterEnemy.CheckDeath` 会漏。
- 第一层：运行时反射盘点所有 `CharacterEnemy` 子类声明的 `CheckDeath` 并逐个 prefix；第二层：`CommandEnemyDeath` 构造入口最终门控；第三层：`(EncounterEpoch, EnemyId)` 幂等（多周期 `LogicTickEvent`/多 commit/重复快照只放行一次）。

### 41.3 胜利判定：WinPrefix 最终门控
- `WinPrefix`（`BattleAbort.cs` 233）为最终权威门控；`CheckWinOrLose` 只防过早反复发起 `CommandBattleOver(true)`；其他直接构造路径也须经过同一门控。
- 放行 = **A** 权威 HP/有效敌人集合条件（逃离/移除/召唤物清理等非死亡离场以主机确认的有效敌人集合为准，不机械要求 `authorityHpDead`）+ **B** 本地死亡生命周期条件（`deathCompleted`，不依赖 `Destroy`）+ 无可能改变胜负的未终结 Pending。

### 41.4 Reject 后表现分层
- 接受 HP/血条一次回跳、不做不可逆表现回滚；普通受击反馈可播、Reject 不强制撤销；HP/血条静默恢复权威值；纯视觉破段可先播、不要求反向播放；会触发游戏逻辑/移除能力/改变生命周期的破段副作用必须服从权威确认；死亡动画/死亡链/胜利结算乐观阶段不允许启动。

### 41.5 DamageIntent
- 本期不实现、**不预留半成品协议枚举值**（仅文档保留扩展说明）；`Set` 可重基、`DeltaBatch` 旧 revision 一律 `HpReject(RebaseUnsafe)`。

### 41.6 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- v4 仍为设计稿：§11 仅剩实现期验证项；§12 测试计划补死亡状态机用例；下一步：对 v4 死亡链状态机短复审 → 通过后新开 `sync/hp-revision` 最小实现。


## 42. 第 53 轮（2027-01-03）：HP revision 协议设计稿 v5（死亡终态 DeathCommitted、EnemyRosterRevision、deathCompleted 完成点、一次性放行权）（r53，只设计不改代码）

> r53 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**。不启动 Ticket、不做正式 ResolutionGroup。

### 42.1 死亡终态 `DeathCommitted`（GPT r52 §1）
- 同一 `(EncounterEpoch, EnemyId)` 内，主机正式提交全段归零即进入**不可逆死亡终态**（`HpCommit` 带 `DeathCommitted=1`）；之后任何恢复正数的 Set/内部写入 → `HpReject(TargetAlreadyDead)`，旧 `BaseRev` 的 Set 不能绕过；换 epoch 才重置。
- 主机接收顺序决定并发先后；解决「C 因全段 0 启动死亡链、B 的在途 Set 7 随后又被主机接受」的跨客户端竞态。`deathReleased`/`deathCompleted` epoch 内单调不复位。
- §6.2 更正：收到零血 Commit 只更新 `authorityHpDead` 并调用 `TryReleaseDeath`，**不直接触发死亡链**。

### 42.2 CheckDeath 三层门控细化（GPT r52 §2）
- 第一层 `CheckDeath` prefix 只判断不置位；第二层 `CommandEnemyDeath` 构造 prefix **原子置 `deathReleased=true`（一次性放行权）**；第三层 `(epoch, enemyId)` 幂等。`SummonBase` 分类列入实现期核查。

### 42.3 权威敌人集合版本 `EnemyRosterRevision`（GPT r52 §3）
- 主机维护权威有效敌人集合，变化时 `++enemyRosterRev`（带 `EncounterEpoch` 下发）；客户端只有收到更新的权威集合版本才可认为逃离/移除/召唤物清理生效，不能只靠客户端自己观察怪消失。
- `WinPrefix` 最终门控：A = `authorityHpDead` 或 `EnemyRosterRevision` 权威集合移除；B = `deathCompleted` + 无可能改变胜负的未终结 Pending；检查 `CommandBattleOver(true)` 到达 `Win()` 前的其他不可逆副作用。

### 42.4 `deathCompleted` 实际完成点（GPT r52 §4）
- 按反编译：`EnemyDieStart` 内 `EnemyPerish → DeathLogic → _dieMmfPlayer → RemoveAllAbilities` 同步完成后才 `await Delay(1000)` → Destroy；→ 在 `RemoveAllAbilities()` 之后置 `deathCompleted=true`（不等 Destroy、不单凭 `isDead=true`）；若某 `DeathLogic` override 异步化以实际完成点为准。

### 42.5 Reject 后共享逻辑副作用核查（GPT r52 §5）
- 表现分层保持；新增实现期核查：本地 `TakeDamage` 已触发的 `TriggerManager`/`CharacterLoseLife`/能力意图等共享逻辑不因 `HpReject` 自动回滚，需逐项分类，确保拒绝旧 Delta/死亡终态拒收后不留下无法修复的非 HP 状态差异。

### 42.6 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- v5 仍为设计稿：§11 为实现期验证项；§12 测试计划补死亡终态/跨客户端竞态/`EnemyRosterRevision` 用例；下一步：v5 短复审 → 通过后新开 `sync/hp-revision` 最小实现。


## 43. 第 54 轮（2027-01-03）：HP revision 协议设计稿 v6（主机本地同走终态、TryReleaseDeath 统一入口、RequiredRosterRevision 屏障、共享副作用验收门槛）（r54，只设计不改代码）

> r54 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**。不启动 Ticket、不做正式 ResolutionGroup。

### 43.1 主机本地死亡链同样遵守 `DeathCommitted`（GPT r54 §1）
- 主机本地原版 `TakeDamage → … → CheckDeath → CommandEnemyDeath` 与客户端走同一套三层门控；在主机正式提交 `HpCommit{DeathCommitted=1}` 前也被拦。
- 主机本地零血时：先提交 `deathCommitted=true`/`authorityHpDead=true`（广播 `HpCommit{DeathCommitted=1}`），再本机 `TryReleaseDeath`；第二层 `CommandEnemyDeath` 构造 prefix 取得一次性放行权后才启动本地死亡链。
- 主机死亡终态后，本机任何正数 Set/内部写入（`HostInternalHpUpdate`）**在写入入口阻止**（不调用 `SetSectionValue` 或可靠恢复权威零血），不能「先改游戏对象再只拒绝广播」。

### 43.2 所有 Pending 终结路径统一调用 `TryReleaseDeath`（GPT r54 §2）
- §6.2 Commit、§6.3 HpReject、§6.6 快照/`HpSnapshot` 水位线清理、opLog 淘汰回 `HpSnapshot` 后的清理——清理后都调用 `TryReleaseDeath(enemyId)`。
- `TryReleaseDeath` 只做安全条件重评估（`authorityHpDead && pending[e].Count==0 && !deathReleased`）；**真正 `deathReleased=true` 仍只由第二层 `CommandEnemyDeath` 构造 prefix 原子置位**。

### 43.3 `RequiredRosterRevision` 最终版本屏障（GPT r54 §3）
- 主机决定战斗结束时生成**权威胜利确认**（`WinConfirm`，带 `EncounterEpoch` + `RequiredRosterRevision`）；客户端只有收到的权威集合版本达到该要求，且本地 `deathCompleted`/Pending 条件满足，才放行 `WinPrefix`；**不能仅凭 `rosterRev >= 本地已知` 通过**。
- `CommandBattleOver(true)` 到 `BattleManager.Win()` 前的其他不可逆副作用检查保持。

### 43.4 `deathCompleted` 与共享副作用验收门槛（GPT r54 §4/§5）
- `deathCompleted` 在 `RemoveAllAbilities()` 之后置位；**若 `DeathLogic` override 异步/提前返回，以实际完成点为准**（不能仅凭 postfix 认定完成）。
- Reject 后共享逻辑副作用升级为**实现验收门槛**（§11 第 8 项 + 表）：逐项追踪动画/伤害数字、HP 血条、根操作副作用、能力/意图/死亡计数、依赖归零的副作用；`HpReject(TargetAlreadyDead)` 后若客户端已执行依赖死亡/破段的逻辑必须有权威触发规则；**发现无法恢复的共享副作用不得当偶发视觉差异接受**。

### 43.5 实现顺序（GPT r54 建议）
- **先做独立 Core 状态机测试**（全段归零 → 跨客户端在途 Set → Reject → Pending 清空 → 死亡放行 → 死亡完成 → 胜利确认），再接入 Unity/Harmony 与双开实机。

### 43.6 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- v6 仍为设计稿（可进入 `sync/hp-revision` 最小实现）；§11 为实现期验证项/验收门槛；§12 测试计划以 Core 状态机测试优先；下一步：新开独立同步分支 `sync/hp-revision` 从 Core 状态机测试做起。


## 44. 第 55 轮（2027-01-03）：HP revision 协议设计稿 v7（过期 HpReject 防回退、TerminatePending 统一封装、WinConfirm 权威胜利终态）+ `sync/hp-revision` 第一阶段 Core 状态机与第一批测试（r55，只 Core，不接 Unity/Harmony）

> r55：文档 v7 + 独立分支 `sync/hp-revision` 第一阶段（**只 Core 状态机与测试，不接 Unity/Harmony、不合并 main**）；**main 源码 0 改动**（挂点仍 173、二进制仍 r48 `498923EE…`、zip 仍 r31）。

### 44.1 v7 三条协议边界（GPT r55 复审）
- **过期 HpReject 不得覆盖较新权威状态**（§6.3）：`> appliedRev` 才用 `AuthSections` 更新并推进；`==` 只核对一致性（不一致 → `HpSnapshotRequest`）；`<` 只终结 OpId/移 Pending，不覆盖 authHp、不回退 appliedRev，然后重放 Pending。
- **`TerminatePending(opId, authorityUpdate)` 统一封装**（§6.2/§6.3/§6.6/§6.5）：删 Pending + 权威更新 + `TryReleaseDeath(enemyId)` 一体；含 §6.2 重复/旧 HpCommit 自回声确认分支；所有减 Pending 路径走它；`deathReleased=true` 仍只由第二层 `CommandEnemyDeath` prefix 原子置位。
- **`WinConfirm` 为权威胜利终态确认**（§4.7/§6.5 规则 7）：固定 `EncounterEpoch` + `RequiredRosterRevision`；终态后不许普通操作增加参与胜负判定的敌人（否则撤销旧确认重新生成）；客户端四条：匹配 epoch 的 WinConfirm、`appliedRosterRev >= RequiredRosterRevision` 且集合已完整应用、全部权威死亡敌人 `deathCompleted`、无可能改变胜负的 Pending。
- `deathCompleted` 的 `RemoveAllAbilities` postfix 不得无条件置位；清理 v6 三处重复（§4.4/§11/§12）；补 `## 5.` 标题；主机 HP 写入源全部经过入口；验收分 Core 层/游戏集成层。

### 44.2 `sync/hp-revision` 第一阶段：Core 状态机
- 新文件 `src/Diceomancer.Coop.Core/HpRevisionStateMachine.cs`（纯逻辑、无 Unity 依赖）：`HpRevisionHost`（hostNextRev/authHp/DeathCommitted/EnemyRosterRevision/WinConfirm；`HandleClientOp`；`HostLocalSet`/`HostInternalHpUpdate` 入口阻止；`IssueWinConfirm`）与 `HpRevisionEndpoint`（两层状态 + Pending 重放、`ReceiveCommit`、`ReceiveReject` 三分支、`ReceiveSnapshot`、`TerminatePending`、`TryReleaseDeath`、`TryEnterCommandEnemyDeath`、`CompleteDeath`、`CanReleaseWin`）。
- `tests/Program.cs` 新增 6 组 73 条断言 → **214 passed, 0 failed**（原 141 + 73）：① 全段归零→在途 Set7→TargetAlreadyDead→Pending 清空→死亡放行；② 主机自身 TakeDamage→DeathCommitted→本地放行（+写入源入口阻止）；③ Commit/Reject/快照水位线清理都重评估死亡（+重复旧 Commit 自回声）；④ deathReleased/deathCompleted epoch 内一次；⑤ WinConfirm RequiredRosterRevision 屏障 + 胜利终态；⑥ 较新 Commit 与较旧 Reject 交错不回退。
- 分支提交 **`f78c2db112164720aa3de4097549fd4fcea860b5`**，已推 `origin/sync/hp-revision`，**未合并 main**。

### 44.3 未改 / 限制
- main 源码 0 改动、挂点仍 173、二进制仍 r48 `498923EE…`（940,544 B）、zip 仍 r31、main 仍 141 tests passed（分支 214）；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）未动。
- 第一阶段严格只做 Core 状态机与测试：不接 Unity/Harmony、不改同步行为、不合并 main；`sync/hp-revision` 只有 Core 新文件 + `tests/Program.cs` 新测试。
- 仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup。

