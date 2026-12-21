// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;

namespace task_monitor
{
    /// <summary>
    /// 设置窗口打开时的状态快照（替代原先 50+ 个构造参数）。
    /// 由 App 从 settings.yaml / 任务计划 / 主题 / 任务栏覆盖层等单一来源生成，
    /// 设置页只按这份快照填初始值，不再自己猜默认值（null = 默认 的口径只在 App 里写一次）。
    /// 新增设置项时：这里加字段 → App.CaptureSettings 填值 → 设置窗口读它。
    /// </summary>
    internal sealed class SettingsSnapshot
    {
        public bool OverlayOnLeft;
        public int AnchorIndex;
        public bool SnapToStartSupported;
        public IReadOnlyList<TaskbarDisplayInfo> Displays;
        public IReadOnlyList<TaskbarDisplaySelection> SelectedDisplays;
        public bool AutoStartOn;
        public int ThemeIndex;
        public bool CompactLayout;
        public bool ShowSeparators;
        public bool ShowNetMonthUsage;
        public bool ShowNetTodayUsage;
        public bool NetUsageFixedGb;
        public int NetHistoryKeepMonths;
        public bool NetHistoryShow;
        public bool OverlayUsageGraph;
        public string OverlayGraphColor;
        public IReadOnlyList<int> ItemOrder;
        // 与任务栏右键菜单共用的 5 个开关（悬浮模式 / 置顶显示 / 贴边隐藏 / 全屏时隐藏 / 紧凑模式）：
        // 这里的值与菜单 Opened 时读的是同一组 App 谓词（FloatingModeOn 等），不会各写一套默认值。
        public bool FloatingMode;
        public bool FloatingTopmost;
        public bool FloatingAllowOutOfBounds;
        public bool FloatingEdgeHide;
        public bool FloatingFullscreenHide;
        public double FloatingOpacity;
        public int IntervalMs;
        public int SamplingMask;
        public bool MergeSamePath;
        public int DiskDisplayIndex;
        public int PickedDiskIndex;
        public IReadOnlyList<DiskInfo> Disks;
        public int GpuDisplayIndex;
        public int PickedGpuIndex;
        public IReadOnlyList<GpuInfo> Gpus;
        public int GpuContentIndex;
        public int PickedGpuTempIndex;
        public int GpuTempUnitIndex;
        public string NetAdapterId;
        public string NetAdapterName;
        public IReadOnlyList<(string Id, string Label)> Adapters;
        public bool PublicIpLookupOn;
        public bool ClashEnabled;
        public string ClashApiAddress;
        public string ClashApiSecret;
        public bool UpdateCheckOn;
        public int UpdateSourceIndex;
    }

    /// <summary>
    /// App 暴露给设置窗口的唯一接线口（以前是 33 个回调委托 + 45 个初始值参数）。
    /// 每个设置项的「打开时取值」在 <see cref="CaptureSettings"/> 返回的快照里，
    /// 改动统一落到这里的 Change* 方法（App 显式实现，转调既有的 On* 处理函数）。
    /// 任务栏右键菜单的 5 个勾选项与设置页走的是 App 里同一组处理函数
    /// （含 _settings?.Sync* 回推），所以两边永远显示同一份状态。
    /// </summary>
    internal interface ISettingsHost
    {
        SettingsSnapshot CaptureSettings();
        void ChangeOverlayPlacement(bool onLeft, int anchor);
        void ChangeTaskbarDisplays(IReadOnlyList<TaskbarDisplaySelection> selection);
        void ChangeAutoStart(bool on);
        void ChangeTheme(int index);
        void ChangeCompactLayout(bool on);
        void ChangeShowSeparators(bool on);
        void ChangeShowNetMonthUsage(bool on);
        void ChangeShowNetTodayUsage(bool on);
        void ChangeNetUsageFixedGb(bool on);
        void ChangeNetHistoryKeepMonths(int months);
        void ChangeShowNetHistory(bool on);
        void ChangeOverlayUsageGraph(bool on);
        void ChangeOverlayGraphColor(string hex);
        void ChangeItemOrder(IReadOnlyList<int> order);
        void ChangeFloatingMode(bool on);
        void ChangeFloatingTopmost(bool on);
        void ChangeFloatingAllowOutOfBounds(bool on);
        void ChangeFloatingEdgeHide(bool on);
        void ChangeFloatingFullscreenHide(bool on);
        void ChangeFloatingOpacity(double opacity);
        void ChangeSampleInterval(int ms);
        void ChangeMetricSampling(int slot, bool enabled);
        void ChangeMergeSamePath(bool on);
        void ChangeDiskDisplay(int modeIndex, int diskIndex);
        void ChangeGpuDisplay(int modeIndex, int gpuIndex);
        void ChangeGpuTaskbarContent(int contentIndex, int tempIndex, bool fahrenheit);
        void ChangeNetAdapter(string id, string name);
        void ChangePublicIpLookup(bool on);
        void ChangeClashApi(bool enabled, string address, string secret);
        void ChangeUpdateCheck(bool on);
        void ChangeUpdateSource(int index);
        void CheckUpdateNow(Action<string> report);
        SystemSnapshot LatestSnapshot();
    }
}
