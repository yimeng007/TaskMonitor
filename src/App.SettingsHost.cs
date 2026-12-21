// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;

namespace task_monitor
{
    // 设置窗口 ↔ App 的接线（ISettingsHost）：
    // 以前 ShowSettings() 里一次传 45 个初始值 + 33 个回调委托，加一个设置项要在
    // 构造签名、参数赋值、XAML 初值、Sync 方法四处各改一遍；现在初始值收进
    // SettingsSnapshot，改动走这组显式实现的 Change*（转调既有 On* 处理函数，行为不变）。
    public partial class App
    {
        // 任务栏右键菜单与设置页共用的 5 个开关的读取口径（只在这里写一次）。
        // 菜单 Opened 刷新、设置页初始快照都用这组谓词，避免两边的 null=默认 语义漂移。
        private static bool FloatingModeOn(AppSettings c) => c.FloatingMode == true;
        private static bool FloatingTopmostOn(AppSettings c) => c.FloatingTopmost != false;
        private static bool FloatingEdgeHideOn(AppSettings c) => c.FloatingEdgeHide == true;
        private static bool FloatingFullscreenHideOn(AppSettings c) => c.FloatingFullscreenHide != false;
        private static bool CompactLayoutOn(AppSettings c) => c.CompactLayout == true;

        /// <summary>
        /// 把任务栏右键菜单 5 个勾选项的状态/可用性从 _config 重新算一遍（菜单唯一的状态刷新点）。
        /// 菜单每次打开都调；任一开关从菜单或设置页改了之后也调一次，两边永远对齐。
        /// </summary>
        private void RefreshTaskbarMenuState()
        {
            if (_taskbarMenu == null) return;
            bool isFloating = FloatingModeOn(_config);
            _menuFloating.IsChecked = isFloating;
            _menuFloatingTopmost.IsChecked = FloatingTopmostOn(_config);
            _menuFloatingTopmost.IsEnabled = isFloating;
            _menuFloatingEdgeHide.IsChecked = FloatingEdgeHideOn(_config);
            _menuFloatingEdgeHide.IsEnabled = isFloating;
            _menuFloatingFullscreenHide.IsChecked = FloatingFullscreenHideOn(_config);
            _menuFloatingFullscreenHide.IsEnabled = isFloating;
            _menuCompact.IsChecked = CompactLayoutOn(_config);
        }

        SettingsSnapshot ISettingsHost.CaptureSettings()
        {
            var displays = TaskbarDisplayCatalog.GetDisplays();
            return new SettingsSnapshot
            {
                OverlayOnLeft = _config.OverlayOnLeft != false,
                AnchorIndex = EffectiveAnchorIndex(),
                SnapToStartSupported = SupportsSnapToStart(displays, _config.TaskbarDisplays),
                Displays = displays,
                SelectedDisplays = _config.TaskbarDisplays,
                AutoStartOn = StartupTask.IsEnabledForCurrentExe(),
                ThemeIndex = ThemeIndexOf(_config.Theme),
                CompactLayout = CompactLayoutOn(_config),
                ShowSeparators = _config.ShowSeparators != false,
                ShowNetMonthUsage = _config.ShowNetMonthUsage == true,
                ShowNetTodayUsage = _config.ShowNetTodayUsage == true,
                NetUsageFixedGb = _config.NetUsageFixedGb == true,
                NetHistoryKeepMonths = _config.NetHistoryKeepMonths ?? NetHistory.DefaultKeepMonths,
                NetHistoryShow = _config.ShowNetHistory == true,
                OverlayUsageGraph = _config.OverlayUsageGraph == true,
                OverlayGraphColor = _config.OverlayGraphColor,
                ItemOrder = _config.ItemOrder,
                FloatingMode = FloatingModeOn(_config),
                FloatingTopmost = FloatingTopmostOn(_config),
                FloatingAllowOutOfBounds = _config.FloatingAllowOutOfBounds == true,
                FloatingEdgeHide = FloatingEdgeHideOn(_config),
                FloatingFullscreenHide = FloatingFullscreenHideOn(_config),
                FloatingOpacity = _config.FloatingOpacity ?? 1.0,
                IntervalMs = _config.SampleIntervalMs ?? 1000,
                SamplingMask = SamplingMaskOf(_config),
                MergeSamePath = _config.MergeSamePathProcesses != false,
                DiskDisplayIndex = DiskDisplayModeIndexOf(_config),
                PickedDiskIndex = _config.DiskDisplayIndex ?? 0,
                Disks = _sampling.LatestSnapshot?.Disks,
                GpuDisplayIndex = GpuDisplayModeIndexOf(_config),
                PickedGpuIndex = _config.GpuDisplayIndex ?? 0,
                Gpus = _sampling.LatestSnapshot?.Gpus,
                GpuContentIndex = GpuTaskbarContentIndexOf(_config),
                PickedGpuTempIndex = _config.GpuTempIndex ?? -1,
                GpuTempUnitIndex = GpuTempUnitIndexOf(_config),
                NetAdapterId = _config.NetAdapterId,
                NetAdapterName = _config.NetAdapterName,
                Adapters = EnumerateNetAdapters(),
                PublicIpLookupOn = _config.PublicIpEnabled != false,
                ClashEnabled = _config.ClashEnabled != false,
                ClashApiAddress = _config.ClashApiAddress,
                ClashApiSecret = _config.ClashApiSecret,
                UpdateCheckOn = _config.UpdateCheckEnabled == true,
                UpdateSourceIndex = UpdateSourceIndexOf(_config),
            };
        }

        void ISettingsHost.ChangeOverlayPlacement(bool onLeft, int anchor) => OnOverlayPlacementChanged(onLeft, anchor);
        void ISettingsHost.ChangeTaskbarDisplays(IReadOnlyList<TaskbarDisplaySelection> selection) => OnTaskbarDisplaysChanged(selection);
        void ISettingsHost.ChangeAutoStart(bool on) => OnAutoStartChanged(on);
        void ISettingsHost.ChangeTheme(int index) => OnThemeChanged(index);
        void ISettingsHost.ChangeCompactLayout(bool on) => OnCompactLayoutChanged(on);
        void ISettingsHost.ChangeShowSeparators(bool on) => OnShowSeparatorsChanged(on);
        void ISettingsHost.ChangeShowNetMonthUsage(bool on) => OnShowNetMonthUsageChanged(on);
        void ISettingsHost.ChangeShowNetTodayUsage(bool on) => OnShowNetTodayUsageChanged(on);
        void ISettingsHost.ChangeNetUsageFixedGb(bool on) => OnNetUsageFixedGbChanged(on);
        void ISettingsHost.ChangeNetHistoryKeepMonths(int months) => OnNetHistoryKeepMonthsChanged(months);
        void ISettingsHost.ChangeShowNetHistory(bool on) => OnShowNetHistoryChanged(on);
        void ISettingsHost.ChangeOverlayUsageGraph(bool on) => OnOverlayUsageGraphChanged(on);
        void ISettingsHost.ChangeOverlayGraphColor(string hex) => OnOverlayGraphColorChanged(hex);
        void ISettingsHost.ChangeItemOrder(IReadOnlyList<int> order) => OnItemOrderChanged(order);
        void ISettingsHost.ChangeFloatingMode(bool on) => OnFloatingModeChanged(on);
        void ISettingsHost.ChangeFloatingTopmost(bool on) => OnFloatingTopmostChanged(on);
        void ISettingsHost.ChangeFloatingAllowOutOfBounds(bool on) => OnFloatingAllowOutOfBoundsChanged(on);
        void ISettingsHost.ChangeFloatingEdgeHide(bool on) => OnFloatingEdgeHideChanged(on);
        void ISettingsHost.ChangeFloatingFullscreenHide(bool on) => OnFloatingFullscreenHideChanged(on);
        void ISettingsHost.ChangeFloatingOpacity(double opacity) => OnFloatingOpacityChanged(opacity);
        void ISettingsHost.ChangeSampleInterval(int ms) => OnSampleIntervalChanged(ms);
        void ISettingsHost.ChangeMetricSampling(int slot, bool enabled) => OnMetricSamplingChanged(slot, enabled);
        void ISettingsHost.ChangeMergeSamePath(bool on) => OnMergeSamePathChanged(on);
        void ISettingsHost.ChangeDiskDisplay(int modeIndex, int diskIndex) => OnDiskDisplayChanged(modeIndex, diskIndex);
        void ISettingsHost.ChangeGpuDisplay(int modeIndex, int gpuIndex) => OnGpuDisplayChanged(modeIndex, gpuIndex);
        void ISettingsHost.ChangeGpuTaskbarContent(int contentIndex, int tempIndex, bool fahrenheit)
            => OnGpuTaskbarContentChanged(contentIndex, tempIndex, fahrenheit);
        void ISettingsHost.ChangeNetAdapter(string id, string name) => OnNetAdapterChanged(id, name);
        void ISettingsHost.ChangePublicIpLookup(bool on) => OnPublicIpLookupChanged(on);
        void ISettingsHost.ChangeClashApi(bool enabled, string address, string secret) => OnClashApiChanged(enabled, address, secret);
        void ISettingsHost.ChangeUpdateCheck(bool on) => OnUpdateCheckChanged(on);
        void ISettingsHost.ChangeUpdateSource(int index) => OnUpdateSourceChanged(index);
        void ISettingsHost.CheckUpdateNow(Action<string> report) => UpdateChecker.CheckNowAsync(_config, TrySaveConfig, report);
        SystemSnapshot ISettingsHost.LatestSnapshot() => _sampling.LatestSnapshot;
    }
}
