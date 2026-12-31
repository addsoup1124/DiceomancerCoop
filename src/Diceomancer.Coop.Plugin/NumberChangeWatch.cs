using System;
using System.Reflection;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 「玩家用骰子改数字」这一个动作的**生命周期**，给 <see cref="CastSync.LocalNumberActionInProgress"/> 当判据。
    ///
    /// 用户 m05892/m05905 定的口径：**玩家动手造成的**才上报，游戏自己结算出来的不上报。
    /// 出牌走的是另一条路（命令镜像，不看这里），骰子改数得靠这里：
    /// 玩家把手里的骰子拖到界面上某个数上 → 游戏起一条子命令
    /// （`Command.SubCommandChangeRNumber` / `SubCommandAddSubRNumber`）→ 那条子命令内部才去写 `RNumber`。
    ///
    /// 这条子命令的起止在原版里都是可观测的**对象状态**，所以这里不挂钩子、也不计时，直接读：
    ///   · 构造函数把 `this` 塞进 `PlayerCommandHandler` 的子命令队列
    ///     （`SubCommandChangeRNumber` 走 `addToQueue=true` 那支、`SubCommandAddSubRNumber` 无条件），
    ///     所以“还排在 `_subCommandsQueue` 里” = 动作已开始、还没轮到它；
    ///   · `PlayerCommandHandler.Update` 把它取出、赋给 `_executingSubCommand` 再 await：
    ///     动画 → 前置等待 → `ResolveSubCommand`（真正写数）→ 收尾延时 → `UniTask.Yield` 全部跑完，
    ///     才把 `_executingSubCommand` 置空；所以 `IsExecutingCertainSubCommand(它)` = 动作正在执行。
    ///   · 那次改数所属的**同一条命令**还没收尾：子命令跑完后 `_executingSubCommand` 会先置空，
    ///     同一手牌里随后的伤害/死亡/收尾子命令仍在那条 `ICommand` 里，这段变化同样是这次动作的后果。
    ///     有意放宽到“同一条命令”：少报（我改了数、队友那边没变）比多报（只是拒绝对面的回声）代价大。
    ///
    /// 三条都消失的那一刻就是“动作真正结束”——由游戏自己的队列决定，不靠秒数。
    /// 也就不存在“开了不关”：每次问都重新读原生队列，读不到就是结束了。
    ///
    /// 不挂 `RNumber.SetNumberRegular` 的原因：那里分不出“谁改的”——怪物 AI 每回合自增
    /// 能力层数、结算时扣囤积，走的也是同一个写入点。
    /// </summary>
    internal static class NumberChangeWatch
    {
        /// <summary>和“改数动作”生命周期相关的子命令类型（原版里只有前两个存在，解析不到就跳过）。</summary>
        private static readonly string[] TypeNames =
        {
            "SubCommandChangeRNumber",
            "SubCommandAddSubRNumber",
            "SubCommandChooseAndChangeRNumber",
        };

        private static readonly System.Collections.Generic.List<Type> SubCommandTypes =
            new System.Collections.Generic.List<Type>(TypeNames.Length);

        /// <summary>反射解析的重试预算：只是免得“类型还没加载”时每次写入都白扫一遍，与正确性判据无关。
        /// 用完还解析不出来就认定判据不可用：打一条 Error 并停手（见 <see cref="GiveUp"/>）。</summary>
        private const int MaxResolveAttempts = 8;

        private static int _resolveAttempts;
        private static bool _resolved;
        private static bool _unavailable;            // 解析彻底失败（已报过错）：之后一律 false，不再刷日志
        private static FieldInfo _instanceField;      // PlayerCommandHandler.Instance（静态字段）
        private static MethodInfo _executingCheck;    // PlayerCommandHandler.IsExecutingCertainSubCommand(Type)
        private static FieldInfo _queueField;         // PlayerCommandHandler._subCommandsQueue（Queue<SubCommand>）
        private static FieldInfo _currentCommandField;// PlayerCommandHandler._executingCommand（当次命令）

        /// <summary>那次改数所属的命令对象（`PlayerCommandHandler._executingCommand` 的那一个）。
        /// 同一条命令收尾前的写入都算这次动作的后果；命令换了或置空，这个引用就作废。</summary>
        private static object _commandChain;

        internal static void Install(HarmonyLib.Harmony harmony)
        {
            // 不挂构造函数补丁：动作的起止直接读 PlayerCommandHandler 的原生状态（见 ActionInProgress）。
            Resolve();
            if (_resolved)
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][数字] 改数动作生命周期已接上：" + SubCommandTypes.Count + " 个子命令类型" +
                    "（判据 = 原生子命令还在排队 / 还在执行 / 同一条命令还没收尾，无计时）");
            }
            else if (!_unavailable)
            {
                DiceCoopPlugin.Log?.LogWarning(
                    "[Coop][数字] 改数动作生命周期暂时没接上（没解析到 PlayerCommandHandler），后续写入时再试");
            }
        }

        /// <summary>
        /// 「玩家用骰子改数」这个动作此刻是否还在进行 —— 读原生状态，没有计时成分。
        ///
        /// 三条命中任意一条就算进行中：
        ///   1. 改数子命令**还在队列里**（已构造、还没轮到它）；
        ///   2. 改数子命令**正在执行**（`IsExecutingCertainSubCommand`：动画/前置等待/写数/收尾延时都算）；
        ///   3. 那次改数所属的**同一条命令还没收尾**（`_executingCommand` 还是同一个对象）。
        ///
        /// 第 3 条是刻意的放宽：子命令跑完（post-delay + `UniTask.Yield` 之后）`_executingSubCommand`
        /// 就先置空了，可同一手牌里还有伤害/死亡/收尾子命令要跑，它们造成的敌人状态变化同样是
        /// “玩家刚才那一手造成的”，少了它就会少报（我改了数、队友那边没变）。
        ///
        /// “同一条命令”用引用相等判定，是因为 `_executingCommand` 里放的是每次动作现 `new` 出来的
        /// 命令对象：`Command.*` 下没有任何池化/复用/Reset 代码，`ICommand` 本身也没有 Id/序号成员
        /// （要真有池化，这里连可用的序号都拿不到，只能退回引用）。命令被置空或换成别的对象，
        /// 引用立刻不再相等，标记随之失效。
        /// </summary>
        internal static bool ActionInProgress
        {
            get
            {
                if (_unavailable) return false;      // 解析失败已经报过错：安静返回 false，不再刷日志

                try
                {
                    Resolve();
                    if (!_resolved) return false;

                    object handler = _instanceField.GetValue(null);
                    if (handler == null) return false;          // 还没进战斗

                    object command = _currentCommandField != null
                        ? _currentCommandField.GetValue(handler)
                        : null;

                    if (ExecutingOneOf(handler) || QueuedOneOf(handler))
                    {
                        _commandChain = command;            // 记住这次动作属于哪条命令
                        return true;
                    }

                    if (command == null || !ReferenceEquals(command, _commandChain))
                    {
                        _commandChain = null;               // 命令已收尾，或换成了别的动作
                        return false;
                    }

                    return true;                            // 同一条命令，还在收尾
                }
                catch
                {
                    // 采集失败绝不影响游戏自己的改数
                }

                return false;
            }
        }

        private static bool ExecutingOneOf(object handler)
        {
            for (int i = 0; i < SubCommandTypes.Count; i++)
            {
                if ((bool)_executingCheck.Invoke(handler, new object[] { SubCommandTypes[i] })) return true;
            }

            return false;
        }

        private static bool QueuedOneOf(object handler)
        {
            if (_queueField == null) return false;          // 队列读不到就只剩“正在执行”和“同一条命令”
            var queue = _queueField.GetValue(handler) as System.Collections.IEnumerable;
            if (queue == null) return false;
            foreach (object sub in queue)
            {
                if (sub == null) continue;
                Type actual = sub.GetType();
                for (int i = 0; i < SubCommandTypes.Count; i++)
                {
                    if (actual == SubCommandTypes[i]) return true;
                }
            }

            return false;
        }

        /// <summary>解析原生类型/字段。失败只让判据恒为 false（不上报），不抛给游戏；重试预算用完后报 Error。</summary>
        private static void Resolve()
        {
            if (_resolved || _unavailable) return;
            _resolveAttempts++;

            string missing;
            try
            {
                missing = TryResolveOnce();
            }
            catch (Exception ex)
            {
                missing = "反射抛异常：" + ex.GetType().Name + " " + ex.Message;
            }

            if (missing == null)
            {
                _resolved = true;
                return;
            }

            if (_resolveAttempts >= MaxResolveAttempts) GiveUp(missing);
        }

        /// <summary>解析一次：成功返回 null，失败返回“缺什么”（给 Error 日志用）。</summary>
        private static string TryResolveOnce()
        {
            if (SubCommandTypes.Count == 0)
            {
                foreach (string typeName in TypeNames)
                {
                    var type = FindType(typeName);
                    if (type != null && !SubCommandTypes.Contains(type)) SubCommandTypes.Add(type);
                }
            }

            var handler = FindType("PlayerCommandHandler");
            if (handler == null) return "找不到 Command.PlayerCommandHandler";
            if (SubCommandTypes.Count == 0)
                return "找不到改数子命令类型（" + string.Join(" / ", TypeNames) + "）";

            if (_instanceField == null)
            {
                _instanceField = handler.GetField("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }

            if (_executingCheck == null)
            {
                _executingCheck = handler.GetMethod("IsExecutingCertainSubCommand",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(Type) }, null);
            }

            if (_queueField == null)
            {
                // 读不到只是让“已排队”这一条降级，不算判据失败
                _queueField = handler.GetField("_subCommandsQueue",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }

            if (_currentCommandField == null)
            {
                _currentCommandField = handler.GetField("_executingCommand",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }

            var missing = new System.Collections.Generic.List<string>(3);
            if (_instanceField == null) missing.Add("PlayerCommandHandler.Instance（静态字段）");
            if (_executingCheck == null) missing.Add("PlayerCommandHandler.IsExecutingCertainSubCommand(Type)");
            if (_currentCommandField == null) missing.Add("PlayerCommandHandler._executingCommand（私有字段）");
            if (missing.Count == 0) return null;

            return string.Join("、", missing.ToArray());
        }

        /// <summary>判定判据不可用：只报一次 Error，之后 ActionInProgress 直接返回 false 且不再刷日志。</summary>
        private static void GiveUp(string missing)
        {
            if (_unavailable) return;
            _unavailable = true;

            DiceCoopPlugin.Log?.LogError(
                "[Coop] ✖ 改数动作判据解析失败（" + _resolveAttempts + " 次）：" + missing +
                " —— 敌人身上的数字将不再向队友同步");
        }

        private static Type FindType(string name)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException e) { types = e.Types; }
                    catch { continue; }

                    if (types == null) continue;
                    foreach (var t in types)
                        if (t != null && string.Equals(t.Name, name, StringComparison.Ordinal))
                            return t;
                }
            }
            catch
            {
            }

            return null;
        }
    }
}
