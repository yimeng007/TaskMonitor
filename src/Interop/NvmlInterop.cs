// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Text;

namespace task_monitor
{
    /// <summary>NVML 枚举到的一块 NVIDIA 设备（nvml.dll 的设备索引是 NVML 自身枚举顺序）。</summary>
    internal sealed class NvmlDevice
    {
        public int Index;       // nvmlDeviceGetHandleByIndex_v2 的索引
        public string Name;     // nvmlDeviceGetName（与 DXCore DriverDescription 通常同名）
        public IntPtr Handle;
    }

    /// <summary>
    /// NVML（NVIDIA Management Library）最小封装：读 **功耗 / 风扇转速 / 显存活动 / 温度**。
    ///
    /// 为什么用 NVML：DXCore / PDH 都不提供功耗，而 nvml.dll 随 N 卡驱动装在 System32，
    /// 不需要随程序打包。取不到就返回 false —— 详情页显示 "--"，对 A 卡 / 核显 / 未装驱动的
    /// 机器完全无害（加载失败只发生一次，60 秒后再试）。
    ///
    /// 多卡：NVML 按**自己的设备索引**枚举，旧实现只取第一块 N 卡并把读数挂给
    /// 第一块 N 卡——第二块 N 卡在 DXCore 温度不支持时也会显示第一卡的 NVML 温度，功耗/风扇/
    /// 显存活动更是只有一块卡有。现在一次枚举全部 NVIDIA 设备（名字 + 句柄），由
    /// <see cref="GpuSampler"/> 按适配器名匹配（同名/不同名按 NVIDIA 适配器顺序兜底），
    /// 每块卡只读自己的 NVML 设备。
    /// </summary>
    internal static partial class NvmlInterop
    {
        private const int NvmlDeviceNameMax = 128;   // 文档上限 96 字符（含 NUL），留余量
        private const int MaxNvmlDevices = 64;       // 防御异常驱动返回超大数量
        private const int MaxFansPerCard = 16;       // 防御异常风扇数；正常 1–4 个

        private static bool _inited;
        private static bool _announced;
        private static DateTime _retryAfterUtc = DateTime.MinValue;
        private static List<NvmlDevice> _devices = new List<NvmlDevice>();

        /// <summary>
        /// 枚举 NVML 设备（惰性初始化；失败后 60 秒内不再重试）。返回 false 表示 NVML 不可用
        /// 或没有 NVIDIA 设备；devices 永远非 null。每 30 拍随适配器重枚举调用一次，可发现
        /// 设备数变化（热插拔/驱动重启）。
        /// </summary>
        public static bool TryGetDevices(out IReadOnlyList<NvmlDevice> devices)
        {
            devices = Array.Empty<NvmlDevice>();
            if (!EnsureInitialized()) return false;
            RefreshDevices();
            devices = _devices;
            return _devices.Count > 0;
        }

        private static bool EnsureInitialized()
        {
            if (_inited) return true;
            if (DateTime.UtcNow < _retryAfterUtc) return false;
            try
            {
                int rc = nvmlInit_v2();
                if (rc != NvmlSuccess)
                {
                    Fail($"nvmlInit_v2 rc={rc}");
                    return false;
                }
                _inited = true;
                return true;
            }
            catch (DllNotFoundException)
            {
                Fail("无 N 卡驱动（找不到 nvml.dll）");
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                Fail("老驱动缺 nvmlInit_v2 入口");
                return false;
            }
            catch (Exception ex)
            {
                Fail(ex.GetType().Name);
                return false;
            }
        }

        private static void RefreshDevices()
        {
            var list = new List<NvmlDevice>();
            try
            {
                if (nvmlDeviceGetCount_v2(out uint count) == NvmlSuccess && count > 0)
                {
                    int n = (int)Math.Min(count, (uint)MaxNvmlDevices);
                    for (int i = 0; i < n; i++)
                    {
                        if (nvmlDeviceGetHandleByIndex_v2((uint)i, out IntPtr dev) != NvmlSuccess ||
                            dev == IntPtr.Zero) continue;
                        string name = ReadName(dev);
                        // 只要真 N 卡（有些机器 nvml 能初始化但枚举出的是奇怪设备）
                        if (string.IsNullOrEmpty(name) ||
                            name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        list.Add(new NvmlDevice { Index = i, Name = name, Handle = dev });
                    }
                }
            }
            catch (EntryPointNotFoundException)
            {
                // 非常老的 nvml.dll 没有 v2 入口；按不可用处理，60 秒后再试（避免每拍抛异常）
                _inited = false;
                Fail("老驱动缺 v2 入口");
            }
            catch (Exception ex)
            {
                Fail(ex.GetType().Name);
            }
            _devices = list;
            if (!_announced && list.Count > 0)
            {
                _announced = true;
                var names = new StringBuilder();
                foreach (var d in list)
                {
                    if (names.Length > 0) names.Append("；");
                    names.Append(d.Name).Append(" [NVML ").Append(d.Index).Append(']');
                }
                Logger.Info($"NVML 可用：{list.Count} 块 NVIDIA 设备（{names}）");
            }
        }

        private static string ReadName(IntPtr device)
        {
            var buf = new byte[NvmlDeviceNameMax];
            if (nvmlDeviceGetName(device, buf, (uint)buf.Length) != NvmlSuccess) return null;
            int len = Array.IndexOf(buf, (byte)0);
            if (len < 0) len = buf.Length;
            return Encoding.ASCII.GetString(buf, 0, len).Trim();
        }

        private static bool TryFind(int nvmlIndex, out NvmlDevice device)
        {
            var list = _devices;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Index != nvmlIndex) continue;
                device = list[i];
                return true;
            }
            device = null;
            return false;
        }

        private static void Fail(string why)
        {
            _retryAfterUtc = DateTime.UtcNow.AddSeconds(60);
            Logger.WarnOnce("nvml-unavailable", "NVML 不可用（" + why + "）——功耗/风扇/显存活动读数显示为 --");
        }

        /// <summary>读指定 NVML 设备的功耗（瓦）。读不到返回 false，watts 无意义。</summary>
        public static bool TryReadPower(int nvmlIndex, out double watts)
        {
            watts = 0;
            if (!TryFind(nvmlIndex, out var d)) return false;
            try
            {
                // NVML 返回毫瓦；失败码（无权限 / 不支持）直接当读不到
                if (nvmlDeviceGetPowerUsage(d.Handle, out uint mw) != NvmlSuccess) return false;
                if (mw == 0 || mw == uint.MaxValue) return false;
                watts = mw / 1000.0;
                return true;
            }
            catch { return false; }
        }

        /// <summary>风扇目标转速百分比（%）。没有风扇的卡返回 false；0% 是合法值（停转）。</summary>
        public static bool TryReadFanPercent(int nvmlIndex, out double percent)
        {
            percent = 0;
            if (!TryFind(nvmlIndex, out var d)) return false;
            try
            {
                // 官方推荐多风扇卡用 v2 按 fan 索引逐个读（目标转速百分比，各风扇可能不同，取最大）。
                // v2/NumFans 是较新的导出：老 nvml.dll 缺导出会抛 EntryPointNotFoundException，
                // 必须单独吞掉再退回 v1 —— 否则一次缺失会把整个 NVML（功耗/温度/显存活动）禁用。
                try
                {
                    if (nvmlDeviceGetNumFans(d.Handle, out uint fanCount) == NvmlSuccess && fanCount > 0)
                    {
                        uint n = Math.Min(fanCount, (uint)MaxFansPerCard);
                        uint best = 0;
                        bool any = false;
                        for (uint i = 0; i < n; i++)
                        {
                            if (nvmlDeviceGetFanSpeed_v2(d.Handle, i, out uint f) != NvmlSuccess) continue;
                            if (f == uint.MaxValue) continue;
                            if (!any || f > best) best = f;
                            any = true;
                        }
                        if (any)
                        {
                            percent = best;
                            return true;
                        }
                    }
                }
                catch (EntryPointNotFoundException)
                {
                    // 老驱动只有 v1：落到下面
                }

                if (nvmlDeviceGetFanSpeed(d.Handle, out uint p) != NvmlSuccess) return false;
                if (p == uint.MaxValue) return false;
                percent = p;
                return true;
            }
            catch { return false; }
        }

        /// <summary>NVML 显存活动百分比（采样周期内显存被读/写的时间占比，不是带宽）。读不到返回 false。</summary>
        public static bool TryReadMemoryActivity(int nvmlIndex, out double percent)
        {
            percent = 0;
            if (!TryFind(nvmlIndex, out var d)) return false;
            try
            {
                if (nvmlDeviceGetUtilizationRates(d.Handle, out var u) != NvmlSuccess) return false;
                if (u.Memory > 100) return false;
                percent = u.Memory;
                return true;
            }
            catch { return false; }
        }

        /// <summary>读 GPU 核心温度（°C）。DXCore 不支持时用它兜底（老卡 Maxwell/Kepler）。</summary>
        public static bool TryReadTemperature(int nvmlIndex, out double celsius)
        {
            celsius = double.NaN;
            if (!TryFind(nvmlIndex, out var d)) return false;
            try
            {
                if (nvmlDeviceGetTemperature(d.Handle, NvmlTemperatureGpu, out uint c) != NvmlSuccess) return false;
                if (c == 0 || c > 150) return false;
                celsius = c;
                return true;
            }
            catch { return false; }
        }

        /// <summary>退出清理：与 nvmlInit_v2 成对调用 nvmlShutdown（官方引用计数语义）。</summary>
        public static void Shutdown()
        {
            if (_inited)
            {
                try { nvmlShutdown(); } catch { /* 退出清理，失败无副作用 */ }
                _inited = false;
            }
            _devices = new List<NvmlDevice>();
            _announced = false;
        }
    }
}
