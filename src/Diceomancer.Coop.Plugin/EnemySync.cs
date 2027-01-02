using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HarmonyMethod = HarmonyLib.HarmonyMethod;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 敌人的共享状态同步。
    ///
    /// **为什么是这一层，而不是"把命令搬到对端"**（见 PLAN.md §2.7）：
    /// 两个人各驱动各的角色（手牌/牌库/遗物/血量都是私有的），
    /// 唯一共用的战斗对象就是**敌人**。所以能同步的只有"敌人现在是什么样"，
    /// 不是"谁用了哪张牌"。同一只怪在两端靠 `GetEnemyBattleUniqueID()` 对上号。
    ///
    /// **传绝对值，不传增量**：两端各有一份怪对象，血量会被别人随时改，
    /// 绝对值永远收敛；而增量报文只要重复到达一次，伤害就算两遍。
    /// </summary>
    internal static class EnemySync
    {
        private static bool _failed;
        private static Type _enemyType;
        private static MethodInfo _getId;
        private static MethodInfo _getHp;
        private static MethodInfo _setHp;
        private static MemberInfo _getMaxHp;      // 方法/属性/字段都可能，统一用 MaxHpOf() 读
        private static PropertyInfo _setMaxHp;
        // 敌人没有 `GetMaxHealthPoint()`（只有玩家角色有），真正的上限是 `healthSections`
        // 这一串 RNumber 的合成值（屏幕上"12 + 8"就是两段）。所以读=求和，写=按原比例重新分配到各段。
        private static FieldInfo _sectionsField;  // CharacterEnemy.healthSections
        private static MethodInfo _rnInt;         // RNumber.GetStableIntNumber()
        private static MethodInfo _rnSetRegular;  // RNumber.SetNumberRegular(int, bool)
        // **`healthSections` 的元素不是 RNumber，而是 `EnemyHealthSection`**（IL 实测）。
        // 真正的一段血在 `section.rNumber` 上，段上限在 `section.sectionOriHealthPoint` 上，
        // 段是否已碎在 `section.hasBeenBroken` 上；UI 刷新走 `CharacterEnemy.UpdateHealthBar()`。
        // 之前直接对列表元素调 RNumber 的方法 → TargetException 被 catch 吞掉 → 上限读成 0、
        // 上限写入整个空转。这就是"分段血条根本没同步"的根因。
        private static Type _sectionType;
        private static FieldInfo _fSectionRn;
        private static FieldInfo _fSectionOri;
        private static FieldInfo _fSectionBroken;
        private static FieldInfo _fCurBarIndex;   // CharacterEnemy.CurrentHealthBarIndex
        private static MethodInfo _updateHealthBar;  // CharacterEnemy.UpdateHealthBar()（私有）
        // ── 意图（DESIGN §1.4：战斗开始的敌人意图是共享对象 → 主机权威，生成一次广播）──
        private static Type _intentionBaseType;
        private static Type _intentionInfoType;
        private static Type _rNumberInfoType;
        private static ConstructorInfo _rNumberInfoCtor;
        private static MethodInfo _insertIntention;     // CharacterEnemy.InsertIntentionByOutside
        private static MethodInfo _removeIntention;     // CharacterEnemy.RemoveIntention
        private static FieldInfo _intentionsField;      // CharacterEnemy.enemyIntentions
        // 意图 Gameobject 全挂在 `intentionTransform` 下面。`RemoveIntention` 只从 List 里删、
        // **不销毁 GameObject**，所以清理时必须自己按这个 transform 扫一遍残留（否则视觉上意图翻倍）。
        private static FieldInfo _fIntentionTransform;  // CharacterEnemy.intentionTransform
        private static FieldInfo _fName, _fSpecialState, _fTarget, _fCardPlace, _fCardSo, _fAnimType, _fCueTime, _fTotalTime, _fNumbers;
        private static FieldInfo _fLaunch;   // IntentionLaunchInfo（struct）：倒计时那两格
        private static MethodInfo _rNumberInt;          // RNumber.GetStableIntNumber()
        private static MethodInfo _rNumberSetRegular;   // RNumber.SetNumberRegular(int, bool)
        private static FieldInfo _fCountingDown;        // EnemyIntentionBase.countingDownRNumber
        private static FieldInfo _fTimerCount;          // EnemyIntentionBase._timerCount

        private const char SepEnemy = '\u001E';
        private const char SepIntent = '\u001D';
        private const char SepField = '\u001C';
        private const char SepNum = '\u001B';

        private static float _nextPush;
        /// <summary>
        /// 上一次广播出去的**比较键**（见 <see cref="SnapshotKey"/>，不是原始报文）。
        ///
        /// 为什么存键而不是报文：报文里的意图签名带着 `_timerCount`（每帧都在涨的内部计时），
        /// 拿报文本身比较等于"每 0.25 秒都认为状态变了"，房主就会**永远不停地**重推绝对值 ——
        /// 客人本机刚打掉的血被下一条报文覆盖回去，表现就是用户 m11686 说的
        /// 「客机的骰子牌正常打出，但无法正常生效，血量改变了还是会回归」。
        /// </summary>
        private static string _lastSent = "";
        private static string _pendingKey = "";
        private static string _pendingSnap = "";
        private static string _lastBattleSeats = "";

        /// <summary>
        /// 每一只怪**上一次由同伴报文带过来**的血量上限（编号 → 上限）。
        ///
        /// 用途：客人把自己打出来的战果上报给房主时，报文里的上限必须用**房主的口径**
        /// （组队难度是房主放大的），不能拿客人本机的原始上限去写房主的怪。
        /// </summary>
        private static readonly Dictionary<int, int> _remoteMax = new Dictionary<int, int>();

        /// <summary>
        /// 每一只怪**房主上一次广播过来的**特殊状态签名（编号 → `易伤=2,中毒=1`）。
        ///
        /// 用途：客人据此判断"本机状态和房主说的不一样了" —— 那说明**是我自己给它上的状态**，
        /// 于是把状态单独报上去（用户 m10990：客机施加的状态要发给房主，房主确认后广播）。
        /// </summary>
        private static readonly Dictionary<int, string> _hostStates = new Dictionary<int, string>();

        /// <summary>上一次上报的状态请求正文，避免同一条内容反复发。</summary>
        private static string _lastStateSent = "";
        /// <summary>下一次允许上报状态的时间（0.25 秒一轮，和状态广播同频）。</summary>
        private static float _nextStateReq;
        /// <summary>上一次被忽略的「别人战斗身份」，只在身份变化时打一行日志（免得每 0.25 秒刷屏）。</summary>
        private static int _lastForeignBattleId = int.MinValue;
        private static bool _applying;

        internal static int Sent;
        internal static int Applied;
        internal static int AppliedHp;

        internal static bool Ready => !_failed && _enemyType != null;

        /// <summary>按简单名找游戏类型（`StaticReferences.FindTypeByName` 是私有的，这里自己找一遍）。</summary>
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

        // ── 解析 ────────────────────────────────────────────────────

        internal static void Resolve()
        {
            if (_failed) return;
            try
            {
                _enemyType = FindType("CharacterEnemy");
                if (_enemyType == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 找不到 CharacterEnemy，敌人状态不同步");
                    return;
                }

                _getId = StaticReferences.EnemyGetBattleUniqueId;

                // 血量读写挂在基类 Combat.Character 上
                var charType = FindType("Character");
                if (charType != null)
                {
                    foreach (var m in charType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (m.Name == "GetHealthPoint" && m.GetParameters().Length == 0) _getHp = m;
                        else if (m.Name == "SetHealthPoint" && m.GetParameters().Length == 1) _setHp = m;
                    }
                    // 上限：`MaxHealthPoint` 在敌人身上只是"基础值"（IL 实测读出来 0，真正上限由
                    // healthSections 合成）。**注意 `GetMaxHealthPoint()` 只声明在 `CharacterEnemy`
                    // 上，不在基类 `Combat.Character` 上** —— 所以先从敌人类型找，再退回基类。
                    {
                        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                        // 1) 敌人真正的上限 = `healthSections` 各段之和（屏幕上"12 + 8"那种）。
                        //    `GetMaxHealthPoint()` 只有 CharacterPlayer 有，敌人身上没有；
                        //    `MaxHealthPoint` 属性对敌人是"基础值"，读出来是 0。
                        _sectionsField = _enemyType.GetField("healthSections", any)
                                         ?? _enemyType.GetField("oriHealthSections", any);

                        // 分段血条的"段"类型：一段 = EnemyHealthSection { rNumber, sectionOriHealthPoint, hasBeenBroken }
                        _sectionType = FindType("EnemyHealthSection");
                        if (_sectionType != null)
                        {
                            _fSectionRn = _sectionType.GetField("rNumber", any);
                            _fSectionOri = _sectionType.GetField("sectionOriHealthPoint", any);
                            _fSectionBroken = _sectionType.GetField("hasBeenBroken", any);
                        }
                        _fCurBarIndex = _enemyType.GetField("CurrentHealthBarIndex", any);
                        _updateHealthBar = _enemyType.GetMethod(
                            "UpdateHealthBar", any, null, Type.EmptyTypes, null);

                        var rnType = FindType("RNumber");
                        _rnInt = rnType?.GetMethod("GetStableIntNumber", any);
                        _rnSetRegular = rnType?.GetMethod("SetNumberRegular", any);

                        // 2) 退回：玩家角色那套（GetMaxHealthPoint / 属性）
                        if (_sectionsField == null)
                        {
                            var gm = _enemyType.GetMethod("GetMaxHealthPoint", any, null, Type.EmptyTypes, null)
                                     ?? charType.GetMethod("GetMaxHealthPoint", any, null, Type.EmptyTypes, null);
                            if (gm != null) _getMaxHp = gm;
                            else
                            {
                                var prop = charType.GetProperty("MaxHealthPoint", BindingFlags.Public | BindingFlags.Instance)
                                           ?? _enemyType.GetProperty("MaxHealthPoint", BindingFlags.Public | BindingFlags.Instance);
                                _getMaxHp = prop != null
                                    ? (MemberInfo)prop
                                    : charType.GetField("maxHealthPoint", any);
                            }
                        }

                        // 3) 改上限：有分段就改分段，没有才用属性
                        if (_sectionsField == null)
                        {
                            _setMaxHp = charType.GetProperty("MaxHealthPoint", BindingFlags.Public | BindingFlags.Instance)
                                        ?? _enemyType.GetProperty("MaxHealthPoint", BindingFlags.Public | BindingFlags.Instance);
                        }

                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][敌人] 上限来源=" + (_sectionsField != null ? "healthSections 分段求和" :
                                _getMaxHp == null ? "(无)" : _getMaxHp.Name) +
                            " 上限写入=" + (_sectionsField != null ? "分段按比例重分配" :
                                _setMaxHp == null ? "(无)" : "MaxHealthProperty 属性"));
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][难度] 人数→血量折算=" + (NoScale ? "**已关闭（DICE_COOP_NOSCALE=1）**" : "开（命令队列忙时自动延后）"));
                    }
                }

                if (_getId == null || _getHp == null || _setHp == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning(
                        "[Coop][敌人] 缺方法（GetEnemyBattleUniqueID/GetHealthPoint/SetHealthPoint），敌人状态不同步");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 敌人状态同步：已就绪（按战斗内唯一编号 + 绝对血量）");

                ResolveIntentions();
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 解析失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 意图要用到的类型。**依据 `EnemyIntentionUtil::GenerateIntention` 的 IL**：
        /// 它是 `Type.GetType("Combat.Enemy.EnemyIntention.EnemyIntention" + info.intentionTypeString)`
        /// 再 AddComponent —— 所以"类型串"就是类名去掉 `EnemyIntention` 前缀。
        /// 我们广播时直接把 `GetType().Name` 去掉前缀，对端就能原样造回来。
        /// </summary>
        private static void ResolveIntentions()
        {
            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            _intentionBaseType = FindType("EnemyIntentionBase");
            _intentionInfoType = FindType("EnemyIntentionInfo");
            _rNumberInfoType = FindType("RNumberInfo");

            if (_rNumberInfoType != null)
            {
                foreach (var c in _rNumberInfoType.GetConstructors())
                {
                    // ctor(Int32 number, Boolean isDice, String state, DiceInfo[] dices)
                    if (c.GetParameters().Length == 4) { _rNumberInfoCtor = c; break; }
                }
            }

            _insertIntention = _enemyType?.GetMethod("InsertIntentionByOutside", Any);
            _removeIntention = _enemyType?.GetMethod("RemoveIntention", Any);
            _intentionsField = _enemyType?.GetField("enemyIntentions", Any);
            _fIntentionTransform = _enemyType?.GetField("intentionTransform", Any);

            if (_intentionBaseType != null)
            {
                _fName = _intentionBaseType.GetField("intentionName", Any);
                _fSpecialState = _intentionBaseType.GetField("specialStateName", Any);
                _fTarget = _intentionBaseType.GetField("target", Any);
                _fCardPlace = _intentionBaseType.GetField("cardPlaceForAddCard", Any);
                _fCardSo = _intentionBaseType.GetField("cardToAdd", Any);
                _fAnimType = _intentionBaseType.GetField("intentionAnimationType", Any);
                _fCueTime = _intentionBaseType.GetField("cueTime", Any);
                _fTotalTime = _intentionBaseType.GetField("totalTime", Any);
                _fNumbers = _intentionBaseType.GetField("rNumbers", Any);
                // 倒计时意图（"再过 3 回合放大招"那种）：计数状态也必须跟着走，
                // 否则两端显示的"还剩几回合"会不一样（`IntentionLaunchInfo.isCountingDown/countingInitial`）
                _fLaunch = _intentionBaseType.GetField("intentionLaunchInfo", Any);
                // 除了"从几开始倒数"（在 intentionLaunchInfo 里），意图自己还存着**当前剩几回合**：
                // `countingDownRNumber`（RNumber）+ `_timerCount`。重建出来的意图是全新的，
                // 这两个必须从同伴那儿抄过来，否则同伴那边"再 1 回合"，我这边又从 3 开始数。
                _fCountingDown = _intentionBaseType.GetField("countingDownRNumber", Any);
                _fTimerCount = _intentionBaseType.GetField("_timerCount", Any);
            }

            var rnumType = FindType("RNumber");
            _rNumberInt = rnumType?.GetMethod("GetStableIntNumber", Any);
            _rNumberSetRegular = rnumType?.GetMethod("SetNumberRegular", Any);

            if (_insertIntention == null || _removeIntention == null || _intentionsField == null ||
                _intentionInfoType == null || _rNumberInfoCtor == null)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][敌人] 意图相关成员没凑齐，敌人意图不同步（只会同步血量）");
                return;
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 敌人意图同步：已就绪（主机权威，连意图一起广播）");
        }

        private static object Get(object o, FieldInfo f)
        {
            if (o == null || f == null) return null;
            try { return f.GetValue(o); } catch { return null; }
        }

        /// <summary>
        /// 一只怪的意图签名：`类型串~名字~特殊状态~目标~卡牌位置~卡牌资源名~动画类型~cue~total~数值1,数值2`
        /// + 倒计时那 4 格（是否倒数、从几开始、现在剩几、内部计时）。
        /// 用不可见分隔符拼，避免意图名字里出现逗号把报文切坏。
        /// </summary>
        private static string IntentSig(object enemy)
        {
            var list = Get(enemy, _intentionsField) as IList;
            if (list == null || list.Count == 0) return "";

            var items = new List<string>(list.Count);
            foreach (var it in list)
            {
                if (it == null) continue;
                string one = ItemOfIntention(it);
                if (one != null) items.Add(one);
            }
            return string.Join(SepIntent.ToString(), items.ToArray());
        }

        /// <summary>单条意图 → 签名里的一段（自成一格，方便"结构"和"倒计时"分开比）。</summary>
        private static string ItemOfIntention(object it)
        {
            if (it == null) return null;
            try
            {
                string cls = it.GetType().Name;
                const string prefix = "EnemyIntention";
                string typeString = cls.StartsWith(prefix) ? cls.Substring(prefix.Length) : cls;

                var nums = new List<string>();
                var rlist = Get(it, _fNumbers) as IList;
                if (rlist != null)
                {
                    foreach (var r in rlist)
                    {
                        if (r == null) continue;
                        try { nums.Add(Convert.ToInt32(_rNumberInt.Invoke(r, null)).ToString()); }
                        catch { nums.Add("0"); }
                    }
                }

                string cardSo = "";
                var so = Get(it, _fCardSo) as UnityEngine.Object;
                if (so != null) cardSo = so.name;

                return string.Join(SepField.ToString(), new string[]
                {
                    typeString,
                    Str(Get(it, _fName)),
                    Str(Get(it, _fSpecialState)),
                    Str(Get(it, _fTarget)),
                    Str(Get(it, _fCardPlace)),
                    cardSo,
                    Str(Get(it, _fAnimType)),
                    Str(Get(it, _fCueTime)),
                    Str(Get(it, _fTotalTime)),
                    string.Join(SepNum.ToString(), nums.ToArray()),
                    LaunchFlag(it, "isCountingDown"),
                    LaunchFlag(it, "countingInitial"),
                    CountDownNow(it),
                    LiveTimer(it)
                });
            }
            catch { return null; }
        }

        /// <summary>
        /// 意图的**结构键**：签名里前 10 格（类型/名字/数值/卡牌…）。
        ///
        /// 为什么要单独的"结构"概念：后 4 格（倒计时剩几回合、内部计时）是**每回合都在变**的运行时值。
        /// 拿整条签名做"要不要重建"的判据 → 房主每回合倒数一变，客人就把意图拆了重建一遍，
        /// 而 `RemoveIntention` 在 IL 里**只从 List 里 Remove、不销毁 GameObject**，
        /// 于是每回合多冒一份，玩家就看到意图翻倍、渲染叠在一起。
        /// 结构相同就只对齐倒计时数值，绝不重建。
        /// </summary>
        private static string KeyOfItem(string item)
        {
            if (string.IsNullOrEmpty(item)) return "";
            var p = item.Split(SepField);
            int n = Math.Min(10, p.Length);
            return string.Join(SepField.ToString(), p, 0, n);
        }

        private static string KeyOfIntention(object it) => KeyOfItem(ItemOfIntention(it));

        /// <summary>签名压成结构键串（只留前 10 格），用来判断"要不要重建"。</summary>
        private static string StructuralSig(string sig)
        {
            if (string.IsNullOrEmpty(sig)) return "";
            var items = sig.Split(SepIntent);
            var keys = new List<string>(items.Length);
            foreach (var it in items)
            {
                if (it.Length == 0) continue;
                keys.Add(KeyOfItem(it));
            }
            return string.Join(SepIntent.ToString(), keys.ToArray());
        }

        private static string StructuralSigOf(object enemy)
        {
            var list = Get(enemy, _intentionsField) as IList;
            if (list == null || list.Count == 0) return "";
            var keys = new List<string>(list.Count);
            foreach (var it in list)
            {
                if (it == null) continue;
                keys.Add(KeyOfIntention(it));
            }
            return string.Join(SepIntent.ToString(), keys.ToArray());
        }

        /// <summary>倒计时意图"当前还剩几回合"（意图自己那份 RNumber）。没有就返回空串。</summary>
        private static string CountDownNow(object intention)
        {
            try
            {
                if (_fCountingDown == null) return "";
                var r = _fCountingDown.GetValue(intention);
                if (r == null || _rNumberInt == null) return "";
                return Convert.ToInt32(_rNumberInt.Invoke(r, null)).ToString();
            }
            catch { return ""; }
        }

        /// <summary>倒计时意图内部的计时计数（`_timerCount`）。</summary>
        private static string LiveTimer(object intention)
        {
            try
            {
                if (_fTimerCount == null) return "";
                return Convert.ToString(_fTimerCount.GetValue(intention),
                                        System.Globalization.CultureInfo.InvariantCulture);
            }
            catch { return ""; }
        }

        /// <summary>
        /// 把"当前还剩几回合 / 内部计时"写到意图上。**只有真的不一样才写**，
        /// 返回 `true` 表示这次确实动过 —— 每条都无脑写的话，每 0.25 秒都会触发一次
        /// `RNumber.SetNumberText` 和 UI 重排，而且日志会刷满。
        /// 写不进去不算错（倒计时可能被别的系统接管）。
        /// </summary>
        private static bool RestoreCountDown(object intention, string cd, string timer, bool verbose = true)
        {
            bool touched = false;
            try
            {
                if (intention == null) return false;

                if (_fTimerCount != null && !string.IsNullOrEmpty(timer))
                {
                    int t;
                    if (int.TryParse(timer, out t))
                    {
                        object cur = _fTimerCount.GetValue(intention);
                        if (Convert.ToInt32(cur) != t)
                        {
                            _fTimerCount.SetValue(intention, t);
                            touched = true;
                        }
                    }
                }

                if (_fCountingDown == null || _rNumberSetRegular == null || _rNumberInt == null ||
                    string.IsNullOrEmpty(cd)) return touched;
                int n;
                if (!int.TryParse(cd, out n)) return touched;
                var r = _fCountingDown.GetValue(intention);
                if (r == null) return touched;

                int now = Convert.ToInt32(_rNumberInt.Invoke(r, null));
                if (now == n) return touched;
                _rNumberSetRegular.Invoke(r, new object[] { n, true });
                touched = true;
            }
            catch (Exception ex)
            {
                if (verbose) DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 还原倒计时失败：" + ex.Message);
            }
            return touched;
        }

        private static string Str(object v)
        {
            if (v == null) return "";
            return v is string s ? s : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>从意图的 `intentionLaunchInfo`（struct）里读一格。</summary>
        private static string LaunchFlag(object intention, string member)
        {
            try
            {
                if (_fLaunch == null) return "";
                object boxed = _fLaunch.GetValue(intention);
                if (boxed == null) return "";
                var f = boxed.GetType().GetField(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return "";
                return Str(f.GetValue(boxed));
            }
            catch { return ""; }
        }

        // ── 读取 ────────────────────────────────────────────────────

        /// <summary>场上还有没有活着的怪。给死亡语义判断"这一关打完了没有"用。</summary>
        internal static bool AnyEnemy
        {
            get
            {
                try
                {
                    var list = All();
                    return list != null && list.Count > 0;
                }
                catch { return true; }   // 取不到就当还打着，宁可晚复活也不要提前复活
            }
        }

        /// <summary>
        /// 场上还有**活着**的敌人吗。
        ///
        /// 和 <see cref="AnyEnemy"/> 的区别很要命：`Win()` 里是
        /// `foreach (var e in GetAllEnemy()) new CommandEnemyDeath(e)` —— 也就是**先入队死亡命令，
        /// 尸体要过几帧才从 `GetAllEnemy()` 里消失**。这段时间 `AnyEnemy` 仍为 true，
        /// 回合闸门如果只看 `AnyEnemy`，就会在"已经打赢了"的时候继续拦住结束回合 / 战斗收尾。
        ///
        /// ★ 判据用游戏自己的 `isDead`（M2，见 docs\SYNC2-PLAN.md）：
        ///   旧版用 `hp != 0`，于是"血量被同步成 0、但还没走死亡流程"的**僵尸怪**会被算成"已经打完"，
        ///   从而把这个判据的**所有使用者**（尤其是回合闸门）一起骗过去。
        ///   `isDead` 只在游戏真的走了死亡流程后才为 true，这才是"死了没有"的权威答案。
        /// </summary>
        internal static bool AnyLivingEnemy
        {
            get
            {
                try
                {
                    var list = All();
                    if (list == null) return true;      // 读不到 → 保守当作还打着
                    if (list.Count == 0) return false;

                    EnsureDeathRefs();

                    for (int i = 0; i < list.Count; i++)
                    {
                        var e = list[i];
                        if (e == null) continue;

                        if (_fIsDead != null)
                        {
                            bool dead = false;
                            try { dead = _fIsDead.GetValue(e) is bool b && b; } catch { dead = false; }
                            if (!dead) return true;
                            continue;
                        }

                        // 拿不到 `isDead` 才退回老判据（血 != 0 算活着）
                        int hp = -1;
                        try
                        {
                            if (_getHp != null) hp = Convert.ToInt32(_getHp.Invoke(e, null));
                        }
                        catch { hp = -1; }
                        if (hp != 0) return true;       // 血未知（-1）也算活着
                    }
                    return false;
                }
                catch { return true; }
            }
        }

        private static IList All()
        {
            try
            {
                if (StaticReferences.EnemyManager == null || StaticReferences.EnemyManagerGetAllEnemy == null) return null;
                var mgr = StaticReferences.EnemyManager();
                if (mgr == null) return null;
                return StaticReferences.EnemyManagerGetAllEnemy.Invoke(mgr, null) as IList;
            }
            catch { return null; }
        }

        /// <summary>
        /// 给分叉检测用的指纹：只取"编号:血/上限:意图条数"，排序后拼成一行。
        /// 比 `Snapshot` 短（不带意图正文），但足以发现"血量或意图条数漂了"。
        /// </summary>
        internal static string SnapshotForCheck()
        {
            try
            {
                if (!Ready) return "未就绪";
                var list = All();
                if (list == null || list.Count == 0) return "无";

                var parts = new List<string>(list.Count);
                foreach (var e in list)
                {
                    if (e == null) continue;
                    try
                    {
                        int id = Convert.ToInt32(_getId.Invoke(e, null));
                        int hp = Convert.ToInt32(_getHp.Invoke(e, null));
                        int max = MaxHpOf(e);
                        int n = 0;
                        var l = Get(e, _intentionsField) as IList;
                        if (l != null) foreach (var it in l) if (it != null) n++;
                        parts.Add(id + ":" + hp + "/" + max + "/" + n);
                    }
                    catch { }
                }
                if (parts.Count == 0) return "无";
                parts.Sort(StringComparer.Ordinal);
                return string.Join(",", parts.ToArray());
            }
            catch { return "取不到"; }
        }

        /// <summary>
        /// 公共世界校验用：只含敌人编号、血量、血量上限。
        /// 敌方意图是各端本地数据（用户确认：刻意不同步，用来区分谁在出牌、效果归谁），
        /// 不能放进逐动作校验和，否则会误报分叉并停止同步。
        /// </summary>
        internal static string SnapshotHpForCheck()
        {
            try
            {
                if (!Ready) return "未就绪";
                var list = All();
                if (list == null || list.Count == 0) return "无";
                var parts = new List<string>(list.Count);
                foreach (var e in list)
                {
                    if (e == null) continue;
                    try
                    {
                        int id = Convert.ToInt32(_getId.Invoke(e, null));
                        int hp = Convert.ToInt32(_getHp.Invoke(e, null));
                        int max = MaxHpOf(e);
                        parts.Add(id + ":" + hp + "/" + max);
                    }
                    catch { }
                }
                if (parts.Count == 0) return "无";
                parts.Sort(StringComparer.Ordinal);
                return string.Join(",", parts.ToArray());
            }
            catch { return "取不到"; }
        }

        /// <summary>把场上所有敌人的血做成 `编号:血/上限` 的排序快照。空场返回 ""。</summary>
        // ── 怪身上的特殊状态（易伤 / 中毒 / 灼烧…）──────────────────────

        private static bool _stateRefsTried;
        private static FieldInfo _fStates;      // Character.specialStates : List<SpecialStateBase>
        private static FieldInfo _fStateName;   // SpecialStateBase.specialNumberName
        private static FieldInfo _fStateNumber; // SpecialStateBase.rNumber
        private static MethodInfo _getStateNum; // RNumber.GetStableIntNumber
        private static MethodInfo _tryState;
        private static HarmonyLib.Harmony _stateHarmony;   // 惰性补挂用（见 EnsureStateRefs 末尾）
        private static bool _statePatched;    // Character.TryGetSpecialState(string)
        private static MethodInfo _setStateNum; // Character.SetSpecialStateToCertainNumber(string,int)
        private static MethodInfo _reduceState;// Character.ReduceSpecialState(string,int)

        private static void EnsureStateRefs(Type enemyType)
        {
            if (_stateRefsTried) return;
            _stateRefsTried = true;

            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            // ★ 必须沿继承链找：`specialStates` / `abilities` 这些字段声明在 `Combat.Character` 上，
            //   而手里拿到的是 `Combat.CharacterEnemy`（派生类）。`Combat.CharacterEnemy.GetField("specialStates")`
            //   返回 null（GetField 不往基类找私有/实例字段），于是整块状态同步静默失效 ——
            //   这就是"房主给怪上易伤，客人看还是干净的"那个 bug（用户 m05485）。
            Type chain = null;
            for (var cur = enemyType; cur != null; cur = cur.BaseType)
            {
                var f = cur.GetField("specialStates", Any);
                if (f != null) { _fStates = f; chain = cur; break; }
            }
            if (_fStates == null) return;

            var stateType = _fStates.FieldType.IsGenericType
                ? _fStates.FieldType.GetGenericArguments()[0]
                : null;
            if (stateType == null) return;

            _fStateName = stateType.GetField("specialNumberName", Any);
            _fStateNumber = stateType.GetField("rNumber", Any);

            var numType = _fStateNumber?.FieldType;
            if (numType != null)
            {
                _getStateNum = numType.GetMethod("GetStableIntNumber", Any);
                if (_getStateNum == null)
                {
                    var f = numType.GetField("number", Any);
                    if (f != null) _getStateNum = null;   // 留给下面按字段读
                }
            }

            // 方法同样要走整条继承链（这些方法声明在 `Combat.Character` 上）
            for (var cur = enemyType; cur != null; cur = cur.BaseType)
            {
                foreach (var m in cur.GetMethods(Any | BindingFlags.DeclaredOnly))
                {
                    var ps = m.GetParameters();
                    if (m.Name == "SetSpecialStateToCertainNumber" && ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(int)) _setStateNum = m;
                    else if (m.Name == "ReduceSpecialState" && ps.Length == 2) _reduceState = m;
                    else if (m.Name == "TryGetSpecialState" && ps.Length == 1) _tryState = m;
                }
                if (_setStateNum != null && _reduceState != null) break;
            }

            // 反射是惰性的：`Install()` 在插件加载时就跑了，那时还没解析过任何一只怪，
            // `_setStateNum` 必然是 null ⇒ 原来那两个 TryPatch 直接返回，
            // **状态写入口从头到尾没挂上**（实际现象：本机给怪加/减层，房主收不到）。
            // 所以这里解析成功之后立刻补挂一次，只挂一次。
            if (!_statePatched && _stateHarmony != null)
            {
                _statePatched = true;
                TryPatch(_stateHarmony, _setStateNum, nameof(StateWrittenPostfix));
                TryPatch(_stateHarmony, _reduceState, nameof(StateReducedPostfix));
            }

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][敌人] 特殊状态同步：字段=" + (_fStates == null ? "缺" : "有")
                + "（声明在 " + (chain?.Name ?? "?") + "）"
                + " 写=" + (_setStateNum == null ? "缺" : "有")
                + " 清=" + (_reduceState == null ? "缺" : "有")
                + " 读=" + (_getStateNum == null ? "按字段" : "GetStableIntNumber"));
        }

        /// <summary>某只怪身上某个状态当前的数值（没有这个状态就是 0）。</summary>
        private static int LocalStateNumberOf(object enemy, string name)
        {
            try
            {
                EnsureStateRefs(enemy.GetType());
                if (_fStates == null) return 0;
                var list = _fStates.GetValue(enemy) as System.Collections.IList;
                if (list == null) return 0;
                foreach (var s in list)
                {
                    if (s == null) continue;
                    if ((_fStateName?.GetValue(s) as string) != name) continue;
                    return LocalStateNumber(s);
                }
                return 0;
            }
            catch { return 0; }
        }

        private static int LocalStateNumber(object state)
        {
            try
            {
                if (_fStateNumber == null) return 0;
                var rn = _fStateNumber.GetValue(state);
                if (rn == null) return 0;
                if (_getStateNum != null) return Convert.ToInt32(_getStateNum.Invoke(rn, null));
                var f = rn.GetType().GetField("number", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f != null ? Convert.ToInt32(f.GetValue(rn)) : 0;
            }
            catch { return 0; }
        }

        /// <summary>怪身上所有特殊状态的签名：`名字=数值`，排序后用 `,` 连起来。</summary>
        internal static string StateSig(object enemy)
        {
            try
            {
                if (enemy == null) return "";
                EnsureStateRefs(enemy.GetType());
                if (_fStates == null) return "";

                var list = _fStates.GetValue(enemy) as System.Collections.IList;
                if (list == null || list.Count == 0) return "";

                var parts = new List<string>(list.Count);
                foreach (var s in list)
                {
                    if (s == null) continue;
                    var name = _fStateName?.GetValue(s) as string;
                    if (string.IsNullOrEmpty(name)) continue;
                    parts.Add(name + "=" + LocalStateNumber(s));
                }
                if (parts.Count == 0) return "";
                parts.Sort(StringComparer.Ordinal);
                return string.Join(",", parts.ToArray());
            }
            catch { return ""; }
        }

        /// <summary>把主机发来的状态数值照抄过来（多出来的清掉）。</summary>
        private static int ApplyStates(object enemy, string sig)
        {
            try
            {
                EnsureStateRefs(enemy.GetType());
                if (_fStates == null || _setStateNum == null) return 0;

                var want = new Dictionary<string, int>();
                if (!string.IsNullOrEmpty(sig))
                {
                    foreach (var kv in sig.Split(','))
                    {
                        var eq = kv.IndexOf('=');
                        if (eq <= 0) continue;
                        int v;
                        if (int.TryParse(kv.Substring(eq + 1), out v)) want[kv.Substring(0, eq)] = v;
                    }
                }

                int changed = 0;

                // 1) 有的对齐数值
                var list = _fStates.GetValue(enemy) as System.Collections.IList;
                if (list != null)
                {
                    foreach (var s in list)
                    {
                        if (s == null) continue;
                        var name = _fStateName?.GetValue(s) as string;
                        if (string.IsNullOrEmpty(name)) continue;

                        int wantNum;
                        if (!want.TryGetValue(name, out wantNum)) continue;
                        if (LocalStateNumber(s) == wantNum) continue;

                        try { _setStateNum.Invoke(enemy, new object[] { name, wantNum }); changed++; } catch { }
                    }
                }

                // 2) 本机多出来的清掉（状态是加在共享的怪身上的，多一条就是分叉）
                if (_reduceState != null && list != null)
                {
                    var extra = new List<string>();
                    foreach (var s in list)
                    {
                        if (s == null) continue;
                        var name = _fStateName?.GetValue(s) as string;
                        if (string.IsNullOrEmpty(name)) continue;
                        if (!want.ContainsKey(name)) extra.Add(name);
                    }
                    foreach (var name in extra)
                    {
                        try
                        {
                            int now = 0;
                            var l2 = _fStates.GetValue(enemy) as System.Collections.IList;
                            if (l2 != null)
                                foreach (var s in l2)
                                    if (s != null && (_fStateName?.GetValue(s) as string) == name) now = LocalStateNumber(s);
                            if (now > 0) _reduceState.Invoke(enemy, new object[] { name, now });
                            changed++;
                        }
                        catch { }
                    }
                }

                return changed;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 客人侧：把**自己给怪附加的状态变化**报给房主（只带增量，不带血和意图）。
        ///
        /// 为什么是增量而不是"我这边的全量签名"：两个人同时给同一只怪上加状态时，
        /// 全量会把先到的那份抹掉（后写入者覆盖）；增量在房主那里按到达次序累加，
        /// 谁加的都不会丢 —— 房主是唯一的写入者，所以天然是一条队列（用户 m05664）。
        ///
        /// 增量怎么算：本机签名 − 房主上次广播给我的签名，逐条状态相减。
        /// </summary>
        private static void SendStateRequest(float now)
        {
            if (now < _nextStateReq) return;
            if (!AnyEnemy) { _lastStateSent = ""; return; }

            var list = All();
            if (list == null || list.Count == 0) { _lastStateSent = ""; return; }

            var parts = new List<string>();
            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    int id = Convert.ToInt32(_getId.Invoke(e, null));
                    var mine = ParseSig(StateSig(e));
                    string theirs;
                    _hostStates.TryGetValue(id, out theirs);
                    var host = ParseSig(theirs);

                    // 并集：有的加、有的减
                    var names = new List<string>(mine.Keys);
                    foreach (var k in host.Keys) if (!mine.ContainsKey(k)) names.Add(k);

                    foreach (var name in names)
                    {
                        int a, b;
                        mine.TryGetValue(name, out a);
                        host.TryGetValue(name, out b);
                        int delta = a - b;
                        if (delta == 0) continue;
                        parts.Add(id + ":" + name + ":" + (delta > 0 ? "+" : "") + delta);
                    }
                }
                catch { }
            }
            if (parts.Count == 0) { _lastStateSent = ""; return; }

            parts.Sort(StringComparer.Ordinal);
            string text = string.Join(SepEnemy.ToString(), parts.ToArray());
            if (text == _lastStateSent) return;

            _lastStateSent = text;
            _nextStateReq = now + 0.25f;

            // 乐观更新基线：这几个怪的差值已经发出去了，别再重复发一遍
            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    int id = Convert.ToInt32(_getId.Invoke(e, null));
                    _hostStates[id] = StateSig(e);
                }
                catch { }
            }

            // **进大队列**（用户 m05762：「施加状态需要顺序」）：
            // 和其他动作一样交给 `SubmitAction` —— 客户端只登记不执行，房主按
            // `(时间, 座位号, ordinal)` 定序后按 Seq 一条条广播，所有人按同一个序施加。
            var rt2 = DiceCoopPlugin.Runtime;
            bool queued = rt2 != null && rt2.SubmitAction(new EnemyStateAction
            {
                Text = text,
                Count = parts.Count,
                FromPeer = DiceCoopPlugin.LocalPeerIndex,
                StatesOnly = true
            });
            DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 状态变化"
                + (queued ? "已进大队列，按序生效：" : "没能进队列（只在本机生效）：") + text);
        }

        /// <summary>
        /// 状态的写入口（用户 m05703：闪避这种会被攻击吃掉层数，增减都算战斗数据变化）。
        /// 挂 `Character.SetSpecialStateToCertainNumber` / `ReduceSpecialState` 的后置：
        /// 本机一改就报房主，不再靠每 0.25 秒比对签名。
        /// </summary>
        internal static void Install(HarmonyLib.Harmony harmony)
        {
            try
            {
                _stateHarmony = harmony;
                TryPatch(harmony, _setStateNum, nameof(StateWrittenPostfix));
                TryPatch(harmony, _reduceState, nameof(StateReducedPostfix));
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 状态写入口安装失败：" + ex.Message);
            }
        }

        private static void TryPatch(HarmonyLib.Harmony harmony, MethodInfo target, string postfixName)
        {
            if (target == null) return;
            var postfix = typeof(EnemySync).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
            if (postfix == null) return;
            harmony.Patch(target, postfix: new HarmonyLib.HarmonyMethod(postfix));
            DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 已挂钩状态写入口 " + target.Name);
        }

        private static void StateWrittenPostfix(object __instance)
        {
            NoteStateWrite(__instance);
        }

        private static void StateReducedPostfix(object __instance)
        {
            NoteStateWrite(__instance);
        }

        private static void NoteStateWrite(object character)
        {
            try
            {
                if (_applying) return;                    // 这是我在照抄房主的广播，不是本地操作
                if (character == null) return;
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null || rt.IsHost) return;
                if (!Ready || !AnyEnemy) return;

                // **只报"玩家动作造成的变化"**（用户 m05818：怪自带的常驻状态、随回合自己长出来的
                // 内在 AI 状态，两端本来就会各自跑出来，不需要同步）。
                // 判据用"本机正在做「用骰子改数」这个动作"（CastSync.LocalNumberActionInProgress）：
                // 动作进行中的写入是玩家动作的后果，其余一律不管。
                // 那不是时间窗口，而是原生子命令的生命周期（用户 m05905）：改数子命令一被排进
                // PlayerCommandHandler 的队列就算开始，执行完（写数、结算、收尾延时）出队才算结束。
                // 动作之外的写入是怪物 AI 自己推的（每回合自增能力、结算扣囤积），不上报。
                // ★ 用户 m02830：原来这里只认"用骰子改数"这个动作窗口，于是**出牌**给怪加的
                //   状态（施加 N 层虚弱、厚皮、加固…）一次都没上报过 —— 出牌不是改数动作。
                //   现在两个窗口都算"玩家动手"：改数动作进行中，或本机正在出牌。
                if (!CastSync.LocalNumberActionInProgress && !CastSync.LocalCastInFlight) return;

                _nextStateReq = 0f;
                SendStateRequest((float)CoopClock.Seconds);
            }
            catch { }
        }

        /// <summary>`名字=数值,名字=数值` → 字典。</summary>
        private static Dictionary<string, int> ParseSig(string sig)
        {
            var d = new Dictionary<string, int>();
            if (string.IsNullOrEmpty(sig)) return d;
            foreach (var kv in sig.Split(','))
            {
                var eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                int v;
                if (int.TryParse(kv.Substring(eq + 1), out v)) d[kv.Substring(0, eq)] = v;
            }
            return d;
        }

        internal static string Snapshot(out int count)
        {
            count = 0;
            if (!Ready) return "";
            var list = All();
            if (list == null || list.Count == 0) return "";

            var parts = new List<string>(list.Count);
            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    int id = Convert.ToInt32(_getId.Invoke(e, null));
                    int max = MaxHpOf(e);
                    // **逐段**发：`编号:段1,段2,段3/上限|意图签名|状态签名`。
                    // 为什么不能只发一个总数：游戏里 `SetHealthPoint(int)` 只会往"当前段"上加减，
                    // 而两边的"当前段"（CurrentHealthBarIndex）不一定一样 —— 一个总数写回去就会
                    // 落到错误的段上（用户：「改了左边的血，另一台显示右边血条被改」）。
                    // 段顺序就是 healthSections 的顺序，接收端按索引一对一写。
                    // 拿不到分段（极少数情况）才退回旧版单值 `编号:血/上限`，保证老报文能互相解析。
                    string hpText;
                    var sections = HealthSectionsOf(e);
                    if (sections != null && sections.Count > 0)
                    {
                        var seg = new List<string>(sections.Count);
                        for (int i = 0; i < sections.Count; i++)
                            seg.Add(SectionValue(sections[i]).ToString());
                        hpText = string.Join(",", seg.ToArray());
                    }
                    else
                    {
                        hpText = Convert.ToInt32(_getHp.Invoke(e, null)).ToString();
                    }

                    // `编号:血(或段1,段2…)/上限|意图签名|状态签名`
                    // 状态签名 = 怪身上的特殊状态（易伤、中毒、灼烧…）名字与数值。
                    // 用户 m07191 说的"改了百科里易伤的判定概率，别人那边的判定也该跟着变"，
                    // 落到的就是这个东西 —— 它是共享对象（怪）身上的一份数据，
                    // 谁改的、什么时候改的都无所谓，只要两端一样就行。
                    parts.Add(id + ":" + hpText + "/" + max + "|" + IntentSig(e) + "|" + StateSig(e));
                    count++;
                }
                catch { }
            }
            if (parts.Count == 0) return "";
            parts.Sort(StringComparer.Ordinal);
            return string.Join(SepEnemy.ToString(), parts.ToArray());
        }

        // ── 推送 ────────────────────────────────────────────────────

        /// <summary>
        /// 快照的**比较键**：把每帧都在变的运行时噪声抹掉，只看"真的变了没有"。
        ///
        /// 现在只抹一格：意图签名最后一格的 `_timerCount`（`EnemyIntentionBase._timerCount`，
        /// 是个按毫秒涨的内部计时）。它是**演出用的**，不影响任何判定，但对"要不要广播"来说
        /// 它让整条签名永远不相等 —— 实测房主的 `广播敌人状态` 每 0.25 秒一条、永不停止，
        /// 于是客人本机打出的伤害会被 0.25 秒一次的绝对值覆盖回去（用户报的"血量回归"就是这个）。
        ///
        /// 报文本身照发（带上计时，客人那边的倒计时演出才顺），只在**比较**时抹掉。
        /// </summary>
        internal static string SnapshotKey(string snap)
        {
            if (string.IsNullOrEmpty(snap)) return "";

            var items = snap.Split(SepEnemy);
            for (int i = 0; i < items.Length; i++)
            {
                // 每一块是 `编号:血/上限|意图签名|状态签名`
                int bar = items[i].IndexOf('|');
                if (bar < 0) continue;
                int bar2 = items[i].IndexOf('|', bar + 1);
                if (bar2 < 0) continue;

                string head = items[i].Substring(0, bar + 1);
                string intents = items[i].Substring(bar + 1, bar2 - bar - 1);
                string states = items[i].Substring(bar2);

                var parts = intents.Split(SepIntent);
                for (int k = 0; k < parts.Length; k++)
                {
                    var f = parts[k].Split(SepField);
                    if (f.Length >= 4) f[f.Length - 1] = "";   // 最后一格 = LiveTimer(_timerCount)
                    parts[k] = string.Join(SepField.ToString(), f);
                }
                items[i] = head + string.Join(SepIntent.ToString(), parts) + states;
            }
            return string.Join(SepEnemy.ToString(), items);
        }

        /// <summary>把"下一次 Tick 一定要广播"标出来（采纳了同伴的战果之后用）。</summary>
        internal static void InvalidateLastSent() => _lastSent = "";

        // 用户 m10898（本轮要求）：**删掉"每 2 秒补发一包"的定时重发**。
        // 那一版是为了让"丢了一包就永远不同步"自愈，但代价是它每 2 秒用一份旧快照
        // 把玩家刚用骰子改过的怪血覆盖回去 —— 两个机制在抢同一份数值。
        // 现在改成「事件 + 回执 + 不符重发」：只有**当前战斗节点的人数变了**（以及开战那一刻的
        // 首次计算）才由房主制定并广播一次难度包，客人应用后回一条指纹回执，房主比对：
        // 对得上就广播一条确认收尾，对不上就重发同一轮（最多 3 次）。
        // 丢包不再靠定时补发来兜，靠的是"没有回执就等下一次人数变化再算新一轮"。

        /// <summary>上一次打"同伴状态与本机一致"的时间（限流用）。</summary>
        private static float _lastConsistentLog;

        /// <summary>
        /// 最近一次照着同伴广播写进本机的时间（`CoopClock.Seconds`，秒）。
        /// "战果上报"据此判断：这段变化是房主广播下来的，不是我弄出来的，别再原样说回去。
        /// </summary>
        internal static double LastRemoteApplyAt;

        /// <summary>
        /// 这一只怪的血量上限，上一次由同伴报文带过来是多少（没收到过返回 0）。
        /// 客人上报战果时用它把上限换成房主的口径，免得把组队难度的放大改回原样。
        /// </summary>
        internal static int RemoteMaxOf(int enemyId)
        {
            int v;
            return _remoteMax.TryGetValue(enemyId, out v) ? v : 0;
        }

        /// <summary>每 0.25 秒看一次；血量变了就广播。变了才发，是为了别把带宽耗在空转上。</summary>
        internal static void Tick()
        {
            if (!Ready) return;
            if (_applying) return;

            // 进战前队友已经先打了的设值：本地敌人一生成就回放（必须赶在下面的全量广播之前）。
            ReplayPendingHpOps();

            float now = (float)CoopClock.Seconds;
            ScaleClientPump(now);   // 客人：收到难度包时本机还没怪 → 等怪刷出来再应用、再回执
            if (now < _nextPush) return;
            // 0.25 秒一轮：怪挨打是"一下一下"的，拖到 1.5 秒会明显看到血条追不上。
            // 参照 STS2 的做法（Godot 的 MultiplayerSynchronizer 就是 0.1 秒级的**变化量**复制），
            // 但这边仍然只在快照真的变了才发，静止时零流量。
            _nextPush = now + 0.25f;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.Session == null) { ResetScaleBattle(); return; }

            // 客人侧先跑：房主心跳断了要自己把血缩回来（客人没有广播权，没人会来救它）。
            // 放在 PlayerCount 判断**之前** —— Steam 传输层的 PlayerCount 是真的会掉到 1 的，
            // 一掉就走进下面那个分支直接 return，这个泵就永远跑不到了。
            GuestHostLinkPump(now);

            // **人少了也要把血退回去**（用户 m06210：「战斗的时候，如果掉线了，怪物血量要做
            // 及时的百分比调整」）。这里以前是 `PlayerCount < 2 → return`：最后一个队友一断，
            // 整个 Tick 直接返回，下面的 RescaleOnRosterChange 压根不执行，怪就永远停在 ×2 上
            // （实测 B 侧 04:23:31 应用了 `/40` 的难度包，04:24:06 房主超时断开，之后四分钟
            // 一直背着 ×2 打，日志里一行折算都没有）。
            // 现在：掉到 1 人时**照样折算**，只是没人可广播了（不 Send、不清轮次以外的东西）。
            if (rt.Session.PlayerCount < 2)
            {
                if (rt.IsHost && AnyEnemy && CanScale)
                {
                    // 这几次写入不是玩家操作：别让它触发血量设置事件（没人收，也不该回灌）
                    SuppressHpEvents(true);
                    try { RescaleOnRosterChange(); }
                    finally { SuppressHpEvents(false); }
                }
                ResetScaleBattle();
                return;
            }

            // **血量和意图仍然只有房主广播**（用户 m10798："修改的血量匹配不上，而是做了差值"）。
            // 之前两端都发整包：我收到他的绝对值、他又收到我的，两边互相覆盖，屏幕上就是各显示各的。
            //
            // 但**特殊状态**不是这一个规矩（用户 m10990：「如果是客机对怪物施加了状态，那么应该
            // 发送信息给房主，没问题，房主就广播给所有人同步」）：
            //   客人本地给怪上了易伤/中毒 → 把"编号:状态签名"单独报上去（只带状态，不带血和意图）
            //   → 房主照着写进自己的怪 → 房主下一轮 Tick 的签名变了 → 正常广播全量给所有人
            // 这样客人施加的状态不会在房主下一次广播时被抹掉，而"谁是权威"仍然是房主（不出现两端互相覆盖）。
            if (!rt.IsHost)
            {
                // 客人的状态改动**不在这里轮询**：写入那一刻由 Install() 挂上的
                // `SetSpecialStateToCertainNumber` / `ReduceSpecialState` 后置直接上报（用户 m05703）。
                return;
            }

            // 我这边没有怪（在跑地图 / 篝火 / 商店）→ 什么都不发。
            // 不然"我上一场战斗的怪"会一直被推给队友，他的怪血条会乱跳。
            if (!AnyEnemy)
            {
                _lastSent = ""; _pendingKey = ""; _pendingSnap = ""; _lastBattleSeats = "";
                ResetScaleBattle(); return;
            }

            // 新队友进入同一场战斗时，他错过的是加入前已经发生的全量/伤害；
            // 主机这边的敌人状态签名没变，旧的 `_lastSent` 会阻止再发一次全量，
            // 于是他停在满血。座位集合一变就强制重发当前全量，状态驱动、不等时间。
            try
            {
                var seats = BattleScope.InBattleSeats();
                var seatSig = new System.Text.StringBuilder();
                foreach (var s in seats)
                {
                    if (seatSig.Length > 0) seatSig.Append(',');
                    seatSig.Append(s);
                }
                string sig = seatSig.ToString();
                if (sig != _lastBattleSeats)
                {
                    _lastBattleSeats = sig;
                    _lastSent = "";
                    _pendingKey = "";
                    DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 同场座位变化（" + sig + "）→ 下一轮重发敌人全量");
                }
            }
            catch { }

            // 出牌/远端伤害结算中不要读全量快照：此刻主机可能还没应用即将到来的伤害，
            // 先发一份旧血量会把客机刚刚算好的新血量覆盖回去（实测固定少 4 血）。
            // 等命令空闲后的下一轮 Tick 再发，此时快照包含所有已结算的伤害。
            if (CmdBusy() || CommandSync.ApplyingRemote) return;

            int count;
            // 房主自己的自动缩放会写各段血（SetMaxHpOf / FillSections → SetNumberRegular），
            // 那不是"玩家改了血"，别让它触发血量设置事件；难度包自己会带这套绝对值过去。
            SuppressHpEvents(true);
            try
            {
                ScaleNewEnemies();
                RescaleOnRosterChange();   // 打着打着有人掉线 / 有人加进来 → 按比例折算血量
            }
            finally
            {
                SuppressHpEvents(false);
            }
            // 本节点人数 / 敌人集合变了才发难度包（用户要求的"事件驱动"，不是定时）
            ScaleEventTick(now);

            string snap = Snapshot(out count);
            if (snap.Length == 0) { _lastSent = ""; _pendingKey = ""; _pendingSnap = ""; return; }
            // 比较的是"键"（抹掉了每帧都在变的演出计时），不是报文本身 —— 见 SnapshotKey 注释
            string key = SnapshotKey(snap);
            if (key == _lastSent) { _pendingKey = ""; return; }
            // 连续两次轮询仍是同一个状态才发：主机可能在两次 Tick 之间刚应用了一笔远端伤害，
            // 第一次读到的 18 会在下一轮变成 14；先发 18 会把客机已经算过的 14 覆盖回去。
            // 这是状态稳定条件，不是固定超时；变化持续多久就等多久。
            if (!string.Equals(key, _pendingKey, StringComparison.Ordinal))
            {
                _pendingKey = key;
                _pendingSnap = snap;
                return;
            }
            _pendingKey = "";
            _pendingSnap = "";

            _lastSent = key;
            var act = new EnemyStateAction
            {
                Text = snap,
                Count = count,
                FromPeer = DiceCoopPlugin.LocalPeerIndex
            };
            ResolutionTrace.NoteHostSnapshot(act);
            Sync.Send(act);
            Sent++;
            DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 广播敌人状态：" + snap);
        }

        // ── 组队难度：事件 + 回执 + 不符重发（用户 m10898） ───────────────
        //
        // 报文：房主 --EnemyScaleAction(BattleNode, Mult, Payload=指纹, Round)--> 客人
        //       客人 --EnemyScaleAckAction(BattleNode, Fingerprint, Round)-------> 房主
        //       房主 --EnemyScaleAction(Round = -N, Confirmed = true)------------> 客人（确认收尾）
        // 触发只有两种：①当前战斗节点的玩家集合变了；②开战那一刻的首次计算（含同节点下一场战斗）。
        // 没有定时补发；没有回执就等下一次人数变化再算新一轮。

        /// <summary>同一轮回执不符时最多重发的次数（用户要求 3 次，之后打告警并停）。</summary>
        private const int ScaleMaxRetry = 3;

        /// <summary>人数检查的节流（秒）。0.5 秒足够了：走路进节点的间隔远大于这个。</summary>
        private const float ScaleCheckInterval = 0.5f;

        /// <summary>难度包一直应用不上（本机没怪）时的等待上限（秒）。</summary>
        private const float ScaleApplyWait = 8f;

        // ── 房主侧 ──
        /// <summary>已经发出的最大轮次。</summary>
        private static int _scaleRound;
        /// <summary>正在等回执的轮次；0 = 没有在等（<b>没回执就不重发</b>，等下一次人数变化）。</summary>
        private static int _scalePendingRound;
        /// <summary>那一轮发出去的指纹，同时也是报文正文（`编号:段…/上限`）。</summary>
        private static string _scalePendingFp = "";
        private static int _scalePendingMult = 1;
        private static int _scalePendingNode = -1;
        private static int _scalePendingCount;
        /// <summary>本轮已经重发了几次（指纹不符才加）。</summary>
        private static int _scaleRetry;
        /// <summary>最近一次被客人确认过的轮次（诊断用）。</summary>
        private static int _scaleConfirmedRound;

        // ── 触发检测 ──
        /// <summary>当前正在统计的战斗节点（-1 = 还没统计）。</summary>
        private static int _scaleBattleNode = -1;
        /// <summary>上一次统计到的本节点人数（-1 = 还没统计）。</summary>
        private static int _scaleLastPeople = -1;
        /// <summary>上一次看到的敌人编号集合（同一节点打第二场 = 变了）。</summary>
        private static string _scaleLastEnemies = "";
        private static float _scaleNextCheck;

        // ── 客人侧 ──
        private static int _scaleAppliedRound;
        private static int _scaleAppliedNode = -1;
        /// <summary>收到了但本机还没有对应的怪：先存着，等怪刷出来再应用 + 回执。</summary>
        private static EnemyScaleAction _scalePendingApply;
        private static float _scalePendingSince;
        /// <summary>"不是我的节点，忽略了"这条日志上次报的是哪个节点（限流用）。</summary>
        private static int _scaleForeignNode = -2;

        /// <summary>离开战斗 / 人数回到 1：清掉触发状态，下一场重新算。</summary>
        private static void ResetScaleBattle()
        {
            _scaleBattleNode = -1;
            _scaleLastPeople = -1;
            _scaleLastEnemies = "";
            _scalePendingRound = 0;
            _scaleRetry = 0;
        }

        /// <summary>报文里那部分分隔符在日志里是看不见的控制字符，换成可读的。</summary>
        private static string Readable(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace(SepEnemy, ';');
        }

        /// <summary>
        /// 难度包的**指纹**：`编号:段1,段2/上限`，按 `Ordinal` 排序后用 `SepEnemy` 拼起来。
        /// 房主发出去的是它，客人应用完再算一遍回执的也是它 —— 两边同一套格式才能比。
        /// </summary>
        private static string ScaleFingerprint(out int count)
        {
            count = 0;
            var list = All();
            if (list == null || list.Count == 0) return "";

            var parts = new List<string>(list.Count);
            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    int id = Convert.ToInt32(_getId.Invoke(e, null));
                    var sections = HealthSectionsOf(e);
                    // 回执只比**上限**（放大结果），不比当前血量 —— 见 `JoinSectionCaps` 的注释
                    string segs = (sections != null && sections.Count > 0) ? JoinSectionCaps(sections) : "";
                    if (segs.Length == 0 && _getHp != null)
                        segs = Convert.ToInt32(_getHp.Invoke(e, null)).ToString();
                    parts.Add(id + ":" + segs + "/" + MaxHpOf(e));
                    count++;
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][难度] 算指纹时读不到怪：" + ex.Message);
                }
            }
            if (parts.Count == 0) { count = 0; return ""; }
            parts.Sort(StringComparer.Ordinal);
            return string.Join(SepEnemy.ToString(), parts.ToArray());
        }

        /// <summary>敌人编号集合（排序后逗号拼接），只用来判断"是不是换了一批怪"。</summary>
        private static string ScaleEnemyIds(out int count)
        {
            count = 0;
            var list = All();
            if (list == null || list.Count == 0) return "";
            var ids = new List<int>(list.Count);
            foreach (var e in list)
            {
                if (e == null) continue;
                try { ids.Add(Convert.ToInt32(_getId.Invoke(e, null))); }
                catch { }
            }
            if (ids.Count == 0) return "";
            ids.Sort();
            count = ids.Count;
            return string.Join(",", ids.ConvertAll(v => v.ToString()).ToArray());
        }

        /// <summary>
        /// 这一场按几个人算难度：**房间里的人数**，不是"当前这个节点上站着几个人"。
        ///
        /// ★ 用户 m02884 实测：怪的血本来是对的（2 人份），但队友只是**在别的节点**，
        ///   `PlayersHere()` 就数出 1 ⇒ 每进一场新战斗都把血折回 1 人份。
        ///   我们的地图是"各走各的"，队友几乎永远不在同一个节点 —— 用"站在这儿的几个人"
        ///   当难度人数，等于让所有战斗都按单人算。口径改回"房间里的人数"（有人进 / 有人走才重算）。
        /// </summary>
        private static int DifficultyPeople()
        {
            int here = BattleScope.PlayersHere();
            // 用户最新口径：难度按**同一节点/同一场**的人头算。地图允许各走各的，
            // 两个人在不同节点时，各自那场应当是 1 人难度，而不是整房 ×2。
            return here < 1 ? 1 : here;
        }

        /// <summary>
        /// 房主每 0.5 秒看一次：**当前战斗节点的玩家集合**变了（或者换了战斗 / 换了节点）才发难度包。
        /// 这里只做"发现事件"，真正的倍数折算已经在 ScaleNewEnemies / RescaleOnRosterChange 里做完了，
        /// 所以发出去的是折算**之后**的绝对值。
        /// </summary>
        private static void ScaleEventTick(float now)
        {
            if (now < _scaleNextCheck) return;
            _scaleNextCheck = now + ScaleCheckInterval;

            int enemyCount;
            string fp = ScaleFingerprint(out enemyCount);
            string ids = ScaleEnemyIds(out enemyCount);
            if (fp.Length == 0 || ids.Length == 0) { ResetScaleBattle(); return; }

            int node = PresenceSync.LocalNodeIndex();
            if (node < 0) { ResetScaleBattle(); return; }

            int people = DifficultyPeople();
            if (people < 1) people = 1;
            // 房主独处一场战斗（本节点只有 1 人）时，这一场是独立的单人战斗：
            // 不发难度包、不让客机（可能在另一条路）套用，也不等对方的回执。
            if (people <= 1)
            {
                _scaleBattleNode = node;
                _scaleLastPeople = people;
                _scaleLastEnemies = ids;
                _scalePendingRound = 0;
                _scaleRetry = 0;
                return;
            }
            int roomMult = RoomSettings.EnemyHpMultiplier;
            if (roomMult < 1) roomMult = 1;
            int factor = people * roomMult;
            if (factor < 1) factor = 1;

            bool newBattle = node != _scaleBattleNode;
            bool peopleChanged = people != _scaleLastPeople;
            bool enemiesChanged = !string.Equals(ids, _scaleLastEnemies, StringComparison.Ordinal);
            if (!newBattle && !peopleChanged && !enemiesChanged) return;

            int prevPeople = _scaleLastPeople;
            _scaleBattleNode = node;
            _scaleLastPeople = people;
            _scaleLastEnemies = ids;

            // 换节点 / 换一批怪 = 新的一场，轮次重新起；同一场里人数变了 = 同一场算新一轮。
            _scaleRound++;
            _scalePendingRound = _scaleRound;
            _scalePendingFp = fp;
            _scalePendingMult = factor;
            _scalePendingNode = node;
            _scalePendingCount = enemyCount;
            _scaleRetry = 0;

            Sync.Send(new EnemyScaleAction
            {
                BattleNode = node,
                Mult = factor,
                Payload = fp,
                Round = _scaleRound,
                FromPeer = DiceCoopPlugin.LocalPeerIndex,
            });

            string peopleText = prevPeople < 0
                ? (newBattle ? "首次(" + people + ")" : people.ToString())
                : prevPeople + "→" + people;
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][难度] 节点人数 " + peopleText + "，计算倍数 " + factor
                + "，广播第 " + _scaleRound + " 轮（怪 " + enemyCount + " 只）指纹=" + Readable(fp));
        }

        /// <summary>
        /// 客人收到难度包：校验节点 → 逐怪设上限、写各段当前值（内含 Clamp）→ 刷新血条 →
        /// 回一条"我这边应用后的指纹"。房主自己发的那一条在本地回声里被丢掉。
        /// </summary>
        internal static ExecuteOutcome ApplyScale(EnemyScaleAction act)
        {
            if (!Ready) return ExecuteOutcome.Discarded;
            if (act == null || string.IsNullOrEmpty(act.Payload)) return ExecuteOutcome.Discarded;

            // Sync.Send 会先在本地执行一遍：房主自己发的那条在这里原样丢掉（数值本来就是它算的）
            if (act.FromPeer == DiceCoopPlugin.LocalPeerIndex) return ExecuteOutcome.Discarded;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return ExecuteOutcome.Discarded;

            // Round < 0 = 房主比对完回执的"确认"；收到就收尾，不再回执（否则会套娃）。
            if (act.Confirmed || act.Round < 0)
            {
                int done = act.Round < 0 ? -act.Round : act.Round;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][难度] 房主确认第 " + done + " 轮难度包：本机已应用第 " + _scaleAppliedRound
                    + " 轮（节点 " + _scaleAppliedNode + "），同步收尾");
                return ExecuteOutcome.Applied;
            }

            // 难度包只由房主制定：房主不应用别人的
            if (rt.IsHost) return ExecuteOutcome.Discarded;

            int myNode = PresenceSync.LocalNodeIndex();
            bool localInBattle;
            try { localInBattle = All() != null && All().Count > 0; } catch { localInBattle = false; }
            if (myNode >= 0 && act.BattleNode != myNode && localInBattle)
            {
                // 我已经在**另一场**战斗里：这份包是房主在他那场算的，与我无关，绝不套用。
                if (_scaleForeignNode != act.BattleNode)
                {
                    _scaleForeignNode = act.BattleNode;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][难度] 忽略房主第 " + act.Round + " 轮难度包（它算的是节点 "
                        + PresenceSync.Describe(act.BattleNode) + "，我在另一场战斗 "
                        + PresenceSync.Describe(myNode) + "）");
                }
                return ExecuteOutcome.Discarded;
            }
            if (myNode < 0 || act.BattleNode != myNode)
            {
                // 节点号对不上 ≠ 这一包不是给我的：客机这边"我在哪"偶尔会晚一拍更新
                // （换图/传送后 `GetCurrentMapNode` 还没换过来）。所以先用**怪的身份**做二次确认：
                // 同一张图、同一条磁带，战斗内编号是同一套；包里每只怪我都能按编号找到 → 就是眼前这场。
                // 本机一只怪都还没有（进战斗比房主晚一拍）：这时候不是"对不上"，是"还核对不了"。
                // 压着等怪刷出来，等 ScaleClientPump 再按编号核对一次。
                var localEnemies = All();
                if (localEnemies == null || localEnemies.Count == 0)
                {
                    _scalePendingApply = act;
                    _scalePendingSince = (float)CoopClock.Seconds;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][难度] 节点号还没对齐、本机也还没有怪 → 房主第 " + act.Round
                        + " 轮难度包先压着，等怪刷出来再按编号核对");
                    try { StatePusher.MarkDirty(StatePusher.KeyPresence); } catch { }
                    return ExecuteOutcome.Discarded;
                }

                int matched, total;
                if (PayloadMatchesLocal(act.Payload, out matched, out total))
                {
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][难度] 节点号不一致（房主算的是 " + PresenceSync.Describe(act.BattleNode)
                        + "，我这边的位置是 " + (myNode < 0 ? "不在图上" : PresenceSync.Describe(myNode))
                        + "），但包里 " + total + " 只怪本机全都在 → 照常应用第 " + act.Round + " 轮");

                    // 位置这条同步滞后了：让 PresenceSync 下一次 Tick 补报一次我的真实位置
                    // （不是定时重试，也不是替玩家移动）。
                    try { StatePusher.MarkDirty(StatePusher.KeyPresence); } catch { }
                }
                else
                {
                    if (_scaleForeignNode != act.BattleNode)
                    {
                        _scaleForeignNode = act.BattleNode;
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][难度] 忽略房主第 " + act.Round + " 轮难度包（它算的是节点 "
                            + PresenceSync.Describe(act.BattleNode) + "，我在 "
                            + (myNode < 0 ? "不在图上" : PresenceSync.Describe(myNode))
                            + "；包里的怪本机只对上 " + matched + "/" + total + " 只）");
                    }
                    try { StatePusher.MarkDirty(StatePusher.KeyPresence); } catch { }
                    return ExecuteOutcome.Discarded;
                }
            }

            return ApplyScalePayload(act);
        }

        /// <summary>
        /// 难度包里的怪，我这台机器上是不是一只不缺（按战斗内唯一编号对）。
        /// 用来在"节点号不一致"时做二次确认：同一张图、同一条磁带，编号是同一套。
        /// </summary>
        private static bool PayloadMatchesLocal(string payload, out int matched, out int total)
        {
            matched = 0;
            total = 0;
            if (string.IsNullOrEmpty(payload)) return false;

            var list = All();
            if (list == null || list.Count == 0) return false;

            var index = new Dictionary<int, object>();
            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    int id = Convert.ToInt32(_getId.Invoke(e, null));
                    if (!index.ContainsKey(id)) index[id] = e;
                }
                catch { }
            }

            foreach (var chunk in payload.Split(SepEnemy))
            {
                if (chunk.Length == 0) continue;
                int colon = chunk.IndexOf(':');
                if (colon <= 0) continue;

                int id;
                if (!int.TryParse(chunk.Substring(0, colon), out id)) continue;

                total++;
                object e;
                if (index.TryGetValue(id, out e) && e != null) matched++;
            }

            return total > 0 && matched == total;
        }

        /// <summary>把难度包正文按绝对值写进本机（含 Clamp 越界保护），成功后回执。</summary>
        private static ExecuteOutcome ApplyScalePayload(EnemyScaleAction act)
        {
            var list = All();
            if (list == null || list.Count == 0)
            {
                // 怪还没刷出来 / 已经清场：先存着，等怪出现再应用（ScaleClientPump），别回一个必然不符的指纹
                if (_scalePendingApply == null || _scalePendingApply.Round != act.Round)
                    _scalePendingSince = (float)CoopClock.Seconds;
                _scalePendingApply = act;
                DiceCoopPlugin.Log?.LogInfo("[Coop][难度] 本机还没有怪，房主第 " + act.Round + " 轮难度包先压着，等怪刷出来再应用");
                return ExecuteOutcome.Discarded;
            }

            var index = new Dictionary<int, object>();
            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    int id = Convert.ToInt32(_getId.Invoke(e, null));
                    if (!index.ContainsKey(id)) index[id] = e;
                }
                catch { }
            }

            int applied = 0;
            int missing = 0;
            // r39 诊断：难度缩放是 EncounterBaseline（开战准备）的显式入口，不是 OperationScope；
            // 也不把所有远端 Control HP 写入都当 Baseline —— 只在这个明确入口标记（只读诊断，不改变写入/广播行为）。
            int traceBaseline = ResolutionTrace.NoteBaselineBegin("EnemyScale", "round=" + act.Round + " node=" + act.BattleNode + " mult=" + act.Mult);
            _applying = true;
            // r40 同步修复：难度缩放写血段期间抑制 HP 事件，避免 OnNumberWritten 把缩放后的段值再广播成一次新的 EnemyHpSet。
            // 之前这里只设 _applying，而 OnNumberWritten 检查的是 HpEventsSuppressed，拦不住 → 产生二次广播。
            SuppressHpEvents(true);
            try
            {
                foreach (var chunk in act.Payload.Split(SepEnemy))
                {
                    if (chunk.Length == 0) continue;
                    int colon = chunk.IndexOf(':');
                    if (colon <= 0) continue;
                    int id;
                    if (!int.TryParse(chunk.Substring(0, colon), out id)) continue;
                    string rest = chunk.Substring(colon + 1);
                    int slash = rest.IndexOf('/');
                    if (slash <= 0) continue;
                    string hpText = rest.Substring(0, slash);
                    int want;
                    if (!int.TryParse(rest.Substring(slash + 1), out want)) continue;
                    if (hpText.Length == 0) continue;

                    object enemy;
                    if (!index.TryGetValue(id, out enemy) || enemy == null) { missing++; continue; }

                    // ① 先按房主的口径设上限（按比例重分配各段），再写各段当前值 —— 顺序不能反。
                    // ★ 第 17 轮修复：这里以前在改上限之后直接把 difficulty 包里的“当前值”写进各段，
                    //   而 `EnemyScaleAction.Payload` 实际装的是 **ScaleFingerprint = 各段上限**（见 JoinSectionCaps 注释：
                    //   "回执只比上限，不比当前血量"），根本没有带当前血量！
                    //   所以“写各段当前值”写进去的是满血上限：客人在战斗中收到一包难度更新，
                    //   被打掉的怪被瞬间奶满（日志实证：01:37:53.794 客机 怪1 段血 0,7,4,1 → 6,8,10,14（总 38/38））。
                    //   房主侧自己的做法是 SetMaxHpOf + ScaleSections（按旧当前值比例搬，见 ScaleNewEnemiesCore）。
                    //   这里改成同样的语义：记下本机当前各段，重设上限后按比例搬当前值，绝不用上限当当前值。
                    var sections = HealthSectionsOf(enemy);
                    if (sections == null || sections.Count == 0) { missing++; continue; }
                    int[] curBefore = SectionValuesOf(enemy);
                    int oldMax = MaxHpOf(enemy);
                    if (want > 0 && CanScale)
                    {
                        if (MaxHpOf(enemy) != want)
                        {
                            SetMaxHpOf(enemy, want);
                            _remoteMax[id] = want;   // 客人上报战果时按房主口径换算，别把组队难度改回去
                            ScaleSections(enemy, curBefore, oldMax, want);
                        }
                        else _remoteMax[id] = want;
                        SyncSectionFlags(enemy, sections);
                        RefreshHealthBar(enemy);
                    }
                    else
                    {
                        // 不能缩放（拿不到段上限等）：保留各段当前值不动，只刷新 UI。
                        SyncSectionFlags(enemy, sections);
                        RefreshHealthBar(enemy);
                    }
                    applied++;
                }
            }
            finally
            {
                SuppressHpEvents(false);
                _applying = false;
                ResolutionTrace.NoteBaselineEnd(traceBaseline, "apply_done");
            }

            if (missing > 0)
            {
                // 有怪对不上号：现在回执必然和房主不符，先不回执，等这一批怪刷齐了再试
                _scalePendingApply = act;
                if (_scalePendingSince <= 0f) _scalePendingSince = (float)CoopClock.Seconds;
                DiceCoopPlugin.Log?.LogInfo("[Coop][难度] 房主第 " + act.Round + " 轮难度包里有 " + missing + " 只怪本机还没见到，先不回执");
                return ExecuteOutcome.Discarded;
            }

            _scalePendingApply = null;
            _scalePendingSince = 0f;
            _scaleAppliedRound = act.Round;
            _scaleAppliedNode = act.BattleNode;

            // 房主刚推来一包 = 房主活着：清掉"掉线缩血"的待恢复状态（`_preShrinkFactor`），
            // 并用包里的倍数对齐本机记账 —— 客人侧 `_scaledFactor` 平时是 0（放大只有房主做），
            // 不在这儿记上的话，"房主掉线→缩回 ×1"那条路就没有比例基数，永远算不出缩多少。
            _preShrinkFactor = 0;
            _hostSilentSince = -1f;
            if (act.Mult > 0)
            {
                _scaledFactor = act.Mult;

                // ★ 2026-10-26（三人自检 AUDIT-3P 第 1 条）：**标记也要记上**。
                //   以前这里只写倍数、`ScaledAt` 是空的 —— 于是"房主掉线、本机接任"之后，
                //   `ScaleNewEnemies` 认为这些怪还没放过倍率，把**已经放大过的上限再乘一次**
                //   （3 人房掉一个：期望 2 人份，实际成 6 人份）。
                //   这一批怪的血量是照房主的值落好的，就该按 `act.Mult` 打上"已放过"标记。
                MarkScaledAll(act.Mult);
            }

            _lastSent = SnapshotKey(Snapshot(out _));
            // 这一批变化是房主算的，不是我弄的：盖掉时间戳，别让 CastResultSync 把它当成"我改了怪血"上报
            LastRemoteApplyAt = CoopClock.Seconds;

            int count;
            string fp = ScaleFingerprint(out count);
            Sync.Send(new EnemyScaleAckAction
            {
                BattleNode = act.BattleNode,
                Fingerprint = fp,
                Round = act.Round,
                FromPeer = DiceCoopPlugin.LocalPeerIndex,
            });

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][难度] 已应用房主第 " + act.Round + " 轮难度包：怪 " + applied + " 只，指纹=" + Readable(fp));
            return ExecuteOutcome.Applied;
        }

        /// <summary>客人侧：把"压着等怪"的难度包重试应用（不动网络，不产生新报文窗口）。</summary>
        private static void ScaleClientPump(float now)
        {
            var pending = _scalePendingApply;
            if (pending == null) return;
            if (now < _nextScaleApply) return;
            _nextScaleApply = now + 0.5f;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.IsHost) { _scalePendingApply = null; return; }

            // 压着期间我可能已经进到别的战斗：先核对节点，对不上直接丢掉这份旧包。
            int myNode = PresenceSync.LocalNodeIndex();
            if (myNode >= 0 && pending.BattleNode != myNode)
            {
                bool mine = false;
                try { var ls = All(); mine = ls != null && ls.Count > 0; } catch { }
                if (mine)
                {
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][难度] 丢掉等怪期间过期的难度包（房主算的是节点 "
                        + PresenceSync.Describe(pending.BattleNode) + "，我现在在 "
                        + PresenceSync.Describe(myNode) + "）");
                    _scalePendingApply = null;
                    _scalePendingSince = 0f;
                    return;
                }
            }

            if (_scalePendingSince > 0f && now - _scalePendingSince > ScaleApplyWait)
            {
                _scalePendingApply = null;
                _scalePendingSince = 0f;
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][难度] 房主第 " + pending.Round + " 轮难度包等了 " + ScaleApplyWait.ToString("0")
                    + " 秒本机也没见到对应的怪，放弃（下一次节点人数变化会重新算）");
                return;
            }

            ApplyScalePayload(pending);
        }

        private static float _nextScaleApply;

        /// <summary>
        /// 房主收到客人的回执：指纹对得上 → 广播一条确认收尾；对不上 → 重发同一轮（最多 3 次）。
        /// **没有回执就不重发** —— 等下一次节点人数变化再算新一轮。
        /// </summary>
        internal static ExecuteOutcome ApplyScaleAck(EnemyScaleAckAction act)
        {
            if (!Ready) return ExecuteOutcome.Discarded;
            if (act == null) return ExecuteOutcome.Discarded;
            if (act.FromPeer == DiceCoopPlugin.LocalPeerIndex) return ExecuteOutcome.Discarded;   // 本地回声

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || !rt.IsHost) return ExecuteOutcome.Discarded;

            if (_scalePendingRound <= 0)
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][难度] P" + act.FromPeer + " 的第 " + act.Round + " 轮回执：现在没有在等的轮次（上一次确认的是第 "
                    + _scaleConfirmedRound + " 轮），忽略");
                return ExecuteOutcome.Discarded;
            }
            if (act.Round != _scalePendingRound)
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][难度] P" + act.FromPeer + " 的第 " + act.Round + " 轮回执已过期（正在等第 " + _scalePendingRound + " 轮），忽略");
                return ExecuteOutcome.Discarded;
            }

            if (string.Equals(act.Fingerprint, _scalePendingFp, StringComparison.Ordinal))
            {
                _scaleConfirmedRound = _scalePendingRound;
                int round = _scalePendingRound;
                int node = _scalePendingNode;
                int mult = _scalePendingMult;
                _scalePendingRound = 0;
                _scaleRetry = 0;

                // 确认收尾：复用同一个报文，Round 取负数 + Confirmed，不新开通道
                Sync.Send(new EnemyScaleAction
                {
                    BattleNode = node,
                    Mult = mult,
                    Payload = _scalePendingFp,
                    Round = -round,
                    Confirmed = true,
                    FromPeer = DiceCoopPlugin.LocalPeerIndex,
                });
                DiceCoopPlugin.Log?.LogInfo("[Coop][难度] P" + act.FromPeer + " 回执对上了（第 " + round + " 轮），确认收尾");
                return ExecuteOutcome.Applied;
            }

            _scaleRetry++;
            if (_scaleRetry > ScaleMaxRetry)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][难度] P" + act.FromPeer + " 回执连续 " + ScaleMaxRetry + " 次不符，放弃（指纹差：本机="
                    + Readable(_scalePendingFp) + " 对端=" + Readable(act.Fingerprint) + "）");
                _scalePendingRound = 0;
                _scaleRetry = 0;
                return ExecuteOutcome.Discarded;
            }

            DiceCoopPlugin.Log?.LogWarning(
                "[Coop][难度] P" + act.FromPeer + " 第 " + _scalePendingRound + " 轮回执不符（第 " + _scaleRetry + " 次），重发同一轮（怪 "
                + _scalePendingCount + " 只）"
                + "（指纹差：本机=" + Readable(_scalePendingFp) + " 对端=" + Readable(act.Fingerprint) + "）");
            Sync.Send(new EnemyScaleAction
            {
                BattleNode = _scalePendingNode,
                Mult = _scalePendingMult,
                Payload = _scalePendingFp,   // 同一轮用同一份正文，Round 不变，客人一眼看得出是重发
                Round = _scalePendingRound,
                FromPeer = DiceCoopPlugin.LocalPeerIndex,
            });
            return ExecuteOutcome.Applied;
        }

        // ── 敌人血量「设置」事件：带序的强制赋值（用户 m10903 / m10905）──────────
        //
        // 用户原话：「骰子修改的数据，不管是至尊骰还是骰子卡牌，都是强制修改，那么这个数据
        // 传输来传输去，都是会彼此覆盖的……重点在于执行顺序，谁先操作的，和远程本地有什么关系？」
        //
        // 所以这里**没有**"这是远端写进来的"标记，也**没有**"本地改动才上报"的过滤。只有两件事：
        //   ① 写入的那一刻，把 `(敌, 段, 新值, OrderKey)` 发出去（谁写的都发，房主客人都一样）；
        //   ② 收到的一端**只应用比本机这只怪已经应用过的 `OrderKey` 更新的**，旧序一律丢。
        // 同一笔赋值应用两次结果一样（设成 3 两次还是 3）—— 幂等，所以不需要回执、不需要重试。
        // 唯一要保证的是"谁先谁后"：`OrderKey` 单调递增，两端按同一个数比大小 → 收敛到同一个值。

        /// <summary>>0：这些写入是房主自动缩放算出来的，不是玩家的一次操作（难度包会带过去）。</summary>
        private static int _hpSuppress;

        /// <summary>本机发出的最后一个序（保证本机单调，见 <see cref="NextHpOrderKey"/>）。</summary>
        private static long _lastHpOrderKey;

        /// <summary>「敌:段」→ 本机已知的血量值。同一个数重复写不算新事实，不发。</summary>
        private static readonly Dictionary<string, int> _hpSeen = new Dictionary<string, int>();

        /// <summary>
        /// 「怪:段」→ 本机这一段**已经应用过**的最新 `OrderKey`（比它旧的一律不应用）。
        ///
        /// ★ 2026-10-26（三人自检 AUDIT-3P 第 2 条）：键以前只到"怪"、不到"段"。
        ///   两个人几乎同时改同一只怪的不同段时，后到的那条序更大，会把自己那段写对，
        ///   同时把对方**已经落好的那一段**挡在门外（`act.OrderKey <= applied` 直接丢弃）——
        ///   于是那只怪少掉一段血，而且两台机器少的可能还不是同一段。
        ///   现在按段记账：`EnemyId + ":" + Section`（整只怪的血量记为段 `-1`）。
        /// </summary>
        private static readonly Dictionary<string, long> _hpOrder = new Dictionary<string, long>();

        private static int _hpOrderDropLogged;
        private static int _hpEmitCount;
        private static float _lastHpSetMissAt = -1f;
        private static float _lastHpSetForeignAt = -1f;

        /// <summary>
        /// 「队友已经先开打、我还在走进同一个节点」窗口里先到的敌人血量变更 —— 设值与伤害变化量都算。
        /// r21/r22 实测：B 先开打，22:12:00.005 设值 23/30 先到，A 还没生成敌人 → 被当“另一场战斗”丢掉
        /// → A 以满血开战，和 B 固定差 7 血。r23 又证明只接绝对值不够：伤害窗口里发的是
        /// EnemyHpDeltaAction（变化量），A 没进战时同样会丢（@#155：300 vs 292）。
        /// 正常联机里两人本来就不会同时进战，这个窗口必须按“到达顺序”完整重放，而不是丢。
        /// </summary>
        private sealed class PendingHpOp
        {
            public bool IsDelta;
            public EnemyHpSetAction Set;
            public EnemyHpDeltaAction Delta;
            public int Node;
            public int FromPeer;
            public long Seq;      // 到达顺序（网络层已按权威动作序投递，保持这个顺序即可正确交错设值/变化量）
            public float At;
        }
        private static readonly List<PendingHpOp> _pendingHpOps = new List<PendingHpOp>();
        private static long _pendingHpSeq;
        private static bool _replayingPending;
        private static float _lastPendingHpLogAt = -1f;

        private static void BufferPendingHpOp(bool isDelta, EnemyHpSetAction set, EnemyHpDeltaAction delta, int node, int fromPeer)
        {
            float now = (float)CoopClock.Seconds;
            try { _pendingHpOps.RemoveAll(p => p.Node != node || now - p.At > 60f); } catch { }
            if (_pendingHpOps.Count >= 256) _pendingHpOps.RemoveAt(0);
            _pendingHpOps.Add(new PendingHpOp
            {
                IsDelta = isDelta, Set = set, Delta = delta, Node = node, FromPeer = fromPeer,
                Seq = ++_pendingHpSeq, At = now
            });
            if (_lastPendingHpLogAt < 0f || now - _lastPendingHpLogAt > 5f)
            {
                _lastPendingHpLogAt = now;
                int id = isDelta ? delta.EnemyId : set.EnemyId;
                int sec = isDelta ? delta.Section : set.Section;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][敌人] P" + fromPeer + (isDelta ? " 的伤害变化先到" : " 的血量设置先到") +
                    "、本机还没进战（同节点 " + node + "）→ 暂存怪 " + id +
                    (sec < 0 ? " 总血量" : " 第 " + (sec + 1) + " 段") +
                    (isDelta ? (" Δ" + delta.Delta) : (" = " + set.Value)) + "，敌人生成后按序回放");
            }
        }

        private static void ReplayPendingHpOps()
        {
            if (_replayingPending || _pendingHpOps.Count == 0) return;
            if (!AnyEnemy) return;                       // 本地敌人还没生成：继续等
            int node = -1;
            try { node = PresenceSync.LocalNodeIndex(); } catch { }
            if (node < 0) return;
            float now = (float)CoopClock.Seconds;
            var ops = new List<PendingHpOp>(_pendingHpOps);
            ops.Sort((a, b) => a.Seq.CompareTo(b.Seq));
            _pendingHpOps.Clear();
            _replayingPending = true;
            try
            {
                foreach (var p in ops)
                {
                    if (p.Node != node || now - p.At > 60f) continue;
                    var st = PlayerStateSync.StateOf(p.FromPeer);
                    if (st == null || (st.NodeIndex != node && st.BattleId != node)) continue;
                    if (!AnyEnemy) break;
                    var outcome = p.IsDelta ? ApplyHpDelta(p.Delta) : ApplyHpSet(p.Set);
                    if (outcome == ExecuteOutcome.Discarded) continue;
                    DiceCoopPlugin.Log?.LogInfo(p.IsDelta
                        ? "[Coop][敌人] 回放暂存的伤害变化：P" + p.FromPeer + " 怪 " + p.Delta.EnemyId +
                          " 第 " + (p.Delta.Section + 1) + " 段 Δ" + p.Delta.Delta + "（节点 " + node + "，进战前已暂存）"
                        : "[Coop][敌人] 回放暂存的血量设置：P" + p.FromPeer + " 怪 " + p.Set.EnemyId +
                          (p.Set.Section < 0 ? " 总血量" : " 第 " + (p.Set.Section + 1) + " 段") + " = " + p.Set.Value +
                          "（序 " + p.Set.OrderKey + "，节点 " + node + "，进战前已暂存）");
                }
            }
            finally { _replayingPending = false; }
        }

        /// <summary>Core 在采逐动作校验和之前调用：把还没回放的进战前 HP 操作先全部落完（r29 @#282）。</summary>
        internal static void FlushPendingHpOpsForSample()
        {
            try
            {
                if (!_replayingPending && _pendingHpOps.Count > 0 && AnyEnemy) ReplayPendingHpOps();
            }
            catch { }
        }

        /// <summary>本地写血时是否不该往外发（只有房主自动缩放会置位）。</summary>
        internal static bool HpEventsSuppressed => _hpSuppress > 0;

        internal static void SuppressHpEvents(bool on)   // 也给 Sync2/DamageEvents 用
        {
            if (on) _hpSuppress++;
            else if (_hpSuppress > 0) _hpSuppress--;
        }

        /// <summary>
        /// 生成一条血量设置操作的**序**：`(毫秒时间戳 << 8) | 座位号`。
        ///
        /// · **为什么单调**：每次先取 `CommandSync.NowMs()`，再和"本机上一个序"取大：
        ///   `key = max(nowMs << 8 | seat, lastKey + 1)`。于是同一毫秒里连改三次数值，
        ///   序也是严格递增的（不会互相压平），本机的操作顺序被完整保留。
        /// · **为什么两端比得出同一个大小**：序是随报文走的绝对值，两端拿同一个 long 比，
        ///   不依赖本地时钟。同一毫秒且**不同**人改同一只怪时，低 8 位的座位号做确定裁决
        ///   （座位号大的赢），两端算出来的是同一个赢家，不会分叉。
        /// · 座位号是 0..255（`LocalPeerIndex`），所以 <<8 不会串位。
        /// </summary>
        internal static long NextHpOrderKey()
        {
            long ms = CommandSync.NowMs();
            long seat = DiceCoopPlugin.LocalPeerIndex & 0xFFL;
            long key = (ms << 8) | seat;
            if (key <= _lastHpOrderKey) key = _lastHpOrderKey + 1;
            _lastHpOrderKey = key;
            return key;
        }

        /// <summary>
        /// `RNumber.SetNumberRegular` 写完之后的入口（见 `EnemyHpSetSync` 的后置补丁）。
        /// 只有当这个 RNumber 真的是某只怪某一段血的显示值时，才算"玩家改了怪血"。
        /// </summary>
        internal static void OnNumberWritten(object rn)
        {
            if (rn == null) return;
            if (!Ready) return;
            if (HpEventsSuppressed) return;          // 房主自动缩放自己的写入，不是一次玩家操作
            // ★ 伤害窗口内**不发绝对值**：伤害只传"变化量"（`EnemyHpDeltaAction`）。
            //   否则同一次掉血会被发两遍（一遍变化量、一遍绝对值），对端就会多算一次。
            if (DamageEvents.InDamage) return;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.RosterCount <= 1) return;   // 单人局：没有别人要同步

            var list = All();
            if (list == null || list.Count == 0) return;

            foreach (var enemy in list)
            {
                if (enemy == null) continue;
                IList sections;
                try { sections = HealthSectionsOf(enemy); }
                catch { continue; }
                if (sections == null || sections.Count == 0) continue;

                for (int i = 0; i < sections.Count; i++)
                {
                    var sec = sections[i];
                    if (sec == null) continue;
                    object secRn;
                    try { secRn = SectionRn(sec); }
                    catch { continue; }
                    if (secRn == null || !ReferenceEquals(secRn, rn)) continue;

                    EmitHpSet(enemy, i, sec);
                    return;
                }
            }
        }

        /// <summary>把"本机把怪 id 第 i 段血设成 X"这一个事实发出去（值没变就不发）。</summary>
        private static void EmitHpSet(object enemy, int sectionIndex, object section)
        {
            int id, value;
            try
            {
                id = Convert.ToInt32(_getId.Invoke(enemy, null));
                value = Convert.ToInt32(_rnInt.Invoke(SectionRn(section), null));
            }
            catch { return; }

            string key = id + ":" + sectionIndex;
            int prev;
            if (_hpSeen.TryGetValue(key, out prev) && prev == value) return;   // 值没变：没有新事实

            long order = NextHpOrderKey();
            _hpSeen[key] = value;
            _hpOrder[key] = order;         // 本机已经是这个值了，比它旧的回声不用再应用（键到段）
            if (_hpSeen.Count > 512) _hpSeen.Clear();   // 换战斗后敌人编号是新的，别一直攒着

            // 2026-12-31 第 30 轮回退：HP 设值**不再走有序动作**。
            // r30 @#76-#78 实测：B 的伤害已在本地结算，回传为有序动作时被自回声过滤丢弃；
            // 期间 A 的骰子设值（EnemyHpSet）插入同一段 → A 算出 4−4=0，B 被设成 4，差 4 血并升级分叉。
            // 只定序 HP 报文却不定序“出牌结算”本身，会制造新的语义分叉。恢复走 Control（原通道）。
            // r37 诊断：HP 设值的事件生命周期（生成 → 发送）。只是记录，不改变发送时机/内容。lease 按 ID 配对。
            int hpLease = ResolutionTrace.NoteHpWriterOpen("set");
            try
            {
                int hpEvent = ResolutionTrace.NoteHpSetSent(id, sectionIndex, value);
                bool hpSent = Sync.Send(new EnemyHpSetAction
                {
                    EnemyId = id,
                    Section = sectionIndex,
                    Value = value,
                    OrderKey = order,
                    FromPeer = DiceCoopPlugin.LocalPeerIndex,
                });
                ResolutionTrace.NoteHpSent(hpEvent, hpSent);
            }
            finally { ResolutionTrace.NoteHpWriterClose(hpLease); }
            _hpEmitCount++;

            int cap = Math.Max(0, SectionMax(section));
            int total = MaxHpOf(enemy);
            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][敌人] 本机把怪 " + id + " 第 " + (sectionIndex + 1) + " 段血设成 " + value + "/" + cap +
                "（怪总 " + HealthSectionsSum(enemy) + "/" + total + "），广播设置指令，序=" + order);
        }

        // ══════════════════════════════════════════════════════════════════
        //  M1：伤害只传「变化量」，死亡由本地判
        //  设计见 docs\SYNC2-PLAN.md §4；起因见 docs\COOP-DESIGN-STS2.md §6.2
        // ══════════════════════════════════════════════════════════════════

        private static FieldInfo _fIsDead;        // Combat.Character.isDead（公开字段，IL 里是 ldfld）
        private static MethodInfo _checkDeath;    // CharacterEnemy.CheckDeath()（protected override）
        private static bool _deathRefsTried;

        /// <summary>把"死亡相关"的两个反射句柄备齐（一次）。失败不致命：退化成 hp != 0 判据。</summary>
        private static void EnsureDeathRefs()
        {
            if (_deathRefsTried) return;
            _deathRefsTried = true;
            try
            {
                // `_enemyType` 是 `Combat.Enemy.CharacterEnemy`；`isDead` 声明在基类
                // `Combat.Character` 上（IL 里是 `ldfld Combat.Character::isDead`），
                // 所以 GetField 要带 FlattenHierarchy 才拿得到。
                var enemyType = _enemyType;
                if (enemyType == null) return;

                const BindingFlags Flat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                          BindingFlags.FlattenHierarchy;
                _fIsDead = enemyType.GetField("isDead", Flat);
                _checkDeath = enemyType.GetMethod("CheckDeath",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][敌人] 死亡判据：isDead=" + (_fIsDead != null ? "OK" : "✘") +
                    "、CheckDeath=" + (_checkDeath != null ? "OK" : "✘"));
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 死亡判据解析失败：" + e.Message);
            }
        }

        /// <summary>这只怪的战斗内唯一编号（拿不到返回 -1）。</summary>
        internal static int BattleIdOf(object enemy)
        {
            if (enemy == null || _getId == null) return -1;
            try { return Convert.ToInt32(_getId.Invoke(enemy, null)); } catch { return -1; }
        }

        /// <summary>给"伤害窗口"用：把这只怪各段血抄成数组（下标 = 段号）。失败返回 null。</summary>
        internal static int[] SnapshotSections(object enemy)
        {
            var sections = HealthSectionsOf(enemy);
            if (sections == null) return null;
            var arr = new int[sections.Count];
            for (int i = 0; i < sections.Count; i++)
                arr[i] = sections[i] == null ? 0 : SectionValue(sections[i]);
            return arr;
        }

        /// <summary>按编号在当前场上找怪（找不到返回 null）。</summary>
        private static object EnemyById(int id)
        {
            var list = All();
            if (list == null) return null;
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null) continue;
                if (BattleIdOf(e) == id) return e;
            }
            return null;
        }

        /// <summary>
        /// 收到「怪 #id 第 i 段掉了 N 点」→ **本地做算术**：`cur − N`（夹到 `[0, 段上限]`）→ 写回
        /// → **总血 ≤ 0 就调游戏自己的 `CheckDeath()`**。
        ///
        /// 死亡、破防、收尾、奖励全部交给原版链路，我们只负责把数字算对。
        /// `Delta` 为负 = 回血（同一套算术，方向相反）。
        /// </summary>
        internal static ExecuteOutcome ApplyHpDelta(EnemyHpDeltaAction act)
        {
            if (act == null) return ExecuteOutcome.Discarded;
            return ApplyHpDeltaBatchArray(act.EnemyId, new[] { act.Section }, new[] { act.Delta }, act.Cause, act.FromPeer);
        }

        /// <summary>
        /// 一次伤害事件可能同时打掉同一只怪的多段血。发送端把这一组变化量作为**一条原子消息**
        /// （EnemyHpDeltaBatchAction，Kind 42，走 Control 通道 `Sync.Send`——r48 更正：不是有序动作）发出；
        /// 接收端在这里一次性应用所有段，**不再逐段拆开**（避免第一段先应用、校验和一边 5/40 一边 6/40，r28 @#54 实测）。
        /// 注意：Kind 42 不在 `IsValueKind` 白名单（仅 23/39 等），也不进 ActionLog，因此与全量快照（Kind 23）
        /// 之间没有共享 revision / 因果序号——r47 实证全量快照可覆盖在途的 Δ 批（见 findings r47 §3）。
        /// </summary>
        internal static ExecuteOutcome ApplyHpDeltaBatch(EnemyHpDeltaBatchAction act)
        {
            if (act == null) return ExecuteOutcome.Discarded;
            return ApplyHpDeltaBatchArray(act.EnemyId, act.Sections, act.Deltas, act.Cause, act.FromPeer);
        }

        private static ExecuteOutcome ApplyHpDeltaBatchArray(int enemyId, int[] sectionsIn, int[] deltasIn, string cause, int fromPeer)
        {
            if (!Ready || sectionsIn == null || deltasIn == null || sectionsIn.Length == 0) return ExecuteOutcome.Discarded;
            if (fromPeer == DiceCoopPlugin.LocalPeerIndex) return ExecuteOutcome.Discarded;   // 自己发的回声

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.RosterCount <= 1) return ExecuteOutcome.Discarded;

            ResolutionTrace.NoteHpApply("deltaBatch", fromPeer, enemyId, Math.Min(sectionsIn.Length, deltasIn.Length));

            // 本地已进战但暂存还没回放：先把进战前的变化量/设值按序全部回放，再应用这条实时伤害。
            if (!_replayingPending && _pendingHpOps.Count > 0 && AnyEnemy) ReplayPendingHpOps();

            if (fromPeer >= 0 && !BattleScope.SameBattleAs(fromPeer))
            {
                // 同节点的队友先开打、本机还在走进来/敌人尚未生成：变化量也要暂存，不能当“分场”丢。
                int myNode = -1;
                try { myNode = PresenceSync.LocalNodeIndex(); } catch { }
                var peerState = PlayerStateSync.StateOf(fromPeer);
                bool peerAtMyNode = myNode >= 0 && peerState != null &&
                                    (peerState.NodeIndex == myNode || peerState.BattleId == myNode);
                bool localNotInBattle = true;
                try { localNotInBattle = !AnyEnemy; } catch { }
                if (peerAtMyNode && localNotInBattle)
                {
                    int n0 = Math.Min(sectionsIn.Length, deltasIn.Length);
                    for (int k = 0; k < n0; k++)
                    {
                        if (deltasIn[k] == 0) continue;
                        BufferPendingHpOp(true, null, new EnemyHpDeltaAction
                        {
                            EnemyId = enemyId, Section = sectionsIn[k], Delta = deltasIn[k],
                            FromPeer = fromPeer, Cause = cause
                        }, myNode, fromPeer);
                    }
                }
                return ExecuteOutcome.Discarded;
            }

            var enemy = EnemyById(enemyId);
            if (enemy == null)
            {
                if (_lastHpSetMissAt < 0f || CoopClock.Seconds - _lastHpSetMissAt > 5f)
                {
                    _lastHpSetMissAt = (float)CoopClock.Seconds;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][伤害] P" + fromPeer + " 打的是怪 " + enemyId + "，本机没有，忽略");
                }
                return ExecuteOutcome.Discarded;
            }

            var sections = HealthSectionsOf(enemy);
            if (sections == null) return ExecuteOutcome.Discarded;

            _applying = true;                 // 这段写入期间 Tick 不广播
            SuppressHpEvents(true);           // 也不算"玩家改的"（变化量已经由发送端发过了）
            bool anyChanged = false, anyBroken = false, anyZero = false;
            int count = Math.Min(sectionsIn.Length, deltasIn.Length);
            int appliedSections = 0;
            try
            {
                for (int k = 0; k < count; k++)
                {
                    int idx = sectionsIn[k], delta = deltasIn[k];
                    if (delta == 0 || idx < 0 || idx >= sections.Count) continue;
                    var sec = sections[idx];
                    if (sec == null) continue;
                    int before = SectionValue(sec);
                    int after = before - delta;
                    int cap = Math.Max(0, SectionMax(sec));
                    if (after < 0) after = 0;
                    if (cap > 0 && after > cap) after = cap;
                    if (after != before) { SetSectionValue(sec, after); anyChanged = true; }
                    _hpSeen[enemyId + ":" + idx] = after;
                    if (before > 0 && after == 0) anyBroken = true;
                    if (after == 0) anyZero = true;
                    appliedSections++;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][伤害] 应用 P" + fromPeer + " 的伤害：怪 " + enemyId + " 第 " + (idx + 1) +
                        " 段 " + before + " → " + after + "（Δ" + delta + "，" + cause + "）" +
                        (count > 1 ? "（批量 " + count + " 段）" : ""));
                }
                SyncSectionFlags(enemy, sections);
                RefreshHealthBar(enemy);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][伤害] 应用变化量失败：" + e.Message);
                return ExecuteOutcome.Failed;
            }
            finally
            {
                SuppressHpEvents(false);
                _applying = false;
            }

            SyncHpSeen();
            _lastSent = SnapshotKey(Snapshot(out _));
            LastRemoteApplyAt = CoopClock.Seconds;

            if (count > 1)
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][伤害] 批量应用完毕：P" + fromPeer + " 的伤害，怪 " + enemyId + " 一次应用 " +
                    appliedSections + " 段；怪总血 " + HealthSectionsSum(enemy));

            if (anyChanged)
            {
                CheckDeathIfDead(enemy);
                // 受击表现属于敌人，不属于那张牌：纯表现，失败只记日志，不影响状态。
                PlayHitFeedback(enemy, anyBroken, anyZero);
            }
            return ExecuteOutcome.Applied;
        }

        // ── 敌人受击表现（联机时让对方也看得见"怪被打"）───────────────────

        private static MethodInfo _playLoseLife;      // CharacterEnemy.PlayLoseLifeAnimation()
        private static MethodInfo _barBrokenTrigger;  // CharacterEnemy.AnyHealthBarBrokenTrigger()
        private static Type _hitRefsType;
        private static bool _hitRefsTried;
        private static int _hitPlays, _hitFail;

        private static void EnsureHitRefs(object enemy)
        {
            if (enemy == null) return;
            var t = enemy.GetType();
            if (_hitRefsTried && _hitRefsType == t) return;
            _hitRefsTried = true;
            _hitRefsType = t;
            try
            {
                _playLoseLife = t.GetMethod("PlayLoseLifeAnimation",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                _barBrokenTrigger = t.GetMethod("AnyHealthBarBrokenTrigger",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                _removeFocus = t.GetMethod("RemoveAllFocusIntention",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                DiceCoopPlugin.Log?.LogInfo("[Coop][伤害] 受击表现句柄：PlayLoseLifeAnimation=" +
                                            (_playLoseLife != null ? "OK" : "✘") +
                                            " / AnyHealthBarBrokenTrigger=" +
                                            (_barBrokenTrigger != null ? "OK" : "✘") +
                                            " / RemoveAllFocusIntention=" +
                                            (_removeFocus != null ? "OK" : "✘"));
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][伤害] 找受击表现句柄失败：" + e.Message);
            }
        }

        /// <summary>让对方打出来的伤害在这边"看得见"：受击动作 +（某段被打空时）破碎表现。纯表现。</summary>
        private static void PlayHitFeedback(object enemy, bool brokeNow, bool sectionZero)
        {
            if (enemy == null) return;
            EnsureHitRefs(enemy);
            try
            {
                if (_playLoseLife != null)
                {
                    _playLoseLife.Invoke(enemy, null);
                    _hitPlays++;
                }

                if (sectionZero)
                {
                    // ★ 2026-10-21 23:2x（用户："最后一刀打破血条的那一方意图自然消失，
                    //   另一边因为不是自己操刀，'专注'还留着"）：
                    //   IL 实证：`AnyHealthBarBrokenTrigger()` 的第一件事就是
                    //   **`RemoveAllFocusIntention()`** —— "打断一段血条 ⇒ 清掉专注类意图"。
                    //   操刀的那一端走游戏自己的 `BreakEnemyCurrentHealthBar`（内部会调它），
                    //   而**挨打的那一端**（我们只写段血量）从来没调过 ⇒ 意图留在界面上。
                    //
                    //   触发条件用 `sectionZero`（这次写完这一段是 0）而不是"刚归零"：
                    //   伤害可能分几刀到达，挨打端的段值不一定正好在某一次写入时从 >0 变 0；
                    //   `RemoveAllFocusIntention` 是幂等的（没意图就什么都不做），多调无副作用。
                    if (_removeFocus != null)
                    {
                        _removeFocus.Invoke(enemy, null);
                        _focusCleared++;
                        if (_focusCleared <= 5)
                            DiceCoopPlugin.Log?.LogInfo(
                                "[Coop][伤害] 段被打空 → 清掉该敌人的专注类意图（第 " + _focusCleared + " 次）");
                    }
                }

                // 破碎音效/弹出只在这段**刚刚**被打空时播一次
                if (brokeNow && _barBrokenTrigger != null) _barBrokenTrigger.Invoke(enemy, null);
            }
            catch (Exception e)
            {
                _hitFail++;
                if (_hitFail <= 3)
                    DiceCoopPlugin.Log?.LogWarning("[Coop][伤害] 受击表现失败（不影响血量）：" + e.Message);
            }
        }

        private static MethodInfo _removeFocus;   // CharacterEnemy.RemoveAllFocusIntention()
        private static int _focusCleared;

        /// <summary>
        /// 总血 ≤ 0 时调用游戏自己的 `CharacterEnemy.CheckDeath()`。
        ///
        /// 这一步是"怪血 0 不死"的唯一正解：死亡不是"血量数字变成 0"触发的，
        /// 而是 `TakeDamage → CheckDeath → DeathLogic → CommandEnemyDeath` 这条链触发的。
        /// 我们改的是数字，所以必须补这一次判定，让原版链路去收尾（掉胶囊/胜利判定/奖励）。
        ///
        /// 判据用 `isDead` 优先（拿不到才退回"总血 ≤ 0"），避免对已经死了的怪重复调用。
        /// </summary>
        private static void CheckDeathIfDead(object enemy)
        {
            if (enemy == null) return;
            EnsureDeathRefs();

            bool dead = false;
            if (_fIsDead != null)
            {
                try { dead = _fIsDead.GetValue(enemy) is bool b && b; } catch { dead = false; }
            }
            if (dead) return;

            int sum = HealthSectionsSum(enemy);
            if (sum > 0) return;               // 还活着，什么都不做

            if (_checkDeath == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][伤害] 怪 " + BattleIdOf(enemy) +
                                               " 总血已为 0，但拿不到 CheckDeath()，只能等原版自己判");
                return;
            }

            SuppressHpEvents(true);            // 死亡逻辑里的写血不再当成"玩家改的"往外发
            try
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][伤害] 怪 " + BattleIdOf(enemy) + " 总血归零 → 调游戏自己的 CheckDeath()");
                _checkDeath.Invoke(enemy, null);
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][伤害] CheckDeath 调用失败：" + e.Message);
            }
            finally
            {
                SuppressHpEvents(false);
            }
        }

        private static int HealthSectionsSum(object enemy)
        {
            var sections = HealthSectionsOf(enemy);
            if (sections == null) return 0;
            int sum = 0;
            for (int i = 0; i < sections.Count; i++) sum += Math.Max(0, SectionValue(sections[i]));
            return sum;
        }

        /// <summary>把当前各段血记进"已知值"，免得对端写完、本地再写同一个数时又发一遍。</summary>
        private static void SyncHpSeen()
        {
            var list = All();
            if (list == null) return;
            foreach (var enemy in list)
            {
                if (enemy == null) continue;
                int id;
                try { id = Convert.ToInt32(_getId.Invoke(enemy, null)); } catch { continue; }
                var sections = HealthSectionsOf(enemy);
                if (sections == null) continue;
                for (int i = 0; i < sections.Count; i++)
                {
                    if (sections[i] == null) continue;
                    try { _hpSeen[id + ":" + i] = SectionValue(sections[i]); } catch { }
                }
            }
        }

        /// <summary>
        /// 收到「把这只怪这段血设成这个数」→ **先比序**：比本机这只怪已应用过的序旧 → 丢弃；
        /// 否则直接写（`Clamp` 到本段上限 → 写入 → 刷新血条），并记下这个序。
        /// 不比对数值、不采纳/拒绝、不重试 —— 它就是一条带序的赋值指令。
        /// </summary>
        internal static ExecuteOutcome ApplyHpSet(EnemyHpSetAction act)
        {
            if (!Ready) return ExecuteOutcome.Discarded;
            if (act == null) return ExecuteOutcome.Discarded;

            // `Sync.Send` 会先在本地执行一遍：自己发的那条在这里原样丢掉。
            // （不是"防回环标记"——本机那条写入早就发生了，这里只是把回声丢掉，不重复写。）
            if (act.FromPeer == DiceCoopPlugin.LocalPeerIndex) return ExecuteOutcome.Discarded;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.RosterCount <= 1) return ExecuteOutcome.Discarded;

            // 本地已经进战、但暂存队列还没回放：先把进战前的操作全部回放，再处理这条实时新操作。
            ResolutionTrace.NoteHpApply("set", act.FromPeer, act.EnemyId, 1);

            if (!_replayingPending && _pendingHpOps.Count > 0 && AnyEnemy) ReplayPendingHpOps();

            if (act.FromPeer >= 0 && !BattleScope.SameBattleAs(act.FromPeer))
            {
                // 不是“分场”，而是“他已经开打、我还在走过来/敌人还没生成”：
                // 同节点的队友发来的带序设值先暂存，等本地 AnyEnemy 后由 Tick 回放，不能丢。
                int myNode = -1;
                try { myNode = PresenceSync.LocalNodeIndex(); } catch { }
                var peerState = act.FromPeer >= 0 ? PlayerStateSync.StateOf(act.FromPeer) : null;
                bool peerAtMyNode = myNode >= 0 && peerState != null &&
                                    (peerState.NodeIndex == myNode || peerState.BattleId == myNode);
                bool localNotInBattle = true;
                try { localNotInBattle = !AnyEnemy; } catch { }
                if (peerAtMyNode && localNotInBattle)
                {
                    BufferPendingHpOp(false, act, null, myNode, act.FromPeer);
                    return ExecuteOutcome.Discarded;
                }
                if (_lastHpSetForeignAt < 0f || CoopClock.Seconds - _lastHpSetForeignAt > 5f)
                {
                    _lastHpSetForeignAt = (float)CoopClock.Seconds;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 忽略 P" + act.FromPeer + " 的血量设置（他在另一场战斗里）");
                }
                return ExecuteOutcome.Discarded;
            }

            var list = All();
            if (list == null || list.Count == 0) return ExecuteOutcome.Discarded;

            object enemy = null;
            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    if (Convert.ToInt32(_getId.Invoke(e, null)) == act.EnemyId) { enemy = e; break; }
                }
                catch { }
            }
            if (enemy == null)
            {
                if (_lastHpSetMissAt < 0f || CoopClock.Seconds - _lastHpSetMissAt > 5f)
                {
                    _lastHpSetMissAt = (float)CoopClock.Seconds;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] P" + act.FromPeer + " 设的怪 " + act.EnemyId + " 本机没有，忽略");
                }
                return ExecuteOutcome.Discarded;
            }

            // ── 只应用更新的序 ───────────────────────────────────────
            // 这就是"两端执行顺序一致"的落点：同一只怪只认最大的 OrderKey，比它旧的直接丢。
            // 两个人几乎同时改同一只怪时，谁先写谁的序小 → 后写的那条在两端都会赢。
            long applied;
            string hpKey = act.EnemyId + ":" + act.Section;   // 段 -1 = 整只怪的总血量
            if (_hpOrder.TryGetValue(hpKey, out applied) && act.OrderKey <= applied)
            {
                if (_hpOrderDropLogged < 20)
                {
                    _hpOrderDropLogged++;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][敌人] 怪 " + act.EnemyId + " 收到序 " + act.OrderKey + "（P" + act.FromPeer +
                        "），本机已应用更新的序 " + applied + "，丢弃");
                }
                return ExecuteOutcome.Discarded;
            }

            int wrote;
            _applying = true;                 // 这段写入期间 Tick 不广播（避免半截状态被推出去）
            try
            {
                var sections = HealthSectionsOf(enemy);
                if (sections == null || sections.Count == 0) return ExecuteOutcome.Discarded;

                if (act.Section < 0)
                {
                    // 总血量：按各段上限比例摊平（等价于原来的 FillSections），先登记再写
                    int cap = MaxHpOf(enemy);
                    int v = act.Value < 0 ? 0 : act.Value;
                    if (cap > 0 && v > cap) v = cap;

                    var want = SpreadTotal(sections, v);
                    for (int i = 0; i < sections.Count && i < want.Length; i++)
                    {
                        if (sections[i] == null) continue;
                        _hpSeen[act.EnemyId + ":" + i] = want[i];      // 先登记：这段写入不会再被当成"玩家改的"发回去
                        if (SectionValue(sections[i]) != want[i]) SetSectionValue(sections[i], want[i]);
                    }
                    SyncSectionFlags(enemy, sections);
                    RefreshHealthBar(enemy);
                    wrote = v;
                }
                else
                {
                    if (act.Section >= sections.Count) return ExecuteOutcome.Discarded;
                    var sec = sections[act.Section];
                    if (sec == null) return ExecuteOutcome.Discarded;

                    int cap = Math.Max(0, SectionMax(sec));
                    int v = act.Value < 0 ? 0 : act.Value;
                    // Clamp 越界保护（用户强调过不要回退）：来值大于本段上限时按上限写，
                    // 否则血条格子会被写出"比格子还大"的分子 → UI 崩。
                    if (cap > 0 && v > cap) v = cap;
                    _hpSeen[act.EnemyId + ":" + act.Section] = v;
                    if (SectionValue(sec) != v) SetSectionValue(sec, v);
                    SyncSectionFlags(enemy, sections);
                    RefreshHealthBar(enemy);
                    wrote = v;
                }

                _hpOrder[hpKey] = act.OrderKey;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 应用 P" + act.FromPeer + " 的血量设置失败：" + e.Message);
                return ExecuteOutcome.Failed;
            }
            finally
            {
                _applying = false;
            }

            SyncHpSeen();
            _lastSent = SnapshotKey(Snapshot(out _));            // 房主的变化检测别把这一笔又冲回去
            LastRemoteApplyAt = CoopClock.Seconds;

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][敌人] 应用 P" + act.FromPeer + " 的血量设置：怪 " + act.EnemyId +
                (act.Section < 0 ? " 总血量" : " 第 " + (act.Section + 1) + " 段") + " = " + wrote +
                "（序 " + act.OrderKey + "，本机 " + HealthSectionsSum(enemy) + "/" + MaxHpOf(enemy) + "）");

            // ★ 赋值也可能把怪设成 0（骰子把某段改成 0 就是这种情况）→ 同样要补一次死亡判定，
            //   否则又是一只"血 0 不死"的僵尸怪（M1，见 docs\SYNC2-PLAN.md §4）。
            CheckDeathIfDead(enemy);
            return ExecuteOutcome.Applied;
        }

        // ── 组队难度 ────────────────────────────────────────────────

        /// <summary>
        /// 已经按人数放大过的敌人**对象实例**（不是游戏内的敌人编号）。
        ///
        /// 为什么必须是实例：编号是每场战斗从头开始的；而"场上第一只怪"这个锚点在
        /// 两只怪同时在场时会**帧间来回跳**（`All()` 的返回顺序不保证），一跳就被判成
        /// "换了一场"→ 记账清零 → 同一场里把已经放大过的血**再乘一遍**。
        /// 用户实测「血量又做了一次倍率处理」（40 → 80）就是这个。
        /// 实例活多久就是多久：同一个对象只放大一次，换战斗自然换了对象。
        /// </summary>
        private static readonly HashSet<object> Scaled = new HashSet<object>(ByReference.Instance);

        /// <summary>
        /// 每只怪身上打的"已放大"标记：`实例 → 放过的人份数`。
        ///
        /// ★ 用户 m04534 定的规则：「可以对已经做了倍率处理的怪做标记，并且标记是几个人的倍率影响，
        ///   当人数变动时，才重新进行倍率处理」。
        ///
        /// 所以这里存的是**倍数**而不是"有没有放过"：同一个实例、同一个倍数 → 一律跳过；
        /// 只有节点人数真的变了（倍数不同）才重新算一次。
        /// 玩家倒下**不算**人数变动 —— 他还站在这个节点上（`BattleScope.PlayersHere` 按 NodeIndex 数，
        /// 不看血量），所以不会出现"倒一个人怪血就变"的情况。
        /// </summary>
        private static readonly Dictionary<object, int> ScaledAt =
            new Dictionary<object, int>(ByReference.Instance);

        /// <summary>意图结构不同时的日志节流（每只怪 20 秒最多一行）。</summary>
        private static readonly Dictionary<object, float> _intentSkipLogged =
            new Dictionary<object, float>(ByReference.Instance);

        /// <summary>按引用比较（Unity 对象重写过 Equals / ==，不能拿默认比较器用）。</summary>
        private sealed class ByReference : IEqualityComparer<object>
        {
            internal static readonly ByReference Instance = new ByReference();
            public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
            public int GetHashCode(object o)
            {
                return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
            }
        }

        // 每场战斗只打一次的诊断标志（用户 m10869 报“怪物的血量并没有做倍数处理”后加的）
        private static bool _scaleLogged;
        private static bool _scaleSkippedLogged;

        /// <summary>当前血量是按"几人份"放的（含房间倍率）。掉线重算就是拿它跟新值比。</summary>
        private static int _scaledFactor;

        /// <summary>
        /// 战斗**打到一半**有人掉线 / 有人加进来：按新人数把怪的血量按比例折算。
        ///
        /// 折算而不是重放：怪当前血量占上限的百分比保持不变，上限按新旧倍数比例缩放。
        /// 这样「打到一半走了一个人」不会让怪变成满血，也不会让怪变成 1 滴血。
        ///
        /// 只有主机做（客户端照抄绝对值，见 ApplyRemote 的上限对齐），并且只在倍数变了才动。
        /// </summary>
        /// <summary>
        /// 二进制排查开关：`DICE_COOP_NOSCALE=1` 时**完全不做**"人数变化 → 缩放血量"。
        /// 为什么要它：这条链会在**出牌结算进行中**写各段血量，游戏那边是 async 命令队列，
        /// 中途改血是崩溃嫌疑之一。关掉它能立刻判断"崩是不是它引起的"。
        /// </summary>
        internal static readonly bool NoScale =
            Environment.GetEnvironmentVariable("DICE_COOP_NOSCALE") == "1";

        private static Func<bool> _busyFn;

        /// <summary>`PlayerCommandHandler.GetIsCommandBusy()` —— 命令队列忙不忙（出牌/结算中就是忙）。</summary>
        internal static bool CmdBusy()
        {
            try
            {
                if (_busyFn == null)
                {
                    var h = StaticReferences.CommandHandlerInstance?.Invoke();
                    if (h == null) return false;
                    var m = h.GetType().GetMethod("GetIsCommandBusy",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (m == null || m.ReturnType != typeof(bool)) return false;
                    _busyFn = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), h, m);
                }
                return _busyFn();
            }
            catch { return false; }
        }

        internal static void RescaleOnRosterChange()
        {
            if (NoScale) return;                          // 排查开关：整条链关掉
            if (!CanScale || _setHp == null || _getHp == null) return;
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || !RunSync.AmHost) return;
            // 出牌/结算进行中绝不改血：等命令队列空闲那一刻再做（下一个 Tick 会再来一次）
            if (CmdBusy()) return;

            int mult = RoomSettings.EnemyHpMultiplier < 1 ? 1 : RoomSettings.EnemyHpMultiplier;
            int people = DifficultyPeople();
            if (people < 1) people = 1;
            int want = people * mult;
            if (want < 1) want = 1;
            if (want == _scaledFactor) return;

            var list = All();
            if (list == null || list.Count == 0) { _scaledFactor = want; return; }

            double ratio = _scaledFactor <= 0 ? 1d : (double)want / _scaledFactor;
            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    int id = Convert.ToInt32(_getId.Invoke(e, null));
                    string before, after;
                    RescaleOne(e, ratio, out before, out after);
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][敌人] 折算前 怪" + id + " " + before);
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][敌人] 折算后 怪" + id + " " + after +
                        "（人数变化 " + _scaledFactor + " → " + want + " 人份）");
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][难度] 折算失败：" + ex.Message);
                }
            }

            _scaledFactor = want;
            MarkScaledAll(want);     // 现存怪统一打标记，避免清账后重复放大
            _lastSent = "";          // 强制把折算结果发出去
        }

        // ── 掉线退回（用户 m06210 / 父代理 m01095）──────────────────────────

        /// <summary>房主心跳断了的起始时刻（&lt;0 = 现在心跳正常）。</summary>
        private static float _hostSilentSince = -1f;

        /// <summary>因为"房主掉线"缩过血时记下的原倍数（0 = 没缩过）。人回来按它放大回去。</summary>
        private static int _preShrinkFactor;

        /// <summary>
        /// 迟滞：在本机自己的计时器上再等这么久才动手，防房主卡一下就被误判。
        /// `PlayerStateSync.StateOf()` 本身已经有 8 秒过期窗（`PlayerStateSync.cs:668`），
        /// 所以"连续 10 秒收不到房主心跳"= 8 秒过期 + 这里 2 秒。
        /// </summary>
        private const float HostSilentGrace = 2f;

        /// <summary>
        /// 客人侧：盯着房主（座位 0，见 `PeerId.IsHost`）的心跳。
        /// - 断够 <see cref="HostSilentGrace"/> 秒 → 按当前在场人数把怪血按比例缩回去（只动本机、不发报文）；
        /// - 心跳回来 → 按缩之前的倍数放大回去，不让血条单向缩水。
        ///
        /// **不能用 `Session.PlayerCount` 判**：客户端视角它是硬编码的 `1 + 1`
        /// （`LiteNetTransport.cs:34`），房主掉线了照样返回 2，什么都判不出来。
        /// `PlayerStateSync.StateOf()` 的 8 秒过期（`PlayerStateSync.cs:662`）本身就是个抖动源，
        /// 所以这里再加 10 秒迟滞，两个门槛叠加后才动手。
        /// </summary>
        private static void GuestHostLinkPump(float now)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt == null || rt.IsHost) { _hostSilentSince = -1f; return; }
            if (!CanScale || _setHp == null || _getHp == null) return;

            bool hostAlive = PlayerStateSync.StateOf(0) != null;   // 座位 0 = 房主
            if (hostAlive)
            {
                _hostSilentSince = -1f;
                if (_preShrinkFactor <= 0) return;

                int back = _preShrinkFactor;
                _preShrinkFactor = 0;
                RescaleLocal(back, "[Coop][难度] 房主回来了，恢复 ×" + back);
                return;
            }

            if (_hostSilentSince < 0f) _hostSilentSince = now;
            if (now - _hostSilentSince < HostSilentGrace) return;   // 迟滞窗口内：什么也不做
            if (_preShrinkFactor > 0) return;                        // 已经缩过了，别重复缩

            int mult = RoomSettings.EnemyHpMultiplier < 1 ? 1 : RoomSettings.EnemyHpMultiplier;
            int people = DifficultyPeople();
            if (people < 1) people = 1;
            int want = people * mult;
            if (want < 1) want = 1;
            if (_scaledFactor <= want) return;                       // 本来就没放大，不用缩

            _preShrinkFactor = _scaledFactor;
            RescaleLocal(want, "[Coop][难度] 房主掉线，按在场 " + people + " 人把怪血缩回 ×" + want);
        }

        /// <summary>
        /// 只在本机按 `want / _scaledFactor` 的比例折一次血量：上限与当前值一起缩，
        /// **血量百分比不变**（打到一半走人，怪不会变满血、也不会变 1 滴血）。
        ///
        /// 算法与 <see cref="RescaleOnRosterChange"/> 同源，区别是这里**不发任何报文**、
        /// 也不动 `_lastSent` —— 客人没有广播权，发出去也没人认。
        /// </summary>
        private static bool RescaleLocal(int want, string head)
        {
            if (!CanScale || _setHp == null || _getHp == null) return false;
            if (want < 1) want = 1;

            int from = _scaledFactor;
            if (from <= 0 || want == from) { _scaledFactor = want; return false; }

            var list = All();
            if (list == null || list.Count == 0) { _scaledFactor = want; return false; }

            double ratio = (double)want / from;
            var detail = new List<string>(list.Count);
            SuppressHpEvents(true);          // 不是玩家改的血，别走血量设置事件
            try
            {
                foreach (var e in list)
                {
                    if (e == null) continue;
                    try
                    {
                        int id = Convert.ToInt32(_getId.Invoke(e, null));

                        // 逐段等比缩（与房主侧 `RescaleOnRosterChange` 同一套，掉线缩、人回来放大对称）
                        string before, after;
                        if (RescaleOne(e, ratio, out before, out after))
                        {
                            DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 折算前 怪" + id + " " + before);
                            DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 折算后 怪" + id + " " + after);
                            int newMax = MaxHpOf(e);
                            if (newMax > 0 && _remoteMax.ContainsKey(id)) _remoteMax[id] = newMax;
                            detail.Add("怪 " + id + " 上限 → " + newMax);
                            continue;
                        }

                        // 拿不到分段（旧格式单值报文 / 没有段字段）：只能整只重排，
                        // 从第一段顺序填 —— 段内分布会被挪动，所以必须留一行说明。
                        int max = MaxHpOf(e);
                        int hp = Convert.ToInt32(_getHp.Invoke(e, null));
                        if (max <= 0) continue;

                        int newMax2 = (int)Math.Round(max * ratio);
                        if (newMax2 < 1) newMax2 = 1;
                        int newHp = (int)Math.Round(hp * ratio);
                        if (newHp < 1) newHp = 1;
                        if (newHp > newMax2) newHp = newMax2;

                        SetMaxHpOf(e, newMax2);
                        FillSections(e, newHp);
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][敌人] 拿不到分段，按顺序重填（可能挪动段内分布）：怪 " + id +
                            " 总 " + hp + "/" + max + " → " + newHp + "/" + newMax2);
                        if (_remoteMax.ContainsKey(id)) _remoteMax[id] = newMax2;
                        detail.Add("怪 " + id + " 上限 " + max + " → " + newMax2);
                    }
                    catch (Exception ex)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][难度] 掉线折算失败：" + ex.Message);
                    }
                }
            }
            finally
            {
                SuppressHpEvents(false);
            }

            _scaledFactor = want;
            MarkScaledAll(want);
            if (detail.Count > 0)
                DiceCoopPlugin.Log?.LogInfo(head + "（" + string.Join("，", detail.ToArray()) + "，当前血量百分比不变）");
            return true;
        }

        /// <summary>
        /// 进战斗时按在场人数放大敌人血量，**整数倍**。
        ///
        /// 为什么是整数倍：这游戏血量本来就是整数，没有任何小数/取整约定要跟两边对齐，
        /// 所以 2 人 ×2、3 人 ×3，两边算出来的数一定一样，不会出现"我 24 你 23"。
        ///
        /// 为什么只有主机放大：放大完的绝对值由 <see cref="Snapshot"/> 带着 `血/上限` 一起广播，
        /// 客户端直接照抄（见 ApplyRemote 里的上限对齐）。客户端自己再乘一遍就会变成 ×4。
        /// </summary>

        // ── 给「意图指向」用（`IntentTarget.cs`） ────────────────────────

        /// <summary>意图基类（`Combat.Enemy.EnemyIntention.EnemyIntentionBase`）。</summary>
        /// <summary>
        /// 读敌人血量上限。敌人是**分段血条**：`healthSections` 里是一串 `EnemyHealthSection`，
        /// 屏幕上显示成 "11 | 3"。
        ///
        /// 上限 = 各段 `sectionOriHealthPoint` 之和，**不是当前值之和** ——
        /// 当前值在你把某一段打空后会变 0，拿它当上限就会让"上限"跟着掉，
        /// 客人那边每 0.25 秒看到 localMax ≠ want 就会反复重新缩放。
        /// </summary>
        private static int MaxHpOf(object enemy)
        {
            if (enemy == null) return 0;

            var sections = HealthSectionsOf(enemy);
            if (sections != null && sections.Count > 0)
            {
                try
                {
                    int sum = 0;
                    for (int i = 0; i < sections.Count; i++)
                    {
                        var sec = sections[i];
                        if (sec == null) continue;
                        int part = SectionMax(sec);
                        if (part <= 0) part = SectionValue(sec);   // 兜底：没有段上限就用当前值
                        sum += part;
                    }
                    if (sum > 0) return sum;
                }
                catch { }
            }

            try
            {
                if (_getMaxHp is MethodInfo m) return Convert.ToInt32(m.Invoke(enemy, null));
                if (_getMaxHp is PropertyInfo p) return Convert.ToInt32(p.GetValue(enemy, null));
                if (_getMaxHp is FieldInfo f) return Convert.ToInt32(f.GetValue(enemy));
            }
            catch { }
            return 0;
        }

        // ── 分段血条的读写 ──────────────────────────────────────────

        private static IList HealthSectionsOf(object enemy)
        {
            if (enemy == null || _sectionsField == null) return null;
            try { return _sectionsField.GetValue(enemy) as IList; } catch { return null; }
        }

        /// <summary>一段血对应的 RNumber。兼容"列表元素本身就是 RNumber"的老假设（取不到 wrapper 时）。</summary>
        private static object SectionRn(object section)
        {
            if (section == null) return null;
            if (_fSectionRn != null)
            {
                try
                {
                    var rn = _fSectionRn.GetValue(section);
                    if (rn != null) return rn;
                }
                catch { }
            }
            return section;
        }

        private static int SectionValue(object section)
        {
            var rn = SectionRn(section);
            if (rn == null || _rnInt == null) return 0;
            try { return Convert.ToInt32(_rnInt.Invoke(rn, null)); } catch { return 0; }
        }

        /// <summary>这一段的段上限（`sectionOriHealthPoint`）；拿不到返回 0。</summary>
        private static int SectionMax(object section)
        {
            if (section == null || _fSectionOri == null) return 0;
            try
            {
                var v = _fSectionOri.GetValue(section);
                return v == null ? 0 : Convert.ToInt32(v);
            }
            catch { return 0; }
        }

        /// <summary>
        /// 写一段的当前血量。第二个参数传 `true`（reInitialize）：IL 里它先把 `_initialized`
        /// 置 false，于是 `NumberChangeEffect`（飘字/震动）被跳过，只做 `SetNumberText()`。
        /// 远端镜像用这个正好 —— 不要把同伴造成的伤害在本机再演一遍。
        /// </summary>
        private static void SetSectionValue(object section, int value)
        {
            var rn = SectionRn(section);
            if (rn == null || _rnSetRegular == null) return;
            try
            {
                _rnSetRegular.Invoke(rn, new object[] { value, true });
            }
            catch (Exception ex)
            {
                // 反射写血条数字绝不许把异常抛到 Unity 上下文里（未处理异常 = 玩家那边直接崩）
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 写入段失败：SetNumberRegular 抛了 " + ex.GetType().Name + "：" + ex.Message);
            }
        }

        private static string JoinSections(IList sections)
        {
            if (sections == null || sections.Count == 0) return "";
            var parts = new List<string>(sections.Count);
            for (int i = 0; i < sections.Count; i++) parts.Add(SectionValue(sections[i]).ToString());
            return string.Join(",", parts.ToArray());
        }

        /// <summary>
        /// 只拼**每段上限**（`healthSections[i].xxxOri` 那个数），不拼当前血量。
        ///
        /// ★ 2026-10-21 22:0x（日志实证：`回执不符（第 1 次），指纹差：本机=1:8,10,14/32 对端=1:7,10,14/32`）：
        ///   难度包的**回执指纹**原来是用 `JoinSections`（= **当前每段血量**）拼的。
        ///   于是只要两端在"回执到达前"差了一点伤害（1 点），指纹就永远对不上 →
        ///   房主把同一个难度包重发 3 次 → 还是不符 → 打告警收工。
        ///   可"回执"要确认的是**放大结果**（上限/分段怎么分），不是"现在掉了多少血"。
        ///   伤害差 1 点是另一条链（`HpDelta`）的事，不该在这里报成"难度包没生效"。
        ///   所以回执指纹改成只比**上限**：放大结果一致就算一致。
        /// </summary>
        private static string JoinSectionCaps(IList sections)
        {
            if (sections == null || sections.Count == 0) return "";
            var parts = new List<string>(sections.Count);
            for (int i = 0; i < sections.Count; i++) parts.Add(SectionMax(sections[i]).ToString());
            return string.Join(",", parts.ToArray());
        }

        /// <summary>
        /// 按当前各段的实际值，把 `hasBeenBroken` 与 `CurrentHealthBarIndex` 对齐。
        ///
        /// 为什么必须一起改：RNumber 只决定"数字/条多满"，游戏的扣血逻辑却看
        /// `CurrentHealthBarIndex`（从第几段开始扣）和 `hasBeenBroken`（这段碎了就不能再被治疗）。
        /// 只改数字不改这两个 → 下一个人打怪时还会从错误的那一段开始扣。
        /// **直接写字段、不调 `AnyHealthBarBrokenTrigger`**：那是本机的碎条音效/弹字，不该由同步重放。
        /// </summary>
        private static void SyncSectionFlags(object enemy, IList sections)
        {
            if (enemy == null || sections == null) return;

            int firstAlive = -1;
            for (int i = 0; i < sections.Count; i++)
            {
                var sec = sections[i];
                if (sec == null) continue;
                bool broken = SectionValue(sec) <= 0;
                if (_fSectionBroken != null)
                {
                    try
                    {
                        bool now = Convert.ToBoolean(_fSectionBroken.GetValue(sec));
                        if (now != broken) _fSectionBroken.SetValue(sec, broken);
                    }
                    catch { }
                }
                if (!broken && firstAlive < 0) firstAlive = i;
            }

            if (_fCurBarIndex != null)
            {
                int idx = firstAlive < 0 ? Math.Max(0, sections.Count - 1) : firstAlive;
                try
                {
                    if (Convert.ToInt32(_fCurBarIndex.GetValue(enemy)) != idx)
                        _fCurBarIndex.SetValue(enemy, idx);
                }
                catch { }
            }
        }

        /// <summary>让血条 UI 重读分段（`MultipleLivesBar.UpdateHealthBar` 里读的是各自 RNumber 的当前值）。</summary>
        private static void RefreshHealthBar(object enemy)
        {
            if (_updateHealthBar == null) return;
            try { _updateHealthBar.Invoke(enemy, null); }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 刷新血条失败：" + ex.Message); }
        }

        /// <summary>
        /// 按比例**逐段**折算一只怪（人数变化、掉线退回都用它）。返回 false = 拿不到分段，
        /// 调用方应退回 `SetMaxHpOf + FillSections` 的整只重排（并说明可能挪动段内分布）。
        ///
        /// 为什么必须逐段：`FillSections` 是**从第一段起顺序填满**的，
        /// 把"右段掉了 4 滴、左段还满"的怪折算后重排，伤害会整体挪到左边段上 ——
        /// 用户看到的正是「客机打的伤害，回退后跑到左边血条去了」。
        /// 逐段各自乘同一个比例，段内分布才在折算前后一致。
        /// </summary>
        private static bool RescaleOne(object enemy, double ratio, out string before, out string after)
        {
            before = after = "";
            if (enemy == null || ratio <= 0) return false;

            var sections = HealthSectionsOf(enemy);
            if (sections == null || sections.Count == 0 || _fSectionOri == null) return false;

            var b = new List<string>(sections.Count);
            var a = new List<string>(sections.Count);
            int oldMax = 0, oldHp = 0, newMaxSum = 0, newHpSum = 0;
            bool any = false;

            for (int i = 0; i < sections.Count; i++)
            {
                var sec = sections[i];
                if (sec == null) continue;
                any = true;

                int om = Math.Max(0, SectionMax(sec));
                int ov = Math.Max(0, SectionValue(sec));
                b.Add(ov + "/" + om);
                oldMax += om;
                oldHp += ov;

                int nm = Math.Max(1, (int)Math.Round(om * (double)ratio));
                int nv = (int)Math.Round(ov * (double)ratio);
                if (ov > 0 && nv < 1) nv = 1;      // 原本有血的段至少留 1 滴
                if (nv < 0) nv = 0;
                if (nv > nm) nv = nm;              // 不能超过该段上限
                a.Add(nv + "/" + nm);
                newMaxSum += nm;
                newHpSum += nv;

                if (om != nm) _fSectionOri.SetValue(sec, nm);
                if (SectionValue(sec) != nv) SetSectionValue(sec, nv);
            }

            if (!any) return false;

            before = "段=[" + string.Join(",", b.ToArray()) + "] 总" + oldHp + "/" + oldMax;
            after = "段=[" + string.Join(",", a.ToArray()) + "] 总" + newHpSum + "/" + newMaxSum;

            SyncSectionFlags(enemy, sections);
            RefreshHealthBar(enemy);
            return true;
        }

        /// <summary>
        /// 把总血量摊回各段（**替代 `SetHealthPoint(int)`**）。
        /// IL 实测 `SetHealthPoint` 加血时只往"当前段"加、且被 `sectionOriHealthPoint` 截断，
        /// 多段血条上根本写不出一个总数 —— 那就是"改左边的血、右边被改"的来源。
        /// 这里按段序从前往后填，最后一段吃余数，保证总和精确等于 total。
        /// </summary>
        private static void FillSections(object enemy, int total)
        {
            var sections = HealthSectionsOf(enemy);
            if (sections == null || sections.Count == 0) return;
            if (total < 0) total = 0;

            int acc = 0;
            for (int i = 0; i < sections.Count; i++)
            {
                var sec = sections[i];
                if (sec == null) continue;
                int remaining = total - acc;
                if (remaining < 0) remaining = 0;
                int v;
                if (i == sections.Count - 1) v = remaining;
                else
                {
                    int cap = Math.Max(0, SectionMax(sec));
                    v = Math.Min(cap, remaining);
                }
                if (SectionValue(sec) != v) SetSectionValue(sec, v);
                acc += v;
            }
            SyncSectionFlags(enemy, sections);
            RefreshHealthBar(enemy);
        }

        /// <summary>旧格式（同伴发的是单个总血量）→ 按各段上限的比例摊成逐段值。</summary>
        private static int[] SpreadTotal(IList sections, int total)
        {
            var result = new int[sections.Count];
            int sumMax = 0;
            for (int i = 0; i < sections.Count; i++) sumMax += Math.Max(0, SectionMax(sections[i]));
            if (sumMax <= 0)
            {
                if (sections.Count > 0) result[0] = Math.Max(0, total);
                return result;
            }

            int acc = 0;
            for (int i = 0; i < sections.Count; i++)
            {
                int part = (i == sections.Count - 1)
                    ? Math.Max(0, total) - acc
                    : (int)Math.Round(Math.Max(0, SectionMax(sections[i])) * (double)total / sumMax);
                if (part < 0) part = 0;
                result[i] = part;
                acc += part;
            }
            return result;
        }

        /// <summary>能不能改上限（分段可改，或拿到 MaxHealthPoint 属性）。</summary>
        private static bool CanScale => (_sectionsField != null && _rnInt != null && _rnSetRegular != null)
                                        || _setMaxHp != null;

        /// <summary>
        /// 把敌人上限改成 newMax。分段血条按**原有比例**重新分配各段的 `sectionOriHealthPoint`
        /// （11+3 → 22+6 这种），最后一段吃掉取整误差，保证总和精确等于 newMax。
        ///
        /// 为什么改 `sectionOriHealthPoint` 而不是各段 RNumber：血条填充的**分母**是段上限
        /// （`MultipleLivesBar.UpdateHealthBar` 调 `HealthBar.UpdateBar(value, 0.001, sectionOri)`），
        /// 只改当前值不改段上限 → 条会顶出格子或只填一半。当前值由调用方随后逐段写。
        /// </summary>
        private static void SetMaxHpOf(object enemy, int newMax)
        {
            if (enemy == null || newMax < 1) return;

            var sections = HealthSectionsOf(enemy);
            if (sections != null && sections.Count > 0 && _fSectionOri != null)
            {
                try
                {
                    int old = 0;
                    for (int i = 0; i < sections.Count; i++) old += SectionMax(sections[i]);
                    if (old <= 0)
                        for (int i = 0; i < sections.Count; i++) old += SectionValue(sections[i]);

                    if (old > 0)
                    {
                        int acc = 0;
                        for (int i = 0; i < sections.Count; i++)
                        {
                            var sec = sections[i];
                            if (sec == null) continue;
                            int cur = SectionMax(sec);
                            int part = (i == sections.Count - 1)
                                ? Math.Max(1, newMax - acc)
                                : Math.Max(1, (int)Math.Round(cur * (double)newMax / old));
                            if (part != cur) _fSectionOri.SetValue(sec, part);
                            acc += part;
                        }
                        return;
                    }
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 分段设上限失败：" + ex.Message);
                }
            }

            if (_setMaxHp != null)
            {
                try { _setMaxHp.SetValue(enemy, newMax, null); }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 写入段失败：MaxHealthPoint 抛了 " + ex.Message);
                }
            }
        }
        /// <summary>
        /// 场上每只怪的"意图人话"：`SpearStrike(1) + Block(1)`。
        /// 只给监测日志用 —— 把意图类名去掉 `EnemyIntention` 前缀，加上它带的数值个数。
        /// </summary>
        internal static string IntentNamesOf(object enemy)
        {
            try
            {
                var l = Get(enemy, _intentionsField) as IList;
                if (l == null || l.Count == 0) return "无意图";

                var parts = new List<string>();
                foreach (var it in l)
                {
                    if (it == null) continue;
                    string n = it.GetType().Name;
                    if (n.StartsWith("EnemyIntention", StringComparison.Ordinal)) n = n.Substring("EnemyIntention".Length);
                    int nums = 0;
                    var arr = _fNumbers != null ? _fNumbers.GetValue(it) as Array : null;
                    if (arr != null) nums = arr.Length;
                    parts.Add(nums > 0 ? n + "(" + nums + ")" : n);
                }
                return parts.Count == 0 ? "无意图" : string.Join(" + ", parts.ToArray());
            }
            catch { return "?"; }
        }
        internal static Type IntentionBaseType => _intentionBaseType;

        /// <summary>这条意图属于哪只怪、是它身上的第几个槽位。找不到就 false（按原逻辑放行）。</summary>
        internal static bool TryLocate(object intention, out int enemyId, out int slot)
        {
            enemyId = -1;
            slot = -1;
            try
            {
                if (!Ready || intention == null || _intentionsField == null) return false;
                var enemies = All();
                if (enemies == null) return false;
                foreach (var e in enemies)
                {
                    var list = _intentionsField.GetValue(e) as IList;
                    if (list == null || list.Count == 0) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (!ReferenceEquals(list[i], intention)) continue;
                        enemyId = Convert.ToInt32(_getId.Invoke(e, null));
                        slot = i;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>这条意图的 `target`（`EffectTargetEnum`）转成字符串。</summary>
        internal static string TargetTextOf(object intention)
        {
            try
            {
                if (intention == null || _fTarget == null) return "";
                var v = _fTarget.GetValue(intention);
                return v == null ? "" : v.ToString();
            }
            catch { return ""; }
        }

        private static void ScaleNewEnemies()
        {
            if (NoScale) return;   // 排查开关：见 RescaleOnRosterChange 上方注释
            // 房间设置里的倍数：实际倍数 = **这个节点上的人数** × 这个值。
            // 不是房间总人数 —— 房间里四个人、一个人独自走进一个节点打怪，就该按一个人算（用户 m05327）。
            int mult = RoomSettings.EnemyHpMultiplier < 1 ? 1 : RoomSettings.EnemyHpMultiplier;
            ScaleNewEnemiesCore(mult);
        }

        private static void ScaleNewEnemiesCore(int mult)
        {
            if (NoScale) return;
            if (!CanScale || _setHp == null) return;

            var rt = DiceCoopPlugin.Runtime;
            if (rt == null) return;
            if (rt.RosterCount <= 1)
            {
                if (!_scaleLogged)
                {
                    _scaleLogged = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][难度] 房间只有 " + rt.RosterCount + " 人，这一场不放大");
                }
                return;
            }
            if (!RunSync.AmHost) return;                 // 只有主机放大

            var list = All();
            if (list == null || list.Count == 0)
            {
                Scaled.Clear();
                ScaledAt.Clear();
                _scaleLogged = false;          // 下一场重新评估（同一场里一直有怪时不要重复打日志）
                _scaleSkippedLogged = false;
                return;
            }

            // ★ 记账按**对象实例**，不按敌人编号、也不靠"第一只怪"当锚点。
            //   编号每场从 1 重开；锚点在两只怪同场时帧间来回跳，一跳就被当成"换了场"
            //   清账、把已经放大过的血再乘一遍（用户实测「血量又做了一次倍率处理」）。
            //   实例是稳定的：同一个对象只放大一次，换战斗自然换了对象。

            int people = DifficultyPeople();      // 房间里几个人（含我；不是只数这个节点）
            if (people < 1) people = 1;
            int factor = people * mult;

            // 诊断（用户 m10869「怪物的血量并没有做倍数处理」）：把"为什么没放大"的判据全打出来，
            // 只在每场战斗第一次评估时打一行，不刷屏。
            if (!_scaleLogged)
            {
                _scaleLogged = true;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][难度] 评估：本节点 " + people + " 人 × 房间倍数 " + mult +
                    " → 目标倍数 " + factor + "（房间总人数 " + rt.RosterCount + "，我是房主：" + RunSync.AmHost + "）");
            }

            if (factor <= 1)
            {
                if (!_scaleSkippedLogged)
                {
                    _scaleSkippedLogged = true;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][难度] 这一次不放大：倍数 " + factor +
                        "（本节点人数 " + people + " × 房间倍数 " + mult + "）。要放大请把房间设置里的「敌人血量」调高，或两人站到同一个节点");
                }
                return;
            }

            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    // ★ 用户 m04534：给已经放过倍率的怪打标记（标记里记的是"按几人份放的"），
                    //   同一个实例**只放一次**；节点人数变化才由 RescaleOnRosterChange 统一折算。
                    //   这样既不会重复乘（40→80 那个 bug），也不会因为"锚点跳了"就清账重放。
                    int done;
                    if (ScaledAt.TryGetValue(e, out done))
                    {
                        continue;
                    }

                    int id = Convert.ToInt32(_getId.Invoke(e, null));
                    int max = MaxHpOf(e);
                    if (max <= 0) continue;
                    int scaled = max * factor;

                    // 先记"放大前每段是多少"，再改上限、按比例搬过去。
                    // 直接 FillSections(全满) 会把已经打掉的血补满 —— 战斗打到一半被放大时
                    // 玩家看到的就是"怪突然满血"。
                    var before = SectionValuesOf(e);
                    SetMaxHpOf(e, scaled);
                    ScaleSections(e, before, max, scaled);
                    ScaledAt[e] = factor;
                    Scaled.Add(e);
                    _scaledFactor = factor;
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop][难度] 本节点 {people} 人 × {mult} 倍：怪 {id} 上限 {max} → {scaled}" +
                        (before != null ? "（现有血量按比例留着：" + JoinSections(SectionValuesOf(e)) + "）" : ""));
                }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][难度] 放大失败：" + ex.Message);
                }
            }
        }

        /// <summary>
        /// 给场上现存的怪都按 factor 打上"已经放过倍率"的标记（不再改动它们的血）。
        /// 用于节点人数变化后 RescaleOnRosterChange 已经统一折算完的情形：
        /// 此时清账会让 ScaleNewEnemies 把同一只怪再乘一遍（用户实测「血量又做了一次倍率处理」）。
        /// </summary>
        private static void MarkScaledAll(int factor)
        {
            if (factor < 1) return;
            var list = All();
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null) continue;
                ScaledAt[e] = factor;
                Scaled.Add(e);
            }
        }
        /// <summary>把各段当前血量读成数组（读不到返回 null）。</summary>
        private static int[] SectionValuesOf(object enemy)
        {
            var sections = HealthSectionsOf(enemy);
            if (sections == null || sections.Count == 0) return null;
            var arr = new int[sections.Count];
            for (int i = 0; i < sections.Count; i++)
            {
                var sec = sections[i];
                arr[i] = sec == null ? 0 : SectionValue(sec);
            }
            return arr;
        }

        /// <summary>
        /// 上限从 <paramref name="oldMax"/> 变成 <paramref name="newMax"/> 后，
        /// 把各段血量按同一个比例搬过去（受伤比例不变）。
        /// `SetMaxHpOf` 只改"段上限"，段里那份当前值是独立的，所以要显式搬。
        /// </summary>
        private static void ScaleSections(object enemy, int[] before, int oldMax, int newMax)
        {
            var sections = HealthSectionsOf(enemy);
            if (sections == null || sections.Count == 0) return;

            // r41：兜底抑制前移 —— 覆盖 before==null / oldMax<=0 的 FillSections 回退分支
            // （该分支原先在 Suppress 之前 return，若由无外层抑制的 ScaleNewEnemiesCore 进入，FillSections 写入仍会触发 HP 广播）。
            bool needSuppress = !HpEventsSuppressed;
            if (needSuppress) SuppressHpEvents(true);
            try
            {
                if (before == null || oldMax <= 0) { FillSections(enemy, newMax); return; }
                int enemyId = -1;
                try { enemyId = BattleIdOf(enemy); } catch { }
                int acc = 0;
                for (int i = 0; i < sections.Count; i++)
                {
                    var sec = sections[i];
                    if (sec == null) continue;
                    long want = (long)before[Math.Min(i, before.Length - 1)] * newMax / oldMax;
                    int cap = i == sections.Count - 1 ? newMax - acc : Math.Max(0, SectionMax(sec));
                    if (want > cap) want = cap;
                    if (want < 0) want = 0;
                    int wantInt = (int)want;
                    if (SectionValue(sec) != wantInt)
                    {
                        SetSectionValue(sec, wantInt);
                        // 写成功后再登记：OnNumberWritten 已因 Suppress 不广播；_hpSeen 记录本机已知值，
                        // 后续真实玩家改血（值不同）仍会正常走 EmitHpSet 广播。
                        if (enemyId >= 0) _hpSeen[enemyId + ":" + i] = wantInt;
                    }
                    acc += wantInt;
                }
            }
            finally
            {
                if (needSuppress) SuppressHpEvents(false);
            }
            SyncSectionFlags(enemy, sections);
            RefreshHealthBar(enemy);
        }

        // ── 应用 ────────────────────────────────────────────────────

        internal static ExecuteOutcome ApplyRemote(EnemyStateAction act)
        {
            if (!Ready) return ExecuteOutcome.Discarded;

            // 施加者本人：这条变化在本地已经生效过（写入口就在本机触发的），
            // 队列广播回来时只确认、不再写第二遍，否则一次变化会被算两次。
            if (act.FromPeer == DiceCoopPlugin.LocalPeerIndex)
                return ExecuteOutcome.Applied;
            if (act == null || string.IsNullOrEmpty(act.Text)) return ExecuteOutcome.Discarded;

            // 只收"和我同一场战斗"的人发的敌人状态。
            // 队友在别的节点打别的遭遇时，他的怪掉血跟我没关系 —— 收下来只会让我这边的怪血乱跳。
            if (act.FromPeer >= 0 && !BattleScope.SameBattleAs(act.FromPeer))
            {
                if (_lastForeignBattleId != (PlayerStateSync.StateOf(act.FromPeer)?.BattleId ?? -1))
                {
                    _lastForeignBattleId = PlayerStateSync.StateOf(act.FromPeer)?.BattleId ?? -1;
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][敌人] 忽略 P" + act.FromPeer + " 的敌人状态（他在另一场战斗里，不是同一个节点）");
                }
                return ExecuteOutcome.Discarded;
            }

            // 早先这里有一段"客机本地改动优先 1 秒"的压制窗口（配 `CastResultSync.HasPendingLocalEdit`），
            // 那是为"房主每 2 秒补发一包"准备的兜底。两件东西现在都删了（用户 m10898 / m10903）：
            // 定时补发没了 → 不会周期性盖掉本地改动；本地改动本身在**写入那一刻**就作为
            // `EnemyHpSetAction` 直接发出去 → 不需要"压住对面、等我上报"。
            // 客人报上来的「状态增量」（`StatesOnly`）：只改状态，不动血、不动意图。
            // 用户 m10990：客人施加状态 → 报房主 → 房主写进去 → 房主广播；
            // 用户 m05664：两人同时上状态要**排队累加**，不能后到覆盖先到 ⇒ 这里按增量累加。
            if (act.StatesOnly)
            {
                var listS = All();
                if (listS == null || listS.Count == 0) return ExecuteOutcome.Discarded;

                var idxS = new Dictionary<int, object>();
                foreach (var e in listS)
                {
                    if (e == null) continue;
                    try
                    {
                        int eid = Convert.ToInt32(_getId.Invoke(e, null));
                        if (!idxS.ContainsKey(eid)) idxS[eid] = e;
                    }
                    catch { }
                }

                int took = 0, missed = 0;
                _applying = true;
                try
                {
                    foreach (var part in act.Text.Split(SepEnemy))
                    {
                        if (part.Length == 0) continue;
                        var cols = part.Split(':');
                        if (cols.Length < 3) continue;

                        int id;
                        if (!int.TryParse(cols[0], out id)) continue;

                        string name = cols[1];
                        if (string.IsNullOrEmpty(name)) continue;

                        int delta;
                        if (!int.TryParse(cols[2], out delta) || delta == 0) continue;

                        object en;
                        if (!idxS.TryGetValue(id, out en) || en == null) { missed++; continue; }

                        try
                        {
                            int now = LocalStateNumberOf(en, name);
                            int target = now + delta;
                            if (target < 0) target = 0;
                            if (target == now) continue;
                            if (_setStateNum != null)
                            {
                                _setStateNum.Invoke(en, new object[] { name, target });
                                took++;
                            }
                        }
                        catch { }
                    }
                }
                finally
                {
                    _applying = false;
                }

                if (took > 0) _lastSent = "";

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][敌人] P" + act.FromPeer + " 报来状态增量，已按次序累加 " + took + " 处"
                    + (missed > 0 ? "，有 " + missed + " 只怪我这儿没有" : "") + "：" + act.Text);
                return ExecuteOutcome.Applied;
            }

            var list = All();
            if (list == null || list.Count == 0) return ExecuteOutcome.Discarded;

            // 先建 编号 → 敌人 的索引
            var index = new Dictionary<int, object>();
            foreach (var e in list)
            {
                if (e == null) continue;
                try
                {
                    int id = Convert.ToInt32(_getId.Invoke(e, null));
                    if (!index.ContainsKey(id)) index[id] = e;
                }
                catch { }
            }

            int changed = 0, missing = 0, bad = 0, intents = 0, stateChanges = 0;
            _applying = true;
            try
            {
                foreach (var chunk in act.Text.Split(SepEnemy))
                {
                    if (chunk.Length == 0) continue;
                    // `编号:血/上限|意图签名|状态签名`
                    string head = chunk;
                    string intentSig = "";
                    string stateSig = "";
                    int bar = chunk.IndexOf('|');
                    if (bar >= 0)
                    {
                        head = chunk.Substring(0, bar);
                        string tail = chunk.Substring(bar + 1);
                        int bar2 = tail.IndexOf('|');
                        if (bar2 >= 0) { intentSig = tail.Substring(0, bar2); stateSig = tail.Substring(bar2 + 1); }
                        else intentSig = tail;
                    }

                    int colon = head.IndexOf(':');
                    if (colon <= 0) { bad++; continue; }

                    int id;
                    if (!int.TryParse(head.Substring(0, colon), out id)) { bad++; continue; }

                    string rest = head.Substring(colon + 1);
                    int slash = rest.IndexOf('/');
                    // 血量的正文可能是 `11,3`（逐段）或 `14`（旧版单值），到下面再按段解析。
                    string hpText = slash > 0 ? rest.Substring(0, slash) : rest;
                    if (hpText.Length == 0) { bad++; continue; }

                    object enemy;
                    if (!index.TryGetValue(id, out enemy) || enemy == null) { missing++; continue; }

                    try
                    {
                        // 先对齐上限（组队难度会把上限翻倍），再逐段对齐当前血量。
                        int want = 0;
                        if (slash > 0) int.TryParse(rest.Substring(slash + 1), out want);
                        // 记住房主口径的上限：客人上报战果时要用它（组队难度是房主放大的）
                        if (want > 0) _remoteMax[id] = want;
                        bool maxChanged = false;
                        if (want > 0 && CanScale)
                        {
                            int localMax = MaxHpOf(enemy);
                            if (localMax != want)
                            {
                                SetMaxHpOf(enemy, want);
                                maxChanged = true;
                                DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 按同伴的状态改上限：怪 " + id + " " + localMax + " → " + want);
                            }
                        }

                        var sections = HealthSectionsOf(enemy);
                        if (sections == null || sections.Count == 0)
                        {
                            // 这游戏里的怪都带 healthSections；真遇到没有分段的，**不退回 SetHealthPoint**
                            // （它只往"当前段"上加减，正是串段 bug 的来源）。宁可不同步，也不写错地方。
                            DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 怪 " + id + " 没有 healthSections，跳过血量同步");
                        }
                        else if (ApplyHpSegments(enemy, id, hpText, sections, want, maxChanged))
                        {
                            // 上限变过也算"改过"：血条的分母（段上限）变了，UI 必须重排，
                            // 而段值可能恰好没变（9/20 → 9/40 这种），不能让 RefreshHealthBar 被跳过。
                            changed++;
                            AppliedHp++;
                        }
                    }
                    catch (Exception ex)
                    {
                        bad++;
                        DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 改血量失败：" + ex.Message);
                    }

                    if (intentSig.Length > 0 && _insertIntention != null)
                    {
                        try
                        {
                            if (ApplyIntents(enemy, intentSig)) intents++;
                        }
                        catch (Exception ex)
                        {
                            DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 同步意图失败（怪 " + id + "）：" + ex.Message);
                        }
                    }

                    // 特殊状态（易伤 / 中毒 / 灼烧…）：名字 + 数值都照抄。
                    // 这是"改了百科里易伤的判定概率，别人那边也得跟着变"的落点 ——
                    // 状态是加在共享的怪身上的，两端数值一样，判定就一样。
                    try
                    {
                        int states = ApplyStates(enemy, stateSig);
                        if (states > 0) stateChanges += states;
                    }
                    catch (Exception ex)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 同步状态失败（怪 " + id + "）：" + ex.Message);
                    }

                    // 记下"房主说的状态是什么"：客人侧靠它判断"本机改动了哪些状态"（见 SendStateRequest）
                    _hostStates[id] = stateSig ?? "";
                }
            }
            finally
            {
                _applying = false;
            }

            Applied++;
            if (changed == 0 && missing == 0 && bad == 0 && intents == 0 && stateChanges == 0)
            {
                // 房主现在每 2 秒定时重发一遍（丢包自愈），这条"一致"日志跟着限流，
                // 否则日志会被每 2 秒一条的空转行刷满。
                float nowLog = (float)CoopClock.Seconds;
                if (nowLog - _lastConsistentLog >= 10f)
                {
                    _lastConsistentLog = nowLog;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 同伴状态与本机一致");
                }
            }
            else
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][敌人] 同步完成：改血 " + changed + " 只；改意图 " + intents + " 只；改状态 " + stateChanges + " 处；本机没有 " + missing +
                    " 只；坏块 " + bad + " 条");
            }

            // 应用完之后把 _lastSent 同步成本机现在的样子，避免 Tick 又把它发回去（来回打乒乓）
            _lastSent = SnapshotKey(Snapshot(out _));

            // 给"最近一次照抄同伴写进本机"的时间戳（`LastRemoteApplyAt`）盖个章。
            // 早先它用来喂 `CastResultSync` 的 0.6 秒"回声期"（那套差分上报已经删了，见 CastResultSync）；
            // 现在只作为诊断用的时间点留着。
            //
            // **只有真的写进去过才盖章**：那种"什么都没改"的空转包不该把时间戳刷新。
            if (!(changed == 0 && missing == 0 && bad == 0 && intents == 0 && stateChanges == 0))
                LastRemoteApplyAt = CoopClock.Seconds;

            return ExecuteOutcome.Applied;
        }

        // ── 逐段写血 ────────────────────────────────────────────────

        /// <summary>
        /// 把同伴发来的段值按**索引**写进本机的 `healthSections`：
        /// 第 i 个数就落在 `healthSections[i]` 上，完全不碰游戏的"当前段"（`CurrentHealthBarIndex`）概念 ——
        /// 之前用 `SetHealthPoint(int)` 就是栽在这里：它只往当前段加/减，
        /// 于是"改了左边那段"在另一台机器上落到了右边（用户原话）。
        ///
        /// 值相同就不写：每 0.25 秒都 `SetNumberRegular` 一遍会触发 `SetNumberText` + UI 重排，
        /// 画面一直在抖，日志也会刷满。
        /// 返回 `true` 表示这次真的改过。段数不一致按较少的一侧对齐并记一行日志，不抛异常。
        /// </summary>
        private static bool ApplyHpSegments(object enemy, int id, string hpText, IList sections, int max, bool forceRefresh)
        {
            var segText = hpText.Split(',');
            var wantSeg = new int[segText.Length];
            for (int i = 0; i < segText.Length; i++)
            {
                if (!int.TryParse(segText[i], out wantSeg[i]))
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 血量段解析失败：怪 " + id + " 「" + hpText + "」");
                    return false;
                }
            }

            // 旧格式（同伴只发了总额）→ 按各段上限比例摊开，保证总和一致
            if (wantSeg.Length == 1 && sections.Count > 1)
                wantSeg = SpreadTotal(sections, wantSeg[0]);

            if (wantSeg.Length != sections.Count)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][敌人] 怪 " + id + " 段数不一致（本机 " + sections.Count +
                    "，同伴 " + wantSeg.Length + "），按较少的一侧对齐");
            }

            string before = JoinSections(sections);
            int cmp = Math.Min(wantSeg.Length, sections.Count);
            bool touched = false;
            for (int i = 0; i < cmp; i++)
            {
                var sec = sections[i];
                if (sec == null) continue;

                // **越界保护**：段值必须落在 [0, sectionOriHealthPoint]。
                // 真机 P0 的崩溃画像就是这里：客人本机上限还是 20（房主已经放大到 40），
                // 房主广播来的当前值一旦大于客人本机的段上限，`SetNumberRegular` 会写一个
                // "比血条格子还大"的数，`MultipleLivesBar.UpdateHealthBar` 拿它当分子算填充比例，
                // 格子数/数值对不上 —— 后续读血条时整个 UI 就炸了。
                // 上限那条修复（ApplyRemote 里先 SetMaxHpOf 再写段值）让两者一致；
                // 这一层是**兜底**：上限没对上时也不许写出越界值。
                int cap = SectionMax(sec);
                int v = wantSeg[i];
                if (v < 0) v = 0;
                if (cap > 0 && v > cap)
                {
                    if (_clampLogged < 8)
                    {
                        _clampLogged++;
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][敌人] 怪 " + id + " 第 " + i + " 段来值 " + v + " 超过本机段上限 " + cap +
                            "，按上限写（上限还没同步过来的过渡期）");
                    }
                    v = cap;
                }

                if (SectionValue(sec) == v) continue;
                // 先登记"这个值本机已知"：下面这次写入就不会被 `OnNumberWritten`
                // 当成"玩家的一次改动"再广播回去（这是按值去重，不是远端/本地标记）。
                _hpSeen[id + ":" + i] = v;
                try
                {
                    SetSectionValue(sec, v);
                    touched = true;
                }
                catch (Exception ex)
                {
                    // 反射写入（`RNumber.SetNumberRegular`）不许把异常冒到 Unity 上下文，
                    // 冒出去就是一次未处理异常 → 崩在玩家的游戏里。
                    DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 写入段失败：怪 " + id + " 第 " + i + " 段 → " + ex.Message);
                }
            }

            // 段值没变但上限变过 → 血条分母变了，仍然要重排
            if (!touched && !forceRefresh) return false;

            try
            {
                // 段值变过 → 碎段标记、从第几段开始扣、血条 UI 都要跟着对齐
                SyncSectionFlags(enemy, sections);
                RefreshHealthBar(enemy);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 写入段失败（刷新血条）：" + ex.Message);
            }

            DiceCoopPlugin.Log?.LogInfo(
                "[Coop][敌人] 怪 " + id + " 段血 " + before + " → " + JoinSections(sections) +
                "（总 " + Convert.ToInt32(_getHp.Invoke(enemy, null)) + "/" + max + "）" +
                (forceRefresh ? "（上限已改，重排血条）" : ""));
            return true;
        }

        /// <summary>越界夹断的日志已经打了几条（限流，别把日志刷满）。</summary>
        private static int _clampLogged;

        // ── 意图对齐 / 重建 ─────────────────────────────────────────

        private const BindingFlags AnyField =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        /// <summary>
        /// 让本机这只怪的意图**和房主的签名一致**。分两条路走，选哪条看"结构"是不是一样：
        ///
        /// 1. **结构相同**（类型/名字/数值/卡牌都一样，只有倒计时剩几回合这种运行时值在变）
        ///    → 就地只对齐倒计时数值，一个对象都不增删。这条路是幂等的，也是常态
        ///    —— 房主每回合倒数变化都会让整条签名变化，如果据此重建，就会每回合多出一份意图。
        ///
        /// 2. **结构不同**（真的打出了新意图 / 意图消失）→ 清掉这只怪现有的全部意图再按签名重建。
        ///    清的时候必须**同时销毁 GameObject**：`RemoveIntention` 的 IL 只有 `List.Remove`，
        ///    不销毁的话旧意图还挂在 `intentionTransform` 下面继续渲染，玩家看到的就是"双倍意图"。
        ///
        /// 返回 `true` 表示这次确实动过（用于日志/统计），未改动返回 `false`。
        /// </summary>
        private static bool ApplyIntents(object enemy, string sig)
        {
            if (string.IsNullOrEmpty(sig)) return false;   // 空签名 = 房主那边没意图，交给 tick 死亡/清场处理
            if (IntentSig(enemy) == sig) return false;     // 完全一致，连倒计时都不用碰

            var wants = new List<string>();
            foreach (var item in sig.Split(SepIntent)) if (item.Length > 0) wants.Add(item);
            if (wants.Count == 0) return false;

            // ── 路径 1：结构相同 → 只对齐倒计时，绝不重建 ──────────────
            if (StructuralSigOf(enemy) == StructuralSig(sig))
            {
                var list = Get(enemy, _intentionsField) as IList;
                int fixedUp = 0;
                if (list != null)
                {
                    int n = Math.Min(list.Count, wants.Count);
                    for (int i = 0; i < n; i++)
                    {
                        var p = wants[i].Split(SepField);
                        if (p.Length <= 13) continue;
                        if (RestoreCountDown(list[i], p[12], p[13], false)) fixedUp++;
                    }
                }
                if (fixedUp > 0)
                    DiceCoopPlugin.Log?.LogInfo("[Coop][敌人] 意图结构一致，只对齐倒计时：" + fixedUp + " 条（" + Describe(sig) + "）");
                return fixedUp > 0;
            }

            // ── 路径 2：结构不同 → **什么都不做** ────────────────────────
            //
            // ★ 用户 m04534 定的口径：「这不是问题啊，"专注"这个意图本身就是有条件触发的，
            //   触发直接生效，生效完这个意图就消失了，两边对不上是合理的」。
            //
            // 也就是说：意图列表本来就允许两端不一样（条件意图各自触发、各自消失），
            // 强行"清空 + 按签名重建"不但多余，还会把重建出来的意图指向空能力
            // （实测报 `获得{Number}层{Ability}` 格式异常）、并且打断怪物的攻击节奏。
            // 所以结构不同就**原样留着**，只在结构相同时对齐倒计时（路径 1）。
            if (!_intentSkipLogged.ContainsKey(enemy))
            {
                _intentSkipLogged[enemy] = 0f;
            }
            float t = (float)CoopClock.Seconds;
            if (t - _intentSkipLogged[enemy] > 20f)
            {
                _intentSkipLogged[enemy] = t;
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][敌人] 意图结构两边不同（条件意图触发后消失，属正常），按口径不动它\n" +
                    "  本机：" + Describe(IntentSig(enemy)) + "\n" +
                    "  房主：" + Describe(sig));
            }
            return false;
        }

        /// <summary>
        /// 清掉一只怪的全部意图：先走游戏的 `RemoveIntention`（从 List 里摘），
        /// 再把对应 GameObject 关掉并销毁 —— IL 里 `RemoveIntention` **只做 List.Remove**，
        /// 靠它清理会留下渲染中的孤儿。最后把 List 清干净，兜住移除失败的个例。
        /// </summary>
        private static int ClearIntentions(object enemy)
        {
            int removed = 0;
            var list = Get(enemy, _intentionsField) as IList;
            if (list != null)
            {
                var old = new List<object>();
                foreach (var it in list) if (it != null) old.Add(it);
                foreach (var it in old)
                {
                    try
                    {
                        _removeIntention.Invoke(enemy, new object[] { it });
                        removed++;
                    }
                    catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 清的旧意图失败：" + ex.Message); }
                    KillIntentionObject(it);
                }
                try { list.Clear(); } catch { }
            }

            // `oriHealthSections` 那套之外，游戏还有 focus（集火）意图的清理接口；不用也没关系，
            // 上面的全清已经覆盖，这里只是不额外调（避免顺手清了不该清的东西）。

            return removed;
        }

        /// <summary>
        /// 关掉并销毁一条意图的 GameObject（先 SetActive(false)，同帧不会闪一下）。
        ///
        /// **销毁前必须先 <see cref="IntentRefreshLeak.Detach"/>**：我们走的
        /// `CharacterEnemy.RemoveIntention` 在 IL 里只有 `enemyIntentions.Remove(arg1); ret`，
        /// 不解绑 `GameManager.CommandCleanTickEvent`（游戏自己的解绑只在 `IntentionRemove` 里）。
        /// 不解绑的话，命令清理阶段那条残留委托会调 `CommandClearRefresh` → `HideEstimatedDamage`
        /// → 裸解引用已销毁的 `intentionVisualLinker` → NullReferenceException 直穿
        /// `DispatchRefreshEvents`（无 try/catch），整局崩/踢房间。
        /// </summary>
        private static void KillIntentionObject(object intention)
        {
            try
            {
                var comp = intention as UnityEngine.Component;
                if (comp == null) return;
                IntentRefreshLeak.Detach(intention);   // 先清账，再销毁
                comp.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(comp.gameObject);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 销毁旧意图失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 扫 `intentionTransform` 下面的残留意图：凡是挂着 `EnemyIntentionBase` 却已经不在
        /// `enemyIntentions` 里的，一律销毁。这是修"意图渲染叠在一起"的兜底 ——
        /// 万一有哪次移除没走我们的路径（别的系统调的），也不会一直堆下去。
        /// </summary>
        private static int SweepOrphanIntentions(object enemy)
        {
            if (_fIntentionTransform == null || _intentionBaseType == null) return 0;

            int swept = 0;
            try
            {
                var root = _fIntentionTransform.GetValue(enemy) as UnityEngine.Transform;
                if (root == null) return 0;

                var list = Get(enemy, _intentionsField) as IList;
                var alive = new HashSet<object>();
                if (list != null)
                {
                    foreach (var it in list) if (it != null) alive.Add(it);
                }

                // 倒序（子物体在遍历中可能被销毁）
                for (int i = root.childCount - 1; i >= 0; i--)
                {
                    var child = root.GetChild(i);
                    if (child == null) continue;
                    var comp = child.GetComponent(_intentionBaseType);
                    if (comp == null) continue;
                    if (alive.Contains(comp)) continue;

                    IntentRefreshLeak.Detach(comp);   // 同上：先解绑 refresh 委托，再销毁
                    child.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(child.gameObject);
                    swept++;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 扫残留意图失败：" + ex.Message);
            }
            return swept;
        }

        /// <summary>把意图签名拆成人类看得懂的短句，只用在日志里。</summary>
        private static string Describe(string sig)
        {
            if (string.IsNullOrEmpty(sig)) return "（无）";
            var items = sig.Split(SepIntent);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < items.Length; i++)
            {
                if (i > 0) sb.Append(" | ");
                var p = items[i].Split(SepField);
                sb.Append(p.Length > 0 ? p[0] : "?");
                if (p.Length > 9 && p[9].Length > 0) sb.Append("(").Append(p[9].Replace(SepNum, ',')).Append(")");
                if (p.Length > 10 && p[10].Length > 0) sb.Append("[倒数 ").Append(p[11]).Append("]");
            }
            return sb.ToString();
        }

        private static FieldInfo FieldOf(object info, string name)
        {
            return info == null ? null : info.GetType().GetField(name, AnyField);
        }

        private static void SetFieldValue(object info, string name, object value)
        {
            var f = FieldOf(info, name);
            if (f == null || value == null) return;
            try { f.SetValue(info, value); } catch { }
        }

        private static void SetEnumByText(object info, string name, string text)
        {
            var f = FieldOf(info, name);
            if (f == null || string.IsNullOrEmpty(text)) return;
            try
            {
                int raw;
                if (int.TryParse(text, out raw)) f.SetValue(info, Enum.ToObject(f.FieldType, raw));
                else f.SetValue(info, Enum.Parse(f.FieldType, text));
            }
            catch { }
        }

        private static void SetIntByText(object info, string name, string text)
        {
            int v;
            if (!int.TryParse(text, out v)) return;
            SetFieldValue(info, name, v);
        }

        /// <summary>把一条压缩串还原成 `EnemyIntentionInfo`。</summary>
        private static object BuildIntentionInfo(string item)
        {
            var f = item.Split(SepField);
            if (f.Length < 10) return null;

            object info;
            try { info = Activator.CreateInstance(_intentionInfoType); }
            catch { return null; }

            SetFieldValue(info, "intentionTypeString", f[0]);
            SetFieldValue(info, "intentionName", f[1]);
            if (f[2].Length > 0) SetFieldValue(info, "specialStateName", f[2]);
            SetEnumByText(info, "target", f[3]);
            SetEnumByText(info, "cardPlaceForAddCard", f[4]);
            if (f[5].Length > 0)
            {
                var so = FindAsset(f[5]);
                if (so != null) SetFieldValue(info, "cardToAdd", so);
            }
            SetEnumByText(info, "intentionAnimationType", f[6]);
            SetIntByText(info, "cueTime", f[7]);
            SetIntByText(info, "totalTime", f[8]);

            var nums = f[9].Length == 0 ? new string[0] : f[9].Split(SepNum);
            var arr = Array.CreateInstance(_rNumberInfoType, nums.Length);
            for (int i = 0; i < nums.Length; i++)
            {
                int v;
                int.TryParse(nums[i], out v);
                arr.SetValue(_rNumberInfoCtor.Invoke(new object[] { v, false, null, null }), i);
            }
            SetFieldValue(info, "intentionNumberInfos", arr);

            // 倒计时意图的计数（老报文只有 10 段，没有这两格 → 不动）
            if (f.Length >= 12)
            {
                try
                {
                    var launchField = info.GetType().GetField("intentionLaunchInfo",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (launchField != null)
                    {
                        object boxed = launchField.GetValue(info);   // struct：拿到的是装箱副本
                        if (boxed != null)
                        {
                            var bt = boxed.GetType();
                            SetBoxedByText(bt, boxed, "isCountingDown", f[10]);
                            SetBoxedByText(bt, boxed, "countingInitial", f[11]);
                            launchField.SetValue(info, boxed);        // 写回
                        }
                    }
                }
                catch { }
            }
            return info;
        }

        /// <summary>给装箱的 struct 赋值（bool / int 都吃）。</summary>
        private static void SetBoxedByText(Type t, object boxed, string name, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f == null) return;
            try
            {
                if (f.FieldType == typeof(bool)) f.SetValue(boxed, text == "True" || text == "true" || text == "1");
                else if (f.FieldType == typeof(int)) { int v; if (int.TryParse(text, out v)) f.SetValue(boxed, v); }
            }
            catch { }
        }

        /// <summary>
        /// 给"加/用能力"类意图补上它引用的那份能力资源。
        ///
        /// 为什么必须补：`EnemyIntentionInfo` 里**没有**能力引用这一项，那条线只带
        /// 类型名/名字/数值/卡牌/动画。而意图的显示文本是
        /// `获得{Number}层{Ability}` —— `{Ability}` 取不到就是
        /// `OperationException: Error parsing format string: Could not evaluate the selector "Ability"`，
        /// 玩家看到的就是「获得{Number}层{Ability}」这行原样文字（用户实测贴的正是这个）。
        ///
        /// 名字在签名第 2 格（`f[1]`，如 `Key_Wolf_Evade`），按名字去已加载资源里找同类型的
        /// ScriptableObject 挂回去；找不到就只记一行日志，不硬凑（不造对象、不崩游戏）。
        /// </summary>
        private static void FixAbilityRef(object intent, string[] f)
        {
            if (intent == null || f == null || f.Length < 2) return;
            string name = f[1];
            if (string.IsNullOrEmpty(name)) return;

            try
            {
                var t = intent.GetType();
                // 只有名字里带 Ability 的意图才会用到 {Ability}；其它意图没有这个引用，早退
                if (t.Name.IndexOf("Ability", StringComparison.Ordinal) < 0) return;

                foreach (var fld in t.GetFields(AnyField))
                {
                    var ft = fld.FieldType;
                    if (!typeof(UnityEngine.Object).IsAssignableFrom(ft)) continue;
                    if (fld.GetValue(intent) != null) continue;       // 已经有引用了，不动

                    var so = FindAssetOfType(ft, name);
                    if (so == null)
                    {
                        if (_abilityMissLogged < 8)
                        {
                            _abilityMissLogged++;
                            DiceCoopPlugin.Log?.LogWarning(
                                "[Coop][敌人] 意图 " + t.Name + " 找不到能力资源「" + name + "」，" +
                                "这条意图的文本会显示成 {Number}/{Ability} 原样（不影响数值）");
                        }
                        return;
                    }
                    fld.SetValue(intent, so);
                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][敌人] 意图 " + t.Name + " 补上了能力引用「" + name + "」（" + fld.Name + "）");
                    return;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][敌人] 补能力引用失败：" + ex.Message);
            }
        }

        /// <summary>按名字在已加载的同类型资源里找一个（`FindAsset` 指死了卡牌类型，这里放开）。</summary>
        private static UnityEngine.Object FindAssetOfType(Type t, string name)
        {
            if (t == null || string.IsNullOrEmpty(name)) return null;
            try
            {
                foreach (var o in UnityEngine.Resources.FindObjectsOfTypeAll(t))
                {
                    var uo = o as UnityEngine.Object;
                    if (uo != null && uo.name == name) return uo;
                }
            }
            catch { }
            return null;
        }

        private static int _abilityMissLogged;

        /// <summary>按名字找一个 ScriptableObject 资源（意图要加的卡牌之类）。找不到就返回 null，不硬凑。</summary>
        private static UnityEngine.Object FindAsset(string name)
        {
            try
            {
                var t = _fCardSo?.FieldType;
                if (t == null) return null;
                foreach (var o in UnityEngine.Resources.FindObjectsOfTypeAll(t))
                {
                    var uo = o as UnityEngine.Object;
                    if (uo != null && uo.name == name) return uo;
                }
            }
            catch { }
            return null;
        }

        internal static void Reset()
        {
            _lastSent = "";
            _nextPush = 0f;
            _remoteMax.Clear();
            _hostStates.Clear();
            _lastStateSent = "";
            _nextStateReq = 0f;
            _pendingHpOps.Clear();
            _pendingHpSeq = 0;
            _replayingPending = false;
            _lastPendingHpLogAt = -1f;
        }
    }
}
