# ARCH REVIEW FOLLOW-UP — 给 GPT 的第二轮问题（基于真实代码核对）

第一轮评审的方向（B 主 + C 辅 + 每场战斗共享结算串行化）接受。下面是按仓库/游戏源码核对后发现的
**与第一轮假设不一致的地方**，以及需要在动代码前定案的问题。请基于仓库当前源码（main，commit 见下）
直接回答，不要再重复“不要重写 Core”这类原则。

## 已核对的事实（请把这些当作前提）

1. **RequestCast 的真实行为**（`src/Diceomancer.Coop.Plugin/RequestCast.cs`）
   - `Defer(rt, command, action)` 在 `rt.IsHost` 时直接 `return false` → 房主本地出牌**不经过**请求门控，立即执行。
   - 客户端：点牌 → `CommandCastCard` 构造（牌离开手牌、支付信息齐）→ 被拦下 **不执行**；等房主确认后才入队执行。
   - 即：客户端不是“本地先结算再提交”，而是“先拦下 → 房主定序 → 才本地执行”。第一轮写的“动作拥有者本地执行原生结算 → 收集 → 提交”与客户端现状不同。

2. **CommandResolveCard 的真实生命周期**（游戏源码，本地反编译，不在仓库）
   ```csharp
   // Command/CommandResolveCard.cs
   public override async UniTask Execute()
   {
       await CardManager.Instance.PutCardIntoTopOfStackForResolve(_card);
       _cardUsedDestinationEnum = _card.GetCardUsedDestinationEnum();
       if (_card.IsCardCountered()) { await CardBeenCountered(); return; }   // ← 早退，不构造 CommandCardFinish
       await _card.CardResolveAndCardFeedback();                            // ← 卡牌效果/伤害在这里完成
       new CommandCardFinish(_card, _cardUsedDestinationEnum);              // ← 构造即 InsertCommand(插队)
   }
   public override bool CheckIsValid() {
       if (EnemyManager.Instance.GetAllEnemy().Count <= 0) return false;     // ← 可能整条命令被跳过
       if (_card == null) return false;
       return true;
   }
   // Command/CommandCardFinish.cs
   public override async UniTask Execute() { await CardManager.Instance.CardUsed(_card, ...); } // ← 仅放回牌堆/弃牌/耗竭，私有收尾
   ```
   - 因此第一轮“等 CommandCardFinish 完成作为事务结束”并不准确：效果在 `CardResolveAndCardFeedback()` 返回时已经结束；反制分支不经过 CommandCardFinish；敌人全灭时命令可能不执行。
   - 我们倾向的边界：**Transaction 在 CommandResolveCard 真正开始执行时开启，在 `CardResolveAndCardFeedback()` 完成（含反制分支）时关闭**；CommandCardFinish 之后的放牌堆不算共享变更。

3. **共享写入者远不止 DamageEvents / EnemyHpSetSync**。当前 `Sync.Send` / `SubmitStateChange` 的调用方包括：
   - `DamageEvents.cs`（EnemyHpDeltaBatch）、`EnemySync.cs EmitHpSet`（EnemyHpSet）
   - `EnemySync.cs`：`Tick` 的房主全量敌人状态广播（`Sync.Send(act)` ≈L1293）、`EnemyScaleAction`（L1490/1859/1887）、`EnemyScaleAckAction`（L1767）
   - `IntentionSync.cs`（意图）、`CastSync.cs`（CastReplay，L702）
   - `DiceBudget.cs`、`AscensionSync.cs`、`RuleSync.cs`、`MapSync.cs`、`MapTapeFlow.cs`、`NodeDoneSync.cs`、`PlayerStateSync.cs`、`ReviveSync.cs`、`RunSync.cs`、`TurnGate.cs`（TurnReady）
   - 还有 `CastResultSync` 的战果上报/房主采纳（走自己的通道/逻辑，需要一起审计）。

## 需要 GPT 明确回答的问题

### Q1. Ticket、seq、以及“谁先执行”的顺序
请把协议时序写成**逐步状态机**（不要只列数据结构），至少覆盖：
- 客户端请求：`RequestCast.Defer`（目前是拦下）→ 向房主申请 Ticket → 获准 → 客户端本地执行 `CommandResolveCard` 并收集变更 → 上传 `CombatResolutionAction` → **谁在什么时候给 Commit 分配 ActionLog seq？** → 其他端应用 → ACK/释放 Ticket。
- 房主本地出牌：房主请求 Ticket 是立即获得（若无未完成租约）还是排队？房主能否在一个客户端已获 Ticket 但尚未提交时插队？
- Ticket 与 ActionLog seq 是否是同一个东西？（第一轮 `CombatResolutionAction` 里同时有 TicketId 与权威 Seq，但没说明 Commit 在获得 seq 前其他客户端是否已允许继续出牌。）
- `CommandPlay` 这个动作在 ActionLog 中还要不要保留？如果保留，它仍会在 Commit 之前被两端“Applied”并触发 `PublishCheckpoint`；如果校验只在 Commit/Revision 上做，CommandPlay 的 checkpoint 应如何处理？

### Q2. 事务边界里的早退/嵌套/多张牌
- 反制（不建 CommandCardFinish）、敌人全灭导致 `CheckIsValid=false`、卡牌执行中又插入新的 `CommandResolveCard`（Copy/Spawn/AutoPlay 类效果）、连击/连续出牌：这些分别怎么闭合/嵌套 Transaction？
- 建议“一次 `CommandResolveCard` 执行 = 一个 Transaction（失败/反制/跳过也要在 finally 关闭）”，是否正确？同一 Ticket 下能否/需要合并多张牌为一个事务？
- 骰子/遗物/能力等**不在 CommandResolveCard 里**却会改共享状态的入口（EnemyHpSet 等）如何取得 Ticket？是每个入口各自开一个 Transaction，还是并入当前正在执行的卡牌事务？如果当前没有卡牌事务，谁给它发 Ticket？

### Q3. 共享写入者的归属与单写者约束
- 上列写入者中，哪些属于 Encounter Transaction（必须拿 Ticket、带 Revision 提交）？哪些是私有/表现类可留 Control（TurnReady、PlayerState、位置、CastReplay 等）？
- **敌人回合**怎么处理？当前各端本地都会推进敌方回合并可能对共享敌人/状态产生写入（意图、敌方增益、召唤等），这些是否也要按 Encounter 串行化成 Transaction？如果敌方回合由房主权威模拟并提交结果，客户端是否完全不本地模拟敌方回合（会改变现有 TurnGate/AutoPass 流程）？
- `EnemySync.Tick` 的房主全量敌人状态广播（Active 战斗中也会发生，见 `Sync.Send(act)` L1293）如何与 Commit/Revision 共存？是带着 Revision 作为“权威基线”一部分，还是 Active 期间停用 HP 覆盖部分？请给出具体规则（例如“只有 Commit 能改 HP 与上限；全量快照只允许在 Entering/Exiting/Recovery 使用并带 Revision，若 Revision 更旧则拒收”）。

### Q4. 迟到者 / 入场基线 / Revision 谁分配
- 新参与者进入一场已经进行中的 Encounter：先进入什么阶段（Entering）、需要谁确认什么、Revision 的基线快照由谁发、怎么防止“基线快照和正在进行的 Commit 竞争”？
- `WorldRevision` 由房主单调分配，还是每个 Commit 自带 `BaseRevision+1` 并校验？两者的冲突各由谁重试/重同步？
- 玩家从分路战斗走到同一节点（r28），或四人房 2+2 分场各自战斗，EncounterId 如何编码、由谁判定“我现在这场战斗的 EncounterId 是 X”？是否需要替换 `BattleScope`/`PlayerStateSync` 的心跳判定，还是在其上新增显式注册消息？

### Q5. 最小第一步与验收
- 在“只做 shadow/诊断，不改同步行为”的前提下，请给出**最小第一笔改动**：要挂哪些点、记录哪些字段，才能验证 `CommandResolveCard` 边界、`CardResolveAndCardFeedback` 后 HP 写入已完成、以及哪些写入在事务之外？
- 给出两条确定性用例（13 HP：Set(4) 后 Damage(4) vs Damage(4) 后 Set(4)）在新协议下应产生的结果与对应的单测/双开验收断言；以及来源端不重复应用、重复 Commit 幂等、并发 Ticket 排队、迟到者等待基线这些测试的预期序列。

## 交付格式
请按 Q1–Q5 逐条回答；能定案的地方直接写“协议：步骤 1..N / 谁分配什么 / 失败怎么办”，不能定案的地方列出取舍与推荐。不需要再给整体架构长文。

仓库：https://github.com/addsoup1124/DiceomancerCoop （当前 main 的 README/REVIEW-BRIEF/HANDOFF §23 仍是上一轮状态；本文件为第二轮问题。）
