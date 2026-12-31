using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 随机调用取证（只查不改）。
    ///
    /// 目的：弄清楚"同一颗种子两次生成出来的地图不一样"到底是哪一步分叉的。
    /// 做法：只在地图生成窗口内，把游戏自己所有名字以 Random 开头的静态辅助方法
    /// （`RandomByWeight`、`RandomRange` …）的每次调用连同调用者、参数、返回值按顺序记下来，
    /// 两次跑同一颗种子后对比两份 trace，第一个不同的序号就是分叉点。
    ///
    /// 注意：**不能**直接挂 `UnityEngine.Random`——它是引擎的 internal call，没有 IL 方法体，
    /// Harmony 挂不上（会报 IL Compile Error）。所以只挂游戏自己的包装函数，
    /// 这也是我们真正能改的那一层。
    ///
    /// 开关：环境变量 DICE_COOP_RANDTRACE=1；产物 `BepInEx\rand-trace.<tag>.log`。
    /// </summary>
    internal static class RandTrace
    {
        private const string EnvSwitch = "DICE_COOP_RANDTRACE";

        private static bool _enabled;
        private static bool _installed;
        private static StreamWriter _w;
        private static int _seq;
        private static int _depth;
        private static float _genStart;
        private static bool _generating;

        private static readonly List<MethodInfo> Patched = new List<MethodInfo>();

        internal static bool Generating => _generating;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            if (!string.Equals(Environment.GetEnvironmentVariable(EnvSwitch), "1", StringComparison.Ordinal))
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][随机取证] 没开（设 DICE_COOP_RANDTRACE=1 才记）");
                return;
            }

            try
            {
                string folder = InstanceLog.Folder;
                if (string.IsNullOrEmpty(folder))
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][随机取证] 找不到 BepInEx 目录，取证关闭");
                    return;
                }
                string tag = Environment.GetEnvironmentVariable("DICE_COOP_TAG") ?? "A";
                string path = Path.Combine(folder, "rand-trace." + tag + ".log");
                _w = new StreamWriter(path, false, new UTF8Encoding(false)) { AutoFlush = true };
                _w.WriteLine("===== 随机取证开始 " + DateTime.Now.ToString("HH:mm:ss") + " =====");
                _enabled = true;

                var asm = StaticReferences.GameAssembly();
                if (asm == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][随机取证] 拿不到游戏程序集，取证关闭");
                    _enabled = false;
                    return;
                }

                int ok = 0, fail = 0;
                foreach (var t in asm.GetTypes())
                {
                    MethodInfo[] ms;
                    try { ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly); }
                    catch { continue; }
                    foreach (var m in ms)
                    {
                        if (!m.Name.StartsWith("Random", StringComparison.Ordinal)) continue;
                        if (m.IsAbstract || m.ContainsGenericParameters) continue;
                        try
                        {
                            var pre = new HarmonyMethod(typeof(RandTrace).GetMethod(nameof(Pre), BindingFlags.Static | BindingFlags.NonPublic));
                            var post = new HarmonyMethod(typeof(RandTrace).GetMethod(nameof(Post), BindingFlags.Static | BindingFlags.NonPublic));
                            harmony.Patch(m, pre, post);
                            Patched.Add(m);
                            ok++;
                        }
                        catch { fail++; }
                    }
                }

                // 生成窗口的边界：进出 GenerateMap
                var baseT = asm.GetType("World.ChapterMapGenerator.ChapterMapGeneratorBase");
                if (baseT != null)
                {
                    foreach (var m in baseT.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (m.Name != "GenerateMap") continue;
                        try
                        {
                            harmony.Patch(m,
                                new HarmonyMethod(typeof(RandTrace).GetMethod(nameof(GenPre), BindingFlags.Static | BindingFlags.NonPublic)),
                                new HarmonyMethod(typeof(RandTrace).GetMethod(nameof(GenPost), BindingFlags.Static | BindingFlags.NonPublic)));
                        }
                        catch { }
                        break;
                    }
                }

                _w.WriteLine("[取证] 已挂 " + ok + " 个 Random* 静态方法（失败 " + fail + "）→ " + path);
                DiceCoopPlugin.Log?.LogInfo("[Coop][随机取证] ✔ 已挂 " + ok + " 个 Random* 方法（失败 " + fail + "），日志 → " + path);
            }
            catch (Exception e)
            {
                _enabled = false;
                DiceCoopPlugin.Log?.LogWarning("[Coop][随机取证] 装不上：" + e.Message);
            }
        }

        private static void GenPre()
        {
            if (!_enabled) return;
            _generating = true;
            _seq = 0;
            _depth = 0;
            _genStart = (float)CoopClock.Seconds;
            _w?.WriteLine("---- 生成开始（序号清零）t=" + _genStart.ToString("F2") + " ----");
        }

        private static void GenPost()
        {
            if (!_enabled) return;
            _generating = false;
            _w?.WriteLine("---- 生成结束：随机调用 " + _seq + " 次，耗时 " +
                          ((float)CoopClock.Seconds - _genStart).ToString("F2") + "s ----");
        }

        private static void Pre(out int __state, MethodBase __originalMethod, object[] __args)
        {
            __state = -1;
            if (!_enabled || !_generating) return;
            try
            {
                int n = ++_seq;
                __state = n;

                string caller = "?";
                try
                {
                    var st = new System.Diagnostics.StackTrace(2, false);
                    if (st.FrameCount > 0)
                    {
                        var mb = st.GetFrame(0)?.GetMethod();
                        if (mb != null) caller = mb.DeclaringType?.Name + "." + mb.Name;
                    }
                }
                catch { }

                var sb = new StringBuilder();
                sb.Append("[gen] #").Append(n).Append(' ').Append(_depth > 0 ? new string(' ', Math.Min(_depth, 12)) : "")
                  .Append(__originalMethod.DeclaringType?.Name).Append('.').Append(__originalMethod.Name)
                  .Append("(by ").Append(caller).Append(')');
                if (__args != null && __args.Length > 0)
                {
                    sb.Append(" args=");
                    for (int i = 0; i < __args.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(__args[i] ?? "null");
                    }
                }
                _w?.WriteLine(sb.ToString());
            }
            catch { }
        }

        private static void Post(int __state, object __result)
        {
            if (!_enabled || !_generating || __state < 0) return;
            try { _w?.WriteLine("[gen] #" + __state + "   -> " + (__result ?? "null")); } catch { }
        }

        internal static void Shutdown()
        {
            try { _w?.Flush(); _w?.Dispose(); } catch { }
            _w = null;
            _enabled = false;
        }
    }
}
