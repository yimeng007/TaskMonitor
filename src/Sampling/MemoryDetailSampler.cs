// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;

namespace task_monitor
{
    /// <summary>
    /// The Task Manager "Memory" breakdown: in-use (compressed), available, committed/limit,
    /// cached, paged pool, non-paged pool.
    /// </summary>
    internal struct MemoryDetail
    {
        public long InUseBytes;
        public long CompressedBytes;
        public long AvailableBytes;
        public long CommittedBytes;
        public long CommitLimitBytes;
        public long CachedBytes;          // pure standby (备用)
        public long PagedPoolBytes;
        public long NonPagedPoolBytes;
        public long ModifiedBytes;        // modified page list (已修改)
    }

    /// <summary>
    /// 读取任务管理器内存明细（2026-12-15 按官方文档整理）。
    ///
    /// 数据源（Microsoft Learn）：
    ///   · GetPerformanceInfo → PERFORMANCE_INFORMATION（文档化，Win7+ Kernel32 K32GetPerformanceInfo）：
    ///     - 可用 = PhysicalAvailable × PageSize；使用中 = (PhysicalTotal − PhysicalAvailable) × PageSize
    ///     - 已提交 = CommitTotal × PageSize；提交上限 = CommitLimit × PageSize（**系统级**口径）
    ///     - 分页池/非分页池 = KernelPaged / KernelNonpaged × PageSize
    ///     旧实现用 GlobalMemoryStatusEx 的 ullTotalPageFile/ullAvailPageFile：官方文档写明那是
    ///     「系统与当前进程取小」的上限，不是系统级提交上限（须用 GetPerformanceInfo）；池内存
    ///     旧实现读 NtQuerySystemInformation(SystemPerformanceInformation=2) 的硬编码偏移 0x70/0x74
    ///     （官方页该结构整体 Reserved），本机实测两值与 GetPerformanceInfo.KernelPaged/KernelNonpaged
    ///     完全相等（292945 / 344450 页）→ 改用文档 API。API 失败时回退 GlobalMemoryStatusEx。
    ///   · 备用/已修改：NtQuerySystemInformation(SystemMemoryListInformation=80)（内部/未文档化；
    ///     官方 NtQuerySystemInformation 页未列出该 class；公开 Win32 无「已修改/备用页表」拆分接口，
    ///     PERFORMANCE_INFORMATION.SystemCache 是 standby + system working set，并非纯备用）。
    ///     保留 class-80 布局（已与本机任务管理器核对）：modified @0x10；standby = 0x28..0x60 共 8 个
    ///     优先级链表页数之和；页大小取 PERFORMANCE_INFORMATION.PageSize（回退 Environment.SystemPageSize）。
    ///   · CompressedBytes 不在这里读：取 ProcessCpuSampler 进程遍历里 Memory Compression 进程的
    ///     private working set，由 SystemSampler 拼接。Stateless；任务栏 STA 线程调用。
    /// </summary>
    internal sealed class MemoryDetailSampler
    {
        private const int MemListBufferSize = 0x400;      // class 80 (SYSTEM_MEMORY_LIST_INFORMATION)
        private const int MemListModifiedOffset = 0x10;   // modified page list pages
        private const int MemListStandbyFirst = 0x28;     // 8 priority standby lists
        private const int MemListStandbyLast = 0x60;

        public MemoryDetail Sample()
        {
            var d = new MemoryDetail();

            ulong pageSize;
            if (SystemInfo.TryGetPerformanceInfo(out var pi) && pi.PageSize > 0)
            {
                pageSize = pi.PageSize;
                d.AvailableBytes = PagesToBytes(pi.PhysicalAvailable, pageSize);
                d.InUseBytes = PagesToBytes(pi.PhysicalTotal >= pi.PhysicalAvailable ? pi.PhysicalTotal - pi.PhysicalAvailable : 0, pageSize);
                d.CommittedBytes = PagesToBytes(pi.CommitTotal, pageSize);
                d.CommitLimitBytes = PagesToBytes(pi.CommitLimit, pageSize);
                d.PagedPoolBytes = PagesToBytes(pi.KernelPaged, pageSize);
                d.NonPagedPoolBytes = PagesToBytes(pi.KernelNonpaged, pageSize);
            }
            else
            {
                // 回退：旧口径（提交/上限可能受当前进程提交上限限制，仅作降级）
                pageSize = (ulong)Environment.SystemPageSize;
                if (SystemInfo.TryReadMemoryStatus(out var mem))
                {
                    d.AvailableBytes = (long)mem.ullAvailPhys;
                    d.InUseBytes = (long)(mem.ullTotalPhys >= mem.ullAvailPhys ? mem.ullTotalPhys - mem.ullAvailPhys : 0);
                    d.CommittedBytes = (long)(mem.ullTotalPageFile >= mem.ullAvailPageFile ? mem.ullTotalPageFile - mem.ullAvailPageFile : 0);
                    d.CommitLimitBytes = (long)mem.ullTotalPageFile;
                }
            }

            if (TryReadMemoryList((long)pageSize, out long standbyBytes, out long modifiedBytes))
            {
                d.CachedBytes = standbyBytes;
                d.ModifiedBytes = modifiedBytes;
            }

            return d;
        }

        private static long PagesToBytes(ulong pages, ulong pageSize)
        {
            ulong bytes = pages * pageSize;
            return bytes > long.MaxValue ? long.MaxValue : (long)bytes;
        }

        private static bool TryReadMemoryList(long pageSize, out long standbyBytes, out long modifiedBytes)
        {
            standbyBytes = 0;
            modifiedBytes = 0;
            IntPtr ml = Marshal.AllocHGlobal(MemListBufferSize);
            try
            {
                if (SystemInfo.NtQuerySystemInformation(
                        SystemInfo.SYSTEM_MEMORY_LIST_INFO_CLASS, ml, (uint)MemListBufferSize, out _) != SystemInfo.STATUS_SUCCESS)
                    return false;

                long modifiedPages = Marshal.ReadInt64(ml, MemListModifiedOffset);
                long standbyPages = 0;
                for (int off = MemListStandbyFirst; off <= MemListStandbyLast; off += 8)
                    standbyPages += Marshal.ReadInt64(ml, off);

                if (modifiedPages < 0) modifiedPages = 0;
                if (standbyPages < 0) standbyPages = 0;
                modifiedBytes = modifiedPages * pageSize;
                standbyBytes = standbyPages * pageSize;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(ml);
            }
        }
    }
}
