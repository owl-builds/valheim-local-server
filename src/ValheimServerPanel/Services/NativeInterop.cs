using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Win32 P/Invoke: оформление безрамного окна DWM (Windows 11), корректный Maximized (WM_GETMINMAXINFO),
    /// запуск скрытой консоли и штатная посылка CTRL_C_EVENT.
    /// </summary>
    public static class NativeInterop
    {
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWA_CAPTION_COLOR = 35;
        private const int DWMWCP_ROUND = 2;

        private const int WM_GETMINMAXINFO = 0x0024;
        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        private const uint CREATE_NEW_CONSOLE = 0x00000010;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const int STARTF_USESHOWWINDOW = 0x00000001;
        private const short SW_HIDE = 0;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        /// <summary>
        /// Применяет DWM-атрибуты стиля Nordic Obsidian: тёмная тема, цвет рамки #1F242D и скруглённые углы Win11.
        /// </summary>
        public static void ApplyObsidianWindowChrome(Window window, bool applyRoundedCorners = true)
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;

                int dark = 1;
                if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref dark, sizeof(int));
                }

                // Windows 11: цвет заголовка #0D1015 (COLORREF 0x00BBGGRR = 0x0015100D) и рамки #1F242D (0x002D241F)
                int captionColor = 0x0015100D;
                int borderColor = 0x002D241F;
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

                if (applyRoundedCorners)
                {
                    int corner = DWMWCP_ROUND;
                    DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
                }
            }
            catch { }
        }

        /// <summary>
        /// Подключает Win32-хук WM_GETMINMAXINFO, чтобы безрамное окно (WindowStyle=None) при Maximized
        /// точно ложилось в рабочую область монитора без выхода за края экрана и перекрытия панели задач.
        /// </summary>
        public static void AttachMaximizeWorkAreaFix(Window window)
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;

                var source = HwndSource.FromHwnd(hwnd);
                source?.AddHook(WndProcMaximizeFix);
            }
            catch { }
        }

        private static IntPtr WndProcMaximizeFix(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                try
                {
                    var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                    IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                    if (monitor != IntPtr.Zero)
                    {
                        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                        if (GetMonitorInfo(monitor, ref mi))
                        {
                            RECT rcWork = mi.rcWork;
                            RECT rcMonitor = mi.rcMonitor;
                            mmi.ptMaxPosition.X = Math.Abs(rcWork.Left - rcMonitor.Left);
                            mmi.ptMaxPosition.Y = Math.Abs(rcWork.Top - rcMonitor.Top);
                            mmi.ptMaxSize.X = Math.Abs(rcWork.Right - rcWork.Left);
                            mmi.ptMaxSize.Y = Math.Abs(rcWork.Bottom - rcWork.Top);
                            Marshal.StructureToPtr(mmi, lParam, true);
                        }
                    }
                }
                catch { }
            }
            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        private delegate bool ConsoleCtrlDelegate(uint ctrlType);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate? handlerRoutine, bool add);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

        /// <summary>
        /// Запускает valheim_server.exe в собственной скрытой консоли, чтобы позже можно было послать CTRL_C_EVENT.
        /// </summary>
        public static int StartHiddenConsoleProcess(string exePath, string arguments, string workingDir, IDictionary<string, string>? extraEnv = null)
        {
            var cmdLine = new StringBuilder();
            cmdLine.Append('"').Append(exePath).Append('"');
            if (!string.IsNullOrWhiteSpace(arguments))
            {
                cmdLine.Append(' ').Append(arguments);
            }

            var envMap = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
            {
                string k = de.Key?.ToString() ?? "";
                if (!string.IsNullOrEmpty(k))
                    envMap[k] = de.Value?.ToString() ?? "";
            }
            if (extraEnv != null)
            {
                foreach (var kv in extraEnv)
                    envMap[kv.Key] = kv.Value;
            }

            var envBlock = new StringBuilder();
            foreach (var kv in envMap)
            {
                envBlock.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
            }
            envBlock.Append('\0');

            IntPtr envPtr = Marshal.StringToHGlobalUni(envBlock.ToString());
            try
            {
                var si = new STARTUPINFO
                {
                    cb = Marshal.SizeOf<STARTUPINFO>(),
                    dwFlags = STARTF_USESHOWWINDOW,
                    wShowWindow = SW_HIDE
                };

                bool ok = CreateProcessW(
                    null,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CREATE_NEW_CONSOLE | CREATE_UNICODE_ENVIRONMENT,
                    envPtr,
                    workingDir,
                    ref si,
                    out PROCESS_INFORMATION pi);

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"CreateProcessW не удалось запустить {exePath} (код Win32: {err})");
                }

                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return pi.dwProcessId;
            }
            finally
            {
                Marshal.FreeHGlobal(envPtr);
            }
        }

        private static readonly object CtrlCLock = new();

        /// <summary>
        /// Посылает CTRL_C_EVENT в консоль процесса valheim_server.exe (у WPF-приложения своей консоли нет).
        /// </summary>
        public static bool SendCtrlCToProcess(int targetPid)
        {
            lock (CtrlCLock)
            {
                FreeConsole();
                if (!AttachConsole((uint)targetPid))
                {
                    return false;
                }
                try
                {
                    SetConsoleCtrlHandler(null, true);
                    bool sent = GenerateConsoleCtrlEvent(0 /* CTRL_C_EVENT */, 0);
                    Thread.Sleep(180);
                    return sent;
                }
                finally
                {
                    FreeConsole();
                    SetConsoleCtrlHandler(null, false);
                }
            }
        }
    }
}
