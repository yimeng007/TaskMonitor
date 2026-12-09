// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.IO;

namespace task_monitor
{
    /// <summary>
    /// 「用户主动退出」标记。
    ///
    /// 背景：计划任务只有一个动作、参数固定 <c>--watchdog</c>，登录启动与每 10 分钟
    /// 重复启动是同一条命令 —— 用户点「退出」后 10 分钟会被重新拉起。
    ///
    /// 规则：
    ///   · 点「退出」→ 写标记（写入时刻 + **当时的系统启动时刻**）；
    ///   · 看门狗启动读到标记：同一系统会话内 → 不拉起；**重启过** → 标记作废、正常自启；
    ///   · 手动运行 → 清标记。
    ///
    /// 记录系统启动时刻是必需的：只判「文件存在」会让用户退出后关机、
    /// 第二天开机自启读到标记立即退出，**开机自启失效到手动运行前**。
    /// </summary>
    internal static class UserExitMarker
    {
        /// <summary>标记的最长有效时长。
        ///
        /// 问题：WMI 的 LastBootUpTime 在 **Fast Startup（快速启动）** 下不更新 ——
        /// 「关机再开机」走混合关机，内核启动时刻沿用上一次，标记被判成「同一会话」
        /// 而继续压制自启；「重启」才会真正更新，标记正常作废。
        ///
        /// 主要修法（见 <see cref="ClearOnSessionEnding"/>）：**关机/注销时就删掉标记**。
        /// 关掉之后再开机属于新的一次使用，自启理应恢复 —— 这条比任何时间阈值都准。
        ///
        /// 这个时间阈值只是**兜底**（覆盖「程序被强杀 / 崩溃，没走到关机钩子」的情况）：
        /// 取 2 小时 —— 用户点退出后 2 小时内又手动开机，属正常意图（下午退出晚上回来用）；
        /// 超过 2 小时还没回来，说明是「离开」而不是「暂时关掉」，标记该作废。
        /// 原来的 12 小时覆盖不到隔夜 8~11 小时，方向也不对 —— 晚 8 点退出、
        ///   次日上午 9 点开机才作废，把两种意图正好搞反了。</summary>
        private static readonly TimeSpan MaxValidAge = TimeSpan.FromHours(2);

        private static string PathFor()
        {
            try { return Path.Combine(AppPaths.DataDir, "user-exit.marker"); }
            catch { return null; }
        }

        /// <summary>当前这次系统启动的时刻（用于判断「标记是否属于本次会话」）。</summary>
        private static string BootStamp()
        {
            try
            {
                // 用 WMI 取系统启动时刻（精度到秒，足够判断「是否同一次系统会话」）。
                // 不用 Environment.TickCount64：.NET Framework 4.8 没有这个属性；
                // 也不用进程 StartTime 反推：CPU 时间与实际启动时间无关。
                using (var searcher = new System.Management.ManagementObjectSearcher(
                           "SELECT LastBootUpTime FROM Win32_OperatingSystem"))
                using (var results = searcher.Get())
                {
                    foreach (System.Management.ManagementObject mo in results)
                    {
                        string raw = mo["LastBootUpTime"] == null ? null : mo["LastBootUpTime"].ToString();
                        if (string.IsNullOrEmpty(raw)) continue;
                        var boot = System.Management.ManagementDateTimeConverter.ToDateTime(raw);
                        return boot.ToString("yyyy-MM-dd HH:mm:ss");
                    }
                }
            }
            catch { /* WMI 不可用时返回空 */ }
            return "";
        }

        /// <summary>
        /// 标记是否**仍有效**（存在于本次系统会话内）。
        /// 跨了重启就返回 false —— 开机自启照常工作。
        /// </summary>
        public static bool Exists()
        {
            try
            {
                string p = PathFor();
                if (p == null || !File.Exists(p)) return false;

                string[] lines = File.ReadAllLines(p);
                string markedBoot = lines.Length >= 2 ? lines[1].Trim() : "";
                string nowBoot = BootStamp();

                // 时间兜底：Fast Startup 下 LastBootUpTime 不变，
                // 光比 boot 串会把「关机过夜再开机」误判成同一会话。超过 MaxValidAge 一律作废。
                if (DateTime.TryParse(lines.Length >= 1 ? lines[0].Trim() : null, out DateTime markedAt)
                    && DateTime.Now - markedAt > MaxValidAge)
                {
                    try { File.Delete(p); } catch { /* 文件可能被占用 */ }
                    Logger.Info($"用户退出标记已超过 {MaxValidAge.TotalHours:F0} 小时（可能是程序被强杀、"
                              + "没走到关机钩子）——已作废，开机自启照常工作");
                    return false;
                }

                if (string.IsNullOrEmpty(markedBoot) || markedBoot != nowBoot)
                {
                    // 系统已重启（或旧格式无 boot 行）→ 标记作废
                    try { File.Delete(p); } catch { /* 文件可能被占用 */ }
                    Logger.Info("用户退出标记属于上一次系统会话，已作废（开机自启照常工作）");
                    return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>用户主动退出时写下标记。</summary>
        public static void Write()
        {
            try
            {
                string p = PathFor();
                if (p == null) return;
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                // 第 1 行：写入时刻（便于排查）；第 2 行：系统启动时间（用于跨重启失效）
                File.WriteAllLines(p, new[] { DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), BootStamp() });
                Logger.Info("已写下用户主动退出标记 —— 本次会话内看门狗不再拉起（重启或手动运行后恢复）");
            }
            catch (Exception ex)
            {
                Logger.Warn("写用户退出标记失败（不影响退出本身）", ex);
            }
        }

        /// <summary>清除标记。reason 只用于日志（「关机/注销」「手动启动」等）。</summary>
        public static void Clear(string reason)
        {
            try
            {
                string p = PathFor();
                if (p == null || !File.Exists(p)) return;
                File.Delete(p);
                if (!string.IsNullOrEmpty(reason)) Logger.Info($"用户退出标记已清除：{reason}");
            }
            catch { /* 删除标记失败，下次启动再清 */ }
        }
    }
}
