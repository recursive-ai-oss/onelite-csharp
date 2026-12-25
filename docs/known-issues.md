# Known issues

## A large transaction that does not complete can damage saved data

**Known issue in OneLite 1.0.0 and 1.0.1:** in the DELETE, TRUNCATE and PERSIST journal modes, data saved earlier can be damaged when a transaction larger than the page cache (about 2 MB by default) doesn't complete: because it is rolled back, the program is killed or crashes, or the power fails. The damage is lasting. `Database.Open` and the ADO.NET package use DELETE mode for new files. `Database.OpenAsync` uses WAL mode by default.

What to do now: run `PRAGMA journal_mode=WAL` once for each database file. The file keeps the setting. In our tests, killing the process hundreds of times in WAL mode caused no damage and lost no commit. We haven't tested power loss.

If you can't use WAL, set `PRAGMA cache_size` on every connection to more than the size of the database plus what a transaction adds.

Separately, don't run `PRAGMA incremental_vacuum` in the same transaction as other changes, with or without a savepoint. Rolling back to the savepoint can damage the file in any journal mode, and so can a crash during `COMMIT` in the DELETE, TRUNCATE and PERSIST modes. Run it on its own, outside a transaction.

In any journal mode, a write cancelled through a `CancellationToken` can damage data. Outside a transaction, a half-finished write can be saved, for example a row without its index entry. Inside a transaction, it can be saved if the transaction is committed, or if the same write is run again on the open database. Don't pass a token to statements that write; inside `WriteAsync`, check it between statements. Don't pass the token to `WriteAsync` itself either: in WAL mode it can report a cancellation although the changes were saved, so running it again would apply them twice. If a write inside a transaction was cancelled, roll the transaction back, then close the database and open it again before writing.

In any journal mode, rolling back to a savepoint can leave rows or index entries behind. It happens when an earlier statement inside that savepoint failed, or an inner savepoint was rolled back, and the program then went on writing. In that case don't use `ROLLBACK TO` (`RollbackToSavepoint` in EF Core, `Rollback(name)` in ADO.NET); roll back the whole transaction instead. `integrity_check` can still answer `ok`, because a leftover row is not structural damage.

If one of these may have happened, run `PRAGMA integrity_check` with the `sqlite3` tool: in 1.0.0 and 1.0.1, OneLite's own check can answer `ok` although index entries are missing. Any answer other than `ok` means the file is damaged. If missing index entries are the only problem, `REINDEX` repairs them. `ok` rules out structural damage, but not a changed value, so compare important data with a backup. Neither setting repairs a file that is already damaged.

Version 1.0.2 will fix this.

## Slower benchmark rows

A few benchmark rows are slower than the native library by more than the project's targets (engine 1.5x, app 1.25x): `prepare_cold`, the first prepare of new statement text (x64 engine 2.69x, app 1.80x); `fts5_top10` (app 1.71x x64, 2.13x arm64; engine 1.94x arm64); and on arm64 `prepare_cold` (app 1.51x), `lookup_index` (engine 1.52x, app 1.35x) and `insert_tx_100k` (engine 1.50x). The geometric means are below native on both machines (x64 engine 0.73x, app 0.74x; arm64 0.89x, 0.93x; `open_time`, a report-only row, excluded). See [benchmarks.md](benchmarks.md).

## Unlisted versions

Two published versions have serious defects and are unlisted on nuget.org; use the newest 1.0 version.

- **0.2.0-preview.1** can silently drop a write in a rollback-journal mode and can keep the old key after `PRAGMA rekey`. Fixed in 0.2.0-preview.2 (details in [CHANGELOG.md](../CHANGELOG.md)).
- **0.6.0-preview.1** turned `ConcurrentWrites` on by default in `Database.HappyPathOptions()`, so `WriteAsync` ran `BEGIN CONCURRENT`, whose rowids are not in commit order: a poller reading `WHERE id > :last` can miss rows. Fixed in 0.6.0-preview.2, where it is off by default (see [docs/concurrency.md](concurrency.md)).
