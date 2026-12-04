using System.Runtime.InteropServices;

namespace GalaxyWearable.Windows.Services;

/// <summary>
/// Keeps the desktop companion process and its BLE services alive when the main
/// window is closed. The user can restore the window or explicitly exit from
/// the notification-area icon.
/// </summary>
internal sealed class SystemTrayService : IDisposable
{
    private const uint WmClose = 0x0010;
    private const uint WmApp = 0x8000;
    private const uint TrayCallbackMessage = WmApp + 0x51;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDoubleClick = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmNull = 0x0000;

    private const uint NimAdd = 0x00000000;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const int GwlpWndProc = -4;
    private const int SwHide = 0;
    private const int SwRestore = 9;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCommand = 0x0100;
    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint MenuOpen = 1001;
    private const uint MenuExit = 1002;

    private readonly IntPtr _windowHandle;
    private readonly Action _show;
    private readonly Action _exit;
    private readonly WindowProcedure _windowProcedure;
    private readonly IntPtr _previousWindowProcedure;
    private readonly NotifyIconData _iconData;
    private bool _iconAdded;
    private bool _allowExit;
    private bool _disposed;

    public SystemTrayService(IntPtr windowHandle, Action show, Action exit)
    {
        _windowHandle = windowHandle;
        _show = show;
        _exit = exit;
        _windowProcedure = WindowProc;

        _previousWindowProcedure = SetWindowLongPtr(
            _windowHandle,
            GwlpWndProc,
            Marshal.GetFunctionPointerForDelegate(_windowProcedure));

        if (_previousWindowProcedure == IntPtr.Zero)
            throw new InvalidOperationException("Could not install the system-tray window handler.");

        var icon = GetClassLongPtr(_windowHandle, -14); // GCLP_HICON
        if (icon == IntPtr.Zero)
            icon = LoadIcon(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION

        _iconData = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _windowHandle,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = icon,
            szTip = "Galaxy Wearable — running in background",
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };

        _iconAdded = Shell_NotifyIcon(NimAdd, ref _iconData);
        if (!_iconAdded)
            System.Diagnostics.Debug.WriteLine("Could not add the Galaxy Wearable notification-area icon; closing the window will exit normally.");
    }

    public void RestoreWindow()
    {
        ShowWindow(_windowHandle, SwRestore);
        SetForegroundWindow(_windowHandle);
    }

    public void AllowExit() => _allowExit = true;

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmClose && _iconAdded && !_allowExit)
        {
            ShowWindow(_windowHandle, SwHide);
            return IntPtr.Zero;
        }

        if (message == TrayCallbackMessage)
        {
            var mouseMessage = unchecked((uint)lParam.ToInt64());
            if (mouseMessage is WmLButtonUp or WmLButtonDoubleClick)
            {
                _show();
                return IntPtr.Zero;
            }

            if (mouseMessage == WmRButtonUp)
            {
                ShowContextMenu();
                return IntPtr.Zero;
            }
        }

        return CallWindowProc(_previousWindowProcedure, hwnd, message, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            _show();
            return;
        }

        try
        {
            AppendMenu(menu, MfString, MenuOpen, "Open Galaxy Wearable");
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(menu, MfString, MenuExit, "Exit");

            GetCursorPos(out var cursor);
            SetForegroundWindow(_windowHandle);
            var selected = TrackPopupMenu(
                menu,
                TpmRightButton | TpmReturnCommand,
                cursor.X,
                cursor.Y,
                0,
                _windowHandle,
                IntPtr.Zero);
            PostMessage(_windowHandle, WmNull, IntPtr.Zero, IntPtr.Zero);

            if (selected == MenuOpen)
                _show();
            else if (selected == MenuExit)
                _exit();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_iconAdded)
            Shell_NotifyIcon(NimDelete, ref UnsafeIconData());
        SetWindowLongPtr(
            _windowHandle,
            GwlpWndProc,
            _previousWindowProcedure);
        GC.KeepAlive(_windowProcedure);
    }

    private ref NotifyIconData UnsafeIconData() => ref _iconData;

    private delegate IntPtr WindowProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "LoadIconW", SetLastError = true)]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW", SetLastError = true)]
    private static extern IntPtr GetClassLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "CreatePopupMenu", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, uint id, string? text);

    [DllImport("user32.dll", EntryPoint = "TrackPopupMenu", SetLastError = true)]
    private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll", EntryPoint = "DestroyMenu", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", EntryPoint = "GetCursorPos", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
