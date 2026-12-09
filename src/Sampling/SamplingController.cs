// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Diagnostics;
using System.Threading;

namespace task_monitor
{
    /// <summary>
    /// Owns one live <see cref="SystemSampler"/> on a dedicated STA thread. Overlay
    /// lifetimes never shut it down: a failed sampler is retired before reconstruction,
    /// and the last sampler is retired when this thread exits. Retirement unregisters SRUM
    /// and stops pollers; a failed unregister is retried up to 3 times and blocks reconstruction.
    /// </summary>
    internal sealed class SamplingController
    {
        private const int DefaultSampleIntervalMs = 1000;
        // 原注释说「PDH 官方要求 >= 1 秒」，但下限只提到 500ms —— 不满足自己写的理由。
        // 事实澄清：设置页的间隔档位是 0.5 / 1 / 2 秒，**没有 250ms 这一档**，
        // 所以这个下限只是防御手工改 yaml 时的兜底值，不改变界面可选项。
        // 取 500ms 的理由改为实话：挡住「手改 yaml 填 100ms」这种会明显拖慢 PDH 的值；
        // 真正的 PDH 精度保障靠「界面档位最低 0.5 秒」+ 各 PDH 采样器自己的容错。
        // 如果将来要支持 250ms 档，必须同时把 PDH 类计数器改成「内部按 1 秒采样」。
        private const int MinSampleIntervalMs = 500;
        private const int MaxSampleIntervalMs = 10000;
        private const int InitialRebuildDelayMs = 1000;
        private const int MaxRebuildDelayMs = 30000;
        // 退出时等采样线程收尾的上限。1000ms → 250ms → **120ms**（实际值见下一行；注释链没跟上最后一改）：线程末尾自己会清 SRUM，
        // 等满一秒只是把退出拖长（2026-11-21 与 18.2 的"快速关闭"口径对齐）。
        private const int StopJoinMs = 120;   // 实测 120 比 60 更快：60 时两条线程都等到超时（2026-11-25）

        private readonly object _lifecycleSync = new object();
        private readonly object _samplerSync = new object();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private Thread _thread;
        private volatile bool _stopping;
        private volatile bool _sampleRequested;
        private volatile SystemSampler _sampler;
        private volatile SystemSnapshot _latestSnapshot;

        private volatile int _sampleIntervalMs = DefaultSampleIntervalMs;
        private volatile int _enabledMask = SystemSampler.MaskAll;
        private volatile bool _mergeByPath;
        private volatile int _diskDisplayMode;
        private volatile int _diskDisplayIndex;
        private volatile int _gpuDisplayMode = (int)MetricDisplayMode.Max;
        private volatile int _gpuDisplayIndex;
        private volatile int _gpuTempIndex = -1;
        private volatile bool _gpuTempFahrenheit;
        private volatile string _netAdapterId;
        private volatile bool _clashEnabled = true;
        private volatile string _clashApiAddress;
        private volatile string _clashApiSecret;
        private volatile bool _publicIpLookupEnabled = true;

        public SystemSnapshot LatestSnapshot => _latestSnapshot;
        public long LastTickTickCount;
        public int NativeThreadId;
        public Action<SystemSnapshot> SnapshotChanged;

        public void Start()
        {
            lock (_lifecycleSync)
            {
                if (_thread != null && _thread.IsAlive) return;

                _stopping = false;
                var thread = new Thread(SamplingLoop) { IsBackground = true, Name = "SamplingController" };
                thread.SetApartmentState(ApartmentState.STA);
                _thread = thread;
                try
                {
                    thread.Start();
                }
                catch (Exception ex)
                {
                    if (ReferenceEquals(_thread, thread)) _thread = null;
                    _stopping = true;
                    Logger.Error("采样线程启动失败", ex);
                }
            }
        }

        /// <summary>极速停止：只发信号，不等线程（关机/注销路径用）。</summary>
        public void StopFast()
        {
            lock (_lifecycleSync)
            {
                _stopping = true;
                _thread = null;
            }
            try { _wake.Set(); } catch { /* 退出清理，单步失败无副作用 */ }
        }

        public void Stop()
        {
            Thread thread;
            lock (_lifecycleSync)
            {
                _stopping = true;
                thread = _thread;
            }
            _wake.Set();

            if (thread == null || thread == Thread.CurrentThread) return;
            if (!thread.Join(StopJoinMs) && thread.IsAlive)
            {
                Logger.Warn($"采样线程停止等待超时（{StopJoinMs}ms）——采样调用返回后仍会在线程末尾清理 SRUM");
            }
            lock (_lifecycleSync)
            {
                if (ReferenceEquals(_thread, thread) && !thread.IsAlive) _thread = null;
            }
        }

        public void SetSampleInterval(int ms)
        {
            _sampleIntervalMs = Math.Max(MinSampleIntervalMs, Math.Min(MaxSampleIntervalMs, ms));
            var s = _sampler;
            if (s != null) s.SampleIntervalMs = _sampleIntervalMs;   // 让代理采样跟着一起变
            _wake.Set();
        }

        public void SetEnabledMask(int mask)
        {
            lock (_samplerSync)
            {
                _enabledMask = mask;
                _sampler?.SetEnabledMask(mask);
            }
            RequestImmediateSample();
        }

        public void SetMergeByPath(bool on)
        {
            lock (_samplerSync)
            {
                _mergeByPath = on;
                _sampler?.SetMergeByPath(on);
            }
        }

        public void SetDiskDisplay(int mode, int index)
        {
            lock (_samplerSync)
            {
                _diskDisplayMode = mode;
                _diskDisplayIndex = index;
                _sampler?.SetDiskDisplay(mode, index);
            }
        }

        public void SetGpuDisplay(int mode, int index)
        {
            lock (_samplerSync)
            {
                _gpuDisplayMode = mode;
                _gpuDisplayIndex = index;
                _sampler?.SetGpuDisplay(mode, index);
            }
        }

        public void SetGpuTempConfig(int index, bool fahrenheit)
        {
            lock (_samplerSync)
            {
                _gpuTempIndex = index;
                _gpuTempFahrenheit = fahrenheit;
                _sampler?.SetGpuTempConfig(index, fahrenheit);
            }
        }

        public void SetNetAdapter(string id)
        {
            lock (_samplerSync)
            {
                _netAdapterId = id;
                _sampler?.SetNetAdapter(id);
            }
        }

        public void SetClashApi(bool enabled, string address, string secret)
        {
            lock (_samplerSync)
            {
                _clashEnabled = enabled;
                _clashApiAddress = address;
                _clashApiSecret = secret;
                _sampler?.SetClashApi(enabled, address, secret);
            }
        }

        public void SetPublicIpLookup(bool enabled)
        {
            lock (_samplerSync)
            {
                _publicIpLookupEnabled = enabled;
                _sampler?.SetPublicIpLookup(enabled);
            }
        }

        public void RequestImmediateSample()
        {
            _sampleRequested = true;
            _wake.Set();
        }

        public void RequestWifiDetails()
        {
            lock (_samplerSync)
            {
                _sampler?.RequestWifiDetails();
            }
        }

        /// <summary>
        /// 网络详情页**打开的那一下就催一次探测** —— 三态要跟紧响应，不能等下一拍。
        ///
        /// <para>原因：公网 IP 平时 10 分钟才查一次、公网延迟也有自己的节拍，首开时这些值可能还是
        /// "未知"，三态行就会先显示"网关不通"再跳到"在线"，看起来像卡了一下。
        /// 这里只是把"下一次查询"拉到现在（不改任何节奏常量），配合三态行的"检测中"过渡态即可。</para>
        /// </summary>
        public void RequestNetworkRefresh(string source = "打开网络面板")
        {
            lock (_samplerSync)
            {
                _sampler?.RequestImmediateRefresh(source);
            }
        }

        private void SamplingLoop()
        {
            NativeThreadId = (int)CrashTrace.CurrentNativeThreadId();
            LastTickTickCount = (long)SystemInfo.GetTickCount64();
            Logger.Info("采样线程已启动（STA）");

            int failures = 0;
            try
            {
                while (!_stopping)
                {
                    SystemSampler sampler = null;
                    try
                    {
                        sampler = new SystemSampler();
                        lock (_samplerSync)
                        {
                            ApplyConfiguration(sampler);
                            _sampler = sampler;
                        }

                        while (!_stopping)
                        {
                            _sampleRequested = false;
                            SampleAndPublish(sampler);
                            failures = 0;
                            WaitForNextSample();
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!RetireSampler(sampler))
                        {
                            Logger.Error("旧 SRUM 注销连续失败——停止自动重建，防止重复注册");
                            break;
                        }
                        if (_stopping) break;

                        failures++;
                        int delay = Math.Min(MaxRebuildDelayMs,
                            InitialRebuildDelayMs << Math.Min(failures - 1, 5));
                        Logger.Warn($"采样器创建或采样失败（连续 {failures} 次），{delay}ms 后重建", ex);
                        WaitForRebuild(delay);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error("采样线程异常退出", ex);
            }
            finally
            {
                RetireSampler(_sampler);
                Logger.Info("采样线程已停止");
            }
        }

        private void ApplyConfiguration(SystemSampler sampler)
        {
            sampler.SetEnabledMask(_enabledMask);
            sampler.SetMergeByPath(_mergeByPath);
            sampler.SetDiskDisplay(_diskDisplayMode, _diskDisplayIndex);
            sampler.SetGpuDisplay(_gpuDisplayMode, _gpuDisplayIndex);
            sampler.SetGpuTempConfig(_gpuTempIndex, _gpuTempFahrenheit);
            sampler.SetNetAdapter(_netAdapterId);
            sampler.SetClashApi(_clashEnabled, _clashApiAddress, _clashApiSecret);
            sampler.SetPublicIpLookup(_publicIpLookupEnabled);
            // 采样间隔也要同步。
            // 原实现只在 SetSampleInterval 里写 _sampler.SampleIntervalMs，而 App 启动时
            // 在采样线程创建 _sampler **之前**就调了 SetSampleInterval —— 那时 s 为 null，
            // 值被丢弃。之后采样线程 new SystemSampler 用的是字段默认 1000，
            // 于是 NetSampler 拿到的永远是 1000：间隔调到 6 秒以上时，
            // 休眠阈值仍是 max(5, 1×2)=5 秒，每拍都被判成「休眠唤醒」→ 网速恒 0。
            // 这里补上，保证任何时刻新建的采样器都带上当前间隔。
            sampler.SampleIntervalMs = _sampleIntervalMs;
        }

        private void SampleAndPublish(SystemSampler sampler)
        {
            LastTickTickCount = (long)SystemInfo.GetTickCount64();
            CrashTrace.NoteStep("采样阶段");
            SystemSnapshot snapshot = sampler.Sample();
            snapshot.SampleIntervalMs = _sampleIntervalMs;

            CrashTrace.NoteStep("发布快照");
            _latestSnapshot = snapshot;
            var changed = SnapshotChanged;
            if (changed == null) return;

            foreach (Action<SystemSnapshot> subscriber in changed.GetInvocationList())
            {
                try
                {
                    subscriber(snapshot);
                }
                catch (Exception ex)
                {
                    Logger.WarnOnce("snapshot-subscriber", "快照订阅者异常（已隔离，采样线程继续）", ex);
                }
            }
        }

        private void WaitForNextSample()
        {
            long start = Stopwatch.GetTimestamp();
            while (!_stopping && !_sampleRequested)
            {
                int interval = _sampleIntervalMs;
                long elapsed = ElapsedMilliseconds(start);
                if (elapsed >= interval) return;

                // An interval change also signals _wake; without _sampleRequested it only
                // recalculates this wait and never creates an extra sampling pass.
                _wake.WaitOne((int)(interval - elapsed));
            }
        }

        private void WaitForRebuild(int delayMs)
        {
            long start = Stopwatch.GetTimestamp();
            while (!_stopping)
            {
                LastTickTickCount = (long)SystemInfo.GetTickCount64();
                long elapsed = ElapsedMilliseconds(start);
                if (elapsed >= delayMs) return;
                _wake.WaitOne((int)Math.Min(1000, delayMs - elapsed));
            }
        }

        private static long ElapsedMilliseconds(long start)
        {
            return (Stopwatch.GetTimestamp() - start) * 1000L / Stopwatch.Frequency;
        }

        private bool RetireSampler(SystemSampler sampler)
        {
            if (sampler == null) return true;
            lock (_samplerSync)
            {
                if (ReferenceEquals(_sampler, sampler)) _sampler = null;
            }

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    if (sampler.Shutdown()) return true;
                }
                catch (Exception ex)
                {
                    Logger.Warn($"采样器 Shutdown 异常（第 {attempt}/3 次）", ex);
                }
                if (attempt < 3) _wake.WaitOne(250);
            }
            Logger.Error("采样器注销连续 3 次失败——保留原注册句柄，禁止继续重建");
            return false;
        }
    }
}
