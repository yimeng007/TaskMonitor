// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.NetworkInformation;

namespace task_monitor
{
    /// <summary>
    /// Samples live network throughput for one adapter — auto-selected (the default) or
    /// pinned by the 设置 → 采样项目 → 网络 → 适配器 pick.
    /// Ported from TrafficMonitor's adapter selection + per-second octet-delta logic:
    ///   - <see cref="SelectAdapter"/> picks the Up adapter with the largest cumulative
    ///     BytesReceived+BytesSent (the one that's carried the most traffic since boot),
    ///     skipping loopback / tunnel / virtual adapters.
    ///   - <see cref="Sample"/> returns that adapter's per-second up/down rate by
    ///     differencing the cumulative byte counters between calls.
    ///   - If the selected adapter goes silent for 30s, it re-selects (auto mode only —
    ///     a pinned adapter stays put while silent).
    ///
    /// A pinned adapter (NetworkInterface.Id GUID from the settings) is used while it
    /// exists and is Up; when it disappears or goes down the sampler falls back to 自动
    /// (the pick survives in settings.yaml) and re-checks every 30 ticks so the pinned
    /// adapter resumes when it returns.
    ///
    /// Self-check / re-baseline (the "rate freezes at the old value" family of bugs):
    /// the cached <see cref="NetworkInterface"/> instance can go stale after a sleep /
    /// adapter re-enable / proxy TUN restart — the instance keeps referencing an interface
    /// index that no longer updates, so every subsequent delta reads 0 and the rate never
    /// recovers. Four guards, in order of how often they fire:
    ///   - <see cref="NetworkChange.NetworkAddressChanged"/> → re-baseline immediately
    ///     (cable swapped, WiFi↔Ethernet switch, VPN/TUN up or down);
    ///   - a gap longer than the suspend threshold (5s base, or 2x the sample interval) → slept,
    ///     so the old byte counters are meaningless — take a fresh baseline;
    ///   - a negative or implausibly large delta → 32-bit wrap / counter reset / index
    ///     reuse — re-baseline instead of clamping to 0 forever;
    ///   - <see cref="NicRefreshEveryTicks"/> → swap in a freshly enumerated instance for
    ///     the same Id, which repairs the stale-index case without touching the baseline.
    ///
    /// Uses the managed <see cref="NetworkInterface"/> API (equivalent to TrafficMonitor's
    /// GetAdaptersInfo + GetIfTable, no P/Invoke). Runs on the taskbar STA thread inside
    /// SystemSampler — single-threaded, no concurrency.
    /// </summary>
    internal sealed class NetSampler
    {
        /// <summary>界面当前采样间隔（ms）。由 SystemSampler 每拍在调 <see cref="Sample"/>
        /// 之前写入；休眠判定与异常增量阈值按它自适应。
        /// 默认 1000 = 与旧行为完全一致。</summary>
        public int SampleIntervalMs { get; set; } = 1000;

        private const int ZeroSpeedReselectSeconds = 30;
        private const int PreferredCheckEveryTicks = 30;   // pinned-adapter return probe cadence
        // How often the cached NetworkInterface instance is re-enumerated for the same Id.
        // Enumeration is expensive (~275ms with many virtual adapters), so this is a slow
        // self-check, not a per-tick cost: the object is allowed to be a minute old.
        private const int NicRefreshEveryTicks = 60;
        // ---- ----
        // 原来这两处都是**固定值**，隐含假设「采样间隔恒为 1 秒」；而设置里间隔可调
        // (250~10000ms)，两者一冲突就出问题：
        //   · 原 SuspendGapSeconds = 5s 固定：间隔调成 6~10 秒时，每拍 dt 都 > 5s，
        //     全被判成「休眠唤醒」-> 网络速率**永远显示 0**（日志刷「按休眠唤醒处理」）。
        //   · ImplausibleDeltaBytes = 2GB：间隔 10s + 2.5G 以上链路时，
        //     正常的单拍增量会超阈值 -> 判为计数器异常 -> 速率同样恒 0。
        // 现在改成「速率 x 实际间隔」+「间隔的倍数」，两者都随设置自适应。
        // 与 NetUsage.TickCapFor 的口径一致。

        /// <summary>两次采样间隔超过「基准 x 倍数」就判为休眠/挂起。
        /// 基准 5 秒是「1 秒间隔」时代的下限；间隔调大后按 2 倍间隔自适应，
        /// 保证正常节拍永远落在阈值内。</summary>
        private const double SuspendGapBaseSeconds = 5.0;

        /// <summary>单拍字节增量的上限按**速率**算：2 GB/s 约 16 Gbps，远超家用链路。
        /// 超过「速率 x 实际间隔」的增量只可能是计数器重置/适配器索引复用。</summary>
        private const long ImplausibleRateBytesPerSec = 2L * 1024 * 1024 * 1024;

        // Substrings (case-insensitive) that mark an adapter as virtual/loopback/tunnel.
        // Matched against Description first, Name as a fallback — some virtual adapters
        // (e.g. vEthernet(WSL)) only carry the telltale token in Name.
        private static readonly string[] VirtualKeywords =
        {
            "vmware", "virtualbox", "vbox",
            "hyper-v", "vethernet", "wsl", "docker",
            "tunnel", "teredo", "isatap", "6to4",
            "loopback", "pseudo", "tap", "virtual", "vpn",
            "环回", "隧道", "虚拟",
        };

        private const int MaxHistory = 60;

        // 隧道类网卡（VPN / 代理 TUN / WireGuard…）的识别词，只用于「告知用户代理在线」，
        // 不参与选卡 —— 自动模式本来就会跳过它们、统计物理网卡（那才是运营商计费的字节数）。
        // 刻意比 VirtualKeywords 窄：Hyper-V / WSL / Docker 不算代理。
        private static readonly string[] TunnelKeywords =
        {
            // 2026-12-01（实测）：
            // 关键词一律用**通用名**而不是某个客户端 —— clash / mihomo 覆盖
            // Clash Verge / FlClash / Clash Party / Sparkle / Clash Mi 等（它们的 TUN 网卡
            // 名里都带 Clash 或 Mihomo）；meta 覆盖旧版 Clash.Meta；wintun 覆盖 sing-box/xray 系。
            "tap-", "tun", "wintun", "wireguard", "openvpn", "vpn", "clash", "mihomo", "meta",
            "sing-box", "singbox", "tailscale", "zerotier", "代理", "隧道",
        };

        /// <summary>当前处于 Up 的隧道类网卡名（null = 没检测到）。
        /// 由 <see cref="SelectAdapterAuto"/> 在已有的一次枚举里顺带算出，不额外枚举。</summary>
        public static string TunnelAdapterName { get; private set; }

        private string _selectedId;        // NetworkInterface.Id (GUID) — stable locator
        private string _selectedName;      // Description, for display
        // 设置 → 采样项目 → 网络 → 适配器: the pinned NetworkInterface.Id, null = 自动.
        // Handed in per tick by SystemSampler (the volatile settings push); a change
        // forces a reselection.
        private string _preferredId;
        // While a pinned adapter is missing (we're on the 自动 fallback), ticks since the
        // last "did it come back?" probe — one enumeration every 30 ticks, not per tick.
        private int _ticksSincePreferredCheck = PreferredCheckEveryTicks;
        // The resolved adapter, cached so Sample() doesn't re-enumerate every tick.
        // NetworkInterface.GetAllNetworkInterfaces() is expensive on machines with many
        // virtual adapters (Hyper-V/WSL2/Docker) — re-resolving only on reselect/exception
        // cut the per-tick cost from ~275ms to <1ms (measured).
        private NetworkInterface _selectedNic;
        private long _prevBytesRecv;
        private long _prevBytesSent;
        private bool _hasPrev;             // first sample can only establish a baseline
        private long _lastTicks;           // Stopwatch timestamp of the previous Sample
        private double _silentSeconds;     // consecutive seconds with no traffic
        // Set by the NetworkChange handler (a threadpool thread) and consumed by Sample()
        // on the UI thread. A plain flag is enough: the handler only ever raises it, and a
        // stale "true" merely costs one extra baseline.
        private volatile bool _rebaselinePending;
        private int _ticksSinceNicRefresh;  // drives the slow instance self-check
        // Cumulative bytes per adapter as of the last full enumeration, used to spot the
        // adapter that is carrying traffic *right now* (切网卡 后旧网卡的累计值仍然最大，
        // 只按累计值重选会一直选回那张已停用的网卡).
        private Dictionary<string, long> _lastBytesById = new Dictionary<string, long>();

        // Per-second up/down rolling history (oldest→newest) for the detail popup's
        // bidirectional chart. Mirrors CpuSampler/RamSampler.
        // 2026-11-30 起：切换适配器**不清空**历史 —— 只重置速率基线，曲线连续画下去
        // （清空会让曲线出现一段空白，看起来像统计断了）。
        private readonly Queue<long> _upHistory = new Queue<long>(MaxHistory);
        private readonly Queue<long> _downHistory = new Queue<long>(MaxHistory);

        public NetSampler()
        {
            // 切网卡 / VPN(TUN) 起落 / 适配器禁用启用 都会触发：立刻重锁基线，避免拿旧
            // 计数器的差值算出一次假尖峰，也避免旧实例继续返回陈旧数字。
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            SelectAdapter();
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            _rebaselinePending = true;
        }

        /// <summary>
        /// The cached selected adapter, or null when none is selected. Read by
        /// <see cref="NetInfoSampler"/> (handed over by SystemSampler each tick) for the
        /// connection-info band — its background thread re-queries the NIC directly; the
        /// object itself is just a query façade.
        /// </summary>
        public NetworkInterface CurrentAdapter => _selectedNic;

        /// <summary>
        /// Pick the adapter to sample: the pinned one while it exists and is Up, else the
        /// auto rule — among Up, non-virtual, non-loopback adapters, the one with the
        /// largest cumulative BytesReceived+BytesSent. Resets the sampling baseline.
        /// </summary>
        private void SelectAdapter()
        {
            if (_preferredId != null && TrySelect(_preferredId)) return;
            SelectAdapterAuto();
        }

        // The auto rule (TrafficMonitor's pick): max cumulative traffic among Up,
        // non-virtual, non-loopback adapters.
        // <paramref name="preferRecentActivity"/> is the silent-reselect path: the adapter
        // that is currently carrying traffic wins over the one with the largest lifetime
        // total (切网卡 后旧网卡累计值仍最大，只按累计值会反复选回已经不走流量的那张).
        private void SelectAdapterAuto(bool preferRecentActivity = false)
        {
            string bestId = null;
            string bestName = null;
            NetworkInterface bestNic = null;
            long bestBytes = -1;

            string activeId = null;
            string activeName = null;
            NetworkInterface activeNic = null;
            long bestDelta = 0;

            var seen = new Dictionary<string, long>();
            string tunnelName = null;   // 顺带识别：Up 的隧道类网卡（只用于界面提示）

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (tunnelName == null && LooksLikeTunnel(nic)) tunnelName = nic.Description;
                if (IsVirtualAdapter(nic)) continue;

                long bytes;
                try
                {
                    var stats = nic.GetIPStatistics();
                    bytes = stats.BytesReceived + stats.BytesSent;
                }
                catch
                {
                    // Some tunnel/pseudo adapters throw on statistics queries — skip them.
                    continue;
                }

                seen[nic.Id] = bytes;

                if (preferRecentActivity && _lastBytesById.TryGetValue(nic.Id, out long prevBytes))
                {
                    long delta = bytes - prevBytes;
                    if (delta > bestDelta)
                    {
                        bestDelta = delta;
                        activeId = nic.Id;
                        activeName = nic.Description;
                        activeNic = nic;
                    }
                }

                if (bytes > bestBytes)
                {
                    bestBytes = bytes;
                    bestId = nic.Id;
                    bestName = nic.Description;
                    bestNic = nic;
                }
            }

            _lastBytesById = seen;
            TunnelAdapterName = tunnelName;

            if (preferRecentActivity && activeId != null)
                ApplySelection(activeId, activeName, activeNic);
            else
                ApplySelection(bestId, bestId != null ? bestName : null, bestNic);
        }

        // Description 优先、Name 兜底（与 IsVirtualAdapter 同一套路数）。
        private static bool LooksLikeTunnel(NetworkInterface nic)
        {
            string desc = nic.Description ?? "";
            string name = nic.Name ?? "";
            foreach (string kw in TunnelKeywords)
            {
                if (desc.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        // The pinned rule: select the adapter with this exact Id, but only while it is
        // present and Up (down/disabled reads as "missing" and the caller falls back to
        // 自动). The virtual-adapter filter is deliberately NOT applied — an explicit pick
        // is exactly how the user watches a VPN/vEthernet adapter.
        private bool TrySelect(string id)
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.Id != id) continue;
                if (nic.OperationalStatus != OperationalStatus.Up) return false;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) return false;
                ApplySelection(nic.Id, nic.Description, nic);
                _ticksSincePreferredCheck = 0;
                return true;
            }
            return false;
        }

        // Re-selecting the SAME adapter (silent reselect landing on the same NIC, or the
        // periodic instance refresh) must NOT reset anything: the counters and the chart
        // are still that adapter's own, and clearing them would show a bogus gap.
        private void ApplySelection(string id, string name, NetworkInterface nic)
        {
            if (id != null && id == _selectedId && nic != null)
            {
                _selectedNic = nic;
                _selectedName = name;
                return;
            }

            _selectedId = id;
            _selectedName = name;
            _selectedNic = nic;
            _hasPrev = false;
            _silentSeconds = 0;
            // 2026-11-30（实测）：不再清空历史 ——
            // 换适配器只重新起算速率基线，曲线连续画下去。代价：跨适配器几秒数据相邻，
            // 但比"整块消失又长出来"好。

        }

        /// <summary>
        /// Re-arm the byte-counter baseline after an event that makes the previous counters
        /// meaningless (network address change, sleep/resume): keep the same adapter when
        /// possible and only take a fresh baseline, so the next tick measures correctly
        /// instead of closing a multi-hour gap into one absurd rate.
        /// </summary>
        private void RebaselineSelection(string reason)
        {
            _hasPrev = false;
            _lastTicks = Stopwatch.GetTimestamp();
            _silentSeconds = 0;
            _ticksSinceNicRefresh = 0;

            Logger.Info("[net] 重锁基线：" + reason);

            if (_preferredId == null)
            {
                // 自动: re-resolve against the current adapter set (this is the 切网卡 path).
                SelectAdapterAuto();
                return;
            }

            if (!TrySelect(_preferredId))
            {
                _ticksSincePreferredCheck = 0;
                SelectAdapterAuto();
            }
        }

        /// <summary>
        /// Slow self-check: swap the cached <see cref="NetworkInterface"/> for a freshly
        /// enumerated instance carrying the same Id. A cached instance can keep pointing at
        /// an interface index that stopped updating (sleep/resume, adapter disable+enable,
        /// proxy TUN restart) — it then returns frozen counters and the rate never recovers.
        /// The baseline is deliberately kept: the Id is the same adapter, only the object
        /// is replaced.
        /// </summary>
        private void RefreshCachedNic()
        {
            if (_selectedId == null) return;

            var seen = new Dictionary<string, long>();
            NetworkInterface match = null;
            bool matchUp = false;

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                try
                {
                    var stats = nic.GetIPStatistics();
                    seen[nic.Id] = stats.BytesReceived + stats.BytesSent;
                }
                catch
                {
                    // tunnel/pseudo adapters throw on statistics queries — not candidates.
                }

                if (nic.Id != _selectedId) continue;
                match = nic;
                matchUp = nic.OperationalStatus == OperationalStatus.Up;
            }

            // Keep the per-adapter snapshot fresh so the silent-reselect path compares
            // "traffic in the last minute", not "traffic since some ancient enumeration".
            if (seen.Count > 0) _lastBytesById = seen;

            if (match == null)
            {
                // The Id is gone from the adapter list entirely — force a reselect on the
                // next tick rather than reading a dead object.
                _selectedId = null;
                _selectedNic = null;
                _hasPrev = false;
                return;
            }

            if (matchUp) _selectedNic = match;
        }

        /// <summary>
        /// Returns (upBytesPerSec, downBytesPerSec, adapterName, upHistory, downHistory).
        /// Up = sent, Down = received. In 自动 mode (preferredAdapterId null) it re-selects
        /// if the selected adapter has vanished or has been silent for 30s; a pinned
        /// adapter stays put while silent, falls back to 自动 while gone/down, and resumes
        /// when it returns. The histories are the 60-tick rolling up/down rate
        /// (oldest→newest) for the detail popup's bidirectional chart. Rates are normalized
        /// over the REAL elapsed time between calls, so the settings 采样间隔 (0.5s/1s/2s
        /// taskbar tick) never distorts them.
        /// </summary>
        /// <param name="preferredAdapterId">设置 → 网络 → 适配器: the pinned
        /// NetworkInterface.Id (GUID), null/empty = 自动.</param>
        public (long upBytesPerSec, long downBytesPerSec, string adapterName, long[] upHistory, long[] downHistory) Sample(string preferredAdapterId)
        {
            // A changed pick (including → 自动): drop the current selection so the code
            // below re-resolves against the new preference.
            if (string.IsNullOrEmpty(preferredAdapterId)) preferredAdapterId = null;
            if (preferredAdapterId != _preferredId)
            {
                _preferredId = preferredAdapterId;
                _selectedId = null;
                _selectedName = null;
                _selectedNic = null;
            }

            // Nothing selected yet (e.g. no Up adapter at startup, or the pick just
            // changed) — retry each tick.
            if (_selectedId == null)
            {
                SelectAdapter();
                if (_selectedId == null) return (0, 0, "未连接", _upHistory.ToArray(), _downHistory.ToArray());
            }
            // 网卡地址/可用性变化（切网卡、VPN TUN 起落、适配器禁用启用）：重锁基线。
            // 放在选择逻辑之后、读计数器之前，这样这一拍就能用上新的适配器。
            else if (_rebaselinePending)
            {
                _rebaselinePending = false;
                RebaselineSelection("网卡地址/可用性变化（切网卡、VPN 起落、适配器启停）");
            }
            else if (_preferredId != null)
            {
                if (_selectedId == _preferredId)
                {
                    // The pinned adapter is in use: a pulled cable / disabled NIC counts
                    // as "gone" — fall back to 自动 (TrySelect inside requires Up).
                    // OperationalStatus re-queries the one cached NIC — cheap, unlike
                    // GetAllNetworkInterfaces().
                    bool pinnedGone;
                    try { pinnedGone = _selectedNic.OperationalStatus != OperationalStatus.Up; }
                    catch { pinnedGone = true; }
                    if (pinnedGone) SelectAdapter();
                }
                else
                {
                    // On the 自动 fallback while pinned: probe every 30 ticks whether the
                    // pinned adapter came back (one enumeration at this cadence, not per
                    // tick — the per-tick path stays enumeration-free).
                    if (++_ticksSincePreferredCheck >= PreferredCheckEveryTicks)
                    {
                        _ticksSincePreferredCheck = 0;
                        TrySelect(_preferredId);
                    }
                }
            }

            // Read byte counters straight off the cached adapter — no per-tick enumeration.
            // GetAllNetworkInterfaces() is expensive (rebuilds managed objects for every
            // adapter, and dev machines carry many virtual ones); we re-resolve only when the
            // cached NIC throws (link pulled / adapter disabled / VPN dropped) or on the 30s
            // silent-traffic reselect below.
            NetworkInterface nic = _selectedNic;
            if (nic == null)
            {
                SelectAdapter();
                return (0, 0, _selectedName ?? "未连接", _upHistory.ToArray(), _downHistory.ToArray());
            }

            long curRecv, curSent;
            try
            {
                var stats = nic.GetIPStatistics();
                curRecv = stats.BytesReceived;
                curSent = stats.BytesSent;
            }
            catch
            {
                SelectAdapter();
                return (0, 0, _selectedName ?? "未连接", _upHistory.ToArray(), _downHistory.ToArray());
            }

            // First sample after (re)select only establishes the baseline — no delta yet.
            if (!_hasPrev)
            {
                _prevBytesRecv = curRecv;
                _prevBytesSent = curSent;
                _hasPrev = true;
                _lastTicks = Stopwatch.GetTimestamp();
                return (0, 0, _selectedName, _upHistory.ToArray(), _downHistory.ToArray());
            }

            // Real elapsed time since the previous sample — the taskbar tick is configurable
            // (采样间隔), so a raw per-tick delta would read half/double the true rate.
            long nowTicks = Stopwatch.GetTimestamp();
            double dt = (nowTicks - _lastTicks) / (double)Stopwatch.Frequency;
            _lastTicks = nowTicks;
            if (dt <= 0) return (0, 0, _selectedName, _upHistory.ToArray(), _downHistory.ToArray());

            // 休眠 / 待机 恢复：这一拍和上一拍之间隔了很久，计数器差值不再是「速率」。
            // 重锁基线，这一拍报 0，下一拍恢复正常 —— 比把几小时的流量摊到一次里更接近事实。
            // 阈值随采样间隔自适应：间隔 > base/2 时按 2 倍间隔算，
            // 否则正常节拍会被当成「休眠唤醒」而恒返回 0。
            double suspendGap = Math.Max(SuspendGapBaseSeconds, SampleIntervalMs / 1000.0 * 2.0);
            if (dt > suspendGap)
            {
                _prevBytesRecv = curRecv;
                _prevBytesSent = curSent;
                _silentSeconds = 0;
                // 2026-12-08：日志补上「实际间隔 / 当前阈值 / 采样器认为的间隔」——
                // 排查「间隔调大后网速恒 0」时，只看 dt 分不清是阈值没更新还是真休眠。
                Logger.Info(string.Format(
                    "[net] 采样间隔 {0:F1}s 超过阈值 {1:F1}s（SampleIntervalMs={2}），按休眠唤醒处理：重锁基线",
                    dt, suspendGap, SampleIntervalMs));
                return (0, 0, _selectedName, _upHistory.ToArray(), _downHistory.ToArray());
            }

            // Per-second rate = byte delta / dt.
            // 原注释说「net48 的 MIB_IFROW 是 32 位，会回绕」——
            // 不准确。net48 的 IPv4InterfaceStatistics.BytesReceived 底层是 MIB_IF_ROW2.inOctets
            // （**UINT64**，Vista 起），返回 long，**不会回绕**。
            // 负数增量的真实来源是「计数器被重置」：适配器禁用/启用、驱动重载、VPN TUN 重建。
            // 另一类异常是「接口索引被别的适配器复用」→ 一个荒谬的大跳变。
            // 两种都意味着基线失效 —— 重锁基线，而不是 clamp 到 0（那会让速率永久冻结）。
            long dRecv = curRecv - _prevBytesRecv;
            long dSent = curSent - _prevBytesSent;
            // 上限按「速率 x 实际间隔」算（原为固定 2GB）：
            // 间隔调大后固定值与正常增量会重叠，导致每拍都被判为异常。
            double capD = ImplausibleRateBytesPerSec * Math.Max(1.0, SampleIntervalMs / 1000.0);
            long deltaCap = capD > long.MaxValue ? long.MaxValue : (long)capD;
            if (dRecv < 0 || dSent < 0 || dRecv > deltaCap || dSent > deltaCap)
            {
                _prevBytesRecv = curRecv;
                _prevBytesSent = curSent;
                _silentSeconds = 0;
                Logger.Info(string.Format(
                    "[net] 计数器异常（recv {0:+#;-#;0} B / sent {1:+#;-#;0} B），重锁基线 + 自检实例",
                    dRecv, dSent));
                RefreshCachedNic();
                return (0, 0, _selectedName, _upHistory.ToArray(), _downHistory.ToArray());
            }

            _prevBytesRecv = curRecv;
            _prevBytesSent = curSent;
            long upRate = (long)(dSent / dt);
            long downRate = (long)(dRecv / dt);

            // Slow self-check: swap in a freshly enumerated instance for the same adapter so
            // a stale object (sleep/resume, adapter re-enable, proxy TUN restart) can never
            // keep feeding frozen counters. One enumeration a minute, baseline untouched.
            if (++_ticksSinceNicRefresh >= NicRefreshEveryTicks)
            {
                _ticksSinceNicRefresh = 0;
                RefreshCachedNic();
            }

            // Auto-reselect when the chosen adapter carries no traffic for a while — it may
            // have gone idle while another adapter is now the active path. AUTO mode only:
            // a pinned adapter is allowed to sit silent (its user asked for exactly it).
            // 重选时按「刚刚有流量」而不是「累计最大」挑，否则切网卡后会一直选回旧网卡。
            if (dRecv == 0 && dSent == 0)
            {
                _silentSeconds += dt;
                if (_preferredId == null && _silentSeconds >= ZeroSpeedReselectSeconds)
                {
                    _silentSeconds = 0;
                    SelectAdapterAuto(preferRecentActivity: true);
                    return (0, 0, _selectedName, _upHistory.ToArray(), _downHistory.ToArray());
                }
            }
            else
            {
                _silentSeconds = 0;
            }

            _upHistory.Enqueue(upRate);
            _downHistory.Enqueue(downRate);
            while (_upHistory.Count > MaxHistory) _upHistory.Dequeue();
            while (_downHistory.Count > MaxHistory) _downHistory.Dequeue();

            return (upRate, downRate, _selectedName, _upHistory.ToArray(), _downHistory.ToArray());
        }

        private static bool IsVirtualAdapter(NetworkInterface nic)
        {
            string desc = nic.Description ?? string.Empty;
            string name = nic.Name ?? string.Empty;
            foreach (var kw in VirtualKeywords)
            {
                if (desc.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }
    }
}
