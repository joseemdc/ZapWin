use std::collections::{HashMap, HashSet};
use std::path::Path;

use anyhow::{Context, Result};
use rusqlite::functions::FunctionFlags;
use rusqlite::{Connection, OptionalExtension, params};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

use crate::protocol::{
    CallEntryDto, ChatDto, ContactDto, MessageDto, MessageReceiptDto, PollDto, PollOptionDto,
    QuotedDto, ReactionDto, StatusUpdateDto, StickerDto,
};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct StoredPoll {
    pub question: String,
    pub allow_multiple: bool,
    pub options: Vec<String>,
    pub votes: HashMap<String, Vec<usize>>,
}

impl StoredPoll {
    pub fn to_dto(&self) -> PollDto {
        let mut counts = vec![0u32; self.options.len()];
        let mut total = 0u32;
        for chosen in self.votes.values() {
            for &idx in chosen {
                if let Some(slot) = counts.get_mut(idx) {
                    *slot += 1;
                    total += 1;
                }
            }
        }
        let my_votes = self.votes.get("me");
        let options = self
            .options
            .iter()
            .enumerate()
            .map(|(index, text)| PollOptionDto {
                index,
                text: text.clone(),
                votes: counts[index],
                voted_by_me: my_votes.is_some_and(|v| v.contains(&index)),
            })
            .collect();
        PollDto {
            question: self.question.clone(),
            allow_multiple: self.allow_multiple,
            total_votes: total,
            options,
        }
    }
}

fn clamp_read_through_ts(ts: i64) -> i64 {
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0);
    let normalized = if ts > 10_000_000_000 { ts / 1000 } else { ts };
    if now > 0 {
        normalized.min(now + 60).max(0)
    } else {
        normalized.max(0)
    }
}

fn current_unix_secs() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

pub struct Archive {
    conn: Connection,
}

impl Archive {
    pub fn open(path: &Path) -> Result<Self> {
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let conn = Connection::open(path).context("Could not open archive.db")?;
        conn.pragma_update(None, "journal_mode", "WAL")?;
        conn.pragma_update(None, "synchronous", "NORMAL")?;
        let _ = conn.pragma_update(None, "cache_size", -8000i64);
        let _ = conn.pragma_update(None, "busy_timeout", 5000i64);
        let _ = conn.pragma_update(None, "mmap_size", 0i64);
        let _ = conn.pragma_update(None, "temp_store", "MEMORY");
        let _ = conn.create_scalar_function(
            "norm_search",
            1,
            FunctionFlags::SQLITE_UTF8 | FunctionFlags::SQLITE_DETERMINISTIC,
            |ctx| {
                let raw: Option<String> = ctx.get(0)?;
                Ok(raw.map(|s| normalize_search_text(&s)).unwrap_or_default())
            },
        );
        conn.execute_batch(
            "
            CREATE TABLE IF NOT EXISTS contacts (
                jid TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                priority INTEGER NOT NULL DEFAULT 1
            );
            CREATE TABLE IF NOT EXISTS jid_aliases (
                lid TEXT PRIMARY KEY,
                pn TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_jid_aliases_pn ON jid_aliases(pn);
            CREATE TABLE IF NOT EXISTS meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS chats (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                is_group INTEGER NOT NULL DEFAULT 0,
                last_message TEXT NOT NULL DEFAULT '',
                last_timestamp INTEGER NOT NULL DEFAULT 0,
                unread_count INTEGER NOT NULL DEFAULT 0,
                is_pinned INTEGER NOT NULL DEFAULT 0,
                is_archived INTEGER NOT NULL DEFAULT 0,
                is_muted INTEGER NOT NULL DEFAULT 0,
                avatar_path TEXT,
                disappearing_secs INTEGER NOT NULL DEFAULT 0,
                is_blocked INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS messages (
                id TEXT NOT NULL,
                chat_id TEXT NOT NULL,
                sender TEXT NOT NULL,
                sender_name TEXT NOT NULL,
                from_me INTEGER NOT NULL,
                timestamp INTEGER NOT NULL,
                text TEXT NOT NULL,
                kind TEXT NOT NULL DEFAULT 'text',
                status TEXT NOT NULL DEFAULT 'sent',
                quoted_id TEXT,
                quoted_sender TEXT,
                quoted_text TEXT,
                raw_proto BLOB,
                media_path TEXT,
                media_mime TEXT,
                media_filename TEXT,
                media_size INTEGER,
                media_duration_secs INTEGER,
                is_edited INTEGER NOT NULL DEFAULT 0,
                is_starred INTEGER NOT NULL DEFAULT 0,
                has_media INTEGER NOT NULL DEFAULT 0,
                poll_json TEXT,
                poll_secret BLOB,
                PRIMARY KEY (chat_id, id)
            );
            CREATE INDEX IF NOT EXISTS idx_messages_chat_ts ON messages(chat_id, timestamp);
            CREATE INDEX IF NOT EXISTS idx_messages_sender ON messages(sender);
            CREATE TABLE IF NOT EXISTS reactions (
                chat_id TEXT NOT NULL,
                message_id TEXT NOT NULL,
                sender TEXT NOT NULL,
                from_me INTEGER NOT NULL,
                emoji TEXT NOT NULL,
                PRIMARY KEY (chat_id, message_id, sender)
            );
            CREATE TABLE IF NOT EXISTS message_receipts (
                chat_id TEXT NOT NULL,
                message_id TEXT NOT NULL,
                user_jid TEXT NOT NULL,
                delivered_ts INTEGER,
                read_ts INTEGER,
                played_ts INTEGER,
                PRIMARY KEY (chat_id, message_id, user_jid)
            );
            CREATE INDEX IF NOT EXISTS idx_message_receipts_msg ON message_receipts(chat_id, message_id);
            CREATE TABLE IF NOT EXISTS calls (
                id TEXT PRIMARY KEY,
                chat_id TEXT NOT NULL,
                peer_name TEXT NOT NULL,
                is_video INTEGER NOT NULL DEFAULT 0,
                is_incoming INTEGER NOT NULL DEFAULT 0,
                outcome TEXT NOT NULL DEFAULT 'missed',
                timestamp INTEGER NOT NULL,
                duration_secs INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_calls_ts ON calls(timestamp DESC);
            CREATE TABLE IF NOT EXISTS stickers (
                id TEXT PRIMARY KEY,
                path TEXT NOT NULL,
                send_path TEXT,
                is_favorite INTEGER NOT NULL DEFAULT 0,
                timestamp INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_stickers_fav_ts ON stickers(is_favorite DESC, timestamp DESC);
            CREATE TABLE IF NOT EXISTS statuses (
                id TEXT PRIMARY KEY,
                sender_jid TEXT NOT NULL,
                sender_name TEXT NOT NULL,
                from_me INTEGER NOT NULL DEFAULT 0,
                timestamp INTEGER NOT NULL,
                kind TEXT NOT NULL DEFAULT 'text',
                text TEXT NOT NULL DEFAULT '',
                media_path TEXT,
                media_mime TEXT,
                background_argb INTEGER,
                is_viewed INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_statuses_ts ON statuses(timestamp DESC);
            CREATE TABLE IF NOT EXISTS group_members (
                chat_id TEXT NOT NULL,
                member_jid TEXT NOT NULL,
                is_admin INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (chat_id, member_jid)
            );
            CREATE INDEX IF NOT EXISTS idx_group_members_member ON group_members(member_jid);
            CREATE TABLE IF NOT EXISTS group_meta (
                chat_id TEXT PRIMARY KEY,
                member_count INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS pinned_messages (
                chat_id TEXT PRIMARY KEY,
                message_id TEXT NOT NULL,
                preview TEXT NOT NULL,
                sender_name TEXT NOT NULL,
                expires_at INTEGER NOT NULL DEFAULT 0
            );
            ",
        )?;

        let archive = Self { conn };

        if archive.get_meta("schema_ver").as_deref() != Some("4") {
            let migrations = [
                "ALTER TABLE contacts ADD COLUMN priority INTEGER NOT NULL DEFAULT 1",
                "ALTER TABLE chats ADD COLUMN is_muted INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE chats ADD COLUMN avatar_path TEXT",
                "ALTER TABLE chats ADD COLUMN disappearing_secs INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE chats ADD COLUMN is_blocked INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE chats ADD COLUMN last_from_me INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE chats ADD COLUMN last_status TEXT NOT NULL DEFAULT ''",
                "ALTER TABLE chats ADD COLUMN read_through INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE chats ADD COLUMN about TEXT",
                "ALTER TABLE messages ADD COLUMN raw_proto BLOB",
                "ALTER TABLE messages ADD COLUMN media_path TEXT",
                "ALTER TABLE messages ADD COLUMN media_mime TEXT",
                "ALTER TABLE messages ADD COLUMN media_filename TEXT",
                "ALTER TABLE messages ADD COLUMN media_size INTEGER",
                "ALTER TABLE messages ADD COLUMN media_duration_secs INTEGER",
                "ALTER TABLE messages ADD COLUMN is_edited INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE messages ADD COLUMN is_starred INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE messages ADD COLUMN has_media INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE messages ADD COLUMN poll_json TEXT",
                "ALTER TABLE messages ADD COLUMN poll_secret BLOB",
                "ALTER TABLE messages ADD COLUMN latitude REAL",
                "ALTER TABLE messages ADD COLUMN longitude REAL",
                "ALTER TABLE messages ADD COLUMN location_name TEXT",
                "ALTER TABLE messages ADD COLUMN location_address TEXT",
                "ALTER TABLE messages ADD COLUMN is_deleted INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE messages ADD COLUMN link_title TEXT",
                "ALTER TABLE messages ADD COLUMN link_description TEXT",
                "ALTER TABLE messages ADD COLUMN link_url TEXT",
                "ALTER TABLE messages ADD COLUMN link_thumb_path TEXT",
                "ALTER TABLE messages ADD COLUMN is_view_once INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE messages ADD COLUMN sticker_audio_path TEXT",
                "ALTER TABLE stickers ADD COLUMN audio_path TEXT",
                "ALTER TABLE stickers ADD COLUMN is_recent INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE stickers ADD COLUMN is_received INTEGER NOT NULL DEFAULT 0",
                "ALTER TABLE stickers ADD COLUMN wa_filehash TEXT",
                "ALTER TABLE stickers ADD COLUMN wa_meta_json TEXT",
            ];
            for sql in migrations {
                let _ = archive.conn.execute(sql, []);
            }
            let _ = archive.conn.execute_batch(
                "DELETE FROM chats WHERE id LIKE '%@newsletter' OR id LIKE '%@broadcast';",
            );
            let _ = archive.set_meta("schema_ver", "4");
        }

        if archive.get_meta("favorites_col_v1").is_none() {
            let _ = archive.conn.execute(
                "ALTER TABLE chats ADD COLUMN is_favorite INTEGER NOT NULL DEFAULT 0",
                [],
            );
            let _ = archive.set_meta("favorites_col_v1", "1");
        }

        if archive.get_meta("sticker_categories_v1").is_none() {
            let _ = archive.conn.execute(
                "UPDATE stickers SET is_recent = 1 WHERE is_favorite = 0 AND is_recent = 0 AND is_received = 0",
                [],
            );
            let _ = archive.set_meta("sticker_categories_v1", "1");
        }

        // Run one-time legacy sticker cleanup & chat status backfill only once per archive
        if archive.get_meta("startup_cleanup_v2").is_none() {
            let _ = archive.conn.execute_batch(
                "
                BEGIN IMMEDIATE;
                DELETE FROM stickers
                WHERE is_favorite = 0
                  AND LOWER(REPLACE(path, char(92), '/')) NOT LIKE '%/stickers/%'
                  AND NOT EXISTS (
                      SELECT 1 FROM messages m
                      WHERE m.kind = 'sticker'
                        AND m.from_me = 1
                        AND m.media_path = stickers.path
                  );
                UPDATE chats
                SET last_from_me = COALESCE((
                        SELECT m.from_me FROM messages m
                        WHERE m.chat_id = chats.id
                        ORDER BY m.timestamp DESC, m.rowid DESC
                        LIMIT 1
                    ), 0),
                    last_status = COALESCE((
                        SELECT m.status FROM messages m
                        WHERE m.chat_id = chats.id
                        ORDER BY m.timestamp DESC, m.rowid DESC
                        LIMIT 1
                    ), '')
                WHERE last_status = ''
                  AND EXISTS (SELECT 1 FROM messages m WHERE m.chat_id = chats.id);
                COMMIT;
                ",
            );
            let _ = archive.set_meta("startup_cleanup_v2", "1");
        }

        let _ = archive.merge_all_lid_chats();

        // Repair any read_through poisoned by future-dated messages (e.g. phone clock skew)
        let max_sane_ts = clamp_read_through_ts(i64::MAX);
        if max_sane_ts > 0 {
            let _ = archive.conn.execute(
                "UPDATE chats
                 SET read_through = COALESCE(
                     (SELECT MAX(timestamp) FROM messages WHERE chat_id = chats.id AND timestamp <= ?1),
                     0
                 )
                 WHERE read_through > ?1",
                params![max_sane_ts],
            );
        }

        Ok(archive)
    }

    pub fn with_transaction<T, F: FnOnce(&Self) -> Result<T>>(&self, f: F) -> Result<T> {
        if !self.conn.is_autocommit() {
            return f(self);
        }
        self.conn.execute_batch("BEGIN IMMEDIATE;")?;
        match f(self) {
            Ok(val) => {
                self.conn.execute_batch("COMMIT;")?;
                Ok(val)
            }
            Err(err) => {
                let _ = self.conn.execute_batch("ROLLBACK;");
                Err(err)
            }
        }
    }

    pub fn has_lid_pn_mapping(&self, jid: &str) -> bool {
        if jid.ends_with("@lid") {
            let norm = normalize_jid(jid, "lid");
            self.conn
                .query_row("SELECT 1 FROM jid_aliases WHERE lid = ?1 LIMIT 1", params![norm], |_| Ok(()))
                .is_ok()
        } else if jid.ends_with("@s.whatsapp.net") {
            let norm = normalize_jid(jid, "s.whatsapp.net");
            self.conn
                .query_row("SELECT 1 FROM jid_aliases WHERE pn = ?1 LIMIT 1", params![norm], |_| Ok(()))
                .is_ok()
        } else {
            true
        }
    }

    pub fn get_meta(&self, key: &str) -> Option<String> {
        self.conn
            .query_row("SELECT value FROM meta WHERE key = ?1", params![key], |row| {
                row.get::<_, String>(0)
            })
            .ok()
    }

    pub fn set_meta(&self, key: &str, value: &str) -> Result<()> {
        self.conn.execute(
            "INSERT INTO meta (key, value) VALUES (?1, ?2)
             ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            params![key, value],
        )?;
        Ok(())
    }

    pub fn clear_account_data(&self) -> Result<()> {
        self.conn.execute_batch(
            "
            BEGIN IMMEDIATE;
            DELETE FROM messages;
            DELETE FROM chats;
            DELETE FROM reactions;
            DELETE FROM message_receipts;
            DELETE FROM calls;
            DELETE FROM statuses;
            DELETE FROM contacts;
            DELETE FROM jid_aliases;
            DELETE FROM stickers;
            DELETE FROM group_members;
            DELETE FROM group_meta;
            DELETE FROM meta WHERE key != 'schema_ver';
            COMMIT;
            ",
        )?;
        let _ = self.conn.pragma_update(None, "wal_checkpoint", "TRUNCATE");
        Ok(())
    }

    pub fn upsert_contact_with_priority(&self, jid: &str, name: &str, priority: i32) -> Result<bool> {
        let jid = jid.trim();
        let clean = name.trim();
        if jid.is_empty() || clean.is_empty() || is_fallback_name(clean, jid) {
            return Ok(false);
        }

        // Fast path: if contacts already holds this exact name at >= priority and the chat row already matches,
        // skip redundant writes and message updates.
        if let Some((cur_name, cur_prio)) = self.contact_with_priority(jid) {
            if cur_name == clean && cur_prio >= priority {
                let chat_needs_update = self
                    .conn
                    .query_row("SELECT name FROM chats WHERE id = ?1", params![jid], |r| r.get::<_, String>(0))
                    .ok()
                    .is_some_and(|cn| cn != clean && (priority >= 3 || is_fallback_name(&cn, jid)));
                if !chat_needs_update {
                    return Ok(false);
                }
            }
        }

        self.conn.execute(
            "INSERT INTO contacts (jid, name, priority) VALUES (?1, ?2, ?3)
             ON CONFLICT(jid) DO UPDATE SET
                name = CASE WHEN excluded.priority >= contacts.priority THEN excluded.name ELSE contacts.name END,
                priority = MAX(contacts.priority, excluded.priority)",
            params![jid, clean, priority],
        )?;

        let mut related_jids = vec![jid.to_owned()];
        for alias in self.related_jids(jid) {
            if !related_jids.contains(&alias) {
                related_jids.push(alias);
            }
        }

        let mut any_chat_changed = false;
        for target_jid in &related_jids {
            if target_jid != jid {
                let _ = self.conn.execute(
                    "INSERT INTO contacts (jid, name, priority) VALUES (?1, ?2, ?3)
                     ON CONFLICT(jid) DO UPDATE SET
                        name = CASE WHEN excluded.priority >= contacts.priority THEN excluded.name ELSE contacts.name END,
                        priority = MAX(contacts.priority, excluded.priority)",
                    params![target_jid, clean, priority],
                );
            }
            if self.apply_name_to_chat_and_messages(target_jid, clean, priority >= 3)? {
                any_chat_changed = true;
            }
        }
        Ok(any_chat_changed)
    }

    pub fn canonical_chat_id(&self, chat_id: &str) -> String {
        if chat_id.ends_with("@lid") {
            let norm = normalize_jid(chat_id, "lid");
            if let Ok(pn) = self.conn.query_row(
                "SELECT pn FROM jid_aliases WHERE lid = ?1 LIMIT 1",
                params![norm],
                |r| r.get::<_, String>(0),
            ) {
                if !pn.is_empty() && pn.ends_with("@s.whatsapp.net") {
                    return pn;
                }
            }
        }
        chat_id.to_owned()
    }

    pub fn merge_lid_chat_into_pn(&self, lid: &str, pn: &str) -> Result<bool> {
        let lid = normalize_jid(lid, "lid");
        let pn = normalize_jid(pn, "s.whatsapp.net");
        if lid.is_empty() || pn.is_empty() || lid == pn || !lid.ends_with("@lid") || !pn.ends_with("@s.whatsapp.net") {
            return Ok(false);
        }

        let lid_row: Option<(String, i32, String, i64, i64, i32, i32, i32, Option<String>, i64, i32, i32, String)> = self
            .conn
            .query_row(
                "SELECT name, is_group, last_message, last_timestamp, unread_count,
                        is_pinned, is_archived, is_muted, avatar_path, disappearing_secs,
                        is_blocked, last_from_me, last_status
                 FROM chats WHERE id = ?1",
                params![lid],
                |r| {
                    Ok((
                        r.get(0)?,
                        r.get(1)?,
                        r.get(2)?,
                        r.get(3)?,
                        r.get(4)?,
                        r.get(5)?,
                        r.get(6)?,
                        r.get(7)?,
                        r.get(8)?,
                        r.get(9)?,
                        r.get(10)?,
                        r.get(11)?,
                        r.get(12)?,
                    ))
                },
            )
            .ok();

        let Some((
            lid_name,
            lid_is_group,
            lid_last_msg,
            lid_last_ts,
            lid_unread,
            lid_pinned,
            lid_archived,
            lid_muted,
            lid_avatar,
            lid_disappearing,
            lid_blocked,
            lid_last_from_me,
            lid_last_status,
        )) = lid_row
        else {
            return Ok(false);
        };

        let pn_row: Option<(String, String, i64, i64, i32, i32, i32, Option<String>, i64, i32, i32, String)> = self
            .conn
            .query_row(
                "SELECT name, last_message, last_timestamp, unread_count,
                        is_pinned, is_archived, is_muted, avatar_path, disappearing_secs,
                        is_blocked, last_from_me, last_status
                 FROM chats WHERE id = ?1",
                params![pn],
                |r| {
                    Ok((
                        r.get(0)?,
                        r.get(1)?,
                        r.get(2)?,
                        r.get(3)?,
                        r.get(4)?,
                        r.get(5)?,
                        r.get(6)?,
                        r.get(7)?,
                        r.get(8)?,
                        r.get(9)?,
                        r.get(10)?,
                        r.get(11)?,
                    ))
                },
            )
            .ok();

        let resolved_name = self
            .contact_name(&pn)
            .or_else(|| {
                pn_row
                    .as_ref()
                    .map(|p| p.0.clone())
                    .filter(|n| !is_fallback_name(n, &pn))
            })
            .or_else(|| Some(lid_name.clone()).filter(|n| !is_fallback_name(n, &lid)))
            .unwrap_or_else(|| pretty_jid(&pn));

        if let Some((
            _pn_name,
            pn_last_msg,
            pn_last_ts,
            pn_unread,
            pn_pinned,
            pn_archived,
            pn_muted,
            pn_avatar,
            pn_disappearing,
            pn_blocked,
            pn_last_from_me,
            pn_last_status,
        )) = pn_row
        {
            let lid_newer = lid_last_ts > pn_last_ts;
            let merged_last_ts = pn_last_ts.max(lid_last_ts);
            let merged_last_msg = if lid_newer { lid_last_msg } else { pn_last_msg };
            let merged_last_from_me = if lid_newer { lid_last_from_me } else { pn_last_from_me };
            let merged_last_status = if lid_newer { lid_last_status } else { pn_last_status };
            let merged_archived = if lid_newer { lid_archived } else { pn_archived };
            let merged_avatar = pn_avatar.or(lid_avatar);

            self.conn.execute(
                "UPDATE chats
                 SET name = ?2,
                     last_message = ?3,
                     last_timestamp = ?4,
                     unread_count = ?5,
                     is_pinned = ?6,
                     is_archived = ?7,
                     is_muted = ?8,
                     avatar_path = ?9,
                     disappearing_secs = ?10,
                     is_blocked = ?11,
                     last_from_me = ?12,
                     last_status = ?13
                 WHERE id = ?1",
                params![
                    pn,
                    resolved_name,
                    merged_last_msg,
                    merged_last_ts,
                    pn_unread + lid_unread,
                    pn_pinned.max(lid_pinned),
                    merged_archived,
                    pn_muted.max(lid_muted),
                    merged_avatar,
                    pn_disappearing.max(lid_disappearing),
                    pn_blocked.max(lid_blocked),
                    merged_last_from_me,
                    merged_last_status,
                ],
            )?;
        } else {
            self.conn.execute(
                "INSERT INTO chats
                    (id, name, is_group, last_message, last_timestamp, unread_count,
                     is_pinned, is_archived, is_muted, avatar_path, disappearing_secs,
                     is_blocked, last_from_me, last_status)
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14)",
                params![
                    pn,
                    resolved_name,
                    lid_is_group,
                    lid_last_msg,
                    lid_last_ts,
                    lid_unread,
                    lid_pinned,
                    lid_archived,
                    lid_muted,
                    lid_avatar,
                    lid_disappearing,
                    lid_blocked,
                    lid_last_from_me,
                    lid_last_status,
                ],
            )?;
        }

        // Move all child rows from @lid to canonical @s.whatsapp.net without violating composite PKs
        let _ = self.conn.execute(
            "UPDATE OR IGNORE messages SET chat_id = ?2 WHERE chat_id = ?1",
            params![lid, pn],
        );
        let _ = self.conn.execute("DELETE FROM messages WHERE chat_id = ?1", params![lid]);

        let _ = self.conn.execute(
            "UPDATE OR IGNORE reactions SET chat_id = ?2 WHERE chat_id = ?1",
            params![lid, pn],
        );
        let _ = self.conn.execute("DELETE FROM reactions WHERE chat_id = ?1", params![lid]);

        let _ = self.conn.execute(
            "UPDATE OR IGNORE message_receipts SET chat_id = ?2 WHERE chat_id = ?1",
            params![lid, pn],
        );
        let _ = self.conn.execute("DELETE FROM message_receipts WHERE chat_id = ?1", params![lid]);

        let _ = self.conn.execute("UPDATE calls SET chat_id = ?2 WHERE chat_id = ?1", params![lid, pn]);
        self.conn.execute("DELETE FROM chats WHERE id = ?1", params![lid])?;

        // Recompute canonical chat preview from the newest merged message if any messages exist
        if let Ok((text, ts, from_me, status)) = self.conn.query_row(
            "SELECT text, timestamp, from_me, status
             FROM messages
             WHERE chat_id = ?1
             ORDER BY timestamp DESC, rowid DESC
             LIMIT 1",
            params![pn],
            |r| Ok((r.get::<_, String>(0)?, r.get::<_, i64>(1)?, r.get::<_, i32>(2)?, r.get::<_, String>(3)?)),
        ) {
            let _ = self.conn.execute(
                "UPDATE chats
                 SET last_message = ?2,
                     last_timestamp = MAX(last_timestamp, ?3),
                     last_from_me = ?4,
                     last_status = ?5
                 WHERE id = ?1",
                params![pn, text, ts, from_me, status],
            );
        }

        Ok(true)
    }

    pub fn merge_all_lid_chats(&self) -> Result<usize> {
        let mut stmt = self.conn.prepare(
            "SELECT j.lid, j.pn
             FROM jid_aliases j
             WHERE EXISTS (SELECT 1 FROM chats c WHERE c.id = j.lid)",
        )?;
        let pairs: Vec<(String, String)> = stmt
            .query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))?
            .filter_map(Result::ok)
            .collect();
        drop(stmt);

        let mut merged = 0usize;
        for (lid, pn) in pairs {
            if self.merge_lid_chat_into_pn(&lid, &pn).unwrap_or(false) {
                merged += 1;
            }
        }
        Ok(merged)
    }

    pub fn upsert_lid_pn(&self, lid: &str, pn: &str) -> Result<bool> {
        let lid = normalize_jid(lid, "lid");
        let pn = normalize_jid(pn, "s.whatsapp.net");
        if lid.is_empty() || pn.is_empty() || lid == pn {
            return Ok(false);
        }

        // Fast path: if this exact mapping is already known and no unmerged @lid chat exists, skip all work.
        let already_mapped = self
            .conn
            .query_row("SELECT pn FROM jid_aliases WHERE lid = ?1", params![lid], |r| {
                r.get::<_, String>(0)
            })
            .ok()
            .is_some_and(|existing_pn| existing_pn == pn);
        if already_mapped {
            let lid_chat_exists = self
                .conn
                .query_row("SELECT 1 FROM chats WHERE id = ?1 LIMIT 1", params![lid], |_| Ok(()))
                .is_ok();
            if !lid_chat_exists {
                return Ok(false);
            }
        }

        self.conn.execute(
            "INSERT INTO jid_aliases (lid, pn) VALUES (?1, ?2)
             ON CONFLICT(lid) DO UPDATE SET pn = excluded.pn",
            params![lid, pn],
        )?;

        let lid_contact = self.contact_with_priority(&lid);
        let pn_contact = self.contact_with_priority(&pn);
        let best = match (pn_contact, lid_contact) {
            (Some((n1, p1)), Some((n2, p2))) => {
                if p1 >= p2 {
                    Some((n1, p1))
                } else {
                    Some((n2, p2))
                }
            }
            (Some(c), None) | (None, Some(c)) => Some(c),
            (None, None) => None,
        };

        if let Some((best_name, best_prio)) = best {
            let _ = self.upsert_contact_with_priority(&pn, &best_name, best_prio);
            let _ = self.upsert_contact_with_priority(&lid, &best_name, best_prio);
        } else {
            // Even without a saved contact name, show the real phone number (+34...) instead of a raw LID
            let pretty_pn = pretty_jid(&pn);
            if !pretty_pn.is_empty() {
                let _ = self.apply_name_to_chat_and_messages(&lid, &pretty_pn, false);
            }
        }
        let merged = self.merge_lid_chat_into_pn(&lid, &pn).unwrap_or(false);
        Ok(!already_mapped || merged)
    }

    pub fn apply_known_contact_names(&self) -> Result<usize> {
        let mut stmt = self.conn.prepare("SELECT id, name FROM chats")?;
        let rows: Vec<(String, String)> = stmt
            .query_map([], |row| Ok((row.get(0)?, row.get(1)?)))?
            .filter_map(Result::ok)
            .collect();
        drop(stmt);

        let mut updated = 0usize;
        for (chat_id, current_name) in rows {
            if let Some((best_name, prio)) = self.best_contact_for_jid(&chat_id) {
                if (prio >= 3 && current_name != best_name) || is_fallback_name(&current_name, &chat_id) {
                    if self.apply_name_to_chat_and_messages(&chat_id, &best_name, prio >= 3)? {
                        updated += 1;
                    }
                }
            } else if is_fallback_name(&current_name, &chat_id) {
                if let Some(phone) = self.resolve_phone_for_jid(&chat_id) {
                    if current_name != phone && self.apply_name_to_chat_and_messages(&chat_id, &phone, false)? {
                        updated += 1;
                    }
                } else if chat_id.ends_with("@lid") && current_name != "Contacto" {
                    if self.apply_name_to_chat_and_messages(&chat_id, "Contacto", false)? {
                        updated += 1;
                    }
                }
            }
        }
        Ok(updated)
    }

    pub fn resolve_quoted_sender(
        &self,
        chat_id: &str,
        quoted_id: &str,
        raw_participant: &str,
        me_jids: &[String],
    ) -> String {
        // 1. Look up the original message in our archive first (exact ground truth!)
        if let Ok((orig_from_me, orig_sender_name)) = self.conn.query_row(
            "SELECT from_me, sender_name FROM messages WHERE chat_id = ?1 AND id = ?2 LIMIT 1",
            params![chat_id, quoted_id],
            |row| Ok((row.get::<_, i32>(0)? != 0, row.get::<_, String>(1)?)),
        ) {
            if orig_from_me {
                return "Tú".to_owned();
            }
            if !orig_sender_name.is_empty() && !is_fallback_name(&orig_sender_name, "") {
                return orig_sender_name;
            }
        }

        let trimmed = raw_participant.trim();
        if trimmed.is_empty() {
            return "Mensaje".to_owned();
        }
        if trimmed == "me" || trimmed == "Tú" {
            return "Tú".to_owned();
        }

        let bare_input = trimmed
            .split('@')
            .next()
            .unwrap_or(trimmed)
            .split(':')
            .next()
            .unwrap_or(trimmed)
            .trim_start_matches('+');

        // 2. Check if participant matches any of our own JIDs (PN or LID or their aliases)
        for me in me_jids {
            if me.is_empty() {
                continue;
            }
            let me_bare = me
                .split('@')
                .next()
                .unwrap_or(me)
                .split(':')
                .next()
                .unwrap_or(me)
                .trim_start_matches('+');
            if !me_bare.is_empty() && bare_input == me_bare {
                return "Tú".to_owned();
            }
            for alias in self.related_jids(me) {
                let alias_bare = alias
                    .split('@')
                    .next()
                    .unwrap_or(&alias)
                    .split(':')
                    .next()
                    .unwrap_or(&alias);
                if !alias_bare.is_empty() && bare_input == alias_bare {
                    return "Tú".to_owned();
                }
            }
        }

        // 3. Resolve saved contact name or real phone number
        let norm = if trimmed.contains('@') {
            normalize_jid(trimmed, "s.whatsapp.net")
        } else {
            trimmed.to_owned()
        };
        if let Some(name) = self.contact_name(&norm) {
            return name;
        }
        if !trimmed.contains('@') {
            let as_lid = format!("{bare_input}@lid");
            if let Some(name) = self.contact_name(&as_lid) {
                return name;
            }
            let as_pn = format!("{bare_input}@s.whatsapp.net");
            if let Some(name) = self.contact_name(&as_pn) {
                return name;
            }
            if let Some(phone) = self.resolve_phone_for_jid(&as_lid) {
                return phone;
            }
        }
        if let Some(phone) = self.resolve_phone_for_jid(&norm) {
            return phone;
        }
        if trimmed.contains('@') {
            pretty_jid(&norm)
        } else if !is_fallback_name(trimmed, "") {
            trimmed.to_owned()
        } else {
            "Contacto".to_owned()
        }
    }

    pub fn fix_quoted_senders(&self, me_jids: &[String]) -> Result<usize> {
        let mut stmt = self.conn.prepare(
            "SELECT chat_id, id, quoted_id, COALESCE(quoted_sender, '')
             FROM messages
             WHERE quoted_id IS NOT NULL AND quoted_id != ''
               AND (quoted_sender IS NULL OR quoted_sender = '' OR quoted_sender = 'Mensaje'
                    OR quoted_sender = 'Contacto' OR quoted_sender LIKE '%@%'
                    OR quoted_sender LIKE '+%' OR quoted_sender GLOB '[0-9]*')",
        )?;
        let rows: Vec<(String, String, String, String)> = stmt
            .query_map([], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)))?
            .filter_map(Result::ok)
            .collect();
        drop(stmt);

        if rows.is_empty() {
            return Ok(0);
        }

        self.with_transaction(|this| {
            let mut updated = 0usize;
            for (chat_id, msg_id, quoted_id, current) in rows {
                let resolved = this.resolve_quoted_sender(&chat_id, &quoted_id, &current, me_jids);
                if !resolved.is_empty() && resolved != current {
                    this.conn.execute(
                        "UPDATE messages SET quoted_sender = ?3 WHERE chat_id = ?1 AND id = ?2",
                        params![chat_id, msg_id, resolved],
                    )?;
                    updated += 1;
                }
            }
            Ok(updated)
        })
    }

    fn apply_name_to_chat_and_messages(&self, jid: &str, name: &str, force_overwrite: bool) -> Result<bool> {
        let existing: Option<String> = self
            .conn
            .query_row("SELECT name FROM chats WHERE id = ?1", params![jid], |row| row.get(0))
            .ok();

        let mut changed = false;
        if let Some(cur) = existing {
            if cur != name && (force_overwrite || is_fallback_name(&cur, jid)) {
                self.conn.execute(
                    "UPDATE chats SET name = ?2 WHERE id = ?1",
                    params![jid, name],
                )?;
                changed = true;
            }
        }

        // Also upgrade historical sender_name rows that only stored a number/JID/Contacto/masked phone (skip group JIDs: never a sender)
        if !jid.ends_with("@g.us") && !is_fallback_name(name, jid) {
            let _ = self.conn.execute(
                "UPDATE messages SET sender_name = ?2
                 WHERE sender = ?1 AND from_me = 0
                   AND (sender_name = '' OR sender_name = ?1 OR sender_name = 'Contacto'
                        OR sender_name LIKE '%∙%' OR sender_name LIKE '%•%'
                        OR sender_name LIKE '+%' OR sender_name LIKE '%@%' OR sender_name GLOB '[0-9]*')",
                params![jid, name],
            );
        }
        Ok(changed)
    }

    pub fn related_jids(&self, jid: &str) -> Vec<String> {
        let mut out = Vec::new();
        if let Ok(mut stmt) = self
            .conn
            .prepare("SELECT pn FROM jid_aliases WHERE lid = ?1 UNION SELECT lid FROM jid_aliases WHERE pn = ?1")
        {
            if let Ok(rows) = stmt.query_map(params![jid], |row| row.get::<_, String>(0)) {
                for r in rows.flatten() {
                    if !r.is_empty() && r != jid {
                        out.push(r);
                    }
                }
            }
        }
        out
    }

    fn contact_with_priority(&self, jid: &str) -> Option<(String, i32)> {
        self.conn
            .query_row(
                "SELECT name, priority FROM contacts WHERE jid = ?1",
                params![jid],
                |row| Ok((row.get::<_, String>(0)?, row.get::<_, i32>(1)?)),
            )
            .ok()
    }

    fn best_contact_for_jid(&self, jid: &str) -> Option<(String, i32)> {
        let mut best = self.contact_with_priority(jid);
        for alias in self.related_jids(jid) {
            if let Some(cand) = self.contact_with_priority(&alias) {
                best = match best {
                    Some(cur) if cur.1 >= cand.1 => Some(cur),
                    _ => Some(cand),
                };
            }
        }
        best
    }

    pub fn contact_name(&self, jid: &str) -> Option<String> {
        self.best_contact_for_jid(jid).map(|(n, _)| n)
    }

    pub fn format_group_sender_name(
        &self,
        sender_jid: &str,
        stored_name: &str,
        cache: &mut HashMap<String, String>,
    ) -> String {
        if sender_jid.eq_ignore_ascii_case("me") {
            return "Tú".to_owned();
        }
        if let Some(cached) = cache.get(sender_jid) {
            return cached.clone();
        }
        let resolved = if let Some((name, prio)) = self.best_contact_for_jid(sender_jid) {
            let clean = name.trim();
            if !clean.is_empty() && !is_fallback_name(clean, sender_jid) {
                if prio >= 3 {
                    clean.to_owned()
                } else {
                    ensure_tilde_prefix(clean)
                }
            } else {
                self.fallback_group_sender_name(sender_jid, stored_name)
            }
        } else {
            self.fallback_group_sender_name(sender_jid, stored_name)
        };
        cache.insert(sender_jid.to_owned(), resolved.clone());
        resolved
    }

    fn fallback_group_sender_name(&self, sender_jid: &str, stored_name: &str) -> String {
        let trimmed = stored_name.trim();
        let without_tilde = trimmed.strip_prefix('~').unwrap_or(trimmed).trim();
        if !without_tilde.is_empty() && !is_fallback_name(without_tilde, sender_jid) {
            return ensure_tilde_prefix(without_tilde);
        }
        if let Some(msg_name) = self.sender_name_from_messages(sender_jid) {
            let clean = msg_name.trim().strip_prefix('~').unwrap_or(msg_name.trim()).trim();
            if !clean.is_empty() && !is_fallback_name(clean, sender_jid) {
                return ensure_tilde_prefix(clean);
            }
        }
        if let Some(phone) = self.resolve_phone_for_jid(sender_jid) {
            return format_phone_pretty(&phone);
        }
        let pj = pretty_jid(sender_jid);
        if pj.starts_with('+') {
            format_phone_pretty(&pj)
        } else {
            pj
        }
    }

    pub fn repair_fallback_sender_names(&self) -> Result<usize> {
        let mut fixed = 0usize;
        // 1. Purge masked phone placeholders (e.g. "+34∙∙∙∙∙∙∙84") mistakenly saved into contacts
        let _ = self.conn.execute(
            "DELETE FROM contacts WHERE name LIKE '%∙%' OR name LIKE '%•%' OR name = 'Contacto'",
            [],
        );

        // 2. Find distinct senders that still have 'Contacto' or masked phone sender_name on incoming messages
        let broken_senders: Vec<String> = {
            let mut stmt = self.conn.prepare(
                "SELECT DISTINCT sender FROM messages
                 WHERE from_me = 0
                   AND (sender_name = '' OR sender_name = 'Contacto'
                        OR sender_name LIKE '%∙%' OR sender_name LIKE '%•%'
                        OR sender_name LIKE '%@%')",
            )?;
            let rows = stmt.query_map([], |r| r.get::<_, String>(0))?;
            rows.flatten().collect()
        };

        let mut cache: HashMap<String, String> = HashMap::new();
        for sender in broken_senders {
            // Prefer saved/pushname contact, then any other non-fallback message from same sender, then phone
            let replacement = if let Some((name, _prio)) = self.best_contact_for_jid(&sender) {
                let clean = name.trim();
                if !clean.is_empty() && !is_fallback_name(clean, &sender) {
                    Some(clean.to_owned())
                } else {
                    None
                }
            } else {
                None
            }
            .or_else(|| self.sender_name_from_messages(&sender))
            .or_else(|| self.resolve_phone_for_jid(&sender).map(|p| format_phone_pretty(&p)));

            if let Some(rep) = replacement {
                let n = self.conn.execute(
                    "UPDATE messages SET sender_name = ?2
                     WHERE sender = ?1 AND from_me = 0
                       AND (sender_name = '' OR sender_name = 'Contacto'
                            OR sender_name LIKE '%∙%' OR sender_name LIKE '%•%'
                            OR sender_name LIKE '%@%')",
                    params![sender, rep],
                )?;
                fixed += n;
                cache.insert(sender, rep);
            }
        }
        Ok(fixed)
    }

    pub fn sender_name_from_messages(&self, jid: &str) -> Option<String> {
        let mut cands = vec![jid.to_owned()];
        for alias in self.related_jids(jid) {
            if !cands.contains(&alias) {
                cands.push(alias);
            }
        }
        for c in &cands {
            if let Ok(name) = self.conn.query_row(
                "SELECT sender_name FROM messages
                 WHERE sender = ?1 AND from_me = 0 AND sender_name != ''
                 ORDER BY timestamp DESC LIMIT 1",
                params![c],
                |r| r.get::<_, String>(0),
            ) {
                let trimmed = name.trim();
                if !trimmed.is_empty() && !is_fallback_name(trimmed, c) {
                    return Some(trimmed.to_owned());
                }
            }
        }
        None
    }

    pub fn resolve_mention_label(&self, raw_digits: &str, hint_jid: Option<&str>, me_jids: &[String]) -> Option<String> {
        if raw_digits.len() < 7 || raw_digits.len() > 20 || !raw_digits.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }

        // 1. Check if the mentioned user is ourselves (either our PN or our LID)
        let is_me = me_jids.iter().any(|m| {
            let user = m.split('@').next().unwrap_or(m).split(':').next().unwrap_or("");
            if user == raw_digits {
                return true;
            }
            self.related_jids(m).iter().any(|a| {
                let au = a.split('@').next().unwrap_or(a).split(':').next().unwrap_or("");
                au == raw_digits
            })
        });
        if is_me {
            return Some("Tú".to_owned());
        }

        let mut cands = Vec::with_capacity(3);
        if let Some(h) = hint_jid {
            let norm = if h.contains('@') { h.to_owned() } else { format!("{h}@s.whatsapp.net") };
            cands.push(norm);
        }
        let lid_cand = format!("{raw_digits}@lid");
        if !cands.contains(&lid_cand) {
            cands.push(lid_cand.clone());
        }
        let pn_cand = format!("{raw_digits}@s.whatsapp.net");
        if !cands.contains(&pn_cand) {
            cands.push(pn_cand.clone());
        }

        // 2. Saved contact / pushname in contacts table (checks jid_aliases too)
        for c in &cands {
            if let Some((name, _)) = self.best_contact_for_jid(c) {
                if !name.is_empty() && !is_fallback_name(&name, c) {
                    return Some(name);
                }
            }
        }

        // 3. Pushname observed in group messages
        for c in &cands {
            if let Some(name) = self.sender_name_from_messages(c) {
                return Some(name);
            }
        }

        // 4. Real phone number resolved from LID -> PN mapping
        if let Some(phone) = self.resolve_phone_for_jid(&lid_cand) {
            return Some(phone);
        }

        // 5. If explicitly a PN or plausible phone number length (<= 13 digits), show +digits
        if hint_jid.is_some_and(|h| h.ends_with("@s.whatsapp.net"))
            || (!hint_jid.is_some_and(|h| h.ends_with("@lid")) && raw_digits.len() <= 13)
        {
            return Some(format!("+{raw_digits}"));
        }

        // 6. Unresolved LID (14+ digits with no mapping yet): never display fake LID digits
        Some("Contacto".to_owned())
    }

    pub fn resolve_mentions_in_text(&self, text: &str, mentioned_jids: &[String], me_jids: &[String]) -> String {
        if !text.contains('@') {
            return text.to_owned();
        }

        let bytes = text.as_bytes();
        let len = bytes.len();
        let mut out = String::with_capacity(len + 16);
        let mut i = 0usize;
        let mut changed = false;

        while i < len {
            if bytes[i] == b'@' {
                // Skip if preceded by an identifier/email char (e.g. foo@1234567)
                let prev_ok = i == 0 || {
                    let prev_ch = text[..i].chars().next_back().unwrap_or(' ');
                    !(prev_ch.is_alphanumeric() || matches!(prev_ch, '.' | '_' | '-' | '\u{2068}'))
                };
                if prev_ok {
                    let start = i + 1;
                    let mut end = start;
                    while end < len && bytes[end].is_ascii_digit() {
                        end += 1;
                    }
                    let dlen = end - start;
                    // Must be 7..=20 digits and not followed by an alphanumeric char (e.g. domain/hex)
                    let next_ok = end == len || {
                        let next_ch = text[end..].chars().next().unwrap_or(' ');
                        !next_ch.is_alphanumeric()
                    };
                    if (7..=20).contains(&dlen) && next_ok {
                        let digits = &text[start..end];
                        let hint = mentioned_jids.iter().find(|j| {
                            let u = j.split('@').next().unwrap_or(j).split(':').next().unwrap_or("");
                            u == digits
                        });
                        if let Some(label) = self.resolve_mention_label(digits, hint.map(String::as_str), me_jids) {
                            out.push('\u{2068}');
                            out.push('@');
                            out.push_str(&label);
                            out.push('\u{2069}');
                            i = end;
                            changed = true;
                            continue;
                        }
                    }
                }
            }
            let ch = text[i..].chars().next().unwrap();
            out.push(ch);
            i += ch.len_utf8();
        }

        if changed { out } else { text.to_owned() }
    }

    pub fn fix_raw_mentions(&self, me_jids: &[String]) -> Result<Vec<String>> {
        let mut stmt = self.conn.prepare(
            "SELECT chat_id, id, text FROM messages
             WHERE text LIKE '%@%'
             ORDER BY timestamp DESC
             LIMIT 2500",
        )?;
        let rows: Vec<(String, String, String)> = stmt
            .query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?
            .filter_map(Result::ok)
            .collect();
        drop(stmt);

        let mut touched_chats = Vec::new();
        for (chat_id, msg_id, text) in rows {
            // Fast pre-check: only process messages that have '@' followed by a digit
            let has_at_digit = text
                .as_bytes()
                .windows(2)
                .any(|w| w[0] == b'@' && w[1].is_ascii_digit());
            if !has_at_digit {
                continue;
            }
            let resolved = self.resolve_mentions_in_text(&text, &[], me_jids);
            if resolved != text {
                let _ = self.conn.execute(
                    "UPDATE messages SET text = ?3 WHERE chat_id = ?1 AND id = ?2",
                    params![chat_id, msg_id, resolved],
                );
                let _ = self.conn.execute(
                    "UPDATE chats SET last_message = ?2 WHERE id = ?1 AND last_message = ?3",
                    params![chat_id, resolved, text],
                );
                if !touched_chats.contains(&chat_id) {
                    touched_chats.push(chat_id);
                }
            }
        }
        Ok(touched_chats)
    }

    pub fn resolve_phone_for_jid(&self, jid: &str) -> Option<String> {
        if let Some(pn) = extract_phone_from_pn_jid(jid) {
            return Some(pn);
        }
        if jid.ends_with("@lid") {
            let norm = normalize_jid(jid, "lid");
            if let Ok(pn_jid) = self.conn.query_row(
                "SELECT pn FROM jid_aliases WHERE lid = ?1 LIMIT 1",
                params![norm],
                |r| r.get::<_, String>(0),
            ) {
                return extract_phone_from_pn_jid(&pn_jid);
            }
        }
        None
    }

    pub fn ensure_chat(&self, id: &str, name: Option<&str>, is_group: bool, ts: i64) -> Result<()> {
        if id.ends_with("@newsletter") || id.ends_with("@broadcast") {
            return Ok(());
        }
        let canon = self.canonical_chat_id(id);
        let id = canon.as_str();
        let explicit = name
            .map(str::trim)
            .filter(|n| !n.is_empty() && !is_fallback_name(n, id));

        let resolved_name = self
            .contact_name(id)
            .or_else(|| explicit.map(str::to_owned))
            .or_else(|| self.resolve_phone_for_jid(id))
            .unwrap_or_else(|| pretty_jid(id));

        let existing: Option<String> = self
            .conn
            .query_row("SELECT name FROM chats WHERE id = ?1", params![id], |row| row.get(0))
            .ok();

        if let Some(cur) = existing {
            let new_name = if !is_fallback_name(&resolved_name, id) && is_fallback_name(&cur, id) {
                resolved_name
            } else {
                cur
            };
            self.conn.execute(
                "UPDATE chats
                 SET name = ?2,
                     is_group = CASE WHEN ?3 = 1 THEN 1 ELSE is_group END,
                     last_timestamp = MAX(last_timestamp, ?4)
                 WHERE id = ?1",
                params![id, new_name, is_group as i32, ts],
            )?;
        } else {
            self.conn.execute(
                "INSERT INTO chats (id, name, is_group, last_timestamp)
                 VALUES (?1, ?2, ?3, ?4)",
                params![id, resolved_name, is_group as i32, ts],
            )?;
        }
        Ok(())
    }

    pub fn upsert_message(
        &self,
        msg: &MessageDto,
        raw_proto: Option<&[u8]>,
        poll_state: Option<(&StoredPoll, Option<&[u8]>)>,
        increment_unread: bool,
    ) -> Result<()> {
        let canon_chat_id = self.canonical_chat_id(&msg.chat_id);
        let is_group = canon_chat_id.ends_with("@g.us");
        let chat_name = if !is_group && !msg.from_me && !msg.sender_name.is_empty() {
            Some(msg.sender_name.as_str())
        } else {
            None
        };
        self.ensure_chat(&canon_chat_id, chat_name, is_group, msg.timestamp)?;

        let poll_json = poll_state.and_then(|(p, _)| serde_json::to_string(p).ok());
        let poll_secret = poll_state.and_then(|(_, s)| s);

        let existed = self
            .conn
            .query_row(
                "SELECT 1 FROM messages WHERE chat_id = ?1 AND id = ?2 LIMIT 1",
                params![canon_chat_id, msg.id],
                |_| Ok(()),
            )
            .is_ok();

        // If a delivery/read receipt ALREADY arrived before this outgoing message echo/insert,
        // immediately honor the higher receipt status instead of storing stale "sent".
        let mut effective_status = msg.status.clone();
        if msg.from_me && status_rank(&effective_status) < 3 {
            if let Ok((has_d, has_r)) = self.conn.query_row(
                "SELECT
                    MAX(CASE WHEN delivered_ts IS NOT NULL AND delivered_ts > 0 THEN 1 ELSE 0 END),
                    MAX(CASE WHEN (read_ts IS NOT NULL AND read_ts > 0) OR (played_ts IS NOT NULL AND played_ts > 0) THEN 1 ELSE 0 END)
                 FROM message_receipts
                 WHERE message_id = ?1",
                params![msg.id],
                |r| Ok((r.get::<_, Option<i32>>(0)?.unwrap_or(0) != 0, r.get::<_, Option<i32>>(1)?.unwrap_or(0) != 0)),
            ) {
                if !is_group && has_r && status_rank(&effective_status) < 3 {
                    effective_status = "read".to_owned();
                } else if (has_d || has_r) && status_rank(&effective_status) < 2 {
                    effective_status = "delivered".to_owned();
                }
            }
        }

        self.conn.execute(
            "INSERT INTO messages
                (id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                 quoted_id, quoted_sender, quoted_text, raw_proto,
                 media_path, media_mime, media_filename, media_size, media_duration_secs,
                 is_edited, is_starred, has_media, poll_json, poll_secret,
                 latitude, longitude, location_name, location_address,
                 is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20, ?21, ?22, ?23, ?24, ?25, ?26, ?27, ?28, ?29, ?30, ?31, ?32, ?33, ?34)
             ON CONFLICT(chat_id, id) DO UPDATE SET
                text = CASE WHEN excluded.text != '' THEN excluded.text ELSE messages.text END,
                status = CASE
                    WHEN (CASE excluded.status WHEN 'read' THEN 3 WHEN 'delivered' THEN 2 WHEN 'sent' THEN 1 WHEN 'received' THEN 1 WHEN 'pending' THEN 0 ELSE -1 END)
                       > (CASE messages.status WHEN 'read' THEN 3 WHEN 'delivered' THEN 2 WHEN 'sent' THEN 1 WHEN 'received' THEN 1 WHEN 'pending' THEN 0 ELSE -1 END)
                    THEN excluded.status
                    WHEN messages.status = 'pending' AND excluded.status = 'failed'
                    THEN excluded.status
                    ELSE messages.status
                END,
                raw_proto = COALESCE(excluded.raw_proto, messages.raw_proto),
                media_path = COALESCE(excluded.media_path, messages.media_path),
                media_mime = COALESCE(excluded.media_mime, messages.media_mime),
                media_filename = COALESCE(excluded.media_filename, messages.media_filename),
                media_size = COALESCE(excluded.media_size, messages.media_size),
                media_duration_secs = COALESCE(excluded.media_duration_secs, messages.media_duration_secs),
                is_edited = MAX(messages.is_edited, excluded.is_edited),
                is_starred = MAX(messages.is_starred, excluded.is_starred),
                has_media = MAX(messages.has_media, excluded.has_media),
                poll_json = COALESCE(messages.poll_json, excluded.poll_json),
                poll_secret = COALESCE(excluded.poll_secret, messages.poll_secret),
                latitude = COALESCE(excluded.latitude, messages.latitude),
                longitude = COALESCE(excluded.longitude, messages.longitude),
                location_name = COALESCE(excluded.location_name, messages.location_name),
                location_address = COALESCE(excluded.location_address, messages.location_address),
                is_deleted = MAX(messages.is_deleted, excluded.is_deleted),
                link_title = COALESCE(excluded.link_title, messages.link_title),
                link_description = COALESCE(excluded.link_description, messages.link_description),
                link_url = COALESCE(excluded.link_url, messages.link_url),
                link_thumb_path = COALESCE(excluded.link_thumb_path, messages.link_thumb_path),
                is_view_once = MAX(messages.is_view_once, excluded.is_view_once),
                sticker_audio_path = COALESCE(excluded.sticker_audio_path, messages.sticker_audio_path)",
            params![
                msg.id,
                canon_chat_id,
                msg.sender,
                msg.sender_name,
                msg.from_me as i32,
                msg.timestamp,
                msg.text,
                msg.kind,
                effective_status,
                msg.quoted.as_ref().map(|q| q.id.as_str()),
                msg.quoted.as_ref().map(|q| q.sender_name.as_str()),
                msg.quoted.as_ref().map(|q| q.text.as_str()),
                raw_proto,
                msg.media_path.as_deref(),
                msg.media_mime.as_deref(),
                msg.media_filename.as_deref(),
                msg.media_size.map(|s| s as i64),
                msg.media_duration_secs.map(|d| d as i64),
                msg.is_edited as i32,
                msg.is_starred as i32,
                msg.has_downloadable_media as i32,
                poll_json.as_deref(),
                poll_secret,
                msg.latitude,
                msg.longitude,
                msg.location_name.as_deref(),
                msg.location_address.as_deref(),
                msg.is_deleted as i32,
                msg.link_title.as_deref(),
                msg.link_description.as_deref(),
                msg.link_url.as_deref(),
                msg.link_thumb_path.as_deref(),
                msg.is_view_once as i32,
                msg.sticker_audio_path.as_deref(),
            ],
        )?;

        if msg.from_me {
            let clamped_rt = clamp_read_through_ts(msg.timestamp);
            self.conn.execute(
                "UPDATE chats
                 SET last_message = CASE WHEN ?2 >= last_timestamp THEN ?3 ELSE last_message END,
                     last_from_me = CASE WHEN ?2 >= last_timestamp THEN 1 ELSE last_from_me END,
                     last_status = CASE
                         WHEN ?2 > last_timestamp THEN ?4
                         WHEN ?2 = last_timestamp AND (
                             (CASE ?4 WHEN 'read' THEN 3 WHEN 'delivered' THEN 2 WHEN 'sent' THEN 1 WHEN 'pending' THEN 0 ELSE -1 END)
                             > (CASE last_status WHEN 'read' THEN 3 WHEN 'delivered' THEN 2 WHEN 'sent' THEN 1 WHEN 'pending' THEN 0 ELSE -1 END)
                         ) THEN ?4
                         ELSE last_status
                     END,
                     last_timestamp = MAX(last_timestamp, ?2),
                     read_through = MAX(read_through, ?5),
                     unread_count = CASE WHEN ?2 >= last_timestamp THEN 0 ELSE unread_count END
                 WHERE id = ?1",
                params![canon_chat_id, msg.timestamp, msg.text, effective_status, clamped_rt],
            )?;
        } else {
            let now_ts = current_unix_secs();
            let is_fresh_live = now_ts > 0 && now_ts.saturating_sub(msg.timestamp) <= 300;
            let force_inc = if increment_unread && !existed && is_fresh_live { 1i32 } else { 0i32 };
            let cond_inc = if increment_unread && !existed && !is_fresh_live { 1i32 } else { 0i32 };
            self.conn.execute(
                "UPDATE chats
                 SET last_message = CASE WHEN ?2 >= last_timestamp THEN ?3 ELSE last_message END,
                     last_from_me = CASE WHEN ?2 >= last_timestamp THEN 0 ELSE last_from_me END,
                     last_status = CASE WHEN ?2 >= last_timestamp THEN ?5 ELSE last_status END,
                     last_timestamp = MAX(last_timestamp, ?2),
                     unread_count = CASE
                         WHEN ?4 = 1 THEN unread_count + 1
                         WHEN ?6 = 1 AND ?2 > read_through THEN unread_count + 1
                         ELSE unread_count
                     END
                 WHERE id = ?1",
                params![canon_chat_id, msg.timestamp, msg.text, force_inc, msg.status, cond_inc],
            )?;
        }
        Ok(())
    }

    pub fn set_pinned_message(
        &self,
        chat_id: &str,
        message_id: &str,
        preview: &str,
        sender_name: &str,
        expires_at: i64,
    ) -> Result<()> {
        let chat_id = self.canonical_chat_id(chat_id);
        self.conn.execute(
            "INSERT INTO pinned_messages (chat_id, message_id, preview, sender_name, expires_at)
             VALUES (?1, ?2, ?3, ?4, ?5)
             ON CONFLICT(chat_id) DO UPDATE SET
               message_id = excluded.message_id,
               preview = excluded.preview,
               sender_name = excluded.sender_name,
               expires_at = excluded.expires_at",
            params![chat_id, message_id, preview, sender_name, expires_at],
        )?;
        Ok(())
    }

    pub fn clear_pinned_message(&self, chat_id: &str) -> Result<()> {
        let chat_id = self.canonical_chat_id(chat_id);
        self.conn.execute(
            "DELETE FROM pinned_messages WHERE chat_id = ?1",
            params![chat_id],
        )?;
        Ok(())
    }

    pub fn get_pinned_message(&self, chat_id: &str) -> Option<(String, String, String)> {
        let chat_id = self.canonical_chat_id(chat_id);
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_secs() as i64)
            .unwrap_or(0);
        let res: Option<(String, String, String, i64)> = self
            .conn
            .query_row(
                "SELECT message_id, preview, sender_name, expires_at FROM pinned_messages WHERE chat_id = ?1",
                params![chat_id],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
            )
            .ok();
        match res {
            Some((mid, prev, sender, exp)) if exp == 0 || exp > now => Some((mid, prev, sender)),
            Some(_) => {
                let _ = self.clear_pinned_message(&chat_id);
                None
            }
            None => None,
        }
    }

    pub fn toggle_star(&self, chat_id: &str, message_id: &str) -> Result<Option<MessageDto>> {
        self.conn.execute(
            "UPDATE messages SET is_starred = CASE WHEN is_starred = 1 THEN 0 ELSE 1 END
             WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, message_id],
        )?;
        self.get_message(chat_id, message_id)
    }

    pub fn set_star(&self, chat_id: &str, message_id: &str, starred: bool) -> Result<Option<MessageDto>> {
        let mut candidates = vec![chat_id.to_owned()];
        for alias in self.related_jids(chat_id) {
            if !candidates.contains(&alias) {
                candidates.push(alias);
            }
        }
        let val = if starred { 1 } else { 0 };
        for cid in &candidates {
            let rows = self.conn.execute(
                "UPDATE messages SET is_starred = ?3 WHERE chat_id = ?1 AND id = ?2",
                params![cid, message_id, val],
            )?;
            if rows > 0 {
                return self.get_message(cid, message_id);
            }
        }
        // Fallback: match by message id alone if chat JID format differed
        let rows = self.conn.execute(
            "UPDATE messages SET is_starred = ?2 WHERE id = ?1",
            params![message_id, val],
        )?;
        if rows > 0 {
            if let Ok(found_chat) = self.conn.query_row(
                "SELECT chat_id FROM messages WHERE id = ?1 LIMIT 1",
                params![message_id],
                |row| row.get::<_, String>(0),
            ) {
                return self.get_message(&found_chat, message_id);
            }
        }
        Ok(None)
    }

    pub fn list_starred(&self, limit: usize) -> Result<Vec<MessageDto>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                    quoted_id, quoted_sender, quoted_text,
                    media_path, media_mime, media_filename, media_size, media_duration_secs,
                    is_edited, is_starred, has_media, poll_json,
                    latitude, longitude, location_name, location_address,
                    is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path
             FROM messages
             WHERE is_starred = 1
             ORDER BY timestamp DESC
             LIMIT ?1",
        )?;
        let iter = stmt.query_map(params![limit as i64], row_to_message)?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn upsert_message_receipt(
        &self,
        chat_id: &str,
        message_id: &str,
        user_jid: &str,
        delivered_ts: Option<i64>,
        read_ts: Option<i64>,
        played_ts: Option<i64>,
    ) -> Result<()> {
        let user = normalize_jid(user_jid, "s.whatsapp.net");
        if chat_id.is_empty() || message_id.is_empty() || user.is_empty() || user == "me" {
            return Ok(());
        }
        let resolved_chat = self.resolve_existing_chat_id(chat_id);
        let d_ts = delivered_ts.filter(|&v| v > 0);
        let r_ts = read_ts.filter(|&v| v > 0);
        let p_ts = played_ts.filter(|&v| v > 0);
        if d_ts.is_none() && r_ts.is_none() && p_ts.is_none() {
            return Ok(());
        }
        self.conn.execute(
            "INSERT INTO message_receipts (chat_id, message_id, user_jid, delivered_ts, read_ts, played_ts)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6)
             ON CONFLICT(chat_id, message_id, user_jid) DO UPDATE SET
                delivered_ts = COALESCE(
                    CASE WHEN excluded.delivered_ts IS NOT NULL AND (message_receipts.delivered_ts IS NULL OR excluded.delivered_ts < message_receipts.delivered_ts)
                         THEN excluded.delivered_ts ELSE message_receipts.delivered_ts END,
                    excluded.delivered_ts
                ),
                read_ts = COALESCE(
                    CASE WHEN excluded.read_ts IS NOT NULL AND (message_receipts.read_ts IS NULL OR excluded.read_ts < message_receipts.read_ts)
                         THEN excluded.read_ts ELSE message_receipts.read_ts END,
                    excluded.read_ts
                ),
                played_ts = COALESCE(
                    CASE WHEN excluded.played_ts IS NOT NULL AND (message_receipts.played_ts IS NULL OR excluded.played_ts < message_receipts.played_ts)
                         THEN excluded.played_ts ELSE message_receipts.played_ts END,
                    excluded.played_ts
                )",
            params![resolved_chat, message_id, user, d_ts, r_ts, p_ts],
        )?;
        Ok(())
    }

    pub fn list_message_receipts(&self, chat_id: &str, message_id: &str) -> Result<Vec<MessageReceiptDto>> {
        let ids = self.related_chat_ids(chat_id);
        let mut raw_rows: Vec<(String, Option<i64>, Option<i64>, Option<i64>)> = Vec::new();
        for cid in ids {
            let mut stmt = self.conn.prepare(
                "SELECT user_jid, delivered_ts, read_ts, played_ts
                 FROM message_receipts
                 WHERE chat_id = ?1 AND message_id = ?2",
            )?;
            let iter = stmt.query_map(params![cid, message_id], |row| {
                Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?))
            })?;
            for item in iter {
                raw_rows.push(item?);
            }
        }

        // Merge any LID + PN duplicate entries for the same participant
        let mut merged: HashMap<String, (Option<i64>, Option<i64>, Option<i64>)> = HashMap::new();
        for (uid, d, r, p) in raw_rows {
            let canonical = if uid.ends_with("@lid") {
                self.related_jids(&uid)
                    .into_iter()
                    .find(|a| a.ends_with("@s.whatsapp.net"))
                    .unwrap_or(uid)
            } else {
                uid
            };
            let entry = merged.entry(canonical).or_insert((None, None, None));
            if let Some(v) = d {
                entry.0 = Some(entry.0.map_or(v, |cur| cur.min(v)));
            }
            if let Some(v) = r {
                entry.1 = Some(entry.1.map_or(v, |cur| cur.min(v)));
            }
            if let Some(v) = p {
                entry.2 = Some(entry.2.map_or(v, |cur| cur.min(v)));
            }
        }

        let mut out: Vec<MessageReceiptDto> = merged
            .into_iter()
            .map(|(user_jid, (delivered_ts, read_ts, played_ts))| {
                let name = self
                    .contact_name(&user_jid)
                    .or_else(|| self.resolve_phone_for_jid(&user_jid))
                    .unwrap_or_else(|| pretty_jid(&user_jid));
                MessageReceiptDto {
                    user_jid,
                    name,
                    delivered_ts,
                    read_ts,
                    played_ts,
                }
            })
            .collect();

        out.sort_by(|a, b| {
            let a_rank = if a.played_ts.is_some() { 3 } else if a.read_ts.is_some() { 2 } else { 1 };
            let b_rank = if b.played_ts.is_some() { 3 } else if b.read_ts.is_some() { 2 } else { 1 };
            b_rank
                .cmp(&a_rank)
                .then_with(|| {
                    let a_ts = a.played_ts.or(a.read_ts).or(a.delivered_ts).unwrap_or(0);
                    let b_ts = b.played_ts.or(b.read_ts).or(b.delivered_ts).unwrap_or(0);
                    b_ts.cmp(&a_ts)
                })
                .then_with(|| a.name.to_lowercase().cmp(&b.name.to_lowercase()))
        });
        Ok(out)
    }

    pub fn upsert_call(&self, entry: &CallEntryDto) -> Result<()> {
        self.conn.execute(
            "INSERT INTO calls (id, chat_id, peer_name, is_video, is_incoming, outcome, timestamp, duration_secs)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
             ON CONFLICT(id) DO UPDATE SET
                peer_name = CASE WHEN excluded.peer_name != '' THEN excluded.peer_name ELSE calls.peer_name END,
                outcome = excluded.outcome,
                duration_secs = MAX(calls.duration_secs, excluded.duration_secs)",
            params![
                entry.id,
                entry.chat_id,
                entry.peer_name,
                entry.is_video as i32,
                entry.is_incoming as i32,
                entry.outcome,
                entry.timestamp,
                entry.duration_secs as i64,
            ],
        )?;
        Ok(())
    }

    pub fn list_calls(&self, limit: usize) -> Result<Vec<CallEntryDto>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, chat_id, peer_name, is_video, is_incoming, outcome, timestamp, duration_secs
             FROM calls
             ORDER BY timestamp DESC
             LIMIT ?1",
        )?;
        let iter = stmt.query_map(params![limit as i64], |row| {
            Ok(CallEntryDto {
                id: row.get(0)?,
                chat_id: row.get(1)?,
                peer_name: row.get(2)?,
                is_video: row.get::<_, i32>(3)? != 0,
                is_incoming: row.get::<_, i32>(4)? != 0,
                outcome: row.get(5)?,
                timestamp: row.get(6)?,
                duration_secs: row.get::<_, i64>(7)?.max(0) as u32,
            })
        })?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn clear_chat(&self, chat_id: &str) -> Result<Option<ChatDto>> {
        self.conn.execute("DELETE FROM messages WHERE chat_id = ?1", params![chat_id])?;
        self.conn.execute("DELETE FROM reactions WHERE chat_id = ?1", params![chat_id])?;
        self.conn.execute("DELETE FROM message_receipts WHERE chat_id = ?1", params![chat_id])?;
        self.conn.execute(
            "UPDATE chats SET last_message = '', last_from_me = 0, last_status = '', unread_count = 0 WHERE id = ?1",
            params![chat_id],
        )?;
        self.get_chat(chat_id)
    }

    pub fn clear_chat_up_to(
        &self,
        raw_chat_id: &str,
        cutoff_ts: Option<i64>,
        delete_starred: bool,
    ) -> Result<Option<ChatDto>> {
        let canon = self.canonical_chat_id(raw_chat_id);
        let ids = self.related_chat_ids(&canon);
        let mut any_exists = false;
        for cid in &ids {
            if self
                .conn
                .query_row("SELECT 1 FROM chats WHERE id = ?1 LIMIT 1", params![cid], |_| Ok(()))
                .is_ok()
            {
                any_exists = true;
            }
            match (cutoff_ts, delete_starred) {
                (Some(ts), true) => {
                    self.conn.execute(
                        "DELETE FROM reactions WHERE chat_id = ?1 AND message_id IN (SELECT id FROM messages WHERE chat_id = ?1 AND timestamp <= ?2)",
                        params![cid, ts],
                    )?;
                    self.conn.execute(
                        "DELETE FROM message_receipts WHERE chat_id = ?1 AND message_id IN (SELECT id FROM messages WHERE chat_id = ?1 AND timestamp <= ?2)",
                        params![cid, ts],
                    )?;
                    self.conn.execute(
                        "DELETE FROM messages WHERE chat_id = ?1 AND timestamp <= ?2",
                        params![cid, ts],
                    )?;
                }
                (Some(ts), false) => {
                    self.conn.execute(
                        "DELETE FROM reactions WHERE chat_id = ?1 AND message_id IN (SELECT id FROM messages WHERE chat_id = ?1 AND timestamp <= ?2 AND is_starred = 0)",
                        params![cid, ts],
                    )?;
                    self.conn.execute(
                        "DELETE FROM message_receipts WHERE chat_id = ?1 AND message_id IN (SELECT id FROM messages WHERE chat_id = ?1 AND timestamp <= ?2 AND is_starred = 0)",
                        params![cid, ts],
                    )?;
                    self.conn.execute(
                        "DELETE FROM messages WHERE chat_id = ?1 AND timestamp <= ?2 AND is_starred = 0",
                        params![cid, ts],
                    )?;
                }
                (None, true) => {
                    self.conn.execute("DELETE FROM reactions WHERE chat_id = ?1", params![cid])?;
                    self.conn.execute("DELETE FROM message_receipts WHERE chat_id = ?1", params![cid])?;
                    self.conn.execute("DELETE FROM messages WHERE chat_id = ?1", params![cid])?;
                }
                (None, false) => {
                    self.conn.execute(
                        "DELETE FROM reactions WHERE chat_id = ?1 AND message_id IN (SELECT id FROM messages WHERE chat_id = ?1 AND is_starred = 0)",
                        params![cid],
                    )?;
                    self.conn.execute(
                        "DELETE FROM message_receipts WHERE chat_id = ?1 AND message_id IN (SELECT id FROM messages WHERE chat_id = ?1 AND is_starred = 0)",
                        params![cid],
                    )?;
                    self.conn.execute(
                        "DELETE FROM messages WHERE chat_id = ?1 AND is_starred = 0",
                        params![cid],
                    )?;
                }
            }
        }
        if !any_exists {
            return Ok(None);
        }
        self.refresh_chat_preview(&canon)?;
        self.get_chat(&canon)
    }

    /// Deletes messages up to `cutoff_ts` and removes the chat row completely if no newer messages remain.
    /// Returns `Ok((deleted_completely, updated_chat_if_kept))`.
    pub fn delete_chat_up_to(
        &self,
        raw_chat_id: &str,
        cutoff_ts: Option<i64>,
    ) -> Result<(bool, Option<ChatDto>)> {
        let canon = self.canonical_chat_id(raw_chat_id);
        let ids = self.related_chat_ids(&canon);
        let mut existed = false;
        let mut has_newer_chat_activity = false;

        for cid in &ids {
            if let Ok(last_ts) = self.conn.query_row(
                "SELECT last_timestamp FROM chats WHERE id = ?1",
                params![cid],
                |r| r.get::<_, i64>(0),
            ) {
                existed = true;
                if let Some(ts) = cutoff_ts {
                    if last_ts > ts {
                        has_newer_chat_activity = true;
                    }
                }
            }
            if let Some(ts) = cutoff_ts {
                self.conn.execute(
                    "DELETE FROM reactions WHERE chat_id = ?1 AND message_id IN (SELECT id FROM messages WHERE chat_id = ?1 AND timestamp <= ?2)",
                    params![cid, ts],
                )?;
                self.conn.execute(
                    "DELETE FROM message_receipts WHERE chat_id = ?1 AND message_id IN (SELECT id FROM messages WHERE chat_id = ?1 AND timestamp <= ?2)",
                    params![cid, ts],
                )?;
                self.conn.execute(
                    "DELETE FROM messages WHERE chat_id = ?1 AND timestamp <= ?2",
                    params![cid, ts],
                )?;
            } else {
                self.conn.execute("DELETE FROM reactions WHERE chat_id = ?1", params![cid])?;
                self.conn.execute("DELETE FROM message_receipts WHERE chat_id = ?1", params![cid])?;
                self.conn.execute("DELETE FROM messages WHERE chat_id = ?1", params![cid])?;
            }
        }

        if !existed {
            return Ok((false, None));
        }

        // Check if any message newer than cutoff_ts remains in any alias of this chat
        let mut remaining_msgs: i64 = 0;
        for cid in &ids {
            let cnt: i64 = self
                .conn
                .query_row(
                    "SELECT COUNT(*) FROM messages WHERE chat_id = ?1",
                    params![cid],
                    |r| r.get(0),
                )
                .unwrap_or(0);
            remaining_msgs += cnt;
        }

        if remaining_msgs > 0 || has_newer_chat_activity {
            self.refresh_chat_preview(&canon)?;
            return Ok((false, self.get_chat(&canon)?));
        }

        for cid in &ids {
            let _ = self.conn.execute("DELETE FROM chats WHERE id = ?1", params![cid]);
        }
        Ok((true, None))
    }

    fn refresh_chat_preview(&self, chat_id: &str) -> Result<()> {
        let latest: Option<(String, i64, i32, String)> = self
            .conn
            .query_row(
                "SELECT text, timestamp, from_me, status FROM messages
                 WHERE chat_id = ?1
                 ORDER BY timestamp DESC, rowid DESC
                 LIMIT 1",
                params![chat_id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )
            .ok();
        if let Some((text, ts, from_me, status)) = latest {
            self.conn.execute(
                "UPDATE chats SET last_message = ?2, last_timestamp = ?3, last_from_me = ?4, last_status = ?5 WHERE id = ?1",
                params![chat_id, text, ts, from_me, status],
            )?;
        } else {
            self.conn.execute(
                "UPDATE chats SET last_message = '', last_from_me = 0, last_status = '', unread_count = 0 WHERE id = ?1",
                params![chat_id],
            )?;
        }
        Ok(())
    }

    pub fn get_chat_disappearing_secs(&self, chat_id: &str) -> u32 {
        let cid = self.canonical_chat_id(chat_id);
        self.conn
            .query_row(
                "SELECT disappearing_secs FROM chats WHERE id = ?1",
                params![cid],
                |row| row.get::<_, i64>(0),
            )
            .ok()
            .map(|v| v.max(0) as u32)
            .unwrap_or(0)
    }

    pub fn set_disappearing(&self, chat_id: &str, secs: u32) -> Result<Option<ChatDto>> {
        let cid = self.canonical_chat_id(chat_id);
        self.conn.execute(
            "UPDATE chats SET disappearing_secs = ?2 WHERE id = ?1",
            params![cid, secs as i64],
        )?;
        self.get_chat(&cid)
    }

    pub fn set_blocked(&self, chat_id: &str, blocked: bool) -> Result<Option<ChatDto>> {
        self.conn.execute(
            "UPDATE chats SET is_blocked = ?2 WHERE id = ?1",
            params![chat_id, blocked as i32],
        )?;
        self.get_chat(chat_id)
    }

    pub fn get_poll_secret_and_sender(
        &self,
        chat_id: &str,
        message_id: &str,
    ) -> Option<(Vec<u8>, String)> {
        let mut target_chats = vec![chat_id.to_owned()];
        target_chats.extend(self.related_jids(chat_id));
        for cid in target_chats {
            if let Ok((Some(secret), sender)) = self.conn.query_row(
                "SELECT poll_secret, sender FROM messages WHERE chat_id = ?1 AND id = ?2",
                params![cid, message_id],
                |r| Ok((r.get::<_, Option<Vec<u8>>>(0)?, r.get::<_, String>(1)?)),
            ) {
                if !secret.is_empty() {
                    return Some((secret, sender));
                }
            }
        }
        None
    }

    pub fn apply_poll_vote_hashes(
        &self,
        chat_id: &str,
        message_id: &str,
        voter_key: &str,
        option_hashes: &[Vec<u8>],
    ) -> Result<Option<MessageDto>> {
        let mut target_chats = vec![chat_id.to_owned()];
        target_chats.extend(self.related_jids(chat_id));
        let mut found: Option<(String, String)> = None;
        for cid in target_chats {
            if let Ok(Some(json)) = self.conn.query_row(
                "SELECT poll_json FROM messages WHERE chat_id = ?1 AND id = ?2",
                params![cid, message_id],
                |r| r.get::<_, Option<String>>(0),
            ) {
                found = Some((cid, json));
                break;
            }
        }
        let Some((resolved_chat, json)) = found else {
            return Ok(None);
        };
        let mut stored: StoredPoll = serde_json::from_str(&json)?;
        let mut chosen: Vec<usize> = Vec::new();
        for (idx, opt_name) in stored.options.iter().enumerate() {
            let digest = Sha256::digest(opt_name.as_bytes());
            if option_hashes.iter().any(|h| h.as_slice() == digest.as_slice()) {
                chosen.push(idx);
            }
        }
        if chosen.is_empty() {
            stored.votes.remove(voter_key);
        } else {
            stored.votes.insert(voter_key.to_owned(), chosen);
        }
        let new_json = serde_json::to_string(&stored)?;
        self.conn.execute(
            "UPDATE messages SET poll_json = ?3 WHERE chat_id = ?1 AND id = ?2",
            params![resolved_chat, message_id, new_json],
        )?;
        self.get_message(&resolved_chat, message_id)
    }

    pub fn toggle_my_poll_vote(
        &self,
        chat_id: &str,
        message_id: &str,
        option_index: usize,
    ) -> Result<Option<(MessageDto, Vec<String>, Option<Vec<u8>>, String)>> {
        let row: Option<(Option<String>, Option<Vec<u8>>, String)> = match self.conn.query_row(
            "SELECT poll_json, poll_secret, sender FROM messages WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, message_id],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
        ) {
            Ok(v) => Some(v),
            Err(rusqlite::Error::QueryReturnedNoRows) => None,
            Err(e) => return Err(e.into()),
        };

        let Some((Some(json), secret, sender)) = row else {
            return Ok(None);
        };
        let mut stored: StoredPoll = serde_json::from_str(&json)?;
        if option_index >= stored.options.len() {
            return Ok(None);
        }

        let entry = stored.votes.entry("me".to_owned()).or_default();
        if stored.allow_multiple {
            if let Some(pos) = entry.iter().position(|&x| x == option_index) {
                entry.remove(pos);
            } else {
                entry.push(option_index);
                entry.sort_unstable();
            }
        } else if entry.len() == 1 && entry[0] == option_index {
            entry.clear();
        } else {
            entry.clear();
            entry.push(option_index);
        }

        let selected_names: Vec<String> = entry
            .iter()
            .filter_map(|&idx| stored.options.get(idx).cloned())
            .collect();

        let updated_json = serde_json::to_string(&stored)?;
        self.conn.execute(
            "UPDATE messages SET poll_json = ?3 WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, message_id, updated_json],
        )?;

        let Some(updated_msg) = self.get_message(chat_id, message_id)? else {
            return Ok(None);
        };
        Ok(Some((updated_msg, selected_names, secret, sender)))
    }

    pub fn get_raw_proto(&self, chat_id: &str, id: &str) -> Result<Option<Vec<u8>>> {
        let res = self.conn.query_row(
            "SELECT raw_proto FROM messages WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, id],
            |row| row.get::<_, Option<Vec<u8>>>(0),
        );
        match res {
            Ok(bytes) => Ok(bytes),
            Err(rusqlite::Error::QueryReturnedNoRows) => Ok(None),
            Err(e) => Err(e.into()),
        }
    }

    pub fn set_media_path(&self, chat_id: &str, id: &str, path: &str) -> Result<Option<MessageDto>> {
        self.conn.execute(
            "UPDATE messages SET media_path = ?3 WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, id, path],
        )?;
        self.get_message(chat_id, id)
    }

    pub fn set_sent_media_meta(
        &self,
        chat_id: &str,
        id: &str,
        path: &str,
        mime: &str,
        size: u64,
        duration_secs: Option<u32>,
    ) -> Result<Option<MessageDto>> {
        self.conn.execute(
            "UPDATE messages
             SET media_path = ?3,
                 media_mime = ?4,
                 media_size = ?5,
                 media_duration_secs = COALESCE(?6, media_duration_secs)
             WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, id, path, mime, size as i64, duration_secs.map(|d| d as i64)],
        )?;
        self.get_message(chat_id, id)
    }

    /// Upgrades an existing parent message's downloadable media payload when a WhatsApp
    /// HD / original dual-upload child stanza arrives for it.
    pub fn upgrade_dual_upload_media(
        &self,
        chat_id: &str,
        parent_id: &str,
        raw_proto: &[u8],
        media_size: Option<u64>,
        media_path: Option<&str>,
    ) -> Result<Option<MessageDto>> {
        if parent_id.is_empty() {
            return Ok(None);
        }
        let canon = self.canonical_chat_id(chat_id);
        let related = self.related_chat_ids(&canon);
        let mut target_chat: Option<String> = None;
        for cid in &related {
            let exists: Option<i64> = self
                .conn
                .query_row(
                    "SELECT 1 FROM messages WHERE chat_id = ?1 AND id = ?2 LIMIT 1",
                    params![cid, parent_id],
                    |r| r.get(0),
                )
                .ok();
            if exists.is_some() {
                target_chat = Some(cid.clone());
                break;
            }
        }
        let Some(cid) = target_chat else {
            return Ok(None);
        };
        self.conn.execute(
            "UPDATE messages
             SET raw_proto = ?3,
                 media_size = COALESCE(?4, media_size),
                 media_path = COALESCE(?5, media_path),
                 has_media = 1
             WHERE chat_id = ?1 AND id = ?2",
            params![cid, parent_id, raw_proto, media_size.map(|s| s as i64), media_path],
        )?;
        self.get_message(&cid, parent_id)
    }

    /// Returns existing rows whose `raw_proto` contains protobuf field 91 (`associated_child_message`,
    /// wire tag `0xDA 0x05`) so startup migration can deduplicate historical HD dual-upload copies.
    pub fn list_dual_upload_candidates(
        &self,
    ) -> Result<Vec<(String, String, Option<String>, Option<u64>, Vec<u8>)>> {
        let mut stmt = self.conn.prepare(
            "SELECT chat_id, id, media_path, media_size, raw_proto
             FROM messages
             WHERE raw_proto IS NOT NULL AND instr(raw_proto, X'DA05') > 0",
        )?;
        let rows = stmt
            .query_map([], |r| {
                let sz: Option<i64> = r.get(3)?;
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, Option<String>>(2)?,
                    sz.map(|v| v.max(0) as u64),
                    r.get::<_, Vec<u8>>(4)?,
                ))
            })?
            .filter_map(|r| r.ok())
            .collect();
        Ok(rows)
    }

    /// Merges a duplicate HD dual-upload child row into its parent message and deletes the child row.
    /// Returns `Ok(true)` if the duplicate row was merged and deleted.
    pub fn remove_duplicate_dual_upload_row(
        &self,
        chat_id: &str,
        child_id: &str,
        parent_id: &str,
        upgrade_raw: Option<&[u8]>,
        child_size: Option<u64>,
        child_media_path: Option<&str>,
    ) -> Result<bool> {
        if parent_id.is_empty() || child_id == parent_id {
            return Ok(false);
        }
        let existing_parent: Option<(Option<String>, Option<i64>)> = self
            .conn
            .query_row(
                "SELECT media_path, media_size FROM messages WHERE chat_id = ?1 AND id = ?2",
                params![chat_id, parent_id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .ok();
        let Some((parent_path, parent_size)) = existing_parent else {
            return Ok(false);
        };
        let keep_child_path = match (&parent_path, child_media_path) {
            (_, None) => None,
            (None, Some(cp)) => Some(cp),
            (Some(_), Some(cp)) => {
                if child_size.unwrap_or(0) > parent_size.unwrap_or(0).max(0) as u64
                    && std::path::Path::new(cp).exists()
                {
                    Some(cp)
                } else {
                    None
                }
            }
        };
        if upgrade_raw.is_some() || keep_child_path.is_some() {
            let _ = self.conn.execute(
                "UPDATE messages
                 SET raw_proto = COALESCE(?3, raw_proto),
                     media_size = COALESCE(?4, media_size),
                     media_path = COALESCE(?5, media_path),
                     has_media = 1
                 WHERE chat_id = ?1 AND id = ?2",
                params![
                    chat_id,
                    parent_id,
                    upgrade_raw,
                    child_size.map(|s| s as i64),
                    keep_child_path
                ],
            );
        }
        self.conn.execute(
            "DELETE FROM messages WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, child_id],
        )?;
        self.conn.execute(
            "DELETE FROM reactions WHERE chat_id = ?1 AND message_id = ?2",
            params![chat_id, child_id],
        )?;
        let _ = self.refresh_chat_preview(chat_id);
        Ok(true)
    }

    pub fn set_media_and_sticker_audio(
        &self,
        chat_id: &str,
        id: &str,
        path: &str,
        sticker_audio_path: Option<&str>,
    ) -> Result<Option<MessageDto>> {
        self.conn.execute(
            "UPDATE messages
             SET media_path = ?3,
                 sticker_audio_path = COALESCE(?4, sticker_audio_path)
             WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, id, path, sticker_audio_path],
        )?;
        self.get_message(chat_id, id)
    }

    pub fn set_chat_avatar(&self, chat_id: &str, avatar_path: &str) -> Result<Option<ChatDto>> {
        self.conn.execute(
            "UPDATE chats SET avatar_path = ?2 WHERE id = ?1",
            params![chat_id, avatar_path],
        )?;
        self.get_chat(chat_id)
    }

    pub fn upsert_group_member_count(&self, chat_id: &str, member_count: u32) -> Result<()> {
        if chat_id.is_empty() || member_count == 0 {
            return Ok(());
        }
        let cid = self.canonical_chat_id(chat_id);
        self.conn.execute(
            "INSERT INTO group_meta (chat_id, member_count) VALUES (?1, ?2)
             ON CONFLICT(chat_id) DO UPDATE SET member_count = excluded.member_count",
            params![cid, member_count as i64],
        )?;
        Ok(())
    }

    pub fn get_group_member_count(&self, chat_id: &str) -> Option<u32> {
        let cid = self.canonical_chat_id(chat_id);
        if let Ok(cnt) = self.conn.query_row(
            "SELECT member_count FROM group_meta WHERE chat_id = ?1",
            params![cid],
            |r| r.get::<_, i64>(0),
        ) {
            if cnt > 0 {
                return Some(cnt as u32);
            }
        }
        if let Ok(cnt) = self.conn.query_row(
            "SELECT COUNT(*) FROM group_members WHERE chat_id = ?1",
            params![cid],
            |r| r.get::<_, i64>(0),
        ) {
            if cnt >= 2 {
                return Some(cnt as u32);
            }
        }
        None
    }

    pub fn count_message_receipt_totals(
        &self,
        chat_id: &str,
        message_id: &str,
        me_jids: &[String],
    ) -> (usize, usize) {
        let ids = self.related_chat_ids(chat_id);
        let mut all_users: HashSet<String> = HashSet::new();
        let mut read_users: HashSet<String> = HashSet::new();
        for cid in ids {
            let Ok(mut stmt) = self.conn.prepare(
                "SELECT user_jid, read_ts, played_ts FROM message_receipts
                 WHERE chat_id = ?1 AND message_id = ?2",
            ) else {
                continue;
            };
            let Ok(rows) = stmt.query_map(params![cid, message_id], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, Option<i64>>(1)?,
                    r.get::<_, Option<i64>>(2)?,
                ))
            }) else {
                continue;
            };
            for (uid, rd_ts, pl_ts) in rows.flatten() {
                if me_jids.iter().any(|m| m == &uid) {
                    continue;
                }
                let canonical = if uid.ends_with("@lid") {
                    self.related_jids(&uid)
                        .into_iter()
                        .find(|a| a.ends_with("@s.whatsapp.net"))
                        .unwrap_or(uid)
                } else {
                    uid
                };
                if me_jids.iter().any(|m| m == &canonical) {
                    continue;
                }
                if rd_ts.is_some_and(|v| v > 0) || pl_ts.is_some_and(|v| v > 0) {
                    read_users.insert(canonical.clone());
                }
                all_users.insert(canonical);
            }
        }
        (all_users.len(), read_users.len())
    }

    pub fn promote_message_status(&self, chat_id: &str, id: &str, status: &str) -> Result<Option<MessageDto>> {
        let target_rank = status_rank(status);
        let existing = self.find_outgoing_message(chat_id, id)?;
        if let Some(ref msg) = existing {
            if status_rank(&msg.status) >= target_rank {
                return Ok(None);
            }
            return self.update_message_status(&msg.chat_id, id, status);
        }
        self.update_message_status(chat_id, id, status)
    }

    fn find_outgoing_message(&self, chat_id: &str, id: &str) -> Result<Option<MessageDto>> {
        if let Some(m) = self.get_message(chat_id, id)? {
            return Ok(Some(m));
        }
        for alias in self.related_jids(chat_id) {
            if let Some(m) = self.get_message(&alias, id)? {
                return Ok(Some(m));
            }
        }
        // Fallback: receipts can arrive with an unmapped @lid before lid_pn sync completes
        if let Ok(found_chat) = self.conn.query_row(
            "SELECT chat_id FROM messages WHERE id = ?1 AND from_me = 1 LIMIT 1",
            params![id],
            |r| r.get::<_, String>(0),
        ) {
            return self.get_message(&found_chat, id);
        }
        Ok(None)
    }

    pub fn repair_statuses_from_receipts(&self, me_jids: &[String]) -> Result<usize> {
        // 1. Upgrade outgoing messages stuck at 'sent'/'pending' that already have receipts in message_receipts
        let candidates: Vec<(String, String, bool, bool)> = {
            let mut stmt = self.conn.prepare(
                "SELECT m.chat_id, m.id,
                        MAX(CASE WHEN r.delivered_ts IS NOT NULL AND r.delivered_ts > 0 THEN 1 ELSE 0 END) AS has_d,
                        MAX(CASE WHEN (r.read_ts IS NOT NULL AND r.read_ts > 0) OR (r.played_ts IS NOT NULL AND r.played_ts > 0) THEN 1 ELSE 0 END) AS has_r
                 FROM messages m
                 JOIN message_receipts r ON r.message_id = m.id
                 WHERE m.from_me = 1
                   AND m.status IN ('sent', 'pending')
                 GROUP BY m.chat_id, m.id",
            )?;
            let rows = stmt.query_map([], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, i32>(2)? != 0,
                    r.get::<_, i32>(3)? != 0,
                ))
            })?;
            rows.flatten().collect()
        };

        let mut fixed = 0usize;
        for (chat_id, msg_id, has_d, has_r) in candidates {
            let is_group = chat_id.ends_with("@g.us");
            let new_status = if is_group {
                if has_r {
                    let (total_r, read_r) = self.count_message_receipt_totals(&chat_id, &msg_id, me_jids);
                    let meta_others = self
                        .get_group_member_count(&chat_id)
                        .filter(|&n| n >= 2)
                        .map(|n| (n - 1) as usize)
                        .unwrap_or(0);
                    let expected_others = meta_others.max(total_r);
                    if expected_others > 0 && read_r >= expected_others {
                        "read"
                    } else {
                        "delivered"
                    }
                } else if has_d {
                    "delivered"
                } else {
                    continue;
                }
            } else if has_r {
                "read"
            } else if has_d {
                "delivered"
            } else {
                continue;
            };
            let n = self.conn.execute(
                "UPDATE messages SET status = ?3 WHERE chat_id = ?1 AND id = ?2",
                params![chat_id, msg_id, new_status],
            )?;
            fixed += n;
        }

        // 2. Sync chats.last_status with the actual newest message status for every chat where last_from_me = 1
        let synced = self.conn.execute(
            "UPDATE chats
             SET last_status = COALESCE(
                 (SELECT m.status FROM messages m WHERE m.chat_id = chats.id ORDER BY m.timestamp DESC, m.rowid DESC LIMIT 1),
                 last_status
             )
             WHERE last_from_me = 1
               AND EXISTS (SELECT 1 FROM messages m WHERE m.chat_id = chats.id)
               AND last_status != (SELECT m.status FROM messages m WHERE m.chat_id = chats.id ORDER BY m.timestamp DESC, m.rowid DESC LIMIT 1)",
            [],
        )?;
        Ok(fixed + synced)
    }

    pub fn repair_group_read_statuses(&self, me_jids: &[String]) -> Result<usize> {
        let candidates: Vec<(String, String)> = {
            let mut stmt = self.conn.prepare(
                "SELECT m.chat_id, m.id
                 FROM messages m
                 WHERE m.from_me = 1
                   AND m.status = 'read'
                   AND m.chat_id LIKE '%@g.us'
                   AND EXISTS (
                       SELECT 1 FROM message_receipts r
                       WHERE r.chat_id = m.chat_id AND r.message_id = m.id
                   )",
            )?;
            let rows = stmt.query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))?;
            rows.flatten().collect()
        };

        let mut fixed = 0usize;
        let mut touched_chats: HashSet<String> = HashSet::new();
        for (chat_id, msg_id) in candidates {
            let (total_r, read_r) = self.count_message_receipt_totals(&chat_id, &msg_id, me_jids);
            let meta_others = self
                .get_group_member_count(&chat_id)
                .filter(|&n| n >= 2)
                .map(|n| (n - 1) as usize)
                .unwrap_or(0);
            let expected_others = meta_others.max(total_r);
            if expected_others == 0 {
                continue;
            }
            if read_r < expected_others {
                let _ = self.conn.execute(
                    "UPDATE messages SET status = 'delivered' WHERE chat_id = ?1 AND id = ?2",
                    params![chat_id, msg_id],
                );
                touched_chats.insert(chat_id);
                fixed += 1;
            }
        }

        for cid in touched_chats {
            let latest_status: Option<String> = self
                .conn
                .query_row(
                    "SELECT status FROM messages WHERE chat_id = ?1 ORDER BY timestamp DESC, rowid DESC LIMIT 1",
                    params![cid],
                    |r| r.get(0),
                )
                .ok();
            if let Some(st) = latest_status {
                let _ = self.conn.execute(
                    "UPDATE chats SET last_status = ?2 WHERE id = ?1 AND last_from_me = 1",
                    params![cid, st],
                );
            }
        }

        Ok(fixed)
    }

    pub fn update_message_status(&self, chat_id: &str, id: &str, status: &str) -> Result<Option<MessageDto>> {
        let mut target_chat = chat_id.to_owned();
        let mut updated_rows = self.conn.execute(
            "UPDATE messages SET status = ?3 WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, id, status],
        )?;
        if updated_rows == 0 {
            for alias in self.related_jids(chat_id) {
                updated_rows = self.conn.execute(
                    "UPDATE messages SET status = ?3 WHERE chat_id = ?1 AND id = ?2",
                    params![alias, id, status],
                )?;
                if updated_rows > 0 {
                    target_chat = alias;
                    break;
                }
            }
        }
        if updated_rows == 0 {
            if let Ok(found_chat) = self.conn.query_row(
                "SELECT chat_id FROM messages WHERE id = ?1 AND from_me = 1 LIMIT 1",
                params![id],
                |r| r.get::<_, String>(0),
            ) {
                updated_rows = self.conn.execute(
                    "UPDATE messages SET status = ?3 WHERE chat_id = ?1 AND id = ?2",
                    params![found_chat, id, status],
                )?;
                if updated_rows > 0 {
                    target_chat = found_chat;
                }
            }
        }
        if updated_rows > 0 {
            // Keep chats.last_status in sync whenever this message is the latest in the chat
            let _ = self.conn.execute(
                "UPDATE chats
                 SET last_status = ?2
                 WHERE id = ?1
                   AND last_from_me = 1
                   AND (
                       (SELECT m.id FROM messages m WHERE m.chat_id = chats.id ORDER BY m.timestamp DESC, m.rowid DESC LIMIT 1) = ?3
                       OR EXISTS (
                           SELECT 1 FROM messages m
                           WHERE m.chat_id = chats.id AND m.id = ?3 AND m.timestamp >= chats.last_timestamp
                       )
                   )",
                params![target_chat, status, id],
            );
        }
        self.get_message(&target_chat, id)
    }

    pub fn edit_message(&self, chat_id: &str, id: &str, new_text: &str) -> Result<Option<MessageDto>> {
        let mut target_chat = self.canonical_chat_id(chat_id);
        let mut updated = self.conn.execute(
            "UPDATE messages
             SET text = ?3,
                 is_edited = 1
             WHERE chat_id = ?1 AND id = ?2",
            params![target_chat, id, new_text],
        )?;
        if updated == 0 {
            for alias in self.related_jids(&target_chat) {
                updated = self.conn.execute(
                    "UPDATE messages
                     SET text = ?3,
                         is_edited = 1
                     WHERE chat_id = ?1 AND id = ?2",
                    params![alias, id, new_text],
                )?;
                if updated > 0 {
                    target_chat = alias;
                    break;
                }
            }
        }
        if updated > 0 {
            let _ = self.conn.execute(
                "UPDATE chats
                 SET last_message = ?2
                 WHERE id = ?1
                   AND EXISTS (
                       SELECT 1 FROM messages m
                       WHERE m.chat_id = chats.id AND m.id = ?3 AND m.timestamp >= chats.last_timestamp
                   )",
                params![target_chat, new_text, id],
            );
        }
        self.get_message(&target_chat, id)
    }

    pub fn mark_message_deleted(&self, chat_id: &str, id: &str) -> Result<Option<MessageDto>> {
        let mut target_chat = self.canonical_chat_id(chat_id);
        let revoked_text = "🚫 Mensaje eliminado";
        let sql = "UPDATE messages
             SET text = ?3,
                 kind = 'text',
                 is_deleted = 1,
                 raw_proto = NULL,
                 media_path = NULL,
                 media_mime = NULL,
                 media_filename = NULL,
                 media_size = NULL,
                 media_duration_secs = NULL,
                 has_media = 0,
                 poll_json = NULL,
                 poll_secret = NULL,
                 latitude = NULL,
                 longitude = NULL,
                 location_name = NULL,
                 location_address = NULL,
                 link_title = NULL,
                 link_description = NULL,
                 link_url = NULL,
                 link_thumb_path = NULL,
                 sticker_audio_path = NULL
             WHERE chat_id = ?1 AND id = ?2";
        let mut updated = self.conn.execute(sql, params![target_chat, id, revoked_text])?;
        if updated == 0 {
            for alias in self.related_jids(&target_chat) {
                updated = self.conn.execute(sql, params![alias, id, revoked_text])?;
                if updated > 0 {
                    target_chat = alias;
                    break;
                }
            }
        }
        if updated > 0 {
            let _ = self.conn.execute(
                "UPDATE chats
                 SET last_message = ?2
                 WHERE id = ?1
                   AND EXISTS (
                       SELECT 1 FROM messages m
                       WHERE m.chat_id = chats.id AND m.id = ?3 AND m.timestamp >= chats.last_timestamp
                   )",
                params![target_chat, revoked_text, id],
            );
            self.get_message(&target_chat, id)
        } else {
            Ok(None)
        }
    }

    pub fn delete_message(&self, chat_id: &str, id: &str) -> Result<bool> {
        let rows = self.conn.execute(
            "DELETE FROM messages WHERE chat_id = ?1 AND id = ?2",
            params![chat_id, id],
        )?;
        self.conn.execute(
            "DELETE FROM reactions WHERE chat_id = ?1 AND message_id = ?2",
            params![chat_id, id],
        )?;
        Ok(rows > 0)
    }

    pub fn set_reaction(
        &self,
        chat_id: &str,
        message_id: &str,
        sender: &str,
        from_me: bool,
        emoji: &str,
    ) -> Result<Option<MessageDto>> {
        if from_me {
            self.conn.execute(
                "DELETE FROM reactions WHERE chat_id = ?1 AND message_id = ?2 AND from_me = 1",
                params![chat_id, message_id],
            )?;
        } else {
            self.conn.execute(
                "DELETE FROM reactions WHERE chat_id = ?1 AND message_id = ?2 AND sender = ?3",
                params![chat_id, message_id, sender],
            )?;
            for alias in self.related_jids(sender) {
                let _ = self.conn.execute(
                    "DELETE FROM reactions WHERE chat_id = ?1 AND message_id = ?2 AND sender = ?3",
                    params![chat_id, message_id, alias],
                );
            }
        }
        if !emoji.is_empty() {
            self.conn.execute(
                "INSERT INTO reactions (chat_id, message_id, sender, from_me, emoji)
                 VALUES (?1, ?2, ?3, ?4, ?5)
                 ON CONFLICT(chat_id, message_id, sender) DO UPDATE SET emoji = excluded.emoji",
                params![chat_id, message_id, sender, from_me as i32, emoji],
            )?;
        }
        self.get_message(chat_id, message_id)
    }

    pub fn resolve_existing_chat_id(&self, chat_id: &str) -> String {
        let canon = self.canonical_chat_id(chat_id);
        if self.get_chat(&canon).ok().flatten().is_some() {
            return canon;
        }
        if canon != chat_id && self.get_chat(chat_id).ok().flatten().is_some() {
            return chat_id.to_owned();
        }
        for alias in self.related_jids(chat_id) {
            if self.get_chat(&alias).ok().flatten().is_some() {
                return alias;
            }
        }
        canon
    }

    pub fn recent_incoming_message_ids(&self, chat_id: &str, limit: usize) -> Result<Vec<(String, String)>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, sender FROM messages
             WHERE chat_id = ?1 AND from_me = 0
             ORDER BY timestamp DESC
             LIMIT ?2",
        )?;
        let iter = stmt.query_map(params![chat_id, limit as i64], |row| {
            Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
        })?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn list_contacts(&self, limit: usize) -> Result<Vec<ContactDto>> {
        let mut stmt = self.conn.prepare(
            "SELECT jid, name FROM contacts
             WHERE jid LIKE '%@s.whatsapp.net' AND name != ''
             ORDER BY priority DESC, name COLLATE NOCASE ASC
             LIMIT ?1",
        )?;
        let iter = stmt.query_map(params![limit as i64], |row| {
            Ok(ContactDto {
                jid: row.get(0)?,
                name: row.get(1)?,
            })
        })?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn mark_read(&self, chat_id: &str) -> Result<Option<ChatDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let max_sane = clamp_read_through_ts(i64::MAX);
        for cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute(
                "UPDATE chats
                 SET unread_count = 0,
                     read_through = MIN(
                         ?2,
                         MAX(
                             read_through,
                             MAX(
                                 MIN(last_timestamp, ?2),
                                 COALESCE((SELECT MAX(timestamp) FROM messages WHERE chat_id = ?1 AND timestamp <= ?2), 0)
                             )
                         )
                     )
                 WHERE id = ?1",
                params![cid, max_sane],
            );
        }
        self.get_chat(&resolved)
    }

    pub fn mark_read_through(&self, chat_id: &str, through_ts: i64) -> Result<Option<ChatDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let safe_ts = clamp_read_through_ts(through_ts);
        for cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute(
                "UPDATE chats
                 SET read_through = MAX(read_through, ?2),
                     unread_count = MIN(
                         unread_count,
                         (SELECT COUNT(*) FROM messages
                          WHERE chat_id = ?1 AND from_me = 0
                            AND timestamp > MAX(chats.read_through, ?2))
                     )
                 WHERE id = ?1",
                params![cid, safe_ts],
            );
        }
        self.get_chat(&resolved)
    }

    pub fn mark_read_to(&self, chat_id: &str, msg_id: &str) -> Result<Option<ChatDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let mut found: Option<(String, i64, i64)> = None;
        for cid in self.related_chat_ids(&resolved) {
            if let Ok((ts, rowid)) = self.conn.query_row(
                "SELECT timestamp, rowid FROM messages WHERE chat_id = ?1 AND id = ?2 LIMIT 1",
                params![cid, msg_id],
                |row| Ok((row.get::<_, i64>(0)?, row.get::<_, i64>(1)?)),
            ) {
                found = Some((cid, ts, rowid));
                break;
            }
        }
        let Some((cid, msg_ts, msg_rowid)) = found else {
            return Ok(None);
        };
        let remaining: i64 = self
            .conn
            .query_row(
                "SELECT COUNT(*) FROM messages
                 WHERE chat_id = ?1 AND from_me = 0
                   AND (timestamp > ?2 OR (timestamp = ?2 AND rowid > ?3))",
                params![cid, msg_ts, msg_rowid],
                |row| row.get(0),
            )
            .unwrap_or(0);
        let safe_ts = clamp_read_through_ts(msg_ts);
        for alias_cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute(
                "UPDATE chats
                 SET read_through = MAX(read_through, ?2),
                     unread_count = MIN(unread_count, ?3)
                 WHERE id = ?1",
                params![alias_cid, safe_ts, remaining.max(0)],
            );
        }
        self.get_chat(&resolved)
    }

    pub fn set_unread_count(&self, chat_id: &str, unread: u32, latest_ts: i64) -> Result<Option<ChatDto>> {
        if unread == 0 {
            return self.mark_read_through(chat_id, latest_ts);
        }
        let resolved = self.resolve_existing_chat_id(chat_id);
        for cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute(
                "UPDATE chats SET unread_count = ?2 WHERE id = ?1",
                params![cid, unread],
            );
        }
        self.get_chat(&resolved)
    }

    pub fn mark_unread(&self, chat_id: &str) -> Result<Option<ChatDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        for cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute(
                "UPDATE chats SET unread_count = MAX(unread_count, 1) WHERE id = ?1",
                params![cid],
            );
        }
        self.get_chat(&resolved)
    }

    pub fn set_chat_about(&self, chat_id: &str, about: Option<&str>) -> Result<()> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let clean = about.map(str::trim).filter(|s| !s.is_empty());
        for cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute(
                "UPDATE chats SET about = ?2 WHERE id = ?1",
                params![cid, clean],
            );
        }
        Ok(())
    }

    pub fn get_chat_about(&self, chat_id: &str) -> Option<String> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        self.conn
            .query_row("SELECT about FROM chats WHERE id = ?1", params![resolved], |row| {
                row.get::<_, Option<String>>(0)
            })
            .ok()
            .flatten()
    }

    pub fn replace_group_members(&self, chat_id: &str, members: &[(String, bool)]) -> Result<()> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        self.with_transaction(|archive| {
            archive.conn.execute(
                "DELETE FROM group_members WHERE chat_id = ?1",
                params![resolved],
            )?;
            let mut stmt = archive.conn.prepare(
                "INSERT OR REPLACE INTO group_members (chat_id, member_jid, is_admin) VALUES (?1, ?2, ?3)",
            )?;
            for (jid, is_admin) in members {
                let _ = stmt.execute(params![resolved, jid, *is_admin as i32]);
            }
            Ok(())
        })
    }

    pub fn list_common_groups(&self, contact_jid: &str) -> Result<Vec<ChatDto>> {
        let mut candidates = vec![contact_jid.to_owned()];
        for alias in self.related_jids(contact_jid) {
            if !candidates.contains(&alias) {
                candidates.push(alias);
            }
        }
        let mut group_ids: Vec<String> = Vec::new();
        for member in &candidates {
            let mut stmt = self.conn.prepare(
                "SELECT DISTINCT chat_id FROM group_members WHERE member_jid = ?1
                 UNION
                 SELECT DISTINCT chat_id FROM messages WHERE sender = ?1 AND chat_id LIKE '%@g.us'",
            )?;
            let rows = stmt.query_map(params![member], |r| r.get::<_, String>(0))?;
            for r in rows.flatten() {
                if !group_ids.contains(&r) {
                    group_ids.push(r);
                }
            }
        }
        let mut out = Vec::new();
        for gid in group_ids {
            if let Ok(Some(chat)) = self.get_chat(&gid) {
                if chat.is_group {
                    out.push(chat);
                }
            }
        }
        out.sort_by(|a, b| b.last_timestamp.cmp(&a.last_timestamp));
        Ok(out)
    }

    pub fn get_chat_stats(&self, chat_id: &str) -> Result<(u64, u64, u64)> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let msg_count: i64 = self
            .conn
            .query_row(
                "SELECT COUNT(*) FROM messages WHERE chat_id = ?1",
                params![resolved],
                |r| r.get(0),
            )
            .unwrap_or(0);
        let mut stmt = self.conn.prepare(
            "SELECT media_path, media_size FROM messages
             WHERE chat_id = ?1 AND (media_path IS NOT NULL OR has_media = 1)",
        )?;
        let rows = stmt.query_map(params![resolved], |r| {
            Ok((r.get::<_, Option<String>>(0)?, r.get::<_, Option<i64>>(1)?))
        })?;
        let mut media_count: u64 = 0;
        let mut media_bytes: u64 = 0;
        for row in rows.flatten() {
            media_count += 1;
            if let Some(p) = row.0 {
                if let Ok(meta) = std::fs::metadata(&p) {
                    media_bytes += meta.len();
                    continue;
                }
            }
            if let Some(sz) = row.1 {
                if sz > 0 {
                    media_bytes += sz as u64;
                }
            }
        }
        Ok((msg_count.max(0) as u64, media_count, media_bytes))
    }

    pub fn list_chat_media(&self, chat_id: &str, limit: usize) -> Result<Vec<MessageDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let mut stmt = self.conn.prepare(
            "SELECT id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                    quoted_id, quoted_sender, quoted_text,
                    media_path, media_mime, media_filename, media_size, media_duration_secs,
                    is_edited, is_starred, has_media, poll_json,
                    latitude, longitude, location_name, location_address,
                    is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path
             FROM messages
             WHERE chat_id = ?1 AND is_deleted = 0 AND kind IN ('image', 'video', 'gif')
             ORDER BY timestamp DESC
             LIMIT ?2",
        )?;
        let iter = stmt.query_map(params![resolved, limit as i64], row_to_message)?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn list_chat_docs(&self, chat_id: &str, limit: usize) -> Result<Vec<MessageDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let mut stmt = self.conn.prepare(
            "SELECT id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                    quoted_id, quoted_sender, quoted_text,
                    media_path, media_mime, media_filename, media_size, media_duration_secs,
                    is_edited, is_starred, has_media, poll_json,
                    latitude, longitude, location_name, location_address,
                    is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path
             FROM messages
             WHERE chat_id = ?1 AND is_deleted = 0 AND kind IN ('document', 'audio')
             ORDER BY timestamp DESC
             LIMIT ?2",
        )?;
        let iter = stmt.query_map(params![resolved, limit as i64], row_to_message)?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn list_chat_links(&self, chat_id: &str, limit: usize) -> Result<Vec<MessageDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let mut stmt = self.conn.prepare(
            "SELECT id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                    quoted_id, quoted_sender, quoted_text,
                    media_path, media_mime, media_filename, media_size, media_duration_secs,
                    is_edited, is_starred, has_media, poll_json,
                    latitude, longitude, location_name, location_address,
                    is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path
             FROM messages
             WHERE chat_id = ?1 AND is_deleted = 0
               AND (link_url IS NOT NULL
                    OR text LIKE '%http://%' COLLATE NOCASE
                    OR text LIKE '%https://%' COLLATE NOCASE
                    OR text LIKE '%www.%' COLLATE NOCASE)
             ORDER BY timestamp DESC
             LIMIT ?2",
        )?;
        let iter = stmt.query_map(params![resolved, limit as i64], row_to_message)?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn clear_cached_media_paths(&self, cache_root: &Path) -> Result<()> {
        let prefix = cache_root.to_string_lossy().to_lowercase();
        let mut stmt = self.conn.prepare(
            "SELECT chat_id, id, media_path, link_thumb_path, sticker_audio_path FROM messages
             WHERE media_path IS NOT NULL OR link_thumb_path IS NOT NULL OR sticker_audio_path IS NOT NULL",
        )?;
        let rows: Vec<(String, String, Option<String>, Option<String>, Option<String>)> = stmt
            .query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)))?
            .flatten()
            .collect();
        drop(stmt);

        self.with_transaction(|archive| {
            for (cid, mid, mp, ltp, sap) in rows {
                let clear_mp = mp
                    .as_deref()
                    .is_some_and(|p| p.to_lowercase().starts_with(&prefix) || !Path::new(p).exists());
                let clear_ltp = ltp
                    .as_deref()
                    .is_some_and(|p| p.to_lowercase().starts_with(&prefix) || !Path::new(p).exists());
                let clear_sap = sap
                    .as_deref()
                    .is_some_and(|p| p.to_lowercase().starts_with(&prefix) || !Path::new(p).exists());
                if clear_mp || clear_ltp || clear_sap {
                    let _ = archive.conn.execute(
                        "UPDATE messages
                         SET media_path = CASE WHEN ?3 = 1 THEN NULL ELSE media_path END,
                             link_thumb_path = CASE WHEN ?4 = 1 THEN NULL ELSE link_thumb_path END,
                             sticker_audio_path = CASE WHEN ?5 = 1 THEN NULL ELSE sticker_audio_path END
                         WHERE chat_id = ?1 AND id = ?2",
                        params![cid, mid, clear_mp as i32, clear_ltp as i32, clear_sap as i32],
                    );
                }
            }
            let _ = archive.conn.execute("UPDATE chats SET avatar_path = NULL", []);
            let _ = archive.conn.execute("UPDATE statuses SET media_path = NULL", []);
            Ok(())
        })
    }

    pub fn set_pinned(&self, chat_id: &str, pinned: bool) -> Result<Option<ChatDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        for cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute("UPDATE chats SET is_pinned = ?2 WHERE id = ?1", params![cid, pinned as i32]);
        }
        self.get_chat(&resolved)
    }

    pub fn set_archived(&self, chat_id: &str, archived: bool) -> Result<Option<ChatDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        for cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute("UPDATE chats SET is_archived = ?2 WHERE id = ?1", params![cid, archived as i32]);
        }
        self.get_chat(&resolved)
    }

    pub fn set_muted(&self, chat_id: &str, muted: bool) -> Result<Option<ChatDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        for cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute("UPDATE chats SET is_muted = ?2 WHERE id = ?1", params![cid, muted as i32]);
        }
        self.get_chat(&resolved)
    }

    pub fn set_favorite(&self, chat_id: &str, favorite: bool) -> Result<Option<ChatDto>> {
        if chat_id.ends_with("@newsletter") || chat_id.ends_with("@broadcast") {
            return Ok(None);
        }
        let resolved = self.resolve_existing_chat_id(chat_id);
        for cid in self.related_chat_ids(&resolved) {
            let _ = self.conn.execute(
                "UPDATE chats SET is_favorite = ?2 WHERE id = ?1",
                params![cid, favorite as i32],
            );
        }
        self.get_chat(&resolved)
    }

    pub fn apply_phone_favorites(&self, raw_ids: &[String]) -> Result<()> {
        let mut canon_set = Vec::new();
        for raw in raw_ids {
            if raw.ends_with("@newsletter") || raw.ends_with("@broadcast") {
                continue;
            }
            let c = self.canonical_chat_id(raw);
            if !c.is_empty() && !canon_set.contains(&c) {
                canon_set.push(c);
            }
        }
        let _ = self.conn.execute("UPDATE chats SET is_favorite = 0", []);
        for cid in &canon_set {
            for alias in self.related_chat_ids(cid) {
                let _ = self.conn.execute(
                    "UPDATE chats SET is_favorite = 1 WHERE id = ?1",
                    params![alias],
                );
            }
        }
        Ok(())
    }

    pub fn list_favorite_chat_ids(&self) -> Result<Vec<String>> {
        let mut stmt = self.conn.prepare(
            "SELECT id FROM chats
             WHERE is_favorite = 1 AND id NOT LIKE '%@newsletter' AND id NOT LIKE '%@broadcast'
             ORDER BY is_pinned DESC, last_timestamp DESC",
        )?;
        let rows = stmt
            .query_map([], |r| r.get::<_, String>(0))?
            .flatten()
            .collect();
        Ok(rows)
    }

    pub fn set_chat_name(&self, chat_id: &str, name: &str) -> Result<Option<ChatDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let clean = name.trim();
        if !clean.is_empty() {
            let _ = self.upsert_contact_with_priority(&resolved, clean, 3);
            for cid in self.related_chat_ids(&resolved) {
                let _ = self.conn.execute(
                    "UPDATE chats SET name = ?2 WHERE id = ?1",
                    params![cid, clean],
                );
            }
        }
        self.get_chat(&resolved)
    }

    pub fn get_oldest_message_anchor(&self, chat_id: &str) -> Option<(String, bool, i64)> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        self.conn
            .query_row(
                "SELECT id, from_me, timestamp FROM messages
                 WHERE chat_id = ?1
                 ORDER BY timestamp ASC, rowid ASC
                 LIMIT 1",
                params![resolved],
                |r| Ok((r.get::<_, String>(0)?, r.get::<_, i32>(1)? != 0, r.get::<_, i64>(2)?)),
            )
            .ok()
    }

    pub fn get_latest_message_timestamp(&self, chat_id: &str) -> i64 {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let msg_ts: i64 = self
            .conn
            .query_row(
                "SELECT COALESCE(MAX(timestamp), 0) FROM messages WHERE chat_id = ?1",
                params![resolved],
                |r| r.get(0),
            )
            .unwrap_or(0);
        if msg_ts > 0 {
            return msg_ts;
        }
        self.conn
            .query_row(
                "SELECT COALESCE(last_timestamp, 0) FROM chats WHERE id = ?1",
                params![resolved],
                |r| r.get(0),
            )
            .unwrap_or(0)
    }

    pub fn delete_chat_completely(&self, chat_id: &str) -> Result<bool> {
        let canon = self.canonical_chat_id(chat_id);
        let mut deleted = false;
        for cid in self.related_chat_ids(&canon) {
            let _ = self.conn.execute("DELETE FROM messages WHERE chat_id = ?1", params![cid]);
            let _ = self.conn.execute("DELETE FROM reactions WHERE chat_id = ?1", params![cid]);
            let _ = self.conn.execute("DELETE FROM message_receipts WHERE chat_id = ?1", params![cid]);
            let _ = self.conn.execute("DELETE FROM pinned_messages WHERE chat_id = ?1", params![cid]);
            let _ = self.conn.execute("DELETE FROM group_members WHERE chat_id = ?1", params![cid]);
            let _ = self.conn.execute("DELETE FROM group_meta WHERE chat_id = ?1", params![cid]);
            let n = self.conn.execute("DELETE FROM chats WHERE id = ?1", params![cid])?;
            if n > 0 {
                deleted = true;
            }
        }
        Ok(deleted)
    }

    pub fn export_all_chat_messages(&self, chat_id: &str) -> Result<Vec<MessageDto>> {
        let resolved = self.resolve_existing_chat_id(chat_id);
        let mut stmt = self.conn.prepare(
            "SELECT id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                    quoted_id, quoted_sender, quoted_text,
                    media_path, media_mime, media_filename, media_size, media_duration_secs,
                    is_edited, is_starred, has_media, poll_json,
                    latitude, longitude, location_name, location_address,
                    is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path
             FROM messages
             WHERE chat_id = ?1 AND is_deleted = 0
             ORDER BY timestamp ASC, rowid ASC",
        )?;
        let iter = stmt.query_map(params![resolved], row_to_message)?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn get_chat(&self, chat_id: &str) -> Result<Option<ChatDto>> {
        let mut stmt = self.conn.prepare(
            "SELECT c.id, c.name, c.is_group, c.last_message, c.last_timestamp, c.unread_count,
                    c.is_pinned, c.is_archived, c.is_muted, c.avatar_path, c.disappearing_secs,
                    c.is_blocked, c.last_from_me, c.last_status, ja.pn,
                    CASE WHEN c.is_group = 1 AND c.last_from_me = 0 THEN (
                        SELECT COALESCE(
                            (SELECT CASE WHEN ct.priority >= 3 THEN ct.name ELSE '~' || ct.name END
                             FROM contacts ct
                             WHERE ct.jid = m.sender AND ct.name != '' AND ct.name != 'Contacto'
                               AND ct.name NOT LIKE '%∙%' AND ct.name NOT LIKE '%•%' LIMIT 1),
                            (SELECT CASE WHEN ct2.priority >= 3 THEN ct2.name ELSE '~' || ct2.name END
                             FROM jid_aliases a JOIN contacts ct2 ON ct2.jid = a.pn
                             WHERE a.lid = m.sender AND ct2.name != '' AND ct2.name != 'Contacto'
                               AND ct2.name NOT LIKE '%∙%' AND ct2.name NOT LIKE '%•%' LIMIT 1),
                            CASE WHEN m.sender_name != '' AND m.sender_name != 'Contacto'
                                  AND m.sender_name NOT LIKE '%∙%' AND m.sender_name NOT LIKE '%•%'
                                  AND m.sender_name NOT LIKE '%@%'
                                 THEN CASE WHEN m.sender_name LIKE '+%' THEN m.sender_name ELSE '~' || m.sender_name END
                                 ELSE NULL END,
                            (SELECT '+' || substr(a2.pn, 1, instr(a2.pn, '@') - 1)
                             FROM jid_aliases a2 WHERE a2.lid = m.sender AND instr(a2.pn, '@') > 1 LIMIT 1),
                            ''
                        )
                        FROM messages m
                        WHERE m.chat_id = c.id AND m.from_me = 0
                        ORDER BY m.timestamp DESC, m.rowid DESC
                        LIMIT 1
                    ) ELSE '' END AS last_sender_name,
                    c.is_favorite
             FROM chats c
             LEFT JOIN jid_aliases ja ON ja.lid = c.id
             WHERE c.id = ?1",
        )?;
        let mut rows = stmt.query(params![chat_id])?;
        if let Some(row) = rows.next()? {
            Ok(Some(row_to_chat(row)?))
        } else {
            Ok(None)
        }
    }

    pub fn list_chats(&self) -> Result<Vec<ChatDto>> {
        let mut stmt = self.conn.prepare(
            "SELECT c.id, c.name, c.is_group, c.last_message, c.last_timestamp, c.unread_count,
                    c.is_pinned, c.is_archived, c.is_muted, c.avatar_path, c.disappearing_secs,
                    c.is_blocked, c.last_from_me, c.last_status, ja.pn,
                    CASE WHEN c.is_group = 1 AND c.last_from_me = 0 THEN (
                        SELECT COALESCE(
                            (SELECT CASE WHEN ct.priority >= 3 THEN ct.name ELSE '~' || ct.name END
                             FROM contacts ct
                             WHERE ct.jid = m.sender AND ct.name != '' AND ct.name != 'Contacto'
                               AND ct.name NOT LIKE '%∙%' AND ct.name NOT LIKE '%•%' LIMIT 1),
                            (SELECT CASE WHEN ct2.priority >= 3 THEN ct2.name ELSE '~' || ct2.name END
                             FROM jid_aliases a JOIN contacts ct2 ON ct2.jid = a.pn
                             WHERE a.lid = m.sender AND ct2.name != '' AND ct2.name != 'Contacto'
                               AND ct2.name NOT LIKE '%∙%' AND ct2.name NOT LIKE '%•%' LIMIT 1),
                            CASE WHEN m.sender_name != '' AND m.sender_name != 'Contacto'
                                  AND m.sender_name NOT LIKE '%∙%' AND m.sender_name NOT LIKE '%•%'
                                  AND m.sender_name NOT LIKE '%@%'
                                 THEN CASE WHEN m.sender_name LIKE '+%' THEN m.sender_name ELSE '~' || m.sender_name END
                                 ELSE NULL END,
                            (SELECT '+' || substr(a2.pn, 1, instr(a2.pn, '@') - 1)
                             FROM jid_aliases a2 WHERE a2.lid = m.sender AND instr(a2.pn, '@') > 1 LIMIT 1),
                            ''
                        )
                        FROM messages m
                        WHERE m.chat_id = c.id AND m.from_me = 0
                        ORDER BY m.timestamp DESC, m.rowid DESC
                        LIMIT 1
                    ) ELSE '' END AS last_sender_name,
                    c.is_favorite
             FROM chats c
             LEFT JOIN jid_aliases ja ON ja.lid = c.id
             WHERE c.id NOT LIKE '%@newsletter' AND c.id NOT LIKE '%@broadcast'
             ORDER BY c.is_pinned DESC, c.last_timestamp DESC
             LIMIT 350",
        )?;
        let iter = stmt.query_map([], row_to_chat)?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn update_raw_proto(&self, chat_id: &str, id: &str, raw: &[u8]) {
        let cid = self.canonical_chat_id(chat_id);
        let _ = self.conn.execute(
            "UPDATE messages SET raw_proto = ?1 WHERE chat_id = ?2 AND id = ?3",
            params![raw, cid, id],
        );
    }

    pub fn set_message_link_preview(
        &self,
        chat_id: &str,
        id: &str,
        url: &str,
        title: Option<&str>,
        description: Option<&str>,
    ) -> Result<Option<MessageDto>> {
        let cid = self.canonical_chat_id(chat_id);
        self.conn.execute(
            "UPDATE messages SET link_url = ?3, link_title = COALESCE(?4, link_title), link_description = COALESCE(?5, link_description)
             WHERE chat_id = ?1 AND id = ?2",
            params![cid, id, url, title, description],
        )?;
        self.get_message(&cid, id)
    }

    pub fn get_quote_source(&self, chat_id: &str, id: &str) -> Option<(String, bool, Option<Vec<u8>>)> {
        let mut ids = vec![chat_id.to_owned()];
        for alias in self.related_jids(chat_id) {
            if !ids.contains(&alias) {
                ids.push(alias);
            }
        }
        for cid in ids {
            if let Ok(res) = self.conn.query_row(
                "SELECT sender, from_me, raw_proto FROM messages WHERE chat_id = ?1 AND id = ?2",
                params![cid, id],
                |row| {
                    let sender: String = row.get(0)?;
                    let from_me: i64 = row.get(1)?;
                    let raw: Option<Vec<u8>> = row.get(2)?;
                    Ok((sender, from_me != 0, raw))
                },
            ) {
                return Some(res);
            }
        }
        None
    }

    pub fn get_message(&self, chat_id: &str, id: &str) -> Result<Option<MessageDto>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                    quoted_id, quoted_sender, quoted_text,
                    media_path, media_mime, media_filename, media_size, media_duration_secs,
                    is_edited, is_starred, has_media, poll_json,
                    latitude, longitude, location_name, location_address,
                    is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path
             FROM messages WHERE chat_id = ?1 AND id = ?2",
        )?;
        let mut rows = stmt.query(params![chat_id, id])?;
        if let Some(row) = rows.next()? {
            let mut msg = row_to_message(row)?;
            drop(rows);
            drop(stmt);
            if !msg.from_me && msg.chat_id.ends_with("@g.us") {
                let mut cache = HashMap::new();
                msg.sender_name = self.format_group_sender_name(&msg.sender, &msg.sender_name, &mut cache);
            }
            msg.reactions = self.reactions_for(chat_id, id)?;
            Ok(Some(msg))
        } else {
            Ok(None)
        }
    }

    pub fn oldest_message_anchor(&self, chat_id: &str) -> Option<(String, bool, i64, String)> {
        let mut ids = vec![chat_id.to_owned()];
        for alias in self.related_jids(chat_id) {
            if !ids.contains(&alias) {
                ids.push(alias);
            }
        }
        let mut best: Option<(String, bool, i64, String)> = None;
        for cid in &ids {
            if let Ok(row) = self.conn.query_row(
                "SELECT id, from_me, timestamp, chat_id FROM messages
                 WHERE chat_id = ?1
                 ORDER BY timestamp ASC, rowid ASC
                 LIMIT 1",
                params![cid],
                |r| {
                    Ok((
                        r.get::<_, String>(0)?,
                        r.get::<_, i32>(1)? != 0,
                        r.get::<_, i64>(2)?,
                        r.get::<_, String>(3)?,
                    ))
                },
            ) {
                best = match best {
                    Some(cur) if cur.2 <= row.2 => Some(cur),
                    _ => Some(row),
                };
            }
        }
        best
    }

    pub fn related_chat_ids(&self, chat_id: &str) -> Vec<String> {
        let mut ids = vec![chat_id.to_owned()];
        for alias in self.related_jids(chat_id) {
            if !ids.contains(&alias) {
                ids.push(alias);
            }
        }
        ids
    }

    pub fn list_messages(
        &self,
        chat_id: &str,
        limit: usize,
        before_timestamp: Option<i64>,
    ) -> Result<(Vec<MessageDto>, bool)> {
        let ids = self.related_chat_ids(chat_id);
        let fetch = (limit + 1) as i64;
        let mut all_rows: Vec<(String, MessageDto)> = Vec::new();
        let mut seen_ids = std::collections::HashSet::new();

        for cid in &ids {
            let mut batch = Vec::new();
            if let Some(before) = before_timestamp {
                let mut stmt = self.conn.prepare(
                    "SELECT id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                            quoted_id, quoted_sender, quoted_text,
                            media_path, media_mime, media_filename, media_size, media_duration_secs,
                            is_edited, is_starred, has_media, poll_json,
                            latitude, longitude, location_name, location_address,
                            is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path
                     FROM messages
                     WHERE chat_id = ?1 AND timestamp < ?2
                     ORDER BY timestamp DESC
                     LIMIT ?3",
                )?;
                let iter = stmt.query_map(params![cid, before, fetch], row_to_message)?;
                for item in iter {
                    batch.push(item?);
                }
            } else {
                let mut stmt = self.conn.prepare(
                    "SELECT id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                            quoted_id, quoted_sender, quoted_text,
                            media_path, media_mime, media_filename, media_size, media_duration_secs,
                            is_edited, is_starred, has_media, poll_json,
                            latitude, longitude, location_name, location_address,
                            is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path
                     FROM messages
                     WHERE chat_id = ?1
                     ORDER BY timestamp DESC
                     LIMIT ?2",
                )?;
                let iter = stmt.query_map(params![cid, fetch], row_to_message)?;
                for item in iter {
                    batch.push(item?);
                }
            }
            for mut msg in batch {
                if seen_ids.insert(msg.id.clone()) {
                    let orig_chat_id = std::mem::replace(&mut msg.chat_id, chat_id.to_owned());
                    all_rows.push((orig_chat_id, msg));
                }
            }
        }

        // Keep newest `limit` rows (or newest `limit` older than `before_timestamp`)
        all_rows.sort_by(|a, b| b.1.timestamp.cmp(&a.1.timestamp));
        let has_more = all_rows.len() > limit;
        if has_more {
            all_rows.truncate(limit);
        }
        all_rows.reverse();

        // Batch-load reactions in 1 query per chat alias instead of N+1 queries
        let mut by_chat: HashMap<String, Vec<usize>> = HashMap::new();
        for (idx, (orig_cid, _)) in all_rows.iter().enumerate() {
            by_chat.entry(orig_cid.clone()).or_default().push(idx);
        }
        let mut reactions_map: HashMap<(String, String), Vec<ReactionDto>> = HashMap::new();
        let mut rx_name_cache: HashMap<String, String> = HashMap::new();
        for (orig_cid, indices) in &by_chat {
            if indices.is_empty() {
                continue;
            }
            let placeholders = vec!["?"; indices.len()].join(",");
            let sql = format!(
                "SELECT message_id, emoji, sender, from_me FROM reactions WHERE chat_id = ? AND message_id IN ({placeholders})"
            );
            let mut stmt = self.conn.prepare(&sql)?;
            let mut bind_vals: Vec<&dyn rusqlite::ToSql> = Vec::with_capacity(indices.len() + 1);
            bind_vals.push(orig_cid);
            for &i in indices {
                bind_vals.push(&all_rows[i].1.id);
            }
            let raw_rows: Vec<(String, String, String, bool)> = stmt
                .query_map(rusqlite::params_from_iter(bind_vals), |row| {
                    Ok((
                        row.get::<_, String>(0)?,
                        row.get::<_, String>(1)?,
                        row.get::<_, String>(2)?,
                        row.get::<_, i32>(3)? != 0,
                    ))
                })?
                .collect::<std::result::Result<Vec<_>, _>>()?;
            drop(stmt);
            for (mid, emoji, sender, from_me) in raw_rows {
                let sname = self.resolve_reaction_sender_name(&sender, from_me, &mut rx_name_cache);
                reactions_map.entry((orig_cid.clone(), mid)).or_default().push(ReactionDto {
                    emoji,
                    sender,
                    sender_name: Some(sname),
                    from_me,
                });
            }
        }

        let is_group_chat = chat_id.ends_with("@g.us");
        let mut sender_name_cache: HashMap<String, String> = HashMap::new();
        let mut messages = Vec::with_capacity(all_rows.len());
        for (orig_cid, mut msg) in all_rows {
            if is_group_chat && !msg.from_me {
                msg.sender_name = self.format_group_sender_name(&msg.sender, &msg.sender_name, &mut sender_name_cache);
            }
            if let Some(rxs) = reactions_map.remove(&(orig_cid, msg.id.clone())) {
                msg.reactions = rxs;
            }
            messages.push(msg);
        }

        Ok((messages, has_more))
    }

    pub fn search_messages(&self, query: &str, chat_id: Option<&str>, limit: usize) -> Result<Vec<MessageDto>> {
        let norm_q = normalize_search_text(query.trim());
        if norm_q.is_empty() {
            return Ok(Vec::new());
        }
        let pattern = format!("%{norm_q}%");
        let mut out = Vec::new();
        let mut sender_cache: HashMap<String, String> = HashMap::new();
        if let Some(cid) = chat_id {
            let ids = self.related_chat_ids(cid);
            let mut seen_ids: HashSet<String> = HashSet::new();
            for alias_cid in &ids {
                let mut stmt = self.conn.prepare(
                    "SELECT id, chat_id, sender, sender_name, from_me, timestamp, text, kind, status,
                            quoted_id, quoted_sender, quoted_text,
                            media_path, media_mime, media_filename, media_size, media_duration_secs,
                            is_edited, is_starred, has_media, poll_json,
                            latitude, longitude, location_name, location_address,
                            is_deleted, link_title, link_description, link_url, link_thumb_path, is_view_once, sticker_audio_path
                     FROM messages
                     WHERE chat_id = ?1
                       AND is_deleted = 0
                       AND (norm_search(text) LIKE ?2 OR norm_search(COALESCE(media_filename, '')) LIKE ?2)
                     ORDER BY timestamp DESC
                     LIMIT ?3",
                )?;
                let iter = stmt.query_map(params![alias_cid, pattern, limit as i64], row_to_message)?;
                for item in iter {
                    let mut msg = item?;
                    if seen_ids.insert(msg.id.clone()) {
                        msg.chat_id = cid.to_owned();
                        out.push(msg);
                    }
                }
            }
            out.sort_by(|a, b| b.timestamp.cmp(&a.timestamp));
            out.truncate(limit);
        } else {
            let mut stmt = self.conn.prepare(
                "SELECT m.id, m.chat_id, m.sender, m.sender_name, m.from_me, m.timestamp, m.text, m.kind, m.status,
                        m.quoted_id, m.quoted_sender, m.quoted_text,
                        m.media_path, m.media_mime, m.media_filename, m.media_size, m.media_duration_secs,
                        m.is_edited, m.is_starred, m.has_media, m.poll_json,
                        m.latitude, m.longitude, m.location_name, m.location_address,
                        m.is_deleted, m.link_title, m.link_description, m.link_url, m.link_thumb_path, m.is_view_once, m.sticker_audio_path
                 FROM messages m
                 WHERE m.is_deleted = 0
                   AND m.chat_id NOT LIKE '%@newsletter'
                   AND m.chat_id NOT LIKE '%@broadcast'
                   AND (norm_search(m.text) LIKE ?1 OR norm_search(COALESCE(m.media_filename, '')) LIKE ?1)
                 ORDER BY m.timestamp DESC
                 LIMIT ?2",
            )?;
            let iter = stmt.query_map(params![pattern, limit as i64], row_to_message)?;
            for item in iter {
                let mut msg = item?;
                msg.chat_id = self.canonical_chat_id(&msg.chat_id);
                out.push(msg);
            }
        }
        for msg in &mut out {
            if !msg.from_me && msg.chat_id.ends_with("@g.us") {
                msg.sender_name = self.format_group_sender_name(&msg.sender, &msg.sender_name, &mut sender_cache);
            }
        }
        Ok(out)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn upsert_sticker(
        &self,
        id: &str,
        path: &str,
        send_path: Option<&str>,
        audio_path: Option<&str>,
        is_favorite: bool,
        is_recent: bool,
        is_received: bool,
        timestamp: i64,
    ) -> Result<()> {
        self.conn.execute(
            "INSERT INTO stickers (id, path, send_path, audio_path, is_favorite, is_recent, is_received, timestamp)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
             ON CONFLICT(id) DO UPDATE SET
                path = excluded.path,
                send_path = COALESCE(excluded.send_path, stickers.send_path),
                audio_path = COALESCE(excluded.audio_path, stickers.audio_path),
                is_favorite = MAX(stickers.is_favorite, excluded.is_favorite),
                is_recent = MAX(stickers.is_recent, excluded.is_recent),
                is_received = MAX(stickers.is_received, excluded.is_received),
                timestamp = MAX(stickers.timestamp, excluded.timestamp)",
            params![
                id,
                path,
                send_path,
                audio_path,
                is_favorite as i32,
                is_recent as i32,
                is_received as i32,
                timestamp
            ],
        )?;
        Ok(())
    }

    pub fn set_sticker_wa_meta(
        &self,
        id: &str,
        wa_filehash: Option<&str>,
        wa_meta_json: Option<&str>,
    ) -> Result<()> {
        self.conn.execute(
            "UPDATE stickers
             SET wa_filehash = COALESCE(?2, wa_filehash),
                 wa_meta_json = COALESCE(?3, wa_meta_json)
             WHERE id = ?1",
            params![id, wa_filehash, wa_meta_json],
        )?;
        Ok(())
    }

    pub fn set_sticker_favorite(
        &self,
        id: &str,
        is_favorite: bool,
    ) -> Result<Option<(Option<String>, Option<String>)>> {
        let meta: Option<(Option<String>, Option<String>)> = self
            .conn
            .query_row(
                "SELECT wa_filehash, wa_meta_json FROM stickers WHERE id = ?1",
                params![id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()?;
        if is_favorite {
            self.conn.execute(
                "UPDATE stickers SET is_favorite = 1 WHERE id = ?1",
                params![id],
            )?;
        } else {
            self.conn.execute(
                "UPDATE stickers SET is_favorite = 0 WHERE id = ?1",
                params![id],
            )?;
            self.conn.execute(
                "DELETE FROM stickers WHERE id = ?1 AND is_favorite = 0 AND is_recent = 0 AND is_received = 0",
                params![id],
            )?;
        }
        Ok(meta)
    }

    pub fn unmark_recent_sticker(&self, id: &str) -> Result<()> {
        self.conn.execute(
            "UPDATE stickers SET is_recent = 0 WHERE id = ?1",
            params![id],
        )?;
        self.conn.execute(
            "DELETE FROM stickers WHERE id = ?1 AND is_favorite = 0 AND is_recent = 0 AND is_received = 0",
            params![id],
        )?;
        Ok(())
    }

    pub fn list_downloaded_sticker_messages(
        &self,
        limit: usize,
    ) -> Result<Vec<(String, Option<String>, bool, i64)>> {
        let mut stmt = self.conn.prepare(
            "SELECT media_path, sticker_audio_path, from_me, timestamp
             FROM messages
             WHERE kind = 'sticker' AND media_path IS NOT NULL AND media_path != ''
             ORDER BY timestamp DESC
             LIMIT ?1",
        )?;
        let iter = stmt.query_map(params![limit as i64], |row| {
            Ok((
                row.get::<_, String>(0)?,
                row.get::<_, Option<String>>(1).unwrap_or(None),
                row.get::<_, i32>(2)? != 0,
                row.get::<_, i64>(3)?,
            ))
        })?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn remove_favorite_sticker(&self, id: &str) -> Result<()> {
        self.conn.execute("DELETE FROM stickers WHERE id = ?1", params![id])?;
        Ok(())
    }

    pub fn list_stickers(&self, limit: usize) -> Result<Vec<StickerDto>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, path, send_path, audio_path, is_favorite, is_recent, is_received, timestamp
             FROM stickers
             ORDER BY timestamp DESC, is_favorite DESC
             LIMIT ?1",
        )?;
        let iter = stmt.query_map(params![limit as i64], |row| {
            Ok(StickerDto {
                id: row.get(0)?,
                path: row.get(1)?,
                send_path: row.get(2)?,
                audio_path: row.get(3).unwrap_or(None),
                is_favorite: row.get::<_, i32>(4)? != 0,
                is_recent: row.get::<_, i32>(5).unwrap_or(0) != 0,
                is_received: row.get::<_, i32>(6).unwrap_or(0) != 0,
                timestamp: row.get(7)?,
            })
        })?;
        let mut out = Vec::new();
        for item in iter {
            let s = item?;
            if Path::new(&s.path).exists() {
                out.push(s);
            }
        }
        Ok(out)
    }

    pub fn list_png_stickers(&self) -> Result<Vec<(String, String, Option<String>)>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, path, send_path FROM stickers WHERE LOWER(path) LIKE '%.png'",
        )?;
        let iter = stmt.query_map([], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)))?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn list_png_sticker_messages(&self) -> Result<Vec<(String, String, String)>> {
        let mut stmt = self.conn.prepare(
            "SELECT chat_id, id, media_path FROM messages
             WHERE kind = 'sticker' AND media_path IS NOT NULL AND LOWER(media_path) LIKE '%.png'
             ORDER BY timestamp DESC
             LIMIT 200",
        )?;
        let iter = stmt.query_map([], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)))?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn update_sticker_path(&self, id: &str, new_path: &str) -> Result<()> {
        self.conn.execute(
            "UPDATE stickers SET path = ?2 WHERE id = ?1",
            params![id, new_path],
        )?;
        Ok(())
    }

    pub fn upsert_status(&self, st: &StatusUpdateDto) -> Result<()> {
        self.conn.execute(
            "INSERT INTO statuses (id, sender_jid, sender_name, from_me, timestamp, kind, text, media_path, media_mime, background_argb, is_viewed)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
             ON CONFLICT(id) DO UPDATE SET
                sender_name = CASE WHEN excluded.sender_name != '' THEN excluded.sender_name ELSE statuses.sender_name END,
                media_path = COALESCE(excluded.media_path, statuses.media_path),
                is_viewed = MAX(statuses.is_viewed, excluded.is_viewed)",
            params![
                st.id,
                st.sender_jid,
                st.sender_name,
                st.from_me as i32,
                st.timestamp,
                st.kind,
                st.text,
                st.media_path.as_deref(),
                st.media_mime.as_deref(),
                st.background_argb.map(|v| v as i64),
                st.is_viewed as i32,
            ],
        )?;
        Ok(())
    }

    pub fn set_status_media_path(&self, id: &str, path: &str) -> Result<Option<StatusUpdateDto>> {
        self.conn.execute("UPDATE statuses SET media_path = ?2 WHERE id = ?1", params![id, path])?;
        let mut stmt = self.conn.prepare(
            "SELECT id, sender_jid, sender_name, from_me, timestamp, kind, text, media_path, media_mime, background_argb, is_viewed
             FROM statuses WHERE id = ?1",
        )?;
        let mut rows = stmt.query(params![id])?;
        if let Some(row) = rows.next()? {
            Ok(Some(row_to_status(row)?))
        } else {
            Ok(None)
        }
    }

    pub fn mark_status_viewed(&self, id: &str) -> Result<()> {
        self.conn.execute("UPDATE statuses SET is_viewed = 1 WHERE id = ?1", params![id])?;
        Ok(())
    }

    pub fn list_recent_statuses(&self, since_ts: i64, limit: usize) -> Result<Vec<StatusUpdateDto>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, sender_jid, sender_name, from_me, timestamp, kind, text, media_path, media_mime, background_argb, is_viewed
             FROM statuses
             WHERE timestamp >= ?1
             ORDER BY timestamp DESC
             LIMIT ?2",
        )?;
        let iter = stmt.query_map(params![since_ts, limit as i64], row_to_status)?;
        let mut out = Vec::new();
        for item in iter {
            out.push(item?);
        }
        Ok(out)
    }

    pub fn status_recipient_jids(&self, limit: usize) -> Vec<String> {
        let mut out = Vec::new();
        if let Ok(mut stmt) = self.conn.prepare(
            "SELECT jid FROM contacts WHERE jid LIKE '%@s.whatsapp.net'
             UNION
             SELECT id FROM chats WHERE id LIKE '%@s.whatsapp.net'
             LIMIT ?1",
        ) {
            if let Ok(rows) = stmt.query_map(params![limit as i64], |r| r.get::<_, String>(0)) {
                for r in rows.flatten() {
                    out.push(r);
                }
            }
        }
        out
    }

    pub fn undownloaded_media_ids_in_chat(&self, chat_id: &str, limit: usize) -> Vec<(String, String)> {
        let mut out = Vec::new();
        for cid in self.related_chat_ids(chat_id) {
            if let Ok(mut stmt) = self.conn.prepare(
                "SELECT chat_id, id FROM messages
                 WHERE chat_id = ?1
                   AND kind IN ('sticker', 'gif')
                   AND has_media = 1
                   AND raw_proto IS NOT NULL
                   AND (media_path IS NULL OR media_path = '')
                 ORDER BY timestamp DESC
                 LIMIT ?2",
            ) {
                if let Ok(rows) = stmt.query_map(params![cid, limit as i64], |r| {
                    Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?))
                }) {
                    for pair in rows.flatten() {
                        out.push(pair);
                        if out.len() >= limit {
                            return out;
                        }
                    }
                }
            }
        }
        out
    }

    fn resolve_reaction_sender_name(
        &self,
        sender: &str,
        from_me: bool,
        cache: &mut HashMap<String, String>,
    ) -> String {
        if from_me || sender.eq_ignore_ascii_case("me") {
            return "Tú".to_owned();
        }
        if let Some(cached) = cache.get(sender) {
            return cached.clone();
        }
        let resolved = self.format_group_sender_name(sender, "", cache);
        cache.insert(sender.to_owned(), resolved.clone());
        resolved
    }

    fn reactions_for(&self, chat_id: &str, message_id: &str) -> Result<Vec<ReactionDto>> {
        let mut stmt = self.conn.prepare(
            "SELECT emoji, sender, from_me FROM reactions WHERE chat_id = ?1 AND message_id = ?2",
        )?;
        let raw_rows: Vec<(String, String, bool)> = stmt
            .query_map(params![chat_id, message_id], |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    row.get::<_, String>(1)?,
                    row.get::<_, i32>(2)? != 0,
                ))
            })?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        drop(stmt);
        let mut cache: HashMap<String, String> = HashMap::new();
        let mut out = Vec::with_capacity(raw_rows.len());
        for (emoji, sender, from_me) in raw_rows {
            let sname = self.resolve_reaction_sender_name(&sender, from_me, &mut cache);
            out.push(ReactionDto {
                emoji,
                sender,
                sender_name: Some(sname),
                from_me,
            });
        }
        Ok(out)
    }
}

fn extract_phone_from_pn_jid(jid: &str) -> Option<String> {
    let (user, server) = jid.split_once('@')?;
    if !server.eq_ignore_ascii_case("s.whatsapp.net") {
        return None;
    }
    let bare = user.split(':').next().unwrap_or(user);
    if bare.len() >= 7 && bare.chars().all(|c| c.is_ascii_digit()) {
        Some(format!("+{bare}"))
    } else {
        None
    }
}

fn row_to_chat(row: &rusqlite::Row<'_>) -> rusqlite::Result<ChatDto> {
    let id: String = row.get(0)?;
    let is_group = row.get::<_, i32>(2)? != 0;
    let alias_pn: Option<String> = row.get(14).unwrap_or(None);
    let phone = if is_group {
        None
    } else {
        extract_phone_from_pn_jid(&id)
            .or_else(|| alias_pn.as_deref().and_then(extract_phone_from_pn_jid))
    };

    let raw_name: String = row.get(1)?;
    let name = if !is_group && is_fallback_name(&raw_name, &id) {
        phone.clone().unwrap_or_else(|| {
            if id.ends_with("@lid") {
                "Contacto".to_owned()
            } else {
                raw_name
            }
        })
    } else {
        raw_name
    };

    let raw_last_sender: String = row.get::<_, String>(15).unwrap_or_default();
    let trimmed_sender = raw_last_sender.trim();
    let last_sender_name = if !is_group
        || trimmed_sender.is_empty()
        || trimmed_sender.eq_ignore_ascii_case("Tú")
        || trimmed_sender.eq_ignore_ascii_case("me")
    {
        String::new()
    } else if let Some(rest) = trimmed_sender.strip_prefix("~~") {
        format!("~{rest}")
    } else if trimmed_sender.starts_with('+')
        && trimmed_sender[1..].chars().all(|c| c.is_ascii_digit())
        && trimmed_sender.len() >= 8
    {
        format_phone_pretty(trimmed_sender)
    } else {
        trimmed_sender.to_owned()
    };

    Ok(ChatDto {
        id,
        name,
        phone,
        is_group,
        last_message: row.get(3)?,
        last_sender_name,
        last_timestamp: row.get(4)?,
        last_from_me: row.get::<_, i32>(12).unwrap_or(0) != 0,
        last_status: row.get::<_, String>(13).unwrap_or_default(),
        unread_count: row.get::<_, u32>(5)?,
        is_pinned: row.get::<_, i32>(6)? != 0,
        is_favorite: row.get::<_, i32>(16).unwrap_or(0) != 0,
        is_archived: row.get::<_, i32>(7)? != 0,
        is_muted: row.get::<_, i32>(8)? != 0,
        avatar_path: row.get(9)?,
        disappearing_secs: row.get::<_, i64>(10)?.max(0) as u32,
        is_blocked: row.get::<_, i32>(11)? != 0,
    })
}

fn row_to_status(row: &rusqlite::Row<'_>) -> rusqlite::Result<StatusUpdateDto> {
    let bg: Option<i64> = row.get(9)?;
    Ok(StatusUpdateDto {
        id: row.get(0)?,
        sender_jid: row.get(1)?,
        sender_name: row.get(2)?,
        from_me: row.get::<_, i32>(3)? != 0,
        timestamp: row.get(4)?,
        kind: row.get(5)?,
        text: row.get(6)?,
        media_path: row.get(7)?,
        media_mime: row.get(8)?,
        background_argb: bg.map(|v| v as u32),
        is_viewed: row.get::<_, i32>(10)? != 0,
    })
}

fn row_to_message(row: &rusqlite::Row<'_>) -> rusqlite::Result<MessageDto> {
    let quoted_id: Option<String> = row.get(9)?;
    let quoted_sender: Option<String> = row.get(10)?;
    let quoted_text: Option<String> = row.get(11)?;
    let quoted = quoted_id.map(|id| QuotedDto {
        id,
        sender_name: quoted_sender.unwrap_or_default(),
        text: quoted_text.unwrap_or_default(),
    });
    let media_size: Option<i64> = row.get(15)?;
    let media_duration: Option<i64> = row.get(16)?;
    let poll_json: Option<String> = row.get(20)?;
    let poll = poll_json
        .and_then(|j| serde_json::from_str::<StoredPoll>(&j).ok())
        .map(|s| s.to_dto());

    Ok(MessageDto {
        id: row.get(0)?,
        chat_id: row.get(1)?,
        sender: row.get(2)?,
        sender_name: row.get(3)?,
        from_me: row.get::<_, i32>(4)? != 0,
        timestamp: row.get(5)?,
        text: row.get(6)?,
        kind: row.get(7)?,
        status: row.get(8)?,
        quoted,
        reactions: Vec::new(),
        media_path: row.get(12)?,
        media_mime: row.get(13)?,
        media_filename: row.get(14)?,
        media_size: media_size.map(|s| s.max(0) as u64),
        media_duration_secs: media_duration.map(|d| d.max(0) as u32),
        is_edited: row.get::<_, i32>(17)? != 0,
        is_starred: row.get::<_, i32>(18)? != 0,
        has_downloadable_media: row.get::<_, i32>(19)? != 0,
        poll,
        latitude: row.get(21).unwrap_or(None),
        longitude: row.get(22).unwrap_or(None),
        location_name: row.get(23).unwrap_or(None),
        location_address: row.get(24).unwrap_or(None),
        is_deleted: row.get::<_, i32>(25).unwrap_or(0) != 0,
        link_title: row.get(26).unwrap_or(None),
        link_description: row.get(27).unwrap_or(None),
        link_url: row.get(28).unwrap_or(None),
        link_thumb_path: row.get(29).unwrap_or(None),
        is_view_once: row.get::<_, i32>(30).unwrap_or(0) != 0,
        sticker_audio_path: row.get(31).unwrap_or(None),
    })
}

pub fn normalize_jid(raw: &str, default_server: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return String::new();
    }
    if let Some((user_part, server)) = trimmed.split_once('@') {
        let bare_user = user_part.split(':').next().unwrap_or(user_part);
        format!("{bare_user}@{server}")
    } else {
        let bare = trimmed.split(':').next().unwrap_or(trimmed);
        format!("{bare}@{default_server}")
    }
}

fn status_rank(s: &str) -> i32 {
    match s {
        "read" => 3,
        "delivered" => 2,
        "sent" | "received" => 1,
        "pending" => 0,
        "failed" => -1,
        _ => 0,
    }
}

fn ensure_tilde_prefix(name: &str) -> String {
    let clean = name.trim();
    if clean.starts_with('~') {
        clean.to_owned()
    } else {
        format!("~{clean}")
    }
}

pub fn format_phone_pretty(raw: &str) -> String {
    let digits: String = raw.chars().filter(|c| c.is_ascii_digit()).collect();
    if digits.len() == 11 && digits.starts_with("34") {
        return format!("+34 {} {} {}", &digits[2..5], &digits[5..8], &digits[8..11]);
    }
    if digits.len() == 11 && digits.starts_with('1') {
        return format!("+1 {} {} {}", &digits[1..4], &digits[4..7], &digits[7..11]);
    }
    if digits.len() >= 7 {
        format!("+{digits}")
    } else {
        raw.trim().to_owned()
    }
}

pub fn normalize_search_text(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    for ch in input.chars() {
        match ch {
            'á' | 'à' | 'ä' | 'â' | 'ã' | 'å' | 'Á' | 'À' | 'Ä' | 'Â' | 'Ã' | 'Å' => out.push('a'),
            'é' | 'è' | 'ë' | 'ê' | 'É' | 'È' | 'Ë' | 'Ê' => out.push('e'),
            'í' | 'ì' | 'ï' | 'î' | 'ı' | 'Í' | 'Ì' | 'Ï' | 'Î' | 'İ' => out.push('i'),
            'ó' | 'ò' | 'ö' | 'ô' | 'õ' | 'ø' | 'Ó' | 'Ò' | 'Ö' | 'Ô' | 'Õ' | 'Ø' => out.push('o'),
            'ú' | 'ù' | 'ü' | 'û' | 'Ú' | 'Ù' | 'Ü' | 'Û' => out.push('u'),
            'ñ' | 'Ñ' => out.push('n'),
            'ç' | 'Ç' => out.push('c'),
            'ý' | 'ÿ' | 'Ý' | 'Ÿ' => out.push('y'),
            'ß' => out.push_str("ss"),
            _ => {
                for lc in ch.to_lowercase() {
                    out.push(lc);
                }
            }
        }
    }
    out
}

pub fn is_fallback_name(name: &str, id: &str) -> bool {
    let n = name.trim();
    let bare_n = n.strip_prefix('~').unwrap_or(n).trim();
    if bare_n.is_empty()
        || bare_n == id
        || bare_n.contains('@')
        || bare_n == "Contacto"
        || bare_n == "Canal"
        || bare_n == "Lista de difusión"
    {
        return true;
    }
    if bare_n.starts_with("Grupo ") {
        let rest = bare_n.trim_start_matches("Grupo ");
        if !rest.is_empty() && rest.chars().all(|c| c.is_ascii_digit() || c == '-') {
            return true;
        }
    }
    let stripped = bare_n.strip_prefix('+').unwrap_or(bare_n);
    if !stripped.is_empty()
        && stripped.chars().all(|c| {
            c.is_ascii_digit()
                || c == '-'
                || c == ' '
                || c == '∙'
                || c == '•'
                || c == '·'
                || c == '*'
        })
    {
        return true;
    }
    false
}

pub fn pretty_jid(jid: &str) -> String {
    let (user, server) = jid.split_once('@').unwrap_or((jid, ""));
    let bare = user.split(':').next().unwrap_or(user);
    if server.eq_ignore_ascii_case("g.us") {
        return format!("Grupo {bare}");
    }
    if server.eq_ignore_ascii_case("lid") {
        return "Contacto".to_owned();
    }
    if server.eq_ignore_ascii_case("newsletter") {
        return "Canal".to_owned();
    }
    if server.eq_ignore_ascii_case("broadcast") {
        return "Lista de difusión".to_owned();
    }
    if server.eq_ignore_ascii_case("s.whatsapp.net")
        && bare.len() >= 7
        && bare.chars().all(|c| c.is_ascii_digit())
    {
        format!("+{bare}")
    } else {
        "Contacto".to_owned()
    }
}
