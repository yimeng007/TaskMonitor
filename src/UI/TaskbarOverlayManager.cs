// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using Microsoft.Win32;

namespace task_monitor
{
    internal sealed class TaskbarOverlayManager
    {
        private sealed class Entry
        {
            public string Id;
            public bool Floating;
            public TaskbarDisplayInfo Target;
            public TaskbarWindow Window;
            public Thread Thread;
            public volatile bool Desired = true;
        }

        private readonly SamplingController _sampling;
        private readonly Dispatcher _ui;
        private readonly object _sync = new object();
        private readonly List<Entry> _entries = new List<Entry>();
        private readonly DispatcherTimer _catalogTimer;
        private readonly DispatcherTimer _reconcileDebounce;
        private TaskbarWindow[] _windows = Array.Empty<TaskbarWindow>();
        private List<TaskbarDisplaySelection> _selection;
        private string _catalogSignature;
        private bool _started;
        private volatile bool _stopping;

        private bool _floating;
        private int? _floatingX;
        private int? _floatingY;
        private bool _onLeft;
        private int _anchor;
        private bool _compactLayout;
        private bool _showSeparators = true;
        private bool _overlayUsageGraph;
        private uint _overlayGraphRgb = 0x0078D4;
        private int[] _itemOrder = TaskbarWindow.NormalizeItemOrder(null);
        private int _sampleIntervalMs = 1000;
        private int _samplingMask = SystemSampler.MaskAll;
        private int _clickDisabledMask;
        private GpuTaskbarContent _gpuContent = GpuTaskbarContent.Usage;
        private bool _gpuTempFahrenheit;
        private bool _floatingTopmost = true;
        private bool _floatingAllowOutOfBounds;
        private bool _floatingDark;
        private float _floatingOpacity = 1f;
        private bool _floatingEdgeHide;
        private bool _floatingFullscreenHide = true;
        private IntPtr[] _keepOut = Array.Empty<IntPtr>();

        public Action<TaskbarWindow, int> ToggleCallback;
        public Action RightClickRequested;
        public Action<int, int> FloatingPositionChanged;
        public Action<int, int> FloatingDragged;
        public Action<TaskbarWindow> AnchorRemoved;
        public Action<IReadOnlyList<TaskbarDisplayInfo>> CatalogChanged;

        internal TaskbarOverlayManager(SamplingController sampling)
        {
            _sampling = sampling ?? throw new ArgumentNullException(nameof(sampling));
            _ui = Dispatcher.CurrentDispatcher;
            _catalogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _catalogTimer.Tick += (s, e) => Reconcile();
            _reconcileDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ReconcileDebounceMs) };
            _reconcileDebounce.Tick += (s, e) =>
            {
                _reconcileDebounce.Stop();
                var now = DateTime.UtcNow;
                _recentReconciles = (now - _lastReconcileAt).TotalSeconds < ChurnWindowSeconds
                    ? _recentReconciles + 1 : 1;
                _lastReconcileAt = now;
                Reconcile();
            };
        }

        public TaskbarWindow DefaultWindow
        {
            get
            {
                var windows = _windows;
                return windows.Length == 0 ? null : windows[0];
            }
        }

        public void Start(bool floating, IEnumerable<TaskbarDisplaySelection> selection)
        {
            if (_started) return;
            _floating = floating;
            _selection = CopySelection(selection);
            _stopping = false;
            _started = true;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            _catalogTimer.Start();
            Reconcile();
        }

        /// <summary>极速停止（关机/注销）：只发停止信号，不 Join 覆盖层线程。</summary>
        public void StopFast()
        {
            _stopping = true;
            _started = false;
            try { _catalogTimer.Stop(); } catch { /* 退出清理，单步失败无副作用 */ }
            try { _reconcileDebounce.Stop(); } catch { /* 退出清理，单步失败无副作用 */ }
            try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { /* 退出清理，单步失败无副作用 */ }

            Entry[] entries;
            lock (_sync) entries = _entries.ToArray();
            foreach (var entry in entries)
            {
                entry.Desired = false;
                try { entry.Window.RequestStop(); } catch { /* 退出清理，单步失败无副作用 */ }
            }
        }

        public void StopAll()
        {
            if (!_ui.CheckAccess())
            {
                _ui.Invoke(new Action(StopAll));
                return;
            }
            _stopping = true;
            _started = false;
            _catalogTimer.Stop();
            _reconcileDebounce.Stop();
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            Entry[] entries;
            lock (_sync) entries = _entries.ToArray();
            foreach (var entry in entries)
            {
                entry.Desired = false;
                entry.Window.RequestStop();
            }
            RefreshWindows();
            foreach (var entry in entries)
            {
                // 120ms 足够正常退出走完（实测 10~27ms）；线程都是 IsBackground=true，没等到也会
                // 随进程结束。但超时意味着 TeardownOverlay 可能没跑完 → 任务按钮带可能保持收缩，
                // 所以用 WARN 并把后果写进消息，别再让这条线索只躺在 Debug 里（B11/B12）。
                if (entry.Thread != null && entry.Thread.IsAlive && !entry.Thread.Join(120))
                    Logger.WarnOnce("overlay-stop-timeout-" + entry.Id,
                        $"覆盖层线程退出等待超时（{entry.Id}）——TeardownOverlay 可能未跑完，任务按钮带可能保持收缩");
            }
        }

        public bool Contains(TaskbarWindow window) => window != null && Array.IndexOf(_windows, window) >= 0;

        public List<TaskbarWindow> GetWatchdogWindows()
        {
            var result = new List<TaskbarWindow>();
            lock (_sync)
            {
                foreach (var entry in _entries)
                {
                    if (!entry.Desired) continue;
                    bool waiting = !entry.Floating && entry.Target != null && !entry.Target.HasTaskbar
                        && entry.Window.OverlayHwnd == IntPtr.Zero;
                    if (!waiting) result.Add(entry.Window);
                }
            }
            return result;
        }

        public List<string> GetLocationDescriptions()
        {
            Entry[] entries;
            lock (_sync) entries = _entries.FindAll(entry => entry.Desired).ToArray();
            var displays = TaskbarDisplayCatalog.GetDisplays();
            var result = new List<string>();
            foreach (var entry in entries)
            {
                bool hasBounds = entry.Window.TryGetOverlayBounds(out var bounds);
                TaskbarDisplayInfo display = entry.Floating
                    ? FindFloatingDisplay(displays, entry.Window, hasBounds, bounds)
                    : entry.Target;
                string displayName = display?.Name ?? entry.Target?.Name ?? "未知显示器";
                string displayLabel = display?.IsPrimary == true
                    ? $"主显示器「{displayName}」" : $"显示器「{displayName}」";
                string kind = entry.Floating ? "悬浮窗" : "任务栏覆盖层";
                if (!hasBounds)
                {
                    result.Add($"- {displayLabel}：{kind}正在等待任务栏或重建。");
                    continue;
                }

                string place;
                if (entry.Floating)
                {
                    int edge = entry.Window.GetFloatingDockEdge(bounds);
                    string dock = edge == 1 ? "，停靠在左侧边缘（贴边隐藏）"
                        : edge == 2 ? "，停靠在右侧边缘（贴边隐藏）"
                        : edge == 3 ? "，停靠在顶部边缘（贴边隐藏）" : string.Empty;
                    place = kind + dock;
                }
                else
                {
                    // 原来这里有个 `!_onLeft ? "靠近系统托盘"` 分支，
                    // 但 SetPlacement 里「开关关闭」必然把 _onLeft 置 true，所以那个分支永远不成立；
                    // 而且它的文案「靠近系统托盘」与 SetPlacement 的定义（关 = 最左端）相反。
                    // 删掉该死分支，保留三条真实可能的取值。
                    place = _anchor == 2 ? "任务栏，贴近系统托盘"
                        : _anchor == 1 ? "任务栏，开始按钮旁"
                        : "任务栏，最左端";
                }
                string visibility = WindowInterop.IsWindowVisible(entry.Window.OverlayHwnd)
                    ? string.Empty : "；当前不可见（可能开启了“全屏时隐藏”）";
                result.Add($"- {displayLabel}：{place}；左上角屏幕坐标 ({bounds.left}, {bounds.top}){visibility}。");
            }
            return result;
        }

        private static TaskbarDisplayInfo FindFloatingDisplay(List<TaskbarDisplayInfo> displays,
            TaskbarWindow window, bool hasBounds, WindowInterop.RECT bounds)
        {
            if (displays.Count == 0) return null;
            int x, y;
            if (!window.TryGetFloatingHome(out x, out y))
            {
                if (!hasBounds) return displays[0];
                x = bounds.left + (bounds.right - bounds.left) / 2;
                y = bounds.top + (bounds.bottom - bounds.top) / 2;
            }
            IntPtr monitor = WindowInterop.MonitorFromPoint(new WindowInterop.POINT { x = x, y = y },
                WindowInterop.MONITOR_DEFAULTTONEAREST);
            foreach (var display in displays)
            {
                if (display.MonitorHandle == monitor) return display;
            }
            return displays[0];
        }

        public void PublishSnapshot(SystemSnapshot snapshot)
        {
            foreach (var window in _windows) window.PublishSnapshot(snapshot);
        }

        public void SetDisplaySelection(IEnumerable<TaskbarDisplaySelection> selection)
        {
            _selection = CopySelection(selection);
            Reconcile();
        }

        public void SetFloatingMode(bool on, int? x, int? y)
        {
            _floating = on;
            _floatingX = x;
            _floatingY = y;
            Reconcile();
        }

        public void SetPlacement(bool onLeft, int anchor)
        {
            _onLeft = onLeft;
            _anchor = anchor;
            foreach (var window in _windows) window.SetPlacement(onLeft, anchor);
        }

        public void SetCompactLayout(bool on)
        {
            _compactLayout = on;
            foreach (var window in _windows) window.SetCompactLayout(on);
        }

        public void SetShowSeparators(bool on)
        {
            _showSeparators = on;
            foreach (var window in _windows) window.SetShowSeparators(on);
        }

        public void SetOverlayUsageGraph(bool on)
        {
            _overlayUsageGraph = on;
            foreach (var window in _windows) window.SetOverlayUsageGraph(on);
        }


        public void SetOverlayGraphColor(uint rgb)
        {
            _overlayGraphRgb = rgb;
            foreach (var window in _windows) window.SetOverlayGraphColor(rgb);
        }

        public void SetItemOrder(IEnumerable<int> order)
        {
            _itemOrder = TaskbarWindow.NormalizeItemOrder(order);
            foreach (var window in _windows) window.SetItemOrder(_itemOrder);
        }

        public void SetSampleInterval(int ms)
        {
            _sampleIntervalMs = ms;
            _sampling.SetSampleInterval(ms);
            foreach (var window in _windows) window.SetSampleInterval(ms);
        }

        public void SetMetricSamplingMask(int mask)
        {
            _samplingMask = mask;
            _sampling.SetEnabledMask(mask);
            foreach (var window in _windows) window.SetOverlayMetricSamplingMask(mask);
        }

        public void SetGpuTempDisplay(GpuTaskbarContent content, int tempIndex, bool fahrenheit)
        {
            _gpuContent = content;
            _gpuTempFahrenheit = fahrenheit;
            _sampling.SetGpuTempConfig(tempIndex, fahrenheit);
            foreach (var window in _windows) window.SetOverlayGpuTempDisplay(content, fahrenheit);
        }

        public void SetMergeSamePathProcesses(bool on) => _sampling.SetMergeByPath(on);
        public void SetDiskDisplay(int mode, int index) => _sampling.SetDiskDisplay(mode, index);
        public void SetGpuDisplay(int mode, int index) => _sampling.SetGpuDisplay(mode, index);
        public void SetNetAdapter(string id) => _sampling.SetNetAdapter(id);
        public void SetClashApi(bool enabled, string address, string secret) => _sampling.SetClashApi(enabled, address, secret);
        public void SetPublicIpLookup(bool enabled) => _sampling.SetPublicIpLookup(enabled);

        public void SetColumnClickEnabled(int slot, bool enabled)
        {
            if (slot < 0 || slot >= 5) return;
            int bit = 1 << slot;
            _clickDisabledMask = enabled ? _clickDisabledMask & ~bit : _clickDisabledMask | bit;
            foreach (var window in _windows) window.SetColumnClickEnabled(slot, enabled);
        }

        public void SetFloatingTopmost(bool on)
        {
            _floatingTopmost = on;
            FloatingWindow()?.SetFloatingTopmost(on);
        }

        public void SetFloatingAllowOutOfBounds(bool on)
        {
            _floatingAllowOutOfBounds = on;
            FloatingWindow()?.SetFloatingAllowOutOfBounds(on);
        }

        public void SetFloatingDark(bool dark)
        {
            _floatingDark = dark;
            FloatingWindow()?.SetFloatingDark(dark);
        }

        public void SetFloatingOpacity(double opacity)
        {
            _floatingOpacity = (float)opacity;
            FloatingWindow()?.SetFloatingOpacity(opacity);
        }

        public void SetFloatingEdgeHide(bool on)
        {
            _floatingEdgeHide = on;
            FloatingWindow()?.SetFloatingEdgeHide(on);
        }

        public void SetFloatingFullscreenHide(bool on)
        {
            _floatingFullscreenHide = on;
            FloatingWindow()?.SetFloatingFullscreenHide(on);
        }

        /// <summary>
        /// 托盘左键：把界面叫回来。三种情况一网打尽 ——
        /// <list type="bullet">
        /// <item>悬浮模式且窗口还在：召回（显示 + 清掉隐藏态 + 临时置顶越过「显示桌面」）；</item>
        /// <item>悬浮模式但窗口没了 / 任务栏形态且覆盖层没了（explorer 重启会连带销毁子窗口）：
        /// 整块重建；</item>
        /// <item>任务栏形态且窗口还在：把它重新亮出来并归位（显示 + 重接合成面 + 重绘 +
        /// 重贴任务栏）——「程序自己那块显示忽然不见了」就是这一类，不重建、不闪。</item>
        /// </list>
        /// </summary>
        public void RecallOrRebuild()
        {
            if (!_ui.CheckAccess())
            {
                _ui.Invoke(new Action(RecallOrRebuild));
                return;
            }
            if (_floating)
            {
                var floating = FloatingWindow();
                if (floating != null && floating.IsOverlayAlive)
                {
                    floating.RecallFloating();
                    return;
                }
                Logger.Warn("托盘：悬浮窗不在位——重建覆盖层");
                Restart();
                return;
            }
            bool alive = false;
            foreach (var window in _windows)
            {
                if (!window.IsOverlayAlive) continue;
                // 窗口还在也要当真：它可能是「可见但空白」（合成面掉了）、被 SW_HIDE 留了个洞、
                // 或者位置跑偏了 —— ReassertVisible 会把这三件事一起处理。
                window.ReassertVisible();
                alive = true;
            }
            if (alive)
            {
                Logger.Info("托盘：覆盖层在位——重新亮出并归位");
                return;
            }
            Logger.Warn("托盘：覆盖层不在位——重建覆盖层");
            Restart();
        }

        /// <summary>按当前配置整块重建覆盖层（先停干净再 Start，复用 _floating/_selection）。</summary>
        public void Restart()
        {
            if (!_ui.CheckAccess())
            {
                _ui.Invoke(new Action(Restart));
                return;
            }
            bool floating = _floating;
            var selection = _selection;
            Logger.Info("覆盖层：按请求重建");
            StopAll();
            Start(floating, selection);
        }

        /// <summary>
        /// 托盘左键：把悬浮窗叫回屏幕最前（结束「全屏时隐藏」的隐藏态 + 显示 + 重接合成面
        /// + 一次性提到最前）。取消置顶时点「显示桌面」会被桌面盖住，这是唯一的召回入口。
        /// </summary>
        public void RecallFloating() => FloatingWindow()?.RecallFloating();

        public void SetFloatingKeepOut(IntPtr[] hwnds)
        {
            _keepOut = hwnds ?? Array.Empty<IntPtr>();
            FloatingWindow()?.SetFloatingKeepOut(_keepOut);
        }

        private TaskbarWindow FloatingWindow()
        {
            foreach (var window in _windows)
            {
                foreach (var entry in _entries)
                {
                    if (entry.Floating && entry.Desired && ReferenceEquals(entry.Window, window)) return window;
                }
            }
            return null;
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (!_ui.CheckAccess())
            {
                _ui.BeginInvoke(new Action(TriggerReconcile));
                return;
            }
            TriggerReconcile();
        }

        // 驱动安装/卸载会把显示器枚举抖成 3~4 个伪设备（实测 WinDisc / Generic Non-PnP Monitor），
        // 间隔 0.8~3.8 秒 —— 350ms 的防抖挡不住，于是每次都真的重建一遍覆盖层（用户看到闪 3 次）。
        // 短时间连续触发就放宽到 2 秒，等抖动静下来再重建一次。
        private void TriggerReconcile()
        {
            _reconcileDebounce.Stop();
            bool churning = (DateTime.UtcNow - _lastReconcileAt).TotalSeconds < ChurnWindowSeconds
                            && _recentReconciles >= 1;
            _reconcileDebounce.Interval = TimeSpan.FromMilliseconds(churning ? ChurnDebounceMs : ReconcileDebounceMs);
            _reconcileDebounce.Start();
        }

        private const int ReconcileDebounceMs = 350;   // 正常插拔显示器：反应要快
        private const int ChurnDebounceMs = 2000;      // 驱动装卸期间：等抖动静下来
        private const int ChurnWindowSeconds = 8;      // "连续"的判定窗口
        private int _recentReconciles;
        private DateTime _lastReconcileAt;

        private void Reconcile()
        {
            if (!_ui.CheckAccess())
            {
                _ui.BeginInvoke(new Action(Reconcile));
                return;
            }
            if (!_started || _stopping) return;

            var displays = TaskbarDisplayCatalog.GetDisplays();
            LogCatalogIfChanged(displays);
            var desired = BuildDesired(displays);
            Entry[] entries;
            lock (_sync) entries = _entries.ToArray();

            foreach (var entry in entries)
            {
                string key = Key(entry.Floating, entry.Id);
                if (!desired.ContainsKey(key))
                {
                    StopEntry(entry);
                    continue;
                }
                var current = desired[key];
                if (entry.Desired && entry.Target != null && current != null
                    && entry.Target.TaskbarHwnd != IntPtr.Zero && current.TaskbarHwnd != IntPtr.Zero
                    && (entry.Target.TaskbarHwnd != current.TaskbarHwnd
                        || entry.Target.MonitorHandle != current.MonitorHandle))
                {
                    Logger.Info($"显示器任务栏归属变化：{entry.Id}——重建覆盖层");
                    StopEntry(entry);
                }
            }

            foreach (var pair in desired)
            {
                if (FindEntry(pair.Key) != null) continue;
                StartEntry(pair.Key == FloatingKey, pair.Value);
            }
            RefreshWindows();
        }

        private void LogCatalogIfChanged(List<TaskbarDisplayInfo> displays)
        {
            var signature = new StringBuilder();
            foreach (var display in displays)
            {
                signature.Append(display.Id).Append('@').Append(display.MonitorHandle)
                    .Append('/').Append(display.TaskbarHwnd).Append('|');
            }
            string current = signature.ToString();
            if (string.Equals(current, _catalogSignature, StringComparison.Ordinal)) return;
            _catalogSignature = current;
            foreach (var display in displays)
            {
                Logger.Info($"显示器目录：{display.Name}，主屏={display.IsPrimary}，任务栏={display.HasTaskbar}，ID={display.Id}");
            }
            CatalogChanged?.Invoke(displays);
        }

        private Dictionary<string, TaskbarDisplayInfo> BuildDesired(List<TaskbarDisplayInfo> displays)
        {
            var result = new Dictionary<string, TaskbarDisplayInfo>(StringComparer.OrdinalIgnoreCase);
            if (_floating)
            {
                result[FloatingKey] = TaskbarDisplayCatalog.GetPrimaryDisplay();
                return result;
            }

            if (_selection != null)
            {
                foreach (var selected in _selection)
                {
                    if (selected == null || string.IsNullOrWhiteSpace(selected.Id)) continue;
                    var display = FindDisplay(displays, selected.Id);
                    if (display != null && display.HasTaskbar) result[selected.Id] = display;
                }
            }
            if (result.Count == 0)
            {
                var primary = TaskbarDisplayCatalog.GetPrimaryDisplay();
                if (primary != null) result[primary.Id] = primary;
            }
            return result;
        }

        private const string FloatingKey = "<floating>";

        private static string Key(bool floating, string id) => floating ? FloatingKey : id;

        private Entry FindEntry(string key)
        {
            lock (_sync)
            {
                foreach (var entry in _entries)
                {
                    if (string.Equals(Key(entry.Floating, entry.Id), key, StringComparison.OrdinalIgnoreCase))
                        return entry;
                }
            }
            return null;
        }

        private void StartEntry(bool floating, TaskbarDisplayInfo target)
        {
            string id = floating ? string.Empty : target.Id;
            var entry = new Entry { Id = id, Floating = floating, Target = target };
            var window = new TaskbarWindow(_sampling);
            entry.Window = window;
            ConfigureWindow(entry);
            lock (_sync) _entries.Add(entry);
            RefreshWindows();
            Logger.Info($"创建{(floating ? "悬浮" : "任务栏")}覆盖层：{(floating ? "单实例" : target.Name + "，ID=" + target.Id)}");

            var thread = new Thread(() => EntryLoop(entry))
            {
                IsBackground = true,
                Name = floating ? "TaskbarWindow-floating" : "TaskbarWindow-" + id
            };
            entry.Thread = thread;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private void ConfigureWindow(Entry entry)
        {
            var window = entry.Window;
            window.ToggleCallback = column =>
            {
                if (entry.Desired && !_stopping) ToggleCallback?.Invoke(window, column);
            };
            window.RightClickRequested = () => RightClickRequested?.Invoke();
            window.SetPlacement(_onLeft, _anchor);
            Logger.Debug($"覆盖层位置：onLeft={_onLeft} anchor={_anchor}"
                       + (_anchor == 2 ? "（托盘侧）" : _anchor == 1 ? "（开始按钮旁）" : "（最左端）"));
            window.SetCompactLayout(_compactLayout);
            window.SetShowSeparators(_showSeparators);
            window.SetOverlayUsageGraph(_overlayUsageGraph);
            window.SetOverlayGraphColor(_overlayGraphRgb);
            window.SetItemOrder(_itemOrder);
            window.SetSampleInterval(_sampleIntervalMs);
            window.SetOverlayMetricSamplingMask(_samplingMask);
            window.SetOverlayGpuTempDisplay(_gpuContent, _gpuTempFahrenheit);
            for (int slot = 0; slot < 5; slot++)
                window.SetColumnClickEnabled(slot, (_clickDisabledMask & (1 << slot)) == 0);
            window.SetFloatingMode(entry.Floating, _floatingX, _floatingY);
            window.SetFloatingTopmost(_floatingTopmost);
            window.SetFloatingAllowOutOfBounds(_floatingAllowOutOfBounds);
            window.SetFloatingDark(_floatingDark);
            window.SetFloatingOpacity(_floatingOpacity);
            window.SetFloatingEdgeHide(_floatingEdgeHide);
            window.SetFloatingFullscreenHide(_floatingFullscreenHide);
            window.SetFloatingKeepOut(_keepOut);
            window.PublishSnapshot(_sampling.LatestSnapshot);
            if (entry.Floating)
            {
                window.FloatingPositionChanged = (x, y) =>
                {
                    if (!entry.Desired || _stopping) return;
                    _floatingX = x;
                    _floatingY = y;
                    FloatingPositionChanged?.Invoke(x, y);
                };
                window.FloatingDragged = (dx, dy) =>
                {
                    if (entry.Desired && !_stopping) FloatingDragged?.Invoke(dx, dy);
                };
            }
        }

        private void EntryLoop(Entry entry)
        {
            try
            {
                while (entry.Desired && !_stopping)
                {
                    try
                    {
                        entry.Target = ResolveTarget(entry);
                        entry.Window.Start(entry.Target);
                        if (!entry.Desired || _stopping) break;
                        int delay = entry.Window.ConsumeQuickRestart() ? 150 : 2000;
                        Logger.Warn($"覆盖层 Start() 返回：{entry.Id}，{delay}ms 后按当前显示器目录重建");
                        if (!SleepBetweenRebuilds(entry, delay)) break;
                    }
                    catch (Exception ex)
                    {
                        try { entry.Window.AbortStart(); }
                        catch (Exception cleanupEx) { Logger.Warn($"失败启动清理异常：{entry.Id}", cleanupEx); }
                        Logger.Error($"覆盖层 Start() 异常：{entry.Id}，2s 后重试", ex);
                        if (!SleepBetweenRebuilds(entry, 2000)) break;
                    }
                }
            }
            finally
            {
                TaskbarWindow.ReleaseNativeCallChannel();
                CrashTrace.ClearThreadTrace(entry.Window.NativeThreadId);
                _ui.BeginInvoke(new Action(() => OnEntryExited(entry)));
            }
        }

        private TaskbarDisplayInfo ResolveTarget(Entry entry)
        {
            if (entry.Floating) return TaskbarDisplayCatalog.GetPrimaryDisplay();
            var current = TaskbarDisplayCatalog.FindDisplay(entry.Id);
            if (current != null) return current;
            return new TaskbarDisplayInfo
            {
                Id = entry.Id,
                Name = entry.Target?.Name ?? entry.Id
            };
        }

        private bool SleepBetweenRebuilds(Entry entry, int delayMs)
        {
            int elapsed = 0;
            while (entry.Desired && !_stopping && elapsed < delayMs)
            {
                entry.Window.LastTickTickCount = (long)SystemInfo.GetTickCount64();
                int chunk = Math.Min(250, delayMs - elapsed);
                Thread.Sleep(chunk);
                elapsed += chunk;
            }
            entry.Window.LastTickTickCount = (long)SystemInfo.GetTickCount64();
            return entry.Desired && !_stopping;
        }

        private void StopEntry(Entry entry)
        {
            if (!entry.Desired) return;
            entry.Desired = false;
            Logger.Info($"停止覆盖层：{entry.Id}");
            entry.Window.RequestStop();
            RefreshWindows();
        }

        private void OnEntryExited(Entry entry)
        {
            lock (_sync) _entries.Remove(entry);
            RefreshWindows();
            AnchorRemoved?.Invoke(entry.Window);
            if (!_stopping) Reconcile();
        }

        private void RefreshWindows()
        {
            lock (_sync)
            {
                var list = new List<TaskbarWindow>();
                foreach (var entry in _entries)
                {
                    if (entry.Desired) list.Add(entry.Window);
                }
                _windows = list.ToArray();
            }
        }

        private static TaskbarDisplayInfo FindDisplay(List<TaskbarDisplayInfo> displays, string id)
        {
            foreach (var display in displays)
            {
                if (string.Equals(display.Id, id, StringComparison.OrdinalIgnoreCase)) return display;
            }
            return null;
        }

        private static List<TaskbarDisplaySelection> CopySelection(IEnumerable<TaskbarDisplaySelection> selection)
        {
            if (selection == null) return null;
            var copy = new List<TaskbarDisplaySelection>();
            foreach (var item in selection)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Id)) continue;
                copy.Add(new TaskbarDisplaySelection { Id = item.Id, Name = item.Name });
            }
            return copy;
        }
    }
}
