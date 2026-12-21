// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;

namespace task_monitor
{
    /// <summary>
    /// SystemInfo · CPU 专用原生接口（partial）。
    ///
    /// 官方文档（Microsoft Learn）：
    ///   · GetSystemTimes：idle/kernel/user 均为 100ns ticks；kernel **包含** idle；
    ///     ≤64 逻辑处理器返回全系统之和；>64 时只返回调用线程所属 primary processor group
    ///     的合计（Processor Groups 文档）。
    ///   · GetSystemInfo：dwNumberOfProcessors 只统计**当前处理器组**的逻辑处理器；
    ///     全系统逻辑处理器数应用 GetActiveProcessorCount(ALL_PROCESSOR_GROUPS)。
    ///   · NtQuerySystemInformation(SystemProcessorPerformanceInformation)：官方
    ///     winternl.h 文档列明每个已安装处理器一条 SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
    ///     （100ns ticks；与 GetSystemTimes 同口径）；该 API 属内部接口、未来版本可能变更，
    ///     仅在 Win32 无全处理器组等价替代时使用，并保留 GetSystemTimes 回退。
    ///   · CallNtPowerInformation(ProcessorInformation=11) → PROCESSOR_POWER_INFORMATION：
    ///     MaxMhz = 最大标称时钟（MHz），CurrentMhz = 最大标称 × 当前 throttle，MhzLimit =
    ///     最大标称 × 热节流上限；输出缓冲按系统处理器数给足，不足返回 STATUS_BUFFER_TOO_SMALL。
    ///   · HARDWARE\DESCRIPTION\System\CentralProcessor\0 的 ProcessorNameString / ~MHz
    ///     供名称与基准频率回退（CpuSampler 仅作静态读数）。
    /// </summary>
    internal static partial class SystemInfo
    {
        internal const ushort ALL_PROCESSOR_GROUPS = 0xFFFF;
        internal const uint SYSTEM_PROCESSOR_PERFORMANCE_INFO_CLASS = 8;

        [StructLayout(LayoutKind.Sequential)]
        internal struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SYSTEM_INFO
        {
            public ushort wProcessorArchitecture;
            public ushort wReserved;
            public uint dwPageSize;
            public IntPtr lpMinimumApplicationAddress;
            public IntPtr lpMaximumApplicationAddress;
            public IntPtr dwActiveProcessorMask;
            public uint dwNumberOfProcessors;
            public uint dwProcessorType;
            public uint dwAllocationGranularity;
            public ushort wProcessorLevel;
            public ushort wProcessorRevision;
        }

        // 官方 winternl.h 文档位布局：IdleTime / KernelTime / UserTime / Reserved1[2] / Reserved2；
        // phnt 把 Reserved1[2] 拆为 DpcTime、InterruptTime，Reserved2 对应 InterruptCount。
        // 这里保持 48 字节（x64）= 5×8 + 4 + 4 对齐填充。
        [StructLayout(LayoutKind.Sequential)]
        internal struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
        {
            public long IdleTime;
            public long KernelTime;
            public long UserTime;
            public long DpcTime;
            public long InterruptTime;
            public int InterruptCount;
            public int Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROCESSOR_POWER_INFORMATION
        {
            public uint Number;
            public uint MaxMhz;
            public uint CurrentMhz;
            public uint MhzLimit;
            public uint MaxIdleState;
            public uint CurrentIdleState;
        }

        [DllImport("kernel32.dll", SetLastError = false)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

        [DllImport("kernel32.dll")]
        internal static extern void GetSystemInfo(ref SYSTEM_INFO lpSystemInfo);

        // Processor Groups：ALL_PROCESSOR_GROUPS 返回系统内全部活动逻辑处理器数。
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint GetActiveProcessorCount(ushort GroupNumber);

        /// <summary>全系统活动逻辑处理器数（跨处理器组）；失败回退 GetSystemInfo（仅当前组）。</summary>
        internal static uint GetLogicalProcessorCountAllGroups()
        {
            uint count = GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
            if (count > 0) return count;
            var si = new SYSTEM_INFO();
            GetSystemInfo(ref si);
            return si.dwNumberOfProcessors;
        }

        // ---------- powrprof（标称/最大时钟） ----------
        // POWER_INFORMATION_LEVEL.ProcessorInformation = 11。
        internal const int POWER_INFORMATION_PROCESSOR = 11;

        [DllImport("powrprof.dll", SetLastError = false)]
        internal static extern int CallNtPowerInformation(
            int informationLevel,
            IntPtr inputBuffer,
            int inputBufferSize,
            IntPtr outputBuffer,
            int outputBufferSize);

        // ---------- advapi32（CPU 名称/基准频率注册表回退） ----------
        internal static readonly IntPtr HKEY_LOCAL_MACHINE = new IntPtr(unchecked((int)0x80000002));
        internal const int KEY_READ = 0x20019;
        internal const int REG_SZ = 1;
        internal const int REG_DWORD = 4;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern int RegOpenKeyEx(IntPtr hKey, string subKey, uint ulOptions, int samDesired, out IntPtr phkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out int lpType,
            byte[] lpData, ref int lpcbData);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern int RegCloseKey(IntPtr hKey);
    }
}
