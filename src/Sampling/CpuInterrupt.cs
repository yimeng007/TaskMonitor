// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;

namespace task_monitor
{
    /// <summary>
    /// CPU 中断 / DPC 时间占比（2026-11-24 加）。
    ///
    /// 为什么值得看：驱动出问题、USB/网卡刷中断时，CPU 利用率不一定高，但
    /// 「中断时间」「DPC 时间」会先涨 —— 这是排查"卡但看不出谁在吃 CPU"的关键指标。
    /// 数据源与任务管理器同源（PDH）。
    /// </summary>
    internal static class CpuInterrupt
    {
        private const string InterruptPath = @"\Processor Information(_Total)\% Interrupt Time";
        private const string DpcPath = @"\Processor Information(_Total)\% DPC Time";
        // 老式对象名（部分系统 / 精简镜像没有 Processor Information）
        private const string InterruptPathAlt = @"\Processor(_Total)\% Interrupt Time";
        private const string DpcPathAlt = @"\Processor(_Total)\% DPC Time";

        private static bool _init;
        private static IntPtr _query;
        private static IntPtr _interrupt;
        private static IntPtr _dpc;

        private static void EnsureInit()
        {
            if (_init) return;
            try
            {
                if (SystemInfo.PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _query) != 0)
                {
                    _query = IntPtr.Zero;
                    return;                    // 失败不置 _init —— 下次调用再试一次
                }
                // 计数器路径有两套写法：新版是 Processor Information，老系统/精简系统只认 Processor。
                // 先试前者，失败再退回后者（2026-11-30 实测某台 Win11 只有后者能加）。
                if (SystemInfo.PdhAddEnglishCounterW(_query, InterruptPath, IntPtr.Zero, out _interrupt) != 0)
                    SystemInfo.PdhAddEnglishCounterW(_query, InterruptPathAlt, IntPtr.Zero, out _interrupt);
                if (SystemInfo.PdhAddEnglishCounterW(_query, DpcPath, IntPtr.Zero, out _dpc) != 0)
                    SystemInfo.PdhAddEnglishCounterW(_query, DpcPathAlt, IntPtr.Zero, out _dpc);

                // 两个计数器至少有一个才算可用；都不行就关掉查询、下次重试
                if (_interrupt == IntPtr.Zero && _dpc == IntPtr.Zero)
                {
                    SystemInfo.PdhCloseQuery(_query);
                    _query = IntPtr.Zero;
                    return;
                }
                _init = true;
            }
            catch
            {
                if (_query != IntPtr.Zero) { try { SystemInfo.PdhCloseQuery(_query); } catch { /* 预热失败，首次使用时再加载 */ } }
                _query = IntPtr.Zero;
            }
        }

        /// <summary>释放 PDH 查询（原来只开不关）。</summary>
        public static void Release()
        {
            try
            {
                if (_query != IntPtr.Zero) SystemInfo.PdhCloseQuery(_query);
            }
            catch { /* 退出清理，单步失败无副作用 */ }
            _query = IntPtr.Zero;
            _interrupt = IntPtr.Zero;
            _dpc = IntPtr.Zero;
            _init = false;      // 允许释放后重建
            _failStreak = 0;    // 释放后新实例重新计数，不继承旧失败计数
        }

        /// <summary>读一次中断与 DPC 的百分比；读不到返回 false。</summary>
        private static int _failStreak;
        private static bool _everOk;

        /// <summary>记一次失败；连续 12 次才告警一次（PDH 首拍必然失败，别当故障报）。</summary>
        private static bool CountFailure()
        {
            if (++_failStreak == 12)
                Logger.WarnOnce("cpu-irq-unavailable",
                    "CPU 中断/DPC 计数连续 12 拍读不到（PDH 计数器缺失或被禁用）——CPU 详情页这两项显示为 —");
            return false;
        }

        public static bool TryRead(out double interruptPct, out double dpcPct)
        {
            interruptPct = 0;
            dpcPct = 0;
            EnsureInit();
            if (_query == IntPtr.Zero) return CountFailure();
            if (SystemInfo.PdhCollectQueryData(_query) != 0) return CountFailure();

            bool ok = true;
            interruptPct = Read(_interrupt, ref ok);
            dpcPct = Read(_dpc, ref ok);

            // PDH 速率型计数器**第一拍必然没有值**（要两次采集才算比率）——
            // 所以不能一失败就报警。成功一次就复位；连续 12 拍仍失败才算真不可用。
            if (ok)
            {
                _failStreak = 0;
                if (!_everOk)
                {
                    _everOk = true;
                    Logger.Debug(Logger.LogChannel.Main,
                        $"CPU 中断/DPC 计数已可用（中断 {interruptPct:F2}% / DPC {dpcPct:F2}%）");
                }
            }
            else CountFailure();
            return ok;
        }

        private static double Read(IntPtr counter, ref bool ok)
        {
            if (counter == IntPtr.Zero) { ok = false; return 0; }
            if (SystemInfo.PdhGetFormattedCounterValue(counter, SystemInfo.PDH_FMT_DOUBLE, out _, out var val) != 0)
            {
                ok = false;
                return 0;
            }
            // 官方《Checking Counter Data Status Codes》：VALID_DATA(0) 与 NEW_DATA(1) 均有效。
            if (!SystemInfo.PdhStatusIsValid(val.CStatus)) { ok = false; return 0; }
            double v = val.DoubleValue;
            if (v < 0) { ok = false; return 0; }
            return v;
        }
    }
}
