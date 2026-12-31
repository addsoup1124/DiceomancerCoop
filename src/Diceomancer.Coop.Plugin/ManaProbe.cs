using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 能量骰子的颜色取证（只读、只打日志，不改任何东西）。
    ///
    /// ── 为什么要有它（用户 m02308 / m02907 / m03066：`能量生成全是无色`） ─────────
    /// 反编译实证：`Combat.CharacterPlayer::TurnStartGainMana` 的 IL 是
    ///   `ldc.i4.4 → ldc.i4.3 → ldc.i4.1 → ldc.i4.1 → newobj Command.SubCommandAddManaS`
    /// 而 `Card.ColorE` = Red0 / Green1 / Blue2 / Purple3 / **Void4** / Black5
    /// ⇒ 游戏自己回合开始给的 3 颗骰子**就是 Void（无色）**。
    /// 也就是说"我们加出来的是 Void"和原生一致，光看颜色值分辨不出差别；
    /// 真正的差别只可能在**贴图和染色**上。所以这里给 `Combat.Mana::InitializeManaColor`
    /// 挂个 postfix，每生成一颗骰子就记一行：颜色 / `spriteRenderer.sprite.name` / 染色值。
    ///
    /// 用事件（每颗骰子初始化）驱动，不用计时器、不轮询；最多记 40 行，不刷屏。
    /// </summary>
    internal static class ManaProbe
    {
        private static int _logged;
        private static FieldInfo _fColor;
        private static FieldInfo _fSr;

        internal static bool Install(HarmonyLib.Harmony harmony)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return false;

                var t = asm.GetType("Combat.Mana");
                if (t == null) return false;

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _fColor = t.GetField("manaColor", F);
                _fSr = t.GetField("spriteRenderer", F);

                var m = t.GetMethod("InitializeManaColor", F);
                if (m == null) return false;

                harmony.Patch(m, postfix: new HarmonyMethod(
                    typeof(ManaProbe).GetMethod(nameof(Postfix),
                        BindingFlags.NonPublic | BindingFlags.Static)));

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][能量探针] ✔ 已挂 Combat.Mana.InitializeManaColor（每颗新骰子记一行颜色/贴图/染色）");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][能量探针] 挂钩失败：" + ex.Message);
                return false;
            }
        }

        private static void Postfix(object __instance)
        {
            try
            {
                if (__instance == null) return;
                if (DiceCoopPlugin.Runtime == null) return;   // 单机不打
                if (_logged >= 40) return;

                _logged++;

                object color = _fColor != null ? _fColor.GetValue(__instance) : null;
                var sr = _fSr != null ? _fSr.GetValue(__instance) as SpriteRenderer : null;
                string sprite = sr != null && sr.sprite != null ? sr.sprite.name : "(没有贴图)";
                string tint = sr != null ? ColorUtility.ToHtmlStringRGBA(sr.color) : "?";

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][能量探针] 新骰子 #" + _logged +
                    " 颜色=" + (color != null ? color.ToString() : "?") +
                    " 贴图=" + sprite + " 染色=" + tint);
            }
            catch { }
        }
    }
}
