using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using ZapWin.Services;
using ZapWin.ViewModels;

namespace ZapWin;

public sealed partial class CallWindow : Window
{
    private const double PipMargin = 16.0;
    private const double PipTopSafeInset = 52.0;
    private const double PipBottomSafeInset = 92.0;

    private readonly MainPageViewModel _vm;
    private WriteableBitmap? _localVideoBitmap;
    private WriteableBitmap? _remoteVideoBitmap;
    private bool _forceClose;
    private bool _isClosed;
    private bool _isHidden;
    private bool _isAlwaysOnTop;
    private bool _isCompactMode;
    private SizeInt32 _normalSize;

    // Draggable PiP state
    private bool _isDraggingPip;
    private Windows.Foundation.Point _dragStartPointer;
    private double _dragStartX;
    private double _dragStartY;
    private int _pipCorner = 3; // 0=TopLeft, 1=TopRight, 2=BottomLeft, 3=BottomRight
    private bool _pipPositioned;

    public MainPageViewModel Vm => _vm;

    public event Action? HiddenToStrip;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public CallWindow(MainPageViewModel vm)
    {
        _vm = vm;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(CallTitleBar);

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        // Modern dark titlebar caption buttons
        AppWindow.TitleBar.ButtonForegroundColor = Colors.White;
        AppWindow.TitleBar.ButtonHoverForegroundColor = Colors.White;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(40, 255, 255, 255);
        AppWindow.TitleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(160, 255, 255, 255);

        ConfigureWindowSizeForCall(vm.ActiveCallIsVideo);

        AppWindow.Closing += OnCallWindowClosing;
        Closed += OnCallWindowClosed;

        _vm.LocalVideoFrameReady += OnLocalVideoFrameArrived;
        _vm.RemoteVideoFrameReady += OnRemoteVideoFrameArrived;
        _vm.PropertyChanged += OnVmPropertyChanged;

        Loc.ApplyToVisualTree(RootCallGrid);
    }

    public void ConfigureWindowSizeForCall(bool isVideo)
    {
        _isCompactMode = false;
        UpdateCompactVisuals();
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        int w = isVideo ? Math.Min(920, work.Width - 80) : 430;
        int h = isVideo ? Math.Min(600, work.Height - 80) : 540;
        _normalSize = new SizeInt32(w, h);
        int x = work.X + Math.Max(20, (work.Width - w) / 2);
        int y = work.Y + Math.Max(20, (work.Height - h) / 2);
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        Title = isVideo
            ? $"ZapWin — {_vm.ActiveCallPeerName}"
            : $"ZapWin — {_vm.ActiveCallPeerName}";
    }

    public void ShowAndFocus()
    {
        if (_isClosed) return;
        _isHidden = false;
        AppWindow.Show();
        Activate();
        var hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        SetForegroundWindow(hwnd);
    }

    public void HideForCallEnd()
    {
        if (_isClosed) return;
        _isHidden = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_isClosed || !_isHidden) return;
            try
            {
                _isAlwaysOnTop = false;
                ApplyAlwaysOnTop(false);
                LocalVideoPreviewImage.Source = null;
                LocalScreenPreviewImage.Source = null;
                RemoteVideoImage.Source = null;
                _localVideoBitmap = null;
                _remoteVideoBitmap = null;
                AppWindow.Hide();
            }
            catch
            {
            }
        });
    }

    public void CloseCallWindow()
    {
        if (_isClosed) return;
        _isClosed = true;
        _isHidden = true;
        _forceClose = true;
        _vm.LocalVideoFrameReady -= OnLocalVideoFrameArrived;
        _vm.RemoteVideoFrameReady -= OnRemoteVideoFrameArrived;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        try { Close(); } catch { }
    }

    private void OnCallWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // Always hide instead of tearing down the secondary WinUI Window mid-session (avoids CoreMessagingXP teardown crash)
        if (!_forceClose)
        {
            args.Cancel = true;
            _isHidden = true;
            AppWindow.Hide();
            if (_vm.IsCallLiveOrRinging)
            {
                HiddenToStrip?.Invoke();
            }
        }
    }

    private void OnCallWindowClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        _vm.LocalVideoFrameReady -= OnLocalVideoFrameArrived;
        _vm.RemoteVideoFrameReady -= OnRemoteVideoFrameArrived;
        _vm.PropertyChanged -= OnVmPropertyChanged;
    }

    private static Brush GetDarkControlGlassBrush()
    {
        try
        {
            if (Application.Current.Resources.ThemeDictionaries.TryGetValue("Dark", out var darkObj)
                && darkObj is ResourceDictionary darkDict
                && darkDict.TryGetValue("DarkControlGlassBrush", out var brushObj)
                && brushObj is Brush brush)
            {
                return brush;
            }
        }
        catch { }
        return new SolidColorBrush(Windows.UI.Color.FromArgb(200, 24, 34, 41));
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_isClosed) return;
        if (e.PropertyName == nameof(MainPageViewModel.IsCallScreenSharing))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                ScreenShareButton.Background = _vm.IsCallScreenSharing
                    ? new SolidColorBrush(Windows.UI.Color.FromArgb(220, 0, 168, 132))
                    : GetDarkControlGlassBrush();
            });
        }
        else if (e.PropertyName == nameof(MainPageViewModel.ActiveCallPeerName))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                Title = $"ZapWin — {_vm.ActiveCallPeerName}";
            });
        }
    }

    private void OnLocalVideoFrameArrived(int width, int height, byte[] bgra)
    {
        if (_isClosed || _isHidden) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || _isHidden) return;
            UpdateWriteableBitmap(ref _localVideoBitmap, width, height, bgra);
            if (_vm.IsCallScreenSharing)
            {
                LocalScreenPreviewImage.Source = _localVideoBitmap;
            }
            else
            {
                LocalVideoPreviewImage.Source = _localVideoBitmap;
            }
        });
    }

    private void OnRemoteVideoFrameArrived(int width, int height, byte[] bgra)
    {
        if (_isClosed || _isHidden) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || _isHidden) return;
            UpdateWriteableBitmap(ref _remoteVideoBitmap, width, height, bgra);
            RemoteVideoImage.Source = _remoteVideoBitmap;
        });
    }

    private static void UpdateWriteableBitmap(ref WriteableBitmap? target, int width, int height, byte[] bgra)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4) return;
        if (target is null || target.PixelWidth != width || target.PixelHeight != height)
        {
            target = new WriteableBitmap(width, height);
        }
        using var s = target.PixelBuffer.AsStream();
        s.Position = 0;
        s.Write(bgra, 0, width * height * 4);
        target.Invalidate();
    }

    // --- Draggable Self-Camera PiP with Smooth 4-Corner Snapping ---

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width < 120 || e.NewSize.Height < 120) return;

        // Scale PiP smoothly in compact mode
        bool compact = e.NewSize.Width < 500;
        LocalPipHost.Width = compact ? 124 : 216;
        LocalPipHost.Height = compact ? 80 : 136;

        SnapPipToCorner(_pipCorner, animate: _pipPositioned);
        _pipPositioned = true;
    }

    private void OnPipPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(VideoStageHost);
        if (!pt.Properties.IsLeftButtonPressed) return;
        _isDraggingPip = true;
        _dragStartPointer = pt.Position;
        _dragStartX = PipTranslate.X;
        _dragStartY = PipTranslate.Y;
        LocalPipHost.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPipPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingPip) return;
        var pt = e.GetCurrentPoint(VideoStageHost).Position;
        double dx = pt.X - _dragStartPointer.X;
        double dy = pt.Y - _dragStartPointer.Y;

        double maxX = Math.Max(PipMargin, VideoStageHost.ActualWidth - LocalPipHost.ActualWidth - PipMargin);
        double maxY = Math.Max(PipTopSafeInset, VideoStageHost.ActualHeight - LocalPipHost.ActualHeight - PipBottomSafeInset);

        PipTranslate.X = Math.Clamp(_dragStartX + dx, PipMargin, maxX);
        PipTranslate.Y = Math.Clamp(_dragStartY + dy, PipTopSafeInset, maxY);
        e.Handled = true;
    }

    private void OnPipPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingPip) return;
        _isDraggingPip = false;
        LocalPipHost.ReleasePointerCapture(e.Pointer);
        SnapToNearestCorner();
        e.Handled = true;
    }

    private void OnPipPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingPip) return;
        _isDraggingPip = false;
        SnapToNearestCorner();
    }

    private void SnapToNearestCorner()
    {
        double centerX = PipTranslate.X + LocalPipHost.ActualWidth / 2.0;
        double centerY = PipTranslate.Y + LocalPipHost.ActualHeight / 2.0;
        bool right = centerX >= VideoStageHost.ActualWidth / 2.0;
        bool bottom = centerY >= VideoStageHost.ActualHeight / 2.0;
        _pipCorner = (bottom ? 2 : 0) + (right ? 1 : 0);
        SnapPipToCorner(_pipCorner, animate: true);
    }

    private void SnapPipToCorner(int corner, bool animate)
    {
        double stageW = VideoStageHost.ActualWidth;
        double stageH = VideoStageHost.ActualHeight;
        if (stageW < 100 || stageH < 100) return;

        double pipW = LocalPipHost.Width;
        double pipH = LocalPipHost.Height;
        double bottomInset = stageH < 320 ? 74.0 : PipBottomSafeInset;
        double topInset = stageH < 320 ? 40.0 : PipTopSafeInset;

        double targetX = (corner == 1 || corner == 3)
            ? Math.Max(PipMargin, stageW - pipW - PipMargin)
            : PipMargin;
        double targetY = (corner == 2 || corner == 3)
            ? Math.Max(topInset, stageH - pipH - bottomInset)
            : topInset;

        if (!animate)
        {
            PipTranslate.X = targetX;
            PipTranslate.Y = targetY;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var animX = new DoubleAnimation
        {
            To = targetX,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = ease
        };
        var animY = new DoubleAnimation
        {
            To = targetY,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = ease
        };
        Storyboard.SetTarget(animX, PipTranslate);
        Storyboard.SetTargetProperty(animX, "X");
        Storyboard.SetTarget(animY, PipTranslate);
        Storyboard.SetTargetProperty(animY, "Y");
        var sb = new Storyboard();
        sb.Children.Add(animX);
        sb.Children.Add(animY);
        sb.Begin();
    }

    // --- Window Mode Controls (Always-on-Top & Compact Floating Mini-Mode) ---

    private void OnToggleAlwaysOnTopClick(object sender, RoutedEventArgs e)
    {
        _isAlwaysOnTop = !_isAlwaysOnTop;
        ApplyAlwaysOnTop(_isAlwaysOnTop);
    }

    private void ApplyAlwaysOnTop(bool onTop)
    {
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.IsAlwaysOnTop = onTop;
        }
        PinTopButton.Background = onTop
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(220, 0, 168, 132))
            : GetDarkControlGlassBrush();
        ToolTipService.SetToolTip(PinTopButton, onTop
            ? (Loc.IsEnglish ? "Unpin from top" : "Dejar de fijar arriba")
            : (Loc.IsEnglish ? "Keep on top" : "Mantener siempre visible"));
    }

    private void OnToggleCompactModeClick(object sender, RoutedEventArgs e)
    {
        _isCompactMode = !_isCompactMode;
        if (_isCompactMode)
        {
            _normalSize = AppWindow.Size;
            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = display.WorkArea;
            int w = _vm.ActiveCallIsVideo ? 420 : 340;
            int h = _vm.ActiveCallIsVideo ? 270 : 210;
            int x = work.X + work.Width - w - 24;
            int y = work.Y + work.Height - h - 24;
            AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
            _isAlwaysOnTop = true;
            ApplyAlwaysOnTop(true);
        }
        else
        {
            int w = _normalSize.Width > 380 ? _normalSize.Width : (_vm.ActiveCallIsVideo ? 920 : 430);
            int h = _normalSize.Height > 300 ? _normalSize.Height : (_vm.ActiveCallIsVideo ? 600 : 540);
            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = display.WorkArea;
            int x = work.X + Math.Max(20, (work.Width - w) / 2);
            int y = work.Y + Math.Max(20, (work.Height - h) / 2);
            AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        }
        UpdateCompactVisuals();
    }

    private void UpdateCompactVisuals()
    {
        var labelVis = _isCompactMode ? Visibility.Collapsed : Visibility.Visible;
        MuteLabelText.Visibility = labelVis;
        CameraLabelText.Visibility = labelVis;
        ScreenShareLabelText.Visibility = labelVis;
        HangupLabelText.Visibility = labelVis;
        CompactModeIcon.Glyph = _isCompactMode ? "\uE740" : "\uE944";
        ToolTipService.SetToolTip(CompactModeButton, _isCompactMode
            ? (Loc.IsEnglish ? "Expand call window" : "Expandir ventana de llamada")
            : (Loc.IsEnglish ? "Compact floating mode" : "Modo ventana compacta flotante"));
    }

    // --- Screen Share & Camera Switcher Menus ---

    private async void OnScreenShareButtonClick(object sender, RoutedEventArgs e)
    {
        var monitors = VideoCallService.ListMonitors();
        if (_vm.IsCallScreenSharing && monitors.Count <= 1)
        {
            await _vm.StopCallScreenShareAsync();
            return;
        }

        var flyout = new MenuFlyout();
        if (_vm.IsCallScreenSharing)
        {
            var stopItem = new MenuFlyoutItem
            {
                Text = Loc.IsEnglish ? "Stop sharing screen" : "Dejar de compartir pantalla",
                Icon = new FontIcon { Glyph = "\uE71A" }
            };
            stopItem.Click += async (_, _) => await _vm.StopCallScreenShareAsync();
            flyout.Items.Add(stopItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        foreach (var mon in monitors)
        {
            var target = mon;
            var item = new MenuFlyoutItem
            {
                Text = target.Name,
                Icon = new FontIcon { Glyph = "\uE7F4" }
            };
            item.Click += async (_, _) => await _vm.StartCallScreenShareAsync(target);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(ScreenShareButton);
    }

    private async void OnStopScreenShareClick(object sender, RoutedEventArgs e)
    {
        await _vm.StopCallScreenShareAsync();
    }

    private async void OnDevicesButtonClick(object sender, RoutedEventArgs e)
    {
        var cameras = await VideoCallService.ListCamerasAsync();
        var flyout = new MenuFlyout();

        var header = new MenuFlyoutItem
        {
            Text = Loc.IsEnglish ? "Cameras" : "Cámaras disponibles",
            IsEnabled = false
        };
        flyout.Items.Add(header);

        if (cameras.Count == 0)
        {
            flyout.Items.Add(new MenuFlyoutItem
            {
                Text = Loc.IsEnglish ? "No camera detected" : "No se detectó cámara",
                IsEnabled = false
            });
        }
        else
        {
            foreach (var cam in cameras)
            {
                var captured = cam;
                var item = new ToggleMenuFlyoutItem
                {
                    Text = captured.Name,
                    IsChecked = string.Equals(_vm.ActiveCameraId, captured.Id, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += async (_, _) => await _vm.SwitchCallCameraAsync(captured.Id);
                flyout.Items.Add(item);
            }
        }

        flyout.ShowAt(DevicesButton);
    }
}
