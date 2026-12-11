using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ZapWin.Services;

public sealed record LinkPreviewResult(string Url, string Title, string Description, string? ThumbPath);
public sealed record MapTileResult(string ImagePath, double PinFracX, double PinFracY);

public sealed partial class RichPreviewService
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly SemaphoreSlim FetchSemaphore = new(3, 3);
    private readonly ConcurrentDictionary<string, LinkPreviewResult?> _linkCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MapTileResult?> _mapCache = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirstUrlRegex();

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"([a-zA-Z0-9:_-]+)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlAttrRegex();

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TitleTagRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant)]
    private static partial Regex YouTubeIdRegex();

    public static string? ExtractYouTubeVideoId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        if (host.StartsWith("m.", StringComparison.Ordinal)) host = host[2..];
        if (host.StartsWith("music.", StringComparison.Ordinal)) host = host[6..];

        string? candidate = null;
        if (host == "youtu.be")
        {
            candidate = uri.AbsolutePath.Trim('/').Split('/')[0];
        }
        else if (host is "youtube.com" or "youtube-nocookie.com")
        {
            var segs = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 1 && segs[0].Equals("watch", StringComparison.OrdinalIgnoreCase))
            {
                var query = uri.Query.TrimStart('?');
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0 && pair[..eq].Equals("v", StringComparison.OrdinalIgnoreCase))
                    {
                        candidate = Uri.UnescapeDataString(pair[(eq + 1)..]);
                        break;
                    }
                }
            }
            else if (segs.Length >= 2 && segs[0].ToLowerInvariant() is "shorts" or "embed" or "live" or "v")
            {
                candidate = segs[1];
            }
        }

        return !string.IsNullOrEmpty(candidate) && YouTubeIdRegex().IsMatch(candidate)
            ? candidate
            : null;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.All
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es-ES,es;q=0.9,en;q=0.8");
        return client;
    }

    public static string? ExtractFirstUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = FirstUrlRegex().Match(text);
        if (!m.Success) return null;
        var cleaned = m.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '"', '\'');
        return Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https")
            ? cleaned
            : null;
    }

    public async Task<LinkPreviewResult?> FetchLinkPreviewAsync(string url, string cacheRootDir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (_linkCache.TryGetValue(url, out var cached)) return cached;

        bool acquired = false;
        try
        {
            await FetchSemaphore.WaitAsync(ct);
            acquired = true;

            if (_linkCache.TryGetValue(url, out cached)) return cached;

            // Dedicated fast path for YouTube via oEmbed (bypasses EU consent wall & guarantees crisp hqdefault.jpg)
            var ytId = ExtractYouTubeVideoId(url);
            if (!string.IsNullOrEmpty(ytId))
            {
                var ytResult = await FetchYouTubePreviewAsync(url, ytId, cacheRootDir, ct);
                _linkCache[url] = ytResult;
                return ytResult;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _linkCache[url] = null;
                return null;
            }

            var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!contentType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                !contentType.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                _linkCache[url] = null;
                return null;
            }

            // Read at most 180 KB of HTML head/body to keep RAM and latency tiny
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var buf = new byte[180 * 1024];
            int total = 0;
            while (total < buf.Length)
            {
                int read = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
                if (read <= 0) break;
                total += read;
            }
            var html = Encoding.UTF8.GetString(buf, 0, total);

            string? ogTitle = null;
            string? ogDesc = null;
            string? ogImage = null;

            foreach (Match tag in MetaTagRegex().Matches(html))
            {
                string? key = null;
                string? content = null;
                foreach (Match attr in HtmlAttrRegex().Matches(tag.Value))
                {
                    var name = attr.Groups[1].Value;
                    var val = attr.Groups[2].Success ? attr.Groups[2].Value
                        : attr.Groups[3].Success ? attr.Groups[3].Value
                        : attr.Groups[4].Value;
                    if (name.Equals("property", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("name", StringComparison.OrdinalIgnoreCase))
                    {
                        key = val;
                    }
                    else if (name.Equals("content", StringComparison.OrdinalIgnoreCase))
                    {
                        content = val;
                    }
                }
                if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(content)) continue;

                if (ogTitle is null && (key.Equals("og:title", StringComparison.OrdinalIgnoreCase) || key.Equals("twitter:title", StringComparison.OrdinalIgnoreCase)))
                    ogTitle = WebUtility.HtmlDecode(content).Trim();
                else if (ogDesc is null && (key.Equals("og:description", StringComparison.OrdinalIgnoreCase) || key.Equals("twitter:description", StringComparison.OrdinalIgnoreCase) || key.Equals("description", StringComparison.OrdinalIgnoreCase)))
                    ogDesc = WebUtility.HtmlDecode(content).Trim();
                else if (ogImage is null && (key.Equals("og:image", StringComparison.OrdinalIgnoreCase) || key.Equals("twitter:image", StringComparison.OrdinalIgnoreCase)))
                    ogImage = WebUtility.HtmlDecode(content).Trim();
            }

            if (string.IsNullOrWhiteSpace(ogTitle))
            {
                var tm = TitleTagRegex().Match(html);
                if (tm.Success)
                {
                    ogTitle = WebUtility.HtmlDecode(tm.Groups[1].Value).Trim();
                }
            }

            if (string.IsNullOrWhiteSpace(ogTitle) && string.IsNullOrWhiteSpace(ogDesc) && string.IsNullOrWhiteSpace(ogImage))
            {
                _linkCache[url] = null;
                return null;
            }

            string? thumbPath = null;
            if (!string.IsNullOrWhiteSpace(ogImage) && Uri.TryCreate(new Uri(url), ogImage, out var imgUri) &&
                (imgUri.Scheme == "http" || imgUri.Scheme == "https"))
            {
                thumbPath = await DownloadCachedImageAsync(imgUri.AbsoluteUri, Path.Combine(cacheRootDir, "media", "previews"), ct);
            }

            var result = new LinkPreviewResult(
                Url: url,
                Title: ogTitle ?? new Uri(url).Host,
                Description: ogDesc ?? string.Empty,
                ThumbPath: thumbPath);
            _linkCache[url] = result;
            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            _linkCache[url] = null;
            return null;
        }
        finally
        {
            if (acquired) FetchSemaphore.Release();
        }
    }

    private async Task<LinkPreviewResult> FetchYouTubePreviewAsync(string originalUrl, string videoId, string cacheRootDir, CancellationToken ct)
    {
        string title = "Vídeo de YouTube";
        string description = "YouTube";
        string thumbUrl = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

        try
        {
            var oembedUrl = $"https://www.youtube.com/oembed?url={Uri.EscapeDataString($"https://www.youtube.com/watch?v={videoId}")}&format=json";
            using var resp = await Http.GetAsync(oembedUrl, ct);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("title", out var t) && t.GetString() is { Length: > 0 } ts)
                {
                    title = ts.Trim();
                }
                if (doc.RootElement.TryGetProperty("author_name", out var a) && a.GetString() is { Length: > 0 } author)
                {
                    description = author.Trim();
                }
                if (doc.RootElement.TryGetProperty("thumbnail_url", out var th) && th.GetString() is { Length: > 0 } tu)
                {
                    thumbUrl = tu.Trim();
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Keep default title and direct i.ytimg.com thumbnail URL
        }

        var thumbPath = await DownloadCachedImageAsync(thumbUrl, Path.Combine(cacheRootDir, "media", "previews"), ct);
        return new LinkPreviewResult(originalUrl, title, description, thumbPath);
    }

    public async Task<MapTileResult?> FetchLocationMapAsync(double lat, double lng, string cacheRootDir, CancellationToken ct = default)
    {
        const int zoom = 15;
        double n = Math.Pow(2.0, zoom);
        double latRad = Math.Clamp(lat, -85.0511, 85.0511) * Math.PI / 180.0;
        double xExact = (lng + 180.0) / 360.0 * n;
        double yExact = (1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0 * n;

        int xTile = Math.Clamp((int)Math.Floor(xExact), 0, (int)n - 1);
        int yTile = Math.Clamp((int)Math.Floor(yExact), 0, (int)n - 1);
        double fracX = Math.Clamp(xExact - xTile, 0.08, 0.92);
        double fracY = Math.Clamp(yExact - yTile, 0.12, 0.88);

        var key = $"{zoom}_{xTile}_{yTile}";
        if (_mapCache.TryGetValue(key, out var cached))
        {
            return cached is not null ? cached with { PinFracX = fracX, PinFracY = fracY } : null;
        }

        bool acquired = false;
        try
        {
            await FetchSemaphore.WaitAsync(ct);
            acquired = true;

            if (_mapCache.TryGetValue(key, out cached))
            {
                return cached is not null ? cached with { PinFracX = fracX, PinFracY = fracY } : null;
            }

            var mapsDir = Path.Combine(cacheRootDir, "media", "maps");
            Directory.CreateDirectory(mapsDir);
            var filePath = Path.Combine(mapsDir, $"z{zoom}_{xTile}_{yTile}.png");

            if (!File.Exists(filePath) || new FileInfo(filePath).Length < 256)
            {
                // High-DPI 512x512 Voyager street map tile (clean labels, no API key required)
                var tileUrl = $"https://basemaps.cartocdn.com/rastertiles/voyager/{zoom}/{xTile}/{yTile}@2x.png";
                using var resp = await Http.GetAsync(tileUrl, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    // Fallback to standard OpenStreetMap tile
                    using var osmResp = await Http.GetAsync($"https://tile.openstreetmap.org/{zoom}/{xTile}/{yTile}.png", ct);
                    if (!osmResp.IsSuccessStatusCode)
                    {
                        _mapCache[key] = null;
                        return null;
                    }
                    var osmBytes = await osmResp.Content.ReadAsByteArrayAsync(ct);
                    await File.WriteAllBytesAsync(filePath, osmBytes, ct);
                }
                else
                {
                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    await File.WriteAllBytesAsync(filePath, bytes, ct);
                }
            }

            var res = new MapTileResult(filePath, fracX, fracY);
            _mapCache[key] = res;
            return res;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            _mapCache[key] = null;
            return null;
        }
        finally
        {
            if (acquired) FetchSemaphore.Release();
        }
    }

    private static async Task<string?> DownloadCachedImageAsync(string imageUrl, string targetDir, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(targetDir);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(imageUrl)))[..16].ToLowerInvariant();
            foreach (var ext in new[] { ".jpg", ".png", ".webp", ".gif" })
            {
                var existing = Path.Combine(targetDir, hash + ext);
                if (File.Exists(existing) && new FileInfo(existing).Length > 64)
                {
                    return existing;
                }
            }

            using var resp = await Http.GetAsync(imageUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var mime = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            if (resp.Content.Headers.ContentLength is > 2 * 1024 * 1024) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length < 64 || bytes.Length > 2 * 1024 * 1024) return null;

            var chosenExt = mime.Contains("png", StringComparison.OrdinalIgnoreCase) ? ".png"
                : mime.Contains("gif", StringComparison.OrdinalIgnoreCase) ? ".gif"
                : ".jpg";
            var path = Path.Combine(targetDir, hash + chosenExt);
            await File.WriteAllBytesAsync(path, bytes, ct);
            return path;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }
}
