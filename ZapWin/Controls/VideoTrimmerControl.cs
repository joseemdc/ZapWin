using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.UI;
using ZapWin.Services;

namespace ZapWin.Controls;

/// <summary>
/// Interactive video-editor style timeline trimmer with live playback preview,
/// filmstrip frame thumbnails, draggable In/Out handles, draggable window slide,
/// and playhead scrubbing.
/// </summary>
public sealed class VideoTrimmerControl : StackPanel, IDisposable
{
    private const double TrackHeight = 58.0;
    private const double HandleWidth = 16.0;
    private const double MinClipSeconds = 0.5;

    private enum DragMode { None, LeftHandle, RightHandle, WindowSlide, Playhead }

    private readonly MediaPlayerElement _playerElement;
    private readonly Border _previewHost;
    private readonly Border _statusOverlay;
    private readonly ProgressRing _statusRing;
    private readonly TextBlock _statusText;
    private readonly Grid _squareCropOverlay;
    private readonly Border _squareCropHole;
    private readonly Rectangle _cropLeftMask;
    private readonly Rectangle _cropRightMask;
    private readonly Button _playPauseBtn;
    private readonly FontIcon _playPauseIcon;
    private readonly TextBlock _currentTimeLabel;
    private readonly TextBlock _rangeSummaryLabel;
    private readonly Grid _timelineContainer;
    private readonly Grid _filmstripGrid;
    private readonly Canvas _overlayCanvas;
    private readonly Rectangle _leftDimMask;
    private readonly Rectangle _rightDimMask;
    private readonly Border _selectionWindow;
    private readonly Border _leftHandle;
    private readonly Border _rightHandle;
    private readonly Border _playheadNeedle;

    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private MediaPlayer? _player;
    private OpenedMediaSource? _openedSource;
    private DispatcherQueueTimer? _playheadTimer;
    private CancellationTokenSource? _loadCts;
    private DragMode _dragMode = DragMode.None;
    private double _dragOriginX;
    private double _dragOriginStart;
    private double _dragOriginEnd;
    private bool _wasPlayingBeforeDrag;
    private bool _isPlayerElementLoaded;
    private string? _pendingFilePath;
    private string? _sourceFilePath;
    private bool _usedFfmpegFallback;
    private bool _hasVideoFrames;
    private bool _hasProbedDuration;
    private bool _disposed;

    private double _totalDuration = 5.0;
    private double _startSeconds;
    private double _endSeconds = 5.0;
    private double? _maxSelectionSeconds;
    private bool _isMuted;
    private bool _showSquareCropGuide;

    public double TotalDurationSeconds => _totalDuration;
    public double StartSeconds => _startSeconds;
    public double EndSeconds => _endSeconds;
    public double SelectedDurationSeconds => Math.Max(MinClipSeconds, _endSeconds - _startSeconds);

    public double? MaxSelectionSeconds
    {
        get => _maxSelectionSeconds;
        set
        {
            _maxSelectionSeconds = value;
            ClampSelectionToConstraints();
            UpdateTimelineVisuals();
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            _isMuted = value;
            if (_player is not null)
            {
                _player.IsMuted = value;
            }
        }
    }

    public bool ShowSquareCropGuide
    {
        get => _showSquareCropGuide;
        set
        {
            _showSquareCropGuide = value;
            _squareCropOverlay.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            UpdateSquareCropOverlay();
        }
    }

    public event Action? SelectionChanged;

    public VideoTrimmerControl()
    {
        Spacing = 10;
        Width = 468;

        var accentBrush = new SolidColorBrush(Color.FromArgb(255, 0x25, 0xD3, 0x66));
        var dimBrush = new SolidColorBrush(Color.FromArgb(190, 0x09, 0x0E, 0x11));

        // 1. Live Video Preview Stage
        _playerElement = new MediaPlayerElement
        {
            AreTransportControlsEnabled = false,
            AutoPlay = false,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        _playerElement.Loaded += OnPlayerElementLoaded;

        _statusRing = new ProgressRing
        {
            Width = 16,
            Height = 16,
            IsActive = false,
            Visibility = Visibility.Collapsed
        };
        _statusText = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.White),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 360,
            VerticalAlignment = VerticalAlignment.Center
        };
        var statusRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusRow.Children.Add(_statusRing);
        statusRow.Children.Add(_statusText);
        _statusOverlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(200, 0x0B, 0x10, 0x14)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = statusRow
        };

        _cropLeftMask = new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)) };
        _cropRightMask = new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)) };
        _squareCropHole = new Border
        {
            Width = 220,
            Height = 220,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8)
        };
        _squareCropOverlay = new Grid
        {
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _squareCropOverlay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _squareCropOverlay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        _squareCropOverlay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_cropLeftMask, 0);
        Grid.SetColumn(_squareCropHole, 1);
        Grid.SetColumn(_cropRightMask, 2);
        _squareCropOverlay.Children.Add(_cropLeftMask);
        _squareCropOverlay.Children.Add(_squareCropHole);
        _squareCropOverlay.Children.Add(_cropRightMask);

        var previewGrid = new Grid
        {
            Height = 220,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x10, 0x16, 0x1A))
        };
        previewGrid.Children.Add(_playerElement);
        previewGrid.Children.Add(_squareCropOverlay);
        previewGrid.Children.Add(_statusOverlay);
        previewGrid.Tapped += (_, _) => TogglePlayPause();
        previewGrid.SizeChanged += (_, _) => UpdateSquareCropOverlay();

        _previewHost = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
            Child = previewGrid
        };
        Children.Add(_previewHost);

        // 2. Transport & Live Range Readout Strip
        _playPauseIcon = new FontIcon { FontSize = 13, Glyph = "\uE768" };
        _playPauseBtn = new Button
        {
            Width = 34,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Content = _playPauseIcon
        };
        ToolTipService.SetToolTip(_playPauseBtn, "Reproducir / Pausar vista previa");
        _playPauseBtn.Click += (_, _) => TogglePlayPause();

        _currentTimeLabel = new TextBlock
        {
            Text = "00:00.0",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.8
        };

        _rangeSummaryLabel = new TextBlock
        {
            Text = "00:00.0 – 00:05.0 · 5.0 s",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = accentBrush,
            VerticalAlignment = VerticalAlignment.Center
        };

        var transportBar = new Grid { ColumnSpacing = 8 };
        transportBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        transportBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        transportBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        transportBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_playPauseBtn, 0);
        Grid.SetColumn(_currentTimeLabel, 1);
        Grid.SetColumn(_rangeSummaryLabel, 3);
        transportBar.Children.Add(_playPauseBtn);
        transportBar.Children.Add(_currentTimeLabel);
        transportBar.Children.Add(_rangeSummaryLabel);
        Children.Add(transportBar);

        // 3. Visual Video-Editor Draggable Timeline Track
        _filmstripGrid = new Grid
        {
            Height = TrackHeight,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1A, 0x22, 0x28))
        };

        _leftDimMask = new Rectangle { Fill = dimBrush, Height = TrackHeight, IsHitTestVisible = false };
        _rightDimMask = new Rectangle { Fill = dimBrush, Height = TrackHeight, IsHitTestVisible = false };

        _selectionWindow = new Border
        {
            Height = TrackHeight,
            Background = new SolidColorBrush(Color.FromArgb(26, 0x25, 0xD3, 0x66)),
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(0, 3, 0, 3)
        };
        ToolTipService.SetToolTip(_selectionWindow, "Arrastra para desplazar el fragmento");

        _leftHandle = CreateGripHandle(accentBrush, isLeft: true);
        _rightHandle = CreateGripHandle(accentBrush, isLeft: false);

        _playheadNeedle = new Border
        {
            Width = 3,
            Height = TrackHeight + 6,
            CornerRadius = new CornerRadius(1.5),
            Background = new SolidColorBrush(Colors.White),
            IsHitTestVisible = false
        };

        _overlayCanvas = new Canvas { Height = TrackHeight };
        _overlayCanvas.Children.Add(_leftDimMask);
        _overlayCanvas.Children.Add(_rightDimMask);
        _overlayCanvas.Children.Add(_selectionWindow);
        _overlayCanvas.Children.Add(_leftHandle);
        _overlayCanvas.Children.Add(_rightHandle);
        _overlayCanvas.Children.Add(_playheadNeedle);

        _timelineContainer = new Grid
        {
            Height = TrackHeight,
            Background = new SolidColorBrush(Colors.Transparent)
        };
        _timelineContainer.Children.Add(_filmstripGrid);
        _timelineContainer.Children.Add(_overlayCanvas);

        _timelineContainer.SizeChanged += (_, _) => UpdateTimelineVisuals();
        _timelineContainer.PointerPressed += OnTimelinePointerPressed;
        _timelineContainer.PointerMoved += OnTimelinePointerMoved;
        _timelineContainer.PointerReleased += OnTimelinePointerReleased;
        _timelineContainer.PointerCanceled += OnTimelinePointerReleased;

        var trackFrame = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            Child = _timelineContainer
        };
        Children.Add(trackFrame);

        var hintText = new TextBlock
        {
            Text = "Arrastra los extremos verdes para recortar o desliza el centro para mover el tramo.",
            FontSize = 11,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap
        };
        Children.Add(hintText);

        Unloaded += (_, _) => Dispose();
    }

    private static Border CreateGripHandle(Brush accentBrush, bool isLeft)
    {
        var grip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        grip.Children.Add(new Rectangle
        {
            Width = 2,
            Height = 18,
            RadiusX = 1,
            RadiusY = 1,
            Fill = new SolidColorBrush(Color.FromArgb(230, 0x0A, 0x16, 0x10))
        });
        grip.Children.Add(new Rectangle
        {
            Width = 2,
            Height = 18,
            RadiusX = 1,
            RadiusY = 1,
            Fill = new SolidColorBrush(Color.FromArgb(230, 0x0A, 0x16, 0x10))
        });

        var handle = new Border
        {
            Width = HandleWidth,
            Height = TrackHeight,
            Background = accentBrush,
            CornerRadius = isLeft ? new CornerRadius(6, 0, 0, 6) : new CornerRadius(0, 6, 6, 0),
            Child = grip
        };
        ToolTipService.SetToolTip(handle, isLeft ? "Arrastra para fijar el inicio" : "Arrastra para fijar el final");
        return handle;
    }

    private void SetStatusOverlay(string? message, bool showSpinner)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _statusRing.IsActive = false;
            _statusRing.Visibility = Visibility.Collapsed;
            _statusOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        _statusText.Text = message;
        _statusRing.IsActive = showSpinner;
        _statusRing.Visibility = showSpinner ? Visibility.Visible : Visibility.Collapsed;
        _statusOverlay.Visibility = Visibility.Visible;
    }

    private void OnPlayerElementLoaded(object sender, RoutedEventArgs e)
    {
        _isPlayerElementLoaded = true;
        if (!_disposed && !string.IsNullOrEmpty(_pendingFilePath))
        {
            var path = _pendingFilePath;
            _pendingFilePath = null;
            _ = BeginLoadAsync(path);
        }
    }

    public Task LoadVideoAsync(string filePath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath)) return Task.CompletedTask;

        if (!_isPlayerElementLoaded && !_playerElement.IsLoaded)
        {
            _pendingFilePath = filePath;
            return Task.CompletedTask;
        }

        _isPlayerElementLoaded = true;
        return BeginLoadAsync(filePath);
    }

    private async Task BeginLoadAsync(string filePath)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        _sourceFilePath = filePath;
        _usedFfmpegFallback = false;
        _hasVideoFrames = false;
        _hasProbedDuration = false;
        DisposePlayer();
        SetStatusOverlay("Cargando vista previa…", showSpinner: true);

        // Start filmstrip + duration probe in parallel
        var probeTask = Task.Run(() => VideoTrimService.ProbeVideoAsync(filePath, 10, ct), ct);

        // Animated GIFs cannot be played directly by MediaPlayer: transcode straight to H.264 preview
        if (filePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            _ = TriggerFfmpegPreviewFallbackAsync("GIF animado", ct);
        }
        else
        {
            await AttachAndOpenPlayerAsync(filePath, ct);
        }

        // Apply probed duration and filmstrip thumbnails when ready
        try
        {
            var probe = await probeTask;
            if (_disposed || ct.IsCancellationRequested) return;

            if (probe.DurationSeconds > 0.2)
            {
                _hasProbedDuration = true;
                _totalDuration = probe.DurationSeconds;
                _startSeconds = 0.0;
                _endSeconds = _maxSelectionSeconds.HasValue
                    ? Math.Min(_totalDuration, _maxSelectionSeconds.Value)
                    : _totalDuration;
                ClampSelectionToConstraints();
                UpdateTimelineVisuals();
                SelectionChanged?.Invoke();
            }

            await PopulateFilmstripAsync(probe.FilmstripFrames, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.LogCrash("VideoTrimmer.Probe", ex, filePath);
        }
    }

    private async Task AttachAndOpenPlayerAsync(string playPath, CancellationToken ct)
    {
        try
        {
            var opened = await VideoTrimService.OpenMediaSourceAsync(playPath, ct);
            if (_disposed || ct.IsCancellationRequested)
            {
                opened.Dispose();
                return;
            }

            DisposePlayer();

            var player = new MediaPlayer
            {
                IsMuted = _isMuted,
                IsLoopingEnabled = false,
                AutoPlay = false
            };

            _player = player;
            _openedSource = opened;

            // Attach MediaPlayer to the loaded MediaPlayerElement BEFORE assigning Source
            // so the underlying MediaPlayerPresenter binds its Composition surface first.
            _playerElement.SetMediaPlayer(player);
            player.MediaOpened += OnMediaOpened;
            player.MediaFailed += OnMediaFailed;
            player.Source = opened.Source;

            _playheadTimer = _dispatcher.CreateTimer();
            _playheadTimer.Interval = TimeSpan.FromMilliseconds(50);
            _playheadTimer.Tick += OnPlayheadTick;
            _playheadTimer.Start();

            // Safety watchdog: if a broken container/codec neither opens nor fails within 8s, trigger FFmpeg fallback
            _ = WatchdogOpenAsync(player, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.LogCrash("VideoTrimmer.Attach", ex, playPath);
            await TriggerFfmpegPreviewFallbackAsync(ex.Message, ct);
        }
    }

    private async Task WatchdogOpenAsync(MediaPlayer expectedPlayer, CancellationToken ct)
    {
        try
        {
            await Task.Delay(8000, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_disposed || _hasVideoFrames || !ReferenceEquals(_player, expectedPlayer)) return;
        App.LogCrash("VideoTrimmer.OpenTimeout", null, $"MediaOpened no disparó en 8s: {_sourceFilePath}");
        await TriggerFfmpegPreviewFallbackAsync("Tiempo de espera agotado al abrir el vídeo", ct);
    }

    private void OnMediaOpened(MediaPlayer sender, object args)
    {
        _dispatcher.TryEnqueue(async () =>
        {
            if (_disposed || !ReferenceEquals(_player, sender)) return;
            var ct = _loadCts?.Token ?? CancellationToken.None;
            try
            {
                var session = sender.PlaybackSession;

                // Some codecs (e.g. HEVC/H.265 or AV1 without Store extensions) fire MediaOpened
                // for the audio track while leaving video dimensions at 0x0 (black screen).
                if (session.NaturalVideoWidth == 0 && session.NaturalVideoHeight == 0)
                {
                    try { await Task.Delay(350, ct); } catch (OperationCanceledException) { return; }
                    if (_disposed || !ReferenceEquals(_player, sender)) return;

                    if (session.NaturalVideoWidth == 0 && session.NaturalVideoHeight == 0)
                    {
                        App.LogCrash("VideoTrimmer.NoVideoTrack", null, $"Video sin pista decodificable (0x0): {_sourceFilePath}");
                        await TriggerFfmpegPreviewFallbackAsync("Códec de vídeo sin soporte nativo", ct);
                        return;
                    }
                }

                _hasVideoFrames = true;
                SetStatusOverlay(null, showSpinner: false);

                var dur = session.NaturalDuration.TotalSeconds;
                if (double.IsFinite(dur) && dur > 0.2 && (!_hasProbedDuration || Math.Abs(dur - _totalDuration) > 0.25))
                {
                    _totalDuration = dur;
                    _endSeconds = _maxSelectionSeconds.HasValue
                        ? Math.Min(_totalDuration, _startSeconds + _maxSelectionSeconds.Value)
                        : _totalDuration;
                    ClampSelectionToConstraints();
                    UpdateTimelineVisuals();
                    SelectionChanged?.Invoke();
                }

                session.Position = TimeSpan.FromSeconds(Math.Clamp(_startSeconds, 0.0, _totalDuration));
                sender.Play();
                _playPauseIcon.Glyph = "\uE769";
            }
            catch (Exception ex)
            {
                App.LogCrash("VideoTrimmer.OnMediaOpened", ex, _sourceFilePath);
            }
        });
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        _dispatcher.TryEnqueue(async () =>
        {
            if (_disposed || !ReferenceEquals(_player, sender)) return;
            var ct = _loadCts?.Token ?? CancellationToken.None;
            var detail = $"{args.Error}: {args.ErrorMessage} ({args.ExtendedErrorCode?.Message})";
            App.LogCrash("VideoTrimmer.MediaFailed", args.ExtendedErrorCode, $"{detail} | {_sourceFilePath}");
            await TriggerFfmpegPreviewFallbackAsync(detail, ct);
        });
    }

    private async Task TriggerFfmpegPreviewFallbackAsync(string reason, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested) return;

        if (!_usedFfmpegFallback && !string.IsNullOrEmpty(_sourceFilePath))
        {
            _usedFfmpegFallback = true;
            DisposePlayer();
            SetStatusOverlay("Preparando vista previa compatible…", showSpinner: true);

            try
            {
                var compatPath = await Task.Run(
                    () => VideoTrimService.CreateCompatiblePreviewMp4Async(_sourceFilePath, ct),
                    ct);
                if (_disposed || ct.IsCancellationRequested) return;

                if (!string.IsNullOrEmpty(compatPath) && File.Exists(compatPath))
                {
                    await AttachAndOpenPlayerAsync(compatPath, ct);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                App.LogCrash("VideoTrimmer.FallbackFailed", ex, $"{reason} | {_sourceFilePath}");
            }
        }

        if (!_disposed)
        {
            SetStatusOverlay(
                "No se pudo previsualizar este formato en Windows (puedes recortarlo igualmente usando la línea de tiempo).",
                showSpinner: false);
        }
    }

    private async Task PopulateFilmstripAsync(List<byte[]> frames, CancellationToken ct)
    {
        _filmstripGrid.Children.Clear();
        _filmstripGrid.ColumnDefinitions.Clear();
        if (frames.Count == 0) return;

        for (int i = 0; i < frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            _filmstripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var bmp = new BitmapImage();
            try
            {
                using var ms = new InMemoryRandomAccessStream();
                await ms.WriteAsync(frames[i].AsBuffer()).AsTask(ct);
                ms.Seek(0);
                await bmp.SetSourceAsync(ms).AsTask(ct);
            }
            catch
            {
                continue;
            }

            var img = new Image
            {
                Source = bmp,
                Stretch = Stretch.UniformToFill,
                IsHitTestVisible = false
            };
            Grid.SetColumn(img, i);
            _filmstripGrid.Children.Add(img);
        }
    }

    private void TogglePlayPause()
    {
        if (_player is null || !_hasVideoFrames) return;
        try
        {
            if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
            {
                _player.Pause();
                _playPauseIcon.Glyph = "\uE768";
            }
            else
            {
                var pos = _player.PlaybackSession.Position.TotalSeconds;
                if (pos < _startSeconds || pos >= _endSeconds - 0.05)
                {
                    _player.PlaybackSession.Position = TimeSpan.FromSeconds(_startSeconds);
                }
                _player.Play();
                _playPauseIcon.Glyph = "\uE769";
            }
        }
        catch
        {
        }
    }

    private void OnPlayheadTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _player is null || _dragMode != DragMode.None) return;
        try
        {
            var session = _player.PlaybackSession;
            var pos = session.Position.TotalSeconds;
            if (session.PlaybackState == MediaPlaybackState.Playing)
            {
                _playPauseIcon.Glyph = "\uE769";
                if (pos >= _endSeconds || pos < _startSeconds - 0.15)
                {
                    session.Position = TimeSpan.FromSeconds(_startSeconds);
                    pos = _startSeconds;
                }
            }
            else
            {
                _playPauseIcon.Glyph = "\uE768";
            }

            UpdatePlayheadPosition(pos);
        }
        catch
        {
        }
    }

    private void OnTimelinePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        double w = _timelineContainer.ActualWidth;
        if (w <= HandleWidth * 2 || _totalDuration <= 0) return;

        var pt = e.GetCurrentPoint(_timelineContainer);
        double x = pt.Position.X;
        double startEdge = TimeToX(_startSeconds, w);
        double endEdge = TimeToX(_endSeconds, w);
        double leftHandleX = Math.Clamp(startEdge - HandleWidth, 0.0, Math.Max(0.0, w - HandleWidth * 2));
        double rightHandleX = Math.Clamp(endEdge, leftHandleX + HandleWidth, Math.Max(HandleWidth, w - HandleWidth));

        // Generous hit targets (+/- 6 px around each 16 px handle)
        if (x >= leftHandleX - 6 && x <= leftHandleX + HandleWidth + 6)
        {
            _dragMode = DragMode.LeftHandle;
        }
        else if (x >= rightHandleX - 6 && x <= rightHandleX + HandleWidth + 6)
        {
            _dragMode = DragMode.RightHandle;
        }
        else if (x > leftHandleX + HandleWidth + 6 && x < rightHandleX - 6)
        {
            // Upper/lower rail drags the whole selection window; center scrubs playhead unless MaxSelectionSeconds is active
            _dragMode = (pt.Position.Y <= 14 || pt.Position.Y >= TrackHeight - 14 || _maxSelectionSeconds.HasValue)
                ? DragMode.WindowSlide
                : DragMode.Playhead;
        }
        else
        {
            _dragMode = DragMode.Playhead;
        }

        _dragOriginX = x;
        _dragOriginStart = _startSeconds;
        _dragOriginEnd = _endSeconds;
        _wasPlayingBeforeDrag = _player?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        try { _player?.Pause(); } catch { }
        _playPauseIcon.Glyph = "\uE768";

        _timelineContainer.CapturePointer(e.Pointer);
        ApplyDragAt(x);
        e.Handled = true;
    }

    private void OnTimelinePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragMode == DragMode.None) return;
        var pt = e.GetCurrentPoint(_timelineContainer);
        ApplyDragAt(pt.Position.X);
        e.Handled = true;
    }

    private void OnTimelinePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragMode == DragMode.None) return;
        _dragMode = DragMode.None;
        try { _timelineContainer.ReleasePointerCapture(e.Pointer); } catch { }

        if (_wasPlayingBeforeDrag && _player is not null)
        {
            try
            {
                var pos = _player.PlaybackSession.Position.TotalSeconds;
                if (pos < _startSeconds || pos >= _endSeconds - 0.05)
                {
                    _player.PlaybackSession.Position = TimeSpan.FromSeconds(_startSeconds);
                }
                _player.Play();
                _playPauseIcon.Glyph = "\uE769";
            }
            catch
            {
            }
        }
        e.Handled = true;
    }

    private void ApplyDragAt(double x)
    {
        double w = _timelineContainer.ActualWidth;
        if (w <= HandleWidth * 2 || _totalDuration <= 0) return;

        double minClip = Math.Min(MinClipSeconds, _totalDuration);
        double maxClip = _maxSelectionSeconds.HasValue
            ? Math.Min(_maxSelectionSeconds.Value, _totalDuration)
            : _totalDuration;

        double previewTargetSec = _startSeconds;

        switch (_dragMode)
        {
            case DragMode.LeftHandle:
            {
                double t = XToTime(x + HandleWidth * 0.5, w);
                _startSeconds = Math.Clamp(t, 0.0, Math.Max(0.0, _totalDuration - minClip));
                if (_endSeconds - _startSeconds < minClip)
                {
                    _endSeconds = Math.Min(_totalDuration, _startSeconds + minClip);
                }
                else if (_endSeconds - _startSeconds > maxClip)
                {
                    _endSeconds = Math.Min(_totalDuration, _startSeconds + maxClip);
                }
                previewTargetSec = _startSeconds;
                break;
            }
            case DragMode.RightHandle:
            {
                double t = XToTime(x - HandleWidth * 0.5, w);
                _endSeconds = Math.Clamp(t, minClip, _totalDuration);
                if (_endSeconds - _startSeconds < minClip)
                {
                    _startSeconds = Math.Max(0.0, _endSeconds - minClip);
                }
                else if (_endSeconds - _startSeconds > maxClip)
                {
                    _startSeconds = Math.Max(0.0, _endSeconds - maxClip);
                }
                previewTargetSec = _endSeconds;
                break;
            }
            case DragMode.WindowSlide:
            {
                double usable = Math.Max(1.0, w - HandleWidth * 2);
                double deltaSec = ((x - _dragOriginX) / usable) * _totalDuration;
                double span = _dragOriginEnd - _dragOriginStart;
                double nextStart = Math.Clamp(_dragOriginStart + deltaSec, 0.0, Math.Max(0.0, _totalDuration - span));
                _startSeconds = nextStart;
                _endSeconds = Math.Min(_totalDuration, nextStart + span);
                previewTargetSec = _startSeconds;
                break;
            }
            case DragMode.Playhead:
            {
                double t = XToTime(x, w);
                previewTargetSec = Math.Clamp(t, _startSeconds, _endSeconds);
                break;
            }
        }

        UpdateTimelineVisuals();
        UpdatePlayheadPosition(previewTargetSec);
        SeekPreview(previewTargetSec);
        SelectionChanged?.Invoke();
    }

    private void SeekPreview(double seconds)
    {
        if (_player is null || !_hasVideoFrames) return;
        try
        {
            _player.PlaybackSession.Position = TimeSpan.FromSeconds(Math.Clamp(seconds, 0.0, _totalDuration));
        }
        catch
        {
        }
    }

    private void ClampSelectionToConstraints()
    {
        double minClip = Math.Min(MinClipSeconds, _totalDuration);
        _startSeconds = Math.Clamp(_startSeconds, 0.0, Math.Max(0.0, _totalDuration - minClip));
        _endSeconds = Math.Clamp(_endSeconds, _startSeconds + minClip, _totalDuration);
        if (_maxSelectionSeconds.HasValue && (_endSeconds - _startSeconds) > _maxSelectionSeconds.Value)
        {
            _endSeconds = Math.Min(_totalDuration, _startSeconds + _maxSelectionSeconds.Value);
        }
    }

    private double TimeToX(double seconds, double trackWidth)
    {
        double usable = Math.Max(1.0, trackWidth - HandleWidth * 2);
        double frac = _totalDuration > 0 ? Math.Clamp(seconds / _totalDuration, 0.0, 1.0) : 0.0;
        return HandleWidth + frac * usable;
    }

    private double XToTime(double x, double trackWidth)
    {
        double usable = Math.Max(1.0, trackWidth - HandleWidth * 2);
        double frac = Math.Clamp((x - HandleWidth) / usable, 0.0, 1.0);
        return frac * _totalDuration;
    }

    private void UpdateTimelineVisuals()
    {
        double w = _timelineContainer.ActualWidth;
        if (w <= HandleWidth * 2) return;

        double startEdge = TimeToX(_startSeconds, w);
        double endEdge = TimeToX(_endSeconds, w);

        double leftHandleX = Math.Clamp(startEdge - HandleWidth, 0.0, Math.Max(0.0, w - HandleWidth * 2));
        double rightHandleX = Math.Clamp(endEdge, leftHandleX + HandleWidth, Math.Max(HandleWidth, w - HandleWidth));

        _leftDimMask.Width = Math.Max(0.0, leftHandleX);
        Canvas.SetLeft(_leftDimMask, 0);

        double rightMaskStart = rightHandleX + HandleWidth;
        _rightDimMask.Width = Math.Max(0.0, w - rightMaskStart);
        Canvas.SetLeft(_rightDimMask, rightMaskStart);

        Canvas.SetLeft(_leftHandle, leftHandleX);
        Canvas.SetLeft(_rightHandle, rightHandleX);

        double innerLeft = leftHandleX + HandleWidth;
        double innerWidth = Math.Max(0.0, rightHandleX - innerLeft);
        Canvas.SetLeft(_selectionWindow, innerLeft);
        _selectionWindow.Width = innerWidth;

        var dur = SelectedDurationSeconds;
        var maxHint = _maxSelectionSeconds.HasValue ? $" / máx. {_maxSelectionSeconds.Value:0.#} s" : string.Empty;
        _rangeSummaryLabel.Text = $"{FormatTime(_startSeconds)} – {FormatTime(_endSeconds)} · {dur:0.0} s{maxHint}";

        UpdatePlayheadPosition(_player?.PlaybackSession.Position.TotalSeconds ?? _startSeconds);
    }

    private void UpdatePlayheadPosition(double seconds)
    {
        double w = _timelineContainer.ActualWidth;
        if (w <= HandleWidth * 2) return;

        double clamped = Math.Clamp(seconds, _startSeconds, _endSeconds);
        double px = TimeToX(clamped, w) - 1.5;
        Canvas.SetLeft(_playheadNeedle, Math.Clamp(px, 0.0, Math.Max(0.0, w - 3)));
        Canvas.SetTop(_playheadNeedle, -3);
        _currentTimeLabel.Text = FormatTime(clamped);
    }

    private void UpdateSquareCropOverlay()
    {
        if (!_showSquareCropGuide) return;
        double h = _previewHost.ActualHeight > 0 ? _previewHost.ActualHeight : 220;
        _squareCropHole.Width = h;
        _squareCropHole.Height = h;
        if (_squareCropOverlay.ColumnDefinitions.Count == 3)
        {
            _squareCropOverlay.ColumnDefinitions[1].Width = new GridLength(h);
        }
    }

    private static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;
        int mins = (int)(seconds / 60.0);
        double rem = seconds - mins * 60.0;
        return $"{mins:D2}:{rem:00.0}";
    }

    private void DisposePlayer()
    {
        try
        {
            _playheadTimer?.Stop();
            _playheadTimer = null;
            if (_player is not null)
            {
                _player.MediaOpened -= OnMediaOpened;
                _player.MediaFailed -= OnMediaFailed;
                try { _player.Pause(); } catch { }
                try { _player.Source = null; } catch { }
            }
            try { _playerElement.SetMediaPlayer(null); } catch { }
            if (_player is not null)
            {
                try { _player.Dispose(); } catch { }
                _player = null;
            }
            _openedSource?.Dispose();
            _openedSource = null;
        }
        catch
        {
            _player = null;
            _openedSource = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _playerElement.Loaded -= OnPlayerElementLoaded;
        try { _loadCts?.Cancel(); _loadCts?.Dispose(); } catch { }
        _loadCts = null;
        DisposePlayer();
    }
}
