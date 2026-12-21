// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Documents;
using System.Windows.Threading;
using System.Threading;
using iNKORE.UI.WPF.Modern.Common.IconKeys;


namespace task_monitor
{
    /// <summary>连接信息带文本/提示格式化（连接类型、Wi-Fi 标准/频段/链路速率、延迟文本）。</summary>
    public partial class NetDetailView : UserControl, IDetailView
    {
        // ---------- Connection info band ----------

        // 连接 cell: the type with the SSID in parens — "WLAN (ExampleSSID)" /
        // "有线" / "未连接".
        // 检测到隧道网卡（VPN / 代理 TUN）时追加「经代理」：统计口径仍是物理网卡，
        // 数字里含代理的加密开销，与运营商账单对不上时这是第一嫌疑人 —— 先告知，少一轮排查。
        // 没开代理就一个字都不加，不做常驻提示。
        private static string BuildConnText(NetInfo info)
        {
            if (string.IsNullOrEmpty(info.ConnectionType)) return "未连接";
            string core = string.IsNullOrEmpty(info.Ssid)
                ? info.ConnectionType
                : $"{info.ConnectionType} ({info.Ssid})";
            return string.IsNullOrEmpty(info.ProxyNote) ? core : core + " · 经代理";
        }

        // 悬挂在「连接」格上的完整解释：只在有隧道网卡时补充，否则沿用原有文案。
        /// <summary>
        /// 「连接」格的悬停提示：**每项一行**（原来拼成一段，长到看不清）。
        /// 顺序：连接 / 代理 / 网卡 / 名称读不到的原因。
        /// </summary>
        private static string BuildConnTip(NetInfo info, string connText, string adapterName)
        {
            var lines = new System.Collections.Generic.List<string> { connText };

            if (!string.IsNullOrEmpty(info.ProxyNote))
            {
                // ProxyNote 可能自带「系统代理」前缀，别再加一次（界面上出现过
                // "系统代理 系统代理 127.0.0.1:17600"）。
                bool hasPrefix = info.ProxyNote.StartsWith("系统代理", StringComparison.Ordinal);
                bool tun = !hasPrefix;
                string note = hasPrefix
                    ? info.ProxyNote
                    : (tun ? "隧道网卡 " : "系统代理 ") + info.ProxyNote;
                lines.Add("代理：" + note + "（流量统计的是物理网卡）");
            }

            if (!string.IsNullOrEmpty(adapterName)) lines.Add("网卡：" + adapterName);

            bool wifiNoName = string.IsNullOrEmpty(info.Ssid) && info.ConnectionType != null
                              && info.ConnectionType.IndexOf("WLAN", StringComparison.OrdinalIgnoreCase) >= 0;
            if (wifiNoName)
                lines.Add("WiFi 名称读不到：Windows 位置服务没打开（设置 → 隐私和安全性 → 位置 → 打开「位置服务」）");

            return string.Join(Environment.NewLine, lines);
        }

        // A labeled cell (标签：值) whose value can be absent: absent → the whole cell
        // collapses — no hole, no "—". (The Wi-Fi-only cells collapsing is what gives
        // wired its compact band.)
        private static void SetCell(TextBlock cell, Run valueRun, string value)
        {
            bool has = !string.IsNullOrEmpty(value);
            valueRun.Text = has ? value : "";
            cell.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        }

        // 频段 cell: band and channel width share one phrase ("5 GHz · 80 MHz"); either
        // half may be unknown on its own (6 GHz width is not parsed, roam-edge BSS miss…).
        private static string BandAndWidth(NetInfo info)
        {
            if (string.IsNullOrEmpty(info.WifiBand)) return info.WifiChannelWidth;
            return string.IsNullOrEmpty(info.WifiChannelWidth)
                ? info.WifiBand
                : info.WifiBand + " · " + info.WifiChannelWidth;
        }

        // Negotiated link rate in bits/s (NOT bytes — NetRateFormatter doesn't apply).

        /// <summary>「标准」悬停提示：给这一代 Wi-Fi 的协议名与一句话说明。</summary>
        private static string BuildStdTip(string standard)
        {
            if (string.IsNullOrEmpty(standard))
                return "Wi-Fi 协议标准（Wi-Fi 4 / 5 / 6 / 6E / 7）"
                     + Environment.NewLine + "由驱动上报；未连接无线时不显示";
            if (standard.IndexOf("be", StringComparison.OrdinalIgnoreCase) >= 0)
                return standard + Environment.NewLine + "802.11be：2.4 / 5 / 6 GHz，理论最高约 46 Gbps";
            if (standard.IndexOf("6E", StringComparison.OrdinalIgnoreCase) >= 0)
                return standard + Environment.NewLine + "802.11ax 的 6 GHz 版本：信道干净、干扰少";
            if (standard.IndexOf("Wi-Fi 6", StringComparison.OrdinalIgnoreCase) >= 0)
                return standard + Environment.NewLine + "802.11ax：2.4 / 5 GHz，理论最高约 9.6 Gbps";
            if (standard.IndexOf("Wi-Fi 5", StringComparison.OrdinalIgnoreCase) >= 0)
                return standard + Environment.NewLine + "802.11ac：仅 5 GHz，理论最高约 3.5 Gbps";
            if (standard.IndexOf("Wi-Fi 4", StringComparison.OrdinalIgnoreCase) >= 0)
                return standard + Environment.NewLine
                     + "802.11n：2.4 / 5 GHz，理论最高 600 Mbps" + Environment.NewLine
                     + "目前仍在用的最低一档；再早的 802.11a / b / g 已少见";
            return standard + Environment.NewLine + "较早的无线标准（802.11a / b / g 等），带宽通常较低";
        }


        // Rx/Tx shown as one number when they match (the common case), else 接收/发送.
        /// <summary>「链路」悬停提示：只给链路规格的数值本身（实时流量在右上角 ↑↓，这里不重复）。</summary>
        private static string BuildLinkTip(NetInfo info, SystemSnapshot s)
        {
            string link = FormatLinkRate(info.LinkRxBps, info.LinkTxBps);
            // 数字与单位随每次采样刷新（1352 Mbps ↔ 1.2 Gbps 会跟着变）。
            return string.IsNullOrEmpty(link)
                ? "链路速率：读不到（驱动未上报）"
                : "链路速率：" + link + "（网卡协商值）";
        }

        /// <summary>「频段」悬停提示：给"格子的完整原文（不截断）+ 一句说明"，
        /// 不再逐项重复标签（2026-12-01 实测）。</summary>
        private static string BuildBandTip(NetInfo info, SystemSnapshot s)
        {
            string full = BandAndWidth(info);
            if (info.WifiSignalQuality > 0)
            {
                string lvl = SignalLevelText(info.WifiSignalQuality);
                full = string.IsNullOrEmpty(full)
                    ? "信号 " + lvl + "（" + info.WifiSignalQuality + "%）"
                    : full + " · 信号 " + lvl + "（" + info.WifiSignalQuality + "%）";
            }
            if (string.IsNullOrEmpty(full)) full = "未连接无线网络";
            return full + Environment.NewLine
                 + "2.4 GHz 穿墙好、速率低；5 / 6 GHz 速率高、穿墙差";
        }

        /// <summary>信号三档：≥70 强 / 40~69 中 / &lt;40 弱（驱动上报的 0–100）。</summary>
        private static string SignalLevelText(int quality)
            => quality >= 70 ? "强" : quality >= 40 ? "中" : "弱";

        private static string FormatLinkRate(long rxBps, long txBps)
        {
            if (rxBps <= 0 && txBps <= 0) return null;
            if (rxBps == txBps) return FormatBitsPerSec(rxBps);
            // 2026-12-01：驱动常只报一侧（另一侧为 0），原来会显示 "2147 Gbps/0 bps"。
            // 链路速率通常对称，只显示有值的那一侧。
            if (rxBps <= 0) return FormatBitsPerSec(txBps);
            if (txBps <= 0) return FormatBitsPerSec(rxBps);
            return FormatBitsPerSec(rxBps) + "/" + FormatBitsPerSec(txBps);
        }

        private static string FormatBitsPerSec(long bps)
        {
            if (bps >= 1_000_000_000L) return (bps / 1e9).ToString("0.##") + " Gbps";   // 1 / 2.5 Gbps
            if (bps >= 1_000_000L) return (bps / 1e6).ToString("0.#") + " Mbps";        // 866.7 / 1201 Mbps
            if (bps >= 1_000L) return (bps / 1e3).ToString("0") + " Kbps";
            return bps + " bps";
        }

        /// <summary>延迟文本：无前缀 = ICMP 实测；~ = 沿用上次值；≈ = ICMP 被拦、用 TCP 443 量的。</summary>
        private static string FormatRtt(long ms, bool stale = false, bool viaTcp = false)
        {
            if (ms < 0) return "—";
            string v = ms == 0 ? "<1 ms" : ms + " ms";
            if (viaTcp) return "≈" + v;
            return stale ? "~" + v : v;
        }
    }
}
