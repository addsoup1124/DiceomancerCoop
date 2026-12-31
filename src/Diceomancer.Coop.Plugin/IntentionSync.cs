using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Diceomancer.Coop;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 玩家挑怪物下回合意图时发出去的那条动作。
    ///
    /// 为什么不能走 <see cref="CommandMirror"/>：
    /// 玩家点完意图之后游戏造的是
    /// <c>SubCommandChooseIntention(Func&lt;…&gt; action, string titleKey, Color color, bool addToQueue)</c>，
    /// 第一个实参是个**闭包委托**——里面裹着"选了哪条意图"。委托没法序列化，
    /// 命令镜像到这一步就断了。所以这里改成拦**更早的那个入口**：
    /// <c>Combat.IntentionPickManager.PickedAIntention(EnemyIntentionBase)</c>。
    /// 那一刻意图还是一个**具体对象**，能换成"候选表里的第几个"，到对端再换回来。
    /// </summary>
    [Serializable]
    internal class IntentionPickAction
    {
        /// <summary>选中的意图在 `IntentionPickManager._allIntention` 里的下标。</summary>
        public int Slot = -1;

        /// <summary>候选意图的条数（对端用来校验"是不是同一批候选"）。</summary>
        public int CandidateCount = -1;

        /// <summary>人类可读，只用于日志。</summary>
        public string Note;
    }

    /// <summary>怪物特殊意图的同步。</summary>
    internal static class IntentionSync
    {
        internal static int BroadcastCount { get; private set; }
        internal static int RebuiltCount { get; private set; }

        private static MethodInfo _picked;
        private static Type _managerType;

        /// <summary>给 <c>PickedAIntention</c> 挂前缀。返回是否挂上。</summary>
        internal static bool Install(Harmony harmony)
        {
            _managerType = PlatformTypes.Find("Combat.IntentionPickManager");
            if (_managerType == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 找不到 IntentionPickManager，怪物意图选择不会同步");
                return false;
            }

            _picked = _managerType.GetMethod("PickedAIntention",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_picked == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] IntentionPickManager 上没有 PickedAIntention，怪物意图选择不会同步");
                return false;
            }

            try
            {
                harmony.Patch(_picked, prefix: new HarmonyMethod(typeof(IntentionSync).GetMethod(
                    nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)));
                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 怪物意图选择：已挂 PickedAIntention 前缀");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 挂 PickedAIntention 前缀失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 本端玩家挑了意图。**一律放行**（本地立即生效 + 广播），和出牌一个规矩。
        /// </summary>
        private static void Prefix(object __instance, object __0)
        {
            if (CommandSync.ApplyingRemote) return;   // 这是同伴的决定在本地重放，别再发回去

            var rt = CoopHooks.Current;
            if (rt == null) return;

            try
            {
                var action = Capture(__instance, __0);
                if (action == null) return;

                BroadcastCount++;
                DiceCoopPlugin.Log?.LogInfo(
                    $"[Coop] {(rt.IsHost ? "主机" : "客户端")}同步怪物意图选择：{action.Note}");
                Sync.Send(action);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 广播意图选择失败：" + ex.Message);
            }
        }

        private static IntentionPickAction Capture(object manager, object intention)
        {
            if (manager == null || intention == null) return null;

            var list = Candidates(manager);
            if (list == null) return null;

            int slot = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], intention)) { slot = i; break; }
            }
            if (slot < 0)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop] 选中的意图不在候选表里（可能是外部插入的意图），这次选择不同步");
                return null;
            }

            return new IntentionPickAction
            {
                Slot = slot,
                CandidateCount = list.Count,
                Note = $"意图#{slot}/{list.Count}"
            };
        }

        /// <summary>对端重建：从**它自己的**候选表里取出同一个位置，再走同一个入口。</summary>
        internal static ExecuteOutcome ApplyRemote(IntentionPickAction pick)
        {
            if (pick == null) return ExecuteOutcome.Discarded;

            var manager = Singleton(_managerType);
            if (manager == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 本机没有 IntentionPickManager，意图选择跳过");
                return ExecuteOutcome.Discarded;
            }

            var list = Candidates(manager);
            if (list == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 本机读不到意图候选表，意图选择跳过");
                return ExecuteOutcome.Discarded;
            }

            // 候选条数对不上 = 两端已经不同步了。这时候按下标取必然取错，直接退回。
            if (pick.CandidateCount >= 0 && list.Count != pick.CandidateCount)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    $"[Coop] 意图候选条数对不上（同伴 {pick.CandidateCount} 条，本机 {list.Count} 条），" +
                    "这次意图选择跳过 —— 两端可能已经分叉");
                return ExecuteOutcome.Discarded;
            }

            if (pick.Slot < 0 || pick.Slot >= list.Count)
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop] 意图选择的下标越界（候选表变了），跳过");
                return ExecuteOutcome.Discarded;
            }

            var intention = list[pick.Slot];
            if (intention == null) return ExecuteOutcome.Discarded;

            bool prev = CommandSync.ApplyingRemote;
            CommandSync.ApplyingRemote = true;
            try
            {
                _picked.Invoke(manager, new[] { intention });
                RebuiltCount++;
                DiceCoopPlugin.Log?.LogInfo($"[Coop] 同伴的意图选择已重建：{pick.Note}");
                return ExecuteOutcome.Applied;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogError($"[Coop] 重建意图选择抛异常：{ex}");
                return ExecuteOutcome.Failed;
            }
            finally
            {
                CommandSync.ApplyingRemote = prev;
            }
        }

        private static IList Candidates(object manager)
        {
            try
            {
                var f = _managerType.GetField("_allIntention",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f?.GetValue(manager) as IList;
            }
            catch { return null; }
        }

        private static object Singleton(Type t)
        {
            if (t == null) return null;
            try
            {
                var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (p != null) return p.GetValue(null);
                var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                return f?.GetValue(null);
            }
            catch { return null; }
        }
    }
}
