// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using Microsoft.Win32.SafeHandles;

namespace task_monitor
{
    /// <summary>
    /// DiskSampler · SMART / 温度（partial）：NVMe SMART/Health Log（优先）→ ATA SMART
    /// （AtaSmart）→ IOCTL_STORAGE_QUERY_PROPERTY 温度兜底（eMMC/UFS 只走 WMI 存储层 + 温度兜底）。
    ///
    /// 官方文档 + 三方核对（Microsoft Learn / WDK / NVMe 规范 / CrystalDiskInfo·smartmontools）：
    ///   · NVMe SMART/Health Information Log（Log Page 02h，512 字节固定）——微软
    ///     NVME_HEALTH_INFO_LOG 文档：PercentageUsed @5（0=新，100=寿命估算耗尽，可 >100，255 封顶）；
    ///     Temperature[2] @1（开尔文，复合温度）；PowerCycle[16] @112；PowerOnHours[16] @128；
    ///     Reserved0[26] @6..31。CrystalDiskInfo / smartmontools / Linux nvme.h 偏移一致。
    ///   · 取数走 STORAGE_PROTOCOL_SPECIFIC_DATA（STORAGE_PROPERTY_QUERY+40 字节头部 = 48）：
    ///     ProtocolTypeNVMe(3)、NVDataTypeLogPage(2)、RequestValue=LogId 2；ProtocolDataOffset
    ///     相对 STORAGE_PROTOCOL_SPECIFIC_DATA 起点（典型 sizeof=40 → 数据在缓冲 +48）。
    ///     主用 StorageAdapterProtocolSpecificProperty(0x31)，备用 Device(0x32)；
    ///     subValue 0 / 0xFFFFFFFF 两变体逐个试（各驱动栈接受度不同，CDI 同做法）。
    ///   · 温度兜底：StorageDeviceTemperatureProperty(0x34) → STORAGE_TEMPERATURE_DATA_DESCRIPTOR
    ///     {Version,Size,Critical(2),Warning(2),InfoCount@0x0C,Reserved0[2],Reserved1[2]} +
    ///     STORAGE_TEMPERATURE_INFO[0]@0x18（Index WORD@0、Temperature SHORT@2，单位 ℃，每项 0x10）。
    ///     原代码固定 0x100 缓冲可读但未核对 InfoCount/长度上限，现补边界校验；个别驱动报
    ///     0.1K 的社区已知怪癖沿用（>200 时按 0.1K→℃ 换算）。
    /// </summary>
    internal sealed partial class DiskSampler
    {
        private const int NvmeSmartTempOffset = 1;          // NVME_HEALTH_INFO_LOG.Temperature[2]
        private const int NvmeSmartPercentUsedOffset = 5;   // PercentageUsed
        private const int NvmeSmartPowerOnHoursOffset = 128; // PowerOnHours[16] 低 64 位
        private const int NvmeSmartPowerOnHoursBytes = 8;

        // 优先走 NVMe SMART/Health log（CrystalDiskInfo 同款：一次拿到温度/通电/寿命），
        // 失败再退回 ATA SMART（SATA/USB 桥接），最后 StorageDeviceTemperatureProperty（仅温度）。
        private static void ApplySmartInfo(DiskInfo info, int index)
        {
            // 主板内置的 eMMC / UFS：MMC/UFS 总线，没有 NVMe SMART 日志也不吃 ATA 直通；
            // 只尝试存储层可靠性计数器（WMI，若驱动上报）+ 通用温度属性兜底，读不到保持占位。
            if (info.Kind == DiskKind.Emmc || info.Kind == DiskKind.Ufs)
            {
                if (AtaSmart.TryReadStorageWmi(index, out var embedded))
                {
                    if (embedded.HasTemperature) info.TemperatureC = embedded.TemperatureC;
                    if (embedded.HasPowerOnHours) info.PowerOnHours = (ulong)embedded.PowerOnHours;
                    if (embedded.HasLife) info.LifeUsedPercent = embedded.LifeUsedPercent;
                }
                if (!info.TemperatureC.HasValue) info.TemperatureC = QueryTemperatureC(index);
                return;
            }

            if (TryQueryNvmeSmart(index, out float tempC, out ulong hours, out int usedPercent))
            {
                info.TemperatureC = tempC;
                info.PowerOnHours = hours;
                info.LifeUsedPercent = usedPercent;
                return;
            }

            // SATA / USB 移动硬盘：走 ATA SMART（2026-11-24 加）。
            // 机械盘与 SATA SSD 没有 NVMe 健康日志，这是它们唯一能拿到 温度/通电/寿命 的路。
            if (AtaSmart.TryRead(index, out var ata))
            {
                bool any = false;
                if (ata.HasTemperature) { info.TemperatureC = ata.TemperatureC; any = true; }
                if (ata.HasPowerOnHours) { info.PowerOnHours = (ulong)ata.PowerOnHours; any = true; }
                if (ata.HasLife) { info.LifeUsedPercent = ata.LifeUsedPercent; any = true; }
                if (any) return;
            }
            else
            {
                // 每次「发现磁盘」只调用一次，失败日志天然只记一次，便于现场判断是盘不支持还是代码问题
                Logger.Info($"磁盘 PhysicalDrive{index}（{info.Name}）SMART 不可读："
                            + "ATA 与存储层两条通道都失败（USB 桥接或不支持 SMART 的盘，属正常）");
            }
            info.TemperatureC = QueryTemperatureC(index);   // 兜底：只有温度
        }

        // NVMe SMART/Health log（Log Page 0x02）：
        //   头 48 字节（STORAGE_PROPERTY_QUERY 8 + STORAGE_PROTOCOL_SPECIFIC_DATA 40）之后是日志页。
        private static bool TryQueryNvmeSmart(int index, out float tempC, out ulong powerOnHours, out int usedPercent)
        {
            tempC = 0;
            powerOnHours = 0;
            usedPercent = 0;
            SafeFileHandle h = null;
            try
            {
                string devicePath = @"\\?\PhysicalDrive" + index.ToString();
                h = DiskInterop.CreateFileW(devicePath,
                    DiskInterop.GenericRead | DiskInterop.GenericWrite,
                    DiskInterop.FILE_SHARE_READ_WRITE, IntPtr.Zero, DiskInterop.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == null || h.IsInvalid) return false;

                const int header = DiskInterop.ProtocolSpecificHeaderSize;
                var buf = new byte[header + DiskInterop.NvmeSmartLogLength];

                // 依次尝试：Adapter(0x31) / Device(0x32) 两个属性 × subValue 0 / 0xFFFFFFFF。
                // 不同驱动栈接受哪个不一样（CDI 只用 Adapter，LibreHardwareMonitor 也只用 Adapter，
                // 加 Device 作兜底不吃亏）。
                int[] propIds = { DiskInterop.StorageAdapterProtocolSpecificProperty,
                                  DiskInterop.StorageDeviceProtocolSpecificProperty };
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    int propId = propIds[attempt / 2];
                    bool useMax = (attempt % 2) == 1;
                    Array.Clear(buf, 0, buf.Length);
                    BitConverter.GetBytes(propId).CopyTo(buf, DiskInterop.OffsetPropertyId);
                    BitConverter.GetBytes(0).CopyTo(buf, DiskInterop.OffsetQueryType);        // PropertyStandardQuery
                    BitConverter.GetBytes(DiskInterop.ProtocolTypeNvme).CopyTo(buf, DiskInterop.OffsetProtocolType);
                    BitConverter.GetBytes(DiskInterop.NvmeDataTypeLogPage).CopyTo(buf, DiskInterop.OffsetDataType);
                    BitConverter.GetBytes(DiskInterop.NvmeSmartLogId).CopyTo(buf, DiskInterop.OffsetRequestValue);
                    BitConverter.GetBytes(useMax ? unchecked((int)0xFFFFFFFF) : 0)
                        .CopyTo(buf, DiskInterop.OffsetRequestSubValue);
                    BitConverter.GetBytes(40).CopyTo(buf, DiskInterop.OffsetDataOffset);      // sizeof(STORAGE_PROTOCOL_SPECIFIC_DATA)
                    BitConverter.GetBytes(DiskInterop.NvmeSmartLogLength).CopyTo(buf, DiskInterop.OffsetDataLength);

                    if (!DiskInterop.DeviceIoControl(h, DiskInterop.IOCTL_STORAGE_QUERY_PROPERTY,
                            buf, (uint)buf.Length, buf, (uint)buf.Length, out _, IntPtr.Zero))
                    {
                        // 失败时把 Win32 错误码带出来：5=权限、87=参数、1=不支持该功能
                        int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                        Logger.Debug($"[磁盘温度] PhysicalDrive{index} NVMe SMART 失败"
                                   + $"（属性=0x{propId:X} sub={(useMax ? "FFFFFFFF" : "0")}）：err={err}");
                        continue;
                    }

                    int d = header;
                    if (d + NvmeSmartPowerOnHoursOffset + NvmeSmartPowerOnHoursBytes > buf.Length) return false;
                    int tempK = BitConverter.ToUInt16(buf, d + NvmeSmartTempOffset);
                    if (tempK <= 0 || tempK > 1000) return false;   // 不是开尔文 → 这条不通
                    tempC = tempK - 273.15f;
                    usedPercent = buf[d + NvmeSmartPercentUsedOffset];
                    // 通电小时为 128 位小端字段（NVME_HEALTH_INFO_LOG.PowerOnHours[16]），低 64 位足够。
                    powerOnHours = BitConverter.ToUInt64(buf, d + NvmeSmartPowerOnHoursOffset);
                    if (powerOnHours == ulong.MaxValue) powerOnHours = 0;   // 全 F = 不可用
                    if (tempC > -40f && tempC < 150f) return true;
                }
                return false;
            }
            catch { return false; }
            finally { h?.Dispose(); }
        }

        // 温度兜底路径（StorageDeviceTemperatureProperty，Win10 1709+ / NVMe 与 SATA 通用）。
        // 需读权限 → 单独开 GENERIC_READ 句柄；失败一律 null（USB 盒 / RAID / 老系统）→ 界面显示占位横线。
        private static float? QueryTemperatureC(int index)
        {
            SafeFileHandle h = null;
            try
            {
                string devicePath = @"\\?\PhysicalDrive" + index.ToString();
                h = DiskInterop.CreateFileW(devicePath, DiskInterop.GenericRead,
                    DiskInterop.FILE_SHARE_READ_WRITE, IntPtr.Zero, DiskInterop.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == null || h.IsInvalid) return null;

                var query = DiskInterop.MakePropertyQuery(DiskInterop.StorageDeviceTemperatureProperty);
                var buf = new byte[0x100];
                if (!DiskInterop.DeviceIoControl(h, DiskInterop.IOCTL_STORAGE_QUERY_PROPERTY,
                        query, (uint)query.Length, buf, (uint)buf.Length, out uint returned, IntPtr.Zero))
                    return null;

                // STORAGE_TEMPERATURE_DATA_DESCRIPTOR：InfoCount@0x0C；TemperatureInfo[0]@0x18
                // STORAGE_TEMPERATURE_INFO{ Index@0, Temperature(SHORT, ℃)@2 }，每项 0x10。
                int count = BitConverter.ToUInt16(buf, 0x0C);
                int maxCount = (buf.Length - 0x18) / 0x10;
                if (count <= 0 || maxCount <= 0) return null;
                short raw = BitConverter.ToInt16(buf, 0x18 + 0x02);

                float c = raw;
                if (c > 200f) c = c / 10f - 273.15f;        // 个别驱动给 0.1K（社区已知怪癖）
                if (c < -60f || c > 150f) return null;       // 离谱值当读不到
                return c;
            }
            catch { return null; }
            finally { h?.Dispose(); }
        }
    }
}
