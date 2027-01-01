//! Rust-native translation history ledger (JSON, atomic write).
//! This is deliberately independent of the legacy SQLite `saved_items.db`:
//! importing old history/favorites remains a separate migration step.

use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

#[derive(Debug, thiserror::Error)]
pub enum ImportError {
    #[error("cannot read legacy SQLite history: {0}")]
    Sqlite(#[from] rusqlite::Error),
    #[error("invalid legacy created_utc timestamp: {0}")]
    Timestamp(String),
}

/// Opens the WinUI `saved_items.db` strictly read-only and imports visible
/// translation history. Favorites, tags, grammar/OCR rows and notes are not
/// imported yet. The caller decides whether import is needed and persists.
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
    let mut statement = connection.prepare(
        "SELECT q.created_utc, q.preview_provider_name, q.source_text, \
                COALESCE(r.plain_text, q.preview_text), q.source_language, q.target_language \
         FROM saved_queries q \
         LEFT JOIN saved_results r ON r.query_id = q.id AND r.provider_id = q.preview_provider_id \
         WHERE q.history_visible = 1 AND q.mode = 'translation' \
         ORDER BY q.created_utc DESC LIMIT ?1",
    )?;
    let rows = statement.query_map([capacity as i64], |row| {
        Ok((
            row.get::<_, String>(0)?,
            row.get::<_, String>(1)?,
            row.get::<_, String>(2)?,
            row.get::<_, String>(3)?,
            row.get::<_, String>(4)?,
            row.get::<_, String>(5)?,
        ))
    })?;
    let mut entries = Vec::new();
    for row in rows {
        let (created, service, source, translation, from, to) = row?;
        let parsed = chrono::DateTime::parse_from_rfc3339(&created)
            .map_err(|_| ImportError::Timestamp(created.clone()))?;
        entries.push(HistoryEntry {
            created_at: parsed.timestamp().max(0) as u64,
            service,
            source,
            translation,
            from,
            to,
        });
    }
    Ok(entries)
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HistoryEntry {
    pub created_at: u64,
    pub service: String,
    pub source: String,
    pub translation: String,
    pub from: String,
    pub to: String,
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
    /// refreshes its timestamp instead of creating duplicate rows.
    pub fn add(&mut self, mut entry: HistoryEntry, retention_days: u32) -> usize {
        let now = if entry.created_at == 0 {
            now_seconds()
        } else {
            entry.created_at
        };
        entry.created_at = now;
        self.entries.retain(|existing| {
            !(existing.service == entry.service
                && existing.source == entry.source
                && existing.translation == entry.translation
                && existing.from == entry.from
                && existing.to == entry.to)
        });
        self.entries.insert(0, entry);
        let cutoff = now.saturating_sub(retention_days as u64 * 86_400);
        if retention_days > 0 {
            self.entries.retain(|item| item.created_at >= cutoff);
        }
        let before = self.entries.len();
        self.entries.truncate(self.capacity);
        before - self.entries.len()
    }

    pub fn clear(&mut self) {
        self.entries.clear();
    }

    /// Returns newest-first indices whose source, translation, service or
    /// language codes contain the query, case-insensitively. A blank query
    /// returns every index.
    pub fn matching_indices(&self, query: &str) -> Vec<usize> {
        let query = query.trim().to_lowercase();
        if query.is_empty() {
            return (0..self.entries.len()).collect();
        }
        self.entries
            .iter()
            .enumerate()
            .filter(|(_, entry)| {
                entry.source.to_lowercase().contains(&query)
                    || entry.translation.to_lowercase().contains(&query)
                    || entry.service.to_lowercase().contains(&query)
                    || entry.from.to_lowercase().contains(&query)
                    || entry.to.to_lowercase().contains(&query)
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
            created_at: 100,
            service: "Youdao".into(),
            source: source.into(),
            translation: "你好".into(),
            from: "auto".into(),
            to: "zh-CHS".into(),
        }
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
    fn imports_only_visible_translation_history_with_joined_result() {
        let db = path("legacy-db");
        let connection = rusqlite::Connection::open(&db).unwrap();
        connection.execute_batch(
            "CREATE TABLE saved_queries (id TEXT PRIMARY KEY, mode TEXT NOT NULL, source_text TEXT NOT NULL, source_search_text TEXT NOT NULL, source_language TEXT NOT NULL, target_language TEXT NOT NULL, source_kind TEXT NOT NULL, created_utc TEXT NOT NULL, history_visible INTEGER NOT NULL, preview_provider_id TEXT NOT NULL, preview_provider_name TEXT NOT NULL, preview_text TEXT NOT NULL, success_result_count INTEGER NOT NULL);\
             CREATE TABLE saved_results (id TEXT PRIMARY KEY, query_id TEXT NOT NULL, provider_id TEXT NOT NULL, provider_name TEXT NOT NULL, provider_search_text TEXT NOT NULL, display_order INTEGER NOT NULL, content_type TEXT NOT NULL, plain_text TEXT NOT NULL, plain_search_text TEXT NOT NULL, preview_text TEXT NOT NULL, payload_json TEXT NOT NULL, search_text TEXT NOT NULL, latency_ms INTEGER NOT NULL, created_utc TEXT NOT NULL);\
             INSERT INTO saved_queries VALUES ('q1','translation','hello','hello','en','zh-CHS','manual','2026-12-20T01:02:03.0000000Z',1,'youdao','Youdao','preview','1');\
             INSERT INTO saved_results VALUES ('r1','q1','youdao','Youdao','youdao',0,'translation','你好','你好','preview','{}','',12,'2026-12-20T01:02:03.0000000Z');\
             INSERT INTO saved_queries VALUES ('q2','grammar','bad grammar','bad grammar','en','en','manual','2026-12-21T01:02:03.0000000Z',1,'x','X','p','1');\
             INSERT INTO saved_queries VALUES ('q3','translation','hidden','hidden','en','zh-CHS','manual','2026-12-22T01:02:03.0000000Z',0,'youdao','Youdao','p','1');",
        )
        .unwrap();
        drop(connection);
        let imported = import_legacy_history(&db, 100).unwrap();
        assert_eq!(imported.len(), 1);
        assert_eq!(imported[0].source, "hello");
        assert_eq!(imported[0].translation, "你好");
        assert_eq!(imported[0].service, "Youdao");
        assert_eq!(imported[0].to, "zh-CHS");
        assert_eq!(imported[0].created_at, 1_797_728_523);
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
