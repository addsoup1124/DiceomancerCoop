using System;
using System.Collections.Generic;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 哪些命令要跨机镜像，哪些**故意不**镜像。
    ///
    /// ── 判断标准只有一条 ────────────────────────────────────────
    /// **这个命令是不是"某个玩家亲手按下去的"？**
    ///
    ///   · 是 → 另一端不会自己产生这个决定，必须传过去（否则两端从此分叉）
    ///   · 不是（伤害、抽牌、意图触发、阶段推进、弃牌清场…）→ 它是上游命令
    ///     展开出来的**下游后果**。两端手里有同一份上游命令、同一串随机数，
    ///     到这一步自然算出同一个结果。再同步一遍就是**执行两次**。
    ///
    /// 换句话说：我们同步的是**决定**，不是**结果**。
    ///
    /// ── 用户已经拍过的设计，直接落在这里 ───────────────────────
    /// · 商店各买各的 → 买东西不下达命令，`CommandGainRelicByInfo` 之类不镜像
    /// · 事件效果独立在选择人身上 → `CommandStoryConsequence` 不镜像
    /// · 篝火两人同在才能互回血 → 篝火要镜像（`CommandRest`）
    /// · 地图可重走 → 选点要镜像（`CommandChooseMapNodeForTravel`）
    /// · 触发进度私有不同步 → `CommandTriggeredRelic` / `CommandTriggeredAbility` 不镜像
    ///
    /// ── 名单是白名单，不是黑名单 ───────────────────────────────
    /// 白名单的意思是：**新加一个命令默认不同步**。这样漏同步的后果是
    /// "某功能没联机"，而不是"某数值被算了两次"。后者很难查。
    /// </summary>
    internal static class SyncPolicy
    {
        private sealed class Rule
        {
            public string Type;
            public bool Sync;
            /// <summary>为什么（会写进启动日志，方便以后回看这份决定）。</summary>
            public string Why;
        }

        private static readonly Rule[] Table =
        {
            // ── 不同步：多人回合闸门（用户 m11605） ────────────────
            R("Command.CommandEndTurn", false,
                "玩家点「结束回合」。**必须每端自己点**：这是多人判定的核心，不是两人共享的回合。" +
                "传过去 = 一个人点、两边都结算（本次修的正是这个）。谁点了由 `TurnReadyAction` 广播，" +
                "全员表态后每端各自结算一次（见 TurnGate）。"),

            // ── 同步：玩家亲手按的 ─────────────────────────────────
            // ★ 2026-10-21 22:0x（按 `docs\SYNC2-PLAN.md` §2.4 结论四改）：
            //   **选点必须 false**。本项目的地图是"自由走、不投票"（设计决定 #1），
            //   选点是**纯本地输入**：另一端的人不会因为你点了某个格子就必须跟着走；
            //   而且 `CommandMirror` 也确实截不到它的构造实参（日志里每次都报
            //   "没有截到构造实参…这条不同步"），留着 true 只会把这条噪音刷进日志。
            R("Command.CommandChooseMapNodeForTravel", false,
                "玩家在地图上点一个节点。地图是**自由走**（设计决定 #1）：这是纯本地输入，" +
                "另一端不该被拽着走同一条路；走过没走过由 `NodeDoneSync` 按节点广播。"),

            R("Command.CommandRest", true,
                "篝火选项（休息回血 / 升级牌）。两人同在篝火才互相回血，所以这一步必须两端一致。"),

            R("Command.CommandMoveToNewChapter", true,
                "推进入下一章。两端的地图要同时换掉。"),

            R("Command.CommandConvertCardToMana", false,
                "手牌转法力只改自己的手牌与法力（私有状态），不碰共享对象；两端 AutoPilot/玩家各自转换，无需跨机同步。" +
                "命令镜像已退役，标成同步只会每次都报“没截到构造实参”。"),

            R("Command.CommandConstructCard", true,
                "玩家用合成关键词造卡。同样是主动操作。"),

            R("Command.CommandUpgradeTheOneDice", true,
                "玩家挑一颗骰子升级。骰子是两端都要显示的可见状态。"),

            // ── 不同步：出牌有专用链路 ─────────────────────────────
            R("Command.CommandCastCard", false,
                "出牌走 CommandSync.ApplyRemote 那条专用链路（要处理支付、目标、手牌下标），" +
                "在这里再镜像一遍等于同一张牌打两次。"),

            // ── 不同步：下游后果，两端自己展开 ──────────────────────
            R("Command.CommandResolveCard", false, "出牌的下游：结算一张已经在场上的牌。"),
            R("Command.CommandCardFinish", false, "出牌的下游：一张牌结算完的收尾。"),
            R("Command.CommandEndBattlePhase", false, "阶段推进，由回合/出牌驱动。"),
            R("Command.CommandWorldPhase", false, "阶段推进。"),
            R("Command.CommandStartBattlePhase", false, "战斗开始，由地图/章节推进驱动，两端会各自走到。"),
            R("Command.CommandEnemyDeath", false, "敌人的血归零是两侧算出来的同一个结果。"),
            R("Command.CommandBattleOver", false, "战斗结束的判定，两端的敌人血一样就会同时成立。"),
            R("Command.CommandVictory", false, "同上。"),
            R("Command.CommandGameOver", false, "同上。"),
            R("Command.CommandOrganismResolve", false, "敌人/有机体的结算。"),
            R("Command.CommandIntentionTriggered", false,
                "怪物意图触发。两端的敌人意图由同一串随机数生成，会同时触发。"),
            R("Command.CommandIntentionFulfill", false, "意图结算的下游。"),
            R("Command.CommandCardsEndInHand", false, "回合结束清手牌，由 CommandEndTurn 驱动。"),
            R("Command.CommandAddCorruption", false, "腐化累积，是各种下游后果的总和。"),
            R("Command.CommandCleanCorruption", false, "同上。"),
            R("Command.CommandTriggeredRelic", false,
                "遗物触发。用户定的：触发进度是私有的，不同步。"),
            R("Command.CommandTriggeredAbility", false, "同上（能力触发）。"),
            R("Command.CommandSpecialStateResolve", false, "特殊状态结算，属于下游。"),
            R("Command.CommandBusyUntil", false, "队列调度用的辅助命令，没有游戏含义。"),
            R("Command.CommandCommonUniTask", false, "同上（通用异步命令）。"),
            R("Command.CommandSceneTransitAnimation", false, "纯表现层的转场动画。"),

            // ── 不同步：由别的地方的决定派生 ────────────────────────
            R("Command.CommandStoryConsequence", false,
                "事件后果。用户定的：事件效果独立在选择人身上，各走各的。"),
            R("Command.CommandStoryNextState", false, "事件推进，跟着上面那条。"),
            R("Command.CommandGainRelicByInfo", false,
                "拿到遗物。来源是商店或事件——两者都按设计各自独立。"),
            R("Command.CommandGainGeneratedRelic", false, "同上。"),
            R("Command.CommandDiscardRelic", false, "同上（丢遗物）。"),
            R("Command.CommandRemoveRelic", false, "同上（移除遗物）。"),
            R("Command.CommandPlot", false, "剧情推进，私人进度。"),
            R("Command.CommandTachiEDialogue", false, "对话，纯私人。"),
            R("Command.CommandSmallGame", false, "小游戏（私人游玩）。"),
            R("Command.CommandTransitToSpecificScene", false, "场景切换，跟着章节推进走。"),
            R("Command.CommandTryCheckCertainCardInCollection", false, "纯查询，没有状态改动。"),
        };

        private static Rule R(string type, bool sync, string why)
            => new Rule { Type = type, Sync = sync, Why = why };

        private static Dictionary<string, Rule> _byShortName;

        private static void Build()
        {
            _byShortName = new Dictionary<string, Rule>(StringComparer.Ordinal);
            foreach (var r in Table)
            {
                // 表里写全名，索引按短名 —— 调用方手里只有 Type.Name
                int dot = r.Type.LastIndexOf('.');
                var shortName = dot < 0 ? r.Type : r.Type.Substring(dot + 1);
                _byShortName[shortName] = r;
            }
        }

        /// <summary>这条命令要不要跨机镜像。**名单外的默认不同步。**</summary>
        internal static bool ShouldSync(string shortName)
        {
            if (_byShortName == null) Build();
            Rule r;
            if (!_byShortName.TryGetValue(shortName, out r)) return false;
            return r.Sync;
        }

        /// <summary>把整张表打进日志。启动时打一次，出问题时第一眼就能看到这份决定。</summary>
        internal static void LogTable(Action<string> log)
        {
            if (_byShortName == null) Build();
            int sync = 0, skip = 0;
            var synced = new List<string>();

            foreach (var r in Table)
            {
                if (r.Sync) { sync++; synced.Add(Short(r.Type)); }
                else skip++;
            }

            log($"[Coop] 命令镜像白名单：同步 {sync} 个 —— {string.Join("、", synced.ToArray())}");
            log($"[Coop] 命令镜像：明确不同步 {skip} 个（下游后果 / 私人进度 / 各走各的）");

            // 只把"同步"那几条的理由打出来，不然日志太长
            foreach (var r in Table)
                if (r.Sync) log($"[Coop]   同步 {Short(r.Type)}：{r.Why}");
        }

        private static string Short(string full)
        {
            int dot = full.LastIndexOf('.');
            return dot < 0 ? full : full.Substring(dot + 1);
        }
    }
}
