using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace ZapWin;

public sealed partial class MainWindow : Window
{
    private bool _forceExit;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    public static bool IsAppWindowForeground()
    {
        try
        {
            var hwnd = App.WindowHandle;
            if (hwnd == IntPtr.Zero) return false;
            return IsWindowVisible(hwnd) && !IsIconic(hwnd) && GetForegroundWindow() == hwnd;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")))
        {
            AppWindow.SetIcon("Assets/AppIcon.ico");
        }

        // Size and position the multi-pane window cleanly using saved bounds or monitor DPI defaults
        var hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1.0;

        var settings = new Services.AccountAndSettingsService();
        settings.Load();
        ApplyWindowMaterial(settings.Data.WindowMaterial);
        int targetW = settings.Data.WindowWidth is >= 800 and <= 7680
            ? settings.Data.WindowWidth.Value
            : (int)(1240 * scale);
        int targetH = settings.Data.WindowHeight is >= 540 and <= 4320
            ? settings.Data.WindowHeight.Value
            : (int)(780 * scale);

        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        targetW = Math.Min(targetW, work.Width);
        targetH = Math.Min(targetH, work.Height);

        if (settings.Data.WindowX.HasValue && settings.Data.WindowY.HasValue)
        {
            int x = Math.Clamp(settings.Data.WindowX.Value, work.X, Math.Max(work.X, work.X + work.Width - 200));
            int y = Math.Clamp(settings.Data.WindowY.Value, work.Y, Math.Max(work.Y, work.Y + work.Height - 160));
            AppWindow.MoveAndResize(new RectInt32(x, y, targetW, targetH));
        }
        else
        {
            AppWindow.Resize(new SizeInt32(targetW, targetH));
        }

        AppWindow.Closing += OnAppWindowClosing;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;
        RootFrame.Navigate(typeof(MainPage), this);
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (RootFrame.Content is MainPage page)
        {
            bool isForeground = args.WindowActivationState != WindowActivationState.Deactivated;
            page.Vm.OnWindowFocusChanged(isForeground);
        }
    }

    private void SaveWindowBounds()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter op && op.State != OverlappedPresenterState.Restored)
            {
                return;
            }
            var size = AppWindow.Size;
            var pos = AppWindow.Position;
            if (size.Width >= 800 && size.Height >= 540)
            {
                var settings = new Services.AccountAndSettingsService();
                settings.Load();
                settings.Data.WindowX = pos.X;
                settings.Data.WindowY = pos.Y;
                settings.Data.WindowWidth = size.Width;
                settings.Data.WindowHeight = size.Height;
                settings.Save();
            }
        }
        catch
        {
        }
    }

    public void UpdateSubtitle(string subtitle)
    {
        AppTitleBar.Subtitle = subtitle;
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootLayout.RequestedTheme = theme;
    }

    public void ApplyWindowMaterial(string? material)
    {
        try
        {
            SystemBackdrop = material?.ToLowerInvariant() switch
            {
                "acrylic" => new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop(),
                "mica_alt" => new Microsoft.UI.Xaml.Media.MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt },
                _ => new Microsoft.UI.Xaml.Media.MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base }
            };
        }
        catch
        {
            try
            {
                SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
            }
            catch
            {
            }
        }
    }

    public void BringToFront()
    {
        AppWindow.Show();
        Activate();
        var hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        SetForegroundWindow(hwnd);
    }

    public void RequestExit()
    {
        _forceExit = true;
        Close();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        SaveWindowBounds();
        if (!_forceExit && RootFrame.Content is MainPage page && page.Vm.MinimizeToTrayOnClose)
        {
            args.Cancel = true;
            AppWindow.Hide();
            page.CloseYouTubeMiniPlayer();
            page.Vm.TrimMemoryForBackground();
            TrimWorkingSet();
        }
    }

    private static void TrimWorkingSet()
    {
        try
        {
            Helpers.ImageCache.PruneDeadEntries();
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }
        catch
        {
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        SaveWindowBounds();
        if (RootFrame.Content is MainPage page)
        {
            page.Shutdown();
        }
    }
}
