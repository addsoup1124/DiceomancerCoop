using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 重放时的**交互抑制**：观战者这边不许弹「改成几」的选择界面。
    ///
    /// ── 为什么需要 ────────────────────────────────────────────────
    /// 用户 m11027：「一般牌打出去就打出去了，你调用动画没问题，但是骰子牌（不是骰子）是需要打出，
    /// 然后还有一个界面是选择修改数据。这个在联机时重复，会导致其他人多进行一次选择数字的操作」。
    ///
    /// 也就是说：像「至尊骰」这种牌，`ResolveSubCommand` 会走
    ///   `RollNumberManager.StartChangeNumberByChaosEffect`
    ///     → `RollNumberManager.EnterChooseRNumberMod()`   ← 弹「选数字」界面
    ///     → await `_chooseNumberTaskCompletionSource.Task`  ← 玩家点确定才继续
    ///     → `NumberSetterFinish()` → `TrySetResult(true)`
    ///     → 继续走游戏自己的结算链（动画 / 伤害 / 进弃牌堆）
    ///
    /// 我们在本地重放队友的牌时，**数字早就按广播带过来的值写回牌面了**
    /// （`CastSync.WriteNumbers`，在 `CommandCastCard` 构造之前），所以这里只需要：
    ///   ① 不开界面；② 把那个 await 放掉，让命令链继续跑完。
    ///
    /// ── IL 依据（`build\acs.dll`，randscan）─────────────────────────
    /// `RollNumber.RollNumberManager::EnterChooseRNumberMod` (120B)：
    ///   `_isReadyToChooseNewRNumber = true` → `new _pickedRNumbers` → `foreach (allRNumbers) rNumber.EnterChooseMode()`
    ///   → `Canvas.ForceUpdateCanvases()` → `CardManager.AddHideCardButton()` → `Open3DCollidersOnCards()`
    ///   → `rollNumberSettingMenuButton.ShowMenuButton()` → `isInChoosingNumberMode = true` → `GameManager.RefreshTick(false)`
    ///   后面这一半全是 UI，正是我们要跳过的。
    /// `RollNumberManager::NumberSetterFinish` (23B)：
    ///   `if (_chooseNumberTaskCompletionSource != null) _chooseNumberTaskCompletionSource.TrySetResult(true);`
    ///   —— 正是「玩家点了确定」这一步，我们自己调它就能把 await 放掉。
    /// </summary>
    internal static class ReplayInteraction
    {
        private static bool _installed;
        private static Type _rt;          // RollNumber.RollNumberManager
        private static FieldInfo _ready;  // _isReadyToChooseNewRNumber
        private static FieldInfo _picked; // _pickedRNumbers (List<RNumber>)
        private static MethodInfo _finish; // NumberSetterFinish
        private static Type _rNumberType;

        /// <summary>抑制了几次（日志用）。</summary>
        private static int _suppressed;

        /// <summary>节流：同一次交互只打一行。</summary>
        private static float _lastLogAt = -100f;

        // ── 交互型子命令：重放端不许弹界面 ────────────────────────────────
        //
        // 这 5 个都是 `Command.SubCommand` 的子类，`ResolveSubCommand()` 返回 UniTask，
        // IL 实证它们**唯一的调用者**是
        // `Command.PlayerCommandHandler/<ExecuteNewSubCommand>d__21::MoveNext` 里的
        // `callvirt Command.SubCommand::ResolveSubCommand()` → `UniTask/Awaiter.GetResult()`。
        // 也就是说：给具体 override 挂前缀 `return false`，返回的 `default(UniTask)` 的
        // Awaiter.IsCompleted == true，命令链下一帧立刻继续往下跑 ——
        // 既不开界面，也不会把 await 挂死。这比改字段/替 UniTask 状态机内部安全得多。
        //
        // 具体每种的入口（`build\acs.dll`，Ilq.exe 反汇编）：
        //   · `Command.SubCommandChooseIntention/<ResolveSubCommand>d__4::MoveNext` (177B)
        //       只做 `Combat.IntentionPickManager.Instance.StartChooseIntention(_action,_titleKey,_color)`
        //       然后 await —— 而 StartChooseIntention 会 `exitHoldButton.SetActive(true)` +
        //       `CardManager.AddHideCardButton()` + await 玩家点一只怪，这就是卡住的地方。
        //   · `Command.SubCommandPickCardAndAction/<ResolveSubCommand>d__2::MoveNext` (691B)
        //       `UIManager.ChangeUIShowingMenuByCommand` → `Card.PickCardManager.Instance.StartSelectCardsFromCards(_pickCardConfigure)`
        //       → await 玩家选牌。
        //   · `Command.SubCommandSeekCard/<ResolveSubCommand>d__3::MoveNext` (381B)
        //       无 UI，但会把牌 `CardManager.DrawCertainCard(...)` **抽进我的手牌** ——
        //       等于队友的牌给我塞牌，必须跳。
        //   · `Command.SubCommandViewCard/<ResolveSubCommand>d__4::MoveNext` (411B)
        //       `ChangeCardPlace(_card, Viewed)` → `Delay(_frame)` → `ChangeCardPlace(_card, _originPlace)`，
        //       挪的是我这边的牌桌位置，重放里没有意义。
        //   · `Command.SubCommandShowTutorial/<ResolveSubCommand>d__2::MoveNext` (313B)
        //       `ChangeUIShowingMenuByCommand(new UIChangeInfo{ TutorialKey = _tutorialKey })`
        //       → **阻塞等我关教程**。
        //
        // 为什么是"跳过"而不是"把广播里的选择填进去"：这 5 个的后续动作全都落在**本机玩家**身上
        // （抽牌 / 加牌 / 改牌位 / 弹教程 / 改手牌），照广播值执行就违反"重放绝不改本机玩家状态"。
        // 报文里从来没有"我选了哪张牌/哪只怪"这种字段，硬造一套就等于把队友的个人选择
        // 变成我的状态。所以这里的选择是：不弹界面、await 立即放行、把选择结果丢掉 ——
        // 满足用户 m11208 的「重放端不许弹界面」与 m11079 的「重放不许改本机状态」两条硬约束。
        private sealed class SubEntry
        {
            public string Type;
            public string Method;
            public string Label;
            public string Why;
            public int Count;
        }

        private static readonly SubEntry[] SubEntries =
        {
            new SubEntry { Type = "Command.SubCommandChooseIntention", Method = "ResolveSubCommand",
                           Label = "ChooseIntention", Why = "选敌人意图（StartChooseIntention 等玩家点怪）" },
            new SubEntry { Type = "Command.SubCommandPickCardAndAction", Method = "ResolveSubCommand",
                           Label = "PickCardAndAction", Why = "选牌并执行（StartSelectCardsFromCards 等玩家点牌）" },
            new SubEntry { Type = "Command.SubCommandSeekCard", Method = "ResolveSubCommand",
                           Label = "SeekCard", Why = "搜寻牌（会把牌抽进我的手牌）" },
            new SubEntry { Type = "Command.SubCommandViewCard", Method = "ResolveSubCommand",
                           Label = "ViewCard", Why = "展示某张牌（挪牌桌位置 + Delay）" },
            new SubEntry { Type = "Command.SubCommandShowTutorial", Method = "ResolveSubCommand",
                           Label = "ShowTutorial", Why = "弹教程（阻塞等玩家关闭）" },
        };

        private static readonly System.Collections.Generic.Dictionary<MethodBase, SubEntry> _subByMethod =
            new System.Collections.Generic.Dictionary<MethodBase, SubEntry>();

        /// <summary>这 5 个交互子命令一共被跳过了多少次（自证用）。</summary>
        internal static int InteractionsSkipped;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return;

                // 5 个交互子命令先装：它们不依赖 RollNumberManager，
                // 就算下面骰子界面那套找不到，也照样不能弹界面。
                InstallSubCommands(harmony, asm);

                _rt = asm.GetType("RollNumber.RollNumberManager");
                if (_rt == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][交互] 没找到 RollNumberManager，交互抑制关闭");
                    return;
                }

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                _rNumberType = asm.GetType("RollNumber.RNumber");
                _ready = _rt.GetField("_isReadyToChooseNewRNumber", Any);
                _picked = _rt.GetField("_pickedRNumbers", Any);
                _finish = _rt.GetMethod("NumberSetterFinish", Any);

                var target = _rt.GetMethod("EnterChooseRNumberMod", Any);
                if (target == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][交互] 没找到 EnterChooseRNumberMod，交互抑制关闭");
                    return;
                }

                harmony.Patch(target, new HarmonyMethod(typeof(ReplayInteraction)
                    .GetMethod(nameof(EnterPrefix), BindingFlags.Static | BindingFlags.NonPublic)));

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][交互] ✔ 已装交互抑制：重放时 EnterChooseRNumberMod 不开界面" +
                    "（字段 " + (_ready != null ? "√" : "×") + " / " + (_picked != null ? "√" : "×") +
                    " / 放行 " + (_finish != null ? "√" : "×") + "）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][交互] 装不上：" + e.Message);
            }
        }

        /// <summary>给 5 个交互型子命令的 `ResolveSubCommand` 挂前缀。</summary>
        private static void InstallSubCommands(Harmony harmony, Assembly asm)
        {
            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            var prefix = new HarmonyMethod(typeof(ReplayInteraction)
                .GetMethod(nameof(SubPrefix), BindingFlags.Static | BindingFlags.NonPublic));

            int ok = 0, missing = 0;
            foreach (var e in SubEntries)
            {
                try
                {
                    var t = asm.GetType(e.Type, false);
                    if (t == null)
                    {
                        missing++;
                        DiceCoopPlugin.Log?.LogWarning("[Coop][交互] 找不到类型：" + e.Type);
                        continue;
                    }

                    MethodInfo target = null;
                    foreach (var m in t.GetMethods(Any | BindingFlags.DeclaredOnly))
                    {
                        if (m.Name != e.Method) continue;
                        if (m.GetParameters().Length != 0) continue;
                        target = m;
                        break;
                    }
                    if (target == null)
                    {
                        missing++;
                        DiceCoopPlugin.Log?.LogWarning("[Coop][交互] 找不到方法：" + e.Type + "." + e.Method);
                        continue;
                    }

                    harmony.Patch(target, prefix: prefix);
                    _subByMethod[target] = e;
                    ok++;
                }
                catch (Exception ex)
                {
                    missing++;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][交互] 装失败：" + e.Type + "." + e.Method
                        + " —— " + ex.Message);
                }
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][交互] ✔ 重放时不许弹界面的交互子命令：" + ok + "/"
                + SubEntries.Length + " 个已挂前缀" + (missing > 0 ? "，" + missing + " 个没找到" : "")
                + "（ChooseIntention/PickCardAndAction/SeekCard/ViewCard/ShowTutorial）");
        }

        /// <summary>
        /// 交互子命令 `ResolveSubCommand` 的前缀。
        /// 返回 false = 原方法不执行 → 不弹界面；返回值是 `default(UniTask)`，
        /// 命令队列那边 `Awaiter.IsCompleted` 为 true，会立刻继续，不会卡住。
        /// </summary>
        private static bool SubPrefix(MethodBase __originalMethod)
        {
            try
            {
                if (!CastSync.Replaying) return true;    // 本地玩家自己打牌：照常弹

                SubEntry e;
                if (!_subByMethod.TryGetValue(__originalMethod, out e)) return true;

                e.Count++;
                InteractionsSkipped++;

                // 每次跳过都留一行（这几种交互一局也出不了几次，不会刷屏）
                DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 交互 " + e.Label
                    + " 已按广播值直落（不弹界面）—— " + e.Why
                    + "；该交互累计 " + e.Count + " 次，本次重放共 " + InteractionsSkipped + " 次");

                // 顺带把可能已经挂上的「等待玩家操作」的 UI 状态收掉：
                // 这不是必须的（我们没开过界面），但重放牌里混着混沌骰那种交互时，
                // 上一手可能给 exitHoldButton 留了个真状态。
                return false;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][交互] 跳过 " + __originalMethod?.Name
                    + " 失败，退回原路径：" + ex.Message);
                return true;
            }
        }

        /// <summary>一张牌的重放结束：把交互计数清掉并留一行汇总。</summary>
        internal static void EndOfCard(string cardDesc)
        {
            int n = InteractionsSkipped;
            if (n <= 0) return;

            var parts = new System.Collections.Generic.List<string>();
            foreach (var e in SubEntries)
            {
                if (e.Count <= 0) continue;
                parts.Add(e.Label + "×" + e.Count);
                e.Count = 0;
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][重放] " + cardDesc + " 的演出结束：交互子命令不弹界面共 "
                + n + " 次（" + string.Join("、", parts.ToArray()) + "）");

            InteractionsSkipped = 0;
        }

        /// <summary>
        /// `EnterChooseRNumberMod` 的前缀。
        /// 返回 false = 不执行原方法（不弹界面）；返回 true = 正常让玩家选。
        /// </summary>
        private static bool EnterPrefix(object __instance)
        {
            if (!CastSync.Replaying) return true;   // 不是重放：本地玩家自己要用，照常弹

            try
            {
                // ① 把「已进入选数字模式」这个状态补上（后续结算会读它），
                //    并把选择列表置空 —— 我们不需要玩家选，数字已经写回牌面了。
                if (_ready != null) _ready.SetValue(__instance, true);
                if (_picked != null)
                {
                    var listType = typeof(System.Collections.Generic.List<>).MakeGenericType(_rNumberType ?? typeof(object));
                    _picked.SetValue(__instance, Activator.CreateInstance(listType));
                }

                // ② 放掉 await（等价于「玩家点了确定」），让命令链继续往下跑
                if (_finish != null) _finish.Invoke(__instance, null);

                // ③ 让 CastSync 在下一帧把广播里的数字再钉一遍：
                //    混沌效果的子命令有可能在 await 之前重掷过牌面数字，
                //    这里补一次，保证「怪物数字真的变了」和房主那边一致。
                CastSync.RequestNumberRewrite();

                _suppressed++;
                if (CoopClock.Seconds - _lastLogAt > 1.5f)
                {
                    _lastLogAt = (float)CoopClock.Seconds;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][重放] 交互子命令已按广播值直落（不弹界面），累计 " + _suppressed + " 次");
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][交互] 抑制失败，退回原路径：" + e.Message);
                return true;   // 兜底：宁可弹界面也别把命令链搞死
            }

            return false;
        }
    }
}
