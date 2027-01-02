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
    ///   counter_at_resolve  —— r46 修正：不再调用 `CardBase.CardBeenCountered()`（它会走 RuleManager 的
    ///                          `CardCantBeCountered` 分支并可能产生额外反馈；虽然它只是 void 置位、与
    ///                          `CommandResolveCard.CardBeenCountered()` 同名但不同类，探针仍应避免调用任何游戏方法）。
    ///                          改为**直接置卡片的 `_isCountered = true` 标记**，让原始 `CommandResolveCard.Execute`
    ///                          自己检查 `IsCardCountered()` 为真，走且仅走一次游戏真实的反制分支
    ///                          （`await this.CardBeenCountered()` → 不创建 CommandCardFinish → 返回）。
    ///                          期望：`countered_start`（CounteredPrefix，命中 resolve 帧）→ `resolver_complete_no_finish countered=1`
    ///                          → 帧以 `resolver_countered` 关闭。
    ///   gameover_at_finish  —— 在第一个 CommandCardFinish.Execute 的前缀（Finish 正在执行、且仍在 CommandQueue 里）
    ///                          反射调用真实 `PlayerCommandHandler.GameOverAndCleanAllCommand()`（`CommandGameOver.GameOver()`
    ///                          内部做清队的那一句；**不经过** `new CommandGameOver()` 构造——联机队友活着时该构造会被
    ///                          插件 `DeathSync.GameOverPrefix` 有意拦截）。
    ///                          期望：`cleanup_begin reason=gameover_cleanup … running=1 finishes>=1`、`cleanup_candidate … executing=1`
    ///                          → `finish_keep_running`（正在执行的 Finish 不取消）→ `cleanup_confirmed keepRunning>=1`
    ///                          → 该 Finish 继续跑完并 `finish_complete`。
    ///
    /// 说明：这是受控测试入口（与 r43 的 UniTask 探针同一性质），不是对正常对局出现频率的采样；它只置 `_isCountered`
    /// 标记或调用游戏自己的 `GameOverAndCleanAllCommand()`，未修改任何同步代码。
    /// r46 修正：反制探针不再调用 `CardBase.CardBeenCountered()`；`gameover_at_finish` 注释改为实际实现
    /// （直接调 `PlayerCommandHandler.GameOverAndCleanAllCommand()`，不经过 `new CommandGameOver()`）。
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

        /// <summary>r47：逐级遍历 BaseType 找实例字段（`GetField` 不返回基类 private 字段）；declType 返回声明类型。</summary>
        private static FieldInfo FindInstanceFieldInHierarchy(Type t, string name, out Type declType)
        {
            declType = null;
            try
            {
                const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    var f = cur.GetField(name, F);
                    if (f != null) { declType = cur; return f; }
                }
            }
            catch { }
            return null;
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
                // r46：只置标记，不调用任何游戏方法。`CommandResolveCard.Execute` 自己会检查 `IsCardCountered()`
                // 并调用它自己的 async `CardBeenCountered()`（与 CardBase.CardBeenCountered 同名不同类）。
                // r47：`_isCountered` 是 `CardBase` 的 private 字段，而运行时对象是派生类；`GetField` 不返回基类
                // private 字段 → 逐级遍历 BaseType 找声明类型（不依赖具体卡牌的运行时类型），并回读确认写入生效。
                Type declType = null;
                FieldInfo f = FindInstanceFieldInHierarchy(card.GetType(), "_isCountered", out declType);
                if (f == null || f.FieldType != typeof(bool))
                {
                    Emit("lifecycle_probe_error", -1, -1, "counter_at_resolve: _isCountered(bool) not found in type hierarchy of " + card.GetType().FullName);
                    return;
                }
                f.SetValue(card, true);
                bool verify = false;
                try { verify = f.GetValue(card) is bool && (bool)f.GetValue(card); } catch { }
                if (!verify)
                {
                    Emit("lifecycle_probe_error", -1, -1, "counter_at_resolve: _isCountered SetValue 回读不是 true（declType=" + (declType != null ? declType.Name : "?") + "）");
                    return;
                }
                // r48：inject 事件移到回读验证成功之后（GPT 复审 §2：避免写入失败时先出现 inject 再出现 error）。
                Emit("lifecycle_probe_counter_inject", -1, -1,
                    "card=" + NameOf(card) + " runtimeType=" + card.GetType().Name + " declType=" + (declType != null ? declType.Name : "?") +
                    " resolve=" + ObjId(resolveCmd) +
                    " note=r48 探针仅置 CardBase._isCountered=true（不调用游戏方法；逐级 BaseType 定位并回读确认）；随后 Execute 自己检查 IsCardCountered() 并走一次真实反制分支");
                Emit("lifecycle_probe_counter_verify", -1, -1,
                    "card=" + NameOf(card) + " declType=" + (declType != null ? declType.Name : "?") + " _isCountered=true (readback ok)");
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
