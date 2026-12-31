# 阶段 0：六项同步源码证据（2026-12-15，v1）

对应 Gemini 架构审查要求的 6 个“必须本地先补源码证据”的项。结论均带源码位置；
未执行真机/IL 实测的项目明确标注。代码基线：`build/baseline/0.4.6-src/`（0.4.6.35 + pre-P3 UI + 间距调整）。

## E1. 敌人伤害 / 血量权威链

**结论：当前不是单一权威，而是三条路径并存；Gemini 关于 #4/#7 的双写担忧要修正一半。**

- 远端的“重放卡牌”默认**只重绘、不结算**：`CastSync.cs:57-126` 中 `_tier = CastTier.DisplayOnly`，
  `Enabled` 仅 `Full` 才进命令队列，`DisplayOnly=true`；`AnimationGuard.cs:631/999/1116` 遇
  DisplayOnly 直接跳过；`CoopHooks.cs:212` 的注释也确认默认路径走不到完整结算链。
  → **主路径不存在“房主重放队友的牌，再把血量打一遍”的双写问题**（除非有人开开发用 `Full`）。
- 现在的主写入路径是 **写入点事件**，不是只靠上报：
  - `EnemyHpSetSync.cs:14-22`：挂在唯一写入口 `RNumber.SetNumberRegular` 上；`Postfix` 调用
    `EnemySync.OnNumberWritten`。
  - `EnemySync.cs` `OnNumberWritten` → `Sync.Send(new EnemyHpSetAction{...})`（约 L1760-1890）；
    伤害窗口内不发绝对值，只发 `EnemyHpDeltaAction`，避免同一次掉血两遍（`DamageEvents.cs`）。
  - `EnemySync.cs:1815-1822` `NextHpOrderKey()` 用 `CommandSync.NowMs()` 生成
    `(墙钟毫秒 << 8) | seat` 作为 `OrderKey`，两端以这个 key 比大小（只应用更大者）。
    **仍然是跨机器墙钟时间做冲突顺序**，正是架构审查要求废弃的模式。
- 房主还在做**周期性性能/状态快照推送**：`EnemySync.cs:1124-1134` 每 0.25 秒一轮，
  `Tick()` 内 `Snapshot(out count)`、与 `_lastSent` 比变化；`EnemyStateAction` 仍是 Control 值型
  （`IsValueKind` 白名单 23）。这会与上面的事件写路径并存。
- 旧路径 **`CastResultSync`** 仍存在：注释 `CastResultSync.cs:23-30` 明说
  “现在怪物血量走带序强制赋值事件；保留 CastResult 是为了兼容旧报文/三人以上转发”，
  `ApplyRemote` 只在房主侧采纳（L114-115），按 `座位:出牌序号` 去重；它不是主路径但仍在。
- 结论：**权威模型需二选一并删旧路**：A) 保持“谁改谁发 + 逻辑序”的事件模型，把墙钟 `OrderKey`
  换成 host 分配的 Seq/Lamport，并移除/收敛房主周期快照和 CastResult；或 B) 收口为房主血量权威，
  客机只发请求/上报、房主定序广播。不能继续三路并行。
- 资料补充：`GameAdapterBridge.cs:110-120` CastResult 注释也说明“房主是血量唯一权威”是旧语义；
  与现在 `EnemyHpSet` 的“谁改谁发”并存，属于真实设计债。

## E2. 确定性随机上下文 / 磁带的边界

**结论：MapTape 是“单次地图生成”的全量随机取值录音，不是跨节点持续追加的磁带。**

- `MapTapeFlow.cs:8-24` 的握手：种子→全员回报→进图→房主生成地图→录磁带→`MapTapeAction`→
  客机 LoadTape→生成→回报。只有**生成**期间用磁带。
- `MapTapeFlow.cs:214-238` `SendTape()` 调 `Sync.Send(new MapTapeAction{...})` → 走 NetMsg.Control；
  `CoopRuntime.IsValueKind` 白名单里 kind 33 = MapTape，当前按**值型 LWW**走（仅房主是生产者，
  但语义仍是“整份覆盖”）。
- 磁带保存于 `RandomTape.RememberTape`，在 `MapTapeFlow.cs:370-372` 的 Step=13
  （客人说没收到）重发 `RandomTape.LastTape`；`MapTapeFlow.cs:95-112` 的 `Reset()` 会
  `RandomTape.Reset()`。`RandomTape.cs:7-29` 说明随机源不只有 `UnityEngine.Random`，
  还有 `Utilities.ShufflingExtension.rng`、`WorldRandomSeedUtil.GetMapNodeUniqueSeed()` 等。
- `StoreSeed.cs:7-30` 等：商店另有自己的“生成窗口”种子/随机源接管（`StoreSeed`/`RandomPin`/
  `RandPin`/`RandomRedirect`）。`MapRng.cs:8-20`：节点类型读全局随机，因此需要定序窗口。
- 结论：应把 **RunSeed / ActionScopedRandom / MapTape / StoreSeed** 归为“确定性随机上下文”，
  不是表现层；MapTape 改造方向是 host-only、按 generation/区间索引的**只增/可重放磁带**，
  而不是继续靠 Control 的值型 LWW；但现网实现不是 append-only 跨节点 tape，这点要纠正 Gemini 表述。

## E3. 战斗释放 / 死亡 / 节点链路

- `TurnGate.cs:20-29`：同一场战斗里所有活着座位都在**同一回合** `Ready`（可取消）后才各端各自
  调一次 `CommandEndBattlePhase/PlayerEndTurnMainPhase`；只有 `PeerHealth.Gone` 事件确认掉线的
  座位由房主代表态；没有“等 N 秒就放行”的游戏语义计时。
- `TurnGate.Release` 调 `DiceBudget.OnNewPlayerTurn()`，以及各端自行结束回合/战斗；
  相关同步为 Control/CommandMirror/Action 多种并存。
- `DeathSync.cs:9-22`：**不复制死亡状态报文**，“谁死了”由各自 `PlayerStateSync` 血量=0 体现；
  本地在 GameOver 时检查队友是否活着。`BattleAbort.cs:7-32`：独自在战斗倒下 → 按失败清理、
  不给完成标记；`MapFlowWatch.cs:11-36` 说明从战斗结束到地图节点完成的链路上任何一步断掉都静默，
  该模块负责观察与保险。
- `ReviveSync.cs:10-27`：篝火复活是事件驱动（不是轮询），用原生选项卡，一次篝火只能做一件事。
- 结论：死亡/回合/节点不是单一 L1 事件能直接覆盖的；需要按“owner 事件（Ready/Revive） +
  host 释放事件 + 节点完成 union”定义清楚，不能拿现有定时/Force 兜底当架构。

## E4. 重放抑制清单（SyncPolicy / CommandSync / Replay*）

- `SyncPolicy.cs` 头部：同步的是**决定**，不是结果；白名单之外默认不镜像。
  列举：商店购买/买东西、事件效果、触发进度不镜像；篝火、地图选点等镜像。
  （`SyncPolicy` 是静态表 + 启动日志打印规则，无动态策略。）
- `CastSync` 默认 `DisplayOnly`（见 E1）；`ReplayRelicSuppress`、`ReplayStateSuppress`、
  `ReplaySandbox`、`ReplayInteraction` 四个 Replay* 文件；`AnimationGuard` 也按 DisplayOnly 跳过。
- `CommandSync` 负责拦截 `AddCommand` 并镜像；`CommandMirror` 重建其它命令。
- 结论：L3 重放不是“纯表现”，它有一长串白名单/抑制条件；新底座必须显式定义 **Replay Sandbox**：
  允许哪些副作用、禁止哪些私有/权威写入、如何识别“回放窗口”，否则后续规则仍会靠新 suppressor 打补丁。
- 仍需补：每个 `Replay*` 的前缀/后缀完整表（本证据只确认入口和存在，不把每一条抑制规则当完整）。

## E5. 校验和到底哈希了什么

- `GameAdapterBridge.cs:1360-1408` `GameStateSampler.Sample`：哈希只加入 `seq` +
  `SharedWorldSample.SafeFingerprint()`；私有 HP/金币/牌数/楼层写入 `Checkpoint` 的明细字段，
  **不加入哈希**（注释也明确）。
- `SharedWorldSample.cs`：`Fingerprint = "敌=" + Enemies() + ";雾=" + Mist() + ";图=" + Map()`；
  `Mist()` 固定空串（紫雾退役）；`Map()` 只取 `MapSync.DistinctKeys().Count`（去重节点数）；
  `Enemies()` 调 `EnemySync.SnapshotForCheck()`。
- `EnemySync.SnapshotForCheck`（`EnemySync.cs:588-621`）：每只怪取 `编号:总血量/上限/意图条数`
  （`n` 是 intentions 列表元素数），排序拼接；**不含分段血量、意图签名/数值、敌人状态层数、特殊状态**。
- 结论：Gemini 问“是否有 O 私有状态/表现字段混入校验和” → **没有**（私有只作 Note）。
  但要纠正：校验和里有**意图条数**（非意图数值），且总血量不是分段血量 → 条件意图导致条数变化时
  可能误报，分段血掉换可能漏报；这与 0.4.6.35 原计划的 Q1 一致（先去掉意图条数，StateSig 暂不入 hash）。

## E6. Core 传输/定序现状

- `CoopSession.SendGuaranteed`（`CoopSession.cs:299-390`）：用 `PendingSend` 记录 Tries/NextAt/Done，
  `SweepPending` 到 `Tries == 8` **只打 Log，不停止重发**（约 L373-378）；`ResendPendingNow()` 在
  LinkRestored 立即重发全部 pending。`Done` 只在 Ack / PeerGone 等特定路径回调；没有强制上限退出。
- `ActionLog`：
  - `SubmitLocal`（L238-265）：房主直接 Track+Commit；客机只登记 `_pendingOrder`，`Seq=-1`。
  - `ReceiveOrdered`（L271-317）：客户端仅当 `Seq == _expectSeq` 才提交，超前则 `BufferGap`。
  - `ReceiveFromPeer`（L401-413）：玩家上行按 `TrackOrdinal`；`TrackOrdinal`（L208-229）遇 ordinal 跳号
    直接 `_expectedOrdinal[source] = action.Ordinal + 1` 并返回 false → 跳号者被拒，但期待值已前移，
    之后迟到的低 ordinal 会走 `< expected` 分支返回 true，可能乱序提交。**这里不是按来源缓冲 gap**，
    与 Gemini 的架构建议一致。
  - 现有 API：`TryGet(PeerId, ordinal, out GameAction)`、`TryGetBySeq(seq)`、`AcceptGapRepair`、
    `AbandonGap`、`ExpectedOrdinalOf`、`SeedOrdinal`；无 `TryGetRange`/`MinRetainedSeq` public、
    无 incarnation 维度、无 `ResetEpoch`。
- `CoopResync.cs`：`Run` 只做 `StatePusher.ForceAll()` + `EnemySync.InvalidateLastSent()`；
  注释明确这是各端自推，不是房主权威 epoch 快照。
- `CoopHooks.cs:62-63`：`RoomExit` 与 `QuickSLCoop` 目前独立订阅 runtime；没有统一 lifecycle epoch 重置。
- `CoopRuntime.SubmitStateChange`（Core）：本地先执行 `ExecuteControl` 再 `Session.Broadcast(NetMsg.Control)`；
  `OnRemoteControl` 主机转发；`IsValueKind` 当前含 23/24/26/28/31/32/33/39（29 已由 0.4.6.35 移除）；
  `ControlOrder.Accept` 按发送时间戳/座位做 LWW。全包目前无 SessionId/Epoch/Incarnation 字段。
- **额外发现（墙钟仍进入定序）**：`CoopRuntime.DrainIncomingActions`/`CompareIncoming`
  （约 `CoopRuntime.cs:387-431`）把同一帧收到的多来源动作按发送方 `GameAction.LocalTimeMs`、
  再按 source、ordinal 排序；host 的“接收顺序”因此也会被发送方墙钟左右。0.4.6.36 阶段 1 应把
  host 的定序改为**接收顺序**（或统一逻辑时钟），不能继续用发送方墙钟做 tie-break。
- 结论：Gemini 提出的 `SendGuaranteed` 上限、ActionLog per-source ordinal gap、ActionLog 范围补发、
  unified epoch、HeadSeq 都属于**真实缺口**；但同时要注意现有传输层已经用重试时间表
  （0.25s/1.6 退避），禁止“计时”要先定义只禁止**游戏语义计时**，而不是抹掉传输健康管理。

## Phase 0 决策结果（供阶段 1）

1. **阶段 1 先不动 L2/L3/游戏逻辑**，按 Gemini 最小切口只做：
   - 全包 envelope（SessionId/Epoch/Incarnation/Sender）+ 统一入站过滤；
   - `ActionLog` per-source ordinal gap（严格不推进/不提交跳号，NACK 后重发缺失区间）、
     `TryGetRange`/`MinRetainedSeq`/`ResetEpoch`；
   - `CoopSession.SendGuaranteed` 有界退出、`Done(false)`、LinkDead 停止；
   - `CoopRuntime` 最小 ReconnectHello/Welcome + HeadSeq / range request（先 MemoryTransport 验证）。
2. **阶段 2 前必须先决**：
   - E1 的敌人血量权威选 A 还是 B（事件序 vs 房主权威），并删除旧路径；
   - 是否允许传输级 HeadSeq 心跳（Gemini 建议 500ms）作为“不做定时猜测”的明确例外；
   - 校验和先只去掉意图条数，StateSig 是否入 hash 等有真机数据再定。
3. **先冻结**：`DiceBudget` 0.4.6.35 作为 LegacyAdapter；共享至尊骰层数不做；EnemySync/IntentionSync 不先迁。
4. **首个业务迁移样板**：NodeDone (U) + RuleValues/Ascension (H 串行)（Gemini 建议）。

## 附：本阶段引用的回退/源码位置

- 备份：当前 0.4.6.35 源码在 `build/baseline/0.4.6-src`；0.4.6.34/pre-P3 UI 回滚见此前备份目录。
- 本证据未修改任何代码；`0.4.6.35` 仍为已部署状态。
