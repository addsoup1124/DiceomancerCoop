# 杀戮尖塔 2 联机实现解剖 · 与骰子浪游者联机方案

> 2026-10-21 19:0x 整理。资料全部来自本机安装的 `Slay the Spire 2`（Godot + .NET 9），
> 不是凭印象：`data_sts2_windows_x86_64\sts2.dll`（9.7 MB，带 PDB 命名的方法/字段）+
> `sts2.xml`（5.6 MB **官方 XML 文档**，含方法级 summary）。下面引用的"原话"都是 XML 里的
> `<summary>` 原文，逐条可核对。
>
> 复现工具（都在 `diceomancer-coop\tools\`）：`sts2types.py`（列类型）、`sts2doc.py`（读 XML 文档）、
> `sts2enum3.py`（导枚举字面量）、`sts2fields.py`（列字段）。原始文档摘录：`docs\_sts2_docs.txt`（471 KB）。

---

## 1. STS2 的联机骨架（按职责列类型）

| 层 | 类型 | 职责 |
|---|---|---|
| 连接 | `Connection.ENetClientConnectionInitializer` / `SteamClientConnectionInitializer` / `HandshakeManager` / `JoinFlow` / `NetGameType` | 建连、握手、加入流程；ENet（UDP）与 Steam 两种传输 |
| 会话 | `RunSessionState`(5) / `NetError`(26) / `ConnectionFailureReason`(8) / `ConnectionFailureExtraInfo` | 会话状态机与**错误分类学**（26 种错误各有语义） |
| 动作 | `ActionQueueSynchronizer` / `ActionQueueSet` / `ActionSynchronizerCombatState`(5) / `GameActionType`(5) | 严格全序的动作队列 |
| 选择 | `PlayerChoiceSynchronizer` / `PlayerChoiceContext`(5 个实现) / `PlayerChoiceOptions` / `NetPlayerChoiceResult` | 动作执行中途的"选牌/选目标" |
| 战斗状态 | `CombatStateSynchronizer` / `NetFullCombatState` / `NetCombatCard` / `NetDeckCard` / `NetPlayerChoiceResult` | **开战前**一次性对齐 |
| 校验 | `ChecksumTracker` / `NetChecksumData` / `ChecksumDataMessage` / `StateDivergenceMessage` / `StateDivergenceException` | 逐步校验和 + 分歧上报 |
| 场景同步器 | `MapSelectionSynchronizer`+`MapVote` / `EventSynchronizer` / `RestSiteSynchronizer` / `TreasureRoomRelicSynchronizer` / `RewardSynchronizer` / `RewardsSetSynchronizer` / `CrystalSphereRewardsMessage` | 每个房间一套专属同步策略 |
| 表现/输入 | `PeerInputSynchronizer`(34 方法) / `HoveredModelTracker` / `ScreenStateTracker` / `NetScreenType`(15) / `FlavorSynchronizer` / `ReactionSynchronizer` / `NetMapDrawingEvent` | 光标、悬停、地图划线、ping、表情、观战界面 |
| 缩放 | `MultiplayerScalingModel` / `CardMultiplayerConstraint` / `GetScaledAmountForMultiplayerDelegate` | 人数缩放 |

---

## 2. 六个核心机制（原文引述 + 解读）

### 2.1 动作全序 = **请求-确认**，不是"各算各的"

> `RequestEnqueue`："If you are the host, the GameAction is directly enqueued, and a message is
> sent to notify clients about the action. **If you are the client, the GameAction is not enqueued.**
> Instead, a message is sent to the host to request that the action be enqueued.
> The host sends back a confirmation, preserving ordering of the action queues."

关键点：**客户端根本不执行动作**，它只是"提出请求"；房主统一入队、发确认包，确认包把顺序钉死。

### 2.2 动作 ID **不传输**，靠"消息顺序"各端自己推

> `GetAndIncrementActionId`："Action IDs are not synchronized across the network; since all action
> messages (enqueue/resume) are received **in the same order that they are sent**, we can trust that
> all peers will generate the same action IDs."

这一条是整个方案的省钱处：网络上传的只有"动作内容 + 它属于谁"，**序号是各端按收到顺序各自 +1 得来的**。
只要消息顺序一致（可靠有序通道），序号必然一致。

### 2.3 执行选择：每玩家一条队列，取**最小 ID** 的那条

> `GetReadyAction`："If any player's queue is awaiting a player choice, then that queue is skipped.
> Otherwise, we return the action with the **minimum ID** (the first queued by the host) at the top of
> any player's queue."

> `ActionQueueSet`（类注释）："Contains one action queue per player. We use multiple action queues to
> resolve the following scenario: One player queues up three or more card plays, the second of which
> requires player choice. Their queue blocks on the player choice. The third action awaits completion
> of the player choice. Other players may freely queue card plays to their queues and have them executed."

这就是"严格按时间，但不互相卡死"的实现：**多条队列 + 全局取最小 ID + 被选择的队列跳过**。

### 2.4 战斗阶段闸门

`ActionSynchronizerCombatState`：`NotInCombat(0) / PreCombatSetup(1) / PlayPhase(2) / EndTurnPhaseOne(3) / NotPlayPhase(4)`

> `SetCombatState`："Certain actions, like card plays or potion usages, should always occur after the
> hooks that execute at the start of the player turn. However, the player is able to queue these
> actions **before their turn actually starts**. The synchronizer holds onto those actions until the
> start of the player turn, and then it sends all of them out."

对应字段 `_requestedActionsWaitingForPlayerTurn`：敌回合/抽牌阶段入的牌先存着，玩家回合开始才发出去。

### 2.5 开战前一次性对齐（这就是"进战斗同步"）

> `CombatStateSynchronizer`："Responsible for synchronizing all players' combat states before combat begins."
> `StartSync`："This should be called early **before beginning animations for entering a combat room**.
> Then, WaitForSync should be called just before entering the combat room. **Between this and WaitForSync,
> no player or RNG state should be modified.**"

`NetFullCombatState` 字段（实测）：

```
Creatures          所有生物（敌人/玩家角色）
Players            所有玩家的战斗相关状态（手牌/牌库/遗物/HP/能量…）
Rng                RNG 状态
nextChoiceIds      下一个"选择 ID"
nextRewardIds      下一个"奖励 ID"
lastExecutedHookId 最后执行的 hook ID
lastExecutedActionId 最后执行的动作 ID
```

注意最后三个：**计数器本身也要对齐**。这与 2.2 是一套：ID 不同步，但"起点"必须同步。

### 2.6 校验：每个动作后算，粒度到动作

> `ChecksumTracker`（类）："Calculates checksums, sends them to peers, and validates received checksums
> to ensure there are no state divergences during deterministic execution (currently: during combat,
> after events, and after rest sites)."
> `GenerateChecksum`："This should be called the exact same amount of times for every peer,
> otherwise false positive mismatches will be generated."
> `StateDivergenceMessage`："First this is sent from host to client, then it is sent from client to host."

分歧处理：不自动恢复，双方互发完整状态、各自记录、停下（`NetError.StateDivergence` = "Our state, as a
client, diverged from the host's during combat"）。

---

## 3. "非确定性"是怎么被隔离到最小范围的（最有参考价值的一节）

| 场景 | 策略 | 原文要点 |
|---|---|---|
| 地图选点 | **投票**，多数票决定 | `MapVote`："players' vote for the map coordinate to move to next… move on to the one that the majority have voted for"；`mapGenerationCount` 用来作废旧地图的票 |
| 共享事件 | **投票**；平票由**房主** roll | `_multiplayerOptionSelectionRng`："This is only rolled on the host. **Do not depend on the RNG being deterministic across peers.**" |
| 个人事件 | 各自选，选完广播 | `ChooseLocalOption`：shared 事件=投票，非 shared=立即执行并广播 |
| 篝火 | **各自选，不投票**；退房前等**所有人**完成 | `AfterAllRestSitesCompleted`："Waits for all players' rest sites to be completed. This must be awaited **before the room-exit checksum**" |
| 宝箱遗物 | **投票**；多人投同一件 → **猜拳** | `TreasureRoomRelicSynchronizer`："If only one player votes for a relic, that player gets it. If multiple, they play rock-paper-scissors." |
| 商人 | 非确定性 → 临时桥接同步 | `RewardSynchronizer`："Temporary synchronizer… Currently **only used at the merchant**" |
| 事件选项的异步处理 | 退房前 `AwaitPendingOptionTasks` | "peer whose local event finished quickly can exit the room while a remote player's slow handler is still running, **causing the checksum to capture incomplete state**" |
| 掉线 | 每个等待型同步器都要"补完成" | `RestSiteSynchronizer.OnPeerDisconnected`："…they will never send us a skip or final option-chosen message, so we complete their rest site here. Otherwise a room exit that is waiting on **would hang forever**." |

---

## 4. STS2 方案的优点 / 代价

**优点**

1. **顺序不需要发明**：请求-确认天然产生全序，且"确认包顺序"就是全局时间轴。
2. **带宽省**：不传 ID、不传结果、只传"动作内容"，结果由各端确定性重算。
3. **状态对齐点少**：只在开战前/换房时对齐一次，其余靠确定性。
4. **故障可定位**：校验和粒度到单个动作，分歧能指到"第几步"。
5. **非确定性被围栏**：每个场景一个同步器，投票/猜拳/房主 roll 都只影响那一小块。
6. **表现层解耦**：光标/表情/划线不参与校验，坏了也不影响逻辑。

**代价**

1. **客户端动作要过房主一趟**：手感 = RTT。这是他们接受"局域网/近区"的代价。
2. **必须全确定**：任何本地随机、任何字典遍历顺序、任何浮点累加都会分叉。
3. **隐性契约多**：校验和调用次数必须一致；消息顺序必须一致；否则误报/错位。
4. **掉线处理繁琐**：每个"等人"的点都要写补完成，否则永久挂住（他们代码里明写过这句）。
5. **多人才有的交互**（猜拳、投票、平票 roll）需要专门设计。
6. **强侵入性**：他们能改自己的 `GameAction` 队列；我们只能挂 Harmony。

---

## 5. 骰子浪游者与 STS2 的结构性差异（决定哪些能抄）

| 维度 | STS2 | 骰子浪游者 |
|---|---|---|
| 引擎/运行时 | Godot 4 + .NET 9（CoreCLR） | Unity 2022.3 + **Mono** |
| 逻辑入口 | 自己的 `GameAction` 队列，可改造 | 游戏的 `PlayerCommandHandler.AddCommand/ExecuteNewCommand`，只能挂 Harmony |
| 随机源 | 自己的 RNG，可整体同步 | `UnityEngine.Random` + `Utilities.ShufflingExtension.rng` + 各处 `System.Random` |
| 私有资源 | 手牌/牌库/遗物/HP/能量 | 同左，**外加"骰子池"**（这是他们结构里没有的一层） |
| 共享资源 | 地图/事件/宝箱/雾 | 同左，**外加"紫雾"这种连续量** |
| 联机地位 | 官方内置，可以改自己的代码 | 外挂 Mod，**原版逻辑一行不能改**（只能拦/补/演） |
| 动作能否"不入队" | 能（设计上就允许） | **不能**：玩家点牌 → 牌已经在本地结算了（要拦得连 UI 一起改） |
| **地图移动** | **全队一起走**（投票决定下一格，`MapVote` 多数票） | **各自独立走**（每人一个位置、各打各的遭遇） |
| 界面可见性 | 知道队友在哪个界面（`NetScreenType` 15 种）、光标位置、悬停对象、地图划线、8 种表情 | 只有血量/牌库/遗物面板 |

**关于"地图各走各的"这一条要单独说**：它不是同步细节，是**玩法选择**。STS2 让全队一起走
（所以它只需要一条位置、一套遭遇、一套奖励），我们现在的"每人自由走"是这一整轮里
复杂度的大头 —— 遭遇不同步、战斗不同场、奖励各自领、地图小人要按座位画、节点完成标记要合并、
掉线时"他还在那场战斗里吗"要单独判 —— 全部由这一个选择派生。

如果改成"全队一起走"，可以一次性消掉：多场遭遇、跨战斗同步、`BattleScope` 那一整套、
小人排布、节点完成合并。代价是失去"各走各的自由度"。**这条建议由你定，我不擅自改玩法。**


最后一行是**最关键的分歧**：STS2 的"客户端不入队"我们做不到，除非把 `CommandCastCard` 的构造拦下来
并同时接管 UI 反馈（工作量与风险都大）。所以我们只能在两条路里选：

- **路线 A（学 STS2 的严格版）**：客户端只发请求、不本地结算 → 手感取决于 RTT，但一致性最好。
- **路线 B（当前路线）**：各自立刻结算，再把"对共享对象的影响"作为事件对齐 → 手感原生，
  但要处理"两端各自算出来的中间态"（今天的僵尸怪、孤儿特殊状态、意图错位全是这条路线的税）。

---

## 6. 我建议的骰子浪游者方案

### 6.1 三层切分

- **L1 输入层（同步）**：动作请求 —— 打牌、用遗物、改骰子、买东西、选节点、结束回合、篝火选择。
- **L2 计算层（各端本地跑）**：用**游戏原生代码**执行同一串动作；只同步"游戏算不出来的输入"。
- **L3 表现层（不同步）**：动画、飘字、光标、表情、地图划线 —— 坏了不影响逻辑。

判据一句话：**有"死亡/破防/奖励/收尾"跟着的结果，一律不传；只传能算出它的输入。**

### 6.2 同步契约

| 数据 | 权威 | 传什么 | 对端处理 | 走原版逻辑 |
|---|---|---|---|---|
| 出牌 | 各自的玩家 | 事件：牌 / 目标 / 骰子改后的数值 / 全局序号 | 演出（不结算） | 是（本地自己结算） |
| 对怪的伤害·治疗·格挡吸收 | 各自结算 | **变化量**（怪#id / 段 i / −3） | 本地 `cur−delta` → 总血≤0 → `CheckDeath()` | 是 |
| 骰子·遗物·卡牌"把某段改成 X" | 各自 | **绝对值** | 直接赋值 → 同样补 `CheckDeath()` | 是 |
| 人数倍率 / 血上限 | 房主 | 倍率 + 段结构 | 本地按倍率算 | 是 |
| 敌人意图 | 各自 | 意图选择（名字/数值/目标） | 本地重建 | 是 |
| 回合结束 | 各自 | "我已准备" | 人齐才放行 | 是 |
| 地图节点 | 投票（建议） | 票 | 多数票 | — |
| 篝火 | 各自 | 选择 | 各自生效；退房前等全部完成 | 是 |
| 商店 | 各自（建议不共享库存） | 买了什么 | 各自生效 | 是 |
| 宝箱 | 投票 + 仲裁 | 票 | 胜者拿 | — |
| 紫雾 / 事件 / 奖励 | 房主 | 绝对值 | 覆盖 | — |
| 随机 | 房主 | 种子 + 磁带 | 按带念 | — |

### 6.3 顺序引擎（已有 + 缺的）

- 已有：`ActionLog` 全局序号、房主定序、客户端按序执行、`OrderBook` 账本。
- 缺一：**"请求-确认"的确认包**。现在客户端是"先执行再对齐"，一旦房主顺序和本地顺序不同，
  就只能靠账本记账，无法回退。补上确认包就能选：要么等确认、要么执行后校验。
- 缺二：**动作类型不全**。目前只有出牌进通道；遗物、改骰子、商店、篝火、选节点都还没进。

### 6.4 开战前一次性对齐（抄 `CombatStateSynchronizer`）

进战斗前（在"进入战斗的演出"之前开始、在"真正进战斗"之前完成）：

1. 生物：敌人对象（编号）+ 每段血 + 格挡 + 状态/意图；
2. 玩家：手牌/牌库/骰子池/能量/遗物/HP（各自私有，但对齐一次）；
3. RNG：世界流状态 + 磁带位置；
4. **计数器**：下一个动作序号、下一个选择 ID（对应他们的 `nextChoiceIds` / `lastExecutedActionId`）。

期间"不得修改任何状态"。这条对我们尤其重要：我们的紫雾/敌人状态是**持续广播**的，必须在对齐期间压住。

### 6.5 校验（抄 `ChecksumTracker`）

- 粒度：**每动作一次**（不是每帧、不是每回合）；
- 内容：共享世界指纹（敌人 + 紫雾 + 地图 + 战斗阶段），**不含私有手牌**；
- 计数器：校验次数两端必须相等；
- 分歧：记录双方完整状态、停联机、不自动恢复。

### 6.6 掉线补完成（抄篝火那条注释）

我们现在最可能永久挂住的三个等待点：

1. `TurnGate`：等人 ready；
2. `OrderBook` / `ActionLog`：等某个序号；
3. `MapTapeFlow`：等磁带。

每一个都要有"对端掉线 → 视为完成 → 继续"的分支，否则就是"房间退出永久等待"。

### 6.7 与当前实现的差距清单（按修的顺序）

1. **伤害改用变化量事件**（现在是把血量数字直接映射过去 —— 僵尸怪、奖励卡死、收尾 NRE 的源头）；
2. `AnyLivingEnemy` 改用游戏自己的 `isDead`（现在用 `hp != 0`）；
3. `TurnGate.SeatsToWaitFor()` 删掉"敌人血是否归零"这条判据（回合验证被静默放行的原因）；
4. 每动作校验和只算共享状态（已改）；
5. 动作类型全量纳入顺序引擎；
6. 每个等待点补"掉线视为完成"；
7. **动画链路单独查**（联机时会抛 `Enumeration already finished`，见 `STATUS.md` §0.0），
   查清之前保持关闭，不要用"吞异常"硬撑。

---

## 7. 三个需要你拍板的取舍

1. **客户端"点了就生效"还是"等房主确认再生效"？**
   - 后者 = STS2 的做法，一致性最好，手感吃 RTT；
   - 前者 = 我们现在的做法，手感原生，但要长期交"两端各算"的税（僵尸怪就是税）。
2. **地图/事件走投票还是房主说了算？**（STS2 是投票，平票房主 roll）
3. **商店/宝箱是否共享？** 不共享能少一大半麻烦；共享则必须做仲裁（投票/猜拳/轮流）。

---

## 8. 一句话总结

STS2 的联机之所以"像原生"，不是因为同步做得多，而是因为**它只同步输入、不同步结果，
并且把结果的计算完全交给同一份确定性代码**。我们要达到同样的手感，缺的不是更多同步报文，
而是把"传结果"改成"传输入"，再把那几个"游戏算不出来"的地方（随机、投票、人数倍率）单独围栏。
