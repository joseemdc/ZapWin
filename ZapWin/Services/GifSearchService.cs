using System.Net.Http;
using System.Text.Json;

namespace ZapWin.Services;

public sealed class GifResultDto
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string PreviewUrl { get; init; }
    public required string Mp4Url { get; init; }
}

/// <summary>
/// Fetches trending and searched GIFs via Tenor's public API and downloads lightweight MP4 clips
/// for native WhatsApp gif_playback sending.
/// </summary>
public sealed class GifSearchService
{
    private const string PublicKey = "LIVDSRZULELA";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("ZapWin/1.0");
        return c;
    }

    public async Task<List<GifResultDto>> SearchAsync(string? query, int limit = 18)
    {
        var results = new List<GifResultDto>();
        try
        {
            var q = query?.Trim();
            var url = string.IsNullOrEmpty(q)
                ? $"https://g.tenor.com/v1/trending?key={PublicKey}&limit={limit}&media_filter=minimal"
                : $"https://g.tenor.com/v1/search?key={PublicKey}&q={Uri.EscapeDataString(q)}&limit={limit}&media_filter=minimal";

            var json = await Http.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            foreach (var item in arr.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                var title = item.TryGetProperty("content_description", out var tEl) ? tEl.GetString() ?? "GIF" : "GIF";
                if (!item.TryGetProperty("media", out var mediaArr) || mediaArr.ValueKind != JsonValueKind.Array || mediaArr.GetArrayLength() == 0)
                {
                    continue;
                }
                var media = mediaArr[0];
                string? preview = TryMediaUrl(media, "tinygif", "preview")
                    ?? TryMediaUrl(media, "tinygif", "url")
                    ?? TryMediaUrl(media, "gif", "preview");
                string? mp4 = TryMediaUrl(media, "tinymp4", "url")
                    ?? TryMediaUrl(media, "mp4", "url")
                    ?? TryMediaUrl(media, "tinygif", "url");

                if (!string.IsNullOrEmpty(preview) && !string.IsNullOrEmpty(mp4))
                {
                    results.Add(new GifResultDto
                    {
                        Id = id,
                        Title = string.IsNullOrWhiteSpace(title) ? "GIF" : title,
                        PreviewUrl = preview,
                        Mp4Url = mp4
                    });
                }
            }
        }
        catch
        {
        }
        return results;
    }

    public async Task<string?> DownloadToTempAsync(GifResultDto gif)
    {
        try
        {
            var bytes = await Http.GetByteArrayAsync(gif.Mp4Url);
            if (bytes.Length == 0) return null;
            var ext = gif.Mp4Url.Contains(".gif", StringComparison.OrdinalIgnoreCase) && !gif.Mp4Url.Contains(".mp4", StringComparison.OrdinalIgnoreCase)
                ? ".gif"
                : ".mp4";
            var dir = Path.Combine(Path.GetTempPath(), "ZapWinGifs");
            Directory.CreateDirectory(dir);
            var safeId = new string(gif.Id.Where(char.IsLetterOrDigit).ToArray());
            if (string.IsNullOrEmpty(safeId)) safeId = Guid.NewGuid().ToString("N");
            var path = Path.Combine(dir, $"gif_{safeId}{ext}");
            await File.WriteAllBytesAsync(path, bytes);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryMediaUrl(JsonElement media, string formatKey, string prop)
    {
        if (media.TryGetProperty(formatKey, out var fmt) && fmt.TryGetProperty(prop, out var val))
        {
            return val.GetString();
        }
        return null;
    }
}
