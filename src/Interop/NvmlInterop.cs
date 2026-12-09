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
    /// NVML（NVIDIA Management Library）最小封装：读 **功耗 / 风扇转速 / 显存利用率 / 温度**。

    /// 为什么用 NVML：DXCore / PDH 都不提供功耗，而 nvml.dll 随 N 卡驱动装在
    /// System32，不需要随程序打包。取不到就返回 false —— 详情页显示 "--"，
    /// 对 A 卡 / 核显 / 未装驱动的机器完全无害（加载失败只发生一次）。
    /// </summary>
    internal static class NvmlInterop
    {
        private const string Dll = "nvml.dll";

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlInit_v2();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetCount_v2(out uint deviceCount);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint percent);

        // 40/50 系及多风扇卡常只支持 v2（v1 返回 NOT_SUPPORTED），所以两个都试
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetFanSpeed_v2(IntPtr device, uint fan, out uint percent);

        // 温度（老卡兜底，2026-11-24）：DXCore 的温度查询在 Maxwell/Kepler 上常不支持
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint tempC);

        // 风扇数量：多风扇卡要遍历取最大，只读 fan0 会低估
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetNumFans(IntPtr device, out uint numFans);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlUtilization
        {
            public uint Gpu;        // 0–100
            public uint Memory;     // 0–100，显存控制器占用（近似"显存带宽利用率"）
        }

        private static bool _probed;      // 只探测一次（DLL 缺失 / 初始化失败都算失败）
        private static bool _ready;
        private static IntPtr _device;

        /// <summary>读第一块 N 卡的功耗（瓦）。读不到返回 false，watts 无意义。</summary>
        public static bool TryReadPower(out double watts)
        {
            watts = 0;
            if (!EnsureReady()) return false;
            try
            {
                // NVML 返回毫瓦；失败码（无权限 / 不支持）直接当读不到
                if (nvmlDeviceGetPowerUsage(_device, out uint mw) != 0) return false;
                if (mw == 0 || mw == uint.MaxValue) return false;
                watts = mw / 1000.0;
                return true;
            }
            catch
            {
                _ready = false;
                return false;
            }
        }

        /// <summary>风扇转速百分比；没有风扇（笔记本/水冷/被动散热）返回 false。</summary>
        public static bool TryReadFanPercent(out double percent)
        {
            percent = 0;
            if (!EnsureReady()) return false;
            try
            {
                uint p = 0;
                bool ok = nvmlDeviceGetFanSpeed(_device, out p) == 0;

                // v1 在新卡上返回 NOT_SUPPORTED（多风扇）；老卡（Maxwell/Kepler）只有 v1。
                // 两条都试，v2 时遍历所有风扇取**最大值**（2026-11-24）
                if (!ok || p == 0)
                {
                    uint n = 1;
                    if (nvmlDeviceGetNumFans(_device, out n) != 0 || n == 0) n = 1;
                    uint best = 0; bool any = false;
                    for (uint i = 0; i < n; i++)
                    {
                        if (nvmlDeviceGetFanSpeed_v2(_device, i, out uint f) != 0) continue;
                        any = true;
                        if (f > best) best = f;
                    }
                    if (!any) return false;
                    p = best;
                }
                if (p == uint.MaxValue) return false;
                // 0 是合法值：零风扇停转/被动散热就是这么报的（2026-11-24 改）
                percent = p;
                return true;
            }
            catch { _ready = false; return false; }
        }

        /// <summary>显存控制器利用率百分比（近似显存带宽占用）；读不到返回 false。</summary>
        public static bool TryReadMemoryUtil(out double percent)
        {
            percent = 0;
            if (!EnsureReady()) return false;
            try
            {
                if (nvmlDeviceGetUtilizationRates(_device, out var u) != 0) return false;
                if (u.Memory > 100) return false;
                percent = u.Memory;
                return true;
            }
            catch { _ready = false; return false; }
        }
        /// <summary>读 GPU 温度（°C）。DXCore 不支持时用它兜底（老卡 Maxwell/Kepler）。</summary>
        public static bool TryReadTemperature(out double celsius)
        {
            celsius = double.NaN;
            if (!EnsureReady()) return false;
            try
            {
                if (nvmlDeviceGetTemperature(_device, 0, out uint c) != 0) return false;
                if (c == 0 || c > 150) return false;
                celsius = c;
                return true;
            }
            catch { _ready = false; return false; }
        }



        private static DateTime _retryAfter = DateTime.MinValue;

        /// <summary>标记"这次没成"：60 秒后允许重试，日志只提示一次（B15）。</summary>
        private static void Fail(string why)
        {
            _probed = false;
            _retryAfter = DateTime.UtcNow.AddSeconds(60);
            Logger.WarnOnce("nvml-unavailable", "NVML 不可用（" + why + "）——功耗/风扇读数显示为 --");
        }

        private static bool EnsureReady()
        {
            if (_probed) return _ready;
            if (DateTime.UtcNow < _retryAfter) return false;      // 失败后 60 秒内不再尝试
            _probed = true;
            try
            {
                if (nvmlInit_v2() != 0) { Fail("nvmlInit 失败"); return false; }
                if (nvmlDeviceGetCount_v2(out uint count) != 0 || count == 0) { Fail("枚举不到设备"); return false; }
                for (uint i = 0; i < count; i++)
                {
                    if (nvmlDeviceGetHandleByIndex_v2(i, out IntPtr dev) != 0 || dev == IntPtr.Zero) continue;
                    var sb = new StringBuilder(96);
                    if (nvmlDeviceGetName(dev, sb, 96) != 0) continue;
                    string name = sb.ToString();
                    // 只要真 N 卡（有些机器 nvml 能初始化但枚举出的是奇怪设备）
                    if (name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    _device = dev;
                    _ready = true;
                    return true;
                }
                Fail("未找到 NVIDIA 设备");
                return false;
            }
            catch (DllNotFoundException) { Fail("无 N 卡驱动"); return false; }
            catch (EntryPointNotFoundException) { Fail("老驱动缺 v2 入口"); return false; }
            catch (Exception ex) { Fail(ex.GetType().Name); return false; }
        }
    }
}
