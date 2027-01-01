//! Small dependency-free translation cache for the Rust rewrite.
//!
//! It complements, rather than replaces, the legacy SQLite cache: the WinUI
//! build remains runnable during migration. Entries are persisted as JSON with
//! a unique temporary file + rename, bounded by capacity and age, and evicted
//! least-recently-used first.

use easydict_core::TranslationResult;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{SystemTime, UNIX_EPOCH};

pub const DEFAULT_CAPACITY: usize = 500;
pub const DEFAULT_TTL_SECONDS: u64 = 24 * 60 * 60;

#[derive(Debug, Clone, Serialize, Deserialize)]
struct CacheEntry {
    result: Arc<TranslationResult>,
    created_at: u64,
    last_used: u64,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
struct Persisted {
    #[serde(skip)]
    clock: u64,
    entries: HashMap<Arc<str>, CacheEntry>,
}

#[derive(Debug, thiserror::Error)]
pub enum CacheError {
    #[error("cache I/O failed: {0}")]
    Io(#[from] std::io::Error),
    #[error("cache JSON failed: {0}")]
    Json(#[from] serde_json::Error),
}

pub struct TranslationCache {
    capacity: usize,
    ttl_seconds: u64,
    path: Option<PathBuf>,
    state: Mutex<Persisted>,
    writer: Mutex<()>,
}

impl TranslationCache {
    pub fn in_memory(capacity: usize, ttl_seconds: u64) -> Self {
        Self {
            capacity: capacity.max(1),
            ttl_seconds,
            path: None,
            state: Mutex::new(Persisted::default()),
            writer: Mutex::new(()),
        }
    }

    pub fn load_or_create(path: &Path, capacity: usize, ttl_seconds: u64) -> Self {
        let mut persisted = std::fs::read_to_string(path)
            .ok()
            .and_then(|text| serde_json::from_str::<Persisted>(&text).ok())
            .unwrap_or_default();
        persisted.clock = persisted
            .entries
            .values()
            .map(|e| e.last_used)
            .max()
            .unwrap_or_default();
        Self {
            capacity: capacity.max(1),
            ttl_seconds,
            path: Some(path.to_owned()),
            state: Mutex::new(persisted),
            writer: Mutex::new(()),
        }
    }

    pub fn cache_key(service: &str, from: &str, to: &str, text: &str) -> String {
        format!("{service}\u{1f}{from}\u{1f}{to}\u{1f}{text}")
    }

    pub fn len(&self) -> usize {
        self.state.lock().expect("cache lock").entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// Returns a cached result and marks it most-recently used.
    pub fn get(&self, key: &str) -> Option<TranslationResult> {
        self.get_at(key, now_seconds())
    }

    fn get_at(&self, key: &str, now: u64) -> Option<TranslationResult> {
        let mut state = self.state.lock().expect("cache lock");
        let expired = state.entries.get(key).is_some_and(|entry| {
            self.ttl_seconds > 0 && now.saturating_sub(entry.created_at) >= self.ttl_seconds
        });
        if expired {
            state.entries.remove(key);
            return None;
        }
        state.clock = state.clock.max(now).saturating_add(1);
        let stamp = state.clock;
        let entry = state.entries.get_mut(key)?;
        entry.last_used = stamp;
        Some((*entry.result).clone())
    }

    /// Inserts a result and persists it when a path was configured.
    pub fn put(&self, key: String, result: TranslationResult) -> Result<(), CacheError> {
        // Serialize writers so an older snapshot cannot overwrite a newer one.
        let _writer = self.writer.lock().expect("cache writer");
        let now = now_seconds();
        let mut state = self.state.lock().expect("cache lock");
        state.entries.retain(|_, entry| {
            !(self.ttl_seconds > 0 && now.saturating_sub(entry.created_at) >= self.ttl_seconds)
        });
        state.clock = state.clock.max(now).saturating_add(1);
        let stamp = state.clock;
        state.entries.insert(
            key.into(),
            CacheEntry {
                result: Arc::new(result),
                created_at: now,
                last_used: stamp,
            },
        );
        while state.entries.len() > self.capacity {
            let Some(oldest) = state
                .entries
                .iter()
                .min_by_key(|(_, entry)| entry.last_used)
                .map(|(key, _)| key.clone())
            else {
                break;
            };
            state.entries.remove(&oldest);
        }
        if self.path.is_none() {
            return Ok(());
        }
        let snapshot = state.clone();
        drop(state);
        self.persist(&snapshot)
    }

    fn persist(&self, state: &Persisted) -> Result<(), CacheError> {
        let Some(path) = self.path.as_ref() else {
            return Ok(());
        };
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let json = serde_json::to_vec(state)?;
        let temp = path.with_extension(format!("tmp-{}", std::process::id()));
        std::fs::write(&temp, json)?;
        std::fs::rename(&temp, path)?;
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

    fn result(text: &str) -> TranslationResult {
        TranslationResult {
            explanation: None,
            dictionary: None,
            service: "Test".into(),
            text: text.into(),
            from: "en".into(),
            to: "zh-CHS".into(),
        }
    }

    fn temp_path(name: &str) -> PathBuf {
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!(
            "easydict-cache-{name}-{}-{nonce}.json",
            std::process::id()
        ))
    }

    #[test]
    fn key_separates_every_dimension() {
        assert_ne!(
            TranslationCache::cache_key("youdao", "auto", "zh-CHS", "hello"),
            TranslationCache::cache_key("google", "auto", "zh-CHS", "hello")
        );
        assert_ne!(
            TranslationCache::cache_key("youdao", "auto", "zh-CHS", "hello"),
            TranslationCache::cache_key("youdao", "auto", "en", "hello")
        );
    }

    #[test]
    fn lru_evicts_least_recently_used() {
        let cache = TranslationCache::in_memory(2, 3600);
        cache.put("a".into(), result("A")).unwrap();
        cache.put("b".into(), result("B")).unwrap();
        assert_eq!(cache.get("a").unwrap().text, "A");
        cache.put("c".into(), result("C")).unwrap();
        assert!(cache.get("a").is_some());
        assert!(cache.get("b").is_none());
        assert!(cache.get("c").is_some());
    }

    #[test]
    fn ttl_expiry_is_enforced() {
        let cache = TranslationCache::in_memory(2, 100);
        cache.put("a".into(), result("A")).unwrap();
        assert!(cache.get_at("a", now_seconds() + 101).is_none());
        assert!(cache.is_empty());
    }

    #[test]
    fn persists_and_reloads_across_instances() {
        let path = temp_path("reload");
        let cache = TranslationCache::load_or_create(&path, 10, 3600);
        let key = TranslationCache::cache_key("youdao", "auto", "zh-CHS", "hello");
        cache.put(key.clone(), result("你好")).unwrap();
        let reloaded = TranslationCache::load_or_create(&path, 10, 3600);
        assert_eq!(reloaded.get(&key).unwrap().text, "你好");
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn additive_dictionary_schema_keeps_old_entries_readable() {
        let path = temp_path("dictionary");
        let legacy = serde_json::json!({"entries":{"old":{"result":{"service":"Old","text":"旧","from":"en","to":"zh"},"created_at":now_seconds(),"last_used":42}}});
        std::fs::write(&path, legacy.to_string()).unwrap();
        let cache = TranslationCache::load_or_create(&path, 10, 3600);
        assert!(cache.get("old").unwrap().dictionary.is_none());
        let mut rich = result("世界");
        rich.dictionary = easydict_core::dictionary::Dictionary {
            uk: "wɜːld".into(),
            alternatives: vec!["全球".into()],
            ..Default::default()
        }
        .boxed();
        cache.put("rich".into(), rich.clone()).unwrap();
        let reloaded = TranslationCache::load_or_create(&path, 10, 3600);
        assert_eq!(reloaded.get("rich"), Some(rich));
        assert_eq!(reloaded.get("old").unwrap().text, "旧");
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn reload_preserves_logical_clock_when_wall_clock_lags() {
        let path = temp_path("lru");
        let cache = TranslationCache::load_or_create(&path, 2, 3600);
        cache.put("a".into(), result("A")).unwrap();
        cache.get_at("a", now_seconds() + 1000).unwrap();
        cache.put("b".into(), result("B")).unwrap();
        let cache = TranslationCache::load_or_create(&path, 2, 3600);
        cache.get("a").unwrap();
        cache.put("c".into(), result("C")).unwrap();
        assert!(cache.get("b").is_none());
        assert!(cache.get("a").is_some());
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn corrupt_disk_cache_starts_empty_without_deleting_file() {
        let path = temp_path("corrupt");
        std::fs::write(&path, b"not JSON").unwrap();
        let cache = TranslationCache::load_or_create(&path, 10, 3600);
        assert!(cache.is_empty());
        assert_eq!(std::fs::read(&path).unwrap(), b"not JSON");
        std::fs::remove_file(path).unwrap();
    }
}
