using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 奖励（「好东西」界面）卡池：**空了就按原版的方式重建一个完整的**。
    ///
    /// ## 病根（IL 实证，2026-10-23）
    /// `Loot.LootManager.GenerateCardLoot` → `GenRandomCardByProbabilityPool` 抽卡的来源是
    ///     CampaignManager::campaignCardPools
    /// 这个池子只在战役初始化时填一次，填法是（`CampaignManager::SetCampaignCardPool`）：
    ///     pools = new List&lt;卡&gt;()
    ///     arr   = CardDataManager.Instance.GetStandardCardDataCollectionByColorE(campaignUsedColorE)   // 参数是 ColorE[]，返回 CardDateCollection[]
    ///     foreach (a in arr)  pools.AddRange(a.GetAllCards())
    ///     unlocked = CardDataManager.Instance.GetUnLockCardDataCollectionByColorE(campaignUsedColorE)
    ///     foreach (u in unlocked) if (CareerManager.Instance.GetUpgradeInfo(u.cardCollectionName).upgraded)
    ///                                 pools.AddRange(u.GetAllCards())
    ///
    /// 客机这局是走 `MainMenu.AbandonExistingGameAndPlay` 捷径建的战役，**职业色是空的**
    /// （`campaignUsedColorE` 长度 0），于是上面两个循环一次都不跑 ⇒ 池子 0 张。
    /// 抽卡抽不出任何卡 ⇒ 界面退回占位卡 `Card_404Card`（名字显示 "404"、无卡面、
    /// 描述却是真的文本，与实测截图完全一致）。
    ///
    /// ## 修法（2026-10-23 第二版：不再自己拼池子，直接调原版的建池函数）
    /// 第一版是"我自己按颜色把卡捞出来塞进池子"，实测补进 13 张**仍然 404** —— 说明自己拼
    /// 拼不出原版那种池子（少了「已解锁卡包」那一段，张数也对不上）。
    /// 现在改成：
    ///   1) 如果 `campaignUsedColorE` 是空的 → 用餐桌上选的三颗颜色球补上（`CareerPicker.LastFilled`，
    ///      那是本机挑职业时存下的；界面这时候已经销毁，不能再读界面）；
    ///   2) 调原版 `SetCampaignUsedColorE(colors)` —— 它内部会调 `SetCampaignPoolByUsedColorE()`
    ///      把池子按原版逻辑整个重建一遍（标准卡包 + 已解锁卡包）。
    /// 池子够用（≥3 张）时一个字都不动，健康时零副作用。
    /// </summary>
    internal static class LootDiag
    {
        private static bool _installed;
        private static MethodInfo _genM;
        private static MethodInfo _optGenM;          // LootOption.GenerateLootCardInfos —— 真正抽卡的地方

        private static Type _campT;
        private static PropertyInfo _campInstance;
        private static FieldInfo _campInstanceF;
        private static FieldInfo _poolsF;            // campaignCardPools
        private static FieldInfo _usedColorF;        // campaignUsedColorE (Card.ColorE[])
        private static MethodInfo _setUsedColor;     // SetCampaignUsedColorE(Card.ColorE[])
        private static Type _colorEType;             // Card.ColorE

        private static int _logs;
        private static int _repairs;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return;

                var lootT = asm.GetType("Loot.LootManager");
                if (lootT == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][掉落] 找不到 Loot.LootManager，奖励卡池保护未装");
                    return;
                }

                foreach (var m in lootT.GetMethods(BindingFlags.Instance | BindingFlags.Static |
                                                   BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (m.Name == "GenerateCardLoot") { _genM = m; break; }
                }

                if (_genM == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][掉落] 找不到 GenerateCardLoot，奖励卡池保护未装");
                    return;
                }

                Resolve(asm);

                var pre = typeof(LootDiag).GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(_genM, prefix: new HarmonyMethod(pre));

                // ★ 真正要紧的那个挂点：卡是**在选项初始化时**抽出来的
                //   （`Loot.LootOption::GenerateLootCardInfos` → `GenRandomCardByProbabilityPool`）。
                //   原来只挂在 `GenerateCardLoot` 上 —— 那个函数只是把**已经抽好的** CardInfo
                //   数组实例化成卡；等它跑的时候，404 早就抽定了（实测 2026-10-23 20:36：池子重建到 72 张，界面仍是 404）。
                var optT = asm.GetType("Loot.LootOption");
                if (optT != null)
                {
                    foreach (var m in optT.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (m.Name == "GenerateLootCardInfos") { _optGenM = m; break; }
                    }
                }

                if (_optGenM != null)
                {
                    harmony.Patch(_optGenM, prefix: new HarmonyMethod(pre));
                }
                else
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][掉落] 找不到 LootOption.GenerateLootCardInfos —— 只在实例化那一步兜底（可能太晚）");
                }

                _installed = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop][掉落] 奖励卡池保护已装上（抽卡前就检查，池子空了按原版方式整个重建）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][掉落] 保护挂载失败：" + e.Message);
            }
        }

        private static void Resolve(Assembly asm)
        {
            try
            {
                _campT = asm.GetType("Combat.CampaignManager");
                _campInstance = _campT?.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                _campInstanceF = _campT?.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                _poolsF = _campT?.GetField("campaignCardPools", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _usedColorF = _campT?.GetField("campaignUsedColorE", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                if (_usedColorF != null)
                {
                    var ft = _usedColorF.FieldType;
                    _colorEType = ft.IsArray ? ft.GetElementType() : ft;
                }

                if (_campT != null)
                {
                    foreach (var m in _campT.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (m.Name == "SetCampaignUsedColorE" && m.GetParameters().Length == 1) { _setUsedColor = m; break; }
                    }
                }
            }
            catch { }
        }

        private static object Camp()
        {
            try { if (_campInstance != null) return _campInstance.GetValue(null, null); } catch { }
            try { if (_campInstanceF != null) return _campInstanceF.GetValue(null); } catch { }
            return null;
        }

        private static int PoolCount(object camp)
        {
            try
            {
                var pools = _poolsF?.GetValue(camp) as IList;
                return pools == null ? -1 : pools.Count;
            }
            catch { return -1; }
        }

        /// <summary>本机这局该用的颜色：优先战役里已经记下的，其次餐桌选的那三颗。</summary>
        private static int[] ColorsOf(object camp)
        {
            // 1) 战役已经有颜色 → 原样用
            try
            {
                var arr = _usedColorF?.GetValue(camp) as Array;
                if (arr != null && arr.Length > 0)
                {
                    var got = new int[arr.Length];
                    for (int i = 0; i < arr.Length; i++) got[i] = Convert.ToInt32(arr.GetValue(i));
                    return got;
                }
            }
            catch { }

            // 2) 本机挑职业时存下的三颗颜色球（界面已销毁，这是唯一可靠的来源）
            try
            {
                var mine = CareerPicker.LastFilled;
                if (mine != null && mine.Length > 0) return (int[])mine.Clone();
            }
            catch { }

            return null;
        }

        private static Array MakeColorArray(int[] colors)
        {
            var t = _colorEType ?? typeof(int);
            var arr = Array.CreateInstance(t, colors.Length);
            for (int i = 0; i < colors.Length; i++)
            {
                object v;
                try { v = t.IsEnum ? Enum.ToObject(t, colors[i]) : (object)colors[i]; }
                catch { v = colors[i]; }
                arr.SetValue(v, i);
            }
            return arr;
        }

        /// <summary>池子不够就按原版方式重建。返回重建后的张数。</summary>
        private static void EnsurePool(string why)
        {
            var camp = Camp();
            if (camp == null) return;

            int before = PoolCount(camp);
            if (before >= 3) return;                         // 健康：一个字都不动

            var colors = ColorsOf(camp);
            if (colors == null || colors.Length == 0)
            {
                Once("[Coop][掉落] ⚠ 拿不到本机职业色（" + why + "），奖励可能还是占位卡");
                return;
            }

            if (_setUsedColor == null)
            {
                Once("[Coop][掉落] ⚠ 找不到 SetCampaignUsedColorE，没法重建卡池");
                return;
            }

            try
            {
                _setUsedColor.Invoke(camp, new object[] { MakeColorArray(colors) });
                _repairs++;
                Once("[Coop][掉落] 奖励卡池为空（原 " + before + " 张）→ 按原版方式重建：现在 " +
                     PoolCount(camp) + " 张（职业色=" + string.Join("/", Array.ConvertAll(colors, x => x.ToString())) + "，" + why + "）");
            }
            catch (Exception e)
            {
                Once("[Coop][掉落] ⚠ 重建卡池失败（" + why + "）：" + e.Message);
            }
        }

        /// <summary>`GenerateCardLoot` 的 prefix。返回 true = 原版照跑。</summary>
        private static bool Prefix()
        {
            try
            {
                EnsurePool("抽卡前");
                return true;
            }
            catch (Exception e)
            {
                try { DiceCoopPlugin.Log?.LogWarning("[Coop][掉落] 保护自身出错（放行原版）：" + e.Message); } catch { }
                return true;
            }
        }

        private static void Once(string msg)
        {
            if (_logs >= 20) return;
            _logs++;
            try { DiceCoopPlugin.Log?.LogInfo(msg); } catch { }
        }

        /// <summary>给界面/其他模块看的：本局修过几次。</summary>
        internal static int Repairs { get { return _repairs; } }
    }
}
