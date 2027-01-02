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
        /// **历史方法（r48 更正：当前没有调用方，勿按旧注释理解现状）**。
        ///
        /// 2026-12-31（r24/r27）曾把敌人血量设值（EnemyHpSet，kind 39）与伤害变化量（EnemyHpDelta，kind 40）
        /// 改走本方法（`SubmitAction` → ActionLog 定序）。但第 30 轮（r30 @#76-#78）实测：只定序 HP 报文、
        /// 不定序产生 HP 的出牌结算，会制造新的语义分叉（B 的伤害回传被自回声过滤丢弃、A 的设值插入同一段
        /// → 差 4 血）→ **HP 设值与伤害变化量已回退到 Control 通道**（见 `EnemySync.EmitHpSet`、
        /// `DamageEvents` 的 `Sync.Send(...)`；`EnemyHpDeltaBatch` kind 42 同样走 Control）。
        /// 本方法因此成为死代码；`IsValueKind` 白名单含 23/39、不含 40/42，所以 Control 的 LWW 也不作用于
        /// kind 40/42。跨类型 HP 因果顺序（kind 23 全量 vs kind 42 增量）目前没有共享 revision，见 findings r47/r48。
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
