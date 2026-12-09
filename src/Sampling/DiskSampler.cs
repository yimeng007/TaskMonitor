// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace task_monitor
{
    /// <summary>Physical disk kind, classified exactly the way Task Manager does
    /// (bus type first, seek-penalty fallback → SSD/HDD).</summary>
    internal enum DiskKind
    {
        Unknown,
        Ssd,
        Hdd,
        Scm,
        Usb,
        Sd,
    }

    /// <summary>
    /// One physical disk's identity + live metrics. Identity (Index/Name/Kind) is fixed
    /// at enumeration; the metrics are updated in place each second by
    /// <see cref="DiskSampler"/> (on the taskbar STA thread) and observed by the disk
    /// detail view through INotifyPropertyChanged (WPF marshals the change notification
    /// to the UI thread — this is why tabs can bind once and never rebind, preserving
    /// the selected tab across ticks).
    /// </summary>
    internal sealed class DiskInfo : INotifyPropertyChanged
    {
        public int Index { get; }                    // N of \\.\PhysicalDriveN
        public string Name { get; }                  // vendor + product model string
        public DiskKind Kind { get; }
        /// <summary>标签页标题：按盘符（C盘 / **C·D盘** —— 原注释写「C盘·D盘」，实际输出是「C·D盘」，只有第一个带「盘」字）；无盘符的盘回退「硬盘 N」以免重名。</summary>
        public string TabTitle
        {
            get
            {
                if (string.IsNullOrEmpty(_driveLetters)) return $"硬盘 {Index}";
                string[] letters = _driveLetters.Replace(":", "")
                                                .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (letters.Length == 0) return $"硬盘 {Index}";
                // 2026-11-29：按**国内用户默认叫法**——分区叫"C盘/D盘"（资源管理器"本地磁盘(C:)"的口语），
                // 物理设备才叫"硬盘"（下面的"硬盘：型号"那一行）。多分区时列成 "C盘·D盘"。
                return letters.Length == 1 ? letters[0] + "盘" : string.Join("·", letters) + "盘";
            }
        }

        internal DiskInfo(int index, string name, DiskKind kind)
        {
            Index = index;
            Name = name;
            Kind = kind;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private string _driveLetters = "";          // "C: D:" — letters whose volumes sit on this disk

        // 磁盘温度（℃）。null = 读不到（老系统 / USB 盒 / 驱动不报）——界面显示占位横线，不猜 0。
        private float? _temperatureC;
        public float? TemperatureC
        {
            get => _temperatureC;
            internal set
            {
                if (_temperatureC != value)
                {
                    _temperatureC = value;
                    Notify(nameof(TemperatureC));
                    Notify(nameof(TemperatureText));
                }
            }
        }

        /// <summary>"39 ℃" 或占位横线：详情页直接绑这个。</summary>
        public string TemperatureText => _temperatureC.HasValue
            ? $"{_temperatureC.Value:F0} ℃"
            : "--";

        // 以下三项只有 NVMe SMART log 才给（SATA 走 ATA SMART，暂未实现）→ null 时显示占位横线。
        private ulong? _powerOnHours;
        public ulong? PowerOnHours
        {
            get => _powerOnHours;
            internal set
            {
                if (_powerOnHours != value)
                {
                    _powerOnHours = value;
                    Notify(nameof(PowerOnHours));
                    Notify(nameof(PowerOnHoursText));
                }
            }
        }

        private int? _lifePercent;      // 已用寿命 %（NVMe percentage_used）
        public int? LifePercent
        {
            get => _lifePercent;
            internal set
            {
                if (_lifePercent != value)
                {
                    _lifePercent = value;
                    Notify(nameof(LifePercent));
                    Notify(nameof(LifePercentText));
                }
            }
        }

        public string PowerOnHoursText => _powerOnHours.HasValue
            ? (_powerOnHours.Value >= 10000
                ? $"{_powerOnHours.Value / 1000} 千小时"
                : $"{_powerOnHours.Value} 小时")
            : "--";

        public string LifePercentText => _lifePercent.HasValue
            ? $"{Math.Max(0, 100 - _lifePercent.Value)}%"     // 剩余寿命 = 100 - 已用
            : "--";

        // Space-joined drive letters on this disk ("C: D:"); empty when it holds no
        // mounted volume. Refreshed at each re-enumeration (mounts change over time).
        /// <summary>外接设备（USB / SD）。内置盘走完整信息，外接只显示能拿到的那几项。</summary>
        public bool IsExternal => Kind == DiskKind.Usb || Kind == DiskKind.Sd;

        /// <summary>外部存储列表用的一行摘要：类型 · 容量 · 读写。</summary>
        public string ExternalSummary
        {
            get
            {
                string kind = Kind == DiskKind.Usb ? "USB" : Kind == DiskKind.Sd ? "SD" : "外接";
                string vol = string.IsNullOrEmpty(VolumeSpaceText) ? "" : " · " + VolumeSpaceText;
                // 外接设备不采样实时读写（桥接单次查询可能数秒），这里只报类型与容量
                return $"{kind}{vol}";
            }
        }

        public string DriveLetters
        {
            get => _driveLetters;
            internal set
            {
                if (_driveLetters != value)
                {
                    _driveLetters = value;
                    Notify(nameof(DriveLetters));
                    Notify(nameof(TabTitle));
                }
            }
        }

        private double _utilPercent;
        private long _readBytesPerSec;
        private long _writeBytesPerSec;
        private double _responseMs;

        public double UtilPercent
        {
            get => _utilPercent;
            internal set { if (_utilPercent != value) { _utilPercent = value; Notify(nameof(UtilPercent)); } }
        }

        public long ReadBytesPerSec
        {
            get => _readBytesPerSec;
            internal set { if (_readBytesPerSec != value) { _readBytesPerSec = value; Notify(nameof(ReadBytesPerSec)); } }
        }

        public long WriteBytesPerSec
        {
            get => _writeBytesPerSec;
            internal set { if (_writeBytesPerSec != value) { _writeBytesPerSec = value; Notify(nameof(WriteBytesPerSec)); } }
        }

        // IOPS 与分区剩余空间（2026-11-24 加）
        // 2026-12-08 修（未评审领域复审 K2）：原来这三个是自动属性，setter 不发通知，
        // 而 IopsText 是它们的只读拼装 —— 界面永远停在初始值。
        // 现在底层值一变就通知 IopsText（含首拍 IopsValid false→true）。
        public double ReadIops
        {
            get => _readIops;
            internal set { if (_readIops != value) { _readIops = value; Notify(nameof(IopsText)); } }
        }
        private double _readIops;

        public double WriteIops
        {
            get => _writeIops;
            internal set { if (_writeIops != value) { _writeIops = value; Notify(nameof(IopsText)); } }
        }
        private double _writeIops;
        // 只有「首拍建基线 / 计数器无效」时才是没数据；真 0 要显示 0，不能显示 "—"（2026-11-24）
        public bool IopsValid
        {
            get => _iopsValid;
            internal set { if (_iopsValid != value) { _iopsValid = value; Notify(nameof(IopsText)); } }
        }
        private bool _iopsValid;

        public string IopsText
            => !IopsValid ? "—" : $"读 {FmtIops(ReadIops)} · 写 {FmtIops(WriteIops)} 次/秒";

        private string _volumeSpaceText = "";
        public string VolumeSpaceText
        {
            get => _volumeSpaceText;
            internal set
            {
                if (_volumeSpaceText == value) return;
                _volumeSpaceText = value;
                Notify(nameof(VolumeSpaceText));
            }
        }

        // 容量横条（2026-11-24）：四个值 = 已用 / 0 / 0 / 剩余，与 GPU 显存条同一控件
        private long[] _volumeBar;
        /// <summary>两段容量分段是否完全相同（长度或任一元素不同即不同）。</summary>
        private static bool SameBar(long[] a, long[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public long[] VolumeBar
        {
            get => _volumeBar;
            internal set
            {
                // B6（评审）：FormatVolumes 每拍都 new 数组，引用必不同；不做内容比较的话
                // 每秒都会多一次 PropertyChanged + 重绘（容量根本没变）。
                if (SameBar(_volumeBar, value)) return;
                _volumeBar = value;
                Notify(nameof(VolumeBar));
                Notify(nameof(VolumePercentText));
                Notify(nameof(VolumePercentOnFill));
            }
        }

        /// <summary>容量已用百分比（画在横条里）：46% 这种。</summary>
        public string VolumePercentText
        {
            get
            {
                var bar = _volumeBar;
                if (bar == null || bar.Length < 4) return "";
                long total = 0;
                for (int i = 0; i < bar.Length; i++) total += bar[i];
                if (total <= 0) return "";
                double used = bar[0];
                return $"{(used * 100.0 / total):F0}%";
            }
        }

        // <summary> 横条里的百分比压在"已用蓝条"上还是"空白轨道"上（2026-11-24 反转反色）。 true → 文字用白色（压在蓝条上）；false → 用主题前景色（压在轨道上）。 判据：已用比例 ≥ 45% 时，居中的文字基本都落在蓝条里。 </summary>
        public bool VolumePercentOnFill
        {
            get
            {
                var bar = _volumeBar;
                if (bar == null || bar.Length < 4) return false;
                long total = 0;
                for (int i = 0; i < bar.Length; i++) total += bar[i];
                if (total <= 0) return false;
                return bar[0] * 100L / total >= 45;
            }
        }

        private static string FmtIops(double v)
            => v >= 1000 ? $"{v / 1000.0:F1}k" : $"{v:F0}";

        public double ResponseMs
        {
            get => _responseMs;
            internal set { if (_responseMs != value) { _responseMs = value; Notify(nameof(ResponseMs)); } }
        }

        private void Notify(string propertyName)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    /// <summary>
    /// A disk-only sample: the headline utilization (what the overlay column and the
    /// detail chart show — the mean / max across disks or one specific disk's, per the
    /// 显示方式 setting), its 60-tick history, and the per-disk live metrics (the stable
    /// <see cref="DiskInfo"/> objects, updated in place).
    /// </summary>
    internal struct DiskSample
    {
        public double HeadlinePercent;          // 0–100, per the 显示方式 setting (MetricDisplayMode)
        public double[] History;                // recent HeadlinePercent (oldest→newest), for the chart
            // 每盘历史（与 Disks 同序）：DiskIndices[i] 对应 DiskHistories[i] 的 60 拍
            public int[] DiskIndices;
            public double[][] DiskHistories;
        public List<DiskInfo> Disks;            // per-disk live metrics
        // 被隐藏的外接（USB）设备数量（2026-11-24）：外接盘不混进内置盘的标签组
    }

    /// <summary>
    /// 按盘统计利用率/读/写/平均响应（公式与任务管理器 WdcDiskMonitor::Query 一致）：
    ///   利用率% = (1 − IdleΔ/QueryTimeΔ)×100；读=B/s BytesReadΔ/(QueryTimeΔ/10⁷)
    ///   平均响应ms = (ReadTimeΔ+WriteTimeΔ)/10⁴，再除以 ReadCountΔ（⚠ 只除读计数 ——
    ///   任务管理器本身就是这个口径，含这个怪癖，反汇编核对过；无读时用未除的总值，负→0）
    /// 类型只在枚举时判一次（BusType + SeekPenalty=false→SSD）。
    /// 每 30 tick 重探一次以支持热插拔；基线与盘号绑定，重探后仍有效。
    /// 句柄**绝不跨 tick 保留** —— 常开的 PhysicalDrive 句柄会否决 PnP query-remove，
    /// 导致 U 盘"安全弹出"报设备被占用；每 tick 开一次零权限句柄开销可忽略。
    /// </summary>
    internal sealed class DiskSampler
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

            long dt = perf.QueryTime - entry.Prev.QueryTime;   // 100ns units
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

                // **撤销**那处改动，恢复上游写法。
                // 原因：类说明（本文件 305 行附近）明确写了「只除读计数是任务管理器自己的
                // 算法，含这个怪癖，**反汇编核对过**；无读时用未除的总值」。
                // 我当时按 \LogicalDisk(_Total)\Avg. Disk sec/Transfer 的口径（读写合计）改，
                // 但那是另一个指标，不是任务管理器详情页显示的那个数 —— 改错了，且与类说明矛盾。
                double resp = ((perf.WriteTime - entry.Prev.WriteTime) +
                               (perf.ReadTime - entry.Prev.ReadTime)) / 10_000.0; // → ms
                int readOps = perf.ReadCount - entry.Prev.ReadCount;
                if (readOps != 0) resp /= readOps;   // 只除读计数 = 任务管理器口径（上游核对过）
                if (resp < 0) resp = 0;

                entry.Info.UtilPercent = util;
                entry.Info.ReadBytesPerSec = read;
                entry.Info.WriteBytesPerSec = write;
                entry.Info.ResponseMs = resp;

                // IOPS（2026-11-24）：计数是累计值，取与上一拍的差再除以秒数。
                // 保留「只算一次」的去重，但负数要在求和前清掉
                // （原写法放在求和之后，负数会先进合计）。
                int writeOps = unchecked((int)(perf.WriteCount - entry.Prev.WriteCount));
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
                    // （原「外接设备单独统计」分支已删：该方案 2026-11-24 回滚，
                    //   isExternal 恒 false 从未进入、_hiddenExternal 还只增不减，整套残留清掉。）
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

        // ---------- volume → disk mapping (the "(C: D:)" in the tab titles) ----------
        // For every mounted letter, open the volume (\\.\C:) zero-access and ask which
        // physical disk(s) its extent(s) live on — the same IOCTL_VOLUME_GET_VOLUME_DISK_
        // EXTENTS mapping Taskmgr's GetDiskExtents uses. Runs only at re-enumeration
        // (every 30 ticks); a volume spanning several disks shows its letter on each.
        private void UpdateDriveLetters()
        {
            var byDisk = new Dictionary<int, List<string>>();
            foreach (string drive in Environment.GetLogicalDrives())   // "C:\"
            {
                string path = @"\\.\" + drive.TrimEnd('\\');
                var handle = DiskInterop.CreateFileW(
                    path, 0, DiskInterop.FILE_SHARE_READ_WRITE, IntPtr.Zero,
                    DiskInterop.OPEN_EXISTING, 0, IntPtr.Zero);
                if (handle.IsInvalid) continue;
                try
                {
                    // DISK_EXTENTS: uint NumberOfDiskExtents at 0x00, then 4 bytes ALIGNMENT
                    // PADDING, then DISK_EXTENT[NumberOfDiskExtents] at 0x08 — each 24 bytes
                    // (DWORD DiskNumber + pad + LARGE_INTEGER StartingOffset + ExtentLength).
                    // The first extent is NOT at 0x04 (that reads the zero padding and maps
                    // every letter to disk 0).
                    var buf = new byte[8 + 8 * 24];
                    if (!DiskInterop.DeviceIoControl(
                            handle, DiskInterop.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                            null, 0, buf, (uint)buf.Length, out _, IntPtr.Zero))
                        continue;

                    int count = BitConverter.ToInt32(buf, 0);
                    string letter = drive.Substring(0, 2);
                    for (int e = 0; e < count && e < 8; e++)
                    {
                        int diskNumber = BitConverter.ToInt32(buf, 8 + e * 24);
                        if (!byDisk.TryGetValue(diskNumber, out var letters))
                            byDisk[diskNumber] = letters = new List<string>();
                        if (!letters.Contains(letter)) letters.Add(letter);
                    }
                }
                finally { handle.Dispose(); }
            }

            foreach (var kv in _disks)
            {
                var letters = byDisk.TryGetValue(kv.Key, out var l) ? l : null;
                letters?.Sort(StringComparer.Ordinal);
                kv.Value.Info.DriveLetters = letters == null ? "" : string.Join(" ", letters);
            }
        }

        private void RemoveDisk(DiskEntry entry)
        {
            _disks.Remove(entry.Info.Index);
            Logger.Info($"磁盘 PhysicalDrive{entry.Info.Index}（{entry.Info.Name}）已移除（拔出或连续 {MaxConsecutiveFailures} 次查询失败）");
        }

        // Query BusType + seek penalty + the vendor/product name. Returns false when the
        // disk should be excluded (FileBackedVirtual) — mirrors Taskmgr's ShouldIncludeDisk.
        // 优先走 NVMe SMART/Health log（CrystalDiskInfo 同款：一次拿到温度/通电/寿命），
        // 失败再退回 StorageDeviceTemperatureProperty（SATA / 老系统只有温度）。
        private static void ApplySmartInfo(DiskInfo info, int index)
        {
            if (TryQueryNvmeSmart(index, out float tempC, out ulong hours, out int usedPercent))
            {
                info.TemperatureC = tempC;
                info.PowerOnHours = hours;
                info.LifePercent = usedPercent;
                return;
            }

            // SATA / USB 移动硬盘：走 ATA SMART（2026-11-24 加）。
            // 机械盘与 SATA SSD 没有 NVMe 健康日志，这是它们唯一能拿到 温度/通电/寿命 的路。
            if (AtaSmart.TryRead(index, out var ata))
            {
                bool any = false;
                if (ata.HasTemperature) { info.TemperatureC = ata.TemperatureC; any = true; }
                if (ata.HasPowerOnHours) { info.PowerOnHours = (ulong)ata.PowerOnHours; any = true; }
                if (ata.HasLife) { info.LifePercent = ata.LifePercent; any = true; }
                if (any) return;
            }
            else
            {
                // 每次「发现磁盘」只调用一次，失败日志天然只记一次，便于现场判断是盘不支持还是代码问题
                Logger.Info($"磁盘 PhysicalDrive{index}（{info.Name}）SMART 不可读："
                            + "ATA 与存储层两条通道都失败（USB 桥接或不支持 SMART 的盘，属正常）");
            }
            info.TemperatureC = QueryTemperatureC(index);   // 兜底：只有温度
        }

        // NVMe SMART/Health log（Log Page 0x02），布局同 CrystalDiskInfo：
        //   头 48 字节（Query 8 + ProtocolSpecific 40）之后是 512 字节日志。
        // 字段（NVMe 1.4）：温度 K@1、寿命%@5、通电次数@112、通电小时@128。
        private static bool TryQueryNvmeSmart(int index, out float tempC, out ulong powerOnHours, out int usedPercent)
        {
            tempC = 0; powerOnHours = 0; usedPercent = 0;
            SafeFileHandle h = null;
            try
            {
                string devicePath = @"\\?\PhysicalDrive" + index.ToString();
                h = DiskInterop.CreateFileW(devicePath,
                    DiskInterop.GenericRead | DiskInterop.GenericWrite,
                    DiskInterop.FILE_SHARE_READ_WRITE, IntPtr.Zero, DiskInterop.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == null || h.IsInvalid) return false;

                const int header = DiskInterop.ProtocolSpecificHeaderSize;
                var buf = new byte[header + DiskInterop.NvmeSmartLogLength];

                // 依次尝试：Adapter(0x31) / Device(0x32) 两个属性 × subValue 0 / 0xFFFFFFFF。
                // 不同驱动栈接受哪个不一样（CDI 只用 Adapter，LibreHardwareMonitor 也只用 Adapter，
                // 加 Device 作兜底不吃亏）。
                int[] propIds = { DiskInterop.StorageAdapterProtocolSpecificProperty,
                                  DiskInterop.StorageDeviceProtocolSpecificProperty };
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    int propId = propIds[attempt / 2];
                    bool useMax = (attempt % 2) == 1;
                    Array.Clear(buf, 0, buf.Length);
                    BitConverter.GetBytes(propId).CopyTo(buf, DiskInterop.OffsetPropertyId);
                    BitConverter.GetBytes(0).CopyTo(buf, DiskInterop.OffsetQueryType);        // PropertyStandardQuery
                    BitConverter.GetBytes(DiskInterop.ProtocolTypeNvme).CopyTo(buf, DiskInterop.OffsetProtocolType);
                    BitConverter.GetBytes(DiskInterop.NvmeDataTypeLogPage).CopyTo(buf, DiskInterop.OffsetDataType);
                    BitConverter.GetBytes(DiskInterop.NvmeSmartLogId).CopyTo(buf, DiskInterop.OffsetRequestValue);
                    BitConverter.GetBytes(useMax ? unchecked((int)0xFFFFFFFF) : 0)
                        .CopyTo(buf, DiskInterop.OffsetRequestSubValue);
                    BitConverter.GetBytes(40).CopyTo(buf, DiskInterop.OffsetDataOffset);      // sizeof(ProtocolSpecific)
                    BitConverter.GetBytes(DiskInterop.NvmeSmartLogLength).CopyTo(buf, DiskInterop.OffsetDataLength);

                    if (!DiskInterop.DeviceIoControl(h, DiskInterop.IOCTL_STORAGE_QUERY_PROPERTY,
                            buf, (uint)buf.Length, buf, (uint)buf.Length, out _, IntPtr.Zero))
                    {
                        // 失败时把 Win32 错误码带出来：5=权限、87=参数、1=不支持该功能
                        int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                        Logger.Debug($"[磁盘温度] PhysicalDrive{index} NVMe SMART 失败"
                                   + $"（属性=0x{propId:X} sub={(useMax ? "FFFFFFFF" : "0")}）：err={err}");
                        continue;
                    }

                    int d = header;
                    int tempK = BitConverter.ToUInt16(buf, d + 1);
                    if (tempK <= 0 || tempK > 1000) return false;   // 不是开尔文 → 这条不通
                    tempC = tempK - 273.15f;
                    usedPercent = buf[d + 5];
                    // 通电次数（d+112）、通电小时（d+128）都是 128 位小端 → 取低 64 位足够
                    powerOnHours = BitConverter.ToUInt64(buf, d + 128);
                    if (powerOnHours == ulong.MaxValue) powerOnHours = 0;
                    return tempC > -40f && tempC < 150f;
                }
                return false;
            }
            catch { return false; }
            finally { h?.Dispose(); }
        }

        // 温度兜底路径（StorageDeviceTemperatureProperty，Win10 1709+ / NVMe 与 SATA 通用）。
        // 需读权限 → 单独开 GENERIC_READ 句柄；失败一律 null（USB 盒 / RAID / 老系统）→ 界面显示占位横线。
        private static float? QueryTemperatureC(int index)
        {
            SafeFileHandle h = null;
            try
            {
                string devicePath = @"\\?\PhysicalDrive" + index.ToString();
                h = DiskInterop.CreateFileW(devicePath, DiskInterop.GenericRead,
                    DiskInterop.FILE_SHARE_READ_WRITE, IntPtr.Zero, DiskInterop.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == null || h.IsInvalid) return null;

                var query = DiskInterop.MakePropertyQuery(DiskInterop.StorageDeviceTemperatureProperty);
                var buf = new byte[0x100];
                if (!DiskInterop.DeviceIoControl(h, DiskInterop.IOCTL_STORAGE_QUERY_PROPERTY,
                        query, (uint)query.Length, buf, (uint)buf.Length, out _, IntPtr.Zero))
                    return null;

                // STORAGE_TEMPERATURE_DATA_DESCRIPTOR{Version,Size,Critical,Warning,InfoCount,...}
                // 紧跟 STORAGE_TEMPERATURE_INFO[]：每项 0x10，[0].Temperature 在 +0x02（℃）。
                int count = BitConverter.ToUInt16(buf, 0x0C);
                if (count <= 0) return null;
                short raw = BitConverter.ToInt16(buf, 0x18 + 0x02);

                float c = raw;
                if (c > 200f) c = c / 10f - 273.15f;        // 个别驱动给 0.1K
                if (c < -60f || c > 150f) return null;       // 离谱值当读不到
                return c;
            }
            catch { return null; }
            finally { h?.Dispose(); }
        }

        private static bool TryClassify(SafeFileHandle handle, int index, out string name, out DiskKind kind)
        {
            // 「隐藏外接盘」方案已放弃（改回整盘一排显示），
            // out isExternal 这个参数随之失效 —— 恒为 false，
            // 调用方那段 if (isExternal) 永不进入，属废弃残留，一并清理。
            name = null;
            kind = DiskKind.Unknown;

            int busType = QueryBusType(handle, out string vendor, out string product);
            if (busType == DiskInterop.BusTypeFileBackedVirtual) return false;

            name = BuildName(vendor, product, index);

            switch (busType)
            {
                case DiskInterop.BusTypeScm: kind = DiskKind.Scm; return true;
                // USB 盘仍参与分类（Kind=Usb），但**不进每拍采样**（桥接单次查询可能数秒），也不试 SMART。
                // 界面上的归属（见 DiskDetailView.xaml.cs:112-114）：
                //   · 内置盘 → 上方标签页（每块一个 tab）
                //   · 外接盘 → 下方独立的「外部存储」块（ExternalSection）
                case DiskInterop.BusTypeUsb: kind = DiskKind.Usb; return true;
                case DiskInterop.BusTypeSd: kind = DiskKind.Sd; return true;
            }

            // Default HDD, upgraded to SSD when the device reports no seek penalty
            // (NVMe included — Taskmgr has no NVMe special case either).
            kind = QueryIncursSeekPenalty(handle) == false ? DiskKind.Ssd : DiskKind.Hdd;
            return true;
        }

        private static string BuildName(string vendor, string product, int index)
        {
            string name = ((vendor ?? "") + " " + (product ?? "")).Trim();
            // A disk whose identify strings are both empty would render as a blank row —
            // fall back to the PhysicalDrive number instead.
            if (name.Length == 0) name = $"PhysicalDrive{index}";
            return name;
        }

        // StorageDeviceProperty → STORAGE_DEVICE_DESCRIPTOR. Returns the BusType int (-1 on
        // failure) and extracts the ASCII vendor/product strings at their descriptor offsets.
        private static int QueryBusType(SafeFileHandle handle, out string vendor, out string product)
        {
            vendor = null;
            product = null;
            var query = DiskInterop.MakePropertyQuery(DiskInterop.StorageDeviceProperty);
            var buf = new byte[512];
            if (!DiskInterop.DeviceIoControl(handle, DiskInterop.IOCTL_STORAGE_QUERY_PROPERTY,
                    query, (uint)query.Length, buf, (uint)buf.Length, out _, IntPtr.Zero))
                return -1;

            // Offsets into STORAGE_DEVICE_DESCRIPTOR (x86/x64 identical — all fixed fields).
            int busType = BitConverter.ToInt32(buf, 0x1C);
            vendor = ReadDescriptorAscii(buf, BitConverter.ToInt32(buf, 0x0C));
            product = ReadDescriptorAscii(buf, BitConverter.ToInt32(buf, 0x10));
            return busType;
        }

        // Device descriptor strings are ASCII, space-padded, not necessarily terminated.
        private static string ReadDescriptorAscii(byte[] buf, int offset)
        {
            if (offset <= 0 || offset >= buf.Length) return null;
            int end = offset;
            while (end < buf.Length && buf[end] != 0) end++;
            return Encoding.ASCII.GetString(buf, offset, end - offset).Trim();
        }

        // StorageDeviceSeekPenaltyProperty → DEVICE_SEEK_PENALTY_DESCRIPTOR { Version, Size,
        // IncursSeekPenalty (1-byte BOOLEAN) }. Returns null when the query fails (caller
        // then keeps the HDD default, like Taskmgr's HarmlessError path).
        private static bool? QueryIncursSeekPenalty(SafeFileHandle handle)
        {
            var query = DiskInterop.MakePropertyQuery(DiskInterop.StorageDeviceSeekPenaltyProperty);
            var buf = new byte[0x0C];
            if (!DiskInterop.DeviceIoControl(handle, DiskInterop.IOCTL_STORAGE_QUERY_PROPERTY,
                    query, (uint)query.Length, buf, (uint)buf.Length, out _, IntPtr.Zero))
                return null;
            return buf[0x08] != 0;
        }

        /// <summary>按 sorted 里的顺序把每盘历史拍成数组（详情页按盘号查）。</summary>
        private double[][] BuildHistories(List<int> sorted)
        {
            var all = new double[sorted.Count][];
            for (int i = 0; i < sorted.Count; i++) all[i] = _disks[sorted[i]].History.ToArray();
            return all;
        }

        /// <summary>各盘符的「剩余 / 总量」；查不到就跳过该盘符。</summary>
        private static (string text, long[] bar) FormatVolumes(string driveLetters)
        {
            if (string.IsNullOrEmpty(driveLetters)) return ("", null);
            var parts = new List<string>(2);
            long[] bar = null;
            foreach (var raw in driveLetters.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string root = raw.TrimEnd(':') + ":\\";
                if (!SystemInfo.GetDiskFreeSpaceExW(root, out ulong freeUser, out ulong total, out _)) continue;
                if (total == 0) continue;
                // 2026-12-08 修：小于 1 GB 的分区按 MB 显示。
                // 原来固定用 GB + F0（0 位小数），128 MB 的老 U 盘会算成 0.112 GB → 显示「剩 0/0 GB」，
                // 用户看着像坏了（Windows 属性页写的是 115 MB）。小容量改用 MB 且取整。
                if (total < 1073741824UL)
                {
                    double totalMb = total / 1048576.0;
                    double freeMb = freeUser / 1048576.0;
                    parts.Add($"{raw.TrimEnd(':')}盘 剩 {freeMb:F0}/{totalMb:F0} MB");
                }
                else
                {
                    double totalGb = total / 1073741824.0;
                    double freeGb = freeUser / 1073741824.0;
                    parts.Add($"{raw.TrimEnd(':')}盘 剩 {freeGb:F0}/{totalGb:F0} GB");   // 分区按大众叫法写"C盘"
                }
                if (bar == null)     // 横条只画第一个分区（多分区时文字里都列出来）
                    bar = new long[] { (long)(total - freeUser), 0L, 0L, (long)freeUser };
            }
            return (string.Join(" · ", parts), bar);
        }
    }
}
