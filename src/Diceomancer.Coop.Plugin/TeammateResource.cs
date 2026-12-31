using System;
using System.Collections.Generic;
using System.Reflection;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 改队友的资源（§4.4）。
    ///
    /// ── 规矩（用户定死的）──────────────────────────────────────────
    ///   · **请求式**：我这边只发"把 P{Seat} 的{某样}改成 {Value}"，动手的是**他自己**。
    ///     为什么必须他自己动手：血条 / 金币 / 抽牌堆 / 弃牌堆 在他那台机器上是权威的一份，
    ///     我这边只有 `PlayerStateSync` 推过来的数字，没有他那个对象可以改。
    ///   · **不需要对方同意**：这不是交易，是队友之间的操作。但**每一步都留日志**，
    ///     写清"谁（Ask）改了谁（Seat）的哪一样、从多少到多少"，出事能查。
    ///   · **一律设值（绝对值）**，不用增量：骰子/卡牌本来就是"把这个数改成 X"，
    ///     设值是幂等的 —— 重发一条不会把 +3 变成 +6。
    ///
    /// ── 传输是星形 ────────────────────────────────────────────────
    /// 客机的 `SendTo` 一律打到房主（`LiteNetTransport.SendTo` 的 client 分支只看 FirstPeer），
    /// 所以客机↔客机要靠房主转一手：报文带 `Ask`/`Seat` 两个座位号。
    /// **房主只转手、绝不代执行** —— 替别人改自己的资源是作弊级错乱。
    ///
    /// ── 四样资源怎么落手（反射，都核对过签名）──────────────────────
    ///   血量    `Combat.CharacterPlayer.Instance.GetHealthPoint()` / `SetHealthPoint(int)`
    ///           （`DeathSync.cs:194` 用的就是 `SetHealthPoint` 单 int 参数；
    ///            上限取 `GetMaxHealthPoint()`，设完自己夹到 [0, 上限]）
    ///   金币    `World.MoneyManager.Instance.GetMoney()`，加减用 `AddMoney(int)` / `LoseMoney(int)`
    ///   抽牌堆  `Combat.CardManager.Instance.drawPile.rNumber` → `RNumber.SetNumberRegular(int, bool)`
    ///   弃牌堆  同上，`discardPile`
    ///   堆张数以 `DrawPile/DiscardPile.rNumber` 为准 —— 和 `PlayerStateSync.PileCount` 同一个取法，
    ///   不能拿 List.Count 冒充（战斗里抽完就空，而那不代表"堆里有 0 张"）。
    /// </summary>
    internal static class TeammateResource
    {
        /// <summary>同一个座位、同一样资源两次请求的最小间隔。**只防连点，不是超时。**</summary>
        private const double AskGap = 1.0;

        private static CoopRuntime _bound;
        private static readonly System.Collections.Generic.Dictionary<int, double> _askedAt =
            new System.Collections.Generic.Dictionary<int, double>();

        /// <summary>
        /// 最近一次**亲眼看到**的数值：key = seat*8 + kind。
        /// 只给面板显示用（弃牌堆张数没有同步字段，只能靠回报补上）。
        /// 不知道就是没这个 key —— 面板写「—」，不拿 0 冒充。
        /// </summary>
        private static readonly System.Collections.Generic.Dictionary<int, int> _known =
            new System.Collections.Generic.Dictionary<int, int>();

        internal static int LastKnown(int seat, int kind)
        {
            int v;
            return _known.TryGetValue(seat * 8 + kind, out v) ? v : -1;
        }

        private static void Remember(int seat, int kind, int value)
        {
            if (seat < 0 || value < 0) return;
            _known[seat * 8 + kind] = value;
        }

        // ── 反射句柄（第一次用到才解析）────────────────────────────────
        private static bool _resolved;
        private static bool _failed;

        private static Func<object> _player;
        private static MethodInfo _getHp;
        private static MethodInfo _getMaxHp;
        private static MethodInfo _setMaxHp;   // CharacterPlayer.SetMaxHealthPoint(int)
        private static MethodInfo _setHp;

        private static Func<object> _money;
        private static MethodInfo _getMoney;
        private static MethodInfo _addMoney;
        private static MethodInfo _loseMoney;

        // 能量 = 法力骰子的数量（ManaManager.manaList）。原生加：GenerateManaS(colorE, amount)；
        // 原生减：RemoveMana(Mana)。没有"把能量设成 N"的接口，所以只能按差值加减。
        private static Type _manaMgrType;
        private static FieldInfo _manaInstance;
        private static PropertyInfo _manaInstanceProp;
        private static FieldInfo _manaList;
        private static MethodInfo _genManaS;
        private static FieldInfo _fMaxManaCount;
        private static MethodInfo _mSetMaxManaCount;
        private static MethodInfo _mPreferredColor;

        /// <summary>能量池颜色只打一次（不轮询，也不刷屏）。</summary>
        private static bool _poolLogged;
        private static Type _colorEType;
        private static MethodInfo _getMaxManaCount;
        private static MethodInfo _removeMana;
        private static MethodInfo _prefColor;   // 注意：它有 1 个参数（吃一个 ColorE 列表），基本用不上
        private static FieldInfo _fManaPrefab;  // ManaManager.manaPrefab，没骰子时从它身上抄默认颜色
        private static Type _subAddManaS;     // Command.SubCommandAddManaS（原生加能量命令）
        private static FieldInfo _manaColorE;   // Mana.manaColor（真名，不是 colorE）
        private static MethodInfo _genOneMana;  // ManaManager.GenerateMana(ColorE)，最后一招

        private static Func<object> _cards;
        private static FieldInfo _fDrawPile;
        private static FieldInfo _fDiscardPile;
        private static FieldInfo _fPileRNumber;
        private static MethodInfo _setNumberRegular;   // RNumber.SetNumberRegular(int, bool)

        // ── 对外：发一条请求 ──────────────────────────────────────────

        /// <summary>
        /// 请 P{seat} 把{kind}改成 {value}（`add = true` 时是"在现有值上加 {value}"）。
        /// 返回 true = 请求已经交给网络了（**不代表他已经改完**，改完会有回报日志）。
        ///
        /// 这里是 §4.4 的入口：骰子/卡牌效果点名到某个队友的资源时叫它；
        /// 队友面板详情页上那 8 个 −/＋ 按钮也叫它（`add = true`，一次 1 点）。
        /// </summary>
        internal static bool Ask(int seat, int kind, int value, string reason, bool add = false)
        {
            try
            {
                // 注意：0 是**房主的座位号**，是合法目标（客机改主机就走这条）。只有负数才是"没有目标"。
                if (seat < 0) return false;
                if (seat == DiceCoopPlugin.LocalPeerIndex) return false;  // 改自己不必绕一圈

                var rt = DiceCoopPlugin.Runtime;
                if (rt?.Session == null) return false;
                if (PeerHealth.Gone(new PeerId(seat))) return false;

                // 只防连点：同一座位同一资源，AskGap 内不发第二条。
                // （不同资源各自算，所以"同时改他的钱和抽牌堆"不会被这条挡住。）
                int key = seat * 8 + kind;
                double now = CoopClock.Seconds;
                double last;
                if (_askedAt.TryGetValue(key, out last) && now - last < AskGap) return false;
                _askedAt[key] = now;

                var msg = new TeammateResourceRequestMsg
                {
                    Ask = DiceCoopPlugin.LocalPeerIndex,
                    Seat = seat,
                    Kind = kind,
                    Value = value,
                    Mode = add ? TeammateResourceRequestMsg.ModeAdd : TeammateResourceRequestMsg.ModeSet,
                    Reason = reason ?? ""
                };

                // `SendGuaranteed` 返回的是**这一个可靠包的序号**（uint，0 = 没发出去），
                // 不是"他收到了没有" —— 送达与否走回调。
                uint seq = rt.Session.SendGuaranteed(NetMsg.TeammateResourceRequest, msg, new PeerId(seat), ok =>
                {
                    if (!ok)
                    {
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][资源] 请 P" + seat + " 改" + TeammateResourceRequestMsg.KindName(kind) +
                            " 这条没送达（他掉线了，或者对端还是没有这条报文的旧版本）");
                    }
                });

                if (seq == 0)
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][资源] 请 P" + seat + " 改" + TeammateResourceRequestMsg.KindName(kind) +
                        " 没能发出去（那条可靠通道没开）");
                    return false;
                }

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][资源] 请 P" + seat + " 把" + TeammateResourceRequestMsg.KindName(kind) +
                    (add ? (value >= 0 ? "加 " : "减 ") + (value >= 0 ? value : -value)
                         : "改成 " + value) +
                    "（可靠包 #" + seq + "，原因：" +
                    (string.IsNullOrEmpty(reason) ? "?" : reason) + "）");

                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 发请求出错：" + ex.Message);
                return false;
            }
        }

        // ── 绑定 ──────────────────────────────────────────────────────

        /// <summary>
        /// 按运行时绑一次。**被请求的那一端也必须绑**（他要动手执行），
        /// 所以调用点放在每帧都会跑的 `TeammatePanel.Tick`，不是只在"我要改别人"时。
        /// </summary>
        internal static void Bind(CoopRuntime rt)
        {
            if (ReferenceEquals(_bound, rt)) return;
            _bound = rt;
            _askedAt.Clear();
            if (rt?.Session == null) return;

            rt.Session.Register<TeammateResourceRequestMsg>(NetMsg.TeammateResourceRequest, OnRequest);
            rt.Session.Register<TeammateResourceResultMsg>(NetMsg.TeammateResourceResult, OnResult);
        }

        // ── 收到：请我改 / 给我回报 ───────────────────────────────────

        private static void OnRequest(PeerId from, TeammateResourceRequestMsg msg)
        {
            try
            {
                if (msg == null) return;

                DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 收到请求：P" + msg.Ask + " 要改 P" +
                                            msg.Seat + " 的" +
                                            TeammateResourceRequestMsg.KindName(msg.Kind) +
                                            "（From=" + from.Value + "）");

                // 0 = 房主本人，也是合法提问人（同 TeammateDetail 的坑）。
                int asker = msg.Ask >= 0 ? msg.Ask : from.Value;

                // 不是请我改 → 只可能是"客机请另一个客机"（星形传输，先落到房主手里）。
                // 房主转给该动手的那一端；**绝不代执行**。
                if (msg.Seat != DiceCoopPlugin.LocalPeerIndex)
                {
                    var rt = DiceCoopPlugin.Runtime;
                    if (rt?.Session == null || !rt.IsHost)
                    {
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][资源] 收到要改 P" + msg.Seat + " 的请求，但我不是他也不是房主 → 丢掉");
                        return;
                    }

                    // 转发时把"真正的提问人"钉进报文：旧端可能发 Ask=-1，
                    // 不改写的话对面会把回包当成"房主自己的回报"丢掉。
                    msg.Ask = asker;

                    rt.Session.SendGuaranteed(NetMsg.TeammateResourceRequest, msg, new PeerId(msg.Seat), ok =>
                    {
                        if (!ok)
                        {
                            DiceCoopPlugin.Log?.LogWarning(
                                "[Coop][资源] 把 P" + asker + " 的请求转给 P" + msg.Seat + " 没送达（他掉线了）");
                        }
                    });

                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][资源] P" + asker + " 要改 P" + msg.Seat + " 的" +
                        TeammateResourceRequestMsg.KindName(msg.Kind) + " → 房主转给他");
                    return;
                }

                // 增量模式：**由他自己**按本机的当前值算目标值（我这边看到的数可能是旧的）。
                int want = msg.Value;
                if (msg.Mode == TeammateResourceRequestMsg.ModeAdd)
                {
                    int cur = Current(msg.Kind);
                    if (cur < 0)
                    {
                        // 自己都读不到自己那个数 → 老实说"没改"，绝不瞎猜一个值写进去。
                        var bad = new TeammateResourceResultMsg
                        {
                            Ask = asker,
                            Seat = DiceCoopPlugin.LocalPeerIndex,
                            Kind = msg.Kind,
                            Before = -1,
                            After = -1,
                            Ok = false
                        };
                        var rtBad = DiceCoopPlugin.Runtime;
                        if (rtBad?.Session != null)
                            rtBad.Session.SendGuaranteed(NetMsg.TeammateResourceResult, bad, new PeerId(asker), null);

                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][资源] P" + asker + " 要我加" + TeammateResourceRequestMsg.KindName(msg.Kind) +
                            "，可我自己读不到这个数 → 没改");
                        return;
                    }
                    want = cur + msg.Value;
                }

                int before, after;
                bool ok = Apply(msg.Kind, want, out before, out after);
                if (ok) PlayerStateSync.NoteValue(DiceCoopPlugin.LocalPeerIndex, msg.Kind, after);
                if (ok) Remember(DiceCoopPlugin.LocalPeerIndex, msg.Kind, after);

                // 改完必须把"我这几个数"重新推一遍，否则对面面板一直停在旧数字上
                // （用户看到的"金币已经改了，但队友 UI 里还是 5"就是少这一步）。
                try { StatePusher.MarkDirty(StatePusher.KeyPlayerState); } catch { }

                var reply = new TeammateResourceResultMsg
                {
                    Ask = asker,
                    Seat = DiceCoopPlugin.LocalPeerIndex,
                    Kind = msg.Kind,
                    Before = before,
                    After = after,
                    Ok = ok
                };

                // 这一行是"出事能查"的正本：谁、改了谁的、哪一样、从多少到多少、谁让改的。
                // ★ 必须写在发回包之前：以前这一步排在 `if (Session == null) return;` 后面，
                //   真出问题时"改了却没回报"这件事一行日志都不留。
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][资源] P" + asker + " 让我改我的" + TeammateResourceRequestMsg.KindName(msg.Kind) +
                    "： " + before + " → " + after + (ok ? "" : "（没改成）") +
                    "（原因：" + (string.IsNullOrEmpty(msg.Reason) ? "?" : msg.Reason) + "）");

                var rtSelf = DiceCoopPlugin.Runtime;
                if (rtSelf?.Session == null)
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][资源] 我这边没有会话：改是改了，但回报发不回去（对方面板会停在旧数字）");
                    return;
                }

                rtSelf.Session.SendGuaranteed(NetMsg.TeammateResourceResult, reply, new PeerId(asker), null);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 处理请求出错：" + ex.Message);
            }
        }

        private static void OnResult(PeerId from, TeammateResourceResultMsg msg)
        {
            try
            {
                if (msg == null) return;

                // 这条回报不是给我的 → 客机回的包同样只落到房主手里，房主转给请托的那个人。
                if (msg.Ask >= 0 && msg.Ask != DiceCoopPlugin.LocalPeerIndex)
                {
                    var rt = DiceCoopPlugin.Runtime;
                    if (rt?.Session == null || !rt.IsHost) return;

                    rt.Session.SendGuaranteed(NetMsg.TeammateResourceResult, msg, new PeerId(msg.Ask), null);

                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][资源] P" + msg.Seat + " 的" + TeammateResourceRequestMsg.KindName(msg.Kind) +
                        " 回报 → 房主转给 P" + msg.Ask);
                    return;
                }

                if (msg.Ok && msg.After >= 0) Remember(msg.Seat, msg.Kind, msg.After);

            TeammateNumber.ClearPending(msg.Seat, msg.Kind);

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][资源] 回报：P" + msg.Seat + " 的" + TeammateResourceRequestMsg.KindName(msg.Kind) +
                    " " + msg.Before + " → " + msg.After + (msg.Ok ? "（改成了）" : "（他说没改成）"));
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 处理回报出错：" + ex.Message);
            }
        }

        // ── 读：本机现在是多少（读不到 = -1）──────────────────────────

        private static int Current(int kind)
        {
            if (!Resolve()) return -1;

            if (kind == TeammateResourceRequestMsg.KindEnergy) return LocalEnergy();
            try
            {
                switch (kind)
                {
                    case TeammateResourceRequestMsg.KindHp:
                        {
                            object p = _player?.Invoke();
                            return p == null || _getHp == null ? -1 : Convert.ToInt32(_getHp.Invoke(p, null));
                        }

                    case TeammateResourceRequestMsg.KindGold:
                        {
                            object m = _money?.Invoke();
                            return m == null || _getMoney == null ? -1 : Convert.ToInt32(_getMoney.Invoke(m, null));
                        }

                    case TeammateResourceRequestMsg.KindMaxHp:
                        {
                            object p = _player?.Invoke();
                            return p == null || _getMaxHp == null ? -1 : Convert.ToInt32(_getMaxHp.Invoke(p, null));
                        }

                    case TeammateResourceRequestMsg.KindDraw:
                    case TeammateResourceRequestMsg.KindDiscard:
                        return PileNumber(kind == TeammateResourceRequestMsg.KindDraw ? _fDrawPile : _fDiscardPile);

                    default:
                        return -1;
                }
            }
            catch { return -1; }
        }

        // ── 动手：在本机把某个数改成 value ────────────────────────────

        /// <summary>
        /// 真正落地。返回 false = 这项读不到/改不动（`before`/`after` 都给 -1，绝不拿 0 冒充）。
        /// </summary>
        /// <summary>
        /// 真的把牌在三个 List 之间挪一下：手牌 ↔ 抽牌堆（或弃牌堆）。
        /// 数字是游戏自己跟着变的，所以这是"改数字"和"改内容"的区别所在。
        /// 搬不动就只打一行日志（不静默），由调用方退回"只写数字"。
        /// </summary>
        private static void MoveCards(object cardManager, int kind, int delta)
        {
            try
            {
                ResolveCardMove(cardManager);
                if (_changePlace == null || _placeType == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 找不到搬牌入口 ChangeCardPlace → 这次只改了数字，牌堆内容没动");
                    return;
                }

                int pilePlace = kind == TeammateResourceRequestMsg.KindDraw ? 0 : 2;   // 0=抽牌堆 2=弃牌堆
                const int handPlace = 1;

                var pileList = (kind == TeammateResourceRequestMsg.KindDraw ? _cardLibrary : _cardGrave)?.GetValue(cardManager) as System.Collections.IList;
                var handList = _cardHand?.GetValue(cardManager) as System.Collections.IList;
                if (pileList == null || handList == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 拿不到手牌/牌堆列表 → 只改了数字，牌堆内容没动");
                    return;
                }

                int moved = 0;
                if (delta > 0)
                {
                    // 手牌 → 抽牌堆（弃牌堆）
                    for (int i = 0; i < delta && handList.Count > 0; i++)
                    {
                        object card = handList[handList.Count - 1];
                        if (card == null) break;
                        _changePlace.Invoke(cardManager, new object[] { card, Enum.ToObject(_placeType, pilePlace), 0 });
                        moved++;
                    }
                }
                else
                {
                    for (int i = 0; i < -delta && pileList.Count > 0; i++)
                    {
                        object card = pileList[pileList.Count - 1];
                        if (card == null) break;
                        _changePlace.Invoke(cardManager, new object[] { card, Enum.ToObject(_placeType, handPlace), handList.Count });
                        moved++;
                    }
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][资源] " +
                    (kind == TeammateResourceRequestMsg.KindDraw ? "抽牌堆" : "弃牌堆") +
                    " 真搬牌：" + (delta > 0 ? "手牌→牌堆 " : "牌堆→手牌 ") + moved + "/" + (delta > 0 ? delta : -delta) + " 张");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 搬牌出错（这次只改了数字）：" + e.Message);
            }
        }

        private static MethodInfo _changePlace;
        private static Type _placeType;
        private static FieldInfo _cardLibrary, _cardHand, _cardGrave;

        private static void ResolveCardMove(object cardManager)
        {
            if (_changePlace != null || cardManager == null) return;

            var t = cardManager.GetType();
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (m.Name != "ChangeCardPlace") continue;
                var ps = m.GetParameters();
                if (ps.Length != 3) continue;
                _changePlace = m;
                _placeType = ps[1].ParameterType;
                break;
            }

            if (_cardLibrary == null) _cardLibrary = t.GetField("cardLibrary", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_cardHand == null) _cardHand = t.GetField("cardHand", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_cardGrave == null) _cardGrave = t.GetField("cardGrave", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }

        private const BindingFlags ManaFlags = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static;

        /// <summary>当前本机有几颗能量。读不到返回 -1（绝不拿 0 冒充）。</summary>
        /// <summary>
        /// 抽牌堆/弃牌堆的**张数**——按游戏自己显示的那个数字读。
        ///
        /// 为什么不用 `CardManager.GetCardLibrary()`：那是整副牌（面板上"牌库 N 张"），
        /// 不随抽牌变化，所以我们面板上的"抽牌堆"一直停在整副牌的数上（用户报的"默认就是错的"）。
        /// 原生 `Card.DrawPile::RefreshRNumber` 把 `rNumber` 设成它认为的张数，
        /// 而 `rNumber` 也正是至尊骰能改的那个数字，两边口径一致。
        /// 读不到返回 -1（"不知道"），绝不用 0 冒充"没有牌"。
        /// </summary>
        internal static int LocalPile(int kind)
        {
            try
            {
                string typeName = kind == TeammateResourceRequestMsg.KindDiscard ? "Card.DiscardPile" : "Card.DrawPile";
                var asm = StaticReferences.GameAssembly();
                var type = asm == null ? null : asm.GetType(typeName);
                if (type == null) return -1;

                var all = UnityEngine.Resources.FindObjectsOfTypeAll(type);
                if (all == null || all.Length == 0) return -1;

                foreach (var c in all)
                {
                    var comp = c as UnityEngine.Component;
                    if (comp == null || !comp.gameObject.activeInHierarchy) continue;
                    int n = NumberOf(comp);
                    if (n >= 0) return n;
                }
                return -1;
            }
            catch { return -1; }
        }

        /// <summary>组件上 `rNumber` 的当前数字；拿不到返回 -1。</summary>
        private static int NumberOf(UnityEngine.Component comp)
        {
            try
            {
                var f = comp.GetType().GetField("rNumber", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var rn = f == null ? null : f.GetValue(comp);
                if (rn == null) return -1;
                var m = rn.GetType().GetMethod("GetStableIntNumber", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m == null) return -1;
                return Convert.ToInt32(m.Invoke(rn, null));
            }
            catch { return -1; }
        }

        private static bool _energyProbeDone;

        /// <summary>一次性探针：把 ManaManager 上所有小整数打出来，用来确认「能量」到底是哪个字段。</summary>
        private static void ProbeEnergy(object mgr)
        {
            if (_energyProbeDone || mgr == null) return;
            _energyProbeDone = true;
            try
            {
                var ty = mgr.GetType();
                var sb = new System.Text.StringBuilder();
                sb.Append("[").Append(ty.FullName).Append("] ");
                foreach (var f in ty.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                {
                    object v = null;
                    try { v = f.GetValue(mgr); } catch { continue; }
                    if (v is int || v is float || v is bool) sb.Append(f.Name).Append('=').Append(v).Append("  ");
                }
                try
                {
                    var lst = mgr.GetType().GetField("manaList", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (lst != null && lst.GetValue(mgr) is System.Collections.IList l) sb.Append(" manaList.Count=").Append(l.Count);
                }
                catch { }
                DiceCoopPlugin.Log?.LogInfo("[Coop][能量探针] " + sb.ToString());
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][能量探针] 失败：" + e.Message); }
        }

        /// <summary>能量上限（ManaManager.GetMaxCount）。读不到返回 -1。</summary>
        internal static int LocalEnergyMax()
        {
            try
            {
                var mgr = ManaManager();
                if (mgr == null) return -1;
                if (_getMaxManaCount == null)
                {
                    _getMaxManaCount = mgr.GetType().GetMethod("GetMaxCount",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                }
                if (_getMaxManaCount == null) return -1;
                return System.Convert.ToInt32(_getMaxManaCount.Invoke(mgr, null));
            }
            catch { return -1; }
        }

        internal static int LocalEnergy()
        {
            // 每次都重新找当前战场的管理器：主菜单那次取到的是 null / 另一张战场的实例，
            // 缓存下来就会永远显示 0（用户报的"能量默认就是 0"）。
            _manaInstance = null;
            try { ProbeEnergy(ManaManager()); } catch { }
            if (!ResolveMana()) return -1;
            try
            {
                object mgr = ManaManager();
                if (mgr == null) return -1;
                object list = _manaList.GetValue(mgr);
                var col = list as System.Collections.ICollection;
                return col == null ? -1 : col.Count;
            }
            catch { return -1; }
        }

        private static object ManaManager()
        {
            try
            {
                if (_manaInstanceProp != null) return _manaInstanceProp.GetValue(null, null);
                if (_manaInstance != null) return _manaInstance.GetValue(null);
            }
            catch { }
            return null;
        }

        private static bool ResolveMana()
        {
            if (_manaMgrType != null && _manaList != null) return true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return false;

                _manaMgrType = asm.GetType("Combat.ManaManager");
                if (_manaMgrType == null) return false;

                if (_manaInstance == null) _manaInstance = _manaMgrType.GetField("Instance", ManaFlags);
                if (_manaInstanceProp == null) _manaInstanceProp = _manaMgrType.GetProperty("Instance", ManaFlags);
                if (_manaList == null) _manaList = _manaMgrType.GetField("manaList", ManaFlags);

                foreach (var m in _manaMgrType.GetMethods(ManaFlags))
                {
                    if (m.Name == "GenerateManaS" && m.GetParameters().Length == 2) _genManaS = m;
                    else if (m.Name == "RemoveMana" && m.GetParameters().Length == 1) _removeMana = m;
                    else if (m.Name == "GenerateMana" && m.GetParameters().Length == 1) _genOneMana = m;
                }

                if (_manaList == null)
                    DiceCoopPlugin.Log?.LogWarning("[Coop][资源] ManaManager 上找不到 manaList → 能量这一项读不到");
                return _manaList != null;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 找 ManaManager 时出错：" + e.Message);
                return false;
            }
        }

        /// <summary>拿到 `Card.ColorE` 这个枚举类型（加能量时随机取基础色要用）。</summary>
        private static Type ColorEnumType()
        {
            try
            {
                if (_colorEType != null && _colorEType.IsEnum) return _colorEType;

                // manaPrefab 上那颗 Mana 组件的 manaColor 字段类型最准。
                object mgr = ManaManager();
                if (mgr != null && _fManaPrefab == null)
                    _fManaPrefab = _manaMgrType.GetField("manaPrefab", ManaFlags);
                object prefab = mgr != null && _fManaPrefab != null ? _fManaPrefab.GetValue(mgr) : null;
                if (prefab != null)
                {
                    var f = prefab.GetType().GetField("manaColor", ManaFlags);
                    if (f != null && f.FieldType.IsEnum) { _colorEType = f.FieldType; return _colorEType; }
                }

                if (_manaColorE != null && _manaColorE.FieldType.IsEnum)
                {
                    _colorEType = _manaColorE.FieldType;
                    return _colorEType;
                }

                var t = _manaMgrType.Assembly.GetType("Card.ColorE", false);
                if (t != null && t.IsEnum) _colorEType = t;
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 取 ColorE 类型失败：" + e.Message); }
            return _colorEType;
        }

        /// <summary>
        /// 取一个可用的 ColorE：先用 ManaManager.GetPreferredColor，
        /// 拿不到就抄 manaList 里第一颗骰子的 colorE。都没有返回 null（绝不瞎造）。
        /// </summary>
        private static object ManaColor(object mgr)
        {
            // ① 场上有骰子：把**整池**的颜色交给游戏自己的挑色函数。
            //    `ManaManager.GetPreferredColor(List<ColorE>)` 的实现就是
            //      list.Remove(ColorE.Void); return list[0];
            //    （实测 IL：ldc.i4.4 → Remove → get_Item(0)）
            //    —— 直接抄 manaList[0] 会拿到「无色(Void)」那颗，于是加出来的骰子全无色（用户 m02308）。
            try
            {
                var list = _manaList != null ? _manaList.GetValue(mgr) as System.Collections.IList : null;
                if (list != null && list.Count > 0)
                {
                    if (_manaColorE == null)
                    {
                        object probe = list[0];
                        if (probe != null)
                            _manaColorE = probe.GetType().GetField("manaColor", ManaFlags)
                                       ?? probe.GetType().GetField("colorE", ManaFlags);
                    }

                    if (_mPreferredColor == null)
                        _mPreferredColor = _manaMgrType.GetMethod("GetPreferredColor", ManaFlags);
                    if (_colorEType == null && _manaColorE != null)
                        _colorEType = _manaColorE.FieldType;

                    if (_mPreferredColor != null && _colorEType != null && _colorEType.IsEnum)
                    {
                        var typed = (System.Collections.IList)Activator.CreateInstance(
                            typeof(System.Collections.Generic.List<>).MakeGenericType(_colorEType));
                        for (int i = 0; i < list.Count; i++)
                        {
                            object one = list[i];
                            if (one == null) continue;
                            object c = _manaColorE != null ? _manaColorE.GetValue(one) : null;
                            if (c != null) typed.Add(c);
                        }
                        if (typed.Count > 0)
                        {
                            if (!_poolLogged)
                            {
                                _poolLogged = true;
                                var sb = new System.Text.StringBuilder();
                                for (int i = 0; i < typed.Count && i < 24; i++)
                                {
                                    if (i > 0) sb.Append(',');
                                    sb.Append(typed[i] != null ? typed[i].ToString() : "null");
                                }
                                object pickedNow = null;
                                try { pickedNow = _mPreferredColor.Invoke(mgr, new object[] { typed }); }
                                catch (Exception pe) { DiceCoopPlugin.Log?.LogInfo(
                                    "[Coop][资源] 挑色函数抛了：" + pe.GetType().Name + " " + pe.Message); }
                                DiceCoopPlugin.Log?.LogInfo(
                                    "[Coop][资源] 能量池颜色：" + sb + "（" + typed.Count + " 颗）→ 挑中 " +
                                    (pickedNow != null ? pickedNow.ToString() : "null（已退回第一颗）"));
                                if (pickedNow != null) return pickedNow;
                            }
                            else
                            {
                                object picked = _mPreferredColor.Invoke(mgr, new object[] { typed });
                                if (picked != null) return picked;
                            }
                        }
                    }

                    // 挑色函数用不了就退回第一颗（旧行为）。
                    object first = list[0];
                    if (first != null && _manaColorE != null)
                    {
                        object c = _manaColorE.GetValue(first);
                        if (c != null) return c;
                    }
                }
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 从 manaList 取颜色失败：" + e.Message); }

            // ② 一颗骰子都没有：manaPrefab 上那颗骰子的默认颜色。
            try
            {
                if (_fManaPrefab == null)
                    _fManaPrefab = _manaMgrType.GetField("manaPrefab", ManaFlags);
                var prefab = _fManaPrefab != null ? _fManaPrefab.GetValue(mgr) as UnityEngine.Component : null;
                if (prefab != null)
                {
                    var f = prefab.GetType().GetField("manaColor", ManaFlags);
                    if (f != null)
                    {
                        object c = f.GetValue(prefab);
                        if (c != null) return c;
                    }
                }
            }
            catch (Exception e) { DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 从 manaPrefab 取颜色失败：" + e.Message); }

            return null;
        }

        /// <summary>
        /// 把能量改到 value 颗。原生没有"设成 N"，只能按差值加减：
        /// 加 = GenerateManaS(当前偏好色, 差)，减 = 从 manaList 尾部逐个 RemoveMana。
        /// </summary>
        private static bool ApplyEnergy(int value, out int before, out int after)
        {
            before = LocalEnergy();
            after = before;
            if (before < 0 || _manaList == null) return false;

            int de = value - before;
            if (de == 0) return true;

            try
            {
                object mgr = ManaManager();
                if (mgr == null) return false;

                if (de > 0)
                {
                    // 用户 m02011：骰到的数超过能量上限时，原生游戏是连上限一起抬上去的。
                    // 游戏里干这件事的是 Effects.Special.CardEffect.EffectSpEffectSetMaxManaCount：
                    //   ManaManager.SetMaxManaCount(n)（内部 Mathf.Clamp(n, 1, 规则 ManaPoolCapMax)），
                    // 上限不够就直接"凭空生成"是不可能的 —— GenerateMana 见到 manaList.Count >= maxManaCount
                    // 会先爆一颗再补一颗，净数量不变，所以超过上限的那一截必须先把上限抬起来。
                    try
                    {
                        if (_fMaxManaCount == null) _fMaxManaCount = _manaMgrType.GetField("maxManaCount", ManaFlags);
                        if (_mSetMaxManaCount == null) _mSetMaxManaCount = _manaMgrType.GetMethod("SetMaxManaCount", ManaFlags);
                        int curMax = before;
                        if (_fMaxManaCount != null)
                        {
                            object mv = _fMaxManaCount.GetValue(mgr);
                            if (mv is int) curMax = (int)mv;
                        }
                        if (value > curMax && _mSetMaxManaCount != null)
                        {
                            _mSetMaxManaCount.Invoke(mgr, new object[] { value });
                            DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 能量上限 " + curMax + " → " + value + "（SetMaxManaCount）");
                        }
                    }
                    catch (Exception eM)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 抬能量上限失败：" + eM.GetType().Name + " " + eM.Message);
                    }

                    // ★ 原生加能量是「子命令」：ManaManager 里所有'涨能量'的入口最终都是
                    //   new Command.SubCommandAddManaS(color, n, isInsert, addToQueue:true)，
                    //   构造函数里 EnqueueSubCommand 排队，ResolveSubCommand 里 await 那颗骰子
                    //   飞进来的动画、再往 manaList 里加。
                    if (_subAddManaS == null)
                        _subAddManaS = _manaMgrType.Assembly.GetType("Command.SubCommandAddManaS", false);

                    // ★ 2026-10-25（用户 m03631 / m03651）：颜色的规则照抄原生的「随机能量」——
                    //   `Effects.Special.CardEffect.EffectSpEffectAddRandomMana::ApplyEffectForTarget` 的 IL：
                    //     new List<ColorE>{Red,Green,Blue,Purple} → Shuffle(WorldRandomSeedUtil.GetMapNodeUniqueSeed())
                    //     → 取[0] → new SubCommandAddManaS(color, 1, isInsert:false, addToQueue:true)
                    //   所以这里是"每颗各自随机一个基础色、逐颗入队"，动画也跟原生一样一颗一颗飞进来。
                    //   以前整批用一个颜色，池子全 Void 时挑色函数还会抛异常退回 Void ⇒ 永远全无色。
                    var colorEType = ColorEnumType();
                    if (colorEType != null && _subAddManaS != null)
                    {
                        try
                        {
                            var sbColors = new System.Text.StringBuilder();
                            int queued = 0;
                            for (int i = 0; i < de; i++)
                            {
                                // 0=Red 1=Green 2=Blue 3=Purple 4=Void（Card.ColorE 的枚举顺序）
                                // 用户 m03730：原生是「四种颜色 + 无色」共五种随机，无色不能被排除
                                // （上一版我写成 Range(0, 4) 把 Void 丢了，用户 m03743 直接抓到）。
                                object c = Enum.ToObject(colorEType, UnityEngine.Random.Range(0, 5));
                                Activator.CreateInstance(_subAddManaS, new object[] { c, 1, false, true });
                                queued++;
                                if (i < 16) { if (i > 0) sbColors.Append(','); sbColors.Append(c.ToString()); }
                            }
                            if (queued > 0)
                            {
                                after = before + queued;   // 命令是异步结算的，先按'加上了'回报
                                DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 加能量 " + queued + " 颗，逐颗随机色入队：" + sbColors);
                                return true;
                            }
                        }
                        catch (Exception e1)
                        {
                            DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 加能量走命令队列失败，改试整批一个颜色：" + e1.Message);
                        }
                    }

                    // 退路：拿不到 ColorE 枚举、或者逐颗入队失败时，回到"整批一个颜色"。
                    object color = ManaColor(mgr);
                    if (color == null)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 加能量失败：拿不到颜色（GetPreferredColor 与 manaList 都没给出 ColorE）");
                        return false;
                    }
                    if (_subAddManaS != null)
                    {
                        try
                        {
                            string cn = "?";
                            try { cn = color.ToString() + "(" + Convert.ToInt32(color) + ")"; } catch { }
                            DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 加能量用的颜色（退路，整批）：" + cn);
                            Activator.CreateInstance(_subAddManaS, new object[] { color, de, false, true });
                            after = before + de;
                            DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 加能量 " + de + " 颗（SubCommandAddManaS 已入队）");
                            return true;
                        }
                        catch (Exception e1)
                        {
                            DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 加能量走命令队列失败，改试 GenerateManaS：" + e1.Message);
                        }
                    }

                    if (_genManaS == null)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 加能量失败：ManaManager 上找不到 GenerateManaS(ColorE,int)");
                        return false;
                    }
                    _genManaS.Invoke(mgr, new object[] { color, de });
                    after = before + de;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 加能量 " + de + " 颗（退回 GenerateManaS，异步）");
                    return true;
                }
                else
                {
                    if (_removeMana == null) return false;
                    var all = new List<object>();
                    var it = _manaList.GetValue(mgr) as System.Collections.IEnumerable;
                    if (it != null) foreach (var one in it) all.Add(one);

                    int left = -de;
                    for (int k = all.Count - 1; k >= 0 && left > 0; k--, left--)
                        _removeMana.Invoke(mgr, new object[] { all[k] });

                    DiceCoopPlugin.Log?.LogInfo("[Coop][资源] 减能量 " + (-de) + " 颗（原生 RemoveMana）");
                }
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 改能量出错：" + e.Message);
                return false;
            }

            after = LocalEnergy();
            // 原生接口是异步的（UniTask），这一帧可能还没变完 —— 不判死，
            // 让面板按回报 + 下一次状态推送慢慢对齐。
            return true;
        }

        private static bool Apply(int kind, int value, out int before, out int after)
        {
            before = -1;
            after = -1;

            if (!Resolve()) return false;

            if (kind == TeammateResourceRequestMsg.KindEnergy) return ApplyEnergy(value, out before, out after);

            try
            {
                switch (kind)
                {
                    case TeammateResourceRequestMsg.KindHp:
                        {
                            object p = _player?.Invoke();
                            if (p == null || _getHp == null || _setHp == null) return false;

                            before = Convert.ToInt32(_getHp.Invoke(p, null));
                            int max = _getMaxHp != null ? Convert.ToInt32(_getMaxHp.Invoke(p, null)) : before;

                            // 夹在 [0, 血上限]：骰子把一个数改成 X，但血量不能是负的、也不能超上限。
                            int v = value < 0 ? 0 : (max > 0 && value > max ? max : value);
                            if (v != before) _setHp.Invoke(p, new object[] { v });

                            after = Convert.ToInt32(_getHp.Invoke(p, null));
                            return after == v;
                        }

                    case TeammateResourceRequestMsg.KindMaxHp:
                        {
                            object p = _player?.Invoke();
                            if (p == null || _getMaxHp == null || _setMaxHp == null) return false;

                            before = Convert.ToInt32(_getMaxHp.Invoke(p, null));

                            // 上限想改成多少就是多少（只保底 1）。当前血量超过新上限时往下压 ——
                            // 之前写反了：把上限夹到"不低于当前血量"，于是"把上限改成 1"变成没改。
                            int v = value < 1 ? 1 : value;
                            if (v != before) _setMaxHp.Invoke(p, new object[] { v });

                            int hp = _getHp != null ? Convert.ToInt32(_getHp.Invoke(p, null)) : 0;
                            if (hp > v && _setHp != null) _setHp.Invoke(p, new object[] { v });

                            after = Convert.ToInt32(_getMaxHp.Invoke(p, null));
                            return after == v;
                        }

                    case TeammateResourceRequestMsg.KindGold:
                        {
                            object m = _money?.Invoke();

                            before = Convert.ToInt32(_getMoney.Invoke(m, null));
                            int delta = value - before;
                            if (delta > 0 && _addMoney != null) _addMoney.Invoke(m, new object[] { delta });
                            else if (delta < 0 && _loseMoney != null) _loseMoney.Invoke(m, new object[] { -delta });
                            else if (delta == 0) { /* 已经是这个数，什么都不用做 */ }
                            else return false;   // 没有加减接口就不瞎写

                            after = Convert.ToInt32(_getMoney.Invoke(m, null));
                            return after == value;
                        }

                    case TeammateResourceRequestMsg.KindDraw:
                    case TeammateResourceRequestMsg.KindDiscard:
                        {
                            object cm = _cards?.Invoke();
                            if (cm == null || _setNumberRegular == null) return false;

                            FieldInfo pileField = kind == TeammateResourceRequestMsg.KindDraw ? _fDrawPile : _fDiscardPile;
                            if (pileField == null) return false;

                            object pile = pileField.GetValue(cm);
                            if (pile == null) return false;

                            // 按实例实际类型现取（抽牌堆/弃牌堆是不同类型，共用句柄会抛
                            // 「Field rNumber ... is not a field on the target object」）。
                            FieldInfo fRn = pile.GetType().GetField("rNumber",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                            object rn = fRn?.GetValue(pile);
                            if (rn == null) return false;

                            before = PileNumber(rn);
                            int v = value < 0 ? 0 : value;

                            // 先真搬牌（原生就是这么动的），数字由游戏自己更新；
                            // 搬不动/DLL 对不上时才退回"只写数字"，并把情况写进日志。
                            // 读不到张数时 `PileNumber` 返回 −1，参与减法就变成"多搬一张"。
                            if (before < 0) return false;
                            if (v != before) MoveCards(cm, kind, v - before);

                            after = PileNumber(rn);
                            if (after != v)
                            {
                                _setNumberRegular.Invoke(rn, new object[] { v, true });
                                after = PileNumber(rn);
                            }

                            return after == v;
                        }

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][资源] 改" + TeammateResourceRequestMsg.KindName(kind) + "时出错：" + ex.Message);
                return false;
            }
        }

        /// <summary>堆上显示的那个数（`RNumber.GetStableIntNumber`，没有就退 `GetCollapsedNumber`）。</summary>
        private static int PileNumber(object rn)
        {
            try
            {
                var t = rn.GetType();
                var m = t.GetMethod("GetStableIntNumber",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null)
                    m = t.GetMethod("GetCollapsedNumber",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return m == null ? -1 : Convert.ToInt32(m.Invoke(rn, null));
            }
            catch { return -1; }
        }

        // ── 反射解析（照抄 `PlayerStateSync` 的套路，一是字段二是属性）────

        private static bool Resolve()
        {
            if (_resolved) return !_failed;
            _resolved = true;

            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) { _failed = true; return false; }

                Type playerType = FindType(asm, "CharacterPlayer");
                _player = InstanceOf(playerType);
                _getHp = MethodOf(playerType, "GetHealthPoint", 0);
                _getMaxHp = MethodOf(playerType, "GetMaxHealthPoint", 0);
                _setMaxHp = MethodOf(playerType, "SetMaxHealthPoint", 1);
                _setHp = MethodOf(playerType, "SetHealthPoint", 1);

                Type moneyType = FindType(asm, "MoneyManager");
                _money = InstanceOf(moneyType);
                _getMoney = MethodOf(moneyType, "GetMoney", 0);
                _addMoney = MethodOf(moneyType, "AddMoney", 1);
                _loseMoney = MethodOf(moneyType, "LoseMoney", 1);

                Type cardType = FindType(asm, "CardManager");
                _cards = InstanceOf(cardType);
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _fDrawPile = cardType?.GetField("drawPile", F);
                _fDiscardPile = cardType?.GetField("discardPile", F);

                Type rnType = FindType(asm, "RNumber");
                if (rnType != null)
                {
                    foreach (var m in rnType.GetMethods(F))
                    {
                        if (m.Name == "SetNumberRegular" && m.GetParameters().Length == 2) { _setNumberRegular = m; break; }
                    }
                }

                // 缺哪一项只影响那一样资源，不影响其它（血/钱/堆各自独立判断）。
                if (_player == null || _getHp == null || _setHp == null)
                    DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 拿不到玩家血量接口，改血量这条用不了");
                if (_money == null || _getMoney == null)
                    DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 拿不到金币接口，改金币这条用不了");
                if (_cards == null || _fDrawPile == null || _fDiscardPile == null || _setNumberRegular == null)
                    DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 拿不到牌堆接口，改抽牌堆/弃牌堆这两条用不了");

                return _player != null;
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][资源] 解析失败：" + ex.Message);
                return false;
            }
        }

        private static Type FindType(Assembly asm, string simpleName)
        {
            try
            {
                foreach (var t in asm.GetTypes())
                {
                    if (t != null && t.Name == simpleName) return t;
                }
            }
            catch { }
            return null;
        }

        private static Func<object> InstanceOf(Type t)
        {
            if (t == null) return null;

            // 静态字段 `Instance` 或者静态属性 `get_Instance` 都认
            // （`Combat.CardManager` 就只有属性，只认字段会拿到 null）。
            var f = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (f != null) return () => { try { return f.GetValue(null); } catch { return null; } };

            var p = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (p != null) return () => { try { return p.GetValue(null, null); } catch { return null; } };

            return null;
        }

        private static MethodInfo MethodOf(Type t, string name, int argc)
        {
            if (t == null) return null;
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (m.Name == name && m.GetParameters().Length == argc) return m;
            }
            return null;
        }
    }
}
