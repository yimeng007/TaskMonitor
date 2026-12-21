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
    /// <summary>网络页连接信息带的采样：连接类型、链路速率、Wi-Fi 名称/标准/频段/带宽
    /// （wlanapi）、本机 IP、网关、公网延迟与公网 IP（可整体关闭）。
    /// 全部在独立后台线程按 ~1Hz 跑 —— ICMP 与 HTTP 都可能阻塞数秒，不能占任务栏 STA 线程；
    /// 结果以 volatile 快照发布，<see cref="Sample"/> 只是一次读取。线程永不抛、永不死，
    /// 失败的一拍沿用上一拍的值。</summary>
    internal sealed partial class NetInfoSampler
    {
        // Public latency probe target — an ICMP ping to www.baidu.com: fast and
        // ICMP-responsive inside CN. A hostname, not a literal: DNS picks the CDN's
        // nearest node and the resolution happens inside Ping.Send, on this background
        // thread (never the taskbar STA). This is the one-line calibration point for
        // the 公网延迟 number.
        // 公网延迟探测目标：**降级链**，而不是死磕一个域名。
        // 顺序原则：国内必达 → 国内另一家 CDN（路径不同）→ 纯 IP（绕开"域名解析坏了"）。
        // 补充：挂着代理时也可用境外站点（若代理只对特定域名生效，用国内站更容易命中"真出口延迟"）。
        private static readonly string[] PublicProbeHosts =
        {
            "www.baidu.com",     // 国内、延迟低、几乎必达
            "www.qq.com",        // 另一家 CDN，路由不同
            "223.5.5.5",         // 阿里 DNS，纯 IP —— 不经 DNS，专治"解析坏了"
        };

        // 上一次探通的目标（探通就固定用它，避免每拍都从第一个试起）
        private string _pubHostChosen;

        // 公网 IP 回显端点：响应体就是纯文本 IP（v6 字面量不匹配提取正则，会换下一个）。
        // 两套按"是否经代理"切换：经代理用国外端点（国内站会被智能分流放行、返回直连 IP），
        // 直连用国内端点（国外端点在境内多数不通）。数组顺序即实测由快到慢。
        private static readonly string[] PublicIpEndpointsProxied =
        {
            "https://ipv4.icanhazip.com",      // 0.30s 纯文本
            "https://api.ip.sb/ip",            // 0.33s 纯文本
            "https://checkip.amazonaws.com",   // 0.41s 纯文本
            "https://ifconfig.me/ip",          // 0.50s 纯文本
            "https://ipinfo.io/ip",            // 0.52s 纯文本
            "https://ipecho.net/plain",        // 0.53s 纯文本
            "https://www.trackip.net/ip",      // 0.65s 纯文本
            "https://ip.gs",                   // 0.68s 纯文本
            "https://ipapi.co/ip/",            // 0.73s 纯文本
            "https://api.ipify.org",           // 0.77s 纯文本
        };

        // 国内「回显你自己 IP」的纯文本/JSON 接口**极其稀少**（2026-11-17 实测 20 多个候选）：
        //   大部分是 JS 渲染（HTML 里根本没有你的 IP）、要 key（ip138/ipip）、
        //   已停服/限流（3322 / qq / dnspod / vore.top / taobao 旧接口），或只回 IPv6（ipip.net / bilibili）。
        // 真正可用的就这三个，加海外最后兜底：
        private static readonly string[] PublicIpEndpointsDirect =
        {
            "https://ddns.oray.com/checkip",                                       // 0.25s 「Current IP Address: x」纯文本
            "https://cip.cc/",                                                     // 0.17s HTML 内含你的 IP
            "https://ip.taobao.com/outGetIpInfo?ip=myip&accessKey=alibaba-inc",    // 0.37s JSON queryIp（有 QPS 限制）
            "https://ipv4.icanhazip.com",                                          // 1.7s 纯文本（国内时通时不通，末位）
        };

        // IPv6 counterparts — v6-only hosts, so a machine without IPv6 connectivity simply
        // fails them all (they're only called when the adapter HAS a global v6 address).
        // v6 顺序同样按实测：icanhazip 1.39s、api6.ipify 1.60s；代理下两者都不通
        // （代理不转发 v6，失败即跳过，不影响任何显示）。
        // 公网 IPv6 的回显端点（2026-11-17 实测扩充，原为 2 个）。
        // 排序原则：**纯 v6 主机优先** —— 它们只监听 v6，不会用 v4 应答（否则 v6 解析器
        // 因「整体必须是 v6 字面量」而丢弃，白等一个超时）；双栈主机放后面兜底。
        // 括号内为实测延迟（强制 -6，全部返回同一个 v6 地址）。
        private static readonly string[] PublicIpV6Endpoints =
        {
            "https://ipv6.icanhazip.com",   // 0.88s 纯 v6
            "https://ipv6.seeip.org",       // 2.95s 纯 v6
            "https://v6.ident.me",          // 2.53s 纯 v6
            "https://api6.ipify.org",       // 4.41s 纯 v6（较慢，靠后）
            "https://ipecho.net/plain",     // 0.93s 双栈（应答 v6 时可用）
            "https://ip.gs",                // 1.78s 双栈
            "https://ifconfig.me/ip",       // 2.64s 双栈
        };

        private const int PingTimeoutMs = 1000;
        /// <summary>TCP 兜底握手的超时（比 ping 略短：握手要么很快要么压根不通）。</summary>
        private const int TcpProbeTimeoutMs = 800;
        private const int HttpTimeoutMs = 3000;
        // 出口 IP 变化检测：10 分钟才查一次，所以「切换」最多滞后一个刷新周期 —— 这是刻意的，
        // 加频会让「轻」的定位失守。只记住上一次的 IP 与变化时刻，不引入任何新的外部服务。
        private string _publicIpPrev;
        private DateTime _publicIpChangedAt;

        // 地区缓存：按 IP 缓存 10 分钟（cip.cc 是单点小站，别刷它）。
        private string _geoIp;
        private string _geoLabel;
        private long _geoFetchedAtMs;

        private const int PublicIpRefreshMinutes = 10;  // re-lookup cadence on success
        // **经代理时不能等 10 分钟**（2026-11-16 实测）：加速器换节点后出口 IP 立刻就变了，
        // 但程序仍按 10 分钟节奏查，点了刷新也只影响「下一次允许查询」的时间戳 ——
        // 用户看到的是「换了节点 IP 不跟」。代理态下改成 15 秒一轮，换节点十几秒内自动跟上。
        //
        // 但「每 15 秒一次」不能长时间跑：那是 240 次/小时、5760 次/天，而且几乎全打在
        // 列表里第一个成功的端点上 —— 这些多是社区/个人维护的免费服务，受不了（2026-11-17 讨论）。
        // 所以改成**阶梯**：代理刚生效/刚换 IP 时用 15s 跟紧（换节点的高发窗口），
        // 稳定下来后放宽到 30s、再到 60s 封顶；一旦 IP 变了（说明换了节点）立刻回到 15s。
        private const int ProxyRefreshMs = 15_000;      // 阶梯第一档（紧跟随）
        private const int ProxyRefreshMidMs = 30_000;   // 第二档
        private const int ProxyRefreshSlowMs = 60_000;  // 封顶（约 60 次/小时）
        private const int ProxyFastStreak = 8;          // 前 8 次（约 2 分钟）保持 15s
        private const int ProxyMidStreak = 20;          // 之后到第 20 次用 30s
        // 失败后的重试节奏：**前几次快速重试，之后退回 60 秒**（2026-11-16 修「首次运行有概率
        // 看不到公网 IP」）。原来失败一次就固定等 60 秒：VM 刚开机时网络栈还没就绪，
        // 3 个端点 9 秒内全超时 → 界面接下来整整一分钟都是「—」，看起来像功能坏了。
        // 现在 3s → 6s → 12s → 24s → 48s → 60s 封顶，网络一就绪就能补上。
        private const int PublicIpRetrySeconds = 60;    // 退避上限
        private const int PublicIpFirstRetryMs = 3000;  // 首次失败后的等待

        // Written by SystemSampler (taskbar STA thread) every tick; read by the poll thread.
        private volatile NetworkInterface _adapter;
        // 每次适配器变更（断网置空/换卡/重连）递增：在飞的公网 IP/地区端点循环发现它变了就停，
        // 不再去试下一个端点，避免离线时「3s 超时 × 多端点」把状态发布拖后几十秒。
        private volatile int _adapterEpoch;
        private readonly AutoResetEvent _pollWake = new AutoResetEvent(false);
        private readonly ManualResetEvent _proxyWatchStop = new ManualResetEvent(false);
        private readonly Thread _pollThread;
        private volatile bool _stopping;
        // 设置 → 采样项目 → 网络 → 公网 IP switch (default on) — written by SystemSampler's
        // per-tick hand-off, read by the poll thread. Off = NOTHING goes to the public
        // internet: neither the what-is-my-ip HTTP lookups nor the 公网延迟 ICMP probe
        // (the gateway ping is LAN-only and unaffected).
        private volatile bool _publicIpLookupEnabled = true;
        // The latest published set — whole-instance swap, never mutated in place.

        // 系统代理（「设置 → 网络和 Internet → 代理」/ Clash Verge 的「系统代理」开关）：
        // 开着的表现是 HKCU\...\Internet Settings 的 ProxyEnable=1 + ProxyServer=host:port。
        // 这种模式下没有隧道网卡，流量照走物理网卡 —— 但用户对不上账单时要知道这层存在。
        private static string SystemProxyNote()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (key == null) return null;
                    object enable = key.GetValue("ProxyEnable");
                    if (!(enable is int) || (int)enable == 0) return null;
                    string server = key.GetValue("ProxyServer") as string;
                    return string.IsNullOrEmpty(server) ? "系统代理" : "系统代理 " + server;
                }
            }
            catch { return null; }   // 读不到就当没代理：提示是锦上添花，不值得为它报错
        }

        private volatile NetInfo _latest = NetInfo.Empty;

        // ---- poll-thread state (single-threaded below) ----
        // The WLAN client handle is opened ONLY inside TryQueryWifiLive (open → query → close
        // in one go) and Zero at all other times. WlanOpenHandle / WlanQueryInterface /
        // WlanGetNetworkBssList are location-sensitive on Win10+ — any call lights the taskbar
        // location indicator. We touch them only after the user has opened the Network panel
        // (RequestWifiDetails → _wifiWanted/_wifiDetailsRequested): on open (cache stale) and,
        // once opened, on a network change to force-refresh the SSID (2026-12-14)，never on
        // the idle poll path before the panel was ever opened.
        private IntPtr _wlan;               // WLAN client handle; Zero except inside TryQueryWifiLive
        private bool _wlanUnavailable;      // wlanapi.dll missing (Server Core) → never retry
        private string _adapterId;          // last-seen adapter Id (a change re-fetches the public IP)
        private string _lastLocalIp;        // 上一次的本地 IP —— 变了说明换了网段（换路由器/换热点）
        private string _publicIp;           // last successful lookup (kept across later failures)
        private string _publicIpV6;         // same, IPv6
        private long _publicIpNextTryMs;    // Stopwatch-ms timestamp of the next allowed lookup

        // 用户点刷新后的「急促档」截止：这段时间内公网 IP 每秒重查。
        // 没有它时，点完刷新若恰好赶上刚查过，要等整个 cadence（代理下最长 60s）才见新 IP
        // ——2026-11-23 实测最坏一次等了 15 秒。
        private long _burstUntilMs;

        // ---- on-demand Wi-Fi details (location-sensitive; queried only when a panel opens) ----
        // Poll-thread-private cache; no synchronization — the UI thread sees results only via the
        // _latest NetInfo copy. Keyed by adapter Id, NOT SSID: SSID itself needs wlanapi to read,
        // so keying on it would force a query on every open. A same-adapter SSID roam is invisible
        // without a query; WifiCacheTimeoutMs bounds that staleness.
        private sealed class WifiCache
        {
            public string AdapterId;                     // NetworkInterface.Id this cache is for
            public WlanInterop.WlanConnectionInfo Info;  // the queried SSID/PHY/rates/band/width
            public long RefreshedAtMs;                   // Stopwatch-ms of the query
        }
        private WifiCache _wifiCache;
        // 2026-11-30 实测：同一网卡换 WiFi（SSID 变了）名称不变 —— 原来缓存 5 分钟。
        // 缩短到 60 秒；点「刷新」还会强制作废（见 RequestImmediateRefresh）。
        private const long WifiCacheTimeoutMs = 60_000L;
        private long _lastRefreshLogMs;                 // 催探测日志去重（800ms 窗口）
        private volatile bool _wifiDetailsRequested;     // UI thread sets; poll thread reads-and-clears
        // 2026-12-14：切 WiFi（同一块网卡 Id 不变、SSID 变了）时按 adapter Id 命中旧缓存 → 名称不跟。
        // 面板打开过（_wifiWanted）后，NetworkAddressChanged 置 _wifiRefreshPending，下一拍强制重查；
        // 从未打开过网络面板时不主动碰位置敏感的 wlanapi。
        private volatile bool _wifiWanted;
        private volatile bool _wifiRefreshPending;

        /// <summary>唯一实例：面板上的「立即刷新」按钮要用它（见 <see cref="RequestImmediateRefresh"/>）。</summary>
        public static NetInfoSampler Current { get; private set; }

        public NetInfoSampler()
        {
            Current = this;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            _pollThread = new Thread(PollLoop) { IsBackground = true, Name = "NetInfoSampler" };
            _pollThread.Start();
            var proxyWatch = new Thread(ProxyWatchLoop) { IsBackground = true, Name = "SystemProxyWatch" };
            proxyWatch.Start();
        }

        // 系统代理开关监视：轮询循环在代理态公网 IP 查询里可能阻塞数秒（实测最长 7.7s），
        // 只在 PollOnce 顶读注册表会把「开/关代理」拖到阻塞结束、界面慢半拍。单开轻量线程
        // 每 250ms 读一次 Internet Settings，发现变化立刻打断在飞查询并唤醒轮询，
        // 让「经代理」提示与出口 IP 立即跟上（2026-12-14 实测：开关代理要跟上）。
        private void ProxyWatchLoop()
        {
            string lastSys = SystemProxyNote();
            while (!_stopping)
            {
                if (_proxyWatchStop.WaitOne(250)) return;
                if (_stopping) return;
                string cur = SystemProxyNote();
                if (string.Equals(cur, lastSys, StringComparison.Ordinal)) continue;
                lastSys = cur;
                // 若轮询线程已经先一步采纳了新状态（_lastProxyNote 一致），不必再打断。
                string effective = NetSampler.TunnelAdapterName ?? cur;
                if (string.Equals(effective, _lastProxyNote, StringComparison.Ordinal)) continue;
                // 旧网络/旧代理在飞的 HTTP/Ping 结果作废：走统一的外部变化刷新信号。
                SignalExternalRefresh();
            }
        }

        // 切 WiFi / 断线重连 / DHCP 换址都会触发：旧网络在飞的公网 IP/地区查询作废并打断
        // （否则旧周期 HTTP 超时会把新 SSID 与本地 IP 的发布拖后十几秒，2026-12-14 实测约 20s），
        // 面板打开过时强制重查 WiFi 详情（绕过按 adapter Id 的 60s 缓存）。
        private void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            if (_wifiWanted) _wifiRefreshPending = true;
            SignalExternalRefresh();
        }

        // 所有「外部状态变了」的自动触发（网络地址变化 / 系统代理开关 / 适配器切换）与
        // 刷新图标点击共用这一条立即重查链路：递增 epoch 让在飞端点循环立刻停手、打断
        // 在飞 HTTP/Ping、清失败退避并唤醒轮询线程，下一拍 PollOnce 立刻按新状态重查。
        // 注意：图标转圈/3s 冷却/「正在检测…」宽限属于用户点击的 UI 反馈，不在此处触发。
        private void SignalExternalRefresh()
        {
            _adapterEpoch++;
            _publicIpNextTryMs = 0;
            _publicIpFailStreak = 0;
            _geoFetchedAtMs = 0;
            AbortInFlight();
            _pollWake.Set();
        }

        /// <summary>把下一次公网 IP 查询与地区查询都拉到现在：不改变任何节奏常量，
        /// 只是让轮询线程下一拍立刻重查（原先要等最多 10 分钟）。UI 线程可安全调用。
        /// 刷新图标 / 打开网络面板走这里；与自动触发共用 SignalExternalRefresh（会打断在飞查询）。</summary>
        public void RequestImmediateRefresh(string source = "刷新按钮")
        {
            _geoFetchedAtMs = 0;        // 地区缓存一起作废，IP 没变也会重取
            _proxyStreak = 0;           // 用户正在盯着看：回到最紧的 15s 档（不然可能还是 60s）
            _burstUntilMs = (Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency) + 10_000;
            NetHealth.InvalidateGatewayCache();     // 网关/DNS 也一起重取（原来要等 300 秒）
            _wifiCache = null;                       // WiFi 详情（SSID）也重查，别拿一分钟前的
            _wifiDetailsRequested = true;
            _wifiWanted = true;
            // 2026-12-14：与自动触发统一——epoch++、清退避、打断在飞查询、唤醒轮询，
            // 否则在代理态慢查询（实测 7.7s）阻塞期间点刷新图标要等旧查询结束才生效。
            SignalExternalRefresh();
            // 2026-11-29（实测）：打开面板与点刷新都会催探测，日志连成一片。
            //   ① 后面加括号写明来源；② 800ms 内重复请求只记一行（动作照做，只是不重复刷日志）。
            long nowMsReq = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
            if (nowMsReq - _lastRefreshLogMs >= 800)
            {
                _lastRefreshLogMs = nowMsReq;
                Logger.Debug(Logger.LogChannel.Net,
                    $"催探测（来源：{source}）——公网 IP 与地区缓存已作废，接下来 10 秒每秒重查");
            }
        }

        /// <summary>The adapter to inspect (NetSampler's current selection), or null.</summary>
        public NetworkInterface Adapter
        {
            set
            {
                NetworkInterface prev = _adapter;
                if (ReferenceEquals(prev, value)) return;
                if (value != null && prev != null && value.Id == prev.Id)
                {
                    _adapter = value;   // 同一张网卡换新实例（周期刷新）：不打断在飞探测
                    return;
                }
                _adapter = value;
                // 断网（null）/ 换卡 / 重连：打断在飞的 HTTP/Ping 等待，并让下一拍立刻重查。
                // 否则离线时公网 IP 的「3s 超时 × 多端点」会把新状态发布拖后几十秒
                // —— 2026-12-14 实测断 Wi-Fi 后约 30 秒才断网，主因之一。
                _wifiCache = null;                       // 换了网卡，旧 WiFi 详情不再适用
                if (_wifiWanted && value != null) _wifiRefreshPending = true;  // 新网卡 SSID 立刻重查
                SignalExternalRefresh();
            }
        }

        /// <summary>Whether the public-internet probes run (设置 → 采样项目 → 网络 → 公网 IP;
        /// default on): the what-is-my-ip HTTP lookups AND the 公网延迟 ICMP ping. One
        /// volatile write — cheap enough for the per-second hand-off. 开关变化时走统一
        /// 刷新信号（打断在飞查询/唤醒轮询），关掉时界面立刻清空而不是等旧查询超时。</summary>
        public bool PublicIpLookupEnabled
        {
            set
            {
                if (_publicIpLookupEnabled == value) return;
                _publicIpLookupEnabled = value;
                SignalExternalRefresh();
            }
        }

        /// <summary>The latest published set (never null). One volatile read — cheap enough
        /// for the per-second SystemSampler tick.</summary>
        public NetInfo Sample() => _latest;

        public bool Shutdown()
        {
            _stopping = true;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _proxyWatchStop.Set();
            _pollWake.Set();
            AbortInFlight();                 // 先打断网络等待，线程才能立刻退出

            // 只等 250ms —— 这个线程末尾**没有任何清理**（唯一的语句是一条 Debug 日志），
            // 而 SRUM 注销是 SamplingController 在调用本方法之前自己做的。
            // 以前等 1000ms：一旦此刻正卡在 DNS 解析或 ICMP 里（Abort/Dispose 都断不掉），
            // 退出就要多等 1 秒，还会连带让 SamplingController 报「采样线程停止等待超时」
            // （2026-11-16 VM 日志：6 次退出里 1 次 1016ms）。
            // 线程是后台线程，进程退出时自然结束，不需要为它阻塞界面。
            bool stopped = _pollThread.Join(250);
            if (!stopped) Logger.Debug(Logger.LogChannel.Net, "NetInfoSampler 未在 250ms 内退出——后台线程会在进程结束时结束");
            else Logger.Debug(Logger.LogChannel.Net, "NetInfoSampler 已停止");
            return true;                     // 对调用方而言「停止已完成」，不再等待
        }

        /// <summary>打断正在进行的公网 IP 查询（退出时用）。可从任意线程安全调用。</summary>
        private void AbortInFlight()
        {
            try { _reqV4InFlight?.Abort(); } catch { /* 网络请求已取消 */ }
            try { _reqV6InFlight?.Abort(); } catch { /* 网络请求已取消 */ }
            try { _reqGeoInFlight?.Abort(); } catch { /* 网络请求已取消 */ }
            // 文档：Ping.SendAsyncCancel 只取消待处理的异步请求；本采样器用的是同步
            // Ping.Send(String, Int32)，所以这里只能靠 Dispose 释放句柄来打断阻塞
            // （实测有效，属实现行为；注释明示，不依赖 SendAsyncCancel）。
            try { _pingInFlight?.Dispose(); } catch { /* 对象可能已释放 */ }
        }

        /// <summary>Called from the UI thread when the Network detail panel opens. The next
        /// poll tick refreshes the Wi-Fi cache IF it is stale (wrong adapter / timed out);
        /// a fresh cache is reused without any wlanapi call. Thread-safe (single volatile
        /// write). Marks the panel as having been opened, which also enables force re-query
        /// of the SSID on subsequent network changes (Wi-Fi switch / reconnect).</summary>
        public void RequestWifiDetails()
        {
            _wifiWanted = true;
            _wifiDetailsRequested = true;
        }

        private void PollLoop()
        {
            try
            {
                while (!_stopping)
                {
                    long started = Stopwatch.GetTimestamp();
                    try { PollOnce(); }
                    catch { /* never die — stale values for one cycle beat an empty band */ }

                    long elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency;
                    int delay = (int)(1000 - elapsedMs);
                    _pollWake.WaitOne(delay < 250 ? 250 : delay);
                }
            }
            finally { Logger.Debug(Logger.LogChannel.Net, "NetInfoSampler poll 线程已退出"); }
        }

        private void PollOnce()
        {
            NetworkInterface nic = _adapter;
            if (nic == null)
            {
                _latest = NetInfo.Empty;
                return;
            }
            // 本拍开始时的"状态代"：代理开关 / 网络变化 / 换卡都会递增它，
            // 在飞的 HTTP/Ping 结果一旦发现代已变就作废提前返回，下一拍立刻按新状态重来。
            int cycleEpoch = _adapterEpoch;

            var info = new NetInfo
            {
                // 代理活动来源：优先隧道网卡（TUN 模式），否则看系统代理（PAC/HTTP 代理模式）。
                // 两条路径统计口径都没变 —— 数字仍是物理网卡字节数，这里只是告知用户「经代理」。
                // 隧道网卡（TUN）优先，否则读系统代理。当拍就算好，保证「关代理」立刻反映（不挂粘滞）。
                // （原来多写了一次 ?? SystemProxyNote()，第二个永远取不到 —— 已删。）
                ProxyNote = NetSampler.TunnelAdapterName ?? SystemProxyNote(),
            };

            // 提示状态在**建 info 时就算好**：这一拍会被发布两次（早快照 + 探测后快照），
            // 若只在第二次里设，UI 每秒会收到「false → true」—— 那就是闪烁的根源。
            _proxyHintOn = info.ProxyNote != null;
            info.ShowRefreshHint = _proxyHintOn;
            // On-demand Wi-Fi: 面板打开（_wifiDetailsRequested）或网络变化（_wifiRefreshPending，
            // 仅当面板打开过 _wifiWanted）时触发；网络变化强制绕过 60s 缓存重查，否则切 WiFi
            // 后同一块网卡命中旧缓存会一直显示旧 SSID。这是轮询路径上唯一可能碰位置敏感 wlanapi 的地方。
            bool forceWifi = false;
            if (_wifiRefreshPending)
            {
                _wifiRefreshPending = false;
                forceWifi = _wifiWanted;
            }
            if (_wifiDetailsRequested || forceWifi)
            {
                _wifiDetailsRequested = false;   // clear first: a failed cycle must not retry forever
                TryRefreshWifiCache(nic, forceWifi);
            }
            FillConnection(nic, info);
            IPAddress gateway = FillAddresses(nic, info, out bool hasGlobalV6);

            // 公网 IP lookup switched off (设置 → 采样项目 → 网络): never touch the HTTP
            // endpoints (the 公网延迟 probe below is gated on the same flag), and drop any
            // cached address so both publications below render
            // "—"/collapse at once; the next-try timestamp resets so a re-enable
            // fetches immediately instead of waiting out the old refresh cadence.
            if (!_publicIpLookupEnabled)
            {
                _publicIp = null;
                _publicIpV6 = null;
                _publicIpNextTryMs = 0;
            }

            // Publish the fast local facts (type/SSID/rate/local IP + the cached public
            // IPs) BEFORE the slow probes below: on the first cycle those take seconds
            // (2× ICMP ≤1s each, then up to 3 HTTP endpoints × HttpTimeoutMs per stack),
            // and until the first publication the panel renders NetInfo.Empty — "未连接"
            // on a perfectly healthy connection. The copy keeps the publication immutable
            // while this instance gets its slow fields filled in.
            info.PublicIp = _publicIp;
            info.PublicIpPrev = _publicIpPrev;
            info.PublicIpChangedAt = _publicIpChangedAt;
            info.GeoLabel = _geoLabel;
            info.PublicIpV6 = hasGlobalV6 ? _publicIpV6 : null;

            // **延迟也要带上上一轮的值**：这一拍的 ICMP 探测在下面几十毫秒后才完成，
            // 而 NetInfo 是结构体，新建时 GatewayRttMs/PublicRttMs 默认是 -1。
            // 以前这里直接发布 → UI 每秒刷新时大多撞上"还没探测"的那一版，于是延迟显示 "—"
            // （宿主实测：采样层算出 4/37，UI 收到 -1；虚拟机轮询节奏不同所以看着正常）。
            // 先填上次的有效值并标 stale，探测完成后下面会覆盖成最新值。
            info.GatewayRttMs = _gwLast;
            info.GatewayRttStale = _gwLast >= 0 && _gwLastStale;
            info.PublicRttMs = _pubLast;
            info.PublicRttStale = _pubLast >= 0 && _pubLastStale;

            _latest = info.ShallowCopy();

            // The two latency probes (named ProbeRttMs — "Ping" would collide with the type).
            // ICMP needs no elevation (the app is elevated anyway). The gateway probe is
            // LAN-only and always runs; the 公网延迟 probe shares the 公网 IP switch — off
            // = the app sends no traffic to the public internet at all.
            // 延迟：3 次滑动窗口取中位数（抹掉抖动），失败时沿用上一次有效值并标 stale。
            info.GatewayRttMs = ProbeSmooth(gateway != null ? gateway.ToString() : null,
                                            _gwSamples, ref _gwLast, out bool gwStale, out bool gwTcp,
                                            allowTcpFallback: false);   // 网关通常不开 443，不做 TCP 兜底
            info.GatewayRttStale = gwStale;
            info.GatewayRttViaTcp = gwTcp;

            bool pubStale = false, pubTcp = false;
            info.PublicRttMs = _publicIpLookupEnabled ? ProbePublic(out pubStale, out pubTcp) : -1;
            info.PublicRttStale = _publicIpLookupEnabled && pubStale;
            info.PublicRttViaTcp = _publicIpLookupEnabled && pubTcp;

            // 记住本轮真实状态，供下一次「快发布」沿用（避免 ~ 与正常值来回跳）
            _gwLastStale = gwStale;
            _pubLastStale = pubStale;

            if (nic.Id != _adapterId)
            {
                _adapterId = nic.Id;
                _publicIpNextTryMs = 0;
                _geoFetchedAtMs = 0;
                _proxyStreak = 0;
                NetHealth.InvalidateGatewayCache();
            }
            // 2026-11-30（实测）：
            // 同一块网卡换到另一个网段时适配器 Id 不变，但本地 IP 会变 —— 这里也作废网关缓存。
            if (!string.IsNullOrEmpty(info.LocalIp) && !string.Equals(info.LocalIp, _lastLocalIp, StringComparison.Ordinal))
            {
                if (_lastLocalIp != null)
                {
                    // 2026-12-01（实测）：
                    // 换热点/换路由器时适配器 Id 不变、只有本地 IP 变 —— 这里顺带把 WiFi 详情
                    // 缓存也作废，并立刻重查一次，界面无需手动刷新。
                    Logger.Debug(Logger.LogChannel.Net,
                        $"本地 IP 变化 {_lastLocalIp} → {info.LocalIp}——网关/DNS 与 WiFi 详情缓存作废");
                    NetHealth.InvalidateGatewayCache();
                    _wifiCache = null;
                    _wifiDetailsRequested = true;
                    // 换网段 = 换出口：公网 IP / 地区立刻重查（不能只等地址事件；事件漏了也要跟上）。
                    _publicIpNextTryMs = 0;
                    _geoFetchedAtMs = 0;
                    _proxyStreak = 0;
                }
                _lastLocalIp = info.LocalIp;
            }
            // 开 / 关代理都会换出口 IP：状态一变就立刻重查，不等 10 分钟节奏，也不等用户点刷新。
            if (!string.Equals(info.ProxyNote, _lastProxyNote, StringComparison.Ordinal))
            {
                _lastProxyNote = info.ProxyNote;
                _publicIpNextTryMs = 0;
                _geoFetchedAtMs = 0;      // 换出口了，地区也跟着重取
                _proxyStreak = 0;         // 刚开关代理：回到最紧的 15s 档
                Logger.Debug(Logger.LogChannel.Net, info.ProxyNote == null
                    ? "代理已关闭——立即重查出口 IP"
                    : $"代理已启用（{info.ProxyNote}）——立即重查出口 IP");
            }
            long nowMs = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
            // 本拍开始后代理/网络已变化：本拍作废，别用旧状态去发新查询（下一拍立刻重来）。
            if (cycleEpoch != _adapterEpoch) return;
            if (_publicIpLookupEnabled && nowMs >= _publicIpNextTryMs)
            {
                string ip = FetchPublicIp(!string.IsNullOrEmpty(_lastProxyNote));
                if (cycleEpoch != _adapterEpoch) return;   // 查询途中代理/网络又变：结果作废
                // The v6 lookup is skipped entirely without a global v6 address — otherwise
                // a v4-only machine would eat up to 3 endpoints × HttpTimeoutMs of blocking
                // on this thread every retry cycle for a value that can never exist.
                // 2026-12-01（实测）：把"本机有没有全局 v6 地址"
                // 与"v6 查询结果"各记一行 —— 否则分不清是网络没有 v6，还是查询失败。
                string ip6 = null;
                if (!hasGlobalV6)
                {
                    Logger.Debug(Logger.LogChannel.Net, "[IPv6] 本机无全局 v6 地址 —— 跳过查询（该行隐藏）");
                }
                else
                {
                    ip6 = FetchPublicIpV6();
                    if (cycleEpoch != _adapterEpoch) return;   // 查询途中代理/网络又变：结果作废
                    Logger.Debug(Logger.LogChannel.Net, ip6 == null
                        ? "[IPv6] 有 v6 地址但端点全失败（行隐藏；代理/防火墙挡住 v6 直连时常见）"
                        : "[IPv6] 查询成功 " + ip6);
                }
                if (ip != null || ip6 != null)
                {
                    _publicIpFailStreak = 0;
                    // 节奏：直连 10 分钟；经代理走阶梯（15s → 30s → 60s 封顶）。
                    // 只有 **v4 真的拿到值** 才升一档 —— v6 成功但 v4 失败时不该被判成「稳定」，
                    // 否则会一路放宽到 60 秒，而 v4 其实一直没查到。
                    bool viaProxy = !string.IsNullOrEmpty(_lastProxyNote);
                    long cadence;
                    if (!viaProxy)
                    {
                        cadence = PublicIpRefreshMinutes * 60_000L;   // 直连：10 分钟
                    }
                    else
                    {
                        if (ip != null) _proxyStreak++;
                        cadence = _proxyStreak <= ProxyFastStreak ? ProxyRefreshMs
                                : _proxyStreak <= ProxyMidStreak ? ProxyRefreshMidMs
                                : ProxyRefreshSlowMs;
                    }
                    // 用户刚点过刷新：10 秒内无视阶梯，每秒重查（最多多打 10 个请求）
                    if (nowMs < _burstUntilMs && cadence > 1000) cadence = 1000;
                    _publicIpNextTryMs = nowMs + cadence;
                }
                else
                {
                    // 指数退避：3s、6s、12s、24s、48s、60s（封顶）
                    _publicIpFailStreak = Math.Min(_publicIpFailStreak + 1, 6);
                    long backoff = PublicIpFirstRetryMs << (_publicIpFailStreak - 1);
                    _publicIpNextTryMs = nowMs + Math.Min(backoff, PublicIpRetrySeconds * 1000L);
                    if (_publicIpFailStreak <= 3)
                        Logger.Debug(Logger.LogChannel.Net, $"公网 IP 查询失败（连续第 {_publicIpFailStreak} 次）"
                                   + $"——{Math.Min(backoff, PublicIpRetrySeconds * 1000L) / 1000} 秒后重试");
                }
                if (ip != null)
                {
                    if (_publicIp != null && !string.Equals(_publicIp, ip, StringComparison.Ordinal))
                    {
                        _publicIpPrev = _publicIp;
                        _publicIpChangedAt = DateTime.UtcNow;
                        // 出口变了 = 多半刚换节点：回到最紧的 15s 档，好让后面这次切换跟得上。
                        // （换节点不改系统代理配置，所以「代理状态变化」那条路径不会触发，
                        //  必须在这里单独清零 —— 否则会一路按 60 秒查，用户觉得"换节点不跟"。）
                        _proxyStreak = 0;
                        Logger.Debug(Logger.LogChannel.Net, "出口 IP 已变化——查询节奏回到 15 秒档");
                    }
                    _publicIp = ip;
                }
                if (ip6 != null) _publicIpV6 = ip6;
            }
            if (!hasGlobalV6) _publicIpV6 = null;   // v6 went away — don't show a stale one
            // 本拍期间断网（Adapter 置空）或换卡：不再发起地区查询，旧结果作废并立刻发布空态，
            // 别把断网前的 ConnectionType 又写回 _latest（否则 UI 要等下一轮才知道断开）。
            NetworkInterface curAdapter = _adapter;
            if (curAdapter == null)
            {
                _latest = NetInfo.Empty;
                return;
            }
            if (curAdapter.Id != nic.Id || cycleEpoch != _adapterEpoch) return;
            MaybeFetchGeo(nowMs);                   // 地区：失败静默，不影响 IP
            curAdapter = _adapter;
            if (curAdapter == null)
            {
                _latest = NetInfo.Empty;
                return;
            }
            if (curAdapter.Id != nic.Id || cycleEpoch != _adapterEpoch) return;
            info.PublicIp = _publicIp;
            info.PublicIpPrev = _publicIpPrev;
            info.PublicIpChangedAt = _publicIpChangedAt;
            info.GeoLabel = _geoLabel;
            info.PublicIpV6 = _publicIpV6;
            info.ShowRefreshHint = _proxyHintOn;   // 与早发布取同一个值

            _latest = info;
        }
    }
}
