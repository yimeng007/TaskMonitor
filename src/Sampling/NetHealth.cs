// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Management;
using System.Runtime.InteropServices;

namespace task_monitor
{
    /// <summary>
    /// 网络"健康"指标（2026-11-24 加）：IP 层丢包/错误、TCP 连接数、网关/DNS。
    ///
    /// 这些是排查"网慢/掉线"的第一手信息：吞吐量正常但丢包在涨，说明链路有问题；
    /// 连接数暴涨常见于 P2P/挖矿/异常进程。
    /// 全部用户态接口（iphlpapi + WMI），无驱动、无出网。
    /// </summary>
    internal static class NetHealth
    {
        // ---------- IP 统计（丢包 / 错误）----------
        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_IPSTATS
        {
            public uint dwForwarding;
            public uint dwDefaultTTL;
            public uint dwInReceives;
            public uint dwInHdrErrors;
            public uint dwInAddrErrors;
            public uint dwForwDatagrams;
            public uint dwInUnknownProtos;
            public uint dwInDiscards;
            public uint dwInDelivers;
            public uint dwOutRequests;
            public uint dwRoutingDiscards;
            public uint dwOutDiscards;
            public uint dwOutNoRoutes;
            public uint dwReasmTimeout;
            public uint dwReasmReqds;
            public uint dwReasmOks;
            public uint dwReasmFails;
            public uint dwFragOks;
            public uint dwFragFails;
            public uint dwFragCreates;
            public uint dwNumIf;
            public uint dwNumAddr;
            public uint dwNumRoutes;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetIpStatisticsEx(out MIB_IPSTATS statistics, uint family);

        private const uint AF_INET = 2;

        /// <summary>累计丢包与错误（自开机）。读不到返回 false。</summary>
        public static bool TryReadIpStats(out long discards, out long errors)
        {
            discards = 0;
            errors = 0;
            try
            {
                if (GetIpStatisticsEx(out var s, AF_INET) != 0) return false;
                discards = s.dwInDiscards + s.dwOutDiscards;
                errors = s.dwInHdrErrors + s.dwInAddrErrors + s.dwOutNoRoutes;
                return true;
            }
            catch { return false; }
        }

        // ---------- TCP 连接数 ----------
        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize,
            bool bOrder, uint ulAf, int tableClass, uint reserved);

        private const int TCP_TABLE_OWNER_PID_ALL = 5;
        private const uint AF_INET6 = 23;

        /// <summary>当前 TCP 连接数（IPv4 + IPv6，含监听）。读不到返回 -1。</summary>
        private static int _tcpCached = -1;
        private static DateTime _tcpAt = DateTime.MinValue;

        public static int TcpConnectionCount()
        {
            // B5（评审）：枚举 v4+v6 两张全表在 1 Hz 下不算贵，但没必要 —— 缓存 2 秒；
            // 界面上这个数字只是"量级"参考。
            if ((DateTime.UtcNow - _tcpAt).TotalSeconds < 2) return _tcpCached;
            _tcpAt = DateTime.UtcNow;
            _tcpCached = CountTcpAll();
            return _tcpCached;
        }

        private static int CountTcpAll()
        {
            // 两个族分别取：CountTcp 失败返回 -1（而不是 0），
            // 这样界面能区分「读不到」(`—`) 与「真的 0 条」。
            // 但**不能「任一失败就整体 -1」**：无 IPv6 的机器上 v6 查询会失败，
            // 那样会把 v4 的正常数字也丢掉。规则是「哪个族能读就用哪个」，
            // 两族都失败才算整体失败。
            int v4 = CountTcp(AF_INET);
            int v6 = CountTcp(AF_INET6);
            if (v4 < 0 && v6 < 0) return -1;      // 两族都失败 → 真的读不到
            if (v4 < 0) return v6;                // 只有 v6 可读（无 IPv4 的极端）
            if (v6 < 0) return v4;                // 只有 v4 可读（无 IPv6 的机器，常见）
            return v4 + v6;
        }

        private static int CountTcp(uint family)
        {
            try
            {
                int size = 0;
                GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TCP_TABLE_OWNER_PID_ALL, 0);
                if (size <= 0) return -1;                // 失败：拿不到所需缓冲区大小
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (GetExtendedTcpTable(buf, ref size, false, family, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
                        return -1;                       // 失败：真正的调用没成功
                    return Marshal.ReadInt32(buf);       // 首字段就是 dwNumEntries
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch { return -1; }                         // 失败：分配/封送异常
        }

        // ---------- 网关 / DNS（WMI，缓存 5 分钟）----------
        private static string _gateway = "";
        private static string _dns = "";
        private static DateTime _netCfgAt = DateTime.MinValue;

        /// <summary>作废网关/DNS 缓存 —— 用户点"刷新"时调用，不必等 300 秒。</summary>
        public static void InvalidateGatewayCache() => _netCfgAt = DateTime.MinValue;

        public static void ReadGatewayAndDns(out string gateway, out string dns)
        {
            if ((DateTime.UtcNow - _netCfgAt).TotalSeconds > 300)
            {
                _netCfgAt = DateTime.UtcNow;
                // 原来只在"值为空"时才写，换网后永远停在旧网关。
                // 改为：每轮用局部变量重新取，取到就覆盖；WMI 失败则沿用上一轮的值。
                string gw = "", dnsServers = "";
                try
                {
                    using (var q = new ManagementObjectSearcher(
                               "SELECT DefaultIPGateway, DNSServerSearchOrder, IPEnabled FROM Win32_NetworkAdapterConfiguration"))
                    {
                        foreach (ManagementObject mo in q.Get())
                        {
                            using (mo)
                            {
                                if (!(mo["IPEnabled"] is bool on) || !on) continue;

                                if (gw.Length == 0 && mo["DefaultIPGateway"] is string[] gateways && gateways.Length > 0)
                                    gw = gateways[0];
                                if (dnsServers.Length == 0 && mo["DNSServerSearchOrder"] is string[] servers && servers.Length > 0)
                                    dnsServers = servers[0];

                                if (gw.Length > 0 && dnsServers.Length > 0) break;
                            }
                        }
                    }
                }
                catch
                {
                    // WMI 不可用 → 沿用上一轮的值（不清空，避免界面闪成空）
                    gw = _gateway;
                    dnsServers = _dns;
                }

                _gateway = gw;
                _dns = dnsServers;
            }
            gateway = _gateway;
            dns = _dns;
        }
    }
}
