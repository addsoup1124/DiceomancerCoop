using System;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 存档隔离。
    ///
    /// 为什么必须做（两件事叠在一起）：
    ///
    ///  1. 游戏的存档目录是 `%LocalLow%/UltraPiggyStudio/Diceomancer/FULLVERSAVE`，
    ///     它跟"游戏装在哪"无关。从副本目录起第二个实例时，两个进程会同时写
    ///     同一个 `CampaignSave.xml`：
    ///       IOException: Sharing violation on path ...\FULLVERSAVE\CampaignSave.xml
    ///       at SaveLoadManager.SaveCampaign → SaveGame → CampaignManager.MoveToNewChapter
    ///     表现是"走地图走到换章就炸"。
    ///
    ///  2. 自驾测试会 `MainMenu.PlayNewGame(false)` 直接开新局 —— 新局落盘会把
    ///     玩家自己的存档覆盖掉。所以**自动驾驶一律默认隔离**，不需要设环境变量。
    ///
    /// 隔离的做法：Harmony postfix `SaveLoadManager.Awake`，把 `_savFolder` /
    /// `_systemSaveFolder` 的末尾拼上 `_<tag>`。原目录一个字节都不动，只读它。
    /// 第一次使用时把原目录内容**复制**一份到新目录，这样职业解锁、进阶等级
    /// 这些设置看起来还在。
    /// </summary>
    internal static class SaveIsolation
    {
        internal static string Tag { get; private set; }

        internal static void Install(Harmony harmony, ManualLogSource log)
        {
            string raw = Environment.GetEnvironmentVariable("DICE_COOP_SAVE_TAG");

            // 自驾测试没显式给标签时也要隔离 —— 否则 AutoPilot 开的新局会盖掉真存档。
            if (string.IsNullOrWhiteSpace(raw) && AutoPilot.Enabled)
                raw = "auto" + (Environment.GetEnvironmentVariable("DICE_COOP_TAG") ?? "");

            if (string.IsNullOrWhiteSpace(raw))
            {
                log?.LogInfo("[Coop] 存档隔离：未设置 DICE_COOP_SAVE_TAG，沿用游戏默认存档目录（正常游玩就应该是这样）");
                return;
            }

            Tag = Sanitize(raw.Trim());
            try
            {
                var t = AccessTools.TypeByName("SaveLoad.SaveLoadManager");
                var awake = t == null ? null : AccessTools.Method(t, "Awake");

                if (awake == null)
                {
                    log?.LogWarning("[Coop] 存档隔离：没找到 SaveLoadManager.Awake，跳过（双开会共写存档）");
                    return;
                }

                harmony.Patch(awake, postfix: new HarmonyMethod(
                    typeof(SaveIsolation).GetMethod(nameof(PostAwake),
                        BindingFlags.Static | BindingFlags.NonPublic)));

                log?.LogInfo($"[Coop] 存档隔离：本实例的存档落在 *_{Tag} 子目录里（原目录只读，不会被改）");
            }
            catch (Exception ex)
            {
                log?.LogWarning("[Coop] 存档隔离安装失败：" + ex.Message);
            }
        }

        private static void PostAwake(object __instance)
        {
            try
            {
                var t = __instance.GetType();

                foreach (string name in new[] { "_savFolder", "_systemSaveFolder" })
                {
                    var f = AccessTools.Field(t, name);
                    var origin = f?.GetValue(__instance) as string;
                    if (string.IsNullOrEmpty(origin)) continue;

                    // 末尾那个分隔符必须留着。游戏里存文件有两种写法：
                    //   Path.Combine(_savFolder, "CareerSave.xml")   ← 少个斜杠也能对
                    //   _savFolder + "CareerSave.xml"                ← 少个斜杠就拼成 …
                    // 早先 TrimEnd 掉分隔符再拼 `_B`，结果目录变成 `FULLVERSAVE_B`，
                    // 而直接拼接的那几处写出了 `FULLVERSAVE_BCareerSave.xml` 这种散落文件。
                    bool slashForward = origin.EndsWith("/", StringComparison.Ordinal);
                    string sep = slashForward ? "/" : "\\";
                    string trimmed = origin.TrimEnd('/', '\\');
                    string dest = trimmed + "_" + Tag + sep;

                    if (!Directory.Exists(dest)) Directory.CreateDirectory(dest);
                    Seed(trimmed, dest);

                    f.SetValue(__instance, dest);
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 存档隔离改路径失败：" + ex.Message);
            }
        }

        /// <summary>新目录是空的就把原目录的文件复制过去，让职业/进阶这些设置看着还在。</summary>
        private static void Seed(string origin, string dest)
        {
            try
            {
                if (!Directory.Exists(origin)) return;

                foreach (string src in Directory.GetFiles(origin))
                {
                    string dst = Path.Combine(dest, Path.GetFileName(src));
                    if (File.Exists(dst)) continue;

                    try { File.Copy(src, dst, false); }
                    catch { /* 单个文件复制失败不影响隔离本身 */ }
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 复制初始存档失败：" + ex.Message);
            }
        }

        private static string Sanitize(string s)
        {
            char[] bad = Path.GetInvalidFileNameChars();
            var chars = s.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                foreach (char c in bad)
                    if (chars[i] == c) { chars[i] = '_'; break; }
            return new string(chars);
        }

        /// <summary>
        /// 联机专用存档目录。
        ///
        /// 用户 m04389 要的：联机走一条单独的存档路，单人回归原生路径。
        /// 时机只能是「会话开始时」而不是 `Awake` —— `Awake` 在游戏启动就跑完了，
        /// 那时候还不知道玩家会不会开联机。而会话一定在建房/进房那一刻建立，
        /// 那时还没开始任何一局（房主是从房间面板点开始游戏的），所以改目录是安全的。
        ///
        /// 已有显式 tag（`DICE_COOP_SAVE_TAG` 双开测试用）时不动 —— 那个优先级更高。
        /// </summary>
        internal static void UseCoopFolder()
        {
            if (!string.IsNullOrEmpty(Tag)) return;   // 已经隔离过（双开/自驾），别叠第二层

            try
            {
                var t = AccessTools.TypeByName("SaveLoad.SaveLoadManager");
                object mgr = t == null ? null : AccessTools.Field(t, "Instance")?.GetValue(null);
                if (mgr == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop] 联机存档分离：SaveLoadManager 还没起来，本次不做分离");
                    return;
                }

                const string tag = "Coop";
                bool moved = false;

                foreach (string name in new[] { "_savFolder", "_systemSaveFolder" })
                {
                    var f = AccessTools.Field(t, name);
                    string origin = f?.GetValue(mgr) as string;
                    if (string.IsNullOrEmpty(origin)) continue;
                    if (origin.TrimEnd('/', '\\').EndsWith("_" + tag, StringComparison.Ordinal)) return;

                    bool slashForward = origin.EndsWith("/", StringComparison.Ordinal);
                    string sep = slashForward ? "/" : "\\";
                    string trimmed = origin.TrimEnd('/', '\\');
                    string dest = trimmed + "_" + tag + sep;

                    if (!Directory.Exists(dest)) Directory.CreateDirectory(dest);
                    Seed(trimmed, dest);

                    // 记下原来的路径，退房时还回去（0.4.6.5）
                    if (name == "_savFolder") _baseSav = origin; else _baseSys = origin;
                    _switched = true;

                    f.SetValue(mgr, dest);
                    moved = true;
                }

                if (moved)
                {
                    Tag = tag;
                    DiceCoopPlugin.Log?.LogInfo("[Coop] 联机存档分离：本局存档走 *_" + tag + " 目录，单机仍是原生路径");
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 联机存档分离失败：" + ex.Message);
            }
        }

        private static string _baseSav;
        private static string _baseSys;
        private static bool _switched;

        /// <summary>
        /// 退房：把存档目录还给游戏原来的路径（0.4.6.5）。
        ///
        /// 用户 m04389 定的是「联机走一条单独的存档路，单人回归原生路径」，可
        /// <see cref="UseCoopFolder"/> 只在**进房**那一刻切到 `*_Coop`，从来没有切回来 ——
        /// 于是联机结束之后，单人新开局也还在 `*_Coop` 里读写：读到的世界信息是**联机那一局**的残留，
        /// 单人从交界地进图时就在那条链上卡死（2026-10-25 18:09:59 实测）。
        /// 所以退房必须把字段还回去，单人立刻回到原生存档路径。
        /// </summary>
        internal static void RevertToBase()
        {
            if (!_switched) return;
            try
            {
                var t = AccessTools.TypeByName("SaveLoad.SaveLoadManager");
                object mgr = t == null ? null : AccessTools.Field(t, "Instance")?.GetValue(null);
                if (mgr == null) return;

                if (!string.IsNullOrEmpty(_baseSav))
                {
                    AccessTools.Field(t, "_savFolder")?.SetValue(mgr, _baseSav);
                }
                if (!string.IsNullOrEmpty(_baseSys))
                {
                    AccessTools.Field(t, "_systemSaveFolder")?.SetValue(mgr, _baseSys);
                }

                _switched = false;
                Tag = null;
                DiceCoopPlugin.Log?.LogInfo("[Coop] 存档路径已还原（单人回到原生目录：" + _baseSav + "）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 还原存档路径失败：" + ex.Message);
            }
        }
    }
}
