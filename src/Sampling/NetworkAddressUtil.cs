// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System.Net;
using System.Net.Sockets;

namespace task_monitor
{
    /// <summary>
    /// 单播地址可用性判定（按 .NET Framework 4.8 文档的 IPAddress 成员）：
    /// AddressFamily / GetAddressBytes / IsIPv6LinkLocal / IsIPv6SiteLocal。
    /// 用于「物理链路在线」与「本机 IP」两处，保证口径一致（APIPA/链路本地不算有效地址）。
    /// </summary>
    internal static class NetworkAddressUtil
    {
        public static bool IsApipa(IPAddress addr)
        {
            if (addr == null || addr.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = addr.GetAddressBytes();
            return b[0] == 169 && b[1] == 254;
        }

        public static bool IsUsableUnicast(IPAddress addr)
        {
            if (addr == null) return false;
            if (addr.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = addr.GetAddressBytes();
                return b[0] != 0 && !(b[0] == 169 && b[1] == 254);
            }
            if (addr.AddressFamily == AddressFamily.InterNetworkV6)
                return !addr.IsIPv6LinkLocal && !addr.IsIPv6SiteLocal;
            return false;
        }
    }
}
