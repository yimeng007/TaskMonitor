// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;
using System.Text;

namespace task_monitor
{
    /// <summary>
    /// GpuSampler · DXCore 标量查询与属性读取（partial）。
    ///
    /// 输入/输出布局按 Microsoft Learn（dxcore_interface.h）核对：
    ///   · AdapterEngineRunningTimeMicroseconds（state=4）：输入 {physIdx, engineIdx, processId=0}
    ///     12 字节（DXCoreAdapterEngineIndex 8 字节 + processId 4），输出 uint64 微秒。
    ///   · AdapterMemoryUsageBytes（state=2）：输入 {physIdx, DXCoreSegmentGroup} 8 字节
    ///     （Local=0 专用 / NonLocal=1 共享），输出 DXCoreMemoryUsage{committed,resident} 16 字节。
    ///   · AdapterMemoryBudget（state=1）：输入 DXCoreAdapterMemoryBudgetNodeSegmentGroup
    ///     {nodeIndex, segmentGroup} 8 字节，输出 DXCoreAdapterMemoryBudget 4×uint64 32 字节
    ///     （currentUsage 在偏移 8）。
    ///   · AdapterTemperatureCelsius（state=6）：输入 physicalAdapterIndex 4 字节，输出 float °C。
    ///   · AdapterEngineCount / AdapterEngineName（property 16/17，IDXCoreAdapter1.GetPropertyWithInput）：
    ///     引擎数量输入 physIdx 4 字节；引擎名输入 DXCoreEngineNamePropertyInput
    ///     {DXCoreAdapterEngineIndex @0..7, engineNameLength @8, 4 字节填充, wchar_t* @16} = 24 字节。
    ///   · DriverDescription（property 2）官方定义为 UTF-8 字符串 → 用 Encoding.UTF8 解码
    ///     （旧实现 PtrToStringAnsi 在中文系统会对非 ASCII 名称乱码）。
    /// </summary>
    internal sealed partial class GpuSampler
    {
        // ---------- DXCore scalar queries (small reusable buffers, no per-call allocation) ----------
        private bool QueryEngineRunningTime(IDXCoreAdapter adapter, int physIndex, int engineIndex, out ulong runningTimeUs)
        {
            runningTimeUs = 0;
            Marshal.WriteInt32(_inBuf, 0, physIndex);
            Marshal.WriteInt32(_inBuf, 4, engineIndex);
            Marshal.WriteInt32(_inBuf, 8, 0);   // processId — unused for the adapter-level state
            int hr = adapter.QueryState(DXCoreAdapterState.AdapterEngineRunningTimeMicroseconds,
                (UIntPtr)12, _inBuf, (UIntPtr)8, _outBuf);
            if (hr < 0) return false;
            runningTimeUs = (ulong)Marshal.ReadInt64(_outBuf);
            return true;
        }

        private bool QueryMemoryUsage(IDXCoreAdapter adapter, int physIndex, DXCoreSegmentGroup group, out long residentBytes)
        {
            residentBytes = 0;
            Marshal.WriteInt32(_inBuf, 0, physIndex);
            Marshal.WriteInt32(_inBuf, 4, (int)group);
            int hr = adapter.QueryState(DXCoreAdapterState.AdapterMemoryUsageBytes,
                (UIntPtr)8, _inBuf, (UIntPtr)16, _outBuf);
            if (hr < 0) return false;
            // DXCoreMemoryUsage { committed, resident } — Taskmgr displays RESIDENT for
            // adapter totals (committed is only used for its per-process column).
            residentBytes = Marshal.ReadInt64(_outBuf, 8);
            if (residentBytes < 0) residentBytes = 0;
            return true;
        }

        private bool QueryMemoryBudget(IDXCoreAdapter adapter, int physIndex, DXCoreSegmentGroup group, out long currentUsage)
        {
            currentUsage = 0;
            Marshal.WriteInt32(_inBuf, 0, physIndex);   // DXCoreAdapterMemoryBudgetNodeSegmentGroup.nodeIndex
            Marshal.WriteInt32(_inBuf, 4, (int)group);  // segmentGroup
            int hr = adapter.QueryState(DXCoreAdapterState.AdapterMemoryBudget,
                (UIntPtr)8, _inBuf, (UIntPtr)32, _outBuf);
            if (hr < 0) return false;
            // DXCoreAdapterMemoryBudget { budget, currentUsage, availableForReservation, currentReservation }
            currentUsage = Marshal.ReadInt64(_outBuf, 8);
            if (currentUsage < 0) currentUsage = 0;
            return true;
        }

        private bool QueryTemperature(IDXCoreAdapter adapter, int physIndex, out float celsius)
        {
            celsius = 0;
            Marshal.WriteInt32(_inBuf, 0, physIndex);
            int hr = adapter.QueryState(DXCoreAdapterState.AdapterTemperatureCelsius,
                (UIntPtr)4, _inBuf, (UIntPtr)4, _outBuf);
            if (hr < 0) return false;
            celsius = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(_outBuf)), 0);
            return true;
        }

        private double NowMicroseconds()
        {
            if (_qpcFreq == 0) DxCoreInterop.QueryPerformanceFrequency(out _qpcFreq);
            DxCoreInterop.QueryPerformanceCounter(out long qpc);
            // μs, as a double (53-bit mantissa ≈ 285 years at μs resolution — no overflow).
            return qpc * 1_000_000.0 / _qpcFreq;
        }

        // ---------- DXCore property helpers (enumeration-time only) ----------
        private long GetInt64Property(IDXCoreAdapter adapter, DXCoreAdapterProperty property)
        {
            int hr = adapter.GetProperty(property, (UIntPtr)8, _outBuf);
            return hr < 0 ? 0 : Marshal.ReadInt64(_outBuf);
        }

        // uint32 properties (PhysicalAdapterCount) — queried with their exact size, like Taskmgr.
        private int GetInt32Property(IDXCoreAdapter adapter, DXCoreAdapterProperty property)
        {
            int hr = adapter.GetProperty(property, (UIntPtr)4, _outBuf);
            return hr < 0 ? 0 : Marshal.ReadInt32(_outBuf);
        }

        private bool GetByteProperty(IDXCoreAdapter adapter, DXCoreAdapterProperty property)
        {
            int hr = adapter.GetProperty(property, (UIntPtr)1, _outBuf);
            return hr >= 0 && Marshal.ReadByte(_outBuf) != 0;
        }

        // DriverDescription 是 UTF-8（官方 DXCoreAdapterProperty 文档），不是系统 ANSI。
        private string GetStringProperty(IDXCoreAdapter adapter, DXCoreAdapterProperty property)
        {
            int hr = adapter.GetPropertySize(property, out UIntPtr size);
            if (hr < 0 || size == UIntPtr.Zero || (ulong)size > 4096) return null;
            int n = (int)(ulong)size;
            IntPtr buf = Marshal.AllocHGlobal(n);
            try
            {
                Marshal.WriteByte(buf, 0);   // keep it terminated even if the driver writes nothing
                if (adapter.GetProperty(property, size, buf) < 0) return null;
                byte[] bytes = new byte[n];
                Marshal.Copy(buf, bytes, 0, n);
                int len = Array.IndexOf(bytes, (byte)0);
                if (len < 0) len = n;
                return Encoding.UTF8.GetString(bytes, 0, len);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // PnP 厂商标识（PCI vendorID，NVIDIA=0x10DE）。官方 DXCoreHardwareID
        // {vendorID, deviceID, subSysID, revision}；GetPropertySize 在 Win11 上返回 20 字节
        // （不是文档页写的 16），所以按实际 Size 分配缓冲区，只读前 4 字节 vendorID。
        private uint GetVendorId(IDXCoreAdapter adapter)
        {
            if (TryReadHardwareId(adapter, DXCoreAdapterProperty.HardwareIDParts, out uint vendor)) return vendor;
            if (TryReadHardwareId(adapter, DXCoreAdapterProperty.HardwareID, out vendor)) return vendor;
            return 0;
        }

        private static bool TryReadHardwareId(IDXCoreAdapter adapter, DXCoreAdapterProperty property, out uint vendor)
        {
            vendor = 0;
            try
            {
                if (!adapter.IsPropertySupported(property)) return false;
                if (adapter.GetPropertySize(property, out UIntPtr size) < 0) return false;
                if (size == UIntPtr.Zero || (ulong)size > 64 || (ulong)size < 4) return false;
                IntPtr buf = Marshal.AllocHGlobal((int)(ulong)size);
                try
                {
                    if (adapter.GetProperty(property, size, buf) < 0) return false;
                    vendor = (uint)Marshal.ReadInt32(buf);
                    return true;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch { return false; }
        }

        private int GetEngineCount(IDXCoreAdapter1 adapter, int physIndex)
        {
            Marshal.WriteInt32(_inBuf, 0, physIndex);
            int hr = adapter.GetPropertyWithInput(DXCoreAdapterProperty.AdapterEngineCount,
                (UIntPtr)4, _inBuf, (UIntPtr)4, _outBuf);
            return hr < 0 ? 0 : Math.Max(0, Marshal.ReadInt32(_outBuf));
        }

        private string GetEngineName(IDXCoreAdapter1 adapter, int physIndex, int engineIndex)
        {
            // DXCoreEngineNamePropertyInput { {physIdx, engineIdx}, uint32 length, wchar_t* buffer }
            Marshal.WriteInt32(_inBuf, 0, physIndex);
            Marshal.WriteInt32(_inBuf, 4, engineIndex);
            Marshal.WriteInt32(_inBuf, 8, MaxEngineNameChars);
            Marshal.WriteIntPtr(_inBuf, 16, _nameBuf);   // 8-align: pointer lands at +16 on x64
            Marshal.WriteInt64(_nameBuf, 0, 0);          // zero-terminated even if the driver writes nothing
            int hr = adapter.GetPropertyWithInput(DXCoreAdapterProperty.AdapterEngineName,
                (UIntPtr)24, _inBuf, (UIntPtr)4, _outBuf);
            string name = hr < 0 ? null : Marshal.PtrToStringUni(_nameBuf);
            return string.IsNullOrEmpty(name) ? "Engine" : name;   // Taskmgr's fallback
        }

        // Taskmgr's dedicated-cap display math (FillAdapterProperties): round the raw
        // dedicated total UP to a multiple of min(nextPow2(cap/10 − 1), 512 MB) so the UI
        // reads "8.0 GB" instead of the raw byte count.
        private static long ApplyTaskmgrCapRounding(long capBytes)
        {
            if (capBytes <= 10) return capBytes;
            ulong cap = (ulong)capBytes;
            ulong unit = NextPow2GreaterThan(cap / 10 - 1);
            const ulong maxUnit = 512UL * 1024 * 1024;
            if (unit == 0 || unit > maxUnit) unit = maxUnit;
            ulong rounded = cap % unit == 0 ? cap : (cap / unit + 1) * unit;
            return rounded > long.MaxValue ? capBytes : (long)rounded;
        }

        private static ulong NextPow2GreaterThan(ulong x)
        {
            x |= x >> 1; x |= x >> 2; x |= x >> 4; x |= x >> 8; x |= x >> 16; x |= x >> 32;
            return x + 1;
        }

        private static string ToGb(long bytes)
        {
            if (bytes < 0) bytes = 0;
            return (bytes / (1024.0 * 1024 * 1024)).ToString("F1");
        }
    }
}
