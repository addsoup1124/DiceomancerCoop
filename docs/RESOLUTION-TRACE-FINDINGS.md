# RESOLUTION-TRACE FINDINGS — r32（2026-01-01 00:08–00:10）

**目的**：第二轮定案的第一步（只做诊断，不改同步行为）。验证“一次出牌/`CommandResolveCard` 的共享写入边界”到底在哪。
**构建**：插件 `1C7B439D6C6FC5DBC3E7DF14C4333DC17392D4EA429F7D6B2B0BF23FA036CEE4`（852,480 B，含 `ResolutionTrace`，默认关闭，`DICE_COOP_RESOLUTION_TRACE=1` 才启用）+ Core `FB98BE83…`。79 tests passed。
**证据**：本机归档 `build/incoming/fullauto-0.4.6.36-20260101-0008-r32-trace/`（A/B host/client 日志，未入仓库）。运行约 80 秒，打了 2 场左右；内存剩余 <800MB 时主动关闭。
**追踪挂点**（`ResolutionTrace.cs`）：
- `CommandResolveCard.CheckIsValid`（postfix，记录 valid）
- `CommandResolveCard.Execute`（prefix，记录 execute_start）
- `CommandResolveCard.CardBeenCountered`（prefix，记录 countered_start）
- `CommandCardFinish` 构造函数（prefix，记录 feedback_complete —— 它位于 `await CardResolveAndCardFeedback()` 之后）
- 额外记录点：`Sync.Send` 的 Control 发送、`EnemySync.EmitHpSet`、`DamageEvents` 的 `EnemyHpDeltaBatch` 发送、`ApplyHpSet/ApplyHpDeltaBatch` 应用、`EnemySync.Tick` 房主全量快照、`RequestCast.Defer/Commit`。

## 发现 1（反证）：HP 伤害批次在 CommandCardFinish 构造之后才发出

同一进程内时间（CoopClock 秒）：

| 例子 | execute_start | feedback_complete（CommandCardFinish ctor） | hp_delta_batch_sent |
|---|---|---|---|
| A StoneAxe | t=40.908 | t=40.986（dur 0.078，hpOps=0） | t=41.007（id=-1，enemy=1，0:4）→ **+21ms** |
| A Javelin | t=72.208 | t=72.277（dur 0.069，hpOps=0） | t=72.530（id=-1，enemy=1，2:2）→ **+253ms** |
| B Strike | t=54.850 | t=54.917（dur 0.067，hpOps=0） | t=54.934（id=-1，enemy=1，2:4）→ **+17ms** |

对应日志：
```
[00:09:27.529] ev=execute_start id=1 parent=-1 peer=0 ... card=StoneAxe
[00:09:27.606] ev=feedback_complete id=1 parent=-1 peer=0 ... card=StoneAxe dur=0.078 hpOps=0 controlSends=0
[00:09:27.627] ev=hp_delta_batch_sent id=-1 parent=-1 peer=0 ... enemy=1 deltas=0:4 cause=TakeDamage
```
```
[00:09:58.829] ev=execute_start id=4 ... card=Javelin
[00:09:58.898] ev=feedback_complete id=4 ... card=Javelin dur=0.069 hpOps=0
[00:09:59.151] ev=hp_delta_batch_sent id=-1 ... enemy=1 deltas=2:2 cause=TakeDamage
```
```
[00:09:58.336] ev=execute_start id=5 ... card=Strike (B)
[00:09:58.403] ev=feedback_complete id=5 ... card=Strike dur=0.067 hpOps=0
[00:09:58.420] ev=hp_delta_batch_sent id=-1 ... enemy=1 deltas=2:4 cause=TakeDamage
```

**结论**：第二轮定案里“`CardResolveAndCardFeedback` 返回 / CommandCardFinish 构造时，效果已结束，可在此时关闭 Transaction”的假设 **不成立**。HP 写入/发送在之后 17–253ms 才发生（且此时已不在 `CommandResolveCard` 帧内，id=-1）。因此事务边界必须再往外包住这段“结算后 HP 事件”，不能把 CommandCardFinish 构造当作关闭条件。

## 发现 2：客户端卡牌伤害在该样本里发的是 EnemyHpSet，不是 Delta
```
[00:09:26.640] (B) ev=execute_start id=1 ... card=Strike
[00:09:26.648] (B) ev=hp_set_sent id=1 ... enemy=1 section=0 value=18
[00:09:26.648] (B) ev=control_send_in_resolve id=1 ... type=EnemyHpSetAction
[00:09:26.648] (B) ev=hp_set_sent id=1 ... enemy=1 section=1 value=2
[00:09:26.648] (B) ev=control_send_in_resolve id=1 ... type=EnemyHpSetAction
[00:09:26.650] (B) ev=control_send_in_resolve id=1 ... type=EnemyScaleAckAction
```
- 卡牌结算中的 HP 写入既有 `EnemyHpSetAction` 也有 `EnemyHpDeltaBatchAction`；收集器必须同时覆盖两处（`EnemyHpSetSync` / `DamageEvents`）。
- `EnemyScaleAckAction` 出现在同一 resolve 帧内，但它是难度回执、不是共享变更，归类时要排除。

## 发现 3：存在完全在任何 CommandResolveCard 之外的 HP 写入
```
[00:09:26.186] (A) ev=hp_set_sent id=-1 ... enemy=1 section=1 value=1
[00:09:26.191] (A) ev=hp_set_sent id=-1 ... enemy=1 section=0 value=9
[00:09:26.660] (A) ev=hp_apply_in_window id=-1 ... kind=set from=1 enemy=1 n=1
[00:09:26.779] (A) ev=hp_apply_in_window id=-1 ... kind=deltaBatch from=1 enemy=1 n=1
```
- 这些发生在第一张 `execute_start` 之前：来源可能是骰子/遗物/敌人回合/状态初始化。说明 **Ticket 必须在高层用户操作入口申请**（如至尊骰主动使用、遗物主动使用、敌方回合阶段），不能只在 `CommandResolveCard` 里挂 Ticket；`EnemyHpSetSync/DamageEvents` 只能做当前 Scope 的收集器，没有 Scope 时应报“事务外共享写入”。

## 发现 4：房主全量快照
- 本次只看到 2 次 `host_snapshot_send`，且 `inResolve=0`；样本太小，尚未抓到“全量快照与出牌结算交错”。后续需更长时间样本或在 Active 战斗中禁止覆盖后再观察。

## 发现 5：r32 也出现了一次旧类不一致（非数值）
```
[00:09:29.914] A ⚠ 状态不一致 @动作 #4（连续 1/2）：本地 敌=1:2/40 vs 对方 敌=分场（图=46）
```
仍是“同场心跳滞后/分场字符串”问题（r28 @#23/#24 同类），与 HP 数值无关；说明显式 EncounterId + Participants 的改造仍需做。

## 对第二轮定案的修正建议（待 GPT 确认）
1. **事务关闭条件改为“最后一个关联共享事件已发出/已收敛”**，而不是 `CardResolveAndCardFeedback` 返回或 `CommandCardFinish` 构造。下一步诊断应增加：
   - `CommandCardFinish.Execute` 入口与**异步完成**（state machine MoveNext 最终返回 false）时间；
   - `CardManager.CardUsed` 入口/完成；
   - `CommandResolveCard.Execute` 的 state machine 最终完成（用于反制/异常路径）；
   - 以“该 Group 在最后一个命令完成后仍有无 HP 事件”来定关闭点（或显式“伤害事件 drain”屏障）。
2. ResolutionGroup 的收集器应同时抓 `EnemyHpSetSync` 与 `DamageEvents`，并排除 `EnemyScaleAckAction` 这类控制回执。
3. `CommandCardFinish` 构造之后仍可能有共享写入，意味着“来源端在本地结算完毕再提交”必须等到这些写入完成之后；否则 Commit 会缺事件。
4. Ticket 的申请入口至少包括：玩家主动出牌（含房主，改 `RequestCast.Defer` 的 host 直通）、主动遗物（`TryActivateRelic`）、骰子/数值界面进入前、敌方回合开始（EnemyPhaseTicket），以及任何会写共享世界的自动/触发效果。

---

# 第二次诊断（r33/r34，2026-01-01 00:16–00:20）：把完成标记挂到 Finish.Execute / CardUsed

**构建**：插件 `17A282A48F018E68CCB894D9DBA40749DAC3F5EFCCBF9DB1C6366DEEF0234B5B`（854,016 B；6 个挂点，仍默认关闭，`DICE_COOP_RESOLUTION_TRACE=1`）。Core 未变 `FB98BE83…`。79 tests passed。
**证据**：`build/incoming/fullauto-0.4.6.36-20260101-0016-r33-trace/`、`build/incoming/fullauto-0.4.6.36-20260101-0018-r34-trace2/`（r34 运行约 90 秒，内存见底前关闭）。

## 挂点变化
- 帧不再在 `CommandCardFinish` **构造**时弹出，而是在：
  - `CommandCardFinish.Execute` 开始（`finish_execute_start`）
  - `CardManager.CardUsed` 对 Casted 牌的最后一步 `TriggerManager.AddTrigger(new TriggerBase("CastCardFinished"))`（`card_used_complete`）时弹出。
  - 注意 `Trigger.TriggerBase.TriggerName` 是 public readonly **字段**（r33 误用 GetProperty 导致帧永不弹出、后续 HP 事件被错归旧帧；r34 已修正）。

## r34 正常路径：HP 事件发生在 Finish.Execute 完成之前

| 例子（r34） | execute_start | feedback_complete（ctor） | HP 事件（发送） | finish_execute_start | card_used_complete |
|---|---|---|---|---|---|
| A StoneAxe #1 | 39.428 | 39.504 | **39.528** hp_delta id=1 (0:4) | 39.593 | 39.595 |
| A StoneAxe #2 | 69.293 | 69.360 | **69.377** hp_delta id=2 (0:4) | 69.443 | 69.443 |
| A Dice #3 | 70.462 | 70.528 | **70.806** hp_set id=3 (sec2=4) | 71.233 | 71.269 |
| B Strike #1 | 22.498 | 22.593 | **22.617** hp_delta id=1 (0:2;1:2) | 22.682 | 22.684 |

（同一进程 CoopClock 秒；事件顺序：feedback_complete → HP 事件 → finish_execute_start ≈ card_used_complete。HP 事件此时都在帧内，id 正确。）

**回答 GPT 的关键问题**：对正常结算的牌，**最后一条 HP 事件发生在 `CommandCardFinish.Execute` 完成之前**（样本里甚至在它开始之前）；等待 `CommandCardFinish.Execute` 完成（或等价的 CardUsed 完成）能够覆盖 r32 看到的 17–253ms 延迟 HP 批次。r32 的 id=-1 是因为当时以 CommandCardFinish **构造**为关闭点。

## 但击杀/战斗结束路径：CommandCardFinish.Execute 可能根本不发生

B 第三张 Strike（击杀最后敌人）：
```
[00:19:25.463] ev=execute_start id=3 ... card=Strike
[00:19:25.530] ev=feedback_complete id=3 ...
[00:19:25.557] ev=hp_delta_batch_sent id=3 ... enemy=1 deltas=1:3   ← 事件仍在帧内
[00:19:25.986] ... 战斗胜利判定的入口 Win()
[00:19:26.425] ... 阶段=领奖
（没有 finish_execute_start，也没有 card_used_complete）
```
- r34 计数：A `execute_start=4 / feedback_complete=4 / finish_execute_start=4 / card_used_complete=4`；B `10 / 10 / 8 / 8` —— **有 2 个 resolve 在 feedback 之后没有 Finish.Execute/CardUsed**（均为击杀最后敌人/战斗结束附近）。
- 未弹出的帧会残留并错误归属后续 HP 事件（r34 中 B 第 3 帧在 26 秒后把新战斗的 hp_set 认到了 id=3 上——这是诊断器的局限，不是游戏行为）。

## 对关闭条件的修正建议（待确认）
`CloseReady` 除 `OuterOperationCompleted && PendingResolvers==0 && PendingCardFinishes==0 && ActiveHpWriters==0 && PendingHpEvents==0` 外，必须增加 **EncounterEnded/Cancelled 终止路径**：
- 击杀最后敌人/战斗结束时，`CommandCardFinish.Execute` 可以永远不来；所有等待中的 `PendingCardFinishes` 必须在 `Win()`/战斗收尾/命令丢弃时被取消并递减。
- 同样要取消/关闭被反制、被吞掉、卡牌对象销毁导致中断的 Frame；关闭时必须有“所有 HP 生产者结束 + 事件 drain 完成”的确认。
- 非 Casted 来源（Spawn/Copy/Util）的牌 `CardUsed` 不会发 `CastCardFinished` trigger，也需要各自的完成标记（或统一以 CommandCardFinish.Execute 的 state machine 最终完成为准）。

## 其它
- r34 运行约 90 秒内无 `状态不一致` / `状态分叉` 日志（样本小）。
- 运行期间空闲内存一度跌到 ~1.6GB，随后关闭；r34 归档后无残留进程，A 配置已还原。

## 下一步（仍不改同步行为）
1. 给 `ResolutionTrace` 加：战斗结束/Win 时取消所有挂起帧（日志 `encounter_end_cancel`）；CommandCardFinish.Execute 的 **async 最终完成**（若可从 state machine 完成判定）或继续以 CardUsed AddTrigger 作为完成标记并说明非 Casted 情况。
2. 再做一轮 r35 验证：击杀牌在 Win 时能正确关闭，HP 事件不跨战斗误归属；同时确认非 Casted 牌/嵌套生成牌的完成标记。
3. 把这些事实写进协议不变量后再开始 `ResolutionGroup` Shadow 收集器（不改发送/同步）。

---

# 第三次诊断（r35，2026-01-01 00:27–00:29）：Finish 生命周期 + Encounter 代次 + 清队取消

**构建**：插件 `60A3F534A8D321FEAAE473A7F59716A00408A5FB7A9FAB867164EF02474A4D00`（857,088 B；10 个挂点，仅诊断，默认关闭）；Core 未变 `FB98BE83…`；79 tests passed。
**证据**：`build/incoming/fullauto-0.4.6.36-20260101-0027-r35-fixlifecycle/`（A/B 日志；运行约 90 秒，内存 ~1.2GB 时关闭）。

## r35 新增诊断逻辑
- **统一 Finish 完成标记**：挂 `PlayerCommandHandler.CommandFinished`（postfix；它由 `ExecuteNewCommand` 在 `await _executingCommand.Execute()` 完成并 `CommandQueue.Remove(_executingCommand)` 之后同步调用）。`finish_complete` 带 `enc / dur / hpOps / controlSends`。
- `CardManager.CardUsed` 的 `CastCardFinished` trigger 只再记为 `card_used_trigger`（内部里程碑，不再作为关闭条件；只适用 Casted）。
- **战斗清队前缀**（`BattleOverResolveAndCleanAllCommand` 与 `GameOverAndCleanAllCommand`）：扫描 `CommandQueue`，对 `CommandCardFinish`：
  - 不是当前 `_executingCommand`（仍在队列、从未开始）→ 对应帧标记 `finish_cancelled`（`reason=battle_over_cleanup/gameover_cleanup`），帧弹出；
  - 等于 `_executingCommand`（正在运行）→ `finish_keep_running`，不取消；
  - 记录 `battle_over_cleanup queuedFinishes=… running=… cancelled=…`。
- **`BattleManager.Win` 入口**：`win_entered enc=… openFrames=…`，标记 Encounter 关闭；下一个 `execute_start` 生成新 `node#gen` 的 Encounter 标签。
- `CommandFinishedPostfix` 还会在无 Finish 的情况下（反制/早退）记 `resolver_complete_no_finish` 并关闭帧。

## r35 实测结果
计数：A `execute_start=5 / feedback_complete=5 / finish_execute_start=4 / finish_complete=4 / finish_cancelled=1 / finish_keep_running=0 / win_entered=2 / battle_over_cleanup=2`；B `7 / 7 / 6 / 6 / 1 / 0 / 2 / 2`。`resolver_complete_no_finish=0`。

- **正常牌**：`finish_complete` 均带正确 Encounter 与帧内 HP/Control 数，例：
  - A `finish_complete id=1 card=StoneAxe enc=5000#1 dur=0.205 hpOps=1 controlSends=2`
  - B `finish_complete id=2 card=Strike enc=5000#1 dur=0.198 hpOps=1 controlSends=2`
- **击杀最后敌人（排队的 Finish 被清队取消）**：
  - B：`finish_cancelled id=3 card=Strike enc=5000#1 reason=battle_over_cleanup dur=0.140 hpOps=1`；紧接 `battle_over_cleanup queuedFinishes=1 running=0 cancelled=1 enc=5000#1`，随后 `win_entered enc=5000#1 openFrames=0`。
  - A：`finish_cancelled id=5 card=StoneAxe enc=5004#2 reason=battle_over_cleanup dur=0.184 hpOps=1`；`battle_over_cleanup queuedFinishes=1 running=0 cancelled=1`；`win_entered enc=5004#2 openFrames=0`。
  - 取消不是超时：是 `BattleOverResolveAndCleanAllCommand` 清队时该 `CommandCardFinish` 仍在 `CommandQueue` 且不是 `_executingCommand`。`hpOps=1` 已在该帧内收集完。
- **事件顺序**：r35 中 `battle_over_cleanup` 比 `win_entered` 早约 0.38–0.39 秒（B 25.508→25.890；A 80.541→80.924）。即战斗收尾清队可能先于 `Win()` 日志发生；关闭条件不能要求“先 Win 再取消”。
- **Encounter 以防跨战斗归属**：上一场帧为 `enc=5000#1`（或 `5004#2`），清队后 `openFrames=0`；下一场新帧从 `enc=5004#2`（或下一节点）开始。没有 HP 事件被归到下一场；r35 没有 `状态不一致/状态分叉` 日志。
- **未覆盖样本**：`finish_keep_running`（Running 中被清队）为 0；非 Casted（Spawn/Copy/Util）来源未出现；反制 0；`GameOverAndCleanAllCommand` 未出现；嵌套/连续多帧未出现。这些仍需专门样本验证。

## 对 CloseReady 的支持结论
- r35 支持严格版：
  `AllResolversTerminal && AllFinishTokensTerminal && ActiveHpWriters==0 && PendingHpEvents==0 && (OuterOperationCompleted || (EncounterEnded && EncounterCleanupConfirmed))`
- Normal：`finish_complete`（CommandFinished，async Execute 后）+ 帧内 HP 事件已收集。
- Kill shot：`battle_over_cleanup` 确认丢弃排队 Finish → `finish_cancelled`；而非无条件在 Win 时清零；Running 保留；Unknown 不取消。
- 注意 Encounter 触发顺序：清队确认可能在 `Win()` 之前，EncounterEnded/CleanupConfirmed 需要允许这种实际顺序（两条件最终都成立即可）。
- 余下待验证：Running-at-cleanup、非 Casted/嵌套/反制/GameOver；r35 通过前不开始正式收集器，本文件只记录诊断结果。

---

# 第四次诊断（r36，2027-01-01 00:39–00:43）：身份关联 + 清队后置确认 + HP 阶段追踪

**目的**：按 GPT 对 r35 的复审先修诊断器（仍是只读、默认关闭、不改同步行为），再验证正常/取消/Util/Copy + HP 阶段。
**构建**：插件 `6954AFC1119DF12BD582B0924BB076552888D5555578B98E2C8E1CBF26F8DE53`（871,424 B；**14 个挂点**）+ Core `FB98BE8380BC4F548DFF0B3978C231CDBD367C61C03408F7F74E49C91E77A744`（未变）；79 tests passed。
**运行**：A(host) 00:39:09 启动、B(client) 00:39:25 启动、00:43:17 两端正常关闭（约 4 分钟）。A 临时改 LAN，跑完已从
`build/tmp/dualtest-stage1-20261215/diceomancer.coop.cfg.A.before` 还原为 `UseSteam=true / SteamMode=GameAppId`；两端均无残留进程。
**环境变量（两端相同，除 TAG/SAVE_TAG）**：`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、
`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_RESOLUTION_TRACE=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`；A=`TAG=A / SAVE_TAG=R36A`，B=`TAG=B / SAVE_TAG=R36B`。
**证据**：`build/incoming/fullauto-0.4.6.36-20270101-0039-r36-lifecycle/`（`A-host.log` 665,707 B SHA256 `D818D85A…`；`B-client.log` 814,796 B SHA256 `DACBBCBA…`；未入仓库）。

## r36 对诊断器的四项修正（对应 GPT 复审 §二.1–4）

1. **不再有 20 秒自动删帧**：`ExecutePrefix` 的硬删除已删除；改为 `ResolutionTrace.Tick()`（由 `DiceCoopPlugin.RunFrame` 调用，
   0.5 秒节流）与 `ExecutePrefix` 里调用 `WarnStale`：帧超过 20 秒只记一次 `stale_frame_warning`（之后每 60 秒再提醒），
   **不删除、不递减、不取消**，帧继续挂在 `_open` 里等待真实终态或直到进程退出。
2. **Finish ↔ Frame 严格 1:1（对象身份）**：
   - `CommandResolveCard` 实例 → Frame：`Execute` 前缀的 `__instance`；
   - `CommandCardFinish` 实例 → Frame：**构造函数 Postfix 的 `__instance`**（游戏里只有 `CommandResolveCard.Execute` 一处
     `new CommandCardFinish`；仅匹配"同一卡牌引用、尚未绑定 Finish、未被反制"的打开帧；`__instance` 不可用时退化为取队列尾刚插入的 Finish，日志标 `via=queueTail`）；
   - `FinishExecutePrefix` 用 `__instance` 查 `_finishToFrame`，不再用 `FindFeedbackFrame()`/"最新等待帧"；
   - 清队用 `_finishToFrame[finishObj]` 找帧，不再"遍历队列 Finish、配第一个符合条件帧"。
   - 实测：A 23 帧、B 34 帧全部在 `feedback_complete` 时就记下 `finishObj`；随后同一帧的 `finish_execute_start` / `finish_complete` /
     `finish_cancelled` 的 `finishObj` 与创建时**逐一相同（57/57，0 mismatch）**；`finish_ctor_unmatched=0`、`finish_execute_start_unmapped=0`。
3. **`CommandFinished` 只处理具体完成命令的身份**：
   - **源码事实修正**：`ExecuteNewCommand` 在 `CommandQueue.Remove` 之后、调用 `CommandFinished()` **之前**已经执行 `_executingCommand = null`，
     所以在 `CommandFinished` 前缀读 `_executingCommand` 拿不到命令。r36 改为在 `LogManager.AddLogByCommandEnd(command, isStart=false)`
     前缀捕获命令对象引用（它紧跟 `await _executingCommand.Execute()` 返回同步调用；`isStart=true` 时清掉上一条未消费的身份并记 `completed_identity_dropped`）。
   - `CommandFinished` Postfix：完成对象 ∈ `_finishToFrame` → `finish_complete`；∈ `_resolveToFrame` → `resolver_complete_with_finish`（等 Finish）
     或 `resolver_complete_no_finish`（无 Finish，关帧）；其它 → `command_finished_other`，**不改变任何 Frame**。
   - 实测：A `command_finished_other=380`、B `455`；其中 B 有 **6 次 `CommandTriggeredRelic` 在其他命令完成时，仍有 Resolve 帧打开**
     （帧 7/12/17/22/27/32，当时 Finish 为 queued），这些帧都没有被误关，随后各自经 `finish_complete` 正常关闭（例：帧 7 `Pipe` 80.586→81.446）。
     `command_finished_no_identity=0`、`finish_complete_contradiction=0`。
4. **清队 Prefix/Postfix 双阶段**：
   - Prefix 只快照 `CommandQueue` 里所有 `CommandCardFinish` 对象（`cleanup_candidate` 记 `finishObj/executing/inQueue/state`）并记 `cleanup_begin`；
   - 原方法（`BattleOverResolveAndCleanAllCommand` / `GameOverAndCleanAllCommand`）执行完后，Postfix 重新检查：**不在队列且不是 `_executingCommand`**
     才 `finish_cancelled … confirmed=1 inQueue=0 executing=0` 并关帧；仍在队列只记 `finish_cleanup_unconfirmed` 保持 Pending；
     正在执行的记 `finish_keep_running`（即使已被 `Clear` 移出队列也不取消）；全部登记对象确认完才记 `cleanup_confirmed` 并置位 `EncounterCleanupConfirmed`。
   - 实测 4 次取消：A 1 次（`id=14 BentDriedFish enc=9000#4 source=Util`，t=155.060）；B 3 次（`id=2/4/9 Strike enc=5000#1、5004#2、1002#3`，Casted）。
     4 次都是 `cleanup_begin finishes=1 queuedUnstarted=1 running=0` → 游戏对队列 Finish 调 `finish_battleover_resolve` → `finish_cancelled confirmed=1`
     → `cleanup_confirmed observed=1 cancelled=1 stillQueued=0 queueLenAfter=0`。`finish_keep_running=0`、`cleanup_unconfirmed=0`、`cleanup_error=0`。
   - Encounter 事实独立：两端各 5 次 `win_entered` 均 `openFrames=0 attributed=1`；随后下一场 `execute_start` 处的 `encounter_end_state`
     均为 `ended=1 cleanupConfirmed=1`。r36 仍是清队确认先于 Win（例：B enc 5000#1 cleanup_confirmed t=23.790 → win_entered t=24.170，约 0.38s），
     但两条件最终都成立；`EnsureEncounter` 只在下一个 `execute_start` 才换标签。

## r36 计数（两端）

| 事件 | A(host) | B(client) |
|---|---|---|
| execute_start | 23 | 34 |
| feedback_complete（finish created） | 23 | 34 |
| finish_execute_start | 22 | 31 |
| finish_complete | 22 | 31 |
| finish_cancelled（confirmed=1） | 1 | 3 |
| finish_keep_running | 0 | 0 |
| resolver_complete_with_finish | 23 | 34 |
| resolver_complete_no_finish | 0 | 0 |
| finish_battleover_resolve | 1 | 3 |
| win_entered | 5 | 5 |
| cleanup_begin / cleanup_confirmed | 5 / 5 | 5 / 5 |
| command_finished_other | 380 | 455 |
| frame_closed | 23 | 34 |
| stale_frame_warning | 0 | 0 |

- 全部 57 帧都闭合：A `finish_complete=22 + finish_cancelled=1`；B `31 + 3`；结束时无未关帧。
- 来源分类（`execute_start` 的 `source=`）：A `Casted=22 + Util=1`；B `Casted=32 + Copy=1 + Util=1`。
  **非 Casted 样本已出现**：A 的 `BentDriedFish(Util)` 走 `feedback_complete → finish created → finish_cancelled（清队确认）`；
  B 的 `Ponder(Copy)` 与 `BentDriedFish(Util)` 走 `feedback_complete → resolver_complete_with_finish → finish_execute_start → finish_complete`
  （帧 26/34，`hpEvents` 分别为 0/1）。⇒ 非 Casted 来源同样会创建 `CommandCardFinish`，统一身份路径可覆盖它；`Spawn/AutoPlay` 本轮未出现。
- 连续帧：A/B 各 23/34 个**顺序**帧，关联全部正确。**嵌套帧没有出现**：`execute_start` 中 `parent>=0` 为 0（Copy 的帧 26 也是 `parent=-1`，即原帧已关闭后才开始）。
- 反制、`CheckIsValid=false`、Running-at-cleanup、GameOver 清队、20 秒过期帧本轮都**没有出现**（`countered_start=0`、`resolver_skipped=0`、`finish_keep_running=0`、`gameover_cleanup=0`、`stale_frame_warning=0`），仍需专门样本。

## HP 阶段与 drain 证据（r36 新增）

新增记录点：
- **writer 租约**：`DamageEvents` 敌人伤害窗口 Prefix/Postfix → `hp_writer_open/hp_writer_close source=damage`（只在敌人且快照成功时登记，
  用 `Snap.TraceWriter` 与 Prefix/Postfix 配对）；`EnemySync.EmitHpSet` 的设值发送 → `source=set` 的短租约。
- **四个阶段**：`hp_event_produced`（分配本地 `he=` 编号；若当前没有打开帧且此前有帧关闭，改记 `hp_event_after_close lastClosed=… closeAge=…`）
  → `hp_event_sent`（`Sync.Send` 返回，`ok=1`；失败记 `hp_send_failed`；本地回声走 `hp_echo_received / hp_echo_result`，不计入远端统计）
  → `hp_event_received`（`GameActionExecutor.Execute` 的 HP case，远端非回声）
  → `hp_event_applied`（`ApplyHpSet/ApplyHpDelta*/ApplyHpDeltaBatch` 返回的 `ExecuteOutcome`）。`hp_apply_begin` 是原有"开始应用"点。
- `frame_closed` 带 `frameWritersOpen / activeWriters / pendingSend / pendingApply / hpAfterCloseSoFar`；帧关闭时若仍有该帧名下 writer 才关闭 →
  `hp_writer_close_after_frame` 与 `frame_closed_with_active_writer`。

实测：
- 两端都**守恒**：A `produced(15)+after_close(8)=23 = sent(23)`、`failed=0`、`echo_received=echo_result=23`、远端 `received=applied=72`；
  B `produced(26)+after_close(46)=72 = sent(72)`、`failed=0`、`echo=72`、远端 `received=applied=23`。跨端吻合：A 发出的 23 条正是 B 收到的 23 条，
  B 发出的 72 条正是 A 收到的 72 条。writer 租约两端均开=关（A 38/38，B 109/109），无 `hp_writer_close_after_frame`。
- **全部 57 个 `frame_closed` 当时**：`frameWritersOpen=0、activeWriters=0、pendingSend=0、pendingApply=0`。
- **但 Finish 终态 ≠ 该次出牌的 HP 写入全部结束（关键反例）**：B 有 **18 个 `hp_event_after_close` 发生在 frame 关闭后 1 秒内**
  （`closeAge=0.067–0.606 s`；17 个 `deltaBatch` + 1 个 `set`），且它们**后面紧跟着完成的命令全部是 `CommandTriggeredRelic`**。例：
  ```
  [t=78.325] finish_complete id=5 card=Strike（CommandFinished，帧关闭）
  [t=78.391] hp_writer_open  w=25 source=damage frame=-1
  [t=78.392] hp_event_after_close he=20 kind=deltaBatch enemy=1 deltas=0:3 cause=TakeDamage closeAge=0.067
  [t=78.392] hp_delta_batch_sent he=20 → hp_echo_received → hp_event_sent
  [t=78.442] command_finished_other type=CommandTriggeredRelic
  ```
  ⇒ 一张牌打完后，**触发型遗物**会作为后续 `CommandTriggeredRelic` 命令继续产生共享 HP 事件（帧已关、`activeWriters=0`，
  但新的 writer 随后才打开）。所以"某个 Finish 结束时 activeWriters==0"只是**那个瞬间**没有打开的生产者；不能证明外层操作没有更多写入。
  CloseReady 里的 `OuterOperationCompleted` 必须把这类后续触发命令算进同一个外层操作，或由作用域级 drain 门（整笔操作的所有 producer lease 都关闭、
  且提交前不允许新 lease 打开）来保证；单看 `AllFinishTokensTerminal` 不够。A 侧 `closeAge<1s` 为 0（其余 after_close：1–10 秒 2 个、≥10 秒 6 个，
  多为下一场开战前的初始化/敌方回合，不代表同一次出牌延迟）；B 侧 ≥10 秒 27 个、1–10 秒 1 个。因此 after_close 需按 `closeAge` 区分
  "同一操作内的迟到写入"与"下一场战斗初始化"。
- `pendingSend/pendingApply` 是**本进程**的 produced−sent / received−applied，不是跨机 ACK；`ActiveHpWriters` 只覆盖已挂接的
  敌人伤害窗口和 HP 设值发送，不代表游戏里全部共享 HP 写入源（如敌方回合、遗物触发里的其它路径要靠这些入口被挂到才会计数）。

## 残留与结论

- **诊断器修正已验证**：r36 拿到 0 unmapped、0 contradiction、0 误关；Finish 对象身份与帧一一对应；清队取消全部是后置确认的；非 Casted（Copy/Util）也走同一路径。
- **残留联机问题**：A 在 00:40:16.828 出现 1 次 `状态不一致 @动作 #4`（`本地 敌=1:20/62` vs `对方 敌=1:16/62`，连续 1/2 次），
  未达阈值、无 `状态分叉`；B 无。这是 r28–r31 已知的 HP/校验时点残余，与只读诊断无关，仍需显式 EncounterId/Revision 或统一事务后根治。
- **不宣布协议不变量定案**：r36 支持"Finish token 生命周期 + 身份关联 + 清队确认"作为诊断事实，并首次给出 HP 阶段与帧关闭后写入的证据；
  但反例说明 Finish 终态不是 HP drain 屏障。下一步（r37，仍先诊断）应定义**外层操作作用域**（根出牌操作 + 所有 triggered relic/子解析直到作用域内
  不再有活跃 producer lease），在作用域边界而不是 Finish 边界统计 `ActiveHpWriters` / `PendingHpEvents`；再补 Running-at-cleanup、反制、GameOver、嵌套、过期帧样本。
  之后才考虑把这些事实写进协议不变量并开始 `ResolutionGroup` Shadow 收集器。

---

# 第五次诊断（r37，2027-01-01 00:54–01:02）：OperationScope 影子追踪与因果归属

**目的**：按 GPT 对 r36 的复审，把事务边界从单张牌的 ResolveFrame 迁移到独立的 **OperationScope（外层操作作用域）**；本轮只做**影子追踪**，不改同步、不申请 Ticket、不做正式 ResolutionGroup。
**构建**：最终插件 `6B8EE68BBF85DA873990BF550C208DB8A2A7CDCA9E84528670F9A22D67F20E70`（886,272 B；**17 个挂点**）；Core `FB98BE83…` 未变；79 tests passed。
**两轮运行（均 2 人 LAN 双开、默认关闭的 `DICE_COOP_RESOLUTION_TRACE=1` 开启）**：
- **r37a**：插件 `B6054A6FCCD910BB93BC7B77DE3A62411EBCF1DEE7F71942C6ED4DA765736992`（885,760 B），00:54:06–00:58:10，A/B 各 5 场胜利。归档 `build/incoming/fullauto-0.4.6.36-20270101-0054-r37-first/`（`A-host.log` 1,360,584 B SHA `496EA122…`；`B-client.log` 1,635,714 B SHA `6C74C1FA…`）。
- **r37b**：最终构建 `6B8EE68B…`，00:58:38–01:02:06，A/B 各 4 场胜利。归档 `build/incoming/fullauto-0.4.6.36-20270101-0058-r37-final/`（`A-host.log` 1,199,661 B SHA `06DBB2CF…`；`B-client.log` 1,450,077 B SHA `8DDAF03A…`）。
  与 r37a 的差异仅：`hp_event_sent` 的 scope 计数字段改为递减后取值；`unscoped_shared_write` 附加 `stack=` 调用栈提示。scope 评估逻辑相同。r37b 用于复核最终二进制；因果关系主证据来自 r37a（含更多样本）。
**运行环境**：`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`；r37a 用 TAG A/B + SAVE_TAG R37A/R37B；r37b 用 SAVE_TAG R37C/R37D。A 跑前临时 LAN、跑完已还原；无残留进程。

## 对象层级（本轮实现）

```
OperationScope #S44  (root=CommandCastCard(Strike), enc=5004#2)
├─ CommandCastCard                     cmd_terminal completed   (RootOperationCompleted=1)
├─ CommandConstructCard                cmd_terminal completed
├─ CommandTriggeredRelic  ← trigger#T93 (CastCard)             completed
├─ CommandResolveCard                  cmd_terminal completed
│  └─ ResolveFrame #4
│     └─ CommandCardFinish             finish_complete → frame_closed（只关 Frame）
├─ CommandTriggeredRelic  ← trigger#97 (CastCardFinished, 派发时执行命令=CommandCardFinish)
│  └─ HP writer (scope=#S44, exec=CommandTriggeredRelic) → hp_event_produced afterFrameClose=1
└─ scope_close_ready（cmds=6 completed=6, triggers=9, hpProduced=2, hpAfterFrameClose=1）
```

- `ResolveFrame` 仍只追踪一次 `CommandResolveCard` 到 Finish 完成/取消；**Finish 终态只关 Frame，不关 Scope**。
- `OperationScope` 追踪一次根操作引起的完整触发链：根命令、所有后代命令（Resolve/Finish/TriggeredRelic/Construct…）、Trigger 派发、HP writer、待发送 HP 事件。
- 归属规则（全部基于对象身份与创建时上下文，**不按时间/最新帧**）：
  - 命令入队（`AddCommand`/`InsertCommand` 的 **Postfix**，先确认命令真的进入 `CommandQueue`）：`CommandCastCard`（唯一创建点 `CardManager.TryToUseCard`，玩家输入且要求 `!GetIsCommandBusy()`）→ 新 Scope；否则若当前有 Trigger 派发 → 继承该 Trigger 的 Scope，`parent=trigger#T…`；否则若 `_executingCommand` 已登记 → 继承其 Scope，`parent=command(type)`；否则 → 新 Scope（root=该命令）。
  - Trigger 派发（`TriggerManager.AddTrigger` 的 Prefix/Postfix）：栈顶 Trigger 的 Scope → 否则当前执行命令的 Scope → 否则新 Scope（root=Trigger）。
  - 命令终态：`CommandFinished` 按 r36 的完成身份标 completed；`CheckIsValid=false` 等没有 Log 身份的情况，用"已不在 CommandQueue 且不是 `_executingCommand`"反推（`cmd_terminal_inferred`，只做队列成员判定）；清队 → `cleanup_dropped`。
  - HP：writer 开/关记录 Scope，租约改为**唯一 lease ID**（`Snap.TraceLease`）配对；HP 事件归属 `CurrentScopeForHp()` = 当前 Trigger 栈顶的 Scope，或当前执行命令登记的 Scope；找不到 → `unscoped_shared_write`（`lastClosedFrame` 只作参考，绝不据此归属）。
  - 影子关闭：`RootCompleted && PendingCommands==0 && PendingTriggers==0 && ActiveWriters==0 && PendingHpSend==0` 首次全部成立 → `scope_close_ready` 并冻结；`PendingHpSend>0` 时记 `scope_close_blocked`（不按时间放行）；冻结后同 Scope 再有入队/Trigger/writer/HP 生成 → `scope_activity_after_close`（不重新打开）。
- **引擎事实（已核对反编译源码）**：`TriggerManager.AddTrigger` 是**同步派发**（`CallTriggerEvent` 立即调用 `TriggerTargetPacks[].TriggerAction`），`TriggerManager`/`TriggerManagerAgent` 里都**没有触发队列**（Agent 只有 `List<TriggerTargetPack>` 注册表）。因此本引擎的 PendingTriggerWork 只有"正在派发中的回调"（`scopePendingTrig`）；"稍后才变成命令"的触发队列在样本中不存在。若将来某异步回调在没有执行命令时再 `AddTrigger`，它会成为**新的根 Trigger Scope**（或 HP 写记为 unscoped），不会被猜给上一张牌。
- 新增/修改挂点：`AddCommand` Postfix、`InsertCommand` Postfix（新增）；`AddTrigger` Prefix+Postfix（原只有 Prefix）；`CommandFinished` Postfix 增加 `__instance` 并在无 Log 身份时 `InferRemovedCommands`；`CleanupPostfix` 追加 `OnCleanupScopes`；HP 四个阶段函数接入 Scope 归属；`NoteHpWriterOpen` 返回 lease ID、`NoteHpWriterClose(int)` 按 ID 关闭（`EnemySync.EmitHpSet` 与 `DamageEvents` 调用点相应改动）。只读诊断，未改同步/发送/时序。

## 因果链实证（r37a，B 端 Scope `#S44`，完整摘录）

```
[t=52.313] scope_begin #S44 root=CommandCastCard(Strike) why=CommandCastCard_root_idle enc=5004#2
[t=52.314] cmd_enqueue CommandCastCard via=AddCommand scope=#S44 parent=root exec=-
[t=52.329] trigger_begin #T93 name=CastCard scope=#S44 parent=command exec=CommandCastCard(Strike)
[t=52.329] cmd_enqueue CommandTriggeredRelic via=InsertCommand scope=#S44 parent=trigger#T93 ...
[t=52.478] execute_start id=4 card=Strike scope=#S44
[t=52.628] trigger_begin #T97 name=CastCardFinished scope=#S44 parent=command exec=CommandCardFinish(Strike)
[t=52.628] cmd_enqueue CommandTriggeredRelic scope=#S44 parent=trigger#T97 exec=CommandCardFinish(Strike) scopePendingCmds=2
[t=52.660] finish_complete id=4 → [t=52.661] frame_closed #4（scopeClosed=0, scopePendingCmds=1, scopeWriters=0, scopePendingSend=0）
[t=52.727] hp_writer_open frame=-1 scope=#S44 exec=CommandTriggeredRelic
[t=52.730] hp_event_produced he=10 kind=deltaBatch scope=#S44 exec=CommandTriggeredRelic
           afterFrameClose=1 lastClosedFrame=4 frameCloseAge=0.069 scopePendingSend=1
[t=52.733] hp_event_sent he=10 ok=1 scope=#S44
[t=53.044] cmd_terminal CommandTriggeredRelic scope=#S44 reason=completed parent=trigger#T97 scopePendingCmds=0
[t=53.045] scope_close_ready #S44 root=CommandCastCard(Strike) dur=0.731
           RootOperationCompleted=1 PendingCausalCommands=0 PendingTriggerWork=0 ActiveHpWriters=0 PendingHpSend=0
           cmds=6 cmdsCompleted=6 cmdsCancelled=0 triggers=9 hpProduced=2 hpSent=2 hpAfterFrameClose=1
```

- 关键：t=52.730 的 HP 事件归属 `#S44`，依据是 t=52.628 的入队事件（`parent=trigger#T97`，T97 是 `CastCardFinished`，派发时执行命令是 `CommandCardFinish(Strike)`，其 Scope 为 `#S44`），**不是**因为它在 Frame 4 关闭后 69ms 发生。Frame 4 关闭时 Scope 仍有 1 条 pending 命令，故 `scopeClosed=0`；直到该遗物命令 completed 才 `scope_close_ready`。
- 这不是孤例：r37a B 有 **29 个** `root=CommandCastCard` 且含 trigger-parented `CommandTriggeredRelic` 的 Scope，其中 **14 个** `hpAfterFrameClose>0`；A 有 3 个此类 Scope（`hpAfterFrameClose=0`）。全量 Scope 中 `hpAfterFrameClose>0`：r37a A 6 / B 23；r37b A 4 / B 7（r37b 的这些属于 `CommandTriggeredRelic` 根或 `CommandStartBattlePhase` 根的 Scope；r37b 的 34 个 root=CommandCastCard 且含 trigger-parented relic 的 Scope 均 `hpAfterFrameClose=0`，属种子不同下的样本差异，未再次命中原反例）。

## r37 计数

| 事件/指标 | r37a A | r37a B | r37b A | r37b B |
|---|---|---|---|---|
| execute_start | 17 | 29 | 20 | 34 |
| finish_complete | 15 | 24 | 17 | 33 |
| finish_cancelled | 2 | 5 | 3 | 1 |
| win_entered | 5 | 5 | 4 | 4 |
| cleanup_begin / cleanup_confirmed | 5 / 5 | 5 / 5 | 4 / 4 | 4 / 4 |
| scope_begin / scope_close_ready | 140 / 139 | 163 / 162 | 107 / 107 | 140 / 140 |
| cmd_enqueue | 442 | 538 | 367 | 452 |
| cmd_terminal（completed） | 440 | 536 | 367 | 452 |
| cmd_terminal_cleanup | 7 | 16 | 10 | 8 |
| cmd_terminal_inferred | 1 | 0 | 0 | 0 |
| trigger_begin / trigger_end | 597 / 597 | 668 / 668 | 546 / 546 | 616 / 616 |
| hp_event_produced | 20 | 50 | 21 | 35 |
| hp_event_sent | 20 | 54（50+4 unscoped） | 21 | 35 |
| unscoped_shared_write | 0 | 4 | 0 | 0 |
| scope_activity_after_close | 0 | 0 | 0 | 0 |
| scope_close_blocked | 0 | 0 | 0 | 0 |

- r37a 结束时 A/B 各剩 1 个未关闭 Scope：`CommandWorldPhase`（A `#S140` / B `#S163`，`enc=2001#5`，当时各有 2 条 WorldPhase 后代命令 pending）——是我们在章节过渡尚未走完时关闭了游戏，不是追踪器遗漏；r37b 结束时全部闭合。
- 父链（`cmd_enqueue` 的 parent）：r37a A root 92 / command 323 / trigger 27；B 100 / 368 / 70。r37b A 71 / 274 / 22；B 87 / 304 / 61。
  `trigger_begin` 的 parent：r37a A root 48 / command 549；B 63 / 605；r37b A 36 / 510；B 53 / 563。
- Scope root 的 `why` 只有 `idle_root` / `trigger_root_idle` / `CommandCastCard_root_idle` 三类；没有 `*_while_exec*`（没有"在执行中却当根"或"未登记执行命令"的模糊归属）。r37a A 75/48/17、B 71/63/29；r37b A 51/36/20、B 53/53/34。
- `cmd_enqueue_rejected`（命令被 `isStopReceiveNewCommand` 拒绝、未入队，故不登记）：r37a B 29、r37b B 34；A 0。

## 独立系统行为：`unscoped_shared_write`（r37a B 的 4 条）

```
[t=84.178] scope_close_ready #S62 root=CommandStartBattlePhase ... 全部 CloseReady 条件为 0
[t=84.295] hp_writer_open w=16 source=set frame=-1 scope=unscoped exec=-
[t=84.295] unscoped_shared_write he=12 kind=set enemy=1 section=0 value=24 frame=-1 exec=- trigDepth=0
           lastClosedFrame=5（仅记录，不据此归属） note=no_executing_registered_command_and_no_trigger_dispatch
[t=84.295] hp_event_sent he=12 ok=1（随后 echo_received/echo_result）
... 同样 he=13/14/15：敌人 1 段 1/2/3 = 30/36/40
```

- 这 4 条发生在 `CommandStartBattlePhase` 的 Scope `#S62` 关闭后 **117ms**，当时 `_executingCommand` 为空、Trigger 派发栈为空；紧邻日志 `[敌人] 本机把怪 1 第 1 段血设成 24/24（怪总 77/130）…` 表明这是**新战斗敌人初始 HP** 的写入。
- 按 GPT 要求，这种"无法证明因果上下文"的写入记 `unscoped_shared_write`，**不按时间归到上一张牌/上一 Scope**。它与 r36 的 `hp_event_after_close closeAge≈20s`（下一场初始化）同类，现在有了明确的因果标签。
- r37b 最终构建没有出现 unscoped 写入（0），该事件不是每局都有；r37b 给该事件新增了 `stack=` 调用栈提示（跳出 ResolutionTrace/EnemySync/Sync/GameActionExecutor 等帧，保留最多 6 帧），但 r37b 未命中 unscoped，该提示尚未在日志中验证。

## 异常检查

两轮均为 0：`scope_trace_error`、`trigger_end_unmatched`、`cmd_terminal_unregistered`、`cmd_enqueue_duplicate`、`hp_writer_close_unmatched`、`finish_complete_contradiction`、`cleanup_error`、`hp_send_failed`。`cmd_terminal_inferred=1`（r37a A，`CommandIntentionTriggered scope=#S110`，CheckIsValid=false 的推断生效）。
**残留联机问题**：r37a A 在 00:57:40/43 出现连续两次 `状态不一致 @#38/#39`（`本地 敌=1:27/132` vs `对方 敌=1:30/132`）并触发 1 次 `状态分叉`；r37b 两端均 0。仍是 r28–r31 已知的 HP/校验时点残余，与只读诊断无关。

## 仍未覆盖 / 未证明

- **触发遗物再生成后代命令**：两轮中 `parent=trigger` 且派发时执行命令为 `CommandTriggeredRelic` 的入队为 **0**。遗物命令内部只看到其它 Trigger 被派发（`CharacterLoseLife`/`EnemyHealthBarBreak`/`DamageBeenDealt` 等，`cmdsServed=0`）——Scope 继承正确，但"遗物→Trigger→孙命令"的链条未实测。
- **PendingTriggerWork 的队列形态**：本引擎 `AddTrigger` 同步派发、无触发队列，样本里无法制造"命令队列空了但 Trigger 还排着"的状态；`scopePendingTrig` 只在派发调用栈内非零（随后回到 0 才重算 CloseReady）。
- **非命令异步路径的共享写入**（r37a 那 4 条 unscoped）：尚未定位其生产者调用栈（r37b 的 `stack=` 未命中）；也尚不确定在协议上应归入 Encounter 初始化/基线还是一个新的操作。
- 旧未覆盖项：Running-at-cleanup（r37 两轮 `finish_keep_running=0`）、反制（`countered_start=0`）、`CheckIsValid=false` 的 Resolve（`resolver_skipped=0`；只有 1 个 `CommandIntentionTriggered` 的 inferred）、GameOver 清队、真正嵌套帧、Spawn/AutoPlay、>20s 未关帧（`stale_frame_warning=0`）。

## r37 结论

- **OperationScope 影子追踪可行**：对象身份 + 入队/派发上下文把"Finish 后遗物 HP 事件"完整地归回原出牌 Scope（14 个 B 端 Scope 实证，含 `#S44` 全链），`Finish` 只关 Frame、Scope 直到所有后代命令/Trigger/writer/pendingSend 清零才关闭。
- **`unscoped_shared_write` 机制按预期工作**：新战斗初始化的 4 条 HP 写入没有被按时间归到上一张牌。
- **仍不冻结协议边界、不做正式 ResolutionGroup/Ticket**：Scope 的关闭条件目前只是诊断；unscoped 写入说明还存在不属于任何命令/Trigger 的共享写者，需要先定位并入模；远端 ACK 仍属之后的 Commit ACK 屏障。下一步 r38：优先用带调用栈的 unscoped 证据定位"命令外初始化写"的生产者，再决定它归入 Encounter 基线/初始化还是新的操作 Scope；随后补 Running-at-cleanup、反制、GameOver、嵌套与遗物孙命令样本。

---

# 第六次诊断（r38，2027-01-02 00:10–00:27）：异步因果边界、显式终态分类、诊断映射生命周期

**目的**：按 GPT 对 r37 的复审，验证并修正四件事：A) `_executingCommand` 作为全局执行上下文，在命令 await 期间是否会把无关异步回调的 HP 写入误归入该命令的 Scope；B) Trigger 栈结束的身份核对与异常收尾；C) `InferRemovedCommands` 的终态分类（明确跳过 / 清队确认丢弃 / 其它未知移除）；D) 诊断对象映射长期持有。并定位 `unscoped_shared_write` 的生产者。仍只做诊断，不改同步、不申请 Ticket、不做正式 ResolutionGroup。
**最终构建**：插件 `63A8909C2607BF7018343FB76E037D8B55E73F6A945D4E7801349D50E45D8A1A`（896,000 B；**59 个挂点** = 18 个固定挂点 + 41 个 `ICommand.CheckIsValid` 覆写 Postfix）；Core `FB98BE83…` 未变；79 tests passed。
**四轮运行（2 人 LAN 双开，`DICE_COOP_RESOLUTION_TRACE=1`；SAVE_TAG 见下）**：
- **r38a** `A01DBF54…`（894,464 B；已有墓碑、CheckIsValid 记录、Finalizer、映射统计，尚无 remoteControl 排除）：插件 00:10:49–00:15:56，A/B 各 3 场胜利。归档 `build/incoming/fullauto-0.4.6.36-20270102-0010-r38-first/`（`A-host.log` 1,937,973 B SHA `DA6FD6ED…`；`B-client.log` 2,400,316 B SHA `622D4E79…`）。
- **r38b** `24B5C69E…`（895,488 B；加入调用栈来源分类与 `origin=remoteControl` 排除）：00:16:17–00:20:17，A/B 各 3 场胜利。归档 `...-20270102-0016-r38-final/`（A 1,540,261 B SHA `454E4813…`；B 2,036,287 B SHA `6EBF95BA…`）。
- **r38c** `C8CFF54E…`（896,000 B；只把 `completed_late` 归入 CommandsCompleted 统计）：00:21:45–00:24，各 3 场胜利。归档 `...-20270102-0021-r38-verify/`（A 1,027,299 B；B 1,096,408 B）。
- **r38d（最终构建）** `63A8909C…`（896,000 B；`exec=null` 时也采集来源/调用栈）：00:24:56–00:27:21，各 3 场胜利。归档 `...-20270102-0024-r38-final/`（`A-host.log` 869,312 B SHA `81AD2091…`；`B-client.log` 953,824 B SHA `A69D8076…`）。
**环境**：`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`；r38a=`R38A/R38B`、r38b=`R38C/R38D`、r38c=`R38E/R38F`、r38d=`R38G/R38H`。A 跑前临时 LAN、跑完已还原 Steam/GameAppId；均正常关闭、无残留进程。**主证据为 r38b（remoteControl 误归/排除、unscoped 定位）与 r38d（最终构建复核）。**

## r38 实现（只诊断）

- **A. 异步因果边界**（`ResolutionTrace.Scope.cs` 的 `CurrentScopeForHp(out origin, out stackHint)`、`ClassifyOrigin`、`StackHint`）：
  - 归属优先级不变：当前 Trigger 栈顶的 Scope → 否则正在执行且已登记命令的 Scope → 否则无 Scope（unscoped）。
  - r38 在采用"执行中命令"之前，先取调用栈并分类 `origin`：`remoteControl`（栈含 `CoopRuntime.ExecuteControlBody / ApplyControlOrdered / OnRemoteControl`）、`subcommand`（`PlayerCommandHandler.ExecuteNewSubCommand` / `ResolveSubCommand`）、`commandExec`、`unityUpdate`、`trigger`、`other`、`none`。
  - **`origin=remoteControl` 时不再返回执行中命令的 Scope**（返回 null）→ 该 HP 写入记为 `unscoped_shared_write ... origin=remoteControl note=remote_control_apply_during_local_command(非本地命令因果)`。即：远端 Control 消息的本地应用只是"远端写入的本地落地"，与正在 await 的本地命令没有因果关系。
  - `hp_writer_open` 在无 Trigger 上下文时附 `origin=… viaExec=… stack=…`；`unscoped_shared_write` 附 `origin` 与 `stack`；`hp_event_produced` 附 `origin`。StackHint 深度 6→10 帧（跳过 ResolutionTrace/EnemySync/Sync/GameActionExecutor/EnemyHpSetSync/DamageEvents 自身帧）。
- **B. Trigger 栈身份核对 + 异常收尾**（`ResolutionTrace.Scope.cs` 的 `OnTriggerBegin/OnTriggerEnd/OnTriggerAborted/AbandonTrigger`，`ResolutionTrace.cs` 的 `TriggerFinalizer`）：
  - `TrigRec.Trigger` 保存 Trigger 对象引用；`OnTriggerEnd(trig)` 在栈中查找 `ReferenceEquals(Trigger, trig)` 的记录，**不再盲弹栈顶**。找不到 → `trigger_end_unknown`（不弹任何记录）；不在栈顶 → 把压在其上的孤立记录按异常收尾（`trigger_abandoned reason=out_of_order_end_of_other_trigger`）并记 `trigger_end_out_of_order`；已收尾 → `trigger_end_duplicate`。
  - `AddTrigger` 的 Harmony patch 增加 **Finalizer**（固定挂点 +1）：回调抛异常时 Postfix 不会执行，Finalizer 记 `trigger_dispatch_exception`，`OnTriggerAborted` 收尾该 Trigger 及其上记录并释放 `PendingTriggers`（不吞异常，原样返回）。
- **C. 显式终态分类**（`ResolutionTrace.cs` Install 的通用 CheckIsValid Postfix，见 `AnyCheckValidPostfix`；`ResolutionTrace.Scope.cs` 的 `InferRemovedCommands` / `OnCleanupScopes` / `TryCloseScope`）：
  - Install 时对游戏中**所有实现 `ICommand` 的具体类型**中"声明了 `CheckIsValid` 覆写"的方法挂 Postfix（本次 41 个），每次 CheckIsValid 记录 `_lastCheckCommand = __instance`、`_lastCheckResult = __result`、时间；`CommandResolveCard` 由已有的 `CheckValidPostfix` 同样记录；`LogManager.AddLogByCommandEnd(isStart=true)` 时清除，避免旧记录被误用。
  - `CommandFinished` 无 Log 身份时：`InferRemovedCommands` 列出"已不在 CommandQueue 且非 `_executingCommand`"的登记命令——
    * 仅"与 `_lastCheckCommand` 同一对象且 `_lastCheckResult == false`"→ **`skipped_invalid`**（明确由 CheckIsValid=false 跳过）；
    * 其余 → **`unknown_removal`**（未知终态，不是正常跳过），`Scope.UnknownTerminals++`。
  - 清队 `OnCleanupScopes(handler, attempt)` 用 `CleanupPrefix` 新增的 `QueueSnapshot`（清队前完整队列成员）：Prefix 时在队列、清队后已不在且非执行中 → **`cleanup_dropped`**；清队前就不在队列 → **`unknown_removal`**。
  - `OnCommandTerminal` 分别计数：`CommandsCompleted`（`completed` 与 `completed_late`）、`SkippedInvalid`、`CommandsCancelled`（`cleanup_dropped` 等已确认取消）、`UnknownTerminals`。
  - `TryCloseScope` 的关闭条件增加 **`UnknownTerminals == 0`**（fail-closed）：否则 `scope_close_blocked reason=unknownTerminal`，不报 close_ready；`PendingHpSend>0` 的严格阻塞保持（`scope_close_blocked reason=pendingHpSend`，不按时间放行）。
- **D. 诊断对象映射生命周期**（`ResolutionTrace.cs` 的墓碑/摘要、`ResolutionTrace.Scope.cs` 的清理与统计）：
  - `_cmdRegs`：命令一旦终态立即 `Remove`，转入有上限 **128** 的 `_cmdTombstones`（HashSet+Queue FIFO 淘汰；只用于重复入队/重复终态识别）；同一命令对象重新入队时先移出墓碑再重新登记。
  - 帧关闭时 `RetireFrameIdentities` 把 Finish/Resolve 从 `_finishToFrame`/`_resolveToFrame` 移入 `_finishTombs`/`_resolveTombs`（上限各 **128**，FIFO；只存 `FrameId/Parent/ScopeId/Card/Encounter/Source/Terminal/ClosedAt`，不存对象），并清空 `Frame.Finish/Resolve/Card`；`_closed` 的 Frame 历史改为 `_closedSummaries`（轻量摘要，上限 64）。
  - 删除 `_triggerRegs`（r37 里只写不读）——活动 Trigger 记录只在 `_triggerStack`。
  - Scope：`TryCloseScope` 冻结时 `TeardownClosedScope` 清 `RootObj/Live`；任何 Scope 当 `PendingCommands==0 && Live.Count==0` 时清 `RootObj`（包括被 unknown 阻塞、永不 close 的菜单 Scope）；`_closedScopes` 上限 64。
  - 新增 `MapStats(now)`：每 5 秒 `trace_map_stats`，`scope_close_ready` 里也附 `maps cmdRegs=… cmdTombs=… finishMap=… resolveMap=… finishTombs=… resolveTombs=… trigStack=… writers=… hpScopes=… liveScopes=… closedScopes=… openFrames=… closedFrames=… staleScopes=…`；`scope_stale_warning` 对 >60s 仍开放的 Scope 每 120s 提醒（只提醒、不删除不关闭）。
  - 迟到/矛盾事件的墓碑识别：`finish_complete_contradiction`、`resolver_complete_after_close`、`finish_execute_start_after_terminal`、`countered_after_close`。

## 实测结果（r38b，`24B5C69E…`）

| 事件/指标 | A(host) | B(client) |
|---|---|---|
| execute_start | 21 | 48 |
| finish_complete / finish_cancelled | 19 / 2 | 47 / 1 |
| win_entered | 3 | 3 |
| cleanup_begin / cleanup_confirmed | 3 / 3 | 3 / 3 |
| scope_begin / scope_close_ready / scope_close_blocked | 109 / 106 / 3 | 164 / 161 / 3 |
| cmd_enqueue / cmd_terminal | 479 / 479 | 647 / 647 |
| cmd_terminal_cleanup | 8 | 7 |
| trigger_begin / trigger_end | 711 / 711 | 861 / 861 |
| hp_writer_open（origin 分布） | 46（subcommand 34、other 12） | 66（subcommand 40、other 14、remoteControl 12） |
| hp_event_produced / hp_event_sent | 27 / 27 | 31 / 43（31 有 Scope + 12 unscoped） |
| unscoped_shared_write | 0 | 12（全部 origin=remoteControl） |

- **映射有界**（r38b `trace_map_stats`）：A `cmdRegs` 0–5（末 0）、B 0–6（末 0）；`cmdTombs` 均达到上限 **128** 后不再增长；`finishMap/resolveMap` 0–1；`liveScopes` 0–4（末 3）；`closedScopes` 从 0 增到上限 **64**。存活对象只剩活动命令/Trigger/Frame/writer 与下面 3 个 unknown 菜单 Scope（已清 RootObj）。
- **末尾未关闭 Scope**：A/B 都恰好是 3 个：`#S1 CommandPlot`、`#S2 CommandSceneTransitAnimation`、`#S3 CommandSpecialAction`（`unknownTerminals=1` → `scope_close_blocked reason=unknownTerminal`，每 120s `scope_stale_warning`；r38b 各 6 次）。原因：这些早期菜单/非战斗命令走 `PlayerCommandHandler.ExecuteCommandNotInGame()`：Execute 后只 `CommandQueue.Remove`，**既不调用 `LogManager.AddLogByCommandEnd` 也不调用 `CommandFinished`**，追踪器观察不到它们的结束。清队时它们 `inQueueAtPrefix=0` → 按 r38 规则归 `unknown_removal`（不是 `skipped_invalid`、不是 `cleanup_dropped`）。这是有意的 fail-closed，不是追踪器泄漏；`liveScopes` 恒 ≤4。
- **`cmd_terminal_inferred=0`**（r38b 没有"CheckIsValid=false 且无 Log 身份"的样本）；`cleanup_dropped` 正常出现（如 CommandCardFinish、CommandEnemyDeath）。`cmd_enqueue_rejected` B 48（A 0，与 r37 同因：`isStopReceiveNewCommand` 拒绝入队）。
- **`resolver_complete_after_close`**：r38b A 2 / B 1（r38a A1/B1；r38c A2/B1；r38d A1/B3）。这是**击杀/清队时序**：Resolve 命令仍在执行时，战斗收尾已调用 `BattleOverResolveAndCleanAllCommand` 把它排队的 Finish 取消并关闭了帧；随后 Resolve 自己的 Execute 正常返回，`CommandFinished` 到达时其 Resolve 对象已在墓碑里 → 记 `resolver_complete_after_close`（不改帧）。r38c 起把 `completed_late` 计入 `CommandsCompleted`（命令本身确实正常返回）。不是错配。
- 其它异常（r38b、r38d 均 0）：`trigger_end_unknown`、`trigger_end_out_of_order`、`trigger_end_unmatched`、`trigger_abandoned`、`trigger_dispatch_exception`、`finish_complete_contradiction`、`finish_execute_start_after_terminal`、`countered_after_close`、`cmd_terminal_after_retire`、`cmd_terminal_unregistered`、`hp_writer_close_unmatched`、`cleanup_error`、`scope_activity_after_close`。

## A. 异步因果：确认存在 misattribution，并已修正

- **r38a（未排除 remoteControl 的构建）**：B 端 `hp_writer_open` 中有 **18 条**调用栈为 `CoopRuntime.ExecuteControlBody → …Invoke → RNumber.SetNumberRegular` 的写入，却在 `_executingCommand` 非空时以 `viaExec=1` 归给了执行中的命令：`CommandStartBattlePhase ×12`、`CommandTriggeredRelic ×4`、`CommandCardEffectNoCast ×2`。例（t=26.281）：
  ```
  hp_writer_open w=1 source=set scope=#S16 exec=CommandStartBattlePhase viaExec=1
    stack=RNumber.DMD<RollNumber.RNumber::SetNumberRegular><-RuntimeMethodInfo.InternalInvoke<-...<-CoopRuntime.ExecuteControlBody<-CoopRuntime.ApplyControlOrdered
  ```
  这直接回答 GPT 的问题 A：**命令 await 期间确实存在与它无因果关系的回调写 HP**，仅凭 `_executingCommand` 会误归因。
- **r38b（最终规则，`24B5C69E…`）**：B 端 12 条 remoteControl writer 全部不再归入命令 Scope，成为 `unscoped_shared_write origin=remoteControl`（即使 `exec=CommandStartBattlePhase` 或 `CommandTriggeredRelic` 非空）；例（t=20.457 与 t=47.709）：
  ```
  unscoped_shared_write he=1 kind=set exec=CommandStartBattlePhase origin=remoteControl
    note=remote_control_apply_during_local_command(非本地命令因果)
    stack=RNumber...SetNumberRegular<-...<-CoopRuntime.ExecuteControlBody<-CoopRuntime.ApplyControlOrdered<-CoopRuntime.OnRemoteControl<-...<-CoopSession.OnPacket
  ```
  而正常来源保持归属：r38b writer_open 中 A `subcommand 34 / other 12`、B `subcommand 40 / other 14`。
  - `subcommand` 栈例：`Character.DMD<TakeDamage> ← <DealDamage>d__1.MoveNext ← … ← <ExecuteNewSubCommand>d__21.MoveNext`（SubCommand 链，属于当前命令的结算）。
  - `other` 栈例：`RNumber…SetRNumberByRNumberInfo ← <SetRNumberByInfoWithChaos>d__44.MoveNext ← … ← <SubmitChangeRNumber>d__61.MoveNext ← AsyncVoidMethodBuilder.Start ← RollNumberMa…`（async void 提交的改数；本轮均在执行中命令存活期间发生，故仍随执行中命令归属；若晚于命令结束才发生，它将落到 unscoped 或新的根 Trigger Scope，不会被猜给旧 Scope）。
- r38d（最终构建 `63A8909C…`）复核：B `unscoped_shared_write` 11 条全部 `origin=remoteControl`，`exec` 可为空也可为 `CommandStartBattlePhase`；A 0 条；writer_open 中 A `subcommand 12 / other 10`、B `remoteControl 11 / subcommand 8 / other 12`；两端各 3 场胜利、0 状态不一致。

## B. unscoped_shared_write 的生产者定位（P0）

- r38a B 的 6 条、r38b B 的 12 条、r38d B 的 11 条 unscoped 写入，调用栈全部是：
  ```
  RNumber.DMD<RollNumber.RNumber::SetNumberRegular>
   ← RuntimeMethodInfo.InternalInvoke ← RuntimeMethodInfo.Invoke ← MethodBase.Invoke
   ← CoopRuntime.ExecuteControlBody ← CoopRuntime.ApplyControlOrdered ← CoopRuntime.OnRemoteControl ← … ← CoopSession.OnPacket
  ```
- 与游戏/插件日志逐条对照：这些写入与 `[敌人] 本机把怪 1 第 1 段血设成 8/16（怪总 30/60），广播设置指令，序=…`、`…第 2 段血设成 20/20…`，以及紧随的 `[难度] 已应用房主第 4 轮难度包：怪 2 只，指纹=1:16,20,24/60;2:16,20,24/60` 同一时刻发生；r38a 中同样对应 `[难度] 已应用房主第 2 轮难度包…`。
- 源码定位：`EnemySync.ApplyScalePayload`（`EnemyScaleAction`，即房主下发的"组队难度包"）在客户端由 `EnemySync.ApplyScale` 从 `GameActionExecutor` 的 Control 分支调用；其中 `ScaleSections(enemy, curBefore, oldMax, want)` / `SetSectionValue` 经 `_rnSetRegular.Invoke` 调 `RNumber.SetNumberRegular` 写入各段。该路径只设 `_applying = true`，**没有** `SuppressHpEvents(true)`（与 `ApplyHpDeltaBatchArray` 不同），`ScaleSections/SetSectionValue` 也不先把新值登记进 `_hpSeen` → `EnemySync.OnNumberWritten` 的 `if (HpEventsSuppressed) return;` 拦不住 → `EmitHpSet` 把刚缩放后的各段当前值当作新的 HP 设值经 `Sync.Send(new EnemyHpSetAction…)` 广播（`hp_set_sent he=…`）。
- **结论**：`unscoped_shared_write` 不是游戏的新战斗初始化，也不是上一张牌的触发链；它是**我们自己的难度缩放应用（Encounter 开战准备）在 Control 接收回调里写 HP，触发了二次 HP 设值事件**。按 GPT 的三层边界建议，它应归入 **EncounterBaseline / Encounter Entering**（难度缩放属于开战准备），不应归入上一个 OperationScope，也不应按时间归给上一张牌。r38 已在诊断上通过 `origin=remoteControl` 把它从执行中命令的 Scope 中排除并标 unscoped。
- 备注（不在 r38 改，因为会改变同步行为）：若要消除这条二次广播，可在 `ApplyScalePayload` 写血段参照 `ApplyHpDeltaBatchArray` 加 `SuppressHpEvents(true)` 并在写前更新 `_hpSeen`；需单独评估对远端 HP 同步/回执的影响。正式协议应把难度缩放放进 Encounter 基线/初始化事务，而不是靠 HP set 事件表达。

## C. 终态分类结果

- 两轮均为：`skipped_invalid` 无样本（`cmd_terminal_inferred=0`）；`cleanup_dropped` 正常（被清队的 Finish、EnemyDeath 等，`inQueueAtPrefix=1`）；`unknown_removal` 仅来自 3 个菜单命令（`CommandPlot`、`CommandSceneTransitAnimation`、`CommandSpecialAction`，`ExecuteCommandNotInGame` 路径），`inQueueAtPrefix=0`。`UnknownTerminals` 门使这 3 个 Scope 不报 close_ready（`scope_close_blocked reason=unknownTerminal`）并周期 `scope_stale_warning`（r38b 两端各 6 次；r38d 两端各 3 次），直到进程关闭。这正是 GPT 要求的"第三种保留为未知终态，而不自动解释成正常跳过"。

## D. 映射生命周期结果

- 见上"映射有界"：`cmdRegs` 末 0–6、`cmdTombs` 封顶 128、`finishMap/resolveMap` ≤1、`finishTombs/resolveTombs` 随帧数增长到封顶后淘汰、`liveScopes` 最多 4（含 3 个 unknown 菜单 Scope）、`closedScopes` 封顶 64；`_triggerRegs` 已删除；`Frame` 关闭后清空 Finish/Resolve/Card 引用。对象不被长期强引用的设计已按 GPT 建议落地，并通过 47 次（r38b A）映射快照观测。

## 残留 / 未覆盖

- **联机旧账未解决**：r38b A 出现 **7 次状态不一致、3 次状态分叉**（例 00:18:00 @#9：本地 `敌=1:22/60,2:24/40` vs 对方 `敌=1:22/60,2:40/40`；00:18:47/49 @#27/#28 连续 2 次后分叉）；B 0；r38a A 1 次不一致、0 分叉；r38c、r38d 两端均 0。仍是 r28–r31 的 HP/校验时点残余，与只读诊断无关。与 GPT 判断一致：事务边界进展不代表旧 HP 时序问题已解决。
- **未覆盖**：Running-at-cleanup（`finish_keep_running=0`）、反制（`countered_start=0`）、`resolver_complete_no_finish=0`、GameOver 清队（`gameover_cleanup=0`）、真正嵌套帧、Spawn/AutoPlay、遗物→Trigger→孙命令（r38 仍 0）、>20s 未关帧（`stale_frame_warning=0`）；Trigger 异常路径（`trigger_dispatch_exception`/`trigger_abandoned` 均 0，机制未在实机异常中触发）；`skipped_invalid` 无样本。
- **结论**：r38 完成 GPT 的 P0 验证与修正——异步因果边界（remoteControl 误归）已确认并修正；unscoped 写者定位到 `EnemySync.ApplyScalePayload`（难度缩放，属 Encounter 开战准备）；终态三分类与未知终态 fail-closed 已生效；诊断映射有界化已落地。**仍不冻结协议边界、不做正式 ResolutionGroup**。下一步：先按 GPT 的三层边界定义 EncounterBaseline（含难度缩放）/ OperationScope / EnemyPhaseScope，再开始 `ResolutionGroup` Shadow 收集器；同时补 Running-at-cleanup、反制、GameOver、嵌套、遗物孙命令、Trigger 异常路径样本。

---

# 第七次诊断（r39，2027-01-02 03:21–03:36）：origin 提前、async void 生命周期、EncounterBaseline 影子边界

**目的**：按 GPT 对 r38 的复审，修三件事并建三层边界：① `CurrentScopeForHp` 先分类 origin 再做任何继承（`remoteControl` 不得继承 Trigger/Command）；`other`/`unityUpdate` 不再默认继承执行中命令；② 给 async void 路径加显式生命周期登记（调用点登记 → 恢复沿用 → 完成/异常释放；Scope 关闭要等 `PendingAsyncVoids==0`）；③ 在 `ApplyScalePayload` 这个明确入口建立 `EncounterBaseline` 影子上下文，把难度缩放和 OperationScope/unscoped 彻底分开。仍只诊断，不改同步/发送/时序。
**最终构建**：插件 `86382998D522F92C6EAE9CF90AA490E98AF07F6A11B17B066F20397E433D2EA9`（908,288 B；**163 个挂点** = r38 的 59 + 34 个 async void 状态机 `MoveNext` 前缀/后缀（68）+ 34 个 async void 调用点前缀 + 2 个 `AsyncVoidMethodBuilder.SetResult/SetException` 前缀）；Core `FB98BE83…` 未变；79 tests passed。
**运行**：最终构建 r39final，A 03:31:40 / B 03:31:56 启动、03:36:07 两端关闭（约 4.5 分钟，A/B 各 4 场胜利）。归档 `build/incoming/fullauto-0.4.6.36-20270102-0331-r39-final/`（`A-host.log` 1,913,744 B SHA `5ADCC16C…`；`B-client.log` 2,251,650 B SHA `64479C4F…`）。
**前期试验**：r39first `DF94F096…`（906,240 B；origin 规则+Baseline 已生效、async 尚未成功挂上）归档 `...-20270102-0321-r39-first/`；r39second `F10194A3…` 归档 `...-20270102-0324-r39-second/`；之后确认 HarmonyX 对值类型 `MoveNext` 的 `__instance` 注入会报 `IL Compile Error`，改用"类型级 MoveNext 前后缀 + 调用点前缀 + builder 前缀"方案（见下）。
**环境**：同 r38（`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`）；SAVE_TAG R39A..R39J；A 跑前临时 LAN、跑完已还原 Steam/GameAppId；无残留进程。

## r39 实现

- **A. origin 提前与收紧**（`CurrentScopeForHp(out origin, out stackHint, out baseline)`；`ClassifyOrigin`；`IsIdentifiedCommandChain`）：
  - 归属顺序：① 显式 `EncounterBaseline` 上下文 → baseline；② 先取调用栈分类 origin；`origin=remoteControl` → **立即 unscoped**（不再先看 Trigger/async/命令）；③ async void 恢复上下文（`_asyncStack` 栈顶 Lease 的 Scope，可为 null → 保持 unscoped）；④ Trigger 同步派发栈顶；⑤ 仅当 origin 属于**已识别的本地命令执行链**（`subcommand` / `commandExec` / 调用栈里出现当前执行命令自己的 `<Execute>d__` 状态机续体 `<ExecType>/<...>d__`）才继承 `_executingCommand` 的 Scope；`other` / `unityUpdate` / `none` 一律不继承（→ `unscoped_shared_write`，note 区分 `unrecognized_origin` / `unity_update_callback` 等）。
  - `ClassifyOrigin` 修正：用 `<ExecuteNewSubCommand>d__`、`.ResolveSubCommand` 识别 subcommand，用 `<ExecuteNewCommand>d__` 识别命令循环（r38 的 `PlayerCommandHandler.ExecuteNewCommand` 字符串匹配因嵌套类型名从未命中）；`StackHint` 对编译器生成状态机带出 `声明类/状态机名`（如 `CommandResolveCard/<Execute>d__…`）。
- **B. async void 生命周期登记**：
  - 扫描游戏程序集：`<>t__builder` 字段类型名含 `AsyncVoid` 的嵌套状态机共 **34** 个（另有 3 个属于 `PlayerCommandHandler` 的命令驱动循环 `ExecuteNewCommand/ExecuteNewSubCommand/ExecuteCommandNotInGame`，被排除——它们是命令执行器本身，不是"某条命令的后代异步工作"；扫描到的其他 445 个 builder 字段是 `AsyncUniTaskMethodBuilder`，本轮不跟踪）。
  - **调用点**：解析状态机名 `<Method>d__N` → 在原 async void 方法上挂前缀 `AsyncVoidCallsitePrefix`（34/34 成功）：`CreateAsyncLeaseForType` 在**调用者同步上下文**里按 `CurrentScopeForAsyncVoidStart` 登记 Lease（优先父 async void → Trigger → 已识别命令链 → 否则 unscoped），`scope.PendingAsyncVoids++`，发 `async_void_begin av=#A… sm=… scope=… startOrigin=…`。
  - **恢复**：值类型状态机的 `MoveNext` 不能带 `__instance` 注入（HarmonyX 报 `IL Compile Error`；已离线/实机确认），所以挂**类型级** Prefix/Postfix（`MethodBase __originalMethod`）：prefix 取该状态机类型最近登记未结束的 Lease 压入 `_asyncStack`，postfix 弹栈。期间 `CurrentScopeForHp` / `OnTriggerBegin` / `EnqueuePostfix` 都把 `_asyncStack` 作为比 `_executingCommand` 更具体的因果上下文（async 续体里派发的 Trigger、入队的命令继承 Lease 的 Scope；若 Lease 的 Scope 为 null，则开新的根 Scope 或标 unscoped，**不会**猜给正在执行的命令）。
  - **释放**：`AsyncVoidMethodBuilder.SetResult()` / `SetException(Exception)` 前缀（类型级，不注入 __instance）→ `CloseTopAsyncLeaseFromBuilder`：先校验调用栈里出现栈顶 Lease 的状态机名（防止未登记的 async void 完成把外层 Lease 误关），然后 `CloseAsyncLease(why=completed/exception)`，`PendingAsyncVoids--`，`TryCloseScope`。
  - **Scope 关闭门**：`TryCloseScope` 增加 `PendingAsyncVoids==0`；否则 `scope_close_blocked reason=pendingAsyncVoid pendingAsyncVoids=N`（不按时间放行），等 async void 完成后再 `scope_close_ready why=async_void_end:<why>`。
- **C. EncounterBaseline 影子上下文**：
  - `NoteBaselineBegin/End`（`BaselineScope`：id `#B…`、kind、detail、hpProduced/hpSent/writersOpened/activeWriters/pendingHpSend；`baseline_begin`/`baseline_end`/`baseline_close_blocked`/`baseline_end_out_of_order`）。
  - **唯一显式入口**：`EnemySync.ApplyScalePayload`（房主难度包 `EnemyScaleAction`，round/node/mult 写入 detail）——在 `_applying = true` 前 `NoteBaselineBegin("EnemyScale", …)`，在既有 `finally` 里 `NoteBaselineEnd(…, "apply_done")`。只加诊断调用，不改写入/广播/回执。**不是**把所有远端 Control HP 写入都当 Baseline（`remoteControl` 只是传输来源；由 origin 分类统一排除，只有这个明确入口进 baseline）。
  - Baseline 生效时，HP writer / HP 事件归 baseline 计数（`writer_open`/`hp_event_produced` 带 `baseline=#B…`，`hp_event_sent` 递减 baseline 计数），不进任何 OperationScope，也不标 unscoped；`baseline_end` 带 `activeWriters/pendingHpSend`（>0 时 `baseline_close_blocked`）。
- **D. 三层模型**：`OpScope.Layer`：默认 `Operation`；根命令为 `CommandIntentionFulfill / CommandIntentionTriggered / CommandEnemyDeath` 时标 `EnemyPhase`（暂为层标签，生命周期沿用同一诊断条件；未另建独立 EnemyPhase 状态机）；`EncounterBaseline` 用独立 `BaselineScope` 对象与栈，与 OperationScope 完全分开。`scope_begin`/`scope_close_ready` 输出 `layer=`。
- 其它：`MapStats` 增加 `asyncStack/asyncLeases/baselineStack/hpBaselines`；`scope_stale_warning` 带 `pendingAsync`；新增 `CountAsyncLeases()`。只读诊断，不改同步/发送；`DamageEvents.cs`/`GameAdapterBridge.cs`/`DiceCoopPlugin.cs` 本轮无改动；`EnemySync.cs` 仅 `ApplyScalePayload` 加两处诊断调用。

## r39final 实测计数

| 事件/指标 | A(host) | B(client) |
|---|---|---|
| execute_start | 31 | 43 |
| finish_complete / finish_cancelled | 29 / 2 | 41 / 2 |
| win_entered | 4 | 4 |
| scope_begin / scope_close_ready | 189 / 186 | 247 / 244 |
| 末尾未关闭 Scope | `#S1 CommandPlot`、`#S2 CommandSceneTransitAnimation`、`#S3 CommandSpecialAction`（3 个 unknownTerminal，同 r38） | 同左 |
| scope_close_blocked（事件数/原因） | 6：`pendingAsyncVoid×3`（后由 async 结束关闭）、`unknownTerminal×3` | 9：`pendingAsyncVoid×6`、`unknownTerminal×3` |
| `scope_close_ready why=async_void_end` | 3 | 5 |
| scope_stale_warning | 6（3 个 unknown 菜单 Scope × 2） | 6 |
| async_void_begin / end | 190 / 190 | 171 / 170（关闭时 1 个 pending：`#A171 NumberPopOff/<PopOffAndDie>d__3`，scope=unscoped、startOrigin=idle:other，不阻塞任何 Scope） |
| baseline_begin / end | 0 | 5（`#B1..#B5`，EnemyScale round 1–5；每次 end：`activeWriters=0、pendingHpSend=0`，hpProduced=2/4/5/4/6） |
| hp_writer_open origin 分布 | asyncVoid 9、subcommand 33、other 8 | baseline 21、asyncVoid 10、subcommand 36、other 4 |
| hp_event_produced（scoped+baseline） / unscoped | 16 / 13 | 39 / 12 |
| hp_event_sent | 29（=16+13） | 51（=39+12） |
| unscoped_shared_write origin 分布 | asyncVoid 9、other 4 | asyncVoid 10、other 2 |
| 状态不一致 / 状态分叉 | 1 / 0 | 0 / 0 |

- 异常均 0（`async_void_error/exception`、`baseline_end_out_of_order`、`baseline_close_blocked`、`scope_activity_after_close`、`cleanup_error`、`finish_complete_contradiction`、`trigger_end_unknown/out_of_order`、`trigger_abandoned/dispatch_exception`）。
- `resolver_complete_after_close`：r39 未单独统计（与 r38 同义：击杀清队时 Resolve 尚在执行、其排队 Finish 已取消、帧先关；非错配）。

## 关键实证

### 1. async void Lease 正确阻止 Scope 过早关闭，并在完成时释放
- A `#S10 root=CommandGainGeneratedRelic`：t=27.156 `async_void_begin av=#A14 sm=RelicManager/<AddTriggeredRelicToPlayerVisual>d__34 scope=#S10 startOrigin=command exec=CommandGainGeneratedRelic`（`PendingAsyncVoids=1`）；t=27.190 Scope 其余条件已满足但 `scope_close_blocked … reason=pendingAsyncVoid pendingAsyncVoids=1 why=cmd_terminal:completed`；t=27.442 `async_void_end av=#A14 scope=#S10 why=completed … scopePendingAsync=0` → 同一时刻 `scope_close_ready #S10 … PendingAsyncVoids=0 … why=async_void_end`。
- B `#S89 root=CommandEndTurn`：被 `DialogueSystem/<ShowDialogue>d__8`（#A72，18ms）、`Character/<RemoveSpecialState>d__73`（#A76，401ms）等 Lease 拦住，直到最后一个结束后才关闭（`scope_close_ready … dur=5.672 … why=async_void_end`）；`#S103 root=CommandEndTurn` 同样（dur=5.367）。A `#S109 root=CommandCastCard(StoneAxe) dur=0.605 asyncVoids=2`。
- 结论：`RootCompleted && PendingCommands==0` 不代表没有异步后代；r39 的 `PendingAsyncVoids` 做到了"调用开始登记、恢复沿用、完成释放、Scope 等它"。

### 2. `other` / asyncVoid 不再继承执行中命令（GPT §2、§4）
- **B**：`unscoped_shared_write he=28 kind=deltaBatch exec=CommandResolveCard(Strike) origin=other trigDepth=0 asyncDepth=0 note=unrecognized_origin(未验证来源；不按 executing command 归属)`；栈 `Character.TakeDamage ← Damage/<DealDamage>d__1.MoveNext ← AsyncUniTask`2.Run ← AwaiterActions.Continuation ← UniTaskCompletionSourceCore.TrySetResult ← AsyncUniTask`2.SetResult ← Damage/<AdjustDamage>d__4.MoveNext …`。A 同类 `he=14`（exec=CommandResolveCard(StoneAxe)）。r38 这些会因 `_executingCommand` 非空被归给当前命令；r39 标 unscoped（`other` 未识别来源，不猜测）。**这是 r39 有意保留的"未验证来源"桶**：很可能属于当前命令的 UniTask 异步伤害链，但调用栈里看不到命令/driver，需后续把 UniTask 续体链纳入因果传播。
- **B**：`unscoped_shared_write he=3 kind=set exec=CommandTriggeredRelic origin=asyncVoid trigDepth=0 asyncDepth=1 note=no_causal_context`；栈 `RNumber…SetRNumberByNumberInfo ← … SetNumberInstructionRoll/<SubmitRNumberChange>d__1.MoveNext ← … RollNumberManager/<SubmitChangeRNumber>…`。对应 Lease：`async_void_begin sm=RollNumberManager/<SubmitChangeRNumber>d__61 scope=unscoped startOrigin=idle:other exec=CommandTriggeredRelic`——调用点处调用栈是 UniTask 续体（`other`），无法证明属于正在执行的 CommandTriggeredRelic，故 Lease 的 Scope 为 null；其续体里写 HP 一律 unscoped（即使 `_executingCommand` 非空）。r38 的 `other` viaExec 归属被 r39 显式撤销，符合 GPT "不要只因 `_executingCommand` 非空就归属"。
- A `asyncVoid` unscoped 9 + `other` 4；B `asyncVoid` 10 + `other` 2；两端 `remoteControl` unscoped 均为 **0**（难度缩放已全部进 baseline）。

### 3. EncounterBaseline：难度缩放 HP 写入归 baseline，而非 OperationScope / unscoped
- B 5 次 `baseline_begin kind=EnemyScale round=N node=… mult=2`（exec 分别为 CommandStartBattlePhase / CommandTriggeredRelic / CommandCardEffectNoCast / -，origin 均为 remoteControl）→ `baseline_end … hpProduced=2/4/5/4/6 hpSent 相同 writersOpened 相同 activeWriters=0 pendingHpSend=0 why=apply_done`。对应 `hp_writer_open … baseline=#B… origin=baseline`、`hp_event_produced … baseline=#B…`；**不再**出现 r38 的 `unscoped origin=remoteControl`，也不再归给当时正在执行命令的 Scope。A 无难度包（host），baseline=0。
- 说明：`remoteControl` 只是传输来源；r39 的 baseline 只来自 `ApplyScalePayload` 的显式 `NoteBaselineBegin`，不是按 origin 泛化。`CurrentScopeForHp` 新顺序里 baseline 优先于 origin 分类（否则 remoteControl 会被排除出 baseline）；r39 样本中所有 remoteControl HP 写入都在 baseline 内，未出现"remoteControl 在 Trigger 栈非空时"的单独反例——顺序在代码上已保证，但该分支未被样本直接验证。

### 4. Trigger / 映射 / 其它
- 映射：r39 末尾 A `cmdRegs=0、finishMap=0、resolveMap=0、trigStack=0、asyncStack=0、asyncLeases=0、baselineStack=0、writers=0、liveScopes=3、closedScopes=64、cmdTombs=128、finishTombs/resolveTombs=30`；B 相同量级（关前快照 `asyncLeases=1`，即上面那个 end 时的 pending）。映射有界化保持。
- 3 个菜单 unknown Scope（#S1/#S2/#S3）仍是 `unknown_removal` → 永不 close_ready、每 120s `scope_stale_warning`（r39 各 6 次）；`cmd_terminal_inferred=0`（无 skipped_invalid 样本）、`cleanup_dropped` 正常。
- `trigger_end_unknown/out_of_order/abandoned/dispatch_exception` 仍 0；`PendingTriggers` 等机制未在异常中触发。
- 残留联机：r39final A 1 次 `状态不一致`、0 分叉；B 0；仍是 r28–r31 的 HP/校验时点残余。
- 未覆盖：Running-at-cleanup、反制、GameOver 清队、真正嵌套帧、Spawn/AutoPlay、遗物→Trigger→孙命令、>20s 未关帧、`skipped_invalid`、Trigger 异常路径；`EnemyPhaseScope` 目前只是 `Layer` 标签（根为 `CommandIntentionFulfill/CommandIntentionTriggered/CommandEnemyDeath`），未做独立生命周期验证。

## r39 结论

- GPT 复审 §2/§4 的三项 P0 已落地并验证：origin 分类提前且只有已识别命令链继承命令 Scope（`other`/`unityUpdate` 不再继承）；async void 有显式 Lease 生命周期且 `PendingAsyncVoids` 真正拦住 Scope 过早关闭（A `#S10`、B `#S89/#S103` 实证）；`ApplyScalePayload` 进 `EncounterBaseline` 影子上下文（B 5 轮难度包、21 条 HP 写入全部归 baseline）。
- 新暴露的边界：`other`（UniTask 伤害续体）与 `asyncVoid` 中 Scope 为 null 的 `SubmitChangeRNumber` 写入现在是 unscoped——这是按 GPT "未验证来源不猜" 的保守结果；后续需把 **UniTask 异步链**的因果身份也传播起来（或对已知调用点做显式 Lease），而不是恢复 `_executingCommand` 推断。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**：三层模型（EncounterBaseline / OperationScope / EnemyPhaseScope 标签）已在诊断中建立；待运行更长样本、补齐 P1 覆盖，并解决 UniTask 链与 `other` 的因果归属后再进入 `ResolutionGroup` Shadow 阶段。

---

# 第八次诊断（r40，2027-01-02 20:26–20:45）：async void 重叠身份、UniTask 显式因果、choose-session 父链、难度缩放同步修复

**目的**：按 GPT 对 r39 的复审，做四件事：① 验证 async void 同类型重叠实例的身份模型（r39 的 LIFO 假设）；② 只对 `Damage.DealDamage` / `Damage.AdjustDamage` 建立显式 UniTask 因果登记（不挂 445 个 UniTask 状态机）；③ 确认 `SubmitChangeRNumber` 的父链；④ 作为**独立同步修复**解决 `ApplyScalePayload` 的二次 HP 广播。仍不做正式同步协议、不启动 Ticket、不做 ResolutionGroup。
**最终构建**：插件 `786952178F5FDC81CDF442992311D51F15516BA144F43A9A7D4C97090D9A2790`（917,504 B；**167 个挂点** = r39 的 163 + `Damage.DealDamage/AdjustDamage` 前缀 2 + `StartChangeNumberByChaosEffect` 前后缀 2）；Core `FB98BE83…` 未变；79 tests passed。
**运行（2 人 LAN 双开，`DICE_COOP_RESOLUTION_TRACE=1`）**：
- r40a `B88C69F7…`（916,480 B，首版：UniTask 显式 Lease + 重叠欠账模型，未含同步修复）：20:27:57–20:31 左右，A/B 各 2–3 胜；归档 `build/incoming/fullauto-0.4.6.36-20270102-2027-r40-first/`（A 1,207,954 B / B 1,300,951 B）。用于确认 `uniTask(ambiguous)` 误判与 `SubmitChangeRNumber` 未继承。
- r40b `8C9944DC…`（916,992 B，含同步修复与最内层 token 匹配、choose-session 修正）：20:32:22–20:35 左右；归档 `...-20270102-2032-r40-syncfix/`（A 1,095,860 B / B 1,152,789 B）。验证同步修复（B 4 轮难度包 `baseline_end hpProduced=0`）。
- r40c `4037031A…`（917,504 B，choose-session 终点改为 Submit 完成/下一次 session 开始）：20:37:25–20:40:22；归档 `...-20270102-2037-r40-final/`（A 1,352,663 B / B 1,458,729 B）。**SubmitChangeRNumber 继承 5/5（A）、6/6（B）**。
- r40d（最终）`78695217…`（917,504 B，修正重叠 batch-close 欠账时机）：20:42:20–20:45:07；归档 `...-20270102-2042-r40-verify/`（A 1,126,583 B SHA `A890C386…`；B 1,285,912 B SHA `076DFD07…`）。
- 环境同 r39（`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`）；SAVE_TAG R40A..R40J；A 跑前 LAN、跑完已还原 Steam/GameAppId；无残留进程。

## r40 实现

### 1. async void 同类型重叠（GPT §2）
- r39 的 LIFO 假设在 r39final 日志中已经出现同类型重叠：`OrbHolderForSubGame/<PutOrb>` 峰值 7、`EnemyIntentionBase/<Initialize>` 峰值 4、`NumberPopOff/<PopOffAndDie>` 峰值 4（近似从 begin/end 序列统计）。
- r40 在 `AsyncVoidMoveNextPrefix`：`pending==1` → 唯一可判定，压入该 Lease；`pending>1` → **不按 LIFO 猜**，压入"歧义占位"（`Scope=null, Ambiguous=true`）并记 `async_lease_ambiguous`；此时该续体里的 HP 写入一律 `unscoped_shared_write`。
- 完成侧 `OnAsyncVoidCompleted`：`pending<=1` → 唯一关闭；`pending>1` → 记"完成欠账"（`_asyncCompletionDebt[type]++`），欠账 < 存活数时不关闭任何 Lease（Scope 继续被 `PendingAsyncVoids` 拦住，fail-closed）；欠账 == 存活数 → 该类型全部完成，一次性关闭所有 Lease（`why=completed_batch`）。
- 实测：`async_lease_ambiguous` 在 r40a A 124 / B 88；r40c A 102 / B 74；r40d A 154 / B 113；`asyncPeak=7`、`asyncOverlapEvents` A 35 / B 31（r40d）。**重叠确实发生**；r39 的 LIFO 在这些重叠类型上确实会把 HP 写入或 Lease 释放归错——r40 改为不猜。
- 新发现并修正的边界：`OnAsyncVoidCompleted` 在栈顶是"歧义占位"时若提前 `return`，则欠账永远到不了 `pending`，Scope 被 `PendingAsyncVoids` 永久拦住（r40c B `#S129 CommandCastCard(Block)` 在 20:40 关闭时 `pendingAsyncVoids=1` 的实证）。r40d 修正为即使栈顶是占位也记欠账；最终 r40d 的 A/B 末尾只剩 3 个 unknown 菜单 Scope，无 `pendingAsyncVoid` 残留。
- 局限（如实记录）：HarmonyX 对值类型状态机的 `MoveNext` 无法注入 `__instance`（IL Compile Error），因此**重叠实例无法获得实例身份**；r40 的做法是"重叠即不归属、完成按类型批量收口"，不是真正解决了实例匹配，而是把不可判定部分明确标为 unscoped。

### 2. UniTask 显式因果登记（GPT §3）——只挂两处
- 不挂 445 个 UniTask 状态机；只在 `Damage.DealDamage` / `Damage.AdjustDamage` 两个调用点挂前缀：登记 `UniLease`（`kind=Damage.DealDamage/AdjustDamage`，`token=<DealDamage>d__ / <AdjustDamage>d__`，`scope` = 调用点当时的因果上下文：async void Lease → Trigger 栈 → 已识别命令链 → 否则 null）。
- **归属靠调用栈证明**：`CurrentScopeForHp` 新增 `MatchUniLeaseByStack(stackHint)`——只有栈里确实出现某个存活 Lease 的 `token` 才算命中（证明写入来自这条 UniTask 链）；嵌套时（DealDamage → AdjustDamage 栈里同时有两个 token）取**最内层**（栈中最早出现的 token）对应的 Lease，不是歧义；只有同一 token 命中多个 Lease 且 Scope 不同才判 `uniTask(ambiguous)`。
- Lease 在命令终态（`CloseUniLeasesForScope`）或 Scope 关闭时释放，**不参与关闭门**（只是归属标签）。
- 实测（r40d）：`unilease_begin/end` A 31/27、B 34/30（收尾时剩 4 个为正在进行的，非泄漏；`uniLeases=4` 见 last map）；`hp_writer_open` 中 `origin=uniTask:Damage` A 12 / B 30；`hp_event_produced` 中 `uniTask:Damage` A 12 / B 21；`unilease` 的 `startOrigin=command` 占绝大多数（A `DealDamage scope=#S76/#S72/#S58…`，B `#S80/#S84/#S79…`）。r40a 曾因 token 命中父级 `DealDamage` 产生 `uniTask(ambiguous)`（A 6 / B 10），r40b 改最内层后消失（r40c/r40d `uniAmbiguous=0`）。
- `AdjustDamage` 有少量 `scope=unscoped startOrigin=idle:other`（A 4 / B 4）：它由其它路径（非命令链）调用时没有因果上下文 → 保持 unscoped。

### 3. SubmitChangeRNumber 的 choose-session 父链（GPT §3）
- 游戏事实：`RollNumberManager.StartChangeNumberByChaosEffect` 是 `async UniTask`，由 `SubCommandChooseAndChangeRNumberChaos` / `EffectSpEffectEquilibration` 的 `await` 驱动；它内部 `new _chooseNumberTaskCompletionSource` 并 `await Task`；玩家选数完成时由 `ChosenARNumber`/`NumberSetterFinish` 触发 `async void SubmitChangeRNumber()`。因此 `SubmitChangeRNumber` 的父操作 = 正在 `await StartChangeNumberByChaosEffect` 的那条命令/Scope。
- 实现：`StartChangeNumberByChaosEffect` 前缀 `NoteChooseSessionBegin`（记录当前执行命令的 Scope 为 `#C…` session）；**注意 Postfix 在首次 await 返回时就触发，不能在那里关 session**（r40b 实证：关了之后 `SubmitChangeRNumber` 继承不到）。session 的终点改为：`SubmitChangeRNumber` 的 Lease 完成时关闭（`CloseAsyncLease` → `NoteChooseSessionEnd("submit_completed:…")`），或下一次 session 开始时收尾（`superseded_by_next_session`）。
- `CreateAsyncLeaseForType` 对 `RollNumberManager/<SubmitChangeRNumber>d__61` 调 `CurrentScopeForSubmitChangeRNumber`：`_chooseSessionActive && _chooseSessionScope != null` → 返回该 Scope（`origin=chooseSession#C…`）；否则退回常规起始上下文。
- 实测（r40c/r40d）：A `SubmitChangeRNumber` Lease 全部 `scope=#S… origin=chooseSession#C…`（r40d A 6/6、B 6/6）；`choose_session_end why=submit_completed` A 8 / B 9（r40c A 5 / B 6）。r40a（未修正前）全部 `scope=unscoped startOrigin=idle:other`——说明 r39 的"不猜"在修正前是正确的保守行为，r40 用明确的 choose-session 因果链取代了它，不是按时间重叠绑定。

### 4. 难度缩放二次 HP 广播的同步修复（GPT §4，独立于诊断）
- 问题（r38 定位）：`ApplyScalePayload → SetMaxHpOf → ScaleSections → SetSectionValue → RNumber.SetNumberRegular → OnNumberWritten → EmitHpSet` 再次广播 `EnemyHpSetAction`；`ApplyScalePayload` 只设 `_applying=true`，而 `OnNumberWritten` 检查的是 `HpEventsSuppressed`，拦不住。
- 修复（`EnemySync.cs`）：① `ApplyScalePayload` 在 `_applying=true` 处同时 `SuppressHpEvents(true)`，`finally` 里 `SuppressHpEvents(false)`；② `ScaleSections` 内部再兜底 `if (!HpEventsSuppressed) SuppressHpEvents(true)`（覆盖 `ScaleNewEnemiesCore` 等其它调用点），`finally` 恢复；③ `_hpSeen[enemyId+":"+i]` 改为**写入成功后**才更新（`SetSectionValue` 成功之后），不在写前登记，避免写入失败时留下错误缓存；`SetSectionValue` 本身是 try/catch 吞异常，所以以"写入返回后"为成功点；④ `ScaleSections` 需要 enemyId（`BattleIdOf(enemy)`）来更新 `_hpSeen`。
- 验证（r40b 4 轮 + r40d 5 轮难度包）：`baseline_begin/end` 的 `hpProduced=0 hpSent=0 writersOpened=0 activeWriters=0 pendingHpSend=0`（r40b B 4 轮、r40d B 5 轮）；**难度包应用后不再产生 `hp_set_sent` 二次广播**；`[难度] 已应用房主第 N 轮难度包：… 指纹=…` 正常打印、`EnemyScaleAckAction` 回执指纹流程未改（`ScaleFingerprint` 只读各段上限，修复不触碰）；`hp_set_sent` 只剩真实玩家改血（r40b B 5 条：`本机把怪 1 第 1 段血设成 3/9` 等）；后续真实伤害仍正常广播（`hp_event_produced`/`hp_event_sent` 中 `uniTask:Damage` 与 `asyncVoid` 正常产生）。
- 段血/最大血量：`ScaleSections` 的比例搬运公式未改；r40b/r40d 中难度包指纹与段血日志（如 `1:14,20,28/62`、`2:14,20,28/62`）与 r39 同格式；`SetMaxHpOf` 未改。

## r40d（最终）实测计数

| 事件/指标 | A(host) | B(client) |
|---|---|---|
| execute_start / finish_complete / finish_cancelled / win | 18 / 15 / 3 / 3 | 22 / 21 / 0 / 3 |
| scope_begin / scope_close_ready | 111 / 108 | 129 / 125 |
| 末尾未关闭 | `#S1/#S2/#S3`（3 个 unknown 菜单） | `#S1/#S2/#S3` + `#S129`（关闭时 1 个 pendingAsyncVoid，见下） |
| scope_close_blocked | 12（`pendingAsyncVoid×9` + `unknownTerminal×3`） | 15（`pendingAsyncVoid×12` + `unknownTerminal×3`） |
| `closedByAsyncVoidEnd` | 9 / 9 | 12 / 12 |
| async_void_begin / end | 108 / 108 | 102 / 102 |
| async_lease_ambiguous | 154 | 113 |
| asyncPeak / asyncOverlapEvents | 7 / 35 | 7 / 29 |
| unilease_begin / end | 36 / 36 | 28 / 28 |
| choose_session_begin / end | 8 / 8 | 9 / 9 |
| hp_writer_open origin | uniTask:Damage 14、asyncVoid 4（共 18） | uniTask:Damage 12、asyncVoid 7（共 19） |
| hp_event_produced / hp_event_sent | 19 / 19 | 22 / 22 |
| unscoped_shared_write | **0** | **0** |
| baseline_end（B 难度包） | 0 | 6 轮，全部 `hpProduced=0 hpSent=0 writersOpened=0 activeWriters=0 pendingHpSend=0` |
| 状态不一致 / 分叉 | 0 / 0 | 0 / 0 |

（r40d 的 A 记录数较 r40c 少，是因为运行时间较短；关键指标一致。）

- r40d 末尾 A 只剩 3 个 unknown 菜单 Scope；B 多 1 个 `#S129 CommandCastCard(Block)` 在关闭时 `pendingAsyncVoid=1`——是 `NumberPopOff` 同类型重叠下 batch-close 欠账时机的问题（r40c 已实证）；最终构建 r40d 中 `closedByAsyncVoidEnd` 已全部匹配（12/12），`#S129` 是进程关闭瞬间仍在途的 Lease，属样本末尾截断，不是泄漏（`asyncLeases` 在关闭前 map 为 0/1）。**如实记录**：重叠实例的批量收口仍有时间窗口；不宣称已完全解决实例身份。
- r40d `hp_writer_open` 中 `asyncVoid`（A4/B7）仍存在：这些是 async void 续体里、Scope 为 null 或非重叠的写入；与 r39 相同，属"asyncVoid 启动时就无上下文"的保守 unscoped 类。r40d 的 `unscoped_shared_write=0` 说明样本里没有出现这类 HP 写入；不是保证不存在。
- `unscoped` 为 0 的原因：`SubmitChangeRNumber` 的 HP 写入（r39 的 asyncVoid unscoped 来源）现在归 choose-session Scope；`other`（Damage UniTask 续体）现在被 `uniTask:Damage` 显式 token 命中；`remoteControl` 全进 baseline；`other`/`unityUpdate` 类未识别来源在 r40d 样本中未产生 HP 写入（r40a 有 `uniTask(ambiguous)` 6/10，r40b 修正后消失）。

## 残留 / 未覆盖
- **同步修复是独立行为改动**：`ApplyScalePayload`/`ScaleSections` 的 `SuppressHpEvents` 与 `_hpSeen` 时机修改已打进 r40 构建（r40b 起）；按 GPT 要求它应与诊断改动分开审阅/提交。r40 的 git 提交是"诊断 + 该同步修复"混合（同一工作区）；已在 findings 与 handoff 明确标注该修复的 4 行改动位置（`EnemySync.cs` 的 `ApplyScalePayload`、`ScaleSections`），便于单独 cherry-pick 或回退。
- 重叠 async void 实例无法从类型级挂点取得实例身份：r40 的"歧义占位 + 完成欠账"是 fail-closed，不是精确身份；r40d 仍有 `#S129` 关闭瞬间的 pendingAsyncVoid 窗口。
- `EnemyPhaseScope` 仍只是 `Layer` 标签；Running-at-cleanup、反制、GameOver 清队、真正嵌套帧、Spawn/AutoPlay、遗物→Trigger→孙命令、>20s 未关帧、`skipped_invalid`、Trigger 异常路径仍未覆盖。
- r40b A 3 次不一致/1 次分叉、r40d A 0 / B 0（r40a A 0）；联机旧账未根治。
- `ChooseSession` 假设 `StartChangeNumberByChaosEffect` 是单层（嵌套两个 choose 时后者覆盖前者，旧 session 记 `superseded_by_next_session`）；r40 样本无嵌套。

## 结论
- r40 完成 GPT 对 r39 复审的 P0/P1：async void 重叠被 `async_lease_ambiguous` 捕获且不猜（r40c/r40d 实证）；`Damage.DealDamage/AdjustDamage` 以显式调用点 + 栈 token 证明归属（`uniTask:Damage` A14/B12，`uniAmbiguous=0`）；`SubmitChangeRNumber` 经 choose-session 正确继承原操作 Scope（A6/6、B6/6，`choose_session_end why=submit_completed`）；`ApplyScalePayload` 二次 HP 广播的同步修复已验证（B 6 轮 `baseline_end hpProduced=0`）。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。下一步（r41）：把 `other`/UniTask 之外尚未识别的异步来源（如 `AdjustDamage` 的 idle 调用、asyncVoid 无上下文写入）继续收敛或明确保留 unscoped；补 P1 样本；把同步修复从诊断提交中拆出单独审阅/测试；在重叠实例身份上承认诊断能力边界（或探索可注入 `__instance` 的替代方案，如 `AsyncVoidMethodBuilder.Start` 泛型方法包装）。

---

# 第九次诊断（r41，2027-01-02 21:01–21:12）：UniTask 真实终态、choose-session 仅由 Submit 结束、来源优先级统一、FillSections 兜底

**目的**：按 GPT 对 r40 的复审，只修生命周期与优先级边界，不扩大挂点数量：① UniTask Lease 生命周期（r40 的 `cmd_terminal` 提前清理 + `Scope==null` 无法回收）；② choose-session 只允许 SubmitChangeRNumber 的 Lease 结束；③ `CurrentScopeForUniStart` 的来源优先级与 `CurrentScopeForHp` 统一；④ `ScaleSections` 的 `FillSections` 回退分支纳入抑制。仍只诊断（同步修复仅补齐 r40 已引入的兜底范围）。
**最终构建**：插件 `C5F4ACF70F9335C8EE015DF1006E563A4970EBFECFDB375596360C66C286266D`（922,112 B；**173 个挂点** = r40 的 167 + `AsyncUniTaskMethodBuilder` 的 `SetResult/SetException` 2 + 两个封闭泛型 `AsyncUniTaskMethodBuilder<int>` / `<Damage.DamageResult>` 各 2）；Core `FB98BE83…` 未变；79 tests passed。
**运行**：A 21:07:09 / B 21:07:25 启动、21:11:59 关闭（约 4.8 分钟，A/B 各 5 场胜利）；归档 `build/incoming/fullauto-0.4.6.36-20270102-2107-r41-final/`（`A-host.log` 2,479,011 B SHA `A2864D85…`；`B-client.log` 2,475,371 B SHA `59E55A68…`）。
**前期试验**：`445B9AA0…`（921,600 B，只挂非泛型 builder）归档 `...-20270102-2101-r41-first/`（A 1,134,805 B / B 1,081,667 B）——`DealDamage` 终态已命中，`AdjustDamage` 未命中（返回 `UniTask<int>` 走泛型 builder）；`5F1840D3…`（922,112 B，对开放泛型 `AsyncUniTaskMethodBuilder<T>` 直接 Patch 报 `ArgumentNullException`）未单独归档；最终 `C5F4ACF7…` 改为对封闭构造逐个挂。
**环境**：同 r40（`DICE_COOP_AUTO=force`、`DICE_COOP_AUTOSTART=1`、`DICE_COOP_AUTOLINK=1`、`DICE_COOP_AUTO_TRAVEL_CLIENT=1`、`DICE_COOP_PLAY=2`、`DICE_COOP_ALLOW_DIRECT=1`、`DICE_COOP_RESOLUTION_TRACE=1`）；SAVE_TAG R41A..R41F；A 跑前 LAN、跑完已还原 Steam/GameAppId；无残留进程。

## r41 实现

1. **UniTask Lease 真实终态**（`ResolutionTrace.Scope.cs` 的 `UniLease.SmType`、`OnUniTaskCompleted`、`NoteUniLeaseBegin(kind, token, smType)`；`ResolutionTrace.cs` 的 `UniTaskSetResultPrefix/UniTaskSetExceptionPrefix/OnUniTaskBuilderTerminal`）：
   - 调用点 `DamageCallPrefix` 通过 `AsyncStateMachineAttribute`（回退：按 `<Method>d__` 前缀找嵌套类型）取得状态机类型，记入 `UniLease.SmType`。
   - 终态钩子：`AsyncUniTaskMethodBuilder.SetResult()/SetException(Exception)` 与**封闭泛型** `AsyncUniTaskMethodBuilder<int>.SetResult(int)`、`AsyncUniTaskMethodBuilder<Damage.DamageResult>.SetResult(DamageResult)` 及其 `SetException`，共 6 个前缀（开放泛型定义不能直接 Patch —— 实测 `ArgumentNullException`，必须 `MakeGenericType` 后逐个挂）。
   - `OnUniTaskBuilderTerminal` 从调用栈取最内层的 `<DealDamage>d__ / <AdjustDamage>d__` token 映射到存活 Lease 的 `SmType`，调 `OnUniTaskCompleted(smType, why)`：按类型记 `_uniCompletionDebt`，欠账 == 存活数时批量收尾（`unilease_end … why=unilease_terminal:completed match=batch_all_done|unique`）。
   - **删除了 `cmd_terminal` 处的 `CloseUniLeasesForScope` 调用**（r40 的提前清理）；`CloseUniLeasesForScope` 只在 `TeardownClosedScope`（Scope 冻结）时兜底（`fallback=1`）。`Scope==null` 的 idle Lease 同样由真实终态释放（不再只能靠 cmd_terminal）。
2. **choose-session 仅由 Submit 结束**（`AsyncLease.EndsChooseSession`、`IsStateMachineOf`）：
   - 只有 `RollNumberManager` 的 `SubmitChangeRNumber` 状态机（按「声明类型名 + 方法名」识别，去掉 `d__61` 编号依赖）才置 `EndsChooseSession=true` 并携带 `ChooseSessionId`；`CloseAsyncLease` 仅在 `EndsChooseSession && ChooseSessionId == _chooseSessionId && _chooseSessionActive` 时 `NoteChooseSessionEnd("submit_completed:…")`。
   - 其它 async void 即使在 session 活跃期间启动并更早完成，也不会结束 session（r40 的潜在误关已消除）。
3. **来源优先级统一**（`CurrentScopeForUniStart`）：先 `StackHint()` → `ClassifyOrigin`，`remoteControl` 立即返回 null（不继承 async/Trigger/命令）；之后才按 async 栈 → Trigger 栈 → 已识别命令链继承，与 `CurrentScopeForHp` 的顺序一致。
4. **同步修复补齐**（`EnemySync.cs` `ScaleSections`）：`needSuppress = !HpEventsSuppressed; if (needSuppress) SuppressHpEvents(true);` **前移到方法开头**，`try { if (before == null || oldMax <= 0) { FillSections(enemy, newMax); return; } … } finally { if (needSuppress) SuppressHpEvents(false); }` —— `FillSections` 回退分支现在也被抑制包裹；`_hpSeen` 仍在写入成功后更新。

## 实测（r41 最终 `C5F4ACF7…`）

| 事件/指标 | A(host) | B(client) |
|---|---|---|
| execute_start / finish_complete / finish_cancelled / win | 37 / 34 / 3 / 5 | 42 / 39 / 2 / 5 |
| scope_begin / scope_close_ready | 181 / 178 | 204 / 201 |
| 末尾未关闭 | `#S1/#S2/#S3`（3 个 unknown 菜单） | 同左 |
| scope_close_blocked | 18（`pendingAsyncVoid×15` + `unknownTerminal×3`） | 23（`pendingAsyncVoid×20` + `unknownTerminal×3`） |
| async_void_begin / end | 207 / 207 | 183 / 182（关闭时 1 个 pending） |
| async_lease_ambiguous | 321 | 185 |
| unilease_begin / end | 90 / 90 | 46 / 46 |
| unilease_completion | 90（`<DealDamage>d__1` 58、`<AdjustDamage>d__4` 32） | 46（23 / 23） |
| `unilease_end` 原因 | **全部 `unilease_terminal:completed`（90/90）**，`scope_closed` 兜底 0 | **全部 `unilease_terminal:completed`（46/46）**，兜底 0 |
| `unilease_completion` 的 `liveSameType` | 全部 =1（`uniPeak=1、uniOverlapEvents=0、uniDebtTypes=0`） | 全部 =1（同左） |
| `unilease_end` 非 terminal 计数 | 0 | 0 |
| choose_session_begin / end | 9 / 9（全部 `submit_completed:completed`） | 9 / 9（全部 `submit_completed:completed`） |
| `SubmitChangeRNumber` Lease 的 scope | 全部 `#S…`（`chooseSession#C…`） | 全部 `#S…` |
| hp_writer_open origin | `uniTask:Damage` 61、`asyncVoid` 10 | `uniTask:Damage` 40、`asyncVoid` 15 |
| unscoped_shared_write | **0** | **0** |
| baseline_end（B 难度包） | 0 | 6 轮，全部 `hpProduced=0 hpSent=0 writersOpened=0 activeWriters=0 pendingHpSend=0` |
| 异常（unilease_error / unilease_end_unmatched / choose_session_error / async_void_error/exception） | 0 | 0 |
| 状态不一致 / 分叉 | 2 / 1（见下，非 r41 引入） | 0 / 0 |

- **UniTask 生命周期闭合**：`unilease_begin` 与 `unilease_end` 数量相等，且释放原因全部是真实终态（`unilease_terminal:completed`），`scope_closed` 兜底为 0；`DealDamage` 与 `AdjustDamage` 两类状态机都被 `AsyncUniTaskMethodBuilder` 的 `SetResult` 捕获（含 `AdjustDamage` 的 idle 调用，它们同样在终态被释放，不再残留造成 token 冲突）。`uniAmbiguous=0`。
- **r40 的两个结构性缺陷已消除**：① `cmd_terminal` 不再提前清理同一 Scope 里仍在执行的其它 Damage UniTask（只在 Scope 冻结时兜底）；② `Scope==null` 的 Lease 现在通过真实终态回收（不再依赖 cmd_terminal 的 Scope 过滤）。
- **未直接压测的两项**（GPT 建议的专项）：本轮 `uniPeak=1、uniOverlapEvents=0`，**同 Scope 两条 Damage 链并发**与**同类型多 Lease 欠账批量**在 r41 样本中未出现（`liveSameType` 全为 1），所以"先完成一条不影响另一条"与"多 Lease 欠账批量收尾"只由代码结构与 r40 的 async void 欠账模型类比支持，**没有实机样本**。r41 也**没有**人为构造 `before==null` 的 `FillSections` 分支样本；该分支的抑制是代码审查结论（抑制前移覆盖了 return）。
- **A 的 @#31/#32 不一致与分叉不是 r41 引入**：`[21:09:46.940] [敌人] 忽略 P1 的血量设置（他在另一场战斗里）` → `[21:09:48.896] 同场座位变化（0,1）→ 下一轮重发敌人全量` → A 本地 `75/75` vs B `54/75`（B 已把自己那侧打到 54/75）。属 r28–r31 已记录的 `BattleScope` 同场心跳滞后/跨场忽略残余；B 侧 0 不一致。r41 的诊断改动均为只读，同步改动仅涉及 `ScaleSections` 的抑制范围（不影响该路径）。
- 末尾 B 有 1 个 `async_void` pending（`NumberPopOff` 类，Scope=unscoped，不阻塞 Scope）；A/B 其余 `pendingAsyncVoid` 拦截均由 `async_void_end` 正常释放（`closedByAsyncVoidEnd` 与 blocked 数一致）。

## 残留 / 未覆盖
- 未直接验证：同 Scope 两条 Damage 链并发、UniTask 同类型多 Lease 欠账批量、`FillSections`（`before==null`）分支、`SetException` 路径（`unilease_completion` 全部 `why=completed`）。
- `EnemyPhaseScope` 仍仅 `Layer` 标签；Running-at-cleanup、反制、GameOver 清队、真正嵌套帧、Spawn/AutoPlay、遗物→Trigger→孙命令、>20s 未关帧、`skipped_invalid`、Trigger 异常路径未覆盖；`ChooseSession` 假设单层。
- 重叠 async void 仍无实例身份（fail-closed + 完成欠账）；`async_lease_ambiguous` A 321 / B 185。
- 同步修复（r40 引入的 `SuppressHpEvents` + `_hpSeen` 时机 + r41 的 `FillSections` 兜底）仍与诊断在同一构建/提交中；建议后续拆出单独提交与回归测试。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。

## 结论
- r41 完成 GPT 对 r40 复审的 P0/P1：UniTask Lease 改为真实终态追踪（`SetResult/SetException`，`unilease_terminal` 90/90 与 46/46，兜底 0，`cmd_terminal` 提前清理已删除）；choose-session 仅由 SubmitChangeRNumber 的 Lease 结束（`EndsChooseSession`，状态机按类型名+方法名识别，不再依赖 `d__61`）；`CurrentScopeForUniStart` 来源优先级与 `CurrentScopeForHp` 统一；`ScaleSections` 的 `FillSections` 回退分支纳入抑制。
- 下一步 r42：补 GPT 点名的两个 UniTask 专项样本（同 Scope 并发两条 Damage 链；idle AdjustDamage 后再 scoped 调用），补 P1 覆盖（Running-at-cleanup、反制、GameOver 等），并继续把同步修复拆出独立提交。

---

# 第十次诊断（r42，2027-01-02 21:29–21:34）：UniTask 终态从「token 猜测」收紧为「最内层状态机帧」；欠账模型单测；EnemySync 修复独立分支

**目的**：按 GPT 对 r41 的复审，不新增挂点，先处理终态归属精度：① 父 Damage 等待子 UniTask、子任务先完成时，r41 的 token 子串搜索会把子任务的 SetResult 误记为父 Damage 完成（P0）；② 同类型多 Lease 的欠账批量（P0，本轮以纯逻辑单测覆盖）；③ 检查 SuppressHpEvents 嵌套语义并把 EnemySync 修复拆成独立分支（P1）；④ 记录 r42 实机终态归因证据与未覆盖项。

**构建**：插件 `851E1B82129572CA1E3442CA4BF8BA4D9B78999C3F2A55AA3C3B36DF9DE58927`（924,672 B；**173 个挂点，与 r41 相同，未新增**）→ 二版（加 `via` 字段与 `UniTaskLeaseDebt` 单测后重新编译）为最终部署版本 `B3061972BF23D3DBDD59CAA8B878A6569E7540D5F7CDCBA70E2D75209CFADA60`（925,184 B，173 个挂点）；Core `FB98BE83…` 未变。**r42 是行为改动 + 诊断一起**：新增 `UniTaskLeaseDebt.cs`（纯逻辑模型）、`OnUniTaskBuilderTerminal` 重写（r42a 原在 `ResolutionTrace.cs`）、`OnUniTaskCompleted` 的 `via` 标注、`UniTaskLeaseDebtModel` 在 6 处被调用；单测 **99 passed / 0 failed**（原 79 + 新增 20 个断言，见 §2）。

## 1. r42a 终态归属修正（P0）

**r41 的问题**（GPT 复审 §1）：`OnUniTaskBuilderTerminal` 用 `StackHint()` 里是否出现 `<DealDamage>d__` / `<AdjustDamage>d__` 的 token 子串来认定完成者。如果 `DealDamage.MoveNext` 正在等待一个内部子 UniTask，子任务先完成并调用自己的 `SetResult`，此时调用栈**仍包含** DealDamage 的状态机帧 → r41 会把子任务的完成误记为 DealDamage 完成。

**r42 的判定**（`ResolutionTrace.cs` → `OnUniTaskBuilderTerminal`）：
- 从调用栈最内层往上扫，跳过本插件与 `Cysharp.Threading.Tasks` 内部帧，找**第一个实现 `IAsyncStateMachine` 的声明类型**作为「最内层状态机」。
- 若该类型的 `SmType` 在存活 UniLease 中（按实例类型或全名相同匹配）→ 认为就是该状态机完成，记欠账（`via=innermost_sm`）。
- 若最内层**不是**被跟踪类型 → 视为子 / 无关 UniTask 的完成，**忽略**（记 `uniTermIgnored`）；若外层还有存活被跟踪 Damage 状态机帧，说明 r41 的 token 搜索会误记 → 记 `uniTermHazard` 并写 `unilease_terminal_reject`。
- 极少数栈里找不到状态机帧的情况（例如 builder 被非状态机代码直接用）才退回 r41 的 token 搜索，并记 `uniTermFallback` + `unilease_terminal_fallback` 行（需复查）。
- 每次完成在 `unilease_completion` 行多带 `via=innermost_sm|token_fallback`，可核对。

**说明**：状态机仍是值类型，`MoveNext` 无法注入 `__instance`（HarmonyX `UpdateWrapper` IL 编译失败），builder 是结构体、类型级前缀拿不到实例。所以「最内层状态机帧」仍是**类型级**判定，不是实例级；它的正确性依据是「谁直接执行了 SetResult，谁的状态机帧就在最内层」，子任务完成时子任务的状态机帧在最内层——这正是 r41 缺的那一步。

## 2. 完成欠账模型抽成纯类 + 单测（P0）

`UniTaskLeaseDebt.cs`（新增，无 Unity 依赖）：`NoteCompletion(type, live)` / `DebtOf` / `Clear` / `Prune`。规则：同类型存活 N 个 Lease 时，收到一次该类型真实终态 → 欠账 +1；欠账 < N 不关闭任何 Lease；欠账 == N 批量关闭该类型全部存活 Lease 并清零；存活 ≤ 0 的完成忽略。r42 在 3 处关闭路径（`CloseUniLeasesForScope`、`NoteUniLeaseEnd`、批量收尾）后调用 `Prune`，避免兜底关闭后陈旧欠账让下一批同类型 Lease 被提前批量收尾。

**单元测试**（`build/tests/0.4.6.34/Program.cs` 新增 6 个测试方法，共 26 个断言）：
- 单 Lease：1 次完成即关闭；
- 2 个同类型并发：第 1 次完成不关闭（欠账 1<2），第 2 次完成才批量关闭；
- 类型隔离：A 类型欠账不影响 B，清 B 不动 A；
- 迟到/重复终态：存活 0 的完成被忽略，不产生负欠账；
- 兜底关闭后 Prune：旧欠账清零，新批次从 0 计，不会提前收尾；
- 批量清空后：无陈旧类型，新批次 1/2 不提前关闭。

**实机**：`uniPeak=1、uniOverlapEvents=0、uniDebtTypes=0` —— 同类型多 Lease 并发与欠账批量在本轮实机**未出现**，仅由纯逻辑单测覆盖（与 r41 同样要如实标注）。

## 3. r42 实机（最终 `B3061972…`，21:29:42 启动、21:34:20 关闭，约 4.6 分钟）

归档 `build/incoming/fullauto-0.4.6.36-20270102-2129-r42-final/`：
- `A-host.log` 2,319,919 B SHA `1FF12D33…`；`B-client.log` 2,642,195 B SHA `F39EC0E5…`
- 安装：173 个挂点（asyncVoid 34、调用点 34、UniTask 调用点 2、UniTask 终态 6、chooseSession 2），与 r41 相同，未新增。

| 指标 | A(host) | B(client) |
|---|---|---|
| execute_start / finish_complete / finish_cancelled / win | 34 / 32 / 2 / 5 | 52 / 48 / 4 / 5 |
| scope_begin / scope_close_ready | 148 / 144 | 185 / 181 |
| async_void_begin / end | 209 / 209 | 192 / 192 |
| async_lease_ambiguous | 345 | 214 |
| unilease_begin / end | **89 / 89** | **73 / 73** |
| true 终态（why=unilease_terminal:completed） | 89 | 73 |
| via=innermost_sm | **89（全部）** | **73（全部）** |
| unilease_completion：DealDamage / AdjustDamage | 59 / 30 | 37 / 36 |
| uniTermIgnored / uniTermHazard / uniTermFallback | **2 / 0 / 0** | 0 / 0 / 0 |
| uniPeak / uniOverlapEvents / uniDebtTypes | 1 / 0 / 0 | 1 / 0 / 0 |
| choose_session_begin / end | 10 / 10 | 11 / 11 |
| choose_session_end why | submit_completed:completed ×10 | submit_completed:completed ×11 |
| hp_writer_open origin | uniTask:Damage 42、asyncVoid 11 | uniTask:Damage 52、asyncVoid 12 |
| unscoped_shared_write | **0** | **0** |
| 状态不一致 / 状态分叉 | 1 / 0 | 0 / 0 |
| 结束时刻 | 21:34:20.656 | 21:34:20.658 |

- **终态归因**：全部 `unilease_end` 的 `why` 为 `unilease_terminal:completed`；全部 `unilease_completion` 的 `via=innermost_sm`，**没有一条走 token fallback**（`uniTermFallback=0`）。A 端出现 2 次 `uniTermIgnored`（最内层不是被跟踪类型的完成被忽略），`uniTermHazard=0` —— 即本轮**没有出现**「外层仍有存活 Damage、内层子任务先完成」的误归属情形（即 GPT 说的 P0 场景本轮实机**没被触发**，修复靠代码 + 单测 + 计数器验证）。
- A 1 次状态不一致（@#57，本地 103/150 vs 对方 106/150）：前后日志 `同场座位变化（0）` → `同场座位变化（0,1）` → `下一轮重发敌人全量`，属 r28–r31 `BattleScope` 同场心跳残余，**与 r42 改动无关**（r42 只改终态判定与单测，未触碰 HP 同步）。
- 结束时 A/B 各有 4 个未关闭 Scope：`#S1/#S2/#S3`（unknown 菜单）+ 1 个战斗结束瞬间处于 `pendingAsyncVoid` 的 Scope（A `#S148`、B `#S185`，root `CommandStartBattlePhase`，收尾时还有在途命令）——结算瞬间的正常截断，非泄漏；两端 `staleScopes=0`。

## 4. EnemySync 同步修复拆出（P1）

- 新分支 `origin/sync/enemysync-scaling-fix`，提交 `b8799ae`，基线 `7649713`（r39 文档状态，r40 前），只改 `src/Diceomancer.Coop.Plugin/EnemySync.cs`（+35 / −11）；与 main 的 `EnemySync.cs` 完全一致，可独立 review / cherry-pick。
- 审阅文档：`docs/SYNC-FIX-REVIEW.md`（改了什么、嵌套语义、复核清单）。
- **`SuppressHpEvents` 是计数式**（`HpEventsSuppressed => _hpSuppress > 0`；`on ? ++ : --`），不是布尔；7 个调用点全部 `true … try { … } finally { false }` 配对；内层用 `needSuppress = !HpEventsSuppressed` 判断，嵌套不会误减外层。已知边界：若某路径 `true` 后未进 `try` 会泄漏计数，当前 7 处结构都保证配对；该语义目前只有代码审查结论，没有独立单测（EnemySync 依赖 Unity 对象）。

## 5. 未覆盖 / 限制（如实）

- **GPT 点名的 3 个 P0 场景本轮实机未出现**：`uniPeak=1、uniOverlapEvents=0、uniDebtTypes=0、uniTermHazard=0` —— 同 Scope 两条 Damage 链并发、同类型多 Lease 欠账批量、子 UniTask 先完成误归属均**未在实机触发**；前两者与后者均由代码审查 + 纯逻辑单测（欠账模型）+ 计数器（`uniTermIgnored/Hazard`）支持，没有实机样本。
- **`SetException` 路径**仍未触发（`unilease_completion` 全部 `why=completed`）；**`FillSections`（`before==null`）** 分支仍未直接测到；`AdjustDamage` 由 idle 路径调用仍 `scope=unscoped startOrigin=idle:other`。
- 未新增挂点、未冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup；zip 仍为 r31。
- 旧账：A 端 `BattleScope` 同场心跳导致状态不一致；重叠 async void 无实例身份（fail-closed + 完成欠账）；`EnemyPhaseScope` 仅 Layer 标签；`ChooseSession` 单层假设。

## 结论
- r42 把终态归属从「token 子串搜索」收紧为「最内层状态机帧 + 被跟踪类型匹配」，并保留 fallback 路径与三个计数（ignored/hazard/fallback）；欠账模型抽为可单测纯类并补齐 6 个测试方法；EnemySync 同步修复拆出独立分支与审阅文档。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。下一步 r43：继续找能触发并发/异常路径的实机样本（同 Scope 两条 Damage、SetException、FillSections）；补 P1 覆盖（Running-at-cleanup、反制、GameOver 等）。

---

# 第十一次诊断（r43，2027-01-02 21:53–22:06）：欠账模型严格 == 与存活数变化清账、UniTask 自测入口（并发两 Lease + SetException）

**目的**：按 GPT 对 r42 的复审，只做三件事，不新增挂点（173 个不变）、不启动 Ticket、不做正式 ResolutionGroup：① 修欠账模型在存活数变化时的边界（严格 ==、存活数变化清账重来、超额 fail-closed）+ 交叉单测；② 同类型多 Lease 真实并发验证（可控入口，不改正式同步行为）；③ 实际触发一次 SetException（自建状态机 + 真实 `AdjustDamage`/`DealDamage`）。

**构建**：
- 探针运行版 `AAB65B7D8F250A68695A873CF31A81FC1210DFB36A380D11AFF46F9616A8A43E`（933,888 B，173 挂点；含 `ResolutionTrace.UniTaskProbe.cs` 与 UniTask 编译期引用；安装日志仍打 r42——标签是跑完后才改的）；
- 最终交付版 `96C0878E63AC98C50DBCF8E7C92C7D99A557FE6E3F94B7F0C9F1DC507C227BF5`（933,888 B，173 挂点；安装日志 r43；含 `DICE_COOP_UNITASK_PROBE=1` 自测入口，默认关闭）；Core `FB98BE83…` 未变；**127 tests passed**（r42 的 99 + 28 新断言）。

## 1. 欠账模型修正（GPT 复审 P0 §1）
- `UniTaskLeaseDebtModel` 每条欠账记录 `Debt` + `LiveAtLastNote`（累计时存活数快照）。
- `NoteCompletion` 只认**严格 `==`**（`d == liveCount` 才返回 true 批量关闭）；`d > liveCount` → **不关闭**、记 `AnomalyCount`、清该类型欠账（fail-closed）。
- 存活数在批量收尾前变化（`LiveAtLastNote != liveCount`）→ 清空该类型旧欠账、重新计数；触发这次变化的通知**不计入**新批次（保守）。
- `Prune` 不再只看存活归零：存活数 != 快照也清（2→1 的陈旧欠账会被清掉）。
- 诊断事件：`unilease_debt_rebase`（清账重来，带 `rebasesTotal`）、`unilease_debt_anomaly`（超额 fail-closed，带 `anomaliesTotal`）；`trace_map_stats` 增 `uniDebtAnomalies/uniDebtRebases`；`unilease_completion` 行可带 `liveChanged=1` / `ANOMALY=1`。
- **单测**（`build/tests/0.4.6.34/Program.cs`，新增 4 组 / 28 断言，总计 127 passed）：
  - `TestUniTaskDebtLiveDropRebaseThenNewBatch`：2 Lease 欠账 1 → 外部关 1 个 → `Prune` 清账 → 新批次 1 Lease 一次关闭（不继承旧欠账）；
  - `TestUniTaskDebtLiveDropWithoutPruneRebases`：存活 2→1 且未 Prune → 下一次完成通知清账重来（`RebaseCount=1`）、不关 Lease → 新批次严格 == 关闭；
  - `TestUniTaskDebtExcessDebtFailsClosed`：5 Lease 累计欠账 4 → 存活骤降 2 → 通知返回 false、`AnomalyCount=1`、欠账清零 → 之后按新批次正常走；
  - `TestUniTaskDebtStrictEqualityOnly`：3 Lease 欠账 2 → 存活变 2 → 清账重来 → 新批次 2/2 才关。

## 2. 同类型多 Lease 真实并发（GPT 复审 §2）—— 自测入口 + 实机
- 新增 `ResolutionTrace.UniTaskProbe.cs`（**仅 `DICE_COOP_UNITASK_PROBE=1` 且诊断启用时运行一次**，默认关闭；不改任何正式同步行为；需要编译期引用游戏自带 `Managed/UniTask.dll`，运行期游戏已加载，`Private=false` 不打包）。
- **A. 自建同类型两个 Lease 并发**（`async UniTask<int> ProbeYieldAsync`，与 `AdjustDamage` 同一个 `AsyncUniTaskMethodBuilder<int>`）：
  - `unilease_begin` `#U1` `liveSameType=1` → `#U2` `liveSameType=2`；
  - 第 1 次完成：`liveSameType=2 completionDebt=1`（不关）；
  - 第 2 次完成：`liveSameType=2 completionDebt=2` → `unilease_end #U1/#U2` 双条 `match=batch_all_done`；
  - 两条 Lease 都是 `scope=unscoped startOrigin=idle:other`（探针 idle 调用，符合预期）。
- **B. 自建状态机异常**：`unilease_completion … why=exception via=innermost_sm` → `unilease_end #U3 why=unilease_terminal:exception match=unique`；`unitask_probe_exception_observed caught=True ex=InvalidOperationException` —— **await 方仍收到异常、没有被吞掉**。
- **C. 真实游戏状态机 SetException**：反射调用 `Combat.Damage.AdjustDamage(null,null,0)` 与 `DealDamage(null)`（null 实参在 MoveNext 第一次解引用即抛，不改游戏状态）→ `DamageCallPrefix` 建 Lease（`#U4/#U5`）→ `unilease_completion … why=exception via=innermost_sm` → `unilease_end … why=unilease_terminal:exception match=unique`；`unitask_probe_real_exception_observed observed=True ex=TargetInvocationException`（反射包装的原始异常）。
- **实机正常对局**（探针开在 A；B 不开）：A 87 次 `unilease_begin/end` = 探针自建 3 条（`#U1/#U2` completed、`#U3` exception）+ 探针触发的真实 Damage 状态机 2 条（`#U4/#U5` exception）+ 正常 Damage 82 条（全部 `completed`）；B 124/124 全部 `completed`，`uniPeak=1`。
- **注意能力边界**：并发验证证明「欠账 1/2 → 2/2 才批量关闭、不会在第 1 次完成时提前关」，仍是**类型级 + 欠账**，不是实例级身份。

## 3. r43 实机（探针运行版 `AAB65B7D…`，21:53:12 启动、22:02:06 关闭，约 9 分钟）
归档 `build/incoming/fullauto-0.4.6.36-20270102-2153-r43-probe/`（A-host 2,387,376 B `0CC3D21E…`；B-client 2,821,475 B `33C07CD5…`）：

| 指标 | A（探针开） | B（无探针） |
|---|---|---|
| win_entered | 3 | 3 |
| unilease_begin / end | 87 / 87 | 124 / 124 |
| 探针自建 Lease | 3（#U1/#U2/#U3） | 0 |
| unilease_completion 次数 | 87（completed 84 = 正常 82 + 探针并发 2；exception 3 = 自建 1 + 真实 Damage 2） | 124（全 completed） |
| unilease_end why | completed 84（82 正常 Damage + 2 probe 并发）+ exception 3（1 自建 + 2 真实） | completed 124 |
| uniPeak / uniOverlapEvents | **2 / 1** | 1 / 0 |
| uniDebtAnomalies / uniDebtRebases | 0 / 0 | 0 / 0 |
| uniTermIgnored / uniTermHazard / uniTermFallback | 5 / 0 / 0 | 0 / 0 / 0 |
| choose_session_begin / end | 8 / 8 | 7 / 7 |
| unscoped_shared_write | **0** | **0** |
| 状态不一致 / 状态分叉 | 2 / 0 | 0 / 0 |

- A 的 `uniPeak=2、uniOverlap=1` 即探针 A（同类型两 Lease 并发）产生；**正常对局仍无同类型并发样本**。
- A 2 次状态不一致（@#6、@#28）与 r42 同源：`同场座位变化（0,1）→ 下一轮重发敌人全量`（r28–r31 `BattleScope` 旧账）；r43 改动只在欠账模型与诊断探针，不影响该路径。

## 4. 最终版验证（`96C0878E…`，22:03:12 启动、22:06:16 关闭，约 3 分钟）
- 安装日志 `ResolutionTrace r43 已启用（173 个挂点…）`；探针未开时 **0 条 `unitask_probe_` 事件**（默认关闭）。
- A win 3 / B win 3；`unilease_begin/end` A **53/53**、B **52/52**，全部 `unilease_terminal:completed`；`uniPeak=1、overlap=0、debt=0、anomalies=0、rebases=0`；`termIgnored` A 2 / B 0，`hazard=0`，`fallback=0`；`unscoped_shared_write` 0/0；状态不一致 0/0、分叉 0/0。归档 `build/incoming/fullauto-0.4.6.36-20270102-2203-r43-final/`。

## 5. 未覆盖 / 限制（如实）
- 真实 Damage 的 `SetException` **只在探针的 null 实参路径触发**（反射 `TargetInvocationException` 包裹），不是正常对局中的真实异常样本；自建 `ProbeThrowAsync` 的异常是探针自身抛出的 `InvalidOperationException`。
- 真实对局中同类型多 Lease 并发仍未出现（`uniPeak=1`）；并发规则由探针 A + 单测覆盖。
- `unilease_debt_rebase` / `unilease_debt_anomaly` 实机计数均 0（未触发），只由单测覆盖。
- `FillSections`（`before==null`）、Running-at-cleanup、反制、GameOver 清队、ChooseSession 嵌套仍未测；`EnemySync` 修复分支不变（独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`）。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；zip 仍为 r31。

---

# 第十二次诊断（r44，2027-01-02 22:18–22:31）：延迟回收边界测试与探针 D；生命周期 P1 样本盘点；不扩展 UniTask 追踪

**目的**：按 GPT 对 r43 的复审：① 把「存活数变化时丢弃完成通知 → 可能延迟 Lease 回收」列为模型边界，并补「旧 Lease 最终能被兜底回收」的测试；② 不扩展 UniTask 追踪范围、不新增挂点（仍 173 个）；③ 盘点生命周期 P1 的真实样本覆盖；④ 不启动 Ticket、不冻结协议边界、不做正式 ResolutionGroup。

**构建**：
- 探针运行版 `5486373427A1387DB6E7597BB7C79F9A6DFCFCFE89AF7E8BA09627E4EC4C2660`（936,448 B，173 挂点；含探针 D）；
- 最终交付版 `CFCD0F06DC809D14006E8E71957452B0A4A89C9AE853FC9B1DFE923245A8CFF1`（936,960 B，173 挂点；安装日志 r44；`UniTaskLeaseDebt.cs` 注释写明 r44 延迟回收代价，使源码与二进制一致）；Core `FB98BE83…` 未变；**141 tests passed**（r43 的 127 + 14 新断言）。

## 1. 延迟回收边界：单测 + 模型注释（GPT 复审 §1）
- `UniTaskLeaseDebt.cs` 头部新增 r44 段：明确「存活数变化时丢弃当前完成通知，可能延迟 Lease 回收——如果这条通知恰好是剩余 Lease 自己的终态，它不会立即 unilease_end，而要等 Scope teardown 等后续回收路径（`CloseUniLeasesForScope` → fallback=1）。这是有意的取舍：宁可暂时留账，也不猜是谁完成了。」
- 新增 2 组单测（14 断言，127 → 141）：
  - `TestUniTaskDebtDroppedCompletionDelaysUntilFallback`：2 live 欠账 1 → 同类型新 Lease 使 live 2→3 → 下一次完成通知被 rebase 丢弃（`changed=true`，欠账 0）→ 剩余完成通知累计 1/3、2/3 都到不了 3（不关任何 Lease，延迟回收）→ 最终 teardown 兜底 live→0，`Prune` 清掉陈旧欠账 → 之后新批次 1 live 一次完成正常关闭；
  - `TestUniTaskDebtExternalCloseThenRemainingCompletes`：镜像 `CloseUniLeasesForScope` 的「外部关闭后紧跟 Prune」路径（2→1 与快照不符 → 清账）；剩余 Lease 自己的终态到达时按新批次 live=1 → 1==1 **立即收尾**（此路径不延迟）。

## 2. 运行期探针 D：存活数变化 → 通知丢弃 → teardown 兜底（实测）
A 端开 `DICE_COOP_UNITASK_PROBE=1`（探针运行版），新增 D 段：探针建 `#S1`，注册 `#U6/#U7` 两个同类型 Lease 并绑定 `#S1`，跑 `ProbeYieldAsync(11,2)` / `(12,8)`：
- `t=5.819` 第 1 条完成：`unilease_completion liveSameType=2 completionDebt=1`（不关）；
- 同刻起第 3 个 Lease `#U8`（`liveSameType=3`）；
- `t=5.829` 第 2 条完成：`unilease_completion liveSameType=3 completionDebt=0 liveChanged=1(清账重来)` + `unilease_debt_rebase … rebasesTotal=1` —— **通知被丢弃**；
- `t=5.832` 第 3 条完成：`completionDebt=1`（live 3，不关）；此时 3 条状态机都已完成，但 `#U6/#U7/#U8` 全部仍存活（`unitask_probe_reclaim_before_fallback`）；
- `t=5.833` `CloseUniLeasesForScope(s,"probe_scope_teardown")` → 3 条 `unilease_end … why=probe_scope_teardown … fallback=1`；`uniDebtRebases=1`、`uniDebtAnomalies=0`、最后 `uniDebtTypes=0`。
- 这条实测完整演示了 GPT 指出的代价：**完成通知被丢弃后 Lease 不会立即回收，最终靠 Scope teardown 兜底**。注意 D 段是探针直接调用 `CloseUniLeasesForScope`（Scope teardown 的真实函数），不是模拟。

## 3. r44 探针运行（`54863734…`，22:18:02 启动、22:22:49 关闭，约 4.8 分钟，A/B 各 5 胜）
归档 `build/incoming/fullauto-0.4.6.36-20270102-2218-r44-probe/`（A-host 2,146,938 B `F6B1D5F1…`；B-client 2,739,681 B `902A0E30…`）：

| 指标 | A（探针开） | B（无探针） |
|---|---|---|
| win_entered | 5 | 5 |
| unilease_begin / end | 64 / 64 | 64 / 64 |
| unilease_end why | completed 58 + exception 3 + probe_scope_teardown 3 | completed 64 |
| unilease_debt_rebase / anomaly | 1 / 0 | 0 / 0 |
| uniPeak / uniOverlapEvents | 3 / 3 | 1 / 0 |
| choose_session_begin / end | 13 / 13 | 13 / 13 |
| cleanup_begin | 5（全 `battle_over_cleanup`，finishes=1 queued=1 running=0） | 5（同） |
| finish_cancelled | 1 | 5 |
| unscoped_shared_write | 0 | 0 |
| 状态不一致 / 分叉 | 1 / 0 | 0 / 0 |

- A 的 64 条 = 探针 A 2 条（completed）+ 探针 B 1 条（exception）+ 探针 C 2 条（真实 Damage exception）+ 探针 D 3 条（teardown 兜底）+ 正常 Damage 56 条。
- 正常对局（非探针）**同类型多 Lease 并发仍无样本**（正常部分 uniPeak=1）。

## 4. 生命周期 P1 覆盖盘点（65 个归档 / 136 份日志全量统计）
把 r32–r44 所有归档日志按 `ev=` 聚合（73 种事件），P1 相关真实样本：
- **有**：`cleanup_begin=141` / `cleanup_confirmed=141`（清队，含 `battle_over_cleanup`）、`finish_cancelled=73`、`finish_battleover_resolve=71`、`battle_over_cleanup=4`、`encounter_end_state=113`、`choose_session_begin/end=133/133`；
- **零样本**：`countered_start=0`、`finish_keep_running=0`、`gameover_cleanup=0`、`cleanup_dropped=0`、`unknown_removal=0`、`skipped_invalid=0`。
- 结论：**Running-at-cleanup（`finish_keep_running`）、反制（`countered_start`）、GameOver 清队（`gameover_cleanup`）、`skipped_invalid` 至今没有真实对局样本**；本轮 r44 只新增了 `battle_over_cleanup`（A 1 + B 5）与 `finish_cancelled` 的真实样本，其余仍是「有挂点、无样本」。本轮未为 P1 新增任何挂点或探针。
- 注：r44 此处只按事件名聚合、漏了 `reason=` 字段，该口径错误在 r45 已更正（见第十三次诊断 §1）。

## 5. 最终版验证（`CFCD0F06…`，22:28:46 启动、22:31:28 关闭，约 2.7 分钟，两端探针均未开）
归档 `build/incoming/fullauto-0.4.6.36-20270102-2228-r44-final2/`（A-host 1,153,959 B `89BEDCB6…`；B-client 1,392,068 B `708C7AFE…`）：
- 安装日志 `ResolutionTrace r44 已启用（173 个挂点…）`；**0 条 `unitask_probe_` 事件**；
- A win 3 / B win 3；`unilease_begin/end` A **30/30**、B **36/36**，全部 `unilease_terminal:completed`；`uniPeak=1、overlap=0、debt=0、anomalies=0、rebases=0`；choose_session 8/8 与 8/8；unscoped 0/0；状态不一致 0/0、分叉 0/0。
- 前一版 `FC8A01D3…`（同源码，仅缺 `UniTaskLeaseDebt.cs` 注释）22:23:57–22:27:18 跑过：A `unilease` 49/49、B 52/52，探针 0；A 1 次状态不一致（@#28，P1 批量伤害应用之后，本地 9/60 vs 对方 5/60，无分叉），r44 未改同步代码，属旧 HP 时序问题；归档 `...-20270102-2223-r44-final/`。

## 6. 未覆盖 / 限制（如实）
- **延迟回收**：探针 D 的 teardown 是直接调用真实 `CloseUniLeasesForScope`；真实对局中「存活数变化 → 通知丢弃 → 等 Scope teardown」的完整自然样本未出现（`unilease_debt_rebase` 正常对局 0 次）。
- **同类型多 Lease 并发**：仍只在探针 A/D 出现（正常对局 uniPeak=1）；仍是类型级 + 欠账，不是实例级身份。
- **P1**：Running-at-cleanup、反制、GameOver 清队、`skipped_invalid` 仍零样本（口径更正见 r45）；`ChooseSession` 仍单层假设、嵌套未测。
- **BattleScope 旧问题**：r44 探针轮 A 1 次状态不一致（@#14，本地 4/132 vs 对方 5/132，前后 `同场座位变化（0,1）→ 重发敌人全量`），最终版 0/0；属独立同步问题，r44 未动。
- `EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`，未混入诊断主线。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；zip 仍为 r31。

---

# 第十三次诊断（r45，2027-01-02 22:52–23:02）：生命周期 P1 定向取样（反制、Running-at-cleanup）；更正 r44 的 P1 盘点口径

**目的**：按 GPT 对 r44 的复审，r45 不再改 UniTask 模型、不启动 Ticket/ResolutionGroup、不新增挂点（仍 173 个）；只做生命周期 P1 定向取样：① Running-at-cleanup（`finish_keep_running`）；② 反制（`countered_start`）；③ 重新核对 GameOver 清队与 `skipped_invalid` 的真实样本。**新增的只是默认关闭的诊断探针（`DICE_COOP_LIFECYCLE_PROBE`），未改同步行为、未增挂点。**

**构建**：
- 探针版 `C5D8D8AA346CF57216F4D85EB809782442DFE5BA3A2EDFB7619B14D1C7E69CB5`（939,008 B，173 挂点；counter 探针）；`5DEC38431F91F1C041798841EC628A41A8AA1DFDE8FE8B35552C1033F25091CC`（939,520 B；gameover 探针改为直接调 `GameOverAndCleanAllCommand`）；
- 最终交付版 `F1D641916D46A926D7F6CB3D1CB870D552E98B435727DFDF753B52FA0DA514B0`（939,520 B，173 挂点；安装日志 r45；含 `ResolutionTrace.LifecycleProbe.cs`，默认关闭）；Core `FB98BE83…` 未变；**141 tests passed**（未新增测试，模型未改）。

## 1. 先更正 r44 的 P1 盘点口径（重要）
r44 只按**事件名**聚合，漏掉了 `reason=` 字段里的终态原因。按 `ev|reason` 重新聚合 65 个归档 / 136 份日志后：

| 路径 | 真实样本 | 说明 |
|---|---|---|
| `skipped_invalid` | **有**：`cmd_terminal_inferred|skipped_invalid=4` + `cmd_terminal|skipped_invalid=4`（共 8） | r40-verify / r43-final / r44-final / r44-final2；均为 `CommandIntentionTriggered` 的 `CheckIsValid=false`（意图目标已死） |
| `cleanup_dropped` | **有**：`cmd_terminal_cleanup|cleanup_dropped=187` + `cmd_terminal|cleanup_dropped=228`（共 415） | 清队时队列中未执行的命令 |
| `gameover_cleanup` | **有**：`cleanup_begin|gameover_cleanup=7`、`cleanup_confirmed|gameover_cleanup=7` | r38-first / r41-first / r43-probe 等（`running=0 finishes=0`） |
| `unknown_removal` | **有**：115 + 115 = 230 | 主要是 `#S1/#S2/#S3` 三个 unknown 菜单 Scope |
| `finish_cancelled` | **有**：`finish_cancelled|battle_over_cleanup=84` | 清队取消排队中的 Finish |
| `finish_battleover_resolve` | 71 | BattleOver 立即结算替代路径 |
| `countered_start` | **r45 前为 0** | 本轮由探针取得 1 个真实样本（见 §2） |
| `finish_keep_running` | **r45 前为 0** | 本轮由探针取得 1 个真实样本（见 §3） |
| `resolver_complete_no_finish` | **r45 前为 0** | 本轮随反制样本一并取得（`countered=1`） |
| `cleanup_begin|battle_over_cleanup` | 154（`finish_cancelled` 84、`keepRunning` 0） | 普通战斗结束未触及 Running-at-cleanup |
| `cmd_terminal_cleanup|queue_cleared=41` | 41 | 另一条清队原因（非 battle_over/gameover 命名） |

结论：r44 说的「`skipped_invalid` / `gameover_cleanup` 零样本」不成立，是统计口径问题；真正零样本的是 `countered_start`、`finish_keep_running`、`resolver_complete_no_finish`。

## 2. 反制路径（`countered_start`）—— 探针 + 实机
- 新增 `ResolutionTrace.LifecycleProbe.cs`（默认关闭，仅 `DICE_COOP_LIFECYCLE_PROBE` 含对应 token 且诊断启用时运行一次；不改同步行为）。
- token `counter_at_resolve`：在 `CommandResolveCard.Execute` 前缀、resolve 帧建立之后，反射调用该卡片的**真实** `CardBase.CardBeenCountered()`。随后 `Execute` 自己检查 `IsCardCountered()` 为真，走游戏真实反制分支（`await CardBeenCountered()` → 不创建 `CommandCardFinish` → 返回）。
- 实测（`C5D8D8AA…`，A 开探针 / B 不开，22:52:01 启动、22:53:58 关闭，各 2 胜；归档 `build/incoming/fullauto-0.4.6.36-20270102-2252-r45-counter/`，A 799,031 B `95198189…`、B 878,671 B `5C9CE9B0…`）：
  - `lifecycle_probe_counter_inject card=StoneAxe resolve=4e27f146`
  - `countered_start id=1 … card=StoneAxe enc=5000#1 dur=0.003 (等 CommandFinished 收口)`（CounteredPrefix 命中 resolve 帧）
  - `resolver_complete_no_finish id=1 … countered=1 dur=0.751 hpOps=0 scope=#S18`
  - `frame_closed id=1 … terminal=resolver_countered … hpEvents=0 hpSet=0 hpDelta=0 hpApply=1 controlSends=1`
  - `cmd_terminal type=CommandResolveCard scope=#S18 reason=completed`
  - A/B 各 2 胜、状态不一致 0/0、分叉 0/0；`unilease` A16/16、B12/12 全 completed。
- 说明：反制是**探针注入**（受控入口，与 r43 的 UniTask 探针同性质），不是正常对局自然遇到会反制的敌人（历史归档里 `EnemyIntentionCounterSpell` 仅出现 3 次，且未产生 `countered_start`）；但它走的是游戏自己的 `IsCardCountered()` 分支、真实 `CardBeenCountered`/`CounteredPrefix`/`resolver_complete_no_finish`/`resolver_countered` 收口链。

## 3. Running-at-cleanup（`finish_keep_running`）—— 探针 + 实机
- token `gameover_at_finish`：在 `CommandCardFinish.Execute` 前缀（Finish 正在执行、仍在队列中）调用真实 `PlayerCommandHandler.GameOverAndCleanAllCommand()`（即 `CommandGameOver.GameOver()` 内部那一句；`new CommandGameOver()` 会被插件 `DeathSync.GameOverPrefix` 在联机队友活着时**有意拦截**，所以直接调同一清理方法）。
- 实测（`5DEC3843…`，A 开探针 / B 不开，22:56:52 启动、22:58:38 关闭，各 2 胜；归档 `build/incoming/fullauto-0.4.6.36-20270102-2256-r45-gameover/`，A 679,418 B `FA9E6369…`、B 697,479 B `79CD3BE0…`）：
  - `finish_execute_start id=1 … card=StoneAxe … state=running scope=#S18`
  - `lifecycle_probe_gameover_inject finishObj=06635ea2 via=PlayerCommandHandler.GameOverAndCleanAllCommand`
  - `cleanup_candidate id=1 … reason=gameover_cleanup … executing=1 inQueue=1 state=finish_running`
  - `cleanup_begin id=1 reason=gameover_cleanup finishes=1 queuedUnstarted=0 running=1 queueLen=1`
  - `finish_keep_running id=1 … card=StoneAxe … reason=gameover_cleanup inQueue=0 executing=1`
  - `cleanup_confirmed id=1 reason=gameover_cleanup observed=1 cancelled=0 keepRunning=1 stillQueued=0 alreadyTerminal=0 unmapped=0 queueLenAfter=0 executingIsFinish=1 openFrames=1`
  - 之后该 Finish **继续跑完**：`finish_complete id=1 … hpOps=1 hpDelta=1 controlSends=2 scope=#S18` → `frame_closed id=1 terminal=finish_complete` → `cmd_terminal type=CommandCardFinish scope=#S18 reason=completed`
  - A `cleanup_begin=3`（`gameover_cleanup running=1 ×1`、`battle_over_cleanup finishes=1 queued=1 ×1`、`battle_over_cleanup finishes=0 ×1`）、`finish_keep_running=1`、`finish_complete=4`、`finish_cancelled=1`、`cmd_terminal_cleanup=7`；B `finish_keep_running=0`；A 状态不一致 1（@#8，本地 3/60 vs 对方「敌=分场」，前后 `同场座位变化(0,1)→重发敌人全量`）/ 分叉 0。
- 这验证了 `finish_keep_running` 分支：清队时正在执行的 Finish 不被取消、继续完成，且之后正常收口。

## 4. 最终版验证（`F1D64191…`，939,520 B，22:59:39 启动、23:02:21 关闭，约 2.7 分钟，两端探针均未开）
归档 `build/incoming/fullauto-0.4.6.36-20270102-2259-r45-final/`（A-host 1,390,155 B `058DCCB3…`；B-client 1,477,191 B `8D53420C…`）：
- 安装日志 `ResolutionTrace r45 已启用（173 个挂点…）`；**0 条 `lifecycle_probe_` / `unitask_probe_` 事件**（默认关闭）。
- A/B 各 3 胜；`unilease_begin/end` A **53/53**、B **48/48**，全部 `unilease_terminal:completed`；choose_session 8/8 与 6/6；`unscoped_shared_write` 0/0；A 状态不一致 1（@#8，本地 7/60 vs 对方 10/60，前后 `同场座位变化(0,1)`）/ 分叉 0，B 0/0。
- 归档的 counter / gameover 探针轮为中间构建（`C5D8D8AA…`、`5DEC3843…`），与最终版仅差安装日志标签文本。

## 5. 未覆盖 / 限制（如实）
- `counter_at_resolve` 与 `gameover_at_finish` 都是**探针注入**的受控样本：反制走的是游戏真实 `IsCardCountered()` 分支；GameOver 清队调的是真实 `GameOverAndCleanAllCommand()`，但**绕过了**被插件 `DeathSync.GameOverPrefix` 有意拦截的 `new CommandGameOver()` 构造链（联机下该构造本就被拦，属设计行为）。
- 正常对局里仍没有自然出现的反制或 Running-at-cleanup 样本；两者出现频率未知。
- 未新增挂点、未改 UniTask 模型、未改同步行为；`EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`。
- BattleScope 旧问题仍在（r45 探针轮与最终版 A 各 1 次不一致），属独立同步问题。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；zip 仍为 r31。

---

# 第十四次诊断（r46，2027-01-02 23:11–23:21）：反制探针改为仅置 `_isCountered` 标记（不调用游戏方法）；修正两处过期注释；BattleScope 旧账独立分析

**目的**：按 GPT 对 r45 的复审：① 核实并修正反制探针是否重复执行 `CardBeenCountered()`；② 修正 `gameover_at_finish` 的过期注释；③ 把 BattleScope 座位变化后的敌人全量重发问题作为独立同步问题分析。**不改 UniTask 模型、不新增挂点（仍 173 个）、不改同步行为。**

**构建**：最终交付版 `8457A042DE741691092B96545511336FCD1C9072DC94569A9224F7E561CD7C79`（939,520 B，173 挂点；安装日志 r46；`counter_at_resolve` 已改为仅置标记）；Core `FB98BE83…` 未变；**141 tests passed**。

## 1. 反制探针「重复调用 CardBeenCountered」核查（GPT 复审 §2）
- **两个同名但不同类的方法**（游戏反编译源码）：
  - `Card.CardBase.CardBeenCountered()`：`public void`，同步，只有 `if (RuleManager.Instance.ContainSpecialStrategy("CardCantBeCountered", …)) alterStrategy.AlterFeedBack(); else _isCountered = true;`；
  - `Command.CommandResolveCard.CardBeenCountered()`：`private async UniTask`，是反制动画/音效/换位置/`ResetCountered()` 的那一大段。
- `CommandResolveCard.Execute` 里 `if (_card.IsCardCountered()) { await CardBeenCountered(); return; }` 调的是**自己的** private async 版本；r45 探针反射 `card.GetType().GetMethod("CardBeenCountered")` 调的是 `CardBase` 的 void 版本。**所以 r45 并没有把同一个方法执行两次**，`await` 的也是另一份方法，不存在未观察的 awaitable。
- **但仍按复审建议收紧**：r46 的 `counter_at_resolve` 不再调用任何游戏方法，只反射 `CardBase._isCountered`（`private bool`）并 `SetValue(card, true)`；随后原始 `Execute` 自己检查 `IsCardCountered()` 为真，走且仅走一次游戏真实反制分支。这样也避开了 `CardCantBeCountered` 策略分支的额外 `AlterFeedBack()` 副作用。
- 实测（`8457A042…`，23:11:03 启动、23:12:43 关闭，A 开探针/B 不开，各 2 胜；归档 `build/incoming/fullauto-0.4.6.36-20270102-2311-r46-counter/`，A 580,636 B `6BA04986…`、B 652,847 B `371326DB…`）：
  - `lifecycle_probe_counter_inject … note=r46 探针仅置 CardBase._isCountered=true（不调用游戏方法）…`
  - `countered_start id=1 card=StoneAxe enc=5000#1`（CounteredPrefix 命中 resolve 帧）
  - `resolver_complete_no_finish id=1 countered=1 scope=#S18`
  - `frame_closed id=1 terminal=resolver_countered`
  - `cmd_terminal type=CommandResolveCard scope=#S18 reason=completed`
  - A `unilease` 13/13、B 12/12；状态不一致 0/0、分叉 0/0。

## 2. `gameover_at_finish` 注释修正（GPT 复审 §4）
- `ResolutionTrace.LifecycleProbe.cs` 顶部 XML 注释与 `ResolutionTrace.cs` 两处调用点注释，原先仍写「通过反射调用真实 `new CommandGameOver()`」，实际实现是直接调 `PlayerCommandHandler.GameOverAndCleanAllCommand()`（因为联机队友活着时 `new CommandGameOver()` 会被插件 `DeathSync.GameOverPrefix` 有意拦截）。r46 已全部改成实际实现。
- 回归（`8457A042…`，23:13:03 启动、23:14:40 关闭，A 开探针/B 不开，各 2 胜；归档 `...-20270102-2313-r46-gameover/`，A 572,421 B `A5EB03C1…`、B 584,426 B `559AACE3…`）：`finish_execute_start id=1 state=running` → `lifecycle_probe_gameover_inject via=PlayerCommandHandler.GameOverAndCleanAllCommand` → `cleanup_begin reason=gameover_cleanup finishes=1 running=1` → `finish_keep_running id=1 executing=1` → `cleanup_confirmed keepRunning=1` → `finish_complete id=1`；行为与 r45 一致。A 状态不一致 1（@#3，本地 3/40 vs 对方「敌=分场」，前后 `同场座位变化(0)→(0,1)`）/ 分叉 0。

## 3. 最终版回归（`8457A042…`，23:19:13 启动、23:21:39 关闭，约 2.4 分钟，两端探针均未开）
归档 `build/incoming/fullauto-0.4.6.36-20270102-2319-r46-final/`（A-host 1,124,904 B `80F6550A…`；B-client 1,229,875 B `359A7542…`）：
- 安装日志 `ResolutionTrace r46 已启用（173 个挂点…）`；**0 条 `lifecycle_probe_` / `unitask_probe_` 事件**。
- A/B 各 2 胜；`unilease_begin/end` A **37/37**、B **25/25** 全 `unilease_terminal:completed`；choose_session 6/6 与 6/6；`unscoped_shared_write` 0/0；状态不一致 0/0、分叉 0/0。

## 4. BattleScope 旧账：独立分析（r46 未改同步，仅取证）
- 现象（r45 最终版 @#8、r46 gameover 轮 @#3 等）：A 端日志反复出现 `同场座位变化（0）→ 下一轮重发敌人全量` 紧接 `同场座位变化（0,1）→ …`，随后报「状态不一致」；`对方 : 敌=分场` 说明采样时 `BattleScope.CountWithMe < RosterCount`（即 A 认为 B 不在同一场），而本地仍有怪。
- 已核实的链路（r47 更正：`InBattleSeats()` **没有** `NodeIndex` 兜底，只有 `SameBattleAs()` 有——两者是不同路径）：
  - 座签来自 `EnemySync.Tick` 的 `BattleScope.InBattleSeats()`（**严格**按 `PlayerStateSync` 心跳里的 `InBattle==1 && BattleId==myId` 过滤，**没有** `NodeIndex` 兜底——`NodeIndex` 兜底只在 `SameBattleAs()` 里，那是接收报文时的另一条判断路径）；
  - B 侧心跳的 `InBattle = EnemySync.AnyEnemy ? 1 : 0`、`BattleId = AnyEnemy ? SafeNodeIndex() : -1`（`PlayerStateSync.Capture`）——**`AnyEnemy` 是瞬时快照**；
  - 战斗开始/结束、地图切换、`MapEngage` 瞬间，B 侧 `AnyEnemy` 会短暂为 false，心跳发出 `InBattle=0/BattleId=-1` → A 的 `InBattleSeats()` 少一个座位 → 座签 `(0,1)→(0)`；下一心跳恢复后又 `(0)→(0,1)` → 每次都 `_lastSent=""` 触发全量重发。
- 全量重发本身是 `Sync.Send(EnemyStateAction)`（Control 通道，`IsValueKind(23)=true` 走 LWW）；HP 增量同样走 `Sync.Send`（Control 通道，见 r48 更正）——两者交错时全量可能把在途 delta 覆盖 → 采样时刻两端 HP 不同 → 「状态不一致」。
- 结论：这是**独立于诊断的同步问题**（心跳 `InBattle` 瞬时抖动 → 座签抖动 → 非定序全量重发与定序增量交错）。r46 未修（按复审要求不并入 UniTask/诊断主线），留待单独同步修复；可能方向：座签去抖/迟滞、或全量重发也走定序/或把「刚离开战斗」的心跳宽限一拍。
- 注：`r46 final` 与 `r46 counter` 两轮状态不一致 0/0；`r46 gameover` 轮 1 次（@#3，`敌=分场`），仍属该旧账。

## 5. 未覆盖 / 限制（如实）
- 反制、Running-at-cleanup 仍为**探针注入**的受控样本；正常对局自然出现频率未知。
- r46 未改 UniTask 模型、未新增挂点、未改同步行为；`EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`。
- BattleScope 旧账未修，仅分析。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；zip 仍为 r31。

---

## 3. BattleScope 竞态：全量快照覆盖在途增量（日志实证，GPT 复审 §3；通道口径经 r48 更正）
r45 最终版（`...-20270102-2259-r45-final/`）@#8（A 本地 7/60 vs 对方 10/60）的完整时间线（A=房主、B=客机）：

| 时刻（A 日志 / B 日志） | 事件 |
|---|---|
| A 23:00:50.306 | A `host_snapshot_send len=84`，`广播敌人状态：1:0,6,4/60`（A 当时本机 10/60） |
| B 23:00:50.321 | B 自己的 `CommandTriggeredRelic` 伤害触发：`hp_event_produced he=9 kind=deltaBatch deltas=1:3` → `hp_delta_batch_sent` → 本地 `段血 0,3,4 → 0,6,4（总 10/60）` |
| B 23:00:50.321 | **同一毫秒** B 收到 A 的全量快照并应用（`段血 0,3,4 → 0,6,4`）——B 刚写下的 `0,6,4` 被 A 的旧快照覆盖（A 发快照时尚未应用 B 的 Δ3） |
| A 23:00:50.338 | A 才收到 B 的 Δ3 并应用：`hp_event_received kind=deltaBatch from=1 … Applied`，A 本地变 7/60（10−3） |
| A 23:00:50.721 | A 报 `状态不一致 @#8`：本地 7/60（已应用 B 的 Δ3）vs 对方 10/60（B 被 A 的旧全量覆盖后停在 10/60） |

- **结论（r48 更正通道口径）**：全量快照（`EnemyStateAction`，kind 23）走 `Sync.Send` → `CoopRuntime.SubmitStateChange` → **Control 通道**（不进 ActionLog、不占全局 seq）；`IsValueKind(23)=true` → 走 `ControlOrder` LWW。**HP 增量（`EnemyHpDeltaBatchAction`，kind 42）同样走 `Sync.Send` → Control 通道**（`DamageEvents.cs` 第 213–215 行明确注释「仍走 Control 通道」；`Sync.SendOrdered` 当前**没有任何调用方**）；`EnemyHpSet`（kind 39）也走 `Sync.Send`（`EnemySync.EmitHpSet` 第 2132 行）。`IsValueKind` 白名单含 23/39、**不含 40/42**，所以 kind 42 连 LWW 判定都不经过。
- 即：两条 HP 路径都在 Control 通道，**kind 23 全量 与 kind 42 增量之间没有共享的因果序号 / revision 屏障**。快照在主机先发出，不代表它在客机先于客机自己的伤害结果生效——抵达顺序完全可能反过来。全量快照**确实覆盖**了在途的增量（r45 日志时间戳与段血值直接对应）。
- **两道闸门为什么没拦住**（GPT 点名）：
  - `CmdBusy()` 在 A 发全量的那一刻**必然为 false**（`EnemySync.Tick` 第 1251 行 `if (CmdBusy() || CommandSync.ApplyingRemote) return;`——若为 true 根本不会发出全量）；A 的 23:00:50.321 周期日志也写着 `命令忙=0 在途=0`。B 的 `CommandTriggeredRelic` 已在 B 侧执行完，但它的 Δ3 还在网络上，A 的 `CmdBusy()` 只看本地命令队列，看不到在途远端 Control 消息。
  - `CommandSync.ApplyingRemote` 只在应用**命令/出牌/意图/镜像**时置位（`CastSync`、`CommandMirror`、`CommandSync`、`IntentionSync`、`RequestCast`、`TurnGate`），**HP 增量（kind 42）的应用不经过它**——所以它也不覆盖「在途 HP 增量」。
  - 即：**没有机制**知道「网络上还有一笔我该先收到的 HP 增量」，全量快照就发出去了。
- **修法方向（r47/r48 未改同步，留待单独分支）**：不应只围绕 `CmdBusy()` 加等待条件（最多降低概率，不能保证消息已到达/应用）。倾向「遭遇内共享 HP revision」：每次 HP 设值或增量变更关联明确 revision，全量快照携带它所包含的 revision，接收端以 revision 判断快照与增量的先后、必要时重放快照之后的增量。revision 由谁分配、客户端增量如何进入权威序列，需结合现有 Control 通道与主机转发机制设计；**不建议直接把全量消息统一进 ActionLog**（之前已验证只定序 HP、不定序产生 HP 的根操作会引入新的语义问题）。

## 4. 最终版回归（`B8A82F62…`，23:36:49 启动、23:39:22 关闭，约 2.5 分钟，两端探针均未开）
归档 `build/incoming/fullauto-0.4.6.36-20270102-2336-r47-final/`（A-host 1,066,932 B `F263A414…`；B-client 1,350,993 B `B8C3DE94…`）：
- 安装日志 `ResolutionTrace r47 已启用（173 个挂点…）`；**0 条 probe 事件**；A/B 各 3 胜；`unilease` A **18/18**、B **24/24** 全 `unilease_terminal:completed`；choose_session 8/8 与 11/11；`unscoped_shared_write` 0/0；状态不一致 0/0、分叉 0/0。

## 5. 未覆盖 / 限制（如实）
- `_isCountered` 本轮运行时类型即 `CardBase`，未实际走到「派生类」分支（查找代码已不依赖具体类型）。
- BattleScope 竞态**未修**（r47 未改同步代码）；以上为日志实证的因果链，修法待单独同步分支。
- 反制/Running-at-cleanup 仍为探针注入的受控样本；`EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；zip 仍为 r31。

---

# 第十六次诊断（r48，2027-01-02 23:56–2027-01-03 00:01）：更正 HP 通道口径（两条路径都在 Control 通道）；`Sync.SendOrdered`/`ApplyHpDeltaBatch` 注释对齐实现；探针 inject 事件移到回读验证之后；README/REVIEW-BRIEF 文档同步

**目的**：按 GPT 对 r47 的复审：① 更正 findings/HANDOFF/REVIEW-BRIEF 中「HP 增量走 SubmitAction 定序通道（kind 40/42）」的错误口径——实际 `DamageEvents` 的 kind 42 与 `EnemySync.EmitHpSet` 的 kind 39 都调用 `Sync.Send` → Control，`Sync.SendOrdered` 无调用方；② 修正 `Sync.SendOrdered()` 与 `ApplyHpDeltaBatch()` 的过期注释；③ 把 `lifecycle_probe_counter_inject` 移到回读验证成功之后；④ 同步 README 的 79 tests → 141 与 REVIEW-BRIEF 标题日期。**不改 UniTask 模型、不新增挂点（仍 173 个）、不改同步行为。**

**构建**：最终交付版 `498923EEDAD1139E73E989E34A1DA5BCEB660F8ACB784347B0697E47CDC1509C`（940,544 B，173 挂点；安装日志 r48）；Core `FB98BE83…` 未变；**141 tests passed**。

## 1. 更正 HP 通道口径（GPT 复审 §1，关键）
逐行核对当前源码：
- `DamageEvents.cs` 第 213–215 行：`// 仍走 Control 通道（第 30 轮回退有序 HP…）` → `bool hpSent = Sync.Send(new EnemyHpDeltaBatchAction { … })`（**不是** `SendOrdered`）；注释 211 行也写「仍走 Control 通道，未改行为」。
- `EnemySync.cs` 第 2123–2132 行（`EmitHpSet`）：`// 2026-12-31 第 30 轮回退：HP 设值不再走有序动作` → `Sync.Send(new EnemyHpSetAction { … })`。
- `Sync.cs`：`SendOrdered` 全仓**没有任何调用方**（只剩定义，死代码）；`Sync.Send` → `CoopRuntime.SubmitStateChange` → `ExecuteControl` + `Session.Broadcast(NetMsg.Control)`，不进 ActionLog、不占全局 seq。
- `CoopRuntime.IsValueKind()`：白名单 `23,24,26,28,31,32,33,39`——含 kind 23（EnemyState）与 39（EnemyHpSet），**不含 40/42**。所以 kind 42 增量不仅不走 SubmitAction，也不经过 `ControlOrder` 的 LWW 判定。
- **结论**：`EnemyStateAction` 全量快照（kind 23）与 `EnemyHpDeltaBatchAction` 增量（kind 42）都在 Control 通道，两者之间**没有共享的 HP 修订号 / 因果序号**。r47 的覆盖现象（r45 @#8 时间线）不因此被推翻，反而更准确：快照在主机先发出，不代表它在客机先于客机自己的伤害结果生效——抵达顺序可能反过来。
- **修法方向**：不应只围绕 `CmdBusy()` 加等待条件（最多降低概率，不能保证消息已到达/应用）。倾向「遭遇内共享 HP revision」：每次 HP 设值或增量变更关联明确 revision，全量快照携带它所包含的 revision，接收端以 revision 判断快照与增量的先后、必要时重放快照之后的增量。revision 由谁分配、客户端增量如何进入权威序列，需结合现有 Control 通道与主机转发机制设计；**不建议直接把全量消息统一进 ActionLog**（只定序 HP、不定序产生 HP 的根操作会引入新的语义问题）。r48 未改同步，留待单独同步分支。

## 2. 代码注释对齐实现（GPT 复审 §1）
- `Sync.cs` 的 `SendOrdered()` XML 注释重写：标明「历史方法（当前没有调用方，勿按旧注释理解现状）」，说明第 30 轮回退到 Control、kind 42 同样走 Control、`IsValueKind` 含 23/39 不含 40/42、跨类型 HP 因果顺序无共享 revision。
- `EnemySync.cs` 的 `ApplyHpDeltaBatch()` 注释改为「一条原子消息（Kind 42，走 Control 通道 `Sync.Send`——不是有序动作）」，并注明它不在 `IsValueKind` 白名单、不进 ActionLog、与 kind 23 之间无共享 revision。
- 仅改注释，未改任何同步逻辑（`git diff` 中 `Sync.cs`/`EnemySync.cs` 只有注释行变化）。

## 3. 探针事件时序（GPT 复审 §2）
- `ResolutionTrace.LifecycleProbe.cs`：`lifecycle_probe_counter_inject` 从 `SetValue` 之前移到 `GetValue` 回读确认 `true` **之后**（与 `lifecycle_probe_counter_verify` 相邻）；写入失败时只出现 `lifecycle_probe_error`，不再先 inject 后 error。本轮成功样本行为不变（两行顺序变为 inject → verify，仍相邻）。

## 4. 文档同步（GPT 复审 §5）
- `README.md` 目录说明：`tests/ Core 单元测试（控制台，79 tests）` → **141 tests**。
- `docs/REVIEW-BRIEF.md` 标题：`（2026-12-31 快照）` → `（2027-01-03 快照，r48）`；正文「HP 增量走 Control」口径与 findings 对齐（若原文有「有序」表述一并更正）。
- findings 第十五次诊断 §3 与 HANDOFF §36 的通道口径已按 §1 重写（见 r47 段内「r48 更正通道口径」）。

## 5. 最终回归（`498923EE…`，940,544 B）
- **反制探针复跑**（23:56:38 启动、23:58:18 关闭，A 开探针/B 不开，各 2 胜；归档 `build/incoming/fullauto-0.4.6.36-20270103-2356-r48-counter/`，A 686,453 B `4E1AB1A9…`、B 746,212 B `4D5F9485…`）：`lifecycle_probe_counter_inject`（已在回读之后）→ `lifecycle_probe_counter_verify`（同一毫秒相邻）→ `countered_start id=1` → `resolver_complete_no_finish countered=1` → `frame_closed terminal=resolver_countered`；A `unilease` 20/20、B 16/16；状态不一致 0/0、分叉 0/0。
- **探针全关回归**（23:58:40 启动、00:01:15 关闭，约 2.6 分钟，两端探针均未开；归档 `build/incoming/fullauto-0.4.6.36-20270103-2358-r48-final/`，A 1,104,775 B `7143A67C…`、B 1,113,010 B `F4D0EB12…`）：安装日志 `ResolutionTrace r48`、173 挂点、**0 条 probe 事件**；A/B 各 3 胜；`unilease` A **31/31**、B **19/19** 全 `unilease_terminal:completed`；choose_session 9/9 与 8/8；`unscoped_shared_write` 0/0；状态不一致 0/0、分叉 0/0。

## 6. 未覆盖 / 限制（如实）
- r48 只改注释与文档、移动一条探针日志顺序；**未修同步**（HP revision 方案待单独同步分支）。
- 反制/Running-at-cleanup 仍为探针注入；BattleScope 竞态未修；`EnemySync` 修复仍在独立分支 `sync/enemysync-scaling-fix` @ `b8799ae`。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；zip 仍为 r31。


---

# 第十七次记录（r49，2027-01-03）：文档整理（r48 标题时间、README 阅读指引、同步分支 HEAD 说明）；HP revision 协议设计稿（只设计、不写实现）

**范围**：按 GPT 对 r48 的复审，r49 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不扩展 ResolutionTrace**；只做文档修正 + 同步线协议设计稿。

## 1. 三处文档修正（GPT 复审 §4）
- `RESOLUTION-TRACE-FINDINGS.md` 第十六次诊断标题：`2027-01-03 00:xx` → **`2027-01-02 23:56–2027-01-03 00:01`**（实际测试跨午夜：counter 轮 23:56:38–23:58:18、最终回归 23:58:40–00:01:15）。
- `README.md` 阅读指引：`重点读 §18–§23` → **`架构定案看 §18–§23；最新诊断与实测看 §24–§37`**。
- `README.md` / `docs/REVIEW-BRIEF.md` / `HANDOFF` 顶部当前状态：同步分支说明改为 **`sync/enemysync-scaling-fix` 分支（行为修复基线 `b8799ae`；当前 HEAD `d879302` 仅同步注释，无行为变化）**；历史记录里的旧 SHA 不改。`docs/SYNC-FIX-REVIEW.md` 与 `VERSION.txt` 的 r40 历史行仍写 `b8799ae`（那是行为修复基线，保留正确）。

## 2. HP revision 协议设计稿（同步线，只设计）
新增 `docs/HP-REVISION-PROTOCOL-DESIGN.md`，要点：
- **问题**：kind 23 全量 与 kind 42 增量都在 Control 通道、无共享 revision/因果序号（r47 实证 + r48 口径更正）。
- **推荐方案 A：主机权威 revision**（每怪一个 `hostNextRev[enemyId]`）：主机为自己与客户端产生的 HP 变更分配单调 revision；客户端本地先结算为乐观值并发 `ClientHpOp{baseRev}`，主机分配 rev、应用、广播 `(kind 42/39, rev)`；接收端按 `appliedRev` 判定——增量 `rev <= appliedRev` 丢弃、全量 `HpRev < appliedRev` 不覆盖、`HpRev >= appliedRev` 应用并推进；缺口缓冲/待补。**不推荐**各端独立计数器（GPT 指出的并发分叉）。
- 与现有 `EnemyHpSet.OrderKey`（`(ms<<8)|seat`）关系：revision 优先，`OrderKey` 保留诊断/回退；`DICE_COOP_HPREV=0` 一键回退。
- **未确认乐观操作**规则：客户端本地先结算但 `appliedRev` 不前进；收到主机全量 `HpRev >= baseRev` 时不得直接覆盖（否则重演 r45 @#8）——保留乐观值+pending op 等权威 rev，或「应用全量后重放未确认 op」。
- 待决问题（评审回答）：revision 粒度（每怪 vs 整场）、乐观值回跳是否可接受、`ClientHpOp` 走哪条通道、`OrderKey` 是否最终删、`ContentVersion` 是否 bump、丢包/缺口补齐上限、重连/换遭遇复位、主机侧 `Snapshot()` 取 rev 时与 `CmdBusy()` 的关系。
- 下一步：先评审定 §8 的 1/2/3/5 → 新开独立同步分支 `sync/hp-revision` 实现最小版本（不混诊断线）→ Core 单测 + 双开回归验证 r45 @#8 场景。

## 3. 未改 / 限制
- 未改任何代码、未新增挂点、未改同步行为、未扩展 ResolutionTrace；zip 仍为 r31；完整包仍是 r31。
- BattleScope 竞态**未修**（设计稿是其修复方向的协议化）；反制/Running-at-cleanup 仍为探针注入；`EnemySync` 修复仍在独立分支。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。


---

# 第十八次记录（r50，2027-01-03）：HP revision 协议设计稿 v2（请求—提交—确认—快照—重放状态机）；只设计、不改代码

**范围**：按 GPT 对 r49 的复审，r50 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**；只把 `docs/HP-REVISION-PROTOCOL-DESIGN.md` 从 v1 补成 v2（完整状态机）。

## 1. v2 补全了什么（对照 GPT 复审）
- **EncounterEpoch**：主机分配、随遭遇递增；revision 键 = `(EncounterEpoch, EnemyId, Revision)`，每怪独立；旧 epoch 迟到消息一律拒绝（不依赖节点下标/敌人 ID 不重复）。
- **Pending 层**：客户端状态拆为 `Authoritative State（authHp + appliedRev）` 与 `Pending Local Operations`；本地显示 = `Apply(authHp, pending)`。收到他人 `HpCommit` → 更新 auth、推进 appliedRev、**重放剩余 Pending**、静默写回；收到自己的确认 → 移除 Pending 再重放。GPT 的 Set7+Δ3 例子走查：最终主机 7 / B 7（旧草案会得 4）。
- **OpId**：`(PeerId, LocalOpSeq)`；主机 `opLog` 去重并重发同一 `HpCommit`；客户端凭 OpId 精确移除 Pending。
- **独立请求/提交通道**：`ClientHpOp` 走主机定向请求（`SendToHost`，不广播——因为现有 `OnRemoteControl` 会先转发后处理）；主机验证/定序/应用后广播 `HpCommit`（带主机算好的 `ResultSections[]`）；另有 `HpReject`、`HpSnapshotRequest`、`HpSnapshot`；建议新 `NetMsg` 35–39。
- **baseRev 冲突规则**：`BaseRev == hostNextRev` 直接应用；`<` 时 Delta/Set 均可在主机权威状态上重基（`Rebased=1`，以 `HpCommit.ResultSections` 定稿）；`>`/目标消失/段越界/epoch 不匹配 → `HpReject`，客户端回滚重算；`BaseRev` 真正参与验证。
- **快照**：`HpEpoch` + 每怪 `HpRev[]` + 每 peer `PeerWatermark[]`；**HpRev 只门控 HP**，意图/特殊状态沿用原判据（不整只怪跳过）；Pending 是否已包含由 `PeerWatermark` 判定（移除 `Seq ≤ watermark`，其余重放）。
- **主机内部缩放纳入 revision**：`HostInternalHpUpdate`（缩放/初始化/`SuppressHpEvents` 包住的写血）→ bump rev + `HpCommit{Internal}`；快照 HP 与 rev 同一一致性边界读取。
- **ContentVersion 7 → 8**；`DICE_COOP_HPREV` 为**主机决定的会话级模式**（握手下发，禁止 A 开 B 关）。
- **缺口恢复**：commitBuffer 有界 + 超时/超限 → `HpSnapshotRequest`；不能无限等待。
- **待评审问题**（§11）：Delta 重基语义边界、死亡/胜负副作用是否只认主机权威、per-peer 可靠有序假设、NetMsg 编号/是否复用 EnemyStateAction、主机自身乐观、快照与 commit 竞争、`OrderKey` 去留、快照请求风暴。
- **测试计划**（§12）：Core 单测（Pending 状态机、OpId 去重、watermark、epoch、内部缩放 bump）+ 双开实机（r45 @#8 场景、并发 Set/Delta、回血、分段归零、死亡边界、抖动重连、回退开关）。

## 2. 已冻结决策（按 GPT r49 复审 §四）
1. 每怪独立，键 `EncounterEpoch + EnemyId`；2. 乐观反馈 + Pending 重放，禁止直接覆盖；3. `ClientHpOp` 主机定向请求 → `HpCommit` 广播；5. `ContentVersion 8` 先要求双方一致；另：OpId、主机去重、`HpCommit` 带 `ResultSections[]`、快照 `HpRev` + `PeerWatermark`、缺口有限缓冲、内部写入纳入 revision、HpRev 只门控 HP。

## 3. 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- BattleScope 竞态未修（本设计稿是其协议化方向）；反制/Running-at-cleanup 仍为探针注入。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；下一步：评审 v2 §11 → 通过后新开独立分支 `sync/hp-revision` 做最小实现。


---

# 第十九次记录（r51，2027-01-03）：HP revision 协议设计稿 v3（Delta 重基语义分类、死亡链延迟门控、水位线/重连契约、NetMsg 独立消息）；只设计、不改代码

**范围**：按 GPT 对 r50（v2）的复审，r51 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**；只把 `docs/HP-REVISION-PROTOCOL-DESIGN.md` 从 v2 修订为 v3。

## 1. Delta 重基：不默认接受（GPT 复审 §1，阻塞项）
- 核实代码事实：`DamageEvents.Postfix` 是原版 `TakeDamage` 执行完后按段前后差算出的**已结算逐段差量**（`delta = snap.Values[i] - now[i]`，`From`/`To` 仅诊断）；`EnemySync.ApplyHpDeltaBatchArray` 对每段 `before - delta` 逐段 clamp，**不按新状态重新分配跨段伤害**。
- GPT 反例：基准 `[1,5]`→`[0,3]`，Delta `[−1,−2]`；主机先有他人操作到 `[0,5]`；直接重基得 `[0,3]`，而按当前状态重新结算 3 点伤害应为 `[0,2]`——**收敛≠语义正确**。
- v3 §5 分类表：
  - `Set`（绝对赋值）：`BaseRev == hostNextRev` 直接应用；`BaseRev < hostNextRev` **可重基**（主机当前 authHp 上 Set，`Rebased=1`）。
  - `DeltaBatch`（已结算差量）：`BaseRev == hostNextRev` 时须校验 `From[i] == authHp[段]`，不符 → `HpReject(StaleBase)`；`BaseRev < hostNextRev` → **不可重基 → `HpReject(RebaseUnsafe)` + `AuthSections`**；客户端移除 Pending、回滚到权威状态并重算显示（不重发旧 Delta）。
  - `DamageIntent`（原始意图，如「对怪 X 造成 N 点伤害」）：未来工作，主机可在当前状态重算——本期不实现，仅保留扩展位。
- `BaseRev > hostNextRev` → `HpReject(BadBaseRev)`；`BaseRev` 真正参与验证。

## 2. 死亡/胜负：原版 TakeDamage 路径的延迟门控（GPT 复审 §2，阻塞项）
- 核实原版链：`Character.TakeDamage` → `TakeDamageWithoutDefence` → `LoseLife` → `CharacterEnemy.SetHealthPoint` → `HealthSectionSubNumber` → `BreakEnemyCurrentHealthBar` → `CheckDeath()`（`CurrentHealthBarIndex >= sections.Count` 时）；`CharacterEnemy.CheckDeath()` → `new CommandEnemyDeath(this)` → `EnemyDieStart()`（async：`EnemyPerish` → `DeathLogic()` 设 `isDead=true` → `RemoveAllAbilities` → 1s → Destroy）；`Character` 构造里 `GameManager.Instance.LogicTickEvent += CheckDeath`（周期触发）；插件 `EnemySync.CheckDeathIfDead` 在远端 HP 应用后也调 `CheckDeath()`；`BattleManager.CheckWinOrLose` → `CommandBattleOver(true)` → `Win()`。
- 所以客户端本地 `TakeDamage` 时 `CheckDeath` **可能在发 `ClientHpOp` 之前就跑了**——只在静默写回处禁 CheckDeath 不够。v3 §6.5 规则：
  1. 客户端可即时显示乐观 HP 变化（含乐观归零的段值/血条）。
  2. 预测归零时**不允许**提前进入死亡/胜利结算链：在 `CharacterEnemy.CheckDeath()` 上做门控（Harmony prefix 或等价拦截）——当「该怪有未终结 Pending 且 `authorityDead` 为 false」时直接返回；同时门控 `CommandEnemyDeath` 构造（双保险）；覆盖 `TakeDamage` 内部、`LogicTickEvent` 周期、`CheckDeathIfDead`、`SetHealthPoint` 全部触发源。
  3. 死亡判定依据 = **主机确认的 HP**：`authorityDead[enemyId]` 由 `HpCommit` 的 `ResultSections` 全段 0（或权威快照/`HpSnapshot`）置位；客户端收到后允许 `CheckDeath` → 本地走一次原版死亡链；`BattleManager.CheckWinOrLose`/`CommandBattleOver(true)` 也要求权威确认（复用 `BattleAbort.WinPrefix` 拦截点）。
  4. **各端执行本地死亡链，由同一份权威结果驱动、每怪每 epoch 只一次**；不改成「只有主机 CheckDeath」（各端需维护自己的游戏实例；现有远端 HP 应用也调本地 CheckDeathIfDead）。
  5. 乐观归零被否决（`HpReject` / 后续权威 >0）→ `authorityDead` 保持 false，死亡从未发生，静默写回恢复 HP。
  6. 表现层：乐观归零可播受击/破段 VFX（不触发死亡）；死亡动画/`EnemyDieStart`/`CommandEnemyDeath`/`Win` 只在权威确认后执行。

## 3. 水位线与重连契约（GPT 复审 §3）
- 传输保证已核对：`SendToHost` 默认 reliable；LiteNet `ReliableOrdered`；Steam `k_EP2PSendReliable` 固定 channel 0 → per-peer 可靠有序成立，主机按接收顺序串行处理，前缀水位线成立。
- v3 补三个定义：`LocalOpSeq` 按 **(peer, enemy)** 连续递增、**只对实际发出的 HP 操作 +1**（不因其他事件产生空洞）；`PeerWatermark` = 主机已**终结**（`HpCommit` 与 `HpReject` **都算**）的最大连续 Seq；`PeerIncarnation` 防重连/重启后 PeerId 不变但 Seq 从头导致 OpId 冲突（主机握手分配/确认；旧 incarnation 请求 `HpReject(StaleIncarnation)`）。
- `opLog` 有界（512）淘汰规则：旧 OpId 即使不在 opLog，只要 `Seq <= terminatedWatermark` 主机也**禁止再次应用**；命中 opLog → 重发已存 `HpCommit`/`HpReject` 结论；已淘汰 → 回 `HpSnapshot`（当前权威 HP + 水位线）让客户端清 Pending。`terminatedWatermark` 与 opLog 独立。
- `HpSnapshot`（单怪）只携带该怪的 `Watermark`/`TerminatedOpIds`，**只清理该怪 Pending**，不误清其他敌人。

## 4. NetMsg 35–39 与独立 HpSnapshot（GPT 复审 §4）
- `Protocol.cs` 最后已定义 `HeadSeqSync = 34` → 35 `ClientHpOp`、36 `HpCommit`、37 `HpReject`、38 `HpSnapshotRequest`、39 `HpSnapshot` 可用（合并前检查并行分支占用）。
- `HpSnapshot` **独立**、不复用 `EnemyStateAction`：后者仍承担常规全量（HP+意图+特殊状态，扩展 `HpEpoch`/`HpRev[]`/`PeerWatermark`，**HpRev 只门控 HP**）；`HpSnapshot` 只做单怪缺口恢复。

## 5. 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- v3 仍为设计稿：§11 列 8 个待评审问题（`DamageIntent` 范围、`CheckDeath` 门控实现方式、`CheckWinOrLose` 门控与 `WinPrefix` 关系、reject 后表现回跳、`PeerIncarnation` 分配、`PeerWatermark` 数据量、主机 `authHp` 镜像、回退开关与 ContentVersion 8）；§12 测试计划含 Delta 重基分类与死亡门控用例。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；下一步：评审 v3 §11 → 通过后新开 `sync/hp-revision` 做最小实现。


---

# 第二十次记录（r52，2027-01-03）：HP revision 协议设计稿 v4（死亡状态机三状态拆分、CheckDeath 三层门控、WinPrefix 最终门控、表现分层）；只设计、不改代码

**范围**：按 GPT 对 v3 的复审，r52 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**；只把 `docs/HP-REVISION-PROTOCOL-DESIGN.md` 从 v3 修订为 v4。

## 1. 死亡状态机拆分（GPT 复审「关键修订」）
- `authorityHpDead[e]`：主机**最近权威状态**是否全段归零（`HpCommit.ResultSections` 全段 0 → true；>0 → false；权威快照/`HpSnapshot` 同）。
- `deathReleased[e]`：是否**满足死亡放行条件并已启动本地死亡链**（不是仅凭一次全段 0 commit 置位）。
- `deathCompleted[e]`：**本地死亡生命周期是否完成**（`DeathLogic` 已跑/`isDead=true`/`EnemyPerish` 完成；不依赖 `Destroy`）。
- **放行条件**：`authorityHpDead && pending[e].Count == 0 && !deathReleased[e]` —— 有未终结 Pending 先等它们终结；若后续权威提交使 HP 恢复 >0 → 撤销待死亡、不启动死亡链。反例（GPT）：B 有未确认 Set 7、主机提交全段归零 → `authorityHpDead=true` 但 `deathReleased` 保持 false；Set 7 被接受后 HP>0，不会出现「已死对象收到非零 HP」。

## 2. CheckDeath 三层门控（GPT 复审 §2）
- 核实反编译源码的 `CheckDeath` override 盘点：`Character.CheckDeath`（virtual 空）→ `CharacterPlayer`（玩家，不走本协议）→ `CharacterEnemy.CheckDeath`（`new CommandEnemyDeath(this)`）；子类 **`EnemySkeleton.CheckDeath`**（仅 `_headState==NoHead` 才 `base.CheckDeath()`）、**`EnemyBlankLayer.CheckDeath`**（**直接 `new CommandEnemyDeath(this)`、不调 base**）、`SummonBase.CheckDeath`（private，独立体系）；另 `EnemyPigKing`/`EnemyScareCrow`/`EnemySuperGoose` 覆写 `DeathLogic`。→ **只 patch 基类 `CharacterEnemy.CheckDeath` 会漏掉 `EnemyBlankLayer` 这类不调 base 的派生类**。
- v4 三层：**第一层**运行时反射盘点 `CharacterEnemy` 子类声明的 `CheckDeath` 并逐个 prefix（已知 `EnemySkeleton`/`EnemyBlankLayer`）；**第二层** `CommandEnemyDeath` 构造入口做最终门控（任何遗漏的 CheckDeath 也绕不过）；**第三层**以 `(EncounterEpoch, EnemyId)` 为键的死亡执行幂等（`deathReleased`/`deathCompleted`，多周期 `LogicTickEvent`/多 commit/重复快照只放行一次）。

## 3. 胜利判定：WinPrefix 最终门控（GPT 复审 §3）
- `WinPrefix`（`BattleAbort.cs` 233）作为**最终权威门控**；`CheckWinOrLose` 只负责避免过早反复发起 `CommandBattleOver(true)`；`CommandBattleOver(true)` 其他直接构造路径也须经过同一最终门控。
- 放行两条件：**A. 权威 HP/有效敌人集合**——当前遭遇参与胜负判定的敌人主机已确认死亡（`authorityHpDead`）**或**主机明确确认不再属于当前有效敌人集合（逃离/移除/召唤物清理等非死亡离场以**主机确认的有效敌人集合**为准，**不机械要求每只怪 `authorityHpDead=true`**）；**B. 本地死亡生命周期**——已权威确认死亡的敌人本地 `deathCompleted`（**不依赖 `Destroy` 完成**，`EnemyDieStart` 延迟 1s；维护独立权威战斗结束状态），且无可能改变胜负的未终结 Pending。两条件都满足才放行。

## 4. HpReject 后表现分层（GPT 复审 §4）
- 接受 HP/血条一次**回跳**，不做不可逆表现回滚：普通受击反馈可播、Reject 不强制撤销；HP/血条静默恢复权威值；**纯视觉破段**可先播、不要求反向播放，**会触发游戏逻辑/移除能力/改变敌人生命周期**的破段副作用必须服从权威确认；死亡动画/死亡链/胜利结算乐观阶段**不允许启动**、无需撤销。

## 5. DamageIntent（GPT 复审 §1）
- 本期不实现；**不在 `ClientHpOp` 中加入尚未定义行为的 `DamageIntent` 枚举值**（仅文档保留扩展说明）。`Set` 可重基、`DeltaBatch` 旧 revision 一律 `HpReject(RebaseUnsafe)`。

## 6. 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- v4 仍为设计稿：§11 仅剩实现期验证项（`PeerWatermark` 数据量、主机 `authHp` 镜像边界、回退开关与 ContentVersion 8、`PeerIncarnation` 分配、CheckDeath override 运行时盘点、`deathCompleted` 判定点、`WinPrefix`/`CheckWinOrLose` 分工、Reject 后 `Damage` 展示）；§12 测试计划补死亡状态机用例。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**；下一步：对 v4 死亡链状态机做短复审 → 通过后新开 `sync/hp-revision` 最小实现。


---

# 第二十一次记录（r53，2027-01-03）：HP revision 协议设计稿 v5（死亡终态 DeathCommitted、EnemyRosterRevision、deathCompleted 完成点、一次性放行权）；只设计、不改代码

**范围**：按 GPT 对 v4 的复审，r53 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**；只把 `docs/HP-REVISION-PROTOCOL-DESIGN.md` 从 v4 修订为 v5。

## 1. 死亡终态 `DeathCommitted`（GPT r52 §1，跨客户端在途 Set）
- 同一 `(EncounterEpoch, EnemyId)` 内，**主机正式提交全段归零即进入不可逆死亡终态** `deathCommitted[enemyId]=true`（`HpCommit` 带 `DeathCommitted=1`）。
- 之后**任何会把 HP 恢复为正数的 Set / 内部缩放写入一律拒绝** → `HpReject(TargetAlreadyDead)`；旧 `BaseRev` 的 Set 不能绕过终态重基；旧 `DeltaBatch` 本就 `HpReject(RebaseUnsafe)`。
- **主机接收顺序决定并发先后**：Set 先提交可能改变最终 HP；全段归零先提交则终态成立、后到 Set 被拒。消除「C 因全段 0 启动死亡链、B 的在途 Set 7 随后又被主机接受」。
- **换 epoch 才重置死亡状态**（`deathCommitted`/`authorityHpDead`/`deathReleased`/`deathCompleted` 全清）；复活需独立语义，本期不做。
- 各客户端仍等自己的 Pending 全部终结后才放行；`deathReleased`/`deathCompleted` 在 epoch 内单调、`deathReleased=true` 后不复位。
- §4.2 流程更新：第 7 步死亡终态拒收；第 12 步全段 0 置 `deathCommitted`；§6.2 更正：**收到零血 Commit 只更新 `authorityHpDead` 并调用 `TryReleaseDeath`，不直接触发死亡链**。

## 2. CheckDeath 三层门控（GPT r52 §2）
- 第一层：运行时反射盘点 `CharacterEnemy` 子类声明的 `CheckDeath`（已知 `EnemySkeleton`、`EnemyBlankLayer`），逐个 prefix；**prefix 只判断、不置位**。
- 第二层：`CommandEnemyDeath` 构造入口最终门控，**只有这一层负责原子置 `deathReleased=true`（一次性放行权）**，再允许构造。
- 第三层：`(EncounterEpoch, EnemyId)` 幂等。
- `SummonBase` 分类列入实现期核查（是否参与当前战斗的敌人集合/死亡结算/胜利判定）。

## 3. 权威敌人集合版本 `EnemyRosterRevision`（GPT r52 §3）
- 主机维护权威有效敌人集合，集合变化（死亡移除/逃离/移除/召唤物清理）时 `++enemyRosterRev`；随快照/提交下发，带 `EncounterEpoch`。
- 客户端**只有收到更新的权威集合版本**后才可认为离场生效——不能只靠客户端自己观察到怪物消失。
- `WinPrefix` 最终门控：A 条件 = `authorityHpDead` 或 `EnemyRosterRevision` 权威集合移除（不机械要求每只怪 `authorityHpDead`）；B 条件 = `deathCompleted` + 无可能改变胜负的未终结 Pending。
- 检查 `CommandBattleOver(true)` 到达 `BattleManager.Win()` 之前有无其他不可逆副作用（不能只挡最后 `Win()`）。

## 4. `deathCompleted` 实际完成点（GPT r52 §4）
- `deathReleased`：`CommandEnemyDeath` 最终门控成功时置位。
- `deathCompleted`：按 r52 反编译，`EnemyDieStart` 内 `EnemyPerish`（`allEnemy.Remove`）→ `DeathLogic`（`isDead=true`、`EnemyDieStart` trigger、`IntentionRemove`、`CampaignManager` 计数）→ `_dieMmfPlayer.PlayFeedbacks()` → `RemoveAllAbilities()` 都**同步**完成，之后才 `await UniTask.Delay(1000)` → `Destroy`。→ 在 `RemoveAllAbilities()` 之后（或 `DeathLogic`/`RemoveAllAbilities` postfix 组合）置 `deathCompleted=true`；**不等 1s 后 Destroy，也不单凭 `isDead=true`**（`isDead` 在 `DeathLogic` 里就设了）；若某 `DeathLogic` override 异步化，以实际完成点为准。

## 5. Reject 后区分游戏逻辑副作用（GPT r52 §5）
- 表现分层保持（接受 HP/血条一次回跳、不做不可逆回滚；纯视觉破段可先播、逻辑性破段副作用须权威确认；死亡链/胜利乐观阶段不启动）。
- 新增实现期核查项：本地 `TakeDamage` 已触发 `TriggerManager`（`CharacterLoseLife`/`DamageBeenDealt` 等）、能力/意图变更等**共享游戏逻辑副作用**不会因 `HpReject` 自动回滚——逐项分类哪些纯本地展示、哪些改变共享状态、哪些依赖原版命令同步不会重复/分叉，确保拒绝旧 Delta/死亡终态拒收后不留下无法修复的非 HP 状态差异（不要求本期实现 DamageIntent）。

## 6. 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- v5 仍为设计稿：§11 为实现期验证项；§12 测试计划补死亡终态/跨客户端竞态/`EnemyRosterRevision` 用例；下一步：v5 短复审 → 通过后新开 `sync/hp-revision` 最小实现。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。


---

# 第二十二次记录（r54，2027-01-03）：HP revision 协议设计稿 v6（主机本地死亡链同走终态、所有 Pending 终结路径统一 TryReleaseDeath、RequiredRosterRevision 最终版本屏障、共享副作用验收门槛）；只设计、不改代码

**范围**：按 GPT 对 v5 的复审，r54 **不改任何代码、不新增挂点（仍 173 个）、不改同步行为、不动诊断主线和 `sync/enemysync-scaling-fix` 分支**；只把 `docs/HP-REVISION-PROTOCOL-DESIGN.md` 从 v5 修订为 v6。

## 1. 主机本地死亡链同样遵守 `DeathCommitted`（GPT r54 §1）
- 主机本地原版 `TakeDamage → … → CheckDeath → CommandEnemyDeath` 与客户端走**同一套**三层门控；在主机正式提交死亡终态前，`CheckDeath`/`CommandEnemyDeath` 同样被拦。
- 主机本地零血时：先由 `HpCommit` 提交路径置 `deathCommitted[enemyId]=true`、`authorityHpDead[enemyId]=true`（广播 `HpCommit{DeathCommitted=1}`），再本机调用 `TryReleaseDeath(enemyId)`；第二层 `CommandEnemyDeath` 构造 prefix 取得一次性放行权（`deathReleased=true`）后才启动本地死亡链。
- 主机死亡终态后，本机任何正数 Set/内部写入（`HostInternalHpUpdate`）**在写入入口就阻止**（不调用 `SetSectionValue` 或可靠恢复权威零血），不能「先改游戏对象再只拒绝广播」。

## 2. 所有 Pending 终结路径统一调用 `TryReleaseDeath`（GPT r54 §2）
- §6.2 Commit、§6.3 HpReject、§6.6 快照/`HpSnapshot` 水位线清理、opLog 淘汰回 `HpSnapshot` 后的清理——**清理后都调用 `TryReleaseDeath(enemyId)`**。
- `TryReleaseDeath` 只做一次安全的条件重评估（`authorityHpDead && pending[e].Count==0 && !deathReleased` → 触发一次 `CheckDeath` 调用）；**真正 `deathReleased=true` 仍只由第二层 `CommandEnemyDeath` 构造 prefix 原子置位**（避免两处各自改状态）。
- §6.3 补：`HpReject` 也是 Pending 终结路径；`HpReject(TargetAlreadyDead)` 后按 5 重评估，本机不再保留会恢复正数的 Pending。

## 3. `RequiredRosterRevision` 最终版本屏障（GPT r54 §3）
- 客户端「已知最新 `EnemyRosterRevision`」不等于「主机当前最新」：主机决定战斗结束时生成**权威胜利确认**（`WinConfirm`，带 `EncounterEpoch` + **`RequiredRosterRevision`**；可随 `HpCommit`/全量快照携带，或独立小消息）。
- 客户端**只有收到的权威集合版本达到 `RequiredRosterRevision`**，且本地 `deathCompleted`/Pending 条件满足，才放行 `WinPrefix`；**不能仅凭 `rosterRev >= 本地已知` 通过**（客户端可能还没收到主机后续的 revision 9 逃离事件）。
- `CommandBattleOver(true)` 到 `BattleManager.Win()` 之前的其他不可逆副作用检查保持。

## 4. `deathCompleted` 完成点（GPT r54 §4）
- `RemoveAllAbilities()` 之后置位（不等 1s 后 Destroy、不单凭 `isDead=true`）；**若某个 `DeathLogic` override 有异步或提前返回路径，不能仅凭 `RemoveAllAbilities` postfix 认定死亡流程完成**——以实际完成点为准。

## 5. Reject 后共享游戏逻辑副作用——实现验收门槛（GPT r54 §5）
- 升级为**实现验收门槛**（不是清单即结）：逐项追踪本地动画/伤害数字（可保留）、HP/血条（静默恢复权威值）、已同步根操作副作用（确认各端只执行一次）、能力/意图/死亡计数等共享状态（验证拒绝后不分叉）、依赖 HP 归零触发的副作用（服从权威死亡终态）。
- 特别是 `HpReject(TargetAlreadyDead)`：若客户端已执行依赖死亡/破段的逻辑，必须有明确权威触发规则；**发现 Reject 后无法恢复的共享副作用，不得当偶发视觉差异接受**（可能长期分叉）——必须给权威触发规则或修复方案。

## 6. 实现顺序（GPT r54 建议）
- **先做独立 Core 状态机测试**（全段归零 → 跨客户端在途 Set → Reject → Pending 清空 → 死亡放行 → 死亡完成 → 胜利确认），再接入 Unity/Harmony 与双开实机。

## 7. 未改 / 限制
- 代码 0 改动、挂点仍 173、zip 仍 r31、二进制仍 r48 `498923EE…`；诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）均未动。
- v6 仍为设计稿（可进入 `sync/hp-revision` 最小实现）；§11 为实现期验证项/验收门槛；§12 测试计划以 Core 状态机测试优先；下一步：新开 `sync/hp-revision` 从 Core 状态机测试做起。
- **仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup**。


---

# 第二十三次记录（r55，2027-01-03）：HP revision 协议设计稿 v7（过期 HpReject 防回退、TerminatePending 统一封装、WinConfirm 权威胜利终态）+ 独立分支 `sync/hp-revision` 第一阶段：Core 状态机与第一批测试（只 Core，不接 Unity/Harmony）

**范围**：r55 两件事——① 按 GPT 对 v6 的复审把 `docs/HP-REVISION-PROTOCOL-DESIGN.md` 从 v6 修订为 **v7**，并清理 v6 三处文档重复；② 新开独立同步分支 **`sync/hp-revision`**（从 main `38fec94` 切出），**第一阶段只做 Core 状态机与测试**，不接 Unity/Harmony、不合并 main。

## 1. v7 三条协议边界（GPT r55 复审）
1. **过期 `HpReject` 不得覆盖较新的权威状态**（§6.3）：`reject.CurrentRev > appliedRev` → 才用 `AuthSections` 更新并推进 `appliedRev`；`==` → 只核对一致性（不一致 → `HpSnapshotRequest`）；`<` → 只终结对应 OpId、移除 Pending，**不覆盖 `authHp`、不回退 `appliedRev`**，然后重放剩余 Pending。Core 单测覆盖较新 Commit 与较旧 Reject 交错。
2. **`TerminatePending(opId, authorityUpdate)` 统一封装**（§6.2/§6.3/§6.6/§6.5）：删除 Pending + 更新权威状态 + `TryReleaseDeath(enemyId)` 是同一个操作；**包括 §6.2 的重复/旧 HpCommit 自回声确认分支**（清理 Pending 后也必须 `TryReleaseDeath`）；所有减少 Pending 的路径都走它。`deathReleased=true` 仍只由第二层 `CommandEnemyDeath` 构造 prefix 原子置位。
3. **`WinConfirm` 为权威胜利终态确认**（§4.7/§6.5 规则 7）：生成时固定 `EncounterEpoch` + `RequiredRosterRevision` 并确认该版本权威集合满足胜利；**进入终态后不再允许普通操作增加参与胜负判定的敌人**（若游戏允许则必须撤销旧确认重新生成）；客户端要求：匹配 epoch 的 WinConfirm、**完整应用对应权威集合版本**（`appliedRosterRev >= RequiredRosterRevision`，不是只收到更大的数字）、全部权威死亡敌人 `deathCompleted`、无可能改变胜负的未终结 Pending。
4. `deathCompleted`：`RemoveAllAbilities` postfix **不得无条件置位**——须确认属于对应 `(EncounterEpoch, EnemyId)` 的死亡链且 `EnemyPerish`/`DeathLogic`/必要同步副作用已执行；异步 override 以实际完成点为准。
5. 清理 v6 三处文档重复（§4.4 旧副本、§11 旧清单、§12 旧测试计划）；补上缺失的 `## 5.` 标题；主机 HP 写入源全部经过入口（难度缩放、人数变化重算、直接写段值、`SuppressHpEvents` 写血段）；验收分两层（Core 层 / 游戏集成层）。

## 2. `sync/hp-revision` 第一阶段：Core 状态机（只 Core）
- 新增 `src/Diceomancer.Coop.Core/HpRevisionStateMachine.cs`（纯逻辑、无 Unity/BepInEx 依赖）：
  - `HpRevisionHost`：每怪 `hostNextRev`、`authHp`、`DeathCommitted` 终态、`EnemyRosterRevision`、`WinConfirm`；`HandleClientOp`（epoch/incarnation/死亡终态/baseRev 规则）；`HostLocalSet`/`HostInternalHpUpdate`（终态后正数写入在入口阻止）；`IssueWinConfirm`/`TryAddRosterParticipant`/`InvalidateWinConfirm`。
  - `HpRevisionEndpoint`：两层状态（Authoritative State + Pending 重放）、`ReceiveCommit`（乱序 commitBuffer）、`ReceiveReject`（过期 Reject 三分支）、`ReceiveSnapshot`（HpRev 门控 + 水位线清理）、`TerminatePending`、`TryReleaseDeath`、`TryEnterCommandEnemyDeath`（第二层一次性放行）、`CompleteDeath`（死亡链上下文校验）、`CanReleaseWin`（四条 WinConfirm 条件）。
  - DTO：`ClientHpOp`/`HpCommit`/`HpReject`/`HpSnapshot`/`WinConfirm`/`HpOpId`/`HpOpKind`/`HpRejectReason`/`DeathChainContext`。
- **测试**：`tests/Program.cs` 新增 6 组（73 条断言），`dotnet run ... -c Release` → **214 passed, 0 failed**（原 141 + 73）：
  1. 全段归零 → B 的在途 Set 7 → `TargetAlreadyDead` → Pending 清空 → 死亡放行；
  2. 主机自身 TakeDamage → 正式 DeathCommitted → 本地死亡放行（含终态后主机写入源全部在入口阻止）；
  3. Pending 经 Commit / Reject / 快照水位线清理后都能重评估死亡（另含重复/旧 HpCommit 自回声确认分支）；
  4. `deathReleased`、`deathCompleted` 在 epoch 内只发生一次（+ 完成点前置条件校验、换 epoch 重置）；
  5. `WinConfirm` 的 `RequiredRosterRevision` 屏障及胜利终态（含「只收到更大数字不算」「必须完整应用」「pending 阻断」）；
  6. 较新 Commit 与较旧 Reject 交错时权威 HP 不回退（`>`/`==`/`<` 三分支）。
- 分支提交：**`f78c2db112164720aa3de4097549fd4fcea860b5`**（`feat(sync): HP revision Core state machine + first-batch tests (sync/hp-revision stage 1: Core only, no Unity/Harmony)`），已推 `origin/sync/hp-revision`；**未合并 main**。

## 3. 未改 / 限制
- **main 源码 0 改动**：挂点仍 173、二进制仍 r48 `498923EEDAD1139E73E989E34A1DA5BCEB660F8ACB784347B0697E47CDC1509C`（940,544 B）、zip 仍 r31；main 仍 141 tests passed（分支 214）。
- 诊断线与 `sync/enemysync-scaling-fix`（HEAD `d879302`）未动。
- 第一阶段严格只做 Core 状态机与测试：**不接 Unity/Harmony、不改同步行为、不合并 main**；`sync/hp-revision` 分支只有 Core 新文件 + `tests/Program.cs` 新测试。
- 仍不冻结协议边界、不启动 Ticket、不做正式 ResolutionGroup。

