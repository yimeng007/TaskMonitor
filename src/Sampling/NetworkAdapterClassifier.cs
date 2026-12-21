// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Net.NetworkInformation;

namespace task_monitor
{
    /// <summary>
    /// 网卡分类 + 安全枚举（从 NetSampler 抽出）。
    /// 官方文档：NetworkInterface.GetAllNetworkInterfaces() 在 Windows 调用失败时抛
    /// NetworkInformationException；统一在此捕获，失败返回 false（调用方跳过本拍/保留旧值），
    /// 避免一次枚举失败冒到采样循环重建整个 SystemSampler。
    /// </summary>
    internal static class NetworkAdapterClassifier
    {
        // 虚拟/环回/隧道类网卡识别词（Description 优先、Name 兜底：有些虚拟网卡只有 Name 带特征词）。
        private static readonly string[] VirtualKeywords =
        {
            "vmware", "virtualbox", "vbox",
            "hyper-v", "vethernet", "wsl", "docker",
            "tunnel", "teredo", "isatap", "6to4",
            "loopback", "pseudo", "tap", "virtual", "vpn",
            "环回", "隧道", "虚拟",
        };

        // 隧道/代理网卡（VPN / 代理 TUN / WireGuard…）：用于「告知用户经代理」+ 一并算虚拟。
        // 比 VirtualKeywords 窄：Hyper-V / WSL / Docker 不算代理。
        private static readonly string[] TunnelKeywords =
        {
            "tap-", "tun", "wintun", "wireguard", "openvpn", "vpn", "clash", "mihomo", "meta",
            "sing-box", "singbox", "tailscale", "zerotier", "代理", "隧道",
        };

        internal static bool LooksLikeTunnel(NetworkInterface nic)
        {
            string desc = nic.Description ?? string.Empty;
            string name = nic.Name ?? string.Empty;
            foreach (string kw in TunnelKeywords)
            {
                if (desc.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        internal static bool IsVirtualAdapter(NetworkInterface nic)
        {
            if (LooksLikeTunnel(nic)) return true;

            string desc = nic.Description ?? string.Empty;
            string name = nic.Name ?? string.Empty;
            foreach (string kw in VirtualKeywords)
            {
                if (desc.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        /// <summary>
        /// 安全枚举全部网卡。失败返回 false（adapters = null），不抛异常。
        /// 文档：NetworkInterface.GetAllNetworkInterfaces() 可抛 NetworkInformationException。
        /// </summary>
        internal static bool TryGetAllAdapters(out NetworkInterface[] adapters)
        {
            try
            {
                adapters = NetworkInterface.GetAllNetworkInterfaces();
                if (adapters == null) adapters = new NetworkInterface[0];
                return true;
            }
            catch (NetworkInformationException ex)
            {
                Logger.WarnOnce("net-enum-fail", "枚举网络接口失败（NetworkInformationException），本拍跳过", ex);
                adapters = null;
                return false;
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("net-enum-fail", "枚举网络接口失败，本拍跳过", ex);
                adapters = null;
                return false;
            }
        }
    }
}
