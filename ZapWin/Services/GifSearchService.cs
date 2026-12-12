using System.Net;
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

public sealed record GifSearchResponse(List<GifResultDto> Items, string? ErrorMessage);

/// <summary>
/// Fetches trending and searched GIFs via the user's own KLIPY API key (api.klipy.com)
/// and downloads lightweight MP4 clips for native WhatsApp gif_playback sending.
/// </summary>
public sealed class GifSearchService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("ZapWin/1.0");
        return c;
    }

    public async Task<GifSearchResponse> SearchAsync(string? apiKey, string? query, string customerId, int limit = 24)
    {
        var key = apiKey?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            return new GifSearchResponse([], "Configura tu API key de KLIPY en Ajustes para buscar GIFs.");
        }

        var results = new List<GifResultDto>();
        try
        {
            var q = query?.Trim();
            var safeKey = Uri.EscapeDataString(key);
            var safeCustomer = Uri.EscapeDataString(string.IsNullOrWhiteSpace(customerId) ? "zapwin-user" : customerId);
            var perPage = Math.Clamp(limit, 8, 50);

            var url = string.IsNullOrEmpty(q)
                ? $"https://api.klipy.com/api/v1/{safeKey}/gifs/trending?page=1&per_page={perPage}&customer_id={safeCustomer}"
                : $"https://api.klipy.com/api/v1/{safeKey}/gifs/search?q={Uri.EscapeDataString(q)}&page=1&per_page={perPage}&customer_id={safeCustomer}";

            using var resp = await Http.GetAsync(url);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new GifSearchResponse([], "API key de KLIPY no válida o sin permisos. Revísala en Ajustes.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                return new GifSearchResponse([], $"KLIPY devolvió error HTTP {(int)resp.StatusCode}.");
            }

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            JsonElement arr = default;
            bool foundArray = false;
            if (doc.RootElement.TryGetProperty("data", out var dataEl))
            {
                if (dataEl.ValueKind == JsonValueKind.Object &&
                    dataEl.TryGetProperty("data", out var innerArr) &&
                    innerArr.ValueKind == JsonValueKind.Array)
                {
                    arr = innerArr;
                    foundArray = true;
                }
                else if (dataEl.ValueKind == JsonValueKind.Array)
                {
                    arr = dataEl;
                    foundArray = true;
                }
            }

            if (!foundArray)
            {
                return new GifSearchResponse(results, null);
            }

            foreach (var item in arr.EnumerateArray())
            {
                string id = item.TryGetProperty("id", out var idEl)
                    ? (idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : idEl.GetRawText()) ?? Guid.NewGuid().ToString("N")
                    : Guid.NewGuid().ToString("N");

                string? title = item.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(title) && item.TryGetProperty("slug", out var slugEl) && slugEl.ValueKind == JsonValueKind.String)
                {
                    title = slugEl.GetString();
                }

                if (!item.TryGetProperty("file", out var fileEl) || fileEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // Prefer compact animated GIFs for crisp picker preview and medium MP4 for WhatsApp gif_playback
                string? preview = TryKlipyUrl(fileEl, "sm", "gif")
                    ?? TryKlipyUrl(fileEl, "xs", "gif")
                    ?? TryKlipyUrl(fileEl, "md", "gif")
                    ?? TryKlipyUrl(fileEl, "hd", "gif")
                    ?? TryKlipyUrl(fileEl, "sm", "webp")
                    ?? TryKlipyUrl(fileEl, "md", "webp")
                    ?? TryKlipyUrl(fileEl, "hd", "webp")
                    ?? TryKlipyUrl(fileEl, "sm", "jpg")
                    ?? TryKlipyUrl(fileEl, "hd", "jpg");

                string? mp4 = TryKlipyUrl(fileEl, "md", "mp4")
                    ?? TryKlipyUrl(fileEl, "sm", "mp4")
                    ?? TryKlipyUrl(fileEl, "hd", "mp4")
                    ?? TryKlipyUrl(fileEl, "xs", "mp4")
                    ?? TryKlipyUrl(fileEl, "md", "gif")
                    ?? TryKlipyUrl(fileEl, "hd", "gif");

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

            return new GifSearchResponse(results, results.Count == 0 ? "Sin resultados en KLIPY." : null);
        }
        catch (TaskCanceledException)
        {
            return new GifSearchResponse(results, "Tiempo de espera agotado al contactar con KLIPY.");
        }
        catch (Exception ex)
        {
            return new GifSearchResponse(results, $"No se pudo conectar con KLIPY: {ex.Message}");
        }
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

    private static string? TryKlipyUrl(JsonElement fileEl, string sizeKey, string formatKey)
    {
        if (fileEl.TryGetProperty(sizeKey, out var sizeObj) &&
            sizeObj.ValueKind == JsonValueKind.Object &&
            sizeObj.TryGetProperty(formatKey, out var fmtObj) &&
            fmtObj.ValueKind == JsonValueKind.Object &&
            fmtObj.TryGetProperty("url", out var urlEl) &&
            urlEl.ValueKind == JsonValueKind.String)
        {
            var u = urlEl.GetString();
            return string.IsNullOrWhiteSpace(u) ? null : u;
        }
        return null;
    }
}
