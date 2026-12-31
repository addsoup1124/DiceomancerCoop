using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// M4：开战前一次性对齐（对齐清单逐项进日志）。
    ///
    /// 用户的要求（m05138）：「继续做没验证的两项：换图统一复活与任意篝火可救、M4 开战前一次性对齐」。
    ///
    /// 做什么、不做什么：
    ///   · **不做**"每帧对账"，也不引入新的阻塞等待 —— 战斗里的日常同步仍然由 `EnemySync`（0.2 秒一次的
    ///     签名比对）和 `PlayerStateSync`（变了才发）负责。
    ///   · 开战这一刻做两件事：
    ///       ① 把"这一场的起点"逐项打进日志（敌人几段血、几个人在场、每个人的血量/手牌/牌堆、
    ///          以及几个全局计数器），两个日志放在一起就能一眼看出哪一项一开始就不一样；
    ///       ② 让两端各自把"上一场记住的旧签名"作废（`EnemySync.InvalidateLastSent()`），
    ///          这样第一个 tick 就会把敌人的**全量**（编号 + 每段血 + 意图 + 状态）重发一遍，
    ///          而不是"和上一场比没变就不发"。这一步是真正把两端拉到同一个起点的动作，
    ///          只是它借的是既有通道，没有新增报文类型。
    ///
    /// 为什么不用"发一个对齐包让对方回话"：那需要新的报文类型 + 新的等待点，而等待点正是我们
    /// 最容易把玩家挂死的地方（`docs/WAITERS.md`）。既有通道能表达"全量重发"，就不再加一条。
    /// </summary>
    internal static class CombatAlign
    {
        private static MethodInfo _initMethod;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var bm = asm?.GetType("Combat.BattleWorld.BattleManager") ?? asm?.GetType("Combat.BattleManager");
                if (bm == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][对齐] 找不到 BattleManager，开战前对齐没挂上");
                    return;
                }

                _initMethod = bm.GetMethod("BattleInitialize",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_initMethod == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][对齐] 找不到 BattleManager.BattleInitialize，开战前对齐没挂上");
                    return;
                }

                harmony.Patch(_initMethod, postfix: new HarmonyMethod(
                    typeof(CombatAlign).GetMethod(nameof(Postfix),
                        BindingFlags.Static | BindingFlags.NonPublic)));

                DiceCoopPlugin.Log?.LogInfo("[Coop][对齐] ✔ 开战前对齐已挂上：每次进战斗会把起点逐项打一行，并让两端重发一次敌人全量");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][对齐] 挂载失败：" + ex.Message);
            }
        }

        private static void Postfix()
        {
            try { Dump("开战"); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][对齐] 打清单出错：" + ex.Message);
            }
        }

        /// <summary>把此刻的起点逐项写进日志。任何一项拿不到都不抛，只是那一项写"拿不到"。</summary>
        internal static void Dump(string why)
        {
            var log = DiceCoopPlugin.Log;
            if (log == null) return;

            log.LogInfo("[Coop][对齐] ── " + why + "前对齐清单 ──");

            // ① 敌人：编号 + 逐段血 + 意图签名（就是同步用的那个字符串，截断显示）
            try
            {
                int count;
                string snap = EnemySync.Snapshot(out count);
                if (string.IsNullOrEmpty(snap))
                    log.LogInfo("[Coop][对齐] 敌人：0 个（不在战斗里，或怪还没生成）");
                else
                {
                    string shown = snap.Length > 240 ? snap.Substring(0, 240) + "…" : snap;
                    log.LogInfo("[Coop][对齐] 敌人：" + count + " 个  明细=" + shown);
                }
            }
            catch (Exception ex) { log.LogInfo("[Coop][对齐] 敌人：拿不到（" + ex.Message + "）"); }

            // ② 玩家：每人一行，血量/手牌/牌堆/所在节点/战斗身份
            try
            {
                int seats = Math.Max(2, RunSync.RosterSize);
                for (int seat = 0; seat < seats; seat++)
                {
                    PlayerStateAction st = null;
                    try { st = PlayerStateSync.StateOf(seat); } catch { }
                    if (st == null) continue;

                    log.LogInfo("[Coop][对齐] P" + seat
                        + "  HP " + st.Hp + "/" + st.MaxHp
                        + "  手牌 " + st.HandCount
                        + "  抽牌堆 " + st.DrawCount
                        + "  弃牌堆 " + st.DiscardCount
                        + "  节点 " + st.NodeIndex
                        + "  战斗 " + st.BattleId
                        + "  在场 " + st.InBattle
                        + "  倒下 " + st.Down);
                }
            }
            catch (Exception ex) { log.LogInfo("[Coop][对齐] 玩家：拿不到（" + ex.Message + "）"); }

            // ③ 计数器：这几项是"两端各自推进"的东西，一旦起点不同，后面的轨迹就会一直错一位
            try
            {
                log.LogInfo("[Coop][对齐] 计数器：骰子余量 " + DiceBudget.Remaining + "/" + DiceBudget.Total
                    + "  动作序号 " + OrderBook.Summary());
            }
            catch (Exception ex) { log.LogInfo("[Coop][对齐] 计数器：拿不到（" + ex.Message + "）"); }

            // ④ 真正把两端拉到同一起点：作废"上一场发过的签名"，下一个 tick 会重发敌人全量
            try
            {
                EnemySync.InvalidateLastSent();
                log.LogInfo("[Coop][对齐] 已作废旧签名：下一个 tick 两端各发一次敌人全量（这一段没有新报文类型）");
            }
            catch (Exception ex) { log.LogInfo("[Coop][对齐] 作废旧签名失败（" + ex.Message + "）"); }

            log.LogInfo("[Coop][对齐] ── " + why + "前对齐清单结束 ──");
        }
    }
}
