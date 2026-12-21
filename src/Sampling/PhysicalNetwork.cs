// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Net.NetworkInformation;

namespace task_monitor
{
    /// <summary>
    /// 物理链路是否在线：只看真正的物理网卡（排除 VMware/Hyper-V/代理 TUN/VPN 等虚拟网卡）。
    /// 官方文档：NetworkInterface.GetIsNetworkAvailable() 只要有任意网卡 Up 且非 loopback/tunnel
    /// 即返回 true（不排除 VMnet 这类虚拟以太网）→ 断 Wi-Fi 后仍「在线」（实测约 30 秒才回落）。
    /// 这里改为枚举物理网卡：Up、非 Loopback/Tunnel、非只收、非虚拟/隧道关键词、且有非 APIPA 有效单播地址。
    /// NetworkChange.NetworkAddressChanged / NetworkAvailabilityChanged 事件触发重扫（后台线程）；
    /// 扫描在锁内串行执行（每次现场读当前状态，避免并发乱序覆盖）；UI 只读 volatile IsUp。
    /// </summary>
    internal static class PhysicalNetwork
    {
        private static readonly object _scanLock = new object();
        private static volatile bool _up;

        static PhysicalNetwork()
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            bool initial;
            _up = TryScan(out initial) && initial;
        }

        /// <summary>当前是否有可用的物理网卡（Up 且拿到有效单播地址）。</summary>
        public static bool IsUp => _up;

        private static void OnNetworkChanged(object sender, EventArgs e)
        {
            lock (_scanLock)
            {
                if (!TryScan(out bool up)) return;   // 枚举失败（NetworkInformationException）：保留上次值
                bool changed = up != _up;
                _up = up;
                if (changed)
                    Logger.Debug(Logger.LogChannel.Net, $"[网络可用性] 物理链路 → {(up ? "在线" : "离线")}");
            }
        }

        // 返回 true = 扫描成功（up 为结果）；false = 枚举失败（调用方保留旧值）。
        private static bool TryScan(out bool up)
        {
            up = false;
            if (!NetworkAdapterClassifier.TryGetAllAdapters(out NetworkInterface[] adapters)) return false;

            foreach (NetworkInterface nic in adapters)
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                if (nic.IsReceiveOnly) continue;
                if (NetworkAdapterClassifier.IsVirtualAdapter(nic)) continue;
                if (!HasUsableAddress(nic)) continue;
                up = true;
                return true;
            }
            return true;
        }

        private static bool HasUsableAddress(NetworkInterface nic)
        {
            try
            {
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (NetworkAddressUtil.IsUsableUnicast(ua.Address)) return true;
                }
            }
            catch { /* 网卡消失/属性读取失败：视作无可用地址 */ }
            return false;
        }
    }
}
