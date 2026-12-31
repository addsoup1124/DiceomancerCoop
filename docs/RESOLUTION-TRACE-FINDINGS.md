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
