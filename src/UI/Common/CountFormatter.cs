// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;

namespace task_monitor
{
    /// <summary>
    /// 计数字段的统一格式（2026-11-25）：进程 / 线程 / 句柄 / 丢包 / 错误 / 连接数 共用。
    ///
    /// 规则（用户定）：**100 万以内显示完整数字**（带千分位，最多 9 字符，任何一列都放得下）；
    /// 超过就压缩成「万」，再超过 1 亿压缩成「亿」。
    /// 精确值不要丢 —— 调用方把它放进 ToolTip。
    /// </summary>
    internal static class CountFormatter
    {
        public const long FullLimit = 1000000;        // 100 万以内：完整显示
        public const long YiLimit = 100000000;        // 1 亿以上：用「亿」

        public static string Format(long v)
        {
            if (v < 0) return "—";
            if (v < FullLimit) return v.ToString("N0");
            if (v < YiLimit - 500) return (v / 10000.0).ToString("0.#") + " 万";
            return (v / 100000000.0).ToString("0.##") + " 亿";
        }
    }
}
