using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **敌人意图收尾的 NRE 兜底**（2026-10-21 23:1x 用户实测报错）。
    ///
    /// 栈：
    /// <code>
    /// Command.SubCommandSpecialAction 报错! System.NullReferenceException
    ///   UnityEngine.Component.get_gameObject
    ///   EnemyIntentionBase.IntentionRemove()
    ///   EnemyIntentionBase.IntentionFinish()
    ///   Command.SubCommandSpecialAction.ResolveSubCommand()
    ///   Command.PlayerCommandHandler.ExecuteNewSubCommand()
    /// </code>
    ///
    /// `IntentionRemove()` 是意图的**收尾**：解绑委托、销毁挂在自己身上的 UI 对象。
    /// 它内部会 `xxx.gameObject`/`Destroy(...)` —— 一旦那些对象已经被销毁（敌人死亡、
    /// 换场时子物体被清），`Component.get_gameObject` 就抛 NRE。
    ///
    /// 为什么必须在**这一层**接住，而不是让它抛上去：
    ///   · 这是"清理一个已经不存在的东西"，抛异常没有任何补救价值；
    ///   · 它跑在**异步子命令链**里（`ResolveSubCommand` → `ExecuteNewSubCommand`），
    ///     一抛就可能让这条链 faulted —— 那正是"命令队列永久忙 / 主线程卡死"的形状
    ///     （商店那次是同一个模式：表现层异常把队列带死）。
    ///
    /// 所以：只接 `NullReferenceException`（且在 `IntentionRemove` 里抛出来的），其它异常原样抛出。
    /// 急停：`DICE_COOP_INTENTSAFE=0`。
    /// </summary>
    internal static class IntentionSafe
    {
        private static readonly bool Disabled =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_INTENTSAFE"), "0", StringComparison.Ordinal);

        private static bool _installed;
        private static bool _failed;
        private static int _swallowed;

        internal static void Install(Harmony harmony)
        {
            if (_installed || _failed) return;
            if (Disabled)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop][意图] DICE_COOP_INTENTSAFE=0 → 不接 IntentionRemove 的 NRE");
                return;
            }

            _installed = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                Type t = asm?.GetType("Combat.Enemy.EnemyIntention.EnemyIntentionBase");
                if (t == null)
                {
                    // 名字可能变：按"类型名 == EnemyIntentionBase"扫一遍
                    foreach (var x in asm.GetTypes())
                        if (x.Name == "EnemyIntentionBase") { t = x; break; }
                }
                if (t == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][意图] 找不到 EnemyIntentionBase，NRE 兜底未安装");
                    return;
                }

                var fin = new HarmonyMethod(typeof(IntentionSafe).GetMethod(
                    nameof(Catch), BindingFlags.Static | BindingFlags.NonPublic));

                int patched = 0;
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                                               BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m == null || m.IsAbstract) continue;
                    if (!string.Equals(m.Name, "IntentionRemove", StringComparison.Ordinal)) continue;
                    try { harmony.Patch(m, finalizer: fin); patched++; }
                    catch (Exception e)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][意图] 挂 IntentionRemove 失败：" + e.Message);
                    }
                }

                if (patched == 0)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][意图] ✘ 没挂上 IntentionRemove");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][意图] ✔ 已接管 IntentionRemove 的收尾异常（" + patched +
                                            " 个入口）：对象已被销毁时不再抛 NRE，意图照常摘掉");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][意图] 兜底装不上：" + e.Message);
            }
        }

        /// <summary>`IntentionRemove` 的 finalizer：只接 NullReferenceException，其它原样抛。</summary>
        private static Exception Catch(Exception __exception)
        {
            if (__exception == null) return null;
            if (Disabled) return __exception;
            if (!(__exception is NullReferenceException)) return __exception;

            _swallowed++;
            if (_swallowed <= 5)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][意图] 接住意图收尾的 NRE（第 " + _swallowed + " 次）—— " +
                    "要销毁的对象已经不在了，意图照常摘掉，命令链继续");
                var st = __exception.StackTrace;
                if (!string.IsNullOrEmpty(st))
                {
                    var lines = st.Split('\n');
                    int n = Math.Min(lines.Length, 5);
                    for (int i = 0; i < n; i++)
                        DiceCoopPlugin.Log?.LogWarning("[Coop][意图]   " + lines[i].Trim());
                }
            }
            return null;
        }
    }
}
