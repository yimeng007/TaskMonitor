// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace task_monitor
{
    /// <summary>
    /// 主题探测与提示框外观（2026-11-25 整理）：原来五页各写一遍同样的三行，
    /// 统一收到这里，改配色只改一处。
    /// </summary>
    internal static class ThemeProbe
    {
        /// <summary>当前是否深色主题：按主题主前景色亮度判断（亮字＝深色主题）。</summary>
        public static bool IsDark()
        {
            if (Application.Current?.TryFindResource("TextFillColorPrimaryBrush") is SolidColorBrush b)
            {
                var c = b.Color;
                return (c.R + c.G + c.B) / 3.0 > 0x80;
            }
            return false;
        }
    }

    internal static class TipChrome
    {
        private static readonly Color Light = Color.FromRgb(0xF3, 0xF3, 0xF3);
        private static readonly Color Dark = Color.FromRgb(0x20, 0x20, 0x20);

        /// <summary>图表悬停气泡的底色（浅色近白 / 深色近黑）。</summary>
        public static void ApplyBackground(Border border, bool dark)
        {
            if (border == null) return;
            border.Background = new SolidColorBrush(dark ? Dark : Light);
        }
    }
}
