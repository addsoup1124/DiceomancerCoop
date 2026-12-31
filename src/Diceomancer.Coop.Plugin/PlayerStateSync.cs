using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 自己角色的可见状态 → 同伴。
    ///
    /// **为什么必须有这一层**：这个游戏是第一人称的，队友的角色在画面里根本不出现
    /// （用户 m03184 说得很清楚）。所以"看到队友"只能靠我们自己画一块 UI，
    /// 而 UI 上的数字必须由对方推过来 —— 这正是 DESIGN §2.0 里那句
    /// 「队友的血量默认看不见 → **一旦加了队友状态 UI，立刻变成要同步**」。
    ///
    /// 传的**只有能看见的那几个数**（血量 / 手牌数 / 牌库 / 弃牌 / 金币 / 遗物名字），
    /// 不传手牌内容 —— 那属于私有信息，等有人要看牌库时再单独开一条明确的请求。
    /// </summary>
    internal static class PlayerStateSync
    {
        private static bool _failed;

        private static Func<object> _player;        // CharacterPlayer.Instance
        private static MethodInfo _getHp;
        private static MethodInfo _getMaxHp;
        private static Func<object> _cards;         // CardManager.Instance
        private static MethodInfo _getAll;          // GetAllPlayerCards
        private static MethodInfo _getLib;          // GetCardLibrary
        private static MethodInfo _getGrave;        // GetCardGrave（弃牌堆）
        private static FieldInfo _fHandField;      // CardManager.cardHand（List<CardBase>）
        private static FieldInfo _fDrawPile;        // CardManager.drawPile
        private static bool _deckSrcLogged;

        /// <summary>采样诊断：上一次打出去的五个数，只有变了才再打一行（不刷日志）。</summary>
        private static string _dbgSig;         // 牌库张数来源只打一次自证日志

        // FastChanged 用：上一帧看到的 金币/抽牌堆/弃牌堆/手牌/能量。
        // 这张表原来只盯血/节点/战斗，牌堆和能量变了没人置脏，于是战斗里"数字不更新"（m04817）。
        private static int _fGold = -2, _fDraw = -2, _fDisc = -2, _fHandN = -2, _fEnergy = -2;
        private static FieldInfo _fCardLibrary;     // CardManager.cardLibrary（抽牌堆列表）
        private static FieldInfo _fCardGrave;       // CardManager.cardGrave（弃牌堆列表）
        private static FieldInfo _fDiscardPile;     // CardManager.discardPile
        private static FieldInfo _fPileRNumber;     // DrawPile/DiscardPile.rNumber
        private static MethodInfo _pileNumber;      // RNumber.GetStableIntNumber()
        private static Func<object> _money;         // MoneyManager.Instance
        private static MethodInfo _getMoney;
        private static Func<object> _relics;        // RelicManager.Instance
        private static MethodInfo _getRelics;
        private static FieldInfo _relicName;        // RelicHolder.RelicName（其实没这个字段，留着兜底）
        private static FieldInfo _relicBase;        // RelicHolder.Relic（RelicBase）
        private static FieldInfo _relicBaseName;    // RelicBase.RelicName（真的名字在这儿）
        private static MethodInfo _mRelicDesc;      // RelicHolder.GetRelicLocalizedDescriptionForTooltip()
        private static MethodInfo _mEffectDesc;     // RelicBase.GetEffectDescription(bool)（tooltip 模式）
        private static FieldInfo _fHolderRelic;     // RelicHolder.Relic（RelicBase）
        private static FieldInfo _fDescTmp;         // RelicHolder.relicDescription（TMPro.TextMeshPro）
        private static int _descWarned;
        private static Func<object> _map;
        private static MethodInfo _pathLength;

        private static string _lastSent = "";
        private static uint _lastPushedGen;
        private static int _lastPeers = -1;

        /// <summary>StatePusher 的键（const string，不拼串，零分配）。</summary>
        private const string Key = StatePusher.KeyPlayerState;

        /// <summary>上一次"便宜检测"看到的几个数。任何一个变了才置脏、才去跑贵的 Capture()。</summary>
        private static int _fHp = int.MinValue, _fMax = int.MinValue, _fBattle = -1,
                           _fNode = int.MinValue, _fDown = -1, _fWhere = -1;
        private static FieldInfo _cardInfoField;

        // 特殊状态 / 能力（队友面板上"他中了什么、身上有什么"）
        private static FieldInfo _specialStates;      // Character.specialStates
        private static FieldInfo _abilitiesField;     // Character.abilities
        private static FieldInfo _stateNameField;     // SpecialStateBase.specialNumberName
        private static FieldInfo _stateRNumberField;  // SpecialStateBase.specialStateRNumberInHierarchy
        private static FieldInfo _abilityNameField;   // AbilityBase 里的名字字段
        private static MethodInfo _rNumInt;           // RNumber.GetStableIntNumber()
        private static bool _cardInfoProbed;

        // `Card.CardBase.cardUpgradeInfo`（实测类型 = Card.CardUpgradeInfo，里面有 isUpgraded）。
        // 这是**卡牌自己身上**的升级标记，不用去猜「卡上有没有一份 CardInfo」。
        private static FieldInfo _cardUpgradeInfoField;
        private static bool _cardUpgradeProbed;

        internal static int Sent;
        internal static int Applied;

        /// <summary>同伴最新的状态（同伴没连上时为 null）。UI 直接读这个。</summary>
        internal static PlayerStateAction Remote { get; private set; }

        /// <summary>
        /// 最近一次**真的收到**队友状态的时间。队友面板靠它判断"我手上的这些数字是不是还活着"：
        /// 超过几秒没心跳就把面板收起来。用户 m09412 看到的是反例 —— 人都回主菜单了，
        /// 面板还挂着上一局的「P0 在路上 第1段·0号 50/50」，那是缓存里的旧数据，
        /// 不是"预设"，但它跟"预设"一样会骗人。
        /// </summary>
        internal static double LastHeard { get; private set; } = -999.0;

        /// <summary>
        /// 队友数据还能用吗。
        ///
        /// ★ 这里**不再按"多久没收到包"判**：状态包现在是"变化才发"，静止的队友本来就不会有新包，
        /// 拿时间窗判会把"站在地图上没动的人"判成"不在"（就是用户 m09412 看到的面板假死）。
        /// 唯一权威是 `PeerHealth.Gone`（握手 / 传输层事件），见 WORKORDER §1.2。
        /// `seconds` 参数保留只为不破坏已有调用点，已经不参与判断。
        /// </summary>
        internal static bool Fresh(float seconds)
        {
            var r = Remote;
            return r != null && !PeerHealth.Gone(new PeerId(r.Peer));
        }

        internal static bool Ready => !_failed && _player != null;

        private static Type FindType(string simpleName)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return null;
                foreach (var t in asm.GetTypes())
                {
                    if (t != null && t.Name == simpleName) return t;
                }
            }
            catch { }
            return null;
        }

        /// <summary>取某个类型的静态单例字段 `Instance`（这个游戏到处是这个写法）。</summary>
        private static Func<object> InstanceOf(Type t)
        {
            if (t == null) return null;
            // Instance 有的是静态字段，有的是静态属性（`Combat.CardManager` 就是
            // `public CardManager get_Instance()`，没有字段）—— 两种都要认，否则拿到 null，
            // 手牌数/抽牌堆/弃牌堆会一路是 0（实测 2026-10-20 那把就是这个原因）。
            var f = t.GetField("Instance",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (f != null)
            {
                return () =>
                {
                    try { return f.GetValue(null); } catch { return null; }
                };
            }

            var p = t.GetProperty("Instance",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (p != null)
            {
                return () =>
                {
                    try { return p.GetValue(null, null); } catch { return null; }
                };
            }

            return null;
        }

        private static MethodInfo Method(Type t, string name, int argc,
                                        BindingFlags flags = BindingFlags.Public | BindingFlags.Instance)
        {
            if (t == null) return null;
            foreach (var m in t.GetMethods(flags))
            {
                if (m.Name == name && m.GetParameters().Length == argc) return m;
            }
            return null;
        }

        internal static void Resolve()
        {
            if (_failed) return;
            try
            {
                var playerType = FindType("CharacterPlayer");
                _player = InstanceOf(playerType);
                _getHp = Method(playerType, "GetHealthPoint", 0);
                _getMaxHp = Method(playerType, "GetMaxHealthPoint", 0);

                var cardType = FindType("CardManager");
                _cards = InstanceOf(cardType);
                _getAll = Method(cardType, "GetAllPlayerCards", 0);
                _getLib = Method(cardType, "GetCardLibrary", 0);
            _getGrave = Method(cardType, "GetCardGrave", 0);
                // （弃牌堆张数走 discardPile.rNumber，不需要 GetCardGrave）

                // 抽牌堆 / 弃牌堆：CardManager 上是两个组件字段，堆的"数字"挂在它们的 rNumber 上
                var cf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _fHandField = cardType?.GetField("cardHand", cf);
            _fDrawPile = cardType?.GetField("drawPile", cf);
                _fDiscardPile = cardType?.GetField("discardPile", cf);
        _fCardLibrary = cardType?.GetField("cardLibrary", cf);
        _fCardGrave = cardType?.GetField("cardGrave", cf);
                var rnType = FindType("RNumber");
                _pileNumber = rnType?.GetMethod("GetStableIntNumber", cf);
                if (_pileNumber == null) _pileNumber = rnType?.GetMethod("GetCollapsedNumber", cf);

                var moneyType = FindType("MoneyManager");
                _money = InstanceOf(moneyType);
                _getMoney = Method(moneyType, "GetMoney", 0);

                var relicType = FindType("RelicManager");
                _relics = InstanceOf(relicType);
                _getRelics = Method(relicType, "GetAllPlayerRelics", 0);
                var holderType = FindType("RelicHolder");
                _relicBase = holderType?.GetField("Relic",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _relicBaseName = _relicBase == null
                    ? null
                    : _relicBase.FieldType.GetField("RelicName",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _relicName = holderType?.GetField("RelicName",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                // 遗物说明的**原生出处**：RelicHolder 自己就有这个方法，0 参数返回 string。
                // 不要再本地重造遗物去算（细节见 TeammateRelicView 顶部的注释）。
                _mRelicDesc = Method(holderType, "GetRelicLocalizedDescriptionForTooltip", 0);
                _fHolderRelic = _relicBase;   // 同一个字段，换个名字好读
                _fDescTmp = holderType?.GetField("relicDescription",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_relicBase != null)
                    _mEffectDesc = Method(_relicBase.FieldType, "GetEffectDescription", 1);

                var mapType = FindType("MapManager");
                _map = InstanceOf(mapType);
                _pathLength = Method(mapType, "PathLength", 0);

                // 特殊状态 / 能力：Character 上的两个 List 字段
                var constFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var charType = FindType("Character");
                _specialStates = charType?.GetField("specialStates", constFlags);
                _abilitiesField = charType?.GetField("abilities", constFlags);

                var stateType = FindType("SpecialStateBase");
                _stateNameField = stateType?.GetField("specialNumberName", constFlags);
                _stateRNumberField = stateType?.GetField("specialStateRNumberInHierarchy", constFlags);

                var abilityType = FindType("AbilityBase");
                if (abilityType != null)
                {
                    foreach (var f in abilityType.GetFields(constFlags))
                    {
                        if (f.FieldType == typeof(string) &&
                            (f.Name.IndexOf("name", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            _abilityNameField = f;
                            break;
                        }
                    }
                }

                var rnumType = FindType("RNumber");
                _rNumInt = rnumType?.GetMethod("GetStableIntNumber", constFlags);

                if (_player == null || _getHp == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 拿不到玩家血量，队友面板不会有数");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 队友状态同步：已就绪（自身状态字段变了才发，没有周期、没有心跳）");
                StatePusher.MarkDirty(Key);   // 登记 key
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 解析失败：" + ex.Message);
            }
        }

        private static int Num(Func<object> holder, MethodInfo m)
        {
            try
            {
                if (holder == null || m == null) return 0;
                var o = holder();
                if (o == null) return 0;
                return Convert.ToInt32(m.Invoke(o, null));
            }
            catch { return 0; }
        }

        private static int Len(Func<object> holder, MethodInfo m)
        {
            try
            {
                if (holder == null || m == null) return 0;
                var o = holder();
                if (o == null) return 0;
                var arr = m.Invoke(o, null) as ICollection;
                return arr?.Count ?? 0;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 抽牌堆/弃牌堆现在显示的张数。堆本身是组件，数字挂在它的 `rNumber` 上
        /// （`DrawPile.rNumber` → `RNumber.GetStableIntNumber()`），不是 List.Count。
        /// </summary>
        /// <summary>数一个 List 的元素个数；拿不到只要返回 -1（不知道），绝不拿 0 冒充"没有牌"。</summary>
        private static int CountOfList(MethodInfo getter)
        {
            try
            {
                if (getter == null || _cards == null) return -1;
                var cm = _cards();
                if (cm == null) return -1;
                var list = getter.Invoke(cm, null) as System.Collections.IList;
                if (list == null) return -1;
                return list.Count;
            }
            catch { return -1; }
        }

        private static int PileCount(FieldInfo pileField)
        {
            try
            {
                if (pileField == null || _cards == null || _pileNumber == null) return -1;
                var cm = _cards();
                if (cm == null) return -1;
                var pile = pileField.GetValue(cm);
                if (pile == null) return -1;
                // 每次按**这个实例的实际类型**取 —— 抽牌堆和弃牌堆是两个不同的类型
                // （Card.DrawPile / Card.DiscardPile），共用一个 FieldInfo 会在 GetValue 时抛
                // 「Field rNumber defined on type Card.DiscardPile is not a field on the target
                //  object which is of type Card.DrawPile」。用户日志里那条就是这么来的。
                var fRn = pile.GetType().GetField("rNumber",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var rn = fRn?.GetValue(pile);
                if (rn == null) return -1;
                return Convert.ToInt32(_pileNumber.Invoke(rn, null));
            }
            catch { return -1; }
        }

        /// <summary>取本机节点下标，任何异常都当"不知道"（地图重建期间 `GetCurrentMapNode` 会抛）。</summary>
        private static int SafeNodeIndex()
        {
            try { return PresenceSync.LocalNodeIndex(); }
            catch { return -1; }
        }

        /// <summary>
        /// 我现在到底在哪个界面。只认**实测**，不推断：
        ///   2 = 战斗里（场上有怪）
        ///   1 = 地图上（在局里 —— 有战役进度，或者站在某个地图节点上）
        ///   0 = 交界地 / 主菜单（都还没进局）
        ///
        /// **绝不能再拿 `CareerPicker.HomeRoom()` 的 active 状态判"在交界地"**：
        /// 那个准备房间的对象进局之后照样 `activeInHierarchy`（它是常驻场景的一部分），
        /// 于是"两人都在地图上 → 返回 0 → 面板写『在交界地』"。用户 m09905 看到的就是这个。
        /// 现在它被彻底移出判定链，只用**客观进度**两条腿：
        ///   a) `MapManager.PathLength() > 0` —— 战役进度，交界地时为 0，进图 ≥1；
        ///   b) `PresenceSync.LocalNodeIndex() >= 0` —— 站在某个带 NodeID 的节点上。
        /// **节点下标 0 是合法值**（第1段·0号 = section 0 × 1000 + node 0 = 0），
        /// 所以必须是 `>= 0`，写成 `> 0` 会把第一段 0 号节点判成"不在图上"。
        /// </summary>
        internal static int WhereAmI()
        {
            try
            {
                // 战斗优先：怪还在就算战斗里（这游戏没有别的战斗场景，怪清掉就是结束）
                if (EnemySync.AnyEnemy) return 2;

                // 腿 a：战役进度
                if (Num(_map, _pathLength) > 0) return 1;
                // 腿 b：站在地图节点上（地图重建瞬间 PathLength 可能掉回 0，这条兜住）
                if (SafeNodeIndex() >= 0) return 1;

                // 两条腿都断了：没有进度、也没站在任何节点上 —— 只可能是交界地 / 主菜单。
                return 0;
            }
            catch { return 0; }
        }

        internal static PlayerStateAction Capture()
        {
            var act = new PlayerStateAction
            {
                Peer = DiceCoopPlugin.LocalPeerIndex,
                Hp = Num(_player, _getHp),
                MaxHp = Num(_player, _getMaxHp),
                Gold = Num(_money, _getMoney),
                Floor = Num(_map, _pathLength),
                // 正在战斗里 → 1。场上还有怪就算在战斗里：
                // 这游戏没有别的"战斗场景"，战斗结束怪被清掉，所以这个判据够用。
                InBattle = EnemySync.AnyEnemy ? 1 : 0,
                // 战斗身份 = 所在节点。同节点 = 同一场遭遇（共血、互相等结束回合）；
                // 不同节点 = 各打各的，互不干扰。这是"两人同节点一起打"和"各在各的地方打"的唯一区别。
                BattleId = EnemySync.AnyEnemy ? SafeNodeIndex() : -1,
                Down = DeathSync.SelfDown ? 1 : 0,
                // 站在哪个节点 —— 不在战斗里也有值，用来算"这个点上有几个人"（组队难度按它算）
                NodeIndex = SafeNodeIndex(),
                // 在哪个界面：实测填，队友面板直接照抄（别再用血量猜）
                Where = WhereAmI()
            };

            // 牌库：**整局持有的那副牌**。
            // 用户实测报「层 13、牌库 6」—— 初始牌组都不止 6 张，说明原来取的
            // `GetCardLibrary()` 只是"当前抽牌堆"（战斗里抽完就空），不是他养的那副牌。
            // IL 实录 `Combat.CardManager::GetAllPlayerCards` = `allPlayerCards.ToArray()`，
            // 这个 List 是**整副牌**：手牌 + 抽牌堆 + 弃牌堆 + 结算堆 + 打出区全在里面
            // （只有 GameStartPlayerCardInitial / AfterBattleCleanAllCardsToLibrary 会整批动它），
            // 也就是玩家这一局真正拥有的全部卡牌数。所以牌库张数以它为准。
            try
            {
                var deck = new List<string>();
                var cmDeck = _cards?.Invoke();
                var arr = cmDeck == null || _getAll == null ? null : _getAll.Invoke(cmDeck, null) as IList;
                string src = "GetAllPlayerCards";
                if (arr == null && _getLib != null && cmDeck != null)
                {
                    arr = _getLib.Invoke(cmDeck, null) as IList;
                    src = "GetCardLibrary(兜底)";
                }
                if (arr != null)
                {
                    foreach (var c in arr)
                    {
                        if (c == null) continue;
                        string n = CardName(c);
                        if (!string.IsNullOrEmpty(n)) deck.Add(n);
                    }
                }
                deck.Sort(StringComparer.Ordinal);
                act.DeckCount = deck.Count;
                act.DeckNames = string.Join("\u001F", deck.ToArray());

                if (!_deckSrcLogged)
                {
                    _deckSrcLogged = true;
                    int libCount = 0;
                    try
                    {
                        var lib = _cards == null || _getLib == null ? null : _getLib.Invoke(_cards(), null) as IList;
                        libCount = lib?.Count ?? 0;
                    }
                    catch { }
                    DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 牌库张数来源=" + src +
                                                "，共 " + deck.Count + " 张（对照 GetCardLibrary=" + libCount + " 张）");
                }

                // 战斗中的三个堆。这几个数字骰子能直接改，所以必须实时给队友看；
                // 手牌 = cardHand 这个 List<CardBase> 的长度（不是 GetAllPlayerCards —— 那是整副牌）。
                var cmNow = _cards?.Invoke();
                var hand = _fHandField == null || cmNow == null ? null : _fHandField.GetValue(cmNow) as IList;
                act.HandCount = hand?.Count ?? 0;
                // 抽牌堆/弃牌堆是 CardManager 里的两个 List：直接数元素个数，
            // 不去读堆组件上那个 rNumber（那个数是 UI 上的别的量，跟张数对不上）。
            act.DrawCount = CountList(_fCardLibrary);
            if (act.DrawCount < 0) act.DrawCount = PileCount(_fDrawPile);
                // 弃牌堆同理。字段（GameAdapterBridge 里 PlayerStateAction.DiscardCount）
                // 早就存在，只是一直没人填，面板那格永远显示「—」。
                act.DiscardCount = CountList(_fCardGrave);
                if (act.DiscardCount < 0) act.DiscardCount = PileCount(_fDiscardPile);
                try { act.Energy = TeammateResource.LocalEnergy(); } catch { act.Energy = -1; }
                try { act.EnergyMax = TeammateResource.LocalEnergyMax(); } catch { act.EnergyMax = -1; }
            }
            catch { }

            // 采样诊断：只有这五个数变了才打一行（用来定位面板显示不对时，到底是采到旧值还是没采）。
            try
            {
                string sig = "HP " + act.Hp + "/" + act.MaxHp + "  金 " + act.Gold + "  抽 " + act.DrawCount + "  弃 " + act.DiscardCount + "  手 " + act.HandCount + "  能 " + act.Energy;
                if (sig != _dbgSig)
                {
                    _dbgSig = sig;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][状态采样] " + sig);

                    // 对照行：把 CardManager 里所有"可能被当成抽牌堆"的列表长度并排打出来。
                    // 用户 m01224 报抽牌堆对不上，但只看面板那一个数分不清是采错源还是显示错位 ——
                    // 这一行能一次定案（哪一列跟屏幕上牌堆图标的数字一致，就用哪一列）。
                    try
                    {
                        DiceCoopPlugin.Log?.LogInfo("[Coop][牌堆诊断]"
                            + " cardLibrary=" + CountField("cardLibrary")
                            + " cardHand=" + CountField("cardHand")
                            + " cardGrave=" + CountField("cardGrave")
                            + " cardExerted=" + CountField("cardExerted")
                            + " cardStack=" + CountField("cardStack")
                            + " allPlayerCards=" + CountField("allPlayerCards"));
                    }
                    catch { }
                }
            }
            catch { }

            // 遗物**不同步**：遗物是自己攒的、自己看的，同伴不需要看你的遗物列表。
            // 而伤害最终体现在怪物血量上（EnemySync 已经在同步绝对值）。发它们只是把私有数据摊开，没有用处。
            // （遗物同理：用户明确说"这种东西每个人自己看就好了"。）


            return act;
        }

        /// <summary>
        /// 本机身上的遗物名字（`RelicManager.GetAllPlayerRelics()` → `RelicHolder.RelicName`），
        /// 用 `\u001F` 分隔；**读不到返回 null**（不是空串 —— 空串 = 真的没有遗物）。
        ///
        /// 只在**队友点开我的详情页**时被叫一次（见 `TeammateDetail.OnRequest`），
        /// 不进 `Capture()`、不进签名、不走周期：遗物各看各的，被问才答。
        ///
        /// 反射句柄（`_relics` / `_getRelics` / `_relicName`）在 <see cref="Prepare"/> 里早就抓好了
        /// —— 它们当初就是为了遗物同步准备的，后来遗物不同步了，句柄一直闲着。
        /// </summary>
        // ── 按 CardManager 自己的三个列表数牌 ──────────────────────────────
        // 游戏的 CardManager 把牌放在三个 List<CardBase> 字段里：
        //   cardLibrary = 抽牌堆（还没摸到的），cardHand = 手牌，cardGrave = 弃牌堆。
        // 之前读的 pile.rNumber 是牌堆界面上的**总数**，所以永远给 10。
        /// <summary>按字段名数牌（诊断用；只在快照变化时调一次，反射开销可以忽略）。</summary>
        private static int CountField(string name)
        {
            try
            {
                var cm = _cards();
                if (cm == null) return -1;
                var f = cm.GetType().GetField(name,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance);
                if (f == null) return -2;
                var list = f.GetValue(cm) as System.Collections.IList;
                return list == null ? -3 : list.Count;
            }
            catch { return -4; }
        }

        private static int CountList(FieldInfo f)
        {
            try
            {
                if (f == null || _cards() == null) return -1;
                var list = f.GetValue(_cards()) as System.Collections.IList;
                return list == null ? -1 : list.Count;
            }
            catch { return -1; }
        }

        internal static string CaptureRelics(out int count)
        {
            string descs;
            return CaptureRelics(out count, out descs);
        }

        /// <summary>
        /// 把自己身上的遗物念一份：名字 + 每条的原生说明。
        /// 名字和说明**同长度、同下标**（说明里没有分隔符；取不到的写空串，不占位错位）。
        /// </summary>
        internal static string CaptureRelics(out int count, out string descs)
        {
            count = 0;
            descs = "";
            try
            {
                if (!Ready) return null;

                var mgr = _relics?.Invoke();
                if (mgr == null || _getRelics == null) return null;

                var arr = _getRelics.Invoke(mgr, null) as IEnumerable;
                if (arr == null) return null;

                var names = new List<string>();
                var pairs = new List<KeyValuePair<string, string>>();
                foreach (var r in arr)
                {
                    // Unity 的"假 null"：被销毁的 RelicHolder 引用不是 null，但 == null 成立。
                    // 不认这个就会在 `_relicName.GetValue` 上抛，或者把一个空名字发给队友。
                    var uo = r as UnityEngine.Object;
                    if (uo == null) continue;

                    // 名字**不在** RelicHolder 上：真实路径是
                    //   RelicHolder.Relic（一个 RelicBase）→ RelicBase.RelicName
                    // 以前读 `RelicHolder.RelicName`（并不存在这个字段），拿到的永远是 null，
                    // 于是面板上显示成类型名「RelicHolder」。
                    string n = null;
                    try { n = _relicName == null ? null : _relicName.GetValue(r) as string; }
                    catch { }
                    if (string.IsNullOrEmpty(n))
                    {
                        try
                        {
                            object baseRelic = _relicBase == null ? null : _relicBase.GetValue(r);
                            if (baseRelic != null && _relicBaseName != null)
                                n = _relicBaseName.GetValue(baseRelic) as string;
                        }
                        catch { }
                    }
                    if (string.IsNullOrEmpty(n)) n = r.GetType().Name;

                    // 说明跟着名字一起排（下面按名字字典序重排，名字和说明必须一起换位，
                    // 否则面板上会出现"名字是 A、说明是 B"这种串行）。
                    pairs.Add(new KeyValuePair<string, string>(n, ReadRelicDesc(r)));
                }

                pairs.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

                var ds = new List<string>();
                foreach (var p in pairs)
                {
                    names.Add(p.Key);
                    ds.Add(p.Value ?? "");
                }

                count = names.Count;
                descs = string.Join("\u001F", ds.ToArray());
                return string.Join("\u001F", names.ToArray());
            }
            catch
            {
                count = 0;
                descs = "";
                return null;
            }
        }

        /// <summary>
        /// 某个 RelicHolder 的原生说明；取不到返回空串（绝不抛给上层）。
        ///
        /// **兜底链**（主动遗物和被动遗物在游戏里是两条路，任一条取不到就换下一条）：
        /// ① `GetRelicLocalizedDescriptionForTooltip()` —— 原生 tooltip 全文（稀有度 + 效果）；
        /// ② `RelicBase.GetEffectDescription(true)` —— 同上的本体（①②只差稀有度前缀）；
        /// ③ `relicDescription.text` —— `Initialize` 时 `GenerateDescription()` 写进去的那份；
        /// ④ 本地化表 `Relic` 的 `<遗物名>_SpDes`（`ExtraStringForSpecialRelic` 用的键）。
        /// </summary>
        private static string ReadRelicDesc(object holder)
        {
            if (holder == null) return "";

            // ① 原生 tooltip 全文
            string d = TryDesc(holder, "tooltip", () => _mRelicDesc == null ? null : _mRelicDesc.Invoke(holder, null) as string);
            if (!string.IsNullOrEmpty(d)) return d;

            // ② 只要效果本体（tooltip 模式）
            string name = ReadRelicName(holder);
            d = TryDesc(holder, "效果说明", () =>
            {
                object relic = _fHolderRelic == null ? null : _fHolderRelic.GetValue(holder);
                if (relic == null || _mEffectDesc == null) return null;
                return _mEffectDesc.Invoke(relic, new object[] { true }) as string;
            });
            if (!string.IsNullOrEmpty(d)) return d;

            // ③ 初始化时已经写进那行 TMP 里的文本
            d = TryDesc(holder, "说明文本", () =>
            {
                var tmp = _fDescTmp == null ? null : _fDescTmp.GetValue(holder);
                if (tmp == null) return null;
                var p = tmp.GetType().GetProperty("text",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return p == null ? null : p.GetValue(tmp, null) as string;
            });
            if (!string.IsNullOrEmpty(d)) return d;

            // ④ 特殊遗物的专表键
            if (!string.IsNullOrEmpty(name))
            {
                d = TryDesc(holder, "特殊说明键", () => TeammatePanel.LocalizeByKey("Relic", name + "_SpDes"));
                if (!string.IsNullOrEmpty(d)) return d;
            }

            return "";
        }

        private static string TryDesc(object holder, string what, Func<string> f)
        {
            try
            {
                return CleanDesc(f());
            }
            catch (Exception e)
            {
                var inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                if (_descWarned < 6)
                {
                    _descWarned++;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 取遗物说明·" + what + "失败：" +
                                                   inner.GetType().Name + "：" + inner.Message);
                }
                return "";
            }
        }

        /// <summary>遗物的原始名字（`RelicBase.RelicName`）。</summary>
        private static string ReadRelicName(object holder)
        {
            try
            {
                object relic = _fHolderRelic == null ? null : _fHolderRelic.GetValue(holder);
                if (relic == null || _relicBaseName == null) return null;
                return _relicBaseName.GetValue(relic) as string;
            }
            catch { return null; }
        }

        /// <summary>
        /// 说明文字清一遍：`<br>` 换成真换行；去掉 `<sprite=…>`（那是游戏字体里的图，
        /// 我们这边字体没有，留着会显示成一串方框）；分隔符一律抹掉，免得串行。
        /// </summary>
        private static string CleanDesc(string d)
        {
            if (string.IsNullOrEmpty(d)) return "";

            d = d.Replace("<br />", "\n").Replace("<br/>", "\n").Replace("<br>", "\n");

            while (true)
            {
                int i = d.IndexOf("<sprite=", StringComparison.Ordinal);
                if (i < 0) break;
                int j = d.IndexOf('>', i);
                if (j < 0) { d = d.Substring(0, i); break; }
                d = d.Substring(0, i) + d.Substring(j + 1);
            }

            d = d.Replace('\u001F', ' ').Replace('\u001E', ' ');
            return d.Trim();
        }

        /// <summary>特殊状态的名字（`specialNumberName`），取不到就退回类型名。</summary>
        private static string ReadStateName(object st)
        {
            try
            {
                if (_stateNameField != null)
                {
                    var v = _stateNameField.GetValue(st) as string;
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }
            catch { }
            return st.GetType().Name;
        }

        /// <summary>特殊状态的层数 / 数值（`specialStateRNumberInHierarchy` → `GetStableIntNumber`）。</summary>
        private static int ReadStateNumber(object st)
        {
            try
            {
                if (_stateRNumberField == null || _rNumInt == null) return 0;
                var r = _stateRNumberField.GetValue(st);
                if (r == null) return 0;
                return Convert.ToInt32(_rNumInt.Invoke(r, null));
            }
            catch { return 0; }
        }

        private static string ReadAbilityName(object ab)
        {
            try
            {
                if (_abilityNameField != null)
                {
                    var v = _abilityNameField.GetValue(ab) as string;
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }
            catch { }
            return ab.GetType().Name;
        }

        /// <summary>
        /// 卡牌在牌库里的"样子"：名字 + 是否已升级。
        ///
        /// 为什么要带升级标记：升级牌**名字不变**（`CardInfo.cardName` 一样），
        /// 变的是 `CardInfo.cardUpgradeInfo.isUpgraded` 和效果数值。
        /// 只比名字的话，队友那边永远看不到你升级过的牌。
        /// </summary>
        private static string CardName(object card)
        {
            try
            {
                var core = StaticReferences.CardBaseGetCardCoreInfo;
                if (core == null) return null;
                object info = core.Invoke(card, null);
                if (info == null) return null;
                string name = info.GetType().GetField("CardName")?.GetValue(info) as string;
                if (string.IsNullOrEmpty(name)) return null;
                return IsUpgraded(card) ? name + "+" : name;
            }
            catch { return null; }
        }

        /// <summary>
        /// 读 `CardInfo.cardUpgradeInfo.isUpgraded`。
        /// 走卡牌自己身上那份 `CardInfo`（不当场深拷贝，免得每 2 秒给整副牌做一次 deep copy）。
        /// </summary>
        private static bool IsUpgraded(object card)
        {
            try
            {
                if (card == null) return false;

                // ── 首选：卡牌自己的 cardUpgradeInfo.isUpgraded ──────────────
                // （反编译实测的字段，不是猜的：Card.CardBase.cardUpgradeInfo : Card.CardUpgradeInfo，
                //   Card.CardUpgradeInfo.isUpgraded : bool）
                if (!_cardUpgradeProbed)
                {
                    _cardUpgradeProbed = true;
                    var ct = card.GetType();
                    const BindingFlags UF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    for (var t = ct; t != null && _cardUpgradeInfoField == null; t = t.BaseType)
                        _cardUpgradeInfoField = t.GetField("cardUpgradeInfo", UF);
                }
                if (_cardUpgradeInfoField != null)
                {
                    object u0 = _cardUpgradeInfoField.GetValue(card);   // 结构体 → 装箱副本
                    if (u0 != null)
                    {
                        var fUp = u0.GetType().GetField("isUpgraded",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var v0 = fUp?.GetValue(u0);
                        if (v0 is bool b0) return b0;
                    }
                }

                if (!_cardInfoProbed)
                {
                    _cardInfoProbed = true;
                    var t = card.GetType();
                    const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    foreach (var n in new[] { "_cardInfo", "cardInfo", "<CardInfo>k__BackingField", "cardInfoForGame" })
                    {
                        var f = t.GetField(n, F);
                        if (f != null && f.FieldType.Name == "CardInfo") { _cardInfoField = f; break; }
                    }
                    if (_cardInfoField == null)
                        DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 找不到卡片上的 CardInfo 字段，升级牌在队友面板里会和未升级的一样");
                }

                object ci = _cardInfoField?.GetValue(card);
                if (ci == null) return false;

                object up = ci.GetType().GetField("cardUpgradeInfo", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(ci);
                if (up == null) return false;

                object flag = up.GetType().GetField("isUpgraded", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(up);
                return flag is bool b && b;
            }
            catch { return false; }
        }

        private static string Sig(PlayerStateAction a)
        {
            if (a == null) return "";
            // 签名里必须包含**所有会独立变化、又要显示在面板上的字段**：
            // 只变了其中一项就得算"变了"，否则"我进战斗了 / 我倒在 X 格"这类只动单项的变化
            // 会被当成"没变"永远发不出去 —— 那是面板假死的另一半原因。
            // 这个字符串只在**真要发的那一刻**才拼（一次变化一次），不在每帧路径上。
            // **手牌/抽牌堆/弃牌堆/能量必须进签名**（用户 m01029）：
            // 它们不进签名时，牌一变但血量/金币/节点没变，签名就没变，`Push()` 直接 return，
            // 于是一个字节都不发 —— 队友面板上这三个数就永远停在第一次那份快照上。
            // FastChanged() 早就把这几个数算进"变了"，脏标记也标了，只是走到这里被签名挡回去了。
            return a.Hp + "/" + a.MaxHp + "|" + a.Gold + "|" + a.Floor + "|" + a.NodeIndex +
                   "|" + a.DeckNames + "|" + a.BattleId + "|" + a.Down + "|" + a.Where +
                   "|" + a.HandCount + "|" + a.DrawCount + "|" + a.DiscardCount +
                   "|" + a.Energy + "|" + a.EnergyMax;
        }

        // 三档周期（0.15s / 1.0s / 2s 心跳）全部删掉了，换成一件事 —— **自身状态字段变了才发**。
        // 没变就说明对端手里的还是对的，不需要再吭一声，所以也**不需要心跳**。
        //
        // 唯一的"本地检查节奏"是下面这个很便宜的比价：每帧（实际每 3 帧，DiceCoopPlugin 用
        // HeavyFrame 轮转）只读血量两个数 + 战斗/节点/倒下/界面四个判定，一共几次反射读；
        // **贵的 Capture()（遍历整副牌、调 GetAllPlayerCards）只在真的有可能发的时候才跑。**
        private static double _nextProof;   // 仅日志节流：5 秒一行自证日志，与同步节奏无关

        /// <summary>
        /// 便宜的变化检测：只看几个"一定会反映在面板上"的数。
        /// true = 有变化，调用方置脏，然后才去跑贵的 Capture()。
        /// 刻意**不拼字符串**（拼了就是每帧一次分配），用一串整数逐个比。
        /// </summary>
        private static bool FastChanged()
        {
            int hp = Num(_player, _getHp);
            int maxHp = Num(_player, _getMaxHp);
            int battle = EnemySync.AnyEnemy ? 1 : 0;
            int node = SafeNodeIndex();
            int down = DeathSync.SelfDown ? 1 : 0;
            int where = WhereAmI();

            int prevBattle = _fBattle;
            int prevNode = _fNode;

            int gold = Num(_money, _getMoney);
            int draw = CountList(_fCardLibrary); if (draw < 0) draw = PileCount(_fDrawPile);
            int disc = CountList(_fCardGrave); if (disc < 0) disc = PileCount(_fDiscardPile);
            int energy = -1;
            try { energy = TeammateResource.LocalEnergy(); } catch { energy = -1; }
            int handN = 0;
            try
            {
                var cmFast = _cards?.Invoke();
                var handList = _fHandField == null || cmFast == null ? null : _fHandField.GetValue(cmFast) as IList;
                handN = handList == null ? 0 : handList.Count;
            }
            catch { handN = 0; }

            bool changed = hp != _fHp || maxHp != _fMax || battle != _fBattle
                        || node != _fNode || down != _fDown || where != _fWhere
                        || gold != _fGold || draw != _fDraw || disc != _fDisc
                        || handN != _fHandN || energy != _fEnergy;

            _fHp = hp; _fMax = maxHp; _fBattle = battle;
            _fNode = node; _fDown = down; _fWhere = where;
            _fGold = gold; _fDraw = draw; _fDisc = disc; _fHandN = handN; _fEnergy = energy;

            if (!changed) return false;

            // 顺手把"进度大概也变了"通知出去（这两件事都不该用周期去盖）：
            //   · 换了节点 = 我刚把上一格走完；
            //   · 怪清完 = 这一格刚结束，而战役规则值也会在 `RuleManager.BattleEnd` 里被清回去。
            if (node != prevNode) NodeDoneSync.NoteLocalProgress();
            if (prevBattle == 1 && battle == 0)
            {
                NodeDoneSync.NoteLocalProgress();
                RuleSync.NotePossibleChange();
            }
            return true;
        }

        internal static void Tick()
        {
            if (!Ready) return;

            // 自证日志（用户 m09905 要求）：不管有没有队友都每 5 秒报一次我这边的判定，
            // 真机上只要看这一行就知道"是我算错了"还是"包没发出去/没收到"。
            // ★ 这里的 5 秒**只是日志节流**，与同步节奏无关（同步是变化才发，没有节奏）。
            double stamp = CoopClock.Seconds;
            if (stamp >= _nextProof)
            {
                _nextProof = stamp + 5.0;
                int node = SafeNodeIndex();
                DiceCoopPlugin.Log?.LogInfo("[Coop][面板] 我=Where" + WhereAmI() +
                                            " 节点" + node +
                                            " 有怪=" + (EnemySync.AnyEnemy ? 1 : 0));
            }

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.Session == null || rt.Session.PlayerCount < 2) { Remote = null; return; }

            // 有人刚进来（或有人走了）→ 全部状态重新对齐一次。这是**事件**，不是周期：
            // 签名比对会认为"数据没变不用发"，但新来的队友手里什么都没有，
            // 他那边要等我们下一次真的掉血才看得到面板，那体验就很怪。
            int peers = rt.RosterCount;
            if (peers != _lastPeers)
            {
                _lastPeers = peers;
                StatePusher.ForceAll();
                _lastSent = "";
                DiceCoopPlugin.Log?.LogInfo("[Coop][面板] 名单变了（" + peers + " 人），把全部状态重新对齐一遍");
            }

            // 掉线的人留在 ByPeer 里的旧状态必须清掉 —— 否则回合闸门会一直等一个已经不在的人，
            // 表现就是"我点了结束回合，怪永远不动"。
            PruneGone(rt);

            // 便宜检测（每帧只读几个数）：变了才置脏，才去跑贵的 Capture()。
            if (FastChanged()) StatePusher.MarkDirty(Key);

            if (!StatePusher.Consume(Key, out uint forceGen)) return;

            var act = Capture();
            string sig = Sig(act);
            // 强制代数变了（ForceAll/ForceKey）就必须重发，即使签名没变。
            if (forceGen == _lastPushedGen && sig == _lastSent) return;

            _lastPushedGen = forceGen;
            _lastSent = sig;
            Sync.Send(act);
            Sent++;
        }

        internal static ExecuteOutcome ApplyRemote(PlayerStateAction act)
        {
            if (act == null) return ExecuteOutcome.Discarded;
            Remote = act;
            ByPeer[act.Peer] = act;
            _version++;
            _seenAt[act.Peer] = CoopClock.Seconds;
            LastHeard = CoopClock.Seconds;
            Applied++;
            try { Changed?.Invoke(act.Peer); } catch { }
            // 「倒下」变了 → 闸门的座位缓存当场作废（这一席可能立刻不再需要等）
            try { TurnGate.InvalidateSeatCache(); } catch { }
            return ExecuteOutcome.Applied;
        }

        /// <summary>
        /// 可靠通道（`PeerPresence`）说某人倒下 / 站起来了 → 立刻并进 `ByPeer`（用户 m00001）。
        ///
        /// `PlayerStateSync` 本身那条状态包是"脏了才推"的普通广播，客机卡在半个战斗场景里时
        /// 可能根本推不出去；而 `TurnGate.SeatsToWaitFor` 读的正是 `ByPeer` 里的 `Down`。
        /// 所以把可靠报文里的 `Down` 合进同一份镜像 —— 闸门依旧只读一处，判定逻辑一个字都不用改。
        ///
        /// 幂等：同一条报文重发、或者主机转手过来，重复调用没有副作用。
        /// </summary>
        internal static void OnReliablePresence(Diceomancer.Coop.PeerPresence msg)
        {
            if (msg == null) return;
            try
            {
                PlayerStateAction a;
                if (!ByPeer.TryGetValue(msg.Peer, out a) || a == null)
                {
                    // 他这个人的常规状态包一次都没收到过：只有"确实倒下了"才补一条最小记录。
                    // 补出来也够用 —— 闸门在 `Down` 这一条上先于其它判据判断，之后同样不再等他。
                    if (!msg.Down) return;
                    a = new PlayerStateAction { Peer = msg.Peer, NodeIndex = msg.NodeIndex };
                    ByPeer[msg.Peer] = a;
                }

                int want = msg.Down ? 1 : 0;
                if (a.Down == want) return;

                a.Down = want;
                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] P" + msg.Peer
                    + (msg.Down ? " 倒下了（可靠通道）" : " 站起来了（可靠通道）"));
                try { Changed?.Invoke(msg.Peer); } catch { }
                TurnGate.InvalidateSeatCache();
            }
            catch { }
        }

        /// <summary>
        /// 远端玩家状态更新后回调（参数=座位号）。
        ///
        /// 存在的理由是**别再用轮询**：篝火复活卡要知道"队友倒下了没有"，
        /// 每 0.5 秒扫一遍是白烧 CPU（用户 m02072 原话：「为啥要这么检测呢」）。
        /// 状态包本来就只在有变化时才有意义，从收到的那一刻通知界面即可。
        /// </summary>
        internal static event Action<int> Changed;

        /// <summary>每个人最近一次报上来的可见状态（按座位号）。</summary>
        internal static readonly Dictionary<int, PlayerStateAction> ByPeer =
            new Dictionary<int, PlayerStateAction>();

        /// <summary>把已经不在名单里的人从 ByPeer 里清掉（掉线 / 换座位）。</summary>
        private static void PruneGone(Diceomancer.Coop.CoopRuntime rt)
        {
            try
            {
                if (rt?.Roster == null || rt.Roster.Count == 0) return;
                List<int> gone = null;
                foreach (var kv in ByPeer)
                {
                    if (kv.Key == DiceCoopPlugin.LocalPeerIndex) continue;
                    if (rt.Roster.Contains(kv.Key)) continue;
                    if (gone == null) gone = new List<int>();
                    gone.Add(kv.Key);
                }
                if (gone == null) return;
                foreach (var peer in gone)
                {
                    ByPeer.Remove(peer);
                    DiceCoopPlugin.Log?.LogInfo("[Coop][队友] P" + peer + " 不在名单里了，清掉他的旧状态");
                }
            }
            catch { }
        }

        /// <summary>
        /// 拿某人的状态。**他没被确认掉线就返回最后一次收到的那份**。
        ///
        /// 掉线判据只有一个：`PeerHealth.Gone`（握手 / 传输层的**事件**置位，见 WORKORDER §1.2）。
        /// 原来这里是"超过 8 秒没心跳就当他不在"，那条阈值已经删掉 —— 状态包改成"变化才发"
        /// 之后，站着不动的队友永远不会有新包，用时间窗判必然误报（面板假死、回合闸门抛下队友）。
        /// </summary>
        /// <summary>
        /// 把"已经确认的那个数"写进已知状态。
        /// 为什么需要：面板画的是同步来的旧状态，改完之后如果只靠对面重新推，中间会有
        /// 一帧按旧值重画 —— 真机上就是"数字闪一下又变回原来的"。
        /// </summary>
        internal static void NoteValue(int peer, int kind, int value)
        {
            try
            {
                var st = StateOf(peer);
                if (st == null || value < 0) return;

                switch (kind)
                {
                    case TeammateResourceRequestMsg.KindHp: st.Hp = value; break;
                    case TeammateResourceRequestMsg.KindMaxHp: st.MaxHp = value; break;
                    case TeammateResourceRequestMsg.KindGold: st.Gold = value; break;
                    case TeammateResourceRequestMsg.KindDraw: st.DrawCount = value; break;
                    case TeammateResourceRequestMsg.KindDiscard: st.DiscardCount = value; break;
                }
            }
            catch { }
        }

        // 收到新状态的次数（面板拿它判断要不要重画，不按时间轮询）
        private static int _version;
        internal static int Version => _version;

        internal static PlayerStateAction StateOf(int peer)
        {
            PlayerStateAction a;
            if (!ByPeer.TryGetValue(peer, out a) || a == null) return null;
            if (PeerHealth.Gone(new PeerId(peer))) return null;
            return a;
        }

        /// <summary>
        /// **这个座位的心跳"到过没有"**（不管现在是不是过期）。
        ///
        /// 为什么需要它（`docs\HANDSHAKE-FIX.md` 风险 1）：`StateOf` 把
        /// "从没收到过"和"收到过但断了"都返回 null，可这两件事在**开局握手**阶段含义完全不同：
        ///   · 进房第一帧、对端切场景、`PlayerStateSync.Ready == false`（场景里还没有
        ///     `CharacterPlayer`）时——**心跳根本还没开始发**。此时把它当成"人走了"，
        ///     `HomeGate.AllCareersConfirmed` / `RunSync.AllSeedAcked` 会瞬间判"全员齐了"，
        ///     于是「出发」提前放行、种子握手直接跳过（抢跑比卡死更糟）。
        ///   · 只有"确实收到过、之后 8 秒没消息"才是真的断了。
        /// 所以握手阶段的判据要用 <see cref="Waiter.PeerGoneConservative"/>：没收到过就按
        /// "还在"处理，等够宽限期再说。
        /// </summary>
        internal static bool HasEverHeard(int peer) => _seenAt.ContainsKey(peer);

        /// <summary>每个人最后一次收到状态包的时刻（`CoopClock.Seconds`，只给诊断/日志用）。</summary>
        private static readonly Dictionary<int, double> _seenAt = new Dictionary<int, double>();

        /// <summary>这个人现在是不是在战斗里（没见过他的状态就算"不在"）。</summary>
        internal static bool PeerInBattle(int peer)
        {
            var a = StateOf(peer);
            return a != null && a.InBattle == 1;
        }

        internal static void Reset()
        {
            _lastSent = "";
            _nextProof = 0.0;
            _fHp = _fMax = _fNode = int.MinValue;
            _fBattle = _fDown = _fWhere = -1;
            _lastPeers = -1;
            Remote = null;
            ByPeer.Clear();
            _seenAt.Clear();
            StatePusher.MarkDirty(Key);   // 新一局要重新对齐一次
        }
    }
}
