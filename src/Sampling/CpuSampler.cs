// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace task_monitor
{
    /// <summary>
    /// A CPU-only sample: overall + per-core usage, recent history, and the
    /// processor's name/base frequency/logical-core count (read once at construction).
    /// </summary>
    internal struct CpuSample
    {
        public double CpuPercent;        // 0–100 overall
        public double[] PerCoreUsage;    // 0–100 per logical core
        public double[] CpuHistory;      // recent overall CPU% for the graph
        public string CpuName;
        public uint CpuMhz;              // base frequency from registry
        public uint NumLogicalProcessors;
    }

    /// <summary>
    /// Samples overall/per-core CPU usage by accumulating time deltas between calls.
    ///
    /// 官方文档口径（Microsoft Learn）：
    ///   · GetSystemTimes：idle/kernel/user 为 100ns ticks，kernel 已包含 idle，因此
    ///     CPU% = 1 − Δidle / (Δkernel + Δuser)；≤64 逻辑处理器返回全系统合计，
    ///     **>64 时只返回调用线程所属 primary processor group 的合计**（Processor Groups 文档）。
    ///   · NtQuerySystemInformation(SystemProcessorPerformanceInformation)：winternl.h 官方文档
    ///     标明返回数组「每个已安装处理器一条」，同结构含 Idle/Kernel/User；因此 >64 LP 时
    ///     整机合计改由这些每核条目求和（与每核曲线同一数据源），≤64 仍用 GetSystemTimes。
    ///   · GetActiveProcessorCount(ALL_PROCESSOR_GROUPS)：取全系统活动逻辑处理器数（GetSystemInfo
    ///     的 dwNumberOfProcessors 只统计当前处理器组）。
    ///
    /// 每核利用率与整机同公式；读不到时整机回退 GetSystemTimes、每核列表为空（UI 隐藏该区）。
    /// </summary>
    internal sealed class CpuSampler
    {
        private struct CoreTimes
        {
            public long Idle;
            public long Kernel;
            public long User;
        }

        private const int MaxHistory = 60;

        private readonly Queue<double> _cpuHistory = new Queue<double>(MaxHistory);

        private long _prevIdle;
        private long _prevKernel;
        private long _prevUser;
        private List<CoreTimes> _prevPerCore;

        private readonly string _cpuName;
        private readonly uint _cpuMhz;
        private readonly uint _numLogicalProcessors;
        private readonly bool _multiProcessorGroup;   // >64 logical processors → GetSystemTimes only covers primary group

        public CpuSampler()
        {
            _numLogicalProcessors = SystemInfo.GetLogicalProcessorCountAllGroups();
            if (_numLogicalProcessors == 0) _numLogicalProcessors = 1;
            _multiProcessorGroup = _numLogicalProcessors > 64;

            ReadCpuRegistry(out string name, out uint mhz);
            _cpuName = name;
            _cpuMhz = mhz;

            // Establish baselines so the first Sample() measures a real interval.
            var perCore = SamplePerCoreTimes();
            if (!TryReadTotals(perCore, out _prevIdle, out _prevKernel, out _prevUser))
                _prevIdle = _prevKernel = _prevUser = 0;
            _prevPerCore = perCore;
        }

        public CpuSample Sample()
        {
            var curPerCore = SamplePerCoreTimes();
            if (!TryReadTotals(curPerCore, out long curIdle, out long curKernel, out long curUser))
            {
                // 读不到时间就保持旧基线：本拍 CPU% 为 0，不制造跳变。
                curIdle = _prevIdle;
                curKernel = _prevKernel;
                curUser = _prevUser;
            }

            long idleDelta = curIdle - _prevIdle;
            long kernelDelta = curKernel - _prevKernel;
            long userDelta = curUser - _prevUser;
            _prevIdle = curIdle;
            _prevKernel = curKernel;
            _prevUser = curUser;

            // kernel_time includes idle_time, so total = kernel + user (not + idle).
            long total = kernelDelta + userDelta;
            double cpu = total > 0 ? (1.0 - (double)idleDelta / total) * 100.0 : 0.0;
            if (cpu < 0) cpu = 0;
            if (cpu > 100) cpu = 100;

            _cpuHistory.Enqueue(cpu);
            while (_cpuHistory.Count > MaxHistory) _cpuHistory.Dequeue();

            double[] perCore = ComputePerCore(_prevPerCore, curPerCore);
            _prevPerCore = curPerCore;

            return new CpuSample
            {
                CpuPercent = cpu,
                PerCoreUsage = perCore,
                CpuHistory = _cpuHistory.ToArray(),
                CpuName = _cpuName,
                CpuMhz = _cpuMhz,
                NumLogicalProcessors = _numLogicalProcessors,
            };
        }

        private static long ToInt64(SystemInfo.FILETIME ft)
            => ((long)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

        // ≤64 LP：GetSystemTimes（Win32 文档接口）；>64 LP：GetSystemTimes 只覆盖 primary group，
        // 改用官方文档定义为「每个已安装处理器一条」的每核结构求和，覆盖全部处理器组。
        private bool TryReadTotals(List<CoreTimes> perCore, out long idle, out long kernel, out long user)
        {
            if (_multiProcessorGroup && TrySumPerCore(perCore, out idle, out kernel, out user))
                return true;

            if (SystemInfo.GetSystemTimes(out var fi, out var fk, out var fu))
            {
                idle = ToInt64(fi);
                kernel = ToInt64(fk);
                user = ToInt64(fu);
                return true;
            }

            idle = kernel = user = 0;
            return false;
        }

        private static bool TrySumPerCore(List<CoreTimes> cores, out long idle, out long kernel, out long user)
        {
            idle = 0;
            kernel = 0;
            user = 0;
            if (cores == null || cores.Count == 0) return false;
            for (int i = 0; i < cores.Count; i++)
            {
                idle += cores[i].Idle;
                kernel += cores[i].Kernel;
                user += cores[i].User;
            }
            return true;
        }

        // ---------- per-core via NtQuerySystemInformation ----------
        private List<CoreTimes> SamplePerCoreTimes()
        {
            uint n = _numLogicalProcessors;
            if (n == 0) return new List<CoreTimes>();

            int size = Marshal.SizeOf<SystemInfo.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>();
            long neededLong = (long)n * size;
            if (neededLong <= 0 || neededLong > int.MaxValue) return new List<CoreTimes>();

            uint capacity = (uint)neededLong;
            IntPtr buf = IntPtr.Zero;
            try
            {
                // 首调按全系统活动逻辑处理器数分配；内核返回 STATUS_INFO_LENGTH_MISMATCH 且给出
                // 更大 ReturnLength（如已安装处理器数多于活动数）时按所需大小重试一次。
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    buf = Marshal.AllocHGlobal((int)capacity);
                    int status = SystemInfo.NtQuerySystemInformation(
                        SystemInfo.SYSTEM_PROCESSOR_PERFORMANCE_INFO_CLASS, buf, capacity, out uint returned);

                    if (status == SystemInfo.STATUS_SUCCESS)
                    {
                        int maxCount = (int)(capacity / (uint)size);
                        int count = returned > 0 ? (int)(returned / (uint)size) : maxCount;
                        if (count > maxCount) count = maxCount;
                        if (count <= 0) count = maxCount;
                        var result = new List<CoreTimes>(count);
                        for (int i = 0; i < count; i++)
                        {
                            var info = Marshal.PtrToStructure<SystemInfo.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>(buf + i * size);
                            result.Add(new CoreTimes { Idle = info.IdleTime, Kernel = info.KernelTime, User = info.UserTime });
                        }
                        return result;
                    }

                    Marshal.FreeHGlobal(buf);
                    buf = IntPtr.Zero;

                    if (status == SystemInfo.STATUS_INFO_LENGTH_MISMATCH
                        && returned > capacity && returned <= 64u * 1024u * 1024u)
                    {
                        capacity = returned;
                        continue;
                    }
                    break;
                }
            }
            catch
            {
                // Per-core is best-effort; an empty list hides that section in the UI.
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            }
            return new List<CoreTimes>();
        }

        private static double[] ComputePerCore(List<CoreTimes> prev, List<CoreTimes> cur)
        {
            if (prev == null || cur == null || prev.Count == 0 || prev.Count != cur.Count)
                return Array.Empty<double>();

            var result = new double[cur.Count];
            for (int i = 0; i < cur.Count; i++)
            {
                long idle = cur[i].Idle - prev[i].Idle;
                long kernel = cur[i].Kernel - prev[i].Kernel;
                long user = cur[i].User - prev[i].User;
                long t = kernel + user; // kernel includes idle
                result[i] = t > 0 ? (1.0 - (double)idle / t) * 100.0 : 0.0;
                if (result[i] < 0) result[i] = 0;
                if (result[i] > 100) result[i] = 100;
            }
            return result;
        }

        private static void ReadCpuRegistry(out string name, out uint mhz)
        {
            name = "Unknown CPU";
            mhz = 0;

            const string subKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
            if (SystemInfo.RegOpenKeyEx(SystemInfo.HKEY_LOCAL_MACHINE, subKey, 0, SystemInfo.KEY_READ, out IntPtr hKey) != 0 || hKey == IntPtr.Zero)
                return;

            try
            {
                // ProcessorNameString (REG_SZ)
                int cb = 512;
                byte[] buf = new byte[cb];
                if (SystemInfo.RegQueryValueExW(hKey, "ProcessorNameString", IntPtr.Zero, out int type, buf, ref cb) == 0
                    && type == SystemInfo.REG_SZ && cb >= 2 && cb <= buf.Length)
                {
                    name = Encoding.Unicode.GetString(buf, 0, cb).TrimEnd('\0').Trim();
                }

                // ~MHz (REG_DWORD, 4 bytes)
                cb = 4;
                byte[] dw = new byte[4];
                if (SystemInfo.RegQueryValueExW(hKey, "~MHz", IntPtr.Zero, out type, dw, ref cb) == 0
                    && type == SystemInfo.REG_DWORD && cb == 4)
                    mhz = (uint)(dw[0] | (dw[1] << 8) | (dw[2] << 16) | (dw[3] << 24));
            }
            finally
            {
                SystemInfo.RegCloseKey(hKey);
            }
        }
    }
}
