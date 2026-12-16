using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ZapWin.Helpers;

/// <summary>
/// Weak-reference shared BitmapImage cache keyed by (filePath, decodePixelWidth)
/// so the same avatar or sticker file is decoded once and shared across chats,
/// group message bubbles, and the navigation rail while remaining GC-collectible.
/// Loads image bytes in-process so MSIX-virtualized AppData paths, '#'/'%' characters,
/// and concurrent file updates work reliably without locking files on disk.
/// </summary>
public static class ImageCache
{
    private const long MaxInMemoryBytes = 2 * 1024 * 1024;
    private static readonly Dictionary<(string Path, int DecodeWidth), WeakReference<BitmapImage>> Cache = [];

    public static BitmapImage? GetOrLoad(string? filePath, int decodePixelWidth, bool autoPlay = false)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        bool isGif = filePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
        bool keepStreamForAnimation = autoPlay || isGif || filePath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);
        int effectiveWidth = isGif ? 0 : decodePixelWidth;
        var key = (filePath.ToLowerInvariant(), effectiveWidth);

        if (Cache.TryGetValue(key, out var weak) && weak.TryGetTarget(out var existing))
        {
            return existing;
        }

        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            var bmp = new BitmapImage { AutoPlay = autoPlay || isGif };
            if (effectiveWidth > 0)
            {
                bmp.DecodePixelWidth = effectiveWidth;
            }

            Cache[key] = new WeakReference<BitmapImage>(bmp);
            if (Cache.Count > 256)
            {
                PruneDeadEntries();
            }

            _ = LoadImageAsync(bmp, filePath, key, keepStreamForAnimation);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static async Task LoadImageAsync(
        BitmapImage bmp,
        string filePath,
        (string Path, int DecodeWidth) cacheKey,
        bool keepStreamForAnimation)
    {
        try
        {
            long length = 0;
            try { length = new FileInfo(filePath).Length; } catch { }
            if (length <= 0)
            {
                Cache.Remove(cacheKey);
                return;
            }

            if (length <= MaxInMemoryBytes)
            {
                var bytes = await Task.Run(() =>
                {
                    using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var buf = new byte[fs.Length];
                    int offset = 0;
                    while (offset < buf.Length)
                    {
                        int read = fs.Read(buf, offset, buf.Length - offset);
                        if (read <= 0) break;
                        offset += read;
                    }
                    if (offset == buf.Length) return buf;
                    Array.Resize(ref buf, offset);
                    return buf;
                });

                if (bytes.Length == 0)
                {
                    Cache.Remove(cacheKey);
                    return;
                }

                var ms = new InMemoryRandomAccessStream();
                try
                {
                    await ms.WriteAsync(bytes.AsBuffer());
                    ms.Seek(0);
                    await bmp.SetSourceAsync(ms);
                }
                finally
                {
                    if (!keepStreamForAnimation)
                    {
                        ms.Dispose();
                    }
                }
            }
            else
            {
                using var ras = await FileRandomAccessStream.OpenAsync(
                    filePath,
                    FileAccessMode.Read,
                    StorageOpenOptions.AllowReadersAndWriters,
                    FileOpenDisposition.OpenExisting);
                await bmp.SetSourceAsync(ras);
            }
        }
        catch
        {
            Cache.Remove(cacheKey);
        }
    }

    public static void InvalidatePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        var norm = filePath.ToLowerInvariant();
        List<(string, int)>? matches = null;
        foreach (var k in Cache.Keys)
        {
            if (k.Path == norm)
            {
                matches ??= [];
                matches.Add(k);
            }
        }
        if (matches is not null)
        {
            foreach (var m in matches) Cache.Remove(m);
        }
    }

    public static void PruneDeadEntries()
    {
        List<(string, int)>? dead = null;
        foreach (var kv in Cache)
        {
            if (!kv.Value.TryGetTarget(out _))
            {
                dead ??= [];
                dead.Add(kv.Key);
            }
        }
        if (dead is not null)
        {
            foreach (var k in dead) Cache.Remove(k);
        }
    }
}
