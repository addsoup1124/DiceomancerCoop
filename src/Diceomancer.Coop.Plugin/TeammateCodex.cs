using System;
using System.Collections.Generic;
using System.Reflection;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 队友面板上的"名字 → 游戏里的中文"。
    ///
    /// 为什么需要它：我们同步的是卡/遗物的**内部名**（`Block` / `Strike` / `TalismanOfPRB`），
    /// 游戏给玩家看的是查表结果（`Card.CardBase::SetCardNameTMP` 的 IL 实证：
    /// `StringDatabase.GetLocalizedString("CardName", 内部名)`）。不查表就直接显示，
    /// 跟原生界面差得远（用户 m03944 的原话就是"卡牌是有具体名字的，而不是代码里的英文"）。
    ///
    /// 表名是"试出来的"，因为我们只从 IL 里看到 `CardName` / `Relic` 两个确定的名字：
    /// 卡名、遗物名有确证；描述那几张表按常见命名依次试，全都查不到就退回内部名。
    /// **绝不留空**：空字符串会让人以为"他没有这件东西"。
    /// </summary>
    internal static class TeammateCodex
    {
        private static readonly Dictionary<string, string> _card = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> _cardDesc = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> _relic = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> _relicDesc = new Dictionary<string, string>();
        private static readonly Dictionary<string, UnityEngine.Sprite> _relicIcon =
            new Dictionary<string, UnityEngine.Sprite>();
        private static object _relicSoList;

        private static readonly string[] CardNameTables = { "CardName" };
        private static readonly string[] CardDescTables = { "CardDescription", "CardDesc", "CardText" };
        private static readonly string[] RelicNameTables = { "Relic", "RelicName" };
        private static readonly string[] RelicDescTables = { "RelicDescription", "RelicDesc", "RelicText" };

        /// <summary>
        /// 卡的显示名（中文）。
        ///
        /// 顺序：① 让游戏本体自己说（`TeammateCardView.NameOf`，Spawn 真卡读 `cardNameTextMeshPro`）——
        /// 它连升级牌的 "+" 和 `specialUpgradedCardName` 都处理好了；
        /// ② 退回查 `CardName` 表；③ 都没有就原样返回内部名。
        ///
        /// 用户 m02907：`TheStupidWay` / `WellPrepared+` 直接被显示出来了。
        /// 根因是我们自己按内部名查表：升级牌的名字带 "+"，表里永远没有这个键；
        /// 个别牌（傻瓜之道）连基名也没查到。
        /// </summary>
        internal static string Card(string key)
        {
            if (string.IsNullOrEmpty(key)) return key;

            bool upgraded = key.Length > 1 && key[key.Length - 1] == '+';
            string baseName = upgraded ? key.Substring(0, key.Length - 1) : key;

            try
            {
                var native = TeammateCardView.NameOf(baseName);
                if (!string.IsNullOrEmpty(native) && native != baseName)
                {
                    // 游戏自己给的名字里已经带 "+"，别再加一遍
                    if (upgraded && !native.EndsWith("+", StringComparison.Ordinal)) return native + "+";
                    return native;
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][面板] 取卡名失败：" + e.Message);
            }

            var hit = Lookup(_card, baseName, CardNameTables);
            if (!string.IsNullOrEmpty(hit) && hit != baseName)
                return upgraded ? hit + "+" : hit;

            return key;
        }

        /// <summary>
        /// 卡的描述文字。先问游戏自己要（`CardBase::SetCardDescriptionByEffectDescription`
        /// 是遍历 effectBases 调 `EffectBase::GetEffectLocalizeDescription` 拼出来的，任何本地化表里都没有），
        /// 拿不到再退回猜表名。全落空返回 null（调用方自己决定显示什么）。
        /// </summary>
        internal static string CardDesc(string key)
        {
            try
            {
                var native = TeammateCardView.Describe(key);
                if (!string.IsNullOrEmpty(native)) return native;
            }
            catch { }
            return Lookup(_cardDesc, key, CardDescTables);
        }

        /// <summary>遗物的显示名（中文）。查不到就是内部名本身。</summary>
        internal static string Relic(string key)
        {
            return Lookup(_relic, key, RelicNameTables);
        }

        /// <summary>
        /// 遗物的描述文字。查不到返回 null。
        ///
        /// 先走游戏自己那条路（`TeammateRelicView.Describe`：造一件临时遗物、生成效果、取拼好的文字），
        /// 因为遗物说明**不在任何本地化表里** —— IL 实证 `RelicHolder::GetRelicLocalizedDescriptionForTooltip`
        /// = 稀有度 + `RelicBase::GetEffectDescription`，是现场拼出来的。下面的表名只是兜底。
        /// </summary>
        internal static string RelicDesc(string key)
        {
            string native = null;
            try { native = TeammateRelicView.Describe(key); }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][面板] 取遗物说明失败：" + e.Message);
            }
            if (!string.IsNullOrEmpty(native)) return native;
            return Lookup(_relicDesc, key, RelicDescTables);
        }

        /// <summary>
        /// 遗物图标。名字 → 图标：从游戏的遗物数据表里按 `relicInfo.relicName` 找同名的
        /// `RelicSo`，读它的 `relicIcon`。（IL 实证：`RelicManager::GenerateRelic` 用的就是
        /// `Relic.RelicSo::relicIcon`。）
        ///
        /// 拿不到返回 null —— 调用方会退回"名字首字 + 色块"，不留空洞。
        /// </summary>
        internal static UnityEngine.Sprite RelicIcon(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;

            UnityEngine.Sprite hit;
            if (_relicIcon.TryGetValue(key, out hit)) return hit;

            UnityEngine.Sprite found = null;
            try
            {
                var list = RelicSoList();
                if (list != null)
                {
                    var arr = list as System.Collections.IEnumerable;
                    if (arr != null)
                    {
                        foreach (var so in arr)
                        {
                            if (so == null) continue;
                            string name = RelicSoName(so);
                            if (string.IsNullOrEmpty(name)) continue;
                            if (!string.Equals(name, key, StringComparison.Ordinal)) continue;
                            found = RelicSoIcon(so);
                            break;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][面板] 取遗物图标时出错：" + e.Message);
                found = null;
            }

            _relicIcon[key] = found;
            return found;
        }

        // ── 卡面图：CardSo.cardArt（字段实锤：cardName / cardArt / alterArtSpriteInfo / …） ──
        private static readonly Dictionary<string, UnityEngine.Sprite> _cardArt =
            new Dictionary<string, UnityEngine.Sprite>();

        private static object _cardDataMgr;
        private static MethodInfo _getCardSo;
        private static FieldInfo _soArt;

        internal static UnityEngine.Sprite CardArt(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            UnityEngine.Sprite cached;
            if (_cardArt.TryGetValue(key, out cached)) return cached;

            UnityEngine.Sprite found = null;
            try
            {
                if (_getCardSo == null || _soArt == null || _soArtAlt == null)
                {
                    var asm = StaticReferences.GameAssembly();
                    var soType = asm == null ? null : asm.GetType("Card.CardSo");
                    if (soType != null)
                    {
                        _getCardSo = FindCardDataManager(asm);
                        _soArt = soType.GetField("cardArt",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        // 有些卡的图不在 cardArt，而在 alterArtSpriteInfo.alterArtSprite。
                        var altType = asm.GetType("Card.AlterArtSpriteInfo");
                        _soArtAlt = soType.GetField("alterArtSpriteInfo",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _soAltSprite = altType == null ? null : altType.GetField("alterArtSprite",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                }

                if (_getCardSo != null && _soArt != null)
                {
                    var so = _getCardSo.Invoke(_cardDataMgr, new object[] { key });
                    // 查不到时游戏会回 EmptyCard（卡名对不上），当没查到处理。
                    if (so != null && NameMatches(so, key))
                    {
                        found = AsSprite(_soArt.GetValue(so));
                        if (found == null && _soArtAlt != null && _soAltSprite != null)
                        {
                            var alt = _soArtAlt.GetValue(so);
                            if (alt != null) found = AsSprite(_soAltSprite.GetValue(alt));
                        }
                    }
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][面板] 取卡面图失败：" + e.Message);
                found = null;
            }

            // 只缓存拿到图的；没拿到的一次可能是数据还没加载完，下次再试。
            if (found != null) _cardArt[key] = found;
            return found;
        }

        private static FieldInfo _soArtAlt;
        private static FieldInfo _soAltSprite;

        /// <summary>游戏查不到卡名时回的是 `EmptyCard`：卡名对不上就当没有。</summary>
        private static bool NameMatches(object so, string key)
        {
            try
            {
                var f = _soArt == null ? null : so.GetType().GetField("cardName",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return true;
                string n = f.GetValue(so) as string;
                if (string.IsNullOrEmpty(n)) return true;
                return string.Equals(n, key, StringComparison.Ordinal);
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 拿 `GameData.CardDataManager` 实例，返回它的 `GetCardSoByName`。
        /// 它是 MonoBehaviour 且游戏没往 `DataManager` 上挂 getter（IL 实证 `DataManager` 只有
        /// `GetAbilityDataManager` / `GetRelicDataManager`），所以静态 `Instance` 拿不到就全场景扫一遍。
        /// </summary>
        private static MethodInfo FindCardDataManager(Assembly asm)
        {
            var dmType = asm == null ? null : asm.GetType("GameData.CardDataManager");
            if (dmType == null) return null;

            if (_cardDataMgr == null)
            {
                var instField = dmType.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (instField != null) _cardDataMgr = instField.GetValue(null);
            }
            if (_cardDataMgr == null)
            {
                var instProp = dmType.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (instProp != null) _cardDataMgr = instProp.GetValue(null, null);
            }
            if (_cardDataMgr == null)
            {
                var all = UnityEngine.Resources.FindObjectsOfTypeAll(dmType);
                if (all != null && all.Length > 0) _cardDataMgr = all[0];
            }

            return dmType.GetMethod("GetCardSoByName",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }

        /// <summary>CardSo.cardArt 可能是 Sprite，也可能套一层资源引用：两种都试。</summary>
        private static UnityEngine.Sprite AsSprite(object v)
        {
            if (v == null) return null;
            var sp = v as UnityEngine.Sprite;
            if (sp != null) return sp;

            var t = v.GetType();
            var p = t.GetProperty("Asset") ?? t.GetProperty("asset");
            if (p != null)
            {
                var a = p.GetValue(v, null) as UnityEngine.Sprite;
                if (a != null) return a;
            }

            var f = t.GetField("asset") ?? t.GetField("Asset") ?? t.GetField("_asset");
            if (f != null) return f.GetValue(v) as UnityEngine.Sprite;
            return null;
        }

        private static object RelicSoList()
        {
            if (_relicSoList != null) return _relicSoList;

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return null;

                var dataMgrType = asm.GetType("GameData.DataManager");
                var relicDataMgrType = asm.GetType("GameData.RelicDataManager");
                if (dataMgrType == null || relicDataMgrType == null) return null;

                var instField = dataMgrType.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object dataMgr = instField?.GetValue(null);
                if (dataMgr == null) return null;

                var getRelicData = dataMgrType.GetMethod("GetRelicDataManager",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object relicDataMgr = getRelicData?.Invoke(dataMgr, null);
                if (relicDataMgr == null) return null;

                var getAll = relicDataMgrType.GetMethod("GetAllInGameRelicSo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _relicSoList = getAll?.Invoke(relicDataMgr, null);
                return _relicSoList;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][面板] 拿不到遗物数据表：" + e.Message);
                return null;
            }
        }

        private static FieldInfo _soName;
        private static FieldInfo _soInfoName;
        private static FieldInfo _soIcon;

        private static string RelicSoName(object so)
        {
            if (so == null) return null;
            try
            {
                var t = so.GetType();
                if (_soName == null)
                {
                    // 先试 RelicSo 自己有没有名字，再退到 relicInfo.relicName
                    var names = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    foreach (var f in names)
                    {
                        if (f.FieldType == typeof(string) &&
                            (f.Name == "relicName" || f.Name == "RelicName"))
                        {
                            _soName = f;
                            break;
                        }
                    }
                    if (_soName != null)
                    {
                        var v0 = _soName.GetValue(so) as string;
                        if (!string.IsNullOrEmpty(v0)) return v0;
                        _soName = null;   // 空值就别信它，走下面 info
                    }

                    var infoField = t.GetField("relicInfo",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    object info = infoField?.GetValue(so);
                    if (info != null)
                    {
                        _soInfoName = info.GetType().GetField("relicName",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _soName = null;
                        return _soInfoName?.GetValue(info) as string;
                    }
                    return null;
                }

                return _soName.GetValue(so) as string;
            }
            catch
            {
                return null;
            }
        }

        private static UnityEngine.Sprite RelicSoIcon(object so)
        {
            try
            {
                if (_soIcon == null)
                {
                    _soIcon = so.GetType().GetField("relicIcon",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                return _soIcon?.GetValue(so) as UnityEngine.Sprite;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>`key` 是不是内部名（本地化没成功）：用来决定要不要提示"这名字可能没翻"。</summary>
        internal static bool IsRaw(string key)
        {
            if (string.IsNullOrEmpty(key)) return true;
            string cn = Card(key);
            return string.Equals(cn, key, StringComparison.Ordinal);
        }

        private static string Lookup(Dictionary<string, string> cache, string key, string[] tables)
        {
            if (string.IsNullOrEmpty(key)) return null;

            string hit;
            if (cache.TryGetValue(key, out hit)) return hit;

            string found = null;
            for (int i = 0; i < tables.Length && found == null; i++)
            {
                try
                {
                    found = TeammatePanel.LocalizeByKey(tables[i], key);
                }
                catch (Exception e)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][面板] 查表 " + tables[i] + " 时出错：" + e.Message);
                    found = null;
                }
            }

            // 名字类查不到就退回内部名；描述类查不到留 null（调用方会写"没读到说明"）。
            bool isDesc = tables == CardDescTables || tables == RelicDescTables;
            string result = found ?? (isDesc ? null : key);

            cache[key] = result;
            return result;
        }
    }
}
