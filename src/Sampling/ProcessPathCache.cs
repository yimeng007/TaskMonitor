// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;

namespace task_monitor
{
    /// <summary>
    /// PID → 可执行文件完整路径的缓存（取图标用）。
    ///
    /// 原来 ProcessCpu/Gpu/Net 三个采样器各存一份 <c>Dictionary&lt;int,string&gt;</c> 和一份
    /// 一模一样的 ResolveExePath 实现（2026-12-03 整理时合并）。
    ///
    /// PID 会被系统复用，所以命中缓存时要**再用进程名校验一次**：缓存里的路径必须以
    /// 当前进程名结尾，否则视为过期、重新查询 —— 否则会出现"新进程顶着同名图标"。
    /// </summary>
    internal static class ProcessPathCache
    {
        // 加最小上限。原来只增不减，而 PID 会被系统回收复用，
        // 长时间运行后字典会持续增长。这里不清 512 那么小，因为路径字符串比图标位图便宜。
        //
        // 满了以后不再整表清空（整表清空让下一拍全部 cache miss，
        // 在任务栏 STA 线程上约 5ms 可见卡顿）。
        //
        // 第一版是「按 PID 排序删前半段」—— 那是错的，
        // PID 小的一般是长期驻留的系统进程（恰恰最该保留），删了它们每轮都要重查。
        // 现在改为：**只删「本拍进程列表里已经不存在」的条目**（见 MarkAlive / PruneDead）。
        // 调用方每拍都会把当前活跃 PID 传进来，保留的自然都是还在用的。
        private const int MaxEntries = 1024;

        private static readonly Dictionary<int, string> _byPid = new Dictionary<int, string>();

        /// <summary>缓存是否已满（调用方只在满时才需要 MarkAlive，
        /// 避免每一拍都新建一个 HashSet）。</summary>
        public static bool IsFull => _byPid.Count >= MaxEntries;

        /// <summary>本拍活跃的 PID 集合（由 ProcessCpuSampler 每拍刷新一次）。
        /// 只用于「缓存满了时淘汰谁」—— 不参与 Resolve 的命中判断。</summary>
        private static HashSet<int> _alive;

        /// <summary>每拍调一次：记录本拍的活跃 PID 集合。
        /// 传 null 表示「本拍没有进程列表」（例如全部指标关闭），此时不更新、也不淘汰。</summary>
        public static void MarkAlive(ICollection<int> alivePids)
        {
            if (alivePids == null) return;
            try
            {
                if (_alive == null) _alive = new HashSet<int>();
                else _alive.Clear();
                foreach (int p in alivePids) _alive.Add(p);
            }
            catch { _alive = null; }
        }

        public static string Resolve(int pid, string imageFileName)
        {
            if (pid < 0) return null;

            // 满了优先淘汰「已不存在」的进程
            if (_byPid.Count >= MaxEntries) PruneDead();

            if (_byPid.TryGetValue(pid, out string cached) &&
                (cached == null || string.IsNullOrEmpty(imageFileName) ||
                 cached.EndsWith(imageFileName, StringComparison.OrdinalIgnoreCase)))
                return cached;

            string path = SystemInfo.QueryProcessImageFileName(pid);
            _byPid[pid] = path;
            return path;
        }

        /// <summary>淘汰已不存在的进程条目。
        ///
        /// 为什么不用「按 PID 排序删一半」：PID 小的一般是长期驻留的系统进程
        /// （svchost / explorer / dwm…），恰恰是最该保留的；删掉它们每轮都要重查。
        /// 而「已经不在活跃集合里」的 PID 是确定没用的，删掉零代价。
        ///
        /// 如果淘汰完还是满的（说明真有 1024 个活跃进程），再退回「整表清空」保底 ——
        /// 这种情况极罕见（Windows 默认也就 100~300 个进程）。</summary>
        private static void PruneDead()
        {
            try
            {
                if (_alive != null && _alive.Count > 0)
                {
                    var dead = new List<int>();
                    foreach (int p in _byPid.Keys)
                        if (!_alive.Contains(p)) dead.Add(p);
                    for (int i = 0; i < dead.Count; i++) _byPid.Remove(dead[i]);
                    if (dead.Count > 0) return;   // 腾出空间了
                }
                // 没有死条目可删（或本拍没给活跃集）→ 保底清空
                _byPid.Clear();
            }
            catch { _byPid.Clear(); }
        }
    }
}
