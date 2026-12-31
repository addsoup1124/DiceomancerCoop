using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 观战重播：把队友打出的那张牌，在**本机**用游戏自己的资源造出来，并播一次施放动画。
    ///
    /// 用户 m06863 的原话：「也不是把牌画出来，而是打出牌本身就有一个动画，你把其他玩家打出的牌
    /// 数据调用过来，然后模拟打出，再播放对应动画。这个是要做的，也许后期有可能做到观战模式，
    /// 也得靠这个。」
    ///
    /// 依据（IL 实测）：
    ///   · `Card.CardSo::get_CardInfo()` → `CardInfo`（百科全书里那份数据）
    ///   · `Combat.CardManager::GenerateCardObjFromCardInfo(CardInfo, Vector3, OwnerShip, Single, Single)`
    ///     → 造一个真的 `CardBase`（带卡图、带动画路径）
    ///   · `Card.CardBase::CardCasted()` → 打出去的那套表现
    ///
    /// 关键：**只播表现，绝不让它结算**。所以不调 `CardResolve()`、
    /// 不入 `CommandQueue`、不碰任何数值 —— 数值由 `EnemySync` / `PlayerStateSync` 按变化量同步。
    /// </summary>
    internal static class CardReplay
    {
        private static bool _failed;
        private static Type _cardSoType;
        private static Type _cardManagerType;
        private static PropertyInfo _soCardInfo;
        private static MethodInfo _generateAt;
        private static readonly Dictionary<string, object> _soByName = new Dictionary<string, object>();
        private static bool _soIndexed;

        /// <summary>
        /// 正在"造我们自己的重放牌"。<see cref="ReplaySandbox"/> 只在它为真时放行
        /// `CardManager.GenerateCardObjFromCardInfo`（否则连演出的牌都造不出来）。
        /// </summary>
        internal static bool Spawning;

        internal static void Resolve()
        {
            try
            {
                _cardSoType = FindType("CardSo");
                _cardManagerType = FindType("CardManager");
                if (_cardSoType == null || _cardManagerType == null) { _failed = true; return; }

                _soCardInfo = _cardSoType.GetProperty("CardInfo",
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);

                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                foreach (var m in _cardManagerType.GetMethods(Any))
                {
                    if (m.Name != "GenerateCardObjFromCardInfo") continue;
                    if (m.GetParameters().Length == 5) { _generateAt = m; break; }
                }

                DiceCoopPlugin.Log?.LogInfo(_generateAt != null
                    ? "[Coop] ✔ 观战重播：已就绪（用百科全书的卡图再造一张，播施放动画，不结算）"
                    : "[Coop] ⚠ 观战重播：没找到 GenerateCardObjFromCardInfo/5，重播关闭");
            }
            catch (Exception e)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 观战重播初始化失败：" + e.Message);
            }
        }

        /// <summary>
        /// 只播表现的那条老路（**不结算**）。
        ///
        /// 现在正常流程已经不走这里了：`CastSync` 会用 <see cref="Spawn"/> 造卡、
        /// 再交给游戏自己的 `CommandCastCard` 链路真结算一遍，动画由那条链路自己触发。
        /// 保留它只作**兜底**：万一命令链路起不来，至少让玩家看见牌被打出来了。
        /// </summary>
        internal static void Play(int fromSeat, string cardSoName)
        {
            if (fromSeat == DiceCoopPlugin.LocalPeerIndex) return;

            // 兜底重放也要造牌。只有 `DICE_COOP_CASTREPLAY=off`（连牌都不造）时才拦；
            // `=0` 是"只播动画"档，这条路正是它要走的。见 `CastSync.SpawnCards`。
            if (!CastSync.SpawnCards)
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][重播] P" + fromSeat + " 打出「" + cardSoName +
                                            "」（重放已关闭，只播报，不造牌）");
                return;
            }

            bool visible = DeathSync.SelfDown || BattleScope.SameBattleAs(fromSeat);
            if (!visible) return;

            var card = Spawn(cardSoName);
            if (card == null) return;

            Announce(card, fromSeat, cardSoName);
            // 不能直接 `Destroy(card.gameObject, 2.5f)`：`GenerateCardObjFromCardInfo` 已经把它登记进
            // `allPlayerCards`，而游戏**从不**把单张牌从这里移除 → 销毁后留一个死引用，
            // 之后每次改骰子（Open3DCollidersOnCards）就 NullReferenceException。
            // 交给 `CastSync` 的回收流程：先从 allPlayerCards 摘掉，再让游戏自己 RemoveCardFromGame。
            CastSync.Track(card, 2.5f);
        }

        /// <summary>
        /// 用游戏自己的资源造一张**真的** `CardBase`（带卡图、带数字、带动画路径），
        /// 摆到手牌区下方，等调用方接手。返回 null 表示造不出来。
        ///
        /// 注意：`GenerateCardObjFromCardInfo` 会把它登记进 `allGameCards`（`OwnerShip.Player`
        /// 时还进 `allPlayerCards`）。**用完必须回收**，否则会变成一张幽灵牌污染弃牌堆 ——
        /// `CastSync.Tick()` 负责调 `CardManager.RemoveCardFromGame` 收掉。
        /// </summary>
        internal static Component Spawn(string cardSoName)
        {
            try
            {
                if (_failed || _generateAt == null) return null;
                if (string.IsNullOrEmpty(cardSoName)) return null;

                object so = FindSo(cardSoName);
                if (so == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重播] 百科全书里找不到这张牌：" + cardSoName);
                    return null;
                }
                object info = _soCardInfo?.GetValue(so, null);
                if (info == null) return null;

                object mgr = Manager();
                if (mgr == null) return null;

                // 从手牌区下方飞出去 —— 位置随便给一个"手牌中间偏上"
                var pos = new Vector3(0f, -3.2f, 0f);
                // 造牌期间要放行 CardManager.GenerateCardObjFromCardInfo（别的路径一律按下）：
                // 否则「重放演出」的抑制面会把自己要演的那张牌也挡掉。
                Spawning = true;
                try
                {
                    return _generateAt.Invoke(mgr, new object[] { info, pos, CardOwnerShip(), 1f, 0.25f }) as Component;
                }
                finally
                {
                    Spawning = false;
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重播] 造卡失败：" + e.Message);
                return null;
            }
        }

        /// <summary>显式播一次"被打出"的表现（`CardCasted`）。只给兜底路径用 —— 正常链路里会播两遍。</summary>
        internal static void Announce(Component card, int seat, string cardSoName)
        {
            if (card == null) return;
            try
            {
                var casted = card.GetType().GetMethod("CardCasted",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                casted?.Invoke(card, null);

                DiceCoopPlugin.Log?.LogInfo("[Coop][重播] P" + seat + " 打出「"
                                            + (string.IsNullOrEmpty(cardSoName) ? "?" : cardSoName) + "」（仅表现）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重播] 播表现失败：" + e.Message);
            }
        }

        private static object Manager()
        {
            try
            {
                var p = _cardManagerType.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                return p != null ? p.GetValue(null, null)
                     : _cardManagerType.GetField("Instance",
                         BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
            }
            catch { return null; }
        }

        private static object CardOwnerShip()
        {
            try
            {
                var t = FindType("OwnerShip");
                if (t == null || !t.IsEnum) return 0;
                var names = Enum.GetNames(t);
                foreach (var n in names)
                    if (n == "Player") return Enum.Parse(t, n);
                return Enum.Parse(t, names.Length > 0 ? names[0] : "0");
            }
            catch { return 0; }
        }

        /// <summary>按资源名（`CardSo.cardName`）在游戏里反查那份百科数据。</summary>
        private static object FindSo(string name)
        {
            try
            {
                if (!_soIndexed)
                {
                    _soIndexed = true;
                    foreach (var o in UnityEngine.Resources.FindObjectsOfTypeAll(_cardSoType))
                    {
                        if (o == null) continue;
                        var f = _cardSoType.GetField("cardName",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        var n = f?.GetValue(o) as string;
                        // 两个名字都要登记：`cardName`（策划填的中文/内部名）和资源名 `o.name`
                        // （`Card_RedStrike` 这种）。发送端 `CastSync.SoName` 取的是
                        // `GetLinkedCardSo().name` —— 只登记 `cardName` 会让查表永远落空，
                        // 重放静默失败（2026-10 实测日志：百科全书里找不到这张牌：Card_RedStrike）。
                        foreach (var key in new[] { n, o.name })
                            if (!string.IsNullOrEmpty(key) && !_soByName.ContainsKey(key)) _soByName[key] = o;
                    }
                    DiceCoopPlugin.Log?.LogInfo("[Coop][重播] 百科全书索引：" + _soByName.Count + " 张");
                }

                object hit;
                if (_soByName.TryGetValue(name, out hit)) return hit;
                return null;
            }
            catch { return null; }
        }

        private static Type FindType(string name)
        {
            foreach (var t in StaticReferences.GameAssembly().GetTypes())
                if (t.Name == name || t.FullName == name) return t;
            return null;
        }
    }
}
