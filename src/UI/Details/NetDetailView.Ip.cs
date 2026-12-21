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
    /// <summary>公网 IP 交互：复制/眼睛遮罩/闪烁反馈、立即刷新按钮、三态判定（ComputeReach）与出口 IP 变化标记。</summary>
    public partial class NetDetailView : UserControl, IDetailView
    {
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
        private DateTime _disconnectedSince;   // A+C：本次断开的起点（用于断开计时）
        private bool _wasDisconnected;          // 上一拍是否断开（检测恢复边沿）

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

            // 可用性改看物理网卡（PhysicalNetwork：排除 VMware/Hyper-V/TUN 等虚拟网卡）。
            // 不能用 NetworkInterface.GetIsNetworkAvailable()：VMnet/TUN 恒 Up 时它一直 true，
            // 断 Wi-Fi 后仍显示在线，要等公网探测 stale 回落（2026-12-14 实测约 30 秒）。
            bool netUp = PhysicalNetwork.IsUp;

            // 公网延迟只有「本次真探到」才算在线：stale（沿用上次值）判失败，
            // 否则断网后旧值仍 ≥0，会一直显示「在线」（可复现的 bug）。
            bool pubOk = info.PublicRttMs >= 0 && !info.PublicRttStale;
            if (pubOk) _pubRttMissStreak = 0;
            else if (netUp && !string.IsNullOrEmpty(info.PublicIp)) _pubRttMissStreak = Math.Min(_pubRttMissStreak + 1, 9);
            else _pubRttMissStreak = 0;

            if (!netUp) return "● 未连接";
            if (justRefreshed || ipStillFetching) return "● 正在检测…";
            if (string.IsNullOrEmpty(info.ConnectionType)) return "● 正在检测…";
            if (pubOk || _pubRttMissStreak < 3) return "● 在线";
            if (info.GatewayRttMs >= 0 && !info.GatewayRttStale) return "● 本地已连接 · 公网不可达";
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
    }
}
