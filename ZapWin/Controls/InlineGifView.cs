using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace ZapWin.Controls;

/// <summary>
/// Lightweight, self-disposing inline looping GIF/MP4 player for WhatsApp GIF bubbles.
/// Automatically starts muted looping playback when loaded and disposes its MediaPlayer
/// and MediaSource on Unloaded so virtualized ListViews never leak memory or handles.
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

    private MediaPlayerElement? _playerElement;
    private MediaPlayer? _player;
    private MediaSource? _source;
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

        try
        {
            _playerElement = new MediaPlayerElement
            {
                AreTransportControlsEnabled = false,
                AutoPlay = true,
                Stretch = Stretch.Uniform,
                IsHitTestVisible = false
            };
            Children.Add(_playerElement);

            _player = new MediaPlayer
            {
                IsMuted = true,
                IsLoopingEnabled = true,
                AutoPlay = true,
                Volume = 0
            };
            _source = MediaSource.CreateFromUri(new Uri(path));
            _player.Source = _source;
            _playerElement.SetMediaPlayer(_player);
            _loadedPath = path;
            _player.Play();
        }
        catch
        {
            DisposePlayer();
        }
    }

    private void DisposePlayer()
    {
        _loadedPath = null;
        if (_ownsSlot)
        {
            _ownsSlot = false;
            Interlocked.Decrement(ref _activePlayers);
        }
        try
        {
            if (_playerElement is not null)
            {
                _playerElement.SetMediaPlayer(null);
                Children.Remove(_playerElement);
                _playerElement = null;
            }
            if (_player is not null)
            {
                _player.Pause();
                _player.Source = null;
                _player.Dispose();
                _player = null;
            }
            _source?.Dispose();
            _source = null;
        }
        catch
        {
            _playerElement = null;
            _player = null;
            _source = null;
        }
    }
}
