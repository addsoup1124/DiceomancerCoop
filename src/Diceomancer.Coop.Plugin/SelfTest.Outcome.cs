// Round 14: 真实数值结算推演规划器。
// 原则：机制知识只做状态转移预测（真实伤害/格挡/治疗/负伤、狂野自伤、回合末负伤结算、敌人意图数值）；
// 动作好坏由真实局面量比较得出，不使用伤害×10/格挡×8/难度权重等任意汇率。
// 当前比较顺序（真实量，非虚构分）：获胜 > 存活 > 剩余 HP > 负伤 > 敌方剩余总 HP；完全相等时偏好本回合多打出牌（不使用虚拟分）。
// 已知限制：不建模抽牌/能力/特殊效果/召唤物/建造/后续回合；敌方威胁按攻击意图数值，未建模易伤/减伤；同一回合内暂时只看一回合终局。
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;

namespace Diceomancer.Coop.Plugin
{
    internal static partial class SelfTest
    {
        private const BindingFlags OutcomeAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags OutcomeStaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        private sealed class PlanEffect
        {
            public int Kind;     // 0 伤害, 1 格挡, 2 治疗, 3 降低负伤
            public int Target;   // EffectTargetEnum: 0 Self,1 TargetOpponent,2 AllOpponents,3 All,4 RandomOpponent
            public int Amount;
        }

        private struct OutcomeDecision
        {
            public int Kind;     // 0 结束回合, 1 正常出牌, 2 转换能量, 3 狂野透支出牌
            public int Index;
            public int Target;
            public int Color;
            public OutcomeDecision(int kind, int index, int target, int color)
            { Kind = kind; Index = index; Target = target; Color = color; }
        }

        private struct Outcome
        {
            public bool Win;           // 本回合出完后全部敌人归零
            public bool Alive;         // 敌方回合之后自己仍 >0 HP
            public int HpAfter;
            public int InjureAfter;
            public int EnemyHpAfter;
            public int Plays;
            public bool HasAction;
            public OutcomeDecision First;
        }

        private sealed class PlanState
        {
            public int[] En;
            public int[] Ehps;
            public int Hp;
            public int Injure;
            public int Block;
            public int LastMask;
        }

        private sealed class OutcomeSearch
        {
            public List<PlanCard> Cards;
            public int Count;
            public int EnemyCount;
            public int MaxHp;
            public bool RedActive;
            public int WildRule;
            public int[] BaseThreat;
            public List<List<PlanEffect>> BaseFx;
            public List<List<PlanEffect>> FlowFx;
            public List<List<PlanEffect>> RainbowFx;
            public List<List<PlanEffect>> ResonanceFx;
            public List<List<PlanEffect>> VengeanceFx;
            public int Budget;
            public int Nodes;

            public static int ExpectedNumber(object rn)
            {
                try
                {
                    var rangeM = rn.GetType().GetMethod("GetRNumberPossibleRange", OutcomeAny, null, Type.EmptyTypes, null);
                    var range = rangeM?.Invoke(rn, null);
                    if (range != null)
                    {
                        var t = range.GetType();
                        var mn = t.GetField("MinValue", OutcomeAny)?.GetValue(range);
                        var mx = t.GetField("MaxValue", OutcomeAny)?.GetValue(range);
                        if (mn != null && mx != null) return (Convert.ToInt32(mn) + Convert.ToInt32(mx)) / 2;
                    }
                    var gm = rn.GetType().GetMethod("GetCollapsedNumber", OutcomeAny, null, new[] { typeof(bool) }, null);
                    if (gm != null && gm.Invoke(rn, new object[] { true }) is int v) return v;
                }
                catch { }
                return 0;
            }

            public static List<PlanEffect> ReadEffects(IList effectObjs)
            {
                var list = new List<PlanEffect>();
                if (effectObjs == null) return list;
                foreach (var ef in effectObjs)
                {
                    if (ef == null) continue;
                    string en = ef.GetType().Name;
                    int kind;
                    if (en.IndexOf("DealDamage", StringComparison.Ordinal) >= 0) kind = 0;
                    else if (en.IndexOf("EffectBlock", StringComparison.Ordinal) >= 0) kind = 1;
                    else if (en.IndexOf("EffectHeal", StringComparison.Ordinal) >= 0) kind = 2;
                    else if (en.IndexOf("EffectRecover", StringComparison.Ordinal) >= 0) kind = 3;
                    else continue;
                    var rns = ef.GetType().GetField("rNumbers", OutcomeAny)?.GetValue(ef) as IList;
                    if (rns == null || rns.Count == 0 || rns[0] == null) continue;
                    var targetVal = ef.GetType().GetField("effectTargetEnum", OutcomeAny)?.GetValue(ef);
                    int target = targetVal == null ? 1 : Convert.ToInt32(targetVal);
                    int amt = ExpectedNumber(rns[0]);
                    if (amt > 0) list.Add(new PlanEffect { Kind = kind, Target = target, Amount = amt });
                }
                return list;
            }

            public static List<PlanEffect> ReadKeywordEffects(object card, string kwName)
            {
                var none = new List<PlanEffect>();
                try
                {
                    var kws = card.GetType().GetField("CardKeywords", OutcomeAny)?.GetValue(card) as IList;
                    if (kws == null) return none;
                    foreach (var kw in kws)
                    {
                        if (kw == null) continue;
                        var kn = kw.GetType().GetField("KeywordName", OutcomeAny)?.GetValue(kw) as string;
                        if (!string.Equals(kn, kwName, StringComparison.Ordinal)) continue;
                        var eff = kw.GetType().GetField("EffectBases", OutcomeAny)?.GetValue(kw) as IList;
                        if (eff == null) return none;
                        var raw = new List<object>();
                        foreach (var e in eff) raw.Add(e);
                        return ReadEffects(raw);
                    }
                }
                catch { }
                return none;
            }

            public OutcomeSearch(List<PlanCard> cards, int maxHp, bool redActive, int wildRule, int[] baseThreat)
            {
                Cards = cards;
                Count = cards.Count;
                EnemyCount = baseThreat.Length;
                MaxHp = maxHp;
                RedActive = redActive;
                WildRule = wildRule;
                BaseThreat = baseThreat;
                BaseFx = new List<List<PlanEffect>>(Count);
                FlowFx = new List<List<PlanEffect>>(Count);
                RainbowFx = new List<List<PlanEffect>>(Count);
                ResonanceFx = new List<List<PlanEffect>>(Count);
                VengeanceFx = new List<List<PlanEffect>>(Count);
                for (int i = 0; i < Count; i++)
                {
                    var card = cards[i].Card;
                    List<PlanEffect> baseFx = new List<PlanEffect>();
                    FlowFx.Add(null); RainbowFx.Add(null); ResonanceFx.Add(null); VengeanceFx.Add(null);
                    if (card == null) { BaseFx.Add(baseFx); continue; }
                    try
                    {
                        var effs = card.GetType().GetMethod("GetEffectsList", OutcomeAny, null, Type.EmptyTypes, null)?.Invoke(card, null) as IList;
                        if (effs != null) baseFx = ReadEffects(effs);
                    }
                    catch { }
                    BaseFx.Add(baseFx);
                    var fx = ReadKeywordEffects(card, "Flow"); if (fx.Count > 0) FlowFx[i] = fx;
                    fx = ReadKeywordEffects(card, "Rainbow"); if (fx.Count > 0) RainbowFx[i] = fx;
                    fx = ReadKeywordEffects(card, "Resonance"); if (fx.Count > 0) ResonanceFx[i] = fx;
                    fx = ReadKeywordEffects(card, "Vengeance"); if (fx.Count > 0) VengeanceFx[i] = fx;
                }
            }

            private void ApplyEffects(List<PlanEffect> fx, int[] ehp, ref int hp, ref int injure, ref int block, int targetIdx)
            {
                if (fx == null) return;
                foreach (var e in fx)
                {
                    int amt = e.Amount;
                    if (amt <= 0) continue;
                    switch (e.Kind)
                    {
                        case 0:
                            if (e.Target == 1 || e.Target == 4)
                            {
                                int t = targetIdx;
                                if (e.Target == 4 || t < 0 || t >= ehp.Length || ehp[t] <= 0)
                                {
                                    t = -1; int low = int.MaxValue;
                                    for (int k = 0; k < ehp.Length; k++)
                                        if (ehp[k] > 0 && ehp[k] < low) { low = ehp[k]; t = k; }
                                }
                                if (t >= 0 && t < ehp.Length) ehp[t] = Math.Max(0, ehp[t] - amt);
                            }
                            else if (e.Target == 2 || e.Target == 3)
                            {
                                for (int k = 0; k < ehp.Length; k++)
                                    if (ehp[k] > 0) ehp[k] = Math.Max(0, ehp[k] - amt);
                            }
                            break;
                        case 1: block += amt; break;
                        case 2: hp = Math.Min(MaxHp, hp + amt); break;
                        case 3: injure = Math.Max(0, injure - amt); break;
                    }
                }
            }

            public Outcome EvalEndTurn(int[] ehp, int hp, int injure, int block)
            {
                Outcome o = new Outcome();
                bool any = false;
                for (int k = 0; k < EnemyCount; k++) if (ehp[k] > 0) any = true;
                if (!any)
                {
                    // 敌人已全灭：战斗结束，不再有玩家结束阶段的负伤结算、也不再挨打。
                    o.Win = true; o.Alive = hp > 0; o.HpAfter = hp; o.InjureAfter = injure; o.EnemyHpAfter = 0;
                    return o;
                }
                // ① 玩家结束阶段（EndPhaseStart）：红球启用时负伤先结算——失去等于负伤的 HP，然后负伤 floor(n/2)。
                // 这一步发生在敌人行动之前（CommandEndBattlePhase(Main)→BattlePhase.End→CleanUp→敌人回合）。
                if (RedActive && injure > 0)
                {
                    hp -= injure;
                    injure = injure / 2;
                }
                bool alive = hp > 0;
                // ② 敌方回合：每个存活敌人按本回合意图的攻击数值造成伤害；有格挡先吸收。
                if (alive)
                {
                    int threat = 0;
                    for (int k = 0; k < EnemyCount; k++) if (ehp[k] > 0) threat += BaseThreat[k];
                    int unblocked = Math.Max(0, threat - block);
                    if (RedActive) injure += unblocked; // 红球：本次受到的伤害记入负伤，留到下回合结束结算
                    else hp -= unblocked;
                }
                o.Win = false;
                o.Alive = hp > 0;
                o.HpAfter = hp;
                o.InjureAfter = injure;
                int left = 0;
                for (int k = 0; k < EnemyCount; k++) if (ehp[k] > 0) left += ehp[k];
                o.EnemyHpAfter = left;
                return o;
            }

            // 比较真实结算数值。顺序：胜 > 活 > 敌人剩余总血少（更接近击杀、缩短战斗）> 自己 HP 高 > 负伤低 > 多出牌。
            // 旧顺序把 HP/负伤放在敌血之前，导致带红球时任何狂野自伤都被判“比不出牌差”，整回合直接跳过（用户实测）。
            // 这是透明的优先级比较（不是虚构分）：想知道击杀推进与自损的量化交换，仍需结果数据训练价值。
            public static bool RealBetter(Outcome a, Outcome b)
            {
                if (a.Win != b.Win) return a.Win;
                if (a.Alive != b.Alive) return a.Alive;
                if (a.EnemyHpAfter != b.EnemyHpAfter) return a.EnemyHpAfter < b.EnemyHpAfter;
                if (a.HpAfter != b.HpAfter) return a.HpAfter > b.HpAfter;
                if (a.InjureAfter != b.InjureAfter) return a.InjureAfter < b.InjureAfter;
                if (a.Plays != b.Plays) return a.Plays > b.Plays; // 仅在真实量完全相同、且是多打出的牌（非纯转换）时打破平局
                return false;
            }

            private static int StormSets(string manaString, int[] pool)
            {
                if (string.IsNullOrEmpty(manaString)) return 0;
                int[] need = new int[6];
                foreach (char ch in manaString)
                {
                    switch (ch)
                    {
                        case 'R': need[0]++; break;
                        case 'G': need[1]++; break;
                        case 'B': need[2]++; break;
                        case 'P': need[3]++; break;
                        case 'V': need[4]++; break;
                        case 'K': need[5]++; break;
                    }
                }
                int sets = int.MaxValue, total = 0;
                for (int c = 0; c < 6; c++)
                {
                    if (need[c] <= 0) continue;
                    total += need[c];
                    if (pool[c] / need[c] < sets) sets = pool[c] / need[c];
                }
                return total == 0 ? 0 : sets;
            }

            // handMask 是「此刻仍在手里的牌」位掩码（Search 的 mask 是已用掉的牌）。Resonance 读真实 cardHand：
            // 已打出的牌已离开手牌，不能再参与共振判定；旧实现只跳过 j==i，会把手牌里已打出的牌也算进去。
            private bool ApplyPlay(int i, int targetIdx, PlanState st, bool wild, out int[] after, int handMask)
            {
                after = st.En;
                var pc = Cards[i];
                if (!wild)
                {
                    if (!CanPayCost(st.En, pc.CostColors, out after)) return false;
                }
                else if (!pc.Wild) return false;
                if (wild)
                {
                    // CardPayment.WildPayment：费用点数 × RuleManager("Wild") 的 IndirectDamage 打自己。
                    // 游戏 TakeDamage 先扣格挡，再进 TakeDamageWithoutDefence（红球时记负伤、否则直接掉血）。
                    int selfDmg = pc.StandardCost * WildRule;
                    int absorbed = Math.Min(st.Block, selfDmg);
                    st.Block -= absorbed;
                    selfDmg -= absorbed;
                    if (RedActive) st.Injure += selfDmg; else st.Hp -= selfDmg;
                    after = st.En;
                }
                int copies = 1;
                if (pc.IsStorm && !string.IsNullOrEmpty(pc.StormMana))
                    copies += Math.Max(0, StormSets(pc.StormMana, after));
                bool fireFlow = false, fireRainbow = false, fireResonance = false, fireVengeance = false;
                if (FlowFx[i] != null && st.LastMask != 0 && (pc.ColorMask & st.LastMask) == 0) fireFlow = true;
                if (RainbowFx[i] != null)
                {
                    int distinct = 0;
                    for (int c = 0; c < 6; c++) if (c != 4 && after[c] > 0) distinct++;
                    if (pc.RainbowNeed > 0 && distinct >= pc.RainbowNeed) fireRainbow = true;
                }
                if (ResonanceFx[i] != null)
                {
                    bool ok = true;
                    for (int j = 0; j < Cards.Count; j++)
                    {
                        if (j == i) continue;
                        if ((handMask & (1 << j)) == 0) continue; // 不在手牌（已打出/已转换）
                        if ((Cards[j].ColorMask & pc.ColorMask) == 0) { ok = false; break; }
                    }
                    fireResonance = ok;
                }
                if (VengeanceFx[i] != null && RedActive && st.Injure >= pc.VengeanceNeed) fireVengeance = true;
                var baseFx = BaseFx[i];
                for (int c = 0; c < copies; c++)
                    ApplyEffects(baseFx, st.Ehps, ref st.Hp, ref st.Injure, ref st.Block, targetIdx);
                if (fireFlow) ApplyEffects(FlowFx[i], st.Ehps, ref st.Hp, ref st.Injure, ref st.Block, targetIdx);
                if (fireRainbow) ApplyEffects(RainbowFx[i], st.Ehps, ref st.Hp, ref st.Injure, ref st.Block, targetIdx);
                if (fireResonance) ApplyEffects(ResonanceFx[i], st.Ehps, ref st.Hp, ref st.Injure, ref st.Block, targetIdx);
                if (fireVengeance) ApplyEffects(VengeanceFx[i], st.Ehps, ref st.Hp, ref st.Injure, ref st.Block, targetIdx);
                st.LastMask = pc.ColorMask;
                return true;
            }

            public Outcome Search(int mask, int[] en, int lastMask, int[] ehp, int hp, int injure, int block, int plays, int firstKind, int firstIndex, int firstTarget, int firstColor)
            {
                Outcome best = EvalEndTurn(ehp, hp, injure, block);
                best.Plays = plays;
                best.HasAction = firstKind != 0;
                best.First = new OutcomeDecision(firstKind, firstIndex, firstTarget, firstColor);
                if (Budget-- <= 0) return best;
                Nodes++;
                for (int i = 0; i < Count; i++)
                {
                    if ((mask & (1 << i)) != 0) continue;
                    var pc = Cards[i];
                    if (pc.IsDice) continue;
                    bool hasReg = CanPayCost(en, pc.CostColors, out int[] regAfter);
                    bool hasWild = !hasReg && pc.Wild;
                    if (hasReg || hasWild)
                    {
                        int tMin = pc.NeedsTarget ? 0 : -1;
                        int tMax = pc.NeedsTarget ? EnemyCount : 0;
                        for (int ti = tMin; ti < tMax; ti++)
                        {
                            if (pc.NeedsTarget && (ti < 0 || ti >= EnemyCount || ehp[ti] <= 0)) continue;
                            var st = new PlanState { En = (int[])en.Clone(), Ehps = (int[])ehp.Clone(), Hp = hp, Injure = injure, Block = block, LastMask = lastMask };
                            if (hasWild)
                            {
                                // 不再预先禁止“负伤+自伤会死”的狂野：如果这一牌能终结战斗，玩家结束阶段不结算负伤；
                                // 能否存活/获胜交给 EvalEndTurn 的终局结算判断（无红球时才可能立刻死亡）。
                                int selfDmg = pc.StandardCost * WildRule;
                                int need = selfDmg - Math.Min(st.Block, selfDmg);
                                if (!RedActive && st.Hp <= need) continue;
                            }
                            int[] after;
                            // 出牌时它仍在手里（mask 未含 i），本回合其他仍在手里的牌 = ~mask（限定 Count 位）。
                            int handMask = ((1 << Count) - 1) & ~mask;
                            if (!ApplyPlay(i, ti, st, hasWild, out after, handMask)) continue;
                            int fk = firstKind != 0 ? firstKind : (hasWild ? 3 : 1);
                            int fi = firstKind != 0 ? firstIndex : i;
                            int ft = firstKind != 0 ? firstTarget : ti;
                            int fc = firstKind != 0 ? firstColor : -1;
                            var child = Search(mask | (1 << i), after, st.LastMask, st.Ehps, st.Hp, st.Injure, st.Block, plays + 1, fk, fi, ft, fc);
                            if (RealBetter(child, best)) best = child;
                        }
                    }
                    if (en[4] > 0 && pc.ConvertColors != null && pc.ConvertColors.Length > 0)
                    {
                        // ── 能量转换 = 弃牌换色，不是“白拿一种能量”────────────────────────
                        // 游戏 CommandConvertCardToMana：花 1 枚虚空把该牌染成对应颜色，然后 CardDiscardLogic
                        // 把这张牌移出本回合手牌（进弃牌堆；Perishable 耗竭）。所以这里必须 mask | (1<<i)
                        // ——转换过的牌本回合不能再打出，也不能再转第二次。能量只是它换来的资源。
                        // 多色牌：Execute() 会 Shuffle(_possibleColorEs) 再取第一个颜色（随机）；
                        // 只有规则 ExtraManaWhenConvertMultiColorCard 才把其余颜色各给 1 枚。
                        bool extraMana = false;
                        try
                        {
                            var rm = Singleton("Collection.Rules.RuleManager");
                            var dict = rm?.GetType().GetField("_alterStrategies", OutcomeAny)?.GetValue(rm) as IDictionary;
                            if (dict != null && dict.Contains("ExtraManaWhenConvertMultiColorCard")) extraMana = true;
                        }
                        catch { }
                        bool multiColor = pc.ConvertColors.Length > 1;
                        if (multiColor && extraMana)
                        {
                            int[] en2 = (int[])en.Clone();
                            en2[4]--;
                            foreach (int col in pc.ConvertColors)
                                if (col >= 0 && col <= 5) en2[col]++;
                            if (pc.IsVirtue) en2[4]++;
                            int fc = pc.ConvertColors[0];
                            var child = Search(mask | (1 << i), en2, lastMask, ehp, hp, injure, block, plays,
                                firstKind != 0 ? firstKind : 2, firstKind != 0 ? firstIndex : i,
                                firstKind != 0 ? firstTarget : -1, firstKind != 0 ? firstColor : fc);
                            if (RealBetter(child, best)) best = child;
                        }
                        else if (!multiColor)
                        {
                            int col = pc.ConvertColors[0];
                            if (col >= 0 && col <= 5)
                            {
                                int[] en2 = (int[])en.Clone();
                                en2[4]--; en2[col]++;
                                if (pc.IsVirtue) en2[4]++;
                                // 纯转换不增加 Plays；只有它让后续真实结算变好时才被选中（避免无意义转换）。
                                // firstKind!=0 时必须沿用第一次动作自己的目标，不能用 -1 覆盖它。
                                var child = Search(mask | (1 << i), en2, lastMask, ehp, hp, injure, block, plays,
                                    firstKind != 0 ? firstKind : 2, firstKind != 0 ? firstIndex : i,
                                    firstKind != 0 ? firstTarget : -1, firstKind != 0 ? firstColor : col);
                                if (RealBetter(child, best)) best = child;
                            }
                        }
                        // 多色牌且无额外策略：实际染出哪种颜色由游戏随机决定，推演不能把它当“可自选颜色”
                        // （旧代码对每个可能色各开分支=虚假的免费自选）；保守不枚举这种不可控转换。
                    }
                }
                return best;
            }
        }

        private static int ReadSpecialState(object me, string name)
        {
            try
            {
                var gt = me?.GetType().GetMethod("GetSpecialStateNumber", OutcomeAny, null, new[] { typeof(string) }, null);
                if (gt != null && gt.Invoke(me, new object[] { name }) is int v) return v;
            }
            catch { }
            return 0;
        }

        // 出牌执行失败（TryToUseCard 返回 false）后的短暂重试状态：避免规划好的牌因一瞬状态被拒就立刻结束回合。
        internal static bool OutcomeCastRetryPending
        {
            get { return _outcomeCastFails > 0 && _outcomeCastFails < 3; }
        }
        private static int _outcomeCastFails;
        private static double _outcomeCastRetryAt;

        // 返回值：true 表示已经执行了某个动作（出牌/转换）；false 表示这回合确实没有任何可做的动作（交给 AutoPilot 结束回合）。
        private static bool PlanAndActByOutcome(ManualLogSource log, object cm, List<PlanCard> cards, int[] energy)
        {
            if (OutcomeCastRetryPending && CoopClock.Seconds < _outcomeCastRetryAt) return false;
            var t0 = System.Diagnostics.Stopwatch.StartNew();
            // ── 读取真实当前状态（不构造任何评分）──
            var enemies = new List<object>();
            var enemyHp = new List<int>();
            var enemyThreat = new List<int>();
            try
            {
                var em = Singleton("Combat.EnemyManager");
                var list = em?.GetType().GetMethod("GetAllEnemy", OutcomeAny)?.Invoke(em, null) as IList;
                if (list != null)
                {
                    foreach (var e in list)
                    {
                        if (e == null) continue;
                        int hp = EnemyHp(e);
                        if (hp <= 0) continue;
                        enemies.Add(e); enemyHp.Add(hp); enemyThreat.Add(EnemyThreat(e));
                    }
                }
            }
            catch { }
            if (enemyHp.Count == 0) return false;

            var me = Singleton("Combat.CharacterPlayer");
            int myHp = 0, myMaxHp = 50, myBlock = 0, myInjure = 0;
            try
            {
                if (me != null)
                {
                    myHp = me.GetType().GetMethod("GetHealthPoint", OutcomeAny, null, Type.EmptyTypes, null)?.Invoke(me, null) is int h ? h : 0;
                    myMaxHp = me.GetType().GetMethod("GetMaxHealthPoint", OutcomeAny, null, Type.EmptyTypes, null)?.Invoke(me, null) is int mx ? mx : 50;
                    myBlock = ReadSpecialState(me, "Block");
                    myInjure = ReadSpecialState(me, "Injure");
                }
            }
            catch { }

            bool redActive = false;
            try
            {
                var camp = Singleton("Combat.CampaignManager");
                var used = camp?.GetType().GetMethod("GetCampaignUsedColorE", OutcomeAny, null, Type.EmptyTypes, null)?.Invoke(camp, null) as Array;
                if (used != null)
                    foreach (var ce in used) if (ce != null && Convert.ToInt32(ce) == 0) redActive = true;
            }
            catch { }

            int wildRule = 2;
            try
            {
                var rm = Singleton("Collection.Rules.RuleManager");
                var m = rm?.GetType().GetMethod("GetCurrentValueOfRule", OutcomeAny, null, new[] { typeof(string) }, null);
                if (m != null && m.Invoke(rm, new object[] { "Wild" }) is int wr && wr > 0) wildRule = wr;
            }
            catch { }

            int lastMask = 0;
            try
            {
                var bm = Singleton("Combat.BattleWorld.BattleManager");
                var tracker = bm?.GetType().GetMethod("GetBattleProgressTracker", OutcomeAny, null, Type.EmptyTypes, null)?.Invoke(bm, null);
                if (tracker != null)
                {
                    var list = tracker.GetType().GetField("ThisTurnCastedCards", OutcomeAny)?.GetValue(tracker) as IList;
                    if (list != null && list.Count > 0)
                    {
                        var lastInfo = list[list.Count - 1];
                        var lc = lastInfo?.GetType().GetField("CardColorEs", OutcomeAny)?.GetValue(lastInfo) as Array;
                        if (lc != null) foreach (var ce in lc) if (ce != null) lastMask |= 1 << Convert.ToInt32(ce);
                    }
                }
            }
            catch { }

            var search = new OutcomeSearch(cards, myMaxHp, redActive, wildRule, enemyThreat.ToArray());
            search.Budget = PlanNodeBudget;
            Outcome res;
            try
            {
                res = search.Search(0, energy, lastMask, enemyHp.ToArray(), myHp, myInjure, myBlock, 0, 0, -1, -1, -1);
            }
            catch (Exception ex)
            {
                log?.LogWarning("[Coop][自驾] 结算推演失败：" + ex.Message);
                return false;
            }
            t0.Stop();
            string summary = "胜=" + res.Win + " 活=" + res.Alive + " HP " + myHp + "→" + res.HpAfter +
                             " 负伤 " + myInjure + "→" + res.InjureAfter +
                             " 敌血合计 " + Sum(enemyHp) + "→" + res.EnemyHpAfter +
                             " 出牌数 " + res.Plays + "（推演节点 " + search.Nodes + "，用时 " + t0.ElapsedMilliseconds + "ms）";
            if (!res.HasAction || res.First.Kind == 0)
            {
                log?.LogInfo("[Coop][自驾] 结算推演：本回合到此为止为最优（" + summary + "）");
                return false;
            }
            var decision = res.First;
            var pc = cards[decision.Index];
            if (decision.Kind == 1 || decision.Kind == 3)
            {
                bool wild = decision.Kind == 3;
                if (pc.NeedsTarget && decision.Target >= 0 && decision.Target < enemies.Count)
                    pc.Card.GetType().GetMethod("SetCardTargetCharacter", OutcomeAny)?.Invoke(pc.Card, new[] { enemies[decision.Target] });
                var tryUse = cm.GetType().GetMethod("TryToUseCard", OutcomeAny);
                if (tryUse == null) return false;
                object selector = null; bool hadHover = false; FieldInfo hoverField = null;
                try
                {
                    var selT = FindType("Card.CardSelector");
                    selector = selT?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                    hoverField = selT?.GetField("isMouseInHandArea", OutcomeAny);
                    if (selector != null && hoverField != null)
                    {
                        hadHover = hoverField.GetValue(selector) is bool hv && hv;
                        if (hadHover) hoverField.SetValue(selector, false);
                    }
                }
                catch { }
                bool ok;
                try { ok = tryUse.Invoke(cm, new[] { pc.Card }) is bool b2 && b2; }
                finally
                {
                    if (hadHover && hoverField != null && selector != null) { try { hoverField.SetValue(selector, true); } catch { } }
                }
                if (ok)
                {
                    _outcomeCastFails = 0;
                    log?.LogInfo("[Coop][自驾] 结算推演出牌：" + pc.Name +
                                 (pc.NeedsTarget && decision.Target >= 0 ? " → 敌" + decision.Target : "") +
                                 (wild ? "（狂野透支：自伤 " + (pc.StandardCost * wildRule) + "）" : "") +
                                 "｜" + summary);
                    return true;
                }
                bool busy = false;
                try
                {
                    var hInst = StaticReferences.CommandHandlerInstance?.Invoke();
                    busy = hInst != null && hInst.GetType().GetMethod("GetIsCommandBusy", OutcomeAny, null, Type.EmptyTypes, null)?.Invoke(hInst, null) is bool bz && bz;
                }
                catch { }
                string diag = "";
                try
                {
                    var place = pc.Card.GetType().GetMethod("GetCardPlace", OutcomeAny, null, Type.EmptyTypes, null)?.Invoke(pc.Card, null);
                    var tgt = pc.Card.GetType().GetMethod("GetCardTargetCharacter", OutcomeAny, null, Type.EmptyTypes, null)?.Invoke(pc.Card, null);
                    var canM = pc.Card.GetType().GetMethod("CheckCanBePlayed", OutcomeAny, null, new[] { typeof(bool) }, null);
                    var pay = canM?.Invoke(pc.Card, new object[] { false });
                    string payInfo = "";
                    if (pay != null)
                    {
                        var cb = pay.GetType().GetProperty("CanBePaid", OutcomeAny)?.GetValue(pay) ?? pay.GetType().GetField("CanBePaid", OutcomeAny)?.GetValue(pay);
                        var pt = pay.GetType().GetProperty("CardPaymentType", OutcomeAny)?.GetValue(pay) ?? pay.GetType().GetField("CardPaymentType", OutcomeAny)?.GetValue(pay);
                        payInfo = " CanBePaid=" + cb + " PayType=" + pt;
                    }
                    diag = " place=" + place + " targetObj=" + (tgt != null) + " decisionTarget=" + decision.Target + payInfo;
                }
                catch (Exception dex) { diag = " diagErr=" + dex.Message; }
                log?.LogInfo("[Coop][自驾] 结算推演出牌执行未成功：" + pc.Name + "（鼠标悬停手牌=" + hadHover + "，命令队列忙=" + busy + "，目标=" + (pc.NeedsTarget ? "需要" : "无") + diag + "）");
                _outcomeCastFails++;
                _outcomeCastRetryAt = CoopClock.Seconds + 0.9;
                return false;
            }
            if (decision.Kind == 2)
            {
                var ex = cm.GetType().GetMethod("TryToExchangeCardToMana", OutcomeAny);
                if (ex == null) return false;
                ex.Invoke(cm, new[] { pc.Card });
                _outcomeCastFails = 0;
                log?.LogInfo("[Coop][自驾] 结算推演转换能量：把「" + pc.Name + "」转为 " + ColorName(decision.Color) + "（为真实结算收益服务）｜" + summary);
                return true;
            }
            return false;
        }

        private static int Sum(List<int> xs) { int s = 0; foreach (var x in xs) s += x; return s; }

        private static int PopCount(int mask)
        {
            int n = 0; while (mask != 0) { n += mask & 1; mask >>= 1; }
            return n;
        }
    }
}
