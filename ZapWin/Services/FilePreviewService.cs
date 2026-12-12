using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using Windows.UI;

namespace ZapWin.Services;

public sealed record FilePreviewResult(string? ImagePath, uint PageCount);

/// <summary>
/// Generates and disk-caches crisp previews for PDF documents (page 1 via Windows.Data.Pdf),
/// video files, and other shared files (via Windows Shell thumbnails).
/// </summary>
public static class FilePreviewService
{
    private static readonly SemaphoreSlim RenderGate = new(3, 3);
    private static readonly ConcurrentDictionary<string, FilePreviewResult> MemoryCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZapWin",
        "cache",
        "previews");

    public static bool IsPdfFile(string? path, string? filename, string? mime)
    {
        if (string.Equals(mime, "application/pdf", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(filename) && filename.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(path) && path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static async Task<FilePreviewResult?> GetOrCreatePreviewAsync(string? filePath, bool isPdf, bool isVideo)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        if (MemoryCache.TryGetValue(filePath, out var cached))
        {
            if (cached.ImagePath is null || File.Exists(cached.ImagePath))
            {
                return cached;
            }
            MemoryCache.TryRemove(filePath, out _);
        }

        Directory.CreateDirectory(CacheDir);
        var key = ComputeShortKey(filePath);
        var thumbPath = Path.Combine(CacheDir, $"{(isPdf ? "pdf" : (isVideo ? "vid" : "file"))}_{key}.png");
        var metaPath = Path.Combine(CacheDir, $"pdf_{key}.pages");

        if (File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 100)
        {
            uint pages = 0;
            if (isPdf && File.Exists(metaPath))
            {
                try
                {
                    uint.TryParse(File.ReadAllText(metaPath).Trim(), out pages);
                }
                catch
                {
                }
            }
            var result = new FilePreviewResult(thumbPath, pages);
            MemoryCache[filePath] = result;
            return result;
        }

        await RenderGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Re-check after acquiring semaphore
            if (MemoryCache.TryGetValue(filePath, out cached) && (cached.ImagePath is null || File.Exists(cached.ImagePath)))
            {
                return cached;
            }

            if (isPdf)
            {
                var pdfRes = await RenderPdfFirstPageAsync(filePath, thumbPath, metaPath).ConfigureAwait(false);
                if (pdfRes is not null)
                {
                    MemoryCache[filePath] = pdfRes;
                    return pdfRes;
                }
            }

            var shellPath = await RenderShellThumbnailAsync(filePath, thumbPath, isVideo).ConfigureAwait(false);
            var res = new FilePreviewResult(shellPath, 0);
            MemoryCache[filePath] = res;
            return res;
        }
        finally
        {
            RenderGate.Release();
        }
    }

    private static async Task<FilePreviewResult?> RenderPdfFirstPageAsync(string pdfPath, string destPngPath, string metaPath)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(pdfPath);
            var doc = await PdfDocument.LoadFromFileAsync(file);
            if (doc is null || doc.PageCount == 0) return null;

            uint pageCount = doc.PageCount;
            using var page = doc.GetPage(0);
            using var memStream = new InMemoryRandomAccessStream();
            var options = new PdfPageRenderOptions
            {
                DestinationWidth = 480,
                BackgroundColor = Color.FromArgb(255, 255, 255, 255)
            };
            await page.RenderToStreamAsync(memStream, options);
            await WriteStreamToFileAsync(memStream, destPngPath).ConfigureAwait(false);

            try { File.WriteAllText(metaPath, pageCount.ToString()); } catch { }

            if (File.Exists(destPngPath) && new FileInfo(destPngPath).Length > 100)
            {
                return new FilePreviewResult(destPngPath, pageCount);
            }
            return new FilePreviewResult(null, pageCount);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> RenderShellThumbnailAsync(string filePath, string destPngPath, bool isVideo)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(filePath);
            var mode = isVideo ? ThumbnailMode.VideosView : ThumbnailMode.SingleItem;
            using var thumb = await file.GetThumbnailAsync(mode, isVideo ? 320u : 200u, ThumbnailOptions.ResizeThumbnail);
            if (thumb is null || thumb.Size < 128) return null;

            // For non-video generic documents, skip low-value tiny generic icons unless Windows rendered a real document thumbnail
            if (!isVideo && thumb.Type == ThumbnailType.Icon)
            {
                return null;
            }

            await WriteStreamToFileAsync(thumb, destPngPath).ConfigureAwait(false);
            return File.Exists(destPngPath) && new FileInfo(destPngPath).Length > 100 ? destPngPath : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteStreamToFileAsync(IRandomAccessStream stream, string destPath)
    {
        stream.Seek(0);
        var tmp = destPath + ".tmp";
        using (var reader = stream.AsStreamForRead())
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await reader.CopyToAsync(fs).ConfigureAwait(false);
        }
        File.Move(tmp, destPath, overwrite: true);
    }

    private static string ComputeShortKey(string path)
    {
        var fi = new FileInfo(path);
        var sig = $"{path.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sig));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }
}
