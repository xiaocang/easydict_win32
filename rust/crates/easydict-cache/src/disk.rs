//! SQLite stores digests and results, never the full request keys. Only the
//! compact timestamp index is read when a worker opens the database.
use super::*;
use rusqlite::{Connection, Transaction, params};
use serde::Deserialize;

#[derive(Deserialize)]
struct Legacy {
    entries: HashMap<String, LegacyEntry>,
}
#[derive(Deserialize)]
struct LegacyEntry {
    result: TranslationResult,
    created_at: u64,
    last_used: u64,
}

fn write(
    tx: &Transaction<'_>,
    key: Key,
    result: &TranslationResult,
    created: u64,
    used: u64,
) -> Result<(), CacheError> {
    tx.prepare_cached(
        "INSERT OR REPLACE INTO translations(digest,result,created,used) VALUES(?,?,?,?)",
    )?
    .execute(params![key, serde_json::to_vec(result)?, created, used])?;
    Ok(())
}

fn prune(tx: &Transaction<'_>, capacity: usize, cutoff: Option<u64>) -> rusqlite::Result<()> {
    if let Some(cutoff) = cutoff {
        tx.execute("DELETE FROM translations WHERE created <= ?", [cutoff])?;
    }
    tx.execute(
        "DELETE FROM translations WHERE digest IN
        (SELECT digest FROM translations ORDER BY used DESC, digest DESC LIMIT -1 OFFSET ?)",
        [capacity as i64],
    )?;
    Ok(())
}

impl State {
    pub(super) fn open(
        &mut self,
        path: &Path,
        capacity: usize,
        cutoff: Option<u64>,
    ) -> Result<(), CacheError> {
        if self.db.is_some() {
            return Ok(());
        }
        if let Some(dir) = path.parent() {
            std::fs::create_dir_all(dir)?;
        }
        let mut db = Connection::open(path)?;
        db.busy_timeout(std::time::Duration::from_millis(200))?;
        // Cache rows are reproducible. WAL + NORMAL avoids a synchronous
        // device flush for each translation. A power loss may lose recent hits.
        db.pragma_update_and_check(None, "journal_mode", "WAL", |_| Ok(()))?;
        db.pragma_update(None, "synchronous", "NORMAL")?;
        let tx = db.transaction()?;
        tx.execute_batch("CREATE TABLE IF NOT EXISTS translations(
            digest BLOB PRIMARY KEY, result BLOB NOT NULL, created INTEGER NOT NULL, used INTEGER NOT NULL
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS recent ON translations(used);
        CREATE INDEX IF NOT EXISTS expiry ON translations(created);")?;
        if tx.query_row("PRAGMA user_version", [], |r| r.get::<_, i32>(0))? == 0 {
            if let Some(old) = std::fs::read(path.with_extension("json"))
                .ok()
                .and_then(|v| serde_json::from_slice::<Legacy>(&v).ok())
            {
                for (key, e) in old.entries {
                    if cutoff.is_none_or(|t| e.created_at > t) && e.last_used < i64::MAX as u64 {
                        write(&tx, digest(&key), &e.result, e.created_at, e.last_used)?;
                    }
                }
            }
            tx.execute_batch("PRAGMA user_version=1")?;
        }
        prune(&tx, capacity, cutoff)?;
        let mut entries = HashMap::new();
        {
            let mut index = tx.prepare("SELECT digest,created,used FROM translations")?;
            let rows = index.query_map([], |r| {
                Ok((
                    r.get::<_, Key>(0)?,
                    Entry {
                        result: None,
                        created: r.get(1)?,
                        used: r.get(2)?,
                    },
                ))
            })?;
            for row in rows {
                let (key, entry) = row?;
                entries.insert(key, entry);
            }
        }
        tx.commit()?;
        self.clock = entries.values().map(|e| e.used).max().unwrap_or_default();
        self.entries = entries;
        self.db = Some(db);
        Ok(())
    }

    pub(super) fn flush(&mut self, capacity: usize, cutoff: Option<u64>) -> Result<(), CacheError> {
        let Some(db) = &mut self.db else {
            return Ok(());
        };
        let tx = db.transaction()?;
        for key in &self.dirty {
            if let Some(entry) = self.entries.get(key) {
                write(
                    &tx,
                    *key,
                    entry.result.as_ref().expect("new value"),
                    entry.created,
                    entry.used,
                )?;
            }
        }
        for key in self.touched.difference(&self.dirty) {
            if let Some(entry) = self.entries.get(key) {
                tx.prepare_cached("UPDATE translations SET used=? WHERE digest=?")?
                    .execute(params![entry.used, key])?;
            }
        }
        prune(&tx, capacity, cutoff)?;
        tx.commit()?;
        self.dirty.clear();
        self.touched.clear();
        Ok(())
    }
}
