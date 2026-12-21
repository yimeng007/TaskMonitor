// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace task_monitor
{
    /// <summary>
    /// DiskSampler · 卷与容量（partial）：卷盘符 → 物理盘号映射（标签标题的 C盘/D盘）与
    /// 分区剩余空间文案。
    ///
    /// 官方文档口径（Microsoft Learn / WDK）：
    ///   · IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS 输出 VOLUME_DISK_EXTENTS
    ///     { DWORD NumberOfDiskExtents; [4 字节对齐填充]; DISK_EXTENT Extents[] }：
    ///     DISK_EXTENT = DWORD DiskNumber + 4 字节填充 + LARGE_INTEGER StartingOffset +
    ///     LARGE_INTEGER ExtentLength = 24 字节，首项在 0x08（原注释实测确认不是 0x04）。
    ///     缓冲区不足时旧实现只给 8 个 extent 的固定大小且忽略 ERROR_MORE_DATA；
    ///     现在按文档用返回的需求字节数（ERROR_MORE_DATA=234）扩容重试一次。
    ///   · GetDiskFreeSpaceExW：lpFreeBytesAvailableToCaller = 调用者实际可用（配额下小于
    ///     磁盘总空闲），lpTotalNumberOfBytes = 可用总字节数，lpTotalNumberOfFreeBytes = 磁盘
    ///     总空闲。界面「剩」沿用调用者可用口径（配额用户看到真正能写的量），容量条同理。
    /// </summary>
    internal sealed partial class DiskSampler
    {
        private const int ExtentsHeaderSize = 0x08;      // DWORD 数量 + 4 字节对齐填充
        private const int DiskExtentSize = 24;           // DiskNumber(4)+pad(4)+StartingOffset(8)+ExtentLength(8)
        private const int InitialExtentCapacity = 8;
        private const int ErrorMoreData = 234;
        private const int MaxExtentBufferBytes = 1024 * 1024;

        private void UpdateDriveLetters()
        {
            var byDisk = new Dictionary<int, List<string>>();
            foreach (string drive in Environment.GetLogicalDrives())   // "C:\"
            {
                string path = @"\\.\" + drive.TrimEnd('\\');
                var handle = DiskInterop.CreateFileW(
                    path, 0, DiskInterop.FILE_SHARE_READ_WRITE, IntPtr.Zero,
                    DiskInterop.OPEN_EXISTING, 0, IntPtr.Zero);
                if (handle.IsInvalid) continue;
                try
                {
                    if (!TryQueryDiskExtents(handle, out int count, out byte[] buf)) continue;
                    string letter = drive.Substring(0, 2);
                    for (int e = 0; e < count; e++)
                    {
                        int diskNumber = BitConverter.ToInt32(buf, ExtentsHeaderSize + e * DiskExtentSize);
                        if (!byDisk.TryGetValue(diskNumber, out var letters))
                            byDisk[diskNumber] = letters = new List<string>();
                        if (!letters.Contains(letter)) letters.Add(letter);
                    }
                }
                finally { handle.Dispose(); }
            }

            foreach (var kv in _disks)
            {
                var letters = byDisk.TryGetValue(kv.Key, out var l) ? l : null;
                letters?.Sort(StringComparer.Ordinal);
                kv.Value.Info.DriveLetters = letters == null ? "" : string.Join(" ", letters);
            }
        }

        private static bool TryQueryDiskExtents(SafeFileHandle handle, out int count, out byte[] buf)
        {
            count = 0;
            buf = null;
            int capacity = ExtentsHeaderSize + InitialExtentCapacity * DiskExtentSize;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                var candidate = new byte[capacity];
                if (DiskInterop.DeviceIoControl(
                        handle, DiskInterop.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                        null, 0, candidate, (uint)candidate.Length, out uint returned, IntPtr.Zero))
                {
                    int maxCount = (candidate.Length - ExtentsHeaderSize) / DiskExtentSize;
                    int n = BitConverter.ToInt32(candidate, 0);
                    if (n < 0) n = 0;
                    if (n > maxCount) n = maxCount;
                    count = n;
                    buf = candidate;
                    return true;
                }

                int err = Marshal.GetLastWin32Error();
                if (err == ErrorMoreData && returned > (uint)candidate.Length && returned <= MaxExtentBufferBytes)
                {
                    capacity = (int)returned;
                    continue;
                }
                break;
            }
            return false;
        }

        /// <summary>各盘符的「剩余 / 总量」；查不到就跳过该盘符。</summary>
        private static (string text, long[] bar) FormatVolumes(string driveLetters)
        {
            if (string.IsNullOrEmpty(driveLetters)) return ("", null);
            var parts = new List<string>(2);
            long[] bar = null;
            foreach (var raw in driveLetters.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string root = raw.TrimEnd(':') + ":\\";
                if (!SystemInfo.GetDiskFreeSpaceExW(root, out ulong freeUser, out ulong total, out _)) continue;
                if (total == 0) continue;
                // 2026-12-08 修：小于 1 GB 的分区按 MB 显示。
                // 原来固定用 GB + F0（0 位小数），128 MB 的老 U 盘会算成 0.112 GB → 显示「剩 0/0 GB」，
                // 用户看着像坏了（Windows 属性页写的是 115 MB）。小容量改用 MB 且取整。
                if (total < 1073741824UL)
                {
                    double totalMb = total / 1048576.0;
                    double freeMb = freeUser / 1048576.0;
                    parts.Add($"{raw.TrimEnd(':')}盘 剩 {freeMb:F0}/{totalMb:F0} MB");
                }
                else
                {
                    double totalGb = total / 1073741824.0;
                    double freeGb = freeUser / 1073741824.0;
                    parts.Add($"{raw.TrimEnd(':')}盘 剩 {freeGb:F0}/{totalGb:F0} GB");   // 分区按大众叫法写"C盘"
                }
                if (bar == null)     // 横条只画第一个分区（多分区时文字里都列出来）
                    bar = new long[] { (long)(total - freeUser), 0L, 0L, (long)freeUser };
            }
            return (string.Join(" · ", parts), bar);
        }
    }
}
