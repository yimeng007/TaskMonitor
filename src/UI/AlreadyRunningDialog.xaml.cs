// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System.Windows;

namespace task_monitor
{
    public partial class AlreadyRunningDialog : Window
    {
        public AlreadyRunningDialog(string message)
        {
            InitializeComponent();
            MessageText.Text = message;
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
