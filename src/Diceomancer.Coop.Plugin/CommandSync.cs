using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 动作作用的目标种类。
    ///
    /// 加它的目的很单纯：**让"目标还在不在"的判定统一成一条逻辑**，
    /// 而不是每种动作各写一套。目前只实现了 <see cref="Enemy"/>，
    /// 其余是给后续动作预留的 —— 它们共用同一个 <c>TargetStillExists</c>。
    /// </summary>
    internal enum TargetKind
    {
        /// <summary>不需要目标（纯数值改动、纯自身效果）。</summary>
        None = 0,
        /// <summary>敌人。出牌、指向敌人的效果。</summary>
        Enemy = 1,
        /// <summary>玩家自己 / 队友。</summary>
        Player = 2,
        /// <summary>一颗骰子（`RNumber`）。改骰子数值类效果。</summary>
        Dice = 3,
        /// <summary>一张牌（手牌 / 牌库里的）。</summary>
        Card = 4,
        /// <summary>一个遗物。</summary>
        Relic = 5,
    }

    /// <summary>
    /// 动作类型：**重放一条游戏自己的命令**。
    ///
    /// 与 <see cref="PlayCardAction"/> 的区别：
    /// · PlayCardAction 是我们自己发明的轻量动作，由 <see cref="IActionExecutor"/> 解释执行
    /// · CommandPlay 是"游戏本来要执行的那个命令"的**引用**，对端据此重建同样的命令对象
    ///
    /// 后者的好处是：不需要理解任何一张牌的效果，游戏自己会展开。
    /// 我们只负责让两端**在同一点、用同样的参数**构造出同一个命令。
    /// </summary>
    internal class CommandPlayAction
    {
        /// <summary>命令的短名，例如 "CommandCastCard"。Core 不解释它。</summary>
        public string CommandName;

        /// <summary>出牌那一刻的手牌索引（`CommandCastCard._cardIndexWhenCasted`）。</summary>
        public int HandIndex;

        /// <summary>卡牌稳定 ID。**不要用名字** —— 那是 STS2 踩过的雷，见 FEASIBILITY.md §7.5。</summary>
        public int CardId;

        /// <summary>
        /// 这条动作**作用在什么东西上**。
        ///
        /// 统一成"种类 + ID"之后，有效性判定就只有一条逻辑了：
        /// **目标还在吗？不在就退回。** 出牌、改骰子、用遗物全都走这一个判据。
        /// </summary>
        public TargetKind TargetKind = TargetKind.None;

        /// <summary>目标的稳定标识（拿不到时为 -1）。</summary>
        public int TargetId = -1;

        /// <summary>出牌那一刻手牌的张数。用于对端校验"两边手牌是否还一致"。</summary>
        public int HandCountWhenCasted = -1;

        // ── 支付信息 ───────────────────────────────────────────────
        //
        // `CommandCastCard.Execute()` 第一句就是 `if (!_cardPayment.PayThePayment()) { CastFailed(); }`
        // —— 付款不成功，这张牌等于白打。所以远端重建时**必须**造出等价的支付信息，
        //   不能传 null（构造函数里会无条件解引用 `CardPaymentType`，直接 NRE）。
        //
        // `PayThePayment()` 只认四个 payType：`Free` / `Mana` / `Wild` / `Life`，
        // 其余一律返回 true。其中只有 `Mana` 需要 `ManaCost`。

        /// <summary>支付方式：`Free` / `Mana` / `Wild` / `Life`。</summary>
        public string PayType;

        /// <summary>
        /// 要付的那几颗法力在 `ManaManager.GetManaArray()` 里的**下标**。
        ///
        /// 为什么传下标而不是对象：`PayThePayment()` 用
        /// `GetManaArray().Contains(mana)` 判断"这颗骰子还在不在"，
        /// 然后 `RemoveMana(mana)` 按**对象身份**扣掉。跨进程传对象没有意义，
        /// 只能传下标，让对端从**它自己的**法力池里取出对应的那颗。
        /// 对端取不到（越界/已被扣掉）时，游戏自己的 `ManaPayment()`
        /// 就会返回 false 让这张牌作废 —— 正好等价于"资源没了就退回"。
        /// </summary>
        public int[] ManaIndices;

        /// <summary>`Life` 支付时要扣的血量（`CardPayment.ExtraInt`）。</summary>
        public int ExtraInt;

        // ── 结果重放用的「这张牌长什么样」 ───────────────────────────
        //
        // 为什么要带这些：远端**没有这张牌**（它可能根本没抽到、也可能已经打掉了），
        // 所以远端不可能重建 `CommandCastCard` —— 那需要一个真实的卡牌实例。
        // 但远端**可以照着样子再演一遍**：只要知道卡面 SO 名、显示名、骰面数字，
        // 就能把同一张牌的演出画出来（见 CastSync.ApplyRemote 的「只重绘卡牌」档位）。
        //
        // 这就是本文件里 OrderedReplay 的由来：出牌动作**按顺序**执行时只重放结果，
        // 不重建命令；重建命令那条路（ResolveCard/BuildCastCard）留作回退。

        /// <summary>卡面 ScriptableObject 名（`CardSo.name`），远端据此 instantiate 卡面。</summary>
        public string CardSoName;

        /// <summary>卡牌显示名（仅用于日志/播报，不参与判定）。</summary>
        public string CardName;

        /// <summary>出牌那一刻卡面上的骰面数字（`RNumber` 组件里读出来的）。</summary>
        public int[] Numbers;

        /// <summary>
        /// 远端收到这条出牌动作时，是**重放结果**（true，默认）还是**重建命令**（false）。
        ///
        /// 默认重放：顺序通道只负责「什么时候演」，不负责「把牌再造出来」。
        /// 置 false 走老路（ResolveCard + BuildCastCard），只有在重放档位出问题时
        /// 才需要它 —— 老路对远端没牌的情况本来就只能丢弃，留着是为了对照排查。
        /// </summary>
        public bool OrderedReplay = true;

        /// <summary>
        /// 这张牌**不作用于任何共享对象**（只改自己的手牌/骰子/费用之类）。
        ///
        /// TODO(私有牌分类)：目前恒为 false —— 没能低成本地判出来。
        /// 查过 `build/il/allmembers.txt`：`CardSo` 上没有「目标类型/作用域」这种字段，
        /// 一张牌到底影不影响共享状态，是写在它自己的效果实现里的，静态判不出来。
        /// 所以这条通道暂时对**所有**牌生效：私有牌会多播一次演出，
        /// 但演出只动本地显示、不改战斗状态，不会造成状态分叉。
        /// 等有了可靠判据再把它置 true（AddCommandPrefix 里已按此字段放行）。
        /// </summary>
        public bool Private;

        /// <summary>
        /// **M3 请求号**：客户端把这条出牌"拦在入队"时给它编的号（`RequestCast`）。
        /// 0 = 不是请求（房主自己打的牌，或老行为）。
        /// 这条动作带着它广播给房主；房主定了序之后，同一条动作会带着序号回到客户端 ——
        /// 客户端凭这个号认出"这是我的哪一次请求"，然后把拦下的那条命令真正入队。
        /// </summary>
        public int ReqId;

        // ── 从游戏命令对象里提取信息（全反射，不直接引用游戏类型）──

        /// <summary>这个对象是不是 `Command.CommandCastCard`。</summary>
        internal static bool IsCastCard(object command)
        {
            var t = StaticReferences.CommandCastCardType;
            return t != null && command != null && t.IsInstanceOfType(command);
        }

        /// <summary>
        /// 从 `CommandCastCard` 实例里取出手牌索引、卡牌稳定 ID、目标、当时手牌数。
        /// 取不到的字段留默认值，并在日志里说清楚 —— 不猜。
        /// </summary>
        internal static CommandPlayAction Extract(object command)
        {
            var action = new CommandPlayAction();
            var t = command.GetType();

            // 手牌索引（私有字段 _cardIndexWhenCasted）
            action.HandIndex = ReadIntField(t, command, "_cardIndexWhenCasted", "cardIndexWhenCasted");
            if (action.HandIndex < 0) action.HandIndex = 0;

            // 卡牌本体（私有字段 _card）
            var card = ReadField(t, command, "_card", "card");
            if (card != null)
            {
                action.CardId = CardIdOf(card);

                // 目标角色（卡牌上持有）
                try
                {
                    var getTarget = card.GetType().GetMethod("GetCardTargetCharacter",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var target = getTarget?.Invoke(card, null);
                    if (target != null)
                    {
                        action.TargetKind = TargetKind.Enemy;
                        action.TargetId = StableIdOf(target);
                    }
                    // 没有目标 → TargetKind 保持 None，"目标还在不在"的判定直接放行
                }
                catch { }
            }
            else
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] CommandCastCard 里没找到 _card 字段，卡牌 ID 取不到");
            }

            // 当时的手牌数
            action.HandCountWhenCasted = HandCount();

            // 结果重放需要的卡面信息：远端没有这张牌，只能靠这三个字段把「样子」传过去。
            // 取不到就留 null —— CastSync.ApplyRemote 会判定「没卡面名就别演」，不会抛。
            if (card != null)
            {
                action.CardSoName = CastSync.SoName(card);
                action.CardName = CastSync.CardName(card);
                action.Numbers = CastSync.ReadNumbers(card);
            }

            // 支付信息
            ExtractPayment(command, t, action);

            return action;
        }

        /// <summary>
        /// 从 `CommandCastCard._cardPayment` 里取出支付方式、法力下标、额外血量。
        /// 取不到的字段留默认值 —— 默认的 null/空会让远端的支付退化成 `Free`，
        /// 也就是"白送一次"，宁可这样也不要崩。
        /// </summary>
        private static void ExtractPayment(object command, Type t, CommandPlayAction action)
        {
            var pay = ReadField(t, command, "_cardPayment", "cardPayment");
            if (pay == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 出牌命令里没有 _cardPayment，这条动作按免费处理");
                return;
            }

            var pt = pay.GetType();

            // 支付方式
            var typeField = pt.GetField("CardPaymentType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (typeField != null)
                action.PayType = typeField.GetValue(pay) as string;

            // 额外血量（Life 支付用）
            var extraField = pt.GetField("ExtraInt", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (extraField != null && extraField.FieldType == typeof(int))
                action.ExtraInt = (int)extraField.GetValue(pay);

            // 法力：对象 → 法力池下标
            var costField = pt.GetField("ManaCost", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var costs = costField?.GetValue(pay) as Array;
            if (costs != null && costs.Length > 0)
            {
                var pool = ManaArray();
                if (pool != null)
                {
                    var idx = new int[costs.Length];
                    for (int i = 0; i < costs.Length; i++)
                    {
                        idx[i] = Array.IndexOf(pool, costs.GetValue(i));
                        if (idx[i] < 0)
                        {
                            // 取不到下标时留 -1，远端会因此取不到法力 →
                            // 游戏自己的 ManaPayment() 判定失败 → 这张牌作废。
                            DiceCoopPlugin.Log?.LogWarning(
                                "[Coop] 有法力不在法力池里，远端这张牌可能会作废");
                        }
                    }
                    action.ManaIndices = idx;
                }
            }
        }

        /// <summary>当前法力池（`ManaManager.Instance.GetManaArray()`）。拿不到返回 null。</summary>
        internal static object[] ManaArray()
        {
            var t = PlatformTypes.Find("Combat.ManaManager");
            if (t == null) return null;
            try
            {
                object inst = null;
                var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (p != null) inst = p.GetValue(null);
                else
                {
                    var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (f != null) inst = f.GetValue(null);
                }
                if (inst == null) return null;

                var m = t.GetMethod("GetManaArray", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null) return null;

                var arr = m.Invoke(inst, null) as Array;
                if (arr == null) return null;

                var result = new object[arr.Length];
                for (int i = 0; i < arr.Length; i++) result[i] = arr.GetValue(i);
                return result;
            }
            catch { return null; }
        }

        /// <summary>
        /// 卡牌的稳定 ID。优先用 `CardBase.GetCardCoreInfo()` 返回的 `CardCoreInfo`，
        /// 从中找名字带 Id / Index / Key 的整数字段。
        /// **绝不使用卡牌名字或本地化文本**。
        /// </summary>
        internal static int CardIdOf(object card)
        {
            if (card == null) return -1;
            try
            {
                var m = StaticReferences.CardBaseGetCardCoreInfo
                     ?? card.GetType().GetMethod("GetCardCoreInfo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var info = m?.Invoke(card, null);
                if (info != null)
                {
                    var it = info.GetType();
                    foreach (var f in it.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (f.FieldType != typeof(int)) continue;
                        if (!LooksLikeId(f.Name)) continue;
                        return (int)f.GetValue(info);
                    }
                    foreach (var p in it.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (p.PropertyType != typeof(int)) continue;
                        if (!LooksLikeId(p.Name)) continue;
                        return (int)p.GetValue(info);
                    }
                }
            }
            catch { }
            return -1;
        }

        private static bool LooksLikeId(string name)
            => name.IndexOf("Id", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Index", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Key", StringComparison.OrdinalIgnoreCase) >= 0;

        private static int HandCount()
        {
            try
            {
                var m = StaticReferences.CardManagerGetAllPlayerCards;
                var mgr = CoopBridgeInternal.CardManagerInstance();
                if (m == null || mgr == null) return -1;
                var arr = m.Invoke(mgr, null) as Array;
                return arr?.Length ?? -1;
            }
            catch { return -1; }
        }

        /// <summary>
        /// 目标的**跨机稳定**标识。
        ///
        /// 用游戏自己的 `CharacterEnemy.GetEnemyBattleUniqueID()` ——
        /// 它的分配器内部是一个递增计数器（`EnemyManager._battleEnemyUniqueIndexCount`），
        /// 两端按同样顺序生成敌人，所以同一只怪在两边拿到同一个 ID。
        ///
        /// **不要用 `GetInstanceID()`**：那是 Unity 的进程内实例号，
        /// 跨机毫无关系，拿它去对端查会查到**另一个不相干的对象**，比查不到还危险。
        /// </summary>
        internal static int StableIdOf(object character)
        {
            if (character == null) return -1;
            try
            {
                if (StaticReferences.EnemyGetBattleUniqueId != null
                    && StaticReferences.EnemyGetBattleUniqueId.DeclaringType != null
                    && StaticReferences.EnemyGetBattleUniqueId.DeclaringType.IsInstanceOfType(character))
                {
                    return (int)StaticReferences.EnemyGetBattleUniqueId.Invoke(character, null);
                }
            }
            catch { }
            return -1;
        }

        private static object ReadField(Type t, object obj, params string[] names)
        {
            foreach (var n in names)
            {
                var f = t.GetField(n, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) { try { return f.GetValue(obj); } catch { } }
            }
            return null;
        }

        private static int ReadIntField(Type t, object obj, params string[] names)
        {
            foreach (var n in names)
            {
                var f = t.GetField(n, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null && f.FieldType == typeof(int)) { try { return (int)f.GetValue(obj); } catch { } }
            }
            return -1;
        }
    }

    /// <summary>给本文件用的小工具，避免和 GameAdapterBridge 里的重复。</summary>
    internal static class CoopBridgeInternal
    {
        internal static object CardManagerInstance()
        {
            var t = PlatformTypes.Find("Combat.CardManager");
            if (t == null) return null;
            var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (p != null) { try { return p.GetValue(null); } catch { } }
            var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (f != null) { try { return f.GetValue(null); } catch { } }
            return null;
        }
    }

    /// <summary>
    /// 出牌命令 → 联机动作的桥。
    ///
    /// ── 挂点（实测确认）──────────────────────────────────────
    /// 游戏在 `Combat.CardManager.TryToUseCard(card)` 之后会构造
    /// `Command.CommandCastCard(CardBase card, CardPayment cardPayment)`
    /// 并调用 `Command.PlayerCommandHandler.AddCommand(command, isCauseBusy)` 入队。
    ///
    /// **`AddCommand` 是所有玩家改动的唯一收敛点**（95 个命令都从这里过），
    /// 所以它是最可靠的挂点，也是本类的核心。
    ///
    /// ── 同步逻辑 ─────────────────────────────────────────────
    ///   1. 拦 `AddCommand`，识别出 `CommandCastCard`
    ///   2. 取出手牌索引 + 卡牌稳定 ID，作为一次"本地动作"广播出去
    ///   3. 主机本地立刻放行（它就是权威），客户端本地**拦住不入队** ——
    ///      等主机定序下发后，由 <see cref="CoopRuntime.OnAuthoritativeOrder"/> 在
    ///      正确的时序上重建命令
    ///   4. 对端重建 `CommandCastCard` 时加 <see cref="Replaying"/> 标记，
    ///      拦截器看到标记就放行，不会二次广播（否则会无限回环）
    ///
    /// ── 已知限制 ─────────────────────────────────────────────
    /// **目标选择**：`CommandCastCard` 持有 `CardBase`，目标角色在卡牌上
    /// （`CardBase.SetCardTargetCharacter` / `GetCardTargetCharacter`）。
    /// 当前实现会尽量把目标也带上；如果取不到，对端就按"没有目标"重建，
    /// 需要目标的牌可能表现不一致。这是已知的待完善点。
    /// </summary>
    internal static class CommandSync
    {
        /// <summary>true = 当前正在应用远端动作，拦截器要放行而不是二次广播。</summary>
        internal static bool ApplyingRemote;

        /// <summary>拦截器是否生效。</summary>
        internal static bool Enabled = true;

        /// <summary>
        /// 要不要把「我打出了哪张牌」**送进顺序通道**。<br/>
        /// 默认 **true** —— 出牌必须和别的动作一样排队，否则等于「进了队伍，排队的人在队伍之外」：
        /// 同时出牌时两边各演各的，谁先谁后全看网络抖动。
        /// 送进通道后，远端演出由「这条动作被按序执行」触发（结果重放，不重建卡牌）。
        ///
        /// 环境变量 `DICE_COOP_ORDERCAST=0`（或 `false`/`off`）可关回 false，用于回退排查。
        /// </summary>
        internal static bool BroadcastCast = ReadOrderCastEnabled();

        /// <summary>读 `DICE_COOP_ORDERCAST`：缺省/无法解析一律当作开启。</summary>
        private static bool ReadOrderCastEnabled()
        {
            try
            {
                var raw = Environment.GetEnvironmentVariable("DICE_COOP_ORDERCAST");
                if (string.IsNullOrEmpty(raw)) return true;
                raw = raw.Trim();
                if (raw == "0") return false;
                if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(raw, "off", StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(raw, "no", StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            }
            catch
            {
                return true;   // 读环境变量失败不该关掉顺序通道
            }
        }

        /// <summary>本端缓存的最近一次本地出牌（供上层诊断）。</summary>
        internal static CommandPlayAction LastLocal;

        internal static int BroadcastCount { get; private set; }
        internal static int RebuiltCount { get; private set; }

        /// <summary>重建命令时用的参数，供"执行前"精确复现。</summary>
        private static CommandPlayAction _pendingRebuild;

        // ── Harmony 拦截：AddCommand ──────────────────────────────

        /// <summary>
        /// 拦 `PlayerCommandHandler.AddCommand(ICommand command, bool isCauseBusy)`。
        ///
        /// 返回 false 阻止原方法执行（客户端本地不入队，等主机定序）。
        /// </summary>
        internal static bool AddCommandPrefix(object command)
        {
            Watchdog.Beat(Watchdog.AddCommand);
            if (!Enabled || ApplyingRemote || command == null) return true;

            // 这条入队如果是「正在重建远端的权威动作」产生的，先让顺序账本认下它 ——
            // 之后解队时才知道队首这条命令对应全局的哪一步。认不下也不影响放行。
            OrderBook.TryRegisterRebuilt(command);

            var rt = CoopHooks.Current;
            if (rt == null) return true;   // 单机：完全不管

            if (!CommandPlayAction.IsCastCard(command))
            {
                // ★ 换章（用户 m03175）：**点换图节点不再立刻换图**。
                //   这条命令一律拦下（两端都拦），只把「本机已就绪」记下来并可靠广播，
                //   玩家就在地图界面上等（用户 m03195：不要过渡页）。等房主确认
                //   「所有活着的、未掉线的人都报名了」，才由房主
                //   生成新图 → 广播带子 → 发令全员同时换。见 `ChapterMove`。
                //   历史备注：以前这里是"客户端拦、房主立刻换"，两端各换各的，图就此分叉。
                if (ChapterMove.Is(command)) return !ChapterMove.HandleLocal(rt, command);

                // 不是出牌 —— 交给通用命令镜像看看这条要不要同步。
                // 大白名单（结束回合/地图/篝火/章节推进…）在 SyncPolicy 里，名单外的一律不动。
                // 0.4.6.34：提交门控拒绝时必须阻止原 AddCommand 入队（否则本地执行但没同步）。
                if (!CommandMirror.OnCommandEnqueued(command)) return false;
                return true;
            }

            var action = CommandPlayAction.Extract(command);
            if (action == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 识别出出牌命令但提取字段失败，本动作不同步");
                return true;
            }
            action.CommandName = "CommandCastCard";
            LastLocal = action;

            // ★ M3（`SYNC2-PLAN.md` §2）：**客户端先把这条拦下来，不入队**，
            //   等房主给它定了序（它自己那条动作带着序号回来）才真正 `AddCommand`。
            //   房主不需要等 —— 它本来就是定序的人。
            //   见 `RequestCast.cs`。急停：`DICE_COOP_REQCAST=0`。
            bool deferred = RequestCast.Defer(rt, command, action);

            // **一律放行**：不管主机还是客户端，这张牌都在本地立刻生效。不拦、不等、不排队。
            //
            // 广播的是「这张牌打出去了」这件事（进顺序通道定序），**不是**把牌本身重建到对端：
            //   对端没有这张牌，重建 `CommandCastCard` 必然失败。所以对端只重放演出
            //   （结果重放档位，见 ApplyRemote），而这张牌对**共享对象**（敌人血量、敌人意图、
            //   自己的血量）造成的影响，仍由 EnemySync / PlayerStateSync 按「变化量」复制。
            //   这就是 STS2 的做法：出牌是自己的事，共享目标的结算结果才进网络。
            //
            // `Private == true` 的牌（只动自己的手牌/骰子/费用）不进通道 —— 目前没有可靠判据，
            // 恒为 false，见 CommandPlayAction.Private 的 TODO。
            if (BroadcastCast && !action.Private)
            {
                // 带上下文广播：账本先记下「这条命令 = 这个全局动作」，房主自己也走这条路，
                // 所以房主的执行顺序从第一条起就有记录。
                int gSrc, gOrd;
                bool submitted = rt.SubmitForeignAction(action, NowMs(),
                                       (s, o) => OrderBook.Register(command, s, o), out gSrc, out gOrd);
                if (!submitted)
                {
                    // 0.4.6.34：提交门控拒绝 → 不能入本地队列；已 Defer 的请求要撤销。
                    if (deferred) RequestCast.AbortRejected(action);
                    DiceCoopPlugin.Log?.LogWarning("[Coop] 出牌提交被门控拒绝："
                        + (rt.LastLocalRejectReason ?? "状态未就绪"));
                    try
                    {
                        Banner.ShowReject("操作未发出：" + (rt.LastLocalRejectReason ?? "连接/状态未就绪")
                                    + "，请稍后重试", 3.5f);
                    }
                    catch { }
                    return false;
                }
            }

            DiceCoopPlugin.Log?.LogInfo(
                $"[Coop] {(rt.IsHost ? "主机" : "客户端")}出牌：手牌#{action.HandIndex} 卡{action.CardId} " +
                $"（手牌数 {action.HandCountWhenCasted}）" +
                (deferred ? " —— 已拦下，不入队，等房主定序" : ""));

            return !deferred;   // false = 不入队（等房主确认）
        }

        // ── 远端动作重建 ──────────────────────────────────────────

        /// <summary>
        /// 在正确的时序上重建并执行一个远端出牌动作。
        /// 由 <see cref="GameAdapterBridge.ExecuteCommandPlay"/> 调用。
        /// </summary>
        internal static ExecuteOutcome ApplyRemote(object action)
            => ApplyRemote(action, -1, -1);

        /// <summary>同上，但知道这条动作的全局动作键（来自 <c>ExecutionContext</c>）。</summary>
        internal static ExecuteOutcome ApplyRemote(object action, in ExecutionContext ctx)
            => ApplyRemote(action, ctx.Source.Value, ctx.Ordinal);

        private static ExecuteOutcome ApplyRemote(object action, int gateSource, int gateOrdinal)
        {
            var play = action as CommandPlayAction;
            if (play == null) return ExecuteOutcome.Discarded;

            // ★ M3：这条如果是**我自己**刚才拦下的那次出牌，房主已经给它定了序 ⇒
            //   这时才真正入队结算（见 `RequestCast`）。必须放在下面所有分支之前：
            //   我们自己那条动作本来就会回到本机，不能当"远端重放"处理。
            if (play.ReqId > 0 && gateSource == DiceCoopPlugin.LocalPeerIndex)
            {
                if (RequestCast.Commit(play)) return ExecuteOutcome.Applied;
            }

            // 顺序账本：这条权威动作对应本机队列里那条命令吗？是就不再重建一份。
            // 客户端不再「先执行再对齐」—— 它的命令早就在自己队列里排着了，
            // 再重建一份就会变成同一步执行两次（两张牌、两次伤害）。
            if (OrderBook.HasPendingReplica(gateSource, gateOrdinal))
            {
                DiceCoopPlugin.Log?.LogInfo(
                    $"[Coop] 这条权威动作本机已经入队（卡{play.CardId} 手牌#{play.HandIndex}），不再重建");
                return ExecuteOutcome.Discarded;
            }

            // ★ WP11 换章。**不能走下面那条"只重放演出"的路** ——
            //   换章没有任何"演出"可重放，它的全部作用就是重建一条命令、
            //   让游戏自己去 `LoadMainScene`。目标章是绝对值，重放等于重载同一章。
            if (play.CommandName == ChapterMove.Name)
                return ChapterMove.ApplyRemote(play, gateSource, gateOrdinal);

            // ── 顺序通道的默认路径：**只重放结果，不重建命令** ──────────────
            //
            // 为什么不再重建：远端根本没有这张牌（可能没抽到、也可能已经打掉了），
            // `ResolveCard` 必然失败 —— 以前的结果就是「远端什么都不演」，出牌等于没排队。
            // 现在改成把这条出牌的**结果**告诉演出层：卡面 SO 名、骰面数字、目标，
            // 由 CastSync 照着画一遍。演出层只动显示，不动战斗状态，所以不需要那张牌。
            //
            // 序号用 ctx.Ordinal（主机给的全局序号）：同一张牌在两端用同一个键去重，
            // 不会因为「己方先演了一遍」又播一遍（那条即时播报已经在本机断开，见 CastSync.Broadcast）。
            if (play.OrderedReplay)
            {
                if (gateSource < 0 || gateOrdinal < 0)
                {
                    // 没有 ExecutionContext 就不知道「这是谁的第几步」。
                    // 冒充序号去演会把两端的去重键搅乱，宁可这一次不演（只丢演出，不丢状态）。
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop] 出牌动作没有序号（卡{play.CardId}），本次只记录不重放演出");
                    return ExecuteOutcome.Discarded;
                }

                var replay = new CastReplayAction
                {
                    Seat = gateSource,
                    Seq = gateOrdinal,
                    CardSoName = play.CardSoName,
                    CardName = play.CardName,
                    Numbers = play.Numbers,
                    TargetKind = (int)play.TargetKind,
                    TargetId = play.TargetId,
                };

                try
                {
                    var outcome = CastSync.ApplyRemote(replay);
                    var shown = play.CardName ?? play.CardSoName ?? "未命名";
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop] 按顺序重放同伴出牌：座位{gateSource} 第{gateOrdinal}步 " +
                        $"「{shown}」→ {outcome}");
                    return outcome;
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogError("[Coop] 重放出牌演出时抛异常（只影响演出）：" + ex);
                    return ExecuteOutcome.Failed;
                }
            }

            // ── 回退路径：重建命令（老路，只在 OrderedReplay == false 时走） ──
            // 远端有这张牌时它才可能成功；没有就只能丢弃。留着是为了对照排查重放档位。
            _pendingRebuild = play;
            ApplyingRemote = true;
            OrderBook.BeginReplay(gateSource, gateOrdinal);   // 下面构造出来的命令就是这条权威动作
            try
            {
                var card = ResolveCard(play);

                // ★ 目标死了 / 那张牌已经不在手牌了 → **整条丢弃，这是正常情况，不是分叉**。
                //   因为动作带全局序号，两端都会在同一位置丢弃它。
                if (card == null)
                {
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop] 同伴这张牌已经打不出来了（卡{play.CardId} 手牌#{play.HandIndex} 已不在手里），跳过");
                    return ExecuteOutcome.Discarded;
                }

                // ★★ 顺序很重要：**先判定，再构造** ★★
                //
                // `CommandCastCard` 的构造函数有副作用 —— 它会把卡牌移出手牌
                // （`ChangeCardPlace(card, 3, -1)`）并**自己入队**（内部调 `AddCommand`）。
                // 一旦构造出来，就没法"反悔"了。所以所有前置条件必须在构造之前查完。
                if (!TargetStillExists(play))
                {
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop] 轮到我这张牌时目标已经不存在了，退回：卡{play.CardId} 目标{play.TargetId}");
                    return ExecuteOutcome.Discarded;
                }

                // 这一个构造调用 = 支付信息 + 移出手牌 + 入队，三件事一起发生
                var cmd = BuildCastCard(card, play);
                if (cmd == null)
                {
                    // 支付付不出来 ⇒ 和"目标没了"是同一类结果：这张牌在这里打不出来，退回。
                    if (_lastPayFailed)
                    {
                        DiceCoopPlugin.Log?.LogInfo(
                            $"[Coop] 轮到我这张牌时已经付不出了（卡{play.CardId}，本机资源不够或状态已分叉），退回");
                        return ExecuteOutcome.Discarded;
                    }
                    DiceCoopPlugin.Log?.LogError("[Coop] 构造 CommandCastCard 失败（构造签名或支付信息有问题）");
                    return ExecuteOutcome.Failed;
                }

                RebuiltCount++;
                DiceCoopPlugin.Log?.LogInfo(
                    $"[Coop] 同伴出牌已入队：手牌#{play.HandIndex} 卡{play.CardId} 支付={play.PayType ?? "Free"}");
                return ExecuteOutcome.Applied;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogError("[Coop] 应用同伴出牌时抛异常，两端可能就此分叉：" + ex);
                return ExecuteOutcome.Failed;
            }
            finally
            {
                OrderBook.EndReplay();
                ApplyingRemote = false;
                _pendingRebuild = null;
            }
        }

        /// <summary>
        /// **目标实例是否还存在。** 执行前只查这一件事。
        ///
        /// ── 这套判据是给**所有带目标的动作**共用的 ──────────────────
        /// 不只是出牌：**定向改骰子、指向目标的遗物**等等，全都是同一个道理 ——
        /// 没有目标就没法执行，只能退回。所以判定只有这一条：
        /// **目标还在吗？不在就退回。**
        ///
        /// 为什么只看"还在不在"就够：怪死亡后实例会消失
        /// （`CharacterEnemy.EnemyDieStart()` → `CleanRemoveEnemy()`），
        /// 所以这一个判据同时覆盖了"被打死了"和"已经清出场"两种情况，
        /// 不需要再看血量、isDead 或别的状态。
        ///
        /// 注意**必须用 Unity 的 `== null`**：对"已销毁但引用还在"的对象，
        /// `(object)x == null` 会返回 false（引用非空），只有 Unity 重载过的
        /// `==` 才认得出它已经没了。
        /// </summary>
        private static bool TargetStillExists(CommandPlayAction play)
        {
            // 这条动作不需要目标 → 直接放行
            if (play.TargetKind == TargetKind.None) return true;
            if (play.TargetId < 0) return true;

            var target = ResolveTarget(play);

            // 解析不出目标：多半是目标标识跨机不通用（见 ResolveTarget 的注释），
            // 而不是它真没了 → 放行。
            if (target == null) return true;

            // Unity 的 == 会把"已销毁但引用还在"的对象判成 null
            try { return (UnityEngine.Object)target != null; }
            catch { return false; }
        }

        /// <summary>
        /// 把手牌索引解析成具体的 `CardBase`。
        ///
        /// 先按稳定 ID 过滤，再用索引在候选中消歧。**同名卡有两张时必须靠索引**，
        /// 否则会把牌打错位置。
        ///
        /// 返回 null 表示"这张牌现在不在手里了" —— 这是**正常情况**（同伴已经用过/弃掉），
        /// 不是错误。
        /// </summary>
        private static object ResolveCard(CommandPlayAction play)
        {
            var m = StaticReferences.CardManagerGetAllPlayerCards;
            if (m == null) { DiceCoopPlugin.Log?.LogWarning("[Coop] 没有 CardManager.GetAllPlayerCards"); return null; }

            object cardMgr = FindCardManager();
            if (cardMgr == null) { DiceCoopPlugin.Log?.LogWarning("[Coop] 拿不到 CardManager.Instance"); return null; }

            Array cards;
            try { cards = m.Invoke(cardMgr, null) as Array; }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop] GetAllPlayerCards 调用失败：" + ex.Message); return null; }
            if (cards == null || cards.Length == 0) return null;

            // 1) 先按稳定 ID 过滤
            var matching = new List<object>();
            foreach (var c in cards)
            {
                if (c == null) continue;
                if (play.CardId >= 0 && CommandPlayAction.CardIdOf(c) != play.CardId) continue;
                matching.Add(c);
            }
            if (matching.Count == 0) return null;

            // 2) ID 没取到（CardId < 0）时，"匹配数 == 手牌数"是必然的 →
            //    此时按索引取，等价于"按位置出牌"
            if (matching.Count == cards.Length)
            {
                int idx = play.HandIndex;
                return (idx >= 0 && idx < cards.Length) ? cards.GetValue(idx) : null;
            }

            if (matching.Count == 1) return matching[0];

            // 3) 多张同 ID：优先取索引处那张
            int hi = play.HandIndex;
            if (hi >= 0 && hi < cards.Length)
            {
                var atIndex = cards.GetValue(hi);
                if (atIndex != null && matching.Contains(atIndex)) return atIndex;
            }
            DiceCoopPlugin.Log?.LogWarning($"[Coop] 卡{play.CardId} 在手牌里有 {matching.Count} 张，" +
                                           "索引对不上，取第一张（可能打错牌）");
            return matching[0];
        }

        /// <summary>
        /// 按 `TargetId` 找回目标角色。
        ///
        /// 用的是游戏自己的 `GetEnemyBattleUniqueID()`（配 `EnemyManager.GetAllEnemy()` 遍历），
        /// **跨机稳定** —— 两端按同样顺序生成敌人，同一只怪拿到同一个 ID。
        ///
        /// 这也是为什么不能用 `GetInstanceID()`：那是 Unity 的进程内实例号，
        /// 拿它对端查会查到**另一个不相干的对象**，比查不到还危险。
        /// </summary>
        private static object ResolveTarget(CommandPlayAction play)
        {
            var method = StaticReferences.EnemyManagerGetAllEnemy;
            var mgr = StaticReferences.EnemyManager?.Invoke();
            if (method == null || mgr == null) return null;

            try
            {
                var list = method.Invoke(mgr, null) as System.Collections.IEnumerable;
                if (list == null) return null;

                foreach (var e in list)
                {
                    if (e == null) continue;
                    if (CommandPlayAction.StableIdOf(e) == play.TargetId) return e;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 遍历敌人列表失败：" + ex.Message);
            }
            return null;
        }

        private static object FindCardManager()
        {
            var t = PlatformTypes.Find("Combat.CardManager");
            if (t == null) return null;
            var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (p != null) { try { return p.GetValue(null); } catch { } }
            var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (f != null) { try { return f.GetValue(null); } catch { } }
            return null;
        }

        /// <summary>
        /// 用给定的 `CardBase` + 广播来的支付信息构造一个 `CommandCastCard`。
        ///
        /// ── 两个必须遵守的约束（都来自构造函数 IL）────────────────────
        /// 1. **`cardPayment` 不能是 null**：构造函数里会无条件读
        ///    `_cardPayment.CardPaymentType`，为 null 立刻 NullReferenceException。
        /// 2. **不要自己再调 `AddCommand`**：构造函数自己就会调
        ///    `PlayerCommandHandler.Instance.AddCommand(this, CastCardCauseBusy())`。
        ///    再调一次 = 同一条命令入队两遍 = 这张牌打两次。
        ///
        /// ── 支付怎么还原 ─────────────────────────────────────────
        /// `PayThePayment()` 里 `Mana` 分支用 `GetManaArray().Contains(mana)` 判定
        /// 这颗骰子还在不在，再用 `RemoveMana(mana)` 按对象身份扣掉。所以必须把下标
        /// 换成**本机法力池里的那颗**。换不到（越界/已经没了）就留空数组，让游戏
        /// 自己的 `ManaPayment()` 判失败 → 这张牌作废，等价于"资源没了就退回"。
        ///
        /// 其余三种支付（`Free` / `Wild` / `Life`）不需要 `ManaCost`：
        /// `Wild` 只用 `_card` 算卖血伤害，`Life` 只用 `ExtraInt` 扣血。
        /// </summary>
        private static object BuildCastCard(object card, CommandPlayAction play)
        {
            _lastPayFailed = false;

            var ctor = StaticReferences.CommandCastCardCtor;
            if (ctor == null) return null;

            // ★ 定向牌：目标准星存在卡牌自己身上（`_targetCharacter`），
            //   所以要在构造之前把它放上去，`CommandCastCard.Execute` 才打得到那只怪。
            if (play.TargetKind != TargetKind.None) ApplyTarget(card, play);

            // 游戏在 `TryToUseCard` 里也会先清一次"被反制"标记，保持一致
            try { StaticReferences.CardBaseResetCountered?.Invoke(card, null); } catch { }

            var payment = PaymentFor(card, play);
            if (payment == null) return null;

            var ps = ctor.GetParameters();
            var args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i].ParameterType.IsInstanceOfType(card)) args[i] = card;
                else if (ps[i].ParameterType.IsInstanceOfType(payment)) args[i] = payment;
                else args[i] = null;
            }

            try { return ctor.Invoke(args); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogError($"[Coop] CommandCastCard 构造失败：{ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 给定向牌放上目标。
        ///
        /// 目标解析失败时不写 —— 写了 null 反而会把"本来还指着的目标"清掉。
        /// </summary>
        private static void ApplyTarget(object card, CommandPlayAction play)
        {
            var m = StaticReferences.CardBaseSetTargetCharacter;
            if (m == null) return;

            var target = ResolveTarget(play);
            if (target == null) return;

            try { m.Invoke(card, new[] { target }); }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop] 设置目标失败：" + ex.Message); }
        }

        /// <summary>
        /// **支付信息的权威来源是游戏自己。**
        ///
        /// `CardBase.CheckCanBePlayed(bool)` 内部依次跑
        /// `CardExtraCanNotPlayCheck` → `SpecialPaymentCheckHighPriority` →
        /// `SpecialPaymentCheck` → `ManaManager.CheckHasManaForManaCost`，
        /// 返回的就是这张牌**在当前状态下**该用哪个支付。直接用它的好处：
        ///   · 不必广播法力下标、也不必在本机把下标映射回 Mana 对象（最容易错的一环）
        ///   · 特殊支付（免费、卖血、万能）全部自动正确
        ///   · `CanBePaid == false` 天然等价于"打不出来" → 正好就是退回
        ///
        /// 只有在这个方法解析不到时，才退回按广播里的支付信息手工拼装。
        /// </summary>
        private static object PaymentFor(object card, CommandPlayAction play)
        {
            var m = StaticReferences.CardBaseCheckCanBePlayed;
            if (m != null)
            {
                try
                {
                    var ps = m.GetParameters();
                    var args = new object[ps.Length];
                    for (int i = 0; i < ps.Length; i++)
                        args[i] = ps[i].ParameterType == typeof(bool) ? (object)false : null;   // showHelper = false，远端动作不该弹提示

                    var pay = m.Invoke(card, args);
                    if (pay != null)
                    {
                        var f = pay.GetType().GetField("CanBePaid",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        bool canPay = f == null || !(f.GetValue(pay) is bool b) || b;
                        if (canPay) return pay;

                        _lastPayFailed = true;
                        return null;
                    }
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop] CheckCanBePlayed 调用失败，改用手工拼装：" + ex.Message);
                }
            }

            return BuildPayment(card, play);
        }

        /// <summary>上一次 <see cref="BuildCastCard"/> 是不是因为"付不出"而失败。</summary>
        private static bool _lastPayFailed;

        /// <summary>
        /// 造一个能通过的 `CardPayment`。
        ///
        /// `payType` 直接沿用广播里那个（游戏只认 `Free`/`Mana`/`Wild`/`Life`，
        /// 其余值 `PayThePayment()` 一律返回 true，所以未知值也是安全的）。
        /// </summary>
        private static object BuildPayment(object card, CommandPlayAction play)
        {
            var ctor = StaticReferences.CardPaymentCtor;
            if (ctor == null) return null;

            string payType = string.IsNullOrEmpty(play.PayType) ? "Free" : play.PayType;

            // 只有 Mana 支付需要法力数组
            Array manaArray = null;
            if (payType == "Mana" && play.ManaIndices != null && play.ManaIndices.Length > 0)
            {
                var pool = CommandPlayAction.ManaArray();
                var manaType = ctor.GetParameters()[2].ParameterType.GetElementType();   // Mana[]
                if (pool != null && manaType != null)
                {
                    var list = new List<object>();
                    foreach (var i in play.ManaIndices)
                    {
                        // 越界 or 已被扣掉 → 直接不加，让游戏判定"法力变了"从而作废这张牌
                        if (i < 0 || i >= pool.Length || pool[i] == null) continue;
                        if (!manaType.IsInstanceOfType(pool[i])) continue;
                        list.Add(pool[i]);
                    }
                    if (list.Count != play.ManaIndices.Length)
                    {
                        DiceCoopPlugin.Log?.LogInfo(
                            $"[Coop] 法力池对不上了（要 {play.ManaIndices.Length} 颗，剩 {list.Count} 颗），这张牌会作废");
                    }
                    manaArray = Array.CreateInstance(manaType, list.Count);
                    for (int i = 0; i < list.Count; i++) manaArray.SetValue(list[i], i);
                }
            }

            var ps = ctor.GetParameters();
            var args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                var tt = ps[i].ParameterType;
                if (tt == typeof(bool)) args[i] = true;
                else if (tt == typeof(string)) args[i] = payType;
                else if (tt == typeof(int)) args[i] = play.ExtraInt;
                else if (tt.IsArray) args[i] = manaArray ?? Array.CreateInstance(tt.GetElementType() ?? typeof(object), 0);
                else if (tt.IsInstanceOfType(card)) args[i] = card;
                else args[i] = null;
            }

            try
            {
                var payment = ctor.Invoke(args);

                // ExtraInt 的字段名可能不叫 ExtraInt 之一对应，兜底直接写字段
                if (payType == "Life")
                {
                    var f = payment.GetType().GetField("ExtraInt",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null && f.FieldType == typeof(int)) f.SetValue(payment, play.ExtraInt);
                }
                return payment;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogError($"[Coop] CardPayment 构造失败（payType={payType}）：{ex.Message}");
                return null;
            }
        }

        internal static long NowMs() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

        // ── 装载 ──────────────────────────────────────────────────

        /// <summary>把 AddCommand 的拦截补丁装上。返回是否成功。</summary>
        internal static bool Install(Harmony harmony)
        {
            if (StaticReferences.AddCommand == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 没有 AddCommand，出牌同步不可用");
                return false;
            }

            var prefix = typeof(CommandSync).GetMethod(nameof(AddCommandPrefix),
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            try
            {
                harmony.Patch(StaticReferences.AddCommand, prefix: new HarmonyMethod(prefix));
                DiceCoopPlugin.Log?.LogInfo($"[Coop] ✔ AddCommand ← CommandSync.AddCommandPrefix（出牌同步已启用）");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 装 AddCommand 补丁失败：" + ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// **换章（`Command.CommandMoveToNewChapter`）接入定序通道**
    /// —— `docs\SYNC2-PLAN.md` §2.4 数出来的"真正必须定序的 3 个"里最后一个。
    ///
    /// ── 为什么换章必须和别的动作一起排队 ──────────────────────────────
    /// `CommandMoveToNewChapter.Execute` 只有一句实质：
    /// `CampaignManager.MoveToNewChapter(章)` → `SaveLoadManager.SaveGame()`
    /// → `LevelLoader.LoadMainScene(章)`。新场景起来之后会**重跑一遍整张图的生成**
    /// （`MapRng` 挂在 `ChapterMapGeneratorBase.GenerateMap` 上：
    /// `Random.InitState(战役种子 + 章节偏移)`）。也就是说"换到哪一章"和"在命令流
    /// 的哪一步换"都是随机数流的一部分：
    ///   · 一端已经在新章、另一端还在旧章 ⇒ 两端算出来的章节种子本身就不一样 ⇒ 两张图完全不同；
    ///   · 换章和别的入队命令（出牌 / 走路 / 休息）相对先后不同 ⇒ 生成窗口里的随机抽取错位；
    ///   · `NodeDoneSync` / `MapSync` 拿**节点下标**当键 ⇒ 章节不同，同一下标不是同一个节点。
    /// 所以换章必须是命令流上的**一个点**，两端在同一点换 —— 和出牌是同一个道理。
    ///
    /// ── 通道（不新增任何报文）────────────────────────────────────────
    /// 复用 `CommandPlayAction`（`ActionKind.CommandPlay`；`GameAdapterBridge` 里本来就有
    /// `case CommandPlayAction → CommandSync.ApplyRemote` 这条分流）+ 现有的
    /// `RequestCast` 请求-确认 + 房主的 `ActionOrder` 权威序号。
    /// `CommandName` 用 <see cref="Name"/> 认身份，目标章放在 `ExtraInt`
    /// （`ChapterMapName` 的枚举整数值）。**目标章是绝对值，不是"下一章"** ——
    /// 这是"重复投递幂等"的基础：换到第 3 章这条动作执行第二次就是重载第 3 章。
    ///
    /// ── 谁执行 ─────────────────────────────────────────────────────
    /// 和出牌**完全一致**（照抄范式，不自创）：发起方请求 → 房主定序 → 两端按序各执行一次。
    /// 客户端那条命令先拦在入队之外（`RequestCast.Defer`，本机不先结算）；
    /// 房主自己那条立刻执行并广播权威序号。
    /// </summary>
    internal static class ChapterMove
    {
        /// <summary>`CommandName` 上的身份标记。Core 不认识它，只是原样带回来。</summary>
        internal const string Name = "CommandMoveToNewChapter";

        /// <summary>命令对象里那个 `_chapterMapName` 字段。</summary>
        private static FieldInfo _targetField;

        private static bool _noFieldWarned;

        /// <summary>
        /// 本机**已经排定**要去、但可能还没落地的目标章（-1 = 没有）。
        ///
        /// 只解决一件事：命令入队到真正执行之间隔着若干帧，这期间 `MapManager.currentChapter`
        /// 还是旧的，光比章节值会把"同一条换章"判成两条不同的动作。
        /// 不是时间判据：只看"有没有排上"，且 `currentChapter` 一旦追上就清掉。
        /// </summary>
        private static int _pendingTarget = -1;

        private static Type CommandType
        {
            get { return StaticReferences.CommandMoveToNewChapterType; }
        }

        /// <summary>这个对象是不是换章命令。</summary>
        internal static bool Is(object command)
        {
            var t = CommandType;
            return t != null && command != null && t.IsInstanceOfType(command);
        }

        private static FieldInfo TargetField()
        {
            if (_targetField != null) return _targetField;
            var t = CommandType;
            if (t == null) return null;
            _targetField = t.GetField("_chapterMapName",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return _targetField;
        }

        /// <summary>这条命令要去哪一章（枚举整数值）。取不到返回 -1 —— 不猜。</summary>
        internal static int TargetOf(object command)
        {
            try
            {
                if (command == null) return -1;
                if (!Is(command)) return -1;
                var f = TargetField();
                if (f == null)
                {
                    if (!_noFieldWarned)
                    {
                        _noFieldWarned = true;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][换章] 找不到 CommandMoveToNewChapter._chapterMapName，换章同步不可用");
                    }
                    return -1;
                }
                var v = f.GetValue(command);
                return v == null ? -1 : Convert.ToInt32(v);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][换章] 读目标章失败：" + e.Message);
                return -1;
            }
        }

        /// <summary>
        /// 本机当前章（`MapManager.currentChapter` 的枚举整数值）。取不到返回 -1。
        /// 读法和 `MapSync.CurrentChapter()` 一致，只是这里要整数不要名字。
        /// </summary>
        internal static int CurrentChapter()
        {
            try
            {
                int ch = ChapterFromWorld();
                if (ch >= 0) return ch;

                var mm = StaticReferences.MapManager?.Invoke();
                if (mm == null) return -1;
                var f = mm.GetType().GetField("currentChapter",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var v = f != null ? f.GetValue(mm) : null;
                return v == null ? -1 : Convert.ToInt32(v);
            }
            catch { return -1; }
        }

        /// <summary>
        /// 本机**真的执行过**哪一章的换章（只在 `ExecuteNow` 里写）。
        ///
        /// ★ 不能拿 `MapManager.currentChapter` 当"已经换过"：用户 m02907 实测，
        /// 客机点换图节点时**原生自己就把 currentChapter 推到了目标章**，
        /// 于是房主的权威换章命令一到就被判成"重复"丢掉，客机手里那张新图永远装不上
        /// （日志原文：`第 N 章这边已经换过/已经排上了，这条重复的换章丢弃`）。
        /// </summary>
        private static int _executedChapter = -1;

        /// <summary>
        /// 从 `World.WorldManager` 读当前章号。
        ///
        /// ★ 2026-10-24 反编译实证：`World.MapManager` 的成员只有
        ///   `Instance / mapView / corruptionManager / mapObject / minimapManager /
        ///    <CurrentMapPath>k__BackingField` + `MapInitialize / EnterFirstNode /
        ///    GetCurrentMapNode / GetNeighbourMapNodesForMapNode / PathLength` ——
        ///   **没有 `currentChapter` 这个字段**。老写法 `GetField("currentChapter")` 恒为 null，
        ///   `CurrentChapter()` 恒返回 -1，于是换章闸门里 `if (cur < 0) return false;` 每次都放行
        ///   （用户 m03199：`换章换地图没拦住，进森林的过场还是播放了`）。
        /// 真正的章在 `World.WorldManager.loadedChapter`（`ChapterMapGeneratorBase.chapterMapName`，
        /// 枚举 `ChapterMapName`：Prologue0 / TheWorldBetween1 / ChapterPlain2 / ChapterForest3 / …）。
        /// </summary>
        private static int ChapterFromWorld()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return -1;
                var wmT = asm.GetType("World.WorldManager", false);
                if (wmT == null) return -1;

                object wm = null;
                var fInst = wmT.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (fInst != null) wm = fInst.GetValue(null);
                if (wm == null)
                {
                    var all = UnityEngine.Resources.FindObjectsOfTypeAll(wmT);
                    if (all != null && all.Length > 0) wm = all[0];
                }
                if (wm == null) return -1;

                foreach (var name in new string[] { "loadedChapter", "currentGeneratedChapterMap" })
                {
                    var f = wmT.GetField(name,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f == null) continue;
                    var gen = f.GetValue(wm);
                    if (gen == null) continue;
                    var fn = gen.GetType().GetField("chapterMapName",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (fn == null) continue;
                    var v = fn.GetValue(gen);
                    if (v != null) return Convert.ToInt32(v);
                }
            }
            catch { }
            return -1;
        }

        /// <summary>
        /// 目标章**已经处理过了**：本机执行过这次换章，或者已经排定要去（压着等带子）。
        /// 读不到（-1）时一律判"不是重复" —— 宁可多换一次，也不误吞一条真动作。
        /// </summary>
        private static bool AlreadyThere(int target)
        {
            if (target < 0) return false;
            // ★ 2026-10-24 实测：**不能**把 _pendingTarget 算进来 —— Arm()（报名）里就写了它，
            //   于是自己刚报名的那条权威换章命令一到就被判成"重复"丢掉。房主端日志原文：
            //   `按序执行同伴的换章 → 第 3 章（座位-1 第-1步）` 紧跟
            //   `第 3 章这边已经换过/已经排上了，这条重复的换章丢弃` —— 结果两端谁也没真换。
            return target == _executedChapter || target == _parkedTarget;
        }

        // ── 报名与就绪集合（用户 m03175） ──────────────────────────
        //
        // 规则（用户拍板，不许再改口径）：
        //   · 同一张图上各走各的；**换图节点必须"全员报名"，人齐了才换**；
        //   · 点节点只标记"我这个玩家已就绪"+ 可靠广播，**不换图、也不弹任何页面**；
        //   · 倒下的人点不了按钮 → 直接算已就绪（换图时按老规矩统一救起）；
        //   · 掉线的人按事件放行（`PeerHealth.Gone`），**绝不用秒数**当判据；
        //   · 房主收到"全员就绪"才：生成新图 → 广播带子 → 发令全员同时换；
        //   · 客机永远照房主的带子念，**绝不自己生成地图**（重建地图=把这一局废了）。

        /// <summary>本机想去的章（-1 = 没报名）。</summary>
        private static int _targetChapter = -1;

        /// <summary>本机是否已经报过名。</summary>
        private static bool _selfReady;

        /// <summary>房主侧：谁报了名、想去哪一章（座位号 → 目标章）。</summary>
        private static readonly Dictionary<int, int> _ready = new Dictionary<int, int>();

        /// <summary>房主侧：本次换图的目标章（-1 = 还没人点过）。</summary>
        private static int _hostPending = -1;

        /// <summary>
        /// 本局是否已经用掉"第一次从交界地进图"的那一次放行。
        /// 一局只有一次（换运行时清掉），之后所有换图都必须走报名闸门。
        /// </summary>
        private static bool _firstDepartUsed;

        /// <summary>房主侧：已经执行了换图、正等这次生成结束好发令（发完就清）。</summary>
        private static bool _hostLaunchArmed;

        /// <summary>房主侧：这次发令的目标章（和 `_hostLaunchArmed` 配套，落地后 `_pendingTarget` 会先被清掉）。</summary>
        private static int _hostLaunchTarget = -1;

        /// <summary>已经绑过报文的运行时（换会话/第二局要重新绑并清状态）。</summary>
        private static CoopRuntime _bound;

        /// <summary>压着的那条换章（**只有一个槽位**：旧版"按章节缓存多条带子"已删除）。</summary>
        private static CommandPlayAction _parkedPlay;
        private static int _parkedTarget = -1;
        private static int _parkedSource;
        private static int _parkedOrdinal;
        private static int _parkedSeq;

        /// <summary>
        /// 游戏自己发起的一条换章（`AddCommandPrefix` 的非出牌分支里分流过来）。
        ///
        /// **不再提交换章动作**：只记下"我要去哪一章"、可靠广播"我已就绪"，
        /// 然后返回 true 把这条命令拦在入队之外 —— 真正的换图由房主在"全员就绪"之后发令。
        /// 为什么必须拦下而不是先换：换章会整场重建场景，一个人先换就是把人从战斗里拽出来
        /// （m02425 那张 `CheckWinOrLose()` 空引用），而且两端会各长一张不一样的图。
        /// </summary>
        internal static bool HandleLocal(CoopRuntime rt, object command)
        {
            if (rt == null || !Is(command)) return false;

            // ★ 2026-10-24（用户 m04098「主机自己都进不去，肯定是哪里被拦住了」）：
            //   从"交界地"出发、第一次进地图，游戏内部走的也是一条 CommandMoveToNewChapter。
            //   它不属于"打到换图节点"，所以绝不能进报名闸门 —— 一进就死锁：
            //   房主被拦下 → 不加载 → 不生成 → 没有带子；客机在等「一起进图」→ 没人报名。
            //   判据：**目标就是第一张地图（第 2 章及以前）**。
            //   ★ 2026-10-24 二次修正（用户 m04127「客机点进换图的节点，结果没有报名等待，
            //   而是直接加载进入新地图了」）：上一版判据用的是"房主还没发过带子"，
            //   而那个旗子只在房主端置位 —— 客机端永远是 false，于是客机把闸门整个绕过、
            //   自己就把图换了。改成看目标章：交界地(1)→第 2 章是"开局进图"，两端都放行；
            //   第 3 章及以后才是真正的"打到换图节点"，必须报名。
            int target = TargetOf(command);

            // ★ 2026-10-24 三次修正（用户 m04127/m04129）：
            //   不能用"目标章号"当判据 —— 第 2 章对一局来说是第一张地图，
            //   但对"已经在地图上的玩家"点换图节点也可能是同一个章号，那样就会直接放行、
            //   各换各的（实测正是房主没生成新图、客机自己跳进新图）。
            //   真正要区分的只有一件事：**这一局有没有从交界地进过一次图**。一局只放行一次。
            //   ★ 2026-10-24 四次修正（用户 m04221：房主点出发自己进不去、客机卡在交界地）：
            //   上一版用"本局第一张图生成完就关闭"当判据 —— 错的。实测交界地自己也会跑一次
            //   地图生成（日志里离开交界地那次是「第 2 次生成」），所以进交界地时口子就被关掉了，
            //   真正的出发反而被拦。判据只能是**目标章**：交界地(1) → 第 2 章 是"开局进第一张图"，
            //   而第 2 章就是第一张地图本身，站在它上面再换只可能去第 3 章 —— 所以 target<=2
            //   只会出现在开局那一次，之后一切换图都进闸门。
            if (target <= 2)
            {
                _firstDepartUsed = true;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][换章] 本局第一次从交界地进图（第 " + target + " 章，一局只放行这一条）→ 不走报名闸门");
                return false;
            }
            if (target < 0)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][换章] 读不到目标章 —— 这条换章拦下不换（宁可不动，也不能各换各的）");
                return true;
            }

            if (AlreadyThere(target))
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][换章] 第 " + target + " 章本机已经换过/已经排上了，忽略这次点击");
                return true;
            }

            Arm(rt, target);

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][换章] " + (rt.IsHost ? "房主" : "客机") + "点了换图节点 → 第 " + target +
                " 章：**不换图**，只报名（等全员到齐）");
            return true;
        }

        /// <summary>
        /// 换图节点的**点击**要不要拦下来（返回 true = 不放行原版 SelectNode）。
        ///
        /// ★ 2026-10-24（用户 m03066：`我要求的是来到森林的动画都不要出发，
        ///   在换章节点生效之前，把玩家拦下` / m03074：`房主进去，自己就走了，留客机在那个界面`）：
        ///   以前闸门在 `CommandSync.AddCommandPrefix`（换章命令入队那一刻），但走到那一步时
        ///   游戏已经 `MapDisengage` 退出地图、把进新场景的过场播完了 —— 于是房主一个人走了。
        ///   现在闸门前移到点击本身：只报名（`Arm`），谁都别动、别播过场。
        ///
        /// 放行的三种情况：单人/没会话；读不到当前章；目标是第 2 章及以前（交界地出发进第一张图）；
        /// 这一章本机已经执行过或已经排上了（那就交给原版，由 AddCommand 那层兜底）。
        /// </summary>
        internal static bool ShouldBlockClick()
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null) return false;
                if (rt.RosterCount < 2) return false;

                int cur = CurrentChapter();
                if (cur < 0)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][换章] 读不到当前章 → 这次不拦（放行原版换章）");
                    return false;
                }

                int target = cur + 1;
                if (target <= 2) return false;             // 交界地 → 第一张图：照旧放行
                if (AlreadyThere(target))
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][换章] 第 " + target + " 章本机已经处理过 → 不拦");
                    return false;
                }

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][换章] 当前第 " + cur + " 章 → 报名第 " + target + " 章，原地拦下");
                Arm(rt, target);
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][换章] 判断这次点击要不要拦时出错（放行）：" + ex.Message);
                return false;
            }
        }

        /// <summary>记下"本机已就绪"并可靠广播（房主自己那条只记本地）。</summary>
        private static void Arm(CoopRuntime rt, int target)
        {
            EnsureBound(rt);

            if (_selfReady && _targetChapter == target) return;   // 连点两下同一个节点：不重复发

            _selfReady = true;
            _targetChapter = target;
            _pendingTarget = target;

            int me = DiceCoopPlugin.LocalPeerIndex;

            if (rt.IsHost)
            {
                _ready[me] = target;
                if (_hostPending < 0) _hostPending = target;
                return;
            }

            var msg = new ChapterReadyMsg { Peer = me, Chapter = target };
            rt.Session.SendGuaranteed(NetMsg.ChapterReady, msg, PeerId.Host, ok =>
            {
                if (ok) DiceCoopPlugin.Log?.LogInfo("[Coop][换章] 报名已送达房主（第 " + target + " 章）");
                else DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][换章] 报名没送达房主 —— 房主那边等不到人齐，会一直等（不会自己换图）");
            });
        }

        /// <summary>
        /// 绑定"报名"报文（每个运行时只绑一次；换会话/重开一局重新绑并清空旧状态）。
        /// 绑在 `Tick`/`HandleLocal` 里而不是插件启动时：那两处是唯一必然经过的入口，
        /// 省掉在 `DiceCoopPlugin` 两个建运行时的分支里各加一次注册（容易漏一处）。
        /// </summary>
        private static void EnsureBound(CoopRuntime rt)
        {
            if (rt == null || ReferenceEquals(_bound, rt)) return;

            _bound = rt;
            _ready.Clear();
            _hostPending = -1;
            _firstDepartUsed = false;
            _hostLaunchArmed = false;
            _hostLaunchTarget = -1;
            _selfReady = false;
            _targetChapter = -1;
            _pendingTarget = -1;
            _executedChapter = -1;
            _parkedPlay = null;
            _parkedTarget = -1;

            try { rt.Session.Register<ChapterReadyMsg>(NetMsg.ChapterReady, OnChapterReady); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][换章] 注册报名报文失败：" + ex.Message);
            }
        }

        /// <summary>房主：收下某个人的报名（重发也会走到这里，幂等）。</summary>
        private static void OnChapterReady(PeerId from, ChapterReadyMsg msg)
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || msg == null) return;

                // 只有房主维护就绪集合；客机收到别人的报名不该有任何动作。
                if (!rt.IsHost) return;

                int peer = msg.Peer > 0 ? msg.Peer : from.Value;
                if (peer == DiceCoopPlugin.LocalPeerIndex) return;           // 房主自己那条走本地

                int old;
                if (_ready.TryGetValue(peer, out old) && old == msg.Chapter) return;   // 重发

                _ready[peer] = msg.Chapter;
                if (_hostPending < 0) _hostPending = msg.Chapter;

                DiceCoopPlugin.Log?.LogInfo("[Coop][换章] 收到报名：" + msg);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][换章] 处理报名出错：" + ex.Message);
            }
        }

        /// <summary>
        /// 每帧：落地清账 / 房主判人齐 / 客机放行压着的换章。
        /// </summary>
        internal static void Tick()
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return;

            EnsureBound(rt);

            // 目标章真的到了 → 这次换图收尾，就绪集合清空（下一张图重新报名）。
            // 注意**不能**清 `_hostLaunchArmed`：房主要等这次生成结束才发令。
            if (_targetChapter >= 0 && CurrentChapter() == _targetChapter)
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][换章] 第 " + _targetChapter + " 章已落地 → 清空报名状态（下一张图重新报名）");
                _pendingTarget = -1;
                _selfReady = false;
                _targetChapter = -1;
                _ready.Clear();
                _hostPending = -1;
                LoadingGate.Hide();
            }

            if (rt.IsHost) HostTick(rt);
            else ReleaseTick(rt);
        }

        /// <summary>
        /// 房主：判"所有活着的、未掉线的人都报名了没有"，齐了才生成新图。
        ///
        /// 判据全是**状态/事件**，没有一条是秒数：
        ///   · 掉线的人（`PeerHealth.Gone`）：不阻塞、不等；
        ///   · 倒下的人（`PlayerStateSync` 的 `Down` / `Presence.DownOf`）：他点不了按钮，直接算已就绪；
        ///   · 其余人：必须真的报过名。
        /// 一直不齐就一直等（用户同意），"在等"这件事只记日志 —— 玩家就在地图界面上等，不弹页面。
        /// </summary>
        private static void HostTick(CoopRuntime rt)
        {
            if (_hostLaunchArmed) return;      // 已经发起了，等生成结束发令
            if (_hostPending < 0) return;      // 还没人点过换图节点

            var waiting = WaitingFor(rt);
            if (waiting != null)
            {
                LogWaitingOnce(waiting);
                return;
            }

            int target = _hostPending;
            _hostLaunchArmed = true;
            _hostLaunchTarget = target;

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][换章] 全员已就绪 → 房主开换第 " + target + " 章（生成完才发令）");

            var outcome = ExecuteNow(-1, -1, target);
            if (outcome != ExecuteOutcome.Applied)
            {
                _hostLaunchArmed = false;
                _hostLaunchTarget = -1;
                DiceCoopPlugin.Log?.LogError(
                    "[Coop][换章] 房主执行换章失败（" + outcome + "），这次换图作废，等下一次报名");
            }
        }

        /// <summary>房主：还没报名的人（null = 人齐了）。</summary>
        private static List<int> WaitingFor(CoopRuntime rt)
        {
            if (rt.RosterCount < 2) return null;    // 单人：自己报名就算齐

            int me = DiceCoopPlugin.LocalPeerIndex;
            List<int> waiting = null;

            foreach (var seat in rt.Roster)
            {
                if (seat == me)
                {
                    if (!_selfReady)
                    {
                        if (waiting == null) waiting = new List<int>();
                        waiting.Add(seat);
                    }
                    continue;
                }

                if (PeerHealth.Gone(new PeerId(seat))) continue;   // 掉线：按事件放行，不阻塞
                if (SeatDown(rt, seat)) continue;                  // 倒下：点不了按钮，算已就绪
                if (_ready.ContainsKey(seat)) continue;            // 报过名了

                if (waiting == null) waiting = new List<int>();
                waiting.Add(seat);
            }
            return waiting;
        }

        /// <summary>这个人是不是躺着（换图时按老规矩统一救起，所以不拦着人齐）。</summary>
        private static bool SeatDown(CoopRuntime rt, int seat)
        {
            try
            {
                if (rt.Presence != null && rt.Presence.DownOf(new PeerId(seat))) return true;
            }
            catch { }

            try
            {
                var st = PlayerStateSync.StateOf(seat);
                if (st != null && st.Down > 0) return true;
            }
            catch { }

            return false;
        }

        /// <summary>等待名单变了才打一行日志（进度只在变化时记，不做每帧刷屏）。</summary>
        private static string _waitSig;

        private static void LogWaitingOnce(List<int> waiting)
        {
            string sig = string.Join(",", waiting.ConvertAll(s => s.ToString()).ToArray());
            if (sig == _waitSig) return;
            _waitSig = sig;

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][换章] 还在等这些人报名：" + sig + "（局面不动，一直等；玩家就在地图界面上等）");
        }

        /// <summary>
        /// 房主：这次生成结束了 → **现在才发令**（带子已经先发下去了）。
        ///
        /// 为什么必须等生成结束才发令：客机接到发令就去加载新场景、当场按手里的带子长图。
        /// 带子还没发就发令，客机手里就是上一张图的旧带子 —— 那就是 m02425 那张坏图。
        /// 反过来（带子先到、命令后到）完全没问题：客机只是先把带子装进手里，等令。
        /// 由 `MapTapeFlow.OnGenerationEnd` 在末尾调用。
        /// </summary>
        /// <summary>
        /// 本局第一张图生成完了 —— 说明"从交界地进图"那一次已经发生。
        /// 由 `MapTapeFlow.OnGenerationEnd` 调用（两端都会走）。
        /// 从这一刻起，任何点换图节点都必须走报名闸门，绝不再放行。
        /// </summary>
        internal static void NoteMapGenerated()
        {
            if (_firstDepartUsed) return;
            _firstDepartUsed = true;
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][换章] 本局第一张图已生成 → 开局那一次放行关闭；之后点换图节点一律只报名");
        }

        internal static void OnHostGenerationEnd()
        {
            try
            {
                if (!_hostLaunchArmed) return;
                _hostLaunchArmed = false;

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || !rt.IsHost) return;

                int target = _hostLaunchTarget;
                _hostLaunchTarget = -1;
                if (target < 0)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][换章] 发令时丢了目标章，这次换图作废（请查日志）");
                    return;
                }

                // 真正的"发令"仍然走顺序通道：它是权威动作，客机那边由
                // `CommandSync.ApplyRemote` 分流到 `ChapterMove.ApplyRemote`，不用新报文。
                var action = new CommandPlayAction
                {
                    CommandName = Name,
                    ExtraInt = target,
                    CardId = -1,
                    HandIndex = -1,
                    OrderedReplay = false,
                };

                int gSrc, gOrd;
                bool sent = rt.SubmitForeignAction(action, CommandSync.NowMs(), null, out gSrc, out gOrd);
                if (!sent)
                {
                    // 0.4.6.34：换章发令被门控拒绝 → 不能清等待状态假装已广播。
                    DiceCoopPlugin.Log?.LogWarning("[Coop][换章] 新章发令被提交门控拒绝："
                        + (rt.LastLocalRejectReason ?? "状态未就绪") + "（保留等待状态）");
                    try { Banner.ShowReject("换章发令未发出：" + (rt.LastLocalRejectReason ?? "状态未就绪"), 3.5f); } catch { }
                    return;
                }

                // ★ 2026-10-24（用户 m04166「房主进去后一直刷新，反复刷」）：
                //   发令之后必须把报名账清干净。否则 `_hostPending` 还指着那一章、
                //   `_ready` 还是满的 ⇒ 下一帧 WaitingFor 又返回"人齐了" ⇒ 再执行一次换章
                //   ⇒ 场景反复重载（日志里每 2 秒一条「全员已就绪 → 房主开换第 3 章」）。
                _hostPending = -1;
                _ready.Clear();
                _selfReady = false;
                _targetChapter = target;

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][换章] 带子已广播 → 发令全员换到第 " + target + " 章（权威序号 " +
                    gSrc + ":" + gOrd + "）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogError("[Coop][换章] 发令失败：" + ex);
            }
        }

        /// <summary>
        /// 收到一条**远端的**换章权威动作（房主的发令，`CommandSync.ApplyRemote` 分流过来）。
        ///
        /// 房主先发带子、生成结束才发令，所以正常情况下这里手里已经有一条**装好还没用过**的带子
        /// （`RandomTape` 刚 `LoadTape` 完、游标还在 0）—— 直接换。
        /// 带子万一还在路上，先把命令压住等带子：客机**绝不**自己长一张图
        /// （用户 m03175：客机自己生成 = 把这一局废了）。
        /// </summary>
        internal static ExecuteOutcome ApplyRemote(CommandPlayAction play, int gateSource, int gateOrdinal)
        {
            int target = play.ExtraInt;

            if (target < 0)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][换章] 权威动作里没有目标章，丢弃（请查发起端日志）");
                return ExecuteOutcome.Discarded;
            }

            // 「两端不能各换一次」的闸：本机现在就在那一章，或者已经排定要去那一章。幂等。
            if (AlreadyThere(target))
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][换章] 第 " + target + " 章这边已经换过/已经排上了，这条重复的换章丢弃");
                return ExecuteOutcome.Discarded;
            }

            var rt = DiceCoopPlugin.Runtime;
            if (rt != null && !rt.IsHost && rt.RosterCount >= 2 && !FreshTapeReady())
            {
                _parkedPlay = play;
                _parkedTarget = target;
                _parkedSource = gateSource;
                _parkedOrdinal = gateOrdinal;
                _parkedSeq = MapTapeFlow.TapeSeq;
                _pendingTarget = target;

                // 事件而不是时间：当场开口要带子，房主那边按限流重发；等不到就等掉线事件。
                try { RunSync.RequestTapeResend(); }
                catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][换章] 请求重发带子失败：" + ex.Message); }

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][换章] 房主发令换第 " + target + " 章，但本机手里还没有新带子 → " +
                    "先压住等带子（**不自己长图**）");
                return ExecuteOutcome.Applied;
            }

            return ExecuteNow(gateSource, gateOrdinal, target);
        }

        /// <summary>手里有一条"装好还没用过"的带子（房主为这张新图录的那条）。</summary>
        private static bool FreshTapeReady()
        {
            try { return RandomTape.Replaying && RandomTape.ConsumedSoFar == 0; }
            catch { return false; }
        }

        /// <summary>
        /// 客机：压着的那条换章能不能放行了。判据全是**事件/状态**，没有一条是"等了多少秒"：
        ///   · 房主的新带子到了（`MapTapeFlow.TapeSeq` 变了，或者手里已经有一条没用过的带子）；
        ///   · 房主不在了（`PeerHealth.Gone`）或名单只剩自己 —— 再等下去没人会发带子。
        /// 放行时还是没有带子就按种子长，并把风险写进日志：卡死比"可能不同步"更糟。
        /// </summary>
        private static void ReleaseTick(CoopRuntime rt)
        {
            if (_parkedPlay == null) return;

            bool tapeArrived = MapTapeFlow.TapeSeq != _parkedSeq || FreshTapeReady();
            bool hostGone = rt.RosterCount < 2 || PeerHealth.Gone(PeerId.Host);

            if (!tapeArrived && !hostGone) return;

            int src = _parkedSource, ord = _parkedOrdinal, target = _parkedTarget;
            _parkedPlay = null;
            _parkedTarget = -1;
            _pendingTarget = target;

            if (!tapeArrived)
                DiceCoopPlugin.Log?.LogError(
                    "[Coop][换章] ⚠ 等不到第 " + target + " 章的带子（" +
                    (hostGone ? "房主不在了" : "房主那张图没发带子") +
                    "）—— 按种子直接长，图可能和房主不同");
            else
                DiceCoopPlugin.Log?.LogInfo("[Coop][换章] 带子到了 → 放行第 " + target + " 章");

            try { ExecuteNow(src, ord, target); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogError("[Coop][换章] 放行换图失败：" + ex);
            }
        }

        /// <summary>真的执行一条换章（房主发起、客机放行，都走这里）。</summary>
        private static ExecuteOutcome ExecuteNow(int gateSource, int gateOrdinal, int target)
        {
            var t = CommandType;
            if (t == null) return ExecuteOutcome.Failed;

            ConstructorInfo ctor = null;
            var ctors = t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < ctors.Length; i++)
            {
                if (ctors[i].GetParameters().Length == 1) { ctor = ctors[i]; break; }
            }
            if (ctor == null)
            {
                DiceCoopPlugin.Log?.LogError("[Coop][换章] 找不到单参数的 CommandMoveToNewChapter 构造函数");
                return ExecuteOutcome.Failed;
            }

            var p = ctor.GetParameters()[0];
            object arg = p.ParameterType.IsEnum ? Enum.ToObject(p.ParameterType, target) : (object)target;

            _pendingTarget = target;
            _executedChapter = target;   // 只有这里算"真的换过了"
            CoopSave.NoteChapter(target);   // 落盘：重开以后能接着打这一章

            bool prev = CommandSync.ApplyingRemote;
            CommandSync.ApplyingRemote = true;
            OrderBook.BeginReplay(gateSource, gateOrdinal);   // 下面构造出来的命令就是这条权威动作
            try
            {
                var cmd = ctor.Invoke(new object[] { arg });   // 构造即入队（构造尾自己调 AddCommand）
                if (cmd != null) OrderBook.Register(cmd, gateSource, gateOrdinal);

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][换章] 按序执行同伴的换章 → 第 " + target + " 章" +
                    "（座位" + gateSource + " 第" + gateOrdinal + "步）");
                return ExecuteOutcome.Applied;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogError("[Coop][换章] 重建换章命令失败，两端可能就此分叉：" + ex);
                return ExecuteOutcome.Failed;
            }
            finally
            {
                OrderBook.EndReplay();
                CommandSync.ApplyingRemote = prev;
            }
        }
    }
}