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
    /// 把"游戏里真正出现过哪些意图"一条条记下来，用来做<b>意图清单</b>。
    ///
    /// 为什么需要它：游戏里只有 13 个意图类（`Combat.Enemy.EnemyIntention.*`），
    /// 但 `EnemyIntentionSpecial` 是**数据驱动的闭包** —— 不同 Boss 的特殊机制都是同一个类、
    /// 同一个 `IntentionActionResolve()`，靠 ScriptableObject 里挂的委托区分。
    /// 也就是说"有哪些特殊意图"没法靠反射读类型名列出来，只能**在真跑的时候看它生成了什么**。
    ///
    /// 所以这里在 `EnemyIntentionBase.Initialize` 上挂个后缀，把每次生成的意图原样落盘：
    ///   `BepInEx\coop-intents.txt`（去重，一行一个）
    /// 打几场（尤其是 Boss）之后这个文件就是一份实测清单，照着它逐个补处置。
    /// </summary>
    internal static class IntentDump
    {
        private static bool _failed;
        private static readonly HashSet<string> _seen = new HashSet<string>();
        private static string _path;

        private static Type _baseType;
        private static FieldInfo _fName;          // intentionName
        private static FieldInfo _fSpecialState;  // specialStateName
        private static FieldInfo _fCardSo;        // cardToAdd
        private static FieldInfo _fAbility;       // abilityName
        private static FieldInfo _fLaunch;        // intentionLaunchInfo
        private static FieldInfo _fTarget;        // target

        internal static void Install(Harmony harmony)
        {
            try
            {
                _baseType = FindType("EnemyIntentionBase");
                if (_baseType == null || harmony == null) { _failed = true; return; }

                var init = _baseType.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Instance |
                                                           BindingFlags.NonPublic);
                if (init == null) { _failed = true; return; }

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _fName = _baseType.GetField("intentionName", F);
                _fSpecialState = _baseType.GetField("specialStateName", F);
                _fCardSo = _baseType.GetField("cardToAdd", F);
                _fAbility = _baseType.GetField("abilityName", F);
                _fLaunch = _baseType.GetField("intentionLaunchInfo", F);
                _fTarget = _baseType.GetField("target", F);

                _path = Path.Combine(Paths(), "coop-intents.txt");

                var post = new HarmonyMethod(typeof(IntentDump).GetMethod("PostInitialize",
                    BindingFlags.Public | BindingFlags.Static));
                harmony.Patch(init, postfix: post);

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 意图清单：已挂（真跑到的意图会记进 " + _path + "）");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] ✘ 意图清单初始化失败：" + e.Message);
            }
        }

        private static string Paths()
        {
            try
            {
                var dir = Path.GetDirectoryName(typeof(IntentDump).Assembly.Location);
                // 插件在 BepInEx\plugins\DiceomancerCoop\ 下，往上两层就是 BepInEx
                for (int i = 0; i < 3 && dir != null; i++)
                {
                    if (string.Equals(Path.GetFileName(dir), "BepInEx", StringComparison.OrdinalIgnoreCase))
                        return dir;
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch { }
            return Path.GetTempPath();
        }

        public static void PostInitialize(object __instance)
        {
            try
            {
                if (_failed || __instance == null) return;

                string type = __instance.GetType().Name;
                string name = Str(_fName, __instance);
                string extra = "";
                if (_fSpecialState != null) extra += " 状态=" + Str(_fSpecialState, __instance);
                if (_fCardSo != null) extra += " 卡=" + Str(_fCardSo, __instance);
                if (_fAbility != null) extra += " 能力=" + Str(_fAbility, __instance);
                if (_fTarget != null) extra += " 目标=" + Str(_fTarget, __instance);
                if (_fLaunch != null)
                {
                    var l = _fLaunch.GetValue(__instance);
                    if (l != null)
                    {
                        var t = l.GetType();
                        var ft = t.GetField("intentionType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (ft != null) extra += " 发射=" + ft.GetValue(l);
                    }
                }

                string line = type + " | " + name + extra;
                if (!_seen.Add(line)) return;

                DiceCoopPlugin.Log?.LogInfo("[Coop][意图清单] " + line);
                if (!string.IsNullOrEmpty(_path))
                    File.AppendAllText(_path, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        private static string Str(FieldInfo f, object o)
        {
            try
            {
                var v = f.GetValue(o);
                if (v == null) return "";
                if (v is UnityEngine.Object uo) return uo.name;
                return v.ToString();
            }
            catch { return ""; }
        }

        private static Type FindType(string name)
        {
            foreach (var t in StaticReferences.GameAssembly().GetTypes())
                if (t.Name == name || t.FullName == name) return t;
            return null;
        }
    }
}
