using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 敌人意图在多人下的结算方式。
    ///
    /// ★ 定案（用户 m04260，原话）：
    ///   「什么叫轮着挨刀，我要的是怪物的攻击是群体伤害啊，每个人都打，特殊意图特殊处理。」
    ///
    /// 所以：**单人指向的意图在多人里就是"对每个人都结算一遍"**——
    /// 每个玩家各有自己的 `CharacterPlayer`，各端各自挨这一刀，谁也不用抢。
    /// 之前那套"这一刀只判给名单里某一个人、其余人本地跳过"是我的错，已删掉。
    ///
    /// 只有**特殊意图**（点名某个人的、把人抓走的、只对一个人生效的）才需要单独处理；
    /// 这类意图按类型名白名单走 `SeatFor`（两端同一个纯函数，结果一致），
    /// 其余一律放行。白名单用环境变量 `DICE_COOP_INTENT_SOLO` 配（逗号分隔类型名），
    /// 默认空 = 全部按群体伤害处理。
    ///
    /// 拦截点仍然是 `EnemyIntentionBase::IntentionActionResolve()`：只有白名单里的意图会被拦下。
    /// </summary>
    internal static class IntentTarget
    {
        private static bool _failed;
        private static MethodInfo _resolve;
        private static bool _installed;
        private static string[] _soloTypes = new string[0];

        private static MethodInfo _turnMethod;
        private static bool _turnBroken;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var raw = Environment.GetEnvironmentVariable("DICE_COOP_INTENT_SOLO");
                if (!string.IsNullOrEmpty(raw))
                {
                    var parts = raw.Split(',');
                    var list = new System.Collections.Generic.List<string>(parts.Length);
                    foreach (var p in parts)
                    {
                        var s = p == null ? "" : p.Trim();
                        if (s.Length > 0) list.Add(s);
                    }
                    _soloTypes = list.ToArray();
                }

                if (harmony == null || EnemySync.IntentionBaseType == null) { _failed = true; return; }
                _resolve = EnemySync.IntentionBaseType.GetMethod("IntentionActionResolve",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                // 基类那个 IntentionActionResolve 没有方法体（每个具体意图类自己实现一份），
                // 直接给基类挂前缀会报 `IL Compile Error` —— 必须逐个具体意图类去挂。
                var prefix = new HarmonyMethod(typeof(IntentTarget)
                    .GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static));
                int ok = 0, fail = 0;

                foreach (var t in StaticReferences.GameAssembly().GetTypes())
                {
                    if (t == null || t.IsAbstract || t.IsInterface) continue;
                    if (!EnemySync.IntentionBaseType.IsAssignableFrom(t)) continue;

                    MethodInfo m;
                    try
                    {
                        m = t.GetMethod("IntentionActionResolve",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    }
                    catch { fail++; continue; }
                    if (m == null || m.GetMethodBody() == null) continue;

                    try { harmony.Patch(m, prefix: prefix); ok++; }
                    catch (Exception e)
                    {
                        fail++;
                        DiceCoopPlugin.Log?.LogWarning("[Coop] 意图：单个意图类挂不上："
                                                       + t.Name + "：" + e.Message);
                    }
                }

                if (ok > 0)
                {
                    _installed = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 意图：已挂 " + ok + " 个意图类（失败 " + fail
                                                + "）；多人时单人指向 → 群体伤害"
                                                + (_soloTypes.Length > 0
                                                    ? "，点名意图按白名单单独处理：" + string.Join(",", _soloTypes)
                                                    : "（没有点名意图白名单，全部按群体伤害）"));
                }
                else
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ⚠ 意图：一个意图类都没挂上（失败 " + fail + "）");
                }
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 意图接线失败：" + e.Message);
            }
        }

        public static bool Prefix(object __instance)
        {
            try
            {
                if (!_installed || __instance == null) return true;
                if (_soloTypes.Length == 0) return true;                 // 默认：群体伤害，谁都放行

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return true;      // 单人：原逻辑

                string typeName = __instance.GetType().Name;
                if (Array.IndexOf(_soloTypes, typeName) < 0) return true; // 不在白名单：群体伤害

                if (!EnemySync.TryLocate(__instance, out int enemyId, out int slot)) return true;

                int seat = SeatFor(rt, enemyId, slot);
                int me = DiceCoopPlugin.LocalPeerIndex;
                if (seat == me) return true;

                DiceCoopPlugin.Log?.LogInfo("[Coop][意图] 点名意图 " + typeName + "（怪 " + enemyId
                                            + " 第 " + slot + " 个）点的是 P" + seat
                                            + "，本机 P" + me + " 跳过");
                return false;
            }
            catch { return true; }
        }

        /// <summary>点名意图该落在哪个座位上（两端必然一致的纯函数）。</summary>
        internal static int SeatFor(Diceomancer.Coop.CoopRuntime rt, int enemyId, int slot)
        {
            try
            {
                // 只在**这一场战斗里**的人当中挑（`BattleScope.InBattleSeats()`，已排序）。
                var seats = BattleScope.InBattleSeats();
                if (seats == null || seats.Count == 0)
                {
                    var all = new System.Collections.Generic.List<int>(rt.Roster);
                    if (all.Count == 0) return DiceCoopPlugin.LocalPeerIndex;
                    all.Sort();
                    return all[0];
                }
                if (seats.Count == 1) return seats[0];

                var list = new System.Collections.Generic.List<int>(seats);
                list.Sort();

                // 回合号也参与散列：两端回合由 `TurnGate` 对齐，算出来一致。
                int turn = TurnIndex();
                long h = unchecked((long)enemyId * 73856093L) ^ unchecked((long)slot * 19349663L)
                         ^ unchecked((long)turn * 83492791L);
                return list[(int)(Math.Abs(h) % list.Count)];
            }
            catch { return DiceCoopPlugin.LocalPeerIndex; }
        }

        /// <summary>当前回合号（`BattleManager.GetTurnCount()`）；拿不到就当 0。</summary>
        private static int TurnIndex()
        {
            try
            {
                if (_turnMethod == null && !_turnBroken)
                {
                    var bm = AccessTools.TypeByName("Combat.BattleWorld.BattleManager");
                    _turnMethod = bm?.GetMethod("GetTurnCount",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_turnMethod == null) { _turnBroken = true; return 0; }
                }
                if (_turnMethod == null) return 0;

                var inst = AccessTools.TypeByName("Combat.BattleWorld.BattleManager")
                    ?.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    ?.GetValue(null);
                if (inst == null) return 0;
                return Convert.ToInt32(_turnMethod.Invoke(inst, null));
            }
            catch { _turnBroken = true; return 0; }
        }
    }
}
