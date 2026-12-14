using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.ApplicationModel;
using Windows.Data.Xml.Dom;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI.Notifications;

namespace ZapWin.Services;

public sealed record IncomingNotificationPayload(
    string ChatId,
    string MessageId,
    string Title,
    string Body,
    bool IsGroup = false,
    string? GroupSenderName = null,
    string Kind = "text",
    string? AvatarPath = null,
    string? PreviewImagePath = null,
    uint? DurationSecs = null,
    bool SilentUpdate = false);

public sealed class NotificationService
{
    private static readonly HashSet<string> SupportedToastImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp"
    };

    private bool _appNotificationRegistered;
    private ToastNotifier? _toastNotifier;
    private MediaPlayer? _soundPlayer;
    private MediaSource? _currentSoundSource;

    private const ulong WnfShelQuietHoursActiveProfileChanged = 0x0D83063EA3BF1C75UL;

    [DllImport("user32.dll")]
    private static extern bool MessageBeep(uint uType);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryWnfStateData(
        ref ulong stateName,
        IntPtr typeId,
        IntPtr explicitScope,
        out uint changeStamp,
        out int buffer,
        ref uint bufferSize);

    public bool IsEnabled { get; set; } = true;
    public string DirectSoundMode { get; set; } = "receive";
    public string GroupSoundMode { get; set; } = "alert";
    public string? CustomSoundPath { get; set; }
    public double SoundVolume { get; set; } = 0.85;

    public event Action<string>? ChatNotificationActivated;
    public event Action<string, string>? QuickReplySubmitted;
    public event Action<string>? MarkReadRequested;
    public event Action<string, string>? PlayAudioRequested;

    public void Initialize()
    {
        if (!_appNotificationRegistered)
        {
            try
            {
                var manager = AppNotificationManager.Default;
                manager.NotificationInvoked += OnAppNotificationInvoked;
                manager.Register();
                _appNotificationRegistered = true;
            }
            catch
            {
                _appNotificationRegistered = false;
            }
        }

        if (!_appNotificationRegistered && _toastNotifier is null)
        {
            try
            {
                _toastNotifier = ToastNotificationManager.CreateToastNotifier();
            }
            catch
            {
                _toastNotifier = null;
            }
        }
    }

    public void ShowIncomingMessage(IncomingNotificationPayload payload)
    {
        if (!IsEnabled) return;

        var mode = payload.IsGroup ? GroupSoundMode : DirectSoundMode;
        bool useWindowsToastSound = !payload.SilentUpdate &&
            string.Equals(mode, "system", StringComparison.OrdinalIgnoreCase);

        bool suppressCustomSound = IsWindowsNotificationSoundSuppressed();
        if (!payload.SilentUpdate && !useWindowsToastSound && !suppressCustomSound &&
            !string.Equals(mode, "none", StringComparison.OrdinalIgnoreCase))
        {
            PlaySoundForMode(mode);
        }

        var body = BuildNotificationBody(payload);
        bool includeAudioPlayButton = payload.Kind is "voice" or "audio";
        ShowWindowsToast(
            chatId: payload.ChatId,
            messageId: payload.MessageId,
            title: payload.Title,
            body: body,
            avatarPath: payload.AvatarPath,
            previewImagePath: payload.PreviewImagePath,
            includeQuickReply: true,
            includeAudioPlayButton: includeAudioPlayButton,
            muteToastAudio: !useWindowsToastSound);
    }

    public void ShowIncomingMessage(
        string chatId,
        string senderTitle,
        string bodyText,
        bool isGroup = false,
        string? groupSenderName = null)
    {
        ShowIncomingMessage(new IncomingNotificationPayload(
            ChatId: chatId,
            MessageId: Guid.NewGuid().ToString("N")[..12],
            Title: senderTitle,
            Body: bodyText,
            IsGroup: isGroup,
            GroupSenderName: groupSenderName));
    }

    public void ShowTestNotification()
    {
        var mode = DirectSoundMode;
        bool useWindowsToastSound = string.Equals(mode, "system", StringComparison.OrdinalIgnoreCase);
        if (!useWindowsToastSound && !IsWindowsNotificationSoundSuppressed() &&
            !string.Equals(mode, "none", StringComparison.OrdinalIgnoreCase))
        {
            PlaySoundForMode(mode);
        }

        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Square150x150Logo.png");
        ShowWindowsToast(
            chatId: "test",
            messageId: "test",
            title: "ZapWin",
            body: "Las notificaciones con previsualización y respuesta rápida están activas.",
            avatarPath: File.Exists(logoPath) ? logoPath : null,
            previewImagePath: null,
            includeQuickReply: true,
            includeAudioPlayButton: false,
            muteToastAudio: !useWindowsToastSound);
    }

    private static string BuildNotificationBody(IncomingNotificationPayload p)
    {
        var clean = (p.Body ?? string.Empty)
            .Replace("\u2068", string.Empty, StringComparison.Ordinal)
            .Replace("\u2069", string.Empty, StringComparison.Ordinal)
            .Trim();

        var durationLabel = p.DurationSecs is > 0
            ? $" ({TimeSpan.FromSeconds(p.DurationSecs.Value):m\\:ss})"
            : string.Empty;

        string content = p.Kind switch
        {
            "voice" => $"🎤 Nota de voz{durationLabel}",
            "audio" => $"🎵 Audio{durationLabel}",
            "video" => string.IsNullOrEmpty(clean) || clean.StartsWith("🎬", StringComparison.Ordinal)
                ? $"🎬 Vídeo{durationLabel}"
                : $"🎬 Vídeo{durationLabel} · {clean}",
            "gif" => string.IsNullOrEmpty(clean) || clean.StartsWith("🎞", StringComparison.Ordinal)
                ? "🎞️ GIF"
                : $"🎞️ GIF · {clean}",
            "sticker" => "✨ Sticker",
            "image" => string.IsNullOrEmpty(clean) ? "📷 Foto" : clean,
            _ => string.IsNullOrEmpty(clean) ? "Nuevo mensaje" : clean
        };

        if (p.IsGroup && !string.IsNullOrWhiteSpace(p.GroupSenderName) &&
            !string.Equals(p.GroupSenderName.Trim(), p.Title.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return $"{p.GroupSenderName.Trim()}: {content}";
        }

        return content;
    }

    private static string? ToToastImageUri(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var ext = Path.GetExtension(path);
        if (!SupportedToastImageExtensions.Contains(ext)) return null;
        try
        {
            return new Uri(path).AbsoluteUri;
        }
        catch
        {
            return null;
        }
    }

    private void ShowWindowsToast(
        string chatId,
        string messageId,
        string title,
        string body,
        string? avatarPath,
        string? previewImagePath,
        bool includeQuickReply,
        bool includeAudioPlayButton,
        bool muteToastAudio)
    {
        var avatarUri = ToToastImageUri(avatarPath);
        var previewUri = ToToastImageUri(previewImagePath);
        var tag = SafeToastKey(messageId, 16);
        var group = SafeToastKey(chatId, 64);

        if (_appNotificationRegistered)
        {
            try
            {
                var builder = new AppNotificationBuilder()
                    .AddArgument("action", "openChat")
                    .AddArgument("chatId", chatId)
                    .AddText(title)
                    .AddText(body);

                if (avatarUri is not null)
                {
                    builder.SetAppLogoOverride(new Uri(avatarUri), AppNotificationImageCrop.Circle);
                }
                if (previewUri is not null)
                {
                    builder.SetInlineImage(new Uri(previewUri));
                }
                if (includeQuickReply)
                {
                    builder.AddTextBox("replyText", "Escribe una respuesta…", string.Empty);
                    builder.AddButton(new AppNotificationButton("Enviar")
                        .AddArgument("action", "reply")
                        .AddArgument("chatId", chatId)
                        .SetInputId("replyText"));
                }
                if (includeAudioPlayButton)
                {
                    builder.AddButton(new AppNotificationButton("Escuchar")
                        .AddArgument("action", "playAudio")
                        .AddArgument("chatId", chatId)
                        .AddArgument("msgId", messageId));
                }
                builder.AddButton(new AppNotificationButton("Leído")
                    .AddArgument("action", "markRead")
                    .AddArgument("chatId", chatId));

                if (muteToastAudio)
                {
                    builder.MuteAudio();
                }

                var notification = builder.BuildNotification();
                notification.Tag = tag;
                notification.Group = group;
                AppNotificationManager.Default.Show(notification);
                return;
            }
            catch
            {
                // Fall back to WinRT ToastNotificationManager below
            }
        }

        try
        {
            _toastNotifier ??= ToastNotificationManager.CreateToastNotifier();

            var safeTitle = SecurityElement.Escape(title) ?? "ZapWin";
            var safeBody = SecurityElement.Escape(body) ?? string.Empty;
            var encodedChatId = Uri.EscapeDataString(chatId);
            var encodedMsgId = Uri.EscapeDataString(messageId);
            var launchArgs = SecurityElement.Escape($"action=openChat&chatId={encodedChatId}") ?? string.Empty;

            var logoXml = avatarUri is not null
                ? $"<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"{SecurityElement.Escape(avatarUri)}\" />"
                : string.Empty;

            var inlineImageXml = previewUri is not null
                ? $"<image src=\"{SecurityElement.Escape(previewUri)}\" />"
                : string.Empty;

            var actionsXml = new System.Text.StringBuilder();
            actionsXml.Append("<actions>");
            if (includeQuickReply)
            {
                var replyArgs = SecurityElement.Escape($"action=reply&chatId={encodedChatId}") ?? string.Empty;
                actionsXml.Append("<input id=\"replyText\" type=\"text\" placeHolderContent=\"Escribe una respuesta…\" />");
                actionsXml.Append($"<action content=\"Enviar\" arguments=\"{replyArgs}\" activationType=\"foreground\" hint-inputId=\"replyText\" />");
            }
            if (includeAudioPlayButton)
            {
                var playArgs = SecurityElement.Escape($"action=playAudio&chatId={encodedChatId}&msgId={encodedMsgId}") ?? string.Empty;
                actionsXml.Append($"<action content=\"Escuchar\" arguments=\"{playArgs}\" activationType=\"foreground\" />");
            }
            var readArgs = SecurityElement.Escape($"action=markRead&chatId={encodedChatId}") ?? string.Empty;
            actionsXml.Append($"<action content=\"Marcar como leído\" arguments=\"{readArgs}\" activationType=\"foreground\" />");
            actionsXml.Append("</actions>");

            var audioXml = muteToastAudio ? "<audio silent=\"true\" />" : string.Empty;

            var xml =
                $"<toast launch=\"{launchArgs}\">" +
                "<visual><binding template=\"ToastGeneric\">" +
                $"<text>{safeTitle}</text>" +
                $"<text>{safeBody}</text>" +
                logoXml +
                inlineImageXml +
                "</binding></visual>" +
                actionsXml +
                audioXml +
                "</toast>";

            var doc = new XmlDocument();
            doc.LoadXml(xml);

            var toast = new ToastNotification(doc)
            {
                Tag = tag,
                Group = group
            };
            toast.Activated += OnWinRtToastActivated;
            _toastNotifier.Show(toast);
        }
        catch
        {
            // Ignore notification delivery errors
        }
    }

    private void OnWinRtToastActivated(ToastNotification sender, object argsObj)
    {
        if (argsObj is not ToastActivatedEventArgs args) return;
        var parsed = ParseQueryArgs(args.Arguments);
        parsed.TryGetValue("action", out var action);
        parsed.TryGetValue("chatId", out var chatId);
        parsed.TryGetValue("msgId", out var msgId);

        if (string.IsNullOrEmpty(chatId) || chatId == "test") return;

        switch (action)
        {
            case "reply":
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) &&
                    args.UserInput is not null &&
                    args.UserInput.TryGetValue("replyText", out var replyObj) &&
                    replyObj is string replyText &&
                    !string.IsNullOrWhiteSpace(replyText))
                {
                    QuickReplySubmitted?.Invoke(chatId, replyText.Trim());
                }
                break;

            case "markRead":
                MarkReadRequested?.Invoke(chatId);
                break;

            case "playAudio":
                PlayAudioRequested?.Invoke(chatId, msgId ?? string.Empty);
                break;

            default:
                ChatNotificationActivated?.Invoke(chatId);
                break;
        }
    }

    private void OnAppNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        args.Arguments.TryGetValue("action", out var action);
        args.Arguments.TryGetValue("chatId", out var chatId);
        args.Arguments.TryGetValue("msgId", out var msgId);

        if (string.IsNullOrEmpty(chatId) || chatId == "test") return;

        switch (action)
        {
            case "reply":
                if (args.UserInput.TryGetValue("replyText", out var replyText) &&
                    !string.IsNullOrWhiteSpace(replyText))
                {
                    QuickReplySubmitted?.Invoke(chatId, replyText.Trim());
                }
                break;

            case "markRead":
                MarkReadRequested?.Invoke(chatId);
                break;

            case "playAudio":
                PlayAudioRequested?.Invoke(chatId, msgId ?? string.Empty);
                break;

            default:
                ChatNotificationActivated?.Invoke(chatId);
                break;
        }
    }

    private static Dictionary<string, string> ParseQueryArgs(string? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return map;
        foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var k = Uri.UnescapeDataString(pair[..eq]);
            var v = Uri.UnescapeDataString(pair[(eq + 1)..]);
            map[k] = v;
        }
        return map;
    }

    private static string SafeToastKey(string raw, int maxLen)
    {
        if (string.IsNullOrEmpty(raw)) return "zapwin";
        if (raw.Length <= maxLen) return raw;
        // Stable short hash when longer than Windows Tag (16) or Group (64) limit
        uint h = 2166136261u;
        foreach (char c in raw)
        {
            h ^= c;
            h *= 16777619u;
        }
        return $"{raw[..Math.Max(0, maxLen - 9)]}_{h:x8}";
    }

    /// <summary>
    /// Returns true when Windows Do Not Disturb ("No molestar"), Focus Assist,
    /// Quiet Hours, full-screen/presentation suppression, or Windows notification/sound
    /// settings silence notification audio.
    /// </summary>
    private bool IsWindowsNotificationSoundSuppressed()
    {
        try
        {
            // 1. Windows 10/11 Do Not Disturb ("No molestar") / Focus Assist profile:
            //    0 = Off, 1 = Priority Only (DND), 2 = Alarms Only
            ulong wnfQuiet = WnfShelQuietHoursActiveProfileChanged;
            uint bufSize = 4;
            if (NtQueryWnfStateData(ref wnfQuiet, IntPtr.Zero, IntPtr.Zero, out _, out int profile, ref bufSize) == 0
                && bufSize >= 4
                && profile != 0)
            {
                return true;
            }
        }
        catch
        {
        }

        try
        {
            // 2. Full-screen game / D3D / Presentation mode / Busy / Quiet Time
            //    QUNS_BUSY=2, QUNS_RUNNING_D3D_FULL_SCREEN=3, QUNS_PRESENTATION_MODE=4, QUNS_QUIET_TIME=6
            if (SHQueryUserNotificationState(out int quns) == 0 && quns is 2 or 3 or 4 or 6)
            {
                return true;
            }
        }
        catch
        {
        }

        try
        {
            // 3. App-level / user-level Windows notification enablement
            if (_appNotificationRegistered && AppNotificationManager.Default.Setting != AppNotificationSetting.Enabled)
            {
                return true;
            }
            if (_toastNotifier is not null && _toastNotifier.Setting != NotificationSetting.Enabled)
            {
                return true;
            }
        }
        catch
        {
        }

        try
        {
            // 4. Windows Settings -> System -> Notifications global & per-app sound/toast toggles
            using var pushKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\PushNotifications");
            if (pushKey?.GetValue("ToastEnabled") is int toastEnabled && toastEnabled == 0)
            {
                return true;
            }

            using var notifRoot = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings");
            if (notifRoot is not null)
            {
                if (notifRoot.GetValue("NOC_GLOBAL_SETTING_ALLOW_NOTIFICATION_SOUND") is int allowSound && allowSound == 0)
                {
                    return true;
                }
                if (notifRoot.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED") is int toastsOn && toastsOn == 0)
                {
                    return true;
                }

                string? aumid = null;
                try
                {
                    aumid = $"{Package.Current.Id.FamilyName}!App";
                }
                catch
                {
                }
                if (!string.IsNullOrEmpty(aumid))
                {
                    using var appKey = notifRoot.OpenSubKey(aumid);
                    if (appKey is not null)
                    {
                        if (appKey.GetValue("Enabled") is int appEnabled && appEnabled == 0)
                        {
                            return true;
                        }
                        if (appKey.GetValue("NOC_GLOBAL_SETTING_ALLOW_NOTIFICATION_SOUND") is int appSound && appSound == 0)
                        {
                            return true;
                        }
                        if (appKey.GetValue("SoundFile") is string sf && sf.Length == 0)
                        {
                            return true;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return false;
    }

    public void PreviewSound(string mode)
    {
        if (string.Equals(mode, "none", StringComparison.OrdinalIgnoreCase)) return;
        if (string.Equals(mode, "system", StringComparison.OrdinalIgnoreCase))
        {
            try { MessageBeep(0x00000040); } catch { }
            return;
        }
        PlaySoundForMode(mode);
    }

    private void PlaySoundForMode(string mode)
    {
        var path = ResolveSoundFile(mode);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        try
        {
            _soundPlayer ??= new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.Alerts };
            _soundPlayer.Volume = Math.Clamp(SoundVolume, 0.0, 1.0);
            _soundPlayer.Pause();
            _soundPlayer.Source = null;
            _currentSoundSource?.Dispose();
            _currentSoundSource = MediaSource.CreateFromUri(new Uri(path));
            _soundPlayer.Source = _currentSoundSource;
            _soundPlayer.Play();
        }
        catch
        {
        }
    }

    private string? ResolveSoundFile(string mode)
    {
        var soundsDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds");
        return mode.ToLowerInvariant() switch
        {
            "notification_040" => Path.Combine(soundsDir, "notification_040.mp3"),
            "receive" => Path.Combine(soundsDir, "receive.wav"),
            "alert" => Path.Combine(soundsDir, "alert.wav"),
            "fluent_crystal" => Path.Combine(soundsDir, "fluent_crystal.wav"),
            "fluent_bloom" => Path.Combine(soundsDir, "fluent_bloom.wav"),
            "fluent_pulse" => Path.Combine(soundsDir, "fluent_pulse.wav"),
            "fluent_droplet" => Path.Combine(soundsDir, "fluent_droplet.wav"),
            "fluent_aurora" => Path.Combine(soundsDir, "fluent_aurora.wav"),
            "custom" => !string.IsNullOrWhiteSpace(CustomSoundPath) && File.Exists(CustomSoundPath)
                ? CustomSoundPath
                : Path.Combine(soundsDir, "notification_040.mp3"),
            _ => null
        };
    }

    public void ClearChatNotifications(string chatId)
    {
        if (string.IsNullOrEmpty(chatId)) return;
        var group = SafeToastKey(chatId, 64);
        if (_appNotificationRegistered)
        {
            try { _ = AppNotificationManager.Default.RemoveByGroupAsync(group); } catch { }
        }
        try
        {
            ToastNotificationManager.History.RemoveGroup(group);
        }
        catch
        {
        }
    }

    public void Unregister()
    {
        try
        {
            if (_soundPlayer is not null) _soundPlayer.Source = null;
            _currentSoundSource?.Dispose();
            _currentSoundSource = null;
            _soundPlayer?.Dispose();
            _soundPlayer = null;
        }
        catch
        {
        }

        _toastNotifier = null;

        if (!_appNotificationRegistered) return;
        try
        {
            AppNotificationManager.Default.NotificationInvoked -= OnAppNotificationInvoked;
            AppNotificationManager.Default.Unregister();
        }
        catch
        {
        }
        _appNotificationRegistered = false;
    }
}
