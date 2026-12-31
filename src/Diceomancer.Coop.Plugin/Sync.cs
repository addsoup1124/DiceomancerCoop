using System;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **状态同步**的统一出口。
    ///
    /// 为什么不走 `CoopRuntime.SubmitForeignAction`：
    /// 那条路会把报文压进 `ActionLog` 的**全局定序**里（要按 seq 严格连续执行）。
    /// 一旦两端计数错开一格，客户端就永远停在"序号空洞：期望 306，收到 610 → 缓存"，
    /// 后面所有报文（房间设置 / 职业确认 / 开局 / 队友血量）全部堵在缓冲区里 —— 真机上就是这么卡住的。
    ///
    /// 而这些东西本质上都是**状态**，不是"必须按顺序重放的操作"：
    ///   房间设置、种子、职业确认、位置、敌人血量与意图、玩家血量、紫雾百分比、规则值、地图内容……
    /// 它们的正确语义是"后到的覆盖先到的"（latest wins），不需要定序，丢了下一帧还会再发一次。
    ///
    /// 所以这里走另一条通道 `NetMsg.Control`：本地先按最新值生效，再广播给其他人立刻生效。
    /// 主机收到客人的包会**转发**给其他客人（星形拓扑下客人之间不通）。
    /// </summary>
    internal static class Sync
    {
        /// <summary>本地按最新值生效，并广播给其他人。失败只记日志，不在调用方抛异常。</summary>
        internal static bool Send(object action)
        {
            if (action == null) return false;
            ResolutionTrace.NoteControlSend(action);

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][同步] 还没连上，这条没发出去：" + action.GetType().Name);
                return false;
            }

            try
            {
                return rt.SubmitStateChange(action);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][同步] 发送失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// **有序**状态变更：敌人血量设值（EnemyHpSet）与伤害变化量（EnemyHpDelta）改走这里。
        ///
        /// 2026-12-31（r24/r27 实测）：这两类报文原来走 <see cref="Send"/>（Control，不定序），
        /// 而逐动作校验和挂在 `ActionLog.Applied` 上才采。于是同一动作号下一端已应用这笔血量、
        /// 另一端还没应用（或反过来）→ 3~4 血差被报成“状态不一致/分叉”（@#26/#27、@#62/#63）。
        /// 它们本来就在 `GameActionCodec`/`GameActionExecutor` 里有 Kind 39/40 的编解码与执行分支，
        /// 只是发送端没走定序。改走 `SubmitAction` 后每个血量变化都有全局 seq：两端按同一顺序
        /// 先应用、再采校验和；`ApplyHpSet/ApplyHpDelta` 的自回声过滤（FromPeer==自己）保持不变。
        ///
        /// 排队被拒（集结期 / ordinal 分配失败等）时退回旧的 Control 通道，宁可乱序也不要丢血量。
        /// </summary>
        internal static bool SendOrdered(object action)
        {
            if (action == null) return false;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][同步] 还没连上，这条没发出去：" + action.GetType().Name);
                return false;
            }

            try
            {
                if (rt.SubmitAction(action)) return true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][同步] 有序发送被拒，退回状态通道：" + action.GetType().Name);
                return rt.SubmitStateChange(action);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][同步] 有序发送失败，退回状态通道：" + ex.Message);
                try { return rt.SubmitStateChange(action); } catch { return false; }
            }
        }
    }
}
