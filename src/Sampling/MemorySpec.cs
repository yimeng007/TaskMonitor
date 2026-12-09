// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Management;

namespace task_monitor
{
    /// <summary>
    /// 内存「静态规格」和「页面文件 / 硬件保留」（2026-11-24 加）。
    ///
    /// 为什么单独一个类：WMI 查询一次要 50~200 ms，**绝不能放进每秒的采样循环**。
    /// 这里做成「第一次用到时读一次，之后全部走缓存」；读不到（虚拟机、异常 WMI）
    /// 就返回空字符串，界面整段不显示 —— 不显示"未知 DDR-0"这种垃圾值。
    /// </summary>
    internal static class MemorySpec
    {
        private static bool _loaded;
        private static string _specText = "";
        private static double _hardwareReservedGb;
        private static double _pagefileTotalGb;
        private static IntPtr _pdhQuery;
        private static IntPtr _pdhCounter;

        /// <summary>形如 "2 × 16 GB DDR5-6000 · 双通道 · 4 槽中插 2"；读不到返回空串。</summary>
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
            _loaded = true;
            try
            {
                LoadSpec();
                LoadHardwareReserved();
                LoadPagefile();
                InitPagefileCounter();
            }
            catch
            {
                // WMI 不可用（精简系统 / 权限 / 虚拟机）→ 保持空值，界面不显示这几项
            }
        }

        private static void LoadSpec()
        {
            var caps = new List<ulong>();
            var locators = new List<string>();
            int typeCode = 0;
            int speed = 0;
            int slots = 0;

            using (var q = new ManagementObjectSearcher(
                       "SELECT Capacity, SMBIOSMemoryType, ConfiguredClockSpeed, Speed, DeviceLocator FROM Win32_PhysicalMemory"))
            {
                foreach (ManagementObject mo in q.Get())
                {
                    using (mo)
                    {
                        string locator = mo["DeviceLocator"] as string;
                        if (!string.IsNullOrWhiteSpace(locator)) locators.Add(locator.Trim());

                        ulong cap = Convert.ToUInt64(mo["Capacity"] ?? 0UL);
                        if (cap > 0) caps.Add(cap);

                        int t = mo["SMBIOSMemoryType"] == null ? 0 : Convert.ToInt32(mo["SMBIOSMemoryType"]);
                        if (t > 0) typeCode = t;

                        int cs = mo["ConfiguredClockSpeed"] == null ? 0 : Convert.ToInt32(mo["ConfiguredClockSpeed"]);
                        int ss = mo["Speed"] == null ? 0 : Convert.ToInt32(mo["Speed"]);
                        int eff = cs > 0 ? cs : ss;
                        if (eff > speed) speed = eff;
                    }
                }
            }

            try
            {
                using (var q = new ManagementObjectSearcher("SELECT MemoryDevices FROM Win32_PhysicalMemoryArray"))
                {
                    foreach (ManagementObject mo in q.Get())
                    {
                        using (mo)
                        {
                            slots = mo["MemoryDevices"] == null ? 0 : Convert.ToInt32(mo["MemoryDevices"]);
                            break;   // 通常只有一个数组对象
                        }
                    }
                }
            }
            catch { /* 预热失败，首次使用时再加载 */ }

            if (caps.Count == 0) return;    // 虚拟机常见：读不到 → 整段不显示

            // 同容量才合并成 "2 × 16 GB"，否则逐条列出
            bool same = true;
            for (int i = 1; i < caps.Count; i++)
                if (caps[i] != caps[0]) { same = false; break; }

            string modulePart = same
                ? $"{caps.Count} × {FormatGb(caps[0])} GB"
                : string.Join(" + ", caps.ConvertAll(c => $"{FormatGb(c)} GB"));

            string typeName = MemoryTypeName(typeCode);
            string freqPart = speed > 0 ? $" {typeName}-{speed}" : (typeName.Length > 0 ? " " + typeName : "");

            // 通道：从 DeviceLocator 里取「通道标识」判断，**不再用"条数是偶数"猜**
            // （两条插在同一通道的两个槽时，按条数会误判成双通道）。
            // 判不出来就什么都不标 —— 宁可不说，也不说错。
            string channelPart = ChannelText(locators);

            string slotPart = slots > 0 ? $" · {slots} 槽中插 {caps.Count}" : "";

            _specText = $"{modulePart}{freqPart}{channelPart}{slotPart}";
        }

        private static string MemoryTypeName(int code)
        {
            switch (code)
            {
                case 20: return "DDR";
                case 21: return "DDR2";
                case 24: return "DDR3";
                case 26: return "DDR4";
                case 27: return "LPDDR";
                case 28: return "LPDDR2";
                case 29: return "LPDDR3";
                case 30: return "LPDDR4";
                case 34: return "DDR5";
                case 35: return "LPDDR5";
                default: return "";
            }
        }

        private static void LoadHardwareReserved()
        {
            ulong installed = 0;
            using (var q = new ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem"))
            {
                foreach (ManagementObject mo in q.Get())
                {
                    using (mo)
                    {
                        installed = mo["TotalPhysicalMemory"] == null ? 0UL : Convert.ToUInt64(mo["TotalPhysicalMemory"]);
                        break;
                    }
                }
            }

            if (installed == 0) return;

            // 可见内存 = GlobalMemoryStatusEx 的 ullTotalPhys
            var st = new SystemInfo.MEMORYSTATUSEX();
            st.dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf(st);
            if (!SystemInfo.GlobalMemoryStatusEx(ref st)) return;

            ulong visible = st.ullTotalPhys;
            if (installed > visible && installed - visible > 64UL * 1024 * 1024)   // <64 MB 视为舍入噪声
                _hardwareReservedGb = (installed - visible) / 1073741824.0;
        }

        private static void LoadPagefile()
        {
            // CommitLimit − 物理 = 页面文件可提供量（够了：不区分多个分页文件）
            var st = new SystemInfo.MEMORYSTATUSEX();
            st.dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf(st);
            if (!SystemInfo.GlobalMemoryStatusEx(ref st)) return;

            if (st.ullTotalPageFile > st.ullTotalPhys)
                _pagefileTotalGb = (st.ullTotalPageFile - st.ullTotalPhys) / 1073741824.0;
        }

        private static string FormatGb(ulong bytes)
        {
            double gb = bytes / 1073741824.0;
            return gb >= 10 ? gb.ToString("F0") : gb.ToString("F1");
        }
        // 页面文件已用：Commit−物理 只能算「超出物理的提交量」，不等于真实换页量。
        // 用 PDH 的 \Paging File(_Total)\% Usage（任务管理器同源），乘总容量即为已用。
        private static void InitPagefileCounter()
        {
            if (SystemInfo.PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _pdhQuery) != 0) { _pdhQuery = IntPtr.Zero; return; }
            if (SystemInfo.PdhAddEnglishCounterW(_pdhQuery,
                    @"\Paging File(_Total)\% Usage", IntPtr.Zero, out _pdhCounter) != 0)
            {
                SystemInfo.PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
            }
        }

        /// <summary>页面文件已用（GB）。没有页面文件或计数器不可用时返回 -1。</summary>
        public static double PagefileUsedGb()
        {
            EnsureLoaded();
            if (_pdhQuery == IntPtr.Zero || _pdhCounter == IntPtr.Zero || _pagefileTotalGb <= 0) return -1;
            if (SystemInfo.PdhCollectQueryData(_pdhQuery) != 0) return -1;
            if (SystemInfo.PdhGetFormattedCounterValue(_pdhCounter, SystemInfo.PDH_FMT_DOUBLE, out _, out var val) != 0)
                return -1;
            if (val.CStatus != 0) return -1;
            double pct = val.DoubleValue;
            if (pct < 0) return -1;
            return _pagefileTotalGb * pct / 100.0;
        }

        /// <summary>
        /// 由各条的 DeviceLocator 判断通道数。各厂商命名不同，这里只认三种常见形态：
        ///   Controller0-DIMM1 / Controller1-DIMM1  → controllerN
        ///   ChannelA-DIMM0 / ChannelB-DIMM0        → channel 字母
        ///   DIMM_A1 / DIMM_B1                      → DIMM 后的字母
        ///   DIMM 1 / DIMM 2（戴尔等，无字母）        → 判不出
        /// 全部分到 1 个通道 → 单通道；分到 2 个通道 → 双通道；有任何一条判不出 → 不标。
        /// </summary>
        private static string ChannelText(List<string> locators)
        {
            if (locators == null || locators.Count == 0) return "";
            var keys = new List<string>();
            foreach (var raw in locators)
            {
                string k = ChannelKey(raw);
                if (k == null) return "";       // 有一条判不出，整体不标
                if (!keys.Contains(k)) keys.Add(k);
            }

            if (keys.Count == 1) return " · 单通道";
            if (keys.Count == 2) return " · 双通道";
            return "";                          // 更多通道（如 4 通道平台）不标，避免误读
        }

        private static string ChannelKey(string locator)
        {
            if (string.IsNullOrEmpty(locator)) return null;
            string s = locator.ToUpperInvariant();

            int ci = s.IndexOf("CONTROLLER");
            if (ci >= 0)
            {
                int p = ci + "CONTROLLER".Length;
                int start = p;
                while (p < s.Length && (char.IsDigit(s[p]) || s[p] == ' ')) p++;
                if (p > start) return "C" + s.Substring(start, p - start).Trim();
                return null;
            }

            int chi = s.IndexOf("CHANNEL");
            if (chi >= 0)
            {
                int p = chi + "CHANNEL".Length;
                while (p < s.Length && (s[p] == ' ' || s[p] == '_' || s[p] == '-')) p++;
                if (p < s.Length && s[p] >= 'A' && s[p] <= 'Z') return "A" + s[p];
                return null;
            }

            // DIMM_A1 / DIMM-B1 这类：取 DIMM 之后的第一个字母
            int di = s.IndexOf("DIMM");
            if (di >= 0)
            {
                int p = di + 4;
                while (p < s.Length && (s[p] == ' ' || s[p] == '_' || s[p] == '-')) p++;
                if (p < s.Length && s[p] >= 'A' && s[p] <= 'Z') return "D" + s[p];
                return null;                    // "DIMM 1" 这种只有数字 → 判不出
            }

            return null;
        }
    }
}
