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

            // A+C：断网时隐藏图表宿主与连接表，改显占位提示 + 断开计时；恢复联网自动显示。
            // 2026-12-14：用 PhysicalNetwork（只看物理网卡），不用 GetIsNetworkAvailable()
            // —— VMnet/代理 TUN 恒 Up 时后者一直 true，断 Wi-Fi 要等约 30 秒才断。
            bool netUpNow = PhysicalNetwork.IsUp;
            bool disconnected = !netUpNow;
            if (disconnected)
            {
                if (!_wasDisconnected) { _wasDisconnected = true; _disconnectedSince = DateTime.UtcNow; }
                var dur = DateTime.UtcNow - _disconnectedSince;
                if (dur < TimeSpan.Zero) dur = TimeSpan.Zero;
                DisconnectTimer.Text = $"已断开 {(int)dur.TotalHours:00}:{dur.Minutes:00}:{dur.Seconds:00}（自 {_disconnectedSince.ToLocalTime():HH:mm:ss} 起）";
                if (ChartHost.Visibility != Visibility.Collapsed) ChartHost.Visibility = Visibility.Collapsed;
                if (BandGrid.Visibility != Visibility.Collapsed) BandGrid.Visibility = Visibility.Collapsed;
                if (DisconnectPanel.Visibility != Visibility.Visible) DisconnectPanel.Visibility = Visibility.Visible;
            }
            else
            {
                _wasDisconnected = false;
                if (ChartHost.Visibility != Visibility.Visible) ChartHost.Visibility = Visibility.Visible;
                if (BandGrid.Visibility != Visibility.Visible) BandGrid.Visibility = Visibility.Visible;
                if (DisconnectPanel.Visibility != Visibility.Collapsed) DisconnectPanel.Visibility = Visibility.Collapsed;
            }

            // 状态区三行：① 三态 ② WiFi 名称（读不到就整行隐藏，原因在「连接」悬停里）
            // ③ 代理提示（仅经代理时）。值不变不赋值，避免每秒重排。
            // 2026-12-14：断网时 NetInfo 里的 ConnectionType/Ssid/ShowRefreshHint 可能仍是
            // 断网前的缓存（NetInfo 轮询/缓存清理滞后，实测滞留 30+ 秒）——这两行直接跟物理
            // 链路走：已断开就立刻隐藏，恢复后等快照回填再显示。
            bool isWifi = !disconnected && info.ConnectionType != null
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

            Visibility proxyVis = !disconnected && info.ShowRefreshHint ? Visibility.Visible : Visibility.Collapsed;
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
        /// `10月 161.00 GB` 会被拆成两行「10」+「月 161.00 GB」（2026-11-12 发现）。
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
