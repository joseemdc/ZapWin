using Microsoft.UI.Xaml.Media.Imaging;

namespace ZapWin.Helpers;

/// <summary>
/// Weak-reference shared BitmapImage cache keyed by (filePath, decodePixelWidth)
/// so the same avatar or sticker file is decoded once and shared across chats,
/// group message bubbles, and the navigation rail while remaining GC-collectible.
/// </summary>
public static class ImageCache
{
    private static readonly Dictionary<(string Path, int DecodeWidth), WeakReference<BitmapImage>> Cache = [];

    public static BitmapImage? GetOrLoad(string? filePath, int decodePixelWidth, bool autoPlay = false)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        bool isGif = filePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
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
            bmp.UriSource = new Uri(filePath);
            Cache[key] = new WeakReference<BitmapImage>(bmp);

            if (Cache.Count > 256)
            {
                PruneDeadEntries();
            }
            return bmp;
        }
        catch
        {
            return null;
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
