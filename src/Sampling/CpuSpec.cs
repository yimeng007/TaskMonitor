using System;
using System.Management;

namespace task_monitor
{
    /// <summary>
    /// CPU 静态规格（型号 / 物理核 / 线程 / 标称频率 / L2 / L3）。
    ///
    /// 与 <see cref="MemorySpec"/> 同一套路：WMI 只读一次并缓存，绝不放进每秒采样。
    /// 读不到（虚拟机 / 精简系统）返回空串，界面整行不显示 —— 不显示"未知 CPU"。
    /// </summary>
    internal static class CpuSpec
    {
        private static bool _loaded;
        private static string _name = "";
        private static int _cores;
        private static int _threads;
        private static int _maxMhz;
        private static double _l2Mb;
        private static double _l3Mb;

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                using (var q = new ManagementObjectSearcher(
                           "SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, L2CacheSize, L3CacheSize FROM Win32_Processor"))
                {
                    foreach (ManagementObject mo in q.Get())
                    {
                        using (mo)
                        {
                            _name = (mo["Name"] as string ?? "").Trim();
                            _cores = mo["NumberOfCores"] == null ? 0 : Convert.ToInt32(mo["NumberOfCores"]);
                            _threads = mo["NumberOfLogicalProcessors"] == null ? 0 : Convert.ToInt32(mo["NumberOfLogicalProcessors"]);
                            _maxMhz = mo["MaxClockSpeed"] == null ? 0 : Convert.ToInt32(mo["MaxClockSpeed"]);
                            int l2 = mo["L2CacheSize"] == null ? 0 : Convert.ToInt32(mo["L2CacheSize"]);   // KB
                            int l3 = mo["L3CacheSize"] == null ? 0 : Convert.ToInt32(mo["L3CacheSize"]);   // KB
                            _l2Mb = l2 / 1024.0;
                            _l3Mb = l3 / 1024.0;
                            break;
                        }
                    }
                }
            }
            catch
            {
                // WMI 不可用 → 全部保持空值
            }
        }

        /// <summary>形如 "Intel Core i5-13600K · 6 核 12 线程 · 标称 3.5 GHz"；读不到返回空串。</summary>
        public static string SpecText
        {
            get
            {
                EnsureLoaded();
                if (_name.Length == 0) return "";
                // 两行显式换行（2026-11-24）：型号太长，塞一行必然折在奇怪的位置
                // （出现"标称 3.4 GHz"被劈成"称 3.4 GHz"）。改成：
                //   第 1 行  名称：Intel(R) Core(TM) i7-14700KF
                //   第 2 行  20 核 28 线程 · 标称 3.4 GHz · L2 28 MB · L3 33 MB
                string s = "名称：" + _name + "\n";
                if (_cores > 0 || _threads > 0)
                    s += $"{(_cores > 0 ? _cores + " 核 " : "")}{(_threads > 0 ? _threads + " 线程" : "")}".TrimEnd();
                if (_maxMhz > 0) s += $" · 标称 {_maxMhz / 1000.0:F1} GHz";
                // 缓存放同一行（2026-11-24 合并）：L2/L3 都是静态规格，不必各占一行
                if (_l2Mb > 0 || _l3Mb > 0)
                    s += " · " + (_l2Mb > 0 && _l3Mb > 0 ? $"L2 {_l2Mb:F0} MB · L3 {_l3Mb:F0} MB"
                                  : _l2Mb > 0 ? $"L2 {_l2Mb:F0} MB" : $"L3 {_l3Mb:F0} MB");
                return s;
            }
        }

        /// <summary>形如 "L2 20.0 MB · L3 24.0 MB"；都没有返回空串。</summary>
        public static string CacheText
        {
            get
            {
                EnsureLoaded();
                if (_l2Mb <= 0 && _l3Mb <= 0) return "";
                if (_l2Mb > 0 && _l3Mb > 0) return $"L2 {_l2Mb:F0} MB · L3 {_l3Mb:F0} MB";
                return _l2Mb > 0 ? $"L2 {_l2Mb:F0} MB" : $"L3 {_l3Mb:F0} MB";
            }
        }
    }
}
