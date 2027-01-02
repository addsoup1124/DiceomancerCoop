# DiceomancerCoop — 0.4.6.36

非官方《Diceomancer》联机协作 + 自动玩家 mod 的源码仓库（仅供审阅/开发）。
与 UltraPiggyStudio 无关；仓库**不包含**任何游戏本体文件、反编译源码、游戏 DLL 或本地化资源，也不包含运行日志/存档/配置。

当前快照：2027-01-03，0.4.6.36，插件源码对应**诊断构建** `498923EE…`（r48，940,544 B，173 个挂点，含默认关闭的 ResolutionTrace、默认关闭的 UniTask 自测入口与生命周期探针 `DICE_COOP_LIFECYCLE_PROBE=counter_at_resolve|gameover_at_finish`；同步修复已拆 `sync/enemysync-scaling-fix` 分支（行为修复基线 `b8799ae`；当前 HEAD `d879302` 仅同步注释，无行为变化）+ `docs/SYNC-FIX-REVIEW.md`；非诊断打包版仍是 ED63BE93…）+ Core `FB98BE83…`（144,384 B），141 条单元测试通过（`sync/hp-revision` 分支 214 条）。最新架构定案与诊断结论见 `docs/HANDOFF-20261216-FULLAUTO-0.4.6.36.md` §24–§44 和 `docs/RESOLUTION-TRACE-FINDINGS.md`；同步线设计稿见 `docs/HP-REVISION-PROTOCOL-DESIGN.md`（v7：过期 HpReject 防回退、`TerminatePending` 统一封装、`WinConfirm` 权威胜利终态；只设计）；`sync/hp-revision` 分支第一阶段只做 Core 状态机与测试（`src/Diceomancer.Coop.Core/HpRevisionStateMachine.cs`，214 tests passed）（r48：更正 HP 通道口径——两条 HP 路径都在 Control 通道、kind 23 与 kind 42 无共享 revision；`SendOrdered`/`ApplyHpDeltaBatch` 注释对齐；探针 inject 后移）。
完整历史与最新实测状态见 [`docs/HANDOFF-20261216-FULLAUTO-0.4.6.36.md`](docs/HANDOFF-20261216-FULLAUTO-0.4.6.36.md)（**架构定案看 §18–§23；最新诊断与实测看 §24–§37**），**给外部审阅者的一页摘要见 [`docs/REVIEW-BRIEF.md`](docs/REVIEW-BRIEF.md)**。

## 目录

```
src/Diceomancer.Coop.Core/     纯逻辑 Core（无 Unity/BepInEx 依赖）：ActionLog、CoopRuntime、DesyncDetector、协议/传输
src/Diceomancer.Coop.Plugin/   BepInEx 插件：同步桥、敌人/伤害同步、回合/死亡、自动玩家与 UI
src/Diceomancer.Coop.Plugin/ui/ 自绘 UI 资源（PNG）
tests/                          Core 单元测试（控制台，141 tests）
lib/                            LiteNetLib 1.3.5（第三方 MIT，离线构建用）
docs/                           交接文档与关键架构文档
DESIGN.md                       早期架构设计（注意部分内容已过时，以 HANDOFF §23 为准）
VERSION.txt                     最近一次打包的版本/哈希/验证说明
```

## 构建前置条件

- .NET SDK（PLUGIN/CORE 目标 netstandard2.1、LangVersion 9；tests 目标 net8.0）。
- 本地安装《Diceomancer》+ BepInEx 5.x x64（插件编译需要引用游戏 Managed DLL 与 BepInEx DLL；它们**不在**本仓库）。
- 无游戏环境只能编译/运行 Core 与 tests，不能编译 Plugin。

```powershell
# 单元测试（不需要游戏）
dotnet run --project tests/Diceomancer.Coop.Tests.csproj -c Release

# 插件（需要把 GameDir / BepInExCoreDir 指到本地安装）
dotnet build src/Diceomancer.Coop.Plugin/Diceomancer.Coop.Plugin.csproj -c Release `
  -p:GameDir="D:\SteamLibrary\steamapps\common\DICEOMANCER" `
  -p:BEPINEX_CORE_DIR="D:\SteamLibrary\steamapps\common\DICEOMANCER\BepInEx\core"
```

部署：把 Release 输出的 `DiceomancerCoop.dll`、`Diceomancer.Coop.Core.dll` 与 `ui/` 放到
`<游戏>\BepInEx\plugins\DiceomancerCoop\`。联机需要**两端插件与 Core 版本完全一致**。

## 当前重点问题（详见 REVIEW-BRIEF）

1. **联机状态校验偶发不一致**（最高优先）：逐动作校验和在有序 `ActionLog.Applied` 上采样，而敌人血量/地图/战斗身份等走异步 Control 通道/本地先结算 → 入场、跨图、并发改血时两端同一序号指纹不同。
   已试过快照门/稳定发送/暂存回放/有序 HP/批动作/采样前 flush；有序 HP 因与“本地先结算伤害”产生非交换语义（r30）已回退。真正方案可能要把整条出牌结算纳入同一权威序，或让行动端发送已算结果在确定 seq 原子应用。
2. **倒下观战看牌库 UI 钩子** `DownedUiHooks.cs`：命令队列忙时把 ShowCards/Book 请求入队，避免原版 `TryToSendChangeUiCommand` 静默丢弃；已编译部署，但**缺手动点击实测**。
3. **自动玩家决策层**：战斗用真实结算推演，但抓牌/删牌/升级仍用 `CardQuality` 手工分；遗物选择仍是“拿第一件”；商店为去保留金+牌组均价门槛；Scarecrow/Construct/Summon/Loaded/能力牌等机制未入推演。

## 给审阅者 / GPT 的问题

请直接看 [`docs/REVIEW-BRIEF.md`](docs/REVIEW-BRIEF.md)，里面列了关键文件、行号、r28–r31 的关键日志片段和 5 个待回答的问题。

第二轮（对第一轮 GPT 评审的核对与追问）：[`docs/ARCH-REVIEW-FOLLOWUP.md`](docs/ARCH-REVIEW-FOLLOWUP.md)。

第二轮定案后的第一步诊断结果：[`docs/RESOLUTION-TRACE-FINDINGS.md`](docs/RESOLUTION-TRACE-FINDINGS.md)。

## 许可证 / 清理说明

- 本仓库暂未选择开源许可证；目前公开仅供审阅与参考，在明确许可证前默认保留所有权利，请勿再分发或商用。
- 不要提交：游戏目录、反编译产物、游戏/第三方二进制、`build/incoming` 日志、本地 `*.cfg`、存档、截图。
- `lib/LiteNetLib.dll` 是第三方 MIT 库（v1.3.5），随仓库提供以便离线构建；如不希望提交二进制，可改为 NuGet `LiteNetLib 1.3.5`。
