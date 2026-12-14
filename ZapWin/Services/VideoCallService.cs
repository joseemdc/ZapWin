using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace ZapWin.Services;

/// <summary>
/// Captures local webcam frames via Windows MediaCapture (MediaFrameReader),
/// streams BGRA8 frames to zapwin-core over localhost TCP for H.264 encoding,
/// and receives decoded remote peer BGRA8 frames back for WinUI rendering.
/// </summary>
public sealed class VideoCallService : IDisposable
{
    private const int TargetWidth = 480;
    private const int TargetHeight = 360;
    private const int MinFrameIntervalMs = 66; // ~15 fps
    private static readonly Guid MfMtVideoRotation = new("C380465D-2271-428C-9B83-ECEA3B4A85C1");

    private MediaCapture? _capture;
    private MediaFrameReader? _frameReader;
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private long _lastFrameTicks;
    private volatile bool _cameraEnabled = true;
    private int _sensorRotationDegrees;
    private bool _disposed;

    public event Action<int, int, byte[]>? LocalFrameReady;
    public event Action<int, int, byte[]>? RemoteFrameReady;
    public event Action<string>? CameraStatusChanged;

    public bool CameraEnabled
    {
        get => _cameraEnabled;
        set => _cameraEnabled = value;
    }

    public async Task StartAsync(int? videoPort, bool isDemo)
    {
        await StopAsync();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        if (videoPort is > 0)
        {
            _ = Task.Run(() => ConnectAndReceiveLoopAsync(videoPort.Value, ct), ct);
        }
        else if (isDemo)
        {
            _ = Task.Run(() => DemoRemoteVideoLoopAsync(ct), ct);
        }

        await TryStartWebcamAsync();
    }

    private static bool IsInfraredOrDepthName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.ToUpperInvariant();
        return n.Contains(" IR ") || n.EndsWith(" IR") || n.StartsWith("IR ")
            || n.Contains("INFRARED") || n.Contains("DEPTH") || n.Contains("WINDOWS HELLO");
    }

    private async Task TryStartWebcamAsync()
    {
        CameraStatusChanged?.Invoke("Iniciando cámara…");
        try
        {
            var attempts = new List<(string Label, MediaCaptureInitializationSettings Settings, string? PreferredSourceId, int SensorRotation)>();

            // 1. Enumerate standard VideoCapture devices, prioritizing real RGB webcams over IR/Windows Hello cameras
            var videoDevices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            var orderedDevices = videoDevices
                .Where(d => d.IsEnabled)
                .OrderBy(d => IsInfraredOrDepthName(d.Name) ? 1 : 0)
                .ToList();

            foreach (var dev in orderedDevices)
            {
                int rot = NormalizeRotationDegrees((int)(dev.EnclosureLocation?.RotationAngleInDegreesClockwise ?? 0));
                attempts.Add((dev.Name, new MediaCaptureInitializationSettings
                {
                    VideoDeviceId = dev.Id,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                    SharingMode = MediaCaptureSharingMode.ExclusiveControl
                }, null, rot));
                attempts.Add((dev.Name, new MediaCaptureInitializationSettings
                {
                    VideoDeviceId = dev.Id,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                    SharingMode = MediaCaptureSharingMode.SharedReadOnly
                }, null, rot));
            }

            // 2. Fallback: MediaFrameSourceGroup (again preferring non-IR Color streams)
            var groups = await MediaFrameSourceGroup.FindAllAsync();
            foreach (var group in groups.OrderBy(g => IsInfraredOrDepthName(g.DisplayName) ? 1 : 0))
            {
                var info = group.SourceInfos.FirstOrDefault(s =>
                    s.SourceKind == MediaFrameSourceKind.Color &&
                    s.MediaStreamType == MediaStreamType.VideoPreview);
                info ??= group.SourceInfos.FirstOrDefault(s =>
                    s.SourceKind == MediaFrameSourceKind.Color &&
                    s.MediaStreamType == MediaStreamType.VideoRecord);
                info ??= group.SourceInfos.FirstOrDefault(s =>
                    s.SourceKind == MediaFrameSourceKind.Color);
                if (info is not null)
                {
                    int rot = NormalizeRotationDegrees((int)(info.DeviceInformation?.EnclosureLocation?.RotationAngleInDegreesClockwise ?? 0));
                    attempts.Add((group.DisplayName, new MediaCaptureInitializationSettings
                    {
                        SourceGroup = group,
                        StreamingCaptureMode = StreamingCaptureMode.Video,
                        MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                        SharingMode = MediaCaptureSharingMode.ExclusiveControl
                    }, info.Id, rot));
                }
            }

            MediaCapture? capture = null;
            string? chosenSourceId = null;
            string activeLabel = "Cámara";
            int activeRotation = 0;
            Exception? lastError = null;

            foreach (var (label, settings, sourceId, rot) in attempts)
            {
                var candidate = new MediaCapture();
                try
                {
                    await candidate.InitializeAsync(settings).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    capture = candidate;
                    chosenSourceId = sourceId;
                    activeLabel = string.IsNullOrWhiteSpace(label) ? "Cámara" : label;
                    activeRotation = rot;
                    break;
                }
                catch (UnauthorizedAccessException ua)
                {
                    candidate.Dispose();
                    CameraStatusChanged?.Invoke("Permiso de cámara denegado en Windows");
                    lastError = ua;
                    return;
                }
                catch (Exception ex)
                {
                    candidate.Dispose();
                    lastError = ex;
                }
            }

            if (capture is null)
            {
                CameraStatusChanged?.Invoke(lastError is not null
                    ? "No se pudo abrir la cámara"
                    : "No se detectó cámara web");
                return;
            }

            MediaFrameSource? frameSource = null;
            if (chosenSourceId is not null && capture.FrameSources.TryGetValue(chosenSourceId, out var matched))
            {
                frameSource = matched;
            }
            frameSource ??= capture.FrameSources.Values.FirstOrDefault(s =>
                s.Info.SourceKind == MediaFrameSourceKind.Color &&
                s.Info.MediaStreamType == MediaStreamType.VideoPreview);
            frameSource ??= capture.FrameSources.Values.FirstOrDefault(s =>
                s.Info.SourceKind == MediaFrameSourceKind.Color);
            frameSource ??= capture.FrameSources.Values.FirstOrDefault();

            if (frameSource is null)
            {
                capture.Dispose();
                CameraStatusChanged?.Invoke("Sin flujo de vídeo en la cámara");
                return;
            }

            // Pick a modest resolution format if available (avoids 4K overhead)
            try
            {
                var preferred = frameSource.SupportedFormats
                    .Where(f => f.VideoFormat.Width is >= 320 and <= 1280 && f.VideoFormat.Height is >= 240 and <= 720)
                    .OrderBy(f => Math.Abs((int)f.VideoFormat.Width - 640))
                    .FirstOrDefault();
                if (preferred is not null)
                {
                    await frameSource.SetFormatAsync(preferred);
                }
            }
            catch
            {
            }

            // Prefer native camera subtype first (NV12/YUY2/MJPG) so Windows FrameServer never rejects BGRA8-only requests
            MediaFrameReader? reader = null;
            string?[] subtypes = [null, MediaEncodingSubtypes.Nv12, MediaEncodingSubtypes.Bgra8];
            foreach (var sub in subtypes)
            {
                MediaFrameReader? candidateReader = null;
                try
                {
                    candidateReader = sub is null
                        ? await capture.CreateFrameReaderAsync(frameSource)
                        : await capture.CreateFrameReaderAsync(frameSource, sub);
                    candidateReader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
                    candidateReader.FrameArrived += OnWebcamFrameArrived;
                    var status = await candidateReader.StartAsync();
                    if (status == MediaFrameReaderStartStatus.Success)
                    {
                        reader = candidateReader;
                        break;
                    }
                    candidateReader.FrameArrived -= OnWebcamFrameArrived;
                    candidateReader.Dispose();
                }
                catch
                {
                    if (candidateReader is not null)
                    {
                        candidateReader.FrameArrived -= OnWebcamFrameArrived;
                        candidateReader.Dispose();
                    }
                }
            }

            if (reader is null)
            {
                capture.Dispose();
                CameraStatusChanged?.Invoke("La cámara no devolvió fotogramas");
                return;
            }

            _capture = capture;
            _frameReader = reader;
            _sensorRotationDegrees = activeRotation;
            CameraStatusChanged?.Invoke($"Cámara activa ({activeLabel})");
        }
        catch (UnauthorizedAccessException)
        {
            CameraStatusChanged?.Invoke("Permiso de cámara denegado en Windows");
        }
        catch
        {
            CameraStatusChanged?.Invoke("Cámara no disponible");
        }
    }

    private void OnWebcamFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (!_cameraEnabled) return;

        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastFrameTicks) < MinFrameIntervalMs) return;
        Interlocked.Exchange(ref _lastFrameTicks, now);

        using var frameRef = sender.TryAcquireLatestFrame();
        var vmf = frameRef?.VideoMediaFrame;
        using var srcBmp = vmf?.SoftwareBitmap;
        if (srcBmp is null) return;

        try
        {
            SoftwareBitmap? converted = null;
            var bmp = srcBmp;
            if (bmp.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || bmp.BitmapAlphaMode != BitmapAlphaMode.Premultiplied)
            {
                converted = SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                bmp = converted;
            }

            try
            {
                int srcW = bmp.PixelWidth;
                int srcH = bmp.PixelHeight;
                if (srcW <= 0 || srcH <= 0) return;

                var srcBytes = new byte[srcW * srcH * 4];
                bmp.CopyToBuffer(srcBytes.AsBuffer());

                int frameRotation = _sensorRotationDegrees;
                try
                {
                    if (frameRef?.Properties is not null && frameRef.Properties.TryGetValue(MfMtVideoRotation, out var rotObj))
                    {
                        frameRotation = NormalizeRotationDegrees(Convert.ToInt32(rotObj));
                    }
                }
                catch
                {
                }

                if (frameRotation != 0)
                {
                    (srcW, srcH, srcBytes) = RotateBgra(srcBytes, srcW, srcH, frameRotation);
                }

                var (outW, outH, outBytes) = DownscaleBgra(srcBytes, srcW, srcH, TargetWidth, TargetHeight);
                LocalFrameReady?.Invoke(outW, outH, outBytes);

                var stream = _stream;
                if (stream is not null)
                {
                    _ = SendFrameOverTcpAsync(stream, outW, outH, outBytes);
                }
            }
            finally
            {
                converted?.Dispose();
            }
        }
        catch
        {
        }
    }

    private async Task SendFrameOverTcpAsync(NetworkStream stream, int width, int height, byte[] bgra)
    {
        if (!_writeLock.Wait(0)) return; // Drop frame if previous write still in flight
        try
        {
            var hdr = new byte[8];
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0, 2), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(2, 2), (ushort)height);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), (uint)bgra.Length);
            await stream.WriteAsync(hdr);
            await stream.WriteAsync(bgra);
        }
        catch
        {
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ConnectAndReceiveLoopAsync(int port, CancellationToken ct)
    {
        TcpClient? tcp = null;
        for (int attempt = 0; attempt < 20 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync("127.0.0.1", port, ct);
                break;
            }
            catch
            {
                tcp?.Dispose();
                tcp = null;
                try { await Task.Delay(120, ct); } catch { return; }
            }
        }

        if (tcp is null) return;
        _tcp = tcp;
        var stream = tcp.GetStream();
        _stream = stream;

        var hdr = new byte[8];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, hdr, ct)) break;
                int w = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(0, 2));
                int h = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(2, 2));
                int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
                if (w <= 0 || h <= 0 || w > 1280 || h > 1280 || len != w * h * 4) break;

                var buf = new byte[len];
                if (!await ReadExactAsync(stream, buf, ct)) break;
                RemoteFrameReady?.Invoke(w, h, buf);
            }
        }
        catch
        {
        }
    }

    private async Task DemoRemoteVideoLoopAsync(CancellationToken ct)
    {
        const int w = 320;
        const int h = 180;
        var buf = new byte[w * h * 4];
        double phase = 0;

        while (!ct.IsCancellationRequested)
        {
            for (int y = 0; y < h; y++)
            {
                double ny = (double)y / h;
                int row = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    double nx = (double)x / w;
                    double wave = Math.Sin(nx * 5.0 + phase) * Math.Cos(ny * 4.0 - phase * 0.7);
                    byte r = (byte)Math.Clamp(18 + (int)(26 * (nx + 0.3 * wave)), 0, 255);
                    byte g = (byte)Math.Clamp(78 + (int)(64 * (1.0 - ny) + 28 * wave), 0, 255);
                    byte b = (byte)Math.Clamp(70 + (int)(54 * nx + 24 * ny), 0, 255);
                    int i = row + x * 4;
                    buf[i] = b;
                    buf[i + 1] = g;
                    buf[i + 2] = r;
                    buf[i + 3] = 255;
                }
            }
            RemoteFrameReady?.Invoke(w, h, (byte[])buf.Clone());
            phase += 0.14;
            try { await Task.Delay(80, ct); } catch { break; }
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private static (int Width, int Height, byte[] Bytes) DownscaleBgra(byte[] src, int srcW, int srcH, int maxW, int maxH)
    {
        if (srcW <= maxW && srcH <= maxH && (srcW & 1) == 0 && (srcH & 1) == 0)
        {
            return (srcW, srcH, src);
        }

        double scale = Math.Min(1.0, Math.Min((double)maxW / srcW, (double)maxH / srcH));
        int dstW = Math.Max(16, ((int)(srcW * scale)) & ~1);
        int dstH = Math.Max(16, ((int)(srcH * scale)) & ~1);
        var dst = new byte[dstW * dstH * 4];

        for (int y = 0; y < dstH; y++)
        {
            int sy = (int)((long)y * srcH / dstH);
            int srcRow = sy * srcW * 4;
            int dstRow = y * dstW * 4;
            for (int x = 0; x < dstW; x++)
            {
                int sx = (int)((long)x * srcW / dstW);
                int sIdx = srcRow + sx * 4;
                int dIdx = dstRow + x * 4;
                dst[dIdx] = src[sIdx];
                dst[dIdx + 1] = src[sIdx + 1];
                dst[dIdx + 2] = src[sIdx + 2];
                dst[dIdx + 3] = 255;
            }
        }
        return (dstW, dstH, dst);
    }

    private static int NormalizeRotationDegrees(int degrees)
    {
        int norm = ((degrees % 360) + 360) % 360;
        return norm is 90 or 180 or 270 ? norm : 0;
    }

    private static (int Width, int Height, byte[] Bytes) RotateBgra(byte[] src, int w, int h, int degreesCw)
    {
        if (degreesCw == 180)
        {
            var dst = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                int srcRow = y * w * 4;
                int dstRow = (h - 1 - y) * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int s = srcRow + x * 4;
                    int d = dstRow + (w - 1 - x) * 4;
                    dst[d] = src[s];
                    dst[d + 1] = src[s + 1];
                    dst[d + 2] = src[s + 2];
                    dst[d + 3] = src[s + 3];
                }
            }
            return (w, h, dst);
        }

        if (degreesCw == 90)
        {
            int dstW = h;
            int dstH = w;
            var dst = new byte[dstW * dstH * 4];
            for (int y = 0; y < h; y++)
            {
                int srcRow = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int s = srcRow + x * 4;
                    int dx = h - 1 - y;
                    int dy = x;
                    int d = (dy * dstW + dx) * 4;
                    dst[d] = src[s];
                    dst[d + 1] = src[s + 1];
                    dst[d + 2] = src[s + 2];
                    dst[d + 3] = src[s + 3];
                }
            }
            return (dstW, dstH, dst);
        }

        if (degreesCw == 270)
        {
            int dstW = h;
            int dstH = w;
            var dst = new byte[dstW * dstH * 4];
            for (int y = 0; y < h; y++)
            {
                int srcRow = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int s = srcRow + x * 4;
                    int dx = y;
                    int dy = w - 1 - x;
                    int d = (dy * dstW + dx) * 4;
                    dst[d] = src[s];
                    dst[d + 1] = src[s + 1];
                    dst[d + 2] = src[s + 2];
                    dst[d + 3] = src[s + 3];
                }
            }
            return (dstW, dstH, dst);
        }

        return (w, h, src);
    }

    public async Task StopAsync()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;

        var reader = _frameReader;
        _frameReader = null;
        if (reader is not null)
        {
            reader.FrameArrived -= OnWebcamFrameArrived;
            try { await reader.StopAsync(); } catch { }
            try { reader.Dispose(); } catch { }
        }

        var cap = _capture;
        _capture = null;
        try { cap?.Dispose(); } catch { }

        _stream = null;
        try { _tcp?.Close(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _tcp = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = StopAsync();
        _writeLock.Dispose();
    }
}
