using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 快速 SL（原生功能，不属于联机）。
    ///
    /// 效果：局内点一下，立刻回到**进当前节点之前**的状态，不出局、不重进房。
    /// 血量、金币、整套牌、遗物清单、遗物充能层数、特殊状态都跟着回去（证据见下面两段）。
    ///
    /// ── 一、为什么磁盘上那份存档就是"进本节点之前" ─────────────────────────────
    ///
    /// 全游戏只有 5 处调 `SaveLoadManager.SaveGame`（tools\callers.py 实证）：
    ///   1. `World.WorldManager::MapDisengageByCommand` 的最后一句 —— **离开节点那一刻**
    ///   2. `Combat.CampaignManager::MoveToNewChapter`（换章）
    ///   3. `Utilities.GameManager::InitializeGame`（开局）
    ///   4. `Career.CareerManager::DeleteCurrentCareerSaveAndCreateNew`（删档）
    ///   5. `<FirstCorruption>d__7.MoveNext`（第一次堕落）
    ///
    /// **进入节点、战斗过程中，游戏不写盘。** 所以按快速SL 的这一瞬间，盘上那份存档
    /// 本来就已经是"进这个节点之前"的状态 —— 一个字节都不用自己造。
    ///
    /// ── 二、为什么必须设 mode=2 才能读回来 ────────────────────────────────────
    ///
    /// `Utilities.GameManager::Start`：
    ///     if (SystemManager.initializeGameMode == 0) InitializeGame(0);
    ///     else                                      InitializeGame(SystemManager.initializeGameMode);
    ///     SystemManager.initializeGameMode = 1;      // 末尾一律重置成 1
    ///
    /// `Utilities.GameManager::InitializeGame(mode)`：
    ///     mode == 0        → CampaignInitialize() + GenerateNewWorld() + SaveWorldInfo()
    ///     mode == 1        →                       GenerateNewWorld() + SaveWorldInfo()
    ///     mode 不在 {0,1}  → LoadWorldInfo()
    ///     mode != 0        → LoadCampaignInfo() → DeserializeCampaignInfo()
    ///     最后 MapPath 有内容 → ContinueOnMap()，否则 EnterFirstNode()
    ///
    /// 也就是说：**光调 LoadMainScene 而不设 mode，重载拿到的 mode 是 1，会重新生成世界并写盘。**
    /// 那既不是读档，还会把回档点冲掉。所以必须先 `SystemManager.SetModeToContinue()`（=2）。
    ///
    /// 这条路就是游戏自己的"继续游戏"：
    ///     MainMenu::ContinueGame = DisableAllButtonInteractive();
    ///                              SystemManager.Instance.SetModeToContinue();
    ///                              LevelLoader.Instance.LoadMainSceneByContinue();
    ///
    /// mode 2 下 `LoadWorldInfo()` 带回 `ChapterMapInfo`，整章地图从存档重建，
    /// `chapterToLoad` 不参与 ⇒ 不需要自己算章节。
    ///
    /// ── 三、状态确实会回到进节点前（IL 实证）──────────────────────────────────
    ///
    /// `CampaignManager::SerializeCampaignInfo` 写进 `CampaignInformation` 的字段：
    ///     playerHealth / playerMaxHealth / playerMoney / playerDeck / playerRelics /
    ///     playerMaxActivatedRelicCount / playerSpecialStateDicionary / campaignSeed / ...
    /// `DeserializeCampaignInfo` 逐项写回：
    ///     CharacterPlayer.SetHealthPoint(playerHealth)
    ///     CharacterPlayer.SetMaxHealthPoint(playerMaxHealth)
    ///     CardManager.ClearAllCards() → 逐张 GenerateCardObjFromCardInfo(playerDeck[i])
    ///     RelicManager.GenerateAndGainNewRelic(playerRelics[i]) → RelicHolder.Initialize
    ///         其中 relicChargeRNumber ← RelicInfo.chargeCount（充能层数）
    ///     CharacterPlayer.GenerateSpecialStatesInTopUIItemForm(playerSpecialStateDicionary)
    ///     MoneyManager.SetMoney(playerMoney)
    ///
    /// 遗物内部的数值走 `RelicEffectInfo.effectInfo[i].effectNumberInfos`（每个 `RNumber.GetRNumberInfo()`），
    /// 所以遗物自己的计数/骰面类参数也随存档回来。
    /// `Store.StoreManager/ItemType` 只有 `Card` 和 `Relic` 两个值 ⇒ 没有独立道具背包，
    /// 主动道具不是道具卡就是可主动激活的遗物，都在这套里。
    ///
    ///
    /// 联机时不启用：客机状态由房主推过来，单方面回档会把两端拉开。
    /// 同步协议（`QuickSLSource` / `QuickSLReady`）是阶段 C 的事。
    /// </summary>
    internal static class QuickSL
    {
        private static bool _installed;

        private static FieldInfo _fInstance;
        private static FieldInfo _fSavFolder;

        /// <summary>联机中：快速SL 不启用。</summary>
        internal static bool InCoop
        {
            get { try { return DiceCoopPlugin.Runtime != null; } catch { return false; } }
        }

        /// <summary>存档在不在（按钮亮不亮看这个）。</summary>
        internal static bool HasSave
        {
            get
            {
                try
                {
                    string dir = SavFolder();
                    return !string.IsNullOrEmpty(dir) && Directory.Exists(dir)
                        && Directory.GetFiles(dir).Length > 0;
                }
                catch { return false; }
            }
        }

        internal static bool CanRestart
        {
            // 联机时也能按了：能不能真的重开由 QuickSLCoop 的握手决定（房主确认）。
            get { try { return HasSave; } catch { return false; } }
        }

        private static string PluginFolder
        {
            get
            {
                try
                {
                    string asm = typeof(QuickSL).Assembly.Location;
                    if (!string.IsNullOrEmpty(asm)) return Path.GetDirectoryName(asm);
                }
                catch { }
                return AppDomain.CurrentDomain.BaseDirectory;
            }
        }

        /// <summary>保险用的手备目录（不参与重开，只在出岔子时给人用）。</summary>
        private static string BackupPath => Path.Combine(PluginFolder, "QuickSL", "pre-reload");

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            if (Environment.GetEnvironmentVariable("DICE_COOP_QUICKSL") == "0")
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 已被 DICE_COOP_QUICKSL=0 关掉");
                return;
            }

            try
            {
                var t = AccessTools.TypeByName("SaveLoad.SaveLoadManager");
                if (t == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 没找到 SaveLoadManager");
                    return;
                }

                _fInstance = AccessTools.Field(t, "Instance");
                _fSavFolder = AccessTools.Field(t, "_savFolder");

                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] ✔ 已装（继续游戏路径重载；存档目录 " + SavFolder() + "）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 安装失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 就地点一次重开。返回 true = 已按游戏自己的"继续游戏"路径重载。
        /// </summary>
        internal static bool Restart()
        {
            if (!HasSave)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 存档目录里没有文件，不重开");
                Banner.Show("没有存档，快速SL 没执行", 4f);
                return false;
            }

            if (IsCommandBusy())
            {
                Banner.Show("有命令正在结算，等它结束再按", 4f);
                return false;
            }

            // 必须先设成「继续」（=2）。不设的话场景重载后 GameManager.Start 会拿到 mode=1，
            // InitializeGame(1) 会 GenerateNewWorld() + SaveWorldInfo()，把地图重生成还写盘。
            if (!SetModeToContinue())
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] SystemManager.SetModeToContinue 调不动，放弃（不能冒险用 mode=1）");
                Banner.Show("快速SL 失败，看日志", 5f);
                return false;
            }

            BackupSave();

            if (LoadByContinue())
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 已按继续游戏路径就地重载（mode=2 + LoadMainSceneByContinue）");
                return true;
            }

            DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] LoadMainSceneByContinue 失败");
            Banner.Show("快速SL 失败，看日志", 5f);
            return false;
        }

        /// <summary>SystemManager.Instance.SetModeToContinue()。</summary>
        private static bool SetModeToContinue()
        {
            try
            {
                var t = AccessTools.TypeByName("SystemManager");
                if (t == null) return false;

                object sm = InstanceOf(t);
                if (sm == null) return false;

                var m = AccessTools.Method(t, "SetModeToContinue", Type.EmptyTypes);
                if (m == null) return false;

                m.Invoke(sm, null);
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] SetModeToContinue 失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>LevelLoader.Instance.LoadMainSceneByContinue()（主菜单「继续游戏」那一句）。</summary>
        private static bool LoadByContinue()
        {
            try
            {
                var t = AccessTools.TypeByName("UI.LevelLoader");
                if (t == null) return false;

                object ll = InstanceOf(t);
                if (ll == null) return false;

                var m = AccessTools.Method(t, "LoadMainSceneByContinue", Type.EmptyTypes);
                if (m == null) return false;

                m.Invoke(ll, null);
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] LoadMainSceneByContinue 失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>重载前把存档目录原样备一份（纯保险；不参与重开流程）。</summary>
        private static void BackupSave()
        {
            try
            {
                string src = SavFolder();
                if (string.IsNullOrEmpty(src) || !Directory.Exists(src)) return;

                string dst = BackupPath;
                if (Directory.Exists(dst)) Directory.Delete(dst, true);
                Directory.CreateDirectory(dst);

                int n = 0;
                foreach (string f in Directory.GetFiles(src))
                {
                    File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
                    n++;
                }

                DiceCoopPlugin.Log?.LogInfo($"[Coop][快速SL] 重载前备了 {n} 个存档文件 → {dst}");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 备份存档失败（不影响重开）：" + ex.Message);
            }
        }

        /// <summary>命令队列是否正忙（原生暂停菜单同一套判断）。</summary>
        private static bool IsCommandBusy()
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var t = asm == null ? null : asm.GetType("Command.PlayerCommandHandler");
                var inst = t?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (inst == null) return false;
                var m = t.GetMethod("GetIsCommandBusy", Type.EmptyTypes);
                return m != null && (bool)m.Invoke(inst, null);
            }
            catch { return false; }
        }

        private static object InstanceOf(Type t)
        {
            try
            {
                var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (f != null) return f.GetValue(null);
                var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                return p?.GetValue(null, null);
            }
            catch { return null; }
        }

        private static string SavFolder()
        {
            try
            {
                if (_fInstance == null || _fSavFolder == null) return null;
                object mgr = _fInstance.GetValue(null);
                if (mgr == null) return null;
                return _fSavFolder.GetValue(mgr) as string;
            }
            catch { return null; }
        }
    }
}
