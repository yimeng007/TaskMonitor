// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace task_monitor
{
    /// <summary>
    /// Task Manager "memory composition" bar: 使用中 | 已修改 | 备用 | 可用.
    /// <see cref="Values"/>[0..3] carry the four segment sizes in bytes; widths are drawn
    /// proportional to their sum. 备用 (Standby) is a near-blank tint, 可用 (Free) is left as
    /// the bar's empty track (blank). <see cref="HitTest"/> returns the segment index under
    /// the cursor (0=使用中, 1=已修改, 2=备用, 3=可用) for the hover tooltip. Hand-drawn via
    /// DrawingContext — no charting library.
    /// </summary>
    public sealed class MemoryCompositionBar : FrameworkElement
    {
        public static readonly DependencyProperty ValuesProperty =
            DependencyProperty.Register(
                nameof(Values),
                typeof(IReadOnlyList<long>),
                typeof(MemoryCompositionBar),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty InUseColorProperty =
            DependencyProperty.Register(
                nameof(InUseColor),
                typeof(Color),
                typeof(MemoryCompositionBar),
                new FrameworkPropertyMetadata(Color.FromRgb(0x00, 0x78, 0xD4), FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ModifiedColorProperty =
            DependencyProperty.Register(
                nameof(ModifiedColor),
                typeof(Color),
                typeof(MemoryCompositionBar),
                new FrameworkPropertyMetadata(Color.FromRgb(0xF7, 0xB5, 0x00), FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty StandbyColorProperty =
            DependencyProperty.Register(
                nameof(StandbyColor),
                typeof(Color),
                typeof(MemoryCompositionBar),
                new FrameworkPropertyMetadata(Color.FromArgb(0x1A, 0x00, 0x00, 0x00), FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty TrackColorProperty =
            DependencyProperty.Register(
                nameof(TrackColor),
                typeof(Color),
                typeof(MemoryCompositionBar),
                new FrameworkPropertyMetadata(Color.FromArgb(0x09, 0x00, 0x00, 0x00), FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty FrameColorProperty =
            DependencyProperty.Register(
                nameof(FrameColor),
                typeof(Color),
                typeof(MemoryCompositionBar),
                new FrameworkPropertyMetadata(Color.FromArgb(0x33, 0x00, 0x00, 0x00), FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty CornerRadiusProperty =
            DependencyProperty.Register(
                nameof(CornerRadius),
                typeof(double),
                typeof(MemoryCompositionBar),
                new FrameworkPropertyMetadata(3.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public IReadOnlyList<long> Values
        {
            get => (IReadOnlyList<long>)GetValue(ValuesProperty);
            set => SetValue(ValuesProperty, value);
        }

        public Color InUseColor { get => (Color)GetValue(InUseColorProperty); set => SetValue(InUseColorProperty, value); }
        public Color ModifiedColor { get => (Color)GetValue(ModifiedColorProperty); set => SetValue(ModifiedColorProperty, value); }
        public Color StandbyColor { get => (Color)GetValue(StandbyColorProperty); set => SetValue(StandbyColorProperty, value); }
        public Color TrackColor { get => (Color)GetValue(TrackColorProperty); set => SetValue(TrackColorProperty, value); }
        public Color FrameColor { get => (Color)GetValue(FrameColorProperty); set => SetValue(FrameColorProperty, value); }
        public double CornerRadius { get => (double)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }

        /// <summary>Segment index under the point (0..3), or -1 if outside the bar / no data.</summary>
        public int HitTest(Point pt)
        {
            var values = Values;
            if (values == null || values.Count < 4) return -1;

            double w = ActualWidth;
            if (w <= 0 || pt.X < 0 || pt.X > w) return -1;

            double total = values[0] + values[1] + values[2] + values[3];
            if (total <= 0) return -1;

            double x = pt.X;
            double cum = 0;
            for (int i = 0; i < 4; i++)
            {
                cum += values[i] / total * w;
                if (x <= cum) return i;
            }
            return 3; // last segment (rounding)
        }

        // <summary> 横条里的百分比文字（2026-11-24）。放哪儿由填充比例决定，见 OnRender： 已用 < 一半 → 文字在**空白区**，紧贴填充右边缘（"外面"） 已用 ≥ 一半 → 文字在**填充区内**，紧贴填充右边缘（"里面"） 由控件自己画，外部不必再叠 TextBlock，也不依赖宽度估算。 </summary>
        public static readonly DependencyProperty LabelProperty =
            DependencyProperty.Register(nameof(Label), typeof(string), typeof(MemoryCompositionBar),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

        /// <summary>文字压在填充上用的颜色（深色主题恒白）。</summary>
        public Brush LabelOnFillBrush { get; set; } = Brushes.White;

        /// <summary>文字压在空白轨道上用的颜色（跟随主题前景）。</summary>
        public Brush LabelOnTrackBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth;
            double h = ActualHeight;
            if (w <= 0 || h <= 0) return;

            // 主题变了就重上色（2026-11-24）：模板里的控件 Loaded 时机不确定，
            // **只在加载时判一次**会出现"切了主题条还是旧配色" —— 所以这里每次绘制都判。
            // （OnLoadedThemeColors 上方的说明写着「加载时判断一次就够」，
            //  与本处相反；以本处为准 —— 每次绘制判断才是实际生效的做法。）
            bool darkNow2 = ThemeProbe.IsDark();
            if (darkNow2 != _lastDark)
            {
                _lastDark = darkNow2;
                ApplyThemeColors(darkNow2);
                return;      // ApplyThemeColors 里会 InvalidateVisual，下一帧用新配色重画
            }

            double r = Math.Min(CornerRadius, Math.Min(w, h) / 2.0);
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), r, r));

            var values = Values;
            double total = (values != null && values.Count >= 4)
                ? values[0] + values[1] + values[2] + values[3]
                : 0;

            if (total > 0)
            {
                // Track fills the whole bar so the 可用 (blank) portion still reads as part of the bar.
                var trackBrush = Freeze(new SolidColorBrush(TrackColor));
                dc.DrawRectangle(trackBrush, null, new Rect(0, 0, w, h));

                var fills = new[] { InUseColor, ModifiedColor, StandbyColor };
                double x = 0;
                for (int i = 0; i < 3; i++)
                {
                    double segW = values[i] / total * w;
                    if (segW > 0)
                        dc.DrawRectangle(Freeze(new SolidColorBrush(fills[i])), null, new Rect(x, 0, segW, h));
                    x += segW;
                }
            }

            dc.Pop();

            // Crisp rounded frame on top (unclipped).
            var framePen = new Pen(Freeze(new SolidColorBrush(FrameColor)), 1.0);
            if (framePen.CanFreeze) framePen.Freeze();
            double inset = framePen.Thickness / 2.0;
            double rr = Math.Min(CornerRadius, Math.Min(w, h) / 2.0);
            dc.DrawRoundedRectangle(null, framePen,
                new Rect(inset, inset, w - inset * 2, h - inset * 2), rr, rr);

            // 百分比：贴着"填充右边界"放，落在更宽的那一侧（2026-11-24）
            string label = Label;
            if (string.IsNullOrEmpty(label) || total <= 0) return;

            double fillW = values[0] / total * w;
            bool inside = fillW >= w / 2.0;
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            // 固定 10px（2026-11-25 回滚）：自适应那版会把字号一路缩到 7，看着太小。
            // 行高比条高大一点没关系 —— 允许上下溢出 1~2px，视觉上是正常大小。
            var ft = new FormattedText(label, CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10,
                Brushes.Black, dpi);

            bool darkNow = ThemeProbe.IsDark();
            var fill = InUseColor;
            double fillLum = (0.299 * fill.R + 0.587 * fill.G + 0.114 * fill.B) / 255.0;
            Brush labelBrush = inside
                ? (fillLum > 0.55 ? (Brush)new SolidColorBrush(Color.FromRgb(0x06, 0x2B, 0x45)) : Brushes.White)
                : (darkNow ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)));
            if (labelBrush.CanFreeze) labelBrush.Freeze();
            ft.SetForegroundBrush(labelBrush);

            // 条太窄（容器还没布局完 / 窗口极窄）不画字
            if (w < ft.Width + 8) return;

            double tx = inside
                ? Math.Max(3, fillW - ft.Width - 4)
                : Math.Min(w - ft.Width - 3, fillW + 3);
            double ty = (h - ft.Height) / 2.0;   // 可为负：宁可溢出 1px，也不要裁字
            dc.DrawText(ft, new Point(tx, ty));
        }

        private static T Freeze<T>(T brush) where T : Freezable
        {
            if (brush.CanFreeze) brush.Freeze();
            return brush;
        }

        // <summary> 按主题设置配色（2026-11-24）：深色主题下原来的 #08000000 轨道几乎看不见， 这里统一给两套值 —— 浅色用深色半透明，深色用白色半透明。 各详情页在 ApplyTheme 里调用即可。 </summary>
        private bool _themeColorsApplied;
        private bool _lastDark;

        public MemoryCompositionBar()
        {
            Loaded += OnLoadedThemeColors;
        }

        // <summary> 加载时自动按当前主题上色（2026-11-24）。 这三个控件都放在 DataTemplate 里，外面拿不到引用，只能自己判断； 主题切换时详情窗会重建视图，所以只需在 Loaded 时做一次。 </summary>
        private void OnLoadedThemeColors(object sender, RoutedEventArgs e)
        {
            if (_themeColorsApplied) return;
            _themeColorsApplied = true;
            ApplyThemeColors(ThemeProbe.IsDark());
        }


        /// <summary>
        /// 按主题设置组成条配色。**这是颜色的唯一真相源** —— OnRender 在主题变化时会
        /// 调本方法重置，详情页 ApplyCompositionTheme 里设的同名值会被它覆盖，
        /// 两处必须一致（2026-12-09 踩过：只改详情页那处无效）。
        ///
        /// 三段的语义分工（2026-12-09 定）：
        ///   使用中 = 蓝色（活跃内存，主色）
        ///   已修改 = #E8A33D 暖琥珀（待落盘的脏页；原来是 #C77700/#F7B500，太饱和，
        ///            8% 的量就抢过 48% 的主色，换成明度高、饱和度低的琥珀）
        ///   备用   = 中性灰（预读的缓存页，随时可丢弃 —— 不是活跃内存。
        ///            原来用同色系透明蓝，看着像一条蓝的深浅变化，改灰才分得开。
        ///            上游 0x1A 更是几乎不可见，备用 15GB 整段消失，会被误读成「已用 94%」）
        /// </summary>
        public void ApplyThemeColors(bool dark)
        {
            LabelOnFillBrush = Brushes.White;
            LabelOnTrackBrush = dark
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));

            if (dark)
            {
                InUseColor = Color.FromArgb(0xFF, 0x4C, 0xC2, 0xFF);
                ModifiedColor = Color.FromArgb(0xFF, 0xE8, 0xA3, 0x3D);
                StandbyColor = Color.FromArgb(0xFF, 0x5A, 0x5A, 0x5A);
                TrackColor = Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF);
                FrameColor = Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF);
            }
            else
            {
                InUseColor = Color.FromArgb(0xFF, 0x0F, 0x6C, 0xBD);
                ModifiedColor = Color.FromArgb(0xFF, 0xE8, 0xA3, 0x3D);
                StandbyColor = Color.FromArgb(0xFF, 0xD8, 0xD8, 0xD8);
                TrackColor = Color.FromArgb(0x14, 0x00, 0x00, 0x00);
                FrameColor = Color.FromArgb(0x22, 0x00, 0x00, 0x00);
            }
        }
    }
}
