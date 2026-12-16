using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;
using ZapWin.Controls;
using ZapWin.Helpers;
using ZapWin.Models;
using ZapWin.Services;
using ZapWin.ViewModels;

namespace ZapWin;

public sealed class MessageBubbleTemplateSelector : DataTemplateSelector
{
    public DataTemplate? OutgoingTemplate { get; set; }
    public DataTemplate? IncomingTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item)
    {
        if (item is MessageItem msg)
        {
            return msg.FromMe ? OutgoingTemplate : IncomingTemplate;
        }
        return IncomingTemplate;
    }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}

public sealed partial class MainPage : Page
{
    private CallWindow? _callWindow;
    private bool _wasCallLive;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private MainWindow? _hostWindow;
    private WriteableBitmap? _remoteVideoBitmap;
    private WriteableBitmap? _localVideoBitmap;
    private bool _railIndicatorInitialized;
    private float _railIndicatorY;
    private MessageItem? _contextMenuMessage;
    private string? _contextSelectedText;
    private bool _reactionPickerExpanded;

    public MainPageViewModel Vm { get; } = new();

    public MainPage()
    {
        InitializeComponent();
        Loaded += OnPageLoaded;
        ActualThemeChanged += OnActualThemeChanged;
        Vm.ScrollToBottomRequested += OnScrollToBottomRequested;
        Vm.ScrollToMessageRequested += OnScrollToMessageRequested;
        Vm.TypingBubbleVisibilityChanged += OnTypingBubbleVisibilityChanged;
        Vm.LanguageChanged += OnLanguageChanged;
        Vm.ThemeChangeRequested += OnThemeChangeRequested;
        Vm.WindowMaterialChangeRequested += OnWindowMaterialChangeRequested;
        Vm.AcrylicOpacityChangeRequested += OnAcrylicOpacityChangeRequested;
        Vm.BringWindowToFrontRequested += OnBringWindowToFrontRequested;
        Vm.ExitApplicationRequested += OnExitApplicationRequested;
        Vm.LightboxVideoSourceChanged += OnLightboxVideoSourceChanged;
        Vm.LocalVideoFrameReady += OnLocalVideoFrameReady;
        Vm.RemoteVideoFrameReady += OnRemoteVideoFrameReady;
        Vm.PropertyChanged += OnVmPropertyChanged;
        WhatsAppTextFormatter.CustomLinkClicked += OnCustomMessageLinkClicked;

        NavRailGrid.Loaded += OnNavRailLoaded;
        NavRailGrid.SizeChanged += OnNavRailSizeChanged;

        ChatListResizer.ResizeDelta += OnChatListResizeDelta;
        ChatListResizer.ResizeCompleted += () => Vm.SavedChatListWidth = ChatsPaneColumn.Width.Value;
        ChatListResizer.ResetRequested += () =>
        {
            ChatsPaneColumn.Width = new GridLength(336);
            Vm.SavedChatListWidth = 336;
        };
    }

    private void OnChatListResizeDelta(double delta)
    {
        double next = Math.Clamp(ChatsPaneColumn.Width.Value + delta, 240.0, 560.0);
        ChatsPaneColumn.Width = new GridLength(next);
    }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InvertBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    public static bool InvertBool(bool value) => !value;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _hostWindow = e.Parameter as MainWindow;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Vm.UpdateEffectiveDarkTheme(ActualTheme == ElementTheme.Dark);
        await Vm.InitializeAsync(DispatcherQueue);
        ChatsPaneColumn.Width = new GridLength(Vm.SavedChatListWidth);
        UpdateFullScreenLoginLayout();
        Vm.UpdateEffectiveDarkTheme(ActualTheme == ElementTheme.Dark);
        UpdateRailSelectionIndicator(animate: false);
        ApplySurfaceMaterialOpacity();
        UpdateInfoPaneCompactLayout();
        if (Loc.IsEnglish) Loc.ApplyToVisualTree(this);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        Vm.UpdateEffectiveDarkTheme(ActualTheme == ElementTheme.Dark);
        UpdateRailSelectionIndicator(animate: false);
        ApplySurfaceMaterialOpacity();
    }

    private void OnNavRailLoaded(object sender, RoutedEventArgs e)
    {
        UpdateRailSelectionIndicator(animate: false);
    }

    private void OnNavRailSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateRailSelectionIndicator(animate: false);
    }

    private void UpdateRailSelectionIndicator(bool animate)
    {
        if (NavRailGrid is null || RailSelectionIndicator is null) return;

        Button[] allRailButtons =
        [
            NavChatsButton,
            NavArchivedButton,
            NavCallsButton,
            NavStatusesButton,
            NavStarredButton,
            NavCommunitiesButton,
            NavSettingsButton
        ];

        Button? targetBtn = Vm.ActiveSection switch
        {
            NavSection.Chats or NavSection.Unread => NavChatsButton,
            NavSection.Archived => NavArchivedButton,
            NavSection.Calls => NavCallsButton,
            NavSection.Statuses => NavStatusesButton,
            NavSection.Starred => NavStarredButton,
            NavSection.Communities => NavCommunitiesButton,
            NavSection.Settings or NavSection.Wallpaper => NavSettingsButton,
            _ => null
        };

        var activeBg = ActualTheme == ElementTheme.Dark
            ? new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x0F, 0x00, 0x00, 0x00));

        foreach (var btn in allRailButtons)
        {
            if (btn is null) continue;
            if (ReferenceEquals(btn, targetBtn))
            {
                btn.Background = activeBg;
            }
            else
            {
                btn.ClearValue(Control.BackgroundProperty);
            }
        }

        if (targetBtn is null || targetBtn.ActualHeight <= 0 || NavRailGrid.ActualHeight <= 0)
        {
            RailSelectionIndicator.Opacity = 0;
            return;
        }

        Windows.Foundation.Point pt;
        try
        {
            pt = targetBtn.TransformToVisual(NavRailGrid)
                .TransformPoint(new Windows.Foundation.Point(0, (targetBtn.ActualHeight - RailSelectionIndicator.Height) / 2.0));
        }
        catch
        {
            return;
        }

        float targetX = (float)pt.X;
        float targetY = (float)pt.Y;

        ElementCompositionPreview.SetIsTranslationEnabled(RailSelectionIndicator, true);
        var visual = ElementCompositionPreview.GetElementVisual(RailSelectionIndicator);
        visual.CenterPoint = new Vector3((float)(RailSelectionIndicator.Width / 2.0), (float)(RailSelectionIndicator.Height / 2.0), 0f);
        RailSelectionIndicator.Opacity = 1;

        if (!animate || !_railIndicatorInitialized || MathF.Abs(targetY - _railIndicatorY) < 0.5f)
        {
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.Properties.InsertVector3("Translation", new Vector3(targetX, targetY, 0f));
            visual.Scale = Vector3.One;
            _railIndicatorY = targetY;
            _railIndicatorInitialized = true;
            return;
        }

        var compositor = visual.Compositor;
        var duration = TimeSpan.FromMilliseconds(260);
        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.0f, 0.0f), new Vector2(0.0f, 1.0f));

        var translateAnim = compositor.CreateVector3KeyFrameAnimation();
        translateAnim.InsertKeyFrame(0.0f, new Vector3(targetX, _railIndicatorY, 0f));
        translateAnim.InsertKeyFrame(1.0f, new Vector3(targetX, targetY, 0f), easeOut);
        translateAnim.Duration = duration;

        float dist = MathF.Abs(targetY - _railIndicatorY);
        float stretchY = Math.Clamp(1.0f + dist / 52.0f, 1.35f, 3.0f);
        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(0.0f, Vector3.One);
        scaleAnim.InsertKeyFrame(0.30f, new Vector3(1f, stretchY, 1f), easeOut);
        scaleAnim.InsertKeyFrame(1.0f, Vector3.One, easeOut);
        scaleAnim.Duration = duration;

        visual.StartAnimation("Translation", translateAnim);
        visual.StartAnimation("Scale", scaleAnim);
        _railIndicatorY = targetY;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainPageViewModel.TitleBarSubtitle))
        {
            _hostWindow?.UpdateSubtitle(Vm.TitleBarSubtitle);
        }
        else if (e.PropertyName == nameof(MainPageViewModel.ActiveSection))
        {
            EmojiStickerFlyout.Hide();
            UpdateRailSelectionIndicator(animate: true);
            if (MainWorkspaceContentGrid is not null)
            {
                FluentMotion.AnimateTabCrossFade(MainWorkspaceContentGrid, slideY: 10f, durationMs: 190);
            }
        }
        else if (e.PropertyName is nameof(MainPageViewModel.IsInfoPaneOpen) or nameof(MainPageViewModel.ShowConversationView))
        {
            UpdateInfoPaneCompactLayout();
            ApplySurfaceMaterialOpacity();
            if (e.PropertyName == nameof(MainPageViewModel.IsInfoPaneOpen) && Vm.IsInfoPaneOpen && ChatInfoDrawer is not null)
            {
                FluentMotion.AnimateSlideInFromRight(ChatInfoDrawer, distance: 34f, durationMs: 240);
            }
        }
        else if (e.PropertyName == nameof(MainPageViewModel.IsChatSearchOpen))
        {
            if (Vm.IsChatSearchOpen && InChatSearchBorder is not null)
            {
                FluentMotion.AnimateSlideInFromTop(InChatSearchBorder, distance: 14f, durationMs: 200);
            }
        }
        else if (e.PropertyName == nameof(MainPageViewModel.ShowScrollToBottomButton))
        {
            if (Vm.ShowScrollToBottomButton && ScrollToBottomButton is not null)
            {
                FluentMotion.AnimatePopIn(ScrollToBottomButton, startScale: 0.72f, durationMs: 210, offsetY: 10f);
            }
        }
        else if (e.PropertyName == nameof(MainPageViewModel.IsFormatToolbarOpen))
        {
            if (Vm.IsFormatToolbarOpen && FormatToolbarBorder is not null)
            {
                FluentMotion.AnimateSlideInFromTop(FormatToolbarBorder, distance: 10f, durationMs: 170);
            }
        }
        else if (e.PropertyName == nameof(MainPageViewModel.ShowCommunitiesSidebar))
        {
            UIElement? target = Vm.ShowCommunitiesSidebar ? CommunitiesSidebarGrid : ChatsSidebarGrid;
            if (target is not null)
            {
                FluentMotion.AnimateTabCrossFade(target, slideY: 8f, durationMs: 175);
            }
        }
        else if (e.PropertyName == nameof(MainPageViewModel.ShowUpdateBanner))
        {
            if (Vm.ShowUpdateBanner && UpdateAvailableBanner is not null)
            {
                FluentMotion.AnimateSlideInFromTop(UpdateAvailableBanner, distance: 14f, durationMs: 220);
            }
        }
        else if (e.PropertyName == nameof(MainPageViewModel.ShowFullScreenLogin))
        {
            UpdateFullScreenLoginLayout();
        }
        else if (e.PropertyName == nameof(MainPageViewModel.ActiveCallPhase))
        {
            bool liveNow = Vm.IsCallLiveOrRinging;
            if (liveNow && !_wasCallLive)
            {
                _wasCallLive = true;
                OpenOrFocusCallWindow(reconfigureSize: true);
            }
            else if (!liveNow && _wasCallLive)
            {
                _wasCallLive = false;
                HideFloatingCallWindow();
            }
        }
    }

    private void OpenOrFocusCallWindow(bool reconfigureSize = false)
    {
        if (!Vm.IsCallLiveOrRinging) return;
        try
        {
            if (_callWindow is null)
            {
                var win = new CallWindow(Vm);
                win.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_callWindow, win))
                    {
                        _callWindow = null;
                    }
                };
                _callWindow = win;
            }
            else if (reconfigureSize)
            {
                _callWindow.ConfigureWindowSizeForCall(Vm.ActiveCallIsVideo);
            }
            _callWindow.ShowAndFocus();
        }
        catch (Exception ex)
        {
            App.LogCrash("OpenOrFocusCallWindow", ex);
            Vm.ErrorBannerMessage = $"No se pudo abrir la ventana de llamada: {ex.Message}";
        }
    }

    private void HideFloatingCallWindow()
    {
        try { _callWindow?.HideForCallEnd(); } catch { }
    }

    private void CloseFloatingCallWindow()
    {
        var win = _callWindow;
        _callWindow = null;
        try { win?.CloseCallWindow(); } catch { }
    }

    private void OnOpenCallWindowClick(object sender, RoutedEventArgs e)
    {
        OpenOrFocusCallWindow(reconfigureSize: false);
    }

    private void OnThemeChangeRequested(ElementTheme theme)
    {
        _hostWindow?.ApplyTheme(theme);
        Vm.UpdateEffectiveDarkTheme(ActualTheme == ElementTheme.Dark);
        ApplySurfaceMaterialOpacity();
    }

    private void OnWindowMaterialChangeRequested(string material, double acrylicOpacity)
    {
        _hostWindow?.ApplyWindowMaterial(material, acrylicOpacity);
        ApplySurfaceMaterialOpacity();
    }

    private void OnAcrylicOpacityChangeRequested(double opacity)
    {
        _hostWindow?.ApplyAcrylicOpacity(opacity);
        ApplySurfaceMaterialOpacity();
    }

    private void ApplySurfaceMaterialOpacity()
    {
        if (ChatsPaneBorder is null || ChatInfoDrawer is null || NavRailBorder is null || MainWorkspaceBorder is null)
        {
            return;
        }

        bool isHighContrast = false;
        try { isHighContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast; } catch { }

        if (isHighContrast)
        {
            ChatsPaneBorder.ClearValue(Border.BackgroundProperty);
            ChatInfoDrawer.ClearValue(Border.BackgroundProperty);
            NavRailBorder.ClearValue(Border.BackgroundProperty);
            MainWorkspaceBorder.ClearValue(Border.BackgroundProperty);
            return;
        }

        bool isDark = ActualTheme == ElementTheme.Dark;

        if (Vm.IsAcrylicMaterialSelected)
        {
            // Keep ChatsPaneBorder and ChatInfoDrawer 100% identical and live-coupled to the Acrylic Opacity slider.
            double op = Math.Clamp(Vm.AcrylicOpacityPercent / 100.0, 0.15, 0.95);
            byte paneAlpha = isDark
                ? (byte)Math.Round(10.0 + op * 96.0)
                : (byte)Math.Round(22.0 + op * 140.0);
            var paneColor = isDark
                ? Color.FromArgb(paneAlpha, 0x20, 0x20, 0x20)
                : Color.FromArgb(paneAlpha, 0xFF, 0xFF, 0xFF);
            var paneBrush = new SolidColorBrush(paneColor);

            ChatsPaneBorder.Background = paneBrush;
            ChatInfoDrawer.Background = paneBrush;

            byte railAlpha = isDark
                ? (byte)Math.Round(paneAlpha * 0.50)
                : (byte)Math.Round(paneAlpha * 0.14);
            NavRailBorder.Background = new SolidColorBrush(Color.FromArgb(railAlpha, 0x00, 0x00, 0x00));

            if (Vm.ShowConversationView)
            {
                // Transparent underneath VIEW A so ChatInfoDrawer sits directly over SystemBackdrop (zero double-tinting).
                MainWorkspaceBorder.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            }
            else
            {
                byte workAlpha = isDark
                    ? (byte)Math.Round(8.0 + op * 76.0)
                    : (byte)Math.Round(18.0 + op * 112.0);
                MainWorkspaceBorder.Background = new SolidColorBrush(isDark
                    ? Color.FromArgb(workAlpha, 0x18, 0x1B, 0x1E)
                    : Color.FromArgb(workAlpha, 0xF5, 0xF7, 0xF9));
            }
        }
        else
        {
            ChatsPaneBorder.ClearValue(Border.BackgroundProperty);
            ChatInfoDrawer.ClearValue(Border.BackgroundProperty);
            NavRailBorder.ClearValue(Border.BackgroundProperty);

            if (Vm.ShowConversationView)
            {
                // Keep VIEW A transparent so ChatInfoDrawer uses exact ChatListSurfaceBrush over Mica, identical to ChatsPaneBorder.
                MainWorkspaceBorder.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            }
            else
            {
                MainWorkspaceBorder.ClearValue(Border.BackgroundProperty);
            }
        }
    }

    private void OnConversationWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateInfoPaneCompactLayout();
    }

    private void UpdateFullScreenLoginLayout()
    {
        if (NavRailColumn is null || ChatsPaneColumn is null) return;
        if (Vm.ShowFullScreenLogin)
        {
            NavRailColumn.Width = new GridLength(0);
            ChatsPaneColumn.MinWidth = 0;
            ChatsPaneColumn.Width = new GridLength(0);
        }
        else
        {
            NavRailColumn.Width = new GridLength(58);
            ChatsPaneColumn.MinWidth = 240;
            ChatsPaneColumn.Width = new GridLength(Math.Clamp(Vm.SavedChatListWidth, 240.0, 560.0));
        }
    }

    private void UpdateInfoPaneCompactLayout()
    {
        if (ConversationWorkspaceGrid is null || ConversationChatPane is null || ChatInfoDrawer is null)
        {
            return;
        }

        double workspaceWidth = ConversationWorkspaceGrid.ActualWidth;
        if (workspaceWidth <= 0 && MainWorkspaceBorder is not null)
        {
            workspaceWidth = MainWorkspaceBorder.ActualWidth;
        }

        // Below 680px of workspace width, a 304px side drawer makes the chat cramped -> switch Info to full-width overlay.
        bool compact = Vm.ShowConversationView && Vm.IsInfoPaneOpen && workspaceWidth > 0 && workspaceWidth < 680.0;

        Vm.IsInfoPaneCompactOverlay = compact;
        ConversationChatPane.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(ChatInfoDrawer, compact ? 0 : 1);
        Grid.SetColumnSpan(ChatInfoDrawer, compact ? 2 : 1);
        ChatInfoDrawer.Width = compact ? double.NaN : 304.0;
        ChatInfoDrawer.BorderThickness = compact ? new Thickness(0) : new Thickness(1, 0, 0, 0);
    }

    private void OnFloatingHeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (MessagesTopSpacer is not null)
        {
            MessagesTopSpacer.Height = Math.Max(58.0, e.NewSize.Height + 14.0);
        }
    }

    private void OnFloatingComposerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (MessagesBottomSpacer is not null)
        {
            MessagesBottomSpacer.Height = Math.Max(82.0, e.NewSize.Height + 20.0);
        }
    }

    private void OnVoiceWaveformSeekRequested(double normalizedProgress)
    {
        Vm.SeekVoicePreview(normalizedProgress);
    }

    private void OnComposerTextBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Control ctrl)
        {
            ctrl.ApplyTemplate();
            DisablePlaceholderWrapping(ctrl);
        }
    }

    private static void DisablePlaceholderWrapping(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur is TextBlock tb && string.Equals(tb.Name, "PlaceholderTextContentPresenter", StringComparison.Ordinal))
            {
                tb.TextWrapping = TextWrapping.NoWrap;
                tb.TextTrimming = TextTrimming.CharacterEllipsis;
                tb.MaxLines = 1;
            }
            else if (cur is Border border && string.Equals(border.Name, "BorderElement", StringComparison.Ordinal) && border.Child is null)
            {
                // Hide the inner TextBox chrome completely so the floating composer reads as one seamless piece
                border.Visibility = Visibility.Collapsed;
            }
            else if (cur is ScrollViewer sv && string.Equals(sv.Name, "ContentElement", StringComparison.Ordinal))
            {
                // Keep internal TextBox ScrollViewer completely transparent when expanded & scrolling
                sv.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
            }
            int count = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < count; i++)
            {
                stack.Push(VisualTreeHelper.GetChild(cur, i));
            }
        }
    }
    private void OnBringWindowToFrontRequested() => _hostWindow?.BringToFront();
    private void OnExitApplicationRequested() => _hostWindow?.RequestExit();

    private MediaPlayer? _lightboxPlayer;
    private OpenedMediaSource? _lightboxOpenedSource;
    private CancellationTokenSource? _lightboxCts;
    private string? _lightboxSourcePath;
    private bool _lightboxFallbackTried;

    private void SetLightboxVideoStatus(string? message, bool showSpinner)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            LightboxVideoStatusRing.IsActive = false;
            LightboxVideoStatusRing.Visibility = Visibility.Collapsed;
            LightboxVideoStatusPill.Visibility = Visibility.Collapsed;
            return;
        }

        LightboxVideoStatusText.Text = message;
        LightboxVideoStatusRing.IsActive = showSpinner;
        LightboxVideoStatusRing.Visibility = showSpinner ? Visibility.Visible : Visibility.Collapsed;
        LightboxVideoStatusPill.Visibility = Visibility.Visible;
    }

    private void DisposeLightboxPlayer()
    {
        try
        {
            if (_lightboxPlayer is not null)
            {
                _lightboxPlayer.MediaOpened -= OnLightboxMediaOpened;
                _lightboxPlayer.MediaFailed -= OnLightboxMediaFailed;
                try { _lightboxPlayer.Pause(); } catch { }
                try { _lightboxPlayer.Source = null; } catch { }
            }
            try { LightboxVideoPlayer.SetMediaPlayer(null); } catch { }
            if (_lightboxPlayer is not null)
            {
                try { _lightboxPlayer.Dispose(); } catch { }
                _lightboxPlayer = null;
            }
            _lightboxOpenedSource?.Dispose();
            _lightboxOpenedSource = null;
        }
        catch
        {
            _lightboxPlayer = null;
            _lightboxOpenedSource = null;
        }
    }

    private void OnLightboxVideoSourceChanged(string? filePath)
    {
        CancelActiveVideoEditorOverlay();
        CloseYouTubeMiniPlayer();
        try { _lightboxCts?.Cancel(); _lightboxCts?.Dispose(); } catch { }
        _lightboxCts = null;
        DisposeLightboxPlayer();
        SetLightboxVideoStatus(null, showSpinner: false);

        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            _lightboxSourcePath = null;
            return;
        }

        _lightboxSourcePath = filePath;
        _lightboxFallbackTried = false;
        _lightboxCts = new CancellationTokenSource();
        var ct = _lightboxCts.Token;
        SetLightboxVideoStatus("Cargando vídeo…", showSpinner: true);

        // Defer one UI frame so LightboxVideoPlayer becomes Visible and creates its MediaPlayerPresenter
        _dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            if (ct.IsCancellationRequested || !Vm.IsLightboxOpen || !Vm.IsLightboxVideo) return;
            _ = OpenLightboxVideoAsync(filePath, ct);
        });
    }

    private async Task OpenLightboxVideoAsync(string playPath, CancellationToken ct)
    {
        try
        {
            var opened = await VideoTrimService.OpenMediaSourceAsync(playPath, ct);
            if (ct.IsCancellationRequested || !Vm.IsLightboxOpen || !Vm.IsLightboxVideo)
            {
                opened.Dispose();
                return;
            }

            DisposeLightboxPlayer();

            var player = new MediaPlayer
            {
                AutoPlay = false
            };
            _lightboxPlayer = player;
            _lightboxOpenedSource = opened;

            // Attach MediaPlayer to the visible MediaPlayerElement BEFORE setting Source
            LightboxVideoPlayer.SetMediaPlayer(player);
            player.MediaOpened += OnLightboxMediaOpened;
            player.MediaFailed += OnLightboxMediaFailed;
            player.Source = opened.Source;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.LogCrash("LightboxVideo.Open", ex, playPath);
            await TryLightboxVideoFallbackAsync(ex.Message, ct);
        }
    }

    private void OnLightboxMediaOpened(MediaPlayer sender, object args)
    {
        _dispatcher.TryEnqueue(async () =>
        {
            if (!ReferenceEquals(_lightboxPlayer, sender)) return;
            var ct = _lightboxCts?.Token ?? CancellationToken.None;
            try
            {
                var session = sender.PlaybackSession;
                if (session.NaturalVideoWidth == 0 && session.NaturalVideoHeight == 0)
                {
                    try { await Task.Delay(350, ct); } catch (OperationCanceledException) { return; }
                    if (!ReferenceEquals(_lightboxPlayer, sender)) return;

                    if (session.NaturalVideoWidth == 0 && session.NaturalVideoHeight == 0)
                    {
                        App.LogCrash("LightboxVideo.NoVideoTrack", null, $"Video sin pista decodificable (0x0): {_lightboxSourcePath}");
                        await TryLightboxVideoFallbackAsync("Códec sin soporte nativo", ct);
                        return;
                    }
                }

                SetLightboxVideoStatus(null, showSpinner: false);
                sender.Play();
            }
            catch (Exception ex)
            {
                App.LogCrash("LightboxVideo.OnMediaOpened", ex, _lightboxSourcePath);
            }
        });
    }

    private void OnLightboxMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        _dispatcher.TryEnqueue(async () =>
        {
            if (!ReferenceEquals(_lightboxPlayer, sender)) return;
            var ct = _lightboxCts?.Token ?? CancellationToken.None;
            var detail = $"{args.Error}: {args.ErrorMessage} ({args.ExtendedErrorCode?.Message})";
            App.LogCrash("LightboxVideo.MediaFailed", args.ExtendedErrorCode, $"{detail} | {_lightboxSourcePath}");
            await TryLightboxVideoFallbackAsync(detail, ct);
        });
    }

    private async Task TryLightboxVideoFallbackAsync(string reason, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !Vm.IsLightboxOpen || !Vm.IsLightboxVideo) return;

        if (!_lightboxFallbackTried && !string.IsNullOrEmpty(_lightboxSourcePath))
        {
            _lightboxFallbackTried = true;
            DisposeLightboxPlayer();
            SetLightboxVideoStatus("Preparando vídeo compatible…", showSpinner: true);

            try
            {
                var compatPath = await Task.Run(
                    () => VideoTrimService.CreateCompatiblePreviewMp4Async(_lightboxSourcePath, ct),
                    ct);
                if (ct.IsCancellationRequested || !Vm.IsLightboxOpen || !Vm.IsLightboxVideo) return;

                if (!string.IsNullOrEmpty(compatPath) && File.Exists(compatPath))
                {
                    await OpenLightboxVideoAsync(compatPath, ct);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                App.LogCrash("LightboxVideo.FallbackFailed", ex, $"{reason} | {_lightboxSourcePath}");
            }
        }

        if (Vm.IsLightboxOpen && Vm.IsLightboxVideo)
        {
            SetLightboxVideoStatus("No se pudo reproducir este vídeo aquí. Usa «Abrir externamente» arriba.", showSpinner: false);
        }
    }

    private ScrollViewer? _messagesScrollViewer;

    private void EnsureMessagesScrollViewerAttached()
    {
        if (_messagesScrollViewer is not null || MessagesListView is null) return;
        _messagesScrollViewer = FindDescendant<ScrollViewer>(MessagesListView);
        if (_messagesScrollViewer is not null)
        {
            _messagesScrollViewer.ViewChanged += OnMessagesScrollViewChanged;
            UpdateScrollToBottomVisibility();
        }
    }

    private void OnMessagesListViewLoaded(object sender, RoutedEventArgs e)
    {
        EnsureMessagesScrollViewerAttached();
    }

    private void OnMessagesListViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        EnsureMessagesScrollViewerAttached();
        UpdateScrollToBottomVisibility();
    }

    private void OnMessagesScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateScrollToBottomVisibility();
        if (!e.IsIntermediate &&
            _messagesScrollViewer is { ScrollableHeight: > 60, VerticalOffset: <= 24 } &&
            Vm.HasMoreOlderMessages &&
            !Vm.IsLoadingOlderMessages)
        {
            _ = Vm.LoadOlderMessagesAsync();
        }
    }

    private void UpdateScrollToBottomVisibility()
    {
        if (_messagesScrollViewer is null) return;
        double distanceFromBottom = _messagesScrollViewer.ScrollableHeight - _messagesScrollViewer.VerticalOffset;
        Vm.ShowScrollToBottomButton = _messagesScrollViewer.ScrollableHeight > 80 && distanceFromBottom > 110;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void OnScrollToBottomButtonClick(object sender, RoutedEventArgs e)
    {
        Vm.ShowScrollToBottomButton = false;
        OnScrollToBottomRequested(animate: true);
    }

    private void OnChatsContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not ChatItem chat) return;
        if (string.IsNullOrEmpty(chat.AvatarPath))
        {
            Vm.RequestChatAvatarIfNeeded(chat.Id);
        }
    }

    private void OnMessagesContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        EnsureMessagesScrollViewerAttached();
        if (args.InRecycleQueue || args.Item is not MessageItem msg || !msg.AnimateEntrance)
        {
            return;
        }
        msg.AnimateEntrance = false;
        var container = args.ItemContainer;
        if (container is null) return;

        try
        {
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(container, true);
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(container);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(
                new System.Numerics.Vector2(0.16f, 1.0f),
                new System.Numerics.Vector2(0.30f, 1.0f));

            var slideAnim = compositor.CreateVector3KeyFrameAnimation();
            slideAnim.InsertKeyFrame(0f, new System.Numerics.Vector3(0f, 26f, 0f));
            slideAnim.InsertKeyFrame(1f, System.Numerics.Vector3.Zero, ease);
            slideAnim.Duration = TimeSpan.FromMilliseconds(240);

            var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
            fadeAnim.InsertKeyFrame(0f, 0f);
            fadeAnim.InsertKeyFrame(1f, 1f, ease);
            fadeAnim.Duration = TimeSpan.FromMilliseconds(180);

            visual.StartAnimation("Translation", slideAnim);
            visual.StartAnimation("Opacity", fadeAnim);
        }
        catch
        {
        }
    }

    private void OnQuotedReplyClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string quotedId && !string.IsNullOrWhiteSpace(quotedId))
        {
            Vm.JumpToMessageById(quotedId);
        }
    }

    private void OnVoiceSpeedClick(object sender, RoutedEventArgs e) => Vm.CycleVoicePlaybackSpeed();

    private void OnLanguageChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            Loc.ApplyToVisualTree(this);
        });
    }

    private bool _typingDotsAnimating;

    private void OnTypingBubbleVisibilityChanged(bool visible)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (visible)
            {
                if (TypingIndicatorHost is not null && !_typingDotsAnimating)
                {
                    FluentMotion.AnimatePopIn(TypingIndicatorHost, startScale: 0.90f, durationMs: 200, offsetY: 8f);
                }
                if (TypingDot1 is not null && TypingDot2 is not null && TypingDot3 is not null)
                {
                    if (Vm.ShowTypingDots)
                    {
                        FluentMotion.StartTypingDotsAnimation(TypingDot1, TypingDot2, TypingDot3);
                    }
                    else
                    {
                        FluentMotion.StopTypingDotsAnimation(TypingDot1, TypingDot2, TypingDot3);
                    }
                }
                if (TypingMicIcon is not null)
                {
                    if (Vm.ShowTypingMic)
                    {
                        FluentMotion.StartMicPulseAnimation(TypingMicIcon);
                    }
                    else
                    {
                        FluentMotion.StopMicPulseAnimation(TypingMicIcon);
                    }
                }
                _typingDotsAnimating = true;

                // Gently reveal the typing bubble if the user is already near the bottom of the thread
                EnsureMessagesScrollViewerAttached();
                if (_messagesScrollViewer is not null)
                {
                    double distanceFromBottom = _messagesScrollViewer.ScrollableHeight - _messagesScrollViewer.VerticalOffset;
                    if (distanceFromBottom <= 140)
                    {
                        try
                        {
                            MessagesListView.UpdateLayout();
                            _messagesScrollViewer.ChangeView(null, _messagesScrollViewer.ScrollableHeight + 120, null, disableAnimation: false);
                        }
                        catch { }
                    }
                }
            }
            else
            {
                _typingDotsAnimating = false;
                if (TypingDot1 is not null && TypingDot2 is not null && TypingDot3 is not null)
                {
                    FluentMotion.StopTypingDotsAnimation(TypingDot1, TypingDot2, TypingDot3);
                }
                if (TypingMicIcon is not null)
                {
                    FluentMotion.StopMicPulseAnimation(TypingMicIcon);
                }
            }
        });
    }

    private void OnScrollToBottomRequested(bool animate)
    {
        if (Vm.Messages.Count > 0)
        {
            var last = Vm.Messages[^1];
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    EnsureMessagesScrollViewerAttached();
                    if (animate && _messagesScrollViewer is not null)
                    {
                        MessagesListView.UpdateLayout();
                        _messagesScrollViewer.ChangeView(null, _messagesScrollViewer.ScrollableHeight + 400, null, disableAnimation: false);
                    }
                    else
                    {
                        MessagesListView.ScrollIntoView(last);
                    }
                }
                catch
                {
                    try { MessagesListView.ScrollIntoView(last); } catch { }
                }
            });
        }
    }

    private void OnScrollToMessageRequested(MessageItem target)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                EnsureMessagesScrollViewerAttached();
                MessagesListView.ScrollIntoView(target, ScrollIntoViewAlignment.Default);
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    try
                    {
                        if (MessagesListView.ContainerFromItem(target) is ListViewItem container)
                        {
                            if (_messagesScrollViewer is not null)
                            {
                                var pt = container.TransformToVisual(MessagesListView)
                                    .TransformPoint(new Windows.Foundation.Point(0, 0));
                                double topObstruction = (FloatingHeaderHost?.ActualHeight ?? 58.0) + 24.0;
                                double desiredY = Math.Max(topObstruction, MessagesListView.ActualHeight * 0.36);
                                double delta = pt.Y - desiredY;
                                if (Math.Abs(delta) > 8.0)
                                {
                                    double nextOffset = Math.Clamp(
                                        _messagesScrollViewer.VerticalOffset + delta,
                                        0,
                                        _messagesScrollViewer.ScrollableHeight);
                                    _messagesScrollViewer.ChangeView(null, nextOffset, null, disableAnimation: false);
                                }
                            }
                            FlashMessageContainer(container);
                        }
                    }
                    catch { }
                });
            }
            catch { }
        });
    }

    private async void FlashMessageContainer(ListViewItem container)
    {
        try
        {
            var prevBg = container.Background;
            var prevRadius = container.CornerRadius;
            container.CornerRadius = new CornerRadius(10);
            container.Background = new SolidColorBrush(ActualTheme == ElementTheme.Dark
                ? Color.FromArgb(0x38, 0x25, 0xD3, 0x66)
                : Color.FromArgb(0x28, 0x00, 0xA8, 0x84));
            await Task.Delay(700);
            container.Background = prevBg;
            container.CornerRadius = prevRadius;
        }
        catch
        {
        }
    }

    private void OnInChatSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            if (shift)
            {
                Vm.NavigateSearchNext();
            }
            else
            {
                Vm.NavigateSearchPrevious();
            }
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            Vm.ToggleChatSearch();
            e.Handled = true;
        }
    }

    private void OnSearchShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Vm.ShowConversationView && !Vm.IsAppLocked)
        {
            args.Handled = true;
            Vm.ToggleChatSearch();
            if (Vm.IsChatSearchOpen)
            {
                InChatSearchBox.Focus(FocusState.Programmatic);
            }
        }
    }

    private void OnChatSearchShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!Vm.IsAppLocked)
        {
            args.Handled = true;
            ChatSearchBox.Focus(FocusState.Programmatic);
        }
    }

    private void OnNewChatShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!Vm.IsAppLocked)
        {
            args.Handled = true;
            OnNewDirectChatClick(this, new RoutedEventArgs());
        }
    }

    private void OnPrevChatShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!Vm.IsAppLocked)
        {
            args.Handled = true;
            Vm.SelectAdjacentChat(-1);
        }
    }

    private void OnNextChatShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!Vm.IsAppLocked)
        {
            args.Handled = true;
            Vm.SelectAdjacentChat(1);
        }
    }

    private void OnLockShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Vm.HasPinConfigured && !Vm.IsAppLocked)
        {
            args.Handled = true;
            Vm.LockApp();
            UnlockPinBox.Password = string.Empty;
            UnlockPinBox.Focus(FocusState.Programmatic);
        }
    }

    private void OnEscapeShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ReactionsDetailPopup.IsOpen)
        {
            args.Handled = true;
            ReactionsDetailPopup.IsOpen = false;
            return;
        }
        if (MessageContextPopup.IsOpen)
        {
            args.Handled = true;
            MessageContextPopup.IsOpen = false;
            return;
        }
        if (VideoEditorOverlay.Visibility == Visibility.Visible)
        {
            args.Handled = true;
            CancelActiveVideoEditorOverlay();
            return;
        }
        if (Vm.IsStatusViewerOpen)
        {
            args.Handled = true;
            Vm.CloseStatusViewer();
        }
        else if (Vm.IsLightboxOpen)
        {
            args.Handled = true;
            Vm.CloseLightbox();
        }
        else if (Vm.IsChatSearchOpen)
        {
            args.Handled = true;
            Vm.ToggleChatSearch();
        }
        else if (Vm.ShowWallpaperView)
        {
            args.Handled = true;
            Vm.CloseWallpaperPicker();
        }
        else if (Vm.ShowComposerContextBanner)
        {
            args.Handled = true;
            Vm.CancelComposerContext();
        }
    }

    private void OnWallpaperSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            if (fe.Tag is string key && !string.IsNullOrWhiteSpace(key))
            {
                Vm.SelectWallpaperColor(key);
            }
            else if (fe.DataContext is WallpaperSwatchItem swatch)
            {
                Vm.SelectWallpaperColor(swatch.Key);
            }
        }
    }

    private async void OnPickWallpaperImageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp", ".bmp" })
            {
                picker.FileTypeFilter.Add(ext);
            }
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !string.IsNullOrEmpty(file.Path))
            {
                Vm.SetCustomWallpaperFromFile(file.Path);
            }
        }
        catch
        {
        }
    }

    private void OnChatFilterSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem?.Tag is string tag && int.TryParse(tag, out var idx))
        {
            Vm.SelectedFilterIndex = idx;
        }
    }

    private void OnPairingMethodChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem?.Tag is string tag)
        {
            Vm.UsePhonePairing = string.Equals(tag, "phone", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void OnCopySelectedChatPhoneClick(object sender, RoutedEventArgs e)
    {
        var phone = Vm.SelectedChatPhoneOrJid;
        if (string.IsNullOrWhiteSpace(phone)) return;
        var dp = new DataPackage();
        dp.SetText(phone);
        Clipboard.SetContent(dp);
    }

    private void OnComposerTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            var text = tb.Text ?? string.Empty;
            int caret = tb.SelectionStart > 0 ? tb.SelectionStart : text.Length;
            Vm.UpdateMentionSuggestions(text, caret);
        }
    }

    private void OnComposerSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && (Vm.IsMentionPopupOpen || (Vm.SelectedChat?.IsGroup == true && (tb.Text?.Contains('@') ?? false))))
        {
            var text = tb.Text ?? string.Empty;
            Vm.UpdateMentionSuggestions(text, tb.SelectionStart);
        }
    }

    private void InsertMentionAndFocus(GroupMemberItem member)
    {
        var current = ComposerTextBox.Text ?? string.Empty;
        var (newText, newCaret) = Vm.ApplyMentionSuggestion(member, current);
        Vm.ComposerText = newText;
        ComposerTextBox.Text = newText;
        ComposerTextBox.SelectionStart = Math.Clamp(newCaret, 0, newText.Length);
        ComposerTextBox.SelectionLength = 0;
        ComposerTextBox.Focus(FocusState.Programmatic);
    }

    private void OnMentionSuggestionClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is GroupMemberItem member)
        {
            InsertMentionAndFocus(member);
        }
    }

    private async void OnComposerPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Vm.IsMentionPopupOpen && Vm.MentionSuggestions.Count > 0)
        {
            if (e.Key == VirtualKey.Down)
            {
                e.Handled = true;
                Vm.MoveMentionSelection(1);
                if (Vm.SelectedMentionIndex >= 0 && Vm.SelectedMentionIndex < Vm.MentionSuggestions.Count)
                {
                    MentionSuggestionsList.ScrollIntoView(Vm.MentionSuggestions[Vm.SelectedMentionIndex]);
                }
                return;
            }
            if (e.Key == VirtualKey.Up)
            {
                e.Handled = true;
                Vm.MoveMentionSelection(-1);
                if (Vm.SelectedMentionIndex >= 0 && Vm.SelectedMentionIndex < Vm.MentionSuggestions.Count)
                {
                    MentionSuggestionsList.ScrollIntoView(Vm.MentionSuggestions[Vm.SelectedMentionIndex]);
                }
                return;
            }
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                Vm.CloseMentionPopup();
                return;
            }
            if (e.Key is VirtualKey.Enter or VirtualKey.Tab)
            {
                e.Handled = true;
                int idx = Math.Clamp(Vm.SelectedMentionIndex, 0, Vm.MentionSuggestions.Count - 1);
                InsertMentionAndFocus(Vm.MentionSuggestions[idx]);
                return;
            }
        }

        // Rich-text keyboard shortcuts (Ctrl+B, Ctrl+I, Ctrl+Shift+X, Ctrl+E; ignore AltGr combinations)
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (ctrlDown && !altDown)
        {
            string? shortcutFormat = e.Key switch
            {
                VirtualKey.B when !shiftDown => "bold",
                VirtualKey.I when !shiftDown => "italic",
                VirtualKey.X when shiftDown => "strike",
                VirtualKey.E when !shiftDown => "inline_code",
                _ => null
            };
            if (shortcutFormat is not null)
            {
                e.Handled = true;
                ApplyComposerFormat(shortcutFormat);
                return;
            }
        }

        if (e.Key == VirtualKey.Enter)
        {
            bool shouldSend = Vm.EnterSends ? !shiftDown : ctrlDown;
            if (shouldSend)
            {
                e.Handled = true;
                if (Vm.CanSendMessage)
                {
                    await Vm.SendMessageAsync();
                }
            }
        }
    }

    private void OnApplyFormatClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string formatTag && !string.IsNullOrWhiteSpace(formatTag))
        {
            ApplyComposerFormat(formatTag);
        }
    }

    private void ApplyComposerFormat(string formatTag)
    {
        var text = ComposerTextBox.Text ?? string.Empty;
        int start = Math.Clamp(ComposerTextBox.SelectionStart, 0, text.Length);
        int length = Math.Clamp(ComposerTextBox.SelectionLength, 0, text.Length - start);

        string newText;
        int newSelStart;
        int newSelLength = 0;

        switch (formatTag)
        {
            case "bold":
            case "italic":
            case "strike":
            case "inline_code":
            case "mono":
            {
                string marker = formatTag switch
                {
                    "bold" => "*",
                    "italic" => "_",
                    "strike" => "~",
                    "inline_code" => "`",
                    _ => "```"
                };

                if (length == 0)
                {
                    newText = text.Insert(start, marker + marker);
                    newSelStart = start + marker.Length;
                }
                else
                {
                    var selected = text.Substring(start, length);
                    // Unwrap if markers are inside selection
                    if (selected.Length >= marker.Length * 2 &&
                        selected.StartsWith(marker, StringComparison.Ordinal) &&
                        selected.EndsWith(marker, StringComparison.Ordinal))
                    {
                        var inner = selected.Substring(marker.Length, selected.Length - marker.Length * 2);
                        newText = text[..start] + inner + text[(start + length)..];
                        newSelStart = start;
                        newSelLength = inner.Length;
                    }
                    // Unwrap if markers immediately surround selection
                    else if (start >= marker.Length &&
                             start + length + marker.Length <= text.Length &&
                             text.Substring(start - marker.Length, marker.Length) == marker &&
                             text.Substring(start + length, marker.Length) == marker)
                    {
                        newText = text[..(start - marker.Length)] + selected + text[(start + length + marker.Length)..];
                        newSelStart = start - marker.Length;
                        newSelLength = selected.Length;
                    }
                    else
                    {
                        // Keep leading/trailing spaces outside WhatsApp inline delimiters so formatting always activates
                        int lead = 0;
                        while (lead < selected.Length && selected[lead] == ' ') lead++;
                        int trail = 0;
                        while (trail < selected.Length - lead && selected[selected.Length - 1 - trail] == ' ') trail++;

                        if (lead + trail >= selected.Length)
                        {
                            newText = text.Insert(start + length, marker + marker);
                            newSelStart = start + length + marker.Length;
                        }
                        else
                        {
                            var leadSpaces = selected[..lead];
                            var core = selected.Substring(lead, selected.Length - lead - trail);
                            var trailSpaces = selected[(selected.Length - trail)..];
                            var wrapped = leadSpaces + marker + core + marker + trailSpaces;
                            newText = text[..start] + wrapped + text[(start + length)..];
                            newSelStart = start + lead + marker.Length;
                            newSelLength = core.Length;
                        }
                    }
                }
                break;
            }

            case "quote":
            case "bullet":
            case "numbered":
            {
                // Detect line separator used by WinUI TextBox (\r or \r\n or \n)
                string lineSep = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n"
                    : text.Contains('\r') ? "\r"
                    : "\n";

                int lineStart = start;
                while (lineStart > 0 && text[lineStart - 1] != '\r' && text[lineStart - 1] != '\n')
                {
                    lineStart--;
                }
                int selEnd = start + length;
                int lineEnd = selEnd;
                while (lineEnd < text.Length && text[lineEnd] != '\r' && text[lineEnd] != '\n')
                {
                    lineEnd++;
                }

                var block = text.Substring(lineStart, lineEnd - lineStart);
                var lines = block.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

                bool allAlreadyFormatted = formatTag switch
                {
                    "quote" => lines.All(l => l.StartsWith("> ", StringComparison.Ordinal)),
                    "bullet" => lines.All(l => l.StartsWith("- ", StringComparison.Ordinal)),
                    "numbered" => lines.All(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^\d+\.\s")),
                    _ => false
                };

                var transformed = new string[lines.Length];
                for (int i = 0; i < lines.Length; i++)
                {
                    if (allAlreadyFormatted)
                    {
                        transformed[i] = formatTag switch
                        {
                            "quote" => lines[i].Length >= 2 ? lines[i][2..] : lines[i],
                            "bullet" => lines[i].Length >= 2 ? lines[i][2..] : lines[i],
                            "numbered" => System.Text.RegularExpressions.Regex.Replace(lines[i], @"^\d+\.\s", string.Empty),
                            _ => lines[i]
                        };
                    }
                    else
                    {
                        transformed[i] = formatTag switch
                        {
                            "quote" => $"> {lines[i]}",
                            "bullet" => $"- {lines[i]}",
                            "numbered" => $"{i + 1}. {lines[i]}",
                            _ => lines[i]
                        };
                    }
                }

                var replacement = string.Join(lineSep, transformed);
                newText = text[..lineStart] + replacement + text[lineEnd..];
                newSelStart = lineStart + replacement.Length;
                newSelLength = 0;
                break;
            }

            default:
                return;
        }

        Vm.ComposerText = newText;
        ComposerTextBox.Text = newText;
        ComposerTextBox.Focus(FocusState.Programmatic);
        ComposerTextBox.SelectionStart = Math.Clamp(newSelStart, 0, newText.Length);
        ComposerTextBox.SelectionLength = Math.Clamp(newSelLength, 0, Math.Max(0, newText.Length - ComposerTextBox.SelectionStart));
    }

    private async void OnComposerPaste(object sender, TextControlPasteEventArgs e)
    {
        try
        {
            var data = Clipboard.GetContent();
            if (data.Contains(StandardDataFormats.Bitmap))
            {
                e.Handled = true;
                var streamRef = await data.GetBitmapAsync();
                using var stream = await streamRef.OpenReadAsync();
                string tempPath;
                try
                {
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    tempPath = Path.Combine(Path.GetTempPath(), $"zapwin_paste_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                    using var fs = new FileStream(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                    using var outStream = fs.AsRandomAccessStream();
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
                    encoder.SetSoftwareBitmap(softwareBitmap);
                    await encoder.FlushAsync();
                }
                catch
                {
                    stream.Seek(0);
                    var header = new byte[4];
                    var rawStream = stream.AsStreamForRead();
                    int n = await rawStream.ReadAsync(header.AsMemory(0, 4));
                    bool isBmp = n >= 2 && header[0] == (byte)'B' && header[1] == (byte)'M';
                    string ext = isBmp ? ".bmp" : ".png";
                    tempPath = Path.Combine(Path.GetTempPath(), $"zapwin_paste_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
                    using var fs = File.Create(tempPath);
                    if (n > 0) await fs.WriteAsync(header.AsMemory(0, n));
                    await rawStream.CopyToAsync(fs);
                }
                Vm.StageAttachmentFromFile(tempPath);
            }
            else if (data.Contains(StandardDataFormats.StorageItems))
            {
                var items = await data.GetStorageItemsAsync();
                if (items.FirstOrDefault() is StorageFile file && !string.IsNullOrEmpty(file.Path))
                {
                    e.Handled = true;
                    await HandleIncomingLocalAttachmentAsync(file.Path);
                }
            }
        }
        catch
        {
        }
    }

    private void OnConversationDragOver(object sender, DragEventArgs e)
    {
        if (Vm.ShowConversationView && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Adjuntar al chat";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void OnConversationDrop(object sender, DragEventArgs e)
    {
        if (!Vm.ShowConversationView || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (items.FirstOrDefault() is StorageFile file && !string.IsNullOrEmpty(file.Path))
            {
                await HandleIncomingLocalAttachmentAsync(file.Path);
            }
        }
        catch
        {
        }
    }

    private async void OnPickImageClick(object sender, RoutedEventArgs e) =>
        await PickAttachmentAsync([".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".mp4", ".mov", ".m4v", ".webm", ".mkv", ".avi"]);

    private async void OnTakeCameraPhotoClick(object sender, RoutedEventArgs e)
    {
        var cameras = await VideoCallService.ListCamerasAsync();
        if (cameras.Count == 0)
        {
            Vm.ErrorBannerMessage = Loc.IsEnglish ? "No webcam detected on this PC." : "No se detectó ninguna cámara web en este PC.";
            return;
        }

        Windows.Media.Capture.MediaCapture? capture = null;
        Windows.Media.Capture.Frames.MediaFrameReader? reader = null;
        WriteableBitmap? previewBitmap = null;
        byte[]? latestBgra = null;
        int latestW = 0, latestH = 0;
        byte[]? frozenBgra = null;
        int frozenW = 0, frozenH = 0;
        bool isFrozen = false;
        object frameLock = new();

        var previewImage = new Image
        {
            Stretch = Stretch.Uniform,
            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            RenderTransform = new ScaleTransform { ScaleX = -1 }
        };
        var statusLabel = new TextBlock
        {
            Text = Loc.IsEnglish ? "Starting camera…" : "Iniciando cámara…",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White)
        };
        var stage = new Border
        {
            Width = 460,
            Height = 320,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 22, 26)),
            Child = new Grid { Children = { previewImage, statusLabel } }
        };

        var cameraCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = cameras.Count > 1 ? Visibility.Visible : Visibility.Collapsed
        };
        foreach (var cam in cameras) cameraCombo.Items.Add(cam.Name);
        cameraCombo.SelectedIndex = 0;

        var snapBtn = new Button
        {
            Content = Loc.IsEnglish ? "Capture photo" : "Hacer foto",
            HorizontalAlignment = HorizontalAlignment.Center,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };

        var rootPanel = new StackPanel { Spacing = 10 };
        if (cameras.Count > 1) rootPanel.Children.Add(cameraCombo);
        rootPanel.Children.Add(stage);
        rootPanel.Children.Add(snapBtn);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.IsEnglish ? "Take photo" : "Tomar foto",
            Content = rootPanel,
            PrimaryButtonText = Loc.IsEnglish ? "Attach photo" : "Adjuntar foto",
            CloseButtonText = Loc.IsEnglish ? "Cancel" : "Cancelar",
            IsPrimaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Primary
        };

        async Task StopCamAsync()
        {
            var r = reader;
            reader = null;
            if (r is not null)
            {
                try { await r.StopAsync(); } catch { }
                try { r.Dispose(); } catch { }
            }
            var c = capture;
            capture = null;
            try { c?.Dispose(); } catch { }
        }

        async Task StartCamAsync(string deviceId)
        {
            await StopCamAsync();
            statusLabel.Visibility = Visibility.Visible;
            statusLabel.Text = Loc.IsEnglish ? "Starting camera…" : "Iniciando cámara…";
            try
            {
                var cap = new Windows.Media.Capture.MediaCapture();
                await cap.InitializeAsync(new Windows.Media.Capture.MediaCaptureInitializationSettings
                {
                    VideoDeviceId = deviceId,
                    StreamingCaptureMode = Windows.Media.Capture.StreamingCaptureMode.Video,
                    MemoryPreference = Windows.Media.Capture.MediaCaptureMemoryPreference.Cpu,
                    SharingMode = Windows.Media.Capture.MediaCaptureSharingMode.SharedReadOnly
                });
                var src = cap.FrameSources.Values.FirstOrDefault(s =>
                    s.Info.SourceKind == Windows.Media.Capture.Frames.MediaFrameSourceKind.Color)
                    ?? cap.FrameSources.Values.FirstOrDefault();
                if (src is null)
                {
                    cap.Dispose();
                    statusLabel.Text = Loc.IsEnglish ? "Camera stream unavailable" : "Flujo de cámara no disponible";
                    return;
                }
                var rdr = await cap.CreateFrameReaderAsync(src);
                rdr.AcquisitionMode = Windows.Media.Capture.Frames.MediaFrameReaderAcquisitionMode.Realtime;
                rdr.FrameArrived += (s, _) =>
                {
                    if (isFrozen) return;
                    using var fref = s.TryAcquireLatestFrame();
                    using var bmp = fref?.VideoMediaFrame?.SoftwareBitmap;
                    if (bmp is null) return;
                    Windows.Graphics.Imaging.SoftwareBitmap? conv = null;
                    try
                    {
                        var useBmp = bmp;
                        if (useBmp.BitmapPixelFormat != Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8 ||
                            useBmp.BitmapAlphaMode != Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied)
                        {
                            conv = Windows.Graphics.Imaging.SoftwareBitmap.Convert(
                                useBmp,
                                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
                            useBmp = conv;
                        }
                        int w = useBmp.PixelWidth, h = useBmp.PixelHeight;
                        var bytes = new byte[w * h * 4];
                        useBmp.CopyToBuffer(bytes.AsBuffer());
                        lock (frameLock)
                        {
                            latestBgra = bytes;
                            latestW = w;
                            latestH = h;
                        }
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (isFrozen) return;
                            statusLabel.Visibility = Visibility.Collapsed;
                            if (previewBitmap is null || previewBitmap.PixelWidth != w || previewBitmap.PixelHeight != h)
                            {
                                previewBitmap = new WriteableBitmap(w, h);
                                previewImage.Source = previewBitmap;
                            }
                            using var st = previewBitmap.PixelBuffer.AsStream();
                            st.Position = 0;
                            st.Write(bytes, 0, bytes.Length);
                            previewBitmap.Invalidate();
                        });
                    }
                    catch { }
                    finally { conv?.Dispose(); }
                };
                var stStatus = await rdr.StartAsync();
                if (stStatus != Windows.Media.Capture.Frames.MediaFrameReaderStartStatus.Success)
                {
                    rdr.Dispose();
                    cap.Dispose();
                    statusLabel.Text = Loc.IsEnglish ? "Unable to start camera" : "No se pudo iniciar la cámara";
                    return;
                }
                capture = cap;
                reader = rdr;
            }
            catch
            {
                statusLabel.Text = Loc.IsEnglish ? "Camera permission denied or busy" : "Cámara ocupada o sin permisos";
            }
        }

        cameraCombo.SelectionChanged += async (_, _) =>
        {
            if (cameraCombo.SelectedIndex >= 0 && cameraCombo.SelectedIndex < cameras.Count)
            {
                isFrozen = false;
                dialog.IsPrimaryButtonEnabled = false;
                snapBtn.Content = Loc.IsEnglish ? "Capture photo" : "Hacer foto";
                await StartCamAsync(cameras[cameraCombo.SelectedIndex].Id);
            }
        };

        snapBtn.Click += (_, _) =>
        {
            if (!isFrozen)
            {
                lock (frameLock)
                {
                    if (latestBgra is null || latestW <= 0 || latestH <= 0) return;
                    frozenBgra = (byte[])latestBgra.Clone();
                    frozenW = latestW;
                    frozenH = latestH;
                }
                isFrozen = true;
                dialog.IsPrimaryButtonEnabled = true;
                snapBtn.Content = Loc.IsEnglish ? "Retake" : "Repetir";
            }
            else
            {
                isFrozen = false;
                frozenBgra = null;
                dialog.IsPrimaryButtonEnabled = false;
                snapBtn.Content = Loc.IsEnglish ? "Capture photo" : "Hacer foto";
            }
        };

        _ = StartCamAsync(cameras[0].Id);
        var result = await dialog.ShowAsync();
        await StopCamAsync();

        if (result == ContentDialogResult.Primary && frozenBgra is not null && frozenW > 0 && frozenH > 0)
        {
            try
            {
                var tmpDir = Path.Combine(Path.GetTempPath(), "ZapWinCamera");
                Directory.CreateDirectory(tmpDir);
                var outPath = Path.Combine(tmpDir, $"camera_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.jpg");
                using (var fs = File.Open(outPath, FileMode.Create, FileAccess.ReadWrite))
                using (var ras = fs.AsRandomAccessStream())
                {
                    var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                        Windows.Graphics.Imaging.BitmapEncoder.JpegEncoderId, ras);
                    encoder.SetPixelData(
                        Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                        Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
                        (uint)frozenW,
                        (uint)frozenH,
                        96,
                        96,
                        frozenBgra);
                    await encoder.FlushAsync();
                }
                Vm.StageAttachmentFromFile(outPath);
            }
            catch
            {
            }
        }
    }

    private async void OnPickDocumentClick(object sender, RoutedEventArgs e) =>
        await PickAttachmentAsync(["*"], allowVideoTrimEditor: false);

    private async Task PickAttachmentAsync(string[] extensions, bool allowVideoTrimEditor = true)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !string.IsNullOrEmpty(file.Path))
            {
                if (allowVideoTrimEditor && VideoTrimService.IsVideoFile(file.Path))
                {
                    await OpenVideoTrimAndSendDialogAsync(file.Path);
                }
                else
                {
                    Vm.StageAttachmentFromFile(file.Path);
                }
            }
        }
        catch
        {
        }
    }

    private async Task HandleIncomingLocalAttachmentAsync(string filePath)
    {
        if (VideoTrimService.IsVideoFile(filePath))
        {
            await OpenVideoTrimAndSendDialogAsync(filePath);
        }
        else
        {
            Vm.StageAttachmentFromFile(filePath);
        }
    }

    private TaskCompletionSource<bool>? _videoEditorTcs;
    private Func<CancellationToken, Task<bool>>? _videoEditorConfirmHandler;
    private CancellationTokenSource? _videoEditorActionCts;
    private bool _videoEditorConfirmRunning;

    private async Task<bool> ShowVideoEditorOverlayAsync(
        string title,
        string primaryButtonText,
        UIElement content,
        Func<CancellationToken, Task<bool>> onConfirm,
        Action? onOpened = null)
    {
        CancelActiveVideoEditorOverlay();

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _videoEditorTcs = tcs;
        _videoEditorConfirmHandler = onConfirm;
        _videoEditorConfirmRunning = false;

        VideoEditorTitleText.Text = title;
        VideoEditorPrimaryButton.Content = primaryButtonText;
        VideoEditorPrimaryButton.IsEnabled = true;
        VideoEditorCancelButton.IsEnabled = true;
        VideoEditorBodyHost.Content = content;
        VideoEditorOverlay.Visibility = Visibility.Visible;

        // Trigger video loading on the next UI frame once the overlay & MediaPlayerElement are in the live main visual tree
        if (onOpened is not null)
        {
            _dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                if (VideoEditorOverlay.Visibility == Visibility.Visible && ReferenceEquals(_videoEditorTcs, tcs))
                {
                    onOpened();
                }
            });
        }

        try
        {
            return await tcs.Task;
        }
        finally
        {
            if (ReferenceEquals(_videoEditorTcs, tcs))
            {
                _videoEditorTcs = null;
                _videoEditorConfirmHandler = null;
                _videoEditorConfirmRunning = false;
                try { _videoEditorActionCts?.Cancel(); _videoEditorActionCts?.Dispose(); } catch { }
                _videoEditorActionCts = null;
                VideoEditorBodyHost.Content = null;
                VideoEditorOverlay.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async void OnVideoEditorPrimaryClick(object sender, RoutedEventArgs e)
    {
        if (_videoEditorConfirmRunning || _videoEditorConfirmHandler is null || _videoEditorTcs is null) return;
        _videoEditorConfirmRunning = true;
        VideoEditorPrimaryButton.IsEnabled = false;
        _videoEditorActionCts = new CancellationTokenSource();
        var ct = _videoEditorActionCts.Token;
        try
        {
            bool shouldClose = await _videoEditorConfirmHandler(ct);
            if (shouldClose)
            {
                _videoEditorTcs?.TrySetResult(true);
            }
            else
            {
                VideoEditorPrimaryButton.IsEnabled = true;
            }
        }
        catch (OperationCanceledException)
        {
            VideoEditorPrimaryButton.IsEnabled = true;
        }
        finally
        {
            _videoEditorConfirmRunning = false;
            try { _videoEditorActionCts?.Dispose(); } catch { }
            _videoEditorActionCts = null;
        }
    }

    private void OnVideoEditorCancelClick(object sender, RoutedEventArgs e) =>
        CancelActiveVideoEditorOverlay();

    private void CancelActiveVideoEditorOverlay()
    {
        try { _videoEditorActionCts?.Cancel(); } catch { }
        _videoEditorTcs?.TrySetResult(false);
    }

    private async Task OpenVideoTrimAndSendDialogAsync(string filePath, bool defaultAsGif = false)
    {
        if (Vm.SelectedChat is null || !File.Exists(filePath)) return;

        using var trimmer = new VideoTrimmerControl
        {
            MaxSelectionSeconds = null,
            IsMuted = defaultAsGif
        };

        var captionBox = new TextBox
        {
            FontFamily = new FontFamily("Segoe UI, Segoe UI Emoji"),
            PlaceholderText = "Añade un comentario (opcional)…",
            Text = Vm.ComposerText.Trim()
        };

        var muteCheck = new CheckBox
        {
            Content = "Silenciar audio",
            IsChecked = defaultAsGif
        };
        var gifCheck = new CheckBox
        {
            Content = "Enviar como GIF",
            IsChecked = defaultAsGif
        };
        ToolTipService.SetToolTip(gifCheck, "Disponible para fragmentos de hasta 7 segundos");

        void SyncGifEligibility()
        {
            bool canGif = trimmer.SelectedDurationSeconds <= 7.05;
            gifCheck.IsEnabled = canGif;
            if (!canGif && gifCheck.IsChecked == true)
            {
                gifCheck.IsChecked = false;
            }
        }

        trimmer.SelectionChanged += SyncGifEligibility;
        muteCheck.Checked += (_, _) => trimmer.IsMuted = true;
        muteCheck.Unchecked += (_, _) =>
        {
            if (gifCheck.IsChecked != true) trimmer.IsMuted = false;
        };
        gifCheck.Checked += (_, _) =>
        {
            muteCheck.IsChecked = true;
            trimmer.IsMuted = true;
        };

        var optionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        optionsRow.Children.Add(muteCheck);
        optionsRow.Children.Add(gifCheck);

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Visibility = Visibility.Collapsed
        };
        var statusLabel = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.8,
            Visibility = Visibility.Collapsed
        };

        var contentPanel = new StackPanel { Spacing = 10 };
        contentPanel.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(filePath),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        contentPanel.Children.Add(trimmer);
        contentPanel.Children.Add(optionsRow);
        contentPanel.Children.Add(captionBox);
        contentPanel.Children.Add(progressBar);
        contentPanel.Children.Add(statusLabel);

        string? preparedVideoPath = null;
        uint preparedDurationSecs = 0;
        bool sendAsGif = false;
        string? finalCaption = null;

        SyncGifEligibility();

        var confirmed = await ShowVideoEditorOverlayAsync(
            title: "Recortar y enviar vídeo",
            primaryButtonText: "Enviar vídeo",
            content: contentPanel,
            onConfirm: async ct =>
            {
                try
                {
                    trimmer.IsMuted = true;
                    progressBar.Visibility = Visibility.Visible;
                    progressBar.IsIndeterminate = false;
                    statusLabel.Text = "Preparando y recortando vídeo…";
                    statusLabel.Visibility = Visibility.Visible;

                    bool wantGif = gifCheck.IsChecked == true && trimmer.SelectedDurationSeconds <= 7.05;
                    bool wantMute = wantGif || muteCheck.IsChecked == true;
                    double start = trimmer.StartSeconds;
                    double end = trimmer.EndSeconds;
                    double total = trimmer.TotalDurationSeconds;

                    var progress = new Progress<double>(pct =>
                    {
                        _dispatcher.TryEnqueue(() =>
                        {
                            progressBar.Value = Math.Clamp(pct, 0, 100);
                            statusLabel.Text = $"Recortando vídeo… {pct:0}%";
                        });
                    });

                    preparedVideoPath = await VideoTrimService.TrimVideoAsync(
                        filePath, start, end, total, wantMute, progress, ct);
                    preparedDurationSecs = (uint)Math.Max(1, Math.Round(end - start));
                    sendAsGif = wantGif;
                    finalCaption = captionBox.Text.Trim();
                    return true;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    progressBar.Visibility = Visibility.Collapsed;
                    statusLabel.Text = ex.Message;
                    statusLabel.Visibility = Visibility.Visible;
                    return false;
                }
            },
            onOpened: () => _ = trimmer.LoadVideoAsync(filePath));

        if (confirmed && !string.IsNullOrEmpty(preparedVideoPath))
        {
            if (!string.IsNullOrEmpty(Vm.ComposerText) &&
                string.Equals(Vm.ComposerText.Trim(), finalCaption, StringComparison.Ordinal))
            {
                Vm.ComposerText = string.Empty;
            }
            await Vm.SendVideoFileAsync(
                preparedVideoPath,
                finalCaption,
                preparedDurationSecs,
                viewOnce: false,
                gifPlayback: sendAsGif);
        }
    }

    private async void OnCreatePollClick(object sender, RoutedEventArgs e)
    {
        var questionBox = new TextBox { Header = "Pregunta", PlaceholderText = "¿Qué plan hacemos hoy?" };
        var opt1Box = new TextBox { Header = "Opción 1", PlaceholderText = "Primera opción" };
        var opt2Box = new TextBox { Header = "Opción 2", PlaceholderText = "Segunda opción" };
        var opt3Box = new TextBox { Header = "Opción 3 (opcional)", PlaceholderText = "Tercera opción" };
        var opt4Box = new TextBox { Header = "Opción 4 (opcional)", PlaceholderText = "Cuarta opción" };
        var multiToggle = new ToggleSwitch { Header = "Permitir varias respuestas", IsOn = true, OnContent = "Sí", OffContent = "Solo una" };

        var panel = new StackPanel { Spacing = 10, Width = 380 };
        panel.Children.Add(questionBox);
        panel.Children.Add(opt1Box);
        panel.Children.Add(opt2Box);
        panel.Children.Add(opt3Box);
        panel.Children.Add(opt4Box);
        panel.Children.Add(multiToggle);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Crear encuesta",
            Content = panel,
            PrimaryButtonText = "Enviar encuesta",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            var options = new[] { opt1Box.Text, opt2Box.Text, opt3Box.Text, opt4Box.Text }
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!string.IsNullOrWhiteSpace(questionBox.Text) && options.Count >= 2)
            {
                await Vm.CreatePollAsync(questionBox.Text, options, multiToggle.IsOn);
            }
        }
    }

    private async void OnPollOptionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && ((fe.Tag as PollOptionItem) ?? (fe.DataContext as PollOptionItem)) is { } option)
        {
            await Vm.VotePollOptionAsync(option);
        }
    }

    private async void OnExportChatClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is null) return;
        try
        {
            var safeName = string.Concat(Vm.SelectedChat.Name.Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "chat";
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"ZapWin_{safeName}"
            };
            picker.FileTypeChoices.Add(Loc.IsEnglish ? "Text file (.txt)" : "Archivo de texto (.txt)", [".txt"]);
            picker.FileTypeChoices.Add(Loc.IsEnglish ? "ZIP archive with media (.zip)" : "Archivo ZIP con multimedia (.zip)", [".zip"]);
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSaveFileAsync();
            if (file is not null && !string.IsNullOrEmpty(file.Path))
            {
                bool includeMedia = file.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                await Vm.ExportSelectedChatToFileAsync(file.Path, includeMedia);
            }
        }
        catch (Exception ex)
        {
            Vm.ShowError(Loc.IsEnglish ? $"Could not export chat: {ex.Message}" : $"No se pudo exportar el chat: {ex.Message}");
        }
    }

    private async void OnSwitchAccountClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && ((fe.Tag as AccountProfile) ?? (fe.DataContext as AccountProfile)) is { } profile)
        {
            await Vm.SwitchAccountAsync(profile.Id);
        }
    }

    private async void OnAddAccountClick(object sender, RoutedEventArgs e)
    {
        var nameBox = new TextBox
        {
            Header = "Nombre para esta cuenta",
            PlaceholderText = "Ej. Trabajo, Personal 2…"
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Añadir cuenta de WhatsApp",
            Content = nameBox,
            PrimaryButtonText = "Crear y vincular",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };
        var res = await dialog.ShowAsync();
        if (res == ContentDialogResult.Primary)
        {
            await Vm.AddAccountAsync(nameBox.Text);
        }
    }

    private async void OnConfigurePinClick(object sender, RoutedEventArgs e)
    {
        var pinBox = new PasswordBox { Header = "Nuevo PIN (4 a 8 dígitos)", MaxLength = 8 };
        var confirmBox = new PasswordBox { Header = "Confirmar PIN", MaxLength = 8 };
        var panel = new StackPanel { Spacing = 10, Width = 320 };
        panel.Children.Add(pinBox);
        panel.Children.Add(confirmBox);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Configurar bloqueo con PIN",
            Content = panel,
            PrimaryButtonText = "Guardar PIN",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };

        var res = await dialog.ShowAsync();
        if (res == ContentDialogResult.Primary)
        {
            var p1 = pinBox.Password.Trim();
            var p2 = confirmBox.Password.Trim();
            if (p1.Length >= 4 && p1 == p2)
            {
                Vm.ConfigurePin(p1);
            }
        }
    }

    private void OnUnlockAppClick(object sender, RoutedEventArgs e)
    {
        if (Vm.TryUnlockWithPin(UnlockPinBox.Password))
        {
            UnlockPinBox.Password = string.Empty;
        }
    }

    private void OnUnlockPinKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            if (Vm.TryUnlockWithPin(UnlockPinBox.Password))
            {
                UnlockPinBox.Password = string.Empty;
            }
        }
    }

    private void OnEmojiStickerFlyoutOpened(object sender, object e)
    {
        if (Vm.EmojiEntries.Count == 0)
        {
            Vm.RefreshEmojiCatalog();
        }
        HighlightEmojiCategoryButton(ComposerEmojiCategoryBar, Vm.SelectedEmojiCategory);
        Vm.EnsureQuickStickersLoaded();
        Vm.EnsureSyncedStickersLoaded();
        if (EmojiStickerFlyoutRoot is not null)
        {
            FluentMotion.AnimateTabCrossFade(EmojiStickerFlyoutRoot, slideY: 10f, durationMs: 190);
        }
    }

    private void OnComposerEmojiCategoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string category && !string.IsNullOrWhiteSpace(category))
        {
            Vm.EmojiSearchQuery = string.Empty;
            Vm.SelectedEmojiCategory = category;
            HighlightEmojiCategoryButton(ComposerEmojiCategoryBar, category);
            ComposerEmojiScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);
            if (ComposerEmojiGridHost is not null)
            {
                FluentMotion.AnimateTabCrossFade(ComposerEmojiGridHost, slideY: 6f, durationMs: 140);
            }
        }
    }

    private void OnReactionEmojiCategoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string category && !string.IsNullOrWhiteSpace(category))
        {
            Vm.ReactionEmojiSearchQuery = string.Empty;
            Vm.SelectedReactionEmojiCategory = category;
            HighlightEmojiCategoryButton(ReactionEmojiCategoryBar, category);
            ReactionEmojiScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);
            if (ReactionEmojiRepeater is not null)
            {
                FluentMotion.AnimateTabCrossFade(ReactionEmojiRepeater, slideY: 6f, durationMs: 140);
            }
        }
    }

    private static void HighlightEmojiCategoryButton(StackPanel? bar, string activeCategory)
    {
        if (bar is null) return;
        Brush? activeBg = null;
        if (Application.Current.Resources.TryGetValue("SubtleFillColorSecondaryBrush", out var res) && res is Brush b)
        {
            activeBg = b;
        }
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var child in bar.Children)
        {
            if (child is Button btn)
            {
                bool isActive = string.Equals(btn.Tag as string, activeCategory, StringComparison.OrdinalIgnoreCase);
                btn.Background = isActive && activeBg is not null ? activeBg : transparent;
                btn.Opacity = isActive ? 1.0 : 0.72;
            }
        }
    }

    private void OnEmojiStickerFlyoutClosed(object sender, object e)
    {
        Vm.ReleasePickerMedia();
    }

    private void OnEmojiButtonClick(object sender, RoutedEventArgs e)
    {
        string? emoji = (sender as FrameworkElement)?.Tag as string
            ?? (sender as Button)?.Content as string;
        if (!string.IsNullOrEmpty(emoji))
        {
            Vm.RecordRecentEmoji(emoji);
            int pos = ComposerTextBox.SelectionStart;
            var current = Vm.ComposerText ?? string.Empty;
            if (pos >= 0 && pos <= current.Length)
            {
                Vm.ComposerText = current.Insert(pos, emoji);
                ComposerTextBox.SelectionStart = pos + emoji.Length;
            }
            else
            {
                Vm.InsertEmoji(emoji);
            }
        }
    }

    private async void OnEmojiStickerTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag as string ?? "emojis";
        EmojiTabPanel.Visibility = tag == "emojis" ? Visibility.Visible : Visibility.Collapsed;
        GifTabPanel.Visibility = tag == "gifs" ? Visibility.Visible : Visibility.Collapsed;
        StickerTabPanel.Visibility = tag == "stickers" ? Visibility.Visible : Visibility.Collapsed;

        UIElement activePanel = tag switch
        {
            "gifs" => GifTabPanel,
            "stickers" => StickerTabPanel,
            _ => EmojiTabPanel
        };
        FluentMotion.AnimateTabCrossFade(activePanel, slideY: 8f, durationMs: 175);

        if (tag == "stickers")
        {
            Vm.EnsureSyncedStickersLoaded();
        }
        else if (tag == "gifs" && Vm.HasKlipyApiKey && Vm.GifResults.Count == 0 && !Vm.IsSearchingGifs)
        {
            await Vm.SearchGifsAsync();
        }
    }

    private void OnStickerSubTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag as string ?? "recent";
        Vm.SelectedStickerSubTabIndex = tag switch
        {
            "favorites" => 1,
            "received" => 2,
            _ => 0
        };
        if (StickerCategoryGridHost is not null)
        {
            FluentMotion.AnimateTabCrossFade(StickerCategoryGridHost, slideY: 8f, durationMs: 165);
        }
    }

    private async void OnToggleFavoriteStickerClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string stickerId && !string.IsNullOrWhiteSpace(stickerId))
        {
            await Vm.ToggleFavoriteStickerAsync(stickerId);
        }
    }

    private void OnOpenKlipySettingsClick(object sender, RoutedEventArgs e)
    {
        EmojiStickerFlyout.Hide();
        Vm.OpenKlipySettings();
    }

    private async void OnSearchGifsClick(object sender, RoutedEventArgs e) =>
        await Vm.SearchGifsAsync();

    private async void OnGifSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await Vm.SearchGifsAsync();
        }
    }

    private async void OnGifItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string gifId && !string.IsNullOrWhiteSpace(gifId))
        {
            var sendTask = Vm.SendGifByIdAsync(gifId);
            EmojiStickerFlyout.Hide();
            await sendTask;
        }
    }

    private async void OnPickLocalGifClick(object sender, RoutedEventArgs e)
    {
        EmojiStickerFlyout.Hide();
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            picker.FileTypeFilter.Add(".gif");
            picker.FileTypeFilter.Add(".mp4");
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !string.IsNullOrEmpty(file.Path))
            {
                if (VideoTrimService.IsVideoFile(file.Path))
                {
                    await OpenVideoTrimAndSendDialogAsync(file.Path, defaultAsGif: true);
                }
                else
                {
                    await Vm.SendLocalGifAsync(file.Path);
                }
            }
        }
        catch
        {
        }
    }

    private async void OnStickerItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            if (fe.Tag is string stickerId && !string.IsNullOrWhiteSpace(stickerId))
            {
                var sendTask = Vm.SendStickerByIdAsync(stickerId);
                EmojiStickerFlyout.Hide();
                await sendTask;
            }
            else if (fe.DataContext is StickerPackItem sticker)
            {
                var sendTask = Vm.SendStickerAsync(sticker);
                EmojiStickerFlyout.Hide();
                await sendTask;
            }
        }
    }

    private async void OnRemoveSyncedStickerClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string stickerId && !string.IsNullOrWhiteSpace(stickerId))
        {
            await Vm.RemoveSyncedStickerAsync(stickerId);
        }
    }

    private async void OnSaveStickerMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MessageItem msg)
        {
            await Vm.SaveStickerFromMessageAsync(msg);
        }
    }

    private async void OnCreateStickerStudioClick(object sender, RoutedEventArgs e)
    {
        EmojiStickerFlyout.Hide();
        if (Vm.SelectedChat is null) return;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".mp4", ".mov", ".webm", ".mkv", ".avi", ".m4v" })
            {
                picker.FileTypeFilter.Add(ext);
            }
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is null || string.IsNullOrEmpty(file.Path)) return;

            if (VideoTrimService.IsAnimatedStickerSource(file.Path))
            {
                await OpenVideoStickerEditorAsync(file.Path);
            }
            else
            {
                await OpenImageStickerEditorAsync(file.Path);
            }
        }
        catch (Exception ex)
        {
            Vm.ShowError($"No se pudo abrir el creador de stickers: {ex.Message}");
        }
    }

    private async void OnPickVideoStickerClick(object sender, RoutedEventArgs e)
    {
        EmojiStickerFlyout.Hide();
        if (Vm.SelectedChat is null) return;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
            foreach (var ext in new[] { ".mp4", ".mov", ".webm", ".mkv", ".avi", ".m4v", ".gif" }) picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is null || string.IsNullOrEmpty(file.Path)) return;

            await OpenVideoStickerEditorAsync(file.Path);
        }
        catch (Exception ex)
        {
            Vm.ShowError($"No se pudo preparar el sticker desde vídeo: {ex.Message}");
        }
    }

    private async Task OpenVideoStickerEditorAsync(string filePath)
    {
        bool isGif = filePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
        using var trimmer = new VideoTrimmerControl
        {
            MaxSelectionSeconds = 5.0,
            IsMuted = isGif
        };

        var audioCheck = new CheckBox
        {
            Content = "Incluir audio del vídeo (sticker con audio)",
            IsChecked = !isGif
        };
        var cropCheck = new CheckBox
        {
            Content = "Recortar a cuadrado 1:1 (rellenar todo el sticker)",
            IsChecked = false
        };

        audioCheck.Checked += (_, _) => trimmer.IsMuted = false;
        audioCheck.Unchecked += (_, _) => trimmer.IsMuted = true;
        cropCheck.Checked += (_, _) => trimmer.ShowSquareCropGuide = true;
        cropCheck.Unchecked += (_, _) => trimmer.ShowSquareCropGuide = false;

        var packBox = new TextBox
        {
            FontFamily = new FontFamily("Segoe UI, Segoe UI Emoji"),
            Header = "Nombre del paquete",
            PlaceholderText = "Ej. Mis stickers",
            Text = Vm.LastStickerPackName
        };
        var authorBox = new TextBox
        {
            FontFamily = new FontFamily("Segoe UI, Segoe UI Emoji"),
            Header = "Autor / Creador",
            PlaceholderText = "Ej. Tu nombre",
            Text = Vm.LastStickerAuthor
        };

        var metaGrid = new Grid { ColumnSpacing = 10 };
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(packBox, 0);
        Grid.SetColumn(authorBox, 1);
        metaGrid.Children.Add(packBox);
        metaGrid.Children.Add(authorBox);

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(filePath),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        panel.Children.Add(trimmer);
        panel.Children.Add(audioCheck);
        panel.Children.Add(cropCheck);
        panel.Children.Add(metaGrid);

        if (VideoTrimService.FindFfmpegPath() is null)
        {
            panel.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Warning,
                Title = "Se requiere FFmpeg",
                Message = "Instala FFmpeg (winget install Gyan.FFmpeg) para convertir vídeos en stickers animados."
            });
        }

        var confirmed = await ShowVideoEditorOverlayAsync(
            title: "Crear sticker animado desde vídeo",
            primaryButtonText: "Crear y enviar",
            content: panel,
            onConfirm: _ => Task.FromResult(true),
            onOpened: () => _ = trimmer.LoadVideoAsync(filePath));

        if (confirmed)
        {
            double start = trimmer.StartSeconds;
            double dur = Math.Clamp(trimmer.SelectedDurationSeconds, 0.5, 5.0);
            var pack = packBox.Text.Trim();
            var author = authorBox.Text.Trim();
            Vm.LastStickerPackName = pack;
            Vm.LastStickerAuthor = author;
            await Vm.SendVideoStickerAsync(
                filePath,
                start,
                dur,
                audioCheck.IsChecked == true,
                cropCheck.IsChecked == true,
                string.IsNullOrEmpty(pack) ? null : pack,
                string.IsNullOrEmpty(author) ? null : author);
        }
    }

    private async void OnPickCustomStickerClick(object sender, RoutedEventArgs e)
    {
        EmojiStickerFlyout.Hide();
        if (Vm.SelectedChat is null) return;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (var ext in new[] { ".webp", ".png", ".jpg", ".jpeg", ".bmp" }) picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is null || string.IsNullOrEmpty(file.Path)) return;

            await OpenImageStickerEditorAsync(file.Path);
        }
        catch (Exception ex)
        {
            Vm.ShowError($"No se pudo preparar el sticker: {ex.Message}");
        }
    }

    private async Task OpenImageStickerEditorAsync(string filePath)
    {
        var previewImage = new Image
        {
            Width = 176,
            Height = 176,
            Stretch = Stretch.Uniform
        };
        try
        {
            var bmp = new BitmapImage { DecodePixelWidth = 352 };
            bmp.UriSource = new Uri(filePath);
            previewImage.Source = bmp;
        }
        catch
        {
        }

        // Checkerboard-inspired neutral sticker preview stage (exact 1:1 512x512 aspect)
        var previewCard = new Border
        {
            Width = 184,
            Height = 184,
            Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 0x25, 0xD3, 0x66)),
            Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)),
            Child = new Border
            {
                CornerRadius = new CornerRadius(10),
                Child = previewImage
            }
        };

        var cropCheck = new CheckBox
        {
            Content = "Recortar a cuadrado 1:1 (rellenar todo el sticker 512×512)",
            IsChecked = false
        };
        cropCheck.Checked += (_, _) => previewImage.Stretch = Stretch.UniformToFill;
        cropCheck.Unchecked += (_, _) => previewImage.Stretch = Stretch.Uniform;

        var packBox = new TextBox
        {
            FontFamily = new FontFamily("Segoe UI, Segoe UI Emoji"),
            Header = "Nombre del paquete",
            PlaceholderText = "Ej. Mis stickers",
            Text = Vm.LastStickerPackName
        };
        var authorBox = new TextBox
        {
            FontFamily = new FontFamily("Segoe UI, Segoe UI Emoji"),
            Header = "Autor / Creador",
            PlaceholderText = "Ej. Tu nombre",
            Text = Vm.LastStickerAuthor
        };
        var metaGrid = new Grid { ColumnSpacing = 10 };
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(packBox, 0);
        Grid.SetColumn(authorBox, 1);
        metaGrid.Children.Add(packBox);
        metaGrid.Children.Add(authorBox);

        string? pickedAudioPath = null;
        var audioStatus = new TextBlock
        {
            Text = "Sin audio adjunto (opcional, máx. 10 s)",
            FontSize = 12,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap
        };
        var clearAudioBtn = new Button
        {
            Content = "Quitar audio",
            Visibility = Visibility.Collapsed
        };
        var pickAudioBtn = new Button { Content = "Añadir audio (opcional)…" };
        pickAudioBtn.Click += async (_, _) =>
        {
            try
            {
                var audPicker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
                foreach (var ext in new[] { ".ogg", ".opus", ".mp3", ".m4a", ".wav", ".mp4" }) audPicker.FileTypeFilter.Add(ext);
                InitializeWithWindow.Initialize(audPicker, App.WindowHandle);
                var af = await audPicker.PickSingleFileAsync();
                if (af is not null && !string.IsNullOrEmpty(af.Path))
                {
                    pickedAudioPath = af.Path;
                    audioStatus.Text = $"🔊 Audio: {af.Name}";
                    clearAudioBtn.Visibility = Visibility.Visible;
                }
            }
            catch
            {
            }
        };
        clearAudioBtn.Click += (_, _) =>
        {
            pickedAudioPath = null;
            audioStatus.Text = "Sin audio adjunto (opcional, máx. 10 s)";
            clearAudioBtn.Visibility = Visibility.Collapsed;
        };

        var audioBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        audioBtns.Children.Add(pickAudioBtn);
        audioBtns.Children.Add(clearAudioBtn);

        var panel = new StackPanel { Spacing = 10, Width = 440 };
        panel.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(filePath),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        panel.Children.Add(previewCard);
        panel.Children.Add(cropCheck);
        panel.Children.Add(metaGrid);
        panel.Children.Add(audioBtns);
        panel.Children.Add(audioStatus);

        var dialog = new ContentDialog
        {
            Title = "Crear sticker desde imagen",
            Content = panel,
            PrimaryButtonText = "Crear y enviar",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var pack = packBox.Text.Trim();
            var author = authorBox.Text.Trim();
            Vm.LastStickerPackName = pack;
            Vm.LastStickerAuthor = author;
            await Vm.SendCustomStickerFileAsync(
                filePath,
                pickedAudioPath,
                string.IsNullOrEmpty(pack) ? null : pack,
                string.IsNullOrEmpty(author) ? null : author,
                cropSquare: cropCheck.IsChecked == true);
        }
    }

    private async void OnSendLocationClick(object sender, RoutedEventArgs e)
    {
        GeoSpot? parsedSpot = null;

        var inputBox = new TextBox
        {
            Header = "Coordenadas, enlace de Google/Apple/OSM Maps o nombre de lugar",
            PlaceholderText = "Ej. 40.41678, -3.70379 o https://maps.google.com/…"
        };
        var nameBox = new TextBox
        {
            Header = "Nombre del lugar (opcional)",
            PlaceholderText = "Ej. Puerta del Sol, Oficina…"
        };
        var addressBox = new TextBox
        {
            Header = "Dirección (opcional)",
            PlaceholderText = "Calle, ciudad…"
        };
        var statusLabel = new TextBlock
        {
            FontSize = 12,
            Text = "Introduce coordenadas, pega un enlace de mapa o detecta tu ubicación actual.",
            TextWrapping = TextWrapping.Wrap
        };

        var detectBtn = new Button { Content = "Detectar mi ubicación actual" };
        var searchPlaceBtn = new Button { Content = "Buscar lugar" };

        void UpdateParsed(GeoSpot? spot, string? message = null)
        {
            parsedSpot = spot;
            if (spot is not null)
            {
                statusLabel.Text = $"✓ Ubicación lista: {spot.CoordinatesText}";
                if (!string.IsNullOrWhiteSpace(spot.Name) && string.IsNullOrWhiteSpace(nameBox.Text))
                {
                    nameBox.Text = spot.Name;
                }
                if (!string.IsNullOrWhiteSpace(spot.Address) && string.IsNullOrWhiteSpace(addressBox.Text))
                {
                    addressBox.Text = spot.Address;
                }
            }
            else
            {
                statusLabel.Text = message ?? "No se reconocieron coordenadas válidas en el texto.";
            }
        }

        inputBox.TextChanged += (_, _) =>
        {
            var offline = LocationHelper.ParseOffline(inputBox.Text);
            if (offline is not null) UpdateParsed(offline);
        };

        detectBtn.Click += async (_, _) =>
        {
            detectBtn.IsEnabled = false;
            statusLabel.Text = "Obteniendo ubicación de Windows…";
            var (spot, err) = await LocationHelper.TryGetCurrentLocationAsync();
            detectBtn.IsEnabled = true;
            if (spot is not null)
            {
                inputBox.Text = spot.CoordinatesText;
                UpdateParsed(spot);
            }
            else
            {
                UpdateParsed(null, err);
            }
        };

        searchPlaceBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(inputBox.Text)) return;
            searchPlaceBtn.IsEnabled = false;
            statusLabel.Text = "Buscando lugar en OpenStreetMap…";
            var spot = await LocationHelper.SearchPlaceAsync(inputBox.Text);
            searchPlaceBtn.IsEnabled = true;
            if (spot is not null)
            {
                inputBox.Text = spot.CoordinatesText;
                nameBox.Text = spot.Name ?? nameBox.Text;
                addressBox.Text = spot.Address ?? addressBox.Text;
                UpdateParsed(spot);
            }
            else
            {
                UpdateParsed(null, "No se encontró ese lugar. Prueba con coordenadas (ej. 40.4168, -3.7038).");
            }
        };

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        btnRow.Children.Add(detectBtn);
        btnRow.Children.Add(searchPlaceBtn);

        var panel = new StackPanel { Spacing = 10, Width = 400 };
        panel.Children.Add(btnRow);
        panel.Children.Add(inputBox);
        panel.Children.Add(nameBox);
        panel.Children.Add(addressBox);
        panel.Children.Add(statusLabel);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Enviar ubicación",
            Content = panel,
            PrimaryButtonText = "Enviar ubicación",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            parsedSpot ??= LocationHelper.ParseOffline(inputBox.Text);
            if (parsedSpot is not null)
            {
                await Vm.SendLocationAsync(
                    parsedSpot.Latitude,
                    parsedSpot.Longitude,
                    string.IsNullOrWhiteSpace(nameBox.Text) ? parsedSpot.Name : nameBox.Text,
                    string.IsNullOrWhiteSpace(addressBox.Text) ? parsedSpot.Address : addressBox.Text);
            }
            else
            {
                Vm.ShowError("No se pudieron interpretar las coordenadas de ubicación.");
            }
        }
    }

    private async void OnLocationCardClick(object sender, RoutedEventArgs e)
    {
        MessageItem? msg = null;
        if (sender is FrameworkElement fe)
        {
            if (fe.Tag is string msgId)
            {
                msg = Vm.Messages.FirstOrDefault(m => m.Id == msgId);
            }
            msg ??= fe.DataContext as MessageItem;
        }
        if (msg?.Latitude is double lat && msg.Longitude is double lng)
        {
            var url = new GeoSpot(lat, lng).OpenStreetMapUrl;
            try { await Launcher.LaunchUriAsync(new Uri(url)); } catch { }
        }
    }

    private void OnOpenStatusStoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string statusId && !string.IsNullOrWhiteSpace(statusId))
        {
            Vm.OpenStatusStory(statusId);
        }
    }

    private async void OnPostTextStatusClick(object sender, RoutedEventArgs e)
    {
        var textBox = new TextBox
        {
            Header = "Texto del estado",
            PlaceholderText = "Escribe algo para tus contactos (visible 24h)…",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 90
        };
        var colorBox = new ComboBox
        {
            Header = "Color de fondo",
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var colors = new (string Label, uint Argb)[]
        {
            ("Verde WhatsApp", 0xFF005C4B),
            ("Azul océano", 0xFF1F4E79),
            ("Morado intenso", 0xFF6B2D5C),
            ("Coral cálido", 0xFFC0483E),
            ("Gris pizarra", 0xFF263238),
            ("Verde esmeralda", 0xFF1B7A43)
        };
        foreach (var c in colors) colorBox.Items.Add(c.Label);

        var panel = new StackPanel { Spacing = 12, Width = 380 };
        panel.Children.Add(textBox);
        panel.Children.Add(colorBox);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Publicar estado de texto",
            Content = panel,
            PrimaryButtonText = "Publicar",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(textBox.Text))
        {
            var idx = Math.Clamp(colorBox.SelectedIndex, 0, colors.Length - 1);
            await Vm.PostTextStatusAsync(textBox.Text, colors[idx].Argb);
        }
    }

    private async void OnPostImageStatusClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp" }) picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is null || string.IsNullOrEmpty(file.Path)) return;

            var capBox = new TextBox
            {
                Header = "Comentario (opcional)",
                PlaceholderText = "Añade un texto a tu estado…"
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Publicar estado con foto",
                Content = capBox,
                PrimaryButtonText = "Publicar",
                CloseButtonText = "Cancelar",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                await Vm.PostImageStatusAsync(file.Path, capBox.Text);
            }
        }
        catch
        {
        }
    }

    private async void OnStarMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MessageItem msg)
        {
            await Vm.ToggleStarMessageAsync(msg);
        }
    }

    private async void OnForwardMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not MessageItem msg) return;
        await ForwardMessageDialogAsync(msg);
    }

    private async Task ForwardMessageDialogAsync(MessageItem msg)
    {
        var candidates = Vm.GetForwardCandidateChats();
        if (candidates.Count == 0) return;

        var pickerList = new ListView
        {
            ItemsSource = candidates,
            DisplayMemberPath = nameof(ChatItem.Name),
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 320,
            SelectedIndex = 0
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Reenviar mensaje a…",
            Content = pickerList,
            PrimaryButtonText = "Reenviar",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };

        var res = await dialog.ShowAsync();
        if (res == ContentDialogResult.Primary && pickerList.SelectedItem is ChatItem targetChat)
        {
            await Vm.ForwardMessageToChatAsync(msg, targetChat);
        }
    }

    private static string FormatReceiptTime(long? unixSecs)
    {
        if (!unixSecs.HasValue || unixSecs.Value <= 0) return string.Empty;
        var dt = DateTimeOffset.FromUnixTimeSeconds(unixSecs.Value).ToLocalTime();
        var today = DateTimeOffset.Now.Date;
        if (dt.Date == today) return $"Hoy, {dt:HH:mm}";
        if (dt.Date == today.AddDays(-1)) return $"Ayer, {dt:HH:mm}";
        return dt.ToString("dd/MM/yyyy HH:mm");
    }

    private async void OnMessageInfoMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not MessageItem msg) return;
        await ShowMessageInfoDialogAsync(msg);
    }

    private async Task ShowMessageInfoDialogAsync(MessageItem msg)
    {

        var receipts = msg.FromMe
            ? await Vm.GetMessageReceiptsAsync(msg)
            : [];

        var dt = msg.Timestamp > 0
            ? DateTimeOffset.FromUnixTimeSeconds(msg.Timestamp).ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss")
            : "Desconocida";

        var panel = new StackPanel { Spacing = 12, Width = 380 };

        // Message preview header
        var previewBorder = new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            CornerRadius = new CornerRadius(8),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]
        };
        var previewText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(msg.Text) ? $"[{msg.Kind}]" : msg.Text,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap
        };
        previewBorder.Child = previewText;
        panel.Children.Add(previewBorder);

        if (msg.FromMe)
        {
            var playedList = receipts.Where(r => r.PlayedTs is > 0).ToList();
            var readList = receipts.Where(r => r.ReadTs is > 0 && !(r.PlayedTs is > 0)).ToList();
            var deliveredList = receipts.Where(r => r.DeliveredTs is > 0 && !(r.ReadTs is > 0) && !(r.PlayedTs is > 0)).ToList();

            void AddReceiptSection(string header, string tickGlyph, bool blueAccent, List<MessageReceiptDto> items, Func<MessageReceiptDto, long?> tsSelector)
            {
                var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var glyphTb = new TextBlock
                {
                    Text = tickGlyph,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = blueAccent
                        ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x53, 0xBD, 0xEB))
                        : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                };
                headerRow.Children.Add(glyphTb);
                headerRow.Children.Add(new TextBlock
                {
                    Text = $"{header} ({items.Count})",
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 13
                });
                panel.Children.Add(headerRow);

                var listPanel = new StackPanel { Spacing = 6, Margin = new Thickness(4, 0, 0, 0) };
                foreach (var r in items)
                {
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var nameTb = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(r.Name) ? r.UserJid : r.Name,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    var timeTb = new TextBlock
                    {
                        Text = FormatReceiptTime(tsSelector(r)),
                        FontSize = 12,
                        Opacity = 0.7
                    };
                    Grid.SetColumn(nameTb, 0);
                    Grid.SetColumn(timeTb, 1);
                    row.Children.Add(nameTb);
                    row.Children.Add(timeTb);
                    listPanel.Children.Add(row);
                }
                panel.Children.Add(listPanel);
            }

            if (playedList.Count > 0)
            {
                AddReceiptSection("Reproducido por", "▶", true, playedList, r => r.PlayedTs);
            }
            if (readList.Count > 0)
            {
                AddReceiptSection("Leído por", "✓✓", true, readList, r => r.ReadTs);
            }
            if (deliveredList.Count > 0)
            {
                AddReceiptSection("Entregado a", "✓✓", false, deliveredList, r => r.DeliveredTs);
            }
            if (playedList.Count == 0 && readList.Count == 0 && deliveredList.Count == 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = msg.IsGroupChat
                        ? "Aún no hay confirmaciones individuales registradas para este mensaje. Las lecturas y entregas del grupo se registran automáticamente al recibirse."
                        : (msg.IsRead ? "✓✓ Leído por el destinatario." : "✓✓ Entregado al destinatario."),
                    FontSize = 12,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap
                });
            }

            if (msg.IsGroupChat && Vm.SelectedGroupMembers.Count > 1)
            {
                int otherMembers = Math.Max(0, Vm.SelectedGroupMembers.Count - 1);
                int seenCount = playedList.Count + readList.Count;
                int pendingRead = Math.Max(0, otherMembers - seenCount);
                if (pendingRead > 0)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = $"Pendiente de lectura: {pendingRead} participante{(pendingRead == 1 ? "" : "s")}",
                        FontSize = 12,
                        Opacity = 0.65
                    });
                }
            }
        }

        // Metadata section
        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 4, 0, 4),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        });
        void AddRow(string label, string value)
        {
            var sp = new StackPanel { Spacing = 1 };
            sp.Children.Add(new TextBlock { Text = label, FontSize = 11, Opacity = 0.65 });
            sp.Children.Add(new TextBlock { Text = value, FontSize = 12, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(sp);
        }

        AddRow("Remitente", msg.FromMe ? "Tú" : msg.SenderName);
        AddRow("Fecha y hora", dt);
        AddRow("Estado", msg.Status switch
        {
            "read" => "Leído (✓✓)",
            "delivered" => "Entregado (✓✓)",
            "sent" => "Enviado (✓)",
            "pending" => "Enviando…",
            _ => msg.Status
        });
        if (msg.IsStarred) AddRow("Destacado", "Sí ★");
        if (msg.IsEdited) AddRow("Editado", "Sí");
        if (!string.IsNullOrEmpty(msg.MediaFilename)) AddRow("Archivo", msg.MediaFilename);

        var scroll = new ScrollViewer
        {
            Content = panel,
            MaxHeight = 460,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Info del mensaje",
            Content = scroll,
            CloseButtonText = "Cerrar",
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
    }

    private async void OnClearChatClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Vaciar chat",
            Content = $"¿Seguro que quieres borrar todos los mensajes locales de «{Vm.SelectedChat.Name}»? Esta acción no se puede deshacer.",
            PrimaryButtonText = "Vaciar chat",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await Vm.ClearSelectedChatAsync();
        }
    }

    private void OnLocalVideoFrameReady(int width, int height, byte[] bgra)
    {
        RenderVideoFrame(ref _localVideoBitmap, LocalVideoPreviewImage, width, height, bgra);
    }

    private void OnRemoteVideoFrameReady(int width, int height, byte[] bgra)
    {
        RenderVideoFrame(ref _remoteVideoBitmap, RemoteVideoImage, width, height, bgra);
    }

    private static void RenderVideoFrame(ref WriteableBitmap? bitmap, Image target, int width, int height, byte[] bgra)
    {
        try
        {
            if (bitmap is null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            {
                bitmap = new WriteableBitmap(width, height);
                target.Source = bitmap;
            }
            using var stream = bitmap.PixelBuffer.AsStream();
            stream.Write(bgra, 0, Math.Min(bgra.Length, width * height * 4));
            bitmap.Invalidate();
        }
        catch
        {
        }
    }

    private async void OnCallBackClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is CallEntryItem call)
        {
            await Vm.StartCallByChatIdAsync(call.ChatId, call.PeerName, call.IsVideo);
        }
    }

    private void OnCommunitiesSubTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem?.Tag is string tag && int.TryParse(tag, out var idx))
        {
            Vm.CommunitiesSubTabIndex = idx;
        }
    }

    private void OnOpenCommunityOverviewClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && ((fe.Tag as CommunityItem) ?? (fe.DataContext as CommunityItem)) is { } community)
        {
            Vm.OpenCommunityOverview(community);
        }
    }

    private async void OnOpenSubgroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && ((fe.Tag as CommunitySubgroupItem) ?? (fe.DataContext as CommunitySubgroupItem)) is { } subgroup)
        {
            await Vm.OpenOrJoinSubgroupAsync(subgroup);
        }
    }

    private void OnOpenStarredChatClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MessageItem msg)
        {
            Vm.OpenStarredMessage(msg);
        }
    }

    private void OnMessageContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not MessageItem msg) return;

        args.Handled = true;
        _contextMenuMessage = msg;
        _contextSelectedText = sender is RichTextBlock rtb && !string.IsNullOrWhiteSpace(rtb.SelectedText)
            ? rtb.SelectedText
            : null;

        _reactionPickerExpanded = false;
        Vm.ReactionEmojiSearchQuery = string.Empty;
        Vm.SelectedReactionEmojiCategory = "Todas";
        Vm.RefreshReactionEmojiCatalog();
        HighlightEmojiCategoryButton(ReactionEmojiCategoryBar, "Todas");

        ExpandedReactionPanel.Visibility = Visibility.Collapsed;
        ContextActionsBorder.Visibility = Visibility.Visible;
        FluentMotion.AnimateChevronRotation(ReactionExpandChevron, expanded: false);

        CtxStarText.Text = msg.StarMenuText;
        bool isPinned = string.Equals(Vm.PinnedMessageId, msg.Id, StringComparison.Ordinal);
        CtxPinText.Text = isPinned
            ? (Services.Loc.IsEnglish ? "Unpin message" : "Desfijar mensaje")
            : (Services.Loc.IsEnglish ? "Pin message" : "Fijar mensaje");
        CtxEditButton.Visibility = msg.CanEdit ? Visibility.Visible : Visibility.Collapsed;
        CtxCopyButton.Visibility = (!string.IsNullOrWhiteSpace(_contextSelectedText) || !string.IsNullOrWhiteSpace(msg.Text))
            ? Visibility.Visible
            : Visibility.Collapsed;
        CtxCopyText.Text = !string.IsNullOrWhiteSpace(_contextSelectedText) ? "Copiar selección" : "Copiar";
        CtxTranslateButton.Visibility = msg.CanTranslate ? Visibility.Visible : Visibility.Collapsed;
        CtxTranslateText.Text = msg.TranslateMenuText;
        CtxSaveStickerButton.Visibility = msg.IsStickerMedia ? Visibility.Visible : Visibility.Collapsed;
        CtxDeleteText.Text = msg.FromMe ? "Eliminar" : "Eliminar para mí";
        CtxRemoveReactionButton.Visibility = msg.Reactions.Any(r => r.FromMe) ? Visibility.Visible : Visibility.Collapsed;

        // Anchor directly next to the mouse cursor with guaranteed room for both menu & expanded emoji grid
        // so expanding the reaction picker NEVER shifts the reaction pill upward!
        Windows.Foundation.Point anchor;
        if (!args.TryGetPosition(this, out anchor))
        {
            try
            {
                anchor = fe.TransformToVisual(this).TransformPoint(new Windows.Foundation.Point(fe.ActualWidth * 0.5, 16));
            }
            catch
            {
                anchor = new Windows.Foundation.Point(ActualWidth * 0.5, ActualHeight * 0.4);
            }
        }

        double pageW = ActualWidth > 0 ? ActualWidth : 1100;
        double pageH = ActualHeight > 0 ? ActualHeight : 760;
        const double maxPopupWidth = 334.0;
        const double maxPopupHeight = 384.0; // 48px pill + 6px gap + 322px expanded emoji picker + 8px breathing room

        double left = (anchor.X + maxPopupWidth + 12 <= pageW)
            ? Math.Max(12, anchor.X - 20)
            : Math.Max(12, Math.Min(anchor.X - 230, pageW - maxPopupWidth - 12));
        double top = Math.Clamp(anchor.Y - 26, 12, Math.Max(12, pageH - maxPopupHeight - 12));

        MessageContextPopup.IsOpen = false;
        MessageContextPopup.HorizontalOffset = Math.Round(left);
        MessageContextPopup.VerticalOffset = Math.Round(top);
        MessageContextPopup.IsOpen = true;
        FluentMotion.AnimateContextMenuOpen(ReactionPillBorder, ContextActionsBorder);
    }

    private void OnMessageContextPopupClosed(object sender, object e)
    {
        _reactionPickerExpanded = false;
        Vm.ReactionEmojiSearchQuery = string.Empty;
    }

    private async void OnReactionPillEmojiClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        string? emoji = (sender as FrameworkElement)?.Tag as string;
        if (string.IsNullOrEmpty(emoji)) return;
        MessageContextPopup.IsOpen = false;
        await Vm.ReactInternalAsync(msg, emoji);
    }

    private void OnReactionExpandToggleClick(object sender, RoutedEventArgs e)
    {
        _reactionPickerExpanded = !_reactionPickerExpanded;
        FluentMotion.AnimateChevronRotation(ReactionExpandChevron, _reactionPickerExpanded);

        if (_reactionPickerExpanded)
        {
            Vm.ReactionEmojiSearchQuery = string.Empty;
            Vm.SelectedReactionEmojiCategory = "Todas";
            Vm.RefreshReactionEmojiCatalog();
            HighlightEmojiCategoryButton(ReactionEmojiCategoryBar, "Todas");
            ReactionEmojiScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);
            ContextActionsBorder.Visibility = Visibility.Collapsed;
            ExpandedReactionPanel.Visibility = Visibility.Visible;
            FluentMotion.AnimatePopIn(ExpandedReactionPanel, startScale: 0.94f, durationMs: 190, offsetY: -6f);
            ReactionEmojiSearchBox.Focus(FocusState.Programmatic);
        }
        else
        {
            ExpandedReactionPanel.Visibility = Visibility.Collapsed;
            ContextActionsBorder.Visibility = Visibility.Visible;
            FluentMotion.AnimatePopIn(ContextActionsBorder, startScale: 0.94f, durationMs: 180, offsetY: -6f);
        }
    }

    private async void OnExpandedReactionEmojiClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        string? emoji = (sender as FrameworkElement)?.Tag as string
            ?? (sender as Button)?.Content as string;
        if (string.IsNullOrEmpty(emoji)) return;
        MessageContextPopup.IsOpen = false;
        await Vm.ReactInternalAsync(msg, emoji);
    }

    private async void OnContextRemoveReactionClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        await Vm.ReactInternalAsync(msg, string.Empty);
    }

    private void OnContextReplyClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        Vm.StartReply(msg);
        ComposerTextBox.Focus(FocusState.Programmatic);
    }

    private async void OnContextStarClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        await Vm.ToggleStarMessageAsync(msg);
    }

    private async void OnContextPinClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        await Vm.PinOrUnpinMessageAsync(msg);
    }

    private void OnPinnedBannerClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(Vm.PinnedMessageId)) return;
        var target = Vm.Messages.FirstOrDefault(m => string.Equals(m.Id, Vm.PinnedMessageId, StringComparison.Ordinal));
        if (target is not null)
        {
            MessagesListView.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
        }
    }

    private async void OnUnpinBannerClick(object sender, RoutedEventArgs e)
    {
        await Vm.UnpinCurrentMessageAsync();
    }

    private async void OnContextForwardClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        await ForwardMessageDialogAsync(msg);
    }

    private void OnContextEditClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        Vm.StartEdit(msg);
        ComposerTextBox.Focus(FocusState.Programmatic);
        ComposerTextBox.SelectionStart = ComposerTextBox.Text.Length;
    }

    private void OnContextCopyClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        var selected = _contextSelectedText;
        MessageContextPopup.IsOpen = false;
        if (!string.IsNullOrWhiteSpace(selected))
        {
            var dp = new DataPackage();
            dp.SetText(selected);
            Clipboard.SetContent(dp);
        }
        else
        {
            Vm.CopyMessageText(msg);
        }
    }

    private async void OnContextTranslateClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        await Vm.ToggleMessageTranslationAsync(msg);
    }

    private async void OnContextSaveStickerClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        await Vm.SaveStickerFromMessageAsync(msg);
    }

    private async void OnContextInfoClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        await ShowMessageInfoDialogAsync(msg);
    }

    private async void OnContextDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_contextMenuMessage is not { } msg) return;
        MessageContextPopup.IsOpen = false;
        await ConfirmDeleteMessageAsync(msg);
    }

    private void OnReplyMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MessageItem msg)
        {
            Vm.StartReply(msg);
            ComposerTextBox.Focus(FocusState.Programmatic);
        }
    }

    private void OnEditMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MessageItem msg)
        {
            Vm.StartEdit(msg);
            ComposerTextBox.Focus(FocusState.Programmatic);
            ComposerTextBox.SelectionStart = ComposerTextBox.Text.Length;
        }
    }

    private async void OnDeleteMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not MessageItem msg) return;
        await ConfirmDeleteMessageAsync(msg);
    }

    private async Task ConfirmDeleteMessageAsync(MessageItem msg)
    {

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Eliminar mensaje",
            Content = msg.FromMe
                ? "¿Cómo quieres eliminar este mensaje?"
                : "¿Seguro que quieres eliminar este mensaje de tu archivo local?",
            PrimaryButtonText = "Eliminar para mí",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Close
        };
        if (msg.FromMe)
        {
            dialog.SecondaryButtonText = "Eliminar para todos";
        }

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            await Vm.DeleteMessageInternalAsync(msg, forEveryone: false);
        }
        else if (result == ContentDialogResult.Secondary)
        {
            await Vm.DeleteMessageInternalAsync(msg, forEveryone: true);
        }
    }

    private void OnReactionChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var chip = (fe.Tag as ReactionChip) ?? (fe.DataContext as ReactionChip);
        if (chip is null) return;

        if (!Vm.PrepareReactionPopup(chip)) return;

        Windows.Foundation.Point anchor;
        try
        {
            anchor = fe.TransformToVisual(this).TransformPoint(new Windows.Foundation.Point(0, fe.ActualHeight + 6));
        }
        catch
        {
            anchor = new Windows.Foundation.Point(ActualWidth * 0.5, ActualHeight * 0.45);
        }

        double pageW = ActualWidth > 0 ? ActualWidth : 1100;
        double pageH = ActualHeight > 0 ? ActualHeight : 760;
        const double popupW = 296.0;
        const double popupH = 340.0;

        double left = Math.Clamp(anchor.X, 12, Math.Max(12, pageW - popupW - 12));
        double top = (anchor.Y + popupH <= pageH - 12)
            ? Math.Max(12, anchor.Y)
            : Math.Clamp(anchor.Y - fe.ActualHeight - 240, 12, Math.Max(12, pageH - popupH - 12));

        MessageContextPopup.IsOpen = false;
        ReactionsDetailPopup.IsOpen = false;
        ReactionsDetailPopup.HorizontalOffset = Math.Round(left);
        ReactionsDetailPopup.VerticalOffset = Math.Round(top);
        ReactionsDetailPopup.IsOpen = true;
        FluentMotion.AnimatePopIn(ReactionsDetailCard, startScale: 0.92f, durationMs: 185, offsetY: 6f);
    }

    private void OnCloseReactionsPopupClick(object sender, RoutedEventArgs e)
    {
        ReactionsDetailPopup.IsOpen = false;
    }

    private void OnReactionPopupTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string key)
        {
            Vm.FilterReactionPopup(key);
        }
    }

    private async void OnReactionDetailItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var detail = (fe.Tag as ReactionDetailItem) ?? (fe.DataContext as ReactionDetailItem);
        if (detail is null || !detail.FromMe) return;

        ReactionsDetailPopup.IsOpen = false;
        await Vm.RemoveOwnReactionFromPopupAsync(detail);
    }

    private async void OnQuickReactClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item &&
            item.DataContext is MessageItem msg &&
            item.Tag is string emoji)
        {
            await Vm.ReactInternalAsync(msg, emoji);
        }
    }

    private async void OnMoreReactionEmojisClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not MessageItem msg) return;

        string? chosenEmoji = null;
        ContentDialog? dialog = null;

        var inputBox = new TextBox
        {
            PlaceholderText = "Buscar emoji o pega cualquiera (Win + .)…",
            Header = "Emoji de reacción"
        };

        var emojiPanel = new VariableSizedWrapGrid
        {
            Orientation = Orientation.Horizontal,
            ItemWidth = 42,
            ItemHeight = 42
        };

        void PopulateEmojis(string filter)
        {
            emojiPanel.Children.Clear();
            var q = filter.Trim();
            foreach (var (glyph, name, cat) in MainPageViewModel.AllEmojis)
            {
                if (!string.IsNullOrEmpty(q) &&
                    !name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !cat.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !glyph.Contains(q, StringComparison.Ordinal))
                {
                    continue;
                }

                var btn = new Button
                {
                    Content = glyph,
                    FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["WhatsAppEmojiFontFamily"],
                    FontSize = 20,
                    Width = 38,
                    Height = 38,
                    Padding = new Thickness(0),
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(8),
                    Tag = glyph
                };
                ToolTipService.SetToolTip(btn, name);
                btn.Click += (_, _) =>
                {
                    chosenEmoji = glyph;
                    dialog?.Hide();
                };
                emojiPanel.Children.Add(btn);
            }
        }

        PopulateEmojis(string.Empty);
        inputBox.TextChanged += (_, _) => PopulateEmojis(inputBox.Text);

        var scroll = new ScrollViewer
        {
            Content = emojiPanel,
            Height = 250,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        var hint = new TextBlock
        {
            Text = "Pulsa un emoji o usa Win + . en el cuadro de arriba para elegir cualquier emoji de Windows.",
            FontSize = 11,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap
        };

        var content = new StackPanel { Spacing = 10, Width = 356 };
        content.Children.Add(inputBox);
        content.Children.Add(scroll);
        content.Children.Add(hint);

        dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Reaccionar con emoji",
            Content = content,
            PrimaryButtonText = "Reaccionar",
            SecondaryButtonText = "Quitar reacción",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await dialog.ShowAsync();
        if (chosenEmoji is not null)
        {
            await Vm.ReactInternalAsync(msg, chosenEmoji);
        }
        else if (result == ContentDialogResult.Primary)
        {
            var raw = inputBox.Text.Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                // Extract first grapheme cluster (supports compound emojis like 👨‍👩‍👧‍👦 or ❤️)
                var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(raw);
                var firstEmoji = enumerator.MoveNext() ? enumerator.GetTextElement() : raw;
                await Vm.ReactInternalAsync(msg, firstEmoji);
            }
        }
        else if (result == ContentDialogResult.Secondary)
        {
            await Vm.ReactInternalAsync(msg, string.Empty);
        }
    }

    private void OnCopyMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MessageItem msg)
        {
            Vm.CopyMessageText(msg);
        }
    }

    private async void OnMediaCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MessageItem msg)
        {
            await Vm.DownloadOrOpenMediaAsync(msg);
        }
    }

    private WebView2? _ytWebView;
    private string? _ytCurrentUrl;
    private bool _ytExpanded;

    private async void OnLinkPreviewCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not MessageItem msg) return;

        if (msg.IsYouTubeLink && !string.IsNullOrEmpty(msg.YouTubeVideoId))
        {
            var fallbackUrl = !string.IsNullOrWhiteSpace(msg.LinkUrl)
                ? msg.LinkUrl
                : $"https://www.youtube.com/watch?v={msg.YouTubeVideoId}";
            await OpenYouTubeMiniPlayerAsync(msg.YouTubeVideoId, msg.LinkTitle ?? "YouTube", fallbackUrl);
            return;
        }

        if (!string.IsNullOrWhiteSpace(msg.LinkUrl) && Uri.TryCreate(msg.LinkUrl, UriKind.Absolute, out var uri))
        {
            if (await OnCustomMessageLinkClicked(uri)) return;
            try { await Windows.System.Launcher.LaunchUriAsync(uri); } catch { }
        }
    }

    private async Task OpenYouTubeMiniPlayerAsync(string videoId, string title, string originalUrl)
    {
        try
        {
            _ytCurrentUrl = originalUrl;
            YouTubeMiniPlayerTitle.Text = string.IsNullOrWhiteSpace(title) ? "YouTube" : title;
            YouTubeMiniPlayerCard.Visibility = Visibility.Visible;

            var playerDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ZapWin",
                "ytplayer");
            Directory.CreateDirectory(playerDir);

            var embedUrl = $"https://www.youtube.com/embed/{Uri.EscapeDataString(videoId)}?autoplay=1&rel=0";
            var html =
                "<!doctype html><html><head><meta charset='utf-8'>" +
                "<style>html,body{margin:0;padding:0;width:100%;height:100%;background:#000;overflow:hidden;}" +
                "iframe{position:fixed;inset:0;width:100%;height:100%;border:0;}</style></head><body>" +
                $"<iframe src=\"{embedUrl}\" referrerpolicy=\"strict-origin-when-cross-origin\" " +
                "allow=\"accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; web-share; fullscreen\" " +
                "allowfullscreen></iframe></body></html>";
            var htmlPath = Path.Combine(playerDir, "yt.html");
            await File.WriteAllTextAsync(htmlPath, html);

            if (_ytWebView is null)
            {
                _ytWebView = new WebView2
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                YouTubeWebViewHost.Children.Clear();
                YouTubeWebViewHost.Children.Add(_ytWebView);
                await _ytWebView.EnsureCoreWebView2Async();
                if (_ytWebView.CoreWebView2 is not null)
                {
                    _ytWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    _ytWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    _ytWebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                    _ytWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                        "player.zapwin.local",
                        playerDir,
                        Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
                }
            }

            _ytWebView.Source = new Uri($"https://player.zapwin.local/yt.html?v={Uri.EscapeDataString(videoId)}&t={DateTimeOffset.UtcNow.Ticks}");
        }
        catch
        {
            CancelActiveVideoEditorOverlay();
        CloseYouTubeMiniPlayer();
            if (Uri.TryCreate(originalUrl, UriKind.Absolute, out var uri))
            {
                try { await Windows.System.Launcher.LaunchUriAsync(uri); } catch { }
            }
        }
    }

    public void CloseYouTubeMiniPlayer()
    {
        YouTubeMiniPlayerCard.Visibility = Visibility.Collapsed;
        _ytCurrentUrl = null;
        if (_ytWebView is not null)
        {
            try
            {
                YouTubeWebViewHost.Children.Clear();
                _ytWebView.Close();
            }
            catch
            {
            }
            _ytWebView = null;
        }
    }

    private void OnYouTubeCloseClick(object sender, RoutedEventArgs e)
    {
        CancelActiveVideoEditorOverlay();
        CloseYouTubeMiniPlayer();
    }

    private void OnYouTubeToggleSizeClick(object sender, RoutedEventArgs e)
    {
        _ytExpanded = !_ytExpanded;
        if (_ytExpanded)
        {
            YouTubeMiniPlayerCard.Width = 602;
            YouTubeVideoFrame.Width = 600;
            YouTubeVideoFrame.Height = 338;
            YouTubeSizeIcon.Glyph = "\uE73F";
        }
        else
        {
            YouTubeMiniPlayerCard.Width = 390;
            YouTubeVideoFrame.Width = 388;
            YouTubeVideoFrame.Height = 218;
            YouTubeSizeIcon.Glyph = "\uE740";
        }
    }

    private async void OnYouTubeOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_ytCurrentUrl) && Uri.TryCreate(_ytCurrentUrl, UriKind.Absolute, out var uri))
        {
            CancelActiveVideoEditorOverlay();
        CloseYouTubeMiniPlayer();
            try { await Windows.System.Launcher.LaunchUriAsync(uri); } catch { }
        }
    }

    private void OnVoicePlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MessageItem msg)
        {
            Vm.ToggleAudioPlayback(msg);
        }
    }

    private void OnVoiceWaveformSeekRequested(Controls.VoiceWaveformView sender, double fraction)
    {
        if (sender.DataContext is MessageItem msg)
        {
            Vm.SeekAudioPlayback(msg, fraction);
        }
    }

    private void OnSearchResultItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SearchResultItem result)
        {
            Vm.SelectSearchResult(result);
        }
    }

    private void OnGlobalSearchChatClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && ((fe.Tag as ChatItem) ?? (fe.DataContext as ChatItem)) is { } chat)
        {
            Vm.OpenGlobalChatSearchResult(chat);
        }
    }

    private void OnGlobalSearchMessageClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && ((fe.Tag as SearchResultItem) ?? (fe.DataContext as SearchResultItem)) is { } result)
        {
            Vm.OpenGlobalMessageSearchResult(result);
        }
    }

    private async void OnChatPinClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ChatItem chat)
        {
            await Vm.TogglePinChatAsync(chat);
        }
    }

    private async void OnChatMuteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ChatItem chat)
        {
            await Vm.ToggleMuteChatAsync(chat);
        }
    }

    private async void OnNewDirectChatClick(object sender, RoutedEventArgs e)
    {
        await Vm.EnsureContactsLoadedAsync();
        await Task.Delay(120);

        var filterBox = new TextBox
        {
            Header = "Buscar contacto o escribir teléfono",
            PlaceholderText = "Nombre o +34612345678…"
        };
        var contactsList = new ListView
        {
            ItemsSource = Vm.Contacts.ToList(),
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 280
        };
        filterBox.TextChanged += (_, _) =>
        {
            var q = filterBox.Text.Trim();
            contactsList.ItemsSource = string.IsNullOrEmpty(q)
                ? Vm.Contacts.ToList()
                : Vm.Contacts.Where(c =>
                    c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    c.PhoneLabel.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        };

        var panel = new StackPanel { Spacing = 10, Width = 380 };
        panel.Children.Add(filterBox);
        panel.Children.Add(contactsList);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Nuevo chat"),
            Content = panel,
            PrimaryButtonText = Loc.T("Abrir chat"),
            SecondaryButtonText = Loc.T("Guardar nuevo contacto…"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary
        };

        var res = await dialog.ShowAsync();
        if (res == ContentDialogResult.Primary)
        {
            if (contactsList.SelectedItem is ContactItem contact)
            {
                await Vm.StartDirectChatAsync(contact.Jid);
            }
            else if (!string.IsNullOrWhiteSpace(filterBox.Text))
            {
                await Vm.StartDirectChatAsync(filterBox.Text);
            }
        }
        else if (res == ContentDialogResult.Secondary)
        {
            await OpenSaveContactDialogAsync(filterBox.Text.Trim(), string.Empty);
        }
    }

    private async void OnNewGroupClick(object sender, RoutedEventArgs e)
    {
        await Vm.EnsureContactsLoadedAsync();
        await Task.Delay(120);

        var nameBox = new TextBox
        {
            Header = "Nombre del grupo",
            PlaceholderText = "Ej. Proyecto fin de semana…"
        };
        var filterBox = new TextBox
        {
            Header = "Seleccionar participantes",
            PlaceholderText = "Filtrar contactos…"
        };
        var contactsList = new ListView
        {
            ItemsSource = Vm.Contacts.ToList(),
            SelectionMode = ListViewSelectionMode.Multiple,
            MaxHeight = 260
        };
        filterBox.TextChanged += (_, _) =>
        {
            var q = filterBox.Text.Trim();
            contactsList.ItemsSource = string.IsNullOrEmpty(q)
                ? Vm.Contacts.ToList()
                : Vm.Contacts.Where(c =>
                    c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    c.PhoneLabel.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        };

        var panel = new StackPanel { Spacing = 10, Width = 380 };
        panel.Children.Add(nameBox);
        panel.Children.Add(filterBox);
        panel.Children.Add(contactsList);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Crear nuevo grupo",
            Content = panel,
            PrimaryButtonText = "Crear grupo",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var picked = contactsList.SelectedItems.OfType<ContactItem>().Select(c => c.Jid).ToList();
            if (!string.IsNullOrWhiteSpace(nameBox.Text) && picked.Count > 0)
            {
                await Vm.CreateGroupAsync(nameBox.Text, picked);
            }
        }
    }

    private async void OnPickCustomSoundClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            foreach (var ext in new[] { ".wav", ".mp3", ".m4a", ".ogg", ".flac" })
            {
                picker.FileTypeFilter.Add(ext);
            }
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !string.IsNullOrEmpty(file.Path))
            {
                Vm.SetCustomNotificationSound(file.Path);
            }
        }
        catch
        {
        }
    }

    private async void OnPickDownloadFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null && !string.IsNullOrEmpty(folder.Path))
            {
                await Vm.SetCustomDownloadFolderAsync(folder.Path);
            }
        }
        catch
        {
        }
    }

    private async void OnClearMediaCacheClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Vaciar caché multimedia",
            Content = "Se eliminarán las fotos, vídeos, audios y documentos descargados en la caché local de esta cuenta. Tus mensajes se conservan intactos y podrás volver a descargar cualquier archivo cuando lo abras.",
            PrimaryButtonText = "Vaciar caché",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await Vm.ClearMediaCacheAsync();
        }
    }

    private async void OnShowShortcutsClick(object sender, RoutedEventArgs e)
    {
        var text =
            "• Enter / Ctrl+Enter — Enviar mensaje (según ajuste)\n" +
            "• Shift+Enter — Salto de línea en el compositor\n" +
            "• Ctrl+F — Buscar mensajes en el chat actual\n" +
            "• Ctrl+L — Bloquear ZapWin con PIN (si está configurado)\n" +
            "• Ctrl+V — Pegar imagen, vídeo o archivo directamente\n" +
            "• Esc — Cerrar visor, búsqueda, respuesta o panel lateral\n" +
            "• @nombre — Mencionar a un participante en un grupo";

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Atajos de teclado",
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 24 },
            CloseButtonText = "Cerrar"
        };
        await dialog.ShowAsync();
    }

    private void OnInfoMediaTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag as string;
        Vm.InfoMediaTabIndex = tag switch
        {
            "docs" => 1,
            "links" => 2,
            _ => 0
        };
    }

    private async void OnSharedLinkClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe &&
            ((fe.Tag as SharedLinkItem) ?? (fe.DataContext as SharedLinkItem)) is { } link &&
            Uri.TryCreate(link.Url, UriKind.Absolute, out var uri))
        {
            if (await OnCustomMessageLinkClicked(uri)) return;
            try
            {
                await Windows.System.Launcher.LaunchUriAsync(uri);
            }
            catch
            {
            }
        }
    }

    private void OnCommonGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && ((fe.Tag as ChatItem) ?? (fe.DataContext as ChatItem)) is { } group)
        {
            Vm.OpenChatById(group.Id);
        }
    }

    private async void OnGroupMemberClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && ((fe.Tag as GroupMemberItem) ?? (fe.DataContext as GroupMemberItem)) is { } member)
        {
            await Vm.OpenMemberDirectChatAsync(member);
        }
    }

    private void OnCopyGroupInviteLinkClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Vm.SelectedGroupInviteLink)) return;
        var pkg = new DataPackage();
        pkg.SetText(Vm.SelectedGroupInviteLink);
        Clipboard.SetContent(pkg);
    }

    private async void OnLeaveGroupClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is not { IsGroup: true }) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"¿Salir de «{Vm.SelectedChat.Name}»?",
            Content = "Dejarás de recibir mensajes de este grupo y se eliminará de tu lista local.",
            PrimaryButtonText = "Salir del grupo",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await Vm.LeaveSelectedGroupAsync();
        }
    }

    private async void OnChatArchiveClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ChatItem chat)
        {
            await Vm.ToggleArchiveChatAsync(chat);
        }
    }

    private async void OnChatMarkUnreadClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ChatItem chat)
        {
            await Vm.MarkChatUnreadAsync(chat);
        }
    }

    private async void OnChatFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ChatItem chat)
        {
            await Vm.ToggleFavoriteChatAsync(chat);
        }
    }

    private async void OnChatDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ChatItem chat)
        {
            await ConfirmAndDeleteChatAsync(chat);
        }
    }

    private async void OnDeleteSelectedChatClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is { } chat)
        {
            await ConfirmAndDeleteChatAsync(chat);
        }
    }

    private async Task ConfirmAndDeleteChatAsync(ChatItem chat)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.IsEnglish ? $"Delete \"{chat.Name}\"?" : $"¿Eliminar «{chat.Name}»?",
            Content = Loc.IsEnglish
                ? "All messages in this chat will be deleted from ZapWin and synced with your phone."
                : "Se eliminarán todos los mensajes de este chat en ZapWin y se sincronizará la eliminación con tu teléfono.",
            PrimaryButtonText = Loc.T("Eliminar chat"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await Vm.DeleteChatAsync(chat);
        }
    }

    private async Task<bool> OnCustomMessageLinkClicked(Uri uri)
    {
        var raw = uri.AbsoluteUri;
        var (isCallLink, isVideo) = MainPageViewModel.TryDetectWhatsAppCallLink(raw);
        if (isCallLink)
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Loc.T(isVideo ? "Unirse a videollamada de WhatsApp" : "Unirse a llamada de WhatsApp"),
                Content = Loc.IsEnglish
                    ? $"Do you want to join this call link directly in ZapWin?\n{raw}"
                    : $"¿Quieres unirte directamente en ZapWin a este enlace?\n{raw}",
                PrimaryButtonText = Loc.T(isVideo ? "Unirse con vídeo" : "Unirse con voz"),
                SecondaryButtonText = Loc.T("Abrir en navegador"),
                CloseButtonText = Loc.T("Cancelar"),
                DefaultButton = ContentDialogButton.Primary
            };
            var res = await dlg.ShowAsync();
            if (res == ContentDialogResult.Primary)
            {
                await Vm.JoinCallLinkAsync(raw, isVideo);
            }
            else if (res == ContentDialogResult.Secondary)
            {
                try { await Launcher.LaunchUriAsync(uri); } catch { }
            }
            return true;
        }

        if (string.Equals(uri.Host, "signal.art", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.Contains("addstickers", StringComparison.OrdinalIgnoreCase))
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Loc.T("Importar pack de stickers de Signal"),
                Content = Loc.T("¿Quieres descargar e importar este pack de stickers en ZapWin?"),
                PrimaryButtonText = Loc.T("Importar pack"),
                CloseButtonText = Loc.T("Cancelar"),
                DefaultButton = ContentDialogButton.Primary
            };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary)
            {
                await Vm.ImportStickerPackAsync(raw);
            }
            return true;
        }

        return false;
    }

    private async void OnJoinCallLinkClick(object sender, RoutedEventArgs e)
    {
        var linkBox = new TextBox
        {
            Header = Loc.T("Enlace o código de llamada de WhatsApp"),
            PlaceholderText = Loc.T("https://call.whatsapp.com/video/… o https://call.whatsapp.com/voice/…")
        };
        var modeCombo = new ComboBox
        {
            Header = Loc.T("Modo de llamada"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        modeCombo.Items.Add(Loc.T("Llamada de voz"));
        modeCombo.Items.Add(Loc.T("Videollamada"));

        linkBox.TextChanged += (_, _) =>
        {
            var (isCall, isVid) = MainPageViewModel.TryDetectWhatsAppCallLink(linkBox.Text);
            if (isCall)
            {
                modeCombo.SelectedIndex = isVid ? 1 : 0;
            }
        };

        var panel = new StackPanel { Spacing = 12, Width = 400 };
        panel.Children.Add(linkBox);
        panel.Children.Add(modeCombo);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Unirse a llamada con enlace"),
            Content = panel,
            PrimaryButtonText = Loc.T("Unirse ahora"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(linkBox.Text))
        {
            await Vm.JoinCallLinkAsync(linkBox.Text, isVideo: modeCombo.SelectedIndex == 1);
        }
    }

    private async void OnChangeMyProfilePictureClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp" }) picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !string.IsNullOrEmpty(file.Path))
            {
                await Vm.ChangeMyProfilePictureAsync(file.Path);
            }
        }
        catch (Exception ex)
        {
            Vm.ShowError(Loc.IsEnglish
                ? $"Could not pick profile picture: {ex.Message}"
                : $"No se pudo elegir la imagen de perfil: {ex.Message}");
        }
    }

    private async void OnRefreshAudioVideoDevicesClick(object sender, RoutedEventArgs e)
    {
        await Vm.RefreshAudioVideoDevicesAsync();
    }

    private async void OnSaveSelectedContactClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is null || Vm.SelectedChat.IsGroup) return;
        var initialPhone = Vm.SelectedChat.Phone ?? Vm.SelectedChat.Id;
        var initialName = Vm.SelectedChat.Name.StartsWith('+') || Vm.SelectedChat.Name is "Contacto" or "Contact"
            ? string.Empty
            : Vm.SelectedChat.Name;
        await OpenSaveContactDialogAsync(initialPhone, initialName);
    }

    private async Task OpenSaveContactDialogAsync(string initialPhoneOrJid, string initialName)
    {
        var phoneBox = new TextBox
        {
            Header = Loc.T("Número con prefijo internacional o JID"),
            PlaceholderText = Loc.T("Ej. +34 612 345 678"),
            Text = initialPhoneOrJid
        };
        var nameBox = new TextBox
        {
            FontFamily = new FontFamily("Segoe UI, Segoe UI Emoji"),
            Header = Loc.T("Nombre completo del contacto"),
            PlaceholderText = Loc.T("Ej. María López"),
            Text = initialName
        };
        var panel = new StackPanel { Spacing = 12, Width = 380 };
        panel.Children.Add(phoneBox);
        panel.Children.Add(nameBox);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Guardar contacto en WhatsApp"),
            Content = panel,
            PrimaryButtonText = Loc.T("Guardar contacto"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            if (string.IsNullOrWhiteSpace(phoneBox.Text) || string.IsNullOrWhiteSpace(nameBox.Text))
            {
                Vm.ShowError("Introduce tanto el número como el nombre del contacto.");
                return;
            }
            await Vm.SaveOrEditContactAsync(phoneBox.Text, nameBox.Text);
        }
    }

    private async void OnRenameGroupClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is not { IsGroup: true } chat) return;
        var nameBox = new TextBox
        {
            FontFamily = new FontFamily("Segoe UI, Segoe UI Emoji"),
            Header = Loc.T("Nombre del grupo"),
            Text = chat.Name,
            MaxLength = 100
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Editar nombre del grupo"),
            Content = nameBox,
            PrimaryButtonText = Loc.T("Guardar"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(nameBox.Text))
        {
            await Vm.RenameSelectedGroupAsync(nameBox.Text);
        }
    }

    private async void OnEditGroupDescriptionClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is not { IsGroup: true }) return;
        var descBox = new TextBox
        {
            FontFamily = new FontFamily("Segoe UI, Segoe UI Emoji"),
            Header = Loc.T("Descripción del grupo"),
            PlaceholderText = Loc.T("Añade una descripción para los participantes…"),
            Text = Vm.SelectedGroupDescription,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 110
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Editar descripción del grupo"),
            Content = descBox,
            PrimaryButtonText = Loc.T("Guardar"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await Vm.UpdateSelectedGroupDescriptionAsync(descBox.Text);
        }
    }

    private async void OnChangeGroupPictureClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is not { IsGroup: true }) return;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp" }) picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !string.IsNullOrEmpty(file.Path))
            {
                await Vm.SetSelectedGroupPictureAsync(file.Path);
            }
        }
        catch (Exception ex)
        {
            Vm.ShowError(Loc.IsEnglish
                ? $"Could not pick group photo: {ex.Message}"
                : $"No se pudo elegir la imagen del grupo: {ex.Message}");
        }
    }

    private async void OnRemoveGroupPictureClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is not { IsGroup: true } chat) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Quitar foto del grupo"),
            Content = Loc.IsEnglish
                ? $"Are you sure you want to remove the group icon for \"{chat.Name}\"?"
                : $"¿Seguro que quieres eliminar la imagen de perfil de «{chat.Name}»?",
            PrimaryButtonText = Loc.T("Quitar foto"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await Vm.SetSelectedGroupPictureAsync(null);
        }
    }

    private async void OnAddGroupMemberClick(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedChat is not { IsGroup: true }) return;
        await Vm.EnsureContactsLoadedAsync();
        await Task.Delay(100);

        var existingJids = new HashSet<string>(Vm.SelectedGroupMembers.Select(m => m.Jid), StringComparer.OrdinalIgnoreCase);
        var availableContacts = Vm.Contacts.Where(c => !existingJids.Contains(c.Jid)).ToList();

        var phoneOrSearchBox = new TextBox
        {
            Header = Loc.T("Buscar contacto o escribir número (+34…)"),
            PlaceholderText = Loc.T("Filtra contactos o escribe un teléfono…")
        };
        var contactsList = new ListView
        {
            ItemsSource = availableContacts,
            SelectionMode = ListViewSelectionMode.Multiple,
            MaxHeight = 250
        };
        phoneOrSearchBox.TextChanged += (_, _) =>
        {
            var q = phoneOrSearchBox.Text.Trim();
            contactsList.ItemsSource = string.IsNullOrEmpty(q)
                ? availableContacts
                : availableContacts.Where(c =>
                    c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    c.PhoneLabel.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        };

        var panel = new StackPanel { Spacing = 10, Width = 380 };
        panel.Children.Add(phoneOrSearchBox);
        panel.Children.Add(contactsList);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Añadir participantes al grupo"),
            Content = panel,
            PrimaryButtonText = Loc.T("Añadir"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var selected = contactsList.SelectedItems.OfType<ContactItem>().Select(c => c.Jid).ToList();
            if (selected.Count == 0 && !string.IsNullOrWhiteSpace(phoneOrSearchBox.Text))
            {
                selected.Add(phoneOrSearchBox.Text.Trim());
            }
            if (selected.Count > 0)
            {
                await Vm.AddSelectedGroupMembersAsync(selected);
            }
        }
    }

    private async void OnGroupMemberToggleAdminClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && ((fe.Tag as GroupMemberItem) ?? (fe.DataContext as GroupMemberItem)) is { } member)
        {
            await Vm.ChangeSelectedGroupMemberAsync(member, member.AdminToggleAction);
        }
    }

    private async void OnGroupMemberRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || ((fe.Tag as GroupMemberItem) ?? (fe.DataContext as GroupMemberItem)) is not { } member)
        {
            return;
        }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.IsEnglish ? $"Remove \"{member.Name}\"?" : $"¿Expulsar a «{member.Name}»?",
            Content = Loc.T("Este participante será eliminado del grupo."),
            PrimaryButtonText = Loc.T("Expulsar"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await Vm.ChangeSelectedGroupMemberAsync(member, "remove");
        }
    }

    private async void OnImportStickerPackClick(object sender, RoutedEventArgs e)
    {
        EmojiStickerFlyout.Hide();
        var sourceBox = new TextBox
        {
            Header = Loc.T("Enlace de Signal Stickers o ruta de archivo (.wastickers / .zip)"),
            PlaceholderText = "https://signal.art/addstickers/#pack_id=…&pack_key=…"
        };
        var pickFileBtn = new Button
        {
            Content = Loc.T("Elegir archivo .wastickers o .zip…")
        };
        pickFileBtn.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
                picker.FileTypeFilter.Add(".wastickers");
                picker.FileTypeFilter.Add(".zip");
                InitializeWithWindow.Initialize(picker, App.WindowHandle);
                var file = await picker.PickSingleFileAsync();
                if (file is not null && !string.IsNullOrEmpty(file.Path))
                {
                    sourceBox.Text = file.Path;
                }
            }
            catch
            {
            }
        };

        var hint = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
            Text = Loc.T("Compatible con archivos .wastickers, paquetes .zip con imágenes PNG/WebP y enlaces directos de signalstickers.org (signal.art/addstickers).")
        };

        var panel = new StackPanel { Spacing = 10, Width = 420 };
        panel.Children.Add(sourceBox);
        panel.Children.Add(pickFileBtn);
        panel.Children.Add(hint);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Importar pack de stickers"),
            Content = panel,
            PrimaryButtonText = Loc.T("Importar pack"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(sourceBox.Text))
        {
            await Vm.ImportStickerPackAsync(sourceBox.Text);
        }
    }

    private async void OnEditPendingImageClick(object sender, RoutedEventArgs e)
    {
        if (Vm.PendingAttachment is not { IsImage: true } att || !File.Exists(att.FilePath)) return;
        await OpenPendingImageCropRotateDialogAsync(att);
    }

    private async Task OpenPendingImageCropRotateDialogAsync(PendingAttachment att)
    {
        const double stageW = 468.0;
        const double stageH = 330.0;

        int rotationSteps = 0;
        double normX = 0.0, normY = 0.0, normW = 1.0, normH = 1.0;
        double? lockedAspect = null; // width / height in pixels when locked
        int imgPixelW = 1, imgPixelH = 1;
        double dispLeft = 0, dispTop = 0, dispW = stageW, dispH = stageH;

        var sbSource = new SoftwareBitmapSource();
        var previewImg = new Image
        {
            Width = stageW,
            Height = stageH,
            Stretch = Stretch.Uniform,
            Source = sbSource
        };

        var overlayCanvas = new Canvas
        {
            Width = stageW,
            Height = stageH,
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
        };

        Border MakeMask() => new() { Background = new SolidColorBrush(Color.FromArgb(145, 0, 0, 0)), IsHitTestVisible = false };
        var maskTop = MakeMask();
        var maskBottom = MakeMask();
        var maskLeft = MakeMask();
        var maskRight = MakeMask();

        var cropBox = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x25, 0xD3, 0x66)),
            BorderThickness = new Thickness(2),
            Background = new SolidColorBrush(Color.FromArgb(4, 255, 255, 255))
        };

        Border MakeHandle() => new()
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.FromArgb(255, 0x25, 0xD3, 0x66)),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.White),
            BorderThickness = new Thickness(2)
        };
        var handleNW = MakeHandle();
        var handleNE = MakeHandle();
        var handleSW = MakeHandle();
        var handleSE = MakeHandle();

        overlayCanvas.Children.Add(maskTop);
        overlayCanvas.Children.Add(maskBottom);
        overlayCanvas.Children.Add(maskLeft);
        overlayCanvas.Children.Add(maskRight);
        overlayCanvas.Children.Add(cropBox);
        overlayCanvas.Children.Add(handleNW);
        overlayCanvas.Children.Add(handleNE);
        overlayCanvas.Children.Add(handleSW);
        overlayCanvas.Children.Add(handleSE);

        var resLabel = new TextBlock
        {
            FontSize = 11.5,
            Opacity = 0.78,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        void UpdateOverlayLayout()
        {
            if (imgPixelW <= 0 || imgPixelH <= 0) return;
            double scale = Math.Min(stageW / imgPixelW, stageH / imgPixelH);
            dispW = Math.Max(1.0, imgPixelW * scale);
            dispH = Math.Max(1.0, imgPixelH * scale);
            dispLeft = (stageW - dispW) * 0.5;
            dispTop = (stageH - dispH) * 0.5;

            double cx = dispLeft + normX * dispW;
            double cy = dispTop + normY * dispH;
            double cw = Math.Max(12.0, normW * dispW);
            double ch = Math.Max(12.0, normH * dispH);

            Canvas.SetLeft(maskTop, dispLeft);
            Canvas.SetTop(maskTop, dispTop);
            maskTop.Width = dispW;
            maskTop.Height = Math.Max(0, cy - dispTop);

            Canvas.SetLeft(maskBottom, dispLeft);
            Canvas.SetTop(maskBottom, cy + ch);
            maskBottom.Width = dispW;
            maskBottom.Height = Math.Max(0, (dispTop + dispH) - (cy + ch));

            Canvas.SetLeft(maskLeft, dispLeft);
            Canvas.SetTop(maskLeft, cy);
            maskLeft.Width = Math.Max(0, cx - dispLeft);
            maskLeft.Height = ch;

            Canvas.SetLeft(maskRight, cx + cw);
            Canvas.SetTop(maskRight, cy);
            maskRight.Width = Math.Max(0, (dispLeft + dispW) - (cx + cw));
            maskRight.Height = ch;

            Canvas.SetLeft(cropBox, cx);
            Canvas.SetTop(cropBox, cy);
            cropBox.Width = cw;
            cropBox.Height = ch;

            void PlaceHandle(Border h, double x, double y)
            {
                Canvas.SetLeft(h, x - 7);
                Canvas.SetTop(h, y - 7);
            }
            PlaceHandle(handleNW, cx, cy);
            PlaceHandle(handleNE, cx + cw, cy);
            PlaceHandle(handleSW, cx, cy + ch);
            PlaceHandle(handleSE, cx + cw, cy + ch);

            int outW = Math.Max(1, (int)Math.Round(normW * imgPixelW));
            int outH = Math.Max(1, (int)Math.Round(normH * imgPixelH));
            resLabel.Text = Loc.IsEnglish
                ? $"Output size: {outW} × {outH} px · Drag the corners or box to crop"
                : $"Tamaño resultante: {outW} × {outH} px · Arrastra las esquinas o el recuadro para recortar";
        }

        void ApplyAspectPreset(double? targetRatio)
        {
            lockedAspect = targetRatio;
            if (targetRatio is null)
            {
                normX = 0; normY = 0; normW = 1; normH = 1;
            }
            else
            {
                double imgRatio = (double)imgPixelW / Math.Max(1, imgPixelH);
                double want = targetRatio.Value;
                if (imgRatio > want)
                {
                    normH = 1.0;
                    normW = Math.Clamp(want / imgRatio, 0.05, 1.0);
                    normX = (1.0 - normW) * 0.5;
                    normY = 0.0;
                }
                else
                {
                    normW = 1.0;
                    normH = Math.Clamp(imgRatio / want, 0.05, 1.0);
                    normX = 0.0;
                    normY = (1.0 - normH) * 0.5;
                }
            }
            UpdateOverlayLayout();
        }

        async Task ReloadRotatedAsync()
        {
            try
            {
                var (sb, w, h) = await ImageEditService.DecodeRotatedBitmapAsync(att.FilePath, rotationSteps);
                using (sb)
                {
                    imgPixelW = Math.Max(1, w);
                    imgPixelH = Math.Max(1, h);
                    await sbSource.SetBitmapAsync(sb);
                }
                ApplyAspectPreset(lockedAspect);
            }
            catch (Exception ex)
            {
                Vm.ShowError(Loc.IsEnglish
                    ? $"Could not open image for editing: {ex.Message}"
                    : $"No se pudo abrir la imagen para editar: {ex.Message}");
            }
        }

        // Interactive pointer dragging (corners + move inside box)
        string dragMode = string.Empty;
        Windows.Foundation.Point dragStartPt = default;
        double startNX = 0, startNY = 0, startNW = 1, startNH = 1;

        overlayCanvas.PointerPressed += (s, args) =>
        {
            var pt = args.GetCurrentPoint(overlayCanvas).Position;
            double cx = dispLeft + normX * dispW;
            double cy = dispTop + normY * dispH;
            double cw = normW * dispW;
            double ch = normH * dispH;

            static bool Near(Windows.Foundation.Point p, double x, double y) =>
                Math.Abs(p.X - x) <= 16 && Math.Abs(p.Y - y) <= 16;

            if (Near(pt, cx, cy)) dragMode = "NW";
            else if (Near(pt, cx + cw, cy)) dragMode = "NE";
            else if (Near(pt, cx, cy + ch)) dragMode = "SW";
            else if (Near(pt, cx + cw, cy + ch)) dragMode = "SE";
            else if (pt.X >= cx && pt.X <= cx + cw && pt.Y >= cy && pt.Y <= cy + ch) dragMode = "MOVE";
            else return;

            dragStartPt = pt;
            startNX = normX; startNY = normY; startNW = normW; startNH = normH;
            overlayCanvas.CapturePointer(args.Pointer);
            args.Handled = true;
        };

        overlayCanvas.PointerMoved += (s, args) =>
        {
            if (string.IsNullOrEmpty(dragMode) || dispW <= 1 || dispH <= 1) return;
            var pt = args.GetCurrentPoint(overlayCanvas).Position;
            double dx = (pt.X - dragStartPt.X) / dispW;
            double dy = (pt.Y - dragStartPt.Y) / dispH;
            const double minFrac = 0.08;

            if (dragMode == "MOVE")
            {
                normX = Math.Clamp(startNX + dx, 0.0, 1.0 - startNW);
                normY = Math.Clamp(startNY + dy, 0.0, 1.0 - startNH);
            }
            else
            {
                double left = startNX, top = startNY, right = startNX + startNW, bottom = startNY + startNH;
                if (dragMode.Contains('W')) left = Math.Clamp(startNX + dx, 0.0, right - minFrac);
                if (dragMode.Contains('E')) right = Math.Clamp(startNX + startNW + dx, left + minFrac, 1.0);
                if (dragMode.Contains('N')) top = Math.Clamp(startNY + dy, 0.0, bottom - minFrac);
                if (dragMode.Contains('S')) bottom = Math.Clamp(startNY + startNH + dy, top + minFrac, 1.0);

                double nw = right - left;
                double nh = bottom - top;
                if (lockedAspect.HasValue)
                {
                    double imgRatio = (double)imgPixelW / Math.Max(1, imgPixelH);
                    double normRatio = lockedAspect.Value / imgRatio; // desired (nw / nh)
                    nh = nw / normRatio;
                    if (top + nh > 1.0)
                    {
                        nh = 1.0 - top;
                        nw = nh * normRatio;
                    }
                    if (left + nw > 1.0)
                    {
                        nw = 1.0 - left;
                        nh = nw / normRatio;
                    }
                    right = left + nw;
                    bottom = top + nh;
                }
                normX = left;
                normY = top;
                normW = Math.Max(minFrac, right - left);
                normH = Math.Max(minFrac, bottom - top);
            }
            UpdateOverlayLayout();
            args.Handled = true;
        };

        void EndDrag(PointerRoutedEventArgs args)
        {
            if (string.IsNullOrEmpty(dragMode)) return;
            dragMode = string.Empty;
            overlayCanvas.ReleasePointerCapture(args.Pointer);
            args.Handled = true;
        }
        overlayCanvas.PointerReleased += (_, args) => EndDrag(args);
        overlayCanvas.PointerCaptureLost += (_, _) => dragMode = string.Empty;

        var rotLeftBtn = new Button { Content = Loc.T("↺ Girar -90°") };
        var rotRightBtn = new Button { Content = Loc.T("↻ Girar +90°") };
        var resetBtn = new Button { Content = Loc.T("Restablecer") };
        rotLeftBtn.Click += async (_, _) => { rotationSteps = (rotationSteps + 3) % 4; await ReloadRotatedAsync(); };
        rotRightBtn.Click += async (_, _) => { rotationSteps = (rotationSteps + 1) % 4; await ReloadRotatedAsync(); };
        resetBtn.Click += async (_, _) =>
        {
            rotationSteps = 0;
            lockedAspect = null;
            await ReloadRotatedAsync();
        };

        var rotRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        rotRow.Children.Add(rotLeftBtn);
        rotRow.Children.Add(rotRightBtn);
        rotRow.Children.Add(resetBtn);

        var aspectRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        void AddAspectBtn(string label, double? ratio)
        {
            var b = new Button { Content = label, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
            b.Click += (_, _) => ApplyAspectPreset(ratio);
            aspectRow.Children.Add(b);
        }
        AddAspectBtn(Loc.T("Libre"), null);
        AddAspectBtn("1:1", 1.0);
        AddAspectBtn("4:3", 4.0 / 3.0);
        AddAspectBtn("16:9", 16.0 / 9.0);
        AddAspectBtn("9:16", 9.0 / 16.0);

        var stageHost = new Border
        {
            Width = stageW,
            Height = stageH,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(255, 16, 22, 26)),
            Child = new Grid { Children = { previewImg, overlayCanvas } }
        };

        var root = new StackPanel { Spacing = 10, Width = stageW };
        root.Children.Add(rotRow);
        root.Children.Add(aspectRow);
        root.Children.Add(stageHost);
        root.Children.Add(resLabel);

        await ReloadRotatedAsync();

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Recortar y girar imagen"),
            Content = root,
            PrimaryButtonText = Loc.T("Aplicar"),
            CloseButtonText = Loc.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            try
            {
                var (outPath, outBytes) = await ImageEditService.RenderRotatedAndCroppedAsync(
                    att.FilePath, rotationSteps, normX, normY, normW, normH);
                BitmapImage? newThumb = null;
                try
                {
                    newThumb = new BitmapImage { DecodePixelWidth = 120, UriSource = new Uri(outPath) };
                }
                catch { }
                att.ApplyEditedImage(outPath, outBytes, newThumb);
                Vm.NotifyPendingAttachmentEdited();
            }
            catch (Exception ex)
            {
                Vm.ShowError(Loc.IsEnglish
                    ? $"Could not process image: {ex.Message}"
                    : $"No se pudo procesar la imagen: {ex.Message}");
            }
        }
        sbSource.Dispose();
    }

    public void Shutdown()
    {
        Vm.ScrollToBottomRequested -= OnScrollToBottomRequested;
        Vm.ScrollToMessageRequested -= OnScrollToMessageRequested;
        Vm.TypingBubbleVisibilityChanged -= OnTypingBubbleVisibilityChanged;
        Vm.LanguageChanged -= OnLanguageChanged;
        Vm.ThemeChangeRequested -= OnThemeChangeRequested;
        Vm.WindowMaterialChangeRequested -= OnWindowMaterialChangeRequested;
        Vm.AcrylicOpacityChangeRequested -= OnAcrylicOpacityChangeRequested;
        Vm.BringWindowToFrontRequested -= OnBringWindowToFrontRequested;
        Vm.ExitApplicationRequested -= OnExitApplicationRequested;
        Vm.LightboxVideoSourceChanged -= OnLightboxVideoSourceChanged;
        Vm.LocalVideoFrameReady -= OnLocalVideoFrameReady;
        Vm.RemoteVideoFrameReady -= OnRemoteVideoFrameReady;
        Vm.PropertyChanged -= OnVmPropertyChanged;
        WhatsAppTextFormatter.CustomLinkClicked -= OnCustomMessageLinkClicked;
        NavRailGrid.Loaded -= OnNavRailLoaded;
        NavRailGrid.SizeChanged -= OnNavRailSizeChanged;
        CloseFloatingCallWindow();
        CancelActiveVideoEditorOverlay();
        CloseYouTubeMiniPlayer();
        try { _lightboxCts?.Cancel(); _lightboxCts?.Dispose(); } catch { }
        _lightboxCts = null;
        DisposeLightboxPlayer();
        Vm.Dispose();
    }
}
