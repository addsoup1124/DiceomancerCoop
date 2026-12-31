using System;
using System.Threading;
using BepInEx.Logging;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 【诊断用】主线程看门狗。
    ///
    /// 要回答的问题：18:34 那次「一起走到商店节点就卡死」到底是**谁的**锅 ——
    /// 我们的某个 hook 把主线程堵住了，还是游戏自己的过场卡住了？
    ///
    /// 做法（不猜、只看证据）：在 `Update()` 里每个子系统调用**之前**打一个面包屑
    /// （`Beat(code)` 只写两个整数，开销可以忽略），另起一条后台线程每秒看一次：
    /// 如果主线程超过 <see cref="StallMs"/> 毫秒没更新面包屑，就把**最后一步是什么**打进日志。
    /// 于是卡死时日志的最后一行就是答案：
    /// <code>
    /// [Coop][看门狗] ⚠ 主线程卡住 6.4 秒，最后一步：MapFlowWatch.Engage（进入节点）
    /// </code>
    ///
    /// 这条线程只读三个 `volatile` 整数，**不碰任何 Unity 对象**（跨线程访问 Unity API 会炸），
    /// 所以它可以一直开着：卡住就报，正常就完全静默。
    /// </summary>
    internal static class Watchdog
    {
        /// <summary>超过这么久没心跳就算"卡住"。</summary>
        private const int StallMs = 4000;

        /// <summary>卡住期间最多重复报几次（每 <see cref="RepeatMs"/> 一次），免得刷爆日志。</summary>
        private const int MaxReports = 8;
        private const int RepeatMs = 5000;

        // ── 面包屑编号（日志里会翻成人话，见 Name）──
        internal const int Idle = 0;
        internal const int Update = 1;
        internal const int Pump = 2;
        internal const int EnemyTick = 3;
        internal const int CastTick = 4;
        internal const int MapMarkers = 5;
        internal const int TurnGate = 7;
        internal const int ApplyRemote = 9;
        internal const int AddCommand = 10;
        internal const int OrderExec = 11;
        internal const int NodeDone = 12;
        internal const int MapFlow = 13;
        internal const int MapEngage = 14;
        internal const int MapDisengage = 15;
        internal const int SelectNode = 16;
        internal const int WorldPhase = 17;
        internal const int SetVisited = 18;
        internal const int NodeClick = 19;
        internal const int AutoPilot = 20;
        internal const int LobbyUi = 21;
        internal const int PlayerState = 22;
        internal const int Introspect = 23;      // 我们自己的反射/重新解析（MapMarkers 等）
        internal const int Net = 24;
        internal const int Done = 25;

        private static volatile int _code = Idle;
        private static volatile int _beatMs;
        private static Thread _thread;
        private static bool _started;
        private static int _reports;
        private static int _stallCount;

        private static ManualLogSource Log => DiceCoopPlugin.Log;

        /// <summary>本进程一共卡过几次（会话结束时打一条）。</summary>
        internal static int StallCount => _stallCount;

        internal static void Beat(int code)
        {
            _code = code;
            _beatMs = Environment.TickCount;
        }

        /// <summary>循环体跑完一圈（表示主线程活着，且没卡在任何一步里）。</summary>
        internal static void BeatIdle() => Beat(Done);

        internal static void Install()
        {
            if (_started) return;
            _started = true;
            Beat(Update);
            try
            {
                _thread = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "DiceCoop-Watchdog",
                };
                _thread.Start();
                Log?.LogInfo("[Coop][看门狗] 已启动（主线程连续 " + (StallMs / 1000.0f).ToString("0.0") +
                             " 秒没动静就报「最后一步」）");
            }
            catch (Exception e)
            {
                Log?.LogWarning("[Coop][看门狗] 启动失败：" + e.Message);
            }
        }

        private static void Loop()
        {
            while (true)
            {
                try
                {
                    Thread.Sleep(1000);
                    int held = unchecked(Environment.TickCount - _beatMs);
                    if (held < StallMs)
                    {
                        if (_reports > 0) _reports = 0;   // 恢复了，下次卡住重新报
                        continue;
                    }

                    _stallCount++;
                    if (_reports >= MaxReports) continue;
                    _reports++;

                    Log?.LogError(
                        "[Coop][看门狗] ⚠ 主线程卡住 " + (held / 1000.0f).ToString("0.0") +
                        " 秒，最后一步：" + Name(_code) +
                        "（第 " + _stallCount + " 次；如果这行之后日志彻底停住，就是这一步没回来）");

                    // 卡住期间隔一会儿再报一次：时长在增长，就说明真的死在一步里没回来
                    Thread.Sleep(RepeatMs);
                }
                catch (ThreadAbortException) { return; }
                catch { /* 看门狗自己绝不抛 */ }
            }
        }

        /// <summary>把面包屑编号翻成人话（卡死时日志里就靠这个定位）。</summary>
        private static string Name(int code)
        {
            switch (code)
            {
                case Update: return "Update 入口";
                case Pump: return "CoopRuntime.Pump（收包/定序/送执行）";
                case EnemyTick: return "EnemySync.Tick";
                case CastTick: return "CastSync.Tick（幽灵牌回收）";
                case MapMarkers: return "MapMarkers.Tick/Animate";
                case TurnGate: return "TurnGate.Tick";
                case ApplyRemote: return "CastSync.ApplyRemote（远端重绘）";
                case AddCommand: return "CommandSync.AddCommandPrefix（入队）";
                case OrderExec: return "OrderBook.ExecuteNewCommand（解队）";
                case NodeDone: return "NodeDoneSync.Tick";
                case MapFlow: return "MapFlowWatch.Tick";
                case MapEngage: return "MapFlowWatch.Engage（进入节点）";
                case MapDisengage: return "MapFlowWatch.Disengage（离开节点）";
                case SelectNode: return "MapFlowWatch.SelectNode（点节点）";
                case WorldPhase: return "MapFlowWatch.WorldPhaseBody（世界阶段切换）";
                case SetVisited: return "MapFlowWatch.SetVisited（标已完成）";
                case NodeClick: return "MapFlowWatch.OnMouseUpAsButton（点节点）";
                case AutoPilot: return "AutoPilot.Tick";
                case LobbyUi: return "LobbyUI/LobbyFlow.Tick";
                case PlayerState: return "PlayerStateSync/TeammatePanel.Tick";
                case Introspect: return "反射/重新解析（我们自己的 introspection）";
                case Net: return "网络层（收包回调）";
                case Idle: return "还没开始";
                default: return "Update 跑完一圈（# " + code + "）";
            }
        }
    }
}
