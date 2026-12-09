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
    /// <summary>
    /// Network detail panel: a header with the live upload (↑) and download (↓) rates shown
    /// separately, a 60s bidirectional line chart (↑ upload above the centerline, ↓ download
    /// mirrored below, each in its own color and auto-scaled to its own peak, annotated at the
    /// edges), a connection-info band (type · SSID · standard · band · channel width · link
    /// rate; click-to-copy local/public IP + public IPv6, with a header eye toggle that masks
    /// both public IPs; local &amp; public latency — data from
    /// <see cref="NetInfoSampler"/>'s background thread), and a per-process list of each
    /// process's real-time upload/download rate (SRUM real-time API — same source as Task
    /// Manager's 网络 column, but up/down kept separate).
    /// Self-contained — owns its chart theming, the hover tooltip, and the icon cache. Created
    /// fresh per popup open; refreshed on every sampling tick by <see cref="DetailWindow"/>.
    /// </summary>
    public partial class NetDetailView : UserControl, IDetailView
    {
        // Current light/dark flag — GetUpColor picks a green that reads on the acrylic
        // tint; rewritten by ApplyTheme (IDetailView) on a live theme switch.
        private bool _dark;

        // Current sampling cadence (from each snapshot) — the "N 秒前" history tooltip
        // scales its tick offset by it (settings 采样间隔).
        private int _intervalMs = 1000;


        // Hover tooltip + the per-exe icon cache — shared implementations, see UI/Common. The
        // tip state lives in the host so the per-second Refresh can update a shown value
        // without waiting for the mouse to move (what re-fires MouseMove).
        private readonly ChartTipHost _tip = new ChartTipHost();
        private readonly ProcessIconCache _icons = ProcessIconCache.Shared;

        // Click-to-copy feedback: the just-copied IP button flashes "已复制" for a moment,
        // then the timer restores the address (kept in Tag).
        private DispatcherTimer _copiedTimer;
        private ContentControl _copiedButton;

        // Public-IP privacy mask (the eye toggle in the header): static, so the choice
        // survives the fresh view created per popup open. Applies to BOTH public buttons
        // (v4 + v6) — the shown text becomes dots; click-to-copy still copies the real
        // address (Tag always holds it).
        private static bool s_publicIpMasked;

        // Header slot the shell parks its pin toggle in (IDetailView).
        public ContentControl PinSlot => PinSlotHost;

        // 2026-11-29：三态行要"跟紧响应" —— 首开时公网 IP/延迟还没回来，
        // 不能一上来就写"网关不通"（看起来像卡住了），前 3 秒先给"正在检测…"。
        private readonly long _openedAtMs = System.Diagnostics.Stopwatch.GetTimestamp() * 1000
                                          / System.Diagnostics.Stopwatch.Frequency;

        // 点刷新后让状态行先显示"正在检测…"约 2.5 秒，
        // 再回到真实判定 —— 否则用户在"在线"状态下点刷新，界面毫无变化，会以为按钮没生效。
        private long _refreshRequestedAtMs = long.MinValue / 2;

        // 公网 IP 有值、但公网延迟连续多少拍没回来 —— 用来识破"IP 是 10 分钟前缓存、其实已经断网"。
        private int _pubRttMissStreak;

        public NetDetailView(bool dark)
        {
            InitializeComponent();

            ApplyTheme(dark);
            _tip.Attach(NetChart, NetChart.HitTest, HistoryTip, HistoryTipText, FormatTip);

            ProcessListTip.Attach(NetList, ProcessTip, ProcessTipDesc, ProcessTipPath);
            ProcessKillMenu.Attach(NetList);

            // 连接 spans both columns; keep its trim boundary just left of 速率's label.
            BandGrid.LayoutUpdated += (_, _) => UpdateConnTrimBoundary();

        
            // 全局跟随提示：把本页所有 ToolTip 换成贴鼠标的浮层（当前 Enabled=false，见 FollowTip）
            FollowTip.Enable(this);
        }

        // 连接 spans both columns, so without a cap it would ellipsize at the window edge,
        // UNDER the 速率 cell — and with a plain column cap it would ellipsize at the
        // mid-column split, wasting the indent's width. Instead the boundary tracks the
        // 速率 label's rendered x (right edge of the transparent indent) minus a small gap:
        // a long SSID only ellipsizes once it actually gets close to 速率. Runs every
        // layout pass; the MaxWidth guard breaks the layout-update loop (a set only
        // happens when the value really changed).
        private const double ConnRateGap = 8;
        private double? _indentWidth;   // width of the transparent indent text (font-fixed per session)

        private void UpdateConnTrimBoundary()
        {
            double rateLabelX = RateCell.TranslatePoint(new Point(0, 0), BandGrid).X
                              + (RateIndentRun.Text.Length > 0 ? IndentWidth : 0);
            double max = rateLabelX - ConnRateGap;
            if (max > 0 && Math.Abs(ConnCell.MaxWidth - max) > 0.01)
                ConnCell.MaxWidth = max;
        }

        // Width of the transparent indent text exactly as the 速率 cell renders it — same
        // string, same font. Must stay in sync with the "频段： " literal in Refresh.
        // (WidthIncludingTrailingWhitespace: the trailing space is the point.)
        private double IndentWidth
        {
            get
            {
                if (_indentWidth == null)
                {
                    var ft = new FormattedText("频段： ", CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        new Typeface(RateCell.FontFamily, RateCell.FontStyle,
                                     RateCell.FontWeight, RateCell.FontStretch),
                        RateCell.FontSize, Brushes.Black,
                        VisualTreeHelper.GetDpi(this).PixelsPerDip);
                    _indentWidth = ft.WidthIncludingTrailingWhitespace;
                }
                return _indentWidth.Value;
            }
        }

        /// <summary>「总量（ ↑ 上传　↓ 下载 ）」的统一写法，本月/今日共用；全零返回 "—"
        /// （写 "0 B" 容易被当成统计坏了）。别退回旧格式：空格用全角分隔、
        /// 数值内部用 NBSP，否则窄弹窗会折行并劈开数字。</summary>
        private static string FormatUsage(long total, long up, long down)
        {
            if (total <= 0) return "—";
            const string Gap = "\u3000";          // 段间用全角空格，肉眼可见
            bool gb = NetUsage.FixedGb;           // 设置页那个「固定按 GB 显示」开关
            return Nb(NetRateFormatter.FormatBytes(total, gb))
                   + "（ ↑ " + Nb(NetRateFormatter.FormatBytes(up, gb))
                   + Gap + "↓ " + Nb(NetRateFormatter.FormatBytes(down, gb))
                   + " ）";
        }

        /// <summary>把数值里的空格变成不换行空格，避免「658.41 / MB」被折成两行。</summary>
        private static string Nb(string s) => s?.Replace(' ', '\u00A0') ?? "";

        void IDetailView.Refresh(SystemSnapshot s)
        {
            _intervalMs = s.SampleIntervalMs;   // the history tooltip scales tick offsets by it
            // Top-right: up and down shown separately (↑ over ↓), default text color.
            NetUpLine.Text = "↑ " + NetRateFormatter.Format(s.NetUpBytesPerSec);
            NetDownLine.Text = "↓ " + NetRateFormatter.Format(s.NetDownBytesPerSec);

            // 本月 / 今日累计流量：NetUsage 在采样线程里累加，这里只读（Interlocked）。
            // 全零说明还没跑满一个 tick 或刚归零，显示 "—" 而不是 "0 B"，避免误以为统计坏了。
            // 两行各自受设置里的开关控制（**默认都关闭**；
            // 原注释写「默认都显示」，实际 NetUsage.ShowMonth / ShowToday 初值都是 false）。
            UsageCell.Visibility = NetUsage.ShowMonth ? Visibility.Visible : Visibility.Collapsed;
            TodayUsageCell.Visibility = NetUsage.ShowToday ? Visibility.Visible : Visibility.Collapsed;
            // 本月 / 今日 都关时，整块（含 9 + 6 的外边距）一起收掉 ——
            // 只收子项的话，那 15px 空白还在，网络页就会比其它四页多一截空隙（2026-11-23 统一间距时发现）。
            UsageStack.Visibility = (NetUsage.ShowMonth || NetUsage.ShowToday)
                ? Visibility.Visible : Visibility.Collapsed;
            if (NetUsage.ShowMonth)
                UsageValueRun.Text = FormatUsage(NetUsage.MonthTotalBytes, NetUsage.MonthUpBytes, NetUsage.MonthDownBytes);
            if (NetUsage.ShowToday)
                TodayUsageValueRun.Text = FormatUsage(NetUsage.TodayTotalBytes, NetUsage.TodayUpBytes, NetUsage.TodayDownBytes);

            // 往月历史：只列已经过去的月份（当月上面已经有了），最多 HistoryShownMonths = 12 条（原注释写 6 条）；不足一条就整行隐藏。
            RefreshMonthHistory();

            // 60-tick history, null-padded during warm-up (same shape as CPU/RAM history).
            const int HistoryCapacity = 60;
            NetChart.UpValues = PadHistory(s.NetUpHistory, HistoryCapacity);
            NetChart.DownValues = PadHistory(s.NetDownHistory, HistoryCapacity);

            // ---- connection info band (between chart and process list) ----
            var info = s.NetInfo ?? NetInfo.Empty;
            string connText = BuildConnText(info);
            ConnValueRun.Text = connText;
            SetCell(StdCell, StdValueRun, info.WifiStandard);
            // 标准格悬停：说明这一代是什么（保留 802.11n 这类协议名）。
            string stdTip = BuildStdTip(info.WifiStandard);
            if (!Equals(StdCell.ToolTip, stdTip)) StdCell.ToolTip = stdTip;
            string bandText = BandAndWidth(info);
            if (info.WifiSignalQuality > 0)
            {
                // 格子里给"强/中/弱"（驱动百分比口径不稳，具体数值放悬停）；
                // 省掉"信号"二字，否则 "5 GHz · 80 MHz · 信号 强" 会被截断。
                string lvl = SignalLevelText(info.WifiSignalQuality);
                bandText = string.IsNullOrEmpty(bandText) ? lvl : bandText + " · " + lvl;
            }
            SetCell(BandCell, BandValueRun, bandText);
            RateValueRun.Text = FormatLinkRate(info.LinkRxBps, info.LinkTxBps) ?? "—";
            // 悬停显示链路规格的数值本身（实时流量在右上角 ↑↓，这里不重复 —— 见 BuildLinkTip 的说明）。
            // 值变才重设，避免每秒重建字符串。
            string rateTip = BuildLinkTip(info, s);
            if (!Equals(RateCell.ToolTip, rateTip)) RateCell.ToolTip = rateTip;
            string bandTip = BuildBandTip(info, s);
            if (!Equals(BandCell.ToolTip, bandTip)) BandCell.ToolTip = bandTip;
            // The indent exists only to line 速率's label up with 频段's value below —
            // drop it when that cell is collapsed (wired), so 速率 sits flush at the
            // column start again. NOTE: the trailing space in "频段： " is significant —
            // the indent Run sits back-to-back with the 速率： Run (XAML would collapse
            // inter-Run whitespace into a rendered space that survives an emptied run),
            // so the indent text itself carries the space that follows 频段：'s label.
            RateIndentRun.Text = BandCell.Visibility == Visibility.Visible ? "频段： " : "";

            // 网络健康（2026-11-24）：丢包/错误累计、TCP 连接数、网关、DNS 长时间不关机时这些计数会到 6~10 位，直接 ToString 会把右列「错误」「网关」挤掉。 超过 5 位就折成「万 / 亿」，精确值放进 ToolTip（2026-11-25）
            DiscardValueRun.Text = s.NetStatsValid ? CountFormatter.Format(s.NetDiscards) : "—";
            ErrorValueRun.Text = s.NetStatsValid ? CountFormatter.Format(s.NetErrors) : "—";
            TcpValueText.Text = s.NetTcpConnections >= 0 ? CountFormatter.Format(s.NetTcpConnections) : "—";

            if (s.NetStatsValid)
            {
                DiscardValueRun.ToolTip = $"累计丢弃 {s.NetDiscards:N0} 个包";
                ErrorValueRun.ToolTip = $"累计错误 {s.NetErrors:N0} 个包";
            }
            if (s.NetTcpConnections >= 0)
                TcpValueText.ToolTip = $"当前 {s.NetTcpConnections:N0} 个连接";
            GatewayValueText.Text = string.IsNullOrEmpty(s.NetGateway) ? "—" : s.NetGateway;
            // 家用路由器兼任 DNS 时两者相同（常态）→ 写「同网关」，不同时照常显示。
            bool dnsSameAsGateway = !string.IsNullOrEmpty(s.NetDns)
                                  && string.Equals(s.NetDns, s.NetGateway, StringComparison.OrdinalIgnoreCase);
            DnsValueRun.Text = string.IsNullOrEmpty(s.NetDns) ? "—" : (dnsSameAsGateway ? "同网关" : s.NetDns);
            DnsValueRun.ToolTip = dnsSameAsGateway
                ? "DNS 就是网关（路由器兼做 DNS 转发）；想改进解析速度可自行指定公共 DNS"
                : null;
            // 悬停提示分段（2026-11-30 实测）：每项一行。
            ConnCell.ToolTip = BuildConnTip(info, connText, s.NetAdapterName);
            // LocalIp falls back to a global v6 address when the adapter has no v4 — the
            // label says which one it's showing (公网 IPv4 is always v4: its endpoints are).
            LocalIpLabel.Text = info.LocalIp?.IndexOf(':') >= 0 ? "本机 IPv6：" : "本机 IPv4：";
            SetIpButton(LocalIpButton, info.LocalIp);
            // 刚点过「立即重查」的 12 秒内，采样器可能先给一次空值（正在拉取）——
            // 此时**不要抹掉已显示的 IP**，否则用户看到的是「点了刷新 → 先消失 → 再出现」
            // （2026-11-16 实测）。窗口过后恢复正常（真的失效仍然会显示 —）。
            bool refreshing = DateTime.UtcNow < _ipRefreshGraceUntil;
            if (!(refreshing && string.IsNullOrEmpty(info.PublicIp) && PublicIpButton.Tag is string))
                SetIpButton(PublicIpButton, info.PublicIp);
            // 只要经代理就提示一次位置说明：换节点后点刷新可立即重查。
            // （不按档位显示 —— 那会导致"显示→消失→再现"的闪烁，见 NetInfo.ShowRefreshHint 注释。）
            string reach = ComputeReach(info);
            if (ReachStateText.Text != reach) ReachStateText.Text = reach;

            // 状态区三行：① 三态 ② WiFi 名称（读不到就整行隐藏，原因在「连接」悬停里）
            // ③ 代理提示（仅经代理时）。值不变不赋值，避免每秒重排。
            bool isWifi = info.ConnectionType != null
                          && info.ConnectionType.IndexOf("WLAN", StringComparison.OrdinalIgnoreCase) >= 0;

            string ssidLine = isWifi && !string.IsNullOrEmpty(info.Ssid) ? "WiFi：" + info.Ssid : null;
            if (ssidLine == null)
            {
                if (SsidText.Visibility != Visibility.Collapsed) SsidText.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (SsidText.Text != ssidLine) SsidText.Text = ssidLine;
                if (SsidText.Visibility != Visibility.Visible) SsidText.Visibility = Visibility.Visible;
            }

            Visibility proxyVis = info.ShowRefreshHint ? Visibility.Visible : Visibility.Collapsed;
            if (ProxyHintText.Visibility != proxyVis) ProxyHintText.Visibility = proxyVis;
            UpdatePublicIpChangeMark(info);
            // Full-width v6 row: absent (no v6 connectivity / lookup pending) → the whole
            // cell collapses, like the Wi-Fi cells — a permanent "—" row would just be a
            // hole on v4-only networks.
            PublicIpV6Cell.Visibility = string.IsNullOrEmpty(info.PublicIpV6)
                ? Visibility.Collapsed : Visibility.Visible;
            // 只有 v6 按钮的 tooltip 回显全文 —— 它是唯一会省略号裁剪的那个。
            // v6 走直连（代理只转发 v4 的 TCP），所以经代理时它是本机真实地址；
            // tooltip 只陈述事实，不说「不随代理变化」那种会引起误解的话，
            // 而在标签上直接标出「直连」——否则会被当成程序算错了。
            PublicIpV6Label.Text = string.IsNullOrEmpty(info.ProxyNote) ? "公网 IPv6：" : "公网 IPv6（直连）：";
            SetIpButton(PublicIpV6Button, info.PublicIpV6, echoAddress: true,
                        note: string.IsNullOrEmpty(info.ProxyNote) ? null : "本机宽带的 IPv6 地址，直连不经代理");
            UpdatePublicIpEye();
            // stale = 本次没探到、显示的是上次有效值 → 前面加 "~"，
            // 让人分得清「真的 12ms」和「上次是 12ms、这次没测到」。
            GatewayRttText.Text = FormatRtt(info.GatewayRttMs, info.GatewayRttStale, info.GatewayRttViaTcp);
            PublicRttText.Text = FormatRtt(info.PublicRttMs, info.PublicRttStale, info.PublicRttViaTcp);


            // Keep the open tooltip in lockstep with this per-second refresh.
            _tip.Refresh();

            // Per-process list: resolve each row's icon (cache-backed) and bind.
            if (s.TopNetProcesses != null)
            {
                foreach (var p in s.TopNetProcesses)
                    p.Icon = _icons.Resolve(p.ExePath);
                NetList.ItemsSource = s.TopNetProcesses;
            }
        }

        // Pads a sampler history (oldest→newest, may be shorter than the chart capacity) into
        // a fixed-capacity nullable array with nulls on the left during warm-up — so the line
        // grows in from the right edge exactly like the CPU/RAM history charts.
        private static double?[] PadHistory(long[] hist, int cap)
        {
            var arr = new double?[cap];
            int count = hist?.Length ?? 0;
            for (int i = 0; i < cap; i++)
                arr[i] = i < cap - count ? (double?)null : hist[i - (cap - count)];
            return arr;
        }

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
                // ProxyNote 可能自带「系统代理」前缀，别再加一次（截图里出现过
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

        // ---------- IP copy-on-click ----------

        // 空值 → 显示「—」并禁用按钮；复制按钮的内容是常驻 TextBlock（见 XAML），
        // 闪烁态只换文字，v6 的省略号裁剪才不会被破坏。tooltip 以「复制」开头，
        // 掩码时不再回显全文（否则等于泄露）。
        // 出口 IP 每 10 分钟才重查，变化后发现后只强调 CHANGE_MARK_MINUTES 分钟。
        // 不用「· 已切换」：那行是横向 StackPanel，实测已是 135.8/164 px，加 4 字要 180.7 px
        // 会被切掉 —— 改用零宽度表达（强调色 + tooltip「原 → 现」），不额外占位。
        private const int ChangeMarkMinutes = 5;
        private static readonly Brush IpChangedBrush = CreateIpChangedBrush();

        private static Brush CreateIpChangedBrush()
        {
            var b = new SolidColorBrush(Color.FromRgb(0xE8, 0x6C, 0x00));   // 橙：明暗主题下都够醒目
            b.Freeze();
            return b;
        }

        // 立即重查公网 IP 与地区：只把「下一次查询」提前到现在，不新增任何定时器。
        // 采样器在后台线程跑，下一拍（≤1 秒）就会带着新值发布上来，面板随即刷新。
        /// <summary>点「立即重查」后的一小段"宽限期"：这期间采样器给空值也不清空已显示的 IP。</summary>
        private DateTime _ipRefreshGraceUntil = DateTime.MinValue;

        // 连点节流：上游是公共 what-is-my-ip 服务，3 秒内多点几次只是多打几次接口。
        // **按钮不置灰** —— 置灰让用户"硬等"，但刷新本来就是"我想立刻看到"的动作；
        // 用「图标转一圈」代替禁用，既给了反馈，又不会挡住手（2026-11-16 实测）。
        private DateTime _ipRefreshCooldownUntil = DateTime.MinValue;

        /// <summary>
        /// 网络三态文本。只读快照字段，**不额外发包**。
        /// 「在线」以实时公网延迟为主证据（IP 是 10 分钟缓存，断网后仍挂着旧值）；
        /// 刷新后 2.5 秒、首开 3 秒、以及刷新宽限期内都显示"正在检测…"。
        /// </summary>
        private string ComputeReach(NetInfo info)
        {
            long nowMs = System.Diagnostics.Stopwatch.GetTimestamp() * 1000
                       / System.Diagnostics.Stopwatch.Frequency;
            bool probing = nowMs - _openedAtMs < 3000;
            bool justRefreshed = nowMs - _refreshRequestedAtMs < 2500;
            bool ipStillFetching = DateTime.UtcNow < _ipRefreshGraceUntil && string.IsNullOrEmpty(info.PublicIp);

            if (info.PublicRttMs >= 0) _pubRttMissStreak = 0;
            else if (!string.IsNullOrEmpty(info.PublicIp)) _pubRttMissStreak = Math.Min(_pubRttMissStreak + 1, 9);
            else _pubRttMissStreak = 0;

            if (string.IsNullOrEmpty(info.ConnectionType)) return "● 未连接";
            if (justRefreshed || ipStillFetching) return "● 正在检测…";
            if (info.PublicRttMs >= 0 || _pubRttMissStreak < 3) return "● 在线";
            if (info.GatewayRttMs >= 0) return "● 本地已连接 · 公网不可达";
            return probing ? "● 正在检测…" : "● 本地已连接 · 网关不通";
        }

        private void RefreshIp_Click(object sender, RoutedEventArgs e)
        {
            var now = DateTime.UtcNow;
            SpinRefreshIcon();
            if (now < _ipRefreshCooldownUntil) return;      // 3 秒内重复点击：只转圈，不再请求
            _ipRefreshCooldownUntil = now.AddSeconds(3);

            _ipRefreshGraceUntil = now.AddSeconds(12);
            _refreshRequestedAtMs = System.Diagnostics.Stopwatch.GetTimestamp() * 1000
                                  / System.Diagnostics.Stopwatch.Frequency;   // 三态行进入"正在检测…"
            try { NetInfoSampler.Current?.RequestImmediateRefresh("点刷新按钮"); }
            catch { /* 采样器已停（退出中）：点一下没反应，无害 */ }
        }

        /// <summary>刷新图标转一圈（700ms）—— 作为「点了、收到了」的即时反馈。</summary>
        private void SpinRefreshIcon()
        {
            if (RefreshIpIconRotate == null) return;
            RefreshIpIconRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(
                    0, 360, TimeSpan.FromMilliseconds(700))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase
                    {
                        EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut
                    },
                    FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
                });
        }

        private void UpdatePublicIpChangeMark(NetInfo info)
        {
            bool recent = info.PublicIpChangedAt != default(DateTime)
                && (DateTime.UtcNow - info.PublicIpChangedAt).TotalMinutes < ChangeMarkMinutes
                && !string.IsNullOrEmpty(info.PublicIpPrev)
                && !string.IsNullOrEmpty(info.PublicIp);

            if (PublicIpButton.Content is TextBlock tb)
                tb.Foreground = recent ? IpChangedBrush : GetIpNormalBrush();

            // tooltip 三部分：IP 本身 → 地区/运营商（有才给）→ 变化说明（刚变才有）。
            // 地区来自 cip.cc，可能为空；为空就少一行，不留空行。
            string tip = IsMasked(PublicIpButton) ? "复制" : "复制\n" + (info.PublicIp ?? "");
            if (!string.IsNullOrEmpty(info.GeoLabel))
                tip += "\n" + info.GeoLabel;
            if (recent)
                tip += "\n出口 IP 已变化：原 " + info.PublicIpPrev + " → 现 " + info.PublicIp;
            string pubTip = string.IsNullOrEmpty(info.PublicIp) ? null : tip;
            if (!string.Equals(PublicIpButton.ToolTip as string, pubTip, StringComparison.Ordinal))
                PublicIpButton.ToolTip = pubTip;   // 同样：内容没变就别重设，否则提示框每秒被重开
        }

        // 与 XAML 里绑定的那个前景色保持一致（正常态）。
        private Brush GetIpNormalBrush()
            => (Brush)PublicIpButton.GetValue(TextElement.ForegroundProperty);

        private void SetIpButton(ContentControl btn, string value, bool echoAddress = false, string note = null)
        {
            bool has = !string.IsNullOrEmpty(value);
            btn.Tag = has ? value : null;
            if (!ReferenceEquals(_copiedButton, btn) && btn.Content is TextBlock tb)
                tb.Text = has ? IpDisplayText(btn, value) : "—";
            btn.IsEnabled = has;
            // **内容没变就不要重新赋值**（2026-11-16）：本方法每 1 秒被调用一次，而每次都新建
            // 一个内容相同的字符串 → WPF 认为属性变了 → 关掉提示框再重开。用户看到的是
            // 「公网 IPv6 那个怎么悬停都不出」（刚弹出就被下一拍关掉），
            // 以及「前两个会留一个浮着的『复制 182.x.x.x』残影」（被中断的提示框没销毁干净）。
            string tip = has ? (echoAddress && !IsMasked(btn) ? "复制\n" + value : "复制") : null;
            if (tip != null && !string.IsNullOrEmpty(note)) tip += "\n" + note;
            if (!string.Equals(btn.ToolTip as string, tip, StringComparison.Ordinal))
                btn.ToolTip = tip;
        }

        // The eye toggle masks the two PUBLIC IP buttons only (本机 stays visible).
        private bool IsMasked(ContentControl btn)
            => s_publicIpMasked && (ReferenceEquals(btn, PublicIpButton) || ReferenceEquals(btn, PublicIpV6Button));

        private string IpDisplayText(ContentControl btn, string value)
            => IsMasked(btn) ? "••••••••" : value;

        // Eye toggle: Checked/Unchecked (not Click) so UIA TogglePattern / keyboard toggles
        // fire it too; the _eyeSyncing guard keeps UpdatePublicIpEye's programmatic IsChecked
        // sync from re-entering. Icon = current state (Eye = shown, EyeOff = masked);
        // tooltip = the offered action; IsChecked lights the chrome fill while masked.
        private bool _eyeSyncing;

        private void PublicIpEye_Toggled(object sender, RoutedEventArgs e)
        {
            if (_eyeSyncing) return;
            s_publicIpMasked = PublicIpEyeButton.IsChecked == true;
            SetIpButton(PublicIpButton, PublicIpButton.Tag as string);
            SetIpButton(PublicIpV6Button, PublicIpV6Button.Tag as string, echoAddress: true);
            UpdatePublicIpEye();
        }

        private void UpdatePublicIpEye()
        {
            _eyeSyncing = true;
            PublicIpEyeButton.IsChecked = s_publicIpMasked;
            _eyeSyncing = false;
            PublicIpEyeIcon.Icon = s_publicIpMasked
                ? FluentSystemIcons.EyeOff_16_Regular
                : FluentSystemIcons.Eye_16_Regular;
            PublicIpEyeButton.ToolTip = s_publicIpMasked ? "显示公网 IP" : "隐藏公网 IP";
        }

        private void IpButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ContentControl btn) return;
            string value = btn.Tag as string;
            if (string.IsNullOrEmpty(value)) return;
            // Flash FIRST — the copy below runs off the UI thread (see CopyToClipboard), so
            // its worst case (a busy clipboard ≈ 1s of internal retries) never freezes the panel.
            FlashCopied(btn);
            CopyToClipboard(value);
        }

        // net48's Clipboard.SetText retries a busy clipboard 10× with 100ms sleeps ON THE
        // CALLING THREAD (OleSetClipboard → CLIPBRD_E_CANTSET) — a clipboard manager / RDP /
        // IME holding the clipboard open froze the panel for a full second per click. So the
        // write runs on a throwaway STA worker: OLE clipboard requires STA, and the
        // OleFlushClipboard inside SetText serializes the data eagerly, so it survives the
        // worker's exit. The flash above is optimistic — a failed copy just means it lied
        // for 1.2s.
        private static readonly object s_clipboardLock = new object();   // serialize rapid clicks

        private static void CopyToClipboard(string text)
        {
            var t = new Thread(() =>
            {
                lock (s_clipboardLock)
                {
                    try { Clipboard.SetText(text); }
                    catch { /* nothing useful to do — the optimistic flash has already faded */ }
                }
            }) { IsBackground = true, Name = "ClipboardCopy" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        private void FlashCopied(ContentControl btn)
        {
            RestoreCopied();   // only one button flashes at a time
            if (btn.Content is TextBlock tb) tb.Text = "已复制";
            _copiedButton = btn;
            _copiedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
            _copiedTimer.Tick += (_, _) => RestoreCopied();
            _copiedTimer.Start();
        }

        private void RestoreCopied()
        {
            if (_copiedTimer != null) { _copiedTimer.Stop(); _copiedTimer = null; }
            if (_copiedButton != null)
            {
                if (_copiedButton.Content is TextBlock tb)
                {
                    // Restore through the same mask-aware path — a public-IP button copied
                    // while masked must fade back to dots, not the real address.
                    string value = _copiedButton.Tag as string;
                    tb.Text = value != null ? IpDisplayText(_copiedButton, value) : "—";
                }
                _copiedButton = null;
            }
        }

        private string FormatTip(int i)
        {
            var up = NetChart.UpValues;
            var down = NetChart.DownValues;
            bool hasUp = up != null && i >= 0 && i < up.Count && up[i].HasValue;
            bool hasDown = down != null && i >= 0 && i < down.Count && down[i].HasValue;
            if (!hasUp && !hasDown) return "";

            string when = HistoryTimeFormatter.Ago(59 - i, _intervalMs);
            string ups = hasUp ? NetRateFormatter.Format((long)up[i].Value) : "—";
            string downs = hasDown ? NetRateFormatter.Format((long)down[i].Value) : "—";
            return $"{when} · ↑ {ups}  ↓ {downs}";
        }

        // ---------- Theming: tooltip surfaces + paint the chart + tie the header's ↑/↓ values to the line colors ----------
        public void ApplyTheme(bool dark)
        {
            _dark = dark;
            TipChrome.ApplyBackground(HistoryTipBorder, dark);

            ApplyChartTheme();
        }

        private void ApplyChartTheme()
        {
            NetChart.UpColor = GetUpColor();                 // green
            NetChart.DownColor = ChartPalette.Accent;
            NetChart.GridColor = ChartPalette.FaintBase(0x1A);
            NetChart.AxisColor = ChartPalette.FaintBase(0x40);
            NetChart.FrameColor = ChartPalette.FaintBase(0x66);
            NetChart.LabelColor = ChartPalette.LabelGray;
            NetChart.UpFillOpacity = 48.0 / 255.0;
            NetChart.DownFillOpacity = 48.0 / 255.0;

            // The header's ↑/↓ values stay the default (primary) text color — only the chart
            // lines are tinted. The arrow glyph still disambiguates direction.
        }

        // Upload gets a distinct green; download keeps the app's accent (ChartPalette.Accent —
        // the on-brand "primary" hue the CPU/RAM lines use). If the user's accent happens to be
        // greenish these two collapse — swap them in that case.
        private Color GetUpColor()
            => _dark ? Color.FromRgb(0x3F, 0xB9, 0x50)   // brighter green reads on dark acrylic
                     : Color.FromRgb(0x0A, 0x8C, 0x4B);   // deeper green reads on light


        /// <summary>
        /// 「往月」那一行：把 net_history.json 的历史排成 `往月：7月 11.70 GB　8月 55.00 GB …`。
        /// 只取最近 <see cref="HistoryShownMonths"/> 个**已过去**的月份（当月上面「本月」已有，
        /// 不重复列），超出的补一个「…（共 N 个月）」。
        ///
        /// **为什么不用一个 TextBlock 拼字符串**：WPF 默认允许在数字与汉字之间断行，实测
        /// `10月 161.00 GB` 会被拆成两行「10」+「月 161.00 GB」（2026-11-12 截图发现）。
        /// 这里改成每个月份一个**不可断行**的小 TextBlock 塞进 WrapPanel：换行只可能发生在
        /// 两个月份之间，任何「10月 161.00 GB」都不会被劈开。
        /// </summary>
        private void RefreshMonthHistory()
        {
            if (MonthHistoryCell == null) return;
            // 「本月」「今日」两个开关都关着 = 用户不想看累计这一块，往月也跟着收起来。
            if (!NetUsage.ShowHistory) { MonthHistoryCell.Visibility = Visibility.Collapsed; return; }   // 默认关，见设置
            if (!NetUsage.ShowMonth && !NetUsage.ShowToday) { MonthHistoryCell.Visibility = Visibility.Collapsed; return; }

            var all = NetUsage.HistorySnapshot();
            string current = NetUsage.MonthPeriod;

            var past = new System.Collections.Generic.List<NetMonthRecord>();
            foreach (var m in all)
            {
                if (m == null || string.IsNullOrEmpty(m.Period)) continue;
                if (string.Equals(m.Period, current, System.StringComparison.Ordinal)) continue;   // 当月跳过
                if (m.Up + m.Down <= 0) continue;                                                  // 空月份不占位
                past.Add(m);
            }
            if (past.Count == 0) { MonthHistoryCell.Visibility = Visibility.Collapsed; return; }

            int take = past.Count > HistoryShownMonths ? HistoryShownMonths : past.Count;
            int start = past.Count - take;      // 取最近的那几个

            // 复位：只留第一个子元素（「往月：」标签），其余是上一次生成的月份块。
            while (MonthHistoryCell.Children.Count > 1) MonthHistoryCell.Children.RemoveAt(1);

            bool gb = NetUsage.FixedGb;
            for (int i = start; i < past.Count; i++)
            {
                // 月份之间用「、」分隔（2026-11-12：只靠间距看着挤成一团）。
                // 分隔符**粘在数值后面**而不是单独作为一个块 —— 单独放的话换行时会出现
                // 「行首一个顿号」的难看情况。
                bool lastToken = i == past.Count - 1;   // 最后一个不再跟顿号（后面的「…」自带分隔）
                var token = new TextBlock
                {
                    FontSize = 12,
                    TextWrapping = TextWrapping.NoWrap,   // 关键：块内绝不断行
                    Margin = new Thickness(i == start ? 2 : 0, 0, 0, 0),
                };
                token.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                token.Text = MonthLabel(past[i].Period, current) + " "
                             + Nb(NetRateFormatter.FormatBytes(past[i].Up + past[i].Down, gb))
                             + (lastToken ? "" : "、");
                MonthHistoryCell.Children.Add(token);
            }
            if (past.Count > take)
            {
                var more = new TextBlock
                {
                    FontSize = 12, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(8, 0, 0, 0),
                };
                more.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                more.Text = "　…（共 " + past.Count + " 个月）";   // 前导全角空格：最后一个月份后没有顿号了
                MonthHistoryCell.Children.Add(more);
            }

            UsageStack.Visibility = Visibility.Visible;   // 子项要显示，父容器先立起来
            MonthHistoryCell.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// 「往月」行最多列几个月。跟保留上限（12）对齐：设了 12 就全展示，不再有
        /// 「…（共 N 个月）」这种尾巴；再往上（以前的 24）弹窗会被拉太长，用户已明确不要。
        /// </summary>
        private const int HistoryShownMonths = 12;

        /// <summary>
        /// 月份标签：**同一年的写「10月」，跨年的写「2025年12月」**。
        ///
        /// 2026-11-12 定：不要 `25-12` 这种两位年份的压缩形态 —— 一是像日期不像年月，
        /// 二是两位数年份在多年使用后会有歧义（2025 与 2125 都写 25）。这里改成只有
        /// **不属于当前年**的月份才带完整年份，本年内的月份仍然是「10月」，宽度只多花在真正
        /// 需要区分的少数几条上；以后哪一年打开都按「那条记录自己的年份」显示，不需要特判。
        /// </summary>
        private static string MonthLabel(string period, string current)
        {
            if (string.IsNullOrEmpty(period) || period.Length < 7) return period ?? "";
            string month = period.Substring(5, 2).TrimStart('0') + "月";
            bool sameYear = current != null && current.Length >= 4 &&
                            string.Equals(period.Substring(0, 4), current.Substring(0, 4), StringComparison.Ordinal);
            return sameYear ? month : period.Substring(0, 4) + "年" + month;   // 2025年12月
        }

    }
}
