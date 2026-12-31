using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 整份重对齐：把"所有人身上的全部状态"重新推一遍。
    ///
    /// 什么时候跑：客机放弃了一个补不回来的序号空洞 —— 那一刻两端历史已经确定分叉，
    /// 继续跑只会越差越远。这是**唯一**的触发点，没有周期、没有计时器。
    ///
    /// 为什么"重推一遍"就等于"整份重对齐"：我们的每个状态模块本来就是覆盖式语义
    /// （发的永远是全量，不是增量）。把登记过的模块全部置脏，它们各自发一次全量，
    /// 合起来就是一份完整存档 —— 不需要再造一套快照格式，那样反而多一份要两边对齐的契约。
    ///
    /// 代价：一次性多发几包（规则 + 紫雾 + 队友面板 + 地图标记 + 节点 + 进阶 + 敌人快照）。
    /// 这是**偶尔发生的事件**，不是每秒的成本，所以值得。
    /// </summary>
    internal static class CoopResync
    {
        private static bool _installed;

        internal static void Install(CoopRuntime rt)
        {
            if (rt == null || _installed) return;
            _installed = true;
            rt.ResyncStarting += Run;

            // 这里刻意不订阅任何界面事件。
            //
            // 重对齐是零点几秒的事，玩家感觉不到；万一真有人卡住（静默 8 秒），
            // 那是排障信息，写进日志就够（见 CoopRuntime.SweepResyncPending），
            // 不该在别人脸上闪一条"正在等某某跟上"——队友掉线本来就有自己的
            // 表现（能看出来的东西不需要再用字说一遍）。
        }

        /// <summary>所有端都会走到这里（房主广播 Begin 时，客机各自跑一遍自己的）。</summary>
        internal static void Run(string reason)
        {
            // ① 状态类：登记过的 key 全部置脏 → 各模块下一个 Tick 各发一次全量。
            StatePusher.ForceAll();

            // ② 敌人：让"上次发出去的聚合快照"作废 → 下一个 Tick 整份重发
            //    （血量、段数、意图签名都在这一份里，不需要另外再造一条通道）。
            EnemySync.InvalidateLastSent();

            // ③ 规则与进阶：它们和 RNumber 共用写入点，置脏即可覆盖
            //    （ForceAll 已经包含 KeyRule / KeyAscension，这里只是明确一下语义）。

            DiceCoopPlugin.Log?.LogWarning("[Coop] ⟳ 已重新推送全部状态（整份重对齐）：" + reason);
        }

        /// <summary>退出会话时复位，避免下一次会话带着 _installed 而不再接事件。</summary>
        internal static void Reset() => _installed = false;
    }
}
