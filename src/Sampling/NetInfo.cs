// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;

namespace task_monitor
{
    /// <summary>
    /// One point-in-time set of connection details for the Network detail panel's info band
    /// (between the chart and the process list). Published by <see cref="NetInfoSampler"/>
    /// as a whole-instance swap — instances are never mutated after publication, so a reader
    /// on any thread always sees a consistent set. Strings are display-ready; null / -1
    /// means "unknown" and the panel shows "—".
    /// </summary>
    internal sealed class NetInfo
    {
        public static readonly NetInfo Empty = new NetInfo();

        public string ConnectionType;   // "WLAN" / "有线" / an enum name (Ppp…) / null = 未连接
        public string Ssid;             // Wi-Fi only, else null
        public int WifiSignalQuality;   // 0–100（Wi-Fi 专属；0 = 无无线/未知）
        public string WifiStandard;     // e.g. "Wi-Fi 6 (802.11ax)" — Wi-Fi only
        public string WifiBand;         // "2.4 GHz" / "5 GHz" / "6 GHz" — Wi-Fi only
        public string WifiChannelWidth; // e.g. "80 MHz" — Wi-Fi only (6 GHz width: not parsed)
        public long LinkRxBps;          // negotiated receive link rate, bits/s (0 = unknown)
        public long LinkTxBps;          // negotiated transmit link rate, bits/s
        public string LocalIp;          // IPv4 preferred, global IPv6 when there's no IPv4
        public string PublicIp;         // external what-is-my-ip lookup; null until fetched
        public string PublicIpPrev;     // 上一次的出口 IP（变了才有值，用于「已切换」提示）
        public string GeoLabel;         // 「中国 山东 · 电信」这类地区+运营商（可为空）
        public DateTime PublicIpChangedAt;  // 上次发现变化的时刻（UTC）；默认值 = 从未变化
        public string PublicIpV6;       // same, over IPv6; null when no v6 connectivity
        public long GatewayRttMs = -1;  // ICMP RTT to the default gateway ("本地延迟")
        public long PublicRttMs = -1;   // ICMP RTT to the public probe ("公网延迟")
        // 本次探测失败、显示的是**上一次有效值**时为 true（UI 加 "~" 前缀提示"可能不是最新"）。
        // 以前一次超时就直接显示 "—"，延迟线看上去忽有忽无（2026-11-16 实测）。
        public bool GatewayRttStale;
        public bool PublicRttStale;
        // 延迟是**TCP 握手**量出来的（ICMP 被拦、从未成功过时才启用）→ UI 显示 "≈44 ms"，
        // 说明口径与 ICMP 不同（含握手开销，通常比 ping 略高几 ms）。
        public bool GatewayRttViaTcp;
        public bool PublicRttViaTcp;
        public string ProxyNote;        // 代理活动来源（隧道网卡名 / 「系统代理 host:port」）；null = 无。
                                        // 仅用于界面提示「经代理」——统计口径仍是物理网卡。
        /// <summary>
        /// 是否显示「换节点后可点刷新」的提示。**条件就是"经代理"**，不看档位 ——
        /// 按档位判断会出现「显示 → 节奏回到 15 秒档后消失 → 8 分钟后又出现」的闪烁
        /// （2026-11-17 实测），也才会出现「硬等十几分钟才看到」的错觉。
        /// </summary>
        public bool ShowRefreshHint;

        // Field-wise copy — PollOnce publishes an early partial snapshot, so the instance
        // it keeps filling must not be the published one (publication = never mutated).
        public NetInfo ShallowCopy() => (NetInfo)MemberwiseClone();
    }
}
