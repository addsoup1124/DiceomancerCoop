using System;
using System.Collections.Generic;
using System.Reflection;
using Diceomancer.Coop;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 把命令构造函数里的**对象实参**换成跨机稳定的标识，再在对端换回来。
    ///
    /// ── 为什么不能直接传对象 ────────────────────────────────────
    /// 命令实参里大量出现 `CardBase` / `CharacterEnemy` / `MapNode` /
    /// `EnemyIntentionBase` / 各种 ScriptableObject。这些是 Unity 对象，
    /// 只存在于各自进程里，序列化不了；`GetInstanceID()` 更是纯进程内编号，
    /// 拿去对端查只会查到**另一个不相干的对象**（比查不到还危险）。
    ///
    /// ── 所以每一类都要一个"两端都能算出来的身份" ────────────────
    /// · 卡牌      → 卡牌内容 ID（`CardCoreInfo` 里的 id 字段）+ 手牌下标提示
    /// · 敌人      → `CharacterEnemy.GetEnemyBattleUniqueID()`（两端同序生成，天然一致）
    /// · 玩家      → 本作只有一个玩家角色，一个布尔就够
    /// · 地图节点  → `MapNodeInfo.nodeID` 的 (sectionIndex, nodeIndex)
    /// · 敌人意图  → （敌人 ID, `enemyIntentions` 里的槽位）
    /// · 数据资源  → ScriptableObject 的**资源名**（两端装的是同一份游戏资源，名字稳定）
    ///
    /// 任何一类算不出身份时就返回 false —— 调用方据此放弃同步这条命令并在日志里点名，
    /// 绝不瞎猜一个 ID 上去。
    /// </summary>
    internal static class ObjectRefs
    {
        // ── 编码 ──────────────────────────────────────────────────

        internal static bool TryEncode(object value, out MirrorArg arg)
        {
            arg = null;
            if (value == null) return false;

            if (TryCard(value, out arg)) return true;
            if (TryEnemy(value, out arg)) return true;
            if (TryPlayer(value, out arg)) return true;
            if (TryMapNode(value, out arg)) return true;
            if (TryIntention(value, out arg)) return true;
            if (TryDice(value, out arg)) return true;
            if (TryRNumber(value, out arg)) return true;
            if (TryAsset(value, out arg)) return true;

            return false;
        }

        // 卡牌 -----------------------------------------------------------------

        private static bool TryCard(object value, out MirrorArg arg)
        {
            arg = null;
            if (!IsA(value, "Card.CardBase")) return false;

            int id = CommandPlayAction.CardIdOf(value);
            if (id < 0)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop] 卡牌身份取不到（CardCoreInfo 里没有 id 字段），含这张牌的命令不会同步");
                return false;
            }

            arg = new MirrorArg
            {
                Kind = MirrorKind.Card,
                Id = id,
                Id2 = HandIndexOf(value)   // 仅作提示：同 ID 多张时优先按位置取
            };
            return true;
        }

        private static int HandIndexOf(object card)
        {
            var arr = Cards(StaticReferences.CardManagerGetAllPlayerCards);
            if (arr == null) return -1;
            for (int i = 0; i < arr.Length; i++)
                if (ReferenceEquals(arr.GetValue(i), card)) return i;
            return -1;
        }

        private static Array Cards(MethodInfo getter)
        {
            try
            {
                var mgr = CoopBridgeInternal.CardManagerInstance();
                if (getter == null || mgr == null) return null;
                return getter.Invoke(mgr, null) as Array;
            }
            catch { return null; }
        }

        // 敌人 -----------------------------------------------------------------

        private static bool TryEnemy(object value, out MirrorArg arg)
        {
            arg = null;
            if (!IsA(value, "Combat.Enemy.CharacterEnemy")) return false;

            int id = CommandPlayAction.StableIdOf(value);
            if (id < 0)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 敌人战斗唯一 ID 取不到，含这只怪的命令不会同步");
                return false;
            }
            arg = new MirrorArg { Kind = MirrorKind.Enemy, Id = id };
            return true;
        }

        private static object FindEnemy(int id)
        {
            var mgr = StaticReferences.EnemyManager?.Invoke();
            var m = StaticReferences.EnemyManagerGetAllEnemy;
            if (mgr == null || m == null) return null;

            try
            {
                var list = m.Invoke(mgr, null) as System.Collections.IEnumerable;
                if (list == null) return null;
                foreach (var e in list)
                {
                    if (e == null) continue;
                    if (CommandPlayAction.StableIdOf(e) == id) return e;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 遍历敌人失败：" + ex.Message);
            }
            return null;
        }

        // 玩家 -----------------------------------------------------------------

        private static bool TryPlayer(object value, out MirrorArg arg)
        {
            arg = null;
            if (!IsA(value, "Combat.CharacterPlayer") && !IsA(value, "Combat.Character")) return false;
            arg = new MirrorArg { Kind = MirrorKind.Player, Id = 0 };
            return true;
        }

        private static object FindPlayer(Type target)
        {
            var t = PlatformTypes.Find("Combat.CharacterPlayer");
            if (t == null) return null;

            var inst = Snapshot(t);
            if (inst != null && target.IsInstanceOfType(inst)) return inst;
            return null;
        }

        private static object Snapshot(Type t)
        {
            var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (p != null) { try { return p.GetValue(null); } catch { } }
            var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (f != null) { try { return f.GetValue(null); } catch { } }
            return null;
        }

        // 地图节点 -------------------------------------------------------------

        private static bool TryMapNode(object value, out MirrorArg arg)
        {
            arg = null;
            if (!IsA(value, "World.NewMap.MapNode")) return false;

            var info = Invoke(value, "GetMapNodeInfo");
            var id = info == null ? null : Field(info, "nodeID");
            if (id == null) return false;

            int section = AsInt(Field(id, "sectionIndex"), -1);
            int node = AsInt(Field(id, "nodeIndex"), -1);
            if (section < 0 || node < 0) return false;

            arg = new MirrorArg { Kind = MirrorKind.MapNode, Id = section, Id2 = node };
            return true;
        }

        private static object FindMapNode(int section, int node)
        {
            var viewType = PlatformTypes.Find("World.MapView");
            var view = viewType == null ? null : Snapshot(viewType);
            if (view == null) return null;

            var idType = PlatformTypes.Find("World.NewMap.NodeID");
            if (idType == null) return null;

            object id;
            try { id = Activator.CreateInstance(idType, new object[] { section, node }); }
            catch { return null; }

            var m = viewType.GetMethod("GetMapNodeByID", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (m == null) return null;
            try { return m.Invoke(view, new[] { id }); } catch { return null; }
        }

        // 敌人意图 -------------------------------------------------------------

        private static bool TryIntention(object value, out MirrorArg arg)
        {
            arg = null;
            if (!IsA(value, "Combat.Enemy.EnemyIntentionBase")) return false;

            // 找到持有它的那只怪，记下（敌人 ID, 槽位）
            var mgr = StaticReferences.EnemyManager?.Invoke();
            var m = StaticReferences.EnemyManagerGetAllEnemy;
            if (mgr == null || m == null) return false;

            try
            {
                var list = m.Invoke(mgr, null) as System.Collections.IEnumerable;
                if (list == null) return false;
                foreach (var e in list)
                {
                    if (e == null) continue;
                    int idx = IndexIn(Field(e, "enemyIntentions"), value);
                    if (idx < 0) continue;

                    int enemyId = CommandPlayAction.StableIdOf(e);
                    if (enemyId < 0) return false;

                    arg = new MirrorArg { Kind = MirrorKind.Intention, Id = enemyId, Id2 = idx };
                    return true;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 遍历意图失败：" + ex.Message);
            }
            return false;
        }

        private static object FindIntention(int enemyId, int slot)
        {
            var enemy = FindEnemy(enemyId);
            if (enemy == null) return null;
            var list = Field(enemy, "enemyIntentions") as System.Collections.IList;
            if (list == null || slot < 0 || slot >= list.Count) return null;
            return list[slot];
        }

        private static int IndexIn(object collection, object item)
        {
            var list = collection as System.Collections.IList;
            if (list == null) return -1;
            for (int i = 0; i < list.Count; i++)
                if (ReferenceEquals(list[i], item)) return i;
            return -1;
        }

        // 骰子 -----------------------------------------------------------------

        /// <summary>
        /// 一颗骰子的身份就是它的 `DiceType`（几个面）。
        /// 不需要额外编号 —— 两颗同为 d6 的骰子在任何判定上都等价。
        /// </summary>
        private static bool TryDice(object value, out MirrorArg arg)
        {
            arg = null;
            if (!IsA(value, "DiceUtilities.Dice")) return false;

            var m = value.GetType().GetMethod("GetDiceType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (m == null) return false;

            object dt;
            try { dt = m.Invoke(value, null); } catch { return false; }
            if (dt == null) return false;

            arg = new MirrorArg { Kind = MirrorKind.Dice, L = Convert.ToInt64(dt) };
            return true;
        }

        /// <summary>
        /// 优先返回法力池里**那一颗**（本机的活对象），
        /// 池里没有同类型的才新造一个 —— 新造的虽然值相等，但不在任何列表里，
        /// 如果调用方要"改它"，改动就会落到一个孤儿对象上。所以先找活的。
        /// </summary>
        private static object FindDice(long diceType)
        {
            var arr = CommandPlayAction.ManaArray();
            var diceTypeType = PlatformTypes.Find("DiceUtilities.DiceType");
            if (arr != null && diceTypeType != null)
            {
                foreach (var m in arr)
                {
                    if (m == null) continue;
                    var dice = Field(m, "dice") ?? Field(m, "_dice");
                    if (dice == null || !IsA(dice, "DiceUtilities.Dice")) continue;

                    var get = dice.GetType().GetMethod("GetDiceType",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (get == null) continue;
                    try
                    {
                        if (Convert.ToInt64(get.Invoke(dice, null)) == diceType) return dice;
                    }
                    catch { }
                }
            }

            var t = PlatformTypes.Find("DiceUtilities.Dice");
            if (t == null) return null;
            try
            {
                var ctor = t.GetConstructor(new[] { diceTypeType ?? typeof(int) });
                if (ctor != null)
                    return ctor.Invoke(new[] { Enum.ToObject(diceTypeType ?? typeof(int), diceType) });
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 新造骰子失败：" + ex.Message);
            }
            return null;
        }

        // 骰子数值（RNumber）----------------------------------------------------

        /// <summary>
        /// 一个 `RNumber`（血条、法力骰面、遗物计数…都是它）的身份 =
        /// **谁拥有它**。持有者只有三种：玩家、敌人、某颗法力骰子。
        /// </summary>
        private static bool TryRNumber(object value, out MirrorArg arg)
        {
            arg = null;
            if (!IsA(value, "RollNumber.RNumber")) return false;

            var owner = Field(value, "Owner");
            if (owner == null) return false;

            if (TryEnemy(owner, out arg))
            {
                // 用 Id2 区分「第几个 RNumber」：同一只怪身上可能不止一个
                arg.Id2 = RNumberSlot(owner, value);
                arg.Kind = MirrorKind.RNumber;
                arg.L = OwnerKindEnemy;
                return true;
            }

            if (IsA(owner, "Combat.CharacterPlayer") || IsA(owner, "Combat.Character"))
            {
                arg = new MirrorArg
                {
                    Kind = MirrorKind.RNumber,
                    L = OwnerKindPlayer,
                    Id = RNumberSlot(owner, value)
                };
                return true;
            }

            if (IsA(owner, "Combat.Mana"))
            {
                var pool = CommandPlayAction.ManaArray();
                int idx = pool == null ? -1 : Array.IndexOf(pool, owner);
                if (idx < 0) return false;
                arg = new MirrorArg { Kind = MirrorKind.RNumber, L = OwnerKindMana, Id = idx };
                return true;
            }

            return false;
        }

        private const int OwnerKindPlayer = 0;
        private const int OwnerKindEnemy = 1;
        private const int OwnerKindMana = 2;

        /// <summary>
        /// 同一个持有者身上的第几个 RNumber。
        /// 靠 `GetComponentsInChildren` 的顺序取 —— 两端加载的是同一份预制体，顺序一致。
        /// </summary>
        private static int RNumberSlot(object owner, object rnumber)
        {
            try
            {
                var comp = owner as Component;
                if (comp == null) return -1;
                var all = comp.GetComponentsInChildren(PlatformTypes.Find("RollNumber.RNumber"), true);
                if (all == null) return -1;
                for (int i = 0; i < all.Length; i++)
                    if (ReferenceEquals(all[i], rnumber)) return i;
            }
            catch { }
            return -1;
        }

        private static object FindRNumber(int ownerKind, int ownerId, int id2)
        {
            object owner = null;
            switch (ownerKind)
            {
                case OwnerKindPlayer:
                    owner = FindPlayer(PlatformTypes.Find("Combat.CharacterPlayer") ?? typeof(object));
                    break;
                case OwnerKindEnemy:
                    owner = FindEnemy(ownerId);
                    break;
                case OwnerKindMana:
                {
                    var pool = CommandPlayAction.ManaArray();
                    if (pool == null || ownerId < 0 || ownerId >= pool.Length) return null;
                    owner = pool[ownerId];
                    break;
                }
            }
            if (owner == null) return null;

            try
            {
                var comp = owner as Component;
                if (comp == null) return null;
                var all = comp.GetComponentsInChildren(PlatformTypes.Find("RollNumber.RNumber"), true);
                if (all == null) return null;
                for (int i = 0; i < all.Length; i++)
                {
                    var rn = all[i];
                    if (rn == null) continue;
                    // 持有者要对上，且是同一个槽位
                    if (!ReferenceEquals(Field(rn, "Owner"), owner)) continue;
                    if (id2 >= 0 && i != id2) continue;
                    return rn;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 找 RNumber 失败：" + ex.Message);
            }
            return null;
        }

        // 数据资源（ScriptableObject）--------------------------------------------

        private static bool TryAsset(object value, out MirrorArg arg)
        {
            arg = null;
            var uo = value as UnityEngine.Object;
            if (uo == null) return false;
            if (string.IsNullOrEmpty(uo.name)) return false;

            // 只认"数据资源"：场景里的对象（GameObject/Component）名字不唯一，不能这么用
            if (!(value is ScriptableObject)) return false;

            arg = new MirrorArg
            {
                Kind = MirrorKind.Asset,
                S = value.GetType().FullName + "|" + uo.name
            };
            return true;
        }

        private static object FindAsset(Type type, string name)
        {
            try
            {
                var all = Resources.FindObjectsOfTypeAll(type);
                if (all == null) return null;
                object hit = null;
                foreach (var o in all)
                {
                    if (o == null) continue;
                    if (o.name != name) continue;
                    if (hit != null)
                    {
                        DiceCoopPlugin.Log?.LogWarning($"[Coop] 资源 {name} 有多个同名实例，取第一个（可能有歧义）");
                        break;
                    }
                    hit = o;
                }
                return hit;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning($"[Coop] 查资源 {name} 失败：{ex.Message}");
                return null;
            }
        }

        // ── 解码 ──────────────────────────────────────────────────

        /// <summary>这个种类的实参能不能喂给形参类型（用于挑选构造函数）。</summary>
        internal static bool CanDecode(MirrorArg a, Type target)
        {
            if (a == null) return false;

            switch (a.Kind)
            {
                case MirrorKind.Null:
                    return !target.IsValueType || Nullable.GetUnderlyingType(target) != null;
                case MirrorKind.Int:
                    return target.IsEnum || target == typeof(bool) || IsNumeric(target);
                case MirrorKind.Float:
                    return IsNumeric(target);
                case MirrorKind.Str:
                    return target == typeof(string);
                case MirrorKind.Card:
                case MirrorKind.Enemy:
                case MirrorKind.Player:
                case MirrorKind.MapNode:
                case MirrorKind.Intention:
                case MirrorKind.Asset:
                case MirrorKind.Dice:
                case MirrorKind.RNumber:
                    return !target.IsValueType && !target.IsPrimitive;
                default:
                    return false;
            }
        }

        internal static bool TryDecode(MirrorArg a, Type target, out object value)
        {
            value = null;
            if (a == null) return false;

            switch (a.Kind)
            {
                case MirrorKind.Null:
                    value = target.IsValueType ? Activator.CreateInstance(target) : null;
                    return true;

                case MirrorKind.Int:
                    try
                    {
                        if (target.IsEnum) { value = Enum.ToObject(target, a.L); return true; }
                        if (target == typeof(bool)) { value = a.L != 0; return true; }
                        if (IsNumeric(target)) { value = Convert.ChangeType(a.L, target); return true; }
                    }
                    catch { }
                    return false;

                case MirrorKind.Float:
                    try
                    {
                        if (IsNumeric(target)) { value = Convert.ChangeType(a.D, target); return true; }
                    }
                    catch { }
                    return false;

                case MirrorKind.Str:
                    if (target == typeof(string)) { value = a.S; return true; }
                    return false;

                case MirrorKind.Card:
                {
                    var card = FindCard(a.Id, a.Id2);
                    if (card == null) return false;
                    value = card;
                    return target.IsInstanceOfType(card);
                }

                case MirrorKind.Enemy:
                {
                    var enemy = FindEnemy(a.Id);
                    if (enemy == null) return false;
                    value = enemy;
                    return target.IsInstanceOfType(enemy);
                }

                case MirrorKind.Player:
                {
                    var player = FindPlayer(target);
                    if (player == null) return false;
                    value = player;
                    return target.IsInstanceOfType(player);
                }

                case MirrorKind.MapNode:
                {
                    var node = FindMapNode(a.Id, a.Id2);
                    if (node == null) return false;
                    value = node;
                    return target.IsInstanceOfType(node);
                }

                case MirrorKind.Intention:
                {
                    var it = FindIntention(a.Id, a.Id2);
                    if (it == null) return false;
                    value = it;
                    return target.IsInstanceOfType(it);
                }

                case MirrorKind.Asset:
                {
                    var asset = FindAssetBySpec(a.S, target);
                    if (asset == null) return false;
                    value = asset;
                    return target.IsInstanceOfType(asset);
                }

                case MirrorKind.Dice:
                {
                    var dice = FindDice(a.L);
                    if (dice == null) return false;
                    value = dice;
                    return target.IsInstanceOfType(dice);
                }

                case MirrorKind.RNumber:
                {
                    var rn = FindRNumber((int)a.L, a.Id, a.Id2);
                    if (rn == null) return false;
                    value = rn;
                    return target.IsInstanceOfType(rn);
                }
            }
            return false;
        }

        private static object FindAssetBySpec(string spec, Type target)
        {
            if (string.IsNullOrEmpty(spec)) return null;
            int bar = spec.IndexOf('|');
            if (bar <= 0) return null;

            string typeName = spec.Substring(0, bar);
            string name = spec.Substring(bar + 1);

            var t = PlatformTypes.Find(typeName) ?? target;
            return FindAsset(t, name);
        }

        /// <summary>
        /// 按卡牌 ID 找本机对应的那张牌。
        ///
        /// 顺序：先手牌，再牌库，最后弃牌堆。同 ID 多张时优先取广播里记下的手牌下标，
        /// 下标对不上取第一张并记日志（**不静默**，因为那可能就是打错牌的原因）。
        /// </summary>
        private static object FindCard(int cardId, int handIndexHint)
        {
            var hand = Cards(StaticReferences.CardManagerGetAllPlayerCards);
            var hit = MatchIn(hand, cardId, handIndexHint);
            if (hit != null) return hit;

            hit = MatchIn(Cards(StaticReferences.CardManagerGetCardLibrary), cardId, -1);
            if (hit != null) return hit;

            return MatchIn(Cards(StaticReferences.CardManagerGetCardGrave), cardId, -1);
        }

        private static object MatchIn(Array cards, int cardId, int indexHint)
        {
            if (cards == null) return null;

            var matches = new List<object>();
            for (int i = 0; i < cards.Length; i++)
            {
                var c = cards.GetValue(i);
                if (c == null) continue;
                if (CommandPlayAction.CardIdOf(c) == cardId) matches.Add(c);
            }
            if (matches.Count == 0) return null;
            if (matches.Count == 1) return matches[0];

            if (indexHint >= 0 && indexHint < cards.Length)
            {
                var at = cards.GetValue(indexHint);
                if (at != null && matches.Contains(at)) return at;
            }

            DiceCoopPlugin.Log?.LogWarning($"[Coop] 卡{cardId} 在同一堆里有 {matches.Count} 张，按第一张取（可能取错）");
            return matches[0];
        }

        // ── 小工具 ────────────────────────────────────────────────

        private static bool IsA(object value, string typeFullName)
        {
            var t = PlatformTypes.Find(typeFullName);
            return t != null && t.IsInstanceOfType(value);
        }

        private static object Invoke(object obj, string method)
        {
            try
            {
                var m = obj.GetType().GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return m?.Invoke(obj, null);
            }
            catch { return null; }
        }

        private static object Field(object obj, string name)
        {
            if (obj == null) return null;
            try
            {
                var t = obj.GetType();
                var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f.GetValue(obj);
                var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return p?.GetValue(obj);
            }
            catch { return null; }
        }

        private static int AsInt(object v, int fallback)
        {
            if (v == null) return fallback;
            try { return Convert.ToInt32(v); } catch { return fallback; }
        }

        private static bool IsNumeric(Type t)
            => t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort)
            || t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong)
            || t == typeof(float) || t == typeof(double) || t == typeof(decimal);
    }
}
