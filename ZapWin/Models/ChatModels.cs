using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace ZapWin.Models;

public enum ConnectionPhase
{
    Starting,
    Unlinked,
    Connecting,
    Connected,
    Disconnected,
    LoggedOut,
    Failed,
    Demo
}

public sealed record QuotedPreview(string Id, string SenderName, string Text, ImageSource? ThumbImage = null);

public sealed class PendingAttachment : ObservableObject
{
    public required string FilePath { get; set; }
    public required string FileName { get; set; }
    public required bool IsImage { get; init; }
    public long FileSizeBytes { get; set; }
    public BitmapImage? Thumbnail { get; set; }
    public bool IsEditedImage { get; private set; }

    public void ApplyEditedImage(string newPath, long newSizeBytes, BitmapImage? newThumb)
    {
        FilePath = newPath;
        FileSizeBytes = newSizeBytes;
        Thumbnail = newThumb;
        IsEditedImage = true;
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(FileSizeBytes));
        OnPropertyChanged(nameof(FormattedSize));
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(IsEditedImage));
        OnPropertyChanged(nameof(KindLabel));
    }

    public string FormattedSize => FormatBytes(FileSizeBytes);
    public bool IsVideo => !IsImage && (
        FileName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
        FileName.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) ||
        FileName.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
        FileName.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ||
        FileName.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase) ||
        FileName.EndsWith(".avi", StringComparison.OrdinalIgnoreCase));
    public bool SupportsViewOnce => IsImage || IsVideo;
    public string KindLabel => IsImage
        ? (IsEditedImage ? Services.Loc.T("Foto adjunta (editada)") : Services.Loc.T("Foto adjunta"))
        : (IsVideo ? Services.Loc.T("Vídeo adjunto") : Services.Loc.T("Documento adjunto"));

    public void NotifyLocalizationChanged() => OnPropertyChanged(nameof(KindLabel));

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return string.Empty;
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.#} MB";
    }
}

public sealed class SearchResultItem : ObservableObject
{
    public required string ChatId { get; init; }
    public required string ChatName { get; init; }
    public required string MessageId { get; init; }
    public required string SenderName { get; init; }
    public required string Text { get; init; }
    public required long Timestamp { get; init; }
    public bool FromMe { get; init; }
    public bool IsGroup { get; init; }
    public string? ChatAvatarPath { get; init; }

    private ImageSource? _chatAvatarImage;
    private bool _chatAvatarResolved;

    public ImageSource? ChatAvatarImage
    {
        get
        {
            if (!_chatAvatarResolved)
            {
                _chatAvatarResolved = true;
                _chatAvatarImage = Helpers.ImageCache.GetOrLoad(ChatAvatarPath, decodePixelWidth: 84);
            }
            return _chatAvatarImage;
        }
    }

    public string ChatInitials
    {
        get
        {
            var trimmed = ChatName.Trim();
            if (string.IsNullOrEmpty(trimmed)) return "?";
            var parts = trimmed
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0)
                .ToArray();
            if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            return "#";
        }
    }

    public string PreviewLine
    {
        get
        {
            var clean = Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (FromMe) return $"Tú: {clean}";
            if (IsGroup && !string.IsNullOrWhiteSpace(SenderName))
            {
                return $"{SenderName.Trim()}: {clean}";
            }
            return clean;
        }
    }

    public string FormattedTime =>
        Timestamp > 0
            ? DateTimeOffset.FromUnixTimeSeconds(Timestamp).ToLocalTime().ToString("dd/MM HH:mm")
            : string.Empty;

    public string SmartFormattedTime
    {
        get
        {
            if (Timestamp <= 0) return string.Empty;
            var dt = DateTimeOffset.FromUnixTimeSeconds(Timestamp).ToLocalTime();
            var now = DateTimeOffset.Now;
            if (dt.Date == now.Date) return dt.ToString("HH:mm");
            if (dt.Date == now.Date.AddDays(-1)) return "Ayer";
            if ((now.Date - dt.Date).TotalDays < 7) return dt.ToString("ddd");
            return dt.ToString("dd/MM/yy");
        }
    }
}

public sealed class ReactionDetailItem : ObservableObject
{
    public required string Emoji { get; init; }
    public required string SenderJid { get; init; }
    public required string SenderName { get; init; }
    public bool FromMe { get; init; }
    public string? AvatarPath { get; init; }

    private ImageSource? _avatarImage;
    private bool _avatarResolved;

    public ImageSource? AvatarImage
    {
        get
        {
            if (!_avatarResolved)
            {
                _avatarResolved = true;
                _avatarImage = Helpers.ImageCache.GetOrLoad(AvatarPath, decodePixelWidth: 64);
            }
            return _avatarImage;
        }
    }

    public string Subtitle => FromMe ? "Pulsa para quitar" : string.Empty;
    public bool HasSubtitle => FromMe;

    public string Initials
    {
        get
        {
            var trimmed = SenderName.Trim();
            if (string.IsNullOrEmpty(trimmed)) return "?";
            var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0)
                .ToArray();
            if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            return "?";
        }
    }
}

public sealed class ReactionFilterTabItem : ObservableObject
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public bool IsSelected { get; set; }
    public double TabOpacity => IsSelected ? 1.0 : 0.72;
    public Thickness ActiveBorderThickness => IsSelected ? new Thickness(1.2) : new Thickness(0);
}

public sealed class ReactionChip : ObservableObject
{
    public required string Emoji { get; init; }
    public int Count { get; init; } = 1;
    public bool FromMe { get; init; }
    public string ChatId { get; init; } = string.Empty;
    public string MessageId { get; init; } = string.Empty;
    public List<ReactionDetailItem> Senders { get; init; } = [];
    public string Display => Count > 1 ? $"{Emoji} {Count}" : Emoji;
    public string HoverTooltip { get; init; } = string.Empty;
    public bool IsGrouped => Count > 1;
}

public sealed class StickerPackItem : ObservableObject
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string Name { get; init; }
    public required string FilePath { get; init; }
    public string? SendPath { get; init; }
    public string? AudioPath { get; init; }
    public bool IsFavorite { get; init; }
    public bool IsRecent { get; init; }
    public bool IsReceived { get; init; }
    public ImageSource? Preview { get; init; }
    public bool HasAudio => !string.IsNullOrWhiteSpace(AudioPath) && File.Exists(AudioPath);
    public string FavoriteMenuText => IsFavorite ? "Quitar de favoritos" : "Añadir a favoritos";
    public string FavoriteMenuGlyph => IsFavorite ? "\uE735" : "\uE734";
}

public sealed class EmojiEntry : ObservableObject
{
    public required string Glyph { get; init; }
    public required string Name { get; init; }
    public required string Category { get; init; }
}

public sealed class GifPickerItem : ObservableObject
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string PreviewUrl { get; init; }
    public required string Mp4Url { get; init; }
    public ImageSource? PreviewImage { get; init; }
}

public sealed partial class StatusStoryItem : ObservableObject
{
    public required string Id { get; init; }
    public required string SenderJid { get; init; }
    public required string SenderName { get; init; }
    public bool FromMe { get; init; }
    public long Timestamp { get; init; }
    public required string Kind { get; init; }
    public string Text { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? MediaPath { get; set; }

    [ObservableProperty]
    public partial ImageSource? MediaImage { get; set; }

    [ObservableProperty]
    public partial ImageSource? DocumentPreviewImage { get; set; }

    [ObservableProperty]
    public partial uint PdfPageCount { get; set; }

    public uint? BackgroundArgb { get; init; }

    [ObservableProperty]
    public partial bool IsViewed { get; set; }

    public bool IsImageStatus => MediaImage is not null;
    public bool IsTextStatus => !IsImageStatus;
    public bool IsVideoStatus => Kind == "video";
    public bool HasCaption => IsImageStatus && !string.IsNullOrWhiteSpace(Text);

    public SolidColorBrush BackgroundBrush
    {
        get
        {
            uint argb = BackgroundArgb ?? 0xFF005C4B;
            byte a = (byte)((argb >> 24) & 0xFF);
            if (a == 0) a = 255;
            byte r = (byte)((argb >> 16) & 0xFF);
            byte g = (byte)((argb >> 8) & 0xFF);
            byte b = (byte)(argb & 0xFF);
            return new SolidColorBrush(Windows.UI.Color.FromArgb(a, r, g, b));
        }
    }

    public string FormattedTime
    {
        get
        {
            if (Timestamp <= 0) return string.Empty;
            var dt = DateTimeOffset.FromUnixTimeSeconds(Timestamp).ToLocalTime();
            var diff = DateTimeOffset.Now - dt;
            if (diff.TotalMinutes < 1) return "Ahora mismo";
            if (diff.TotalMinutes < 60) return $"Hace {(int)diff.TotalMinutes} min";
            if (dt.Date == DateTimeOffset.Now.Date) return $"Hoy, {dt:HH:mm}";
            return $"Ayer, {dt:HH:mm}";
        }
    }

    public string Initials
    {
        get
        {
            var parts = SenderName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0).ToArray();
            if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            return "ST";
        }
    }

    public string PreviewSnippet => Kind switch
    {
        "image" => string.IsNullOrWhiteSpace(Text) ? "📷 Foto" : $"📷 {Text}",
        "video" => string.IsNullOrWhiteSpace(Text) ? "🎬 Vídeo" : $"🎬 {Text}",
        _ => string.IsNullOrWhiteSpace(Text) ? "Estado" : Text
    };

    partial void OnMediaPathChanged(string? value)
    {
        MediaImage = Helpers.ImageCache.GetOrLoad(value, decodePixelWidth: 540);
        OnPropertyChanged(nameof(IsImageStatus));
        OnPropertyChanged(nameof(IsTextStatus));
        OnPropertyChanged(nameof(HasCaption));
    }
}

public sealed partial class CommunitySubgroupItem : ObservableObject
{
    public required string CommunityId { get; init; }
    public string CommunityName { get; init; } = string.Empty;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public uint ParticipantCount { get; init; }
    public bool IsAnnouncement { get; init; }
    public bool IsGeneral { get; init; }

    [ObservableProperty]
    public partial string? AvatarPath { get; set; }

    [ObservableProperty]
    public partial bool IsJoined { get; set; }

    [ObservableProperty]
    public partial string LastMessagePreview { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FormattedTime { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int UnreadCount { get; set; }

    [ObservableProperty]
    public partial long LastTimestamp { get; set; }

    private ImageSource? _avatarImage;
    private bool _avatarImageResolved;

    public ImageSource? AvatarImage
    {
        get
        {
            if (!_avatarImageResolved)
            {
                _avatarImageResolved = true;
                _avatarImage = Helpers.ImageCache.GetOrLoad(AvatarPath, decodePixelWidth: 64);
            }
            return _avatarImage;
        }
    }

    public bool HasAvatarImage => !IsAnnouncement && AvatarImage is not null;
    public bool ShowAnnouncementLead => IsAnnouncement;
    public bool ShowGroupFallbackLead => !IsAnnouncement && AvatarImage is null;
    public bool HasUnread => UnreadCount > 0;
    public bool HasFormattedTime => !string.IsNullOrEmpty(FormattedTime);
    public bool ShowJoinBadge => !IsJoined && !IsAnnouncement;

    public string DisplayTitle => IsAnnouncement ? "Avisos" : Name;

    public string Initials
    {
        get
        {
            var parts = Name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0).ToArray();
            if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            return "GR";
        }
    }

    public string IconGlyph => IsAnnouncement ? "\uE789" : "\uE902";

    public string MetaLabel => IsAnnouncement
        ? (ParticipantCount > 0 ? $"Avisos de la comunidad · {ParticipantCount} miembros" : "Avisos de la comunidad")
        : (ParticipantCount > 0 ? $"{ParticipantCount} miembros" : "Grupo de comunidad");

    public string SidebarSubtitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(LastMessagePreview)) return LastMessagePreview;
            if (IsAnnouncement) return "Avisos de la comunidad";
            if (IsJoined) return ParticipantCount > 0 ? $"{ParticipantCount} miembros" : "Grupo de comunidad";
            return ParticipantCount > 0 ? $"{ParticipantCount} miembros · No unido" : "No unido · Pulsa para unirte";
        }
    }

    public void SyncFromChat(ChatItem? chat)
    {
        if (chat is null)
        {
            IsJoined = false;
            LastMessagePreview = string.Empty;
            FormattedTime = string.Empty;
            UnreadCount = 0;
            LastTimestamp = 0;
        }
        else
        {
            IsJoined = true;
            LastMessagePreview = string.IsNullOrWhiteSpace(chat.LastMessage) ? string.Empty : chat.SubtitlePreview;
            FormattedTime = chat.FormattedTime;
            UnreadCount = chat.UnreadCount;
            LastTimestamp = chat.LastTimestamp;
            if (string.IsNullOrEmpty(AvatarPath) && !string.IsNullOrEmpty(chat.AvatarPath))
            {
                AvatarPath = chat.AvatarPath;
            }
        }
    }

    partial void OnIsJoinedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowJoinBadge));
        OnPropertyChanged(nameof(SidebarSubtitle));
    }
    partial void OnLastMessagePreviewChanged(string value) => OnPropertyChanged(nameof(SidebarSubtitle));
    partial void OnFormattedTimeChanged(string value) => OnPropertyChanged(nameof(HasFormattedTime));
    partial void OnUnreadCountChanged(int value) => OnPropertyChanged(nameof(HasUnread));

    partial void OnAvatarPathChanged(string? value)
    {
        _avatarImage = null;
        _avatarImageResolved = false;
        OnPropertyChanged(nameof(AvatarImage));
        OnPropertyChanged(nameof(HasAvatarImage));
        OnPropertyChanged(nameof(ShowGroupFallbackLead));
    }
}

public sealed partial class CommunityItem : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public uint ParticipantCount { get; init; }
    public ObservableCollection<CommunitySubgroupItem> Subgroups { get; } = [];
    public ObservableCollection<CommunitySubgroupItem> SidebarSubgroups { get; } = [];

    [ObservableProperty]
    public partial string? AvatarPath { get; set; }

    [ObservableProperty]
    public partial int TotalUnreadCount { get; set; }

    private ImageSource? _avatarImage;
    private bool _avatarImageResolved;

    public ImageSource? AvatarImage
    {
        get
        {
            if (!_avatarImageResolved)
            {
                _avatarImageResolved = true;
                _avatarImage = Helpers.ImageCache.GetOrLoad(AvatarPath, decodePixelWidth: 96);
            }
            return _avatarImage;
        }
    }

    public bool HasAvatarImage => AvatarImage is not null;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasTotalUnread => TotalUnreadCount > 0;
    public bool HasMoreSubgroups => Subgroups.Count > SidebarSubgroups.Count;
    public string ViewAllLabel => $"Ver todos ({Subgroups.Count})";

    public string Initials
    {
        get
        {
            var parts = Name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0).ToArray();
            if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            return "CM";
        }
    }

    public string Subtitle => (Subgroups.Count, ParticipantCount) switch
    {
        (1, > 0) => $"1 grupo · {ParticipantCount} miembros",
        (> 1, > 0) => $"{Subgroups.Count} grupos · {ParticipantCount} miembros",
        (1, 0) => "1 grupo",
        (> 1, 0) => $"{Subgroups.Count} grupos",
        (0, > 0) => $"{ParticipantCount} miembros",
        _ => "Comunidad"
    };

    public void RefreshSidebarSubgroups()
    {
        SidebarSubgroups.Clear();
        int unreadSum = 0;
        foreach (var sg in Subgroups)
        {
            unreadSum += sg.UnreadCount;
        }
        TotalUnreadCount = unreadSum;

        // ZapFast-style: Announcements first, then up to 4 most-recently-active joined groups (or top subgroups if none joined yet)
        var announce = Subgroups.FirstOrDefault(s => s.IsAnnouncement);
        if (announce is not null) SidebarSubgroups.Add(announce);

        var joined = Subgroups
            .Where(s => !s.IsAnnouncement && s.IsJoined)
            .OrderByDescending(s => s.LastTimestamp)
            .Take(4)
            .ToList();

        foreach (var sg in joined) SidebarSubgroups.Add(sg);

        if (joined.Count == 0)
        {
            foreach (var sg in Subgroups.Where(s => !s.IsAnnouncement).Take(3))
            {
                SidebarSubgroups.Add(sg);
            }
        }

        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(HasMoreSubgroups));
        OnPropertyChanged(nameof(ViewAllLabel));
    }

    partial void OnTotalUnreadCountChanged(int value) => OnPropertyChanged(nameof(HasTotalUnread));

    partial void OnAvatarPathChanged(string? value)
    {
        _avatarImage = null;
        _avatarImageResolved = false;
        OnPropertyChanged(nameof(AvatarImage));
        OnPropertyChanged(nameof(HasAvatarImage));
    }
}

public sealed partial class ChannelItem : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public ulong SubscriberCount { get; init; }

    [ObservableProperty]
    public partial string? AvatarPath { get; set; }

    private ImageSource? _avatarImage;
    private bool _avatarImageResolved;

    public ImageSource? AvatarImage
    {
        get
        {
            if (!_avatarImageResolved)
            {
                _avatarImageResolved = true;
                _avatarImage = Helpers.ImageCache.GetOrLoad(AvatarPath, decodePixelWidth: 96);
            }
            return _avatarImage;
        }
    }

    public bool HasAvatarImage => AvatarImage is not null;

    public string SubscribersLabel => SubscriberCount switch
    {
        >= 1_000_000 => $"{SubscriberCount / 1_000_000.0:0.#} M seguidores",
        >= 1_000 => $"{SubscriberCount / 1_000.0:0.#} mil seguidores",
        > 0 => $"{SubscriberCount} seguidores",
        _ => "Canal de WhatsApp"
    };

    public string Initials
    {
        get
        {
            var parts = Name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0).ToArray();
            if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            return "CH";
        }
    }

    partial void OnAvatarPathChanged(string? value)
    {
        _avatarImage = null;
        _avatarImageResolved = false;
        OnPropertyChanged(nameof(AvatarImage));
        OnPropertyChanged(nameof(HasAvatarImage));
    }
}

public sealed partial class CallEntryItem : ObservableObject
{
    public required string Id { get; init; }
    public required string ChatId { get; init; }
    public required string PeerName { get; init; }
    public bool IsVideo { get; init; }
    public bool IsIncoming { get; init; }

    [ObservableProperty]
    public partial string Outcome { get; set; } = "completed";

    public long Timestamp { get; init; }

    [ObservableProperty]
    public partial uint DurationSecs { get; set; }

    [ObservableProperty]
    public partial string? AvatarPath { get; set; }

    private ImageSource? _avatarImage;
    private bool _avatarImageResolved;

    public ImageSource? AvatarImage
    {
        get
        {
            if (!_avatarImageResolved)
            {
                _avatarImageResolved = true;
                _avatarImage = Helpers.ImageCache.GetOrLoad(AvatarPath, decodePixelWidth: 96);
            }
            return _avatarImage;
        }
    }

    public bool IsMissed => Outcome is "missed" or "rejected";
    public string DirectionGlyph => IsIncoming ? "\uE77E" : "\uE72A";
    public string MediaGlyph => IsVideo ? "\uE714" : "\uE717";

    public string OutcomeLabel => Outcome switch
    {
        "missed" => IsIncoming ? "Perdida" : "Sin respuesta",
        "rejected" => "Rechazada",
        "ringing" => "Sonando…",
        "active" => "En curso",
        _ when DurationSecs > 0 => $"{(IsIncoming ? "Entrante" : "Saliente")} · {DurationSecs / 60}:{DurationSecs % 60:D2}",
        _ => IsIncoming ? "Entrante" : "Saliente"
    };

    public string FormattedTime
    {
        get
        {
            if (Timestamp <= 0) return string.Empty;
            var dt = DateTimeOffset.FromUnixTimeSeconds(Timestamp).ToLocalTime();
            var now = DateTimeOffset.Now;
            if (dt.Date == now.Date) return $"Hoy, {dt:HH:mm}";
            if (dt.Date == now.Date.AddDays(-1)) return $"Ayer, {dt:HH:mm}";
            return dt.ToString("dd/MM/yy HH:mm");
        }
    }

    public string Initials
    {
        get
        {
            var letterParts = PeerName.Trim()
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0)
                .ToArray();
            if (letterParts.Length >= 2) return $"{char.ToUpperInvariant(letterParts[0][0])}{char.ToUpperInvariant(letterParts[1][0])}";
            if (letterParts.Length == 1) return letterParts[0].Length >= 2 ? letterParts[0][..2].ToUpperInvariant() : letterParts[0].ToUpperInvariant();
            return "?";
        }
    }

    partial void OnOutcomeChanged(string value)
    {
        OnPropertyChanged(nameof(IsMissed));
        OnPropertyChanged(nameof(OutcomeLabel));
    }
    partial void OnDurationSecsChanged(uint value) => OnPropertyChanged(nameof(OutcomeLabel));
    public void ForceReloadAvatar(string? path)
    {
        Helpers.ImageCache.InvalidatePath(path ?? AvatarPath);
        _avatarImage = null;
        _avatarImageResolved = false;
        AvatarPath = path;
        OnPropertyChanged(nameof(AvatarImage));
    }

    partial void OnAvatarPathChanged(string? value)
    {
        _avatarImage = null;
        _avatarImageResolved = false;
        OnPropertyChanged(nameof(AvatarImage));
    }
}

public sealed partial class PollOptionItem : ObservableObject
{
    public required string ChatId { get; init; }
    public required string MessageId { get; init; }
    public required int Index { get; init; }

    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int Votes { get; set; }

    [ObservableProperty]
    public partial bool VotedByMe { get; set; }

    [ObservableProperty]
    public partial double Percentage { get; set; }

    public string CheckGlyph => VotedByMe ? "\uE73E" : "\uE915";
    public string VotesLabel => Votes == 1 ? "1 voto" : $"{Votes} votos";

    partial void OnVotesChanged(int value) => OnPropertyChanged(nameof(VotesLabel));
    partial void OnVotedByMeChanged(bool value) => OnPropertyChanged(nameof(CheckGlyph));
}

public sealed class ContactItem : ObservableObject
{
    public required string Jid { get; init; }
    public required string Name { get; init; }
    public string PhoneLabel => ChatItem.FormatPhoneFromJidOrNumber(null, Jid) ?? string.Empty;
    public override string ToString() => string.IsNullOrEmpty(PhoneLabel) ? Name : $"{Name} ({PhoneLabel})";
}

public sealed class GroupMemberItem : ObservableObject
{
    public const string EveryoneJid = "__everyone__";

    public required string Jid { get; init; }
    public required string Name { get; init; }
    public bool IsAdmin { get; init; }
    public bool IsEveryone { get; init; }
    public string? CustomSubtitle { get; init; }
    public string? AvatarPath { get; set; }
    public ImageSource? AvatarImage => Helpers.ImageCache.GetOrLoad(AvatarPath, decodePixelWidth: 64, autoPlay: false);
    public bool HasAvatar => !IsEveryone && !string.IsNullOrWhiteSpace(AvatarPath) && File.Exists(AvatarPath);
    public bool ShowInitials => !IsEveryone && !HasAvatar;
    public string RoleLabel => IsAdmin ? "Admin" : string.Empty;
    public bool IsMe { get; init; }
    public bool CanManageAsAdmin { get; init; }
    public string AdminToggleText => Services.Loc.T(IsAdmin ? "Quitar admin del grupo" : "Hacer admin del grupo");
    public string AdminToggleAction => IsAdmin ? "demote" : "promote";
    public void NotifyLocalizationChanged() => OnPropertyChanged(nameof(AdminToggleText));

    public string PhoneLabel
    {
        get
        {
            if (IsEveryone) return string.Empty;
            if (Jid.EndsWith("@s.whatsapp.net", StringComparison.OrdinalIgnoreCase))
            {
                var user = Jid.Split('@')[0].Split(':')[0];
                if (!string.IsNullOrEmpty(user) && user.All(char.IsDigit))
                {
                    var formatted = "+" + user;
                    if (!string.Equals(Name.Trim(), formatted, StringComparison.OrdinalIgnoreCase))
                    {
                        return formatted;
                    }
                }
            }
            return string.Empty;
        }
    }

    public string MentionSubtitle =>
        !string.IsNullOrEmpty(CustomSubtitle) ? CustomSubtitle
        : !string.IsNullOrEmpty(PhoneLabel) && IsAdmin ? $"{PhoneLabel} · Admin"
        : !string.IsNullOrEmpty(PhoneLabel) ? PhoneLabel
        : RoleLabel;

    public bool HasMentionSubtitle => !string.IsNullOrEmpty(MentionSubtitle);

    public SolidColorBrush AvatarBrush => IsEveryone
        ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 168, 132))
        : MessageItem.GetSenderBrush(!string.IsNullOrWhiteSpace(Jid) ? Jid : Name);

    public string Initials
    {
        get
        {
            if (IsEveryone) return "@";
            var parts = Name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0).ToArray();
            if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            return "?";
        }
    }
}

public sealed partial class ChatItem : ObservableObject
{
    public required string Id { get; init; }

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? Phone { get; set; }

    [ObservableProperty]
    public partial bool IsGroup { get; set; }

    [ObservableProperty]
    public partial string LastMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial long LastTimestamp { get; set; }

    [ObservableProperty]
    public partial int UnreadCount { get; set; }

    [ObservableProperty]
    public partial bool IsPinned { get; set; }

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    [ObservableProperty]
    public partial bool IsArchived { get; set; }

    [ObservableProperty]
    public partial bool IsMuted { get; set; }

    [ObservableProperty]
    public partial string TypingText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DraftText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PresenceText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? AvatarPath { get; set; }

    private ImageSource? _avatarImage;
    private bool _avatarImageResolved;

    public ImageSource? AvatarImage
    {
        get
        {
            if (!_avatarImageResolved)
            {
                _avatarImageResolved = true;
                _avatarImage = Helpers.ImageCache.GetOrLoad(AvatarPath, decodePixelWidth: 96);
            }
            return _avatarImage;
        }
    }

    [ObservableProperty]
    public partial uint DisappearingSecs { get; set; }

    [ObservableProperty]
    public partial bool IsBlocked { get; set; }

    [ObservableProperty]
    public partial bool LastFromMe { get; set; }

    [ObservableProperty]
    public partial string LastStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LastSenderName { get; set; } = string.Empty;

    public bool HasUnread => UnreadCount > 0;
    public bool IsTyping => !string.IsNullOrEmpty(TypingText);
    public bool HasDraft => !string.IsNullOrWhiteSpace(DraftText);
    public bool ShowLastStatusTick => LastFromMe && !IsTyping && !HasDraft && !string.IsNullOrEmpty(LastStatusGlyph);
    public bool IsLastRead => string.Equals(LastStatus, "read", StringComparison.OrdinalIgnoreCase);
    public bool ShowLastUnreadTick => ShowLastStatusTick && !IsLastRead;
    public bool ShowLastReadTick => ShowLastStatusTick && IsLastRead;
    public string LastStatusGlyph => !LastFromMe
        ? string.Empty
        : LastStatus switch
        {
            "pending" => "◷",
            "sent" => "✓",
            "delivered" => "✓✓",
            "read" => "✓✓",
            "failed" => "!",
            _ => string.Empty
        };
    public string SubtitlePreview
    {
        get
        {
            if (IsTyping) return TypingText;
            if (!string.IsNullOrWhiteSpace(DraftText))
            {
                var prefix = Services.Loc.IsEnglish ? "Draft: " : "Borrador: ";
                return prefix + DraftText.Trim().Replace("\r", " ").Replace("\n", " ");
            }
            if (string.IsNullOrEmpty(LastMessage)) return "Sin mensajes aún";
            if (IsGroup && !LastFromMe && !string.IsNullOrWhiteSpace(LastSenderName))
            {
                var prefix = $"{LastSenderName.Trim()}: ";
                if (!LastMessage.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{prefix}{LastMessage}";
                }
            }
            return LastMessage;
        }
    }
    public string PinMenuText => Services.Loc.T(IsPinned ? "Desfijar chat" : "Fijar chat");
    public string FavoriteMenuText => Services.Loc.T(IsFavorite ? "Quitar de favoritos" : "Añadir a favoritos");
    public string ArchiveMenuText => Services.Loc.T(IsArchived ? "Desarchivar chat" : "Archivar chat");
    public string MuteMenuText => Services.Loc.T(IsMuted ? "Activar notificaciones" : "Silenciar chat");
    public string BlockButtonText => Services.Loc.T(IsBlocked ? "Desbloquear contacto" : "Bloquear contacto");

    public void NotifyLocalizationChanged()
    {
        OnPropertyChanged(nameof(PinMenuText));
        OnPropertyChanged(nameof(FavoriteMenuText));
        OnPropertyChanged(nameof(ArchiveMenuText));
        OnPropertyChanged(nameof(MuteMenuText));
        OnPropertyChanged(nameof(BlockButtonText));
    }
    public string PhoneOrJidLabel =>
        Id.EndsWith("@newsletter", StringComparison.OrdinalIgnoreCase)
            ? "Canal de difusión"
            : Id.EndsWith("@broadcast", StringComparison.OrdinalIgnoreCase)
                ? "Lista de difusión"
                : IsGroup || Id.Contains("@g.us", StringComparison.OrdinalIgnoreCase)
                    ? "Grupo de WhatsApp"
                    : (FormatPhoneFromJidOrNumber(Phone, Id) ?? "Número privado (LID)");

    public static string? FormatPhoneFromJidOrNumber(string? explicitPhone, string? jid)
    {
        string? digits = null;
        if (!string.IsNullOrWhiteSpace(explicitPhone))
        {
            var cleaned = new string(explicitPhone.Where(char.IsDigit).ToArray());
            if (cleaned.Length >= 7) digits = cleaned;
        }
        else if (!string.IsNullOrWhiteSpace(jid) && jid.EndsWith("@s.whatsapp.net", StringComparison.OrdinalIgnoreCase))
        {
            var user = jid.Split('@')[0].Split(':')[0];
            if (user.Length >= 7 && user.All(char.IsDigit)) digits = user;
        }

        if (digits is null) return null;
        // Clean international grouping: +34 612 345 678 / +1 555 123 4567
        if (digits.Length == 11 && digits.StartsWith("34", StringComparison.Ordinal))
        {
            return $"+34 {digits[2..5]} {digits[5..8]} {digits[8..11]}";
        }
        if (digits.Length == 11 && digits.StartsWith("1", StringComparison.Ordinal))
        {
            return $"+1 {digits[1..4]} {digits[4..7]} {digits[7..11]}";
        }
        return $"+{digits}";
    }
    public string DisappearingLabel => DisappearingSecs switch
    {
        86400 => "24 horas",
        604800 => "7 días",
        7776000 => "90 días",
        _ => "Desactivados"
    };
    public int DisappearingOptionIndex => DisappearingSecs switch
    {
        86400 => 1,
        604800 => 2,
        7776000 => 3,
        _ => 0
    };

    public string FormattedTime
    {
        get
        {
            if (LastTimestamp <= 0) return string.Empty;
            var dt = DateTimeOffset.FromUnixTimeSeconds(LastTimestamp).ToLocalTime();
            var now = DateTimeOffset.Now;
            if (dt.Date == now.Date) return dt.ToString("HH:mm");
            if (dt.Date == now.Date.AddDays(-1)) return "Ayer";
            if ((now.Date - dt.Date).TotalDays < 7) return dt.ToString("ddd");
            return dt.ToString("dd/MM/yy");
        }
    }

    public string Initials
    {
        get
        {
            var trimmed = Name.Trim();
            if (string.IsNullOrEmpty(trimmed)) return "?";
            var letterParts = trimmed
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0)
                .ToArray();

            if (letterParts.Length >= 2)
            {
                return $"{char.ToUpperInvariant(letterParts[0][0])}{char.ToUpperInvariant(letterParts[1][0])}";
            }
            if (letterParts.Length == 1)
            {
                var word = letterParts[0];
                return word.Length >= 2
                    ? word[..2].ToUpperInvariant()
                    : word.ToUpperInvariant();
            }
            return "#";
        }
    }

    partial void OnLastMessageChanged(string value) => OnPropertyChanged(nameof(SubtitlePreview));
    partial void OnDraftTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasDraft));
        OnPropertyChanged(nameof(SubtitlePreview));
        OnPropertyChanged(nameof(ShowLastStatusTick));
    }
    partial void OnLastSenderNameChanged(string value) => OnPropertyChanged(nameof(SubtitlePreview));
    partial void OnIsGroupChanged(bool value) => OnPropertyChanged(nameof(SubtitlePreview));
    partial void OnTypingTextChanged(string value)
    {
        OnPropertyChanged(nameof(IsTyping));
        OnPropertyChanged(nameof(SubtitlePreview));
        OnPropertyChanged(nameof(ShowLastStatusTick));
        OnPropertyChanged(nameof(ShowLastUnreadTick));
        OnPropertyChanged(nameof(ShowLastReadTick));
    }
    partial void OnLastFromMeChanged(bool value)
    {
        OnPropertyChanged(nameof(SubtitlePreview));
        OnPropertyChanged(nameof(LastStatusGlyph));
        OnPropertyChanged(nameof(ShowLastStatusTick));
        OnPropertyChanged(nameof(ShowLastUnreadTick));
        OnPropertyChanged(nameof(ShowLastReadTick));
    }
    partial void OnLastStatusChanged(string value)
    {
        OnPropertyChanged(nameof(LastStatusGlyph));
        OnPropertyChanged(nameof(IsLastRead));
        OnPropertyChanged(nameof(ShowLastStatusTick));
        OnPropertyChanged(nameof(ShowLastUnreadTick));
        OnPropertyChanged(nameof(ShowLastReadTick));
    }
    partial void OnLastTimestampChanged(long value) => OnPropertyChanged(nameof(FormattedTime));
    partial void OnUnreadCountChanged(int value) => OnPropertyChanged(nameof(HasUnread));
    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(Initials));
    partial void OnPhoneChanged(string? value) => OnPropertyChanged(nameof(PhoneOrJidLabel));
    partial void OnIsPinnedChanged(bool value) => OnPropertyChanged(nameof(PinMenuText));
    partial void OnIsFavoriteChanged(bool value) => OnPropertyChanged(nameof(FavoriteMenuText));
    partial void OnIsArchivedChanged(bool value) => OnPropertyChanged(nameof(ArchiveMenuText));
    partial void OnIsMutedChanged(bool value) => OnPropertyChanged(nameof(MuteMenuText));
    partial void OnIsBlockedChanged(bool value) => OnPropertyChanged(nameof(BlockButtonText));
    partial void OnDisappearingSecsChanged(uint value)
    {
        OnPropertyChanged(nameof(DisappearingLabel));
        OnPropertyChanged(nameof(DisappearingOptionIndex));
    }
    public void ForceReloadAvatar(string? path)
    {
        Helpers.ImageCache.InvalidatePath(path ?? AvatarPath);
        _avatarImage = null;
        _avatarImageResolved = false;
        AvatarPath = path;
        OnPropertyChanged(nameof(AvatarImage));
    }

    partial void OnAvatarPathChanged(string? value)
    {
        _avatarImage = null;
        _avatarImageResolved = false;
        OnPropertyChanged(nameof(AvatarImage));
    }
}

public sealed partial class MessageItem : ObservableObject
{
    public required string Id { get; init; }
    public required string ChatId { get; init; }
    public required string Sender { get; init; }
    public required string SenderName { get; init; }
    public required bool FromMe { get; init; }
    public required long Timestamp { get; init; }
    public bool IsGroupChat { get; init; }

    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Kind { get; set; } = "text";

    [ObservableProperty]
    public partial string Status { get; set; } = "sent";

    [ObservableProperty]
    public partial string? MediaPath { get; set; }

    [ObservableProperty]
    public partial string? MediaMime { get; set; }

    [ObservableProperty]
    public partial string? MediaFilename { get; set; }

    [ObservableProperty]
    public partial ulong? MediaSize { get; set; }

    [ObservableProperty]
    public partial uint? MediaDurationSecs { get; set; }

    [ObservableProperty]
    public partial bool IsEdited { get; set; }

    [ObservableProperty]
    public partial bool IsStarred { get; set; }

    [ObservableProperty]
    public partial bool HasDownloadableMedia { get; set; }

    [ObservableProperty]
    public partial bool IsDownloadingMedia { get; set; }

    [ObservableProperty]
    public partial bool IsPlayingAudio { get; set; }

    [ObservableProperty]
    public partial double AudioProgress { get; set; }

    public double AudioProgressFraction => Math.Clamp(AudioProgress / 100.0, 0.0, 1.0);

    partial void OnAudioProgressChanged(double value) => OnPropertyChanged(nameof(AudioProgressFraction));

    private float[]? _audioWaveformPeaks;
    public IReadOnlyList<float> AudioWaveformPeaks => _audioWaveformPeaks ??= GenerateSpeechWaveform(Id);

    private static float[] GenerateSpeechWaveform(string seedKey)
    {
        unchecked
        {
            uint h = 2166136261u;
            foreach (char c in seedKey ?? string.Empty)
            {
                h = (h ^ c) * 16777619u;
            }
            var rng = new Random((int)h);
            const int count = 36;
            var peaks = new float[count];
            float prev = 0.35f;
            for (int i = 0; i < count; i++)
            {
                // Natural speech-like envelope with gentle fades at start/end
                float env = i < 3 ? 0.45f + i * 0.18f : i > count - 4 ? 0.45f + (count - 1 - i) * 0.18f : 1.0f;
                float target = (float)(0.16 + rng.NextDouble() * 0.82) * env;
                prev = prev * 0.35f + target * 0.65f;
                peaks[i] = Math.Clamp(prev, 0.12f, 0.98f);
            }
            return peaks;
        }
    }

    [ObservableProperty]
    public partial string AudioPositionLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AudioSpeedLabel { get; set; } = "1x";

    [ObservableProperty]
    public partial string DateSeparatorLabel { get; set; } = string.Empty;

    public bool AnimateEntrance { get; set; }

    public bool ShowDateSeparator => !string.IsNullOrEmpty(DateSeparatorLabel);

    partial void OnDateSeparatorLabelChanged(string value) => OnPropertyChanged(nameof(ShowDateSeparator));

    [ObservableProperty]
    public partial ImageSource? MediaImage { get; set; }

    [ObservableProperty]
    public partial ImageSource? DocumentPreviewImage { get; set; }

    [ObservableProperty]
    public partial uint PdfPageCount { get; set; }

    [ObservableProperty]
    public partial string? SenderAvatarPath { get; set; }

    [ObservableProperty]
    public partial ImageSource? SenderAvatarImage { get; set; }

    public bool ShowGroupSenderAvatar => !FromMe && IsGroupChat;
    public bool HasSenderAvatarImage => SenderAvatarImage is not null;

    private static readonly Windows.UI.Color[] SenderPaletteColors =
    [
        Windows.UI.Color.FromArgb(255, 0x2A, 0xB8, 0x85), // Emerald
        Windows.UI.Color.FromArgb(255, 0x4E, 0x9A, 0xF1), // Sky Blue
        Windows.UI.Color.FromArgb(255, 0xE8, 0x64, 0x64), // Coral
        Windows.UI.Color.FromArgb(255, 0xE5, 0xA0, 0x20), // Amber
        Windows.UI.Color.FromArgb(255, 0xB0, 0x72, 0xEE), // Violet
        Windows.UI.Color.FromArgb(255, 0x20, 0xB8, 0xA6), // Teal
        Windows.UI.Color.FromArgb(255, 0xEA, 0x5E, 0x82), // Rose
        Windows.UI.Color.FromArgb(255, 0x73, 0x7F, 0xF0), // Indigo
        Windows.UI.Color.FromArgb(255, 0x78, 0xB8, 0x2A), // Lime
        Windows.UI.Color.FromArgb(255, 0xEC, 0x7E, 0x32), // Orange
        Windows.UI.Color.FromArgb(255, 0x2B, 0xA8, 0xE0), // Cyan
        Windows.UI.Color.FromArgb(255, 0xD9, 0x62, 0xE6), // Fuchsia
    ];

    private static readonly SolidColorBrush?[] SenderBrushCache = new SolidColorBrush?[SenderPaletteColors.Length];

    internal static SolidColorBrush GetSenderBrush(string key)
    {
        uint hash = 2166136261u;
        foreach (char c in key)
        {
            hash ^= char.ToLowerInvariant(c);
            hash *= 16777619u;
        }
        int idx = (int)(hash % (uint)SenderPaletteColors.Length);
        return SenderBrushCache[idx] ??= new SolidColorBrush(SenderPaletteColors[idx]);
    }

    public SolidColorBrush SenderColorBrush =>
        GetSenderBrush(!string.IsNullOrWhiteSpace(Sender) ? Sender : SenderName);

    public string SenderInitials => ComputeInitials(SenderName);

    internal static string ComputeInitials(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim().TrimStart('~').Trim();
        if (string.IsNullOrEmpty(trimmed)) return "?";
        var parts = trimmed
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
            .Where(p => p.Length > 0)
            .ToArray();
        if (parts.Length >= 2)
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        if (parts.Length == 1)
            return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
        return "?";
    }

    partial void OnSenderAvatarPathChanged(string? value)
    {
        SenderAvatarImage = Helpers.ImageCache.GetOrLoad(value, decodePixelWidth: 64);
        OnPropertyChanged(nameof(HasSenderAvatarImage));
    }

    [ObservableProperty]
    public partial string PollQuestion { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool PollAllowMultiple { get; set; }

    [ObservableProperty]
    public partial int PollTotalVotes { get; set; }

    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public string? LocationName { get; init; }
    public string? LocationAddress { get; init; }

    [ObservableProperty]
    public partial bool IsDeleted { get; set; }

    [ObservableProperty]
    public partial bool IsViewOnce { get; set; }

    [ObservableProperty]
    public partial string? TranslatedText { get; set; }

    [ObservableProperty]
    public partial string? TranslatedFromLang { get; set; }

    [ObservableProperty]
    public partial bool IsTranslating { get; set; }

    [ObservableProperty]
    public partial string TranslationStatusText { get; set; } = string.Empty;

    public bool HasTranslation => !string.IsNullOrWhiteSpace(TranslatedText);
    public bool ShowTranslationBox => HasTranslation || IsTranslating;
    public bool CanTranslate => !IsDeleted && !string.IsNullOrWhiteSpace(Text) && Kind is "text" or "image" or "video" or "document";
    public bool UseInlineTimestamp =>
        ShowBodyText &&
        !ShowTranslationBox &&
        !IsEdited &&
        !Text.Contains('\n') &&
        !Text.Contains('\r') &&
        Text.Length <= 34;
    public bool UseStackedTimestamp => !UseInlineTimestamp;
    public string TranslationHeaderLabel => IsTranslating
        ? (string.IsNullOrWhiteSpace(TranslationStatusText) ? "Traduciendo localmente…" : TranslationStatusText)
        : $"Traducido del {Services.LocalLanguageDetector.GetDisplayNameEs(TranslatedFromLang)} (local)";
    public string TranslateMenuText => HasTranslation ? "Ocultar traducción" : "Traducir";

    partial void OnTranslatedTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasTranslation));
        OnPropertyChanged(nameof(ShowTranslationBox));
        OnPropertyChanged(nameof(UseInlineTimestamp));
        OnPropertyChanged(nameof(UseStackedTimestamp));
        OnPropertyChanged(nameof(TranslationHeaderLabel));
        OnPropertyChanged(nameof(TranslateMenuText));
    }
    partial void OnTranslatedFromLangChanged(string? value) => OnPropertyChanged(nameof(TranslationHeaderLabel));
    partial void OnIsTranslatingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTranslationBox));
        OnPropertyChanged(nameof(UseInlineTimestamp));
        OnPropertyChanged(nameof(UseStackedTimestamp));
        OnPropertyChanged(nameof(TranslationHeaderLabel));
    }
    partial void OnTranslationStatusTextChanged(string value) => OnPropertyChanged(nameof(TranslationHeaderLabel));

    [ObservableProperty]
    public partial string? StickerAudioPath { get; set; }

    [ObservableProperty]
    public partial string? LinkTitle { get; set; }

    [ObservableProperty]
    public partial string? LinkDescription { get; set; }

    [ObservableProperty]
    public partial string? LinkUrl { get; set; }

    [ObservableProperty]
    public partial string? LinkThumbPath { get; set; }

    [ObservableProperty]
    public partial ImageSource? LinkThumbImage { get; set; }

    [ObservableProperty]
    public partial ImageSource? MapImage { get; set; }

    [ObservableProperty]
    public partial Thickness MapPinMargin { get; set; } = new(0);

    [ObservableProperty]
    public partial bool HasCustomMapPinPosition { get; set; }

    public QuotedPreview? Quoted { get; init; }

    [ObservableProperty]
    public partial ImageSource? QuotedThumbImage { get; set; }

    public bool HasQuotedThumb => QuotedThumbImage is not null;

    partial void OnQuotedThumbImageChanged(ImageSource? value) => OnPropertyChanged(nameof(HasQuotedThumb));

    [ObservableProperty]
    public partial string? QuotedSenderOverride { get; set; }

    partial void OnQuotedSenderOverrideChanged(string? value) => OnPropertyChanged(nameof(QuotedSender));

    public ObservableCollection<ReactionChip> Reactions { get; } = [];
    public ObservableCollection<PollOptionItem> PollOptions { get; } = [];

    public HorizontalAlignment BubbleAlignment => FromMe ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public bool ShowSenderHeader => !FromMe && IsGroupChat && !string.IsNullOrWhiteSpace(SenderName);
    public bool HasQuoted => Quoted is not null;
    public bool HasReactions => Reactions.Count > 0;
    public bool HasPoll => PollOptions.Count > 0;
    public bool IsLocationMessage => Kind == "location" && Latitude.HasValue && Longitude.HasValue;
    public string LocationTitle => !string.IsNullOrWhiteSpace(LocationName)
        ? LocationName!
        : "Ubicación compartida";
    public string LocationSubtitle => !string.IsNullOrWhiteSpace(LocationAddress)
        ? LocationAddress!
        : (Latitude.HasValue && Longitude.HasValue
            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:F5}, {1:F5}", Latitude.Value, Longitude.Value)
            : string.Empty);
    public string PollMetaText => PollAllowMultiple
        ? $"Varias opciones · {PollTotalVotes} votos"
        : $"Una opción · {PollTotalVotes} votos";
    public bool IsRead => string.Equals(Status, "read", StringComparison.OrdinalIgnoreCase);
    public bool CanEdit => FromMe && !IsDeleted && !IsViewOnce && Kind is "text" or "image" or "video";
    public string StarMenuText => IsStarred ? "Quitar destacado" : "Destacar mensaje";

    private bool _hasLocalMedia;
    private bool _hasStickerAudio;
    private string? _youtubeVideoId;
    private bool _youtubeVideoIdResolved;

    public bool HasLocalMedia => _hasLocalMedia;
    public bool IsStickerMedia => Kind == "sticker";
    public bool HasStickerAudio => IsStickerMedia && _hasStickerAudio;
    public string StickerAudioGlyph => IsPlayingAudio ? "\uE769" : "\uE767";
    public bool IsImageMedia => Kind is "image" or "sticker";
    public bool IsPhotoWithFile => Kind == "image" && HasLocalMedia && MediaImage is not null;
    public bool IsInlineGif => Kind == "gif" && HasLocalMedia;
    public bool IsStickerWithFile => Kind == "sticker" && HasLocalMedia && MediaImage is not null;
    public bool IsFramelessSticker => IsStickerWithFile && !HasQuoted && !IsDeleted && !IsViewOnce;
    public bool ShowBubbleFrame => !IsFramelessSticker;
    public bool IsPhotoWithoutCaption => (IsPhotoWithFile || IsInlineGif) && !ShowBodyText;
    public bool ShowBottomContentArea => !IsPhotoWithoutCaption;
    public double BubbleMaxWidth => (IsPhotoWithFile || IsInlineGif || IsLocationMessage || HasLinkPreview || HasDocumentPreview) ? 330 : 520;
    public CornerRadius PhotoClipCornerRadius => new(
        ShowSenderHeader || HasQuoted || IsDeleted || IsViewOnce ? 0 : 9,
        ShowSenderHeader || HasQuoted || IsDeleted || IsViewOnce ? 0 : 9,
        ShowBodyText ? 0 : 9,
        ShowBodyText ? 0 : 9);
    public bool IsImageWithFile => IsPhotoWithFile;
    public bool IsVoiceOrAudio => Kind is "voice" or "audio";
    public bool IsVideoMedia => Kind is "video" or "gif";
    public bool IsGifMedia => Kind == "gif";
    public bool IsDocumentOrVideo => Kind is "document" or "video" || (Kind == "gif" && !HasLocalMedia);
    public bool IsPdfDocument => Kind == "document" && Services.FilePreviewService.IsPdfFile(MediaPath, MediaFilename, MediaMime);
    public bool HasDocumentPreview => DocumentPreviewImage is not null;
    public bool HasSharedMediaThumb => IsPhotoWithFile || (IsVideoMedia && DocumentPreviewImage is not null);
    public ImageSource? SharedMediaThumbImage => IsPhotoWithFile ? MediaImage : DocumentPreviewImage;
    public string FileExtensionBadge
    {
        get
        {
            if (Kind == "video") return "VID";
            if (Kind == "gif") return "GIF";
            if (Kind is "voice" or "audio") return "AUD";
            var ext = Path.GetExtension(MediaFilename ?? MediaPath ?? string.Empty).TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext))
            {
                if (IsPdfDocument) return "PDF";
                return "DOC";
            }
            return ext.Length > 4 ? ext[..4] : ext;
        }
    }
    public SolidColorBrush FileBadgeBrush => FileExtensionBadge switch
    {
        "PDF" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xD9, 0x30, 0x25)),
        "DOC" or "DOCX" or "RTF" or "TXT" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x1A, 0x73, 0xE8)),
        "XLS" or "XLSX" or "CSV" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x18, 0x80, 0x38)),
        "PPT" or "PPTX" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE3, 0x74, 0x00)),
        "ZIP" or "RAR" or "7Z" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x8D, 0x6E, 0x63)),
        "AUD" or "MP3" or "OGG" or "WAV" or "M4A" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x8E, 0x24, 0xAA)),
        "VID" or "MP4" or "MOV" or "MKV" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x00, 0x89, 0x7B)),
        _ => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x45, 0x5A, 0x64))
    };
    public string DocumentIconGlyph => Kind == "gif" ? "\uE91B" : (Kind == "video" ? "\uE714" : "\uE8A5");
    public bool NeedsMediaDownload => HasDownloadableMedia && !HasLocalMedia;
    public string ViewOnceBadgeText => "Visualización única";

    public bool HasLinkPreview => !string.IsNullOrWhiteSpace(LinkTitle) || !string.IsNullOrWhiteSpace(LinkDescription) || LinkThumbImage is not null;
    public bool HasLinkThumb => LinkThumbImage is not null;
    public bool HasLinkDescription => !string.IsNullOrWhiteSpace(LinkDescription);
    public string? YouTubeVideoId
    {
        get
        {
            if (!_youtubeVideoIdResolved)
            {
                _youtubeVideoIdResolved = true;
                var candidate = !string.IsNullOrWhiteSpace(LinkUrl)
                    ? LinkUrl
                    : Services.RichPreviewService.ExtractFirstUrl(Text);
                _youtubeVideoId = Services.RichPreviewService.ExtractYouTubeVideoId(candidate);
            }
            return _youtubeVideoId;
        }
    }
    public bool IsYouTubeLink => !string.IsNullOrEmpty(YouTubeVideoId);
    public string LinkDomain
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(LinkUrl) && Uri.TryCreate(LinkUrl, UriKind.Absolute, out var u))
            {
                return u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..] : u.Host;
            }
            return LinkUrl ?? string.Empty;
        }
    }

    public bool HasMapImage => MapImage is not null;

    public bool ShowBodyText
    {
        get
        {
            if (HasPoll || IsLocationMessage) return false;
            if (string.IsNullOrWhiteSpace(Text)) return false;
            if ((IsPhotoWithFile || IsStickerWithFile) && Text is "📷 Foto" or "✨ Sticker" or "🔊 Sticker con audio") return false;
            if (IsInlineGif && Text is "🎞️ GIF" or "🎬 Vídeo") return false;
            if (IsVoiceOrAudio && Text is "Nota de voz" or "🎤 Nota de voz" or "🎵 Audio") return false;
            if (IsDocumentOrVideo && Text is "🎞️ GIF" or "🎬 Vídeo") return false;
            if (IsDocumentOrVideo && !string.IsNullOrEmpty(MediaFilename) && Text == MediaFilename) return false;
            return true;
        }
    }

    public string DocumentTitle => !string.IsNullOrWhiteSpace(MediaFilename)
        ? MediaFilename
        : (Kind == "gif" ? "GIF animado" : (Kind == "video" ? "Vídeo adjunto" : "Documento"));

    public string DocumentSubtitle
    {
        get
        {
            var parts = new List<string>(3);
            if (IsPdfDocument && PdfPageCount > 0)
            {
                parts.Add(PdfPageCount == 1 ? "1 página" : $"{PdfPageCount} páginas");
            }
            var size = MediaSize.HasValue ? PendingAttachment.FormatBytes((long)MediaSize.Value) : string.Empty;
            if (!string.IsNullOrEmpty(size)) parts.Add(size);
            var state = HasLocalMedia ? "Listo para abrir" : (IsDownloadingMedia ? "Descargando…" : "Pulsa para descargar");
            parts.Add(state);
            return string.Join(" · ", parts);
        }
    }

    public string PlayPauseGlyph => IsPlayingAudio ? "\uE769" : "\uE768";

    public string AudioDurationText
    {
        get
        {
            if (!string.IsNullOrEmpty(AudioPositionLabel)) return AudioPositionLabel;
            var secs = MediaDurationSecs ?? 0;
            return $"{secs / 60}:{secs % 60:D2}";
        }
    }

    public string QuotedId => Quoted?.Id ?? string.Empty;
    public string QuotedSender => !string.IsNullOrEmpty(QuotedSenderOverride)
        ? QuotedSenderOverride
        : (Quoted?.SenderName ?? string.Empty);
    public string QuotedText => Quoted?.Text ?? string.Empty;

    public ImageSource? BestQuoteThumbnail => MediaImage ?? DocumentPreviewImage ?? MapImage ?? LinkThumbImage;

    public string QuoteDisplaySummary
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Text))
            {
                if (Kind == "video" && Text == "🎬 Vídeo" && MediaDurationSecs is > 0)
                {
                    var s = MediaDurationSecs.Value;
                    return $"🎬 Vídeo ({s / 60}:{s % 60:D2})";
                }
                if (Kind == "voice" && Text is "🎤 Nota de voz" or "Nota de voz" && MediaDurationSecs is > 0)
                {
                    var s = MediaDurationSecs.Value;
                    return $"🎤 Nota de voz ({s / 60}:{s % 60:D2})";
                }
                if (Kind == "document" && !Text.StartsWith("📄", StringComparison.Ordinal))
                {
                    return $"📄 {Text}";
                }
                return Text;
            }
            return Kind switch
            {
                "image" => "📷 Foto",
                "video" => MediaDurationSecs is > 0
                    ? $"🎬 Vídeo ({MediaDurationSecs.Value / 60}:{MediaDurationSecs.Value % 60:D2})"
                    : "🎬 Vídeo",
                "gif" => "🎞️ GIF",
                "voice" => MediaDurationSecs is > 0
                    ? $"🎤 Nota de voz ({MediaDurationSecs.Value / 60}:{MediaDurationSecs.Value % 60:D2})"
                    : "🎤 Nota de voz",
                "audio" => "🎵 Audio",
                "sticker" => HasStickerAudio ? "🔊 Sticker con audio" : "✨ Sticker",
                "location" => $"📍 {LocationTitle}",
                "poll" => !string.IsNullOrWhiteSpace(PollQuestion) ? $"📊 {PollQuestion}" : "📊 Encuesta",
                "document" => !string.IsNullOrWhiteSpace(MediaFilename) ? $"📄 {MediaFilename}" : "📄 Documento",
                _ => "Mensaje"
            };
        }
    }

    public static string FormatDateSeparator(long unixSecs)
    {
        if (unixSecs <= 0) return string.Empty;
        var dt = DateTimeOffset.FromUnixTimeSeconds(unixSecs).ToLocalTime().Date;
        var today = DateTimeOffset.Now.Date;
        if (dt == today) return "Hoy";
        if (dt == today.AddDays(-1)) return "Ayer";
        var culture = System.Globalization.CultureInfo.GetCultureInfo("es-ES");
        return dt.Year == today.Year
            ? dt.ToString("d 'de' MMMM", culture)
            : dt.ToString("d 'de' MMMM 'de' yyyy", culture);
    }

    public string FormattedTime =>
        Timestamp > 0
            ? DateTimeOffset.FromUnixTimeSeconds(Timestamp).ToLocalTime().ToString("HH:mm")
            : string.Empty;

    public string TimestampLabel => IsEdited ? $"editado · {FormattedTime}" : FormattedTime;

    public string StatusGlyph => !FromMe
        ? string.Empty
        : Status switch
        {
            "pending" => "◷",
            "sent" => "✓",
            "delivered" => "✓✓",
            "read" => "✓✓",
            "failed" => "!",
            _ => string.Empty
        };

    public void RefreshMediaImage()
    {
        _hasLocalMedia = !string.IsNullOrWhiteSpace(MediaPath) && File.Exists(MediaPath);
        MediaImage = _hasLocalMedia && IsImageMedia
            ? Helpers.ImageCache.GetOrLoad(MediaPath, decodePixelWidth: 640, autoPlay: true)
            : null;
        if (IsLocationMessage && MapImage is null && _hasLocalMedia)
        {
            MapImage = Helpers.ImageCache.GetOrLoad(MediaPath, decodePixelWidth: 480, autoPlay: false);
        }
        NotifyMediaComputed();
    }

    public void RefreshLinkThumbImage()
    {
        LinkThumbImage = Helpers.ImageCache.GetOrLoad(LinkThumbPath, decodePixelWidth: 480, autoPlay: false);
        OnPropertyChanged(nameof(HasLinkPreview));
        OnPropertyChanged(nameof(HasLinkThumb));
        OnPropertyChanged(nameof(BubbleMaxWidth));
    }

    public void ReleaseVisualResources()
    {
        MediaImage = null;
        DocumentPreviewImage = null;
        SenderAvatarImage = null;
        LinkThumbImage = null;
        MapImage = null;
        QuotedThumbImage = null;
    }

    public List<ReactionDetailItem> ReactionDetails { get; } = [];

    public void SetReactions(
        IEnumerable<ReactionDto> rawReactions,
        Func<string, bool, string?, (string DisplayName, string? AvatarPath)>? senderResolver = null)
    {
        Reactions.Clear();
        ReactionDetails.Clear();

        var valid = rawReactions.Where(r => !string.IsNullOrEmpty(r.Emoji)).ToList();
        foreach (var r in valid)
        {
            string displayName;
            string? avatarPath = null;
            if (senderResolver is not null)
            {
                (displayName, avatarPath) = senderResolver(r.Sender, r.FromMe, r.SenderName);
            }
            else if (r.FromMe || string.Equals(r.Sender, "me", StringComparison.OrdinalIgnoreCase))
            {
                displayName = "Tú";
            }
            else if (!string.IsNullOrWhiteSpace(r.SenderName))
            {
                displayName = r.SenderName.Trim();
            }
            else
            {
                displayName = FormatFallbackSender(r.Sender);
            }

            ReactionDetails.Add(new ReactionDetailItem
            {
                Emoji = r.Emoji,
                SenderJid = r.Sender,
                SenderName = displayName,
                FromMe = r.FromMe,
                AvatarPath = avatarPath
            });
        }

        // Put user's own reaction first for quick access
        ReactionDetails.Sort((a, b) => b.FromMe.CompareTo(a.FromMe));

        var grouped = ReactionDetails
            .GroupBy(r => r.Emoji)
            .Select(g =>
            {
                var senders = g.ToList();
                var isChannelAggregate = senders.All(s => s.SenderJid.StartsWith("ch_", StringComparison.Ordinal));
                string tooltip;
                if (isChannelAggregate)
                {
                    tooltip = senders.Count == 1 ? "1 reacción" : $"{senders.Count} reacciones";
                }
                else
                {
                    var names = senders.Select(s => s.SenderName).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
                    tooltip = names.Count switch
                    {
                        0 => g.Key,
                        1 => names[0],
                        2 => $"{names[0]} y {names[1]}",
                        3 => $"{names[0]}, {names[1]} y {names[2]}",
                        _ => $"{names[0]}, {names[1]}, {names[2]} y {names.Count - 3} más · Pulsa para ver lista"
                    };
                }

                return new ReactionChip
                {
                    Emoji = g.Key,
                    Count = senders.Count,
                    FromMe = senders.Any(x => x.FromMe),
                    ChatId = ChatId,
                    MessageId = Id,
                    Senders = senders,
                    HoverTooltip = tooltip
                };
            });

        foreach (var chip in grouped)
        {
            Reactions.Add(chip);
        }
        OnPropertyChanged(nameof(HasReactions));
    }

    private static string FormatFallbackSender(string sender)
    {
        if (string.IsNullOrWhiteSpace(sender)) return "Contacto";
        var bare = sender.Split('@')[0].Split(':')[0];
        if (bare.Length >= 7 && bare.All(char.IsDigit))
        {
            return ChatItem.FormatPhoneFromJidOrNumber(bare, sender) ?? $"+{bare}";
        }
        return string.IsNullOrWhiteSpace(bare) ? "Contacto" : bare;
    }

    public void SetPoll(PollDto? poll)
    {
        PollOptions.Clear();
        if (poll is null)
        {
            PollQuestion = string.Empty;
            PollTotalVotes = 0;
            PollAllowMultiple = false;
        }
        else
        {
            PollQuestion = poll.Question;
            PollAllowMultiple = poll.AllowMultiple;
            PollTotalVotes = (int)poll.TotalVotes;
            double denom = Math.Max(1.0, poll.TotalVotes);
            foreach (var opt in poll.Options)
            {
                PollOptions.Add(new PollOptionItem
                {
                    ChatId = ChatId,
                    MessageId = Id,
                    Index = opt.Index,
                    Text = opt.Text,
                    Votes = (int)opt.Votes,
                    VotedByMe = opt.VotedByMe,
                    Percentage = poll.TotalVotes > 0 ? (opt.Votes / denom) * 100.0 : 0.0
                });
            }
        }
        OnPropertyChanged(nameof(HasPoll));
        OnPropertyChanged(nameof(PollMetaText));
        OnPropertyChanged(nameof(ShowBodyText));
    }

    private void NotifyMediaComputed()
    {
        OnPropertyChanged(nameof(HasLocalMedia));
        OnPropertyChanged(nameof(IsPhotoWithFile));
        OnPropertyChanged(nameof(IsInlineGif));
        OnPropertyChanged(nameof(IsDocumentOrVideo));
        OnPropertyChanged(nameof(IsStickerWithFile));
        OnPropertyChanged(nameof(IsFramelessSticker));
        OnPropertyChanged(nameof(ShowBubbleFrame));
        OnPropertyChanged(nameof(IsPhotoWithoutCaption));
        OnPropertyChanged(nameof(ShowBottomContentArea));
        OnPropertyChanged(nameof(BubbleMaxWidth));
        OnPropertyChanged(nameof(PhotoClipCornerRadius));
        OnPropertyChanged(nameof(IsImageWithFile));
        OnPropertyChanged(nameof(HasSharedMediaThumb));
        OnPropertyChanged(nameof(SharedMediaThumbImage));
        OnPropertyChanged(nameof(NeedsMediaDownload));
        OnPropertyChanged(nameof(ViewOnceBadgeText));
        OnPropertyChanged(nameof(ShowBodyText));
        OnPropertyChanged(nameof(UseInlineTimestamp));
        OnPropertyChanged(nameof(UseStackedTimestamp));
        OnPropertyChanged(nameof(DocumentSubtitle));
    }

    partial void OnMediaPathChanged(string? value)
    {
        IsDownloadingMedia = false;
        RefreshMediaImage();
    }

    partial void OnDocumentPreviewImageChanged(ImageSource? value)
    {
        OnPropertyChanged(nameof(HasDocumentPreview));
        OnPropertyChanged(nameof(HasSharedMediaThumb));
        OnPropertyChanged(nameof(SharedMediaThumbImage));
        OnPropertyChanged(nameof(BubbleMaxWidth));
    }

    partial void OnPdfPageCountChanged(uint value)
    {
        OnPropertyChanged(nameof(DocumentSubtitle));
    }

    partial void OnIsDownloadingMediaChanged(bool value) => OnPropertyChanged(nameof(DocumentSubtitle));
    partial void OnTextChanged(string value)
    {
        _youtubeVideoIdResolved = false;
        OnPropertyChanged(nameof(ShowBodyText));
        OnPropertyChanged(nameof(UseInlineTimestamp));
        OnPropertyChanged(nameof(UseStackedTimestamp));
        OnPropertyChanged(nameof(YouTubeVideoId));
        OnPropertyChanged(nameof(IsYouTubeLink));
    }
    partial void OnIsDeletedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsFramelessSticker));
        OnPropertyChanged(nameof(ShowBubbleFrame));
        OnPropertyChanged(nameof(PhotoClipCornerRadius));
    }
    partial void OnIsViewOnceChanged(bool value)
    {
        OnPropertyChanged(nameof(IsFramelessSticker));
        OnPropertyChanged(nameof(ShowBubbleFrame));
        OnPropertyChanged(nameof(PhotoClipCornerRadius));
    }
    partial void OnLinkTitleChanged(string? value)
    {
        OnPropertyChanged(nameof(HasLinkPreview));
        OnPropertyChanged(nameof(BubbleMaxWidth));
    }
    partial void OnLinkDescriptionChanged(string? value)
    {
        OnPropertyChanged(nameof(HasLinkPreview));
        OnPropertyChanged(nameof(HasLinkDescription));
    }
    partial void OnLinkUrlChanged(string? value)
    {
        _youtubeVideoIdResolved = false;
        OnPropertyChanged(nameof(LinkDomain));
        OnPropertyChanged(nameof(YouTubeVideoId));
        OnPropertyChanged(nameof(IsYouTubeLink));
    }
    partial void OnLinkThumbPathChanged(string? value) => RefreshLinkThumbImage();
    partial void OnLinkThumbImageChanged(ImageSource? value)
    {
        OnPropertyChanged(nameof(HasLinkPreview));
        OnPropertyChanged(nameof(HasLinkThumb));
        OnPropertyChanged(nameof(BubbleMaxWidth));
    }
    partial void OnMapImageChanged(ImageSource? value) => OnPropertyChanged(nameof(HasMapImage));
    partial void OnIsEditedChanged(bool value)
    {
        OnPropertyChanged(nameof(TimestampLabel));
        OnPropertyChanged(nameof(UseInlineTimestamp));
        OnPropertyChanged(nameof(UseStackedTimestamp));
    }
    partial void OnIsStarredChanged(bool value) => OnPropertyChanged(nameof(StarMenuText));
    partial void OnIsPlayingAudioChanged(bool value)
    {
        OnPropertyChanged(nameof(PlayPauseGlyph));
        OnPropertyChanged(nameof(StickerAudioGlyph));
    }
    partial void OnStickerAudioPathChanged(string? value)
    {
        _hasStickerAudio = !string.IsNullOrWhiteSpace(value) && File.Exists(value);
        OnPropertyChanged(nameof(HasStickerAudio));
    }
    partial void OnAudioPositionLabelChanged(string value) => OnPropertyChanged(nameof(AudioDurationText));
    partial void OnMediaDurationSecsChanged(uint? value) => OnPropertyChanged(nameof(AudioDurationText));

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(IsRead));
    }
}

// --- JSON DTOs for zapwin-core NDJSON IPC ---

public sealed class ChatDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("phone")] public string? Phone { get; set; }
    [JsonPropertyName("is_group")] public bool IsGroup { get; set; }
    [JsonPropertyName("last_message")] public string LastMessage { get; set; } = string.Empty;
    [JsonPropertyName("last_timestamp")] public long LastTimestamp { get; set; }
    [JsonPropertyName("last_from_me")] public bool LastFromMe { get; set; }
    [JsonPropertyName("last_status")] public string LastStatus { get; set; } = string.Empty;
    [JsonPropertyName("last_sender_name")] public string LastSenderName { get; set; } = string.Empty;
    [JsonPropertyName("unread_count")] public int UnreadCount { get; set; }
    [JsonPropertyName("is_pinned")] public bool IsPinned { get; set; }
    [JsonPropertyName("is_favorite")] public bool IsFavorite { get; set; }
    [JsonPropertyName("is_archived")] public bool IsArchived { get; set; }
    [JsonPropertyName("is_muted")] public bool IsMuted { get; set; }
    [JsonPropertyName("avatar_path")] public string? AvatarPath { get; set; }
    [JsonPropertyName("disappearing_secs")] public uint DisappearingSecs { get; set; }
    [JsonPropertyName("is_blocked")] public bool IsBlocked { get; set; }
}

public sealed class ContactDto
{
    [JsonPropertyName("jid")] public string Jid { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
}

public sealed class GroupMemberDto
{
    [JsonPropertyName("jid")] public string Jid { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("is_admin")] public bool IsAdmin { get; set; }
}

public sealed class CallEntryDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("chat_id")] public string ChatId { get; set; } = string.Empty;
    [JsonPropertyName("peer_name")] public string PeerName { get; set; } = string.Empty;
    [JsonPropertyName("is_video")] public bool IsVideo { get; set; }
    [JsonPropertyName("is_incoming")] public bool IsIncoming { get; set; }
    [JsonPropertyName("outcome")] public string Outcome { get; set; } = "completed";
    [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
    [JsonPropertyName("duration_secs")] public uint DurationSecs { get; set; }
}

public sealed class CallStateDto
{
    [JsonPropertyName("call_id")] public string CallId { get; set; } = string.Empty;
    [JsonPropertyName("chat_id")] public string ChatId { get; set; } = string.Empty;
    [JsonPropertyName("peer_name")] public string PeerName { get; set; } = string.Empty;
    [JsonPropertyName("is_video")] public bool IsVideo { get; set; }
    [JsonPropertyName("phase")] public string Phase { get; set; } = "ended";
    [JsonPropertyName("is_muted")] public bool Muted { get; set; }
    [JsonPropertyName("is_camera_enabled")] public bool IsCameraEnabled { get; set; }
    [JsonPropertyName("video_port")] public int? VideoPort { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("is_group_call")] public bool IsGroupCall { get; set; }
    [JsonPropertyName("participant_count")] public uint ParticipantCount { get; set; }
    [JsonPropertyName("participants")] public List<string>? Participants { get; set; }
}

public sealed class CommunitySubgroupDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("participant_count")] public uint ParticipantCount { get; set; }
    [JsonPropertyName("is_announcement")] public bool IsAnnouncement { get; set; }
    [JsonPropertyName("is_general")] public bool IsGeneral { get; set; }
    [JsonPropertyName("avatar_path")] public string? AvatarPath { get; set; }
}

public sealed class CommunityDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("participant_count")] public uint ParticipantCount { get; set; }
    [JsonPropertyName("avatar_path")] public string? AvatarPath { get; set; }
    [JsonPropertyName("subgroups")] public List<CommunitySubgroupDto> Subgroups { get; set; } = [];
}

public sealed class ChannelDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("subscriber_count")] public ulong SubscriberCount { get; set; }
    [JsonPropertyName("avatar_path")] public string? AvatarPath { get; set; }
}

public sealed class QuotedDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("sender_name")] public string SenderName { get; set; } = string.Empty;
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
}

public sealed class ReactionDto
{
    [JsonPropertyName("emoji")] public string Emoji { get; set; } = string.Empty;
    [JsonPropertyName("sender")] public string Sender { get; set; } = string.Empty;
    [JsonPropertyName("sender_name")] public string? SenderName { get; set; }
    [JsonPropertyName("from_me")] public bool FromMe { get; set; }
}

public sealed class PollOptionDto
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
    [JsonPropertyName("votes")] public uint Votes { get; set; }
    [JsonPropertyName("voted_by_me")] public bool VotedByMe { get; set; }
}

public sealed class PollDto
{
    [JsonPropertyName("question")] public string Question { get; set; } = string.Empty;
    [JsonPropertyName("allow_multiple")] public bool AllowMultiple { get; set; }
    [JsonPropertyName("total_votes")] public uint TotalVotes { get; set; }
    [JsonPropertyName("options")] public List<PollOptionDto> Options { get; set; } = [];
}

public sealed class MessageDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("chat_id")] public string ChatId { get; set; } = string.Empty;
    [JsonPropertyName("sender")] public string Sender { get; set; } = string.Empty;
    [JsonPropertyName("sender_name")] public string SenderName { get; set; } = string.Empty;
    [JsonPropertyName("from_me")] public bool FromMe { get; set; }
    [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = "text";
    [JsonPropertyName("status")] public string Status { get; set; } = "sent";
    [JsonPropertyName("quoted")] public QuotedDto? Quoted { get; set; }
    [JsonPropertyName("reactions")] public List<ReactionDto> Reactions { get; set; } = [];
    [JsonPropertyName("media_path")] public string? MediaPath { get; set; }
    [JsonPropertyName("media_mime")] public string? MediaMime { get; set; }
    [JsonPropertyName("media_filename")] public string? MediaFilename { get; set; }
    [JsonPropertyName("media_size")] public ulong? MediaSize { get; set; }
    [JsonPropertyName("media_duration_secs")] public uint? MediaDurationSecs { get; set; }
    [JsonPropertyName("is_edited")] public bool IsEdited { get; set; }
    [JsonPropertyName("is_starred")] public bool IsStarred { get; set; }
    [JsonPropertyName("has_downloadable_media")] public bool HasDownloadableMedia { get; set; }
    [JsonPropertyName("poll")] public PollDto? Poll { get; set; }
    [JsonPropertyName("latitude")] public double? Latitude { get; set; }
    [JsonPropertyName("longitude")] public double? Longitude { get; set; }
    [JsonPropertyName("location_name")] public string? LocationName { get; set; }
    [JsonPropertyName("location_address")] public string? LocationAddress { get; set; }
    [JsonPropertyName("is_deleted")] public bool IsDeleted { get; set; }
    [JsonPropertyName("link_title")] public string? LinkTitle { get; set; }
    [JsonPropertyName("link_description")] public string? LinkDescription { get; set; }
    [JsonPropertyName("link_url")] public string? LinkUrl { get; set; }
    [JsonPropertyName("link_thumb_path")] public string? LinkThumbPath { get; set; }
    [JsonPropertyName("is_view_once")] public bool IsViewOnce { get; set; }
    [JsonPropertyName("sticker_audio_path")] public string? StickerAudioPath { get; set; }
}

public sealed class StickerDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("send_path")] public string? SendPath { get; set; }
    [JsonPropertyName("audio_path")] public string? AudioPath { get; set; }
    [JsonPropertyName("is_favorite")] public bool IsFavorite { get; set; }
    [JsonPropertyName("is_recent")] public bool IsRecent { get; set; }
    [JsonPropertyName("is_received")] public bool IsReceived { get; set; }
    [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
}

public sealed class StatusUpdateDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("sender_jid")] public string SenderJid { get; set; } = string.Empty;
    [JsonPropertyName("sender_name")] public string SenderName { get; set; } = string.Empty;
    [JsonPropertyName("from_me")] public bool FromMe { get; set; }
    [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "text";
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
    [JsonPropertyName("media_path")] public string? MediaPath { get; set; }
    [JsonPropertyName("media_mime")] public string? MediaMime { get; set; }
    [JsonPropertyName("background_argb")] public uint? BackgroundArgb { get; set; }
    [JsonPropertyName("is_viewed")] public bool IsViewed { get; set; }
}

public sealed class MessageReceiptDto
{
    [JsonPropertyName("user_jid")] public string UserJid { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("delivered_ts")] public long? DeliveredTs { get; set; }
    [JsonPropertyName("read_ts")] public long? ReadTs { get; set; }
    [JsonPropertyName("played_ts")] public long? PlayedTs { get; set; }
}

public sealed class StorageStatsDto
{
    [JsonPropertyName("data_dir")] public string DataDir { get; set; } = string.Empty;
    [JsonPropertyName("archive_db_path")] public string ArchiveDbPath { get; set; } = string.Empty;
    [JsonPropertyName("downloads_dir")] public string DownloadsDir { get; set; } = string.Empty;
    [JsonPropertyName("archive_bytes")] public ulong ArchiveBytes { get; set; }
    [JsonPropertyName("session_bytes")] public ulong SessionBytes { get; set; }
    [JsonPropertyName("image_count")] public ulong ImageCount { get; set; }
    [JsonPropertyName("image_bytes")] public ulong ImageBytes { get; set; }
    [JsonPropertyName("video_count")] public ulong VideoCount { get; set; }
    [JsonPropertyName("video_bytes")] public ulong VideoBytes { get; set; }
    [JsonPropertyName("sticker_count")] public ulong StickerCount { get; set; }
    [JsonPropertyName("sticker_bytes")] public ulong StickerBytes { get; set; }
    [JsonPropertyName("audio_count")] public ulong AudioCount { get; set; }
    [JsonPropertyName("audio_bytes")] public ulong AudioBytes { get; set; }
    [JsonPropertyName("document_count")] public ulong DocumentCount { get; set; }
    [JsonPropertyName("document_bytes")] public ulong DocumentBytes { get; set; }
    [JsonPropertyName("other_count")] public ulong OtherCount { get; set; }
    [JsonPropertyName("other_bytes")] public ulong OtherBytes { get; set; }
    [JsonPropertyName("total_media_bytes")] public ulong TotalMediaBytes { get; set; }
    [JsonPropertyName("total_bytes")] public ulong TotalBytes { get; set; }
}

public sealed class StorageCategoryItem : ObservableObject
{
    public required string Label { get; init; }
    public required string Detail { get; init; }
    public double RatioPercent { get; init; }
    public required string IconGlyph { get; init; }
}

public sealed class ChatInfoDto
{
    [JsonPropertyName("chat_id")] public string ChatId { get; set; } = string.Empty;
    [JsonPropertyName("about")] public string? About { get; set; }
    [JsonPropertyName("is_business")] public bool IsBusiness { get; set; }
    [JsonPropertyName("verified_name")] public string? VerifiedName { get; set; }
    [JsonPropertyName("message_count")] public ulong MessageCount { get; set; }
    [JsonPropertyName("media_count")] public ulong MediaCount { get; set; }
    [JsonPropertyName("media_bytes")] public ulong MediaBytes { get; set; }
    [JsonPropertyName("shared_media")] public List<MessageDto> SharedMedia { get; set; } = [];
    [JsonPropertyName("shared_docs")] public List<MessageDto> SharedDocs { get; set; } = [];
    [JsonPropertyName("shared_links")] public List<MessageDto> SharedLinks { get; set; } = [];
    [JsonPropertyName("common_groups")] public List<ChatDto> CommonGroups { get; set; } = [];
    [JsonPropertyName("creation_time")] public long? CreationTime { get; set; }
    [JsonPropertyName("is_locked")] public bool IsLocked { get; set; }
    [JsonPropertyName("is_announcement")] public bool IsAnnouncement { get; set; }
    [JsonPropertyName("is_me_admin")] public bool IsMeAdmin { get; set; }
}

public sealed class SharedLinkItem : ObservableObject
{
    public required string Title { get; init; }
    public required string Url { get; init; }
    public required string Subtitle { get; init; }
}

public sealed partial class TypingParticipantItem : ObservableObject
{
    public string SenderJid { get; init; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Activity { get; set; } = "typing";

    public string Initials => MessageItem.ComputeInitials(DisplayName);
    public SolidColorBrush ColorBrush => MessageItem.GetSenderBrush(!string.IsNullOrWhiteSpace(SenderJid) ? SenderJid : DisplayName);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvatarImage))]
    [NotifyPropertyChangedFor(nameof(HasAvatarImage))]
    public partial string? AvatarPath { get; set; }

    public ImageSource? AvatarImage => Helpers.ImageCache.GetOrLoad(AvatarPath, decodePixelWidth: 64, autoPlay: false);
    public bool HasAvatarImage => !string.IsNullOrWhiteSpace(AvatarPath) && File.Exists(AvatarPath);
}

public sealed class CoreEventEnvelope
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("qr")] public string? Qr { get; set; }
    [JsonPropertyName("pair_code")] public string? PairCode { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("me_jid")] public string? MeJid { get; set; }
    [JsonPropertyName("me_name")] public string? MeName { get; set; }
    [JsonPropertyName("chats")] public List<ChatDto>? Chats { get; set; }
    [JsonPropertyName("chat")] public ChatDto? Chat { get; set; }
    [JsonPropertyName("chat_id")] public string? ChatId { get; set; }
    [JsonPropertyName("avatar_path")] public string? AvatarPath { get; set; }
    [JsonPropertyName("messages")] public List<MessageDto>? Messages { get; set; }
    [JsonPropertyName("prepend")] public bool Prepend { get; set; }
    [JsonPropertyName("has_more")] public bool HasMore { get; set; }
    [JsonPropertyName("message")] public MessageDto? Message { get; set; }
    [JsonPropertyName("message_id")] public string? MessageId { get; set; }
    [JsonPropertyName("preview")] public string? Preview { get; set; }
    [JsonPropertyName("query")] public string? Query { get; set; }
    [JsonPropertyName("results")] public List<MessageDto>? Results { get; set; }
    [JsonPropertyName("calls")] public List<CallEntryDto>? Calls { get; set; }
    [JsonPropertyName("call")] public CallStateDto? Call { get; set; }
    [JsonPropertyName("communities")] public List<CommunityDto>? Communities { get; set; }
    [JsonPropertyName("channels")] public List<ChannelDto>? Channels { get; set; }
    [JsonPropertyName("channel_id")] public string? ChannelId { get; set; }
    [JsonPropertyName("notify")] public bool Notify { get; set; }
    [JsonPropertyName("preview_path")] public string? PreviewPath { get; set; }
    [JsonPropertyName("sender")] public string? Sender { get; set; }
    [JsonPropertyName("sender_name")] public string? SenderName { get; set; }
    [JsonPropertyName("activity")] public string? Activity { get; set; }
    [JsonPropertyName("online")] public bool Online { get; set; }
    [JsonPropertyName("last_seen")] public long? LastSeen { get; set; }
    [JsonPropertyName("contacts")] public List<ContactDto>? Contacts { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("participants")] public List<GroupMemberDto>? Participants { get; set; }
    [JsonPropertyName("receipts")] public List<MessageReceiptDto>? Receipts { get; set; }
    [JsonPropertyName("stickers")] public List<StickerDto>? Stickers { get; set; }
    [JsonPropertyName("statuses")] public List<StatusUpdateDto>? Statuses { get; set; }
    [JsonIgnore] public StatusUpdateDto? StatusItem { get; set; }
    [JsonPropertyName("progress")] public int Progress { get; set; }
    [JsonPropertyName("stats")] public StorageStatsDto? Stats { get; set; }
    [JsonPropertyName("freed_bytes")] public ulong FreedBytes { get; set; }
    [JsonPropertyName("info")] public ChatInfoDto? ChatInfo { get; set; }
    [JsonPropertyName("link")] public string? Link { get; set; }
    [JsonPropertyName("last")] public string? PrivacyLast { get; set; }
    [JsonPropertyName("profile")] public string? PrivacyProfile { get; set; }
    [JsonPropertyName("group_add")] public string? PrivacyGroupAdd { get; set; }
    [JsonPropertyName("read_receipts")] public string? PrivacyReadReceipts { get; set; }
    [JsonPropertyName("me_about")] public string? MeAbout { get; set; }
    [JsonIgnore] public string? PrivacyOnline { get; set; }
    [JsonPropertyName("microphones")] public List<string>? Microphones { get; set; }
    [JsonPropertyName("speakers")] public List<string>? Speakers { get; set; }
    [JsonPropertyName("added_count")] public int AddedCount { get; set; }
    [JsonPropertyName("name")] public string? ProfileName { get; set; }
    [JsonPropertyName("about")] public string? ProfileAbout { get; set; }
    [JsonPropertyName("pack_name")] public string? PackName { get; set; }
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("output_path")] public string? OutputPath { get; set; }
    [JsonPropertyName("message_count")] public int MessageCount { get; set; }
    [JsonPropertyName("media_count")] public int MediaCount { get; set; }
    [JsonIgnore] public string? NoticeText { get; set; }
}
