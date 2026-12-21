// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using Microsoft.Win32.SafeHandles;

namespace task_monitor
{
    /// <summary>
    /// SATA / USB 硬盘的 SMART 读取（2026-11-24 加；2026-12-15 按官方文档 + 社区核对拆分）。
    ///
    /// 通道依次尝试（传输层/结构体在 AtaSmart.Transport.cs）：
    ///   ① SCSI_PASS_THROUGH（非 DIRECT）→ ② IOCTL_ATA_PASS_THROUGH（ATA_PASS_THROUGH_EX，
    ///      按 WDK 官方字段布局修正）→ ③ SCSI_PASS_THROUGH_DIRECT + ATA PASS-THROUGH(16/12)
    ///      多 CDB 变体（CrystalDiskInfo / smartmontools 同思路）→ ④ IOCTL_SMART_RECEIVE_DRIVE_DATA
    ///   ⑤ WMI 存储层 MSFT_StorageReliabilityCounter —— 最后的兜底
    /// 全部失败返回 false：界面显示占位，**绝不猜数值**。
    ///
    /// 寿命字段统一口径（内部 LifeUsedPercent = 已用%，界面显示剩余 = 100 - 已用）：
    ///   · SATA SMART 属性 0xE7 (SSD Life Left) / 0xCA (Percent Lifetime Remaining) 的
    ///     归一化值（offset 3）是**剩余寿命**（100=新盘，如 Fortinet/Dell 文档与 smartctl
    ///     示例：SSD_Life_Left 100 表示剩余 100%）→ 解析时换算 LifeUsedPercent = 100 - normalized。
    ///   · WMI MSFT_StorageReliabilityCounter.Wear（官方 Learn）：磨损指标百分比，
    ///     **达到 100% 表示预估磨损极限已到**（0=全新，越用越大）→ 直接作为已用，
    ///     LifeUsedPercent = wear。旧实现写成 100 - wear，与 NVMe percentage_used 方向相反，
    ///     界面「剩余寿命」会把已用当剩余显示（据官方 Learn 文档与社区资料确认后修正）。
    ///   · NVMe 路径在 DiskSampler.Smart.cs：PercentageUsed @5 本来就是已用。
    ///
    /// 解析：SMART READ DATA 512 字节：前 2 字节修订，随后 30×12 字节属性项
    /// {id@0, flags@1-2, value(normalized)@3, worst@4, raw@5-10, reserved@11}；
    /// 0x09 通电小时取 raw 低 3 字节；0xC2 温度取 raw[0]（℃）；0xE7/0xCA 取归一化值。
    /// </summary>
    internal static partial class AtaSmart
    {
        private const int DataSize = 512;

        internal struct Values
        {
            public bool HasTemperature;
            public int TemperatureC;
            public bool HasPowerOnHours;
            public long PowerOnHours;
            public bool HasLife;
            /// <summary>已用寿命百分比（0=全新，100=耗尽）；界面显示剩余 = 100 - 本值。</summary>
            public int LifeUsedPercent;
        }

        public static bool TryRead(int diskIndex, out Values values)
        {
            values = default;
            SafeFileHandle handle = null;
            try
            {
                handle = DiskInterop.CreateFileW(
                    $@"\\.\PhysicalDrive{diskIndex}",
                    DiskInterop.GenericRead | DiskInterop.GenericWrite,
                    DiskInterop.FILE_SHARE_READ_WRITE, IntPtr.Zero,
                    DiskInterop.OPEN_EXISTING, 0, IntPtr.Zero);
                if (handle == null || handle.IsInvalid) return false;

                // ① 非 DIRECT SCSI 直通（数据缓冲放在结构之后，不用内嵌指针）
                if (TryScsiPassThroughNonDirect(handle, out byte[] nd) && Parse(nd, out values)) return true;

                // ② ATA 直通（不经 SCSI 翻译层；ATA_PASS_THROUGH_EX 按 WDK 官方布局）
                if (TryAtaPassThrough(handle, out byte[] ata) && Parse(ata, out values)) return true;

                // ③ SCSI_PASS_THROUGH_DIRECT + ATA PASS-THROUGH CDB 变体
                foreach (var v in CdbVariants)
                {
                    if (!TryScsiPassThrough(handle, v.Opcode, v.Cdb1, v.Cdb2, v.CdbLen, out byte[] smart)) continue;
                    if (Parse(smart, out values))
                    {
                        Logger.Info($"[SMART] 读取成功（变体 op={v.Opcode:X2} cdb2={v.Cdb2:X2} len={v.CdbLen}）");
                        return true;
                    }
                    Logger.Debug($"[SMART] 变体 op={v.Opcode:X2} cdb2={v.Cdb2:X2} 返回数据无法解析");
                }

                // ④ 传统 IOCTL_SMART_RECEIVE_DRIVE_DATA
                if (TrySmartIoctl(handle, out byte[] smart2))
                {
                    Logger.Debug($"[SMART] ATA IOCTL 成功，前 8 字节: {BitConverter.ToString(smart2, 0, 8)}");
                    if (Parse(smart2, out values)) return true;
                }
            }
            catch
            {
                // 落到 WMI
            }
            finally
            {
                handle?.Dispose();
            }

            // ⑤ WMI 存储层兜底
            return TryReadStorageWmi(diskIndex, out values);
        }

        // ---------- 解析 512 字节属性表 ----------
        private static bool Parse(byte[] d, out Values values)
        {
            values = default;
            if (d == null || d.Length < DataSize) return false;
            if (d[0] == 0 && d[1] == 0) return false;

            bool any = false;
            for (int i = 0; i < 30; i++)
            {
                int off = 2 + i * 12;
                byte id = d[off];
                if (id == 0) continue;
                byte raw0 = d[off + 5];
                byte raw1 = d[off + 6];
                byte raw2 = d[off + 7];
                int normalized = d[off + 3];

                switch (id)
                {
                    case 0x09:
                        values.HasPowerOnHours = true;
                        values.PowerOnHours = raw0 | (raw1 << 8) | (raw2 << 16);
                        any = true;
                        break;
                    case 0xC2:
                        if (raw0 > 0 && raw0 < 120)
                        {
                            values.HasTemperature = true;
                            values.TemperatureC = raw0;
                            any = true;
                        }
                        break;
                    case 0xE7:
                    case 0xCA:
                        // 0xE7 SSD Life Left / 0xCA Percent Lifetime Remaining：归一化值为「剩余寿命」，
                        // 内部统一为「已用」：LifeUsedPercent = 100 - normalized。
                        if (normalized > 0 && normalized <= 100 && !values.HasLife)
                        {
                            values.HasLife = true;
                            values.LifeUsedPercent = 100 - normalized;
                            any = true;
                        }
                        break;
                }
            }
            return any;
        }

        // ---------- ⑤ WMI 存储层兜底 ----------
        // internal：eMMC/UFS（主板内置闪存）不走 ATA 直通，只从这条存储层通道尝试。
        internal static bool TryReadStorageWmi(int diskIndex, out Values values)
        {
            values = default;
            try
            {
                var scope = new System.Management.ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
                using (var q = new System.Management.ManagementObjectSearcher(scope,
                           new System.Management.ObjectQuery(
                               "SELECT DeviceId, Temperature, PowerOnHours, Wear FROM MSFT_StorageReliabilityCounter")))
                {
                    foreach (System.Management.ManagementBaseObject mo in q.Get())
                    {
                        using (mo)
                        {
                            string id = mo["DeviceId"] as string ?? "";
                            if (!IdMatches(id, diskIndex))
                            {
                                Logger.Debug($"[SMART] WMI 计数器 DeviceId={id}（要找 {diskIndex}）");
                                continue;
                            }

                            bool any = false;
                            if (mo["Temperature"] != null)
                            {
                                int t = Convert.ToInt32(mo["Temperature"]);
                                if (t > 0 && t < 120) { values.HasTemperature = true; values.TemperatureC = t; any = true; }
                            }
                            if (mo["PowerOnHours"] != null)
                            {
                                long h = Convert.ToInt64(mo["PowerOnHours"]);
                                if (h > 0) { values.HasPowerOnHours = true; values.PowerOnHours = h; any = true; }
                            }
                            if (mo["Wear"] != null)
                            {
                                // 官方文档：Wear 为磨损指标百分比，100% = 预估磨损极限到达（已用方向）。
                                int wear = Convert.ToInt32(mo["Wear"]);
                                if (wear >= 0 && wear <= 100)
                                {
                                    values.HasLife = true;
                                    values.LifeUsedPercent = wear;
                                    any = true;
                                }
                            }
                            return any;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"[SMART] WMI 存储层失败：{ex.GetType().Name} {ex.Message}");
            }
            return false;
        }

        private static bool IdMatches(string id, int diskIndex)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (id == diskIndex.ToString()) return true;
            return id.EndsWith("\\" + diskIndex, StringComparison.OrdinalIgnoreCase)
                   || id.EndsWith("." + diskIndex, StringComparison.OrdinalIgnoreCase);
        }
    }
}
