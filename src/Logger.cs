// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace task_monitor
{
    /// <summary>
    /// 进程级文件日志。按**频道**分文件（主 / 任务栏 / 网络 / 诊断），每频道每天一个文件，
    /// 落在 exe 同目录的 logs\（或 %LOCALAPPDATA%\TaskMonitor\logs）。启动时清理超过
    /// <see cref="RetentionDays"/> 天的旧文件。
    ///
    /// 线程安全（UI 线程、任务栏 STA 线程、SRUM 回调都会写）；每行立即 flush，
    /// 崩溃不会丢自己的栈；**永不抛异常** —— 连续 <see cref="MaxFailures"/> 次写失败就静默关掉。
    /// </summary>
    internal static class Logger
    {
        /// <summary>日志频道：各写各的文件，主日志只留启动/退出/设置/告警。</summary>
        internal enum LogChannel
        {
            Main = 0,      // task_monitor-：启动 / 退出 / 设置 / 警告 / 错误
            Taskbar = 1,   // taskbar-：覆盖层几何、锚点、重定位、宽度变化
            Net = 2,       // net-：WiFi 查询、公网探测
            Diag = 3,      // diag-：心跳停滞 / 恢复 / 取证栈
        }

        private const int RetentionDays = 7;
        private const int MaxFailures = 5;

        private static readonly object _sync = new object();
        private static readonly HashSet<string> _onceKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<LogChannel, StreamWriter> _writers = new Dictionary<LogChannel, StreamWriter>();
        private static readonly Dictionary<LogChannel, DateTime> _writerDates = new Dictionary<LogChannel, DateTime>();
        private static string _dir;          // null = 无可用日志目录（只读安装）
        private static int _failures;

        private static string PrefixOf(LogChannel c)
        {
            if (c == LogChannel.Taskbar) return "taskbar";
            if (c == LogChannel.Net) return "net";
            if (c == LogChannel.Diag) return "diag";
            return "task_monitor";
        }

        /// <summary>定位/创建日志目录，写指路说明，清理旧文件。由 App 静态构造调用（Main 之前）。</summary>
        public static void Init()
        {
            lock (_sync)
            {
                if (_dir != null) return;
                try
                {
                    _dir = AppPaths.LogsDir;
                    Directory.CreateDirectory(_dir);
                    EnsureReadmeLocked();
                    CleanupLocked();
                }
                catch { _dir = null; }
            }
        }

        /// <summary>会话分割线（四份频道都写）：一份日志里多次启动/退出时用来分隔。</summary>
        public static void SessionMark(string label)
        {
            string line = new string('=', 20) + " " + label + " "
                        + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + new string('=', 20);
            foreach (LogChannel ch in new[] { LogChannel.Main, LogChannel.Taskbar, LogChannel.Net, LogChannel.Diag })
                Write("MARK ", line, null, ch);
        }

        public static void Debug(string msg) => Write("DEBUG", msg, null);
        public static void Debug(LogChannel ch, string msg) => Write("DEBUG", msg, null, ch);
        public static void Info(string msg) => Write("INFO", msg, null);
        public static void Info(LogChannel ch, string msg) => Write("INFO", msg, null, ch);
        public static void Warn(string msg) => Write("WARN", msg, null);
        public static void Warn(LogChannel ch, string msg) => Write("WARN", msg, null, ch);
        public static void Warn(string msg, Exception ex) => Write("WARN", msg, ex);
        public static void Error(string msg, Exception ex = null) => Write("ERROR", msg, ex);

        /// <summary>
        /// 释放所有写手。看门狗僵尸重启前必须调：文件以 FileShare.Read 打开，
        /// 我们不放的话子进程每条都撞共享冲突而静默丢掉（2026-09-30 曾据此误判"没启动"）。
        /// </summary>
        public static void ReleaseHandle()
        {
            lock (_sync)
            {
                foreach (var w in _writers.Values) { try { w.Dispose(); } catch { /* 退出清理，单步失败无副作用 */ } }
                _writers.Clear();
                _writerDates.Clear();
            }
        }

        /// <summary>同一 key 只 WARN 一次 —— 给每拍都可能失败、但只需提示一次的地方用。</summary>
        public static void WarnOnce(string key, string msg, Exception ex = null)
        {
            lock (_sync) { if (!_onceKeys.Add(key)) return; }
            Write("WARN", msg, ex);
        }

        private static void Write(string level, string msg, Exception ex, LogChannel ch = LogChannel.Main)
        {
            lock (_sync)
            {
                if (_dir == null || _failures >= MaxFailures) return;
                try
                {
                    DateTime today = DateTime.Today;
                    if (!_writers.TryGetValue(ch, out StreamWriter writer) || writer == null
                        || !_writerDates.TryGetValue(ch, out DateTime d) || today != d)
                    {
                        OpenLocked(ch, today);
                        CleanupLocked();
                        _writers.TryGetValue(ch, out writer);
                    }

                    Thread t = Thread.CurrentThread;
                    string thread = string.IsNullOrEmpty(t.Name)
                        ? "T" + t.ManagedThreadId.ToString(CultureInfo.InvariantCulture)
                        : t.Name;

                    var sb = new StringBuilder(256);
                    sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                      .Append(" [").Append(level.PadRight(5)).Append("] [").Append(thread).Append("] ")
                      .Append(msg);
                    if (ex != null) sb.AppendLine().Append(ex);

                    writer.WriteLine(sb.ToString());
                    _failures = 0;
                }
                catch { _failures++; }
            }
        }

        private static void OpenLocked(LogChannel ch, DateTime day)
        {
            if (_writers.TryGetValue(ch, out StreamWriter old) && old != null)
            { try { old.Dispose(); } catch { /* 对象可能已释放 */ } }
            _writers[ch] = new StreamWriter(
                Path.Combine(_dir, $"{PrefixOf(ch)}-{day:yyyy-MM-dd}.log"), append: true)
            { AutoFlush = true };
            _writerDates[ch] = day;
        }

        /// <summary>logs 里的「日志说明.txt」：打开文件夹就看懂四份日志各管什么。每次启动重写，UTF-8 带 BOM。</summary>
        private static void EnsureReadmeLocked()
        {
            string[] lines =
            {
                "TaskMonitor 日志说明",
                "（本文件由程序自动生成，每次启动会重写，请不要手动编辑）",
                "",
                "logs 文件夹按「频道」分四份，文件名带日期，每天一组：",
                "",
                "  1) task_monitor-YYYY-MM-DD.log   主日志",
                "     启动 / 退出 / 提权 / 显示器目录 / 设置变化 / 警告与错误",
                "",
                "  2) taskbar-YYYY-MM-DD.log        任务栏覆盖层",
                "     覆盖层嵌入、几何、锚点、重定位、按钮带宽度变化",
                "",
                "  3) net-YYYY-MM-DD.log            网络",
                "     WiFi 详情查询（命中缓存 / 调用系统）、公网延迟探测目标切换",
                "",
                "  4) diag-YYYY-MM-DD.log           诊断",
                "     心跳停滞 / 停滞位置 / 停滞栈 / 心跳恢复（程序卡死时看这份）",
                "",
                "常见问题该看哪份：",
                "  · 程序没反应、界面卡住      → diag-*.log，找「停滞栈」",
                "  · 任务栏位置/宽度不对       → taskbar-*.log，找「几何」「重定位」「锚点」",
                "  · 网络延迟/IP/WiFi 异常     → net-*.log",
                "  · 其它（崩溃、设置不生效）  → task_monitor-*.log",
                "",
                "保留策略：自动保留最近 7 天，更早的会被删除。",
                "隐私：日志只写在本机，不会上传。",
            };
            try
            {
                File.WriteAllText(Path.Combine(_dir, "日志说明.txt"),
                                  string.Join("\r\n", lines) + "\r\n",
                                  new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }
            catch { /* 说明文件写入失败，不影响日志 */ }
        }

        /// <summary>
        /// 按**文件名日期**保留「今天 + 前 6 天」，并顺手清"另一个数据目录"里的旧日志
        /// （exe 目录 ↔ %LOCALAPPDATA% 切换后旧目录没人清）。尽力而为：占用/无权限就跳过。
        /// </summary>
        private static void CleanupLocked()
        {
            try { CleanupDirLocked(_dir); } catch { /* 退出清理，单步失败无副作用 */ }

            try
            {
                string other = OtherLogsDir();
                if (other != null && Directory.Exists(other)
                    && !string.Equals(Path.GetFullPath(other), Path.GetFullPath(_dir), StringComparison.OrdinalIgnoreCase))
                {
                    int n = CleanupDirLocked(other);
                    if (n > 0) Debug(LogChannel.Main, $"日志清理：另一个目录也删了 {n} 份旧日志（{other}）");
                }
            }
            catch { /* 退出清理，单步失败无副作用 */ }
        }

        /// <summary>与当前目录**不同**的另一个候选日志目录；取不到返回 null。</summary>
        private static string OtherLogsDir()
        {
            string exeLogs = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string localLogs = string.IsNullOrEmpty(local) ? null : Path.Combine(local, "TaskMonitor", "logs");
            if (string.IsNullOrEmpty(_dir)) return localLogs;

            bool curIsLocal = localLogs != null
                && string.Equals(Path.GetFullPath(_dir), Path.GetFullPath(localLogs), StringComparison.OrdinalIgnoreCase);
            return curIsLocal ? exeLogs : localLogs;
        }

        /// <summary>清一个目录，返回删除份数。</summary>
        private static int CleanupDirLocked(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
            DateTime oldestKeep = DateTime.Today.AddDays(-(RetentionDays - 1));
            int deleted = 0;

            foreach (string f in Directory.GetFiles(dir, "*.log"))
            {
                try
                {
                    // 文件名尾部是 yyyy-MM-dd（如 taskbar-2026-11-22.log）
                    string name = Path.GetFileNameWithoutExtension(f);
                    string datePart = name.Substring(Math.Max(0, name.Length - 10));
                    if (!DateTime.TryParseExact(datePart, "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime fileDay))
                        fileDay = File.GetLastWriteTime(f).Date;   // 解析不出就退回写入时间

                    if (fileDay < oldestKeep) { File.Delete(f); deleted++; }
                }
                catch { /* 退出清理，单步失败无副作用 */ }
            }
            return deleted;
        }
    }
}
