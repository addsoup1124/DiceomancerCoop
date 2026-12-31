using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// Harmony 补丁的安装点。
    ///
    /// 设计原则（和上一版一致，但方向变了）：
    ///   1. **不再"主机算、客户端收"** ── 随机数改成每个动作自带种子，各端各算。
    ///   2. 补丁在这里只做一件事：**把动作结算期间的 Unity/System 随机数，重定向到当前动作的种子流。**
    ///      这是容错网，不是主路径。主路径是游戏逻辑用 <see cref="ExecutionContext.Rng"/>。
    ///   3. 任何一个目标找不到都不致命：打 Warning 继续跑。
    /// </summary>
    internal static class CoopHooks
    {
        /// <summary>当前会话。随机补丁通过它拿 ActionScopedRandom。</summary>
        internal static CoopRuntime Current;

        /// <summary>是否重定向 Unity 全局随机。</summary>
        internal static bool RedirectRandom;

        /// <summary>
        /// 要不要给 **mscorlib 的 `System.Random.Next`** 挂重定向前缀。
        ///
        /// **默认不装**，理由是下面这条链全部不经过它：
        ///   地图定序 = `RandPin` 把 `ShufflingExtension.rng` 换成 `TapeRandom`（实例替换）
        ///            + `RandomTapeHooks` 录放 `UnityEngine.Random`（另一套补丁）；
        /// 而它唯一动得了的地方是"动作结算期把 `System.Random` 的取值拐到动作种子流"
        /// （`Scoped.Active` 分支），世界流那条分支其实恒为 null（全工程只有
        /// `DiceCoopPlugin.cs:417` 的 `EnableWorldRandom(false)`，从没开过）。
        ///
        /// 它也是目前崩溃的头号嫌疑：`Utilities.ShufflingExtension.Random&lt;T&gt;` 的 23 字节 IL 里
        /// 只有 `System.Random::Next(int)` 一个方法被我们挂过前缀，12 份崩溃转储又全崩在这条链上。
        ///
        /// 显式开关：
        ///   `DICE_COOP_NORNG=1` → 跳过（与默认一致，保留是为了让对照实验的日志一眼可读）；
        ///   `DICE_COOP_NORNG=0` → 强制安装（万一发现少了它结算会分叉，用它回退）。
        /// </summary>
        internal static bool SkipMscorlibRandom
        {
            get
            {
                string v = Environment.GetEnvironmentVariable("DICE_COOP_NORNG");
                if (string.Equals(v, "0", StringComparison.Ordinal)) return false;
                return true;      // 未设置 或 =1 → 跳过
            }
        }

        /// <summary>我们要管的 `System.Random.Next` 重载个数（日志用）。</summary>
        private const int SystemRandomOverloads = 2;

        private static int _installed;
        private static int _failed;

        internal static void Bind(CoopRuntime runtime)
        {
            Current = runtime;
            RoomExit.Subscribe(runtime);   // 房主结束房间时，客人跟回主界面（0.4.6.2）
            QuickSLCoop.Subscribe(runtime);   // 快速SL 联机握手：房主确认，两端一起重开

            // 0.4.6.34 UI 交付（Gemini）：LinkStatusHud 随 Runtime 绑定/销毁。
            if (runtime != null)
                LinkStatusHud.Initialize(runtime);
            else
                LinkStatusHud.Dispose();
        }

        internal static int InstallAll(Harmony harmony)
        {
            _installed = 0;
            _failed = 0;
            InstallDirectLaunchGate(harmony);

            Patch(harmony, typeof(UnityEngine.Random), "Range",
                  new[] { typeof(int), typeof(int) }, typeof(RandomRedirect), nameof(RandomRedirect.RangeInt));
            Patch(harmony, typeof(UnityEngine.Random), "Range",
                  new[] { typeof(float), typeof(float) }, typeof(RandomRedirect), nameof(RandomRedirect.RangeFloat));
            // ── mscorlib 的 System.Random.Next：可整体跳过（DICE_COOP_NORNG=1）──
            //
            // 为什么要留这个开关：12 份崩溃转储全崩在
            // `Utilities.ShufflingExtension:Random<T>(IList<T>)` 里，而它的 23 字节 IL 只有
            // `List.get_Count` / `System.Random::Next(int)` / `List.get_Item` 三次调用，
            // 其中**只有 `System.Random::Next(int)` 是我们挂了前缀的**。这是强嫌疑（不是铁证），
            // 需要一局"不挂这个补丁"的对照来证伪，否则永远只能猜。
            //
            // 碰 mscorlib 本身也有代价（JIT 会把打过补丁的方法整段编成 DynamicMethod），
            // 所以这个开关同时是"万一真是它就当修复用"的后门。
            if (SkipMscorlibRandom)
            {
                string why = string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_NORNG"), "1",
                                           StringComparison.Ordinal)
                    ? "DICE_COOP_NORNG=1"
                    : "默认不装；要装设 DICE_COOP_NORNG=0";
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][随机] 已跳过 mscorlib 随机补丁（" + why + "）：System.Random.Next 的 "
                    + SystemRandomOverloads + " 个重载都不挂；UnityEngine.Random 与随机磁带不受影响");
            }
            else
            {
                int failedBefore = _failed;
                Patch(harmony, typeof(System.Random), "Next",
                      new[] { typeof(int) }, typeof(RandomRedirect), nameof(RandomRedirect.SystemNextMax));
                Patch(harmony, typeof(System.Random), "Next",
                      new[] { typeof(int), typeof(int) }, typeof(RandomRedirect), nameof(RandomRedirect.SystemNextMinMax));
                int ok = SystemRandomOverloads - (_failed - failedBefore);
                DiceCoopPlugin.Log?.LogInfo("[Coop][随机] mscorlib 随机补丁已安装（" + ok + " 个）");
            }

            var gameAsm = StaticReferences.GameAssembly();
            if (gameAsm != null && StaticReferences.CommandCastCardExecute != null)
            {
                Patch(harmony, StaticReferences.CommandCastCardExecute.DeclaringType, StaticReferences.CommandCastCardExecute.Name,
                      null, typeof(DiagnosticHooks), nameof(DiagnosticHooks.LogPlayCard), methodInfo: StaticReferences.CommandCastCardExecute);
            }
            else
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 没找到出牌入口，出牌同步需要在 StaticReferences 里指定");
            }

            // 出牌同步：拦 PlayerCommandHandler.AddCommand
            if (CommandSync.Install(harmony)) _installed++;

            // 顺序账本：只看不拦。
            //
            // 用户的规矩是「不是拦住，而是排队」—— 所以这里**不挡解队**，
            // 只在 `PlayerCommandHandler.ExecuteNewCommand` 上记录「本机第几个执行的命令
            // 对应全局第几步」（顺序 / 超前 / 落后 / 不在账上）。房主按到达顺序定 Seq，
            // 客户端按 Seq 走 `Log.ReceiveOrdered`，账本用来给两端对账。
            // `DICE_COOP_ORDERGATE=0` 一键关掉。
            OrderBook.Install(harmony);

            // 通用命令镜像 —— 已退役（PLAN.md §2.7）。
            //
            // 它把 A 的命令原样搬到 B 那边重建执行，成立前提是"两端是同一个角色、
            // 同一副手牌"；而 DESIGN §4.1 规定手牌/牌库/遗物/金币/血量是各自私有的。
            // 两个人各驱动各的角色时，能搬的只有"对共享对象的影响"（敌人血/状态/意图、
            // 战斗阶段、地图布局与位置），不是命令本身。改由 EnemySync / TurnSync /
            // MapSync 按对象粒度同步。代码保留在 CommandMirror.cs 里但不再挂载。
            DiceCoopPlugin.Log?.LogInfo("[Coop] 命令镜像已退役（改按共享对象同步：敌人 / 战斗阶段 / 地图）");

            // 怪物特殊意图：玩家亲手挑怪物下回合意图（SubCommandChooseIntention 的实参是闭包，走不了命令镜像）
            if (IntentionSync.Install(harmony)) _installed++;

            // 回合闸门：两个人都点「结束回合」，敌人的回合才开始
            // 挂在 Command.CommandEndBattlePhase 的构造函数上（构造即入队，见 TurnGate 注释）
            TurnGate.Install(harmony);

            // 节点完成链路：只观察 + 两处安全解锁（领奖没走完 / 走位卡住），不改原版判定
            MapFlowWatch.Install(harmony);

            DiceBudget.Install(harmony);
            DeathSync.Install(harmony);

            // ★ M1（M1 里程碑，docs\SYNC2-PLAN.md §4）：伤害只传"变化量"。
            //   在 `Combat.Character` 的伤害入口上开窗口，把"哪一段掉了多少"发出去；
            //   对端本地做算术，总血 ≤ 0 时调游戏自己的 `CheckDeath()` —— 死亡/破防/收尾/奖励
            //   全部回到原版链路（这就是"怪血 0 不死/奖励卡死/BattleEnd 孤儿状态"的正解）。
            DamageEvents.Install(harmony);

            // 商店初始化兜底 + 取证：进商店必崩（`StoreManager.StoreInitialize → ShufflingExtension.Random<T>`），
            // 先把这个异常接住并把完整栈打进日志，商店照常打开（见 StoreGuard.cs）。
            // ★ 2026-10-21 22:1x：探针**默认不再安装**（它给 StoreInitialize 套的 DMD 正好是崩溃栈里那一帧）。
            //   商店的真正修法在 `StoreSeed`（下一行）：确定种子 + 换一个全新的普通 rng。
            StoreGuard.Install(harmony);

            // ★ 商店窗口：抽卡种子接管成"节点确定值"，并把 `ShufflingExtension.rng` 换成
            //   刚造出来的普通 `System.Random` —— 崩溃栈最内层的 `callvirt rng.Next` 就在这一跳。
            StoreSeed.Install(harmony);

            // 二道兜底：商店窗口内的 `ShufflingExtension.Random<T>` 改用我们自己的随机源
            RandomPin.Install(harmony);

            // ★ 商店真正进不去的病灶：`StoreInitialize → welcomeDialogue.Random()` 抛
            //   `Enumeration already finished` → 异步命令 faulted → 队列永久忙 / 主线程卡死。
            //   这里接住那一条异常，并自己补一句欢迎语（见 StoreWelcomeFix.cs）。
            StoreWelcomeFix.Install(harmony);

            // ★ 卡死防线：场景淡入淡出（CommandSceneTransitAnimation 里唯一的真 await）卡住会让
            //   整条命令队列停摆 —— 那是灾难级的。这里让它永远走早退分支（见 TransitFadeSkip.cs）。
            TransitFadeSkip.Install(harmony);

            // ★ 敌人意图收尾的 NRE（`IntentionRemove` 去碰已被销毁的对象）：在它那一层接住，
            //   别让它把异步子命令链带死（和商店那次是同一个模式）。
            IntentionSafe.Install(harmony);

            // ★ 队友面板挡百科：事件驱动（翻书时 OnEnable/OnDisable 通知），零轮询成本
            TeammatePanel.Install(harmony);
            TeammateNumber.Install(harmony);
            TeammateCardView.Install(harmony);
            TeammateRelicView.Install(harmony);   // 临时 RelicHolder 销毁时跳过游戏的 OnDestroy（用户 m01169）
            TeammateStateFlush.Install(harmony);
            ManaProbe.Install(harmony);   // 能量骰子颜色取证（只读日志，用户 m02308/m03066「加的还是全无色」）
            OrbPerf.Install(harmony);     // 职业选择球：取球计时 + 发光去重（用户 m04227/m04301「拿球卡顿」）
            QuickSL.Install(harmony);     // 快速 SL（原生功能，不是联机）：就地重载存档（进节点不写盘，盘上就是进本节点前）
            QuickSLMenu.Install(harmony);      // 暂停菜单里的「快速SL」按钮（自建，0.4.6.9）
            QuickSLMenu.InstallHide(harmony);   // 关面板时把按钮收起来

            // 篝火：往里加一张「小游戏」卡片；倒下的人视角切到篝火界面
            RestHooks.Install(harmony);
            // 倒下观战时看牌库/图鉴不能被“命令队列忙”静默丢掉（忙时排 SubCommandChangeUI）
            DownedUiHooks.Install(harmony);
            // 第二轮架构定案第一步：只读 ResolutionTrace 诊断（DICE_COOP_RESOLUTION_TRACE=1 才启用）
            ResolutionTrace.Install(harmony);
            // 换图（换章）时把倒下的人救起来 —— 必须在换图短休之前，好让大家都吃到换图回血
            MapChangeRevive.Install(harmony);
            HomeGate.Install(harmony);
            SeedGate.Install(harmony);
            MapRng.Install(harmony);
            // 演出兜底 → **当前不安装**（手绘动作同步已暂缓，见 `PLAN.md`）。
            //
            // 它原本做两件事：① 重放牌的动画重定向/再造；② 吞掉 `ShufflingExtension.Random<T>`
            // 在空列表上的异常（"打一张牌就卡死"）。现在远端出牌已经改成"只重绘卡牌、不演手绘动作、
            // 不结算"（`CastSync.CastTier.DisplayOnly`），根本走不到那条链上，这两件事都不需要了；
            // 而它给 `GenPlayAnimationInfoByAnimationInfo` / `CardResolveAndCardFeedback.MoveNext`
            // 套的 DMD 包装，恰好也是崩溃栈里出现的那几帧 —— 先整体摘掉，少一个变量。
            //
            // 恢复方式：取消下面这行注释，并把 `CastSync` 的默认表现改回 full（见 PLAN.md 的恢复条件）。
            //
            // ★ 2026-10-21 13:40 恢复安装（用户要求：没手绘动作的联机不要）。
            //   依据：13:20 / 13:28 两次崩溃都发生在**本文件这行被注释掉、远端出牌只重绘卡牌**的情况下，
            //   崩溃日志末尾是"人数→血量折算 + 广播敌人状态"，所以动画不是崩因（崩因已按"命令忙时不折算"处理）。
            AnimationGuard.Install(harmony, StaticReferences.GameAssembly());

            // 一次性探针：查清重放牌的动画为什么是空的（DICE_COOP_ANIMPROBE=1 才装）
            AnimProbe.Install(harmony);

            // 遗物：清掉 ArrangeTriggeredRelic 列表里的死引用（用户报的 NRE）
            RelicGuard.Install(harmony);
            MenuClickRedirect.Install(harmony);
            IntentDump.Install(harmony);
        WatchLog.Install(harmony);   // 被动监测（DICE_COOP_WATCH=1 时才开）
        RandTrace.Install(harmony);  // 生成期随机取证（DICE_COOP_RANDTRACE=1 时才开）
        RandPin.Install(harmony);    // 生成期随机定序（不带种子的随机入口）
        MapGenDiag.Install(harmony); // 地图生成取证：只打日志，不改行为（0.4.6.0-diag）
        RoomExit.Install(harmony);
        MapGenProbe.Install(harmony);
        SaveProbe.Install(harmony);  // 0.4.6.5 存档/读档分段取证（只打日志） // 0.4.6.4 图探针：只打日志，不改行为   // 回主菜单 = 离开房间（0.4.6.1）
            RandomTapeHooks.Install(harmony);   // 随机磁带挂点：录/放 UnityEngine.Random 与节点种子
            IntentTarget.Install(harmony);
            UiTrace.Install(harmony);

            // 把"哪些命令同步、哪些故意不同步"整张表打进日志 —— 以后排查分叉第一眼看这个
            SyncPolicy.LogTable(s => DiceCoopPlugin.Log?.LogInfo(s));

            // 诊断：敌人唯一编号计数器何时重置 —— 决定"异步走地点会不会让编号错位"
            InstallEnemyIdProbe(harmony);

            DiceCoopPlugin.Log?.LogInfo($"[Coop] Harmony：成功 {_installed} 个，失败 {_failed} 个");
            return _installed;
        }

        /// <summary>
        /// 本地双开测试专用（DICE_COOP_ALLOW_DIRECT=1）：游戏自己的 SteamManager.Awake 会调用
        /// SteamAPI.RestartAppIfNecessary，直接启动 exe 时它会通过 Steam 重启进程并丢掉实例
        /// 环境变量（TAG/A/B/SAVE_TAG/ROLE），导致第二个实例无法保留身份。这里仅在该环境变量
        /// 存在时把 RestartAppIfNecessary 的返回值改成 false；正式游玩不设此变量，不改行为。
        /// </summary>
        private static void InstallDirectLaunchGate(Harmony harmony)
        {
            if (Environment.GetEnvironmentVariable("DICE_COOP_ALLOW_DIRECT") != "1") return;
            try
            {
                Type api = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name.IndexOf("steamworks", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    api = asm.GetType("Steamworks.SteamAPI", false);
                    if (api != null) break;
                }
                if (api == null) api = Type.GetType("Steamworks.SteamAPI, com.rlabrecque.steamworks.net", false);
                if (api == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自测] 直接启动门：找不到 Steamworks.SteamAPI，跳过");
                    return;
                }

                MethodInfo target = null;
                foreach (var m in api.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "RestartAppIfNecessary") { target = m; break; }
                }
                if (target == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][自测] 直接启动门：找不到 RestartAppIfNecessary，跳过");
                    return;
                }

                var prefix = new HarmonyMethod(typeof(CoopHooks).GetMethod(
                    nameof(DirectLaunchPrefix), BindingFlags.NonPublic | BindingFlags.Static));
                harmony.Patch(target, prefix: prefix);
                DiceCoopPlugin.Log?.LogInfo("[Coop][自测] 直接启动门：已拦截 SteamAPI.RestartAppIfNecessary（DICE_COOP_ALLOW_DIRECT=1）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][自测] 直接启动门失败：" + e.Message);
            }
        }

        private static bool DirectLaunchPrefix(ref bool __result)
        {
            __result = false;
            return false;
        }

        // ── 诊断探针：敌人唯一编号计数器 ────────────────────────────
        //
        // 要回答的问题：玩家是**异步走地图**的。如果 `_battleEnemyUniqueIndexCount`
        // 是全局累加的，那一个玩家多打了一场战斗，两端的敌人编号就会错位 ——
        // 而"跨机引用敌人"正是靠这个编号，错位就会打错怪。
        //
        // 如果它**每场战斗开始时重置**，那战斗内的编号就是独立的，走地点不同也不影响。
        //
        // 这个探针把"重置"和"分配编号"都打出来，实战打一场就能确认。

        private static void InstallEnemyIdProbe(Harmony harmony)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return;

                Type mgrType = null;
                foreach (var t2 in asm.GetTypes())
                    if (t2.FullName == "Combat.EnemyManager") { mgrType = t2; break; }
                if (mgrType == null) { DiceCoopPlugin.Log?.LogWarning("[Coop][探针] 找不到 EnemyManager"); return; }

                var reset = mgrType.GetMethod("ResetBattleEnemyUniqueIndexCount",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var alloc = mgrType.GetMethod("GetBattleEnemyUniqueID",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (reset != null)
                {
                    harmony.Patch(reset, postfix: new HarmonyMethod(typeof(CoopHooks).GetMethod(
                        nameof(OnEnemyIdReset), BindingFlags.Static | BindingFlags.NonPublic)));
                    DiceCoopPlugin.Log?.LogInfo("[Coop][探针] 已监听敌人编号重置");
                }
                if (alloc != null)
                {
                    harmony.Patch(alloc, postfix: new HarmonyMethod(typeof(CoopHooks).GetMethod(
                        nameof(OnEnemyIdAlloc), BindingFlags.Static | BindingFlags.NonPublic)));
                    DiceCoopPlugin.Log?.LogInfo("[Coop][探针] 已监听敌人编号分配");
                }
            }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][探针] 挂载失败：" + ex.Message); }
        }

        private static void OnEnemyIdReset()
            => DiceCoopPlugin.Log?.LogInfo("[Coop][探针] ◆ 敌人编号计数器**重置**（说明这是每场战斗独立的）");

        private static void OnEnemyIdAlloc(ref int __result)
            => DiceCoopPlugin.Log?.LogInfo($"[Coop][探针]   分配敌人编号 → {__result}");

        internal static void EnableRandomRedirect(bool on)
        {
            RedirectRandom = on;
            DiceCoopPlugin.Log?.LogInfo(on
                ? "[Coop] 已开启确定随机容错：动作结算期间走动作种子流，其余时间走全局世界流（runSeed 派生）"
                : "[Coop] 已关闭确定随机容错");
        }

        /// <summary>
        /// 全局世界流开关。会话建立后打开：从这一刻起，游戏自己的
        /// `UnityEngine.Random` / `System.Random` 取数全部来自 `runSeed` 派生的一条流，
        /// 只要两端按同样顺序取数，地图/遭遇/起手牌自然一致。
        /// </summary>
        internal static void EnableWorldRandom(bool on)
        {
            RandomRedirect.UseWorldRandom = on;
            DiceCoopPlugin.Log?.LogInfo(on
                ? "[Coop] 已接管全局随机：本局所有 UnityEngine.Random / System.Random 走 runSeed 派生的世界流"
                : "[Coop] 已交还全局随机");
        }

        private static void Patch(Harmony harmony, Type targetType, string targetMethod, Type[] argTypes,
                                  Type patchClass, string patchMethod, MethodInfo methodInfo = null)
        {
            if (targetType == null) { _failed++; return; }

            MethodInfo target = methodInfo ?? (argTypes == null
                ? AccessTools.Method(targetType, targetMethod)
                : AccessTools.Method(targetType, targetMethod, argTypes));

            if (target == null)
            {
                _failed++;
                DiceCoopPlugin.Log?.LogWarning($"[Coop] 找不到 hook 目标 {targetType.Name}.{targetMethod}，跳过");
                return;
            }

            var patch = patchClass.GetMethod(patchMethod, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (patch == null) { _failed++; DiceCoopPlugin.Log?.LogWarning($"[Coop] 找不到 {patchClass.Name}.{patchMethod}"); return; }

            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(patch));
                _installed++;
                DiceCoopPlugin.Log?.LogInfo($"[Coop] ✔ {targetType.Name}.{targetMethod} ← {patchClass.Name}.{patchMethod}");
            }
            catch (Exception ex)
            {
                _failed++;
                DiceCoopPlugin.Log?.LogWarning($"[Coop] 安装失败 {targetType.Name}.{targetMethod}：{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 随机数重定向。
    ///
    /// 语义：**只有在动作结算上下文里才接管**（<see cref="ActionScopedRandom.Active"/> 为 true）。
    /// 平时（UI 动画、粒子、音效变调）一律走原逻辑，不会影响手感。
    ///
    /// 这一条很重要：如果无差别接管，你会把 Unity 的表现层随机也一并确定化，
    /// 看起来"没问题"，但粒子效果会在多人下变得机械。所以只在结算窗口里动手。
    /// </summary>
    internal static class RandomRedirect
    {
        private static ActionScopedRandom Scoped => CoopHooks.Current?.ScopedRandom;

        /// <summary>
        /// 全局世界流：联机会话建立后开启。
        /// 动作结算以外的取数（地图生成、遭遇池、起手牌、怪物意图…）也全部走
        /// `runSeed` 派生的同一条流 —— 这就是"广播种子，单局内两端自然一致"。
        /// </summary>
        internal static bool UseWorldRandom;

        private static StreamRandom World => RandomRedirect.UseWorldRandom ? CoopHooks.Current?.WorldRandom : null;

        internal static bool RangeInt(int minInclusive, int maxExclusive, ref int __result)
        {
            // 磁带优先：地图生成期间这几个取值由 RandomTape 定（它自己负责录制/回放）。
            // 这里必须让开 —— 同一个方法挂两个前缀会抢 `__result`，而 Harmony 不保证谁先谁后，
            // 硬顶的话重定向会把磁带刚填好的值悄悄盖掉（还看不出来，因为两边都不报错）。
            if (RandomTape.Active) return true;
            if (!CoopHooks.RedirectRandom) return true;
            var scoped = Scoped;
            if (scoped != null && scoped.Active)
            {
                try { __result = scoped.Next(minInclusive, maxExclusive); return false; }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop] 随机重定向失败，回退原逻辑：" + ex.Message);
                    return true;
                }
            }

            var world = World;
            if (world == null) return true;
            try { __result = world.Next(minInclusive, maxExclusive); return false; }
            catch { return true; }
        }

        internal static bool RangeFloat(float minInclusive, float maxInclusive, ref float __result)
        {
            // 磁带优先：地图生成期间这几个取值由 RandomTape 定（它自己负责录制/回放）。
            // 这里必须让开 —— 同一个方法挂两个前缀会抢 `__result`，而 Harmony 不保证谁先谁后，
            // 硬顶的话重定向会把磁带刚填好的值悄悄盖掉（还看不出来，因为两边都不报错）。
            if (RandomTape.Active) return true;
            if (!CoopHooks.RedirectRandom) return true;
            var scoped = Scoped;
            if (scoped != null && scoped.Active)
            {
                try { __result = scoped.NextFloat(minInclusive, maxInclusive); return false; }
                catch (Exception ex)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop] 浮点随机重定向失败，回退原逻辑：" + ex.Message);
                    return true;
                }
            }

            var world = World;
            if (world == null) return true;
            try { __result = world.NextFloat(minInclusive, maxInclusive); return false; }
            catch { return true; }
        }

        internal static bool SystemNextMax(int maxValue, ref int __result)
        {
            // 磁带优先：地图生成期间这几个取值由 RandomTape 定（它自己负责录制/回放）。
            // 这里必须让开 —— 同一个方法挂两个前缀会抢 `__result`，而 Harmony 不保证谁先谁后，
            // 硬顶的话重定向会把磁带刚填好的值悄悄盖掉（还看不出来，因为两边都不报错）。
            if (RandomTape.Active) return true;
            if (!CoopHooks.RedirectRandom) return true;
            var scoped = Scoped;
            if (scoped != null && scoped.Active)
            {
                try { __result = scoped.Next(0, maxValue); return false; }
                catch { return true; }
            }

            var world = World;
            if (world == null) return true;
            try { __result = world.Next(0, maxValue); return false; }
            catch { return true; }
        }

        internal static bool SystemNextMinMax(int minValue, int maxValue, ref int __result)
        {
            // 磁带优先：地图生成期间这几个取值由 RandomTape 定（它自己负责录制/回放）。
            // 这里必须让开 —— 同一个方法挂两个前缀会抢 `__result`，而 Harmony 不保证谁先谁后，
            // 硬顶的话重定向会把磁带刚填好的值悄悄盖掉（还看不出来，因为两边都不报错）。
            if (RandomTape.Active) return true;
            if (!CoopHooks.RedirectRandom) return true;
            var scoped = Scoped;
            if (scoped != null && scoped.Active)
            {
                try { __result = scoped.Next(minValue, maxValue); return false; }
                catch { return true; }
            }

            var world = World;
            if (world == null) return true;
            try { __result = world.Next(minValue, maxValue); return false; }
            catch { return true; }
        }
    }

    /// <summary>
    /// 诊断补丁：只记录，不改变行为。
    /// 用来确认"这个是不是真正的出牌入口"——如果玩家出牌时日志里没有这行，说明找错方法了。
    /// </summary>
    internal static class DiagnosticHooks
    {
        internal static void LogPlayCard(object __instance)
        {
            DiceCoopPlugin.Log?.LogDebug($"[Coop][诊断] 出牌入口被调用：{__instance?.GetType().Name}");
        }
    }
}
