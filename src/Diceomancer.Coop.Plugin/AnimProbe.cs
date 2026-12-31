using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 一次性探针：回答“重放牌的动画为什么是空的”。
    /// 只读 + 打日志，不改任何行为。环境变量 DICE_COOP_ANIMPROBE=1 才装。
    ///
    /// 要区分三种可能（用户 m11766 追问后重新排列的）：
    ///   A. 造出来的牌 `_linkedCardSo.cardAnimationInfo.standardAnimationPaths` 本身就是 0 条
    ///   B. 路径非空，但 `LoadAnimationSo(path)` 返回 null
    ///   C. 加载成功，但 `GetStandardAnimationSos()` 过滤后变空（例如按 slotName 筛，而调用方传的是 ""）
    /// </summary>
    internal static class AnimProbe
    {
        private static ManualLogSource Log => DiceCoopPlugin.Log;
        private static bool _installed;
        private static int _budget = 12;   // 只打前 12 次，避免刷屏

        internal static bool Enabled =>
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_ANIMPROBE"), "1", StringComparison.Ordinal);

        internal static void Install(Harmony harmony)
        {
            if (_installed || !Enabled) return;
            _installed = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                var cardType = asm?.GetType("Card.CardBase");
                var casted = cardType?.GetMethod("CardCasted",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (casted == null)
                {
                    Log?.LogWarning("[探针] 没找到 CardBase.CardCasted，探针不装");
                    return;
                }
                harmony.Patch(casted, postfix: new HarmonyMethod(
                    typeof(AnimProbe).GetMethod(nameof(AfterCasted), BindingFlags.Static | BindingFlags.NonPublic)));
                Log?.LogInfo("[探针] ✔ 已挂 CardBase.CardCasted（本机自己出牌时打一行对比数据）");
            }
            catch (Exception ex)
            {
                Log?.LogWarning("[探针] 安装失败：" + ex.Message);
            }
        }

        private static void AfterCasted(object __instance)
        {
            Dump("本机", __instance);
        }

        /// <summary>对一张牌打出一行“动画数据体检报告”。tag 用来区分「本机」和「重放」。</summary>
        internal static void Dump(string tag, object card)
        {
            if (!Enabled || card == null) return;
            if (_budget <= 0) return;
            _budget--;
            try
            {
                var so = Field(card, "_linkedCardSo") ?? Field(card, "linkedCardSo");
                if (so == null)
                {
                    Log?.LogInfo($"[探针][{tag}] 牌上拿不到 _linkedCardSo");
                    return;
                }

                // ① cardAnimationInfo 里到底有几条路径
                object info = null;
                foreach (var n in new[] { "cardAnimationInfo", "_cardAnimationInfo" })
                {
                    info = Field(so, n);
                    if (info != null) break;
                }
                if (info == null)
                {
                    Log?.LogInfo($"[探针][{tag}] CardSo 上没有 cardAnimationInfo 字段");
                    return;
                }

                var paths = PathsOf(info);
                var infoType = info.GetType().Name;
                var sb = new System.Text.StringBuilder();
                sb.Append($"[探针][{tag}] 牌={SafeName(card)} 动画配置类型={infoType} 路径数={paths.Count}");

                // ② 逐条 LoadAnimationSo
                int loaded = 0;
                var loader = LoaderMethod();
                foreach (var p in paths)
                {
                    object r = null;
                    try { r = loader?.Invoke(null, new object[] { p }); }
                    catch (Exception ex) { sb.Append($"｜Load 异常({p}): {ex.GetType().Name}"); continue; }
                    if (r != null) loaded++;
                }
                sb.Append($" 加载成功={loaded}/{paths.Count}");

                // ③ GetStandardAnimationSos 过滤后还剩几条
                int std = -1, ext = -1;
                try
                {
                    var m = info.GetType().GetMethod("GetStandardAnimationSos",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var list = m?.Invoke(info, null) as ICollection;
                    if (list != null) std = list.Count;
                }
                catch { }
                try
                {
                    var m = info.GetType().GetMethod("GetExtraAnimationSos",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var list = m?.Invoke(info, null) as ICollection;
                    if (list != null) ext = list.Count;
                }
                catch { }
                sb.Append($" 标准动画={std} 额外动画={ext}");

                if (paths.Count > 0)
                    sb.Append(" 首条=" + paths[0]);

                Log?.LogInfo(sb.ToString());
            }
            catch (Exception ex)
            {
                Log?.LogWarning($"[探针][{tag}] 体检失败：{ex.GetType().Name}: {ex.Message}");
            }
        }

        private static List<string> PathsOf(object info)
        {
            var result = new List<string>();
            try
            {
                object raw = null;
                foreach (var n in new[] { "standardAnimationPaths", "_standardAnimationPaths", "animationPaths" })
                {
                    raw = Field(info, n);
                    if (raw != null) break;
                }
                if (raw is IEnumerable en)
                {
                    foreach (var o in en)
                    {
                        var s = o as string;
                        if (!string.IsNullOrEmpty(s)) result.Add(s);
                    }
                }
            }
            catch { }
            return result;
        }

        private static MethodInfo _loader;
        private static MethodInfo LoaderMethod()
        {
            if (_loader != null) return _loader;
            try
            {
                var asm = StaticReferences.GameAssembly();
                foreach (var t in asm.GetTypes())
                {
                    var m = t.GetMethod("LoadAnimationSo",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (m != null && m.GetParameters().Length == 1) { _loader = m; break; }
                }
            }
            catch { }
            return _loader;
        }

        private static object Field(object obj, string name)
        {
            if (obj == null) return null;
            try
            {
                var t = obj.GetType();
                while (t != null)
                {
                    var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f != null) return f.GetValue(obj);
                    t = t.BaseType;
                }
            }
            catch { }
            return null;
        }

        private static string SafeName(object card)
        {
            try
            {
                var n = Field(card, "CardName") ?? Field(card, "cardName");
                if (n != null && !string.IsNullOrEmpty(n.ToString())) return n.ToString();
                var core = card.GetType().GetMethod("GetCardCoreInfo",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var info = core?.Invoke(card, null);
                var cn = info?.GetType().GetField("CardName")?.GetValue(info) ??
                         info?.GetType().GetProperty("CardName")?.GetValue(info, null);
                if (cn != null) return cn.ToString();
            }
            catch { }
            return card.GetType().Name;
        }
    }
}
