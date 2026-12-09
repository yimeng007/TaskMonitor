// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using iNKORE.UI.WPF.Modern.Common.IconKeys;
using iNKORE.UI.WPF.Modern.Controls;

namespace task_monitor
{
    /// <summary>
    /// The settings window — a WinUI-look shell (iNKORE modern window style + Mica)
    /// whose left pane is an iNKORE NavigationView, one item per 类别 (Win11 Settings
    /// style; PaneDisplayMode Auto — labeled ≥1008 DIP, icon-compact 641–1007, minimal
    /// hamburger below): 通用 (开机自启动 / 采样间隔 / 检查更新 / 更新源), 外观 (主题 / 任务栏位置开关 ——
    /// 一个展开项，里面的子项是任务栏位置；该项不存在时则退化成一张普通卡片，
    /// i.e. on the classical Win10 taskbar — plus 紧凑模式, 显示分割线, 项目顺序 (the shared
    /// taskbar/floating drag-to-reorder list), and 悬浮模式 with its five sub-cards), 采样项目 (one expander per metric, the toggle in
    /// its content area enabling/disabling that metric's sampling; 磁盘's and GPU's
    /// expanders also hold 显示方式 + the specific-device picker, GPU's additionally the
    /// 任务栏显示 (使用率/温度/两者) trio with 温度来源 and 温度单位, 网络's the 适配器
    /// picker, the 公网 IP lookup switch and the Clash/Mihomo integration (switch +
    /// endpoint + 测试连接); plus the section-wide 合并相同程序 card); 关于 lives at the
    /// pane's bottom-left (FooterMenuItems) and is NOT a card page — a centred hero
    /// (logo/name/version pill), the app's own live CPU waveform (push-fed by
    /// <see cref="RefreshAbout"/> off App's SnapshotChanged pump — no timer here), two
    /// plain link buttons and the copyright line. Each 类别
    /// is its own TouchDragScrollViewer page, switched by VISIBILITY in
    /// <see cref="NavView_SelectionChanged"/> — NOT Frame navigation, so the window
    /// keeps one namescope: every control/handler pair (and the ctor's initial-state
    /// push into all of them, visible page or not) works exactly as the old single
    /// scroll page did, and each page keeps its own scroll position across switches.
    /// Opened from the taskbar overlay's right-click menu (App keeps at most one
    /// instance). Every card is live: initial values + change callbacks arrive via the
    /// ctor (App owns settings.yaml, the scheduled task, the app theme and the taskbar
    /// overlay).
    /// </summary>
    public partial class SettingsWindow : Window
    {
        private readonly Action<bool, int> _placementChanged;
        private readonly Action<IReadOnlyList<TaskbarDisplaySelection>> _displaySelectionChanged;
        private readonly Action<bool> _autoStartChanged;
        private readonly Action<int> _themeChanged;           // 0=跟随系统 1=浅色 2=深色
        private readonly Action<bool> _compactChanged;        // 紧凑模式 (the item pitch)
        private readonly Action<bool> _showSeparatorsChanged; // 显示分割线 (taskbar + floating)
        private readonly Action<bool> _showNetMonthUsageChanged; // 弹窗显示本月流量
        private readonly Action<bool> _showNetTodayUsageChanged; // 弹窗显示今日流量
        private readonly Action<bool> _netUsageFixedGbChanged;   // 累计流量固定按 GB 显示
        private readonly Action<int> _netHistoryKeepChanged;      // 多月历史保留月数（1~12）
        private readonly Action<bool> _netHistoryShowChanged;     // 是否显示「往月」那一行
        private readonly Action<bool> _overlayUsageGraphChanged; // 已用走势 (taskbar + floating)
        private readonly Action<string> _overlayGraphColorChanged; // 曲线颜色 (hex, null = 跟随系统)
        private readonly List<Button> _graphSwatches = new List<Button>();
        private readonly Action<IReadOnlyList<int>> _itemOrderChanged;
        private readonly List<MetricOrderItem> _itemOrderItems = new List<MetricOrderItem>();
        private MetricOrderItem _dragItem;
        private Point _dragStart;
        private readonly Action<bool> _floatingChanged;       // 悬浮模式 (the whole form flips)
        private readonly Action<bool> _floatingTopmostChanged; // 悬浮模式 → 置顶显示
        private readonly Action<bool> _floatingOutOfBoundsChanged; // 悬浮模式 → 允许超出屏幕边界
        private readonly Action<bool> _floatingEdgeHideChanged; // 悬浮模式 → 贴边隐藏
        private readonly Action<bool> _floatingFullscreenHideChanged; // 悬浮模式 → 全屏时隐藏
        private readonly Action<double> _floatingOpacityChanged; // 悬浮模式 → 透明度 (0.2–1.0)
        private readonly Action<int> _intervalChanged;        // ms: 500 / 1000 / 2000
        private readonly Action<int, bool> _samplingChanged;  // (overlay hit slot 0–4, enabled)
        private readonly Action<bool> _mergeSamePathChanged;  // 合并相同程序
        private readonly Action<int, int> _diskDisplayChanged; // (mode 0=平均 1=最高 2=特定, PhysicalDrive index)
        private readonly Action<int, int> _gpuDisplayChanged;  // (mode 0=平均 1=最高 2=特定, "GPU N" number)
        private readonly Action<int, int, bool> _gpuTaskbarContentChanged; // (content 0=使用率 1=温度 2=两者, 温度来源 -1=最高, 华氏度)
        private readonly Action<string, string> _netAdapterChanged; // (adapter Id or "" = 自动, display name)
        private readonly Action<bool> _publicIpLookupChanged;       // 公网 IP lookup
        private readonly Action<bool, string, string> _clashApiChanged; // (enabled, controller address or "" = default, API secret)
        private readonly Action<bool> _updateCheckChanged;  // 检查更新
        private readonly Action<int> _updateSourceChanged;  // 0=CNB 1=GitHub
        private readonly Action<Action<string>> _checkUpdateNow;   // 手动「立即检查」
        // Reads SamplingController's latest snapshot — the About page's live
        // CPU waveform; the same single-source push model as the detail windows.
        private readonly Func<SystemSnapshot> _snapshotProvider;
        // 500ms single-shot debounce for the two Clash text boxes — a yaml write +
        // sampler retarget must not fire on every keystroke.
        private DispatcherTimer _clashDebounce;
        // Guards the event handlers while the ctor pushes the initial state into the
        // controls (setting IsOn / SelectedIndex fires Toggled / SelectionChanged).
        private bool _loaded;

        // 横排 + 「左对齐」时位置选择被锁死（没有任何横向空位）；_suppressToggle 用来抑制
        // 程序自己改 IsOn 时触发的 Toggled（否则会被当成用户操作、又弹一次窗）。
        private bool _anchorLocked;
        private bool _suppressToggle;

        // 上一次判定的 (竖直, 居中)。null = 还没判过。RefreshAnchorAvailability 只在这个值
        // 变化时重设界面，1 秒一次的轮询才不会把 Description 反复刷一遍。
        private (bool vertical, bool centered)? _alignCache;
        private DispatcherTimer _alignWatch;

        // 用户真正选的位置开关状态（= settings.yaml 里的值）。锁定期间界面被强制显示成「关」，
        // 但配置**不写**；解锁时按它恢复界面并通知覆盖层重新按 anchor 摆放 —— 否则会出现
        // 「界面显示关、程序却按开摆放」的分裂（2026-11-10）。用户在解锁状态下自己拨开关时同步更新。
        private bool _configuredOnLeft;
        // 任务栏位置开关挂在哪：Win11 用展开项，经典（Win10）任务栏用普通卡片
        // taskbar (see the ctor) — only the one actually shown gets enabled/disabled.
        private readonly Control _onLeftHost;

        private sealed class MetricOrderItem
        {
            public int Slot { get; set; }
            public string Name { get; set; }
        }

        /// <param name="overlayOnLeft">任务栏位置开关：开 = 按 anchor 摆放，关 = 固定最左端
        /// <param name="anchorIndex">当前任务栏位置：下拉的选中索引
        /// （旧配置的回退逻辑见 App.AnchorIndexOf）。</param>
        /// <param name="placementChanged">每次用户改动都回报 (onLeft, anchor)；anchor 是下拉选中索引。</param>
        /// <param name="autoStartOn">登录计划任务当前是否存在。</param>
        /// <param name="autoStartChanged">回报请求的开/关；schtasks 失败时 App 调
        /// <see cref="SyncAutoStart"/> 把开关拨回实际状态。</param>
        /// <param name="themeIndex">0=跟随系统 (yaml null) 1=浅色 2=深色.</param>
        /// <param name="compactLayout">Current 紧凑模式 state (yaml null = the off default).</param>
        /// <param name="compactLayoutChanged">立即生效（两种形态一起重排重定尺寸）。</param>
        /// <param name="showSeparators">Current 显示分割线 state (yaml null = the on default).</param>
        /// <param name="showSeparatorsChanged">立即重绘，不改布局。</param>
        /// <param name="itemOrder">Current slot order, shared by the taskbar and floating forms.</param>
        /// <param name="itemOrderChanged">Reported once after a drag is dropped or the order is reset.</param>
        /// <param name="floatingMode">Current 悬浮模式 state (yaml null = the off default).</param>
        /// <param name="floatingChanged">App 会在另一种形态下重建窗口（任务栏子窗 ⟷ 桌面悬浮窗）。</param>
        /// <param name="floatingTopmost">Current 置顶显示 state (yaml null = the on default);
        /// floating form only.</param>
        /// <param name="floatingTopmostChanged">Reported with the requested on/off — applied
        /// live (no rebuild).</param>
        /// <param name="floatingEdgeHide">Current 贴边隐藏 state (yaml null = the off
        /// default); floating form only.</param>
        /// <param name="floatingEdgeHideChanged">立即生效（任务栏线程按原位重算停靠边）。</param>
        /// <param name="floatingFullscreenHide">Current 全屏时隐藏 state (yaml null = the on
        /// default); floating form only.</param>
        /// <param name="floatingFullscreenHideChanged">Reported with the requested on/off —
        /// applied live (the taskbar thread's fullscreen probe runs at once, then per
        /// tick).</param>
        /// <param name="floatingOpacity">Current 透明度 as 0.2–1.0 (yaml null = 1.0, the
        /// default); floating form only.</param>
        /// <param name="floatingOpacityChanged">Reported with the new 0.2–1.0 opacity on every
        /// slider step — App re-tints the widget live and persists debounced.</param>
        /// <param name="intervalMs">Current sampling interval (500/1000/2000).</param>
        /// <param name="intervalChanged">Reported with the new interval in ms.</param>
        /// <param name="samplingMask">Current per-metric sampling mask (SystemSampler.Mask*
        /// bits, in overlay hit-slot order).</param>
        /// <param name="samplingChanged">Reported with (slot, enabled) on every 采样 toggle.</param>
        /// <param name="mergeSamePath">Current 合并相同程序 state (yaml null = the on default).</param>
        /// <param name="diskDisplayIndex">Current 磁盘显示方式 combo index: 0=所有磁盘平均
        /// (yaml null) 1=最高利用率 2=特定磁盘.</param>
        /// <param name="pickedDiskIndex">The PhysicalDrive index the 特定磁盘 picker shows
        /// selected (yaml null = disk 0).</param>
        /// <param name="disks">The currently present physical disks (from the latest
        /// snapshot; null/empty when disk sampling is off) — the picker's items.</param>
        /// <param name="diskDisplayChanged">Reported with (modeIndex, PhysicalDrive index)
        /// on every 显示方式 / 特定磁盘 change.</param>
        /// <param name="gpuDisplayIndex">Current GPU 显示方式 combo index: 0=所有 GPU 平均
        /// 1=最高利用率 (yaml null, the default) 2=特定 GPU.</param>
        /// <param name="pickedGpuIndex">The "GPU N" number the 特定 GPU picker shows selected
        /// (yaml null = GPU 0).</param>
        /// <param name="gpus">The currently present GPU adapters (from the latest snapshot;
        /// null/empty when GPU sampling is off) — the picker's items.</param>
        /// <param name="gpuDisplayChanged">Reported with (modeIndex, "GPU N" number) on
        /// every 显示方式 / 特定 GPU change.</param>
        /// <param name="gpuContentIndex">0=使用率 (yaml null, the default) 1=温度
        /// 2=使用率+温度 — the 任务栏显示 combo.</param>
        /// <param name="pickedGpuTempIndex">The 温度来源 pick: -1 = 最高温度 (yaml null,
        /// the default), ≥0 = that "GPU N" number.</param>
        /// <param name="gpuTempUnitIndex">0=摄氏度 (yaml null, the default) 1=华氏度.</param>
        /// <param name="gpuTaskbarContentChanged">Reported with (contentIndex, 温度来源
        /// pick, 华氏度) on every 任务栏显示 / 温度来源 / 温度单位 change.</param>
        /// <param name="netAdapterId">The pinned adapter's NetworkInterface.Id (GUID);
        /// null/empty = 自动.</param>
        /// <param name="netAdapterName">The pinned adapter's display name, for the
        /// （未连接） placeholder when it's absent.</param>
        /// <param name="adapters">Every non-loopback adapter (Id + "Description (Name)"
        /// label), enumerated by App on settings open — the combo's items.</param>
        /// <param name="netAdapterChanged">Reported with (adapter Id or "" = 自动, its
        /// display name) on every 适配器 change.</param>
        /// <param name="publicIpLookupOn">The 公网 IP lookup switch state (yaml null = the
        /// on default).</param>
        /// <param name="publicIpLookupChanged">Reported with the requested on/off — takes
        /// effect live (the poll thread drops its cached address and stops BOTH the HTTP
        /// lookups and the 公网延迟 ICMP probe).</param>
        /// <param name="clashEnabled">The Clash/Mihomo integration switch state (yaml
        /// null = the on default).</param>
        /// <param name="clashApiAddress">The Clash/Mihomo controller address
        /// (host:port); null/empty = the 127.0.0.1:9090 default.</param>
        /// <param name="clashApiSecret">The controller's API secret; null/empty = none.</param>
        /// <param name="clashApiChanged">Reported with (enabled, address or "" = default,
        /// secret) — the switch reports immediately, text edits debounced 500ms.</param>
        /// <param name="updateCheckOn">Current 检查更新 state (yaml null = the on default).</param>
        /// <param name="updateCheckChanged">Reported with the requested on/off — takes
        /// effect on the next startup (the check runs once per launch).</param>
        /// <param name="updateSourceIndex">0=CNB (yaml null, the default) 1=GitHub.</param>
        /// <param name="snapshotProvider">Reads TaskbarWindow's LatestSnapshot (App's
        /// lambda) — the About page's live CPU waveform.</param>
        // internal: the signature mentions internal sampler types — App (same assembly) is
        // the only caller; the window is never instantiated from XAML.
        internal SettingsWindow(bool overlayOnLeft, int anchorIndex, Action<bool, int> placementChanged,
            bool snapToStartSupported,
            IReadOnlyList<TaskbarDisplayInfo> displays,
            IReadOnlyList<TaskbarDisplaySelection> selectedDisplays,
            Action<IReadOnlyList<TaskbarDisplaySelection>> displaySelectionChanged,
            bool autoStartOn, Action<bool> autoStartChanged,
            int themeIndex, Action<int> themeChanged,
            bool compactLayout, Action<bool> compactLayoutChanged,
            bool showSeparators, Action<bool> showSeparatorsChanged,
            bool showNetMonthUsage, Action<bool> showNetMonthUsageChanged,
            bool showNetTodayUsage, Action<bool> showNetTodayUsageChanged,
            bool netUsageFixedGb, Action<bool> netUsageFixedGbChanged,
            int netHistoryKeepMonths, Action<int> netHistoryKeepChanged,
            bool netHistoryShow, Action<bool> netHistoryShowChanged,
            bool overlayUsageGraph, Action<bool> overlayUsageGraphChanged,
            string overlayGraphColor, Action<string> overlayGraphColorChanged,
            IReadOnlyList<int> itemOrder, Action<IReadOnlyList<int>> itemOrderChanged,
            bool floatingMode, Action<bool> floatingChanged,
            bool floatingTopmost, Action<bool> floatingTopmostChanged,
            bool floatingAllowOutOfBounds, Action<bool> floatingAllowOutOfBoundsChanged,
            bool floatingEdgeHide, Action<bool> floatingEdgeHideChanged,
            bool floatingFullscreenHide, Action<bool> floatingFullscreenHideChanged,
            double floatingOpacity, Action<double> floatingOpacityChanged,
            int intervalMs, Action<int> intervalChanged,
            int samplingMask, Action<int, bool> samplingChanged,
            bool mergeSamePath, Action<bool> mergeSamePathChanged,
            int diskDisplayIndex, int pickedDiskIndex, IReadOnlyList<DiskInfo> disks,
            Action<int, int> diskDisplayChanged,
            int gpuDisplayIndex, int pickedGpuIndex, IReadOnlyList<GpuInfo> gpus,
            Action<int, int> gpuDisplayChanged,
            int gpuContentIndex, int pickedGpuTempIndex, int gpuTempUnitIndex,
            Action<int, int, bool> gpuTaskbarContentChanged,
            string netAdapterId, string netAdapterName,
            IReadOnlyList<(string Id, string Label)> adapters,
            Action<string, string> netAdapterChanged,
            bool publicIpLookupOn, Action<bool> publicIpLookupChanged,
            bool clashEnabled, string clashApiAddress, string clashApiSecret,
            Action<bool, string, string> clashApiChanged,
            bool updateCheckOn, Action<bool> updateCheckChanged,
            int updateSourceIndex, Action<int> updateSourceChanged,
            Action<Action<string>> checkUpdateNow,
            Func<SystemSnapshot> snapshotProvider)
        {
            InitializeComponent();
            // 版本水印（「通用」页底部那行淡字）：用运行时版本号，改版本不必动 XAML。
            //
            // 2026-12-09（A 方案配套）：「检查更新」已改为只查本分支（yimeng007/TaskMonitor）。
            // 分三段写，各自说一件事：
            //   第一段  这是什么版本、基于哪个上游（带版本号）
            //   第二段  谁维护、更新只在哪发（不写网址，避免淡字里塞链接）
            //   第三段  想看上游就去「关于」页的最下面，那两个按钮可以跳转
            VersionWatermark.Text =
                "个人修改版 v" + VersionInfo.Current
                + " · 基于上游 linesoft2/TaskMonitor v2026.11.7.1（Apache-2.0）"
                + "\n非官方发布 · 本版由 yimeng007 维护，更新只在此分支发布"
                + "\n想看上游原版与致谢：点左下角「关于」，页底可跳转上游仓库与许可";
            _placementChanged = placementChanged;
            _displaySelectionChanged = displaySelectionChanged;
            _autoStartChanged = autoStartChanged;
            _themeChanged = themeChanged;
            _compactChanged = compactLayoutChanged;
            _showSeparatorsChanged = showSeparatorsChanged;
            _showNetMonthUsageChanged = showNetMonthUsageChanged;
            _showNetTodayUsageChanged = showNetTodayUsageChanged;
            _netUsageFixedGbChanged = netUsageFixedGbChanged;
            _netHistoryKeepChanged = netHistoryKeepChanged;
            _netHistoryShowChanged = netHistoryShowChanged;
            _overlayUsageGraphChanged = overlayUsageGraphChanged;
            _overlayGraphColorChanged = overlayGraphColorChanged;
            _itemOrderChanged = itemOrderChanged;
            _floatingChanged = floatingChanged;
            _floatingTopmostChanged = floatingTopmostChanged;
            _floatingOutOfBoundsChanged = floatingAllowOutOfBoundsChanged;
            _floatingEdgeHideChanged = floatingEdgeHideChanged;
            _floatingFullscreenHideChanged = floatingFullscreenHideChanged;
            _floatingOpacityChanged = floatingOpacityChanged;
            _intervalChanged = intervalChanged;
            _samplingChanged = samplingChanged;
            _mergeSamePathChanged = mergeSamePathChanged;
            _diskDisplayChanged = diskDisplayChanged;
            _gpuDisplayChanged = gpuDisplayChanged;
            _gpuTaskbarContentChanged = gpuTaskbarContentChanged;
            _netAdapterChanged = netAdapterChanged;
            _publicIpLookupChanged = publicIpLookupChanged;
            _clashApiChanged = clashApiChanged;
            _updateCheckChanged = updateCheckChanged;
            _updateSourceChanged = updateSourceChanged;
            _checkUpdateNow = checkUpdateNow;
            _snapshotProvider = snapshotProvider;

            OnLeftSwitch.IsOn = overlayOnLeft;
            _configuredOnLeft = overlayOnLeft;       // 锁定期间界面会被改成「关」，解锁时按它恢复
            AnchorCombo.SelectedIndex = anchorIndex < 0 || anchorIndex > 2 ? 0 : anchorIndex;
            AnchorCombo.IsEnabled = overlayOnLeft;   // the anchor only matters while the switch is on
            RefreshAnchorAvailability();
            // Classical (Win10) taskbar: 靠左 has a single spot (the task-buttons band's
            // 只有靠近开始按钮那一处），所以「任务栏位置」这个子项不存在，展开项会变成一个
            // 点开什么都没有的箭头 —— 此时「任务栏位置开关」改成渲染成普通卡片
            // (OnLeftCard). Its icon and its ToggleSwitch MOVE over, so there is exactly
            // one switch and one piece of state; the expander's two properties are
            // cleared first, or its template would claim the same children the moment it
            // applies.
            _onLeftHost = OnLeftExpander;
            if (!snapToStartSupported)
            {
                var icon = OnLeftExpander.HeaderIcon;
                OnLeftExpander.HeaderIcon = null;
                OnLeftExpander.Content = null;
                OnLeftCard.HeaderIcon = icon;
                OnLeftCard.Content = OnLeftSwitch;
                OnLeftExpander.Visibility = Visibility.Collapsed;
                OnLeftCard.Visibility = Visibility.Visible;
                _onLeftHost = OnLeftCard;
            }
            PopulateDisplayPicker(displays, selectedDisplays);

            // 外观页分组折叠（2026-11-16）：点标题收起/展开整组。默认全部展开。
            WireSection(SecTaskbarToggle, SecTaskbarBody, SecTaskbarChevronRotate, SecTaskbarSlide);
            WireSection(SecDisplayToggle, SecDisplayBody, SecDisplayChevronRotate, SecDisplaySlide);

            AutoStartSwitch.IsOn = autoStartOn;
            RefreshAutoStartRepairButton();

            // 从压缩包临时目录里运行：这种「自启」绑上去就会随临时目录一起消失，
            // 所以显示为关并说明原因 —— 否则用户会看到「我没开过，怎么是开的」（2026-11-16）。
            if (StartupTask.IsRunningFromTransientLocation())
            {
                AutoStartCard.Description = "当前在压缩包临时目录中运行，无法开启；请先把程序解压到文件夹再运行。";
                AutoStartSwitch.IsEnabled = false;
            }
            ThemeCombo.SelectedIndex = themeIndex < 0 || themeIndex > 2 ? 0 : themeIndex;
            CompactSwitch.IsOn = compactLayout;
            ShowSeparatorsSwitch.IsOn = showSeparators;
            ShowMonthUsageSwitch.IsOn = showNetMonthUsage;
            ShowTodayUsageSwitch.IsOn = showNetTodayUsage;
            FixedGbSwitch.IsOn = netUsageFixedGb;
            SelectNetHistoryKeep(netHistoryKeepMonths);
            NetHistoryShowSwitch.IsOn = netHistoryShow;
            OverlayUsageGraphSwitch.IsOn = overlayUsageGraph;
            PopulateGraphSwatches(overlayGraphColor);
            PopulateItemOrder(itemOrder);
            FloatingSwitch.IsOn = floatingMode;
            FloatingTopmostSwitch.IsOn = floatingTopmost;
            // 置顶显示 only means anything in the floating form (the embedded overlay inherits
            // 嵌在任务栏那条带子里），所以它跟着模式开关走 —— 和「任务栏位置」同一个形态。
            FloatingTopmostCard.IsEnabled = floatingMode;
            FloatingOutOfBoundsSwitch.IsOn = floatingAllowOutOfBounds;
            FloatingOutOfBoundsCard.IsEnabled = floatingMode;
            // …and so does 贴边隐藏 (the embedded overlay is anchored to the taskbar; it has
            // no edges to dock to).
            FloatingEdgeHideSwitch.IsOn = floatingEdgeHide;
            FloatingEdgeHideCard.IsEnabled = floatingMode;
            // …and so does 全屏时隐藏 (the embedded overlay sits in the taskbar, which a
            // fullscreen app covers on its own).
            FloatingFullscreenHideSwitch.IsOn = floatingFullscreenHide;
            FloatingFullscreenHideCard.IsEnabled = floatingMode;
            // …and so does 透明度 (the embedded overlay must match the opaque taskbar surface).
            // The slider stores whole percents (snapped); the ctor hands App back a 0.2–1.0
            // double. The readout text is set here because the guarded handler skips it.
            FloatingOpacitySlider.Value = Math.Round(Math.Min(1.0, Math.Max(0.2, floatingOpacity)) * 100);
            FloatingOpacityText.Text = $"{FloatingOpacitySlider.Value:0}%";
            FloatingOpacityCard.IsEnabled = floatingMode;
            // …and the two are mutually exclusive: a floating widget is positioned by dragging,
            // 由悬浮窗自己决定），所以开着的时候「任务栏位置开关 / 任务栏位置」都不起作用。
            _onLeftHost.IsEnabled = !floatingMode;
            DisplayExpander.IsEnabled = !floatingMode;
            IntervalCombo.SelectedIndex = IntervalToIndex(intervalMs);
            CpuSwitch.IsOn = (samplingMask & SystemSampler.MaskCpu) != 0;
            RamSwitch.IsOn = (samplingMask & SystemSampler.MaskRam) != 0;
            DiskSwitch.IsOn = (samplingMask & SystemSampler.MaskDisk) != 0;
            GpuSwitch.IsOn = (samplingMask & SystemSampler.MaskGpu) != 0;
            NetSwitch.IsOn = (samplingMask & SystemSampler.MaskNet) != 0;
            MergeSwitch.IsOn = mergeSamePath;
            DiskDisplayCombo.SelectedIndex = diskDisplayIndex < 0 || diskDisplayIndex > 2 ? 0 : diskDisplayIndex;
            PopulateDiskPicker(disks, pickedDiskIndex);
            DiskPickCombo.IsEnabled = DiskDisplayCombo.SelectedIndex == 2;
            GpuDisplayCombo.SelectedIndex = gpuDisplayIndex < 0 || gpuDisplayIndex > 2 ? 1 : gpuDisplayIndex;
            PopulateGpuPicker(gpus, pickedGpuIndex);
            GpuPickCombo.IsEnabled = GpuDisplayCombo.SelectedIndex == 2;
            // 任务栏显示 + its two temperature sub-cards; the sub-cards are enabled only
            // while a temperature actually shows (the DiskPickCombo pattern).
            GpuContentCombo.SelectedIndex = gpuContentIndex < 0 || gpuContentIndex > 2 ? 0 : gpuContentIndex;
            PopulateGpuTempPicker(gpus, pickedGpuTempIndex);
            GpuTempUnitCombo.SelectedIndex = gpuTempUnitIndex == 1 ? 1 : 0;
            GpuTempPickCombo.IsEnabled = GpuContentCombo.SelectedIndex != 0;
            GpuTempUnitCombo.IsEnabled = GpuContentCombo.SelectedIndex != 0;
            PopulateNetAdapterPicker(adapters, netAdapterId, netAdapterName);
            PublicIpSwitch.IsOn = publicIpLookupOn;
            ClashSwitch.IsOn = clashEnabled;
            ClashAddressBox.Text = clashApiAddress ?? "";
            ClashSecretBox.Text = clashApiSecret ?? "";
            SetClashInputsEnabled(clashEnabled);
            UpdateCheckSwitch.IsOn = updateCheckOn;
            UpdateSourceCombo.SelectedIndex = updateSourceIndex == 1 ? 1 : 0;
            UpdateSourceCombo.IsEnabled = updateCheckOn;   // the source only matters while 检查更新 is on
            VersionText.Text = $"版本 {VersionInfo.Current}";   // AssemblyInformationalVersion — 与发版 tag 一致
            _loaded = true;

            // 主动盯着对齐方式：用户去系统设置改完不一定会点回这个窗口，只靠 Activated 会漏。
            // 1 秒一次，状态没变就立刻返回（见 RefreshAnchorAvailability）。
            RefreshAnchorAvailability();

            // 首帧模板应用会把 ctor 里的 IsOn 赋值留在界面上，这里在 Loaded 优先级再对齐一次。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _alignCache = null;                 // 丢掉可能过期的缓存
                RefreshAnchorAvailability();
                if (_anchorLocked)
                {
                    _suppressToggle = true;
                    OnLeftSwitch.IsOn = false;
                    _suppressToggle = false;
                    AnchorCombo.IsEnabled = false;
                    // 打开设置页时不主动弹提示条（见 EnforceAnchorLock 的说明）
                }
                Logger.Info($"设置页对齐断言：竖直={TaskbarWindow.IsTaskbarVertical()} 居中={TaskbarWindow.IsTaskbarCenterAligned()} "
                    + $"锁定={_anchorLocked} 开关IsOn={OnLeftSwitch.IsOn}");
            }), System.Windows.Threading.DispatcherPriority.Loaded);

            // 「固定按 GB 显示」的初始可用性：两个开关都关着时它该是灰的。
            RefreshNetUsageUnitAvailability();
            _alignWatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _alignWatch.Tick += (s, e) => { if (_loaded) RefreshAnchorAvailability(); };
            _alignWatch.Start();

            Activated += (s, e) => { if (_loaded) RefreshAnchorAvailability(); };
            Closed += (s, e) => { _alignWatch?.Stop(); _alignWatch = null; };
        }

        private void PopulateItemOrder(IReadOnlyList<int> order)
        {
            _itemOrderItems.Clear();
            var cards = new List<object>();
            foreach (int slot in TaskbarWindow.NormalizeItemOrder(order))
            {
                var item = new MetricOrderItem { Slot = slot, Name = ItemOrderName(slot) };
                _itemOrderItems.Add(item);
                var handle = new FontIcon { Icon = FluentSystemIcons.ReOrderDotsVertical_20_Regular, FontSize = 16 };
                TouchDragScrollViewer.SetTouchDragExcluded(handle, true);
                var card = new SettingsCard
                {
                    Header = item.Name,
                    HeaderIcon = handle,
                    DataContext = item,
                    AllowDrop = true,
                    Cursor = Cursors.Hand,
                };
                card.PreviewMouseLeftButtonDown += ItemOrderCard_PreviewMouseLeftButtonDown;
                card.PreviewMouseMove += ItemOrderCard_PreviewMouseMove;
                card.DragEnter += ItemOrderCard_DragEnter;
                card.DragOver += ItemOrderCard_DragOver;
                card.Drop += ItemOrderCard_Drop;
                cards.Add(card);
            }
            // SettingsExpander's ItemsRepeater observes replacement, not mutations of the old list.
            ItemOrderExpander.Items = cards;
        }

        private static string ItemOrderName(int slot)
        {
            switch (slot)
            {
                case 0: return "CPU";
                case 1: return "内存";
                case 2: return "磁盘";
                case 3: return "GPU";
                case 4: return "网络";
                default: return string.Empty;
            }
        }

        private int[] CurrentItemOrder()
        {
            var order = new int[_itemOrderItems.Count];
            for (int i = 0; i < order.Length; i++) order[i] = _itemOrderItems[i].Slot;
            return order;
        }

        private void ReportItemOrder() => _itemOrderChanged?.Invoke(CurrentItemOrder());

        /// <summary>
        /// WiFi 查询日志（2026-11-29）：设置 → 采样项目 → 网络 → 「WiFi 查询日志」右侧按钮。
        ///
        /// <para>把"程序什么时候查过 WiFi"交给用户自己核对：点一下直接打开 logs 目录，
        /// 里面 **net-YYYY-MM-DD.log** 会记 [WiFi] 请求详情 … 命中缓存 / 调用 wlanapi（日志分频道后这些已改写到 net 频道，注释没跟上）。
        /// 目录用 AppPaths.LogsDir 取 —— 与程序写日志的地方同一来源，不会打开一个空文件夹。</para>
        /// </summary>
        private void OpenLogsButton_Click(object sender, RoutedEventArgs e)
        {
            // 不管覆盖层摆在哪儿，这个按钮都必须能打开**本次运行真正在写**的目录。
            // 所以每次点击都重新解析 AppPaths（与 Logger 同源），而不是缓存路径；
            // 目录不存在就建；建不出来再退回 exe 旁的 logs；最后都用资源管理器打开。
            string dir = null;
            try
            {
                dir = AppPaths.LogsDir;
                System.IO.Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                Logger.Warn("日志目录解析/创建失败：" + ex.Message);
            }

            if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir))
            {
                try
                {
                    dir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                    System.IO.Directory.CreateDirectory(dir);
                }
                catch (Exception ex)
                {
                    Logger.Warn("退回 exe 目录建 logs 失败：" + ex.Message);
                    dir = null;
                }
            }

            if (string.IsNullOrEmpty(dir))
            {
                Logger.Warn("打开日志目录失败：两个候选路径都不可用");
                return;
            }

            try
            {
                Logger.Info($"打开日志目录：{dir}");
                var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + dir + "\"")
                {
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                Logger.Warn("打开日志目录失败：" + ex.Message);
            }
        }

        private void ResetItemOrder_Click(object sender, RoutedEventArgs e)
        {
            PopulateItemOrder(null);
            ReportItemOrder();
        }

        private static SettingsCard ItemOrderCardFrom(DependencyObject source)
        {
            while (source != null)
            {
                if (source is SettingsCard card) return card;
                source = VisualTreeHelper.GetParent(source);
            }
            return null;
        }

        private static bool IsItemOrderTouchHandle(DependencyObject source)
        {
            while (source != null && !(source is SettingsCard))
            {
                if (TouchDragScrollViewer.GetTouchDragExcluded(source)) return true;
                source = VisualTreeHelper.GetParent(source);
            }
            return false;
        }

        private void ItemOrderCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var source = e.OriginalSource as DependencyObject;
            _dragItem = e.StylusDevice != null && !IsItemOrderTouchHandle(source)
                ? null
                : ItemOrderCardFrom(source)?.DataContext as MetricOrderItem;
            _dragStart = e.GetPosition(ItemOrderExpander);
        }

        private void ItemOrderCard_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragItem == null) return;
            if (e.LeftButton != MouseButtonState.Pressed) { _dragItem = null; return; }
            Vector delta = e.GetPosition(ItemOrderExpander) - _dragStart;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            var data = new DataObject(typeof(MetricOrderItem), _dragItem);
            try { DragDrop.DoDragDrop(ItemOrderExpander, data, DragDropEffects.Move); }
            finally { _dragItem = null; }
        }

        private void ItemOrderCard_DragEnter(object sender, DragEventArgs e)
            => ItemOrderCard_DragOver(sender, e);

        private void ItemOrderCard_DragOver(object sender, DragEventArgs e)
        {
            bool reorder = e.Data.GetDataPresent(typeof(MetricOrderItem));
            e.Effects = reorder ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        private void ItemOrderCard_Drop(object sender, DragEventArgs e)
        {
            var source = e.Data.GetData(typeof(MetricOrderItem)) as MetricOrderItem;
            var target = ItemOrderCardFrom(e.OriginalSource as DependencyObject)?.DataContext as MetricOrderItem;
            if (source == null || target == null || ReferenceEquals(source, target)) return;
            int oldIndex = _itemOrderItems.IndexOf(source);
            int newIndex = _itemOrderItems.IndexOf(target);
            if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex) return;
            _itemOrderItems.RemoveAt(oldIndex);
            _itemOrderItems.Insert(newIndex, source);
            int[] order = CurrentItemOrder();
            PopulateItemOrder(order);
            _itemOrderChanged?.Invoke(order);
            e.Handled = true;
        }

        /// <summary>分组折叠动画时长：比提示条（150ms）略长一点 —— 收起的是整组卡片，位移更大。</summary>
        private static readonly TimeSpan SectionAnimDuration = TimeSpan.FromMilliseconds(220);

        /// <summary>折叠滑入的距离（DIP）：内容从上方 -10 滑到 0，收起时反向。</summary>
        private const double SectionSlideDip = 10d;

        /// <summary>
        /// 把「分组标题（ToggleButton）」和「组体（StackPanel）」接起来：勾上则展开，取消则收起。
        /// 不用 SettingsExpander 嵌套是因为嵌套会出现双边框 + 圆角错位。
        ///
        /// 高度 + 透明度一起动（和 贴边提示条 同一套写法）：先量出目标高度，把高度压回 0 开始动画，
        /// 结束后交回 Auto —— 否则窗口缩放/换 DPI 时组内卡片高度变了，写死的高度会把它裁掉。
        /// </summary>
        private void WireSection(System.Windows.Controls.Primitives.ToggleButton toggle,
                                 System.Windows.FrameworkElement body,
                                 System.Windows.Media.RotateTransform chevron,
                                 System.Windows.Media.TranslateTransform slide)
        {
            if (toggle == null || body == null) return;

            ApplyChevron(chevron, expanded: toggle.IsChecked == true);

            if (toggle.IsChecked == true)
            {
                body.Visibility = Visibility.Visible;
            }
            else
            {
                body.Height = 0;
                body.Opacity = 0;
                body.Visibility = Visibility.Collapsed;
            }

            toggle.Checked += (s, e) =>
            {
                ApplyChevron(chevron, expanded: true);
                AnimateSection(body, slide, expand: true);
            };
            toggle.Unchecked += (s, e) =>
            {
                ApplyChevron(chevron, expanded: false);
                AnimateSection(body, slide, expand: false);
            };
        }

        /// <summary>
        /// <summary>折叠箭头：用旋转 180° 而不是换图标（换图标是一帧跳变，生硬）。
        /// 0° = 展开（⌃）；180° = 收起（⌄）。图标直接赋值 —— 模板 Trigger 里设
        /// FontIcon.Icon 实测不生效。</summary>
        private static void ApplyChevron(System.Windows.Media.RotateTransform chevron, bool expanded)
        {
            if (chevron == null) return;
            chevron.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(
                    expanded ? 0d : 180d,
                    TimeSpan.FromMilliseconds(160))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase
                    {
                        EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut
                    },
                    FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd
                });
        }

        /// <summary>
        /// 折叠/展开一段。**最终状态由「基线值」决定，不靠动画 Completed** ——
        /// 这是 2026-11-16 那个「折叠后留下一条 40px 空框」的根因：动画被打断
        /// （重排、切页、快速连点）时 Completed 不触发，Height 就冻在中间值，留下半截空壳。
        ///
        /// 现在：展开 → 基线 Height=Auto，动画从 0 涨到目标，FillBehavior=Stop（结束后自动落回基线）；
        ///       收起 → 基线 Height=0，动画从当前降到 0，结束后同样落回基线 0。
        /// 于是无论动画有没有跑完，结果都是对的；Completed 只负责把 Visibility 收掉。
        /// </summary>
        private void AnimateSection(System.Windows.FrameworkElement body,
                                    System.Windows.Media.TranslateTransform slide, bool expand)
        {
            if (body == null) return;

            var ease = new System.Windows.Media.Animation.CubicEase
            {
                // 展开/收起都用 EaseInOut：起手和收尾都放缓，点击时不会「一顿一跳」。
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut
            };

            if (expand)
            {
                body.BeginAnimation(FrameworkElement.HeightProperty, null);
                body.Visibility = Visibility.Visible;
                body.Height = double.NaN;                 // 基线 = Auto
                body.UpdateLayout();
                double target = body.ActualHeight;
                if (target <= 0) { body.Opacity = 1; return; }   // 还没排过版：直接显示

                // 滑入：内容起初上移 10px，与高度一起落位 —— 就是悬浮模式那种「往下推开」的感觉。
                if (slide != null)
                {
                    slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                        new System.Windows.Media.Animation.DoubleAnimation(
                            -SectionSlideDip, 0, SectionAnimDuration)
                        {
                            EasingFunction = ease,
                            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
                        });
                }

                body.BeginAnimation(FrameworkElement.HeightProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(0, target, SectionAnimDuration)
                    {
                        EasingFunction = ease,
                        FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
                    });
                body.BeginAnimation(UIElement.OpacityProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(0, 1, SectionAnimDuration)
                    {
                        FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
                    });
            }
            else
            {
                double current = body.ActualHeight;

                body.BeginAnimation(FrameworkElement.HeightProperty, null);
                body.Height = 0;                          // 基线 = 0：动画没跑完也是收起的
                body.Visibility = Visibility.Visible;     // 先保持可见，让收起动画能被看到

                if (current <= 0)
                {
                    body.Opacity = 1;
                    body.Visibility = Visibility.Collapsed;
                    return;
                }

                var shrink = new System.Windows.Media.Animation.DoubleAnimation(current, 0, SectionAnimDuration)
                {
                    EasingFunction = ease,
                    FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
                };
                shrink.Completed += (s2, e2) =>
                {
                    body.BeginAnimation(UIElement.OpacityProperty, null);
                    body.Opacity = 1;                     // 复位：下次展开从 0 开始淡入
                    body.Visibility = Visibility.Collapsed;
                };
                if (slide != null)
                {
                    // 滑出：内容往上收 10px，配合高度缩小 —— 收得「有方向」，不是原地消失。
                    slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                        new System.Windows.Media.Animation.DoubleAnimation(
                            0, -SectionSlideDip, SectionAnimDuration)
                        {
                            EasingFunction = ease,
                            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
                        });
                }
                body.BeginAnimation(FrameworkElement.HeightProperty, shrink);
                body.BeginAnimation(UIElement.OpacityProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(1, 0, SectionAnimDuration)
                    {
                        FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
                    });
            }
        }

        /// <summary>
        /// 重建显示器选择区：在线的一律列卡片（没任务栏的置灰），保存过但当前离线的多列一张灰卡
        /// —— 拔屏后不丢选择，插回即可用。
        /// </summary>
        private void PopulateDisplayPicker(IReadOnlyList<TaskbarDisplayInfo> displays,
            IReadOnlyList<TaskbarDisplaySelection> selectedDisplays)
        {
            var cards = new List<object>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 保存过的选择先收一遍：既用于判定"是否勾选"，也用于补齐离线卡片。
            var chosen = new List<TaskbarDisplaySelection>();
            foreach (var s in selectedDisplays ?? Array.Empty<TaskbarDisplaySelection>())
                if (s != null && !string.IsNullOrWhiteSpace(s.Id)) chosen.Add(s);
            var selectedIds = new HashSet<string>(chosen.ConvertAll(c => c.Id), StringComparer.OrdinalIgnoreCase);

            // 在线的（首次运行时没存过选择 → 只勾主屏）
            foreach (var display in displays ?? Array.Empty<TaskbarDisplayInfo>())
            {
                if (display == null || string.IsNullOrWhiteSpace(display.Id)) continue;
                bool selected = selectedDisplays == null ? display.IsPrimary : selectedIds.Contains(display.Id);
                AddDisplayCard(cards, display.Id, display.Name, display.DeviceName, display.IsPrimary,
                    display.HasTaskbar, selected, false);
                seen.Add(display.Id);
            }

            // 保存过但这会儿不在的（离线灰卡）
            foreach (var s in chosen)
            {
                if (seen.Contains(s.Id)) continue;
                AddDisplayCard(cards, s.Id, TaskbarDisplayCatalog.ResolveDisplayName(s.Id, s.Name),
                    null, false, false, true, true);
                seen.Add(s.Id);
            }
            DisplayExpander.Items = cards;
            if (CountCheckedDisplays() == 0)
            {
                foreach (var item in DisplayExpander.Items)
                {
                    if (item is SettingsCard card && card.Content is CheckBox check && check.IsEnabled)
                    {
                        check.IsChecked = true;
                        break;
                    }
                }
            }
        }

        internal void RefreshDisplays(IReadOnlyList<TaskbarDisplayInfo> displays,
            IReadOnlyList<TaskbarDisplaySelection> selectedDisplays)
        {
            bool wasLoaded = _loaded;
            _loaded = false;
            PopulateDisplayPicker(displays, selectedDisplays);
            DisplayExpander.UpdateLayout();
            _loaded = wasLoaded;
            Logger.Debug($"设置显示器列表已重建：在线={displays?.Count ?? 0}，保存选择={selectedDisplays?.Count ?? 0}");
        }

        private void AddDisplayCard(List<object> cards, string id, string name, string deviceName, bool primary,
            bool hasTaskbar, bool selected, bool offline)
        {
            var selection = new TaskbarDisplaySelection
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(name) ? "显示器" : name
            };
            var check = new CheckBox
            {
                Content = selection.Name,
                Tag = selection,
                IsChecked = selected,
                IsEnabled = hasTaskbar || selected,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            check.Checked += DisplayCheckChanged;
            check.Unchecked += DisplayCheckChanged;
            string title = selection.Name;
            if (primary) title += "（主显示器）";
            if (offline) title += "（未连接）";
            string description = offline
                ? "保留此选择，重新连接后自动恢复。"
                : hasTaskbar ? deviceName : "当前没有任务栏；请在 Windows 中开启“在所有显示器上显示任务栏”。";
            cards.Add(new SettingsCard
            {
                Header = title,
                Description = description,
                Content = check
            });
        }

        private void DisplayCheckChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded || !(sender is CheckBox changed)) return;
            if (changed.IsChecked != true && CountCheckedDisplays() == 0)
            {
                _loaded = false;
                changed.IsChecked = true;
                _loaded = true;
                return;
            }
            var selected = new List<TaskbarDisplaySelection>();
            foreach (var item in DisplayExpander.Items)
            {
                if (item is SettingsCard card && card.Content is CheckBox check
                    && check.IsChecked == true && check.Tag is TaskbarDisplaySelection display)
                {
                    selected.Add(new TaskbarDisplaySelection { Id = display.Id, Name = display.Name });
                }
            }
            _displaySelectionChanged?.Invoke(selected);
        }

        private int CountCheckedDisplays()
        {
            int count = 0;
            foreach (var item in DisplayExpander.Items)
            {
                if (item is SettingsCard card && card.Content is CheckBox check && check.IsChecked == true) count++;
            }
            return count;
        }

        // The 特定磁盘 picker: one item per present physical disk ("磁盘 0 (C: D:) · model"),
        // Tag = the PhysicalDrive index. A stored pick whose disk is currently absent (or
        // a list that came back empty — disk sampling off) still gets a （未连接） item so
        // the user's choice stays visible instead of silently snapping to another disk.
        private void PopulateDiskPicker(IReadOnlyList<DiskInfo> disks, int selectedIndex)
        {
            int sel = -1;
            if (disks != null)
            {
                foreach (var d in disks)
                {
                    var item = new ComboBoxItem { Content = $"{d.TabTitle} · {d.Name}", Tag = d.Index };
                    DiskPickCombo.Items.Add(item);
                    if (d.Index == selectedIndex) sel = DiskPickCombo.Items.Count - 1;
                }
            }
            if (sel < 0)
            {
                DiskPickCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"硬盘 {selectedIndex}（未连接）",
                    Tag = selectedIndex,
                });
                sel = DiskPickCombo.Items.Count - 1;
            }
            DiskPickCombo.SelectedIndex = sel;
        }

        private int PickedDiskIndex()
            => (DiskPickCombo.SelectedItem as ComboBoxItem)?.Tag is int i ? i : 0;

        // The 特定 GPU picker — same shape as the disk one (a missing stored pick gets a
        // （未连接） placeholder), items are "GPU 0 · NVIDIA …", Tag = the "GPU N" number.
        private void PopulateGpuPicker(IReadOnlyList<GpuInfo> gpus, int selectedIndex)
        {
            int sel = -1;
            if (gpus != null)
            {
                foreach (var g in gpus)
                {
                    var item = new ComboBoxItem { Content = $"{g.TabTitle} · {g.Name}", Tag = g.Index };
                    GpuPickCombo.Items.Add(item);
                    if (g.Index == selectedIndex) sel = GpuPickCombo.Items.Count - 1;
                }
            }
            if (sel < 0)
            {
                GpuPickCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"GPU {selectedIndex}（未连接）",
                    Tag = selectedIndex,
                });
                sel = GpuPickCombo.Items.Count - 1;
            }
            GpuPickCombo.SelectedIndex = sel;
        }

        private int PickedGpuIndex()
            => (GpuPickCombo.SelectedItem as ComboBoxItem)?.Tag is int i ? i : 0;

        // The 温度来源 picker: 最高温度（默认） first (Tag = -1 — the sampler's "hottest
        // adapter" sentinel), then one item per present GPU (Tag = the "GPU N" number) —
        // the same items as the 特定 GPU picker. A stored pick that's currently absent (or
        // GPU sampling off) keeps a （未连接） placeholder, same contract as the other two.
        private void PopulateGpuTempPicker(IReadOnlyList<GpuInfo> gpus, int selectedIndex)
        {
            GpuTempPickCombo.Items.Add(new ComboBoxItem { Content = "最高温度（默认）", Tag = -1 });
            int sel = 0;
            if (gpus != null)
            {
                foreach (var g in gpus)
                {
                    var item = new ComboBoxItem { Content = $"{g.TabTitle} · {g.Name}", Tag = g.Index };
                    GpuTempPickCombo.Items.Add(item);
                    if (g.Index == selectedIndex) sel = GpuTempPickCombo.Items.Count - 1;
                }
            }
            if (sel == 0 && selectedIndex >= 0)
            {
                GpuTempPickCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"GPU {selectedIndex}（未连接）",
                    Tag = selectedIndex,
                });
                sel = GpuTempPickCombo.Items.Count - 1;
            }
            GpuTempPickCombo.SelectedIndex = sel;
        }

        private int PickedGpuTempIndex()
            => (GpuTempPickCombo.SelectedItem as ComboBoxItem)?.Tag is int i ? i : -1;

        // The 网络 适配器 combo: "自动（默认）" first (Tag = ""), then one item per
        // enumerated non-loopback adapter (Tag = its Id). A stored pick whose adapter is
        // absent keeps a （未连接） placeholder — same contract as the disk/GPU pickers.
        private void PopulateNetAdapterPicker(IReadOnlyList<(string Id, string Label)> adapters,
            string selectedId, string selectedName)
        {
            NetAdapterCombo.Items.Add(new ComboBoxItem { Content = "自动（默认）", Tag = "" });
            int sel = 0;
            if (adapters != null)
            {
                foreach (var (id, label) in adapters)
                {
                    NetAdapterCombo.Items.Add(new ComboBoxItem { Content = label, Tag = id });
                    if (!string.IsNullOrEmpty(selectedId) && id == selectedId)
                        sel = NetAdapterCombo.Items.Count - 1;
                }
            }
            if (sel == 0 && !string.IsNullOrEmpty(selectedId))
            {
                NetAdapterCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{(string.IsNullOrEmpty(selectedName) ? "未知适配器" : selectedName)}（未连接）",
                    Tag = selectedId,
                });
                sel = NetAdapterCombo.Items.Count - 1;
            }
            NetAdapterCombo.SelectedIndex = sel;
        }

        private static int IntervalToIndex(int ms) => ms <= 500 ? 0 : ms >= 2000 ? 2 : 1;
        private static int IndexToInterval(int index) => index == 0 ? 500 : index == 2 ? 2000 : 1000;

        /// <summary>App pushes the real task state back after a failed schtasks call,
        /// without re-firing the change callback.</summary>
        public void SyncAutoStart(bool on)
        {
            _loaded = false;
            AutoStartSwitch.IsOn = on;
            _loaded = true;
        }

        /// <summary>悬浮模式 was flipped from the taskbar right-click menu: push the state
        /// back (incl. the sub-card enablement the Toggled handler maintains) without
        /// re-firing the change callback.</summary>
        public void SyncFloatingMode(bool on)
        {
            _loaded = false;
            FloatingSwitch.IsOn = on;
            FloatingTopmostCard.IsEnabled = on;
            FloatingOutOfBoundsCard.IsEnabled = on;
            FloatingEdgeHideCard.IsEnabled = on;
            FloatingFullscreenHideCard.IsEnabled = on;
            FloatingOpacityCard.IsEnabled = on;
            _onLeftHost.IsEnabled = !on;
            DisplayExpander.IsEnabled = !on;
            _loaded = true;
        }

        /// <summary>置顶显示 was flipped from the taskbar right-click menu, without
        /// re-firing the change callback.</summary>
        public void SyncFloatingTopmost(bool on)
        {
            _loaded = false;
            FloatingTopmostSwitch.IsOn = on;
            _loaded = true;
        }

        /// <summary>贴边隐藏 was flipped from the taskbar right-click menu, without
        /// re-firing the change callback.</summary>
        public void SyncFloatingEdgeHide(bool on)
        {
            _loaded = false;
            FloatingEdgeHideSwitch.IsOn = on;
            _loaded = true;
        }

        /// <summary>全屏时隐藏 was flipped from the taskbar right-click menu, without
        /// re-firing the change callback.</summary>
        public void SyncFloatingFullscreenHide(bool on)
        {
            _loaded = false;
            FloatingFullscreenHideSwitch.IsOn = on;
            _loaded = true;
        }

        /// <summary>紧凑模式 was flipped from the taskbar right-click menu, without
        /// re-firing the change callback.</summary>
        public void SyncCompactLayout(bool on)
        {
            _loaded = false;
            CompactSwitch.IsOn = on;
            _loaded = true;
        }

        private void CompactSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _compactChanged?.Invoke(CompactSwitch.IsOn);
        }

        private void ShowSeparatorsSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _showSeparatorsChanged?.Invoke(ShowSeparatorsSwitch.IsOn);
        }

        private void ShowMonthUsageSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _showNetMonthUsageChanged?.Invoke(ShowMonthUsageSwitch.IsOn);
            RefreshNetUsageUnitAvailability();
        }

        private void ShowTodayUsageSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _showNetTodayUsageChanged?.Invoke(ShowTodayUsageSwitch.IsOn);
            RefreshNetUsageUnitAvailability();
        }

        private void FixedGbSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _netUsageFixedGbChanged?.Invoke(FixedGbSwitch.IsOn);
        }

        /// <summary>
        /// 多月历史保留月数（下拉 **3 / 6 / 9 / 12**，上限 12；原注释写 3/6/12/24 与实际不符）。只影响 net_history.json 里留几条，
        /// 与本月/今日的累计无关，所以不跟「网络流量统计」那两个开关一起置灰。
        /// 值取不到（Tag 不是数字）就退回默认 3 个月，绝不传一个 0 进去。
        /// </summary>
        private void NetHistoryShowSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _netHistoryShowChanged?.Invoke(NetHistoryShowSwitch.IsOn);
        }

        private void NetHistoryKeepCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            _netHistoryKeepChanged?.Invoke(SelectedNetHistoryKeep());
        }

        private int SelectedNetHistoryKeep()
        {
            var item = NetHistoryKeepCombo.SelectedItem as ComboBoxItem;
            int v;
            if (item != null && item.Tag != null && int.TryParse(item.Tag.ToString(), out v))
                return NetHistory.NormalizeKeep(v);
            return NetHistory.DefaultKeepMonths;
        }

        private void SelectNetHistoryKeep(int months)
        {
            int want = NetHistory.NormalizeKeep(months);
            foreach (var obj in NetHistoryKeepCombo.Items)
            {
                var item = obj as ComboBoxItem;
                if (item == null || item.Tag == null) continue;
                int v;
                if (int.TryParse(item.Tag.ToString(), out v) && v == want)
                {
                    NetHistoryKeepCombo.SelectedItem = item;
                    return;
                }
            }
            // 配置里是个非预设值（比如手改成 5）：不硬塞选项，退到最接近的 3 个月，
            // 主界面照样按 5 去裁 —— 这里只负责让下拉有个合理显示。
            NetHistoryKeepCombo.SelectedIndex = 0;
        }

        /// <summary>
        /// 「固定按 GB 显示」是「网络流量统计」的子选项：本月、今日两个开关**都关**的时候，
        /// 弹窗里一行累计流量都不显示，单位怎么显示就没意义了 —— 这时把这张卡置灰、不接受点击。
        ///
        /// 必须挂在两个开关的 Toggled 里实时刷新，不能只在打开设置页时算一次：
        /// 用户先开两个、再把两个都关掉，页面不重建，只在初始化时算就永远停在「可用」。
        /// </summary>
        private void RefreshNetUsageUnitAvailability()
        {
            if (FixedGbCard == null) return;
            bool anyRowVisible = ShowMonthUsageSwitch.IsOn || ShowTodayUsageSwitch.IsOn;
            FixedGbCard.IsEnabled = anyRowVisible;
            FixedGbCard.Opacity = anyRowVisible ? 1.0 : 0.45;
        }

        private void OverlayUsageGraphSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _overlayUsageGraphChanged?.Invoke(OverlayUsageGraphSwitch.IsOn);
        }

        // 曲线颜色：6 个预设 + 跟随系统。它们是用精简模板的 Button（见 XAML 里的
        // GraphSwatchButtonStyle），**不是 Border**：Border 不捕获鼠标，外层页面的
        // TouchDragScrollViewer 会截走抬起事件，导致每个色板都点不动
        // （2026-11-09 报的「色板点不到」）。ButtonBase 自己捕获并触发 Click；
        // 模板把 iNKORE 的边框铬去掉，只留选中环。
        private static readonly Brush GraphSwatchRing = new SolidColorBrush(Color.FromRgb(0x7A, 0x7A, 0x7A));

        private void PopulateGraphSwatches(string color)
        {
            _graphSwatches.Clear();
            _graphSwatches.Add(GraphColorSwatchBlue);
            _graphSwatches.Add(GraphColorSwatchTeal);
            _graphSwatches.Add(GraphColorSwatchGreen);
            _graphSwatches.Add(GraphColorSwatchOrange);
            _graphSwatches.Add(GraphColorSwatchPurple);
            _graphSwatches.Add(GraphColorSwatchRed);
            _graphSwatches.Add(GraphColorSwatchFollow);
            SetGraphSwatchSelection(color);
        }

        private void SetGraphSwatchSelection(string color)
        {
            string want = (color ?? string.Empty).Trim().ToUpperInvariant();
            foreach (var swatch in _graphSwatches)
            {
                string tag = (swatch.Tag as string ?? string.Empty).Trim().ToUpperInvariant();
                swatch.BorderBrush = tag == want ? GraphSwatchRing : Brushes.Transparent;
            }
        }

        private void GraphColorSwatch_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            string hex = ((sender as Button)?.Tag as string ?? string.Empty).Trim();
            SetGraphSwatchSelection(hex);
            _overlayGraphColorChanged?.Invoke(string.IsNullOrEmpty(hex) ? null : hex);
        }

        /// <summary>左对齐任务栏下"位置选择"整体失效 → 把开关锁死（自动关闭、点了弹回并提示去改系统设置），
        /// 直到系统改回"居中"。竖排不走这套（CalcPositionVertical 自己避开开始按钮）。
        /// 这里每秒主动查一次对齐方式 —— 只挂 Activated 不够，用户改完系统设置不点回本窗口就永远不会触发。
        /// 状态没变直接返回，避免每秒重设 Description。</summary>
        private void RefreshAnchorAvailability()
        {
            bool vertical = TaskbarWindow.IsTaskbarVertical();
            bool centered = TaskbarWindow.IsTaskbarCenterAligned();
            bool shouldLock = App.DetectThirdPartyTaskbar() != null || (!vertical && !centered);
            if (_alignCache != (vertical, centered) || shouldLock != _anchorLocked)
            {
                _alignCache = (vertical, centered);
                ApplyAnchorAlignmentHint(vertical, centered);
                Logger.Info($"对齐方式变化：竖直={vertical} 居中={centered} → 锁定={_anchorLocked}");
            }

            // 每秒断言一次：即使某条路径把开关/下拉重新打开，也会在 1 秒内被拉回锁定态。
            // （2026-11-21 实测：居中→左对齐切换后，开关仍是「开」、下拉仍可选，说明单靠
            //  Apply 那一次赋值会被后续路径覆盖。）
            EnforceAnchorLock();
        }

        /// <summary>锁定时把开关/下拉拉回正确状态；每秒调用一次即收敛（不弹提示条）。</summary>
        private void EnforceAnchorLock()
        {
            if (!_anchorLocked)
            {
                return;
            }

            if (OnLeftSwitch.IsOn)
            {
                _suppressToggle = true;
                OnLeftSwitch.IsOn = false;
                _suppressToggle = false;
                Logger.Info("锁定断言：开关被强制关闭");
            }

            if (AnchorCombo.IsEnabled)
            {
                AnchorCombo.IsEnabled = false;
                Logger.Info("锁定断言：位置下拉被禁用");
            }

            // 不弹提示条：每秒 Show 会把 8 秒倒计时重置，导致它永不收起。只在点开关时弹。
        }

        private void ApplyAnchorAlignmentHint(bool vertical, bool centered)
        {
            // 第三方任务栏工具下位置与之互抢（覆盖层右移、图标被挤），锁死在「关 = 最左端」。
            string thirdParty = App.DetectThirdPartyTaskbar();
            _anchorLocked = thirdParty != null || (!vertical && !centered);

            const string when = "系统任务栏在底部（默认）或顶部时生效：开启则按下面的「任务栏位置」摆放，"
                                + "关闭则固定在任务栏最左端（任务栏左对齐时例外，会贴到托盘侧，见下方锁定提示）。\n"
                                + "注意：这个开关只决定窗口摆在哪，不控制显示或隐藏（要隐藏请关掉对应采样项，"
                                + "或右键托盘图标退出）。";
            const string verticalTail = "\n切到左侧或右侧时按下方「竖排任务栏」的规则。";
            string lockedTail = thirdParty != null
                ? "\n\n已锁定（检测到 " + thirdParty + "）：它会重写任务栏布局，位置固定在「关」（最左端）。"
                  + "想自定义位置请改用悬浮模式。"
                // 左对齐时 NormalizeAnchorForCurrentTaskbar 会强制 OverlayAnchor = 2，
                // 也就是**一律贴近托盘侧**（左端被开始按钮和任务图标占满，没有空位）。
                // 所以下面这句说「托盘图标左侧」是对的，别改成「最左端」。
                : "\n\n已锁定（任务栏「左对齐」）：这个开关暂不可用，窗口贴在托盘图标左侧（屏幕右边）。";

            string switchDesc, anchorDesc;
            if (vertical)
            {
                switchDesc = when + verticalTail;
                anchorDesc = "仅在上面的开关开启时生效。";
            }
            else if (_anchorLocked)
            {
                switchDesc = when + lockedTail;      // 竖排规则那句只在可用状态下才有意义
                anchorDesc = thirdParty != null
                    ? "已锁定：检测到 " + thirdParty + "，位置固定在最左端。"
                    : "已锁定：左对齐下没有可选的横向位置。";
            }
            else
            {
                switchDesc = when + verticalTail;
                anchorDesc = "仅在上面的开关开启时生效。";
            }

            OnLeftExpander.Description = switchDesc;
            OnLeftCard.Description = switchDesc;
            AnchorCard.Description = anchorDesc;

            // 卸载入口卡：只在检测到第三方任务栏时出现，卸载/未安装时完全隐藏。
            if (ThirdPartyUninstallCard != null)
            {
                if (thirdParty != null)
                {
                    ThirdPartyUninstallCard.Visibility = Visibility.Visible;
                    ThirdPartyUninstallCard.Header = "卸载 " + thirdParty;
                    ThirdPartyUninstallCard.Description =
                        "检测到它在接管任务栏布局。点右侧按钮打开它的卸载程序（不会静默卸载）；"
                        + "卸载并重启资源管理器后，任务栏位置选项会自动恢复。";
                    if (ThirdPartyUninstallButton != null) ThirdPartyUninstallButton.Content = "打开卸载程序";
                }
                else
                {
                    ThirdPartyUninstallCard.Visibility = Visibility.Collapsed;
                }
            }

            // 提示条文案：装/开着 StartAllBack 时说 SAB；否则保持原来的「左对齐」说法。
            // 不在运行（已卸载）时 thirdParty 为 null，自动回到原文案，不会残留 SAB 字样。
            if (AnchorLockedTitle != null && AnchorLockedBody != null)
            {
                if (thirdParty != null)
                {
                    AnchorLockedTitle.Text = "检测到 " + thirdParty + "，任务栏位置已锁定";
                    AnchorLockedBody.Text = "它会接管任务栏的布局（开始按钮与中间图标区），"
                        + "本程序一改位置就会和它抢，实测会出现「图标被挤、窗口一路右移出屏幕」。"
                        + "所以位置固定在最左端，且「贴近系统托盘」不可选。"
                        + "卸载 " + thirdParty + " 并重启资源管理器后，这里会自动恢复全部选项。";
                }
                else
                {
                    AnchorLockedTitle.Text = "当前任务栏是「左对齐」，这个开关暂时锁定了";
                    AnchorLockedBody.Text = "任务栏左端被开始按钮和任务图标占满、没有空位，"
                        + "所以窗口暂时停在托盘图标左侧（屏幕右边）。"
                        + "要恢复选择：设置 → 个性化 → 任务栏 → 任务栏对齐方式，改成「居中」；"
                        + "改完切回这里会自动解锁。";
                }
            }

            if (_anchorLocked)
            {
                // 自动关闭 = 落到托盘左侧（左对齐下唯一可用的位置），并把下拉一起锁上。
                _suppressToggle = true;
                OnLeftSwitch.IsOn = false;
                _suppressToggle = false;
                AnchorCombo.IsEnabled = false;
            }

            // 「贴近系统托盘」在第三方任务栏下会形成正反馈，一律禁用。
            if (thirdParty != null)
            {
                for (int i = 0; i < AnchorCombo.Items.Count; i++)
                {
                    if (AnchorCombo.Items[i] is ComboBoxItem item)
                    {
                        bool isRight = i == 2;          // 0 最左端 / 1 贴近开始按钮 / 2 贴近系统托盘
                        item.IsEnabled = !isRight;
                        item.ToolTip = isRight
                            ? "第三方任务栏（" + thirdParty + "）下不可用：会与它抢布局，请改用悬浮模式"
                            : null;
                    }
                }
                if (AnchorCombo.SelectedIndex == 2)
                {
                    AnchorCombo.SelectedIndex = 0;
                }
            }
            else
            {
                HideAnchorLockedHint();   // 解锁后提示不该再挂着
                // 解锁：界面恢复成用户真正选过的值，并让覆盖层按 anchor 重摆一次。
                // 配置值在锁定期间**没被改过**，所以这里只是把界面和实际行为重新对齐。
                if (OnLeftSwitch.IsOn != _configuredOnLeft)
                {
                    _suppressToggle = true;
                    OnLeftSwitch.IsOn = _configuredOnLeft;
                    _suppressToggle = false;
                    _placementChanged?.Invoke(_configuredOnLeft, Math.Max(0, AnchorCombo.SelectedIndex));
                }
                AnchorCombo.IsEnabled = OnLeftSwitch.IsOn;
            }

            EnforceAnchorLock();
        }

        /// <summary>
        /// 锁死时用户仍然可以点开关 —— 点了立刻弹回并说明原因。真的把 IsEnabled 设成 false
        /// 就点不动了，用户只会觉得「控件坏了」，得不到任何解释。
        /// </summary>
        // 左对齐锁定提示：页内条，8 秒自动收起（可点 × 提前关）。
        // 原来是 System.Windows.MessageBox —— 模态、打断操作、与设置页的 Fluent 风格不搭，2026-11-14 换掉。
        private System.Windows.Threading.DispatcherTimer _anchorHintTimer;

        // 动画时长：150ms —— 观感上「滑出来」而不是「蹦出来」。
        private static readonly TimeSpan HintAnimDuration = TimeSpan.FromMilliseconds(150);

        private void ShowAnchorLockedHint()
        {
            if (AnchorLockedHint == null) return;

            if (AnchorLockedHint.Visibility != Visibility.Visible)
            {
                // 先量出目标高度：可见后按 Auto 排一次版拿 ActualHeight，再把高度压回 0 开始动画。
                AnchorLockedHint.BeginAnimation(FrameworkElement.HeightProperty, null);
                AnchorLockedHint.Visibility = Visibility.Visible;
                AnchorLockedHint.Height = double.NaN;
                AnchorLockedHint.Opacity = 0;
                AnchorLockedHint.UpdateLayout();
                double target = AnchorLockedHint.ActualHeight;
                if (target <= 0) target = 96;          // 兜底：还没排过版时给个可信值

                var ease = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                };
                var grow = new System.Windows.Media.Animation.DoubleAnimation(0, target, HintAnimDuration)
                {
                    EasingFunction = ease
                };
                grow.Completed += (s2, e2) =>
                {
                    // 结束后交回 Auto：文字换行变化时高度仍能自适应
                    AnchorLockedHint.BeginAnimation(FrameworkElement.HeightProperty, null);
                    AnchorLockedHint.Height = double.NaN;
                };
                AnchorLockedHint.BeginAnimation(FrameworkElement.HeightProperty, grow);
                AnchorLockedHint.BeginAnimation(UIElement.OpacityProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(0, 1, HintAnimDuration));
            }

            if (_anchorHintTimer == null)
            {
                _anchorHintTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(8)
                };
                _anchorHintTimer.Tick += (s, e) => { _anchorHintTimer.Stop(); HideAnchorLockedHint(); };
            }
            _anchorHintTimer.Stop();
            _anchorHintTimer.Start();
        }

        private void HideAnchorLockedHint()
        {
            _anchorHintTimer?.Stop();
            if (AnchorLockedHint == null || AnchorLockedHint.Visibility != Visibility.Visible) return;

            double current = AnchorLockedHint.ActualHeight;
            if (current <= 0) { AnchorLockedHint.Visibility = Visibility.Collapsed; return; }

            var ease = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn
            };
            var shrink = new System.Windows.Media.Animation.DoubleAnimation(current, 0, HintAnimDuration)
            {
                EasingFunction = ease
            };
            shrink.Completed += (s2, e2) =>
            {
                AnchorLockedHint.BeginAnimation(FrameworkElement.HeightProperty, null);
                AnchorLockedHint.BeginAnimation(UIElement.OpacityProperty, null);
                AnchorLockedHint.Height = double.NaN;
                AnchorLockedHint.Opacity = 1;
                AnchorLockedHint.Visibility = Visibility.Collapsed;
            };
            AnchorLockedHint.BeginAnimation(FrameworkElement.HeightProperty, shrink);
            AnchorLockedHint.BeginAnimation(UIElement.OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(1, 0, HintAnimDuration));
        }

        /// <summary>
        /// 「打开卸载程序」按钮：确认后交给 App.TryOpenUninstaller 统一处理（与启动提示共用一份实现）。
        /// </summary>
        private void ThirdPartyUninstall_Click(object sender, RoutedEventArgs e)
        {
            string detected = App.DetectThirdPartyTaskbar();
            if (detected == null)
            {
                System.Windows.MessageBox.Show(this, "没有检测到第三方任务栏工具。", "TaskMonitor",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string ask = "将打开 " + detected + " 的卸载程序。" + NL + NL
                + "卸载后任务栏回到系统原始状态，本程序的位置选项（含「贴近系统托盘」）会自动恢复可用。" + NL
                + "卸载动作请在卸载程序里确认 —— 我们只负责把界面拉起来。" + NL + NL
                + "现在打开吗？";
            var r = System.Windows.MessageBox.Show(this, ask, "卸载 " + detected,
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;

            if (!App.TryOpenUninstaller(detected))
            {
                System.Windows.MessageBox.Show(this,
                    "没找到 " + detected + " 的卸载程序。" + NL + "请到 控制面板 → 程序和功能 里卸载。",
                    "TaskMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>换行符常量：避免在插值里被工具链转义吃掉。</summary>
        private const string NL = "\n";

        private void AnchorLockedHintClose_Click(object sender, RoutedEventArgs e) => HideAnchorLockedHint();

        // ---------- 导出诊断包 ----------
        // 打包 logs 全部 + settings.yaml + 系统信息.txt → 桌面\TaskMonitor-诊断-时间.zip。
        // 只读本地文件。注意：日志文件正被本进程的写入器打开，必须用 FileShare.ReadWrite 读，
        // 否则 CreateEntryFromFile 会被"文件被占用"拒掉（2026-12-01 实测：zip 里只剩 2 个文件）。
        private void ExportDiagButton_Click(object sender, RoutedEventArgs e)
        {
            ExportDiagButton.IsEnabled = false;
            ExportResultText.Text = "打包中…";
            try
            {
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string zipPath = System.IO.Path.Combine(desktop, "TaskMonitor-诊断-" + stamp + ".zip");
                string infoPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tm-diag-" + stamp + ".txt");
                WriteSystemInfo(infoPath);

                int added = 0;
                var failed = new System.Collections.Generic.List<string>();

                using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
                {
                    void AddFile(string path, string entryName)
                    {
                        if (!System.IO.File.Exists(path)) { failed.Add(entryName + "（不存在）"); return; }
                        try
                        {
                            using (var src = new System.IO.FileStream(path, System.IO.FileMode.Open,
                                       System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
                            {
                                var entry = zip.CreateEntry(entryName,
                                    System.IO.Compression.CompressionLevel.Optimal);
                                using (var dst = entry.Open()) src.CopyTo(dst);
                            }
                            added++;
                        }
                        catch (Exception ex)
                        {
                            failed.Add(entryName + "（" + ex.GetType().Name + "）");
                        }
                    }

                    string logs = AppPaths.LogsDir;
                    int logCount = 0;
                    if (System.IO.Directory.Exists(logs))
                    {
                        foreach (string f in System.IO.Directory.GetFiles(logs, "*.log"))
                        {
                            AddFile(f, "logs/" + System.IO.Path.GetFileName(f));
                            logCount++;
                        }
                    }
                    else
                    {
                        failed.Add("logs 目录不存在：" + logs);
                    }

                    // 2026-12-03（安全检查）：settings.yaml 里有 clashApiSecret 明文。
                    // 诊断包外发（贴 issue、发邮件）会把这个凭据一起带走 —— 打包前打码。
                    AddRedactedSettings();

                    void AddRedactedSettings()
                    {
                        try
                        {
                            string text = System.IO.File.ReadAllText(AppPaths.SettingsFile,
                                                                      System.Text.Encoding.UTF8);
                            text = System.Text.RegularExpressions.Regex.Replace(
                                text,
                                @"(?im)^(\s*clashApiSecret\s*:\s*).*$",
                                "$1\"***（已脱敏）\"");
                            string tmp = System.IO.Path.Combine(
                                System.IO.Path.GetTempPath(), "tm-settings-" + stamp + ".yaml");
                            System.IO.File.WriteAllText(tmp, text, System.Text.Encoding.UTF8);
                            AddFile(tmp, "settings.yaml");
                            try { System.IO.File.Delete(tmp); } catch { /* 文件可能被占用 */ }
                        }
                        catch (Exception ex)
                        {
                            failed.Add("settings.yaml（" + ex.GetType().Name + "）");
                        }
                    }
                    AddFile(infoPath, "系统信息.txt");

                    if (logCount == 0) failed.Add("logs 里没有 .log 文件：" + logs);
                }
                try { System.IO.File.Delete(infoPath); } catch { /* 文件可能被占用 */ }

                long size = new System.IO.FileInfo(zipPath).Length;
                string sizeText = size < 1024 ? size + " B" : (size / 1024) + " KB";
                ExportResultText.Text = "已导出 " + added + " 个文件 / " + sizeText;
                Logger.Info($"导出诊断包：{zipPath}（{added} 个文件，{size} 字节）"
                            + (failed.Count > 0 ? "；未加入：" + string.Join("、", failed) : ""));

                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                        "/select,\"" + zipPath + "\"") { UseShellExecute = true });
                }
                catch { /* 资源管理器打开失败，文件已经生成好了 */ }
            }
            catch (Exception ex)
            {
                ExportResultText.Text = "导出失败";
                Logger.Warn("导出诊断包失败", ex);
                System.Windows.MessageBox.Show(this, "导出失败：" + ex.Message, "导出诊断包",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
            finally
            {
                ExportDiagButton.IsEnabled = true;
            }
        }

        /// <summary>系统信息.txt：排查时最先看的几项。</summary>
        private static void WriteSystemInfo(string path)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("TaskMonitor 诊断信息");
            sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("版本：" + VersionInfo.Current);
            sb.AppendLine("OS：" + Environment.OSVersion.VersionString + "（64 位进程=" + Environment.Is64BitProcess + "）");
            sb.AppendLine("机器名：" + Environment.MachineName);
            sb.AppendLine("数据目录：" + AppPaths.DataDir + (AppPaths.UsingUserDataDir ? "（LOCALAPPDATA）" : "（exe 旁）"));
            sb.AppendLine("屏幕：" + System.Windows.SystemParameters.PrimaryScreenWidth + "×"
                          + System.Windows.SystemParameters.PrimaryScreenHeight);
            sb.AppendLine("处理器数：" + Environment.ProcessorCount);
            sb.AppendLine("任务栏居中：" + TaskbarWindow.IsTaskbarCenterAligned() + "　竖排：" + TaskbarWindow.IsTaskbarVertical());
            sb.AppendLine("第三方任务栏工具：" + (App.DetectThirdPartyTaskbar() ?? "无"));
            System.IO.File.WriteAllText(path, sb.ToString(), System.Text.Encoding.UTF8);
        }

        // ---------- 打开系统设置（2026-11-30）----------
        // 只开「设置」应用里的具体页面（ms-settings:），不用 control.exe / 传统控制面板。
        // 本程序以管理员权限运行，而「设置」是 UWP —— 提权进程直接 Process.Start("ms-settings:…")
        // 多数系统上毫无反应。转交 explorer.exe 由非提权的资源管理器激活才稳定。
        private void OpenLocationSettings_Click(object sender, RoutedEventArgs e)
            => OpenSystemSettings("ms-settings:privacy-location", "位置服务");

        private void OpenTaskbarSettings_Click(object sender, RoutedEventArgs e)
            => OpenSystemSettings("ms-settings:taskbar", "任务栏");

        private void OpenDisplaySettings_Click(object sender, RoutedEventArgs e)
            => OpenSystemSettings("ms-settings:display", "显示");

        private void OpenSystemSettings(string uri, string label)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe", uri)
                {
                    UseShellExecute = true,
                };
                System.Diagnostics.Process.Start(psi);
                Logger.Info($"打开系统设置：{label}（{uri}）");
            }
            catch (Exception ex)
            {
                Logger.Warn($"打开系统设置失败：{label}（{uri}）", ex);
                System.Windows.MessageBox.Show(this,
                    "没能自动打开。请手动打开：设置 → " + label,
                    "打开系统设置", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            }
        }

        private void OnLeftSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _suppressToggle) return;

            if (_anchorLocked && OnLeftSwitch.IsOn)
            {
                // 拒绝打开：弹回原位 + 说清楚为什么
                _suppressToggle = true;
                OnLeftSwitch.IsOn = false;
                _suppressToggle = false;
                ShowAnchorLockedHint();
                return;
            }

            AnchorCombo.IsEnabled = OnLeftSwitch.IsOn;
            _configuredOnLeft = OnLeftSwitch.IsOn;   // 解锁状态下用户的选择才算「真正的配置」
            _placementChanged?.Invoke(OnLeftSwitch.IsOn, Math.Max(0, AnchorCombo.SelectedIndex));
        }

        private void AnchorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            _placementChanged?.Invoke(OnLeftSwitch.IsOn, Math.Max(0, AnchorCombo.SelectedIndex));
        }

        private void AutoStartSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _autoStartChanged?.Invoke(AutoStartSwitch.IsOn);
            RefreshAutoStartRepairButton();
        }

        /// <summary>
        /// 「修复指向」按钮常显（用户随时可手动重指）。这里只负责在"任务指向已失效"时
        /// 把卡片描述换成一句警告 —— 否则用户不会想到去点那个按钮。
        /// </summary>
        private void RefreshAutoStartRepairButton()
        {
            if (AutoStartCard == null) return;

            if (StartupTask.RegisteredTargetMissing())
            {
                AutoStartCard.Description =
                    "检测到自启指向的程序已不在原位（移动或改名过）—— 点「修复指向」改到当前这份。";
                return;
            }

            // 这里不放"没有管理员权限"之类的提示：程序由计划任务拉起（不弹 UAC），
            // 受管权限（CPU/GPU 计数器、SRUM、计划任务本身）都是齐的。
            AutoStartCard.Description =
                "登录时由计划任务自动启动，不弹 UAC；移动过程序后点「修复指向」重新指向当前程序。";
        }

        private void AutoStartRepair_Click(object sender, RoutedEventArgs e)
        {
            bool wasMissing = StartupTask.RegisteredTargetMissing();
            bool ok = StartupTask.RepairToCurrentExe();
            RefreshAutoStartRepairButton();

            string text = ok
                ? (wasMissing
                    ? "已把开机自启动重新指向当前程序。" + NL + "下次登录将启动这一份。"
                    : "开机自启动已指向当前程序，无需修复。")
                : "修复失败，可能是计划任务被组策略限制。" + NL
                  + "可以先把上面的开关关掉、再打开试一次；仍不行请到「任务计划程序」里删除 TaskMonitor 任务后重开开关。";
            System.Windows.MessageBox.Show(this, text, "TaskMonitor", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }

        private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            _themeChanged?.Invoke(ThemeCombo.SelectedIndex);
        }

        private void FloatingSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            FloatingTopmostCard.IsEnabled = FloatingSwitch.IsOn;
            FloatingOutOfBoundsCard.IsEnabled = FloatingSwitch.IsOn;
            FloatingEdgeHideCard.IsEnabled = FloatingSwitch.IsOn;
            FloatingFullscreenHideCard.IsEnabled = FloatingSwitch.IsOn;
            FloatingOpacityCard.IsEnabled = FloatingSwitch.IsOn;
            _onLeftHost.IsEnabled = !FloatingSwitch.IsOn;   // anchors don't apply to a dragged widget
            DisplayExpander.IsEnabled = !FloatingSwitch.IsOn;
            _floatingChanged?.Invoke(FloatingSwitch.IsOn);
        }

        private void FloatingTopmostSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _floatingTopmostChanged?.Invoke(FloatingTopmostSwitch.IsOn);
        }

        private void FloatingOutOfBoundsSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _floatingOutOfBoundsChanged?.Invoke(FloatingOutOfBoundsSwitch.IsOn);
        }

        private void FloatingEdgeHideSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _floatingEdgeHideChanged?.Invoke(FloatingEdgeHideSwitch.IsOn);
        }

        private void FloatingFullscreenHideSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _floatingFullscreenHideChanged?.Invoke(FloatingFullscreenHideSwitch.IsOn);
        }

        // 悬浮模式 → 透明度 slider: fires per step while dragging, and each step is reported
        // at once — the widget must re-tint live under the thumb, so no debounce here. App
        // applies immediately and defers only the settings.yaml write.
        private void FloatingOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_loaded) return;
            FloatingOpacityText.Text = $"{FloatingOpacitySlider.Value:0}%";
            _floatingOpacityChanged?.Invoke(FloatingOpacitySlider.Value / 100.0);
        }

        private void IntervalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            _intervalChanged?.Invoke(IndexToInterval(IntervalCombo.SelectedIndex));
        }

        // 检查更新 toggle: reports immediately (persisted for the NEXT startup's check)
        // and gates the 更新源 picker (same pattern as the Clash switch).
        private void UpdateCheckSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            UpdateSourceCombo.IsEnabled = UpdateCheckSwitch.IsOn;
            _updateCheckChanged?.Invoke(UpdateCheckSwitch.IsOn);
        }

        // 手动「立即检查」：不看开关；结果写回卡片里的小字，不做弹窗（避免打断）。
        private void CheckNowButton_Click(object sender, RoutedEventArgs e)
        {
            if (_checkUpdateNow == null) return;
            CheckNowButton.IsEnabled = false;
            UpdateCheckResultText.Text = "检查中…";
            _checkUpdateNow(result =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    CheckNowButton.IsEnabled = true;
                    switch (result)
                    {
                        case "latest": UpdateCheckResultText.Text = "已是最新版本"; break;
                        case "new": UpdateCheckResultText.Text = "发现新版本，见弹窗"; break;
                        default: UpdateCheckResultText.Text = result != null && result.StartsWith("error:")
                                    ? result.Substring(6) : "检查失败";
                                 break;
                    }
                }));
            });
        }

        private void UpdateSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            _updateSourceChanged?.Invoke(UpdateSourceCombo.SelectedIndex);
        }

        // One handler for all five 采样 toggles — the switch's Tag carries the overlay
        // hit slot (0=CPU 1=内存 2=磁盘 3=GPU 4=网络). The last enabled metric cannot
        // be turned off; restore it without re-firing this handler.
        private void MetricSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            if (sender is ToggleSwitch sw && int.TryParse(sw.Tag as string, out int slot))
            {
                if (!sw.IsOn && !CpuSwitch.IsOn && !RamSwitch.IsOn && !DiskSwitch.IsOn
                    && !GpuSwitch.IsOn && !NetSwitch.IsOn)
                {
                    _loaded = false;
                    sw.IsOn = true;
                    _loaded = true;
                    return;
                }
                _samplingChanged?.Invoke(slot, sw.IsOn);
            }
        }

        private void MergeSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _mergeSamePathChanged?.Invoke(MergeSwitch.IsOn);
        }

        // 磁盘 → 显示方式 combo: 0=所有磁盘平均 1=最高利用率 2=特定磁盘 (the picker below
        // is enabled only in 特定磁盘 mode — the AnchorCombo pattern).
        private void DiskDisplayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            DiskPickCombo.IsEnabled = DiskDisplayCombo.SelectedIndex == 2;
            _diskDisplayChanged?.Invoke(DiskDisplayCombo.SelectedIndex, PickedDiskIndex());
        }

        private void DiskPickCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            // Re-picking only matters while 特定磁盘 is the active mode.
            if (DiskDisplayCombo.SelectedIndex != 2) return;
            _diskDisplayChanged?.Invoke(2, PickedDiskIndex());
        }

        // GPU → 显示方式 combo: 0=所有 GPU 平均 1=最高利用率 2=特定 GPU (the GPU default is
        // 最高, unlike the disk's 平均; the picker below is enabled only in 特定 GPU mode).
        private void GpuDisplayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            GpuPickCombo.IsEnabled = GpuDisplayCombo.SelectedIndex == 2;
            _gpuDisplayChanged?.Invoke(GpuDisplayCombo.SelectedIndex, PickedGpuIndex());
        }

        private void GpuPickCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            // Re-picking only matters while 特定 GPU is the active mode.
            if (GpuDisplayCombo.SelectedIndex != 2) return;
            _gpuDisplayChanged?.Invoke(2, PickedGpuIndex());
        }

        // GPU → 任务栏显示 combo: 0=使用率（默认） 1=温度 2=使用率 + 温度 — 温度 replaces
        // the utilization row, 两者 packs BOTH rows. The two temperature sub-cards below are
        // enabled only while a temperature shows (index != 0).
        private void GpuContentCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            bool tempShows = GpuContentCombo.SelectedIndex != 0;
            GpuTempPickCombo.IsEnabled = tempShows;
            GpuTempUnitCombo.IsEnabled = tempShows;
            _gpuTaskbarContentChanged?.Invoke(GpuContentCombo.SelectedIndex, PickedGpuTempIndex(),
                GpuTempUnitCombo.SelectedIndex == 1);
        }

        // GPU → 温度来源 combo: the "-1"-tagged first item is 最高温度; every other item's
        // Tag is the "GPU N" number. Re-picking only matters while a temperature shows.
        private void GpuTempPickCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            if (GpuContentCombo.SelectedIndex == 0) return;
            _gpuTaskbarContentChanged?.Invoke(GpuContentCombo.SelectedIndex, PickedGpuTempIndex(),
                GpuTempUnitCombo.SelectedIndex == 1);
        }

        // GPU → 温度单位 combo: 0=摄氏度（默认） 1=华氏度 — applies to the taskbar row AND
        // the detail popup's temperatures. Only matters while a temperature shows.
        private void GpuTempUnitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            if (GpuContentCombo.SelectedIndex == 0) return;
            _gpuTaskbarContentChanged?.Invoke(GpuContentCombo.SelectedIndex, PickedGpuTempIndex(),
                GpuTempUnitCombo.SelectedIndex == 1);
        }

        // 网络 → 适配器 combo: the ""-tagged first item is 自动; every other item's Tag is
        // the adapter's NetworkInterface.Id. The display name rides along so the picker can
        // show a （未连接） placeholder for a missing pick later.
        private void NetAdapterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            var item = NetAdapterCombo.SelectedItem as ComboBoxItem;
            string id = item?.Tag as string ?? "";
            _netAdapterChanged?.Invoke(id, id.Length == 0 ? null : item.Content as string);
        }

        // The 公网 IP switch: a discrete action, so it reports immediately (same as the
        // Clash switch) — NetInfoSampler's poll thread stops BOTH the HTTP lookups and
        // the 公网延迟 ICMP probe, and drops the cached address on off.
        private void PublicIpSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _publicIpLookupChanged?.Invoke(PublicIpSwitch.IsOn);
        }

        // The Clash/Mihomo switch: a discrete action, so it reports immediately (the text
        // boxes debounce instead), and the endpoint inputs follow its state.
        private void ClashSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            SetClashInputsEnabled(ClashSwitch.IsOn);
            _clashApiChanged?.Invoke(ClashSwitch.IsOn, ClashAddressBox.Text.Trim(), ClashSecretBox.Text.Trim());
        }

        private void SetClashInputsEnabled(bool on)
        {
            ClashAddressBox.IsEnabled = on;
            ClashSecretBox.IsEnabled = on;
            ClashTestButton.IsEnabled = on;
            if (!on) ClashTestResult.Text = "";
        }

        // Both Clash/Mihomo boxes funnel here per keystroke; the actual report is
        // debounced 500ms so a yaml write + sampler retarget doesn't fire per character.
        private void ClashApiBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_loaded) return;
            if (_clashDebounce == null)
            {
                _clashDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _clashDebounce.Tick += (s2, e2) =>
                {
                    _clashDebounce.Stop();
                    _clashApiChanged?.Invoke(ClashSwitch.IsOn, ClashAddressBox.Text.Trim(), ClashSecretBox.Text.Trim());
                };
            }
            _clashDebounce.Stop();
            _clashDebounce.Start();
        }

        // 测试连接: probes the CURRENT box contents (empty address = the 127.0.0.1:9090
        // default — the same value the poller would use) via GET /version, off the UI
        // thread. The result line is colored per outcome (iNKORE scheme brushes).
        private async void ClashTestButton_Click(object sender, RoutedEventArgs e)
        {
            string address = ClashAddressBox.Text.Trim();
            string secret = ClashSecretBox.Text.Trim();
            ClashTestButton.IsEnabled = false;
            ClashTestResult.Text = "测试中…";
            ClashTestResult.Foreground = (Brush)FindResource("TextFillColorSecondaryBrush");
            bool ok = false;
            string detail = "测试失败：未知错误";
            try
            {
                string found = null;
                (ok, detail, found) = await Task.Run(() => ClashSampler.TestConnection(address, secret));
                // 地址留空时探测到的端口回填进输入框，用户不用再去客户端里翻（2026-12-01）
                if (ok && !string.IsNullOrEmpty(found))
                {
                    ClashAddressBox.Text = found;
                    detail = detail + "（地址自动填为 " + found + "）";
                }
            }
            catch (Exception ex)
            {
                // 不能让它冒到全局：async void 里逃逸的异常会弹"程序遇到未处理的异常"，
                // 而且按钮会一直停在禁用状态（2026-11-26 静态审查发现）
                detail = "测试失败：" + ex.GetType().Name + " " + ex.Message;
                Logger.Warn("Clash 连通性测试抛异常", ex);
            }
            finally
            {
                // 2026-12-01（实测）：结论一行 + 说明一行；
                // 失败不再用刺眼的红，改成次要文字色，只有成功才上绿色。
                string flat = (detail ?? "").Replace(((char)13).ToString(), "");
                var parts = flat.Split((char)10);
                ClashTestResult.Text = parts[0];
                // 2026-12-01（实测）：图标只保留按钮那一个，正文里不再拼 ⓘ。
                ClashTestResult.Text = parts[0];
                if (_clashTip != null) _clashTip.IsOpen = false;   // 上一轮的提示先收掉
                ClashTestResult.ToolTip = detailsLong(detail);
                ClashTestInfoButton.Visibility = parts.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
                ClashTestInfoButton.ToolTip = detailsLong(detail);
                ClashTestResult.Foreground = (Brush)FindResource(ok
                    ? "SystemFillColorSuccessBrush" : "TextFillColorSecondaryBrush");
                ClashTestButton.IsEnabled = true;
            }
        }

        /// <summary>把「结论 + 说明」的多行文本压成一行，给 ToolTip 用。</summary>
        private static string detailsLong(string detail)
        {
            if (string.IsNullOrEmpty(detail)) return null;
            string one = detail.Replace(((char)13).ToString(), " ").Replace(((char)10).ToString(), " ｜ ");
            return one.Trim();
        }

        // 反复点「测试连接」时复用同一个提示窗口：每次 new 会留下几十条不消失的提示（2026-12-01 实测）
        private ToolTip _clashTip;

        /// <summary>点「ⓘ」展开说明；再点一次收起（鼠标不便悬停时也能看）。</summary>
        private void ClashTestInfoButton_Click(object sender, RoutedEventArgs e)
        {
            string text = ClashTestResult.ToolTip as string;
            if (string.IsNullOrEmpty(text)) return;

            if (_clashTip == null)
                _clashTip = new ToolTip { PlacementTarget = ClashTestInfoButton, StaysOpen = false };
            _clashTip.Content = text;
            _clashTip.IsOpen = !_clashTip.IsOpen;
        }

        private const string GitHubUrl = "https://github.com/yimeng007/TaskMonitor";
        private const string UpstreamUrl = "https://github.com/linesoft2/TaskMonitor";
        private const string AcknowledgementsUrl = "https://github.com/linesoft2/TaskMonitor#参考--致谢--开源许可";

        // The nav pane's 类别 switch. Only ever flips the four pages' Visibility —
        // deliberately without the _loaded guard: it carries no change callback to
        // App, and it must also run for the selection IsSelected="True" establishes
        // in XAML (the pages' XAML defaults already match, so the early fire during
        // InitializeComponent is a no-op there — the null check only covers it firing
        // before the pages themselves are parsed).
        private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (GeneralPage == null) return;
            object item = args.SelectedItem;
            GeneralPage.Visibility = item == NavGeneral ? Visibility.Visible : Visibility.Collapsed;
            AppearancePage.Visibility = item == NavAppearance ? Visibility.Visible : Visibility.Collapsed;
            SamplingPage.Visibility = item == NavSampling ? Visibility.Visible : Visibility.Collapsed;
            AboutPage.Visibility = item == NavAbout ? Visibility.Visible : Visibility.Collapsed;
        }

        // The About page's live CPU waveform. Driven by App's SnapshotChanged pump (the
        // same push model as the detail windows — this window holds no timer): a no-op
        // unless the About page is actually showing, and the whole band collapses while
        // CPU sampling is off (the snapshot's history then stays empty — a flat line at
        // zero would be a lie). Points map oldest→newest left→right, 2px inset so the
        // 100% peak never clips.
        internal void RefreshAbout()
        {
            if (AboutPage.Visibility != Visibility.Visible) return;
            var s = _snapshotProvider?.Invoke();
            var history = s?.CpuHistory;
            double w = LiveWave.ActualWidth, h = LiveWave.ActualHeight;
            if (history == null || history.Length < 2 || w < 10 || h < 10)
            {
                LiveBand.Visibility = Visibility.Collapsed;
                return;
            }
            LiveBand.Visibility = Visibility.Visible;
            LiveCpuText.Text = $"{s.CpuPercent:0}%";

            int n = history.Length;
            var pts = new Point[n];
            double step = w / (n - 1);
            for (int i = 0; i < n; i++)
            {
                double v = history[i];
                if (v < 0) v = 0; else if (v > 100) v = 100;
                pts[i] = new Point(i * step, h - 2 - v / 100.0 * (h - 4));
            }
            LiveLine.Points = new PointCollection(pts);

            // The soft area under the curve (the logo's chart motif) — one StreamGeometry,
            // frozen so the render thread can share it.
            var fill = new StreamGeometry();
            using (var ctx = fill.Open())
            {
                ctx.BeginFigure(new Point(0, h), true, true);
                ctx.PolyLineTo(pts, true, false);
                ctx.LineTo(new Point(w, h), true, false);
            }
            fill.Freeze();
            LiveFill.Data = fill;

            Canvas.SetLeft(LiveDot, pts[n - 1].X - LiveDot.Width / 2);
            Canvas.SetTop(LiveDot, pts[n - 1].Y - LiveDot.Height / 2);
        }

        private void GitHubCard_Click(object sender, RoutedEventArgs e) => OpenUrl(GitHubUrl);

        private void UpstreamCard_Click(object sender, RoutedEventArgs e) => OpenUrl(UpstreamUrl);

        private void AcknowledgementsCard_Click(object sender, RoutedEventArgs e) => OpenUrl(AcknowledgementsUrl);

        private static void OpenUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            try { System.Diagnostics.Process.Start(url); }
            catch { /* no browser handler / malformed url — ignore */ }
        }
    }
}
