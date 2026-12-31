using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **重放 = 演出，不是结算**（用户 m11079，纠正了我上一版的设计）。
    ///
    /// 用户原话：「生成牌本身就不要同步啊，这和骰子牌是一样的问题，会导致卡牌效果在每个人手里生效。
    /// 问题是卡牌是个人打出的，本身就要个人结算啊。」
    ///
    /// 所以：队友打出的牌，在我这边只演一遍（出牌动画 / 命中特效 / 伤害数字），
    /// **绝不能改我这台机上的玩家状态**：血、格挡、力量等增益、能量、抽牌、弃牌、生成牌、手牌增减。
    /// 对敌人的数值以房主权威的 `EnemySync` 绝对值为准，所以重放端多算少算都不污染共享数值。
    ///
    /// 实现：在 `CastSync.Replaying == true` 期间，给「玩家自身状态写入」的入口挂前缀并 `return false`
    /// （= 原方法不执行）。挑的都是**同步、void、不会有人 await** 的方法，
    /// 跳过它们不会让命令链卡住（这一点比拦 `SubCommand*` 那些 async 状态机安全得多）。
    /// 完整清单（含没抑制的和原因）见 `docs/CAST-REPLAY-A.md`。
    /// </summary>
    internal static class ReplaySandbox
    {
        private sealed class Entry
        {
            public string Type;
            public string Method;
            public string Why;
            public bool AllowWhileSpawning;   // 造我们自己的演出牌时要放行
        }

        // 只挂**玩家侧状态写入**与**牌堆写入**。对敌人的伤害/死亡故意不挂（那是演出的一部分）。
        private static readonly Entry[] Entries =
        {
            new Entry { Type = "Combat.CharacterPlayer", Method = "SetHealthPoint",           Why = "改血" },
            new Entry { Type = "Combat.CharacterPlayer", Method = "SetMaxHealthPoint",        Why = "改血上限" },
            new Entry { Type = "Combat.CharacterPlayer", Method = "TakeDamage",               Why = "玩家受伤" },
            new Entry { Type = "Combat.CharacterPlayer", Method = "TakeDamageWithoutDefence", Why = "玩家受伤" },
            new Entry { Type = "Combat.CharacterPlayer", Method = "TakeRecover",              Why = "玩家回血" },
            new Entry { Type = "Combat.CharacterPlayer", Method = "LoseLife",                 Why = "扣血上限" },
            new Entry { Type = "Combat.CharacterPlayer", Method = "ApplyBlock",               Why = "获得格挡" },
            new Entry { Type = "Combat.CharacterPlayer", Method = "GainAbility",              Why = "获得力量/敏捷等增益" },
            new Entry { Type = "Combat.CharacterPlayer", Method = "TakeHealVfx",              Why = "回血特效（附带的数值写入）" },

            new Entry { Type = "Combat.CardManager", Method = "DrawCards",                    Why = "抽牌" },
            new Entry { Type = "Combat.CardManager", Method = "AddCardToPlayerCards",         Why = "生成牌 / 加牌" },
            new Entry { Type = "Combat.CardManager", Method = "AddRandomCurseCardToPlayer",   Why = "塞诅咒" },
            new Entry { Type = "Combat.CardManager", Method = "GenerateCardObjFromCardInfo",  Why = "造牌（演出的牌除外）",
                        AllowWhileSpawning = true },

            new Entry { Type = "Combat.ManaManager", Method = "GenerateMana",                 Why = "加能量" },
            new Entry { Type = "Combat.ManaManager", Method = "GenerateManaS",                Why = "加能量" },
            new Entry { Type = "Combat.ManaManager", Method = "RemoveMana",                   Why = "扣能量" },
        };

        private static readonly Dictionary<string, int> Counts = new Dictionary<string, int>();
        private static int _total;

        private static readonly HarmonyMethod PrefixMethod = new HarmonyMethod(
            typeof(ReplaySandbox).GetMethod(nameof(Prefix), BindingFlags.NonPublic | BindingFlags.Static));

        internal static void Install(Harmony harmony)
        {
            int ok = 0, missing = 0;
            var asm = StaticReferences.GameAssembly();

            foreach (var e in Entries)
            {
                try
                {
                    var t = asm?.GetType(e.Type);
                    if (t == null) { missing++; DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 抑制目标找不到类型：" + e.Type); continue; }

                    // 不能用 Type.GetMethod(name, flags)：有重载就抛 AmbiguousMatchException，
                    // 用户日志里那条「装抑制失败：GenerateCardObjFromCardInfo —— Ambiguous match
                    // found.」就是这么来的。这里把**所有同名重载**都挂上 —— 只挂第一个的话，
                    // 其余重载在重放期间照样真改本机状态。
                    var ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                          BindingFlags.Instance | BindingFlags.Static);
                    var picked = new List<MethodInfo>();
                    foreach (var cand in ms)
                    {
                        if (cand.Name == e.Method && !cand.IsAbstract && !cand.ContainsGenericParameters)
                            picked.Add(cand);
                    }
                    if (picked.Count == 0)
                    {
                        missing++;
                        DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 抑制目标找不到方法：" + e.Type + "." + e.Method);
                        continue;
                    }

                    var tag = e.Type + "." + e.Method;
                    int n = 0;
                    foreach (var m in picked)
                    {
                        try
                        {
                            harmony.Patch(m, prefix: PrefixMethod);
                            _skipTag[m] = new KeyValuePair<string, bool>(tag, e.AllowWhileSpawning);
                            n++;
                        }
                        catch (Exception sub)
                        {
                            DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 抑制挂不上：" + tag
                                + "(" + m.GetParameters().Length + " 参) —— " + sub.Message);
                        }
                    }
                    if (n == 0) { missing++; continue; }
                    ok++;
                }
                catch (Exception ex)
                {
                    missing++;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 装抑制失败：" + e.Type + "." + e.Method + " —— " + ex.Message);
                }
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][重放] ✔ 演出模式抑制：" + ok + "/" + Entries.Length
                + " 个本机状态入口已按下" + (missing > 0 ? "，" + missing + " 个没找到" : ""));
        }

        private static readonly Dictionary<MethodBase, KeyValuePair<string, bool>> _skipTag =
            new Dictionary<MethodBase, KeyValuePair<string, bool>>();

        /// <summary>前缀：重放期间把这些写入变成 no-op。返回 false = 不执行原方法（= 不生效）。</summary>
        private static bool Prefix(MethodBase __originalMethod)
        {
            try
            {
                // 这里用 ReplayStateWindow（= ReplayInFlight && !LocalCastInFlight），**不吃**「本机刚出过牌」的 6 秒豁免。
                // 用户实测（03:55:30 A 侧）：本机出过牌后，队友的 LinkedBlock 整段没被拦，
                // 格挡写到了本机玩家身上。判据是"真有幽灵牌在 Stack/Unassigned 结算"，不是时间窗。
                if (!CastSync.ReplayStateWindow)
                {
                    // 队友的幽灵牌在飞、而我自己的牌也在结算 → 按用户 m00568 放行我的写入，并留一行证据日志。
                    if (CastSync.ReplayInFlight && CastSync.LocalCastInFlight) CastSync.NoteMutualResolve();
                    return true;     // 正常出牌：一律放行
                }

                KeyValuePair<string, bool> tag;
                if (!_skipTag.TryGetValue(__originalMethod, out tag))
                {
                    // 没登记（理论上不会发生）：按"不拦"处理，宁可不拦也别把演出拦坏。
                    return true;
                }

                if (tag.Value && CardReplay.Spawning) return true;   // 造我们自己的演出牌

                int n;
                Counts.TryGetValue(tag.Key, out n);
                Counts[tag.Key] = ++n;
                _total++;

                // 每个入口第一次 + 每 40 次打一行，避免刷屏
                if (n == 1 || n % 40 == 0)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 演出模式：跳过 " + tag.Key
                        + "（不改本机状态；这个入口累计 " + n + " 次，本轮共 " + _total + " 次）");
                }

                return false;
            }
            catch
            {
                return true;   // 出任何岔子都放行，宁可多算一次也别把游戏卡住
            }
        }

        /// <summary>一张牌的重放结束：把计数清零，日志里能看出"这张牌到底想改我多少东西"。</summary>
        internal static void EndOfCard(string cardDesc)
        {
            // 同一张牌的遗物 / 特殊状态 / 交互抑制也在这个时刻收口（各自打自己的汇总行）。
            ReplayRelicSuppress.EndOfCard(cardDesc);
            ReplayStateSuppress.EndOfCard(cardDesc);
            ReplayInteraction.EndOfCard(cardDesc);

            if (_total <= 0) return;

            var parts = new List<string>();
            foreach (var kv in Counts) parts.Add(kv.Key.Substring(kv.Key.LastIndexOf('.') + 1) + "×" + kv.Value);
            DiceCoopPlugin.Log?.LogInfo("[Coop][重放] " + cardDesc
                + " 的演出结束：本机状态写入被跳过 " + _total + " 次（" + string.Join("、", parts.ToArray()) + "）");

            Counts.Clear();
            _total = 0;
        }
    }
}
