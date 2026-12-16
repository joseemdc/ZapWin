using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ZapWin.Services;

public sealed partial class AccountProfile : ObservableObject
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [ObservableProperty]
    [JsonPropertyName("label")]
    public partial string Label { get; set; } = "Principal";

    [ObservableProperty]
    [JsonPropertyName("phone_hint")]
    public partial string PhoneHint { get; set; } = string.Empty;

    [ObservableProperty]
    [JsonIgnore]
    public partial bool IsActive { get; set; }

    [JsonIgnore]
    public string Initials
    {
        get
        {
            var t = Label.Trim();
            if (string.IsNullOrEmpty(t)) return "WA";
            var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            return t.Length >= 2 ? t[..2].ToUpperInvariant() : t.ToUpperInvariant();
        }
    }

    [JsonIgnore]
    public string Subtitle => string.IsNullOrWhiteSpace(PhoneHint) ? "Cuenta local aislada" : PhoneHint;

    partial void OnLabelChanged(string value) => OnPropertyChanged(nameof(Initials));
    partial void OnPhoneHintChanged(string value) => OnPropertyChanged(nameof(Subtitle));
}

public sealed class AppSettingsData
{
    [JsonPropertyName("active_account_id")] public string ActiveAccountId { get; set; } = "default";
    [JsonPropertyName("accounts")] public List<AccountProfile> Accounts { get; set; } = [];
    [JsonPropertyName("theme_index")] public int ThemeIndex { get; set; }
    [JsonPropertyName("language")] public string Language { get; set; } = "system";
    [JsonPropertyName("window_material")] public string WindowMaterial { get; set; } = "mica";
    [JsonPropertyName("acrylic_opacity")] public double AcrylicOpacity { get; set; } = 0.72;
    [JsonPropertyName("klipy_api_key")] public string KlipyApiKey { get; set; } = string.Empty;
    [JsonPropertyName("klipy_customer_id")] public string? KlipyCustomerId { get; set; }
    [JsonPropertyName("notifications_enabled")] public bool NotificationsEnabled { get; set; } = true;
    [JsonPropertyName("minimize_to_tray")] public bool MinimizeToTray { get; set; } = true;
    [JsonPropertyName("pin_salt")] public string? PinSalt { get; set; }
    [JsonPropertyName("pin_hash")] public string? PinHash { get; set; }
    [JsonPropertyName("wallpaper_color_light")] public string WallpaperColorLight { get; set; } = "theme";
    [JsonPropertyName("wallpaper_color_dark")] public string WallpaperColorDark { get; set; } = "theme";
    [JsonPropertyName("show_wallpaper_doodles")] public bool ShowWallpaperDoodles { get; set; } = true;
    [JsonPropertyName("custom_wallpaper_path")] public string? CustomWallpaperPath { get; set; }
    [JsonPropertyName("notification_sound")] public string NotificationSound { get; set; } = "notification_040";
    [JsonPropertyName("group_notification_sound")] public string GroupNotificationSound { get; set; } = "fluent_droplet";
    [JsonPropertyName("custom_notification_sound_path")] public string? CustomNotificationSoundPath { get; set; }
    [JsonPropertyName("notification_sound_volume")] public double NotificationSoundVolume { get; set; } = 0.85;
    [JsonPropertyName("sticker_pack_name")] public string StickerPackName { get; set; } = "Mis stickers";
    [JsonPropertyName("sticker_author")] public string StickerAuthor { get; set; } = "ZapWin";
    [JsonPropertyName("window_x")] public int? WindowX { get; set; }
    [JsonPropertyName("window_y")] public int? WindowY { get; set; }
    [JsonPropertyName("window_width")] public int? WindowWidth { get; set; }
    [JsonPropertyName("window_height")] public int? WindowHeight { get; set; }
    [JsonPropertyName("chat_list_width")] public double? ChatListWidth { get; set; }
    [JsonPropertyName("download_folder")] public string? DownloadFolder { get; set; }
    [JsonPropertyName("enter_sends")] public bool EnterSends { get; set; } = true;
    [JsonPropertyName("auto_download_media")] public bool AutoDownloadMedia { get; set; } = true;
    [JsonPropertyName("keep_chats_archived")] public bool KeepChatsArchived { get; set; } = true;
    [JsonPropertyName("send_read_receipts")] public bool SendReadReceipts { get; set; } = true;
    [JsonPropertyName("send_typing_indicator")] public bool SendTypingIndicator { get; set; } = true;
    [JsonPropertyName("show_notification_preview")] public bool ShowNotificationPreview { get; set; } = true;
    [JsonPropertyName("recent_emojis")] public List<string> RecentEmojis { get; set; } = [];
    [JsonPropertyName("auto_translate_incoming")] public bool AutoTranslateIncoming { get; set; }
    [JsonPropertyName("translation_target_lang")] public string TranslationTargetLang { get; set; } = "es";
    [JsonPropertyName("proxy_url")] public string ProxyUrl { get; set; } = string.Empty;
    [JsonPropertyName("preferred_microphone")] public string PreferredMicrophone { get; set; } = string.Empty;
    [JsonPropertyName("preferred_speaker")] public string PreferredSpeaker { get; set; } = string.Empty;
    [JsonPropertyName("preferred_camera_id")] public string PreferredCameraId { get; set; } = string.Empty;
}

public sealed class AccountAndSettingsService
{
    private readonly string _rootDir;
    private readonly string _settingsPath;

    public AppSettingsData Data { get; private set; } = new();

    public bool HasPinConfigured => !string.IsNullOrEmpty(Data.PinSalt) && !string.IsNullOrEmpty(Data.PinHash);
    public string RootDir => _rootDir;
    public string CrashLogPath => Path.Combine(_rootDir, "crash.log");

    public AccountAndSettingsService()
    {
        _rootDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZapWin");
        _settingsPath = Path.Combine(_rootDir, "settings.json");
    }

    public void Load()
    {
        Directory.CreateDirectory(_rootDir);
        if (File.Exists(_settingsPath))
        {
            try
            {
                var json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                Data = JsonSerializer.Deserialize<AppSettingsData>(json) ?? new AppSettingsData();
            }
            catch
            {
                Data = new AppSettingsData();
            }
        }

        if (Data.Accounts.Count == 0)
        {
            Data.Accounts.Add(new AccountProfile { Id = "default", Label = "Principal" });
            Data.ActiveAccountId = "default";
        }

        if (Data.Accounts.All(a => a.Id != Data.ActiveAccountId))
        {
            Data.ActiveAccountId = Data.Accounts[0].Id;
        }

        MigrateLegacySingleAccountLayout();
        SyncActiveFlags();
        Save();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(_rootDir);
            var json = JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true });
            var tmp = _settingsPath + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, _settingsPath, overwrite: true);
        }
        catch
        {
        }
    }

    public string GetAccountDataDir(string accountId)
    {
        var dir = Path.Combine(_rootDir, "accounts", SanitizeId(accountId));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string GetActiveAccountDataDir() => GetAccountDataDir(Data.ActiveAccountId);

    public AccountProfile GetActiveAccount() =>
        Data.Accounts.FirstOrDefault(a => a.Id == Data.ActiveAccountId) ?? Data.Accounts[0];

    public AccountProfile AddAccount(string label)
    {
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? $"Cuenta {Data.Accounts.Count + 1}" : label.Trim();
        var id = $"acc_{Guid.NewGuid():N}"[..12];
        var profile = new AccountProfile { Id = id, Label = cleanLabel };
        Data.Accounts.Add(profile);
        Data.ActiveAccountId = id;
        SyncActiveFlags();
        GetAccountDataDir(id);
        Save();
        return profile;
    }

    public void SetActiveAccount(string accountId)
    {
        if (Data.Accounts.Any(a => a.Id == accountId))
        {
            Data.ActiveAccountId = accountId;
            SyncActiveFlags();
            Save();
        }
    }

    public bool RemoveAccount(string accountId)
    {
        if (Data.Accounts.Count <= 1) return false;
        var idx = Data.Accounts.FindIndex(a => a.Id == accountId);
        if (idx < 0) return false;

        Data.Accounts.RemoveAt(idx);
        if (Data.ActiveAccountId == accountId)
        {
            Data.ActiveAccountId = Data.Accounts[0].Id;
        }
        SyncActiveFlags();
        Save();

        try
        {
            var dir = Path.Combine(_rootDir, "accounts", SanitizeId(accountId));
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
        return true;
    }

    public void SetPin(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, 100_000, HashAlgorithmName.SHA256, 32);
        Data.PinSalt = Convert.ToBase64String(salt);
        Data.PinHash = Convert.ToBase64String(hash);
        Save();
    }

    public void ClearPin()
    {
        Data.PinSalt = null;
        Data.PinHash = null;
        Save();
    }

    public string? ImportCustomWallpaper(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return null;
        }

        try
        {
            var wallpaperDir = Path.Combine(_rootDir, "wallpapers");
            Directory.CreateDirectory(wallpaperDir);

            var ext = Path.GetExtension(sourceFilePath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
            var destPath = Path.Combine(wallpaperDir, $"wallpaper_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext.ToLowerInvariant()}");
            File.Copy(sourceFilePath, destPath, overwrite: true);

            CleanupOldWallpapers(wallpaperDir, destPath);

            Data.CustomWallpaperPath = destPath;
            Save();
            return destPath;
        }
        catch
        {
            return null;
        }
    }

    public void RemoveCustomWallpaper()
    {
        var oldPath = Data.CustomWallpaperPath;
        Data.CustomWallpaperPath = null;
        Save();

        try
        {
            if (!string.IsNullOrWhiteSpace(oldPath) && File.Exists(oldPath))
            {
                File.Delete(oldPath);
            }
            var wallpaperDir = Path.Combine(_rootDir, "wallpapers");
            if (Directory.Exists(wallpaperDir))
            {
                CleanupOldWallpapers(wallpaperDir, keepPath: null);
            }
        }
        catch
        {
        }
    }

    private static void CleanupOldWallpapers(string dir, string? keepPath)
    {
        try
        {
            foreach (var file in Directory.GetFiles(dir, "wallpaper_*"))
            {
                if (!string.Equals(file, keepPath, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
        }
    }

    public string? ImportCustomNotificationSound(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return null;
        }
        try
        {
            var soundsDir = Path.Combine(_rootDir, "sounds");
            Directory.CreateDirectory(soundsDir);
            var ext = Path.GetExtension(sourceFilePath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".wav";
            var destPath = Path.Combine(soundsDir, $"custom_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext.ToLowerInvariant()}");
            File.Copy(sourceFilePath, destPath, overwrite: true);

            foreach (var old in Directory.GetFiles(soundsDir, "custom_*"))
            {
                if (!string.Equals(old, destPath, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(old); } catch { }
                }
            }

            Data.CustomNotificationSoundPath = destPath;
            Save();
            return destPath;
        }
        catch
        {
            return null;
        }
    }

    public bool VerifyPin(string pin)
    {
        if (!HasPinConfigured) return true;
        try
        {
            var salt = Convert.FromBase64String(Data.PinSalt!);
            var expected = Convert.FromBase64String(Data.PinHash!);
            var actual = Rfc2898DeriveBytes.Pbkdf2(pin, salt, 100_000, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch
        {
            return false;
        }
    }

    private void SyncActiveFlags()
    {
        foreach (var acc in Data.Accounts)
        {
            acc.IsActive = acc.Id == Data.ActiveAccountId;
        }
    }

    private void MigrateLegacySingleAccountLayout()
    {
        var defaultDir = GetAccountDataDir("default");
        var legacyFiles = new[] { "session.db", "session.db-wal", "session.db-shm", "archive.db", "archive.db-wal", "archive.db-shm" };
        foreach (var file in legacyFiles)
        {
            var oldPath = Path.Combine(_rootDir, file);
            var newPath = Path.Combine(defaultDir, file);
            if (File.Exists(oldPath) && !File.Exists(newPath))
            {
                try { File.Move(oldPath, newPath); } catch { }
            }
        }
    }

    private static string SanitizeId(string id) =>
        new(id.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());
}
