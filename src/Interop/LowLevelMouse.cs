// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace task_monitor
{
    /// <summary>
    /// 全局鼠标按下监听（WH_MOUSE_LL），只用于"菜单弹出时点别处要收回"。
    ///
    /// 两个设计要点（都是踩出来的，2026-11-26）：
    /// 1. **钩子必须装在独立线程上**。低级钩子的回调由"安装它的线程"泵消息执行；
    ///    装在 UI 线程上时，UI 每忙一下，全系统的鼠标事件都要等我们 —— 表现为"鼠标卡几秒"。
    /// 2. **退出前必须卸载**。带着钩子进退出流程，UI 线程不再泵消息，Windows 会为每次
    ///    输入等钩子超时（默认 5 秒），同样表现为鼠标卡顿。
    /// </summary>
    internal static class LowLevelMouse
    {
        private const int WH_MOUSE_LL = 14;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_MBUTTONDOWN = 0x0207;
        private const uint WM_QUIT = 0x0012;

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        // 静态持有：委托被回收后钩子回调会崩
        private static HookProc _proc;
        private static IntPtr _hook = IntPtr.Zero;
        private static Thread _thread;
        private static uint _threadId;

        /// <summary>鼠标按下（屏幕坐标）。回调在钩子线程上触发，调用方需自行切回 UI 线程。</summary>
        public static event Action<int, int> ButtonDown;

        public static bool IsInstalled => _hook != IntPtr.Zero;

        /// <summary>新建一个自己泵消息的线程来装钩子（不占用 UI 线程）。</summary>
        public static bool Install()
        {
            if (_thread != null) return _hook != IntPtr.Zero;
            try
            {
                var ready = new ManualResetEventSlim(false);
                _thread = new Thread(() => HookThread(ready))
                {
                    IsBackground = true,
                    Name = "MouseHook",
                };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
                ready.Wait(500);
                return _hook != IntPtr.Zero;
            }
            catch (Exception ex)
            {
                Logger.Debug("低级鼠标钩子启动失败：" + ex.Message);
                _thread = null;
                return false;
            }
        }

        public static void Uninstall()
        {
            var thread = _thread;
            if (thread == null) return;
            try { if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { /* 退出清理，单步失败无副作用 */ }
            try { if (!thread.Join(200)) Logger.Debug("鼠标钩子线程未及时退出（后台线程，随进程结束）"); } catch { /* 退出清理，单步失败无副作用 */ }
            try { if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook); } catch { }   // 兜底
            _hook = IntPtr.Zero;
            _proc = null;
            _threadId = 0;
            _thread = null;
        }

        private static void HookThread(ManualResetEventSlim ready)
        {
            _threadId = GetCurrentThreadId();
            try
            {
                _proc = HookCallback;
                _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, IntPtr.Zero, 0);
                if (_hook == IntPtr.Zero)
                    Logger.Debug("低级鼠标钩子安装失败（菜单收回将退回 Deactivated 机制）");
            }
            catch (Exception ex)
            {
                Logger.Debug("低级鼠标钩子安装异常：" + ex.Message);
                _hook = IntPtr.Zero;
            }
            ready.Set();

            if (_hook == IntPtr.Zero) return;

            // 泵消息：钩子回调在本线程执行，UI 线程再忙也不影响系统输入
            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            if (_hook != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hook); } catch { /* 钩子可能已卸载 */ }
                _hook = IntPtr.Zero;
            }
        }

        private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = (int)wParam;
                if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN)
                {
                    try
                    {
                        var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                        ButtonDown?.Invoke(info.pt.X, info.pt.Y);
                    }
                    catch { /* 观感层的东西，绝不因为它影响输入 */ }
                }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }
    }
}
