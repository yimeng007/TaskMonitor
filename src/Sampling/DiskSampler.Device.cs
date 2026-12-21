// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace task_monitor
{
    /// <summary>
    /// DiskSampler · 设备识别（partial）：IOCTL_STORAGE_QUERY_PROPERTY 读取
    /// STORAGE_DEVICE_DESCRIPTOR（BusType / Vendor / Product）与
    /// DEVICE_SEEK_PENALTY_DESCRIPTOR。
    ///
    /// 官方文档口径（Microsoft Learn）：
    ///   · STORAGE_DEVICE_DESCRIPTOR：VendorIdOffset=0x0C、ProductIdOffset=0x10、
    ///     BusType=0x1C；Vendor/Product 为 offset 指向的以 NUL 结尾的 ASCII 串（无则 offset=0）；
    ///     文档要求先用 STORAGE_DESCRIPTOR_HEADER{Version,Size} 做一次查询拿 Size 再按需分配
    ///     （原实现固定 512 字节，超长 descriptor 会被截断）。
    ///   · STORAGE_BUS_TYPE（winioctl.h / ntddstor.h）：Usb=7、Sd=12、Mmc=13（eMMC）、
    ///     FileBackedVirtual=15、Scm=18、Ufs=19；Task Manager 同样的规则：
    ///     FileBackedVirtual(VHD/VHDX) 排除；USB/SD 归外接；SCM/eMMC/UFS 直标；
    ///     其余用 SeekPenalty 是否为零区分 SSD/HDD（NVMe 无特例）。
    ///   · DEVICE_SEEK_PENALTY_DESCRIPTOR { Version(4), Size(4), IncursSeekPenalty(1) } = 12 字节，
    ///     offset 8 的 BOOLEAN 非零表示有寻道代价（HDD）；查询失败返回 null，调用方保持 HDD 默认
    ///     （与任务管理器 HarmlessError 分支一致）。
    /// </summary>
    internal sealed partial class DiskSampler
    {
        private static bool TryClassify(SafeFileHandle handle, int index, out string name, out DiskKind kind)
        {
            name = null;
            kind = DiskKind.Unknown;

            int busType = QueryBusType(handle, out string vendor, out string product);
            if (busType == DiskInterop.BusTypeFileBackedVirtual) return false;

            name = BuildName(vendor, product, index);

            switch (busType)
            {
                case DiskInterop.BusTypeScm: kind = DiskKind.Scm; return true;
                // USB 盘仍参与分类（Kind=Usb），但**不进每拍采样**（桥接单次查询可能数秒），也不试 SMART。
                // 界面上的归属（见 DiskDetailView.xaml.cs）：内置盘进标签页，外接盘进「外部存储」块。
                case DiskInterop.BusTypeUsb: kind = DiskKind.Usb; return true;
                case DiskInterop.BusTypeSd: kind = DiskKind.Sd; return true;
                // 主板内置闪存（焊在主板上的 eMMC / UFS）：按总线直标，内置盘照常每拍采样。
                case DiskInterop.BusTypeMmc: kind = DiskKind.Emmc; return true;
                case DiskInterop.BusTypeUfs: kind = DiskKind.Ufs; return true;
            }

            // Default HDD, upgraded to SSD when the device reports no seek penalty
            // (NVMe included — Taskmgr has no NVMe special case either).
            kind = QueryIncursSeekPenalty(handle) == false ? DiskKind.Ssd : DiskKind.Hdd;
            return true;
        }

        private static string BuildName(string vendor, string product, int index)
        {
            string name = ((vendor ?? "") + " " + (product ?? "")).Trim();
            // A disk whose identify strings are both empty would render as a blank row —
            // fall back to the PhysicalDrive number instead.
            if (name.Length == 0) name = $"PhysicalDrive{index}";
            return name;
        }

        // StorageDeviceProperty → STORAGE_DEVICE_DESCRIPTOR. Returns the BusType int (-1 on
        // failure) and extracts the ASCII vendor/product strings at their descriptor offsets.
        private static int QueryBusType(SafeFileHandle handle, out string vendor, out string product)
        {
            vendor = null;
            product = null;
            if (!TryQueryDeviceDescriptor(handle, out byte[] buf)) return -1;

            // Offsets into STORAGE_DEVICE_DESCRIPTOR (x86/x64 identical — all fixed fields).
            if (buf.Length < DiskInterop.DeviceDescriptorBusTypeOffset + 4) return -1;
            int busType = BitConverter.ToInt32(buf, DiskInterop.DeviceDescriptorBusTypeOffset);
            vendor = ReadDescriptorAscii(buf, BitConverter.ToInt32(buf, DiskInterop.DeviceDescriptorVendorIdOffset));
            product = ReadDescriptorAscii(buf, BitConverter.ToInt32(buf, DiskInterop.DeviceDescriptorProductIdOffset));
            return busType;
        }

        // 官方文档推荐做法：先以 STORAGE_DESCRIPTOR_HEADER（Version+Size，8 字节）查询取得总大小，
        // 再按 Size 分配缓冲做第二次查询；个别驱动不按头查询返回时回退固定 512 字节旧路径。
        private static bool TryQueryDeviceDescriptor(SafeFileHandle handle, out byte[] buf)
        {
            buf = null;
            var query = DiskInterop.MakePropertyQuery(DiskInterop.StorageDeviceProperty);

            int size = 0;
            var header = new byte[DiskInterop.StorageDescriptorHeaderSize];
            if (DiskInterop.DeviceIoControl(handle, DiskInterop.IOCTL_STORAGE_QUERY_PROPERTY,
                    query, (uint)query.Length, header, (uint)header.Length, out _, IntPtr.Zero))
            {
                size = BitConverter.ToInt32(header, DiskInterop.DescriptorSizeFieldOffset);
                if (size < 0 || size > 1024 * 1024) size = 0;
            }
            if (size == 0) size = 512;

            buf = new byte[Math.Max(size, 64)];
            return DiskInterop.DeviceIoControl(handle, DiskInterop.IOCTL_STORAGE_QUERY_PROPERTY,
                query, (uint)query.Length, buf, (uint)buf.Length, out _, IntPtr.Zero);
        }

        // Device descriptor strings are ASCII, space-padded, not necessarily terminated.
        private static string ReadDescriptorAscii(byte[] buf, int offset)
        {
            if (offset <= 0 || offset >= buf.Length) return null;
            int end = offset;
            while (end < buf.Length && buf[end] != 0) end++;
            return Encoding.ASCII.GetString(buf, offset, end - offset).Trim();
        }

        // StorageDeviceSeekPenaltyProperty → DEVICE_SEEK_PENALTY_DESCRIPTOR { Version, Size,
        // IncursSeekPenalty (1-byte BOOLEAN) }. Returns null when the query fails (caller
        // then keeps the HDD default, like Taskmgr's HarmlessError path).
        private static bool? QueryIncursSeekPenalty(SafeFileHandle handle)
        {
            var query = DiskInterop.MakePropertyQuery(DiskInterop.StorageDeviceSeekPenaltyProperty);
            var buf = new byte[0x0C];
            if (!DiskInterop.DeviceIoControl(handle, DiskInterop.IOCTL_STORAGE_QUERY_PROPERTY,
                    query, (uint)query.Length, buf, (uint)buf.Length, out _, IntPtr.Zero))
                return null;
            return buf[0x08] != 0;
        }
    }
}
