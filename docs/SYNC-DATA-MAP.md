# 联机同步数据板块与调用层映射（v0，2026-12-15）

> 目的：先把“**哪些数据在哪些层被写入、目前走哪条同步路、应该由谁拥有、用什么一致性策略**”
> 摆到一张表里，再谈底座重构。v0 是**盘点骨架 + 已知事实**；标 `待逐调用核对` 的格子在
> 实施前必须回到源码/IL 补证。配套：`ARCHITECTURE-OPTIMIZATION-PLAN.md`。

## 0. 5 个层次（先定边界，防止同一条数据在多层各改一遍）

| 层 | 职责 | 代表代码 | 不该做的事 |
|---|---|---|---|
| L0 传输/会话 | 建立会话、链路状态、发送成败、重连/握手、epoch/incarnation | `ITransport`、`SteamTransport`、`LiteNetTransport`、`CoopSession`、`CoopRuntime` | 不决定游戏状态语义 |
| L1 定序/事件 | 全局 Seq、每来源 ordinal、gap 缓存/范围补发、权威历史 | `ActionLog`、SubmitAction/SubmitForeignAction、HeadSeq（缺） | 不写 UI、不做值型 LWW |
| L2 状态/快照 | 逐字段 owner、版本/合并策略、快照、epoch Resync | `GameAdapterBridge`(Codec/Kind)、`Sync.Send`、`ControlOrder`、各状态模块 | 不各自造补发计时器；不把事件混成 LWW |
| L3 游戏适配 | 把游戏回调转成 L1/L2 的声明式入口；执行确定性重放 | `CoopHooks`、`CommandSync/Mirror`、`EnemySync`、`TurnGate`、`CastSync` 等 | 不绕过统一入口私发网络包 |
| L4 表现/UI | 只读状态/事件并展示 | `LobbyUI`、`LinkStatusHud`、`TeammatePanel` 等 | 不写权威状态、不发补发请求 |

## 1. 数据板块总览（v0）

状态：**H**=host 权威；**O**=owner/各端自己的；**U**=并集；**D**=派生/表现；**?**=待逐字段核对。
通道：`L1`=ActionLog 定序事件；`C`=NetMsg.Control（LWW/事件混用）；`T`=传输/会话；`R`=重放/局部适配。

| # | 板块（数据/事件） | 主要写点 / 调用层 | 当前同步路 | 一致性语义（现状） | 目标语义（建议） | 已知风险 / 证据 |
|---|---|---|---|---|---|---|
| 1 | 房间/会话、host_id、座位、链路、房间设置 | `SteamTransport`/`LiteNetTransport`/`CoopSession`/`RunSync`/`LobbyUI` | T + RunStart Step6 + Control Op=Rule | host 固定；链路状态机；座位/设置在 L3 另发 | L0 会话核 + L2 房间状态（epoch/incarnation） | host_id/四态链路已加，HeadSeq/统一 epoch 缺；0.4.6.35 又加 Rule/Request 控制消息 |
| 2 | Run seed、职业确认、开局握手、Continue/新局 | `RunSync`、`HomeGate`、`CareerPicker`、`LobbyFlow` | C（RunStart 21/Step） | 事件顺序靠 Step；房主权威 | L1 有序事件 + 明确 start epoch | 等待/重发多点各自维护；`_divergedRecoveries` 等旧状态清零见复查 |
| 3 | 地图生成、布局、随机磁带、节点、节点完成 | `MapSync`、`MapTapeFlow`、`RandomTape`、`MapRng`、`NodeDoneSync`、`PresenceSync` | C（MapLayout 20、MapTape 33、NodeDone 32 等）+ R | MapTape/NodeDone 现在是“值型 LWW”；NodeDone 本应 U；MapTape 仅 host 源 | 地图/布局 H 快照；NodeDone=U（仅共享战斗节点）；磁带 H→O 范围补发 | `NodeDone` 被 LWW 挡的审计已经明确；`Snapshot`/磁带尾缺口在本仓笔记里反复出现 |
| 4 | 敌人总血/分段血/上限/状态/意图/难度缩放 | `EnemySync`、`EnemyHpSetSync`、`EnemyHpDelta`、`IntentionSync`、`CastResultSync`、`SharedWorldSample` | C（EnemyState 23、EnemyHpSet 39、EnemyHpDelta 40、EnemyScale 37/38、CastResult 36）+ R 重放 | 各端可改；房主最终权威/客机结算上报；值型 LWW + 多套序键 | H 权威绝对快照/增量（seq/epoch）；意图结构/数值分键；结算上报幂等去重 | 校验和口径、意图条数、段序键、CastResult 覆盖/采纳问题；对应 0.4.6.35 原计划待办 |
| 5 | 玩家可见私有状态：HP/上限/金币/能量/牌数/牌库/弃牌/遗物名/层数/状态 | `PlayerStateSync`、`PresenceSync`、`DeathSync`、`ReviveSync`、`Teammate*` | C（24 PlayerState 等） | O（各端自报）；墙钟 LWW | O 带 owner 版本（单调 seq/世代）；不在 host 快照里覆盖；重连由 owner 重推 | `Visibility` 不是 ownership；队友面板是观察窗，不是权威数据 |
| 6 | 回合/准备/结束闸门、结算推进 | `TurnGate`、`TurnReadyUi`、`CommandMirror`（EndTurn）、`MapFlowWatch` | L1（TurnEnd 25、TurnReady 35、CommandMirror 18 等）+ C | 各端各打各的 `EndBattlePhase`；host 汇总 ready；有 Force/超时兜底 | 统一 L1 事件（Ready/EndTurn/Release）+ host 的确定性释放令牌 | 重复释放/漏释放、房主本地宿主推进、旧 pending 处理；大量特判 |
| 7 | 出牌、命令回放、重放效果/动画、CastResult | `CommandSync`、`CommandMirror`、`RequestCast`、`CastSync`、`CastReplay`、`CastResultSync`、`AnimationGuard` | L1（1/17/18/34/36…）+ R + C | 房主定序命令；各端重放；很多抑制器避免私/状态被重复改 | L1 纯事件 + 明确 replay sandbox（只允许哪些副作用）；R 只表现不写权威 | 大量 suppressor（`ReplayStateSuppress`/`ReplayRelicSuppress`/`ReplaySandbox`）；新增规则容易漏 |
| 8 | 规则/进阶/难度/房间规则值 | `RuleSync`/RuleValues 31、`AscensionSync`/AscensionValue 41、`EnemySync` 难度、`RunSync` | C（31/41）+ R | 多写者、全量集覆盖；部分值型 LWW | 每规则 H 串行合成（客机 delta→host seq/ack→全量广播）或每规则版本；Ascension 同理；不拿整集互盖 | 全量集 LWW 会吞并发改动（review 明确）；Deadlock 又新增一类规则消息，说明需要统一规则提交 API |
| 9 | 死亡/复活/战斗中止/GameOver | `DeathSync`、`ReviveSync`、`BattleAbort`、`MapChangeRevive` | L1（Revive 27 等）+ C + host 闸门 | host 依据 roster/汇总；owner 执行本地;各种 sync 保底 | L1 事件 + host 权威生命期状态；明确的“谁宣布 GameOver” | 名单缺失/存活心跳/倒下判定等历史坑；重启/房主离开行为 |
| 10 | 商店/篝火/故事/奖励/遗物与道具获得、使用 | `StoreSeed`/`StoreGuard`、`RestHooks`、`StoryClicker`、`LootClicker`、`CommandMirror`、`SyncPolicy`、`RandomTape` | R + L1 部分命令 + 私有状态 C | 大部分各端各自决定；随机流需对齐；遗物/牌组私有 | 共享世界结果 H 定序/owner 事件；随机用确定性派生或 host 快照；不要把这些全塞进 L1 命令 | 需要逐个核对哪些命令被 `SyncPolicy` 禁止/镜像；共享奖励和私有奖励边界未完全成表 |
| 11 | 特殊房规：死锁改骰 / 待做共享充能 | `DiceBudget`（0.4.6.35）、`RoomSettings`、未来的 `OneDiceCharges` | C（29 DiceBudget，Request/Grant/Deny/Refund/Rule） | host 权威许可；L3 自己发控制消息 | **先底座后特性**：把它改成统一 rule/permit API 的 L3 适配器；共享充能暂停 | 0.4.6.35 已实测到钩子安装成功；未实际进 Boss/双人验证；Control 通道因此又多了一套事件 |
| 12 | 校验、分叉检测、Resync、强制重发 | `SharedWorldSample`、`DesyncDetector`、`CoopResync`、`StatePusher`各模块 | C（28 SharedCheck 旧式已退役）、`ForceAll`、`ForceGeneration` | 各端自推快照 + 各模块 lastSent 缓存 | H 权威 epoch Resync（先补到 anchor，再 H-owned 快照；O 由 owner 重推）；统一 generation/恢复事件 | 0.4.6.34 的 ForceGeneration 只覆盖部分模块；EnemySync 自己 Invalidate；现在新增模块又要记一套 |
| 13 | 断线/重连、pending 重发、gap、HeadSeq、心跳 | `SteamTransport`/`LiteNetTransport`、`ActionLog`、`CoopRuntime`、`CoopSession.ResendPendingNow` | T + L1 | LinkRestored 时客机重发 `PendingOrder` + 会话 pending；ActionGap 单格补发；缺 HeadSeq | L0 握手（appliedSeq/headSeq/epoch/incarnation）→ L1 范围补发；空闲尾缺口由 HeadSeqSync 发现；统一入站过滤 | `HeadSeqSync`/incarnation/ResyncEpoch 缺；第二次 ConnectFail 语义待真机；`SendGuaranteed` 的 Tries==8 不会停（review 已指出） |

> v0 备注：表里的“当前通道”是代码/文档盘点，**不是**每个 ActionKind 的全部调用点清单。
> 实施阶段 0 要把每个 ActionKind 的**生产者、消费者、写入的游戏对象、是否入快照/校验和**补成机器可读的
> `docs/sync-registry.csv`（或代码内注册表），并删掉“默认走值型 LWW”的隐性规则。

## 2. “同步数据更优解”按数据类型，而不是一个万能方案

| 数据类型 | 不推荐 | 更合适 | 原因 |
|---|---|---|---|
| 房主世界状态（敌人 HP/上限/意图、地图、遭遇） | 任意端墙钟 LWW；每 2 秒全覆盖“猜”收敛 | host 权威 **epoch + seq + 绝对值快照/增量**；丢失后范围补发/重同步 | 绝对值幂等；host 单一事实源；不让旧值盖新值 |
| 各端私有状态（牌库、手牌、金币、遗物层数、个人面板） | 房主快照覆盖；让别的端写；全量 LWW 混写 | **owner 单调版本/世代** 的状态；只有 owner 写；重连 owner 重推；其他端只读/观察 | 房主本来不知道私牌；硬覆盖必丢数据 |
| 确定性事件（出牌、结束回合、命令） | 每个模块私有补发/私有序号 | **唯一有序事件流**（全局 Seq + source/incarnation + ordinal）；host 分配；客户端严格按 Seq | 事件语义是“顺序发生”，不是“最新覆盖” |
| 并发多写状态（规则值、进阶等） | 全量集互相覆盖/LWW | H 串行化（客机 delta→host seq/ack→广播）**或** 每 key 的版本/逻辑时钟 + 逐 key 合并；不能混用两套 | 防并发丢更新；可重放/可重同步 |
| 单调集合（共享战斗 NodeDone） | LWW 单键 | 显式 **Union** 合并，只并共享战斗节点，绕过值型 LWW | 并集是幂等、可交换；不需要“谁最新” |
| 请求/许可/副作用（死锁改骰、共享充能等） | 另开 Control kind + 私有 request/grant | 统一 **permit / command** API 的 L3 适配器：request id、host 权威、拒绝/退款是事件 | 以后加功能不重造序列化和重连补偿 |
| 纯表现（动画、飘字、相机、音效） | 进权威日志、进快照 | **派生/本地**；不占 Seq、不进快照、不进校验和 | 不影响一致性，避免拖慢权威通道 |
| 静态内容/版本（卡表、遗物表、ContentVersion） | 每局同步数据本身 | 握手时版本/hash 校验；不一致拒绝加入 | 一次校验，不重复搬运 |
| 高频可读数值（血条/能量显示中间态） | 每个中间值都当权威事件 | 绝对方值 + 限流（仅显示用）；权威变更走 host/owner 状态 | 防状态风暴，又保留最终一致 |

**推荐路线**：不是把现有代码全部换成“完美 CRDT/状态同步框架”，而是在现有游戏适配之上抽出
**Sync Kernel + 声明式 ownership/channel 注册表**（最小侵入、可逐步迁移）：把通用的 epoch/seq/补发/重同步/
所有权/入站过滤一次做对，游戏层侧重放/钩子只保留“声明自己是什么数据 + 执行效果”。全量状态镜像/CRDT
不现实（游戏私有副作用太多、成本/风险高）。

## 3. 盘点工作要实现的最小登记字段（后续放进代码）

```text
id / kind / C# 类型
板块 / 语义（Event|State|Union|Request|Permit|Derived）
owner（Host|Owner(seat)|EachSeat|Derived）
写入层 / 关键游戏 API / 生产者文件
当前通道 / 键 / 冲突策略
是否进入 host 快照 / 是否进入校验和
重连后如何补偿（重发/重推/由 host 快照覆盖/不补偿）
已知风险 / 测试用例
```

完成标准：新增一个功能时，只需在注册表声明并实现自己的 game adapter；**不允许**再新增未登记的
Control kind、私有补发定时器、私有 `ForceAll` 缓存。

## 4. 给 Gemini 的审查问题（随本表提交）

1. 这张板块表有没有漏项/错分（尤其 7/10/11）？还有哪些数据今天在 Control 里却应当是 L1 事件、
   或反过来？
2. 更优解里“H 权威状态 + O 版本状态 + U 集合并集 + 单一定序事件流”是否足够覆盖这个游戏，
   还有没有必须单独处理的类别（例如随机流、倒计时/热状态、UI 派生）？
3. 迁移顺序：先迁哪一块最能降低双机波动风险、又不推翻现有游戏层？规则/NodeDone/意图三块
   谁先最适合作为所有权模型的第一块样板？
4. v0 表中列为 `待逐调用核对` 的项，哪些必须由本地先补源码证据，不能直接让 Gemini 设计？
5. 0.4.6.35 死锁适配在这个 map 中属于 #11/#12，是否应该先冻结为临时适配，不迁进新内核的 v0？

---

## 5. v1 修订（2026-12-15，Phase 0 源码证据回来 / Gemini 审查后）

完整证据见 `ARCH-PHASE0-EVIDENCE.md`；Gemini 原文见 `ARCHITECTURE-REVIEW-20261215-GEMINI.md`。
v0 表格保留作历史；以下为**替换/补充**项：

### 5.1 板块补漏（必须新增的登记）

| # | 板块 | 当前事实（源码证据） | 目标语义 |
|---|---|---|---|
| 0.5 | **全局 lifecycle / epoch 重置** | `CoopHooks.cs:62-63`：`RoomExit`、`QuickSLCoop` 各自订阅 runtime；QuickSL/退房会换存档或结束会话，但当前没有统一 epoch 重置 | 所有会话终结/快速 SL/新局/房主退房都发一个明确的 **EpochChanged/Reset** 事件；旧 epoch 的 Control/Action 包在入站统一丢弃；模块只响应此事件，不各自清缓存 |
| 3.5 | **确定性随机上下文**（RunSeed / ActionScopedRandom / MapTape / StoreSeed） | `MapTapeFlow.cs` 的磁带握手；`MapRng.cs:8-20`（节点类型读全局随机）；`RandomTape.cs:7-29`（多种随机源）；`StoreSeed.cs` 独立商店窗口/随机源接管；`MapTapeFlow.Reset` 会重置 RandomTape | 明确每个随机流由谁生成、谁只读消费、在哪个生命周期窗口有效；MapTape 走 host 的只增/可重放区间模型，StoreSeed 等窗口单独登记，不只当表现数据 |

### 5.2 对 v0 现有行的修正

- **#4 敌人血量（修正：当前不是房主唯一权威，而是三路并存）**
  - 主路径现在是“写入点事件”：`EnemyHpSetSync.cs:14-22` 挂在 `RNumber.SetNumberRegular` →
    `EnemySync.OnNumberWritten` → `Sync.Send(EnemyHpSetAction)`；伤害窗口改发 `EnemyHpDeltaAction`。
  - `EnemySync.NextHpOrderKey()`（约 `EnemySync.cs:1815-1822`）用 `CommandSync.NowMs()` 的墙钟毫秒
    生成 `(ms<<8)|seat` 作为 OrderKey，只应用更大者 → **仍是跨机墙钟顺序**，跨环境要修。
  - 房主 `EnemySync.Tick` 仍每 0.25s 推全量快照（`EnemySync.cs:1124-1134, 1197+`），与写入点事件并存。
  - `CastResultSync.cs:23-30` 明说旧 `CastResult` 仅兼容/三转发，只在房主采纳（L114-115 + 去重）。
  - 远端重放默认只重绘：`CastSync.cs:57-126` `_tier=DisplayOnly`（`Enabled` 只有 Full 才结算）；
    因此“重放导致双写”不是当前主路径。**真正要解决的是：EnemyHpSet/EnemyHpDelta 的墙钟 OrderKey、
    房主 0.25s 快照、遗留 CastResult 三路重叠。**
  - 阶段 2 前必须选：A) 谁改谁发的**逻辑序事件**（废弃墙钟、删旧路径/周期快照）；B) 收口成房主
    血量权威（客机只请求/上报，房主定序广播）。不能继续三路并行。
- **#7 与 #4 的边界（修正）**：正常模式下 `CastSync` DisplayOnly，卡牌重放不结算、不写敌人血量；
  `CommandSync/CommandMirror` 仍负责镜像玩家决定；重放所需的抑制（`ReplayRelicSuppress`/
  `ReplayStateSuppress`/`ReplaySandbox`/`ReplayInteraction`/`AnimationGuard`）是 L3 的
  **Replay Sandbox**，需显式定义允许的副作用，不应把“重放”当结果同步通道。
- **#3 地图/磁带（修正）**：`MapTape` 是**单次地图生成**的全量随机取值录音（`MapTapeFlow.cs:8-24,
  214-238`），当前经 `Sync.Send`/Control kind 33（IsValueKind=LWW），并保留 `LastTape` 可在
  Step=13 重发（`MapTapeFlow.cs:370-372`）；`Reset` 会 `RandomTape.Reset()`（L95-112）。
  **它不是跨节点持续追加的磁带**——Gemini 的“Append-Only Tape”应作为目标改造，不能说现有已是。
  目标：host-only、按 generation 索引的只增/可重放 tape；MapTape 不靠整份 LWW。
- **#8 规则/进阶（修正/加强）**：`RuleValues` (31) 与 `AscensionValue` (41) 是多写者；
  Gemini 裁决：不得整集 LWW 互盖；应改成每 key/每规则的 **H 串行 delta → host seq → ack → 全量广播**
  （或等价的逐 key 版本合并）；`RuleSync.Capture` 是全量规则集，不是单条增量，这点已记在
  `REVIEW-GEMINI` 第六轮 #2。
- **#8/#11 拆分**：
  - 死锁改骰的**全队共用/各人一份**是房间规则配置（属于 #8 的 H 房间规则状态）；
  - 黑鱼战里的扣除/批准/拒绝/退款是 **运行时 Permit**（带 requestId 的事务），属于 #11。
  二者未来可逻辑相关，但不能混成同一条 Op=Rule 报文。
- **#6/#9 回合/死亡（补充）**：`TurnGate.cs:20-29` 的 Ready 是可取消的 owner 事件，所有活着的同场
  座位都 Ready 后各端才各自结算；`DeathSync.cs:9-22` **不复制死亡报文**（由 `PlayerStateSync`
  血量=0 体现）；`BattleAbort`/`MapFlowWatch` 负责失败清理与节点解锁；`ReviveSync` 是事件驱动。
  → 迁移时需拆成 owner 事件（Ready/Revive）+ host 释放事件 + NodeDone(U)，不该继续一个模块一个 Force/兜底。
- **#12 校验（修正）**：`GameStateSampler.cs:1360-1408` 的 hash **只含** `seq + SharedWorldSample.SafeFingerprint()`；
  私有 HP/金币/牌数/楼层只写 `Checkpoint.Note`，不入 hash（Gemini 的“私有数据是否误入”答：没有）。
  `SharedWorldSample` = 敌人 `SnapshotForCheck` + `雾=""` + 地图去重节点数；
  `EnemySync.SnapshotForCheck`（`EnemySync.cs:588-621`）是 `编号:总血/上限/意图条数`，**不含**
  分段血/意图数值/意图签名/状态层数。→ 目前意图条数入 hash（条件意图可能误报），分段血不在 hash
  （可漏报）。0.4.6.35 原计划“先去掉意图条数，StateSig 暂不入 hash”与此一致。

- **#13 传输/定序补充**：`CoopRuntime.DrainIncomingActions/CompareIncoming`
  （约 `CoopRuntime.cs:387-431`）按发送方 `LocalTimeMs` 对同帧入站动作排序，host 的定序也会被
  发送方墙钟左右；阶段 1 应改成 host **接收顺序**（或统一逻辑时钟），不能再用发送方墙钟 tie-break。

### 5.3 语义类别升级（Gemini 裁决，必须进注册表）

除 H/O/U/有序事件外，再加三类一等语义：

1. **Permit / Request**：带 `requestId` 的一次性裁决事务，Grant/Deny/Refund；
   例：DiceBudget、RequestCast、TurnGate ready。
2. **On-Demand RPC**：按需点对点查询，不进全局快照；例：`TeammateResource`/`TeammateDetail`
   走 `SendGuaranteed` 一问一答（需要先修复 SendGuaranteed 有界失败）。
3. **Append-Only Tape**：只增、按 generation/区间索引、可重放的随机磁带（目标，不是现状）。

### 5.4 已确定的迁移顺序（先简单后复杂）

1. **第一批样板**：`NodeDone (U)` + `RuleValues/Ascension (H 串行)`。
   - NodeDone 是最纯的幂等并集：先在入站绕过 ControlOrder/LWW，再验证 epoch Resync 并集；
   - RuleValues/Ascension 写点集中，可验证并发多写不丢更新。
2. **严禁先动** `IntentionSync` 或 `EnemySync`：耦合伤害结算、`EnemyHpSet/Delta`、CastResult、
   `IntentionSafe` 的 NRE 护栏；等底座与简单样板稳定后再迁。
3. 0.4.6.35 `DiceBudget`：**先冻结**（保留现状、不回退、不扩写）；阶段 1–2 底座 + Permit API
   双机通过后，再迁入统一 Permit API，随后才做共享至尊骰充能层数。
4. 阶段 1（L0/L1 minimal）不动 L2/L3：
   - 全包 Envelope（SessionId/Epoch/Incarnation/Sender）+ 统一 InboundFilter；
   - `ActionLog`：per-source ordinal gap 不推进/不提交跳号，NACK 重发缺失区间；
     `MinRetainedSeq`/`TryGetRange`/`ResetEpoch`、incarnation 幂等；
   - `CoopSession.SendGuaranteed`：Tries=8 停止、`Done(false)`、LinkDead 停止；
   - `CoopRuntime`：最小 ReconnectHello/Welcome + HeadSeq/RangeRequest（MemoryTransport 先测）。
5. 阶段 1 先过 4 条仿真断言（tail 丢包、幽灵 epoch 包、重连 ordinal 幂等、Guaranteed 有界退出）。

### 5.5 仍未定的决策（进入写代码前需要定）

- **敌人血量权威选 A（事件逻辑序）还是 B（房主权威）**；对应旧路径删除顺序。
- **HeadSeqSync 的 500ms 心跳**与既有“不做定时猜测”硬规矩的边界：
  建议只允许传输/会话活性心跳与重试（现有 `SendGuaranteed` 本来已有 0.25s/退避重试），
  游戏语义不靠超时放行；但要用户/Gemini 认可这一例外并写进架构不变量。
- **ContentVersion**：本次全包 Envelope/范围补发/Resync 改动整体升 7，拒绝 6/7 混连；
  L3 模块后续迁移不逐模块再升。回滚以基线 tag/分支回模块适配器，不保留 v6/v7 运行时双协议。
