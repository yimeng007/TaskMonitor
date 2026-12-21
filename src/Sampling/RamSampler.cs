// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;

namespace task_monitor
{
    /// <summary>
    /// A RAM-only sample: memory load %, total/used physical bytes (in GiB), and the
    /// recent overall RAM% history (for the detail popup's area chart).
    /// </summary>
    internal struct RamSample
    {
        public double RamPercent;   // 0–100
        public double TotalRamGb;
        public double UsedRamGb;
        public double[] RamHistory; // recent overall RAM% for the graph (oldest→newest)
    }

    /// <summary>
    /// Samples RAM usage from GlobalMemoryStatusEx（Microsoft Learn MEMORYSTATUSEX）：
    ///   · 物理内存总量/可用量 = ullTotalPhys / ullAvailPhys（全 NUMA 节点、跨处理器组；
    ///     ullAvailPhys = standby + free + zero 链表之和，因此「已用 = Total − Available」
    ///     含 modified 页，和内存组成条 ①+② 同口径）；
    ///   · 百分比按「(Total − Available) / Total」精确计算，与详情页「已用/总容量」及组成条
    ///     完全同源（dwMemoryLoad 官方定义为**近似值**，本机实测 47 取整 vs 精确 47.54，
    ///     会与页脚数字差 1 个百分点，故不用它）。
    /// 保留 60 拍滚动历史用于详情页面积图；除历史缓冲外无状态。
    /// </summary>
    internal sealed class RamSampler
    {
        private const double BytesPerGiB = 1024.0 * 1024.0 * 1024.0;
        private const int MaxHistory = 60;

        private readonly Queue<double> _ramHistory = new Queue<double>(MaxHistory);

        public RamSample Sample()
        {
            double totalGb = 0;
            double usedGb = 0;
            double ram = 0;

            if (SystemInfo.TryReadMemoryStatus(out var mem) && mem.ullTotalPhys > 0)
            {
                ulong total = mem.ullTotalPhys;
                ulong avail = mem.ullAvailPhys < total ? mem.ullAvailPhys : total;
                ulong used = total - avail;
                totalGb = total / BytesPerGiB;
                usedGb = used / BytesPerGiB;
                ram = used * 100.0 / total;
                if (ram < 0) ram = 0;
                else if (ram > 100) ram = 100;
            }

            _ramHistory.Enqueue(ram);
            while (_ramHistory.Count > MaxHistory) _ramHistory.Dequeue();

            return new RamSample
            {
                RamPercent = ram,
                TotalRamGb = totalGb,
                UsedRamGb = usedGb,
                RamHistory = _ramHistory.ToArray(),
            };
        }
    }
}
