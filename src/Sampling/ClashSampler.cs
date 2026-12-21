// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace task_monitor
{
    /// <summary>
    /// One process's proxied-traffic rate as reported by the Clash/Mihomo core — one row
    /// per exe path, already aggregated and diffed to bytes/s. Published by
    /// <see cref="ClashSampler"/> inside a whole-instance list swap (never mutated after
    /// publication), read on the taskbar STA thread.
    /// </summary>
    internal sealed class ClashProcessTraffic
    {
        public string Path;     // full exe path (the core's metadata.processPath)
        public string Name;     // metadata.process (usually the exe filename); may be empty
        public double UpBps;    // upload bytes/s
        public double DownBps;  // download bytes/s
    }

    /// <summary>
    /// Per-process traffic of the connections a Clash/Mihomo core proxies, polled from its
    /// external controller — the REST equivalent of what sparkle does over the
    /// <c>/connections</c> WebSocket: the endpoint returns the same snapshot shape
    /// (<c>{downloadTotal, uploadTotal, connections[]}</c>) where each connection carries
    /// CUMULATIVE <c>upload</c>/<c>download</c> bytes and <c>metadata.process</c> /
    /// <c>metadata.processPath</c> (populated only when the core's
    /// <c>find-process-mode</c> isn't off). Speeds come from differencing each connection's
    /// counters between consecutive polls (keyed by connection id) over the measured
    /// interval, then summing per process path — sparkle's exact algorithm
    /// (its connections.tsx: Δbytes × 1000/interval, clamped ≥ 0, grouped by process).
    ///
    /// REST polling was chosen over the WebSocket push: the data is identical for this
    /// diff-based use, net48's <see cref="HttpWebRequest"/> +
    /// <see cref="DataContractJsonSerializer"/> cover it with zero new packages, and a
    /// stateless per-poll fetch is self-healing (no reconnect logic) — the same
    /// background-thread pattern as <see cref="NetInfoSampler"/>: slow network work off
    /// the taskbar STA thread, ~1 Hz, never throws, a failed cycle just keeps the
    /// previous publication for a few cycles before decaying to empty.
    ///
    /// The endpoint arrives via <see cref="SetEndpoint"/> (written by SystemSampler every
    /// tick, a cheap volatile pair); a null/empty address idles the loop with zero network
    /// activity (the 网络-sampling-off path — SystemSampler otherwise substitutes
    /// <see cref="DefaultAddress"/> for an unset user value), and an endpoint change resets
    /// the diff baselines so no stale delta leaks across cores. SRUM stays the per-process
    /// source for direct traffic — these rows are
    /// appended to the Network detail list as SEPARATE "Clash"-tagged rows (no dedup, no
    /// overlay — see ProcessNetSampler.Sample), because under a system proxy SRUM can't
    /// attribute the loopback traffic at all and under TUN both sources see the same bytes.
    /// </summary>
    internal sealed class ClashSampler
    {
        // Clash for Windows / Clash Verge / 各家面板的默认控制端口；用户没填地址时用它。
        public const string DefaultAddress = "127.0.0.1:9090";

        // ---- 自动探测 GUI 的真实 external-controller ----
        // 背景：mihomo 文档里的 `external-controller: 127.0.0.1:9090` 只是**示例值**，
        // 各类 GUI 的实际行为差别很大：
        //   · Clash Verge (Rev)：默认为 **127.0.0.1:9097**（2026-12-09 核对上游源码
        //     clash-verge-rev/src-tauri/src/config/clash.rs，mixed-port=7897、
        //     external-controller=9097）；部分版本改成随机端口，或只开命名管道
        //     external-controller-pipe。
        //   · Clash for Windows：默认 127.0.0.1:9090，可在界面里改。
        //   · FlClash：默认混合端口 7890、控制端口 9090（官方 FAQ）。
        //   · Mihomo Party：默认 9090，也可能改。
        // 于是「默认值连不上」成了常态：功能看起来开了，实际永远读不到数据。
        // 这里在跑第一次轮询之前扫一遍各 GUI 的配置文件，把真实的 controller
        // （以及 secret）读出来 —— 用户零配置即可用；读不到就退回 DefaultAddress。
        // 只读本地配置文件，不发任何网络请求，不碰注册表。

        /// <summary>各 GUI 可能写 external-controller 的配置文件（按探测优先级）。</summary>
        private static List<string> GuiConfigCandidates()
        {
            var list = new List<string>();
            string roaming = null, local = null, userProfile = null;
            try { roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); } catch { /* 系统目录不可用 */ }
            try { local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } catch { /* 系统目录不可用 */ }
            try { userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } catch { /* 系统目录不可用 */ }

            if (!string.IsNullOrEmpty(roaming))
            {
                // Clash Verge Rev
                list.Add(Path.Combine(roaming, "io.github.clash-verge-rev.clash-verge-rev", "clash-verge.yaml"));
                // 旧版 Clash Verge
                list.Add(Path.Combine(roaming, "clash-verge", "clash-verge.yaml"));
                // Mihomo Party
                list.Add(Path.Combine(roaming, "Mihomo Party", "config.yaml"));
            }
            if (!string.IsNullOrEmpty(userProfile))
            {
                // Clash for Windows
                list.Add(Path.Combine(userProfile, ".config", "clash", "config.yaml"));
                // 原生 mihomo
                list.Add(Path.Combine(userProfile, ".config", "mihomo", "config.yaml"));
            }
            if (!string.IsNullOrEmpty(local))
            {
                list.Add(Path.Combine(local, "io.github.clash-verge-rev.clash-verge-rev", "clash-verge.yaml"));
            }
            return list;
        }

        /// <summary>从 YAML 文本里读一个顶层标量键（取第一个匹配）。
        /// 只处理 key: value / key: "value" / key: 'value'，够读 controller/secret。</summary>
        private static string ReadScalar(string yaml, string key)
        {
            if (string.IsNullOrEmpty(yaml)) return null;
            foreach (string raw in yaml.Split('\n'))
            {
                string s = raw.TrimEnd('\r').TrimStart();
                if (s.Length == 0 || s[0] == '#') continue;
                if (!s.StartsWith(key + ":", StringComparison.Ordinal)) continue;

                string v = s.Substring(key.Length + 1).Trim();

                // 去掉行内注释：YAML 规则是「**空格后的 #** 才算注释」，
                // 所以 secret: ab#cd 里的 # 是密钥的一部分，不能截断。
                // 同时仍要尊重引号："a # b" 整个是值。
                var sb = new StringBuilder(v.Length);
                bool inS = false, inD = false;
                for (int i = 0; i < v.Length; i++)
                {
                    char c = v[i];
                    if (c == '\'' && !inD) { inS = !inS; sb.Append(c); continue; }
                    if (c == '"' && !inS) { inD = !inD; sb.Append(c); continue; }
                    // 只有「前面是空白（或行首）+ #」才是注释起点
                    if (c == '#' && !inS && !inD && (i == 0 || char.IsWhiteSpace(v[i - 1]))) break;
                    sb.Append(c);
                }
                v = sb.ToString().Trim().Trim('\'', '"').Trim();
                if (v.Length > 0) return v;
            }
            return null;
        }

        /// <summary>识别 GUI 模板里的 secret 占位符（不是真实密钥）。</summary>
        private static bool LooksLikePlaceholderSecret(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            string low = s.Trim().ToLowerInvariant();
            return low == "set-your-secret"
                || low == "your-secret"
                || low == "yoursecret"
                || low == "changeme"
                || low == "change-me"
                || low == "password"
                || low == "secret"
                || low == "your_secret"
                || low.StartsWith("set-your-", StringComparison.Ordinal)
                || low.StartsWith("your-", StringComparison.Ordinal)
                || low.Contains("placeholder");
        }

        /// <summary>探测 GUI 的 external-controller。null = 没找到可用的（退回默认值）。
        /// 只接受 host:port 形式的 TCP 地址；命名管道跳过（本采样器走 HTTP over TCP）。</summary>
        internal static string ProbeGuiController(out string secret)
        {
            secret = null;
            foreach (string path in GuiConfigCandidates())
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var fi = new FileInfo(path);
                    if (fi.Length <= 0 || fi.Length > 4 * 1024 * 1024) continue;

                    string yaml = File.ReadAllText(path);
                    string addr = ReadScalar(yaml, "external-controller");
                    if (string.IsNullOrEmpty(addr)) continue;

                    // 命名管道 / unix socket 一律跳过
                    if (addr.StartsWith("\\\\.\\", StringComparison.Ordinal)) continue;
                    if (addr.IndexOf(".sock", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                    // 必须是 host:port
                    int colon = addr.LastIndexOf(':');
                    if (colon <= 0) continue;
                    if (!int.TryParse(addr.Substring(colon + 1), out int port) || port <= 0 || port > 65535)
                        continue;

                    secret = ReadScalar(yaml, "secret");
                    string src = Path.GetFileName(Path.GetDirectoryName(path));
                    Logger.Info("Clash 集成：从 GUI 配置读到 external-controller = " + addr
                              + "（来源 " + src + "）"
                              + (string.IsNullOrEmpty(secret) ? "，无 secret" : "，含 secret"));
                    return addr;
                }
                catch { /* 单个文件读失败不影响下一个 */ }
            }
            return null;
        }


        // 超时跟着采样节奏走：固定 2.5 秒时，用户选 0.5 秒间隔 → 一次卡住要丢 5 拍。
        // 取 "两拍" 的长度并夹在 800~2500ms：1s→2000、2s→2500（下限 1 秒见 SetPollInterval）。
        /// <summary>设置页「测试连接」用固定超时（不跟采样节奏）。</summary>
        // 超时的上下限（轮询按间隔缩放，测试连接固定用上限）
        private const int MinHttpTimeoutMs = 800;
        private const int MaxHttpTimeoutMs = 2500;
        private const int DefaultHttpTimeoutMs = MaxHttpTimeoutMs;

        private int HttpTimeoutMs => Math.Max(MinHttpTimeoutMs, Math.Min(MaxHttpTimeoutMs, _pollMs * 2));

        // 关闭时打断在飞的请求：/connections 的超时是 2.5 秒，而退出只等 1 秒，
        // 不打断就会「ClashSampler 停止等待超时」、进程多留 1 秒（2026-11-16 VM 实测）。
        private volatile System.Net.HttpWebRequest _reqInFlight;
        // 速率归零后行仍保留的时长。定 60 秒是为了和 SRUM 行"进程活着就一直在"对齐 ——
        // 否则 Clash 行会闪进闪出（3s/8s 都试过，太短）。
        private const double GraceSeconds = 60.0;

        // 周期跟随全局采样间隔：原来写死 500ms，与界面刷新脱钩 ——
        // 全局 2 秒时白拉 4 倍请求，且速率窗口（半秒）与其它行（2 秒）口径不一致。
        private volatile int _pollMs = 1000;
        private const int MinPollMs = 1000;   // 与 SetPollInterval 的 1 秒下限一致（原 250）
        private const int MaxPollMs = 2000;

        /// <summary>由 SystemSampler 每拍同步一次：代理流量的采样节奏跟界面一致。</summary>
        public void SetPollInterval(int ms)
        {
            int clamped = Math.Max(MinPollMs, Math.Min(MaxPollMs, ms));
            if (clamped == _pollMs) return;
            _pollMs = clamped;
            _pollWake.Set();      // 立刻按新节奏排下一拍
        }
        // A failing endpoint keeps the last publication for this many consecutive cycles
        // (NetInfoSampler's "stale for one cycle" pattern), then decays to empty — a dead
        // core must not pin stale rates into the list forever.
        private const int MaxStaleFailures = 5;

        private static readonly ClashProcessTraffic[] Empty = new ClashProcessTraffic[0];

        // Written by SystemSampler (taskbar STA thread) every tick; read by the poll
        // thread. A torn address/secret pair for one poll is harmless (loopback).
        private volatile string _apiAddress;
        private volatile string _apiSecret;
        private readonly AutoResetEvent _pollWake = new AutoResetEvent(false);
        private readonly Thread _pollThread;
        private volatile bool _stopping;
        // The latest published per-path rates (never null). One volatile read per
        // SystemSampler tick.
        private volatile IReadOnlyList<ClashProcessTraffic> _latest = Empty;

        // ---- poll-thread state (single-threaded below) ----
        private string _endpointKey;                    // address+"\n"+secret last polled — a change re-baselines

        // ---------- 客户端能力探测（2026-12-08）----------
        // 有些定制/魔改 mihomo（如「飞鸟加速」）编译时关掉了进程查找：
        // /connections 能连、能读到域名和流量，但 metadata.process / processPath 恒为空。
        // 原来这种情况只会每 30 秒记一条「带进程路径 0 条」，用户看到的是"功能坏了"，
        // 却不知道是"客户端不给"。这里连续判空 3 轮后明确说一次，并给出可用的替代客户端。
        private int _noProcessStreak;
        private bool _noProcessHintLogged;
        private readonly Dictionary<string, (long Up, long Down)> _prevConn =
            new Dictionary<string, (long, long)>();     // connection id → last cumulative bytes
        private long _lastOkTicks;                      // Stopwatch timestamp of the previous successful poll (0 = none)
        private int _failCount;                         // consecutive failed polls at the current endpoint
        private long _lastFailLogTicks;
        private long _lastSumLogTicks;                         // Stopwatch timestamp of the last 30s summary log (0 = none)
        private sealed class PathState
        {
            public string Name;                         // best metadata.process seen so far
            public double UpBps, DownBps;               // latest summed rate
            public long LastActiveTicks;                // Stopwatch timestamp of the last nonzero rate
        }
        private readonly Dictionary<string, PathState> _paths =
            new Dictionary<string, PathState>(StringComparer.OrdinalIgnoreCase);

        public ClashSampler()
        {
            _pollThread = new Thread(PollLoop) { IsBackground = true, Name = "ClashSampler" };
            _pollThread.Start();
        }

        /// <summary>The endpoint to poll — controller address (host:port, with or without
        /// an http:// prefix; null/empty = off) and API secret (null/empty = none).
        /// Thread-safe (two volatile writes).</summary>
        /// <summary>探测过 GUI 配置的标记（每进程只探一次，避免每拍读文件）。</summary>
        private static bool _guiProbed;
        private static string _guiProbedAddress;
        private static string _guiProbedSecret;

        public void SetEndpoint(string address, string secret)
        {
            // 必须区分三种状态 ——
            //   null      = 集成已关闭 → 停止轮询（_apiAddress 置空）
            //   ""        = 开着但用户没填 → 探测 GUI 配置，读不到用默认
            //   有值      = 用户手填 → 照用，探测完全不介入
            // 原来 null 和 "" 都被当成「没填」，导致关掉集成后仍在每秒访问 9090。
            if (address == null)
            {
                _apiAddress = null;
                _apiSecret = secret;
                _noProcessStreak = 0;
                _noProcessHintLogged = false;
                return;
            }

            bool userProvided = !string.IsNullOrEmpty(address);
            if (!userProvided && !_guiProbed)   // 只有「开着但没填」才探测
            {
                _guiProbed = true;
                try
                {
                    string probed = ProbeGuiController(out string probedSecret);
                    if (!string.IsNullOrEmpty(probed))
                    {
                        _guiProbedAddress = probed;
                          // GUI 模板里的 secret 常是**占位符**
                          // （set-your-secret / your-secret / changeme），而实际内核可能没启用 secret。
                          // 带占位 secret 反而被拒（401），比空 secret 更糟 —— 这里识别一次（只做一次）。
                        if (!string.IsNullOrEmpty(probedSecret) && LooksLikePlaceholderSecret(probedSecret))
                        {
                            Logger.Info("Clash 集成：GUI 配置里的 secret 看起来是占位符（" + probedSecret
                                      + "），按空 secret 处理");
                            probedSecret = null;
                        }
                        _guiProbedSecret = probedSecret;
                    }
                    else
                    {
                        Logger.Info("Clash 集成：未在 GUI 配置里找到 external-controller，沿用默认 "
                                  + DefaultAddress + "（若你的客户端用命名管道，需在设置里手填 TCP 地址）");
                    }
                }
                catch { /* 输入不合法或客户端未运行 */ }
            }
            if (!userProvided)
            {
                // 用户没填：优先用 GUI 探测结果，其次用默认值
                address = !string.IsNullOrEmpty(_guiProbedAddress)
                    ? _guiProbedAddress
                    : DefaultAddress;
                if (string.IsNullOrEmpty(secret)) secret = _guiProbedSecret;
            }

            // 仅地址/密钥真变时才重做能力探测；SystemSampler 每拍都调本方法，
            // 无条件清零会让 _noProcessStreak 永远到不了阈值，提示永不触发。
            bool endpointChanged = _apiAddress != address || _apiSecret != secret;
            _apiAddress = address;
            _apiSecret = secret;
            if (endpointChanged)
            {
                _noProcessStreak = 0;
                _noProcessHintLogged = false;
            }
        }

        /// <summary>The latest published per-process proxy rates (never null). One
        /// volatile read — cheap enough for the per-second SystemSampler tick.</summary>
        public IReadOnlyList<ClashProcessTraffic> Latest => _latest;

        public bool Shutdown()
        {
            _stopping = true;
            _pollWake.Set();
            try { _reqInFlight?.Abort(); } catch { }   // 打断网络等待，线程立刻退出
            bool stopped = _pollThread.Join(1000);
            if (!stopped) Logger.Warn("ClashSampler 停止等待超时");
            else Logger.Debug("ClashSampler 已停止");
            return stopped;
        }

        private void PollLoop()
        {
            try
            {
                while (!_stopping)
                {
                    long started = Stopwatch.GetTimestamp();
                    try { PollOnce(); }
                    catch { /* never die — a bad cycle keeps the previous publication */ }

                    long elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency;
                    // 2026-12-02：连续失败要退避 —— 关掉代理后 9090 不在了，原来每 500ms 还在猛试
                    //（实测一个多小时里失败 900 多次，日志刷个不停）。失败 20 次后改成 30 秒试一次。
                    int interval = _failCount >= 20 ? 30_000 : _pollMs;
                    int delay = (int)(interval - elapsedMs);
                    _pollWake.WaitOne(delay < 120 ? 120 : delay);
                }
            }
            finally { Logger.Debug("ClashSampler poll 线程已退出"); }
        }

        /// <summary>字节/秒 → 可读文本（仅用于日志的 TOP3）。</summary>
        // 原来这里自己写了一遍 B/KB/MB 三档格式化，
        // 与 NetRateFormatter.Format 重复。改为直接调用统一实现（顺带补上 GB 档）。
        private static string NetRateText(double bps)
            => NetRateFormatter.Format((long)bps);

        private void PollOnce()
        {
            string address = _apiAddress;
            string secret = _apiSecret;

            if (string.IsNullOrWhiteSpace(address))
            {
                // Off — publish empty once and idle (no network at all).
                if (_latest.Count != 0) _latest = Empty;
                _prevConn.Clear();
                _paths.Clear();
                _endpointKey = null;
                _failCount = 0;
                _lastOkTicks = 0;
                return;
            }

            string key = address + "\n" + secret;
            if (key != _endpointKey)
            {
                // 2026-12-02：端点变化记一条，日志里就能对上"什么时候换成哪个地址"。
                Logger.Info(string.IsNullOrEmpty(_endpointKey)
                    ? "Clash 集成：开始读取 " + address
                    : "Clash 集成：端点切换 → " + address);
                // Endpoint changed — reset every baseline so the next publication can't
                // mix counters from two different cores.
                _endpointKey = key;
                _prevConn.Clear();
                _paths.Clear();
                _failCount = 0;
                _lastOkTicks = 0;
                _latest = Empty;
            }

            ConnectionsPayload payload;
            try { payload = Fetch(address, secret); }
            catch { payload = null; }
            if (payload == null)
            {
                // 首次失败记一条，之后每 10 分钟才记计数（挂一晚只有十来条，不是上百条）。
                long nowFail = Stopwatch.GetTimestamp();
                bool firstFail = _lastFailLogTicks == 0;
                if (firstFail
                    || (nowFail - _lastFailLogTicks) / (double)Stopwatch.Frequency >= 600)
                {
                    _lastFailLogTicks = nowFail;
                    if (firstFail)
                        Logger.Warn("Clash 集成：读取 /connections 失败（地址 " + address
                                  + "）—— 先按采样间隔重试，连续失败 20 次后改为 30 秒一次");
                    else
                        Logger.Warn("Clash 集成：仍连不上（已连续失败 " + (_failCount + 1)
                                  + " 次，地址 " + address + "）—— 后续每 10 分钟提示一次");
                }
                if (++_failCount >= MaxStaleFailures)
                {
                    _latest = Empty;
                    _prevConn.Clear();
                    _paths.Clear();
                    _lastOkTicks = 0;
                }
                return;
            }
            if (_failCount > 0)
            {
                Logger.Info("Clash 集成：恢复读取（此前连续失败 " + _failCount + " 次）");
                _failCount = 0;
                _lastFailLogTicks = 0;     // 复位：下次再断仍会立刻提示第一条
            }
            else _failCount = 0;

            long now = Stopwatch.GetTimestamp();
            double dt = _lastOkTicks != 0 ? (now - _lastOkTicks) / (double)Stopwatch.Frequency : 0.0;
            _lastOkTicks = now;

            // Difference each connection's cumulative counters against the previous poll
            // (keyed by connection id) and sum the per-path rates. A connection present
            // only in this poll just establishes its baseline (no spike from counting its
            // whole lifetime in one tick); one that vanished mid-interval contributes
            // nothing more — same characteristic as sparkle's snapshot diff.
            var round = new Dictionary<string, (double Up, double Down, string Name)>(StringComparer.OrdinalIgnoreCase);
            var cur = new Dictionary<string, (long Up, long Down)>();
            if (payload.Connections != null)
            {
                foreach (var c in payload.Connections)
                {
                    if (c == null || string.IsNullOrEmpty(c.Id)) continue;
                    cur[c.Id] = (c.Upload, c.Download);
                    // No processPath = the core's find-process-mode is off or the lookup
                    // failed — the traffic can't be attributed to a process, so it stays
                    // out of the per-process list entirely (it's still in SRUM's view of
                    // the core process itself).
                    string path = c.Metadata?.ProcessPath;
                    if (string.IsNullOrEmpty(path) || dt <= 0) continue;
                    if (!_prevConn.TryGetValue(c.Id, out var prev)) continue;

                    double up = c.Upload >= prev.Up ? (c.Upload - prev.Up) / dt : 0.0;   // clamp: a restarted
                    double down = c.Download >= prev.Down ? (c.Download - prev.Down) / dt : 0.0; // core resets counters
                    if (up <= 0 && down <= 0) continue;

                    if (round.TryGetValue(path, out var a))
                        round[path] = (a.Up + up, a.Down + down, a.Name);
                    else
                        round[path] = (up, down, c.Metadata.Process);
                }
            }
            // 每 30 秒记一次汇总：有几条连接、归并出几个进程、有没有带 processPath
            long nowSum = Stopwatch.GetTimestamp();
            if (_lastSumLogTicks == 0
                || (nowSum - _lastSumLogTicks) / (double)Stopwatch.Frequency >= 30)
            {
                _lastSumLogTicks = nowSum;
                int withPath = 0;
                if (payload.Connections != null)
                    foreach (var c in payload.Connections)
                        if (c?.Metadata != null && !string.IsNullOrEmpty(c.Metadata.ProcessPath)) withPath++;
                // 2026-12-02：把前 3 名连同速率一起打出来 —— 只看"归并出 N 个"
                // 无法判断到底归并到了谁（实测出现过"归并出 1 个"但列表里看不见的情况）。
                string top3 = "";
                foreach (var kv in System.Linq.Enumerable.Take(
                             System.Linq.Enumerable.OrderByDescending(round, kv => kv.Value.Up + kv.Value.Down), 3))
                {
                    string nm = string.IsNullOrEmpty(kv.Value.Name)
                        ? System.IO.Path.GetFileName(kv.Key) : kv.Value.Name;
                    top3 += $" {nm}={NetRateText(kv.Value.Up + kv.Value.Down)}";
                }
                if (top3.Length == 0) top3 = " （本轮无增量）";
                Logger.Info($"Clash 集成：连接 {cur.Count} 条（带进程路径 {withPath} 条），"
                          + $"本轮归并出 {round.Count} 个进程；TOP3:{top3}");

                // 2026-12-08：客户端能力探测。
                // 有连接但一条都没有 processPath，连续 3 轮就说明"这个客户端不提供进程信息"
                // 这段探测挂在 30 秒一次的汇总日志里，"3 轮" 约等于 90 秒（不是 3 次轮询 ~3 秒）—— 判断为"客户端能力不行"时这个延迟可接受。
                // （定制/魔改 mihomo 常把关进程查找编译掉，如飞鸟加速）。
                // 只在第一次判定时提示一次 —— 不刷屏，但要让人知道为什么没有按进程的行。
                if (withPath > 0)
                {
                    _noProcessStreak = 0;
                    _noProcessHintLogged = false;   // 换了客户端/内核支持了，允许以后再提示
                }
                else if (cur.Count > 0 && !_noProcessHintLogged && ++_noProcessStreak >= 3)
                {
                    _noProcessHintLogged = true;
                    Logger.Info("Clash 集成：该客户端未提供进程信息"
                              + "（连续 3 轮有连接但 process/processPath 全空）——"
                              + "按进程的代理流量不可用，只有总速率可用。"
                              + "常见于定制/魔改 mihomo 内核；换原版内核（Clash Verge Rev、FlClash、"
                              + "Clash for Windows）或把 find-process-mode 设为 always 即可。");
                }
            }

            _prevConn.Clear();
            foreach (var kv in cur) _prevConn[kv.Key] = kv.Value;

            // Fold this round into the persistent path table: unseen paths decay to 0 and
            // ride the grace window; nonzero ones refresh their activity stamp.
            // 2026-12-02（实测：播放时上来、缓存完成就消失、补缓存又上来，反复）：
            // 原来无增量的那一拍直接把速率清零 —— 行还在，但速率 0 → 被 TopN 挤出榜单，
            // 观感就是"行一闪一闪"。改成指数衰减：每拍 ×0.7。
            // 按拍数算而非秒数 —— 轮询间隔在 1000~2000ms 间变化，同一 ×0.7 在两档之间
            // 按拍数算而非秒数 —— 轮询间隔在 1000~2000ms 之间
            // 是另一套量纲，别和这里的衰减混为一谈。
            foreach (var kv in _paths)
            {
                kv.Value.UpBps *= 0.7;
                kv.Value.DownBps *= 0.7;
                if (kv.Value.UpBps < 1) kv.Value.UpBps = 0;
                if (kv.Value.DownBps < 1) kv.Value.DownBps = 0;
            }
            foreach (var kv in round)
            {
                if (!_paths.TryGetValue(kv.Key, out var st))
                {
                    st = new PathState();
                    _paths[kv.Key] = st;
                }
                st.UpBps = kv.Value.Up;
                st.DownBps = kv.Value.Down;
                if (!string.IsNullOrEmpty(kv.Value.Name)) st.Name = kv.Value.Name;
                st.LastActiveTicks = now;
            }

            long expiry = now - (long)(GraceSeconds * Stopwatch.Frequency);
            var list = new List<ClashProcessTraffic>(_paths.Count);
            var prune = new List<string>();
            foreach (var kv in _paths)
            {
                if (kv.Value.LastActiveTicks < expiry) { prune.Add(kv.Key); continue; }
                list.Add(new ClashProcessTraffic
                {
                    Path = kv.Key,
                    Name = kv.Value.Name,
                    UpBps = kv.Value.UpBps,
                    DownBps = kv.Value.DownBps,
                });
            }
            foreach (string p in prune) _paths.Remove(p);
            _latest = list.Count == 0 ? Empty : list;
        }

        // Builds a GET request to {address}{path} (the address may carry an http(s)://
        // prefix or not). Never via the system proxy — the whole point is talking to the
        // local core, and a clash user very likely HAS a system proxy set.
        private static HttpWebRequest BuildRequest(string address, string path, string secret, int timeoutMs)
        {
            string url = address.Trim();
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                url = "http://" + url;
            url = url.TrimEnd('/') + path;

            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "task_monitor";
            req.Proxy = null;
            if (!string.IsNullOrEmpty(secret))
                req.Headers[HttpRequestHeader.Authorization] = "Bearer " + secret;
            return req;
        }

        // One GET {address}/connections. Throws on any failure (the caller counts it) —
        // the endpoint is loopback, so a refusal is instant and the timeout only guards a
        // wedged core.
        private ConnectionsPayload Fetch(string address, string secret)
        {
            var req = BuildRequest(address, "/connections", secret, HttpTimeoutMs);
            _reqInFlight = req;
            try
            {
                using (var resp = req.GetResponse())
                using (var stream = resp.GetResponseStream())
                {
                    var ser = new DataContractJsonSerializer(typeof(ConnectionsPayload));
                    return (ConnectionsPayload)ser.ReadObject(stream);
                }
            }
            finally { _reqInFlight = null; }
        }

        /// <summary>设置页「测试连接」用：GET {address}/version，同步、不抛异常，
        /// 返回可直接显示的中文结论。</summary>
        // 留空时按这个顺序探测：9090 = Clash/Mihomo 默认，9097 = Clash Verge Rev，其余为常见备选。
        private static readonly string[] ProbePorts = { "9090", "9097", "9091", "9099", "6170" };

        /// <summary>address 留空则**先读客户端配置**，再依次试 ProbePorts，命中返回该地址供界面回填。</summary>
        public static (bool Ok, string Detail, string Found) TestConnection(string address, string secret)
        {
            if (!string.IsNullOrWhiteSpace(address))
            {
                var one = TestOne(address, secret, DefaultHttpTimeoutMs);
                return (one.Ok, one.Detail, null);
            }

            // 留空时**先试客户端配置里读到的地址** ——
            // 否则会出现「数据读取正常（走探测）但测试连接说未连接」的不一致。
            string lastDetail = "未连接" + Environment.NewLine
                              + "客户端未开启「外部控制 / external-controller」（默认 9090）";
            string probeSecret = secret;
            try
            {
                string guiAddr = ProbeGuiController(out string guiSecret);
                if (!string.IsNullOrEmpty(guiAddr))
                {
                    // 占位 secret 按空处理（与 SetEndpoint 同规则）
                    if (!string.IsNullOrEmpty(guiSecret) && LooksLikePlaceholderSecret(guiSecret)) guiSecret = null;
                    string useSecret = string.IsNullOrEmpty(secret) ? guiSecret : secret;
                    var gr = TestOne(guiAddr, useSecret, DefaultHttpTimeoutMs);
                    if (gr.Ok)
                        return (true, gr.Detail + Environment.NewLine + "（地址来自客户端配置文件）", guiAddr);
                    if (gr.Detail != null && gr.Detail.IndexOf("无法建立", StringComparison.Ordinal) < 0)
                        lastDetail = gr.Detail;   // 「能连但认证失败」比「连不上」更有信息量
                }
            }
            catch { /* 单个候选失败，继续试下一个 */ }
            foreach (string port in ProbePorts)
            {
                string candidate = "127.0.0.1:" + port;
                var r = TestOne(candidate, secret, DefaultHttpTimeoutMs);
                if (r.Ok) return (true, r.Detail, candidate);
                if (r.Detail != null && r.Detail.IndexOf("无法建立", StringComparison.Ordinal) < 0)
                    lastDetail = r.Detail;   // 认证失败等更具体的原因优先
            }
            // Verge 可能关掉 TCP 控制器、只留命名管道（external-controller: ''）→ 端口探测必失败。
            string pipe = DetectClashPipe();
            if (pipe != null)
                  return (false, "未连接" + Environment.NewLine
                               + "客户端只开了命名管道（" + ShortenPipeName(pipe) + "）—— "
                               + "这与「系统代理」开关无关；请到客户端「设置 → 内核 → 外部控制」开启，端口 9090", null);

            return (false, lastDetail, null);
        }

        /// <summary>管道名清洗：verge-mihomo-production-&lt;64 位 GUID&gt; → verge-mihomo
        /// （整串贴出来会把界面撑爆）。</summary>
        private static string ShortenPipeName(string pipe)
        {
            if (string.IsNullOrEmpty(pipe)) return pipe;
            string s = System.Text.RegularExpressions.Regex.Replace(pipe, @"-[0-9a-fA-F]{16,}$", "");
            s = s.Replace("-production", "").Replace("-service", "");
            return s;
        }


        /// <summary>找出本机存在的内核控制管道（无则 null）。
        /// 注意排除名为 *service 的管道 —— 那是客户端常驻服务的 IPC，代理全关时也在。</summary>
        private static string DetectClashPipe()
        {
            string[] hints = { "verge-mihomo", "mihomo", "clash-meta", "clash-verge" };
            try
            {
                // 管道命名空间是 \.\pipe\ —— 用 char 拼装，避开多层转义互相干扰
                char bs = (char)92;
                string pipeRoot = new string(bs, 2) + "." + bs + "pipe" + bs;
                foreach (string path in System.IO.Directory.GetFiles(pipeRoot))
                {
                    string name = System.IO.Path.GetFileName(path);
                    if (name.IndexOf("service", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;   // 服务自身的 IPC 管道，不是内核控制通道
                    foreach (string hint in hints)
                        if (name.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0)
                            return name;
                }
            }
            catch { /* 枚举管道失败：只当没检测到，不影响主流程 */ }
            return null;
        }

        private static (bool Ok, string Detail) TestOne(string address, string secret, int timeoutMs)
        {
            if (string.IsNullOrWhiteSpace(address)) address = DefaultAddress;
            try
            {
                using (var resp = BuildRequest(address, "/version", secret, timeoutMs).GetResponse())
                using (var stream = resp.GetResponseStream())
                {
                    var v = (VersionPayload)new DataContractJsonSerializer(typeof(VersionPayload))
                        .ReadObject(stream);
                    return (true, string.IsNullOrEmpty(v?.Version)
                        ? "已连接" : $"已连接（{v.Version}）");
                }
            }
            catch (WebException we)
            {
                if (we.Response is HttpWebResponse r &&
                    (r.StatusCode == HttpStatusCode.Unauthorized || r.StatusCode == HttpStatusCode.Forbidden))
                    return (false, "未连接" + Environment.NewLine + "认证失败，请检查 API 密钥");
                switch (we.Status)
                {
                    case WebExceptionStatus.Timeout:
                        return (false, "未连接" + Environment.NewLine + "连接超时（客户端可能在启动中）");
                    case WebExceptionStatus.ConnectFailure:
                    case WebExceptionStatus.NameResolutionFailure:
                        // 2026-12-01：原文案只说"无法建立连接"，用户不知道下一步该干嘛。
                        return (false, "未连接" + Environment.NewLine
                                     + "客户端未开启「外部控制 / external-controller」（默认 9090）");
                    default:
                        return (false, "连接失败：" + we.Message);
                }
            }
            catch (Exception ex)
            {
                // 2026-12-01：填成系统代理端口（7890 / 7891）时，返回的不是 JSON 而是代理错误页
                // 或空响应 —— 直接点明"这是流量端口、不是控制端口"，比报解析失败有用。
                if (address.EndsWith(":7890", StringComparison.Ordinal)
                    || address.EndsWith(":7891", StringComparison.Ordinal))
                    return (false, "未连接" + Environment.NewLine
                                 + "这是系统代理端口（7890/7891），请改填控制端口 9090");
                return (false, "未连接" + Environment.NewLine + "响应无法解析：" + ex.Message);
            }
        }

        // The /connections JSON shape (mihomo & clash share it); only the fields the diff
        // needs are modeled — the rest are ignored by the serializer. The fields are
        // assigned by DataContractJsonSerializer via reflection, never in code (CS0649).
#pragma warning disable CS0649
        [DataContract]
        private sealed class ConnectionsPayload
        {
            [DataMember(Name = "connections")] public List<Connection> Connections;
        }

        [DataContract]
        private sealed class Connection
        {
            [DataMember(Name = "id")] public string Id;
            [DataMember(Name = "upload")] public long Upload;     // cumulative bytes
            [DataMember(Name = "download")] public long Download; // cumulative bytes
            [DataMember(Name = "metadata")] public ConnectionMeta Metadata;
        }

        [DataContract]
        private sealed class ConnectionMeta
        {
            [DataMember(Name = "processPath")] public string ProcessPath;
            [DataMember(Name = "process")] public string Process;
        }

        // GET /version's shape (mihomo & clash), for the 测试连接 probe.
        [DataContract]
        private sealed class VersionPayload
        {
            [DataMember(Name = "version")] public string Version;
        }
#pragma warning restore CS0649
    }
}
