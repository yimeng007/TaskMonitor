using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace task_monitor
{
    /// <summary>
    /// SATA / USB 硬盘的 SMART 读取（2026-11-24）。
    ///
    /// 三条通道，依次尝试：
    ///   ① SCSI_PASS_THROUGH_DIRECT + ATA PASS-THROUGH(16) —— CrystalDiskInfo 走的就是这条，
    ///      USB 桥接（SAT 转译）几乎都支持
    ///   ② IOCTL_SMART_RECEIVE_DRIVE_DATA —— 内置 SATA 盘的传统路径
    ///   ③ WMI 存储层 MSFT_StorageReliabilityCounter —— 最后的兜底
    /// 全部失败返回 false：界面显示占位，**绝不猜数值**。
    /// </summary>
    internal static class AtaSmart
    {
        private const uint IOCTL_SCSI_PASS_THROUGH_DIRECT = 0x0004D014;
        private const uint IOCTL_SMART_RECEIVE_DRIVE_DATA = 0x0007C088;
        private const int DataSize = 512;

        internal struct Values
        {
            public bool HasTemperature;
            public int TemperatureC;
            public bool HasPowerOnHours;
            public long PowerOnHours;
            public bool HasLife;
            public int LifePercent;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SCSI_PASS_THROUGH_DIRECT
        {
            public ushort Length;
            public byte ScsiStatus;
            public byte PathId;
            public byte TargetId;
            public byte Lun;
            public byte CdbLength;
            public byte SenseInfoLength;
            public byte DataIn;
            public uint DataTransferLength;
            public uint TimeOutValue;
            public IntPtr DataBuffer;
            public uint SenseInfoOffset;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] Cdb;
        }

        // 不同 USB 桥接对 CDB 第 2 字节（T_DIR/BYT_BLOK/T_LENGTH）的解释不一致，
        // CrystalDiskInfo 也是逐个变体试出来的。这里按「最可能 → 较少见」顺序试。
        private static readonly (byte Opcode, byte Cdb1, byte Cdb2, byte CdbLen)[] CdbVariants =
        {
            (0x85, 0x08, 0x0B, 16),   // ATA PASS-THROUGH(16)，T_DIR=1 / T_LENGTH=2
            (0x85, 0x08, 0x2E, 16),   // 同上，smartmontools 报的常量
            (0x85, 0x08, 0x0A, 16),   // T_LENGTH=1（部分桥只认 1 扇区）
            (0xA1, 0x08, 0x0B, 12),   // ATA PASS-THROUGH(12)（老桥）
        };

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

                // ④ 非 DIRECT 版 SCSI 直通（数据缓冲放在结构之后，不用内嵌指针）
                if (TryScsiPassThroughNonDirect(handle, out byte[] nd) && Parse(nd, out values)) return true;

                // ⑤ ATA 直通（不经 SCSI 翻译层）
                if (TryAtaPassThrough(handle, out byte[] ata) && Parse(ata, out values)) return true;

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

            return TryReadViaStorageWmi(diskIndex, out values);
        }

        // ---------- ① SCSI_PASS_THROUGH_DIRECT + ATA PASS-THROUGH(16) ----------
        private static bool TryScsiPassThrough(SafeFileHandle handle, byte opcode, byte cdb1, byte cdb2, byte cdbLen, out byte[] data)
        {
            data = new byte[DataSize];
            IntPtr dataBuf = Marshal.AllocHGlobal(DataSize);
            try
            {
                for (int i = 0; i < DataSize; i++) Marshal.WriteByte(dataBuf, i, 0);

                var cdb = new byte[16];
                cdb[0] = opcode;
                cdb[1] = cdb1;
                cdb[2] = cdb2;
                cdb[3] = 0xD0;                        // SMART READ DATA
                cdb[4] = 0x01;                        // sector count
                cdb[5] = 0x4F;                        // LBA low
                cdb[6] = 0xC2;                        // LBA mid
                cdb[7] = 0x00;                        // LBA high
                cdb[8] = 0xA0;                        // device
                cdb[9] = 0xB0;                        // SMART command

                var spt = new SCSI_PASS_THROUGH_DIRECT
                {
                    Length = (ushort)Marshal.SizeOf<SCSI_PASS_THROUGH_DIRECT>(),
                    CdbLength = cdbLen,
                    SenseInfoLength = 32,
                    DataIn = 1,
                    DataTransferLength = DataSize,
                    TimeOutValue = 10,
                    DataBuffer = dataBuf,
                    SenseInfoOffset = (uint)Marshal.SizeOf<SCSI_PASS_THROUGH_DIRECT>(),
                    Cdb = cdb,
                };

                int size = Marshal.SizeOf<SCSI_PASS_THROUGH_DIRECT>();
                IntPtr inBuf = Marshal.AllocHGlobal(size + 32);
                try
                {
                    Marshal.StructureToPtr(spt, inBuf, false);
                    for (int i = 0; i < 32; i++) Marshal.WriteByte(inBuf, size + i, 0);

                    if (!DiskInterop.DeviceIoControl(handle, IOCTL_SCSI_PASS_THROUGH_DIRECT,
                            inBuf, (uint)(size + 32), inBuf, (uint)(size + 32), out _, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        Logger.Debug($"[SMART] SCSI 直通失败 err={err}（结构长度 {size}）");
                        return false;
                    }

                    var result = Marshal.PtrToStructure<SCSI_PASS_THROUGH_DIRECT>(inBuf);
                    if (result.ScsiStatus != 0)
                    {
                        var sense = new byte[result.SenseInfoLength == 0 ? 32 : result.SenseInfoLength];
                        int senseLen = Math.Min(sense.Length, 32);
                        Marshal.Copy(IntPtr.Add(inBuf, size), sense, 0, senseLen);
                        Logger.Debug($"[SMART] SCSI 状态 0x{result.ScsiStatus:X2} sense={BitConverter.ToString(sense, 0, senseLen)}"
                                     + $"（结构 {result.Length} 字节 / 实际 {size}）");
                        return false;
                    }

                    Marshal.Copy(dataBuf, data, 0, DataSize);
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(inBuf);
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(dataBuf);
            }
        }

        // ---------- ② 传统 ATA SMART IOCTL ----------
        private const int InSize = 32;
        private const int OutSize = 4 + 8 + DataSize;

        private static bool TrySmartIoctl(SafeFileHandle handle, out byte[] data)
        {
            data = new byte[DataSize];
            var inBuf = new byte[InSize];
            var outBuf = new byte[OutSize];
            try
            {
                BitConverter.GetBytes(DataSize).CopyTo(inBuf, 0);
                inBuf[4] = 0xD0;
                inBuf[5] = 1;
                inBuf[6] = 1;
                inBuf[7] = 0x4F;
                inBuf[8] = 0xC2;
                inBuf[9] = 0xA0;
                inBuf[10] = 0xB0;

                if (!DiskInterop.DeviceIoControl(handle, IOCTL_SMART_RECEIVE_DRIVE_DATA,
                        inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out uint returned, IntPtr.Zero))
                    return false;
                if (returned < OutSize) return false;
                if (outBuf[4] != 0) return false;

                Array.Copy(outBuf, 12, data, 0, DataSize);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ---------- ④ SCSI_PASS_THROUGH（非 DIRECT） ----------
        private const uint IOCTL_SCSI_PASS_THROUGH = 0x0004D004;

        [StructLayout(LayoutKind.Sequential)]
        private struct SCSI_PASS_THROUGH
        {
            public ushort Length;
            public byte ScsiStatus;
            public byte PathId;
            public byte TargetId;
            public byte Lun;
            public byte CdbLength;
            public byte SenseInfoLength;
            public byte DataIn;
            public uint DataTransferLength;
            public uint TimeOutValue;
            public uint DataBufferOffset;      // 相对结构起点的偏移（数据放在结构之后）
            public uint SenseInfoOffset;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] Cdb;
        }

        private static bool TryScsiPassThroughNonDirect(SafeFileHandle handle, out byte[] data)
        {
            data = new byte[DataSize];
            try
            {
                int structSize = Marshal.SizeOf<SCSI_PASS_THROUGH>();
                int senseSize = 32;
                int total = structSize + senseSize + DataSize;

                var buf = new byte[total];
                var cdb = new byte[16];
                cdb[0] = 0x85; cdb[1] = 0x08; cdb[2] = 0x0B;
                cdb[3] = 0xD0; cdb[4] = 0x01; cdb[5] = 0x4F;
                cdb[6] = 0xC2; cdb[7] = 0x00; cdb[8] = 0xA0; cdb[9] = 0xB0;

                var spt = new SCSI_PASS_THROUGH
                {
                    Length = (ushort)structSize,
                    CdbLength = 16,
                    SenseInfoLength = (byte)senseSize,
                    DataIn = 1,
                    DataTransferLength = DataSize,
                    TimeOutValue = 10,
                    DataBufferOffset = (uint)(structSize + senseSize),
                    SenseInfoOffset = (uint)structSize,
                    Cdb = cdb,
                };
                IntPtr p = Marshal.AllocHGlobal(structSize);
                try
                {
                    Marshal.StructureToPtr(spt, p, false);
                    Marshal.Copy(p, buf, 0, structSize);
                }
                finally { Marshal.FreeHGlobal(p); }

                if (!DiskInterop.DeviceIoControl(handle, IOCTL_SCSI_PASS_THROUGH,
                        buf, (uint)total, buf, (uint)total, out _, IntPtr.Zero))
                {
                    Logger.Debug($"[SMART] 非DIRECT 直通失败 err={Marshal.GetLastWin32Error()}");
                    return false;
                }
                if (buf[2] != 0)      // ScsiStatus
                {
                    Logger.Debug($"[SMART] 非DIRECT 状态 0x{buf[2]:X2}");
                    return false;
                }
                Array.Copy(buf, structSize + senseSize, data, 0, DataSize);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ---------- ⑤ IOCTL_ATA_PASS_THROUGH ----------
        private const uint IOCTL_ATA_PASS_THROUGH = 0x0004D02C;

        [StructLayout(LayoutKind.Sequential)]
        private struct ATA_PASS_THROUGH_EX
        {
            public ushort Length;
            public byte AtaFlags;
            public byte PathId;
            public byte TargetId;
            public byte Lun;
            public byte CdbLength;
            public byte SenseDataLength;
            public uint TimeOutValue;
            public IntPtr DataBufferOffset;    // 相对结构起点的偏移
            public uint DataTransferLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] PreviousTaskFile;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] CurrentTaskFile;
        }

        private static bool TryAtaPassThrough(SafeFileHandle handle, out byte[] data)
        {
            data = new byte[DataSize];
            try
            {
                int structSize = Marshal.SizeOf<ATA_PASS_THROUGH_EX>();
                int total = structSize + DataSize;
                var buf = new byte[total];

                var task = new byte[8];
                task[0] = 0xD0;      // features = SMART READ DATA
                task[1] = 0x01;      // sector count
                task[2] = 0x4F;      // LBA low
                task[3] = 0xC2;      // LBA mid
                task[4] = 0x00;      // LBA high
                task[5] = 0xA0;      // device
                task[6] = 0xB0;      // command = SMART
                task[7] = 0x00;

                var apt = new ATA_PASS_THROUGH_EX
                {
                    Length = (ushort)structSize,
                    AtaFlags = 0x02,                    // ATA_FLAGS_DATA_IN
                    CdbLength = 0,
                    SenseDataLength = 0,
                    TimeOutValue = 10,
                    DataBufferOffset = (IntPtr)structSize,
                    DataTransferLength = DataSize,
                    PreviousTaskFile = new byte[8],
                    CurrentTaskFile = task,
                };
                IntPtr p = Marshal.AllocHGlobal(structSize);
                try
                {
                    Marshal.StructureToPtr(apt, p, false);
                    Marshal.Copy(p, buf, 0, structSize);
                }
                finally { Marshal.FreeHGlobal(p); }

                if (!DiskInterop.DeviceIoControl(handle, IOCTL_ATA_PASS_THROUGH,
                        buf, (uint)total, buf, (uint)total, out _, IntPtr.Zero))
                {
                    Logger.Debug($"[SMART] ATA 直通失败 err={Marshal.GetLastWin32Error()}");
                    return false;
                }
                Array.Copy(buf, structSize, data, 0, DataSize);
                return true;
            }
            catch
            {
                return false;
            }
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
                        if (normalized > 0 && normalized <= 100 && !values.HasLife)
                        {
                            values.HasLife = true;
                            values.LifePercent = normalized;
                            any = true;
                        }
                        break;
                }
            }
            return any;
        }

        // ---------- ③ WMI 存储层兜底 ----------
        private static bool TryReadViaStorageWmi(int diskIndex, out Values values)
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
                                int wear = Convert.ToInt32(mo["Wear"]);
                                if (wear >= 0 && wear <= 100)
                                {
                                    values.HasLife = true;
                                    values.LifePercent = 100 - wear;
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
