using Microsoft.UI.Dispatching;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace ZapWin.Services;

public sealed class AudioPlayerService : IDisposable
{
    private static readonly double[] SpeedSteps = [1.0, 1.5, 2.0];
    private readonly MediaPlayer _player = new();
    private MediaSource? _currentSource;
    private DispatcherQueueTimer? _timer;
    private string? _activeMessageId;
    private double? _pendingSeekFraction;
    private int _speedIndex;
    private bool _disposed;

    public event Action<string, bool, double, TimeSpan>? PlaybackStateChanged;
    public event Action<string>? SpeedChanged;

    public string? ActiveMessageId => _activeMessageId;
    public double PlaybackSpeed => SpeedSteps[_speedIndex];
    public string PlaybackSpeedLabel => _speedIndex switch
    {
        1 => "1.5x",
        2 => "2x",
        _ => "1x"
    };

    public double CyclePlaybackSpeed()
    {
        _speedIndex = (_speedIndex + 1) % SpeedSteps.Length;
        try
        {
            _player.PlaybackSession.PlaybackRate = PlaybackSpeed;
        }
        catch
        {
        }
        SpeedChanged?.Invoke(PlaybackSpeedLabel);
        return PlaybackSpeed;
    }

    public AudioPlayerService()
    {
        _player.MediaOpened += OnMediaOpened;
        _player.MediaEnded += OnMediaEnded;
        _player.MediaFailed += OnMediaFailed;
    }

    private void OnMediaOpened(MediaPlayer sender, object args)
    {
        if (_pendingSeekFraction is double frac)
        {
            _pendingSeekFraction = null;
            try
            {
                var dur = sender.PlaybackSession.NaturalDuration;
                if (dur.TotalSeconds > 0)
                {
                    sender.PlaybackSession.Position = TimeSpan.FromSeconds(dur.TotalSeconds * Math.Clamp(frac, 0.0, 1.0));
                }
            }
            catch
            {
            }
        }
    }

    public void Seek(string messageId, string? filePath, double fraction)
    {
        double clamped = Math.Clamp(fraction, 0.0, 1.0);
        if (_activeMessageId == messageId)
        {
            try
            {
                var dur = _player.PlaybackSession.NaturalDuration;
                if (dur.TotalSeconds > 0)
                {
                    _player.PlaybackSession.Position = TimeSpan.FromSeconds(dur.TotalSeconds * clamped);
                    EmitState(_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing);
                    return;
                }
            }
            catch
            {
            }
            _pendingSeekFraction = clamped;
            return;
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        Stop();
        _activeMessageId = messageId;
        _pendingSeekFraction = clamped;
        _currentSource = MediaSource.CreateFromUri(new Uri(filePath));
        _player.Source = _currentSource;
        try { _player.PlaybackSession.PlaybackRate = PlaybackSpeed; } catch { }
        _player.Play();
        _timer?.Start();
        PlaybackStateChanged?.Invoke(messageId, true, clamped * 100.0, TimeSpan.Zero);
    }

    public void Initialize(DispatcherQueue dispatcher)
    {
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(150);
        _timer.Tick += OnTimerTick;
    }

    public void TogglePlayPause(string messageId, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        if (_activeMessageId == messageId)
        {
            if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
            {
                _player.Pause();
                _timer?.Stop();
                EmitState(false);
            }
            else
            {
                _player.Play();
                _timer?.Start();
                EmitState(true);
            }
            return;
        }

        Stop();
        _activeMessageId = messageId;
        _currentSource = MediaSource.CreateFromUri(new Uri(filePath));
        _player.Source = _currentSource;
        try { _player.PlaybackSession.PlaybackRate = PlaybackSpeed; } catch { }
        _player.Play();
        _timer?.Start();
        EmitState(true);
    }

    public void Stop()
    {
        var previous = _activeMessageId;
        _timer?.Stop();
        _player.Pause();
        _player.Source = null;
        _currentSource?.Dispose();
        _currentSource = null;
        _activeMessageId = null;
        if (previous is not null)
        {
            PlaybackStateChanged?.Invoke(previous, false, 0, TimeSpan.Zero);
        }
    }

    private void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        EmitState(_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing);
    }

    private void OnMediaEnded(MediaPlayer sender, object args)
    {
        var id = _activeMessageId;
        _activeMessageId = null;
        _timer?.Stop();
        if (id is not null)
        {
            PlaybackStateChanged?.Invoke(id, false, 0, TimeSpan.Zero);
        }
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        var id = _activeMessageId;
        _activeMessageId = null;
        _timer?.Stop();
        if (id is not null)
        {
            PlaybackStateChanged?.Invoke(id, false, 0, TimeSpan.Zero);
        }
    }

    private void EmitState(bool isPlaying)
    {
        if (_activeMessageId is null) return;
        var session = _player.PlaybackSession;
        var dur = session.NaturalDuration;
        var pos = session.Position;
        double progress = dur.TotalMilliseconds > 0
            ? Math.Clamp((pos.TotalMilliseconds / dur.TotalMilliseconds) * 100.0, 0, 100)
            : 0;
        PlaybackStateChanged?.Invoke(_activeMessageId, isPlaying, progress, pos);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Stop();
        _player.MediaEnded -= OnMediaEnded;
        _player.MediaFailed -= OnMediaFailed;
        _player.Dispose();
    }
}
