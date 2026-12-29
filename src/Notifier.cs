using System.Runtime.InteropServices;

namespace Garden
{
    // A word to the person at the computer: a Windows notification. The engine
    // has no window of its own for Windows to hang one on, so a hidden window
    // owns one icon in the notification area and every notification is shown
    // through that icon. Windows heads each one with the program's name.
    internal static class Notifier
    {
        private const int IconId = 1;

        private static readonly object _gate = new();
        private static Thread? _owner;      // made the window, and hands it its messages until Close
        private static uint _ownerId;
        private static IntPtr _window;

        // Show `text` under `title`. Windows keeps the first 63 characters of a
        // title and the first 255 of a text. An error if Windows does not take it:
        // a notification that was not shown never passes for one that was.
        public static void Show(string title, string text)
        {
            lock (_gate)
            {
                if (_owner == null)
                {
                    Open();
                }
                Win32Api.NOTIFYICONDATA shown = Data();
                shown.uFlags = Win32Api.NIF_INFO;
                shown.szInfoTitle = title;
                shown.szInfo = text;
                if (Win32Api.Shell_NotifyIcon(Win32Api.NIM_MODIFY, ref shown))
                {
                    return;
                }
                // The icon is not there: this is the first notification, or Windows
                // has rebuilt its notification area since the last one. Put it there.
                Win32Api.NOTIFYICONDATA icon = Data();
                icon.uFlags = Win32Api.NIF_ICON | Win32Api.NIF_TIP;
                icon.hIcon = Win32Api.LoadIcon(IntPtr.Zero, Win32Api.IDI_APPLICATION);
                icon.szTip = AppDomain.CurrentDomain.FriendlyName;
                if (!Win32Api.Shell_NotifyIcon(Win32Api.NIM_ADD, ref icon) || !Win32Api.Shell_NotifyIcon(Win32Api.NIM_MODIFY, ref shown))
                {
                    throw new InvalidOperationException("notify: Windows did not take the notification");
                }
            }
        }

        // Take the icon away and end the hidden window. Nothing to do if no
        // notification was ever shown.
        public static void Close()
        {
            lock (_gate)
            {
                if (_owner == null)
                {
                    return;
                }
                Win32Api.PostThreadMessage(_ownerId, Win32Api.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                _owner.Join(2000);
                _owner = null;
            }
        }

        private static Win32Api.NOTIFYICONDATA Data() => new Win32Api.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<Win32Api.NOTIFYICONDATA>(),
            hWnd = _window,
            uID = IconId,
            szTip = "",
            szInfo = "",
            szInfoTitle = "",
        };

        // A window lives on the thread that made it and needs that thread to
        // hand it its messages, so the window gets a thread of its own.
        private static void Open()
        {
            using var made = new ManualResetEventSlim();
            _owner = new Thread(() =>
            {
                _ownerId = Win32Api.GetCurrentThreadId();
                _window = Win32Api.CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                made.Set();
                while (Win32Api.GetMessage(out Win32Api.MSG message, IntPtr.Zero, 0, 0) > 0)
                {
                    Win32Api.DispatchMessage(ref message);
                }
                Win32Api.NOTIFYICONDATA icon = Data();
                Win32Api.Shell_NotifyIcon(Win32Api.NIM_DELETE, ref icon);
                Win32Api.DestroyWindow(_window);
            })
            { IsBackground = true, Name = "notifier" };
            _owner.Start();
            made.Wait();
            if (_window == IntPtr.Zero)
            {
                throw new InvalidOperationException("notify: no window for the notification area");
            }
        }
    }
}
