// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;

namespace task_monitor
{
    /// <summary>
    /// 内存「静态规格」和「页面文件 / 硬件保留」（2026-11-24 加；2026-12-15 按官方文档整理）。
    ///
    /// 为什么单独一个类：WMI 查询一次要 50~200 ms，**绝不能放进每秒的采样循环**。
    /// 这里做成「第一次用到时读一次，之后全部走缓存」；读不到（虚拟机、异常 WMI）
    /// 就返回空字符串，界面整段不显示 —— 不显示"未知 DDR-0"这种垃圾值。
    ///
    /// 官方文档口径（Microsoft Learn）：
    ///   · 硬件保留 = 物理安装内存 − 可见物理内存。GetPhysicallyInstalledSystemMemory 从
    ///     SMBIOS 固件表取安装量；Win32_ComputerSystem.TotalPhysicalMemory 在 BIOS 预留内存时
    ///     不准确（官方文档原话，并指向 Win32_PhysicalMemory.Capacity）。本机实测前者等于
    ///     GlobalMemoryStatusEx.ullTotalPhys，会把硬件保留误算成 0。
    ///   · 页面文件总量 = 系统级提交上限 − 物理容量，取自 GetPerformanceInfo 的
    ///     CommitLimit / PhysicalTotal（页 × PageSize）；MEMORYSTATUSEX.ullTotalPageFile 是
    ///     「系统与当前进程取小」的上限，不能代表系统提交上限，仅作回退。
    ///   · 页面文件已用：PDH \Paging File(_Total)\% Usage × 总量（CStatus 0/1 均有效）。
    ///
    /// 模块/通道/类型解析见 MemorySpec.Modules.cs（partial）。
    /// </summary>
    internal static partial class MemorySpec
    {
        private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;
        private const ulong HardwareReservedNoiseBytes = 64UL * 1024 * 1024;

        private static volatile bool _loaded;
        private static readonly object _loadLock = new object();
        private static string _specText = "";
        private static double _hardwareReservedGb;
        private static double _pagefileTotalGb;
        private static IntPtr _pdhQuery;
        private static IntPtr _pdhCounter;

        /// <summary>形如 "2 × 8 GB DDR5-5600 · 双通道 · 4 槽中插 2"；读不到返回空串。</summary>
        public static string SpecText
        {
            get { EnsureLoaded(); return _specText; }
        }

        /// <summary>硬件保留（已安装 − 可见），单位 GB；读不到为 0。</summary>
        public static double HardwareReservedGb
        {
            get { EnsureLoaded(); return _hardwareReservedGb; }
        }

        /// <summary>页面文件总容量，单位 GB；没开页面文件为 0。</summary>
        public static double PagefileTotalGb
        {
            get { EnsureLoaded(); return _pagefileTotalGb; }
        }

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            // 双检锁：并发首访只加载一次；全部字段在锁内算好再发布，最后才置 _loaded。
            lock (_loadLock)
            {
                if (_loaded) return;

                List<ModuleInfo> modules = null;
                try { modules = LoadModules(); } catch { /* WMI 不可用 → 规格为空 */ }

                int slots = 0;
                try { slots = LoadSlotCount(); } catch { /* 读不到槽数 → 不显示槽信息 */ }

                string specText = "";
                try { specText = BuildSpecText(modules, slots); } catch { }

                double hardwareReservedGb = 0;
                try { hardwareReservedGb = ComputeHardwareReservedGb(modules); } catch { }

                double pagefileTotalGb = 0;
                try { pagefileTotalGb = ComputePagefileTotalGb(); } catch { }

                _specText = specText;
                _hardwareReservedGb = hardwareReservedGb;
                _pagefileTotalGb = pagefileTotalGb;

                try { InitPagefileCounter(); } catch { ClosePdhQuery(); }

                _loaded = true;
            }
        }

        // 安装量优先取 WMI Win32_PhysicalMemory.Capacity 之和（官方文档推荐用于准确值）；
        // WMI 不可用时回退 GetPhysicallyInstalledSystemMemory（SMBIOS 固件表）。
        private static double ComputeHardwareReservedGb(List<ModuleInfo> modules)
        {
            ulong installed = 0;
            if (modules != null)
            {
                for (int i = 0; i < modules.Count; i++) installed += modules[i].Capacity;
            }
            if (installed == 0) installed = SystemInfo.GetInstalledPhysicalMemoryBytes();
            if (installed == 0) return 0;

            if (!SystemInfo.TryReadMemoryStatus(out var st)) return 0;
            ulong visible = st.ullTotalPhys;
            if (installed <= visible) return 0;

            ulong diff = installed - visible;
            if (diff <= HardwareReservedNoiseBytes) return 0;
            return diff / BytesPerGb;
        }

        private static double ComputePagefileTotalGb()
        {
            if (SystemInfo.TryGetPerformanceInfo(out var pi) && pi.PageSize > 0)
            {
                double limitGb = pi.CommitLimit * (double)pi.PageSize / BytesPerGb;
                double physGb = pi.PhysicalTotal * (double)pi.PageSize / BytesPerGb;
                return limitGb > physGb ? limitGb - physGb : 0;
            }

            // 回退：进程/系统取小的 MEMORYSTATUSEX 提交上限（与旧行为一致）
            if (SystemInfo.TryReadMemoryStatus(out var st) && st.ullTotalPageFile > st.ullTotalPhys)
                return (st.ullTotalPageFile - st.ullTotalPhys) / BytesPerGb;
            return 0;
        }

        // 页面文件已用：Commit−物理 只能算「超出物理的提交量」，不等于真实换页量。
        // 用 PDH 的 \Paging File(_Total)\% Usage（任务管理器同源），乘总容量即为已用。
        private static void InitPagefileCounter()
        {
            if (SystemInfo.PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out IntPtr query) != 0)
            {
                _pdhQuery = IntPtr.Zero;
                _pdhCounter = IntPtr.Zero;
                return;
            }
            if (SystemInfo.PdhAddEnglishCounterW(query, @"\Paging File(_Total)\% Usage", IntPtr.Zero, out IntPtr counter) != 0)
            {
                try { SystemInfo.PdhCloseQuery(query); } catch { }
                _pdhQuery = IntPtr.Zero;
                _pdhCounter = IntPtr.Zero;
                return;
            }
            _pdhQuery = query;
            _pdhCounter = counter;
        }

        private static void ClosePdhQuery()
        {
            if (_pdhQuery != IntPtr.Zero)
            {
                try { SystemInfo.PdhCloseQuery(_pdhQuery); } catch { }
            }
            _pdhQuery = IntPtr.Zero;
            _pdhCounter = IntPtr.Zero;
        }

        /// <summary>页面文件已用（GB）。没有页面文件或计数器不可用时返回 -1。</summary>
        public static double PagefileUsedGb()
        {
            EnsureLoaded();
            if (_pdhQuery == IntPtr.Zero || _pdhCounter == IntPtr.Zero || _pagefileTotalGb <= 0) return -1;
            if (SystemInfo.PdhCollectQueryData(_pdhQuery) != 0) return -1;
            if (SystemInfo.PdhGetFormattedCounterValue(_pdhCounter, SystemInfo.PDH_FMT_DOUBLE, out _, out var val) != 0)
                return -1;
            if (!SystemInfo.PdhStatusIsValid(val.CStatus)) return -1;
            double pct = val.DoubleValue;
            if (pct < 0) return -1;
            if (pct > 100) pct = 100;
            return _pagefileTotalGb * pct / 100.0;
        }
    }
}
