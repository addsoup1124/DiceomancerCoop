using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 修 <c>Relic.RelicManager.ArrangeTriggeredRelic()</c> 的 NullReferenceException（用户报的 D4）。
    ///
    /// 报错现场（用户原文）：
    /// <code>
    /// NullReferenceException  Relic.RelicManager.ArrangeTriggeredRelic()
    ///   ← AddTriggeredRelicToPlayerVisual(RelicHolder relic)
    /// NullReferenceException  Relic.RelicManager.ArrangeTriggeredRelic()
    ///   ← RemoveRelicFromGame(RelicHolder relic) ← Command.CommandGainGeneratedRelic.Execute()
    /// </code>
    ///
    /// 原因（IL 实测 `Relic.RelicManager::ArrangeTriggeredRelic` 全文）：
    /// <code>
    /// for (int i = 0; i &lt; triggeredRelics.Count; i++)
    /// {
    ///     triggeredRelics[i].transform.DOComplete(false);      // ← 这里会 NRE
    ///     var pos = GetTriggeredRelicPos(i);
    ///     triggeredRelics[i].transform.DOLocalMove(pos, 0.3f);
    ///     triggeredRelics[i].transform.DOScale(GetTriggeredRelicScale(), 0.3f);
    /// }
    /// SetColSize();
    /// </code>
    /// 循环体里**没有任何空判断**，所以只要 <c>triggeredRelics</c> 里有一个已经被 Destroy 的
    /// RelicHolder（Unity 的"假 null"），整段就崩。谁把对象 D 掉却不从列表里删？
    /// <c>AddTriggeredRelicToPlayerVisual</c> 是 <c>async void</c>（IL：<c>AsyncVoidMethodBuilder.Start</c>），
    /// 而 <c>RemoveRelicFromGame</c> 会同时销毁挂在 <c>triggeredRelicParent</c> 下的对象 ——
    /// **在 await 中间被删掉的那一份**就会留一个死引用在列表里（我们早先那次"遗物被加两遍"的
    /// 脏存档正好每次都踩上）。
    ///
    /// 处理方式：在后置前先把这个列表里的"死引用"清掉。列位置由
    /// <c>Utilities.ScrollSelector::GetItemPosition(index)</c> 按 index 算（纯数学，不查列表），
    /// <c>SetColSize()</c> 只按 <c>triggeredRelics.Count</c> 调碰撞体尺寸 —— 所以删掉死引用后
    /// 原方法自己就会重排，不需要我们额外做什么。
    /// </summary>
    internal static class RelicGuard
    {
        private static bool _resolved, _failed;
        private static FieldInfo _listField;
        private static MethodInfo _setColSize;
        private static int _prunedTotal;

        internal static void Install(Harmony harmony)
        {
            Resolve();
            if (_failed) return;

            try
            {
                var target = Type.GetType("Relic.RelicManager, Assembly-CSharp")?
                    .GetMethod("ArrangeTriggeredRelic", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (target == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ✘ 遗物保护：没找到 ArrangeTriggeredRelic");
                    return;
                }

                harmony.Patch(target, prefix: new HarmonyMethod(
                    typeof(RelicGuard).GetMethod(nameof(Prefix), BindingFlags.NonPublic | BindingFlags.Static)));
                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 遗物保护：已挂 ArrangeTriggeredRelic 前缀（清掉列表里的死引用）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 遗物保护接线失败：" + ex.Message);
            }
        }

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                var t = Type.GetType("Relic.RelicManager, Assembly-CSharp");
                if (t == null) { _failed = true; return; }
                _listField = t.GetField("triggeredRelics",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _setColSize = t.GetMethod("SetColSize",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_listField == null) _failed = true;
            }
            catch
            {
                _failed = true;
            }
        }

        /// <summary>返回 false 表示"列表已经被清空/本来就空，原方法直接跳过"。</summary>
        private static bool Prefix(object __instance)
        {
            try
            {
                var list = _listField?.GetValue(__instance) as IList;
                if (list == null) return true;

                int pruned = 0;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    object entry = list[i];
                    bool dead = entry == null;
                    if (!dead)
                    {
                        var uo = entry as UnityEngine.Object;
                        dead = uo != null && uo == null;   // 被 Destroy 过：Unity 的假 null
                    }
                    if (!dead) continue;

                    list.RemoveAt(i);
                    pruned++;
                }

                if (pruned > 0)
                {
                    _prunedTotal += pruned;
                    DiceCoopPlugin.Log?.LogWarning(
                        $"[Coop][遗物] 清掉 {pruned} 个已经被销毁的 RelicHolder（累计 {_prunedTotal} 个）" +
                        " —— 这就是 ArrangeTriggeredRelic 空引用的来源");
                }

                // 列表被清空时，原方法会走到 SetColSize()（它自己处理 Count==0），留着让它跑完更安全
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][遗物] 清理时异常（放行原方法）：" + ex.Message);
                return true;
            }
        }
    }
}
