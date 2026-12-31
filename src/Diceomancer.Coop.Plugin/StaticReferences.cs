using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 游戏内部入口。**这些名字是从 `Assembly-CSharp.dll` 里实际挖出来的，不是猜的。**
    ///
    /// ── 这个游戏是怎么组织的（**启动游戏实测出来的，不是推测**）────
    ///
    /// 游戏用的是 **Godot 风格的命令对象模式**，命令是**类型**而不是方法：
    ///
    ///     Command.ICommand                      命令接口
    ///     Command.CommandCastCard : ICommand    出牌命令
    ///         ctor(CardBase card, CardPayment cardPayment)
    ///         UniTask Execute()                 真正把牌打出去
    ///         bool CheckIsValid()               合法性检查
    ///     Command.PlayerCommandHandler : MonoBehaviour
    ///         static PlayerCommandHandler Instance
    ///         void AddCommand(ICommand command, bool isCauseBusy)   ← 入队入口
    ///         List<ICommand> CommandQueue                            ← 命令队列
    ///
    /// **⚠ 我第一版搞错了**：以为 `PlayerCommandHandler` 上有一堆 `CommandXxx` 方法。
    /// 实际上它只有 `CommandFinished()` 一个，命令都在 `Command.*` 命名空间下作为独立类型存在。
    /// 这是启动游戏看运行时日志才发现的 —— 静态字符串扫描会被内联的方法名误导。
    ///
    /// ── 正确的同步挂点 ────────────────────────────────────────
    /// 1. **主挂点**：`PlayerCommandHandler.AddCommand(ICommand, bool)`
    ///    所有玩家发起的改动都从这里进队列，是唯一的收敛点。
    /// 2. **备用挂点**：`CommandCastCard.Execute()`
    ///    如果 AddCommand 的签名不好拦，就拦具体命令的执行。
    /// 3. **UI 侧**：`Combat.CardManager.TryToUseCard(CardBase card)`
    ///    玩家点牌的入口，适合拿"原始意图"。
    ///
    /// 队列天然有序 —— 这对我们是白送的：不需要自己发明定序机制。
    ///
    /// ── 命名对照表（游戏里叫什么 → 我们文档里叫什么）──────────
    ///   RNumber      = 骰子点数/骰子数值（`_oriRNumber`、`ChangeCardRNumber`、`allRNumbers`）
    ///   PurpleMist   = 紫雾（`catchByPurpleMistCount`、`ignorePurpleMist`、`PurpleMistGoFaster`）
    ///   Store        = 商店（`TryToBuyCard`、`TryToBuyDiceUpgrade`、`TryToBuyItem`、`TransitToStore`）
    ///   Rest         = 篝火（`TakeRest`、`TakeOnSpotRest`、`CampShortRest`、`GetStandardShortRestHealAmount`）
    ///   Story / Marker / Tale = 事件与剧情（`AllPossibleStory`、`SetCanRevisitedNodeByStoryMarker`）
    ///   Career       = 角色/职业（`CareerManager`）
    ///   Color        = 卡牌颜色机制（`_classIndexToColorEs`、`AllHandCardShareAnyColor`）
    ///   Intention    = 敌人意图（`EnemyIntention`、`DifferentIntentionForEnemy`、`CommandIntentionTriggered`）
    ///
    /// ── 顺带确认的两件事 ──────────────────────────────────────
    ///   · `MapNodeUniqueSeed` / `CleanMapNodeUniqueSeed` / `MapGenerator` 存在
    ///     → 地图是**种子生成**的，所以"主机生成、广播结果"这条路可行
    ///   · `SetCanRevisitedNodeByStoryMarker` 存在
    ///     → 印证了地图可以回走、"是否触发过"由标记决定；这属于私有进度，不入网络
    /// </summary>
    internal static class StaticReferences
    {
        // ── 已确认存在的符号（字符串常量，便于日志与报错）──────────
        internal const string TPlayerCommandHandler = "PlayerCommandHandler";
        internal const string TMapManager = "MapManager";
        internal const string TDiceManager = "DiceManager";
        internal const string TCardManager = "CardManager";
        internal const string TEnemyManager = "EnemyManager";
        internal const string TBattleManager = "BattleManager";
        internal const string TGameManager = "GameManager";
        internal const string TRelicManager = "RelicManager";
        internal const string TRollNumberManager = "RollNumberManager";
        internal const string THeroManager = "HeroManager";
        internal const string TIntentionPickManager = "IntentionPickManager";

        // ── 求解结果 ──────────────────────────────────────────────

        /// <summary>玩家的命令入口类型。**同步层最主要的一个挂点。**</summary>
        internal static Type CommandHandlerType;

        /// <summary>
        /// 命令队列单例的取值器。`AddCommand` 是 MonoBehaviour 的实例方法，得先拿到实例。
        /// 在 <see cref="Resolve"/> 里从静态字段 `Instance` 自动解析。
        /// </summary>
        internal static Func<object> CommandHandlerInstance;

        // ── 命令体系（实测出来的真实结构）──────────────────────────
        //
        // 游戏用的是 Godot 风格的命令对象模式：
        //     Command.ICommand                  命令接口（有 Execute() / PreResolve() 等）
        //     Command.CommandCastCard : ICommand  出牌命令，ctor(CardBase card, CardPayment cardPayment)
        //     Command.PlayerCommandHandler : MonoBehaviour
        //         静态字段 Instance
        //         void AddCommand(ICommand command, bool isCauseBusy)     ← 入队入口
        //         List<ICommand> CommandQueue                              ← 命令队列
        //
        // ⚠ 关键认知：命令是**类型**，不是 PlayerCommandHandler 上的方法。
        //   之前按 "PlayerCommandHandler.CommandCastCard" 找方法，必然找不到。

        internal static Type ICommandType;
        internal static Type PlayerCommandHandlerType;

        /// <summary>入队方法。所有玩家发起的改动都从这里进出 —— **同步层最可靠的挂点**。</summary>
        internal static MethodInfo AddCommand;

        /// <summary>出牌命令类型 `Command.CommandCastCard`。</summary>
        internal static Type CommandCastCardType;
        /// <summary>出牌命令的构造签名 `(CardBase card, CardPayment cardPayment)`。</summary>
        internal static ConstructorInfo CommandCastCardCtor;
        /// <summary>`CommandCastCard.Execute()` —— 真正把牌打出去的地方。</summary>
        internal static MethodInfo CommandCastCardExecute;
        /// <summary>`CommandCastCard.CheckIsValid()` —— 合法性检查（同步时要跳过它，或两端一致地跑）。</summary>
        internal static MethodInfo CommandCastCardCheckIsValid;

        /// <summary>支付信息类型 `Card.CardPayment`。**构造 `CommandCastCard` 必需**，传 null 会在构造函数里 NRE。</summary>
        internal static Type CardPaymentType;
        /// <summary>`CardPayment(CardBase card, bool canBePaid, Mana[] manaToPay, string payType)`</summary>
        internal static ConstructorInfo CardPaymentCtor;

        // ── 卡牌本体上的两个"打牌前整理"入口 ──────────────────────
        //
        // 远端重建出牌时，**不要**自己拼 `CardPayment`：游戏提供了权威算法。
        //     CardBase.CheckCanBePlayed(bool) -> CardPayment
        // 它内部依次跑 `CardExtraCanNotPlayCheck` → `SpecialPaymentCheckHighPriority`
        // → `SpecialPaymentCheck` → `ManaManager.CheckHasManaForManaCost`，
        // 返回的就是这张牌在**本机状态下**该用哪个支付。`CanBePaid == false`
        // 等价于"现在打不出来"，正好是我们要的"退回"判据。
        /// <summary>`Card.CardBase.CheckCanBePlayed(bool showHelper)` -> `CardPayment`</summary>
        internal static MethodInfo CardBaseCheckCanBePlayed;

        /// <summary>`Card.CardBase.SetCardTargetCharacter(Character)` —— 定向牌的目标准星就存在卡牌自己身上。</summary>
        internal static MethodInfo CardBaseSetTargetCharacter;
        /// <summary>`Card.CardBase.ResetCountered()` —— 构造命令前游戏会清掉"被反制"标记。</summary>
        internal static MethodInfo CardBaseResetCountered;

        /// <summary>其它已确认存在的命令类型（名字来自程序集扫描）。</summary>
        internal static Type CommandResolveCardType;
        internal static Type CommandEndTurnType;
        internal static Type CommandStartBattlePhaseType;
        internal static Type CommandMoveToNewChapterType;
        internal static Type CommandRestType;

        // ── 出牌相关的真实入口（备用锚点）──────────────────────────
        /// <summary>`Combat.CardManager.TryToUseCard(CardBase card)` —— 玩家用牌的入口。</summary>
        internal static MethodInfo CardManagerTryToUseCard;
        /// <summary>`Combat.CardManager.GetAllPlayerCards()` / `GetCardLibrary()` / `GetCardGrave()`</summary>
        internal static MethodInfo CardManagerGetAllPlayerCards;
        internal static MethodInfo CardManagerGetCardLibrary;
        internal static MethodInfo CardManagerGetCardGrave;
        /// <summary>`Card.CardBase.GetCardCoreInfo()` —— 拿卡牌的稳定 ID。</summary>
        internal static MethodInfo CardBaseGetCardCoreInfo;

        // ── 敌人的**跨机稳定**标识 ────────────────────────────────
        //
        // `GetInstanceID()` 只在同一进程内唯一，跨机毫无关系 —— 不能用来引用敌人。
        // 游戏自己提供了正确的东西：
        //     CharacterEnemy.GetEnemyBattleUniqueID()   -> int   敌人自己的稳定 ID
        //     EnemyManager.GetBattleEnemyUniqueID()     -> int   分配器（内部是递增计数器
        //                                                        _battleEnemyUniqueIndexCount）
        // 两端按同样顺序生成敌人 ⇒ 同一只怪拿到同一个 ID，这才是能跨机引用的标识。
        /// <summary>`Combat.Enemy.CharacterEnemy.GetEnemyBattleUniqueID()`</summary>
        internal static MethodInfo EnemyGetBattleUniqueId;
        /// <summary>`Combat.EnemyManager.GetAllEnemy()` -> List&lt;CharacterEnemy&gt;</summary>
        internal static MethodInfo EnemyManagerGetAllEnemy;
        /// <summary>`Combat.EnemyManager.Instance`</summary>
        internal static Func<object> EnemyManager;

        /// <summary>掷骰入口。</summary>
        internal static MethodInfo CharacterRollDice;
        internal static MethodInfo ContinueRollDice;

        // ── 单例 ──────────────────────────────────────────────────
        internal static Func<object> MapManager;
        internal static Func<object> DiceManager;
        internal static Func<object> BattleManager;
        internal static Func<object> GameManager;

        // ── 玩家状态（校验和采样用）──────────────────────────────
        /// <summary>玩家的数值容器。确认签名后填（游戏里是 Career / Hero 那一路）。</summary>
        internal static Func<object> PlayerState;
        internal static PropertyInfo Health;
        internal static PropertyInfo MaxHealth;
        internal static PropertyInfo Money;
        internal static PropertyInfo DeckCount;
        internal static PropertyInfo HandCount;
        internal static PropertyInfo FogCaughtCount;
        internal static PropertyInfo CurrentMapNode;

                /// <summary>出牌同步的挂点齐了吗。</summary>
        internal static bool Ready => CommandCastCardType != null && AddCommand != null;
        /// <summary>没有挂在入队点，但仍能靠 CommandCastCard.Execute 兜底。</summary>
        internal static bool HasExecuteAnchor => CommandCastCardExecute != null;
        internal static int ResolvedCount { get; private set; }

        internal static void Resolve(ManualLogSourceShim log)
        {
            ResolvedCount = 0;

            var asm = GameAssembly();
            if (asm == null)
            {
                log.Error("[Coop] 找不到 Assembly-CSharp.dll —— 游戏可能是 IL2CPP 打包，本骨架不适用");
                return;
            }

            // ══ 命令体系（实测出来的结构）══════════════════════════
            // 命令是**类型**，不是 PlayerCommandHandler 上的方法。
            PlayerCommandHandlerType = FindTypeByName(asm, TPlayerCommandHandler);
            ICommandType = FindTypeByName(asm, "ICommand");

            if (PlayerCommandHandlerType == null)
            {
                log.Warning($"[Coop] ✘ 没找到 {TPlayerCommandHandler}");
            }
            else
            {
                ResolvedCount++;
                log.Info($"[Coop] ✔ 命令处理器：{PlayerCommandHandlerType.FullName}" +
                         (ICommandType != null ? $"（实现接口 {ICommandType.FullName}）" : ""));

                // 入队入口：所有玩家发起的改动都从这里进
                AddCommand = FindMethodExact(PlayerCommandHandlerType, "AddCommand");
                if (AddCommand != null)
                    log.Info($"[Coop] ✔ 入队入口：AddCommand({DescribeParams(AddCommand)})  ← **同步层的主挂点**");

                // 实例来源
                var handlerField = PlayerCommandHandlerType.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (handlerField != null)
                {
                    ResolvedCount++;
                    log.Info($"[Coop] ✔ {TPlayerCommandHandler}.Instance（静态字段，MonoBehaviour 单例）");
                    CommandHandlerInstance = () => { try { return handlerField.GetValue(null); } catch { return null; } };
                }
                else
                {
                    var handlerProp = PlayerCommandHandlerType.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (handlerProp != null)
                    {
                        ResolvedCount++;
                        CommandHandlerInstance = () => { try { return handlerProp.GetValue(null); } catch { return null; } };
                        log.Info($"[Coop] ✔ {TPlayerCommandHandler}.Instance（属性）");
                    }
                }
            }

            // 出牌命令类型
            CommandCastCardType = FindTypeByName(asm, "CommandCastCard");
            if (CommandCastCardType != null)
            {
                ResolvedCount++;
                var baseName = CommandCastCardType.BaseType?.Name ?? "?";
                log.Info($"[Coop] ✔ 出牌命令：{CommandCastCardType.FullName}  基类={baseName}");

                foreach (var c in CommandCastCardType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    log.Info($"[Coop]      ctor({DescribeParams(c)})");
                foreach (var f in CommandCastCardType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    log.Info($"[Coop]      字段 {f.FieldType.Name} {f.Name}");

                CommandCastCardCtor = CommandCastCardType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .OrderBy(c => c.GetParameters().Length).FirstOrDefault();
                CommandCastCardExecute = FindMethodExact(CommandCastCardType, "Execute");
                CommandCastCardCheckIsValid = FindMethodExact(CommandCastCardType, "CheckIsValid");

                // 支付信息类型 —— 从构造签名里直接取，不靠名字猜
                var ctorParams = CommandCastCardCtor?.GetParameters();
                if (ctorParams != null && ctorParams.Length == 2)
                {
                    CardPaymentType = ctorParams[1].ParameterType;
                    if (CardPaymentType != null)
                    {
                        CardPaymentCtor = CardPaymentType
                            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                            .OrderBy(c => c.GetParameters().Length).FirstOrDefault();
                        log.Info($"[Coop] ✔ 支付信息：{CardPaymentType.FullName}");
                        if (CardPaymentCtor != null)
                        {
                            log.Info($"[Coop]      ctor({DescribeParams(CardPaymentCtor)})");
                            foreach (var f in CardPaymentType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                                log.Info($"[Coop]      字段 {f.FieldType.Name} {f.Name}");
                        }
                    }
                }

                if (CommandCastCardExecute != null)
                    log.Info($"[Coop] ✔ CommandCastCard.Execute()  ← 真正把牌打出去的地方（备用挂点）");

                // 卡牌本体上的入口：支付算法 + 目标准星 + 反制标记
                var cardBaseType = FindTypeByName(asm, "CardBase");
                if (cardBaseType != null)
                {
                    CardBaseCheckCanBePlayed = FindExactOrNull(cardBaseType, "CheckCanBePlayed", 1);
                    CardBaseSetTargetCharacter = FindExactOrNull(cardBaseType, "SetCardTargetCharacter", 1);
                    CardBaseResetCountered = FindExactOrNull(cardBaseType, "ResetCountered", 0);

                    if (CardBaseCheckCanBePlayed != null)
                        log.Info($"[Coop] ✔ CardBase.CheckCanBePlayed({DescribeParams(CardBaseCheckCanBePlayed)})  ← 远端支付用它算，不自己拼");
                    else
                        log.Warning("[Coop] ✘ CardBase.CheckCanBePlayed —— 远端支付只能退回手工拼装");

                    if (CardBaseSetTargetCharacter != null)
                        log.Info($"[Coop] ✔ CardBase.SetCardTargetCharacter({DescribeParams(CardBaseSetTargetCharacter)})");
                    else
                        log.Warning("[Coop] ✘ CardBase.SetCardTargetCharacter —— 定向牌在远端可能打空");

                    if (CardBaseResetCountered != null) log.Info("[Coop] ✔ CardBase.ResetCountered()");
                }
                else
                {
                    log.Warning("[Coop] ✘ 没找到 Card.CardBase");
                }
            }
            else
            {
                log.Warning("[Coop] ✘ 没找到 Command.CommandCastCard");
            }

            // 其它命令类型（只登记，不挂）
            CommandResolveCardType = FindTypeByName(asm, "CommandResolveCard");
            CommandEndTurnType = FindTypeByName(asm, "CommandEndTurn");
            CommandStartBattlePhaseType = FindTypeByName(asm, "CommandStartBattlePhase");
            CommandMoveToNewChapterType = FindTypeByName(asm, "CommandMoveToNewChapter");
            CommandRestType = FindTypeByName(asm, "CommandRest");
            foreach (var pair in new[]
            {
                new KeyValuePair<string, Type>("结算", CommandResolveCardType),
                new KeyValuePair<string, Type>("结束回合", CommandEndTurnType),
                new KeyValuePair<string, Type>("开始战斗", CommandStartBattlePhaseType),
                new KeyValuePair<string, Type>("换章", CommandMoveToNewChapterType),
                new KeyValuePair<string, Type>("休息", CommandRestType),
            })
            {
                if (pair.Value == null) { log.Warning($"[Coop] ✘ 命令 {pair.Key}（{pair.Value?.Name ?? "未找到"}）"); continue; }
                ResolvedCount++;
                log.Info($"[Coop] ✔ 命令 {pair.Key}：{pair.Value.FullName}");
            }

            // ══ 出牌相关的真实入口（备用锚点）══════════════════════
            var cardMgr = FindTypeByName(asm, "CardManager");
            if (cardMgr != null)
            {
                CardManagerTryToUseCard = FindMethodExact(cardMgr, "TryToUseCard");
                CardManagerGetAllPlayerCards = FindMethodExact(cardMgr, "GetAllPlayerCards");
                CardManagerGetCardLibrary = FindMethodExact(cardMgr, "GetCardLibrary");
                CardManagerGetCardGrave = FindMethodExact(cardMgr, "GetCardGrave");
                foreach (var m in new[] { CardManagerTryToUseCard, CardManagerGetAllPlayerCards, CardManagerGetCardLibrary, CardManagerGetCardGrave })
                    if (m != null) { ResolvedCount++; log.Info($"[Coop] ✔ CardManager.{m.Name}({DescribeParams(m)})"); }
            }
            // 敌人稳定 ID（跨机引用敌人的正确方式）
            var enemyType = FindTypeByName(asm, "CharacterEnemy");
            if (enemyType != null)
            {
                EnemyGetBattleUniqueId = FindMethodExact(enemyType, "GetEnemyBattleUniqueID");
                if (EnemyGetBattleUniqueId != null)
                {
                    ResolvedCount++;
                    log.Info($"[Coop] ✔ CharacterEnemy.GetEnemyBattleUniqueID()  ← **跨机引用敌人用这个**");
                }
                else log.Warning("[Coop] ✘ 找不到 GetEnemyBattleUniqueID");
            }
            var enemyMgr = FindTypeByName(asm, "EnemyManager");
            if (enemyMgr != null)
            {
                EnemyManagerGetAllEnemy = FindMethodExact(enemyMgr, "GetAllEnemy");
                if (EnemyManagerGetAllEnemy != null)
                {
                    ResolvedCount++;
                    log.Info($"[Coop] ✔ EnemyManager.GetAllEnemy()");
                }
                EnemyManager = FindSingleton(asm, "EnemyManager", log);
            }

            var cardBase = FindTypeByName(asm, "CardBase");
            if (cardBase != null)
            {
                CardBaseGetCardCoreInfo = FindMethodExact(cardBase, "GetCardCoreInfo");
                if (CardBaseGetCardCoreInfo != null) { ResolvedCount++; log.Info($"[Coop] ✔ CardBase.GetCardCoreInfo()"); }
            }

            // ══ 骰子 ══════════════════════════════════════════════
            CharacterRollDice = FindAnyMethod(asm, "CharacterRollDice", log);

            // ══ 单例 ══════════════════════════════════════════════
            MapManager = FindSingleton(asm, "MapManager", log);
            DiceManager = FindSingleton(asm, "DiceManager", log);
            BattleManager = FindSingleton(asm, "BattleManager", log);
            GameManager = FindSingleton(asm, "GameManager", log);

            // ══ 所有命令类型清单（给后续接线用）════════════════════
            ListCommandTypes(asm, log);
            log.Info($"[Coop] StaticReferences：解析到 {ResolvedCount} 个目标，关键入口 {(Ready ? "可用 ✔" : "缺失 ✘（出牌同步不可用）")}");
        }

        // ── 查找工具 ──────────────────────────────────────────────

        private static MethodInfo FindMethod(Type type, string name, ManualLogSourceShim log)
        {
            MethodInfo best = null;
            int bestScore = int.MinValue;

            MethodInfo[] methods;
            try { methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly); }
            catch { methods = Array.Empty<MethodInfo>(); }

            foreach (var m in methods)
            {
                if (!string.Equals(m.Name, name, StringComparison.Ordinal)) continue;
                // 参数少的优先（通常是真正的入口，重载里参数多的那个多半带上下文）
                int score = -m.GetParameters().Length;
                if (score > bestScore) { bestScore = score; best = m; }
            }

            if (best != null)
            {
                ResolvedCount++;
                log.Info($"[Coop] ✔ {type.Name}.{name}({DescribeParams(best)}) -> {best.ReturnType.Name}");
            }
            else
            {
                log.Warning($"[Coop] ✘ 找不到 {type.Name}.{name}");
            }
            return best;
        }

        private static MethodInfo FindAnyMethod(Assembly asm, string name, ManualLogSourceShim log)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { return null; }

            foreach (var t in types)
            {
                if (t == null) continue;
                MethodInfo[] methods;
                try { methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly); }
                catch { continue; }

                foreach (var m in methods)
                {
                    if (!string.Equals(m.Name, name, StringComparison.Ordinal)) continue;
                    ResolvedCount++;
                    log.Info($"[Coop] ✔ {t.FullName}.{name}({DescribeParams(m)}) -> {m.ReturnType.Name}");
                    return m;
                }
            }
            log.Warning($"[Coop] ✘ 全程序集都没有 {name}");
            return null;
        }

        private static Func<object> FindSingleton(Assembly asm, string typeName, ManualLogSourceShim log)
        {
            var t = FindTypeByName(asm, typeName);
            if (t == null) { log.Warning($"[Coop] ✘ 找不到类型 {typeName}"); return null; }

            var prop = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
                    ?? t.GetProperty("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            if (prop != null)
            {
                ResolvedCount++;
                log.Info($"[Coop] ✔ {typeName}.{prop.Name}（单例属性）");
                return () => { try { return prop.GetValue(null); } catch { return null; } };
            }

            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (f.FieldType == t)
                {
                    ResolvedCount++;
                    log.Info($"[Coop] ✔ {typeName}.{f.Name}（静态字段单例）");
                    return () => { try { return f.GetValue(null); } catch { return null; } };
                }
            }

            log.Warning($"[Coop] {typeName} 没有 Instance 属性/静态字段单例，可能需要 FindObjectOfType");
            return null;
        }

        private static Type FindTypeByName(Assembly asm, string name)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { return null; }

            foreach (var t in types) if (t != null && t.Name == name) return t;
            return null;
        }

        private static string DescribeParams(ConstructorInfo c)
        {
            var ps = c.GetParameters();
            if (ps.Length == 0) return "";
            var parts = new string[ps.Length];
            for (int i = 0; i < ps.Length; i++) parts[i] = ps[i].ParameterType.Name + " " + ps[i].Name;
            return string.Join(", ", parts);
        }

        private static string DescribeParams(MethodInfo m)
        {
            var ps = m.GetParameters();
            if (ps.Length == 0) return "";
            var parts = new string[ps.Length];
            for (int i = 0; i < ps.Length; i++) parts[i] = ps[i].ParameterType.Name + " " + ps[i].Name;
            return string.Join(", ", parts);
        }

        /// <summary>按名字精确找一个方法（不做重载猜测）。</summary>
        private static MethodInfo FindMethodExact(Type type, string name)
        {
            try
            {
                foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                    if (string.Equals(m.Name, name, StringComparison.Ordinal)) return m;
            }
            catch { }
            return null;
        }

        /// <summary>按名字 + 形参个数找一个方法（同一类型里有重载时用）。</summary>
        private static MethodInfo FindExactOrNull(Type type, string name, int paramCount)
        {
            try
            {
                MethodInfo fallback = null;
                foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                {
                    if (!string.Equals(m.Name, name, StringComparison.Ordinal)) continue;
                    if (m.GetParameters().Length == paramCount) return m;
                    if (fallback == null) fallback = m;
                }
                return fallback;
            }
            catch { return null; }
        }

        /// <summary>
        /// 把程序集里所有 `Command.*` 命令类型列出来 —— 这就是"所有状态改动"的清单，
        /// 后续要加同步的动作（回合结束、地图移动、商店购买…）都从这份清单里挑。
        /// </summary>
        private static void ListCommandTypes(Assembly asm, ManualLogSourceShim log)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { return; }

            var cmds = new List<Type>();
            foreach (var t in types)
            {
                if (t == null) continue;
                if (t.Namespace != "Command") continue;
                if (t.Name.StartsWith("<", StringComparison.Ordinal)) continue;   // 编译器生成的
                if (t.Name.Contains("+<")) continue;
                cmds.Add(t);
            }
            cmds.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

            log.Info($"[Coop] ---- Command 命名空间下的命令类型（共 {cmds.Count} 个）----");
            foreach (var t in cmds)
            {
                string ctor = "";
                try
                {
                    var c = t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                             .OrderBy(x => x.GetParameters().Length).FirstOrDefault();
                    if (c != null) ctor = "(" + DescribeParams(c) + ")";
                }
                catch { }
                log.Info($"[Coop]   {t.Name}{ctor}");
            }
            log.Info("[Coop] ---- 清单结束 ----");
        }

        internal static Assembly GameAssembly()
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.GetName().Name == "Assembly-CSharp") return asm;
            }
            return null;
        }

        /// <summary>打印候选清单。只在命令类型找不到时作为兜底手段使用。</summary>
        internal static void ReportCandidates(ManualLogSourceShim log, params string[] methodNames)
        {
            var asm = GameAssembly();
            if (asm == null) { log.Warning("[Coop][候选] 未找到 Assembly-CSharp"); return; }

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { return; }

            foreach (var name in methodNames)
            {
                int hits = 0;
                foreach (var t in types)
                {
                    if (t == null) continue;
                    MethodInfo[] methods;
                    try { methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly); }
                    catch { continue; }

                    foreach (var m in methods)
                    {
                        if (m.Name != name) continue;
                        hits++;
                        log.Info($"[Coop][候选] {t.FullName}.{m.Name}({DescribeParams(m)}) -> {m.ReturnType.Name}");
                    }
                }
                if (hits == 0) log.Info($"[Coop][候选] 没有名为 {name} 的方法");
            }
        }
    }

    /// <summary>把 BepInEx 的 Logger 抽一层，方便 StaticReferences 不直接依赖 BepInEx。</summary>
    internal sealed class ManualLogSourceShim
    {
        private readonly BepInEx.Logging.ManualLogSource _inner;
        public ManualLogSourceShim(BepInEx.Logging.ManualLogSource inner) { _inner = inner; }
        public void Info(string s) => _inner?.LogInfo(s);
        public void Warning(string s) => _inner?.LogWarning(s);
        public void Error(string s) => _inner?.LogError(s);
    }
}
