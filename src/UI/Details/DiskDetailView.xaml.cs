// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System.Linq;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace task_monitor
{
    /// <summary>
    /// Disk detail panel: a header with the live headline utilization (mean / max across
    /// disks or one specific disk's — 设置 → 采样 → 磁盘 → 显示方式), a 60s history area
    /// chart, one tab per physical disk (model name,
    /// SSD/HDD type, utilization, read/write speeds, average response time — Task Manager's
    /// own metrics, see <see cref="DiskSampler"/>), and a per-process list of each process's
    /// real-time I/O read/write rate (not a percentage). Self-contained — owns its chart
    /// theming, the hover tooltip, and the icon cache. Created fresh per popup open;
    /// refreshed on every sampling tick by <see cref="DetailWindow"/>.
    /// </summary>
    public partial class DiskDetailView : UserControl, IDetailView
    {
        // Hover tooltip + the per-exe icon cache — shared implementations, see UI/Common. The
        // tip state lives in the host so the per-second Refresh can update a shown value
        // without waiting for the mouse to move (what re-fires MouseMove).
        private readonly ChartTipHost _tip = new ChartTipHost();
        private readonly ProcessIconCache _icons = ProcessIconCache.Shared;

        // Current sampling cadence (from each snapshot) — the "N 秒前" history tooltip
        // scales its tick offset by it (settings 采样间隔).
        private int _intervalMs = 1000;
        private bool _aggregate = true;   // 汇总开关：true=所有盘合计，false=按选中标签单盘

        // 开关的「运行期记忆」：关掉详情窗再打开 → 保持上次选择；
        // 程序退出/重启 → 静态字段随进程消失，自动回到默认「汇总」。
        // 故意不写进 settings.yaml —— 这里要的语义是「本次运行记得，下次开机重置」，
        // 不是长期偏好。
        private static bool s_aggregateSession = true;
        private bool _aggregateReady;   // 构造完成前忽略 Toggled（否则初始化会把记忆写坏）
        // 选中的盘号：关窗再开要停在刚才那块盘，别自动跳回 C:。
        // 与「汇总」开关同策略 —— 只在本次运行内记住，进程退出即重置（-1 = 用第一块）。
        private static int s_diskIndexSession = -1;
        private SystemSnapshot _lastSnapshot;   // 最近一帧：切标签时立刻重画，不等下一秒
        private bool _hasSnapshot;

        // Header slot the shell parks its pin toggle in (IDetailView).
        public ContentControl PinSlot => PinSlotHost;

        public DiskDetailView(bool dark)
        {
            InitializeComponent();

            // Same pivot-style flaw as the GPU view: the invisible Previous scroll button
            // covers the first tab's left 20px and swallows clicks (see helper).
            PivotNavButtonFix.Apply(DiskTabs);

            // 恢复本次运行里的选择（首次打开 = 默认汇总）。
            // 顺序很关键：先设 _aggregate，再设开关，最后才把 _ready 打开 ——
            // 否则 InitializeComponent / IsOn 的初始赋值会触发 Toggled，把记忆写成 true。
            _aggregate = s_aggregateSession;
            // 只在"和 XAML 初值不同"时才赋值：相同则不触发 Toggled、也不会播 thumb 动画
            //（2026-11-29 实测）
            if (AggregateSwitch.IsOn != _aggregate) AggregateSwitch.IsOn = _aggregate;
            _aggregateReady = true;

            // 首帧防闪：构造里立即落基值（首帧渲染前），Loaded 再补一次防模板重应用。
            SnapAggregateSwitchVisualState();
            AggregateSwitch.Loaded += (s, e) => SnapAggregateSwitchVisualState();

            ApplyTheme(dark);

            _tip.Attach(DiskHistoryChart, DiskHistoryChart.HitTest, HistoryTip, HistoryTipText, i =>
            {
                var values = DiskHistoryChart.Values;
                if (i < 0 || values == null || i >= values.Count) return "";
                var v = values[i];
                return v is null ? "" : $"{HistoryTimeFormatter.Ago(59 - i, _intervalMs)} · {v:F0}%";
            });

            ProcessListTip.Attach(DiskProcessList, ProcessTip, ProcessTipDesc, ProcessTipPath);
            ProcessKillMenu.Attach(DiskProcessList);

            // 标签左右箭头原来一次只挪一小段（ScrollViewer 默认 SmallChange），
            // 盘多时要点很多下 —— 放大到「约两个标签宽」，一次挪一截（2026-11-24）
            Loaded += (s2, e2) =>
            {
                var bar = FindHeaderScrollBar(DiskTabs);
                if (bar != null) { bar.SmallChange = 96; bar.LargeChange = 96; }
            };

            // 切标签立即重画（2026-11-23）：原来只有每秒的 Refresh 会更新曲线，
            // 点 C:/D:/E: 之后要等下一拍才变 —— 单盘模式下会「慢一步」。
            DiskTabs.SelectionChanged += (s2, e) =>
            {
                if (DiskTabs.SelectedItem is DiskInfo picked) s_diskIndexSession = picked.Index;   // 记住这块盘
                if (!_aggregate && _hasSnapshot) ApplyHistory(_lastSnapshot);
            };
        
            // 全局跟随提示：把本页所有 ToolTip 换成贴鼠标的浮层（当前 Enabled=false，见 FollowTip）
            FollowTip.Enable(this);
        }

        void IDetailView.Refresh(SystemSnapshot s)
        {
            _intervalMs = s.SampleIntervalMs;
            ChartPercentText.Text = $"{s.DiskPercent:F0}%";   // 图表内百分比（2026-11-24）

            // 外接设备提示行已整体删除 ——
            // 「隐藏外接盘」的做法 2026-11-24 就回滚了（外接盘照旧显示在「外部存储」块里），
            // 这一行本来就该永远不出现。核验确认 _tip 挂在 DiskHistoryChart 上、与它无关，
            // 所以 XAML 里的 TextBlock 与这行赋值一起删干净。
            _lastSnapshot = s;
            _hasSnapshot = true;
            ApplyHistory(s);

            // Keep the open tooltip in lockstep with this per-second refresh.
            _tip.Refresh();

            // Per-disk tabs: the DiskInfo objects are long-lived and update themselves via INotifyPropertyChanged, so ItemsSource is only (re)set when the disk SET changes — the selected tab and its content survive every per-second tick. 2026-11-24：内置盘进标签、外接设备进下面的「外部存储」块
            var internalDisks = s.Disks.Where(d => !d.IsExternal).ToList();
            var externalDisks = s.Disks.Where(d => d.IsExternal).ToList();
            ExternalSection.Visibility = externalDisks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (externalDisks.Count > 0)
                ExternalList.ItemsSource = externalDisks;

            if (TabsNeedRebind(internalDisks))
            {
                DiskTabs.ItemsSource = internalDisks;

                // 优先回到「记住的那块盘」（按盘号找，热插拔后下标会变）；
                // 找不到（盘拔走了）就退回第一块。
                int target = -1;
                for (int i = 0; i < internalDisks.Count; i++)
                    if (internalDisks[i].Index == s_diskIndexSession) { target = i; break; }
                if (target < 0) target = 0;
                DiskTabs.SelectedIndex = target;
            }

            // Per-process list: resolve each row's icon (cache-backed) and bind.
            if (s.TopDiskProcesses != null)
            {
                foreach (var p in s.TopDiskProcesses)
                    p.Icon = _icons.Resolve(p.ExePath);
                DiskProcessList.ItemsSource = s.TopDiskProcesses;
            }
        }

        // True when the published disk list no longer matches what the tabs show (first
        // bind, or a disk added/removed). Item identity comparison: same objects = same set.
        private bool TabsNeedRebind(List<DiskInfo> disks)
        {
            if (disks == null) return false;
            if (DiskTabs.ItemsSource is not List<DiskInfo> cur || cur.Count != disks.Count) return true;
            for (int i = 0; i < cur.Count; i++)
                if (!ReferenceEquals(cur[i], disks[i])) return true;
            return false;
        }

        // ---------- Theming: tooltip surfaces + paint the chart with the iNKORE accent ----------
        public void ApplyTheme(bool dark)
        {
            TipChrome.ApplyBackground(HistoryTipBorder, dark);

            ApplyChartTheme();
        }

        private void ApplyChartTheme()
        {
            DiskHistoryChart.AccentColor = ChartPalette.Accent;
            DiskHistoryChart.GridColor = ChartPalette.Grid;
            // Theme-adaptive outer frame (see CpuDetailView): the DP default is a fixed
            // 40%-black, which reads as a dark hairline on the dark acrylic card.
            DiskHistoryChart.FrameColor = ChartPalette.FaintBase(0x66);
            DiskHistoryChart.FillOpacity = 48.0 / 255.0;

            // A theme switch re-instantiates the TabControl's template, which drops the
            // pivot hit-test fix (see PivotNavButtonFix).
            PivotNavButtonFix.Reapply(DiskTabs);
        }

        /// <summary>当前该画哪条曲线：汇总 → 合计历史；单盘 → 选中标签那块盘的历史。</summary>
        private double[] PickSeries(SystemSnapshot s)
        {
            if (_aggregate) return s.DiskHistory;

            if (DiskTabs.SelectedItem is DiskInfo info
                && s.DiskHistoryIndices != null && s.DiskHistories != null)
            {
                for (int i = 0; i < s.DiskHistoryIndices.Length && i < s.DiskHistories.Length; i++)
                {
                    if (s.DiskHistoryIndices[i] != info.Index) continue;
                    var h = s.DiskHistories[i];
                    if (h != null && h.Length > 0) return h;
                    break;
                }
            }
            return s.DiskHistory;   // 单盘历史还没攒够 → 先显示合计，别空着
        }

        private void AggregateSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_aggregateReady) return;      // 初始化阶段的赋值不算用户操作
            _aggregate = AggregateSwitch.IsOn;
            s_aggregateSession = _aggregate;   // 记住，直到进程退出
            // 防闪 snap 写的是本地值（优先级高于模板基值、低于动画），必须随每次切换同步到
            // 目标态的终值；否则 On→Off 时旧本地值（On 旋钮/蓝色底）会盖住 Off 基线视觉。
            // 文字内容由 Template 的 ContentStates（Duration=0 动画）自己管，不在这里设本地值
            // —— 本地值会让 On/Off 两个 ContentPresenter 同时可见（文字重叠，2026-12-15 修）。
            SnapAggregateSwitchVisualState();

            // 立刻重画（2026-11-24）：原来只改标志位，曲线要等下一秒的 Refresh 才换 ——
            // 观感是"开关慢半拍"。跟切标签一样，用最近一帧快照直接重画。
            if (_hasSnapshot) ApplyHistory(_lastSnapshot);
        }

        // 首帧防闪（精修，2026-12-15 修文字重叠）：
        // iNKORE ToggleSwitch 的 On/Off 态里旋钮/底色的 Opacity 用 DiscreteDoubleKeyFrame 延时
        // ControlFasterAnimationDuration 才跳变，首帧保持模板默认 Off 视觉 → 闪"关"。
        // 这里强制 ApplyTemplate 后清除这些属性的动画时钟、把基值直接设为当前态终值，首帧即正确；
        // 每次用户切换时（Toggled）再次调用，把本地值同步到新状态终值（否则旧本地值会残留）。
        // ⚠ OnContentPresenter / OffContentPresenter 不能设本地 Opacity：
        //   模板 ContentStates 只把当前态 presenter 动画到 1、另一态靠离开旧状态时回落到模板基值 0；
        //   一旦给它们写本地 1，切到另一态时两个 presenter 同时为 1，两段文字（汇总/单盘）重叠。
        private void SnapAggregateSwitchVisualState()
        {
            var sw = AggregateSwitch;
            sw.ApplyTemplate();
            if (sw.Template == null) return;
            bool on = sw.IsOn;
            SnapPartOpacity(sw, "SwitchKnobBounds", on ? 1 : 0);
            SnapPartOpacity(sw, "OuterBorder", on ? 0 : 1);
            SnapPartOpacity(sw, "SwitchKnobOn", on ? 1 : 0);
            SnapPartOpacity(sw, "SwitchKnobOff", on ? 0 : 1);
            if (sw.Template.FindName("KnobTranslateTransform", sw) is TranslateTransform tt)
            {
                tt.BeginAnimation(TranslateTransform.XProperty, null);
                tt.X = on ? 20 : 0;
            }
        }

        private static void SnapPartOpacity(Control sw, string part, double value)
        {
            if (sw.Template.FindName(part, sw) is UIElement e)
            {
                e.BeginAnimation(UIElement.OpacityProperty, null);
                e.Opacity = value;
            }
        }

        /// <summary>按当前「汇总/单盘」与选中标签，重画右上数字与曲线（切标签时立即调用）。</summary>
        private void ApplyHistory(SystemSnapshot s)
        {
            // 关掉「汇总」时，右上数字也换成选中那块盘的，和曲线保持一致
            double pct = s.DiskPercent;
            if (!_aggregate && DiskTabs.SelectedItem is DiskInfo selectedDisk) pct = selectedDisk.UtilPercent;
            DiskHeaderPercentText.Text = $"{pct:F0}%";

            // 60-tick history, null-padded during warm-up (same shape as CPU/RAM history).
            const int HistoryCapacity = 60;
            double[] series = PickSeries(s);
            int histCount = series?.Length ?? 0;
            var historyValues = new double?[HistoryCapacity];
            for (int i = 0; i < HistoryCapacity; i++)
                historyValues[i] = i < HistoryCapacity - histCount
                    ? (double?)null
                    : series[i - (HistoryCapacity - histCount)];
            DiskHistoryChart.Values = historyValues;
        }

        // <summary> 在 TabControl（Pivot 样式）模板里找到横向 ScrollBar —— 左右箭头的步长由它的 SmallChange 决定，默认值很小，盘多时要点很多下（2026-11-24 放大）。 </summary>
        private static System.Windows.Controls.Primitives.ScrollBar FindHeaderScrollBar(DependencyObject root)
        {
            if (root == null) return null;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is System.Windows.Controls.Primitives.ScrollBar bar
                    && bar.Orientation == Orientation.Horizontal)
                    return bar;
                var found = FindHeaderScrollBar(child);
                if (found != null) return found;
            }
            return null;
        }
    }
}