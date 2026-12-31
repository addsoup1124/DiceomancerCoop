using System;
using System.Collections;
using System.Reflection;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 诊断：把游戏里所有可玩职业的 classKey / 三色 / 起始牌组 / 起始遗物打印出来。
    /// 只在 DICE_COOP_DUMP_CAREERS=1 时启用一次，方便给自动玩家的“职业特色”决策收集资料。
    /// </summary>
    internal static class CareerDiag
    {
        private static bool _done;
        private static int _wait;

        internal static void Tick()
        {
            if (_done) return;
            if (Environment.GetEnvironmentVariable("DICE_COOP_DUMP_CAREERS") != "1") { _done = true; return; }
            if (++_wait < 120) return; // 等一会儿，场景/存档加载完

            try
            {
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var asm = StaticReferences.GameAssembly();
                var t = asm?.GetType("Career.CareerManager");
                if (t == null) return;
                var mgr = t.GetProperty("Instance", Any | BindingFlags.Static)?.GetValue(null)
                          ?? t.GetField("Instance", Any | BindingFlags.Static)?.GetValue(null)
                          ?? UnityEngine.Object.FindObjectOfType(t);
                if (mgr == null) return;
                _done = true;

                var info = t.GetField("careerInformationForGameInitialize", Any)?.GetValue(mgr);
                var decks = info?.GetType().GetField("allStartDeck", Any)?.GetValue(info) as IList;
                if (decks == null) { DiceCoopPlugin.Log?.LogWarning("[Coop][职业资料] 读不到 allStartDeck"); return; }
                DiceCoopPlugin.Log?.LogInfo("[Coop][职业资料] 共 " + decks.Count + " 个起始组合：");
                foreach (var d in decks)
                {
                    if (d == null) continue;
                    var dt = d.GetType();
                    var cols = dt.GetField("colorEs", Any)?.GetValue(d) as Array;
                    var key = dt.GetField("classKey", Any)?.GetValue(d) as string ?? "";
                    var deck = dt.GetField("deck", Any)?.GetValue(d) as IList;
                    var relics = dt.GetField("relicSos", Any)?.GetValue(d) as IList;
                    var sb = new System.Text.StringBuilder();
                    sb.Append("[Coop][职业资料] classKey=").Append(key);
                    sb.Append(" 三色=");
                    if (cols != null) foreach (var c in cols) sb.Append(c).Append('/');
                    sb.Append(" 牌组=");
                    var details = new System.Text.StringBuilder();
                    if (deck != null)
                    {
                        foreach (var ca in deck)
                        {
                            if (ca == null) continue;
                            var cso = ca.GetType().GetField("cardSo", Any)?.GetValue(ca);
                            var nm = cso?.GetType().GetField("cardName", Any)?.GetValue(cso) as string ?? "?";
                            var amt = ca.GetType().GetField("amount", Any)?.GetValue(ca) ?? 0;
                            sb.Append(nm).Append('×').Append(amt).Append(',');
                            // 详情：本地化名 + 关键词 + 效果枚举（帮助理解职业特色）
                            try
                            {
                                var pretty = TeammatePanel.LocalizeByKey("CardName", nm) ?? nm;
                                var cinfo = cso?.GetType().GetProperty("CardInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(cso);
                                var kws = cinfo?.GetType().GetField("cardKeyWordInfos")?.GetValue(cinfo) as IList;
                                var kwList = "";
                                if (kws != null)
                                    foreach (var kw in kws)
                                        if (kw != null) kwList += (kw.GetType().GetField("keywordName")?.GetValue(kw) as string ?? "?") + ",";
                                var effs = cinfo?.GetType().GetField("cardEffectInfos")?.GetValue(cinfo) as IList;
                                var effList = "";
                                if (effs != null)
                                    foreach (var ef in effs)
                                    {
                                        if (ef == null) continue;
                                        var einfo = ef.GetType().GetField("effectInfo")?.GetValue(ef);
                                        var ename = einfo?.GetType().GetField("effectName")?.GetValue(einfo) as string;
                                        effList += ename + ",";
                                    }
                                details.Append(nm).Append('=').Append(pretty).Append("|kw:").Append(kwList).Append("|eff:").Append(effList).Append(";;");
                            }
                            catch { }
                        }
                    }
                    DiceCoopPlugin.Log?.LogInfo("[Coop][职业资料-详情] " + key + " :: " + details);
                    // 关键词释义（KeyWord 表：<关键词>Description）—— 含中文游戏百科原文
                    try
                    {
                        var kwSeen = new System.Collections.Generic.HashSet<string>();
                        foreach (var kwToken in (details.ToString().Split(new[] { "|kw:" }, StringSplitOptions.None)))
                        {
                            int end = kwToken.IndexOf('|');
                            if (end <= 0) continue;
                            foreach (var k in kwToken.Substring(0, end).Split(','))
                            {
                                if (string.IsNullOrEmpty(k) || !kwSeen.Add(k)) continue;
                                var desc = TeammatePanel.LocalizeByKey("KeyWord", k + "Description");
                                if (string.IsNullOrEmpty(desc))
                                    desc = TeammatePanel.LocalizeByKey("Encyclopedia", k + "Description");
                                if (!string.IsNullOrEmpty(desc))
                                {
                                    if (desc.Length > 600) desc = desc.Substring(0, 600);
                                    DiceCoopPlugin.Log?.LogInfo("[Coop][职业资料-关键词] " + k + " => " + desc.Replace("\n", " "));
                                }
                                else
                                {
                                    DiceCoopPlugin.Log?.LogInfo("[Coop][职业资料-关键词] " + k + " => (无释义文本)");
                                }
                            }
                        }
                    }
                    catch { }
                    sb.Append(" 遗物=");
                    if (relics != null)
                    {
                        foreach (var r in relics)
                        {
                            if (r == null) continue;
                            var nm = r.GetType().GetField("relicName", Any)?.GetValue(r) as string
                                     ?? r.GetType().GetField("name", Any)?.GetValue(r) as string ?? r.GetType().Name;
                            sb.Append(nm).Append(',');
                        }
                    }
                    DiceCoopPlugin.Log?.LogInfo(sb.ToString());
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][职业资料] 打印失败：" + ex.Message);
            }
        }
    }
}
