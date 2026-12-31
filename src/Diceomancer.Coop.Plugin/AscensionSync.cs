using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>局内进阶等级的数值（可以进临时态，所以传的是"当前显示值"）。</summary>
    [Serializable]
    internal class AscensionAction
    {
        public int Level;
        public int FromPeer = -1;
    }

    /// <summary>
    /// **局内**进阶等级（右上角那个"19"）的同步。用户 m02953 / m02982 明确区分了两件事：
    ///
    ///   · **进游戏前**：准备房间里的开进阶是"房间设置"，以房主为准（`RoomSettings.AscensionLevel`，
    ///     客人被 `AscensionControl.SetLevel` 拉到房主的数）；
    ///   · **进游戏后**：那是**共享数值**，跟敌人强度直接挂钩，两端必须一模一样 ——
    ///     这时不是"听谁的设置"，而是数据同步：谁改了（骰子能改它）就广播，另一边照着写。
    ///
    /// ── 为什么是"变动才广播"，不是每几秒读一次（用户 m03095）─────────────
    /// 用户原话：「你为啥总要做每几秒读一次啊？这不就是骰子修改吗？变动再广播，再传回确认不就好了？」
    /// 对。这个数字和怪血是同一个落点：整个游戏写 `RNumber` 只有一个入口
    /// `RNumber.SetNumberRegular(int, bool)`，而 `EnemyHpSetSync` 已经在那儿挂了后置补丁。
    /// 所以进阶**不需要轮询** —— 挂同一个补丁，认一下"这个实例是不是 AscensionManager 的那个数字"，
    /// 是就广播，不是就当没看见（怪血那条路照旧走）。
    ///
    /// 数据落点（IL 实录 `World.AscensionManager`）：
    ///   · `AscensionManager.Instance`（静态字段）
    ///   · `ascensionRNumber`（`RollNumber.RNumber`）—— `AscensionInitialize()` 用
    ///     `SetNumberRegular(GetStoryMarkerProgress("AscensionLevel"), 0)` 写进去，
    ///     读当前值是 `GetCollapsedNumber(1)`，写完调 `RefreshAscensionLevel` 刷新那栏。
    ///
    /// 那次开局写入也会触发补丁：正好拿来当"基线"，房主顺手把数值广播下去
    /// （客人如果被自己没解锁的上限卡住，就靠这一条拉回来）；客人只记基线，不往回改。
    /// </summary>
    internal static class AscensionSync
    {
        private static bool _resolved, _failed;
        private static Type _mgrType;
        private static FieldInfo _instField, _numField;
        private static MethodInfo _refresh;

        private static MethodInfo _getCollapsed, _setRegular;
        private static object _regularArg2 = 0;   // SetNumberRegular 第二个参数：bool 还是 int（按反射拿到的实际类型）
        private static object _collapsedArg = true;  // GetCollapsedNumber 参数：实测是 bool

        /// <summary>正在应用对端数值：这条写入不再广播回去（防回环）。</summary>
        private static bool _applying;

        /// <summary>最后一次"公认"的数值；-1 表示这一局还没见过（还没进过局/还没开局）。</summary>
        private static int _last = -1;

        /// <summary>上一个局里的 <c>AscensionManager</c>：换了实例就是新的一局，基线要重来。</summary>
        private static object _lastMgr;

        /// <summary>
        /// 这个数值是不是"开局基线"（`AscensionInitialize` 那次写入）。
        ///
        /// 基线**只由房主钉一次**：客人的上限可能比自己解锁的低，让他把基线推回去
        /// 会把房主的数改掉。之后的"骰子改了它"谁都广播。
        /// </summary>
        private static bool _baseline;

        /// <summary>StatePusher 的键（const string，不拼串，零分配）。</summary>
        private const string Key = StatePusher.KeyAscension;

        internal static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                _mgrType = asm.GetType("World.AscensionManager");
                if (_mgrType == null) { _failed = true; return; }

                const BindingFlags Any =
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

                _instField = _mgrType.GetField("Instance", Any);
                _numField = _mgrType.GetField("ascensionRNumber", Any);
                _refresh = _mgrType.GetMethod("RefreshAscensionLevel", Any, null, Type.EmptyTypes, null);

                if (_instField == null || _numField == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ✘ 进阶同步：AscensionManager 字段没找全");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop] ✔ 进阶同步：已就绪（挂在 RNumber 写入点上，进阶被改就广播，不做轮询）");
                StatePusher.MarkDirty(Key);   // 登记 key
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 进阶同步初始化失败：" + ex.Message);
            }
        }

        /// <summary>场上的 <c>AscensionManager</c>；不在局里时是 null（每次现取，它随场景重建）。</summary>
        private static object Manager()
        {
            if (_instField == null) return null;
            try
            {
                var o = _instField.GetValue(null);
                if (o is UnityEngine.Object uo && uo == null) return null;
                return o;
            }
            catch { return null; }
        }

        /// <summary>进阶数字那个 <c>RNumber</c> 组件。</summary>
        private static object Number(object mgr)
        {
            if (mgr == null || _numField == null) return null;
            try { return _numField.GetValue(mgr); }
            catch { return null; }
        }

        /// <summary>把 <c>RNumber</c> 的两个方法按"运行时类型"缓存起来（第一次拿到实例时才知道类型）。</summary>
        private static bool Bind(object num)
        {
            if (num == null) return false;
            if (_getCollapsed != null && _setRegular != null) return true;
            try
            {
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var t = num.GetType();

                foreach (var m in t.GetMethods(Any))
                {
                    if (m.Name != "GetCollapsedNumber") continue;
                    var ps = m.GetParameters();
                    // ★ 2026-10-22 18:5x：签名实测是 **`int GetCollapsedNumber(Boolean)`**
                    //   （方法表签名 `20 01 08 02` = 1 参、返回 int32、参数 bool），
                    //   以前按 `(int)` 匹配 ⇒ 永远找不到 ⇒ 每局开局都打"RNumber 方法没找全"，
                    //   进阶的局内同步实际上是死的。现在两种都认。
                    if (ps.Length == 1 && m.ReturnType == typeof(int)
                        && (ps[0].ParameterType == typeof(bool) || ps[0].ParameterType == typeof(int)))
                    {
                        _getCollapsed = m;
                        _collapsedArg = ps[0].ParameterType == typeof(bool) ? (object)true : 1;
                        break;
                    }
                }

                foreach (var m in t.GetMethods(Any))
                {
                    if (m.Name != "SetNumberRegular") continue;
                    var ps = m.GetParameters();
                    // IL 实录：`SetNumberRegular(Int32 value, Boolean reInitialize)` ——
                    // 第二个参数是 **bool**，以前这里写的是 int，于是永远匹配不上，
                    // 日志打"RNumber 方法没找全，局内同步关闭"（用户 m03555 实测发现进阶不同步）。
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(int))
                    {
                        _regularArg2 = ps[1].ParameterType == typeof(bool) ? (object)false : 0;
                        _setRegular = m;
                        break;
                    }
                }

                if (_getCollapsed == null || _setRegular == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][进阶] RNumber 方法没找全，局内同步关闭");
                    return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>当前进阶等级；读不到返回 -1（不在局里 / 界面没这栏）。</summary>
        internal static int Level()
        {
            Resolve();
            if (_failed) return -1;
            var num = Number(Manager());
            if (num == null || !Bind(num)) return -1;
            try { return (int)_getCollapsed.Invoke(num, new object[] { _collapsedArg }); }
            catch { return -1; }
        }

        /// <summary>把进阶等级写成 <paramref name="level"/>，并让右上角那栏刷新。</summary>
        internal static bool SetLevel(int level)
        {
            Resolve();
            if (_failed) return false;
            var mgr = Manager();
            var num = Number(mgr);
            if (num == null || !Bind(num)) return false;
            try
            {
                if (Level() == level) return true;
                _applying = true;
                try { _setRegular.Invoke(num, new object[] { level, _regularArg2 }); }
                finally { _applying = false; }
                try { _refresh?.Invoke(mgr, null); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][进阶] 写入失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 写入点回调（由 `EnemyHpSetSync.Postfix` 转发，即 `RNumber.SetNumberRegular` 之后）。
        /// 只认"进阶那一个实例"，别的 RNumber（怪血、伤害、法力……）一律不管。
        /// </summary>
        internal static void OnNumberWritten(object num)
        {
            try
            {
                Resolve();
                if (_failed || num == null) return;

                // 骰子改"战斗百科里的数值"和改进阶走的是同一条写入点（`RNumber.SetNumberRegular`）。
                // 顺手让规则同步去核一遍 —— 它只在被点名的时候才读规则表，不会被这条拖成轮询。
                RuleSync.NotePossibleChange();

                var mgr = Manager();
                var asc = Number(mgr);
                if (asc == null || !ReferenceEquals(asc, num)) return;

                // 换了一局（管理器实例变了）：上一局的基线作废
                if (!ReferenceEquals(_lastMgr, mgr))
                {
                    _lastMgr = mgr;
                    _last = -1;
                }

                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.RosterCount <= 1) return;

                if (!Bind(num)) return;
                int now = (int)_getCollapsed.Invoke(num, new object[] { _collapsedArg });
                if (now < 0) return;

                // 正在应用对端数值：只更新基线，不再发回去
                if (_applying)
                {
                    _last = now;
                    _baseline = false;   // 对端给的值就是"公认值"，之后重发它也安全
                    return;
                }

                // 第一次见到（这一局的 AscensionInitialize 写入）：记基线；房主顺手钉一次数值。
                if (_last < 0)
                {
                    _last = now;
                    _baseline = true;
                    if (DiceCoopPlugin.LocalPeerIndex == 0)
                    {
                        StatePusher.MarkDirty(Key);
                        DiceCoopPlugin.Log?.LogInfo($"[Coop][进阶] 开局数值定为 {now}，广播给其他人");
                    }
                    return;
                }

                if (now == _last) return;

                _last = now;
                _baseline = false;
                StatePusher.MarkDirty(Key);
                DiceCoopPlugin.Log?.LogInfo($"[Coop][进阶] 进阶等级变成 {now}（骰子改的），广播出去");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][进阶] 变更处理失败：" + e.Message);
            }
        }

        /// <summary>
        /// 脏了才发（零开销：没脏就是一次 HashSet.Remove）。
        ///
        /// 原来这里排着"开局后 +1.5 秒 / +3.5 秒各补发一次"（怕客人还没加载完）。
        /// 现在不需要了：有人加入时 <see cref="StatePusher.ForceAll"/> 会把这条也置脏，
        /// 于是"新来的客人"和"还在加载的客人"由同一套机制兜住，不用再猜时刻。
        /// </summary>
        internal static void Tick()
        {
            if (!StatePusher.Consume(Key)) return;
            if (_last < 0) return;

            // 开局基线只由房主钉；客人重发自己的基线会把房主的数盖回去
            if (_baseline && DiceCoopPlugin.LocalPeerIndex != 0) return;

            if (DiceCoopPlugin.Runtime == null || DiceCoopPlugin.Runtime.RosterCount <= 1) return;
            Sync.Send(new AscensionAction { Level = _last, FromPeer = DiceCoopPlugin.LocalPeerIndex });
            DiceCoopPlugin.Log?.LogInfo($"[Coop][进阶] 广播进阶等级 {_last}");
        }

        internal static ExecuteOutcome ApplyRemote(AscensionAction act)
        {
            try
            {
                if (_failed || act == null) return ExecuteOutcome.Discarded;
                if (act.Level < 0) return ExecuteOutcome.Discarded;
                if (Level() == act.Level)
                {
                    _last = act.Level;
                    _baseline = false;
                    return ExecuteOutcome.Applied;
                }

                if (!SetLevel(act.Level)) return ExecuteOutcome.Discarded;

                _last = act.Level;   // 别把自己刚应用的结果又发回去
                _baseline = false;
                DiceCoopPlugin.Log?.LogInfo(
                    $"[Coop][进阶] 按 P{act.FromPeer} 的内容把进阶等级改成 {act.Level}");
                return ExecuteOutcome.Applied;
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][进阶] 应用失败：" + e.Message);
                return ExecuteOutcome.Discarded;
            }
        }

        internal static void Reset()
        {
            _applying = false;
            _last = -1;
            _lastMgr = null;
            _baseline = false;
            StatePusher.MarkDirty(Key);   // 新一局要重新对齐
        }
    }
}
