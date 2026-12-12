using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ZapWin.Services;

public enum VoiceRecorderState
{
    Idle,
    Recording,
    Paused,
    Stopped
}

public sealed class VoiceRecorderService : IDisposable
{
    private const int SampleRate = 16_000;
    private const int Channels = 1;
    private const int BitsPerSample = 16;
    private const int BytesPerSec = SampleRate * Channels * (BitsPerSample / 8); // 32,000 B/s
    private const int BufferCount = 4;
    private const int BufferBytes = 1920; // 60 ms per chunk

    private const uint CallbackEvent = 0x00050000;
    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint WhdrDone = 0x00000001;

    private readonly object _sync = new();
    private readonly MemoryStream _pcmStream = new();
    private readonly List<float> _peaks = [];
    private double _rollingPeak = 0.04;

    private DispatcherQueue? _dispatcher;
    private DispatcherQueueTimer? _uiTimer;

    private IntPtr _hWaveIn;
    private AutoResetEvent? _waveEvent;
    private Thread? _captureThread;
    private volatile bool _captureRunning;
    private byte[][]? _buffers;
    private GCHandle[]? _bufferHandles;
    private GCHandle[]? _headerHandles;
    private IntPtr[]? _headerPtrs;

    private string? _previewWavPath;
    private MediaPlayer? _previewPlayer;
    private MediaSource? _previewSource;
    private IRandomAccessStream? _previewStream;
    private bool _isPlayingPreview;

    private bool _disposed;

    public VoiceRecorderState State { get; private set; } = VoiceRecorderState.Idle;
    public bool IsRecording => State == VoiceRecorderState.Recording;
    public bool IsActive => State != VoiceRecorderState.Idle;
    public bool IsPlayingPreview => _isPlayingPreview;

    public TimeSpan RecordedDuration
    {
        get
        {
            lock (_sync)
            {
                return TimeSpan.FromSeconds(_pcmStream.Length / (double)BytesPerSec);
            }
        }
    }

    public IReadOnlyList<float> GetPeaksSnapshot()
    {
        lock (_sync)
        {
            return _peaks.ToArray();
        }
    }

    public event Action<TimeSpan>? DurationTick;
    public event Action<VoiceRecorderState>? StateChanged;
    public event Action<IReadOnlyList<float>, TimeSpan>? WaveformUpdated;
    public event Action<bool, double, TimeSpan, TimeSpan>? PreviewPlaybackUpdated;

    public void Initialize(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _uiTimer = dispatcher.CreateTimer();
        _uiTimer.Interval = TimeSpan.FromMilliseconds(60);
        _uiTimer.Tick += OnUiTimerTick;
    }

    private void OnUiTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (State == VoiceRecorderState.Recording)
        {
            TimeSpan dur;
            float[] snapshot;
            lock (_sync)
            {
                dur = TimeSpan.FromSeconds(_pcmStream.Length / (double)BytesPerSec);
                snapshot = _peaks.ToArray();
            }
            DurationTick?.Invoke(dur);
            WaveformUpdated?.Invoke(snapshot, dur);
        }
        else if (_isPlayingPreview && _previewPlayer is not null)
        {
            try
            {
                var session = _previewPlayer.PlaybackSession;
                var total = session.NaturalDuration > TimeSpan.Zero ? session.NaturalDuration : RecordedDuration;
                var pos = session.Position;
                double progress = total.TotalSeconds > 0.01
                    ? Math.Clamp(pos.TotalSeconds / total.TotalSeconds, 0.0, 1.0)
                    : 0.0;
                PreviewPlaybackUpdated?.Invoke(true, progress, pos, total);
            }
            catch
            {
            }
        }
    }

    public Task<(bool Ok, string? Error)> StartAsync()
    {
        if (State != VoiceRecorderState.Idle)
        {
            return Task.FromResult<(bool, string?)>((true, null));
        }

        DisposePreviewPlayer();
        DeleteTempFile(ref _previewWavPath);
        lock (_sync)
        {
            _pcmStream.SetLength(0);
            _peaks.Clear();
            _rollingPeak = 0.04;
        }

        var (ok, err) = BeginWaveCapture();
        if (!ok)
        {
            State = VoiceRecorderState.Idle;
            return Task.FromResult<(bool, string?)>((false, err));
        }

        State = VoiceRecorderState.Recording;
        _uiTimer?.Start();
        StateChanged?.Invoke(State);
        return Task.FromResult<(bool, string?)>((true, null));
    }

    public async Task PauseAsync()
    {
        if (State != VoiceRecorderState.Recording) return;

        await Task.Run(StopWaveCapture);
        State = VoiceRecorderState.Paused;
        await WritePreviewWavAsync();
        _uiTimer?.Stop();

        var dur = RecordedDuration;
        var peaks = GetPeaksSnapshot();
        DurationTick?.Invoke(dur);
        WaveformUpdated?.Invoke(peaks, dur);
        PreviewPlaybackUpdated?.Invoke(false, 0.0, TimeSpan.Zero, dur);
        StateChanged?.Invoke(State);
    }

    public Task<(bool Ok, string? Error)> ResumeAsync()
    {
        if (State != VoiceRecorderState.Paused)
        {
            return Task.FromResult<(bool, string?)>((false, null));
        }

        StopPreviewPlayback();
        DisposePreviewPlayer();
        DeleteTempFile(ref _previewWavPath);

        var (ok, err) = BeginWaveCapture();
        if (!ok)
        {
            return Task.FromResult<(bool, string?)>((false, err));
        }

        State = VoiceRecorderState.Recording;
        _uiTimer?.Start();
        StateChanged?.Invoke(State);
        return Task.FromResult<(bool, string?)>((true, null));
    }

    public async Task StopForPreviewAsync()
    {
        if (State == VoiceRecorderState.Idle || State == VoiceRecorderState.Stopped) return;

        if (State == VoiceRecorderState.Recording)
        {
            await Task.Run(StopWaveCapture);
        }

        State = VoiceRecorderState.Stopped;
        if (string.IsNullOrEmpty(_previewWavPath) || !File.Exists(_previewWavPath))
        {
            await WritePreviewWavAsync();
        }

        if (!_isPlayingPreview)
        {
            _uiTimer?.Stop();
        }

        var dur = RecordedDuration;
        var peaks = GetPeaksSnapshot();
        DurationTick?.Invoke(dur);
        WaveformUpdated?.Invoke(peaks, dur);
        if (!_isPlayingPreview)
        {
            PreviewPlaybackUpdated?.Invoke(false, 0.0, TimeSpan.Zero, dur);
        }
        StateChanged?.Invoke(State);
    }

    public async Task TogglePreviewPlaybackAsync()
    {
        if (State is not (VoiceRecorderState.Paused or VoiceRecorderState.Stopped))
        {
            return;
        }

        if (_isPlayingPreview && _previewPlayer is not null)
        {
            try { _previewPlayer.Pause(); } catch { }
            _isPlayingPreview = false;
            _uiTimer?.Stop();
            var total = RecordedDuration;
            var pos = SafeGetPreviewPosition();
            double prog = total.TotalSeconds > 0.01 ? Math.Clamp(pos.TotalSeconds / total.TotalSeconds, 0.0, 1.0) : 0.0;
            PreviewPlaybackUpdated?.Invoke(false, prog, pos, total);
            return;
        }

        if (string.IsNullOrEmpty(_previewWavPath) || !File.Exists(_previewWavPath))
        {
            await WritePreviewWavAsync();
        }
        if (string.IsNullOrEmpty(_previewWavPath) || !File.Exists(_previewWavPath))
        {
            return;
        }

        if (_previewPlayer is null)
        {
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(_previewWavPath);
                _previewStream = await file.OpenAsync(FileAccessMode.Read);
                _previewSource = MediaSource.CreateFromStream(_previewStream, "audio/wav");
                _previewPlayer = new MediaPlayer
                {
                    Source = _previewSource,
                    AutoPlay = false
                };
                _previewPlayer.MediaEnded += OnPreviewMediaEnded;
            }
            catch
            {
                DisposePreviewPlayer();
                return;
            }
        }
        else
        {
            try
            {
                var session = _previewPlayer.PlaybackSession;
                if (session.NaturalDuration > TimeSpan.Zero && session.Position >= session.NaturalDuration - TimeSpan.FromMilliseconds(120))
                {
                    session.Position = TimeSpan.Zero;
                }
            }
            catch
            {
            }
        }

        try
        {
            _previewPlayer.Play();
            _isPlayingPreview = true;
            _uiTimer?.Start();
            var total = RecordedDuration;
            var pos = SafeGetPreviewPosition();
            double prog = total.TotalSeconds > 0.01 ? Math.Clamp(pos.TotalSeconds / total.TotalSeconds, 0.0, 1.0) : 0.0;
            PreviewPlaybackUpdated?.Invoke(true, prog, pos, total);
        }
        catch
        {
            _isPlayingPreview = false;
        }
    }

    public void SeekPreview(double normalizedProgress)
    {
        if (State is not (VoiceRecorderState.Paused or VoiceRecorderState.Stopped)) return;

        double clamped = Math.Clamp(normalizedProgress, 0.0, 1.0);
        var total = RecordedDuration;
        var target = TimeSpan.FromSeconds(total.TotalSeconds * clamped);

        if (_previewPlayer is not null)
        {
            try
            {
                var dur = _previewPlayer.PlaybackSession.NaturalDuration;
                if (dur > TimeSpan.Zero)
                {
                    total = dur;
                    target = TimeSpan.FromSeconds(dur.TotalSeconds * clamped);
                }
                _previewPlayer.PlaybackSession.Position = target;
            }
            catch
            {
            }
        }

        PreviewPlaybackUpdated?.Invoke(_isPlayingPreview, clamped, target, total);
    }

    private void OnPreviewMediaEnded(MediaPlayer sender, object args)
    {
        _dispatcher?.TryEnqueue(() =>
        {
            _isPlayingPreview = false;
            _uiTimer?.Stop();
            try { sender.PlaybackSession.Position = TimeSpan.Zero; } catch { }
            PreviewPlaybackUpdated?.Invoke(false, 0.0, TimeSpan.Zero, RecordedDuration);
        });
    }

    private TimeSpan SafeGetPreviewPosition()
    {
        try
        {
            return _previewPlayer?.PlaybackSession.Position ?? TimeSpan.Zero;
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    private void StopPreviewPlayback()
    {
        if (!_isPlayingPreview) return;
        _isPlayingPreview = false;
        try { _previewPlayer?.Pause(); } catch { }
    }

    public async Task<(string? FilePath, uint DurationSeconds)> StopAndSaveAsync()
    {
        if (State == VoiceRecorderState.Idle)
        {
            return (null, 0);
        }

        StopPreviewPlayback();
        DisposePreviewPlayer();
        _uiTimer?.Stop();

        if (State == VoiceRecorderState.Recording)
        {
            await Task.Run(StopWaveCapture);
        }

        byte[] pcmBytes;
        lock (_sync)
        {
            pcmBytes = _pcmStream.ToArray();
            _pcmStream.SetLength(0);
            _peaks.Clear();
        }

        DeleteTempFile(ref _previewWavPath);
        State = VoiceRecorderState.Idle;
        StateChanged?.Invoke(State);

        if (pcmBytes.Length < BytesPerSec / 5) // < 0.2s
        {
            return (null, 0);
        }

        uint durationSecs = Math.Max(1u, (uint)Math.Round(pcmBytes.Length / (double)BytesPerSec));
        var dir = Path.Combine(Path.GetTempPath(), "ZapWinRecordings");
        Directory.CreateDirectory(dir);
        var stamp = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..24];
        var wavPath = Path.Combine(dir, $"voice_{stamp}.wav");

        await Task.Run(() => WriteWavFile(wavPath, pcmBytes));

        // Prefer native WhatsApp OGG/Opus via bundled FFmpeg, fallback to Windows MediaTranscoder M4A
        var oggPath = Path.Combine(dir, $"voice_{stamp}.ogg");
        if (await TryEncodeOpusWithFfmpegAsync(wavPath, oggPath))
        {
            try { File.Delete(wavPath); } catch { }
            return (oggPath, durationSecs);
        }

        var m4aPath = Path.Combine(dir, $"voice_{stamp}.m4a");
        if (await TryTranscodeToM4aAsync(wavPath, m4aPath))
        {
            try { File.Delete(wavPath); } catch { }
            return (m4aPath, durationSecs);
        }

        return (wavPath, durationSecs);
    }

    public async Task CancelAsync()
    {
        StopPreviewPlayback();
        DisposePreviewPlayer();
        _uiTimer?.Stop();

        if (State == VoiceRecorderState.Recording)
        {
            await Task.Run(StopWaveCapture);
        }

        lock (_sync)
        {
            _pcmStream.SetLength(0);
            _peaks.Clear();
            _rollingPeak = 0.04;
        }

        DeleteTempFile(ref _previewWavPath);
        State = VoiceRecorderState.Idle;
        StateChanged?.Invoke(State);
    }

    private (bool Ok, string? Error) BeginWaveCapture()
    {
        try
        {
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = BitsPerSample,
                nBlockAlign = (ushort)(Channels * (BitsPerSample / 8)),
                nAvgBytesPerSec = BytesPerSec,
                cbSize = 0
            };

            _waveEvent = new AutoResetEvent(false);
            uint res = waveInOpen(
                out _hWaveIn,
                WaveMapper,
                ref fmt,
                _waveEvent.SafeWaitHandle.DangerousGetHandle(),
                IntPtr.Zero,
                CallbackEvent);

            if (res != 0 || _hWaveIn == IntPtr.Zero)
            {
                CleanupWaveHandles();
                return (false, "No se detectó ningún micrófono disponible o Windows bloqueó el acceso al micrófono.");
            }

            _buffers = new byte[BufferCount][];
            _bufferHandles = new GCHandle[BufferCount];
            _headerHandles = new GCHandle[BufferCount];
            _headerPtrs = new IntPtr[BufferCount];
            int hdrSize = Marshal.SizeOf<WAVEHDR>();

            for (int i = 0; i < BufferCount; i++)
            {
                _buffers[i] = new byte[BufferBytes];
                _bufferHandles[i] = GCHandle.Alloc(_buffers[i], GCHandleType.Pinned);

                var hdr = new WAVEHDR
                {
                    lpData = _bufferHandles[i].AddrOfPinnedObject(),
                    dwBufferLength = BufferBytes,
                    dwBytesRecorded = 0,
                    dwUser = new IntPtr(i),
                    dwFlags = 0,
                    dwLoops = 0
                };
                _headerHandles[i] = GCHandle.Alloc(hdr, GCHandleType.Pinned);
                _headerPtrs[i] = _headerHandles[i].AddrOfPinnedObject();

                waveInPrepareHeader(_hWaveIn, _headerPtrs[i], (uint)hdrSize);
                waveInAddBuffer(_hWaveIn, _headerPtrs[i], (uint)hdrSize);
            }

            _captureRunning = true;
            _captureThread = new Thread(CaptureLoop)
            {
                IsBackground = true,
                Name = "ZapWinVoiceCapture"
            };
            _captureThread.Start();

            uint startRes = waveInStart(_hWaveIn);
            if (startRes != 0)
            {
                StopWaveCapture();
                return (false, "No se pudo iniciar la grabación desde el micrófono.");
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            StopWaveCapture();
            return (false, $"No se pudo iniciar la grabación de voz: {ex.Message}");
        }
    }

    private void CaptureLoop()
    {
        int hdrSize = Marshal.SizeOf<WAVEHDR>();
        var evt = _waveEvent;
        if (evt is null) return;

        while (_captureRunning)
        {
            evt.WaitOne(80);
            if (_hWaveIn == IntPtr.Zero || _headerPtrs is null || _buffers is null) break;

            for (int i = 0; i < BufferCount; i++)
            {
                var ptr = _headerPtrs[i];
                if (ptr == IntPtr.Zero) continue;

                var hdr = Marshal.PtrToStructure<WAVEHDR>(ptr);
                if ((hdr.dwFlags & WhdrDone) == 0) continue;

                int recorded = (int)Math.Min(hdr.dwBytesRecorded, (uint)_buffers[i].Length);
                if (recorded >= 2)
                {
                    float peak = ComputeNormalizedLevel(_buffers[i], recorded);
                    lock (_sync)
                    {
                        _pcmStream.Write(_buffers[i], 0, recorded);
                        _peaks.Add(peak);
                    }
                }

                if (_captureRunning && _hWaveIn != IntPtr.Zero)
                {
                    hdr.dwBytesRecorded = 0;
                    hdr.dwFlags &= ~WhdrDone;
                    Marshal.StructureToPtr(hdr, ptr, false);
                    waveInAddBuffer(_hWaveIn, ptr, (uint)hdrSize);
                }
            }
        }
    }

    private void StopWaveCapture()
    {
        _captureRunning = false;
        try { _waveEvent?.Set(); } catch { }

        if (_hWaveIn != IntPtr.Zero)
        {
            try { waveInStop(_hWaveIn); } catch { }
            try { waveInReset(_hWaveIn); } catch { }
        }

        if (_captureThread is not null)
        {
            try { _captureThread.Join(600); } catch { }
            _captureThread = null;
        }

        // Drain any remaining completed buffer bytes after waveInReset
        if (_headerPtrs is not null && _buffers is not null)
        {
            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            for (int i = 0; i < _headerPtrs.Length; i++)
            {
                var ptr = _headerPtrs[i];
                if (ptr == IntPtr.Zero) continue;
                try
                {
                    var hdr = Marshal.PtrToStructure<WAVEHDR>(ptr);
                    int recorded = (int)Math.Min(hdr.dwBytesRecorded, (uint)_buffers[i].Length);
                    if (recorded >= 2)
                    {
                        float peak = ComputeNormalizedLevel(_buffers[i], recorded);
                        lock (_sync)
                        {
                            _pcmStream.Write(_buffers[i], 0, recorded);
                            _peaks.Add(peak);
                        }
                    }
                    if (_hWaveIn != IntPtr.Zero)
                    {
                        waveInUnprepareHeader(_hWaveIn, ptr, (uint)hdrSize);
                    }
                }
                catch
                {
                }
            }
        }

        CleanupWaveHandles();
    }

    private void CleanupWaveHandles()
    {
        if (_hWaveIn != IntPtr.Zero)
        {
            try { waveInClose(_hWaveIn); } catch { }
            _hWaveIn = IntPtr.Zero;
        }

        if (_headerHandles is not null)
        {
            for (int i = 0; i < _headerHandles.Length; i++)
            {
                if (_headerHandles[i].IsAllocated) _headerHandles[i].Free();
            }
            _headerHandles = null;
        }
        _headerPtrs = null;

        if (_bufferHandles is not null)
        {
            for (int i = 0; i < _bufferHandles.Length; i++)
            {
                if (_bufferHandles[i].IsAllocated) _bufferHandles[i].Free();
            }
            _bufferHandles = null;
        }
        _buffers = null;

        try { _waveEvent?.Dispose(); } catch { }
        _waveEvent = null;
    }

    private float ComputeNormalizedLevel(byte[] pcm, int length)
    {
        int sampleCount = length / 2;
        if (sampleCount <= 0) return 0.08f;

        double sumSq = 0;
        double maxAbs = 0;
        for (int i = 0; i + 1 < length; i += 2)
        {
            short sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            double norm = sample / 32768.0;
            sumSq += norm * norm;
            double abs = Math.Abs(norm);
            if (abs > maxAbs) maxAbs = abs;
        }

        double rms = Math.Sqrt(sumSq / sampleCount);
        double energy = rms * 0.62 + maxAbs * 0.38;

        // Clean room-noise floor gate so silence stays crisp while quiet speech pops immediately
        if (energy < 0.0022)
        {
            _rollingPeak = Math.Max(0.035, _rollingPeak * 0.992);
            return 0.08f;
        }

        if (energy > _rollingPeak)
        {
            _rollingPeak = _rollingPeak * 0.45 + energy * 0.55;
        }
        else
        {
            _rollingPeak = Math.Max(0.035, _rollingPeak * 0.992);
        }

        // Perceptual dB scale (-46 dB .. -8 dB) blended with adaptive soft auto-gain
        double db = 20.0 * Math.Log10(Math.Max(energy, 1e-5));
        double dbNorm = Math.Clamp((db + 46.0) / 38.0, 0.0, 1.0);
        double agcNorm = Math.Clamp(energy / Math.Max(0.045, _rollingPeak * 1.12), 0.0, 1.0);
        double visual = 0.08 + 0.92 * Math.Pow(Math.Clamp(dbNorm * 0.62 + agcNorm * 0.52, 0.0, 1.0), 0.78);
        return (float)Math.Clamp(visual, 0.08, 1.0);
    }

    private async Task WritePreviewWavAsync()
    {
        DisposePreviewPlayer();
        DeleteTempFile(ref _previewWavPath);

        byte[] pcmBytes;
        lock (_sync)
        {
            if (_pcmStream.Length == 0) return;
            pcmBytes = _pcmStream.ToArray();
        }

        var dir = Path.Combine(Path.GetTempPath(), "ZapWinRecordings");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"preview_{Guid.NewGuid():N}.wav");
        await Task.Run(() => WriteWavFile(path, pcmBytes));
        _previewWavPath = path;
    }

    private static void WriteWavFile(string path, byte[] pcmBytes)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + pcmBytes.Length);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)Channels);
        bw.Write(SampleRate);
        bw.Write(BytesPerSec);
        bw.Write((short)(Channels * (BitsPerSample / 8)));
        bw.Write((short)BitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(pcmBytes.Length);
        bw.Write(pcmBytes);
    }

    private static async Task<bool> TryEncodeOpusWithFfmpegAsync(string wavPath, string oggPath)
    {
        var ffmpeg = VideoTrimService.FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg)) return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-y -i \"{wavPath}\" -c:a libopus -b:a 32k -vbr on -application voip \"{oggPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            var waitTask = proc.WaitForExitAsync();
            var done = await Task.WhenAny(waitTask, Task.Delay(12_000));
            if (done != waitTask)
            {
                try { proc.Kill(true); } catch { }
                return false;
            }
            return proc.ExitCode == 0 && File.Exists(oggPath) && new FileInfo(oggPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TryTranscodeToM4aAsync(string wavPath, string m4aPath)
    {
        try
        {
            var src = await StorageFile.GetFileFromPathAsync(wavPath);
            var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(m4aPath)!);
            var dst = await folder.CreateFileAsync(Path.GetFileName(m4aPath), CreationCollisionOption.ReplaceExisting);
            var profile = MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Low);
            var transcoder = new MediaTranscoder();
            var prep = await transcoder.PrepareFileTranscodeAsync(src, dst, profile);
            if (!prep.CanTranscode) return false;
            await prep.TranscodeAsync();
            return File.Exists(m4aPath) && new FileInfo(m4aPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private void DisposePreviewPlayer()
    {
        _isPlayingPreview = false;
        if (_previewPlayer is not null)
        {
            try { _previewPlayer.MediaEnded -= OnPreviewMediaEnded; } catch { }
            try { _previewPlayer.Pause(); } catch { }
            try { _previewPlayer.Source = null; } catch { }
            try { _previewPlayer.Dispose(); } catch { }
            _previewPlayer = null;
        }
        try { _previewSource?.Dispose(); } catch { }
        _previewSource = null;
        try { _previewStream?.Dispose(); } catch { }
        _previewStream = null;
    }

    private static void DeleteTempFile(ref string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
        path = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _uiTimer?.Stop();
        DisposePreviewPlayer();
        StopWaveCapture();
        DeleteTempFile(ref _previewWavPath);
        _pcmStream.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInOpen(out IntPtr phwi, uint uDeviceID, ref WAVEFORMATEX pwfx,
        IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInStop(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInClose(IntPtr hwi);
}
