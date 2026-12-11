using Microsoft.UI.Dispatching;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace ZapWin.Services;

public sealed class VoiceRecorderService : IDisposable
{
    private MediaCapture? _capture;
    private StorageFile? _outputFile;
    private DispatcherQueueTimer? _timer;
    private DateTimeOffset _startedAt;
    private bool _isRecording;
    private bool _disposed;

    public bool IsRecording => _isRecording;

    public event Action<TimeSpan>? DurationTick;

    public void Initialize(DispatcherQueue dispatcher)
    {
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(250);
        _timer.Tick += (_, _) =>
        {
            if (_isRecording)
            {
                DurationTick?.Invoke(DateTimeOffset.UtcNow - _startedAt);
            }
        };
    }

    public async Task<(bool Ok, string? Error)> StartAsync()
    {
        if (_isRecording) return (true, null);

        try
        {
            var settings = new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Audio,
                MediaCategory = MediaCategory.Speech
            };

            _capture = new MediaCapture();
            await _capture.InitializeAsync(settings);

            var dir = Path.Combine(Path.GetTempPath(), "ZapWinRecordings");
            Directory.CreateDirectory(dir);
            var folder = await StorageFolder.GetFolderFromPathAsync(dir);
            _outputFile = await folder.CreateFileAsync(
                $"voice_{DateTime.Now:yyyyMMdd_HHmmss}.m4a",
                CreationCollisionOption.GenerateUniqueName);

            var profile = MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Low);
            await _capture.StartRecordToStorageFileAsync(profile, _outputFile);

            _startedAt = DateTimeOffset.UtcNow;
            _isRecording = true;
            _timer?.Start();
            return (true, null);
        }
        catch (UnauthorizedAccessException)
        {
            CleanupCapture();
            return (false, "Permiso de micrófono denegado en Windows. Actívalo en Configuración → Privacidad y seguridad → Micrófono.");
        }
        catch (Exception ex)
        {
            CleanupCapture();
            return (false, $"No se pudo iniciar la grabación de voz: {ex.Message}");
        }
    }

    public async Task<(string? FilePath, uint DurationSeconds)> StopAndSaveAsync()
    {
        if (!_isRecording || _capture is null)
        {
            return (null, 0);
        }

        _isRecording = false;
        _timer?.Stop();
        var elapsed = Math.Max(1u, (uint)Math.Round((DateTimeOffset.UtcNow - _startedAt).TotalSeconds));
        var filePath = _outputFile?.Path;

        try
        {
            await _capture.StopRecordAsync();
        }
        catch
        {
            filePath = null;
        }
        finally
        {
            CleanupCapture();
        }

        return (filePath, elapsed);
    }

    public async Task CancelAsync()
    {
        if (!_isRecording)
        {
            CleanupCapture();
            return;
        }

        _isRecording = false;
        _timer?.Stop();
        var filePath = _outputFile?.Path;
        try
        {
            if (_capture is not null)
            {
                await _capture.StopRecordAsync();
            }
        }
        catch
        {
        }
        finally
        {
            CleanupCapture();
        }

        if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
        {
            try { File.Delete(filePath); } catch { }
        }
    }

    private void CleanupCapture()
    {
        _capture?.Dispose();
        _capture = null;
        _outputFile = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Stop();
        CleanupCapture();
    }
}
