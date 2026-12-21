// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;

namespace task_monitor
{
    /// <summary>
    /// NVML（NVIDIA Management Library，nvml.dll）P/Invoke 声明。
    ///
    /// 官方文档口径（docs.nvidia.com/deploy/nvml-api，2026-11-11 版）：
    ///   · nvmlInit_v2 / nvmlShutdown：引用计数配对——每次 init 成功必须对应一次 shutdown；
    ///     init 惰性初始化（不枚举设备），设备由 nvmlDeviceGetHandleByIndex_v2 获取。
    ///   · nvmlDeviceGetName：ASCII 字符串，最长 96 字符（含 NUL），不足返回 INSUFFICIENT_SIZE。
    ///   · nvmlDeviceGetPowerUsage：毫瓦（mW），含显存等关联电路；Ampere（除 GA100）及更新为
    ///     1 秒间隔平均功耗；仅支持电源管理的卡。
    ///   · nvmlDeviceGetTemperature：摄氏度；传感器枚举 NVML_TEMPERATURE_GPU = 0；
    ///     新版参考手册已标 Deprecated（建议 nvmlDeviceGetTemperatureV），但老驱动只有旧入口，
    ///     这里保留旧入口作兼容（本地 RTX 50 系列驱动验证可用）。
    ///   · nvmlDeviceGetFanSpeed：风扇目标转速百分比（可超过 100%）；仅带独立风扇的独显；
    ///     多风扇卡用 nvmlDeviceGetNumFans + nvmlDeviceGetFanSpeed_v2 按 fan 索引逐个读。
    ///   · nvmlDeviceGetUtilizationRates：nvmlUtilization_t { gpu, memory }；memory 是过去采样
    ///     周期内显存被读取或写入的时间百分比（不是带宽百分比）；采样周期 1s~1/6s。
    ///   · 返回码 nvmlReturn_t：0 = NVML_SUCCESS；非 0 一律当读不到（NOT_SUPPORTED 等属正常）。
    /// </summary>
    internal static partial class NvmlInterop
    {
        private const string Dll = "nvml.dll";
        private const int NvmlSuccess = 0;
        private const int NvmlTemperatureGpu = 0;

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlInit_v2();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlShutdown();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetCount_v2(out uint deviceCount);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint tempC);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint percent);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetFanSpeed_v2(IntPtr device, uint fan, out uint percent);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetNumFans(IntPtr device, out uint numFans);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlUtilization
        {
            public uint Gpu;        // 0–100：过去采样周期内有 kernel 在 GPU 上执行的时间占比
            public uint Memory;     // 0–100：过去采样周期内显存被读/写的时间占比（非带宽）
        }
    }
}
