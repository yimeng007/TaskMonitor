// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace task_monitor
{
    /// <summary>
    /// P/Invoke for the per-disk metric APIs — the same documented Win32 path Task
    /// Manager's <c>WdcDiskMonitor</c> uses (reversed from Taskmgr.exe, disk.cpp):
    /// a zero-access <c>CreateFile</c> handle per physical disk, then
    /// <c>IOCTL_DISK_PERFORMANCE</c> every tick for the cumulative counters and
    /// <c>IOCTL_STORAGE_QUERY_PROPERTY</c> once at enumeration for the bus type +
    /// seek-penalty (the SSD test). All control codes are FILE_ANY_ACCESS, so none of
    /// this needs elevation. Only used by <c>DiskSampler</c>.
    ///
    /// 官方文档口径（Microsoft Learn / WDK）：
    ///   · IOCTL_DISK_PERFORMANCE（ntdddisk.h）：递增引用计数器以启用盘性能统计并返回
    ///     DISK_PERFORMANCE；IOCTL_DISK_PERFORMANCE_OFF 关闭计数器。WDK《DISK_PERFORMANCE》
    ///     Remarks：关闭后计数停止但**不清零**，累计值可跨多次启用/关闭 —— 因此两次采样之间
    ///     不能调 OFF（否则 delta 只覆盖启用瞬间），本程序沿用任务管理器的做法：每拍在
    ///     零权限句柄上调用一次读取，不调 OFF。
    ///   · DISK_PERFORMANCE 字段类型以 WDK 为准：ReadCount/WriteCount/QueueDepth/SplitCount
    ///     均为 DWORD（无符号），旧结构体误写成 int；时间字段为 100ns 累计；QueryTime 是本次
    ///     查询时刻的系统时间戳（100ns，约 10ms 更新一次），相邻两拍差值即速率/利用率分母。
    ///   · IOCTL_STORAGE_QUERY_PROPERTY：输入 STORAGE_PROPERTY_QUERY（PropertyId+QueryType，
    ///     8 字节）；协议专属查询时 STORAGE_PROTOCOL_SPECIFIC_DATA（40 字节）紧接在
    ///     AdditionalParameters（偏移 8）之后，总头 48 字节；ProtocolDataOffset 相对该 40 字节
    ///     结构起点，典型值 40 → 数据在缓冲 +48。
    ///   · STORAGE_DEVICE_DESCRIPTOR 先用 STORAGE_DESCRIPTOR_HEADER{Version,Size} 查询所需长度。
    /// </summary>
    internal static class DiskInterop
    {
        // CTL_CODE(IOCTL_DISK_BASE=0x07, 0x020, METHOD_BUFFERED, FILE_ANY_ACCESS).
        // 返回 DISK_PERFORMANCE（0x58 字节）— 累计、内核维护的计数器。
        internal const uint IOCTL_DISK_PERFORMANCE = 0x00070020;
        // CTL_CODE(IOCTL_DISK_BASE=0x07, 0x060, METHOD_BUFFERED, FILE_ANY_ACCESS).
        // 仅作文档/对照：本程序采样期间不调用（调用会停止计数，见类注释）。
        internal const uint IOCTL_DISK_PERFORMANCE_OFF = 0x00070060;
        // CTL_CODE(IOCTL_STORAGE_BASE=0x2D, 0x500, METHOD_BUFFERED, FILE_ANY_ACCESS).
        internal const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        // CTL_CODE(IOCTL_VOLUME_BASE=0x56, 0, METHOD_BUFFERED, FILE_ANY_ACCESS).
        // 卷句柄（\\.\C:）→ 磁盘 extent 列表：卷盘符→物理盘号映射的来源。
        internal const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;

        internal const int StorageDeviceProperty = 0;           // → STORAGE_DEVICE_DESCRIPTOR
        internal const int StorageDeviceSeekPenaltyProperty = 7; // → DEVICE_SEEK_PENALTY_DESCRIPTOR
        // ⚠ STORAGE_PROPERTY_ID 在 0x0F 之后**跳号**（StorageDeviceIoCapabilityProperty = 48 起），
        //   按顺序数出来的值全错（0x16 当温度 → DeviceIoControl 返回 err=1）。下面都是真实值。
        internal const int StorageDeviceTemperatureProperty = 0x34;          // → STORAGE_TEMPERATURE_DATA_DESCRIPTOR
        internal const uint GenericRead = 0x80000000;                        // 温度查询要读权限（管理员）
        internal const uint GenericWrite = 0x40000000;                       // NVMe SMART 要读写句柄
        internal const int StorageAdapterProtocolSpecificProperty = 0x31;    // NVMe SMART（主）
        internal const int StorageDeviceProtocolSpecificProperty = 0x32;     // NVMe SMART（备）
        internal const int ProtocolTypeNvme = 3;
        internal const int NvmeDataTypeLogPage = 2;
        internal const int NvmeSmartLogId = 2;                               // SMART/Health Information
        // 头 = STORAGE_PROPERTY_QUERY(8) + STORAGE_PROTOCOL_SPECIFIC_DATA(40) = 48。
        // STORAGE_PROTOCOL_SPECIFIC_DATA 起点是 STORAGE_PROPERTY_QUERY.AdditionalParameters（+8）；
        // ProtocolDataOffset=40 相对该结构起点 → 数据在缓冲 +8+40=48（2026-11-22 偏移错位踩过）。
        internal const int ProtocolSpecificHeaderSize = 48;
        internal const int OffsetPropertyId = 0;
        internal const int OffsetQueryType = 4;
        internal const int OffsetProtocolType = 8;
        internal const int OffsetDataType = 12;
        internal const int OffsetRequestValue = 16;
        internal const int OffsetRequestSubValue = 20;
        internal const int OffsetDataOffset = 24;
        internal const int OffsetDataLength = 28;
        internal const int NvmeSmartLogLength = 4096;            // 请求长度（CDI 同值）
        internal const int PropertyStandardQuery = 0;

        // STORAGE_DESCRIPTOR_HEADER{Version,Size} 与 STORAGE_DEVICE_DESCRIPTOR 偏移（winioctl.h）。
        internal const int StorageDescriptorHeaderSize = 0x08;
        internal const int DescriptorSizeFieldOffset = 0x04;              // Size（总字节数）
        internal const int DeviceDescriptorVendorIdOffset = 0x0C;
        internal const int DeviceDescriptorProductIdOffset = 0x10;
        internal const int DeviceDescriptorBusTypeOffset = 0x1C;          // STORAGE_BUS_TYPE（4 字节）

        // STORAGE_BUS_TYPE values DiskSampler switches on (winioctl.h / ntddstor.h).
        internal const int BusTypeUsb = 7;
        internal const int BusTypeSd = 0x0C;
        internal const int BusTypeMmc = 0x0D;               // MMC bus — eMMC (soldered onboard flash)
        internal const int BusTypeFileBackedVirtual = 0x0F; // VHD/VHDX — excluded, same as Task Manager
        internal const int BusTypeScm = 0x12;               // Storage Class Memory (persistent memory)
        internal const int BusTypeUfs = 0x13;               // Universal Flash Storage (onboard)

        // CreateFile flags for the zero-access open (metadata only — no read/write rights,
        // which is why no elevation is needed for the FILE_ANY_ACCESS IOCTLs above).
        internal const uint FILE_SHARE_READ_WRITE = 0x3;
        internal const uint OPEN_EXISTING = 3;

        // winioctl.h / ntdddisk.h DISK_PERFORMANCE (x64 layout, 0x58 bytes)：
        //   BytesRead@0, BytesWritten@8, ReadTime@0x10, WriteTime@0x18, IdleTime@0x20,
        //   ReadCount@0x28, WriteCount@0x2C, QueueDepth@0x30, SplitCount@0x34（均为 DWORD）,
        //   QueryTime@0x38（系统时间戳 100ns）, StorageDeviceNumber@0x40,
        //   StorageManagerName[8] WCHAR @0x44（"PARTMGR" 等 8 字符空白填充，未读）。
        [StructLayout(LayoutKind.Sequential)]
        internal struct DISK_PERFORMANCE
        {
            public long BytesRead;         // cumulative bytes
            public long BytesWritten;
            public long ReadTime;          // cumulative 100ns spent reading
            public long WriteTime;         // cumulative 100ns spent writing
            public long IdleTime;          // cumulative 100ns with no disk activity
            public uint ReadCount;         // DWORD — number of read operations
            public uint WriteCount;        // DWORD — number of write operations
            public uint QueueDepth;        // snapshot of queued requests at query time
            public uint SplitCount;        // split I/O count
            public long QueryTime;         // system time stamp when the query returned (100ns)
            public uint StorageDeviceNumber;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public ushort[] StorageManagerName;
        }

        // STORAGE_PROPERTY_QUERY input (0x0C bytes: two ints + the 1-byte AdditionalParameters).
        internal static byte[] MakePropertyQuery(int propertyId)
        {
            var buf = new byte[0x0C];
            BitConverter.GetBytes(propertyId).CopyTo(buf, 0);
            BitConverter.GetBytes(PropertyStandardQuery).CopyTo(buf, 4);
            return buf;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            uint nInBufferSize,
            byte[] lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            uint nInBufferSize,
            ref DISK_PERFORMANCE lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        // 指针版：SCSI_PASS_THROUGH_DIRECT 这类「带内嵌指针的结构」只能用指针传
        // （byte[] 重载会做额外拷贝，结构里的 DataBuffer 指针会失效）。2026-11-24 加。
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            IntPtr lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);
    }
}
