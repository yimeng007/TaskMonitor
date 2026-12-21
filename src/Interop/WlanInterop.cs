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
    /// wlanapi.dll P/Invoke 边界：读取当前 Wi-Fi 连接详情（SSID / PHY / 协商速率 / 信号，
    /// WLAN_CONNECTION_ATTRIBUTES，经 WlanQueryInterface）与频段/信道宽度
    /// （WLAN_BSS_ENTRY 的 ulChCenterFrequency + beacon IE，经 WlanGetNetworkBssList）。
    ///
    /// 官方文档（wlanapi.h）：
    ///   · WlanQueryInterface(wlan_intf_opcode_current_connection) → WLAN_CONNECTION_ATTRIBUTES：
    ///     isState(0x00) / wlanConnectionMode(0x04) / strProfileName[256] WCHAR(0x08..0x207) /
    ///     WLAN_ASSOCIATION_ATTRIBUTES(0x208)：dot11Ssid(DOT11_SSID: ULONG len + UCHAR[32])、
    ///     dot11BssType、dot11Bssid[6]、dot11PhyType、uDot11PhyIndex、wlanSignalQuality(0x240)、
    ///     ulRxRate(0x244 kbps)、ulTxRate(0x248 kbps)；之后 WLAN_SECURITY_ATTRIBUTES。
    ///   · WlanGetNetworkBssList(NULL SSID → 返回全部缓存 BSS；pDot11Ssid 为 NULL 时 BssType 参数被忽略) →
    ///     WLAN_BSS_LIST{ dwTotalSize(0x00), dwNumberOfItems(0x04), wlanBssEntries[0]@0x08 }；
    ///     WLAN_BSS_ENTRY(360 字节)：dot11Ssid@0、uPhyId、dot11Bssid@0x28、…、
    ///     ulChCenterFrequency(kHz)@0x5C、wlanRateSet@0x60(256B)、ulIeOffset@0x160、ulIeSize@0x164
    ///     （ulIeOffset 相对于本 entry 起点；ieSize 上限 2324）。
    ///   · 文档要求：ulIeOffset/ulIeSize 只用于确定 blob 大小，blob 内容不可信 → 解析全程做边界检查；
    ///     返回缓冲必须 WlanFreeMemory 释放；WlanGetNetworkBssList 可能返回 ERROR_SUCCESS 且 0 条目。
    /// 所有结构用原始偏移读取（与上游 SrumInterop 同做法），偏移常量集中在下方。
    /// </summary>
    internal static class WlanInterop
    {
        internal const uint ERROR_SUCCESS = 0;
        /// <summary>客户端版本 2 = Vista 及以后语义（当前 Windows 唯一可用版本）。</summary>
        internal const uint ClientVersion = 2;

        // ---------- P/Invoke ----------
        [DllImport("wlanapi.dll")]
        internal static extern uint WlanOpenHandle(
            uint dwClientVersion, IntPtr pReserved,
            out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

        [DllImport("wlanapi.dll")]
        internal static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanEnumInterfaces(
            IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanQueryInterface(
            IntPtr hClientHandle, ref Guid pInterfaceGuid, uint OpCode, IntPtr pReserved,
            out uint pdwDataSize, out IntPtr ppData, IntPtr pWlanOpcodeValueType);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanGetNetworkBssList(
            IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pDot11Ssid,
            int dot11BssType, [MarshalAs(UnmanagedType.Bool)] bool bSecurityEnabled,
            IntPtr pReserved, out IntPtr ppWlanBssList);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr pMemory);

        // ---------- 常量 ----------
        private const uint OpcodeCurrentConnection = 7;
        // DOT11_BSS_TYPE：infrastructure=1 / independent=2 / any=3（无 0）。
        // pDot11Ssid 为 NULL 时文档说 BssType 被忽略；传 3 仍符合枚举。
        private const int Dot11BssTypeAny = 3;
        private const int WlanInterfaceStateConnected = 1;
        private const int ErrorNotFound = 1168;

        // ---------- WLAN_INTERFACE_INFO_LIST / WLAN_INTERFACE_INFO ----------
        private const int Off_List_Count = 0x00;                 // DWORD dwNumberOfItems
        private const int Off_List_FirstItem = 0x08;             // dwIndex(4) 之后
        // WLAN_INTERFACE_INFO：GUID(16) + WCHAR desc[256](512) + state(4) = 532
        private const int InterfaceInfo_Size = 532;
        private const int MaxInterfaces = 64;

        // ---------- WLAN_CONNECTION_ATTRIBUTES ----------
        private const int Off_IsState = 0x00;
        private const int Off_SsidLength = 0x208;
        private const int Off_Ssid = 0x20C;
        private const int Off_Bssid = 0x230;
        private const int Off_PhyType = 0x238;
        private const int Off_SignalQuality = 0x240;
        private const int Off_RxRateKbps = 0x244;
        private const int Off_TxRateKbps = 0x248;

        // ---------- WLAN_BSS_LIST / WLAN_BSS_ENTRY ----------
        private const int Off_BssList_TotalSize = 0x00;
        private const int Off_BssList_Count = 0x04;
        private const int Off_BssList_FirstEntry = 0x08;
        // WLAN_BSS_ENTRY = 360 字节（0x168）
        private const int BssEntry_Size = 360;
        private const int Off_BssEntry_Bssid = 0x28;
        private const int Off_BssEntry_CenterFreqKhz = 0x5C;
        private const int Off_BssEntry_IeOffset = 0x160;
        private const int Off_BssEntry_IeSize = 0x164;

        // 802.11 IE id
        private const byte IeId_HtOperation = 61;
        private const byte IeId_VhtOperation = 192;
        private const int MaxIeBlobBytes = 4096;   // 文档：ulIeSize 上限 2324；留余量

        internal sealed class WlanConnectionInfo
        {
            public string Ssid;             // UTF-8 解码（SSID 为不透明字节）；隐藏 SSID 时 null
            public int PhyType;             // DOT11_PHY_TYPE：7=n, 8=ac, 10=ax, 11=be
            public uint RxRateKbps;
            public uint TxRateKbps;
            public int SignalQuality;       // 0–100（wlanSignalQuality）
            public uint CenterFreqKhz;      // BSS 中心频率（kHz）→ 频段；0 = 未知
            public int ChannelWidthMHz;     // 20/40/80/160；0 = 未知
            public bool EightyPlusEighty;   // 80+80 MHz
        }

        /// <summary>最近一次查询的 Win32 错误码（0 = 成功）。诊断 SSID 为空时先看它。</summary>
        internal static uint LastErrorCode { get; private set; }

        /// <summary>
        /// 查询指定 GUID 的 Wi-Fi 接口实时连接信息（GUID 来自 NetworkInterface.Id）。
        /// 无匹配接口且枚举到唯一接口时回退到该接口（兼容 GUID 别名差异）。
        /// 返回缓冲全部用 WlanFreeMemory 释放，不缓存。
        /// </summary>
        internal static bool TryQueryConnection(IntPtr client, Guid interfaceGuid, out WlanConnectionInfo info)
        {
            info = null;
            uint rc = WlanEnumInterfaces(client, IntPtr.Zero, out IntPtr pList);
            if (rc != ERROR_SUCCESS || pList == IntPtr.Zero)
            {
                LastErrorCode = rc;
                return false;
            }
            try
            {
                int count = Marshal.ReadInt32(pList, Off_List_Count);
                if (count <= 0 || count > MaxInterfaces)
                {
                    LastErrorCode = ErrorNotFound;
                    return false;
                }

                IntPtr match = IntPtr.Zero;
                for (int i = 0; i < count; i++)
                {
                    IntPtr pItem = IntPtr.Add(pList, Off_List_FirstItem + i * InterfaceInfo_Size);
                    var guid = (Guid)Marshal.PtrToStructure(pItem, typeof(Guid));
                    if (guid == interfaceGuid) { match = pItem; break; }
                    if (count == 1) match = pItem;   // 单接口回退
                }
                if (match == IntPtr.Zero)
                {
                    LastErrorCode = ErrorNotFound;
                    return false;
                }
                var ifGuid = (Guid)Marshal.PtrToStructure(match, typeof(Guid));
                return QueryCurrentConnection(client, ifGuid, out info);
            }
            finally
            {
                WlanFreeMemory(pList);
            }
        }

        private static bool QueryCurrentConnection(IntPtr client, Guid ifGuid, out WlanConnectionInfo info)
        {
            info = null;
            var bssid = new byte[6];
            uint rc = WlanQueryInterface(client, ref ifGuid, OpcodeCurrentConnection, IntPtr.Zero,
                                         out _, out IntPtr pData, IntPtr.Zero);
            // 位置服务关闭时返回 5（拒绝访问）；接口未连接时 rc==0 但 isState != connected。
            LastErrorCode = rc;
            if (rc != ERROR_SUCCESS || pData == IntPtr.Zero) return false;
            try
            {
                if (Marshal.ReadInt32(pData, Off_IsState) != WlanInterfaceStateConnected) return false;

                int ssidLen = Marshal.ReadInt32(pData, Off_SsidLength);
                if (ssidLen < 0 || ssidLen > 32) ssidLen = 0;
                var ssidBytes = new byte[ssidLen];
                if (ssidLen > 0) Marshal.Copy(IntPtr.Add(pData, Off_Ssid), ssidBytes, 0, ssidLen);
                Marshal.Copy(IntPtr.Add(pData, Off_Bssid), bssid, 0, 6);

                info = new WlanConnectionInfo
                {
                    Ssid = ssidLen > 0 ? Encoding.UTF8.GetString(ssidBytes) : null,
                    PhyType = Marshal.ReadInt32(pData, Off_PhyType),
                    RxRateKbps = (uint)Marshal.ReadInt32(pData, Off_RxRateKbps),
                    SignalQuality = Marshal.ReadInt32(pData, Off_SignalQuality),
                    TxRateKbps = (uint)Marshal.ReadInt32(pData, Off_TxRateKbps),
                };
            }
            finally
            {
                WlanFreeMemory(pData);
            }

            FillBandAndWidth(client, ifGuid, bssid, info);
            return true;
        }

        // 从驱动缓存的 BSS 列表（不触发新扫描）找当前 BSSID 的条目 → 中心频率 + IE 解析出信道宽度。
        // 失败静默（缓存可能滞后于漫游，找不到就留空）。
        private static void FillBandAndWidth(IntPtr client, Guid ifGuid, byte[] bssid, WlanConnectionInfo info)
        {
            if (WlanGetNetworkBssList(client, ref ifGuid, IntPtr.Zero, Dot11BssTypeAny, false,
                                      IntPtr.Zero, out IntPtr pList) != ERROR_SUCCESS
                || pList == IntPtr.Zero)
                return;
            try
            {
                int totalSize = Marshal.ReadInt32(pList, Off_BssList_TotalSize);
                int count = Marshal.ReadInt32(pList, Off_BssList_Count);
                if (count <= 0 || totalSize <= Off_BssList_FirstEntry) return;

                for (int i = 0; i < count; i++)
                {
                    int entryOffset = Off_BssList_FirstEntry + i * BssEntry_Size;
                    if (entryOffset + BssEntry_Size > totalSize) break;
                    IntPtr pEntry = IntPtr.Add(pList, entryOffset);
                    if (!BssidEquals(pEntry, bssid)) continue;

                    info.CenterFreqKhz = (uint)Marshal.ReadInt32(pEntry, Off_BssEntry_CenterFreqKhz);
                    int ieOffset = Marshal.ReadInt32(pEntry, Off_BssEntry_IeOffset);
                    int ieSize = Marshal.ReadInt32(pEntry, Off_BssEntry_IeSize);
                    if (ieOffset >= BssEntry_Size && ieSize > 0 && ieSize <= MaxIeBlobBytes
                        && entryOffset + ieOffset + ieSize <= totalSize)
                    {
                        var ies = new byte[ieSize];
                        Marshal.Copy(IntPtr.Add(pEntry, ieOffset), ies, 0, ieSize);
                        ParseChannelWidth(ies, info);
                    }
                    return;   // 找到当前 BSSID 就结束
                }
            }
            finally
            {
                WlanFreeMemory(pList);
            }
        }

        private static bool BssidEquals(IntPtr pEntry, byte[] bssid)
        {
            for (int j = 0; j < 6; j++)
            {
                if (Marshal.ReadByte(pEntry, Off_BssEntry_Bssid + j) != bssid[j]) return false;
            }
            return true;
        }

        // 从 beacon IE 解析信道宽度：VHT Operation(192，5GHz 802.11ax 也带) 优先；HT Operation(61) 给 20/40。
        // 6 GHz 的宽度在 HE Operation 的 6GHz Operation Information 里，刻意不解析（频段仍显示）。
        private static void ParseChannelWidth(byte[] ies, WlanConnectionInfo info)
        {
            int htWidth = 0;
            int i = 0;
            while (i + 2 <= ies.Length)
            {
                byte id = ies[i];
                int len = ies[i + 1];
                if (i + 2 + len > ies.Length) break;   // 截断 blob：保留已有结果
                if (id == IeId_VhtOperation && len >= 3)
                {
                    switch (ies[i + 2])   // VHT channel width: 0=20/40, 1=80, 2=160, 3=80+80
                    {
                        case 1: info.ChannelWidthMHz = 80; return;
                        case 2: info.ChannelWidthMHz = 160; return;
                        case 3: info.ChannelWidthMHz = 80; info.EightyPlusEighty = true; return;
                    }
                }
                else if (id == IeId_HtOperation && len >= 2)
                {
                    // Secondary Channel Offset（byte 1 的 bits 0–1）：非 0 → 40 MHz
                    htWidth = (ies[i + 3] & 0x03) != 0 ? 40 : 20;
                }
                i += 2 + len;
            }
            if (info.ChannelWidthMHz == 0) info.ChannelWidthMHz = htWidth;
        }
    }
}
