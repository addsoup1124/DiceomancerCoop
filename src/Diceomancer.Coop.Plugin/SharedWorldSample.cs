using System;
using System.Reflection;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **共享世界指纹**（敌人 / 地图节点数），压成一行。逐动作校验和的哈希输入。
    ///
    /// 紫雾 2026-10-23 已退役（用户 m02612：雾是各看各的本地东西）—— 指纹里那个 `雾=` 字段
    /// 现在恒为空串，保留只是不想动拼接格式（两端同版本，一致）。
    ///
    /// 来历：这段代码原来住在一个"每 2 秒把本机世界指纹发给对方互比"的模块里
    /// （WP2 已把那个模块整文件删除：定时互比与逐动作校验和是同一件事的两套实现）。
    /// 但那个模块里**采样**这一半是逐动作校验和真正依赖的 —— `GameStateSampler.Sample`
    /// 拿 `SafeFingerprint()` 填 `Checkpoint.Note` 并把它加进哈希；没有它，
    /// 校验和里就一点共享世界的内容都没有，分叉检测等于空转。所以采样留下、互比删掉。
    ///
    /// 纪律：这里**只采样** —— 不发送、不比、不计时、不留状态。调用方只有 `GameStateSampler`。
    /// </summary>
    internal static class SharedWorldSample
    {
        /// <summary>本机看到的共享世界，压成一行。格式固定，方便逐段比。</summary>
        internal static string Fingerprint()
        {
            string enemies = Enemies();
            string mist = Mist();
            string map = Map();
            return "敌=" + enemies + ";雾=" + mist + ";图=" + map;
        }

        /// <summary>
        /// 给**逐动作校验和**用的指纹：绝不抛、绝不为空。
        ///
        /// `GameStateSampler` 每个动作执行完都要算一次校验和（见 `DesyncDetector`），
        /// 它对"采样失败"极其敏感 —— 一端抛异常一端没抛，就会被误判成分叉。
        /// 所以这里把所有分支都收成固定字符串。
        /// </summary>
        internal static string SafeFingerprint()
        {
            try
            {
                string fp = Fingerprint();
                return string.IsNullOrEmpty(fp) ? "取不到" : fp;
            }
            catch (Exception e) { return "取不到(" + e.GetType().Name + ")"; }
        }

        private static string Enemies()
        {
            try
            {
                // 不同节点是两场独立战斗（BattleScope 口径）；此时双方敌人本来就不该相同，
                // 不能拿同一份敌人快照做校验，否则会把合理分场误报成数据分叉。
                var rt = DiceCoopPlugin.Runtime;
                if (rt != null && rt.RosterCount > 1)
                {
                    if (!BattleScope.LocalInBattle || BattleScope.CountWithMe < rt.RosterCount)
                        return "分场";
                }
                if (!EnemySync.AnyEnemy) return "无";
                // 敌方意图是本地的（刻意不同步）；共享校验只看血量/上限。
                var snap = EnemySync.SnapshotHpForCheck();
                return snap;
            }
            catch { return "取不到"; }
        }

        private static string Mist() => "";

        private static string Map()
        {
            try
            {
                var t = Type.GetType("World.MapManager, Assembly-CSharp");
                if (t == null) return "无类型";
                var inst = t.GetField("Instance", BindingFlags.Public | BindingFlags.Static)
                              ?.GetValue(null)
                           ?? t.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
                              ?.GetValue(null);
                if (inst == null) return "无实例";
                // 只数"有编号的节点"，并且按 NodeID 去重：场景里偶尔会多出/残留一个
                // 没有 NodeID 的节点对象（两端各 45/46 就是对不上这东西），
                // 直接数 FindObjectsOfType 会把它算进去，于是永远"不一致"。
                var keys = MapSync.NodesSnapshot();
                return MapSync.DistinctKeys().Count.ToString();
            }
            catch { return "取不到"; }
        }
    }
}
