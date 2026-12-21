// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Threading;

namespace task_monitor
{
    /// <summary>
    /// 今日 / 本月流量累计（上传、下载分开），按「速率 × 实际间隔」累加（不用网卡累计字节差分，
    /// 避免切网卡/断连/休眠跳变）。今日按 yyyy-MM-dd、本月按 yyyy-MM 归零。
    /// 线程模型：Tick 在采样线程，Load/Store 在 UI 线程 → 计数用 Interlocked，日期串 volatile。
    /// </summary>
    internal static class NetUsage
    {
        // 单拍累加按速率设上限（2 GB/s ≈ 16 Gbps，远超家用链路）；固定字节上限会让千兆满速被整拍丢弃。
        private const long TickCapBytesPerSec = 2048L * 1024 * 1024;

        private static long _todayUp, _todayDown, _monthUp, _monthDown;
        private static volatile string _todayDate = "";
        private static volatile string _monthPeriod = "";

        // 多月历史（net_history.json）：Tick 跨月推入上月（采样线程）、Store 写盘前覆盖当月（UI 线程）→ _historySync 保护。
        private static readonly object _historySync = new object();
        private static List<NetMonthRecord> _history = new List<NetMonthRecord>();
        private static int _keepMonths = NetHistory.DefaultKeepMonths;

        /// <summary>历史保留月数（1~12，默认 3）。App 启动时按 settings.yaml 写入。</summary>
        public static int KeepMonths
        {
            get { return _keepMonths; }
            set { _keepMonths = NetHistory.NormalizeKeep(value); }
        }

        /// <summary>历史文件路径（与配置同目录，见 AppPaths；测试可覆盖）。</summary>
        public static string HistoryPath = NetHistory.DefaultPath;

        /// <summary>历史快照副本（按月份升序）——调用方是网络详情页「往月」一行。</summary>
        public static NetMonthRecord[] HistorySnapshot()
        {
            lock (_historySync)
            {
                var copy = new NetMonthRecord[_history.Count];
                for (int i = 0; i < _history.Count; i++)
                {
                    copy[i] = new NetMonthRecord
                    {
                        Period = _history[i].Period,
                        Up = _history[i].Up,
                        Down = _history[i].Down,
                    };
                }
                return copy;
            }
        }

        public static long TodayUpBytes => Interlocked.Read(ref _todayUp);
        public static long TodayDownBytes => Interlocked.Read(ref _todayDown);
        public static long MonthUpBytes => Interlocked.Read(ref _monthUp);
        public static long MonthDownBytes => Interlocked.Read(ref _monthDown);
        public static long TodayTotalBytes => TodayUpBytes + TodayDownBytes;
        public static long MonthTotalBytes => MonthUpBytes + MonthDownBytes;

        /// <summary>今日累计所属日期（yyyy-MM-dd）。</summary>
        public static string TodayDate => _todayDate;

        /// <summary>本月累计所属月份（yyyy-MM）。</summary>
        public static string MonthPeriod => _monthPeriod;

        // 以下开关/单位由设置页写入、NetDetailView 每拍读取（静态字段，不塞进快照）。
        public static volatile bool ShowMonth = false;
        public static volatile bool ShowToday = false;
        public static volatile bool FixedGb = false;
        public static volatile bool ShowHistory = false;

        /// <summary>启动时从配置恢复；跨日/跨月的那一套从零开始。</summary>
        public static void Load(AppSettings settings)
        {
            if (settings == null) return;
            string today = CurrentDate();
            string month = CurrentMonth();

            bool sameDay = string.Equals(settings.NetTodayDate, today, StringComparison.Ordinal);
            Interlocked.Exchange(ref _todayUp, sameDay ? Math.Max(0, settings.NetTodayUpBytes) : 0);
            Interlocked.Exchange(ref _todayDown, sameDay ? Math.Max(0, settings.NetTodayDownBytes) : 0);
            _todayDate = today;

            bool sameMonth = string.Equals(settings.NetMonthPeriod, month, StringComparison.Ordinal);
            Interlocked.Exchange(ref _monthUp, sameMonth ? Math.Max(0, settings.NetMonthUpBytes) : 0);
            Interlocked.Exchange(ref _monthDown, sameMonth ? Math.Max(0, settings.NetMonthDownBytes) : 0);
            _monthPeriod = month;

            lock (_historySync)
            {
                _history = NetHistory.Load(HistoryPath, _keepMonths);
                NetHistory.Upsert(_history, month, MonthUpBytes, MonthDownBytes);
            }
        }

        /// <summary>落盘前调用：把当前累计写回配置对象（调用方负责 Save）并保存历史。</summary>
        public static void Store(AppSettings settings)
        {
            if (settings == null) return;
            settings.NetTodayDate = _todayDate;
            settings.NetTodayUpBytes = TodayUpBytes;
            settings.NetTodayDownBytes = TodayDownBytes;
            settings.NetMonthPeriod = _monthPeriod;
            settings.NetMonthUpBytes = MonthUpBytes;
            settings.NetMonthDownBytes = MonthDownBytes;

            List<NetMonthRecord> snapshot;
            lock (_historySync)
            {
                NetHistory.Upsert(_history, _monthPeriod, MonthUpBytes, MonthDownBytes);
                snapshot = new List<NetMonthRecord>(_history);   // 锁内只复制，写盘在锁外
            }
            NetHistory.Save(HistoryPath, snapshot, _keepMonths);
        }

        /// <summary>每个采样 tick 调一次（intervalMs 传配置的采样间隔）。</summary>
        public static void Tick(long upBytesPerSec, long downBytesPerSec, int intervalMs)
        {
            if (intervalMs <= 0) return;

            string today = CurrentDate();
            string month = CurrentMonth();
            if (!string.Equals(today, _todayDate, StringComparison.Ordinal))
            {
                // 跨日：今日清零（本月不动；1 号的跨日会顺带跨月）。
                Interlocked.Exchange(ref _todayUp, 0);
                Interlocked.Exchange(ref _todayDown, 0);
                _todayDate = today;
            }
            if (!string.Equals(month, _monthPeriod, StringComparison.Ordinal))
            {
                // 跨月：先把旧月份最终数字推进历史，再清零。
                lock (_historySync)
                {
                    NetHistory.Upsert(_history, _monthPeriod, MonthUpBytes, MonthDownBytes);
                    _history = NetHistory.Trim(_history, _keepMonths);
                }
                Interlocked.Exchange(ref _monthUp, 0);
                Interlocked.Exchange(ref _monthDown, 0);
                _monthPeriod = month;
            }

            double seconds = intervalMs / 1000.0;
            long up = (long)(upBytesPerSec * seconds);
            long down = (long)(downBytesPerSec * seconds);
            long tickCap = TickCapFor(intervalMs);
            if (up < 0 || up > tickCap) up = 0;
            if (down < 0 || down > tickCap) down = 0;
            if (up == 0 && down == 0) return;

            Interlocked.Add(ref _todayUp, up);
            Interlocked.Add(ref _todayDown, down);
            Interlocked.Add(ref _monthUp, up);
            Interlocked.Add(ref _monthDown, down);
        }

        private static long TickCapFor(double intervalMs)
            => (long)(TickCapBytesPerSec * Math.Max(1.0, intervalMs / 1000.0));

        private static string CurrentDate() => DateTime.Now.ToString("yyyy-MM-dd");
        private static string CurrentMonth() => DateTime.Now.ToString("yyyy-MM");
    }
}
