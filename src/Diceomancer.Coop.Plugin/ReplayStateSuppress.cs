using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 重放时的**特殊状态写入抑制**（只针对本机玩家，怪不管 —— 怪以 `EnemySync` 绝对值为准）。
    ///
    /// 「特殊状态」（specialStates）是这游戏里挂在角色身上、用 `SpecialStateBase` 表示的东西
    /// （易伤 / 中毒 / 灼烧 / 铁壁……）。队友的牌在本机重放时，卡牌效果会顺着
    /// `EffectAlterSpecialState` / `SubCommandAlterSpecialState` 这些路径直接改**我这台机玩家**的状态，
    /// 那就等于"队友的牌改了我"。
    ///
    /// ── 真实入口（`build\acs.dll` IL 实证，Ilq.exe；都在 `Combat.Character`）──
    /// 注意：**没有 `AddSpecialState` 这个方法**，真名是下面这些。
    ///   · `System.Void SetSpecialStateToCertainNumber(System.String stateName, System.Int32 amount)` (39B)
    ///       读 `GetSpecialStateNumber`；不够就 `AddSpecialStateRNumber(name, amount-cur)` 并 pop，
    ///       多了就 `ReduceSpecialState(name, cur-amount)`。→ 是「设到某个数」的语义入口。
    ///   · `SpecialState.SpecialStateBase AddSpecialStateRNumber(System.String stateName, System.Int32 amount)` (95B)
    ///       amount<=0 返回 null；遍历 `specialStates` 找同名 → `AddNumber(amount)` 返回它；
    ///       找不到就 `GenSpecialState(name)` 再造一个 `AddNumber(amount)`。
    ///       **返回值非 void** —— 但跳过时 Harmony 会把返回值置成 default(null)，
    ///       而唯一的"关心返回值"的地方也只用它判空，安全（见下）。
    ///   · `System.Void ReduceSpecialState(System.String stateName, System.Int32 amount)` (30B)
    ///       `TryGetSpecialState` → `SpecialStateBase.SubNumber(amount)`。
    ///   · `System.Void RemoveSpecialState(SpecialState.SpecialStateBase specialState)` (51B)
    ///       **async void**（`<RemoveSpecialState>d__73`），但没人 await 它 —— 按掉不会挂住任何命令链。
    ///
    /// `AddSpecialStateRNumber` 的 8 个调用者（全查过）：`UIManager.InitializeSpecialStates`（首帧建 UI）、
    /// `SubCommandAlterSpecialState/<ResolveSubCommand>d__5::MoveNext`（**返回值被 pop 丢弃**）、
    /// `SetSpecialStateToCertainNumber`、`CharacterPlayer.TakeDamageWithoutDefence`（已被 ReplaySandbox 按）、
    /// `CharacterPlayer.GenerateSpecialStatesInTopUIItemForm`、`EnemyIntentionAddSpecialState.IntentionActionResolve`、
    /// `EnemyGoblin.BattleStart`、`EnemyPigKing.BattleStart`。
    /// `SetSpecialStateToCertainNumber` 的调用者：`EffectAlterSpecialState/<ApplyEffectForTarget>d__0::MoveNext`、
    /// `SubCommandAlterSpecialState/<ResolveSubCommand>d__5::MoveNext` —— 都是"调用完继续跑"的形态，不受影响。
    ///
    /// 另外把 `SpecialState.SpecialStateBase` 的三个数值落点也按上（`AddNumber` / `SubNumber` / `SetNumber`），
    /// 它们身上有 `Combat.Character ownerCharacter` 字段，可以精确判断"这条状态是谁的"：
    /// 玩家身上的跳过、怪身上的放行（怪的演出照旧，数值以 EnemySync 为准）。
    /// `AddNumber` 只被 `Character.AddSpecialStateRNumber` 调；`SubNumber` 被
    /// `Character.TakeDamage` / `Character.ReduceSpecialState` / `CharacterPlayer.TakeRecover` 调
    /// —— 都是玩家侧路径，兜底正好。
    /// </summary>
    internal static class ReplayStateSuppress
    {
        private sealed class Entry
        {
            public string Type;
            public string Method;
            public int Params;
            public string Why;
            public bool OnState;    // true = 目标是 SpecialStateBase（按 ownerCharacter 判归属）
            public int Count;
        }

        private static readonly Entry[] Entries =
        {
            new Entry { Type = "Combat.Character", Method = "SetSpecialStateToCertainNumber", Params = 2,
                        Why = "把特殊状态设到指定数值" },
            new Entry { Type = "Combat.Character", Method = "AddSpecialStateRNumber", Params = 2,
                        Why = "加特殊状态（新建/加层）" },
            new Entry { Type = "Combat.Character", Method = "ReduceSpecialState", Params = 2,
                        Why = "减特殊状态" },
            new Entry { Type = "Combat.Character", Method = "RemoveSpecialState", Params = 1,
                        Why = "移除特殊状态（async void，无人 await）" },

            new Entry { Type = "SpecialState.SpecialStateBase", Method = "AddNumber", Params = 1,
                        Why = "特殊状态数值 +", OnState = true },
            new Entry { Type = "SpecialState.SpecialStateBase", Method = "SubNumber", Params = 1,
                        Why = "特殊状态数值 −", OnState = true },
            new Entry { Type = "SpecialState.SpecialStateBase", Method = "SetNumber", Params = 1,
                        Why = "特殊状态数值 =", OnState = true },
        };

        private static readonly Dictionary<MethodBase, Entry> ByMethod = new Dictionary<MethodBase, Entry>();
        private static int _total;
        private static int _installed;

        private static Func<object> _player;        // Combat.CharacterPlayer.Instance
        private static bool _playerTried;
        private static FieldInfo _fOwner;           // SpecialStateBase.ownerCharacter
        private static bool _ownerLogged;

        private static readonly HarmonyMethod PrefixMethod = new HarmonyMethod(
            typeof(ReplayStateSuppress).GetMethod(nameof(Prefix), BindingFlags.NonPublic | BindingFlags.Static));

        internal static void Install(Harmony harmony)
        {
            var asm = StaticReferences.GameAssembly();
            if (asm == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 特殊状态抑制装不上：拿不到游戏程序集");
                return;
            }

            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic |
                                     BindingFlags.Instance | BindingFlags.Static;

            foreach (var e in Entries)
            {
                try
                {
                    var t = asm.GetType(e.Type, false);
                    if (t == null)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 特殊状态抑制找不到类型：" + e.Type);
                        continue;
                    }

                    MethodInfo target = null;
                    foreach (var m in t.GetMethods(Any))
                    {
                        if (m.Name != e.Method) continue;
                        if (m.GetParameters().Length != e.Params) continue;
                        target = m;
                        break;
                    }
                    if (target == null)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 特殊状态抑制找不到方法："
                            + e.Type + "." + e.Method + "/" + e.Params);
                        continue;
                    }

                    harmony.Patch(target, prefix: PrefixMethod);
                    ByMethod[target] = e;
                    _installed++;
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 特殊状态抑制装失败：" + e.Type + "." + e.Method
                        + " —— " + ex.Message);
                }
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][重放] ✔ 特殊状态抑制：" + _installed + "/" + Entries.Length
                + " 个入口已按下（只拦本机玩家身上的，怪的不拦）");
        }

        /// <summary>
        /// 前缀：重放期间，**本机玩家**身上的特殊状态写入一律作废。
        /// 返回 false = 原方法不执行（返回值 Harmony 会自动置 default）。
        /// </summary>
        private static bool Prefix(MethodBase __originalMethod, object __instance)
        {
            try
            {
                // 这里用 ReplayStateWindow（不是 Replaying）：状态写入**不吃**「本机刚出过牌」的 6 秒豁免，
                // 否则两人同时操作时队友的状态写入会整段漏到本机身上。见 CastSync.ReplayStateWindow。
                if (!CastSync.ReplayStateWindow) return true;

                Entry e;
                if (!ByMethod.TryGetValue(__originalMethod, out e)) return true;

                if (!IsLocalPlayer(e, __instance)) return true;   // 怪 / 别人的：放行

                e.Count++;
                _total++;

                if (e.Count == 1 || e.Count % 20 == 0)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 已跳过特殊状态写入 ×" + e.Count
                        + "（" + e.Type + "." + e.Method + "）—— " + e.Why
                        + "；本轮共 " + _total + " 次");
                }

                return false;
            }
            catch
            {
                return true;   // 出岔子放行，宁可多写一次也别把命令链搞死
            }
        }

        /// <summary>这条写入是不是冲着"本机玩家"来的。</summary>
        private static bool IsLocalPlayer(Entry e, object instance)
        {
            var player = LocalPlayer();
            if (player == null) return false;     // 判不出归属就不拦（比误拦安全）

            if (!e.OnState) return ReferenceEquals(instance, player);

            // SpecialStateBase：看它的 ownerCharacter
            if (_fOwner == null) return false;
            var owner = _fOwner.GetValue(instance);
            return owner != null && ReferenceEquals(owner, player);
        }

        private static object LocalPlayer()
        {
            if (!_playerTried)
            {
                _playerTried = true;
                try
                {
                    var asm = StaticReferences.GameAssembly();
                    var t = asm?.GetType("Combat.CharacterPlayer", false);

                    if (t != null)
                    {
                        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                        var f = t.GetField("Instance", S);
                        if (f != null) _player = () => f.GetValue(null);
                        else
                        {
                            var p = t.GetProperty("Instance", S);
                            var g = p?.GetGetMethod(true);
                            if (g != null) _player = () => g.Invoke(null, null);
                        }
                    }

                    var st = asm?.GetType("SpecialState.SpecialStateBase", false);
                    if (st != null)
                        _fOwner = st.GetField("ownerCharacter",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                    if (!_ownerLogged)
                    {
                        _ownerLogged = true;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][重放] 特殊状态归属判定：CharacterPlayer.Instance "
                            + (_player != null ? "√" : "×") + " / ownerCharacter " + (_fOwner != null ? "√" : "×"));
                    }
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][重放] 特殊状态归属判定取引用失败：" + ex.Message);
                }
            }

            try { return _player?.Invoke(); } catch { return null; }
        }

        /// <summary>一张牌的重放结束：清计数并留一行汇总。</summary>
        internal static void EndOfCard(string cardDesc)
        {
            if (_total <= 0) return;

            var parts = new List<string>();
            foreach (var e in Entries)
            {
                if (e.Count <= 0) continue;
                parts.Add(e.Type.Substring(e.Type.LastIndexOf('.') + 1) + "." + e.Method + "×" + e.Count);
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][重放] " + cardDesc + " 的演出结束：本机玩家特殊状态写入被跳过 "
                + _total + " 次（" + string.Join("、", parts.ToArray()) + "）");

            foreach (var e in Entries) e.Count = 0;
            _total = 0;
        }
    }
}
