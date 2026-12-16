using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ZapWin.Models;

namespace ZapWin.Services;

public sealed class CoreBridgeService : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Process? _process;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public event Action<CoreEventEnvelope>? EventReceived;
    public event Action<string>? CoreError;

    public bool IsRunning => _process is { HasExited: false };

    public string? FindCoreExecutable()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "zapwin-core.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "zapwin-core", "target", "release", "zapwin-core.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "zapwin-core", "target", "release", "zapwin-core.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "zapwin-core", "target", "debug", "zapwin-core.exe"))
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<bool> StartAsync(string? accountDataDir = null, string? proxyUrl = null)
    {
        Stop();

        var exePath = FindCoreExecutable();
        if (exePath is null)
        {
            CoreError?.Invoke("No se encontró zapwin-core.exe. Compila zapwin-core o usa el Modo Demo.");
            return false;
        }

        _cts = new CancellationTokenSource();
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            psi.ArgumentList.Add("--proxy");
            psi.ArgumentList.Add(proxyUrl.Trim());
        }

        var dataDir = string.IsNullOrWhiteSpace(accountDataDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZapWin", "accounts", "default")
            : accountDataDir;
        Directory.CreateDirectory(dataDir);
        psi.Environment["ZAPWIN_DATA_DIR"] = dataDir;

        try
        {
            _process = Process.Start(psi);
            if (_process is null)
            {
                CoreError?.Invoke("No se pudo iniciar zapwin-core.exe.");
                return false;
            }
        }
        catch (Exception ex)
        {
            CoreError?.Invoke($"Error iniciando zapwin-core: {ex.Message}");
            return false;
        }

        _ = Task.Run(() => ReadStdoutLoopAsync(_process, _cts.Token));
        _ = Task.Run(() => ReadStderrLoopAsync(_process, _cts.Token));

        await SendCommandAsync(new { type = "start" });
        return true;
    }

    public Task PairWithPhoneAsync(string phone) =>
        SendCommandAsync(new { type = "pair_with_phone", phone });

    public Task LoadMessagesAsync(string chatId, int limit = 120, long? beforeTimestamp = null) =>
        SendCommandAsync(new { type = "load_messages", chat_id = chatId, limit, before_timestamp = beforeTimestamp });

    public Task StartCallAsync(string chatId, bool isVideo = false) =>
        SendCommandAsync(new { type = "start_call", chat_id = chatId, video = isVideo });

    public Task AcceptCallAsync(string callId, bool isVideo = false) =>
        SendCommandAsync(new { type = "accept_call", call_id = callId, video = isVideo });

    public Task RejectCallAsync(string callId) =>
        SendCommandAsync(new { type = "reject_call", call_id = callId });

    public Task HangupCallAsync(string callId) =>
        SendCommandAsync(new { type = "hangup_call" });

    public Task SetCallMutedAsync(string callId, bool muted) =>
        SendCommandAsync(new { type = "set_call_muted", muted });

    public Task SetCallVideoEnabledAsync(bool enabled) =>
        SendCommandAsync(new { type = "set_call_video_enabled", enabled });

    public Task ListCallsAsync() =>
        SendCommandAsync(new { type = "list_calls" });

    public Task ListCommunitiesAsync() =>
        SendCommandAsync(new { type = "list_communities" });

    public Task JoinSubgroupAsync(string communityId, string subgroupId, string? name = null) =>
        SendCommandAsync(new { type = "join_subgroup", community_id = communityId, subgroup_id = subgroupId, name });

    public Task OpenSubgroupAsync(string chatId, string? name = null) =>
        SendCommandAsync(new { type = "open_subgroup", chat_id = chatId, name });

    public Task ListChannelsAsync() =>
        SendCommandAsync(new { type = "list_channels" });

    public Task LoadChannelMessagesAsync(string channelId) =>
        SendCommandAsync(new { type = "load_channel_messages", channel_id = channelId });

    public Task ToggleStarAsync(string chatId, string messageId, bool starred) =>
        SendCommandAsync(new { type = "toggle_star", chat_id = chatId, message_id = messageId });

    public Task PinMessageAsync(string chatId, string messageId, bool pin, int durationSeconds = 7 * 86400) =>
        SendCommandAsync(new { type = "pin_message", chat_id = chatId, message_id = messageId, pin, duration_seconds = durationSeconds });

    public Task ListStarredAsync() =>
        SendCommandAsync(new { type = "list_starred" });

    public Task ForwardMessageAsync(string fromChatId, string messageId, string toChatId) =>
        SendCommandAsync(new { type = "forward_message", from_chat_id = fromChatId, message_id = messageId, to_chat_id = toChatId });

    public Task ClearChatAsync(string chatId) =>
        SendCommandAsync(new { type = "clear_chat", chat_id = chatId });

    public Task SetDisappearingAsync(string chatId, uint seconds) =>
        SendCommandAsync(new { type = "set_disappearing", chat_id = chatId, seconds });

    public Task SetBlockedAsync(string chatId, bool blocked) =>
        SendCommandAsync(new { type = "set_blocked", chat_id = chatId, blocked });

    public Task SendTextAsync(string chatId, string text, QuotedPreview? replyTo = null, IReadOnlyList<string>? mentionedJids = null) =>
        SendCommandAsync(new
        {
            type = "send_text",
            chat_id = chatId,
            text,
            reply_to_id = replyTo?.Id,
            reply_to_sender = replyTo?.SenderName,
            reply_to_text = replyTo?.Text,
            mentioned_jids = mentionedJids is { Count: > 0 } ? mentionedJids : Array.Empty<string>()
        });

    public Task SendImageAsync(string chatId, string path, string? caption = null, QuotedPreview? replyTo = null, bool viewOnce = false) =>
        SendCommandAsync(new
        {
            type = "send_image",
            chat_id = chatId,
            path,
            caption,
            reply_to_id = replyTo?.Id,
            reply_to_sender = replyTo?.SenderName,
            reply_to_text = replyTo?.Text,
            view_once = viewOnce
        });

    public Task SendVideoAsync(
        string chatId,
        string path,
        string? caption = null,
        uint? durationSecs = null,
        QuotedPreview? replyTo = null,
        bool viewOnce = false,
        bool gifPlayback = false) =>
        SendCommandAsync(new
        {
            type = "send_video",
            chat_id = chatId,
            path,
            caption,
            duration_secs = durationSecs,
            reply_to_id = replyTo?.Id,
            reply_to_sender = replyTo?.SenderName,
            reply_to_text = replyTo?.Text,
            view_once = viewOnce,
            gif_playback = gifPlayback
        });

    public Task SendDocumentAsync(string chatId, string path, string? caption = null, QuotedPreview? replyTo = null, bool viewOnce = false) =>
        SendCommandAsync(new
        {
            type = "send_document",
            chat_id = chatId,
            path,
            caption,
            reply_to_id = replyTo?.Id,
            reply_to_sender = replyTo?.SenderName,
            reply_to_text = replyTo?.Text,
            view_once = viewOnce
        });

    public Task SendVoiceAsync(string chatId, string path, uint durationSecs, bool viewOnce = false, QuotedPreview? replyTo = null) =>
        SendCommandAsync(new
        {
            type = "send_voice",
            chat_id = chatId,
            path,
            duration_secs = durationSecs,
            reply_to_id = replyTo?.Id,
            reply_to_sender = replyTo?.SenderName,
            reply_to_text = replyTo?.Text,
            view_once = viewOnce
        });

    public Task SendStickerAsync(
        string chatId,
        string path,
        string? audioPath = null,
        string? packName = null,
        string? publisher = null,
        bool cropSquare = false,
        QuotedPreview? replyTo = null) =>
        SendCommandAsync(new
        {
            type = "send_sticker",
            chat_id = chatId,
            path,
            audio_path = audioPath,
            pack_name = packName,
            publisher,
            crop_square = cropSquare,
            reply_to_id = replyTo?.Id,
            reply_to_sender = replyTo?.SenderName,
            reply_to_text = replyTo?.Text
        });

    public Task SendVideoStickerAsync(
        string chatId,
        string videoPath,
        double startSecs = 0.0,
        double durationSecs = 5.0,
        bool includeAudio = true,
        bool cropSquare = false,
        string? packName = null,
        string? publisher = null,
        QuotedPreview? replyTo = null) =>
        SendCommandAsync(new
        {
            type = "send_video_sticker",
            chat_id = chatId,
            video_path = videoPath,
            start_secs = startSecs,
            duration_secs = durationSecs,
            include_audio = includeAudio,
            crop_square = cropSquare,
            pack_name = packName,
            publisher,
            reply_to_id = replyTo?.Id,
            reply_to_sender = replyTo?.SenderName,
            reply_to_text = replyTo?.Text
        });

    public Task SendGifAsync(string chatId, string path, string? caption = null, QuotedPreview? replyTo = null) =>
        SendCommandAsync(new
        {
            type = "send_gif",
            chat_id = chatId,
            path,
            caption,
            reply_to_id = replyTo?.Id,
            reply_to_sender = replyTo?.SenderName,
            reply_to_text = replyTo?.Text
        });

    public Task SendLocationAsync(string chatId, double latitude, double longitude, string? name = null, string? address = null, QuotedPreview? replyTo = null) =>
        SendCommandAsync(new
        {
            type = "send_location",
            chat_id = chatId,
            latitude,
            longitude,
            name,
            address,
            reply_to_id = replyTo?.Id,
            reply_to_sender = replyTo?.SenderName,
            reply_to_text = replyTo?.Text
        });

    public Task ListStickersAsync() =>
        SendCommandAsync(new { type = "list_stickers" });

    public Task SaveStickerAsync(string path, string? audioPath = null) =>
        SendCommandAsync(new { type = "save_sticker", path, audio_path = audioPath });

    public Task ToggleFavoriteStickerAsync(string id, bool isFavorite) =>
        SendCommandAsync(new { type = "toggle_favorite_sticker", id, is_favorite = isFavorite });

    public Task RemoveStickerAsync(string id) =>
        SendCommandAsync(new { type = "remove_sticker", id });

    public Task ListStatusesAsync() =>
        SendCommandAsync(new { type = "list_statuses" });

    public Task MarkStatusViewedAsync(string statusId) =>
        SendCommandAsync(new { type = "mark_status_viewed", status_id = statusId });

    public Task PostTextStatusAsync(string text, uint backgroundArgb) =>
        SendCommandAsync(new { type = "post_text_status", text, background_argb = backgroundArgb });

    public Task PostImageStatusAsync(string path, string? caption = null) =>
        SendCommandAsync(new { type = "post_image_status", path, caption });

    public Task SendPollAsync(string chatId, string question, IReadOnlyList<string> options, bool allowMultiple) =>
        SendCommandAsync(new
        {
            type = "send_poll",
            chat_id = chatId,
            question,
            options,
            allow_multiple = allowMultiple
        });

    public Task VotePollAsync(string chatId, string messageId, int optionIndex) =>
        SendCommandAsync(new
        {
            type = "vote_poll",
            chat_id = chatId,
            message_id = messageId,
            option_index = optionIndex
        });

    public Task DownloadMediaAsync(string chatId, string messageId, bool silent = false) =>
        SendCommandAsync(new { type = "download_media", chat_id = chatId, message_id = messageId, silent });

    public Task FetchAvatarAsync(string chatId) =>
        SendCommandAsync(new { type = "fetch_avatar", chat_id = chatId });

    public Task ReactAsync(string chatId, string messageId, string emoji) =>
        SendCommandAsync(new { type = "react", chat_id = chatId, message_id = messageId, emoji });

    public Task EditMessageAsync(string chatId, string messageId, string newText) =>
        SendCommandAsync(new { type = "edit_message", chat_id = chatId, message_id = messageId, new_text = newText });

    public Task DeleteMessageAsync(string chatId, string messageId, bool forEveryone) =>
        SendCommandAsync(new { type = "delete_message", chat_id = chatId, message_id = messageId, for_everyone = forEveryone });

    public Task MarkReadAsync(string chatId) =>
        SendCommandAsync(new { type = "mark_read", chat_id = chatId });

    public Task MarkUnreadAsync(string chatId) =>
        SendCommandAsync(new { type = "mark_unread", chat_id = chatId });

    public Task SetActiveChatAsync(string? chatId, bool foreground) =>
        SendCommandAsync(new { type = "set_active_chat", chat_id = chatId, foreground });

    public Task SetPinnedAsync(string chatId, bool pinned) =>
        SendCommandAsync(new { type = "set_pinned", chat_id = chatId, pinned });

    public Task SetArchivedAsync(string chatId, bool archived) =>
        SendCommandAsync(new { type = "set_archived", chat_id = chatId, archived });

    public Task SetMutedAsync(string chatId, bool muted) =>
        SendCommandAsync(new { type = "set_muted", chat_id = chatId, muted });

    public Task SendTypingAsync(string chatId, string activity) =>
        SendCommandAsync(new { type = "send_typing", chat_id = chatId, activity });

    public Task SubscribePresenceAsync(string chatId) =>
        SendCommandAsync(new { type = "subscribe_presence", chat_id = chatId });

    public Task ListContactsAsync() =>
        SendCommandAsync(new { type = "list_contacts" });

    public Task StartDirectChatAsync(string phoneOrJid) =>
        SendCommandAsync(new { type = "start_direct_chat", phone_or_jid = phoneOrJid });

    public Task CreateGroupAsync(string name, IReadOnlyList<string> participants) =>
        SendCommandAsync(new { type = "create_group", name, participants });

    public Task FetchGroupInfoAsync(string chatId) =>
        SendCommandAsync(new { type = "fetch_group_info", chat_id = chatId });

    public Task FetchChatInfoAsync(string chatId) =>
        SendCommandAsync(new { type = "fetch_chat_info", chat_id = chatId });

    public Task GetGroupInviteLinkAsync(string chatId, bool reset = false) =>
        SendCommandAsync(new { type = "get_group_invite_link", chat_id = chatId, reset });

    public Task LeaveGroupAsync(string chatId) =>
        SendCommandAsync(new { type = "leave_group", chat_id = chatId });

    public Task UpdatePreferencesAsync(
        string? downloadFolder,
        bool autoDownload,
        bool sendReadReceipts,
        bool sendTyping,
        bool keepChatsArchived) =>
        SendCommandAsync(new
        {
            type = "update_preferences",
            download_folder = string.IsNullOrWhiteSpace(downloadFolder) ? null : downloadFolder,
            auto_download = autoDownload,
            send_read_receipts = sendReadReceipts,
            send_typing = sendTyping,
            keep_chats_archived = keepChatsArchived
        });

    public Task GetStorageStatsAsync() =>
        SendCommandAsync(new { type = "get_storage_stats" });

    public Task ClearMediaCacheAsync() =>
        SendCommandAsync(new { type = "clear_media_cache" });

    public Task FetchAccountPrivacyAsync() =>
        SendCommandAsync(new { type = "fetch_account_privacy" });

    public Task SetAccountPrivacyAsync(string category, string value) =>
        SendCommandAsync(new { type = "set_account_privacy", category, value });

    public Task GetMessageReceiptsAsync(string chatId, string messageId) =>
        SendCommandAsync(new { type = "get_message_receipts", chat_id = chatId, message_id = messageId });

    public Task SearchMessagesAsync(string query, string? chatId = null) =>
        SendCommandAsync(new { type = "search_messages", query, chat_id = chatId });

    public Task JoinCallLinkAsync(string linkOrToken, bool isVideo = false) =>
        SendCommandAsync(new { type = "join_call_link", link_or_token = linkOrToken, video = isVideo });

    public Task ListAudioDevicesAsync() =>
        SendCommandAsync(new { type = "list_audio_devices" });

    public Task SetPreferredAudioDevicesAsync(string? microphone, string? speaker) =>
        SendCommandAsync(new
        {
            type = "set_preferred_audio_devices",
            microphone = string.IsNullOrWhiteSpace(microphone) ? null : microphone,
            speaker = string.IsNullOrWhiteSpace(speaker) ? null : speaker
        });

    public Task SetWindowOnlineAsync(bool online) =>
        SendCommandAsync(new { type = "set_window_online", online });

    public Task MarkPlayedAsync(string chatId, string messageId) =>
        SendCommandAsync(new { type = "mark_played", chat_id = chatId, message_id = messageId });

    public Task DeleteChatAsync(string chatId) =>
        SendCommandAsync(new { type = "delete_chat", chat_id = chatId });

    public Task FetchOlderMessagesAsync(string chatId) =>
        SendCommandAsync(new { type = "fetch_older_messages", chat_id = chatId });

    public Task SetFavoriteChatAsync(string chatId, bool favorite) =>
        SendCommandAsync(new { type = "set_favorite_chat", chat_id = chatId, favorite });

    public Task UpdateMyProfileAsync(string? name = null, string? about = null, string? picturePath = null) =>
        SendCommandAsync(new
        {
            type = "update_my_profile",
            name,
            about,
            picture_path = picturePath
        });

    public Task SetGroupNameAsync(string chatId, string name) =>
        SendCommandAsync(new { type = "set_group_name", chat_id = chatId, name });

    public Task SetGroupDescriptionAsync(string chatId, string description) =>
        SendCommandAsync(new { type = "set_group_description", chat_id = chatId, description });

    public Task SetGroupPictureAsync(string chatId, string? path) =>
        SendCommandAsync(new { type = "set_group_picture", chat_id = chatId, path });

    public Task AddGroupMembersAsync(string chatId, IReadOnlyList<string> members) =>
        SendCommandAsync(new { type = "add_group_members", chat_id = chatId, members });

    public Task ChangeGroupMemberAsync(string chatId, string memberJid, string action) =>
        SendCommandAsync(new { type = "change_group_member", chat_id = chatId, member_jid = memberJid, action });

    public Task SetGroupPermissionAsync(string chatId, string permission, bool adminsOnly) =>
        SendCommandAsync(new { type = "set_group_permission", chat_id = chatId, permission, admins_only = adminsOnly });

    public Task SaveContactAsync(string phoneOrJid, string fullName, string? firstName = null) =>
        SendCommandAsync(new { type = "save_contact", phone_or_jid = phoneOrJid, full_name = fullName, first_name = firstName });

    public Task SetProxyAsync(string? proxyUrl) =>
        SendCommandAsync(new { type = "set_proxy", proxy_url = proxyUrl ?? string.Empty });

    public Task ImportStickerPackAsync(string source) =>
        SendCommandAsync(new { type = "import_sticker_pack", source });

    public Task ExportChatAsync(string chatId, string outputPath, bool includeMedia) =>
        SendCommandAsync(new { type = "export_chat", chat_id = chatId, output_path = outputPath, include_media = includeMedia });

    public Task ReconnectAsync() => SendCommandAsync(new { type = "reconnect" });
    public Task RelinkAsync() => SendCommandAsync(new { type = "relink" });
    public Task LogoutAsync() => SendCommandAsync(new { type = "logout" });

    private async Task SendCommandAsync(object payload)
    {
        if (_process is null || _process.HasExited) return;

        var json = JsonSerializer.Serialize(payload);
        await _writeLock.WaitAsync();
        try
        {
            if (_process is { HasExited: false })
            {
                await _process.StandardInput.WriteLineAsync(json);
                await _process.StandardInput.FlushAsync();
            }
        }
        catch (Exception ex)
        {
            CoreError?.Invoke($"Error enviando comando al motor Rust: {ex.Message}");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(Process proc, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !proc.HasExited)
            {
                var line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    if (line.Contains("\"type\":\"error\"", StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(line);
                        var errMsg = doc.RootElement.TryGetProperty("message", out var mProp)
                            ? mProp.GetString() ?? "Error desconocido"
                            : "Error desconocido";
                        CoreError?.Invoke(errMsg);
                        continue;
                    }

                    if (line.Contains("\"type\":\"notice\"", StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(line);
                        var noticeMsg = doc.RootElement.TryGetProperty("message", out var nProp)
                            ? nProp.GetString() ?? string.Empty
                            : string.Empty;
                        if (!string.IsNullOrWhiteSpace(noticeMsg))
                        {
                            EventReceived?.Invoke(new CoreEventEnvelope
                            {
                                Type = "notice",
                                NoticeText = noticeMsg
                            });
                        }
                        continue;
                    }

                    if (line.Contains("\"type\":\"account_privacy\"", StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        EventReceived?.Invoke(new CoreEventEnvelope
                        {
                            Type = "account_privacy",
                            PrivacyLast = root.TryGetProperty("last", out var p1) ? p1.GetString() : null,
                            PrivacyOnline = root.TryGetProperty("online", out var p2) ? p2.GetString() : null,
                            PrivacyProfile = root.TryGetProperty("profile", out var p3) ? p3.GetString() : null,
                            Status = root.TryGetProperty("status", out var p4) ? p4.GetString() : null,
                            PrivacyGroupAdd = root.TryGetProperty("group_add", out var p5) ? p5.GetString() : null,
                            PrivacyReadReceipts = root.TryGetProperty("read_receipts", out var p6) ? p6.GetString() : null,
                            MeAbout = root.TryGetProperty("me_about", out var p7) ? p7.GetString() : null
                        });
                        continue;
                    }

                    if (line.Contains("\"type\":\"status_added\"", StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(line);
                        StatusUpdateDto? statusDto = null;
                        if (doc.RootElement.TryGetProperty("status", out var sProp))
                        {
                            statusDto = JsonSerializer.Deserialize<StatusUpdateDto>(sProp.GetRawText());
                        }
                        if (statusDto is not null)
                        {
                            EventReceived?.Invoke(new CoreEventEnvelope
                            {
                                Type = "status_added",
                                StatusItem = statusDto
                            });
                        }
                        continue;
                    }

                    var envelope = JsonSerializer.Deserialize<CoreEventEnvelope>(line);
                    if (envelope is not null)
                    {
                        EventReceived?.Invoke(envelope);
                    }
                }
                catch (JsonException)
                {
                }
            }

            if (!ct.IsCancellationRequested && proc.HasExited && !_disposed)
            {
                CoreError?.Invoke($"El motor zapwin-core se detuvo inesperadamente (código {proc.ExitCode}).");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            CoreError?.Invoke($"Se perdió la comunicación con zapwin-core: {ex.Message}");
        }
    }

    private static async Task ReadStderrLoopAsync(Process proc, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !proc.HasExited)
            {
                var line = await proc.StandardError.ReadLineAsync(ct);
                if (line is null) break;
                Debug.WriteLine($"[zapwin-core] {line}");
            }
        }
        catch
        {
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    try
                    {
                        _process.StandardInput.WriteLine("{\"type\":\"shutdown\"}");
                        _process.StandardInput.Flush();
                        _process.WaitForExit(1200);
                    }
                    catch
                    {
                    }
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _writeLock.Dispose();
    }
}
