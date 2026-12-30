# Rolling back Saved Items schema 2

Schema 2 adds a full-text search index and its synchronization triggers. Schema 1
applications reject a database with `user_version` 2. Downgrading the application
alone is therefore not sufficient.

1. Completely exit Easydict and any other process accessing `saved_items.db`.
2. Make a consistent SQLite backup of the entire database using SQLite's backup API
   or the SQLite CLI `.backup` command. Keep it outside the settings directory.
   The database uses WAL; copying only `saved_items.db` while connections are open
   may omit committed changes in `saved_items.db-wal`.
3. On the original database, execute the transaction below using a SQLite build
   with FTS5 enabled. Abort and restore the backup if any statement fails.
4. Verify `PRAGMA integrity_check` returns `ok`, `PRAGMA user_version` returns `1`,
   and the four base tables retain their expected rows before starting the older app.
   Check history and favorites in the older app.

```sql
BEGIN IMMEDIATE;
DROP TRIGGER trg_search_query_ai;
DROP TRIGGER trg_search_query_au;
DROP TRIGGER trg_search_query_ad;
DROP TRIGGER trg_search_result_ai;
DROP TRIGGER trg_search_result_au;
DROP TRIGGER trg_search_result_ad;
DROP TRIGGER trg_search_favorite_ai;
DROP TRIGGER trg_search_favorite_au;
DROP TRIGGER trg_search_favorite_ad;
DROP TRIGGER trg_search_tag_ai;
DROP TRIGGER trg_search_tag_au;
DROP TRIGGER trg_search_tag_ad;
DROP TABLE search_fts;
DROP TABLE search_docs;
PRAGMA user_version = 1;
COMMIT;
```

The transaction removes only the derived index and its triggers; it does not remove
history, results, favorites, tags, or changes made since upgrading. Reopening the
database with the schema 2 application recreates and backfills the index.
Restoring the old backup instead also rolls back data changes made since that backup.
