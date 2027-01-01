//! Optional lookup in the original WinUI long-document cache. A match is
//! suitable for this job only: WinUI did not record model or glossary settings.
use super::Language;
use rusqlite::{Connection, OpenFlags, OptionalExtension, params};
use sha2::{Digest, Sha256};
use std::{collections::HashSet, path::Path, sync::Mutex, time::Duration};

struct Reader {
    db: Connection,
    service: String,
    from: String,
    to: String,
}

#[derive(Default)]
pub(super) struct Legacy {
    reader: Mutex<Option<Reader>>,
    hits: Mutex<HashSet<String>>,
    failed: std::sync::atomic::AtomicBool,
}

impl Legacy {
    pub fn new(path: Option<&Path>, service: String, from: Language, to: Language) -> Self {
        let Some(path) = path else {
            return Self::default();
        };
        let db =
            Connection::open_with_flags(path, OpenFlags::SQLITE_OPEN_READ_ONLY).and_then(|db| {
                db.busy_timeout(Duration::from_millis(150))?;
                Ok(db)
            });
        Self {
            failed: db.is_err().into(),
            reader: Mutex::new(db.ok().map(|db| Reader {
                db,
                service,
                // Both enums use identical names, including Auto and SimplifiedChinese.
                from: format!("{from:?}"),
                to: format!("{to:?}"),
            })),
            ..Self::default()
        }
    }

    pub fn lookup(&self, part: &str) -> Option<String> {
        let mut slot = self.reader.lock().ok()?;
        let reader = slot.as_ref()?;
        let hash: [u8; 32] = Sha256::digest(part.as_bytes()).into();
        let hit = reader
            .db
            .prepare_cached(
                "SELECT translated_text FROM translation_cache
            WHERE service_id=? AND from_lang=? AND to_lang=? AND source_hash=hex(?) AND source_text=?",
            )
            .and_then(|mut q| {
                q.query_row(
                    params![reader.service, reader.from, reader.to, hash, part],
                    |r| r.get::<_, String>(0),
                )
                .optional()
            });
        match hit {
            Ok(Some(text)) if !text.trim().is_empty() => {
                self.hits.lock().ok()?.insert(part.to_owned());
                Some(text)
            }
            Ok(_) => None,
            Err(_) => {
                // A missing, busy or incompatible database should not fail every span.
                *slot = None;
                self.failed
                    .store(true, std::sync::atomic::Ordering::Relaxed);
                None
            }
        }
    }
    pub fn contains(&self, part: &str) -> bool {
        self.hits.lock().unwrap().contains(part)
    }
    pub fn summary(&self) -> String {
        let count = self.hits.lock().unwrap().len();
        let mut text = if count == 0 {
            String::new()
        } else {
            format!(" · 原版缓存 {count} 个片段")
        };
        if self.failed.load(std::sync::atomic::Ordering::Relaxed) {
            text.push_str(" · 原版缓存读取失败，已跳过");
        }
        text
    }
}

#[cfg(test)]
pub(super) fn fixture(path: &Path) {
    let db = Connection::open(path).unwrap();
    db.execute_batch("CREATE TABLE translation_cache(
        service_id TEXT, from_lang TEXT, to_lang TEXT, source_hash TEXT, source_text TEXT, translated_text TEXT,
        hit_count INTEGER DEFAULT 0, UNIQUE(service_id,from_lang,to_lang,source_hash));
        INSERT INTO translation_cache VALUES('ollama','English','SimplifiedChinese',
        '2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824','hello','你好',9);").unwrap();
}

#[test]
fn strict_match_and_read_only() {
    use Language::{English as En, SimplifiedChinese as Zh};
    let path = std::env::temp_dir().join(format!(
        "legacy-{}.db",
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    assert!(
        Legacy::new(Some(&path), "ollama".into(), En, Zh)
            .lookup("hello")
            .is_none()
    );
    assert!(!path.exists());
    fixture(&path);
    let bytes = std::fs::read(&path).unwrap();
    {
        let cache = Legacy::new(Some(&path), "ollama".into(), En, Zh);
        assert_eq!(cache.lookup("hello").as_deref(), Some("你好"));
        assert!(cache.contains("hello"));
        assert_eq!(cache.lookup("Hello"), None);
        assert_eq!(
            Legacy::new(Some(&path), "youdao".into(), En, Zh).lookup("hello"),
            None
        );
        assert_eq!(
            Legacy::new(Some(&path), "ollama".into(), Zh, En).lookup("hello"),
            None
        );
        assert_eq!(
            Legacy::new(None, "ollama".into(), En, Zh).lookup("hello"),
            None
        );
    }
    assert_eq!(bytes, std::fs::read(&path).unwrap());
    std::fs::remove_file(path).unwrap();
}
