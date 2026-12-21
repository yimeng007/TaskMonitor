// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Common.IconKeys;

namespace task_monitor
{
    /// <summary>
    /// Borderless, Acrylic flyout shell. It holds no metric-specific UI — it just hosts
    /// one <see cref="IDetailView"/> (CPU/RAM/Disk/Net) chosen by the clicked column, plus the
    /// window chrome: acrylic tint, placement next to the taskbar's screen edge (above a
    /// bottom taskbar, below a top one, beside a side-docked one), focus-loss dismissal,
    /// and the pin toggle (parked in the hosted view's header, right of its title). A fresh window (and view) is created on every open and
    /// destroyed on dismiss so each appearance is "born active" (no inactive→active
    /// acrylic flash). Styled via FluentWpfCore <c>WindowMaterial</c> (persistent acrylic)
    /// + <c>WindowStyle="None"</c> + rounded corners. Each metric's actual content lives
    /// in its own detail view. On Win10 the acrylic is replaced by a LAYERED window
    /// (<c>AllowsTransparency</c>) painting its own rounded tint card (gotchas §40): the
    /// corner-rounding API is Win11-only, and the offscreen-applied accent is what lost
    /// the window's first frame there.
    ///
    /// Pinning turns the flyout into a little window with an iNKORE-drawn title bar: a
    /// Mica-filled band (caption title, caption ✕, drag surface) "grows out of the top" — the window
    /// shifts up by the band height so the content, the pin (next to the view's title)
    /// and the taskbar gap all stay exactly where they were — and the window
    /// survives focus loss. Unpinning collapses the band and returns the window to the
    /// exact spot the flyout occupied before pinning (the pinned window is draggable,
    /// so its current spot is not home). App tracks the transition via
    /// <see cref="PinStateChanged"/> so a new popup can open alongside a pinned one.
    /// </summary>
    public partial class DetailWindow : Window
    {
        private readonly SamplingController _sampling;
        private TaskbarWindow _owner;
        private bool _dark;
        private int _column = -1;
        private bool _dismissed;
        private IDetailView _current;

        // ---------- 视图实例缓存（2026-12-07）----------
        // 原来每次 ShowColumn 都 new 一个视图，反复切页要反复建控件/展开模板/排版，
        // 表现为"第一次点卡、后面切顺"。这里把**无一次性状态**的三个视图（CPU/内存/网络）
        // 缓存起来复用；磁盘与 GPU 带开关/标签状态（DiskDetailView 还依赖 Loaded 只触发一次），
        // 复用会让状态跨次残留，所以磁盘与 GPU 不进缓存，仍每次新建。
        private readonly IDetailView[] _viewCache = new IDetailView[5];

        private IDetailView CreateView(int column)
        {
            // 2026-12-08：边界兜底。switch 的 `_` 分支会把任何越界值静默当成网络页
            // （column=5 / -1 都不会崩，但显示的是错的页面）。当前调用方只传 0~4，
            // 属于防御性缺失；这里夹到合法范围，宁可显示 CPU 也不要静默错页。
            if (column < 0 || column > 4) column = 0;

            bool cacheable = column == 0 || column == 1 || column == 4;   // CPU / 内存 / 网络
            if (cacheable)
            {
                var hit = _viewCache[column];
                if (hit != null) return hit;
            }

            IDetailView v = column switch
            {
                0 => new CpuDetailView(_dark),
                1 => new RamDetailView(_dark),
                2 => new DiskDetailView(_dark),
                3 => new GpuDetailView(_dark),
                _ => new NetDetailView(_dark),    // 4
            };
            if (cacheable) _viewCache[column] = v;
            return v;
        }

        internal TaskbarWindow Anchor => _owner;

        internal void DetachAnchor(TaskbarWindow anchor)
        {
            if (!ReferenceEquals(_owner, anchor)) return;
            _owner = null;
            PinButton.IsEnabled = false;
        }

        internal DetailWindow(SamplingController sampling) : this(null, sampling) { }

        internal DetailWindow(TaskbarWindow owner, SamplingController sampling)
        {
            _sampling = sampling ?? throw new ArgumentNullException(nameof(sampling));
            InitializeComponent();
            _owner = owner;

            // The pin toggle is declared in the shell but shown inside the hosted view's
            // header (right of the title, centered with it). Detach it from the shell grid
            // here; ShowColumn parks it in each fresh view's PinSlot.
            ((Panel)PinButton.Parent).Children.Remove(PinButton);

            // Start offscreen so the first (unstyled) frame never flashes on screen;
            // <see cref="ShowColumn"/> moves it into place before it's seen.
            WindowStartupLocation = WindowStartupLocation.Manual;
            Top = -10000;
            Left = -10000;

            IsVisibleChanged += DetailWindow_IsVisibleChanged;

            // SizeToContent=Height resizes DOWNWARD from Top — but a taskbar flyout must
            // grow/shrink UPWARD (its bottom edge is the anchored one, 8px above the
            // taskbar). See DetailWindow_SizeChanged.
            SizeChanged += DetailWindow_SizeChanged;

            // SystemCommands.CloseWindowCommand (the caption ✕'s Command) is a plain
            // RoutedCommand — WPF's Window does NOT handle it, and with no CommandBinding
            // on the route its CanExecute is false, which DISABLES the button. iNKORE's
            // TitleBarControl registers these bindings on itself in its ctor; we do the
            // same here so the command finds a handler when it bubbles up from the button.
            CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (s, e) => Close()));

            // Drag source for pinned mode. handledEventsToo: controls that swallow the
            // press (list ScrollViewer etc.) still count as drag surfaces; only real
            // interactive controls are filtered out in the handler.
            AddHandler(MouseLeftButtonDownEvent,
                new MouseButtonEventHandler(Window_MouseLeftButtonDown), handledEventsToo: true);

            // Win10 (pre-Win11): NO acrylic. DWMWA_WINDOW_CORNER_PREFERENCE (the rounding the
            // material relies on) doesn't exist there, a window region can't shape the blur
            // (§36's measurement), and the accent applied at SourceInitialized — while the
            // window is still parked offscreen — is what lost the first frame to Win10's DWM
            // (the "detail opens blank / header missing until the next tick" report, §40).
            // Instead the window goes LAYERED (AllowsTransparency — the only Win10 path to
            // TRUE per-pixel alpha: the extended-frame "transparent surface" recipe renders
            // alpha-0 pixels BLACK once no accent sits behind them — the reported dark veil
            // and black corner fringe) and paints its own rounded tint card — the floating
            // widget's trade-off (§36); tint/outline brushes in ApplyTheme.
            if (!TaskbarWindow.IsWin11OrLater)
            {
                windowMaterial.MaterialMode = FluentWpfCore.Interop.MaterialType.None;
                AllowsTransparency = true;
                RootBorder.CornerRadius = new CornerRadius(8);
                RootBorder.BorderThickness = new Thickness(1);
            }

            // Resolve the theme once: tint the persistent acrylic, and pass dark to the view.
            // (A live switch re-runs this via ApplyTheme — App hooks the ThemeManager's
            // ActualApplicationThemeChanged.)
            ApplyTheme();
        }

        /// <summary>
        /// (Re)apply the current app theme to the parts NOT driven by DynamicResource: the
        /// FluentWpfCore acrylic tint and the hosted view's tooltip/chart colors. Called by
        /// the ctor, and again by App whenever the effective theme flips (settings 主题
        /// combo, or a system-theme change while 跟随系统). The theme source is
        /// <see cref="ThemeManager.Current"/>.<c>ActualApplicationTheme</c> — NOT
        /// GetActualTheme(this): that attached property is only pushed to IsThemeAware
        /// (iNKORE modern) windows, so on this plain FluentWpfCore window it would read
        /// the Light default forever.
        /// </summary>
        public void ApplyTheme()
        {
            bool wasDark = _dark;
            _dark = ThemeManager.Current.ActualApplicationTheme == ApplicationTheme.Dark;

            // 2026-12-07：缓存里的 CPU/内存/网络视图是旧主题造出来的。
            // 主题真的变了就清空缓存，下次打开按新主题重建（否则前景色仍是旧的）。
            if (wasDark != _dark)
                System.Array.Clear(_viewCache, 0, _viewCache.Length);
            // The tints come from the SHARED constants (WindowBackdropInterop) — the floating
            // widget's CARD is painted with the very same values, which is what keeps the
            // widget's background the same colour as this popup's (the widget has no blur of
            // its own; see that file for why).
            var tint = TintColor(_dark
                ? WindowBackdropInterop.DarkAcrylicTint
                : WindowBackdropInterop.LightAcrylicTint);
            if (TaskbarWindow.IsWin11OrLater)
            {
                windowMaterial.CompositonColor = tint;
                windowMaterial.IsDarkMode = _dark;
            }
            else
            {
                // Win10 (no material — see the ctor): the same tint as an OPAQUE card fill
                // (no blur behind it, so translucency only ever read as a grey veil — user
                // call, 2026-09-30), plus the 1px edge DWM's frame would have painted, by
                // the CardBorderAlpha* rule — a dark line on a light card, a light one on
                // dark.
                tint.A = 255;
                RootBorder.Background = new SolidColorBrush(tint);
                RootBorder.BorderBrush = new SolidColorBrush(_dark
                    ? Color.FromArgb((byte)(WindowBackdropInterop.CardBorderAlphaDark * 255), 255, 255, 255)
                    : Color.FromArgb((byte)(WindowBackdropInterop.CardBorderAlphaLight * 255), 0, 0, 0));
            }
            _current?.ApplyTheme(_dark);
        }

        // 0xAARRGGBB (the native accent GradientColor spelling) → a WPF Color for
        // FluentWpfCore's WindowMaterial.
        private static Color TintColor(int argb)
            => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

        private void DetailWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            // Updates arrive via the shared sampler's push (App.SnapshotChanged → Refresh);
            // just do one immediate refresh on show.
            if (IsVisible) Refresh();
        }

        // ---------- Startup cold-start pre-warm ----------
        /// <summary>启动预热：离屏把外壳与五个详情页各建一遍再销毁，把 JIT / BAML 解析 /
        /// 样式模板实例化 / 亚克力初始化这些一次性成本提前付掉。窗口不显示、不抢焦点
        /// （与 ShowColumn 不同，这里没有 Activate / 置顶）。</summary>
        internal void Prewarm()
        {
            if (!PrewarmBegin()) return;
            try
            {
                for (int i = 0; PrewarmStep(i); i++) { }
                PrewarmFinish();
            }
            catch (Exception ex)
            {
                Logger.Warn("启动预热失败（仅首次点击会慢一些，已跳过）", ex);
                try { PrewarmAbort(); } catch { /* 网络请求已取消 */ }
            }
        }

        // ---------- 分步预热（2026-11-25）----------
        // 原来 5 个视图在 UI 线程一口气建完（实测占住约 1~2 秒），用户此时点任务栏会"没反应"。
        // 拆成一步一个视图：每步之间让出 Dispatcher，用户可以插进来；用户一开窗就放弃剩余步骤。

        // 预热用的**一次性**视图实例：只为让 XAML 模板/样式/字体在启动阶段就实例化好（
        // 这些是后续 new 视图变快的原因）。PrewarmFinish() 会把整个数组丢掉 —— 不要指望
        // 这里能"复用"实例，真正显示用的是 ShowColumn 里 new 出来的那一批。
        private IDetailView[] _prewarmProbeViews;
        private int _prewarmIndex;
        private bool _prewarmActive;

        /// <summary>预热第 0 步：把预热窗口显示到屏幕外（不抢焦点）。失败返回 false。</summary>
        internal bool PrewarmBegin()
        {
            if (_prewarmActive) return true;
            try
            {
                ShowActivated = false;
                Show();
                _prewarmProbeViews = new IDetailView[]
                {
                    new CpuDetailView(_dark),
                    new RamDetailView(_dark),
                    new DiskDetailView(_dark),
                    new GpuDetailView(_dark),
                    new NetDetailView(_dark),
                };
                _prewarmIndex = 0;
                _prewarmActive = true;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn("预热窗口创建失败（跳过，仅首次点击慢一些）", ex);
                return false;
            }
        }

        /// <summary>预热一个视图；返回 true 表示还有下一个。用户已开窗时立刻返回 false。</summary>
        internal bool PrewarmStep(int index)
        {
            if (!_prewarmActive) return false;
            try
            {
                if (index < 0 || index >= _prewarmProbeViews.Length) return false;
                ContentHost.Content = _prewarmProbeViews[index];
                UpdateLayout();     // 展开模板 / 实例化样式 / 排版文字
                Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                _prewarmIndex = index + 1;
                return _prewarmIndex < _prewarmProbeViews.Length;
            }
            catch (Exception ex)
            {
                Logger.Warn("预热某个视图失败（已跳过该视图）", ex);
                _prewarmIndex = index + 1;
                return _prewarmIndex < _prewarmProbeViews.Length;
            }
        }

        /// <summary>预热结束：清空内容并丢掉预热窗口。</summary>
        internal void PrewarmFinish()
        {
            try
            {
                ContentHost.Content = null;
                _dismissed = true;
                Close();
            }
            catch { /* 窗口可能已关闭 */ }
            _prewarmActive = false;
            _prewarmProbeViews = null;
        }

        /// <summary>用户抢先用窗口 / 程序要退出：放弃剩余预热并收掉窗口。</summary>
        internal void PrewarmAbort() => PrewarmFinish();

        // ---------- 底部锚定增长（任务栏在底部、未固定时）----------
        // SizeToContent 让窗口从顶边向下长；若内容变高，底边会压进任务栏。这里按 delta 反推 Top，
        // 让底边钉住（并把 8px 间隙还原），再夹进工作区。固定窗不适用 —— 它由用户自由摆放。
        private double _lastHeight = -1;
        // SetPinned shifts Top itself around the band's height change; the band's
        // SizeChanged arrives on the LATER async layout pass, so a plain "IsPinned"
        // check can't cover the unpin direction (IsPinned is already false by then) —
        // skip exactly one height change after a pin toggle.
        private bool _skipNextHeightAnchor;

        private void DetailWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.HeightChanged) return;
            double newHeight = e.NewSize.Height;
            if (_lastHeight < 0) { _lastHeight = newHeight; return; }   // first layout: ShowColumn positions
            double delta = newHeight - _lastHeight;
            _lastHeight = newHeight;
            if (Math.Abs(delta) < 0.01) return;
            if (_skipNextHeightAnchor) { _skipNextHeightAnchor = false; return; }
            // 2026-12-01（实测）：把自适应高度的关键状态记一行，
            // 便于判断是"固定窗不锚定"还是"内容已变矮但底边没跟"。
            Logger.Debug(Logger.LogChannel.Main,
                $"[自适应] 高度 {_lastHeight - delta:F0}→{newHeight:F0}（{delta:+0;-0}）"
                + $" 固定={IsPinned} 任务栏边={_taskbarEdge} Top={Top:F0}"
                + $" 内容高={ContentHost.ActualHeight:F0}");

            // 固定窗也保持底边：否则内容一变矮，底边就上移留白（取消固定后尤其明显）。
            if (_taskbarEdge != 0 && !IsPinned) return;   // 非底部任务栏的自由窗：从固定 Top 向下长
            Top -= delta;
            ClampToWorkArea(0);
        }

        // ---------- Column switching ----------
        public void ShowColumn(int column)
        {
            if (_owner == null) throw new InvalidOperationException("DetailWindow has no taskbar anchor.");
            _column = column;
            _current = CreateView(column);
            // Network panel just opened: ask the sampler to refresh Wi-Fi details on its
            // background thread (only if the cache is stale — a hit reuses it with zero wlanapi).
            // wlanapi is location-sensitive, so this is its sole trigger; the idle sampler path
            // never calls it, which keeps the taskbar location indicator off otherwise. Prewarm
            // builds views directly (not via ShowColumn), so this never fires at startup.
            if (column == 4)
            {
                _sampling.RequestWifiDetails();      // WiFi 详情（位置敏感，只在这里触发）
                _sampling.RequestNetworkRefresh("打开网络面板");   // 公网 IP / 延迟立刻查一次，别让三态行卡在"检测中/网关不通"
            }
            // 切页时**先把旧内容摘掉再挂新的** —— 否则会看到上一页残留的内容（如 CPU 页冒出网络峰值文字）。
            // 直接替换 Content 时，旧视图的排版结果会在这一帧里残留（窗口是亚克力无背景，
            // 旧文字会透到新页面上），肉眼看起来就是"两个页面的文字串在一起"。
            // 摘掉 + 立即重排，等于让这一帧先清空，再画新内容。
            ContentHost.Content = null;
            ContentHost.UpdateLayout();
            ContentHost.Content = _current;

            // Park the pin toggle in the fresh view's header slot (right of its title).
            // Detach from the previous view's slot first — an element can't have two
            // logical parents. (No ?. here: null-conditional assignment is a preview
            // feature that the WPF markup-compile pass rejects.)
            if (PinButton.Parent is ContentControl oldSlot) oldSlot.Content = null;
            _current.PinSlot.Content = PinButton;

            Show();
            // Activate BEFORE positioning: on this Windows build SetWindowPos(HWND_TOPMOST)
            // silently no-ops (returns TRUE, but WS_EX_TOPMOST never gets set) when the
            // window is not the foreground window at call time — exactly what happens to
            // windows opened in the first seconds after the (elevated) process starts,
            // while the implicit show-activation keeps losing the foreground lock. Once we
            // hold the foreground, the topmost band sticks (and survives later deactivation).
            Activate();
            // Best-effort foreground steal (the click that opened us already gave our
            // process foreground rights, so this succeeds).
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero) WindowInterop.SetForegroundWindow(hwnd);
            PositionNearTaskbar(column);
            // The HWND was born offscreen, so this first move can synchronously deliver
            // WM_DPICHANGED and rescale it to the clicked monitor. Flush that layout, then
            // anchor again using the FINAL physical size; the first pass only chooses the DPI.
            UpdateLayout();
            PositionNearTaskbar(column);
            EnsureTopmost();

            // 2026-12-08：切页后立即填一次数据。
            // 原来这里不刷新，靠下一个采样 tick（0.5~2 秒）才填内容 —— 用户点"磁盘"页后
            // 会先看到空页或上一次的旧数字。IsVisibleChanged 只在首次 Show 时触发，
            // 后续切页窗口已可见，覆盖不到。放在 EnsureTopmost 之后是因为此时布局已完成、
            // 图表控件有实际尺寸（Early refresh 在 ActualWidth=0 时量不出宽度）。
            Refresh();

            // Win10: force one more present now that the window sits at its final on-screen
            // spot — the first frame of a window born offscreen can still be dropped by
            // Win10's DWM (the "blank until the next tick" half of §40; a tick's refresh only
            // ever re-dirtied the DYNAMIC elements, which is why the static header stayed
            // missing while the numbers came back).
            if (!TaskbarWindow.IsWin11OrLater)
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, new Action(() =>
                {
                    InvalidateVisual();
                    var h = new WindowInteropHelper(this).Handle;
                    if (h != IntPtr.Zero)
                        WindowInterop.SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0,
                            WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOZORDER
                            | WindowInterop.SWP_NOACTIVATE | WindowInterop.SWP_FRAMECHANGED);
                }));
        }

        // The silent-no-op failure mode above is verified, not trusted: after positioning,
        // check the band actually took and re-apply it if it didn't (foreground may arrive
        // a few dispatcher rounds late in the early-process window).
        private int _topmostRetries;

        private void EnsureTopmost()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            long ex = WindowInterop.GetWindowLongPtr(hwnd, WindowInterop.GWL_EXSTYLE).ToInt64();
            if ((ex & WindowInterop.WS_EX_TOPMOST) != 0) return;   // already in the band
            if (WindowInterop.GetForegroundWindow() != hwnd) WindowInterop.SetForegroundWindow(hwnd);
            WindowInterop.SetWindowPos(hwnd, WindowInterop.HWND_TOPMOST, 0, 0, 0, 0,
                WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOACTIVATE);
            ex = WindowInterop.GetWindowLongPtr(hwnd, WindowInterop.GWL_EXSTYLE).ToInt64();
            if ((ex & WindowInterop.WS_EX_TOPMOST) == 0 && _topmostRetries++ < 10)
                Dispatcher.BeginInvoke(new Action(EnsureTopmost),
                    System.Windows.Threading.DispatcherPriority.Background);
        }

        // ---------- Following the floating widget's drag ----------
        /// <summary>跟随悬浮窗一起拖动（App 把 FloatingDragged 接过来）。
        /// 入参与出参都是物理像素（GetWindowRect + SetWindowPos），不依赖 WPF 的 Left/Top；
        /// 位移各自夹进工作区 —— 悬浮窗可以拖到屏幕边缘，而窗口不会被带出屏。
        /// Z 序不动（SWP_NOZORDER）。</summary>
        internal void FollowFloatingDrag(int dxPhysical, int dyPhysical)
        {
            if (dxPhysical == 0 && dyPhysical == 0) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !WindowInterop.GetWindowRect(hwnd, out var r)) return;
            int w = r.right - r.left, h = r.bottom - r.top;
            int x = r.left + dxPhysical, y = r.top + dyPhysical;

            IntPtr mon = WindowInterop.MonitorFromWindow(hwnd, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon != IntPtr.Zero && WindowInterop.GetMonitorInfoW(mon, ref mi))
            {
                if (x < mi.rcWork.left) x = mi.rcWork.left;
                if (x + w > mi.rcWork.right) x = Math.Max(mi.rcWork.left, mi.rcWork.right - w);
                if (y < mi.rcWork.top) y = mi.rcWork.top;
                if (y + h > mi.rcWork.bottom) y = Math.Max(mi.rcWork.top, mi.rcWork.bottom - h);
            }

            // A pinned window remembers the spot the flyout occupied before pinning, to restore
            // on unpin — the widget has moved since, so that spot has to move with it (in DIP,
            // which is what _prePin* are): unpinning must land beside the widget's NEW position,
            // not back where the widget used to be.
            if (IsPinned)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                _prePinLeft += dxPhysical / dpi.DpiScaleX;
                _prePinTop += dyPhysical / dpi.DpiScaleY;
            }

            WindowInterop.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0,
                WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOZORDER | WindowInterop.SWP_NOACTIVATE);
        }

        // ---------- Placement: next to the taskbar's screen edge, aligned to the column ----------
        private void PositionNearTaskbar(int column)
        {
            var owner = _owner;
            if (owner == null) return;
            IntPtr overlay = owner.OverlayHwnd;
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (overlay == IntPtr.Zero || hwnd == IntPtr.Zero) return;

            if (!WindowInterop.GetWindowRect(overlay, out var orect)) return;
            if (!WindowInterop.GetWindowRect(hwnd, out var wrect)) return;

            int w = wrect.right - wrect.left;
            int h = wrect.bottom - wrect.top;
            // Which screen edge the taskbar is docked to (0=bottom 1=top 2=left 3=right):
            // the popup opens INWARD from that edge. Left/right are a SIDE-docked taskbar —
            // the classical (Win10) family, or on Win11 26H2 the native 任务栏位置 左侧/右侧.
            // Remembered for the SizeChanged anchor — only a bottom taskbar's flyout grows
            // upward.
            int edge = TaskbarWindow.GetTaskbarEdge(overlay);
            _taskbarEdge = edge;

            int left, top;
            if (edge <= 1)
            {
                // Columns aren't equal width — centre the popup on the clicked column's
                // true centre. The overlay's layout follows the sampling switches (hidden
                // metrics are gone), so both numbers come from the owner's live layout.
                double logicalWidth = owner.LogicalWidth;
                if (logicalWidth <= 0) return;   // every metric off — nowhere to anchor
                double ratio = owner.ColumnCenter(column) / logicalWidth;
                double centerX = orect.left + (orect.right - orect.left) * ratio;
                left = (int)Math.Round(centerX - w / 2.0);
                top = edge == 0 ? orect.top - h - 8      // just above a bottom taskbar row
                                : orect.bottom + 8;      // just below a top taskbar row
            }
            else
            {
                // Side-docked (vertical) taskbar: centre on the column strip's Y centre.
                double logicalHeight = owner.LogicalHeight;
                if (logicalHeight <= 0) return;
                double ratio = owner.ColumnCenterY(column) / logicalHeight;
                double centerY = orect.top + (orect.bottom - orect.top) * ratio;
                top = (int)Math.Round(centerY - h / 2.0);
                left = edge == 2 ? orect.right + 8       // right of a left-docked taskbar
                                 : orect.left - w - 8;   // left of a right-docked one
            }

            IntPtr mon = WindowInterop.MonitorFromWindow(overlay, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon != IntPtr.Zero && WindowInterop.GetMonitorInfoW(mon, ref mi))
            {
                int workLeft = mi.rcWork.left + 8;
                int workRight = mi.rcWork.right - 8;
                if (left < workLeft) left = workLeft;
                if (left + w > workRight) left = workRight - w;
                if (top < mi.rcWork.top) top = mi.rcWork.top; // taller popup than work area
                if (top + h > mi.rcWork.bottom) top = mi.rcWork.bottom - h;   // top/side edges can overflow the bottom
            }

            WindowInterop.SetWindowPos(hwnd, WindowInterop.HWND_TOPMOST, left, top, 0, 0,
                WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOACTIVATE);
        }

        // The edge PositionNearTaskbar last placed us against (0=bottom). The unpinned
        // flyout's upward-growth anchor (DetailWindow_SizeChanged) only applies on a
        // bottom taskbar; elsewhere the Top stays put and the window grows downward.
        private int _taskbarEdge;

        // ---------- Live data (refresh the hosted view) ----------
        internal void Refresh()
        {
            var s = _sampling.LatestSnapshot;
            if (s == null) return; // sampler hasn't produced a snapshot yet
            _current?.Refresh(s);
        }

        // ---------- Pinned mode ----------
        /// <summary>The hit slot this window shows (0–4: CPU/内存/磁盘/GPU/网络), as passed to <see cref="ShowColumn"/>.</summary>
        public int Column => _column;

        /// <summary>True while pinned: focus loss no longer closes the window.</summary>
        public bool IsPinned { get; private set; }

        /// <summary>Raised on the UI thread when the user toggles the pin. App moves the
        /// window between the transient popup slot and its pinned-window list.</summary>
        public event Action<DetailWindow, bool> PinStateChanged;

        private void PinButton_Checked(object sender, RoutedEventArgs e) => SetPinned(true);
        private void PinButton_Unchecked(object sender, RoutedEventArgs e) => SetPinned(false);

        private void SetPinned(bool pinned)
        {
            if (IsPinned == pinned) return;
            IsPinned = pinned;
            // The band adds/removes its height ABOVE the content. On pin, nudge the window
            // up by the same amount so the content (and the taskbar gap) stays put — the
            // bar visually "grows out of the top". On unpin, return to the exact spot the
            // flyout occupied before pinning (a pinned window is freely draggable, so
            // wherever it happens to be now is not home). The pin sits in the view's
            // header in both forms, so it never moves on screen either.
            double bandDelta = TitleBarBand.Height + TitleBarBand.BorderThickness.Bottom;
            // The band toggle's SizeChanged arrives on the async layout pass AFTER this
            // method — the bottom-anchor must not re-anchor a move we just did by hand.
            _skipNextHeightAnchor = true;
            TitleBarBand.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
            if (pinned)
            {
                _prePinLeft = Left;
                _prePinTop = Top;
                Top -= bandDelta;
                ClampToWorkArea(bandDelta);
            }
            else
            {
                Left = _prePinLeft;
                Top = _prePinTop;
                ClampToWorkArea(-bandDelta);
                // 2026-12-01：固定期间内容变矮过的话，恢复 _prePinTop 后窗口比原来矮一截，
                // 底边就浮在任务栏上方（"取消固定没自动落底"）。布局完成后再贴一次底。
                Dispatcher.BeginInvoke(new Action(AnchorBottomToWorkArea),
                    System.Windows.Threading.DispatcherPriority.Loaded);
            }
            Title = pinned ? (_column switch { 0 => "CPU", 1 => "内存", 2 => "磁盘", 3 => "GPU", _ => "网络" }) : "Detail";
            // Keep the overlay's pressed/selected highlight in step with the form:
            // pinned → the column is press-disabled, so it must not look pressed;
            // unpinned → the flyout is open again, so its column is selected (restores
            // the "flyout open ⟺ column selected" invariant; the next click toggles it
            // closed instead of tearing down + reopening).
            if (pinned) _owner?.RequestDeselect(_column);
            else _owner?.RequestSelect(_column);
            PinIcon.Icon = pinned ? FluentSystemIcons.Pin_16_Filled : FluentSystemIcons.Pin_16_Regular;
            PinButton.ToolTip = pinned ? "取消固定" : "固定";
            PinStateChanged?.Invoke(this, pinned);
        }

        private double _prePinLeft;
        private double _prePinTop;

        // Keep the nudged window inside its monitor's work area. heightDelta is the
        // pending SizeToContent change (ActualHeight hasn't re-measured yet).
        /// <summary>把窗口底边贴到工作区底部（留 8px 给任务栏）—— 取消固定后"自动落底"用。</summary>
        private void AnchorBottomToWorkArea()
        {
            if (IsPinned) return;   // 期间又被固定了，别动
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            IntPtr mon = WindowInterop.MonitorFromWindow(hwnd, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO
            {
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WindowInterop.MONITORINFO>(),
            };
            if (mon == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(mon, ref mi)) return;

            var dpi = VisualTreeHelper.GetDpi(this);
            double workTop = mi.rcWork.top / dpi.DpiScaleY;
            double workBottom = mi.rcWork.bottom / dpi.DpiScaleY;
            Top = Math.Max(workTop, workBottom - 8 - ActualHeight);
            Logger.Debug(Logger.LogChannel.Main,
                $"[自适应] 取消固定→落底 Top={Top:F0} 高度={ActualHeight:F0}");
        }


        private void ClampToWorkArea(double heightDelta)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            IntPtr mon = WindowInterop.MonitorFromWindow(hwnd, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(mon, ref mi)) return;

            var dpi = VisualTreeHelper.GetDpi(this);
            double workTop = mi.rcWork.top / dpi.DpiScaleY;
            double workBottom = mi.rcWork.bottom / dpi.DpiScaleY;
            double height = ActualHeight + heightDelta;
            if (Top < workTop) Top = workTop;
            if (Top + height > workBottom) Top = Math.Max(workTop, workBottom - height);
        }

        // Pinned windows are freely draggable: any left-press that didn't land on an
        // interactive control drags the whole (borderless) window.
        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!IsPinned || e.ButtonState != MouseButtonState.Pressed) return;
            if (IsOnInteractiveControl(e.OriginalSource as DependencyObject)) return;
            DragMove();
        }

        private static bool IsOnInteractiveControl(DependencyObject d)
        {
            // 固定模式下窗口整体可拖动，靠这个判断「这一下是不是点在控件上」。
            // 2026-11-23 修：原来只认 ButtonBase / ScrollBar，iNKORE 的 ToggleSwitch
            // 不是 ButtonBase（它直接继承 Control），于是固定后点「汇总」开关会被当成
            // 拖动 → DragMove 抢走鼠标，开关点不动。这里把常见的输入控件都算进来。
            while (d != null)
            {
                if (d is ButtonBase          // 含 ToggleButton（图钉本身就是）
                    || d is ScrollBar
                    || d is iNKORE.UI.WPF.Modern.Controls.ToggleSwitch
                    || d is System.Windows.Controls.Primitives.Selector   // TabItem / ListBoxItem / ComboBox 选中项
                    || d is System.Windows.Controls.Primitives.TextBoxBase
                    || d is System.Windows.Controls.Primitives.Thumb
                    || d is Slider
                    || d is ComboBox)
                    return true;
                d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return false;
        }

        // ---------- Focus loss → hide (event-driven; no polling) ----------
        private void Window_Deactivated(object sender, EventArgs e)
        {
            // A pinned window keeps living on focus loss — it closes via its ✕ button.
            if (_dismissed || IsPinned) return;
            _dismissed = true;
            _owner?.RequestDeselect(_column);
            Close();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            // If the close didn't come from the deactivate path (✕ button, Alt+F4, App
            // teardown), the overlay may still be highlighting our column — clear it.
            // Column-aware, so it's a no-op if the selection has since moved on.
            if (!_dismissed) _owner?.RequestDeselect(_column);
            // New window per open: allow real destruction. Flag dismissed so a
            // deactivation fired during close is a no-op.
            _dismissed = true;
        }
    }
}
