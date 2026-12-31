using System;
using System.Collections;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 把挡在路上的「宝物」界面走完。
    ///
    /// 一局刚开头就会弹「好东西 / 从1个宝物中选个宝物带走」，那是
    /// `Loot.LootManager`（`UIManager/SecondaryCanvas/LootScene`），不是 `Story.StoryManager`。
    /// 界面不关掉地图就点不动，自驾会原地打转到超时。
    ///
    /// **踩过的坑（都有 IL 依据）：**
    ///
    /// · `LootOption.OptionClicked()` 只放了个音效，什么也没做 —— 别指望它。
    /// · 真正干活的入口是 `LootOption.ChooseLootOption()`：
    ///
    /// <code>
    /// if (_isChosen) return;
    /// if (!_isActive) return;
    /// if (PlayerCommandHandler.Instance.GetIsCommandBusy()) return;   // ← 忙就什么都不做
    /// switch (lootPackage.lootType) {
    ///   Money → AddMoney(...); LootManager.OptionPicked(this); _isChosen = true;
    ///   其它  → LootManager.GenerateLootOption(this); HideOption();
    /// }
    /// </code>
    ///
    /// · `LootManager.SkipLoot()` 第一行也是 `if (GetIsCommandBusy()) return;`，
    ///   而且它并不是"跳过这个界面"，只是把选项清掉 + `EndLoot()`。实测里连点 30 次
    ///   一点反应都没有，就是因为那一刻命令正忙。所以这里**优先点选项**，跳过放最后。
    ///
    /// 顺序：点开第一个还没选的包裹 → 有遗物就拿起第一件 → 最后才考虑跳过。
    /// </summary>
    internal static class LootClicker
    {
        private static bool _resolved;
        private static bool _failed;

        private static Type _optT;
        private static Type _relicOptT;
        private static FieldInfo _instanceF;
        private static FieldInfo _sceneF;
        private static FieldInfo _skipF;
        private static FieldInfo _optionsF;
        private static FieldInfo _relicsF;
        private static FieldInfo _cardsF;
        private static MethodInfo _skipM;
        private static MethodInfo _takeRelicM;
        private static MethodInfo _takeCardM;
        private static MethodInfo _chooseM;
        private static FieldInfo _isChosenF;
        private static FieldInfo _isActiveF;

        private static float _lastAction;
        private static int _acts;
        private static bool _gaveUp;
        private static bool _sceneActive;
        private static float _retryAt;

        private static void Resolve()
        {
            if (_resolved || _failed) return;
            var asm = StaticReferences.GameAssembly();
            if (asm == null) return;

            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                   | BindingFlags.Static;

            var mgrT = asm.GetType("Loot.LootManager");
            _optT = asm.GetType("Loot.LootOption");
            _relicOptT = asm.GetType("Loot.LootRelicOption");
            if (mgrT == null || _optT == null) { _failed = true; return; }

            _instanceF = mgrT.GetField("Instance", F);
            _sceneF = mgrT.GetField("lootScene", F);
            _skipF = mgrT.GetField("skipButton", F);
            _optionsF = mgrT.GetField("lootOptions", F);
            _relicsF = mgrT.GetField("allLootRelics", F);
            _cardsF = mgrT.GetField("allLootCards", F);
            _skipM = mgrT.GetMethod("SkipLoot", F, null, Type.EmptyTypes, null);
            var relicHolderT = asm.GetType("Relic.RelicHolder");
            _takeRelicM = relicHolderT == null ? null
                : mgrT.GetMethod("ALootRelicBeenTaken", F, null, new[] { relicHolderT }, null);
            var cardBaseT = asm.GetType("Card.CardBase");
            _takeCardM = cardBaseT == null ? null
                : cardBaseT.GetMethod("TryToAddToPlayerDeckAsLoot", F, null, Type.EmptyTypes, null);

            _chooseM = _optT.GetMethod("ChooseLootOption", F, null, Type.EmptyTypes, null);
            _isChosenF = _optT.GetField("_isChosen", F);
            _isActiveF = _optT.GetField("_isActive", F);

            _resolved = _instanceF != null && _sceneF != null && _chooseM != null;
            if (!_resolved)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][宝物] LootManager 结构对不上，自动走宝物不可用");
            }
        }

        /// <summary>宝物界面现在是不是挡在路上（只读，不改状态）。</summary>
        internal static bool Blocking()
        {
            try
            {
                Resolve();
                if (!_resolved) return false;
                var mgr = _instanceF.GetValue(null);
                if (mgr == null) return false;
                var scene = _sceneF.GetValue(mgr) as GameObject;
                return scene != null && scene.activeInHierarchy;
            }
            catch { return false; }
        }

        /// <summary>宝物界面在就处理一下并返回 true（这一帧别做别的事）。</summary>
        internal static bool Tick()
        {
            Resolve();
            if (!_resolved) return false;

            object mgr;
            try { mgr = _instanceF.GetValue(null); }
            catch { return false; }
            if (mgr == null) return false;

            var scene = _sceneF.GetValue(mgr) as GameObject;
            if (scene == null || !scene.activeInHierarchy)
            {
                // 每个宝物界面独立计数：以前只有“放弃过”才清零，正常走完的界面不清零；
                // 累计 30 次后新界面会一次都不点就直接放弃（r22 实测：第二章领奖遗物没人选）。
                _sceneActive = false;
                _gaveUp = false; _acts = 0; _lastAction = 0f; _retryAt = 0f;
                return false;
            }
            if (!_sceneActive)
            {
                _sceneActive = true;
                _gaveUp = false; _acts = 0; _lastAction = 0f; _retryAt = 0f;
            }
            if (_gaveUp)
            {
                // 不永久停手：每个界面 30 次没走完只算熔断提示，15 秒后再试一轮（仍可能命令忙/界面结构变化）。
                if (CoopClock.Seconds < _retryAt) return true;
                _gaveUp = false; _acts = 0; _lastAction = 0f;
                DiceCoopPlugin.Log?.LogInfo("[Coop][宝物] 熔断等待结束，重新尝试自动处理宝物界面");
            }

            if (CoopClock.Seconds - _lastAction < 1.0f) return true;
            if (_acts >= 30)
            {
                _gaveUp = true;
                _retryAt = (float)CoopClock.Seconds + 15f;
                DiceCoopPlugin.Log?.LogWarning("[Coop][宝物] 本界面试了 30 次还没走完，暂停 15 秒后重试（不放弃）");
                UiDump.Dump("宝物卡住");
                return true;
            }

            // 0) 卡牌奖励界面：三张牌已经摆出来了，必须在点包裹按钮之前处理。
            //    否则 LootPackages 每轮都先命中并提前 return，自动抓牌步骤永远执行不到。
            try
            {
                var rewardCards = _cardsF?.GetValue(mgr) as IList;
                if (rewardCards != null && rewardCards.Count > 0 && _takeCardM != null)
                {
                    object picked = null;
                    int pickedQuality = int.MinValue;
                    foreach (var candidate in rewardCards)
                    {
                        if (candidate == null) continue;
                        int q = SelfTest.CardQuality(candidate);
                        if (q > pickedQuality) { pickedQuality = q; picked = candidate; }
                    }
                    int deck = DeckCount();
                    // “不拿”也是一种决策：牌库已经足够厚时，低品质奖励直接跳过。
                    if (picked != null && deck >= 18 && pickedQuality < 100)
                    {
                        if (_skipM != null) _skipM.Invoke(mgr, null);
                        else ClickButtonUnder(mgr, "SkipButton");
                        Mark("决策：奖励牌品质不足（" + pickedQuality + "，牌库 " + deck + "），跳过");
                        return true;
                    }
                    if (picked != null)
                    {
                        var name = CastSync.CardName(picked);
                        _takeCardM.Invoke(picked, null);
                        Mark("决策抓牌：" + (string.IsNullOrEmpty(name) ? "?" : name) +
                             "（牌质 " + pickedQuality + "，牌库 " + deck + "）");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][宝物] 自动抓牌出错（界面奖励）：" + ex.Message);
            }

            // 1) 已经展开的遗物选项：必须先拿，不要再次点包裹按钮。
            //    否则 LootPackages 每轮都命中并 return，遗物界面就会卡住。
            try
            {
                if (_relicOptT != null)
                {
                    var rel = Object.FindObjectsOfType(_relicOptT);
                    foreach (var r in rel)
                    {
                        var mb = r as MonoBehaviour;
                        if (mb == null || !mb.gameObject.activeInHierarchy) continue;
                        var m = _relicOptT.GetMethod("OnMouseUpAsButton",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                        if (m == null) continue;
                        m.Invoke(r, null);
                        Mark("拿起第 1 件宝物");
                        return true;
                    }
                }
                var relicsNow = _relicsF?.GetValue(mgr) as IList;
                if (relicsNow != null && relicsNow.Count > 0 && _takeRelicM != null)
                {
                    var relic = relicsNow[0];
                    if (relic != null)
                    {
                        _takeRelicM.Invoke(mgr, new[] { relic });
                        Mark("直接收下第 1 件宝物");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][宝物] 遗物选项处理出错：" + ex.Message);
            }

            // 1) 直接触发「包裹」那个按钮的 onClick —— 这才是鼠标点下去真正发生的事。
            //    `LootOption.ChooseLootOption()` 只是它的回调之一，而且第一行就被
            //    `GetIsCommandBusy()` 挡回来了（实测点 30 次毫无反应），不能当入口用。
            try
            {
                if (ClickButtonUnder(mgr, "LootPackages"))
                {
                    Mark("点了宝物包裹按钮");
                    return true;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][宝物] 点包裹按钮出错：" + ex.Message);
            }

            // 2) 包裹展开后摆出来的遗物：拿起第一件
            try
            {
                if (_relicOptT != null)
                {
                    var rel = Object.FindObjectsOfType(_relicOptT);
                    foreach (var r in rel)
                    {
                        var mb = r as MonoBehaviour;
                        if (mb == null || !mb.gameObject.activeInHierarchy) continue;
                        var m = _relicOptT.GetMethod("OnMouseUpAsButton",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                        if (m == null) continue;
                        m.Invoke(r, null);
                        Mark("拿起第 1 件宝物");
                        return true;
                    }
                }

                // 退路：直接让 LootManager 收下第一件
                var relics = _relicsF?.GetValue(mgr) as IList;
                if (relics != null && relics.Count > 0 && _takeRelicM != null)
                {
                    var relic = relics[0];
                    if (relic != null)
                    {
                        _takeRelicM.Invoke(mgr, new[] { relic });
                        Mark("直接收下第 1 件宝物");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][宝物] 拿遗物出错：" + ex.Message);
            }

            // 3) 「不拿，走人」
            // 2.5) 卡牌奖励：拿第一张可拿的牌（先于“跳过”，否则会直接跳过整套奖励）
            try
            {
                var cards = _cardsF?.GetValue(mgr) as IList;
                if (cards != null && cards.Count > 0 && _takeCardM != null)
                {
                    var picked = cards[0];
                    if (picked != null)
                    {
                        var name = CastSync.CardName(picked);
                        _takeCardM.Invoke(picked, null);
                        Mark("自动抓取奖励牌：" + (string.IsNullOrEmpty(name) ? "?" : name));
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][宝物] 自动抓牌出错：" + ex.Message);
            }

            // 3) 「不拿，走人」
            try
            {
                if (ClickButtonUnder(mgr, "SkipButton"))
                {
                    Mark("点了「不拿，走人」");
                    return true;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][宝物] 点跳过按钮出错：" + ex.Message);
            }

            return true;
        }

        /// <summary>找层级路径里含 key 的那个 Button，直接 Invoke 它的 onClick。</summary>
        private static bool ClickButtonUnder(object mgr, string key)
        {
            var btnT = Type.GetType("UnityEngine.UI.Button, UnityEngine.UI");
            if (btnT == null) return false;

            var all = Object.FindObjectsOfType(btnT);
            foreach (var b in all)
            {
                var mb = b as MonoBehaviour;
                if (mb == null || mb.gameObject == null) continue;
                if (!mb.gameObject.activeInHierarchy) continue;

                string path = PathOf(mb.gameObject);
                if (path.IndexOf(key, StringComparison.OrdinalIgnoreCase) < 0) continue;

                object inter = Prop(b, "interactable");
                if (inter is bool && !(bool)inter) continue;

                var evt = Prop(b, "onClick");
                if (evt == null) continue;
                var invoke = evt.GetType().GetMethod("Invoke", Type.EmptyTypes);
                if (invoke == null) continue;

                invoke.Invoke(evt, null);
                return true;
            }
            return false;
        }

        private static int DeckCount()
        {
            try
            {
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic |
                                       BindingFlags.Instance | BindingFlags.Static;
                var t = StaticReferences.GameAssembly()?.GetType("Combat.CardManager", false);
                if (t == null) return -1;
                var inst = t.GetField("Instance", F)?.GetValue(null)
                           ?? t.GetProperty("Instance", F)?.GetValue(null);
                var m = t.GetMethod("GetCardLibrary", F, null, Type.EmptyTypes, null);
                return (m?.Invoke(inst, null) as Array)?.Length ?? -1;
            }
            catch { return -1; }
        }

        private static string PathOf(GameObject go)
        {
            var s = go.name;
            var t = go.transform.parent;
            int guard = 0;
            while (t != null && guard++ < 8) { s = t.name + "/" + s; t = t.parent; }
            return s;
        }

        private static void Mark(string what)
        {
            _lastAction = (float)CoopClock.Seconds;
            _acts++;
            DiceCoopPlugin.Log?.LogInfo("[Coop][宝物] " + what);
        }

        internal static void ResetCounters()
        {
            _acts = 0;
            _lastAction = 0f;
            _gaveUp = false;
            _sceneActive = false;
            _retryAt = 0f;
        }

        private static object Prop(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            while (t != null)
            {
                var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanRead) { try { return p.GetValue(o, null); } catch { } }
                var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) { try { return f.GetValue(o); } catch { } }
                t = t.BaseType;
            }
            return null;
        }
    }
}
