using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ZapWin.Services;

public sealed record AppUpdateInfo(
    string VersionTag,
    Version ParsedVersion,
    string DownloadUrl,
    string AssetFileName,
    string ReleaseNotes,
    string HtmlUrl);

/// <summary>
/// Checks GitHub Releases for newer ZapWin versions, downloads the matching
/// architecture Inno Setup installer (x64 / ARM64), and applies it seamlessly
/// with /SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS.
/// </summary>
public sealed class AutoUpdateService
{
    public const string DefaultGitHubRepo = "joseemdc/ZapWin";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"ZapWin/{CurrentVersionString}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? new Version(1, 0, 0) : new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string CurrentVersionString => $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    private static string RepoSlug =>
        Environment.GetEnvironmentVariable("ZAPWIN_UPDATE_REPO") is { Length: > 2 } envRepo
            ? envRepo.Trim()
            : DefaultGitHubRepo;

    public async Task<(AppUpdateInfo? Update, string? Error)> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            var url = $"https://api.github.com/repos/{RepoSlug}/releases/latest";
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode == 404)
                {
                    return (null, null); // No published releases yet
                }
                return (null, $"HTTP {(int)resp.StatusCode}");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
            var parsed = ParseSemVer(tag);
            if (parsed is null || parsed <= CurrentVersion)
            {
                return (null, null);
            }

            var htmlUrl = root.TryGetProperty("html_url", out var htmlEl)
                ? htmlEl.GetString() ?? $"https://github.com/{RepoSlug}/releases/latest"
                : $"https://github.com/{RepoSlug}/releases/latest";
            var notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;

            var archSuffix = RuntimeInformation.OSArchitecture == Architecture.Arm64
                ? "-win-arm64.exe"
                : "-win-x64.exe";

            string? downloadUrl = null;
            string? assetName = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    if (name.EndsWith(archSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = asset.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() : null;
                        assetName = name;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(assetName))
            {
                return (null, null);
            }

            return (new AppUpdateInfo(tag, parsed, downloadUrl, assetName, notes, htmlUrl), null);
        }
        catch (OperationCanceledException)
        {
            return (null, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    public async Task<(bool Ok, string? Error)> DownloadAndInstallAsync(
        AppUpdateInfo update,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "ZapWinUpdates");
            Directory.CreateDirectory(dir);
            var safeName = Path.GetFileName(update.AssetFileName);
            var targetPath = Path.Combine(dir, safeName);
            var tmpPath = targetPath + ".download";

            using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd($"ZapWin/{CurrentVersionString}");

            using (var resp = await downloadClient.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, $"HTTP {(int)resp.StatusCode}");
                }
                var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                var buffer = new byte[81920];
                long downloaded = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;
                    if (totalBytes > 0)
                    {
                        progress?.Report(Math.Clamp((double)downloaded / totalBytes, 0.0, 1.0));
                    }
                }
            }

            // Basic PE executable header check ("MZ")
            var hdr = new byte[2];
            using (var check = File.OpenRead(tmpPath))
            {
                if (check.Read(hdr, 0, 2) < 2 || hdr[0] != (byte)'M' || hdr[1] != (byte)'Z')
                {
                    try { File.Delete(tmpPath); } catch { }
                    return (false, "El archivo descargado no es un instalador válido.");
                }
            }

            File.Move(tmpPath, targetPath, overwrite: true);
            progress?.Report(1.0);

            // Launch Inno Setup silently; it closes ZapWin, installs the update, and restarts ZapWin automatically
            var psi = new ProcessStartInfo
            {
                FileName = targetPath,
                Arguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS /NORESTART",
                UseShellExecute = true
            };
            Process.Start(psi);
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            return (false, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static Version? ParseSemVer(string raw)
    {
        var clean = raw.Trim().TrimStart('v', 'V');
        var dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        var parts = clean.Split('.');
        if (parts.Length < 2) return null;
        if (!int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out int minor)) return null;
        int patch = parts.Length >= 3 && int.TryParse(parts[2], out int p) ? p : 0;
        return new Version(major, minor, patch);
    }
}
