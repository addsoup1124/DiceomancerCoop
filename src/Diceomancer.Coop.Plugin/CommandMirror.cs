using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Diceomancer.Coop;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    // ══════════════════════════════════════════════════════════════════
    //  通用命令镜像：把游戏自己的命令原样搬到对端重建
    //
    //  ── 为什么是这个方案 ──────────────────────────────────────────
    //  实测确认：**95 个命令的构造函数末尾都自己调
    //  `PlayerCommandHandler.Instance.AddCommand(this, causeBusy)`** —— 构造即入队。
    //  也就是说"玩家做出的每一个决定"最终都变成一个命令对象，喂给同一个队列。
    //
    //  于是同步的最省事做法不是"理解每个命令"，而是：
    //    1. 在构造函数**入口**截下它的实参（Harmony `__args`），按对象身份存起来
    //    2. `AddCommand` 进来时按**引用相等**取回同一份实参 → 编成可传输的值
    //    3. 对端用同样的实参调**同一个构造函数** → 构造函数自己会入队、自己做副作用
    //
    //  这条路把"解析字段名"这件事彻底绕开了（`CommandEndTurn` 的形参叫
    //  `fromPlayerStandardEndTurn`、字段却叫 `_isFromPlayer`，按字段名猜必错）。
    //
    //  ── 不做什么 ────────────────────────────────────────────────
    //  只镜像"玩家输入产生的命令"（见 <see cref="SyncPolicy"/>）。
    //  出牌以外的**下游命令**（伤害、抽牌、意图触发、阶段推进…）两端执行同一条命令时
    //  会各自展开，重复同步等于加倍。
    // ══════════════════════════════════════════════════════════════════

    /// <summary>一个构造实参的可传输形态。</summary>
    [Serializable]
    internal class MirrorArg
    {
        /// <summary>种类，见 <see cref="MirrorKind"/>。</summary>
        public int Kind;

        /// <summary>整数 / 枚举 / 布尔 / 字符。</summary>
        public long L;

        /// <summary>浮点。</summary>
        public double D;

        /// <summary>字符串；<see cref="MirrorKind.Asset"/> 时是 "类型全名|资源名"。</summary>
        public string S;

        /// <summary>第一个标识（卡牌内容 ID / 敌人战斗唯一 ID / 节点 sectionIndex / 遗物名下标）。</summary>
        public int Id;

        /// <summary>第二个标识（手牌下标 / 节点 nodeIndex / 意图槽位）。</summary>
        public int Id2 = -1;
    }

    /// <summary>一条待重建的命令。</summary>
    [Serializable]
    internal class MirrorCommand
    {
        /// <summary>命令类型的全名，例如 <c>Command.CommandEndTurn</c>。</summary>
        public string Type;

        /// <summary>构造实参，顺序与构造函数签名一致。</summary>
        public MirrorArg[] Args;

        /// <summary>0 = 走 <c>AddCommand</c>，1 = 走 <c>InsertCommand</c>（插到队首）。</summary>
        public int Insert;

        /// <summary>就是构造函数的第二个实参含义（是否让队列进入忙状态）。</summary>
        public bool CauseBusy;

        /// <summary>人类可读，只用于日志。</summary>
        public string Note;
    }

    internal static class MirrorKind
    {
        internal const int Null = 0;
        internal const int Int = 1;
        internal const int Float = 2;
        internal const int Str = 3;

        /// <summary>`Card.CardBase`，靠卡牌内容 ID 定位。</summary>
        internal const int Card = 10;
        /// <summary>`Combat.CharacterEnemy`，靠 `GetEnemyBattleUniqueID()` 定位。</summary>
        internal const int Enemy = 11;
        /// <summary>玩家角色（本作只有一个 `CharacterPlayer`）。</summary>
        internal const int Player = 12;
        /// <summary>`World.NewMap.MapNode`，靠 `NodeID(sectionIndex, nodeIndex)` 定位。</summary>
        internal const int MapNode = 13;
        /// <summary>`EnemyIntentionBase`，靠（敌人 ID, 意图槽位）定位。</summary>
        internal const int Intention = 14;
        /// <summary>ScriptableObject 数据资源（RelicInfo / StorySo / EnemyIntentionInfo …），靠资源名定位。</summary>
        internal const int Asset = 15;
        /// <summary>`DiceUtilities.Dice`，靠它的 `DiceType` 枚举值定位（骰子就是面数，枚举值即身份）。</summary>
        internal const int Dice = 16;
        /// <summary>`RollNumber.RNumber`，靠（持有者种类, 持有者 ID）定位。</summary>
        internal const int RNumber = 17;

        /// <summary>表达不了 —— 这条命令就不同步，日志里点名。</summary>
        internal const int Unsupported = 99;
    }

    /// <summary>
    /// 命令镜像引擎本体。
    ///
    /// 生命周期：<see cref="Install"/> 一次性给所有命令构造函数挂前缀 →
    /// 每次玩家操作，<see cref="OnCommandEnqueued"/> 截获实参并广播 →
    /// 对端 <see cref="ApplyRemote"/> 用同一份实参调同一个构造函数。
    /// </summary>
    internal static class CommandMirror
    {
        internal static bool Enabled = true;

        /// <summary>已挂上前缀的构造函数数量（启动时打印）。</summary>
        internal static int PatchedCtors { get; private set; }

        internal static int BroadcastCount { get; private set; }
        internal static int RebuiltCount { get; private set; }
        internal static int SkippedCount { get; private set; }

        private static bool _installed;

        // ── 构造实参的暂存 ────────────────────────────────────────
        //
        // 必须按**引用相等**配对：命令 A 的构造函数里可能又造了命令 B
        // （`CommandMoveToNewChapter` 就会 new 一个 `CommandSceneTransitAnimation`），
        // B 自己的构造/入队会先发生。用一个栈式列表按实例配对，嵌套也不会串味。

        private sealed class Pending
        {
            public object Instance;
            public object[] Args;
            public int Which;   // 0 = AddCommand，1 = InsertCommand
        }

        [ThreadStatic] private static List<Pending> _pending;

        private const int MaxPending = 64;

        /// <summary>构造函数前缀：记下这个实例和它的实参。</summary>
        internal static void CtorPrefix(object __instance, object[] __args)
        {
            if (!Enabled || __instance == null) return;

            var list = _pending ?? (_pending = new List<Pending>());
            if (list.Count >= MaxPending) list.RemoveAt(0);   // 理论上到不了，防御一下

            list.Add(new Pending { Instance = __instance, Args = __args, Which = 0 });
        }

        /// <summary>`InsertCommand` 前缀：标记这条是"插队"而不是"排队"。</summary>
        internal static void InsertPrefix(object command)
        {
            var p = Find(command);
            if (p != null) p.Which = 1;
        }

        private static Pending Find(object command)
        {
            var list = _pending;
            if (list == null || command == null) return null;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(list[i].Instance, command)) return list[i];
            }
            return null;
        }

        private static void Remove(Pending p)
        {
            var list = _pending;
            if (list == null || p == null) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(list[i], p)) { list.RemoveAt(i); return; }
            }
        }

        // ── 安装 ──────────────────────────────────────────────────

        /// <summary>
        /// 给游戏里**所有** ICommand 实现类型的构造函数挂前缀。
        ///
        /// 挂全部而不是只挂白名单里的那几个，理由很实际：
        ///  · 命令的入队点埋在构造函数里，不知道实参就没法重建
        ///  · 只挂白名单的话，以后想同步一个新命令还得重新编译
        ///  · 前缀本身只是往一个线程静态列表里塞一个引用，成本可以忽略
        /// </summary>
        internal static bool Install(Harmony harmony)
        {
            if (_installed) return true;

            var iface = StaticReferences.ICommandType;
            var asm = StaticReferences.GameAssembly();
            if (iface == null || asm == null)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 找不到 ICommand 或游戏程序集，命令镜像不可用");
                return false;
            }

            var prefix = typeof(CommandMirror).GetMethod(nameof(CtorPrefix),
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 枚举游戏类型失败：" + ex.Message);
                return false;
            }

            int ok = 0, fail = 0;
            foreach (var t in types)
            {
                if (t == null || t.IsAbstract || t.IsInterface || t.IsValueType) continue;
                bool isCmd;
                try { isCmd = iface.IsAssignableFrom(t); } catch { continue; }
                if (!isCmd) continue;

                foreach (var ctor in t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    try
                    {
                        harmony.Patch(ctor, prefix: new HarmonyMethod(prefix));
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        fail++;
                        if (fail <= 5)
                            DiceCoopPlugin.Log?.LogWarning($"[Coop] 挂构造前缀失败 {t.FullName}：{ex.Message}");
                    }
                }
            }

            // 顺带把 InsertCommand 也挂上，用来区分"排队"和"插队"
            try
            {
                var ins = StaticReferences.PlayerCommandHandlerType?.GetMethod("InsertCommand",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (ins != null)
                {
                    harmony.Patch(ins, prefix: new HarmonyMethod(typeof(CommandMirror).GetMethod(
                        nameof(InsertPrefix), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)));
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 挂 InsertCommand 前缀失败：" + ex.Message);
            }

            PatchedCtors = ok;
            _installed = ok > 0;
            DiceCoopPlugin.Log?.LogInfo($"[Coop] ✔ 命令镜像：挂了 {ok} 个构造函数前缀（失败 {fail}）");
            return _installed;
        }

        // ── 发送端 ────────────────────────────────────────────────

        /// <summary>
        /// 一个命令刚被入队：如果它属于"需要同步的玩家决定"，就编码并广播。
        ///
        /// 由 `CommandSync.AddCommandPrefix` 调用。**本端一律放行** ——
        /// 玩家自己的操作从来不等网络（用户定的规矩：本地立即执行 + 广播）。
        /// </summary>
        internal static bool OnCommandEnqueued(object command)
        {
            if (!Enabled || command == null) return true;

            // 正在"重建远端命令"的过程中，构造函数一返回就会自己入队 ——
            // 这条入队**绝对不能**再广播回去，否则两边会来回镜像同一件事：
            // 一次给骰子/护符，会被执行成两次（界面上就出现两个骰子、两个护符）。
            if (CommandSync.ApplyingRemote) return true;

            var type = command.GetType();

            // 先把暂存的构造实参取出来并**立刻清掉**，不管这条要不要同步 ——
            // 否则不同步的命令会一直堆在列表里，把真正要同步的那条挤掉。
            var p = Find(command);
            Remove(p);

            if (!SyncPolicy.ShouldSync(type.Name)) return true;

            var rt = CoopHooks.Current;
            if (rt == null) return true;

            if (p == null)
            {
                // 拿不到实参：要么这个构造函数没挂上前缀，要么被别处直接 new 出来又手动入队
                SkippedCount++;
                DiceCoopPlugin.Log?.LogWarning(
                    $"[Coop] 命令 {type.Name} 没有截到构造实参（构造函数可能没挂上），这条不同步");
                return true;
            }

            MirrorCommand msg;
            try { msg = Capture(command, p); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning($"[Coop] 编码 {type.Name} 失败：{ex.Message}");
                return true;
            }

            if (msg == null) return true;   // 记过日志了

            BroadcastCount++;
            DiceCoopPlugin.Log?.LogInfo($"[Coop] {(rt.IsHost ? "主机" : "客户端")}同步命令：{msg.Note}");

            // 顺序账本：把「这条已经在队列里的命令对象」和它的全局动作键绑起来。
            // 回调在 SubmitForeignAction 里、动作生效**之前**执行 —— 主机分支会同步执行自己，
            // 那时账本已经在记录执行顺序了，必须先认识这条命令。
            int gSrc, gOrd;
            bool submitted = rt.SubmitForeignAction(msg, CommandSync.NowMs(),
                                   (s, o) => OrderBook.Register(command, s, o), out gSrc, out gOrd);

            if (!submitted)
            {
                // 0.4.6.34：被提交门控拒绝（断链/身份不自洽/重对齐中）→ 不能让原命令入本地队列。
                // 0.4.6.34 的会话语义：交给调用方让 AddCommandPrefix return false 阻止原 AddCommand。
                DiceCoopPlugin.Log?.LogWarning("[Coop] 命令 " + type.Name + " 被本地提交门控拒绝，阻止入队");
                try { Banner.ShowReject("操作未发出：" + (rt.LastLocalRejectReason ?? "连接/状态未就绪") + "，请稍后重试", 3.5f); } catch { }
                return false;
            }
            return true;
        }

        /// <summary>把"命令实例 + 构造实参"编成可传输的镜像。</summary>
        private static MirrorCommand Capture(object command, Pending p)
        {
            var type = command.GetType();
            var args = p.Args ?? new object[0];

            var ctor = MatchCtor(type, args);
            if (ctor == null)
            {
                DiceCoopPlugin.Log?.LogWarning($"[Coop] {type.Name} 的构造函数与实参对不上（{args.Length} 个），不同步");
                return null;
            }

            var ps = ctor.GetParameters();
            var encoded = new MirrorArg[args.Length];
            var parts = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                var arg = Encode(args[i], ps[i].ParameterType);
                if (arg.Kind == MirrorKind.Unsupported)
                {
                    DiceCoopPlugin.Log?.LogWarning(
                        $"[Coop] {type.Name} 的第 {i + 1} 个实参（{ps[i].Name}: {ps[i].ParameterType.Name}）没法跨机表达，" +
                        "这条命令不同步");
                    return null;
                }
                encoded[i] = arg;
                parts.Add(Describe(arg));
            }

            return new MirrorCommand
            {
                Type = type.FullName,
                Args = encoded,
                Insert = p.Which,
                CauseBusy = true,
                Note = $"{type.Name}({string.Join(", ", parts)})"
            };
        }

        /// <summary>猜出这次用的是哪个构造函数：参数个数相同、且每个实参都能塞进对应形参。</summary>
        private static ConstructorInfo MatchCtor(Type type, object[] args)
        {
            ConstructorInfo best = null;
            int bestScore = -1;

            foreach (var c in type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                var ps = c.GetParameters();
                if (ps.Length != args.Length) continue;

                int score = 0;
                bool ok = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    var pt = ps[i].ParameterType;
                    if (args[i] == null)
                    {
                        if (pt.IsValueType && Nullable.GetUnderlyingType(pt) == null) { ok = false; break; }
                        score++;
                        continue;
                    }
                    // 形参类型必须真的能装下（枚举形参收到装箱的枚举值也成立）
                    if (!pt.IsInstanceOfType(args[i]) && pt != args[i].GetType()) { ok = false; break; }
                    score++;
                }
                if (!ok || score <= bestScore) continue;
                best = c; bestScore = score;
            }
            return best;
        }

        /// <summary>把一个实参编码成可传输形态。做不到就返回 Unsupported。</summary>
        private static MirrorArg Encode(object value, Type declared)
        {
            var arg = new MirrorArg { Kind = MirrorKind.Unsupported };
            if (value == null) { arg.Kind = MirrorKind.Null; return arg; }

            var t = value.GetType();

            if (t.IsEnum)
            {
                arg.Kind = MirrorKind.Int;
                arg.L = Convert.ToInt64(value);
                return arg;
            }

            switch (value)
            {
                case bool b: arg.Kind = MirrorKind.Int; arg.L = b ? 1 : 0; return arg;
                case byte x: arg.Kind = MirrorKind.Int; arg.L = x; return arg;
                case sbyte x: arg.Kind = MirrorKind.Int; arg.L = x; return arg;
                case short x: arg.Kind = MirrorKind.Int; arg.L = x; return arg;
                case ushort x: arg.Kind = MirrorKind.Int; arg.L = x; return arg;
                case int x: arg.Kind = MirrorKind.Int; arg.L = x; return arg;
                case uint x: arg.Kind = MirrorKind.Int; arg.L = x; return arg;
                case long x: arg.Kind = MirrorKind.Int; arg.L = x; return arg;
                case char x: arg.Kind = MirrorKind.Int; arg.L = x; return arg;
                case float x: arg.Kind = MirrorKind.Float; arg.D = x; return arg;
                case double x: arg.Kind = MirrorKind.Float; arg.D = x; return arg;
                case string x: arg.Kind = MirrorKind.Str; arg.S = x; return arg;
            }

            if (ObjectRefs.TryEncode(value, out arg)) return arg;

            arg.Kind = MirrorKind.Unsupported;
            return arg;
        }

        private static string Describe(MirrorArg a)
        {
            switch (a.Kind)
            {
                case MirrorKind.Null: return "null";
                case MirrorKind.Int: return a.L.ToString();
                case MirrorKind.Float: return a.D.ToString("0.###");
                case MirrorKind.Str: return "\"" + a.S + "\"";
                case MirrorKind.Card: return "卡" + a.Id;
                case MirrorKind.Enemy: return "怪" + a.Id;
                case MirrorKind.Player: return "玩家";
                case MirrorKind.MapNode: return "节点" + a.Id + ":" + a.Id2;
                case MirrorKind.Intention: return "意图(怪" + a.Id + "#" + a.Id2 + ")";
                case MirrorKind.Asset: return "资源" + a.S;
                case MirrorKind.Dice: return "骰子d" + a.L;
                case MirrorKind.RNumber: return "数值(持有者" + a.L + "#" + a.Id + "/" + a.Id2 + ")";
                default: return "?";
            }
        }

        // ── 接收端 ────────────────────────────────────────────────

        /// <summary>
        /// 用同一份实参调同一个构造函数。
        ///
        /// **不要自己再调 AddCommand** —— 构造函数内部就会入队（见文件头的说明），
        /// 再调一次就是同一条命令入队两遍。
        /// </summary>
        internal static ExecuteOutcome ApplyRemote(object action)
            => ApplyRemote(action, -1, -1);

        /// <summary>同上，但知道这条动作的全局动作键（来自 <c>ExecutionContext</c>）。</summary>
        internal static ExecuteOutcome ApplyRemote(object action, in ExecutionContext ctx)
            => ApplyRemote(action, ctx.Source.Value, ctx.Ordinal);

        private static ExecuteOutcome ApplyRemote(object action, int gateSource, int gateOrdinal)
        {
            var msg = action as MirrorCommand;
            if (msg == null) return ExecuteOutcome.Discarded;

            // 顺序账本：这条权威动作就是本机队列里那条命令吗？是就不再重建一份
            // （客户端不再「先执行再对齐」，它的命令已经在队列里等着了）。
            if (OrderBook.HasPendingReplica(gateSource, gateOrdinal))
            {
                DiceCoopPlugin.Log?.LogInfo(
                    $"[Coop] 这条权威动作本机已经入队（{msg.Note}），不再重建，交给队列自己串行执行");
                return ExecuteOutcome.Discarded;
            }

            var type = FindCommandType(msg.Type);
            if (type == null)
            {
                DiceCoopPlugin.Log?.LogError($"[Coop] 对端发来未知命令类型 {msg.Type}（两端版本不一致？）");
                return ExecuteOutcome.Failed;
            }

            var ctor = PickCtor(type, msg.Args);
            if (ctor == null)
            {
                DiceCoopPlugin.Log?.LogError($"[Coop] {type.Name} 找不到匹配的构造函数，无法重建");
                return ExecuteOutcome.Failed;
            }

            var ps = ctor.GetParameters();
            var args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                if (!ObjectRefs.TryDecode(msg.Args[i], ps[i].ParameterType, out args[i]))
                {
                    // 目标没了 = 正常情况（和出牌"目标死了就退回"同一条判据）
                    DiceCoopPlugin.Log?.LogInfo(
                        $"[Coop] 同伴的 {type.Name} 重建不了：第 {i + 1} 个实参（{ps[i].Name}）在本机找不到，跳过");
                    return ExecuteOutcome.Discarded;
                }
            }

            bool prev = CommandSync.ApplyingRemote;
            CommandSync.ApplyingRemote = true;
            OrderBook.BeginReplay(gateSource, gateOrdinal);   // 下面构造出来的命令就是这条权威动作
            try
            {
                ctor.Invoke(args);
                RebuiltCount++;
                DiceCoopPlugin.Log?.LogInfo($"[Coop] 同伴命令已重建：{msg.Note}");
                return ExecuteOutcome.Applied;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogError($"[Coop] 重建 {type.Name} 抛异常，两端可能就此分叉：{ex}");
                return ExecuteOutcome.Failed;
            }
            finally
            {
                OrderBook.EndReplay();
                CommandSync.ApplyingRemote = prev;
            }
        }

        private static Dictionary<string, Type> _typeIndex;

        private static Type FindCommandType(string fullName)
        {
            if (_typeIndex == null)
            {
                _typeIndex = new Dictionary<string, Type>(StringComparer.Ordinal);
                var iface = StaticReferences.ICommandType;
                var asm = StaticReferences.GameAssembly();
                if (iface != null && asm != null)
                {
                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                    foreach (var t in types)
                    {
                        if (t == null || t.IsAbstract || t.IsInterface) continue;
                        try { if (iface.IsAssignableFrom(t)) _typeIndex[t.FullName] = t; } catch { }
                    }
                }
            }
            Type found;
            return _typeIndex.TryGetValue(fullName, out found) ? found : null;
        }

        /// <summary>按实参种类挑出能装下它们的构造函数。</summary>
        private static ConstructorInfo PickCtor(Type type, MirrorArg[] args)
        {
            if (args == null) args = new MirrorArg[0];
            foreach (var c in type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                var ps = c.GetParameters();
                if (ps.Length != args.Length) continue;

                bool ok = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    if (!ObjectRefs.CanDecode(args[i], ps[i].ParameterType)) { ok = false; break; }
                }
                if (ok) return c;
            }
            return null;
        }
    }
}
