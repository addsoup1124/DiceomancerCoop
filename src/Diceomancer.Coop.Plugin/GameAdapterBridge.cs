using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Diceomancer.Coop;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>动作类型。游戏适配层自己定义，Core 只当不透明整数传输。</summary>
    internal enum ActionKind
    {
        Unknown = 0,
        /// <summary>打出一张手牌。联机最小可玩版本唯一必须同步的动作。</summary>
        PlayCard = 1,
        EndTurn = 2,
        MoveOnMap = 3,
        BuyInShop = 4,
        PickReward = 5,
        UseItem = 6,

        // ── 以下为"可见状态改动"类。见 DESIGN.md §2 的可见性判据。──
        // 这些之所以要同步，不是因为"属于谁"，而是因为**别人看得见或判定要用**。

        /// <summary>怪物行动（带 TargetPeer）。怪的血量/buff/意图是共享的。</summary>
        MonsterAction = 10,
        /// <summary>改骰子数值。骰子两端都要显示，所以必须同步。</summary>
        ModifyDice = 11,
        /// <summary>改某人的血量（负数为伤害）。将来"给队友回血/扣血"用这个。</summary>
        ModifyHp = 12,
        /// <summary>改某人的骰子充能/能量。将来"给队友充能"用这个。</summary>
        ModifyCharge = 13,
        /// <summary>往某人手牌里塞一张牌（炸弹、诅咒）。</summary>
        InsertCard = 14,
        /// <summary>往某人牌库/遗物里塞东西（百科全书这类）。</summary>
        InsertContent = 15,
        /// <summary>玩家之间传递物品。</summary>
        GiftItem = 16,

        /// <summary>
        /// **重放一条游戏自己的命令**（不是我们自己发明的轻量动作）。
        /// 目前用于出牌：拦 <c>AddCommand</c> 拿到 <c>CommandCastCard</c>，
        /// 对端据此重建同样的命令对象。见 CommandSync.cs。
        /// </summary>
        CommandPlay = 17,

        /// <summary>
        /// **通用命令镜像**：把游戏自己的任意命令按构造实参原样搬到对端重建。
        /// 出牌以外的所有"玩家决定"都走这条（结束回合、地图、篝火、章节推进…）。
        /// 见 <see cref="CommandMirror"/>。
        /// </summary>
        CommandMirror = 18,

        /// <summary>玩家亲手挑怪物的下回合意图（`IntentionPickManager.PickedAIntention`）。</summary>
        IntentionPick = 19,

        /// <summary>
        /// **整张地图的布局**：主机把这章的 `ChapterMapInfo` 发过来，客户端照着重建。
        /// 两台机器各跑各的地图生成，同一 `NodeID` 上的节点类型/内容不可能一样 ——
        /// 不做这一步，同一个"节点5:3"在两边是完全不同的地方（实测就是一边青苔怪、一边乌鸦）。
        /// </summary>
        MapLayout = 20,

        /// <summary>
        /// **开局协商**：主机把"这一局怎么开"（职业三色）发下去，然后宣布开局。
        /// 顺序必须是"先联机、再开局"，各开各的再对账永远追不上。
        /// </summary>
        RunStart = 21,

        /// <summary>
        /// **敌人的共享状态**（血量等）：敌人是两端共用的同一批怪，谁在自己这边打掉多少，
        /// 对方那只怪也要掉同样多。传的是**绝对值**（不是增量），所以丢包/重发/重复执行都不会算错，
        /// 这是"两个人各驱动各的角色"能成立的关键一环（见 PLAN.md §2.7）。
        /// </summary>
        EnemyState = 23,

        /// <summary>
        /// **自己的可见状态**（血量/手牌数/牌库/弃牌/金币/遗物名/层数），每 2 秒推一次。
        /// 只为了画那块队友面板 —— 这游戏是第一人称，队友的角色根本不在画面上，
        /// "看得见队友"完全靠这块 UI，所以这些数必须同步（DESIGN §2.0）。
        /// 见 <see cref="PlayerStateSync"/>。
        /// </summary>
        PlayerState = 24,

        /// <summary>「我结束回合了」。全员都到齐才推进敌人回合（闸门在 TurnGate）。</summary>
        TurnEnd = 25,
            Corruption = 26, Revive = 27, SharedCheck = 28, DiceBudget = 29, RuleValues = 31, CardSeen = 30, NodeDone = 32,

        /// <summary>
        /// **地图磁带**：房主把这次生成用掉的每一个随机取值按顺序发过来，客人因此能长出一模一样的图。
        /// 和 <see cref="MapLayout"/> 的区别：那个搬运**结果**（节点内容整份），这个只搬运**随机序列**
        /// （客人自己重新算一遍）。见 <see cref="MapTapeFlow"/> / <see cref="RandomTape"/>。
        /// </summary>
        MapTape = 33,

        /// <summary>
        /// **A 方案：把队友打出的那张牌，在本机真的重放一次结算。**
        ///
        /// 和 <see cref="CardSeenAction"/>（只播动画、只改血条）的区别：这里会走游戏自己的
        /// `CommandCastCard` → `CommandResolveCard` → `CardResolveAndCardFeedback` 链路，
        /// 所以卡牌飞出去、施放动画、怪物受击反馈、伤害数值，全都会真的发生。
        /// 见 <see cref="CastSync"/>。
        /// </summary>
        CastReplay = 34,

        /// <summary>「我准备结束回合了 / 我取消准备」（可取消，用户 m11061）。见 <see cref="TurnReadyAction"/>。</summary>
        TurnReady = 35,

        /// <summary>
        /// **出牌的战果上报**：我这张牌在自己机器上真的结算完了，共享世界（怪的血/上限/意图/状态）
        /// 现在长这样，房主请采纳。
        ///
        /// 为什么必须要有这条：这游戏是**各端各模拟**的。客人打的牌只在客人机器上结算，
        /// 房主那边并不知道 —— 房主是敌人血量的唯一权威，它会一直按自己的（没掉血的）数值
        /// 每 0.25 秒推绝对值过来，客人刚打掉的伤害就被覆盖回去了（用户 m11686：
        /// 「客机的骰子牌正常打出，但无法正常生效，血量改变了还是会回归」）。
        ///
        /// 传**绝对值**（`编号:血/上限|意图|状态`，和 <see cref="EnemyStateAction"/> 同一套格式），
        /// 所以重复收到、丢包、乱序都不会算错。房主**只应用一次**：它自己已经把那张牌重放过
        /// 并结算成功的，就不采纳这条上报（见 <see cref="CastResultSync"/>）。
        /// </summary>
        CastResult = 36,

        /// <summary>
        /// **组队难度包**（房主 → 客人，事件驱动，用户 m10898）。
        ///
        /// 早先的做法是"房主每 2 秒补发一次敌人状态"来兜丢包，代价是那份定时快照会把玩家
        /// 刚用骰子改过的怪血每 2 秒覆盖一次。现在改成：**只有当前战斗节点的玩家数量变化**
        /// （以及开战那一刻的首次计算）房主才制定一次难度包广播出去，客人应用后回一条
        /// <see cref="ActionKind.EnemyScaleAck"/>，房主比对指纹决定"确认收尾"还是"重发同一轮"。
        ///
        /// `Payload` 就是这一轮所有怪的**绝对值**：`编号:段1,段2/上限`，按 `Ordinal` 排序后
        /// 用 `EnemySync` 的 `SepEnemy` 拼接 —— 它同时充当"指纹"，客人应用完按同一套格式
        /// 再算一遍回执，两边逐字符比。`Round` 是轮次（同一次重发 Round 不变，客人据此认重发）；
        /// 房主确认收尾时复用本报文：`Round = -N` 且 `Confirmed = true`。
        /// </summary>
        EnemyScale = 37,

        /// <summary>
        /// **难度包回执**（客人 → 房主）：我照着第 `Round` 轮的难度包应用完了，
        /// `Fingerprint` 是我**应用之后**本机实际状态算出来的指纹。
        /// 房主拿去跟自己那一轮发出去的指纹比：一样 → 广播确认；不一样 → 重发同一轮（最多 3 次）。
        /// </summary>
        EnemyScaleAck = 38,

        /// <summary>
        /// **"把这只怪的这段血设成这个数"**（用户 m10903：「改数值就是改成确切的数值，直接改成目标数值就好了啊」）。
        ///
        /// 语义是**幂等的赋值指令**，不是"我这边怎么变了你跟着变"：谁改谁发（房主、客人都发），
        /// 收到的一端直接写进去（`Clamp 到本段上限 → 写入 → RefreshHealthBar`），
        /// 不比对、不采纳、不重试。挂点在**骰子卡真正写 `RNumber` 的那一刻**
        /// （`RollNumber.RNumber.SetNumberRegular` 的后置补丁，见 `EnemyHpSetSync`），
        /// 所以它发的是"玩家把这只怪这段血设成了 X"这一个**事实**，而不是差分。
        ///
        /// `Section = -1` 表示"总血量"（按段重新摊平）；`>= 0` 表示第几段。
        /// </summary>
        EnemyHpSet = 39,

        /// <summary>
        /// **怪掉血/回血了多少（变化量）** —— M1 里程碑，见 `docs\SYNC2-PLAN.md` §4。
        ///
        /// 和 <see cref="EnemyHpSet"/> 的分工（这是本轮重构的核心区分）：
        ///   · `EnemyHpSet`（绝对值）：骰子/遗物/卡牌把某段**改成 X** —— 游戏本身就是赋值语义；
        ///   · `EnemyHpDelta`（变化量）：**伤害/治疗** —— 对端本地做 `cur − N` 的算术，
        ///     算完**总血 ≤ 0 就调游戏自己的 `CheckDeath()`**，让死亡/破防/收尾/奖励全走原版。
        ///
        /// 为什么必须这么分：以前把血量**直接映射**过去，等于绕过了
        /// `TakeDamage → CheckDeath → DeathLogic → CommandEnemyDeath → BattleManager.Win` 这条链，
        /// 于是出现"怪血 0 却不死、要手动补一刀、补完 BattleEnd 还 NRE（孤儿特殊状态）"。
        /// </summary>
        EnemyHpDelta = 40,

        /// <summary>
        /// **局内进阶等级**（右上角那个"19"）。用户 m02953/m02982：开局前那是"房间设置"（听房主），
        /// 局内它是**共享数值** —— 骰子能改，改了敌人强度就变，两端必须一样。见 <see cref="AscensionSync"/>。
        /// </summary>
        AscensionValue = 41,

        /// <summary>
        /// **一次伤害事件的全部变化量（同一只怪的多段）作为一条有序动作**。
        /// 逐段发多条 delta 时，发送端本地两段已同时变化，接收端应用第一条 delta 时只变了一段，
        /// 该动作的逐动作校验和便会一边 5/40、一边 6/40（r28 @#54 实测）。批动作一次性应用所有段，
        /// 落账后状态才一致。见 <see cref="EnemyHpDeltaBatchAction"/> / <see cref="EnemySync.ApplyHpDeltaBatch"/>。
        /// </summary>
        EnemyHpDeltaBatch = 42,

        /// <summary>查看自己的牌库/遗物。纯私有。</summary>
        LocalInspect = 101
    }

    /// <summary>
    /// 打出一张牌。
    /// </summary>
    [Serializable]
    internal class PlayCardAction
    {
        public int HandIndex;
        public int TargetId;
        /// <summary>卡牌的内容 ID。**不要用名字或本地化文本** —— 那是 STS2 踩过的雷，见 FEASIBILITY.md §7.5。</summary>
        public int CardId;
        public int Cost;
        /// <summary>这张牌是不是"按人数缩放"的阈值类卡牌。</summary>
        public bool CountsTowardThreshold = true;
    }

    /// <summary>怪物的一次行动。**必须带 TargetPeer**，否则就会出现"给所有人都塞了炸弹"那种错误。</summary>
    [Serializable]
    internal class MonsterActionData
    {
        public int MonsterId;
        public int IntentId;
        /// <summary>目标玩家。-1 = 全体（哨兵值，不要用"空"表示全体）。</summary>
        public int TargetPeer = AllPeers;
        /// <summary>数值（伤害量、层数）。</summary>
        public int Amount;
        /// <summary>给的 buff/诅咒的稳定 ID。</summary>
        public int EffectId;
        /// <summary>要塞进目标手牌的卡（0 = 不塞）。</summary>
        public int InsertCardId;

        public const int AllPeers = -1;
    }

    /// <summary>改骰子数值。骰子是可见状态，必须走网络。</summary>
    [Serializable]
    internal class ModifyDiceAction
    {
        public int DiceId;
        /// <summary>持有者。骰子跟着人走，所以要标明是谁的骰子被改了。</summary>
        public int OwnerPeer;
        public int NewValue;
        public int Delta;
        public bool IsDelta;
        public int ReasonKind;
    }

    /// <summary>改某人的血量。将来"给队友回血"就是它。</summary>
    [Serializable]
    internal class ModifyHpAction
    {
        public int TargetPeer = MonsterActionData.AllPeers;
        public int Delta;
        public int ReasonKind;
    }

    /// <summary>改某人的骰子充能/能量。</summary>
    [Serializable]
    internal class ModifyChargeAction
    {
        public int TargetPeer = MonsterActionData.AllPeers;
        public int Delta;
        public int ReasonKind;
    }

    /// <summary>
    /// 往某人手牌里塞一张牌。炸弹就是这个。
    /// 注意 TargetPeer 是**单个人** —— 这就是你要的"只塞给没攻击它的那个玩家"。
    /// </summary>
    [Serializable]
    internal class InsertCardAction
    {
        public int TargetPeer;
        public int CardId;
        public int Count = 1;
    }

    /// <summary>往某人的牌库/遗物/百科全书中塞内容。</summary>
    [Serializable]
    internal class InsertContentAction
    {
        public int TargetPeer;
        public int ContentId;
        public int Slot;
    }

    /// <summary>玩家之间赠送。</summary>
    [Serializable]
    internal class GiftItemAction
    {
        public int TargetPeer;
        public int ItemId;
        public int SourceSlot;
    }


    /// <summary>
    /// 整张地图的"内容表"：每个节点一条，`Keys[i]` 是 `段号:节点号`（NodeID 的两位），
    /// `Nodes[i]` 是 <see cref="WireCodec"/> 编码的 `MapNodeInfo`。
    ///
    /// 为什么按节点走、而不是按"整章的 ChapterMapInfo"走：整章那条路要拿
    /// `ChapterMapGeneratorBase`，实测地图生成完之后它经常已经不在了（抓不到就是 null），
    /// 而 `MapNode` 组件一直挂在场上，`GetMapNodeInfo()` 随时能取。
    /// 顺带好处：两边节点数不同也能同步 —— 只改双方都有的那些节点，缺的记一笔跳过。
    /// </summary>
    [Serializable]
    internal class MapLayoutAction
    {
        public string Chapter;
        public string[] Keys;
        public string[] Nodes;
        public int NodeCount;
    }


    /// <summary>
    /// 开局协商。
    /// `Step=4` 一起去选职业，`Step=1` 职业三色，`Step=3` 我确认完了，`Step=2` 现在开局。
    /// </summary>
    [Serializable]
    internal class RunStartAction
    {
        public int Step;
        public int C0;
        public int C1;
        public int C2;
        /// <summary>Step=6 专用：房主的「死锁改骰」是否全队共用（1=共用，0=各人一份）。</summary>
        public int C3;
        /// <summary>
        /// 谁发的。`Step=3`（我确认完了）靠这个区分房主和同伴 ——
        /// "双方都确认"必须分别记账，否则一方连发两次就把自己算成了两个人。
        /// </summary>
        public int FromPeer = -1;

        /// <summary>Step=5 专用：主机这一局的 runSeed。客人拿它改写本机种子（见 RunRandom.SetRunSeed）。</summary>
        public int Seed;
    }


    /// <summary>
    /// 敌人的共享状态快照。`Text` 形如 `编号:血/上限,编号:血/上限`（按编号排序，便于比对）。
    ///
    /// 传绝对值而不是"伤害量"，理由有两条：
    /// ① 两端各有一份怪对象，血量是被别人随时改的共享变量，绝对值永远收敛；
    /// ② 报文重复到达（重传/对账）不会把伤害算两遍 —— 增量报文会。
    /// </summary>
    [Serializable]
    internal class EnemyStateAction
    {
        public string Text;
        public int Count;
        /// <summary>谁改的。-1 = 对账心跳（仅用于日志）。</summary>
        public int FromPeer = -1;

        /// <summary>Step=5 专用：主机这一局的 runSeed。客人拿它改写本机种子（见 RunRandom.SetRunSeed）。</summary>
        public int Seed;

        /// <summary>
        /// 1 = 这是**客人上报的状态请求**（`Text` 只带特殊状态，格式 `编号=名字=数值,名字=数值`）：
        /// 房主收到只写状态、不动血量与意图，然后由自己的 Tick 广播全量。
        /// 见 `EnemySync.SendStateRequest`（用户 m10990：「客机对怪物施加了状态，应该发信息给房主，房主再广播」）。
        /// </summary>
        public bool StatesOnly;
    }

    /// <summary>
    /// 组队难度包（房主 → 客人）。见 <see cref="ActionKind.EnemyScale"/>。
    ///
    /// `Payload` 是**绝对值**：`编号:段1,段2/上限`（`EnemySync` 的 `SepEnemy` 分隔、`Ordinal` 排序）。
    /// 它同时是这一轮的**指纹**，客人应用完按同一格式再算一遍回执。
    /// `Round` 为负数且 `Confirmed = 1` 表示"房主已比对通过，确认收尾"。
    /// </summary>
    [Serializable]
    internal class EnemyScaleAction
    {
        /// <summary>这一包是给哪个战斗节点的（压缩下标，和 `PlayerStateAction.NodeIndex` 同一套）。</summary>
        public int BattleNode = -1;
        /// <summary>房主算出来的血量倍数（本节点人数 × 房间倍率）。</summary>
        public int Mult = 1;
        /// <summary>该场战斗所有怪的绝对值 + 指纹：`编号:段…/上限`。</summary>
        public string Payload = "";
        /// <summary>轮次；确认报文用 `-N`。</summary>
        public int Round;
        /// <summary>1 = 这是房主的"确认收尾"，客人收到只记日志、不再回执。</summary>
        public bool Confirmed;
        /// <summary>谁发的（座位号，-1 = 未填）。用 int 而不是 `PeerId`：`WireCodec` 只回填 public 实例字段。</summary>
        public int FromPeer = -1;
    }

    /// <summary>
    /// 难度包回执（客人 → 房主）。见 <see cref="ActionKind.EnemyScaleAck"/>。
    /// `Fingerprint` 是客人**应用之后**本机实际状态算出来的指纹，房主逐字符比。
    /// </summary>
    [Serializable]
    internal class EnemyScaleAckAction
    {
        public int BattleNode = -1;
        /// <summary>客人应用后算出来的指纹（与 `EnemyScaleAction.Payload` 同一套格式）。</summary>
        public string Fingerprint = "";
        /// <summary>回的是哪一轮。</summary>
        public int Round;
        /// <summary>谁回的（座位号）。</summary>
        public int FromPeer = -1;
    }

    /// <summary>
    /// 「把这只怪的这段血设成这个数」。见 <see cref="ActionKind.EnemyHpSet"/>。
    ///
    /// 是一条**赋值指令**：`(敌人, 段, 数值)` 三个数就是全部语义，幂等、可重复执行。
    /// 谁改谁发（房主/客人都发），收到的一端直接写，不比对、不重试。
    /// `Section = -1` 表示总血量（按段重新摊平，兜底走 `FillSections`）。
    /// </summary>
    [Serializable]
    internal class EnemyHpSetAction
    {
        /// <summary>敌人的战斗内唯一编号（`GetEnemyBattleUniqueID`，和 `EnemyStateAction.Text` 里用的是同一个）。</summary>
        public int EnemyId = -1;
        /// <summary>第几段（0 起）；-1 = 总血量。</summary>
        public int Section = -1;
        /// <summary>目标数值（收到端会 `Clamp` 到本段上限，越界不崩）。</summary>
        public int Value;
        /// <summary>
        /// **这一笔操作的序**（谁先谁后）。生成见 `EnemySync.NextHpOrderKey`：
        /// `(毫秒时间戳 << 8) | 座位号`，本机单调递增。两端拿同一个 long 比大小 → 同一只怪收敛到同一个值。
        /// 收到端只应用"比本机已应用过的序更新"的，旧序丢弃。
        /// </summary>
        public long OrderKey;
        /// <summary>谁改的（座位号，-1 = 未填）。发的人自己收到回声靠它挡掉。</summary>
        public int FromPeer = -1;
    }

    /// <summary>
    /// 「这只怪的这一段**掉了/回了**多少血」。见 <see cref="ActionKind.EnemyHpDelta"/>。
    ///
    /// 与 <see cref="EnemyHpSetAction"/> 的区别是**语义**，不是精度：
    /// 那个是"把值设成 X"（骰子/遗物/卡牌改造），这个是"变化了多少"（伤害/治疗）。
    /// 对端收到后本地做算术，并在总血 ≤ 0 时调用游戏自己的 `CheckDeath()`。
    /// </summary>
    [Serializable]
    internal class EnemyHpDeltaAction
    {
        /// <summary>敌人的战斗内唯一编号（`GetEnemyBattleUniqueID`）。</summary>
        public int EnemyId = -1;
        /// <summary>第几段（0 起）。-1 = 整只怪的总量（目前只用于诊断）。</summary>
        public int Section = -1;
        /// <summary>**正数 = 掉血**，负数 = 回血。单位就是段内血量点。</summary>
        public int Delta;
        /// <summary>发送端的旧值（诊断用，不参与计算）。</summary>
        public int From = -1;
        /// <summary>发送端的新值（诊断用，不参与计算）。</summary>
        public int To = -1;
        /// <summary>谁发的（座位号）。自己收到回声靠它挡掉。</summary>
        public int FromPeer = -1;
        /// <summary>伤害来源（`TakeDamage` / `无防御` / `破防`），只用于日志。</summary>
        public string Cause = "";
    }

    /// <summary>一次伤害事件同时打掉同一只怪多段血时的**原子**变化量（Kind 42，有序）。</summary>
    [Serializable]
    internal class EnemyHpDeltaBatchAction
    {
        public int EnemyId = -1;
        public int[] Sections = new int[0];
        public int[] Deltas = new int[0];
        public int[] From = new int[0];
        public int[] To = new int[0];
        public string Cause = "";
        public int FromPeer = -1;
    }

    /// <summary>
    /// 自己的可见状态（给队友面板用）。
    ///
    /// 只放**会变的、队友看得见有意义的**东西：
    ///   · 血量 —— 变得最勤，队友最需要看
    ///   · 金币、遗物、整局牌库（抓了什么牌）—— 平时不动，动了才发
    /// 不放：战斗里的手牌/抽牌堆/弃牌堆（跟队友无关）、遗物内部充能层数（本地即可）。
    /// 签名没变就不发 —— 所以 2 秒只是本地比对节奏，不是心跳流量。
    /// </summary>
    [Serializable]
    internal class PlayerStateAction
    {
        public int Peer;
        public int Hp;
        public int MaxHp;
        public int Gold;

        /// <summary>能量（法力骰子数量）。-1 = 读不到，别拿 0 冒充。</summary>
        public int Energy = -1;
        public int EnergyMax = -1;   // 能量上限（ManaManager.maxManaCount）；面板显示成 当前 / 上限
        public int Floor;
        /// <summary>整局牌库张数。</summary>
        public int DeckCount;
        /// <summary>这个人现在站在哪个节点（压缩下标 `section*1000+node`，不在图上 = -1）。
        /// 和 <see cref="BattleId"/> 不同：**不在战斗时也有值**，用来算"这个节点上站了几个人"，
        /// 组队难度就按这个人数放大，而不是按房间总人数。</summary>
        public int NodeIndex = -1;
        /// <summary>1 = 这个人正在战斗里。用来把"回合闸门/敌人同步"限制在同一场战斗内：
        /// 队友在地图上逛的时候，不该被要求点「结束回合」，也不该收到别人的怪的血量。</summary>
        public int InBattle;
        /// <summary>战斗身份：在战斗里 = 所在节点的压缩下标（`section*1000+node`），不在战斗里 = -1。
        /// 两个人在**同一个节点**打同一场遭遇时，这个值相同 → 才算"同一场战斗"，共血、互相等结束回合；
        /// 在**不同节点**各打各的 = 两个不同的值 → 互不干扰。这是联机的核心，不是"猜"。</summary>
        public int BattleId = -1;
        /// <summary>1 = 这个人已倒下、等队友在篝火复活。</summary>
        public int Down;
        /// <summary>
        /// 这个人现在**在哪个界面**：0 = 交界地（还没进局）/ 1 = 地图上 / 2 = 战斗里。
        ///
        /// 为什么必须单列一个字段、不能靠 `Hp` / `InBattle` 猜：
        /// 交界地时角色还没建出来，血量读不到，面板就一会儿闪数值、一会儿"等数据"；
        /// 进了地图之后，又因为状态包没到而被当成"在交界地"。用户 m09191 看到的两个错都在这里。
        /// 这个值由本机**实测**填（看房间面板 / 地图节点 / 怪），队友面板照抄，不推断。
        /// </summary>
        public int Where;
        /// <summary>整局牌库的卡名，`\u001F` 分隔、已排序（只用于显示）。</summary>
        public string DeckNames = "";

        // ── 战斗中的三个堆（这些数字能被骰子改，所以要实时给队友看） ──
        /// <summary>手牌张数（`CardManager.GetAllPlayerCards().Length`）。</summary>
        public int HandCount;
        /// <summary>抽牌堆张数（`CardManager.drawPile.rNumber` 上的那个数字）。</summary>
        public int DrawCount;
        /// <summary>弃牌堆张数。</summary>
        public int DiscardCount;
        /// <summary>身上的特殊状态，形如 `格挡×5\u001F中毒×2`（已排序，只用于显示）。
        /// 这是**看得见的东西**（游戏自己也顶在 HUD 上），所以跟着心跳走。</summary>
        /// <summary>身上的能力名，`\u001F` 分隔、已排序（只用于显示）。</summary>
    }

    /// <summary>
    /// 「我结束回合了」。两个人（或更多人）都发过这条，敌人回合才开始。
    /// 只是个小通知，具体闸门在 <see cref="TurnGate"/>。
    /// </summary>
    [Serializable]
    internal class TurnEndAction
    {
        public int Peer = -1;
    }

    /// <summary>
    /// 「我准备结束这一回合了」/「我取消准备了」。
    ///
    /// 用户 m11061（参考杀戮尖塔 2 的多人回合制）：
    ///   「多人联机点击结束游戏，会有一个图标显示某人准备结束该回合了，
    ///     所有人都点了，就会结算该回合……同时结束该回合是可以取消的，
    ///     在所有人都准备结束之前。」
    ///
    /// 走 Control 通道（最新值覆盖）：`Seat` 是谁，`Ready` 是准备还是取消。
    /// 房主只做汇总判定，**不下发结算指令** —— 每端各自在自己这边执行
    /// `PlayerEndTurnMainPhase()`，避免房主替别人点造成双份结算。
    /// </summary>
    [Serializable]
    internal class TurnReadyAction
    {
        public int Seat = -1;
        public bool Ready;
        /// <summary>房主超时强制表态（不是那个人自己点的）。收到它的人即使自己没点也要结算。</summary>
        public bool Force;
        /// <summary>
        /// 这次表态属于第几回合（`TurnGate.CurrentTurn()`）。
        ///
        /// **为什么必须有**（用户 m00401「联机多人回合结束的判定又消失了」）：Control 通道是
        /// 「最新值覆盖」，但一端的 ready 包可能在 `Release()` 清空 `Ready` **之后**才落地
        /// —— 那一下会把对方记成"这一回合已经点过"，下一次自己点就直接放行。
        /// 实测（03:57:07）：B 侧 `全员已结束（P1,P0）` 而 A 侧同刻 `1/2，还差 P0`，
        /// P0 的点击其实在 03:57:11 才发生。带上回合号，迟到的那条就只影响它自己那一回合。
        ///
        /// 0 = 老版本发来的包（字段不存在时的默认值），按"回合号未知"处理：不丢，但只在
        /// 本端还没放行过任何回合时才采信。
        /// </summary>
        public int Turn;
    }

    /// <summary>
    /// 在篝火把倒下的队友救起来。
    /// `Hp` 是救人那方按房间设置（复活血量百分比）算好的绝对血量 —— 目标直接照抄，
    /// 免得两边各自算百分比、取整方式不同导致血差 1。
    /// </summary>
    [Serializable]
    internal class ReviveAction
    {
        public int Target = -1;
        public int Hp;
        public int FromPeer = -1;
        /// <summary>复活血量占总上限的百分比（全队一起复活时用它，接收方按自己的上限算）。</summary>
        public int Pct;
        /// <summary>1 = 这次篝火把**所有**倒下的队友都救起来；0 = 只救 Target 那一个。</summary>
        public int All;
        /// <summary>救人时所在的**篝火节点**（压缩下标）。被救的人要挪到这里复活 ——
        /// 复活发生在操作的那个篝火，不是自己倒下的地方（用户 m05507）。</summary>
        public int NodeIndex = -1;
    }

    /// <summary>
    /// **已退役**（2026-10-23 F6 减法，用户 m02612）：紫雾是每个玩家各看各的本地东西，不再同步；
    /// 类型与 `ActionKind.Corruption = 26` 保留只为老对端报文能解码，`ExecuteAction` 里收到即丢弃。
    ///
    /// 紫雾（corruption）的百分比。房主权威 —— 雾是共享的世界状态，客人只按房主的数落自己那份。
    /// 传的是**百分比 ×100 的整数**（0~10000），避免浮点在文本里来回换算出误差。
    /// </summary>
    [Serializable]
    internal class CorruptionAction
    {
        /// <summary>雾的线现在到了全图的百分之几（×100）。</summary>
        public int Cur;
        /// <summary>下一步会到全图的百分之几（×100）。</summary>
        public int Next;
        public int FromPeer = -1;
    }

    /// <summary>
    /// 「谁打出了什么牌」—— 只用于显示（倒下的玩家要能看着队友打完这一场），
    /// 不参与任何游戏逻辑。牌面上的数字（骰子改过的值）在 <see cref="CardSeenAction.Numbers"/> 里。
    /// </summary>
    /// <summary>
    /// "哪些地图节点已经走过了"（用户 m09652）。地图内容由种子派生、不需要同步，
    /// 要同步的只有这份进度集合：`段号:节点号`。
    /// </summary>
    [Serializable]
    internal class NodeDoneAction
    {
        public string[] Done = new string[0];
        public int FromPeer = -1;
    }

    /// <summary>
    /// **地图磁带**：房主这次「生成地图」期间吃掉的每一个随机取值，按发生顺序打包发下去。
    ///
    /// 为什么不发地图内容（`MapLayoutAction` 那条路）：内容是"生成的结果"，
    /// 发过去只能覆盖**两端都有**的节点，缺的/多的只能跳过 —— 节点数一旦不同，
    /// 两边就永远对不齐（`STATUS.md` P0 的"差 1 个节点"）。发随机序列则是让客人
    /// **自己再长一遍**，随机数序列一样，长出来的图就一样，节点数自然也一样。
    ///
    /// `Tape` 的格式见 <see cref="RandomTape"/>：
    /// `[版本=1, 条目数, 来源种类数, 保留, (来源标记, 值) × 条目数]`。
    /// 另外三个字段只是**核对/日志用**（客人不靠它们生成）：种子、章节键、节点数。
    /// </summary>
    [Serializable]
    internal class MapTapeAction
    {
        /// <summary>磁带本体（打包好的 `int[]`）。大的时候几万字节，TCP 一次发得下。</summary>
        public int[] Tape = new int[0];
        /// <summary>房主这次用的战役种子（客人本来也有，这里用于日志比对）。</summary>
        public int CampaignSeed;
        /// <summary>章节键（`MapSync.CurrentKey`，形如 `章节:0`），只用于日志。</summary>
        public string Chapter = "";
        /// <summary>房主生成出来的节点数，只用于日志对照（客人自己生成完会打自己的）。</summary>
        public int Nodes;
    }

    /// <summary>某位玩家刚才打出的牌（自带牌面数字）—— 观战 / 队友面板用。</summary>
    [Serializable]
    internal class CardSeenAction
    {
        public int Seat;
        public string CardName = "";
        /// <summary>牌面上各处的数字，逗号分隔（骰子改过的值就体现在这里）。</summary>
        public string Numbers = "";
        /// <summary>百科全书的资源名（`CardSo.cardName`）—— 观战重播用它反查卡图。</summary>
        public string CardSoName = "";
        public int TargetKind;
        public int TargetId = -1;
    }

    /// <summary>
    /// **重放一张牌**：队友刚才在本机真打出去的那张，把"怎么照原样再打一遍"告诉对端。
    ///
    /// 为什么字段要这么齐：对端要**真的结算**这张牌，所以卡名、牌面数字、目标缺一不可。
    /// 少一个数字，"骰子改过"的那张牌在两边算出来的伤害就不一样；目标错了，
    /// 重放出来的牌会打在别的怪身上（甚至打空）。
    ///
    /// `Seq` 是**去重键**的一半（另一半是座位号）：控制通道不保证不重发，
    /// 同一条报文到两次的话，这张牌的伤害就会算两遍。
    /// </summary>
    [Serializable]
    internal class CastReplayAction
    {
        /// <summary>是谁打的。</summary>
        public int Seat;
        /// <summary>这个座位自己的出牌序号（从 1 开始，逐次 +1）。和 <see cref="Seat"/> 一起做去重。</summary>
        public int Seq;
        /// <summary>百科全书的资源名（`CardSo.cardName`）—— 对端用它重建卡。</summary>
        public string CardSoName = "";
        /// <summary>人类可读的卡名，只用于日志/横幅。</summary>
        public string CardName = "";
        /// <summary>
        /// 牌面上每一个 `RNumber` 的当前点数，按 `GetComponentsInChildren` 的顺序。
        ///
        /// 必须是 `RNumber.number`（玩家看到的那个数），不能用 `GetStableIntNumber()`
        /// ——后者对骰子型返回 `(最小+最大)/2`，重放出来就是另一个数。
        /// </summary>
        public int[] Numbers = new int[0];
        public int TargetKind;
        public int TargetId = -1;
    }

    /// <summary>
    /// **出牌的战果上报**：这张牌在我自己机器上结算完了，共享世界（敌人血量/上限/意图/状态）现在是这个样。
    /// 见 <see cref="CastResultSync"/> 与 <see cref="ActionKind.CastResult"/>。
    ///
    /// `Text` 的格式和 <see cref="EnemyStateAction.Text"/> **完全一样**（`编号:段1,段2/上限|意图|状态`），
    /// 因为接收端就是拿它喂给 `EnemySync.ApplyRemote` —— 写的是绝对值，天然幂等。
    /// </summary>
    [Serializable]
    internal class CastResultAction
    {
        /// <summary>是谁打出的牌（也是这条上报去重键的一半）。</summary>
        public int Seat;
        /// <summary>上报方自己的上报序号（从 1 开始）。和 <see cref="Seat"/> 一起去重，保留最近 64 条。</summary>
        public int Seq;
        /// <summary>
        /// 这条上报对应哪一次出牌（<see cref="CastReplayAction.Seq"/>；0 = 说不上是哪张牌，
        /// 例如直接用骰子改怪身上的数字）。房主靠它判断"这张牌我自己算过没有"。
        /// </summary>
        public int CastSeq;
        /// <summary>共享敌人的绝对值快照（与 <see cref="EnemyStateAction.Text"/> 同格式）。</summary>
        public string Text = "";
        /// <summary>快照里有几只怪（只用于日志/校验）。</summary>
        public int Count;
    }

    /// <summary>
    /// 黑鱼「死锁」全队预算的控制报文（见 <see cref="DiceBudget"/>）。
    /// Op：1=客机请求、2=房主批准、3=房主拒绝、4=客机未用成退款、5=房主广播 SharedDicePool。
    /// </summary>
    [Serializable]
    internal class DiceBudgetAction
    {
        public int Op;
        /// <summary>本回合全队还剩几次（Grant 的 -1 表示“不占公共账”的自由放行）。</summary>
        public int Remaining = -1;
        /// <summary>本回合全队总量（= 死锁策略数值 X）。</summary>
        public int Total;
        public int FromPeer = -1;
        public int TargetPeer = -1;
        public int RequestId;
        /// <summary>请求对应的同场战斗 ID（BattleScope.LocalBattleId）；不同战斗不共用。</summary>
        public int BattleId = -1;
        /// <summary>Op=Rule 时：1=全队共用，0=各人一份。</summary>
        public int Shared;
    }

    /// <summary>
    /// 分叉检测：把自己看到的"共享世界"压成一行发给同伴对一遍（PLAN §3 A5）。
    /// 放的全是共享对象 —— 敌人/地图；私有数据故意不放。
    /// （紫雾 2026-10-23 已退役：它是每个玩家各看各的本地东西，见 WORKORDER §16）
    /// </summary>
    [Serializable]
    internal class SharedCheckAction
    {
        public int Peer = -1;
        public string Text = "";
    }


    /// <summary>
    /// 动作的编解码。
    ///
    /// ⚠️ **不要换成 `JsonUtility`。** 实测它在这里把每个动作都序列化成 `"{}"`
    /// （加 `[Serializable]` 也一样），对端一律"无法解码的动作被忽略"。
    /// 现在走自己写的 <see cref="WireCodec"/>：反射按 public 字段递归，纯文本，日志里能直接读。
    ///
    /// 新增动作类型只要做三件事：在 <see cref="KindOf"/> 加分支、在 <see cref="KindType"/> 加分支、
    /// 动作类本身的字段保持 public。**同步层完全不需要改** —— 这是把 payload 做成不透明字节的收益。
    /// </summary>
    internal sealed class GameActionCodec : IGameActionCodec
    {
        public int KindOf(object action)
        {
            if (action is PlayCardAction) return (int)ActionKind.PlayCard;
            if (action is MonsterActionData) return (int)ActionKind.MonsterAction;
            if (action is ModifyDiceAction) return (int)ActionKind.ModifyDice;
            if (action is ModifyHpAction) return (int)ActionKind.ModifyHp;
            if (action is ModifyChargeAction) return (int)ActionKind.ModifyCharge;
            if (action is InsertCardAction) return (int)ActionKind.InsertCard;
            if (action is InsertContentAction) return (int)ActionKind.InsertContent;
            if (action is GiftItemAction) return (int)ActionKind.GiftItem;
            if (action is CommandPlayAction) return (int)ActionKind.CommandPlay;
            if (action is MirrorCommand) return (int)ActionKind.CommandMirror;
            if (action is IntentionPickAction) return (int)ActionKind.IntentionPick;
            if (action is MapLayoutAction) return (int)ActionKind.MapLayout;
            if (action is RunStartAction) return (int)ActionKind.RunStart;
            if (action is EnemyStateAction) return (int)ActionKind.EnemyState;
            if (action is PlayerStateAction) return (int)ActionKind.PlayerState;
            if (action is TurnEndAction) return (int)ActionKind.TurnEnd;
        if (action is TurnReadyAction) return (int)ActionKind.TurnReady;
            if (action is ReviveAction) return (int)ActionKind.Revive;
            if (action is CorruptionAction) return (int)ActionKind.Corruption;
            if (action is SharedCheckAction) return (int)ActionKind.SharedCheck;
            if (action is DiceBudgetAction) return (int)ActionKind.DiceBudget;
            if (action is RuleValuesAction) return (int)ActionKind.RuleValues;
            if (action is NodeDoneAction) return (int)ActionKind.NodeDone;
            if (action is MapTapeAction) return (int)ActionKind.MapTape;
            if (action is CardSeenAction) return (int)ActionKind.CardSeen;
            if (action is CastReplayAction) return (int)ActionKind.CastReplay;
            if (action is CastResultAction) return (int)ActionKind.CastResult;
            if (action is EnemyScaleAction) return (int)ActionKind.EnemyScale;
            if (action is EnemyScaleAckAction) return (int)ActionKind.EnemyScaleAck;
            if (action is EnemyHpSetAction) return (int)ActionKind.EnemyHpSet;
            // ★ 少了这一行整条伤害同步就不成立（M1 上线时实测踩到）：报文发出去了，
            //   但对端 `KindOf` 认不出 → 落到 `Unknown` → 直接被丢，日志里只有"广播"没有"应用"。
            if (action is EnemyHpDeltaAction) return (int)ActionKind.EnemyHpDelta;
            if (action is EnemyHpDeltaBatchAction) return (int)ActionKind.EnemyHpDeltaBatch;
            if (action is AscensionAction) return (int)ActionKind.AscensionValue;
            return (int)ActionKind.Unknown;
        }

        private static Type KindType(int kind)
        {
            switch ((ActionKind)kind)
            {
                case ActionKind.PlayCard: return typeof(PlayCardAction);
                case ActionKind.MonsterAction: return typeof(MonsterActionData);
                case ActionKind.ModifyDice: return typeof(ModifyDiceAction);
                case ActionKind.ModifyHp: return typeof(ModifyHpAction);
                case ActionKind.ModifyCharge: return typeof(ModifyChargeAction);
                case ActionKind.InsertCard: return typeof(InsertCardAction);
                case ActionKind.InsertContent: return typeof(InsertContentAction);
                case ActionKind.GiftItem: return typeof(GiftItemAction);
                case ActionKind.CommandPlay: return typeof(CommandPlayAction);
                case ActionKind.CommandMirror: return typeof(MirrorCommand);
                case ActionKind.IntentionPick: return typeof(IntentionPickAction);
                case ActionKind.MapLayout: return typeof(MapLayoutAction);
                case ActionKind.RunStart: return typeof(RunStartAction);
                case ActionKind.EnemyState: return typeof(EnemyStateAction);
                case ActionKind.PlayerState: return typeof(PlayerStateAction);
                case ActionKind.TurnEnd: return typeof(TurnEndAction);
                case ActionKind.TurnReady: return typeof(TurnReadyAction);
                case ActionKind.Revive: return typeof(ReviveAction);
                case ActionKind.Corruption: return typeof(CorruptionAction);
                case ActionKind.SharedCheck: return typeof(SharedCheckAction);
                case ActionKind.DiceBudget: return typeof(DiceBudgetAction);
                case ActionKind.RuleValues: return typeof(RuleValuesAction);
                case ActionKind.NodeDone: return typeof(NodeDoneAction);
                case ActionKind.MapTape: return typeof(MapTapeAction);
                case ActionKind.CardSeen: return typeof(CardSeenAction);
                case ActionKind.CastReplay: return typeof(CastReplayAction);
                case ActionKind.CastResult: return typeof(CastResultAction);
                // 组队难度：事件 + 回执 + 不符重发（用户 m10898）。通道不变，仍是 Control。
                case ActionKind.EnemyScale: return typeof(EnemyScaleAction);
                case ActionKind.EnemyScaleAck: return typeof(EnemyScaleAckAction);
                case ActionKind.EnemyHpSet: return typeof(EnemyHpSetAction);
                case ActionKind.EnemyHpDelta: return typeof(EnemyHpDeltaAction);
                case ActionKind.EnemyHpDeltaBatch: return typeof(EnemyHpDeltaBatchAction);
                case ActionKind.AscensionValue: return typeof(AscensionAction);
                default: return null;
            }
        }

        public byte[] Encode(object action)
        {
            if (action == null) return new byte[0];
            return Encoding.UTF8.GetBytes(WireCodec.Write(action));
        }

        public object Decode(int kind, byte[] payload)
        {
            if (payload == null || payload.Length == 0) return null;
            var t = KindType(kind);
            if (t == null) return null;
            return WireCodec.Read(t, Encoding.UTF8.GetString(payload));
        }

        public string Describe(int kind, byte[] payload)
        {
            string text = payload == null ? "" : Encoding.UTF8.GetString(payload).Replace("\n", " ");
            return $"{(ActionKind)kind} {text}";
        }
    }

    /// <summary>
    /// 把 Core 的动作真正作用到游戏上。
    ///
    /// ⚠️ 这里的 <see cref="ExecutePlayCard"/> 是**模板**：
    ///    真正的实现取决于 dnSpy 里看到的出牌方法签名（见 HOOKS.md 的 C 节）。
    ///    在接上之前，联机会话能建立、能互相看到动作、能算校验和，但牌不会真的打出去。
    /// </summary>
    internal sealed class GameActionExecutor : IActionExecutor
    {
        public ExecuteOutcome Execute(object action, in ExecutionContext ctx)
        {
            switch (action)
            {
                case CommandPlayAction play:
                    // 同伴打出的牌 —— 按顺序演一次。失效（目标死了/牌没了/序号对不上）返回 Discarded。
                    // 必须把 ctx 传下去：重放档位要用 ctx.Source（谁打了这张牌）和 ctx.Ordinal
                    // （这是全局第几步）当去重键，两端才算得出同一张牌。
                    return CommandSync.ApplyRemote(play, ctx);

                case MirrorCommand mirror:
                    // 同伴做出的其它决定（结束回合 / 地图选点 / 篝火 / 章节推进…）。
                    // 重建它自己的命令对象，命令自己会入队。
                    return CommandMirror.ApplyRemote(mirror);

                case IntentionPickAction pick:
                    return IntentionSync.ApplyRemote(pick);

                case MapLayoutAction map:
                    // 主机把整章地图发过来，客户端按 NodeID 对号入座改写节点内容。
                    return MapSync.ApplyRemote(map);

                case RunStartAction runStart:
                    // 开局协商：先联机、再开局。职业颜色由主机说了算。
                    return RunSync.ApplyRemote(runStart);

                case EnemyStateAction enemy:
                    // 敌人是共享对象：同伴那只怪掉了多少血，本机同一只怪也照办。
                    return EnemySync.ApplyRemote(enemy);

                case PlayerStateAction state:
                    // 纯显示用：记下同伴的可见状态，队友面板去读。
                    return PlayerStateSync.ApplyRemote(state);

                case ReviveAction revive:
                    return ReviveSync.ApplyRemote(revive.Target, revive.Hp, revive.Pct, revive.All, revive.NodeIndex, revive.FromPeer);

                case CorruptionAction _:
                    // 紫雾同步已退役（用户 m02612：雾是每个玩家各看各的本地东西）。
                    // 老对端仍可能发来这条报文 → 收到就丢。类型留着是为了协议兼容面能解码。
                    return ExecuteOutcome.Discarded;

                case SharedCheckAction _:
                    // 旧式的"定时互比"动作：生产者（那个每 2 秒互比的模块）已删，
                    // 这里只留编解码兼容旧报文，收到就丢。
                    return ExecuteOutcome.Discarded;


                case DiceBudgetAction budget:
                    return DiceBudget.ApplyRemote(budget);

                case CardSeenAction _:
                    // 出牌播报已删除（WP3）：老对端仍可能发来这条报文，收到就丢。
                    // 保留 case 标签（不留空花括号）—— 见下面 NodeDoneAction 那段教训。
                    return ExecuteOutcome.Discarded;

                case CastReplayAction cast:
                    // **A 方案**：队友打出的那张牌，在本机用游戏自己的链路真打一遍。
                    // 必须是独立的 case —— 塞进上面 `CardSeenAction` 的花括号里编译得过却不执行
                    // （见下面 NodeDoneAction 那段教训）。
                    return CastSync.ApplyRemote(cast);

                case CastResultAction result:
                    // **出牌战果上报**：客人打完牌，把共享敌人的绝对值报给房主。
                    // 房主采纳一次（自己已经算过那张牌就丢弃），然后照旧当权威。
                    // 独立 case 标签 —— 见下面 NodeDoneAction 那段教训（别塞进别人的花括号）。
                    return CastResultSync.ApplyRemote(result);

                case EnemyScaleAction scale:
                    // **组队难度包**（房主 → 客人）：只有本节点人数变了才有一包，不是定时。
                    // 独立 case 标签 —— 见下面 NodeDoneAction 那段教训（别塞进别人的花括号里）。
                    return EnemySync.ApplyScale(scale);

                case EnemyScaleAckAction scaleAck:
                    // **难度包回执**（客人 → 房主）：指纹对得上就确认收尾，对不上重发同一轮（最多 3 次）。
                    // 独立 case 标签，同上。
                    return EnemySync.ApplyScaleAck(scaleAck);

                case EnemyHpSetAction hpSet:
                {
                    // **「把这只怪这段血设成这个数」**（谁改谁发，双向）：直接赋值，不比对、不重试。
                    // 独立 case 标签，同上。r36 诊断：记录接收/应用阶段（本地回声也走这里，标 echo）。
                    ResolutionTrace.NoteHpReceived("set", hpSet.FromPeer, hpSet.EnemyId, 1);
                    var hpSetOutcome = EnemySync.ApplyHpSet(hpSet);
                    ResolutionTrace.NoteHpApplyResult("set", hpSet.FromPeer, hpSet.EnemyId, hpSetOutcome, 1);
                    return hpSetOutcome;
                }

                case EnemyHpDeltaAction hpDelta:
                {
                    // **「这只怪这段掉了 N 点」**：对端本地 `cur − N`，总血 ≤ 0 时调游戏自己的
                    // `CheckDeath()`（M1，见 docs\SYNC2-PLAN.md §4）。
                    ResolutionTrace.NoteHpReceived("delta", hpDelta.FromPeer, hpDelta.EnemyId, 1);
                    var hpDeltaOutcome = EnemySync.ApplyHpDelta(hpDelta);
                    ResolutionTrace.NoteHpApplyResult("delta", hpDelta.FromPeer, hpDelta.EnemyId, hpDeltaOutcome, 1);
                    return hpDeltaOutcome;
                }

                case EnemyHpDeltaBatchAction hpBatch:
                {
                    // 一次伤害事件的多段变化量：一条有序动作里全部应用完再落账（校验和对齐）。
                    int hpBatchCount = hpBatch.Sections == null ? 0 : hpBatch.Sections.Length;
                    ResolutionTrace.NoteHpReceived("deltaBatch", hpBatch.FromPeer, hpBatch.EnemyId, hpBatchCount);
                    var hpBatchOutcome = EnemySync.ApplyHpDeltaBatch(hpBatch);
                    ResolutionTrace.NoteHpApplyResult("deltaBatch", hpBatch.FromPeer, hpBatch.EnemyId, hpBatchOutcome, hpBatchCount);
                    return hpBatchOutcome;
                }

                case MapTapeAction tape:
                    // 房主的地图磁带到了：装进 RandomTape，之后本地生成全程念磁带。
                    return MapTapeFlow.ApplyRemote(tape);

                case NodeDoneAction done:
                    // 同伴打完一个节点。
                    // **这里之前是漏的**：上一次加 `MapTape` 时把两个 `if (action is …)` 插到了
                    // `case CardSeenAction seen:` 的**花括号里面**（`return` 之后），编译得过、
                    // 但代码不可达 —— 于是 `KindOf` 认识 NodeDone、`Execute` 却落到 `default`，
                    // 每完成一个节点就刷一条「未处理的动作类型 NodeDoneAction」。
                    // 教训：新增动作类型时，`KindType` + `Execute` 必须各自加**case 标签**，
                    // 光在别的 case 的块里写 `if` 是接不上的。
                    return NodeDoneSync.ApplyRemote(done);

                case TurnEndAction turnEnd:
                    // 同伴说「我结束回合了」—— 回合闸门记账，齐了就一起推进敌人回合。
                    TurnGate.OnRemote(turnEnd);
                    return ExecuteOutcome.Applied;

                case TurnReadyAction turnReady:
                    // **可取消的「准备结束」**（用户 m11061）：独立 case 标签 —— 见上面 NodeDoneAction 那段教训。
                    // 带上发送者：表态必须能被追责（用户 m01312 要求把逻辑漏洞修掉，见 AUDIT-3P 第 5 条）
                    TurnGate.OnRemoteReady(turnReady, ctx.Source);
                    return ExecuteOutcome.Applied;

                case ModifyHpAction hp:
                    // 唯一一个**真的需要单独动作**的：玩家之间直接给血。
                    // 其余"轻量动作"的活全都由命令镜像接手了（见下面那段说明）。
                    return ExecuteModifyHp(hp);

                // ── 以下是**已经没有生产者**的旧动作类型 ──────────────
                //
                // 骨架阶段它们各占一个分支，想着"等确认了游戏方法再接"。
                // 后来的结论是：**根本不用逐个接** —— 命令镜像（CommandMirror）
                // 直接在构造函数入口截实参，任何玩家决定都能原样搬到对端，
                // 下游效果（伤害、塞诅咒、扣法力、改骰面）由游戏自己在两端各展开一次。
                //
                // 所以这些类型留在编解码里只是为了兼容旧日志/旧版本报文，
                // 收到就丢，不再假装"已应用" —— 假装会掩盖真问题。
                case PlayCardAction _:
                case MonsterActionData _:
                case ModifyDiceAction _:
                case ModifyChargeAction _:
                case InsertCardAction _:
                case InsertContentAction _:
                case GiftItemAction _:
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop] 收到一条旧式轻量动作（" + action.GetType().Name +
                        "）—— 现在所有玩家决定都走命令镜像，这条丢弃");
                    return ExecuteOutcome.Discarded;

                case RuleValuesAction ruleAct:
                    // **这一条以前是漏的**（清点时逐个 kind 对出来的）：`KindOf` / `KindType` 都认识
                    // `RuleValues`，`Execute` 却没有它的 case → 每次落 `default`
                    // 打「未处理的动作类型 RuleValuesAction」，**战斗百科的 21 条规则从来没同步过去**。
                    // 教训同 NodeDoneAction：新增动作时 `KindType` 和 `Execute` 必须各加一个 case 标签。
                    return RuleSync.ApplyRemote(ruleAct);

                case AscensionAction ascAct:
                    // 局内进阶等级是共享数值（见 AscensionSync 顶部注释）。
                    // 教训同 RuleValues / NodeDone：KindType 和 Execute 必须各有一个 case 标签。
                    return AscensionSync.ApplyRemote(ascAct);

                case null:
                    DiceCoopPlugin.Log?.LogWarning("[Coop] 无法解码的动作被忽略");
                    return ExecuteOutcome.Discarded;

                default:
                    DiceCoopPlugin.Log?.LogWarning($"[Coop] 未处理的动作类型 {action.GetType().Name}");
                    return ExecuteOutcome.Discarded;
            }
        }

        /// <summary>
        /// 改某人的血量。<c>Delta &gt; 0</c> 走游戏自己的 <c>Character.TakeHeal</c>
        /// （会播回血表现、走遗物触发）；<c>Delta &lt; 0</c> 用 <c>SetHealthPoint</c>
        /// 直接落数（**不造 Damage 结构** —— 那会再跑一遍格挡/减伤，等于把伤害算两遍）。
        /// </summary>
        private static ExecuteOutcome ExecuteModifyHp(ModifyHpAction hp)
        {
            if (hp == null) return ExecuteOutcome.Discarded;

            var type = PlatformTypes.Find("Combat.CharacterPlayer");
            var player = type == null ? null : Singleton(type);
            if (player == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 本机没有 CharacterPlayer，改血量跳过");
                return ExecuteOutcome.Discarded;
            }

            try
            {
                if (hp.Delta > 0)
                {
                    var heal = type.GetMethod("TakeHeal", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (heal != null) { heal.Invoke(player, new object[] { hp.Delta }); }
                    else
                    {
                        var rec = type.GetMethod("TakeRecover", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (rec == null) return ExecuteOutcome.Failed;
                        rec.Invoke(player, new object[] { hp.Delta });
                    }
                }
                else if (hp.Delta < 0)
                {
                    var get = type.GetMethod("GetHealthPoint", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var set = type.GetMethod("SetHealthPoint", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (get == null || set == null) return ExecuteOutcome.Failed;
                    int cur = Convert.ToInt32(get.Invoke(player, null));
                    set.Invoke(player, new object[] { Math.Max(0, cur + hp.Delta) });
                }

                DiceCoopPlugin.Log?.LogInfo($"[Coop] 同伴改血量：Δ{hp.Delta}（原因 {hp.ReasonKind}）");
                return ExecuteOutcome.Applied;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogError("[Coop] 改血量失败：" + ex);
                return ExecuteOutcome.Failed;
            }
        }

        private static object Singleton(Type t)
        {
            try
            {
                var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (p != null) return p.GetValue(null);
                var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                return f?.GetValue(null);
            }
            catch { return null; }
        }

    }

    /// <summary>
    /// 状态采样：每个动作后算一次校验和，用于分叉检测。
    ///
    /// ── 现在是什么状态 ────────────────────────────────────────────
    /// 从 `Assembly-CSharp.dll` 里挖到的真实类型（`CareerManager` / `HeroManager` /
    /// `CardManager` / `PlayerCommandHandler`）**还不足以确定"血量存在哪个字段上"**，
    /// 所以我**不再猜**：这里留一个明确的注入点，由你确认签名后填。
    ///
    /// 没注入之前，采样器返回一个**稳定的占位校验和**（只包含动作序号），
    /// 意思是"分叉检测还没生效"，而不是"伪装成没分叉"。
    /// 等接入后它就会真的抓分叉（见 [2] / [6] 两个测试里的做法）。
    ///
    /// 接入方式：实现 <see cref="IGameStateSource"/> 并赋给 <see cref="Source"/>。
    /// </summary>
    internal interface IGameStateSource
    {
        int GetHealth();
        int GetMaxHealth();
        int GetMoney();
        int GetDeckCount();
        int GetHandCount();
        int GetFloor();
        /// <summary>手牌内容签名。**只哈希卡牌 ID 与顺序，不哈希名字**（见 GameAdapterBridge 注释）。</summary>
        ulong GetHandSignature();
        string Describe();
    }

    /// <summary>
    /// 基于真实游戏类型的状态源。
    ///
    /// 这些类型名**全部是在 `Assembly-CSharp.dll` 里核对过的**（不是猜的）：
    ///
    ///   血量        Combat.CharacterPlayer.Instance.GetHealthPoint()
    ///   血上限      Combat.CharacterPlayer.Instance.GetMaxHealthPoint()
    ///   金币        World.MoneyManager.Instance.GetMoney()
    ///   牌库        Combat.CardManager.Instance.GetCardLibrary()      -> CardBase[]
    ///   手牌        Combat.CardManager.Instance.GetAllPlayerCards()   -> CardBase[]
    ///   弃牌堆      Combat.CardManager.Instance.GetCardGrave()        -> CardBase[]
    ///   层数        World.MapManager.Instance.PathLength()
    ///   卡牌稳定 ID  Card.CardBase.GetCardCoreInfo()                   -> CardCoreInfo
    ///
    /// 用反射而不是直接引用，是为了**游戏更新改名时不会让插件崩**，只是该项变成"读不到"。
    /// 每次采样失败都会打 Warning，方便你定位是哪个字段改了名。
    /// </summary>
    internal sealed class GameStateSource : IGameStateSource
    {
        private readonly Dictionary<string, string> _warned = new Dictionary<string, string>();

        // ── 血量 ──────────────────────────────────────────────────
        public int GetHealth()
        {
            var ch = Singleton("Combat.CharacterPlayer");
            if (ch != null) { var v = CallInt(ch, "GetHealthPoint"); if (v.HasValue) return v.Value; }
            // 兜底：CampaignInformation 上的普通字段
            var campaign = FindCampaignInformation();
            if (campaign != null) { var v = FieldInt(campaign, "playerHealth"); if (v.HasValue) return v.Value; }
            WarnOnce("health", "读不到血量：CharacterPlayer.GetHealthPoint 与 CampaignInformation.playerHealth 都失败");
            return -1;
        }

        public int GetMaxHealth()
        {
            var ch = Singleton("Combat.CharacterPlayer");
            if (ch != null) { var v = CallInt(ch, "GetMaxHealthPoint"); if (v.HasValue) return v.Value; }
            var campaign = FindCampaignInformation();
            if (campaign != null) { var v = FieldInt(campaign, "playerMaxHealth"); if (v.HasValue) return v.Value; }
            return -1;
        }

        // ── 金币 ──────────────────────────────────────────────────
        public int GetMoney()
        {
            var mm = Singleton("World.MoneyManager");
            if (mm != null) { var v = CallInt(mm, "GetMoney"); if (v.HasValue) return v.Value; }
            var campaign = FindCampaignInformation();
            if (campaign != null) { var v = FieldInt(campaign, "playerMoney"); if (v.HasValue) return v.Value; }
            WarnOnce("money", "读不到金币：MoneyManager.GetMoney 与 CampaignInformation.playerMoney 都失败");
            return -1;
        }

        // ── 牌堆 ──────────────────────────────────────────────────
        public int GetDeckCount() => ArrayLength("GetCardLibrary");
        public int GetHandCount() => ArrayLength("GetAllPlayerCards");

        private int ArrayLength(string method)
        {
            var cm = Singleton("Combat.CardManager");
            if (cm == null) { WarnOnce("cardmgr", "读不到 CardManager.Instance"); return -1; }
            try
            {
                var m = cm.GetType().GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null) { WarnOnce("cardm_" + method, $"CardManager 上没有 {method}"); return -1; }
                var arr = m.Invoke(cm, null) as Array;
                return arr?.Length ?? -1;
            }
            catch (Exception ex) { WarnOnce("cardm_" + method, $"{method} 调用失败：{ex.Message}"); return -1; }
        }

        // ── 层数 ──────────────────────────────────────────────────
        public int GetFloor()
        {
            var map = Singleton("World.MapManager");
            if (map != null) { var v = CallInt(map, "PathLength"); if (v.HasValue) return v.Value; }
            return -1;
        }

        // ── 手牌内容签名 ──────────────────────────────────────────
        /// <summary>
        /// **只哈希卡牌 ID 与顺序，绝不哈希名字** —— 用本地化名字会直接导致分叉
        /// （杀戮尖塔 2 上线期的真实事故，见 FEASIBILITY.md §7.5）。
        /// </summary>
        public ulong GetHandSignature()
        {
            var h = Checkpoint.Hasher.Create();
            var cm = Singleton("Combat.CardManager");
            if (cm == null) { h.Add(-1); return h.Finish(); }

            Array cards = null;
            try
            {
                var m = cm.GetType().GetMethod("GetAllPlayerCards", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                cards = m?.Invoke(cm, null) as Array;
            }
            catch { }

            if (cards == null) { h.Add(-2); return h.Finish(); }

            bool anyId = false;

            // **必须先排序再哈希。** `GetAllPlayerCards()` 返回的是游戏内部的列表，
            // 它的顺序取决于卡牌对象被创建的先后，而两台机器上"谁先创建"不可能一致
            // （开局的宝物/事件、UI 刷新时机都会影响）。不排序的话两端状态明明一样、
            // 哈希却每次都不一样 —— 实测就是这个原因导致每步都报分叉、联机被自己停掉。
            var ids = new List<int>(cards.Length);
            foreach (var card in cards)
            {
                if (card == null) { ids.Add(-4); continue; }
                int id = CardId(card);
                if (id >= 0) anyId = true;
                ids.Add(id);
            }
            ids.Sort();

            foreach (var id in ids) { h.Add(id); h.Separator(); }

            if (!anyId) WarnOnce("cardid", "取不到卡牌稳定 ID（GetCardCoreInfo / CardCoreInfo 的字段名可能变了）");
            return h.Finish();
        }

        /// <summary>
        /// 卡牌的稳定 ID。用 `GetCardCoreInfo()` 拿到的 `CardCoreInfo`，
        /// 从中找名字里带 Id / Index / Key 的整数字段。
        /// </summary>
        private int CardId(object card)
        {
            try
            {
                var m = card.GetType().GetMethod("GetCardCoreInfo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    var info = m.Invoke(card, null);
                    if (info != null)
                    {
                        var infoType = info.GetType();
                        foreach (var f in infoType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (f.FieldType != typeof(int)) continue;
                            if (!(f.Name.IndexOf("Id", StringComparison.OrdinalIgnoreCase) >= 0
                               || f.Name.IndexOf("Index", StringComparison.OrdinalIgnoreCase) >= 0
                               || f.Name.IndexOf("Key", StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                            return (int)f.GetValue(info);
                        }
                        foreach (var p in infoType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (p.PropertyType != typeof(int)) continue;
                            if (!(p.Name.IndexOf("Id", StringComparison.OrdinalIgnoreCase) >= 0
                               || p.Name.IndexOf("Index", StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                            return (int)p.GetValue(info);
                        }
                    }
                }
            }
            catch { }

            // 退路：卡牌的 InstanceID（同一进程内稳定，但跨机不同）—— 只用于单机自测
            try { return card.GetHashCode(); } catch { return -5; }
        }

        public string Describe()
        {
            return $"HP {GetHealth()}/{GetMaxHealth()}  Money {GetMoney()}  " +
                   $"Deck {GetDeckCount()}  Hand {GetHandCount()}  Path {GetFloor()}";
        }

        // ── 反射工具 ──────────────────────────────────────────────

        private static object Singleton(string fullName)
        {
            var t = PlatformTypes.Find(fullName);
            if (t == null) return null;

            var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (p != null) { try { return p.GetValue(null); } catch { } }
            var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (f != null) { try { return f.GetValue(null); } catch { } }
            return null;
        }

        private static int? CallInt(object instance, string method)
        {
            try
            {
                var m = instance.GetType().GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m == null || m.ReturnType != typeof(int)) return null;
                return (int)m.Invoke(instance, null);
            }
            catch { return null; }
        }

        private static int? FieldInt(object instance, string field)
        {
            try
            {
                var f = instance.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null || f.FieldType != typeof(int)) return null;
                return (int)f.GetValue(instance);
            }
            catch { return null; }
        }

        /// <summary>CampaignInformation 没有明确的持有者，全程序集找一下现存实例。</summary>
        private static object FindCampaignInformation()
        {
            var t = PlatformTypes.Find("Combat.CampaignInformation");
            if (t == null) return null;

            // 静态字段/属性里找
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (f.FieldType == t) { try { var v = f.GetValue(null); if (v != null) return v; } catch { } }
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (p.PropertyType == t) { try { var v = p.GetValue(null); if (v != null) return v; } catch { } }

            return null;
        }

        private void WarnOnce(string key, string msg)
        {
            if (_warned.ContainsKey(key)) return;
            _warned[key] = msg;
            DiceCoopPlugin.Log?.LogWarning("[Coop][状态采样] " + msg);
        }
    }

    /// <summary>游戏类型查找的缓存。避免每次采样都遍历整个程序集。</summary>
    internal static class PlatformTypes
    {
        private static readonly Dictionary<string, Type> _cache = new Dictionary<string, Type>();
        private static Type[] _all;

        internal static Type Find(string fullName)
        {
            Type t;
            if (_cache.TryGetValue(fullName, out t)) return t;

            if (_all == null)
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return null;
                try { _all = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { _all = ex.Types; }
                catch { _all = Array.Empty<Type>(); }
            }

            foreach (var x in _all)
            {
                if (x != null && x.FullName == fullName) { _cache[fullName] = x; return x; }
            }
            _cache[fullName] = null;
            return null;
        }
    }

    internal sealed class GameStateSampler : IGameStateProvider
    {
        internal IGameStateSource Source { get; set; }

        internal bool IsWired => Source != null;


        public Checkpoint Sample(long seq, IReadOnlyList<GameAction> history)
        {
            var cp = new Checkpoint { Seq = seq };
            var h = Checkpoint.Hasher.Create();
            h.Add(seq); h.Separator();

            // ★ 校验和只算**共享世界**（敌人 / 地图），不算自己的私有数据。
            //   紫雾已退役（2026-10-23，WORKORDER §16）：各看各的，不进校验和。
            //
            // 为什么改：这一版之前把本机的 血量/金币/牌库/手牌/手牌签名 全塞进了哈希。
            // 但 DESIGN §4.1 规定这些东西**每人各自持有一份** —— 两个玩家手牌张数本来就不同，
            // 于是"每个动作后算一次校验和"必然次次不一致（实测：出第一张牌就报
            // 「⚠ 状态分叉 @动作 #0 本地 #0 78D55A8B… | 远端 #0 A8E8036E…」，然后直接断开联机）。
            // 一致的东西只有共享对象，校验和就必须只覆盖共享对象。
            //
            // 私有数值仍然读出来写进 `Checkpoint` 的明细字段：它们不参与哈希，
            // 只在分叉转储里给人看，判断"是不是私有状态在漂"。
            if (Source != null)
            {
                try
                {
                    cp.Hp = Source.GetHealth();
                    cp.Gold = Source.GetMoney();
                    cp.DeckCount = Source.GetDeckCount();
                    cp.HandCount = Source.GetHandCount();
                    cp.Floor = Source.GetFloor();
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning($"[Coop] 私有状态读取失败（不影响校验和）：{ex.Message}");
                }
            }

            string shared;
            try { shared = SharedWorldSample.SafeFingerprint(); }
            catch (Exception ex) { shared = "取不到(" + ex.GetType().Name + ")"; }
            cp.Note = shared;

            h.Add(shared);

            if (Source == null)
            {
                // 明确标记"未接入"：哈希里带上一个哨兵，不会和真实状态撞
                h.Add(-1); h.Separator();
                h.Add(history.Count);
            }

            cp.Hash = h.Finish();
            return cp;
        }

        public string Describe()
        {
            if (Source == null) return "（状态采样器未接入 —— 分叉检测暂未生效）";
            try { return Source.Describe(); }
            catch (Exception ex) { return $"（采样失败：{ex.Message}）"; }
        }

        /// <summary>
        /// 只在分叉时才调用。把"能 diff 的东西"尽量全倒出来 ——
        /// STS2 的经验是：两端各存一份快照，然后拿 diff 找根因，这一步省不得。
        /// </summary>
        public string Dump(long seq, IReadOnlyList<GameAction> history)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"===== 状态转储 @动作 #{seq} =====");
            sb.AppendLine($"时间: {DateTime.Now:O}");
            sb.AppendLine($"座位: {DiceCoopPlugin.Runtime?.LocalPeer}");
            sb.AppendLine($"采样: {Describe()}");

            if (Source != null)
            {
                try
                {
                    sb.AppendLine($"血量: {Source.GetHealth()} / {Source.GetMaxHealth()}");
                    sb.AppendLine($"金币: {Source.GetMoney()}");
                    sb.AppendLine($"牌库: {Source.GetDeckCount()}  手牌: {Source.GetHandCount()}  层数: {Source.GetFloor()}");
                    sb.AppendLine($"手牌签名: {Source.GetHandSignature():X16}");
                }
                catch (Exception ex) { sb.AppendLine($"（读取状态失败：{ex.Message}）"); }
            }

            sb.AppendLine();
            sb.AppendLine("--- 动作历史（最后 64 个）---");
            int from = Math.Max(0, (int)seq - 64);
            for (int i = from; i < history.Count; i++)
            {
                sb.AppendLine($"{i}: {history[i]}");
            }

            return sb.ToString();
        }
    }

    /// <summary>把适配层装配到 Runtime 上。接管与解除都走这里。</summary>
    internal static class GameAdapterBridge
    {
        private static GameActionCodec _codec;
        private static GameActionExecutor _executor;
        private static GameStateSampler _sampler;

        internal static void Install(CoopRuntime runtime)
        {
            if (runtime == null) return;
            _codec = _codec ?? new GameActionCodec();
            _executor = _executor ?? new GameActionExecutor();
            _sampler = _sampler ?? new GameStateSampler();

            _sampler.Source = _sampler.Source ?? new GameStateSource();

            runtime.Codec = _codec;
            runtime.Executor = _executor;
            runtime.StateProvider = _sampler;
            runtime.AttachExecutor();

            DiceCoopPlugin.Log?.LogInfo("[Coop] 游戏适配层已装配（Codec / Executor / StateProvider）");
            DiceCoopPlugin.Log?.LogInfo("[Coop] 状态采样自检：" + _sampler.Describe());
            CodecSelfTest();
        }

        /// <summary>
        /// 编解码自检。**这个必须每次启动都跑一遍**：
        /// `JsonUtility` 只序列化带 `[Serializable]` 的类，之前那些动作类全都漏了这个特性，
        /// 结果每个报文都编成 `{}`、对端一律"无法解码的动作被忽略" ——
        /// 界面上看起来像"网络没通"，其实是一个特性没写。
        /// </summary>
        private static void CodecSelfTest()
        {
            try
            {
                var codec = _codec ?? new GameActionCodec();

                object[] samples =
                {
                    new MirrorCommand
                    {
                        Type = "Command.CommandEndTurn",
                        Insert = 0,
                        CauseBusy = true,
                        Note = "自检",
                        Args = new[] { new MirrorArg { Kind = MirrorKind.Int, L = 1, Id2 = -1 } }
                    },
                    new CommandPlayAction
                    {
                        HandIndex = 2, CardId = 7, TargetKind = TargetKind.Enemy, TargetId = 3, HandCountWhenCasted = 5
                    }
                };

                int bad = 0;
                foreach (var s in samples)
                {
                    int kind = codec.KindOf(s);
                    var bytes = codec.Encode(s);
                    var back = codec.Decode(kind, bytes);
                    string json = System.Text.Encoding.UTF8.GetString(bytes);
                    bool ok = back != null;
                    if (!ok) bad++;
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop] 编解码自检 {s.GetType().Name}：{(ok ? "OK" : "失败")} kind={kind} 字节={bytes.Length} json={json}");
                }

                if (bad > 0)
                    DiceCoopPlugin.Log?.LogWarning($"[Coop] ⚠ 编解码自检有 {bad} 条失败 —— 同步报文会全丢，先修这个");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 编解码自检抛异常：" + ex);
            }
        }

        internal static void Uninstall()
        {
            DiceCoopPlugin.Log?.LogInfo("[Coop] 游戏适配层已卸载");
        }

        /// <summary>
        /// 玩家在本地出了一张牌。**这是唯一需要你接进游戏 UI 的调用点。**
        ///
        /// 接法（二选一）：
        ///   A. 在出牌按钮/拖拽的回调里直接调它（推荐，最可控）
        ///   B. 用 Harmony 给游戏真正的出牌方法挂 Prefix，在里面调它并 return false（阻止本地直接执行），
        ///      由动作日志统一走 Executor 执行 —— 这样连"本地立即执行"也只执行一次。
        /// </summary>
        internal static bool LocalPlayCard(int handIndex, int targetId, int cardId, int cost)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return false;   // 单机：交给游戏原逻辑

            var action = new PlayCardAction
            {
                HandIndex = handIndex,
                TargetId = targetId,
                CardId = cardId,
                Cost = cost
            };

            bool accepted = rt.SubmitAction(action);
            if (accepted)
            {
                DiceCoopPlugin.Log?.LogInfo($"[Coop] 本地出牌已提交并立即生效：手牌#{handIndex} 卡{cardId} → 目标{targetId}");
            }
            return true;   // 已由联机路径接管，调用方不要重复执行
        }

        /// <summary>
        /// 火堆这类**纯私有**的本地动作。它不进网络，只在本地执行 ——
        /// 但它仍然走一遍 Executor，这样"给自己回血"和"给队友回血"用的是同一条代码路径，
        /// 将来要加跨玩家交互时不需要改结构。
        ///
        /// 注意：这不是"为了将来才同步"，恰恰相反 —— 它是**明确地不同步**。
        /// 判据见 SyncModel.cs 的 Visibility 注释。
        /// </summary>
        internal static bool LocalRestChoice(int choice, int cardIndex = -1)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return false;   // 单机

            // 私有动作：直接执行，不入网络。
            DiceCoopPlugin.Log?.LogInfo($"[Coop] 本地火堆选择 {choice}（私有数据，不参与同步）");
            ApplyLocalRest(choice, cardIndex);
            return true;
        }

        private static void ApplyLocalRest(int choice, int cardIndex)
        {
            // TODO: 接游戏的火堆逻辑。确认签名后替换。
            // 目标是"给自己回血 / 升级自己的牌"，纯本地，不需要任何网络交互。
            _ = choice; _ = cardIndex;
        }

        // ── 跨玩家交互的提交入口（都带 TargetPeer）────────────────
        // 这些是"别人看得见或判定要用"的动作，所以必须同步。
        // 现在把它们提交给联机层即可；具体执行逻辑在 GameActionExecutor 里待接入。

        /// <summary>
        /// 给某个队友回血（火堆方案 B）。负数表示扣血。
        ///
        /// **只有两人都在场时才允许** —— 这条规则统一由 <see cref="CoopRuntime.CanInteractWith"/> 判定。
        /// </summary>
        internal static bool LocalHealTeammate(int targetPeer, int delta)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return false;

            string reason;
            if (!rt.CanInteractWith(new PeerId(targetPeer), out reason))
            {
                DiceCoopPlugin.Log?.LogWarning($"[Coop] 不能给 P{targetPeer} 回血：{reason}");
                return false;
            }

            return rt.SubmitAction(new ModifyHpAction { TargetPeer = targetPeer, Delta = delta, ReasonKind = 1 });
        }

        /// <summary>给某个队友的骰子充能。同样要求都在场。</summary>
        internal static bool LocalGrantCharge(int targetPeer, int delta)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return false;

            string reason;
            if (!rt.CanInteractWith(new PeerId(targetPeer), out reason))
            {
                DiceCoopPlugin.Log?.LogWarning($"[Coop] 不能给 P{targetPeer} 充能：{reason}");
                return false;
            }

            return rt.SubmitAction(new ModifyChargeAction { TargetPeer = targetPeer, Delta = delta, ReasonKind = 1 });
        }

        /// <summary>赠送（商店交互）。同样要求都在场。</summary>
        internal static bool LocalGift(int targetPeer, int itemId, int slot)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return false;

            string reason;
            if (!rt.CanInteractWith(new PeerId(targetPeer), out reason))
            {
                DiceCoopPlugin.Log?.LogWarning($"[Coop] 不能赠送给 P{targetPeer}：{reason}");
                return false;
            }

            return rt.SubmitAction(new GiftItemAction { TargetPeer = targetPeer, ItemId = itemId, SourceSlot = slot });
        }

        /// <summary>改动一颗骰子的数值（自己的或队友的）。骰子是可见状态，必须同步。</summary>
        internal static bool LocalModifyDice(int diceId, int ownerPeer, int newValue)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return false;
            return rt.SubmitAction(new ModifyDiceAction
            {
                DiceId = diceId,
                OwnerPeer = ownerPeer,
                NewValue = newValue,
                IsDelta = false
            });
        }

        /// <summary>给某个玩家塞一张牌（炸弹、诅咒）。**只塞给指定的那个人。**</summary>
        internal static bool LocalInsertCard(int targetPeer, int cardId, int count = 1)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return false;
            return rt.SubmitAction(new InsertCardAction { TargetPeer = targetPeer, CardId = cardId, Count = count });
        }
    }
}
