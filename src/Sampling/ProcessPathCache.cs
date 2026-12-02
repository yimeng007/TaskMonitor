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
        private static readonly Dictionary<int, string> _byPid = new Dictionary<int, string>();

        public static string Resolve(int pid, string imageFileName)
        {
            if (pid < 0) return null;

            if (_byPid.TryGetValue(pid, out string cached) &&
                (cached == null || string.IsNullOrEmpty(imageFileName) ||
                 cached.EndsWith(imageFileName, StringComparison.OrdinalIgnoreCase)))
                return cached;

            string path = SystemInfo.QueryProcessImageFileName(pid);
            _byPid[pid] = path;
            return path;
        }
    }
}
