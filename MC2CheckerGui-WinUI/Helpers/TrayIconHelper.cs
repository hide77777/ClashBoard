using System;
using System.IO;
using System.Runtime.InteropServices;
using MC2CheckerGui.Services;

namespace MC2CheckerGui.Helpers;

/// <summary>
/// Win32 Shell_NotifyIconW および SetWindowSubclass を用いたタスクトレイ常駐ヘルパー
/// </summary>
public sealed class TrayIconHelper : IDisposable
{
    private const uint WM_NULL = 0x0000;
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 100;

    private const long SC_MINIMIZE = 0xF020;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIM_SETVERSION = 0x00000004;
    private const uint NOTIFYICON_VERSION_4 = 4;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_NOSOUND = 0x00000010;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const uint LR_DEFAULTSIZE = 0x00000040;
    private static readonly IntPtr IDI_APPLICATION = new(32512);

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint CMD_SHOW = 1001;
    private const uint CMD_EXIT = 1002;

    private const nuint SubclassId = 1;

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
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
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    private readonly IntPtr _hwnd;
    private readonly Action _onShowWindow;
    private readonly Action _onExitApp;
    private readonly Action _onMinimizeToTray;
    private readonly Action _onSystemShutdown;
    private readonly uint _wmTaskbarCreated;
    private readonly SubclassProc _subclassProc; // GC 防止のためインスタンスフィールドに保持

    private IntPtr _hIcon;
    private bool _ownsIcon;
    private string _tooltip = "MC2 Checker";
    private bool _iconAdded;
    private bool _balloonShown;
    private bool _disposed;

    public TrayIconHelper(
        IntPtr hwnd,
        Action onShowWindow,
        Action onExitApp,
        Action onMinimizeToTray,
        Action onSystemShutdown)
    {
        _hwnd = hwnd;
        _onShowWindow = onShowWindow;
        _onExitApp = onExitApp;
        _onMinimizeToTray = onMinimizeToTray;
        _onSystemShutdown = onSystemShutdown;
        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _subclassProc = WindowSubclassProc;

        LoadTrayIcon();
        AddTrayIcon();
        SetWindowSubclass(_hwnd, _subclassProc, SubclassId, IntPtr.Zero);
    }

    private void LoadTrayIcon()
    {
        string iconPath = Path.Combine(AppContext.BaseDirectory, "MC2CheckerGui.ico");
        if (File.Exists(iconPath))
        {
            IntPtr loaded = LoadImageW(IntPtr.Zero, iconPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
            if (loaded != IntPtr.Zero)
            {
                _hIcon = loaded;
                _ownsIcon = true;
                return;
            }
        }

        _hIcon = LoadIconW(IntPtr.Zero, IDI_APPLICATION);
        _ownsIcon = false;
    }

    private NOTIFYICONDATAW CreateBaseData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private void AddTrayIcon()
    {
        if (_hwnd == IntPtr.Zero) return;

        var data = CreateBaseData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = WM_TRAYICON;
        data.hIcon = _hIcon;
        data.szTip = Truncate(_tooltip, 127);

        _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
        if (_iconAdded)
        {
            data.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIconW(NIM_SETVERSION, ref data);
        }
    }

    public void UpdateTooltip(string tip)
    {
        if (_disposed) return;
        _tooltip = string.IsNullOrWhiteSpace(tip) ? "MC2 Checker" : tip;
        if (!_iconAdded) return;

        var data = CreateBaseData();
        data.uFlags = NIF_TIP;
        data.szTip = Truncate(_tooltip, 127);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void ShowBalloonOnce(string title, string message)
    {
        if (_disposed || _balloonShown || !_iconAdded) return;
        _balloonShown = true;

        var data = CreateBaseData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(message, 255);
        data.dwInfoFlags = NIIF_INFO | NIIF_NOSOUND;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public static void BringToForeground(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
            SetForegroundWindow(hwnd);
    }

    private IntPtr WindowSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData)
    {
        if (_disposed)
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);

        if (uMsg == WM_SYSCOMMAND)
        {
            if ((wParam.ToInt64() & 0xFFF0) == SC_MINIMIZE)
            {
                _onMinimizeToTray();
                return IntPtr.Zero;
            }
        }
        else if (uMsg == WM_QUERYENDSESSION)
        {
            _onSystemShutdown();
        }
        else if (_wmTaskbarCreated != 0 && uMsg == _wmTaskbarCreated)
        {
            AddTrayIcon();
        }
        else if (uMsg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                _onShowWindow();
                return IntPtr.Zero;
            }
            if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowContextMenu();
                return IntPtr.Zero;
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            var loc = LocalizationService.Instance;
            AppendMenuW(hMenu, MF_STRING, CMD_SHOW, loc.Get("Tray_Show"));
            AppendMenuW(hMenu, MF_SEPARATOR, 0, string.Empty);
            AppendMenuW(hMenu, MF_STRING, CMD_EXIT, loc.Get("Tray_Exit"));

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);

            int cmd = TrackPopupMenuEx(hMenu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (cmd == CMD_SHOW)
                _onShowWindow();
            else if (cmd == CMD_EXIT)
                _onExitApp();
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private static string Truncate(string value, int maxLen) =>
        string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= maxLen ? value : value[..maxLen]);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hwnd != IntPtr.Zero)
        {
            RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
        }

        if (_iconAdded)
        {
            var data = CreateBaseData();
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _iconAdded = false;
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
            _ownsIcon = false;
        }
    }
}

