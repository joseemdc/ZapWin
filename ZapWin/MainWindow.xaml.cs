using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace ZapWin;

public sealed partial class MainWindow : Window
{
    private bool _forceExit;
    private AdjustableAcrylicBackdrop? _adjustableAcrylic;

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

        var appIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(appIconPath))
        {
            AppWindow.SetIcon(appIconPath);
        }

        // Size and position the multi-pane window cleanly using saved bounds or monitor DPI defaults
        var hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1.0;

        var settings = new Services.AccountAndSettingsService();
        settings.Load();
        ApplyWindowMaterial(settings.Data.WindowMaterial, settings.Data.AcrylicOpacity);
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

    public void ApplyWindowMaterial(string? material, double acrylicOpacity = 0.72)
    {
        try
        {
            switch (material?.ToLowerInvariant())
            {
                case "acrylic":
                    if (Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported())
                    {
                        var custom = new AdjustableAcrylicBackdrop(acrylicOpacity);
                        _adjustableAcrylic = custom;
                        SystemBackdrop = custom;
                    }
                    else
                    {
                        _adjustableAcrylic = null;
                        SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
                    }
                    break;
                case "mica_alt":
                    _adjustableAcrylic = null;
                    SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
                    break;
                default:
                    _adjustableAcrylic = null;
                    SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base };
                    break;
            }
        }
        catch
        {
            _adjustableAcrylic = null;
            try
            {
                SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
            }
            catch
            {
            }
        }
    }

    public void ApplyAcrylicOpacity(double opacity)
    {
        _adjustableAcrylic?.SetOpacity(opacity);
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
            page.Vm.OnWindowFocusChanged(false);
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

internal sealed class AdjustableAcrylicBackdrop : Microsoft.UI.Xaml.Media.SystemBackdrop
{
    private Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController? _controller;
    private Microsoft.UI.Composition.SystemBackdrops.SystemBackdropConfiguration? _config;
    private double _opacity;

    public AdjustableAcrylicBackdrop(double opacity)
    {
        _opacity = Math.Clamp(opacity, 0.15, 0.95);
    }

    public void SetOpacity(double opacity)
    {
        _opacity = Math.Clamp(opacity, 0.15, 0.95);
        ApplyTintValues();
    }

    protected override void OnTargetConnected(
        Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop connectedTarget,
        XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        _controller = new Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController();
        _config = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
        _controller.SetSystemBackdropConfiguration(_config);
        ApplyTintValues();
        _controller.AddSystemBackdropTarget(connectedTarget);
    }

    protected override void OnTargetDisconnected(
        Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);
        if (_controller is not null)
        {
            _controller.RemoveSystemBackdropTarget(disconnectedTarget);
            _controller.Dispose();
            _controller = null;
        }
        _config = null;
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);
        if (_controller is not null)
        {
            _config = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
            _controller.SetSystemBackdropConfiguration(_config);
            ApplyTintValues();
        }
    }

    private void ApplyTintValues()
    {
        if (_controller is null) return;
        bool isDark = _config?.Theme == Microsoft.UI.Composition.SystemBackdrops.SystemBackdropTheme.Dark;
        _controller.TintColor = isDark
            ? Windows.UI.Color.FromArgb(255, 0x1E, 0x22, 0x26)
            : Windows.UI.Color.FromArgb(255, 0xF4, 0xF7, 0xFA);
        _controller.FallbackColor = isDark
            ? Windows.UI.Color.FromArgb(255, 0x1B, 0x1F, 0x23)
            : Windows.UI.Color.FromArgb(255, 0xF3, 0xF3, 0xF3);

        float op = (float)_opacity;
        _controller.TintOpacity = Math.Clamp((op - 0.12f) * 0.92f, 0.02f, 0.92f);
        _controller.LuminosityOpacity = Math.Clamp(0.22f + op * 0.78f, 0.25f, 0.98f);
    }
}
