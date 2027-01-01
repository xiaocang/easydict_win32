//! Bounded translation cache. Disk access is confined to worker threads.
mod disk;
use easydict_core::TranslationResult;
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{SystemTime, UNIX_EPOCH};

pub const DEFAULT_CAPACITY: usize = 500;
pub const DEFAULT_TTL_SECONDS: u64 = 24 * 60 * 60;
type Key = [u8; 32];
fn digest(key: &str) -> Key {
    Sha256::digest(key.as_bytes()).into()
}

struct Entry {
    result: Option<TranslationResult>,
    created: u64,
    used: u64,
}
#[derive(Default)]
struct State {
    clock: u64,
    entries: HashMap<Key, Entry>,
    db: Option<rusqlite::Connection>,
    dirty: HashSet<Key>,
    touched: HashSet<Key>,
}

#[derive(Debug, thiserror::Error)]
pub enum CacheError {
    #[error("cache I/O failed: {0}")]
    Io(#[from] std::io::Error),
    #[error("cache JSON failed: {0}")]
    Json(#[from] serde_json::Error),
    #[error("cache database failed: {0}")]
    Database(#[from] rusqlite::Error),
}

pub struct TranslationCache {
    capacity: usize,
    ttl_seconds: u64,
    path: Option<PathBuf>,
    state: Mutex<State>,
}

impl TranslationCache {
    pub fn in_memory(capacity: usize, ttl_seconds: u64) -> Self {
        Self {
            capacity: capacity.max(1),
            ttl_seconds,
            path: None,
            state: Mutex::default(),
        }
    }

    /// Opening and legacy import are lazy. The sibling .json is left intact.
    pub fn load_or_create(path: &Path, capacity: usize, ttl_seconds: u64) -> Self {
        Self {
            path: Some(path.with_extension("db")),
            ..Self::in_memory(capacity, ttl_seconds)
        }
    }

    pub fn cache_key(service: &str, from: &str, to: &str, text: &str) -> String {
        format!("{service}\u{1f}{from}\u{1f}{to}\u{1f}{text}")
    }

    fn cutoff(&self, now: u64) -> Option<u64> {
        (self.ttl_seconds > 0)
            .then(|| now.checked_sub(self.ttl_seconds))
            .flatten()
    }
    fn init(&self, state: &mut State, now: u64) -> Result<(), CacheError> {
        if let Some(path) = &self.path {
            state.open(path, self.capacity, self.cutoff(now))?;
        }
        Ok(())
    }
    pub fn len(&self) -> usize {
        let mut state = self.state.lock().expect("cache lock");
        let now = now_seconds();
        let _ = self.init(&mut state, now);
        state
            .entries
            .values()
            .filter(|e| self.cutoff(now).is_none_or(|t| e.created > t))
            .count()
    }
    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// Nonblocking UI fast path. Never opens a database or waits on SQLite.
    pub fn get_hot(&self, key: &str) -> Option<TranslationResult> {
        let mut state = self.state.try_lock().ok()?;
        self.lookup(&mut state, digest(key), now_seconds(), false)
    }
    pub fn get(&self, key: &str) -> Option<TranslationResult> {
        self.get_at(key, now_seconds())
    }
    fn get_at(&self, key: &str, now: u64) -> Option<TranslationResult> {
        let mut state = self.state.lock().expect("cache lock");
        self.init(&mut state, now).ok()?;
        self.lookup(&mut state, digest(key), now, true)
    }
    fn lookup(
        &self,
        state: &mut State,
        key: Key,
        now: u64,
        read: bool,
    ) -> Option<TranslationResult> {
        let entry = state.entries.get_mut(&key)?;
        if self.cutoff(now).is_some_and(|t| entry.created <= t) {
            state.entries.remove(&key);
            return None;
        }
        if read && entry.result.is_none() {
            let bytes = state
                .db
                .as_ref()?
                .prepare_cached("SELECT result FROM translations WHERE digest=?")
                .ok()?
                .query_row([key], |row| row.get::<_, Vec<u8>>(0))
                .ok()?;
            entry.result = serde_json::from_slice(&bytes).ok();
        }
        let result = entry.result.as_ref()?.clone();
        state.clock = state.clock.max(now).saturating_add(1);
        entry.used = state.clock;
        if state.db.is_some() {
            state.touched.insert(key);
        }
        Some(result)
    }
    pub fn put(&self, key: String, result: TranslationResult) -> Result<(), CacheError> {
        let mut state = self.state.lock().expect("cache lock");
        let now = now_seconds();
        self.init(&mut state, now)?;
        let cutoff = self.cutoff(now);
        if let Some(t) = cutoff {
            state.entries.retain(|_, e| e.created > t);
        }
        let key = digest(&key);
        let used = state.clock.max(now).saturating_add(1);
        state.clock = used;
        state.entries.insert(
            key,
            Entry {
                result: Some(result),
                created: now,
                used,
            },
        );
        if state.entries.len() > self.capacity {
            let oldest = *state
                .entries
                .iter()
                .min_by_key(|(k, e)| (e.used, **k))
                .unwrap()
                .0;
            state.entries.remove(&oldest);
            state.dirty.remove(&oldest);
            state.touched.remove(&oldest);
        }
        if state.db.is_some() {
            state.dirty.insert(key);
            state.flush(self.capacity, cutoff)?;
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
    fn lazy_migration_skips_expired_results_and_never_reimports_evictions() {
        let path = temp_path("migration");
        let db = path.with_extension("db");
        let now = now_seconds();
        let old = serde_json::json!({"entries":{
            "old":{"result":result("expired"),"created_at":now-3601,"last_used":45},
            "warm":{"result":result("kept"),"created_at":now,"last_used":44}
        }})
        .to_string();
        std::fs::write(&path, &old).unwrap();
        let cache = TranslationCache::load_or_create(&db, 1, 3600);
        assert!(cache.get_hot("warm").is_none());
        assert!(!db.exists());
        assert_eq!(cache.len(), 1);
        assert!(cache.get_hot("warm").is_none());
        assert!(cache.get("old").is_none());
        assert_eq!(cache.get("warm"), Some(result("kept")));
        assert_eq!(cache.get_hot("warm"), Some(result("kept")));
        cache.put("new".into(), result("fresh")).unwrap();
        drop(cache);
        let cache = TranslationCache::load_or_create(&db, 10, 3600);
        assert_eq!(cache.len(), 1);
        assert!(cache.get("warm").is_none());
        assert_eq!(cache.get("new"), Some(result("fresh")));
        assert_eq!(std::fs::read_to_string(&path).unwrap(), old);
        drop(cache);
        std::fs::remove_file(path).unwrap();
        std::fs::remove_file(db).unwrap();
    }

    #[test]
    fn only_modified_rows_are_written_and_hot_reads_never_wait() {
        let path = temp_path("delta").with_extension("db");
        let cache = TranslationCache::load_or_create(&path, 3, 3600);
        for key in ["a", "b", "c"] {
            cache.put(key.into(), result(key)).unwrap();
        }
        let db = rusqlite::Connection::open(&path).unwrap();
        db.execute_batch("CREATE TABLE writes(n INTEGER);
            CREATE TRIGGER trace AFTER INSERT ON translations BEGIN INSERT INTO writes VALUES(1); END;").unwrap();
        assert_eq!(cache.get_hot("a"), Some(result("a")));
        {
            let _guard = cache.state.lock().unwrap();
            assert!(cache.get_hot("a").is_none());
        }
        cache.put("d".into(), result("d")).unwrap();
        assert_eq!(
            db.query_row("SELECT count(*) FROM writes", [], |r| r.get::<_, u32>(0))
                .unwrap(),
            1
        );
        drop(cache);
        drop(db);
        let cache = TranslationCache::load_or_create(&path, 3, 3600);
        assert!(cache.get("b").is_none());
        for key in ["a", "c", "d"] {
            assert_eq!(cache.get(key), Some(result(key)));
        }
        drop(cache);
        std::fs::remove_file(path).unwrap();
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
        drop(reloaded);
        drop(cache);
        std::fs::remove_file(path.with_extension("db")).unwrap();
        if path.exists() {
            std::fs::remove_file(path).unwrap();
        }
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
        drop(reloaded);
        drop(cache);
        std::fs::remove_file(path.with_extension("db")).unwrap();
        if path.exists() {
            std::fs::remove_file(path).unwrap();
        }
    }

    #[test]
    fn reload_preserves_logical_clock_when_wall_clock_lags() {
        let path = temp_path("lru");
        let cache = TranslationCache::load_or_create(&path, 2, 3600);
        cache.put("a".into(), result("A")).unwrap();
        cache.get_at("a", now_seconds() + 1000).unwrap();
        cache.put("b".into(), result("B")).unwrap();
        drop(cache);
        let cache = TranslationCache::load_or_create(&path, 2, 3600);
        cache.get("a").unwrap();
        cache.put("c".into(), result("C")).unwrap();
        assert!(cache.get("b").is_none());
        assert!(cache.get("a").is_some());
        drop(cache);
        std::fs::remove_file(path.with_extension("db")).unwrap();
        if path.exists() {
            std::fs::remove_file(path).unwrap();
        }
    }

    #[test]
    fn corrupt_disk_cache_starts_empty_without_deleting_file() {
        let path = temp_path("corrupt");
        std::fs::write(&path, b"not JSON").unwrap();
        let cache = TranslationCache::load_or_create(&path, 10, 3600);
        assert!(cache.is_empty());
        assert_eq!(std::fs::read(&path).unwrap(), b"not JSON");
        drop(cache);
        std::fs::remove_file(path.with_extension("db")).unwrap();
        if path.exists() {
            std::fs::remove_file(path).unwrap();
        }
    }
}
