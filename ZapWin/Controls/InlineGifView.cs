using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Playback;
using ZapWin.Services;

namespace ZapWin.Controls;

/// <summary>
/// Lightweight, self-disposing inline looping GIF/MP4 player for WhatsApp GIF bubbles.
/// Automatically starts muted looping playback when loaded and disposes its MediaPlayer
/// and backing stream on Unloaded so virtualized ListViews never leak memory or handles.
/// </summary>
public sealed class InlineGifView : Grid
{
    public static readonly DependencyProperty SourcePathProperty =
        DependencyProperty.Register(
            nameof(SourcePath),
            typeof(string),
            typeof(InlineGifView),
            new PropertyMetadata(null, OnSourcePathChanged));

    public string? SourcePath
    {
        get => (string?)GetValue(SourcePathProperty);
        set => SetValue(SourcePathProperty, value);
    }

    private const int MaxActivePlayers = 6;
    private static int _activePlayers;

    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private MediaPlayerElement? _playerElement;
    private MediaPlayer? _player;
    private OpenedMediaSource? _openedSource;
    private CancellationTokenSource? _loadCts;
    private string? _loadedPath;
    private bool _isLoaded;
    private bool _ownsSlot;

    public InlineGifView()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private static bool IsSupportedVideoPath(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mov", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase);
    }

    private static void OnSourcePathChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is InlineGifView view && view._isLoaded)
        {
            view.SyncPlayback();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        SyncPlayback();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        DisposePlayer();
    }

    private void SyncPlayback()
    {
        var path = SourcePath;
        if (string.IsNullOrWhiteSpace(path) || !IsSupportedVideoPath(path) || !File.Exists(path))
        {
            DisposePlayer();
            return;
        }

        if (string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase) && _player is not null)
        {
            try { _player.Play(); } catch { }
            return;
        }

        DisposePlayer();

        if (Interlocked.Increment(ref _activePlayers) > MaxActivePlayers)
        {
            Interlocked.Decrement(ref _activePlayers);
            return;
        }
        _ownsSlot = true;

        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        var element = new MediaPlayerElement
        {
            AreTransportControlsEnabled = false,
            AutoPlay = false,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        _playerElement = element;
        _loadedPath = path;

        void StartWhenLoaded()
        {
            _ = OpenAndPlayAsync(element, path, ct);
        }

        element.Loaded += (_, _) => StartWhenLoaded();
        Children.Add(element);
    }

    private async Task OpenAndPlayAsync(MediaPlayerElement element, string path, CancellationToken ct)
    {
        if (!_isLoaded || ct.IsCancellationRequested || !ReferenceEquals(_playerElement, element)) return;

        try
        {
            var playPath = path;
            if (path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            {
                var compat = await Task.Run(() => VideoTrimService.CreateCompatiblePreviewMp4Async(path, ct), ct);
                if (string.IsNullOrEmpty(compat) || !File.Exists(compat)) return;
                playPath = compat;
            }

            var opened = await VideoTrimService.OpenMediaSourceAsync(playPath, ct);
            if (!_isLoaded || ct.IsCancellationRequested || !ReferenceEquals(_playerElement, element))
            {
                opened.Dispose();
                return;
            }

            var player = new MediaPlayer
            {
                IsMuted = true,
                IsLoopingEnabled = true,
                AutoPlay = false,
                Volume = 0
            };

            _player = player;
            _openedSource = opened;

            // Attach MediaPlayer to the loaded MediaPlayerElement BEFORE setting Source
            element.SetMediaPlayer(player);
            player.MediaOpened += OnMediaOpened;
            player.Source = opened.Source;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            DisposePlayer();
        }
    }

    private void OnMediaOpened(MediaPlayer sender, object args)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (!_isLoaded || !ReferenceEquals(_player, sender)) return;
            try { sender.Play(); } catch { }
        });
    }

    private void DisposePlayer()
    {
        _loadedPath = null;
        try { _loadCts?.Cancel(); _loadCts?.Dispose(); } catch { }
        _loadCts = null;

        if (_ownsSlot)
        {
            _ownsSlot = false;
            Interlocked.Decrement(ref _activePlayers);
        }
        try
        {
            if (_player is not null)
            {
                _player.MediaOpened -= OnMediaOpened;
                try { _player.Pause(); } catch { }
                try { _player.Source = null; } catch { }
            }
            if (_playerElement is not null)
            {
                try { _playerElement.SetMediaPlayer(null); } catch { }
                Children.Remove(_playerElement);
                _playerElement = null;
            }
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
            _playerElement = null;
            _player = null;
            _openedSource = null;
        }
    }
}
