using System.Runtime.InteropServices;
using System.Text.Json;
using NLog;

namespace Garden
{
    // The mouse on the capture window, and on no other: a hook on the
    // computer's mouse that is in place only between StartReporting and
    // StopReporting, and reports only what happens inside that window.
    public class MouseEventReporter
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        public class MouseEvent
        {
            public DateTime Timestamp { get; set; }
            public int X { get; set; } // Relative to the capture window's client area
            public int Y { get; set; } // Relative to the capture window's client area
            public bool IsMouseDown { get; set; } // true for down, false for up
            public bool IsMouseMove { get; set; } = false;
            public bool IsRightClick { get; set; } = false;
        }

        // Events
        public event EventHandler<MouseEvent>? MouseClickCallback;
        public event EventHandler<MouseEvent>? MouseMoveCallback;

        private Win32Api.LowLevelMouseProc _proc;
        private IntPtr _hookID = IntPtr.Zero;
        private bool _isReporting = false;

        public MouseEventReporter()
        {
            _proc = HookCallback;
        }

        public void StartReporting()
        {
            if (!_isReporting)
            {
                // Check if window exists before starting
                IntPtr hWnd = WindowManager.Instance.GetCaptureWindowHandle();
                if (hWnd == IntPtr.Zero)
                {
                    Logger.Error("Cannot find the capture window. Recording not started.");
                    return;
                }

                _hookID = SetHook(_proc);
                if (_hookID == IntPtr.Zero)
                {
                    Logger.Error("Failed to install mouse hook. Recording not started.");
                    return;
                }

                _isReporting = true;
                Logger.Info("Mouse recording started (capture window only)...");
            }
            else
            {
                Logger.Info("Recording is already active.");
            }
        }

        public void StopReporting()
        {
            if (_isReporting)
            {
                Win32Api.UnhookWindowsHookEx(_hookID);
                _isReporting = false;
            }
        }

        private bool ConvertToWindowCoordinates(int screenX, int screenY, out int windowX, out int windowY)
        {
            windowX = 0;
            windowY = 0;

            IntPtr hWnd = WindowManager.Instance.GetCaptureWindowHandle();
            if (hWnd == IntPtr.Zero) { return false; }

            Win32Api.GetClientRect(hWnd, out Win32Api.RECT clientRect);
            Win32Api.POINT clientTopLeft = new Win32Api.POINT { X = clientRect.Left, Y = clientRect.Top };
            Win32Api.ClientToScreen(hWnd, ref clientTopLeft);

            if (screenX >= clientTopLeft.X && screenX < clientTopLeft.X + clientRect.Right &&
                screenY >= clientTopLeft.Y && screenY < clientTopLeft.Y + clientRect.Bottom)
            {
                windowX = screenX - clientTopLeft.X;
                windowY = screenY - clientTopLeft.Y;
                return true;
            }

            return false; // Click was outside the window
        }

        private IntPtr SetHook(Win32Api.LowLevelMouseProc proc)
        {
            using (var curProcess = System.Diagnostics.Process.GetCurrentProcess())
            using (var curModule = curProcess.MainModule!)
            {
                return Win32Api.SetWindowsHookEx(Win32Api.WH_MOUSE_LL, proc,
                    Win32Api.GetModuleHandle(curModule.ModuleName!), 0);
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _isReporting)
            {
                var hookStruct = Marshal.PtrToStructure<Win32Api.MSLLHOOKSTRUCT>(lParam);

                if (ConvertToWindowCoordinates(hookStruct.Pt.X, hookStruct.Pt.Y, out int windowX, out int windowY))
                {
                    switch ((int)wParam)
                    {
                        case Win32Api.WM_LBUTTONDOWN:
                            var downEvent = new MouseEvent { Timestamp = DateTime.Now, X = windowX, Y = windowY, IsMouseDown = true };
                            MouseClickCallback?.Invoke(this, downEvent);
                            Logger.Info($"Left button down at ({windowX}, {windowY})");
                            break;

                        case Win32Api.WM_LBUTTONUP:
                            var upEvent = new MouseEvent { Timestamp = DateTime.Now, X = windowX, Y = windowY, IsMouseDown = false };
                            MouseClickCallback?.Invoke(this, upEvent);
                            Logger.Info($"Left button up at ({windowX}, {windowY})");
                            break;

                        case Win32Api.WM_RBUTTONDOWN:
                            var rDownEvent = new MouseEvent { Timestamp = DateTime.Now, X = windowX, Y = windowY, IsMouseDown = true, IsRightClick = true };
                            MouseClickCallback?.Invoke(this, rDownEvent);
                            Logger.Info($"Right button down at ({windowX}, {windowY})");
                            break;

                        case Win32Api.WM_RBUTTONUP:
                            var rUpEvent = new MouseEvent { Timestamp = DateTime.Now, X = windowX, Y = windowY, IsMouseDown = false, IsRightClick = true };
                            MouseClickCallback?.Invoke(this, rUpEvent);
                            Logger.Info($"Right button up at ({windowX}, {windowY})");
                            break;

                        case Win32Api.WM_MOUSEMOVE:
                            var moveEvent = new MouseEvent
                            {
                                Timestamp = DateTime.Now,
                                X = windowX,
                                Y = windowY,
                                IsMouseDown = false,
                                IsMouseMove = true
                            };
                            MouseMoveCallback?.Invoke(this, moveEvent);
                            break;
                    }
                }
            }

            return Win32Api.CallNextHookEx(_hookID, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            StopReporting();
        }
    }
}