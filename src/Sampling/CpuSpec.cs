// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Management;

namespace task_monitor
{
    /// <summary>
    /// CPU 静态规格（型号 / 物理核 / 线程 / 标称频率 / L2 / L3）。
    ///
    /// 与 <see cref="MemorySpec"/> 同一套路：WMI 只读一次并缓存，绝不放进每秒采样。
    /// 读不到（虚拟机 / 精简系统）返回空串，界面整行不显示 —— 不显示"未知 CPU"。
    ///
    /// 微软官方 Win32_Processor 文档：多处理器（多插槽）机器上每个处理器一个实例；
    /// NumberOfCores/NumberOfLogicalProcessors 为该实例的核/线程数，L2CacheSize/L3CacheSize 为
    /// 该实例缓存（KB，来自 SMBIOS），MaxClockSpeed 为最大时钟（MHz，来自 SMBIOS Max Speed）。
    /// 故这里遍历全部实例：核/线程/缓存求和，型号取首个非空，频率取最大值（单插槽结果不变）。
    /// </summary>
    internal static class CpuSpec
    {
        private static volatile bool _loaded;
        private static readonly object _loadLock = new object();
        private static string _name = "";
        private static int _cores;
        private static int _threads;
        private static int _maxMhz;
        private static double _l2Mb;
        private static double _l3Mb;

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            // 双检锁：并发首访（采样线程 + 预热 Task.Run）只加载一次；全部字段在锁内写好后再置 _loaded。
            lock (_loadLock)
            {
                if (_loaded) return;

                string name = "";
                int cores = 0;
                int threads = 0;
                int maxMhz = 0;
                long l2Kb = 0;
                long l3Kb = 0;

                try
                {
                    using (var q = new ManagementObjectSearcher(
                               "SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, L2CacheSize, L3CacheSize FROM Win32_Processor"))
                    {
                        foreach (ManagementObject mo in q.Get())
                        {
                            using (mo)
                            {
                                string n = (mo["Name"] as string ?? "").Trim();
                                if (name.Length == 0 && n.Length > 0) name = n;

                                cores += ToInt(mo["NumberOfCores"]);
                                threads += ToInt(mo["NumberOfLogicalProcessors"]);
                                int mhz = ToInt(mo["MaxClockSpeed"]);
                                if (mhz > maxMhz) maxMhz = mhz;

                                l2Kb += ToInt(mo["L2CacheSize"]);   // KB
                                l3Kb += ToInt(mo["L3CacheSize"]);   // KB
                            }
                        }
                    }
                }
                catch
                {
                    // WMI 不可用 → 全部保持空值
                }

                _name = name;
                _cores = cores;
                _threads = threads;
                _maxMhz = maxMhz;
                _l2Mb = l2Kb / 1024.0;
                _l3Mb = l3Kb / 1024.0;
                _loaded = true;
            }
        }

        private static int ToInt(object value)
        {
            if (value == null) return 0;
            try { return Convert.ToInt32(value); } catch { return 0; }
        }

        /// <summary>形如 "Intel Core i5-XXXX · 6 核 12 线程 · 标称 3.5 GHz"；读不到返回空串。</summary>
        public static string SpecText
        {
            get
            {
                EnsureLoaded();
                if (_name.Length == 0) return "";
                // 两行显式换行（2026-11-24）：型号太长，塞一行必然折在奇怪的位置
                // （出现"标称 3.4 GHz"被劈成"称 3.4 GHz"）。改成：
                //   第 1 行  名称：Intel(R) Core(TM) i7-XXXXK
                //   第 2 行  N 核 N 线程 · 标称 X.X GHz · L2 XX MB · L3 XX MB
                string s = "名称：" + _name + "\n";
                if (_cores > 0 || _threads > 0)
                    s += $"{(_cores > 0 ? _cores + " 核 " : "")}{(_threads > 0 ? _threads + " 线程" : "")}".TrimEnd();
                if (_maxMhz > 0) s += $" · 标称 {_maxMhz / 1000.0:F1} GHz";
                // 缓存放同一行（2026-11-24 合并）：L2/L3 都是静态规格，不必各占一行
                string cache = FormatCache();
                if (cache.Length > 0) s += " · " + cache;
                return s;
            }
        }

        /// <summary>形如 "L2 20.0 MB · L3 24.0 MB"；都没有返回空串。</summary>
        public static string CacheText
        {
            get
            {
                EnsureLoaded();
                return FormatCache();
            }
        }

        private static string FormatCache()
        {
            if (_l2Mb > 0 && _l3Mb > 0) return $"L2 {_l2Mb:F0} MB · L3 {_l3Mb:F0} MB";
            if (_l2Mb > 0) return $"L2 {_l2Mb:F0} MB";
            if (_l3Mb > 0) return $"L3 {_l3Mb:F0} MB";
            return "";
        }
    }
}
