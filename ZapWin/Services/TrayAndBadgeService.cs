using System.Runtime.InteropServices;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace ZapWin.Services;

public sealed class TrayAndBadgeService : IDisposable
{
    private const int WmUser = 0x0400;
    private const int WmTrayIcon = WmUser + 0x101;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmCommand = 0x0111;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmBottomAlign = 0x0020;

    private const int CmdOpen = 1001;
    private const int CmdExit = 1002;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private WndProcDelegate? _wndProcDelegate;
    private IntPtr _msgHwnd;
    private IntPtr _hIcon;
    private bool _iconAdded;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    public void Initialize(string? iconPath)
    {
        try
        {
            _wndProcDelegate = WndProc;
            var className = $"ZapWinTrayHost_{Environment.ProcessId}";

            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = GetModuleHandle(null),
                lpszClassName = className
            };

            RegisterClassEx(ref wc);
            _msgHwnd = CreateWindowEx(0, className, "ZapWinTray", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (_msgHwnd == IntPtr.Zero) return;

            if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
            {
                _hIcon = LoadCrispTrayIcon(iconPath);
            }
            if (_hIcon == IntPtr.Zero)
            {
                _hIcon = LoadIcon(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION
            }

            var data = CreateNotifyData("ZapWin · WhatsApp nativo");
            _iconAdded = Shell_NotifyIcon(NimAdd, ref data);
        }
        catch
        {
            // Tray icon is best-effort
        }
    }

    public void UpdateUnreadBadge(int unreadCount)
    {
        // 1. Update Windows 11 Taskbar App Badge
        try
        {
            var updater = BadgeUpdateManager.CreateBadgeUpdaterForApplication();
            if (unreadCount <= 0)
            {
                updater.Clear();
            }
            else
            {
                var doc = new XmlDocument();
                doc.LoadXml($"<badge value=\"{Math.Min(unreadCount, 99)}\"/>");
                updater.Update(new BadgeNotification(doc));
            }
        }
        catch
        {
            // Ignore badge errors if running without package identity
        }

        // 2. Update System Tray Tooltip
        if (_iconAdded && _msgHwnd != IntPtr.Zero)
        {
            try
            {
                var tip = unreadCount > 0
                    ? $"ZapWin · {unreadCount} sin leer"
                    : "ZapWin · WhatsApp nativo";
                var data = CreateNotifyData(tip);
                Shell_NotifyIcon(NimModify, ref data);
            }
            catch
            {
            }
        }
    }

    private static IntPtr LoadCrispTrayIcon(string iconPath)
    {
        uint dpi = 96;
        try
        {
            uint sysDpi = GetDpiForSystem();
            if (sysDpi >= 96) dpi = sysDpi;
        }
        catch
        {
        }

        int cx = 0;
        int cy = 0;
        try
        {
            cx = GetSystemMetricsForDpi(SmCxSmIcon, dpi);
            cy = GetSystemMetricsForDpi(SmCySmIcon, dpi);
        }
        catch
        {
        }

        if (cx <= 0 || cy <= 0)
        {
            int scaled = Math.Max(16, (int)Math.Round(16.0 * dpi / 96.0));
            cx = scaled;
            cy = scaled;
        }

        try
        {
            if (LoadIconWithScaleDown(IntPtr.Zero, iconPath, cx, cy, out IntPtr hIcon) == 0 && hIcon != IntPtr.Zero)
            {
                return hIcon;
            }
        }
        catch
        {
        }

        return LoadImage(IntPtr.Zero, iconPath, ImageIcon, cx, cy, LrLoadFromFile);
    }

    private NOTIFYICONDATA CreateNotifyData(string tooltip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _msgHwnd,
        uID = 1,
        uFlags = NifMessage | NifIcon | NifTip,
        uCallbackMessage = WmTrayIcon,
        hIcon = _hIcon,
        szTip = tooltip.Length > 120 ? tooltip[..120] : tooltip
    };

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmTrayIcon)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg is WmLButtonUp or WmLButtonDblClk)
            {
                OpenRequested?.Invoke();
            }
            else if (mouseMsg == WmRButtonUp)
            {
                ShowContextMenu(hWnd);
            }
            return IntPtr.Zero;
        }
        if (msg == WmCommand)
        {
            int cmd = wParam.ToInt32() & 0xFFFF;
            if (cmd == CmdOpen) OpenRequested?.Invoke();
            else if (cmd == CmdExit) ExitRequested?.Invoke();
            return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static void ShowContextMenu(IntPtr hWnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenu(menu, MfString, new UIntPtr(CmdOpen), "Abrir ZapWin");
            AppendMenu(menu, MfSeparator, UIntPtr.Zero, string.Empty);
            AppendMenu(menu, MfString, new UIntPtr(CmdExit), "Salir de ZapWin");

            GetCursorPos(out var pt);
            SetForegroundWindow(hWnd);
            TrackPopupMenu(menu, TpmRightButton | TpmBottomAlign, pt.X, pt.Y, 0, hWnd, IntPtr.Zero);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_iconAdded && _msgHwnd != IntPtr.Zero)
            {
                var data = CreateNotifyData(string.Empty);
                Shell_NotifyIcon(NimDelete, ref data);
                _iconAdded = false;
            }
            if (_msgHwnd != IntPtr.Zero)
            {
                DestroyWindow(_msgHwnd);
                _msgHwnd = IntPtr.Zero;
            }
            if (_hIcon != IntPtr.Zero)
            {
                DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
            }
            BadgeUpdateManager.CreateBadgeUpdaterForApplication().Clear();
        }
        catch
        {
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("comctl32.dll", CharSet = CharSet.Unicode)]
    private static extern int LoadIconWithScaleDown(IntPtr hinst, string pszName, int cx, int cy, out IntPtr phico);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
