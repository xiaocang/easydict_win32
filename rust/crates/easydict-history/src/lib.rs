//! Rust-native translation history ledger (JSON, atomic write).
//! This is deliberately independent of the legacy SQLite `saved_items.db`:
//! the one-time importer reads legacy data without changing the source database.

use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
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
/// favorites tables are present. Favorites of non-preview
/// results, and the legacy pinned flag are not imported yet. The caller decides
/// whether import is needed and persists.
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
                COALESCE(r.plain_text, q.preview_text), q.source_language, q.target_language, q.mode, q.source_kind, CASE WHEN q.mode = 'grammar' THEN r.payload_json END, \
                COALESCE(fr.id, fq.id), COALESCE(fr.note, fq.note, '') \
         FROM saved_queries q \
         LEFT JOIN saved_results r ON r.query_id = q.id AND r.provider_id = q.preview_provider_id \
         LEFT JOIN favorites fq ON fq.query_id = q.id AND fq.result_id IS NULL \
         LEFT JOIN favorites fr ON fr.query_id = q.id AND fr.result_id = r.id \
         WHERE (fq.id IS NOT NULL OR fr.id IS NOT NULL OR q.id IN ( \
             SELECT id FROM saved_queries WHERE history_visible = 1 AND mode IN ('translation','ocr','grammar') \
             ORDER BY created_utc DESC LIMIT ?1)) \
           AND q.mode IN ('translation','ocr','grammar') \
         ORDER BY q.created_utc DESC"
    } else {
        "SELECT q.created_utc, q.preview_provider_name, q.source_text, \
                COALESCE(r.plain_text, q.preview_text), q.source_language, q.target_language, q.mode, q.source_kind, CASE WHEN q.mode = 'grammar' THEN r.payload_json END \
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
            row.get::<_, Option<String>>(8)?.and_then(|payload| {
                let data: serde_json::Value = serde_json::from_str(&payload).ok()?;
                data.get("Explanation")
                    .or_else(|| data.get("explanation"))?
                    .as_str()
                    .map(str::to_owned)
            }),
            favorite_id,
            favorite_note,
        ))
    })?;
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
            explanation,
            favorite_id,
            favorite_note,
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
            explanation,
            kind,
            created_at: parsed.timestamp().max(0) as u64,
            service,
            source,
            translation,
            from,
            to,
            favorite,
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
    #[serde(default)]
    pub kind: HistoryKind,
    pub created_at: u64,
    pub service: String,
    pub source: String,
    pub translation: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub explanation: Option<String>,
    pub from: String,
    pub to: String,
    #[serde(default)]
    pub favorite: bool,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub note: String,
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

pub struct HistoryStore {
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

    /// Adds newest-first. Repeating the exact same service/source/translation
    /// refreshes its timestamp instead of creating duplicate rows while
    /// preserving favorite state, notes, and tags. Favorites survive retention
    /// pruning and capacity trimming.
    pub fn add(&mut self, mut entry: HistoryEntry, retention_days: u32) -> usize {
        let now = if entry.created_at == 0 {
            now_seconds()
        } else {
            entry.created_at
        };
        entry.created_at = now;
        if let Some(position) = self.entries.iter().position(|existing| {
            existing.kind == entry.kind
                && existing.service == entry.service
                && existing.source == entry.source
                && existing.translation == entry.translation
                && existing.from == entry.from
                && existing.to == entry.to
        }) {
            let existing = self.entries.remove(position);
            entry.favorite |= existing.favorite;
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
            self.entries
                .retain(|item| item.favorite || item.created_at >= cutoff);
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

    pub fn clear(&mut self) {
        self.entries.clear();
    }

    pub fn favorite_count(&self) -> usize {
        self.entries.iter().filter(|entry| entry.favorite).count()
    }

    /// Marks one entry as favorite. Removing the favorite clears its note and
    /// tags, matching the legacy favorites record lifecycle.
    pub fn set_favorite(&mut self, index: usize, favorite: bool) -> Option<bool> {
        let entry = self.entries.get_mut(index)?;
        entry.favorite = favorite;
        if !favorite {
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
        let query = query.trim().to_lowercase();
        self.entries
            .iter()
            .enumerate()
            .filter(|(_, entry)| {
                if favorites_only && !entry.favorite {
                    return false;
                }
                if query.is_empty() {
                    return true;
                }
                entry.source.to_lowercase().contains(&query)
                    || entry.translation.to_lowercase().contains(&query)
                    || entry
                        .explanation
                        .as_ref()
                        .is_some_and(|why| why.to_lowercase().contains(&query))
                    || entry.kind.label().to_lowercase().contains(&query)
                    || entry.service.to_lowercase().contains(&query)
                    || entry.from.to_lowercase().contains(&query)
                    || entry.to.to_lowercase().contains(&query)
                    || entry.note.to_lowercase().contains(&query)
                    || entry
                        .tags
                        .iter()
                        .any(|tag| tag.to_lowercase().contains(&query))
            })
            .map(|(index, _)| index)
            .collect()
    }

    /// Removes and returns one entry by current display index.
    pub fn remove(&mut self, index: usize) -> Option<HistoryEntry> {
        (index < self.entries.len()).then(|| self.entries.remove(index))
    }

    /// Atomic temp-file + rename replacement.
    pub fn save(&self) -> Result<(), std::io::Error> {
        if let Some(parent) = self.path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let bytes = serde_json::to_vec_pretty(&self.entries)
            .map_err(|error| std::io::Error::new(std::io::ErrorKind::InvalidData, error))?;
        let temp = self
            .path
            .with_extension(format!("tmp-{}", std::process::id()));
        std::fs::write(&temp, bytes)?;
        std::fs::rename(&temp, &self.path)?;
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
            kind: HistoryKind::Translation,
            explanation: None,
            created_at: 100,
            service: "Youdao".into(),
            source: source.into(),
            translation: "你好".into(),
            from: "auto".into(),
            to: "zh-CHS".into(),
            favorite: false,
            tags: Vec::new(),
            note: String::new(),
        }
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
                 INSERT INTO favorites VALUES ('fq3','q3',NULL,'hidden note',0,'2026-12-18T01:02:04.0000000Z','2026-12-18T01:02:04.0000000Z');\
                 INSERT INTO favorites VALUES ('fq4','q4',NULL,'grammar note',0,'2026-12-17T01:02:04.0000000Z','2026-12-17T01:02:04.0000000Z');\
                 INSERT INTO favorite_tags VALUES ('fr1','zeta');\
                 INSERT INTO favorite_tags VALUES ('fr1','alpha');\
                 INSERT INTO favorite_tags VALUES ('fq1','query-tag');\
                 INSERT INTO favorite_tags VALUES ('fq3','hidden-tag');",
            )
            .unwrap();
        drop(connection);

        let imported = import_legacy_history(&db, 100).unwrap();
        assert_eq!(imported.len(), 4);
        assert_eq!(imported[3].kind, HistoryKind::Grammar);
        assert_eq!(imported[3].note, "grammar note");
        assert_eq!(imported[0].source, "selected");
        assert_eq!(imported[0].translation, "selected translation");
        assert!(imported[0].favorite);
        assert_eq!(imported[0].note, "result note");
        assert_eq!(
            imported[0].tags,
            vec!["alpha".to_owned(), "zeta".to_owned()]
        );
        assert!(!imported[1].favorite);
        assert!(imported[1].note.is_empty());
        assert!(imported[1].tags.is_empty());
        assert_eq!(imported[1].kind, HistoryKind::ScreenshotTranslation);
        assert_eq!(imported[2].kind, HistoryKind::Ocr);
        assert_eq!(imported[2].source, "hidden favorite");
        assert!(imported[2].favorite);
        assert_eq!(imported[2].note, "hidden note");
        // Older favorites survive even when the visible history limit is full.
        let limited = import_legacy_history(&db, 1).unwrap();
        assert_eq!(limited.len(), 3);
        assert_eq!(limited[2].kind, HistoryKind::Grammar);
        assert_eq!(limited[0].source, "selected");
        assert_eq!(limited[1].note, "hidden note");
        assert_eq!(limited[1].tags, vec!["hidden-tag".to_owned()]);
        assert_eq!(imported[2].tags, vec!["hidden-tag".to_owned()]);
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
