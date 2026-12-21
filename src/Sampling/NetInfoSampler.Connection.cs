// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;

namespace task_monitor
{
    /// <summary>连接信息与 Wi-Fi 详情：连接类型/链路速率、本机 IP/网关（FillConnection/FillAddresses）、
    /// Wi-Fi 详情缓存与按需 wlanapi 查询（TryRefreshWifiCache/TryQueryWifiLive）。</summary>
    internal sealed partial class NetInfoSampler
    {
        // Connection type + negotiated link rate (+ SSID/standard/band/width for Wi-Fi).
        // Never calls wlanapi — Wi-Fi details come from the on-demand cache filled by
        // TryRefreshWifiCache. No cache yet (panel never opened, or adapter switched) → the
        // Wi-Fi cells stay blank; ConnectionType and the generic fields still populate.
        private void FillConnection(NetworkInterface nic, NetInfo info)
        {
            bool isWifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            // The managed enum spells the wired family *Ethernet* (Ethernet, FastEthernetT,
            // GigabitEthernet…); anything else (Ppp…) shows its enum name.
            info.ConnectionType = isWifi ? "WLAN"
                : nic.NetworkInterfaceType.ToString().IndexOf("Ethernet", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "有线"
                    : nic.NetworkInterfaceType.ToString();

            if (isWifi && TryApplyWifiCache(nic, info)) return;

            // Wired / Wi-Fi with no usable cache: the NIC's negotiated link speed, same value
            // for both directions.
            try { info.LinkRxBps = info.LinkTxBps = nic.Speed; }
            catch { /* leave 0 — the band omits the rate */ }
        }

        // Copy the cached Wi-Fi details into NetInfo. Match key is adapter Id ONLY — not the
        // timeout: a pinned Network panel keeps showing the values it opened with until the
        // adapter actually changes (the timeout governs only whether the NEXT open re-queries).
        // Returning false leaves the Wi-Fi cells blank and falls back to nic.Speed.
        private bool TryApplyWifiCache(NetworkInterface nic, NetInfo info)
        {
            var cache = _wifiCache;
            if (cache == null || cache.AdapterId != nic.Id) return false;
            var wifi = cache.Info;
            info.Ssid = wifi.Ssid;
            info.WifiStandard = PhyTypeToString(wifi.PhyType);
            info.WifiBand = BandToString(wifi.CenterFreqKhz);
            info.WifiSignalQuality = wifi.SignalQuality;
            info.WifiChannelWidth = wifi.ChannelWidthMHz > 0
                ? wifi.EightyPlusEighty ? "80+80 MHz" : wifi.ChannelWidthMHz + " MHz"
                : null;
            // 2026-12-01（实测）：wlanapi 的 ulRxRate/ulTxRate
            // 有些驱动填 0 —— 直接覆盖会把 nic.Speed（协商链路速率）抹成 0。为 0 时不覆盖。
            // 2026-12-01：某些驱动在 ulRxRate/ulTxRate 里填的是脏数据（实测出现过
            // 2147 Gbps、0 bps 这种组合）。超过 100 Gbps 或与网卡协商值差 10 倍以上 → 丢弃，
            // 让下面退回 nic.Speed。物理上单条链路的协商速率不可能超过这个量级。
            const long MaxSaneBps = 100_000_000_000L;   // 100 Gbps
            long nicSpeed = 0;
            try { nicSpeed = nic.Speed; } catch { /* 无线信息暂时不可用 */ }
            bool Sane(long bps) => bps > 0 && bps <= MaxSaneBps
                                   && (nicSpeed <= 0 || bps >= nicSpeed / 10 && bps <= nicSpeed * 10);

            if (wifi.RxRateKbps > 0 && Sane(wifi.RxRateKbps * 1000L))
                info.LinkRxBps = wifi.RxRateKbps * 1000L;
            if (wifi.TxRateKbps > 0 && Sane(wifi.TxRateKbps * 1000L))
                info.LinkTxBps = wifi.TxRateKbps * 1000L;
            // 2026-12-01：有些驱动把 ulRxRate/ulTxRate 填 0，而这条路径在调用方是**提前 return**，
            // 后面的 nic.Speed 兜底根本跑不到 → 界面一直「—」。这里自己兜一次。
            if (info.LinkRxBps <= 0 && info.LinkTxBps <= 0)
            {
                try { info.LinkRxBps = info.LinkTxBps = nic.Speed; }
                catch { /* 无线信息暂不可用 */ }
            }
            return true;
        }

        // 2026-12-14：force=true 用于网络变化（切 WiFi/重连）：同一 adapter Id 也强制重查 wlanapi，
        // 否则 60s 内命中旧缓存会一直显示旧 SSID。
        private void TryRefreshWifiCache(NetworkInterface nic, bool force = false)
        {
            if (nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) return;

            long nowMs = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
            if (!force && _wifiCache != null
                && _wifiCache.AdapterId == nic.Id
                && nowMs - _wifiCache.RefreshedAtMs <= WifiCacheTimeoutMs)
            {
                // 隐私自证（2026-11-28）：每次"面板打开请求 WiFi 详情"都留一行；
                // 命中缓存时不碰 wlanapi —— 用户可据此核对"程序什么时候查过 WiFi"。
                Logger.Debug(Logger.LogChannel.Net, $"[WiFi] 请求详情 adapter={nic.Id} 命中缓存（未调用 wlanapi）");
                return;   // still fresh — reuse, no wlanapi call
            }
            if (force)
                Logger.Debug(Logger.LogChannel.Net, $"[WiFi] 网络变化 → 强制重查 wlanapi（位置敏感） adapter={nic.Id}");
            else
                Logger.Debug(Logger.LogChannel.Net, $"[WiFi] 请求详情 adapter={nic.Id} 缓存未命中 → 调用 wlanapi（位置敏感）");

            bool wifiOk = TryQueryWifiLive(nic, out WlanInterop.WlanConnectionInfo fresh);
            // 2026-11-30：原来查询失败是静默的，SSID 为空时无从查 —— 成功/失败各记一行。
            if (wifiOk && fresh != null)
                Logger.Debug(Logger.LogChannel.Net,
                    "[WiFi] 查询成功 ssid=" + (string.IsNullOrEmpty(fresh.Ssid) ? "<空>" : fresh.Ssid)
                    + " 中心频率=" + fresh.CenterFreqKhz + "kHz 带宽=" + fresh.ChannelWidthMHz + "MHz"
                    + " 信号=" + fresh.SignalQuality + " PHY=" + fresh.PhyType);
            else
            {
                uint rc = WlanInterop.LastErrorCode;
                string why = rc == 5
                    ? "拒绝访问：Windows 位置服务已关闭（设置 → 隐私和安全性 → 位置 → 打开「位置服务」）"
                    : rc == 1168 ? "找不到该无线接口"
                    : rc == 0 ? "接口未处于已连接状态"
                    : "win32 错误 " + rc;
                Logger.Debug(Logger.LogChannel.Net, "[WiFi] 查询失败——" + why + "；SSID 显示为空");
                // 网络变化触发的重查恰逢切换瞬间（接口未连接）是常态，不升级成 WARN。
                if (!(force && rc == 0)) Logger.WarnOnce("wifi-ssid-unavailable", "无线名称（SSID）读不到：" + why);
            }

            if (wifiOk && fresh != null)
            {
                _wifiCache = new WifiCache
                {
                    AdapterId = nic.Id,
                    Info = fresh,
                    RefreshedAtMs = nowMs,
                };
            }
            // On failure leave the previous cache (possibly null); the next open retries.
        }

        // Local IP (IPv4 preferred, global IPv6 when there's no IPv4) + the default gateway.
        // 本机 IP（IPv4 优先，无 IPv4 时用全局 IPv6）与默认网关（供延迟探测）。
        // 文档（.NET Framework 4.8）：GetIPProperties() 返回创建网卡数组时的快照、不动态更新
        // （调用方在 NetworkAddressChanged / 上抛新实例后再取）；GatewayAddresses 仅 IPv4 网关。
        // 地址过滤与 PhysicalNetwork 统一走 NetworkAddressUtil（排除 0.0.0.0 / APIPA 169.254 / IPv6 链路本地与站点本地）。
        // hasGlobalV6：是否存在可用全局 IPv6 单播地址（决定是否查公网 IPv6）。
        private static IPAddress FillAddresses(NetworkInterface nic, NetInfo info, out bool hasGlobalV6)
        {
            IPAddress gateway = null;
            hasGlobalV6 = false;
            try
            {
                IPInterfaceProperties props = nic.GetIPProperties();
                string v4 = null, v6 = null;
                foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                {
                    IPAddress addr = ua.Address;
                    if (!NetworkAddressUtil.IsUsableUnicast(addr)) continue;
                    if (addr.AddressFamily == AddressFamily.InterNetwork) v4 ??= addr.ToString();
                    else
                    {
                        v6 ??= addr.ToString();
                        hasGlobalV6 = true;
                    }
                }
                info.LocalIp = v4 ?? v6;

                foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                {
                    if (gw.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        gateway = gw.Address;
                        break;
                    }
                }
            }
            catch { /* a vanishing NIC can throw mid-query — leave everything unknown */ }
            return gateway;
        }

        // One-shot Wi-Fi query: open the client, read the connection, close the client — all
        // wlanapi calls confined here, the handle Zero again before return (finally). Called
        // only from TryRefreshWifiCache: when a Network panel opened (cache stale) or when a
        // network change forced a re-query after the panel had been opened. Never throws; a
        // failure (wlansvc restarting, service stopped, Server Core) returns false and leaves
        // the previous cache for the next open to retry.
        private bool TryQueryWifiLive(NetworkInterface nic, out WlanInterop.WlanConnectionInfo wifi)
        {
            wifi = null;
            if (_wlanUnavailable || !Guid.TryParse(nic.Id, out Guid guid)) return false;

            try
            {
                EnsureWlanHandle();
                if (_wlan == IntPtr.Zero) return false;
                return WlanInterop.TryQueryConnection(_wlan, guid, out wifi);
            }
            catch (DllNotFoundException) { _wlanUnavailable = true; return false; }
            catch (EntryPointNotFoundException) { _wlanUnavailable = true; return false; }
            finally
            {
                // Always close: _wlan must be Zero between poll cycles so the idle path touches
                // no wlanapi at all. (A stale-handle retry no longer applies — every call opens
                // a fresh handle, so there is nothing to go stale.)
                CloseWlanHandle();
            }
        }

        private void EnsureWlanHandle()
        {
            if (_wlan != IntPtr.Zero || _wlanUnavailable) return;
            try
            {
                if (WlanInterop.WlanOpenHandle(WlanInterop.ClientVersion, IntPtr.Zero,
                        out _, out IntPtr h) != WlanInterop.ERROR_SUCCESS)
                    h = IntPtr.Zero;   // e.g. the WLAN service is stopped — retry next cycle
                _wlan = h;
            }
            catch (DllNotFoundException) { _wlanUnavailable = true; }
            catch (EntryPointNotFoundException) { _wlanUnavailable = true; }
        }

        private void CloseWlanHandle()
        {
            if (_wlan == IntPtr.Zero) return;
            try { WlanInterop.WlanCloseHandle(_wlan, IntPtr.Zero); } catch { /* 无线信息暂时不可用 */ }
            _wlan = IntPtr.Zero;
        }
    }
}
