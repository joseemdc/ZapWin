using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windows.Devices.Geolocation;

namespace ZapWin.Services;

public sealed record GeoSpot(double Latitude, double Longitude, string? Name = null, string? Address = null)
{
    public string CoordinatesText =>
        string.Format(CultureInfo.InvariantCulture, "{0:F5}, {1:F5}", Latitude, Longitude);

    public string OpenStreetMapUrl =>
        string.Format(
            CultureInfo.InvariantCulture,
            "https://www.openstreetmap.org/?mlat={0:F6}&mlon={1:F6}#map=16/{0:F6}/{1:F6}",
            Latitude,
            Longitude);
}

/// <summary>
/// Parses coordinates, Google/Apple/OpenStreetMap links, and geo: URIs offline (ported from ZapFast geo.rs),
/// plus optional Windows Geolocation and OpenStreetMap Nominatim place search.
/// </summary>
public static partial class LocationHelper
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("ZapWin/1.0 (+https://github.com/crmne/zapfast)");
        return c;
    }

    [GeneratedRegex(@"!3d(-?\d+(?:\.\d+)?)!4d(-?\d+(?:\.\d+)?)")]
    private static partial Regex GoogleMarkerRegex();

    [GeneratedRegex(@"@(-?\d+(?:\.\d+)?),(-?\d+(?:\.\d+)?)")]
    private static partial Regex AtCoordsRegex();

    [GeneratedRegex(@"^\s*(-?\d+(?:\.\d+)?)\s*[,;\s]\s*(-?\d+(?:\.\d+)?)\s*$")]
    private static partial Regex PairRegex();

    public static GeoSpot? ParseOffline(string? input)
    {
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text)) return null;

        // 1. Google Maps exact pin (!3dLAT!4dLNG)
        var gm = GoogleMarkerRegex().Match(text);
        if (gm.Success && TryCreateSpot(gm.Groups[1].Value, gm.Groups[2].Value, out var pinSpot))
        {
            return pinSpot;
        }

        // 2. geo: URI
        if (text.StartsWith("geo:", StringComparison.OrdinalIgnoreCase))
        {
            var body = text[4..];
            var qIdx = body.IndexOf('?');
            var coordsPart = (qIdx >= 0 ? body[..qIdx] : body).Split(';')[0];
            if (TryParsePair(coordsPart, out var geoSpot) && (geoSpot.Latitude != 0 || geoSpot.Longitude != 0))
            {
                return geoSpot;
            }
            if (qIdx >= 0)
            {
                var query = body[(qIdx + 1)..];
                foreach (var kv in query.Split('&'))
                {
                    if (kv.StartsWith("q=", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = Uri.UnescapeDataString(kv[2..]).Split('(')[0];
                        if (TryParsePair(val, out var qSpot)) return qSpot;
                    }
                }
            }
        }

        // 3. HTTP(S) map links
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var queryMap = ParseQuery(uri.Query);
            if (queryMap.TryGetValue("mlat", out var mlat) && queryMap.TryGetValue("mlon", out var mlon) &&
                TryCreateSpot(mlat, mlon, out var osmSpot))
            {
                return osmSpot;
            }
            foreach (var key in new[] { "q", "ll", "query", "daddr", "destination", "center", "sll" })
            {
                if (queryMap.TryGetValue(key, out var val) && TryParsePair(val, out var qSpot))
                {
                    return qSpot;
                }
            }
            var at = AtCoordsRegex().Match(text);
            if (at.Success && TryCreateSpot(at.Groups[1].Value, at.Groups[2].Value, out var atSpot))
            {
                return atSpot;
            }
            if (!string.IsNullOrEmpty(uri.Fragment))
            {
                var fragParts = uri.Fragment.TrimStart('#').Split('/');
                if (fragParts.Length >= 3 && TryCreateSpot(fragParts[^2], fragParts[^1], out var fragSpot))
                {
                    return fragSpot;
                }
            }
        }

        // 4. Plain coordinate pair "40.41678, -3.70379"
        if (TryParsePair(text, out var plainSpot))
        {
            return plainSpot;
        }

        return null;
    }

    public static async Task<(GeoSpot? Spot, string? Error)> TryGetCurrentLocationAsync()
    {
        try
        {
            var access = await Geolocator.RequestAccessAsync();
            if (access != GeolocationAccessStatus.Allowed)
            {
                return (null, "Permiso de ubicación denegado en Windows. Actívalo en Configuración → Privacidad → Ubicación o introduce las coordenadas manualmente.");
            }
            var locator = new Geolocator { DesiredAccuracy = PositionAccuracy.Default };
            var pos = await locator.GetGeopositionAsync(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10));
            var coord = pos.Coordinate.Point.Position;
            return (new GeoSpot(coord.Latitude, coord.Longitude, "Mi ubicación actual"), null);
        }
        catch (Exception ex)
        {
            return (null, $"No se pudo obtener la ubicación de Windows: {ex.Message}");
        }
    }

    public static async Task<GeoSpot?> SearchPlaceAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        try
        {
            var url = $"https://nominatim.openstreetmap.org/search?format=json&limit=1&q={Uri.EscapeDataString(query.Trim())}";
            var json = await Http.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                var first = doc.RootElement[0];
                var latStr = first.GetProperty("lat").GetString();
                var lonStr = first.GetProperty("lon").GetString();
                var display = first.TryGetProperty("display_name", out var dn) ? dn.GetString() : null;
                var name = first.TryGetProperty("name", out var nm) && !string.IsNullOrWhiteSpace(nm.GetString())
                    ? nm.GetString()
                    : display?.Split(',')[0].Trim();
                if (TryCreateSpot(latStr, lonStr, out var spot))
                {
                    return spot with { Name = name, Address = display };
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static bool TryParsePair(string? text, out GeoSpot spot)
    {
        spot = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = PairRegex().Match(text);
        return m.Success && TryCreateSpot(m.Groups[1].Value, m.Groups[2].Value, out spot);
    }

    private static bool TryCreateSpot(string? latStr, string? lngStr, out GeoSpot spot)
    {
        spot = null!;
        if (!double.TryParse(latStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
            !double.TryParse(lngStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var lng))
        {
            return false;
        }
        if (!double.IsFinite(lat) || !double.IsFinite(lng) || lat is < -90 or > 90 || lng is < -180 or > 180)
        {
            return false;
        }
        spot = new GeoSpot(lat, lng);
        return true;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return map;
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx > 0)
            {
                map[Uri.UnescapeDataString(pair[..idx])] = Uri.UnescapeDataString(pair[(idx + 1)..]);
            }
        }
        return map;
    }
}
