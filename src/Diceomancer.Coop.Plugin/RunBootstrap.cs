using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 进局之后的对齐工作 —— **和 AutoPilot 完全无关**，真人玩也照样跑。
    ///
    /// 以前这些事都塞在 `AutoPilot.TickTravel` 里，于是只有开了 `DICE_COOP_AUTO=1` 才会发生：
    /// 种子不广播、地图不推送，两个人各自生成一张地图。这是"流程看起来通了、实际一联机就分叉"
    /// 的根因之一。现在挪到这里，由 `DiceCoopPlugin.Update` 每帧驱动。
    ///
    /// 职责只有两件：
    ///   1. 房主把本局种子发下去；客人采用它（`RunRandom.SetRunSeed`）。
    ///   2. 房主把地图布局推下去；客人按节点逐个改写成本机内容。
    ///
    /// 两条都**只对"已经进局"（地图上有人、角色存在）的机器生效**，主菜单/准备房间里什么都不做。
    /// </summary>
    internal static class RunBootstrap
    {
        /// <summary>已经发过种子的那一局（按 RunSeed 记账，换局会重发）。</summary>
        private static int _seedSentFor = int.MinValue;
        /// <summary>已经推过的章节（按"章名|段数|节点数"记账，同一章只推一次）。</summary>
        private static string _mapSentKey = "";

        /// <summary>本机是否已采用房主种子。</summary>
        private static int _adoptedSeed = int.MinValue;

        private static float _nextCheck;
        private static bool _announced;

        /// <summary>上一帧的名单签名（座位号 + 人数都在里面），用来发现"有人加入 / 掉线回来了"。</summary>
        private static string _lastRosterSig = "";
        private static int _lastRosterCount = -1;

        // ── 反射零件 ─────────────────────────────────────────────
        private static Type _charPlayerType, _mapManagerType, _campaignMgrType;
        private static PropertyInfo _mapInstanceProp;
        private static FieldInfo _mapInstanceField;
        private static MethodInfo _getCurrentNode;
        private static FieldInfo _campaignInstanceField, _campaignSeedField;
        private static bool _resolved;
        private static bool _campaignSeedWritten;     // 房主种子已写进 CampaignManager
        private static bool _seedFieldMissingLogged;  // "字段不存在"只报一次
        private static float _nextSeedTry;

        /// <summary>
        /// 客人一收到房主种子就立刻采用，**不等进局**。
        ///
        /// 为什么必须“立刻”：地图结构（章节、层数、节点数、连线）是进局那一刻按
        /// `CampaignManager.GetCampaignSeed()` 派生的（`WorldRandomSeedUtil.GetChapterSeed`）。
        /// 以前这条采用逻辑挂在 `Tick()` 里、而 `Tick()` 开头有 `if (!InRun()) return;`，
        /// 客人是先按自己那颗种子把图生成出来、再被改成房主种子的 —— 于是
        /// **种子对了、图还是两张**（用户 m09168 / m09254 看到的“节点、路线都不一样”）。
        /// 现在：种子一到就写进 `CampaignManager._campaignRandomSeed` + 世界随机流，
        /// 客人再进局时生成的图就和房主同构，`MapSync` 只需对齐内容。
        /// </summary>
        internal static void AdoptSeedNow()
        {
            if (!RunSync.SeedArrived) return;
            if (RunSync.AmHost) return;
            if (_adoptedSeed == RunSync.HostSeed) return;
            if (!_resolved) Resolve();

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.Session == null) return;

            _adoptedSeed = RunSync.HostSeed;

            // ① 世界随机流（遭遇、起手牌、宝物……）
            try
            {
                rt.Random?.SetRunSeed(RunSync.HostSeed);
                rt.Random?.ResetWorld();
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][进局] 采用世界种子失败：" + ex.Message);
            }

            // ② 战役种子（地图结构由它派生）
            ApplyCampaignSeed();

            DiceCoopPlugin.Log?.LogInfo($"[Coop][进局] 已采用房主的种子 {RunSync.HostSeed}，世界随机流从头开始");
        }

        /// <summary>
        /// 把房主的战役种子写进 `CampaignManager._campaignRandomSeed`（地图结构由它派生）。
        ///
        /// 原来只写一次，而且日志把两种失败混成一句话：「没找到 _campaignRandomSeed」。
        /// 21:52:10 实测的真因是**那一刻 CampaignManager.Instance 还是 null**（客人还没建战役），
        /// 字段本身是好的（`Combat.CampaignManager._campaignRandomSeed`，元数据里查得到）。
        /// 所以现在：拿不到实例就一直重试（`Tick` 驱动），直到写进去为止。
        /// </summary>
        private static void ApplyCampaignSeed()
        {
            if (_campaignSeedWritten) return;
            if (!_resolved) Resolve();

            try
            {
                if (_campaignSeedField == null)
                {
                    if (!_seedFieldMissingLogged)
                    {
                        _seedFieldMissingLogged = true;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][进局] CampaignManager 上确实没有 _campaignRandomSeed 字段，地图结构只能靠推送兜底");
                    }
                    _campaignSeedWritten = true;
                    return;
                }

                object mgr = _campaignInstanceField?.GetValue(null);
                if (mgr == null) return;   // 战役还没建起来，下一帧再试

                _campaignSeedField.SetValue(mgr, RunSync.HostSeed);
                _campaignSeedWritten = true;
                DiceCoopPlugin.Log?.LogInfo(
                    $"[Coop][进局] 已把战役种子写成房主的 {RunSync.HostSeed}（地图结构从这里派生）");
            }
            catch (Exception ex)
            {
                _campaignSeedWritten = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][进局] 写战役种子失败：" + ex.Message);
            }
        }

        /// <summary>每帧推进：战役种子要等 CampaignManager 建好才能写。</summary>
        private static void TickSeed()
        {
            if (_campaignSeedWritten) return;
            if (!RunSync.SeedArrived || RunSync.AmHost) return;
            if (CoopClock.Seconds < _nextSeedTry) return;
            _nextSeedTry = (float)CoopClock.Seconds + 0.3f;
            ApplyCampaignSeed();
        }

        /// <summary>
        /// 房主这一局要用的种子（0 = 还没定）。
        ///
        /// 用户 m09728 定的时序：大家都选好职业、决定开打之后，房主**先**把种子发下去，
        /// 等所有人都确认收到，再统一加载进图。所以种子必须在这一刻就定下来，
        /// 不能等加载完再"补发"。有现成的就用现成的（`RunRandom.RunSeed`），
        /// 没有就自己摇一颗 —— 反正两端都用这一颗，地图就一致。
        /// </summary>
        internal static int HostSeedChoice;

        internal static int EnsureHostSeed()
        {
            if (HostSeedChoice != 0) return HostSeedChoice;
            int fromRun = DiceCoopPlugin.Runtime?.Random?.RunSeed ?? 0;
            HostSeedChoice = fromRun != 0 ? fromRun : new System.Random().Next(1, int.MaxValue);
            return HostSeedChoice;
        }
        internal static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;

            try
            {
                var asm = StaticReferences.GameAssembly();
                foreach (var t in asm.GetTypes())
                {
                    if (t.Name == "CharacterPlayer" && t.Namespace == "Combat") _charPlayerType = t;
                    else if (t.Name == "MapManager" && t.Namespace == "World") _mapManagerType = t;
                    else if (t.Name == "CampaignManager" && t.Namespace == "Combat") _campaignMgrType = t;
                }

                if (_campaignMgrType != null)
                {
                    _campaignInstanceField = _campaignMgrType.GetField("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    _campaignSeedField = _campaignMgrType.GetField("_campaignRandomSeed",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    // 真机实测：`_campaignRandomSeed` 在这版里拿不到（字段可能挪到别处），
                    // 兜底把名字里带 campaign 且是 int 的字段全扫一遍，并把找到的名字写进日志。
                    if (_campaignSeedField == null)
                    {
                        var names = new List<string>();
                        foreach (var f in _campaignMgrType.GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance))
                        {
                            if (f.FieldType != typeof(int)) continue;
                            names.Add(f.Name);
                            if (f.Name.IndexOf("ampaign", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                f.Name.IndexOf("seed", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                _campaignSeedField = f;
                            }
                        }
                        DiceCoopPlugin.Log?.LogInfo("[Coop][进局] CampaignManager 的 int 字段：" + string.Join(",", names.ToArray()));
                    }
                }

                if (_mapManagerType != null)
                {
                    _mapInstanceProp = _mapManagerType.GetProperty("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    _mapInstanceField = _mapManagerType.GetField("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    _getCurrentNode = _mapManagerType.GetMethod("GetCurrentMapNode",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                }

                DiceCoopPlugin.Log?.LogInfo(_charPlayerType != null && _getCurrentNode != null
                    ? "[Coop] ✔ 进局对齐：已就绪（房主发种子 + 发地图，客人照着改）"
                    : "[Coop] ✘ 进局对齐：解析失败，种子/地图不会同步");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 进局对齐解析异常：" + ex.Message);
            }
        }

        /// <summary>本机有没有在局里：角色在 + 地图上有人。</summary>
        private static bool InRun()
        {
            try
            {
                if (_charPlayerType == null) return false;

                var inst = _charPlayerType.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (inst == null || inst.GetValue(null) == null) return false;

                object mgr = null;
                if (_mapInstanceProp != null) mgr = _mapInstanceProp.GetValue(null);
                else if (_mapInstanceField != null) mgr = _mapInstanceField.GetValue(null);
                if (mgr == null) return false;

                var node = _getCurrentNode.Invoke(mgr, null);
                return node != null;
            }
            catch { return false; }
        }

        internal static void Tick()
        {
            if (!_resolved) Resolve();

            TickSeed();   // 战役种子等 CampaignManager 建好才能写（有自己的节流）

            float now = (float)CoopClock.Seconds;
            if (now < _nextCheck) return;
            _nextCheck = now + 0.5f;   // 半秒一次，足够；这些事都不是逐帧的

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.Session == null) return;

            // 种子一到就采用（不等进局）—— 见 AdoptSeedNow 的注释：地图结构是进局那一刻生成的
            AdoptSeedNow();

            if (!InRun()) return;

            if (!_announced)
            {
                _announced = true;
                DiceCoopPlugin.Log?.LogInfo($"[Coop][进局] 两边都进局了，开始对齐（本机种子 {rt.Random?.RunSeed}）");
            }

            bool amHost = RunSync.AmHost;
            int peers = rt.RosterCount;

            // ── 有人加入 / 掉线后回来了 ────────────────────────────
            // 断开再连回来的人手上什么都没有（种子、地图、紫雾），必须把整套状态重发一遍，
            // 所以这里把"只发一次"的去重标记清掉，下面两段会自然重跑。
            string sig = RosterSig(rt);
            if (sig != _lastRosterSig)
            {
                bool grew = _lastRosterSig.Length > 0 && rt.RosterCount > _lastRosterCount;
                _lastRosterSig = sig;
                if (grew)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][进局] 名单变了（" + sig + "），重发一遍世界状态");
                    if (amHost)
                    {
                        _seedSentFor = int.MinValue;   // 种子重发
                        _mapSentKey = "";              // 地图重推
                        EnemySync.Reset();
                    }
                    else if (RunSync.SeedArrived)
                    {
                        _adoptedSeed = int.MinValue;   // 重新采一次房主种子
                    }
                }
                _lastRosterCount = rt.RosterCount;
            }

            // ── 房主：发种子 ──────────────────────────────────────
            if (amHost)
            {
                int seed = rt.Random?.RunSeed ?? 0;
                if (seed != _seedSentFor)
                {
                    _seedSentFor = seed;
                    RunSync.BroadcastSeed(seed);
                }
            }
            else
            {
                AdoptSeedNow();   // 客人：收到种子就用（幂等，重复调用无副作用）
            }

            // ── 房主：推地图 ──────────────────────────────────────
            // 两人各跑各的进程，地图是在各自机器上生成的。种子一致能让**新生成**的地图一致，
            // 但两个人进局的时刻本来就有先后，先发起生成的那张图不受后到的种子影响。
            // 所以还要把房主脚底下这张图的内容推过去，客人按节点 ID 就地改写（不销毁、不重建）。
            if (amHost && peers > 1)
            {
                string key = MapSync.CurrentKey;
                // 只在"图已经长出来"之后才推：刚进局那一瞬地图还是空的/只有 1 个节点，
                // 这时候推过去会把客人那张正常的图覆盖成 1 个节点（21:49:31 实测推了
                // 「1 个节点，402 字节」）。一张真图至少 5 个节点。
                int nodes = 0;
                int slash = key == null ? -1 : key.LastIndexOf('/');
                if (slash >= 0) int.TryParse(key.Substring(slash + 1), out nodes);
                if (key != null && key != _mapSentKey && nodes >= 5)
                {
                    _mapSentKey = key;
                    MapSync.PushIfNeeded(true, "两边进局对齐");
                }
            }
        }

        internal static void Reset()
        {            _seedSentFor = int.MinValue;
            _mapSentKey = "";
            _adoptedSeed = int.MinValue;
            _announced = false;
            _lastRosterSig = "";
            _lastRosterCount = -1;
        }

        /// <summary>名单签名：座位号升序拼起来。人数和"谁在"都体现在这一行里。</summary>
        private static string RosterSig(Diceomancer.Coop.CoopRuntime rt)
        {
            try
            {
                if (rt?.Roster == null || rt.Roster.Count == 0) return "0";
                var copy = new System.Collections.Generic.List<int>(rt.Roster);
                copy.Sort();
                return string.Join(",", copy.ToArray());
            }
            catch { return "?"; }
        }

        internal static string DebugState()
        {
            return $"发种子={_seedSentFor} 采用={_adoptedSeed} 推地图={_mapSentKey}";
        }
    }
}
