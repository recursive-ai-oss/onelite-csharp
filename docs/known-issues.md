# Known issues

## 1.0.0 and 1.0.1 can damage saved data (fixed in 1.0.2)

Update to 1.0.2. These faults in 1.0.0 and 1.0.1 can damage a database file, and the damage is lasting.

- **An asynchronous write cancelled through a `CancellationToken`**, in any journal mode. Outside a transaction, a half-finished write could be saved, for example a row without its index entry. Inside a transaction, it could be saved by a later `COMMIT`, or when the same statement ran again on the open database. Cancelled queries are not affected, and neither are EF Core and `Microsoft.Data.Sqlite` on the adapter package: they do not pass the token to a running statement.
- **A token given to `WriteAsync` itself**, in WAL mode. This does not damage the file, but the call could report a cancellation although the changes were saved, so running it again would apply them twice.
- **A large transaction that does not complete**, in the DELETE, TRUNCATE and PERSIST journal modes. Data saved earlier could be damaged when a transaction larger than the page cache (about 2 MB by default) was rolled back, the program was killed or crashed, or the power failed. `Database.Open` and the ADO.NET package use DELETE mode for new files; `Database.OpenAsync` uses WAL mode by default.
- **`ROLLBACK TO` a savepoint** (`RollbackToSavepoint` in EF Core, `Rollback(name)` in ADO.NET), in any journal mode. It could leave rows or index entries behind when an earlier statement inside that savepoint had failed, or an inner savepoint had been rolled back, and the program then went on writing. A leftover row is not structural damage, so `integrity_check` can still answer `ok`. EF Core's own savepoints in `SaveChanges` worked correctly in our tests.
- **`PRAGMA incremental_vacuum` in one transaction with other changes.** Rolling back to a savepoint could damage the file in any journal mode, and so could a crash during `COMMIT` in the DELETE, TRUNCATE and PERSIST modes. With `auto_vacuum=FULL`, `ROLLBACK TO` after a refused `COMMIT` could do the same.
- **PERSIST journal mode with attached files.** After a `COMMIT` across several files had not finished (for example "database is locked"), a later transaction interrupted by a crash might not be undone.

If one of these may have happened, check the file with 1.0.2 or with the `sqlite3` tool:

1. Run `PRAGMA integrity_check`. Any answer other than `ok` means the file is damaged. Do not use 1.0.0 or 1.0.1 for this: their own check can answer `ok` although index entries are missing.
2. If missing index entries ("row N missing from index", "wrong # of entries in index") are the only problem, `REINDEX` repairs them.
3. `ok` rules out structural damage, but not a changed value, so compare important data with a backup.

Updating does not repair a file that is already damaged. A `-journal` file left behind when 1.0.0 or 1.0.1 was killed may lack pages it needs, and then 1.0.2 cannot restore them either.

If you cannot update yet:

- Do not pass a token to statements that write, nor to `WriteAsync` itself; inside `WriteAsync`, check it between statements.
- Run `PRAGMA journal_mode=WAL` once for each database file (the file keeps the setting). If you cannot use WAL, set `PRAGMA cache_size` on every connection to more than the size of the database plus what a transaction adds.
- Run `PRAGMA incremental_vacuum` on its own, outside a transaction.
- After a failed statement or an inner rollback inside a savepoint, do not go on writing and then use `ROLLBACK TO`; roll back the whole transaction.

## A WAL database can refuse to open after a power loss

If the power fails while a checkpoint is writing the first page of the database file, and the disk leaves that page torn, OneLite answers "file is not a database". No data is lost: the write-ahead log still holds the page. Keep the `-wal` file, and open the database once with the `sqlite3` tool, for example with `PRAGMA integrity_check`; it recovers the file, and OneLite can open it again. A program that is killed does not cause this. All versions up to 1.0.2 are affected.

## Slower benchmark rows

A few benchmark rows are slower than the native library by more than the project's targets (engine 1.5x, app 1.25x): `prepare_cold`, the first prepare of new statement text (x64 engine 2.69x, app 1.80x); `fts5_top10` (app 1.71x x64, 2.13x arm64; engine 1.94x arm64); and on arm64 `prepare_cold` (app 1.51x), `lookup_index` (engine 1.52x, app 1.35x) and `insert_tx_100k` (engine 1.50x). The geometric means are below native on both machines (x64 engine 0.73x, app 0.74x; arm64 0.89x, 0.93x; `open_time`, a report-only row, excluded). See [benchmarks.md](benchmarks.md).

## Unlisted versions

Two published versions have serious defects and are unlisted on nuget.org; use the newest 1.0 version.

- **0.2.0-preview.1** can silently drop a write in a rollback-journal mode and can keep the old key after `PRAGMA rekey`. Fixed in 0.2.0-preview.2 (details in [CHANGELOG.md](../CHANGELOG.md)).
- **0.6.0-preview.1** turned `ConcurrentWrites` on by default in `Database.HappyPathOptions()`, so `WriteAsync` ran `BEGIN CONCURRENT`, whose rowids are not in commit order: a poller reading `WHERE id > :last` can miss rows. Fixed in 0.6.0-preview.2, where it is off by default (see [docs/concurrency.md](concurrency.md)).
