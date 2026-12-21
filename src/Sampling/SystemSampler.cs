// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace task_monitor
{
    /// <summary>
    /// The full system snapshot the taskbar overlay and detail popup render: CPU,
    /// RAM, and the auto-selected network adapter's live rate. Assembled by
    /// <see cref="SystemSampler"/> from its single-purpose samplers.
    /// </summary>
    internal sealed class SystemSnapshot
    {
        // Sampling cadence this snapshot was produced at (the taskbar overlay's current
        // tick, settings 采样间隔) — the detail views' "N 秒前" chart tooltips multiply
        // tick offsets by it. Stamped by TaskbarWindow right after Sample().
        public int SampleIntervalMs = 1000;

        public double CpuPercent;            // 0–100 overall
        public double[] PerCoreUsage = Array.Empty<double>(); // 0–100 per logical core
        public double[] CpuHistory = Array.Empty<double>();   // recent overall CPU% for the graph
        public string CpuName = "Unknown CPU";
        public uint CpuMhz;                  // base frequency from registry
        public uint CpuCurrentMhz;           // live clock (averaged), for the CPU footer
        // CPU 静态规格与中断/DPC（2026-11-24 加）：规格来自 WMI（只读一次），中断/DPC 来自 PDH
        public string CpuSpecText = "";
        public string CpuCacheText = "";
        public bool CpuInterruptValid;
        public double CpuInterruptPct;
        public double CpuDpcPct;
        public uint NumLogicalProcessors;

        // System summary (CPU detail footer)
        public int ProcessCount;
        public int ThreadCount;
        public int HandleCount;
        public long UptimeMs;                // ms since boot

        // Per-process lists (one NtQuerySystemInformation walk) — top entries by CPU%
        // (CPU detail card), by private working set (RAM detail card), and by I/O
        // read+write rate (Disk detail card).
        public List<ProcessInfo> TopProcesses = new List<ProcessInfo>();
        public List<ProcessInfo> TopMemoryProcesses = new List<ProcessInfo>();
        public List<ProcessInfo> TopDiskProcesses = new List<ProcessInfo>();
        // Per-process network throughput (SRUM real-time API) — top entries by total up+down
        // bytes/s (Network detail card). Separate up/down per row.
        public List<ProcessInfo> TopNetProcesses = new List<ProcessInfo>();
        // Per-process GPU utilization (PDH \GPU Engine(*)\Utilization Percentage — Task
        // Manager's GPU-column source) — top entries by GPU% (GPU detail card), each with
        // its dominant engine name.
        public List<ProcessInfo> TopGpuProcesses = new List<ProcessInfo>();

        public double RamPercent;            // 0–100
        public double TotalRamGb;
        public double UsedRamGb;
        public double[] RamHistory = Array.Empty<double>();   // recent overall RAM% for the graph
        public MemoryDetail MemoryDetail;   // Task Manager memory breakdown (in-use/compressed/committed/cached/pools)
        // 内存静态规格 + 页面文件（2026-11-24 加）
        public string RamSpecText = "";
        public double RamHardwareReservedGb;
        public double RamPagefileUsedGb;
        public double RamPagefileTotalGb;

        // Network (the selected adapter's real per-second up/down rate — 自动 by default,
        // the max-traffic Up adapter; or the pinned 适配器 pick, falling back to 自动
        // while it's gone)
        public long NetUpBytesPerSec;        // upload (bytes/s)
        // 网络健康（2026-11-24 加）：丢包/错误累计、TCP 连接数、网关/DNS
        public bool NetStatsValid;
        public long NetDiscards;
        public long NetErrors;
        public int NetTcpConnections = -1;
        public string NetGateway = "";
        public string NetDns = "";
        public long NetDownBytesPerSec;      // download (bytes/s)
        public string NetAdapterName = "";   // Description of the selected adapter (for the popup)
        public long[] NetUpHistory = Array.Empty<long>();    // 60-tick rolling upload rate (oldest→newest), for the popup's bidirectional chart
        public long[] NetDownHistory = Array.Empty<long>();  // 60-tick rolling download rate
        // Connection-info band for the Network panel (NetInfoSampler, refreshed ~1 Hz on its
        // own background thread — never mutated after publication)
        public NetInfo NetInfo;

        // Disk (per-physical-disk, Task Manager style — IOCTL_DISK_PERFORMANCE deltas).
        // The headline percent is per the 显示方式 setting (设置 → 采样 → 磁盘): the MEAN
        // or MAX of per-disk utilization, or one specific disk's. The per-disk DiskInfo
        // objects are long-lived (updated in place each tick, INotifyPropertyChanged) so
        // the detail view's tabs bind once and keep their selection.
        public double DiskPercent;             // 0–100, headline utilization (MetricDisplayMode)
        public double[] DiskHistory = Array.Empty<double>(); // 60-tick rolling headline (oldest→newest)
        // 每盘历史（与 Disks 同序，2026-11-23）：详情页可切到单盘曲线
        public int[] DiskHistoryIndices = Array.Empty<int>();
        public double[][] DiskHistories = Array.Empty<double[]>();
        public List<DiskInfo> Disks = new List<DiskInfo>();
        // 被隐藏的外接（USB）设备数量（2026-11-24）

        // GPU (per-adapter, Task Manager style — DXCore QueryState deltas; on Win10 the
        // utilization/names may fall back to the per-process PDH engine map, see
        // GpuSampler). The headline
        // percent is per the 显示方式 setting: the MAX across adapters by default (Task
        // Manager's sidebar rule), the MEAN, or one specific "GPU N". The headline
        // temperature is per the 温度来源 setting (the hottest adapter, or one specific
        // "GPU N") and always Celsius — the 温度单位 setting converts at display time.
        // GpuAvailable is
        // false when no GPU adapter is present (or dxcore.dll is missing) — the overlay then
        // keeps the "--" placeholder. The per-adapter GpuInfo objects are long-lived
        // (INotifyPropertyChanged), same contract as DiskInfo.
        public bool GpuAvailable;
        public double GpuPercent;              // 0–100, headline utilization (MetricDisplayMode)
        public double[] GpuHistory = Array.Empty<double>(); // 60-tick rolling headline (oldest→newest)
        public bool GpuTempValid;              // false → the taskbar temperature row shows "--"
        public double GpuTempCelsius;          // headline temperature in °C (per 温度来源); unit conversion is display-side
        public List<GpuInfo> Gpus = new List<GpuInfo>();
    }

    /// <summary>
    /// Facade that owns the single-purpose samplers (<see cref="CpuSampler"/>,
    /// <see cref="RamSampler"/>, <see cref="NetSampler"/>, the live-clock/uptime
    /// <see cref="SystemSummarySampler"/>, the per-process <see cref="ProcessCpuSampler"/>,
    /// the per-process-network <see cref="ProcessNetSampler"/>, the Task Manager-memory
    /// <see cref="MemoryDetailSampler"/>, the connection-info
    /// <see cref="NetInfoSampler"/>, the per-disk <see cref="DiskSampler"/>, and the
    /// per-GPU <see cref="GpuSampler"/>), plus the svchost-naming <see cref="ServiceHostMap"/>,
    /// the Clash/Mihomo controller poller <see cref="ClashSampler"/>,
    /// and assembles one <see cref="SystemSnapshot"/> per call. Lives on SamplingController's STA thread
    /// (single-threaded, except the SRUM callback thread inside ProcessNetSampler and the
    /// ~1 Hz poll thread inside NetInfoSampler); each sub-sampler keeps its own
    /// deltas/baseline internally.
    /// </summary>
    internal sealed class SystemSampler
    {
        private readonly CpuSampler _cpu = new CpuSampler();
        private readonly RamSampler _ram = new RamSampler();
        private readonly NetSampler _net = new NetSampler();
        private readonly SystemSummarySampler _summary = new SystemSummarySampler();
        // Per-process CPU + memory + process/thread/handle totals from the same enumeration
        // (replaces what used to be a separate Process.GetProcesses() in the summary sampler).
        private readonly ProcessCpuSampler _procCpu = new ProcessCpuSampler();
        // Per-process network up/down rate (SRUM real-time API via srumapi.dll).
        private readonly ProcessNetSampler _procNet = new ProcessNetSampler();
        // Clash/Mihomo proxied per-process traffic (external-controller /connections
        // polling on its own background thread — the REST equivalent of sparkle's
        // WebSocket feed). Idles unless 设置 → 网络 gives it an endpoint.
        private readonly ClashSampler _clash = new ClashSampler();
        // Task Manager memory breakdown (committed/limit, cached, pools, in-use, compressed).
        private readonly MemoryDetailSampler _memDetail = new MemoryDetailSampler();
        // Network connection-info band (type/rate, Wi-Fi details, IPs, latencies) — the slow
        // work (WLAN RPC, ICMP pings, the public-IP HTTP lookup) runs on its own thread.
        private readonly NetInfoSampler _netInfo = new NetInfoSampler();
        // Per-physical-disk utilization / read / write / response time (IOCTL_DISK_PERFORMANCE
        // deltas, Task Manager style) + per-disk SSD/HDD classification.
        private readonly DiskSampler _disk = new DiskSampler();
        // Per-GPU utilization / temperature / VRAM (DXCore QueryState deltas, Task Manager
        // style) — utilization is the MAX across each adapter's engines.
        private readonly GpuSampler _gpu = new GpuSampler();
        // Per-process GPU utilization (PDH \GPU Engine(*)\Utilization Percentage, Task
        // Manager's Processes-page GPU column) — DXCore has no per-process engine data,
        // which is why this is a PDH sampler, separate from the adapter-level DXCore one.
        // Its per-(adapter, engine) totals (EngineMap) double as the adapter-level
        // utilization/name fallback on Win10 (see GpuSampler.NeedsPdhEngineData).
        private readonly ProcessGpuSampler _procGpu = new ProcessGpuSampler();
        // svchost → 服务 naming for the five per-process lists (one SCM service enumeration
        // per tick; applied to each FINAL list at the end of Sample(), after the samplers'
        // merge — renaming earlier would break ProcessListMerger's svchost exemption).
        private readonly ServiceHostMap _serviceHosts = new ServiceHostMap();

        // ---- per-metric sampling switches (设置 → 采样) ----
        // One bit per metric, in overlay hit-slot order (CPU/内存/磁盘/GPU/网络 — the same
        // order TaskbarWindow uses, so its mask maps 1:1). A cleared bit skips that metric's
        // samplers entirely: the snapshot keeps its field-initializer defaults and the
        // overlay HIDES the slot (TaskbarWindow.ComputeLayout reflows the remaining slots).
        public const int MaskCpu = 1 << 0;
        public const int MaskRam = 1 << 1;
        public const int MaskDisk = 1 << 2;
        public const int MaskGpu = 1 << 3;
        public const int MaskNet = 1 << 4;
        public const int MaskAll = MaskCpu | MaskRam | MaskDisk | MaskGpu | MaskNet;

        // Written by the WPF UI thread (settings toggles, via TaskbarWindow.SetMetricSamplingMask),
        // read on the taskbar thread each tick — same single-writer volatile contract as
        // TaskbarWindow's placement fields.
        private volatile int _enabledMask = MaskAll;
        // Previous tick's mask (taskbar STA thread only) — a bit that just went 0→1 primes
        // the metric's delta baselines (see Sample).
        private int _lastMask = MaskAll;

        /// <summary>Thread-safe: replace the per-metric sampling mask (<see cref="MaskCpu"/>
        /// …). Applied on the next tick and re-applied whenever SamplingController
        /// has to reconstruct the sampler after a failure.</summary>
        public void SetEnabledMask(int mask) => _enabledMask = mask;

        // 设置 → 采样项目 → 合并相同程序 — same volatile single-writer contract as
        // _enabledMask (written via TaskbarWindow.SetMergeSamePathProcesses). Read each
        // tick and handed to the per-process samplers, which merge same-exe-path rows
        // into one (ProcessListMerger) before their top-N cut.
        private volatile bool _mergeByPath;

        /// <summary>Thread-safe: toggle same-path process merging for the five per-process
        /// detail lists. Applied on the next tick; SamplingController re-applies it to every
        /// fresh sampler, same as <see cref="SetEnabledMask"/>.</summary>
        public void SetMergeByPath(bool on) => _mergeByPath = on;

        // 设置 → 采样项目 → 磁盘 → 显示方式 — same volatile single-writer contract as
        // _mergeByPath (written via TaskbarWindow.SetDiskDisplay). Read each tick and
        // handed to DiskSampler, which derives the headline (mean / max / the specific
        // disk's utilization) from the per-disk values it queries regardless.
        private volatile int _diskDisplayMode;    // (int)MetricDisplayMode — 0=Average, the default
        private volatile int _diskDisplayIndex;   // PhysicalDrive N for MetricDisplayMode.Specific

        /// <summary>Thread-safe: set the disk headline display mode (0=Average 1=Max
        /// 2=Specific) and the specific disk's PhysicalDrive index. Applied on the next
        /// tick; SamplingController re-applies it to every fresh sampler, like the mask.</summary>
        public void SetDiskDisplay(int mode, int index)
        {
            _diskDisplayMode = mode;
            _diskDisplayIndex = index;
        }

        // 设置 → 采样项目 → GPU → 显示方式 — same volatile single-writer contract as the
        // disk one above. The GPU default is Max (Task Manager's sidebar rule), unlike
        // the disk's Average.
        private volatile int _gpuDisplayMode = (int)MetricDisplayMode.Max;
        private volatile int _gpuDisplayIndex;    // the "GPU N" number for MetricDisplayMode.Specific

        /// <summary>Thread-safe: set the GPU headline display mode (0=Average 1=Max
        /// 2=Specific) and the specific adapter's "GPU N" number. Applied on the next
        /// tick; SamplingController re-applies it to every fresh sampler, like the mask.</summary>
        public void SetGpuDisplay(int mode, int index)
        {
            _gpuDisplayMode = mode;
            _gpuDisplayIndex = index;
        }

        // 设置 → 采样项目 → GPU → 任务栏显示（温度部分） — the 温度来源 pick and the 温度单位
        // for the taskbar temperature row (GpuSampler also formats the detail popup's
        // per-adapter texts with the unit). Same volatile single-writer contract as the
        // 显示方式 pair above; the CONTENT (使用率/温度/两者) is layout, so it lives on
        // TaskbarWindow, not here.
        private volatile int _gpuTempIndex = -1;        // -1 = 最高温度 (the default)
        private volatile bool _gpuTempFahrenheit;

        /// <summary>Thread-safe: set the GPU temperature headline source (-1 = the hottest
        /// adapter, ≥0 = that "GPU N") and its display unit (false = 摄氏度, the default).
        /// Applied on the next tick; SamplingController re-applies it to every fresh sampler,
        /// like the mask.</summary>
        public void SetGpuTempConfig(int index, bool fahrenheit)
        {
            _gpuTempIndex = index;
            _gpuTempFahrenheit = fahrenheit;
            _gpu.SetTempUnit(fahrenheit);
        }

        // 设置 → 采样项目 → 网络 → 适配器 — same volatile single-writer contract as the
        // disk one above. null = 自动 (NetSampler's max-traffic pick).
        private volatile string _netAdapterId;

        /// <summary>Thread-safe: pin the sampled network adapter by NetworkInterface.Id
        /// (GUID), or null for 自动. Applied on the next tick (a pinned adapter that's
        /// gone falls back to 自动 inside NetSampler); SamplingController re-applies it to
        /// every fresh sampler, like the mask.</summary>
        public void SetNetAdapter(string id) => _netAdapterId = id;

        // 设置 → 采样项目 → 网络 → Clash/Mihomo — same volatile single-writer contract
        // as _netAdapterId (written via TaskbarWindow.SetClashApi). Enabled is on by
        // default; a null/empty address = the conventional default
        // (ClashSampler.DefaultAddress, substituted at the per-tick hand-off — a stock
        // core works with zero setup).
        /// <summary>界面当前的采样间隔（由 SamplingController 写入，Sample 里同步给 ClashSampler）。</summary>
        public volatile int SampleIntervalMs = 1000;

        private volatile bool _clashEnabled = true;
        private volatile string _clashApiAddress;
        private volatile string _clashApiSecret;

        /// <summary>Thread-safe: switch the Clash/Mihomo integration and set the
        /// external-controller endpoint (host:port — null/empty = the
        /// <see cref="ClashSampler.DefaultAddress"/> default) and API secret
        /// (null/empty = none). Applied on the next tick; SamplingController re-applies it to
        /// every fresh sampler, like the mask.</summary>
        public void SetClashApi(bool enabled, string address, string secret)
        {
            _clashEnabled = enabled;
            _clashApiAddress = address;
            _clashApiSecret = secret;
        }

        // 设置 → 采样项目 → 网络 → 公网 IP — same volatile single-writer contract as
        // _netAdapterId (written via TaskbarWindow.SetPublicIpLookup). On by default.
        private volatile bool _publicIpLookupEnabled = true;

        /// <summary>Thread-safe: switch the public-internet probes (the Network panel's
        /// 公网 IPv4/IPv6 — NetInfoSampler's what-is-my-ip HTTP queries — AND the 公网延迟
        /// ICMP ping). Applied on the next tick; SamplingController re-applies it
        /// to every fresh sampler, like the mask.</summary>
        public void SetPublicIpLookup(bool enabled) => _publicIpLookupEnabled = enabled;

        /// <summary>
        /// Unregister SRUM and stop the NetInfo/Clash pollers, then release GPU buffers/COM.
        /// False means SRUM unregistration failed or a poller did not stop; the controller
        /// must not reconstruct another sampler/poller set over those live resources.
        /// </summary>
        public bool Shutdown()
        {
            bool released = _procNet.Shutdown();
            bool netStopped = _netInfo.Shutdown();
            bool clashStopped = _clash.Shutdown();
            _gpu.Shutdown();
            // PDH 查询（中断/DPC、按进程 GPU）原来只开不关，退出时统一释放。
            _procGpu.Release();
            CpuInterrupt.Release();
            // NetSampler 静态事件退订 + SystemSummarySampler 构造的 PDH 查询释放。
            _net.Shutdown();
            _summary.Release();
            return released && netStopped && clashStopped;
        }

        // ---------- slow-step diagnostics (the reported 「卡死几秒后自己恢复」) ----------
        // The whole tick runs on the taskbar thread, and while one of these calls blocks the
        // widget cannot repaint: it just holds its last frame and ignores clicks until the
        // call returns. Nothing in the log said WHICH call, so every step is timed here and
        // only a step over the threshold logs — the per-tick path stays silent (gotcha §5),
        // while the next occurrence names the blocking call and its duration.
        // 超过这个时间就记一条（默认值；实际按下方分步阈值表取，2026-11-23）。
        // 分两档 —— 超过阈值记 DEBUG，超过阈值 **3 倍** 才记 WARN。
        // 原来注释只写「记一条 WARN」，与实现不符。
        private const int SlowStepMs = 150;

        // 分步阈值：每个采样步骤的正常耗时差几十倍，共用一个 150ms 会两头不准 ——
        // 内存(<1ms)卡到 100ms 也不报，进程枚举(80ms 正常)稍一波动就报。
        // 取值原则：正常值的 5~10 倍。
        private static readonly Dictionary<string, int> SlowStepLimits =
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["内存(GlobalMemoryStatusEx)"] = 20,
                // 步骤名原为「CPU(PDH)」，但 CpuSampler 实际用的是
                // GetSystemTimes（整机）+ NtQuerySystemInformation(SystemProcessorPerformanceInformation)
                // （每核），**不是 PDH** —— 名字会误导排查的人去翻 PDH 计数器。
                ["CPU(GetSystemTimes)"] = 100,
                ["系统摘要(注册表/NTQSI)"] = 50,
                ["内存明细(NTQSI class-2/80)"] = 50,
                ["网络速率(GetIfTable2)"] = 300,
                ["GPU(DXCore QueryState)"] = 80,
                ["磁盘(IOCTL_DISK_PERFORMANCE)"] = 300,
                ["进程 GPU(PDH)"] = 150,
                ["进程网络(SRUM 实时 API)"] = 150,
                ["进程枚举(NtQuerySystemInformation)"] = 300,
                ["服务名刷新(EnumServicesStatusExW)"] = 300,
            };

        // 启动后 5 秒内的慢步骤不记 WARN：首次 DXCore 枚举（14 个引擎）、
        // PDH 首次收集、服务枚举都在这一窗口，实测 GPU 可到 1206ms，属冷启动开销（2026-11-24）。
        private static readonly System.Diagnostics.Stopwatch _sinceProcessStart =
            System.Diagnostics.Stopwatch.StartNew();
        private static readonly long SlowWarnWarmupTicks =
            System.Diagnostics.Stopwatch.Frequency * 5L;

        internal static bool InWarmup => _sinceProcessStart.ElapsedTicks < SlowWarnWarmupTicks;

        /// <summary>该步骤的慢阈值；表里没有的走默认 150ms。</summary>
        private static int SlowLimitFor(string what)
            => SlowStepLimits.TryGetValue(what, out int ms) ? ms : SlowStepMs;

        private static T Timed<T>(string what, Func<T> step)
        {
            CrashTrace.NoteStep(what);   // names the crashing step if the tick faults (see CrashTrace)
            long t0 = Stopwatch.GetTimestamp();
            T result = step();
            long ms = (Stopwatch.GetTimestamp() - t0) * 1000L / Stopwatch.Frequency;
            int slowLimit = SlowLimitFor(what);
            if (ms >= slowLimit && !InWarmup)
            {
                // 分两档：刚过阈值记 DEBUG（多半是撞上别的进程在读写），
                // 超过 3 倍才记 WARN —— 那才是真的卡住了整个 tick。
                if (ms >= (long)slowLimit * 3L) Logger.Warn($"采样慢步骤：{what} 用时 {ms}ms");
                else Logger.Debug($"采样慢步骤：{what} 用时 {ms}ms");
            }
            return result;
        }

        private static void Timed(string what, Action step)
        {
            CrashTrace.NoteStep(what);
            long t0 = Stopwatch.GetTimestamp();
            step();
            long ms = (Stopwatch.GetTimestamp() - t0) * 1000L / Stopwatch.Frequency;
            int slowLimit = SlowLimitFor(what);
            if (ms >= slowLimit && !InWarmup)
            {
                // 分两档：刚过阈值记 DEBUG（多半是撞上别的进程在读写），
                // 超过 3 倍才记 WARN —— 那才是真的卡住了整个 tick。
                if (ms >= (long)slowLimit * 3L) Logger.Warn($"采样慢步骤：{what} 用时 {ms}ms");
                else Logger.Debug($"采样慢步骤：{what} 用时 {ms}ms");
            }
        }

        public SystemSnapshot Sample()
        {
#if VMSTALL
            // ===== 停滞自检（编译开关 VMSTALL，正式包不含这段）=====
            // 目的：可控地制造一次「采样线程停滞」，用来验证看门狗的
            //      「停滞检测 + 停滞栈取证」链路是否真的有效。
            // 触发：exe 目录放一个 stall.flag，下一拍睡 15 秒并删掉它。
            try
            {
                string flag = System.IO.Path.Combine(AppContext.BaseDirectory, "stall.flag");
                if (System.IO.File.Exists(flag))
                {
                    System.IO.File.Delete(flag);
                    Logger.Warn("【VMSTALL】检测到 stall.flag —— 采样线程故意睡 15 秒（验证停滞取证）");
                    System.Threading.Thread.Sleep(15000);
                    Logger.Warn("【VMSTALL】故意停滞结束");
                }
            }
            catch { /* 调试块，异常忽略 */ }
#endif
            int mask = _enabledMask;         // one volatile read, consistent for the tick
            bool mergeByPath = _mergeByPath; // same — one read; feeds all three per-process samplers
            int prev = _lastMask;
            _lastMask = mask;

            bool cpuOn = (mask & MaskCpu) != 0;
            bool ramOn = (mask & MaskRam) != 0;
            bool diskOn = (mask & MaskDisk) != 0;
            bool gpuOn = (mask & MaskGpu) != 0;
            bool netOn = (mask & MaskNet) != 0;

            // A metric that was JUST re-enabled this tick has stale delta baselines (its
            // samplers weren't called while off — a first Sample now would average the
            // whole disabled span into one meaningless tick). Prime instead: call the
            // samplers to re-establish their baselines, discard the result, and keep the
            // snapshot at defaults ("--") until the next tick — the fresh-sampler behavior.
            bool cpuPrime = cpuOn && (prev & MaskCpu) == 0;
            bool ramPrime = ramOn && (prev & MaskRam) == 0;
            bool diskPrime = diskOn && (prev & MaskDisk) == 0;
            bool gpuPrime = gpuOn && (prev & MaskGpu) == 0;
            bool netPrime = netOn && (prev & MaskNet) == 0;

            // svchost → 服务 naming: refresh the PID→services map once per tick (one
            // EnumServicesStatusExW RPC — same one-call-per-tick budget as the process
            // walk below) whenever at least one metric is on.
            if (mask != 0) Timed("服务名刷新(EnumServicesStatusExW)", () => _serviceHosts.Refresh());

            // The shared per-process walk feeds the CPU/RAM/磁盘 top lists, the CPU footer
            // counts, RAM's "(compressed)" and the PID→name map for the net/GPU per-process
            // samplers — run it unless EVERYTHING is off (it is the most expensive sampler).
            var proc = mask != 0 ? Timed("进程枚举(NtQuerySystemInformation)", () => _procCpu.Sample(mergeByPath)) : default(ProcessSample);
            var pidToName = proc.PidToName;

            var snapshot = new SystemSnapshot { NetInfo = NetInfo.Empty };

            if (cpuOn)
            {
                var cpu = Timed("CPU(GetSystemTimes)", () => _cpu.Sample());
                var summary = Timed("系统摘要(注册表/NTQSI)", () => _summary.Sample());
                if (!cpuPrime)
                {
                    snapshot.CpuPercent = cpu.CpuPercent;
                    snapshot.PerCoreUsage = cpu.PerCoreUsage;
                    snapshot.CpuHistory = cpu.CpuHistory;
                    snapshot.CpuName = cpu.CpuName;
                    snapshot.CpuMhz = cpu.CpuMhz;
                    snapshot.CpuCurrentMhz = summary.CurrentMhz;
                    snapshot.CpuSpecText = CpuSpec.SpecText;
                    snapshot.CpuCacheText = CpuSpec.CacheText;
                    if (CpuInterrupt.TryRead(out double irqPct, out double dpcPct))
                    {
                        snapshot.CpuInterruptValid = true;
                        snapshot.CpuInterruptPct = irqPct;
                        snapshot.CpuDpcPct = dpcPct;
                    }
                    // 失败告警交给 CpuInterrupt 自己判（连续 12 拍才报）：PDH 首拍必然失败，
                    // 在这里报警会变成假警报。
                    snapshot.NumLogicalProcessors = cpu.NumLogicalProcessors;
                    // System summary (clock + uptime from the summary sampler; process/thread/
                    // handle totals from the per-process enumeration)
                    snapshot.ProcessCount = proc.ProcessCount;
                    snapshot.ThreadCount = proc.ThreadCount;
                    snapshot.HandleCount = proc.HandleCount;
                    snapshot.UptimeMs = summary.UptimeMs;
                    snapshot.TopProcesses = proc.TopProcesses;
                }
            }

            if (ramOn)
            {
                var ram = Timed("内存(GlobalMemoryStatusEx)", () => _ram.Sample());
                var memDetail = Timed("内存明细(NTQSI class-2/80)", () => _memDetail.Sample());
                // Compressed bytes come from the "Memory Compression" process found during the
                // process walk (not from a memory counter) — that is Task Manager's "(compressed)".
                memDetail.CompressedBytes = proc.CompressedBytes;
                if (!ramPrime)
                {
                    snapshot.RamPercent = ram.RamPercent;
                    snapshot.TotalRamGb = ram.TotalRamGb;
                    snapshot.UsedRamGb = ram.UsedRamGb;
                    snapshot.RamHistory = ram.RamHistory;
                    snapshot.RamSpecText = MemorySpec.SpecText;
                    snapshot.RamHardwareReservedGb = MemorySpec.HardwareReservedGb;
                    snapshot.RamPagefileTotalGb = MemorySpec.PagefileTotalGb;
                    snapshot.RamPagefileUsedGb = MemorySpec.PagefileUsedGb();
                    snapshot.MemoryDetail = memDetail;
                    snapshot.TopMemoryProcesses = proc.TopMemoryProcesses;
                }
            }

            if (netOn)
            {
                // 把当前采样间隔交给 NetSampler：
                // 它的休眠判定与异常增量阈值都要按间隔自适应，否则间隔调大后速率恒为 0。
                _net.SampleIntervalMs = SampleIntervalMs;
                var (netUp, netDown, netAdapter, netUpHist, netDownHist) = Timed("网络速率(GetIfTable2)", () => _net.Sample(_netAdapterId));
                // 网络健康（2026-11-24）：丢包/错误累计、TCP 连接数、网关/DNS
                if (NetHealth.TryReadIpStats(out long discards, out long errors))
                {
                    snapshot.NetStatsValid = true;
                    snapshot.NetDiscards = discards;
                    snapshot.NetErrors = errors;
                }
                snapshot.NetTcpConnections = NetHealth.TcpConnectionCount();
                NetHealth.ReadGatewayAndDns(out string gw, out string dns);
                snapshot.NetGateway = gw;
                snapshot.NetDns = dns;
                // Hand the Clash/Mihomo endpoint to the controller poller (cheap volatile
                // writes; its background thread retargets on change) — the integration off
                // → null (the poll thread idles); an unset address → the conventional
                // 127.0.0.1:9090 default — and take its latest per-process proxy rates for
                // the net sampler to append as standalone "Clash"-tagged rows (no dedup
                // against the SRUM rows).
                // 这里**不再**把空地址替换成 DefaultAddress ——
                // 那样 ClashSampler 分不清「用户没填」和「用户明确填了 127.0.0.1:9090」，
                // 会把用户手填的默认地址也用 GUI 配置里的值覆盖掉。
                // 三态必须分开传 ——
                //   null  = 集成关闭（ClashSampler 会停止轮询）
                //   ""    = 开着但没填（ClashSampler 会探测 GUI 配置）
                //   有值  = 用户手填（照用，不探测）
                _clash.SetEndpoint(
                    !_clashEnabled ? null : (_clashApiAddress ?? ""),
                    _clashApiSecret);
                // 加 1 秒下限 —— /connections 在连接多时
                // 响应体可能达几 MB，界面调 500ms 时每秒两次请求会拖住后台轮询线程。
                _clash.SetPollInterval(Math.Max(1000, SampleIntervalMs));
                // The network sampler's SRUM records carry only a PID; hand it the walk's
                // PID→ImageName map so it can name processes (incl. PPL-protected ones it can't
                // OpenProcess) without enumerating processes itself.
                var procNet = Timed("进程网络(SRUM 实时 API)", () => _procNet.Sample(pidToName, mergeByPath, _clash.Latest));
                // Hand the current adapter to the connection-info sampler — its background
                // thread does the slow work; Sample() below is just a volatile read.
                _netInfo.Adapter = _net.CurrentAdapter;
                // Same hand-off for the 公网 IP lookup switch (cheap volatile write; the
                // poll thread drops its cached address and stops BOTH the HTTP queries
                // and the 公网延迟 ICMP probe on off).
                _netInfo.PublicIpLookupEnabled = _publicIpLookupEnabled;
                if (!netPrime)
                {
                    snapshot.NetUpBytesPerSec = netUp;
                    snapshot.NetDownBytesPerSec = netDown;
                    snapshot.NetAdapterName = netAdapter;
                    snapshot.NetUpHistory = netUpHist;
                    snapshot.NetDownHistory = netDownHist;
                    snapshot.NetInfo = _netInfo.Sample();
                    snapshot.TopNetProcesses = procNet;
                }
            }
            else
            {
                // Idle the connection-info poll thread: a null adapter makes its PollOnce
                // publish NetInfo.Empty and do nothing else (the SRUM callback keeps
                // accumulating — bounded per-PID; the re-enable prime re-baselines it).
                _netInfo.Adapter = null;
                // Same for the Clash/Mihomo poller: no endpoint → its thread sleeps with
                // zero network activity.
                _clash.SetEndpoint(null, null);
            }

            if (diskOn)
            {
                // Timed: this is the step that touches every physical disk — including a USB
                // one that may have gone to sleep (IOCTL_DISK_PERFORMANCE / the per-query
                // CreateFile) — the top suspect for a several-second taskbar-thread stall.
                var disk = Timed("磁盘(IOCTL_DISK_PERFORMANCE)", () => _disk.Sample((MetricDisplayMode)_diskDisplayMode, _diskDisplayIndex));
                if (!diskPrime)
                {
                    snapshot.DiskPercent = disk.HeadlinePercent;
                    snapshot.DiskHistory = disk.History;
                    snapshot.Disks = disk.Disks;
                    snapshot.DiskHistoryIndices = disk.DiskIndices ?? Array.Empty<int>();
                    snapshot.DiskHistories = disk.DiskHistories ?? Array.Empty<double[]>();
                    snapshot.TopDiskProcesses = proc.TopDiskProcesses;
                }
            }

            if (gpuOn)
            {
                // Per-process GPU% (PDH) runs FIRST: when GpuSampler flagged
                // NeedsPdhEngineData (Win10 — no IDXCoreAdapter1, and drivers like VMware
                // SVGA 3D report DXCore's engine-running-time state unsupported), the
                // collect below also publishes the per-(adapter, engine) map that
                // GpuSampler.Sample then reads as its utilization/name fallback.
                var procGpu = Timed("进程 GPU(PDH)", () => _procGpu.Sample(pidToName, mergeByPath, _gpu.NeedsPdhEngineData));
                var gpu = Timed("GPU(DXCore QueryState)", () => _gpu.Sample(
                    (MetricDisplayMode)_gpuDisplayMode, _gpuDisplayIndex, _gpuTempIndex, _procGpu.EngineMap));
                if (!gpuPrime)
                {
                    snapshot.GpuAvailable = gpu.Available;
                    snapshot.GpuPercent = gpu.HeadlinePercent;
                    snapshot.GpuHistory = gpu.History;
                    snapshot.GpuTempValid = gpu.TempValid;
                    snapshot.GpuTempCelsius = gpu.TempCelsius;
                    snapshot.Gpus = gpu.Gpus;
                    snapshot.TopGpuProcesses = procGpu;
                }
            }

            // svchost.exe rows → service/group names (ServiceHostMap), applied HERE on the
            // final lists — after every sampler's merge — because ProcessListMerger exempts
            // svchost by its "svchost.exe" row name; renaming inside a sampler would let all
            // same-path svchost instances collapse into one merged row.
            _serviceHosts.ApplyTo(snapshot.TopProcesses);
            _serviceHosts.ApplyTo(snapshot.TopMemoryProcesses);
            _serviceHosts.ApplyTo(snapshot.TopDiskProcesses);
            _serviceHosts.ApplyTo(snapshot.TopNetProcesses);
            _serviceHosts.ApplyTo(snapshot.TopGpuProcesses);

            return snapshot;
        }

        /// <summary>UI thread (Network panel just opened) asks the connection-info sampler to
        /// refresh its Wi-Fi cache on the background thread — but only if the cache is stale
        /// (wrong adapter / timed out); a fresh cache is reused with zero wlanapi calls. This
        /// is the sole entry point that can trigger the location-sensitive wlanapi path.
        /// Thread-safe (one volatile write).</summary>
        public void RequestWifiDetails() => _netInfo.RequestWifiDetails();

        /// <summary>网络详情页打开时催一次公网 IP / 延迟探测（2026-11-29，三态行要跟紧）。</summary>
        public void RequestImmediateRefresh(string source) => _netInfo.RequestImmediateRefresh(source);

    }
}
