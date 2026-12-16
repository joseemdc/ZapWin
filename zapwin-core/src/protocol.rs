use serde::{Deserialize, Serialize};

#[derive(Debug, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum IncomingCommand {
    Start,
    PairWithPhone {
        phone: String,
    },
    LoadMessages {
        chat_id: String,
        #[serde(default = "default_limit")]
        limit: usize,
        #[serde(default)]
        before_timestamp: Option<i64>,
    },
    SendText {
        chat_id: String,
        text: String,
        #[serde(default)]
        reply_to_id: Option<String>,
        #[serde(default)]
        reply_to_sender: Option<String>,
        #[serde(default)]
        reply_to_text: Option<String>,
        #[serde(default)]
        mentioned_jids: Vec<String>,
    },
    SendImage {
        chat_id: String,
        path: String,
        #[serde(default)]
        caption: Option<String>,
        #[serde(default)]
        reply_to_id: Option<String>,
        #[serde(default)]
        reply_to_sender: Option<String>,
        #[serde(default)]
        reply_to_text: Option<String>,
        #[serde(default)]
        view_once: bool,
    },
    SendVideo {
        chat_id: String,
        path: String,
        #[serde(default)]
        caption: Option<String>,
        #[serde(default)]
        duration_secs: Option<u32>,
        #[serde(default)]
        reply_to_id: Option<String>,
        #[serde(default)]
        reply_to_sender: Option<String>,
        #[serde(default)]
        reply_to_text: Option<String>,
        #[serde(default)]
        view_once: bool,
        #[serde(default)]
        gif_playback: bool,
    },
    SendDocument {
        chat_id: String,
        path: String,
        #[serde(default)]
        caption: Option<String>,
        #[serde(default)]
        reply_to_id: Option<String>,
        #[serde(default)]
        reply_to_sender: Option<String>,
        #[serde(default)]
        reply_to_text: Option<String>,
        #[serde(default)]
        view_once: bool,
    },
    SendVoice {
        chat_id: String,
        path: String,
        duration_secs: u32,
        #[serde(default)]
        reply_to_id: Option<String>,
        #[serde(default)]
        reply_to_sender: Option<String>,
        #[serde(default)]
        reply_to_text: Option<String>,
        #[serde(default)]
        view_once: bool,
    },
    SendSticker {
        chat_id: String,
        path: String,
        #[serde(default)]
        audio_path: Option<String>,
        #[serde(default)]
        pack_name: Option<String>,
        #[serde(default)]
        publisher: Option<String>,
        #[serde(default)]
        crop_square: bool,
        #[serde(default)]
        reply_to_id: Option<String>,
        #[serde(default)]
        reply_to_sender: Option<String>,
        #[serde(default)]
        reply_to_text: Option<String>,
    },
    SendVideoSticker {
        chat_id: String,
        video_path: String,
        #[serde(default)]
        start_secs: f64,
        #[serde(default = "default_video_sticker_duration")]
        duration_secs: f64,
        #[serde(default = "default_true")]
        include_audio: bool,
        #[serde(default)]
        crop_square: bool,
        #[serde(default)]
        pack_name: Option<String>,
        #[serde(default)]
        publisher: Option<String>,
        #[serde(default)]
        reply_to_id: Option<String>,
        #[serde(default)]
        reply_to_sender: Option<String>,
        #[serde(default)]
        reply_to_text: Option<String>,
    },
    SendGif {
        chat_id: String,
        path: String,
        #[serde(default)]
        caption: Option<String>,
        #[serde(default)]
        reply_to_id: Option<String>,
        #[serde(default)]
        reply_to_sender: Option<String>,
        #[serde(default)]
        reply_to_text: Option<String>,
    },
    SendLocation {
        chat_id: String,
        latitude: f64,
        longitude: f64,
        #[serde(default)]
        name: Option<String>,
        #[serde(default)]
        address: Option<String>,
        #[serde(default)]
        reply_to_id: Option<String>,
        #[serde(default)]
        reply_to_sender: Option<String>,
        #[serde(default)]
        reply_to_text: Option<String>,
    },
    ListStickers,
    SaveSticker {
        path: String,
        #[serde(default)]
        audio_path: Option<String>,
    },
    ToggleFavoriteSticker {
        id: String,
        is_favorite: bool,
    },
    RemoveSticker {
        id: String,
    },
    ListStatuses,
    MarkStatusViewed {
        status_id: String,
    },
    PostTextStatus {
        text: String,
        background_argb: u32,
    },
    PostImageStatus {
        path: String,
        #[serde(default)]
        caption: Option<String>,
    },
    SendPoll {
        chat_id: String,
        question: String,
        options: Vec<String>,
        #[serde(default)]
        allow_multiple: bool,
    },
    VotePoll {
        chat_id: String,
        message_id: String,
        option_index: usize,
    },
    ForwardMessage {
        from_chat_id: String,
        message_id: String,
        to_chat_id: String,
    },
    ToggleStar {
        chat_id: String,
        message_id: String,
    },
    PinMessage {
        chat_id: String,
        message_id: String,
        pin: bool,
        #[serde(default)]
        duration_seconds: Option<u32>,
    },
    ListStarred,
    ListCalls,
    ListCommunities,
    JoinSubgroup {
        community_id: String,
        subgroup_id: String,
        #[serde(default)]
        name: Option<String>,
    },
    OpenSubgroup {
        chat_id: String,
        #[serde(default)]
        name: Option<String>,
    },
    ListChannels,
    LoadChannelMessages {
        channel_id: String,
    },
    StartCall {
        chat_id: String,
        #[serde(default)]
        video: bool,
    },
    AcceptCall {
        call_id: String,
        #[serde(default)]
        video: bool,
    },
    RejectCall {
        call_id: String,
    },
    HangupCall,
    SetCallMuted {
        muted: bool,
    },
    SetCallVideoEnabled {
        enabled: bool,
    },
    DownloadMedia {
        chat_id: String,
        message_id: String,
        #[serde(default)]
        silent: bool,
    },
    FetchAvatar {
        chat_id: String,
    },
    React {
        chat_id: String,
        message_id: String,
        emoji: String,
    },
    EditMessage {
        chat_id: String,
        message_id: String,
        new_text: String,
    },
    DeleteMessage {
        chat_id: String,
        message_id: String,
        #[serde(default)]
        for_everyone: bool,
    },
    ClearChat {
        chat_id: String,
    },
    SetDisappearing {
        chat_id: String,
        seconds: u32,
    },
    SetBlocked {
        chat_id: String,
        blocked: bool,
    },
    MarkRead {
        chat_id: String,
    },
    MarkUnread {
        chat_id: String,
    },
    SetActiveChat {
        #[serde(default)]
        chat_id: Option<String>,
        #[serde(default)]
        foreground: bool,
    },
    SetPinned {
        chat_id: String,
        pinned: bool,
    },
    SetArchived {
        chat_id: String,
        archived: bool,
    },
    SetMuted {
        chat_id: String,
        muted: bool,
    },
    SendTyping {
        chat_id: String,
        activity: String, // "typing" | "recording" | "paused"
    },
    SubscribePresence {
        chat_id: String,
    },
    ListContacts,
    StartDirectChat {
        phone_or_jid: String,
    },
    CreateGroup {
        name: String,
        participants: Vec<String>,
    },
    FetchGroupInfo {
        chat_id: String,
    },
    FetchChatInfo {
        chat_id: String,
    },
    GetGroupInviteLink {
        chat_id: String,
        #[serde(default)]
        reset: bool,
    },
    LeaveGroup {
        chat_id: String,
    },
    UpdatePreferences {
        #[serde(default)]
        download_folder: Option<String>,
        #[serde(default = "default_true")]
        auto_download: bool,
        #[serde(default = "default_true")]
        send_read_receipts: bool,
        #[serde(default = "default_true")]
        send_typing: bool,
        #[serde(default = "default_true")]
        keep_chats_archived: bool,
    },
    GetStorageStats,
    ClearMediaCache,
    FetchAccountPrivacy,
    SetAccountPrivacy {
        category: String,
        value: String,
    },
    GetMessageReceipts {
        chat_id: String,
        message_id: String,
    },
    SearchMessages {
        query: String,
        #[serde(default)]
        chat_id: Option<String>,
    },
    JoinCallLink {
        link_or_token: String,
        #[serde(default)]
        video: bool,
    },
    ListAudioDevices,
    SetPreferredAudioDevices {
        #[serde(default)]
        microphone: Option<String>,
        #[serde(default)]
        speaker: Option<String>,
    },
    SetWindowOnline {
        online: bool,
    },
    MarkPlayed {
        chat_id: String,
        message_id: String,
    },
    DeleteChat {
        chat_id: String,
    },
    FetchOlderMessages {
        chat_id: String,
    },
    SetFavoriteChat {
        chat_id: String,
        favorite: bool,
    },
    UpdateMyProfile {
        #[serde(default)]
        name: Option<String>,
        #[serde(default)]
        about: Option<String>,
        #[serde(default)]
        picture_path: Option<String>,
    },
    SetGroupName {
        chat_id: String,
        name: String,
    },
    SetGroupDescription {
        chat_id: String,
        description: String,
    },
    SetGroupPicture {
        chat_id: String,
        #[serde(default)]
        path: Option<String>,
    },
    AddGroupMembers {
        chat_id: String,
        members: Vec<String>,
    },
    ChangeGroupMember {
        chat_id: String,
        member_jid: String,
        action: String,
    },
    SetGroupPermission {
        chat_id: String,
        permission: String,
        admins_only: bool,
    },
    SaveContact {
        phone_or_jid: String,
        full_name: String,
        #[serde(default)]
        first_name: Option<String>,
    },
    SetProxy {
        #[serde(default)]
        proxy_url: String,
    },
    ImportStickerPack {
        source: String,
    },
    ExportChat {
        chat_id: String,
        output_path: String,
        #[serde(default)]
        include_media: bool,
    },
    Reconnect,
    Relink,
    Logout,
    Shutdown,
}

fn default_limit() -> usize {
    120
}

fn default_true() -> bool {
    true
}

fn default_video_sticker_duration() -> f64 {
    5.0
}

#[derive(Debug, Clone, Serialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum OutgoingEvent {
    Status {
        status: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        qr: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        pair_code: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        reason: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        me_jid: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        me_name: Option<String>,
    },
    Chats {
        chats: Vec<ChatDto>,
    },
    ChatUpdated {
        chat: ChatDto,
    },
    ChatDeleted {
        chat_id: String,
    },
    AvatarUpdated {
        chat_id: String,
        avatar_path: String,
    },
    Messages {
        chat_id: String,
        messages: Vec<MessageDto>,
        prepend: bool,
        has_more: bool,
    },
    MessageAdded {
        message: MessageDto,
        notify: bool,
        #[serde(skip_serializing_if = "Option::is_none")]
        preview_path: Option<String>,
    },
    MessageUpdated {
        message: MessageDto,
    },
    MessageDeleted {
        chat_id: String,
        message_id: String,
    },
    StarredMessages {
        messages: Vec<MessageDto>,
    },
    CallLog {
        calls: Vec<CallEntryDto>,
    },
    CallState {
        call: CallStateDto,
    },
    Communities {
        communities: Vec<CommunityDto>,
    },
    Channels {
        channels: Vec<ChannelDto>,
    },
    ChannelMessages {
        channel_id: String,
        messages: Vec<MessageDto>,
    },
    SearchResults {
        query: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        chat_id: Option<String>,
        results: Vec<MessageDto>,
    },
    Typing {
        chat_id: String,
        sender: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        sender_name: Option<String>,
        activity: String,
    },
    Presence {
        chat_id: String,
        online: bool,
        #[serde(skip_serializing_if = "Option::is_none")]
        last_seen: Option<i64>,
    },
    Contacts {
        contacts: Vec<ContactDto>,
    },
    GroupInfo {
        chat_id: String,
        description: String,
        participants: Vec<GroupMemberDto>,
    },
    ChatInfo {
        info: ChatInfoDto,
    },
    GroupInviteLink {
        chat_id: String,
        link: String,
    },
    GroupLeft {
        chat_id: String,
    },
    StorageStats {
        stats: StorageStatsDto,
    },
    MediaCacheCleared {
        freed_bytes: u64,
        stats: StorageStatsDto,
    },
    AccountPrivacy {
        last: String,
        online: String,
        profile: String,
        status: String,
        group_add: String,
        read_receipts: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        me_about: Option<String>,
    },
    MessageReceipts {
        chat_id: String,
        message_id: String,
        receipts: Vec<MessageReceiptDto>,
    },
    Stickers {
        stickers: Vec<StickerDto>,
    },
    Statuses {
        statuses: Vec<StatusUpdateDto>,
    },
    StatusAdded {
        status: StatusUpdateDto,
    },
    SyncProgress {
        progress: u32,
    },
    PinnedMessageUpdated {
        chat_id: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        message_id: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        preview: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        sender_name: Option<String>,
    },
    AudioDevices {
        microphones: Vec<String>,
        speakers: Vec<String>,
    },
    OlderHistoryResult {
        chat_id: String,
        added_count: usize,
        has_more: bool,
    },
    ProfileUpdated {
        #[serde(skip_serializing_if = "Option::is_none")]
        name: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        about: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        avatar_path: Option<String>,
    },
    StickerPackImported {
        pack_name: String,
        count: usize,
    },
    ChatExported {
        chat_id: String,
        output_path: String,
        message_count: usize,
        media_count: usize,
    },
    Notice {
        message: String,
    },
    Error {
        message: String,
    },
}

#[derive(Debug, Clone, Serialize)]
pub struct ChatDto {
    pub id: String,
    pub name: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub phone: Option<String>,
    pub is_group: bool,
    pub last_message: String,
    #[serde(default)]
    pub last_sender_name: String,
    pub last_timestamp: i64,
    pub last_from_me: bool,
    pub last_status: String,
    pub unread_count: u32,
    pub is_pinned: bool,
    #[serde(default)]
    pub is_favorite: bool,
    pub is_archived: bool,
    pub is_muted: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub avatar_path: Option<String>,
    pub disappearing_secs: u32,
    pub is_blocked: bool,
}

#[derive(Debug, Clone, Serialize)]
pub struct ContactDto {
    pub jid: String,
    pub name: String,
}

#[derive(Debug, Clone, Serialize)]
pub struct GroupMemberDto {
    pub jid: String,
    pub name: String,
    pub is_admin: bool,
}

#[derive(Debug, Clone, Serialize)]
pub struct MessageReceiptDto {
    pub user_jid: String,
    pub name: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub delivered_ts: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub read_ts: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub played_ts: Option<i64>,
}

#[derive(Debug, Clone, Serialize)]
pub struct CallEntryDto {
    pub id: String,
    pub chat_id: String,
    pub peer_name: String,
    pub is_video: bool,
    pub is_incoming: bool,
    pub outcome: String, // "answered" | "missed" | "rejected" | "outgoing"
    pub timestamp: i64,
    pub duration_secs: u32,
}

#[derive(Debug, Clone, Serialize)]
pub struct CallStateDto {
    pub call_id: String,
    pub chat_id: String,
    pub peer_name: String,
    pub phase: String, // "idle" | "incoming" | "dialing" | "ringing" | "active" | "ended"
    pub is_video: bool,
    pub is_muted: bool,
    pub is_camera_enabled: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub video_port: Option<u16>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(default)]
    pub is_group_call: bool,
    #[serde(default)]
    pub participant_count: u32,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub participants: Vec<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct CommunitySubgroupDto {
    pub id: String,
    pub name: String,
    pub participant_count: u32,
    pub is_announcement: bool,
    pub is_general: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub avatar_path: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct CommunityDto {
    pub id: String,
    pub name: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    pub participant_count: u32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub avatar_path: Option<String>,
    pub subgroups: Vec<CommunitySubgroupDto>,
}

#[derive(Debug, Clone, Serialize)]
pub struct ChannelDto {
    pub id: String,
    pub name: String,
    pub description: String,
    pub subscriber_count: u64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub avatar_path: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct QuotedDto {
    pub id: String,
    pub sender_name: String,
    pub text: String,
}

#[derive(Debug, Clone, Serialize)]
pub struct ReactionDto {
    pub emoji: String,
    pub sender: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sender_name: Option<String>,
    pub from_me: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PollOptionDto {
    pub index: usize,
    pub text: String,
    pub votes: u32,
    pub voted_by_me: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PollDto {
    pub question: String,
    pub allow_multiple: bool,
    pub total_votes: u32,
    pub options: Vec<PollOptionDto>,
}

#[derive(Debug, Clone, Serialize)]
pub struct MessageDto {
    pub id: String,
    pub chat_id: String,
    pub sender: String,
    pub sender_name: String,
    pub from_me: bool,
    pub timestamp: i64,
    pub text: String,
    pub kind: String,
    pub status: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub quoted: Option<QuotedDto>,
    pub reactions: Vec<ReactionDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub media_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub media_mime: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub media_filename: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub media_size: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub media_duration_secs: Option<u32>,
    pub is_edited: bool,
    pub is_starred: bool,
    pub has_downloadable_media: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub poll: Option<PollDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub latitude: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub longitude: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub location_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub location_address: Option<String>,
    pub is_deleted: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub link_title: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub link_description: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub link_url: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub link_thumb_path: Option<String>,
    pub is_view_once: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sticker_audio_path: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct StickerDto {
    pub id: String,
    pub path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub send_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub audio_path: Option<String>,
    pub is_favorite: bool,
    #[serde(default)]
    pub is_recent: bool,
    #[serde(default)]
    pub is_received: bool,
    pub timestamp: i64,
}

#[derive(Debug, Clone, Serialize)]
pub struct StatusUpdateDto {
    pub id: String,
    pub sender_jid: String,
    pub sender_name: String,
    pub from_me: bool,
    pub timestamp: i64,
    pub kind: String, // "text" | "image" | "video"
    pub text: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub media_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub media_mime: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub background_argb: Option<u32>,
    pub is_viewed: bool,
}

#[derive(Debug, Clone, Serialize, Default)]
pub struct StorageStatsDto {
    pub data_dir: String,
    pub archive_db_path: String,
    pub downloads_dir: String,
    pub archive_bytes: u64,
    pub session_bytes: u64,
    pub image_count: u64,
    pub image_bytes: u64,
    pub video_count: u64,
    pub video_bytes: u64,
    pub sticker_count: u64,
    pub sticker_bytes: u64,
    pub audio_count: u64,
    pub audio_bytes: u64,
    pub document_count: u64,
    pub document_bytes: u64,
    pub other_count: u64,
    pub other_bytes: u64,
    pub total_media_bytes: u64,
    pub total_bytes: u64,
}

#[derive(Debug, Clone, Serialize)]
pub struct ChatInfoDto {
    pub chat_id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub about: Option<String>,
    pub is_business: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub verified_name: Option<String>,
    pub message_count: u64,
    pub media_count: u64,
    pub media_bytes: u64,
    pub shared_media: Vec<MessageDto>,
    pub shared_docs: Vec<MessageDto>,
    pub shared_links: Vec<MessageDto>,
    pub common_groups: Vec<ChatDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub creation_time: Option<i64>,
    pub is_locked: bool,
    pub is_announcement: bool,
    pub is_me_admin: bool,
}
