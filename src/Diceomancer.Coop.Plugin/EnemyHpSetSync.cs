using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 「玩家把某只怪的某段血改成了 X」这个事实的**采集点**。
    ///
    /// ── 为什么挂在这里（用户 m10903）─────────────────────────────
    /// 用户原话：「改数值就是改成确切的数值，该怪物血量又不是改动血量上限，直接改成
    /// 目标数值就好了啊，你干什么要画蛇添足」。
    ///
    /// 骰子卡/卡牌效果最后都只干一件事：把某个 `RNumber` 的数值写成 X。而整个游戏里
    /// `RNumber` 只有一个写入口 —— `RNumber.SetNumberRegular(int, bool)`（`EnemySync`
    /// 自己写段血走的也是它，见 `SetSectionValue`）。所以**后置补丁挂在这里，
    /// 就等于挂在"骰子卡结算真正写数值的那一刻"**：
    ///
    ///   `RNumber.SetNumberRegular` 执行完
    ///     → <see cref="Postfix"/> → <see cref="EnemySync.OnNumberWritten"/>
    ///     → 认出这个 RNumber 是「怪 #id 的第 i 段血」
    ///     → `Sync.Send(new EnemyHpSetAction{ EnemyId, Section=i, Value })`
    ///
    /// 为什么不挂在"骰子卡"那个方法上：骰子卡改血有多种入口（卡牌效果、遗物、
    /// 意图伤害结算……），逐个挂必然漏；而它们最终都落到这一个函数上。
    ///
    /// ── 防回环 ─────────────────────────────────────────────────
    /// 对端应用设置时也是走 `SetSectionValue` → `SetNumberRegular`，所以应用期间
    /// `EnemySync._applying` / `HpEventsSuppressed` 为真，<see cref="Postfix"/> 直接返回，
    /// 远端写进来的数值不会又被当成"本地玩家的改动"发出去。
    /// 另外自己发的那条报文 `Sync.Send` 会在本地执行一遍，`EnemySync.ApplyHpSet`
    /// 用 `FromPeer == 自己` 挡掉。
    /// </summary>
    internal static class EnemyHpSetSync
    {
        private static bool _installed;
        private static int _patched;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 血量设置事件：拿不到游戏程序集，关闭");
                    return;
                }

                Type rnType = null;
                foreach (var t in asm.GetTypes())
                {
                    if (t != null && string.Equals(t.Name, "RNumber", StringComparison.Ordinal))
                    {
                        rnType = t;
                        break;
                    }
                }
                if (rnType == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 血量设置事件：找不到 RNumber 类型，关闭");
                    return;
                }

                var postfix = new HarmonyMethod(typeof(EnemyHpSetSync)
                    .GetMethod(nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic));

                const BindingFlags Any =
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

                int patched = 0;
                foreach (var m in rnType.GetMethods(Any))
                {
                    if (m == null || m.IsAbstract) continue;
                    if (!string.Equals(m.Name, "SetNumberRegular", StringComparison.Ordinal)) continue;
                    harmony.Patch(m, postfix: postfix);
                    patched++;
                }
                _patched = patched;

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][敌人] ✔ 已装血量设置采集点：RNumber.SetNumberRegular × " + patched +
                    " 个重载（骰子卡改怪血 → 直接发「设成 X」，不做差分）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 血量设置采集点装不上：" + e.Message);
            }
        }

        /// <summary>
        /// 后置补丁：数值已经写进去了，把"写成了多少"这个**事实**交给 `EnemySync`。
        /// 这里只做转发，任何异常都吞掉 —— 绝不允许同步代码把游戏自己的写数值打断。
        /// </summary>
        private static void Postfix(object __instance)
        {
            try
            {
                EnemySync.OnNumberWritten(__instance);
            }
            catch
            {
                // 采集失败绝对不能影响出牌/结算本身
            }

            // 同一个写入点也拿来抓"进阶等级"（见 AscensionSync 顶部注释）：
            // 只认 AscensionManager 的那个 RNumber，其它实例它自己会忽略。
            try
            {
                AscensionSync.OnNumberWritten(__instance);
            }
            catch
            {
            }
        }
    }
}
