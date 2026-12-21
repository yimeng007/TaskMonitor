// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace task_monitor
{
    /// <summary>
    /// 按盘统计利用率/读/写/平均响应（公式与任务管理器 WdcDiskMonitor::Query 一致）：
    ///   利用率% = (1 − IdleΔ/QueryTimeΔ)×100；读=B/s BytesReadΔ/(QueryTimeΔ/10⁷)
    ///   平均响应ms = (ReadTimeΔ+WriteTimeΔ)/10⁴，再除以 ReadCountΔ（⚠ 只除读计数 ——
    ///   任务管理器本身就是这个口径，含这个怪癖，反汇编核对过；无读时用未除的总值，负→0）
    /// 类型只在枚举时判一次（BusType + SeekPenalty=false→SSD）。
    /// 每 30 tick 重探一次以支持热插拔；基线与盘号绑定，重探后仍有效。
    /// 句柄**绝不跨 tick 保留** —— 常开的 PhysicalDrive 句柄会否决 PnP query-remove，
    /// 导致 U 盘"安全弹出"报设备被占用；每 tick 开一次零权限句柄开销可忽略。
    ///
    /// 2026-12-15 按微软官方文档 + 三方社区交叉核对后拆分整理（partial）：
    ///   · DiskInfo.cs            DiskKind / DiskInfo（INPC 模型）/ DiskSample
    ///   · DiskSampler.cs         本文件：采样状态机、每拍查询、delta 计算、枚举/移除
    ///   · DiskSampler.Device.cs  STORAGE_DEVICE_DESCRIPTOR 分类（动态尺寸）、SeekPenalty
    ///   · DiskSampler.Smart.cs   NVMe SMART（NVME_HEALTH_INFO_LOG）/ 温度描述符 / ATA 通道入口
    ///   · DiskSampler.Volumes.cs 卷→物理盘映射（VOLUME_DISK_EXTENTS 动态尺寸）与容量文案
    ///
    /// 官方文档口径：
    ///   · IOCTL_DISK_PERFORMANCE / DISK_PERFORMANCE（WDK）：ReadCount/WriteCount/QueueDepth/
    ///     SplitCount 均为 ULONG（无符号）；各时间累计为 100ns；QueryTime 是查询时刻的系统时间戳
    ///     （100ns，~10ms 粒度），相邻两拍差值即分母。WDK 说明本 IOCTL 会递增引用计数启用计数器，
    ///     IOCTL_DISK_PERFORMANCE_OFF 关闭后计数停止但不清零 —— 两次采样之间必须保持启用，
    ///     否则 delta 只覆盖启用瞬间；故不在每拍后调 OFF（与任务管理器采样方式一致）。
    /// </summary>
    internal sealed partial class DiskSampler
    {
        private const int MaxHistory = 60;
        private const int ReenumerateEveryTicks = 30;
        private const int MaxConsecutiveFailures = 3;
        private const int MaxProbeIndex = 15;    // probe PhysicalDrive0..15

        // 卡顿不在 QueryDisk，而在 ReenumerateCore 的 OpenDisk(i) ——
        // 刚插入、还没初始化完成的 U 盘，CreateFileW 会一直等到设备管理器超时（约 10 秒），
        // 这段时间整个采样线程被占住，连网络采样都被拖到 11 秒（被判成休眠唤醒）。
        // 修法：新盘号在第一次枚举时**只记录不打开**，下一轮枚举（约 30 秒后）再打开 ——
        // 那时设备早已初始化完成。代价是新盘出现晚 30 秒，换来不卡整拍。
        private readonly HashSet<int> _deferOpenUntil = new HashSet<int>();

        // Per-disk runtime state keyed by the PhysicalDrive number. The DiskInfo inside
        // is the long-lived object the UI binds to. No handle is stored here — see the
        // class doc: handles are opened per query and closed immediately.
        private sealed class DiskEntry
        {
            public DiskInfo Info;
            public DiskInterop.DISK_PERFORMANCE Prev;
            public bool HasBaseline;
            public int Failures;
            public long LastSlowLogTick;   // 上次记「本盘查询慢」的时间（限流用）
            // 慢盘降级：某次查询超过 500ms → 该盘**降到每 5 秒查一次**（不是「60 秒内完全不查」，那样插回来的盘会读数不刷新），
            // 否则 USB 桥接（尤其多 LUN 的移动硬盘）会把整个采样线程卡住 5 秒。
            public long SkipUntilTick;
            // 每盘自己的 60 拍利用率历史（磁盘详情「汇总/单盘」切换用，2026-11-23）
            public readonly Queue<double> History = new Queue<double>(MaxHistory + 1);
        }

        // 被隐藏的外接（USB）设备数：只用于界面提示「另有 N 个外接设备未显示」
        private readonly Dictionary<int, DiskEntry> _disks = new Dictionary<int, DiskEntry>();
        private readonly Queue<double> _history = new Queue<double>(MaxHistory);
        private int _ticksSinceEnumerate = ReenumerateEveryTicks; // enumerate on the first Sample()
        // 2026-12-08：枚举次数。前两次属于启动阶段（不延后新盘号），之后进入稳定运行。
        private int _enumerationCount;

        // SMART（温度/通电/寿命）的变化以分钟计，没必要跟着 30 秒的重探跑：
        // 实测每 30 秒读一次会让紧随其后的 IOCTL_DISK_PERFORMANCE 偶发 200~900ms
        // （读写句柄打开会触发一次卷缓存刷新）。改成 5 分钟一次，干扰概率降一个量级。
        private const int SmartRefreshEveryEnumerates = 10;   // 10 × 30 tick ≈ 5 分钟

        // 单盘查询慢阈值（2026-11-23）：总步骤超 300ms 只知道「有盘慢」，不知道是哪块。
        // 这里对每块盘单独计时，超过 100ms 记一条带盘号的 WARN；同盘 60 秒内只记一次。
        private const int SlowQueryMs = 100;
        private static readonly long SlowLogIntervalTicks = System.Diagnostics.Stopwatch.Frequency * 60L;
        private int _enumeratesSinceSmart;

        // The 显示方式 last used to build the headline (taskbar STA thread only). A change
        // clears the history so the chart never mixes values computed under two semantics.
        private MetricDisplayMode _lastMode = MetricDisplayMode.Average;
        private int _lastSpecificIndex = -1;

        /// <param name="mode">Headline source (设置 → 采样项目 → 磁盘 → 显示方式): the mean
        /// or max of per-disk utilization, or one specific disk's.</param>
        /// <param name="specificIndex">The PhysicalDrive index for
        /// <see cref="MetricDisplayMode.Specific"/>; ignored otherwise. A specific disk that
        /// isn't currently present falls back to the mean of the remaining disks (the
        /// setting survives — its own values resume when it returns).</param>
        public DiskSample Sample(MetricDisplayMode mode, int specificIndex)
        {
            if (mode != _lastMode || specificIndex != _lastSpecificIndex)
            {
                _history.Clear();
                _lastMode = mode;
                _lastSpecificIndex = specificIndex;
            }

            if (++_ticksSinceEnumerate >= ReenumerateEveryTicks)
            {
                Reenumerate();
                _ticksSinceEnumerate = 0;
            }

            // Every disk is queried every tick regardless of the mode — the detail view's
            // per-disk tabs need all of them live; the mode only picks the headline.
            double utilSum = 0;
            double utilMax = 0;
            double specificUtil = 0;
            bool specificFound = false;
            int utilCount = 0;
            foreach (var entry in _disks.Values)
            {
                // 外接（USB/SD）不参与实时采样：单次 IOCTL 可能耗时数秒，会让整拍卡死（2026-11-24）
                if (entry.Info.Kind == DiskKind.Usb || entry.Info.Kind == DiskKind.Sd) continue;

                // 慢盘在跳过期里：跳过查询，沿用上次读数（否则整拍被 USB 桥拖住数秒）
                if (entry.SkipUntilTick != 0 && System.Diagnostics.Stopwatch.GetTimestamp() < entry.SkipUntilTick)
                {
                    utilCount++;
                    utilSum += entry.Info.UtilPercent;
                    continue;
                }
                if (QueryDisk(entry))
                {
                    utilSum += entry.Info.UtilPercent;
                    if (entry.Info.UtilPercent > utilMax) utilMax = entry.Info.UtilPercent;
                    if (entry.Info.Index == specificIndex)
                    {
                        specificUtil = entry.Info.UtilPercent;
                        specificFound = true;
                    }
                    utilCount++;
                }
            }

            // Failed disks are removed AFTER the loop (removing mid-iteration would
            // invalidate the dictionary enumerator).
            var dead = new List<DiskEntry>();
            foreach (var entry in _disks.Values)
                if (entry.Failures >= MaxConsecutiveFailures) dead.Add(entry);
            foreach (var entry in dead) RemoveDisk(entry);

            double headline;
            switch (mode)
            {
                case MetricDisplayMode.Max:
                    headline = utilMax;
                    break;
                case MetricDisplayMode.Specific:
                    // The chosen disk is absent (unplugged): fall back to the mean of the
                    // remaining disks. The setting is kept untouched, so the specific
                    // disk's own values resume automatically when it comes back.
                    headline = specificFound ? specificUtil
                                             : utilCount > 0 ? utilSum / utilCount : 0;
                    break;
                default: // Average
                    headline = utilCount > 0 ? utilSum / utilCount : 0;
                    break;
            }
            foreach (var e in _disks.Values)
            {
                e.History.Enqueue(e.Info.UtilPercent);
                while (e.History.Count > MaxHistory) e.History.Dequeue();
            }

            // 分区剩余空间（2026-11-24）：盘符由枚举阶段给出，这里每拍查一次 GetDiskFreeSpaceEx
            foreach (var e in _disks.Values)
            {
                var (spaceText, bar) = FormatVolumes(e.Info.DriveLetters);
                e.Info.VolumeSpaceText = spaceText;
                e.Info.VolumeBar = bar;
            }

            _history.Enqueue(headline);
            while (_history.Count > MaxHistory) _history.Dequeue();

            // Publish a FRESH list each tick (the snapshot contract is never-mutated
            // objects; the DiskInfo items inside are the long-lived INPC ones).
            var disks = new List<DiskInfo>(_disks.Count);
            var sorted = new List<int>(_disks.Keys);
            sorted.Sort();
            foreach (var key in sorted) disks.Add(_disks[key].Info);

            return new DiskSample
            {
                HeadlinePercent = headline,
                History = _history.ToArray(),
                Disks = disks,
                DiskIndices = sorted.ToArray(),
                DiskHistories = BuildHistories(sorted),
            };
        }

        // ---------- per-tick: one IOCTL_DISK_PERFORMANCE per disk + Taskmgr's delta math ----------
        private bool QueryDisk(DiskEntry entry)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool ok = QueryDiskCore(entry);
            long ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000L
                      / System.Diagnostics.Stopwatch.Frequency;
            // 冷启动豁免（2026-11-24）：进程启动 5 秒内首次查询含设备初始化，慢是正常的
            //
            // 两条**独立**条件（不能互相嵌套，否则 ② 会被 ① 的 60 秒限流挡住）：
            //   ① 慢且非预热 + 同盘 ≥60 秒未报 → Warn
            //   ② ms ≥ 500 → 该盘降到 5 秒查一次（每次都判；2026-12-08 由 800 下调到 500）

            // ② 慢盘降频：每次查询都判，不受日志限流影响
            // 2026-12-08：阈值 800→500ms、时长 3s→5s（实测有盘会到 400~600ms）。
            if (ms >= 500)
            {
                // 慢盘降频（2026-11-24 起）：降到每 5 秒查一次 —— 既不拖住整拍，数值也还在动。
                entry.SkipUntilTick = System.Diagnostics.Stopwatch.GetTimestamp()
                                       + System.Diagnostics.Stopwatch.Frequency * 5L;
            }

            // ① 慢步骤记录：同盘 60 秒限流
            if (ms >= SlowQueryMs && !SystemSampler.InWarmup)
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (entry.LastSlowLogTick == 0 || now - entry.LastSlowLogTick >= SlowLogIntervalTicks)
                {
                    entry.LastSlowLogTick = now;
                    Logger.Warn($"磁盘查询慢：PhysicalDrive{entry.Info.Index}（{entry.Info.Name}）用时 {ms}ms"
                                + (ms >= 300 ? "——疑似低功耗唤醒或盘忙" : ""));
                }
            }
            return ok;
        }

        private bool QueryDiskCore(DiskEntry entry)
        {
            // Open fresh, query, close — never retain the handle (it would veto USB
            // safe-eject; see the class doc).
            using (var handle = OpenDisk(entry.Info.Index))
            {
                if (handle.IsInvalid)
                {
                    // A vanished disk: zero its metrics; Sample() drops it after a few
                    // strikes (the periodic re-enumeration picks it back up if it returns).
                    entry.Failures++;
                    Logger.WarnOnce($"disk-open-{entry.Info.Index}",
                        $"PhysicalDrive{entry.Info.Index}（{entry.Info.Name}）打开失败 err={Marshal.GetLastWin32Error()}（设备已移除？）——指标归零");
                    ZeroMetrics(entry.Info);
                    return false;
                }

                var perf = new DiskInterop.DISK_PERFORMANCE();
                int size = Marshal.SizeOf<DiskInterop.DISK_PERFORMANCE>();
                bool ok = DiskInterop.DeviceIoControl(
                    handle, DiskInterop.IOCTL_DISK_PERFORMANCE,
                    null, 0, ref perf, (uint)size, out _, IntPtr.Zero);

                if (!ok)
                {
                    entry.Failures++;
                    Logger.WarnOnce($"disk-ioctl-{entry.Info.Index}",
                        $"IOCTL_DISK_PERFORMANCE 查询失败 err={Marshal.GetLastWin32Error()}（PhysicalDrive{entry.Info.Index}）——指标归零");
                    ZeroMetrics(entry.Info);
                    return false;
                }
                entry.Failures = 0;
                return ApplyPerf(entry, perf);
            }
        }

        // The Taskmgr delta math against the previous cumulative counters.
        private static bool ApplyPerf(DiskEntry entry, DiskInterop.DISK_PERFORMANCE perf)
        {
            if (!entry.HasBaseline)
            {
                // First sighting (or post-change resync): establish the baseline only —
                // a delta against nothing would spike (Taskmgr's resync branch does the same).
                entry.Prev = perf;
                entry.HasBaseline = true;
                ZeroMetrics(entry.Info);
                return true;
            }

            long dt = perf.QueryTime - entry.Prev.QueryTime;   // 100ns units（系统时间戳，~10ms 粒度）
            if (dt <= 0)
            {
                ZeroMetrics(entry.Info);
            }
            else
            {
                long idleDelta = perf.IdleTime - entry.Prev.IdleTime;
                double util = idleDelta < dt ? (1.0 - (double)idleDelta / dt) * 100.0 : 0.0;
                if (util < 0) util = 0;
                if (util > 100) util = 100;

                double seconds = dt / 10_000_000.0;
                long read = (long)((perf.BytesRead - entry.Prev.BytesRead) / seconds);
                long write = (long)((perf.BytesWritten - entry.Prev.BytesWritten) / seconds);
                if (read < 0) read = 0;
                if (write < 0) write = 0;

                // 任务管理器只除读计数 —— 反汇编核对过，这里保持同口径；无读时用未除的总值。
                // WDK DISK_PERFORMANCE：ReadCount/WriteCount 为 ULONG，这里用 long 差值避免
                // 32 位有符号溢出/回绕产生假数据。
                double resp = ((perf.WriteTime - entry.Prev.WriteTime) +
                               (perf.ReadTime - entry.Prev.ReadTime)) / 10_000.0; // → ms
                long readOps = (long)perf.ReadCount - entry.Prev.ReadCount;
                if (readOps != 0) resp /= readOps;   // 只除读计数 = 任务管理器口径（上游核对过）
                if (resp < 0) resp = 0;

                entry.Info.UtilPercent = util;
                entry.Info.ReadBytesPerSec = read;
                entry.Info.WriteBytesPerSec = write;
                entry.Info.ResponseMs = resp;

                // IOPS（2026-11-24）：计数是累计值，取与上一拍的差再除以秒数。
                long writeOps = (long)perf.WriteCount - entry.Prev.WriteCount;
                if (writeOps < 0) writeOps = 0;
                entry.Info.ReadIops = readOps > 0 ? readOps / seconds : 0;
                entry.Info.WriteIops = seconds > 0 ? writeOps / seconds : 0;
                entry.Info.IopsValid = true;
            }

            entry.Prev = perf;
            return true;
        }

        private static SafeFileHandle OpenDisk(int index)
            => DiskInterop.CreateFileW(
                $@"\\.\PhysicalDrive{index}", 0,
                DiskInterop.FILE_SHARE_READ_WRITE, IntPtr.Zero,
                DiskInterop.OPEN_EXISTING, 0, IntPtr.Zero);

        private static void ZeroMetrics(DiskInfo info)
        {
            info.UtilPercent = 0;
            info.ReadBytesPerSec = 0;
            info.WriteBytesPerSec = 0;
            info.ReadIops = 0;
            info.WriteIops = 0;
            info.IopsValid = false;
            info.ResponseMs = 0;
        }

        // ---------- enumeration: probe \\.\PhysicalDriveN, classify, keep stable DiskInfos ----------
        private void Reenumerate()
        {
            bool refreshSmart = _enumeratesSinceSmart == 0;
            // 刷新后从 1 开始累加，等到 10 再刷（≈5 分钟）；不刷则继续累加
            _enumeratesSinceSmart = refreshSmart ? 1 : _enumeratesSinceSmart + 1;
            if (_enumeratesSinceSmart >= SmartRefreshEveryEnumerates) _enumeratesSinceSmart = 0;
            ReenumerateCore(refreshSmart);
        }

        private void ReenumerateCore(bool refreshSmart)
        {
            var seen = new HashSet<int>();
            // 卡点在 OpenDisk(i) —— 刚插入未初始化的 U 盘，CreateFileW 会卡到设备超时（约 10 秒）。
            //
            // 前两版的问题：
            //   ① 所有新盘号都跳过一轮 → 首次启动时内置盘也要等 30 秒（明显退步）
            //   ② 只在 i > maxKnown 时跳过 → 首次启动 0 号打开后，1、2 号又变成「新盘」被延后
            //
            // 第三版：只有【程序已经跑起来（_enumerationCount > 2）】才启用延后。
            //   · 启动阶段（前两次枚举）：全部正常打开 —— 内置盘立刻出现
            //   · 稳定运行中冒出新盘号：延后一轮（这才是「运行中插 U 盘」的场景）
            bool steadyState = _enumerationCount > 2;
            bool hasDeferred = false;
            for (int i = 0; i <= MaxProbeIndex; i++)
            {
                if (steadyState && !_disks.ContainsKey(i) && !_deferOpenUntil.Contains(i))
                {
                    _deferOpenUntil.Add(i);   // 运行中新出现的盘号：下一轮再开
                    hasDeferred = true;
                    continue;
                }

                var handle = OpenDisk(i);
                if (handle.IsInvalid)
                {
                    _deferOpenUntil.Remove(i);   // 盘号不存在：清记录
                    continue;
                }
                _deferOpenUntil.Remove(i);       // 打开成功

                if (_disks.TryGetValue(i, out var existing))
                {
                    // Already tracked — keep its baseline, drop the probe handle.
                    handle.Dispose();
                    // 已在跟踪的盘：按 5 分钟节流刷新（见 SmartRefreshEveryEnumerates）
                    if (refreshSmart && existing.Info.Kind != DiskKind.Usb && existing.Info.Kind != DiskKind.Sd)
                        ApplySmartInfo(existing.Info, i);
                    seen.Add(i);
                    continue;
                }

                if (!TryClassify(handle, i, out string name, out var kind))
                {
                    // FileBackedVirtual (VHD) 或查询失败的盘：一律排除（与任务管理器一致）。
                    handle.Dispose();
                    continue;
                }

                // Never retain the probe handle (see the class doc) — each tick reopens.
                handle.Dispose();
                var info = new DiskInfo(i, name, kind);
                // 外接盘（USB/SD）不试 SMART：桥接多不支持，每次尝试要等一串超时 → 拖启动
                if (kind != DiskKind.Usb && kind != DiskKind.Sd)
                    ApplySmartInfo(info, i);
                _disks[i] = new DiskEntry
                {
                    Info = info,
                    HasBaseline = false,
                };
                seen.Add(i);
                Logger.Info($"发现磁盘 PhysicalDrive{i}（{name}，{kind}）——纳入每 tick IOCTL_DISK_PERFORMANCE 采样"
                          + $"；温度={info.TemperatureText} 通电={info.PowerOnHoursText} 剩余寿命={info.LifePercentText}");
            }

            // Drop disks that no longer probe open (unplugged since the last enumeration).
            var gone = new List<int>();
            foreach (var key in _disks.Keys)
                if (!seen.Contains(key)) gone.Add(key);
            foreach (var key in gone)
            {
                RemoveDisk(_disks[key]);
                _deferOpenUntil.Remove(key);   // 盘走了，延后记录也清掉
            }

            _enumerationCount++;

            // 有盘在延后队列里 → 把下次枚举提前（否则要等满 30 拍）
            // _ticksSinceEnumerate 是「距上次枚举的拍数」，清零 = 下一拍立刻再枚举
            if (hasDeferred) _ticksSinceEnumerate = ReenumerateEveryTicks - 1;

            UpdateDriveLetters();
        }

        private void RemoveDisk(DiskEntry entry)
        {
            _disks.Remove(entry.Info.Index);
            Logger.Info($"磁盘 PhysicalDrive{entry.Info.Index}（{entry.Info.Name}）已移除（拔出或连续 {MaxConsecutiveFailures} 次查询失败）");
        }

        /// <summary>按 sorted 里的顺序把每盘历史拍成数组（详情页按盘号查）。</summary>
        private double[][] BuildHistories(List<int> sorted)
        {
            var all = new double[sorted.Count][];
            for (int i = 0; i < sorted.Count; i++) all[i] = _disks[sorted[i]].History.ToArray();
            return all;
        }
    }
}
