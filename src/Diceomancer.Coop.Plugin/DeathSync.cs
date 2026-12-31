using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 死亡语义（用户 m04378 定的）：
    ///
    ///   · **不是**两个人同时死才失败 —— 而是**所有联机的人都死了才算失败**。
    ///   · 有人先死了，这一关照样打完；打完他以一定血量复活。
    ///   · 复活血量在联机界面里选：1 滴血 / 半血 / 满血。
    ///
    /// 所以本地要做的只有两件事：
    ///   1. 游戏要给我"Game Over"时，先看一眼队友还活着没有 —— 有人活着就不许结束这局。
    ///   2. 战斗结束后（场上没怪了），如果我是死的，按设置把血补回来。
    ///
    /// 注意：这里**不复制死亡状态**。谁死了由各自的 `PlayerStateSync` 心跳里的血量体现（血=0 就是死了），
    /// 不需要额外的"我死了"报文 —— 一条数据只有一个来源，才不会打架。
    /// </summary>
    internal static class DeathSync
    {
        /// <summary>复活档位：0 = 1 滴血，1 = 半血，2 = 满血。</summary>
        /// <summary>复活后恢复的百分比（1～100）。房主在房间里调；显示与计算都用它，不再分档。</summary>
        internal static int RevivePercent = 50;

        /// <summary>本机角色是不是处于"已倒下、等复活"的状态。</summary>
        internal static bool SelfDown { get; private set; }

        /// <summary>倒下次数（日志/诊断用）。</summary>
        internal static int DownCount;

        /// <summary>倒下那一刻的计时起点（只用于"还在等"日志的计时，不触发任何自动复活）。</summary>
        private static float _downAt;

        // ★ 用户 m04449：「复活后……还是死的？」
        //   日志里能看见：19:28:30.049 刚被救起（血 25），19:28:30.398 又变成"独自倒下"。
        //   原因是这场战斗收尾时游戏把角色按原样重建了一遍（血又回 0），
        //   我们写进去的 25 点落在一个马上就要被换掉的实例上，所以"复活"只活了一帧。
        //   这里给复活加一个**短窗口兜底**：复活后 3 秒内只要发现血又 ≤ 0，就再写一次。
        //   3 秒之后一律不管 —— 那不是"没收尾"，是真被怪打死了。
        private static float _reviveGuardUntil;
        private static int _reviveGuardHp;

        /// <summary>
        /// 全员倒下（没有活着的队友了）时，把这一局正常收掉。
        ///
        /// 为什么要我们主动做：`GameOverPrefix` 只决定"这次 Game Over 要不要拦"，
        /// 而 Game Over 本身是由**战斗失败流程**构造出来的（`PlayerDeathConsequence` → `new CommandGameOver()`）。
        /// 可我们为了"倒下的战斗按失败收场"，早就用 `BattleAbort` 把怪清空了、战斗收掉了，
        /// 那条流程根本走不到 ⇒ 两边都躺在观战界面，谁也不结束（用户 m04918 的"多人一起死亡的处理 bug"）。
        ///
        /// 这里**不再**靠 `new CommandGameOver()` 去入队。实测（2026-10-22 21:12 那局全员倒下没结算）
        /// 它的构造函数第一句就是 `if (GameManager.GetIsGameOver()) ret;`（IL_0007 `GetIsGameOver` → brfalse），
        /// 也就是说：只要 `SetGameOver` 已经被调用过一次（我们的拦截流程里战斗那边早调过），
        /// 再构造它就是个空操作——不入队、不 PauseGame、更不会出结算界面。日志里连打三次
        /// `全员都倒下了 → 这一局结束` 却什么都不发生，就是撞在这个提前返回上。
        ///
        /// 所以这里照抄它**真正出界面**的那条链（IL 实证）：
        ///   `CommandGameOver::GameOver` → `GameManager.PauseGame` + `PlayerCommandHandler.GameOverAndCleanAllCommand`
        ///                                + `InsertCommand(0)` + `SetGameOver` + `RefreshTick(1)`
        ///   `<Execute>d__2::MoveNext`   → `GameOverAndCleanAllCommand` + `CampaignManager.CampaignDefeated`
        ///   `CampaignManager::CampaignDefeated` → `CampaignEnd` + 存档 + `Instantiate(gameOverScreenPrefab, UIManager.secondCanvas)`
        /// 最后那条 `Instantiate` 才是屏幕上那张结算界面，所以**必须**直接调到它。
        /// </summary>
        private static void TryFinishRun()
        {
            int now = (int)CoopClock.Seconds;
            if (now < _nextFinishAt) return;
            if (_finishTries >= 3) return;

            // 原生链已经出过结算就别再补一次：否则 CampaignEnd / SaveCampaign 各跑两遍，
            // 两张结算界面叠在 secondCanvas 上。
            if (_defeatFired) return;

            // 不在局里（主菜单 / 已经回到大厅）就别结束 —— 那时 CampaignManager.Instance
            // 是 null，`_campaignDefeated.Invoke(null, null)` 会抛
            // "Non-static method requires a target."（实测每 5 秒报一次，共 3 次）。
            if (!InRun())
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 不在局里（取不到 CampaignManager）→ 这一局不需要结束");
                return;
            }

            _finishTries++;
            _defeatFired = true;
            _nextFinishAt = now + 5;

            try
            {
                if (_campaignDefeated == null || _gameOverCleanAll == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 缺 CampaignDefeated / GameOverAndCleanAllCommand，这一局没法自动结束");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 全员都倒下了（没有活着的队友）→ 这一局结束");

                // 1) 停帧 + 标成"这局结束了"（与 CommandGameOver::GameOver 一致）
                try { _gmPauseGame?.Invoke(GameManagerInstance(), null); } catch { }
                try { _gmSetGameOver?.Invoke(GameManagerInstance(), null); } catch { }

                // 2) 清命令队列（与 GameOver 和第 1 个 MoveNext 都做的一致）
                try { _gameOverCleanAll.Invoke(PlayerCommandHandlerInstance(), null); } catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 清命令队列失败：" + ex.Message); }

                // 3) 真正出结算界面（内含 CampaignEnd + 存档 + Instantiate 界面）
                _campaignDefeated.Invoke(CampaignManagerInstance(), null);

                // 4) 让顶栏/血条等刷新一次（GameOver 里那句 RefreshTick(1)）
                try { _gmRefreshTick?.Invoke(GameManagerInstance(), new object[] { 1 }); } catch { }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 结束这一局失败：" + ex.Message);
            }
        }

        /// <summary>现在是不是在“一局里”。主菜单 / 选职业 / 回大厅时 `CampaignManager.Instance` 是 null，
        /// 而那时候角色血量本来就读成 0 —— 拿血量当“倒下”会把主菜单判成阵亡
        /// （2026-10-23 19:55:21 双开实测：主菜单上冒出“血量归零 → 判定为倒下”）。</summary>
        private static bool InRun()
        {
            try { return CampaignManagerInstance() != null; } catch { return false; }
        }

        private static object GameManagerInstance() => _gmInstanceField?.GetValue(null);
        private static object PlayerCommandHandlerInstance() => _pchInstanceField?.GetValue(null);
        private static object CampaignManagerInstance() => _cmInstanceField?.GetValue(null);

        // 全员倒下时"主动结束这一局"用到的反射句柄（见 TryFinishRun）
        private static FieldInfo _gmInstanceField, _pchInstanceField, _cmInstanceField;
        private static MethodInfo _gmPauseGame, _gmSetGameOver, _gmRefreshTick;
        private static MethodInfo _gameOverCleanAll, _campaignDefeated;

        private static Type _gameOverType;

        // 全员倒下时"主动结束这一局"的记账（见 TryFinishRun）
        private static ConstructorInfo _gameOverCtor;
        private static int _nextFinishAt;
        private static int _finishTries;

        // 全员倒下时：GameOverPrefix 放行了构造 ⇒ 执行也必须放行（否则唯一结算入口被自己杀掉）。
        private static bool _nativeGameOverAllowed;

        // 这一局是否已经出过结算（原生链和反射兜底二选一，别结算两次）。
        private static bool _defeatFired;
        private static Type _playerType;
        private static MethodInfo _getHp, _setHp, _getMaxHp;

        // 复活时要把"死"这个状态真地撤掉：`PlayerDie` 把 <see cref="_isDeadField"/> 设成 true，
        // 并从 GameManager 的每帧委托里摘掉自己。只把血填回去是不够的 —— 血 > 0 但 isDead 还是 true，
        // 那张角色就永远是"活着但算死的"。所以这里连委托一起补回去。
        private static FieldInfo _isDeadField;
        private static MethodInfo _checkDeath, _updateHealthBar, _addLogicTick, _addRefreshTick;
        private static Delegate _logicDel, _refreshDel;
        private static bool _tickWired;
        private static bool _failed, _resolved;
        private static float _nextCheck, _lastEnemyCheck;
        private static bool _loggedWaiting;
        /// <summary>倒下等待期间的下一条状态日志时间（60 秒一条）。</summary>
        private static float _nextDownLog;

        /// <summary>
        /// 倒下那一刻，**这场战斗里还有没有别的活人**。
        ///
        /// 用户 m05327 定的三条规则全依赖它：
        ///   · 好几个人在同一地点打怪，中途我死了 → 只要这场战斗还有别人活着，战斗结束就**自动复活**
        ///   · 只有我一个人在那场战斗里死了 → 不自动复活，归纳到篝火复活列表，等别人来救
        ///   · 所有人都进了复活列表 → 这一局真的结束
        /// </summary>
        private static bool _downHadCompany;

        /// <summary>
        /// 倒下那一刻记下的**战斗身份**（= 所在节点的压缩下标）。
        ///
        /// 不能事后拿 `BattleScope.LocalBattleId` 重算：我一倒下，自己这侧的战斗就被收掉了
        /// （`BattleAbort` / 原生收尾把怪清掉），`LocalBattleId` 变 -1 ⇒ `AliveWithMe` 归零 ⇒
        /// "同场打完自动复活"当场作废、只能等篝火。用户 m05296 实测的「同一场打完没扶起来」就是这个。
        /// </summary>
        private static int _downBattleId = -1;

        internal static bool Ready => !_failed && _gameOverType != null && _playerType != null;

        internal static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;

            try
            {
                var asm = StaticReferences.GameAssembly();

                foreach (var t in asm.GetTypes())
                {
                    if (t.Name == "CommandGameOver" && t.Namespace == "Command") _gameOverType = t;
                    else if (t.Name == "CharacterPlayer" && t.Namespace == "Combat") _playerType = t;
                }

                if (_playerType != null)
                {
                    _getHp = _playerType.GetMethod("GetHealthPoint", Type.EmptyTypes);
                    _getMaxHp = _playerType.GetMethod("GetMaxHealthPoint", Type.EmptyTypes);
                    _setHp = _playerType.GetMethod("SetHealthPoint", new[] { typeof(int) });

                    // isDead 在基类 `Combat.Character` 上；CheckDeath 在 `CharacterPlayer` 上
                    _isDeadField = FindField(_playerType, "isDead");
                    _checkDeath = _playerType.GetMethod("CheckDeath",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    _updateHealthBar = _playerType.GetMethod("UpdateHealthBar",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);

                    var gm = asm.GetType("Utilities.GameManager");
                    if (gm != null)
                    {
                        _addLogicTick = gm.GetMethod("add_LogicTickEvent",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _addRefreshTick = gm.GetMethod("add_RefreshTickEvent",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                }

                if (_gameOverType != null)
                {
                    // 全员倒下时用它主动结束这一局（见 TryFinishRun）
                    _gameOverCtor = _gameOverType.GetConstructor(
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                }

                // 直接走"出结算界面"的那条链（CommandGameOver 的构造有 GetIsGameOver 早退，靠不住）
                {
                    var gmT = asm.GetType("Utilities.GameManager");
                    var pchT = asm.GetType("Command.PlayerCommandHandler");
                    var cmT = asm.GetType("Combat.CampaignManager");

                    _gmInstanceField = gmT?.GetField("Instance", BindingFlags.Public | BindingFlags.Static);
                    _pchInstanceField = pchT?.GetField("Instance", BindingFlags.Public | BindingFlags.Static);
                    _cmInstanceField = cmT?.GetField("Instance", BindingFlags.Public | BindingFlags.Static);

                    _gmPauseGame = gmT?.GetMethod("PauseGame", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _gmSetGameOver = gmT?.GetMethod("SetGameOver", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _gmRefreshTick = gmT?.GetMethod("RefreshTick", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, new[] { typeof(int) }, null);
                    _gameOverCleanAll = pchT?.GetMethod("GameOverAndCleanAllCommand",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    _campaignDefeated = cmT?.GetMethod("CampaignDefeated",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                }

                if (_gameOverType == null || _getHp == null || _setHp == null)                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ✘ 死亡语义：解析失败，Game Over 不会被拦");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 死亡语义：已就绪（还有队友活着就不结束这局；倒下后要别人在篝火救）");
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 死亡语义解析异常：" + ex.Message);
            }
        }

        // ── 当前角色 ─────────────────────────────────────────────
        /// <summary>沿继承链找字段（`isDead` 在 `Combat.Character` 上，不在 `CharacterPlayer` 上）。</summary>
        private static FieldInfo FindField(Type t, string name)
        {
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                var f = cur.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f;
            }
            return null;
        }

        /// <summary>
        /// 把"死"这个状态真正撤掉：清 `isDead`、把每帧回调挂回去、刷血条。
        ///
        /// 实证（`py -3 tools\ildump.py build\acs.dll Combat.CharacterPlayer PlayerDie`）：
        ///   `isDead = true` → `GameManager.Instance.remove_LogicTickEvent(new Action(this.CheckDeath))`
        ///   → 同样摘 `RefreshTickEvent`。之后 `CheckDeath` 还会 `if (isDead) return;` 提前离开。
        /// 所以复活必须同时补回这两项，否则"血是满的，但游戏认为你已经死了"。
        /// </summary>
        private static void RestoreAlive(object p)
        {
            try
            {
                bool wasDead = false;
                if (_isDeadField != null)
                {
                    var v = _isDeadField.GetValue(p);
                    wasDead = v is bool b && b;
                    _isDeadField.SetValue(p, false);
                }

                if (_checkDeath != null)
                {
                    var gmType = _addLogicTick?.DeclaringType;
                    var gmInst = gmType?.GetField("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);

                    if (gmInst != null && _addLogicTick != null && _addRefreshTick != null)
                    {
                        _logicDel ??= Delegate.CreateDelegate(typeof(Action), p, _checkDeath, false);
                        _refreshDel ??= Delegate.CreateDelegate(typeof(Action), p, _checkDeath, false);

                        if (_logicDel != null)
                        {
                            try { _addLogicTick.Invoke(gmInst, new object[] { _logicDel }); } catch { }
                        }
                        if (_refreshDel != null)
                        {
                            try { _addRefreshTick.Invoke(gmInst, new object[] { _refreshDel }); } catch { }
                        }
                    }
                }

                try { _updateHealthBar?.Invoke(p, null); } catch { }

                BattleAbort.Reset();

                DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 已从\"死\"撤回到\"活\"（isDead="
                    + (wasDead ? "true→false" : "本来就是 false") + "，每帧回调已补）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 撤回死亡状态失败：" + ex.Message);
            }
        }

        private static object Player()
        {
            try
            {
                var f = _playerType?.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                return f?.GetValue(null);
            }
            catch { return null; }
        }

        private static int Hp() { try { var p = Player(); return p == null ? -1 : (int)_getHp.Invoke(p, null); } catch { return -1; } }
        private static int MaxHp() { try { var p = Player(); return p == null ? -1 : (int)_getMaxHp.Invoke(p, null); } catch { return -1; } }

        /// <summary>当前角色血量上限（给联机界面显示具体的复活数字用）。取不到返回 -1。</summary>
        internal static int MaxHpNow() => MaxHp();

        /// <summary>场上还有没有怪。用来判断"这一关打完了没有"。</summary>
        private static bool AnyEnemy()
        {
            try { return EnemySync.AnyEnemy; } catch { return true; }
        }

        // ── 队友还活着吗 ─────────────────────────────────────────
        /// <summary>
        /// 还有别的活人吗。
        ///
        /// 判据：**还在这局里**（`Waiter.PeerGone` 为假）**且**心跳里报的是"没倒下、血 > 0"。
        ///
        /// ★ 2026-10-21 19:3x（M6a / `docs\WAITERS.md` W16）：旧版这里有一个致命死锁 ——
        ///   一个队友的状态都收不到时 `return !anyKnown`（**当作还活着**）。
        ///   而"房主掉线时客人侧名单不会收缩"，于是心跳永远收不到 → 永远当活着 →
        ///   `AllDown()` 永远 false → **Game Over 被永久拦下**，同时（W15）倒下也没人救，
        ///   角色就永久锁死在"等复活"状态。
        ///   现在：先把"已经不在的人"剔掉（`Waiter.PeerGone`），如果名单里确实没有别人了，
        ///   就如实返回 false，让游戏自己的 Game Over 正常发生。
        /// </summary>
        private static bool TeammateAlive()
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return false;   // 单人：不存在"队友还活着"

                var roster = rt.Roster;
                if (roster == null) return true;

                int me = DiceCoopPlugin.LocalPeerIndex;
                int present = 0;      // 名单里还"在"的别人
                int known = 0;        // 其中已经收到心跳的
                bool meInRoster = false;

                for (int i = 0; i < roster.Count; i++)
                {
                    int seat = roster[i];
                    if (seat == me) { meInRoster = true; continue; }

                    // 不在名单 / 心跳断 → 当他走了（这是房主掉线唯一能被察觉的途径）
                    if (Waiter.PeerGone(seat)) continue;
                    present++;

                    var st = PlayerStateSync.StateOf(seat);
                    if (st == null) continue;
                    known++;
                    if (st.Hp > 0 && st.Down == 0) return true;
                }

                if (!meInRoster)
                {
                    // 0.4.6.34：身份不自洽时不要静默跳过自己（那会把真房主误判成“已掉线”），
                    // 保守拒绝据此放行 Game Over。
                    DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 本机座位 P" + me +
                        " 不在 Roster（" + Waiter.Describe(roster) + "）→ 身份不自洽，拒绝 Game Over");
                    return true;
                }

                if (present == 0)
                {
                    // 名单里已经没有别人（或全都掉线了）→ 真的只剩我一个
                    DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 场上已经没有其他在线的队友了（"
                        + Waiter.Describe(roster) + "）→ 允许游戏自己的 Game Over 发生");
                    return false;
                }

                // 有别人但一个心跳都还没到 → 保守当活着（宁可拖住也别误杀）
                return known == 0;
            }
            catch { return true; }
        }

        /// <summary>全部人都不在了吗（含自己）。只有这时才允许游戏真正的 Game Over。</summary>
        internal static bool AllDown() => Hp() <= 0 && !TeammateAlive();

        /// <summary>
        /// 「我倒了 / 我站起来了」→ **立刻**用可靠通道告诉对端（用户 m00001）。
        ///
        /// 为什么不能等 `PlayerStateSync` 那条"脏了才推"的普通广播：
        /// 客机独自倒下后正好卡在半个战斗场景里，普通广播可能根本推不出去，
        /// 于是房主端的回合闸门一直等一个永远不会来的「结束回合」——
        /// 表现就是房主打出的牌"动画放了、牌进弃牌堆，但效果不结算"。
        /// 这里走 `SendGuaranteed`（带 ack，丢了自己重发），丢不掉。
        ///
        /// 房主自己倒下不需要广播给自己：`PublishMyDown` 内部对房主只做本地状态。
        /// 时间不参与任何判定 —— 只发"事实"，不等"超时"。
        /// </summary>
        private static void PublishDownNow(bool down)
        {
            var rt = DiceCoopPlugin.Runtime;
            if (rt != null)
            {
                try { rt.PublishMyDown(down); }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 广播「倒下」状态失败：" + ex.Message);
                }
            }

            // 我自己的倒下状态会改变闸门的等待名单（`MeDown()`），座位缓存当场作废
            try { TurnGate.InvalidateSeatCache(); } catch { }
        }

        /// <summary>
        /// 挂到 `CommandGameOver` 的构造函数上。
        ///
        /// 返回 false = 这条命令根本不会被构造 → 游戏不会真正结束这一局。
        /// 这是"有人还活着就不算失败"的唯一落点。
        /// </summary>
        internal static bool GameOverPrefix()
        {
            try
            {
                if (!Ready) return true;

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null || rt.RosterCount <= 1) return true;

                if (AllDown())
                {
                    // 放行了构造，就必须放行执行 —— 否则客机（最后一个死的人）永远没有结算界面。
                    _nativeGameOverAllowed = true;
                    _defeatFired = true;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 全员倒下，这一局真的结束了（这一次交给原生结算链）");
                    return true;
                }

                // 有人还活着 → 拦下这次 Game Over，把自己标成"倒下等复活"
                if (!SelfDown)
                {
                    SelfDown = true;
                    DownCount++;
                    _downAt = (float)CoopClock.Seconds;
                    _nextDownLog = _downAt + 60f;
                    BattleAbort.Reset();   // 每倒下一次，允许清一次战斗

                    // 记下"这场战斗里还有没有**活着的**人" —— 决定待会儿是自动复活还是进篝火复活列表。
                    // 不能数同场总人数：同场的人也可能一起倒下（用户 m04982：判据按 N 人写）。
                    // ★ 战斗身份必须在**这一刻**记下来：再过几帧自己这侧的战斗就被收掉了。
                    _downBattleId = BattleScope.LocalBattleId;
                    // ★ AliveIn 含我自己（从 1 起算），"还有几个活人"要减掉我 —— 否则独自倒下
                    //   也会被当成"同场有人"，直接走到"打完自动复活"，跟"独自倒下只能等篝火救"相反。
                    int aliveHere = BattleScope.AliveIn(_downBattleId) - 1;
                    if (aliveHere < 0) aliveHere = 0;
                    _downHadCompany = aliveHere > 0;

                    PublishDownNow(true);   // 可靠通道：房主端必须**马上**知道「我倒了」，不能等重连

                    DiceCoopPlugin.Log?.LogInfo(
                        _downHadCompany
                            ? $"[Coop][死亡] 本地角色倒下了（同场还有 {aliveHere} 个队友活着）—— 这场打完会自动复活"
                            : "[Coop][死亡] 本节点上的玩家都倒了（或这场只有我）—— 这一局不结束，但要等队友在篝火救我");
                }
                return false;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 拦截 Game Over 时出错（放行）：" + ex.Message);
                return true;
            }
        }

        /// <summary>
        /// 挂到 `CommandGameOver.Execute()` 上：返回 false 并把结果设成"已完成"。
        ///
        /// 为什么必须短路：`PlayerDeathConsequence` 里是
        /// `await new CommandGameOver().Execute()`（IL：newobj → Execute → GetAwaiter → GetResult），
        /// 构造被拦掉之后这条命令不会进队列、也就永远不会完成，整条 async 链烂在
        /// `CommandBattleOver` 上（实测"命令队列已经忙了 20 秒以上"、地图点不动）。
        /// 直接给一个已完成的 UniTask，链就能正常走完。
        /// </summary>
        private static bool GameOverExecutePrefix()
        {
            // 构造被拦掉的那一次：`Tcs` 是 null，放行执行会在 `PlayerDeathConsequence` 里 NRE
            // （实测"命令队列已经忙了 20 秒以上（1 条：CommandBattleOver）"），所以必须短路。
            //
            // 但全员倒下时构造是被**放行**的，那一次执行必须真的跑 —— 游戏里唯一的结算调用
            // `CampaignDefeated()` 就在这条 async 链里（IL 实测：全程序集只此一处）。
            if (_nativeGameOverAllowed)
            {
                _nativeGameOverAllowed = false;   // 用一次就清
                return true;
            }

            // 不写 `ref UniTask __result`：插件工程没引用 UniTask 程序集（见 TransitFadeSkip 的注释）。
            // 前缀返回 false ⇒ Harmony 让原方法直接返回**返回类型的默认值**，
            // 而 `default(UniTask)` 在 UniTask 里就是"已完成"，调用方 await 一下立刻拿到结果。
            return false;
        }

        internal static void Tick()
        {
            if (!Ready) return;

            float now = (float)CoopClock.Seconds;
            if (now < _nextCheck) return;
            _nextCheck = now + 0.5f;

            // ★ 复活兜底（见 _reviveGuardUntil 的注释）：刚被救起来的那几秒，
            //   如果血又被打回 0（角色实例被重建 / 收到一条旧的"你已倒下"），再写一次。
            if (_reviveGuardUntil > 0f && now < _reviveGuardUntil)
            {
                if (Hp() <= 0)
                {
                    var p = Player();
                    if (p != null && _setHp != null)
                    {
                        try
                        {
                            _setHp.Invoke(p, new object[] { _reviveGuardHp });
                            RestoreAlive(p);
                            SelfDown = false;
                            PublishDownNow(false);
                            DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 复活刚生效血又回到 0 —— 重新写回 "
                                + _reviveGuardHp + "（收尾阶段重建角色导致，属正常兜底）");
                        }
                        catch (Exception ex)
                        {
                            DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 复活兜底失败：" + ex.Message);
                        }
                    }
                }
            }
            else if (_reviveGuardUntil > 0f)
            {
                _reviveGuardUntil = 0f;
            }

            // ★ 用户 m04896：第一场战斗里倒下时，远端没播倒下动画；换到新地图节点的新战斗里
            //   倒下就正常同步了 —— 说明「倒下」这个状态在第一次里根本没被判定出来。
            //
            //   根因：`SelfDown` 只写在 `GameOverPrefix`（游戏真要执行 `CommandGameOver` 时）里。
            //   而"独自倒下"这一路我们提前用 `BattleAbort` 把战斗收掉了，
            //   或者 `Win()` 的短路让 `CheckWinOrLose` 没走到 `PlayerDeathConsequence`，
            //   于是 `CommandGameOver` 从来没被构造 ⇒ 那段判定一次都没跑过 ⇒ `Down` 字段没变
            //   ⇒ 远端收不到"他倒了"，动画自然不播。
            //
            //   修法：不再等游戏来告诉我们，直接按血量判。血量归零 + 还有活着的队友 = 我倒了。
            if (!SelfDown && InRun() && Hp() <= 0)
            {
                var rtEarly = DiceCoopPlugin.Runtime;
                bool mp = rtEarly != null && rtEarly.RosterCount > 1 && TeammateAlive();
                if (mp)
                {
                    SelfDown = true;
                    DownCount++;
                    _downAt = now;
                    _nextDownLog = now + 60f;
                    _loggedWaiting = false;
                    BattleAbort.Reset();

                    _downBattleId = BattleScope.LocalBattleId;
                    int aliveHere = BattleScope.AliveIn(_downBattleId) - 1;   // 减掉我自己，见上
                    if (aliveHere < 0) aliveHere = 0;
                    _downHadCompany = aliveHere > 0;

                    PublishDownNow(true);   // 可靠通道：这一条推不出去，房主的闸门就永远等下去

                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][死亡] 血量归零 → 判定为倒下（同场队友活着 " + aliveHere + " 个；"
                        + (_downHadCompany ? "这场打完会自动复活" : "等队友在篝火救我") + "）");
                }
                else if (rtEarly != null && rtEarly.RosterCount > 1 && !TeammateAlive())
                {
                    // 最后一个死的人：没有活着的队友可等，原生那条 GameOver 也可能被时序挤掉。
                    // 这里把状态置真，让下面的 `if (!TeammateAlive()) TryFinishRun();` 出口活着。
                    SelfDown = true;
                    DownCount++;
                    _downAt = now;
                    _downHadCompany = false;
                    _loggedWaiting = false;
                    PublishDownNow(true);
                    DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 血量归零且没有活着的队友 → 全员倒下，按失败收场");
                }
            }

            // ★ 用户 m04704：救起来之后，上一场迟到的 GameOver 会把 SelfDown 又置真，
            //   于是进了下一场战斗还被我当成"倒下"（血是满的），篝火界面于是又弹出来。
            //   判据很简单：血回来了就是活着，撤销倒下状态。
            if (SelfDown && Hp() > 0)
            {
                SelfDown = false;
                PublishDownNow(false);   // 站起来了也要立刻说 —— 否则队友那边永远把我当倒下
                _downHadCompany = false;
                _loggedWaiting = false;
                BattleAbort.Reset();
                DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 血回来了（" + Hp() + "）→ 撤销「倒下」状态（上一场迟到的收尾作废）");
                RestoreEndTurnButton();
            }

            if (!SelfDown) return;

            // 规则（用户 m05327）：
            //   ① 同场还有别人 → 这场战斗结束后**自动复活**，不用去篝火
            //   ② 独自一人倒下 → 不自动复活，等别人在篝火救
            if (_downHadCompany)
            {
                // ★ 用户 m04982 / m05077：不能拿倒下那一刻的快照一直用下去，但也不该靠定时器去问。
                //   真正会改变答案的只有"别人的状态变了" → 那条路径由 `OnPeerStateChanged` 事件当场处理
                //   （`RecheckCompany`）。这里再问一次只是兜底：万一那条报文丢了，也不会永远等下去。
                //
                // ★ 用户 m05296：「同一场战斗打完，没有扶起倒下的队友」。
                //   根因：这里原来用 `BattleScope.AliveWithMe`，而它从 `LocalBattleId` 推 ——
                //   我这边一倒下，自己那侧的战斗就被收掉，`LocalBattleId` 变 -1，`AliveWithMe` 归零，
                //   于是"这场打完自动复活"当场作废，只能等篝火。
                //   现在改成：用倒下那一刻记下的 `_downBattleId` 算"那场里还有几个活人"，
                //   再用 `StillInBattle` 判断"那场打完了没有"（我等的人还在不在场里）。
                // AliveIn 把“倒下的自己”固定算成 1；自动复活只能看同场还活着的队友，
                // 否则全队倒下后这里仍 >0，会在失败结算后又把本机自动复活。
                int aliveNow = BattleScope.AliveIn(_downBattleId) - 1;
                if (aliveNow < 0) aliveNow = 0;
                if (aliveNow > 0)
                {
                    // 还有活人在这场的场里 ⇒ 他还没打完，等着。
                    // 只看队友的 `InBattle`，不看我自己这份的怪：我这份早就被收掉了，
                    // 拿它当判据就会"看起来已经打完了"（上面那个 bug 的另一半）。
                    if (BattleScope.StillInBattle(_downBattleId) > 0) return;


                    int max = MaxHp();
                    int pct = RevivePercent;
                    if (pct < 1) pct = 1;
                    if (pct > 100) pct = 100;
                    int want = max > 0 ? max * pct / 100 : 1;
                    if (want < 1) want = 1;

                    ReviveSelf(want, "战斗结束自动复活");
                    _downHadCompany = false;
                    DiceCoopPlugin.Log?.LogInfo($"[Coop][死亡] 战斗结束，自动复活 {want} / {max}（{pct}%）");
                    return;
                }

                // 同场已经没人站着了：这个"打完自动复活"的承诺作废，改走"按失败收场 + 等人来救"。
                _downHadCompany = false;
                DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 同场已经没有人活着了 → 不再等这场打赢，改按失败收场");
            }

            // 独自倒下：先把这场打不下去的战斗按**失败**收掉（用户 m02425）。
            // 怪清了之后这里自然什么都不做，只剩"等人来篝火救"。
            //
            // ★ 用户 m04948：要先把两种"倒下"分清楚，别混成一个词 ——
            //   · **同场倒下**：我和队友在同一个节点打同一场，我倒了他还在打（`_downHadCompany`）→
            //     这场打完自动复活，不进篝火。
            //   · **分离节点倒下**（以前我说成"独自倒下"）：我俩根本不在一个节点，
            //     我这边的战斗只能按失败收场，然后等人来篝火救。
            //   走到下面这一段的，**只有**第二种。
            if (!TeammateAlive())
            {
                // 连一个活着的队友都没有了 = 全员倒下 ⇒ 这一局真的结束（用户 m04918）。
                // 之前这里什么都不做，两边都躺在观战界面等一个不会来的救援。
                TryFinishRun();
                return;
            }

            BattleAbort.Tick();

            // 独自倒下：**只等**别人在篝火上救（`ReviveSync`）。
            // ★ 2026-10-22 12:3x：这里之前被我加过"等 180 秒就自己站起来"的兜底，
            //   用户当场否决 —— 那等于让"死亡"这个机制不存在（永远输不了）。删掉。
            //   现在只保留每 60 秒一条状态日志，用来判断"到底卡在没人救，还是卡在怪没清"。
            if (!_loggedWaiting)
            {
                _loggedWaiting = true;
                DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 我独自倒下（这场战斗里没有别的活人）——"
                    + "不自动复活，等队友在篝火救我");
            }

            if (now >= _nextDownLog)
            {
                _nextDownLog = now + 60f;
                DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 仍在独自等复活：已等 "
                    + (now - _downAt).ToString("0") + " 秒；" + DebugState());
            }
        }

        /// <summary>
        /// 被别人在篝火上救起来。血量按房间设置（`RevivePercent`）由救人那方算好后传过来。
        /// </summary>
        /// <summary>
        /// 复活之后把「结束回合」按钮请回来（用户 m02830 实测：倒下一次之后按钮再也没回来，
        /// 卡牌能打、却没法结束回合，卡在活着和死了之间）。
        ///
        /// 根因：玩家倒下时**游戏自己**会调 `UI.UIManager::HideEndButton()`
        /// （IL：`endTurnButtonObj.transform.DOLocalMoveY(-300, 0.3)` + `endTurnButton.interactable = false`），
        /// 而 `ShowEndButton()` 只在"玩家回合真正开始"那一刻被原生调用。我们这条复活路径
        /// 不走原生的回合开始，于是没人把它请回来。
        ///
        /// 只在"确实被收起过"的时候动手（`localPosition.y < -100`），所以健康时零副作用。
        /// </summary>
        private static void RestoreEndTurnButton()
        {
            try
            {
                if (BattleScope.LocalBattleId < 0) return;              // 不在战斗里，按钮本来就不该在

                var t = Type.GetType("UI.UIManager, Assembly-CSharp");
                if (t == null) return;

                var instField = t.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object ui = instField != null ? instField.GetValue(null) : null;
                if (ui == null) return;

                var objField = t.GetField("endTurnButtonObj",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var go = objField != null ? objField.GetValue(ui) as UnityEngine.GameObject : null;
                if (go == null) return;

                if (go.transform.localPosition.y > -100f) return;       // 还在原位，不用管

                var show = t.GetMethod("ShowEndButton",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (show == null) return;

                show.Invoke(ui, null);
                DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 复活后把「结束回合」按钮请回来");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 请回「结束回合」按钮失败：" + ex.Message);
            }
        }

        internal static void ReviveSelf(int hp, string why = "被队友在篝火")
        {
            try
            {
                var p = Player();
                if (p == null) return;

                int max = MaxHp();
                int want = hp;
                if (max > 0 && want > max) want = max;
                if (want < 1) want = 1;

                _setHp.Invoke(p, new object[] { want });
                RestoreAlive(p);
                SelfDown = false;
                PublishDownNow(false);
                _reviveGuardHp = want;
                _reviveGuardUntil = (float)CoopClock.Seconds + 3f;
                _loggedWaiting = false;
                _downHadCompany = false;
                DiceCoopPlugin.Log?.LogInfo($"[Coop][死亡] {why} 复活：{want} / {max}");
                RestoreEndTurnButton();
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 复活自己失败：" + ex.Message);
            }
        }

        internal static void Reset()
        {
            SelfDown = false;
            DownCount = 0;
            _loggedWaiting = false;
            _downHadCompany = false;
            _downAt = 0f;
            _defeatFired = false;
            _nativeGameOverAllowed = false;
        }

        internal static string DebugState() =>
            $"倒下={SelfDown} 次数={DownCount} 复活血量={RevivePercent}% 血={Hp()} 怪={(AnyEnemy() ? "在" : "清")} 队友活={TeammateAlive()}";

        /// <summary>
        /// 第 18 轮修复：`BattleManager.CheckWinOrLose()` 在每个命令完成后都会被调（PlayerCommandHandler.ExecuteNewCommand）。
        /// 原版里玩家一死 → `new CommandBattleOver(false)` → `CommandGameOver` 把 `_isGameOver` 置真、清队列、停帧，循环结束。
        /// 联机里我们为了"队友活着就不算输"拦掉了 `CommandGameOver`；于是 `_isGameOver` 永远 false、`isDead` 永远 true：
        /// 每个命令完成后都再 `new CommandBattleOver(false)`（4 帧后执行完、拦截 GameOver、再 CheckWinOrLose…），
        /// 队列永远有 1 条 `CommandBattleOver`、`GetIsCommandBusy` 永远 true，其他命令都执行不了、回合号永远停在死亡那一回合。
        /// 日志实证（r17 01:54:19–01:55:07 A 端）：`命令忙=1(1)` 持续 48 秒，`1 条：CommandBattleOver`，Turn 一直 5，
        /// 而 B 已到 Turn 6/7/8；同时 TurnGate 每 5 秒“无守卫再推一次 PlayerEndTurnMainPhase”也无效。
        /// 修法：本端已经倒下、还有活着的队友时，直接跳过判负分支（不构造 BattleOver），让原生回合/阶段链继续走；
        /// 活人清完怪后由 DeathSync.Tick 的“同场打完自动复活”把本端救起。全员倒下/无队友时照旧放行，不影响原生失败结算。
        /// </summary>
        internal static bool CheckWinOrLosePrefix()
        {
            try
            {
                if (!Ready || !InRun()) return true;
                // 只在本机角色血已归零时接管（不依赖 SelfDown 是否已被 Tick 置真：死亡当帧可能还没轮到 Tick）。
                if (Hp() > 0) return true;
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return true;      // 单人：完全按原版
                if (!TeammateAlive()) return true;                       // 全员倒下/只剩自己：让原版 GameOver 正常走
                float now = (float)CoopClock.Seconds;
                if (now - _lastDownWinSkipLog > 2f)
                {
                    _lastDownWinSkipLog = now;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 我已倒下但队友还活着 → 跳过原版判负（不再生成 CommandBattleOver；继续本端阶段推进，等队友打完后自动复活）");
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static float _lastDownWinSkipLog = -999f;

        internal static void Install(Harmony harmony)
        {
            Resolve();
            if (!Ready) return;

            try
            {
                var ctor = _gameOverType.GetConstructors(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                int hung = 0, failed = 0;
                foreach (var c in ctor)
                {
                    try
                    {
                        harmony.Patch(c,
                            prefix: new HarmonyMethod(typeof(DeathSync).GetMethod(
                                nameof(GameOverPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                        hung++;
                    }
                    catch { failed++; }
                }

                DiceCoopPlugin.Log?.LogInfo($"[Coop] ✔ 死亡语义：挂了 {hung} 个 GameOver 构造函数前缀（失败 {failed}）");

                // 只拦构造函数会漏一半：`BattleFieldConfigStandard.PlayerDeathConsequence`
                // 是先 `new CommandGameOver()` 再 `await gameOver.Execute()`（IL 实证）。
                // 构造函数被拦 → 这条命令不会进队列 → 那个 await 永远等不到结果
                // → `CommandBattleOver` 卡在队列里（实测日志"命令队列已经忙了 20 秒以上"）。
                // 所以 Execute 也要拦：直接返回一个已完成的任务，让整条链正常收尾。
                var exec = _gameOverType.GetMethod("Execute",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (exec != null)
                {
                    harmony.Patch(exec, prefix: new HarmonyMethod(typeof(DeathSync).GetMethod(
                        nameof(GameOverExecutePrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                    DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 死亡语义：Game Over 的执行链已短路（不会再卡住命令队列）");
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 死亡语义挂载失败：" + ex.Message);
            }

            // 第 18 轮：拦掉"我已倒下但队友还活着"时原版判负产生的 CommandBattleOver 死循环。
            try
            {
                var bmType = StaticReferences.GameAssembly().GetType("Combat.BattleWorld.BattleManager");
                var cw = bmType?.GetMethod("CheckWinOrLose",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (cw != null)
                {
                    harmony.Patch(cw, prefix: new HarmonyMethod(typeof(DeathSync).GetMethod(
                        nameof(CheckWinOrLosePrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                    DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 死亡语义：CheckWinOrLose 判负分支已接管（倒下但队友活着时不生成 CommandBattleOver）");
                }
                else DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 找不到 BattleManager.CheckWinOrLose，判负循环防护未挂上");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][死亡] 判负循环防护挂载失败：" + ex.Message);
            }

            // "独自倒下 → 这场战斗按失败收场、节点不打勾"（用户 m02425）
            try { BattleAbort.Install(harmony); }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop] 放弃战斗挂载失败：" + ex.Message); }

            // 全员倒下、战斗被拆掉之后，鼠标离开怪时游戏自己的伤害预览 UI 会空引用（用户 m04918）
            try { DamagePreviewGuard.Install(harmony); }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop] 伤害预览守卫挂载失败：" + ex.Message); }

            // ★ 用户 m05077：不要拿定时器去算"同场还有没有活人" —— 这个答案只在**别人状态变化**时才会变，
            //   所以挂在 `PlayerStateSync.Changed` 上：谁倒了、谁掉线、谁血归零，报文一到就当场重算。
            try
            {
                PlayerStateSync.Changed += OnPeerStateChanged;
                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 死亡语义：同场活人数按队友状态变化事件重算（不再定时轮询）");
            }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop] 订阅队友状态失败：" + ex.Message); }
        }

        /// <summary>队友状态变了（血量/倒下/进出战斗/节点）→ 当场看"同场还有没有活人"。</summary>
        private static void OnPeerStateChanged(int seat)
        {
            try { RecheckCompany(seat); } catch { }
        }

        /// <summary>
        /// 重新判定"还能不能等这场打赢"。
        ///
        /// 只在一个条件下会变：同场活人数从 >0 变成 0（那几个人也倒了 / 走了）。
        /// 事件驱动调用（`PlayerStateSync.Changed`），Tick 里也留一次当兜底。
        /// </summary>
        internal static void RecheckCompany(int seat = -1)
        {
            if (!Ready || !SelfDown || !_downHadCompany) return;

            // ★ 用户 m05296：这里也必须用倒下那一刻记下的 `_downBattleId`。
            //   用 `AliveWithMe`（从 `LocalBattleId` 推）的话，我一倒下它就归零，
            //   于是人一倒、几帧后就自我宣布"同场没活人了"，整场打完也没人来扶。
            int alive = BattleScope.AliveIn(_downBattleId) - 1;
            if (alive < 0) alive = 0;
            if (alive > 0) return;

            _downHadCompany = false;
            DiceCoopPlugin.Log?.LogInfo("[Coop][死亡] 同场已经没有活人了"
                + (seat >= 0 ? "（P" + seat + " 的状态变了）" : "") + " → 不再等这场打赢，改按失败收场");
            BattleAbort.Tick();
        }
    }
}
