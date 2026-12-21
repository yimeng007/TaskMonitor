// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;

namespace task_monitor
{
    /// <summary>
    /// The live-clock + uptime parts of the CPU detail footer. (The process /
    /// thread / handle totals used to live here too, but now come from
    /// <see cref="ProcessCpuSampler"/>'s single process enumeration, so this
    /// sampler no longer enumerates processes at all.)
    /// </summary>
    internal struct SystemSummarySample
    {
        public uint CurrentMhz;      // live clock (turbo-aware), for the CPU footer
        public long UptimeMs;        // ms since boot
    }

    /// <summary>
    /// Samples the live CPU frequency and boot uptime. Single-threaded like the other
    /// samplers (lives on the taskbar STA thread); cheap enough to recompute per 1s tick.
    ///
    /// 官方文档口径：
    ///   · CallNtPowerInformation(ProcessorInformation=11)：输出一个 PROCESSOR_POWER_INFORMATION
    ///     数组（每个系统处理器一条）；MaxMhz = 最大标称时钟（MHz），作为基准频率。
    ///     缓冲按全系统活动逻辑处理器数（GetActiveProcessorCount(ALL_PROCESSOR_GROUPS)，失败回退
    ///     GetSystemInfo）分配，覆盖 >64 逻辑处理器的多处理器组场景。
    ///   · PDH `\Processor Information(_Total)\% Processor Performance`：睿频/降频后的实际性能
    ///     相对标称的百分比（>100% = 睿频）；实时时钟 = 基准 MaxMhz × 百分比 / 100。
    ///   · CStatus 按 Microsoft Learn《Checking Counter Data Status Codes》：VALID_DATA(0) 与
    ///     NEW_DATA(1) 都有效（PdhStatusIsValid）；其余状态视为本拍无效。
    /// </summary>
    internal sealed class SystemSummarySampler
    {
        private readonly int _logicalCores;     // 全系统活动逻辑处理器数（跨处理器组）
        private readonly uint _baseMhz;         // 标称/最大时钟（各逻辑处理器 MaxMhz 平均）

        // PDH query for % Processor Performance. The counter needs a delta between
        // two samples, so we open + seed it in the ctor; the first per-second read
        // then has a real interval to diff over.
        private IntPtr _pdhQuery = IntPtr.Zero;
        private IntPtr _perfCounter = IntPtr.Zero;

        public SystemSummarySampler()
        {
            uint logical = SystemInfo.GetLogicalProcessorCountAllGroups();
            _logicalCores = logical > 0 && logical <= int.MaxValue ? (int)logical : 1;

            _baseMhz = QueryPowerMaxMhz();

            bool opened = SystemInfo.PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _pdhQuery) == 0
                          && SystemInfo.PdhAddEnglishCounterW(_pdhQuery,
                                SystemInfo.CpuProcessorPerformanceCounterPath, IntPtr.Zero, out _perfCounter) == 0;
            if (opened)
            {
                SystemInfo.PdhCollectQueryData(_pdhQuery); // seed baseline (discarded)
            }
            else
            {
                // PDH unavailable on this machine — QueryCurrentMhz falls back to base.
                if (_pdhQuery != IntPtr.Zero) SystemInfo.PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
                _perfCounter = IntPtr.Zero;
            }
        }

        public SystemSummarySample Sample()
        {
            return new SystemSummarySample
            {
                CurrentMhz = QueryCurrentMhz(),
                UptimeMs = (long)SystemInfo.GetTickCount64(),
            };
        }

        /// <summary>关闭构造时打开的 PDH 查询句柄（幂等）。成功路径原本从不关闭，每实例泄漏一个句柄；
        /// 由 SystemSampler.Shutdown 调用。</summary>
        public void Release()
        {
            if (_pdhQuery != IntPtr.Zero)
            {
                try { SystemInfo.PdhCloseQuery(_pdhQuery); } catch { }
                _pdhQuery = IntPtr.Zero;
                _perfCounter = IntPtr.Zero;
            }
        }

        // % Processor Performance is the ratio of actual cycles to nominal, so it
        // exceeds 100% under turbo boost: live MHz = base * pct / 100. This is the
        // PDH counter Task Manager reads (via PCW); the power API's CurrentMhz is
        // capped at base and would always read as the base speed.
        private uint QueryCurrentMhz()
        {
            double pct = QueryProcessorPerformancePct();
            if (pct > 0 && _baseMhz > 0)
                return (uint)Math.Round(_baseMhz * pct / 100.0);
            return _baseMhz; // fallback: at least base, never a dash
        }

        private double QueryProcessorPerformancePct()
        {
            if (_pdhQuery == IntPtr.Zero || _perfCounter == IntPtr.Zero) return -1;
            if (SystemInfo.PdhCollectQueryData(_pdhQuery) != 0) return -1;
            if (SystemInfo.PdhGetFormattedCounterValue(
                    _perfCounter, SystemInfo.PDH_FMT_DOUBLE, out _, out var val) != 0)
                return -1;
            return SystemInfo.PdhStatusIsValid(val.CStatus) ? val.DoubleValue : -1;
        }

        // Base/nominal frequency: average MaxMhz across logical processors. Read once.
        private uint QueryPowerMaxMhz()
        {
            long bytes = (long)_logicalCores * Marshal.SizeOf<SystemInfo.PROCESSOR_POWER_INFORMATION>();
            if (bytes <= 0 || bytes > int.MaxValue) return 0;

            IntPtr buf = Marshal.AllocHGlobal((int)bytes);
            try
            {
                if (SystemInfo.CallNtPowerInformation(
                        SystemInfo.POWER_INFORMATION_PROCESSOR, IntPtr.Zero, 0, buf, (int)bytes) != 0)
                    return 0;

                int elem = Marshal.SizeOf<SystemInfo.PROCESSOR_POWER_INFORMATION>();
                double sum = 0;
                int count = 0;
                for (int i = 0; i < _logicalCores; i++)
                {
                    var info = Marshal.PtrToStructure<SystemInfo.PROCESSOR_POWER_INFORMATION>(buf + i * elem);
                    if (info.MaxMhz > 0) { sum += info.MaxMhz; count++; }
                }
                return count > 0 ? (uint)Math.Round(sum / count) : 0;
            }
            catch
            {
                return 0;
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            }
        }
    }
}
