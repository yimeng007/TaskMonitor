// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace task_monitor
{
    /// <summary>Physical disk kind, classified exactly the way Task Manager does
    /// (bus type first — USB/SD/SCM/eMMC/UFS/VHD — seek-penalty fallback → SSD/HDD).</summary>
    internal enum DiskKind
    {
        Unknown,
        Ssd,
        Hdd,
        Scm,
        Usb,
        Sd,
        Emmc,   // STORAGE_BUS_TYPE.BusTypeMmc (0x0D) — eMMC soldered onboard
        Ufs,    // STORAGE_BUS_TYPE.BusTypeUfs (0x13) — Universal Flash Storage onboard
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

        // 已用寿命百分比（0 = 全新，100 = 预估寿命耗尽）——三条 SMART 通道统一成「已用」口径：
        //   NVMe: percentage_used（官方 NVME_HEALTH_INFO_LOG.PercentageUsed，允许 >100）
        //   SATA: 属性 0xE7/0xCA 归一化值是「剩余」，解析时换算成 100 - normalized
        //   WMI:  MSFT_StorageReliabilityCounter.Wear（官方：100% = 预估磨损极限到达，即已用）
        // 界面只显示「剩余寿命 = 100 - 已用」，因此内部绝不能再存「剩余」，否则会翻反。
        private int? _lifeUsedPercent;
        public int? LifeUsedPercent
        {
            get => _lifeUsedPercent;
            internal set
            {
                if (_lifeUsedPercent != value)
                {
                    _lifeUsedPercent = value;
                    Notify(nameof(LifeUsedPercent));
                    Notify(nameof(LifePercentText));
                }
            }
        }

        public string PowerOnHoursText => _powerOnHours.HasValue
            ? (_powerOnHours.Value >= 10000
                ? $"{_powerOnHours.Value / 1000} 千小时"
                : $"{_powerOnHours.Value} 小时")
            : "--";

        public string LifePercentText => _lifeUsedPercent.HasValue
            ? $"{Math.Max(0, 100 - _lifeUsedPercent.Value)}%"     // 剩余寿命 = 100 - 已用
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
        // 2026-12-08 修：原来这三个是自动属性，setter 不发通知，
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
                // FormatVolumes 每拍都 new 数组，引用必不同；不做内容比较的话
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
    }
}
