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
