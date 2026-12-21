// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace task_monitor
{
    /// <summary>
    /// One GPU adapter's identity + live metrics. Identity (Name, memory caps) is fixed at
    /// enumeration; the metrics are updated in place each second by <see cref="GpuSampler"/>
    /// (on the taskbar STA thread) and observed by the GPU detail view through
    /// INotifyPropertyChanged — same long-lived-object contract as <see cref="DiskInfo"/>,
    /// so the view's pivot tabs bind once and keep their selection across ticks.
    /// </summary>
    internal sealed class GpuInfo : INotifyPropertyChanged
    {
        public string Name { get; }                 // DXCore DriverDescription ("NVIDIA GeForce …")
        public long SharedTotalBytes { get; }       // SharedSystemMemory — fixed while enumerated

        internal GpuInfo(string name, long sharedTotalBytes)
        {
            Name = name;
            SharedTotalBytes = sharedTotalBytes;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private string _tabTitle = "GPU";
        /// <summary>Tab header, Task Manager style: "GPU 0", "GPU 1". Assigned by the sampler
        /// at each enumeration (the numbering can shift when the adapter set changes).</summary>
        public string TabTitle
        {
            get => _tabTitle;
            internal set { if (_tabTitle != value) { _tabTitle = value; Notify(nameof(TabTitle)); } }
        }

        /// <summary>The N in "GPU N" — assigned with <see cref="TabTitle"/> at each
        /// enumeration. The 显示方式 "特定 GPU" setting identifies its pick by this number
        /// (same shift caveat as TabTitle).</summary>
        public int Index { get; internal set; }

        private double _utilPercent;
        /// <summary>0–100, MAX across the adapter's engines — Task Manager's aggregate rule.</summary>
        public double UtilPercent
        {
            get => _utilPercent;
            internal set { if (_utilPercent != value) { _utilPercent = value; Notify(nameof(UtilPercent)); } }
        }

        private string _temperatureText = "--";
        /// <summary>"65°C" (or "149°F" per the 温度单位 setting), or "--" when the driver
        /// doesn't report one (Taskmgr hides the row in that case; the popup shows the dash
        /// instead — the value staying visible tells the user the metric exists but is
        /// unsupported). Always produced by <see cref="GpuTempText.Format"/>.</summary>
        public string TemperatureText
        {
            get => _temperatureText;
            internal set { if (_temperatureText != value) { _temperatureText = value; Notify(nameof(TemperatureText)); } }
        }

        private float _temperatureCelsius = float.NaN;
        /// <summary>The last temperature read in °C — NaN when the driver doesn't report one.
        /// The numeric twin of <see cref="TemperatureText"/>: the taskbar headline (最高温度 /
        /// 特定 GPU) aggregates adapters by number, never by parsing the display string. No
        /// INotifyPropertyChanged — nothing binds it.</summary>
        public float TemperatureCelsius
        {
            get => _temperatureCelsius;
            internal set => _temperatureCelsius = value;
        }

        private string _topEngineText = "--";
        /// <summary>Dominant engine this tick, e.g. "3D" ("--" while idle / engine-less).</summary>
        public string TopEngineText
        {
            get => _topEngineText;
            internal set { if (_topEngineText != value) { _topEngineText = value; Notify(nameof(TopEngineText)); } }
        }

        private string _dedicatedText = "--";
        // 数值版（画「专用 / 共享 GPU 内存」横条用，2026-11-23）：单位字节，0 表示不可用
        public long DedicatedUsedBytes { get; private set; }
        public long DedicatedTotalBytes { get; private set; }
        public long SharedUsedBytes { get; private set; }

        internal void SetMemoryBytes(long dedUsed, long dedTotal, long shUsed)
        {
            DedicatedUsedBytes = dedUsed;
            DedicatedTotalBytes = dedTotal;
            SharedUsedBytes = shUsed;
            Notify(nameof(DedicatedBar));
            Notify(nameof(SharedBar));
            Notify(nameof(DedicatedPercentText));
            Notify(nameof(SharedPercentText));
        }

        // 横条要的「使用中 / 已修改 / 备用 / 空余」四段（后两段恒 0，末段是剩余量）
        public long[] DedicatedBar => new[]
        {
            DedicatedUsedBytes, 0L, 0L,
            Math.Max(0L, DedicatedTotalBytes - DedicatedUsedBytes)
        };

        public long[] SharedBar => new[]
        {
            SharedUsedBytes, 0L, 0L,
            Math.Max(0L, SharedTotalBytes - SharedUsedBytes)
        };

        /// <summary>横条里的百分比文字（2026-11-24）。</summary>
        public string DedicatedPercentText
            => DedicatedTotalBytes <= 0 ? "" : $"{(DedicatedUsedBytes * 100.0 / DedicatedTotalBytes):F0}%";

        public string SharedPercentText
            => SharedTotalBytes <= 0 ? "" : $"{(SharedUsedBytes * 100.0 / SharedTotalBytes):F0}%";

        public string DedicatedText
        {
            get => _dedicatedText;
            internal set { if (_dedicatedText != value) { _dedicatedText = value; Notify(nameof(DedicatedText)); } }
        }

        private string _sharedText = "--";
        /// <summary>"0.3 / 15.9 GB" — resident non-local bytes over SharedSystemMemory.</summary>
        public string SharedText
        {
            get => _sharedText;
            internal set { if (_sharedText != value) { _sharedText = value; Notify(nameof(SharedText)); } }
        }

        // 功耗（NVML，按卡）：_powerValid=false → 详情页显示 "--"
        private double _powerWatts;
        private bool _powerValid;
        public double PowerWatts
        {
            get => _powerValid ? _powerWatts : double.NaN;
            internal set => SetMeasure(ref _powerWatts, ref _powerValid, value, 0.05,
                                       nameof(PowerWatts), nameof(PowerText));
        }
        public string PowerText => _powerValid ? $"{_powerWatts:F1} W" : "--";

        // 风扇转速 / 显存活动百分比（NVML，按卡）：同样用有效位
        private double _fanPercent;
        private bool _fanValid;
        public double FanPercent
        {
            get => _fanValid ? _fanPercent : double.NaN;
            internal set => SetMeasure(ref _fanPercent, ref _fanValid, value, 0.5,
                                       nameof(FanPercent), nameof(FanText));
        }
        public string FanText => _fanValid ? $"{_fanPercent:F0}%" : "--";

        // NVML nvmlUtilization_t.memory：采样周期内显存被读取或写入的时间占比（官方定义，不是带宽百分比）。
        private double _memActivityPercent;
        private bool _memActivityValid;
        public double MemActivityPercent
        {
            get => _memActivityValid ? _memActivityPercent : double.NaN;
            internal set => SetMeasure(ref _memActivityPercent, ref _memActivityValid, value, 0.5,
                                       nameof(MemActivityPercent), nameof(MemActivityText));
        }
        public string MemActivityText => _memActivityValid ? $"{_memActivityPercent:F0}%" : "--";

        /// <summary>
        /// 三个「有效标志 + 变化阈值 + 两个通知」的属性写法完全相同，
        /// 抽成这个方法，各属性只剩一行。
        /// 语义保持不变：值无效（NaN）时一律记 0 并通知；有效时变化超过阈值才通知。
        /// </summary>
        private void SetMeasure(ref double field, ref bool validField, double value,
                                double threshold, string name, string textName)
        {
            bool valid = !double.IsNaN(value);
            if (validField == valid && (!valid || Math.Abs(field - value) < threshold)) return;
            field = valid ? value : 0;
            validField = valid;
            Notify(name);
            Notify(textName);
        }

        private void Notify(string propertyName)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    /// <summary>
    /// GPU temperature display text — the ONE formatter shared by the taskbar temperature
    /// row and the detail popup's per-adapter 温度 (<see cref="GpuInfo.TemperatureText"/>),
    /// so the 温度单位 setting reads the same everywhere: "65°C" / "149°F", "--" when there
    /// is no valid reading. The value stays Celsius in every sampler/snapshot field; this
    /// is the only place the 华氏度 conversion happens.
    /// </summary>
    internal static class GpuTempText
    {
        public static string Format(double celsius, bool fahrenheit)
        {
            if (double.IsNaN(celsius) || celsius <= 0) return "--";
            return fahrenheit ? $"{(int)(celsius * 9.0 / 5.0 + 32.0)}°F"
                              : $"{(int)celsius}°C";
        }
    }

    /// <summary>
    /// A GPU-only sample: whether any adapter exists, the headline utilization (per the
    /// 显示方式 setting — MAX across adapters by default, Task Manager's sidebar rule),
    /// its 60-tick history, the headline temperature (per the 温度来源 setting), and the
    /// per-adapter live metrics (the stable <see cref="GpuInfo"/> objects, updated in place).
    /// </summary>
    internal struct GpuSample
    {
        public bool Available;                  // false → overlay keeps the "--" placeholder
        public double HeadlinePercent;          // 0–100, per the 显示方式 setting (MetricDisplayMode)
        public double[] History;                // recent HeadlinePercent (oldest→newest), for the chart
        public bool TempValid;                  // false → the taskbar temperature row shows "--"
        public double TempCelsius;              // headline temperature in °C (conversion is display-side)
        public List<GpuInfo> Gpus;              // per-adapter live metrics
    }
}
