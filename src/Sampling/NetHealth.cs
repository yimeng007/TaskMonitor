// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;

namespace task_monitor
{
    /// <summary>
    /// 网络健康指标（全部用户态接口、无出网）：
    ///   · IP 层丢包/错误：iphlpapi.GetIpStatisticsEx(AF_INET) → MIB_IPSTATS
    ///   · TCP 连接数（v4+v6，含监听）：iphlpapi.GetExtendedTcpTable(TCP_TABLE_OWNER_PID_ALL)
    ///   · 网关/DNS：WMI Win32_NetworkAdapterConfiguration（缓存 5 分钟）
    ///
    /// 官方文档要点：
    ///   · GetIpStatisticsEx 成功返回 NO_ERROR(0)；MIB_IPSTATS 字段顺序按下述结构体；
    ///   · GetExtendedTcpTable：pTable=NULL 首次调用返回 ERROR_INSUFFICIENT_BUFFER(122) 并写入所需字节数，
    ///     按该大小分配缓冲后二次调用；返回的表首 DWORD 为 dwNumEntries；AF_INET=2 / AF_INET6=23；
    ///   · Win32_NetworkAdapterConfiguration：IPEnabled / DefaultIPGateway / DNSServerSearchOrder。
    /// </summary>
    internal static class NetHealth
    {
        private const uint NO_ERROR = 0;
        private const uint ERROR_INSUFFICIENT_BUFFER = 122;
        private const uint AF_INET = 2;
        private const uint AF_INET6 = 23;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;

        // ---------- IP 统计（丢包 / 错误）----------

        // 文档 MIB_IPSTATS（ipmib.h / iphlpapi.h）：23 个 ULONG，顺序固定。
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

        /// <summary>累计丢包与错误（自开机，仅 IPv4）。读不到返回 false。</summary>
        public static bool TryReadIpStats(out long discards, out long errors)
        {
            discards = 0;
            errors = 0;
            try
            {
                if (GetIpStatisticsEx(out MIB_IPSTATS s, AF_INET) != NO_ERROR) return false;
                discards = s.dwInDiscards + s.dwOutDiscards;
                errors = s.dwInHdrErrors + s.dwInAddrErrors + s.dwOutNoRoutes;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ---------- TCP 连接数 ----------

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr pTcpTable, ref int pdwSize,
            [MarshalAs(UnmanagedType.Bool)] bool bOrder,
            uint ulAf, int tableClass, uint reserved);

        private static readonly object _tcpSync = new object();
        private static int _tcpCached = -1;
        private static long _tcpAtTicks;   // DateTime.UtcNow.Ticks

        /// <summary>当前 TCP 连接数（IPv4 + IPv6，含监听）。读不到返回 -1。缓存 2 秒。</summary>
        public static int TcpConnectionCount()
        {
            lock (_tcpSync)
            {
                long now = DateTime.UtcNow.Ticks;
                if (_tcpAtTicks != 0 && now - _tcpAtTicks < TimeSpan.TicksPerSecond * 2) return _tcpCached;
                _tcpAtTicks = now;
                _tcpCached = CountTcpAll();
                return _tcpCached;
            }
        }

        // 两个族分别取：单个族失败返回 -1（区分「读不到」与「真的 0 条」）；
        // 无 IPv6 的机器 v6 失败时仍保留 v4 数字，两者都失败才整体 -1。
        private static int CountTcpAll()
        {
            int v4 = CountTcp(AF_INET);
            int v6 = CountTcp(AF_INET6);
            if (v4 < 0 && v6 < 0) return -1;
            if (v4 < 0) return v6;
            if (v6 < 0) return v4;
            return v4 + v6;
        }

        private static int CountTcp(uint family)
        {
            try
            {
                int size = 0;
                uint rc = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TCP_TABLE_OWNER_PID_ALL, 0);
                if ((rc != ERROR_INSUFFICIENT_BUFFER && rc != NO_ERROR) || size <= 0) return -1;

                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    rc = GetExtendedTcpTable(buf, ref size, false, family, TCP_TABLE_OWNER_PID_ALL, 0);
                    if (rc != NO_ERROR) return -1;
                    return Marshal.ReadInt32(buf);   // MIB_TCPTABLE_OWNER_PID.dwNumEntries
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            catch
            {
                return -1;
            }
        }

        // ---------- 网关 / DNS（WMI，缓存 5 分钟）----------

        private static volatile string _gateway = "";
        private static volatile string _dns = "";
        private static long _netCfgFetchedAtTicks;   // DateTime.UtcNow.Ticks；0 = 失效

        /// <summary>作废网关/DNS 缓存（用户点刷新、换网、适配器变化时调用）。</summary>
        public static void InvalidateGatewayCache()
        {
            Interlocked.Exchange(ref _netCfgFetchedAtTicks, 0);
        }

        public static void ReadGatewayAndDns(out string gateway, out string dns)
        {
            long now = DateTime.UtcNow.Ticks;
            long fetched = Interlocked.Read(ref _netCfgFetchedAtTicks);
            if (fetched == 0 || now - fetched > TimeSpan.TicksPerMinute * 5)
            {
                Interlocked.Exchange(ref _netCfgFetchedAtTicks, now);

                // 每轮用局部变量重新取（不再只写空值）；WMI 失败沿用上一轮的值，避免界面闪空。
                string gw = "";
                string dnsServers = "";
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
