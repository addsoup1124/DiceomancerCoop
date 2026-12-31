// CoopClock —— 联机层唯一时间源。
//
// 为什么不用 Time.realtimeSinceStartup：
//   1) Unity 时间只在主线程可靠，且与游戏暂停/时标语义耦合，容易被误用；
//   2) 全仓 118 处直接比较时间，无法审计"谁把时间当成了正确性判据"；
//   3) 换成一个自有的单调时钟后，审计脚本只需搜一个符号。
//
// 纪律（见 docs\WORKORDER-FRAMEWORK.md §1.1）：
//   * 联机层新增/修改的时间比较一律用 CoopClock；
//   * 禁止再新增 Time.realtimeSinceStartup / Time.unscaledTime；
//   * CoopClock 与 Unity 时间的原点不同，**只可比较差值，不可互相赋值**。
using System;
using System.Diagnostics;

namespace Diceomancer.Coop
{
    /// <summary>单调时钟。与游戏时间无关，不受暂停、时标、帧率影响。</summary>
    public static class CoopClock
    {
        private static readonly Stopwatch _sw = Stopwatch.StartNew();

        /// <summary>自进程启动（本类首次被触碰）以来的秒数，单调递增。</summary>
        public static double Seconds
        {
            get { return _sw.Elapsed.TotalSeconds; }
        }

        /// <summary>毫秒版本，便于整数比较与日志。</summary>
        public static long Ms
        {
            get { return _sw.ElapsedMilliseconds; }
        }

        /// <summary>距某个时间戳（由 Seconds 取）经过了多少秒。</summary>
        public static double Since(double stamp)
        {
            return Seconds - stamp;
        }

        /// <summary>只给整局重开与单元测试用；正常运行时不要调。</summary>
        public static void Reset()
        {
            _sw.Restart();
        }
    }
}
