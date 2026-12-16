using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI;
using ZapWin.Models;
using ZapWin.Services;

namespace ZapWin.ViewModels;

public enum NavSection
{
    Chats,
    Unread,
    Archived,
    Calls,
    Statuses,
    Starred,
    Communities,
    Link,
    Settings,
    Wallpaper
}

public sealed partial class MainPageViewModel : ObservableObject, IDisposable
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    private readonly CoreBridgeService _core = new();
    private readonly NotificationService _notifications = new();
    private readonly AudioPlayerService _audio = new();
    private readonly VoiceRecorderService _recorder = new();
    private readonly VideoCallService _videoCall = new();
    private readonly GifSearchService _gifs = new();
    private readonly TrayAndBadgeService _tray = new();
    private readonly AccountAndSettingsService _settings = new();
    private readonly Dictionary<string, List<MessageDto>> _demoMessages = [];
    private readonly Dictionary<string, List<MessageDto>> _demoChannelMessages = [];
    private sealed record ActiveTypingEntry(string SenderJid, string DisplayName, string Activity, DateTimeOffset ExpiresAt);

    private readonly Dictionary<string, Dictionary<string, ActiveTypingEntry>> _typingByChat = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _chatDrafts = [];
    private readonly Dictionary<string, string> _avatarCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _requestedAvatarIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (IncomingNotificationPayload Payload, DateTimeOffset CreatedAt)> _pendingNotificationToasts = new(StringComparer.Ordinal);
    private readonly RichPreviewService _richPreview = new();
    private readonly AutoUpdateService _updater = new();
    private AppUpdateInfo? _pendingUpdate;
    private LocalTranslationService? _translator;
    private string? _pendingAutoPlayMessageId;
    private string? _pendingOpenDocumentId;
    private List<StickerDto> _rawSyncedStickers = [];
    private TaskCompletionSource<List<MessageReceiptDto>>? _pendingReceiptsTcs;
    private string? _pendingReceiptsMsgId;
    private readonly List<CallEntryDto> _demoCalls = [];
    private readonly List<ChatItem> _allChats = [];
    private readonly ConcurrentQueue<CoreEventEnvelope> _eventQueue = new();
    private int _eventDrainScheduled;
    private bool _deferChatListRefresh;
    private bool _chatListRefreshDirty;
    private readonly HashSet<string> _autoDownloadRequestedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _markedPlayedMessageIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _phoneHistoryExhaustedChats = new(StringComparer.Ordinal);
    private readonly List<CameraDeviceInfo> _cameraDevices = [];
    private bool _isRequestingPhoneHistory;
    private bool _isSyncingAudioVideoDevices;
    private bool _isSyncingGroupPermissions;
    private int _noticeGeneration;
    private CancellationTokenSource? _chatSwitchCts;
    private Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _callTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _typingTimer;
    private DateTimeOffset? _callConnectedAt;
    private DateTimeOffset _lastOutgoingTypingSent = DateTimeOffset.MinValue;
    private string? _lastOutgoingTypingChatId;
    private string? _lastDraftChatId;
    private int? _activeVideoPort;
    private bool _isRefreshingChats;
    private bool _isRestoringDraft;
    private bool _isSyncingDisappearing;
    private bool _isSyncingStartup;
    private bool _settingsLoaded;
    private bool _isEffectiveDarkTheme;
    private bool _disposed;

    public event Action<bool>? ScrollToBottomRequested;
    public event Action<MessageItem>? ScrollToMessageRequested;
    public event Action<bool>? TypingBubbleVisibilityChanged;
    public event Action? LanguageChanged;

    [ObservableProperty]
    public partial bool IsCheckingUpdates { get; set; }

    [ObservableProperty]
    public partial bool IsDownloadingUpdate { get; set; }

    [ObservableProperty]
    public partial double UpdateDownloadProgress { get; set; }

    [ObservableProperty]
    public partial bool HasAvailableUpdate { get; set; }

    [ObservableProperty]
    public partial bool IsUpdateBannerDismissed { get; set; }

    [ObservableProperty]
    public partial string AvailableUpdateVersionTag { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UpdateStatusText { get; set; } = $"ZapWin v{AutoUpdateService.CurrentVersionString}";

    public bool CanCheckForUpdates => !IsCheckingUpdates && !IsDownloadingUpdate;
    public bool ShowUpdateBanner => HasAvailableUpdate && !IsUpdateBannerDismissed;
    public string UpdateBannerTitle => Loc.IsEnglish
        ? $"ZapWin {AvailableUpdateVersionTag} is available"
        : $"Nueva versión {AvailableUpdateVersionTag} disponible";

    partial void OnIsCheckingUpdatesChanged(bool value) => OnPropertyChanged(nameof(CanCheckForUpdates));
    partial void OnIsDownloadingUpdateChanged(bool value) => OnPropertyChanged(nameof(CanCheckForUpdates));
    partial void OnHasAvailableUpdateChanged(bool value) => OnPropertyChanged(nameof(ShowUpdateBanner));
    partial void OnIsUpdateBannerDismissedChanged(bool value) => OnPropertyChanged(nameof(ShowUpdateBanner));
    partial void OnAvailableUpdateVersionTagChanged(string value) => OnPropertyChanged(nameof(UpdateBannerTitle));

    [RelayCommand]
    private void DismissUpdateBanner() => IsUpdateBannerDismissed = true;

    private async Task CheckForUpdatesBackgroundAsync()
    {
        try
        {
            await Task.Delay(4000);
            while (!_disposed)
            {
                if (!IsDemoMode && !IsDownloadingUpdate)
                {
                    var (update, _) = await _updater.CheckForUpdateAsync();
                    if (update is not null && !_disposed)
                    {
                        RunOnUi(() =>
                        {
                            bool isNewerTag = !string.Equals(_pendingUpdate?.VersionTag, update.VersionTag, StringComparison.OrdinalIgnoreCase);
                            _pendingUpdate = update;
                            AvailableUpdateVersionTag = update.VersionTag;
                            if (isNewerTag)
                            {
                                IsUpdateBannerDismissed = false;
                            }
                            HasAvailableUpdate = true;
                            UpdateStatusText = Loc.IsEnglish
                                ? $"New version {update.VersionTag} available (current: v{AutoUpdateService.CurrentVersionString})"
                                : $"Nueva versión {update.VersionTag} disponible (actual: v{AutoUpdateService.CurrentVersionString})";
                        });
                    }
                }
                await Task.Delay(TimeSpan.FromHours(4));
            }
        }
        catch { }
    }

    [RelayCommand]
    public async Task CheckForUpdatesAsync()
    {
        if (IsCheckingUpdates || IsDownloadingUpdate) return;
        IsCheckingUpdates = true;
        UpdateStatusText = Loc.T("Comprobando actualizaciones…");
        try
        {
            var (update, error) = await _updater.CheckForUpdateAsync();
            if (update is not null)
            {
                _pendingUpdate = update;
                AvailableUpdateVersionTag = update.VersionTag;
                IsUpdateBannerDismissed = false;
                HasAvailableUpdate = true;
                UpdateStatusText = Loc.IsEnglish
                    ? $"New version {update.VersionTag} available (current: v{AutoUpdateService.CurrentVersionString})"
                    : $"Nueva versión {update.VersionTag} disponible (actual: v{AutoUpdateService.CurrentVersionString})";
            }
            else if (!string.IsNullOrEmpty(error))
            {
                HasAvailableUpdate = false;
                UpdateStatusText = Loc.IsEnglish
                    ? $"Could not check for updates ({error})"
                    : $"No se pudieron comprobar actualizaciones ({error})";
            }
            else
            {
                HasAvailableUpdate = false;
                UpdateStatusText = $"{Loc.T("Ya tienes la última versión")} (v{AutoUpdateService.CurrentVersionString})";
            }
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    [RelayCommand]
    public async Task InstallAvailableUpdateAsync()
    {
        if (_pendingUpdate is null || IsDownloadingUpdate) return;
        IsDownloadingUpdate = true;
        UpdateDownloadProgress = 0;
        UpdateStatusText = Loc.IsEnglish
            ? $"Downloading {_pendingUpdate.VersionTag}…"
            : $"Descargando {_pendingUpdate.VersionTag}…";
        try
        {
            var progress = new Progress<double>(p =>
            {
                RunOnUi(() =>
                {
                    UpdateDownloadProgress = Math.Round(p * 100.0, 1);
                    UpdateStatusText = Loc.IsEnglish
                        ? $"Downloading {_pendingUpdate.VersionTag}… {(int)UpdateDownloadProgress}%"
                        : $"Descargando {_pendingUpdate.VersionTag}… {(int)UpdateDownloadProgress}%";
                });
            });
            var (ok, err) = await _updater.DownloadAndInstallAsync(_pendingUpdate, progress);
            if (ok)
            {
                UpdateStatusText = Loc.IsEnglish
                    ? "Installing update and restarting…"
                    : "Instalando actualización y reiniciando…";
                await Task.Delay(400);
                ExitApplicationRequested?.Invoke();
            }
            else
            {
                UpdateStatusText = Loc.IsEnglish
                    ? $"Update failed: {err}"
                    : $"Error al actualizar: {err}";
            }
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    [ObservableProperty]
    public partial int SelectedLanguageIndex { get; set; }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        var code = value switch
        {
            1 => "es",
            2 => "en",
            _ => "system"
        };
        Loc.SetLanguage(code);
        if (_settingsLoaded)
        {
            _settings.Data.Language = code;
            _settings.Save();
        }
        OnPropertyChanged(nameof(SelectedChatSubtitle));
        OnPropertyChanged(nameof(TitleBarSubtitle));
        OnPropertyChanged(nameof(LoadOlderButtonText));
        OnPropertyChanged(nameof(SelectedChatBlockButtonText));
        OnPropertyChanged(nameof(SelectedChatMuteButtonText));
        OnPropertyChanged(nameof(SelectedChatPinButtonText));
        OnPropertyChanged(nameof(SelectedChatFavoriteButtonText));
        OnPropertyChanged(nameof(SelectedChatArchiveButtonText));
        UpdateProxyStatusNote();
        RefreshLocalizedDefaultDeviceLabels();
        foreach (var c in _allChats) c.NotifyLocalizationChanged();
        foreach (var m in SelectedGroupMembers) m.NotifyLocalizationChanged();
        PendingAttachment?.NotifyLocalizationChanged();
        LanguageChanged?.Invoke();
    }

    public ObservableCollection<TypingParticipantItem> SelectedChatTypers { get; } = [];
    public bool ShowTypingBubble => SelectedChat is not null && SelectedChatTypers.Count > 0;
    public bool ShowTypingGroupAvatars => SelectedChat?.IsGroup == true && SelectedChatTypers.Count > 0;
    public bool ShowTypingDots => SelectedChatTypers.Any(t => !string.Equals(t.Activity, "recording", StringComparison.OrdinalIgnoreCase));
    public bool ShowTypingMic => SelectedChatTypers.Any(t => string.Equals(t.Activity, "recording", StringComparison.OrdinalIgnoreCase));
    public event Action<ElementTheme>? ThemeChangeRequested;
    public event Action<string, double>? WindowMaterialChangeRequested;
    public event Action<double>? AcrylicOpacityChangeRequested;
    public event Action? BringWindowToFrontRequested;
    public event Action? ExitApplicationRequested;
    public event Action<string?>? LightboxVideoSourceChanged;
    public event Action<int, int, byte[]>? LocalVideoFrameReady;
    public event Action<int, int, byte[]>? RemoteVideoFrameReady;

    public ObservableCollection<ChatItem> FilteredChats { get; } = [];
    public ObservableCollection<MessageItem> Messages { get; } = [];
    public ObservableCollection<SearchResultItem> MessageSearchResults { get; } = [];
    public ObservableCollection<SearchResultItem> GlobalMessageSearchResults { get; } = [];
    public ObservableCollection<AccountProfile> Accounts { get; } = [];
    public ObservableCollection<CallEntryItem> CallHistory { get; } = [];
    public ObservableCollection<MessageItem> StarredMessages { get; } = [];
    public ObservableCollection<CommunityItem> Communities { get; } = [];
    public ObservableCollection<CommunityItem> FilteredCommunities { get; } = [];
    public ObservableCollection<ChannelItem> Channels { get; } = [];
    public ObservableCollection<ChannelItem> FilteredChannels { get; } = [];
    public ObservableCollection<MessageItem> ChannelMessages { get; } = [];
    public ObservableCollection<MessageItem> SharedMediaItems { get; } = [];
    public ObservableCollection<MessageItem> InfoMediaPhotos { get; } = [];
    public ObservableCollection<MessageItem> InfoMediaDocs { get; } = [];
    public ObservableCollection<SharedLinkItem> InfoMediaLinks { get; } = [];
    public ObservableCollection<ChatItem> CommonGroups { get; } = [];
    public ObservableCollection<StorageCategoryItem> StorageCategories { get; } = [];
    public ObservableCollection<StickerPackItem> StickerPack { get; } = [];
    public ObservableCollection<StickerPackItem> SyncedStickers { get; } = [];
    public ObservableCollection<StickerPackItem> ActiveCategoryStickers { get; } = [];
    public ObservableCollection<EmojiEntry> RecentEmojis { get; } = [];
    public ObservableCollection<EmojiEntry> EmojiEntries { get; } = [];
    public ObservableCollection<EmojiEntry> ReactionPickerEmojis { get; } = [];
    public ObservableCollection<GifPickerItem> GifResults { get; } = [];
    public ObservableCollection<StatusStoryItem> StatusStories { get; } = [];
    public ObservableCollection<ContactItem> Contacts { get; } = [];
    public ObservableCollection<GroupMemberItem> SelectedGroupMembers { get; } = [];
    public ObservableCollection<GroupMemberItem> FilteredGroupMembers { get; } = [];

    [ObservableProperty]
    public partial string GroupMemberSearchQuery { get; set; } = string.Empty;

    partial void OnGroupMemberSearchQueryChanged(string value) => RebuildFilteredGroupMembers();

    private void RebuildFilteredGroupMembers()
    {
        var q = (GroupMemberSearchQuery ?? string.Empty).Trim();
        FilteredGroupMembers.Clear();
        foreach (var m in SelectedGroupMembers)
        {
            if (string.IsNullOrEmpty(q)
                || m.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || m.PhoneLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                || m.Jid.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredGroupMembers.Add(m);
            }
        }
    }
    public ObservableCollection<GroupMemberItem> MentionSuggestions { get; } = [];
    public ObservableCollection<WallpaperSwatchItem> WallpaperSwatches { get; } = [];
    public ObservableCollection<ReactionFilterTabItem> ReactionPopupTabs { get; } = [];
    public ObservableCollection<ReactionDetailItem> ReactionPopupItems { get; } = [];

    [ObservableProperty]
    public partial string ReactionPopupTitle { get; set; } = "Reacciones";

    [ObservableProperty]
    public partial bool ShowReactionPopupTabs { get; set; }

    private MessageItem? _reactionPopupMessage;
    private string _reactionPopupActiveFilter = string.Empty;

    private readonly Dictionary<string, string> _pendingMentions = new(StringComparer.OrdinalIgnoreCase);
    private int _mentionTriggerIndex = -1;
    private int _mentionQueryLength;

    [ObservableProperty]
    public partial bool IsMentionPopupOpen { get; set; }

    [ObservableProperty]
    public partial int SelectedMentionIndex { get; set; } = -1;

    [ObservableProperty]
    public partial bool IsDemoMode { get; set; }

    [ObservableProperty]
    public partial ConnectionPhase ConnectionState { get; set; } = ConnectionPhase.Starting;

    [ObservableProperty]
    public partial string StatusSummary { get; set; } = "Iniciando motor nativo…";

    [ObservableProperty]
    public partial string TitleBarSubtitle { get; set; } = "Iniciando…";

    [ObservableProperty]
    public partial string MeDisplayName { get; set; } = "Sin vincular";

    [ObservableProperty]
    public partial string MeJid { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ImageSource? MeAvatarImage { get; set; }

    [ObservableProperty]
    public partial string MeAbout { get; set; } = string.Empty;

    public bool HasMeAbout => !string.IsNullOrWhiteSpace(MeAbout);
    partial void OnMeAboutChanged(string value) => OnPropertyChanged(nameof(HasMeAbout));

    private string _meRawJid = string.Empty;
    private bool _isSyncingAccountPrivacy;

    public double SavedChatListWidth
    {
        get => _settings.Data.ChatListWidth is >= 240 and <= 560 ? _settings.Data.ChatListWidth.Value : 336.0;
        set
        {
            var clamped = Math.Clamp(value, 240.0, 560.0);
            _settings.Data.ChatListWidth = Math.Round(clamped);
            _settings.Save();
        }
    }

    public static IReadOnlyList<(string Glyph, string Name, string Category)> AllEmojis => FullEmojiCatalog;

    [ObservableProperty]
    public partial string ActiveAccountLabel { get; set; } = "Principal";

    [ObservableProperty]
    public partial string ActiveAccountInitials { get; set; } = "PR";

    [ObservableProperty]
    public partial int SyncProgress { get; set; }

    [ObservableProperty]
    public partial bool IsSyncing { get; set; }

    [ObservableProperty]
    public partial BitmapImage? QrImage { get; set; }

    [ObservableProperty]
    public partial bool IsWaitingForQr { get; set; }

    [ObservableProperty]
    public partial string PairCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PhoneNumberInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool UsePhonePairing { get; set; }

    [ObservableProperty]
    public partial string ErrorBannerMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial string NoticeBannerMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasNotice { get; set; }

    [ObservableProperty]
    public partial string MyProfileNameEdit { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MyProfileAboutEdit { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSavingMyProfile { get; set; }

    [ObservableProperty]
    public partial string ProxyUrlInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProxyStatusNote { get; set; } = "Conexión directa (sin proxy)";

    public ObservableCollection<string> AvailableMicrophones { get; } = ["Predeterminado del sistema"];
    public ObservableCollection<string> AvailableSpeakers { get; } = ["Predeterminado del sistema"];
    public ObservableCollection<string> AvailableCameras { get; } = ["Predeterminada del sistema"];

    [ObservableProperty]
    public partial int SelectedMicrophoneIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedSpeakerIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedCameraIndex { get; set; }

    [ObservableProperty]
    public partial bool IsSelectedGroupLocked { get; set; }

    [ObservableProperty]
    public partial bool IsSelectedGroupAnnouncement { get; set; }

    [ObservableProperty]
    public partial bool ActiveCallIsGroup { get; set; }

    [ObservableProperty]
    public partial int ActiveCallParticipantCount { get; set; }

    [ObservableProperty]
    public partial string ActiveCallParticipantsSummary { get; set; } = string.Empty;

    public bool HasActiveCallParticipantsSummary => !string.IsNullOrWhiteSpace(ActiveCallParticipantsSummary);

    [ObservableProperty]
    public partial NavSection ActiveSection { get; set; } = NavSection.Chats;

    [ObservableProperty]
    public partial int SelectedFilterIndex { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int TotalUnreadCount { get; set; }

    [ObservableProperty]
    public partial ChatItem? SelectedChat { get; set; }

    [ObservableProperty]
    public partial string ComposerText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial QuotedPreview? ReplyingTo { get; set; }

    [ObservableProperty]
    public partial MessageItem? EditingMessage { get; set; }

    [ObservableProperty]
    public partial PendingAttachment? PendingAttachment { get; set; }

    [ObservableProperty]
    public partial bool? IsSendViewOnceChecked { get; set; } = false;

    [ObservableProperty]
    public partial bool IsRecordingVoice { get; set; }

    [ObservableProperty]
    public partial bool IsVoiceRecorderPaused { get; set; }

    [ObservableProperty]
    public partial bool IsVoiceRecorderStopped { get; set; }

    [ObservableProperty]
    public partial bool IsVoicePreviewPlaying { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<float>? VoiceWaveformPeaks { get; set; }

    [ObservableProperty]
    public partial int VoiceWaveformRevision { get; set; }

    [ObservableProperty]
    public partial double VoicePreviewProgress { get; set; }

    [ObservableProperty]
    public partial string RecordingDurationText { get; set; } = "0:00";

    public bool IsVoiceRecorderLive => IsRecordingVoice && !IsVoiceRecorderPaused && !IsVoiceRecorderStopped;
    public bool IsVoiceRecorderReview => IsRecordingVoice && (IsVoiceRecorderPaused || IsVoiceRecorderStopped);
    public bool CanResumeVoiceRecording => IsRecordingVoice && IsVoiceRecorderPaused;
    public bool CanStopVoiceRecording => IsRecordingVoice && !IsVoiceRecorderStopped;
    public string VoicePreviewPlayGlyph => IsVoicePreviewPlaying ? "\uE769" : "\uE768";

    [ObservableProperty]
    public partial bool IsChatSearchOpen { get; set; }

    [ObservableProperty]
    public partial string ChatSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLightboxOpen { get; set; }

    [ObservableProperty]
    public partial ImageSource? LightboxImage { get; set; }

    [ObservableProperty]
    public partial string LightboxCaption { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? LightboxFilePath { get; set; }

    [ObservableProperty]
    public partial bool IsLightboxVideo { get; set; }

    // --- Phase 4: Info Drawer, Pagination & VoIP Calls ---
    [ObservableProperty]
    public partial bool IsInfoPaneOpen { get; set; }

    [ObservableProperty]
    public partial bool IsInfoPaneCompactOverlay { get; set; }

    [ObservableProperty]
    public partial int ActiveSearchResultIndex { get; set; } = -1;

    private string? _pendingJumpMessageId;
    private string? _nextChatJumpMessageId;
    private int _pendingJumpAttempts;
    private CancellationTokenSource? _globalSearchCts;

    [ObservableProperty]
    public partial bool IsGlobalMessageSearching { get; set; }

    public bool IsMainSearchActive => !string.IsNullOrWhiteSpace(SearchQuery);
    public bool HasFilteredChats => FilteredChats.Count > 0;
    public bool HasGlobalMessageResults => GlobalMessageSearchResults.Count > 0;
    public bool ShowGlobalChatsSection => IsMainSearchActive && HasFilteredChats;
    public bool ShowGlobalMessagesSection => IsMainSearchActive && (HasGlobalMessageResults || IsGlobalMessageSearching);
    public bool ShowGlobalSearchDivider => ShowGlobalChatsSection && ShowGlobalMessagesSection;
    public bool ShowGlobalSearchHint => IsMainSearchActive && SearchQuery.Trim().Length < 2;
    public bool ShowGlobalSearchEmptyState => IsMainSearchActive && SearchQuery.Trim().Length >= 2 && !HasFilteredChats && !HasGlobalMessageResults && !IsGlobalMessageSearching;
    public string GlobalChatsSectionHeader => $"CHATS ({FilteredChats.Count})";
    public string GlobalMessagesSectionHeader => $"MENSAJES ({GlobalMessageSearchResults.Count})";

    partial void OnIsGlobalMessageSearchingChanged(bool value) => NotifyGlobalSearchStateChanged();

    private void NotifyGlobalSearchStateChanged()
    {
        OnPropertyChanged(nameof(IsMainSearchActive));
        OnPropertyChanged(nameof(HasFilteredChats));
        OnPropertyChanged(nameof(HasGlobalMessageResults));
        OnPropertyChanged(nameof(ShowGlobalChatsSection));
        OnPropertyChanged(nameof(ShowGlobalMessagesSection));
        OnPropertyChanged(nameof(ShowGlobalSearchDivider));
        OnPropertyChanged(nameof(ShowGlobalSearchHint));
        OnPropertyChanged(nameof(ShowGlobalSearchEmptyState));
        OnPropertyChanged(nameof(GlobalChatsSectionHeader));
        OnPropertyChanged(nameof(GlobalMessagesSectionHeader));
    }

    [ObservableProperty]
    public partial bool HasMoreOlderMessages { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingOlderMessages { get; set; }

    [ObservableProperty]
    public partial bool ShowScrollToBottomButton { get; set; }

    public bool CanRequestPhoneOlderHistory =>
        !IsDemoMode &&
        IsLiveConnected &&
        SelectedChat is not null &&
        !IsNonChatBroadcastOrChannel(SelectedChat.Id) &&
        Messages.Count > 0 &&
        !HasMoreOlderMessages &&
        !_phoneHistoryExhaustedChats.Contains(SelectedChat.Id);

    public bool ShowLoadOlderHeaderButton => HasMoreOlderMessages || CanRequestPhoneOlderHistory || IsLoadingOlderMessages;

    public string LoadOlderButtonText => Loc.T(IsLoadingOlderMessages
        ? (_isRequestingPhoneHistory ? "Solicitando historial anterior al teléfono…" : "Cargando mensajes anteriores…")
        : (HasMoreOlderMessages ? "Cargar mensajes anteriores" : "Solicitar mensajes anteriores al teléfono"));

    [ObservableProperty]
    public partial int SelectedChatDisappearingIndex { get; set; }

    [ObservableProperty]
    public partial string ActiveCallId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActiveCallChatId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActiveCallPeerName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActiveCallPhase { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ActiveCallIsVideo { get; set; }

    [ObservableProperty]
    public partial bool IsCallMuted { get; set; }

    [ObservableProperty]
    public partial bool IsCallCameraEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool HasRemoteVideoFrame { get; set; }

    [ObservableProperty]
    public partial bool HasLocalVideoFrame { get; set; }

    [ObservableProperty]
    public partial string CameraStatusText { get; set; } = "Tu cámara";

    [ObservableProperty]
    public partial bool IsCallScreenSharing { get; set; }

    [ObservableProperty]
    public partial string ScreenShareTargetName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EmojiSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedEmojiCategory { get; set; } = "Todas";

    [ObservableProperty]
    public partial string ReactionEmojiSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedReactionEmojiCategory { get; set; } = "Todas";

    [ObservableProperty]
    public partial int SelectedStickerSubTabIndex { get; set; } = 0;

    [ObservableProperty]
    public partial string GifSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string GifStatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string KlipyApiKey { get; set; } = string.Empty;

    public bool HasKlipyApiKey => !string.IsNullOrWhiteSpace(KlipyApiKey);
    public bool HasGifStatusMessage => !string.IsNullOrWhiteSpace(GifStatusMessage);

    [ObservableProperty]
    public partial bool IsSearchingGifs { get; set; }

    [ObservableProperty]
    public partial StatusStoryItem? ActiveStatusStory { get; set; }

    [ObservableProperty]
    public partial string CallElapsedText { get; set; } = "00:00";

    [ObservableProperty]
    public partial int CommunitiesSubTabIndex { get; set; }

    [ObservableProperty]
    public partial string CommunitiesSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial CommunityItem? SelectedCommunityOverview { get; set; }

    [ObservableProperty]
    public partial bool IsFormatToolbarOpen { get; set; }

    [ObservableProperty]
    public partial bool AutoTranslateIncoming { get; set; }

    [ObservableProperty]
    public partial int TranslationTargetLangIndex { get; set; }

    [ObservableProperty]
    public partial string DownloadedTranslationModelsSummary { get; set; } = "Sin modelos locales descargados todavía";

    [ObservableProperty]
    public partial bool HasDownloadedTranslationModels { get; set; }

    [ObservableProperty]
    public partial ChannelItem? SelectedChannel { get; set; }

    [ObservableProperty]
    public partial string SelectedGroupDescription { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? PinnedMessageId { get; set; }

    [ObservableProperty]
    public partial string PinnedMessageSender { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PinnedMessagePreview { get; set; } = string.Empty;

    public bool HasPinnedMessage => !string.IsNullOrEmpty(PinnedMessageId);

    partial void OnPinnedMessageIdChanged(string? value) => OnPropertyChanged(nameof(HasPinnedMessage));

    [ObservableProperty]
    public partial string SelectedChatAbout { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedChatBusinessBadge { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedChatStatsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedGroupMetaText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedGroupInviteLink { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSelectedChatMeAdmin { get; set; }

    [ObservableProperty]
    public partial int InfoMediaTabIndex { get; set; }

    public bool HasSelectedChatAbout => !string.IsNullOrWhiteSpace(SelectedChatAbout);
    public bool HasSelectedChatBusinessBadge => !string.IsNullOrWhiteSpace(SelectedChatBusinessBadge);
    public bool HasSelectedChatStats => !string.IsNullOrWhiteSpace(SelectedChatStatsText);
    public bool HasSelectedGroupMeta => !string.IsNullOrWhiteSpace(SelectedGroupMetaText);
    public bool HasSelectedGroupInviteLink => !string.IsNullOrWhiteSpace(SelectedGroupInviteLink);
    public string SelectedGroupMembersHeader => SelectedGroupMembers.Count > 0
        ? $"Participantes ({SelectedGroupMembers.Count})"
        : "Participantes";
    public bool ShowInfoMediaTab => InfoMediaTabIndex == 0;
    public bool ShowInfoDocsTab => InfoMediaTabIndex == 1;
    public bool ShowInfoLinksTab => InfoMediaTabIndex == 2;
    public bool HasInfoMediaPhotos => InfoMediaPhotos.Count > 0;
    public bool HasInfoMediaDocs => InfoMediaDocs.Count > 0;
    public bool HasInfoMediaLinks => InfoMediaLinks.Count > 0;
    public bool HasCommonGroups => CommonGroups.Count > 0;
    public bool ShowCommonGroupsSection => SelectedChat is { IsGroup: false } && CommonGroups.Count > 0;

    [ObservableProperty]
    public partial string SettingsSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool EnterSends { get; set; } = true;

    [ObservableProperty]
    public partial bool AutoDownloadMedia { get; set; } = true;

    [ObservableProperty]
    public partial bool KeepChatsArchived { get; set; } = true;

    [ObservableProperty]
    public partial bool SendReadReceipts { get; set; } = true;

    [ObservableProperty]
    public partial bool SendTypingIndicator { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowNotificationPreview { get; set; } = true;

    [ObservableProperty]
    public partial string DownloadFolderPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasCustomDownloadFolder { get; set; }

    [ObservableProperty]
    public partial string ArchiveDbPathDisplay { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CrashLogPathDisplay { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StorageTotalSummary { get; set; } = "Pulsa «Analizar» para calcular el espacio ocupado.";

    [ObservableProperty]
    public partial string StorageMediaSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsMeasuringStorage { get; set; }

    [ObservableProperty]
    public partial bool IsClearingStorage { get; set; }

    [ObservableProperty]
    public partial bool CanClearMediaCache { get; set; }

    [ObservableProperty]
    public partial bool HasStorageCategories { get; set; }

    [ObservableProperty]
    public partial bool IsAccountPrivacyLoaded { get; set; }

    [ObservableProperty]
    public partial string AccountPrivacyNote { get; set; } = "Conéctate a WhatsApp para ver y modificar la privacidad de tu cuenta.";

    [ObservableProperty]
    public partial int PrivacyLastIndex { get; set; }

    [ObservableProperty]
    public partial int PrivacyOnlineIndex { get; set; }

    [ObservableProperty]
    public partial int PrivacyProfileIndex { get; set; }

    [ObservableProperty]
    public partial int PrivacyStatusIndex { get; set; }

    [ObservableProperty]
    public partial int PrivacyGroupAddIndex { get; set; }

    [ObservableProperty]
    public partial bool PrivacyReadReceiptsOn { get; set; } = true;

    public bool CanEditAccountPrivacy => IsLiveConnected && IsAccountPrivacyLoaded;
    public int BlockedContactsCount => _allChats.Count(c => c.IsBlocked);
    public string BlockedContactsSummary => BlockedContactsCount switch
    {
        0 => "No tienes contactos bloqueados en este dispositivo.",
        1 => "1 contacto bloqueado.",
        _ => $"{BlockedContactsCount} contactos bloqueados."
    };

    private bool MatchesSettingsFilter(string keywords)
    {
        var q = SettingsSearchQuery?.Trim();
        if (string.IsNullOrEmpty(q)) return true;
        return keywords.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    public bool ShowSettingsConnectionCard => MatchesSettingsFilter("cuenta conexion motor whatsapp perfil nombre telefono bio editar foto estado cerrar sesion reconectar account connection engine profile name phone edit photo status about logout reconnect");
    public bool ShowSettingsAppearanceCard => MatchesSettingsFilter("apariencia tema claro oscuro sistema fondo pantalla chat wallpaper appearance theme light dark system backdrop mica acrylic");
    public bool ShowSettingsChatsCard => MatchesSettingsFilter("chats enter envia descarga automatica archivos mantener archivados gif gifs klipy api key send auto download keep archived");
    public bool ShowSettingsDevicesCard => MatchesSettingsFilter("dispositivos audio video microfono altavoz auriculares camara webcam llamadas voip devices microphone speaker headphones camera calls");
    public bool ShowSettingsProxyCard => MatchesSettingsFilter("red proxy socks5 socks5h http conexion servidor network connection server");
    public bool ShowSettingsTranslationCard => MatchesSettingsFilter("traduccion traducir idioma idiomas local offline modelos onnx ingles espanol frances aleman italiano translation translate language models english spanish");
    public bool ShowSettingsNotificationsCard => MatchesSettingsFilter("notificaciones windows sonido tono volumen bandeja iniciar sistema contenido vista previa notifications sound tray startup preview");
    public bool ShowSettingsPrivacyCard => MatchesSettingsFilter("privacidad pin bloqueo lectura confirmaciones tick escribiendo ultima vez linea foto info grupos bloqueados privacy lock read receipts typing last seen online blocked");
    public bool ShowSettingsFilesCard => MatchesSettingsFilter("archivos almacenamiento espacio descargas carpeta cache multimedia imagenes videos stickers documentos base de datos registro log");
    public bool ShowSettingsExperimentalCard => MatchesSettingsFilter("experimental material ventana mica alt acrylic acrilico transparencia fondo blur efecto");
    public bool ShowSettingsAboutCard => MatchesSettingsFilter("acerca zapwin zapfast atajos teclado version");

    [ObservableProperty]
    public partial bool HasPinConfigured { get; set; }

    [ObservableProperty]
    public partial bool IsAppLocked { get; set; }

    [ObservableProperty]
    public partial string LockErrorMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool NotificationsEnabled { get; set; } = true;

    [ObservableProperty]
    public partial int DirectSoundIndex { get; set; }

    [ObservableProperty]
    public partial int GroupSoundIndex { get; set; } = 1;

    [ObservableProperty]
    public partial double NotificationVolumePercent { get; set; } = 85;

    [ObservableProperty]
    public partial string CustomSoundFileName { get; set; } = "Ningún archivo elegido";

    [ObservableProperty]
    public partial bool HasCustomSoundFile { get; set; }

    public string NotificationVolumeLabel => $"{(int)Math.Round(NotificationVolumePercent)}%";

    [ObservableProperty]
    public partial bool MinimizeToTrayOnClose { get; set; } = true;

    [ObservableProperty]
    public partial bool LaunchOnStartup { get; set; }

    [ObservableProperty]
    public partial string StartupStatusText { get; set; } = "Abre ZapWin automáticamente al iniciar sesión en Windows.";

    [ObservableProperty]
    public partial int SelectedThemeIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedWindowMaterialIndex { get; set; }

    [ObservableProperty]
    public partial double AcrylicOpacityPercent { get; set; } = 72.0;

    public bool IsAcrylicMaterialSelected => SelectedWindowMaterialIndex == 2;
    public string AcrylicOpacityPercentText => $"{(int)Math.Round(AcrylicOpacityPercent)}%";

    [ObservableProperty]
    public partial Color ActiveWallpaperColor { get; set; } = WallpaperPalette.LightDefaultColor;

    [ObservableProperty]
    public partial bool ShowWallpaperDoodles { get; set; } = true;

    [ObservableProperty]
    public partial string CustomWallpaperPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string WallpaperSummaryText { get; set; } = "Tema · con dibujos";

    public bool HasPairCode => !string.IsNullOrWhiteSpace(PairCode);
    public bool HasQrImage => QrImage is not null;
    public bool HasTotalUnread => TotalUnreadCount > 0;
    public bool HasSelectedChat => SelectedChat is not null;
    public bool IsReplying => ReplyingTo is not null;
    public bool IsEditing => EditingMessage is not null;
    public bool HasPendingAttachment => PendingAttachment is not null;
    public bool ShowPendingImageEditButton => PendingAttachment is { IsImage: true };
    public bool IsSendViewOnceEnabled => IsSendViewOnceChecked == true;
    public bool ShowAttachmentViewOnceToggle => PendingAttachment is not null && PendingAttachment.SupportsViewOnce;
    public bool HasLockError => !string.IsNullOrEmpty(LockErrorMessage);
    public ImageSource? SelectedChatAvatarImage => SelectedChat?.AvatarImage;
    public ImageSource? PendingAttachmentThumbnail => PendingAttachment?.Thumbnail;
    public bool HasSearchResults => MessageSearchResults.Count > 0;
    public bool ShowSearchMatchCounter => ChatSearchQuery.Trim().Length >= 2;
    public string SearchMatchCounterText => MessageSearchResults.Count == 0
        ? "0 / 0"
        : $"{Math.Clamp(ActiveSearchResultIndex, 0, MessageSearchResults.Count - 1) + 1} / {MessageSearchResults.Count}";
    public bool CanNavigateSearchResults => MessageSearchResults.Count > 0;
    public bool HasCallHistory => CallHistory.Count > 0;
    public bool HasStarredMessages => StarredMessages.Count > 0;
    public bool HasCommunities => Communities.Count > 0;
    public bool HasChannels => Channels.Count > 0;
    public bool HasSelectedChannel => SelectedChannel is not null;
    public ImageSource? SelectedChannelAvatarImage => SelectedChannel?.AvatarImage;
    public bool HasChannelMessages => ChannelMessages.Count > 0;
    public bool ShowCommunitiesSubTab => CommunitiesSubTabIndex == 0;
    public bool ShowChannelsSubTab => CommunitiesSubTabIndex == 1;
    public bool HasSharedMedia => SharedMediaItems.Count > 0;
    public bool IsLightboxImage => !IsLightboxVideo && LightboxImage is not null;
    public bool HasIncomingCall => ActiveCallPhase == "incoming";
    public bool IsCallLiveOrRinging => ActiveCallPhase is "dialing" or "ringing" or "connecting" or "active";
    public bool HasActiveCallBanner => IsCallLiveOrRinging;
    public bool ShowVideoCallOverlay => false;
    public bool ShowMirroredLocalVideo => HasLocalVideoFrame && !IsCallScreenSharing;
    public bool ShowUnmirroredLocalVideo => HasLocalVideoFrame && IsCallScreenSharing;
    public string LocalPipBadgeText => IsCallScreenSharing
        ? (Services.Loc.IsEnglish ? "Screen" : "Pantalla")
        : (Services.Loc.IsEnglish ? "You" : "Tú");
    public string ScreenShareButtonLabel => IsCallScreenSharing
        ? (Services.Loc.IsEnglish ? "Stop share" : "Detener")
        : (Services.Loc.IsEnglish ? "Share screen" : "Compartir");
    public string ScreenShareBannerText => Services.Loc.IsEnglish
        ? $"Sharing {ScreenShareTargetName}"
        : $"Compartiendo {ScreenShareTargetName}";
    public string? ActiveCameraId => _videoCall.ActiveCameraId;
    public ImageSource? ActiveCallPeerAvatarImage
    {
        get
        {
            if (string.IsNullOrEmpty(ActiveCallChatId)) return null;
            var path = ResolveKnownAvatarPath(ActiveCallChatId);
            return Helpers.ImageCache.GetOrLoad(path, decodePixelWidth: 160, autoPlay: false);
        }
    }
    public bool HasActiveCallPeerAvatar => ActiveCallPeerAvatarImage is not null;
    public string ActiveCallPeerInitials
    {
        get
        {
            var parts = (ActiveCallPeerName ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                .Where(p => p.Length > 0).ToArray();
            if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            return "?";
        }
    }
    public bool CanStartVoiceCall => SelectedChat is not null && !IsNonChatBroadcastOrChannel(SelectedChat.Id) && string.IsNullOrEmpty(ActiveCallPhase) && (IsDemoMode || ConnectionState == ConnectionPhase.Connected);
    public bool ShowSelectedChatBlockButton => SelectedChat is not null && !SelectedChat.IsGroup;
    public bool ShowSelectedChatSaveContactButton => SelectedChat is not null && !SelectedChat.IsGroup && !IsNonChatBroadcastOrChannel(SelectedChat.Id);
    public bool ShowSelectedChatGroupInfo => SelectedChat is not null && SelectedChat.IsGroup;
    public bool ShowSelectedGroupAdminControls => SelectedChat is { IsGroup: true } && IsSelectedChatMeAdmin;
    public bool HasGroupMembers => SelectedGroupMembers.Count > 0;
    public bool HasGroupDescription => !string.IsNullOrWhiteSpace(SelectedGroupDescription);
    public string SelectedChatBlockButtonText => SelectedChat?.BlockButtonText ?? Loc.T("Bloquear contacto");
    public string SelectedChatMuteButtonText => SelectedChat?.MuteMenuText ?? Loc.T("Silenciar chat");
    public string SelectedChatPinButtonText => SelectedChat?.PinMenuText ?? Loc.T("Fijar arriba");
    public string SelectedChatFavoriteButtonText => SelectedChat?.FavoriteMenuText ?? Loc.T("Añadir a favoritos");
    public string SelectedChatArchiveButtonText => SelectedChat?.ArchiveMenuText ?? Loc.T("Archivar");
    public string SelectedChatPhoneOrJid => SelectedChat?.PhoneOrJidLabel ?? string.Empty;
    public bool HasSelectedChatPhone => SelectedChat is not null && !SelectedChat.IsGroup && !string.IsNullOrWhiteSpace(SelectedChat.PhoneOrJidLabel);
    public string CallMuteGlyph => IsCallMuted ? "\uE74F" : "\uE720";
    public string CallMuteLabel => IsCallMuted ? "Activar micro" : "Silenciar";
    public string CallCameraGlyph => IsCallCameraEnabled ? "\uE714" : "\uE711";
    public string CallCameraLabel => IsCallCameraEnabled ? "Apagar cámara" : "Encender cámara";
    public string CallStatusText => ActiveCallPhase switch
    {
        "incoming" => ActiveCallIsVideo ? "Videollamada entrante…" : "Llamada de voz entrante…",
        "dialing" => ActiveCallIsVideo ? "Iniciando videollamada…" : "Llamando…",
        "ringing" => "Sonando…",
        "connecting" => ActiveCallIsVideo ? "Conectando vídeo cifrado…" : "Conectando audio cifrado…",
        "active" => ActiveCallIsVideo ? $"Videollamada · {CallElapsedText}" : $"En llamada · {CallElapsedText}",
        _ => string.Empty
    };
    public bool CanSendMessage =>
        SelectedChat is not null &&
        (!string.IsNullOrWhiteSpace(ComposerText) || PendingAttachment is not null) &&
        (IsDemoMode || ConnectionState == ConnectionPhase.Connected);
    public bool CanRecordVoice => SelectedChat is not null && !IsRecordingVoice && (IsDemoMode || ConnectionState == ConnectionPhase.Connected);
    public bool IsLiveConnected => !IsDemoMode && ConnectionState == ConnectionPhase.Connected;
    public bool ShowCallsView => ActiveSection == NavSection.Calls;
    public bool ShowStatusesView => ActiveSection == NavSection.Statuses;
    public bool ShowStarredView => ActiveSection == NavSection.Starred;
    public bool ShowCommunitiesSidebar => ActiveSection == NavSection.Communities;
    public bool ShowChatsSidebar => !ShowCommunitiesSidebar;
    public bool HasSelectedCommunityOverview => SelectedCommunityOverview is not null;
    public ImageSource? SelectedCommunityOverviewAvatar => SelectedCommunityOverview?.AvatarImage;
    public ObservableCollection<CommunitySubgroupItem>? SelectedCommunityOverviewSubgroups => SelectedCommunityOverview?.Subgroups;
    public bool ShowCommunitiesOverviewPane => ActiveSection == NavSection.Communities && CommunitiesSubTabIndex == 0 && !HasSelectedChat;
    public bool ShowChannelsFeedPane => ActiveSection == NavSection.Communities && CommunitiesSubTabIndex == 1;
    public bool ShowCommunitiesView => ShowCommunitiesOverviewPane || ShowChannelsFeedPane;
    public bool ShowLinkView =>
        ActiveSection == NavSection.Link ||
        (!IsDemoMode && !HasSelectedChat && ActiveSection is NavSection.Chats or NavSection.Unread or NavSection.Archived &&
            (ConnectionState is ConnectionPhase.Unlinked or ConnectionPhase.LoggedOut ||
             (_allChats.Count == 0 && ConnectionState is ConnectionPhase.Starting or ConnectionPhase.Connecting or ConnectionPhase.Failed)));
    public bool ShowFullScreenLogin =>
        !IsDemoMode &&
        ShowLinkView &&
        (ConnectionState is ConnectionPhase.Unlinked or ConnectionPhase.LoggedOut ||
         (_allChats.Count == 0 && ConnectionState is not ConnectionPhase.Connected));
    public bool ShowMainAppChrome => !ShowFullScreenLogin;
    public bool ShowSettingsView => ActiveSection == NavSection.Settings;
    public bool ShowWallpaperView => ActiveSection == NavSection.Wallpaper;
    public bool HasCustomWallpaper => !string.IsNullOrWhiteSpace(CustomWallpaperPath) && File.Exists(CustomWallpaperPath);
    public bool HasSyncedStickers => SyncedStickers.Count > 0 || _rawSyncedStickers.Count > 0;
    public bool HasActiveCategoryStickers => ActiveCategoryStickers.Count > 0;
    public string ActiveStickerEmptyMessage => SelectedStickerSubTabIndex switch
    {
        1 => "Aún no tienes stickers favoritos. Haz clic derecho en cualquier sticker para añadirlo a favoritos o sincronízalos desde el móvil.",
        2 => "Todavía no has recibido stickers en tus chats. Los que te envíen aparecerán aquí automáticamente.",
        _ => "Aquí aparecerán tus stickers recientes (enviados y sincronizados desde tu móvil)."
    };
    public bool HasRecentEmojis => RecentEmojis.Count > 0;
    public bool ShowRecentEmojisSection => RecentEmojis.Count > 0 && string.IsNullOrWhiteSpace(EmojiSearchQuery) && SelectedEmojiCategory == "Todas";
    public string EmojiCategoryHeading => SelectedEmojiCategory switch
    {
        "Recientes" => "Recientes",
        "Todas" => "Todos los emojis",
        _ => SelectedEmojiCategory
    };
    public bool HasGifResults => GifResults.Count > 0;
    public bool HasStatuses => StatusStories.Count > 0;
    public bool IsStatusViewerOpen => ActiveStatusStory is not null;
    public string ActiveStatusSenderName => ActiveStatusStory?.SenderName ?? string.Empty;
    public string ActiveStatusTime => ActiveStatusStory?.FormattedTime ?? string.Empty;
    public string ActiveStatusText => ActiveStatusStory?.Text ?? string.Empty;
    public Brush ActiveStatusBackgroundBrush => ActiveStatusStory?.BackgroundBrush ?? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x00, 0x5C, 0x4B));
    public ImageSource? ActiveStatusMediaImage => ActiveStatusStory?.MediaImage;
    public bool ActiveStatusIsText => ActiveStatusStory?.IsTextStatus ?? true;
    public bool ActiveStatusHasCaption => ActiveStatusStory?.HasCaption ?? false;
    public bool ShowConversationView => !ShowLinkView && !ShowSettingsView && !ShowWallpaperView && !ShowCallsView && !ShowStatusesView && !ShowStarredView && !ShowChannelsFeedPane && HasSelectedChat;
    public bool ShowEmptyConversationState => !ShowLinkView && !ShowSettingsView && !ShowWallpaperView && !ShowCallsView && !ShowStatusesView && !ShowStarredView && !ShowCommunitiesSidebar && !HasSelectedChat;

    public string PinStatusText => HasPinConfigured
        ? "Bloqueo con PIN activo (Ctrl+L para bloquear al instante)."
        : "Sin PIN configurado. Protege tus chats con un código de 4 a 8 dígitos.";
    public string ReplyBannerTitle => IsEditing
        ? "Editando mensaje"
        : (ReplyingTo is null ? string.Empty : $"Respondiendo a {ReplyingTo.SenderName}");
    public string ReplyBannerText => IsEditing
        ? (EditingMessage?.QuoteDisplaySummary ?? string.Empty)
        : (ReplyingTo?.Text ?? string.Empty);
    public ImageSource? ReplyBannerThumbImage => IsEditing
        ? EditingMessage?.BestQuoteThumbnail
        : ReplyingTo?.ThumbImage;
    public bool HasReplyBannerThumb => ReplyBannerThumbImage is not null;
    public bool ShowComposerContextBanner => IsReplying || IsEditing;

    public string SelectedChatSubtitle
    {
        get
        {
            if (SelectedChat is null) return string.Empty;
            if (SelectedChat.IsTyping) return Loc.T(SelectedChat.TypingText);
            if (!SelectedChat.IsGroup && !string.IsNullOrEmpty(SelectedChat.PresenceText)) return Loc.T(SelectedChat.PresenceText);
            if (SelectedChat.IsGroup) return Loc.T("Grupo de WhatsApp");
            return IsDemoMode
                ? Loc.T("Cifrado de extremo a extremo")
                : (ConnectionState == ConnectionPhase.Connected ? Loc.T("Cifrado de extremo a extremo") : Loc.T(StatusSummary));
        }
    }

    public MainPageViewModel()
    {
        _core.EventReceived += OnCoreEventReceived;
        _core.CoreError += OnCoreError;
        _notifications.ChatNotificationActivated += OnNotificationActivated;
        _notifications.QuickReplySubmitted += OnNotificationQuickReplySubmitted;
        _notifications.MarkReadRequested += OnNotificationMarkReadRequested;
        _notifications.PlayAudioRequested += OnNotificationPlayAudioRequested;
        _audio.PlaybackStateChanged += OnAudioPlaybackChanged;
        _audio.SpeedChanged += speedLabel => RunOnUi(() =>
        {
            foreach (var msg in Messages)
            {
                msg.AudioSpeedLabel = speedLabel;
            }
        });
        Messages.CollectionChanged += (_, _) => RefreshMessageDateSeparators();
        LoadDraftsFromDisk();
        _recorder.DurationTick += d => RunOnUi(() =>
        {
            if (!_recorder.IsPlayingPreview)
            {
                RecordingDurationText = $"{(int)d.TotalMinutes}:{d.Seconds:D2}";
            }
        });
        _recorder.WaveformUpdated += (peaks, _) => RunOnUi(() =>
        {
            VoiceWaveformPeaks = peaks;
            VoiceWaveformRevision++;
        });
        _recorder.PreviewPlaybackUpdated += (playing, progress, pos, total) => RunOnUi(() =>
        {
            IsVoicePreviewPlaying = playing;
            VoicePreviewProgress = progress;
            var shown = playing || pos > TimeSpan.Zero ? pos : total;
            RecordingDurationText = $"{(int)shown.TotalMinutes}:{shown.Seconds:D2}";
        });
        _recorder.StateChanged += st => RunOnUi(() =>
        {
            IsRecordingVoice = st != VoiceRecorderState.Idle;
            IsVoiceRecorderPaused = st == VoiceRecorderState.Paused;
            IsVoiceRecorderStopped = st == VoiceRecorderState.Stopped;
            NotifyVoiceRecorderComputed();
        });
        _videoCall.LocalFrameReady += (w, h, data) => RunOnUi(() =>
        {
            HasLocalVideoFrame = true;
            LocalVideoFrameReady?.Invoke(w, h, data);
        });
        _videoCall.RemoteFrameReady += (w, h, data) => RunOnUi(() =>
        {
            HasRemoteVideoFrame = true;
            RemoteVideoFrameReady?.Invoke(w, h, data);
        });
        _videoCall.CameraStatusChanged += status => RunOnUi(() => CameraStatusText = status);
        _videoCall.ScreenShareChanged += (sharing, targetName) => RunOnUi(() =>
        {
            IsCallScreenSharing = sharing;
            ScreenShareTargetName = targetName;
            OnPropertyChanged(nameof(ShowMirroredLocalVideo));
            OnPropertyChanged(nameof(ShowUnmirroredLocalVideo));
            OnPropertyChanged(nameof(LocalPipBadgeText));
            OnPropertyChanged(nameof(ScreenShareButtonLabel));
            OnPropertyChanged(nameof(ScreenShareBannerText));
        });
        _tray.OpenRequested += () => RunOnUi(() => BringWindowToFrontRequested?.Invoke());
        _tray.ExitRequested += () => RunOnUi(() => ExitApplicationRequested?.Invoke());
    }

    public async Task InitializeAsync(Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _settings.Load();
        SyncAccountsFromStore();

        SelectedThemeIndex = _settings.Data.ThemeIndex;
        AcrylicOpacityPercent = Math.Clamp(Math.Round(_settings.Data.AcrylicOpacity * 100.0), 15.0, 95.0);
        SelectedWindowMaterialIndex = WindowMaterialToIndex(_settings.Data.WindowMaterial);
        NotificationsEnabled = _settings.Data.NotificationsEnabled;
        DirectSoundIndex = SoundModeToIndex(_settings.Data.NotificationSound, fallbackIndex: 0);
        GroupSoundIndex = SoundModeToIndex(_settings.Data.GroupNotificationSound, fallbackIndex: 3);
        LoadRecentEmojisFromSettings();
        RefreshReactionEmojiCatalog();
        NotificationVolumePercent = Math.Clamp(_settings.Data.NotificationSoundVolume * 100.0, 0.0, 100.0);
        var customSound = _settings.Data.CustomNotificationSoundPath;
        if (!string.IsNullOrWhiteSpace(customSound) && File.Exists(customSound))
        {
            CustomSoundFileName = Path.GetFileName(customSound);
            HasCustomSoundFile = true;
        }
        else
        {
            CustomSoundFileName = "Ningún archivo elegido";
            HasCustomSoundFile = false;
        }
        MinimizeToTrayOnClose = _settings.Data.MinimizeToTray;
        EnterSends = _settings.Data.EnterSends;
        AutoDownloadMedia = _settings.Data.AutoDownloadMedia;
        KeepChatsArchived = _settings.Data.KeepChatsArchived;
        SelectedLanguageIndex = (_settings.Data.Language ?? "system").ToLowerInvariant() switch
        {
            "es" => 1,
            "en" => 2,
            _ => 0
        };
        Loc.SetLanguage(_settings.Data.Language);
        SendReadReceipts = _settings.Data.SendReadReceipts;
        SendTypingIndicator = _settings.Data.SendTypingIndicator;
        ShowNotificationPreview = _settings.Data.ShowNotificationPreview;
        AutoTranslateIncoming = _settings.Data.AutoTranslateIncoming;
        TranslationTargetLangIndex = TargetLangCodeToIndex(_settings.Data.TranslationTargetLang);
        _translator = new LocalTranslationService(_settings.RootDir);
        _translator.LoadCacheForAccount(_settings.GetActiveAccountDataDir());
        RefreshTranslationModelsSummary();
        KlipyApiKey = _settings.Data.KlipyApiKey ?? string.Empty;
        ProxyUrlInput = _settings.Data.ProxyUrl ?? string.Empty;
        UpdateProxyStatusNote();
        RefreshLocalizedDefaultDeviceLabels();
        _videoCall.SetPreferredCamera(_settings.Data.PreferredCameraId);
        _ = RefreshAvailableCamerasAsync();
        if (string.IsNullOrWhiteSpace(_settings.Data.KlipyCustomerId))
        {
            _settings.Data.KlipyCustomerId = $"zapwin_{Guid.NewGuid():N}"[..20];
            _settings.Save();
        }
        RefreshFilePathDisplays();
        ShowWallpaperDoodles = _settings.Data.ShowWallpaperDoodles;
        CustomWallpaperPath = !string.IsNullOrWhiteSpace(_settings.Data.CustomWallpaperPath) && File.Exists(_settings.Data.CustomWallpaperPath)
            ? _settings.Data.CustomWallpaperPath
            : string.Empty;
        HasPinConfigured = _settings.HasPinConfigured;
        IsAppLocked = _settings.HasPinConfigured;
        _settingsLoaded = true;
        RefreshWallpaperState();
        _ = SyncStartupTaskStateAsync();

        _notifications.Initialize();
        _notifications.IsEnabled = NotificationsEnabled;
        _notifications.DirectSoundMode = SoundIndexToMode(DirectSoundIndex);
        _notifications.GroupSoundMode = SoundIndexToMode(GroupSoundIndex);
        _notifications.CustomSoundPath = HasCustomSoundFile ? customSound : null;
        _notifications.SoundVolume = Math.Clamp(NotificationVolumePercent / 100.0, 0.0, 1.0);
        _audio.Initialize(dispatcher);
        _recorder.Initialize(dispatcher);
        _tray.Initialize(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        _callTimer = dispatcher.CreateTimer();
        _callTimer.Interval = TimeSpan.FromSeconds(1);
        _callTimer.Tick += (_, _) =>
        {
            if (_callConnectedAt.HasValue)
            {
                var elapsed = DateTimeOffset.UtcNow - _callConnectedAt.Value;
                CallElapsedText = $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
                OnPropertyChanged(nameof(CallStatusText));
            }
        };

        _typingTimer = dispatcher.CreateTimer();
        _typingTimer.Interval = TimeSpan.FromSeconds(1);
        _typingTimer.Tick += (_, _) => ExpireStaleTypingIndicators();
        _typingTimer.Start();
        _ = CheckForUpdatesBackgroundAsync();

        var started = await _core.StartAsync(_settings.GetActiveAccountDataDir(), _settings.Data.ProxyUrl);
        if (!started)
        {
            EnterDemoMode();
            ShowError("Motor Rust (zapwin-core.exe) no disponible; se ha iniciado en modo de demostración.");
        }
        else
        {
            await PushCorePreferencesAsync();
            _ = _core.SetPreferredAudioDevicesAsync(_settings.Data.PreferredMicrophone, _settings.Data.PreferredSpeaker);
            _ = _core.ListAudioDevicesAsync();
        }
    }

    // --- Multi-account management ---
    private void SyncAccountsFromStore()
    {
        Accounts.Clear();
        foreach (var acc in _settings.Data.Accounts)
        {
            Accounts.Add(acc);
        }
        var active = _settings.GetActiveAccount();
        ActiveAccountLabel = active.Label;
        ActiveAccountInitials = active.Initials;
    }

    public async Task SwitchAccountAsync(string accountId)
    {
        if (accountId == _settings.Data.ActiveAccountId && !IsDemoMode) return;
        _settings.SetActiveAccount(accountId);
        SyncAccountsFromStore();
        await SwitchToLiveModeAsync();
    }

    public async Task AddAccountAsync(string label)
    {
        _settings.AddAccount(label);
        SyncAccountsFromStore();
        await SwitchToLiveModeAsync();
        ActiveSection = NavSection.Link;
        NotifyViewVisibility();
    }

    public async Task RemoveAccountAsync(string accountId)
    {
        if (Accounts.Count <= 1)
        {
            ShowError("Debe existir al menos una cuenta.");
            return;
        }
        bool removingActive = accountId == _settings.Data.ActiveAccountId;
        if (removingActive)
        {
            _core.Stop();
        }
        if (_settings.RemoveAccount(accountId))
        {
            SyncAccountsFromStore();
            if (removingActive)
            {
                await SwitchToLiveModeAsync();
            }
        }
    }

    // --- App Lock PIN ---
    [RelayCommand]
    public void LockApp()
    {
        if (!HasPinConfigured)
        {
            ShowError("Configura primero un PIN en Ajustes para poder bloquear la app.");
            return;
        }
        LockErrorMessage = string.Empty;
        IsAppLocked = true;
    }

    public bool TryUnlockWithPin(string pin)
    {
        if (_settings.VerifyPin(pin))
        {
            LockErrorMessage = string.Empty;
            IsAppLocked = false;
            return true;
        }
        LockErrorMessage = "PIN incorrecto. Inténtalo de nuevo.";
        return false;
    }

    public void ConfigurePin(string pin)
    {
        _settings.SetPin(pin);
        HasPinConfigured = true;
    }

    [RelayCommand]
    public void RemovePin()
    {
        _settings.ClearPin();
        HasPinConfigured = false;
        IsAppLocked = false;
        LockErrorMessage = string.Empty;
    }

    // --- Voice Recording ---
    private void NotifyVoiceRecorderComputed()
    {
        OnPropertyChanged(nameof(IsVoiceRecorderLive));
        OnPropertyChanged(nameof(IsVoiceRecorderReview));
        OnPropertyChanged(nameof(CanResumeVoiceRecording));
        OnPropertyChanged(nameof(CanStopVoiceRecording));
        OnPropertyChanged(nameof(VoicePreviewPlayGlyph));
        OnPropertyChanged(nameof(CanRecordVoice));
    }

    partial void OnIsVoicePreviewPlayingChanged(bool value) => OnPropertyChanged(nameof(VoicePreviewPlayGlyph));

    [RelayCommand]
    public async Task StartVoiceRecordingAsync()
    {
        if (SelectedChat is null || IsRecordingVoice) return;
        _audio.Stop();
        ClearError();
        IsSendViewOnceChecked = false;
        RecordingDurationText = "0:00";
        VoiceWaveformPeaks = [];
        VoicePreviewProgress = 0.0;
        IsVoicePreviewPlaying = false;
        IsVoiceRecorderPaused = false;
        IsVoiceRecorderStopped = false;
        var (ok, err) = await _recorder.StartAsync();
        if (!ok)
        {
            ShowError(err ?? "No se pudo iniciar el micrófono.");
            return;
        }
        IsRecordingVoice = true;
        NotifyVoiceRecorderComputed();
    }

    [RelayCommand]
    public async Task PauseVoiceRecordingAsync()
    {
        if (!IsVoiceRecorderLive) return;
        await _recorder.PauseAsync();
    }

    [RelayCommand]
    public async Task ResumeVoiceRecordingAsync()
    {
        if (!IsVoiceRecorderPaused) return;
        var (ok, err) = await _recorder.ResumeAsync();
        if (!ok && !string.IsNullOrWhiteSpace(err))
        {
            ShowError(err);
        }
    }

    [RelayCommand]
    public async Task StopVoiceRecordingAsync()
    {
        if (!IsRecordingVoice || IsVoiceRecorderStopped) return;
        await _recorder.StopForPreviewAsync();
    }

    [RelayCommand]
    public async Task ToggleVoicePreviewAsync()
    {
        if (!IsVoiceRecorderReview) return;
        _audio.Stop();
        await _recorder.TogglePreviewPlaybackAsync();
    }

    public void SeekVoicePreview(double normalizedProgress)
    {
        if (!IsVoiceRecorderReview) return;
        _recorder.SeekPreview(normalizedProgress);
    }

    [RelayCommand]
    public async Task CancelVoiceRecordingAsync()
    {
        await _recorder.CancelAsync();
        IsRecordingVoice = false;
        IsVoiceRecorderPaused = false;
        IsVoiceRecorderStopped = false;
        IsVoicePreviewPlaying = false;
        VoicePreviewProgress = 0.0;
        VoiceWaveformPeaks = null;
        IsSendViewOnceChecked = false;
        RecordingDurationText = "0:00";
        NotifyVoiceRecorderComputed();
    }

    [RelayCommand]
    public async Task StopAndSendVoiceAsync()
    {
        var chat = SelectedChat;
        var viewOnce = IsSendViewOnceEnabled;
        var (filePath, duration) = await _recorder.StopAndSaveAsync();
        IsRecordingVoice = false;
        IsVoiceRecorderPaused = false;
        IsVoiceRecorderStopped = false;
        IsVoicePreviewPlaying = false;
        VoicePreviewProgress = 0.0;
        VoiceWaveformPeaks = null;
        IsSendViewOnceChecked = false;
        RecordingDurationText = "0:00";
        NotifyVoiceRecorderComputed();

        if (chat is null || string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            return;
        }

        var quote = ReplyingTo;
        ReplyingTo = null;

        if (IsDemoMode)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var dto = new MessageDto
            {
                Id = $"demo-voice-{Guid.NewGuid():N}",
                ChatId = chat.Id,
                Sender = "me",
                SenderName = "Tú",
                FromMe = true,
                Timestamp = now,
                Text = "🎤 Nota de voz",
                Kind = "voice",
                Status = "delivered",
                MediaPath = filePath,
                MediaMime = "audio/mp4",
                MediaDurationSecs = duration,
                MediaSize = (ulong)new FileInfo(filePath).Length,
                HasDownloadableMedia = true,
                IsViewOnce = viewOnce,
                Quoted = quote is null ? null : new QuotedDto { Id = quote.Id, SenderName = quote.SenderName, Text = quote.Text }
            };
            if (!_demoMessages.TryGetValue(chat.Id, out var list))
            {
                list = [];
                _demoMessages[chat.Id] = list;
            }
            list.Add(dto);
            AppendAnimatedMessage(dto, chat.IsGroup);
            chat.LastMessage = $"🎤 Nota de voz ({duration / 60}:{duration % 60:D2})";
            chat.LastTimestamp = now;
            RefreshFilteredChats();
            ScrollToBottomRequested?.Invoke(true);
            return;
        }

        await _core.SendVoiceAsync(chat.Id, filePath, duration, viewOnce, quote);
    }

    // --- Polls ---
    public async Task CreatePollAsync(string question, IReadOnlyList<string> options, bool allowMultiple)
    {
        var chat = SelectedChat;
        if (chat is null || string.IsNullOrWhiteSpace(question) || options.Count < 2) return;

        if (IsDemoMode)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var pollDto = new PollDto
            {
                Question = question.Trim(),
                AllowMultiple = allowMultiple,
                TotalVotes = 0,
                Options = options.Select((o, idx) => new PollOptionDto
                {
                    Index = idx,
                    Text = o.Trim(),
                    Votes = 0,
                    VotedByMe = false
                }).ToList()
            };
            var dto = new MessageDto
            {
                Id = $"demo-poll-{Guid.NewGuid():N}",
                ChatId = chat.Id,
                Sender = "me",
                SenderName = "Tú",
                FromMe = true,
                Timestamp = now,
                Text = $"📊 {pollDto.Question}",
                Kind = "poll",
                Status = "sent",
                Poll = pollDto
            };
            if (!_demoMessages.TryGetValue(chat.Id, out var list))
            {
                list = [];
                _demoMessages[chat.Id] = list;
            }
            list.Add(dto);
            AppendAnimatedMessage(dto, chat.IsGroup);
            chat.LastMessage = dto.Text;
            chat.LastTimestamp = now;
            RefreshFilteredChats();
            ScrollToBottomRequested?.Invoke(true);
            return;
        }

        await _core.SendPollAsync(chat.Id, question.Trim(), options, allowMultiple);
    }

    public async Task VotePollOptionAsync(PollOptionItem option)
    {
        if (IsDemoMode)
        {
            List<MessageDto>? list = null;
            bool isChannel = false;
            if (_demoMessages.TryGetValue(option.ChatId, out var chatList))
            {
                list = chatList;
            }
            else if (_demoChannelMessages.TryGetValue(option.ChatId, out var chList))
            {
                list = chList;
                isChannel = true;
            }
            if (list is not null)
            {
                var dto = list.FirstOrDefault(m => m.Id == option.MessageId);
                if (dto?.Poll is not null)
                {
                    var targetOpt = dto.Poll.Options.FirstOrDefault(o => o.Index == option.Index);
                    if (targetOpt is not null)
                    {
                        if (!dto.Poll.AllowMultiple)
                        {
                            foreach (var other in dto.Poll.Options)
                            {
                                if (other.Index != targetOpt.Index && other.VotedByMe)
                                {
                                    other.VotedByMe = false;
                                    if (other.Votes > 0) other.Votes--;
                                }
                            }
                        }
                        targetOpt.VotedByMe = !targetOpt.VotedByMe;
                        if (targetOpt.VotedByMe) targetOpt.Votes++;
                        else if (targetOpt.Votes > 0) targetOpt.Votes--;
                        dto.Poll.TotalVotes = (uint)dto.Poll.Options.Sum(o => (int)o.Votes);

                        var uiMsg = (isChannel ? ChannelMessages : Messages).FirstOrDefault(m => m.Id == option.MessageId);
                        uiMsg?.SetPoll(dto.Poll);
                    }
                }
            }
            return;
        }

        await _core.VotePollAsync(option.ChatId, option.MessageId, option.Index);
    }

    // --- Export Chat Transcript ---
    public string BuildExportTranscript()
    {
        var chat = SelectedChat;
        if (chat is null) return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine($"# Historial de chat — {chat.Name}");
        sb.AppendLine($"# Exportado desde ZapWin el {DateTime.Now:dd/MM/yyyy HH:mm}");
        sb.AppendLine();

        foreach (var msg in Messages)
        {
            var dt = msg.Timestamp > 0
                ? DateTimeOffset.FromUnixTimeSeconds(msg.Timestamp).ToLocalTime().ToString("dd/MM/yyyy HH:mm")
                : "--/--/---- --:--";
            var author = msg.FromMe ? "Tú" : msg.SenderName;
            sb.AppendLine($"[{dt}] {author}: {msg.Text}");
        }
        return sb.ToString();
    }

    // --- Mode & Navigation ---
    [RelayCommand]
    public async Task SwitchToLiveModeAsync()
    {
        _audio.Stop();
        await _recorder.CancelAsync();
        IsRecordingVoice = false;
        ClearError();
        IsDemoMode = false;
        _allChats.Clear();
        FilteredChats.Clear();
        Messages.Clear();
        MessageSearchResults.Clear();
        CallHistory.Clear();
        StarredMessages.Clear();
        SharedMediaItems.Clear();
        EndLocalCallState();
        IsInfoPaneOpen = false;
        HasMoreOlderMessages = false;
        OnPropertyChanged(nameof(HasCallHistory));
        OnPropertyChanged(nameof(HasStarredMessages));
        OnPropertyChanged(nameof(HasSharedMedia));
        SelectedChat = null;
        ReplyingTo = null;
        EditingMessage = null;
        PendingAttachment = null;
        QrImage = null;
        PairCode = string.Empty;
        IsWaitingForQr = true;
        ConnectionState = ConnectionPhase.Starting;
        StatusSummary = $"Conectando ({ActiveAccountLabel})…";
        TitleBarSubtitle = $"{ActiveAccountLabel} · Conectando";
        ActiveSection = NavSection.Chats;
        UpdateTotalUnread();
        NotifyViewVisibility();

        var started = await _core.StartAsync(_settings.GetActiveAccountDataDir(), _settings.Data.ProxyUrl);
        if (!started)
        {
            ConnectionState = ConnectionPhase.Failed;
            StatusSummary = "No se encontró zapwin-core.exe";
            TitleBarSubtitle = "Error de motor";
            NotifyViewVisibility();
        }
        else
        {
            await PushCorePreferencesAsync();
            _ = _core.SetPreferredAudioDevicesAsync(_settings.Data.PreferredMicrophone, _settings.Data.PreferredSpeaker);
            _ = _core.ListAudioDevicesAsync();
        }
    }

    [RelayCommand]
    public void EnterDemoMode()
    {
        _audio.Stop();
        _core.Stop();
        ClearError();
        IsDemoMode = true;
        ConnectionState = ConnectionPhase.Demo;
        StatusSummary = "Conectado";
        TitleBarSubtitle = "Alex · Conectado";
        MeDisplayName = "Alex Morales";
        MeJid = "+34 612 345 678";
        MeAbout = "En la montaña 🏔️";
        IsSyncing = false;
        QrImage = null;
        PairCode = string.Empty;
        PendingAttachment = null;
        EditingMessage = null;
        ActiveSection = NavSection.Chats;

        var bundle = DemoDataService.CreateShowcaseBundle();
        _avatarCache.Clear();
        foreach (var kv in bundle.SenderAvatars)
        {
            _avatarCache[kv.Key] = kv.Value;
        }
        MeAvatarImage = Helpers.ImageCache.GetOrLoad(bundle.MeAvatarPath, decodePixelWidth: 96);

        _demoMessages.Clear();
        foreach (var kv in bundle.Messages)
        {
            _demoMessages[kv.Key] = kv.Value;
        }
        _demoCalls.Clear();
        _demoCalls.AddRange(bundle.Calls);
        SyncDemoCallHistory();
        RefreshStarredFromDemo();

        StatusStories.Clear();
        foreach (var st in bundle.Statuses)
        {
            StatusStories.Add(MapStatus(st));
        }
        OnPropertyChanged(nameof(HasStatuses));

        var (demoComms, demoChannels, demoChMsgs) = DemoDataService.CreateCommunitiesAndChannelsDemo();
        _demoChannelMessages.Clear();
        foreach (var kv in demoChMsgs) _demoChannelMessages[kv.Key] = kv.Value;
        SetCommunitiesFromDtos(demoComms);
        SetChannelsFromDtos(demoChannels);

        _allChats.Clear();
        foreach (var dto in bundle.Chats)
        {
            _allChats.Add(MapChat(dto));
        }

        RefreshFilteredChats();
        SelectedChat = FilteredChats.FirstOrDefault();
        NotifyViewVisibility();
    }

    // --- Phase 4: VoIP Calls, Starred, Forward, Info Drawer, Pagination & Stickers ---

    public void EnsureQuickStickersLoaded()
    {
        if (StickerPack.Count > 0) return;
        LoadStickerPack();
    }

    private void LoadStickerPack()
    {
        StickerPack.Clear();
        foreach (var (name, path) in DemoDataService.EnsureStickerPack())
        {
            BitmapImage? preview = null;
            try
            {
                var isGif = path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
                preview = new BitmapImage { AutoPlay = true };
                if (!isGif) preview.DecodePixelWidth = 96;
                preview.UriSource = new Uri(path);
            }
            catch { }
            StickerPack.Add(new StickerPackItem { Name = name, FilePath = path, Preview = preview });
        }
    }

    private static readonly (string Glyph, string Name, string Category)[] FullEmojiCatalog =
    [
        ("😀", "sonrisa feliz cara", "Caras"), ("😃", "alegre sonrisa", "Caras"), ("😄", "risa contento", "Caras"),
        ("😁", "dientes feliz", "Caras"), ("😆", "jajaja risa", "Caras"), ("😅", "sudor risa nervios", "Caras"),
        ("😂", "llorando risa lol", "Caras"), ("🤣", "carcajada rofl", "Caras"), ("😊", "sonrojado amable", "Caras"),
        ("😇", "angel santo inocente", "Caras"), ("🙂", "sonrisa leve", "Caras"), ("🙃", "al reves ironia", "Caras"),
        ("😉", "guiño", "Caras"), ("😌", "alivio paz", "Caras"), ("😍", "enamorado ojos corazon", "Caras"),
        ("🥰", "cariño amor corazones", "Caras"), ("😘", "beso", "Caras"), ("😋", "rico delicioso", "Caras"),
        ("😜", "lengua broma", "Caras"), ("🤪", "loco gracioso", "Caras"), ("🤨", "ceja sospecha", "Caras"),
        ("🧐", "monoculo investigar", "Caras"), ("🤓", "empollon gafas nerd", "Caras"), ("😎", "gafas guay cool", "Caras"),
        ("🤩", "estrella flipando", "Caras"), ("🥳", "fiesta cumple", "Caras"), ("😏", "picaro sonrisa", "Caras"),
        ("😒", "aburrido serio", "Caras"), ("🙄", "ojos arriba pereza", "Caras"), ("😬", "incomodo mueca", "Caras"),
        ("😮‍💨", "suspiro alivio", "Caras"), ("🤔", "pensando duda", "Caras"), ("🫣", "espiando verguenza", "Caras"),
        ("🤭", "ups risa", "Caras"), ("🤫", "silencio shh", "Caras"), ("🫠", "derritiendo calor", "Caras"),
        ("🫡", "saludo si señor", "Caras"), ("🫨", "temblando shock", "Caras"), ("🫩", "ojeras cansado agotado", "Caras"),
        ("😴", "dormir sueño", "Caras"), ("🤤", "babeando hambre", "Caras"), ("🥵", "calor rojo", "Caras"),
        ("🥶", "frio congelado", "Caras"), ("🤢", "asco mareo", "Caras"), ("🤮", "vomito asco", "Caras"),
        ("🤯", "mente explotando wow", "Caras"), ("😮", "sorpresa", "Caras"), ("😱", "susto miedo", "Caras"),
        ("🥺", "porfa ojitos pena", "Caras"), ("🥹", "emocionado lagrimas", "Caras"), ("😢", "triste lagrima", "Caras"),
        ("😭", "llorando pena", "Caras"), ("😤", "enfadado humo", "Caras"), ("😡", "rabia rojo", "Caras"),
        ("🤬", "insultos furioso", "Caras"), ("🤗", "abrazo", "Caras"), ("😈", "diablo travieso", "Caras"),
        ("💀", "calavera muerto risa", "Caras"), ("🤡", "payaso clown", "Caras"), ("👻", "fantasma", "Caras"),
        ("💩", "caca", "Caras"), ("🗿", "moai piedra bro", "Caras"), ("🙈", "mono ojos verguenza", "Caras"),
        ("👍", "pulgar arriba bien ok", "Gestos"), ("👎", "pulgar abajo mal", "Gestos"), ("👌", "perfecto ok", "Gestos"),
        ("✌️", "paz victoria", "Gestos"), ("🤞", "suerte dedos", "Gestos"), ("🤙", "llamame surf guay", "Gestos"),
        ("🫰", "chasquido dinero corazon", "Gestos"), ("🤟", "te quiero rock", "Gestos"), ("🤘", "rock cuernos", "Gestos"),
        ("👏", "aplausos bravo", "Gestos"), ("🙌", "celebrar manos", "Gestos"), ("🙏", "gracias por favor", "Gestos"),
        ("🤝", "trato acuerdo", "Gestos"), ("💪", "fuerza gym", "Gestos"), ("👋", "hola adios mano", "Gestos"),
        ("🫶", "corazon manos", "Gestos"), ("🫵", "tu señalando", "Gestos"), ("💅", "uñas diva", "Gestos"),
        ("🫂", "abrazo personas", "Gestos"), ("💋", "beso labios", "Gestos"),
        ("❤️", "corazon rojo amor", "Corazones"), ("🩷", "corazon rosa", "Corazones"), ("🧡", "corazon naranja", "Corazones"),
        ("💛", "corazon amarillo", "Corazones"), ("💚", "corazon verde whatsapp", "Corazones"), ("🩵", "corazon celeste", "Corazones"),
        ("💙", "corazon azul", "Corazones"), ("💜", "corazon morado", "Corazones"), ("🖤", "corazon negro", "Corazones"),
        ("🩶", "corazon gris", "Corazones"), ("🤍", "corazon blanco", "Corazones"), ("💔", "corazon roto", "Corazones"),
        ("❤️‍🔥", "corazon fuego pasion", "Corazones"), ("💘", "flecha amor", "Corazones"), ("💖", "corazon brillo", "Corazones"),
        ("🔥", "fuego top genial", "Objetos"), ("✨", "brillos magia", "Objetos"), ("🎉", "fiesta confeti", "Objetos"),
        ("🎊", "celebracion", "Objetos"), ("🎁", "regalo", "Objetos"), ("🎂", "tarta cumple", "Objetos"),
        ("🚀", "cohete rapido", "Objetos"), ("⚡", "rayo energia", "Objetos"), ("💡", "idea bombilla", "Objetos"),
        ("💻", "portatil codigo trabajo", "Objetos"), ("📱", "movil telefono", "Objetos"), ("📷", "camara foto", "Objetos"),
        ("🎵", "musica nota", "Objetos"), ("🎧", "auriculares musica", "Objetos"), ("🎬", "cine video", "Objetos"),
        ("🎮", "juego consola", "Objetos"), ("⚽", "futbol balon", "Objetos"), ("🏆", "trofeo ganador", "Objetos"),
        ("📚", "libros estudiar", "Objetos"), ("💸", "dinero volando pagar", "Objetos"), ("🔑", "llave clave", "Objetos"),
        ("☕", "cafe desayuno", "Comida"), ("🍕", "pizza cena", "Comida"), ("🍔", "hamburguesa", "Comida"),
        ("🌮", "taco comida", "Comida"), ("🍣", "sushi japones", "Comida"), ("🍿", "palomitas cine", "Comida"),
        ("🍺", "cerveza caña", "Comida"), ("🍻", "brindis cervezas", "Comida"), ("🍷", "vino copa", "Comida"),
        ("🥂", "brindis champan", "Comida"), ("🍰", "pastel dulce", "Comida"), ("🍫", "chocolate", "Comida"),
        ("🌍", "mundo tierra", "Lugares"), ("📍", "ubicacion mapa pin", "Lugares"), ("🏠", "casa hogar", "Lugares"),
        ("✈️", "avion viaje", "Lugares"), ("🚗", "coche auto", "Lugares"), ("☀️", "sol buen tiempo", "Lugares"),
        ("🌧️", "lluvia", "Lugares"), ("🌙", "luna noche", "Lugares"), ("🌈", "arcoiris", "Lugares"),
        ("⭐", "estrella favorito", "Símbolos"), ("✅", "listo hecho check", "Símbolos"), ("❌", "no error cruz", "Símbolos"),
        ("⚠️", "aviso alerta", "Símbolos"), ("💯", "cien perfecto", "Símbolos"), ("❓", "pregunta duda", "Símbolos"),
        ("❗", "importante exclamacion", "Símbolos"), ("👀", "ojos mirando", "Símbolos"), ("🚩", "bandera roja red flag", "Símbolos"),
        ("🐶", "perro mascota", "Símbolos"), ("🐱", "gato mascota", "Símbolos"), ("🐸", "rana pepe", "Símbolos"),
        ("🐦‍🔥", "fenix fuego", "Símbolos"), ("🦋", "mariposa", "Símbolos"), ("🇪🇸", "espana bandera", "Símbolos")
    ];

    public void RefreshEmojiCatalog()
    {
        var q = EmojiSearchQuery.Trim();
        var catFilter = SelectedEmojiCategory;
        EmojiEntries.Clear();

        if (string.IsNullOrEmpty(q) && string.Equals(catFilter, "Recientes", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var r in RecentEmojis)
            {
                EmojiEntries.Add(r);
            }
            if (EmojiEntries.Count == 0)
            {
                foreach (var (glyph, name, cat) in FullEmojiCatalog.Take(28))
                {
                    EmojiEntries.Add(new EmojiEntry { Glyph = glyph, Name = name, Category = cat });
                }
            }
            OnPropertyChanged(nameof(ShowRecentEmojisSection));
            OnPropertyChanged(nameof(EmojiCategoryHeading));
            return;
        }

        foreach (var (glyph, name, cat) in FullEmojiCatalog)
        {
            bool matchesQuery = string.IsNullOrEmpty(q) ||
                name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                cat.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                glyph == q;
            bool matchesCategory = !string.IsNullOrEmpty(q) ||
                string.Equals(catFilter, "Todas", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cat, catFilter, StringComparison.OrdinalIgnoreCase);

            if (matchesQuery && matchesCategory)
            {
                EmojiEntries.Add(new EmojiEntry { Glyph = glyph, Name = name, Category = cat });
            }
        }
        OnPropertyChanged(nameof(ShowRecentEmojisSection));
        OnPropertyChanged(nameof(EmojiCategoryHeading));
    }

    public void RefreshReactionEmojiCatalog()
    {
        var q = ReactionEmojiSearchQuery.Trim();
        var catFilter = SelectedReactionEmojiCategory;
        ReactionPickerEmojis.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (string.IsNullOrEmpty(q) && string.Equals(catFilter, "Recientes", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var r in RecentEmojis)
            {
                if (seen.Add(r.Glyph)) ReactionPickerEmojis.Add(r);
            }
            if (ReactionPickerEmojis.Count == 0)
            {
                foreach (var (glyph, name, cat) in FullEmojiCatalog.Take(28))
                {
                    if (seen.Add(glyph)) ReactionPickerEmojis.Add(new EmojiEntry { Glyph = glyph, Name = name, Category = cat });
                }
            }
            return;
        }

        if (string.IsNullOrEmpty(q) && string.Equals(catFilter, "Todas", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var r in RecentEmojis)
            {
                if (seen.Add(r.Glyph)) ReactionPickerEmojis.Add(r);
            }
        }

        foreach (var (glyph, name, cat) in FullEmojiCatalog)
        {
            bool matchesQuery = string.IsNullOrEmpty(q) ||
                name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                cat.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                glyph == q;
            bool matchesCategory = !string.IsNullOrEmpty(q) ||
                string.Equals(catFilter, "Todas", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cat, catFilter, StringComparison.OrdinalIgnoreCase);

            if (matchesQuery && matchesCategory && seen.Add(glyph))
            {
                ReactionPickerEmojis.Add(new EmojiEntry { Glyph = glyph, Name = name, Category = cat });
            }
        }
    }

    partial void OnSelectedEmojiCategoryChanged(string value) => RefreshEmojiCatalog();
    partial void OnSelectedReactionEmojiCategoryChanged(string value) => RefreshReactionEmojiCatalog();

    private void LoadRecentEmojisFromSettings()
    {
        RecentEmojis.Clear();
        var saved = _settings.Data.RecentEmojis;
        if (saved is { Count: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var g in saved)
            {
                if (string.IsNullOrWhiteSpace(g) || !seen.Add(g)) continue;
                var meta = FullEmojiCatalog.FirstOrDefault(e => e.Glyph == g);
                RecentEmojis.Add(new EmojiEntry
                {
                    Glyph = g,
                    Name = string.IsNullOrEmpty(meta.Name) ? "Reciente" : meta.Name,
                    Category = "Recientes"
                });
                if (RecentEmojis.Count >= 24) break;
            }
        }
        OnPropertyChanged(nameof(HasRecentEmojis));
        OnPropertyChanged(nameof(ShowRecentEmojisSection));
    }

    public void RecordRecentEmoji(string? glyph)
    {
        if (string.IsNullOrWhiteSpace(glyph)) return;
        var clean = glyph.Trim();
        var existing = RecentEmojis.FirstOrDefault(e => e.Glyph == clean);
        if (existing is not null)
        {
            int idx = RecentEmojis.IndexOf(existing);
            if (idx > 0) RecentEmojis.Move(idx, 0);
        }
        else
        {
            var meta = FullEmojiCatalog.FirstOrDefault(e => e.Glyph == clean);
            RecentEmojis.Insert(0, new EmojiEntry
            {
                Glyph = clean,
                Name = string.IsNullOrEmpty(meta.Name) ? "Reciente" : meta.Name,
                Category = "Recientes"
            });
            while (RecentEmojis.Count > 24)
            {
                RecentEmojis.RemoveAt(RecentEmojis.Count - 1);
            }
        }

        _settings.Data.RecentEmojis = RecentEmojis.Select(e => e.Glyph).ToList();
        _settings.Save();
        OnPropertyChanged(nameof(HasRecentEmojis));
        OnPropertyChanged(nameof(ShowRecentEmojisSection));
        RefreshReactionEmojiCatalog();
    }

    partial void OnEmojiSearchQueryChanged(string value) => RefreshEmojiCatalog();
    partial void OnReactionEmojiSearchQueryChanged(string value) => RefreshReactionEmojiCatalog();
    partial void OnSelectedStickerSubTabIndexChanged(int value) => RebuildActiveStickerCategory();

    partial void OnActiveStatusStoryChanged(StatusStoryItem? value)
    {
        OnPropertyChanged(nameof(IsStatusViewerOpen));
        OnPropertyChanged(nameof(ActiveStatusSenderName));
        OnPropertyChanged(nameof(ActiveStatusTime));
        OnPropertyChanged(nameof(ActiveStatusText));
        OnPropertyChanged(nameof(ActiveStatusBackgroundBrush));
        OnPropertyChanged(nameof(ActiveStatusMediaImage));
        OnPropertyChanged(nameof(ActiveStatusIsText));
        OnPropertyChanged(nameof(ActiveStatusHasCaption));
    }

    partial void OnKlipyApiKeyChanged(string value)
    {
        OnPropertyChanged(nameof(HasKlipyApiKey));
        GifStatusMessage = string.Empty;
        GifResults.Clear();
        OnPropertyChanged(nameof(HasGifResults));
        if (_settingsLoaded)
        {
            _settings.Data.KlipyApiKey = (value ?? string.Empty).Trim();
            _settings.Save();
        }
    }

    partial void OnGifStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasGifStatusMessage));

    [RelayCommand]
    public void OpenKlipySettings()
    {
        ActiveSection = NavSection.Settings;
        SettingsSearchQuery = "KLIPY";
        NotifyViewVisibility();
    }

    public async Task SearchGifsAsync(string? query = null)
    {
        if (!HasKlipyApiKey)
        {
            GifResults.Clear();
            GifStatusMessage = string.Empty;
            OnPropertyChanged(nameof(HasGifResults));
            return;
        }

        var q = query ?? GifSearchQuery;
        IsSearchingGifs = true;
        GifStatusMessage = string.Empty;
        try
        {
            var customerId = _settings.Data.KlipyCustomerId ?? "zapwin-user";
            var resp = await _gifs.SearchAsync(KlipyApiKey, q, customerId, 24);
            GifResults.Clear();
            foreach (var g in resp.Items)
            {
                BitmapImage? img = null;
                try { img = new BitmapImage { AutoPlay = true, UriSource = new Uri(g.PreviewUrl) }; } catch { }
                GifResults.Add(new GifPickerItem
                {
                    Id = g.Id,
                    Title = g.Title,
                    PreviewUrl = g.PreviewUrl,
                    Mp4Url = g.Mp4Url,
                    PreviewImage = img
                });
            }
            GifStatusMessage = resp.ErrorMessage ?? string.Empty;
            OnPropertyChanged(nameof(HasGifResults));
        }
        finally
        {
            IsSearchingGifs = false;
        }
    }

    public async Task SendGifByIdAsync(string gifId)
    {
        var item = GifResults.FirstOrDefault(g => g.Id == gifId);
        if (item is null || SelectedChat is null) return;

        var localPath = await _gifs.DownloadToTempAsync(new GifResultDto
        {
            Id = item.Id,
            Title = item.Title,
            PreviewUrl = item.PreviewUrl,
            Mp4Url = item.Mp4Url
        });
        if (string.IsNullOrEmpty(localPath))
        {
            ShowError("No se pudo descargar el GIF seleccionado.");
            return;
        }
        await SendLocalGifAsync(localPath);
    }

    public async Task SendLocalGifAsync(string filePath)
    {
        var chat = SelectedChat;
        if (chat is null || !File.Exists(filePath)) return;

        var quote = ReplyingTo;
        ReplyingTo = null;

        if (IsDemoMode)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var isMp4 = filePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
            var dto = new MessageDto
            {
                Id = $"demo-gif-{Guid.NewGuid():N}",
                ChatId = chat.Id,
                Sender = "me",
                SenderName = "Tú",
                FromMe = true,
                Timestamp = now,
                Text = "🎞️ GIF",
                Kind = isMp4 ? "gif" : "image",
                Status = "delivered",
                MediaPath = filePath,
                MediaMime = isMp4 ? "video/mp4" : "image/gif",
                MediaFilename = Path.GetFileName(filePath),
                HasDownloadableMedia = true,
                Quoted = quote is null ? null : new QuotedDto { Id = quote.Id, SenderName = quote.SenderName, Text = quote.Text }
            };
            if (!_demoMessages.TryGetValue(chat.Id, out var list))
            {
                list = [];
                _demoMessages[chat.Id] = list;
            }
            list.Add(dto);
            Messages.Add(MapMessage(dto, chat.IsGroup));
            chat.LastMessage = "🎞️ GIF";
            chat.LastTimestamp = now;
            chat.LastFromMe = true;
            chat.LastStatus = "delivered";
            RefreshSharedMedia();
            RefreshFilteredChats();
            ScrollToBottomRequested?.Invoke(true);
            return;
        }

        await _core.SendGifAsync(chat.Id, filePath, replyTo: quote);
    }

    public async Task SendLocationAsync(double latitude, double longitude, string? name, string? address)
    {
        var chat = SelectedChat;
        if (chat is null) return;

        var reply = ReplyingTo;
        ReplyingTo = null;
        var cleanName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        var cleanAddr = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
        var label = cleanName ?? cleanAddr ?? string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:F5}, {1:F5}", latitude, longitude);

        if (IsDemoMode)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var dto = new MessageDto
            {
                Id = $"demo-loc-{Guid.NewGuid():N}",
                ChatId = chat.Id,
                Sender = "me",
                SenderName = "Tú",
                FromMe = true,
                Timestamp = now,
                Text = $"📍 {label}",
                Kind = "location",
                Status = "read",
                Latitude = latitude,
                Longitude = longitude,
                LocationName = cleanName,
                LocationAddress = cleanAddr,
                Quoted = reply is null ? null : new QuotedDto { Id = reply.Id, SenderName = reply.SenderName, Text = reply.Text }
            };
            if (!_demoMessages.TryGetValue(chat.Id, out var list))
            {
                list = [];
                _demoMessages[chat.Id] = list;
            }
            list.Add(dto);
            Messages.Add(MapMessage(dto, chat.IsGroup));
            chat.LastMessage = $"📍 {label}";
            chat.LastTimestamp = now;
            chat.LastFromMe = true;
            chat.LastStatus = "read";
            RefreshFilteredChats();
            ScrollToBottomRequested?.Invoke(true);
            return;
        }

        await _core.SendLocationAsync(chat.Id, latitude, longitude, cleanName, cleanAddr, reply);
    }

    public async Task SendStickerByIdAsync(string stickerId)
    {
        var sticker = SyncedStickers.FirstOrDefault(s => s.Id == stickerId)
            ?? StickerPack.FirstOrDefault(s => s.Id == stickerId);
        if (sticker is null)
        {
            var raw = _rawSyncedStickers.FirstOrDefault(s => s.Id == stickerId);
            if (raw is not null && File.Exists(raw.Path))
            {
                sticker = new StickerPackItem
                {
                    Id = raw.Id,
                    Name = raw.IsFavorite ? "Sticker favorito" : "Sticker reciente",
                    FilePath = raw.Path,
                    SendPath = raw.SendPath ?? raw.Path,
                    AudioPath = raw.AudioPath,
                    IsFavorite = raw.IsFavorite
                };
            }
        }
        if (sticker is not null)
        {
            await SendStickerAsync(sticker);
        }
    }

    public async Task SaveStickerFromMessageAsync(MessageItem msg)
    {
        if (IsDemoMode || string.IsNullOrWhiteSpace(msg.MediaPath) || !File.Exists(msg.MediaPath)) return;
        await _core.SaveStickerAsync(msg.MediaPath, msg.StickerAudioPath);
    }

    public async Task RemoveSyncedStickerAsync(string stickerId)
    {
        if (IsDemoMode || string.IsNullOrWhiteSpace(stickerId)) return;
        await _core.RemoveStickerAsync(stickerId);
    }

    public async Task ToggleFavoriteStickerAsync(string stickerId)
    {
        if (IsDemoMode || string.IsNullOrWhiteSpace(stickerId)) return;
        var item = SyncedStickers.FirstOrDefault(s => s.Id == stickerId);
        var raw = _rawSyncedStickers.FirstOrDefault(s => s.Id == stickerId);
        bool currentlyFav = item?.IsFavorite ?? raw?.IsFavorite ?? false;
        await _core.ToggleFavoriteStickerAsync(stickerId, !currentlyFav);
    }

    public string LastStickerPackName
    {
        get => _settings.Data.StickerPackName;
        set
        {
            if (_settings.Data.StickerPackName != value)
            {
                _settings.Data.StickerPackName = value;
                _settings.Save();
            }
        }
    }

    public string LastStickerAuthor
    {
        get => _settings.Data.StickerAuthor;
        set
        {
            if (_settings.Data.StickerAuthor != value)
            {
                _settings.Data.StickerAuthor = value;
                _settings.Save();
            }
        }
    }

    public async Task SendCustomStickerFileAsync(
        string path,
        string? audioPath = null,
        string? packName = null,
        string? publisher = null,
        bool cropSquare = false)
    {
        var chat = SelectedChat;
        if (chat is null || !File.Exists(path)) return;
        if (IsDemoMode)
        {
            await SendStickerAsync(new StickerPackItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = Path.GetFileNameWithoutExtension(path),
                FilePath = path,
                SendPath = path,
                AudioPath = audioPath
            });
            return;
        }
        var quote = ReplyingTo;
        ReplyingTo = null;
        await _core.SendStickerAsync(chat.Id, path, audioPath, packName, publisher, cropSquare, quote);
    }

    public async Task SendVideoFileAsync(
        string videoPath,
        string? caption = null,
        uint? durationSecs = null,
        bool viewOnce = false,
        bool gifPlayback = false)
    {
        var chat = SelectedChat;
        if (chat is null || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath)) return;

        var quote = ReplyingTo;
        ReplyingTo = null;
        var cleanCaption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();

        if (IsDemoMode)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var dto = new MessageDto
            {
                Id = $"demo-vid-{Guid.NewGuid():N}",
                ChatId = chat.Id,
                Sender = "me",
                SenderName = "Tú",
                FromMe = true,
                Timestamp = now,
                Text = cleanCaption ?? (gifPlayback ? "🎞️ GIF" : "🎬 Vídeo"),
                Kind = gifPlayback ? "gif" : "video",
                Status = "delivered",
                MediaPath = videoPath,
                MediaMime = "video/mp4",
                MediaFilename = Path.GetFileName(videoPath),
                MediaDurationSecs = durationSecs,
                HasDownloadableMedia = true,
                IsViewOnce = viewOnce && !gifPlayback,
                Quoted = quote is null ? null : new QuotedDto { Id = quote.Id, SenderName = quote.SenderName, Text = quote.Text }
            };
            if (!_demoMessages.TryGetValue(chat.Id, out var list))
            {
                list = [];
                _demoMessages[chat.Id] = list;
            }
            list.Add(dto);
            AppendAnimatedMessage(dto, chat.IsGroup);
            chat.LastMessage = dto.Text;
            chat.LastTimestamp = now;
            if (IsInfoPaneOpen) RefreshSharedMedia();
            RefreshFilteredChats();
            ScrollToBottomRequested?.Invoke(true);
            return;
        }

        await _core.SendVideoAsync(chat.Id, videoPath, cleanCaption, durationSecs, quote, viewOnce, gifPlayback);
    }

    public async Task SendVideoStickerAsync(
        string videoPath,
        double startSecs = 0.0,
        double durationSecs = 5.0,
        bool includeAudio = true,
        bool cropSquare = false,
        string? packName = null,
        string? publisher = null)
    {
        var chat = SelectedChat;
        if (chat is null || IsDemoMode || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
        {
            return;
        }
        ClearError();
        var quote = ReplyingTo;
        ReplyingTo = null;
        await _core.SendVideoStickerAsync(
            chat.Id,
            videoPath,
            startSecs,
            durationSecs,
            includeAudio,
            cropSquare,
            packName,
            publisher,
            quote);
    }

    public async Task SendStickerAsync(StickerPackItem sticker)
    {
        var chat = SelectedChat;
        var pathToSend = !string.IsNullOrWhiteSpace(sticker.SendPath) && File.Exists(sticker.SendPath)
            ? sticker.SendPath
            : sticker.FilePath;
        if (chat is null || !File.Exists(pathToSend)) return;

        var quote = ReplyingTo;
        ReplyingTo = null;

        if (IsDemoMode)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var dto = new MessageDto
            {
                Id = $"demo-stk-{Guid.NewGuid():N}",
                ChatId = chat.Id,
                Sender = "me",
                SenderName = "Tú",
                FromMe = true,
                Timestamp = now,
                Text = "✨ Sticker",
                Kind = "sticker",
                Status = "delivered",
                MediaPath = sticker.FilePath,
                MediaMime = "image/png",
                MediaFilename = Path.GetFileName(sticker.FilePath),
                HasDownloadableMedia = true,
                Quoted = quote is null ? null : new QuotedDto { Id = quote.Id, SenderName = quote.SenderName, Text = quote.Text }
            };
            if (!_demoMessages.TryGetValue(chat.Id, out var list))
            {
                list = [];
                _demoMessages[chat.Id] = list;
            }
            list.Add(dto);
            Messages.Add(MapMessage(dto, chat.IsGroup));
            chat.LastMessage = "✨ Sticker";
            chat.LastTimestamp = now;
            chat.LastFromMe = true;
            chat.LastStatus = "delivered";
            RefreshSharedMedia();
            RefreshFilteredChats();
            ScrollToBottomRequested?.Invoke(true);
            return;
        }

        await _core.SendStickerAsync(chat.Id, pathToSend, sticker.AudioPath, replyTo: quote);
    }

    [RelayCommand]
    public async Task RefreshStatusesAsync()
    {
        if (IsDemoMode)
        {
            LoadDemoStatuses();
            return;
        }
        await _core.ListStatusesAsync();
    }

    public void OpenStatusStory(string statusId)
    {
        var st = StatusStories.FirstOrDefault(s => s.Id == statusId);
        if (st is null) return;
        ActiveStatusStory = st;
        if (!st.IsViewed)
        {
            st.IsViewed = true;
            if (!IsDemoMode) _ = _core.MarkStatusViewedAsync(st.Id);
        }
    }

    [RelayCommand]
    public void CloseStatusViewer()
    {
        ActiveStatusStory = null;
    }

    public async Task PostTextStatusAsync(string text, uint backgroundArgb)
    {
        var clean = text.Trim();
        if (string.IsNullOrEmpty(clean)) return;

        if (IsDemoMode)
        {
            StatusStories.Insert(0, new StatusStoryItem
            {
                Id = $"demo-st-{Guid.NewGuid():N}",
                SenderJid = "me",
                SenderName = "Mi estado",
                FromMe = true,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Kind = "text",
                Text = clean,
                BackgroundArgb = backgroundArgb,
                IsViewed = true
            });
            OnPropertyChanged(nameof(HasStatuses));
            return;
        }

        await _core.PostTextStatusAsync(clean, backgroundArgb);
    }

    public async Task PostImageStatusAsync(string path, string? caption)
    {
        if (!File.Exists(path)) return;

        if (IsDemoMode)
        {
            var item = new StatusStoryItem
            {
                Id = $"demo-st-{Guid.NewGuid():N}",
                SenderJid = "me",
                SenderName = "Mi estado",
                FromMe = true,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Kind = "image",
                Text = caption ?? string.Empty,
                IsViewed = true
            };
            item.MediaPath = path;
            StatusStories.Insert(0, item);
            OnPropertyChanged(nameof(HasStatuses));
            return;
        }

        await _core.PostImageStatusAsync(path, caption);
    }

    private void LoadDemoStatuses()
    {
        if (StatusStories.Count > 0 && IsDemoMode) return;
        var bundle = DemoDataService.CreateShowcaseBundle();
        StatusStories.Clear();
        foreach (var st in bundle.Statuses)
        {
            StatusStories.Add(MapStatus(st));
        }
        OnPropertyChanged(nameof(HasStatuses));
    }

    [RelayCommand]
    public async Task StartVoiceCallAsync()
    {
        if (SelectedChat is null || IsNonChatBroadcastOrChannel(SelectedChat.Id)) return;
        await StartCallByChatIdAsync(SelectedChat.Id, SelectedChat.Name, isVideo: false);
    }

    [RelayCommand]
    public async Task StartVideoCallAsync()
    {
        if (SelectedChat is null || IsNonChatBroadcastOrChannel(SelectedChat.Id)) return;
        await StartCallByChatIdAsync(SelectedChat.Id, SelectedChat.Name, isVideo: true);
    }

    public async Task JoinCallLinkAsync(string linkOrToken, bool isVideo = false)
    {
        var clean = (linkOrToken ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean) || !string.IsNullOrEmpty(ActiveCallPhase)) return;
        _audio.Stop();
        ClearError();
        if (IsDemoMode)
        {
            await StartCallByChatIdAsync("calllink:demo", Loc.T("Enlace de llamada"), isVideo);
            return;
        }
        await _core.JoinCallLinkAsync(clean, isVideo);
    }

    public static (bool IsCallLink, bool IsVideo) TryDetectWhatsAppCallLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return (false, false);
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return (false, false);
        if (!string.Equals(uri.Host, "call.whatsapp.com", StringComparison.OrdinalIgnoreCase)) return (false, false);
        bool isVideo = uri.AbsolutePath.Contains("/video/", StringComparison.OrdinalIgnoreCase);
        return (true, isVideo);
    }

    public async Task StartCallByChatIdAsync(string chatId, string peerName, bool isVideo = false)
    {
        if (!string.IsNullOrEmpty(ActiveCallPhase)) return;
        _audio.Stop();
        ClearError();

        if (IsDemoMode)
        {
            var callId = $"demo-call-{Guid.NewGuid():N}";
            ActiveCallId = callId;
            ActiveCallChatId = chatId;
            ActiveCallPeerName = peerName;
            ActiveCallIsVideo = isVideo;
            IsCallMuted = false;
            IsCallCameraEnabled = isVideo;
            HasLocalVideoFrame = false;
            HasRemoteVideoFrame = false;
            CallElapsedText = "00:00";
            ActiveCallPhase = "dialing";

            if (isVideo)
            {
                _videoCall.CameraEnabled = true;
                _ = _videoCall.StartAsync(null, isDemo: true);
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var entry = new CallEntryDto
            {
                Id = callId,
                ChatId = chatId,
                PeerName = peerName,
                IsVideo = isVideo,
                IsIncoming = false,
                Outcome = "ringing",
                Timestamp = now
            };
            _demoCalls.Insert(0, entry);
            SyncDemoCallHistory();

            _ = Task.Run(async () =>
            {
                await Task.Delay(900);
                RunOnUi(() =>
                {
                    if (ActiveCallId == callId && ActiveCallPhase == "dialing")
                        ActiveCallPhase = "ringing";
                });
                await Task.Delay(1200);
                RunOnUi(() =>
                {
                    if (ActiveCallId == callId && ActiveCallPhase == "ringing")
                    {
                        _callConnectedAt = DateTimeOffset.UtcNow;
                        _callTimer?.Start();
                        ActiveCallPhase = "active";
                        entry.Outcome = "active";
                        SyncDemoCallHistory();
                    }
                });
            });
            return;
        }

        await _core.StartCallAsync(chatId, isVideo);
    }

    [RelayCommand]
    public async Task ToggleCallCameraAsync()
    {
        if (!ActiveCallIsVideo || string.IsNullOrEmpty(ActiveCallId)) return;
        if (IsCallScreenSharing)
        {
            await _videoCall.StopScreenShareAsync();
        }
        IsCallCameraEnabled = !IsCallCameraEnabled;
        _videoCall.CameraEnabled = IsCallCameraEnabled;
        if (!IsCallCameraEnabled) HasLocalVideoFrame = false;
        if (!IsDemoMode)
        {
            await _core.SetCallVideoEnabledAsync(IsCallCameraEnabled);
        }
    }

    public async Task StartCallScreenShareAsync(Services.ScreenTargetInfo monitor)
    {
        if (!ActiveCallIsVideo || string.IsNullOrEmpty(ActiveCallId)) return;
        if (!IsCallCameraEnabled)
        {
            IsCallCameraEnabled = true;
            _videoCall.CameraEnabled = true;
            if (!IsDemoMode)
            {
                await _core.SetCallVideoEnabledAsync(true);
            }
        }
        await _videoCall.StartScreenShareAsync(monitor);
    }

    public async Task StopCallScreenShareAsync()
    {
        await _videoCall.StopScreenShareAsync();
    }

    public async Task SwitchCallCameraAsync(string deviceId)
    {
        if (IsCallScreenSharing)
        {
            await _videoCall.StopScreenShareAsync();
        }
        await _videoCall.SwitchCameraAsync(deviceId);
        OnPropertyChanged(nameof(ActiveCameraId));
    }

    // --- Communities & Channels ---

    private string? ResolveKnownAvatarPath(string id, string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            _avatarCache[id] = explicitPath;
            return explicitPath;
        }
        if (_avatarCache.TryGetValue(id, out var cached) && File.Exists(cached))
        {
            return cached;
        }
        var chatPath = _allChats.FirstOrDefault(c => c.Id == id)?.AvatarPath;
        if (!string.IsNullOrWhiteSpace(chatPath) && File.Exists(chatPath))
        {
            _avatarCache[id] = chatPath;
            return chatPath;
        }
        return null;
    }

    private void SetCommunitiesFromDtos(List<CommunityDto> dtos)
    {
        var previousOverviewId = SelectedCommunityOverview?.Id;
        Communities.Clear();
        foreach (var dto in dtos)
        {
            var commAvatar = ResolveKnownAvatarPath(dto.Id, dto.AvatarPath);
            var announcementCount = dto.Subgroups.FirstOrDefault(s => s.IsAnnouncement)?.ParticipantCount ?? 0u;
            var maxSubgroupCount = dto.Subgroups.Select(s => s.ParticipantCount).DefaultIfEmpty(0u).Max();
            var effectiveParticipants = announcementCount > 0
                ? Math.Max(announcementCount, dto.ParticipantCount)
                : Math.Max(dto.ParticipantCount, maxSubgroupCount);
            var item = new CommunityItem
            {
                Id = dto.Id,
                Name = dto.Name,
                Description = dto.Description ?? string.Empty,
                ParticipantCount = effectiveParticipants,
                AvatarPath = commAvatar
            };
            foreach (var sg in dto.Subgroups)
            {
                var sgAvatar = ResolveKnownAvatarPath(sg.Id, sg.AvatarPath)
                    ?? (sg.IsAnnouncement ? commAvatar : null);
                var sgItem = new CommunitySubgroupItem
                {
                    CommunityId = dto.Id,
                    CommunityName = dto.Name,
                    Id = sg.Id,
                    Name = sg.Name,
                    ParticipantCount = sg.ParticipantCount,
                    IsAnnouncement = sg.IsAnnouncement,
                    IsGeneral = sg.IsGeneral,
                    AvatarPath = sgAvatar
                };
                sgItem.SyncFromChat(_allChats.FirstOrDefault(c => c.Id == sg.Id));
                item.Subgroups.Add(sgItem);
            }
            item.RefreshSidebarSubgroups();
            Communities.Add(item);
        }
        OnPropertyChanged(nameof(HasCommunities));
        if (!string.IsNullOrEmpty(previousOverviewId))
        {
            SelectedCommunityOverview = Communities.FirstOrDefault(c => c.Id == previousOverviewId);
        }
        RefreshFilteredCommunitiesAndChannels();
    }

    private void SyncCommunitiesWithChats()
    {
        if (Communities.Count == 0) return;
        foreach (var comm in Communities)
        {
            foreach (var sg in comm.Subgroups)
            {
                sg.SyncFromChat(_allChats.FirstOrDefault(c => c.Id == sg.Id));
            }
            comm.RefreshSidebarSubgroups();
        }
    }

    private void RefreshFilteredCommunitiesAndChannels()
    {
        var q = CommunitiesSearchQuery.Trim();
        FilteredCommunities.Clear();
        foreach (var comm in Communities)
        {
            if (string.IsNullOrEmpty(q) ||
                comm.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                comm.Subgroups.Any(sg => sg.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || sg.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                FilteredCommunities.Add(comm);
            }
        }

        FilteredChannels.Clear();
        foreach (var ch in Channels)
        {
            if (string.IsNullOrEmpty(q) ||
                ch.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                ch.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredChannels.Add(ch);
            }
        }
    }

    partial void OnCommunitiesSearchQueryChanged(string value) => RefreshFilteredCommunitiesAndChannels();

    partial void OnSelectedCommunityOverviewChanged(CommunityItem? value)
    {
        OnPropertyChanged(nameof(HasSelectedCommunityOverview));
        OnPropertyChanged(nameof(SelectedCommunityOverviewAvatar));
        OnPropertyChanged(nameof(SelectedCommunityOverviewSubgroups));
        NotifyViewVisibility();
    }

    public void OpenCommunityOverview(CommunityItem? community)
    {
        SelectedChat = null;
        SelectedCommunityOverview = community;
        if (ActiveSection != NavSection.Communities)
        {
            ActiveSection = NavSection.Communities;
        }
        CommunitiesSubTabIndex = 0;
        NotifyViewVisibility();
    }

    [RelayCommand]
    public void CloseCommunityOverview()
    {
        SelectedCommunityOverview = null;
        NotifyViewVisibility();
    }

    private void SetChannelsFromDtos(List<ChannelDto> dtos)
    {
        var previousSelectedId = SelectedChannel?.Id;
        Channels.Clear();
        foreach (var dto in dtos)
        {
            Channels.Add(new ChannelItem
            {
                Id = dto.Id,
                Name = dto.Name,
                Description = dto.Description,
                SubscriberCount = dto.SubscriberCount,
                AvatarPath = ResolveKnownAvatarPath(dto.Id, dto.AvatarPath)
            });
        }
        OnPropertyChanged(nameof(HasChannels));
        RefreshFilteredCommunitiesAndChannels();
        if (!string.IsNullOrEmpty(previousSelectedId))
        {
            SelectedChannel = Channels.FirstOrDefault(c => c.Id == previousSelectedId) ?? Channels.FirstOrDefault();
        }
        else if (SelectedChannel is null && Channels.Count > 0)
        {
            SelectedChannel = Channels[0];
        }
        OnPropertyChanged(nameof(SelectedChannelAvatarImage));
    }

    public async Task OpenOrJoinSubgroupAsync(CommunitySubgroupItem subgroup)
    {
        var displayName = subgroup.IsAnnouncement && !string.IsNullOrWhiteSpace(subgroup.CommunityName)
            ? $"{subgroup.CommunityName} · Avisos"
            : subgroup.Name;

        var existing = _allChats.FirstOrDefault(c => c.Id == subgroup.Id);
        if (existing is null)
        {
            existing = new ChatItem
            {
                Id = subgroup.Id,
                Name = displayName,
                IsGroup = true,
                AvatarPath = subgroup.AvatarPath,
                LastMessage = IsDemoMode ? "Te has unido a este grupo de la comunidad" : string.Empty,
                LastTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            _allChats.Add(existing);

            if (!IsDemoMode)
            {
                if (subgroup.IsAnnouncement || subgroup.IsJoined)
                {
                    await _core.OpenSubgroupAsync(subgroup.Id, displayName);
                }
                else
                {
                    await _core.JoinSubgroupAsync(subgroup.CommunityId, subgroup.Id, displayName);
                }
            }
        }
        else if (!IsDemoMode && string.IsNullOrWhiteSpace(existing.Name))
        {
            existing.Name = displayName;
            await _core.OpenSubgroupAsync(subgroup.Id, displayName);
        }

        subgroup.SyncFromChat(existing);
        SelectedCommunityOverview = null;
        CommunitiesSubTabIndex = 0;

        // Keep Communities sidebar open (ZapFast-style!) and open the real group/announcement chat right in Column 2.
        SelectedChat = existing;
        NotifyViewVisibility();
    }

    [RelayCommand]
    public void ToggleFormatToolbar() => IsFormatToolbarOpen = !IsFormatToolbarOpen;

    public string ActiveTranslationTargetLang => TranslationTargetLangIndex switch
    {
        1 => "en",
        2 => "fr",
        3 => "de",
        4 => "it",
        _ => "es"
    };

    private static int TargetLangCodeToIndex(string? code) => (code ?? "es").Trim().ToLowerInvariant() switch
    {
        "en" => 1,
        "fr" => 2,
        "de" => 3,
        "it" => 4,
        _ => 0
    };

    partial void OnAutoTranslateIncomingChanged(bool value)
    {
        if (_settingsLoaded)
        {
            _settings.Data.AutoTranslateIncoming = value;
            _settings.Save();
        }
        if (value && SelectedChat is not null)
        {
            foreach (var msg in Messages.TakeLast(15))
            {
                MaybeQueueAutoTranslation(msg);
            }
        }
    }

    partial void OnTranslationTargetLangIndexChanged(int value)
    {
        if (_settingsLoaded)
        {
            _settings.Data.TranslationTargetLang = ActiveTranslationTargetLang;
            _settings.Save();
        }
    }

    public void RefreshTranslationModelsSummary()
    {
        if (_translator is null) return;
        var (count, bytes) = _translator.GetDownloadedModelsSummary();
        HasDownloadedTranslationModels = count > 0 || bytes > 0;
        DownloadedTranslationModelsSummary = count == 0
            ? "Sin modelos descargados (se bajan automáticamente la primera vez que traduces un idioma)"
            : $"{count} {(count == 1 ? "modelo local" : "modelos locales")} · {PendingAttachment.FormatBytes(bytes)} en disco";
    }

    [RelayCommand]
    public void ClearTranslationModels()
    {
        _translator?.ClearDownloadedModels();
        RefreshTranslationModelsSummary();
    }

    [RelayCommand]
    public void OpenTranslationModelsFolder()
    {
        if (_translator is null) return;
        try
        {
            Directory.CreateDirectory(_translator.ModelsDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _translator.ModelsDirectory,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public async Task ToggleMessageTranslationAsync(MessageItem msg)
    {
        if (_translator is null || !msg.CanTranslate) return;

        if (msg.HasTranslation)
        {
            msg.TranslatedText = null;
            msg.TranslatedFromLang = null;
            return;
        }
        if (msg.IsTranslating) return;

        var targetLang = ActiveTranslationTargetLang;
        msg.IsTranslating = true;
        msg.TranslationStatusText = "Preparando traductor local…";

        var outcome = await _translator.TranslateMessageAsync(
            msg.ChatId,
            msg.Id,
            msg.Text,
            targetLang,
            onStatusProgress: status => RunOnUi(() => msg.TranslationStatusText = status));

        msg.IsTranslating = false;
        msg.TranslationStatusText = string.Empty;

        if (outcome.Success && !string.IsNullOrWhiteSpace(outcome.TranslatedText))
        {
            msg.TranslatedFromLang = outcome.SourceLanguageCode;
            msg.TranslatedText = outcome.TranslatedText;
            RefreshTranslationModelsSummary();
        }
        else if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage))
        {
            ErrorBannerMessage = outcome.ErrorMessage;
            HasError = true;
        }
    }

    private void MaybeQueueAutoTranslation(MessageItem item)
    {
        if (!AutoTranslateIncoming || _translator is null || item.FromMe || !item.CanTranslate || item.HasTranslation || item.IsTranslating)
        {
            return;
        }
        var targetLang = ActiveTranslationTargetLang;
        var det = LocalLanguageDetector.Detect(item.Text);
        if (det is null || det.Confidence < 0.56 || string.Equals(det.LanguageCode, targetLang, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var ct = _chatSwitchCts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            if (ct.IsCancellationRequested) return;
            RunOnUi(() =>
            {
                if (!item.HasTranslation)
                {
                    item.IsTranslating = true;
                    item.TranslationStatusText = $"Traduciendo del {LocalLanguageDetector.GetDisplayNameEs(det.LanguageCode)}…";
                }
            });
            var outcome = await _translator.TranslateMessageAsync(
                item.ChatId,
                item.Id,
                item.Text,
                targetLang,
                explicitSourceLang: det.LanguageCode,
                onStatusProgress: status => RunOnUi(() => item.TranslationStatusText = status),
                ct: ct);

            RunOnUi(() =>
            {
                item.IsTranslating = false;
                item.TranslationStatusText = string.Empty;
                if (outcome.Success && !string.IsNullOrWhiteSpace(outcome.TranslatedText))
                {
                    item.TranslatedFromLang = outcome.SourceLanguageCode;
                    item.TranslatedText = outcome.TranslatedText;
                    RefreshTranslationModelsSummary();
                }
            });
        }, ct);
    }

    [RelayCommand]
    public async Task RefreshCommunitiesAndChannelsAsync()
    {
        if (IsDemoMode) return;
        await _core.ListCommunitiesAsync();
        await _core.ListChannelsAsync();
    }

    [RelayCommand]
    public void SimulateIncomingDemoCall()
    {
        if (!IsDemoMode || !string.IsNullOrEmpty(ActiveCallPhase)) return;
        var peer = _allChats.FirstOrDefault(c => !c.IsGroup);
        var callId = $"demo-inc-{Guid.NewGuid():N}";
        ActiveCallId = callId;
        ActiveCallChatId = peer?.Id ?? "34611223344@s.whatsapp.net";
        ActiveCallPeerName = peer?.Name ?? "Elena Martínez";
        ActiveCallIsVideo = false;
        IsCallMuted = false;
        CallElapsedText = "00:00";
        ActiveCallPhase = "incoming";
    }

    [RelayCommand]
    public async Task AcceptIncomingCallAsync()
    {
        if (string.IsNullOrEmpty(ActiveCallId)) return;
        _audio.Stop();
        if (IsDemoMode)
        {
            _callConnectedAt = DateTimeOffset.UtcNow;
            _callTimer?.Start();
            ActiveCallPhase = "active";
            if (ActiveCallIsVideo)
            {
                IsCallCameraEnabled = true;
                _videoCall.CameraEnabled = true;
                _ = _videoCall.StartAsync(null, isDemo: true);
            }
            _demoCalls.Insert(0, new CallEntryDto
            {
                Id = ActiveCallId,
                ChatId = ActiveCallChatId,
                PeerName = ActiveCallPeerName,
                IsVideo = ActiveCallIsVideo,
                IsIncoming = true,
                Outcome = "active",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
            SyncDemoCallHistory();
            return;
        }
        await _core.AcceptCallAsync(ActiveCallId, ActiveCallIsVideo);
    }

    [RelayCommand]
    public async Task RejectIncomingCallAsync()
    {
        if (string.IsNullOrEmpty(ActiveCallId)) return;
        var callId = ActiveCallId;
        if (IsDemoMode)
        {
            _demoCalls.Insert(0, new CallEntryDto
            {
                Id = callId,
                ChatId = ActiveCallChatId,
                PeerName = ActiveCallPeerName,
                IsVideo = ActiveCallIsVideo,
                IsIncoming = true,
                Outcome = "rejected",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
            SyncDemoCallHistory();
            EndLocalCallState();
            return;
        }
        await _core.RejectCallAsync(callId);
        EndLocalCallState();
    }

    [RelayCommand]
    public async Task HangupCallAsync()
    {
        if (string.IsNullOrEmpty(ActiveCallId)) return;
        var callId = ActiveCallId;
        if (IsDemoMode)
        {
            var dur = _callConnectedAt.HasValue
                ? (uint)Math.Max(0, (DateTimeOffset.UtcNow - _callConnectedAt.Value).TotalSeconds)
                : 0u;
            var existing = _demoCalls.FirstOrDefault(c => c.Id == callId);
            if (existing is not null)
            {
                existing.Outcome = dur > 0 ? "completed" : "missed";
                existing.DurationSecs = dur;
            }
            SyncDemoCallHistory();
            EndLocalCallState();
            return;
        }
        await _core.HangupCallAsync(callId);
        EndLocalCallState();
    }

    [RelayCommand]
    public async Task ToggleCallMuteAsync()
    {
        if (string.IsNullOrEmpty(ActiveCallId)) return;
        IsCallMuted = !IsCallMuted;
        if (!IsDemoMode)
        {
            await _core.SetCallMutedAsync(ActiveCallId, IsCallMuted);
        }
    }

    private void EndLocalCallState()
    {
        _callTimer?.Stop();
        _callConnectedAt = null;
        _activeVideoPort = null;
        _ = _videoCall.StopAsync();
        ActiveCallId = string.Empty;
        ActiveCallChatId = string.Empty;
        ActiveCallPeerName = string.Empty;
        ActiveCallIsVideo = false;
        ActiveCallIsGroup = false;
        ActiveCallParticipantCount = 0;
        ActiveCallParticipantsSummary = string.Empty;
        OnPropertyChanged(nameof(HasActiveCallParticipantsSummary));
        ActiveCallPhase = string.Empty;
        IsCallMuted = false;
        IsCallCameraEnabled = true;
        HasLocalVideoFrame = false;
        HasRemoteVideoFrame = false;
        CallElapsedText = "00:00";
    }

    private void SyncDemoCallHistory()
    {
        CallHistory.Clear();
        foreach (var c in _demoCalls.OrderByDescending(x => x.Timestamp))
        {
            CallHistory.Add(MapCallEntry(c));
        }
        OnPropertyChanged(nameof(HasCallHistory));
    }

    public async Task PinOrUnpinMessageAsync(MessageItem msg)
    {
        if (SelectedChat is null || msg is null) return;
        bool currentlyPinned = string.Equals(PinnedMessageId, msg.Id, StringComparison.Ordinal);
        bool pin = !currentlyPinned;
        if (pin)
        {
            PinnedMessageId = msg.Id;
            PinnedMessageSender = msg.FromMe ? (Services.Loc.IsEnglish ? "You" : "Tú") : msg.SenderName;
            PinnedMessagePreview = !string.IsNullOrWhiteSpace(msg.Text) ? msg.Text.Trim() : (msg.MediaFilename ?? "Mensaje fijado");
        }
        else
        {
            PinnedMessageId = null;
            PinnedMessageSender = string.Empty;
            PinnedMessagePreview = string.Empty;
        }
        if (!IsDemoMode)
        {
            await _core.PinMessageAsync(SelectedChat.Id, msg.Id, pin);
        }
    }

    public async Task UnpinCurrentMessageAsync()
    {
        if (SelectedChat is null || string.IsNullOrEmpty(PinnedMessageId)) return;
        var mid = PinnedMessageId;
        PinnedMessageId = null;
        PinnedMessageSender = string.Empty;
        PinnedMessagePreview = string.Empty;
        if (!IsDemoMode)
        {
            await _core.PinMessageAsync(SelectedChat.Id, mid, pin: false);
        }
    }

    public async Task ToggleStarMessageAsync(MessageItem msg)
    {
        bool next = !msg.IsStarred;
        msg.IsStarred = next;

        if (IsDemoMode)
        {
            if (_demoMessages.TryGetValue(msg.ChatId, out var list))
            {
                var dto = list.FirstOrDefault(m => m.Id == msg.Id);
                if (dto is not null) dto.IsStarred = next;
            }
            RefreshStarredFromDemo();
            return;
        }

        await _core.ToggleStarAsync(msg.ChatId, msg.Id, next);
    }

    private void RefreshStarredFromDemo()
    {
        StarredMessages.Clear();
        var all = _demoMessages.Values
            .SelectMany(l => l)
            .Where(m => m.IsStarred)
            .OrderByDescending(m => m.Timestamp);
        foreach (var dto in all)
        {
            var isGroup = _allChats.FirstOrDefault(c => c.Id == dto.ChatId)?.IsGroup ?? false;
            StarredMessages.Add(MapMessage(dto, isGroup));
        }
        OnPropertyChanged(nameof(HasStarredMessages));
    }

    public void OpenStarredMessage(MessageItem msg)
    {
        var chat = _allChats.FirstOrDefault(c => c.Id == msg.ChatId);
        if (chat is null) return;
        ActiveSection = NavSection.Chats;
        RefreshFilteredChats();
        SelectedChat = chat;
        NotifyViewVisibility();
    }

    public List<ChatItem> GetForwardCandidateChats() =>
        _allChats.Where(c => !c.IsArchived).OrderByDescending(c => c.LastTimestamp).ToList();

    public async Task ForwardMessageToChatAsync(MessageItem msg, ChatItem targetChat)
    {
        if (IsDemoMode)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var dto = new MessageDto
            {
                Id = $"demo-fwd-{Guid.NewGuid():N}",
                ChatId = targetChat.Id,
                Sender = "me",
                SenderName = "Tú",
                FromMe = true,
                Timestamp = now,
                Text = msg.Text,
                Kind = msg.Kind,
                Status = "delivered",
                MediaPath = msg.MediaPath,
                MediaMime = msg.MediaMime,
                MediaFilename = msg.MediaFilename,
                MediaSize = msg.MediaSize,
                HasDownloadableMedia = msg.HasDownloadableMedia
            };
            if (!_demoMessages.TryGetValue(targetChat.Id, out var list))
            {
                list = [];
                _demoMessages[targetChat.Id] = list;
            }
            list.Add(dto);
            targetChat.LastMessage = $"↪ {dto.Text}";
            targetChat.LastTimestamp = now;
            if (SelectedChat?.Id == targetChat.Id)
            {
                AppendAnimatedMessage(dto, targetChat.IsGroup);
                ScrollToBottomRequested?.Invoke(true);
            }
            RefreshFilteredChats();
            return;
        }

        await _core.ForwardMessageAsync(msg.ChatId, msg.Id, targetChat.Id);
    }

    [RelayCommand]
    public async Task LoadOlderMessagesAsync()
    {
        var chat = SelectedChat;
        if (chat is null || Messages.Count == 0 || IsDemoMode || IsLoadingOlderMessages) return;

        var targetChatId = chat.Id;
        if (HasMoreOlderMessages)
        {
            _isRequestingPhoneHistory = false;
            IsLoadingOlderMessages = true;
            OnPropertyChanged(nameof(ShowLoadOlderHeaderButton));
            var oldestTs = Messages.Min(m => m.Timestamp);
            await _core.LoadMessagesAsync(targetChatId, 40, oldestTs);
        }
        else if (CanRequestPhoneOlderHistory)
        {
            _isRequestingPhoneHistory = true;
            IsLoadingOlderMessages = true;
            OnPropertyChanged(nameof(ShowLoadOlderHeaderButton));
            await _core.FetchOlderMessagesAsync(targetChatId);
        }
        else
        {
            return;
        }

        // Safety timeout: if the phone has no older messages left to send, stop spinner cleanly
        int timeoutMs = _isRequestingPhoneHistory ? 15000 : 8000;
        _ = Task.Run(async () =>
        {
            await Task.Delay(timeoutMs);
            RunOnUi(() =>
            {
                if (IsLoadingOlderMessages && SelectedChat?.Id == targetChatId)
                {
                    _isRequestingPhoneHistory = false;
                    IsLoadingOlderMessages = false;
                    OnPropertyChanged(nameof(ShowLoadOlderHeaderButton));
                }
            });
        });
    }

    [RelayCommand]
    public void ToggleInfoPane()
    {
        IsInfoPaneOpen = !IsInfoPaneOpen;
        if (IsInfoPaneOpen)
        {
            RefreshSharedMedia();
            LoadSelectedChatInfoIfNeeded();
        }
    }

    private void LoadSelectedChatInfoIfNeeded()
    {
        LoadSelectedGroupInfoIfNeeded();
        SelectedChatAbout = string.Empty;
        SelectedChatBusinessBadge = string.Empty;
        SelectedChatStatsText = string.Empty;
        SelectedGroupMetaText = string.Empty;
        SelectedGroupInviteLink = string.Empty;
        IsSelectedChatMeAdmin = false;
        InfoMediaPhotos.Clear();
        InfoMediaDocs.Clear();
        InfoMediaLinks.Clear();
        CommonGroups.Clear();
        NotifyInfoPaneProperties();

        var chat = SelectedChat;
        if (chat is null) return;
        if (IsDemoMode)
        {
            if (!chat.IsGroup)
            {
                SelectedChatAbout = DemoDataService.CreateMockupContactAbout(chat.Id);
                foreach (var g in _allChats.Where(c => c.IsGroup && !c.IsArchived).Take(2))
                {
                    CommonGroups.Add(g);
                }
            }
            else
            {
                SelectedGroupMetaText = "Creado el 12/03/2026";
                IsSelectedChatMeAdmin = true;
            }

            foreach (var m in Messages.Where(x => x.IsImageMedia || x.IsVideoMedia).Reverse())
            {
                InfoMediaPhotos.Add(m);
            }
            foreach (var m in Messages.Where(x => x.Kind is "document" or "audio" or "voice").Reverse())
            {
                InfoMediaDocs.Add(m);
            }
            foreach (var m in Messages.Where(x => !string.IsNullOrWhiteSpace(x.LinkUrl)).Reverse())
            {
                InfoMediaLinks.Add(new SharedLinkItem
                {
                    Title = string.IsNullOrWhiteSpace(m.LinkTitle) ? m.LinkUrl! : m.LinkTitle!,
                    Url = m.LinkUrl!,
                    Subtitle = m.LinkDescription ?? m.FormattedTime
                });
            }
            SelectedChatStatsText = $"{Messages.Count} mensajes · {InfoMediaPhotos.Count + InfoMediaDocs.Count} archivos";
            NotifyInfoPaneProperties();
            return;
        }
        _ = _core.FetchChatInfoAsync(chat.Id);
    }

    private void NotifyInfoPaneProperties()
    {
        OnPropertyChanged(nameof(HasSelectedChatAbout));
        OnPropertyChanged(nameof(HasSelectedChatBusinessBadge));
        OnPropertyChanged(nameof(HasSelectedChatStats));
        OnPropertyChanged(nameof(HasSelectedGroupMeta));
        OnPropertyChanged(nameof(HasSelectedGroupInviteLink));
        OnPropertyChanged(nameof(SelectedGroupMembersHeader));
        OnPropertyChanged(nameof(HasInfoMediaPhotos));
        OnPropertyChanged(nameof(HasInfoMediaDocs));
        OnPropertyChanged(nameof(HasInfoMediaLinks));
        OnPropertyChanged(nameof(HasCommonGroups));
        OnPropertyChanged(nameof(ShowCommonGroupsSection));
        OnPropertyChanged(nameof(ShowInfoMediaTab));
        OnPropertyChanged(nameof(ShowInfoDocsTab));
        OnPropertyChanged(nameof(ShowInfoLinksTab));
        OnPropertyChanged(nameof(ShowSelectedChatSaveContactButton));
        OnPropertyChanged(nameof(ShowSelectedGroupAdminControls));
    }

    partial void OnInfoMediaTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowInfoMediaTab));
        OnPropertyChanged(nameof(ShowInfoDocsTab));
        OnPropertyChanged(nameof(ShowInfoLinksTab));
        OnPropertyChanged(nameof(ShowSelectedChatSaveContactButton));
        OnPropertyChanged(nameof(ShowSelectedGroupAdminControls));
    }

    [RelayCommand]
    public async Task FetchGroupInviteLinkAsync()
    {
        if (SelectedChat is not { IsGroup: true } || IsDemoMode) return;
        await _core.GetGroupInviteLinkAsync(SelectedChat.Id, reset: false);
    }

    [RelayCommand]
    public async Task ResetGroupInviteLinkAsync()
    {
        if (SelectedChat is not { IsGroup: true } || IsDemoMode) return;
        await _core.GetGroupInviteLinkAsync(SelectedChat.Id, reset: true);
    }

    public async Task LeaveSelectedGroupAsync()
    {
        if (SelectedChat is not { IsGroup: true } || IsDemoMode) return;
        await _core.LeaveGroupAsync(SelectedChat.Id);
    }

    public void OpenChatById(string chatId)
    {
        var match = _allChats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            ActiveSection = NavSection.Chats;
            SelectedChat = match;
            NotifyViewVisibility();
        }
    }

    public async Task OpenMemberDirectChatAsync(GroupMemberItem member)
    {
        if (string.IsNullOrWhiteSpace(member.Jid) || IsMeJidMatch(member.Jid)) return;
        var existing = _allChats.FirstOrDefault(c => string.Equals(c.Id, member.Jid, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            OpenChatById(existing.Id);
            return;
        }
        if (!IsDemoMode)
        {
            await _core.StartDirectChatAsync(member.Jid);
        }
    }

    private void LoadSelectedGroupInfoIfNeeded()
    {
        SelectedGroupMembers.Clear();
        GroupMemberSearchQuery = string.Empty;
        RebuildFilteredGroupMembers();
        _pendingMentions.Clear();
        CloseMentionPopup();
        SelectedGroupDescription = string.Empty;
        OnPropertyChanged(nameof(HasGroupMembers));
        OnPropertyChanged(nameof(HasGroupDescription));
        var chat = SelectedChat;
        if (chat is null || !chat.IsGroup) return;

        if (IsDemoMode)
        {
            var (desc, members) = DemoDataService.CreateMockupGroupInfo(chat.Id);
            SelectedGroupDescription = desc;
            foreach (var mem in members)
            {
                SelectedGroupMembers.Add(new GroupMemberItem
                {
                    Jid = mem.Jid,
                    Name = mem.Name,
                    IsAdmin = mem.IsAdmin
                });
            }
            OnPropertyChanged(nameof(HasGroupMembers));
            OnPropertyChanged(nameof(HasGroupDescription));
            return;
        }

        _ = _core.FetchGroupInfoAsync(chat.Id);
    }

    public async Task ToggleMuteChatAsync(ChatItem chat)
    {
        chat.IsMuted = !chat.IsMuted;
        if (SelectedChat?.Id == chat.Id)
        {
            OnPropertyChanged(nameof(SelectedChatMuteButtonText));
        }
        if (!IsDemoMode) await _core.SetMutedAsync(chat.Id, chat.IsMuted);
    }

    [RelayCommand]
    public async Task TogglePinSelectedChatAsync()
    {
        if (SelectedChat is null) return;
        await TogglePinChatAsync(SelectedChat);
        OnPropertyChanged(nameof(SelectedChatPinButtonText));
    }

    [RelayCommand]
    public async Task ToggleFavoriteSelectedChatAsync()
    {
        if (SelectedChat is null) return;
        await ToggleFavoriteChatAsync(SelectedChat);
        OnPropertyChanged(nameof(SelectedChatFavoriteButtonText));
    }

    [RelayCommand]
    public async Task ToggleArchiveSelectedChatAsync()
    {
        if (SelectedChat is null) return;
        await ToggleArchiveChatAsync(SelectedChat);
        OnPropertyChanged(nameof(SelectedChatArchiveButtonText));
    }

    [RelayCommand]
    public void CloseSelectedChat()
    {
        SelectedChat = null;
    }

    [RelayCommand]
    public async Task ToggleMuteSelectedChatAsync()
    {
        if (SelectedChat is null) return;
        await ToggleMuteChatAsync(SelectedChat);
    }

    public async Task EnsureContactsLoadedAsync()
    {
        if (IsDemoMode)
        {
            Contacts.Clear();
            foreach (var c in _allChats.Where(x => !x.IsGroup))
            {
                Contacts.Add(new ContactItem { Jid = c.Id, Name = c.Name });
            }
            return;
        }
        await _core.ListContactsAsync();
    }

    public async Task StartDirectChatAsync(string phoneOrJid)
    {
        var input = phoneOrJid.Trim();
        if (string.IsNullOrEmpty(input)) return;

        if (IsDemoMode)
        {
            var jid = input.Contains('@')
                ? input
                : $"{new string(input.Where(char.IsDigit).ToArray())}@s.whatsapp.net";
            var existing = _allChats.FirstOrDefault(c => c.Id == jid);
            if (existing is null)
            {
                existing = new ChatItem
                {
                    Id = jid,
                    Name = Contacts.FirstOrDefault(x => x.Jid == jid)?.Name ?? $"+{jid.Split('@')[0]}",
                    IsGroup = false,
                    LastTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                };
                _allChats.Add(existing);
            }
            ActiveSection = NavSection.Chats;
            RefreshFilteredChats();
            SelectedChat = existing;
            NotifyViewVisibility();
            return;
        }

        await _core.StartDirectChatAsync(input);
    }

    public async Task CreateGroupAsync(string name, IReadOnlyList<string> participantJids)
    {
        var clean = name.Trim();
        if (string.IsNullOrEmpty(clean) || participantJids.Count == 0) return;

        if (IsDemoMode)
        {
            var gid = $"demo-group-{Guid.NewGuid():N}@g.us";
            var chat = new ChatItem
            {
                Id = gid,
                Name = clean,
                IsGroup = true,
                LastMessage = "Grupo creado",
                LastTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            _allChats.Add(chat);
            _demoMessages[gid] = [];
            ActiveSection = NavSection.Chats;
            RefreshFilteredChats();
            SelectedChat = chat;
            NotifyViewVisibility();
            return;
        }

        await _core.CreateGroupAsync(clean, participantJids);
    }

    private void ApplyChatTypingEvent(string chatId, string? rawSender, string? senderName, string? activity)
    {
        if (string.IsNullOrEmpty(chatId)) return;
        var chat = _allChats.FirstOrDefault(c => c.Id == chatId);
        if (chat is null) return;

        var senderKey = !string.IsNullOrWhiteSpace(rawSender) ? rawSender.Trim() : chat.Id;
        var normalizedActivity = (activity ?? string.Empty).Trim().ToLowerInvariant();
        bool isActive = normalizedActivity is "typing" or "recording";

        if (isActive)
        {
            if (!_typingByChat.TryGetValue(chatId, out var map))
            {
                map = new Dictionary<string, ActiveTypingEntry>(StringComparer.OrdinalIgnoreCase);
                _typingByChat[chatId] = map;
            }
            var resolvedName = ResolveTypingSenderDisplayName(chat, senderKey, senderName);
            map[senderKey] = new ActiveTypingEntry(senderKey, resolvedName, normalizedActivity, DateTimeOffset.UtcNow.AddSeconds(10));

            if (chat.IsGroup && !IsDemoMode && !_avatarCache.ContainsKey(senderKey) && _requestedAvatarIds.Add(senderKey))
            {
                _ = _core.FetchAvatarAsync(senderKey);
            }
        }
        else if (_typingByChat.TryGetValue(chatId, out var map))
        {
            if (!chat.IsGroup)
            {
                map.Clear();
            }
            else
            {
                map.Remove(senderKey);
            }
            if (map.Count == 0)
            {
                _typingByChat.Remove(chatId);
            }
        }

        UpdateChatTypingSummary(chat);
        if (SelectedChat?.Id == chat.Id)
        {
            SyncSelectedChatTypingState(autoScrollIfNewlyShown: isActive);
        }
    }

    private string ResolveTypingSenderDisplayName(ChatItem chat, string senderJid, string? incomingName)
    {
        if (!chat.IsGroup)
        {
            return chat.Name;
        }
        if (!string.IsNullOrWhiteSpace(incomingName) && !string.Equals(incomingName.Trim(), "Contacto", StringComparison.OrdinalIgnoreCase))
        {
            return incomingName.Trim();
        }
        var contact = _allChats.FirstOrDefault(c => !c.IsGroup && string.Equals(c.Id, senderJid, StringComparison.OrdinalIgnoreCase));
        if (contact is not null && !string.IsNullOrWhiteSpace(contact.Name))
        {
            return contact.Name;
        }
        var member = SelectedGroupMembers.FirstOrDefault(m => string.Equals(m.Jid, senderJid, StringComparison.OrdinalIgnoreCase));
        if (member is not null && !string.IsNullOrWhiteSpace(member.Name))
        {
            return member.Name;
        }
        var msg = Messages.LastOrDefault(m => !m.FromMe && string.Equals(m.Sender, senderJid, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.SenderName));
        if (msg is not null)
        {
            return msg.SenderName;
        }
        return senderJid.Split('@')[0];
    }

    private string? ResolveTypingSenderAvatar(ChatItem chat, string senderJid)
    {
        if (_avatarCache.TryGetValue(senderJid, out var cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }
        var contact = _allChats.FirstOrDefault(c => !c.IsGroup && string.Equals(c.Id, senderJid, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(contact?.AvatarPath))
        {
            return contact.AvatarPath;
        }
        var msg = Messages.LastOrDefault(m => !m.FromMe && string.Equals(m.Sender, senderJid, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.SenderAvatarPath));
        if (msg is not null)
        {
            return msg.SenderAvatarPath;
        }
        return !chat.IsGroup ? chat.AvatarPath : null;
    }

    private void UpdateChatTypingSummary(ChatItem chat)
    {
        if (!_typingByChat.TryGetValue(chat.Id, out var map) || map.Count == 0)
        {
            chat.TypingText = string.Empty;
            return;
        }

        var entries = map.Values.ToList();
        if (!chat.IsGroup)
        {
            chat.TypingText = entries.Any(e => e.Activity == "recording")
                ? "grabando audio…"
                : "escribiendo…";
            return;
        }

        static string FormatGroupActivity(List<string> names, bool recording)
        {
            if (names.Count == 0) return string.Empty;
            if (names.Count == 1)
            {
                return recording
                    ? $"{names[0]} está grabando audio…"
                    : $"{names[0]} está escribiendo…";
            }
            var joined = string.Join(", ", names.Take(names.Count - 1)) + " y " + names[^1];
            return recording
                ? $"{joined} están grabando audio…"
                : $"{joined} están escribiendo…";
        }

        var typingNames = entries
            .Where(e => e.Activity != "recording")
            .Select(e => e.DisplayName.TrimStart('~').Trim())
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var recordingNames = entries
            .Where(e => e.Activity == "recording")
            .Select(e => e.DisplayName.TrimStart('~').Trim())
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var parts = new List<string>(2);
        var tLine = FormatGroupActivity(typingNames, recording: false);
        if (!string.IsNullOrEmpty(tLine)) parts.Add(tLine);
        var rLine = FormatGroupActivity(recordingNames, recording: true);
        if (!string.IsNullOrEmpty(rLine)) parts.Add(rLine);
        chat.TypingText = parts.Count > 0 ? string.Join(" · ", parts) : "escribiendo…";
    }

    private void SyncSelectedChatTypingState(bool autoScrollIfNewlyShown)
    {
        bool wasVisible = ShowTypingBubble;
        var chat = SelectedChat;
        SelectedChatTypers.Clear();

        if (chat is not null && _typingByChat.TryGetValue(chat.Id, out var map) && map.Count > 0)
        {
            foreach (var entry in map.Values.Take(3))
            {
                SelectedChatTypers.Add(new TypingParticipantItem
                {
                    SenderJid = entry.SenderJid,
                    DisplayName = entry.DisplayName.TrimStart('~').Trim(),
                    Activity = entry.Activity,
                    AvatarPath = ResolveTypingSenderAvatar(chat, entry.SenderJid)
                });
            }
        }

        bool isVisible = ShowTypingBubble;
        OnPropertyChanged(nameof(ShowTypingBubble));
        OnPropertyChanged(nameof(ShowTypingGroupAvatars));
        OnPropertyChanged(nameof(ShowTypingDots));
        OnPropertyChanged(nameof(ShowTypingMic));
        OnPropertyChanged(nameof(SelectedChatSubtitle));

        if (wasVisible != isVisible || (isVisible && autoScrollIfNewlyShown))
        {
            TypingBubbleVisibilityChanged?.Invoke(isVisible);
        }
    }

    private void ClearChatTyping(string chatId, string? senderJid = null)
    {
        if (!_typingByChat.TryGetValue(chatId, out var map))
        {
            return;
        }
        var chat = _allChats.FirstOrDefault(c => c.Id == chatId);
        if (string.IsNullOrWhiteSpace(senderJid) || chat?.IsGroup != true)
        {
            _typingByChat.Remove(chatId);
        }
        else
        {
            map.Remove(senderJid.Trim());
            if (map.Count == 0)
            {
                _typingByChat.Remove(chatId);
            }
        }
        if (chat is not null)
        {
            UpdateChatTypingSummary(chat);
            if (SelectedChat?.Id == chat.Id)
            {
                SyncSelectedChatTypingState(autoScrollIfNewlyShown: false);
            }
        }
    }

    private void ExpireStaleTypingIndicators()
    {
        if (_typingByChat.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        List<string>? touchedChats = null;
        foreach (var (chatId, map) in _typingByChat)
        {
            List<string>? expiredSenders = null;
            foreach (var (sender, entry) in map)
            {
                if (now >= entry.ExpiresAt)
                {
                    expiredSenders ??= [];
                    expiredSenders.Add(sender);
                }
            }
            if (expiredSenders is not null)
            {
                foreach (var s in expiredSenders) map.Remove(s);
                touchedChats ??= [];
                touchedChats.Add(chatId);
            }
        }
        if (touchedChats is null) return;
        foreach (var chatId in touchedChats)
        {
            if (_typingByChat.TryGetValue(chatId, out var map) && map.Count == 0)
            {
                _typingByChat.Remove(chatId);
            }
            var chat = _allChats.FirstOrDefault(c => c.Id == chatId);
            if (chat is not null)
            {
                UpdateChatTypingSummary(chat);
                if (SelectedChat?.Id == chat.Id)
                {
                    SyncSelectedChatTypingState(autoScrollIfNewlyShown: false);
                }
            }
        }
    }

    public async Task SetChatDisappearingIndexAsync(int index)
    {
        if (_isSyncingDisappearing || SelectedChat is null) return;
        uint secs = index switch
        {
            1 => 86400u,
            2 => 604800u,
            3 => 7776000u,
            _ => 0u
        };
        if (SelectedChat.DisappearingSecs == secs) return;
        SelectedChat.DisappearingSecs = secs;
        if (!IsDemoMode)
        {
            await _core.SetDisappearingAsync(SelectedChat.Id, secs);
        }
    }

    [RelayCommand]
    public async Task ToggleBlockSelectedChatAsync()
    {
        var chat = SelectedChat;
        if (chat is null || chat.IsGroup) return;
        chat.IsBlocked = !chat.IsBlocked;
        OnPropertyChanged(nameof(SelectedChatBlockButtonText));
        if (!IsDemoMode)
        {
            await _core.SetBlockedAsync(chat.Id, chat.IsBlocked);
        }
    }

    public async Task ClearSelectedChatAsync()
    {
        var chat = SelectedChat;
        if (chat is null) return;
        Messages.Clear();
        SharedMediaItems.Clear();
        OnPropertyChanged(nameof(HasSharedMedia));
        chat.LastMessage = string.Empty;
        HasMoreOlderMessages = false;
        if (IsDemoMode)
        {
            if (_demoMessages.TryGetValue(chat.Id, out var list)) list.Clear();
            RefreshStarredFromDemo();
            RefreshFilteredChats();
            return;
        }
        await _core.ClearChatAsync(chat.Id);
    }

    private void RefreshSharedMedia()
    {
        SharedMediaItems.Clear();
        foreach (var m in Messages.Where(x => x.IsImageMedia || x.IsDocumentOrVideo).Reverse().Take(24))
        {
            SharedMediaItems.Add(m);
        }
        OnPropertyChanged(nameof(HasSharedMedia));
    }

    [RelayCommand]
    public void SelectNavSection(string sectionName)
    {
        if (Enum.TryParse<NavSection>(sectionName, ignoreCase: true, out var parsed))
        {
            ActiveSection = parsed;
            if (parsed is NavSection.Chats or NavSection.Unread or NavSection.Archived)
            {
                RefreshFilteredChats();
            }
            else if (parsed == NavSection.Calls)
            {
                if (!IsDemoMode) _ = _core.ListCallsAsync();
                else SyncDemoCallHistory();
            }
            else if (parsed == NavSection.Statuses)
            {
                if (!IsDemoMode) _ = _core.ListStatusesAsync();
                else LoadDemoStatuses();
            }
            else if (parsed == NavSection.Starred)
            {
                if (!IsDemoMode) _ = _core.ListStarredAsync();
                else RefreshStarredFromDemo();
            }
            else if (parsed == NavSection.Communities)
            {
                // Entering Communities: keep open chat only if it belongs to a community subgroup; otherwise show overview cleanly
                if (SelectedChat is not null && !Communities.Any(c => c.Subgroups.Any(sg => sg.Id == SelectedChat.Id)))
                {
                    SelectedChat = null;
                }
                SyncCommunitiesWithChats();
                RefreshFilteredCommunitiesAndChannels();
                if (!IsDemoMode)
                {
                    _ = _core.ListCommunitiesAsync();
                    _ = _core.ListChannelsAsync();
                }
            }
            NotifyViewVisibility();
        }
    }

    [RelayCommand]
    public async Task RequestPhonePairCodeAsync()
    {
        ClearError();
        if (string.IsNullOrWhiteSpace(PhoneNumberInput))
        {
            ShowError("Introduce tu número de teléfono con código de país (ej. +34612345678).");
            return;
        }
        PairCode = string.Empty;
        await _core.PairWithPhoneAsync(PhoneNumberInput);
    }

    [RelayCommand]
    public async Task RelinkAsync()
    {
        ClearError();
        QrImage = null;
        PairCode = string.Empty;
        IsWaitingForQr = true;
        StatusSummary = "Generando nuevo código QR…";
        ActiveSection = NavSection.Link;
        NotifyViewVisibility();
        if (_core.IsRunning)
        {
            await _core.RelinkAsync();
        }
        else
        {
            await SwitchToLiveModeAsync();
        }
    }

    [RelayCommand]
    public async Task LogoutAsync()
    {
        _audio.Stop();
        await _recorder.CancelAsync();
        IsRecordingVoice = false;
        ClearError();
        if (IsDemoMode)
        {
            await SwitchToLiveModeAsync();
            return;
        }
        ClearLocalAccountUiState();
        QrImage = null;
        PairCode = string.Empty;
        IsWaitingForQr = true;
        ConnectionState = ConnectionPhase.LoggedOut;
        StatusSummary = "Cerrando sesión y generando nuevo código QR…";
        TitleBarSubtitle = $"{ActiveAccountLabel} · Sesión cerrada";
        ActiveSection = NavSection.Link;
        NotifyViewVisibility();

        if (!_core.IsRunning)
        {
            var started = await _core.StartAsync(_settings.GetActiveAccountDataDir(), _settings.Data.ProxyUrl);
            if (!started)
            {
                IsWaitingForQr = false;
                ConnectionState = ConnectionPhase.Failed;
                StatusSummary = "No se encontró zapwin-core.exe";
                NotifyViewVisibility();
                return;
            }
        }
        await _core.LogoutAsync();
    }

    private void ClearLocalAccountUiState()
    {
        _chatSwitchCts?.Cancel();
        _allChats.Clear();
        FilteredChats.Clear();
        ReleaseMessages();
        MessageSearchResults.Clear();
        CallHistory.Clear();
        StarredMessages.Clear();
        Communities.Clear();
        Channels.Clear();
        ChannelMessages.Clear();
        SharedMediaItems.Clear();
        InfoMediaPhotos.Clear();
        InfoMediaDocs.Clear();
        InfoMediaLinks.Clear();
        CommonGroups.Clear();
        StorageCategories.Clear();
        HasStorageCategories = false;
        CanClearMediaCache = false;
        StorageTotalSummary = "Pulsa «Analizar» para calcular el espacio ocupado.";
        StorageMediaSummary = string.Empty;
        MeAbout = string.Empty;
        IsAccountPrivacyLoaded = false;
        AccountPrivacyNote = "Conéctate a WhatsApp para ver y modificar la privacidad de tu cuenta.";
        SelectedChatAbout = string.Empty;
        SelectedChatBusinessBadge = string.Empty;
        SelectedChatStatsText = string.Empty;
        SelectedGroupMetaText = string.Empty;
        SelectedGroupInviteLink = string.Empty;
        IsSelectedChatMeAdmin = false;
        SyncedStickers.Clear();
        _rawSyncedStickers.Clear();
        StatusStories.Clear();
        Contacts.Clear();
        SelectedGroupMembers.Clear();
        GroupMemberSearchQuery = string.Empty;
        RebuildFilteredGroupMembers();
        MentionSuggestions.Clear();
        _pendingMentions.Clear();
        _typingByChat.Clear();
        SyncSelectedChatTypingState(autoScrollIfNewlyShown: false);
        _chatDrafts.Clear();
        _avatarCache.Clear();
        _pendingNotificationToasts.Clear();
        SelectedChat = null;
        SelectedChannel = null;
        ActiveStatusStory = null;
        ReplyingTo = null;
        EditingMessage = null;
        PendingAttachment = null;
        ComposerText = string.Empty;
        IsInfoPaneOpen = false;
        IsLightboxOpen = false;
        LightboxImage = null;
        LightboxFilePath = null;
        IsLightboxVideo = false;
        HasMoreOlderMessages = false;
        IsLoadingOlderMessages = false;
        IsSyncing = false;
        SyncProgress = 0;
        EndLocalCallState();
        _avatarCache.Clear();
        _requestedAvatarIds.Clear();
        MeDisplayName = "Sin vincular";
        MeJid = string.Empty;
        _meRawJid = string.Empty;
        MeAvatarImage = null;
        var active = _settings.GetActiveAccount();
        if (!string.IsNullOrEmpty(active.PhoneHint))
        {
            active.PhoneHint = string.Empty;
            _settings.Save();
        }
        OnPropertyChanged(nameof(HasCallHistory));
        OnPropertyChanged(nameof(HasStarredMessages));
        OnPropertyChanged(nameof(HasSharedMedia));
        OnPropertyChanged(nameof(HasSyncedStickers));
        OnPropertyChanged(nameof(HasStatuses));
        UpdateTotalUnread();
    }

    public void StageAttachmentFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        var info = new FileInfo(filePath);
        bool isImage = ImageExtensions.Contains(info.Extension);
        BitmapImage? thumb = null;
        if (isImage)
        {
            try
            {
                thumb = new BitmapImage { DecodePixelWidth = 120 };
                thumb.UriSource = new Uri(filePath);
            }
            catch
            {
            }
        }
        EditingMessage = null;
        PendingAttachment = new PendingAttachment
        {
            FilePath = filePath,
            FileName = info.Name,
            IsImage = isImage,
            FileSizeBytes = info.Length,
            Thumbnail = thumb
        };
    }

    [RelayCommand]
    public void ClearPendingAttachment()
    {
        PendingAttachment = null;
        IsSendViewOnceChecked = false;
    }

    [RelayCommand]
    public async Task SendMessageAsync()
    {
        var chat = SelectedChat;
        var text = ComposerText.Trim();
        var attachment = PendingAttachment;
        if (chat is null || (string.IsNullOrEmpty(text) && attachment is null)) return;

        if (EditingMessage is not null)
        {
            var target = EditingMessage;
            EditingMessage = null;
            ComposerText = string.Empty;
            if (!string.IsNullOrEmpty(text) && text != target.Text)
            {
                await CommitEditMessageAsync(target, text);
            }
            return;
        }

        var quote = ReplyingTo;
        var viewOnce = IsSendViewOnceEnabled && attachment is not null && attachment.SupportsViewOnce;
        var (wireText, mentionedJids) = ResolveOutgoingMentions(text);
        _pendingMentions.Clear();
        CloseMentionPopup();
        ComposerText = string.Empty;
        ReplyingTo = null;
        PendingAttachment = null;
        IsSendViewOnceChecked = false;

        if (attachment is not null)
        {
            if (IsDemoMode)
            {
                SendDemoAttachment(chat, attachment, text, quote);
            }
            else if (attachment.IsImage)
            {
                await _core.SendImageAsync(chat.Id, attachment.FilePath, string.IsNullOrEmpty(text) ? null : text, quote, viewOnce);
            }
            else if (attachment.IsVideo)
            {
                await _core.SendVideoAsync(chat.Id, attachment.FilePath, string.IsNullOrEmpty(text) ? null : text, null, quote, viewOnce, false);
            }
            else
            {
                await _core.SendDocumentAsync(chat.Id, attachment.FilePath, string.IsNullOrEmpty(text) ? null : text, quote, viewOnce);
            }
            return;
        }

        if (IsDemoMode)
        {
            SendDemoMessage(chat, text, quote);
            return;
        }

        await _core.SendTextAsync(chat.Id, wireText, quote, mentionedJids);
    }

    public void UpdateMentionSuggestions(string text, int caretIndex)
    {
        if (SelectedChat is null || !SelectedChat.IsGroup)
        {
            CloseMentionPopup();
            return;
        }

        if (SelectedGroupMembers.Count == 0)
        {
            if (!IsDemoMode && !string.IsNullOrEmpty(text) && text.Contains('@'))
            {
                _ = _core.FetchGroupInfoAsync(SelectedChat.Id);
            }
            CloseMentionPopup();
            return;
        }

        if (string.IsNullOrEmpty(text) || caretIndex <= 0 || caretIndex > text.Length)
        {
            CloseMentionPopup();
            return;
        }

        // Scan backwards from caret for '@' preceded by start or whitespace, with no newline
        int atIdx = -1;
        for (int i = caretIndex - 1; i >= 0; i--)
        {
            char c = text[i];
            if (c == '\r' || c == '\n') break;
            if (c == '@')
            {
                if (i == 0 || char.IsWhiteSpace(text[i - 1]))
                {
                    atIdx = i;
                }
                break;
            }
            if (caretIndex - i > 32) break;
        }

        if (atIdx < 0)
        {
            CloseMentionPopup();
            return;
        }

        var query = text[(atIdx + 1)..caretIndex];
        // Close if user already typed two consecutive spaces after '@'
        if (query.Contains("  ", StringComparison.Ordinal))
        {
            CloseMentionPopup();
            return;
        }

        var matches = new List<GroupMemberItem>();

        bool isEn = Services.Loc.IsEnglish;
        var everyoneName = isEn ? "Everyone" : "Todos";
        if (string.IsNullOrEmpty(query)
            || everyoneName.StartsWith(query, StringComparison.OrdinalIgnoreCase)
            || "todos".StartsWith(query, StringComparison.OrdinalIgnoreCase)
            || "everyone".StartsWith(query, StringComparison.OrdinalIgnoreCase)
            || "all".StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            matches.Add(new GroupMemberItem
            {
                Jid = GroupMemberItem.EveryoneJid,
                Name = everyoneName,
                IsEveryone = true,
                CustomSubtitle = isEn ? "Notify everyone in this group" : "Notificar a todos en este grupo"
            });
        }

        foreach (var m in SelectedGroupMembers)
        {
            if (IsSelfGroupMember(m)) continue;
            if (!string.IsNullOrEmpty(query)
                && !m.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !m.PhoneLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !m.Jid.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(m.AvatarPath))
            {
                m.AvatarPath = ResolveKnownAvatarPath(m.Jid);
            }
            matches.Add(m);
            if (matches.Count >= 9) break;
        }

        if (matches.Count == 0)
        {
            CloseMentionPopup();
            return;
        }

        _mentionTriggerIndex = atIdx;
        _mentionQueryLength = caretIndex - atIdx;

        MentionSuggestions.Clear();
        foreach (var m in matches)
        {
            MentionSuggestions.Add(m);
        }
        SelectedMentionIndex = 0;
        IsMentionPopupOpen = true;
    }

    private bool IsSelfGroupMember(GroupMemberItem m)
    {
        if (m.IsEveryone) return false;
        if (string.Equals(m.Jid, "me", StringComparison.OrdinalIgnoreCase)) return true;

        var mUser = m.Jid.Split('@')[0].Split(':')[0];
        var meUser = MeJid.Split('@')[0].Split(':')[0];
        if (!string.IsNullOrEmpty(meUser) && string.Equals(mUser, meUser, StringComparison.OrdinalIgnoreCase)) return true;

        if (!string.IsNullOrWhiteSpace(_meRawJid))
        {
            var rawUser = _meRawJid.Split('@')[0].Split(':')[0];
            if (string.Equals(m.Jid, _meRawJid, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(rawUser) && string.Equals(mUser, rawUser, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        var trimmed = m.Name.Trim();
        if (string.Equals(trimmed, "Tú", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "You", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public void MoveMentionSelection(int delta)
    {
        if (!IsMentionPopupOpen || MentionSuggestions.Count == 0) return;
        int next = SelectedMentionIndex + delta;
        if (next < 0) next = MentionSuggestions.Count - 1;
        else if (next >= MentionSuggestions.Count) next = 0;
        SelectedMentionIndex = next;
    }

    public void CloseMentionPopup()
    {
        if (IsMentionPopupOpen) IsMentionPopupOpen = false;
        if (MentionSuggestions.Count > 0) MentionSuggestions.Clear();
        SelectedMentionIndex = -1;
        _mentionTriggerIndex = -1;
        _mentionQueryLength = 0;
    }

    public (string NewText, int NewCaretIndex) ApplyMentionSuggestion(GroupMemberItem member, string currentText)
    {
        int start = _mentionTriggerIndex;
        int length = _mentionQueryLength;
        if (start < 0 || start > currentText.Length || start + length > currentText.Length)
        {
            CloseMentionPopup();
            return (currentText, currentText.Length);
        }

        var cleanName = member.Name.Trim();
        var insertion = $"@{cleanName} ";
        var newText = string.Concat(currentText.AsSpan(0, start), insertion, currentText.AsSpan(start + length));
        _pendingMentions[cleanName] = member.Jid;
        CloseMentionPopup();
        return (newText, start + insertion.Length);
    }

    private (string WireText, List<string> MentionedJids) ResolveOutgoingMentions(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('@') || SelectedChat is null || !SelectedChat.IsGroup)
        {
            return (text, []);
        }

        // Combine explicitly picked mentions and any exact @MemberName typed in the composer
        var candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _pendingMentions)
        {
            candidates[kv.Key] = kv.Value;
        }
        foreach (var member in SelectedGroupMembers)
        {
            var name = member.Name.Trim();
            if (!string.IsNullOrEmpty(name) && member.Jid != "me" && !candidates.ContainsKey(name))
            {
                candidates[name] = member.Jid;
            }
        }

        // Also support typing @Todos / @Everyone / @all manually in group chats
        candidates.TryAdd("Todos", GroupMemberItem.EveryoneJid);
        candidates.TryAdd("Everyone", GroupMemberItem.EveryoneJid);
        candidates.TryAdd("all", GroupMemberItem.EveryoneJid);

        string wire = text;
        var mentionedJids = new List<string>();
        // Longest names first so "@Diego ABP" matches before "@Diego"
        foreach (var kv in candidates.OrderByDescending(k => k.Key.Length))
        {
            var token = "@" + kv.Key;
            if (!wire.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;

            var jid = kv.Value;
            if (string.Equals(jid, GroupMemberItem.EveryoneJid, StringComparison.Ordinal))
            {
                wire = ReplaceMentionToken(wire, token, "@all");
                if (!mentionedJids.Any(x => string.Equals(x, GroupMemberItem.EveryoneJid, StringComparison.Ordinal)))
                {
                    mentionedJids.Add(GroupMemberItem.EveryoneJid);
                }
                continue;
            }

            var user = jid.Split('@')[0].Split(':')[0];
            if (string.IsNullOrEmpty(user)) continue;

            wire = ReplaceMentionToken(wire, token, "@" + user);
            if (!mentionedJids.Contains(jid, StringComparer.OrdinalIgnoreCase))
            {
                mentionedJids.Add(jid);
            }
        }

        return (wire, mentionedJids);
    }

    private static string ReplaceMentionToken(string input, string token, string replacement)
    {
        int idx = 0;
        var sb = new System.Text.StringBuilder(input.Length);
        while (idx < input.Length)
        {
            int found = input.IndexOf(token, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                sb.Append(input, idx, input.Length - idx);
                break;
            }
            bool prevOk = found == 0 || char.IsWhiteSpace(input[found - 1]) || "([{\"'¿¡".Contains(input[found - 1]);
            int after = found + token.Length;
            bool nextOk = after == input.Length || char.IsWhiteSpace(input[after]) || ".,;:!?)]}\"'".Contains(input[after]);
            if (prevOk && nextOk)
            {
                sb.Append(input, idx, found - idx);
                sb.Append(replacement);
                idx = after;
            }
            else
            {
                sb.Append(input, idx, found - idx + 1);
                idx = found + 1;
            }
        }
        return sb.ToString();
    }

    private async Task CommitEditMessageAsync(MessageItem target, string newText)
    {
        target.Text = newText;
        target.IsEdited = true;

        if (IsDemoMode)
        {
            if (_demoMessages.TryGetValue(target.ChatId, out var list))
            {
                var dto = list.FirstOrDefault(m => m.Id == target.Id);
                if (dto is not null)
                {
                    dto.Text = newText;
                    dto.IsEdited = true;
                }
            }
            return;
        }

        await _core.EditMessageAsync(target.ChatId, target.Id, newText);
    }

    public async Task DeleteMessageInternalAsync(MessageItem target, bool forEveryone)
    {
        Messages.Remove(target);
        if (IsDemoMode)
        {
            if (_demoMessages.TryGetValue(target.ChatId, out var list))
            {
                list.RemoveAll(m => m.Id == target.Id);
            }
            return;
        }
        await _core.DeleteMessageAsync(target.ChatId, target.Id, forEveryone);
    }

    [RelayCommand]
    public void StartReply(MessageItem? msg)
    {
        if (msg is null) return;
        EditingMessage = null;
        var senderLabel = msg.FromMe ? (Services.Loc.IsEnglish ? "You" : "Tú") : msg.SenderName;
        ReplyingTo = new QuotedPreview(msg.Id, senderLabel, msg.QuoteDisplaySummary, msg.BestQuoteThumbnail);
    }

    [RelayCommand]
    public void StartEdit(MessageItem? msg)
    {
        if (msg is null || !msg.CanEdit) return;
        ReplyingTo = null;
        PendingAttachment = null;
        EditingMessage = msg;
        ComposerText = msg.ShowBodyText ? msg.Text : string.Empty;
    }

    [RelayCommand]
    public void CancelComposerContext()
    {
        ReplyingTo = null;
        if (EditingMessage is not null)
        {
            EditingMessage = null;
            ComposerText = string.Empty;
        }
    }

    public async Task ReactInternalAsync(MessageItem msg, string emoji)
    {
        if (!string.IsNullOrWhiteSpace(emoji))
        {
            RecordRecentEmoji(emoji);
        }
        if (IsDemoMode)
        {
            if (_demoMessages.TryGetValue(msg.ChatId, out var list))
            {
                var dto = list.FirstOrDefault(m => m.Id == msg.Id);
                if (dto is not null)
                {
                    var existing = dto.Reactions.FirstOrDefault(r => r.FromMe);
                    if (existing is not null && existing.Emoji == emoji)
                    {
                        dto.Reactions.Remove(existing);
                    }
                    else
                    {
                        if (existing is not null) dto.Reactions.Remove(existing);
                        dto.Reactions.Add(new ReactionDto { Emoji = emoji, Sender = "me", SenderName = "Tú", FromMe = true });
                    }
                    msg.SetReactions(dto.Reactions, (s, fm, nm) => ResolveReactionSender(s, fm, nm, msg.ChatId));
                }
            }
            return;
        }

        await _core.ReactAsync(msg.ChatId, msg.Id, emoji);
    }

    public (string DisplayName, string? AvatarPath) ResolveReactionSender(
        string senderJid,
        bool fromMe,
        string? explicitName,
        string chatId)
    {
        if (fromMe || string.Equals(senderJid, "me", StringComparison.OrdinalIgnoreCase))
        {
            var myAvatar = !string.IsNullOrWhiteSpace(_meRawJid) ? ResolveKnownAvatarPath(_meRawJid) : null;
            return ("Tú", myAvatar);
        }

        var chat = _allChats.FirstOrDefault(c => c.Id == chatId);
        string? avatar = ResolveKnownAvatarPath(senderJid);
        if (avatar is null && chat is not null && !chat.IsGroup)
        {
            avatar = chat.AvatarPath;
        }

        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            return (explicitName.Trim(), avatar);
        }

        if (!string.IsNullOrWhiteSpace(senderJid))
        {
            var bare = senderJid.Split('@')[0].Split(':')[0];
            var member = SelectedGroupMembers.FirstOrDefault(m =>
                string.Equals(m.Jid, senderJid, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(bare) && m.Jid.StartsWith(bare + "@", StringComparison.OrdinalIgnoreCase)));
            if (member is not null && !string.IsNullOrWhiteSpace(member.Name))
            {
                return (member.Name, avatar ?? ResolveKnownAvatarPath(member.Jid));
            }

            var contact = Contacts.FirstOrDefault(c =>
                string.Equals(c.Jid, senderJid, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(bare) && c.Jid.StartsWith(bare + "@", StringComparison.OrdinalIgnoreCase)));
            if (contact is not null && !string.IsNullOrWhiteSpace(contact.Name))
            {
                return (contact.Name, avatar);
            }

            if (chat is not null && !chat.IsGroup && !string.IsNullOrWhiteSpace(chat.Name))
            {
                return (chat.Name, avatar);
            }

            if (bare.Length >= 7 && bare.All(char.IsDigit))
            {
                return (ChatItem.FormatPhoneFromJidOrNumber(bare, senderJid) ?? $"+{bare}", avatar);
            }
            if (!string.IsNullOrWhiteSpace(bare))
            {
                return (bare, avatar);
            }
        }

        return (chat is not null && !chat.IsGroup && !string.IsNullOrWhiteSpace(chat.Name) ? chat.Name : "Contacto", avatar);
    }

    public bool PrepareReactionPopup(ReactionChip chip)
    {
        var msg = Messages.FirstOrDefault(m => m.Id == chip.MessageId && m.ChatId == chip.ChatId)
            ?? Messages.FirstOrDefault(m => m.Id == chip.MessageId);
        if (msg is null || msg.ReactionDetails.Count == 0)
        {
            return false;
        }

        _reactionPopupMessage = msg;
        _reactionPopupActiveFilter = msg.Reactions.Count > 1 ? chip.Emoji : string.Empty;
        RebuildReactionPopupView();
        return true;
    }

    public void FilterReactionPopup(string emojiKey)
    {
        _reactionPopupActiveFilter = emojiKey ?? string.Empty;
        RebuildReactionPopupView();
    }

    public async Task RemoveOwnReactionFromPopupAsync(ReactionDetailItem detail)
    {
        if (!detail.FromMe || _reactionPopupMessage is null) return;
        await ReactInternalAsync(_reactionPopupMessage, string.Empty);
    }

    private void RebuildReactionPopupView()
    {
        ReactionPopupTabs.Clear();
        ReactionPopupItems.Clear();
        if (_reactionPopupMessage is null) return;

        int total = _reactionPopupMessage.ReactionDetails.Count;
        ReactionPopupTitle = total == 1 ? "1 reacción" : $"{total} reacciones";

        bool hasMultipleEmojiGroups = _reactionPopupMessage.Reactions.Count > 1;
        ShowReactionPopupTabs = hasMultipleEmojiGroups;
        if (hasMultipleEmojiGroups)
        {
            ReactionPopupTabs.Add(new ReactionFilterTabItem
            {
                Key = string.Empty,
                Label = $"Todas {total}",
                IsSelected = string.IsNullOrEmpty(_reactionPopupActiveFilter)
            });
            foreach (var group in _reactionPopupMessage.Reactions)
            {
                ReactionPopupTabs.Add(new ReactionFilterTabItem
                {
                    Key = group.Emoji,
                    Label = $"{group.Emoji} {group.Count}",
                    IsSelected = string.Equals(_reactionPopupActiveFilter, group.Emoji, StringComparison.Ordinal)
                });
            }
        }

        var items = string.IsNullOrEmpty(_reactionPopupActiveFilter)
            ? _reactionPopupMessage.ReactionDetails
            : _reactionPopupMessage.ReactionDetails
                .Where(d => string.Equals(d.Emoji, _reactionPopupActiveFilter, StringComparison.Ordinal))
                .ToList();

        foreach (var item in items)
        {
            ReactionPopupItems.Add(item);
        }
    }

    public async Task DownloadOrOpenMediaAsync(MessageItem msg)
    {
        if (msg.HasStickerAudio && !string.IsNullOrEmpty(msg.StickerAudioPath))
        {
            _audio.TogglePlayPause(msg.Id, msg.StickerAudioPath);
            return;
        }
        if (msg.HasLocalMedia && !string.IsNullOrEmpty(msg.MediaPath))
        {
            if (msg.IsImageMedia || msg.IsVideoMedia) OpenLightbox(msg);
            else if (msg.IsVoiceOrAudio)
            {
                MarkVoiceNotePlayedIfNeeded(msg);
                _audio.TogglePlayPause(msg.Id, msg.MediaPath);
            }
            else
            {
                await OpenLocalDocumentExternallyAsync(msg.MediaPath, msg.MediaFilename);
            }
            return;
        }

        if (!IsDemoMode && msg.HasDownloadableMedia && !msg.IsDownloadingMedia)
        {
            msg.IsDownloadingMedia = true;
            if (msg.Kind == "document")
            {
                _pendingOpenDocumentId = msg.Id;
            }
            await _core.DownloadMediaAsync(msg.ChatId, msg.Id);
        }
    }

    private async Task OpenLocalDocumentExternallyAsync(string sourcePath, string? displayFileName)
    {
        try
        {
            if (!File.Exists(sourcePath))
            {
                ShowError("El archivo descargado ya no existe en disco.");
                return;
            }

            // MSIX virtualizes LocalAppData so external apps (Edge, Acrobat, Word) cannot open
            // paths inside LocalCache directly. Export to real user Downloads\ZapWin with the real filename!
            var downloadsRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "ZapWin");
            Directory.CreateDirectory(downloadsRoot);

            var rawName = !string.IsNullOrWhiteSpace(displayFileName)
                ? displayFileName.Trim()
                : Path.GetFileName(sourcePath);
            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                rawName = rawName.Replace(invalid, '_');
            }
            if (string.IsNullOrWhiteSpace(rawName))
            {
                rawName = Path.GetFileName(sourcePath);
            }
            if (!Path.HasExtension(rawName) && Path.HasExtension(sourcePath))
            {
                rawName += Path.GetExtension(sourcePath);
            }

            var targetPath = Path.Combine(downloadsRoot, rawName);
            try
            {
                var srcInfo = new FileInfo(sourcePath);
                if (!File.Exists(targetPath) || new FileInfo(targetPath).Length != srcInfo.Length)
                {
                    File.Copy(sourcePath, targetPath, overwrite: true);
                }
            }
            catch
            {
                // If locked (already open in viewer), copy with a unique suffix
                var stem = Path.GetFileNameWithoutExtension(rawName);
                var ext = Path.GetExtension(rawName);
                targetPath = Path.Combine(downloadsRoot, $"{stem}_{DateTime.Now:HHmmss}{ext}");
                File.Copy(sourcePath, targetPath, overwrite: true);
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = targetPath,
                    UseShellExecute = true
                });
                return;
            }
            catch
            {
                var file = await StorageFile.GetFileFromPathAsync(targetPath);
                var launched = await Launcher.LaunchFileAsync(file);
                if (!launched)
                {
                    ShowError($"No se encontró una aplicación predeterminada para abrir «{rawName}».");
                }
            }
        }
        catch (Exception ex)
        {
            ShowError($"No se pudo abrir el archivo: {ex.Message}");
        }
    }

    public void SeekAudioPlayback(MessageItem msg, double fraction)
    {
        if (msg is null) return;
        double clamped = Math.Clamp(fraction, 0.0, 1.0);
        msg.AudioProgress = clamped * 100.0;
        if (msg.HasLocalMedia && !string.IsNullOrWhiteSpace(msg.MediaPath))
        {
            _audio.Seek(msg.Id, msg.MediaPath, clamped);
        }
        else
        {
            _ = DownloadOrOpenMediaAsync(msg);
        }
    }

    public void ToggleAudioPlayback(MessageItem msg)
    {
        if (!msg.HasLocalMedia || string.IsNullOrEmpty(msg.MediaPath))
        {
            _ = DownloadOrOpenMediaAsync(msg);
            return;
        }
        MarkVoiceNotePlayedIfNeeded(msg);
        _audio.TogglePlayPause(msg.Id, msg.MediaPath);
    }

    private void MarkVoiceNotePlayedIfNeeded(MessageItem msg)
    {
        if (IsDemoMode || msg.FromMe || !msg.IsVoiceOrAudio || msg.IsPlayingAudio) return;
        if (_markedPlayedMessageIds.Add($"{msg.ChatId}:{msg.Id}"))
        {
            _ = _core.MarkPlayedAsync(msg.ChatId, msg.Id);
        }
    }

    public void OpenLightbox(MessageItem msg)
    {
        if (!msg.HasLocalMedia || string.IsNullOrEmpty(msg.MediaPath)) return;
        try
        {
            LightboxCaption = msg.ShowBodyText ? msg.Text : (msg.MediaFilename ?? msg.SenderName);
            LightboxFilePath = msg.MediaPath;
            if (msg.IsVideoMedia)
            {
                _audio.Stop();
                LightboxImage = null;
                IsLightboxVideo = true;
                IsLightboxOpen = true;
                LightboxVideoSourceChanged?.Invoke(msg.MediaPath);
            }
            else
            {
                IsLightboxVideo = false;
                LightboxVideoSourceChanged?.Invoke(null);
                LightboxImage = new BitmapImage { AutoPlay = true, UriSource = new Uri(msg.MediaPath) };
                IsLightboxOpen = true;
            }
        }
        catch (Exception ex)
        {
            ShowError($"No se pudo abrir el archivo multimedia: {ex.Message}");
        }
    }

    [RelayCommand]
    public void CloseLightbox()
    {
        IsLightboxOpen = false;
        IsLightboxVideo = false;
        LightboxVideoSourceChanged?.Invoke(null);
        LightboxImage = null;
        LightboxFilePath = null;
    }

    [RelayCommand]
    public async Task OpenLightboxExternallyAsync()
    {
        if (string.IsNullOrEmpty(LightboxFilePath) || !File.Exists(LightboxFilePath)) return;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(LightboxFilePath);
            await Launcher.LaunchFileAsync(file);
        }
        catch (Exception ex)
        {
            ShowError($"No se pudo abrir externamente: {ex.Message}");
        }
    }

    public async Task TogglePinChatAsync(ChatItem chat)
    {
        chat.IsPinned = !chat.IsPinned;
        RefreshFilteredChats();
        if (!IsDemoMode) await _core.SetPinnedAsync(chat.Id, chat.IsPinned);
    }

    public async Task ToggleFavoriteChatAsync(ChatItem chat)
    {
        chat.IsFavorite = !chat.IsFavorite;
        if (SelectedChat?.Id == chat.Id)
        {
            OnPropertyChanged(nameof(SelectedChatFavoriteButtonText));
        }
        RefreshFilteredChats();
        if (!IsDemoMode) await _core.SetFavoriteChatAsync(chat.Id, chat.IsFavorite);
    }

    public async Task DeleteChatAsync(ChatItem chat)
    {
        var chatId = chat.Id;
        RemoveSingleChat(chatId);
        if (IsDemoMode)
        {
            _demoMessages.Remove(chatId);
            RefreshStarredFromDemo();
            return;
        }
        await _core.DeleteChatAsync(chatId);
    }

    public async Task ToggleArchiveChatAsync(ChatItem chat)
    {
        chat.IsArchived = !chat.IsArchived;
        RefreshFilteredChats();
        if (!IsDemoMode) await _core.SetArchivedAsync(chat.Id, chat.IsArchived);
    }

    public async Task MarkChatUnreadAsync(ChatItem chat)
    {
        if (SelectedChat?.Id == chat.Id)
        {
            SelectedChat = null;
        }
        if (chat.UnreadCount == 0) chat.UnreadCount = 1;
        UpdateTotalUnread();
        if (!IsDemoMode) await _core.MarkUnreadAsync(chat.Id);
    }

    public void RequestChatAvatarIfNeeded(string? chatId)
    {
        if (IsDemoMode || ConnectionState != ConnectionPhase.Connected || string.IsNullOrWhiteSpace(chatId))
        {
            return;
        }
        if (_requestedAvatarIds.Add(chatId))
        {
            _ = _core.FetchAvatarAsync(chatId);
        }
    }

    partial void OnIsInfoPaneCompactOverlayChanged(bool value)
    {
        if (IsDemoMode) return;

        if (value)
        {
            // Compact window: Chat Info fully covers the chat pane — pause read receipts so messages aren't marked read while hidden.
            _ = _core.SetActiveChatAsync(null, false);
            return;
        }

        if (SelectedChat is { } activeChat)
        {
            bool isForeground = MainWindow.IsAppWindowForeground();
            _ = _core.SetActiveChatAsync(activeChat.Id, isForeground);
            if (isForeground && activeChat.UnreadCount > 0)
            {
                activeChat.UnreadCount = 0;
                UpdateTotalUnread();
                _notifications.ClearChatNotifications(activeChat.Id);
                _ = _core.MarkReadAsync(activeChat.Id);
            }
        }
    }

    public void OnWindowFocusChanged(bool isForeground)
    {
        if (IsDemoMode) return;

        _ = _core.SetWindowOnlineAsync(isForeground);

        bool chatVisible = SelectedChat is not null && !IsInfoPaneCompactOverlay;
        var openId = chatVisible ? SelectedChat!.Id : null;
        _ = _core.SetActiveChatAsync(openId, isForeground && chatVisible);

        if (isForeground && chatVisible && SelectedChat is { UnreadCount: > 0 } activeChat)
        {
            activeChat.UnreadCount = 0;
            UpdateTotalUnread();
            _notifications.ClearChatNotifications(activeChat.Id);
            _ = _core.MarkReadAsync(activeChat.Id);
        }
    }

    private void NotifySearchStateChanged()
    {
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(ShowSearchMatchCounter));
        OnPropertyChanged(nameof(SearchMatchCounterText));
        OnPropertyChanged(nameof(CanNavigateSearchResults));
    }

    partial void OnActiveSearchResultIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SearchMatchCounterText));
    }

    [RelayCommand]
    public void ToggleChatSearch()
    {
        IsChatSearchOpen = !IsChatSearchOpen;
        if (!IsChatSearchOpen)
        {
            ChatSearchQuery = string.Empty;
            MessageSearchResults.Clear();
            ActiveSearchResultIndex = -1;
            _pendingJumpMessageId = null;
            _pendingJumpAttempts = 0;
            NotifySearchStateChanged();
        }
    }

    [RelayCommand]
    public void NavigateSearchPrevious()
    {
        // Search results are ordered newest -> oldest (index 0 = bottom-most match).
        // Up arrow (↑) moves to an older match higher up in the conversation.
        if (MessageSearchResults.Count == 0) return;
        int next = ActiveSearchResultIndex < 0
            ? 0
            : (ActiveSearchResultIndex + 1) % MessageSearchResults.Count;
        JumpToSearchResultAt(next);
    }

    [RelayCommand]
    public void NavigateSearchNext()
    {
        // Down arrow (↓) moves to a newer match further down in the conversation.
        if (MessageSearchResults.Count == 0) return;
        int next = ActiveSearchResultIndex < 0
            ? 0
            : (ActiveSearchResultIndex - 1 + MessageSearchResults.Count) % MessageSearchResults.Count;
        JumpToSearchResultAt(next);
    }

    public void SelectSearchResult(SearchResultItem result)
    {
        int idx = MessageSearchResults.IndexOf(result);
        if (idx >= 0)
        {
            ActiveSearchResultIndex = idx;
        }
        JumpToMessageById(result.MessageId);
    }

    private void JumpToSearchResultAt(int index)
    {
        if (index < 0 || index >= MessageSearchResults.Count) return;
        ActiveSearchResultIndex = index;
        JumpToMessageById(MessageSearchResults[index].MessageId);
    }

    public async Task RunMessageSearchAsync()
    {
        var q = ChatSearchQuery.Trim();
        MessageSearchResults.Clear();
        ActiveSearchResultIndex = -1;
        _pendingJumpMessageId = null;
        _pendingJumpAttempts = 0;
        if (q.Length < 2)
        {
            NotifySearchStateChanged();
            return;
        }

        if (IsDemoMode)
        {
            foreach (var (chatId, list) in _demoMessages)
            {
                if (SelectedChat is not null && chatId != SelectedChat.Id) continue;
                var chatName = _allChats.FirstOrDefault(c => c.Id == chatId)?.Name ?? chatId;
                foreach (var m in list.Where(x => x.Text.Contains(q, StringComparison.OrdinalIgnoreCase)).OrderByDescending(x => x.Timestamp))
                {
                    MessageSearchResults.Add(new SearchResultItem
                    {
                        ChatId = m.ChatId,
                        ChatName = chatName,
                        MessageId = m.Id,
                        SenderName = m.SenderName,
                        Text = m.Text,
                        Timestamp = m.Timestamp
                    });
                }
            }
            ActiveSearchResultIndex = MessageSearchResults.Count > 0 ? 0 : -1;
            NotifySearchStateChanged();
            if (ActiveSearchResultIndex >= 0) JumpToSearchResultAt(0);
            return;
        }

        NotifySearchStateChanged();
        await _core.SearchMessagesAsync(q, SelectedChat?.Id);
    }

    [RelayCommand]
    public void CopyMessageText(MessageItem? msg)
    {
        if (msg is null || string.IsNullOrEmpty(msg.Text)) return;
        var dp = new DataPackage();
        dp.SetText(msg.Text);
        Clipboard.SetContent(dp);
    }

    [RelayCommand]
    public void InsertEmoji(string emoji) => ComposerText += emoji;

    [RelayCommand]
    public void ClearError()
    {
        HasError = false;
        ErrorBannerMessage = string.Empty;
    }

    [RelayCommand]
    public void ClearNotice()
    {
        HasNotice = false;
        NoticeBannerMessage = string.Empty;
    }

    public void ShowNotice(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        NoticeBannerMessage = Loc.T(message.Trim());
        HasNotice = true;
        int gen = ++_noticeGeneration;
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000);
            RunOnUi(() =>
            {
                if (_noticeGeneration == gen)
                {
                    HasNotice = false;
                }
            });
        });
    }

    public void NotifyPendingAttachmentEdited()
    {
        OnPropertyChanged(nameof(PendingAttachment));
        OnPropertyChanged(nameof(PendingAttachmentThumbnail));
        OnPropertyChanged(nameof(ShowPendingImageEditButton));
    }

    // --- Profile, Proxy, Audio/Video Devices, Group Admin, Contacts, Stickers Import & Export ---

    [RelayCommand]
    public async Task SaveMyProfileAsync()
    {
        var newName = (MyProfileNameEdit ?? string.Empty).Trim();
        var newAbout = (MyProfileAboutEdit ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(newName))
        {
            ShowError("El nombre de perfil no puede estar vacío.");
            return;
        }
        if (IsDemoMode)
        {
            MeDisplayName = newName;
            MeAbout = newAbout;
            ShowNotice("Perfil actualizado.");
            return;
        }
        if (!IsLiveConnected)
        {
            ShowError("Conéctate a WhatsApp para editar tu perfil.");
            return;
        }
        IsSavingMyProfile = true;
        try
        {
            string? nameArg = !string.Equals(newName, MeDisplayName, StringComparison.Ordinal) ? newName : null;
            string? aboutArg = !string.Equals(newAbout, MeAbout, StringComparison.Ordinal) ? newAbout : null;
            if (nameArg is null && aboutArg is null)
            {
                ShowNotice("Tu perfil ya está al día.");
                return;
            }
            await _core.UpdateMyProfileAsync(nameArg, aboutArg, null);
        }
        finally
        {
            IsSavingMyProfile = false;
        }
    }

    public async Task ChangeMyProfilePictureAsync(string picturePath)
    {
        if (string.IsNullOrWhiteSpace(picturePath) || !File.Exists(picturePath)) return;
        if (IsDemoMode)
        {
            MeAvatarImage = Helpers.ImageCache.GetOrLoad(picturePath, decodePixelWidth: 96);
            ShowNotice("Foto de perfil actualizada.");
            return;
        }
        if (!IsLiveConnected)
        {
            ShowError("Conéctate a WhatsApp para cambiar tu foto de perfil.");
            return;
        }
        await _core.UpdateMyProfileAsync(null, null, picturePath);
    }

    [RelayCommand]
    public async Task ApplyProxyAsync()
    {
        var clean = (ProxyUrlInput ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(clean) &&
            !clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !clean.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase) &&
            !clean.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase))
        {
            ShowError("El proxy debe empezar por http://, socks5:// o socks5h:// (ej. socks5://127.0.0.1:1080).");
            return;
        }
        ProxyUrlInput = clean;
        _settings.Data.ProxyUrl = clean;
        _settings.Save();
        UpdateProxyStatusNote();
        if (!IsDemoMode && _core.IsRunning)
        {
            await _core.SetProxyAsync(clean);
        }
    }

    private void UpdateProxyStatusNote()
    {
        ProxyStatusNote = string.IsNullOrWhiteSpace(_settings.Data.ProxyUrl)
            ? Loc.T("Conexión directa (sin proxy)")
            : (Loc.IsEnglish ? $"Active proxy: {_settings.Data.ProxyUrl}" : $"Proxy activo: {_settings.Data.ProxyUrl}");
    }

    private void RefreshLocalizedDefaultDeviceLabels()
    {
        _isSyncingAudioVideoDevices = true;
        try
        {
            if (AvailableMicrophones.Count > 0) AvailableMicrophones[0] = Loc.T("Predeterminado del sistema");
            if (AvailableSpeakers.Count > 0) AvailableSpeakers[0] = Loc.T("Predeterminado del sistema");
            if (AvailableCameras.Count > 0) AvailableCameras[0] = Loc.T("Predeterminada del sistema");
        }
        finally
        {
            _isSyncingAudioVideoDevices = false;
        }
    }

    [RelayCommand]
    public async Task ClearProxyAsync()
    {
        ProxyUrlInput = string.Empty;
        await ApplyProxyAsync();
    }

    public async Task RefreshAudioVideoDevicesAsync()
    {
        await RefreshAvailableCamerasAsync();
        if (!IsDemoMode)
        {
            await _core.ListAudioDevicesAsync();
        }
    }

    public async Task RefreshAvailableCamerasAsync()
    {
        var cams = await VideoCallService.ListCamerasAsync();
        RunOnUi(() =>
        {
            _isSyncingAudioVideoDevices = true;
            try
            {
                _cameraDevices.Clear();
                _cameraDevices.AddRange(cams);
                AvailableCameras.Clear();
                AvailableCameras.Add(Loc.T("Predeterminada del sistema"));
                int selectedIdx = 0;
                var prefId = _settings.Data.PreferredCameraId;
                for (int i = 0; i < cams.Count; i++)
                {
                    AvailableCameras.Add(cams[i].Name);
                    if (!string.IsNullOrEmpty(prefId) && string.Equals(cams[i].Id, prefId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i + 1;
                    }
                }
                SelectedCameraIndex = selectedIdx;
            }
            finally
            {
                _isSyncingAudioVideoDevices = false;
            }
        });
    }

    partial void OnSelectedMicrophoneIndexChanged(int value)
    {
        if (_isSyncingAudioVideoDevices || !_settingsLoaded) return;
        var mic = value > 0 && value < AvailableMicrophones.Count ? AvailableMicrophones[value] : string.Empty;
        _settings.Data.PreferredMicrophone = mic;
        _settings.Save();
        if (!IsDemoMode)
        {
            _ = _core.SetPreferredAudioDevicesAsync(_settings.Data.PreferredMicrophone, _settings.Data.PreferredSpeaker);
        }
    }

    partial void OnSelectedSpeakerIndexChanged(int value)
    {
        if (_isSyncingAudioVideoDevices || !_settingsLoaded) return;
        var spk = value > 0 && value < AvailableSpeakers.Count ? AvailableSpeakers[value] : string.Empty;
        _settings.Data.PreferredSpeaker = spk;
        _settings.Save();
        if (!IsDemoMode)
        {
            _ = _core.SetPreferredAudioDevicesAsync(_settings.Data.PreferredMicrophone, _settings.Data.PreferredSpeaker);
        }
    }

    partial void OnSelectedCameraIndexChanged(int value)
    {
        if (_isSyncingAudioVideoDevices || !_settingsLoaded) return;
        var camId = value > 0 && (value - 1) < _cameraDevices.Count ? _cameraDevices[value - 1].Id : string.Empty;
        _settings.Data.PreferredCameraId = camId;
        _settings.Save();
        _videoCall.SetPreferredCamera(camId);
    }

    partial void OnIsSelectedGroupLockedChanged(bool value)
    {
        if (_isSyncingGroupPermissions || SelectedChat is not { IsGroup: true } chat || !IsSelectedChatMeAdmin || IsDemoMode) return;
        _ = _core.SetGroupPermissionAsync(chat.Id, "edit_info", value);
    }

    partial void OnIsSelectedGroupAnnouncementChanged(bool value)
    {
        if (_isSyncingGroupPermissions || SelectedChat is not { IsGroup: true } chat || !IsSelectedChatMeAdmin || IsDemoMode) return;
        _ = _core.SetGroupPermissionAsync(chat.Id, "send_messages", value);
    }

    public async Task RenameSelectedGroupAsync(string newName)
    {
        var clean = (newName ?? string.Empty).Trim();
        if (SelectedChat is not { IsGroup: true } chat || string.IsNullOrEmpty(clean)) return;
        if (IsDemoMode)
        {
            chat.Name = clean;
            ShowNotice("Nombre del grupo actualizado.");
            return;
        }
        await _core.SetGroupNameAsync(chat.Id, clean);
    }

    public async Task UpdateSelectedGroupDescriptionAsync(string description)
    {
        if (SelectedChat is not { IsGroup: true } chat) return;
        var clean = (description ?? string.Empty).Trim();
        if (IsDemoMode)
        {
            SelectedGroupDescription = clean;
            OnPropertyChanged(nameof(HasGroupDescription));
            ShowNotice("Descripción del grupo actualizada.");
            return;
        }
        await _core.SetGroupDescriptionAsync(chat.Id, clean);
    }

    public async Task SetSelectedGroupPictureAsync(string? imagePath)
    {
        if (SelectedChat is not { IsGroup: true } chat) return;
        if (IsDemoMode)
        {
            chat.ForceReloadAvatar(imagePath);
            OnPropertyChanged(nameof(SelectedChatAvatarImage));
            ShowNotice(string.IsNullOrEmpty(imagePath) ? "Foto del grupo eliminada." : "Foto del grupo actualizada.");
            return;
        }
        await _core.SetGroupPictureAsync(chat.Id, imagePath);
    }

    public async Task AddSelectedGroupMembersAsync(IReadOnlyList<string> members)
    {
        if (SelectedChat is not { IsGroup: true } chat || members.Count == 0) return;
        if (IsDemoMode)
        {
            ShowNotice("Participante añadido al grupo.");
            return;
        }
        await _core.AddGroupMembersAsync(chat.Id, members);
    }

    public async Task ChangeSelectedGroupMemberAsync(GroupMemberItem member, string action)
    {
        if (SelectedChat is not { IsGroup: true } chat || member is null || string.IsNullOrWhiteSpace(member.Jid)) return;
        if (IsDemoMode)
        {
            if (action == "remove")
            {
                SelectedGroupMembers.Remove(member);
                RebuildFilteredGroupMembers();
            }
            ShowNotice("Participante actualizado.");
            return;
        }
        await _core.ChangeGroupMemberAsync(chat.Id, member.Jid, action);
    }

    public async Task SaveOrEditContactAsync(string phoneOrJid, string fullName)
    {
        var cleanPhone = (phoneOrJid ?? string.Empty).Trim();
        var cleanName = (fullName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanPhone) || string.IsNullOrEmpty(cleanName)) return;
        if (IsDemoMode)
        {
            if (SelectedChat is not null && string.Equals(SelectedChat.Id, cleanPhone, StringComparison.OrdinalIgnoreCase))
            {
                SelectedChat.Name = cleanName;
            }
            ShowNotice($"Contacto «{cleanName}» guardado.");
            return;
        }
        await _core.SaveContactAsync(cleanPhone, cleanName);
    }

    public async Task ImportStickerPackAsync(string sourcePathOrSignalUrl)
    {
        var clean = (sourcePathOrSignalUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return;
        if (IsDemoMode)
        {
            ShowNotice("Importación de packs disponible al conectar tu cuenta real de WhatsApp.");
            return;
        }
        ShowNotice("Importando pack de stickers…");
        await _core.ImportStickerPackAsync(clean);
    }

    public async Task ExportSelectedChatToFileAsync(string outputPath, bool includeMedia)
    {
        var chat = SelectedChat;
        if (chat is null || string.IsNullOrWhiteSpace(outputPath)) return;
        if (!IsDemoMode && _core.IsRunning)
        {
            await _core.ExportChatAsync(chat.Id, outputPath, includeMedia);
            return;
        }

        // Demo mode fallback
        var transcript = BuildExportTranscript();
        await File.WriteAllTextAsync(outputPath, transcript, Encoding.UTF8);
        ShowNotice(Loc.IsEnglish
            ? $"Chat exported to {Path.GetFileName(outputPath)}."
            : $"Chat exportado a {Path.GetFileName(outputPath)}.");
    }

    [RelayCommand]
    public void CycleTheme() => SelectedThemeIndex = (SelectedThemeIndex + 1) % 3;

    partial void OnSelectedThemeIndexChanged(int value)
    {
        var theme = value switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        ThemeChangeRequested?.Invoke(theme);
        if (_settingsLoaded)
        {
            _settings.Data.ThemeIndex = value;
            _settings.Save();
        }
    }

    private static int WindowMaterialToIndex(string? material) => material?.ToLowerInvariant() switch
    {
        "mica_alt" => 1,
        "acrylic" => 2,
        _ => 0
    };

    private static string IndexToWindowMaterial(int index) => index switch
    {
        1 => "mica_alt",
        2 => "acrylic",
        _ => "mica"
    };

    partial void OnSelectedWindowMaterialIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsAcrylicMaterialSelected));
        var material = IndexToWindowMaterial(value);
        WindowMaterialChangeRequested?.Invoke(material, AcrylicOpacityPercent / 100.0);
        if (_settingsLoaded)
        {
            _settings.Data.WindowMaterial = material;
            _settings.Save();
        }
    }

    partial void OnAcrylicOpacityPercentChanged(double value)
    {
        double clamped = Math.Clamp(value, 15.0, 95.0);
        OnPropertyChanged(nameof(AcrylicOpacityPercentText));
        double norm = clamped / 100.0;
        if (IsAcrylicMaterialSelected)
        {
            AcrylicOpacityChangeRequested?.Invoke(norm);
        }
        if (_settingsLoaded)
        {
            _settings.Data.AcrylicOpacity = norm;
            _settings.Save();
        }
    }

    partial void OnNotificationsEnabledChanged(bool value)
    {
        _notifications.IsEnabled = value;
        if (_settingsLoaded)
        {
            _settings.Data.NotificationsEnabled = value;
            _settings.Save();
        }
    }

    partial void OnDirectSoundIndexChanged(int value)
    {
        var mode = SoundIndexToMode(value);
        _notifications.DirectSoundMode = mode;
        if (_settingsLoaded)
        {
            _settings.Data.NotificationSound = mode;
            _settings.Save();
        }
    }

    partial void OnGroupSoundIndexChanged(int value)
    {
        var mode = SoundIndexToMode(value);
        _notifications.GroupSoundMode = mode;
        if (_settingsLoaded)
        {
            _settings.Data.GroupNotificationSound = mode;
            _settings.Save();
        }
    }

    partial void OnNotificationVolumePercentChanged(double value)
    {
        var clamped = Math.Clamp(value, 0.0, 100.0);
        _notifications.SoundVolume = clamped / 100.0;
        OnPropertyChanged(nameof(NotificationVolumeLabel));
        if (_settingsLoaded)
        {
            _settings.Data.NotificationSoundVolume = clamped / 100.0;
            _settings.Save();
        }
    }

    [RelayCommand]
    public void PreviewDirectSound() => _notifications.PreviewSound(SoundIndexToMode(DirectSoundIndex));

    [RelayCommand]
    public void PreviewGroupSound() => _notifications.PreviewSound(SoundIndexToMode(GroupSoundIndex));

    [RelayCommand]
    public void TestWindowsNotification() => _notifications.ShowTestNotification();

    public void SetCustomNotificationSound(string sourceFilePath)
    {
        var imported = _settings.ImportCustomNotificationSound(sourceFilePath);
        if (string.IsNullOrWhiteSpace(imported)) return;

        _notifications.CustomSoundPath = imported;
        CustomSoundFileName = Path.GetFileName(imported);
        HasCustomSoundFile = true;

        if (DirectSoundIndex != 10 && GroupSoundIndex != 10)
        {
            DirectSoundIndex = 10;
        }
        _notifications.PreviewSound("custom");
    }

    [RelayCommand]
    public void ClearCustomNotificationSound()
    {
        _settings.Data.CustomNotificationSoundPath = null;
        _notifications.CustomSoundPath = null;
        CustomSoundFileName = "Ningún archivo elegido";
        HasCustomSoundFile = false;
        if (DirectSoundIndex == 10) DirectSoundIndex = 0;
        if (GroupSoundIndex == 10) GroupSoundIndex = 4;
        _settings.Save();
    }

    private static int SoundModeToIndex(string? mode, int fallbackIndex) =>
        (mode ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "notification_040" => 0,
            "fluent_crystal" => 1,
            "fluent_bloom" => 2,
            "fluent_pulse" => 3,
            "fluent_droplet" => 4,
            "fluent_aurora" => 5,
            "receive" => 6,
            "alert" => 7,
            "system" => 8,
            "none" => 9,
            "custom" => 10,
            _ => fallbackIndex
        };

    private static string SoundIndexToMode(int index) => index switch
    {
        0 => "notification_040",
        1 => "fluent_crystal",
        2 => "fluent_bloom",
        3 => "fluent_pulse",
        4 => "fluent_droplet",
        5 => "fluent_aurora",
        6 => "receive",
        7 => "alert",
        8 => "system",
        9 => "none",
        10 => "custom",
        _ => "notification_040"
    };

    partial void OnMinimizeToTrayOnCloseChanged(bool value)
    {
        if (_settingsLoaded)
        {
            _settings.Data.MinimizeToTray = value;
            _settings.Save();
        }
    }

    partial void OnSettingsSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(ShowSettingsConnectionCard));
        OnPropertyChanged(nameof(ShowSettingsAppearanceCard));
        OnPropertyChanged(nameof(ShowSettingsChatsCard));
        OnPropertyChanged(nameof(ShowSettingsDevicesCard));
        OnPropertyChanged(nameof(ShowSettingsProxyCard));
        OnPropertyChanged(nameof(ShowSettingsTranslationCard));
        OnPropertyChanged(nameof(ShowSettingsNotificationsCard));
        OnPropertyChanged(nameof(ShowSettingsPrivacyCard));
        OnPropertyChanged(nameof(ShowSettingsFilesCard));
        OnPropertyChanged(nameof(ShowSettingsExperimentalCard));
        OnPropertyChanged(nameof(ShowSettingsAboutCard));
    }

    partial void OnEnterSendsChanged(bool value)
    {
        if (!_settingsLoaded) return;
        _settings.Data.EnterSends = value;
        _settings.Save();
    }

    partial void OnAutoDownloadMediaChanged(bool value)
    {
        if (!_settingsLoaded) return;
        _settings.Data.AutoDownloadMedia = value;
        _settings.Save();
        _ = PushCorePreferencesAsync();
    }

    partial void OnKeepChatsArchivedChanged(bool value)
    {
        if (!_settingsLoaded) return;
        _settings.Data.KeepChatsArchived = value;
        _settings.Save();
        _ = PushCorePreferencesAsync();
    }

    partial void OnSendReadReceiptsChanged(bool value)
    {
        if (!_settingsLoaded) return;
        _settings.Data.SendReadReceipts = value;
        _settings.Save();
        _ = PushCorePreferencesAsync();
    }

    partial void OnSendTypingIndicatorChanged(bool value)
    {
        if (!_settingsLoaded) return;
        _settings.Data.SendTypingIndicator = value;
        _settings.Save();
        _ = PushCorePreferencesAsync();
    }

    partial void OnShowNotificationPreviewChanged(bool value)
    {
        if (!_settingsLoaded) return;
        _settings.Data.ShowNotificationPreview = value;
        _settings.Save();
    }

    partial void OnPrivacyLastIndexChanged(int value)
    {
        if (_isSyncingAccountPrivacy || !CanEditAccountPrivacy) return;
        _ = _core.SetAccountPrivacyAsync("last", IndexToStandardPrivacy(value));
    }

    partial void OnPrivacyOnlineIndexChanged(int value)
    {
        if (_isSyncingAccountPrivacy || !CanEditAccountPrivacy) return;
        _ = _core.SetAccountPrivacyAsync("online", value == 1 ? "match_last_seen" : "all");
    }

    partial void OnPrivacyProfileIndexChanged(int value)
    {
        if (_isSyncingAccountPrivacy || !CanEditAccountPrivacy) return;
        _ = _core.SetAccountPrivacyAsync("profile", IndexToStandardPrivacy(value));
    }

    partial void OnPrivacyStatusIndexChanged(int value)
    {
        if (_isSyncingAccountPrivacy || !CanEditAccountPrivacy) return;
        _ = _core.SetAccountPrivacyAsync("status", IndexToStandardPrivacy(value));
    }

    partial void OnPrivacyGroupAddIndexChanged(int value)
    {
        if (_isSyncingAccountPrivacy || !CanEditAccountPrivacy) return;
        _ = _core.SetAccountPrivacyAsync("groupadd", IndexToStandardPrivacy(value));
    }

    partial void OnPrivacyReadReceiptsOnChanged(bool value)
    {
        if (_isSyncingAccountPrivacy || !CanEditAccountPrivacy) return;
        _ = _core.SetAccountPrivacyAsync("readreceipts", value ? "all" : "none");
    }

    private static int StandardPrivacyToIndex(string? val) =>
        (val ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "all" => 0,
            "contacts" or "contact_blacklist" => 1,
            "none" => 2,
            _ => 1
        };

    private static string IndexToStandardPrivacy(int index) => index switch
    {
        0 => "all",
        1 => "contacts",
        _ => "none"
    };

    private Task PushCorePreferencesAsync()
    {
        if (IsDemoMode || !_core.IsRunning) return Task.CompletedTask;
        return _core.UpdatePreferencesAsync(
            _settings.Data.DownloadFolder,
            AutoDownloadMedia,
            SendReadReceipts,
            SendTypingIndicator,
            KeepChatsArchived);
    }

    private void RefreshFilePathDisplays()
    {
        var accDir = _settings.GetActiveAccountDataDir();
        ArchiveDbPathDisplay = Path.Combine(accDir, "archive.db");
        CrashLogPathDisplay = _settings.CrashLogPath;
        var custom = _settings.Data.DownloadFolder;
        if (!string.IsNullOrWhiteSpace(custom))
        {
            DownloadFolderPath = custom;
            HasCustomDownloadFolder = true;
        }
        else
        {
            DownloadFolderPath = Path.Combine(accDir, "media");
            HasCustomDownloadFolder = false;
        }
    }

    public async Task SetCustomDownloadFolderAsync(string? folderPath)
    {
        var clean = string.IsNullOrWhiteSpace(folderPath) ? null : folderPath.Trim();
        _settings.Data.DownloadFolder = clean;
        _settings.Save();
        RefreshFilePathDisplays();
        await PushCorePreferencesAsync();
        await RefreshStorageStatsAsync();
    }

    [RelayCommand]
    public Task ResetDownloadFolderAsync() => SetCustomDownloadFolderAsync(null);

    [RelayCommand]
    public async Task RefreshStorageStatsAsync()
    {
        RefreshFilePathDisplays();
        if (IsDemoMode || !_core.IsRunning) return;
        IsMeasuringStorage = true;
        StorageTotalSummary = "Analizando almacenamiento local…";
        await _core.GetStorageStatsAsync();
    }

    public async Task ClearMediaCacheAsync()
    {
        if (IsDemoMode || !_core.IsRunning || IsClearingStorage) return;
        IsClearingStorage = true;
        CanClearMediaCache = false;
        await _core.ClearMediaCacheAsync();
    }

    [RelayCommand]
    public void OpenArchiveFolder()
    {
        var dir = _settings.GetActiveAccountDataDir();
        Directory.CreateDirectory(dir);
        LaunchShellPath(dir);
    }

    [RelayCommand]
    public void OpenDownloadsFolder()
    {
        var dir = string.IsNullOrWhiteSpace(DownloadFolderPath)
            ? Path.Combine(_settings.GetActiveAccountDataDir(), "media")
            : DownloadFolderPath;
        Directory.CreateDirectory(dir);
        LaunchShellPath(dir);
    }

    [RelayCommand]
    public void OpenCrashLog()
    {
        var path = _settings.CrashLogPath;
        if (File.Exists(path))
        {
            LaunchShellPath(path);
        }
        else
        {
            Directory.CreateDirectory(_settings.RootDir);
            LaunchShellPath(_settings.RootDir);
        }
    }

    private static void LaunchShellPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch
        {
        }
    }

    public static string FormatBytesDetailed(ulong bytes)
    {
        if (bytes == 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024UL * 1024UL) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024UL * 1024UL * 1024UL) return $"{bytes / (1024.0 * 1024.0):0.#} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
    }

    partial void OnActiveSectionChanged(NavSection value)
    {
        if (value == NavSection.Settings)
        {
            RefreshFilePathDisplays();
            if (!string.IsNullOrWhiteSpace(MeDisplayName) && MeDisplayName != "Sin vincular")
            {
                MyProfileNameEdit = MeDisplayName;
            }
            MyProfileAboutEdit = MeAbout ?? string.Empty;
            _ = RefreshAvailableCamerasAsync();
            OnPropertyChanged(nameof(BlockedContactsCount));
            OnPropertyChanged(nameof(BlockedContactsSummary));
            OnPropertyChanged(nameof(CanEditAccountPrivacy));
            if (!IsDemoMode && _core.IsRunning)
            {
                _ = _core.ListAudioDevicesAsync();
                _ = RefreshStorageStatsAsync();
                if (IsLiveConnected && !IsAccountPrivacyLoaded)
                {
                    AccountPrivacyNote = "Cargando privacidad de tu cuenta…";
                    _ = _core.FetchAccountPrivacyAsync();
                }
            }
        }
    }

    partial void OnLaunchOnStartupChanged(bool value)
    {
        if (_isSyncingStartup || !_settingsLoaded) return;
        _ = ApplyStartupTaskAsync(value);
    }

    private async Task SyncStartupTaskStateAsync()
    {
        try
        {
            var task = await Windows.ApplicationModel.StartupTask.GetAsync("ZapWinStartup");
            RunOnUi(() =>
            {
                _isSyncingStartup = true;
                LaunchOnStartup = task.State is Windows.ApplicationModel.StartupTaskState.Enabled
                    or Windows.ApplicationModel.StartupTaskState.EnabledByPolicy;
                StartupStatusText = task.State switch
                {
                    Windows.ApplicationModel.StartupTaskState.DisabledByUser =>
                        "Desactivado desde el Administrador de tareas de Windows.",
                    Windows.ApplicationModel.StartupTaskState.DisabledByPolicy =>
                        "Desactivado por la directiva del sistema.",
                    Windows.ApplicationModel.StartupTaskState.Enabled or Windows.ApplicationModel.StartupTaskState.EnabledByPolicy =>
                        "ZapWin se abrirá automáticamente al iniciar sesión.",
                    _ => "Abre ZapWin automáticamente al iniciar sesión en Windows."
                };
                _isSyncingStartup = false;
            });
        }
        catch
        {
            // Unpackaged fallback: HKCU\Software\Microsoft\Windows\CurrentVersion\Run
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
                bool enabled = !string.IsNullOrWhiteSpace(key?.GetValue("ZapWin") as string);
                RunOnUi(() =>
                {
                    _isSyncingStartup = true;
                    LaunchOnStartup = enabled;
                    StartupStatusText = enabled
                        ? "ZapWin se abrirá automáticamente al iniciar sesión."
                        : "Abre ZapWin automáticamente al iniciar sesión en Windows.";
                    _isSyncingStartup = false;
                });
            }
            catch
            {
            }
        }
    }

    private async Task ApplyStartupTaskAsync(bool enable)
    {
        try
        {
            var task = await Windows.ApplicationModel.StartupTask.GetAsync("ZapWinStartup");
            if (enable)
            {
                await task.RequestEnableAsync();
            }
            else
            {
                task.Disable();
            }
            await SyncStartupTaskStateAsync();
        }
        catch
        {
            // Unpackaged fallback: HKCU\Software\Microsoft\Windows\CurrentVersion\Run
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
                if (key is not null)
                {
                    if (enable)
                    {
                        var exe = Environment.ProcessPath;
                        if (!string.IsNullOrWhiteSpace(exe))
                        {
                            key.SetValue("ZapWin", $"\"{exe}\"");
                        }
                    }
                    else
                    {
                        key.DeleteValue("ZapWin", throwOnMissingValue: false);
                    }
                }
                await SyncStartupTaskStateAsync();
            }
            catch
            {
                RunOnUi(() =>
                {
                    _isSyncingStartup = true;
                    LaunchOnStartup = false;
                    StartupStatusText = "No se pudo cambiar el inicio automático.";
                    _isSyncingStartup = false;
                });
            }
        }
    }

    // --- Chat Wallpaper (ZapFast-compatible palette, adaptive doodles & custom image) ---
    [RelayCommand]
    public void OpenWallpaperPicker()
    {
        ActiveSection = NavSection.Wallpaper;
        RefreshWallpaperState();
        NotifyViewVisibility();
    }

    [RelayCommand]
    public void CloseWallpaperPicker()
    {
        ActiveSection = NavSection.Settings;
        NotifyViewVisibility();
    }

    public void SelectWallpaperColor(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        if (_isEffectiveDarkTheme)
        {
            _settings.Data.WallpaperColorDark = key;
        }
        else
        {
            _settings.Data.WallpaperColorLight = key;
        }

        // Choosing a solid color swatch returns from a custom image so the selected color is immediately visible
        if (HasCustomWallpaper)
        {
            _settings.RemoveCustomWallpaper();
            CustomWallpaperPath = string.Empty;
        }
        else
        {
            _settings.Save();
        }

        RefreshWallpaperState();
    }

    public void SetCustomWallpaperFromFile(string sourcePath)
    {
        var imported = _settings.ImportCustomWallpaper(sourcePath);
        if (string.IsNullOrWhiteSpace(imported))
        {
            ShowError("No se pudo cargar la imagen de fondo seleccionada.");
            return;
        }
        CustomWallpaperPath = imported;
        RefreshWallpaperState();
    }

    [RelayCommand]
    public void RemoveCustomWallpaper()
    {
        _settings.RemoveCustomWallpaper();
        CustomWallpaperPath = string.Empty;
        RefreshWallpaperState();
    }

    public void UpdateEffectiveDarkTheme(bool isDark)
    {
        bool changed = _isEffectiveDarkTheme != isDark;
        _isEffectiveDarkTheme = isDark;
        if (changed || WallpaperSwatches.Count == 0)
        {
            RefreshWallpaperState();
        }
    }

    partial void OnShowWallpaperDoodlesChanged(bool value)
    {
        if (_settingsLoaded)
        {
            _settings.Data.ShowWallpaperDoodles = value;
            _settings.Save();
            RefreshWallpaperState();
        }
    }

    partial void OnCustomWallpaperPathChanged(string value)
    {
        OnPropertyChanged(nameof(HasCustomWallpaper));
    }

    private void RefreshWallpaperState()
    {
        var selectedKey = _isEffectiveDarkTheme
            ? _settings.Data.WallpaperColorDark
            : _settings.Data.WallpaperColorLight;

        var resolved = WallpaperPalette.Resolve(selectedKey, _isEffectiveDarkTheme);
        ActiveWallpaperColor = resolved.ToColor();

        var choices = WallpaperPalette.GetChoices(_isEffectiveDarkTheme);
        bool rebuild = WallpaperSwatches.Count != choices.Count;
        if (!rebuild)
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (!string.Equals(WallpaperSwatches[i].Key, choices[i].Key, StringComparison.Ordinal))
                {
                    rebuild = true;
                    break;
                }
            }
        }

        bool hasCustom = HasCustomWallpaper;
        if (rebuild)
        {
            WallpaperSwatches.Clear();
            foreach (var choice in choices)
            {
                bool isSel = !hasCustom && string.Equals(choice.Key, resolved.Key, StringComparison.OrdinalIgnoreCase);
                WallpaperSwatches.Add(WallpaperSwatchItem.Create(choice, isSel, _isEffectiveDarkTheme));
            }
        }
        else
        {
            foreach (var item in WallpaperSwatches)
            {
                item.IsSelected = !hasCustom && string.Equals(item.Key, resolved.Key, StringComparison.OrdinalIgnoreCase);
            }
        }

        WallpaperSummaryText = hasCustom
            ? "Imagen personalizada"
            : (ShowWallpaperDoodles ? $"{resolved.Label} · con dibujos" : $"{resolved.Label} · color sólido");
        OnPropertyChanged(nameof(HasCustomWallpaper));
    }

    partial void OnHasPinConfiguredChanged(bool value) => OnPropertyChanged(nameof(PinStatusText));
    partial void OnLockErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasLockError));
    partial void OnIsRecordingVoiceChanged(bool value) => OnPropertyChanged(nameof(CanRecordVoice));
    partial void OnIsLoadingOlderMessagesChanged(bool value)
    {
        OnPropertyChanged(nameof(LoadOlderButtonText));
        OnPropertyChanged(nameof(ShowLoadOlderHeaderButton));
    }
    partial void OnHasMoreOlderMessagesChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRequestPhoneOlderHistory));
        OnPropertyChanged(nameof(ShowLoadOlderHeaderButton));
        OnPropertyChanged(nameof(LoadOlderButtonText));
    }
    partial void OnIsLightboxVideoChanged(bool value) => OnPropertyChanged(nameof(IsLightboxImage));
    partial void OnLightboxImageChanged(ImageSource? value) => OnPropertyChanged(nameof(IsLightboxImage));
    partial void OnSelectedChatDisappearingIndexChanged(int value)
    {
        if (!_isSyncingDisappearing) _ = SetChatDisappearingIndexAsync(value);
    }
    partial void OnActiveCallPhaseChanged(string value)
    {
        OnPropertyChanged(nameof(HasIncomingCall));
        OnPropertyChanged(nameof(IsCallLiveOrRinging));
        OnPropertyChanged(nameof(HasActiveCallBanner));
        OnPropertyChanged(nameof(ShowVideoCallOverlay));
        OnPropertyChanged(nameof(CallStatusText));
        OnPropertyChanged(nameof(CanStartVoiceCall));
        OnPropertyChanged(nameof(ActiveCallPeerAvatarImage));
        OnPropertyChanged(nameof(HasActiveCallPeerAvatar));
        OnPropertyChanged(nameof(ActiveCallPeerInitials));
    }
    partial void OnActiveCallChatIdChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveCallPeerAvatarImage));
        OnPropertyChanged(nameof(HasActiveCallPeerAvatar));
    }
    partial void OnActiveCallPeerNameChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveCallPeerInitials));
    }
    partial void OnHasLocalVideoFrameChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowMirroredLocalVideo));
        OnPropertyChanged(nameof(ShowUnmirroredLocalVideo));
    }
    partial void OnActiveCallIsVideoChanged(bool value)
    {
        OnPropertyChanged(nameof(HasActiveCallBanner));
        OnPropertyChanged(nameof(ShowVideoCallOverlay));
        OnPropertyChanged(nameof(CallStatusText));
    }
    partial void OnIsCallMutedChanged(bool value)
    {
        OnPropertyChanged(nameof(CallMuteGlyph));
        OnPropertyChanged(nameof(CallMuteLabel));
    }
    partial void OnIsCallCameraEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CallCameraGlyph));
        OnPropertyChanged(nameof(CallCameraLabel));
    }
    partial void OnCommunitiesSubTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowCommunitiesSubTab));
        OnPropertyChanged(nameof(ShowChannelsSubTab));
        NotifyViewVisibility();
    }
    partial void OnSelectedChannelChanged(ChannelItem? value)
    {
        OnPropertyChanged(nameof(HasSelectedChannel));
        OnPropertyChanged(nameof(SelectedChannelAvatarImage));
        ChannelMessages.Clear();
        OnPropertyChanged(nameof(HasChannelMessages));
        if (value is null) return;

        if (IsDemoMode)
        {
            if (_demoChannelMessages.TryGetValue(value.Id, out var list))
            {
                foreach (var dto in list)
                {
                    ChannelMessages.Add(MapMessage(dto, false));
                }
            }
            OnPropertyChanged(nameof(HasChannelMessages));
        }
        else
        {
            _ = _core.LoadChannelMessagesAsync(value.Id);
        }
    }
    partial void OnSearchQueryChanged(string value)
    {
        RefreshFilteredChats();
        _ = RunGlobalMessageSearchDebouncedAsync(value);
    }

    private async Task RunGlobalMessageSearchDebouncedAsync(string rawQuery)
    {
        try
        {
            _globalSearchCts?.Cancel();
            _globalSearchCts?.Dispose();
        }
        catch { }

        var q = (rawQuery ?? string.Empty).Trim();
        if (q.Length < 2)
        {
            GlobalMessageSearchResults.Clear();
            IsGlobalMessageSearching = false;
            NotifyGlobalSearchStateChanged();
            return;
        }

        var cts = new CancellationTokenSource();
        _globalSearchCts = cts;
        IsGlobalMessageSearching = true;
        NotifyGlobalSearchStateChanged();

        try
        {
            await Task.Delay(180, cts.Token);
        }
        catch (TaskCanceledException)
        {
            return;
        }

        if (cts.IsCancellationRequested || !string.Equals(SearchQuery.Trim(), q, StringComparison.Ordinal))
        {
            return;
        }

        if (IsDemoMode)
        {
            var normQ = NormalizeForSearch(q);
            GlobalMessageSearchResults.Clear();
            foreach (var (chatId, list) in _demoMessages)
            {
                var chat = _allChats.FirstOrDefault(c => c.Id == chatId);
                foreach (var m in list
                    .Where(x => NormalizeForSearch(x.Text).Contains(normQ, StringComparison.Ordinal))
                    .OrderByDescending(x => x.Timestamp))
                {
                    GlobalMessageSearchResults.Add(new SearchResultItem
                    {
                        ChatId = m.ChatId,
                        ChatName = chat?.Name ?? chatId,
                        ChatAvatarPath = chat?.AvatarPath,
                        IsGroup = chat?.IsGroup ?? chatId.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase),
                        FromMe = m.FromMe,
                        MessageId = m.Id,
                        SenderName = m.SenderName,
                        Text = m.Text,
                        Timestamp = m.Timestamp
                    });
                }
            }
            IsGlobalMessageSearching = false;
            NotifyGlobalSearchStateChanged();
            return;
        }

        await _core.SearchMessagesAsync(q, chatId: null);
    }

    public void OpenGlobalChatSearchResult(ChatItem chat)
    {
        if (chat is null) return;
        if (chat.IsArchived && ActiveSection != NavSection.Archived)
        {
            ActiveSection = NavSection.Archived;
        }
        else if (!chat.IsArchived && ActiveSection == NavSection.Archived)
        {
            ActiveSection = NavSection.Chats;
        }
        SelectedChat = chat;
    }

    public void OpenGlobalMessageSearchResult(SearchResultItem result)
    {
        if (result is null) return;
        var targetChat = _allChats.FirstOrDefault(c => c.Id == result.ChatId);
        if (targetChat is null) return;

        if (SelectedChat?.Id == targetChat.Id)
        {
            JumpToMessageById(result.MessageId);
            return;
        }

        if (targetChat.IsArchived && ActiveSection != NavSection.Archived)
        {
            ActiveSection = NavSection.Archived;
        }
        else if (!targetChat.IsArchived && ActiveSection == NavSection.Archived)
        {
            ActiveSection = NavSection.Chats;
        }

        _nextChatJumpMessageId = result.MessageId;
        SelectedChat = targetChat;
    }

    private static string NormalizeForSearch(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var formD = input.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(formD.Length);
        foreach (var ch in formD)
        {
            var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (ch == 'ß') { sb.Append("ss"); continue; }
            if (ch == 'ı' || ch == 'İ') { sb.Append('i'); continue; }
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }
    partial void OnSelectedFilterIndexChanged(int value) => RefreshFilteredChats();
    partial void OnComposerTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanSendMessage));
        if (_isRestoringDraft) return;
        if (SelectedChat is not null && EditingMessage is null)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                _chatDrafts.Remove(SelectedChat.Id);
                SelectedChat.DraftText = string.Empty;
            }
            else
            {
                _chatDrafts[SelectedChat.Id] = value;
                SelectedChat.DraftText = value;
            }
            SaveDraftsToDisk();
        }
        if (IsDemoMode || ConnectionState != ConnectionPhase.Connected || SelectedChat is null) return;

        var chatId = SelectedChat.Id;
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(value))
        {
            if (_lastOutgoingTypingChatId == chatId)
            {
                _lastOutgoingTypingChatId = null;
                _lastOutgoingTypingSent = DateTimeOffset.MinValue;
                _ = _core.SendTypingAsync(chatId, "paused");
            }
        }
        else if (_lastOutgoingTypingChatId != chatId || (now - _lastOutgoingTypingSent).TotalSeconds >= 4.0)
        {
            _lastOutgoingTypingChatId = chatId;
            _lastOutgoingTypingSent = now;
            _ = _core.SendTypingAsync(chatId, "typing");
        }
    }
    partial void OnPendingAttachmentChanged(PendingAttachment? value)
    {
        if (value is null || !value.SupportsViewOnce)
        {
            IsSendViewOnceChecked = false;
        }
        OnPropertyChanged(nameof(HasPendingAttachment));
        OnPropertyChanged(nameof(ShowPendingImageEditButton));
        OnPropertyChanged(nameof(ShowAttachmentViewOnceToggle));
        OnPropertyChanged(nameof(PendingAttachmentThumbnail));
        OnPropertyChanged(nameof(CanSendMessage));
    }

    partial void OnIsSendViewOnceCheckedChanged(bool? value) =>
        OnPropertyChanged(nameof(IsSendViewOnceEnabled));
    partial void OnChatSearchQueryChanged(string value) => _ = RunMessageSearchAsync();
    partial void OnPairCodeChanged(string value) => OnPropertyChanged(nameof(HasPairCode));
    partial void OnQrImageChanged(BitmapImage? value) => OnPropertyChanged(nameof(HasQrImage));
    partial void OnTotalUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasTotalUnread));
        _tray.UpdateUnreadBadge(value);
    }
    partial void OnIsDemoModeChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSendMessage));
        OnPropertyChanged(nameof(CanRecordVoice));
        OnPropertyChanged(nameof(CanStartVoiceCall));
        OnPropertyChanged(nameof(IsLiveConnected));
        OnPropertyChanged(nameof(SelectedChatSubtitle));
    }

    partial void OnConnectionStateChanged(ConnectionPhase value)
    {
        OnPropertyChanged(nameof(CanSendMessage));
        OnPropertyChanged(nameof(CanRecordVoice));
        OnPropertyChanged(nameof(CanStartVoiceCall));
        OnPropertyChanged(nameof(IsLiveConnected));
        OnPropertyChanged(nameof(CanEditAccountPrivacy));
        OnPropertyChanged(nameof(SelectedChatSubtitle));
        NotifyViewVisibility();
    }

    partial void OnReplyingToChanged(QuotedPreview? value)
    {
        OnPropertyChanged(nameof(IsReplying));
        OnPropertyChanged(nameof(ShowComposerContextBanner));
        OnPropertyChanged(nameof(ReplyBannerTitle));
        OnPropertyChanged(nameof(ReplyBannerText));
        OnPropertyChanged(nameof(ReplyBannerThumbImage));
        OnPropertyChanged(nameof(HasReplyBannerThumb));
    }

    partial void OnEditingMessageChanged(MessageItem? value)
    {
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(ShowComposerContextBanner));
        OnPropertyChanged(nameof(ReplyBannerTitle));
        OnPropertyChanged(nameof(ReplyBannerText));
        OnPropertyChanged(nameof(ReplyBannerThumbImage));
        OnPropertyChanged(nameof(HasReplyBannerThumb));
    }

    [RelayCommand]
    public void CycleVoicePlaybackSpeed()
    {
        _audio.CyclePlaybackSpeed();
    }

    public async Task<List<MessageReceiptDto>> GetMessageReceiptsAsync(MessageItem msg)
    {
        if (IsDemoMode)
        {
            var baseTs = msg.Timestamp > 0 ? msg.Timestamp : DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 300;
            if (msg.IsGroupChat)
            {
                return
                [
                    new() { UserJid = "34677112233@s.whatsapp.net", Name = "Laura Gómez", DeliveredTs = baseTs + 4, ReadTs = baseTs + 18 },
                    new() { UserJid = "34688112233@s.whatsapp.net", Name = "Carlos Vega", DeliveredTs = baseTs + 5, ReadTs = baseTs + 52 },
                    new() { UserJid = "34611223344@s.whatsapp.net", Name = "Elena Martínez", DeliveredTs = baseTs + 7 }
                ];
            }
            var peerName = SelectedChat?.Name ?? "Contacto";
            return
            [
                new()
                {
                    UserJid = msg.ChatId,
                    Name = peerName,
                    DeliveredTs = baseTs + 2,
                    ReadTs = msg.IsRead ? baseTs + 14 : null
                }
            ];
        }

        var tcs = new TaskCompletionSource<List<MessageReceiptDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingReceiptsMsgId = msg.Id;
        _pendingReceiptsTcs = tcs;
        await _core.GetMessageReceiptsAsync(msg.ChatId, msg.Id);
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(2000));
        return completed == tcs.Task ? await tcs.Task : [];
    }

    public void JumpToMessageById(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        var match = Messages.FirstOrDefault(m => m.Id == messageId);
        if (match is not null)
        {
            _pendingJumpMessageId = null;
            _pendingJumpAttempts = 0;
            ScrollToMessageRequested?.Invoke(match);
            return;
        }

        // If the matched message is older than the currently loaded slice, auto-page older messages up to 6 pages.
        if (!IsDemoMode && SelectedChat is not null && HasMoreOlderMessages && !IsLoadingOlderMessages)
        {
            _pendingJumpMessageId = messageId;
            _pendingJumpAttempts = 1;
            _ = LoadOlderMessagesAsync();
        }
    }

    public void SelectAdjacentChat(int delta)
    {
        if (FilteredChats.Count == 0) return;
        int idx = SelectedChat is null ? -1 : FilteredChats.IndexOf(SelectedChat);
        int next = idx < 0
            ? (delta >= 0 ? 0 : FilteredChats.Count - 1)
            : Math.Clamp(idx + delta, 0, FilteredChats.Count - 1);
        SelectedChat = FilteredChats[next];
    }

    private bool _suppressDateSeparatorRefresh;

    private void RefreshMessageDateSeparators()
    {
        if (_suppressDateSeparatorRefresh) return;
        DateTime? prevDay = null;
        var speedLabel = _audio.PlaybackSpeedLabel;
        Dictionary<string, MessageItem>? byId = null;
        foreach (var msg in Messages)
        {
            if (msg.AudioSpeedLabel != speedLabel)
            {
                msg.AudioSpeedLabel = speedLabel;
            }
            if (msg.Quoted is not null && !string.IsNullOrEmpty(msg.Quoted.Id))
            {
                byId ??= Messages.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
                if (byId.TryGetValue(msg.Quoted.Id, out var orig))
                {
                    var resolved = orig.FromMe
                        ? "Tú"
                        : (!string.IsNullOrWhiteSpace(orig.SenderName) ? orig.SenderName : null);
                    if (!string.IsNullOrEmpty(resolved) && msg.QuotedSender != resolved)
                    {
                        msg.QuotedSenderOverride = resolved;
                    }
                }
            }
            if (msg.Timestamp > 0)
            {
                var day = DateTimeOffset.FromUnixTimeSeconds(msg.Timestamp).ToLocalTime().Date;
                var label = (prevDay is null || prevDay.Value != day)
                    ? MessageItem.FormatDateSeparator(msg.Timestamp)
                    : string.Empty;
                if (msg.DateSeparatorLabel != label)
                {
                    msg.DateSeparatorLabel = label;
                }
                prevDay = day;
            }
            else if (!string.IsNullOrEmpty(msg.DateSeparatorLabel))
            {
                msg.DateSeparatorLabel = string.Empty;
            }
        }
    }

    private CancellationToken ResetChatSwitchToken()
    {
        try
        {
            _chatSwitchCts?.Cancel();
            _chatSwitchCts?.Dispose();
        }
        catch { }
        _chatSwitchCts = new CancellationTokenSource();
        return _chatSwitchCts.Token;
    }

    partial void OnSelectedChatChanged(ChatItem? value)
    {
        if (_isRefreshingChats) return;
        ResetChatSwitchToken();

        if (!string.IsNullOrEmpty(_lastDraftChatId) && EditingMessage is null)
        {
            var prevChat = _allChats.FirstOrDefault(c => c.Id == _lastDraftChatId);
            if (!string.IsNullOrWhiteSpace(ComposerText))
            {
                _chatDrafts[_lastDraftChatId] = ComposerText;
                if (prevChat is not null) prevChat.DraftText = ComposerText;
            }
            else
            {
                _chatDrafts.Remove(_lastDraftChatId);
                if (prevChat is not null) prevChat.DraftText = string.Empty;
            }
            SaveDraftsToDisk();
        }
        _lastDraftChatId = value?.Id;

        _audio.Stop();
        ReplyingTo = null;
        EditingMessage = null;
        PendingAttachment = null;
        ShowScrollToBottomButton = false;
        IsChatSearchOpen = false;
        ChatSearchQuery = string.Empty;
        MessageSearchResults.Clear();
        ActiveSearchResultIndex = -1;
        _pendingJumpMessageId = _nextChatJumpMessageId;
        _nextChatJumpMessageId = null;
        _pendingJumpAttempts = 0;
        NotifySearchStateChanged();

        _isRestoringDraft = true;
        ComposerText = value is not null && _chatDrafts.TryGetValue(value.Id, out var savedDraft)
            ? savedDraft
            : string.Empty;
        _isRestoringDraft = false;

        OnPropertyChanged(nameof(HasSelectedChat));
        OnPropertyChanged(nameof(SelectedChatAvatarImage));
        OnPropertyChanged(nameof(CanSendMessage));
        OnPropertyChanged(nameof(CanRecordVoice));
        OnPropertyChanged(nameof(CanStartVoiceCall));
        OnPropertyChanged(nameof(ShowSelectedChatBlockButton));
        OnPropertyChanged(nameof(ShowSelectedChatSaveContactButton));
        OnPropertyChanged(nameof(ShowSelectedChatGroupInfo));
        OnPropertyChanged(nameof(ShowSelectedGroupAdminControls));
        OnPropertyChanged(nameof(SelectedChatBlockButtonText));
        OnPropertyChanged(nameof(SelectedChatMuteButtonText));
        OnPropertyChanged(nameof(SelectedChatPinButtonText));
        OnPropertyChanged(nameof(SelectedChatFavoriteButtonText));
        OnPropertyChanged(nameof(SelectedChatArchiveButtonText));
        OnPropertyChanged(nameof(SelectedChatPhoneOrJid));
        OnPropertyChanged(nameof(HasSelectedChatPhone));
        OnPropertyChanged(nameof(SelectedChatSubtitle));
        OnPropertyChanged(nameof(CanRequestPhoneOlderHistory));
        OnPropertyChanged(nameof(ShowLoadOlderHeaderButton));
        SyncSelectedChatTypingState(autoScrollIfNewlyShown: false);

        SelectedGroupMembers.Clear();
        GroupMemberSearchQuery = string.Empty;
        RebuildFilteredGroupMembers();
        _pendingMentions.Clear();
        CloseMentionPopup();
        SelectedGroupDescription = string.Empty;
        OnPropertyChanged(nameof(HasGroupMembers));
        OnPropertyChanged(nameof(HasGroupDescription));

        _isSyncingDisappearing = true;
        SelectedChatDisappearingIndex = value?.DisappearingOptionIndex ?? 0;
        _isSyncingDisappearing = false;
        HasMoreOlderMessages = false;
        IsLoadingOlderMessages = false;

        if (value is not null && ActiveSection is NavSection.Link or NavSection.Settings or NavSection.Wallpaper or NavSection.Calls or NavSection.Statuses or NavSection.Starred)
        {
            ActiveSection = NavSection.Chats;
        }
        if (value is not null && ActiveSection == NavSection.Communities)
        {
            SelectedCommunityOverview = null;
        }
        NotifyViewVisibility();

        if (value is null)
        {
            if (!IsDemoMode) _ = _core.SetActiveChatAsync(null, false);
            ReleaseMessages();
            SharedMediaItems.Clear();
            OnPropertyChanged(nameof(HasSharedMedia));
            IsInfoPaneOpen = false;
            return;
        }

        bool chatVisible = !IsInfoPaneCompactOverlay;
        if (!IsDemoMode)
        {
            _ = _core.SetActiveChatAsync(chatVisible ? value.Id : null, chatVisible && MainWindow.IsAppWindowForeground());
        }

        if (chatVisible && value.UnreadCount > 0)
        {
            value.UnreadCount = 0;
            UpdateTotalUnread();
            _notifications.ClearChatNotifications(value.Id);
            if (!IsDemoMode) _ = _core.MarkReadAsync(value.Id);
        }

        if (IsDemoMode)
        {
            LoadDemoMessages(value);
        }
        else
        {
            ReleaseMessages();
            _ = _core.LoadMessagesAsync(value.Id, 40);
            if (!value.IsGroup)
            {
                _ = _core.SubscribePresenceAsync(value.Id);
            }
            if (IsInfoPaneOpen)
            {
                _ = _core.FetchChatInfoAsync(value.Id);
                if (value.IsGroup)
                {
                    _ = _core.FetchGroupInfoAsync(value.Id);
                }
            }
            if (string.IsNullOrEmpty(value.AvatarPath))
            {
                _ = _core.FetchAvatarAsync(value.Id);
            }
        }
    }

    private void NotifyViewVisibility()
    {
        OnPropertyChanged(nameof(ShowCallsView));
        OnPropertyChanged(nameof(ShowStatusesView));
        OnPropertyChanged(nameof(ShowStarredView));
        OnPropertyChanged(nameof(ShowCommunitiesSidebar));
        OnPropertyChanged(nameof(ShowChatsSidebar));
        OnPropertyChanged(nameof(ShowCommunitiesOverviewPane));
        OnPropertyChanged(nameof(ShowChannelsFeedPane));
        OnPropertyChanged(nameof(ShowCommunitiesView));
        OnPropertyChanged(nameof(ShowLinkView));
        OnPropertyChanged(nameof(ShowFullScreenLogin));
        OnPropertyChanged(nameof(ShowMainAppChrome));
        OnPropertyChanged(nameof(ShowSettingsView));
        OnPropertyChanged(nameof(ShowWallpaperView));
        OnPropertyChanged(nameof(ShowConversationView));
        OnPropertyChanged(nameof(ShowEmptyConversationState));
    }

    private void LoadDemoMessages(ChatItem chat)
    {
        _suppressDateSeparatorRefresh = true;
        try
        {
            Messages.Clear();
            if (_demoMessages.TryGetValue(chat.Id, out var list))
            {
                foreach (var dto in list)
                {
                    Messages.Add(MapMessage(dto, chat.IsGroup));
                }
            }
        }
        finally
        {
            _suppressDateSeparatorRefresh = false;
        }
        RefreshMessageDateSeparators();
        RefreshSharedMedia();
        ScrollToBottomRequested?.Invoke(false);
    }

    private void SendDemoAttachment(ChatItem chat, PendingAttachment att, string caption, QuotedPreview? quote)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var dto = new MessageDto
        {
            Id = $"demo-att-{Guid.NewGuid():N}",
            ChatId = chat.Id,
            Sender = "me",
            SenderName = "Tú",
            FromMe = true,
            Timestamp = now,
            Text = string.IsNullOrEmpty(caption) ? (att.IsImage ? "📷 Foto" : att.FileName) : caption,
            Kind = att.IsImage ? "image" : "document",
            Status = "delivered",
            MediaPath = att.FilePath,
            MediaFilename = att.FileName,
            MediaSize = (ulong)att.FileSizeBytes,
            HasDownloadableMedia = true,
            Quoted = quote is null ? null : new QuotedDto { Id = quote.Id, SenderName = quote.SenderName, Text = quote.Text }
        };

        if (!_demoMessages.TryGetValue(chat.Id, out var list))
        {
            list = [];
            _demoMessages[chat.Id] = list;
        }
        list.Add(dto);
        AppendAnimatedMessage(dto, chat.IsGroup);
        chat.LastMessage = att.IsImage ? "📷 Foto" : $"📄 {att.FileName}";
        chat.LastTimestamp = now;
        RefreshFilteredChats();
        ScrollToBottomRequested?.Invoke(true);
    }

    private void SendDemoMessage(ChatItem chat, string text, QuotedPreview? quote)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var dto = new MessageDto
        {
            Id = $"demo-out-{Guid.NewGuid():N}",
            ChatId = chat.Id,
            Sender = "me",
            SenderName = "Tú",
            FromMe = true,
            Timestamp = now,
            Text = text,
            Kind = "text",
            Status = "sent",
            Quoted = quote is null ? null : new QuotedDto { Id = quote.Id, SenderName = quote.SenderName, Text = quote.Text }
        };

        if (!_demoMessages.TryGetValue(chat.Id, out var list))
        {
            list = [];
            _demoMessages[chat.Id] = list;
        }
        list.Add(dto);

        var item = MapMessage(dto, chat.IsGroup);
        item.AnimateEntrance = true;
        Messages.Add(item);
        chat.LastMessage = text;
        chat.LastTimestamp = now;
        RefreshFilteredChats();
        ScrollToBottomRequested?.Invoke(true);

        var chatId = chat.Id;
        var chatName = chat.Name;
        var isGroup = chat.IsGroup;
        var sampleIncoming = list.LastOrDefault(m => !m.FromMe && !string.IsNullOrWhiteSpace(m.Sender));
        var replySenderJid = isGroup ? (sampleIncoming?.Sender ?? "elena@s.whatsapp.net") : chatId;
        var replySenderName = isGroup ? (sampleIncoming?.SenderName ?? "Elena Navarro") : chatName;
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            RunOnUi(() => item.Status = "delivered");

            await Task.Delay(700);
            RunOnUi(() =>
            {
                item.Status = "read";
                ApplyChatTypingEvent(chatId, replySenderJid, replySenderName, "typing");
            });

            await Task.Delay(2200);
            RunOnUi(() =>
            {
                ApplyChatTypingEvent(chatId, replySenderJid, replySenderName, "paused");

                var replyNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var replyDto = new MessageDto
                {
                    Id = $"demo-in-{Guid.NewGuid():N}",
                    ChatId = chatId,
                    Sender = replySenderJid,
                    SenderName = replySenderName,
                    FromMe = false,
                    Timestamp = replyNow,
                    Text = $"¡Recibido en ZapWin! ({text})",
                    Kind = "text",
                    Status = "received"
                };

                list.Add(replyDto);
                chat.LastMessage = isGroup ? $"{replySenderName}: {replyDto.Text}" : replyDto.Text;
                chat.LastTimestamp = replyNow;

                if (SelectedChat?.Id == chatId)
                {
                    AppendAnimatedMessage(replyDto, isGroup);
                    ScrollToBottomRequested?.Invoke(true);
                }
                else
                {
                    chat.UnreadCount++;
                    UpdateTotalUnread();
                    _notifications.ShowIncomingMessage(chatId, chatName, replyDto.Text, isGroup);
                }
                RefreshFilteredChats();
            });
        });
    }

    private void OnAudioPlaybackChanged(string messageId, bool isPlaying, double progress, TimeSpan position)
    {
        RunOnUi(() =>
        {
            var msg = Messages.FirstOrDefault(m => m.Id == messageId);
            if (msg is null) return;
            msg.IsPlayingAudio = isPlaying;
            msg.AudioProgress = progress;
            msg.AudioPositionLabel = isPlaying || progress > 0
                ? $"{(int)position.TotalMinutes}:{position.Seconds:D2}"
                : string.Empty;
        });
    }

    private void OnCoreError(string message) => RunOnUi(() => ShowError(message));

    private void OnNotificationActivated(string chatId)
    {
        RunOnUi(() =>
        {
            BringWindowToFrontRequested?.Invoke();
            var match = _allChats.FirstOrDefault(c => c.Id == chatId);
            if (match is not null)
            {
                ActiveSection = NavSection.Chats;
                SelectedChat = match;
            }
        });
    }

    private void OnNotificationQuickReplySubmitted(string chatId, string replyText)
    {
        RunOnUi(async () =>
        {
            if (string.IsNullOrWhiteSpace(chatId) || string.IsNullOrWhiteSpace(replyText) || IsDemoMode) return;
            MarkChatReadSilently(chatId);
            await _core.SendTextAsync(chatId, replyText.Trim());
        });
    }

    private void OnNotificationMarkReadRequested(string chatId)
    {
        RunOnUi(() => MarkChatReadSilently(chatId));
    }

    private void OnNotificationPlayAudioRequested(string chatId, string msgId)
    {
        RunOnUi(() =>
        {
            BringWindowToFrontRequested?.Invoke();
            var match = _allChats.FirstOrDefault(c => c.Id == chatId);
            if (match is null) return;
            ActiveSection = NavSection.Chats;
            if (SelectedChat?.Id == match.Id)
            {
                var existing = Messages.FirstOrDefault(m => m.Id == msgId);
                if (existing is not null)
                {
                    ToggleAudioPlayback(existing);
                    return;
                }
            }
            _pendingAutoPlayMessageId = msgId;
            SelectedChat = match;
        });
    }

    private void MarkChatReadSilently(string chatId)
    {
        var match = _allChats.FirstOrDefault(c => c.Id == chatId);
        if (match is not null && match.UnreadCount > 0)
        {
            match.UnreadCount = 0;
            UpdateTotalUnread();
        }
        _notifications.ClearChatNotifications(chatId);
        if (!IsDemoMode)
        {
            _ = _core.MarkReadAsync(chatId);
        }
    }

    private void PrunePendingNotificationToasts()
    {
        if (_pendingNotificationToasts.Count == 0) return;
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-30);
        var expired = _pendingNotificationToasts
            .Where(kv => kv.Value.CreatedAt < cutoff)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var k in expired) _pendingNotificationToasts.Remove(k);
        while (_pendingNotificationToasts.Count > 20)
        {
            var oldest = _pendingNotificationToasts.OrderBy(kv => kv.Value.CreatedAt).First().Key;
            _pendingNotificationToasts.Remove(oldest);
        }
    }

    private void OnCoreEventReceived(CoreEventEnvelope ev)
    {
        if (_disposed) return;
        _eventQueue.Enqueue(ev);
        ScheduleCoreEventDrain();
    }

    private void ScheduleCoreEventDrain()
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _eventDrainScheduled, 1, 0) != 0) return;

        if (_dispatcher is null)
        {
            DrainCoreEventsOnUi();
            return;
        }

        if (!_dispatcher.TryEnqueue(DrainCoreEventsOnUi))
        {
            Interlocked.Exchange(ref _eventDrainScheduled, 0);
        }
    }

    private void DrainCoreEventsOnUi()
    {
        if (_disposed)
        {
            Interlocked.Exchange(ref _eventDrainScheduled, 0);
            return;
        }

        var sw = Stopwatch.StartNew();
        int processed = 0;
        _deferChatListRefresh = true;
        _chatListRefreshDirty = false;
        try
        {
            while (processed < 64 && _eventQueue.TryDequeue(out var ev))
            {
                processed++;
                if (!IsDemoMode)
                {
                    try
                    {
                        ProcessCoreEventOnUi(ev);
                    }
                    catch (Exception ex)
                    {
                        App.LogCrash($"CoreEvent.{ev.Type}", ex);
                    }
                }

                if (sw.ElapsedMilliseconds >= 12)
                {
                    break;
                }
            }
        }
        finally
        {
            _deferChatListRefresh = false;
            if (_chatListRefreshDirty)
            {
                _chatListRefreshDirty = false;
                try
                {
                    RefreshFilteredChats();
                }
                catch (Exception ex)
                {
                    App.LogCrash("RefreshFilteredChats", ex);
                }
            }

            Interlocked.Exchange(ref _eventDrainScheduled, 0);
            if (!_eventQueue.IsEmpty && !_disposed)
            {
                ScheduleCoreEventDrain();
            }
        }
    }

    private async Task HandleStatusEventSafeAsync(CoreEventEnvelope ev)
    {
        try
        {
            await HandleStatusEventAsync(ev);
        }
        catch (Exception ex)
        {
            App.LogCrash("HandleStatusEventAsync", ex);
        }
    }

    private void ProcessCoreEventOnUi(CoreEventEnvelope ev)
    {
        switch (ev.Type)
        {
            case "status":
                _ = HandleStatusEventSafeAsync(ev);
                break;

                case "chats":
                    if (ev.Chats is not null) MergeChats(ev.Chats);
                    break;

                case "chat_updated":
                    if (ev.Chat is not null) UpsertSingleChat(ev.Chat);
                    break;

                case "chat_deleted":
                    if (!string.IsNullOrEmpty(ev.ChatId)) RemoveSingleChat(ev.ChatId);
                    break;

                case "avatar_updated":
                    if (!string.IsNullOrEmpty(ev.ChatId) && !string.IsNullOrEmpty(ev.AvatarPath))
                    {
                        Helpers.ImageCache.InvalidatePath(ev.AvatarPath);
                        _avatarCache[ev.ChatId] = ev.AvatarPath;
                        if (IsMeJidMatch(ev.ChatId))
                        {
                            LoadMeAvatar(ev.AvatarPath);
                        }
                        var chat = _allChats.FirstOrDefault(c => c.Id == ev.ChatId);
                        if (chat is not null)
                        {
                            chat.ForceReloadAvatar(ev.AvatarPath);
                            if (SelectedChat?.Id == chat.Id) OnPropertyChanged(nameof(SelectedChatAvatarImage));
                        }
                        foreach (var msg in Messages)
                        {
                            if (!msg.FromMe && string.Equals(msg.Sender, ev.ChatId, StringComparison.OrdinalIgnoreCase))
                            {
                                msg.SenderAvatarPath = ev.AvatarPath;
                            }
                        }
                        foreach (var typer in SelectedChatTypers)
                        {
                            if (string.Equals(typer.SenderJid, ev.ChatId, StringComparison.OrdinalIgnoreCase))
                            {
                                typer.AvatarPath = ev.AvatarPath;
                            }
                        }
                        foreach (var comm in Communities)
                        {
                            if (comm.Id == ev.ChatId)
                            {
                                comm.AvatarPath = ev.AvatarPath;
                                foreach (var sg in comm.Subgroups)
                                {
                                    if (sg.IsAnnouncement && string.IsNullOrWhiteSpace(sg.AvatarPath))
                                    {
                                        sg.AvatarPath = ev.AvatarPath;
                                    }
                                }
                            }
                            foreach (var sg in comm.Subgroups)
                            {
                                if (sg.Id == ev.ChatId)
                                {
                                    sg.AvatarPath = ev.AvatarPath;
                                }
                            }
                        }
                        foreach (var ch in Channels)
                        {
                            if (ch.Id == ev.ChatId)
                            {
                                ch.AvatarPath = ev.AvatarPath;
                                if (SelectedChannel?.Id == ch.Id)
                                {
                                    OnPropertyChanged(nameof(SelectedChannelAvatarImage));
                                }
                            }
                        }
                        foreach (var call in CallHistory)
                        {
                            if (string.Equals(call.ChatId, ev.ChatId, StringComparison.OrdinalIgnoreCase))
                            {
                                call.ForceReloadAvatar(ev.AvatarPath);
                            }
                        }
                    }
                    break;

                case "messages":
                    if (SelectedChat is not null && ev.ChatId == SelectedChat.Id && ev.Messages is not null)
                    {
                        _isRequestingPhoneHistory = false;
                        HasMoreOlderMessages = ev.HasMore;
                        IsLoadingOlderMessages = false;
                        OnPropertyChanged(nameof(CanRequestPhoneOlderHistory));
                        OnPropertyChanged(nameof(ShowLoadOlderHeaderButton));
                        OnPropertyChanged(nameof(LoadOlderButtonText));
                        if (ev.Prepend)
                        {
                            var anchor = Messages.FirstOrDefault();
                            int added = 0;
                            var existingIds = new HashSet<string>(Messages.Select(m => m.Id), StringComparer.Ordinal);
                            _suppressDateSeparatorRefresh = true;
                            try
                            {
                                foreach (var dto in ev.Messages.OrderBy(m => m.Timestamp))
                                {
                                    if (!existingIds.Add(dto.Id)) continue;
                                    var mapped = MapMessage(dto, SelectedChat.IsGroup);
                                    int pos = 0;
                                    while (pos < Messages.Count && Messages[pos].Timestamp <= mapped.Timestamp)
                                    {
                                        pos++;
                                    }
                                    Messages.Insert(pos, mapped);
                                    added++;
                                }
                            }
                            finally
                            {
                                _suppressDateSeparatorRefresh = false;
                            }
                            if (added > 0)
                            {
                                RefreshMessageDateSeparators();
                            }
                            if (!string.IsNullOrEmpty(_pendingJumpMessageId))
                            {
                                var jumpMatch = Messages.FirstOrDefault(m => m.Id == _pendingJumpMessageId);
                                if (jumpMatch is not null)
                                {
                                    _pendingJumpMessageId = null;
                                    _pendingJumpAttempts = 0;
                                    ScrollToMessageRequested?.Invoke(jumpMatch);
                                }
                                else if (added > 0 && HasMoreOlderMessages && _pendingJumpAttempts < 12)
                                {
                                    _pendingJumpAttempts++;
                                    _ = LoadOlderMessagesAsync();
                                }
                                else
                                {
                                    _pendingJumpMessageId = null;
                                    _pendingJumpAttempts = 0;
                                    if (added > 0 && anchor is not null) ScrollToMessageRequested?.Invoke(anchor);
                                }
                            }
                            else if (added > 0 && anchor is not null)
                            {
                                ScrollToMessageRequested?.Invoke(anchor);
                            }
                        }
                        else
                        {
                            _suppressDateSeparatorRefresh = true;
                            try
                            {
                                ReleaseMessages();
                                foreach (var dto in ev.Messages.OrderBy(m => m.Timestamp))
                                {
                                    Messages.Add(MapMessage(dto, SelectedChat.IsGroup));
                                }
                            }
                            finally
                            {
                                _suppressDateSeparatorRefresh = false;
                            }
                            RefreshMessageDateSeparators();

                            if (!string.IsNullOrEmpty(_pendingJumpMessageId))
                            {
                                var jumpMatch = Messages.FirstOrDefault(m => m.Id == _pendingJumpMessageId);
                                if (jumpMatch is not null)
                                {
                                    _pendingJumpMessageId = null;
                                    _pendingJumpAttempts = 0;
                                    ScrollToMessageRequested?.Invoke(jumpMatch);
                                }
                                else if (HasMoreOlderMessages && _pendingJumpAttempts < 12)
                                {
                                    _pendingJumpAttempts++;
                                    _ = LoadOlderMessagesAsync();
                                }
                                else
                                {
                                    _pendingJumpMessageId = null;
                                    _pendingJumpAttempts = 0;
                                    ScrollToBottomRequested?.Invoke(false);
                                }
                            }
                            else
                            {
                                ScrollToBottomRequested?.Invoke(false);
                            }

                            if (!string.IsNullOrEmpty(_pendingAutoPlayMessageId))
                            {
                                var targetId = _pendingAutoPlayMessageId;
                                _pendingAutoPlayMessageId = null;
                                var audioMsg = Messages.FirstOrDefault(m => m.Id == targetId);
                                if (audioMsg is not null)
                                {
                                    ToggleAudioPlayback(audioMsg);
                                }
                            }
                        }
                        if (IsInfoPaneOpen) RefreshSharedMedia();
                    }
                    break;

                case "message_added":
                    if (ev.Message is not null)
                    {
                        if (!ev.Message.FromMe)
                        {
                            ClearChatTyping(ev.Message.ChatId, ev.Message.Sender);
                        }
                        bool isSelectedChat = SelectedChat is not null && ev.Message.ChatId == SelectedChat.Id;
                        bool isViewingInForeground = isSelectedChat && !IsInfoPaneCompactOverlay && MainWindow.IsAppWindowForeground();
                        if (isSelectedChat)
                        {
                            if (Messages.All(m => m.Id != ev.Message.Id))
                            {
                                AppendAnimatedMessage(ev.Message, SelectedChat!.IsGroup);
                                if (IsInfoPaneOpen) RefreshSharedMedia();
                                ScrollToBottomRequested?.Invoke(true);
                            }
                            if (!ev.Message.FromMe && isViewingInForeground)
                            {
                                _ = _core.MarkReadAsync(SelectedChat!.Id);
                            }
                        }

                        if (!isViewingInForeground && ev.Notify && !ev.Message.FromMe)
                        {
                            var chatMatch = _allChats.FirstOrDefault(c => c.Id == ev.Message.ChatId);
                            if (chatMatch is not { IsMuted: true } && chatMatch is not { IsArchived: true })
                            {
                                var chatName = chatMatch?.Name ?? ev.Message.SenderName;
                                var isGroupChat = chatMatch?.IsGroup ?? ev.Message.ChatId.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);
                                var avatarPath = isGroupChat && _avatarCache.TryGetValue(ev.Message.Sender, out var senderAv)
                                    ? senderAv
                                    : chatMatch?.AvatarPath;
                                var previewPath = !string.IsNullOrWhiteSpace(ev.Message.MediaPath)
                                    ? ev.Message.MediaPath
                                    : ev.PreviewPath;

                                var notifBody = ShowNotificationPreview
                                    ? (ev.Message.IsViewOnce ? $"① {ev.Message.Text}" : ev.Message.Text)
                                    : "Nuevo mensaje";
                                var payload = new IncomingNotificationPayload(
                                    ChatId: ev.Message.ChatId,
                                    MessageId: ev.Message.Id,
                                    Title: chatName,
                                    Body: notifBody,
                                    IsGroup: isGroupChat,
                                    GroupSenderName: ShowNotificationPreview && isGroupChat ? ev.Message.SenderName : null,
                                    Kind: ShowNotificationPreview ? ev.Message.Kind : "text",
                                    AvatarPath: avatarPath,
                                    PreviewImagePath: ShowNotificationPreview ? previewPath : null,
                                    DurationSecs: ShowNotificationPreview ? ev.Message.MediaDurationSecs : null,
                                    SilentUpdate: false);

                                _notifications.ShowIncomingMessage(payload);

                                // Track media messages that auto-download shortly after arrival so we can
                                // silently upgrade the live toast in-place with the crisp photo or sticker!
                                if (ShowNotificationPreview &&
                                    ev.Message.Kind is "image" or "sticker" or "gif" &&
                                    string.IsNullOrWhiteSpace(ev.Message.MediaPath))
                                {
                                    PrunePendingNotificationToasts();
                                    _pendingNotificationToasts[ev.Message.Id] = (payload, DateTimeOffset.UtcNow);
                                }
                            }
                        }
                    }
                    break;

                case "message_updated":
                    if (ev.Message is not null)
                    {
                        if (SelectedChat?.Id == ev.Message.ChatId)
                        {
                            var existing = Messages.FirstOrDefault(m => m.Id == ev.Message.Id);
                            if (existing is not null)
                            {
                                bool textChanged = !string.Equals(existing.Text, ev.Message.Text, StringComparison.Ordinal);
                                existing.Text = ev.Message.Text;
                                if (textChanged && (existing.HasTranslation || existing.IsTranslating))
                                {
                                    existing.TranslatedText = null;
                                    existing.TranslatedFromLang = null;
                                    existing.IsTranslating = false;
                                    if (AutoTranslateIncoming && !existing.FromMe && !ev.Message.IsDeleted)
                                    {
                                        MaybeQueueAutoTranslation(existing);
                                    }
                                }
                                existing.Status = ev.Message.Status;
                                existing.IsEdited = ev.Message.IsEdited;
                                existing.IsDeleted = ev.Message.IsDeleted;
                                existing.IsViewOnce = existing.IsViewOnce || ev.Message.IsViewOnce;
                                existing.IsStarred = ev.Message.IsStarred;
                                existing.IsDownloadingMedia = false;
                                if (ev.Message.IsDeleted)
                                {
                                    existing.Kind = "text";
                                    existing.HasDownloadableMedia = false;
                                    existing.MediaPath = null;
                                    existing.StickerAudioPath = null;
                                    existing.LinkTitle = null;
                                    existing.LinkDescription = null;
                                    existing.LinkUrl = null;
                                    existing.LinkThumbPath = null;
                                    existing.SetPoll(null);
                                    existing.ReleaseVisualResources();
                                }
                                else
                                {
                                    if (!string.IsNullOrEmpty(ev.Message.MediaPath))
                                    {
                                        existing.MediaPath = ev.Message.MediaPath;
                                        EnsureDocumentPreviewAsync(existing, _chatSwitchCts?.Token ?? CancellationToken.None, includeGenericDocs: false, allowAutoDownload: false);
                                    }
                                    if (!string.IsNullOrEmpty(ev.Message.LinkUrl)) existing.LinkUrl = ev.Message.LinkUrl;
                                    if (!string.IsNullOrEmpty(ev.Message.LinkTitle)) existing.LinkTitle = ev.Message.LinkTitle;
                                    if (!string.IsNullOrEmpty(ev.Message.LinkDescription)) existing.LinkDescription = ev.Message.LinkDescription;
                                    if (!string.IsNullOrEmpty(ev.Message.LinkThumbPath))
                                    {
                                        existing.LinkThumbPath = ev.Message.LinkThumbPath;
                                        existing.RefreshLinkThumbImage();
                                    }
                                    if (!string.IsNullOrEmpty(ev.Message.StickerAudioPath)) existing.StickerAudioPath = ev.Message.StickerAudioPath;
                                    if (ev.Message.Poll is not null) existing.SetPoll(ev.Message.Poll);
                                    PropagateQuotedThumbnailFrom(existing);
                                }
                                existing.SetReactions(ev.Message.Reactions, (s, fm, nm) => ResolveReactionSender(s, fm, nm, existing.ChatId));
                            }
                        }

                        if (SelectedChannel?.Id == ev.Message.ChatId)
                        {
                            var chMsg = ChannelMessages.FirstOrDefault(m => m.Id == ev.Message.Id);
                            if (chMsg is not null)
                            {
                                if (!string.IsNullOrEmpty(ev.Message.Text)) chMsg.Text = ev.Message.Text;
                                if (!string.IsNullOrEmpty(ev.Message.MediaPath)) chMsg.MediaPath = ev.Message.MediaPath;
                                if (ev.Message.Poll is not null) chMsg.SetPoll(ev.Message.Poll);
                                chMsg.SetReactions(ev.Message.Reactions);
                            }
                        }

                        if (!string.IsNullOrEmpty(ev.Message.MediaPath))
                        {
                            var infoDoc = InfoMediaDocs.FirstOrDefault(m => m.Id == ev.Message.Id);
                            if (infoDoc is not null)
                            {
                                infoDoc.MediaPath = ev.Message.MediaPath;
                                EnsureDocumentPreviewAsync(infoDoc, _chatSwitchCts?.Token ?? CancellationToken.None, includeGenericDocs: true, allowAutoDownload: false);
                            }
                            var infoPhoto = InfoMediaPhotos.FirstOrDefault(m => m.Id == ev.Message.Id);
                            if (infoPhoto is not null)
                            {
                                infoPhoto.MediaPath = ev.Message.MediaPath;
                                EnsureDocumentPreviewAsync(infoPhoto, _chatSwitchCts?.Token ?? CancellationToken.None, includeGenericDocs: false, allowAutoDownload: false);
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(ev.Message.MediaPath) &&
                            string.Equals(_pendingOpenDocumentId, ev.Message.Id, StringComparison.Ordinal))
                        {
                            _pendingOpenDocumentId = null;
                            _ = OpenLocalDocumentExternallyAsync(ev.Message.MediaPath, ev.Message.MediaFilename);
                        }

                        if (!string.IsNullOrWhiteSpace(ev.Message.MediaPath) &&
                            _pendingNotificationToasts.Remove(ev.Message.Id, out var pending) &&
                            (DateTimeOffset.UtcNow - pending.CreatedAt).TotalSeconds <= 30 &&
                            File.Exists(ev.Message.MediaPath))
                        {
                            _notifications.ShowIncomingMessage(pending.Payload with
                            {
                                PreviewImagePath = ev.Message.MediaPath,
                                SilentUpdate = true
                            });
                        }
                    }
                    break;

                case "call_log":
                    if (ev.Calls is not null)
                    {
                        CallHistory.Clear();
                        int avatarRequests = 0;
                        foreach (var c in ev.Calls)
                        {
                            var entry = MapCallEntry(c);
                            CallHistory.Add(entry);
                            if (!IsDemoMode && string.IsNullOrWhiteSpace(entry.AvatarPath) && avatarRequests < 15)
                            {
                                avatarRequests++;
                                _ = _core.FetchAvatarAsync(entry.ChatId);
                            }
                        }
                        OnPropertyChanged(nameof(HasCallHistory));
                    }
                    break;

                case "call_state":
                    if (ev.Call is not null)
                    {
                        HandleCallStateEvent(ev.Call);
                    }
                    break;

                case "starred_messages":
                    if (ev.Messages is not null)
                    {
                        StarredMessages.Clear();
                        foreach (var dto in ev.Messages)
                        {
                            var isGroup = _allChats.FirstOrDefault(c => c.Id == dto.ChatId)?.IsGroup ?? false;
                            StarredMessages.Add(MapMessage(dto, isGroup));
                        }
                        OnPropertyChanged(nameof(HasStarredMessages));
                    }
                    break;

                case "communities":
                    if (ev.Communities is not null)
                    {
                        SetCommunitiesFromDtos(ev.Communities);
                    }
                    break;

                case "channels":
                    if (ev.Channels is not null)
                    {
                        SetChannelsFromDtos(ev.Channels);
                    }
                    break;

                case "channel_messages":
                    if (SelectedChannel is not null && ev.ChannelId == SelectedChannel.Id && ev.Messages is not null)
                    {
                        ChannelMessages.Clear();
                        foreach (var dto in ev.Messages)
                        {
                            ChannelMessages.Add(MapMessage(dto, false, allowAutoDownload: false));
                        }
                        OnPropertyChanged(nameof(HasChannelMessages));
                    }
                    break;

                case "message_deleted":
                    if (!string.IsNullOrEmpty(ev.MessageId) && SelectedChat?.Id == ev.ChatId)
                    {
                        var target = Messages.FirstOrDefault(m => m.Id == ev.MessageId);
                        if (target is not null) Messages.Remove(target);
                    }
                    break;

                case "search_results":
                    if (ev.Results is not null)
                    {
                        if (string.IsNullOrEmpty(ev.ChatId))
                        {
                            // Global sidebar message search results (never collide with in-chat search!)
                            if (string.Equals((ev.Query ?? string.Empty).Trim(), SearchQuery.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                GlobalMessageSearchResults.Clear();
                                foreach (var m in ev.Results)
                                {
                                    var chat = _allChats.FirstOrDefault(c => c.Id == m.ChatId);
                                    if (chat is null) continue;
                                    GlobalMessageSearchResults.Add(new SearchResultItem
                                    {
                                        ChatId = m.ChatId,
                                        ChatName = chat.Name,
                                        ChatAvatarPath = chat.AvatarPath,
                                        IsGroup = chat.IsGroup,
                                        FromMe = m.FromMe,
                                        MessageId = m.Id,
                                        SenderName = m.SenderName,
                                        Text = m.Text,
                                        Timestamp = m.Timestamp
                                    });
                                }
                                IsGlobalMessageSearching = false;
                                NotifyGlobalSearchStateChanged();
                            }
                        }
                        else if (SelectedChat?.Id == ev.ChatId)
                        {
                            MessageSearchResults.Clear();
                            foreach (var m in ev.Results)
                            {
                                var chat = _allChats.FirstOrDefault(c => c.Id == m.ChatId);
                                MessageSearchResults.Add(new SearchResultItem
                                {
                                    ChatId = m.ChatId,
                                    ChatName = chat?.Name ?? m.ChatId,
                                    ChatAvatarPath = chat?.AvatarPath,
                                    IsGroup = chat?.IsGroup ?? m.ChatId.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase),
                                    FromMe = m.FromMe,
                                    MessageId = m.Id,
                                    SenderName = m.SenderName,
                                    Text = m.Text,
                                    Timestamp = m.Timestamp
                                });
                            }
                            ActiveSearchResultIndex = MessageSearchResults.Count > 0 ? 0 : -1;
                            NotifySearchStateChanged();
                            if (ActiveSearchResultIndex >= 0)
                            {
                                JumpToSearchResultAt(0);
                            }
                        }
                    }
                    break;

                case "typing":
                    if (!string.IsNullOrEmpty(ev.ChatId))
                    {
                        ApplyChatTypingEvent(ev.ChatId, ev.Sender, ev.SenderName, ev.Activity);
                    }
                    break;

                case "presence":
                    if (!string.IsNullOrEmpty(ev.ChatId))
                    {
                        var chat = _allChats.FirstOrDefault(c => c.Id == ev.ChatId);
                        if (chat is not null)
                        {
                            if (ev.Online)
                            {
                                chat.PresenceText = "En línea";
                            }
                            else if (ev.LastSeen is > 0)
                            {
                                var dt = DateTimeOffset.FromUnixTimeSeconds(ev.LastSeen.Value).ToLocalTime();
                                var nowLocal = DateTimeOffset.Now;
                                chat.PresenceText = dt.Date == nowLocal.Date
                                    ? $"Últ. vez hoy a las {dt:HH:mm}"
                                    : (dt.Date == nowLocal.Date.AddDays(-1)
                                        ? $"Últ. vez ayer a las {dt:HH:mm}"
                                        : $"Últ. vez el {dt:dd/MM} a las {dt:HH:mm}");
                            }
                            else
                            {
                                chat.PresenceText = string.Empty;
                            }
                            if (SelectedChat?.Id == chat.Id) OnPropertyChanged(nameof(SelectedChatSubtitle));
                        }
                    }
                    break;

                case "contacts":
                    if (ev.Contacts is not null)
                    {
                        Contacts.Clear();
                        foreach (var c in ev.Contacts)
                        {
                            Contacts.Add(new ContactItem { Jid = c.Jid, Name = c.Name });
                        }
                    }
                    break;

                case "pinned_message_updated":
                    if (SelectedChat is not null && ev.ChatId == SelectedChat.Id)
                    {
                        if (!string.IsNullOrEmpty(ev.MessageId))
                        {
                            PinnedMessageId = ev.MessageId;
                            PinnedMessageSender = ev.SenderName ?? string.Empty;
                            PinnedMessagePreview = ev.Preview ?? string.Empty;
                        }
                        else
                        {
                            PinnedMessageId = null;
                            PinnedMessageSender = string.Empty;
                            PinnedMessagePreview = string.Empty;
                        }
                    }
                    break;

                case "group_info":
                    if (SelectedChat is not null && ev.ChatId == SelectedChat.Id)
                    {
                        SelectedGroupDescription = ev.Description ?? string.Empty;
                        SelectedGroupMembers.Clear();
                        GroupMemberSearchQuery = string.Empty;
                        RebuildFilteredGroupMembers();
                        if (ev.Participants is not null)
                        {
                            foreach (var p in ev.Participants)
                            {
                                bool isMe = IsMeJidMatch(p.Jid);
                                if (isMe && p.IsAdmin && !IsSelectedChatMeAdmin)
                                {
                                    IsSelectedChatMeAdmin = true;
                                    OnPropertyChanged(nameof(ShowSelectedGroupAdminControls));
                                }
                                SelectedGroupMembers.Add(new GroupMemberItem
                                {
                                    Jid = p.Jid,
                                    Name = p.Name,
                                    IsAdmin = p.IsAdmin,
                                    IsMe = isMe,
                                    CanManageAsAdmin = IsSelectedChatMeAdmin && !isMe,
                                    AvatarPath = ResolveKnownAvatarPath(p.Jid)
                                });
                            }
                            // Second pass in case our own admin entry appeared after earlier members
                            if (IsSelectedChatMeAdmin && SelectedGroupMembers.Any(m => !m.IsMe && !m.CanManageAsAdmin))
                            {
                                RefreshGroupMembersAdminFlags();
                            }
                        }
                        OnPropertyChanged(nameof(HasGroupMembers));
                        OnPropertyChanged(nameof(HasGroupDescription));
                        OnPropertyChanged(nameof(SelectedGroupMembersHeader));
                        RebuildFilteredGroupMembers();
                        if (!string.IsNullOrEmpty(ComposerText) && ComposerText.Contains('@'))
                        {
                            UpdateMentionSuggestions(ComposerText, ComposerText.Length);
                        }
                    }
                    break;

                case "chat_info":
                    if (SelectedChat is not null && ev.ChatInfo is not null && ev.ChatInfo.ChatId == SelectedChat.Id)
                    {
                        ApplyChatInfo(ev.ChatInfo, SelectedChat.IsGroup);
                    }
                    break;

                case "group_invite_link":
                    if (SelectedChat is not null && ev.ChatId == SelectedChat.Id && !string.IsNullOrWhiteSpace(ev.Link))
                    {
                        SelectedGroupInviteLink = ev.Link.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? ev.Link
                            : $"https://chat.whatsapp.com/{ev.Link}";
                        OnPropertyChanged(nameof(HasSelectedGroupInviteLink));
                    }
                    break;

                case "group_left":
                    if (SelectedChat is not null && ev.ChatId == SelectedChat.Id)
                    {
                        IsInfoPaneOpen = false;
                        SelectedChat = null;
                    }
                    break;

                case "storage_stats":
                    if (ev.Stats is not null)
                    {
                        ApplyStorageStats(ev.Stats);
                    }
                    break;

                case "media_cache_cleared":
                    IsClearingStorage = false;
                    if (ev.Stats is not null)
                    {
                        ApplyStorageStats(ev.Stats);
                    }
                    break;

                case "account_privacy":
                    ApplyAccountPrivacy(ev);
                    break;

                case "message_receipts":
                    if (_pendingReceiptsTcs is not null && ev.MessageId == _pendingReceiptsMsgId)
                    {
                        _pendingReceiptsTcs.TrySetResult(ev.Receipts ?? []);
                        _pendingReceiptsTcs = null;
                        _pendingReceiptsMsgId = null;
                    }
                    break;

                case "stickers":
                    _rawSyncedStickers = ev.Stickers?.ToList() ?? [];
                    // Keep SyncedStickers decoded only if already open; otherwise decode lazily when picker opens!
                    if (SyncedStickers.Count > 0 || ActiveCategoryStickers.Count > 0)
                    {
                        SyncedStickers.Clear();
                        ActiveCategoryStickers.Clear();
                        EnsureSyncedStickersLoaded();
                    }
                    else
                    {
                        OnPropertyChanged(nameof(HasSyncedStickers));
                    }
                    break;

                case "statuses":
                    StatusStories.Clear();
                    if (ev.Statuses is not null)
                    {
                        foreach (var st in ev.Statuses)
                        {
                            StatusStories.Add(MapStatus(st));
                        }
                    }
                    OnPropertyChanged(nameof(HasStatuses));
                    break;

                case "status_added":
                    if (ev.StatusItem is not null)
                    {
                        var mapped = MapStatus(ev.StatusItem);
                        var existingIdx = -1;
                        for (int i = 0; i < StatusStories.Count; i++)
                        {
                            if (StatusStories[i].Id == mapped.Id) { existingIdx = i; break; }
                        }
                        if (existingIdx >= 0) StatusStories[existingIdx] = mapped;
                        else StatusStories.Insert(0, mapped);
                        if (ActiveStatusStory?.Id == mapped.Id)
                        {
                            ActiveStatusStory = mapped;
                        }
                        OnPropertyChanged(nameof(HasStatuses));
                    }
                    break;

                case "sync_progress":
                    SyncProgress = ev.Progress;
                    IsSyncing = ev.Progress > 0 && ev.Progress < 100;
                    break;

                case "audio_devices":
                    ApplyAudioDevicesList(ev.Microphones, ev.Speakers);
                    break;

                case "older_history_result":
                    if (!string.IsNullOrEmpty(ev.ChatId))
                    {
                        if (ev.AddedCount == 0 && !ev.HasMore)
                        {
                            _phoneHistoryExhaustedChats.Add(ev.ChatId);
                            if (SelectedChat?.Id == ev.ChatId)
                            {
                                ShowNotice("No hay mensajes anteriores disponibles en tu teléfono para este chat.");
                            }
                        }
                        if (SelectedChat?.Id == ev.ChatId)
                        {
                            _isRequestingPhoneHistory = false;
                            IsLoadingOlderMessages = false;
                            OnPropertyChanged(nameof(CanRequestPhoneOlderHistory));
                            OnPropertyChanged(nameof(ShowLoadOlderHeaderButton));
                            OnPropertyChanged(nameof(LoadOlderButtonText));
                        }
                    }
                    break;

                case "profile_updated":
                    if (!string.IsNullOrWhiteSpace(ev.ProfileName))
                    {
                        MeDisplayName = ev.ProfileName;
                        MyProfileNameEdit = ev.ProfileName;
                    }
                    if (ev.ProfileAbout is not null)
                    {
                        MeAbout = ev.ProfileAbout;
                        MyProfileAboutEdit = ev.ProfileAbout;
                    }
                    if (!string.IsNullOrWhiteSpace(ev.AvatarPath))
                    {
                        Helpers.ImageCache.InvalidatePath(ev.AvatarPath);
                        if (!string.IsNullOrEmpty(_meRawJid)) _avatarCache[_meRawJid] = ev.AvatarPath;
                        LoadMeAvatar(ev.AvatarPath);
                    }
                    ShowNotice("Perfil de WhatsApp actualizado.");
                    break;

                case "sticker_pack_imported":
                    ShowNotice(Loc.IsEnglish
                        ? $"Pack \"{ev.PackName ?? "Stickers"}\" imported ({ev.Count} stickers)."
                        : $"Pack «{ev.PackName ?? "Stickers"}» importado ({ev.Count} stickers).");
                    break;

                case "chat_exported":
                    ShowNotice(ev.MediaCount > 0
                        ? (Loc.IsEnglish
                            ? $"Chat exported ({ev.MessageCount:N0} messages and {ev.MediaCount:N0} media files)."
                            : $"Chat exportado ({ev.MessageCount:N0} mensajes y {ev.MediaCount:N0} archivos).")
                        : (Loc.IsEnglish
                            ? $"Chat exported ({ev.MessageCount:N0} messages)."
                            : $"Chat exportado ({ev.MessageCount:N0} mensajes)."));
                    break;

                case "notice":
                    if (!string.IsNullOrWhiteSpace(ev.NoticeText))
                    {
                        ShowNotice(ev.NoticeText);
                    }
                    break;
        }
    }

    private void ApplyAudioDevicesList(List<string>? mics, List<string>? speakers)
    {
        _isSyncingAudioVideoDevices = true;
        try
        {
            AvailableMicrophones.Clear();
            AvailableMicrophones.Add(Loc.T("Predeterminado del sistema"));
            int micIdx = 0;
            var prefMic = _settings.Data.PreferredMicrophone;
            if (mics is not null)
            {
                for (int i = 0; i < mics.Count; i++)
                {
                    AvailableMicrophones.Add(mics[i]);
                    if (!string.IsNullOrEmpty(prefMic) && string.Equals(mics[i], prefMic, StringComparison.OrdinalIgnoreCase))
                    {
                        micIdx = i + 1;
                    }
                }
            }
            SelectedMicrophoneIndex = micIdx;

            AvailableSpeakers.Clear();
            AvailableSpeakers.Add(Loc.T("Predeterminado del sistema"));
            int spkIdx = 0;
            var prefSpk = _settings.Data.PreferredSpeaker;
            if (speakers is not null)
            {
                for (int i = 0; i < speakers.Count; i++)
                {
                    AvailableSpeakers.Add(speakers[i]);
                    if (!string.IsNullOrEmpty(prefSpk) && string.Equals(speakers[i], prefSpk, StringComparison.OrdinalIgnoreCase))
                    {
                        spkIdx = i + 1;
                    }
                }
            }
            SelectedSpeakerIndex = spkIdx;
        }
        finally
        {
            _isSyncingAudioVideoDevices = false;
        }
    }

    private void RefreshGroupMembersAdminFlags()
    {
        if (SelectedGroupMembers.Count == 0) return;
        var updated = SelectedGroupMembers
            .Select(m => new GroupMemberItem
            {
                Jid = m.Jid,
                Name = m.Name,
                IsAdmin = m.IsAdmin,
                IsEveryone = m.IsEveryone,
                IsMe = m.IsMe,
                CanManageAsAdmin = IsSelectedChatMeAdmin && !m.IsMe,
                CustomSubtitle = m.CustomSubtitle,
                AvatarPath = m.AvatarPath
            })
            .ToList();
        SelectedGroupMembers.Clear();
        foreach (var item in updated) SelectedGroupMembers.Add(item);
        RebuildFilteredGroupMembers();
    }

    private async Task HandleStatusEventAsync(CoreEventEnvelope ev)
    {
        if (!string.IsNullOrWhiteSpace(ev.MeName))
        {
            MeDisplayName = ev.MeName;
            if (string.IsNullOrWhiteSpace(MyProfileNameEdit) || ActiveSection != NavSection.Settings)
            {
                MyProfileNameEdit = ev.MeName;
            }
            var active = _settings.GetActiveAccount();
            if (active.Label == "Principal" || active.Label.StartsWith("Cuenta "))
            {
                active.Label = ev.MeName;
                ActiveAccountLabel = active.Label;
                ActiveAccountInitials = active.Initials;
                _settings.Save();
            }
        }
        if (!string.IsNullOrWhiteSpace(ev.MeJid))
        {
            _meRawJid = ev.MeJid;
            var formattedMe = ChatItem.FormatPhoneFromJidOrNumber(null, ev.MeJid);
            MeJid = formattedMe ?? ev.MeJid;
            var active = _settings.GetActiveAccount();
            if (!string.IsNullOrWhiteSpace(formattedMe))
            {
                active.PhoneHint = formattedMe;
                _settings.Save();
            }
            if (_avatarCache.TryGetValue(_meRawJid, out var cachedMeAvatar))
            {
                LoadMeAvatar(cachedMeAvatar);
            }
            else if (ev.Status == "connected")
            {
                _ = _core.FetchAvatarAsync(_meRawJid);
            }
        }

        ConnectionState = ev.Status switch
        {
            "starting" => ConnectionPhase.Starting,
            "unlinked" => ConnectionPhase.Unlinked,
            "connecting" => ConnectionPhase.Connecting,
            "connected" => ConnectionPhase.Connected,
            "disconnected" => ConnectionPhase.Disconnected,
            "logged_out" => ConnectionPhase.LoggedOut,
            "failed" => ConnectionPhase.Failed,
            _ => ConnectionPhase.Starting
        };

        StatusSummary = ConnectionState switch
        {
            ConnectionPhase.Starting => $"Iniciando ({ActiveAccountLabel})…",
            ConnectionPhase.Unlinked => ev.Reason ?? "Escanea el código QR o enlaza por número",
            ConnectionPhase.Connecting => "Conectando a WhatsApp…",
            ConnectionPhase.Connected => string.IsNullOrWhiteSpace(MeDisplayName) || MeDisplayName == "Sin vincular"
                ? $"Conectado · {ActiveAccountLabel}"
                : $"Conectado como {MeDisplayName}",
            ConnectionPhase.Disconnected => string.IsNullOrWhiteSpace(ev.Reason)
                ? "Desconectado · Reintentando…"
                : $"Desconectado: {ev.Reason}",
            ConnectionPhase.LoggedOut => string.IsNullOrWhiteSpace(ev.Reason)
                ? "Sesión cerrada. Generando nuevo código QR…"
                : ev.Reason,
            ConnectionPhase.Failed => ev.Reason ?? "Error de conexión",
            _ => StatusSummary
        };

        TitleBarSubtitle = ConnectionState switch
        {
            ConnectionPhase.Connected => $"{ActiveAccountLabel} · Conectado",
            ConnectionPhase.Unlinked => $"{ActiveAccountLabel} · Vincular dispositivo",
            ConnectionPhase.Connecting => $"{ActiveAccountLabel} · Conectando…",
            ConnectionPhase.Disconnected => $"{ActiveAccountLabel} · Sin conexión",
            ConnectionPhase.LoggedOut => $"{ActiveAccountLabel} · Sesión cerrada",
            ConnectionPhase.Failed => $"{ActiveAccountLabel} · Error de conexión",
            _ => ActiveAccountLabel
        };

        if (!string.IsNullOrEmpty(ev.PairCode)) PairCode = ev.PairCode;

        if (ConnectionState == ConnectionPhase.LoggedOut)
        {
            ClearLocalAccountUiState();
            QrImage = null;
            PairCode = string.Empty;
            IsWaitingForQr = true;
            ActiveSection = NavSection.Link;
        }
        else if (!string.IsNullOrEmpty(ev.Qr))
        {
            var renderedQr = await QrRenderService.RenderQrAsync(ev.Qr);
            if (ConnectionState == ConnectionPhase.Unlinked)
            {
                QrImage = renderedQr;
                IsWaitingForQr = false;
            }
        }
        else if (ConnectionState == ConnectionPhase.Connected)
        {
            IsWaitingForQr = false;
            QrImage = null;
            PairCode = string.Empty;
            _requestedAvatarIds.Clear();
            if (ActiveSection == NavSection.Link) ActiveSection = NavSection.Chats;
            _ = _core.ListCallsAsync();
            _ = _core.ListStarredAsync();
            _ = _core.ListAudioDevicesAsync();
            _ = PushCorePreferencesAsync();
            _ = _core.FetchAccountPrivacyAsync();
            bool isFg = MainWindow.IsAppWindowForeground();
            _ = _core.SetWindowOnlineAsync(isFg);
            _ = _core.SetActiveChatAsync(SelectedChat?.Id, SelectedChat is not null && isFg);
            foreach (var c in FilteredChats.Take(32))
            {
                if (string.IsNullOrEmpty(c.AvatarPath))
                {
                    RequestChatAvatarIfNeeded(c.Id);
                }
            }
        }
        else if (ConnectionState == ConnectionPhase.Failed)
        {
            IsWaitingForQr = false;
        }
        else if (ConnectionState is ConnectionPhase.Unlinked or ConnectionPhase.Starting or ConnectionPhase.Connecting)
        {
            IsWaitingForQr = QrImage is null;
        }

        NotifyViewVisibility();
    }

    private bool IsMeJidMatch(string jid)
    {
        if (string.IsNullOrWhiteSpace(_meRawJid) || string.IsNullOrWhiteSpace(jid)) return false;
        if (string.Equals(jid, _meRawJid, StringComparison.OrdinalIgnoreCase)) return true;
        var meBare = _meRawJid.Split('@')[0].Split(':')[0];
        var jidBare = jid.Split('@')[0].Split(':')[0];
        return !string.IsNullOrEmpty(meBare) && string.Equals(meBare, jidBare, StringComparison.OrdinalIgnoreCase);
    }

    private void ReleaseMessages()
    {
        foreach (var msg in Messages)
        {
            msg.ReleaseVisualResources();
        }
        Messages.Clear();
    }

    public void EnsureSyncedStickersLoaded()
    {
        if (SyncedStickers.Count == 0 && _rawSyncedStickers.Count > 0)
        {
            foreach (var s in _rawSyncedStickers)
            {
                if (!File.Exists(s.Path)) continue;
                var bmp = Helpers.ImageCache.GetOrLoad(s.Path, decodePixelWidth: 96, autoPlay: true);
                SyncedStickers.Add(new StickerPackItem
                {
                    Id = s.Id,
                    Name = !string.IsNullOrWhiteSpace(s.AudioPath)
                        ? "🔊 Sticker con audio"
                        : (s.IsFavorite ? "Sticker favorito" : (s.IsReceived && !s.IsRecent ? "Sticker recibido" : "Sticker reciente")),
                    FilePath = s.Path,
                    SendPath = s.SendPath ?? s.Path,
                    AudioPath = s.AudioPath,
                    IsFavorite = s.IsFavorite,
                    IsRecent = s.IsRecent || (!s.IsFavorite && !s.IsReceived),
                    IsReceived = s.IsReceived,
                    Preview = bmp
                });
            }
        }
        RebuildActiveStickerCategory();
        OnPropertyChanged(nameof(HasSyncedStickers));
    }

    public void RebuildActiveStickerCategory()
    {
        ActiveCategoryStickers.Clear();
        IEnumerable<StickerPackItem> filtered = SelectedStickerSubTabIndex switch
        {
            1 => SyncedStickers.Where(s => s.IsFavorite),
            2 => SyncedStickers.Where(s => s.IsReceived),
            _ => SyncedStickers.Where(s => s.IsRecent || (!s.IsFavorite && !s.IsReceived))
        };
        foreach (var item in filtered)
        {
            ActiveCategoryStickers.Add(item);
        }
        OnPropertyChanged(nameof(HasActiveCategoryStickers));
        OnPropertyChanged(nameof(ActiveStickerEmptyMessage));
    }

    public void ReleasePickerMedia()
    {
        if (GifResults.Count > 0)
        {
            GifResults.Clear();
            OnPropertyChanged(nameof(HasGifResults));
        }
        if (SyncedStickers.Count > 0 || ActiveCategoryStickers.Count > 0)
        {
            SyncedStickers.Clear();
            ActiveCategoryStickers.Clear();
            OnPropertyChanged(nameof(HasSyncedStickers));
            OnPropertyChanged(nameof(HasActiveCategoryStickers));
        }
        Helpers.ImageCache.PruneDeadEntries();
    }

    public void TrimMemoryForBackground()
    {
        CloseLightbox();
        CloseMentionPopup();
        ReleasePickerMedia();
        _translator?.UnloadModels();
        SelectedChat = null;
        if (SharedMediaItems.Count > 0)
        {
            SharedMediaItems.Clear();
            OnPropertyChanged(nameof(HasSharedMedia));
        }
    }

    private void LoadMeAvatar(string path)
    {
        MeAvatarImage = Helpers.ImageCache.GetOrLoad(path, decodePixelWidth: 64);
    }

    private static bool IsNonChatBroadcastOrChannel(string? jid) =>
        !string.IsNullOrEmpty(jid) &&
        (jid.EndsWith("@newsletter", StringComparison.OrdinalIgnoreCase) ||
         jid.EndsWith("@broadcast", StringComparison.OrdinalIgnoreCase));

    private void MergeChats(List<ChatDto> incoming)
    {
        var existingById = new Dictionary<string, ChatItem>(_allChats.Count, StringComparer.Ordinal);
        foreach (var c in _allChats)
        {
            existingById[c.Id] = c;
        }

        var incomingIds = new HashSet<string>(incoming.Count, StringComparer.Ordinal);
        foreach (var dto in incoming)
        {
            if (IsNonChatBroadcastOrChannel(dto.Id)) continue;
            incomingIds.Add(dto.Id);
            if (!string.IsNullOrWhiteSpace(dto.AvatarPath))
            {
                _avatarCache[dto.Id] = dto.AvatarPath;
                if (IsMeJidMatch(dto.Id)) LoadMeAvatar(dto.AvatarPath);
            }
            if (existingById.TryGetValue(dto.Id, out var existing))
            {
                var prevPhone = existing.Phone;
                UpdateChatFields(existing, dto);
                if (SelectedChat?.Id == existing.Id && !string.Equals(prevPhone, existing.Phone, StringComparison.Ordinal))
                {
                    OnPropertyChanged(nameof(SelectedChatPhoneOrJid));
                }
            }
            else
            {
                var mapped = MapChat(dto);
                _allChats.Add(mapped);
                existingById[mapped.Id] = mapped;
            }
        }

        // Remove chats that were deleted on the phone or merged in archive.db
        if (_allChats.Count > 0)
        {
            for (int i = _allChats.Count - 1; i >= 0; i--)
            {
                if (!incomingIds.Contains(_allChats[i].Id))
                {
                    var removedId = _allChats[i].Id;
                    _allChats.RemoveAt(i);
                    _notifications.ClearChatNotifications(removedId);
                    if (SelectedChat?.Id == removedId)
                    {
                        SelectedChat = null;
                    }
                }
            }
        }

        RefreshFilteredChats();
        NotifyViewVisibility();
    }

    private void RemoveSingleChat(string chatId)
    {
        var idx = _allChats.FindIndex(c => c.Id == chatId);
        if (idx >= 0)
        {
            _allChats.RemoveAt(idx);
        }
        _notifications.ClearChatNotifications(chatId);
        if (SelectedChat?.Id == chatId)
        {
            SelectedChat = null;
        }
        RefreshFilteredChats();
    }

    private void UpsertSingleChat(ChatDto dto)
    {
        if (IsNonChatBroadcastOrChannel(dto.Id)) return;
        if (!string.IsNullOrWhiteSpace(dto.AvatarPath)) _avatarCache[dto.Id] = dto.AvatarPath;
        var existing = _allChats.FirstOrDefault(c => c.Id == dto.Id);
        if (existing is not null)
        {
            var prevPhone = existing.Phone;
            bool orderOrFilterChanged =
                existing.IsPinned != dto.IsPinned ||
                existing.IsFavorite != dto.IsFavorite ||
                existing.IsArchived != dto.IsArchived ||
                existing.LastTimestamp != dto.LastTimestamp ||
                existing.UnreadCount != dto.UnreadCount;
            UpdateChatFields(existing, dto);
            if (SelectedChat?.Id == existing.Id && !string.Equals(prevPhone, existing.Phone, StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(SelectedChatPhoneOrJid));
            }
            if (!orderOrFilterChanged)
            {
                return;
            }
        }
        else
        {
            _allChats.Add(MapChat(dto));
        }
        RefreshFilteredChats();
    }

    private void RefreshFilteredChats()
    {
        if (_deferChatListRefresh)
        {
            _chatListRefreshDirty = true;
            return;
        }

        foreach (var c in _allChats)
        {
            var expected = _chatDrafts.TryGetValue(c.Id, out var d) ? d : string.Empty;
            if (!string.Equals(c.DraftText, expected, StringComparison.Ordinal))
            {
                c.DraftText = expected;
            }
        }

        IEnumerable<ChatItem> query = _allChats;

        if (ActiveSection == NavSection.Archived)
        {
            query = query.Where(c => c.IsArchived);
        }
        else
        {
            query = query.Where(c => !c.IsArchived);
            if (ActiveSection == NavSection.Unread || SelectedFilterIndex == 1)
            {
                query = query.Where(c => c.UnreadCount > 0);
            }
            else if (SelectedFilterIndex == 2)
            {
                query = query.Where(c => c.IsFavorite);
            }
            else if (SelectedFilterIndex == 3)
            {
                query = query.Where(c => c.IsGroup);
            }
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var needle = NormalizeForSearch(SearchQuery.Trim());
            var digitsNeedle = new string(SearchQuery.Where(char.IsDigit).ToArray());
            query = query.Where(c =>
                NormalizeForSearch(c.Name).Contains(needle, StringComparison.Ordinal) ||
                (!string.IsNullOrEmpty(digitsNeedle) && digitsNeedle.Length >= 3 &&
                 ((c.Phone is not null && new string(c.Phone.Where(char.IsDigit).ToArray()).Contains(digitsNeedle, StringComparison.Ordinal)) ||
                  c.Id.Contains(digitsNeedle, StringComparison.OrdinalIgnoreCase))));
        }

        var ordered = query
            .OrderByDescending(c => c.IsPinned)
            .ThenByDescending(c => c.LastTimestamp)
            .ToList();

        // Fast path: if the exact same ChatItem sequence is already in FilteredChats, avoid Clear() flicker
        if (FilteredChats.Count == ordered.Count)
        {
            bool sameOrder = true;
            for (int i = 0; i < ordered.Count; i++)
            {
                if (!ReferenceEquals(FilteredChats[i], ordered[i]))
                {
                    sameOrder = false;
                    break;
                }
            }
            if (sameOrder)
            {
                UpdateTotalUnread();
                SyncCommunitiesWithChats();
                NotifyGlobalSearchStateChanged();
                return;
            }
        }

        var previousSelected = SelectedChat;
        _isRefreshingChats = true;
        try
        {
            // Diff in-place (Remove / Insert / Move) instead of Clear() so SelectedChat
            // NEVER drops to null and the open conversation NEVER blinks when a chat moves to top!
            var targetSet = new HashSet<ChatItem>(ordered);
            for (int i = FilteredChats.Count - 1; i >= 0; i--)
            {
                if (!targetSet.Contains(FilteredChats[i]))
                {
                    FilteredChats.RemoveAt(i);
                }
            }

            for (int targetIdx = 0; targetIdx < ordered.Count; targetIdx++)
            {
                var item = ordered[targetIdx];
                if (targetIdx < FilteredChats.Count && ReferenceEquals(FilteredChats[targetIdx], item))
                {
                    continue;
                }

                int curIdx = -1;
                for (int j = targetIdx + 1; j < FilteredChats.Count; j++)
                {
                    if (ReferenceEquals(FilteredChats[j], item))
                    {
                        curIdx = j;
                        break;
                    }
                }

                if (curIdx < 0)
                {
                    FilteredChats.Insert(targetIdx, item);
                }
                else
                {
                    FilteredChats.Move(curIdx, targetIdx);
                }
            }

            if (previousSelected is not null && targetSet.Contains(previousSelected))
            {
                if (!ReferenceEquals(SelectedChat, previousSelected))
                {
                    SelectedChat = previousSelected;
                }
            }
            else if (previousSelected is not null && ActiveSection != NavSection.Communities && string.IsNullOrWhiteSpace(SearchQuery))
            {
                SelectedChat = ordered.FirstOrDefault(c => c.Id == previousSelected.Id);
            }
        }
        finally
        {
            _isRefreshingChats = false;
        }

        SyncCommunitiesWithChats();
        NotifyGlobalSearchStateChanged();

        if (!ReferenceEquals(SelectedChat, previousSelected))
        {
            OnPropertyChanged(nameof(SelectedChat));
            OnPropertyChanged(nameof(HasSelectedChat));
            OnPropertyChanged(nameof(SelectedChatAvatarImage));
            OnPropertyChanged(nameof(CanSendMessage));
            OnPropertyChanged(nameof(CanRecordVoice));
            NotifyViewVisibility();
        }
        UpdateTotalUnread();
    }

    private void UpdateTotalUnread()
    {
        TotalUnreadCount = _allChats.Where(c => !c.IsArchived).Sum(c => c.UnreadCount);
    }

    public void ShowError(string message)
    {
        ErrorBannerMessage = Loc.T(message);
        HasError = true;
    }

    private void HandleCallStateEvent(CallStateDto call)
    {
        if (call.Phase is "idle" or "ended" or "missed" or "rejected")
        {
            if (!string.IsNullOrWhiteSpace(call.Reason) && call.Phase == "ended")
            {
                StatusSummary = call.Reason;
            }
            EndLocalCallState();
            return;
        }

        ActiveCallId = call.CallId;
        ActiveCallChatId = call.ChatId;
        ActiveCallPeerName = string.IsNullOrWhiteSpace(call.PeerName) ? call.ChatId : call.PeerName;
        ActiveCallIsVideo = call.IsVideo;
        ActiveCallIsGroup = call.IsGroupCall;
        ActiveCallParticipantCount = (int)call.ParticipantCount;
        ActiveCallParticipantsSummary = BuildCallParticipantsSummary(call.IsGroupCall, call.ParticipantCount, call.Participants);
        OnPropertyChanged(nameof(HasActiveCallParticipantsSummary));
        IsCallMuted = call.Muted;
        IsCallCameraEnabled = call.IsCameraEnabled;

        if (call.IsVideo && call.VideoPort is > 0 && _activeVideoPort != call.VideoPort)
        {
            _activeVideoPort = call.VideoPort;
            _videoCall.CameraEnabled = call.IsCameraEnabled;
            _ = _videoCall.StartAsync(call.VideoPort, isDemo: false);
        }

        if (call.Phase == "active")
        {
            if (!_callConnectedAt.HasValue)
            {
                _callConnectedAt = DateTimeOffset.UtcNow;
                _callTimer?.Start();
            }
        }
        else if (call.Phase == "incoming")
        {
            var msg = call.IsVideo ? "📹 Videollamada entrante de WhatsApp" : "📞 Llamada entrante de WhatsApp";
            _notifications.ShowIncomingMessage(call.ChatId, ActiveCallPeerName, msg, isGroup: false);
        }

        ActiveCallPhase = call.Phase;
    }

    private static string BuildCallParticipantsSummary(bool isGroupCall, uint count, List<string>? names)
    {
        if (!isGroupCall) return string.Empty;
        if (names is { Count: > 0 })
        {
            var top = names.Take(3).ToList();
            var listStr = string.Join(", ", top) + (names.Count > 3 ? $" +{names.Count - 3}" : string.Empty);
            int totalWithMe = names.Count + 1;
            return Loc.IsEnglish ? $"{totalWithMe} in call · {listStr}" : $"{totalWithMe} en llamada · {listStr}";
        }
        return count > 0
            ? (Loc.IsEnglish ? $"{count + 1} in group call" : $"{count + 1} en llamada grupal")
            : Loc.T("Llamada grupal");
    }

    private CallEntryItem MapCallEntry(CallEntryDto dto) => new()
    {
        Id = dto.Id,
        ChatId = dto.ChatId,
        PeerName = string.IsNullOrWhiteSpace(dto.PeerName) ? dto.ChatId : dto.PeerName,
        IsVideo = dto.IsVideo,
        IsIncoming = dto.IsIncoming,
        Outcome = dto.Outcome,
        Timestamp = dto.Timestamp,
        DurationSecs = dto.DurationSecs,
        AvatarPath = ResolveKnownAvatarPath(dto.ChatId)
    };

    private static string ResolveChatDisplayName(ChatDto dto)
    {
        var raw = (dto.Name ?? string.Empty).Trim();
        if (dto.IsGroup)
        {
            return string.IsNullOrWhiteSpace(raw) ? dto.Id : raw;
        }

        // Detect fallback phone-only names ("+34612345678" or raw LID digits)
        bool isPhoneLike = !string.IsNullOrEmpty(raw) &&
            raw.TrimStart('+').Length >= 7 &&
            raw.TrimStart('+').All(c => char.IsDigit(c) || c == ' ' || c == '-');

        if (string.IsNullOrWhiteSpace(raw) || raw == dto.Id || raw.Contains('@') || isPhoneLike)
        {
            var formattedPhone = ChatItem.FormatPhoneFromJidOrNumber(dto.Phone, dto.Id);
            if (!string.IsNullOrEmpty(formattedPhone))
            {
                return formattedPhone;
            }
            if (dto.Id.EndsWith("@lid", StringComparison.OrdinalIgnoreCase))
            {
                return "Contacto";
            }
        }

        return string.IsNullOrWhiteSpace(raw) ? "Contacto" : raw;
    }

    private static ChatItem MapChat(ChatDto dto) => new()
    {
        Id = dto.Id,
        Name = ResolveChatDisplayName(dto),
        Phone = dto.Phone,
        IsGroup = dto.IsGroup,
        LastMessage = dto.LastMessage,
        LastTimestamp = dto.LastTimestamp,
        LastFromMe = dto.LastFromMe,
        LastStatus = dto.LastStatus,
        LastSenderName = dto.LastSenderName,
        UnreadCount = dto.UnreadCount,
        IsPinned = dto.IsPinned,
        IsFavorite = dto.IsFavorite,
        IsArchived = dto.IsArchived,
        IsMuted = dto.IsMuted,
        AvatarPath = dto.AvatarPath,
        DisappearingSecs = dto.DisappearingSecs,
        IsBlocked = dto.IsBlocked
    };

    private static void UpdateChatFields(ChatItem target, ChatDto dto)
    {
        var resolvedName = ResolveChatDisplayName(dto);
        if (!string.IsNullOrWhiteSpace(resolvedName)) target.Name = resolvedName;
        if (!string.IsNullOrWhiteSpace(dto.Phone)) target.Phone = dto.Phone;
        target.IsGroup = dto.IsGroup;
        target.LastMessage = dto.LastMessage;
        target.LastTimestamp = dto.LastTimestamp;
        target.LastFromMe = dto.LastFromMe;
        target.LastStatus = dto.LastStatus;
        target.LastSenderName = dto.LastSenderName;
        target.UnreadCount = dto.UnreadCount;
        target.IsPinned = dto.IsPinned;
        target.IsFavorite = dto.IsFavorite;
        target.IsArchived = dto.IsArchived;
        target.IsMuted = dto.IsMuted;
        target.DisappearingSecs = dto.DisappearingSecs;
        target.IsBlocked = dto.IsBlocked;
        if (!string.IsNullOrWhiteSpace(dto.AvatarPath)) target.AvatarPath = dto.AvatarPath;
    }

    private static StatusStoryItem MapStatus(StatusUpdateDto dto)
    {
        var item = new StatusStoryItem
        {
            Id = dto.Id,
            SenderJid = dto.SenderJid,
            SenderName = string.IsNullOrWhiteSpace(dto.SenderName) ? dto.SenderJid : dto.SenderName,
            FromMe = dto.FromMe,
            Timestamp = dto.Timestamp,
            Kind = dto.Kind,
            Text = dto.Text,
            BackgroundArgb = dto.BackgroundArgb,
            IsViewed = dto.IsViewed
        };
        item.MediaPath = dto.MediaPath;
        return item;
    }

    private const int MaxLiveMessagesInView = 400;

    private void AppendAnimatedMessage(MessageDto dto, bool isGroup)
    {
        var item = MapMessage(dto, isGroup);
        item.AnimateEntrance = true;
        Messages.Add(item);
        while (Messages.Count > MaxLiveMessagesInView)
        {
            Messages[0].ReleaseVisualResources();
            Messages.RemoveAt(0);
        }
    }

    private MessageItem MapMessage(MessageDto dto, bool isGroup, bool allowAutoDownload = true)
    {
        var item = new MessageItem
        {
            Id = dto.Id,
            ChatId = dto.ChatId,
            Sender = dto.Sender,
            SenderName = dto.SenderName,
            FromMe = dto.FromMe,
            Timestamp = dto.Timestamp,
            IsGroupChat = isGroup,
            Text = dto.Text,
            Kind = dto.Kind,
            Status = dto.Status,
            MediaMime = dto.MediaMime,
            MediaFilename = dto.MediaFilename,
            MediaSize = dto.MediaSize,
            MediaDurationSecs = dto.MediaDurationSecs,
            IsEdited = dto.IsEdited,
            IsDeleted = dto.IsDeleted,
            IsViewOnce = dto.IsViewOnce,
            StickerAudioPath = dto.StickerAudioPath,
            IsStarred = dto.IsStarred,
            HasDownloadableMedia = dto.HasDownloadableMedia,
            Latitude = dto.Latitude,
            Longitude = dto.Longitude,
            LocationName = dto.LocationName,
            LocationAddress = dto.LocationAddress,
            LinkTitle = dto.LinkTitle,
            LinkDescription = dto.LinkDescription,
            LinkUrl = dto.LinkUrl,
            LinkThumbPath = dto.LinkThumbPath,
            Quoted = dto.Quoted is null
                ? null
                : new QuotedPreview(dto.Quoted.Id, dto.Quoted.SenderName, dto.Quoted.Text)
        };
        if (isGroup && !dto.FromMe && !string.IsNullOrEmpty(dto.Sender) && _avatarCache.TryGetValue(dto.Sender, out var senderAvatar))
        {
            item.SenderAvatarPath = senderAvatar;
        }
        item.MediaPath = dto.MediaPath;
        item.RefreshLinkThumbImage();
        item.SetPoll(dto.Poll);
        item.SetReactions(dto.Reactions, (s, fm, nm) => ResolveReactionSender(s, fm, nm, dto.ChatId));
        if (item.Quoted is not null)
        {
            item.QuotedThumbImage = TryResolveQuotedThumbnail(item.ChatId, item.Quoted.Id);
        }
        PropagateQuotedThumbnailFrom(item);
        if (_translator is not null && item.CanTranslate)
        {
            var cachedTrans = _translator.TryGetCached(dto.ChatId, dto.Id, dto.Text, ActiveTranslationTargetLang);
            if (cachedTrans is not null)
            {
                item.TranslatedFromLang = cachedTrans.SourceLang;
                item.TranslatedText = cachedTrans.TranslatedText;
            }
            else if (AutoTranslateIncoming && !dto.FromMe && SelectedChat?.Id == dto.ChatId)
            {
                MaybeQueueAutoTranslation(item);
            }
        }
        EnrichMessagePreviewsAsync(item, _chatSwitchCts?.Token ?? CancellationToken.None, allowAutoDownload);
        return item;
    }

    private void EnrichMessagePreviewsAsync(MessageItem item, CancellationToken ct, bool allowAutoDownload = true)
    {
        if (ct.IsCancellationRequested) return;
        var dataDir = IsDemoMode
            ? Path.Combine(Path.GetTempPath(), "ZapWinMockup")
            : _settings.GetActiveAccountDataDir();

        // 1. Real map tile preview for location messages (fetch OSM tile)
        if (item.IsLocationMessage && item.Latitude.HasValue && item.Longitude.HasValue)
        {
            if (IsDemoMode && item.MapImage is not null)
            {
                return;
            }
            var lat = item.Latitude.Value;
            var lng = item.Longitude.Value;
            _ = Task.Run(async () =>
            {
                var map = await _richPreview.FetchLocationMapAsync(lat, lng, dataDir, ct);
                if (map is null || ct.IsCancellationRequested) return;
                RunOnUi(() =>
                {
                    if (ct.IsCancellationRequested || SelectedChat?.Id != item.ChatId) return;
                    item.MapImage = Helpers.ImageCache.GetOrLoad(map.ImagePath, decodePixelWidth: 512, autoPlay: false);
                    // Map preview container is 306x150; compute pixel offset for the red pin marker
                    double left = Math.Clamp(map.PinFracX * 306.0 - 12.0, 6.0, 280.0);
                    double top = Math.Clamp(map.PinFracY * 150.0 - 24.0, 6.0, 118.0);
                    item.MapPinMargin = new Thickness(left, top, 0, 0);
                    item.HasCustomMapPinPosition = true;
                    PropagateQuotedThumbnailFrom(item);
                });
            }, ct);
            return;
        }

        // 2. OpenGraph / YouTube oEmbed link preview (image + title + description) for text messages containing URLs
        if (item.Kind == "text" && (!item.HasLinkThumb || (item.IsYouTubeLink && (string.IsNullOrWhiteSpace(item.LinkTitle) || item.LinkTitle.Contains("Before you continue", StringComparison.OrdinalIgnoreCase)))))
        {
            var url = !string.IsNullOrWhiteSpace(item.LinkUrl)
                ? item.LinkUrl
                : RichPreviewService.ExtractFirstUrl(item.Text);
            if (!string.IsNullOrWhiteSpace(url))
            {
                _ = Task.Run(async () =>
                {
                    var preview = await _richPreview.FetchLinkPreviewAsync(url, dataDir, ct);
                    if (preview is null || ct.IsCancellationRequested) return;
                    RunOnUi(() =>
                    {
                        if (ct.IsCancellationRequested || SelectedChat?.Id != item.ChatId) return;
                        if (string.IsNullOrWhiteSpace(item.LinkUrl)) item.LinkUrl = preview.Url;
                        if (string.IsNullOrWhiteSpace(item.LinkTitle) || item.LinkTitle.Contains("Before you continue", StringComparison.OrdinalIgnoreCase))
                        {
                            item.LinkTitle = preview.Title;
                        }
                        if (string.IsNullOrWhiteSpace(item.LinkDescription)) item.LinkDescription = preview.Description;
                        if (string.IsNullOrWhiteSpace(item.LinkThumbPath) && !string.IsNullOrWhiteSpace(preview.ThumbPath))
                        {
                            item.LinkThumbPath = preview.ThumbPath;
                        }
                    });
                }, ct);
            }
        }

        // 3. PDF first-page preview (and video thumbnail) for chat bubbles & shared media
        EnsureDocumentPreviewAsync(item, ct, includeGenericDocs: false, allowAutoDownload: true);
    }

    private void EnsureDocumentPreviewAsync(MessageItem item, CancellationToken ct, bool includeGenericDocs, bool allowAutoDownload)
    {
        if (ct.IsCancellationRequested) return;
        bool wantsPreview = item.IsPdfDocument || item.IsVideoMedia || (includeGenericDocs && item.Kind == "document");
        if (!wantsPreview) return;

        // Silently auto-download only recent, moderate-size PDFs in active chat bubbles (never old archived files in Info)
        long ageSecs = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - item.Timestamp;
        if (allowAutoDownload && item.IsPdfDocument && item.NeedsMediaDownload && AutoDownloadMedia && !IsDemoMode &&
            ageSecs is >= -300 and <= 14 * 86400 &&
            (item.MediaSize is null or <= 6 * 1024 * 1024) &&
            _autoDownloadRequestedIds.Add(item.Id))
        {
            _ = _core.DownloadMediaAsync(item.ChatId, item.Id, silent: true);
            return;
        }

        if (!item.HasLocalMedia || item.DocumentPreviewImage is not null) return;
        var path = item.MediaPath;
        if (string.IsNullOrWhiteSpace(path)) return;
        bool isPdf = item.IsPdfDocument;
        bool isVideo = item.IsVideoMedia;

        _ = Task.Run(async () =>
        {
            var res = await FilePreviewService.GetOrCreatePreviewAsync(path, isPdf, isVideo);
            if (res is null || ct.IsCancellationRequested) return;
            RunOnUi(() =>
            {
                if (ct.IsCancellationRequested) return;
                if (res.PageCount > 0) item.PdfPageCount = res.PageCount;
                if (!string.IsNullOrWhiteSpace(res.ImagePath))
                {
                    item.DocumentPreviewImage = Helpers.ImageCache.GetOrLoad(res.ImagePath, decodePixelWidth: 480, autoPlay: false);
                    PropagateQuotedThumbnailFrom(item);
                }
            });
        }, ct);
    }

    private static string ShortHashHex(string input)
    {
        Span<byte> digest = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input), digest);
        return Convert.ToHexStringLower(digest[..8]);
    }

    private ImageSource? TryResolveQuotedThumbnail(string chatId, string quotedId)
    {
        if (string.IsNullOrEmpty(quotedId)) return null;
        var inMemory = Messages.FirstOrDefault(m => string.Equals(m.Id, quotedId, StringComparison.Ordinal));
        if (inMemory?.BestQuoteThumbnail is not null)
        {
            return inMemory.BestQuoteThumbnail;
        }

        var dataDir = IsDemoMode
            ? Path.Combine(Path.GetTempPath(), "ZapWinMockup")
            : _settings.GetActiveAccountDataDir();
        var mediaDir = Path.Combine(dataDir, "media", ShortHashHex(chatId));
        if (!Directory.Exists(mediaDir)) return null;

        var cleanId = new string(quotedId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-').ToArray());
        if (string.IsNullOrEmpty(cleanId)) return null;

        ReadOnlySpan<string> suffixes = ["_thumb.jpg", ".jpg", ".jpeg", ".png", ".webp"];
        foreach (var suffix in suffixes)
        {
            var candidate = Path.Combine(mediaDir, cleanId + suffix);
            if (File.Exists(candidate))
            {
                return Helpers.ImageCache.GetOrLoad(candidate, decodePixelWidth: 96, autoPlay: false);
            }
        }
        return null;
    }

    private void PropagateQuotedThumbnailFrom(MessageItem source)
    {
        var thumb = source.BestQuoteThumbnail;
        if (thumb is null) return;
        foreach (var msg in Messages)
        {
            if (msg.Quoted is not null &&
                msg.QuotedThumbImage is null &&
                string.Equals(msg.Quoted.Id, source.Id, StringComparison.Ordinal))
            {
                msg.QuotedThumbImage = thumb;
            }
        }
    }

    private void ApplyChatInfo(ChatInfoDto info, bool isGroup)
    {
        if (!string.IsNullOrWhiteSpace(info.About))
        {
            SelectedChatAbout = info.About;
        }
        if (info.IsBusiness)
        {
            SelectedChatBusinessBadge = !string.IsNullOrWhiteSpace(info.VerifiedName)
                ? $"Cuenta de empresa verificada · {info.VerifiedName}"
                : "Cuenta de empresa";
        }

        SelectedChatStatsText = info.MediaCount > 0
            ? $"{info.MessageCount:N0} mensajes guardados · {info.MediaCount:N0} archivos ({FormatBytesDetailed(info.MediaBytes)})"
            : $"{info.MessageCount:N0} mensajes guardados";

        if (isGroup)
        {
            bool adminChanged = IsSelectedChatMeAdmin != info.IsMeAdmin;
            IsSelectedChatMeAdmin = info.IsMeAdmin;
            _isSyncingGroupPermissions = true;
            IsSelectedGroupLocked = info.IsLocked;
            IsSelectedGroupAnnouncement = info.IsAnnouncement;
            _isSyncingGroupPermissions = false;
            if (adminChanged && SelectedGroupMembers.Count > 0)
            {
                RefreshGroupMembersAdminFlags();
            }
            var metaParts = new List<string>();
            if (info.CreationTime is > 0)
            {
                var created = DateTimeOffset.FromUnixTimeSeconds(info.CreationTime.Value).ToLocalTime();
                metaParts.Add($"Creado el {created:dd/MM/yyyy}");
            }
            if (info.IsAnnouncement) metaParts.Add(Loc.T("Solo admins envían mensajes"));
            if (info.IsLocked) metaParts.Add(Loc.T("Solo admins editan info"));
            SelectedGroupMetaText = metaParts.Count > 0 ? string.Join(" · ", metaParts) : string.Empty;
        }

        InfoMediaPhotos.Clear();
        foreach (var dto in info.SharedMedia)
        {
            var mapped = MapMessage(dto, isGroup, allowAutoDownload: false);
            InfoMediaPhotos.Add(mapped);
            EnsureDocumentPreviewAsync(mapped, _chatSwitchCts?.Token ?? CancellationToken.None, includeGenericDocs: false, allowAutoDownload: false);
        }

        InfoMediaDocs.Clear();
        foreach (var dto in info.SharedDocs)
        {
            var mapped = MapMessage(dto, isGroup, allowAutoDownload: false);
            InfoMediaDocs.Add(mapped);
            EnsureDocumentPreviewAsync(mapped, _chatSwitchCts?.Token ?? CancellationToken.None, includeGenericDocs: true, allowAutoDownload: false);
        }

        InfoMediaLinks.Clear();
        foreach (var dto in info.SharedLinks)
        {
            var url = !string.IsNullOrWhiteSpace(dto.LinkUrl) ? dto.LinkUrl : ExtractFirstUrl(dto.Text);
            if (string.IsNullOrWhiteSpace(url)) continue;
            var dt = dto.Timestamp > 0
                ? DateTimeOffset.FromUnixTimeSeconds(dto.Timestamp).ToLocalTime().ToString("dd/MM/yy HH:mm")
                : string.Empty;
            InfoMediaLinks.Add(new SharedLinkItem
            {
                Title = !string.IsNullOrWhiteSpace(dto.LinkTitle) ? dto.LinkTitle : url,
                Url = url,
                Subtitle = string.IsNullOrEmpty(dt) ? dto.SenderName : $"{dto.SenderName} · {dt}"
            });
        }

        CommonGroups.Clear();
        foreach (var g in info.CommonGroups)
        {
            CommonGroups.Add(MapChat(g));
        }

        NotifyInfoPaneProperties();
    }

    private static string? ExtractFirstUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var token in text.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = token.Trim('(', ')', '[', ']', '<', '>', ',', '.', ';', '"', '\'');
            if (clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return clean;
            }
            if (clean.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && clean.Length > 6)
            {
                return "https://" + clean;
            }
        }
        return null;
    }

    private void ApplyStorageStats(StorageStatsDto stats)
    {
        IsMeasuringStorage = false;
        IsClearingStorage = false;
        if (!string.IsNullOrWhiteSpace(stats.ArchiveDbPath)) ArchiveDbPathDisplay = stats.ArchiveDbPath;
        if (!string.IsNullOrWhiteSpace(stats.DownloadsDir)) DownloadFolderPath = stats.DownloadsDir;

        StorageTotalSummary = $"Espacio total ocupado: {FormatBytesDetailed(stats.TotalBytes)}";
        StorageMediaSummary = $"Caché multimedia: {FormatBytesDetailed(stats.TotalMediaBytes)} · Archivo y sesión: {FormatBytesDetailed(stats.ArchiveBytes + stats.SessionBytes)}";
        CanClearMediaCache = stats.TotalMediaBytes > 0 && !IsClearingStorage;

        double denom = Math.Max(1.0, stats.TotalBytes);
        StorageCategories.Clear();
        StorageCategories.Add(new StorageCategoryItem
        {
            Label = "Imágenes",
            Detail = $"{stats.ImageCount:N0} archivos · {FormatBytesDetailed(stats.ImageBytes)}",
            RatioPercent = Math.Round(stats.ImageBytes * 100.0 / denom, 1),
            IconGlyph = "\uEB9F"
        });
        StorageCategories.Add(new StorageCategoryItem
        {
            Label = "Vídeos y GIFs",
            Detail = $"{stats.VideoCount:N0} archivos · {FormatBytesDetailed(stats.VideoBytes)}",
            RatioPercent = Math.Round(stats.VideoBytes * 100.0 / denom, 1),
            IconGlyph = "\uE714"
        });
        StorageCategories.Add(new StorageCategoryItem
        {
            Label = "Stickers",
            Detail = $"{stats.StickerCount:N0} archivos · {FormatBytesDetailed(stats.StickerBytes)}",
            RatioPercent = Math.Round(stats.StickerBytes * 100.0 / denom, 1),
            IconGlyph = "\uF4AA"
        });
        StorageCategories.Add(new StorageCategoryItem
        {
            Label = "Audios y notas de voz",
            Detail = $"{stats.AudioCount:N0} archivos · {FormatBytesDetailed(stats.AudioBytes)}",
            RatioPercent = Math.Round(stats.AudioBytes * 100.0 / denom, 1),
            IconGlyph = "\uE720"
        });
        StorageCategories.Add(new StorageCategoryItem
        {
            Label = "Documentos",
            Detail = $"{stats.DocumentCount:N0} archivos · {FormatBytesDetailed(stats.DocumentBytes)}",
            RatioPercent = Math.Round(stats.DocumentBytes * 100.0 / denom, 1),
            IconGlyph = "\uE8A5"
        });
        if (stats.OtherCount > 0 || stats.OtherBytes > 0)
        {
            StorageCategories.Add(new StorageCategoryItem
            {
                Label = "Otros y avatares",
                Detail = $"{stats.OtherCount:N0} archivos · {FormatBytesDetailed(stats.OtherBytes)}",
                RatioPercent = Math.Round(stats.OtherBytes * 100.0 / denom, 1),
                IconGlyph = "\uE8B7"
            });
        }
        var dbBytes = stats.ArchiveBytes + stats.SessionBytes;
        StorageCategories.Add(new StorageCategoryItem
        {
            Label = "Base de datos de mensajes y sesión",
            Detail = FormatBytesDetailed(dbBytes),
            RatioPercent = Math.Round(dbBytes * 100.0 / denom, 1),
            IconGlyph = "\uE74E"
        });
        HasStorageCategories = StorageCategories.Count > 0;
    }

    private void ApplyAccountPrivacy(CoreEventEnvelope ev)
    {
        _isSyncingAccountPrivacy = true;
        try
        {
            PrivacyLastIndex = StandardPrivacyToIndex(ev.PrivacyLast);
            PrivacyOnlineIndex = string.Equals(ev.PrivacyOnline, "match_last_seen", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            PrivacyProfileIndex = StandardPrivacyToIndex(ev.PrivacyProfile);
            PrivacyStatusIndex = StandardPrivacyToIndex(ev.Status);
            PrivacyGroupAddIndex = StandardPrivacyToIndex(ev.PrivacyGroupAdd);
            PrivacyReadReceiptsOn = !string.Equals(ev.PrivacyReadReceipts, "none", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(ev.MeAbout))
            {
                MeAbout = ev.MeAbout;
                if (string.IsNullOrWhiteSpace(MyProfileAboutEdit) || ActiveSection != NavSection.Settings)
                {
                    MyProfileAboutEdit = ev.MeAbout;
                }
            }
            IsAccountPrivacyLoaded = true;
            AccountPrivacyNote = Loc.T("Sincronizado en tiempo real con tu cuenta de WhatsApp.");
            OnPropertyChanged(nameof(CanEditAccountPrivacy));
        }
        finally
        {
            _isSyncingAccountPrivacy = false;
        }
    }

    public List<(string FilePath, string EntryName)> GetExportableMediaPaths()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<(string, string)>();
        foreach (var msg in Messages)
        {
            if (string.IsNullOrWhiteSpace(msg.MediaPath) || !File.Exists(msg.MediaPath)) continue;
            if (!seen.Add(msg.MediaPath)) continue;
            var fileName = !string.IsNullOrWhiteSpace(msg.MediaFilename)
                ? msg.MediaFilename
                : Path.GetFileName(msg.MediaPath);
            list.Add((msg.MediaPath, fileName));
        }
        return list;
    }

    private void RunOnUi(Action action)
    {
        void SafeInvoke()
        {
            try { action(); }
            catch (Exception ex) { App.LogCrash("RunOnUi", ex); }
        }

        if (_dispatcher is null) { SafeInvoke(); return; }
        _dispatcher.TryEnqueue(SafeInvoke);
    }

    private void RunOnUi(Func<Task> asyncAction)
    {
        async void SafeInvokeAsync()
        {
            try { await asyncAction(); }
            catch (Exception ex) { App.LogCrash("RunOnUiAsync", ex); }
        }

        if (_dispatcher is null) { SafeInvokeAsync(); return; }
        _dispatcher.TryEnqueue(SafeInvokeAsync);
    }

    private static string DraftsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZapWin",
        "drafts.json");

    private void LoadDraftsFromDisk()
    {
        try
        {
            var path = DraftsFilePath;
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (parsed is null) return;
            foreach (var kv in parsed)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    _chatDrafts[kv.Key] = kv.Value;
                }
            }
        }
        catch
        {
        }
    }

    private void SaveDraftsToDisk()
    {
        try
        {
            var path = DraftsFilePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var snapshot = new Dictionary<string, string>(_chatDrafts);
            var json = System.Text.Json.JsonSerializer.Serialize(snapshot);
            File.WriteAllText(path, json);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _chatSwitchCts?.Cancel(); _chatSwitchCts?.Dispose(); } catch { }
        _chatSwitchCts = null;
        _callTimer?.Stop();
        _typingTimer?.Stop();
        _core.EventReceived -= OnCoreEventReceived;
        _core.CoreError -= OnCoreError;
        _notifications.ChatNotificationActivated -= OnNotificationActivated;
        _notifications.QuickReplySubmitted -= OnNotificationQuickReplySubmitted;
        _notifications.MarkReadRequested -= OnNotificationMarkReadRequested;
        _notifications.PlayAudioRequested -= OnNotificationPlayAudioRequested;
        _audio.PlaybackStateChanged -= OnAudioPlaybackChanged;
        try { _translator?.Dispose(); } catch { }
        _videoCall.Dispose();
        _recorder.Dispose();
        _audio.Dispose();
        _tray.Dispose();
        _notifications.Unregister();
        _core.Dispose();
    }
}
