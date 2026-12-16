mod archive;
mod protocol;
mod proxy;
mod sticker_import;
mod voip_audio;
mod voip_video;

use std::collections::HashMap;
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

use anyhow::Result;
use sha2::{Digest, Sha256};
use tokio::io::{AsyncBufReadExt, BufReader};
use tokio::sync::mpsc;
use whatsapp_rust::download::MediaType;
use whatsapp_rust::media::{
    AudioOptions, DocumentOptions, ImageOptions, VideoOptions, audio_message, document_message,
    image_message, video_message,
};
use whatsapp_rust::pair::NATIVE_CAMERA_DEEP_LINK_PREFIX;
use whatsapp_rust::pair_code::PairCodeOptions;
use whatsapp_rust::prelude::{
    Bot, BotHandle, Client, Jid, MessageBuilderExt, MessageExt, MessageField, SendOptions, wa,
};
use whatsapp_rust::send::RevokeType;
use whatsapp_rust::store::SqliteStore;
use whatsapp_rust::types::call::{CallAction, IncomingCall};
use whatsapp_rust::types::events as wa_events;
use whatsapp_rust::types::presence::{ChatActivity, PresenceStatus, ReceiptType};
use whatsapp_rust::upload::UploadOptions;
use whatsapp_rust::voip::{CallEvent, CallHandle};
use whatsapp_rust::wacore::download::Downloadable;
use whatsapp_rust::wacore::history_sync::{HistorySyncStream, MAX_DECOMPRESSED};
use whatsapp_rust::wacore::iq::privacy::{PrivacyCategory, PrivacyValue};
use whatsapp_rust::wacore::stanza::groups::GroupNotificationAction;
use whatsapp_rust::wacore::store::DevicePropsOverride;
use whatsapp_rust::wacore_binary::jid::JidExt;
use whatsapp_rust::prelude::ProtoMessage as _;
use whatsapp_rust::{
    AppStateResyncMode, GroupCreateOptions, GroupParticipantOptions, MessageId, MessageRef,
    StatusSendOptions, WAPatchName,
};

use crate::archive::{Archive, StoredPoll, normalize_jid, pretty_jid};
use crate::protocol::{
    CallEntryDto, CallStateDto, ChannelDto, ChatInfoDto, CommunityDto, CommunitySubgroupDto,
    GroupMemberDto, IncomingCommand, MessageDto, OutgoingEvent, QuotedDto, ReactionDto,
    StatusUpdateDto, StorageStatsDto,
};

const AUTO_DOWNLOAD_LIMIT_BYTES: u64 = 4 * 1024 * 1024;

struct StderrLogger {
    max_level: log::LevelFilter,
}

impl log::Log for StderrLogger {
    fn enabled(&self, metadata: &log::Metadata<'_>) -> bool {
        metadata.level() <= self.max_level
    }

    fn log(&self, record: &log::Record<'_>) {
        if self.enabled(record.metadata()) {
            eprintln!("[{}] [{}] {}", record.level(), record.target(), record.args());
        }
    }

    fn flush(&self) {}
}

fn init_stderr_logger() {
    let level = std::env::var("RUST_LOG")
        .ok()
        .map(|s| s.trim().to_ascii_lowercase())
        .as_deref()
        .map(|s| match s {
            "trace" => log::LevelFilter::Trace,
            "debug" => log::LevelFilter::Debug,
            "info" => log::LevelFilter::Info,
            "warn" => log::LevelFilter::Warn,
            "error" => log::LevelFilter::Error,
            "off" => log::LevelFilter::Off,
            _ => log::LevelFilter::Info,
        })
        .unwrap_or(log::LevelFilter::Warn);
    let logger = Box::leak(Box::new(StderrLogger { max_level: level }));
    let _ = log::set_logger(logger);
    log::set_max_level(level);
}

struct BridgeHandler {
    generation: u64,
    tx: mpsc::UnboundedSender<(u64, Arc<wa_events::Event>)>,
}

impl wa_events::EventHandler for BridgeHandler {
    fn handle_event(&self, event: Arc<wa_events::Event>) {
        let _ = self.tx.send((self.generation, event));
    }
}

struct ActiveCall {
    call_id: String,
    chat_id: String,
    peer_name: String,
    is_video: bool,
    is_incoming: bool,
    is_group_call: bool,
    participants: Vec<String>,
    started_at: i64,
    connected_at: Option<i64>,
    muted: Arc<AtomicBool>,
    camera_enabled: Option<Arc<AtomicBool>>,
    video_stop: Option<Arc<AtomicBool>>,
    video_port: Option<u16>,
    handle: Arc<CallHandle>,
}

enum InternalEvent {
    Sent {
        chat_id: String,
        id: String,
        error: Option<String>,
    },
    SentMediaPersisted {
        chat_id: String,
        id: String,
        path: String,
        mime: String,
        size: u64,
        duration_secs: Option<u32>,
    },
    SentRawProto {
        chat_id: String,
        id: String,
        raw: Vec<u8>,
    },
    SentLinkPreview {
        chat_id: String,
        id: String,
        url: String,
        title: Option<String>,
        description: Option<String>,
    },
    PollCreated {
        chat_id: String,
        question: String,
        options: Vec<String>,
        allow_multiple: bool,
        result: Result<(String, Vec<u8>), String>,
    },
    MediaDownloaded {
        chat_id: String,
        message_id: String,
        is_sticker: bool,
        silent: bool,
        send_path: Option<String>,
        sticker_audio_path: Option<String>,
        result: Result<String, String>,
    },
    VideoStickerPrepared {
        chat_id: String,
        pack_name: Option<String>,
        publisher: Option<String>,
        reply_to_id: Option<String>,
        reply_to_sender: Option<String>,
        reply_to_text: Option<String>,
        result: Result<(String, Option<String>), String>,
    },
    StickerSynced {
        id: String,
        png_path: String,
        webp_path: String,
        is_favorite: bool,
        is_recent: bool,
        is_received: bool,
        timestamp: i64,
        wa_filehash: Option<String>,
        wa_meta_json: Option<String>,
    },
    AnimatedStickersUpgraded {
        stickers: Vec<(String, String)>,
        messages: Vec<(String, String, String)>,
    },
    StatusMediaDownloaded {
        status_id: String,
        path: String,
    },
    StatusPosted {
        status: Option<StatusUpdateDto>,
        error: Option<String>,
    },
    RegularLowRecovered(bool),
    RegularRecovered(bool),
    AvatarFetched {
        chat_id: String,
        path: Option<String>,
        retryable: bool,
    },
    PairCodeResult(Result<String, String>),
    CallStarted {
        chat_id: String,
        peer_name: String,
        is_video: bool,
        is_incoming: bool,
        is_group_call: bool,
        muted: Arc<AtomicBool>,
        camera_enabled: Option<Arc<AtomicBool>>,
        video_stop: Option<Arc<AtomicBool>>,
        video_port: Option<u16>,
        result: Result<CallHandle, String>,
    },
    CallMediaEvent {
        call_id: String,
        phase: String,
        reason: Option<String>,
    },
    CallGroupRosterUpdated {
        call_id: String,
        participant_jids: Vec<String>,
    },
    GroupsLoaded(Vec<(String, Option<String>, Option<u32>)>),
    LidMappingsResolved(Vec<(String, String)>),
    ContactsResynced(bool),
    StarsRecovered(bool),
    CommunitiesLoaded(Vec<CommunityDto>),
    ChannelsLoaded(Vec<ChannelDto>),
    ChannelMessagesLoaded {
        channel_id: String,
        messages: Vec<(u64, MessageDto)>,
    },
    PollVoteDecrypted {
        chat_id: String,
        message_id: String,
        voter_key: String,
        option_hashes: Vec<Vec<u8>>,
    },
    GroupCreated {
        result: Result<(String, String), String>,
    },
    GroupInfoLoaded {
        chat_id: String,
        description: String,
        participants: Vec<(String, Option<String>, bool)>,
        creation_time: Option<i64>,
        is_locked: bool,
        is_announcement: bool,
    },
    ContactAboutLoaded {
        chat_id: String,
        about: Option<String>,
        is_business: bool,
        verified_name: Option<String>,
    },
    GroupInviteLinkLoaded {
        chat_id: String,
        result: Result<String, String>,
    },
    GroupLeftResult {
        chat_id: String,
        result: Result<(), String>,
    },
    StorageStatsReady(StorageStatsDto),
    MediaCacheCleared {
        freed_bytes: u64,
        stats: StorageStatsDto,
    },
    AccountPrivacyLoaded {
        last: String,
        online: String,
        profile: String,
        status: String,
        group_add: String,
        read_receipts: String,
        me_about: Option<String>,
    },
    OlderRequestFailed {
        chat_id: String,
    },
    ProfileSaved {
        name: Option<String>,
        about: Option<String>,
        avatar_path: Option<String>,
        error: Option<String>,
    },
    GroupAdminDone {
        chat_id: String,
        new_name: Option<String>,
        new_avatar_path: Option<String>,
        notice: Option<String>,
        error: Option<String>,
    },
    ContactSavedResult {
        jid: String,
        full_name: String,
        error: Option<String>,
    },
    StickerPackPrepared {
        result: Result<(String, Vec<(String, String, String)>), String>,
    },
    ChatExportFinished {
        chat_id: String,
        output_path: String,
        result: Result<(usize, usize), String>,
    },
}

struct ExtractedMessage {
    text: String,
    kind: String,
    quoted: Option<QuotedDto>,
    media_mime: Option<String>,
    media_filename: Option<String>,
    media_size: Option<u64>,
    media_duration_secs: Option<u32>,
    has_downloadable_media: bool,
    poll: Option<(StoredPoll, Option<Vec<u8>>)>,
    latitude: Option<f64>,
    longitude: Option<f64>,
    location_name: Option<String>,
    location_address: Option<String>,
    background_argb: Option<u32>,
}

fn decode_base64_std(input: &str) -> Option<Vec<u8>> {
    let mut out = Vec::with_capacity(input.len() * 3 / 4);
    let mut buf: u32 = 0;
    let mut bits: u32 = 0;
    for b in input.bytes() {
        let val = match b {
            b'A'..=b'Z' => (b - b'A') as u32,
            b'a'..=b'z' => (b - b'a' + 26) as u32,
            b'0'..=b'9' => (b - b'0' + 52) as u32,
            b'+' | b'-' => 62,
            b'/' | b'_' => 63,
            b'=' | b'\r' | b'\n' | b' ' => continue,
            _ => return None,
        };
        buf = (buf << 6) | val;
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push(((buf >> bits) & 0xFF) as u8);
        }
    }
    Some(out)
}

fn encode_base64_std(input: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(input.len().div_ceil(3) * 4);
    for chunk in input.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = if chunk.len() > 1 { chunk[1] as u32 } else { 0 };
        let b2 = if chunk.len() > 2 { chunk[2] as u32 } else { 0 };
        let triple = (b0 << 16) | (b1 << 8) | b2;
        out.push(TABLE[((triple >> 18) & 0x3F) as usize] as char);
        out.push(TABLE[((triple >> 12) & 0x3F) as usize] as char);
        out.push(if chunk.len() > 1 { TABLE[((triple >> 6) & 0x3F) as usize] as char } else { '=' });
        out.push(if chunk.len() > 2 { TABLE[(triple & 0x3F) as usize] as char } else { '=' });
    }
    out
}

fn sticker_content_id(webp_bytes: &[u8]) -> String {
    let sha = Sha256::digest(webp_bytes);
    short_hash(&encode_base64_std(&sha))
}

fn is_animated_webp_bytes(bytes: &[u8]) -> bool {
    if bytes.len() < 12 || &bytes[0..4] != b"RIFF" || &bytes[8..12] != b"WEBP" {
        return false;
    }
    image::codecs::webp::WebPDecoder::new(std::io::Cursor::new(bytes))
        .map(|d| d.has_animation())
        .unwrap_or(false)
}

fn is_animated_webp_file(path: &Path) -> bool {
    std::fs::read(path)
        .map(|b| is_animated_webp_bytes(&b))
        .unwrap_or(false)
}

fn encode_animated_webp_to_gif(bytes: &[u8], dst_gif_path: &Path) -> Result<String, String> {
    use image::AnimationDecoder;
    use image::codecs::gif::{GifEncoder, Repeat};
    use image::codecs::webp::WebPDecoder;
    use image::imageops::{FilterType, resize};

    let decoder = WebPDecoder::new(std::io::Cursor::new(bytes)).map_err(|e| e.to_string())?;
    if !decoder.has_animation() {
        return Err("not animated".to_owned());
    }

    let mut prepared: Vec<image::Frame> = Vec::new();
    for frame_res in decoder.into_frames().take(180) {
        let frame = frame_res.map_err(|e| e.to_string())?;
        let (num, den) = frame.delay().numer_denom_ms();
        let raw_ms = if den == 0 { 40 } else { num / den };
        let delay_ms = if raw_ms == 0 { 40 } else { raw_ms.max(20) };
        let delay = image::Delay::from_numer_denom_ms(delay_ms, 1);

        let rgba = frame.into_buffer();
        let (w, h) = rgba.dimensions();
        let mut scaled = if w > 200 || h > 200 {
            let scale = 200.0_f32 / (w.max(h) as f32);
            let nw = ((w as f32) * scale).round().max(1.0) as u32;
            let nh = ((h as f32) * scale).round().max(1.0) as u32;
            resize(&rgba, nw, nh, FilterType::Triangle)
        } else {
            rgba
        };

        // GIF supports 1-bit transparency: snap semi-transparent edge pixels cleanly
        for px in scaled.pixels_mut() {
            if px.0[3] < 96 {
                px.0 = [0, 0, 0, 0];
            } else {
                px.0[3] = 255;
            }
        }

        prepared.push(image::Frame::from_parts(scaled, 0, 0, delay));
    }

    if prepared.len() <= 1 {
        return Err("single frame".to_owned());
    }

    let tmp_path = dst_gif_path.with_extension("gif.tmp");
    {
        let file = std::fs::File::create(&tmp_path).map_err(|e| e.to_string())?;
        let writer = std::io::BufWriter::new(file);
        let mut encoder = GifEncoder::new_with_speed(writer, 10);
        encoder.set_repeat(Repeat::Infinite).map_err(|e| e.to_string())?;
        encoder.encode_frames(prepared).map_err(|e| e.to_string())?;
    }
    let _ = std::fs::remove_file(dst_gif_path);
    std::fs::rename(&tmp_path, dst_gif_path).map_err(|e| e.to_string())?;
    Ok(dst_gif_path.to_string_lossy().into_owned())
}

fn render_sticker_preview(src_path: &Path, dst_base_no_ext: &Path) -> Result<String, String> {
    let bytes = std::fs::read(src_path).map_err(|e| e.to_string())?;
    let is_gif = bytes.len() >= 6 && (&bytes[0..6] == b"GIF89a" || &bytes[0..6] == b"GIF87a");
    if is_gif {
        let gif_path = dst_base_no_ext.with_extension("gif");
        if src_path != gif_path {
            std::fs::write(&gif_path, &bytes).map_err(|e| e.to_string())?;
        }
        return Ok(gif_path.to_string_lossy().into_owned());
    }

    if is_animated_webp_bytes(&bytes) {
        let gif_path = dst_base_no_ext.with_extension("gif");
        if let Ok(rendered_gif) = encode_animated_webp_to_gif(&bytes, &gif_path) {
            return Ok(rendered_gif);
        }
    }

    let png_path = dst_base_no_ext.with_extension("png");
    let img = image::load_from_memory(&bytes).map_err(|e| e.to_string())?;
    img.save_with_format(&png_path, image::ImageFormat::Png)
        .map_err(|e| e.to_string())?;
    Ok(png_path.to_string_lossy().into_owned())
}

fn ensure_sticker_webp(src_path: &Path, crop_square: bool) -> Result<(Vec<u8>, u32, u32, bool), String> {
    use image::ImageDecoder;
    use image::imageops::FilterType;
    let bytes = std::fs::read(src_path).map_err(|e| e.to_string())?;
    let is_webp = bytes.len() >= 12 && &bytes[0..4] == b"RIFF" && &bytes[8..12] == b"WEBP";
    if is_webp {
        if let Ok(dec) = image::codecs::webp::WebPDecoder::new(std::io::Cursor::new(&bytes)) {
            let is_anim = dec.has_animation();
            let (w, h) = dec.dimensions();
            if is_anim || (w == 512 && h == 512 && !crop_square) {
                return Ok((bytes, w, h, is_anim));
            }
        }
    }

    let img = image::load_from_memory(&bytes).map_err(|e| e.to_string())?.to_rgba8();
    let (iw, ih) = img.dimensions();
    if iw == 0 || ih == 0 {
        return Err("Imagen vacía.".to_owned());
    }

    let canvas: image::RgbaImage = if crop_square {
        let side = iw.min(ih);
        let x0 = (iw - side) / 2;
        let y0 = (ih - side) / 2;
        let cropped = image::imageops::crop_imm(&img, x0, y0, side, side).to_image();
        image::imageops::resize(&cropped, 512, 512, FilterType::Lanczos3)
    } else {
        let scale = (512.0 / iw as f64).min(512.0 / ih as f64);
        let nw = ((iw as f64 * scale).round() as u32).clamp(1, 512);
        let nh = ((ih as f64 * scale).round() as u32).clamp(1, 512);
        let resized = image::imageops::resize(&img, nw, nh, FilterType::Lanczos3);
        let mut bg = image::RgbaImage::from_pixel(512, 512, image::Rgba([0, 0, 0, 0]));
        let ox = ((512 - nw) / 2) as i64;
        let oy = ((512 - nh) / 2) as i64;
        image::imageops::overlay(&mut bg, &resized, ox, oy);
        bg
    };

    let mut cursor = std::io::Cursor::new(Vec::new());
    image::DynamicImage::ImageRgba8(canvas)
        .write_to(&mut cursor, image::ImageFormat::WebP)
        .map_err(|e| e.to_string())?;
    Ok((cursor.into_inner(), 512, 512, false))
}

fn build_whatsapp_exif_payload(pack_name: &str, publisher: &str) -> Vec<u8> {
    let pack_id = format!("com.zapwin.{}", short_hash(&format!("{pack_name}|{publisher}")));
    let json_val = serde_json::json!({
        "sticker-pack-id": pack_id,
        "sticker-pack-name": pack_name,
        "sticker-pack-publisher": publisher,
        "emojis": [""]
    });
    let json_bytes = json_val.to_string().into_bytes();
    let len = json_bytes.len() as u32;
    let mut exif = Vec::with_capacity(22 + json_bytes.len());
    exif.extend_from_slice(&[
        0x49, 0x49, 0x2A, 0x00, // TIFF Little-Endian ("II*\0")
        0x08, 0x00, 0x00, 0x00, // IFD0 offset = 8
        0x01, 0x00,             // 1 IFD entry
        0x41, 0x57,             // Tag 0x5741 ("AW" WhatsApp sticker metadata)
        0x07, 0x00,             // Type = UNDEFINED (7)
    ]);
    exif.extend_from_slice(&len.to_le_bytes());
    exif.extend_from_slice(&[0x16, 0x00, 0x00, 0x00]); // Value offset = 22 (0x16)
    exif.extend_from_slice(&json_bytes);
    exif
}

fn inject_whatsapp_sticker_exif(
    webp: &[u8],
    w: u32,
    h: u32,
    pack_name: Option<&str>,
    publisher: Option<&str>,
) -> Vec<u8> {
    let pack = pack_name.map(str::trim).unwrap_or("");
    let auth = publisher.map(str::trim).unwrap_or("");
    if pack.is_empty() && auth.is_empty() {
        return webp.to_vec();
    }
    if webp.len() < 12 || &webp[0..4] != b"RIFF" || &webp[8..12] != b"WEBP" {
        return webp.to_vec();
    }

    let mut chunks: Vec<([u8; 4], Vec<u8>)> = Vec::new();
    let mut pos = 12usize;
    while pos + 8 <= webp.len() {
        let mut fourcc = [0u8; 4];
        fourcc.copy_from_slice(&webp[pos..pos + 4]);
        let size = u32::from_le_bytes([webp[pos + 4], webp[pos + 5], webp[pos + 6], webp[pos + 7]]) as usize;
        pos += 8;
        if pos + size > webp.len() {
            return webp.to_vec();
        }
        if &fourcc != b"EXIF" {
            chunks.push((fourcc, webp[pos..pos + size].to_vec()));
        }
        pos += size + (size & 1);
    }

    if chunks.is_empty() {
        return webp.to_vec();
    }

    let has_vp8x = chunks[0].0 == *b"VP8X" && chunks[0].1.len() >= 10;
    if has_vp8x {
        chunks[0].1[0] |= 0x08; // Set EXIF flag in VP8X
    } else {
        let has_alpha = chunks.iter().any(|(tag, data)| {
            tag == b"ALPH" || (tag == b"VP8L" && data.len() >= 5 && (data[4] & 0x10) != 0)
        });
        let cw = w.clamp(1, 0x0100_0000) - 1;
        let ch = h.clamp(1, 0x0100_0000) - 1;
        let mut vp8x = vec![0u8; 10];
        vp8x[0] = 0x08 | if has_alpha { 0x10 } else { 0x00 };
        vp8x[4] = (cw & 0xFF) as u8;
        vp8x[5] = ((cw >> 8) & 0xFF) as u8;
        vp8x[6] = ((cw >> 16) & 0xFF) as u8;
        vp8x[7] = (ch & 0xFF) as u8;
        vp8x[8] = ((ch >> 8) & 0xFF) as u8;
        vp8x[9] = ((ch >> 16) & 0xFF) as u8;
        chunks.insert(0, (*b"VP8X", vp8x));
    }

    let exif_payload = build_whatsapp_exif_payload(pack, auth);
    chunks.push((*b"EXIF", exif_payload));

    let mut out = Vec::with_capacity(webp.len() + 256);
    out.extend_from_slice(b"RIFF");
    out.extend_from_slice(&[0u8; 4]);
    out.extend_from_slice(b"WEBP");
    for (fourcc, data) in chunks {
        out.extend_from_slice(&fourcc);
        out.extend_from_slice(&(data.len() as u32).to_le_bytes());
        out.extend_from_slice(&data);
        if (data.len() & 1) == 1 {
            out.push(0);
        }
    }
    let riff_size = (out.len() - 8) as u32;
    out[4..8].copy_from_slice(&riff_size.to_le_bytes());
    out
}

fn find_ffmpeg() -> Option<PathBuf> {
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        if let Ok(out) = std::process::Command::new("where.exe")
            .arg("ffmpeg.exe")
            .creation_flags(CREATE_NO_WINDOW)
            .output()
        {
            if out.status.success() {
                if let Some(first) = String::from_utf8_lossy(&out.stdout).lines().next() {
                    let p = PathBuf::from(first.trim());
                    if p.exists() {
                        return Some(p);
                    }
                }
            }
        }
        if let Ok(local_app_data) = std::env::var("LOCALAPPDATA") {
            let link = PathBuf::from(&local_app_data)
                .join("Microsoft")
                .join("WinGet")
                .join("Links")
                .join("ffmpeg.exe");
            if link.exists() {
                return Some(link);
            }
            let pkgs = PathBuf::from(&local_app_data)
                .join("Microsoft")
                .join("WinGet")
                .join("Packages");
            if let Ok(entries) = std::fs::read_dir(&pkgs) {
                for entry in entries.flatten() {
                    let name = entry.file_name().to_string_lossy().to_ascii_lowercase();
                    if !name.contains("ffmpeg") {
                        continue;
                    }
                    if let Ok(sub) = std::fs::read_dir(entry.path()) {
                        for s in sub.flatten() {
                            let cand = s.path().join("bin").join("ffmpeg.exe");
                            if cand.exists() {
                                return Some(cand);
                            }
                        }
                    }
                    let direct = entry.path().join("bin").join("ffmpeg.exe");
                    if direct.exists() {
                        return Some(direct);
                    }
                }
            }
        }
        // Also try user profile fallback (important when running under MSIX virtualized LOCALAPPDATA)
        if let Ok(profile) = std::env::var("USERPROFILE") {
            let base = PathBuf::from(&profile).join("AppData").join("Local").join("Microsoft").join("WinGet");
            let link = base.join("Links").join("ffmpeg.exe");
            if link.exists() {
                return Some(link);
            }
            let pkgs = base.join("Packages");
            if let Ok(entries) = std::fs::read_dir(&pkgs) {
                for entry in entries.flatten() {
                    let name = entry.file_name().to_string_lossy().to_ascii_lowercase();
                    if !name.contains("ffmpeg") {
                        continue;
                    }
                    if let Ok(sub) = std::fs::read_dir(entry.path()) {
                        for s in sub.flatten() {
                            let cand = s.path().join("bin").join("ffmpeg.exe");
                            if cand.exists() {
                                return Some(cand);
                            }
                        }
                    }
                }
            }
        }
    }
    None
}

fn run_ffmpeg(ffmpeg: &Path, args: &[String]) -> Result<(), String> {
    let mut cmd = std::process::Command::new(ffmpeg);
    cmd.args(args);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x0800_0000);
    }
    let out = cmd.output().map_err(|e| format!("No se pudo ejecutar ffmpeg: {e}"))?;
    if !out.status.success() {
        let stderr = String::from_utf8_lossy(&out.stderr);
        let tail = stderr.lines().rev().take(4).collect::<Vec<_>>().into_iter().rev().collect::<Vec<_>>().join(" | ");
        return Err(format!("ffmpeg falló: {tail}"));
    }
    Ok(())
}

fn probe_audio_duration_secs(ffmpeg: &Path, path: &Path) -> u32 {
    let ffprobe = ffmpeg.with_file_name("ffprobe.exe");
    if ffprobe.exists() {
        let mut cmd = std::process::Command::new(&ffprobe);
        cmd.args([
            "-v",
            "error",
            "-show_entries",
            "format=duration",
            "-of",
            "default=noprint_wrappers=1:nokey=1",
            &path.to_string_lossy(),
        ]);
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x0800_0000);
        }
        if let Ok(out) = cmd.output() {
            if out.status.success() {
                if let Ok(secs) = String::from_utf8_lossy(&out.stdout).trim().parse::<f64>() {
                    if secs.is_finite() && secs > 0.0 {
                        return secs.ceil().clamp(1.0, 10.0) as u32;
                    }
                }
            }
        }
    }
    3
}

fn real_ffmpeg_temp_dir() -> PathBuf {
    // MSIX virtualizes %LOCALAPPDATA% (including %TEMP%), so external child processes like ffmpeg.exe
    // cannot see directories created inside AppData\Local. %USERPROFILE%\.zapwin_tmp is never virtualized.
    if let Ok(profile) = std::env::var("USERPROFILE") {
        let dir = PathBuf::from(profile).join(".zapwin_tmp");
        if std::fs::create_dir_all(&dir).is_ok() {
            return dir;
        }
    }
    std::env::temp_dir()
}

fn ensure_audio_ogg_opus(src_path: &Path, max_secs: f64) -> Result<(Vec<u8>, u32), String> {
    let ext = src_path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    if ext == "ogg" || ext == "opus" {
        let bytes = std::fs::read(src_path).map_err(|e| e.to_string())?;
        if bytes.len() >= 4 && &bytes[0..4] == b"OggS" {
            let dur = find_ffmpeg()
                .map(|ff| probe_audio_duration_secs(&ff, src_path))
                .unwrap_or(3);
            return Ok((bytes, dur));
        }
    }
    let ffmpeg = find_ffmpeg()
        .ok_or_else(|| "No se encontró ffmpeg.exe para convertir el audio del sticker.".to_owned())?;
    let tmp_dir = real_ffmpeg_temp_dir();
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis())
        .unwrap_or(0);
    let tmp = tmp_dir.join(format!("zapwin_st_aud_{stamp}.ogg"));
    let dur_str = format!("{:.2}", max_secs.clamp(0.5, 10.0));
    let args = vec![
        "-y".to_owned(),
        "-i".to_owned(),
        src_path.to_string_lossy().into_owned(),
        "-t".to_owned(),
        dur_str,
        "-vn".to_owned(),
        "-c:a".to_owned(),
        "libopus".to_owned(),
        "-b:a".to_owned(),
        "32k".to_owned(),
        "-ac".to_owned(),
        "1".to_owned(),
        "-ar".to_owned(),
        "48000".to_owned(),
        tmp.to_string_lossy().into_owned(),
    ];
    run_ffmpeg(&ffmpeg, &args)?;
    let bytes = std::fs::read(&tmp).map_err(|e| e.to_string())?;
    let dur = probe_audio_duration_secs(&ffmpeg, &tmp);
    let _ = std::fs::remove_file(&tmp);
    if bytes.is_empty() {
        return Err("El archivo de audio resultante está vacío.".to_owned());
    }
    Ok((bytes, dur))
}

fn create_sticker_from_video(
    video_path: &Path,
    _out_dir: &Path,
    start_secs: f64,
    duration_secs: f64,
    include_audio: bool,
    crop_square: bool,
) -> Result<(String, Option<String>), String> {
    let ffmpeg = find_ffmpeg().ok_or_else(|| {
        "No se encontró ffmpeg.exe en el sistema. Instálalo (winget install yt-dlp.FFmpeg) para crear stickers desde vídeo."
            .to_owned()
    })?;
    // Write ffmpeg outputs into a non-MSIX-virtualized directory so external ffmpeg.exe can open them reliably.
    let work_dir = real_ffmpeg_temp_dir();
    std::fs::create_dir_all(&work_dir).map_err(|e| e.to_string())?;

    let start = start_secs.max(0.0);
    let dur = duration_secs.clamp(0.5, 6.0);
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis())
        .unwrap_or(0);
    let out_webp = work_dir.join(format!("vid_{stamp}.webp"));
    let out_ogg = work_dir.join(format!("vid_{stamp}.ogg"));

    // WhatsApp animated sticker limit is 500 KB at 512x512; adapt fps/quality automatically until it fits.
    let attempts: &[(u32, u32, u32)] = &[
        (15, 55, 512),
        (12, 42, 512),
        (10, 30, 512),
        (8, 20, 384),
        (6, 14, 320),
    ];
    let mut last_err = String::new();
    let mut webp_ok = false;
    for &(fps, q, inner_dim) in attempts {
        let vf = if crop_square {
            if inner_dim == 512 {
                format!("scale=512:512:force_original_aspect_ratio=increase,crop=512:512,fps={fps}")
            } else {
                format!(
                    "format=rgba,scale={inner_dim}:{inner_dim}:force_original_aspect_ratio=increase,crop={inner_dim}:{inner_dim},pad=512:512:(ow-iw)/2:(oh-ih)/2:color=0x00000000,fps={fps}"
                )
            }
        } else {
            format!(
                "format=rgba,scale={inner_dim}:{inner_dim}:force_original_aspect_ratio=decrease,pad=512:512:(ow-iw)/2:(oh-ih)/2:color=0x00000000,fps={fps}"
            )
        };
        let args = vec![
            "-y".to_owned(),
            "-ss".to_owned(),
            format!("{start:.2}"),
            "-t".to_owned(),
            format!("{dur:.2}"),
            "-i".to_owned(),
            video_path.to_string_lossy().into_owned(),
            "-vf".to_owned(),
            vf,
            "-c:v".to_owned(),
            "libwebp".to_owned(),
            "-loop".to_owned(),
            "0".to_owned(),
            "-preset".to_owned(),
            "default".to_owned(),
            "-compression_level".to_owned(),
            "4".to_owned(),
            "-q:v".to_owned(),
            q.to_string(),
            "-an".to_owned(),
            out_webp.to_string_lossy().into_owned(),
        ];
        match run_ffmpeg(&ffmpeg, &args) {
            Ok(()) => {
                if let Ok(meta) = std::fs::metadata(&out_webp) {
                    if meta.len() > 0 && meta.len() <= 495_000 {
                        webp_ok = true;
                        break;
                    }
                    last_err = format!("Sticker animado demasiado grande ({} KB)", meta.len() / 1024);
                }
            }
            Err(e) => {
                last_err = e;
            }
        }
    }
    if !webp_ok && !out_webp.exists() {
        return Err(if last_err.is_empty() {
            "No se pudo convertir el vídeo en sticker animado.".to_owned()
        } else {
            last_err
        });
    }

    let audio_result = if include_audio {
        let aud_args = vec![
            "-y".to_owned(),
            "-ss".to_owned(),
            format!("{start:.2}"),
            "-t".to_owned(),
            format!("{dur:.2}"),
            "-i".to_owned(),
            video_path.to_string_lossy().into_owned(),
            "-vn".to_owned(),
            "-c:a".to_owned(),
            "libopus".to_owned(),
            "-b:a".to_owned(),
            "32k".to_owned(),
            "-ac".to_owned(),
            "1".to_owned(),
            "-ar".to_owned(),
            "48000".to_owned(),
            out_ogg.to_string_lossy().into_owned(),
        ];
        if run_ffmpeg(&ffmpeg, &aud_args).is_ok()
            && std::fs::metadata(&out_ogg).map(|m| m.len() > 200).unwrap_or(false)
        {
            Some(out_ogg.to_string_lossy().into_owned())
        } else {
            let _ = std::fs::remove_file(&out_ogg);
            None
        }
    } else {
        None
    };

    Ok((out_webp.to_string_lossy().into_owned(), audio_result))
}

fn emit(event: &OutgoingEvent) {
    if let Ok(line) = serde_json::to_string(event) {
        let mut stdout = io::stdout().lock();
        let _ = writeln!(stdout, "{line}");
        let _ = stdout.flush();
    }
}

fn now_unix() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

fn data_dir() -> PathBuf {
    if let Ok(custom) = std::env::var("ZAPWIN_DATA_DIR") {
        if !custom.trim().is_empty() {
            return PathBuf::from(custom);
        }
    }
    if let Some(proj) = directories::ProjectDirs::from("com", "ZapWin", "ZapWin") {
        return proj.data_local_dir().to_path_buf();
    }
    PathBuf::from("zapwin-data")
}

fn short_hash(input: &str) -> String {
    let digest = Sha256::digest(input.as_bytes());
    let mut out = String::with_capacity(16);
    for b in &digest[..8] {
        out.push_str(&format!("{b:02x}"));
    }
    out
}

fn device_name() -> String {
    let host = gethostname::gethostname().to_string_lossy().into_owned();
    if host.is_empty() {
        "ZapWin (Windows)".to_owned()
    } else {
        format!("ZapWin ({host})")
    }
}

fn ext_for_mime(mime: &str, fallback_name: Option<&str>) -> String {
    if let Some(name) = fallback_name {
        if let Some(ext) = Path::new(name).extension().and_then(|e| e.to_str()) {
            let clean: String = ext.chars().filter(|c| c.is_ascii_alphanumeric()).collect();
            if !clean.is_empty() {
                return clean.to_lowercase();
            }
        }
    }
    let base = mime.split(';').next().unwrap_or(mime).trim();
    match base {
        "image/jpeg" | "image/jpg" => "jpg",
        "image/png" => "png",
        "image/webp" => "webp",
        "image/gif" => "gif",
        "video/mp4" => "mp4",
        "audio/ogg" => "ogg",
        "audio/mpeg" => "mp3",
        "audio/mp4" | "audio/m4a" => "m4a",
        "application/pdf" => "pdf",
        "text/plain" => "txt",
        _ => "bin",
    }
    .to_owned()
}

struct PreparedImage {
    jpeg_bytes: Vec<u8>,
    width: u32,
    height: u32,
    jpeg_thumbnail: Vec<u8>,
}

/// Decodes any supported image (JPEG, PNG, BMP, WebP, GIF), composites transparency onto white,
/// scales oversized inputs to <=2048px, and encodes a baseline WhatsApp-compatible JPEG + thumbnail.
fn prepare_image_for_whatsapp(raw_bytes: &[u8]) -> Result<PreparedImage, String> {
    use image::codecs::jpeg::JpegEncoder;
    use image::imageops::FilterType;
    use image::{DynamicImage, GenericImageView, Rgb, RgbImage};

    let decoded = image::load_from_memory(raw_bytes)
        .map_err(|e| format!("Formato de imagen no válido: {e}"))?;
    let (orig_w, orig_h) = decoded.dimensions();
    let max_dim = 2048u32;
    let resized = if orig_w > max_dim || orig_h > max_dim {
        decoded.resize(max_dim, max_dim, FilterType::Lanczos3)
    } else {
        decoded
    };
    let (width, height) = resized.dimensions();

    // Flatten alpha channel onto white so transparent PNG/WebP screenshots never turn black in JPEG
    let rgba = resized.to_rgba8();
    let mut rgb = RgbImage::new(width, height);
    for (x, y, px) in rgba.enumerate_pixels() {
        let a = px[3] as u32;
        if a == 255 {
            rgb.put_pixel(x, y, Rgb([px[0], px[1], px[2]]));
        } else {
            let inv = 255 - a;
            let r = ((px[0] as u32 * a + 255 * inv) / 255) as u8;
            let g = ((px[1] as u32 * a + 255 * inv) / 255) as u8;
            let b = ((px[2] as u32 * a + 255 * inv) / 255) as u8;
            rgb.put_pixel(x, y, Rgb([r, g, b]));
        }
    }

    let mut jpeg_bytes = Vec::with_capacity((width as usize * height as usize) / 4);
    {
        let mut enc = JpegEncoder::new_with_quality(&mut jpeg_bytes, 85);
        enc.encode_image(&rgb)
            .map_err(|e| format!("Error codificando JPEG: {e}"))?;
    }

    let thumb_rgb = DynamicImage::ImageRgb8(rgb)
        .resize(200, 200, FilterType::Triangle)
        .to_rgb8();
    let mut jpeg_thumbnail = Vec::with_capacity(6 * 1024);
    {
        let mut enc = JpegEncoder::new_with_quality(&mut jpeg_thumbnail, 60);
        let _ = enc.encode_image(&thumb_rgb);
    }

    Ok(PreparedImage {
        jpeg_bytes,
        width,
        height,
        jpeg_thumbnail,
    })
}

struct PreparedVideo {
    mp4_bytes: Vec<u8>,
    width: Option<u32>,
    height: Option<u32>,
    duration_secs: Option<u32>,
    jpeg_thumbnail: Option<Vec<u8>>,
}

fn parse_ffmpeg_duration_secs(stderr: &str) -> Option<u32> {
    let idx = stderr.find("Duration: ")?;
    let rest = &stderr[idx + 10..];
    let end = rest.find(',')?;
    let parts: Vec<&str> = rest[..end].trim().split(':').collect();
    if parts.len() != 3 {
        return None;
    }
    let h: f64 = parts[0].parse().ok()?;
    let m: f64 = parts[1].parse().ok()?;
    let s: f64 = parts[2].parse().ok()?;
    let total = (h * 3600.0 + m * 60.0 + s).round() as u32;
    Some(total.max(1))
}

fn parse_ffmpeg_dimensions(stderr: &str) -> Option<(u32, u32)> {
    for line in stderr.lines() {
        if !line.contains("Video:") {
            continue;
        }
        for token in line.split(|c: char| c == ',' || c == ' ') {
            if let Some((ws, hs)) = token.split_once('x') {
                if !ws.is_empty()
                    && !hs.is_empty()
                    && ws.bytes().all(|b| b.is_ascii_digit())
                    && hs.bytes().all(|b| b.is_ascii_digit())
                {
                    if let (Ok(w), Ok(h)) = (ws.parse::<u32>(), hs.parse::<u32>()) {
                        if w >= 16 && h >= 16 && w <= 8192 && h <= 8192 {
                            return Some((w, h));
                        }
                    }
                }
            }
        }
    }
    None
}

/// Ensures outgoing videos and GIFs are WhatsApp-compatible H.264/AAC MP4 (`video/mp4`)
/// with real `width`, `height`, `duration_secs`, and `jpeg_thumbnail`.
fn prepare_video_for_whatsapp(
    path: &Path,
    force_gif_mp4: bool,
    hint_duration: Option<u32>,
) -> Result<PreparedVideo, String> {
    let orig_bytes = std::fs::read(path).map_err(|e| format!("No se pudo leer el vídeo: {e}"))?;
    let is_mp4_header = orig_bytes.len() >= 12 && &orig_bytes[4..8] == b"ftyp";
    let ext_lower = path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();
    let is_mp4_ext = ext_lower == "mp4" || ext_lower == "m4v";

    let Some(ffmpeg) = find_ffmpeg() else {
        if force_gif_mp4 && !is_mp4_header {
            return Err("Se necesita ffmpeg.exe para convertir archivos GIF a formato de WhatsApp.".to_owned());
        }
        return Ok(PreparedVideo {
            mp4_bytes: orig_bytes,
            width: None,
            height: None,
            duration_secs: hint_duration,
            jpeg_thumbnail: None,
        });
    };

    let work_dir = real_ffmpeg_temp_dir();
    let _ = std::fs::create_dir_all(&work_dir);
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);

    // Stage source into non-MSIX temp if ffmpeg can't read virtualized paths directly
    let staged_src = work_dir.join(format!("vid_in_{stamp}.{}", if ext_lower.is_empty() { "bin" } else { &ext_lower }));
    let _ = std::fs::write(&staged_src, &orig_bytes);

    let needs_transcode = force_gif_mp4 && !is_mp4_header || (!is_mp4_ext && !is_mp4_header);
    let mut final_video_path = staged_src.clone();
    let mut transcoded_path: Option<PathBuf> = None;

    if needs_transcode {
        let out_mp4 = work_dir.join(format!("vid_out_{stamp}.mp4"));
        let mut cmd = std::process::Command::new(&ffmpeg);
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x0800_0000);
        }
        cmd.arg("-y")
            .arg("-i")
            .arg(&staged_src)
            .arg("-c:v")
            .arg("libx264")
            .arg("-preset")
            .arg("veryfast")
            .arg("-crf")
            .arg("23")
            .arg("-pix_fmt")
            .arg("yuv420p")
            .arg("-vf")
            .arg("scale='min(1280,trunc(iw/2)*2)':-2")
            .arg("-movflags")
            .arg("+faststart");
        if force_gif_mp4 {
            cmd.arg("-an");
        } else {
            cmd.arg("-c:a").arg("aac").arg("-b:a").arg("128k");
        }
        cmd.arg(&out_mp4);
        if let Ok(out) = cmd.output() {
            if out.status.success() && out_mp4.exists() {
                final_video_path = out_mp4.clone();
                transcoded_path = Some(out_mp4);
            } else if force_gif_mp4 && !is_mp4_header {
                let _ = std::fs::remove_file(&staged_src);
                return Err("No se pudo convertir el GIF a MP4 compatible con WhatsApp.".to_owned());
            }
        }
    }

    // Extract first-frame JPEG thumbnail + probe duration/dimensions from ffmpeg stderr
    let thumb_path = work_dir.join(format!("vid_thumb_{stamp}.jpg"));
    let mut probe_stderr = String::new();
    for seek in ["0.1", "0"] {
        let mut cmd = std::process::Command::new(&ffmpeg);
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x0800_0000);
        }
        cmd.arg("-y")
            .arg("-ss")
            .arg(seek)
            .arg("-i")
            .arg(&final_video_path)
            .arg("-vframes")
            .arg("1")
            .arg("-q:v")
            .arg("6")
            .arg("-vf")
            .arg("scale='min(240,iw)':-2")
            .arg(&thumb_path);
        if let Ok(out) = cmd.output() {
            probe_stderr = String::from_utf8_lossy(&out.stderr).into_owned();
            if thumb_path.exists() && std::fs::metadata(&thumb_path).map(|m| m.len() > 64).unwrap_or(false) {
                break;
            }
        }
    }

    let jpeg_thumbnail = std::fs::read(&thumb_path).ok().filter(|b| b.len() > 64);
    let mut dims = parse_ffmpeg_dimensions(&probe_stderr);
    if dims.is_none() {
        if let Some(ref tb) = jpeg_thumbnail {
            if let Ok(img) = image::load_from_memory(tb) {
                dims = Some((img.width(), img.height()));
            }
        }
    }
    let duration_secs = hint_duration
        .filter(|&d| d > 0)
        .or_else(|| parse_ffmpeg_duration_secs(&probe_stderr));
    let mp4_bytes = if let Some(ref tp) = transcoded_path {
        std::fs::read(tp).unwrap_or(orig_bytes)
    } else {
        orig_bytes
    };

    let _ = std::fs::remove_file(&staged_src);
    if let Some(tp) = transcoded_path {
        let _ = std::fs::remove_file(tp);
    }
    let _ = std::fs::remove_file(&thumb_path);

    Ok(PreparedVideo {
        mp4_bytes,
        width: dims.map(|(w, _)| w),
        height: dims.map(|(_, h)| h),
        duration_secs,
        jpeg_thumbnail,
    })
}

struct PreparedVoice {
    ogg_bytes: Vec<u8>,
    mime: String,
    duration_secs: u32,
    waveform: Vec<u8>,
}

fn compute_audio_waveform(ffmpeg: &Path, input_path: &Path) -> Option<Vec<u8>> {
    let mut cmd = std::process::Command::new(ffmpeg);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x0800_0000);
    }
    cmd.arg("-i")
        .arg(input_path)
        .arg("-ac")
        .arg("1")
        .arg("-ar")
        .arg("8000")
        .arg("-f")
        .arg("s16le")
        .arg("pipe:1");
    let out = cmd.output().ok()?;
    if !out.status.success() || out.stdout.len() < 128 {
        return None;
    }
    let sample_count = out.stdout.len() / 2;
    let buckets = 64usize;
    let step = (sample_count / buckets).max(1);
    let mut peaks = Vec::with_capacity(buckets);
    let mut max_rms = 1.0f64;
    for b in 0..buckets {
        let start = (b * step).min(sample_count);
        let end = ((b + 1) * step).min(sample_count);
        if start >= end {
            peaks.push(0.0f64);
            continue;
        }
        let mut sum_sq = 0.0f64;
        for i in start..end {
            let s = i16::from_le_bytes([out.stdout[i * 2], out.stdout[i * 2 + 1]]) as f64 / 32768.0;
            sum_sq += s * s;
        }
        let rms = (sum_sq / (end - start) as f64).sqrt();
        if rms > max_rms {
            max_rms = rms;
        }
        peaks.push(rms);
    }
    let scale = if max_rms > 0.01 { 96.0 / max_rms } else { 1.0 };
    Some(
        peaks
            .into_iter()
            .map(|v| (v * scale).round().clamp(4.0, 100.0) as u8)
            .collect(),
    )
}

/// Ensures outgoing voice notes are WhatsApp-native OGG/Opus (`audio/ogg; codecs=opus`)
/// with a real 64-byte waveform so iOS and Android render and play them reliably.
fn prepare_voice_for_whatsapp(path: &Path, hint_duration: u32) -> Result<PreparedVoice, String> {
    let orig_bytes = std::fs::read(path).map_err(|e| format!("No se pudo leer la nota de voz: {e}"))?;
    let is_ogg = orig_bytes.len() >= 4 && &orig_bytes[0..4] == b"OggS";
    let fallback_wave = (0..64u8)
        .map(|i| {
            let t = i as f64 / 63.0;
            let env = (t * std::f64::consts::PI).sin();
            (18.0 + 52.0 * env).round() as u8
        })
        .collect::<Vec<u8>>();

    let Some(ffmpeg) = find_ffmpeg() else {
        return Ok(PreparedVoice {
            mime: if is_ogg {
                "audio/ogg; codecs=opus".to_owned()
            } else {
                "audio/mp4".to_owned()
            },
            ogg_bytes: orig_bytes,
            duration_secs: hint_duration.max(1),
            waveform: fallback_wave,
        });
    };

    let work_dir = real_ffmpeg_temp_dir();
    let _ = std::fs::create_dir_all(&work_dir);
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("bin");
    let staged_src = work_dir.join(format!("voice_in_{stamp}.{ext}"));
    let _ = std::fs::write(&staged_src, &orig_bytes);

    let mut out_bytes = orig_bytes;
    let mut mime = if is_ogg {
        "audio/ogg; codecs=opus".to_owned()
    } else {
        "audio/mp4".to_owned()
    };
    let mut final_path = staged_src.clone();
    let mut encoded_ogg: Option<PathBuf> = None;

    if !is_ogg {
        let dst = work_dir.join(format!("voice_out_{stamp}.ogg"));
        let mut cmd = std::process::Command::new(&ffmpeg);
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x0800_0000);
        }
        cmd.arg("-y")
            .arg("-i")
            .arg(&staged_src)
            .arg("-vn")
            .arg("-c:a")
            .arg("libopus")
            .arg("-b:a")
            .arg("32k")
            .arg("-vbr")
            .arg("on")
            .arg("-application")
            .arg("voip")
            .arg("-ar")
            .arg("48000")
            .arg("-ac")
            .arg("1")
            .arg(&dst);
        if let Ok(out) = cmd.output() {
            if out.status.success() && dst.exists() {
                if let Ok(b) = std::fs::read(&dst) {
                    if b.len() >= 4 && &b[0..4] == b"OggS" {
                        out_bytes = b;
                        mime = "audio/ogg; codecs=opus".to_owned();
                        final_path = dst.clone();
                        encoded_ogg = Some(dst);
                    }
                }
            }
        }
    }

    let waveform = compute_audio_waveform(&ffmpeg, &final_path).unwrap_or(fallback_wave);
    let _ = std::fs::remove_file(&staged_src);
    if let Some(ep) = encoded_ogg {
        let _ = std::fs::remove_file(ep);
    }

    Ok(PreparedVoice {
        ogg_bytes: out_bytes,
        mime,
        duration_secs: hint_duration.max(1),
        waveform,
    })
}

fn persist_outgoing_media(
    data_dir: &Path,
    chat_id: &str,
    msg_id: &str,
    ext: &str,
    bytes: &[u8],
) -> Option<String> {
    let media_dir = data_dir.join("media").join(short_hash(chat_id));
    std::fs::create_dir_all(&media_dir).ok()?;
    let clean_id: String = msg_id
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
        .collect();
    let target = media_dir.join(format!("{clean_id}.{ext}"));
    std::fs::write(&target, bytes).ok()?;
    Some(target.to_string_lossy().into_owned())
}

/// Detects WhatsApp dual-upload / HD / motion-photo companion child messages
/// (`associated_child_message` paired with `message_context_info.message_association`).
/// Returns `Some((parent_message_id, is_hd_media_upgrade))` so they NEVER spawn a duplicate bubble.
fn extract_dual_upload_parent_id(msg: &wa::Message) -> Option<(String, bool)> {
    use wa::message_association::AssociationType;
    let base = msg.get_base_message();
    let assoc = msg
        .message_context_info
        .as_option()
        .or_else(|| base.message_context_info.as_option())
        .and_then(|c| c.message_association.as_option())?;
    let is_hd_upgrade = matches!(
        assoc.association_type,
        Some(
            AssociationType::HD_IMAGE_DUAL_UPLOAD
                | AssociationType::ORIGINAL_IMAGE_DUAL_UPLOAD
                | AssociationType::HD_VIDEO_DUAL_UPLOAD
                | AssociationType::ORIGINAL_VIDEO_DUAL_UPLOAD
        )
    );
    let is_companion_dup = is_hd_upgrade
        || matches!(
            assoc.association_type,
            Some(
                AssociationType::MOTION_PHOTO
                    | AssociationType::HEVC_VIDEO_DUAL_UPLOAD
                    | AssociationType::AV1_VIDEO_DUAL_UPLOAD
                    | AssociationType::STREAMED_HD_VIDEO_DUAL_UPLOAD
                    | AssociationType::EVENT_COVER_IMAGE
                    | AssociationType::STICKER_ANNOTATION
            )
        );
    if !is_companion_dup {
        return None;
    }
    let parent_id = assoc
        .parent_message_key
        .as_option()
        .and_then(|k| k.id.as_deref())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_owned)
        .unwrap_or_default();
    Some((parent_id, is_hd_upgrade))
}

fn extract_poll_secret(msg: &wa::Message, poll: &wa::message::PollCreationMessage) -> Option<Vec<u8>> {
    let base = msg.get_base_message();
    msg.message_context_info
        .as_option()
        .or(base.message_context_info.as_option())
        .and_then(|c| c.message_secret.as_deref())
        .or(poll.enc_key.as_deref())
        .filter(|s| s.len() == 32)
        .map(|s| s.to_vec())
}

fn unwrap_message_layers<'a>(mut msg: &'a wa::Message) -> &'a wa::Message {
    for _ in 0..4 {
        let base = msg.get_base_message();
        let next = base
            .associated_child_message
            .as_option()
            .and_then(|f| f.message.as_option())
            .or_else(|| base.status_mention_message.as_option().and_then(|f| f.message.as_option()))
            .or_else(|| base.group_status_mention_message.as_option().and_then(|f| f.message.as_option()))
            .or_else(|| base.status_add_yours.as_option().and_then(|f| f.message.as_option()))
            .or_else(|| base.group_status_message.as_option().and_then(|f| f.message.as_option()))
            .or_else(|| base.group_status_message_v2.as_option().and_then(|f| f.message.as_option()));
        if let Some(inner) = next {
            msg = inner;
        } else {
            return base;
        }
    }
    msg.get_base_message()
}

fn extract_message(msg: &wa::Message) -> Option<ExtractedMessage> {
    if extract_dual_upload_parent_id(msg).is_some() {
        return None;
    }
    let base = unwrap_message_layers(msg);

    if let Some(conv) = &base.conversation {
        if !conv.is_empty() {
            return Some(ExtractedMessage {
                text: conv.clone(),
                kind: "text".to_owned(),
                quoted: None,
                media_mime: None,
                media_filename: None,
                media_size: None,
                media_duration_secs: None,
                has_downloadable_media: false,
                poll: None,
                latitude: None,
                longitude: None,
                location_name: None,
                location_address: None,
                background_argb: None,
            });
        }
    }

    if let Some(ext) = base.extended_text_message.as_option() {
        let text = ext.text.clone().unwrap_or_default();
        let quoted = ext.context_info.as_option().and_then(extract_quoted);
        if !text.is_empty() || quoted.is_some() {
            return Some(ExtractedMessage {
                text,
                kind: "text".to_owned(),
                quoted,
                media_mime: None,
                media_filename: None,
                media_size: None,
                media_duration_secs: None,
                has_downloadable_media: false,
                poll: None,
                latitude: None,
                longitude: None,
                location_name: None,
                location_address: None,
                background_argb: ext.background_argb,
            });
        }
    }

    if let Some(img) = base.image_message.as_option() {
        let cap = img.caption.clone().unwrap_or_default();
        let quoted = img.context_info.as_option().and_then(extract_quoted);
        return Some(ExtractedMessage {
            text: if cap.is_empty() { "📷 Foto".to_owned() } else { cap },
            kind: "image".to_owned(),
            quoted,
            media_mime: img.mimetype.clone().or_else(|| Some("image/jpeg".to_owned())),
            media_filename: None,
            media_size: img.file_length,
            media_duration_secs: None,
            has_downloadable_media: true,
            poll: None,
            latitude: None,
            longitude: None,
            location_name: None,
            location_address: None,
            background_argb: None,
        });
    }

    if let Some(vid) = base.video_message.as_option() {
        let cap = vid.caption.clone().unwrap_or_default();
        let quoted = vid.context_info.as_option().and_then(extract_quoted);
        let is_gif = vid.gif_playback.unwrap_or(false);
        return Some(ExtractedMessage {
            text: if cap.is_empty() {
                if is_gif {
                    "🎞️ GIF".to_owned()
                } else if let Some(s) = vid.seconds.filter(|&s| s > 0) {
                    format!("🎬 Vídeo ({}:{:02})", s / 60, s % 60)
                } else {
                    "🎬 Vídeo".to_owned()
                }
            } else {
                cap
            },
            kind: if is_gif { "gif" } else { "video" }.to_owned(),
            quoted,
            media_mime: vid.mimetype.clone().or_else(|| Some("video/mp4".to_owned())),
            media_filename: None,
            media_size: vid.file_length,
            media_duration_secs: vid.seconds,
            has_downloadable_media: true,
            poll: None,
            latitude: None,
            longitude: None,
            location_name: None,
            location_address: None,
            background_argb: None,
        });
    }

    if let Some(aud) = base.audio_message.as_option() {
        let is_voice = aud.ptt.unwrap_or(false);
        return Some(ExtractedMessage {
            text: if is_voice {
                if let Some(s) = aud.seconds.filter(|&s| s > 0) {
                    format!("🎤 Nota de voz ({}:{:02})", s / 60, s % 60)
                } else {
                    "🎤 Nota de voz".to_owned()
                }
            } else {
                "🎵 Audio".to_owned()
            },
            kind: if is_voice { "voice" } else { "audio" }.to_owned(),
            quoted: aud.context_info.as_option().and_then(extract_quoted),
            media_mime: aud.mimetype.clone().or_else(|| Some("audio/ogg".to_owned())),
            media_filename: None,
            media_size: aud.file_length,
            media_duration_secs: aud.seconds,
            has_downloadable_media: true,
            poll: None,
            latitude: None,
            longitude: None,
            location_name: None,
            location_address: None,
            background_argb: None,
        });
    }

    if let Some(doc) = base.document_message.as_option() {
        let name = doc
            .file_name
            .clone()
            .or_else(|| doc.title.clone())
            .unwrap_or_else(|| "Documento".to_owned());
        let cap = doc.caption.clone().unwrap_or_default();
        return Some(ExtractedMessage {
            text: if cap.is_empty() { name.clone() } else { cap },
            kind: "document".to_owned(),
            quoted: doc.context_info.as_option().and_then(extract_quoted),
            media_mime: doc.mimetype.clone(),
            media_filename: Some(name),
            media_size: doc.file_length,
            media_duration_secs: None,
            has_downloadable_media: true,
            poll: None,
            latitude: None,
            longitude: None,
            location_name: None,
            location_address: None,
            background_argb: None,
        });
    }

    if let Some(st) = base.sticker_message.as_option() {
        let audio_secs = match st.audio.as_ref() {
            Some(wa::message::sticker_message::Audio::AudioMessage(aud)) => aud.seconds,
            _ => None,
        };
        let has_audio = matches!(
            st.audio.as_ref(),
            Some(wa::message::sticker_message::Audio::AudioMessage(_))
        );
        return Some(ExtractedMessage {
            text: if has_audio {
                "🔊 Sticker con audio".to_owned()
            } else {
                "✨ Sticker".to_owned()
            },
            kind: "sticker".to_owned(),
            quoted: st.context_info.as_option().and_then(extract_quoted),
            media_mime: st.mimetype.clone().or_else(|| Some("image/webp".to_owned())),
            media_filename: None,
            media_size: st.file_length,
            media_duration_secs: audio_secs,
            has_downloadable_media: true,
            poll: None,
            latitude: None,
            longitude: None,
            location_name: None,
            location_address: None,
            background_argb: None,
        });
    }

    if let Some(loc) = base.location_message.as_option() {
        let lat = loc.degrees_latitude.unwrap_or(0.0);
        let lng = loc.degrees_longitude.unwrap_or(0.0);
        let name = loc.name.clone().filter(|s| !s.trim().is_empty());
        let address = loc.address.clone().filter(|s| !s.trim().is_empty());
        let label = name
            .clone()
            .or_else(|| address.clone())
            .unwrap_or_else(|| format!("{lat:.5}, {lng:.5}"));
        return Some(ExtractedMessage {
            text: format!("📍 {label}"),
            kind: "location".to_owned(),
            quoted: loc.context_info.as_option().and_then(extract_quoted),
            media_mime: None,
            media_filename: None,
            media_size: None,
            media_duration_secs: None,
            has_downloadable_media: false,
            poll: None,
            latitude: Some(lat),
            longitude: Some(lng),
            location_name: name,
            location_address: address,
            background_argb: None,
        });
    }

    if let Some(live) = base.live_location_message.as_option() {
        let lat = live.degrees_latitude.unwrap_or(0.0);
        let lng = live.degrees_longitude.unwrap_or(0.0);
        let cap = live.caption.clone().filter(|s| !s.trim().is_empty());
        let label = cap
            .clone()
            .unwrap_or_else(|| format!("Ubicación en tiempo real ({lat:.5}, {lng:.5})"));
        return Some(ExtractedMessage {
            text: format!("📍 {label}"),
            kind: "location".to_owned(),
            quoted: live.context_info.as_option().and_then(extract_quoted),
            media_mime: None,
            media_filename: None,
            media_size: None,
            media_duration_secs: None,
            has_downloadable_media: false,
            poll: None,
            latitude: Some(lat),
            longitude: Some(lng),
            location_name: Some(cap.unwrap_or_else(|| "Ubicación en tiempo real".to_owned())),
            location_address: None,
            background_argb: None,
        });
    }

    let poll_proto = base
        .poll_creation_message
        .as_option()
        .or(base.poll_creation_message_v2.as_option())
        .or(base.poll_creation_message_v3.as_option())
        .or(base.poll_creation_message_v5.as_option())
        .or(base.poll_creation_message_v6.as_option())
        .or_else(|| {
            base.poll_creation_message_v4
                .as_option()
                .and_then(|f| f.message.as_option())
                .and_then(|m| {
                    m.poll_creation_message
                        .as_option()
                        .or(m.poll_creation_message_v2.as_option())
                        .or(m.poll_creation_message_v3.as_option())
                        .or(m.poll_creation_message_v5.as_option())
                        .or(m.poll_creation_message_v6.as_option())
                })
        });

    if let Some(poll) = poll_proto {
        let question = poll.name.clone().unwrap_or_else(|| "Encuesta".to_owned());
        let options: Vec<String> = poll
            .options
            .iter()
            .filter_map(|o| o.option_name.clone())
            .collect();
        let allow_multiple = poll.selectable_options_count.unwrap_or(0) != 1;
        let secret = extract_poll_secret(msg, poll);
        let stored = StoredPoll {
            question: question.clone(),
            allow_multiple,
            options,
            votes: HashMap::new(),
        };
        return Some(ExtractedMessage {
            text: format!("📊 {question}"),
            kind: "poll".to_owned(),
            quoted: None,
            media_mime: None,
            media_filename: None,
            media_size: None,
            media_duration_secs: None,
            has_downloadable_media: false,
            poll: Some((stored, secret)),
            latitude: None,
            longitude: None,
            location_name: None,
            location_address: None,
            background_argb: None,
        });
    }

    if let Some(contact) = base.contact_message.as_option() {
        let name = contact
            .display_name
            .clone()
            .filter(|s| !s.trim().is_empty())
            .unwrap_or_else(|| "Contacto".to_owned());
        let phone = contact
            .vcard
            .as_deref()
            .and_then(extract_vcard_phone);
        let text = match phone {
            Some(p) => format!("👤 {name}\n{p}"),
            None => format!("👤 {name}"),
        };
        return Some(ExtractedMessage {
            text,
            kind: "text".to_owned(),
            quoted: contact.context_info.as_option().and_then(extract_quoted),
            media_mime: None,
            media_filename: None,
            media_size: None,
            media_duration_secs: None,
            has_downloadable_media: false,
            poll: None,
            latitude: None,
            longitude: None,
            location_name: None,
            location_address: None,
            background_argb: None,
        });
    }

    if let Some(arr) = base.contacts_array_message.as_option() {
        let names: Vec<String> = arr
            .contacts
            .iter()
            .filter_map(|c| c.display_name.clone().filter(|s| !s.trim().is_empty()))
            .take(5)
            .collect();
        let summary = if !names.is_empty() {
            format!("👥 Contactos: {}", names.join(", "))
        } else if let Some(d) = arr.display_name.clone().filter(|s| !s.trim().is_empty()) {
            format!("👥 {d}")
        } else {
            format!("👥 {} contactos", arr.contacts.len())
        };
        return Some(ExtractedMessage {
            text: summary,
            kind: "text".to_owned(),
            quoted: arr.context_info.as_option().and_then(extract_quoted),
            media_mime: None,
            media_filename: None,
            media_size: None,
            media_duration_secs: None,
            has_downloadable_media: false,
            poll: None,
            latitude: None,
            longitude: None,
            location_name: None,
            location_address: None,
            background_argb: None,
        });
    }

    None
}

fn extract_vcard_phone(vcard: &str) -> Option<String> {
    for line in vcard.lines() {
        let trimmed = line.trim();
        let upper = trimmed.to_ascii_uppercase();
        if upper.starts_with("TEL") {
            if let Some((_, val)) = trimmed.split_once(':') {
                let phone = val.trim();
                if !phone.is_empty() {
                    return Some(phone.to_owned());
                }
            }
        }
    }
    None
}

fn extract_quoted(ctx: &wa::ContextInfo) -> Option<QuotedDto> {
    let id = ctx.stanza_id.clone().filter(|s| !s.is_empty())?;
    let sender = ctx
        .participant
        .as_deref()
        .map(|p| normalize_jid(p, "s.whatsapp.net"))
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| "Mensaje".to_owned());
    let text = ctx
        .quoted_message
        .as_option()
        .and_then(extract_message)
        .map(|m| m.text)
        .unwrap_or_else(|| "Mensaje citado".to_owned());
    Some(QuotedDto {
        id,
        sender_name: sender,
        text,
    })
}

fn is_mute_action_active(muted: Option<bool>, mute_end_timestamp: Option<i64>) -> bool {
    if !muted.unwrap_or(false) {
        return false;
    }
    match mute_end_timestamp {
        None | Some(-1) => true,
        Some(0) => false,
        Some(ts) if ts < 0 => true,
        Some(ts) => {
            let expiry_secs = if ts > 10_000_000_000 { ts / 1000 } else { ts };
            expiry_secs > now_unix()
        }
    }
}

fn is_history_mute_active(mute_end_time: Option<u64>) -> bool {
    let Some(raw) = mute_end_time else {
        return false;
    };
    if raw == 0 {
        return false;
    }
    let signed = raw as i64;
    if signed < 0 {
        return true;
    }
    let expiry_secs = if signed > 10_000_000_000 { signed / 1000 } else { signed };
    expiry_secs > now_unix()
}

fn save_inline_jpeg_thumbnail(
    msg: &wa::Message,
    data_dir: &Path,
    chat_id: &str,
    message_id: &str,
) -> Option<String> {
    let base = msg.get_base_message();
    let thumb_bytes = base
        .image_message
        .as_option()
        .and_then(|m| m.jpeg_thumbnail.as_deref())
        .or_else(|| base.video_message.as_option().and_then(|m| m.jpeg_thumbnail.as_deref()))
        .or_else(|| base.document_message.as_option().and_then(|m| m.jpeg_thumbnail.as_deref()))
        .or_else(|| base.location_message.as_option().and_then(|m| m.jpeg_thumbnail.as_deref()))?;
    if thumb_bytes.len() < 32 {
        return None;
    }
    let media_dir = data_dir.join("media").join(short_hash(chat_id));
    if std::fs::create_dir_all(&media_dir).is_err() {
        return None;
    }
    let clean_id: String = message_id
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
        .collect();
    let target = media_dir.join(format!("{clean_id}_thumb.jpg"));
    if target.exists() {
        return Some(target.to_string_lossy().into_owned());
    }
    if std::fs::write(&target, thumb_bytes).is_ok() {
        Some(target.to_string_lossy().into_owned())
    } else {
        None
    }
}

fn save_location_jpeg_thumbnail(
    msg: &wa::Message,
    data_dir: &Path,
    chat_id: &str,
    message_id: &str,
) -> Option<String> {
    let base = msg.get_base_message();
    let thumb_bytes = base
        .location_message
        .as_option()
        .and_then(|m| m.jpeg_thumbnail.as_deref())
        .or_else(|| {
            base.live_location_message
                .as_option()
                .and_then(|m| m.jpeg_thumbnail.as_deref())
        })?;
    if thumb_bytes.len() < 32 {
        return None;
    }
    let media_dir = data_dir.join("media").join(short_hash(chat_id));
    if std::fs::create_dir_all(&media_dir).is_err() {
        return None;
    }
    let clean_id: String = message_id
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
        .collect();
    let target = media_dir.join(format!("{clean_id}_loc.jpg"));
    if std::fs::write(&target, thumb_bytes).is_ok() {
        Some(target.to_string_lossy().into_owned())
    } else {
        None
    }
}

fn extract_link_preview(
    msg: &wa::Message,
    data_dir: &Path,
    chat_id: &str,
    message_id: &str,
) -> (Option<String>, Option<String>, Option<String>, Option<String>) {
    let base = msg.get_base_message();
    let Some(ext) = base.extended_text_message.as_option() else {
        return (None, None, None, None);
    };
    let title = ext
        .title
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_owned);
    let description = ext
        .description
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_owned);
    let url = ext
        .matched_text
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_owned);
    if title.is_none() && description.is_none() && url.is_none() {
        return (None, None, None, None);
    }
    let thumb_path = ext
        .jpeg_thumbnail
        .as_deref()
        .filter(|b| b.len() >= 32)
        .and_then(|bytes| {
            let media_dir = data_dir.join("media").join(short_hash(chat_id));
            std::fs::create_dir_all(&media_dir).ok()?;
            let clean_id: String = message_id
                .chars()
                .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
                .collect();
            let target = media_dir.join(format!("{clean_id}_link.jpg"));
            std::fs::write(&target, bytes).ok()?;
            Some(target.to_string_lossy().into_owned())
        });
    (title, description, url, thumb_path)
}

fn wrap_view_once(mut inner: wa::Message, is_audio: bool) -> wa::Message {
    if let Some(im) = inner.image_message.as_option_mut() {
        im.view_once = Some(true);
    }
    if let Some(vm) = inner.video_message.as_option_mut() {
        vm.view_once = Some(true);
    }
    if let Some(am) = inner.audio_message.as_option_mut() {
        am.view_once = Some(true);
    }
    let mut fp = wa::message::FutureProofMessage::default();
    fp.message = MessageField::some(inner);
    let mut wrapper = wa::Message::default();
    if is_audio {
        wrapper.view_once_message_v2_extension = MessageField::some(fp);
    } else {
        wrapper.view_once_message_v2 = MessageField::some(fp);
    }
    wrapper
}

fn extract_any_context_info(msg: &wa::Message) -> Option<&wa::ContextInfo> {
    let base = msg.get_base_message();
    base.extended_text_message
        .as_option()
        .and_then(|m| m.context_info.as_option())
        .or_else(|| base.image_message.as_option().and_then(|m| m.context_info.as_option()))
        .or_else(|| base.video_message.as_option().and_then(|m| m.context_info.as_option()))
        .or_else(|| base.audio_message.as_option().and_then(|m| m.context_info.as_option()))
        .or_else(|| base.document_message.as_option().and_then(|m| m.context_info.as_option()))
        .or_else(|| base.sticker_message.as_option().and_then(|m| m.context_info.as_option()))
        .or_else(|| base.location_message.as_option().and_then(|m| m.context_info.as_option()))
        .or_else(|| base.contact_message.as_option().and_then(|m| m.context_info.as_option()))
        .or_else(|| base.contacts_array_message.as_option().and_then(|m| m.context_info.as_option()))
}

fn extract_mentioned_jids(msg: &wa::Message) -> Vec<String> {
    extract_any_context_info(msg)
        .map(|c| c.mentioned_jid.clone())
        .unwrap_or_default()
}

fn strip_device_from_jid(jid: &str) -> String {
    if let Some((user_part, server)) = jid.split_once('@') {
        let bare_user = user_part.split(':').next().unwrap_or(user_part);
        format!("{bare_user}@{server}")
    } else {
        jid.to_owned()
    }
}

fn prefer_lid_jid(archive: &Archive, raw_jid: &str) -> String {
    let stripped = strip_device_from_jid(raw_jid);
    if stripped.ends_with("@lid") {
        return stripped;
    }
    for alias in archive.related_jids(&stripped) {
        let clean = strip_device_from_jid(&alias);
        if clean.ends_with("@lid") {
            return clean;
        }
    }
    stripped
}

fn clear_everyone_mention_flag(ctx: &mut wa::ContextInfo) {
    if let Some(flags) = ctx.non_jid_mentions {
        let cleared = flags & !1u32;
        ctx.non_jid_mentions = if cleared == 0 { None } else { Some(cleared) };
    }
}

fn collect_jid_candidates(
    archive: &Archive,
    me_jid: Option<&str>,
    me_lid: Option<&str>,
    raw_jid: &str,
) -> Vec<Jid> {
    let mut strings: Vec<String> = Vec::new();
    let mut push_unique = |s: String| {
        let clean = strip_device_from_jid(&s);
        if !clean.is_empty() && clean != "me" && !strings.iter().any(|x| x == &clean) {
            strings.push(clean);
        }
    };

    let stripped_raw = strip_device_from_jid(raw_jid);
    let is_self = raw_jid == "me"
        || raw_jid.is_empty()
        || me_jid.is_some_and(|m| strip_device_from_jid(m) == stripped_raw)
        || me_lid.is_some_and(|l| strip_device_from_jid(l) == stripped_raw);

    if is_self {
        if let Some(l) = me_lid.filter(|s| !s.is_empty()) {
            push_unique(l.to_owned());
        }
        if let Some(m) = me_jid.filter(|s| !s.is_empty()) {
            for alias in archive.related_jids(&strip_device_from_jid(m)) {
                if alias.ends_with("@lid") {
                    push_unique(alias);
                }
            }
            push_unique(m.to_owned());
        }
    } else {
        let aliases = archive.related_jids(&stripped_raw);
        for alias in &aliases {
            if alias.ends_with("@lid") {
                push_unique(alias.clone());
            }
        }
        push_unique(stripped_raw);
        for alias in aliases {
            push_unique(alias);
        }
    }

    strings.into_iter().filter_map(|s| s.parse::<Jid>().ok()).collect()
}

fn parse_call_link_token(raw: &str, default_video: bool) -> Result<(String, bool), String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err("Introduce un enlace o código de llamada de WhatsApp.".to_owned());
    }
    let lower = trimmed.to_ascii_lowercase();
    let is_video = if lower.contains("/video/") {
        true
    } else if lower.contains("/voice/") || lower.contains("/audio/") {
        false
    } else {
        default_video
    };
    let tail = trimmed
        .split(['?', '#'])
        .next()
        .unwrap_or(trimmed)
        .trim_end_matches('/');
    let token = tail.rsplit('/').next().unwrap_or(tail).trim();
    if token.len() < 4 || !token.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-') {
        return Err("Enlace de llamada no válido. Ejemplo: https://call.whatsapp.com/video/...".to_owned());
    }
    Ok((token.to_owned(), is_video))
}

fn encode_profile_jpeg_square(path: &Path) -> Result<Vec<u8>, String> {
    let bytes = std::fs::read(path).map_err(|e| format!("No se pudo leer la imagen: {e}"))?;
    let img = image::load_from_memory(&bytes).map_err(|e| format!("Imagen no válida: {e}"))?;
    let (w, h) = (img.width(), img.height());
    let side = w.min(h).max(1);
    let cropped = img.crop_imm((w - side) / 2, (h - side) / 2, side, side);
    let target_side = side.min(640);
    let resized = if side > target_side {
        cropped.resize_exact(target_side, target_side, image::imageops::FilterType::Lanczos3)
    } else {
        cropped
    };
    let rgb = resized.to_rgb8();
    let mut out = Vec::new();
    let mut enc = image::codecs::jpeg::JpegEncoder::new_with_quality(&mut out, 86);
    enc.encode_image(&rgb).map_err(|e| format!("Error codificando JPEG: {e}"))?;
    Ok(out)
}

fn format_export_timestamp(unix_secs: i64) -> String {
    let secs = unix_secs.max(0);
    let days = secs / 86_400;
    let rem = secs % 86_400;
    let hh = rem / 3600;
    let mm = (rem % 3600) / 60;
    let ss = rem % 60;
    // Civil date from Unix days (Howard Hinnant algorithm)
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146_096) / 365;
    let y = yoe as i64 + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if m <= 2 { y + 1 } else { y };
    format!("{d:02}/{m:02}/{year:04}, {hh:02}:{mm:02}:{ss:02}")
}

fn normalize_contact_jid(raw: &str) -> Option<String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return None;
    }
    if trimmed.contains('@') {
        return Some(strip_device_from_jid(trimmed));
    }
    let digits: String = trimmed.chars().filter(|c| c.is_ascii_digit()).collect();
    if digits.len() >= 7 {
        Some(format!("{digits}@s.whatsapp.net"))
    } else {
        None
    }
}

fn attach_chat_expiration(archive: &Archive, chat_id: &str, ctx: &mut Option<wa::ContextInfo>) {
    let exp = archive.get_chat_disappearing_secs(chat_id);
    if exp > 0 {
        let c = ctx.get_or_insert_with(wa::ContextInfo::default);
        c.expiration = Some(exp);
    }
}

fn extract_first_http_url(text: &str) -> Option<String> {
    for word in text.split_whitespace() {
        let trimmed = word.trim_matches(|c: char| matches!(c, '<' | '>' | '(' | ')' | '[' | ']' | '"' | '\'' | ',' | ';'));
        let cleaned = trimmed.trim_end_matches(|c: char| matches!(c, '.' | '!' | '?'));
        if (cleaned.starts_with("https://") || cleaned.starts_with("http://")) && cleaned.len() > 10 {
            return Some(cleaned.to_owned());
        }
    }
    None
}

fn is_safe_public_url(url: &str) -> bool {
    let after_scheme = url
        .strip_prefix("https://")
        .or_else(|| url.strip_prefix("http://"))
        .unwrap_or("");
    let host_port = after_scheme.split('/').next().unwrap_or("");
    let host = host_port
        .rsplit_once('@')
        .map(|(_, h)| h)
        .unwrap_or(host_port)
        .split(':')
        .next()
        .unwrap_or("")
        .trim_matches(|c| c == '[' || c == ']')
        .to_ascii_lowercase();
    if host.is_empty()
        || host == "localhost"
        || host.ends_with(".local")
        || host.ends_with(".internal")
        || !host.contains('.')
    {
        return false;
    }
    if let Ok(ip) = host.parse::<std::net::IpAddr>() {
        return match ip {
            std::net::IpAddr::V4(v4) => {
                !v4.is_private()
                    && !v4.is_loopback()
                    && !v4.is_link_local()
                    && !v4.is_unspecified()
                    && !v4.is_broadcast()
            }
            std::net::IpAddr::V6(v6) => !v6.is_loopback() && !v6.is_unspecified(),
        };
    }
    true
}

struct OutgoingLinkMeta {
    url: String,
    title: Option<String>,
    description: Option<String>,
    jpeg_thumbnail: Option<Vec<u8>>,
}

fn decode_basic_html_entities(s: &str) -> String {
    s.replace("&amp;", "&")
        .replace("&quot;", "\"")
        .replace("&#39;", "'")
        .replace("&apos;", "'")
        .replace("&lt;", "<")
        .replace("&gt;", ">")
        .trim()
        .to_owned()
}

fn extract_html_meta_tag(head: &str, head_lower: &str, key_wanted: &str) -> Option<String> {
    let mut pos = 0;
    while let Some(idx) = head_lower[pos..].find("<meta") {
        let start = pos + idx;
        let Some(end_rel) = head_lower[start..].find('>') else { break };
        let tag = &head[start..start + end_rel + 1];
        let tag_l = &head_lower[start..start + end_rel + 1];
        pos = start + end_rel + 1;

        let needle1 = format!("property=\"{key_wanted}\"");
        let needle2 = format!("property='{key_wanted}'");
        let needle3 = format!("name=\"{key_wanted}\"");
        let needle4 = format!("name='{key_wanted}'");
        if tag_l.contains(&needle1) || tag_l.contains(&needle2) || tag_l.contains(&needle3) || tag_l.contains(&needle4) {
            for attr in ["content=\"", "content='"] {
                if let Some(c_idx) = tag_l.find(attr) {
                    let quote = attr.as_bytes()[attr.len() - 1] as char;
                    let val_start = c_idx + attr.len();
                    if let Some(val_end) = tag[val_start..].find(quote) {
                        let clean = decode_basic_html_entities(&tag[val_start..val_start + val_end]);
                        if !clean.is_empty() {
                            return Some(clean.chars().take(400).collect());
                        }
                    }
                }
            }
        }
    }
    None
}

fn fetch_outgoing_link_preview(url: &str) -> Option<OutgoingLinkMeta> {
    if !is_safe_public_url(url) {
        return None;
    }
    let agent = ureq::Agent::config_builder()
        .timeout_global(Some(std::time::Duration::from_millis(2500)))
        .build()
        .new_agent();
    let mut resp = agent
        .get(url)
        .header("User-Agent", "WhatsApp/2.25.10 A")
        .header("Accept", "text/html,application/xhtml+xml")
        .call()
        .ok()?;
    let mut html_bytes = Vec::with_capacity(64 * 1024);
    use std::io::Read;
    let _ = resp.body_mut().as_reader().take(256 * 1024).read_to_end(&mut html_bytes);
    let html = String::from_utf8_lossy(&html_bytes);
    let lower = html.to_ascii_lowercase();
    let head_end = lower.find("</head>").or_else(|| lower.find("<body")).unwrap_or(html.len());
    let head = &html[..head_end];
    let head_lower = &lower[..head_end];

    let mut title = extract_html_meta_tag(head, head_lower, "og:title")
        .or_else(|| extract_html_meta_tag(head, head_lower, "twitter:title"));
    if title.is_none() {
        if let Some(t_open) = head_lower.find("<title") {
            if let Some(gt) = head_lower[t_open..].find('>') {
                let body_start = t_open + gt + 1;
                if let Some(t_close) = head_lower[body_start..].find("</title>") {
                    let t = decode_basic_html_entities(&head[body_start..body_start + t_close]);
                    if !t.is_empty() {
                        title = Some(t.chars().take(300).collect());
                    }
                }
            }
        }
    }
    let description = extract_html_meta_tag(head, head_lower, "og:description")
        .or_else(|| extract_html_meta_tag(head, head_lower, "twitter:description"))
        .or_else(|| extract_html_meta_tag(head, head_lower, "description"));
    let img_url = extract_html_meta_tag(head, head_lower, "og:image")
        .or_else(|| extract_html_meta_tag(head, head_lower, "twitter:image"));

    if title.is_none() && description.is_none() {
        return None;
    }

    let mut jpeg_thumbnail = None;
    if let Some(raw_img_url) = img_url {
        let resolved_img = if raw_img_url.starts_with("https://") || raw_img_url.starts_with("http://") {
            Some(raw_img_url)
        } else if raw_img_url.starts_with("//") {
            Some(format!("https:{raw_img_url}"))
        } else {
            None
        };
        if let Some(ref iurl) = resolved_img {
            if is_safe_public_url(iurl) {
                if let Ok(mut iresp) = agent.get(iurl).header("User-Agent", "WhatsApp/2.25.10 A").call() {
                    let mut ibuf = Vec::with_capacity(128 * 1024);
                    let _ = iresp.body_mut().as_reader().take(2 * 1024 * 1024).read_to_end(&mut ibuf);
                    if let Ok(decoded_img) = image::load_from_memory(&ibuf) {
                        let thumb = decoded_img.thumbnail(300, 300);
                        let mut out_jpg = Vec::new();
                        let mut enc = image::codecs::jpeg::JpegEncoder::new_with_quality(&mut out_jpg, 72);
                        if enc.encode_image(&thumb).is_ok() && !out_jpg.is_empty() {
                            jpeg_thumbnail = Some(out_jpg);
                        }
                    }
                }
            }
        }
    }

    Some(OutgoingLinkMeta {
        url: url.to_owned(),
        title,
        description,
        jpeg_thumbnail,
    })
}

fn build_reply_context(
    archive: &Archive,
    me_jid: Option<&str>,
    me_lid: Option<&str>,
    chat_id: &str,
    reply_to_id: Option<&str>,
    reply_to_text: Option<&str>,
) -> Option<wa::ContextInfo> {
    let qid = reply_to_id?;
    let mut ctx = wa::ContextInfo::default();
    ctx.stanza_id = Some(qid.to_owned());
    // Same-chat replies MUST omit remote_jid (setting remote_jid tells WhatsApp it is a cross-chat group reply, showing "· Grupo").
    ctx.remote_jid = None;

    let quote_src = archive.get_quote_source(chat_id, qid);
    if let Some((ref sender, from_me, ref raw_proto)) = quote_src {
        // Match official WhatsApp & ZapFast: always prefer @lid participant JID when known
        // so WhatsApp resolves "You"/"Tú", keeps the exact participant color, and matches local thumbnails.
        let participant_jid = if from_me {
            me_lid
                .filter(|s| !s.is_empty())
                .map(strip_device_from_jid)
                .or_else(|| {
                    if sender.ends_with("@lid") {
                        Some(strip_device_from_jid(sender))
                    } else {
                        me_jid
                            .filter(|s| !s.is_empty())
                            .map(|m| prefer_lid_jid(archive, m))
                    }
                })
        } else if !sender.is_empty() && sender != "me" {
            Some(prefer_lid_jid(archive, sender))
        } else if !chat_id.ends_with("@g.us") {
            Some(prefer_lid_jid(archive, chat_id))
        } else {
            None
        };
        if let Some(p) = participant_jid {
            ctx.participant = Some(p);
        }

        if let Some(raw) = raw_proto.as_deref().filter(|b| !b.is_empty()) {
            if let Ok(decoded) = wa::Message::decode_from_slice(raw) {
                let mut qm = *decoded.prepare_for_quote();
                if let Some(inner_ctx) = qm.extended_text_message.as_option_mut().and_then(|m| m.context_info.as_option_mut()) {
                    clear_everyone_mention_flag(inner_ctx);
                }
                ctx.quoted_message = MessageField::some(qm);
            }
        }
    } else if !chat_id.ends_with("@g.us") {
        ctx.participant = Some(prefer_lid_jid(archive, chat_id));
    }

    if !ctx.quoted_message.is_set() {
        if let Some(qt) = reply_to_text {
            let mut qm = wa::Message::default();
            qm.conversation = Some(qt.to_owned());
            ctx.quoted_message = MessageField::some(qm);
        }
    }
    Some(ctx)
}

struct Worker {
    data_dir: PathBuf,
    archive: Archive,
    wa_tx: mpsc::UnboundedSender<(u64, Arc<wa_events::Event>)>,
    internal_tx: mpsc::UnboundedSender<InternalEvent>,
    bot_gen: u64,
    is_connected: bool,
    client: Option<Arc<Client>>,
    handle: Option<BotHandle>,
    qr: Option<String>,
    pair_code: Option<String>,
    me_jid: Option<String>,
    me_lid: Option<String>,
    me_name: Option<String>,
    pending_offer: Option<IncomingCall>,
    active_call: Option<ActiveCall>,
    open_chat_id: Option<String>,
    active_foreground_chat_id: Option<String>,
    avatar_fetch_requested: std::collections::HashSet<String>,
    media_dl_in_flight: std::collections::HashSet<(String, String)>,
    pending_read_self: std::collections::HashSet<(String, String)>,
    pending_stars: HashMap<(String, String), bool>,
    channel_polls: HashMap<(String, String), (u64, MessageDto)>,
    download_folder: Option<PathBuf>,
    auto_download: bool,
    send_read_receipts: bool,
    send_typing: bool,
    keep_chats_archived: bool,
    window_online: bool,
    preferred_mic: Option<String>,
    preferred_speaker: Option<String>,
    pending_older_chats: std::collections::HashSet<String>,
    media_dl_sem: Arc<tokio::sync::Semaphore>,
    avatar_sem: Arc<tokio::sync::Semaphore>,
}

impl Worker {
    fn new(
        data_dir: PathBuf,
        wa_tx: mpsc::UnboundedSender<(u64, Arc<wa_events::Event>)>,
        internal_tx: mpsc::UnboundedSender<InternalEvent>,
    ) -> Result<Self> {
        let archive = Archive::open(&data_dir.join("archive.db"))?;
        if archive.get_meta("fix_sent_from_receipts_v1").is_none() {
            let _ = archive.with_transaction(|arch| {
                let _ = arch.repair_statuses_from_receipts(&[]);
                let _ = arch.set_meta("fix_sent_from_receipts_v1", "1");
                Ok(())
            });
        }
        if archive.get_meta("fix_contacto_senders_v1").is_none() {
            let _ = archive.with_transaction(|arch| {
                let _ = arch.repair_fallback_sender_names();
                let _ = arch.set_meta("fix_contacto_senders_v1", "1");
                Ok(())
            });
        }
        if archive.get_meta("fix_dual_upload_dups_v1").is_none() {
            let _ = archive.with_transaction(|arch| {
                if let Ok(candidates) = arch.list_dual_upload_candidates() {
                    for (chat_id, child_id, child_path, child_size, raw) in candidates {
                        if let Ok(wa_msg) = wa::Message::decode_from_slice(&raw) {
                            if let Some((parent_id, is_hd_upgrade)) =
                                extract_dual_upload_parent_id(&wa_msg)
                            {
                                let clean_raw = if is_hd_upgrade {
                                    Some(unwrap_message_layers(&wa_msg).encode_to_vec())
                                } else {
                                    None
                                };
                                let _ = arch.remove_duplicate_dual_upload_row(
                                    &chat_id,
                                    &child_id,
                                    &parent_id,
                                    clean_raw.as_deref(),
                                    if is_hd_upgrade { child_size } else { None },
                                    if is_hd_upgrade { child_path.as_deref() } else { None },
                                );
                            }
                        }
                    }
                }
                let _ = arch.set_meta("fix_dual_upload_dups_v1", "1");
                Ok(())
            });
        }
        Ok(Self {
            data_dir,
            archive,
            wa_tx,
            internal_tx,
            bot_gen: 0,
            is_connected: false,
            client: None,
            handle: None,
            qr: None,
            pair_code: None,
            me_jid: None,
            me_lid: None,
            me_name: None,
            pending_offer: None,
            active_call: None,
            open_chat_id: None,
            active_foreground_chat_id: None,
            avatar_fetch_requested: std::collections::HashSet::new(),
            media_dl_in_flight: std::collections::HashSet::new(),
            pending_read_self: std::collections::HashSet::new(),
            pending_stars: HashMap::new(),
            channel_polls: HashMap::new(),
            download_folder: None,
            auto_download: true,
            send_read_receipts: true,
            send_typing: true,
            keep_chats_archived: true,
            window_online: true,
            preferred_mic: None,
            preferred_speaker: None,
            pending_older_chats: std::collections::HashSet::new(),
            media_dl_sem: Arc::new(tokio::sync::Semaphore::new(4)),
            avatar_sem: Arc::new(tokio::sync::Semaphore::new(3)),
        })
    }

    fn me_jids(&self) -> Vec<String> {
        let mut out = Vec::new();
        if let Some(ref pn) = self.me_jid {
            out.push(pn.clone());
        }
        if let Some(ref lid) = self.me_lid {
            out.push(lid.clone());
        }
        out
    }

    fn emit_status(&self, status: &str, reason: Option<String>) {
        emit(&OutgoingEvent::Status {
            status: status.to_owned(),
            qr: self.qr.clone(),
            pair_code: self.pair_code.clone(),
            reason,
            me_jid: self.me_jid.clone(),
            me_name: self.me_name.clone(),
        });
    }

    fn emit_chats(&self) {
        if let Ok(chats) = self.archive.list_chats() {
            emit(&OutgoingEvent::Chats { chats });
        }
    }

    fn emit_calls(&self) {
        if let Ok(calls) = self.archive.list_calls(100) {
            emit(&OutgoingEvent::CallLog { calls });
        }
    }

    fn emit_starred(&self) {
        if let Ok(messages) = self.archive.list_starred(200) {
            emit(&OutgoingEvent::StarredMessages { messages });
        }
    }

    fn fetch_communities(&self) {
        let Some(client) = self.client.clone() else {
            return;
        };
        let tx = self.internal_tx.clone();
        let avatar_dir = self.data_dir.join("avatars");
        tokio::spawn(async move {
            let mut seeds: Vec<(Jid, String, Option<String>, u32)> = Vec::new();
            match client.community().fetch_participating_metadata().await {
                Ok(map) => {
                    for (jid, meta) in map {
                        let cid = jid.to_non_ad_string();
                        let name = meta
                            .subject
                            .filter(|s| !s.trim().is_empty())
                            .unwrap_or_else(|| pretty_jid(&cid));
                        let desc = meta.description.filter(|s| !s.trim().is_empty());
                        let count = meta
                            .participant_count
                            .unwrap_or(meta.participants.len() as u32);
                        seeds.push((jid, name, desc, count));
                    }
                }
                Err(_) => {
                    let Ok(list) = client.community().list_participating().await else {
                        return;
                    };
                    for comm in list {
                        let cid = comm.id.to_non_ad_string();
                        let name = comm
                            .subject
                            .clone()
                            .filter(|s| !s.trim().is_empty())
                            .unwrap_or_else(|| pretty_jid(&cid));
                        seeds.push((comm.id, name, None, comm.participant_count.unwrap_or(0)));
                    }
                }
            }

            seeds.sort_by(|a, b| a.1.to_lowercase().cmp(&b.1.to_lowercase()));

            let mut out = Vec::new();
            for (comm_jid, name, description, mut comm_count) in seeds {
                let comm_id = comm_jid.to_non_ad_string();
                let comm_cached = cached_avatar_on_disk(&avatar_dir, &comm_id);
                let count_map: HashMap<String, u32> = client
                    .community()
                    .get_subgroup_participant_counts(&comm_jid)
                    .await
                    .unwrap_or_default()
                    .into_iter()
                    .map(|(j, c)| (j.to_non_ad_string(), c))
                    .collect();

                let mut subgroups: Vec<CommunitySubgroupDto> = client
                    .community()
                    .get_subgroups(&comm_jid)
                    .await
                    .unwrap_or_default()
                    .into_iter()
                    .map(|sg| {
                        let sg_id = sg.id.to_non_ad_string();
                        let sg_cached = cached_avatar_on_disk(&avatar_dir, &sg_id);
                        let pcount = sg
                            .participant_count
                            .filter(|&c| c > 0)
                            .or_else(|| count_map.get(&sg_id).copied())
                            .unwrap_or(0);
                        CommunitySubgroupDto {
                            id: sg_id,
                            name: if sg.subject.trim().is_empty() {
                                if sg.is_default_sub_group {
                                    "Avisos".to_owned()
                                } else {
                                    "Subgrupo".to_owned()
                                }
                            } else {
                                sg.subject
                            },
                            participant_count: pcount,
                            is_announcement: sg.is_default_sub_group,
                            is_general: sg.is_general_chat,
                            avatar_path: sg_cached,
                        }
                    })
                    .collect();

                // Announcements first, then General, then alphabetical
                subgroups.sort_by(|a, b| {
                    b.is_announcement
                        .cmp(&a.is_announcement)
                        .then_with(|| b.is_general.cmp(&a.is_general))
                        .then_with(|| a.name.to_lowercase().cmp(&b.name.to_lowercase()))
                });

                if comm_count == 0 {
                    comm_count = subgroups
                        .iter()
                        .map(|s| s.participant_count)
                        .max()
                        .unwrap_or(0);
                }

                out.push(CommunityDto {
                    id: comm_id,
                    name,
                    description,
                    participant_count: comm_count,
                    avatar_path: comm_cached,
                    subgroups,
                });
            }
            let _ = tx.send(InternalEvent::CommunitiesLoaded(out));
        });
    }

    fn fetch_channels(&self) {
        let Some(client) = self.client.clone() else {
            return;
        };
        let tx = self.internal_tx.clone();
        let avatar_dir = self.data_dir.join("avatars");
        tokio::spawn(async move {
            let Ok(list) = client.newsletter().list_subscribed().await else {
                return;
            };
            let mut out: Vec<ChannelDto> = Vec::with_capacity(list.len());
            let mut pending_downloads: Vec<(String, Vec<String>)> = Vec::new();
            for n in list {
                let id = n.jid.to_non_ad_string();
                let cached = cached_avatar_on_disk(&avatar_dir, &id);
                if cached.is_none() {
                    let mut candidate_urls: Vec<String> = Vec::new();
                    for raw_opt in [n.preview_url, n.picture_url] {
                        if let Some(raw_url) = raw_opt.filter(|s| !s.trim().is_empty()) {
                            let raw_url = raw_url.trim();
                            if raw_url.starts_with("http://") || raw_url.starts_with("https://") {
                                candidate_urls.push(raw_url.to_owned());
                            } else {
                                let suffix = if raw_url.starts_with('/') {
                                    raw_url.to_owned()
                                } else {
                                    format!("/{raw_url}")
                                };
                                candidate_urls.push(format!("https://pps.whatsapp.net{suffix}"));
                                candidate_urls.push(format!("https://mmg.whatsapp.net{suffix}"));
                            }
                        }
                    }
                    if !candidate_urls.is_empty() {
                        pending_downloads.push((id.clone(), candidate_urls));
                    }
                }
                out.push(ChannelDto {
                    id,
                    name: n.name,
                    description: n.description.unwrap_or_default(),
                    subscriber_count: n.subscriber_count,
                    avatar_path: cached,
                });
            }
            let _ = tx.send(InternalEvent::ChannelsLoaded(out));

            for (channel_id, urls) in pending_downloads {
                let dir_c = avatar_dir.clone();
                let target = dir_c.join(format!("{}.jpg", short_hash(&channel_id)));
                let saved = tokio::task::spawn_blocking(move || -> Option<String> {
                    let _ = std::fs::create_dir_all(&dir_c);
                    for url in urls {
                        if let Ok(mut resp) = ureq::get(&url)
                            .header("User-Agent", "WhatsApp/2.25.0")
                            .call()
                        {
                            if let Ok(bytes) = resp.body_mut().read_to_vec() {
                                if bytes.len() >= 100 && std::fs::write(&target, &bytes).is_ok() {
                                    return Some(target.to_string_lossy().into_owned());
                                }
                            }
                        }
                    }
                    None
                })
                .await
                .ok()
                .flatten();
                if saved.is_some() {
                    let _ = tx.send(InternalEvent::AvatarFetched {
                        chat_id: channel_id,
                        path: saved,
                        retryable: false,
                    });
                }
            }
        });
    }

    fn peer_display_name(&self, chat_id: &str) -> String {
        self.archive
            .get_chat(chat_id)
            .ok()
            .flatten()
            .map(|c| c.name)
            .or_else(|| self.archive.contact_name(chat_id))
            .unwrap_or_else(|| pretty_jid(chat_id))
    }

    async fn start_bot(&mut self) {
        self.stop_bot().await;
        self.qr = None;
        self.pair_code = None;
        self.emit_status("starting", None);

        let session_path = self.data_dir.join("session.db");
        if let Some(parent) = session_path.parent() {
            let _ = std::fs::create_dir_all(parent);
        }

        let store = match SqliteStore::open(&session_path.to_string_lossy()).await {
            Ok(store) => store,
            Err(err) => {
                self.emit_status("failed", Some(format!("No se pudo abrir session.db: {err}")));
                return;
            }
        };

        self.bot_gen = self.bot_gen.wrapping_add(1);
        let handler = BridgeHandler {
            generation: self.bot_gen,
            tx: self.wa_tx.clone(),
        };

        let mut builder = Bot::builder()
            .with_backend(store)
            .with_device_props(
                DevicePropsOverride::new()
                    .with_os(device_name())
                    .with_platform_type(wa::device_props::PlatformType::DESKTOP),
            )
            .with_event_handler(handler);
        if let Some(p) = proxy::current_proxy() {
            builder = builder.with_transport_factory(proxy::ProxyTransportFactory::new(p));
        }
        let bot = builder.build().await;

        match bot {
            Ok(bot) => {
                let handle = bot.spawn();
                let is_paired = handle.client().pn().is_some();
                self.client = Some(handle.client());
                self.handle = Some(handle);
                if is_paired {
                    self.emit_chats();
                    self.emit_calls();
                } else {
                    emit(&OutgoingEvent::Chats { chats: Vec::new() });
                    emit(&OutgoingEvent::CallLog { calls: Vec::new() });
                }
                self.emit_status("connecting", None);
            }
            Err(err) => {
                self.emit_status("failed", Some(format!("Error iniciando WhatsApp: {err}")));
            }
        }
    }

    async fn stop_bot(&mut self) {
        self.bot_gen = self.bot_gen.wrapping_add(1);
        self.is_connected = false;
        if let Some(call) = self.active_call.take() {
            let _ = call.handle.terminate().await;
        }
        self.pending_offer = None;
        let released = self.handle.as_ref().map(|h| h.client().store_release());
        self.client = None;
        if let Some(handle) = self.handle.take() {
            let _ = tokio::time::timeout(std::time::Duration::from_secs(3), handle.shutdown()).await;
        }
        if let Some(released) = released {
            let _ = tokio::time::timeout(std::time::Duration::from_secs(2), released.wait()).await;
        }
    }

    async fn remove_session_files(&self) {
        let targets = [
            "session.db",
            "session.db-wal",
            "session.db-shm",
            "whatsapp.db",
            "whatsapp.db-wal",
            "whatsapp.db-shm",
        ];
        for attempt in 0..15u32 {
            let mut remaining = false;
            for name in &targets {
                let path = self.data_dir.join(name);
                if path.exists() {
                    if std::fs::remove_file(&path).is_err() && path.exists() {
                        remaining = true;
                    }
                }
            }
            if !remaining {
                return;
            }
            if attempt < 14 {
                tokio::time::sleep(std::time::Duration::from_millis(120)).await;
            }
        }
        // Fallback: if anything external still holds a handle on Windows, rename out of the way
        let ts = now_unix();
        for name in &targets {
            let path = self.data_dir.join(name);
            if path.exists() {
                let renamed = self.data_dir.join(format!("{name}.stale.{ts}"));
                let _ = std::fs::rename(&path, renamed);
            }
        }
    }

    fn clear_cached_media_dirs(&self) {
        for sub in ["avatars", "media", "statuses", "stickers"] {
            let dir = self.data_dir.join(sub);
            if dir.exists() {
                let _ = std::fs::remove_dir_all(&dir);
            }
        }
    }

    async fn reset_session_and_relink(&mut self, wipe_archive: bool, status_reason: Option<String>) {
        self.stop_bot().await;
        tokio::time::sleep(std::time::Duration::from_millis(100)).await;
        self.remove_session_files().await;

        self.is_connected = false;
        self.qr = None;
        self.pair_code = None;
        self.me_jid = None;
        self.me_lid = None;
        self.me_name = None;
        self.open_chat_id = None;
        self.active_foreground_chat_id = None;
        self.avatar_fetch_requested.clear();
        self.media_dl_in_flight.clear();
        self.pending_read_self.clear();
        self.pending_stars.clear();
        self.channel_polls.clear();

        if wipe_archive {
            let _ = self.archive.clear_account_data();
            self.clear_cached_media_dirs();
            emit(&OutgoingEvent::Chats { chats: Vec::new() });
            emit(&OutgoingEvent::CallLog { calls: Vec::new() });
            emit(&OutgoingEvent::Statuses {
                statuses: Vec::new(),
            });
            emit(&OutgoingEvent::Stickers {
                stickers: Vec::new(),
            });
            emit(&OutgoingEvent::StarredMessages {
                messages: Vec::new(),
            });
            emit(&OutgoingEvent::Communities {
                communities: Vec::new(),
            });
            emit(&OutgoingEvent::Channels {
                channels: Vec::new(),
            });
            self.emit_status("logged_out", status_reason);
        } else {
            self.emit_status("unlinked", status_reason);
        }

        self.start_bot().await;
    }

    fn spawn_fetch_account_privacy(&self) {
        let Some(client) = self.client.clone() else {
            return;
        };
        let tx = self.internal_tx.clone();
        let me_jid = self.me_jid.clone();
        tokio::spawn(async move {
            fetch_privacy_into_channel(client, me_jid, tx).await;
        });
    }

    fn emit_stickers(&self) {
        if let Ok(stickers) = self.archive.list_stickers(240) {
            emit(&OutgoingEvent::Stickers { stickers });
        }
    }

    fn backfill_stickers_from_messages(&self) {
        if let Ok(rows) = self.archive.list_downloaded_sticker_messages(180) {
            for (media_path, audio_path, from_me, ts) in rows {
                let p = Path::new(&media_path);
                if !p.exists() {
                    continue;
                }
                let webp_cand = p.with_extension("webp");
                let send_path = if webp_cand.exists() {
                    Some(webp_cand.to_string_lossy().into_owned())
                } else {
                    None
                };
                let sid = send_path
                    .as_deref()
                    .and_then(|wp| std::fs::read(wp).ok())
                    .or_else(|| std::fs::read(p).ok())
                    .map(|b| sticker_content_id(&b))
                    .unwrap_or_else(|| short_hash(&media_path));
                let _ = self.archive.upsert_sticker(
                    &sid,
                    &media_path,
                    send_path.as_deref(),
                    audio_path.as_deref(),
                    false,
                    from_me,
                    !from_me,
                    ts,
                );
            }
        }
    }

    fn upgrade_existing_animated_stickers(&self) {
        let png_stickers = self.archive.list_png_stickers().unwrap_or_default();
        let png_messages = self.archive.list_png_sticker_messages().unwrap_or_default();
        if png_stickers.is_empty() && png_messages.is_empty() {
            return;
        }
        let tx = self.internal_tx.clone();
        tokio::task::spawn_blocking(move || {
            let mut upgraded_stickers = Vec::new();
            for (id, png_path, send_path) in png_stickers {
                let webp_cand = send_path
                    .map(PathBuf::from)
                    .filter(|p| p.exists())
                    .unwrap_or_else(|| Path::new(&png_path).with_extension("webp"));
                if !webp_cand.exists() || !is_animated_webp_file(&webp_cand) {
                    continue;
                }
                let base = Path::new(&png_path).with_extension("");
                let gif_target = base.with_extension("gif");
                let gif_path = if gif_target.exists() {
                    Ok(gif_target.to_string_lossy().into_owned())
                } else {
                    render_sticker_preview(&webp_cand, &base)
                };
                if let Ok(p) = gif_path {
                    if p.ends_with(".gif") {
                        upgraded_stickers.push((id, p));
                    }
                }
            }

            let mut upgraded_messages = Vec::new();
            for (chat_id, msg_id, png_path) in png_messages {
                let webp_cand = Path::new(&png_path).with_extension("webp");
                if !webp_cand.exists() || !is_animated_webp_file(&webp_cand) {
                    continue;
                }
                let base = Path::new(&png_path).with_extension("");
                let gif_target = base.with_extension("gif");
                let gif_path = if gif_target.exists() {
                    Ok(gif_target.to_string_lossy().into_owned())
                } else {
                    render_sticker_preview(&webp_cand, &base)
                };
                if let Ok(p) = gif_path {
                    if p.ends_with(".gif") {
                        upgraded_messages.push((chat_id, msg_id, p));
                    }
                }
            }

            if !upgraded_stickers.is_empty() || !upgraded_messages.is_empty() {
                let _ = tx.send(InternalEvent::AnimatedStickersUpgraded {
                    stickers: upgraded_stickers,
                    messages: upgraded_messages,
                });
            }
        });
    }

    fn emit_statuses(&self) {
        let since = now_unix().saturating_sub(24 * 3600);
        if let Ok(statuses) = self.archive.list_recent_statuses(since, 100) {
            emit(&OutgoingEvent::Statuses { statuses });
        }
    }

    fn start_media_download_silent(&mut self, chat_id: String, message_id: String) {
        self.start_media_download_inner(chat_id, message_id, true);
    }

    fn start_media_download_inner(&mut self, chat_id: String, message_id: String, silent: bool) {
        let key = (chat_id.clone(), message_id.clone());
        if !self.media_dl_in_flight.insert(key.clone()) {
            return;
        }
        let Some(client) = self.client.clone() else {
            self.media_dl_in_flight.remove(&key);
            if !silent {
                emit(&OutgoingEvent::Error {
                    message: "No conectado a WhatsApp para descargar el archivo.".to_owned(),
                });
            }
            return;
        };
        let Ok(Some(raw)) = self.archive.get_raw_proto(&chat_id, &message_id) else {
            self.media_dl_in_flight.remove(&key);
            if !silent {
                emit(&OutgoingEvent::Error {
                    message: "No se encontraron las claves de descarga para este archivo.".to_owned(),
                });
            }
            return;
        };
        let Ok(wa_msg) = wa::Message::decode_from_slice(&raw) else {
            self.media_dl_in_flight.remove(&key);
            if !silent {
                emit(&OutgoingEvent::Error {
                    message: "No se pudo decodificar el mensaje multimedia.".to_owned(),
                });
            }
            return;
        };
        let base = unwrap_message_layers(&wa_msg);
        let mut sticker_audio_dl: Option<wa::message::AudioMessage> = None;
        let (downloadable, mime, fname, is_sticker): (Box<dyn Downloadable>, String, Option<String>, bool) =
            if let Some(img) = base.image_message.as_option() {
                (Box::new(img.clone()), img.mimetype.clone().unwrap_or_else(|| "image/jpeg".to_owned()), None, false)
            } else if let Some(vid) = base.video_message.as_option() {
                (Box::new(vid.clone()), vid.mimetype.clone().unwrap_or_else(|| "video/mp4".to_owned()), None, false)
            } else if let Some(aud) = base.audio_message.as_option() {
                (Box::new(aud.clone()), aud.mimetype.clone().unwrap_or_else(|| "audio/ogg".to_owned()), None, false)
            } else if let Some(doc) = base.document_message.as_option() {
                (
                    Box::new(doc.clone()),
                    doc.mimetype.clone().unwrap_or_else(|| "application/octet-stream".to_owned()),
                    doc.file_name.clone(),
                    false,
                )
            } else if let Some(st) = base.sticker_message.as_option() {
                if let Some(wa::message::sticker_message::Audio::AudioMessage(aud)) = st.audio.as_ref() {
                    sticker_audio_dl = Some(aud.as_ref().clone());
                }
                (Box::new(st.clone()), st.mimetype.clone().unwrap_or_else(|| "image/webp".to_owned()), None, true)
            } else {
                self.media_dl_in_flight.remove(&key);
                if !silent {
                    emit(&OutgoingEvent::Error {
                        message: "Este mensaje no tiene multimedia descargable.".to_owned(),
                    });
                }
                return;
            };

        let ext = ext_for_mime(&mime, fname.as_deref());
        let clean_id: String = message_id.chars().filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-').collect();
        let (media_dir, target_path) = if !is_sticker {
            if let Some(ref custom_root) = self.download_folder {
                let chat_label = self.peer_display_name(&chat_id);
                let chat_folder = sanitize_fs_component(&chat_label, &short_hash(&chat_id));
                let dir = custom_root.join(chat_folder);
                let base_name = fname
                    .as_deref()
                    .and_then(|f| Path::new(f).file_stem().and_then(|s| s.to_str()))
                    .map(|stem| sanitize_fs_component(stem, &clean_id))
                    .unwrap_or_else(|| clean_id.clone());
                let mut candidate = dir.join(format!("{base_name}.{ext}"));
                if candidate.exists() {
                    let short_suffix: String = clean_id.chars().take(6).collect();
                    candidate = dir.join(format!("{base_name}_{short_suffix}.{ext}"));
                }
                (dir, candidate)
            } else {
                let dir = self.data_dir.join("media").join(short_hash(&chat_id));
                let p = dir.join(format!("{clean_id}.{ext}"));
                (dir, p)
            }
        } else {
            let dir = self.data_dir.join("media").join(short_hash(&chat_id));
            let p = dir.join(format!("{clean_id}.{ext}"));
            (dir, p)
        };
        let preview_base = media_dir.join(&clean_id);
        let audio_target_path = media_dir.join(format!("{clean_id}_audio.ogg"));
        let internal_tx = self.internal_tx.clone();
        let sem = self.media_dl_sem.clone();

        tokio::spawn(async move {
            let _permit = sem.acquire_owned().await.ok();
            let mut send_path: Option<String> = None;
            let mut sticker_audio_path: Option<String> = None;
            let result = async {
                tokio::fs::create_dir_all(&media_dir)
                    .await
                    .map_err(|e| e.to_string())?;
                let file = std::fs::File::create(&target_path).map_err(|e| e.to_string())?;
                let writer = client
                    .download_to_writer(&*downloadable, file, Default::default())
                    .await
                    .map_err(|e| e.to_string())?;
                drop(writer);
                if let Some(aud) = sticker_audio_dl {
                    if let Ok(af) = std::fs::File::create(&audio_target_path) {
                        if client.download_to_writer(&aud, af, Default::default()).await.is_ok() {
                            if std::fs::metadata(&audio_target_path).map(|m| m.len() > 0).unwrap_or(false) {
                                sticker_audio_path = Some(audio_target_path.to_string_lossy().into_owned());
                            }
                        }
                    }
                }
                let orig = target_path.to_string_lossy().into_owned();
                if is_sticker {
                    send_path = Some(orig.clone());
                    let src_c = target_path.clone();
                    let dst_base = preview_base.clone();
                    if let Ok(Ok(rendered)) = tokio::task::spawn_blocking(move || render_sticker_preview(&src_c, &dst_base)).await {
                        return Ok::<String, String>(rendered);
                    }
                }
                Ok::<String, String>(orig)
            }
            .await;

            let _ = internal_tx.send(InternalEvent::MediaDownloaded {
                chat_id,
                message_id,
                is_sticker,
                silent,
                send_path,
                sticker_audio_path,
                result,
            });
        });
    }

    fn find_cached_avatar(&self, jid: &str) -> Option<String> {
        let avatar_dir = self.data_dir.join("avatars");
        let direct = avatar_dir.join(format!("{}.jpg", short_hash(jid)));
        if let Ok(meta) = std::fs::metadata(&direct) {
            if meta.len() > 0 {
                return Some(direct.to_string_lossy().into_owned());
            }
        }
        for alias in self.archive.related_jids(jid) {
            let p = avatar_dir.join(format!("{}.jpg", short_hash(&alias)));
            if let Ok(meta) = std::fs::metadata(&p) {
                if meta.len() > 0 {
                    return Some(p.to_string_lossy().into_owned());
                }
            }
        }
        None
    }

    fn start_avatar_fetch(&mut self, chat_id: String) {
        if chat_id.is_empty() || chat_id == "me" || chat_id.ends_with("@newsletter") || chat_id.ends_with("@broadcast") {
            return;
        }
        if let Some(p) = self.find_cached_avatar(&chat_id) {
            let _ = self.archive.set_chat_avatar(&chat_id, &p);
            emit(&OutgoingEvent::AvatarUpdated {
                chat_id,
                avatar_path: p,
            });
            return;
        }

        if !self.is_connected {
            return;
        }
        let Some(client) = self.client.clone() else {
            return;
        };

        if !self.avatar_fetch_requested.insert(chat_id.clone()) {
            return;
        }
        let avatar_dir = self.data_dir.join("avatars");
        let target_path = avatar_dir.join(format!("{}.jpg", short_hash(&chat_id)));

        // Prefer @s.whatsapp.net alias when fetching a contact avatar for a @lid sender
        let mut lookup_candidates: Vec<Jid> = Vec::new();
        if chat_id.ends_with("@lid") {
            for alias in self.archive.related_jids(&chat_id) {
                if alias.ends_with("@s.whatsapp.net") {
                    if let Ok(j) = alias.parse::<Jid>() {
                        lookup_candidates.push(j);
                    }
                }
            }
        }
        if let Ok(j) = chat_id.parse::<Jid>() {
            lookup_candidates.push(j);
        }
        if lookup_candidates.is_empty() {
            self.avatar_fetch_requested.remove(&chat_id);
            return;
        }
        let internal_tx = self.internal_tx.clone();
        let sem = self.avatar_sem.clone();

        tokio::spawn(async move {
            let _permit = sem.acquire_owned().await.ok();
            let mut url = None;
            let mut had_transient_err = false;
            for jid in lookup_candidates {
                if jid.is_group() {
                    let routes = [
                        (whatsapp_rust::ProfilePictureTarget::Group(&jid), whatsapp_rust::ProfilePictureType::Preview),
                        (whatsapp_rust::ProfilePictureTarget::Community(&jid), whatsapp_rust::ProfilePictureType::Preview),
                        (whatsapp_rust::ProfilePictureTarget::Group(&jid), whatsapp_rust::ProfilePictureType::Full),
                        (whatsapp_rust::ProfilePictureTarget::Community(&jid), whatsapp_rust::ProfilePictureType::Full),
                    ];
                    for (target, pic_type) in routes {
                        let req = whatsapp_rust::ProfilePictureRequest::new(target, pic_type);
                        match client.pictures().lookup(req).await {
                            Ok(lookup) => {
                                if let Some(found) = lookup.into_found() {
                                    url = Some(found.url);
                                    break;
                                }
                            }
                            Err(_) => {
                                had_transient_err = true;
                            }
                        }
                    }
                } else {
                    for pic_type in [
                        whatsapp_rust::ProfilePictureType::Preview,
                        whatsapp_rust::ProfilePictureType::Full,
                    ] {
                        let req = whatsapp_rust::ProfilePictureRequest::new(
                            whatsapp_rust::ProfilePictureTarget::Contact(&jid),
                            pic_type,
                        );
                        match client.pictures().lookup(req).await {
                            Ok(lookup) => {
                                if let Some(found) = lookup.into_found() {
                                    url = Some(found.url);
                                    break;
                                }
                            }
                            Err(_) => {
                                had_transient_err = true;
                            }
                        }
                    }
                }
                if url.is_some() {
                    break;
                }
            }

            let mut download_failed = false;
            let saved = if let Some(url) = url {
                let path_clone = target_path.clone();
                let dir_clone = avatar_dir.clone();
                let res = tokio::task::spawn_blocking(move || -> Option<String> {
                    let _ = std::fs::create_dir_all(&dir_clone);
                    let mut resp = ureq::get(&url).call().ok()?;
                    let bytes = resp.body_mut().read_to_vec().ok()?;
                    if bytes.is_empty() {
                        return None;
                    }
                    std::fs::write(&path_clone, &bytes).ok()?;
                    Some(path_clone.to_string_lossy().into_owned())
                })
                .await
                .ok()
                .flatten();
                if res.is_none() {
                    download_failed = true;
                }
                res
            } else {
                None
            };

            let _ = internal_tx.send(InternalEvent::AvatarFetched {
                chat_id,
                path: saved,
                retryable: had_transient_err || download_failed,
            });
        });
    }

    fn finish_active_call(&mut self, outcome: &str, reason: Option<String>) {
        if let Some(call) = self.active_call.take() {
            let duration = call
                .connected_at
                .map(|c| (now_unix() - c).max(0) as u32)
                .unwrap_or(0);
            let entry = CallEntryDto {
                id: call.call_id.clone(),
                chat_id: call.chat_id.clone(),
                peer_name: call.peer_name.clone(),
                is_video: call.is_video,
                is_incoming: call.is_incoming,
                outcome: outcome.to_owned(),
                timestamp: call.started_at,
                duration_secs: duration,
            };
            let _ = self.archive.upsert_call(&entry);
            self.emit_calls();
            if let Some(stop) = &call.video_stop {
                stop.store(true, Ordering::Relaxed);
            }
            emit(&OutgoingEvent::CallState {
                call: CallStateDto {
                    call_id: call.call_id,
                    chat_id: call.chat_id,
                    peer_name: call.peer_name,
                    phase: "ended".to_owned(),
                    is_video: call.is_video,
                    is_muted: false,
                    is_camera_enabled: false,
                    video_port: None,
                    reason,
                    is_group_call: call.is_group_call,
                    participant_count: call.participants.len() as u32,
                    participants: call.participants,
                },
            });
        }
    }

    fn send_sticker_now(
        &mut self,
        chat_id: String,
        path: String,
        audio_path: Option<String>,
        pack_name: Option<String>,
        publisher: Option<String>,
        crop_square: bool,
        reply_to_id: Option<String>,
        reply_to_sender: Option<String>,
        reply_to_text: Option<String>,
    ) {
        let Some(client) = self.client.clone() else {
            emit(&OutgoingEvent::Error {
                message: "No conectado a WhatsApp.".to_owned(),
            });
            return;
        };
        let Ok(jid) = chat_id.parse::<Jid>() else {
            return;
        };
        let (raw_webp_bytes, w, h, is_animated) = match ensure_sticker_webp(Path::new(&path), crop_square) {
            Ok(v) => v,
            Err(err) => {
                emit(&OutgoingEvent::Error {
                    message: format!("No se pudo preparar el sticker: {err}"),
                });
                return;
            }
        };
        let webp_bytes = inject_whatsapp_sticker_exif(
            &raw_webp_bytes,
            w,
            h,
            pack_name.as_deref(),
            publisher.as_deref(),
        );

        let max_aud_secs = if is_animated { 5.0 } else { 10.0 };
        let prepared_audio: Option<(Vec<u8>, u32)> = match audio_path
            .as_deref()
            .filter(|p| !p.trim().is_empty() && Path::new(p).exists())
        {
            Some(ap) => match ensure_audio_ogg_opus(Path::new(ap), max_aud_secs) {
                Ok(pair) => Some(pair),
                Err(err) => {
                    emit(&OutgoingEvent::Error {
                        message: format!("No se pudo preparar el audio del sticker: {err}"),
                    });
                    return;
                }
            },
            None => None,
        };

        let stickers_dir = self.data_dir.join("stickers");
        let _ = std::fs::create_dir_all(&stickers_dir);
        let hash_hex = sticker_content_id(&webp_bytes);
        let saved_webp = stickers_dir.join(format!("sent_{hash_hex}.webp"));
        let saved_base = stickers_dir.join(format!("sent_{hash_hex}"));
        let _ = std::fs::write(&saved_webp, &webp_bytes);
        let preview_path =
            render_sticker_preview(&saved_webp, &saved_base).unwrap_or_else(|_| path.clone());
        let webp_str = saved_webp.to_string_lossy().into_owned();

        let (saved_audio_str, audio_dur) = if let Some((ref aud_bytes, dur)) = prepared_audio {
            let saved_ogg = stickers_dir.join(format!("sent_{hash_hex}.ogg"));
            let _ = std::fs::write(&saved_ogg, aud_bytes);
            (Some(saved_ogg.to_string_lossy().into_owned()), Some(dur))
        } else {
            (None, None)
        };

        let _ = self.archive.upsert_sticker(
            &hash_hex,
            &preview_path,
            Some(&webp_str),
            saved_audio_str.as_deref(),
            false,
            true,
            false,
            now_unix(),
        );
        self.emit_stickers();

        let file_size = webp_bytes.len() as u64;
        let has_audio = prepared_audio.is_some();
        let id = client.generate_message_id().into_string();
        let quoted = reply_to_id.as_ref().map(|qid| QuotedDto {
            id: qid.clone(),
            sender_name: reply_to_sender.clone().unwrap_or_else(|| "Mensaje".to_owned()),
            text: reply_to_text.clone().unwrap_or_default(),
        });
        let dto = MessageDto {
            id: id.clone(),
            chat_id: chat_id.clone(),
            sender: self.me_jid.clone().unwrap_or_else(|| "me".to_owned()),
            sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
            from_me: true,
            timestamp: now_unix(),
            text: if has_audio {
                "🔊 Sticker con audio".to_owned()
            } else {
                "✨ Sticker".to_owned()
            },
            kind: "sticker".to_owned(),
            status: "pending".to_owned(),
            quoted,
            reactions: Vec::new(),
            media_path: Some(preview_path),
            media_mime: Some("image/webp".to_owned()),
            media_filename: None,
            media_size: Some(file_size),
            media_duration_secs: audio_dur,
            is_edited: false,
            is_starred: false,
            has_downloadable_media: true,
            poll: None,
            latitude: None,
            longitude: None,
            location_name: None,
            location_address: None,
            is_deleted: false,
            link_title: None,
            link_description: None,
            link_url: None,
            link_thumb_path: None,
            is_view_once: false,
            sticker_audio_path: saved_audio_str,
        };
        let _ = self.archive.upsert_message(&dto, None, None, false);
        emit(&OutgoingEvent::MessageAdded {
            message: dto,
            notify: false,
            preview_path: None,
        });
        if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
            emit(&OutgoingEvent::ChatUpdated { chat });
        }

        let internal_tx = self.internal_tx.clone();
        let chat_clone = chat_id.clone();
        let id_clone = id.clone();
        let mut ctx = build_reply_context(
            &self.archive,
            self.me_jid.as_deref(),
            self.me_lid.as_deref(),
            &chat_id,
            reply_to_id.as_deref(),
            reply_to_text.as_deref(),
        );
        attach_chat_expiration(&self.archive, &chat_id, &mut ctx);
        tokio::spawn(async move {
            let result = async {
                let upload = client
                    .upload(webp_bytes, MediaType::Sticker, UploadOptions::default())
                    .await
                    .map_err(|e| e.to_string())?;
                let mut st = wa::message::StickerMessage::default();
                st.url = Some(upload.url);
                st.direct_path = Some(upload.direct_path);
                st.media_key = Some(upload.media_key.to_vec());
                st.file_sha256 = Some(upload.file_sha256.to_vec());
                st.file_enc_sha256 = Some(upload.file_enc_sha256.to_vec());
                st.file_length = Some(upload.file_length);
                st.media_key_timestamp = Some(upload.media_key_timestamp);
                st.mimetype = Some("image/webp".to_owned());
                st.width = Some(w);
                st.height = Some(h);
                st.is_animated = Some(is_animated);
                st.sticker_sent_ts = Some(now_unix().saturating_mul(1000));
                if let Some(ctx) = ctx {
                    st.context_info = MessageField::some(ctx);
                }

                let wa_msg = if let Some((aud_bytes, dur)) = prepared_audio {
                    let aud_upload = client
                        .upload(aud_bytes, MediaType::Audio, UploadOptions::default())
                        .await
                        .map_err(|e| e.to_string())?;
                    let mut aud = wa::message::AudioMessage::default();
                    aud.url = Some(aud_upload.url);
                    aud.direct_path = Some(aud_upload.direct_path);
                    aud.media_key = Some(aud_upload.media_key.to_vec());
                    aud.file_sha256 = Some(aud_upload.file_sha256.to_vec());
                    aud.file_enc_sha256 = Some(aud_upload.file_enc_sha256.to_vec());
                    aud.file_length = Some(aud_upload.file_length);
                    aud.media_key_timestamp = Some(aud_upload.media_key_timestamp);
                    aud.mimetype = Some("audio/ogg; codecs=opus".to_owned());
                    aud.seconds = Some(dur);
                    aud.ptt = Some(false);
                    st.audio = Some(wa::message::sticker_message::Audio::AudioMessage(Box::new(aud)));

                    let mut inner = wa::Message::default();
                    inner.sticker_message = MessageField::some(st);
                    let mut fp = wa::message::FutureProofMessage::default();
                    fp.message = MessageField::some(inner);
                    let mut wrapper = wa::Message::default();
                    wrapper.audio_sticker_message = MessageField::some(fp);
                    wrapper
                } else {
                    let mut m = wa::Message::default();
                    m.sticker_message = MessageField::some(st);
                    m
                };

                let raw_bytes = wa_msg.encode_to_vec();
                let _ = internal_tx.send(InternalEvent::SentRawProto {
                    chat_id: chat_clone.clone(),
                    id: id_clone.clone(),
                    raw: raw_bytes,
                });
                let msg_id =
                    whatsapp_rust::MessageId::new(&id_clone).map_err(|e| e.to_string())?;
                let options = SendOptions::default().with_message_id(msg_id);
                client
                    .send(whatsapp_rust::SendRequest::new(&jid, wa_msg).with_options(options))
                    .await
                    .map_err(|e| e.to_string())
            }
            .await;
            let _ = internal_tx.send(InternalEvent::Sent {
                chat_id: chat_clone,
                id: id_clone,
                error: result.err(),
            });
        });
    }

    async fn handle_command(&mut self, cmd: IncomingCommand) -> bool {
        match cmd {
            IncomingCommand::Start => {
                self.start_bot().await;
            }
            IncomingCommand::PairWithPhone { phone } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "WhatsApp aún no está inicializado.".to_owned(),
                    });
                    return true;
                };
                let cleaned: String = phone.chars().filter(|c| c.is_ascii_digit()).collect();
                if cleaned.len() < 7 {
                    emit(&OutgoingEvent::Error {
                        message: "Introduce un número con código de país (solo dígitos).".to_owned(),
                    });
                    return true;
                }
                let internal_tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let res = client
                        .pair_with_code(PairCodeOptions {
                            phone_number: cleaned,
                            ..Default::default()
                        })
                        .await
                        .map_err(|e| e.to_string());
                    let _ = internal_tx.send(InternalEvent::PairCodeResult(res));
                });
            }
            IncomingCommand::LoadMessages {
                chat_id,
                limit,
                before_timestamp,
            } => {
                self.open_chat_id = Some(chat_id.clone());
                match self.archive.list_messages(&chat_id, limit, before_timestamp) {
                    Ok((messages, local_has_more)) => {
                        let is_connected = self.client.is_some();
                        let count = messages.len();
                        let sender_jids: Vec<String> = if chat_id.ends_with("@g.us") {
                            let mut seen = std::collections::HashSet::new();
                            messages
                                .iter()
                                .filter(|m| !m.from_me && !m.sender.is_empty() && seen.insert(m.sender.clone()))
                                .take(24)
                                .map(|m| m.sender.clone())
                                .collect()
                        } else {
                            Vec::new()
                        };
                        // In live mode, always allow requesting older history from the phone when at least one message exists
                        let can_fetch_more = local_has_more || (is_connected && (before_timestamp.is_none() || count > 0));

                        if !messages.is_empty() || before_timestamp.is_none() {
                            emit(&OutgoingEvent::Messages {
                                chat_id: chat_id.clone(),
                                messages,
                                prepend: before_timestamp.is_some(),
                                has_more: can_fetch_more,
                            });
                            if before_timestamp.is_none() {
                                if let Some((pmid, pprev, psender)) = self.archive.get_pinned_message(&chat_id) {
                                    emit(&OutgoingEvent::PinnedMessageUpdated {
                                        chat_id: chat_id.clone(),
                                        message_id: Some(pmid),
                                        preview: Some(pprev),
                                        sender_name: Some(psender),
                                    });
                                } else {
                                    emit(&OutgoingEvent::PinnedMessageUpdated {
                                        chat_id: chat_id.clone(),
                                        message_id: None,
                                        preview: None,
                                        sender_name: None,
                                    });
                                }
                            }
                        }

                        // Ensure this chat's own avatar (group/contact) and group participant avatars are loaded
                        if is_connected {
                            self.start_avatar_fetch(chat_id.clone());
                            for sj in sender_jids {
                                self.start_avatar_fetch(sj);
                            }
                            for (cid, mid) in self.archive.undownloaded_media_ids_in_chat(&chat_id, 8) {
                                self.start_media_download_silent(cid, mid);
                            }
                        }

                        // When user explicitly requests older messages and local archive is exhausted (or low),
                        // ask the primary phone via WhatsApp PDO HistorySyncOnDemand!
                        if before_timestamp.is_some() && !local_has_more && count < 20 {
                            if let (Some(client), Some((oldest_id, oldest_from_me, oldest_ts, anchor_chat_id))) =
                                (self.client.clone(), self.archive.oldest_message_anchor(&chat_id))
                            {
                                if let Ok(jid) = anchor_chat_id.parse::<Jid>() {
                                    let oldest_ms = oldest_ts.saturating_mul(1000);
                                    tokio::spawn(async move {
                                        let _ = client
                                            .fetch_message_history(
                                                &jid,
                                                &oldest_id,
                                                oldest_from_me,
                                                oldest_ms,
                                                50,
                                            )
                                            .await;
                                    });
                                }
                            }
                        }
                    }
                    Err(err) => emit(&OutgoingEvent::Error {
                        message: format!("Error leyendo mensajes: {err}"),
                    }),
                }
            }
            IncomingCommand::SendText {
                chat_id,
                text,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
                mentioned_jids,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let id = client.generate_message_id().into_string();
                let quoted = reply_to_id.as_ref().map(|qid| QuotedDto {
                    id: qid.clone(),
                    sender_name: reply_to_sender.clone().unwrap_or_else(|| "Mensaje".to_owned()),
                    text: reply_to_text.clone().unwrap_or_default(),
                });

                let mut ctx = build_reply_context(&self.archive, self.me_jid.as_deref(), self.me_lid.as_deref(), &chat_id, reply_to_id.as_deref(), reply_to_text.as_deref());
                if !mentioned_jids.is_empty() {
                    let has_everyone = mentioned_jids.iter().any(|j| j == "__everyone__");
                    let real_jids: Vec<String> = mentioned_jids
                        .iter()
                        .filter(|j| j.as_str() != "__everyone__")
                        .cloned()
                        .collect();
                    let c = ctx.get_or_insert_with(wa::ContextInfo::default);
                    if !real_jids.is_empty() {
                        c.mentioned_jid = real_jids;
                    }
                    if has_everyone {
                        c.non_jid_mentions = Some(1);
                    }
                }
                attach_chat_expiration(&self.archive, &chat_id, &mut ctx);

                let detected_url = extract_first_http_url(&text);
                let text_for_send = text.clone();
                let ctx_for_send = ctx.clone();

                let wa_msg = if let Some(ctx) = ctx {
                    wa::Message::text_with_context(text.clone(), ctx)
                } else {
                    wa::Message::text(text.clone())
                };

                let raw = wa_msg.encode_to_vec();
                let display_text = if mentioned_jids.is_empty() {
                    text
                } else {
                    self.archive
                        .resolve_mentions_in_text(&text, &mentioned_jids, &self.me_jids())
                };
                let dto = MessageDto {
                    id: id.clone(),
                    chat_id: chat_id.clone(),
                    sender: self.me_jid.clone().unwrap_or_else(|| "me".to_owned()),
                    sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
                    from_me: true,
                    timestamp: now_unix(),
                    text: display_text,
                    kind: "text".to_owned(),
                    status: "pending".to_owned(),
                    quoted,
                    reactions: Vec::new(),
                    media_path: None,
                    media_mime: None,
                    media_filename: None,
                    media_size: None,
                    media_duration_secs: None,
                    is_edited: false,
                    is_starred: false,
                    has_downloadable_media: false,
                    poll: None,
                    latitude: None,
                    longitude: None,
                    location_name: None,
                    location_address: None,
                    is_deleted: false,
                    link_title: None,
                    link_description: None,
                    link_url: None,
                    link_thumb_path: None,
                    is_view_once: false,
                    sticker_audio_path: None,
                };

                let _ = self.archive.upsert_message(&dto, Some(&raw), None, false);
                emit(&OutgoingEvent::MessageAdded {
                    message: dto,
                    notify: false,
                    preview_path: None,
                });
                if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }

                let internal_tx = self.internal_tx.clone();
                let chat_clone = chat_id.clone();
                let id_clone = id.clone();
                tokio::spawn(async move {
                    let result = async {
                        let mut final_msg = wa_msg;
                        if let Some(url_str) = detected_url {
                            if let Ok(Some(meta)) = tokio::task::spawn_blocking(move || fetch_outgoing_link_preview(&url_str)).await {
                                let mut ext = wa::message::ExtendedTextMessage::default();
                                ext.text = Some(text_for_send);
                                ext.matched_text = Some(meta.url.clone());
                                ext.title = meta.title.clone();
                                ext.description = meta.description.clone();
                                ext.jpeg_thumbnail = meta.jpeg_thumbnail;
                                if let Some(c) = ctx_for_send {
                                    ext.context_info = MessageField::some(c);
                                }
                                let mut enriched = wa::Message::default();
                                enriched.extended_text_message = MessageField::some(ext);
                                final_msg = enriched;
                                let _ = internal_tx.send(InternalEvent::SentLinkPreview {
                                    chat_id: chat_clone.clone(),
                                    id: id_clone.clone(),
                                    url: meta.url,
                                    title: meta.title,
                                    description: meta.description,
                                });
                            }
                        }
                        let raw_bytes = final_msg.encode_to_vec();
                        let _ = internal_tx.send(InternalEvent::SentRawProto {
                            chat_id: chat_clone.clone(),
                            id: id_clone.clone(),
                            raw: raw_bytes,
                        });
                        let msg_id = whatsapp_rust::MessageId::new(&id_clone).map_err(|e| e.to_string())?;
                        let options = SendOptions::default().with_message_id(msg_id);
                        client
                            .send(whatsapp_rust::SendRequest::new(&jid, final_msg).with_options(options))
                            .await
                            .map_err(|e| e.to_string())
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::Sent {
                        chat_id: chat_clone,
                        id: id_clone,
                        error: result.err(),
                    });
                });
            }
            IncomingCommand::SendImage {
                chat_id,
                path,
                caption,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
                view_once,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let bytes = match std::fs::read(&path) {
                    Ok(b) => b,
                    Err(err) => {
                        emit(&OutgoingEvent::Error {
                            message: format!("No se pudo leer la imagen: {err}"),
                        });
                        return true;
                    }
                };
                let mime = mime_guess2::from_path(&path)
                    .first_or_octet_stream()
                    .essence_str()
                    .to_owned();
                let file_size = bytes.len() as u64;
                let id = client.generate_message_id().into_string();
                let clean_caption = caption.filter(|c| !c.trim().is_empty());
                let display_text = clean_caption.clone().unwrap_or_else(|| "📷 Foto".to_owned());
                let quoted = reply_to_id.as_ref().map(|qid| QuotedDto {
                    id: qid.clone(),
                    sender_name: reply_to_sender.clone().unwrap_or_else(|| "Mensaje".to_owned()),
                    text: reply_to_text.clone().unwrap_or_default(),
                });

                let dto = MessageDto {
                    id: id.clone(),
                    chat_id: chat_id.clone(),
                    sender: self.me_jid.clone().unwrap_or_else(|| "me".to_owned()),
                    sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
                    from_me: true,
                    timestamp: now_unix(),
                    text: display_text,
                    kind: "image".to_owned(),
                    status: "pending".to_owned(),
                    quoted,
                    reactions: Vec::new(),
                    media_path: Some(path.clone()),
                    media_mime: Some(mime.clone()),
                    media_filename: Path::new(&path).file_name().map(|n| n.to_string_lossy().into_owned()),
                    media_size: Some(file_size),
                    media_duration_secs: None,
                    is_edited: false,
                    is_starred: false,
                    has_downloadable_media: true,
                    poll: None,
                    latitude: None,
                    longitude: None,
                    location_name: None,
                    location_address: None,
                    is_deleted: false,
                    link_title: None,
                    link_description: None,
                    link_url: None,
                    link_thumb_path: None,
                    is_view_once: view_once,
                    sticker_audio_path: None,
                };
                let _ = self.archive.upsert_message(&dto, None, None, false);
                emit(&OutgoingEvent::MessageAdded {
                    message: dto,
                    notify: false,
                    preview_path: None,
                });
                if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }

                let internal_tx = self.internal_tx.clone();
                let chat_clone = chat_id.clone();
                let id_clone = id.clone();
                let data_dir = self.data_dir.clone();
                let mut ctx = build_reply_context(&self.archive, self.me_jid.as_deref(), self.me_lid.as_deref(), &chat_id, reply_to_id.as_deref(), reply_to_text.as_deref());
                attach_chat_expiration(&self.archive, &chat_id, &mut ctx);
                tokio::spawn(async move {
                    let result = async {
                        let prepared = tokio::task::spawn_blocking(move || prepare_image_for_whatsapp(&bytes))
                            .await
                            .map_err(|e| format!("Error preparando imagen: {e}"))??;
                        let final_size = prepared.jpeg_bytes.len() as u64;
                        if let Some(saved_path) =
                            persist_outgoing_media(&data_dir, &chat_clone, &id_clone, "jpg", &prepared.jpeg_bytes)
                        {
                            let _ = internal_tx.send(InternalEvent::SentMediaPersisted {
                                chat_id: chat_clone.clone(),
                                id: id_clone.clone(),
                                path: saved_path,
                                mime: "image/jpeg".to_owned(),
                                size: final_size,
                                duration_secs: None,
                            });
                        }
                        let upload = client
                            .upload(prepared.jpeg_bytes, MediaType::Image, UploadOptions::default())
                            .await
                            .map_err(|e| e.to_string())?;
                        let mut opts = ImageOptions::default()
                            .with_mimetype("image/jpeg")
                            .with_jpeg_thumbnail(prepared.jpeg_thumbnail);
                        if let Some(cap) = clean_caption {
                            opts = opts.with_caption(cap);
                        }
                        if let Some(ctx) = ctx {
                            opts.context_info = Some(Box::new(ctx));
                        }
                        let mut wa_msg = image_message(upload, opts);
                        if let Some(img) = wa_msg.image_message.as_option_mut() {
                            img.width = Some(prepared.width);
                            img.height = Some(prepared.height);
                        }
                        if view_once {
                            wa_msg = wrap_view_once(wa_msg, false);
                        }
                        let raw_bytes = wa_msg.encode_to_vec();
                        let _ = internal_tx.send(InternalEvent::SentRawProto {
                            chat_id: chat_clone.clone(),
                            id: id_clone.clone(),
                            raw: raw_bytes,
                        });
                        let msg_id = whatsapp_rust::MessageId::new(&id_clone).map_err(|e| e.to_string())?;
                        let options = SendOptions::default().with_message_id(msg_id);
                        client
                            .send(whatsapp_rust::SendRequest::new(&jid, wa_msg).with_options(options))
                            .await
                            .map_err(|e| e.to_string())
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::Sent {
                        chat_id: chat_clone,
                        id: id_clone,
                        error: result.err(),
                    });
                });
            }
            IncomingCommand::SendVideo {
                chat_id,
                path,
                caption,
                duration_secs,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
                view_once,
                gif_playback,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let bytes = match std::fs::read(&path) {
                    Ok(b) => b,
                    Err(err) => {
                        emit(&OutgoingEvent::Error {
                            message: format!("No se pudo leer el vídeo: {err}"),
                        });
                        return true;
                    }
                };
                let file_name = Path::new(&path)
                    .file_name()
                    .map(|n| n.to_string_lossy().into_owned())
                    .unwrap_or_else(|| "video.mp4".to_owned());
                let mime = mime_guess2::from_path(&path)
                    .first_or_octet_stream()
                    .essence_str()
                    .to_owned();
                let mime = if mime.starts_with("video/") {
                    mime
                } else {
                    "video/mp4".to_owned()
                };
                let file_size = bytes.len() as u64;
                let id = client.generate_message_id().into_string();
                let clean_caption = caption.filter(|c| !c.trim().is_empty());

                // Persist trimmed temp videos inside the account media cache so they remain playable in chat
                let mut stored_path = path.clone();
                let is_temp_trim = path.contains(".zapwin_tmp");
                if is_temp_trim {
                    let media_dir = self.data_dir.join("media").join(short_hash(&chat_id));
                    if std::fs::create_dir_all(&media_dir).is_ok() {
                        let clean_id: String = id
                            .chars()
                            .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
                            .collect();
                        let ext = ext_for_mime(&mime, Some(&file_name));
                        let target = media_dir.join(format!("{clean_id}.{ext}"));
                        if std::fs::write(&target, &bytes).is_ok() {
                            stored_path = target.to_string_lossy().into_owned();
                            let _ = std::fs::remove_file(&path);
                        }
                    }
                }

                let quoted = reply_to_id.as_ref().map(|qid| QuotedDto {
                    id: qid.clone(),
                    sender_name: reply_to_sender.clone().unwrap_or_else(|| "Mensaje".to_owned()),
                    text: reply_to_text.clone().unwrap_or_default(),
                });
                let display_text = clean_caption
                    .clone()
                    .unwrap_or_else(|| if gif_playback { "🎞️ GIF".to_owned() } else { "🎬 Vídeo".to_owned() });

                let video_src = PathBuf::from(stored_path.clone());
                let dto = MessageDto {
                    id: id.clone(),
                    chat_id: chat_id.clone(),
                    sender: self.me_jid.clone().unwrap_or_else(|| "me".to_owned()),
                    sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
                    from_me: true,
                    timestamp: now_unix(),
                    text: display_text,
                    kind: if gif_playback { "gif" } else { "video" }.to_owned(),
                    status: "pending".to_owned(),
                    quoted,
                    reactions: Vec::new(),
                    media_path: Some(stored_path),
                    media_mime: Some(mime.clone()),
                    media_filename: Some(file_name),
                    media_size: Some(file_size),
                    media_duration_secs: duration_secs,
                    is_edited: false,
                    is_starred: false,
                    has_downloadable_media: true,
                    poll: None,
                    latitude: None,
                    longitude: None,
                    location_name: None,
                    location_address: None,
                    is_deleted: false,
                    link_title: None,
                    link_description: None,
                    link_url: None,
                    link_thumb_path: None,
                    is_view_once: view_once && !gif_playback,
                    sticker_audio_path: None,
                };
                let _ = self.archive.upsert_message(&dto, None, None, false);
                emit(&OutgoingEvent::MessageAdded {
                    message: dto,
                    notify: false,
                    preview_path: None,
                });
                if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }

                let internal_tx = self.internal_tx.clone();
                let chat_clone = chat_id.clone();
                let id_clone = id.clone();
                let data_dir = self.data_dir.clone();
                let mut ctx = build_reply_context(&self.archive, self.me_jid.as_deref(), self.me_lid.as_deref(), &chat_id, reply_to_id.as_deref(), reply_to_text.as_deref());
                attach_chat_expiration(&self.archive, &chat_id, &mut ctx);
                tokio::spawn(async move {
                    let result = async {
                        let prepared = tokio::task::spawn_blocking(move || {
                            prepare_video_for_whatsapp(&video_src, gif_playback, duration_secs)
                        })
                        .await
                        .map_err(|e| format!("Error preparando vídeo: {e}"))??;
                        let final_size = prepared.mp4_bytes.len() as u64;
                        if let Some(saved_path) =
                            persist_outgoing_media(&data_dir, &chat_clone, &id_clone, "mp4", &prepared.mp4_bytes)
                        {
                            let _ = internal_tx.send(InternalEvent::SentMediaPersisted {
                                chat_id: chat_clone.clone(),
                                id: id_clone.clone(),
                                path: saved_path,
                                mime: "video/mp4".to_owned(),
                                size: final_size,
                                duration_secs: prepared.duration_secs,
                            });
                        }
                        let upload = client
                            .upload(prepared.mp4_bytes, MediaType::Video, UploadOptions::default())
                            .await
                            .map_err(|e| e.to_string())?;
                        let mut opts = VideoOptions::default().with_mimetype("video/mp4");
                        if let Some(secs) = prepared.duration_secs {
                            opts = opts.with_duration_seconds(secs);
                        }
                        if let Some(thumb) = prepared.jpeg_thumbnail {
                            opts = opts.with_jpeg_thumbnail(thumb);
                        }
                        if gif_playback {
                            opts = opts.with_gif_playback(true);
                        }
                        if let Some(cap) = clean_caption {
                            opts = opts.with_caption(cap);
                        }
                        if let Some(ctx) = ctx {
                            opts.context_info = Some(Box::new(ctx));
                        }
                        let mut wa_msg = video_message(upload, opts);
                        if let Some(vid) = wa_msg.video_message.as_option_mut() {
                            if let Some(w) = prepared.width {
                                vid.width = Some(w);
                            }
                            if let Some(h) = prepared.height {
                                vid.height = Some(h);
                            }
                        }
                        if view_once && !gif_playback {
                            wa_msg = wrap_view_once(wa_msg, false);
                        }
                        let raw_bytes = wa_msg.encode_to_vec();
                        let _ = internal_tx.send(InternalEvent::SentRawProto {
                            chat_id: chat_clone.clone(),
                            id: id_clone.clone(),
                            raw: raw_bytes,
                        });
                        let msg_id = whatsapp_rust::MessageId::new(&id_clone).map_err(|e| e.to_string())?;
                        let options = SendOptions::default().with_message_id(msg_id);
                        client
                            .send(whatsapp_rust::SendRequest::new(&jid, wa_msg).with_options(options))
                            .await
                            .map_err(|e| e.to_string())
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::Sent {
                        chat_id: chat_clone,
                        id: id_clone,
                        error: result.err(),
                    });
                });
            }
            IncomingCommand::SendDocument {
                chat_id,
                path,
                caption,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
                view_once,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let bytes = match std::fs::read(&path) {
                    Ok(b) => b,
                    Err(err) => {
                        emit(&OutgoingEvent::Error {
                            message: format!("No se pudo leer el archivo: {err}"),
                        });
                        return true;
                    }
                };
                let file_name = Path::new(&path)
                    .file_name()
                    .map(|n| n.to_string_lossy().into_owned())
                    .unwrap_or_else(|| "archivo".to_owned());
                let mime = mime_guess2::from_path(&path)
                    .first_or_octet_stream()
                    .essence_str()
                    .to_owned();
                let file_size = bytes.len() as u64;
                let id = client.generate_message_id().into_string();
                let clean_caption = caption.filter(|c| !c.trim().is_empty());
                let display_text = clean_caption.clone().unwrap_or_else(|| file_name.clone());
                let quoted = reply_to_id.as_ref().map(|qid| QuotedDto {
                    id: qid.clone(),
                    sender_name: reply_to_sender.clone().unwrap_or_else(|| "Mensaje".to_owned()),
                    text: reply_to_text.clone().unwrap_or_default(),
                });

                let is_video_view_once = view_once && mime.starts_with("video/");
                let dto = MessageDto {
                    id: id.clone(),
                    chat_id: chat_id.clone(),
                    sender: self.me_jid.clone().unwrap_or_else(|| "me".to_owned()),
                    sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
                    from_me: true,
                    timestamp: now_unix(),
                    text: if is_video_view_once && clean_caption.is_none() { "🎬 Vídeo".to_owned() } else { display_text },
                    kind: if is_video_view_once { "video" } else { "document" }.to_owned(),
                    status: "pending".to_owned(),
                    quoted,
                    reactions: Vec::new(),
                    media_path: Some(path.clone()),
                    media_mime: Some(mime.clone()),
                    media_filename: Some(file_name.clone()),
                    media_size: Some(file_size),
                    media_duration_secs: None,
                    is_edited: false,
                    is_starred: false,
                    has_downloadable_media: true,
                    poll: None,
                    latitude: None,
                    longitude: None,
                    location_name: None,
                    location_address: None,
                    is_deleted: false,
                    link_title: None,
                    link_description: None,
                    link_url: None,
                    link_thumb_path: None,
                    is_view_once: is_video_view_once,
                    sticker_audio_path: None,
                };
                let _ = self.archive.upsert_message(&dto, None, None, false);
                emit(&OutgoingEvent::MessageAdded {
                    message: dto,
                    notify: false,
                    preview_path: None,
                });
                if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }

                let internal_tx = self.internal_tx.clone();
                let chat_clone = chat_id.clone();
                let id_clone = id.clone();
                let doc_src = PathBuf::from(path.clone());
                let mut ctx = build_reply_context(&self.archive, self.me_jid.as_deref(), self.me_lid.as_deref(), &chat_id, reply_to_id.as_deref(), reply_to_text.as_deref());
                attach_chat_expiration(&self.archive, &chat_id, &mut ctx);
                tokio::spawn(async move {
                    let result = async {
                        let wa_msg = if is_video_view_once {
                            let prepared = tokio::task::spawn_blocking(move || {
                                prepare_video_for_whatsapp(&doc_src, false, None)
                            })
                            .await
                            .map_err(|e| format!("Error preparando vídeo: {e}"))??;
                            let upload = client
                                .upload(prepared.mp4_bytes, MediaType::Video, UploadOptions::default())
                                .await
                                .map_err(|e| e.to_string())?;
                            let mut opts = VideoOptions::default().with_mimetype("video/mp4");
                            if let Some(secs) = prepared.duration_secs {
                                opts = opts.with_duration_seconds(secs);
                            }
                            if let Some(thumb) = prepared.jpeg_thumbnail {
                                opts = opts.with_jpeg_thumbnail(thumb);
                            }
                            if let Some(cap) = clean_caption {
                                opts = opts.with_caption(cap);
                            }
                            if let Some(ctx) = ctx {
                                opts.context_info = Some(Box::new(ctx));
                            }
                            let mut vm = video_message(upload, opts);
                            if let Some(vid) = vm.video_message.as_option_mut() {
                                if let Some(w) = prepared.width {
                                    vid.width = Some(w);
                                }
                                if let Some(h) = prepared.height {
                                    vid.height = Some(h);
                                }
                            }
                            wrap_view_once(vm, false)
                        } else {
                            let upload = client
                                .upload(bytes, MediaType::Document, UploadOptions::default())
                                .await
                                .map_err(|e| e.to_string())?;
                            let mut opts = DocumentOptions::default()
                                .with_mimetype(mime)
                                .with_file_name(file_name.clone())
                                .with_title(file_name);
                            if let Some(cap) = clean_caption {
                                opts = opts.with_caption(cap);
                            }
                            if let Some(ctx) = ctx {
                                opts.context_info = Some(Box::new(ctx));
                            }
                            document_message(upload, opts)
                        };
                        let raw_bytes = wa_msg.encode_to_vec();
                        let _ = internal_tx.send(InternalEvent::SentRawProto {
                            chat_id: chat_clone.clone(),
                            id: id_clone.clone(),
                            raw: raw_bytes,
                        });
                        let msg_id = whatsapp_rust::MessageId::new(&id_clone).map_err(|e| e.to_string())?;
                        let options = SendOptions::default().with_message_id(msg_id);
                        client
                            .send(whatsapp_rust::SendRequest::new(&jid, wa_msg).with_options(options))
                            .await
                            .map_err(|e| e.to_string())
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::Sent {
                        chat_id: chat_clone,
                        id: id_clone,
                        error: result.err(),
                    });
                });
            }
            IncomingCommand::SendVoice {
                chat_id,
                path,
                duration_secs,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
                view_once,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let bytes = match std::fs::read(&path) {
                    Ok(b) => b,
                    Err(err) => {
                        emit(&OutgoingEvent::Error {
                            message: format!("No se pudo leer la nota de voz: {err}"),
                        });
                        return true;
                    }
                };
                let mime = if path.to_lowercase().ends_with(".ogg") {
                    "audio/ogg; codecs=opus".to_owned()
                } else {
                    "audio/mp4".to_owned()
                };
                let file_size = bytes.len() as u64;
                let id = client.generate_message_id().into_string();
                let quoted = reply_to_id.as_ref().map(|qid| QuotedDto {
                    id: qid.clone(),
                    sender_name: reply_to_sender.clone().unwrap_or_else(|| "Mensaje".to_owned()),
                    text: reply_to_text.clone().unwrap_or_default(),
                });

                let dto = MessageDto {
                    id: id.clone(),
                    chat_id: chat_id.clone(),
                    sender: self.me_jid.clone().unwrap_or_else(|| "me".to_owned()),
                    sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
                    from_me: true,
                    timestamp: now_unix(),
                    text: "🎤 Nota de voz".to_owned(),
                    kind: "voice".to_owned(),
                    status: "pending".to_owned(),
                    quoted,
                    reactions: Vec::new(),
                    media_path: Some(path.clone()),
                    media_mime: Some(mime.clone()),
                    media_filename: None,
                    media_size: Some(file_size),
                    media_duration_secs: Some(duration_secs.max(1)),
                    is_edited: false,
                    is_starred: false,
                    has_downloadable_media: true,
                    poll: None,
                    latitude: None,
                    longitude: None,
                    location_name: None,
                    location_address: None,
                    is_deleted: false,
                    link_title: None,
                    link_description: None,
                    link_url: None,
                    link_thumb_path: None,
                    is_view_once: view_once,
                    sticker_audio_path: None,
                };
                let _ = self.archive.upsert_message(&dto, None, None, false);
                emit(&OutgoingEvent::MessageAdded {
                    message: dto,
                    notify: false,
                    preview_path: None,
                });
                if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }

                let internal_tx = self.internal_tx.clone();
                let chat_clone = chat_id.clone();
                let id_clone = id.clone();
                let data_dir = self.data_dir.clone();
                let voice_src = PathBuf::from(path.clone());
                let mut ctx = build_reply_context(
                    &self.archive,
                    self.me_jid.as_deref(),
                    self.me_lid.as_deref(),
                    &chat_id,
                    reply_to_id.as_deref(),
                    reply_to_text.as_deref(),
                );
                attach_chat_expiration(&self.archive, &chat_id, &mut ctx);
                tokio::spawn(async move {
                    let result = async {
                        let prepared = tokio::task::spawn_blocking(move || {
                            prepare_voice_for_whatsapp(&voice_src, duration_secs.max(1))
                        })
                        .await
                        .map_err(|e| format!("Error preparando nota de voz: {e}"))??;
                        let final_size = prepared.ogg_bytes.len() as u64;
                        let ext = if prepared.mime.contains("ogg") { "ogg" } else { "m4a" };
                        if let Some(saved_path) =
                            persist_outgoing_media(&data_dir, &chat_clone, &id_clone, ext, &prepared.ogg_bytes)
                        {
                            let _ = internal_tx.send(InternalEvent::SentMediaPersisted {
                                chat_id: chat_clone.clone(),
                                id: id_clone.clone(),
                                path: saved_path,
                                mime: prepared.mime.clone(),
                                size: final_size,
                                duration_secs: Some(prepared.duration_secs),
                            });
                        }
                        let upload = client
                            .upload(prepared.ogg_bytes, MediaType::Audio, UploadOptions::default())
                            .await
                            .map_err(|e| e.to_string())?;
                        let mut opts = AudioOptions::default()
                            .with_mimetype(prepared.mime)
                            .with_duration_seconds(prepared.duration_secs)
                            .with_ptt(true)
                            .with_waveform(prepared.waveform);
                        if let Some(ctx) = ctx {
                            opts.context_info = Some(Box::new(ctx));
                        }
                        let mut wa_msg = audio_message(upload, opts);
                        if view_once {
                            wa_msg = wrap_view_once(wa_msg, true);
                        }
                        let raw_bytes = wa_msg.encode_to_vec();
                        let _ = internal_tx.send(InternalEvent::SentRawProto {
                            chat_id: chat_clone.clone(),
                            id: id_clone.clone(),
                            raw: raw_bytes,
                        });
                        let msg_id = whatsapp_rust::MessageId::new(&id_clone).map_err(|e| e.to_string())?;
                        let options = SendOptions::default().with_message_id(msg_id);
                        client
                            .send(whatsapp_rust::SendRequest::new(&jid, wa_msg).with_options(options))
                            .await
                            .map_err(|e| e.to_string())
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::Sent {
                        chat_id: chat_clone,
                        id: id_clone,
                        error: result.err(),
                    });
                });
            }
            IncomingCommand::SendSticker {
                chat_id,
                path,
                audio_path,
                pack_name,
                publisher,
                crop_square,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
            } => {
                self.send_sticker_now(
                    chat_id,
                    path,
                    audio_path,
                    pack_name,
                    publisher,
                    crop_square,
                    reply_to_id,
                    reply_to_sender,
                    reply_to_text,
                );
            }
            IncomingCommand::SendVideoSticker {
                chat_id,
                video_path,
                start_secs,
                duration_secs,
                include_audio,
                crop_square,
                pack_name,
                publisher,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
            } => {
                if self.client.is_none() {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                }
                let out_dir = self.data_dir.join("stickers").join("video_tmp");
                let src = PathBuf::from(video_path);
                let tx = self.internal_tx.clone();
                tokio::task::spawn_blocking(move || {
                    let result = create_sticker_from_video(
                        &src,
                        &out_dir,
                        start_secs,
                        duration_secs,
                        include_audio,
                        crop_square,
                    );
                    let _ = tx.send(InternalEvent::VideoStickerPrepared {
                        chat_id,
                        pack_name,
                        publisher,
                        reply_to_id,
                        reply_to_sender,
                        reply_to_text,
                        result,
                    });
                });
            }
            IncomingCommand::SendGif {
                chat_id,
                path,
                caption,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let bytes = match std::fs::read(&path) {
                    Ok(b) => b,
                    Err(err) => {
                        emit(&OutgoingEvent::Error {
                            message: format!("No se pudo leer el GIF: {err}"),
                        });
                        return true;
                    }
                };
                let file_size = bytes.len() as u64;
                let id = client.generate_message_id().into_string();
                let clean_caption = caption.filter(|c| !c.trim().is_empty());
                let display_text = clean_caption.clone().unwrap_or_else(|| "🎞️ GIF".to_owned());
                let quoted = reply_to_id.as_ref().map(|qid| QuotedDto {
                    id: qid.clone(),
                    sender_name: reply_to_sender.clone().unwrap_or_else(|| "Mensaje".to_owned()),
                    text: reply_to_text.clone().unwrap_or_default(),
                });

                let dto = MessageDto {
                    id: id.clone(),
                    chat_id: chat_id.clone(),
                    sender: self.me_jid.clone().unwrap_or_else(|| "me".to_owned()),
                    sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
                    from_me: true,
                    timestamp: now_unix(),
                    text: display_text,
                    kind: "gif".to_owned(),
                    status: "pending".to_owned(),
                    quoted,
                    reactions: Vec::new(),
                    media_path: Some(path.clone()),
                    media_mime: Some("video/mp4".to_owned()),
                    media_filename: Path::new(&path).file_name().map(|n| n.to_string_lossy().into_owned()),
                    media_size: Some(file_size),
                    media_duration_secs: None,
                    is_edited: false,
                    is_starred: false,
                    has_downloadable_media: true,
                    poll: None,
                    latitude: None,
                    longitude: None,
                    location_name: None,
                    location_address: None,
                    is_deleted: false,
                    link_title: None,
                    link_description: None,
                    link_url: None,
                    link_thumb_path: None,
                    is_view_once: false,
                    sticker_audio_path: None,
                };
                let _ = self.archive.upsert_message(&dto, None, None, false);
                emit(&OutgoingEvent::MessageAdded {
                    message: dto,
                    notify: false,
                    preview_path: None,
                });
                if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }

                let internal_tx = self.internal_tx.clone();
                let chat_clone = chat_id.clone();
                let id_clone = id.clone();
                let data_dir = self.data_dir.clone();
                let gif_src = PathBuf::from(path.clone());
                let mut ctx = build_reply_context(
                    &self.archive,
                    self.me_jid.as_deref(),
                    self.me_lid.as_deref(),
                    &chat_id,
                    reply_to_id.as_deref(),
                    reply_to_text.as_deref(),
                );
                attach_chat_expiration(&self.archive, &chat_id, &mut ctx);
                tokio::spawn(async move {
                    let result = async {
                        let prepared = tokio::task::spawn_blocking(move || {
                            prepare_video_for_whatsapp(&gif_src, true, None)
                        })
                        .await
                        .map_err(|e| format!("Error preparando GIF: {e}"))??;
                        let final_size = prepared.mp4_bytes.len() as u64;
                        if let Some(saved_path) =
                            persist_outgoing_media(&data_dir, &chat_clone, &id_clone, "mp4", &prepared.mp4_bytes)
                        {
                            let _ = internal_tx.send(InternalEvent::SentMediaPersisted {
                                chat_id: chat_clone.clone(),
                                id: id_clone.clone(),
                                path: saved_path,
                                mime: "video/mp4".to_owned(),
                                size: final_size,
                                duration_secs: prepared.duration_secs,
                            });
                        }
                        let upload = client
                            .upload(prepared.mp4_bytes, MediaType::Video, UploadOptions::default())
                            .await
                            .map_err(|e| e.to_string())?;
                        let mut opts = VideoOptions::default()
                            .with_mimetype("video/mp4")
                            .with_gif_playback(true);
                        if let Some(secs) = prepared.duration_secs {
                            opts = opts.with_duration_seconds(secs);
                        }
                        if let Some(thumb) = prepared.jpeg_thumbnail {
                            opts = opts.with_jpeg_thumbnail(thumb);
                        }
                        if let Some(cap) = clean_caption {
                            opts = opts.with_caption(cap);
                        }
                        if let Some(ctx) = ctx {
                            opts.context_info = Some(Box::new(ctx));
                        }
                        let mut wa_msg = video_message(upload, opts);
                        if let Some(vid) = wa_msg.video_message.as_option_mut() {
                            if let Some(w) = prepared.width {
                                vid.width = Some(w);
                            }
                            if let Some(h) = prepared.height {
                                vid.height = Some(h);
                            }
                        }
                        let raw_bytes = wa_msg.encode_to_vec();
                        let _ = internal_tx.send(InternalEvent::SentRawProto {
                            chat_id: chat_clone.clone(),
                            id: id_clone.clone(),
                            raw: raw_bytes,
                        });
                        let msg_id = whatsapp_rust::MessageId::new(&id_clone).map_err(|e| e.to_string())?;
                        let options = SendOptions::default().with_message_id(msg_id);
                        client
                            .send(whatsapp_rust::SendRequest::new(&jid, wa_msg).with_options(options))
                            .await
                            .map_err(|e| e.to_string())
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::Sent {
                        chat_id: chat_clone,
                        id: id_clone,
                        error: result.err(),
                    });
                });
            }
            IncomingCommand::SendLocation {
                chat_id,
                latitude,
                longitude,
                name,
                address,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let clean_name = name.filter(|s| !s.trim().is_empty());
                let clean_addr = address.filter(|s| !s.trim().is_empty());
                let label = clean_name
                    .clone()
                    .or_else(|| clean_addr.clone())
                    .unwrap_or_else(|| format!("{latitude:.5}, {longitude:.5}"));

                let mut wa_msg = wa::Message::default();
                let mut loc = wa::message::LocationMessage::default();
                loc.degrees_latitude = Some(latitude);
                loc.degrees_longitude = Some(longitude);
                loc.name = clean_name.clone();
                loc.address = clean_addr.clone();
                let mut loc_ctx = build_reply_context(&self.archive, self.me_jid.as_deref(), self.me_lid.as_deref(), &chat_id, reply_to_id.as_deref(), reply_to_text.as_deref());
                attach_chat_expiration(&self.archive, &chat_id, &mut loc_ctx);
                if let Some(ctx) = loc_ctx {
                    loc.context_info = MessageField::some(ctx);
                }
                wa_msg.location_message = MessageField::some(loc);

                let id = client.generate_message_id().into_string();
                let quoted = reply_to_id.as_ref().map(|qid| QuotedDto {
                    id: qid.clone(),
                    sender_name: reply_to_sender.clone().unwrap_or_else(|| "Mensaje".to_owned()),
                    text: reply_to_text.clone().unwrap_or_default(),
                });
                let raw = wa_msg.encode_to_vec();
                let dto = MessageDto {
                    id: id.clone(),
                    chat_id: chat_id.clone(),
                    sender: self.me_jid.clone().unwrap_or_else(|| "me".to_owned()),
                    sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
                    from_me: true,
                    timestamp: now_unix(),
                    text: format!("📍 {label}"),
                    kind: "location".to_owned(),
                    status: "pending".to_owned(),
                    quoted,
                    reactions: Vec::new(),
                    media_path: None,
                    media_mime: None,
                    media_filename: None,
                    media_size: None,
                    media_duration_secs: None,
                    is_edited: false,
                    is_starred: false,
                    has_downloadable_media: false,
                    poll: None,
                    latitude: Some(latitude),
                    longitude: Some(longitude),
                    location_name: clean_name,
                    location_address: clean_addr,
                    is_deleted: false,
                    link_title: None,
                    link_description: None,
                    link_url: None,
                    link_thumb_path: None,
                    is_view_once: false,
                    sticker_audio_path: None,
                };
                let _ = self.archive.upsert_message(&dto, Some(&raw), None, false);
                emit(&OutgoingEvent::MessageAdded {
                    message: dto,
                    notify: false,
                    preview_path: None,
                });
                if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }

                let internal_tx = self.internal_tx.clone();
                let chat_clone = chat_id.clone();
                let id_clone = id.clone();
                tokio::spawn(async move {
                    let result = async {
                        let msg_id = whatsapp_rust::MessageId::new(&id_clone).map_err(|e| e.to_string())?;
                        let options = SendOptions::default().with_message_id(msg_id);
                        client
                            .send(whatsapp_rust::SendRequest::new(&jid, wa_msg).with_options(options))
                            .await
                            .map_err(|e| e.to_string())
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::Sent {
                        chat_id: chat_clone,
                        id: id_clone,
                        error: result.err(),
                    });
                });
            }
            IncomingCommand::ListStickers => {
                self.emit_stickers();
            }
            IncomingCommand::SaveSticker { path, audio_path } => {
                let src = Path::new(&path);
                let webp_cand = src.with_extension("webp");
                let source_for_webp = if webp_cand.exists() { webp_cand.as_path() } else { src };
                match ensure_sticker_webp(source_for_webp, false) {
                    Ok((webp_bytes, _, _, _)) => {
                        let stickers_dir = self.data_dir.join("stickers");
                        let _ = std::fs::create_dir_all(&stickers_dir);
                        let hash_hex = sticker_content_id(&webp_bytes);
                        let saved_webp = stickers_dir.join(format!("fav_{hash_hex}.webp"));
                        let saved_base = stickers_dir.join(format!("fav_{hash_hex}"));
                        let _ = std::fs::write(&saved_webp, &webp_bytes);
                        let preview_path = render_sticker_preview(&saved_webp, &saved_base)
                            .unwrap_or_else(|_| path.clone());
                        let webp_str = saved_webp.to_string_lossy().into_owned();
                        let saved_audio = audio_path
                            .as_deref()
                            .filter(|p| !p.trim().is_empty() && Path::new(p).exists())
                            .and_then(|ap| {
                                let dst = stickers_dir.join(format!("fav_{hash_hex}.ogg"));
                                std::fs::copy(ap, &dst).ok()?;
                                Some(dst.to_string_lossy().into_owned())
                            });
                        let _ = self.archive.upsert_sticker(
                            &hash_hex,
                            &preview_path,
                            Some(&webp_str),
                            saved_audio.as_deref(),
                            true,
                            false,
                            false,
                            now_unix(),
                        );
                        self.emit_stickers();
                    }
                    Err(err) => {
                        emit(&OutgoingEvent::Error {
                            message: format!("No se pudo guardar el sticker: {err}"),
                        });
                    }
                }
            }
            IncomingCommand::ToggleFavoriteSticker { id, is_favorite } => {
                if let Ok(meta_opt) = self.archive.set_sticker_favorite(&id, is_favorite) {
                    self.emit_stickers();
                    // Two-way sync favorite/unfavorite sticker back to phone via AppState RegularLow when CDN metadata is known
                    if let (Some(client), Some((Some(filehash), Some(meta_json)))) =
                        (self.client.clone(), meta_opt)
                    {
                        if let Ok(meta) = serde_json::from_str::<StoredStickerWaMeta>(&meta_json) {
                            tokio::spawn(async move {
                                let mut act = wa::sync_action_value::StickerAction::default();
                                act.url = meta.url;
                                act.direct_path = meta.direct_path;
                                act.media_key = meta.media_key.as_deref().and_then(decode_base64_std);
                                act.file_enc_sha256 = meta.file_enc_sha256.as_deref().and_then(decode_base64_std);
                                act.mimetype = meta.mimetype;
                                act.width = meta.width;
                                act.height = meta.height;
                                act.file_length = meta.file_length;
                                act.is_favorite = Some(is_favorite);
                                let mut val = wa::SyncActionValue::default();
                                val.timestamp = Some(now_unix().saturating_mul(1000));
                                val.sticker_action = MessageField::some(act);
                                let _ = client
                                    .send_app_state_action(
                                        &whatsapp_rust::schemas::FAVORITE_STICKER,
                                        &[filehash.as_str()],
                                        &val,
                                    )
                                    .await;
                            });
                        }
                    }
                }
            }
            IncomingCommand::RemoveSticker { id } => {
                let _ = self.archive.remove_favorite_sticker(&id);
                self.emit_stickers();
            }
            IncomingCommand::ListStatuses => {
                self.emit_statuses();
            }
            IncomingCommand::MarkStatusViewed { status_id } => {
                let _ = self.archive.mark_status_viewed(&status_id);
            }
            IncomingCommand::PostTextStatus {
                text,
                background_argb,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let recipients: Vec<Jid> = self
                    .archive
                    .status_recipient_jids(250)
                    .into_iter()
                    .filter_map(|s| s.parse::<Jid>().ok())
                    .collect();
                if recipients.is_empty() {
                    emit(&OutgoingEvent::Error {
                        message: "No hay contactos sincronizados aún para compartir el estado.".to_owned(),
                    });
                    return true;
                }
                let me_jid = self.me_jid.clone().unwrap_or_else(|| "me".to_owned());
                let me_name = self.me_name.clone().unwrap_or_else(|| "Mi estado".to_owned());
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let res = client
                        .status()
                        .send_text(
                            &text,
                            background_argb,
                            wa::message::extended_text_message::FontType::SYSTEM,
                            &recipients,
                            StatusSendOptions::default(),
                        )
                        .await;
                    match res {
                        Ok(sent) => {
                            let dto = StatusUpdateDto {
                                id: sent.message_id.into_string(),
                                sender_jid: me_jid,
                                sender_name: me_name,
                                from_me: true,
                                timestamp: now_unix(),
                                kind: "text".to_owned(),
                                text,
                                media_path: None,
                                media_mime: None,
                                background_argb: Some(background_argb),
                                is_viewed: true,
                            };
                            let _ = tx.send(InternalEvent::StatusPosted {
                                status: Some(dto),
                                error: None,
                            });
                        }
                        Err(e) => {
                            let _ = tx.send(InternalEvent::StatusPosted {
                                status: None,
                                error: Some(e.to_string()),
                            });
                        }
                    }
                });
            }
            IncomingCommand::PostImageStatus { path, caption } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let bytes = match std::fs::read(&path) {
                    Ok(b) => b,
                    Err(e) => {
                        emit(&OutgoingEvent::Error {
                            message: format!("No se pudo leer la imagen para el estado: {e}"),
                        });
                        return true;
                    }
                };
                let recipients: Vec<Jid> = self
                    .archive
                    .status_recipient_jids(250)
                    .into_iter()
                    .filter_map(|s| s.parse::<Jid>().ok())
                    .collect();
                if recipients.is_empty() {
                    emit(&OutgoingEvent::Error {
                        message: "No hay contactos sincronizados aún para compartir el estado.".to_owned(),
                    });
                    return true;
                }
                let me_jid = self.me_jid.clone().unwrap_or_else(|| "me".to_owned());
                let me_name = self.me_name.clone().unwrap_or_else(|| "Mi estado".to_owned());
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let res = async {
                        let prepared = tokio::task::spawn_blocking(move || prepare_image_for_whatsapp(&bytes))
                            .await
                            .map_err(|e| format!("Error preparando imagen de estado: {e}"))??;
                        let upload = client
                            .upload(prepared.jpeg_bytes, MediaType::Image, UploadOptions::default())
                            .await
                            .map_err(|e| e.to_string())?;
                        client
                            .status()
                            .send_image(
                                upload,
                                prepared.jpeg_thumbnail,
                                caption.as_deref(),
                                &recipients,
                                StatusSendOptions::default(),
                            )
                            .await
                            .map_err(|e| e.to_string())
                    }
                    .await;
                    match res {
                        Ok(sent) => {
                            let dto = StatusUpdateDto {
                                id: sent.message_id.into_string(),
                                sender_jid: me_jid,
                                sender_name: me_name,
                                from_me: true,
                                timestamp: now_unix(),
                                kind: "image".to_owned(),
                                text: caption.unwrap_or_default(),
                                media_path: Some(path),
                                media_mime: Some("image/jpeg".to_owned()),
                                background_argb: None,
                                is_viewed: true,
                            };
                            let _ = tx.send(InternalEvent::StatusPosted {
                                status: Some(dto),
                                error: None,
                            });
                        }
                        Err(e) => {
                            let _ = tx.send(InternalEvent::StatusPosted {
                                status: None,
                                error: Some(e),
                            });
                        }
                    }
                });
            }
            IncomingCommand::SendPoll {
                chat_id,
                question,
                options,
                allow_multiple,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let selectable = if allow_multiple { 0u32 } else { 1u32 };
                let internal_tx = self.internal_tx.clone();
                let q_clone = question.clone();
                let opts_clone = options.clone();
                tokio::spawn(async move {
                    let res = client
                        .polls()
                        .create(jid, &q_clone, &opts_clone, selectable)
                        .await
                        .map(|created| {
                            (
                                created.send_result().message_id.to_string(),
                                created.secret().as_bytes().to_vec(),
                            )
                        })
                        .map_err(|e| e.to_string());
                    let _ = internal_tx.send(InternalEvent::PollCreated {
                        chat_id,
                        question,
                        options,
                        allow_multiple,
                        result: res,
                    });
                });
            }
            IncomingCommand::VotePoll {
                chat_id,
                message_id,
                option_index,
            } => {
                if chat_id.ends_with("@newsletter") {
                    if let Some((server_id, msg_dto)) =
                        self.channel_polls.get_mut(&(chat_id.clone(), message_id.clone()))
                    {
                        if let Some(ref mut poll) = msg_dto.poll {
                            if option_index < poll.options.len() {
                                let was_selected = poll.options[option_index].voted_by_me;
                                if poll.allow_multiple {
                                    poll.options[option_index].voted_by_me = !was_selected;
                                    if was_selected {
                                        poll.options[option_index].votes =
                                            poll.options[option_index].votes.saturating_sub(1);
                                    } else {
                                        poll.options[option_index].votes =
                                            poll.options[option_index].votes.saturating_add(1);
                                    }
                                } else {
                                    for (i, opt) in poll.options.iter_mut().enumerate() {
                                        if i == option_index {
                                            opt.voted_by_me = !was_selected;
                                            if was_selected {
                                                opt.votes = opt.votes.saturating_sub(1);
                                            } else {
                                                opt.votes = opt.votes.saturating_add(1);
                                            }
                                        } else if opt.voted_by_me {
                                            opt.voted_by_me = false;
                                            opt.votes = opt.votes.saturating_sub(1);
                                        }
                                    }
                                }
                                poll.total_votes = poll.options.iter().map(|o| o.votes).sum();
                                let option_hashes: Vec<[u8; 32]> = poll
                                    .options
                                    .iter()
                                    .filter(|o| o.voted_by_me)
                                    .map(|o| {
                                        let digest = Sha256::digest(o.text.as_bytes());
                                        let mut arr = [0u8; 32];
                                        arr.copy_from_slice(&digest);
                                        arr
                                    })
                                    .collect();
                                let sid = *server_id;
                                let updated_msg = msg_dto.clone();
                                emit(&OutgoingEvent::MessageUpdated {
                                    message: updated_msg,
                                });
                                if let (Some(client), Ok(jid)) =
                                    (self.client.clone(), chat_id.parse::<Jid>())
                                {
                                    tokio::spawn(async move {
                                        let _ = client
                                            .newsletter()
                                            .send_poll_vote_raw(&jid, sid, &option_hashes)
                                            .await;
                                    });
                                }
                            }
                        }
                    }
                    return true;
                }
                if let Ok(Some((updated, selected_names, secret, sender))) =
                    self.archive
                        .toggle_my_poll_vote(&chat_id, &message_id, option_index)
                {
                    emit(&OutgoingEvent::MessageUpdated { message: updated });
                    if let (Some(client), Ok(jid), Some(secret_bytes)) =
                        (self.client.clone(), chat_id.parse::<Jid>(), secret)
                    {
                        if secret_bytes.len() == 32 {
                            let creator_str = if sender == "me" || self.me_jids().iter().any(|m| strip_device_from_jid(m) == strip_device_from_jid(&sender)) {
                                self.me_lid
                                    .as_deref()
                                    .filter(|s| !s.is_empty())
                                    .map(strip_device_from_jid)
                                    .or_else(|| self.me_jid.as_deref().map(|m| prefer_lid_jid(&self.archive, m)))
                                    .unwrap_or(sender)
                            } else {
                                prefer_lid_jid(&self.archive, &sender)
                            };
                            if let Ok(creator) = creator_str.parse::<Jid>() {
                                let mut arr = [0u8; 32];
                                arr.copy_from_slice(&secret_bytes);
                                tokio::spawn(async move {
                                    let _ = client
                                        .polls()
                                        .vote_raw(jid, &message_id, &creator, &arr, &selected_names)
                                        .await;
                                });
                            }
                        }
                    }
                }
            }
            IncomingCommand::ForwardMessage {
                from_chat_id,
                message_id,
                to_chat_id,
            } => {
                let Ok(Some(source)) = self.archive.get_message(&from_chat_id, &message_id) else {
                    return true;
                };
                let raw_opt = self
                    .archive
                    .get_quote_source(&from_chat_id, &message_id)
                    .and_then(|(_, _, r)| r);

                // Preferred native WhatsApp protocol path (mirrors ZapFast): relay existing CDN reference
                // via prepare_for_forward() without re-uploading, preserving media, forwarding_score, and expiration.
                if let (Some(client), Ok(dest_jid), Some(raw_bytes)) =
                    (self.client.clone(), to_chat_id.parse::<Jid>(), raw_opt.filter(|b| !b.is_empty()))
                {
                    if let Ok(decoded) = wa::Message::decode_from_slice(&raw_bytes) {
                        let mut wa_msg = decoded.get_base_message().prepare_for_forward();
                        let dest_exp = self.archive.get_chat_disappearing_secs(&to_chat_id);
                        let mut fwd_ctx = extract_any_context_info(&wa_msg).cloned().unwrap_or_default();
                        fwd_ctx.expiration = (dest_exp > 0).then_some(dest_exp);
                        fwd_ctx.ephemeral_setting_timestamp = None;
                        fwd_ctx.ephemeral_shared_secret = None;
                        clear_everyone_mention_flag(&mut fwd_ctx);
                        if source.from_me {
                            fwd_ctx.is_forwarded = None;
                            fwd_ctx.forwarding_score = None;
                        }
                        let _ = wa_msg.set_context_info(fwd_ctx);

                        let new_id = client.generate_message_id().into_string();
                        let encoded = wa_msg.encode_to_vec();
                        let dto = MessageDto {
                            id: new_id.clone(),
                            chat_id: to_chat_id.clone(),
                            sender: self.me_lid.clone().or_else(|| self.me_jid.clone()).unwrap_or_else(|| "me".to_owned()),
                            sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
                            from_me: true,
                            timestamp: now_unix(),
                            text: source.text.clone(),
                            kind: source.kind.clone(),
                            status: "pending".to_owned(),
                            quoted: None,
                            reactions: Vec::new(),
                            media_path: source.media_path.clone(),
                            media_mime: source.media_mime.clone(),
                            media_filename: source.media_filename.clone(),
                            media_size: source.media_size,
                            media_duration_secs: source.media_duration_secs,
                            is_edited: false,
                            is_starred: false,
                            has_downloadable_media: source.has_downloadable_media,
                            poll: None,
                            latitude: source.latitude,
                            longitude: source.longitude,
                            location_name: source.location_name.clone(),
                            location_address: source.location_address.clone(),
                            is_deleted: false,
                            link_title: source.link_title.clone(),
                            link_description: source.link_description.clone(),
                            link_url: source.link_url.clone(),
                            link_thumb_path: source.link_thumb_path.clone(),
                            is_view_once: false,
                            sticker_audio_path: source.sticker_audio_path.clone(),
                        };
                        let _ = self.archive.upsert_message(&dto, Some(&encoded), None, false);
                        emit(&OutgoingEvent::MessageAdded {
                            message: dto,
                            notify: false,
                            preview_path: None,
                        });
                        if let Ok(Some(chat)) = self.archive.get_chat(&to_chat_id) {
                            emit(&OutgoingEvent::ChatUpdated { chat });
                        }

                        let internal_tx = self.internal_tx.clone();
                        let chat_clone = to_chat_id.clone();
                        let id_clone = new_id.clone();
                        tokio::spawn(async move {
                            let result = async {
                                let mid = whatsapp_rust::MessageId::new(&id_clone).map_err(|e| e.to_string())?;
                                let options = SendOptions::default().with_message_id(mid);
                                client
                                    .send(whatsapp_rust::SendRequest::new(&dest_jid, wa_msg).with_options(options))
                                    .await
                                    .map_err(|e| e.to_string())
                            }
                            .await;
                            let _ = internal_tx.send(InternalEvent::Sent {
                                chat_id: chat_clone,
                                id: id_clone,
                                error: result.err(),
                            });
                        });
                        return true;
                    }
                }

                // Fallback when raw_proto is unavailable (legacy/local rows)
                if let Some(ref media_path) = source.media_path {
                    if Path::new(media_path).exists() && source.kind == "image" {
                        return Box::pin(self.handle_command(IncomingCommand::SendImage {
                            chat_id: to_chat_id,
                            path: media_path.clone(),
                            caption: Some(source.text),
                            reply_to_id: None,
                            reply_to_sender: None,
                            reply_to_text: None,
                            view_once: false,
                        }))
                        .await;
                    } else if Path::new(media_path).exists() && source.kind == "video" {
                        return Box::pin(self.handle_command(IncomingCommand::SendVideo {
                            chat_id: to_chat_id,
                            path: media_path.clone(),
                            caption: Some(source.text),
                            duration_secs: source.media_duration_secs,
                            gif_playback: false,
                            reply_to_id: None,
                            reply_to_sender: None,
                            reply_to_text: None,
                            view_once: false,
                        }))
                        .await;
                    } else if Path::new(media_path).exists() && source.kind == "voice" {
                        return Box::pin(self.handle_command(IncomingCommand::SendVoice {
                            chat_id: to_chat_id,
                            path: media_path.clone(),
                            duration_secs: source.media_duration_secs.unwrap_or(1),
                            reply_to_id: None,
                            reply_to_sender: None,
                            reply_to_text: None,
                            view_once: false,
                        }))
                        .await;
                    } else if Path::new(media_path).exists() && source.kind == "sticker" {
                        let webp_cand = Path::new(media_path).with_extension("webp");
                        let send_src = if webp_cand.exists() {
                            webp_cand.to_string_lossy().into_owned()
                        } else {
                            media_path.clone()
                        };
                        self.send_sticker_now(
                            to_chat_id,
                            send_src,
                            source.sticker_audio_path.clone(),
                            None,
                            None,
                            false,
                            None,
                            None,
                            None,
                        );
                        return true;
                    } else if Path::new(media_path).exists() && source.kind == "document" {
                        return Box::pin(self.handle_command(IncomingCommand::SendDocument {
                            chat_id: to_chat_id,
                            path: media_path.clone(),
                            caption: Some(source.text),
                            reply_to_id: None,
                            reply_to_sender: None,
                            reply_to_text: None,
                            view_once: false,
                        }))
                        .await;
                    }
                }
                return Box::pin(self.handle_command(IncomingCommand::SendText {
                    chat_id: to_chat_id,
                    text: source.text,
                    reply_to_id: None,
                    reply_to_sender: None,
                    reply_to_text: None,
                    mentioned_jids: Vec::new(),
                }))
                .await;
            }
            IncomingCommand::PinMessage {
                chat_id,
                message_id,
                pin,
                duration_seconds,
            } => {
                let dur = duration_seconds.unwrap_or(7 * 86400);
                let target_msg = self.archive.get_message(&chat_id, &message_id).ok().flatten();
                let from_me = target_msg.as_ref().map(|m| m.from_me).unwrap_or(false);
                let sender_jid = target_msg.as_ref().map(|m| m.sender.clone()).unwrap_or_default();
                let sender_name = target_msg
                    .as_ref()
                    .map(|m| if m.from_me { "Tú".to_owned() } else { m.sender_name.clone() })
                    .unwrap_or_else(|| "Mensaje".to_owned());
                let preview = target_msg
                    .as_ref()
                    .map(|m| {
                        let t = m.text.trim();
                        if !t.is_empty() {
                            t.chars().take(120).collect::<String>()
                        } else if let Some(ref mt) = m.media_mime {
                            format!("[{mt}]")
                        } else {
                            "Mensaje fijado".to_owned()
                        }
                    })
                    .unwrap_or_else(|| "Mensaje fijado".to_owned());

                if pin {
                    let expires_at = now_unix() + dur as i64;
                    let _ = self.archive.set_pinned_message(&chat_id, &message_id, &preview, &sender_name, expires_at);
                    emit(&OutgoingEvent::PinnedMessageUpdated {
                        chat_id: chat_id.clone(),
                        message_id: Some(message_id.clone()),
                        preview: Some(preview),
                        sender_name: Some(sender_name),
                    });
                } else {
                    let _ = self.archive.clear_pinned_message(&chat_id);
                    emit(&OutgoingEvent::PinnedMessageUpdated {
                        chat_id: chat_id.clone(),
                        message_id: None,
                        preview: None,
                        sender_name: None,
                    });
                }

                if let (Some(client), Ok(chat_jid)) = (self.client.clone(), chat_id.parse::<Jid>()) {
                    let participant = if chat_jid.is_group() && !from_me && !sender_jid.is_empty() {
                        Some(prefer_lid_jid(&self.archive, &sender_jid))
                    } else {
                        None
                    };
                    let pin_type = if pin {
                        wa::message::pin_in_chat_message::Type::PIN_FOR_ALL
                    } else {
                        wa::message::pin_in_chat_message::Type::UNPIN_FOR_ALL
                    };
                    let mut wa_msg = wa::Message::default();
                    let pin_payload = wa_msg.pin_in_chat_message.get_or_insert_default();
                    let key = pin_payload.key.get_or_insert_default();
                    key.remote_jid = Some(chat_id.clone());
                    key.from_me = Some(from_me);
                    key.id = Some(message_id);
                    key.participant = participant;
                    pin_payload.r#type = Some(pin_type);
                    pin_payload.sender_timestamp_ms = Some(now_unix() * 1000);
                    let mctx = wa_msg.message_context_info.get_or_insert_default();
                    mctx.message_add_on_duration_in_secs = Some(dur);
                    tokio::spawn(async move {
                        let _ = client.send_message(chat_jid, wa_msg).await;
                    });
                }
            }
            IncomingCommand::ToggleStar { chat_id, message_id } => {
                if let Ok(Some(updated)) = self.archive.toggle_star(&chat_id, &message_id) {
                    let now_starred = updated.is_starred;
                    let from_me = updated.from_me;
                    let sender = updated.sender.clone();
                    emit(&OutgoingEvent::MessageUpdated { message: updated });
                    self.emit_starred();

                    // Sync star / unstar to WhatsApp phone via App State RegularHigh
                    if let (Some(client), Ok(chat_jid), Ok(mid)) = (
                        self.client.clone(),
                        chat_id.parse::<Jid>(),
                        MessageId::new(message_id),
                    ) {
                        let participant = if chat_jid.is_group() && !from_me {
                            prefer_lid_jid(&self.archive, &sender).parse::<Jid>().ok()
                        } else {
                            None
                        };
                        tokio::spawn(async move {
                            if let Ok(target) =
                                MessageRef::new(&chat_jid, mid, participant.as_ref(), from_me)
                            {
                                let _ = if now_starred {
                                    client.chat_actions().star_message(&target).await
                                } else {
                                    client.chat_actions().unstar_message(&target).await
                                };
                            }
                        });
                    }
                }
            }
            IncomingCommand::ListStarred => {
                self.emit_starred();
            }
            IncomingCommand::ListCalls => {
                self.emit_calls();
            }
            IncomingCommand::ListCommunities => {
                self.fetch_communities();
            }
            IncomingCommand::JoinSubgroup {
                community_id,
                subgroup_id,
                name,
            } => {
                let clean_name = name.as_deref().filter(|s| !s.trim().is_empty());
                if let Some(n) = clean_name {
                    let _ = self.archive.upsert_contact_with_priority(&subgroup_id, n, 3);
                }
                let _ = self.archive.ensure_chat(&subgroup_id, clean_name, true, now_unix());
                if let Ok(Some(chat)) = self.archive.get_chat(&subgroup_id) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
                if let (Some(client), Ok(cjid), Ok(sjid)) = (
                    self.client.clone(),
                    community_id.parse::<Jid>(),
                    subgroup_id.parse::<Jid>(),
                ) {
                    tokio::spawn(async move {
                        let _ = client.community().join_subgroup(cjid, sjid).await;
                    });
                }
            }
            IncomingCommand::OpenSubgroup { chat_id, name } => {
                let canonical = self.archive.canonical_chat_id(&chat_id);
                let clean_name = name.as_deref().filter(|s| !s.trim().is_empty());
                if let Some(n) = clean_name {
                    let _ = self.archive.upsert_contact_with_priority(&canonical, n, 3);
                }
                let _ = self.archive.ensure_chat(&canonical, clean_name, true, now_unix());
                if let Ok(Some(chat)) = self.archive.get_chat(&canonical) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
            }
            IncomingCommand::ListChannels => {
                self.fetch_channels();
            }
            IncomingCommand::LoadChannelMessages { channel_id } => {
                let Some(client) = self.client.clone() else {
                    return true;
                };
                let Ok(jid) = channel_id.parse::<Jid>() else {
                    return true;
                };
                let tx = self.internal_tx.clone();
                let data_dir = self.data_dir.clone();
                tokio::spawn(async move {
                    if let Ok(msgs) = client.newsletter().get_messages(jid, 40, None).await {
                        let mut out: Vec<(u64, MessageDto)> = Vec::new();
                        for nm in msgs {
                            let Some(body) = nm.message.as_ref() else {
                                continue;
                            };
                            let Some(ext) = extract_message(body) else {
                                continue;
                            };
                            let id = nm
                                .message_id
                                .map(|m| m.to_string())
                                .unwrap_or_else(|| nm.server_id.to_string());
                            let mut poll_dto = ext.poll.as_ref().map(|(p, _)| p.to_dto());
                            if let Some(ref mut poll) = poll_dto {
                                if !nm.votes.is_empty() {
                                    let mut total = 0u32;
                                    for opt in &mut poll.options {
                                        let digest = Sha256::digest(opt.text.as_bytes());
                                        if let Some(v) = nm
                                            .votes
                                            .iter()
                                            .find(|v| v.option_hash.as_slice() == digest.as_slice())
                                        {
                                            opt.votes = v.count.min(u32::MAX as u64) as u32;
                                        }
                                        total = total.saturating_add(opt.votes);
                                    }
                                    poll.total_votes = total;
                                }
                            }
                            let reactions: Vec<ReactionDto> = nm
                                .reactions
                                .iter()
                                .filter(|r| !r.code.is_empty() && r.count > 0)
                                .flat_map(|r| {
                                    let capped = r.count.min(20) as usize;
                                    (0..capped).map(move |idx| ReactionDto {
                                        emoji: r.code.clone(),
                                        sender: format!("ch_{idx}"),
                                        sender_name: None,
                                        from_me: false,
                                    })
                                })
                                .collect();
                            let media_path = if ext.kind == "image" {
                                save_inline_jpeg_thumbnail(body, &data_dir, &channel_id, &id)
                            } else {
                                None
                            };
                            out.push((
                                nm.server_id,
                                MessageDto {
                                    id,
                                    chat_id: channel_id.clone(),
                                    sender: channel_id.clone(),
                                    sender_name: "Canal".to_owned(),
                                    from_me: nm.is_sender,
                                    timestamp: nm.timestamp as i64,
                                    text: ext.text,
                                    kind: ext.kind,
                                    status: "received".to_owned(),
                                    quoted: ext.quoted,
                                    reactions,
                                    media_path,
                                    media_mime: ext.media_mime,
                                    media_filename: ext.media_filename,
                                    media_size: ext.media_size,
                                    media_duration_secs: ext.media_duration_secs,
                                    is_edited: false,
                                    is_starred: false,
                                    has_downloadable_media: false,
                                    poll: poll_dto,
                                    latitude: ext.latitude,
                                    longitude: ext.longitude,
                                    location_name: ext.location_name,
                                    location_address: ext.location_address,
                                    is_deleted: false,
                                    link_title: None,
                                    link_description: None,
                                    link_url: None,
                                    link_thumb_path: None,
                                    is_view_once: false,
                                    sticker_audio_path: None,
                                },
                            ));
                        }
                        out.sort_by_key(|(_, m)| m.timestamp);
                        let _ = tx.send(InternalEvent::ChannelMessagesLoaded {
                            channel_id,
                            messages: out,
                        });
                    }
                });
            }
            IncomingCommand::StartCall { chat_id, video } => {
                if self.active_call.is_some() {
                    emit(&OutgoingEvent::Error {
                        message: "Ya tienes una llamada activa.".to_owned(),
                    });
                    return true;
                }
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp para iniciar llamada.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let is_group_call = jid.is_group();
                let peer_name = self.peer_display_name(&chat_id);
                let muted = Arc::new(AtomicBool::new(false));
                emit(&OutgoingEvent::CallState {
                    call: CallStateDto {
                        call_id: "pending".to_owned(),
                        chat_id: chat_id.clone(),
                        peer_name: peer_name.clone(),
                        phase: "dialing".to_owned(),
                        is_video: video,
                        is_muted: false,
                        is_camera_enabled: video,
                        video_port: None,
                        reason: None,
                        is_group_call,
                        participant_count: 0,
                        participants: Vec::new(),
                    },
                });
                let internal_tx = self.internal_tx.clone();
                let muted_clone = muted.clone();
                let pref_mic = self.preferred_mic.clone();
                let pref_speaker = self.preferred_speaker.clone();
                tokio::spawn(async move {
                    let mut video_port = None;
                    let mut camera_enabled = None;
                    let mut video_stop = None;

                    let result = async {
                        let mic = voip_audio::spawn_mic(muted_clone, pref_mic.as_deref())
                            .map_err(|e| e.to_string())?;
                        let speaker = voip_audio::spawn_speaker(pref_speaker.as_deref())
                            .map_err(|e| e.to_string())?;
                        let voip = client.voip();
                        if is_group_call {
                            let builder = voip.group_call_by_id(&jid).audio(mic, speaker);
                            if video {
                                let vb = voip_video::spawn_video_bridge()
                                    .await
                                    .map_err(|e| e.to_string())?;
                                video_port = Some(vb.local_port);
                                camera_enabled = Some(vb.camera_enabled);
                                video_stop = Some(vb.stop_flag);
                                builder
                                    .video(vb.video_source_rx, vb.video_sink_tx)
                                    .start()
                                    .await
                                    .map_err(|e| e.to_string())
                            } else {
                                builder.start().await.map_err(|e| e.to_string())
                            }
                        } else {
                            let builder = voip.call(&jid).audio(mic, speaker);
                            if video {
                                let vb = voip_video::spawn_video_bridge()
                                    .await
                                    .map_err(|e| e.to_string())?;
                                video_port = Some(vb.local_port);
                                camera_enabled = Some(vb.camera_enabled);
                                video_stop = Some(vb.stop_flag);
                                builder
                                    .video(vb.video_source_rx, vb.video_sink_tx)
                                    .start()
                                    .await
                                    .map_err(|e| e.to_string())
                            } else {
                                builder.start().await.map_err(|e| e.to_string())
                            }
                        }
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::CallStarted {
                        chat_id,
                        peer_name,
                        is_video: video,
                        is_incoming: false,
                        is_group_call,
                        muted,
                        camera_enabled,
                        video_stop,
                        video_port,
                        result,
                    });
                });
            }
            IncomingCommand::AcceptCall { call_id, video } => {
                let Some(offer) = self.pending_offer.take() else {
                    return true;
                };
                if offer.action.call_id() != call_id {
                    self.pending_offer = Some(offer);
                    return true;
                }
                let Some(client) = self.client.clone() else {
                    return true;
                };
                let (chat_id, is_group_call) = match &offer.action {
                    CallAction::Offer {
                        group_jid: Some(gjid),
                        ..
                    } => (gjid.to_non_ad_string(), true),
                    _ => (
                        offer.from.to_non_ad_string(),
                        matches!(offer.from.server, whatsapp_rust::prelude::Server::Call),
                    ),
                };
                let peer_name = self.peer_display_name(&chat_id);
                let offer_is_video = matches!(offer.action, CallAction::Offer { is_video: true, .. });
                let is_video = offer_is_video || video;
                let muted = Arc::new(AtomicBool::new(false));
                let internal_tx = self.internal_tx.clone();
                let muted_clone = muted.clone();
                let pref_mic = self.preferred_mic.clone();
                let pref_speaker = self.preferred_speaker.clone();
                tokio::spawn(async move {
                    let mut video_port = None;
                    let mut camera_enabled = None;
                    let mut video_stop = None;

                    let result = async {
                        let mic = voip_audio::spawn_mic(muted_clone, pref_mic.as_deref())
                            .map_err(|e| e.to_string())?;
                        let speaker = voip_audio::spawn_speaker(pref_speaker.as_deref())
                            .map_err(|e| e.to_string())?;
                        let voip = client.voip();
                        let builder = voip.accept(&offer).audio(mic, speaker);
                        if is_video {
                            let vb = voip_video::spawn_video_bridge()
                                .await
                                .map_err(|e| e.to_string())?;
                            video_port = Some(vb.local_port);
                            camera_enabled = Some(vb.camera_enabled);
                            video_stop = Some(vb.stop_flag);
                            builder
                                .video(vb.video_source_rx, vb.video_sink_tx)
                                .start()
                                .await
                                .map_err(|e| e.to_string())
                        } else {
                            builder.start().await.map_err(|e| e.to_string())
                        }
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::CallStarted {
                        chat_id,
                        peer_name,
                        is_video,
                        is_incoming: true,
                        is_group_call,
                        muted,
                        camera_enabled,
                        video_stop,
                        video_port,
                        result,
                    });
                });
            }
            IncomingCommand::RejectCall { call_id } => {
                if let Some(offer) = self.pending_offer.take() {
                    let (chat_id, is_group_call) = match &offer.action {
                        CallAction::Offer {
                            group_jid: Some(gjid),
                            ..
                        } => (gjid.to_non_ad_string(), true),
                        _ => (
                            offer.from.to_non_ad_string(),
                            matches!(offer.from.server, whatsapp_rust::prelude::Server::Call),
                        ),
                    };
                    let peer_name = self.peer_display_name(&chat_id);
                    let is_video = matches!(offer.action, CallAction::Offer { is_video: true, .. });
                    if let Some(client) = self.client.clone() {
                        tokio::spawn(async move {
                            let _ = client.voip().reject(&offer).await;
                        });
                    }
                    let _ = self.archive.upsert_call(&CallEntryDto {
                        id: call_id.clone(),
                        chat_id: chat_id.clone(),
                        peer_name: peer_name.clone(),
                        is_video,
                        is_incoming: true,
                        outcome: "rejected".to_owned(),
                        timestamp: now_unix(),
                        duration_secs: 0,
                    });
                    self.emit_calls();
                    emit(&OutgoingEvent::CallState {
                        call: CallStateDto {
                            call_id,
                            chat_id,
                            peer_name,
                            phase: "ended".to_owned(),
                            is_video,
                            is_muted: false,
                            is_camera_enabled: false,
                            video_port: None,
                            reason: Some("Llamada rechazada".to_owned()),
                            is_group_call,
                            participant_count: 0,
                            participants: Vec::new(),
                        },
                    });
                }
            }
            IncomingCommand::HangupCall => {
                if let Some(call) = self.active_call.take() {
                    if let Some(stop) = &call.video_stop {
                        stop.store(true, Ordering::Relaxed);
                    }
                    let handle = call.handle.clone();
                    tokio::spawn(async move {
                        let _ = handle.terminate().await;
                    });
                    let duration = call
                        .connected_at
                        .map(|c| (now_unix() - c).max(0) as u32)
                        .unwrap_or(0);
                    let outcome = if call.connected_at.is_some() {
                        "answered"
                    } else if call.is_incoming {
                        "missed"
                    } else {
                        "outgoing"
                    };
                    let _ = self.archive.upsert_call(&CallEntryDto {
                        id: call.call_id.clone(),
                        chat_id: call.chat_id.clone(),
                        peer_name: call.peer_name.clone(),
                        is_video: call.is_video,
                        is_incoming: call.is_incoming,
                        outcome: outcome.to_owned(),
                        timestamp: call.started_at,
                        duration_secs: duration,
                    });
                    self.emit_calls();
                    emit(&OutgoingEvent::CallState {
                        call: CallStateDto {
                            call_id: call.call_id,
                            chat_id: call.chat_id,
                            peer_name: call.peer_name,
                            phase: "ended".to_owned(),
                            is_video: call.is_video,
                            is_muted: false,
                            is_camera_enabled: false,
                            video_port: None,
                            reason: Some("Llamada finalizada".to_owned()),
                            is_group_call: call.is_group_call,
                            participant_count: call.participants.len() as u32,
                            participants: call.participants,
                        },
                    });
                }
            }
            IncomingCommand::SetCallMuted { muted } => {
                if let Some(call) = &self.active_call {
                    call.muted.store(muted, Ordering::Relaxed);
                    let cam_on = call
                        .camera_enabled
                        .as_ref()
                        .map(|c| c.load(Ordering::Relaxed))
                        .unwrap_or(false);
                    emit(&OutgoingEvent::CallState {
                        call: CallStateDto {
                            call_id: call.call_id.clone(),
                            chat_id: call.chat_id.clone(),
                            peer_name: call.peer_name.clone(),
                            phase: if call.connected_at.is_some() {
                                "active"
                            } else {
                                "ringing"
                            }
                            .to_owned(),
                            is_video: call.is_video,
                            is_muted: muted,
                            is_camera_enabled: cam_on,
                            video_port: call.video_port,
                            reason: None,
                            is_group_call: call.is_group_call,
                            participant_count: call.participants.len() as u32,
                            participants: call.participants.clone(),
                        },
                    });
                }
            }
            IncomingCommand::SetCallVideoEnabled { enabled } => {
                if let Some(call) = &self.active_call {
                    if let Some(cam) = &call.camera_enabled {
                        cam.store(enabled, Ordering::Relaxed);
                    }
                    emit(&OutgoingEvent::CallState {
                        call: CallStateDto {
                            call_id: call.call_id.clone(),
                            chat_id: call.chat_id.clone(),
                            peer_name: call.peer_name.clone(),
                            phase: if call.connected_at.is_some() {
                                "active"
                            } else {
                                "ringing"
                            }
                            .to_owned(),
                            is_video: call.is_video,
                            is_muted: call.muted.load(Ordering::Relaxed),
                            is_camera_enabled: enabled,
                            video_port: call.video_port,
                            reason: None,
                            is_group_call: call.is_group_call,
                            participant_count: call.participants.len() as u32,
                            participants: call.participants.clone(),
                        },
                    });
                }
            }
            IncomingCommand::DownloadMedia {
                chat_id,
                message_id,
                silent,
            } => {
                self.start_media_download_inner(chat_id, message_id, silent);
            }
            IncomingCommand::FetchAvatar { chat_id } => {
                self.start_avatar_fetch(chat_id);
            }
            IncomingCommand::React {
                chat_id,
                message_id,
                emoji,
            } => {
                let Some(client) = self.client.clone() else {
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let Ok(Some(target)) = self.archive.get_message(&chat_id, &message_id) else {
                    return true;
                };
                let me = self
                    .me_lid
                    .as_deref()
                    .filter(|s| !s.is_empty())
                    .map(strip_device_from_jid)
                    .or_else(|| self.me_jid.as_deref().map(strip_device_from_jid))
                    .unwrap_or_else(|| "me".to_owned());
                if let Ok(Some(updated)) =
                    self.archive
                        .set_reaction(&chat_id, &message_id, &me, true, &emoji)
                {
                    emit(&OutgoingEvent::MessageUpdated { message: updated });
                }

                let mut key = wa::MessageKey::default();
                key.remote_jid = Some(chat_id.clone());
                key.from_me = Some(target.from_me);
                key.id = Some(message_id);
                if jid.is_group() && !target.from_me && !target.sender.is_empty() {
                    key.participant = Some(prefer_lid_jid(&self.archive, &target.sender));
                }
                tokio::spawn(async move {
                    let _ = client.send_reaction_raw(jid, key, &emoji).await;
                });
            }
            IncomingCommand::EditMessage {
                chat_id,
                message_id,
                new_text,
            } => {
                if let Ok(Some(updated)) = self.archive.edit_message(&chat_id, &message_id, &new_text) {
                    emit(&OutgoingEvent::MessageUpdated { message: updated });
                }
                if let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) {
                    let existing_raw = self
                        .archive
                        .get_quote_source(&chat_id, &message_id)
                        .and_then(|(_, _, r)| r);
                    let mut msg = existing_raw
                        .as_deref()
                        .and_then(|b| wa::Message::decode_from_slice(b).ok())
                        .and_then(|orig| orig.media_with_caption(&new_text))
                        .unwrap_or_else(|| wa::Message::text(new_text));
                    let exp = self.archive.get_chat_disappearing_secs(&chat_id);
                    if exp > 0 {
                        let mut c = extract_any_context_info(&msg).cloned().unwrap_or_default();
                        c.expiration = Some(exp);
                        let _ = msg.set_context_info(c);
                    }
                    self.archive.update_raw_proto(&chat_id, &message_id, &msg.encode_to_vec());
                    tokio::spawn(async move {
                        let _ = client
                            .edit_message_raw(jid, message_id, msg, whatsapp_rust::EditOptions::default())
                            .await;
                    });
                }
            }
            IncomingCommand::DeleteMessage {
                chat_id,
                message_id,
                for_everyone,
            } => {
                let target_before = self.archive.get_message(&chat_id, &message_id).ok().flatten();
                if self.archive.delete_message(&chat_id, &message_id).unwrap_or(false) {
                    emit(&OutgoingEvent::MessageDeleted {
                        chat_id: chat_id.clone(),
                        message_id: message_id.clone(),
                    });
                }
                if for_everyone {
                    if let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) {
                        let revoke_type = match target_before {
                            Some(ref t) if !t.from_me && jid.is_group() && !t.sender.is_empty() => {
                                prefer_lid_jid(&self.archive, &t.sender)
                                    .parse::<Jid>()
                                    .map(|orig| RevokeType::Admin { original_sender: orig })
                                    .unwrap_or(RevokeType::Sender)
                            }
                            _ => RevokeType::Sender,
                        };
                        tokio::spawn(async move {
                            let _ = client
                                .revoke_message_raw(jid, message_id, revoke_type)
                                .await;
                        });
                    }
                } else if let (Some(client), Ok(jid), Some(t), Ok(mid)) = (
                    self.client.clone(),
                    chat_id.parse::<Jid>(),
                    target_before,
                    MessageId::new(message_id),
                ) {
                    let participant = if jid.is_group() && !t.from_me && !t.sender.is_empty() {
                        prefer_lid_jid(&self.archive, &t.sender).parse::<Jid>().ok()
                    } else {
                        None
                    };
                    let ts = t.timestamp;
                    let from_me = t.from_me;
                    tokio::spawn(async move {
                        if let Ok(target) = MessageRef::new(&jid, mid, participant.as_ref(), from_me) {
                            let _ = client
                                .chat_actions()
                                .delete_message_for_me(&target, true, Some(ts))
                                .await;
                        }
                    });
                }
            }
            IncomingCommand::ClearChat { chat_id } => {
                let through = self.archive.get_latest_message_timestamp(&chat_id).max(now_unix());
                if let Ok(Some(chat)) = self.archive.clear_chat(&chat_id) {
                    let cid = chat.id.clone();
                    emit(&OutgoingEvent::ChatUpdated { chat });
                    emit(&OutgoingEvent::Messages {
                        chat_id: cid.clone(),
                        messages: Vec::new(),
                        prepend: false,
                        has_more: false,
                    });
                    if let (Some(client), Ok(jid)) = (self.client.clone(), cid.parse::<Jid>()) {
                        tokio::spawn(async move {
                            let opts = whatsapp_rust::ClearChatOptions::default()
                                .with_starred_messages(whatsapp_rust::StarredMessages::Delete)
                                .with_media(whatsapp_rust::MediaDeletion::Delete);
                            let _ = client
                                .chat_actions()
                                .clear_chat_with_options(
                                    &jid,
                                    opts,
                                    Some(whatsapp_rust::message_range(through, None, Vec::new())),
                                )
                                .await;
                        });
                    }
                }
            }
            IncomingCommand::SetDisappearing { chat_id, seconds } => {
                if let Ok(Some(chat)) = self.archive.set_disappearing(&chat_id, seconds) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
                if let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) {
                    tokio::spawn(async move {
                        if jid.is_group() {
                            let _ = client.groups().set_ephemeral(jid, seconds).await;
                        } else {
                            let mut wa_msg = wa::Message::default();
                            let pm = wa_msg.protocol_message.get_or_insert_default();
                            pm.r#type = Some(wa::message::protocol_message::Type::EPHEMERAL_SETTING);
                            pm.ephemeral_expiration = Some(seconds);
                            pm.ephemeral_setting_timestamp = Some(now_unix());
                            let _ = client.send_message(jid, wa_msg).await;
                        }
                    });
                }
            }
            IncomingCommand::SetBlocked { chat_id, blocked } => {
                if let Ok(Some(chat)) = self.archive.set_blocked(&chat_id, blocked) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
                if let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) {
                    tokio::spawn(async move {
                        if blocked {
                            let _ = client.blocking().block(&jid).await;
                        } else {
                            let _ = client.blocking().unblock(&jid).await;
                        }
                    });
                }
            }
            IncomingCommand::MarkRead { chat_id } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                let recent = self
                    .archive
                    .recent_incoming_message_ids(&resolved, 10)
                    .unwrap_or_default();
                if let Ok(Some(chat)) = self.archive.mark_read(&resolved) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
                let send_receipts = self.send_read_receipts;
                if let (Some(client), Ok(jid)) = (self.client.clone(), resolved.parse::<Jid>()) {
                    tokio::spawn(async move {
                        // Send real read receipts (blue ticks) grouped by sender if enabled (or in groups)
                        if send_receipts || jid.is_group() {
                            let mut by_sender: HashMap<String, Vec<String>> = HashMap::new();
                            for (mid, sender) in recent {
                                by_sender.entry(sender).or_default().push(mid);
                            }
                            for (sender_str, ids) in by_sender {
                                let id_refs: Vec<&str> = ids.iter().map(String::as_str).collect();
                                let sender_jid = if jid.is_group() {
                                    sender_str.parse::<Jid>().ok()
                                } else {
                                    None
                                };
                                let _ = client
                                    .mark_as_read(&jid, sender_jid.as_ref(), &id_refs)
                                    .await;
                            }
                        }
                        let _ = client.chat_actions().mark_chat_as_read(&jid, true, None).await;
                    });
                }
            }
            IncomingCommand::MarkUnread { chat_id } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                if self.active_foreground_chat_id.as_deref() == Some(resolved.as_str()) {
                    self.active_foreground_chat_id = None;
                }
                if let Ok(Some(chat)) = self.archive.mark_unread(&resolved) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
                if let (Some(client), Ok(jid)) = (self.client.clone(), resolved.parse::<Jid>()) {
                    tokio::spawn(async move {
                        let _ = client.chat_actions().mark_chat_as_read(&jid, false, None).await;
                    });
                }
            }
            IncomingCommand::SetActiveChat { chat_id, foreground } => {
                let resolved = chat_id
                    .as_deref()
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                    .map(|s| self.archive.resolve_existing_chat_id(s));
                self.open_chat_id = resolved.clone();
                self.active_foreground_chat_id = if foreground { resolved } else { None };
            }
            IncomingCommand::SetPinned { chat_id, pinned } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                if let Ok(Some(chat)) = self.archive.set_pinned(&resolved, pinned) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
                if let (Some(client), Ok(jid)) = (self.client.clone(), resolved.parse::<Jid>()) {
                    tokio::spawn(async move {
                        let _ = if pinned {
                            client.chat_actions().pin_chat(&jid).await
                        } else {
                            client.chat_actions().unpin_chat(&jid).await
                        };
                    });
                }
            }
            IncomingCommand::SetArchived { chat_id, archived } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                if let Ok(Some(chat)) = self.archive.set_archived(&resolved, archived) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
                if let (Some(client), Ok(jid)) = (self.client.clone(), resolved.parse::<Jid>()) {
                    tokio::spawn(async move {
                        let _ = if archived {
                            client.chat_actions().archive_chat(&jid, None).await
                        } else {
                            client.chat_actions().unarchive_chat(&jid, None).await
                        };
                    });
                }
            }
            IncomingCommand::SetMuted { chat_id, muted } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                if let Ok(Some(chat)) = self.archive.set_muted(&resolved, muted) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
                if let (Some(client), Ok(jid)) = (self.client.clone(), resolved.parse::<Jid>()) {
                    tokio::spawn(async move {
                        let _ = if muted {
                            client.chat_actions().mute_chat(&jid).await
                        } else {
                            client.chat_actions().unmute_chat(&jid).await
                        };
                    });
                }
            }
            IncomingCommand::SendTyping { chat_id, activity } => {
                if !self.send_typing {
                    return true;
                }
                if let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) {
                    tokio::spawn(async move {
                        let _ = match activity.as_str() {
                            "typing" => client.chatstate().send_composing(&jid).await,
                            "recording" => client.chatstate().send_recording(&jid).await,
                            _ => client.chatstate().send_paused(&jid).await,
                        };
                    });
                }
            }
            IncomingCommand::SubscribePresence { chat_id } => {
                if let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) {
                    if !jid.is_group() {
                        tokio::spawn(async move {
                            let _ = client.presence().subscribe(jid).await;
                        });
                    }
                }
            }
            IncomingCommand::ListContacts => {
                if let Ok(contacts) = self.archive.list_contacts(500) {
                    emit(&OutgoingEvent::Contacts { contacts });
                }
            }
            IncomingCommand::StartDirectChat { phone_or_jid } => {
                let target = if phone_or_jid.contains('@') {
                    normalize_jid(&phone_or_jid, "s.whatsapp.net")
                } else {
                    let digits: String = phone_or_jid.chars().filter(|c| c.is_ascii_digit()).collect();
                    if digits.len() < 6 {
                        emit(&OutgoingEvent::Error {
                            message: "Introduce un número válido con código de país (ej. +34612345678).".to_owned(),
                        });
                        return true;
                    }
                    format!("{digits}@s.whatsapp.net")
                };
                let resolved = self.archive.resolve_existing_chat_id(&target);
                let _ = self.archive.ensure_chat(&resolved, None, false, now_unix());
                if let Ok(Some(chat)) = self.archive.get_chat(&resolved) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
                self.start_avatar_fetch(resolved);
            }
            IncomingCommand::CreateGroup { name, participants } => {
                let subject = name.trim().to_owned();
                if subject.is_empty() {
                    emit(&OutgoingEvent::Error {
                        message: "El nombre del grupo no puede estar vacío.".to_owned(),
                    });
                    return true;
                }
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let jids: Vec<Jid> = participants
                    .iter()
                    .filter_map(|p| {
                        let s = if p.contains('@') {
                            p.clone()
                        } else {
                            let d: String = p.chars().filter(|c| c.is_ascii_digit()).collect();
                            format!("{d}@s.whatsapp.net")
                        };
                        s.parse::<Jid>().ok()
                    })
                    .collect();
                if jids.is_empty() {
                    emit(&OutgoingEvent::Error {
                        message: "Selecciona al menos un participante para crear el grupo.".to_owned(),
                    });
                    return true;
                }
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let opts = GroupCreateOptions::new(subject.clone())
                        .with_participants(jids.into_iter().map(GroupParticipantOptions::new).collect());
                    let result = client
                        .groups()
                        .create_group(opts)
                        .await
                        .map(|created| (created.metadata.id.to_non_ad_string(), subject))
                        .map_err(|e| e.to_string());
                    let _ = tx.send(InternalEvent::GroupCreated { result });
                });
            }
            IncomingCommand::FetchGroupInfo { chat_id } => {
                let Some(client) = self.client.clone() else {
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                if !jid.is_group() {
                    return true;
                }
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    if let Ok(mut meta) = client.groups().fetch_metadata(&jid).await {
                        client.groups().resolve_participant_addresses(&mut meta).await;
                        let description = meta.description.unwrap_or_default();
                        let creation_time = meta.creation_time.map(|v| v as i64);
                        let is_locked = meta.is_locked;
                        let is_announcement = meta.is_announcement;
                        let participants = meta
                            .participants
                            .into_iter()
                            .map(|p| {
                                let primary = p
                                    .phone_number
                                    .as_ref()
                                    .unwrap_or(&p.jid)
                                    .to_non_ad_string();
                                let lid = p.lid.as_ref().map(|l| l.to_non_ad_string());
                                (primary, lid, p.is_admin() || p.is_super_admin())
                            })
                            .collect();
                        let _ = tx.send(InternalEvent::GroupInfoLoaded {
                            chat_id,
                            description,
                            participants,
                            creation_time,
                            is_locked,
                            is_announcement,
                        });
                    }
                });
            }
            IncomingCommand::FetchChatInfo { chat_id } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                let (message_count, media_count, media_bytes) =
                    self.archive.get_chat_stats(&resolved).unwrap_or((0, 0, 0));
                let shared_media = self.archive.list_chat_media(&resolved, 80).unwrap_or_default();
                let shared_docs = self.archive.list_chat_docs(&resolved, 60).unwrap_or_default();
                let shared_links = self.archive.list_chat_links(&resolved, 60).unwrap_or_default();
                let is_group = resolved.ends_with("@g.us");
                let common_groups = if is_group {
                    Vec::new()
                } else {
                    self.archive.list_common_groups(&resolved).unwrap_or_default()
                };
                let cached_about = if is_group {
                    None
                } else {
                    self.archive.get_chat_about(&resolved)
                };
                emit(&OutgoingEvent::ChatInfo {
                    info: ChatInfoDto {
                        chat_id: resolved.clone(),
                        about: cached_about,
                        is_business: false,
                        verified_name: None,
                        message_count,
                        media_count,
                        media_bytes,
                        shared_media,
                        shared_docs,
                        shared_links,
                        common_groups,
                        creation_time: None,
                        is_locked: false,
                        is_announcement: false,
                        is_me_admin: false,
                    },
                });
                if !is_group {
                    if let (Some(client), Ok(jid)) = (self.client.clone(), resolved.parse::<Jid>()) {
                        let tx = self.internal_tx.clone();
                        let cid = resolved;
                        tokio::spawn(async move {
                            if let Ok(map) = client.contacts().get_user_info(&[jid.clone()]).await {
                                if let Some(info) = map.get(&jid).or_else(|| map.values().next()) {
                                    let about = info.status.clone().filter(|s| !s.trim().is_empty());
                                    let vname = info
                                        .verified_name
                                        .as_ref()
                                        .and_then(|v| v.name.clone())
                                        .filter(|s| !s.trim().is_empty());
                                    let _ = tx.send(InternalEvent::ContactAboutLoaded {
                                        chat_id: cid,
                                        about,
                                        is_business: info.is_business,
                                        verified_name: vname,
                                    });
                                }
                            }
                        });
                    }
                }
            }
            IncomingCommand::GetGroupInviteLink { chat_id, reset } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let result = client
                        .groups()
                        .get_invite_link(jid, reset)
                        .await
                        .map_err(|e| e.to_string());
                    let _ = tx.send(InternalEvent::GroupInviteLinkLoaded { chat_id, result });
                });
            }
            IncomingCommand::LeaveGroup { chat_id } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp.".to_owned(),
                    });
                    return true;
                };
                let Ok(jid) = chat_id.parse::<Jid>() else {
                    return true;
                };
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let result = client.groups().leave(jid).await.map_err(|e| e.to_string());
                    let _ = tx.send(InternalEvent::GroupLeftResult { chat_id, result });
                });
            }
            IncomingCommand::UpdatePreferences {
                download_folder,
                auto_download,
                send_read_receipts,
                send_typing,
                keep_chats_archived,
            } => {
                self.download_folder = download_folder
                    .map(|s| s.trim().to_owned())
                    .filter(|s| !s.is_empty())
                    .map(PathBuf::from);
                self.auto_download = auto_download;
                self.send_read_receipts = send_read_receipts;
                self.send_typing = send_typing;
                self.keep_chats_archived = keep_chats_archived;
            }
            IncomingCommand::GetStorageStats => {
                let data_dir = self.data_dir.clone();
                let dl_folder = self.download_folder.clone();
                let tx = self.internal_tx.clone();
                tokio::task::spawn_blocking(move || {
                    let stats = compute_storage_stats(&data_dir, dl_folder.as_deref());
                    let _ = tx.send(InternalEvent::StorageStatsReady(stats));
                });
            }
            IncomingCommand::ClearMediaCache => {
                let data_dir = self.data_dir.clone();
                let dl_folder = self.download_folder.clone();
                let tx = self.internal_tx.clone();
                let _ = self.archive.clear_cached_media_paths(&data_dir);
                self.avatar_fetch_requested.clear();
                tokio::task::spawn_blocking(move || {
                    let before = compute_storage_stats(&data_dir, dl_folder.as_deref());
                    for sub in ["media", "avatars", "statuses"] {
                        let dir = data_dir.join(sub);
                        if dir.exists() {
                            let _ = std::fs::remove_dir_all(&dir);
                        }
                    }
                    let after = compute_storage_stats(&data_dir, dl_folder.as_deref());
                    let freed_bytes = before.total_media_bytes.saturating_sub(after.total_media_bytes);
                    let _ = tx.send(InternalEvent::MediaCacheCleared {
                        freed_bytes,
                        stats: after,
                    });
                });
            }
            IncomingCommand::FetchAccountPrivacy => {
                self.spawn_fetch_account_privacy();
            }
            IncomingCommand::SetAccountPrivacy { category, value } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "Conéctate a WhatsApp para cambiar la privacidad de la cuenta.".to_owned(),
                    });
                    return true;
                };
                let (Some(cat), Some(val)) = (parse_privacy_category(&category), parse_privacy_value(&value)) else {
                    emit(&OutgoingEvent::Error {
                        message: "Opción de privacidad no válida.".to_owned(),
                    });
                    return true;
                };
                let tx = self.internal_tx.clone();
                let me_jid = self.me_jid.clone();
                tokio::spawn(async move {
                    if let Err(err) = client.set_privacy_setting(cat, val).await {
                        emit(&OutgoingEvent::Error {
                            message: format!("No se pudo actualizar la privacidad: {err}"),
                        });
                        return;
                    }
                    fetch_privacy_into_channel(client, me_jid, tx).await;
                });
            }
            IncomingCommand::GetMessageReceipts { chat_id, message_id } => {
                let receipts = self
                    .archive
                    .list_message_receipts(&chat_id, &message_id)
                    .unwrap_or_default();
                emit(&OutgoingEvent::MessageReceipts {
                    chat_id,
                    message_id,
                    receipts,
                });
            }
            IncomingCommand::SearchMessages { query, chat_id } => {
                let limit = if chat_id.is_none() { 60 } else { 80 };
                if let Ok(results) = self.archive.search_messages(&query, chat_id.as_deref(), limit) {
                    emit(&OutgoingEvent::SearchResults {
                        query,
                        chat_id,
                        results,
                    });
                }
            }
            IncomingCommand::JoinCallLink {
                link_or_token,
                video,
            } => {
                if self.active_call.is_some() {
                    emit(&OutgoingEvent::Error {
                        message: "Ya tienes una llamada activa.".to_owned(),
                    });
                    return true;
                }
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp para unirse a la llamada.".to_owned(),
                    });
                    return true;
                };
                let (token, resolved_video) = match parse_call_link_token(&link_or_token, video) {
                    Ok(pair) => pair,
                    Err(msg) => {
                        emit(&OutgoingEvent::Error { message: msg });
                        return true;
                    }
                };
                let chat_id = format!("calllink:{token}");
                let peer_name = "Enlace de llamada".to_owned();
                let muted = Arc::new(AtomicBool::new(false));
                emit(&OutgoingEvent::CallState {
                    call: CallStateDto {
                        call_id: "pending".to_owned(),
                        chat_id: chat_id.clone(),
                        peer_name: peer_name.clone(),
                        phase: "dialing".to_owned(),
                        is_video: resolved_video,
                        is_muted: false,
                        is_camera_enabled: resolved_video,
                        video_port: None,
                        reason: None,
                        is_group_call: true,
                        participant_count: 0,
                        participants: Vec::new(),
                    },
                });
                let internal_tx = self.internal_tx.clone();
                let muted_clone = muted.clone();
                let pref_mic = self.preferred_mic.clone();
                let pref_speaker = self.preferred_speaker.clone();
                tokio::spawn(async move {
                    let mut video_port = None;
                    let mut camera_enabled = None;
                    let mut video_stop = None;

                    let result = async {
                        let mic = voip_audio::spawn_mic(muted_clone, pref_mic.as_deref())
                            .map_err(|e| e.to_string())?;
                        let speaker = voip_audio::spawn_speaker(pref_speaker.as_deref())
                            .map_err(|e| e.to_string())?;
                        let media = if resolved_video {
                            whatsapp_rust::types::group_call::CallLinkMedia::Video
                        } else {
                            whatsapp_rust::types::group_call::CallLinkMedia::Audio
                        };
                        let voip = client.voip();
                        let builder = voip.call_link(&token, media).audio(mic, speaker);
                        if resolved_video {
                            let vb = voip_video::spawn_video_bridge()
                                .await
                                .map_err(|e| e.to_string())?;
                            video_port = Some(vb.local_port);
                            camera_enabled = Some(vb.camera_enabled);
                            video_stop = Some(vb.stop_flag);
                            builder
                                .video(vb.video_source_rx, vb.video_sink_tx)
                                .start()
                                .await
                                .map_err(|e| e.to_string())
                        } else {
                            builder.start().await.map_err(|e| e.to_string())
                        }
                    }
                    .await;
                    let _ = internal_tx.send(InternalEvent::CallStarted {
                        chat_id,
                        peer_name,
                        is_video: resolved_video,
                        is_incoming: false,
                        is_group_call: true,
                        muted,
                        camera_enabled,
                        video_stop,
                        video_port,
                        result,
                    });
                });
            }
            IncomingCommand::ListAudioDevices => {
                let (microphones, speakers) = voip_audio::list_audio_devices();
                emit(&OutgoingEvent::AudioDevices {
                    microphones,
                    speakers,
                });
            }
            IncomingCommand::SetPreferredAudioDevices {
                microphone,
                speaker,
            } => {
                self.preferred_mic = microphone.map(|s| s.trim().to_owned()).filter(|s| !s.is_empty());
                self.preferred_speaker = speaker.map(|s| s.trim().to_owned()).filter(|s| !s.is_empty());
            }
            IncomingCommand::SetWindowOnline { online } => {
                self.window_online = online;
                if self.is_connected {
                    if let Some(client) = self.client.clone() {
                        tokio::spawn(async move {
                            let p = client.presence();
                            let _ = if online {
                                p.set_available().await
                            } else {
                                p.set_unavailable().await
                            };
                        });
                    }
                }
            }
            IncomingCommand::MarkPlayed {
                chat_id,
                message_id,
            } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                if let Ok(Some(msg)) = self.archive.get_message(&resolved, &message_id) {
                    if !msg.from_me {
                        let is_group = resolved.ends_with("@g.us");
                        if self.send_read_receipts || is_group {
                            if let (Some(client), Ok(jid)) = (self.client.clone(), resolved.parse::<Jid>()) {
                                let sender_jid = if is_group && !msg.sender.is_empty() {
                                    msg.sender.parse::<Jid>().ok()
                                } else {
                                    None
                                };
                                tokio::spawn(async move {
                                    let _ = client
                                        .mark_as_played(&jid, sender_jid.as_ref(), &[message_id.as_str()])
                                        .await;
                                });
                            }
                        }
                    }
                }
            }
            IncomingCommand::DeleteChat { chat_id } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                let through = self.archive.get_latest_message_timestamp(&resolved).max(now_unix());
                if self.archive.delete_chat_completely(&resolved).unwrap_or(false) {
                    if self.open_chat_id.as_deref() == Some(resolved.as_str()) {
                        self.open_chat_id = None;
                    }
                    if self.active_foreground_chat_id.as_deref() == Some(resolved.as_str()) {
                        self.active_foreground_chat_id = None;
                    }
                    emit(&OutgoingEvent::ChatDeleted {
                        chat_id: resolved.clone(),
                    });
                }
                if let (Some(client), Ok(jid)) = (self.client.clone(), resolved.parse::<Jid>()) {
                    tokio::spawn(async move {
                        let _ = client
                            .chat_actions()
                            .delete_chat(
                                &jid,
                                true,
                                Some(whatsapp_rust::message_range(through, None, Vec::new())),
                            )
                            .await;
                    });
                }
            }
            IncomingCommand::FetchOlderMessages { chat_id } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                let (Some(client), Ok(jid)) = (self.client.clone(), resolved.parse::<Jid>()) else {
                    emit(&OutgoingEvent::OlderHistoryResult {
                        chat_id,
                        added_count: 0,
                        has_more: false,
                    });
                    return true;
                };
                if !self.pending_older_chats.insert(resolved.clone()) {
                    return true;
                }
                let (oldest_id, from_me, ts) = self
                    .archive
                    .get_oldest_message_anchor(&resolved)
                    .unwrap_or_else(|| (String::new(), false, now_unix()));
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    if client
                        .fetch_message_history(&jid, &oldest_id, from_me, ts, 50)
                        .await
                        .is_err()
                    {
                        let _ = tx.send(InternalEvent::OlderRequestFailed { chat_id: resolved });
                    }
                });
            }
            IncomingCommand::SetFavoriteChat { chat_id, favorite } => {
                if let Ok(Some(chat)) = self.archive.set_favorite(&chat_id, favorite) {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                    if let Some(client) = self.client.clone() {
                        let all_favs = self.archive.list_favorite_chat_ids().unwrap_or_default();
                        tokio::spawn(async move {
                            let mut val = wa::SyncActionValue::default();
                            val.timestamp = Some(now_unix().saturating_mul(1000));
                            let mut act = wa::sync_action_value::FavoritesAction::default();
                            act.favorites = all_favs
                                .into_iter()
                                .map(|id| {
                                    let mut f = wa::sync_action_value::favorites_action::Favorite::default();
                                    f.id = Some(id);
                                    f
                                })
                                .collect();
                            val.favorites_action = MessageField::some(act);
                            let _ = client
                                .send_app_state_action(&whatsapp_rust::schemas::FAVORITES, &[], &val)
                                .await;
                        });
                    }
                }
            }
            IncomingCommand::UpdateMyProfile {
                name,
                about,
                picture_path,
            } => {
                let Some(client) = self.client.clone() else {
                    emit(&OutgoingEvent::Error {
                        message: "No conectado a WhatsApp para actualizar el perfil.".to_owned(),
                    });
                    return true;
                };
                let clean_name = name.map(|s| s.trim().to_owned()).filter(|s| !s.is_empty());
                let clean_about = about.map(|s| s.trim().to_owned());
                let pic_file = picture_path
                    .map(|s| s.trim().to_owned())
                    .filter(|s| !s.is_empty());
                let me_jid = self.me_jid.clone();
                let avatar_dir = self.data_dir.join("avatars");
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let mut saved_name = None;
                    let mut saved_about = None;
                    let mut saved_avatar_path = None;
                    let mut first_err: Option<String> = None;

                    if let Some(ref n) = clean_name {
                        match client.profile().set_push_name(n).await {
                            Ok(_) => saved_name = Some(n.clone()),
                            Err(e) => {
                                let _ = first_err.get_or_insert_with(|| format!("No se pudo cambiar el nombre: {e}"));
                            }
                        }
                    }
                    if let Some(ref a) = clean_about {
                        match client.profile().set_status_text(a).await {
                            Ok(()) => saved_about = Some(a.clone()),
                            Err(e) => {
                                let _ = first_err.get_or_insert_with(|| format!("No se pudo cambiar la info: {e}"));
                            }
                        }
                    }
                    if let Some(ref p) = pic_file {
                        let p_buf = PathBuf::from(p);
                        match tokio::task::spawn_blocking(move || encode_profile_jpeg_square(&p_buf)).await {
                            Ok(Ok(jpeg)) => match client.profile().set_profile_picture(jpeg.clone()).await {
                                Ok(_) => {
                                    if let Some(ref me) = me_jid {
                                        let _ = std::fs::create_dir_all(&avatar_dir);
                                        let dst = avatar_dir.join(format!("{}.jpg", short_hash(me)));
                                        if std::fs::write(&dst, &jpeg).is_ok() {
                                            saved_avatar_path = Some(dst.to_string_lossy().into_owned());
                                        }
                                    }
                                }
                                Err(e) => {
                                    first_err.get_or_insert_with(|| format!("No se pudo actualizar la foto: {e}"));
                                }
                            },
                            Ok(Err(e)) => {
                                first_err.get_or_insert_with(|| e);
                            }
                            Err(e) => {
                                first_err.get_or_insert_with(|| e.to_string());
                            }
                        }
                    }

                    let _ = tx.send(InternalEvent::ProfileSaved {
                        name: saved_name,
                        about: saved_about,
                        avatar_path: saved_avatar_path,
                        error: first_err,
                    });
                });
            }
            IncomingCommand::SetGroupName { chat_id, name } => {
                let clean = name.trim().to_owned();
                if clean.is_empty() {
                    return true;
                }
                let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) else {
                    return true;
                };
                let Ok(subject) = whatsapp_rust::GroupSubject::new(clean.clone()) else {
                    emit(&OutgoingEvent::Error {
                        message: "El nombre del grupo no es válido.".to_owned(),
                    });
                    return true;
                };
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let res = client.groups().set_subject(jid, subject).await;
                    let _ = tx.send(InternalEvent::GroupAdminDone {
                        chat_id,
                        new_name: res.is_ok().then_some(clean),
                        new_avatar_path: None,
                        notice: res.is_ok().then(|| "Nombre del grupo actualizado.".to_owned()),
                        error: res.err().map(|e| format!("No se pudo cambiar el nombre del grupo: {e}")),
                    });
                });
            }
            IncomingCommand::SetGroupDescription {
                chat_id,
                description,
            } => {
                let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) else {
                    return true;
                };
                let desc_opt = if description.trim().is_empty() {
                    None
                } else {
                    match whatsapp_rust::GroupDescription::new(description.trim().to_owned()) {
                        Ok(d) => Some(d),
                        Err(_) => {
                            emit(&OutgoingEvent::Error {
                                message: "La descripción del grupo es demasiado larga.".to_owned(),
                            });
                            return true;
                        }
                    }
                };
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let res = client
                        .groups()
                        .set_description(jid, desc_opt, whatsapp_rust::PreviousDescription::Resolve)
                        .await;
                    let _ = tx.send(InternalEvent::GroupAdminDone {
                        chat_id,
                        new_name: None,
                        new_avatar_path: None,
                        notice: res.is_ok().then(|| "Descripción del grupo actualizada.".to_owned()),
                        error: res.err().map(|e| format!("No se pudo cambiar la descripción: {e}")),
                    });
                });
            }
            IncomingCommand::SetGroupPicture { chat_id, path } => {
                let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) else {
                    return true;
                };
                let clean_path = path.map(|s| s.trim().to_owned()).filter(|s| !s.is_empty());
                let avatar_dir = self.data_dir.join("avatars");
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    if let Some(p) = clean_path {
                        let p_buf = PathBuf::from(p);
                        match tokio::task::spawn_blocking(move || encode_profile_jpeg_square(&p_buf)).await {
                            Ok(Ok(jpeg)) => {
                                let res = client.groups().set_profile_picture(jid, jpeg.clone()).await;
                                let mut saved_path = None;
                                if res.is_ok() {
                                    let _ = std::fs::create_dir_all(&avatar_dir);
                                    let dst = avatar_dir.join(format!("{}.jpg", short_hash(&chat_id)));
                                    if std::fs::write(&dst, &jpeg).is_ok() {
                                        saved_path = Some(dst.to_string_lossy().into_owned());
                                    }
                                }
                                let _ = tx.send(InternalEvent::GroupAdminDone {
                                    chat_id,
                                    new_name: None,
                                    new_avatar_path: saved_path,
                                    notice: res.is_ok().then(|| "Foto del grupo actualizada.".to_owned()),
                                    error: res.err().map(|e| format!("No se pudo cambiar la foto del grupo: {e}")),
                                });
                            }
                            Ok(Err(e)) => {
                                let _ = tx.send(InternalEvent::GroupAdminDone {
                                    chat_id,
                                    new_name: None,
                                    new_avatar_path: None,
                                    notice: None,
                                    error: Some(e),
                                });
                            }
                            Err(e) => {
                                let _ = tx.send(InternalEvent::GroupAdminDone {
                                    chat_id,
                                    new_name: None,
                                    new_avatar_path: None,
                                    notice: None,
                                    error: Some(e.to_string()),
                                });
                            }
                        }
                    } else {
                        let res = client.groups().remove_profile_picture(jid).await;
                        let _ = tx.send(InternalEvent::GroupAdminDone {
                            chat_id,
                            new_name: None,
                            new_avatar_path: None,
                            notice: res.is_ok().then(|| "Foto del grupo eliminada.".to_owned()),
                            error: res.err().map(|e| format!("No se pudo eliminar la foto del grupo: {e}")),
                        });
                    }
                });
            }
            IncomingCommand::AddGroupMembers { chat_id, members } => {
                let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) else {
                    return true;
                };
                let jids: Vec<Jid> = members
                    .iter()
                    .filter_map(|m| normalize_contact_jid(m))
                    .filter_map(|s| s.parse::<Jid>().ok())
                    .collect();
                if jids.is_empty() {
                    emit(&OutgoingEvent::Error {
                        message: "Introduce un número o contacto válido para añadir al grupo.".to_owned(),
                    });
                    return true;
                }
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let res = client.groups().add_participants(jid, &jids).await;
                    let _ = tx.send(InternalEvent::GroupAdminDone {
                        chat_id,
                        new_name: None,
                        new_avatar_path: None,
                        notice: res.is_ok().then(|| "Participantes actualizados.".to_owned()),
                        error: res.err().map(|e| format!("No se pudo añadir al participante: {e}")),
                    });
                });
            }
            IncomingCommand::ChangeGroupMember {
                chat_id,
                member_jid,
                action,
            } => {
                let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) else {
                    return true;
                };
                let Some(target) = normalize_contact_jid(&member_jid).and_then(|s| s.parse::<Jid>().ok()) else {
                    return true;
                };
                let act = action.trim().to_ascii_lowercase();
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let targets = [target];
                    let res = match act.as_str() {
                        "promote" => client.groups().promote_participants(jid, &targets).await,
                        "demote" => client.groups().demote_participants(jid, &targets).await,
                        "remove" => client.groups().remove_participants(jid, &targets).await,
                        _ => return,
                    };
                    let label = match act.as_str() {
                        "promote" => "Ahora es administrador del grupo.",
                        "demote" => "Ya no es administrador del grupo.",
                        _ => "Participante expulsado del grupo.",
                    };
                    let _ = tx.send(InternalEvent::GroupAdminDone {
                        chat_id,
                        new_name: None,
                        new_avatar_path: None,
                        notice: res.is_ok().then(|| label.to_owned()),
                        error: res.err().map(|e| format!("No se pudo modificar al participante: {e}")),
                    });
                });
            }
            IncomingCommand::SetGroupPermission {
                chat_id,
                permission,
                admins_only,
            } => {
                let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) else {
                    return true;
                };
                let perm = permission.trim().to_ascii_lowercase();
                let tx = self.internal_tx.clone();
                tokio::spawn(async move {
                    let res = match perm.as_str() {
                        "edit_info" => client.groups().set_locked(jid, admins_only).await,
                        "send_messages" => client.groups().set_announce(jid, admins_only).await,
                        _ => return,
                    };
                    let _ = tx.send(InternalEvent::GroupAdminDone {
                        chat_id,
                        new_name: None,
                        new_avatar_path: None,
                        notice: res.is_ok().then(|| "Permisos del grupo actualizados.".to_owned()),
                        error: res.err().map(|e| format!("No se pudieron cambiar los permisos: {e}")),
                    });
                });
            }
            IncomingCommand::SaveContact {
                phone_or_jid,
                full_name,
                first_name,
            } => {
                let clean_full = full_name.trim().to_owned();
                if clean_full.is_empty() {
                    emit(&OutgoingEvent::Error {
                        message: "Introduce un nombre para guardar el contacto.".to_owned(),
                    });
                    return true;
                }
                let Some(initial_jid_str) = normalize_contact_jid(&phone_or_jid) else {
                    emit(&OutgoingEvent::Error {
                        message: "Introduce un número con prefijo internacional o JID válido.".to_owned(),
                    });
                    return true;
                };
                let clean_first = first_name
                    .map(|s| s.trim().to_owned())
                    .filter(|s| !s.is_empty())
                    .or_else(|| clean_full.split_whitespace().next().map(str::to_owned));

                if let Some(client) = self.client.clone() {
                    let tx = self.internal_tx.clone();
                    tokio::spawn(async move {
                        let mut final_jid_str = initial_jid_str.clone();
                        if let Ok(cand) = initial_jid_str.parse::<Jid>() {
                            if !cand.is_group() && initial_jid_str.ends_with("@s.whatsapp.net") {
                                if let Ok(results) = client.contacts().is_on_whatsapp(&[cand]).await {
                                    if let Some(reg) = results.iter().find(|r| r.is_registered) {
                                        final_jid_str = reg
                                            .pn_jid
                                            .as_ref()
                                            .unwrap_or(&reg.jid)
                                            .to_non_ad_string();
                                    } else if !results.is_empty() {
                                        let _ = tx.send(InternalEvent::ContactSavedResult {
                                            jid: initial_jid_str,
                                            full_name: clean_full,
                                            error: Some("Ese número no está registrado en WhatsApp.".to_owned()),
                                        });
                                        return;
                                    }
                                }
                            }
                        }
                        let mut err_msg = None;
                        if let Ok(jid) = final_jid_str.parse::<Jid>() {
                            if let Err(e) = client
                                .chat_actions()
                                .save_contact(&jid, Some(clean_full.clone()), clean_first, true)
                                .await
                            {
                                err_msg = Some(format!("Guardado localmente (no se pudo sincronizar con la nube: {e})"));
                            }
                        }
                        let _ = tx.send(InternalEvent::ContactSavedResult {
                            jid: final_jid_str,
                            full_name: clean_full,
                            error: err_msg,
                        });
                    });
                } else {
                    let _ = self.archive.upsert_contact_with_priority(&initial_jid_str, &clean_full, 3);
                    let _ = self.archive.ensure_chat(&initial_jid_str, Some(&clean_full), false, now_unix());
                    if let Ok(Some(chat)) = self.archive.set_chat_name(&initial_jid_str, &clean_full) {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                    if let Ok(contacts) = self.archive.list_contacts(1500) {
                        emit(&OutgoingEvent::Contacts { contacts });
                    }
                }
            }
            IncomingCommand::SetProxy { proxy_url } => {
                match proxy::set_global_proxy(&proxy_url) {
                    Ok(cfg_opt) => {
                        let msg = match cfg_opt {
                            Some(cfg) => format!("Proxy configurado ({}). Reconectando…", cfg.redacted()),
                            None => "Proxy desactivado. Reconectando directamente…".to_owned(),
                        };
                        emit(&OutgoingEvent::Notice { message: msg });
                        self.start_bot().await;
                    }
                    Err(err) => {
                        emit(&OutgoingEvent::Error { message: err });
                    }
                }
            }
            IncomingCommand::ImportStickerPack { source } => {
                let src_trimmed = source.trim().to_owned();
                if src_trimmed.is_empty() {
                    return true;
                }
                let stickers_dir = self.data_dir.join("stickers");
                let tx = self.internal_tx.clone();
                tokio::task::spawn_blocking(move || {
                    let loaded = if src_trimmed.starts_with("http://")
                        || src_trimmed.starts_with("https://")
                        || src_trimmed.contains("signal.art")
                    {
                        sticker_import::load_signal_pack_raw(&src_trimmed)
                    } else {
                        sticker_import::load_archive_pack_raw(Path::new(&src_trimmed))
                    };
                    let result = loaded.and_then(|(pack_name, raw_items)| {
                        let _ = std::fs::create_dir_all(&stickers_dir);
                        let tmp_dir = real_ffmpeg_temp_dir();
                        let _ = std::fs::create_dir_all(&tmp_dir);
                        let mut saved_items = Vec::new();
                        for (idx, (entry_name, bytes)) in raw_items.into_iter().take(120).enumerate() {
                            let ext = Path::new(&entry_name)
                                .extension()
                                .and_then(|e| e.to_str())
                                .unwrap_or("webp");
                            let tmp_file = tmp_dir.join(format!("imp_{}_{idx}.{ext}", std::process::id()));
                            if std::fs::write(&tmp_file, &bytes).is_err() {
                                continue;
                            }
                            if let Ok((raw_webp, w, h, _)) = ensure_sticker_webp(&tmp_file, false) {
                                let webp_bytes = inject_whatsapp_sticker_exif(
                                    &raw_webp,
                                    w,
                                    h,
                                    Some(&pack_name),
                                    Some("ZapWin"),
                                );
                                let hash_hex = sticker_content_id(&webp_bytes);
                                let saved_webp = stickers_dir.join(format!("fav_{hash_hex}.webp"));
                                let saved_base = stickers_dir.join(format!("fav_{hash_hex}"));
                                if std::fs::write(&saved_webp, &webp_bytes).is_ok() {
                                    let preview = render_sticker_preview(&saved_webp, &saved_base)
                                        .unwrap_or_else(|_| saved_webp.to_string_lossy().into_owned());
                                    saved_items.push((
                                        hash_hex,
                                        preview,
                                        saved_webp.to_string_lossy().into_owned(),
                                    ));
                                }
                            }
                            let _ = std::fs::remove_file(&tmp_file);
                        }
                        if saved_items.is_empty() {
                            Err("No se encontraron stickers válidos en el paquete.".to_owned())
                        } else {
                            Ok((pack_name, saved_items))
                        }
                    });
                    let _ = tx.send(InternalEvent::StickerPackPrepared { result });
                });
            }
            IncomingCommand::ExportChat {
                chat_id,
                output_path,
                include_media,
            } => {
                let resolved = self.archive.resolve_existing_chat_id(&chat_id);
                let chat_title = self.peer_display_name(&resolved);
                let messages = self.archive.export_all_chat_messages(&resolved).unwrap_or_default();
                let out_clone = output_path.clone();
                let tx = self.internal_tx.clone();
                tokio::task::spawn_blocking(move || {
                    let result = (|| -> Result<(usize, usize), String> {
                        let is_zip = out_clone.to_ascii_lowercase().ends_with(".zip") || include_media;
                        let mut transcript = String::with_capacity(messages.len() * 80 + 128);
                        transcript.push_str(&format!("Exportación de chat de WhatsApp — {chat_title}\r\n"));
                        transcript.push_str("--------------------------------------------------\r\n");

                        let mut media_to_pack: Vec<(String, PathBuf)> = Vec::new();
                        let mut used_names: std::collections::HashSet<String> = std::collections::HashSet::new();

                        for m in &messages {
                            let ts_str = format_export_timestamp(m.timestamp);
                            let author = if m.from_me { "Tú" } else { m.sender_name.as_str() };
                            let mut body = m.text.clone();
                            if is_zip && include_media {
                                if let Some(ref mp) = m.media_path {
                                    let p = Path::new(mp);
                                    if p.exists() {
                                        let base_name = m
                                            .media_filename
                                            .clone()
                                            .filter(|s| !s.trim().is_empty())
                                            .or_else(|| p.file_name().map(|n| n.to_string_lossy().into_owned()))
                                            .unwrap_or_else(|| format!("{}.bin", m.id));
                                        let mut safe_name = sanitize_fs_component(&base_name, "archivo");
                                        if !used_names.insert(safe_name.to_ascii_lowercase()) {
                                            safe_name = format!("{}_{safe_name}", media_to_pack.len() + 1);
                                            used_names.insert(safe_name.to_ascii_lowercase());
                                        }
                                        media_to_pack.push((safe_name.clone(), p.to_path_buf()));
                                        if body.is_empty() {
                                            body = format!("<adjunto: {safe_name}>");
                                        } else {
                                            body = format!("{body} <adjunto: {safe_name}>");
                                        }
                                    }
                                }
                            }
                            transcript.push_str(&format!("[{ts_str}] {author}: {body}\r\n"));
                        }

                        if let Some(parent) = Path::new(&out_clone).parent() {
                            let _ = std::fs::create_dir_all(parent);
                        }

                        if out_clone.to_ascii_lowercase().ends_with(".zip") {
                            let file = std::fs::File::create(&out_clone)
                                .map_err(|e| format!("No se pudo crear el archivo ZIP: {e}"))?;
                            let mut zip = zip::ZipWriter::new(file);
                            let opts = zip::write::SimpleFileOptions::default()
                                .compression_method(zip::CompressionMethod::Deflated);
                            zip.start_file("_chat.txt", opts).map_err(|e| e.to_string())?;
                            zip.write_all(transcript.as_bytes()).map_err(|e| e.to_string())?;

                            let mut packed = 0usize;
                            for (archive_name, src_path) in &media_to_pack {
                                if let Ok(bytes) = std::fs::read(src_path) {
                                    if zip.start_file(format!("media/{archive_name}"), opts).is_ok()
                                        && zip.write_all(&bytes).is_ok()
                                    {
                                        packed += 1;
                                    }
                                }
                            }
                            zip.finish().map_err(|e| e.to_string())?;
                            Ok((messages.len(), packed))
                        } else {
                            std::fs::write(&out_clone, transcript.as_bytes())
                                .map_err(|e| format!("No se pudo guardar el archivo TXT: {e}"))?;
                            Ok((messages.len(), 0))
                        }
                    })();
                    let _ = tx.send(InternalEvent::ChatExportFinished {
                        chat_id: resolved,
                        output_path: out_clone,
                        result,
                    });
                });
            }
            IncomingCommand::Reconnect => {
                if let Some(client) = self.client.clone() {
                    tokio::spawn(async move {
                        client.reconnect_immediately().await;
                    });
                } else {
                    self.start_bot().await;
                }
            }
            IncomingCommand::Relink => {
                if self.is_connected {
                    self.emit_status("connected", None);
                } else {
                    self.reset_session_and_relink(false, Some("Generando un nuevo código QR…".to_owned()))
                        .await;
                }
            }
            IncomingCommand::Logout => {
                if self.is_connected {
                    if let Some(client) = self.client.clone() {
                        let _ = tokio::time::timeout(std::time::Duration::from_secs(3), client.logout()).await;
                    }
                }
                self.reset_session_and_relink(
                    true,
                    Some("Sesión cerrada. Escanea el nuevo código QR para volver a vincular.".to_owned()),
                )
                .await;
            }
            IncomingCommand::Shutdown => {
                self.stop_bot().await;
                return false;
            }
        }
        true
    }

    fn handle_internal(&mut self, ev: InternalEvent) {
        match ev {
            InternalEvent::SentMediaPersisted {
                chat_id,
                id,
                path,
                mime,
                size,
                duration_secs,
            } => {
                if let Ok(Some(updated)) = self.archive.set_sent_media_meta(
                    &chat_id,
                    &id,
                    &path,
                    &mime,
                    size,
                    duration_secs,
                ) {
                    emit(&OutgoingEvent::MessageUpdated { message: updated });
                }
            }
            InternalEvent::SentRawProto { chat_id, id, raw } => {
                self.archive.update_raw_proto(&chat_id, &id, &raw);
            }
            InternalEvent::SentLinkPreview {
                chat_id,
                id,
                url,
                title,
                description,
            } => {
                if let Ok(Some(updated)) = self.archive.set_message_link_preview(
                    &chat_id,
                    &id,
                    &url,
                    title.as_deref(),
                    description.as_deref(),
                ) {
                    emit(&OutgoingEvent::MessageUpdated { message: updated });
                }
            }
            InternalEvent::Sent { chat_id, id, error } => {
                let updated_res = if error.is_some() {
                    self.archive.update_message_status(&chat_id, &id, "failed")
                } else {
                    self.archive.promote_message_status(&chat_id, &id, "sent")
                };
                if let Ok(Some(updated)) = updated_res {
                    let cid = updated.chat_id.clone();
                    emit(&OutgoingEvent::MessageUpdated { message: updated });
                    if let Ok(Some(chat)) = self.archive.get_chat(&cid) {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
                if let Some(err) = error {
                    emit(&OutgoingEvent::Error {
                        message: format!("No se pudo enviar: {err}"),
                    });
                }
            }
            InternalEvent::PollCreated {
                chat_id,
                question,
                options,
                allow_multiple,
                result,
            } => match result {
                Ok((id, secret)) => {
                    let stored = StoredPoll {
                        question: question.clone(),
                        allow_multiple,
                        options,
                        votes: HashMap::new(),
                    };
                    let dto = MessageDto {
                        id,
                        chat_id: chat_id.clone(),
                        sender: self
                            .me_lid
                            .clone()
                            .filter(|s| !s.is_empty())
                            .or_else(|| self.me_jid.clone())
                            .unwrap_or_else(|| "me".to_owned()),
                        sender_name: self.me_name.clone().unwrap_or_else(|| "Tú".to_owned()),
                        from_me: true,
                        timestamp: now_unix(),
                        text: format!("📊 {question}"),
                        kind: "poll".to_owned(),
                        status: "sent".to_owned(),
                        quoted: None,
                        reactions: Vec::new(),
                        media_path: None,
                        media_mime: None,
                        media_filename: None,
                        media_size: None,
                        media_duration_secs: None,
                        is_edited: false,
                        is_starred: false,
                        has_downloadable_media: false,
                        poll: Some(stored.to_dto()),
                        latitude: None,
                        longitude: None,
                        location_name: None,
                        location_address: None,
                        is_deleted: false,
                            link_title: None,
                        link_description: None,
                        link_url: None,
                        link_thumb_path: None,
                        is_view_once: false,
                        sticker_audio_path: None,
                    };
                    let _ = self
                        .archive
                        .upsert_message(&dto, None, Some((&stored, Some(&secret))), false);
                    emit(&OutgoingEvent::MessageAdded {
                        message: dto,
                        notify: false,
                        preview_path: None,
                    });
                    if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
                Err(err) => {
                    emit(&OutgoingEvent::Error {
                        message: format!("No se pudo enviar la encuesta: {err}"),
                    });
                }
            },
            InternalEvent::CallStarted {
                chat_id,
                peer_name,
                is_video,
                is_incoming,
                is_group_call,
                muted,
                camera_enabled,
                video_stop,
                video_port,
                result,
            } => match result {
                Ok(handle) => {
                    let call_id = handle.call_id().to_owned();
                    let mut initial_participants: Vec<String> = Vec::new();
                    if is_group_call {
                        if let Some(gs) = handle.group_state() {
                            if let Some(snap) = gs.snapshot() {
                                let me_jids = self.me_jids();
                                for p in &snap.participants {
                                    if p.is_connected() {
                                        let jid_str = p.pn.as_ref().unwrap_or(&p.jid).to_non_ad_string();
                                        if !me_jids.iter().any(|m| strip_device_from_jid(m) == strip_device_from_jid(&jid_str)) {
                                            let name = self.peer_display_name(&jid_str);
                                            if !initial_participants.contains(&name) {
                                                initial_participants.push(name);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    let handle = Arc::new(handle);
                    if let Some(mut events) = handle.take_events() {
                        let tx = self.internal_tx.clone();
                        let cid = call_id.clone();
                        tokio::spawn(async move {
                            while let Ok(ev) = events.recv().await {
                                match ev {
                                    CallEvent::RelayAllocated => {
                                        let _ = tx.send(InternalEvent::CallMediaEvent {
                                            call_id: cid.clone(),
                                            phase: "active".to_owned(),
                                            reason: None,
                                        });
                                    }
                                    CallEvent::GroupUpdated(update) => {
                                        let jids: Vec<String> = update
                                            .participants
                                            .iter()
                                            .filter(|p| p.is_connected())
                                            .map(|p| p.pn.as_ref().unwrap_or(&p.jid).to_non_ad_string())
                                            .collect();
                                        let _ = tx.send(InternalEvent::CallGroupRosterUpdated {
                                            call_id: cid.clone(),
                                            participant_jids: jids,
                                        });
                                    }
                                    CallEvent::RelayAllocateFailed(code) => {
                                        let _ = tx.send(InternalEvent::CallMediaEvent {
                                            call_id: cid.clone(),
                                            phase: "ended".to_owned(),
                                            reason: Some(format!("Error de relay VoIP ({code})")),
                                        });
                                        break;
                                    }
                                    CallEvent::RelayAllocateTimedOut => {
                                        let _ = tx.send(InternalEvent::CallMediaEvent {
                                            call_id: cid.clone(),
                                            phase: "ended".to_owned(),
                                            reason: Some("Tiempo de espera agotado en llamada".to_owned()),
                                        });
                                        break;
                                    }
                                    _ => {}
                                }
                            }
                        });
                    }

                    let phase = if is_incoming || chat_id.starts_with("calllink:") || !initial_participants.is_empty() {
                        "active"
                    } else {
                        "ringing"
                    };
                    let cam_on = camera_enabled
                        .as_ref()
                        .map(|c| c.load(Ordering::Relaxed))
                        .unwrap_or(false);
                    let p_count = initial_participants.len() as u32;
                    self.active_call = Some(ActiveCall {
                        call_id: call_id.clone(),
                        chat_id: chat_id.clone(),
                        peer_name: peer_name.clone(),
                        is_video,
                        is_incoming,
                        is_group_call,
                        participants: initial_participants.clone(),
                        started_at: now_unix(),
                        connected_at: if phase == "active" { Some(now_unix()) } else { None },
                        muted,
                        camera_enabled,
                        video_stop,
                        video_port,
                        handle,
                    });
                    emit(&OutgoingEvent::CallState {
                        call: CallStateDto {
                            call_id,
                            chat_id,
                            peer_name,
                            phase: phase.to_owned(),
                            is_video,
                            is_muted: false,
                            is_camera_enabled: cam_on,
                            video_port,
                            reason: None,
                            is_group_call,
                            participant_count: p_count,
                            participants: initial_participants,
                        },
                    });
                }
                Err(err) => {
                    if let Some(stop) = &video_stop {
                        stop.store(true, Ordering::Relaxed);
                    }
                    emit(&OutgoingEvent::Error {
                        message: format!("No se pudo establecer la llamada VoIP: {err}"),
                    });
                    emit(&OutgoingEvent::CallState {
                        call: CallStateDto {
                            call_id: String::new(),
                            chat_id,
                            peer_name,
                            phase: "ended".to_owned(),
                            is_video,
                            is_muted: false,
                            is_camera_enabled: false,
                            video_port: None,
                            reason: Some(err),
                            is_group_call,
                            participant_count: 0,
                            participants: Vec::new(),
                        },
                    });
                }
            },
            InternalEvent::CallMediaEvent {
                call_id,
                phase,
                reason,
            } => {
                if phase == "active" {
                    if let Some(call) = &mut self.active_call {
                        if call.call_id == call_id {
                            if call.connected_at.is_none() {
                                call.connected_at = Some(now_unix());
                            }
                            let cam_on = call
                                .camera_enabled
                                .as_ref()
                                .map(|c| c.load(Ordering::Relaxed))
                                .unwrap_or(false);
                            emit(&OutgoingEvent::CallState {
                                call: CallStateDto {
                                    call_id: call.call_id.clone(),
                                    chat_id: call.chat_id.clone(),
                                    peer_name: call.peer_name.clone(),
                                    phase: "active".to_owned(),
                                    is_video: call.is_video,
                                    is_muted: call.muted.load(Ordering::Relaxed),
                                    is_camera_enabled: cam_on,
                                    video_port: call.video_port,
                                    reason: None,
                                    is_group_call: call.is_group_call,
                                    participant_count: call.participants.len() as u32,
                                    participants: call.participants.clone(),
                                },
                            });
                        }
                    }
                } else if phase == "ended" {
                    self.finish_active_call("answered", reason);
                }
            }
            InternalEvent::CallGroupRosterUpdated {
                call_id,
                participant_jids,
            } => {
                let me_jids = self.me_jids();
                let mut names = Vec::new();
                for jid_str in participant_jids {
                    if !me_jids.iter().any(|m| strip_device_from_jid(m) == strip_device_from_jid(&jid_str)) {
                        let n = self.peer_display_name(&jid_str);
                        if !names.contains(&n) {
                            names.push(n);
                        }
                    }
                }
                if let Some(call) = &mut self.active_call {
                    if call.call_id == call_id {
                        call.is_group_call = true;
                        call.participants = names.clone();
                        if !names.is_empty() && call.connected_at.is_none() {
                            call.connected_at = Some(now_unix());
                        }
                        let cam_on = call
                            .camera_enabled
                            .as_ref()
                            .map(|c| c.load(Ordering::Relaxed))
                            .unwrap_or(false);
                        let phase = if call.connected_at.is_some() { "active" } else { "ringing" };
                        emit(&OutgoingEvent::CallState {
                            call: CallStateDto {
                                call_id: call.call_id.clone(),
                                chat_id: call.chat_id.clone(),
                                peer_name: call.peer_name.clone(),
                                phase: phase.to_owned(),
                                is_video: call.is_video,
                                is_muted: call.muted.load(Ordering::Relaxed),
                                is_camera_enabled: cam_on,
                                video_port: call.video_port,
                                reason: None,
                                is_group_call: true,
                                participant_count: names.len() as u32,
                                participants: names,
                            },
                        });
                    }
                }
            }
            InternalEvent::MediaDownloaded {
                chat_id,
                message_id,
                is_sticker,
                silent,
                send_path,
                sticker_audio_path,
                result,
            } => {
                self.media_dl_in_flight.remove(&(chat_id.clone(), message_id.clone()));
                match result {
                    Ok(path) => {
                        if let Ok(Some(updated)) = self.archive.set_media_and_sticker_audio(
                            &chat_id,
                            &message_id,
                            &path,
                            sticker_audio_path.as_deref(),
                        ) {
                            let is_from_me = updated.from_me;
                            let msg_ts = updated.timestamp;
                            emit(&OutgoingEvent::MessageUpdated { message: updated });
                            if is_sticker {
                                let sid = send_path
                                    .as_deref()
                                    .and_then(|p| std::fs::read(p).ok())
                                    .or_else(|| std::fs::read(&path).ok())
                                    .map(|b| sticker_content_id(&b))
                                    .unwrap_or_else(|| short_hash(&format!("{chat_id}:{message_id}")));
                                let _ = self.archive.upsert_sticker(
                                    &sid,
                                    &path,
                                    send_path.as_deref(),
                                    sticker_audio_path.as_deref(),
                                    false,
                                    is_from_me,
                                    !is_from_me,
                                    if msg_ts > 0 { msg_ts } else { now_unix() },
                                );
                                self.emit_stickers();
                            }
                        }
                    }
                    Err(err) => {
                        if !silent {
                            let friendly = if err.contains("410") || err.contains("404") || err.contains("CDN rejected") {
                                "Este archivo ya expiró en los servidores de WhatsApp y no está disponible para descargar.".to_owned()
                            } else {
                                format!("Error descargando archivo: {err}")
                            };
                            emit(&OutgoingEvent::Error { message: friendly });
                        }
                    }
                }
            }
            InternalEvent::VideoStickerPrepared {
                chat_id,
                pack_name,
                publisher,
                reply_to_id,
                reply_to_sender,
                reply_to_text,
                result,
            } => match result {
                Ok((webp_path, audio_path)) => {
                    self.send_sticker_now(
                        chat_id,
                        webp_path.clone(),
                        audio_path.clone(),
                        pack_name,
                        publisher,
                        false,
                        reply_to_id,
                        reply_to_sender,
                        reply_to_text,
                    );
                    let _ = std::fs::remove_file(&webp_path);
                    if let Some(ap) = audio_path {
                        let _ = std::fs::remove_file(&ap);
                    }
                }
                Err(err) => {
                    emit(&OutgoingEvent::Error {
                        message: err,
                    });
                }
            },
            InternalEvent::StickerSynced {
                id,
                png_path,
                webp_path,
                is_favorite,
                is_recent,
                is_received,
                timestamp,
                wa_filehash,
                wa_meta_json,
            } => {
                let _ = self.archive.upsert_sticker(
                    &id,
                    &png_path,
                    Some(&webp_path),
                    None,
                    is_favorite,
                    is_recent,
                    is_received,
                    timestamp,
                );
                if wa_filehash.is_some() || wa_meta_json.is_some() {
                    let _ = self.archive.set_sticker_wa_meta(
                        &id,
                        wa_filehash.as_deref(),
                        wa_meta_json.as_deref(),
                    );
                }
                self.emit_stickers();
            }
            InternalEvent::AnimatedStickersUpgraded { stickers, messages } => {
                let upgraded_any_sticker = !stickers.is_empty();
                for (id, new_path) in stickers {
                    let _ = self.archive.update_sticker_path(&id, &new_path);
                }
                for (chat_id, msg_id, new_path) in messages {
                    if let Ok(Some(updated)) = self.archive.set_media_path(&chat_id, &msg_id, &new_path) {
                        emit(&OutgoingEvent::MessageUpdated { message: updated });
                    }
                }
                if upgraded_any_sticker {
                    self.emit_stickers();
                }
            }
            InternalEvent::StatusMediaDownloaded { status_id, path } => {
                if let Ok(Some(st)) = self.archive.set_status_media_path(&status_id, &path) {
                    emit(&OutgoingEvent::StatusAdded { status: st });
                }
            }
            InternalEvent::StatusPosted { status, error } => {
                if let Some(err) = error {
                    emit(&OutgoingEvent::Error {
                        message: format!("No se pudo publicar el estado: {err}"),
                    });
                } else if let Some(st) = status {
                    let _ = self.archive.upsert_status(&st);
                    emit(&OutgoingEvent::StatusAdded { status: st });
                }
            }
            InternalEvent::RegularLowRecovered(ok) => {
                if ok {
                    let _ = self.archive.set_meta("regular_low_recovered_v2", "1");
                }
                self.emit_chats();
                self.emit_stickers();
                self.emit_calls();
            }
            InternalEvent::RegularRecovered(ok) => {
                if ok {
                    let _ = self.archive.set_meta("regular_recovered_v1", "1");
                }
                self.emit_calls();
                self.emit_chats();
            }
            InternalEvent::AvatarFetched { chat_id, path, retryable } => {
                if let Some(p) = path {
                    let _ = self.archive.set_chat_avatar(&chat_id, &p);
                    let aliases = self.archive.related_jids(&chat_id);
                    emit(&OutgoingEvent::AvatarUpdated {
                        chat_id,
                        avatar_path: p.clone(),
                    });
                    for alias in aliases {
                        let _ = self.archive.set_chat_avatar(&alias, &p);
                        emit(&OutgoingEvent::AvatarUpdated {
                            chat_id: alias,
                            avatar_path: p.clone(),
                        });
                    }
                } else if retryable {
                    self.avatar_fetch_requested.remove(&chat_id);
                }
            }
            InternalEvent::PairCodeResult(res) => match res {
                Ok(code) => {
                    self.pair_code = Some(code);
                    self.emit_status("unlinked", None);
                }
                Err(err) => {
                    emit(&OutgoingEvent::Error {
                        message: format!("No se pudo generar código de enlace: {err}"),
                    });
                }
            },
            InternalEvent::GroupsLoaded(groups) => {
                let any = self
                    .archive
                    .with_transaction(|arch| {
                        let mut changed = false;
                        for (jid, subject, count) in &groups {
                            if let Some(subj) = subject {
                                if arch.upsert_contact_with_priority(jid, subj, 3).unwrap_or(false) {
                                    changed = true;
                                }
                            }
                            if let Some(cnt) = count {
                                let _ = arch.upsert_group_member_count(jid, *cnt);
                            }
                        }
                        Ok(changed)
                    })
                    .unwrap_or(false);
                let mut repaired = 0usize;
                if !groups.is_empty() && self.archive.get_meta("fix_group_read_ticks_v2").is_none() {
                    let me_jids = self.me_jids();
                    repaired = self.archive.repair_group_read_statuses(&me_jids).unwrap_or(0);
                    let _ = self.archive.set_meta("fix_group_read_ticks_v2", "1");
                }
                if any || repaired > 0 {
                    self.emit_chats();
                }
            }
            InternalEvent::LidMappingsResolved(pairs) => {
                let any = self
                    .archive
                    .with_transaction(|arch| {
                        let mut changed = false;
                        for (lid, pn) in &pairs {
                            if arch.upsert_lid_pn(lid, pn).unwrap_or(false) {
                                changed = true;
                            }
                        }
                        Ok(changed)
                    })
                    .unwrap_or(false);
                if any {
                    let _ = self.archive.apply_known_contact_names();
                    let _ = self.archive.repair_fallback_sender_names();
                    let _ = self.archive.fix_quoted_senders(&self.me_jids());
                    let _ = self.archive.fix_raw_mentions(&self.me_jids());
                    self.emit_chats();
                }
            }
            InternalEvent::ContactsResynced(ok) => {
                if ok {
                    let _ = self.archive.set_meta("contacts_synced_v2", "1");
                }
                let _ = self.archive.apply_known_contact_names();
                self.emit_chats();
            }
            InternalEvent::StarsRecovered(ok) => {
                if ok {
                    let _ = self.archive.set_meta("regular_high_recovered_v5", "1");
                }
                self.emit_starred();
                self.emit_chats();
            }
            InternalEvent::CommunitiesLoaded(communities) => {
                let mut to_fetch = Vec::new();
                for c in &communities {
                    let _ = self.archive.upsert_contact_with_priority(&c.id, &c.name, 3);
                    if c.participant_count > 0 {
                        let _ = self.archive.upsert_group_member_count(&c.id, c.participant_count);
                    }
                    if c.avatar_path.is_none() {
                        to_fetch.push(c.id.clone());
                    }
                    for sg in &c.subgroups {
                        let _ = self.archive.upsert_contact_with_priority(&sg.id, &sg.name, 3);
                        if sg.participant_count > 0 {
                            let _ = self.archive.upsert_group_member_count(&sg.id, sg.participant_count);
                        }
                        if sg.avatar_path.is_none() {
                            to_fetch.push(sg.id.clone());
                        }
                    }
                }
                emit(&OutgoingEvent::Communities { communities });
                for jid in to_fetch {
                    self.start_avatar_fetch(jid);
                }
            }
            InternalEvent::ChannelsLoaded(channels) => {
                emit(&OutgoingEvent::Channels { channels });
            }
            InternalEvent::ChannelMessagesLoaded {
                channel_id,
                messages,
            } => {
                let mut plain_msgs = Vec::with_capacity(messages.len());
                for (server_id, msg) in messages {
                    if msg.poll.is_some() {
                        self.channel_polls
                            .insert((channel_id.clone(), msg.id.clone()), (server_id, msg.clone()));
                    }
                    plain_msgs.push(msg);
                }
                emit(&OutgoingEvent::ChannelMessages {
                    channel_id,
                    messages: plain_msgs,
                });
            }
            InternalEvent::PollVoteDecrypted {
                chat_id,
                message_id,
                voter_key,
                option_hashes,
            } => {
                if let Ok(Some(updated)) = self.archive.apply_poll_vote_hashes(
                    &chat_id,
                    &message_id,
                    &voter_key,
                    &option_hashes,
                ) {
                    emit(&OutgoingEvent::MessageUpdated { message: updated });
                }
            }
            InternalEvent::GroupCreated { result } => match result {
                Ok((gid, subject)) => {
                    let _ = self.archive.upsert_contact_with_priority(&gid, &subject, 3);
                    let _ = self.archive.ensure_chat(&gid, Some(&subject), true, now_unix());
                    if let Ok(Some(chat)) = self.archive.get_chat(&gid) {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
                Err(err) => {
                    emit(&OutgoingEvent::Error {
                        message: format!("No se pudo crear el grupo: {err}"),
                    });
                }
            },
            InternalEvent::GroupInfoLoaded {
                chat_id,
                description,
                participants,
                creation_time,
                is_locked,
                is_announcement,
            } => {
                let me_jids = self.me_jids();
                if !participants.is_empty() {
                    let _ = self.archive.upsert_group_member_count(&chat_id, participants.len() as u32);
                }
                let mut is_me_admin = false;
                let mut members = Vec::with_capacity(participants.len());
                let mut db_members: Vec<(String, bool)> = Vec::with_capacity(participants.len());
                for (primary, lid, is_admin) in participants {
                    if let Some(ref l) = lid {
                        let _ = self.archive.upsert_lid_pn(l, &primary);
                    }
                    if is_admin
                        && (me_jids.iter().any(|m| m == &primary)
                            || lid.as_deref().is_some_and(|l| me_jids.iter().any(|m| m == l)))
                    {
                        is_me_admin = true;
                    }
                    db_members.push((primary.clone(), is_admin));
                    let name = self
                        .archive
                        .contact_name(&primary)
                        .or_else(|| lid.as_deref().and_then(|l| self.archive.contact_name(l)))
                        .or_else(|| self.archive.sender_name_from_messages(&primary))
                        .or_else(|| lid.as_deref().and_then(|l| self.archive.sender_name_from_messages(l)))
                        .unwrap_or_else(|| pretty_jid(&primary));
                    members.push(GroupMemberDto {
                        jid: primary,
                        name,
                        is_admin,
                    });
                }
                let _ = self.archive.replace_group_members(&chat_id, &db_members);
                members.sort_by(|a, b| b.is_admin.cmp(&a.is_admin).then_with(|| a.name.to_lowercase().cmp(&b.name.to_lowercase())));
                emit(&OutgoingEvent::GroupInfo {
                    chat_id: chat_id.clone(),
                    description,
                    participants: members,
                });
                let (message_count, media_count, media_bytes) =
                    self.archive.get_chat_stats(&chat_id).unwrap_or((0, 0, 0));
                let shared_media = self.archive.list_chat_media(&chat_id, 80).unwrap_or_default();
                let shared_docs = self.archive.list_chat_docs(&chat_id, 60).unwrap_or_default();
                let shared_links = self.archive.list_chat_links(&chat_id, 60).unwrap_or_default();
                emit(&OutgoingEvent::ChatInfo {
                    info: ChatInfoDto {
                        chat_id: chat_id.clone(),
                        about: None,
                        is_business: false,
                        verified_name: None,
                        message_count,
                        media_count,
                        media_bytes,
                        shared_media,
                        shared_docs,
                        shared_links,
                        common_groups: Vec::new(),
                        creation_time,
                        is_locked,
                        is_announcement,
                        is_me_admin,
                    },
                });

                let fixed_chats = self.archive.fix_raw_mentions(&self.me_jids()).unwrap_or_default();
                if !fixed_chats.is_empty() {
                    if let Some(ref open_cid) = self.open_chat_id {
                        if fixed_chats.iter().any(|c| c == open_cid) {
                            if let Ok((msgs, has_more)) = self.archive.list_messages(open_cid, 60, None) {
                                emit(&OutgoingEvent::Messages {
                                    chat_id: open_cid.clone(),
                                    messages: msgs,
                                    has_more,
                                    prepend: false,
                                });
                            }
                        }
                    }
                    self.emit_chats();
                }
            }
            InternalEvent::ContactAboutLoaded {
                chat_id,
                about,
                is_business,
                verified_name,
            } => {
                let _ = self.archive.set_chat_about(&chat_id, about.as_deref());
                let (message_count, media_count, media_bytes) =
                    self.archive.get_chat_stats(&chat_id).unwrap_or((0, 0, 0));
                let shared_media = self.archive.list_chat_media(&chat_id, 80).unwrap_or_default();
                let shared_docs = self.archive.list_chat_docs(&chat_id, 60).unwrap_or_default();
                let shared_links = self.archive.list_chat_links(&chat_id, 60).unwrap_or_default();
                let common_groups = self.archive.list_common_groups(&chat_id).unwrap_or_default();
                emit(&OutgoingEvent::ChatInfo {
                    info: ChatInfoDto {
                        chat_id,
                        about,
                        is_business,
                        verified_name,
                        message_count,
                        media_count,
                        media_bytes,
                        shared_media,
                        shared_docs,
                        shared_links,
                        common_groups,
                        creation_time: None,
                        is_locked: false,
                        is_announcement: false,
                        is_me_admin: false,
                    },
                });
            }
            InternalEvent::GroupInviteLinkLoaded { chat_id, result } => match result {
                Ok(link) => emit(&OutgoingEvent::GroupInviteLink { chat_id, link }),
                Err(err) => emit(&OutgoingEvent::Error {
                    message: format!("No se pudo obtener el enlace del grupo: {err}"),
                }),
            },
            InternalEvent::GroupLeftResult { chat_id, result } => match result {
                Ok(()) => {
                    let _ = self.archive.delete_chat_up_to(&chat_id, None);
                    emit(&OutgoingEvent::GroupLeft { chat_id: chat_id.clone() });
                    emit(&OutgoingEvent::ChatDeleted { chat_id });
                }
                Err(err) => emit(&OutgoingEvent::Error {
                    message: format!("No se pudo salir del grupo: {err}"),
                }),
            },
            InternalEvent::StorageStatsReady(stats) => {
                emit(&OutgoingEvent::StorageStats { stats });
            }
            InternalEvent::MediaCacheCleared { freed_bytes, stats } => {
                emit(&OutgoingEvent::MediaCacheCleared { freed_bytes, stats });
                self.emit_chats();
                if let Some(ref open_cid) = self.open_chat_id {
                    if let Ok((msgs, has_more)) = self.archive.list_messages(open_cid, 60, None) {
                        emit(&OutgoingEvent::Messages {
                            chat_id: open_cid.clone(),
                            messages: msgs,
                            has_more,
                            prepend: false,
                        });
                    }
                }
            }
            InternalEvent::AccountPrivacyLoaded {
                last,
                online,
                profile,
                status,
                group_add,
                read_receipts,
                me_about,
            } => {
                emit(&OutgoingEvent::AccountPrivacy {
                    last,
                    online,
                    profile,
                    status,
                    group_add,
                    read_receipts,
                    me_about,
                });
            }
            InternalEvent::OlderRequestFailed { chat_id } => {
                self.pending_older_chats.remove(&chat_id);
                emit(&OutgoingEvent::OlderHistoryResult {
                    chat_id,
                    added_count: 0,
                    has_more: false,
                });
            }
            InternalEvent::ProfileSaved {
                name,
                about,
                avatar_path,
                error,
            } => {
                if let Some(ref n) = name {
                    self.me_name = Some(n.clone());
                    self.emit_status(if self.is_connected { "connected" } else { "disconnected" }, None);
                }
                if let (Some(me), Some(av)) = (self.me_jid.clone(), avatar_path.clone()) {
                    let _ = self.archive.set_chat_avatar(&me, &av);
                    emit(&OutgoingEvent::AvatarUpdated {
                        chat_id: me,
                        avatar_path: av,
                    });
                }
                if name.is_some() || about.is_some() || avatar_path.is_some() {
                    emit(&OutgoingEvent::ProfileUpdated {
                        name,
                        about,
                        avatar_path,
                    });
                    emit(&OutgoingEvent::Notice {
                        message: "Perfil actualizado correctamente.".to_owned(),
                    });
                }
                if let Some(err) = error {
                    emit(&OutgoingEvent::Error { message: err });
                }
            }
            InternalEvent::GroupAdminDone {
                chat_id,
                new_name,
                new_avatar_path,
                notice,
                error,
            } => {
                if let Some(ref n) = new_name {
                    if let Ok(Some(chat)) = self.archive.set_chat_name(&chat_id, n) {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
                if let Some(ref av) = new_avatar_path {
                    let _ = self.archive.set_chat_avatar(&chat_id, av);
                    emit(&OutgoingEvent::AvatarUpdated {
                        chat_id: chat_id.clone(),
                        avatar_path: av.clone(),
                    });
                    if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
                if let Some(msg) = notice {
                    emit(&OutgoingEvent::Notice { message: msg });
                }
                if let Some(err) = error {
                    emit(&OutgoingEvent::Error { message: err });
                }
                // Refresh group metadata so members, admins, description, and permissions reflect server state
                if let (Some(client), Ok(jid)) = (self.client.clone(), chat_id.parse::<Jid>()) {
                    let tx = self.internal_tx.clone();
                    tokio::spawn(async move {
                        if let Ok(mut meta) = client.groups().fetch_metadata(&jid).await {
                            client.groups().resolve_participant_addresses(&mut meta).await;
                            let description = meta.description.unwrap_or_default();
                            let creation_time = meta.creation_time.map(|v| v as i64);
                            let is_locked = meta.is_locked;
                            let is_announcement = meta.is_announcement;
                            let participants = meta
                                .participants
                                .into_iter()
                                .map(|p| {
                                    let primary = p.phone_number.as_ref().unwrap_or(&p.jid).to_non_ad_string();
                                    let lid = p.lid.as_ref().map(|l| l.to_non_ad_string());
                                    (primary, lid, p.is_admin() || p.is_super_admin())
                                })
                                .collect();
                            let _ = tx.send(InternalEvent::GroupInfoLoaded {
                                chat_id,
                                description,
                                participants,
                                creation_time,
                                is_locked,
                                is_announcement,
                            });
                        }
                    });
                }
            }
            InternalEvent::ContactSavedResult {
                jid,
                full_name,
                error,
            } => {
                if error.as_deref().is_some_and(|e| e.contains("no está registrado")) {
                    emit(&OutgoingEvent::Error {
                        message: error.unwrap_or_default(),
                    });
                } else {
                    let canonical = self.archive.canonical_chat_id(&jid);
                    let _ = self.archive.upsert_contact_with_priority(&canonical, &full_name, 3);
                    let _ = self.archive.ensure_chat(&canonical, Some(&full_name), false, now_unix());
                    if let Ok(Some(chat)) = self.archive.set_chat_name(&canonical, &full_name) {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                    if let Ok(contacts) = self.archive.list_contacts(1500) {
                        emit(&OutgoingEvent::Contacts { contacts });
                    }
                    emit(&OutgoingEvent::Notice {
                        message: error.unwrap_or_else(|| format!("Contacto «{full_name}» guardado.")),
                    });
                }
            }
            InternalEvent::StickerPackPrepared { result } => match result {
                Ok((pack_name, items)) => {
                    let ts = now_unix();
                    let count = items.len();
                    for (id, preview_path, webp_path) in items {
                        let _ = self.archive.upsert_sticker(
                            &id,
                            &preview_path,
                            Some(&webp_path),
                            None,
                            true,
                            false,
                            false,
                            ts,
                        );
                    }
                    self.emit_stickers();
                    emit(&OutgoingEvent::StickerPackImported { pack_name, count });
                }
                Err(err) => {
                    emit(&OutgoingEvent::Error { message: err });
                }
            },
            InternalEvent::ChatExportFinished {
                chat_id,
                output_path,
                result,
            } => match result {
                Ok((message_count, media_count)) => {
                    emit(&OutgoingEvent::ChatExported {
                        chat_id,
                        output_path,
                        message_count,
                        media_count,
                    });
                }
                Err(err) => {
                    emit(&OutgoingEvent::Error { message: err });
                }
            },
        }
    }

    async fn handle_wa_event(&mut self, generation: u64, event: Arc<wa_events::Event>) {
        if generation != self.bot_gen {
            return;
        }
        use wa_events::Event as E;
        match &*event {
            E::IncomingCall(call) => {
                let call_id = call.action.call_id().to_owned();
                let (chat_id, is_group_call) = match &call.action {
                    CallAction::Offer {
                        group_jid: Some(gjid),
                        ..
                    } => (gjid.to_non_ad_string(), true),
                    _ => (
                        call.from.to_non_ad_string(),
                        matches!(call.from.server, whatsapp_rust::prelude::Server::Call),
                    ),
                };
                let peer_name = self.peer_display_name(&chat_id);
                match &call.action {
                    CallAction::Offer { is_video, .. } => {
                        if self.active_call.is_some() {
                            if let Some(client) = self.client.clone() {
                                let cloned = call.clone();
                                tokio::spawn(async move {
                                    let _ = client.voip().reject(&cloned).await;
                                });
                            }
                            return;
                        }
                        self.pending_offer = Some((**call).clone());
                        emit(&OutgoingEvent::CallState {
                            call: CallStateDto {
                                call_id,
                                chat_id,
                                peer_name,
                                phase: "incoming".to_owned(),
                                is_video: *is_video,
                                is_muted: false,
                                is_camera_enabled: *is_video,
                                video_port: None,
                                reason: None,
                                is_group_call,
                                participant_count: 0,
                                participants: Vec::new(),
                            },
                        });
                    }
                    CallAction::GroupUpdate { update } => {
                        let jids: Vec<String> = update
                            .participants
                            .iter()
                            .filter(|p| p.is_connected())
                            .map(|p| p.pn.as_ref().unwrap_or(&p.jid).to_non_ad_string())
                            .collect();
                        self.handle_internal(InternalEvent::CallGroupRosterUpdated {
                            call_id,
                            participant_jids: jids,
                        });
                    }
                    CallAction::Terminate { .. } | CallAction::Reject { .. } => {
                        if self
                            .pending_offer
                            .as_ref()
                            .is_some_and(|p| p.action.call_id() == call_id)
                        {
                            self.pending_offer = None;
                            let _ = self.archive.upsert_call(&CallEntryDto {
                                id: call_id.clone(),
                                chat_id: chat_id.clone(),
                                peer_name: peer_name.clone(),
                                is_video: false,
                                is_incoming: true,
                                outcome: "missed".to_owned(),
                                timestamp: now_unix(),
                                duration_secs: 0,
                            });
                            self.emit_calls();
                            emit(&OutgoingEvent::CallState {
                                call: CallStateDto {
                                    call_id,
                                    chat_id,
                                    peer_name,
                                    phase: "ended".to_owned(),
                                    is_video: false,
                                    is_muted: false,
                                    is_camera_enabled: false,
                                    video_port: None,
                                    reason: Some("Llamada terminada".to_owned()),
                                    is_group_call,
                                    participant_count: 0,
                                    participants: Vec::new(),
                                },
                            });
                        } else if self
                            .active_call
                            .as_ref()
                            .is_some_and(|a| a.call_id == call_id && !a.is_group_call)
                        {
                            self.finish_active_call("answered", Some("El otro dispositivo colgó".to_owned()));
                        }
                    }
                    _ => {}
                }
            }
            E::MissedCall(missed) => {
                let chat_id = missed.from.to_non_ad_string();
                let peer_name = self.peer_display_name(&chat_id);
                let _ = self.archive.upsert_call(&CallEntryDto {
                    id: missed.call_id.clone(),
                    chat_id,
                    peer_name,
                    is_video: false,
                    is_incoming: true,
                    outcome: "missed".to_owned(),
                    timestamp: missed.timestamp.as_secs(),
                    duration_secs: 0,
                });
                self.emit_calls();
            }
            E::CallEndedElsewhere(ended) => {
                if self
                    .pending_offer
                    .as_ref()
                    .is_some_and(|p| p.action.call_id() == ended.call_id)
                {
                    let offer = self.pending_offer.take().unwrap();
                    let (chat_id, is_group_call) = match &offer.action {
                        CallAction::Offer {
                            group_jid: Some(gjid),
                            ..
                        } => (gjid.to_non_ad_string(), true),
                        _ => (
                            offer.from.to_non_ad_string(),
                            matches!(offer.from.server, whatsapp_rust::prelude::Server::Call),
                        ),
                    };
                    let peer_name = self.peer_display_name(&chat_id);
                    emit(&OutgoingEvent::CallState {
                        call: CallStateDto {
                            call_id: ended.call_id.clone(),
                            chat_id,
                            peer_name,
                            phase: "ended".to_owned(),
                            is_video: false,
                            is_muted: false,
                            is_camera_enabled: false,
                            video_port: None,
                            reason: Some("Respondida en otro dispositivo".to_owned()),
                            is_group_call,
                            participant_count: 0,
                            participants: Vec::new(),
                        },
                    });
                }
            }
            E::PairingQrCode(qr) => {
                self.qr = Some(format!("{NATIVE_CAMERA_DEEP_LINK_PREFIX}{}", qr.code));
                self.emit_status("unlinked", None);
            }
            E::PairingCode(code) => {
                self.pair_code = Some(code.code.clone());
                self.emit_status("unlinked", None);
            }
            E::PairingCodeError(err) => {
                self.pair_code = None;
                emit(&OutgoingEvent::Error {
                    message: format!("Error de código de enlace: {}", err.error),
                });
                self.emit_status("unlinked", None);
            }
            E::PairingQrCodesExhausted(exhausted) => {
                self.qr = None;
                self.emit_status("unlinked", Some("QR caducado, renovando...".to_owned()));
                if exhausted.disconnected {
                    self.start_bot().await;
                }
            }
            E::PairSuccess(pair) => {
                self.qr = None;
                self.pair_code = None;
                self.me_jid = Some(pair.id.to_non_ad_string());
                self.emit_status("connecting", None);
            }
            E::Connected(_) => {
                self.is_connected = true;
                if let Some(client) = &self.client {
                    self.me_jid = client.pn().map(|j| j.to_non_ad_string());
                    self.me_lid = client.lid().map(|j| j.to_non_ad_string());
                    if let Some(me_pn) = self.me_jid.as_deref() {
                        if let Some(prev) = self.archive.get_meta("account_jid") {
                            if !prev.is_empty() && prev != me_pn {
                                let _ = self.archive.clear_account_data();
                                self.clear_cached_media_dirs();
                                self.avatar_fetch_requested.clear();
                                self.media_dl_in_flight.clear();
                            }
                        }
                        let _ = self.archive.set_meta("account_jid", me_pn);
                    }
                    if let (Some(lid), Some(pn)) = (self.me_lid.as_deref(), self.me_jid.as_deref()) {
                        let _ = self.archive.upsert_lid_pn(lid, pn);
                    }
                    let push = client.push_name();
                    if !push.is_empty() {
                        self.me_name = Some(push);
                    }
                }
                self.qr = None;
                self.pair_code = None;
                if self.archive.get_meta("startup_backfill_v1").is_none() {
                    let _ = self.archive.apply_known_contact_names();
                    let _ = self.archive.fix_quoted_senders(&self.me_jids());
                    let _ = self.archive.fix_raw_mentions(&self.me_jids());
                    let _ = self.archive.set_meta("startup_backfill_v1", "1");
                }
                self.emit_status("connected", None);
                let existing_chats = self.archive.list_chats().unwrap_or_default();
                emit(&OutgoingEvent::Chats {
                    chats: existing_chats.clone(),
                });
                self.emit_calls();

                self.avatar_fetch_requested.clear();
                if let Some(me) = self.me_jid.clone() {
                    self.start_avatar_fetch(me);
                }
                self.spawn_fetch_account_privacy();
                for chat in existing_chats.iter().take(80) {
                    if chat.avatar_path.is_none() {
                        self.start_avatar_fetch(chat.id.clone());
                    }
                }
                for chat in existing_chats.iter().filter(|c| c.is_group && c.avatar_path.is_none()).take(40) {
                    self.start_avatar_fetch(chat.id.clone());
                }

                if let Some(client) = self.client.clone() {
                    let win_online = self.window_online;
                    let client_pres = client.clone();
                    tokio::spawn(async move {
                        let p = client_pres.presence();
                        let _ = if win_online {
                            p.set_available().await
                        } else {
                            p.set_unavailable().await
                        };
                    });

                    // 1. Fetch participating group names and exact participant counts (batch metadata for recent groups missing count)
                    let tx_groups = self.internal_tx.clone();
                    let client_groups = client.clone();
                    let recent_group_jids: Vec<Jid> = existing_chats
                        .iter()
                        .filter(|c| c.is_group && self.archive.get_group_member_count(&c.id).is_none())
                        .take(90)
                        .filter_map(|c| c.id.parse::<Jid>().ok())
                        .collect();
                    tokio::spawn(async move {
                        let mut by_jid: HashMap<String, (Option<String>, Option<u32>)> = HashMap::new();
                        if let Ok(overviews) = client_groups.groups().list_participating().await {
                            for g in overviews {
                                let subj = g
                                    .subject
                                    .map(|s| s.trim().to_owned())
                                    .filter(|s| !s.is_empty());
                                by_jid.insert(g.id.to_non_ad_string(), (subj, g.participant_count));
                            }
                        }
                        // Fetch exact participant counts in chunks of 30 via fetch_metadata_batch
                        for chunk in recent_group_jids.chunks(30) {
                            if let Ok(results) = client_groups.groups().fetch_metadata_batch(chunk).await {
                                for res in results {
                                    match res {
                                        whatsapp_rust::GroupLookupResult::Found(meta) => {
                                            let id_str = meta.id.to_non_ad_string();
                                            let subj = meta
                                                .subject
                                                .as_deref()
                                                .map(str::trim)
                                                .filter(|s| !s.is_empty())
                                                .map(str::to_owned);
                                            let cnt = meta.participants.len() as u32;
                                            let entry = by_jid.entry(id_str).or_insert((None, None));
                                            if entry.0.is_none() {
                                                entry.0 = subj;
                                            }
                                            if cnt > 0 {
                                                entry.1 = Some(cnt);
                                            }
                                        }
                                        whatsapp_rust::GroupLookupResult::Truncated {
                                            id,
                                            participant_count,
                                        } => {
                                            let id_str = id.to_non_ad_string();
                                            let entry = by_jid.entry(id_str).or_insert((None, None));
                                            if participant_count > 0 {
                                                entry.1 = Some(participant_count);
                                            }
                                        }
                                        _ => {}
                                    }
                                }
                            }
                        }
                        let pairs: Vec<(String, Option<String>, Option<u32>)> = by_jid
                            .into_iter()
                            .map(|(id, (subj, cnt))| (id, subj, cnt))
                            .collect();
                        if !pairs.is_empty() {
                            let _ = tx_groups.send(InternalEvent::GroupsLoaded(pairs));
                        }
                    });

                    // 2. Resolve LID <-> PN mappings ONLY for 1:1 chats not already cached in jid_aliases
                    let one_to_one_ids: Vec<String> = existing_chats
                        .iter()
                        .filter(|c| {
                            (c.id.ends_with("@lid") || c.id.ends_with("@s.whatsapp.net"))
                                && !self.archive.has_lid_pn_mapping(&c.id)
                        })
                        .map(|c| c.id.clone())
                        .collect();
                    if !one_to_one_ids.is_empty() {
                        let tx_lids = self.internal_tx.clone();
                        let client_lids = client.clone();
                        tokio::spawn(async move {
                            let mut resolved = Vec::new();
                            for jid_str in one_to_one_ids {
                                if let Ok(jid) = jid_str.parse::<Jid>() {
                                    if let Ok(Some(entry)) = client_lids.get_lid_pn_entry(&jid).await {
                                        let lid_jid = format!("{}@lid", entry.lid);
                                        let pn_jid = format!("{}@s.whatsapp.net", entry.phone_number);
                                        resolved.push((lid_jid, pn_jid));
                                    }
                                }
                            }
                            if !resolved.is_empty() {
                                let _ = tx_lids.send(InternalEvent::LidMappingsResolved(resolved));
                            }
                        });
                    }

                    // 3. Replay phone address-book contacts once via CriticalUnblockLow snapshot
                    if self.archive.get_meta("contacts_synced_v2").is_none() {
                        let tx_contacts = self.internal_tx.clone();
                        let client_contacts = client.clone();
                        tokio::spawn(async move {
                            let ok = client_contacts
                                .resync_app_state(
                                    [WAPatchName::CriticalUnblockLow],
                                    AppStateResyncMode::Snapshot,
                                )
                                .await
                                .map(|r| r.synced.contains(&WAPatchName::CriticalUnblockLow))
                                .unwrap_or(false);
                            tokio::time::sleep(std::time::Duration::from_millis(600)).await;
                            let _ = tx_contacts.send(InternalEvent::ContactsResynced(ok));
                        });
                    }

                    // 4. Replay RegularHigh snapshot once to sync muted chats, favorite chats, starred messages & deleted/cleared chats from phone
                    if self.archive.get_meta("regular_high_recovered_v5").is_none() {
                        let tx_stars = self.internal_tx.clone();
                        let client_stars = client.clone();
                        tokio::spawn(async move {
                            let ok = client_stars
                                .resync_app_state(
                                    [WAPatchName::RegularHigh],
                                    AppStateResyncMode::Snapshot,
                                )
                                .await
                                .map(|r| r.synced.contains(&WAPatchName::RegularHigh))
                                .unwrap_or(false);
                            tokio::time::sleep(std::time::Duration::from_millis(600)).await;
                            let _ = tx_stars.send(InternalEvent::StarsRecovered(ok));
                        });
                    }

                    // 5. Replay RegularLow snapshot once to sync archived chats, pins, mutes & favorite stickers from phone
                    if self.archive.get_meta("regular_low_recovered_v2").is_none() {
                        let tx_low = self.internal_tx.clone();
                        let client_low = client.clone();
                        tokio::spawn(async move {
                            let ok = client_low
                                .resync_app_state(
                                    [WAPatchName::RegularLow],
                                    AppStateResyncMode::Snapshot,
                                )
                                .await
                                .map(|r| r.synced.contains(&WAPatchName::RegularLow))
                                .unwrap_or(false);
                            tokio::time::sleep(std::time::Duration::from_millis(700)).await;
                            let _ = tx_low.send(InternalEvent::RegularLowRecovered(ok));
                        });
                    }

                    // 6. Replay Regular snapshot once to sync recent call log (`call_log` / CallLogSync) from phone
                    if self.archive.get_meta("regular_recovered_v1").is_none() {
                        let tx_reg = self.internal_tx.clone();
                        let client_reg = client.clone();
                        tokio::spawn(async move {
                            let ok = client_reg
                                .resync_app_state(
                                    [WAPatchName::Regular],
                                    AppStateResyncMode::Snapshot,
                                )
                                .await
                                .map(|r| r.synced.contains(&WAPatchName::Regular))
                                .unwrap_or(false);
                            tokio::time::sleep(std::time::Duration::from_millis(700)).await;
                            let _ = tx_reg.send(InternalEvent::RegularRecovered(ok));
                        });
                    }

                    // 7. Backfill received/sent stickers once, then emit local stickers & recent statuses and load communities/channels
                    if self.archive.get_meta("stickers_backfilled_v1").is_none() {
                        self.backfill_stickers_from_messages();
                        let _ = self.archive.set_meta("stickers_backfilled_v1", "1");
                    }
                    self.emit_stickers();
                    if self.archive.get_meta("animated_stickers_upgraded_v1").is_none() {
                        self.upgrade_existing_animated_stickers();
                        let _ = self.archive.set_meta("animated_stickers_upgraded_v1", "1");
                    }
                    self.emit_statuses();
                    self.fetch_communities();
                    self.fetch_channels();
                }
            }
            E::FavoriteStickerUpdate(update) => {
                let hash_key = short_hash(&update.filehash);
                let is_fav = update.action.is_favorite.unwrap_or(false);
                let meta_json = serde_json::to_string(&StoredStickerWaMeta::from_action(&update.action)).ok();
                if !is_fav {
                    let _ = self.archive.set_sticker_favorite(&hash_key, false);
                    if !update.from_full_sync {
                        self.emit_stickers();
                    }
                } else if let Some(client) = self.client.clone() {
                    let act = update.action.clone();
                    let filehash = update.filehash.clone();
                    let ts = update.timestamp.as_secs();
                    let stickers_dir = self.data_dir.join("stickers");
                    let webp_path = stickers_dir.join(format!("fav_{hash_key}.webp"));
                    let preview_base = stickers_dir.join(format!("fav_{hash_key}"));
                    let gif_path = preview_base.with_extension("gif");
                    let png_path = preview_base.with_extension("png");
                    let existing_preview = if gif_path.exists() {
                        Some(gif_path)
                    } else if png_path.exists() && (!webp_path.exists() || !is_animated_webp_file(&webp_path)) {
                        Some(png_path)
                    } else {
                        None
                    };
                    if let Some(prev) = existing_preview {
                        let _ = self.archive.upsert_sticker(
                            &hash_key,
                            &prev.to_string_lossy(),
                            Some(&webp_path.to_string_lossy()),
                            None,
                            true,
                            false,
                            false,
                            ts,
                        );
                        let _ = self.archive.set_sticker_wa_meta(
                            &hash_key,
                            Some(&filehash),
                            meta_json.as_deref(),
                        );
                        if !update.from_full_sync {
                            self.emit_stickers();
                        }
                    } else if webp_path.exists() {
                        let tx = self.internal_tx.clone();
                        let wp_c = webp_path.clone();
                        let pb_c = preview_base.clone();
                        let fh_c = filehash.clone();
                        let mj_c = meta_json.clone();
                        tokio::spawn(async move {
                            if let Ok(Ok(rendered)) = tokio::task::spawn_blocking(move || render_sticker_preview(&wp_c, &pb_c)).await {
                                let _ = tx.send(InternalEvent::StickerSynced {
                                    id: hash_key,
                                    png_path: rendered,
                                    webp_path: webp_path.to_string_lossy().into_owned(),
                                    is_favorite: true,
                                    is_recent: false,
                                    is_received: false,
                                    timestamp: ts,
                                    wa_filehash: Some(fh_c),
                                    wa_meta_json: mj_c,
                                });
                            }
                        });
                    } else if act.direct_path.is_some() && act.media_key.is_some() {
                        let tx = self.internal_tx.clone();
                        let fh_c = filehash.clone();
                        let mj_c = meta_json.clone();
                        tokio::spawn(async move {
                            let mut st = wa::message::StickerMessage::default();
                            st.direct_path = act.direct_path.clone();
                            st.url = act.url.clone();
                            st.media_key = act.media_key.clone();
                            st.file_enc_sha256 = act.file_enc_sha256.clone();
                            st.file_sha256 = decode_base64_std(&filehash);
                            st.mimetype = act.mimetype.clone().or_else(|| Some("image/webp".to_owned()));
                            st.width = act.width;
                            st.height = act.height;

                            if tokio::fs::create_dir_all(&stickers_dir).await.is_err() {
                                return;
                            }
                            let Ok(file) = std::fs::File::create(&webp_path) else {
                                return;
                            };
                            if client.download_to_writer(&st, file, Default::default()).await.is_err() {
                                let _ = std::fs::remove_file(&webp_path);
                                return;
                            }
                            let wp_c = webp_path.clone();
                            let pb_c = preview_base.clone();
                            if let Ok(Ok(rendered)) = tokio::task::spawn_blocking(move || render_sticker_preview(&wp_c, &pb_c)).await {
                                let _ = tx.send(InternalEvent::StickerSynced {
                                    id: hash_key,
                                    png_path: rendered,
                                    webp_path: webp_path.to_string_lossy().into_owned(),
                                    is_favorite: true,
                                    is_recent: false,
                                    is_received: false,
                                    timestamp: ts,
                                    wa_filehash: Some(fh_c),
                                    wa_meta_json: mj_c,
                                });
                            }
                        });
                    }
                }
            }
            E::RemoveRecentStickerUpdate(update) => {
                let hash_key = short_hash(&update.filehash);
                let _ = self.archive.unmark_recent_sticker(&hash_key);
                if !update.from_full_sync {
                    self.emit_stickers();
                }
            }
            E::StarUpdate(update) => {
                let chat_id = self.archive.canonical_chat_id(&update.chat_jid.to_non_ad_string());
                let starred = update.action.starred.unwrap_or(false);
                if let Ok(Some(updated)) =
                    self.archive
                        .set_star(&chat_id, &update.message_id, starred)
                {
                    emit(&OutgoingEvent::MessageUpdated { message: updated });
                    if !update.from_full_sync {
                        self.emit_starred();
                    }
                } else {
                    self.pending_stars
                        .insert((chat_id, update.message_id.clone()), starred);
                }
            }
            E::CallLogSync(update) => {
                let me_jids = self.me_jids();
                let creator = update.call_creator_jid.to_non_ad_string();
                if let Some(entry) = call_log_record_to_dto(
                    &self.archive,
                    &me_jids,
                    Some(&creator),
                    Some(&update.call_id),
                    Some(update.from_me),
                    Some(update.timestamp.as_secs()),
                    &update.record,
                ) {
                    let _ = self.archive.upsert_call(&entry);
                    if !update.from_full_sync {
                        self.emit_calls();
                    }
                }
            }
            E::CallLogHistory(hist) => {
                let me_jids = self.me_jids();
                let creator = hist.call_creator_jid.as_ref().map(|j| j.to_non_ad_string());
                if let Some(entry) = call_log_record_to_dto(
                    &self.archive,
                    &me_jids,
                    creator.as_deref(),
                    None,
                    hist.from_me,
                    hist.timestamp.map(|t| t.as_secs()),
                    &hist.record,
                ) {
                    let _ = self.archive.upsert_call(&entry);
                    self.emit_calls();
                }
            }
            E::ContactUpdate(update) => {
                let mut touched_jids = Vec::new();
                let main_jid = update.jid.to_non_ad_string();
                touched_jids.push(main_jid.clone());
                let mut merged_chat = false;

                if let (Some(lid), Some(pn)) = (&update.action.lid_jid, &update.action.pn_jid) {
                    let lid_norm = normalize_jid(lid, "lid");
                    let pn_norm = normalize_jid(pn, "s.whatsapp.net");
                    if self.archive.upsert_lid_pn(&lid_norm, &pn_norm).unwrap_or(false) {
                        merged_chat = true;
                    }
                    if !lid_norm.is_empty() {
                        touched_jids.push(lid_norm);
                    }
                    if !pn_norm.is_empty() {
                        touched_jids.push(pn_norm);
                    }
                }

                let name = update
                    .action
                    .full_name
                    .as_deref()
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                    .or_else(|| {
                        update
                            .action
                            .first_name
                            .as_deref()
                            .map(str::trim)
                            .filter(|s| !s.is_empty())
                    });

                let mut any_changed = false;
                if let Some(full_name) = name {
                    for jid in &touched_jids {
                        if let Ok(changed) = self.archive.upsert_contact_with_priority(jid, full_name, 3) {
                            if changed {
                                any_changed = true;
                            }
                        }
                    }
                }

                if merged_chat && !update.from_full_sync {
                    if let Some(open_cid) = self.open_chat_id.clone() {
                        self.open_chat_id = Some(self.archive.canonical_chat_id(&open_cid));
                    }
                    if let Some(fg_cid) = self.active_foreground_chat_id.clone() {
                        self.active_foreground_chat_id = Some(self.archive.canonical_chat_id(&fg_cid));
                    }
                    self.emit_chats();
                } else if any_changed && !update.from_full_sync {
                    for jid in touched_jids {
                        if let Ok(Some(chat)) = self.archive.get_chat(&jid) {
                            emit(&OutgoingEvent::ChatUpdated { chat });
                        }
                    }
                }
            }
            E::GroupUpdate(update) => {
                let chat_id = update.group_jid.to_non_ad_string();
                if let GroupNotificationAction::Subject { subject, .. } = &*update.action {
                    let clean = subject.trim();
                    if !clean.is_empty() {
                        let _ = self.archive.upsert_contact_with_priority(&chat_id, clean, 3);
                        if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                            emit(&OutgoingEvent::ChatUpdated { chat });
                        }
                    }
                }
            }
            E::Disconnected(d) => {
                self.is_connected = false;
                self.emit_status("disconnected", Some(d.reason.to_string()));
            }
            E::LoggedOut(info) => {
                let reason = match info.reason {
                    wa_events::ConnectFailureReason::AccountLocked => {
                        "Cuenta bloqueada por WhatsApp. Escanea un nuevo código QR cuando esté disponible.".to_owned()
                    }
                    _ => "Sesión cerrada desde el teléfono. Escanea el nuevo código QR.".to_owned(),
                };
                self.reset_session_and_relink(true, Some(reason)).await;
            }
            E::ConnectFailure(cf) => {
                self.is_connected = false;
                if matches!(
                    cf.reason,
                    wa_events::ConnectFailureReason::LoggedOut
                        | wa_events::ConnectFailureReason::UnknownLogout
                        | wa_events::ConnectFailureReason::AccountLocked
                ) {
                    self.reset_session_and_relink(
                        true,
                        Some("La sesión ya no es válida en WhatsApp. Escanea el nuevo código QR.".to_owned()),
                    )
                    .await;
                } else {
                    let msg = cf
                        .message
                        .clone()
                        .unwrap_or_else(|| format!("Error de conexión ({:?})", cf.reason));
                    self.emit_status("failed", Some(msg));
                }
            }
            E::StreamReplaced(_) => {
                self.is_connected = false;
                self.emit_status(
                    "disconnected",
                    Some("Sesión abierta en otra instancia de ZapWin.".to_owned()),
                );
            }
            E::ClientOutdated(_) => {
                self.is_connected = false;
                self.emit_status(
                    "failed",
                    Some("Versión de protocolo de WhatsApp caducada. Actualiza ZapWin.".to_owned()),
                );
            }
            E::TemporaryBan(ban) => {
                self.is_connected = false;
                self.emit_status(
                    "failed",
                    Some(format!(
                        "Cuenta restringida temporalmente por WhatsApp ({} s).",
                        ban.expire.as_secs()
                    )),
                );
            }
            E::Messages(batch) => {
                let is_burst = batch.messages.len() > 8;
                let now_ts = now_unix();
                let me_jids = self.me_jids();
                let me_name = self.me_name.clone();
                let data_dir = self.data_dir.clone();

                let mut events_to_emit: Vec<OutgoingEvent> = Vec::with_capacity(batch.messages.len());
                let mut touched_chats: Vec<String> = Vec::new();
                let mut touched_chats_seen: std::collections::HashSet<String> = std::collections::HashSet::new();
                let mut auto_downloads: Vec<(String, String)> = Vec::new();
                let mut avatar_fetches: Vec<String> = Vec::new();
                let mut poll_vote_decrypts: Vec<(String, String, Vec<u8>, Vec<u8>, Vec<u8>, String, String, String)> = Vec::new();
                let mut avatar_seen: std::collections::HashSet<String> = std::collections::HashSet::new();
                let mut status_downloads: Vec<(String, wa::message::ImageMessage)> = Vec::new();
                let mut open_chat_read_ids: Vec<(String, String, String)> = Vec::new();
                let mut need_fetch_channels = false;
                let mut merged_any_chat = false;
                let active_foreground_chat_id = self.active_foreground_chat_id.clone();
                let auto_download_enabled = self.auto_download;
                let keep_chats_archived = self.keep_chats_archived;
                let pending_read_self = &mut self.pending_read_self;
                let pending_stars = &mut self.pending_stars;

                let _ = self.archive.with_transaction(|archive| {
                    for inbound in batch.messages.iter() {
                        let info = &inbound.info;
                        let raw_chat_id = info.source.chat.to_non_ad_string();
                        let sender = info.source.sender.to_non_ad_string();
                        let from_me = info.source.is_from_me;

                        if let Some(alt) = &info.source.sender_alt {
                            let alt_str = alt.to_non_ad_string();
                            if sender.ends_with("@lid") && alt_str.ends_with("@s.whatsapp.net") {
                                if archive.upsert_lid_pn(&sender, &alt_str).unwrap_or(false) {
                                    merged_any_chat = true;
                                }
                            } else if alt_str.ends_with("@lid") && sender.ends_with("@s.whatsapp.net") {
                                if archive.upsert_lid_pn(&alt_str, &sender).unwrap_or(false) {
                                    merged_any_chat = true;
                                }
                            }
                        }
                        if let Some(alt) = &info.source.recipient_alt {
                            let alt_str = alt.to_non_ad_string();
                            if raw_chat_id.ends_with("@lid") && alt_str.ends_with("@s.whatsapp.net") {
                                if archive.upsert_lid_pn(&raw_chat_id, &alt_str).unwrap_or(false) {
                                    merged_any_chat = true;
                                }
                            } else if alt_str.ends_with("@lid") && raw_chat_id.ends_with("@s.whatsapp.net") {
                                if archive.upsert_lid_pn(&alt_str, &raw_chat_id).unwrap_or(false) {
                                    merged_any_chat = true;
                                }
                            }
                        }
                        let chat_id = archive.canonical_chat_id(&raw_chat_id);

                        if !info.push_name.is_empty() && !from_me {
                            let _ = archive.upsert_contact_with_priority(&sender, &info.push_name, 1);
                        }

                        let base = inbound.message.get_base_message();
                        if let Some(rx) = base.reaction_message.as_option() {
                            if let Some(target_id) = rx
                                .key
                                .as_option()
                                .and_then(|k| k.id.as_deref())
                                .map(str::to_owned)
                            {
                                let emoji = rx.text.clone().unwrap_or_default();
                                if let Ok(Some(updated)) =
                                    archive.set_reaction(&chat_id, &target_id, &sender, from_me, &emoji)
                                {
                                    events_to_emit.push(OutgoingEvent::MessageUpdated { message: updated });
                                }
                            }
                            continue;
                        }

                        if let Some(pu) = base.poll_update_message.as_option() {
                            if let (Some(target_id), Some(vote)) = (
                                pu.poll_creation_message_key
                                    .as_option()
                                    .and_then(|k| k.id.as_deref())
                                    .map(str::to_owned),
                                pu.vote.as_option(),
                            ) {
                                if let (Some(enc_payload), Some(enc_iv)) =
                                    (vote.enc_payload.clone(), vote.enc_iv.clone())
                                {
                                    if let Some((secret, creator)) =
                                        archive.get_poll_secret_and_sender(&chat_id, &target_id)
                                    {
                                        let voter_key = if from_me {
                                            "me".to_owned()
                                        } else {
                                            archive.canonical_chat_id(&sender)
                                        };
                                        poll_vote_decrypts.push((
                                            chat_id.clone(),
                                            target_id,
                                            enc_payload,
                                            enc_iv,
                                            secret,
                                            creator,
                                            sender.clone(),
                                            voter_key,
                                        ));
                                    }
                                }
                            }
                            continue;
                        }

                        // Handle remote Delete-for-Everyone (REVOKE) and Message Edits (MESSAGE_EDIT)
                        let proto_msg = base.protocol_message.as_option().or_else(|| {
                            inbound
                                .message
                                .edited_message
                                .as_option()
                                .and_then(|f| f.message.as_option())
                                .and_then(|m| m.protocol_message.as_option())
                        });
                        if let Some(pm) = proto_msg {
                            if matches!(
                                pm.r#type,
                                Some(wa::message::protocol_message::Type::EPHEMERAL_SETTING)
                                    | Some(wa::message::protocol_message::Type::EPHEMERAL_SYNC_RESPONSE)
                            ) {
                                let secs = pm.ephemeral_expiration.unwrap_or(0);
                                if let Ok(Some(chat)) = archive.set_disappearing(&chat_id, secs) {
                                    events_to_emit.push(OutgoingEvent::ChatUpdated { chat });
                                }
                                continue;
                            }
                            if let Some(target_id) = pm
                                .key
                                .as_option()
                                .and_then(|k| k.id.as_deref())
                                .map(str::to_owned)
                            {
                                match pm.r#type {
                                    Some(wa::message::protocol_message::Type::REVOKE) => {
                                        if let Ok(Some(updated)) =
                                            archive.mark_message_deleted(&chat_id, &target_id)
                                        {
                                            let cid = updated.chat_id.clone();
                                            events_to_emit.push(OutgoingEvent::MessageUpdated { message: updated });
                                            if touched_chats_seen.insert(cid.clone()) {
                                                touched_chats.push(cid);
                                            }
                                        }
                                        continue;
                                    }
                                    Some(wa::message::protocol_message::Type::MESSAGE_EDIT) => {
                                        if let Some(edited_inner) = pm.edited_message.as_option() {
                                            if let Some(edited_ext) = extract_message(edited_inner) {
                                                let mentions = extract_mentioned_jids(edited_inner);
                                                let resolved = archive.resolve_mentions_in_text(
                                                    &edited_ext.text,
                                                    &mentions,
                                                    &me_jids,
                                                );
                                                if let Ok(Some(updated)) =
                                                    archive.edit_message(&chat_id, &target_id, &resolved)
                                                {
                                                    let cid = updated.chat_id.clone();
                                                    events_to_emit.push(OutgoingEvent::MessageUpdated { message: updated });
                                                    if touched_chats_seen.insert(cid.clone()) {
                                                        touched_chats.push(cid);
                                                    }
                                                }
                                            }
                                        }
                                        continue;
                                    }
                                    _ => {}
                                }
                            }
                        }

                        if let Some(pin_msg) = unwrap_message_layers(&inbound.message).pin_in_chat_message.as_option() {
                            let target_id = pin_msg
                                .key
                                .as_option()
                                .and_then(|k| k.id.clone())
                                .unwrap_or_default();
                            if pin_msg.r#type == Some(wa::message::pin_in_chat_message::Type::PIN_FOR_ALL)
                                && !target_id.is_empty()
                            {
                                let target = archive.get_message(&chat_id, &target_id).ok().flatten();
                                let sender_name = target
                                    .as_ref()
                                    .map(|m| if m.from_me { "Tú".to_owned() } else { m.sender_name.clone() })
                                    .unwrap_or_else(|| "Mensaje".to_owned());
                                let preview = target
                                    .as_ref()
                                    .map(|m| {
                                        let t = m.text.trim();
                                        if !t.is_empty() {
                                            t.chars().take(120).collect::<String>()
                                        } else if let Some(ref mt) = m.media_mime {
                                            format!("[{mt}]")
                                        } else {
                                            "Mensaje fijado".to_owned()
                                        }
                                    })
                                    .unwrap_or_else(|| "Mensaje fijado".to_owned());
                                let _ = archive.set_pinned_message(&chat_id, &target_id, &preview, &sender_name, 0);
                                events_to_emit.push(OutgoingEvent::PinnedMessageUpdated {
                                    chat_id: chat_id.clone(),
                                    message_id: Some(target_id),
                                    preview: Some(preview),
                                    sender_name: Some(sender_name),
                                });
                            } else {
                                let _ = archive.clear_pinned_message(&chat_id);
                                events_to_emit.push(OutgoingEvent::PinnedMessageUpdated {
                                    chat_id: chat_id.clone(),
                                    message_id: None,
                                    preview: None,
                                    sender_name: None,
                                });
                            }
                            continue;
                        }

                        if let Some((parent_id, is_hd_upgrade)) =
                            extract_dual_upload_parent_id(&inbound.message)
                        {
                            if is_hd_upgrade && !parent_id.is_empty() {
                                let inner = unwrap_message_layers(&inbound.message);
                                let hd_size = inner
                                    .image_message
                                    .as_option()
                                    .and_then(|m| m.file_length)
                                    .or_else(|| inner.video_message.as_option().and_then(|m| m.file_length));
                                let is_hd_img = inner.image_message.is_set();
                                let clean_raw = inner.encode_to_vec();
                                if let Ok(Some(upgraded)) = archive.upgrade_dual_upload_media(
                                    &chat_id,
                                    &parent_id,
                                    &clean_raw,
                                    hd_size,
                                    None,
                                ) {
                                    let cid = upgraded.chat_id.clone();
                                    let pid = upgraded.id.clone();
                                    events_to_emit.push(OutgoingEvent::MessageUpdated { message: upgraded });
                                    if auto_download_enabled
                                        && is_hd_img
                                        && hd_size.unwrap_or(0) <= AUTO_DOWNLOAD_LIMIT_BYTES
                                    {
                                        auto_downloads.push((cid, pid));
                                    }
                                }
                            }
                            continue;
                        }

                        let Some(ext) = extract_message(&inbound.message) else {
                            continue;
                        };

                        let sender_name = if from_me {
                            me_name.clone().unwrap_or_else(|| "Tú".to_owned())
                        } else if chat_id.ends_with("@g.us") {
                            let mut tmp_cache = HashMap::new();
                            archive.format_group_sender_name(&sender, &info.push_name, &mut tmp_cache)
                        } else if let Some(saved) = archive.contact_name(&sender) {
                            saved
                        } else if !info.push_name.is_empty() {
                            info.push_name.to_string()
                        } else if let Some(phone) = archive.resolve_phone_for_jid(&sender) {
                            archive::format_phone_pretty(&phone)
                        } else {
                            pretty_jid(&sender)
                        };

                        let msg_id = info.id.to_string();

                        // Route Channels (@newsletter) to the dedicated Channels view, never Chats
                        if chat_id.ends_with("@newsletter") {
                            need_fetch_channels = true;
                            continue;
                        }
                        if chat_id.ends_with("@broadcast") && chat_id != "status@broadcast" {
                            continue;
                        }

                        // Route WhatsApp Status / Stories (status@broadcast / status stanzas) into dedicated statuses table
                        if info.is_status_stanza || chat_id == "status@broadcast" {
                            let canonical_sender = if from_me {
                                "me".to_owned()
                            } else {
                                archive.canonical_chat_id(&sender)
                            };
                            let resolved_status_name = if from_me {
                                "Mi estado".to_owned()
                            } else {
                                archive
                                    .contact_name(&canonical_sender)
                                    .or_else(|| archive.contact_name(&sender))
                                    .unwrap_or_else(|| sender_name.clone())
                            };
                            let inline_thumb = save_status_inline_thumbnail(
                                &inbound.message,
                                &data_dir,
                                &msg_id,
                            );
                            let status_dto = StatusUpdateDto {
                                id: msg_id.clone(),
                                sender_jid: canonical_sender.clone(),
                                sender_name: resolved_status_name,
                                from_me,
                                timestamp: info.timestamp.as_secs(),
                                kind: ext.kind.clone(),
                                text: ext.text.clone(),
                                media_path: inline_thumb,
                                media_mime: ext.media_mime.clone(),
                                background_argb: ext.background_argb,
                                is_viewed: from_me,
                            };
                            let _ = archive.upsert_status(&status_dto);
                            events_to_emit.push(OutgoingEvent::StatusAdded { status: status_dto });

                            if ext.kind == "image" && ext.media_size.unwrap_or(0) <= 8 * 1024 * 1024 {
                                if let Some(img) = unwrap_message_layers(&inbound.message).image_message.as_option() {
                                    status_downloads.push((msg_id, img.clone()));
                                }
                            }
                            continue;
                        }

                        let is_view_once = inbound.message.is_view_once();
                        let mask_view_once = is_view_once && !from_me;
                        let should_auto_dl = !mask_view_once
                            && ext.has_downloadable_media
                            && matches!(ext.kind.as_str(), "image" | "voice" | "sticker" | "gif")
                            && ext.media_size.unwrap_or(0) <= AUTO_DOWNLOAD_LIMIT_BYTES;

                        let raw = if !mask_view_once {
                            Some(inbound.message.encode_to_vec())
                        } else {
                            None
                        };

                        if let Some(in_exp) = extract_any_context_info(&inbound.message)
                            .and_then(|c| c.expiration)
                            .filter(|&e| e > 0)
                        {
                            if archive.get_chat_disappearing_secs(&chat_id) == 0 {
                                let _ = archive.set_disappearing(&chat_id, in_exp);
                            }
                        }

                        if chat_id.ends_with("@g.us") && !from_me && avatar_seen.insert(sender.clone()) {
                            avatar_fetches.push(sender.clone());
                        }

                        let mut quoted = ext.quoted;
                        if let Some(q) = quoted.as_mut() {
                            q.sender_name = archive.resolve_quoted_sender(
                                &chat_id,
                                &q.id,
                                &q.sender_name,
                                &me_jids,
                            );
                            if let Some(qm) = extract_any_context_info(&inbound.message)
                                .and_then(|c| c.quoted_message.as_option())
                            {
                                let _ = save_inline_jpeg_thumbnail(qm, &data_dir, &chat_id, &q.id);
                            }
                        }
                        let mentioned_jids = extract_mentioned_jids(&inbound.message);
                        let resolved_text = if mask_view_once {
                            "Mensaje de visualización única · Ábrelo en tu teléfono".to_owned()
                        } else {
                            archive.resolve_mentions_in_text(&ext.text, &mentioned_jids, &me_jids)
                        };

                        let (link_title, link_description, link_url, link_thumb_path) = if mask_view_once {
                            (None, None, None, None)
                        } else {
                            extract_link_preview(&inbound.message, &data_dir, &chat_id, &msg_id)
                        };
                        let loc_thumb = if !mask_view_once && ext.kind == "location" {
                            save_location_jpeg_thumbnail(&inbound.message, &data_dir, &chat_id, &msg_id)
                        } else {
                            None
                        };

                        let msg_ts = info.timestamp.as_secs();
                        let poll_dto = if mask_view_once { None } else { ext.poll.as_ref().map(|(p, _)| p.to_dto()) };
                        let dto = MessageDto {
                            id: msg_id.clone(),
                            chat_id: chat_id.clone(),
                            sender,
                            sender_name,
                            from_me,
                            timestamp: msg_ts,
                            text: resolved_text,
                            kind: if mask_view_once { "text".to_owned() } else { ext.kind },
                            status: if from_me { "sent" } else { "received" }.to_owned(),
                            quoted,
                            reactions: Vec::new(),
                            media_path: loc_thumb,
                            media_mime: if mask_view_once { None } else { ext.media_mime },
                            media_filename: if mask_view_once { None } else { ext.media_filename },
                            media_size: if mask_view_once { None } else { ext.media_size },
                            media_duration_secs: if mask_view_once { None } else { ext.media_duration_secs },
                            is_edited: false,
                            is_starred: pending_stars
                                .remove(&(chat_id.clone(), msg_id.clone()))
                                .unwrap_or(false),
                            has_downloadable_media: !mask_view_once && ext.has_downloadable_media,
                            poll: poll_dto,
                            latitude: if mask_view_once { None } else { ext.latitude },
                            longitude: if mask_view_once { None } else { ext.longitude },
                            location_name: if mask_view_once { None } else { ext.location_name },
                            location_address: if mask_view_once { None } else { ext.location_address },
                            is_deleted: false,
                            link_title,
                            link_description,
                            link_url,
                            link_thumb_path,
                            is_view_once,
                            sticker_audio_path: None,
                        };

                        let poll_ref = if mask_view_once { None } else { ext.poll.as_ref().map(|(p, s)| (p, s.as_deref())) };
                        let is_viewing_foreground = active_foreground_chat_id
                            .as_deref()
                            .is_some_and(|open| open == chat_id || archive.related_chat_ids(open).iter().any(|a| a == &chat_id));
                        let mut dto = dto;
                        let _ = archive.upsert_message(&dto, raw.as_deref(), poll_ref, !from_me && !is_viewing_foreground);
                        if from_me {
                            if let Ok(Some(stored)) = archive.get_message(&chat_id, &msg_id) {
                                dto.status = stored.status;
                            }
                        }
                        if !from_me && is_viewing_foreground {
                            let _ = archive.mark_read_through(&chat_id, msg_ts);
                            open_chat_read_ids.push((chat_id.clone(), dto.sender.clone(), msg_id.clone()));
                        } else if !from_me && pending_read_self.remove(&(chat_id.clone(), msg_id.clone())) {
                            let _ = archive.mark_read_to(&chat_id, &msg_id);
                        }
                        let chat_snapshot = archive.get_chat(&chat_id).ok().flatten();
                        let is_muted = chat_snapshot.as_ref().is_some_and(|c| c.is_muted);
                        let is_archived = chat_snapshot.as_ref().is_some_and(|c| c.is_archived);
                        let is_fresh = !is_burst && now_ts.saturating_sub(msg_ts) <= 300;
                        let unarchived_now = !from_me && is_fresh && !keep_chats_archived && is_archived;
                        if unarchived_now {
                            let _ = archive.set_archived(&chat_id, false);
                        }
                        let is_still_archived = is_archived && !unarchived_now;
                        if !from_me && is_fresh {
                            events_to_emit.push(OutgoingEvent::Typing {
                                chat_id: chat_id.clone(),
                                sender: dto.sender.clone(),
                                sender_name: None,
                                activity: "paused".to_owned(),
                            });
                        }
                        let should_notify = !from_me && !is_muted && !is_still_archived && is_fresh && !is_viewing_foreground;
                        let preview_path = if should_notify && !mask_view_once {
                            save_inline_jpeg_thumbnail(&inbound.message, &data_dir, &chat_id, &msg_id)
                        } else {
                            None
                        };
                        events_to_emit.push(OutgoingEvent::MessageAdded {
                            message: dto,
                            notify: should_notify,
                            preview_path,
                        });
                        if touched_chats_seen.insert(chat_id.clone()) {
                            touched_chats.push(chat_id.clone());
                        }
                        if auto_download_enabled && should_auto_dl && (!is_burst || auto_downloads.len() < 4) {
                            auto_downloads.push((chat_id, msg_id));
                        }
                    }
                    Ok(())
                });

                if merged_any_chat {
                    if let Some(open_cid) = self.open_chat_id.clone() {
                        self.open_chat_id = Some(self.archive.canonical_chat_id(&open_cid));
                    }
                    if let Some(fg_cid) = self.active_foreground_chat_id.clone() {
                        self.active_foreground_chat_id = Some(self.archive.canonical_chat_id(&fg_cid));
                    }
                }

                for ev in events_to_emit {
                    emit(&ev);
                }

                if !poll_vote_decrypts.is_empty() {
                    if let Some(client) = self.client.clone() {
                        let tx_poll = self.internal_tx.clone();
                        for (cid, target_id, enc_payload, enc_iv, secret, creator, voter_raw, voter_key) in
                            poll_vote_decrypts
                        {
                            let creator_cands = collect_jid_candidates(
                                &self.archive,
                                self.me_jid.as_deref(),
                                self.me_lid.as_deref(),
                                &creator,
                            );
                            let voter_cands = collect_jid_candidates(
                                &self.archive,
                                self.me_jid.as_deref(),
                                self.me_lid.as_deref(),
                                &voter_raw,
                            );
                            if !creator_cands.is_empty() && !voter_cands.is_empty() {
                                let client_c = client.clone();
                                let tx_c = tx_poll.clone();
                                tokio::spawn(async move {
                                    for creator_jid in &creator_cands {
                                        for voter_jid in &voter_cands {
                                            let ct = whatsapp_rust::PollVoteCiphertext {
                                                enc_payload: &enc_payload,
                                                enc_iv: &enc_iv,
                                            };
                                            if let Ok(hashes) = client_c
                                                .polls()
                                                .decrypt_vote_raw(ct, &secret, &target_id, creator_jid, voter_jid)
                                                .await
                                            {
                                                let _ = tx_c.send(InternalEvent::PollVoteDecrypted {
                                                    chat_id: cid,
                                                    message_id: target_id,
                                                    voter_key,
                                                    option_hashes: hashes,
                                                });
                                                return;
                                            }
                                        }
                                    }
                                });
                            }
                        }
                    }
                }

                if merged_any_chat || touched_chats.len() > 8 {
                    self.emit_chats();
                } else {
                    for cid in touched_chats {
                        if let Ok(Some(chat)) = self.archive.get_chat(&cid) {
                            emit(&OutgoingEvent::ChatUpdated { chat });
                        }
                    }
                }

                if !open_chat_read_ids.is_empty() {
                    if let Some(client) = self.client.clone() {
                        let send_receipts = self.send_read_receipts;
                        tokio::spawn(async move {
                            let mut by_chat_sender: HashMap<(String, String), Vec<String>> = HashMap::new();
                            let mut chats_seen: std::collections::HashSet<String> = std::collections::HashSet::new();
                            for (cid, sender, mid) in open_chat_read_ids {
                                chats_seen.insert(cid.clone());
                                by_chat_sender.entry((cid, sender)).or_default().push(mid);
                            }
                            for ((cid, sender), ids) in by_chat_sender {
                                if let Ok(jid) = cid.parse::<Jid>() {
                                    if send_receipts || jid.is_group() {
                                        let id_refs: Vec<&str> = ids.iter().map(String::as_str).collect();
                                        let sender_jid = if jid.is_group() {
                                            sender.parse::<Jid>().ok()
                                        } else {
                                            None
                                        };
                                        let _ = client.mark_as_read(&jid, sender_jid.as_ref(), &id_refs).await;
                                    }
                                }
                            }
                            for cid in chats_seen {
                                if let Ok(jid) = cid.parse::<Jid>() {
                                    let _ = client.chat_actions().mark_chat_as_read(&jid, true, None).await;
                                }
                            }
                        });
                    }
                }

                if need_fetch_channels {
                    self.fetch_channels();
                }

                for sender_jid in avatar_fetches {
                    self.start_avatar_fetch(sender_jid);
                }
                for (cid, mid) in auto_downloads {
                    self.start_media_download_silent(cid, mid);
                }
                if !status_downloads.is_empty() {
                    if let Some(client) = self.client.clone() {
                        let status_dir = self.data_dir.join("statuses");
                        let tx = self.internal_tx.clone();
                        let sem = self.media_dl_sem.clone();
                        for (msg_id, img) in status_downloads {
                            let client_c = client.clone();
                            let status_dir_c = status_dir.clone();
                            let tx_c = tx.clone();
                            let sem_c = sem.clone();
                            let clean_id: String = msg_id
                                .chars()
                                .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
                                .collect();
                            let target = status_dir_c.join(format!("{clean_id}.jpg"));
                            tokio::spawn(async move {
                                let _permit = sem_c.acquire_owned().await.ok();
                                if tokio::fs::create_dir_all(&status_dir_c).await.is_ok() {
                                    if let Ok(file) = std::fs::File::create(&target) {
                                        if client_c.download_to_writer(&img, file, Default::default()).await.is_ok() {
                                            let _ = tx_c.send(InternalEvent::StatusMediaDownloaded {
                                                status_id: msg_id,
                                                path: target.to_string_lossy().into_owned(),
                                            });
                                        }
                                    }
                                }
                            });
                        }
                    }
                }
            }
            E::UndecryptableMessage(u) => {
                if u.is_unavailable && u.unavailable_type == wa_events::UnavailableType::ViewOnce {
                    let info = &u.info;
                    let raw_chat_id = info.source.chat.to_non_ad_string();
                    if raw_chat_id.ends_with("@broadcast") || raw_chat_id.ends_with("@newsletter") {
                        return;
                    }
                    let sender = info.source.sender.to_non_ad_string();
                    let from_me = info.source.is_from_me;

                    if let Some(alt) = &info.source.sender_alt {
                        let alt_str = alt.to_non_ad_string();
                        if sender.ends_with("@lid") && alt_str.ends_with("@s.whatsapp.net") {
                            let _ = self.archive.upsert_lid_pn(&sender, &alt_str);
                        } else if alt_str.ends_with("@lid") && sender.ends_with("@s.whatsapp.net") {
                            let _ = self.archive.upsert_lid_pn(&alt_str, &sender);
                        }
                    }
                    if let Some(alt) = &info.source.recipient_alt {
                        let alt_str = alt.to_non_ad_string();
                        if raw_chat_id.ends_with("@lid") && alt_str.ends_with("@s.whatsapp.net") {
                            let _ = self.archive.upsert_lid_pn(&raw_chat_id, &alt_str);
                        } else if alt_str.ends_with("@lid") && raw_chat_id.ends_with("@s.whatsapp.net") {
                            let _ = self.archive.upsert_lid_pn(&alt_str, &raw_chat_id);
                        }
                    }
                    let chat_id = self.archive.canonical_chat_id(&raw_chat_id);

                    if !info.push_name.is_empty() && !from_me {
                        let _ = self.archive.upsert_contact_with_priority(&sender, &info.push_name, 1);
                    }

                    let sender_name = if from_me {
                        self.me_name.clone().unwrap_or_else(|| "Tú".to_owned())
                    } else if chat_id.ends_with("@g.us") {
                        let mut tmp_cache = HashMap::new();
                        self.archive.format_group_sender_name(&sender, &info.push_name, &mut tmp_cache)
                    } else if let Some(saved) = self.archive.contact_name(&sender) {
                        saved
                    } else if !info.push_name.is_empty() {
                        info.push_name.to_string()
                    } else if let Some(phone) = self.archive.resolve_phone_for_jid(&sender) {
                        archive::format_phone_pretty(&phone)
                    } else {
                        pretty_jid(&sender)
                    };

                    let _ = self.archive.ensure_chat(
                        &chat_id,
                        if info.source.is_group {
                            None
                        } else if !from_me {
                            Some(&sender_name)
                        } else {
                            None
                        },
                        info.source.is_group,
                        info.timestamp.as_secs(),
                    );

                    let msg_id = info.id.to_string();
                    let dto = MessageDto {
                        id: msg_id,
                        chat_id: chat_id.clone(),
                        sender,
                        sender_name,
                        from_me,
                        timestamp: info.timestamp.as_secs(),
                        text: "Mensaje de visualización única · Ábrelo en tu teléfono".to_owned(),
                        kind: "text".to_owned(),
                        status: if from_me { "sent" } else { "received" }.to_owned(),
                        quoted: None,
                        reactions: Vec::new(),
                        media_path: None,
                        media_mime: None,
                        media_filename: None,
                        media_size: None,
                        media_duration_secs: None,
                        is_edited: false,
                        is_starred: false,
                        has_downloadable_media: false,
                        poll: None,
                        latitude: None,
                        longitude: None,
                        location_name: None,
                        location_address: None,
                        is_deleted: false,
                            link_title: None,
                        link_description: None,
                        link_url: None,
                        link_thumb_path: None,
                        is_view_once: true,
                        sticker_audio_path: None,
                    };

                    let _ = self.archive.upsert_message(&dto, None, None, !from_me);
                    let chat_opt = self.archive.get_chat(&chat_id).ok().flatten();
                    let is_muted = chat_opt.as_ref().is_some_and(|c| c.is_muted);
                    let is_archived = chat_opt.as_ref().is_some_and(|c| c.is_archived);
                    let should_notify = !from_me && !is_muted && !is_archived;
                    emit(&OutgoingEvent::MessageAdded {
                        message: dto,
                        notify: should_notify,
                        preview_path: None,
                    });
                    if let Some(chat) = chat_opt {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
            }
            E::MarkChatAsReadUpdate(update) => {
                let raw_chat_id = update.jid.to_non_ad_string();
                let chat_id = self.archive.canonical_chat_id(&raw_chat_id);
                let _ = self
                    .archive
                    .ensure_chat(&chat_id, None, chat_id.ends_with("@g.us"), 0);
                let updated = if update.action.read.unwrap_or(true) {
                    let through = update
                        .action
                        .message_range
                        .as_option()
                        .and_then(|r| r.last_message_timestamp);
                    if let Some(ts) = through {
                        self.archive.mark_read_through(&chat_id, ts).ok().flatten()
                    } else {
                        self.archive.mark_read(&chat_id).ok().flatten()
                    }
                } else {
                    self.archive.mark_unread(&chat_id).ok().flatten()
                };
                if let Some(chat) = updated {
                    emit(&OutgoingEvent::ChatUpdated { chat });
                }
            }
            E::Receipt(receipt) => {
                let is_self_read = matches!(
                    receipt.r#type,
                    ReceiptType::ReadSelf | ReceiptType::PlayedSelf
                );
                let status = match receipt.r#type {
                    ReceiptType::Read | ReceiptType::ReadSelf | ReceiptType::Played | ReceiptType::PlayedSelf => "read",
                    ReceiptType::Delivered => "delivered",
                    _ => return,
                };
                let raw_chat_id = receipt.source.chat.to_non_ad_string();
                let sender_jid = receipt.source.sender.to_non_ad_string();
                if let Some(alt) = &receipt.source.sender_alt {
                    let alt_str = alt.to_non_ad_string();
                    if sender_jid.ends_with("@lid") && alt_str.ends_with("@s.whatsapp.net") {
                        let _ = self.archive.upsert_lid_pn(&sender_jid, &alt_str);
                    } else if alt_str.ends_with("@lid") && sender_jid.ends_with("@s.whatsapp.net") {
                        let _ = self.archive.upsert_lid_pn(&alt_str, &sender_jid);
                    }
                }
                if let Some(alt) = &receipt.source.recipient_alt {
                    let alt_str = alt.to_non_ad_string();
                    if raw_chat_id.ends_with("@lid") && alt_str.ends_with("@s.whatsapp.net") {
                        let _ = self.archive.upsert_lid_pn(&raw_chat_id, &alt_str);
                    } else if alt_str.ends_with("@lid") && raw_chat_id.ends_with("@s.whatsapp.net") {
                        let _ = self.archive.upsert_lid_pn(&alt_str, &raw_chat_id);
                    }
                }
                let chat_id = self.archive.canonical_chat_id(&raw_chat_id);
                let r_ts = receipt.timestamp.as_secs();
                let me_jids = self.me_jids();
                let record_user = matches!(
                    receipt.r#type,
                    ReceiptType::Delivered | ReceiptType::Read | ReceiptType::Played
                ) && !sender_jid.is_empty()
                    && !me_jids.iter().any(|m| m == &sender_jid);
                let is_group_chat = chat_id.ends_with("@g.us");
                let group_member_count = if is_group_chat {
                    self.archive.get_group_member_count(&chat_id)
                } else {
                    None
                };
                let mut touched_chat: Option<String> = None;
                for msg_id in &receipt.message_ids {
                    if is_self_read {
                        match self.archive.mark_read_to(&chat_id, msg_id) {
                            Ok(Some(chat)) => {
                                touched_chat = Some(chat.id);
                            }
                            _ => {
                                self.pending_read_self.insert((chat_id.clone(), msg_id.to_string()));
                            }
                        }
                        continue;
                    }
                    if record_user {
                        let (d_ts, rd_ts, pl_ts) = match receipt.r#type {
                            ReceiptType::Delivered => (Some(r_ts), None, None),
                            ReceiptType::Read => (None, Some(r_ts), None),
                            ReceiptType::Played => (None, Some(r_ts), Some(r_ts)),
                            _ => (None, None, None),
                        };
                        let _ = self.archive.upsert_message_receipt(
                            &chat_id,
                            msg_id,
                            &sender_jid,
                            d_ts,
                            rd_ts,
                            pl_ts,
                        );
                    }
                    // In groups, only show blue double-ticks ("read") once EVERY other member has read the message.
                    let effective_status = if is_group_chat && status == "read" {
                        if let Some(total_members) = group_member_count.filter(|&n| n >= 2) {
                            let (total_r, read_r) = self
                                .archive
                                .count_message_receipt_totals(&chat_id, msg_id, &me_jids);
                            let expected_others = ((total_members - 1) as usize).max(total_r);
                            if read_r >= expected_others {
                                "read"
                            } else {
                                "delivered"
                            }
                        } else {
                            "delivered"
                        }
                    } else {
                        status
                    };
                    if let Ok(Some(updated)) =
                        self.archive.promote_message_status(&chat_id, msg_id, effective_status)
                    {
                        touched_chat = Some(updated.chat_id.clone());
                        emit(&OutgoingEvent::MessageUpdated { message: updated });
                    }
                }
                if is_self_read && touched_chat.is_none() {
                    if let Ok(Some(chat)) = self.archive.mark_read_through(&chat_id, r_ts) {
                        touched_chat = Some(chat.id);
                    }
                }
                if let Some(cid) = touched_chat {
                    if let Ok(Some(chat)) = self.archive.get_chat(&cid) {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
            }
            E::ChatPresence(p) => {
                let raw_chat = p.source.chat.to_non_ad_string();
                let chat_id = self.archive.resolve_existing_chat_id(&raw_chat);
                let raw_sender = p.source.sender.to_non_ad_string();
                let sender = self.archive.canonical_chat_id(&raw_sender);
                let activity = match p.state {
                    ChatActivity::Typing => "typing",
                    ChatActivity::RecordingAudio => "recording",
                    _ => "paused",
                };
                let is_group = chat_id.ends_with("@g.us");
                let sender_name = if activity == "paused" {
                    None
                } else if is_group {
                    let mut tmp_cache = HashMap::new();
                    Some(self.archive.format_group_sender_name(&sender, "", &mut tmp_cache))
                } else {
                    self.archive.contact_name(&sender)
                };
                if is_group && activity != "paused" && !sender.is_empty() {
                    self.start_avatar_fetch(sender.clone());
                }
                emit(&OutgoingEvent::Typing {
                    chat_id,
                    sender,
                    sender_name,
                    activity: activity.to_owned(),
                });
            }
            E::Presence(p) => {
                let raw_chat = p.from.to_non_ad_string();
                let chat_id = self.archive.resolve_existing_chat_id(&raw_chat);
                emit(&OutgoingEvent::Presence {
                    chat_id,
                    online: p.status == PresenceStatus::Available,
                    last_seen: p.last_seen.map(|dt| dt.as_secs()),
                });
            }
            E::PinUpdate(u) => {
                let chat_id = self.archive.canonical_chat_id(&u.jid.to_non_ad_string());
                let pinned = u.action.pinned.unwrap_or(false);
                if let Ok(Some(chat)) = self.archive.set_pinned(&chat_id, pinned) {
                    if !u.from_full_sync {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
            }
            E::ArchiveUpdate(u) => {
                let chat_id = self.archive.canonical_chat_id(&u.jid.to_non_ad_string());
                if chat_id.ends_with("@newsletter") || chat_id.ends_with("@broadcast") {
                    return;
                }
                let archived = u.action.archived.unwrap_or(false);
                if archived && self.archive.get_chat(&self.archive.resolve_existing_chat_id(&chat_id)).ok().flatten().is_none() {
                    let is_group = chat_id.ends_with("@g.us");
                    let _ = self.archive.ensure_chat(&chat_id, None, is_group, u.timestamp.as_secs());
                }
                if let Ok(Some(chat)) = self.archive.set_archived(&chat_id, archived) {
                    if !u.from_full_sync {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
            }
            E::MuteUpdate(u) => {
                let chat_id = self.archive.canonical_chat_id(&u.jid.to_non_ad_string());
                let muted = is_mute_action_active(u.action.muted, u.action.mute_end_timestamp);
                if let Ok(Some(chat)) = self.archive.set_muted(&chat_id, muted) {
                    if !u.from_full_sync {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
            }
            E::FavoritesUpdate(u) => {
                let ids: Vec<String> = u
                    .action
                    .favorites
                    .iter()
                    .filter_map(|f| f.id.clone())
                    .collect();
                let _ = self.archive.apply_phone_favorites(&ids);
                if !u.from_full_sync {
                    self.emit_chats();
                }
            }
            E::DeleteMessageForMeUpdate(u) => {
                let chat_id = self.archive.canonical_chat_id(&u.chat_jid.to_non_ad_string());
                if self.archive.delete_message(&chat_id, &u.message_id).unwrap_or(false) && !u.from_full_sync {
                    emit(&OutgoingEvent::MessageDeleted {
                        chat_id: chat_id.clone(),
                        message_id: u.message_id.clone(),
                    });
                    if let Ok(Some(chat)) = self.archive.get_chat(&chat_id) {
                        emit(&OutgoingEvent::ChatUpdated { chat });
                    }
                }
            }
            E::DeleteChatUpdate(u) => {
                let raw_chat_id = u.jid.to_non_ad_string();
                let chat_id = self.archive.canonical_chat_id(&raw_chat_id);
                let mut cutoff: Option<i64> = None;
                if let Some(range) = u.action.message_range.as_option() {
                    if let Some(ts) = range.last_message_timestamp.filter(|&v| v > 0) {
                        cutoff = Some(cutoff.map_or(ts, |c| c.max(ts)));
                    }
                    if let Some(ts) = range.last_system_message_timestamp.filter(|&v| v > 0) {
                        cutoff = Some(cutoff.map_or(ts, |c| c.max(ts)));
                    }
                    for m in &range.messages {
                        if let Some(ts) = m.timestamp.filter(|&v| v > 0) {
                            cutoff = Some(cutoff.map_or(ts, |c| c.max(ts)));
                        }
                    }
                }
                if cutoff.is_none() {
                    cutoff = u
                        .action_timestamp
                        .map(|t| t.as_secs())
                        .filter(|&v| v > 0)
                        .or_else(|| Some(u.timestamp.as_secs()).filter(|&v| v > 0));
                }
                if let Ok((deleted_chat, kept_chat)) = self.archive.delete_chat_up_to(&chat_id, cutoff) {
                    if deleted_chat {
                        if self.open_chat_id.as_deref() == Some(chat_id.as_str()) {
                            self.open_chat_id = None;
                        }
                        if self.active_foreground_chat_id.as_deref() == Some(chat_id.as_str()) {
                            self.active_foreground_chat_id = None;
                        }
                        if !u.from_full_sync {
                            emit(&OutgoingEvent::ChatDeleted { chat_id });
                        }
                    } else if let Some(chat) = kept_chat {
                        if !u.from_full_sync {
                            let cid = chat.id.clone();
                            emit(&OutgoingEvent::ChatUpdated { chat });
                            if self.open_chat_id.as_deref() == Some(cid.as_str()) {
                                if let Ok((msgs, has_more)) = self.archive.list_messages(&cid, 60, None) {
                                    emit(&OutgoingEvent::Messages {
                                        chat_id: cid,
                                        messages: msgs,
                                        prepend: false,
                                        has_more,
                                    });
                                }
                            }
                        }
                    }
                }
            }
            E::ClearChatUpdate(u) => {
                let raw_chat_id = u.jid.to_non_ad_string();
                let chat_id = self.archive.canonical_chat_id(&raw_chat_id);
                let mut cutoff: Option<i64> = None;
                if let Some(range) = u.action.message_range.as_option() {
                    if let Some(ts) = range.last_message_timestamp.filter(|&v| v > 0) {
                        cutoff = Some(cutoff.map_or(ts, |c| c.max(ts)));
                    }
                    if let Some(ts) = range.last_system_message_timestamp.filter(|&v| v > 0) {
                        cutoff = Some(cutoff.map_or(ts, |c| c.max(ts)));
                    }
                    for m in &range.messages {
                        if let Some(ts) = m.timestamp.filter(|&v| v > 0) {
                            cutoff = Some(cutoff.map_or(ts, |c| c.max(ts)));
                        }
                    }
                }
                if cutoff.is_none() {
                    cutoff = u
                        .action_timestamp
                        .map(|t| t.as_secs())
                        .filter(|&v| v > 0)
                        .or_else(|| Some(u.timestamp.as_secs()).filter(|&v| v > 0));
                }
                if let Ok(Some(chat)) =
                    self.archive
                        .clear_chat_up_to(&chat_id, cutoff, u.delete_starred)
                {
                    if !u.from_full_sync {
                        let cid = chat.id.clone();
                        emit(&OutgoingEvent::ChatUpdated { chat });
                        if self.open_chat_id.as_deref() == Some(cid.as_str()) {
                            if let Ok((msgs, has_more)) = self.archive.list_messages(&cid, 60, None) {
                                emit(&OutgoingEvent::Messages {
                                    chat_id: cid,
                                    messages: msgs,
                                    prepend: false,
                                    has_more,
                                });
                            }
                        }
                    }
                }
            }
            E::HistorySync(lazy) => {
                let is_on_demand = lazy.peer_data_request_session_id().is_some();
                if !is_on_demand {
                    if let Some(progress) = lazy.progress() {
                        emit(&OutgoingEvent::SyncProgress {
                            progress: progress.min(100),
                        });
                    }
                }
                let compressed = lazy.compressed_bytes().clone();
                let data_dir_h = self.data_dir.clone();
                let parsed = tokio::task::spawn_blocking(move || parse_history_chunk(&compressed, &data_dir_h)).await;
                if let Ok(Ok((lid_pns, contacts, chats, messages, statuses, history_receipts, call_records, status_img_dls, recent_stickers))) = parsed {
                    let me_jids = self.me_jids();
                    let open_chat_id = self.open_chat_id.clone();
                    let mut open_chat_new_msgs: Vec<MessageDto> = Vec::new();
                    let mut per_chat_added: HashMap<String, usize> = HashMap::new();
                    let mut any_status = false;
                    let mut any_starred = false;
                    let mut any_call = false;
                    let pending_stars = &mut self.pending_stars;

                    let _ = self.archive.with_transaction(|archive| {
                        for (lid, pn) in lid_pns {
                            let _ = archive.upsert_lid_pn(&lid, &pn);
                        }
                        let _ = archive.merge_all_lid_chats();
                        for (jid, name) in contacts {
                            let _ = archive.upsert_contact_with_priority(&jid, &name, 1);
                        }
                        let mut history_unread_states: Vec<(String, Option<u32>, bool, i64)> = Vec::new();
                        for (raw_id, name, is_group, ts, archived, pinned, muted, unread_count, marked_unread, ephemeral_secs) in chats {
                            let id = archive.canonical_chat_id(&raw_id);
                            if let Some(ref n) = name {
                                let _ = archive.upsert_contact_with_priority(&id, n, if is_group { 3 } else { 2 });
                            }
                            let _ = archive.ensure_chat(&id, name.as_deref(), is_group, ts);
                            if archived {
                                let _ = archive.set_archived(&id, true);
                            }
                            if pinned {
                                let _ = archive.set_pinned(&id, true);
                            }
                            if muted {
                                let _ = archive.set_muted(&id, true);
                            }
                            if ephemeral_secs > 0 {
                                let _ = archive.set_disappearing(&id, ephemeral_secs);
                            }
                            if marked_unread || unread_count.is_some() {
                                history_unread_states.push((id, unread_count, marked_unread, ts));
                            }
                        }

                        let open_aliases: Vec<String> = open_chat_id
                            .as_deref()
                            .map(|cid| archive.related_chat_ids(cid))
                            .unwrap_or_default();

                        let mut history_sender_cache: HashMap<String, String> = HashMap::new();
                        for (mut msg, raw, poll) in messages {
                            msg.chat_id = archive.canonical_chat_id(&msg.chat_id);
                            if let Some(st_val) = pending_stars.remove(&(msg.chat_id.clone(), msg.id.clone())) {
                                msg.is_starred = st_val;
                            }
                            if msg.is_starred {
                                any_starred = true;
                            }
                            if !msg.from_me {
                                if msg.chat_id.ends_with("@g.us") {
                                    msg.sender_name = archive.format_group_sender_name(
                                        &msg.sender,
                                        &msg.sender_name,
                                        &mut history_sender_cache,
                                    );
                                } else if let Some(resolved_sender) = archive.contact_name(&msg.sender) {
                                    msg.sender_name = resolved_sender;
                                }
                            }
                            if msg.text.contains('@') {
                                msg.text = archive.resolve_mentions_in_text(&msg.text, &[], &me_jids);
                            }
                            if let Some(q) = msg.quoted.as_mut() {
                                q.sender_name = archive.resolve_quoted_sender(
                                    &msg.chat_id,
                                    &q.id,
                                    &q.sender_name,
                                    &me_jids,
                                );
                            }
                            let poll_ref = poll.as_ref().map(|(p, s)| (p, s.as_deref()));
                            let _ = archive.upsert_message(&msg, raw.as_deref(), poll_ref, false);
                            *per_chat_added.entry(msg.chat_id.clone()).or_insert(0) += 1;

                            if let Some(ref open_cid) = open_chat_id {
                                if open_aliases.iter().any(|a| a == &msg.chat_id) {
                                    let mut mapped = msg;
                                    mapped.chat_id = open_cid.clone();
                                    open_chat_new_msgs.push(mapped);
                                }
                            }
                        }

                        // Apply explicit unread_count / marked_as_unread AFTER inserting chunk messages
                        // so historical from_me messages never overwrite unread badges from the phone,
                        // and secondary chunks omitting unread_count (None) never wipe existing unreads.
                        for (id, unread_count, marked_unread, ts) in history_unread_states {
                            if marked_unread {
                                let _ = archive.mark_unread(&id);
                            } else if let Some(u) = unread_count {
                                let _ = archive.set_unread_count(&id, u, ts);
                            }
                        }

                        for (cid, mid, ujid, d_ts, r_ts, p_ts) in history_receipts {
                            let _ = archive.upsert_message_receipt(&cid, &mid, &ujid, d_ts, r_ts, p_ts);
                        }

                        for mut st in statuses {
                            if !st.from_me {
                                st.sender_jid = archive.canonical_chat_id(&st.sender_jid);
                                if let Some(resolved) = archive.contact_name(&st.sender_jid) {
                                    st.sender_name = resolved;
                                }
                            }
                            if archive.upsert_status(&st).is_ok() {
                                any_status = true;
                            }
                        }

                        for rec in call_records {
                            if let Some(entry) = call_log_record_to_dto(
                                archive,
                                &me_jids,
                                None,
                                None,
                                None,
                                None,
                                &rec,
                            ) {
                                if archive.upsert_call(&entry).is_ok() {
                                    any_call = true;
                                }
                            }
                        }

                        let _ = archive.apply_known_contact_names();
                        Ok(())
                    });

                    self.emit_chats();
                    if self.is_connected {
                        if let Ok(all_chats) = self.archive.list_chats() {
                            for chat in all_chats.iter().take(40) {
                                if chat.avatar_path.is_none() {
                                    self.start_avatar_fetch(chat.id.clone());
                                }
                            }
                        }
                    }
                    if any_status {
                        self.emit_statuses();
                    }
                    if any_starred {
                        self.emit_starred();
                    }
                    if any_call {
                        self.emit_calls();
                    }

                    if !recent_stickers.is_empty() {
                        if let Some(client) = self.client.clone() {
                            let stickers_dir = self.data_dir.join("stickers");
                            let tx = self.internal_tx.clone();
                            let sem = self.media_dl_sem.clone();
                            for rs in recent_stickers.into_iter().take(40) {
                                if rs.direct_path.is_none() || rs.media_key.is_none() {
                                    continue;
                                }
                                let filehash = rs
                                    .file_sha256
                                    .as_deref()
                                    .map(encode_base64_std)
                                    .or_else(|| rs.image_hash.clone())
                                    .unwrap_or_default();
                                if filehash.is_empty() {
                                    continue;
                                }
                                let hash_key = short_hash(&filehash);
                                let ts = rs.last_sticker_sent_ts.unwrap_or_else(now_unix);
                                let meta_json = serde_json::to_string(&StoredStickerWaMeta::from_metadata(&rs)).ok();
                                let webp_path = stickers_dir.join(format!("rec_{hash_key}.webp"));
                                let preview_base = stickers_dir.join(format!("rec_{hash_key}"));
                                let gif_path = preview_base.with_extension("gif");
                                let png_path = preview_base.with_extension("png");
                                if gif_path.exists() || png_path.exists() {
                                    let prev = if gif_path.exists() { gif_path } else { png_path };
                                    let _ = self.archive.upsert_sticker(
                                        &hash_key,
                                        &prev.to_string_lossy(),
                                        Some(&webp_path.to_string_lossy()),
                                        None,
                                        false,
                                        true,
                                        false,
                                        ts,
                                    );
                                    let _ = self.archive.set_sticker_wa_meta(
                                        &hash_key,
                                        Some(&filehash),
                                        meta_json.as_deref(),
                                    );
                                    continue;
                                }
                                let client_c = client.clone();
                                let stickers_dir_c = stickers_dir.clone();
                                let tx_c = tx.clone();
                                let sem_c = sem.clone();
                                tokio::spawn(async move {
                                    let _permit = sem_c.acquire_owned().await.ok();
                                    let mut st = wa::message::StickerMessage::default();
                                    st.direct_path = rs.direct_path.clone();
                                    st.url = rs.url.clone();
                                    st.media_key = rs.media_key.clone();
                                    st.file_enc_sha256 = rs.file_enc_sha256.clone();
                                    st.file_sha256 = rs.file_sha256.clone();
                                    st.mimetype = rs.mimetype.clone().or_else(|| Some("image/webp".to_owned()));
                                    st.width = rs.width;
                                    st.height = rs.height;
                                    if tokio::fs::create_dir_all(&stickers_dir_c).await.is_err() {
                                        return;
                                    }
                                    let Ok(file) = std::fs::File::create(&webp_path) else {
                                        return;
                                    };
                                    if client_c.download_to_writer(&st, file, Default::default()).await.is_err() {
                                        let _ = std::fs::remove_file(&webp_path);
                                        return;
                                    }
                                    let wp_c = webp_path.clone();
                                    let pb_c = preview_base.clone();
                                    if let Ok(Ok(rendered)) = tokio::task::spawn_blocking(move || render_sticker_preview(&wp_c, &pb_c)).await {
                                        let _ = tx_c.send(InternalEvent::StickerSynced {
                                            id: hash_key,
                                            png_path: rendered,
                                            webp_path: webp_path.to_string_lossy().into_owned(),
                                            is_favorite: false,
                                            is_recent: true,
                                            is_received: false,
                                            timestamp: ts,
                                            wa_filehash: Some(filehash),
                                            wa_meta_json: meta_json,
                                        });
                                    }
                                });
                            }
                        }
                    }

                    if !status_img_dls.is_empty() {
                        if let Some(client) = self.client.clone() {
                            let status_dir = self.data_dir.join("statuses");
                            let tx = self.internal_tx.clone();
                            let sem = self.media_dl_sem.clone();
                            for (msg_id, img) in status_img_dls {
                                let client_c = client.clone();
                                let status_dir_c = status_dir.clone();
                                let tx_c = tx.clone();
                                let sem_c = sem.clone();
                                let clean_id: String = msg_id
                                    .chars()
                                    .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
                                    .collect();
                                let target = status_dir_c.join(format!("{clean_id}.jpg"));
                                tokio::spawn(async move {
                                    let _permit = sem_c.acquire_owned().await.ok();
                                    if tokio::fs::create_dir_all(&status_dir_c).await.is_ok() {
                                        if let Ok(file) = std::fs::File::create(&target) {
                                            if client_c.download_to_writer(&img, file, Default::default()).await.is_ok() {
                                                let _ = tx_c.send(InternalEvent::StatusMediaDownloaded {
                                                    status_id: msg_id,
                                                    path: target.to_string_lossy().into_owned(),
                                                });
                                            }
                                        }
                                    }
                                });
                            }
                        }
                    }

                    // Push newly arrived on-demand / history-sync messages straight into the open conversation!
                    if let Some(ref open_cid) = self.open_chat_id {
                        if !open_chat_new_msgs.is_empty() {
                            open_chat_new_msgs.sort_by_key(|m| m.timestamp);
                            emit(&OutgoingEvent::Messages {
                                chat_id: open_cid.clone(),
                                messages: open_chat_new_msgs,
                                prepend: true,
                                has_more: true,
                            });
                        }
                    }

                    if is_on_demand {
                        let waiting: Vec<String> = self.pending_older_chats.drain().collect();
                        for cid in waiting {
                            let added = per_chat_added.get(&cid).copied().unwrap_or(0);
                            emit(&OutgoingEvent::OlderHistoryResult {
                                chat_id: cid,
                                added_count: added,
                                has_more: added > 0,
                            });
                        }
                    }
                }
            }
            _ => {}
        }
    }
}

type HistoryMessageItem = (
    MessageDto,
    Option<Vec<u8>>,
    Option<(StoredPoll, Option<Vec<u8>>)>,
);

type HistoryChatItem = (String, Option<String>, bool, i64, bool, bool, bool, Option<u32>, bool, u32);

type HistoryReceiptItem = (String, String, String, Option<i64>, Option<i64>, Option<i64>);

#[derive(Debug, Clone, serde::Serialize, serde::Deserialize)]
struct StoredStickerWaMeta {
    url: Option<String>,
    direct_path: Option<String>,
    media_key: Option<String>,
    file_enc_sha256: Option<String>,
    mimetype: Option<String>,
    width: Option<u32>,
    height: Option<u32>,
    file_length: Option<u64>,
}

impl StoredStickerWaMeta {
    fn from_action(act: &wa::sync_action_value::StickerAction) -> Self {
        Self {
            url: act.url.clone(),
            direct_path: act.direct_path.clone(),
            media_key: act.media_key.as_deref().map(encode_base64_std),
            file_enc_sha256: act.file_enc_sha256.as_deref().map(encode_base64_std),
            mimetype: act.mimetype.clone(),
            width: act.width,
            height: act.height,
            file_length: act.file_length,
        }
    }

    fn from_metadata(m: &wa::StickerMetadata) -> Self {
        Self {
            url: m.url.clone(),
            direct_path: m.direct_path.clone(),
            media_key: m.media_key.as_deref().map(encode_base64_std),
            file_enc_sha256: m.file_enc_sha256.as_deref().map(encode_base64_std),
            mimetype: m.mimetype.clone(),
            width: m.width,
            height: m.height,
            file_length: m.file_length,
        }
    }
}

type HistoryBatch = (
    Vec<(String, String)>,
    Vec<(String, String)>,
    Vec<HistoryChatItem>,
    Vec<HistoryMessageItem>,
    Vec<StatusUpdateDto>,
    Vec<HistoryReceiptItem>,
    Vec<wa::CallLogRecord>,
    Vec<(String, wa::message::ImageMessage)>,
    Vec<wa::StickerMetadata>,
);

fn cached_avatar_on_disk(avatar_dir: &Path, jid: &str) -> Option<String> {
    let p = avatar_dir.join(format!("{}.jpg", short_hash(jid)));
    if let Ok(meta) = std::fs::metadata(&p) {
        if meta.len() > 0 {
            return Some(p.to_string_lossy().into_owned());
        }
    }
    None
}

fn save_status_inline_thumbnail(msg: &wa::Message, data_dir: &Path, status_id: &str) -> Option<String> {
    let base = unwrap_message_layers(msg);
    let thumb_bytes = base
        .image_message
        .as_option()
        .and_then(|m| m.jpeg_thumbnail.as_deref())
        .or_else(|| base.video_message.as_option().and_then(|m| m.jpeg_thumbnail.as_deref()))?;
    if thumb_bytes.len() < 32 {
        return None;
    }
    let dir = data_dir.join("statuses");
    let _ = std::fs::create_dir_all(&dir);
    let clean_id: String = status_id
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
        .collect();
    let target = dir.join(format!("{clean_id}_thumb.jpg"));
    if std::fs::write(&target, thumb_bytes).is_ok() {
        Some(target.to_string_lossy().into_owned())
    } else {
        None
    }
}

fn call_log_record_to_dto(
    archive: &Archive,
    me_jids: &[String],
    fallback_creator: Option<&str>,
    fallback_call_id: Option<&str>,
    from_me_hint: Option<bool>,
    ts_hint: Option<i64>,
    record: &wa::CallLogRecord,
) -> Option<CallEntryDto> {
    let raw_creator = record
        .call_creator_jid
        .as_deref()
        .filter(|s| !s.is_empty())
        .or(fallback_creator)
        .unwrap_or_default();
    let norm_creator = if raw_creator.is_empty() {
        String::new()
    } else {
        archive.canonical_chat_id(raw_creator)
    };
    let creator_is_me = !norm_creator.is_empty()
        && (me_jids.iter().any(|m| m == &norm_creator || m == raw_creator));
    let from_me = from_me_hint.unwrap_or(creator_is_me);

    let mut chat_id = if let Some(group) = record.group_jid.as_deref().filter(|s| !s.is_empty()) {
        archive.canonical_chat_id(group)
    } else if !from_me && !norm_creator.is_empty() {
        norm_creator.clone()
    } else {
        record
            .participants
            .iter()
            .filter_map(|p| p.user_jid.as_deref())
            .filter(|s| !s.is_empty())
            .map(|s| archive.canonical_chat_id(s))
            .find(|j| !me_jids.iter().any(|m| m == j))
            .unwrap_or_else(|| norm_creator.clone())
    };
    if chat_id.is_empty() {
        return None;
    }
    chat_id = archive.canonical_chat_id(&chat_id);

    let ts = record
        .start_time
        .filter(|&v| v > 0)
        .or(ts_hint.filter(|&v| v > 0))
        .unwrap_or_else(now_unix);
    let call_id = record
        .call_id
        .as_deref()
        .filter(|s| !s.is_empty())
        .or(fallback_call_id)
        .map(str::to_owned)
        .unwrap_or_else(|| format!("sync_{}_{}", short_hash(&chat_id), ts));

    let duration_secs = record.duration.unwrap_or(0).max(0) as u32;
    let outcome = match record.call_result {
        Some(wa::call_log_record::CallResult::MISSED)
        | Some(wa::call_log_record::CallResult::UNAVAILABLE)
        | Some(wa::call_log_record::CallResult::ABANDONED) => "missed",
        Some(wa::call_log_record::CallResult::REJECTED)
        | Some(wa::call_log_record::CallResult::CANCELLED)
        | Some(wa::call_log_record::CallResult::FAILED) => "rejected",
        Some(wa::call_log_record::CallResult::ONGOING) => "active",
        _ => {
            if duration_secs == 0 && !from_me {
                "missed"
            } else {
                "ended"
            }
        }
    };

    let peer_name = archive
        .get_chat(&chat_id)
        .ok()
        .flatten()
        .map(|c| c.name)
        .or_else(|| archive.contact_name(&chat_id))
        .unwrap_or_else(|| pretty_jid(&chat_id));

    Some(CallEntryDto {
        id: call_id,
        chat_id,
        peer_name,
        is_video: record.is_video.unwrap_or(false),
        is_incoming: !from_me,
        outcome: outcome.to_owned(),
        timestamp: ts,
        duration_secs,
    })
}

fn extract_status_from_web_msg(
    web_msg: &wa::WebMessageInfo,
    status_cutoff: i64,
    data_dir: &Path,
) -> Option<(StatusUpdateDto, Option<wa::message::ImageMessage>)> {
    let key = web_msg.key.as_option()?;
    let id = key.id.clone().filter(|s| !s.is_empty())?;
    let ts = web_msg.message_timestamp.unwrap_or(0) as i64;
    if ts < status_cutoff {
        return None;
    }
    let body = web_msg.message.as_option()?;
    let ext = extract_message(body)?;
    let from_me = key.from_me.unwrap_or(false);
    let sender_jid = if from_me {
        "me".to_owned()
    } else {
        key.participant
            .clone()
            .or_else(|| web_msg.participant.clone())
            .or_else(|| key.remote_jid.clone().filter(|j| j != "status@broadcast"))
            .unwrap_or_default()
    };
    if sender_jid.is_empty() {
        return None;
    }
    let sender_name = if from_me {
        "Mi estado".to_owned()
    } else {
        web_msg
            .push_name
            .clone()
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| pretty_jid(&sender_jid))
    };
    let inline_thumb = save_status_inline_thumbnail(body, data_dir, &id);
    let img_dl = if ext.kind == "image" && ext.media_size.unwrap_or(0) <= 8 * 1024 * 1024 {
        unwrap_message_layers(body).image_message.as_option().cloned()
    } else {
        None
    };
    Some((
        StatusUpdateDto {
            id,
            sender_jid,
            sender_name,
            from_me,
            timestamp: ts,
            kind: ext.kind,
            text: ext.text,
            media_path: inline_thumb,
            media_mime: ext.media_mime,
            background_argb: ext.background_argb,
            is_viewed: from_me,
        },
        img_dl,
    ))
}

fn parse_history_chunk(compressed: &[u8], data_dir: &Path) -> Result<HistoryBatch, String> {
    let mut stream = HistorySyncStream::new(compressed, MAX_DECOMPRESSED);
    let mut lid_pns = Vec::new();
    let mut msg_pushnames: Vec<(String, String)> = Vec::new();
    let mut chats = Vec::new();
    let mut messages = Vec::new();
    let mut statuses = Vec::new();
    let mut status_seen: std::collections::HashSet<String> = std::collections::HashSet::new();
    let mut status_img_dls: Vec<(String, wa::message::ImageMessage)> = Vec::new();
    let mut history_receipts = Vec::new();
    let status_cutoff = now_unix().saturating_sub(24 * 3600);

    while let Some(conv) = stream.next_conversation().map_err(|e| e.to_string())? {
        let chat_id = conv.id.clone();
        if chat_id.is_empty() {
            continue;
        }
        if chat_id.ends_with("@newsletter") || (chat_id.ends_with("@broadcast") && chat_id != "status@broadcast") {
            continue;
        }
        if chat_id == "status@broadcast" {
            for entry in &conv.messages {
                if let Some(web_msg) = entry.message.as_option() {
                    if let Some((st, img_dl)) = extract_status_from_web_msg(web_msg, status_cutoff, data_dir) {
                        if status_seen.insert(st.id.clone()) {
                            if let Some(img) = img_dl {
                                status_img_dls.push((st.id.clone(), img));
                            }
                            statuses.push(st);
                        }
                    }
                }
            }
            continue;
        }
        if let (Some(lid), Some(pn)) = (conv.lid_jid.as_deref(), conv.pn_jid.as_deref()) {
            if !lid.is_empty() && !pn.is_empty() {
                lid_pns.push((lid.to_owned(), pn.to_owned()));
            }
        }
        let is_group = chat_id.ends_with("@g.us");
        let name = conv
            .name
            .clone()
            .or_else(|| conv.display_name.clone())
            .filter(|n| !n.trim().is_empty());
        let archived = conv.archived.unwrap_or(false);
        let pinned = conv.pinned.unwrap_or(0) > 0;
        let muted = is_history_mute_active(conv.mute_end_time);
        let unread_count = conv.unread_count;
        let marked_unread = conv.marked_as_unread.unwrap_or(false);
        let mut latest_ts = conv.conversation_timestamp.unwrap_or(0) as i64;

        let mut hd_upgrades: HashMap<String, (Vec<u8>, Option<u64>)> = HashMap::new();
        let conv_msg_start = messages.len();
        for entry in &conv.messages {
            let Some(web_msg) = entry.message.as_option() else {
                continue;
            };
            let Some(key) = web_msg.key.as_option() else {
                continue;
            };
            let Some(id) = key.id.clone().filter(|s| !s.is_empty()) else {
                continue;
            };
            let Some(body) = web_msg.message.as_option() else {
                continue;
            };
            if let Some((parent_id, is_hd_upgrade)) = extract_dual_upload_parent_id(body) {
                if is_hd_upgrade && !parent_id.is_empty() {
                    let inner = unwrap_message_layers(body);
                    let hd_size = inner
                        .image_message
                        .as_option()
                        .and_then(|m| m.file_length)
                        .or_else(|| inner.video_message.as_option().and_then(|m| m.file_length));
                    hd_upgrades.insert(parent_id, (inner.encode_to_vec(), hd_size));
                }
                continue;
            }
            let Some(ext) = extract_message(body) else {
                continue;
            };
            let from_me = key.from_me.unwrap_or(false);
            let ts = web_msg.message_timestamp.unwrap_or(0) as i64;
            if ts > latest_ts {
                latest_ts = ts;
            }
            let sender = if from_me {
                "me".to_owned()
            } else {
                key.participant
                    .clone()
                    .or_else(|| web_msg.participant.clone())
                    .unwrap_or_else(|| chat_id.clone())
            };
            let sender_name = if from_me {
                "Tú".to_owned()
            } else if let Some(pn_name) = web_msg
                .push_name
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                msg_pushnames.push((normalize_jid(&sender, "s.whatsapp.net"), pn_name.to_owned()));
                pn_name.to_owned()
            } else {
                pretty_jid(&sender)
            };
            let is_vo = body.is_view_once();
            let mask_vo = is_vo && !from_me;
            let raw = if !mask_vo {
                Some(body.encode_to_vec())
            } else {
                None
            };
            if let Some(ref q) = ext.quoted {
                if let Some(qm) = extract_any_context_info(body)
                    .and_then(|c| c.quoted_message.as_option())
                {
                    let _ = save_inline_jpeg_thumbnail(qm, data_dir, &chat_id, &q.id);
                }
            }
            let poll_dto = if mask_vo { None } else { ext.poll.as_ref().map(|(p, _)| p.to_dto()) };
            let mut any_read = false;
            for ur in &web_msg.user_receipt {
                if !ur.user_jid.is_empty() {
                    if ur.read_timestamp.is_some_and(|v| v > 0) || ur.played_timestamp.is_some_and(|v| v > 0) {
                        any_read = true;
                    }
                    history_receipts.push((
                        chat_id.clone(),
                        id.clone(),
                        ur.user_jid.clone(),
                        ur.receipt_timestamp,
                        ur.read_timestamp,
                        ur.played_timestamp,
                    ));
                }
            }
            let web_msg_is_read = matches!(
                web_msg.status,
                Some(wa::web_message_info::Status::READ | wa::web_message_info::Status::PLAYED)
            );
            let msg_status = if !from_me {
                "received"
            } else if is_group {
                // Group messages are only blue ("read") if WhatsApp itself marked the aggregate status READ/PLAYED.
                if web_msg_is_read {
                    "read"
                } else {
                    "delivered"
                }
            } else if web_msg_is_read || any_read {
                "read"
            } else {
                "delivered"
            };
            messages.push((
                MessageDto {
                    id,
                    chat_id: chat_id.clone(),
                    sender,
                    sender_name,
                    from_me,
                    timestamp: ts,
                    text: if mask_vo { "Mensaje de visualización única · Ábrelo en tu teléfono".to_owned() } else { ext.text },
                    kind: if mask_vo { "text".to_owned() } else { ext.kind },
                    status: msg_status.to_owned(),
                    quoted: ext.quoted,
                    reactions: Vec::new(),
                    media_path: None,
                    media_mime: if mask_vo { None } else { ext.media_mime },
                    media_filename: if mask_vo { None } else { ext.media_filename },
                    media_size: if mask_vo { None } else { ext.media_size },
                    media_duration_secs: if mask_vo { None } else { ext.media_duration_secs },
                    is_edited: false,
                    is_starred: web_msg.starred.unwrap_or(false),
                    has_downloadable_media: !mask_vo && ext.has_downloadable_media,
                    poll: poll_dto,
                    latitude: if mask_vo { None } else { ext.latitude },
                    longitude: if mask_vo { None } else { ext.longitude },
                    location_name: if mask_vo { None } else { ext.location_name },
                    location_address: if mask_vo { None } else { ext.location_address },
                    is_deleted: false,
                    link_title: None,
                    link_description: None,
                    link_url: None,
                    link_thumb_path: None,
                    is_view_once: is_vo,
                    sticker_audio_path: None,
                },
                raw,
                if mask_vo { None } else { ext.poll },
            ));
        }
        if !hd_upgrades.is_empty() {
            for (dto, raw_opt, _) in &mut messages[conv_msg_start..] {
                if let Some((hd_raw, hd_size)) = hd_upgrades.remove(&dto.id) {
                    if !dto.is_view_once {
                        *raw_opt = Some(hd_raw);
                        if hd_size.is_some() {
                            dto.media_size = hd_size;
                        }
                    }
                }
            }
        }
        chats.push((
            chat_id,
            name,
            is_group,
            latest_ts,
            archived,
            pinned,
            muted,
            unread_count,
            marked_unread,
            conv.ephemeral_expiration.unwrap_or(0),
        ));
    }

    let remainder = stream.remainder().map_err(|e| e.to_string())?;
    for web_msg in &remainder.status_v3_messages {
        if let Some((st, img_dl)) = extract_status_from_web_msg(web_msg, status_cutoff, data_dir) {
            if status_seen.insert(st.id.clone()) {
                if let Some(img) = img_dl {
                    status_img_dls.push((st.id.clone(), img));
                }
                statuses.push(st);
            }
        }
    }
    let mut contacts: Vec<(String, String)> = remainder
        .pushnames
        .iter()
        .filter_map(|p| {
            let raw_id = p.id.as_deref()?.trim();
            let pn_name = p.pushname.as_deref()?.trim();
            if raw_id.is_empty() || pn_name.is_empty() {
                return None;
            }
            let norm_id = normalize_jid(raw_id, "s.whatsapp.net");
            Some((norm_id, pn_name.to_owned()))
        })
        .collect();
    contacts.extend(msg_pushnames);
    for entry in &remainder.phone_number_to_lid_mappings {
        if let (Some(lid), Some(pn)) = (entry.lid_jid.as_ref(), entry.pn_jid.as_ref()) {
            lid_pns.push((lid.clone(), pn.clone()));
        }
    }
    let call_records = remainder.call_log_records;
    let recent_stickers = remainder.recent_stickers;

    Ok((lid_pns, contacts, chats, messages, statuses, history_receipts, call_records, status_img_dls, recent_stickers))
}

async fn fetch_privacy_into_channel(
    client: Arc<Client>,
    me_jid: Option<String>,
    tx: mpsc::UnboundedSender<InternalEvent>,
) {
    let settings = match client.fetch_privacy_settings().await {
        Ok(s) => s,
        Err(_) => return,
    };
    let mut me_about = None;
    if let Some(me_str) = me_jid {
        if let Ok(jid) = me_str.parse::<Jid>() {
            if let Ok(map) = client.contacts().get_user_info(&[jid.clone()]).await {
                if let Some(info) = map.get(&jid).or_else(|| map.values().next()) {
                    me_about = info.status.clone().filter(|s| !s.trim().is_empty());
                }
            }
        }
    }
    let _ = tx.send(InternalEvent::AccountPrivacyLoaded {
        last: privacy_value_to_wire(settings.get_value(&PrivacyCategory::Last)),
        online: privacy_value_to_wire(settings.get_value(&PrivacyCategory::Online)),
        profile: privacy_value_to_wire(settings.get_value(&PrivacyCategory::Profile)),
        status: privacy_value_to_wire(settings.get_value(&PrivacyCategory::Status)),
        group_add: privacy_value_to_wire(settings.get_value(&PrivacyCategory::GroupAdd)),
        read_receipts: privacy_value_to_wire(settings.get_value(&PrivacyCategory::ReadReceipts)),
        me_about,
    });
}

fn parse_privacy_category(s: &str) -> Option<PrivacyCategory> {
    match s.trim().to_ascii_lowercase().as_str() {
        "last" => Some(PrivacyCategory::Last),
        "online" => Some(PrivacyCategory::Online),
        "profile" => Some(PrivacyCategory::Profile),
        "status" => Some(PrivacyCategory::Status),
        "groupadd" | "group_add" => Some(PrivacyCategory::GroupAdd),
        "readreceipts" | "read_receipts" => Some(PrivacyCategory::ReadReceipts),
        _ => None,
    }
}

fn parse_privacy_value(s: &str) -> Option<PrivacyValue> {
    match s.trim().to_ascii_lowercase().as_str() {
        "all" => Some(PrivacyValue::All),
        "contacts" => Some(PrivacyValue::Contacts),
        "none" => Some(PrivacyValue::None),
        "contact_blacklist" => Some(PrivacyValue::ContactBlacklist),
        "match_last_seen" => Some(PrivacyValue::MatchLastSeen),
        _ => None,
    }
}

fn privacy_value_to_wire(val: Option<&PrivacyValue>) -> String {
    match val {
        Some(PrivacyValue::All) => "all".to_owned(),
        Some(PrivacyValue::Contacts) => "contacts".to_owned(),
        Some(PrivacyValue::None) => "none".to_owned(),
        Some(PrivacyValue::ContactBlacklist) => "contact_blacklist".to_owned(),
        Some(PrivacyValue::MatchLastSeen) => "match_last_seen".to_owned(),
        _ => "unknown".to_owned(),
    }
}

fn sanitize_fs_component(raw: &str, fallback: &str) -> String {
    let cleaned: String = raw
        .trim()
        .chars()
        .map(|c| {
            if matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*') || c.is_control() {
                '_'
            } else {
                c
            }
        })
        .collect();
    let trimmed = cleaned.trim().trim_matches('.').trim();
    let mut out: String = trimmed.chars().take(56).collect();
    let upper = out.to_ascii_uppercase();
    let is_reserved = matches!(
        upper.as_str(),
        "CON"
            | "PRN"
            | "AUX"
            | "NUL"
            | "COM1"
            | "COM2"
            | "COM3"
            | "COM4"
            | "COM5"
            | "COM6"
            | "COM7"
            | "COM8"
            | "COM9"
            | "LPT1"
            | "LPT2"
            | "LPT3"
            | "LPT4"
            | "LPT5"
            | "LPT6"
            | "LPT7"
            | "LPT8"
            | "LPT9"
    );
    if out.is_empty() || is_reserved {
        out = fallback.to_owned();
    }
    out
}

fn walk_dir_stats(root: &Path, bucket_override: Option<&str>, stats: &mut StorageStatsDto) {
    let Ok(entries) = std::fs::read_dir(root) else {
        return;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        let Ok(ft) = entry.file_type() else {
            continue;
        };
        if ft.is_symlink() {
            continue;
        }
        if ft.is_dir() {
            walk_dir_stats(&path, bucket_override, stats);
            continue;
        }
        let len = entry.metadata().map(|m| m.len()).unwrap_or(0);
        if len == 0 {
            continue;
        }
        if let Some(bucket) = bucket_override {
            match bucket {
                "sticker" => {
                    stats.sticker_count += 1;
                    stats.sticker_bytes += len;
                }
                _ => {
                    stats.other_count += 1;
                    stats.other_bytes += len;
                }
            }
            continue;
        }
        let ext = path
            .extension()
            .and_then(|e| e.to_str())
            .map(|e| e.to_ascii_lowercase())
            .unwrap_or_default();
        match ext.as_str() {
            "jpg" | "jpeg" | "png" | "bmp" | "heic" | "avif" => {
                stats.image_count += 1;
                stats.image_bytes += len;
            }
            "mp4" | "mov" | "mkv" | "webm" | "m4v" | "avi" | "gif" => {
                stats.video_count += 1;
                stats.video_bytes += len;
            }
            "webp" => {
                stats.sticker_count += 1;
                stats.sticker_bytes += len;
            }
            "ogg" | "opus" | "mp3" | "m4a" | "wav" | "aac" | "flac" => {
                stats.audio_count += 1;
                stats.audio_bytes += len;
            }
            "pdf" | "doc" | "docx" | "xls" | "xlsx" | "ppt" | "pptx" | "txt" | "csv" | "zip"
            | "rar" | "7z" | "tar" | "gz" | "json" | "xml" | "apk" | "exe" | "msi" => {
                stats.document_count += 1;
                stats.document_bytes += len;
            }
            _ => {
                stats.other_count += 1;
                stats.other_bytes += len;
            }
        }
    }
}

fn file_size_or_zero(path: &Path) -> u64 {
    std::fs::metadata(path).map(|m| m.len()).unwrap_or(0)
}

fn compute_storage_stats(data_dir: &Path, download_folder: Option<&Path>) -> StorageStatsDto {
    let archive_db = data_dir.join("archive.db");
    let default_media = data_dir.join("media");
    let downloads_dir = download_folder
        .map(Path::to_path_buf)
        .unwrap_or_else(|| default_media.clone());

    let mut stats = StorageStatsDto {
        data_dir: data_dir.to_string_lossy().into_owned(),
        archive_db_path: archive_db.to_string_lossy().into_owned(),
        downloads_dir: downloads_dir.to_string_lossy().into_owned(),
        archive_bytes: file_size_or_zero(&archive_db)
            + file_size_or_zero(&data_dir.join("archive.db-wal"))
            + file_size_or_zero(&data_dir.join("archive.db-shm")),
        session_bytes: file_size_or_zero(&data_dir.join("session.db"))
            + file_size_or_zero(&data_dir.join("session.db-wal"))
            + file_size_or_zero(&data_dir.join("session.db-shm")),
        ..Default::default()
    };

    walk_dir_stats(&default_media, None, &mut stats);
    walk_dir_stats(&data_dir.join("stickers"), Some("sticker"), &mut stats);
    walk_dir_stats(&data_dir.join("avatars"), Some("other"), &mut stats);
    walk_dir_stats(&data_dir.join("statuses"), Some("other"), &mut stats);

    if let Some(custom) = download_folder {
        if custom != default_media && custom.exists() {
            walk_dir_stats(custom, None, &mut stats);
        }
    }

    stats.total_media_bytes = stats.image_bytes
        + stats.video_bytes
        + stats.sticker_bytes
        + stats.audio_bytes
        + stats.document_bytes
        + stats.other_bytes;
    stats.total_bytes = stats.total_media_bytes + stats.archive_bytes + stats.session_bytes;
    stats
}

#[tokio::main]
async fn main() -> Result<()> {
    init_stderr_logger();
    let args: Vec<String> = std::env::args().collect();
    for i in 1..args.len() {
        if args[i] == "--proxy" {
            if let Some(val) = args.get(i + 1) {
                let _ = proxy::set_global_proxy(val);
            }
        }
    }
    let (cmd_tx, mut cmd_rx) = mpsc::unbounded_channel::<IncomingCommand>();
    let (wa_tx, mut wa_rx) = mpsc::unbounded_channel::<(u64, Arc<wa_events::Event>)>();
    let (internal_tx, mut internal_rx) = mpsc::unbounded_channel::<InternalEvent>();

    tokio::spawn(async move {
        let stdin = tokio::io::stdin();
        let mut lines = BufReader::new(stdin).lines();
        while let Ok(Some(line)) = lines.next_line().await {
            let trimmed = line.trim();
            if trimmed.is_empty() {
                continue;
            }
            match serde_json::from_str::<IncomingCommand>(trimmed) {
                Ok(cmd) => {
                    if cmd_tx.send(cmd).is_err() {
                        break;
                    }
                }
                Err(err) => {
                    emit(&OutgoingEvent::Error {
                        message: format!("Comando JSON inválido: {err}"),
                    });
                }
            }
        }
        let _ = cmd_tx.send(IncomingCommand::Shutdown);
    });

    let mut worker = Worker::new(data_dir(), wa_tx, internal_tx)?;

    loop {
        tokio::select! {
            biased;
            Some(cmd) = cmd_rx.recv() => {
                if !worker.handle_command(cmd).await {
                    break;
                }
            }
            Some((generation, ev)) = wa_rx.recv() => {
                worker.handle_wa_event(generation, ev).await;
            }
            Some(ev) = internal_rx.recv() => {
                worker.handle_internal(ev);
            }
            else => break,
        }
    }

    Ok(())
}
