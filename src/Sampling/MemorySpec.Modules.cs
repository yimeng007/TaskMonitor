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
    /// MemorySpec · 内存条静态信息解析（partial）：Win32_PhysicalMemory 模块、
    /// Win32_PhysicalMemoryArray 槽位、SMBIOS 类型名、通道文案。
    ///
    /// 官方文档（Microsoft Learn）：
    ///   · Win32_PhysicalMemory：Capacity（字节，SMBIOS Type 17 Size/Extended Size）；
    ///     DeviceLocator（SMBIOS Type 17 Device Locator，主板/槽位标签，命名由厂商决定）；
    ///     SMBIOSMemoryType（SMBIOS Type 17 Memory_Type 原始值，Win10+；MemoryType 是旧 CIM
    ///     映射值，常见为 0，故用 SMBIOSMemoryType）；ConfiguredClockSpeed（MHz，未知 0；
    ///     Win10+）；Speed（SMBIOS Type 17 Speed；注意微软页把单位标成 nanoseconds，实际
    ///     SMBIOS 值与硬件/SMBIOS 一致按 MT/s 报，如 DDR5-5600 报 5600；故优先
    ///     ConfiguredClockSpeed，仅当其缺失时回退 Speed）。
    ///   · Win32_PhysicalMemoryArray：MemoryDevices（该内存阵列的物理槽位数）；Use 枚举
    ///     3 = System memory（4 = Video memory 等）。多阵列时只累加 Use=3 的系统内存阵列，
    ///     避免把显存等阵列槽位算进来；无 Use=3 时回退首个有效阵列。
    ///   · 行业来源：这些属性均映射 DMTF SMBIOS Type 16/17 表；模组 SPD（JEDEC）属 SMBus
    ///     侧信道，用户态无公开 Win32 API，故不读 SPD。
    /// </summary>
    internal static partial class MemorySpec
    {
        private sealed class ModuleInfo
        {
            public ulong Capacity;
            public int SmbiosType;
            public int SpeedMhz;
            public string Locator = "";
        }

        private static List<ModuleInfo> LoadModules()
        {
            var modules = new List<ModuleInfo>();
            using (var q = new ManagementObjectSearcher(
                       "SELECT Capacity, SMBIOSMemoryType, ConfiguredClockSpeed, Speed, DeviceLocator FROM Win32_PhysicalMemory"))
            {
                foreach (ManagementObject mo in q.Get())
                {
                    using (mo)
                    {
                        int configured = ToInt(mo["ConfiguredClockSpeed"]);
                        int rated = ToInt(mo["Speed"]);
                        string locator = mo["DeviceLocator"] as string;
                        modules.Add(new ModuleInfo
                        {
                            Capacity = ToUlong(mo["Capacity"]),
                            SmbiosType = ToInt(mo["SMBIOSMemoryType"]),
                            SpeedMhz = configured > 0 ? configured : rated,
                            Locator = string.IsNullOrWhiteSpace(locator) ? "" : locator.Trim(),
                        });
                    }
                }
            }
            return modules;
        }

        private static int LoadSlotCount()
        {
            int systemSlots = 0;
            int fallbackSlots = 0;
            using (var q = new ManagementObjectSearcher("SELECT MemoryDevices, Use FROM Win32_PhysicalMemoryArray"))
            {
                foreach (ManagementObject mo in q.Get())
                {
                    using (mo)
                    {
                        int devices = ToInt(mo["MemoryDevices"]);
                        if (devices <= 0) continue;
                        int use = ToInt(mo["Use"]);
                        if (fallbackSlots == 0) fallbackSlots = devices;
                        if (use == 3) systemSlots += devices;   // 3 = System memory
                    }
                }
            }
            return systemSlots > 0 ? systemSlots : fallbackSlots;
        }

        private static string BuildSpecText(List<ModuleInfo> modules, int slots)
        {
            if (modules == null || modules.Count == 0) return "";

            var caps = new List<ulong>(modules.Count);
            var locators = new List<string>(modules.Count);
            int typeCode = 0;
            int speed = 0;
            foreach (var m in modules)
            {
                if (m.Capacity > 0) caps.Add(m.Capacity);
                if (m.Locator.Length > 0) locators.Add(m.Locator);
                if (typeCode == 0 && m.SmbiosType > 0) typeCode = m.SmbiosType;
                if (m.SpeedMhz > speed) speed = m.SpeedMhz;
            }
            if (caps.Count == 0) return "";    // 虚拟机常见：读不到容量 → 整段不显示

            // 同容量才合并成 "2 × 8 GB"，否则逐条列出
            bool same = true;
            for (int i = 1; i < caps.Count; i++)
                if (caps[i] != caps[0]) { same = false; break; }

            string modulePart = same
                ? $"{caps.Count} × {FormatGb(caps[0])} GB"
                : string.Join(" + ", caps.ConvertAll(c => $"{FormatGb(c)} GB"));

            string typeName = MemoryTypeName(typeCode);
            string freqPart = speed > 0 ? $" {typeName}-{speed}" : (typeName.Length > 0 ? " " + typeName : "");
            string channelPart = ChannelText(locators, caps.Count);
            string slotPart = slots > 0 ? $" · {slots} 槽中插 {caps.Count}" : "";

            return $"{modulePart}{freqPart}{channelPart}{slotPart}";
        }

        private static int ToInt(object value)
        {
            if (value == null) return 0;
            try { return Convert.ToInt32(value); } catch { return 0; }
        }

        private static ulong ToUlong(object value)
        {
            if (value == null) return 0;
            try { return Convert.ToUInt64(value); } catch { return 0; }
        }

        private static string FormatGb(ulong bytes)
        {
            double gb = bytes / 1073741824.0;
            return gb >= 10 ? gb.ToString("F0") : gb.ToString("F1");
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

        /// <summary>
        /// 由各条的 DeviceLocator 判断通道数。DeviceLocator 命名由主板厂商决定，这里只认
        /// 三种常见形态：
        ///   Controller0-DIMM1 / Controller1-DIMM1  → controllerN
        ///   ChannelA-DIMM0 / ChannelB-DIMM0        → channel 字母
        ///   DIMM_A1 / DIMM_B1                      → DIMM 后的字母
        ///   DIMM 1 / DIMM 2（戴尔等，无字母）        → 判不出
        /// 全部分到 1 个通道 → 单通道；分到 2 个通道 → 双通道；有任何一条判不出或
        /// 有模块缺 locator（数量对不上）→ 不标，宁可不说也不说错。
        /// </summary>
        private static string ChannelText(List<string> locators, int moduleCount)
        {
            if (locators == null || locators.Count == 0 || moduleCount <= 0 || locators.Count != moduleCount)
                return "";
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
