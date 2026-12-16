using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace ZapWin.Services;

public sealed record CameraDeviceInfo(string Id, string Name);
public sealed record ScreenTargetInfo(int Index, string Name, int Left, int Top, int Width, int Height, bool IsPrimary);

/// <summary>
/// Captures local webcam frames via Windows MediaCapture (MediaFrameReader) or
/// desktop monitors via Win32 GDI BitBlt for live screen sharing,
/// streams BGRA8 frames to zapwin-core over localhost TCP for H.264 encoding,
/// and receives decoded remote peer BGRA8 frames back for WinUI rendering.
/// </summary>
public sealed class VideoCallService : IDisposable
{
    private const int TargetWidth = 480;
    private const int TargetHeight = 360;
    private const int ScreenTargetWidth = 960;
    private const int ScreenTargetHeight = 540;
    private const int MinFrameIntervalMs = 66; // ~15 fps
    private const int ScreenFrameIntervalMs = 80; // ~12.5 fps
    private static readonly Guid MfMtVideoRotation = new("C380465D-2271-428C-9B83-ECEA3B4A85C1");

    private MediaCapture? _capture;
    private MediaFrameReader? _frameReader;
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _screenCts;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private long _lastFrameTicks;
    private volatile bool _cameraEnabled = true;
    private volatile bool _isScreenSharing;
    private string? _preferredCameraId;
    private string _activeCameraLabel = string.Empty;
    private int _sensorRotationDegrees;
    private bool _disposed;

    public event Action<int, int, byte[]>? LocalFrameReady;
    public event Action<int, int, byte[]>? RemoteFrameReady;
    public event Action<string>? CameraStatusChanged;
    public event Action<bool, string>? ScreenShareChanged;

    public bool CameraEnabled
    {
        get => _cameraEnabled;
        set => _cameraEnabled = value;
    }

    public bool IsScreenSharing => _isScreenSharing;
    public string? ActiveCameraId => _preferredCameraId;
    public string ActiveCameraLabel => _activeCameraLabel;

    public void SetPreferredCamera(string? deviceId)
    {
        _preferredCameraId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
    }

    public static async Task<List<CameraDeviceInfo>> ListCamerasAsync()
    {
        var list = new List<CameraDeviceInfo>();
        try
        {
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            foreach (var d in devices.Where(d => d.IsEnabled).OrderBy(d => IsInfraredOrDepthName(d.Name) ? 1 : 0))
            {
                list.Add(new CameraDeviceInfo(d.Id, string.IsNullOrWhiteSpace(d.Name) ? "Cámara" : d.Name));
            }
        }
        catch
        {
        }
        return list;
    }

    public static List<ScreenTargetInfo> ListMonitors()
    {
        var monitors = new List<ScreenTargetInfo>();
        try
        {
            int idx = 0;
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMon, ref info))
                {
                    idx++;
                    int w = info.rcMonitor.Right - info.rcMonitor.Left;
                    int h = info.rcMonitor.Bottom - info.rcMonitor.Top;
                    bool isPrimary = (info.dwFlags & 1) != 0;
                    if (w > 0 && h > 0)
                    {
                        var tag = isPrimary ? (Loc.IsEnglish ? "Primary" : "Principal") : string.Empty;
                        var baseName = Loc.IsEnglish ? $"Screen {idx}" : $"Pantalla {idx}";
                        var label = string.IsNullOrEmpty(tag)
                            ? $"{baseName} ({w}×{h})"
                            : $"{baseName} ({w}×{h} · {tag})";
                        monitors.Add(new ScreenTargetInfo(idx - 1, label, info.rcMonitor.Left, info.rcMonitor.Top, w, h, isPrimary));
                    }
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
        }
        if (monitors.Count == 0)
        {
            int w = GetSystemMetrics(0);
            int h = GetSystemMetrics(1);
            if (w <= 0) w = 1920;
            if (h <= 0) h = 1080;
            monitors.Add(new ScreenTargetInfo(0, $"{(Loc.IsEnglish ? "Primary screen" : "Pantalla principal")} ({w}×{h})", 0, 0, w, h, true));
        }
        return monitors.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Index).ToList();
    }

    public async Task SwitchCameraAsync(string deviceId)
    {
        _preferredCameraId = deviceId;
        await StopWebcamOnlyAsync();
        await TryStartWebcamAsync();
    }

    public Task StartScreenShareAsync(ScreenTargetInfo monitor)
    {
        StopScreenShareInternal(notify: false);
        var cts = new CancellationTokenSource();
        _screenCts = cts;
        _isScreenSharing = true;
        ScreenShareChanged?.Invoke(true, monitor.Name);
        CameraStatusChanged?.Invoke(Loc.IsEnglish ? $"Sharing {monitor.Name}" : $"Compartiendo {monitor.Name}");
        _ = Task.Run(() => ScreenCaptureLoopAsync(monitor, cts.Token), cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopScreenShareAsync()
    {
        StopScreenShareInternal(notify: true);
        if (_capture is null && _cameraEnabled && _cts is not null && !_cts.IsCancellationRequested)
        {
            await TryStartWebcamAsync();
        }
        else if (!string.IsNullOrEmpty(_activeCameraLabel))
        {
            CameraStatusChanged?.Invoke($"Cámara activa ({_activeCameraLabel})");
        }
    }

    private void StopScreenShareInternal(bool notify)
    {
        bool was = _isScreenSharing;
        _isScreenSharing = false;
        var sc = _screenCts;
        _screenCts = null;
        try { sc?.Cancel(); } catch { }
        try { sc?.Dispose(); } catch { }
        if (notify && was)
        {
            ScreenShareChanged?.Invoke(false, string.Empty);
        }
    }

    private async Task ScreenCaptureLoopAsync(ScreenTargetInfo monitor, CancellationToken ct)
    {
        IntPtr desktopDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;
        try
        {
            int srcW = Math.Max(16, monitor.Width);
            int srcH = Math.Max(16, monitor.Height);
            desktopDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(desktopDc);
            hBitmap = CreateCompatibleBitmap(desktopDc, srcW, srcH);
            oldObj = SelectObject(memDc, hBitmap);

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = srcW,
                    biHeight = -srcH, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };
            var rawBuf = new byte[srcW * srcH * 4];
            var handle = GCHandle.Alloc(rawBuf, GCHandleType.Pinned);
            try
            {
                IntPtr ptr = handle.AddrOfPinnedObject();
                while (!ct.IsCancellationRequested && _isScreenSharing)
                {
                    var sw = Environment.TickCount64;
                    if (BitBlt(memDc, 0, 0, srcW, srcH, desktopDc, monitor.Left, monitor.Top, 0x00CC0020u | 0x40000000u))
                    {
                        int lines = GetDIBits(memDc, hBitmap, 0, (uint)srcH, ptr, ref bmi, 0);
                        if (lines > 0)
                        {
                            var (outW, outH, outBytes) = DownscaleBgra(rawBuf, srcW, srcH, ScreenTargetWidth, ScreenTargetHeight);
                            LocalFrameReady?.Invoke(outW, outH, outBytes);
                            var stream = _stream;
                            if (stream is not null)
                            {
                                _ = SendFrameOverTcpAsync(stream, outW, outH, outBytes);
                            }
                        }
                    }
                    int elapsed = (int)(Environment.TickCount64 - sw);
                    int delay = Math.Max(15, ScreenFrameIntervalMs - elapsed);
                    try { await Task.Delay(delay, ct); } catch { break; }
                }
            }
            finally
            {
                handle.Free();
            }
        }
        catch
        {
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (desktopDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, desktopDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, uint dwRop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, IntPtr lpvBits, ref BITMAPINFO lpbi, uint uUsage);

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

            // 1. Enumerate standard VideoCapture devices, prioritizing user-selected camera and real RGB webcams over IR/Windows Hello cameras
            var videoDevices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            var orderedDevices = videoDevices
                .Where(d => d.IsEnabled)
                .OrderBy(d => !string.IsNullOrEmpty(_preferredCameraId) && string.Equals(d.Id, _preferredCameraId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(d => IsInfraredOrDepthName(d.Name) ? 1 : 0)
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
            _activeCameraLabel = activeLabel;
            if (!_isScreenSharing)
            {
                CameraStatusChanged?.Invoke($"Cámara activa ({activeLabel})");
            }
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
        if (!_cameraEnabled || _isScreenSharing) return;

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

    private async Task StopWebcamOnlyAsync()
    {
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
    }

    public async Task StopAsync()
    {
        StopScreenShareInternal(notify: true);
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;

        await StopWebcamOnlyAsync();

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
