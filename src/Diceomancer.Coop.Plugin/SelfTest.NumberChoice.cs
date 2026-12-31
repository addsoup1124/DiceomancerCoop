// Round 16: 骰子选数（至尊骰卡/至尊骰遗物/任何改数指令）按真实结算状态选目标，而不是只看敌血段。
// 规则（读自游戏源码）：
//  - SetNumberInstructionRoll：给 RNumber 设成一个随机骰值（范围=RNumber.GetRNumberPossibleRange，取范围中点作期望）。
//  - AddSub：±factor；AddPercent：ceil(hp*(1+percent/100))；Average/ChangeToDiceNumber/Special：未建模，不自动选。
//  - 候选 RNumber 来自 RollNumberManager.allRNumbers：按 IsRNumberActive / FitRNumberRequirement(config) / 当前
//    IsSelectedRNumberValidOption 委托过滤；且只建模两类：敌人 healthSections.rNumber、己方 SpecialState("Injure").rNumber。
// 估值：把「改动后的真实状态」交给与出牌相同的结局比较器 OutcomeSearch.RealBetter /
//      EvalEndTurn（终局结算）+ 同一套一回合真实推演（若此刻在可出牌阶段）；不构造伤害×N 等虚构分值。
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;

namespace Diceomancer.Coop.Plugin
{
    internal static partial class SelfTest
    {
        private const BindingFlags NumChoiceAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private sealed class NumberChoice
        {
            public object Rn;
            public bool IsInjure;
            public int EnemyIdx;
            public int OldValue;
            public int NewValue;
            public string Label;
        }

        private sealed class NumberScenario
        {
            public bool Ok;
            public string Kind, Fail;
            public int Factor, RollMin, RollMax, RollExpected;
            public bool Positive;
            public List<NumberChoice> Candidates = new List<NumberChoice>();
            public int[] EnemyHp0;
            public int[] EnemyThreat0;
            public int MyHp, MyMaxHp, MyBlock, MyInjure;
            public bool RedActive;
            public int WildRule;
            public List<PlanCard> Cards;
            public int[] Energy;
            public int LastMask;
            public NumberChoice Best;
            public bool BestWins;   // 是否优于「现在什么都不改」
            public string ScoreLog;
        }

        private static int FindNumFieldInt(object obj, string field)
        {
            try { return obj?.GetType().GetField(field, NumChoiceAny)?.GetValue(obj) is int v ? v : 0; }
            catch { return 0; }
        }

        private static int ReadRn(object rn, string method)
        {
            try
            {
                if (rn == null) return 0;
                var m = rn.GetType().GetMethod(method, NumChoiceAny, null, method == "GetCollapsedNumber" ? new[] { typeof(bool) } : Type.EmptyTypes, null);
                if (m == null) return 0;
                return m.Invoke(rn, method == "GetCollapsedNumber" ? new object[] { true } : null) is int v ? v : 0;
            }
            catch { return 0; }
        }

        // 读一个掷骰因子的可能范围（GetRNumberPossibleRange.MinValue/MaxValue；取不到时退回当前值）。
        private static bool ReadRollRange(object factorRn, out int mn, out int mx)
        {
            mn = mx = 0;
            if (factorRn == null) return false;
            try
            {
                var rangeM = factorRn.GetType().GetMethod("GetRNumberPossibleRange", NumChoiceAny, null, Type.EmptyTypes, null);
                var range = rangeM?.Invoke(factorRn, null);
                if (range == null) return false;
                mn = FindNumFieldInt(range, "MinValue");
                mx = FindNumFieldInt(range, "MaxValue");
                if (mx < mn) { int t = mn; mn = mx; mx = t; }
                return mx > 0;
            }
            catch { return false; }
        }

        // 解析骰子指令：返回 kind, factor, positive, rollMin, rollMax。解析不了返回 false。
        private static bool ParseNumberInstruction(object instr, out string kind, out int factor, out bool positive, out int rollMin, out int rollMax)
        {
            kind = ""; factor = 0; positive = true; rollMin = rollMax = 0;
            if (instr == null) return false;
            var t = instr.GetType();
            kind = t.Name;
            var factorRn = t.GetField("SetFactorRNumber", NumChoiceAny)?.GetValue(instr);
            var posF = t.GetField("_isPositive", NumChoiceAny);
            if (posF != null) positive = posF.GetValue(instr) is bool pb && pb;
            if (factorRn == null) return true;
            try
            {
                var gm = factorRn.GetType().GetMethod("GetCollapsedNumber", NumChoiceAny, null, new[] { typeof(bool) }, null);
                if (gm != null && gm.Invoke(factorRn, new object[] { true }) is int fv) factor = fv;
                ReadRollRange(factorRn, out rollMin, out rollMax);
            }
            catch { return false; }
            return true;
        }

        // 按真实指令算一个 RNumber 改后的预期值（不能算的返回 false）。
        private static bool PredictNewValue(string kind, int factor, bool positive, int rollMin, int rollMax, int oldVal, out int newVal)
        {
            newVal = oldVal;
            if (kind == "SetNumberInstructionRoll")
            {
                newVal = (rollMin + rollMax) / 2;
                if (newVal < 1 && rollMax >= 1) newVal = 1;
                return rollMax >= 1;
            }
            if (kind == "SetNumberInstructionAddSub")
            {
                newVal = positive ? oldVal + factor : oldVal - factor;
                if (newVal < 0) newVal = 0;
                return true;
            }
            if (kind == "SetNumberInstructionAddPercent")
            {
                newVal = (int)Math.Ceiling(oldVal * (1.0 + factor / 100.0));
                if (newVal < 0) newVal = 0;
                return true;
            }
            return false;
        }

        // 收集当前可建模的候选、当前真实状态，并按真实结算比较每个候选改动后的终局。
        private static NumberScenario EvaluateNumberScenario(ManualLogSource log, object mgr, IList picked, object instr)
        {
            var sc = new NumberScenario();
            try
            {
                if (!ParseNumberInstruction(instr, out sc.Kind, out sc.Factor, out sc.Positive, out sc.RollMin, out sc.RollMax))
                { sc.Fail = "指令解析失败"; return sc; }
                if (sc.Kind != "SetNumberInstructionRoll" && sc.Kind != "SetNumberInstructionAddSub" && sc.Kind != "SetNumberInstructionAddPercent")
                { sc.Fail = "指令 " + sc.Kind + " 未建模"; return sc; }
                if (sc.Kind == "SetNumberInstructionRoll" && sc.RollMax < 1)
                { sc.Fail = "骰面范围读取失败"; return sc; }

                var cfg = instr.GetType().GetField("SetterRNumberConfig", NumChoiceAny)?.GetValue(instr);
                var all = mgr.GetType().GetField("allRNumbers", NumChoiceAny)?.GetValue(mgr) as IList;
                if (all == null) { sc.Fail = "allRNumbers 不可用"; return sc; }
                var validDelegate = mgr.GetType().GetField("IsSelectedRNumberValidOption", NumChoiceAny)?.GetValue(mgr) as Delegate;

                var em = Singleton("Combat.EnemyManager");
                var enemies = em?.GetType().GetMethod("GetAllEnemy", NumChoiceAny)?.Invoke(em, null) as IList;
                if (enemies == null) { sc.Fail = "敌人列表不可用"; return sc; }
                var eList = new List<object>();
                var eHp = new List<int>(); var eThreat = new List<int>();
                foreach (var e in enemies)
                {
                    if (e == null) continue;
                    int hp = EnemyHp(e);
                    if (hp <= 0) continue;
                    int idx = eList.Count;
                    eList.Add(e); eHp.Add(hp); eThreat.Add(EnemyThreat(e));
                    var sections = e.GetType().GetField("healthSections", NumChoiceAny)?.GetValue(e) as IList;
                    if (sections == null) continue;
                    foreach (var sec in sections)
                    {
                        if (sec == null) continue;
                        var rn = sec.GetType().GetField("rNumber", NumChoiceAny)?.GetValue(sec);
                        if (!IsRnSelectable(rn, picked, cfg, validDelegate)) continue;
                        int oldV = ReadRn(rn, "GetCollapsedNumber");
                        if (!PredictNewValue(sc.Kind, sc.Factor, sc.Positive, sc.RollMin, sc.RollMax, oldV, out int newV)) continue;
                        sc.Candidates.Add(new NumberChoice { Rn = rn, IsInjure = false, EnemyIdx = idx, OldValue = oldV, NewValue = newV, Label = "敌" + idx + "血段" });
                    }
                }
                if (eHp.Count == 0) { sc.Fail = "没有存活敌人"; return sc; }
                sc.EnemyHp0 = eHp.ToArray(); sc.EnemyThreat0 = eThreat.ToArray();

                var me = Singleton("Combat.CharacterPlayer");
                if (me == null) { sc.Fail = "CharacterPlayer 不可用"; return sc; }
                sc.MyHp = me.GetType().GetMethod("GetHealthPoint", NumChoiceAny, null, Type.EmptyTypes, null)?.Invoke(me, null) is int chHp ? chHp : 0;
                sc.MyMaxHp = me.GetType().GetMethod("GetMaxHealthPoint", NumChoiceAny, null, Type.EmptyTypes, null)?.Invoke(me, null) is int chMx ? chMx : 50;
                sc.MyBlock = ReadSpecialState(me, "Block");
                sc.MyInjure = ReadSpecialState(me, "Injure");
                try
                {
                    var camp = Singleton("Combat.CampaignManager");
                    var used = camp?.GetType().GetMethod("GetCampaignUsedColorE", NumChoiceAny, null, Type.EmptyTypes, null)?.Invoke(camp, null) as Array;
                    if (used != null) foreach (var ce in used) if (ce != null && Convert.ToInt32(ce) == 0) sc.RedActive = true;
                }
                catch { }

                try
                {
                    var specials = me.GetType().GetField("specialStates", NumChoiceAny)?.GetValue(me) as IList;
                    if (specials != null)
                    {
                        foreach (var sp in specials)
                        {
                            if (sp == null) continue;
                            var name = sp.GetType().GetField("specialNumberName", NumChoiceAny)?.GetValue(sp) as string;
                            if (!string.Equals(name, "Injure", StringComparison.OrdinalIgnoreCase)) continue;
                            var rn = sp.GetType().GetField("rNumber", NumChoiceAny)?.GetValue(sp);
                            if (!IsRnSelectable(rn, picked, cfg, validDelegate)) continue;
                            int oldV = ReadRn(rn, "GetCollapsedNumber");
                            if (!PredictNewValue(sc.Kind, sc.Factor, sc.Positive, sc.RollMin, sc.RollMax, oldV, out int newV)) continue;
                            sc.Candidates.Add(new NumberChoice { Rn = rn, IsInjure = true, EnemyIdx = -1, OldValue = oldV, NewValue = newV, Label = "己方负伤" });
                        }
                    }
                }
                catch { }

                if (sc.Candidates.Count == 0) { sc.Fail = "没有可建模候选（敌血段/己方负伤）"; return sc; }

                // 现场重新读手牌/能量并解析成 PlanCard（与出牌规划同一套真实效果解析）；
                // 若不在可出牌阶段（没有手牌/能量），就只比较「当前状态立刻结束回合」的终局。
                int[] energy; object cmOut;
                sc.Cards = SelfTest.BuildCurrentCards(out energy, out cmOut);
                sc.Energy = energy;
                sc.WildRule = 2;
                try
                {
                    var rm = Singleton("Collection.Rules.RuleManager");
                    if (rm?.GetType().GetMethod("GetCurrentValueOfRule", NumChoiceAny, null, new[] { typeof(string) }, null)?.Invoke(rm, new object[] { "Wild" }) is int wr && wr > 0) sc.WildRule = wr;
                }
                catch { }
                sc.LastMask = ReadLastCastMask();

                // 基准：什么都不改（不改任何 RNumber）的结局
                var baseSearch = new OutcomeSearch(sc.Cards ?? new List<PlanCard>(), sc.MyMaxHp > 0 ? sc.MyMaxHp : 50, sc.RedActive, sc.WildRule, sc.EnemyThreat0);
                baseSearch.Budget = 3000;
                var baseline = baseSearch.EvalEndTurn(sc.EnemyHp0, sc.MyHp, sc.MyInjure, sc.MyBlock);
                if (sc.Cards != null && sc.Cards.Count > 0 && sc.Energy != null)
                {
                    baseSearch.Budget = 3000;
                    var b2 = baseSearch.Search(0, sc.Energy, sc.LastMask, sc.EnemyHp0, sc.MyHp, sc.MyInjure, sc.MyBlock, 0, 0, -1, -1, -1);
                    if (OutcomeSearch.RealBetter(b2, baseline)) baseline = b2;
                }
                baseline.Plays = 0; baseline.HasAction = false;

                Outcome bestOutcome = baseline;
                NumberChoice bestChoice = null;
                Outcome fallbackOutcome = baseline;
                NumberChoice fallbackChoice = null;
                foreach (var nc in sc.Candidates)
                {
                    var hp2 = (int[])sc.EnemyHp0.Clone();
                    int inj2 = sc.MyInjure;
                    if (nc.IsInjure) inj2 = nc.NewValue;
                    else hp2[nc.EnemyIdx] = Math.Max(0, sc.EnemyHp0[nc.EnemyIdx] - nc.OldValue + nc.NewValue);

                    var probe = new OutcomeSearch(sc.Cards ?? new List<PlanCard>(), sc.MyMaxHp > 0 ? sc.MyMaxHp : 50, sc.RedActive, sc.WildRule, sc.EnemyThreat0);
                    probe.Budget = 3000;
                    Outcome oc = probe.EvalEndTurn(hp2, sc.MyHp, inj2, sc.MyBlock);
                    oc.Plays = 0; oc.HasAction = false;
                    if (sc.Cards != null && sc.Cards.Count > 0 && sc.Energy != null)
                    {
                        var s2 = new OutcomeSearch(sc.Cards, sc.MyMaxHp > 0 ? sc.MyMaxHp : 50, sc.RedActive, sc.WildRule, sc.EnemyThreat0);
                        s2.Budget = PlanNodeBudget;
                        var o2 = s2.Search(0, sc.Energy, sc.LastMask, hp2, sc.MyHp, inj2, sc.MyBlock, 0, 0, -1, -1, -1);
                        o2.HasAction = false;
                        o2.Plays = 0; // Plays 只是出牌序列的平局项；候选比较只比真实终局
                        if (OutcomeSearch.RealBetter(o2, oc)) oc = o2;
                    }
                    // 严格更优（优于「不改」）的候选可用于预判是否值得点火/出牌；
                    if (OutcomeSearch.RealBetter(oc, bestOutcome)) { bestOutcome = oc; bestChoice = nc; }
                    // 同时记录「所有候选里结算最好」的一个：选数已经触发时必须选一个，否则游戏永久等选数。
                    // 全部相同/更差时用这个兜底（BestWins 仍为 false，不影响 RollWouldImprove 的预判）。
                    if (fallbackChoice == null || OutcomeSearch.RealBetter(oc, fallbackOutcome)) { fallbackOutcome = oc; fallbackChoice = nc; }
                }
                if (bestChoice == null && fallbackChoice != null) { bestChoice = fallbackChoice; bestOutcome = fallbackOutcome; }
                sc.Best = bestChoice;
                sc.BestWins = bestChoice != null && OutcomeSearch.RealBetter(bestOutcome, baseline);
                sc.ScoreLog = "不改→胜=" + baseline.Win + " 活=" + baseline.Alive + " HP=" + baseline.HpAfter + " 负伤=" + baseline.InjureAfter + " 敌血=" + baseline.EnemyHpAfter +
                    (bestChoice == null ? "" : "；改「" + bestChoice.Label + "」" + bestChoice.OldValue + "→预期" + bestChoice.NewValue + "→胜=" + bestOutcome.Win + " 活=" + bestOutcome.Alive + " HP=" + bestOutcome.HpAfter + " 负伤=" + bestOutcome.InjureAfter + " 敌血=" + bestOutcome.EnemyHpAfter + (sc.BestWins ? "" : "（无更优候选，取候选里最好）"));
                sc.Ok = true;
                return sc;
            }
            catch (Exception ex)
            {
                sc.Ok = false; sc.Fail = "异常：" + ex.Message;
                return sc;
            }
        }

        // 选数入口：由 AutoPilot.ChooseNumberByOutcome 调用；全部由真实状态推演决定选哪个 RNumber。
        internal static bool ChooseNumberByOutcome(ManualLogSource log, object mgr, IList picked)
        {
            try
            {
                var instr = mgr.GetType().GetMethod("GetNumberInstruction", NumChoiceAny)?.Invoke(mgr, null);
                if (instr == null) return false;
                var sc = EvaluateNumberScenario(log, mgr, picked, instr);
                if (!sc.Ok || sc.Best == null)
                {
                    // r18 的教训：选数界面已经打开后，返回 false 会让 CommandResolveCard/CommandCardFinish 永远等下去
                    // （玩家选了结束回合也一样卡）。模型没覆盖这种指令/没有可建模候选时，至少从游戏自己的
                    // allRNumbers 里按原生条件（IsRNumberActive/FitRNumberRequirement/IsSelectedRNumberValidOption/
                    // IsVisible）挑一个可以点的数字，把流程交还给游戏。这里只在「已经进入选数模式」时才会被调用。
                    log?.LogInfo("[Coop][自驾] 选数：模型无可用候选（" + (sc.Ok ? "候选评估为空" : sc.Fail) + "），改走游戏原生兜底");
                    if (TryChooseNativeFallback(log, mgr, instr)) return true;
                    log?.LogInfo("[Coop][自驾] 选数：原生兜底也没找到可点数字，下一轮再试");
                    return false;
                }
                // 注意：骰子牌打出后/遗物点火后，游戏已经进入选数模式并等待玩家选一个数字；这里不选会让游戏卡住。
                // 所以「选数」总是选真实结算最好的那个候选；是否值得先打骰子/先点遗物，由调用方（RollWouldImprove /
                // 牌本身的价值）决定。这里的 BestWins 只描述「是否优于不改」，不影响已经进入的选数。
                if (!sc.BestWins)
                    log?.LogInfo("[Coop][自驾] 选数（真实推演）：所有候选都不如不改，但选数已触发，选其中结算最好者｜" + sc.ScoreLog);
                if (!IsRnVisible(sc.Best.Rn))
                {
                    log?.LogInfo("[Coop][自驾] 选数：推演首选「" + sc.Best.Label + "」当前不可见，改走游戏原生兜底");
                    if (TryChooseNativeFallback(log, mgr, instr)) return true;
                    return false;
                }
                var hlField = mgr.GetType().GetField("_highLightRNumber", NumChoiceAny);
                var mdField = mgr.GetType().GetField("_mouseDownRNumber", NumChoiceAny);
                var chosenM = mgr.GetType().GetMethod("ChosenARNumber", NumChoiceAny);
                if (hlField == null || mdField == null || chosenM == null) return false;
                var tuple = Activator.CreateInstance(hlField.FieldType, new object[] { true, sc.Best.Rn });
                hlField.SetValue(mgr, tuple);
                mdField.SetValue(mgr, sc.Best.Rn);
                chosenM.Invoke(mgr, null);
                log?.LogInfo("[Coop][自驾] 选数（真实推演）：选「" + sc.Best.Label + "」 " + sc.Best.OldValue + "→预期 " + sc.Best.NewValue +
                    "（指令 " + sc.Kind + (sc.Kind == "SetNumberInstructionRoll" ? " 骰范围 " + sc.RollMin + ".." + sc.RollMax : " 因子 " + sc.Factor) + "）｜" + sc.ScoreLog);
                return true;
            }
            catch (Exception ex)
            {
                log?.LogWarning("[Coop][自驾] 选数（真实推演）失败：" + ex.Message);
                return false;
            }
        }

        private static bool IsRnVisible(object rn)
        {
            try
            {
                if (rn == null) return false;
                var m = rn.GetType().GetMethod("IsVisible", NumChoiceAny, null, Type.EmptyTypes, null);
                if (m == null) return true;
                return !(m.Invoke(rn, null) is bool vis) || vis;
            }
            catch { return false; }
        }

        // 模型兜底：在已经打开的选数界面里，按游戏自己的可选条件找一个能点的 RNumber。
        // 优先非卡牌拥有的数字（战斗中卡牌数字要 Viewed 才能点，HUD/血条/负伤等不受这条限制），并跳过不可见的。
        private static bool TryChooseNativeFallback(ManualLogSource log, object mgr, object instr)
        {
            try
            {
                var all = mgr.GetType().GetField("allRNumbers", NumChoiceAny)?.GetValue(mgr) as IList;
                if (all == null || all.Count == 0) return false;
                var picked = mgr.GetType().GetField("_pickedRNumbers", NumChoiceAny)?.GetValue(mgr) as IList;
                var cfg = instr.GetType().GetField("SetterRNumberConfig", NumChoiceAny)?.GetValue(instr);
                var validDelegate = mgr.GetType().GetField("IsSelectedRNumberValidOption", NumChoiceAny)?.GetValue(mgr) as Delegate;
                object chosen = null; string label = ""; int chosenIndex = -1;
                for (int pass = 0; pass < 2 && chosen == null; pass++)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        var rn = all[i];
                        if (!IsRnSelectable(rn, picked, cfg, validDelegate)) continue;
                        if (!IsRnVisible(rn)) continue;
                        var owner = rn.GetType().GetField("Owner", NumChoiceAny)?.GetValue(rn);
                        bool cardOwned = owner != null && owner.GetType().Name.IndexOf("CardBase", StringComparison.Ordinal) >= 0;
                        if (pass == 0 && cardOwned) continue;
                        chosen = rn; chosenIndex = i;
                        label = (cardOwned ? "卡牌数字" : (owner == null ? "无主数字" : owner.GetType().Name)) + " 列表#" + i;
                        break;
                    }
                }
                if (chosen == null) return false;
                var hlField = mgr.GetType().GetField("_highLightRNumber", NumChoiceAny);
                var mdField = mgr.GetType().GetField("_mouseDownRNumber", NumChoiceAny);
                var chosenM = mgr.GetType().GetMethod("ChosenARNumber", NumChoiceAny);
                if (hlField == null || mdField == null || chosenM == null) return false;
                var tuple = Activator.CreateInstance(hlField.FieldType, new object[] { true, chosen });
                hlField.SetValue(mgr, tuple);
                mdField.SetValue(mgr, chosen);
                chosenM.Invoke(mgr, null);
                log?.LogInfo("[Coop][自驾] 选数（原生兜底）：选 " + label + "（当前值=" + ReadRn(chosen, "GetCollapsedNumber") + "，指令 " + instr.GetType().Name + "）");
                return true;
            }
            catch (Exception ex)
            {
                log?.LogWarning("[Coop][自驾] 选数原生兜底失败：" + ex.Message);
                return false;
            }
        }

        // 至尊骰卡（Card_Dice）出牌前预判：读它的 EffectSetNumber.rNumbers[0] 当掷骰因子，
        // 走同一套真实结算推演；只有存在严格更优的候选才值得打出去（r18：敌人 2 血时把 2 改成 3/4 只会更差）。
        internal static bool DiceCardWouldImprove(ManualLogSource log, object card, out string detail)
        {
            detail = "";
            try
            {
                var mgr = Singleton("RollNumber.RollNumberManager");
                if (mgr == null) { detail = "RollNumberManager 不可用"; return true; }
                var effs = card.GetType().GetMethod("GetEffectsList", NumChoiceAny, null, Type.EmptyTypes, null)?.Invoke(card, null) as IList;
                if (effs == null) { detail = "卡牌没有效果列表"; return true; }
                foreach (var eff in effs)
                {
                    if (eff == null || !string.Equals(eff.GetType().Name, "EffectSetNumber", StringComparison.Ordinal)) continue;
                    var rns = eff.GetType().GetField("rNumbers", NumChoiceAny)?.GetValue(eff) as IList;
                    var rollRn = rns != null && rns.Count > 0 ? rns[0] : null;
                    if (rollRn == null) { detail = "EffectSetNumber 没有掷骰因子"; return true; }
                    var instrType = FindType("RollAbleNumber.SetNumberInstructionRoll");
                    if (instrType == null) { detail = "缺 SetNumberInstructionRoll 类型"; return true; }
                    var instr = Activator.CreateInstance(instrType, new[] { rollRn });
                    object cfg = null;
                    for (var ft = eff.GetType(); ft != null && cfg == null; ft = ft.BaseType)
                        cfg = ft.GetField("SetterRNumberConfig", NumChoiceAny | BindingFlags.DeclaredOnly)?.GetValue(eff);
                    if (cfg != null) instrType.GetField("SetterRNumberConfig", NumChoiceAny)?.SetValue(instr, cfg);
                    var picked = mgr.GetType().GetField("_pickedRNumbers", NumChoiceAny)?.GetValue(mgr) as IList;
                    var sc = EvaluateNumberScenario(log, mgr, picked, instr);
                    if (!sc.Ok) { detail = sc.Fail; return true; }
                    detail = sc.ScoreLog;
                    return sc.BestWins;
                }
                detail = "没有 EffectSetNumber 效果（不是改数牌）";
                return true;
            }
            catch (Exception ex) { detail = ex.Message; return true; }
        }

        // 至尊骰遗物点火前预判：把遗物自己的骰子 RNumber 当因子，看是否存在能让真实结算变好的候选；
        // 只有“确实会变好”才点火，避免把珍贵的主动遗物浪费在把 3 血改成 10 血之类的坏改动上。
        internal static bool RollWouldImprove(ManualLogSource log, object mgr, object rollRn, out string detail)
        {
            detail = "";
            try
            {
                var instrType = FindType("RollAbleNumber.SetNumberInstructionRoll");
                if (instrType == null) { detail = "缺 SetNumberInstructionRoll 类型"; return false; }
                var instr = Activator.CreateInstance(instrType, new[] { rollRn });
                var picked = mgr.GetType().GetField("_pickedRNumbers", NumChoiceAny)?.GetValue(mgr) as IList;
                var sc = EvaluateNumberScenario(log, mgr, picked, instr);
                if (!sc.Ok) { detail = sc.Fail; return false; }
                detail = sc.ScoreLog;
                return sc.BestWins;
            }
            catch (Exception ex) { detail = ex.Message; return false; }
        }

        private static bool IsRnSelectable(object rn, IList picked, object cfg, Delegate validDelegate)
        {
            try
            {
                if (rn == null) return false;
                if (picked != null && picked.Contains(rn)) return false;
                var activeM = rn.GetType().GetMethod("IsRNumberActive", NumChoiceAny, null, Type.EmptyTypes, null);
                if (activeM != null && activeM.Invoke(rn, null) is bool active && !active) return false;
                if (cfg != null)
                {
                    var fit = rn.GetType().GetMethod("FitRNumberRequirement", NumChoiceAny, null, new[] { cfg.GetType() }, null);
                    if (fit != null && fit.Invoke(rn, new[] { cfg }) is bool ok && !ok) return false;
                }
                if (validDelegate != null && validDelegate.DynamicInvoke(rn) is bool valid && !valid) return false;
            }
            catch { return false; }
            return true;
        }

        private static int ReadLastCastMask()
        {
            try
            {
                var bm = Singleton("Combat.BattleWorld.BattleManager");
                var tracker = bm?.GetType().GetMethod("GetBattleProgressTracker", NumChoiceAny, null, Type.EmptyTypes, null)?.Invoke(bm, null);
                if (tracker == null) return 0;
                var list = tracker.GetType().GetField("ThisTurnCastedCards", NumChoiceAny)?.GetValue(tracker) as IList;
                if (list == null || list.Count == 0) return 0;
                var lastInfo = list[list.Count - 1];
                var lc = lastInfo?.GetType().GetField("CardColorEs", NumChoiceAny)?.GetValue(lastInfo) as Array;
                int m = 0; if (lc != null) foreach (var ce in lc) if (ce != null) m |= 1 << Convert.ToInt32(ce);
                return m;
            }
            catch { return 0; }
        }
    }
}
