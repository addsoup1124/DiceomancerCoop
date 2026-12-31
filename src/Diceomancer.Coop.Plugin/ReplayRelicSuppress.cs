using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 重放时的**遗物触发抑制**。
    ///
    /// ── 为什么需要 ────────────────────────────────────────────────
    /// 队友打出的牌在本机重放时，牌的效果会顺着游戏自己的命令链往下跑，
    /// 而遗物是挂在**本机玩家身上**的：一旦触发，就会改我这台机的血/格挡/能力/充能，
    /// 甚至消耗主动遗物的次数。这会直接违反「重放绝不改本机玩家状态」这条铁律。
    ///
    /// 注意用词：这游戏没有药水（药水是《杀戮尖塔》的），只有**遗物**和**主动遗物**。
    ///
    /// ── 链路（`build\acs.dll` IL 实证，Ilq.exe）──────────────────────
    /// 遗物「被触发」的**唯一汇点**：
    ///   `Relic.RelicHolder::SendTriggerCommand(Relic.RelicEffects.RelicEffect, Trigger.TriggerBase, System.Boolean)`
    ///     方法体只有 `newobj Command.CommandTriggeredRelic::.ctor(holder, effect, trigger, causeBusy, showPopOff)`
    ///     + `pop` —— 而那个 ctor 内部就是 `PlayerCommandHandler.Instance.InsertCommand(...)`，
    ///     **构造即入队**。调用者只有 2 家：
    ///       · `Relic.RelicEffects.RelicBase::RelicActive()`（主动遗物被使用）
    ///       · `Relic.RelicEffects.RelicBase::ChargeAmountReached(TriggerBase)`（充能满自动触发）
    ///     所以按掉它 = 遗物触发命令永远进不了命令队列 = 一定不会被结算。返回值 void、没人 await。
    ///
    /// 触发器那一层（也按掉，挡住"扣充能"这个副作用）：
    ///   `Relic.RelicEffects.RelicEffect::TriggerThisRelicEffect(TriggerBase)`：
    ///     若 `HasTriggerLimit` 就读 `RelicHolderParent.relicChargeRNumber.GetCollapsedNumber(true)`，
    ///     <=0 直接 ret，否则 `SetNumberRegular(n-1, false)` —— **扣充能就发生在这里**。
    ///     调用者只有 `RegisterTrigger` / `UnRegisterTrigger` 注册出去的委托，void。
    ///
    /// 主动遗物：
    ///   `Relic.RelicHolder::TryActiveRelic()`（void, 33B）：`if(!CanBeActive()) ret;` →
    ///     `RelicActive()` → `RelicManager.Instance.ToggleRelicRightClickMenu(false, this)`。
    ///     它**只有 1 个调用者**：`RelicHolder::OnMouseUpAsButton`（也就是玩家点那一下）。
    ///   `Relic.RelicEffects.RelicBase::RelicActive()`（void, 35B）：`ResetChargeAfterTriggered()`
    ///     → `SendTriggerCommand(...)`；调用者 4 家 = `TryActiveRelic` + 3 个 override
    ///     （`RelicDeepThought` / `RelicTheOneDice` / `RelicWritOfMandate`，它们先 call base 再各做自己的事：
    ///     移出遗物 / 扣钱 + 加能力 / 推进「万言书」标记）。
    ///   所以：**`TryActiveRelic` + 每个 override 自己的 `RelicActive` 全部按掉**，
    ///   才能保证「重放期间点主动遗物既不用、也不扣次数、也不扣钱」。
    ///   override 是运行时扫出来的（继承链里有 `Relic.RelicEffects.RelicBase` 的类型），
    ///   不写死类型名 —— 以后游戏加了新主动遗物也会自动跟上。
    ///
    /// 充能增长：
    ///   `Relic.RelicEffects.RelicBase::CountUpCharge(TriggerBase)`（void, 133B）：
    ///   `relicChargeRNumber.SetNumberRegular(n+1,false)` → `UpdateProgressMaterial()`。
    ///   **充能增长的唯一汇点**，调用者只有 `Effects.EffectChargeRelic/<ChargeRelic>d__4::MoveNext`
    ///   （那是 async 状态机，但它只是 `call CountUpCharge; 继续` —— 不 await 这个调用，按掉安全）。
    ///
    /// ── 刻意**没有**按的（按了会断结算链，见 docs/CAST-REPLAY-A.md）──────
    ///   · `Relic.RelicEffects.RelicEffect::ResolveRelicEffect(TriggerBase)` / `ResolveNonInBattleEffect()`
    ///     —— UniTask 状态机（`MoveNext` 里 await `CommandTriggeredRelic/<Execute>d__5`、
    ///     `<BattleOverImmediateResolve>d__9`）。它俩只被已入队的 `CommandTriggeredRelic` 调用，
    ///     上游一按就永远走不到这儿，硬按反而会把别处的 await 挂死。
    ///   · `Command.CommandTriggeredRelic::Execute()`（`<Execute>d__5::MoveNext` 382B）同理：命令队列 await 它。
    ///   · `Effects.EffectChargeRelic::TriggeredApplyEffect/NonInBattleApplyEffect/ChargeRelic`
    ///     —— 都是 UniTask 状态机，按掉会让调用方永远等不到结果。
    ///   这些全部由上面那几个**同步、void、无人 await** 的入口在上游挡住，效果等价且安全。
    /// </summary>
    internal static class ReplayRelicSuppress
    {
        private sealed class Entry
        {
            public string Type;
            public string Method;
            public int Params;      // 用参数个数消歧义（同名重载）
            public string Why;
            public string Tag;      // 日志里显示的 `类型.方法`
            public int Count;
        }

        // 静态写死的 6 个底座入口。
        private static readonly Entry[] Fixed =
        {
            new Entry { Type = "Relic.RelicHolder", Method = "SendTriggerCommand", Params = 3,
                        Why = "遗物触发的唯一出队入口（ctor 里 InsertCommand）" },
            new Entry { Type = "Relic.RelicEffects.RelicEffect", Method = "TriggerThisRelicEffect", Params = 1,
                        Why = "遗物效果触发器（同时会扣充能）" },
            new Entry { Type = "Relic.RelicEffects.RelicBase", Method = "RelicActive", Params = 0,
                        Why = "主动遗物被使用（重置充能 + 发触发）" },
            new Entry { Type = "Relic.RelicEffects.RelicBase", Method = "ChargeAmountReached", Params = 1,
                        Why = "充能满自动触发（重置充能 + 发触发）" },
            new Entry { Type = "Relic.RelicEffects.RelicBase", Method = "CountUpCharge", Params = 1,
                        Why = "充能增长（唯一汇点）" },
            new Entry { Type = "Relic.RelicHolder", Method = "TryActiveRelic", Params = 0,
                        Why = "点击主动遗物（唯一鼠标入口）" },
        };

        private static readonly List<Entry> All = new List<Entry>();
        private static readonly Dictionary<MethodBase, Entry> ByMethod = new Dictionary<MethodBase, Entry>();
        private static int _total;

        // TryActiveRelic 跳过时要顺手把右键菜单关掉，否则菜单会一直挂在屏幕上。
        private static Func<object> _relicManager;      // Relic.RelicManager.Instance
        private static MethodInfo _toggleMenu;          // ToggleRelicRightClickMenu(bool, RelicHolder)
        private static bool _menuTried;

        private static readonly HarmonyMethod PrefixMethod = new HarmonyMethod(
            typeof(ReplayRelicSuppress).GetMethod(nameof(Prefix), BindingFlags.NonPublic | BindingFlags.Static));

        internal static void Install(Harmony harmony)
        {
            var asm = StaticReferences.GameAssembly();
            if (asm == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 遗物抑制装不上：拿不到游戏程序集");
                return;
            }

            foreach (var e in Fixed) Add(harmony, asm, e.Type, e.Method, e.Params, e.Why);

            // 主动遗物的 override 全部扫出来（RelicDeepThought / RelicTheOneDice / RelicWritOfMandate …）
            int overrides = 0;
            try
            {
                var baseType = asm.GetType("Relic.RelicEffects.RelicBase", false);
                if (baseType != null)
                {
                    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    foreach (var t in asm.GetTypes())
                    {
                        if (t == baseType || !baseType.IsAssignableFrom(t)) continue;

                        var m = t.GetMethod("RelicActive", Any | BindingFlags.DeclaredOnly);
                        if (m == null || m.GetParameters().Length != 0) continue;
                        if (!m.IsVirtual || m.GetBaseDefinition() == m) continue;   // 只要真的 override

                        if (Add(harmony, asm, t.FullName, "RelicActive", 0,
                                "主动遗物 " + t.Name + " 的 override（base 之后还有自己的动作）"))
                            overrides++;
                    }
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 扫主动遗物 override 时出错：" + ex.Message);
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][重放] ✔ 遗物抑制：" + All.Count + " 个入口已按下"
                + "（其中主动遗物 override " + overrides + " 个）");
        }

        private static bool Add(Harmony harmony, Assembly asm, string typeName, string methodName, int argc, string why)
        {
            try
            {
                var t = asm.GetType(typeName, false);
                if (t == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 遗物抑制找不到类型：" + typeName);
                    return false;
                }

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic |
                                         BindingFlags.Instance | BindingFlags.Static;
                MethodInfo target = null;
                foreach (var m in t.GetMethods(Any))
                {
                    if (m.Name != methodName) continue;
                    if (m.GetParameters().Length != argc) continue;
                    target = m;
                    break;
                }
                if (target == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 遗物抑制找不到方法：" +
                        typeName + "." + methodName + "/" + argc);
                    return false;
                }

                if (ByMethod.ContainsKey(target)) return false;   // 已按过（override 扫描和写死项撞车）

                var e = new Entry { Type = typeName, Method = methodName, Params = argc, Why = why,
                                    Tag = typeName + "." + methodName };
                harmony.Patch(target, prefix: PrefixMethod);
                ByMethod[target] = e;
                All.Add(e);
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 遗物抑制装失败：" + typeName + "." + methodName
                    + " —— " + ex.Message);
                return false;
            }
        }

        /// <summary>前缀：重放期间遗物一律不触发。返回 false = 原方法不执行。</summary>
        private static bool Prefix(MethodBase __originalMethod, object __instance)
        {
            try
            {
                // ReplayStateWindow 而不是 Replaying：遗物触发属于状态副作用，不吃「本机刚出过牌」的
                // 6 秒豁免（否则两人同时操作时队友那张牌的遗物会在本机再触发一次）。
                if (!CastSync.ReplayStateWindow) return true;    // 正常出牌：遗物照常触发

                Entry e;
                if (!ByMethod.TryGetValue(__originalMethod, out e)) return true;

                e.Count++;
                _total++;

                // 每个入口第一次 + 每 20 次打一行，避免刷屏（"×N" 就是累计次数）
                if (e.Count == 1 || e.Count % 20 == 0)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 已跳过遗物触发 ×" + e.Count
                        + "（" + e.Tag + "）" + " —— " + e.Why + "；本轮共 " + _total + " 次");
                }

                if (e.Method == "TryActiveRelic") CloseRightClickMenu(__instance);

                return false;
            }
            catch
            {
                return true;   // 出岔子就放行，宁可多触发一次也别把游戏卡死
            }
        }

        /// <summary>跳过"用主动遗物"之后，把右键菜单收掉（原方法后半段本来会做这件事）。</summary>
        private static void CloseRightClickMenu(object holder)
        {
            try
            {
                if (!_menuTried)
                {
                    _menuTried = true;
                    var asm = StaticReferences.GameAssembly();
                    var t = asm?.GetType("Relic.RelicManager", false);
                    if (t != null)
                    {
                        _relicManager = InstanceOf(t);
                        _toggleMenu = t.GetMethod("ToggleRelicRightClickMenu",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                }

                var mgr = _relicManager?.Invoke();
                if (mgr != null && _toggleMenu != null && holder != null)
                    _toggleMenu.Invoke(mgr, new object[] { false, holder });
            }
            catch { /* 菜单关不掉不影响正确性 */ }
        }

        private static Func<object> InstanceOf(Type t)
        {
            if (t == null) return null;
            const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            var f = t.GetField("Instance", S);
            if (f != null) return () => f.GetValue(null);

            var p = t.GetProperty("Instance", S);
            if (p != null && p.GetGetMethod(true) != null)
            {
                var g = p.GetGetMethod(true);
                return () => g.Invoke(null, null);
            }
            return null;
        }

        /// <summary>一张牌的重放结束：清计数，并在日志里留下"这张牌到底想触发我几个遗物"。</summary>
        internal static void EndOfCard(string cardDesc)
        {
            if (_total <= 0) return;

            var parts = new List<string>();
            foreach (var e in All)
            {
                if (e.Count <= 0) continue;
                parts.Add(e.Type.Substring(e.Type.LastIndexOf('.') + 1) + "." + e.Method + "×" + e.Count);
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][重放] " + cardDesc + " 的演出结束：遗物触发被跳过 "
                + _total + " 次（" + string.Join("、", parts.ToArray()) + "）");

            foreach (var e in All) e.Count = 0;
            _total = 0;
        }
    }
}
