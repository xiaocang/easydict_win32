//! Rust-native translation history ledger (JSON, atomic write).
//! This is deliberately independent of the legacy SQLite `saved_items.db`:
//! the one-time importer reads legacy data without changing the source database.

mod payload;
use easydict_core::dictionary::Dictionary;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};
use unicode_segmentation::UnicodeSegmentation;

#[derive(Debug, thiserror::Error)]
pub enum ImportError {
    #[error("cannot read legacy SQLite history: {0}")]
    Sqlite(#[from] rusqlite::Error),
    #[error("invalid legacy created_utc timestamp: {0}")]
    Timestamp(String),
}

/// Opens the WinUI `saved_items.db` strictly read-only and imports visible
/// translation and OCR history plus favorite state, notes, and tags when the legacy
/// favorites tables are present. A whole-query favorite and a result
/// favorite may coexist with separate notes, pins and tags.
pub fn import_legacy_history(
    database: &Path,
    capacity: usize,
) -> Result<Vec<HistoryEntry>, ImportError> {
    if !database.exists() {
        return Ok(Vec::new());
    }
    let connection = rusqlite::Connection::open_with_flags(
        database,
        rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY | rusqlite::OpenFlags::SQLITE_OPEN_NO_MUTEX,
    )?;
    let has_favorites = table_exists(&connection, "favorites")?;
    let has_favorite_tags = table_exists(&connection, "favorite_tags")?;

    let mut tags_by_favorite: HashMap<String, Vec<String>> = HashMap::new();
    if has_favorite_tags {
        let mut statement = connection
            .prepare("SELECT favorite_id, tag FROM favorite_tags ORDER BY favorite_id, tag")?;
        let rows = statement.query_map([], |row| {
            Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
        })?;
        for row in rows {
            let (favorite_id, tag) = row?;
            tags_by_favorite.entry(favorite_id).or_default().push(tag);
        }
    }

    let query = if has_favorites {
        "SELECT q.created_utc, q.preview_provider_name, q.source_text, \
                COALESCE(r.plain_text, q.preview_text), q.source_language, q.target_language, q.mode, q.source_kind, r.payload_json, \
                fr.id, COALESCE(fr.note, ''), COALESCE(fr.pinned, 0), q.history_visible, q.preview_provider_id, NULL \
         FROM saved_queries q \
         LEFT JOIN saved_results r ON r.query_id = q.id AND r.provider_id = q.preview_provider_id \
         LEFT JOIN favorites fr ON fr.query_id = q.id AND fr.result_id = r.id \
         WHERE (fr.id IS NOT NULL OR q.id IN ( \
             SELECT id FROM saved_queries WHERE history_visible = 1 AND mode IN ('translation','ocr','grammar') \
             ORDER BY created_utc DESC LIMIT ?1)) \
           AND q.mode IN ('translation','ocr','grammar') \
         UNION ALL \
         SELECT q.created_utc, r.provider_name, q.source_text, r.plain_text, q.source_language, q.target_language, \
                q.mode, q.source_kind, r.payload_json, fr.id, COALESCE(fr.note, ''), fr.pinned, 0, r.provider_id, NULL \
         FROM favorites fr JOIN saved_results r ON r.id = fr.result_id \
         JOIN saved_queries q ON q.id = fr.query_id AND q.id = r.query_id \
         WHERE r.provider_id <> q.preview_provider_id AND q.mode IN ('translation','ocr','grammar') \
         UNION ALL \
         SELECT q.created_utc, q.preview_provider_name, q.source_text, COALESCE(r.plain_text, q.preview_text), q.source_language, q.target_language, \
                q.mode, q.source_kind, r.payload_json, fq.id, COALESCE(fq.note, ''), fq.pinned, 0, q.preview_provider_id, q.id \
         FROM favorites fq JOIN saved_queries q ON q.id=fq.query_id \
         LEFT JOIN saved_results r ON r.query_id=q.id AND r.provider_id=q.preview_provider_id \
         WHERE fq.result_id IS NULL AND q.mode IN ('translation','ocr','grammar') \
         ORDER BY 1 DESC, 15 ASC"
    } else {
        "SELECT q.created_utc, q.preview_provider_name, q.source_text, \
                COALESCE(r.plain_text, q.preview_text), q.source_language, q.target_language, q.mode, q.source_kind, r.payload_json, q.preview_provider_id \
         FROM saved_queries q \
         LEFT JOIN saved_results r ON r.query_id = q.id AND r.provider_id = q.preview_provider_id \
         WHERE q.history_visible = 1 AND q.mode IN ('translation','ocr','grammar') \
         ORDER BY q.created_utc DESC LIMIT ?1"
    };
    let mut statement = connection.prepare(query)?;
    let rows = statement.query_map([capacity as i64], |row| {
        let (favorite_id, favorite_note) = if has_favorites {
            (
                row.get::<_, Option<String>>(9)?,
                row.get::<_, Option<String>>(10)?,
            )
        } else {
            (None, None)
        };
        Ok((
            row.get::<_, String>(0)?,
            row.get::<_, String>(1)?,
            row.get::<_, String>(2)?,
            row.get::<_, String>(3)?,
            row.get::<_, String>(4)?,
            row.get::<_, String>(5)?,
            if row.get::<_, String>(6)? == "grammar" {
                HistoryKind::Grammar
            } else if row.get::<_, String>(6)? == "ocr" {
                HistoryKind::Ocr
            } else if row.get::<_, String>(7)? == "ocr" {
                HistoryKind::ScreenshotTranslation
            } else {
                HistoryKind::Translation
            },
            payload::decode(row, 8, row.get_ref(6)?.as_str().ok() == Some("grammar")),
            favorite_id,
            favorite_note,
            has_favorites && row.get::<_, bool>(11)?,
            has_favorites && !row.get::<_, bool>(12)?,
            row.get::<_, String>(if has_favorites { 13 } else { 9 })?,
            if has_favorites {
                row.get::<_, Option<String>>(14)?
            } else {
                None
            },
        ))
    })?;
    let mut others_by_query: HashMap<String, Vec<SavedAnswer>> = HashMap::new();
    if has_favorites {
        let mut other=connection.prepare("SELECT q.id,r.provider_id,r.provider_name,r.plain_text,q.source_language,q.target_language,r.payload_json,q.mode
            FROM favorites f JOIN saved_queries q ON q.id=f.query_id JOIN saved_results r ON r.query_id=q.id
            WHERE f.result_id IS NULL AND r.provider_id<>q.preview_provider_id AND q.mode IN ('translation','ocr','grammar')
            ORDER BY q.id,r.display_order,r.id")?;
        let mut results = other.query([])?;
        while let Some(row) = results.next()? {
            let details = payload::decode(row, 6, row.get_ref(7)?.as_str().ok() == Some("grammar"));
            others_by_query
                .entry(row.get(0)?)
                .or_default()
                .push(SavedAnswer {
                    service_id: row.get(1)?,
                    service: row.get(2)?,
                    translation: row.get(3)?,
                    from: row.get(4)?,
                    to: row.get(5)?,
                    explanation: details.explanation,
                    dictionary: details.dictionary,
                });
        }
    }
    let mut entries = Vec::new();
    for row in rows {
        let (
            created,
            service,
            source,
            translation,
            from,
            to,
            kind,
            details,
            favorite_id,
            favorite_note,
            pinned,
            hidden,
            service_id,
            query_id,
        ) = row?;
        let parsed = chrono::DateTime::parse_from_rfc3339(&created)
            .map_err(|_| ImportError::Timestamp(created.clone()))?;
        let (favorite, tags, note) = match favorite_id {
            Some(favorite_id) => (
                true,
                tags_by_favorite.remove(&favorite_id).unwrap_or_default(),
                favorite_note.unwrap_or_default(),
            ),
            None => (false, Vec::new(), String::new()),
        };
        entries.push(HistoryEntry {
            query: query_id.map(|id| QuerySnapshot {
                others: others_by_query.remove(&id).unwrap_or_default(),
                id,
            }),
            explanation: details.explanation,
            dictionary: details.dictionary,
            kind,
            created_at: parsed.timestamp().max(0) as u64,
            service,
            service_id,
            source,
            translation,
            from,
            to,
            favorite,
            pinned,
            hidden,
            tags,
            note,
        });
    }
    Ok(entries)
}

fn table_exists(connection: &rusqlite::Connection, table: &str) -> rusqlite::Result<bool> {
    connection
        .query_row(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = ?1",
            rusqlite::params![table],
            |row| row.get::<_, i64>(0),
        )
        .map(|count| count > 0)
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum HistoryKind {
    #[default]
    Translation,
    ScreenshotTranslation,
    Grammar,
    Ocr,
}
impl HistoryKind {
    pub fn label(self) -> &'static str {
        match self {
            Self::Translation => "",
            Self::Grammar => "语法纠错 · Grammar",
            Self::ScreenshotTranslation => "截图翻译 · OCR",
            Self::Ocr => "文字识别 · OCR",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HistoryEntry {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub query: Option<QuerySnapshot>,
    #[serde(default)]
    pub kind: HistoryKind,
    pub created_at: u64,
    pub service: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub service_id: String,
    pub source: String,
    pub translation: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub explanation: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dictionary: Option<Arc<Dictionary>>,
    pub from: String,
    pub to: String,
    #[serde(default)]
    pub favorite: bool,
    #[serde(default)]
    pub pinned: bool,
    /// Hidden from history but retained by an independent favorite.
    #[serde(default)]
    pub hidden: bool,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub note: String,
}

/// A query favorite has its own identity and metadata. The outer entry
/// contains the first result and the shared source text.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct QuerySnapshot {
    pub id: String,
    pub others: Vec<SavedAnswer>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SavedAnswer {
    pub service_id: String,
    pub service: String,
    pub translation: String,
    pub explanation: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dictionary: Option<Arc<Dictionary>>,
    pub from: String,
    pub to: String,
}

const NOTE_CHAR_LIMIT: usize = 2000;
const TAG_COUNT_LIMIT: usize = 20;
const TAG_CHAR_LIMIT: usize = 40;

#[derive(Debug, thiserror::Error, PartialEq, Eq)]
pub enum MetadataError {
    #[error("history entry no longer exists")]
    MissingEntry,
    #[error("the history entry is not a favorite")]
    NotFavorited,
    #[error("note exceeds 2000 characters")]
    NoteTooLong,
    #[error("at most 20 tags are allowed")]
    TooManyTags,
    #[error("tag exceeds 40 characters: {0}")]
    TagTooLong(String),
}

/// Splits user-entered comma/semicolon/newline-separated labels, trims and
/// collapses whitespace, drops empty labels, and de-duplicates
/// case-insensitively while preserving the first spelling.
pub fn parse_tag_list(input: &str) -> Vec<String> {
    normalize_tags(
        input
            .split(|character: char| matches!(character, ',' | '，' | ';' | '；' | '\n'))
            .map(str::trim),
    )
}

fn normalize_tags<'a, I>(tags: I) -> Vec<String>
where
    I: IntoIterator<Item = &'a str>,
{
    let mut keys = Vec::new();
    let mut normalized = Vec::new();
    for tag in tags {
        let display = tag.split_whitespace().collect::<Vec<_>>().join(" ");
        if display.is_empty() {
            continue;
        }
        let key = display.to_lowercase();
        if keys.contains(&key) {
            continue;
        }
        keys.push(key);
        normalized.push(display);
    }
    normalized
}

fn text_element_count(value: &str) -> usize {
    value.graphemes(true).count()
}

impl HistoryEntry {
    pub fn snapshot<'a>(id: &str, mut results: impl Iterator<Item = &'a Self>) -> Option<Self> {
        let mut first = results.next()?.clone();
        first.hidden = true;
        first.favorite = true;
        first.pinned = false;
        first.tags.clear();
        first.note.clear();
        first.query = Some(QuerySnapshot {
            id: id.to_owned(),
            others: results
                .map(|entry| SavedAnswer {
                    service_id: entry.service_id.clone(),
                    service: entry.service.clone(),
                    translation: entry.translation.clone(),
                    explanation: entry.explanation.clone(),
                    dictionary: entry.dictionary.clone(),
                    from: entry.from.clone(),
                    to: entry.to.clone(),
                })
                .collect(),
        });
        Some(first)
    }

    pub fn snapshot_results(&self) -> impl Iterator<Item = Self> + '_ {
        let result = |other: Option<&SavedAnswer>| Self {
            kind: self.kind,
            source: self.source.clone(),
            created_at: self.created_at,
            service_id: other.map_or(&self.service_id, |v| &v.service_id).clone(),
            service: other.map_or(&self.service, |v| &v.service).clone(),
            translation: other.map_or(&self.translation, |v| &v.translation).clone(),
            explanation: other.map_or(&self.explanation, |v| &v.explanation).clone(),
            dictionary: other.map_or(&self.dictionary, |v| &v.dictionary).clone(),
            from: other.map_or(&self.from, |v| &v.from).clone(),
            to: other.map_or(&self.to, |v| &v.to).clone(),
            query: None,
            hidden: false,
            favorite: false,
            pinned: false,
            tags: vec![],
            note: String::new(),
        };
        std::iter::once(result(None)).chain(
            self.query
                .iter()
                .flat_map(|q| &q.others)
                .map(move |a| result(Some(a))),
        )
    }

    /// A result keeps its identity when its timestamp, notes or visibility change.
    pub fn same_result(&self, other: &Self) -> bool {
        match (&self.query, &other.query) {
            (Some(a), Some(b)) => return a.id == b.id,
            (None, None) => {}
            _ => return false,
        }
        self.kind == other.kind
            && self.same_provider(other)
            && self.source == other.source
            && self.translation == other.translation
            && self.from == other.from
            && self.to == other.to
    }

    fn same_provider(&self, other: &Self) -> bool {
        if !self.service_id.is_empty() && !other.service_id.is_empty() {
            return self.service_id == other.service_id;
        }
        // Early Rust ledgers only had display names. Do not guess which
        // additional AI account an unkeyed record belonged to.
        self.service == other.service
            && !self.service_id.starts_with("ai-profile:")
            && !other.service_id.starts_with("ai-profile:")
    }

    fn local_time(&self) -> Option<chrono::DateTime<chrono::Local>> {
        chrono::DateTime::from_timestamp(i64::try_from(self.created_at).ok()?, 0)
            .map(|dt| dt.with_timezone(&chrono::Local))
    }

    pub fn local_label(&self) -> String {
        self.local_time()
            .map(|time| time.format("%Y-%m-%d %H:%M").to_string())
            .unwrap_or_default()
    }

    fn searchable(&self) -> String {
        let mut text = String::new();
        for value in [
            self.source.as_str(),
            &self.translation,
            self.explanation.as_deref().unwrap_or(""),
            self.kind.label(),
            &self.service,
            &self.from,
            &self.to,
            &self.note,
        ]
        .into_iter()
        .chain(self.tags.iter().map(String::as_str))
        {
            text.push_str(&value.to_lowercase());
            text.push('\0');
        }
        fn index_dictionary(text: &mut String, dict: Option<&Dictionary>) {
            let Some(dict) = dict else { return };
            let mut add = |s: &str| {
                text.push_str(&s.to_lowercase());
                text.push('\0');
            };
            for value in [
                &dict.uk,
                &dict.us,
                &dict.source_reading,
                &dict.target_reading,
            ]
            .into_iter()
            .chain(&dict.alternatives)
            .chain(&dict.examples)
            {
                add(value)
            }
            for def in dict.definitions.iter().chain(&dict.synonyms) {
                add(&def.pos);
                for meaning in &def.meanings {
                    add(meaning)
                }
            }
            for (name, form) in &dict.forms {
                add(name);
                add(form)
            }
        }
        index_dictionary(&mut text, self.dictionary.as_deref());
        if let Some(group) = &self.query {
            for other in &group.others {
                index_dictionary(&mut text, other.dictionary.as_deref());
                for field in [
                    &other.service,
                    &other.translation,
                    other.explanation.as_deref().unwrap_or(""),
                ] {
                    text.push_str(&field.to_lowercase());
                    text.push('\0');
                }
            }
        }
        text
    }
}

#[derive(Default)]
pub struct Filter<'a> {
    pub query: &'a str,
    pub favorites: bool,
    pub kind: Option<HistoryKind>,
    pub provider: Option<&'a str>,
    pub days: u32,
    pub tag: Option<&'a str>,
    pub pinned_only: bool,
}

pub enum Edit<'a> {
    ToggleFavorite,
    RemoveHistory,
    Metadata {
        note: &'a str,
        tags: &'a [String],
        pinned: bool,
    },
}

#[derive(Debug, thiserror::Error)]
pub enum EditError {
    #[error(transparent)]
    Metadata(#[from] MetadataError),
    #[error(transparent)]
    Write(#[from] std::io::Error),
}

pub struct HistoryStore {
    // Built only when searching, shared across incremental keystrokes.
    search: std::sync::OnceLock<Vec<String>>,
    path: PathBuf,
    capacity: usize,
    entries: Vec<HistoryEntry>,
}

impl HistoryStore {
    pub fn load(path: &Path, capacity: usize) -> Self {
        let entries = std::fs::read_to_string(path)
            .ok()
            .and_then(|text| serde_json::from_str::<Vec<HistoryEntry>>(&text).ok())
            .unwrap_or_default();
        Self {
            search: Default::default(),
            path: path.to_owned(),
            capacity: capacity.max(1),
            entries,
        }
    }

    pub fn entries(&self) -> &[HistoryEntry] {
        &self.entries
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    pub fn index_of(&self, entry: &HistoryEntry) -> Option<usize> {
        self.entries
            .iter()
            .position(|existing| existing.same_result(entry))
    }

    /// Update a saved query after a successful manual query, retry or late
    /// response. Keep the user's edits and never resurrect a removed star.
    pub fn refresh_query(&mut self, mut entry: HistoryEntry) -> std::io::Result<()> {
        if entry.query.is_none() {
            return Ok(());
        }
        let Some(i) = self.index_of(&entry) else {
            return Ok(());
        };
        let old = &self.entries[i];
        entry.created_at = old.created_at;
        entry.tags.clone_from(&old.tags);
        entry.note.clone_from(&old.note);
        entry.pinned = old.pinned;
        self.search.take();
        let previous = std::mem::replace(&mut self.entries[i], entry);
        if let Err(error) = self.save() {
            self.entries[i] = previous;
            return Err(error);
        }
        Ok(())
    }

    /// An explicit star must work even when automatic recording is disabled.
    pub fn favorite_only(&mut self, entry: &HistoryEntry) -> Result<usize, EditError> {
        if let Some(i) = self.index_of(entry) {
            if !self.entries[i].favorite {
                self.edit(i, Edit::ToggleFavorite)?;
            }
            return Ok(i);
        }
        let mut item = entry.clone();
        item.hidden = true;
        item.favorite = true;
        if item.created_at == 0 {
            item.created_at = now_seconds();
        }
        self.search.take();
        self.entries.insert(0, item);
        if let Err(error) = self.save() {
            self.entries.remove(0);
            return Err(error.into());
        }
        Ok(0)
    }

    /// Adds newest-first. Repeating the exact same service/source/translation
    /// refreshes its timestamp instead of creating duplicate rows while
    /// preserving favorite state, notes, and tags. Favorites survive retention
    /// pruning and capacity trimming.
    pub fn add(&mut self, mut entry: HistoryEntry, retention_days: u32) -> usize {
        self.search.take();
        let now = if entry.created_at == 0 {
            now_seconds()
        } else {
            entry.created_at
        };
        entry.created_at = now;
        if let Some(position) = self.index_of(&entry) {
            let existing = self.entries.remove(position);
            if entry.dictionary.is_none() {
                entry.dictionary = existing.dictionary;
            }
            entry.favorite |= existing.favorite;
            entry.pinned |= existing.pinned;
            entry.hidden &= existing.hidden;
            if entry.note.is_empty() {
                entry.note = existing.note;
            }
            for tag in existing.tags {
                let key = tag.to_lowercase();
                if !entry
                    .tags
                    .iter()
                    .any(|existing_tag| existing_tag.to_lowercase() == key)
                {
                    entry.tags.push(tag);
                }
            }
        }
        self.entries.insert(0, entry);
        if retention_days > 0 {
            let cutoff = now.saturating_sub(retention_days as u64 * 86_400);
            self.entries.retain_mut(|item| {
                item.hidden |= item.created_at < cutoff;
                item.favorite || !item.hidden
            });
        }
        let before = self.entries.len();
        while self.entries.len() > self.capacity {
            let Some(index) = self.entries.iter().rposition(|item| !item.favorite) else {
                break;
            };
            self.entries.remove(index);
        }
        before - self.entries.len()
    }

    /// Remove visible history, keeping starred results available in Favorites.
    /// None means all history, including rows with future timestamps.
    pub fn clear_history(&mut self, older_than: Option<u64>) -> std::io::Result<usize> {
        let mut removed = 0;
        let mut retained = Vec::new();
        for item in &self.entries {
            let expire = !item.hidden && older_than.is_none_or(|cutoff| item.created_at < cutoff);
            if expire {
                removed += 1;
            }
            if !expire || item.favorite {
                let mut copy = item.clone();
                copy.hidden |= expire;
                retained.push(copy);
            }
        }
        if removed != 0 || older_than.is_none() {
            // Write the new ledger before publishing it to readers or dropping the index.
            self.save_entries(&retained)?;
            self.entries = retained;
            self.search.take();
        }
        Ok(removed)
    }

    pub fn prune_expired(&mut self, days: u32) -> std::io::Result<usize> {
        let cutoff = now_seconds().saturating_sub(u64::from(days.clamp(1, 3650)) * 86_400);
        if self
            .entries
            .iter()
            .all(|e| e.hidden || e.created_at >= cutoff)
        {
            return Ok(0);
        }
        self.clear_history(Some(cutoff))
    }

    pub fn clear(&mut self) {
        self.search.take();
        self.entries.clear();
    }

    pub fn favorite_count(&self) -> usize {
        self.entries.iter().filter(|entry| entry.favorite).count()
    }

    /// Marks one entry as favorite. Removing the favorite clears its note and
    /// tags, matching the legacy favorites record lifecycle.
    pub fn set_favorite(&mut self, index: usize, favorite: bool) -> Option<bool> {
        self.search.take();
        let entry = self.entries.get_mut(index)?;
        entry.favorite = favorite;
        if !favorite {
            if entry.hidden {
                self.entries.remove(index);
                return Some(false);
            }
            entry.pinned = false;
            entry.tags.clear();
            entry.note.clear();
        }
        Some(favorite)
    }

    pub fn toggle_favorite(&mut self, index: usize) -> Option<bool> {
        let favorite = self.entries.get(index)?.favorite;
        self.set_favorite(index, !favorite)
    }

    /// Replaces a favorite's note and tags after validation and normalization.
    /// Notes are limited to 2,000 grapheme clusters; tags to 20 entries of 40
    /// grapheme clusters each. Tags require the entry to be favorited.
    pub fn set_metadata(
        &mut self,
        index: usize,
        note: &str,
        tags: &[String],
    ) -> Result<(), MetadataError> {
        let entry = self.entries.get(index).ok_or(MetadataError::MissingEntry)?;
        if !entry.favorite {
            return Err(MetadataError::NotFavorited);
        }
        if text_element_count(note) > NOTE_CHAR_LIMIT {
            return Err(MetadataError::NoteTooLong);
        }
        let normalized = normalize_tags(tags.iter().map(String::as_str));
        if normalized.len() > TAG_COUNT_LIMIT {
            return Err(MetadataError::TooManyTags);
        }
        if let Some(tag) = normalized
            .iter()
            .find(|tag| text_element_count(tag) > TAG_CHAR_LIMIT)
        {
            return Err(MetadataError::TagTooLong(tag.clone()));
        }
        let entry = &mut self.entries[index];
        self.search.take();
        entry.note = note.to_owned();
        entry.tags = normalized;
        Ok(())
    }

    /// Returns newest-first indices whose source, translation, service,
    /// language codes, note, or tags contain the query case-insensitively.
    pub fn matching_indices(&self, query: &str) -> Vec<usize> {
        self.matching_indices_filtered(query, false)
    }

    /// Filters the same searchable fields, optionally restricting the result
    /// to favorite entries. A blank query returns every matching index.
    pub fn matching_indices_filtered(&self, query: &str, favorites_only: bool) -> Vec<usize> {
        self.search(&Filter {
            query,
            favorites: favorites_only,
            ..Default::default()
        })
    }

    pub fn search(&self, filter: &Filter<'_>) -> Vec<usize> {
        let query = filter.query.trim().to_lowercase();
        let today = (filter.days > 0).then(|| chrono::Local::now().date_naive());
        let mut found = self
            .entries
            .iter()
            .enumerate()
            .filter_map(|(index, e)| {
                if (if filter.favorites {
                    !e.favorite
                } else {
                    e.hidden
                }) || (filter.pinned_only && !e.pinned)
                    || filter.kind.is_some_and(|kind| kind != e.kind)
                    || filter.provider.is_some_and(|name| name != e.service)
                    || filter
                        .tag
                        .is_some_and(|tag| !e.tags.iter().any(|t| tag == t))
                {
                    return None;
                }
                if let Some(today) = today {
                    let age = today
                        .signed_duration_since(e.local_time()?.date_naive())
                        .num_days();
                    if !(0..i64::from(filter.days)).contains(&age) {
                        return None;
                    }
                }
                if !query.is_empty() {
                    let normalized = self.search.get_or_init(|| {
                        self.entries.iter().map(HistoryEntry::searchable).collect()
                    });
                    if !normalized[index].contains(&query) {
                        return None;
                    }
                }
                Some(index)
            })
            .collect::<Vec<_>>();
        if filter.favorites {
            found.sort_by_key(|&index| !self.entries[index].pinned);
        }
        found
    }

    /// A failed write must not leave the desktop showing an edit that was never persisted.
    /// Snapshot only the affected record, not the full translation ledger.
    pub fn edit(&mut self, index: usize, edit: Edit<'_>) -> Result<bool, EditError> {
        let previous = self
            .entries
            .get(index)
            .ok_or(MetadataError::MissingEntry)?
            .clone();
        let count = self.len();
        match edit {
            Edit::ToggleFavorite => {
                self.toggle_favorite(index);
            }
            Edit::RemoveHistory if previous.favorite => self.entries[index].hidden = true,
            Edit::RemoveHistory => {
                self.remove(index);
            }
            Edit::Metadata { note, tags, pinned } => {
                self.set_metadata(index, note, tags)?;
                self.entries[index].pinned = pinned;
            }
        }
        let removed = self.len() < count;
        if let Err(error) = self.save() {
            if removed {
                self.entries.insert(index, previous);
            } else {
                self.entries[index] = previous;
            }
            return Err(error.into());
        }
        Ok(removed)
    }

    /// Removes and returns one entry by current display index.
    pub fn remove(&mut self, index: usize) -> Option<HistoryEntry> {
        self.search.take();
        (index < self.entries.len()).then(|| self.entries.remove(index))
    }

    /// Atomic temp-file + rename replacement.
    pub fn save(&self) -> Result<(), std::io::Error> {
        self.save_entries(&self.entries)
    }

    fn save_entries(&self, entries: &[HistoryEntry]) -> std::io::Result<()> {
        if let Some(parent) = self.path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let bytes = serde_json::to_vec_pretty(entries)
            .map_err(|error| std::io::Error::new(std::io::ErrorKind::InvalidData, error))?;
        let temp = self
            .path
            .with_extension(format!("tmp-{}", std::process::id()));
        if let Err(error) =
            std::fs::write(&temp, bytes).and_then(|_| std::fs::rename(&temp, &self.path))
        {
            let _ = std::fs::remove_file(&temp);
            return Err(error);
        }
        Ok(())
    }
}

fn now_seconds() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn entry(source: &str) -> HistoryEntry {
        HistoryEntry {
            query: None,
            kind: HistoryKind::Translation,
            explanation: None,
            dictionary: None,
            created_at: 100,
            service: "Youdao".into(),
            service_id: String::new(),
            source: source.into(),
            translation: "你好".into(),
            from: "auto".into(),
            to: "zh-CHS".into(),
            favorite: false,
            hidden: false,
            pinned: false,
            tags: Vec::new(),
            note: String::new(),
        }
    }

    #[test]
    fn query_favorites_refresh_in_order_without_touching_individual_stars() {
        let file = path("query");
        let mut db = HistoryStore::load(&file, 1);
        let mut a = entry("same source");
        a.service_id = "youdao".into();
        a.kind = HistoryKind::ScreenshotTranslation;
        let mut b = a.clone();
        b.service = "B".into();
        b.service_id = "b".into();
        b.translation = "second answer".into();
        b.dictionary = Some(Arc::new(Dictionary {
            uk: "test".into(),
            examples: vec!["unique example".into()],
            ..Default::default()
        }));
        let draft = HistoryEntry::snapshot("query-a", [&b].into_iter()).unwrap();
        db.favorite_only(&b).unwrap();
        let i = db.favorite_only(&draft).unwrap();
        db.edit(
            i,
            Edit::Metadata {
                note: "query note",
                tags: &["group".into()],
                pinned: true,
            },
        )
        .unwrap();
        let completed = HistoryEntry::snapshot("query-a", [&a, &b].into_iter()).unwrap();
        db.refresh_query(completed.clone()).unwrap();
        let mut db = HistoryStore::load(&file, 1);
        assert_eq!(db.matching_indices_filtered("second answer", true).len(), 2);
        assert_eq!(
            db.matching_indices_filtered("unique example", true).len(),
            2
        );
        let i = db.index_of(&draft).unwrap();
        assert_eq!(db.index_of(&completed), Some(i));
        let group = &db.entries()[i];
        assert_eq!(
            group
                .snapshot_results()
                .map(|e| e.service_id)
                .collect::<Vec<_>>(),
            ["youdao", "b"]
        );
        assert_eq!(
            group.snapshot_results().nth(1).unwrap().dictionary,
            b.dictionary
        );
        assert!(group.pinned && group.hidden);
        assert_eq!(group.note, "query note");
        assert_eq!(group.tags, ["group"]);
        assert!(db.matching_indices("").is_empty());
        db.edit(i, Edit::ToggleFavorite).unwrap();
        db.refresh_query(completed).unwrap();
        assert_eq!(db.len(), 1);
        assert!(db.entries()[0].same_result(&b));
        std::fs::remove_file(file).unwrap();
    }

    #[test]
    fn same_label_accounts_keep_independent_stars_after_reload() {
        let file = path("same-label");
        let mut store = HistoryStore::load(&file, 10);
        let mut first = entry("same");
        first.service = "shared".into();
        first.service_id = "custom-openai".into();
        let mut other = first.clone();
        other.service_id = "ai-profile:second".into();
        store.add(first.clone(), 0);
        store.favorite_only(&other).unwrap();
        let mut loaded = HistoryStore::load(&file, 10);
        assert_eq!(loaded.len(), 2);
        assert!(!loaded.entries()[loaded.index_of(&first).unwrap()].favorite);
        other.service = "renamed".into();
        loaded.add(other, 0);
        assert_eq!(loaded.len(), 2);
        assert!(loaded.entries()[0].favorite);
        let mut old = first.clone();
        old.service_id.clear();
        assert!(old.same_result(&first));
        assert!(!old.same_result(&loaded.entries()[0]));
        std::fs::remove_file(file).unwrap();
    }

    #[test]
    fn screenshot_and_manual_results_remain_distinct_after_reload() {
        let file = path("screenshot");
        let mut store = HistoryStore::load(&file, 10);
        let mut shot = entry("hello");
        shot.kind = HistoryKind::ScreenshotTranslation;
        shot.favorite = true;
        store.add(shot.clone(), 0);
        store.add(entry("hello"), 0);
        shot.favorite = false;
        store.add(shot, 0);
        store.save().unwrap();
        let saved = HistoryStore::load(&file, 10);
        assert_eq!(saved.len(), 2);
        assert_eq!(saved.matching_indices("OcR"), vec![0]);
        assert_eq!(saved.matching_indices_filtered("截图", true), vec![0]);
        std::fs::remove_file(file).unwrap();
    }

    fn path(name: &str) -> PathBuf {
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!("easydict-history-{name}-{nonce}.json"))
    }

    #[test]
    fn hiding_history_preserves_pinned_favorite_and_updates_search_after_reload() {
        let file = path("pins");
        let mut db = HistoryStore::load(&file, 100);
        db.add(entry("one"), 0);
        db.edit(0, Edit::ToggleFavorite).unwrap();
        assert!(db.matching_indices("project").is_empty());
        db.edit(
            0,
            Edit::Metadata {
                note: "Project",
                tags: &["Work".into()],
                pinned: true,
            },
        )
        .unwrap();
        let mut second = entry("other");
        second.favorite = true;
        db.add(second, 0);
        assert_eq!(db.matching_indices_filtered("", true), [1, 0]);
        db.edit(1, Edit::RemoveHistory).unwrap();
        let mut db = HistoryStore::load(&file, 100);
        assert_eq!(db.matching_indices(""), [0]);
        let filter = Filter {
            query: "PROJECT",
            favorites: true,
            tag: Some("Work"),
            pinned_only: true,
            ..Default::default()
        };
        assert_eq!(db.search(&filter), [1]);
        db.add(entry("one"), 0);
        assert_eq!(db.search(&filter), [0]);
        assert_eq!(db.matching_indices("project"), [0]);
        db.edit(0, Edit::RemoveHistory).unwrap();
        assert!(db.edit(0, Edit::ToggleFavorite).unwrap());
        assert_eq!(db.len(), 1);
        assert!(db.matching_indices("project").is_empty());
        std::fs::remove_file(file).unwrap();
    }

    #[test]
    fn failed_edit_rolls_back_record_and_cached_search() {
        let file = path("blocked-parent");
        std::fs::write(&file, b"not a folder").unwrap();
        let mut db = HistoryStore::load(&file.join("history.json"), 50);
        db.add(entry("sample"), 0);
        assert_eq!(db.matching_indices("sample"), [0]);
        for edit in [Edit::ToggleFavorite, Edit::RemoveHistory] {
            assert!(matches!(db.edit(0, edit), Err(EditError::Write(_))));
            assert_eq!(db.entries(), [entry("sample")]);
            assert_eq!(db.matching_indices("sample"), [0]);
        }
        std::fs::remove_file(file).unwrap();
    }

    #[test]
    fn filters_local_calendar_dates_provider_and_kind_together() {
        let mut db = HistoryStore::load(&path("date"), 100);
        let noon = chrono::Local::now()
            .date_naive()
            .and_hms_opt(12, 0, 0)
            .unwrap();
        for age in [30, 29, 7, 6, 1, 0] {
            let mut e = entry(&format!("day {age}"));
            e.kind = HistoryKind::ScreenshotTranslation;
            e.created_at = (noon - chrono::Duration::days(age))
                .and_local_timezone(chrono::Local)
                .earliest()
                .unwrap()
                .timestamp() as u64;
            db.add(e, 0);
        }
        let mut filter = Filter {
            provider: Some("Youdao"),
            kind: Some(HistoryKind::ScreenshotTranslation),
            days: 1,
            ..Default::default()
        };
        assert_eq!(db.search(&filter), [0]);
        filter.days = 7;
        assert_eq!(db.search(&filter), [0, 1, 2]);
        filter.days = 30;
        assert_eq!(db.search(&filter), [0, 1, 2, 3, 4]);
        filter.provider = Some("DeepL");
        assert!(db.search(&filter).is_empty());
        filter.provider = None;
        filter.kind = Some(HistoryKind::Grammar);
        assert!(db.search(&filter).is_empty());
    }

    #[test]
    fn newest_first_dedupe_and_capacity() {
        let mut store = HistoryStore::load(&path("dedupe"), 2);
        store.add(entry("a"), 30);
        let mut newer = entry("b");
        newer.created_at = 200;
        store.add(newer, 30);
        let mut refreshed = entry("a");
        refreshed.created_at = 300;
        store.add(refreshed, 30);
        assert_eq!(store.len(), 2);
        assert_eq!(store.entries()[0].source, "a");
        assert_eq!(store.entries()[0].created_at, 300);
        let mut c = entry("c");
        c.created_at = 400;
        store.add(c, 30);
        assert_eq!(
            store
                .entries()
                .iter()
                .map(|e| e.source.as_str())
                .collect::<Vec<_>>(),
            ["c", "a"]
        );
    }

    #[test]
    fn cleaning_history_preserves_ocr_favorites_and_invalidates_search() {
        let file = path("clear-history");
        let mut store = HistoryStore::load(&file, 10);
        let mut shot = entry("starred");
        shot.kind = HistoryKind::ScreenshotTranslation;
        shot.favorite = true;
        shot.pinned = true;
        shot.note = "keep".into();
        shot.tags = vec!["work".into()];
        store.add(shot.clone(), 0);
        store.add(entry("ordinary"), 0);
        let mut recent = entry("recent");
        recent.created_at = 200;
        store.add(recent, 0);
        assert_eq!(store.matching_indices("starred"), [2]);
        assert_eq!(store.clear_history(Some(200)).unwrap(), 2);
        assert_eq!(store.matching_indices("recent"), [0]);
        assert!(store.matching_indices("starred").is_empty());
        assert_eq!(store.matching_indices_filtered("work", true), [1]);
        assert_eq!(store.clear_history(None).unwrap(), 1);
        let mut db = HistoryStore::load(&file, 10);
        shot.hidden = true;
        assert_eq!(db.entries(), &[shot.clone()]);
        assert_eq!(db.clear_history(None).unwrap(), 0);
        shot.hidden = false;
        db.add(shot, 0);
        assert_eq!(db.matching_indices("starred"), [0]);
        assert_eq!(db.favorite_count(), 1);
        assert_eq!(db.prune_expired(1).unwrap(), 1);
        assert!(db.matching_indices("starred").is_empty());
        std::fs::remove_file(file).unwrap();
    }

    #[test]
    fn failed_clear_preserves_search_and_rows() {
        let file = path("clear-blocked");
        std::fs::write(&file, "block parent directory").unwrap();
        let mut db = HistoryStore::load(&file.join("ledger.json"), 10);
        db.add(entry("preserve"), 0);
        assert_eq!(db.matching_indices("preserve"), [0]);
        assert!(db.clear_history(None).is_err());
        assert_eq!(db.entries()[0].source, "preserve");
        assert_eq!(db.matching_indices("preserve"), [0]);
        std::fs::remove_file(file).unwrap();
    }

    #[test]
    fn retention_removes_old_entries() {
        let mut store = HistoryStore::load(&path("retention"), 50);
        let mut old = entry("old");
        old.created_at = 100;
        store.add(old, 1);
        let now = now_seconds();
        let mut fresh = entry("fresh");
        fresh.created_at = now;
        store.add(fresh, 1);
        assert!(store.entries().iter().all(|e| e.source != "old"));
        assert!(store.entries().iter().any(|e| e.source == "fresh"));
    }

    #[test]
    fn persists_and_reloads_atomically() {
        let p = path("persist");
        let mut store = HistoryStore::load(&p, 10);
        store.add(entry("hello"), 30);
        store.save().unwrap();
        let reloaded = HistoryStore::load(&p, 10);
        assert_eq!(reloaded.entries()[0].source, "hello");
        assert_eq!(reloaded.entries()[0].translation, "你好");
        std::fs::remove_file(p).unwrap();
    }

    #[test]
    fn searches_source_translation_service_and_language_codes() {
        let mut store = HistoryStore::load(&path("search"), 10);
        let mut first = entry("Hello World");
        first.service = "DeepL".into();
        first.translation = "你好世界".into();
        first.from = "en".into();
        first.to = "zh".into();
        store.add(first, 30);
        let mut second = entry("Bonjour");
        second.service = "Youdao".into();
        second.translation = "你好".into();
        second.from = "fr".into();
        second.to = "zh".into();
        store.add(second, 30);

        assert_eq!(store.matching_indices("hello"), vec![1]);
        assert_eq!(store.matching_indices("世界"), vec![1]);
        assert_eq!(store.matching_indices("deepl"), vec![1]);
        assert_eq!(store.matching_indices("FR"), vec![0]);
        assert_eq!(store.matching_indices("zh"), vec![0, 1]);
        assert_eq!(store.matching_indices("missing"), Vec::<usize>::new());
        assert_eq!(store.matching_indices("  "), vec![0, 1]);
    }

    #[test]
    fn favorite_metadata_is_normalized_preserved_and_persisted() {
        let p = path("favorites");
        let mut store = HistoryStore::load(&p, 10);
        store.add(entry("hello"), 30);
        assert_eq!(store.toggle_favorite(0), Some(true));
        let tags = vec![
            " AI ".to_owned(),
            "ai".to_owned(),
            "work  notes".to_owned(),
            String::new(),
        ];
        store.set_metadata(0, "important context", &tags).unwrap();
        assert_eq!(
            store.entries()[0].tags,
            vec!["AI".to_owned(), "work notes".to_owned()]
        );
        assert_eq!(store.entries()[0].note, "important context");

        let mut refreshed = entry("hello");
        refreshed.created_at = 500;
        store.add(refreshed, 30);
        assert_eq!(store.len(), 1);
        assert!(store.entries()[0].favorite);
        assert_eq!(store.entries()[0].note, "important context");
        assert_eq!(
            store.entries()[0].tags,
            vec!["AI".to_owned(), "work notes".to_owned()]
        );

        store.save().unwrap();
        let reloaded = HistoryStore::load(&p, 10);
        assert!(reloaded.entries()[0].favorite);
        assert_eq!(reloaded.entries()[0].note, "important context");
        assert_eq!(
            reloaded.entries()[0].tags,
            vec!["AI".to_owned(), "work notes".to_owned()]
        );
        std::fs::remove_file(p).unwrap();
    }

    #[test]
    fn favorite_metadata_validation_and_unfavorite_cleanup() {
        let mut store = HistoryStore::load(&path("metadata-validation"), 10);
        store.add(entry("hello"), 30);
        assert_eq!(
            store.set_metadata(0, "note", &[]),
            Err(MetadataError::NotFavorited)
        );
        store.set_favorite(0, true);
        assert_eq!(
            store.set_metadata(0, &"x".repeat(2001), &[]),
            Err(MetadataError::NoteTooLong)
        );
        let too_many = (0..21)
            .map(|index| format!("tag-{index}"))
            .collect::<Vec<_>>();
        assert_eq!(
            store.set_metadata(0, "", &too_many),
            Err(MetadataError::TooManyTags)
        );
        let too_long = vec!["x".repeat(41)];
        assert_eq!(
            store.set_metadata(0, "", &too_long),
            Err(MetadataError::TagTooLong("x".repeat(41)))
        );
        store
            .set_metadata(0, "note", &["one".to_owned(), "One".to_owned()])
            .unwrap();
        assert_eq!(store.entries()[0].tags, vec!["one".to_owned()]);
        assert_eq!(store.toggle_favorite(0), Some(false));
        assert!(store.entries()[0].tags.is_empty());
        assert!(store.entries()[0].note.is_empty());
        assert_eq!(store.toggle_favorite(10), None);
        assert_eq!(
            store.set_metadata(10, "", &[]),
            Err(MetadataError::MissingEntry)
        );
    }

    #[test]
    fn tag_list_parsing_accepts_common_separators() {
        assert_eq!(
            parse_tag_list("  AI,写作;  work  notes；AI\n "),
            vec!["AI".to_owned(), "写作".to_owned(), "work notes".to_owned()]
        );
        assert_eq!(parse_tag_list(",，;；"), Vec::<String>::new());
    }

    #[test]
    fn favorites_survive_retention_and_capacity_trimming() {
        let now = now_seconds();
        let mut store = HistoryStore::load(&path("favorites-retention"), 10);
        let mut favorite = entry("favorite");
        favorite.created_at = now.saturating_sub(10 * 86_400);
        favorite.favorite = true;
        store.add(favorite, 1);
        let mut expired = entry("expired");
        expired.created_at = now.saturating_sub(10 * 86_400);
        store.add(expired, 1);
        let mut fresh = entry("fresh");
        fresh.created_at = now;
        store.add(fresh, 1);
        assert_eq!(store.len(), 2);
        assert!(
            store
                .entries()
                .iter()
                .any(|entry| entry.source == "favorite")
        );
        assert!(
            store
                .entries()
                .iter()
                .all(|entry| entry.source != "expired")
        );

        let mut limited = HistoryStore::load(&path("favorites-capacity"), 1);
        limited.add(entry("older"), 30);
        limited.set_favorite(0, true);
        limited.add(entry("newer"), 30);
        assert_eq!(limited.len(), 1);
        assert_eq!(limited.entries()[0].source, "older");
        assert!(limited.entries()[0].favorite);

        let mut retained = HistoryStore::load(&path("capacity-non-favorites"), 1);
        retained.add(entry("older"), 30);
        retained.add(entry("newer"), 30);
        assert_eq!(retained.len(), 1);
        assert_eq!(retained.entries()[0].source, "newer");
    }

    #[test]
    fn search_includes_favorite_metadata_and_favorites_only_filter() {
        let mut store = HistoryStore::load(&path("search-favorites"), 10);
        store.add(entry("alpha"), 30);
        store.set_favorite(0, true);
        store
            .set_metadata(0, "needle note", &["Priority".to_owned()])
            .unwrap();
        store.add(entry("beta"), 30);

        assert_eq!(store.matching_indices("needle"), vec![1]);
        assert_eq!(store.matching_indices("priority"), vec![1]);
        assert_eq!(store.matching_indices_filtered("", true), vec![1]);
        assert_eq!(
            store.matching_indices_filtered("beta", true),
            Vec::<usize>::new()
        );
        assert_eq!(store.favorite_count(), 1);
    }

    #[test]
    fn loads_legacy_history_json_without_favorite_fields() {
        let p = path("legacy-json");
        std::fs::write(
            &p,
            r#"[{"created_at":123,"service":"Youdao","source":"hello","translation":"你好","from":"en","to":"zh"}]"#,
        )
        .unwrap();
        let store = HistoryStore::load(&p, 10);
        assert_eq!(store.len(), 1);
        assert!(!store.entries()[0].favorite);
        assert!(store.entries()[0].tags.is_empty());
        assert!(store.entries()[0].note.is_empty());
        std::fs::remove_file(p).unwrap();
    }

    #[test]
    fn removes_one_entry_and_persists_the_new_order() {
        let p = path("remove");
        let mut store = HistoryStore::load(&p, 10);
        store.add(entry("a"), 30);
        store.add(entry("b"), 30);
        let removed = store.remove(0).unwrap();
        assert_eq!(removed.source, "b");
        assert_eq!(store.len(), 1);
        assert!(store.remove(10).is_none());
        store.save().unwrap();
        let reloaded = HistoryStore::load(&p, 10);
        assert_eq!(reloaded.len(), 1);
        assert_eq!(reloaded.entries()[0].source, "a");
        std::fs::remove_file(p).unwrap();
    }

    #[test]
    fn imports_visible_translation_and_grammar_history_with_joined_results() {
        let db = path("legacy-db");
        let connection = rusqlite::Connection::open(&db).unwrap();
        connection.execute_batch(
            "CREATE TABLE saved_queries (id TEXT PRIMARY KEY, mode TEXT NOT NULL, source_text TEXT NOT NULL, source_search_text TEXT NOT NULL, source_language TEXT NOT NULL, target_language TEXT NOT NULL, source_kind TEXT NOT NULL, created_utc TEXT NOT NULL, history_visible INTEGER NOT NULL, preview_provider_id TEXT NOT NULL, preview_provider_name TEXT NOT NULL, preview_text TEXT NOT NULL, success_result_count INTEGER NOT NULL);\
             CREATE TABLE saved_results (id TEXT PRIMARY KEY, query_id TEXT NOT NULL, provider_id TEXT NOT NULL, provider_name TEXT NOT NULL, provider_search_text TEXT NOT NULL, display_order INTEGER NOT NULL, content_type TEXT NOT NULL, plain_text TEXT NOT NULL, plain_search_text TEXT NOT NULL, preview_text TEXT NOT NULL, payload_json TEXT NOT NULL, search_text TEXT NOT NULL, latency_ms INTEGER NOT NULL, created_utc TEXT NOT NULL);\
             INSERT INTO saved_queries VALUES ('q1','translation','hello','hello','en','zh-CHS','manual','2026-12-20T01:02:03.0000000Z',1,'youdao','Youdao','preview','1');\
             INSERT INTO saved_results VALUES ('r1','q1','youdao','Youdao','youdao',0,'translation','你好','你好','preview','{}','',12,'2026-12-20T01:02:03.0000000Z');\
             INSERT INTO saved_queries VALUES ('q2','grammar','bad grammar','bad grammar','en','en','manual','2026-12-21T01:02:03.0000000Z',1,'x','X','p','1');\
             INSERT INTO saved_results VALUES ('r2','q2','x','X','x',0,'grammar','good grammar','good grammar','good','{\"Explanation\":\"changed adjective\"}','',11,'2026-12-21T01:02:03.0000000Z');\
             INSERT INTO saved_queries VALUES ('q3','translation','hidden','hidden','en','zh-CHS','manual','2026-12-22T01:02:03.0000000Z',0,'youdao','Youdao','p','1');",
        )
        .unwrap();
        drop(connection);
        let imported = import_legacy_history(&db, 100).unwrap();
        assert_eq!(imported.len(), 2);
        assert_eq!(imported[0].kind, HistoryKind::Grammar);
        assert_eq!(imported[0].translation, "good grammar");
        assert_eq!(
            imported[0].explanation.as_deref(),
            Some("changed adjective")
        );
        assert_eq!(imported[1].source, "hello");
        assert_eq!(imported[1].translation, "你好");
        assert_eq!(imported[1].service, "Youdao");
        assert_eq!(imported[1].to, "zh-CHS");
        assert_eq!(imported[1].created_at, 1_797_728_523);
        std::fs::remove_file(db).unwrap();
    }

    #[test]
    fn imports_favorites_notes_and_tags_for_translation_queries() {
        let db = path("legacy-favorites-db");
        let connection = rusqlite::Connection::open(&db).unwrap();
        connection
            .execute_batch(
                "CREATE TABLE saved_queries (id TEXT PRIMARY KEY, mode TEXT NOT NULL, source_text TEXT NOT NULL, source_search_text TEXT NOT NULL, source_language TEXT NOT NULL, target_language TEXT NOT NULL, source_kind TEXT NOT NULL, created_utc TEXT NOT NULL, history_visible INTEGER NOT NULL, preview_provider_id TEXT NOT NULL, preview_provider_name TEXT NOT NULL, preview_text TEXT NOT NULL, success_result_count INTEGER NOT NULL);\
                 CREATE TABLE saved_results (id TEXT PRIMARY KEY, query_id TEXT NOT NULL, provider_id TEXT NOT NULL, provider_name TEXT NOT NULL, provider_search_text TEXT NOT NULL, display_order INTEGER NOT NULL, content_type TEXT NOT NULL, plain_text TEXT NOT NULL, plain_search_text TEXT NOT NULL, preview_text TEXT NOT NULL, payload_json TEXT NOT NULL, search_text TEXT NOT NULL, latency_ms INTEGER NOT NULL, created_utc TEXT NOT NULL);\
                 CREATE TABLE favorites (id TEXT PRIMARY KEY, query_id TEXT NOT NULL, result_id TEXT NULL, note TEXT NOT NULL DEFAULT '', pinned INTEGER NOT NULL DEFAULT 0, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL);\
                 CREATE TABLE favorite_tags (favorite_id TEXT NOT NULL, tag TEXT NOT NULL);\
                 INSERT INTO saved_queries VALUES ('q1','translation','selected','selected','en','zh-CHS','manual','2026-12-20T01:02:03.0000000Z',1,'youdao','Youdao','preview','1');\
                 INSERT INTO saved_results VALUES ('r1','q1','youdao','Youdao','youdao',0,'translation','selected translation','selected','preview','{}','',12,'2026-12-20T01:02:03.0000000Z');\
                 INSERT INTO saved_queries VALUES ('q2','translation','plain','plain','en','zh-CHS','ocr','2026-12-19T01:02:03.0000000Z',1,'youdao','Youdao','普通','1');\
                 INSERT INTO saved_results VALUES ('r2','q2','youdao','Youdao','youdao',0,'translation','普通','普通','普通','{}','',12,'2026-12-19T01:02:03.0000000Z');\
                 INSERT INTO saved_queries VALUES ('q3','ocr','hidden favorite','hidden','en','zh-CHS','manual','2026-12-18T01:02:03.0000000Z',0,'youdao','Youdao','hidden','1');\
                 INSERT INTO saved_queries VALUES ('q4','grammar','grammar favorite','grammar','en','en','manual','2026-12-17T01:02:03.0000000Z',1,'x','X','p','1');\
                 INSERT INTO favorites VALUES ('fq1','q1',NULL,'query note',0,'2026-12-20T01:02:04.0000000Z','2026-12-20T01:02:04.0000000Z');\
                 INSERT INTO favorites VALUES ('fr1','q1','r1','result note',0,'2026-12-20T01:02:05.0000000Z','2026-12-20T01:02:05.0000000Z');\
                 INSERT INTO favorites VALUES ('fq3','q3',NULL,'hidden note',1,'2026-12-18T01:02:04.0000000Z','2026-12-18T01:02:04.0000000Z');\
                 INSERT INTO favorites VALUES ('fq4','q4',NULL,'grammar note',0,'2026-12-17T01:02:04.0000000Z','2026-12-17T01:02:04.0000000Z');\
                 INSERT INTO favorite_tags VALUES ('fr1','zeta');\
                 INSERT INTO favorite_tags VALUES ('fr1','alpha');\
                 INSERT INTO favorite_tags VALUES ('fq1','query-tag');\
                 INSERT INTO favorite_tags VALUES ('fq3','hidden-tag');",
            )
            .unwrap();
        drop(connection);

        let imported = import_legacy_history(&db, 100).unwrap();
        assert_eq!(imported.len(), 6);
        let singles = imported
            .iter()
            .filter(|e| e.query.is_none())
            .collect::<Vec<_>>();
        assert_eq!(singles.len(), 3);
        assert_eq!(singles[0].service_id, "youdao");
        assert_eq!(singles[0].translation, "selected translation");
        assert!(singles[0].favorite);
        assert_eq!(singles[0].note, "result note");
        assert_eq!(singles[0].tags, ["alpha", "zeta"]);
        assert!(!singles[1].favorite);
        assert_eq!(singles[1].kind, HistoryKind::ScreenshotTranslation);
        let groups = imported
            .iter()
            .filter(|e| e.query.is_some())
            .collect::<Vec<_>>();
        assert!(groups.iter().all(|e| e.hidden && e.favorite));
        assert_eq!(groups[0].note, "query note");
        assert_eq!(groups[0].tags, ["query-tag"]);
        assert_eq!(groups[1].kind, HistoryKind::Ocr);
        assert!(groups[1].pinned);
        assert_eq!(groups[1].note, "hidden note");
        assert_eq!(groups[1].tags, ["hidden-tag"]);
        assert_eq!(groups[2].kind, HistoryKind::Grammar);
        assert_eq!(groups[2].note, "grammar note");
        let limited = import_legacy_history(&db, 1).unwrap();
        assert_eq!(limited.len(), 4);
        assert_eq!(limited.iter().filter(|e| !e.hidden).count(), 1);
        rusqlite::Connection::open(&db).unwrap().execute_batch(
            "INSERT INTO saved_results SELECT 'alt', query_id, 'deepl', 'DeepL', 'deepl', 1, content_type, 'alternate', plain_search_text, preview_text, payload_json, search_text, latency_ms, created_utc FROM saved_results WHERE id='r1';
             INSERT INTO favorites SELECT 'fav-alt', query_id, 'alt', 'other note', 1, created_utc, updated_utc FROM favorites WHERE id='fr1';
             INSERT INTO favorite_tags VALUES ('fav-alt','alternate-tag');"
        ).unwrap();
        rusqlite::Connection::open(&db).unwrap().execute("UPDATE saved_results SET payload_json=CASE WHEN id='alt' THEN ?1 ELSE 'broken' END",[r#"{"WordResult":{"Examples":["legacy example"]}}"#]).unwrap();
        let all = import_legacy_history(&db, 1).unwrap();
        assert_eq!(all.len(), 5);
        let group = all.iter().find(|e| e.note == "query note").unwrap();
        assert_eq!(
            group
                .snapshot_results()
                .map(|r| r.service_id)
                .collect::<Vec<_>>(),
            ["youdao", "deepl"]
        );
        let alt = all.iter().find(|e| e.service == "DeepL").unwrap();
        assert!(group.dictionary.is_none());
        assert_eq!(
            alt.dictionary.as_ref().unwrap().examples,
            ["legacy example"]
        );
        assert_eq!(
            group.snapshot_results().nth(1).unwrap().dictionary,
            alt.dictionary
        );
        assert_eq!(alt.service_id, "deepl");
        assert!(alt.favorite && alt.hidden && alt.pinned);
        assert_eq!(alt.tags, ["alternate-tag"]);
        assert_eq!(alt.translation, "alternate");
        std::fs::remove_file(db).unwrap();
    }

    #[test]
    fn missing_legacy_database_is_empty() {
        assert!(
            import_legacy_history(&path("missing-db"), 100)
                .unwrap()
                .is_empty()
        );
    }

    #[test]
    #[ignore = "reads the developer's local Easydict database"]
    fn live_reads_local_legacy_database() {
        let database = std::path::PathBuf::from(std::env::var("LOCALAPPDATA").unwrap())
            .join("Easydict")
            .join("saved_items.db");
        println!(
            "database={} exists={}",
            database.display(),
            database.exists()
        );
        match import_legacy_history(&database, 1000) {
            Ok(items) => println!("live import count={}", items.len()),
            Err(error) => panic!("live import failed: {error}"),
        }
    }
}
