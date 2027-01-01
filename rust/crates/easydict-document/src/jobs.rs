//! Per-document journal. A committed span can be reused after interruption.
//! The default connection exists only for the lifetime of the current session.
use crate::{Completed, Format};
use rusqlite::{Connection, OptionalExtension, Result, params};
use std::path::{Path, PathBuf};

pub struct Store(Connection);

#[derive(Debug)]
pub struct Entry {
    pub id: i64,
    pub filename: String,
    pub service: String,
    pub updated: String,
    pub saved: usize,
    pub total: Option<usize>,
}

#[derive(Debug)]
pub struct Job {
    pub origin: Option<crate::pdf::Origin>,
    pub source: String,
    pub format: Format,
    pub path: Option<PathBuf>,
    pub pages: String,
    pub service: String,
    pub output: Option<PathBuf>,
    pub completed: Completed,
}

impl Store {
    pub fn session() -> Result<Self> {
        Self::init(Connection::open_in_memory()?)
    }
    pub fn open(path: &Path) -> Result<Self> {
        Self::init(Connection::open(path)?)
    }

    fn init(db: Connection) -> Result<Self> {
        db.execute_batch(
            "
            PRAGMA foreign_keys=ON;
            PRAGMA secure_delete=ON;
            CREATE TABLE IF NOT EXISTS jobs(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source TEXT NOT NULL,
                markdown INTEGER NOT NULL,
                path TEXT,
                pages TEXT NOT NULL,
                service TEXT NOT NULL,
                total INTEGER,
                output TEXT,
                updated TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
            );
            CREATE TABLE IF NOT EXISTS pdf_origins(job INTEGER PRIMARY KEY REFERENCES jobs(id) ON DELETE CASCADE, metadata TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS spans(
                job INTEGER NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
                source TEXT NOT NULL,
                translated TEXT NOT NULL,
                PRIMARY KEY(job,source)
            ) WITHOUT ROWID;
        ",
        )?;
        Ok(Self(db))
    }

    pub fn begin(
        &mut self,
        source: &str,
        format: Format,
        path: Option<&Path>,
        pages: &str,
        service: &str,
    ) -> Result<i64> {
        self.begin_with_origin(source, format, path, pages, service, None)
    }

    pub fn begin_with_origin(
        &mut self,
        source: &str,
        format: Format,
        path: Option<&Path>,
        pages: &str,
        service: &str,
        origin: Option<&crate::pdf::Origin>,
    ) -> Result<i64> {
        let tx = self.0.transaction()?;
        tx.execute(
            "INSERT INTO jobs(source,markdown,path,pages,service) VALUES(?,?,?,?,?)",
            params![
                source,
                format == Format::Markdown,
                path.map(|p| p.to_string_lossy()),
                pages,
                service
            ],
        )?;
        let id = tx.last_insert_rowid();
        if let Some(origin) = origin {
            let data = serde_json::to_string(origin)
                .map_err(|e| rusqlite::Error::ToSqlConversionFailure(Box::new(e)))?;
            tx.execute(
                "INSERT INTO pdf_origins(job,metadata) VALUES(?,?)",
                params![id, data],
            )?;
        }
        // Match the WinUI history FIFO independently for each store.
        tx.execute("DELETE FROM jobs WHERE id IN (SELECT id FROM jobs ORDER BY id DESC LIMIT -1 OFFSET 50)",[])?;
        tx.commit()?;
        Ok(id)
    }

    pub fn set_total(&self, id: i64, total: usize) -> Result<()> {
        self.0.execute(
            "UPDATE jobs SET total=?,updated=CURRENT_TIMESTAMP WHERE id=?",
            params![total, id],
        )?;
        Ok(())
    }

    pub fn save_span(&mut self, id: i64, source: &str, translated: &str) -> Result<()> {
        let tx = self.0.transaction()?;
        tx.execute(
            "INSERT OR REPLACE INTO spans(job,source,translated) VALUES(?,?,?)",
            params![id, source, translated],
        )?;
        // A previous export no longer represents the current draft.
        tx.execute(
            "UPDATE jobs SET updated=CURRENT_TIMESTAMP,output=NULL WHERE id=?",
            [id],
        )?;
        tx.commit()
    }

    pub fn exported(&self, id: i64, path: &Path) -> Result<()> {
        self.0.execute(
            "UPDATE jobs SET output=?,updated=CURRENT_TIMESTAMP WHERE id=?",
            params![path.to_string_lossy(), id],
        )?;
        Ok(())
    }

    pub fn list(&self) -> Result<Vec<Entry>> {
        let mut stmt = self.0.prepare(
            "SELECT id,path,service,updated,total,
            (SELECT COUNT(*) FROM spans WHERE job=jobs.id) FROM jobs ORDER BY updated DESC,id DESC",
        )?;
        stmt.query_map([], |row| {
            let path: Option<String> = row.get(1)?;
            Ok(Entry {
                id: row.get(0)?,
                filename: path
                    .as_deref()
                    .and_then(|s| Path::new(s).file_name())
                    .map(|s| s.to_string_lossy().into_owned())
                    .unwrap_or_else(|| "粘贴文本".into()),
                service: row.get(2)?,
                updated: row.get(3)?,
                total: row.get(4)?,
                saved: row.get(5)?,
            })
        })?
        .collect()
    }

    pub fn load(&self, id: i64) -> Result<Job> {
        let mut job = self.0.query_row(
            "SELECT source,markdown,path,pages,service,output FROM jobs WHERE id=?",
            [id],
            |row| {
                Ok(Job {
                    origin: None,
                    source: row.get(0)?,
                    format: if row.get::<_, bool>(1)? {
                        Format::Markdown
                    } else {
                        Format::Text
                    },
                    path: row.get::<_, Option<String>>(2)?.map(PathBuf::from),
                    pages: row.get(3)?,
                    service: row.get(4)?,
                    output: row.get::<_, Option<String>>(5)?.map(PathBuf::from),
                    completed: Completed::default(),
                })
            },
        )?;
        job.origin = self
            .0
            .query_row(
                "SELECT metadata FROM pdf_origins WHERE job=?",
                [id],
                |row| row.get::<_, String>(0),
            )
            .optional()?
            .and_then(|s| serde_json::from_str(&s).ok());
        let mut stmt = self
            .0
            .prepare("SELECT source,translated FROM spans WHERE job=?")?;
        job.completed.0 = stmt
            .query_map([id], |row| Ok((row.get(0)?, row.get(1)?)))?
            .collect::<Result<_>>()?;
        Ok(job)
    }

    pub fn remove(&self, id: i64) -> Result<()> {
        self.0.execute("DELETE FROM jobs WHERE id=?", [id])?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicBool, Ordering};

    #[test]
    fn reopen_after_cancel_resumes_only_missing_text() {
        let dir = std::env::temp_dir().join(format!(
            "easydict-journal-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir(&dir).unwrap();
        let db = dir.join("history.db");
        let source = "# alpha\n\nbeta\n\nalpha\n\n~~~\ncode\n~~~";
        let id = {
            let mut store = Store::open(&db).unwrap();
            let id = store
                .begin(
                    source,
                    Format::Markdown,
                    Some(Path::new("输入.md")),
                    "",
                    "Ollama · en → zh",
                )
                .unwrap();
            let stop = AtomicBool::new(false);
            let result = crate::translate(
                source,
                Format::Markdown,
                &stop,
                1,
                Completed::default(),
                |s| {
                    if s == "alpha" {
                        Ok("甲".into())
                    } else {
                        stop.store(true, Ordering::Release);
                        Err("cancel".into())
                    }
                },
                |p, span| {
                    if p.done == 0 {
                        store.set_total(id, p.total).unwrap();
                    }
                    if let Some((a, b)) = span {
                        store.save_span(id, a, b).unwrap();
                    }
                },
            );
            assert!(result.is_none());
            id
        };
        let mut store = Store::open(&db).unwrap();
        let list = store.list().unwrap();
        assert_eq!((list[0].saved, list[0].total), (1, Some(2)));
        assert_eq!(list[0].filename, "输入.md");
        let job = store.load(id).unwrap();
        assert_eq!(
            job.completed.preview(&job.source, job.format),
            (source.replace("alpha", "甲"), 1)
        );
        let resumed = crate::translate(
            &job.source,
            job.format,
            &AtomicBool::new(false),
            2,
            job.completed,
            |s| {
                assert_eq!(s, "beta");
                Ok("乙".into())
            },
            |_, span| {
                if let Some((a, b)) = span {
                    store.save_span(id, a, b).unwrap()
                }
            },
        )
        .unwrap();
        assert_eq!(
            resumed.text,
            source.replace("alpha", "甲").replace("beta", "乙")
        );
        store.exported(id, Path::new("双语.html")).unwrap();
        assert_eq!(
            store.load(id).unwrap().output.unwrap(),
            PathBuf::from("双语.html")
        );
        store.remove(id).unwrap();
        assert!(store.list().unwrap().is_empty());
        assert_eq!(
            store
                .0
                .query_row("SELECT COUNT(*) FROM spans", [], |row| row.get::<_, i32>(0))
                .unwrap(),
            0
        );
        drop(store);
        std::fs::remove_file(db).unwrap();
        std::fs::remove_dir(dir).unwrap();
    }

    #[test]
    fn fifty_most_recent_jobs_are_isolated() {
        let mut store = Store::session().unwrap();
        for n in 1..=51 {
            let id = store
                .begin("same", Format::Text, None, "2-3", "test")
                .unwrap();
            store.save_span(id, "same", &n.to_string()).unwrap();
        }
        assert!(store.load(1).is_err());
        assert_eq!(store.list().unwrap().len(), 50);
        assert_eq!(
            store
                .load(51)
                .unwrap()
                .completed
                .preview("same", Format::Text)
                .0,
            "51"
        );
        assert_eq!(
            store
                .0
                .query_row("SELECT COUNT(*) FROM spans", [], |row| row.get::<_, i32>(0))
                .unwrap(),
            50
        );
    }
}
