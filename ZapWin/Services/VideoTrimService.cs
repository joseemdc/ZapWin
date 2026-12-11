using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace ZapWin.Services;

public sealed record VideoProbeResult(
    double DurationSeconds,
    int Width,
    int Height,
    List<byte[]> FilmstripFrames);

public static class VideoTrimService
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".webm", ".mkv", ".avi"
    };

    private static readonly HashSet<string> ImageStickerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp"
    };

    public static bool IsVideoFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return VideoExtensions.Contains(Path.GetExtension(path));
    }

    public static bool IsAnimatedStickerSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return VideoExtensions.Contains(ext) || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsStaticImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return ImageStickerExtensions.Contains(Path.GetExtension(path));
    }

    public static string GetTempWorkDirectory()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dir = !string.IsNullOrWhiteSpace(profile)
            ? Path.Combine(profile, ".zapwin_tmp")
            : Path.Combine(Path.GetTempPath(), "ZapWinTmp");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string? FindFfmpegPath()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "where.exe",
                Arguments = "ffmpeg.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var p = Process.Start(psi);
            if (p is not null)
            {
                var line = p.StandardOutput.ReadLine()?.Trim();
                p.WaitForExit(1500);
                if (!string.IsNullOrWhiteSpace(line) && File.Exists(line))
                {
                    return line;
                }
            }
        }
        catch
        {
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var wingetBase = Path.Combine(profile, "AppData", "Local", "Microsoft", "WinGet");
            var link = Path.Combine(wingetBase, "Links", "ffmpeg.exe");
            if (File.Exists(link)) return link;

            var pkgs = Path.Combine(wingetBase, "Packages");
            if (Directory.Exists(pkgs))
            {
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(pkgs))
                    {
                        if (!Path.GetFileName(dir).Contains("ffmpeg", StringComparison.OrdinalIgnoreCase)) continue;
                        var found = Directory.EnumerateFiles(dir, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                        if (!string.IsNullOrEmpty(found)) return found;
                    }
                }
                catch
                {
                }
            }
        }
        return null;
    }

    public static async Task<VideoProbeResult> ProbeVideoAsync(
        string filePath,
        int thumbnailCount = 10,
        CancellationToken ct = default)
    {
        // Primary path: native hardware-accelerated WinRT MediaComposition (works on x64 & ARM64 without FFmpeg)
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct);
            var clip = await MediaClip.CreateFromFileAsync(file).AsTask(ct);
            var duration = Math.Max(0.5, clip.OriginalDuration.TotalSeconds);
            var vProps = clip.GetVideoEncodingProperties();
            int width = (int)vProps.Width;
            int height = (int)vProps.Height;

            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            var count = Math.Clamp(thumbnailCount, 4, 14);
            var times = new List<TimeSpan>(count);
            for (int i = 0; i < count; i++)
            {
                double frac = count <= 1 ? 0.0 : (i + 0.5) / count;
                var sec = Math.Clamp(frac * duration, 0.0, Math.Max(0.0, duration - 0.05));
                times.Add(TimeSpan.FromSeconds(sec));
            }

            var frames = new List<byte[]>(count);
            try
            {
                var streams = await composition
                    .GetThumbnailsAsync(times, 120, 0, VideoFramePrecision.NearestKeyFrame)
                    .AsTask(ct);

                foreach (var stream in streams)
                {
                    ct.ThrowIfCancellationRequested();
                    using (stream)
                    {
                        var size = (uint)Math.Min(stream.Size, 512 * 1024);
                        if (size == 0) continue;
                        stream.Seek(0);
                        var buf = new byte[size];
                        await stream.ReadAsync(buf.AsBuffer(), size, Windows.Storage.Streams.InputStreamOptions.None).AsTask(ct);
                        frames.Add(buf);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Filmstrip is optional; keep valid duration
            }

            return new VideoProbeResult(duration, width, height, frames);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fallback for MKV / WebM / GIF / codecs not supported by WinRT MediaClip
            return await ProbeWithFfmpegAsync(filePath, thumbnailCount, ct);
        }
    }

    private static async Task<VideoProbeResult> ProbeWithFfmpegAsync(
        string filePath,
        int thumbnailCount,
        CancellationToken ct)
    {
        double duration = 5.0;
        var frames = new List<byte[]>();

        var ffmpeg = FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
        {
            return new VideoProbeResult(duration, 0, 0, frames);
        }

        try
        {
            var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? string.Empty, "ffprobe.exe");
            if (File.Exists(ffprobe))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ffprobe,
                    Arguments = $"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{filePath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using var p = Process.Start(psi);
                if (p is not null)
                {
                    var text = (await p.StandardOutput.ReadToEndAsync(ct)).Trim();
                    await p.WaitForExitAsync(ct);
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                        double.IsFinite(parsed) && parsed > 0.1)
                    {
                        duration = parsed;
                    }
                }
            }

            // Extract lightweight filmstrip JPEGs into temp folder
            var workDir = GetTempWorkDirectory();
            var prefix = $"fs_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            var pattern = Path.Combine(workDir, $"{prefix}_%02d.jpg");
            double fps = Math.Clamp(thumbnailCount / Math.Max(1.0, duration), 0.1, 10.0);
            var fpsStr = fps.ToString("0.###", CultureInfo.InvariantCulture);

            var fpsi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-y -i \"{filePath}\" -vf \"fps={fpsStr},scale=120:-1\" -frames:v {thumbnailCount} -q:v 8 \"{pattern}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            using var fp = Process.Start(fpsi);
            if (fp is not null)
            {
                _ = fp.StandardError.ReadToEndAsync(ct);
                await fp.WaitForExitAsync(ct);
            }

            foreach (var imgFile in Directory.EnumerateFiles(workDir, $"{prefix}_*.jpg").OrderBy(x => x, StringComparer.Ordinal))
            {
                try
                {
                    frames.Add(await File.ReadAllBytesAsync(imgFile, ct));
                }
                finally
                {
                    try { File.Delete(imgFile); } catch { }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        return new VideoProbeResult(duration, 0, 0, frames);
    }

    public static async Task<string> TrimVideoAsync(
        string sourcePath,
        double startSeconds,
        double endSeconds,
        double totalDurationSeconds,
        bool muteAudio,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var safeStart = Math.Max(0.0, startSeconds);
        var safeEnd = Math.Max(safeStart + 0.3, Math.Min(endSeconds, Math.Max(totalDurationSeconds, safeStart + 0.3)));
        var isUntrimmed = safeStart <= 0.10 && (totalDurationSeconds <= 0 || safeEnd >= totalDurationSeconds - 0.15);

        if (isUntrimmed && !muteAudio && Path.GetExtension(sourcePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report(100.0);
            return sourcePath;
        }

        var workDir = GetTempWorkDirectory();
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var outPath = Path.Combine(workDir, $"trim_{stamp}.mp4");

        // Primary path: native WinRT MediaComposition hardware transcoder
        try
        {
            var srcFile = await StorageFile.GetFileFromPathAsync(sourcePath).AsTask(ct);
            var clip = await MediaClip.CreateFromFileAsync(srcFile).AsTask(ct);
            var origDur = clip.OriginalDuration;

            var trimStart = TimeSpan.FromSeconds(Math.Clamp(safeStart, 0.0, Math.Max(0.0, origDur.TotalSeconds - 0.2)));
            var trimEndSec = Math.Max(0.0, origDur.TotalSeconds - Math.Min(safeEnd, origDur.TotalSeconds));
            clip.TrimTimeFromStart = trimStart;
            clip.TrimTimeFromEnd = TimeSpan.FromSeconds(trimEndSec);
            if (muteAudio)
            {
                clip.Volume = 0.0;
            }

            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            var folder = await StorageFolder.GetFolderFromPathAsync(workDir).AsTask(ct);
            var destFile = await folder.CreateFileAsync($"trim_{stamp}.mp4", CreationCollisionOption.ReplaceExisting).AsTask(ct);

            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p);
            var srcProps = clip.GetVideoEncodingProperties();
            if (srcProps.Width > 0 && srcProps.Height > 0 && srcProps.Width <= 1280 && srcProps.Height <= 1280)
            {
                profile.Video.Width = srcProps.Width;
                profile.Video.Height = srcProps.Height;
            }
            if (muteAudio)
            {
                profile.Audio = null;
            }

            var op = composition.RenderToFileAsync(destFile, MediaTrimmingPreference.Fast, profile);
            op.Progress = (_, pct) => progress?.Report(pct);
            var failure = await op.AsTask(ct);
            if (failure == TranscodeFailureReason.None && File.Exists(outPath) && new FileInfo(outPath).Length > 0)
            {
                progress?.Report(100.0);
                return outPath;
            }
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            throw;
        }
        catch
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
        }

        // Fallback path: FFmpeg (for MKV / WebM / AVI / unusual codecs)
        var ffmpeg = FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
        {
            if (isUntrimmed && !muteAudio) return sourcePath;
            throw new InvalidOperationException(
                "No se pudo recortar este formato de vídeo de forma nativa. Instala FFmpeg (winget install Gyan.FFmpeg) para recortar archivos MKV/WebM/AVI.");
        }

        var dur = Math.Max(0.3, safeEnd - safeStart);
        var startStr = safeStart.ToString("0.###", CultureInfo.InvariantCulture);
        var durStr = dur.ToString("0.###", CultureInfo.InvariantCulture);
        var audioArg = muteAudio ? "-an" : "-c:a aac -b:a 128k";
        var args = $"-y -ss {startStr} -t {durStr} -i \"{sourcePath}\" -c:v libx264 -preset veryfast -crf 24 -pix_fmt yuv420p -movflags +faststart {audioArg} \"{outPath}\"";

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar ffmpeg.exe.");
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0 || !File.Exists(outPath) || new FileInfo(outPath).Length == 0)
        {
            var err = await errTask;
            var tail = string.Join(" | ", err.Split('\n').TakeLast(3).Select(l => l.Trim()));
            throw new InvalidOperationException($"FFmpeg no pudo recortar el vídeo: {tail}");
        }

        progress?.Report(100.0);
        return outPath;
    }
}
