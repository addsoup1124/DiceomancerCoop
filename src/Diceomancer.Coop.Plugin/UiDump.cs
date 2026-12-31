using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 界面侦察：把**当前活着的、能点的东西**打进日志。
    ///
    /// 为什么需要它：游戏里"挡路"的界面有好几套（`Loot.LootManager` 的宝物包裹、
    /// `Story.StoryManager` 的事件、`Card.PickCardManager` 的选牌……），它们长得都差不多，
    /// 光看截图猜类型只会浪费时间 —— 实测的时候就吃过这个亏（按 Story 找，日志一条都不出）。
    ///
    /// 打开方式：环境变量 `DICE_COOP_DUMPUI=1`，每 5 秒打一次；也可以 `Dump("手动")`。
    /// 输出内容：所有激活的 Button（层级路径 + 文字 + 是否可点）、所有名字里带
    /// Loot/Story/Choose/Pick/Panel/Sub 的 MonoBehaviour（层级路径）。
    /// </summary>
    internal static class UiDump
    {
        private static bool _on;
        private static float _next;
        private static int _runs;

        internal static void Init()
        {
            _on = Environment.GetEnvironmentVariable("DICE_COOP_DUMPUI") == "1";
        }

        internal static void Tick()
        {
            if (!_on) return;
            if (CoopClock.Seconds < _next) return;
            _next = (float)CoopClock.Seconds + 5f;
            if (_runs >= 12) return;
            _runs++;
            Dump($"自动 #{_runs}");
        }

        internal static void Dump(string why)
        {
            var log = DiceCoopPlugin.Log;
            if (log == null) return;

            var sb = new StringBuilder();
            sb.AppendLine($"[Coop][界面] ==== 侦察（{why}） ====");

            // 1) 能点的按钮
            try
            {
                var btnT = Type.GetType("UnityEngine.UI.Button, UnityEngine.UI");
                if (btnT == null) sb.AppendLine("  (拿不到 UnityEngine.UI.Button)");
                else
                {
                    var all = Object.FindObjectsOfType(btnT);
                    sb.AppendLine($"  Button 共 {all.Length} 个：");
                    foreach (var b in all)
                    {
                        var mb = b as MonoBehaviour;
                        if (mb == null) continue;
                        var go = mb.gameObject;
                        if (go == null || !go.activeInHierarchy) continue;

                        object inter = Prop(b, "interactable");
                        string txt = ChildText(go.transform, 0);
                        sb.AppendLine($"    · {Path(go)} | 可点={inter} | 文字={txt}");
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("  Button 扫描出错：" + ex.Message); }

            // 2) 名字可疑的脚本组件
            try
            {
                var all = Object.FindObjectsOfType<MonoBehaviour>();
                sb.AppendLine($"  MonoBehaviour 共 {all.Length} 个，可疑的：");
                foreach (var mb in all)
                {
                    if (mb == null) continue;
                    var tn = mb.GetType().Name;
                    if (tn.IndexOf("Loot", StringComparison.OrdinalIgnoreCase) < 0
                        && tn.IndexOf("Story", StringComparison.OrdinalIgnoreCase) < 0
                        && tn.IndexOf("Choose", StringComparison.OrdinalIgnoreCase) < 0
                        && tn.IndexOf("Pick", StringComparison.OrdinalIgnoreCase) < 0
                        && tn.IndexOf("Panel", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (!mb.gameObject.activeInHierarchy) continue;
                    sb.AppendLine($"    · {mb.GetType().FullName} @ {Path(mb.gameObject)}");
                }
            }
            catch (Exception ex) { sb.AppendLine("  MonoBehaviour 扫描出错：" + ex.Message); }

            log.LogInfo(sb.ToString());
        }

        private static string Path(GameObject go)
        {
            var s = go.name;
            var t = go.transform.parent;
            int guard = 0;
            while (t != null && guard++ < 8)
            {
                s = t.name + "/" + s;
                t = t.parent;
            }
            return s;
        }

        private static string ChildText(Transform tr, int depth)
        {
            if (depth > 3) return "";
            for (int i = 0; i < tr.childCount; i++)
            {
                var c = tr.GetChild(i);
                var t = Prop(c.gameObject, "text") as string;
                if (!string.IsNullOrEmpty(t)) return t;
                var sub = ChildText(c, depth + 1);
                if (!string.IsNullOrEmpty(sub)) return sub;
            }
            return "";
        }

        private static object Prop(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            while (t != null)
            {
                var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanRead) { try { return p.GetValue(o, null); } catch { } }
                var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) { try { return f.GetValue(o); } catch { } }
                t = t.BaseType;
            }
            return null;
        }
    }
}
