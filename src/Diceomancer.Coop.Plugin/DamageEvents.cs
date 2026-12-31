using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **M1：伤害只传"变化量"，死亡由本地判**（`docs\SYNC2-PLAN.md` §4）。
    ///
    /// ── 要解决的问题 ────────────────────────────────────────────────
    /// 以前怪的血是**绝对值映射**过去的：谁改了数字，就把"现在是多少"发给对端，对端照着写。
    /// 于是出现"客机把怪打死（血 0）→ 主机那边血也是 0 但**怪没死**，要手动补一刀才死，
    /// 补完 `BattleEnd` 还 NRE（孤儿特殊状态）、奖励领不了"。
    ///
    /// 根因在游戏自己的代码里：死亡不是"血量数字变成 0"触发的，而是这条链：
    /// <code>
    /// Character.TakeDamage(Combat.Damage)      ← 伤害入口（同步方法，返回 void）
    ///   → …扣血 / 破防…
    ///   → Character.CheckDeath()               ← 总血 ≤ 0 才进
    ///   → CharacterEnemy.DeathLogic()
    ///   → CommandEnemyDeath → BattleManager.Win → 奖励
    /// </code>
    /// 我们直接写数字，等于把这条链整段跳过了。
    ///
    /// ── 现在的做法 ─────────────────────────────────────────────────
    /// 在**伤害入口**上开一个"窗口"（`Combat.Character` 上的 `TakeDamage` /
    /// `TakeDamageWithoutDefence` / `TakeBreakGuardDamage`；`CharacterEnemy` **不重写**这三个，
    /// 所以打基类就够，玩家走自己的重写不受影响 —— IL 已核实）：
    ///   · prefix：把这只怪各段血抄一份
    ///   · postfix：算出"哪一段掉了多少"，每一段发一条 `EnemyHpDeltaAction`
    /// 对端在 `EnemySync.ApplyHpDelta` 里做 `cur − N` 的算术，总血 ≤ 0 时调**游戏自己的**
    /// `CheckDeath()`。于是死亡、破防、收尾、奖励全部回到原版链路。
    ///
    /// 而"把某段改成 X"（骰子/遗物/卡牌）**仍然走绝对值**（`EnemyHpSetAction`）——
    /// 那本来就是赋值语义，只是应用完也补一次 `CheckDeath()`。两条道在
    /// `EnemySync.OnNumberWritten` 里分流：窗口内不发绝对值（否则同一次掉血会被算两遍）。
    /// </summary>
    internal static class DamageEvents
    {
        private static bool _installed;
        private static bool _failed;
        private static int _patched;
        private static int _sent;
        private static int _missLogged;
        private static float _lastMissAt = -1f;

        /// <summary>当前是否处在"伤害窗口"里（嵌套计数）。`EnemySync` 用它决定不发绝对值。</summary>
        internal static bool InDamage => _depth > 0;
        private static int _depth;

        private sealed class Snap
        {
            public object Enemy;
            public int Id;
            public int[] Values;
            public string Cause;
            /// <summary>r37 诊断：这次伤害窗口的 writer 租约 ID（Prefix 返回、Postfix 按 ID 关闭；0=未登记）。</summary>
            public int TraceLease;
        }

        /// <summary>prefix/postfix 成对出现，所以这里严格是栈结构（支持嵌套伤害）。</summary>
        private static readonly List<Snap> _stack = new List<Snap>(8);

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            try
            {
                var asm = StaticReferences.GameAssembly();
                var t = asm?.GetType("Combat.Character");
                if (t == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][伤害] ✘ 找不到 Combat.Character，伤害事件化没装上");
                    return;
                }

                var pre = new HarmonyMethod(typeof(DamageEvents).GetMethod(
                    nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic));
                var post = new HarmonyMethod(typeof(DamageEvents).GetMethod(
                    nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic));

                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public |
                                           BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

                foreach (var m in t.GetMethods(Flags))
                {
                    if (m == null || m.IsAbstract) continue;
                    if (m.Name != "TakeDamage" &&
                        m.Name != "TakeDamageWithoutDefence" &&
                        m.Name != "TakeBreakGuardDamage") continue;
                    try
                    {
                        harmony.Patch(m, prefix: pre, postfix: post);
                        _patched++;
                    }
                    catch (Exception e)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][伤害] 挂 " + m.Name + " 失败：" + e.Message);
                    }
                }

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][伤害] ✔ 伤害窗口已挂 " + _patched + " 个入口（Combat.Character 的 " +
                    "TakeDamage / TakeDamageWithoutDefence / TakeBreakGuardDamage）" +
                    "—— 伤害只传变化量，死亡由对端本地 CheckDeath() 判");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][伤害] 装不上：" + e.Message);
            }
        }

        /// <summary>伤害入口之前：抄一份各段血。任何异常都只是"这一笔不记"，绝不影响伤害本身。</summary>
        private static void Prefix(object __instance, MethodBase __originalMethod)
        {
            _depth++;
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (__instance == null || rt == null || rt.Session == null || rt.RosterCount <= 1)
                {
                    _stack.Add(null);
                    return;
                }

                int id = EnemySync.BattleIdOf(__instance);
                if (id < 0) { _stack.Add(null); return; }          // 不是敌人（玩家走自己的重写）

                var vals = EnemySync.SnapshotSections(__instance);
                if (vals == null) { _stack.Add(null); return; }

                // r37 诊断：伤害窗口 = 一个可能产生共享 HP 事件的生产者；Prefix 取得唯一 lease ID，Postfix 按 ID 关闭。
                int traceLease = ResolutionTrace.NoteHpWriterOpen("damage");
                _stack.Add(new Snap
                {
                    Enemy = __instance,
                    Id = id,
                    Values = vals,
                    Cause = __originalMethod != null ? __originalMethod.Name : "?",
                    TraceLease = traceLease,
                });
            }
            catch
            {
                _stack.Add(null);
            }
        }

        /// <summary>伤害入口之后：按段算差值（正数 = 掉血），每段发一条变化量。</summary>
        private static void Postfix(object __instance)
        {
            Snap snap = null;
            try
            {
                if (_stack.Count > 0)
                {
                    snap = _stack[_stack.Count - 1];
                    _stack.RemoveAt(_stack.Count - 1);
                }

                if (snap == null || snap.Enemy == null || __instance == null) return;
                if (!ReferenceEquals(snap.Enemy, __instance)) return;

                // ★ 2026-10-21 20:06 实测抓到的"重复发两次"：
                //   `Character.TakeDamage` 内部会再调 `TakeDamageWithoutDefence`，于是**同一次伤害**
                //   开了两层窗口 —— 内层看到 16→12 发一次 Δ4，外层又看到 16→12 再发一次 → 对端扣两次。
                //   （日志里成对出现：`（Δ4，TakeDamageWithoutDefence）` + `（Δ4，TakeDamage）`。）
                //   所以**同一只怪**只在外层结算。
                //
                // ★ 2026-10-26（三人自检 AUDIT-3P 第 6 条）：原来是"栈里还有外层就整个返回"，
                //   那等于把**所有**嵌套伤害都当成"同一次伤害的另一层"。可 AoE / 连锁伤害里
                //   内层打的是**另一只怪**：外层快照只记着外层那一只，内层这笔差值就这么整条
                //   丢了 —— 本端不掉血、对端也收不到（表现为"怪突然少了一截，两端还不一样"）。
                //   现在只在"外层快照是同一只怪"时才交给外层统一结算。
                if (_stack.Count > 0)
                {
                    bool sameEnemyOuter = false;
                    for (int i = 0; i < _stack.Count; i++)
                    {
                        var outer = _stack[i];
                        if (outer != null && ReferenceEquals(outer.Enemy, __instance)) { sameEnemyOuter = true; break; }
                    }
                    if (sameEnemyOuter) return;
                }

                var now = EnemySync.SnapshotSections(__instance);
                if (now == null) return;

                int n = Math.Min(snap.Values.Length, now.Length);
                // ★ 一次伤害事件可能同时打掉同一只怪的多段（例：StoneAxe 2 段、7 段全破）。
                //   旧做法逐段各发一条 delta：发送端本地“两段都已变”，接收端应用第一条时只变了一段，
                //   第一条 delta 的逐动作校验和自然对不上（r28 @#54 实测 5/40 vs 6/40）。
                //   现在把这一组变化量合成**一条**有序批动作（Kind 42），两端都一次性应用完再落账。
                var secs = new List<int>();
                var dels = new List<int>();
                var froms = new List<int>();
                var tos = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    int delta = snap.Values[i] - now[i];       // 正数 = 掉了这么多
                    if (delta == 0) continue;
                    secs.Add(i); dels.Add(delta); froms.Add(snap.Values[i]); tos.Add(now[i]);
                }
                if (dels.Count > 0)
                {
                    // r36 诊断：生成事件（he 编号）→ 发送结果；仍走 Control 通道，未改行为。
                    int hpEvent = ResolutionTrace.NoteHpDeltaBatch(snap.Id, secs.ToArray(), dels.ToArray(), snap.Cause);
                    // 仍走 Control 通道（第 30 轮回退有序 HP：见 EnemySync.EmitHpSet 注释）。
                    // 保留批动作本身：一次伤害的多段在同一消息里原子应用，不再逐段拆开。
                    bool hpSent = Sync.Send(new EnemyHpDeltaBatchAction
                    {
                        EnemyId = snap.Id,
                        Sections = secs.ToArray(),
                        Deltas = dels.ToArray(),
                        From = froms.ToArray(),
                        To = tos.ToArray(),
                        FromPeer = DiceCoopPlugin.LocalPeerIndex,
                        Cause = snap.Cause,
                    });
                    ResolutionTrace.NoteHpSent(hpEvent, hpSent);
                    for (int k = 0; k < dels.Count; k++)
                    {
                        _sent++;
                        if (_sent <= 30)
                        {
                            DiceCoopPlugin.Log?.LogInfo(
                                "[Coop][伤害] 广播变化量（" + (dels.Count > 1 ? "批量 " + dels.Count + " 段" : "单段") +
                                "）：怪 " + snap.Id + " 第 " + (secs[k] + 1) + " 段 " +
                                froms[k] + " → " + tos[k] + "（Δ" + dels[k] + "，" + snap.Cause + "）");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                if (_missLogged < 5)
                {
                    _missLogged++;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][伤害] 算差值失败（这一次不播）：" + e.Message);
                }
            }
            finally
            {
                // r37 诊断：按 Prefix 取得的 lease ID 关闭这次伤害窗口名下的 writer 租约（与是否发出事件无关）。
                if (snap != null && snap.TraceLease > 0) ResolutionTrace.NoteHpWriterClose(snap.TraceLease);
                if (_depth > 0) _depth--;
            }
        }

        /// <summary>给 `Watchdog`/诊断用：本局发过多少条变化量。</summary>
        internal static int SentCount => _sent;
    }
}
