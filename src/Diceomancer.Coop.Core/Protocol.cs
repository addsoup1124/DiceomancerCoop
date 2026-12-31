using System;
using System.Text;
using LiteNetLib.Utils;

namespace Diceomancer.Coop
{
    // 注意：PeerId 定义在 PeerId.cs。这里**不要**再定义一份
    // （曾经因为重复定义导致 CS0101，编译时才暴露）。

    /// <summary>
    /// 网络消息类型。首字节固定为它，便于抓包定位。
    ///
    /// 注意：这里**没有**随机数相关的消息了。
    /// 一局的随机数由 runSeed 固定，每个动作自带派生种子，两端各算各的、结果必然相同。
    /// </summary>
    public enum NetMsg : byte
    {
        Hello = 1,
        HelloAck = 2,
        StartRun = 3,       // 主机下发 runSeed + 座位表
        DoAction = 4,       // 我做了这个动作（立即执行，不等任何人）
        ActionOrder = 5,    // 主机广播权威序号（每秒几次，用于消歧）
        Checkpoint = 6,     // 状态校验和（每个动作后，客户端 -> 主机）
        StateDump = 7,      // 分叉时互发完整状态快照
        PeerChanged = 8,
        Ping = 9,
        Pong = 10,
        Chat = 11,
        Kick = 12,
        /// <summary>位置广播：我在哪个地图节点、是否在战斗中。</summary>
        PeerPresence = 13,
        /// <summary>紫雾推进到一个新位置。**已退役**（2026-10-23 F6）：消息号保留只为老对端报文还能解码，收到即丢弃，见 `FogStepMsg`。</summary>
        FogStep = 14,
        /// <summary>有人在某节点开战了，附带加入窗口（集结阶段）。</summary>
        EncounterOpened = 15,
        /// <summary>集结结束，人数与难度锁定。</summary>
        EncounterLocked = 16,
        /// <summary>
        /// 房间里有哪些人（主机维护后广播）。座位号数组，不保证有序，收到方自己排。
        /// 三人以上时 `PlayerCount` 那套"自己 + 主机 = 2"的算法就不成立了，所以必须有这个。
        /// </summary>
        PeerRoster = 17,
        /// <summary>
        /// **状态同步报文** —— 不参与定序，收到就按最新值覆盖。
        ///
        /// 与 `DoAction` / `ActionOrder` 的区别（这条区别是本项目踩过的最大一个坑）：
        /// 那条路要求全局 seq 严格连续，两端计数一旦错开一格，客户端就把之后所有报文塞进
        /// "序号空洞"缓冲区里、永远执行不到（真机表现：房间设置/职业确认/开局全都收不到，
        /// 日志里一直刷 `期望 306，收到 610，缓存`）。
        ///
        /// 而房间设置、种子、职业颜色、位置、敌人血量与意图、玩家血量、紫雾、规则值、地图内容
        /// 都是**状态**，语义是"后到的覆盖先到的"，本来就不需要定序。
        /// </summary>
        Control = 18,

        /// <summary>
        /// **回执** —— 确认收到了某个受保护事件。见 <see cref="CoopSession.SendGuaranteed"/>。
        ///
        /// 只用于"一次性事件"（出牌请求被确认、节点打勾、换图完成、复活）。
        /// 周期性状态**绝不**用确认 —— 状态要的是"变化才发 + 新端全量对齐"，
        /// 给状态加确认只会把流量翻倍、延迟翻倍，而且并不会让状态更正确。
        /// </summary>
        Ack = 19,

        /// <summary>
        /// **受保护事件** —— 需要对方回执的报文外包装。
        ///
        /// 载荷 = uint seq + byte 内层 opcode + 内层序列化字节。
        /// 接收端：①按 seq 去重 ②立刻回 Ack ③按内层 opcode 分派给原来的处理者。
        /// 发送端：未收到 Ack 就按 250ms→1s 退避重发；目标确认掉线（`PeerHealth.Gone`）时立刻注销。
        ///
        /// 这样做的代价是每个事件多一个往返；收益是"这条消息到底有没有被对端处理过"变成
        /// 一个**确定**的问题，而不是靠"每秒钟再推一遍"去猜。
        /// </summary>
        Guaranteed = 20,

        /// <summary>
        /// **序号空洞的显式问答** —— 客机发现「缺了 seq N」就直接问房主，
        /// 房主回答「有」（附动作，等于重发）或「没有」（这一格已过保留窗口）。
        ///
        /// 为什么必须是问答：空洞是**状态**（我缺了哪一格），不是时间。
        /// 等多久都不会自己好，只有对方的回答能改变它。见 <see cref="ActionGapMsg"/>。
        /// </summary>
        ActionGap = 21,

        /// <summary>
        /// **整份重对齐** —— 空洞补不回来（房主的历史里也没有那一格）之后的第二条路。
        ///
        /// 为什么需要它：放弃一格只是"队列别卡死"，两端的状态**已经不一样了**。
        /// 光继续跑只会让分歧越滚越大，所以必须让所有人把自己的全部状态重新推一遍，
        /// 用"覆盖"把不一致抹平。见 <see cref="ResyncMsg"/>。
        ///
        /// 这条消息本身不携带任何游戏状态 —— 它只是一个"请大家各自重推"的口令，
        /// 真正的状态走各自原有的覆盖式通道（规则/紫雾/队友/地图/敌人快照……）。
        /// </summary>
        Resync = 22,

        /// <summary>
        /// **换图报名** —— 用户 m03175：换图节点不再"谁点谁先走"，改成全员报名、人齐了才换图。
        ///
        /// 客机点了换图节点后**不执行**那条换章命令，只发这条报文告诉房主"我这个玩家已就绪"，
        /// 然后就在地图界面上等房主发令（不再有任何过渡页）。房主把「所有活着的、未掉线的人都报名了」当作唯一判据
        /// （倒下的人自动算就绪、`PeerHealth.Gone` 的人直接不阻塞），齐了才生成新图 →
        /// 广播带子 → 再按顺序通道发令全员同时换。
        ///
        /// 为什么必须走可靠投递：丢一条报名就等于"那个人永远没报名"，全队就会一直等下去。
        /// </summary>
        ChapterReady = 23,

        /// <summary>
        /// **队友详情 · 问一句** —— 用户 m03239：队友面板的二级界面要能看见"他有哪些遗物"。
        ///
        /// 遗物本来是**故意不同步**的（`PlayerStateSync.Capture` 里写着理由：自己攒的自己看）。
        /// 所以这条不是周期推送，而是**点开才问**：玩家点开某个队友的详情页时才发一条，
        /// 那一端的本人把自己的遗物名字回一份（见 <see cref="TeammateDetailReply"/>）。
        /// 没人点 = 一个字都不走网络。
        ///
        /// 为什么走可靠投递：这是一次性事件。丢一条，那个详情页就永远空着，
        /// 而"空着"和"他没有遗物"看起来一模一样 —— 等多久也不会自己好。
        /// </summary>
        TeammateDetailRequest = 24,

        /// <summary>
        /// **队友详情 · 答一句** —— 收到 <see cref="TeammateDetailRequest"/> 之后本人回的那一份。
        ///
        /// 点对点：只回给提问的那个人，不广播（别人的界面没问，不该白收一份）。
        /// </summary>
        TeammateDetailReply = 25,

        /// <summary>
        /// **改队友的资源 · 请求** —— 「把 P{Seat} 的{某样东西}改成 {Value}」。
        ///
        /// 用户 m03239 / §4.4 定下的口径：**请求式、指名座位、对方自己执行、不需要对方同意**。
        /// 为什么必须让对方自己执行：血条 / 金币 / 抽牌堆 / 弃牌堆 在他那台机器上是权威的一份，
        /// 我这边只能看见数字（`PlayerStateSync` 推过来的），却没有他那个对象可改。
        /// 所以只能"请他改"，改完他把前后值报回来。
        ///
        /// **不需要对方同意**：这是用户明确要的（这不是交易，是队友之间的操作），
        /// 但**必须有日志记清谁改了谁的什么东西**，出事能查。
        ///
        /// 走可靠投递（一次性事件；丢一条就等于这次操作没发生，而两边数字会永久分叉）。
        /// </summary>
        TeammateResourceRequest = 26,

        /// <summary>
        /// **改队友的资源 · 回报** —— 他执行完把 之前 / 之后 / 成没成 报回来。
        ///
        /// 带 `Before`/`After` 两个绝对值的用处：面板和日志都能自证"真的改了"，
        /// 而不是"发了一条然后就当成功了"。
        /// </summary>
        TeammateResourceResult = 27,
        /// <summary>快速SL：客人请求 / 房主同意（两端一起回到本节点开始前）。</summary>
        QuickSLCall = 28,
        /// <summary>房主发现某客机的来源内 ordinal 缺口，点名要求来源端重发缺失的那一条。</summary>
        OrdinalGapRequest = 29,
        /// <summary>客机 → 房主：我的会话/纪元/化身与已应用序号（重连/首次握手）。</summary>
        SessionHello = 30,
        /// <summary>房主 → 客机：当前会话身份、纪元、上限序号、可重发窗口起点。</summary>
        SessionInfo = 31,
        /// <summary>客机 → 房主：请补发 [FromSeq, ToSeq] 的权威历史（窗口上限 64）。</summary>
        ActionRangeRequest = 32,
        /// <summary>房主 → 客机：一批权威历史；历史已裁掉时 NeedResync=true。</summary>
        ActionRangeBatch = 33,
        /// <summary>房主在每个 ActionBatch 后广播当前 head；客机据此发现没有后续动作的尾缺口。</summary>
        HeadSeqSync = 34
    }

    /// <summary>房间名单：目前连着的一串座位号（含主机）。</summary>
    public class PeerRosterMsg : INetSerializable
    {
        public int[] Peers = Array.Empty<int>();

        public void Serialize(NetDataWriter writer)
        {
            writer.Put((byte)Peers.Length);
            for (int i = 0; i < Peers.Length; i++) writer.Put(Peers[i]);
        }

        public void Deserialize(NetDataReader reader)
        {
            int n = reader.GetByte();
            Peers = new int[n];
            for (int i = 0; i < n; i++) Peers[i] = reader.GetInt();
        }

        public override string ToString()
        {
            var parts = new string[Peers.Length];
            for (int i = 0; i < Peers.Length; i++) parts[i] = "P" + Peers[i];
            return string.Join(",", parts);
        }
    }

    /// <summary>
    /// 集结结束、人数锁定。**收到它之后，任何新加入者都不再改变战斗数值。**
    /// </summary>
    public class EncounterLockedMsg : INetSerializable
    {
        public int NodeIndex;
        public int[] Members = Array.Empty<int>();
        public int EnemyHp;
        public int CardsToTrigger;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(NodeIndex);
            writer.Put(EnemyHp);
            writer.Put(CardsToTrigger);
            writer.Put((byte)Members.Length);
            for (int i = 0; i < Members.Length; i++) writer.Put(Members[i]);
        }

        public void Deserialize(NetDataReader reader)
        {
            NodeIndex = reader.GetInt();
            EnemyHp = reader.GetInt();
            CardsToTrigger = reader.GetInt();
            int n = reader.GetByte();
            Members = new int[n];
            for (int i = 0; i < n; i++) Members[i] = reader.GetInt();
        }
    }

    /// <summary>
    /// 紫雾推进。**已退役**（2026-10-23 F6 减法）：紫雾是每个玩家各看各的本地东西，
    /// 不需要多人同步；原来的推进器（SyncModel.cs 的 FogPacer）已整体删除。
    /// 这里**保留** <see cref="NetMsg.FogStep"/> 与 <see cref="FogStepMsg"/> 只为
    /// **老对端报文还能解码**（协议兼容面），收到即丢弃。
    /// </summary>
    public class FogStepMsg : INetSerializable
    {
        public int FogSteps;
        /// <summary>推这一格时的基准（全员最小步数），用于日志与调试。</summary>
        public int MinSteps;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(FogSteps);
            writer.Put(MinSteps);
        }

        public void Deserialize(NetDataReader reader)
        {
            FogSteps = reader.GetInt();
            MinSteps = reader.GetInt();
        }

        public override string ToString() => $"雾 @ {FogSteps} 格（基准 {MinSteps} 步）";
    }

    /// <summary>
    /// 有人触发了一场战斗，附带"多久内到的人算参战"。
    /// 参战与否**由位置唯一决定**，不需要玩家之间沟通"要不要一起打"。
    /// </summary>
    public class EncounterOpenedMsg : INetSerializable
    {
        public int NodeIndex;
        /// <summary>节点类型（<see cref="NodeKind"/> 的字节值）。</summary>
        public byte Kind;
        public int StartedBy;
        public int WindowMs;
        /// <summary>窗口开始时已经在该节点的人。</summary>
        public int[] PresentNow = Array.Empty<int>();

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(NodeIndex);
            writer.Put(Kind);
            writer.Put(StartedBy);
            writer.Put(WindowMs);
            writer.Put((byte)PresentNow.Length);
            for (int i = 0; i < PresentNow.Length; i++) writer.Put(PresentNow[i]);
        }

        public void Deserialize(NetDataReader reader)
        {
            NodeIndex = reader.GetInt();
            Kind = reader.GetByte();
            StartedBy = reader.GetInt();
            WindowMs = reader.GetInt();
            int n = reader.GetByte();
            PresentNow = new int[n];
            for (int i = 0; i < n; i++) PresentNow[i] = reader.GetInt();
        }
    }

    /// <summary>
    /// 位置广播。**注意"位置"和"触发进度"是两回事：**
    /// · 位置必须广播 —— 因为"两人是否同节点"决定了怪按几人算、能不能互相交互
    /// · 触发进度（走过哪些格子）是私有的，各自保存，不进网络
    /// </summary>
    public class PeerPresence : INetSerializable
    {
        public int Peer;
        public int NodeIndex;
        public bool InCombat;

        /// <summary>
        ///   这个人现在站在**哪张图**上（章节名，取不到就是空串）。
        ///
        ///   为什么非要有它（用户 m02528）：节点下标只在一张图里有意义。
        ///   换章之后各走各的 —— A 已经进了第 3 章、B 还在第 2 章时，
        ///   "4 号节点"在两张图上都叫 4 号，光看下标会把队友的小人画到自己图上，
        ///   这就是串图。空串 = 老版本或读不到，按"同一张图"处理（兼容）。
        /// </summary>
        public string Chapter = "";

        /// <summary>
        /// 这个人现在**是不是倒下了**（等队友在篝火救）。
        ///
        /// 为什么必须塞进这条报文、而且单独走可靠通道（用户 m00001）：
        /// 「倒下」不是一条"位置更新"那么随便的消息 —— 它是**回合闸门的输入**。
        /// 客机独自倒下后，如果这条消息丢了，房主端的闸门会一直等一个永远不会来的
        /// 「结束回合」，表现就是"房主打出的牌动画放了、牌进弃牌堆，但效果不结算"。
        /// 字段放在最后：不破坏前面已经存在的四个字段的读写顺序。
        /// </summary>
        public bool Down;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Peer);
            writer.Put(NodeIndex);
            writer.Put(InCombat);
            writer.Put(Chapter ?? string.Empty, 32);
            writer.Put(Down);   // 追加字段必须在 Chapter 之后（顺序即兼容性）
        }

        public void Deserialize(NetDataReader reader)
        {
            Peer = reader.GetInt();
            NodeIndex = reader.GetInt();
            InCombat = reader.GetBool();
            Chapter = reader.GetString(32) ?? string.Empty;
            Down = reader.GetBool();
        }

        public override string ToString()
            => $"{new PeerId(Peer)} @ 节点{NodeIndex}{(InCombat ? " [战斗]" : "")}{(Down ? " [倒下]" : "")}";
    }

    /// <summary>
    /// 换图报名（用户 m03175）。**只带"我想去哪一章节"**，不含任何游戏状态。
    ///
    /// 方向：客机 → 房主，走 `CoopSession.SendGuaranteed`（丢一条就永远凑不齐人）。
    /// 房主自己点节点时不走网络，直接记在本地就绪集合里。
    /// </summary>
    public class ChapterReadyMsg : INetSerializable
    {
        /// <summary>谁报的名（座位号）。</summary>
        public int Peer;

        /// <summary>想去哪一章（`CommandMoveToNewChapter` 的目标章整数值，绝对值）。</summary>
        public int Chapter;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Peer);
            writer.Put(Chapter);
        }

        public void Deserialize(NetDataReader reader)
        {
            Peer = reader.GetInt();
            Chapter = reader.GetInt();
        }

        public override string ToString() => $"P{Peer} 报名去第 {Chapter} 章";
    }

    /// <summary>
    /// 队友详情 · 请求：「把你身上的遗物告我一份。」
    ///
    /// 方向：任意一端 → 想看的那一端（点对点）。走 `CoopSession.SendGuaranteed`。
    /// 只带提问者的座位号 —— 应答方靠它知道该回给谁（不该去猜 `from`）。
    /// </summary>
    public class TeammateDetailRequestMsg : INetSerializable
    {
        /// <summary>谁在问（座位号）。</summary>
        public int Peer;

        /// <summary>
        /// 要看谁的遗物（座位号）。
        ///
        /// 为什么请求里必须写清楚"要看谁"：传输是**星形** —— 客机的 `SendTo` 一律打到房主，
        /// 目标参数在传输层被忽略（`LiteNetTransport.SendTo` 的 client 分支只发 FirstPeer）。
        /// 于是"客机A 点开 客机B"的请求实际落在房主手上，房主靠这个字段才知道
        /// 该自己回答、还是该转给 B；否则会把房主的遗物画在 B 的名字底下。
        /// </summary>
        public int About;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Peer);
            writer.Put(About);
        }

        public void Deserialize(NetDataReader reader)
        {
            Peer = reader.GetInt();
            About = reader.GetInt();
        }

        public override string ToString() => $"P{Peer} 要看 P{About} 的遗物";
    }

    /// <summary>
    /// 队友详情 · 应答：我身上的遗物清单。
    ///
    /// `Relics` 用 `\u001F` 分隔 —— 和 `PlayerStateAction.DeckNames` 同一个分隔符，
    /// 面板那边一套拆法，不多记一种格式。
    ///
    /// `Count` 单独放一份，两种用处：
    ///   · 正常时它等于名字个数（名字里万一混进分隔符也不会把"几个"算错）；
    ///   · **-1 表示"我这边读不到"**（反射没抓到手柄 / 还没进局），
    ///     面板据此写"那一端读不到"，而不是骗人写"0 个"。
    /// </summary>
    public class TeammateDetailReplyMsg : INetSerializable
    {
        /// <summary>上限：几十个遗物名字也就几百字节，4096 够用；超了 LiteNetLib 截断，不崩。</summary>
        public const int MaxRelicChars = 4096;

        /// <summary>
        /// 说明文字的上限。说明比名字长得多（一条几十到几百字符，还带颜色标签），
        /// 十几个遗物就可能上万，所以单独给一份额度；超了同样只截断，不崩。
        /// </summary>
        public const int MaxDescChars = 16384;

        /// <summary>这是谁的遗物（座位号）。</summary>
        public int Peer;

        /// <summary>
        /// 谁想看（提问者的座位号）。
        ///
        /// 客机的应答同样只能打到房主（星形传输），房主靠它知道该转给谁；
        /// 房主自己就是提问者时它等于房主自己的座位，直接收下即可。
        /// </summary>
        public int Ask;

        /// <summary>一共几个；-1 = 那一端读不到。</summary>
        public int Count;

        /// <summary>名字，`\u001F` 分隔。</summary>
        public string Relics = "";

        /// <summary>
        /// 每个遗物的说明文字，和 `Relics` **一一对应**（同一个下标就是同一条）。
        ///
        /// 为什么要让**本人**发过来：遗物说明不是查表能查到的，它是
        /// `RelicBase.GetEffectDescription()` 拿自己身上那些效果现场拼出来的；
        /// 本地照着重造一个临时遗物去算，至尊骰这类（`RelicMainType=Active`、
        /// 主效果不在 `mainEffectInfo` 里）重造出来是空的，一取就空引用。
        /// 而本人身上那颗是游戏自己初始化好的，原文就在那儿。
        /// 空串 = 这一条我这边取不到说明。
        /// </summary>
        public string Descs = "";

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Peer);
            writer.Put(Ask);
            writer.Put(Count);
            writer.Put(Relics ?? string.Empty, MaxRelicChars);
            writer.Put(Descs ?? string.Empty, MaxDescChars);
        }

        public void Deserialize(NetDataReader reader)
        {
            Peer = reader.GetInt();
            Ask = reader.GetInt();
            Count = reader.GetInt();
            Relics = reader.GetString(MaxRelicChars) ?? string.Empty;
            Descs = reader.GetString(MaxDescChars) ?? string.Empty;
        }

        public override string ToString() => $"P{Peer} 的遗物 {Count} 个（P{Ask} 在看）";
    }

    /// <summary>
    /// 改队友的资源（§4.4）。
    ///
    /// 四样东西是用户点名的：**血量 / 金币 / 抽牌堆 / 弃牌堆**。
    /// 全部是**设值语义**（"改成 X"），不是增量 —— 见文件头那条理由。
    ///
    /// 与 <see cref="TeammateDetailRequestMsg"/> 一样带 `Ask`/`Seat` 两个座位号：
    /// 传输是星形（客机的 `SendTo` 一律打到房主），客机↔客机要靠房主转一手，
    /// 少了这两个字段房主就不知道该转给谁、也不知道该署名给谁。
    /// </summary>
    public class TeammateResourceRequestMsg : INetSerializable
    {
        public const int KindHp = 0;
        public const int KindGold = 1;
        public const int KindDraw = 2;
        public const int KindDiscard = 3;

        /// <summary>血量上限。原生 `CharacterPlayer.SetMaxHealthPoint(int)`。</summary>
        public const int KindMaxHp = 4;

        /// <summary>能量（法力骰子的数量）。法力不是单个整数，读写见 TeammateResource.ApplyEnergy。</summary>
        public const int KindEnergy = 5;

        /// <summary>原因串上限：只用来写日志，别让它占带宽。</summary>
        public const int MaxReasonChars = 96;

        /// <summary>谁要改（座位号）。日志里署名用。</summary>
        public int Ask;

        /// <summary>改谁的（座位号）。</summary>
        public int Seat;

        /// <summary>改哪一样：<see cref="KindHp"/> / <see cref="KindGold"/> / <see cref="KindDraw"/> / <see cref="KindDiscard"/>。</summary>
        public int Kind;

        /// <summary>改成多少（`Mode=ModeSet` 时是绝对值，`Mode=ModeAdd` 时是增量）。</summary>
        public int Value;

        /// <summary>设值：把这一样**改成** <see cref="Value"/>。</summary>
        public const int ModeSet = 0;

        /// <summary>
        /// 增量：在**他自己当前的数**上加 <see cref="Value"/>（负数就是减）。
        ///
        /// 为什么要有这一种：面板上显示的数字可能是几秒前的，按"设成 X"发出去会把人家的数
        /// 拉回旧值；"加 1 / 减 1"由他那台机器按自己的当前值算，永远准。
        /// </summary>
        public const int ModeAdd = 1;

        /// <summary>用哪种：<see cref="ModeSet"/> 或 <see cref="ModeAdd"/>。</summary>
        public int Mode;

        /// <summary>为什么改（"骰子"、"卡牌效果"…），只进日志。</summary>
        public string Reason = "";

        public static string KindName(int kind)
        {
            if (kind == KindHp) return "血量";
            if (kind == KindGold) return "金币";
            if (kind == KindDraw) return "抽牌堆";
            if (kind == KindDiscard) return "弃牌堆";
            if (kind == KindMaxHp) return "血量上限";
            if (kind == KindEnergy) return "能量";
            return "未知资源(" + kind + ")";
        }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Ask);
            writer.Put(Seat);
            writer.Put(Kind);
            writer.Put(Value);
            writer.Put(Mode);
            writer.Put(Reason ?? string.Empty, MaxReasonChars);
        }

        public void Deserialize(NetDataReader reader)
        {
            Ask = reader.GetInt();
            Seat = reader.GetInt();
            Kind = reader.GetInt();
            Value = reader.GetInt();
            Mode = reader.GetInt();
            Reason = reader.GetString(MaxReasonChars) ?? string.Empty;
        }

        public override string ToString() => $"P{Ask} 要把 P{Seat} 的{KindName(Kind)}改成 {Value}";
    }

    /// <summary>改队友的资源 · 回报：他那边改成什么样了。</summary>
    public class TeammateResourceResultMsg : INetSerializable
    {
        /// <summary>谁要改的（原样带回来，房主转手时靠它找到该交给谁）。</summary>
        public int Ask;

        /// <summary>改的是谁（座位号）。</summary>
        public int Seat;

        /// <summary>哪一样（同 <see cref="TeammateResourceRequestMsg"/>）。</summary>
        public int Kind;

        /// <summary>改之前是多少（读不到时为 -1）。</summary>
        public int Before;

        /// <summary>改之后是多少（读不到 / 没改成时为 -1）。</summary>
        public int After;

        /// <summary>他那边真的动手了吗。</summary>
        public bool Ok;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Ask);
            writer.Put(Seat);
            writer.Put(Kind);
            writer.Put(Before);
            writer.Put(After);
            writer.Put(Ok);
        }

        public void Deserialize(NetDataReader reader)
        {
            Ask = reader.GetInt();
            Seat = reader.GetInt();
            Kind = reader.GetInt();
            Before = reader.GetInt();
            After = reader.GetInt();
            Ok = reader.GetBool();
        }

        public override string ToString() =>
            $"P{Seat} 的{TeammateResourceRequestMsg.KindName(Kind)}：{Before} → {After}{(Ok ? "" : "（没改成）")}";
    }

    /// <summary>
    /// 一个玩家动作。
    ///
    /// 三条不变式，缺一不可：
    ///   1. <see cref="Seq"/> 由主机统一分配，两端按 (Seq, Source) 顺序执行 → 顺序一致
    ///   2. <see cref="Seed"/> 由 (runSeed, Source, Ordinal) 派生，**与到达时间无关** → 随机结果一致
    ///   3. <see cref="Payload"/> 用不透明字节 → Steam / UDP 两种传输层共用同一套协议
    ///
    /// 第 2 条是整个联机方案能"立即生效"的关键：
    /// 因为动作的随机结果不依赖"它在全局序列里的位置"，所以本地可以先执行、后对齐，
    /// 不需要等待、不需要锁步、不需要引入随机数往返 RPC。
    /// </summary>
    public class GameAction : INetSerializable
    {
        /// <summary>主机分配的全局序号。本地执行时可能是 -1（尚未对齐），收到权威顺序后回填。</summary>
        public long Seq = -1;

        /// <summary>谁做的。</summary>
        public int Source;

        /// <summary>该玩家的第几个动作，用于派生种子与去重。</summary>
        public int Ordinal;

        /// <summary>由 (runSeed, Source, Ordinal) 派生的动作种子。</summary>
        public int Seed;

        /// <summary>动作类型。由游戏适配层定义，Core 不解释。</summary>
        public int Kind;

        /// <summary>动作负载（目标 ID、手牌索引等）。由游戏适配层序列化。</summary>
        public byte[] Payload = Array.Empty<byte>();

        /// <summary>客户端本地创建时间（毫秒 tick），仅用于日志与延迟统计，不参与确定性。</summary>
        public long LocalTimeMs;

        /// <summary>动态参数的展示文本（日志/回放用），不参与确定性。</summary>
        public string Debug;

        public GameAction() { }

        public GameAction(PeerId source, int ordinal, int seed, int kind, byte[] payload)
        {
            Source = source.Value;
            Ordinal = ordinal;
            Seed = seed;
            Kind = kind;
            Payload = payload ?? Array.Empty<byte>();
        }

        public PeerId SourcePeer => new PeerId(Source);

        /// <summary>主机的分配顺序优先，其次按来源号，最后按序号 —— 两端必须完全一致。</summary>
        public static int Compare(GameAction x, GameAction y)
        {
            int c = x.Seq.CompareTo(y.Seq);
            if (c != 0) return c;
            c = x.Source.CompareTo(y.Source);
            if (c != 0) return c;
            return x.Ordinal.CompareTo(y.Ordinal);
        }

        /// <summary>去重用键。同一个人同一个 ordinal 只可能是同一个动作。</summary>
        public long IdKey => ((long)Source << 32) ^ (uint)Ordinal;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Seq);
            writer.Put(Source);
            writer.Put(Ordinal);
            writer.Put(Seed);
            writer.Put(Kind);
            writer.Put(LocalTimeMs);
            writer.Put((ushort)Payload.Length);
            for (int i = 0; i < Payload.Length; i++) writer.Put(Payload[i]);
            writer.Put(Debug ?? string.Empty, 120);
        }

        public void Deserialize(NetDataReader reader)
        {
            Seq = reader.GetLong();
            Source = reader.GetInt();
            Ordinal = reader.GetInt();
            Seed = reader.GetInt();
            Kind = reader.GetInt();
            LocalTimeMs = reader.GetLong();
            int n = reader.GetUShort();
            if (Payload == null || Payload.Length != n) Payload = new byte[n];
            for (int i = 0; i < n; i++) Payload[i] = reader.GetByte();
            Debug = reader.GetString(120);
        }

        public override string ToString()
            => $"seq{(Seq < 0 ? "-" : Seq.ToString())} {SourcePeer}#{Ordinal} kind{Kind} seed{Seed} ({Payload.Length}B)";
    }

    /// <summary>一批动作。主机按顺序下发。</summary>
    public class ActionBatch : INetSerializable
    {
        public GameAction[] Actions = Array.Empty<GameAction>();

        public ActionBatch() { }

        public ActionBatch(GameAction[] actions) { Actions = actions ?? Array.Empty<GameAction>(); }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put((ushort)Actions.Length);
            for (int i = 0; i < Actions.Length; i++) Actions[i].Serialize(writer);
        }

        public void Deserialize(NetDataReader reader)
        {
            int n = reader.GetUShort();
            if (Actions == null || Actions.Length != n) Actions = new GameAction[n];
            for (int i = 0; i < n; i++)
            {
                if (Actions[i] == null) Actions[i] = new GameAction();
                Actions[i].Deserialize(reader);
            }
        }
    }

    /// <summary>开局握手：主机把 runSeed、座位表和内容版本一起下发。</summary>
    public class StartRunMsg : INetSerializable
    {
        /// <summary>本局固定的随机种子。全局只下发一次，之后不再需要任何随机数同步。</summary>
        public int Seed;

        /// <summary>内容版本。两端不一致直接拒绝连接 —— 内容不同必然分叉。</summary>
        public int ContentVersion;

        public string[] Names = Array.Empty<string>();
        public byte MaxPlayers;

        /// <summary>主机分配给**收包方**的座位号。0 永远是主机，-2 是系统。</summary>
        public byte AssignedId;

        /// <summary>
        /// 主机的 MOD 版本号（如 "0.2.3"）。与 <see cref="ContentVersion"/> 分工不同：
        /// 那个管"协议格式变没变"，这个管"我们装的是不是同一份构建"。
        /// 协议没变但业务逻辑改了（很常见）时，只有它拦得住。
        /// </summary>
        public string CoopVersion;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Seed);
            writer.Put(ContentVersion);
            writer.Put(MaxPlayers);
            writer.Put(AssignedId);
            writer.Put((byte)Names.Length);
            for (int i = 0; i < Names.Length; i++) writer.Put(Names[i] ?? string.Empty, 32);
            writer.Put(CoopVersion ?? string.Empty, 24);
        }

        public void Deserialize(NetDataReader reader)
        {
            Seed = reader.GetInt();
            ContentVersion = reader.GetInt();
            MaxPlayers = reader.GetByte();
            AssignedId = reader.GetByte();
            int n = reader.GetByte();
            Names = new string[n];
            for (int i = 0; i < n; i++) Names[i] = reader.GetString(32);
            CoopVersion = reader.GetString(24);
        }
    }

    /// <summary>
    /// 状态校验和。STS2 的做法：**每个动作执行后**就算一次，客户端发给主机比对。
    /// 粒度做到动作级，出问题时能直接定位到是哪一张牌。
    /// </summary>
    public class Checkpoint : INetSerializable
    {
        public long Seq;
        public ulong Hash;
        public int Hp, Gold, DeckCount, HandCount, Floor;

        /// <summary>
        /// 参与哈希的**共享世界指纹**（敌人 / 紫雾 / 地图），格式见
        /// `SharedWorldSample.Fingerprint()`。`Hp/Gold/Deck/Hand` 那几个字段只用于日志
        /// （私有数据，两端本来就不该相等），真正决定 `Hash` 的是这一串。
        /// </summary>
        public string Note;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Seq);
            writer.Put((long)Hash);
            writer.Put(Hp);
            writer.Put(Gold);
            writer.Put(DeckCount);
            writer.Put(HandCount);
            writer.Put(Floor);
            writer.Put(Note ?? string.Empty, 512);
        }

        public void Deserialize(NetDataReader reader)
        {
            Seq = reader.GetLong();
            Hash = (ulong)reader.GetLong();
            Hp = reader.GetInt();
            Gold = reader.GetInt();
            DeckCount = reader.GetInt();
            HandCount = reader.GetInt();
            Floor = reader.GetInt();
            Note = reader.GetString(512);
        }

        /// <summary>FNV-1a：稳定、与平台无关、够快。</summary>
        public struct Hasher
        {
            private ulong _h;

            public static Hasher Create() => new Hasher { _h = 14695981039346656037UL };

            public void Add(int value) => Add((ulong)(uint)value);
            public void Add(long value) => Add((ulong)value);
            public void Add(bool value) => Add(value ? 1UL : 0UL);

            public void Add(string value)
            {
                if (string.IsNullOrEmpty(value)) { Add(0UL); return; }
                var bytes = Encoding.UTF8.GetBytes(value);
                for (int i = 0; i < bytes.Length; i++) Add((ulong)bytes[i]);
                Add(0xFFUL);
            }

            public void Add(ulong value)
            {
                unchecked
                {
                    for (int i = 0; i < 8; i++)
                    {
                        _h ^= (value >> (i * 8)) & 0xFF;
                        _h *= 1099511628211UL;
                    }
                }
            }

            /// <summary>元素分隔，避免 [1,23] 和 [12,3] 撞哈希。</summary>
            public void Separator() => Add(0x7EUL);

            public ulong Finish() => _h;
        }
    }

    /// <summary>空洞问答的种类。</summary>
    public enum GapAskKind : byte
    {
        /// <summary>客机 → 房主：我没有 seq N 这一格，请重发。</summary>
        Request = 0,
        /// <summary>房主 → 客机：有，附在 <see cref="ActionGapMsg.Action"/> 里。</summary>
        Found = 1,
        /// <summary>房主 → 客机：没有这一格（已过保留窗口）。客机据此**放弃**该空洞并继续。</summary>
        Unknown = 2
    }

    /// <summary>
    /// **序号空洞的显式问答**（<see cref="NetMsg.ActionGap"/>）。
    ///
    /// 为什么需要它：动作按 (Source, Ordinal) 编号、按主机分配的 Seq 执行。一旦某一格
    /// 真的丢了（对端在发包瞬间断开、或单包上限把包截断），后面所有动作会全部停在
    /// 缓冲里**永久不再执行**，而现场只剩一行 GapSize 数字 —— 可发现、不可修。
    ///
    /// 空洞是**状态**，不是时间：等多久都不会自己好。所以只能问，让对方的回答改变它 ——
    ///   · Found   → 客机把这一格补进队列，缓冲连锁放行（ActionLog.AcceptGapRepair）
    ///   · Unknown → 客机明确放弃这一格并报告历史已分叉，队列继续走（ActionLog.AbandonGap）
    /// 全程没有任何超时：修好还是放弃，只由这条回答决定（或传输层报 PeerHealth.Gone）。
    ///
    /// 走 <see cref="CoopSession.SendGuaranteed"/> 的送达确认，所以请求与回答都不会静默丢失；
    /// 重复投递由那边的 seq 去重吃掉 —— 同一个空洞不会被回答两次，也不会引发重问。
    /// </summary>
    public class ActionGapMsg : INetSerializable
    {
        /// <summary><see cref="GapAskKind"/> 的字节值。</summary>
        public byte Kind;

        /// <summary>缺的是哪一格（权威序号）。</summary>
        public long Seq;

        /// <summary>Kind == Found 时有效（房主重发的那个动作）；其余情况为 null。</summary>
        public GameAction Action;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Kind);
            writer.Put(Seq);
            if (Kind == (byte)GapAskKind.Found) (Action ?? new GameAction()).Serialize(writer);
        }

        public void Deserialize(NetDataReader reader)
        {
            Kind = reader.GetByte();
            Seq = reader.GetLong();
            if (Kind == (byte)GapAskKind.Found)
            {
                Action = new GameAction();
                Action.Deserialize(reader);
            }
            else Action = null;
        }

        public override string ToString()
            => Kind == (byte)GapAskKind.Request ? $"空洞请求 seq{Seq}"
             : Kind == (byte)GapAskKind.Found ? $"空洞回答 seq{Seq} = 有"
             : $"空洞回答 seq{Seq} = 没有";
    }

    /// <summary>
    /// 房主 → 客机：来源内 ordinal 缺口 NACK。
    /// 客机按原 Source/Ordinal 重发 <c>PendingOrder</c> 中缺失的动作（主机幂等）。
    /// 与 <see cref="ActionGapMsg"/> 不同：那个补的是全局 Seq，这个补的是某来源的 ordinal。
    /// </summary>
    public class OrdinalGapRequestMsg : INetSerializable
    {
        /// <summary>期待收到的下一个来源内 ordinal。</summary>
        public int Expected;

        public void Serialize(NetDataWriter writer) => writer.Put(Expected);
        public void Deserialize(NetDataReader reader) => Expected = reader.GetInt();
        public override string ToString() => $"ordinal 缺口请求 #{Expected}";
    }

    /// <summary>
    /// 客机发给房主的会话握手/重连简报（NetMsg.SessionHello）。
    /// 首次加入时 SessionId/Epoch 通常还是 0；重连时带本机已知值和已应用水位。
    /// </summary>
    public class SessionHelloMsg : INetSerializable
    {
        public int ContentVersion;
        public string CoopVersion;
        public long SessionId;
        public int Epoch;
        public uint Incarnation;
        public long AppliedSeq = -1;
        public long HighestContiguousSeq = -1;
        public int LastSentOrdinal = -1;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(ContentVersion);
            writer.Put(CoopVersion ?? string.Empty, 24);
            writer.Put(SessionId);
            writer.Put(Epoch);
            writer.Put(Incarnation);
            writer.Put(AppliedSeq);
            writer.Put(HighestContiguousSeq);
            writer.Put(LastSentOrdinal);
        }

        public void Deserialize(NetDataReader reader)
        {
            ContentVersion = reader.GetInt();
            CoopVersion = reader.GetString(24);
            SessionId = reader.GetLong();
            Epoch = reader.GetInt();
            Incarnation = reader.GetUInt();
            AppliedSeq = reader.GetLong();
            HighestContiguousSeq = reader.GetLong();
            LastSentOrdinal = reader.GetInt();
        }
    }

    /// <summary>
    /// 房主对 SessionHello 的答复，也用于 epoch 切换时广播新会话身份。
    /// HeadSeq/MinRetainedSeq 来自房主 ActionLog；客户端可据此知道需要补哪些 Seq。
    /// </summary>
    public class SessionInfoMsg : INetSerializable
    {
        public bool Accepted;
        public string Reason;
        public long SessionId;
        public int Epoch;
        public uint HostIncarnation;
        public uint AcceptedClientIncarnation;
        public long HeadSeq = -1;
        public long MinRetainedSeq;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Accepted);
            writer.Put(Reason ?? string.Empty, 96);
            writer.Put(SessionId);
            writer.Put(Epoch);
            writer.Put(HostIncarnation);
            writer.Put(AcceptedClientIncarnation);
            writer.Put(HeadSeq);
            writer.Put(MinRetainedSeq);
        }

        public void Deserialize(NetDataReader reader)
        {
            Accepted = reader.GetBool();
            Reason = reader.GetString(96);
            SessionId = reader.GetLong();
            Epoch = reader.GetInt();
            HostIncarnation = reader.GetUInt();
            AcceptedClientIncarnation = reader.GetUInt();
            HeadSeq = reader.GetLong();
            MinRetainedSeq = reader.GetLong();
        }
    }

    /// <summary>客机请求一段权威历史（全局 Seq 闭区间）。</summary>
    public class ActionRangeRequestMsg : INetSerializable
    {
        public long FromSeq;
        public long ToSeq;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(FromSeq);
            writer.Put(ToSeq);
        }

        public void Deserialize(NetDataReader reader)
        {
            FromSeq = reader.GetLong();
            ToSeq = reader.GetLong();
        }
    }

    /// <summary>
    /// 房主对 ActionRangeRequest 的回答。Actions 按 Seq 升序、保持原权威顺序；
    /// NeedResync=true 表示窗口起点已低于 MinRetainedSeq，必须走 Resync 而不是继续等。
    /// </summary>
    public class ActionRangeBatchMsg : INetSerializable
    {
        public long FromSeq;
        public long ToSeq;
        public long HeadSeq = -1;
        public long MinRetainedSeq;
        public bool NeedResync;
        public string Reason;
        public GameAction[] Actions = Array.Empty<GameAction>();

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(FromSeq);
            writer.Put(ToSeq);
            writer.Put(HeadSeq);
            writer.Put(MinRetainedSeq);
            writer.Put(NeedResync);
            writer.Put(Reason ?? string.Empty, 96);
            int n = Actions == null ? 0 : Actions.Length;
            writer.Put((ushort)n);
            for (int i = 0; i < n; i++)
                (Actions[i] ?? new GameAction()).Serialize(writer);
        }

        public void Deserialize(NetDataReader reader)
        {
            FromSeq = reader.GetLong();
            ToSeq = reader.GetLong();
            HeadSeq = reader.GetLong();
            MinRetainedSeq = reader.GetLong();
            NeedResync = reader.GetBool();
            Reason = reader.GetString(96);
            int n = reader.GetUShort();
            Actions = new GameAction[n];
            for (int i = 0; i < n; i++)
            {
                Actions[i] = new GameAction();
                Actions[i].Deserialize(reader);
            }
        }
    }

    /// <summary>房主的当前历史 head/minRetainedSeq 通知（事件触发，见 CoopRuntime.Pump 的 ActionBatch 之后）。</summary>
    public class HeadSeqSyncMsg : INetSerializable
    {
        public long HeadSeq = -1;
        public long MinRetainedSeq;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(HeadSeq);
            writer.Put(MinRetainedSeq);
        }

        public void Deserialize(NetDataReader reader)
        {
            HeadSeq = reader.GetLong();
            MinRetainedSeq = reader.GetLong();
        }
    }
    /// <summary><see cref="ResyncMsg"/> 的种类。</summary>
    public enum ResyncKind : byte
    {
        /// <summary>客机 → 房主：我这边历史确定对不上了，请发起整份重对齐。</summary>
        Request = 0,
        /// <summary>房主 → 全体：现在开始重对齐，各自把全部状态重推一遍。</summary>
        Begin = 1,

        /// <summary>客机 → 房主：我这一遍重推完了。房主靠它知道"到底对齐完了没有"。</summary>
        Done = 2
    }

    /// <summary>
    /// **整份重对齐口令**（<see cref="NetMsg.Resync"/>）。
    ///
    /// 触发点只有一个：某个客机收到"房主也没有这一格"的回答、被迫放弃序号空洞之后。
    /// 那一刻两端历史已经确定分叉，继续跑只会越差越远。
    ///
    /// 为什么不是"每 N 秒对一次"：那会把正常对局也拖进去重推，纯浪费。
    /// 这里是**事件驱动**：只有一个确定的事件（放弃空洞）会触发它。
    ///
    /// 为什么不是"发一份完整存档过去"：我们的每个状态模块本来就是覆盖式语义
    /// （发的是全量、不是增量），把它们各自重推一遍就等于一份完整存档，
    /// 不需要再造一套快照格式 —— 那样反而多出一份必须两边对齐的新契约。
    /// </summary>
    public class ResyncMsg : INetSerializable
    {
        /// <summary><see cref="ResyncKind"/> 的字节值。</summary>
        public byte Kind;

        /// <summary>为什么要重对齐（写进日志用，给排查的人看）。</summary>
        public string Reason;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Kind);
            writer.Put(Reason ?? string.Empty, 200);
        }

        public void Deserialize(NetDataReader reader)
        {
            Kind = reader.GetByte();
            Reason = reader.GetString(200);
        }
    }
}
