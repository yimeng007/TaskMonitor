// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace task_monitor
{
    /// <summary>
    /// 统一提示浮层（2026-11-24）。
    ///
    /// 两种模式（<see cref="Mode"/>）：
    ///   **Fixed**（默认）：钉在元素正下方 —— 与系统 ToolTip 的观感一致，
    ///                      但样式统一、延迟更短、不会被鼠标"拖着跑"。
    ///   **Follow**：贴鼠标右下 14px 跟随 —— 图表气泡用的就是这种，文字行上会晃，已判定不好用。
    ///
    /// 全局关闭：<see cref="Enabled"/> = false → 完全回到系统 ToolTip。
    ///
    /// ⚠ **重新启用前必须先处理这两件事**：
    ///   ① <b>闭包捕获的是 Loaded 当时的提示文字</b>（见底部 Loaded 处理）——
    ///      之后控件 ToolTip 变了，自绘浮层仍显示旧文字；
    ///      NetDetailView 的连接数 / IP / 地区 / 状态都是每秒变动的，会一直显示旧值。
    ///      Loaded 之后才挂上 ToolTip 的元素也接管不到。修法：显示时读最新的 ToolTip。
    ///   ② <b>前景/背景/边框画刷只在第一次创建 Popup 时解析一次</b>——
    ///      切换明暗主题后，已存在的 Popup 会保留旧配色。修法：改用随主题更新的资源引用，
    ///      或在主题变化时重建 Popup。
    ///   把 Enabled 直接改成 true 会同时暴露这两个问题，不要那样做。
    /// </summary>
    internal static class FollowTip
    {
        public enum TipMode { Fixed, Follow }

        // 2026-11-24 判定：自绘浮层在长文案（连接格那种三行解释）上会盖住半屏，
        // 不如系统 ToolTip 会自己避让边缘。默认关闭；想再试把这里改 true 即可。
        public static bool Enabled = false;
        public static TipMode Mode = TipMode.Fixed;

        private const int ShowDelayMs = 180;   // 悬停多久才弹
        private const double FollowOffset = 14;
        private const double FixedGap = 6;      // 钉在元素下方 6px

        private static Popup _popup;
        private static TextBlock _text;
        private static DispatcherTimer _timer;
        private static string _pending;
        private static FrameworkElement _owner;

        public static void Enable(FrameworkElement page)
        {
            if (!Enabled || page == null) return;
            page.Loaded += (_, _) => AttachAll(page);
        }

        private static void AttachAll(DependencyObject root)
        {
            if (root == null) return;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is FrameworkElement fe)
                {
                    string tip = fe.ToolTip as string;
                    if (!string.IsNullOrEmpty(tip) && fe.Tag as string != "__followtip")
                    {
                        fe.Tag = "__followtip";
                        fe.ToolTip = null;                       // 关掉系统提示
                        fe.MouseEnter += (s, e) => Schedule(fe, tip);
                        if (Mode == TipMode.Follow)
                            fe.MouseMove += (s, e) => MoveFollow();
                        fe.MouseLeave += (s, e) => Hide();
                        fe.IsMouseDirectlyOverChanged += (s, e) =>
                        {
                            if (!fe.IsMouseDirectlyOver) Hide();
                        };
                    }
                }
                AttachAll(child);
            }
        }

        private static void Schedule(FrameworkElement owner, string text)
        {
            _pending = text;
            _owner = owner;
            if (_timer == null)
            {
                _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ShowDelayMs) };
                _timer.Tick += (_, _) =>
                {
                    _timer.Stop();
                    if (_pending != null) Show(_pending);
                };
            }
            _timer.Stop();
            _timer.Start();
        }

        private static void Show(string text)
        {
            EnsurePopup();
            _text.Text = text;

            if (Mode == TipMode.Fixed && _owner != null)
            {
                _popup.PlacementTarget = _owner;
                _popup.Placement = PlacementMode.Bottom;
                _popup.HorizontalOffset = 0;
                _popup.VerticalOffset = FixedGap;
            }
            else
            {
                _popup.Placement = PlacementMode.Absolute;
                MoveFollow();
            }
            _popup.IsOpen = true;
        }

        private static void Hide()
        {
            _timer?.Stop();
            _pending = null;
            if (_popup != null) _popup.IsOpen = false;
        }

        private static void MoveFollow()
        {
            if (_popup == null || !_popup.IsOpen || Mode != TipMode.Follow) return;
            var p = Mouse.GetPosition(null);
            _popup.HorizontalOffset = p.X + FollowOffset;
            _popup.VerticalOffset = p.Y + FollowOffset;
        }

        private static void EnsurePopup()
        {
            if (_popup != null) return;
            _text = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 280,
                Margin = new Thickness(8, 4, 8, 4),
                Foreground = (Brush)Application.Current.TryFindResource("TextFillColorPrimaryBrush")
                              ?? Brushes.Black,
            };
            var border = new Border
            {
                Background = (Brush)Application.Current.TryFindResource("SolidBackgroundFillColorTertiaryBrush")
                             ?? new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF3)),
                BorderBrush = (Brush)Application.Current.TryFindResource("ControlStrokeColorDefaultBrush")
                              ?? new SolidColorBrush(Color.FromRgb(0xDD, 0xDD, 0xDD)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Child = _text,
            };
            _popup = new Popup
            {
                AllowsTransparency = true,
                StaysOpen = true,
                IsHitTestVisible = false,
                Child = border,
            };
        }
    }
}
