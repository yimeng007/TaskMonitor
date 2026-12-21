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
    /// 网卡吞吐采样：自动选卡（默认，按累计流量最大）或按设置固定适配器；按真实 elapsed 计算
    /// 上下行速率并保留 60 拍历史（详情弹窗双向曲线）。采样间隔可调（SampleIntervalMs）。
    ///
    /// 官方文档依据（.NET Framework 4.8，System.Net.NetworkInformation）：
    ///  - GetAllNetworkInterfaces() 失败抛 NetworkInformationException → 统一走
    ///    <see cref="NetworkAdapterClassifier.TryGetAllAdapters"/>（失败保留旧值/跳过本拍）；
    ///  - GetIPStatistics() 返回 IPInterfaceStatistics（BytesReceived/BytesSent，long 累计字节）；
    ///  - NetworkChange.NetworkAddressChanged 在接口 IP 地址变化时触发 → 重锁基线；
    ///  - NetworkInterface 对象是快照（GetIPProperties 文档明确不动态更新、Speed 非动态计算）
    ///    → 选卡/重锁时重新枚举，另有 60 拍自检换新实例。
    /// 运行在 SystemSampler 的采样线程（单线程调用 Sample）；事件回调只置 volatile 标志。
    /// </summary>
    internal sealed class NetSampler
    {
        /// <summary>界面当前采样间隔（ms），Sleep/停顿判定与异常增量上限按它自适应。</summary>
        public int SampleIntervalMs { get; set; } = 1000;

        private const int ZeroSpeedReselectSeconds = 30;
        private const int PreferredCheckEveryTicks = 30;
        private const int NicRefreshEveryTicks = 60;
        private const double SuspendGapBaseSeconds = 5.0;
        private const long ImplausibleRateBytesPerSec = 2L * 1024 * 1024 * 1024;
        private const int MaxHistory = 60;

        /// <summary>当前处于 Up 的隧道类网卡名（null = 没检测到）。仅用于界面提示「经代理」。</summary>
        public static string TunnelAdapterName { get; private set; }

        private string _selectedId;
        private string _selectedName;
        private string _preferredId;          // 设置固定适配器 Id；null = 自动
        private int _ticksSincePreferredCheck = PreferredCheckEveryTicks;
        private NetworkInterface _selectedNic;
        private long _prevBytesRecv;
        private long _prevBytesSent;
        private bool _hasPrev;
        private long _lastTicks;              // Stopwatch timestamp（上一拍）
        private double _silentSeconds;
        private volatile bool _rebaselinePending;
        private int _ticksSinceNicRefresh;
        private Dictionary<string, long> _lastBytesById = new Dictionary<string, long>();

        private readonly Queue<long> _upHistory = new Queue<long>(MaxHistory);
        private readonly Queue<long> _downHistory = new Queue<long>(MaxHistory);

        public NetSampler()
        {
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            SelectAdapter();
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            _rebaselinePending = true;
        }

        /// <summary>退订静态 NetworkChange 事件（由 SystemSampler.Shutdown 调用，防采样器重建后泄漏）。</summary>
        public void Shutdown()
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        }

        /// <summary>当前选中适配器（或 null）；交给 NetInfoSampler 做连接信息采样。</summary>
        public NetworkInterface CurrentAdapter => _selectedNic;

        /// <summary>
        /// 采样一拍：返回（上行 B/s、下行 B/s、适配器名、上行历史、下行历史）。
        /// Up = 发送，Down = 接收。
        /// </summary>
        public (long upBytesPerSec, long downBytesPerSec, string adapterName, long[] upHistory, long[] downHistory) Sample(string preferredAdapterId)
        {
            if (string.IsNullOrEmpty(preferredAdapterId)) preferredAdapterId = null;

            if (preferredAdapterId != _preferredId)
            {
                _preferredId = preferredAdapterId;
                _selectedId = null;
                _selectedName = null;
                _selectedNic = null;
            }

            if (_selectedId == null)
            {
                SelectAdapter();
                if (_selectedId == null) return EmptyReading("未连接");
            }
            else if (_rebaselinePending)
            {
                _rebaselinePending = false;
                RebaselineSelection("网卡地址/可用性变化（切网卡、VPN 起落、适配器启停）");
            }
            else if (_preferredId != null)
            {
                HandlePinnedSelection();
            }

            NetworkInterface nic = _selectedNic;
            if (nic == null)
            {
                SelectAdapter();
                return EmptyReading(_selectedName ?? "未连接");
            }

            if (!TryReadCounters(nic, out long curRecv, out long curSent))
            {
                SelectAdapter();
                return EmptyReading(_selectedName ?? "未连接");
            }

            if (!_hasPrev)
            {
                _prevBytesRecv = curRecv;
                _prevBytesSent = curSent;
                _hasPrev = true;
                _lastTicks = Stopwatch.GetTimestamp();
                return EmptyReading(_selectedName);
            }

            long nowTicks = Stopwatch.GetTimestamp();
            double dt = (nowTicks - _lastTicks) / (double)Stopwatch.Frequency;
            _lastTicks = nowTicks;
            if (dt <= 0) return EmptyReading(_selectedName);

            double suspendGap = Math.Max(SuspendGapBaseSeconds, SampleIntervalMs / 1000.0 * 2.0);
            if (dt > suspendGap)
            {
                _prevBytesRecv = curRecv;
                _prevBytesSent = curSent;
                _silentSeconds = 0;
                Logger.Info(string.Format(
                    "[net] 采样间隔 {0:F1}s 超过阈值 {1:F1}s（SampleIntervalMs={2}），按休眠唤醒处理：重锁基线",
                    dt, suspendGap, SampleIntervalMs));
                return EmptyReading(_selectedName);
            }

            long dRecv = curRecv - _prevBytesRecv;
            long dSent = curSent - _prevBytesSent;
            if (!IsPlausibleDelta(dRecv) || !IsPlausibleDelta(dSent))
            {
                _prevBytesRecv = curRecv;
                _prevBytesSent = curSent;
                _silentSeconds = 0;
                Logger.Info(string.Format(
                    "[net] 计数器异常（recv {0:+#;-#;0} B / sent {1:+#;-#;0} B），重锁基线 + 自检实例",
                    dRecv, dSent));
                RefreshCachedNic();
                return EmptyReading(_selectedName);
            }

            _prevBytesRecv = curRecv;
            _prevBytesSent = curSent;
            long upRate = (long)(dSent / dt);
            long downRate = (long)(dRecv / dt);

            if (++_ticksSinceNicRefresh >= NicRefreshEveryTicks)
            {
                _ticksSinceNicRefresh = 0;
                RefreshCachedNic();
            }

            if (dRecv == 0 && dSent == 0)
            {
                _silentSeconds += dt;
                if (_preferredId == null && _silentSeconds >= ZeroSpeedReselectSeconds)
                {
                    _silentSeconds = 0;
                    SelectAdapterAuto(preferRecentActivity: true);
                    return EmptyReading(_selectedName);
                }
            }
            else
            {
                _silentSeconds = 0;
            }

            AppendHistory(_upHistory, upRate);
            AppendHistory(_downHistory, downRate);
            return (upRate, downRate, _selectedName, _upHistory.ToArray(), _downHistory.ToArray());
        }

        private (long, long, string, long[], long[]) EmptyReading(string name)
            => (0, 0, name, _upHistory.ToArray(), _downHistory.ToArray());

        private static void AppendHistory(Queue<long> history, long value)
        {
            history.Enqueue(value);
            while (history.Count > MaxHistory) history.Dequeue();
        }

        private bool IsPlausibleDelta(long delta)
        {
            if (delta < 0) return false;
            double cap = ImplausibleRateBytesPerSec * Math.Max(1.0, SampleIntervalMs / 1000.0);
            long deltaCap = cap > long.MaxValue ? long.MaxValue : (long)cap;
            return delta <= deltaCap;
        }

        // 文档：GetIPStatistics() → IPInterfaceStatistics（BytesReceived/BytesSent 为接口累计字节数）。
        private static bool TryReadCounters(NetworkInterface nic, out long recv, out long sent)
        {
            recv = 0;
            sent = 0;
            try
            {
                IPInterfaceStatistics stats = nic.GetIPStatistics();
                recv = stats.BytesReceived;
                sent = stats.BytesSent;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // 固定适配器：在用 → 若掉线回退自动；在自动回退态 → 每 30 拍探测固定卡是否回来。
        private void HandlePinnedSelection()
        {
            if (_selectedId == _preferredId)
            {
                bool pinnedGone;
                try { pinnedGone = _selectedNic.OperationalStatus != OperationalStatus.Up; }
                catch { pinnedGone = true; }
                if (pinnedGone) SelectAdapter();
            }
            else if (++_ticksSincePreferredCheck >= PreferredCheckEveryTicks)
            {
                _ticksSincePreferredCheck = 0;
                TrySelect(_preferredId);
            }
        }

        private void SelectAdapter()
        {
            if (_preferredId != null && TrySelect(_preferredId)) return;
            SelectAdapterAuto();
        }

        // 自动选卡：Up、非 Loopback、非虚拟/隧道适配器中累计字节最大者；
        // preferRecentActivity = 静默重选路径，按「最近增量」挑（避免切网后选回旧卡）。
        private void SelectAdapterAuto(bool preferRecentActivity = false)
        {
            if (!NetworkAdapterClassifier.TryGetAllAdapters(out NetworkInterface[] adapters)) return;

            string bestId = null, bestName = null;
            NetworkInterface bestNic = null;
            long bestBytes = -1;
            string activeId = null, activeName = null;
            NetworkInterface activeNic = null;
            long bestDelta = 0;
            var seen = new Dictionary<string, long>();
            string tunnelName = null;

            foreach (NetworkInterface nic in adapters)
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (tunnelName == null && NetworkAdapterClassifier.LooksLikeTunnel(nic)) tunnelName = nic.Description;
                if (NetworkAdapterClassifier.IsVirtualAdapter(nic)) continue;
                if (!TryReadCounters(nic, out long recv, out long sent)) continue;

                long bytes = recv + sent;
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
                ApplySelection(bestId, bestName, bestNic);
        }

        // 固定选卡：Id 精确匹配且存在、Up、非 Loopback（虚拟卡可被明确固定，用户可能就想看 VPN/vEthernet）。
        private bool TrySelect(string id)
        {
            if (!NetworkAdapterClassifier.TryGetAllAdapters(out NetworkInterface[] adapters)) return false;
            foreach (NetworkInterface nic in adapters)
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

        // 选回同一适配器不重置基线（曲线连续）；换适配器只重起速率基线，不清历史。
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
        }

        private void RebaselineSelection(string reason)
        {
            _hasPrev = false;
            _lastTicks = Stopwatch.GetTimestamp();
            _silentSeconds = 0;
            _ticksSinceNicRefresh = 0;
            Logger.Info("[net] 重锁基线：" + reason);

            if (_preferredId == null)
            {
                SelectAdapterAuto();
                return;
            }
            if (!TrySelect(_preferredId))
            {
                _ticksSincePreferredCheck = 0;
                SelectAdapterAuto();
            }
        }

        // 慢自检：为同一 Id 换一个新枚举的 NetworkInterface 实例（旧实例可能是快照/stale），基线保持不变。
        private void RefreshCachedNic()
        {
            if (_selectedId == null) return;
            if (!NetworkAdapterClassifier.TryGetAllAdapters(out NetworkInterface[] adapters)) return;

            var seen = new Dictionary<string, long>();
            NetworkInterface match = null;
            bool matchUp = false;
            foreach (NetworkInterface nic in adapters)
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (TryReadCounters(nic, out long recv, out long sent)) seen[nic.Id] = recv + sent;
                if (nic.Id != _selectedId) continue;
                match = nic;
                matchUp = nic.OperationalStatus == OperationalStatus.Up;
            }

            if (seen.Count > 0) _lastBytesById = seen;
            if (match == null)
            {
                _selectedId = null;
                _selectedNic = null;
                _hasPrev = false;
                return;
            }
            if (matchUp) _selectedNic = match;
        }
    }
}
