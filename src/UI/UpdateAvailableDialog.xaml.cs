// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System.Windows;

namespace task_monitor
{
    /// <summary>The 发现新版本 prompt — see the XAML header. Pure view: the outcome is
    /// read off <see cref="Result"/> by <see cref="UpdateChecker"/>, which owns the
    /// follow-up (open the releases page / persist 不再提醒).</summary>
    public partial class UpdateAvailableDialog : Window
    {
        public enum Choice { Later, Update, Ignore }

        public Choice Result { get; private set; } = Choice.Later;

        public UpdateAvailableDialog(string current, string latestTag)
        {
            InitializeComponent();
            MessageText.Text = $"发现本分支新版 {latestTag}（当前版本 v{current}）。\n"
                + "「立即更新」将打开本分支的 Releases 页面，供你下载安装。";
        }

        private void Update_Click(object sender, RoutedEventArgs e)
        {
            Result = Choice.Update;
            Close();
        }

        private void Ignore_Click(object sender, RoutedEventArgs e)
        {
            Result = Choice.Ignore;
            Close();
        }
    }
}
