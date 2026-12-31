using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 换图（换章 / 换地图）时把倒下的队友统一救起来。
    ///
    /// 用户定的规则（m01969）：
    ///   · 换图就默认把所有死亡的队友拉起来；
    ///   · 必须发生在**换图的那次短休之前**，好让所有人都吃到换图的生命回复；
    ///   · 和"独自倒下等队友来篝火救"不矛盾 —— 那条是地图内的事，这条是"新的一章不该带着尸体进去"。
    ///
    /// 挂点：`Combat.CampaignManager.MoveToNewChapter(string)` 的**前缀**。
    /// IL 实录：`Command.CommandMoveToNewChapter.Execute` → `CampaignManager.MoveToNewChapter`
    /// →（`SaveGame` + `LevelLoader.LoadMainScene`）。前缀跑完才加载新场景，
    /// 所以"复活"一定排在换图短休与回血之前。
    ///
    /// 为什么不需要额外报文：换图命令本身是镜像同步的，两台机器都会走这条前缀，
    /// 各自只救自己（<see cref="DeathSync.SelfDown"/>），顺序天然一致，也没有网络往返的竞争 ——
    /// 若改成"救人方广播"，报文可能比对方的回血晚到，反而会把换图的回血覆盖掉。
    /// </summary>
    internal static class MapChangeRevive
    {
        internal static void Install(Harmony harmony)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                var t = asm?.GetType("Combat.CampaignManager");
                var m = t?.GetMethod("MoveToNewChapter",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 换图复活：找不到 CampaignManager.MoveToNewChapter，这项没挂上");
                    return;
                }

                harmony.Patch(m, prefix: new HarmonyMethod(
                    typeof(MapChangeRevive).GetMethod(nameof(Prefix),
                        BindingFlags.Static | BindingFlags.NonPublic)));

                DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] ✔ 换图复活：换图短休前会把倒下的人全部救起（复活机制本身不变）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 换图复活挂载失败：" + ex.Message);
            }
        }

        // 一帧只救一次：`MoveToNewChapter` 在某些路径上会被连着调两次（换图 + 存档），
        // 第一次已经把 `SelfDown` 清掉，第二次进来本来就什么都不做；这里再记一层，
        // 是为了让日志里只出现一次"换图统一救起"，排查时不会被两行重复日志带偏。
        private static int _firedFrame = -1;

        private static void Prefix()
        {
            try
            {
                int frame = UnityEngine.Time.frameCount;
                if (frame == _firedFrame) return;
                _firedFrame = frame;
                ReviveAll("换图统一救起");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 换图复活时出错：" + ex.Message);
            }
        }

        /// <summary>
        /// 把本机这个角色（如果倒下）救起来，血量按房间设置的比例。
        /// 返回是否真的救了人 —— 没倒下就什么都不做。
        /// </summary>
        internal static bool ReviveAll(string why)
        {
            if (!DeathSync.SelfDown) return false;

            int max = DeathSync.MaxHpNow();
            int pct = DeathSync.RevivePercent;
            if (pct < 1) pct = 1;
            if (pct > 100) pct = 100;
            int want = max > 0 ? Math.Max(1, max * pct / 100) : 1;

            DeathSync.ReviveSelf(want, why);

            DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] " + why + "：短休前自动救起（"
                + want + " / " + max + "，" + pct + "%）—— 换图的回血照常吃到");
            return true;
        }
    }
}
