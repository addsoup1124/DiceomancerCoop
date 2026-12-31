using System;
using System.IO;
using System.Text;
using BepInEx.Logging;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 双实例独立日志。
    ///
    /// 为什么需要：两个游戏实例跑在同一台机器上，BepInEx 5.4 的 `LogOutput.log`
    /// 是**进程启动时以独占方式打开**的，第二个实例根本拿不到它（或者两个进程
    /// 互相覆盖），实测时两边的行会混在一起甚至丢一半。排查同步问题恰恰最需要
    /// "A 这边发生了什么、B 那边同时发生了什么"，日志一混就没法看了。
    ///
    /// 做法：给 BepInEx 的 Logger 挂一个自定义监听器，把**本插件产生的行**
    /// （按 Source 过滤，不去抄别人的日志）另外追加写一份到
    /// `BepInEx\DiceomancerCoop.<标签>.log`。
    ///
    /// 标签从环境变量 `DICE_COOP_TAG` 取；没设就按**进程号**取，
    /// 这样开两个实例自然就是两个文件，什么都不用配。
    /// </summary>
    internal sealed class InstanceLog : ILogListener
    {
        private readonly object _gate = new object();
        private readonly string _path;
        private StreamWriter _writer;
        private bool _broken;

        internal static InstanceLog Current;

        /// <summary>标签：环境变量优先，否则进程号。</summary>
        internal static string Tag { get; private set; }

        /// <summary>日志所在目录（想往同一个目录写别的日志就读它，别自己往上猜路径）。</summary>
        internal static string Folder { get; private set; }

        private InstanceLog(string path)
        {
            _path = path;
        }

        /// <summary>
        /// 装上监听器。失败只是没有分文件日志，**绝不能让插件启动失败**，
        /// 所以整个方法吞异常。
        /// </summary>
        internal static void Install(ManualLogSource log)
        {
            try
            {
                var raw = Environment.GetEnvironmentVariable("DICE_COOP_TAG");
                Tag = string.IsNullOrEmpty(raw) ? ("p" + System.Diagnostics.Process.GetCurrentProcess().Id) : Sanitize(raw);

                var dir = Path.GetDirectoryName(typeof(InstanceLog).Assembly.Location);
                // 兜底：插件程序集目录通常就是 BepInEx\plugins\DiceomancerCoop，日志想放在 BepInEx\ 下
                var bepInEx = dir;
                for (int i = 0; i < 4 && bepInEx != null; i++)
                {
                    if (Path.GetFileName(bepInEx).Equals("BepInEx", StringComparison.OrdinalIgnoreCase)) break;
                    bepInEx = Path.GetDirectoryName(bepInEx);
                }
                if (bepInEx == null || !Directory.Exists(bepInEx)) bepInEx = dir;

                var path = Path.Combine(bepInEx, "DiceomancerCoop." + Tag + ".log");
                Folder = bepInEx;

                var self = new InstanceLog(path);
                self.Open();
                Logger.Listeners.Add(self);
                Current = self;

                log?.LogInfo("[Coop] 本实例日志 → " + path +
                             "（两个实例各写各的，环境变量 DICE_COOP_TAG 可自定义标签）");
            }
            catch (Exception ex)
            {
                log?.LogWarning("[Coop] 独立日志没装上（不影响联机，只是日志会混）：" + ex.Message);
            }
        }

        private static string Sanitize(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.Length == 0 ? "default" : sb.ToString();
        }

        private void Open()
        {
            // 追加模式 + 共享写：同一目录被两个实例同时写也活着
            var fs = new FileStream(_path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(fs, new UTF8Encoding(false));
            _writer.AutoFlush = true;
        }

        public LogLevel LogLevels => LogLevel.All;

        public void LogEvent(object sender, LogEventArgs eventArgs)
        {
            if (_broken || _writer == null || eventArgs == null) return;

            // 只抄本插件的行。别人的日志（Unity / 其它插件）本来就在 LogOutput.log 里，
            // 抄过来只会让文件更长、更难看出"同步发生了什么"。
            var src = eventArgs.Source?.SourceName;
            if (src == null || src.IndexOf("Diceomancer", StringComparison.OrdinalIgnoreCase) < 0) return;

            try
            {
                lock (_gate)
                {
                    var t = DateTime.Now;
                    _writer.WriteLine("[" + t.ToString("HH:mm:ss.fff") + "] [" +
                                      eventArgs.Level.ToString().ToUpperInvariant() + "] " +
                                      eventArgs.ToString());
                }
            }
            catch
            {
                // 磁盘满了 / 文件被删 —— 关掉自己，不要每帧都抛
                _broken = true;
            }
        }

        public void Dispose()
        {
            try { lock (_gate) { _writer?.Flush(); _writer?.Dispose(); } }
            catch { }
            _writer = null;
        }
    }
}
