// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace task_monitor
{
    /// <summary>
    /// GPU 采样器（partial 核心）：按盘/按适配器维护状态机，每拍采集引擎运行时间、温度、
    /// 显存占用，并按 显示方式 / 温度来源 聚合出 headline。
    ///
    /// 文件划分（2026-12-15 按微软/厂家文档核对后拆分）：
    ///   · GpuInfo.cs             GpuInfo（INPC 模型）/ GpuTempText / GpuSample
    ///   · GpuSampler.cs          本文件：状态机、Sample、SampleAdapter、PDH 引擎映射
    ///   · GpuSampler.DxCore.cs   DXCore QueryState / 属性读取（UTF-8 名称、HardwareID）、cap 取整
    ///   · GpuSampler.Device.cs   DXCore 适配器枚举、NVML 设备匹配、移除/释放
    ///   · ProcessGpuSampler.cs   每进程 GPU%（PDH \GPU Engine(*)\Utilization Percentage）
    ///   · NvmlInterop*.cs        NVML 功耗 / 风扇 / 显存活动 / 温度（按卡）
    ///
    /// 数据来源（微软官方文档 + 任务管理器口径）：
    ///   engine%   = Δ(AdapterEngineRunningTimeMicroseconds) / Δwall(QPC) × 100
    ///   adapter%  = MAX(engine%)               （任务管理器的聚合规则，不是平均）
    ///   headline% = 按设置取 MAX / MEAN / 某块 GPU
    ///   temperature = AdapterTemperatureCelsius（需物理适配器索引；驱动不支持时退回该卡 NVML 温度）
    ///   dedicated/shared = AdapterMemoryUsageBytes 的 resident（Usage 状态不支持时退回 Budget.currentUsage）
    ///   power/fan/显存活动 = NVML（按卡匹配设备；DXCore/PDH 不提供）
    ///
    /// 枚举（每 30 拍，同磁盘重探节奏）：CreateAdapterList 依次用 Win11 的 GPU 硬件属性 +
    /// D3D12/D3D11 GRAPHICS + D3D12 CORE_COMPUTE 运行期属性（Win10 只认运行期属性），按
    /// InstanceLuid 去重，IsHardware=false 的软件适配器（Microsoft Basic Render Driver）排除；
    /// 每个适配器按 PhysicalAdapterCount 展开（LDA）。Win10 兼容：dxcore.dll 没有
    /// IDXCoreAdapter1（GetPropertyWithInput），引擎名/数量经 PDH 引擎映射回填或探测运行时间
    /// 状态；驱动不支持运行时间/显存状态时退回 PDH/Budget（见 NeedsPdhEngineData）。
    ///
    /// 温度来源：选中的 GPU N 若在场但驱动不报温度，必须显示 "--"，不能回退到
    /// 别块卡的温度（旧实现只在“有有效读数”时记 specificTempFound，导致回退到最高温）。
    /// </summary>
    internal sealed partial class GpuSampler
    {
        private const int MaxHistory = 60;
        private const int ReenumerateEveryTicks = 30;
        private const int MaxConsecutiveFailures = 3;
        private const int MaxEngineNameChars = 32;   // Taskmgr's own cap ("Engine" fallback when empty)
        private const int MaxEnginesPerAdapter = 64; // 防御异常 PDH 实例的引擎序号（越界的不属于 DXCore 引擎）

        private sealed class EngineEntry
        {
            public string Name;
            public bool NameIsFallback;         // "Engine N" placeholder — PDH's engtype backfills it
            public ulong PrevRunningTimeUs;
            public double PrevClockUs;
            public bool HasBaseline;
            public double Util;                 // this tick, 0–100
        }

        private sealed class AdapterEntry
        {
            public IDXCoreAdapter Adapter;      // RCW, released on removal
            public GpuInfo Info;
            public long Luid;                   // InstanceLuid — keys into the PDH engine map
            public int PhysicalIndex;
            public int SortOrder;               // stable tab ordering (GPU 0, GPU 1, …)
            public List<EngineEntry> Engines = new List<EngineEntry>();
            public bool EngineTimeSupported;
            public bool MemoryUsageSupported;
            public bool MemoryBudgetSupported;
            public bool TemperatureSupported;
            public bool IsIntegrated;
            public bool IsNvidia;               // 按 HardwareIDParts vendorID=0x10DE 或名称兜底
            public int NvmlIndex = -1;          // NVML 设备索引（nvmlDeviceGetHandleByIndex_v2 的 i）；-1 = 无
            public long DedicatedCapBytes;      // DedicatedAdapterMemory + DedicatedSystemMemory + Taskmgr headroom
            public int Failures;
        }

        private readonly Dictionary<(long luid, int phys), AdapterEntry> _adapters =
            new Dictionary<(long luid, int phys), AdapterEntry>();
        private readonly Queue<double> _history = new Queue<double>(MaxHistory);
        private int _ticksSinceEnumerate = ReenumerateEveryTicks; // enumerate on the first Sample()
        private bool _dxcoreUnavailable;            // dxcore.dll missing / factory failed — stop trying

        // The 显示方式 last used to build the headline (taskbar STA thread only). A change
        // clears the history so the chart never mixes values computed under two semantics.
        private MetricDisplayMode _lastMode = MetricDisplayMode.Max;   // the GPU default
        private int _lastSpecificIndex = -1;

        // Reusable marshaling buffers (single-threaded sampler). In/out for the scalar
        // queries, plus a name buffer the engine-name property writes into by pointer.
        private IntPtr _inBuf = Marshal.AllocHGlobal(64);
        private IntPtr _outBuf = Marshal.AllocHGlobal(64);
        private IntPtr _nameBuf = Marshal.AllocHGlobal((MaxEngineNameChars + 2) * 2);

        // 设置 → 采样项目 → GPU → 温度单位 — written by the WPF UI thread (via
        // SystemSampler.SetGpuTempConfig), read on the taskbar thread each tick to format
        // GpuInfo.TemperatureText. Same single-writer volatile contract as SystemSampler's.
        private volatile bool _tempFahrenheit;

        /// <summary>Thread-safe: set the GPU temperature display unit (false = 摄氏度, the
        /// default). Applied to <see cref="GpuInfo.TemperatureText"/> on the next tick;
        /// numeric fields stay Celsius.</summary>
        public void SetTempUnit(bool fahrenheit) => _tempFahrenheit = fahrenheit;

        public void Shutdown()
        {
            try
            {
                foreach (var entry in _adapters.Values)
                {
                    if (entry.Adapter != null) Marshal.ReleaseComObject(entry.Adapter);
                }
                _adapters.Clear();
                if (_factory != null)
                {
                    Marshal.ReleaseComObject(_factory);
                    _factory = null;
                }
            }
            finally
            {
                if (_inBuf != IntPtr.Zero) { Marshal.FreeHGlobal(_inBuf); _inBuf = IntPtr.Zero; }
                if (_outBuf != IntPtr.Zero) { Marshal.FreeHGlobal(_outBuf); _outBuf = IntPtr.Zero; }
                if (_nameBuf != IntPtr.Zero) { Marshal.FreeHGlobal(_nameBuf); _nameBuf = IntPtr.Zero; }
                NvmlInterop.Shutdown();   // 与 nvmlInit_v2 成对（官方引用计数语义）
            }
        }

        private IDXCoreAdapterFactory _factory;
        private long _qpcFreq;

        /// <summary>Set at enumeration: any adapter needs the per-tick PDH engine map
        /// (ProcessGpuSampler.EngineMap) — because its driver predates DXCore's
        /// engine-running-time state (utilization fallback), or Win10's dxcore lacks
        /// GetPropertyWithInput so its engines carry fallback names (name backfill).
        /// Read by SystemSampler on the same thread before it samples the process GPU
        /// counters.</summary>
        public bool NeedsPdhEngineData { get; private set; }

        /// <param name="mode">Headline source (设置 → 采样项目 → GPU → 显示方式): the MAX
        /// (the GPU default) or mean of per-adapter utilization, or one specific
        /// adapter's.</param>
        /// <param name="specificIndex">The "GPU N" number (<see cref="GpuInfo.Index"/>) for
        /// <see cref="MetricDisplayMode.Specific"/>; ignored otherwise. A specific adapter
        /// that isn't currently present falls back to the remaining adapters' max (the GPU
        /// default — the pick survives, its own values resume when it returns).</param>
        /// <param name="tempIndex">The 温度来源 pick for the headline TEMPERATURE: -1 =
        /// 最高温度 (the default — the hottest adapter, mirroring the utilization's 最高利用
        /// default); ≥0 = that "GPU N"'s temperature, with the same absent→max fallback as
        /// the utilization's Specific mode. A present-but-unsupported adapter stays
        /// invalid ("--"), never another adapter's number.</param>
        /// <param name="pdhEngines">ProcessGpuSampler's per-(adapter, engine) totals —
        /// the utilization/name fallback for adapters without the DXCore running-time
        /// state. null when <see cref="NeedsPdhEngineData"/> is false.</param>
        public GpuSample Sample(MetricDisplayMode mode, int specificIndex, int tempIndex,
            IReadOnlyDictionary<(long luid, int phys, int eng), GpuEngineSlice> pdhEngines)
        {
            if (mode != _lastMode || specificIndex != _lastSpecificIndex)
            {
                _history.Clear();
                _lastMode = mode;
                _lastSpecificIndex = specificIndex;
            }

            if (!_dxcoreUnavailable)
            {
                if (++_ticksSinceEnumerate >= ReenumerateEveryTicks)
                {
                    Reenumerate();
                    _ticksSinceEnumerate = 0;
                }

                // Every adapter is sampled every tick regardless of the mode — the detail
                // view's per-adapter tabs need all of them live; the mode only picks the
                // headline.
                foreach (var entry in _adapters.Values)
                    SampleAdapter(entry, pdhEngines);

                // Failed adapters are removed AFTER the loop (removing mid-iteration would
                // invalidate the dictionary enumerator).
                var dead = new List<(long, int)>();
                foreach (var kv in _adapters)
                    if (kv.Value.Failures >= MaxConsecutiveFailures) dead.Add(kv.Key);
                foreach (var key in dead) RemoveAdapter(key);
            }

            double utilSum = 0;
            double utilMax = 0;
            double specificUtil = 0;
            bool specificFound = false;
            double tempMax = double.NaN;      // hottest valid reading across adapters
            double specificTemp = double.NaN;
            bool specificTempPresent = false; // 选中的 GPU N 在场（不管它有没有温度传感器）
            foreach (var entry in _adapters.Values)
            {
                utilSum += entry.Info.UtilPercent;
                if (entry.Info.UtilPercent > utilMax) utilMax = entry.Info.UtilPercent;
                if (entry.Info.Index == specificIndex)
                {
                    specificUtil = entry.Info.UtilPercent;
                    specificFound = true;
                }
                if (entry.Info.Index == tempIndex)
                {
                    specificTempPresent = true;
                    specificTemp = entry.Info.TemperatureCelsius;
                }
                float t = entry.Info.TemperatureCelsius;
                if (!float.IsNaN(t) && (double.IsNaN(tempMax) || t > tempMax)) tempMax = t;
            }

            double headline;
            switch (mode)
            {
                case MetricDisplayMode.Average:
                    headline = _adapters.Count > 0 ? utilSum / _adapters.Count : 0;
                    break;
                case MetricDisplayMode.Specific:
                    headline = specificFound ? specificUtil : utilMax;   // gone → the max default
                    break;
                default: // Max — the GPU default
                    headline = utilMax;
                    break;
            }

            // Headline temperature (设置 → 采样项目 → GPU → 温度来源): the hottest adapter,
            // or the picked "GPU N"'s. An ABSENT pick falls back to the max (the pick
            // survives, same rule as the utilization's Specific mode); a present-but-
            // unsupported one (NaN) stays invalid → "--".
            bool tempValid;
            double tempCelsius;
            if (tempIndex >= 0)
            {
                if (specificTempPresent)
                {
                    tempValid = !double.IsNaN(specificTemp);
                    tempCelsius = specificTemp;
                }
                else
                {
                    tempValid = !double.IsNaN(tempMax);
                    tempCelsius = tempMax;
                }
            }
            else
            {
                tempValid = !double.IsNaN(tempMax);
                tempCelsius = tempMax;
            }

            _history.Enqueue(headline);
            while (_history.Count > MaxHistory) _history.Dequeue();

            // Publish a FRESH list each tick (the snapshot contract is never-mutated
            // objects; the GpuInfo items inside are the long-lived INPC ones).
            var gpus = new List<GpuInfo>(_adapters.Count);
            var sorted = new List<AdapterEntry>(_adapters.Values);
            sorted.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));
            foreach (var entry in sorted) gpus.Add(entry.Info);

            return new GpuSample
            {
                Available = _adapters.Count > 0,
                HeadlinePercent = headline,
                History = _history.ToArray(),
                TempValid = tempValid,
                TempCelsius = tempValid ? tempCelsius : 0,
                Gpus = gpus,
            };
        }

        // ---------- per-tick: engine running-time deltas + temperature + memory + NVML ----------
        private void SampleAdapter(AdapterEntry entry,
            IReadOnlyDictionary<(long luid, int phys, int eng), GpuEngineSlice> pdhEngines)
        {
            var adapter = entry.Adapter;
            try
            {
                double nowUs = NowMicroseconds();

                // Engines → utilization (MAX rule).
                double maxUtil = 0;
                string topEngine = null;
                if (entry.EngineTimeSupported)
                {
                    // The PDH map also backfills the fallback "Engine N" names that
                    // Win10's dxcore (no GetPropertyWithInput) left behind. 只回填已有引擎，
                    // 不按 PDH 的引擎序号扩容（多出来的序号不是 DXCore 引擎）。
                    if (pdhEngines != null) ApplyPdhEngineData(entry, pdhEngines, false);
                    int okEngines = 0;
                    for (int e = 0; e < entry.Engines.Count; e++)
                    {
                        var engine = entry.Engines[e];
                        if (!QueryEngineRunningTime(adapter, entry.PhysicalIndex, e, out ulong runningTimeUs))
                        {
                            // 单引擎失败只清这个引擎，不把整卡指标清零/踢掉。
                            engine.Util = 0;
                            engine.HasBaseline = false;
                            continue;
                        }
                        okEngines++;

                        engine.Util = 0;
                        if (engine.HasBaseline && runningTimeUs >= engine.PrevRunningTimeUs)
                        {
                            double dt = nowUs - engine.PrevClockUs;
                            if (dt > 0)
                            {
                                double util = (runningTimeUs - engine.PrevRunningTimeUs) / dt * 100.0;
                                engine.Util = util < 0 ? 0 : util > 100 ? 100 : util;
                            }
                        }
                        // A running-time decrease (driver reset) just re-baselines below.
                        engine.PrevRunningTimeUs = runningTimeUs;
                        engine.PrevClockUs = nowUs;
                        engine.HasBaseline = true;

                        if (engine.Util > maxUtil) { maxUtil = engine.Util; topEngine = engine.Name; }
                    }
                    if (entry.Engines.Count > 0 && okEngines == 0)
                        throw new InvalidOperationException("所有引擎的运行时间查询均失败");
                }
                else
                {
                    // The driver predates DXCore's engine-running-time state (Win10's
                    // dxcore + e.g. VMware SVGA 3D report it unsupported): utilization
                    // falls back to the per-process PDH \GPU Engine percentages summed
                    // per engine — the same counter set that feeds the process list.
                    foreach (var engine in entry.Engines) engine.Util = 0;
                    if (pdhEngines != null) ApplyPdhEngineData(entry, pdhEngines, true);
                    foreach (var engine in entry.Engines)
                        if (engine.Util > maxUtil) { maxUtil = engine.Util; topEngine = engine.Name; }
                }
                entry.Info.UtilPercent = maxUtil;
                entry.Info.TopEngineText = topEngine == null ? "--" : topEngine;

                // Temperature (driver-gated; 0/unsupported reads as "--", like Taskmgr hiding it).
                // The query takes a 4-byte physicalAdapterIndex input, like the engine query.
                // The numeric twin feeds the taskbar headline; the text follows the 温度单位
                // setting (GpuTempText is the one formatter for it).
                if (entry.TemperatureSupported &&
                    QueryTemperature(adapter, entry.PhysicalIndex, out float celsius) && celsius > 0)
                {
                    entry.Info.TemperatureCelsius = celsius;
                    entry.Info.TemperatureText = GpuTempText.Format(celsius, _tempFahrenheit);
                }
                else
                {
                    // DXCore 温度在老卡（Maxwell/Kepler）常不支持，退回**本卡** NVML 温度（按卡匹配 NVML 设备）。
                    if (entry.IsNvidia && entry.NvmlIndex >= 0 &&
                        NvmlInterop.TryReadTemperature(entry.NvmlIndex, out double nvTemp))
                    {
                        entry.Info.TemperatureCelsius = (float)nvTemp;
                        entry.Info.TemperatureText = GpuTempText.Format((float)nvTemp, _tempFahrenheit);
                    }
                    else
                    {
                        entry.Info.TemperatureCelsius = float.NaN;
                        entry.Info.TemperatureText = "--";
                    }
                }

                // Memory: resident bytes per segment group + Taskmgr's display totals.
                long dedicatedUsed = 0, sharedUsed = 0;
                bool dedOk = false, sharedOk = false;
                if (entry.MemoryUsageSupported)
                {
                    dedOk = QueryMemoryUsage(adapter, entry.PhysicalIndex, DXCoreSegmentGroup.Local, out dedicatedUsed);
                    sharedOk = QueryMemoryUsage(adapter, entry.PhysicalIndex, DXCoreSegmentGroup.NonLocal, out sharedUsed);
                }
                if ((!dedOk || !sharedOk) && entry.MemoryBudgetSupported)
                {
                    // Drivers predating the memory-usage state (same Win10 set as above):
                    // the budget state's currentUsage is the closest committed figure.
                    if (!dedOk) QueryMemoryBudget(adapter, entry.PhysicalIndex, DXCoreSegmentGroup.Local, out dedicatedUsed);
                    if (!sharedOk) QueryMemoryBudget(adapter, entry.PhysicalIndex, DXCoreSegmentGroup.NonLocal, out sharedUsed);
                }
                long dedicatedTotal = entry.IsIntegrated && dedicatedUsed == 0 ? 0 : entry.DedicatedCapBytes;
                entry.Info.DedicatedText = $"{ToGb(dedicatedUsed)} / {ToGb(dedicatedTotal)} GB";
                entry.Info.SharedText = $"{ToGb(sharedUsed)} / {ToGb(entry.Info.SharedTotalBytes)} GB";
                entry.Info.SetMemoryBytes(dedicatedUsed, dedicatedTotal, sharedUsed);

                // NVML（按卡）：功耗 / 风扇 / 显存活动（DXCore/PDH 不提供）。
                if (entry.IsNvidia && entry.NvmlIndex >= 0)
                {
                    entry.Info.PowerWatts = NvmlInterop.TryReadPower(entry.NvmlIndex, out double watts)
                        ? watts : double.NaN;
                    entry.Info.FanPercent = NvmlInterop.TryReadFanPercent(entry.NvmlIndex, out double fan)
                        ? fan : double.NaN;
                    entry.Info.MemActivityPercent = NvmlInterop.TryReadMemoryActivity(entry.NvmlIndex, out double memAct)
                        ? memAct : double.NaN;
                }
                else
                {
                    // 非 N 卡 / 未匹配到 NVML 设备：不显示别卡的数据
                    entry.Info.PowerWatts = double.NaN;
                    entry.Info.FanPercent = double.NaN;
                    entry.Info.MemActivityPercent = double.NaN;
                }

                entry.Failures = 0;
            }
            catch (Exception ex)
            {
                // COMException (adapter vanished mid-tick), InvalidComObjectException (RCW
                // released), etc. Zero the metrics; Sample() drops the adapter after a few
                // strikes and the periodic re-enumeration picks it back up if it returns.
                entry.Failures++;
                // 只在消息里带 HRESULT，不贴堆栈：这是驱动重置/热插拔的正常瞬态，
                // 堆栈对用户没有意义（实测驱动更新时只出现一次，但占 4 行）。
                string hrCode = ex is COMException ce
                    ? $"0x{(uint)ce.HResult:X8}" : ex.GetType().Name;
                Logger.WarnOnce($"gpu-query-{entry.Info.TabTitle}",
                    $"GPU 适配器（{entry.Info.TabTitle}）DXCore 查询失败（{hrCode}，热插拔/驱动重置？）——指标归零");
                entry.Info.UtilPercent = 0;
                entry.Info.TopEngineText = "--";
                entry.Info.TemperatureCelsius = float.NaN;   // never a stale reading on the row
                entry.Info.TemperatureText = "--";
                entry.Info.PowerWatts = double.NaN;
                entry.Info.FanPercent = double.NaN;
                entry.Info.MemActivityPercent = double.NaN;
            }
        }

        // Applies the PDH per-(adapter, engine) map (ProcessGpuSampler.EngineMap) to one
        // adapter: backfills the fallback "Engine N" names (Win10's dxcore has no
        // GetPropertyWithInput, so enumeration couldn't fetch real names), and — for
        // drivers without the engine-running-time state — sets the utilization itself
        // (fillUtils). PDH eng ordinals and DXCore engine indices are both D3DKMT node
        // ordinals, so they match 1:1 — but a mismatched/abnormal ordinal must never throw
        // or expand an adapter's engine list without bound.
        private static void ApplyPdhEngineData(AdapterEntry entry,
            IReadOnlyDictionary<(long luid, int phys, int eng), GpuEngineSlice> pdhEngines, bool fillUtils)
        {
            foreach (var kv in pdhEngines)
            {
                if (kv.Key.luid != entry.Luid || kv.Key.phys != entry.PhysicalIndex) continue;
                int eng = kv.Key.eng;
                if (eng < 0 || eng >= MaxEnginesPerAdapter) continue;
                // 名称回填（DXCore 运行时间可用）只作用于 DXCore 已经确认存在的引擎；
                // 不在 PDH 里“创造”不存在的引擎，否则下一拍 QueryEngineRunningTime 必失败。
                if (!fillUtils && eng >= entry.Engines.Count) continue;
                while (entry.Engines.Count <= eng)
                    entry.Engines.Add(new EngineEntry { Name = $"Engine {entry.Engines.Count}", NameIsFallback = true });
                var engine = entry.Engines[eng];
                if (engine.NameIsFallback && !string.IsNullOrEmpty(kv.Value.Name))
                {
                    engine.Name = kv.Value.Name;
                    engine.NameIsFallback = false;
                }
                if (fillUtils) engine.Util = kv.Value.Util;
            }
        }
    }
}
