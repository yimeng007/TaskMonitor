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
    /// AtaSmart · 传输层（partial）：SCSI/ATA 直通的结构体、CDB 变体与 DeviceIoControl 调用。
    ///
    /// 官方文档口径（Microsoft Learn / WDK）：
    ///   · SCSI_PASS_THROUGH_DIRECT（ntddscsi.h，x64 56 字节）：Length, ScsiStatus, PathId,
    ///     TargetId, Lun, CdbLength, SenseInfoLength, DataIn, DataTransferLength(4 对齐到 12),
    ///     TimeOutValue(16), DataBuffer(PVOID, 24), SenseInfoOffset(32), Cdb[16](36..51)。
    ///     本结构布局与官方一致；DataBuffer 内嵌指针 → 必须走指针版 DeviceIoControl。
    ///   · SCSI_PASS_THROUGH（非 DIRECT，44 字节）：数据放在结构之后，用相对偏移
    ///     DataBufferOffset/SenseInfoOffset；字段顺序与官方一致。
    ///   · ATA_PASS_THROUGH_EX（ntddscsi.h，x64 48 字节）—— **2026-12-15 修正**：
    ///       0 USHORT Length, 2 USHORT AtaFlags（注意是 USHORT 而不是 byte+byte）,
    ///       4 PathId, 5 TargetId, 6 Lun, 7 ReservedAsUchar,
    ///       8 ULONG DataTransferLength, 12 ULONG TimeOutValue, 16 ULONG ReservedAsUlong,
    ///       (20..23 对齐填充) 24 ULONG_PTR DataBufferOffset,
    ///       32 PreviousTaskFile[8], 40 CurrentTaskFile[8]。
    ///     旧 C# 结构体把中间字段排成了 SCSI 风格（TimeOutValue@8, DataBufferOffset@16,
    ///     DataTransferLength@24），与官方错位：实际发出去的是 DataTransferLength=10（超时值）、
    ///     DataBufferOffset=512、TimeOutValue=0，ATA 直通通道必然失败。现按官方字段顺序重写。
    ///     CurrentTaskFile 索引官方表：0 Features、1 SectorCount、2 SectorNumber(LBA low)、
    ///     3 CylinderLow(LBA mid)、4 CylinderHigh(LBA high)、5 Device/head、6 Command、7 Reserved；
    ///     AtaFlags=0x02 即 ATA_FLAGS_DATA_IN（读数据）；DataBufferOffset 相对结构起点。
    ///   · IOCTL_ATA_PASS_THROUGH（ntddscsi.h）：读操作时 InputBufferLength 取
    ///     sizeof(ATA_PASS_THROUGH_EX)、OutputBufferLength 取 sizeof + DataTransferLength
    ///     （文档原文），输出数据位于 DataBufferOffset 偏移处。
    ///   · IOCTL_SMART_RECEIVE_DRIVE_DATA：输入 SENDCMDINPARAMS（32 字节：cBufferSize@0、
    ///     IDEREGS@4、bDriveNumber@12、dwReserved[4]@16），输出 SENDCMDOUTPARAMS
    ///     （cBufferSize@0、DRIVERSTATUS 8 字节@4、数据@12）。
    /// </summary>
    internal static partial class AtaSmart
    {
        private const uint IOCTL_SCSI_PASS_THROUGH_DIRECT = 0x0004D014;
        private const uint IOCTL_SCSI_PASS_THROUGH = 0x0004D004;
        private const uint IOCTL_ATA_PASS_THROUGH = 0x0004D02C;
        private const uint IOCTL_SMART_RECEIVE_DRIVE_DATA = 0x0007C088;

        private const int InSize = 32;
        private const int OutSize = 4 + 8 + DataSize;

        private const ushort AtaFlagsDataIn = 0x02;

        // 不同 USB 桥接对 CDB 第 2 字节（T_DIR/BYT_BLOK/T_LENGTH）的解释不一致，
        // CrystalDiskInfo 也是逐个变体试出来的。这里按「最可能 → 较少见」顺序试。
        private static readonly (byte Opcode, byte Cdb1, byte Cdb2, byte CdbLen)[] CdbVariants =
        {
            (0x85, 0x08, 0x0B, 16),   // ATA PASS-THROUGH(16)，T_DIR=1 / T_LENGTH=2
            (0x85, 0x08, 0x2E, 16),   // 同上，smartmontools 报的常量
            (0x85, 0x08, 0x0A, 16),   // T_LENGTH=1（部分桥只认 1 扇区）
            (0xA1, 0x08, 0x0B, 12),   // ATA PASS-THROUGH(12)（老桥）
        };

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

        // 官方 ATA_PASS_THROUGH_EX（ntddscsi.h）字段顺序；见类注释。
        [StructLayout(LayoutKind.Sequential)]
        private struct ATA_PASS_THROUGH_EX
        {
            public ushort Length;
            public ushort AtaFlags;
            public byte PathId;
            public byte TargetId;
            public byte Lun;
            public byte ReservedAsUchar;
            public uint DataTransferLength;
            public uint TimeOutValue;
            public uint ReservedAsUlong;
            public IntPtr DataBufferOffset;    // 相对结构起点的偏移（ULONG_PTR）
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] PreviousTaskFile;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] CurrentTaskFile;
        }

        // ---------- ③ SCSI_PASS_THROUGH_DIRECT + ATA PASS-THROUGH CDB ----------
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

        // ---------- ④ 传统 ATA SMART IOCTL ----------
        private static bool TrySmartIoctl(SafeFileHandle handle, out byte[] data)
        {
            data = new byte[DataSize];
            var inBuf = new byte[InSize];
            var outBuf = new byte[OutSize];
            try
            {
                BitConverter.GetBytes(DataSize).CopyTo(inBuf, 0);
                inBuf[4] = 0xD0;      // Features
                inBuf[5] = 1;         // SectorCount
                inBuf[6] = 1;         // SectorNumber
                inBuf[7] = 0x4F;      // CylLow
                inBuf[8] = 0xC2;      // CylHigh
                inBuf[9] = 0xA0;      // DriveHead
                inBuf[10] = 0xB0;     // Command = SMART

                if (!DiskInterop.DeviceIoControl(handle, IOCTL_SMART_RECEIVE_DRIVE_DATA,
                        inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out uint returned, IntPtr.Zero))
                    return false;
                if (returned < OutSize) return false;
                if (outBuf[4] != 0) return false;     // DRIVERSTATUS.bDriverError

                Array.Copy(outBuf, 12, data, 0, DataSize);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ---------- ① SCSI_PASS_THROUGH（非 DIRECT） ----------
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

        // ---------- ② IOCTL_ATA_PASS_THROUGH（ATA_PASS_THROUGH_EX 官方布局） ----------
        private static bool TryAtaPassThrough(SafeFileHandle handle, out byte[] data)
        {
            data = new byte[DataSize];
            try
            {
                int structSize = Marshal.SizeOf<ATA_PASS_THROUGH_EX>();
                int total = structSize + DataSize;
                var buf = new byte[total];

                // 官方 CurrentTaskFile 输入寄存器映射：0 Features / 1 SectorCount / 2 SectorNumber /
                // 3 CylLow / 4 CylHigh / 5 Device/head / 6 Command / 7 Reserved。
                var task = new byte[8];
                task[0] = 0xD0;      // features = SMART READ DATA
                task[1] = 0x01;      // sector count
                task[2] = 0x4F;      // LBA low  (SectorNumber)
                task[3] = 0xC2;      // LBA mid  (Cylinder low)
                task[4] = 0x00;      // LBA high (Cylinder high)
                task[5] = 0xA0;      // device
                task[6] = 0xB0;      // command = SMART
                task[7] = 0x00;

                var apt = new ATA_PASS_THROUGH_EX
                {
                    Length = (ushort)structSize,
                    AtaFlags = AtaFlagsDataIn,          // ATA_FLAGS_DATA_IN
                    PathId = 0,
                    TargetId = 0,
                    Lun = 0,
                    ReservedAsUchar = 0,
                    DataTransferLength = DataSize,
                    TimeOutValue = 10,
                    ReservedAsUlong = 0,
                    DataBufferOffset = (IntPtr)structSize,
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

                // 文档：读操作 InputBufferLength = sizeof(ATA_PASS_THROUGH_EX)，
                // OutputBufferLength = sizeof + DataTransferLength。
                if (!DiskInterop.DeviceIoControl(handle, IOCTL_ATA_PASS_THROUGH,
                        buf, (uint)structSize, buf, (uint)total, out _, IntPtr.Zero))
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
    }
}
