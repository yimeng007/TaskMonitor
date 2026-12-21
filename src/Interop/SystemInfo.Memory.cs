// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;

namespace task_monitor
{
    /// <summary>
    /// SystemInfo · 内存专用原生接口（partial）。
    ///
    /// 官方文档（Microsoft Learn）：
    ///   · MEMORYSTATUSEX（sysinfoapi.h）：ullTotalPhys/ullAvailPhys 为全节点物理内存；
    ///     ullAvailPhys = standby + free + zero；dwMemoryLoad 为**近似**物理内存占用百分比；
    ///     **ullTotalPageFile 是「系统与当前进程两者取小」的提交上限**，ullAvailPageFile 是当前
    ///     进程可提交余量 → 系统级提交统计必须用 GetPerformanceInfo（官方文档明确指引）。
    ///   · PERFORMANCE_INFORMATION（psapi.h，x64 104 字节）：CommitTotal/CommitLimit/
    ///     PhysicalTotal/PhysicalAvailable/SystemCache/KernelPaged/KernelNonpaged 均以页为单位，
    ///     PageSize 为每页字节数；CommitLimit = 不扩页面文件的前提下系统最大可提交页数。
    ///   · GetPhysicallyInstalledSystemMemory：从 SMBIOS 固件表读取**物理安装**内存（KB），
    ///     可能大于 GlobalMemoryStatusEx 可用物理内存（BIOS/驱动预留 I/O 区域）；
    ///     官方文档提示 Win32_ComputerSystem.TotalPhysicalMemory 在 BIOS 占用时不准确，
    ///     应使用 Win32_PhysicalMemory.Capacity。
    ///   · NtQuerySystemInformation(SystemMemoryListInformation = 80)：内部/未文档化，
    ///     无公开 Win32 等价接口能给出「已修改 / 备用」页表拆分；Pin 布局见
    ///     MemoryDetailSampler（已与本机任务管理器核对）。SystemPerformanceInformation(2)
    ///     的池内存偏移已弃用，改用 GetPerformanceInfo.KernelPaged/KernelNonpaged。
    /// </summary>
    internal static partial class SystemInfo
    {
        // SystemMemoryListInformation：未文档化（SystemPerformanceInformation=2 已不再使用）。
        internal const uint SYSTEM_MEMORY_LIST_INFO_CLASS = 80;

        [StructLayout(LayoutKind.Sequential)]
        internal struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        // psapi.h PERFORMANCE_INFORMATION（x64：cb(4)+pad(4) + 10×SIZE_T + 3×DWORD + pad → 104 字节）。
        [StructLayout(LayoutKind.Sequential)]
        internal struct PERFORMANCE_INFORMATION
        {
            public uint cb;
            public ulong CommitTotal;         // pages
            public ulong CommitLimit;         // pages
            public ulong CommitPeak;          // pages
            public ulong PhysicalTotal;       // pages
            public ulong PhysicalAvailable;   // pages
            public ulong SystemCache;         // pages（standby + system working set）
            public ulong KernelTotal;         // pages
            public ulong KernelPaged;         // pages
            public ulong KernelNonpaged;      // pages
            public ulong PageSize;            // bytes / page
            public uint HandleCount;
            public uint ProcessCount;
            public uint ThreadCount;
        }

        [DllImport("kernel32.dll", SetLastError = false)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPhysicallyInstalledSystemMemory(out ulong TotalMemoryInKilobytes);

        /// <summary>读 GlobalMemoryStatusEx（自动填 dwLength）；失败返回 false。</summary>
        internal static bool TryReadMemoryStatus(out MEMORYSTATUSEX status)
        {
            status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            return GlobalMemoryStatusEx(ref status);
        }

        /// <summary>读系统级 PERFORMANCE_INFORMATION（提交/物理/内核池，页为单位）；失败返回 false。</summary>
        internal static bool TryGetPerformanceInfo(out PERFORMANCE_INFORMATION info)
        {
            uint cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>();
            info = new PERFORMANCE_INFORMATION { cb = cb };
            if (!GetPerformanceInfo(out info, cb))
            {
                info = default(PERFORMANCE_INFORMATION);
                return false;
            }
            return true;
        }

        /// <summary>SMBIOS 物理安装内存（字节）；失败返回 0。</summary>
        internal static ulong GetInstalledPhysicalMemoryBytes()
        {
            if (!GetPhysicallyInstalledSystemMemory(out ulong kb) || kb == 0) return 0;
            return kb * 1024UL;
        }
    }
}
