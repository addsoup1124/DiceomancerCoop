using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx.Logging;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 联机这一局的落盘记录：**只存"重开以后怎么把这一局接回来"需要的那几样**。
    ///
    /// 为什么只存这几样：玩家的血/钱/牌组/遗物本来就在游戏自己的存档里
    /// （`SaveIsolation` 只是把两个实例的存档目录分开），我们再去存一份必然对不上。
    /// 真正游戏存档里**没有**、而重开必须一致的是：
    ///   · `runSeed` —— 地图、遭遇、起手牌全由它派生；两端不同就是两张不同的图
    ///   · 章号 / 当前节点 —— 用来在界面上告诉玩家"上次停在哪"，并核对是不是同一局
    ///   · 房间设置（敌人倍数 / 死锁改骰 / 复活规则）—— 本来只在内存里
    ///
    /// 写盘时机全是**事件驱动**（拿到种子、真的换完章、进到新节点、改房间设置），
    /// 没有任何按时间/按帧的检查。文件很小，写一次是微秒级。
    /// </summary>
    internal static class CoopSave
    {
        private const int FormatVersion = 1;

        private static ManualLogSource Log => DiceCoopPlugin.Log;

        /// <summary>本局种子。0 = 没有记录。</summary>
        internal static int Seed;

        /// <summary>上次跑到的章（-1 = 不知道）。</summary>
        internal static int Chapter = -1;

        /// <summary>上次进到的节点，形如 `4:0`。</summary>
        internal static string Node = "";

        /// <summary>房间设置快照，`k=v;k=v` 的形式。</summary>
        internal static string Settings = "";

        /// <summary>座位的名字，逗号分隔（只用于界面上认出"这是那一局"）。</summary>
        internal static string Seats = "";

        internal static string SavedAt = "";

        private static int _contentVersion;

        /// <summary>有没有可接着打的记录。</summary>
        internal static bool Has
        {
            get
            {
                // 协议改过就别接了：种子对得上但报文对不上，接回来只会更乱
                return Seed != 0 && _contentVersion == CoopSession.ContentVersion;
            }
        }

        /// <summary>给界面用的一句话。没有记录时返回空串。</summary>
        internal static string Describe()
        {
            if (Seed == 0) return "";
            var sb = new StringBuilder();
            if (Chapter >= 0) sb.Append("第").Append(Chapter).Append("章");
            if (!string.IsNullOrEmpty(Node))
            {
                if (sb.Length > 0) sb.Append(" · ");
                sb.Append("节点 ").Append(Node);
            }
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append("种子 ").Append(Seed);
            if (!Has) sb.Append("（协议版本对不上，不能接着打）");
            return sb.ToString();
        }

        /// <summary>存档文件位置：插件自己所在目录往上两级就是 BepInEx 根。</summary>
        private static string FilePath
        {
            get
            {
                try
                {
                    string dll = typeof(CoopSave).Assembly.Location;
                    var dir = new DirectoryInfo(Path.GetDirectoryName(dll));
                    // ...\BepInEx\plugins\DiceomancerCoop\DiceomancerCoop.dll
                    string root = dir?.Parent?.Parent?.FullName;
                    if (!string.IsNullOrEmpty(root)) return Path.Combine(root, "DiceomancerCoop.session.txt");
                }
                catch { }
                return Path.Combine(Path.GetTempPath(), "DiceomancerCoop.session.txt");
            }
        }

        internal static void Load()
        {
            try
            {
                string p = FilePath;
                if (!File.Exists(p))
                {
                    Log?.LogInfo("[Coop][存档] 还没有联机记录（新开一局）");
                    return;
                }

                var map = new Dictionary<string, string>();
                foreach (var line in File.ReadAllLines(p, Encoding.UTF8))
                {
                    if (string.IsNullOrEmpty(line)) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    map[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }

                string Get(string k) => map.TryGetValue(k, out var v) ? v : null;

                int.TryParse(Get("format"), out int fmt);
                if (fmt != FormatVersion)
                {
                    Log?.LogWarning($"[Coop][存档] 记录格式是 {fmt}，本版只认 {FormatVersion} → 忽略");
                    return;
                }

                int.TryParse(Get("seed"), out Seed);
                int.TryParse(Get("chapter"), out Chapter);
                int.TryParse(Get("content"), out _contentVersion);
                Node = Get("node") ?? "";
                Settings = Get("settings") ?? "";
                Seats = Get("seats") ?? "";
                SavedAt = Get("savedAt") ?? "";

                Log?.LogInfo($"[Coop][存档] 读到上次的局：{Describe()}" + (Has ? "" : " ← 不能用"));
            }
            catch (Exception ex)
            {
                Log?.LogWarning("[Coop][存档] 读记录失败：" + ex.Message);
            }
        }

        /// <summary>把当前内存里的值写盘（原子写：先写 .tmp 再替换，避免写一半断电留个残文件）。</summary>
        internal static void Write()
        {
            try
            {
                if (Seed == 0) return;

                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                _contentVersion = CoopSession.ContentVersion;

                var sb = new StringBuilder();
                sb.Append("format=").Append(FormatVersion).Append('\n');
                sb.Append("content=").Append(_contentVersion).Append('\n');
                sb.Append("seed=").Append(Seed).Append('\n');
                sb.Append("chapter=").Append(Chapter).Append('\n');
                sb.Append("node=").Append(Node ?? "").Append('\n');
                sb.Append("settings=").Append(Settings ?? "").Append('\n');
                sb.Append("seats=").Append(Seats ?? "").Append('\n');
                sb.Append("savedAt=").Append(SavedAt).Append('\n');

                string p = FilePath;
                string tmp = p + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(p)) File.Delete(p);
                File.Move(tmp, p);
            }
            catch (Exception ex)
            {
                Log?.LogWarning("[Coop][存档] 写记录失败：" + ex.Message);
            }
        }

        // ── 记事件（全是"真的发生了"才记，不猜）─────────────────

        internal static void NoteSeed(int seed)
        {
            if (seed == 0) return;
            if (Seed == seed) return;
            bool fresh = Seed != seed;
            Seed = seed;
            if (fresh)
            {
                // 新的一局：章节/节点/座位都从头算，别把上一局的残留带过来
                Chapter = -1;
                Node = "";
            }
            NoteSettings();
            Log?.LogInfo($"[Coop][存档] 记下本局种子 {seed}");
        }

        internal static void NoteChapter(int chapter)
        {
            if (chapter < 0) return;
            if (Chapter == chapter) return;
            Chapter = chapter;
            NoteSettings();
            Log?.LogInfo($"[Coop][存档] 记下章号 {chapter}");
        }

        internal static void NoteNode(string nodeKey)
        {
            if (string.IsNullOrEmpty(nodeKey)) return;
            if (Node == nodeKey) return;
            Node = nodeKey;
            NoteSettings();
        }

        internal static void NoteSeats(string seats)
        {
            if (Seats == seats) return;
            Seats = seats ?? "";
            NoteSettings();
        }

        /// <summary>把房间设置一起记下来（顺手，因为它一直在变）。</summary>
        internal static void NoteSettings()
        {
            Settings = "enemyHp=" + RoomSettings.EnemyHpMultiplier +
                       ";dicePool=" + (RoomSettings.SharedDicePool ? "share" : "each") +
                       ";reviveAll=" + (RoomSettings.ReviveAll ? "1" : "0") +
                       ";revivePct=" + DeathSync.RevivePercent;
            Write();
        }

        /// <summary>把记下来的房间设置套回内存（接着上次时用）。</summary>
        internal static void ApplySettings()
        {
            try
            {
                if (string.IsNullOrEmpty(Settings)) return;
                foreach (var kv in Settings.Split(';'))
                {
                    int eq = kv.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = kv.Substring(0, eq).Trim();
                    string v = kv.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "enemyHp": int.TryParse(v, out RoomSettings.EnemyHpMultiplier); break;
                        case "dicePool": RoomSettings.SharedDicePool = v == "share"; break;
                        case "reviveAll": RoomSettings.ReviveAll = v == "1"; break;
                        case "revivePct":
                            if (int.TryParse(v, out int pct) && pct >= 5 && pct <= 100) DeathSync.RevivePercent = pct;
                            break;
                    }
                }
                Log?.LogInfo("[Coop][存档] 房间设置已按上次恢复：" + Settings);
            }
            catch (Exception ex)
            {
                Log?.LogWarning("[Coop][存档] 恢复房间设置失败：" + ex.Message);
            }
        }

        /// <summary>玩家选择"新开一局"时把记录清掉，免得下次又被问"要不要接着打"。</summary>
        internal static void Forget()
        {
            Seed = 0;
            Chapter = -1;
            Node = "";
            _contentVersion = 0;
            try
            {
                string p = FilePath;
                if (File.Exists(p)) File.Delete(p);
                Log?.LogInfo("[Coop][存档] 已忘掉上一局的记录（新开一局）");
            }
            catch (Exception ex)
            {
                Log?.LogWarning("[Coop][存档] 删记录失败：" + ex.Message);
            }
        }
    }
}
