//! Rust-native translation history ledger (JSON, atomic write).
//! This is deliberately independent of the legacy SQLite `saved_items.db`:
//! importing old history/favorites remains a separate migration step.

use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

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
}
