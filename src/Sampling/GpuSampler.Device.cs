// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace task_monitor
{
    /// <summary>
    /// GpuSampler · 适配器枚举与 NVML 设备匹配（partial）。
    ///
    /// DXCore 枚举口径（微软官方文档）：
    ///   · CreateAdapterList 依次用 Win11 的 GPU 硬件属性 + D3D12/D3D11 GRAPHICS +
    ///     D3D12 CORE_COMPUTE 运行期属性（Win10 的 dxcore 只匹配运行期属性），按
    ///     (InstanceLuid, physicalIndex) 去重；IsHardware=false 的软件适配器排除。
    ///   · 适配器从列表取 BASE IDXCoreAdapter（Win10 没有 IDXCoreAdapter1），引擎数量/名称
    ///     在 IDXCoreAdapter1 存在时通过 GetPropertyWithInput 读取，否则探测运行时间状态或
    ///     等 PDH 引擎映射回填。
    ///   · 厂商标识用 HardwareIDParts.vendorID（NVIDIA=0x10DE，按实际属性大小读取）判断，
    ///     名称仅作兜底；NVML 设备按名称匹配，同名/无法匹配时按 NVIDIA 适配器顺序兜底。
    /// </summary>
    internal sealed partial class GpuSampler
    {
        private const uint NvidiaVendorId = 0x10DE;

        private void Reenumerate()
        {
            try
            {
                DxCoreInterop.EnsureComApartment();
                if (_factory == null)
                {
                    var iid = DxCoreInterop.IID_IDXCoreAdapterFactory;
                    int hr = DxCoreInterop.DXCoreCreateAdapterFactory(ref iid, out _factory);
                    if (hr < 0 || _factory == null)
                    {
                        _dxcoreUnavailable = true;
                        Logger.Warn($"DXCoreCreateAdapterFactory 失败 hr=0x{hr:X8}——GPU 适配器级指标不可用，覆盖层显示 --");
                        return;
                    }
                }

                var seen = new HashSet<(long, int)>();
                // Four passes, deduped by LUID: the hardware-type GPU attribute matches
                // on Win11 only (Win10's CreateAdapterList returns an empty list for it),
                // so the D3D runtime attributes are what finds GPUs on Win10 — e.g. a
                // VMware SVGA 3D carries D3D12_GRAPHICS/CORE_COMPUTE but not HW-type GPU.
                EnumerateList(DxCoreInterop.AttributeGpu, seen);
                EnumerateList(DxCoreInterop.AttributeD3D12Graphics, seen);
                EnumerateList(DxCoreInterop.AttributeD3D11Graphics, seen);
                EnumerateList(DxCoreInterop.AttributeD3D12CoreCompute, seen);

                // Drop adapters that vanished since the last enumeration.
                var gone = new List<(long, int)>();
                foreach (var key in _adapters.Keys)
                    if (!seen.Contains(key)) gone.Add(key);
                foreach (var key in gone) RemoveAdapter(key);

                // (Re)number the tabs in a stable order — Task Manager's "GPU 0", "GPU 1".
                var orderedKeys = new List<(long luid, int phys)>(_adapters.Keys);
                orderedKeys.Sort();
                var ordered = new List<AdapterEntry>(orderedKeys.Count);
                for (int i = 0; i < orderedKeys.Count; i++)
                {
                    var entry = _adapters[orderedKeys[i]];
                    entry.SortOrder = i;
                    entry.Info.TabTitle = $"GPU {i}";
                    entry.Info.Index = i;   // the 显示方式 "特定 GPU" setting picks by this number
                    ordered.Add(entry);
                }

                AssignNvmlDevices(ordered);

                // Whether ProcessGpuSampler must build its per-(adapter, engine) PDH map:
                // an adapter without the running-time state draws utilization from it,
                // and one enumerated without IDXCoreAdapter1 (Win10) takes engine names
                // from it. Recomputed here (not per tick) — the need only changes with
                // the adapter set.
                bool need = false;
                foreach (var e in _adapters.Values)
                    if (!e.EngineTimeSupported || e.Engines.Exists(en => en.NameIsFallback)) { need = true; break; }
                NeedsPdhEngineData = need;
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                _dxcoreUnavailable = true;   // pre-Win10-2004 — no dxcore.dll at all
                Logger.Warn("dxcore.dll 或其导出缺失（1903 之前的 Windows）——GPU 指标降级为 --", ex);
            }
            catch (Exception ex)
            {
                // Any COM failure here: keep the current adapter set and retry next cycle.
                Logger.WarnOnce("dxcore-enum", "DXCore 适配器枚举失败（保留现有适配器集，下周期重试）", ex);
            }
        }

        // 按卡匹配 NVML 设备：先按归一化名称精确匹配（每块设备只用一次），
        // 剩下的按 NVIDIA 适配器顺序占用剩余 NVML 设备。映射失败（-1）时对应指标显示 "--"。
        private void AssignNvmlDevices(List<AdapterEntry> ordered)
        {
            foreach (var e in ordered) e.NvmlIndex = -1;
            var nvAdapters = new List<AdapterEntry>();
            foreach (var e in ordered)
                if (e.IsNvidia) nvAdapters.Add(e);
            if (nvAdapters.Count == 0) return;
            if (!NvmlInterop.TryGetDevices(out var devices) || devices.Count == 0) return;

            var used = new HashSet<int>();
            foreach (var e in nvAdapters)
            {
                string want = NormalizeDeviceName(e.Info.Name);
                if (want.Length == 0) continue;
                foreach (var d in devices)
                {
                    if (used.Contains(d.Index)) continue;
                    if (NormalizeDeviceName(d.Name) != want) continue;
                    e.NvmlIndex = d.Index;
                    used.Add(d.Index);
                    break;
                }
            }

            var remaining = new List<NvmlDevice>();
            foreach (var d in devices)
                if (!used.Contains(d.Index)) remaining.Add(d);
            int next = 0;
            foreach (var e in nvAdapters)
            {
                if (e.NvmlIndex >= 0) continue;
                if (next >= remaining.Count) break;
                e.NvmlIndex = remaining[next++].Index;
            }
        }

        private static string NormalizeDeviceName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            bool pendingSpace = false;
            foreach (char c in s.Trim())
            {
                if (char.IsWhiteSpace(c)) { pendingSpace = sb.Length > 0; continue; }
                if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        private void EnumerateList(Guid attribute, HashSet<(long, int)> seen)
        {
            var listIid = DxCoreInterop.IID_IDXCoreAdapterList;
            // CreateAdapterList takes a raw const GUID* — hand it a buffer holding the
            // attribute bytes (array marshaling would pass metadata, not the GUID).
            byte[] guidBytes = attribute.ToByteArray();
            IntPtr attrBuf = Marshal.AllocHGlobal(16);
            IDXCoreAdapterList list = null;
            try
            {
                Marshal.Copy(guidBytes, 0, attrBuf, 16);
                int hrList = _factory.CreateAdapterList(1, attrBuf, ref listIid, out list);
                if (hrList < 0 || list == null) return;

                uint count = list.GetAdapterCount();
                for (uint i = 0; i < count; i++)
                {
                    // Always fetch the BASE IDXCoreAdapter: Win10's dxcore.dll does not
                    // implement IDXCoreAdapter1 (QI → E_NOINTERFACE — fetching it directly
                    // here found zero adapters on every Win10 machine). GetPropertyWithInput
                    // (engine count/names) is QI'd separately in CreateEntry where present.
                    var adapterIid = DxCoreInterop.IID_IDXCoreAdapter;
                    IDXCoreAdapter probe = null;
                    try
                    {
                        int hr = list.GetAdapter(i, ref adapterIid, out probe);
                        if (hr < 0 || probe == null) continue;
                        if (!probe.IsValid() || !GetByteProperty(probe, DXCoreAdapterProperty.IsHardware))
                            continue;   // software device (Basic Render) — Taskmgr filters it too

                        long luid = GetInt64Property(probe, DXCoreAdapterProperty.InstanceLuid);
                        if (luid == 0) continue;   // LUID query failed — never dedupe onto key 0
                        int physicalCount = Math.Max(1, GetInt32Property(probe, DXCoreAdapterProperty.PhysicalAdapterCount));
                        for (int phys = 0; phys < physicalCount; phys++)
                        {
                            var key = (luid, phys);
                            seen.Add(key);
                            if (_adapters.ContainsKey(key)) continue;   // already tracked — keep RCW + baselines

                            // Every entry owns its OWN RCW (one fresh GetAdapter reference) so
                            // RemoveAdapter can release it independently — matters for LDA
                            // devices where several entries share one underlying adapter.
                            IDXCoreAdapter owned = null;
                            hr = list.GetAdapter(i, ref adapterIid, out owned);
                            if (hr < 0 || owned == null) continue;
                            try
                            {
                                _adapters[key] = CreateEntry(owned, luid, phys);
                                owned = null;   // ownership moved to the entry
                            }
                            finally { if (owned != null) Marshal.ReleaseComObject(owned); }
                        }
                    }
                    finally
                    {
                        if (probe != null) Marshal.ReleaseComObject(probe);
                    }
                }
            }
            finally
            {
                if (list != null) Marshal.ReleaseComObject(list);
                Marshal.FreeHGlobal(attrBuf);
            }
        }

        private AdapterEntry CreateEntry(IDXCoreAdapter adapter, long luid, int phys)
        {
            string name = GetStringProperty(adapter, DXCoreAdapterProperty.DriverDescription);
            if (string.IsNullOrEmpty(name)) name = $"GPU (LUID {luid:X})";

            uint vendorId = GetVendorId(adapter);
            bool isNvidia = vendorId == NvidiaVendorId ||
                            (name != null && name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0);

            long dedicated = GetInt64Property(adapter, DXCoreAdapterProperty.DedicatedAdapterMemory);
            long dedicatedSystem = GetInt64Property(adapter, DXCoreAdapterProperty.DedicatedSystemMemory);
            long shared = GetInt64Property(adapter, DXCoreAdapterProperty.SharedSystemMemory);
            long cap = ApplyTaskmgrCapRounding(dedicated + dedicatedSystem);

            var entry = new AdapterEntry
            {
                Adapter = adapter,
                Luid = luid,
                Info = new GpuInfo(name, Math.Max(0, shared)),
                PhysicalIndex = phys,
                EngineTimeSupported = adapter.IsQueryStateSupported(DXCoreAdapterState.AdapterEngineRunningTimeMicroseconds),
                MemoryUsageSupported = adapter.IsQueryStateSupported(DXCoreAdapterState.AdapterMemoryUsageBytes),
                MemoryBudgetSupported = adapter.IsQueryStateSupported(DXCoreAdapterState.AdapterMemoryBudget),
                TemperatureSupported = adapter.IsQueryStateSupported(DXCoreAdapterState.AdapterTemperatureCelsius),
                IsIntegrated = GetByteProperty(adapter, DXCoreAdapterProperty.IsIntegrated),
                IsNvidia = isNvidia,
                DedicatedCapBytes = cap,
            };

            // Engine count + names: GetPropertyWithInput lives on IDXCoreAdapter1, which
            // Win10's dxcore.dll doesn't implement — null there (the `as` QI fails with
            // E_NOINTERFACE; same RCW, released with the entry, never separately).
            // Without it, count engines by probing the running-time state (indices are
            // contiguous from 0) and let the PDH map backfill real names at sample time.
            // If even that state is unsupported (e.g. VMware SVGA 3D), the engines show
            // up via the PDH map once sampling starts.
            var adapter1 = adapter as IDXCoreAdapter1;
            if (adapter1 != null)
            {
                int engineCount = Math.Min(MaxEnginesPerAdapter, GetEngineCount(adapter1, phys));
                for (int e = 0; e < engineCount; e++)
                    entry.Engines.Add(new EngineEntry { Name = GetEngineName(adapter1, phys, e) });
            }
            else if (entry.EngineTimeSupported)
            {
                for (int e = 0; e < MaxEnginesPerAdapter; e++)
                {
                    if (!QueryEngineRunningTime(adapter, phys, e, out _)) break;
                    entry.Engines.Add(new EngineEntry { Name = $"Engine {e}", NameIsFallback = true });
                }
            }
            // One line per adapter per process lifetime (enumeration only ADDs new keys) —
            // same discovery-log contract as DiskSampler's PhysicalDrive line; the source
            // note names the Win10 fallback in play so future log reads explain the data.
            string source = adapter1 != null ? "DXCore"
                : entry.EngineTimeSupported ? "DXCore（无 IDXCoreAdapter1，引擎名经 PDH 回填）"
                : "PDH 引擎映射（驱动不支持 DXCore 运行时间状态）";
            Logger.Info($"发现 GPU（{name}，引擎 {entry.Engines.Count} 个，利用率源 {source}）——纳入每 tick 采样");
            return entry;
        }

        private void RemoveAdapter((long, int) key)
        {
            if (!_adapters.TryGetValue(key, out var entry)) return;
            _adapters.Remove(key);
            if (entry.Adapter != null) Marshal.ReleaseComObject(entry.Adapter);
        }
    }
}
