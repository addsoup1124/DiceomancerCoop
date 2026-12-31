using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 修「改骰子必崩」（用户实机报的，最高优先级）：
    ///
    /// <code>
    /// NullReferenceException
    ///   at UnityEngine.GameObject.SetActive(GameObject, bool)
    ///   at Card.CardBase.Open3DCollider()
    ///   at RollNumber.RollNumberManager.Open3DCollidersOnCards()
    ///   at RollNumber.RollNumberManager.EnterChooseRNumberMod()
    ///   at RollNumber.RollNumberManager.StartChangeNumberByChaosEffect(...)
    ///   at Command.SubCommandChooseAndChangeRNumberChaos.ResolveSubCommand()
    /// </code>
    ///
    /// ── IL 取证（离线，build\acs.dll）────────────────────────────────────
    /// <code>
    /// CardBase::Open3DCollider   (13 字节)
    ///     0005 ldfld  CardBase::threeDColliderObj
    ///     0006 ldc.i4 1
    ///     000B callvirt UnityEngine.GameObject::SetActive      // ← 没有任何空判断
    /// CardBase::Close3DCollider  (13 字节，同上，ldc.i4 0)
    ///
    /// RollNumberManager::Open3DCollidersOnCards (34 字节)
    ///     = foreach (var c in CardManager.Instance.GetAllPlayerCards()) c.Open3DCollider();
    /// CardManager::GetAllPlayerCards (12 字节)
    ///     = allPlayerCards.ToArray();
    /// RollNumberManager::EnterChooseRNumberMod (120 字节)
    ///     ... 0059 call RollNumberManager::Open3DCollidersOnCards ...
    ///
    /// allPlayerCards 的维护方式（整张 CardManager 的 IL 全扫过一遍）：
    ///     · 只有 GameStartPlayerCardInitial / AfterBattleCleanAllCardsToLibrary **整体清空**它
    ///     · GenerateCardObjFromCardInfo / AddCardToPlayerCards 往里 **Add**
    ///     · **没有任何一处做单张移除** —— RemoveCardFromItsList 只动
    ///       cardLibrary / cardHand / cardGrave / cardStack / cardExerted / cardView
    /// </code>
    ///
    /// 结论：只要有一张牌被 `Destroy` 掉了却还留在 `allPlayerCards` 里，从那一刻起
    /// **每次改骰子**（EnterChooseRNumberMod → Open3DCollidersOnCards）都会撞上这个死引用，
    /// 而我们的`出牌重放`恰恰会造牌（GenerateCardObjFromCardInfo 登记进 allPlayerCards 后销毁）。
    ///
    /// 所以这里做两层：
    ///   ① **前缀补丁**：`Open3DCollider` / `Close3DCollider` 里目标 GameObject 是 null
    ///      （含 Unity 假 null）就直接跳过，绝不让 `SetActive` 抛。（哪怕别的什么原因留下死引用，
    ///      这里也不会再崩）
    ///   ② **自己实现遍历**：`Open3DCollidersOnCards` / `Close3DCollidersOnCards` 换成
    ///      "先把这个列表里的死引用清掉，再逐张开关"，日志里报清楚清掉了几个。
    ///   ③ `Sweep()`：每 2 秒顺手清一次 `allPlayerCards` 里的死引用，`DisableAllCardsColliders` /
    ///      `BattleEnd` / `GetAllUpgradableCardsFromPlayer` 这些同样扫这个列表的地方一起受益。
    /// </summary>
    internal static class CardGuard
    {
        private const float WarnGap = 6f;

        private static bool _resolved;
        private static float _nextWarn;
        private static float _nextSweep;
        private static int _skipCollider;
        private static int _prunedTotal;
        private static int _loopRuns;

        private static Type _cardType;
        private static FieldInfo _colliderField;
        private static MethodInfo _openCollider;
        private static MethodInfo _closeCollider;
        private static Type _managerType;
        private static FieldInfo _managerInstanceField;
        private static PropertyInfo _managerInstanceProp;
        private static FieldInfo _allPlayerCardsField;

        internal static void Install(Harmony harmony)
        {
            Resolve();
            if (_cardType == null || harmony == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][护牌] ✘ 没找到 CardBase，3D 碰撞体保护未安装");
                return;
            }

            int n = 0;
            n += Patch(harmony, _cardType, "Open3DCollider", nameof(OpenPrefix));
            n += Patch(harmony, _cardType, "Close3DCollider", nameof(ClosePrefix));

            var rn = FindType("RollNumberManager");
            n += Patch(harmony, rn, "Open3DCollidersOnCards", nameof(OpenAllPrefix));
            n += Patch(harmony, rn, "Close3DCollidersOnCards", nameof(CloseAllPrefix));

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][护牌] ✔ 已装 " + n + "/4 个补丁（Open3DCollider / Close3DCollider / " +
                "Open3DCollidersOnCards / Close3DCollidersOnCards）—— 改骰子时不再因为死牌/空物体崩");
        }

        private static int Patch(Harmony harmony, Type owner, string method, string prefixName)
        {
            if (owner == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][护牌] 没找到类型，跳过 " + method);
                return 0;
            }
            try
            {
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var target = owner.GetMethod(method, Any, null, Type.EmptyTypes, null);
                if (target == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][护牌] 没找到方法 " + owner.Name + "." + method);
                    return 0;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(
                    typeof(CardGuard).GetMethod(prefixName, BindingFlags.NonPublic | BindingFlags.Static)));
                return 1;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][护牌] 挂 " + method + " 失败：" + ex.Message);
                return 0;
            }
        }

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

                _cardType = Type.GetType("Card.CardBase, Assembly-CSharp") ?? FindType("CardBase");
                if (_cardType == null) return;

                _colliderField = _cardType.GetField("threeDColliderObj", Any);
                // IL 里是 `ldfld GameObject ... SetActive`，类型必须真是 GameObject 才敢用
                if (_colliderField != null && _colliderField.FieldType != typeof(GameObject))
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][护牌] threeDColliderObj 不是 GameObject（" + _colliderField.FieldType.Name +
                        "），只保留遍历侧的保护");
                    _colliderField = null;
                }

                _openCollider = _cardType.GetMethod("Open3DCollider", Any, null, Type.EmptyTypes, null);
                _closeCollider = _cardType.GetMethod("Close3DCollider", Any, null, Type.EmptyTypes, null);

                _managerType = Type.GetType("Combat.CardManager, Assembly-CSharp") ?? FindType("CardManager");
                if (_managerType != null)
                {
                    _managerInstanceField = _managerType.GetField("Instance", AnyStatic);
                    _managerInstanceProp = _managerType.GetProperty("Instance", AnyStatic);
                    _allPlayerCardsField = _managerType.GetField("allPlayerCards", Any);
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][护牌] 初始化失败：" + ex.Message);
            }
        }

        // ── ① 单张牌的前缀补丁 ────────────────────────────────────

        private static bool OpenPrefix(object __instance) => Allow(__instance, true);

        private static bool ClosePrefix(object __instance) => Allow(__instance, false);

        /// <summary>返回 true = 让原方法跑；false = 跳过（目标物体已经没了，SetActive 只会抛）。</summary>
        private static bool Allow(object card, bool open)
        {
            try
            {
                if (_colliderField == null) return true;
                if (card == null) return false;

                var go = _colliderField.GetValue(card) as GameObject;
                // `go != null` 用的是 UnityEngine.Object 的重载：被销毁过的物体在这里就是 false
                if (go != null) return true;

                _skipCollider++;
                Note("[Coop][护牌] 跳过 3D 碰撞体 " + (open ? "开" : "关") +
                     "（目标 GameObject 已不存在，累计 " + _skipCollider + " 次）" + NameOf(card));
                return false;
            }
            catch (Exception ex)
            {
                Note("[Coop][护牌] 单张牌保护异常（放行原方法）：" + ex.Message);
                return true;
            }
        }

        // ── ② 遍历侧：自己跑一遍，跳过并清掉死引用 ──────────────────

        private static bool OpenAllPrefix() => RunLoop(true);

        private static bool CloseAllPrefix() => RunLoop(false);

        /// <summary>返回 true = 我们已经把整件事做完了，原方法不用再跑。</summary>
        private static bool RunLoop(bool open)
        {
            try
            {
                Resolve();
                var list = PlayerCards();
                var m = open ? _openCollider : _closeCollider;
                if (list == null || m == null) return false;

                int pruned = Prune(list);
                int alive = 0, bad = 0;
                // 先拷一份再遍历：原方法自己也可能触发列表变化
                var snapshot = new object[list.Count];
                for (int i = 0; i < snapshot.Length; i++) snapshot[i] = list[i];

                foreach (var c in snapshot)
                {
                    if (!Alive(c)) continue;
                    alive++;
                    try { m.Invoke(c, null); }
                    catch (Exception) { bad++; }
                }

                _loopRuns++;
                if (pruned > 0)
                {
                    _prunedTotal += pruned;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][护牌] " + (open ? "Open" : "Close") + "3DCollidersOnCards：从 allPlayerCards 清掉 " +
                        pruned + " 张已销毁的牌（累计 " + _prunedTotal + " 张），" + alive + " 张正常处理" +
                        (bad > 0 ? "，" + bad + " 张仍失败" : ""));
                }
                else if (bad > 0)
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][护牌] " + (open ? "Open" : "Close") + "3DCollidersOnCards：" + bad + " 张牌开关失败");
                }

                return true;
            }
            catch (Exception ex)
            {
                Note("[Coop][护牌] 遍历保护异常（放行原方法）：" + ex.Message);
                return false;
            }
        }

        // ── ③ 全局保险：定时清死引用 ──────────────────────────────

        /// <summary>
        /// 每 2 秒清一次 `allPlayerCards` 里的死引用。`DisableAllCardsColliders` / `BattleEnd` /
        /// `GetAllUpgradableCardsFromPlayer` 也都在扫这个列表，死引用留着迟早炸在别处。
        /// </summary>
        internal static void Sweep()
        {
            float now = (float)CoopClock.Seconds;
            if (now < _nextSweep) return;
            _nextSweep = now + 2f;

            try
            {
                Resolve();
                var list = PlayerCards();
                if (list == null) return;

                int pruned = Prune(list);
                if (pruned > 0)
                {
                    _prunedTotal += pruned;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][护牌] 定时清理：allPlayerCards 里清掉 " + pruned +
                        " 张已销毁的牌（累计 " + _prunedTotal + " 张）");
                }
            }
            catch (Exception ex)
            {
                Note("[Coop][护牌] 定时清理异常：" + ex.Message);
            }
        }

        /// <summary>清掉列表里的死引用，返回清掉的个数。</summary>
        internal static int Prune(IList list)
        {
            if (list == null) return 0;
            int pruned = 0;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (Alive(list[i])) continue;
                list.RemoveAt(i);
                pruned++;
            }
            return pruned;
        }

        // ── 小工具 ────────────────────────────────────────────────

        private static IList PlayerCards()
        {
            try
            {
                var mgr = Manager();
                if (mgr == null || _allPlayerCardsField == null) return null;
                return _allPlayerCardsField.GetValue(mgr) as IList;
            }
            catch { return null; }
        }

        private static object Manager()
        {
            try
            {
                if (_managerInstanceField != null) return _managerInstanceField.GetValue(null);
                if (_managerInstanceProp != null) return _managerInstanceProp.GetValue(null, null);
            }
            catch { }
            return null;
        }

        /// <summary>真活着吗：null、被 Destroy 过的 Unity 假 null 都算"没了"。</summary>
        internal static bool Alive(object o)
        {
            if (o == null) return false;
            // 静态类型是 UnityEngine.Object，`!=` 走的是 Unity 的重载：被 Destroy 过的物体 → false
            var uo = o as UnityEngine.Object;
            return uo != null;
        }

        private static string NameOf(object card)
        {
            try
            {
                var p = card.GetType().GetProperty("CardName",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var name = p?.GetValue(card, null) as string;
                return string.IsNullOrEmpty(name) ? "" : "：" + name;
            }
            catch { return ""; }
        }

        private static void Note(string message)
        {
            float now = (float)CoopClock.Seconds;
            if (now < _nextWarn) return;
            _nextWarn = now + WarnGap;
            DiceCoopPlugin.Log?.LogWarning(message);
        }

        // ── ④ 复现自测（DICE_COOP_GUARD_TEST=1 才跑）─────────────────

        private static bool _testDone;
        private static float _testNext;

        /// <summary>
        /// 把这套崩溃**原样复现一遍**，看保护有没有接住（只在 `DICE_COOP_GUARD_TEST=1` 时动）：
        ///   1. 用游戏自己的 `GenerateCardObjFromCardInfo` 造一张牌（它会登记进 allPlayerCards）；
        ///   2. 用老代码那样直接 `Destroy(card.gameObject)` —— 这就是当初留下死引用的写法；
        ///   3. 调 `RollNumberManager.Open3DCollidersOnCards()`（用户崩溃栈里的那个方法）。
        /// 打完补丁后：日志里应该看到"清掉 1 张已销毁的牌"，且**没有**NullReferenceException。
        /// </summary>
        internal static void SelfTestTick()
        {
            if (_testDone) return;
            if (Environment.GetEnvironmentVariable("DICE_COOP_GUARD_TEST") != "1") return;
            if (CoopClock.Seconds < _testNext) return;
            _testNext = (float)CoopClock.Seconds + 5f;

            try
            {
                Resolve();
                var list = PlayerCards();
                if (list == null || list.Count == 0) return;   // 还没进战斗/还没有牌，等下一轮

                // ① 拿一张真牌的资源名，造一张一次性的牌
                object template = null;
                for (int i = 0; i < list.Count; i++)
                    if (Alive(list[i])) { template = list[i]; break; }
                if (template == null) return;

                var soName = SoNameOf(template);
                if (string.IsNullOrEmpty(soName))
                {
                    _testDone = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][护牌][自测] 拿不到牌的资源名，跳过复现");
                    return;
                }

                var ghost = CardReplay.Spawn(soName);
                if (ghost == null)
                {
                    _testDone = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][护牌][自测] 造不出复现用的牌（" + soName + "），跳过");
                    return;
                }

                _testDone = true;

                // ② 老写法：直接销毁，不从 allPlayerCards 摘掉 → 留下一个死引用
                UnityEngine.Object.Destroy(ghost.gameObject);
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][护牌][自测] 已用老写法销毁一张「" + soName + "」（故意不摘 allPlayerCards），" +
                    "现在调用 Open3DCollidersOnCards —— 未打补丁的话这里必崩");

                // ③ 触发崩溃点
                var rn = FindType("RollNumberManager");
                var open = rn?.GetMethod("Open3DCollidersOnCards",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object inst = null;
                if (rn != null)
                {
                    inst = rn.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null, null)
                        ?? rn.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                }
                if (open == null || inst == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][护牌][自测] 拿不到 RollNumberManager.Open3DCollidersOnCards，无法复现");
                    return;
                }

                open.Invoke(inst, null);
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][护牌][自测] ✔ Open3DCollidersOnCards 跑完了，没有抛异常 —— 保护生效");
            }
            catch (TargetInvocationException tie)
            {
                _testDone = true;
                DiceCoopPlugin.Log?.LogError(
                    "[Coop][护牌][自测] ✘ 仍然崩了：" + (tie.InnerException ?? tie).GetType().Name +
                    " " + (tie.InnerException ?? tie).Message);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][护牌][自测] 异常：" + ex.Message);
            }
        }

        private static string SoNameOf(object card)
        {
            try
            {
                var comp = card as Component;
                if (comp == null) return "";
                var getSo = comp.GetType().GetMethod("GetLinkedCardSo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var so = getSo?.Invoke(card, null) as UnityEngine.Object;
                return so == null ? "" : so.name;
            }
            catch { return ""; }
        }

        private static Type FindType(string name)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return null;
                foreach (var t in asm.GetTypes())
                    if (t.Name == name || t.FullName == name) return t;
            }
            catch { }
            return null;
        }
    }
}
