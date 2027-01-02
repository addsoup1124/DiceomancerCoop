using System;
using System.Collections;
using System.Reflection;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// r45：生命周期 P1 的**诊断定向探针**（仅当 `DICE_COOP_LIFECYCLE_PROBE` 含对应 token 且 ResolutionTrace 已启用时运行；
    /// 默认关闭，不改任何同步行为）。目的：为 r44 盘点出的零样本路径提供可控入口。
    ///
    /// token（逗号分隔；`1` 等价于全部）：
    ///   counter_at_resolve  —— 在第一个 CommandResolveCard.Execute 的前缀（resolve 帧已建立后）调用该卡片的
    ///                          真实 `CardBase.CardBeenCountered()`。随后 Execute 自己检查 `IsCardCountered()` 为真，
    ///                          走游戏真实的「被反制」分支（`await CardBeenCountered()` → 不创建 CommandCardFinish → 返回）。
    ///                          期望：`countered_start`（CounteredPrefix，命中 resolve 帧）→ `resolver_complete_no_finish countered=1`
    ///                          → 帧以 `resolver_countered` 关闭。
    ///   gameover_at_finish  —— 在第一个 CommandCardFinish.Execute 的前缀（Finish 正在执行、且仍在 CommandQueue 里）
    ///                          通过反射调用真实 `new CommandGameOver()`（与暂停菜单「放弃本局」同一条构造路径：
    ///                          GameOver() → PlayerCommandHandler.GameOverAndCleanAllCommand() → 清队）。
    ///                          期望：`cleanup_begin reason=gameover_cleanup … running=1 finishes>=1`、`cleanup_candidate … executing=1`
    ///                          → `finish_keep_running`（正在执行的 Finish 不取消）→ `cleanup_confirmed keepRunning>=1`
    ///                          → 该 Finish 继续跑完并 `finish_complete`。
    ///
    /// 说明：这是受控测试入口（与 r43 的 UniTask 探针同一性质），不是对正常对局出现频率的采样；它调用的都是游戏
    /// 自己的真实方法/构造函数，未修改任何同步代码。
    /// </summary>
    internal static partial class ResolutionTrace
    {
        private static bool _lifeProbeParsed;
        private static bool _lifeCounterDone, _lifeGameOverDone;

        private static bool LifeProbeOn(string token)
        {
            try
            {
                string v = Environment.GetEnvironmentVariable("DICE_COOP_LIFECYCLE_PROBE");
                if (string.IsNullOrEmpty(v)) return false;
                if (v == "1") return true;
                return v.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        /// <summary>r45：CommandResolveCard.Execute 前缀末尾（resolve 帧已建立）。</summary>
        private static void LifecycleProbeOnResolveStart(object resolveCmd)
        {
            if (!_enabled || _lifeCounterDone) return;
            if (!LifeProbeOn("counter_at_resolve")) return;
            _lifeCounterDone = true;
            try
            {
                object card = CardOf(resolveCmd);
                if (card == null) { Emit("lifecycle_probe_error", -1, -1, "counter_at_resolve: card=null"); return; }
                var m = card.GetType().GetMethod("CardBeenCountered", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m == null) { Emit("lifecycle_probe_error", -1, -1, "counter_at_resolve: CardBeenCountered missing"); return; }
                Emit("lifecycle_probe_counter_inject", -1, -1,
                    "card=" + NameOf(card) + " resolve=" + ObjId(resolveCmd) +
                    " note=r45 探针在 CommandResolveCard.Execute 前缀调用真实 CardBase.CardBeenCountered()；Execute 随后会走真实反制分支");
                m.Invoke(card, null);
            }
            catch (Exception ex) { Emit("lifecycle_probe_error", -1, -1, "counter_at_resolve " + ex.GetType().Name + ":" + ex.Message); }
        }

        /// <summary>r45：CommandCardFinish.Execute 前缀（Finish 正在执行、仍在队列中）。</summary>
        private static void LifecycleProbeOnFinishStart(object finishCmd)
        {
            if (!_enabled || _lifeGameOverDone) return;
            if (!LifeProbeOn("gameover_at_finish")) return;
            _lifeGameOverDone = true;
            try
            {
                // 注：不能直接 `new CommandGameOver()` —— 插件自己的 DeathSync.GameOverPrefix 会在联机（队友活着）时
                // 有意拦掉这个构造（"有人还活着就不算失败"）。而 `CommandGameOver.GameOver()` 里真正做清队的
                // 就是这一句 `PlayerCommandHandler.Instance.GameOverAndCleanAllCommand()`；这里直接调用同一个真实方法，
                // 走同一组清理挂点（CleanupPrefix/Postfix，reason=gameover_cleanup）。
                object handler = HandlerInstance();
                if (handler == null) { Emit("lifecycle_probe_error", -1, -1, "gameover_at_finish: PlayerCommandHandler.Instance=null"); return; }
                var m = handler.GetType().GetMethod("GameOverAndCleanAllCommand",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m == null) { Emit("lifecycle_probe_error", -1, -1, "gameover_at_finish: GameOverAndCleanAllCommand missing"); return; }
                Emit("lifecycle_probe_gameover_inject", -1, -1,
                    "finishObj=" + ObjId(finishCmd) + " via=PlayerCommandHandler.GameOverAndCleanAllCommand" +
                    " note=r45 探针在 Finish.Execute 前缀调用真实 GameOverAndCleanAllCommand()（CommandGameOver.GameOver 内部同一句；new CommandGameOver() 被 DeathSync.GameOverPrefix 有意拦截，故直接调清理方法）");
                m.Invoke(handler, null);
                Emit("lifecycle_probe_gameover_injected", -1, -1, "note=GameOverAndCleanAllCommand() 返回；清队已发生（见上方 cleanup_* / finish_keep_running）");
            }
            catch (Exception ex) { Emit("lifecycle_probe_error", -1, -1, "gameover_at_finish " + ex.GetType().Name + ":" + ex.Message); }
        }
    }
}
