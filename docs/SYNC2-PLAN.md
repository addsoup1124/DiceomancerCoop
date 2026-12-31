# SYNC2 计划书（换心重构）

> **新会话先读 [HANDOFF-20261021-2115.md](HANDOFF-20261021-2115.md)** —— 那里是"当前状态 + 阻塞项 + 下一步精确落点"。
> 本文件是长期计划与里程碑。

> 2026-10-21 19:2x。**这份文件是"换心"重构的唯一进度真相**：新会话从这个文件接着做，
> 不要从聊天记录里找。总设计见 [COOP-DESIGN-STS2.md](COOP-DESIGN-STS2.md)，
> 归档与保留清单见 [ARCHIVE-20261021.md](ARCHIVE-20261021.md)。

## 0. 一句话目标

把"客户端抢跑 + 事后对齐"改成 **"请求 → 房主定序 → 两端按同一顺序执行"**；
把"传结果（血量绝对值）"改成 **"传输入（伤害变化量 / 设值事件）"**；
其余一切（动画、UI、玩法）不动。

## 1. 已定的事（不要再改）

| # | 决定 | 出处 |
|---|---|---|
| 1 | 地图**自由走，不投票** | 用户 19:2x |
| 2 | 事件**以后再说**，本轮不碰 | 用户 19:2x |
| 3 | 商店**不共享**（每个角色池不同） | 用户 19:2x |
| 4 | 宝箱**不做多人完成标记**：谁走到谁自己开，别人先开不影响 | 用户 19:2x |
| 5 | 客户端**不再本地先结算**：发请求 → 房主确认 → 才 `AddCommand` | 用户 19:1x |
| 6 | 开战前**一次性对齐**，范围比以前更全（含计数器） | 用户 19:1x |
| 7 | 只换同步核心（≈1.1 万行），其余 2.4 万行保留 | 本文件 §3 |
| 8 | 动画优先级最低；查清前保持关闭 | STATUS §0.0.1 |
| 9 | 不启动游戏做验证（除非用户明确要求） | 用户 19:2x |

## 2. 里程碑（按依赖顺序，一次只推一格）

| # | 里程碑 | 完成判据（可为静态检查） | 状态 |
|---|---|---|---|
| M1 | **伤害事件化 + 本地死亡判定** | `Combat.Character.TakeDamage` 前后快照 → 发 `HpDelta`；对端本地扣 + 总血≤0 调 `CheckDeath()`；`EnemyHpSetSync` 在伤害窗口内不再发绝对值 | **✅ 代码完成（19:35 编译通过，未真机验证）** |
| M2 | `AnyLivingEnemy` 改 `isDead`；`TurnGate` 删血量判据 | 判据里不再出现敌人 HP | **✅ 代码完成（同上）** |
| M3 | `ActionGate`（请求-确认）+ `OrderEngine` | 客户端不再抢跑；拒绝可回滚 | **✅ 完成；2026-10-22 12:2x 起默认开**（急停 `DICE_COOP_REQCAST=0`）。`Commit` 只排 `_toEnqueue`，下一帧 `Tick` 在解队之外入队（无重入） |
| M4 | `CombatAlign`（含 4 个计数器） | 开战前对齐清单逐项有日志 | 待做 |
| M5 | 动作类型全量纳入（遗物/改骰/商店/篝火/选点） | 每个 `CommandXxx` 有明确归属（见 ACTION-INVENTORY） | **范围已改（见 §2.4）** |
| M6 | `Checksum` + `Waiters`（掉线视为完成） | 三个等待点都有掉线分支 | **范围已扩（见 §2.3）** |
| M6a | **等待点 P0 修复**：统一定义"对端是否还在" + 6 个永久挂起 | 由 `docs\WAITERS.md` 驱动 | **W1/W2/W3/W4/W16 + Reset 已完成；W15 定案（12:4x）：不加超时自动复活，改为「换图短休前统一救起」（`MapChangeRevive.cs`）+「任意篝火可救人」；W9/W10 待做** |
| M7 | 退役 `Replay*` / 幽灵牌 / `OrderBook` | 文件移入 `_legacy/`，编译通过 | 待做 |

### 2.3 M6 的真实范围（`docs\WAITERS.md`，19:30 盘点）

盘点结果：**等待点 27 个，无任何超时的 10 个，其中"掉线会把玩家永久挂起"的 6 个**。
计划书原来写的"M6 = 三个等待点"是**低估**，实际是 10 个无超时点 + 3 个半兜底点。

**P0（必须最先修）**

| # | 位置 | 症状 |
|---|---|---|
| W15 | `DeathSync.cs:233-236` | 独自倒下等篝火救，没有兜底复活 |
| W16 | `DeathSync.cs:124-153/156` | `TeammateAlive()` 把心跳断的队友当**活着** → `AllDown()` 永远 false → Game Over 被永久拦下。与 W15 合成最严重死锁：**既救不了也结束不了** |
| W2 | `HomeGate.cs:140-148/231-235` + `RunSync.cs:121-131` | 房主永久等 `Step=9` 种子回执 |
| W3 | `HomeGate.cs:167/245-265` | 客人永久等种子，且**不会主动要**（重发链路要求 `SeedArrived` 才启动 → 逻辑死锁） |

**P1**：W1（准备房间"出发"永久禁用）、W4（等 `Step=4`）、W9/W10（`ActionLog` 等序号/空洞，零超时）。

**总病根（§6 给了可直接用的代码）**：仓里有**三套互不相通的"掉线"定义** ——
`PlayerStateSync.StateOf == null`（8 秒心跳）、`rt.Roster.Contains`、`Reconnect.Suppressed`。
**房主掉线时客人侧名单永远不会收缩**，所以凡只遍历 `Roster` 的"全员齐了吗"对房主掉线全部失效。

**修法（M6a 第一步）**：加一个统一判据
`Waiter.PeerGone(seat) = (!roster.Contains(seat)) || PlayerStateSync.StateOf(seat) == null`，
把所有 `All*` 判定与 `TeammateAlive` 改走它；然后逐条补"掉线 → 视为完成"。

**另一方面**：`TurnGate` 是**全仓唯一写对的掉线分支**（8 秒心跳 + 60 秒房主强制），可以作为模板。

### 2.1 M1/M2 落地清单（已改的文件）

| 文件 | 改了什么 |
|---|---|
| `DamageEvents.cs`（**新增，放在插件根目录**） | `Combat.Character` 的 `TakeDamage` / `TakeDamageWithoutDefence` / `TakeBreakGuardDamage` 上开窗口：prefix 快照各段血、postfix 算差值并按段发 `EnemyHpDeltaAction`；`InDamage` 给 `EnemySync` 判断"这次写入是伤害" |
| `GameAdapterBridge.cs` | 新增 `ActionKind.EnemyHpDelta = 40` + `EnemyHpDeltaAction{EnemyId, Section, Delta, From, To, FromPeer, Cause}` + 分发 case |
| `EnemySync.cs` | 新增 `BattleIdOf` / `SnapshotSections` / `EnemyById` / `ApplyHpDelta` / `CheckDeathIfDead` / `EnsureDeathRefs`；`OnNumberWritten` 在伤害窗口内**不发绝对值**；`ApplyHpSet` 应用后补 `CheckDeathIfDead`；`AnyLivingEnemy` 改用 `isDead`（拿不到才退回 hp 判据）；`SuppressHpEvents` 改 internal |
| `TurnGate.cs` | **删掉** `meInBattle && !living → 放行` 那条判据（它拿"怪还活着"当"要不要等队友"，导致回合验证被静默放行） |
| `CoopHooks.cs` | 安装 `DamageEvents.Install(harmony)` |

### 2.2 构建坑（务必记住）

- **`build-nonugget.ps1` 只扫插件目录一层**（`Get-ChildItem ... -Filter *.cs`，没有 `-Recurse`）。
  所以子目录里的 `.cs` **不会被编译**（表现为 `error CS0103: 当前上下文中不存在名称`）。
  → 新增文件一律放在 `src\Diceomancer.Coop.Plugin\` 根目录，别建子目录（除非同时改构建脚本）。
- 构建产物：`DiceomancerCoop.dll` + `Diceomancer.Coop.Core.dll`，**两个都要拷到两个客户端**。

### 2.4 M5 的真实范围（`docs\ACTION-INVENTORY.md`，19:45 盘点）

盘点：命名空间 `Command` 下 **42 个入队命令**（41 个构造即入队），另有 41 个 `SubCommand*`（不单独入队）。
分类：**P 私有 12 · S 影响共享 3(输入)+16(下游) · V 设值 3 · N 不用管 8**。

**结论一：`SyncPolicy` 里 6 条 `Sync=true` 今天一条都没生效。**
`CoopHooks.cs` 里"通用命令镜像已退役"，全文没有 `CommandMirror.Install(...)`，只有 `LogTable()` 还在打日志。
→ **M5 不是"补几个命令进通道"，而是"先决定同步模型"**（这轮已经决定：请求-确认 + 事件，不再用命令镜像）。

**结论二：真正必须进定序通道的只有 3 个。**

| 命令 | 现状 |
|---|---|
| `CommandCastCard` | ✅ 已走 `CommandPlay` + `OrderBook`（M3 会改成请求-确认） |
| `CommandEndTurn` | ✅ 已用 `TurnReady`/`TurnGate` 闸门，**别改回镜像** |
| `CommandMoveToNewChapter` | ❌ **唯一还缺的**：换章会重建整张图，`MapTape` 必须同点重放 → **M5 第一优先** |

**结论三：17 个 `S↓`（下游后果）绝不能入网**，入了就是执行两次：
`CommandBattleOver / CommandEnemyDeath / CommandResolveCard / WorldPhase / TransitToSpecificScene …`

**结论四：`SyncPolicy` 该按"改的是谁的东西"判，不是按"谁按的"。** 建议改 4 条：
`ConvertCardToMana`（手牌/法力私有）→ false、`ConstructCard`（IL 证明是邻牌施放的下游）→ false、
`Rest`（IL 只有自己的血/状态/触发）→ 倾向 false、`ChooseMapNodeForTravel`（纯本地输入，且我们地图是自由走）→ **必须 false**。

**结论五：V 类在顶层只有 3 个，真正的设值在 `SubCommand` 层 6 个类型** ——
现有 `EnemyHpSetSync` 挂 `RNumber.SetNumberRegular` postfix 的方向是对的（M1 又在其上加了"伤害走变化量"的分流）。

**顺带查实的死代码**：`CommandSmallGame`、`CommandCleanCorruption`（全程序集 0 处 `new`）。
`HOOKS.md` §7.10 把 `CommandSmallGame` 当"私人进度命令"是错的；真小游戏入口是
`SmallGameManager::SetCurrentSmallGameAndStartGame`。

---

## 3. 代码处置

- 新核心目录：`src/Diceomancer.Coop.Plugin/Sync2/`
- 旧归档目录：`src/Diceomancer.Coop.Plugin/_legacy/`（不删，仅移入）
- 保留不动：`StaticReferences`、`ObjectRefs`、`RandPin`、`RandomTape`、`MapTapeFlow`、`MapSync`、`MapMarkers`、`CorruptionSync`、`CorruptionSpeed`、`TeammatePanel`、`LobbyUI`、`NativeSkin`、`DiceBudget`、`DeathSync`、`ReviveSync`、`RestHooks`、`SeedGate`、`HomeGate`、`RunBootstrap`、`RunSync`、`AutoPilot`、`AutoLink`、`LobbyFlow`、`Reconnect`、各 Probe/Trace/Dump

## 4. M1 的具体设计（正在做）

### 4.1 事实（已用 IL 核实）

| 事实 | 证据 |
|---|---|
| `Combat.Character.TakeDamage(Combat.Damage)` 有实现；**`Combat.Enemy.CharacterEnemy` 不重写它** | `acs_dmg.py`：Character rva=303736，CharacterEnemy 无该方法 |
| `Combat.CharacterPlayer` **重写了** `TakeDamage` / `TakeDamageWithoutDefence` / `CheckDeath` / `SetHealthPoint` | 同上（rva 307501 / 306443 / 307237 / 307376） |
| `CharacterEnemy` 重写了 `CheckDeath` / `DeathLogic` / `SetHealthPoint` | rva 322789 / 322556 / 319368 |
| 血量写入唯一入口仍是 `RNumber.SetNumberRegular(int,bool)` | 我们已有的 postfix 补丁 |
| 敌人血是分段 `healthSections[i]`（`EnemyHealthSection`），不是 `RNumber` | `EnemySync._sectionsField` 注释 |

**推论**：要"只在敌人受伤时开窗口"，打 `Combat.Character::TakeDamage` 就够（玩家走自己的重写，不受影响）。

### 4.2 实现

1. `Sync2/DamageEvents.cs`
   - `Install(harmony)`：给 `Combat.Character::TakeDamage` 挂 prefix/postfix（支持嵌套计数）
   - prefix：按 `CharacterEnemy.GetEnemyBattleUniqueID()` 记下**每段血**
   - postfix：算每段差值 → 广播 `HpDeltaAction{ EnemyId, Section, Delta, From, To }`
   - `InDamage` 供 `EnemyHpSetSync` 判断（窗口内**不发绝对值**）
2. 对端应用：`cur = clamp(cur - Delta, 0, max)` → 总血 ≤ 0 → 反射调 `CheckDeath()`
3. 绝对值路径（骰子/遗物/卡牌设值）：应用后同样补 `CheckDeath()`
4. 日志：每次应用打一行 `[伤害] 怪#id 段i -N（from→to）`，便于双开核对

### 4.3 风险

- `TakeDamage` 是**同步**方法，但可能内部 await（如果返回 UniTask → 我们读到的参数类型会不同；实测返回 void，安全）
- `CheckDeath` 是 protected → 反射需 `NonPublic|Instance`
- 治疗/回复也要走同一套（Delta 为负）
- 破防伤害 `TakeBreakGuardDamage` 在 `Character` 上也存在（未重写）→ 同样纳入窗口

## 5. 给别人接手时的最短路径

1. 读本文件 §4 → 看 `Sync2/DamageEvents.cs` 当前实现
2. `.\build-nonugget.ps1 -RunTests -BuildPlugin`（0 error 才能继续）
3. 判断当前里程碑：看 §2 表格的"状态"列
4. 不要动 §3 里"保留不动"的文件，除非有明确的判据要求

---

## 6. 远端施放动画（C 档，2026-10-21 22:2x 定案，**未实现**）

> 背景：用户要的是"**对方打牌时，我这边也看得到他那张牌的施放特效**"（原始目标）。
> 这条一直做不稳，所以先退到 B 档（只让敌人对共享伤害做出受击反应）。
> **B 已实现**（`EnemySync.PlayHitFeedback`：`CharacterEnemy.PlayLoseLifeAnimation()`
> + 段被打空时 `AnyHealthBarBrokenTrigger()`，纯表现、失败只记日志）。
> C 档的设计与已知雷区记在这里，以后单独做，不要混进 B。

### 6.1 为什么以前炸

两条互不相干的原因，当年被混成一条：

1. **游戏自己的枚举 bug**（实证：用户贴的完整栈 + `ildump`）
   ```
   InvalidOperationException: Enumeration already finished
     Array+InternalEnumerator`1.get_Current
     Utilities.ShufflingExtension.Random[T](IList[T])          ← 只是 list[rng.Next(count)]
     VFX.AnimationManager.GenPlayAnimationInfoByAnimationInfo
     Card.CardBase.CardResolveAndCardFeedback
   ```
   真凶在 `EffectAnimationInfo::GetStandardAnimationSos` 的
   `foreach (var path in standardAnimationPaths)`（IL：`ldfld` → `GetEnumerator` → `get_Current` / `MoveNext`）。
   **那是游戏自己的 bug**，只在联机这种"牌被我们经手过"的路径上被踩到。
2. **对端"用残缺数据重建一张牌再交给游戏结算链"**：对端根本没有这张牌，
   SO / 动画池可能对不上，重建出来就是坏输入。

### 6.2 C 档的做法（结论：只借外观，不借结算）

- **不要**在对端构造 `CommandCastCard`，**不要**进 `CardResolveAndCardFeedback`；
- 只做表现：拿到对方的 `(CardSoName, 目标, 骰面数字)` → 造一张**纯外观牌**
  （`CardManager.GenerateCardObjFromCardInfo`）→ 走 `CastSync` 的 DisplayOnly 路径；
- 播施放动画时**必须走 `AnimationGuard.SafeStandardSos`**（按下标读
  `standardAnimationPaths` 这个 `List<string>`，`LoadAnimationSo` 逐个加载），
  **绝对不能调游戏的 `GetStandardAnimationSos()`** —— 那就是 6.1 的坑；
- 失败一律降级为"只重绘卡牌"，不抛异常、不阻塞命令队列。

### 6.3 前置条件 / 判据

- [ ] B 档跑稳（受击表现不引发任何异常，日志 `[Coop][伤害] 受击表现句柄：…OK`）
- [ ] `AnimationGuard` 的自播路径在本地牌上验证过（日志 `标准动画配置：N 条路径，成功加载 M 个`）
- [ ] C 档实现后：对端日志出现 `按顺序重放同伴出牌：座位X 第Y步「Z」`，且
      **没有** `Enumeration already finished`、没有 `未定序/重放` 的告警

### 6.4 顺带记下的两个字段事实（踩过）

- `EffectAnimationInfo.standardAnimationPaths` / `extraAnimationPaths` 的签名是
  `06 15 12 … 0e` = **`List<string>`**，不是 `string[]`（写成 `as Array` 永远得到 null，
  表现是"动画配置是空的`"——排查时被这个骗过一次）。
- `CharacterEnemy.PlayLoseLifeAnimation` / `AnyHealthBarBrokenTrigger` /
  `BreakHealthBarDesPop` 的签名都是 `20 00 01` = **无参、void**。

---

## 7. 商店卡死/崩溃：定性与最终修法（2026-10-21 22:5x，**已实测两次进店通过**）

> 这条被两个会话反复"修好又复现"过，所以把**结论**和**为什么之前的修法都不成立**写清楚，
> 下次别再重走一遍。

### 7.1 唯一真实的病灶

```
StoreManager.StoreInitialize()
  → welcomeDialogue.Random()          ← ShufflingExtension.Random<T>(IList<T>)
  → 抛 InvalidOperationException: Enumeration already finished
     （另一种表现是原生 0xC0000005 + params[0]=8 执行越权，栈顶同样是 Random<T>）
  → CommandTransitToSpecificScene.Execute() 这条 async 命令 faulted
  → 队首永远不返回：主机"命令队列忙 20 秒+"、客机主线程卡死在 OrderBook.ExecuteNewCommand
```

**一个挑台词的调用，把整条命令队列带死** —— 这就是所有"卡死"的唯一根。

### 7.2 为什么之前的修法全都不成立（别再试）

| 试过的 | 为什么没用 |
|---|---|
| 商店种子改成确定值（`StoreSeed`） | 崩与种子无关：两端种子相同也崩 |
| 换掉 `ShufflingExtension.rng`（新对象 / GCHandle 强根 / 不重写） | 崩的是**那次虚调用**本身，不是对象新旧 |
| `StoreInitialize` 挂 finalizer 吞异常 | 接不住**原生**崩；且吞整个初始化会留下半初始化（俄语界面） |
| 打开放泛型 `Random<T>` | Harmony `IL Compile Error` |
| 命令边界 finalizer（`CommandTransitToSpecificScene/…MoveNext`） | 接得住托管异常，接不住原生 AV；**保留**（仍是有效防线） |
| 过场动画 `CommandSceneTransitAnimation.Execute` 早退 | 只解决"淡入淡出 await 不回"，**保留**（有效防线） |

### 7.3 最终修法（三层，互相独立）

1. **根**：`StoreWelcomeFix.PatchClosedRandom` —— 用 `MakeGenericMethod(元素类型)`
   打**闭合实例** `Random<Dialogue>`，前缀直接 `list[0]` 并返回 false。
   元素类型从 `StoreManager.welcomeDialogue` 的字段类型取（`List<Dialogue>`），不靠猜。
   **这一句被整句替换掉，`ldsfld rng` / `callvirt Next` 都不再执行** ⇒ 那颗雷不存在了。
   实测 `StoreManager` 里所有台词列表的元素类型都是同一个 `Dialogue`，一句补丁全覆盖。
2. **边界**：`CommandTransitToSpecificScene/<Execute>d__2::MoveNext` 的 finalizer，
   只接"Enumeration already finished"，接住后让 UniTask 正常完成（队列不死）。
3. **过场**：`CommandSceneTransitAnimation.Execute` prefix 返回 false ⇒ 返回 `default(UniTask)`
   = 已完成，不再 await 淡入淡出（那两个 UniTask 是队列里唯一会挂的 await）。

代价：商店欢迎语固定第 0 句；进/出场景没有黑屏淡入淡出（瞬间切换）。

**验证判据**：一次会话内**连续进两次商店**、能买/刷新/升级骰子/离开 = 通过（22:5x 已达成）。



## 8. UI 素材策略：先"做一次再复用"，AssetBundle 留作备选（2026-10-22 定）

用户 m02241 质疑过一件事：「复活卡 / 小人标识 / 主菜单项，不会都是每次当场克隆吧？」
—— 在此之前确实有当场克隆（复活卡每次进篝火都 `Instantiate` 一次原生卡并逐组件剥行为）。

### 8.1 现在的做法（已实现，就是"预置"的运行时等价物）

新增 `src\Diceomancer.Coop.Plugin\UiRecycle.cs`：一个挂在 `DontDestroyOnLoad` 下的
「停靠场」。做好的界面元素用完 `SetActive(false)` + `SetParent(停靠场)` 收进去，下次
`SetParent(新场景的同一列)` + `SetActive(true)` 挂回来 —— **全程没有 `Instantiate`、没有逐组件反射**。

| 元素 | 第一次 | 之后 |
|---|---|---|
| 篝火「复活队友」卡 | 第一次进篝火时克隆一张原生卡、剥掉 `RestOptionBase` 行为、改成我们的 Button | 每次进篝火只挂回去 + 按原生卡实际间距对齐位置 |
| 地图小人 | 素材第一次出现时克隆一份并剥掉 Animator/Collider ⇒ **净化模板** | 每个座位、每张地图从模板 `Instantiate`（不再反射、不再改层） |
| 主菜单「联机游戏」 | 第一次进主菜单克隆一项 | 离开主菜单只收起；回来只挂回去 |

两个配套细节：
- 篝火关闭侧在 `RestSceneManager.Close` 上同时挂了 **prefix**（趁场景没销毁先把卡收走，
  否则后置时卡已经是"待销毁"的层级成员，跟着场景一起没）和 postfix（状态清理 + 兜底）。
- 卡片位置不再用常数（以前的"一格 160px"是错的，格子间距随分辨率/缩放变）：
  父节点有 `LayoutGroup` 就交给它重排，否则按**原生卡之间的实际 anchoredPosition 差**往后推一格。

### 8.2 为什么不能真打成 prefab 资源（实测依据）

- 本插件是运行时注入的 BepInEx 插件，**没有自己的 AssetBundle**，游戏走 Addressables catalog，
  外部资源包不会被加载。
- `Diceomancer_Data\StreamingAssets\aa\catalog.json` 里能按地址直接载的只有
  `Prefabs/ChapterMap/*`、`Prefabs/Background/*`、`Prefabs/SmallGame/*`、
  `ScriptableObjects/Cards/*`、`ScriptableObjects/EnemyEncounter/*`、`ScriptableObjects/Nodes/Rest Point`
  —— **没有**篝火选项卡的 prefab，也没有主菜单项 prefab。它们是场景里的实例，只能从实例克隆。
- 本机工具链：无 Unity Hub / Unity Editor 2022.3.3f1、无 AssetRipper / AssetStudio。
  做 bundle 必须先有编辑器 + 资产导出，这一步不是改几行 C# 能替代的。

### 8.3 备选方案：自建 AssetBundle（用户定：**暂时不做，先记在这里**）

触发条件（满足任一条再做）：
1. 需要界面元素"游戏启动即在"（不等第一次进篝火/进主菜单）；
2. 需要独立皮肤/独立卡面（不再依赖游戏素材）；
3. 游戏侧素材被卸载导致停靠场里的对象失效。

做法（需要在装了 Unity 2022.3.3f1 的机器上做）：
1. AssetRipper 从 `Diceomancer_Data\resources.assets`（1.85 GB）导出 `Rest.RestOptionBase`
   的卡 prefab、卡框/卡背 Sprite、主菜单项 prefab；
2. Unity 里建一个最小工程，把这些资产放进一个 AssetBundle，`BuildAssetBundle`；
3. 插件启动时 `AssetBundle.LoadFromFile(<插件目录>/coopui.bundle)`，把卡/菜单项做成常驻对象
   （直接 `Instantiate`，不再需要停靠场回收）；
4. 卡上的点击仍然全是我们自己的 `Button`（bundle 里的卡没有 `RestOptionBase`）。

体积预估（用户问过"不会大很多吧"）：

| 项 | 预估 |
|---|---|
| 卡面/卡框/图标图集 | 1~3 MB |
| TMP 中文字形图集（自带字体时必须一起打） | +15~40 MB |
| 只打卡面、字体运行时借用（跨 bundle 引用不允许，需运行时绑定） | < 1 MB |

**结论（08.3 未启动）**：现在的"做一次再复用"已经把每次使用的成本降到 0，
与预置资源的差异只剩"什么时候存在"，所以不算欠账，记为可选优化。