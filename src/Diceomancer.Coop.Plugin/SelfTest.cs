using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **自检**：把"两端状态到底一样不一样"这件事变成一行日志。
    ///
    /// 为什么要有它：验证联机同步正常的传统办法是**人去打两局、肉眼比对**，
    /// 这既慢又不可靠（漏看一张牌就白测）。这里换个做法 ——
    /// 两端各自算一份状态摘要，通过已有的 Chat 通道互发，收到就自动逐项比对，
    /// 不一致的那一项直接点名。人只需要按一个键、看一行结果。
    ///
    /// 摘要只含**数量与数值**，不含任何本地化名字 —— 名字在两端可能不同，
    /// 拿它比对必然假报警（见 FEASIBILITY.md §7.5 的真实事故）。
    /// </summary>
    internal static partial class SelfTest
    {
        /// <summary>聊天通道里的自检前缀。普通聊天不会以它开头。</summary>
        private const string Prefix = "@@selftest|";

        /// <summary>摘要里的字段，顺序固定 —— 比对按名字对，不按下标。</summary>
        private static readonly string[] Fields =
        {
            "hand",      // 手牌张数
            "mana",      // 法力池颗数
            "grave",     // 弃牌堆张数
            "deck",      // 牌库张数
            "hp",        // 玩家血量
            "enemies",   // 敌人血量列表（按战斗内稳定编号排序）
        };

        // ── 摘要 ──────────────────────────────────────────────────

        /// <summary>算一份本机状态摘要，形如 <c>hand=6|mana=3|grave=2|deck=12|hp=40|enemies=40,40</c>。</summary>
        internal static string Digest()
        {
            var sb = new StringBuilder(96);
            sb.Append("hand=").Append(Count("Combat.CardManager", "GetAllPlayerCards"));
            sb.Append("|mana=").Append(ManaCount());
            sb.Append("|grave=").Append(Count("Combat.CardManager", "GetCardGrave"));
            sb.Append("|deck=").Append(Count("Combat.CardManager", "GetCardLibrary"));
            sb.Append("|hp=").Append(PlayerHealth());
            sb.Append("|enemies=").Append(EnemyHealths());
            return sb.ToString();
        }

        private static int Count(string typeName, string method)
        {
            try
            {
                var inst = Singleton(typeName);
                if (inst == null) return -1;
                var m = FindMethod(inst.GetType(), method, 0);
                if (m == null) return -1;
                var arr = m.Invoke(inst, null) as Array;
                return arr?.Length ?? -1;
            }
            catch { return -1; }
        }

        private static int ManaCount()
        {
            try
            {
                var inst = Singleton("Combat.ManaManager");
                if (inst == null) return -1;
                var m = FindMethod(inst.GetType(), "GetManaArray", 0);
                if (m == null) return -1;
                var arr = m.Invoke(inst, null) as Array;
                return arr?.Length ?? -1;
            }
            catch { return -1; }
        }

        private static int PlayerHealth()
        {
            try
            {
                var inst = Singleton("Combat.CharacterPlayer");
                if (inst == null) return -1;
                var m = FindMethod(inst.GetType(), "GetHealthPoint", 0);
                if (m == null) return -1;
                return Convert.ToInt32(m.Invoke(inst, null));
            }
            catch { return -1; }
        }

        /// <summary>
        /// 敌人血量，**按战斗内稳定编号排序**后再拼成字符串。
        /// 排序是必须的：集合顺序在两端不保证一致，不排序就会假报警。
        /// </summary>
        private static string EnemyHealths()
        {
            try
            {
                var em = Singleton("Combat.EnemyManager");
                if (em == null) return "?";

                var getAll = FindMethod(em.GetType(), "GetAllEnemy", 0);
                var list = getAll?.Invoke(em, null) as IEnumerable;
                if (list == null) return "?";

                var pairs = new List<KeyValuePair<int, int>>();
                foreach (var enemy in list)
                {
                    if (enemy == null) continue;
                    int id = EnemyId(enemy);
                    int hp = EnemyHp(enemy);
                    pairs.Add(new KeyValuePair<int, int>(id, hp));
                }
                pairs.Sort((a, b) => a.Key.CompareTo(b.Key));

                var sb = new StringBuilder(32);
                for (int i = 0; i < pairs.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(pairs[i].Value);
                }
                return pairs.Count == 0 ? "-" : sb.ToString();
            }
            catch { return "?"; }
        }

        private static int EnemyHp(object enemy)
        {
            try
            {
                var m = FindMethod(enemy.GetType(), "GetHealthPoint", 0);
                if (m == null) return -1;
                return Convert.ToInt32(m.Invoke(enemy, null));
            }
            catch { return -1; }
        }

        /// <summary>
        /// 这只怪这回合的威胁估值（初版）：统计 enemyIntentions 中攻击意图的预计伤害。
        /// 只看直接攻击（ EnemyIntentionAttack / SpecialAttack 的 rNumbers[0] 数值）。
        /// </summary>
        private static int EnemyThreat(object enemy)
        {
            try
            {
                var intents = enemy.GetType().GetField("enemyIntentions",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(enemy) as IList;
                if (intents == null) return 0;
                int total = 0;
                foreach (var it in intents)
                {
                    if (it == null) continue;
                    string tn = it.GetType().Name;
                    if (tn.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var rns = it.GetType().GetField("rNumbers",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(it) as IList;
                    if (rns == null) continue;
                    foreach (var rn in rns)
                    {
                        if (rn == null) continue;
                        var m = rn.GetType().GetMethod("GetCollapsedNumber",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                            new[] { typeof(bool) }, null);
                        if (m != null && m.Invoke(rn, new object[] { true }) is int v) total += v;
                    }
                }
                return total;
            }
            catch { return 0; }
        }

        private static int EnemyId(object enemy)
        {
            try
            {
                // GetEnemyBattleUniqueID() —— 跨机稳定；GetInstanceID() 跨机毫无意义
                var m = FindMethod(enemy.GetType(), "GetEnemyBattleUniqueID", 0);
                if (m == null) return int.MaxValue;      // 拿不到就排到最后，不冒充 0
                return Convert.ToInt32(m.Invoke(enemy, null));
            }
            catch { return int.MaxValue; }
        }

        // ── 发 / 收 ───────────────────────────────────────────────

        /// <summary>按一下：把本机摘要打日志并发给同伴。没有会话时只打日志。</summary>
        internal static void Run()
        {
            var log = DiceCoopPlugin.Log;
            string me = Digest();
            log?.LogInfo($"[Coop][自检] 本机 {me}");

            var rt = DiceCoopPlugin.Runtime;
            if (rt?.Session == null)
            {
                log?.LogInfo("[Coop][自检] 还没有联机会话 —— 只算了本机这一份，没法比对");
                return;
            }

            try
            {
                rt.Session.SendChat(Prefix + me);
                log?.LogInfo("[Coop][自检] 已发给同伴，等对方那一份回来就会输出比对结果");
            }
            catch (Exception ex)
            {
                log?.LogWarning("[Coop][自检] 发送失败：" + ex.Message);
            }
        }

        /// <summary>收到聊天消息。以自检前缀开头的就比对，否则原样当普通聊天处理。</summary>
        internal static void OnChat(PeerId peer, string text)
        {
            var log = DiceCoopPlugin.Log;
            if (string.IsNullOrEmpty(text)) return;

            if (!text.StartsWith(Prefix, StringComparison.Ordinal))
            {
                log?.LogInfo($"[Coop][聊天] {peer}: {text}");
                return;
            }

            string theirs = text.Substring(Prefix.Length);
            string mine = Digest();

            log?.LogInfo($"[Coop][自检] 同伴 {peer} {theirs}");
            log?.LogInfo($"[Coop][自检] 本机 {mine}");

            Compare(log, mine, theirs);
        }

        private static void Compare(ManualLogSource log, string mine, string theirs)
        {
            var a = Split(mine);
            var b = Split(theirs);

            var bad = new List<string>();
            foreach (var f in Fields)
            {
                string va, vb;
                a.TryGetValue(f, out va);
                b.TryGetValue(f, out vb);
                if (va == vb) continue;
                bad.Add($"{f}: 本机 {va ?? "（缺）"} ≠ 同伴 {vb ?? "（缺）"}");
            }

            if (bad.Count == 0)
            {
                log?.LogInfo("[Coop][自检] ✅ 一致 —— 手牌 / 法力 / 弃牌堆 / 牌库 / 血量 / 敌人血量 全部对得上");
                return;
            }

            log?.LogWarning($"[Coop][自检] ❌ 有 {bad.Count} 项不一致：");
            foreach (var line in bad) log?.LogWarning("[Coop][自检]    " + line);
            log?.LogWarning("[Coop][自检]    两端从这里开始分叉，之后的所有动作都不可信。");
        }

        private static Dictionary<string, string> Split(string digest)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(digest)) return map;
            foreach (var part in digest.Split('|'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                map[part.Substring(0, eq)] = part.Substring(eq + 1);
            }
            return map;
        }

        // ── 自动出牌（人不碰鼠标也能验证同步）─────────────────────

        /// <summary>
        /// 用**游戏自己的入口** <c>CardManager.TryToUseCard(CardBase)</c> 打出第一张打得出的牌。
        ///
        /// 刻意不做任何自己的判定：那个方法内部已经处理了
        /// 「这张牌在不在手牌里 / 付不付得起 / 有没有目标 / 忙不忙」，
        /// 我们再判一遍只会判错。成不成看它的返回值。
        /// </summary>
        internal static bool PlayOneCard()
        {
            var log = DiceCoopPlugin.Log;
            try
            {
                var cm = Singleton("Combat.CardManager");
                if (cm == null) { log?.LogWarning("[Coop][自测] 拿不到 CardManager.Instance"); return false; }

                var getAll = FindMethod(cm.GetType(), "GetAllPlayerCards", 0);
                var tryUse = FindMethod(cm.GetType(), "TryToUseCard", 1);
                if (tryUse == null) { log?.LogWarning("[Coop][自测] 找不到 TryToUseCard"); return false; }

                // 只遍历真正的手牌，不要把抽牌堆/弃牌堆/牌库里的牌拿去 TryToUseCard。
                // 游戏本体的 CardManager.cardHand 是公开字段；拿不到时再退回 GetAllPlayerCards。
                IList handList = null;
                try
                {
                    var handField = cm.GetType().GetField("cardHand",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    handList = handField?.GetValue(cm) as IList;
                }
                catch { }

                IEnumerable cards = (IEnumerable)handList;
                if (cards == null) cards = getAll?.Invoke(cm, null) as Array;
                if (cards == null) { log?.LogInfo("[Coop][自测] 手牌是空的，没牌可打"); return false; }

                // 普通攻击/技能牌：TryToUseCard 要求先设置目标敌人，否则一律返回 false。
                object targetEnemy = null;
                object targetHighEnemy = null;
                try
                {
                    var em = Singleton("Combat.EnemyManager");
                    var getAllEnemy = em == null ? null : FindMethod(em.GetType(), "GetAllEnemy", 0);
                    var enemies = getAllEnemy?.Invoke(em, null) as IList;
                    if (enemies != null)
                    {
                        int lowHp = int.MaxValue, highHp = -1;
                        foreach (var e in enemies)
                        {
                            if (e == null) continue;
                            int hp = EnemyHp(e);
                            if (hp > 0 && hp < lowHp) { lowHp = hp; targetEnemy = e; }
                            if (hp > highHp) { highHp = hp; targetHighEnemy = e; }
                        }
                    }
                }
                catch { }

                int tried = 0;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var candidates = new List<CardCandidate>();
                int order = 0;
                foreach (var card in cards)
                {
                    if (card == null) continue;
                    string soName = CastSync.SoName(card);
                    string cardName = CastSync.CardName(card);
                    bool needsTarget = false;
                    bool canPay = true;
                    int cost = 0;
                    object chosenTarget = null;
                    try
                    {
                        var needsTargetM = card.GetType().GetMethod("IsCardHasTargetOpponent", Any);
                        bool isTargeted = needsTargetM?.Invoke(card, null) is bool need && need;
                        if (isTargeted)
                        {
                            needsTarget = true;
                            chosenTarget = targetEnemy;
                            if (chosenTarget == null)
                            {
                                log?.LogInfo("[Coop][自测] 需要目标的牌没有选中敌人，跳过");
                                continue;
                            }
                        }

                        // 检查当前法力能否支付；不改状态，也不弹 helper。
                        var check = card.GetType().GetMethod("CheckCanBePlayed", Any, null,
                            new[] { typeof(bool) }, null);
                        if (check != null)
                        {
                            var payment = check.Invoke(card, new object[] { false });
                            var can = payment?.GetType().GetProperty("CanBePaid")?.GetValue(payment)
                                      ?? payment?.GetType().GetField("CanBePaid")?.GetValue(payment);
                            if (can is bool b) canPay = b;
                        }
                        var costM = card.GetType().GetMethod("GetCostManaColorEArray", Any, null,
                            Type.EmptyTypes, null);
                        cost = (costM?.Invoke(card, null) as Array)?.Length ?? 0;
                    }
                    catch (Exception ex)
                    {
                        log?.LogInfo("[Coop][自测] 评估目标/费用失败，跳过这张牌：" + ex.Message);
                        continue;
                    }

                    if (!canPay) continue;
                    bool isTheOneDice = string.Equals(soName, "Card_Dice", StringComparison.OrdinalIgnoreCase);
                    if (isTheOneDice)
                    {
                        if (targetHighEnemy == null) continue;
                        // 至尊骰把目标血量改成一个较小数字；只在敌人确实会被削血时用，目标选血最多的。
                        if (EnemyHp(targetHighEnemy) <= 4) continue;
                        // 至尊骰本身是任意选数牌，不依赖普通目标；保留普通目标字段为 null。
                    }

                    // 出牌枚举**不把至尊骰放进普通牌的最优解评分**：骰子的选数分支属于另一类决策，
                    // 这里先把它标记成单独的“工具牌”，由 TryUseUtilityDice 在合适时机单独使用；
                    // 普通牌用真实伤害预览估值，避免“每回合固定先甩骰子”。
                    if (isTheOneDice) continue;
                    int damage = CardDamageEstimate(card);
                    int score = damage * 10 + (needsTarget ? 60 : 50) - cost * 10;
                    candidates.Add(new CardCandidate
                    {
                        Card = card, Name = cardName, SoName = soName, Score = score,
                        NeedsTarget = needsTarget, Target = chosenTarget, Cost = cost, Order = order++
                    });
                }

                // 评分最高的先试；一张不行再试下一张。
                candidates.Sort((a, b) =>
                {
                    int byScore = b.Score.CompareTo(a.Score);
                    return byScore != 0 ? byScore : a.Order.CompareTo(b.Order);
                });

                foreach (var candidate in candidates)
                {
                    try
                    {
                        if (candidate.NeedsTarget)
                        {
                            var setTarget = candidate.Card.GetType().GetMethod("SetCardTargetCharacter", Any);
                            setTarget?.Invoke(candidate.Card, new[] { candidate.Target });
                        }
                        bool ok;
                        tried++;
                        try { ok = (bool)tryUse.Invoke(cm, new[] { candidate.Card }); }
                        catch (Exception ex)
                        {
                            log?.LogWarning($"[Coop][自测] TryToUseCard 抛异常：{ex.Message}");
                            continue;
                        }
                        if (ok)
                        {
                            log?.LogInfo($"[Coop][自测] 决策出牌：{candidate.Name}（费用 {candidate.Cost}，评分 {candidate.Score}，" +
                                         $"{(candidate.NeedsTarget ? "选目标" : "无目标")}；第 {tried} 张候选）");
                            return true;
                        }
                    }
                    catch (Exception ex)
                    {
                        log?.LogWarning($"[Coop][自测] 出牌候选 {candidate.Name} 失败：{ex.Message}");
                    }
                }

                log?.LogInfo($"[Coop][自测] 试了 {tried} 张，一张都打不出来（手牌都不合法或命令正忙）");
                return false;
            }
            catch (Exception ex)
            {
                log?.LogError("[Coop][自测] 自动出牌失败：" + ex);
                return false;
            }
        }

        /// <summary>
        /// 用游戏自己的伤害预览估算一张牌能打出的伤害（不结算、不改状态）。
        /// 拿不到预览数据的牌给一个小的保底分，仍然可以出。
        /// </summary>
        private static int CardDamageEstimate(object card)
        {
            try
            {
                var m = card.GetType().GetMethod("GetCardDamageDamagePreviewPackage",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var pkg = m?.Invoke(card, null);
                if (pkg == null) return 0;
                int total = 0;
                var maxList = pkg.GetType().GetField("MaxDamagePreviews")?.GetValue(pkg) as IList;
                if (maxList != null)
                {
                    foreach (var p in maxList)
                    {
                        if (p == null) continue;
                        var v = p.GetType().GetField("MaxDamage")?.GetValue(p);
                        if (v is int d) total += d;
                    }
                }
                return total;
            }
            catch { return 0; }
        }

        // ── 出牌 + 能量转换的联合规划（回合内小搜索） ──────────────
        // 状态 = 手牌集合 + 当前法力颜色多重集；动作 = 打出一张可支付的牌、或把一张手牌
        // 转成它能提供的颜色（消耗一枚虚空法力）；目标 = 整回合总收益最大。
        // 至尊骰不进入普通牌枚举（由 TryPlayUtilityDice 单独处理）。
        private const int PlanNodeBudget = 20000;


        private sealed class PlanCard
        {
            public object Card;
            public string Name;
            public bool NeedsTarget;
            public int Damage;
            public int Block;
            public int Heal;
            public bool IsDefensive;
            public bool IsPower;
            public int Value;
            public bool IsDice;
            public int[][] CostColors;
            public int[] ConvertColors;
            // 职业机制（来自游戏百科原文）：
            public bool Wild;          // 狂野：能量不足也能打出；透支=费用×WildRule 点伤害
            public bool Exert;         // 耗竭：结算后本场移除（一场一次）
            public bool Keep;          // 保留：回合结束留在手中
            public bool Summon;        // 召唤：生成召唤物（持续收益）
            public bool Vengeance;     // 复仇：负伤≥阈值时额外效果
            public int VengeanceNeed;
            public bool Loaded;        // 装载：弹药机制
            public bool Construct;     // 建造：相邻手牌推进度
            public int StandardCost;   // 费用点数（狂野透支用）
            public int Ammo = -1;          // 装载：剩余弹药
            public int ConstructCount = -1;// 建造：当前进度
            public int ConstructNeed = -1; // 建造：阈值
            // 颜色机制（见游戏反编译源码；百科只给颜色口号，实际规则以代码为准）：
            public int[] CardColors;       // 此牌自身的颜色（ColorE: 0红 1绿 2蓝 3紫 4虚空 5黑）
            public int Recover;            // EffectRecover：降低负伤（不是回血）；只有带红球进本局才有负伤
            public bool IsFlow;            // 流转：上一张打出的牌与此牌颜色完全不重叠才触发
            public bool IsRainbow;         // 虹彩：能量池不同有色魔力≥N（虚空不算）才触发
            public int RainbowNeed;
            public bool IsResonance;       // 共鸣：手里每张牌都与此牌有共同颜色才触发
            public bool ResonanceOk;
            public bool IsStorm;           // 风暴：能量池里能凑出几套 ManaString 就复制几次
            public string StormMana;
            public bool IsReload;          // 重新装弹形态：打出它是装填弹药（装载牌打空后变成它）
            public bool IsVirtue;          // 美德：被转换成能量时返 1 虚空并抽 1 张
            public int ColorMask;          // 牌面颜色的位掩码（按 ColorE 位：红1 绿2 蓝4 紫8 虚空16 黑32）
            public int SummonLife;         // Summon 关键词的 RNumber：召唤物初始生命
            public int ReloadAmmo;         // Reload 关键词的 RNumber：打出后装填的弹药数
            public int FlowBonus;          // 流转触发时的额外效果估值
            public int ResonanceBonus;     // 共鸣触发时的额外效果估值
            public int RainbowBonus;       // 虹彩触发时的额外效果估值
        }

        // 读当前真实手牌/能量并解析成 PlanCard（出牌规划与骰子选数的真实推演共用）。
        private static List<PlanCard> BuildCurrentCards(out int[] energy, out object cmOut)
        {
            energy = new int[6];
            cmOut = null;
            try
            {
                cmOut = Singleton("Combat.CardManager");
                var cm = cmOut;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                if (cm == null) return null;
                var hand = cm.GetType().GetField("cardHand", Any)?.GetValue(cm) as IList;
                if (hand == null || hand.Count == 0) return null;
                var mm = Singleton("Combat.ManaManager");
                var mc = Singleton("Combat.ManaConverter");
                if (mm == null || mc == null) return null;
                var mcType = mc.GetType();

                energy = new int[6];
                var manaArr = mm.GetType().GetMethod("GetManaArray", Any, null, Type.EmptyTypes, null)?.Invoke(mm, null) as Array;
                if (manaArr != null)
                {
                    foreach (var mana in manaArr)
                    {
                        if (mana == null) continue;
                        var occupied = mana.GetType().GetMethod("GetIsOccupied", Any, null, Type.EmptyTypes, null)?.Invoke(mana, null);
                        if (occupied is bool oc && oc) continue;
                        var col = mana.GetType().GetField("manaColor", Any)?.GetValue(mana);
                        if (col == null) continue;
                        int c = Convert.ToInt32(col);
                        if (c >= 0 && c < 6) energy[c]++;
                    }
                }

                var cards = new List<PlanCard>();
                foreach (var card in hand)
                {
                    if (card == null) continue;
                    var soName = CastSync.SoName(card);
                    var pc = new PlanCard
                    {
                        Card = card, Name = CastSync.CardName(card),
                        IsDice = string.Equals(soName, "Card_Dice", StringComparison.OrdinalIgnoreCase)
                    };
                    try
                    {
                        var t = card.GetType();
                        var needsTargetM = t.GetMethod("IsCardHasTargetOpponent", Any);
                        pc.NeedsTarget = needsTargetM?.Invoke(card, null) is bool nt && nt;
                        pc.Damage = CardDamageEstimate(card);
                        // 读卡牌效果列表：格挡值（EffectBlock.rNumbers[0]）与治疗/能力牌标记。
                        try
                        {
                            var effects = t.GetMethod("GetEffectsList", Any, null, Type.EmptyTypes, null)?.Invoke(card, null) as IList;
                            if (effects != null)
                            {
                                foreach (var ef in effects)
                                {
                                    if (ef == null) continue;
                                    string en = ef.GetType().Name;
                                    if (en.IndexOf("EffectBlock", StringComparison.Ordinal) >= 0)
                                    {
                                        var rns = ef.GetType().GetField("rNumbers",
                                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ef) as IList;
                                        if (rns != null)
                                            foreach (var rn in rns)
                                            {
                                                if (rn == null) continue;
                                                var gm = rn.GetType().GetMethod("GetCollapsedNumber", Any, null,
                                                    new[] { typeof(bool) }, null);
                                                if (gm != null && gm.Invoke(rn, new object[] { true }) is int bv) pc.Block += bv;
                                            }
                                        pc.IsDefensive = true;
                                    }
                                    else if (en.IndexOf("EffectHeal", StringComparison.Ordinal) >= 0)
                                    {
                                        var rns = ef.GetType().GetField("rNumbers",
                                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ef) as IList;
                                        if (rns != null)
                                            foreach (var rn in rns)
                                            {
                                                if (rn == null) continue;
                                                var gm = rn.GetType().GetMethod("GetCollapsedNumber", Any, null,
                                                    new[] { typeof(bool) }, null);
                                                if (gm != null && gm.Invoke(rn, new object[] { true }) is int hv) pc.Heal += hv;
                                            }
                                    }
                                    else if (en.IndexOf("EffectRecover", StringComparison.Ordinal) >= 0)
                                    {
                                        // EffectRecover → CharacterPlayer.TakeRecover → 只降低负伤（Injure），不会回血。
                                        // 红球（红色能量球）在战役颜色里才会启用负伤机制。
                                        var rns = ef.GetType().GetField("rNumbers",
                                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ef) as IList;
                                        if (rns != null)
                                            foreach (var rn in rns)
                                            {
                                                if (rn == null) continue;
                                                var gm = rn.GetType().GetMethod("GetCollapsedNumber", Any, null,
                                                    new[] { typeof(bool) }, null);
                                                if (gm != null && gm.Invoke(rn, new object[] { true }) is int rv) pc.Recover += rv;
                                            }
                                    }
                                    else if (en.IndexOf("EffectApplyAbility", StringComparison.Ordinal) >= 0 ||
                                             en.IndexOf("EffectApplyPrimAbility", StringComparison.Ordinal) >= 0 ||
                                             en.IndexOf("EffectApplyUtilAbility", StringComparison.Ordinal) >= 0)
                                    {
                                        pc.IsPower = true;
                                    }
                                }
                            }
                        }
                        catch { }
                        var costs = t.GetMethod("GetCostManaColorEArray", Any, null, Type.EmptyTypes, null)?.Invoke(card, null) as Array;
                        var costList = new List<int[]>();
                        if (costs != null)
                        {
                            foreach (var core in costs)
                            {
                                var cols = core?.GetType().GetMethod("GetColorEs", Any, null, Type.EmptyTypes, null)?.Invoke(core, null) as Array;
                                if (cols == null) { costList.Add(new int[0]); continue; }
                                var arr = new int[cols.Length];
                                for (int k = 0; k < cols.Length; k++)
                                    arr[k] = cols.GetValue(k) == null ? -1 : Convert.ToInt32(cols.GetValue(k));
                                costList.Add(arr);
                            }
                        }
                        pc.CostColors = costList.ToArray();
                        pc.StandardCost = costList.Count;
                        // 颜色机制读的是 CardBase.GetCardColoEs()（真实牌面颜色，已按降序排序）：
                        // ColorE: Red=0, Green=1, Blue=2, Purple=3, Void=4, Black=5。
                        try
                        {
                            var cols = t.GetMethod("GetCardColoEs", Any, null, Type.EmptyTypes, null)?.Invoke(card, null) as Array;
                            if (cols != null)
                            {
                                pc.CardColors = new int[cols.Length];
                                for (int k = 0; k < cols.Length; k++)
                                    pc.CardColors[k] = cols.GetValue(k) == null ? -1 : Convert.ToInt32(cols.GetValue(k));
                            }
                        }
                        catch { }
                        // 职业机制关键词（来自 CardBase.CardKeywords 列表）
                        try
                        {
                            var kws = t.GetField("CardKeywords", Any)?.GetValue(card) as IList;
                            if (kws != null)
                            {
                                foreach (var kw in kws)
                                {
                                    if (kw == null) continue;
                                    var kname = kw.GetType().GetField("KeywordName", Any)?.GetValue(kw) as string ?? "";
                                    switch (kname)
                                    {
                                        case "Wild": pc.Wild = true; break;
                                        case "Exert": pc.Exert = true; break;
                                        case "Keep": pc.Keep = true; break;
                                        case "Summon":
                                            pc.Summon = true;
                                            try
                                            {
                                                var sr = kw.GetType().GetField("RNumber", Any)?.GetValue(kw);
                                                var sg = sr?.GetType().GetMethod("GetCollapsedNumber", Any, null,
                                                    new[] { typeof(bool) }, null);
                                                if (sg != null && sg.Invoke(sr, new object[] { true }) is int slife) pc.SummonLife = slife;
                                            }
                                            catch { }
                                            break;
                                        case "Flow":
                                            pc.IsFlow = true;
                                            break;
                                        case "Resonance":
                                            pc.IsResonance = true;
                                            break;
                                        case "Storm":
                                            pc.IsStorm = true;
                                            pc.StormMana = kw.GetType().GetField("ManaString", Any)?.GetValue(kw) as string ?? "";
                                            break;
                                        case "Rainbow":
                                            pc.IsRainbow = true;
                                            try
                                            {
                                                var rr = kw.GetType().GetField("RNumber", Any)?.GetValue(kw);
                                                var rg = rr?.GetType().GetMethod("GetCollapsedNumber", Any, null,
                                                    new[] { typeof(bool) }, null);
                                                if (rg != null && rg.Invoke(rr, new object[] { true }) is int rneed) pc.RainbowNeed = rneed;
                                            }
                                            catch { }
                                            break;
                                        case "Reload":
                                            pc.IsReload = true;
                                            try
                                            {
                                                var rr = kw.GetType().GetField("RNumber", Any)?.GetValue(kw);
                                                var rg = rr?.GetType().GetMethod("GetCollapsedNumber", Any, null,
                                                    new[] { typeof(bool) }, null);
                                                if (rg != null && rg.Invoke(rr, new object[] { true }) is int rnum) pc.ReloadAmmo = rnum;
                                            }
                                            catch { }
                                            break;
                                        case "Virtue": pc.IsVirtue = true; break;
                                        case "Loaded":
                                            pc.Loaded = true;
                                            // 弹药 = Loaded 关键词 RNumber.GetStableIntNumber()（每次打出 −1，用尽变未装弹牌）
                                            try
                                            {
                                                var lr = kw.GetType().GetField("RNumber", Any)?.GetValue(kw);
                                                var lg = lr?.GetType().GetMethod("GetStableIntNumber", Any, null, Type.EmptyTypes, null);
                                                if (lg != null && lg.Invoke(lr, null) is int ammo) pc.Ammo = ammo;
                                            }
                                            catch { }
                                            break;
                                        case "Construct":
                                            pc.Construct = true;
                                            // 建造进度 _constructCount / 阈值 = RNumber.GetCollapsedNumber()
                                            try
                                            {
                                                var cf = kw.GetType().GetField("_constructCount", Any);
                                                if (cf?.GetValue(kw) is int cc) pc.ConstructCount = cc;
                                                var cr = kw.GetType().GetField("RNumber", Any)?.GetValue(kw);
                                                var cg = cr?.GetType().GetMethod("GetCollapsedNumber", Any, null,
                                                    new[] { typeof(bool) }, null);
                                                if (cg != null && cg.Invoke(cr, new object[] { true }) is int need)
                                                    pc.ConstructNeed = need;
                                            }
                                            catch { }
                                            break;
                                        case "Vengeance":
                                            pc.Vengeance = true;
                                            try
                                            {
                                                var kr = kw.GetType().GetField("RNumber", Any)?.GetValue(kw);
                                                var kgm = kr?.GetType().GetMethod("GetCollapsedNumber", Any, null,
                                                    new[] { typeof(bool) }, null);
                                                if (kgm != null && kgm.Invoke(kr, new object[] { true }) is int need)
                                                    pc.VengeanceNeed = need;
                                            }
                                            catch { }
                                            break;
                                    }
                                }
                            }
                        }
                        catch { }
                        if (!pc.IsDice)
                        {
                            var canConvertRes = mcType.GetMethod("CanCardBeConvertedIntoMana", Any)?.Invoke(mc, new object[] { card, false });
                            bool canConvert = canConvertRes?.GetType().GetField("Item1")?.GetValue(canConvertRes) is bool b && b;
                            if (canConvert)
                            {
                                var pcols = mcType.GetMethod("GetPossibleColorEs", Any)?.Invoke(mc, new object[] { card }) as Array;
                                if (pcols != null && pcols.Length > 0)
                                {
                                    var arr = new int[pcols.Length];
                                    for (int k = 0; k < pcols.Length; k++)
                                        arr[k] = pcols.GetValue(k) == null ? -1 : Convert.ToInt32(pcols.GetValue(k));
                                    pc.ConvertColors = arr;
                                }
                            }
                        }
                    }
                    catch { }
                    cards.Add(pc);
                }
                return cards;
            }
            catch { return null; }
        }

        internal static bool PlanAndAct()
        {
            var log = DiceCoopPlugin.Log;
            try
            {
                int[] energy; object cm;
                var cards = BuildCurrentCards(out energy, out cm);
                if (cards == null || cards.Count == 0) return false;
                return PlanAndActByOutcome(log, cm, cards, energy);
            }
            catch (Exception ex)
            {
                log?.LogWarning("[Coop][自驾] 回合规划失败：" + ex.Message);
                return false;
            }
        }

        private static bool CanPayCost(int[] energy, int[][] costs, out int[] after)
        {
            after = (int[])energy.Clone();
            if (costs == null || costs.Length == 0) return true;
            return PayRec(after, costs, 0);
        }

        private static bool PayRec(int[] en, int[][] costs, int idx)
        {
            if (idx >= costs.Length) return true;
            var choices = costs[idx];
            if (choices == null || choices.Length == 0) return PayRec(en, costs, idx + 1);
            for (int k = 0; k < choices.Length; k++)
            {
                int c = choices[k];
                if (c < 0 || c >= 6) continue;
                if (en[c] <= 0) continue;
                en[c]--;
                if (PayRec(en, costs, idx + 1)) return true;
                en[c]++;
            }
            return false;
        }

        private static string ColorName(int c)
        {
            switch (c)
            {
                case 0: return "红色";
                case 1: return "绿色";
                case 2: return "蓝色";
                case 3: return "紫色";
                case 4: return "虚空";
                case 5: return "黑色";
                default: return "?";
            }
        }

        private sealed class CardCandidate
        {
            public object Card;
            public string Name;
            public string SoName;
            public int Score;
            public bool NeedsTarget;
            public object Target;
            public int Cost;
            public int Order;
        }

        /// <summary>
        /// 给自动玩家的牌序决策用的极简牌质分：稀有度为主，费用为辅，至尊骰保留。
        /// 不是完美价值模型，但至少不再按场景顺序选第一张。
        /// </summary>
        internal static int CardQuality(object card)
        {
            try
            {
                int rarity = 0;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var info = card.GetType().GetMethod("GetCardCoreInfo", Any, null, Type.EmptyTypes, null)?.Invoke(card, null);
                var rv = info?.GetType().GetField("Rarity")?.GetValue(info);
                if (rv != null) rarity = Convert.ToInt32(rv);
                var cost = (card.GetType().GetMethod("GetCostManaColorEArray", Any, null, Type.EmptyTypes, null)
                    ?.Invoke(card, null) as Array)?.Length ?? 0;
                int q = rarity * 100 + cost * 10;
                if (string.Equals(CastSync.SoName(card), "Card_Dice", StringComparison.OrdinalIgnoreCase))
                    q += 1000;
                return q;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 当前整副牌的牌质均分（买卡时用来判断“这张牌是否比现有牌组更好”）。
        /// 取不到牌组时返回 -1，调用方据此不拦截购买。
        /// </summary>
        internal static int DeckAverageQuality()
        {
            try
            {
                var cm = Singleton("Combat.CardManager");
                var getAll = cm?.GetType().GetMethod("GetAllPlayerCards",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                var arr = getAll?.Invoke(cm, null) as Array;
                if (arr == null || arr.Length == 0) return -1;
                int sum = 0, n = 0;
                foreach (var c in arr)
                {
                    if (c == null) continue;
                    sum += CardQuality(c); n++;
                }
                return n > 0 ? sum / n : -1;
            }
            catch { return -1; }
        }

        // ── 反射小工具 ────────────────────────────────────────────

        private static object Singleton(string fullName)
        {
            try
            {
                var t = FindType(fullName);
                if (t == null) return null;
                var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                if (p != null) return p.GetValue(null);
                var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                return f?.GetValue(null);
            }
            catch { return null; }
        }

        private static Type FindType(string fullName)
        {
            var t = StaticReferences.CommandCastCardType;
            var asm = t?.Assembly;
            if (asm != null)
            {
                var found = asm.GetType(fullName, false);
                if (found != null) return found;
            }
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { var x = a.GetType(fullName, false); if (x != null) return x; }
                catch { }
            }
            return null;
        }

        private static MethodInfo FindMethod(Type type, string name, int paramCount)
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
    }
}
