# Changelog

All notable changes to this project are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.0.2] - 2026-12-25

This release fixes faults in 1.0.0 and 1.0.1 that can damage saved data. Please update. How to check your files: [docs/known-issues.md](docs/known-issues.md).

### Changed

- **Cancelling a write inside a transaction now rolls back the whole transaction**, not only that statement. Code that caught the cancellation and went on with the same transaction must start it again: on a `Connection`, a later `COMMIT` fails with "cannot commit - no transaction is active". A cancelled `COMMIT` rolls back as well, also when it was only waiting for a lock; if it had already committed, it reports success. Cancelling a query changes nothing. `WriteAsync` already worked this way when the exception left its delegate.
- **A `WriteAsync`/`Write` delegate or an ADO.NET transaction whose transaction was rolled back or ended can no longer run further statements**, which would each have been saved on their own: calls throw, `WriteAsync`/`Write` fail even if the delegate catches the exceptions, and the transaction has to be started again.

### Fixed

- **Saved data could be damaged by a transaction larger than the page cache**, in DELETE, TRUNCATE or PERSIST journal mode: changed pages could be written to the database file before the rollback journal that protects them was synced. A killed process, a power loss or a plain `ROLLBACK` could then leave rows from before the transaction broken or changed. Versions 1.0.0 and 1.0.1 are affected.
- **A disk error during a `ROLLBACK`, or while `COMMIT` or `ROLLBACK` retired a `TRUNCATE` or `PERSIST` journal, could damage the database**: the connection went on with a half-finished transaction, so that a later `COMMIT` could save part of the rolled-back changes (rollback journal modes; needs a failing storage call). A rollback that fails now leaves the file to journal recovery before anything else reads it, and a journal that cannot be retired is deleted.
- Rekeying an encrypted auto-vacuum database after crash recovery no longer fails with "page MAC does not match" on a free page that recovery had left blank; every row was readable under the old key.
- **`ROLLBACK TO` a savepoint could damage the database after a statement or an inner savepoint had been rolled back inside it** (1.0.0, 1.0.1), in every journal mode, with no crash and no disk error: for example a multi-row `INSERT` refused by a `UNIQUE` constraint, then more writes, then `ROLLBACK TO`. Pages changed again after the inner rollback were not saved, so rows, index entries and pages were left half undone.
- At `synchronous=OFF`, a process killed after a large transaction had written to the database file more than once now recovers: the journal stays one segment, so every original in it is played back.
- **`ROLLBACK TO` a savepoint after `PRAGMA incremental_vacuum`, or after a refused `COMMIT` in a full auto-vacuum database, could damage the file or lose rows**, in every journal mode and with no crash. Versions 1.0.0 and 1.0.1 are affected.
- **A `PERSIST` journal could keep the super-journal name of an unfinished commit across attached files** (for example a `COMMIT` refused with "database is locked"). Recovery of a later transaction then discarded its journal without playing it back, so a process killed in that transaction could leave the database damaged. Versions 1.0.0 and 1.0.1 are affected. A journal left that way is now cleared when it is next used.
- **`PRAGMA integrity_check` answered `ok` for a database whose indexes did not match their tables** (1.0.0, 1.0.1). It now reports wrong entry counts, rows missing from an index, `NULL` in a `NOT NULL` column and numbers in a `TEXT` column, in the reference's words; `quick_check` leaves out the row-by-row index look-up, as the reference does. It takes longer than before on a database with indexes.
- **A process killed during `COMMIT` after `PRAGMA incremental_vacuum` and later inserts in the same transaction could leave a damaged free list**, in the rollback journal modes (1.0.0, 1.0.1).
- **`ROLLBACK TO` a savepoint could lose a table** when the file had grown and then shrunk by a page move since the savepoint (`INSERT`, `DROP TABLE` or `DROP INDEX`, `PRAGMA incremental_vacuum`), or after a refused `COMMIT` in full auto-vacuum (1.0.0, 1.0.1). A `ROLLBACK TO` or statement rollback that fails now rolls back the whole transaction.
- A statement stopped while an old `PERSIST` journal was being looked at makes the next one look again, so a super-journal name left in it cannot survive.
- **Cancelling an asynchronous write could keep half of it**: rows saved without their index entries, part of an `UPDATE` or `DELETE` committed, pages leaked or the free list damaged; a later statement with the same text could commit wrong rows (1.0.0, 1.0.1). A write that is stopped while it waits for storage is now undone completely before the cancellation is reported, and nothing of it is used again.
- **Cancelling the token given to `WriteAsync` itself could report a cancellation although everything was saved**, in WAL mode, when the `COMMIT` also ran the automatic checkpoint (1.0.0, 1.0.1). It now reports success, so nobody runs the same write again.
- Cancelling a `BEGIN CONCURRENT` commit while it replays no longer leaves the connection unable to `ROLLBACK` until it is reopened.
- A `COMMIT` across attached files that is tried again after "database is locked" is atomic (it could commit one file and not the other after a crash).
- An I/O error while journals are retired after such a commit no longer lets `ROLLBACK` undo one file of a transaction that had committed, and an error on the super-journal is reported as `OneLiteException`.
- A transaction that only added pages and outgrew the cache can be rolled back and recovered (it failed with `NullReferenceException`).
- Deleting, updating or replacing a value stored on overflow pages no longer fails with "database disk image is malformed" when the page cache is full. The database was not damaged; the statement failed.
- A process killed during the first commit to a new database no longer leaves a half-written file: the commit is journaled, recovery empties the file, and the journal a killed `sqlite3` leaves at that point is recovered too.
- A failed or rolled-back first write to a new database reports the I/O or "database or disk is full" error and leaves the file empty, instead of throwing `NullReferenceException` or leaving part of a database.
- Browser database import rejects an image with fewer pages than its header records, and a failed import leaves an empty file instead of part of a database.
- `VACUUM INTO 'file'` on an in-memory connection now writes the file. 1.0.1 and earlier reported success without writing one.
- `ATTACH 'file'` on an in-memory connection now opens or creates the file on disk. 1.0.1 and earlier attached an empty database held in memory and reported success, so reads found nothing and writes were lost.
- With an in-memory main database, a commit no longer uses a super-journal (each file is atomic by itself, as in the reference); a busy attached file leaves the in-memory database uncommitted.
- A commit that changes several files stays atomic across them when an in-memory or `journal_mode=MEMORY` database is also part of it.
- In a browser, naming a file in `ATTACH` or `VACUUM INTO` from an in-memory database fails with "unable to open database", because nothing written there lasts.
- `VACUUM INTO` of a database with no pages now writes an empty database (1.0.1 wrote nothing and reported success).
- A backup from a source with no pages now replaces the destination with an empty database, as in the reference (1.0.1 left the destination as it was).
- A `file:` name in `ATTACH` or `VACUUM INTO` with an unknown `mode` fails with "no such access mode".
- In `ATTACH` and `VACUUM INTO`, `mode=rw` no longer creates a missing file, and `VACUUM INTO` with `mode=memory` no longer writes one.
- A `VACUUM INTO` that fails no longer deletes an empty file that was there before.
- `PRAGMA table_info` shows `default (1)` as `1`, without the outer parentheses, as the reference does.

## [1.0.1] - 2026-12-14

Known issue: this version can damage saved data, for example when an asynchronous write is cancelled or a transaction larger than the page cache does not complete. Fixed in 1.0.2. Details and how to check your files: [docs/known-issues.md](docs/known-issues.md).

### Fixed

- `ALTER TABLE ... ADD COLUMN` on a table with table-level constraints (`PRIMARY KEY(a, b)`, `UNIQUE`, `CHECK`, `FOREIGN KEY`, named constraints) no longer fails with "error in t after rename: near ...: syntax error". The column is stored before the first table constraint, with the same text the reference writes to `sqlite_schema`.
- `ALTER TABLE ... ADD COLUMN` on a `STRICT` table refuses a column with a missing or unknown datatype, as `CREATE TABLE` does and as the reference does ("error in table t after add column: missing datatype for t.c"). Before, such a column was added.
- `Scalar<T>`, `ScalarAsync<T>`, `Query<T>` and `QueryAsync<T>` (a single-value `T`) return null instead of throwing `InvalidCastException` when the value is NULL and `T` is `string` or `byte[]`. Nullable value types (`long?`, `bool?`, `Guid?`, ...) already returned null and are unchanged; a NULL read into a non-nullable value type still throws.
- `Statement.ClearBindings()` on a statement with no parameters does nothing instead of throwing, as in the reference.
- Documentation: `PRAGMA foreign_key_check` and `foreign_key_list` are supported (a line said they were not), and the row-mapping docs state that columns match members by name ignoring case, with no snake_case conversion (use `[OneLiteColumn]` or an `AS` alias); `docs/write-path.md` lists only the statements that are still refused.

## [1.0.0] - 2026-11-04

Known issue: this version can damage saved data, for example when an asynchronous write is cancelled or a transaction larger than the page cache does not complete. Fixed in 1.0.2. Details and how to check your files: [docs/known-issues.md](docs/known-issues.md).

First stable release. The `RecursiveAI.OneLite.SQLitePCLRaw` adapter and the `RecursiveAI.OneLite.Cli` tool (`onelite`) are published for the first time. Known gaps (speed rows over the targets) are listed in the README and docs/benchmarks.md.

### Added

- The percentile extension of the pinned shell: `median`, `percentile`, `percentile_cont` and `percentile_disc`, as aggregates and as window functions, with its errors for non-numeric or infinite input and for fractions that are out of range or differ between rows. `json_group_array`, `json_group_object` and their `jsonb_` forms work as window functions.
- Row values against subqueries of several columns, as the reference allows them: `(a, b) < (SELECT x, y ...)`, `(SELECT x, y) = (a, b)`, `(a, b) IN (SELECT x, y ...)`, `(a, b) BETWEEN (SELECT ...) AND (...)`, and `UPDATE t SET (a, b) = (SELECT ...)` (also in `ON CONFLICT DO UPDATE` and `INSTEAD OF` triggers).
- `fts3_tokenizer(name)` answers as the pinned shell does (NULL for a built-in tokenizer, "unknown tokenizer: ..." otherwise, "fts3tokenize disabled" for the two-argument form).
- A hosted-runner job runs the lock tests against a live reference shell on Windows, `tools/scripts/ios_smoke.sh` runs the libraries in an iOS simulator app (`tests/OneLite.IosSmoke`), and `tools/scripts/android_smoke.sh` in an Android emulator app (`tests/OneLite.AndroidSmoke`).
- The `onelite` command-line tool (`RecursiveAI.OneLite.Cli`): a shell used like `sqlite3`. Output in the `list`, `csv`, `tabs`, `ascii`, `line`, `json`, `column`, `box`, `table`, `markdown`, `quote` and `html` modes is byte for byte the pinned `sqlite3` shell's; `.dump` is identical on Chinook, Northwind and Sakila and loads in either direction; `.import` (CSV and plain) matches the shell's; `.recover` writes live rows and rows carved from free space as SQL without touching the file. See `docs/cli.md`.
- `RecursiveAI.OneLite.SQLitePCLRaw`: an `ISQLite3Provider` for SQLitePCLRaw that runs on OneLite, so `Microsoft.Data.Sqlite` and EF Core's SQLite provider use it without a native library (`OneLiteBatteries.Init()`). `Microsoft.Data.Sqlite`'s own tests pass 670 of 687 (7 skipped by the suite, 10 failures classified in `docs/adapter.md`) and EF Core's SQLite functional tests 37,121 of 37,418 (289 skipped by the suites; the 8 failures are classified in `docs/adapter.md`). Connections through the adapter start with `foreign_keys` on, as the native library bundled with SQLitePCLRaw does; the core and `.Data` keep SQLite's default (off).
- `X REGEXP Y` calls a user function `regexp(Y, X)` as SQLite documents; without one it fails with "no such function: regexp".
- Group commit for `BEGIN CONCURRENT` at `synchronous=FULL` or EXTRA: concurrent commits of one process share WAL syncs. A commit is acknowledged only after a sync that covers it, and readers see it only after that sync, so durability is unchanged; on the test disk eight threads commit 3.4 to 3.7 times as fast as with `BEGIN IMMEDIATE` (before: no gain at FULL). It affects nothing unless `ConcurrentWrites` is on and `BEGIN CONCURRENT` is used; plain `BEGIN`, `BEGIN IMMEDIATE`, autocommit and `synchronous=NORMAL` are unchanged. A commit whose generation's sync failed always fails with the I/O error, even if a later sync covers it. `DatabaseOptions.ConcurrentGroupCommit = false` turns it off. See `docs/wal.md` and `docs/concurrency.md`.

### Changed

- Faster writes and opens: sequential inserts into a table start a new rightmost leaf instead of redistributing three siblings, so appends keep leaf pages full and `insert_tx_100k` takes 40% of its former time; closing a WAL database no longer waits for the file system to write back the `-shm` mapping (opening and closing a 100k-row WAL database went from 6 ms to 0.2 ms on Linux). The files stay valid for `sqlite3`; sequentially filled tables are slightly smaller.

- Faster scans, sorts and grouping, with the same results: rows are sorted by a radix pass on the first key, leaf cells are read in place, and the read path is compiled optimized at first use. On x64, indicative: `scan_filter` 4.6× to 1.7× of native `sqlite3_step`, `group_by` 5.8× to 1.4×, `order_by_sort` 3.2× to 1.1×. Sorts now stay in memory up to 8 times the page cache (at least 256 KiB, 16 MiB at the default `cache_size`) before spilling to a temporary file.
- FTS5 `MATCH` queries read only the index pages they need instead of the whole index, keep finished term lookups while a query waits for more pages, and decode positions only for the rows that match every term. A ranked two-word query over 20,000 documents is about 4.5 times faster and allocates about 9 times less (0.65 MB instead of 5.7 MB per query). Results and files are unchanged.
- Faster single-row `INSERT` inside a transaction: a straight-line insert with no trigger, foreign key, `RETURNING`, temp or attached table runs without a statement savepoint (the page copy it made on every row), reuses the position of its uniqueness probe, and probes the last cell of a page first for appends. On x64 `insert_tx_10k` goes from 2.1x to 1.4x of the native library and `insert_tx_100k` from 1.6x to 1.2x. FTS5 `MATCH` loads its configuration, structure and term lookups before the computation instead of by restarting it.

### Fixed

- `x IS y`, `x IS NOT y` and `IS [NOT] DISTINCT FROM` run the left operand first, so when both operands fail at run time the left one's error is reported, as the reference does (names are still resolved right first).
- `PRAGMA encoding='UTF-16le'` (also `UTF-16be`, `UTF-16`, `UTF-8`, any case, hyphen optional) on a database with no pages now chooses the encoding of the new file, as the reference does; it was ignored. An unknown name fails with "unsupported encoding: NAME". After the first table the pragma only reports.
- `ANALYZE` of a whole schema writes the `sqlite_stat1` rows in the order the reference walks its schema (exact for up to three tables and for the primary key of a `WITHOUT ROWID` table coming last among its indexes; `sqlite_stat1` contents are identical; the rowid order of its rows can differ for four or more analyzed tables, because it follows the reference's undocumented internal schema hash; see docs/engine.md and docs/compatibility.md).
- Statements that the reference rejects while preparing are rejected here with its message and offset where they were accepted or reported late: a CHECK, generated-column or index expression naming an unknown column fails at `CREATE`; an aggregate in `ORDER BY`, `LIMIT` or `FILTER` of a query without aggregates; `FOREIGN KEY` columns that do not exist; `ON CONFLICT` targets that match no unique index; `IN` row value widths; `SET` lists of the wrong width; `ANALYZE`, `CREATE INDEX` and `ALTER` on missing schemas; `total(*)`, `sum(DISTINCT a, b)` and `abs(DISTINCT a)`; `f(*)` counts as no arguments. The listed remainders are in `docs/errors.md`.
- The command-line shell keeps going after a statement that fails while running, like the reference (`select 1; select abs(-9223372036854775808); select 2;` prints 1 and 2), and runs input that ends inside a statement without adding a line break to it.
- A scalar subquery over `UNION ALL` returns the first row of its first arm instead of the last row (`select (select 7 union all select 9)` is 7), and `EXISTS` over `UNION ALL` stops at the first row.
- `bm25`, `highlight`, `snippet` and `rtreecheck` accept any number of arguments when prepared and fail when they run, with the reference's messages ("unable to use function bm25 in the requested context", "wrong number of arguments to function highlight()", "SQL logic error" for `rtreecheck` of a missing table); `rtreenode` of something that is not a node is NULL and `rtreecheck` of a table that is not an R*Tree answers "Schema corrupt or not an rtree".
- `PRAGMA max_page_count` is enforced: growing the file past the limit fails with `SQLITE_FULL` ("database or disk is full"), and a single-row `INSERT` that hits it undoes the whole transaction while a multi-row statement undoes only itself, as the reference does. Single-row inserts whose values use functions or expressions also run without a statement savepoint now.
- `sqlite3_error_offset` (`OneLiteException.ErrorOffset`) is set for the name errors the reference positions (unknown or ambiguous column, misused aggregate or window function, unknown function, wrong argument count, row value misuse, existing table or view, unknown schema name) and is -1 where the reference gives none; the shell prints the caret from it.
- A connection that already reads in WAL mode and wants to write gets `SQLITE_BUSY` at once when another connection holds the write lock, instead of waiting out `busy_timeout`, as the reference does.
- `sqlite3_db_filename`, `Pager.FullPath` and the journal and WAL names resolve symbolic links in every directory component of a database path, as the reference does (on macOS `/var/...` is reported as `/private/var/...`), so the core, `.Data` and the SQLitePCLRaw adapter agree and two names for one file share one lock table.
- An unknown `COLLATE` name is an error only where the collating sequence is used (a comparison, `ORDER BY`, `GROUP BY`, `DISTINCT`, a compound select, an outer query reading a subquery column), not where it is merely written: `SELECT 'a' COLLATE nosuch` and `x COLLATE nosuch IS NULL` run, as in SQLite.
- A one-row `INSERT ... VALUES` that fails its immediate foreign key leaves `last_insert_rowid()` unchanged, as the reference does (other forms of insert still set it before failing).
- `PRAGMA index_list` and the automatic index names of a `WITHOUT ROWID` table number the key among the table's constraints as the reference does, including a lone `INTEGER PRIMARY KEY`, which is numbered last.
- Growing an in-memory file with a truncate no longer allocates the new size (a hostile journal can claim a database of up to a gigabyte); `PagerOptions.JournalMode = Wal` no longer reports WAL before WAL is entered.
- The failed-sync group-commit test no longer depends on thread timing.
- An I/O error ends the transaction, as in SQLite: the failed statement's earlier rows are rolled back with the rest, and a `COMMIT` that fails with an I/O error leaves autocommit mode back on (before, the transaction stayed open). A write error that reached a statement through the B-tree cursor was reported as "internal error: cursor failed without an error"; it now carries the I/O result code and message.
- `PRAGMA writable_schema=ON` is honoured (it was ignored): the schema table can be written and `sqlite_` names created, so the shell's `.dump` of `AUTOINCREMENT` and virtual-table databases loads.
- The `sql` stored for `CREATE INDEX` and `CREATE VIEW` keeps the text before the closing `;` as the reference does (white space and comments after the last token).
- `PRAGMA table_info` and `table_xinfo` list the columns of virtual tables (hidden columns in `table_xinfo` only).
- An aggregate function in a subquery whose arguments read only columns of an enclosing query belongs to that query, as in SQLite: `SELECT (SELECT max(t.id) FROM u WHERE u.v = sum(t.id)) FROM t GROUP BY ...` no longer fails with "misuse of aggregate". When its arguments read columns of several queries, the innermost owns it; the misuse errors for clauses that cannot hold aggregates (WHERE, ON, GROUP BY, ORDER BY of a plain query, an aggregate inside another aggregate's arguments) have SQLite's wording. `HAVING` no longer makes a query an aggregate query on its own ("HAVING clause on a non-aggregate query", as SQLite).
- `x IN (SELECT ...)` with a REAL-affinity `x` applies REAL to the values of the set, so an integer in the subquery matches the equal floating-point value (as in SQLite; `x = <integer>` does not).
- A `SELECT` stepped on a connection whose other statement then updates or deletes rows it has not reached yet now shows the change (before, a join could return a stale column from the old position mixed with a column of the next row, or fail with an internal error on `rowid`). A row deleted under the cursor reads as no row.
- `PRAGMA index_xinfo` and `index_info` name the column of an index key on a virtual generated column (they reported an expression with a NULL name).
- `LIMIT` and `OFFSET` can no longer refer to columns of the query or of an outer query ("no such column", as SQLite).

## [0.6.0-preview.2]

### Changed

- `Database.HappyPathOptions()` no longer turns `ConcurrentWrites` on. **0.6.0-preview.1 did**, so every happy-path `WriteAsync` ran as `BEGIN CONCURRENT` without any code change; rowids were then not in commit order, and a `WHERE id > :last` poller could miss rows. The default is `BEGIN IMMEDIATE` again, as in 0.3.0-preview.2. To opt in: `Database.HappyPathOptions() with { ConcurrentWrites = true }`.
- `DatabaseOptions` is now a `record` (`with` expressions work; object initializers are unchanged). `.Data` never uses `BEGIN CONCURRENT` (documented).

### Fixed

- Concurrent-transaction rowid hints are kept per database file (the operating system's file identity: device and inode, or volume serial number and file index, plus the creation time), not per path: a database deleted and created again, or replaced by a copy, no longer starts its new rowids where the old file left off. A temp table no longer shares the main database's hint.
- `docs/benchmarks.md`: wording about tuning; a `prepare_cold` row.

## [0.6.0-preview.1]

### Added

- `BEGIN CONCURRENT` (opt-in with `DatabaseOptions.ConcurrentWrites`): row-level concurrent writers on a standard WAL file. Serializable by default; `BEGIN CONCURRENT SNAPSHOT` gives snapshot isolation. A commit takes the WAL write lock, replays the transaction's recorded B-tree work on the latest snapshot (re-checking reads, unique keys, foreign keys and triggers) and appends ordinary WAL frames, or fails with `SQLITE_BUSY_SNAPSHOT`. Files stay standard and a `sqlite3` process can write with a plain `BEGIN` beside it. Rowids chosen by concurrent transactions are not in commit order (a `WHERE id > :last` poller can skip a row); AUTOINCREMENT never reuses an id. Cancelling a commit frees the write lock and leaves the transaction rollback-only. See `docs/concurrency.md`.
- The happy path's `WriteAsync` and `Write` run as `BEGIN CONCURRENT` in WAL mode and retry on a busy snapshot.
- `onelite-history` can drive OneLite itself (`--client onelite`, `onelite-snapshot`).

### Changed

- Preparing a statement again is far cheaper. A finalized `SELECT`, `INSERT`, `UPDATE` or `DELETE` leaves its program, machine and cursors with the connection, and the next `Prepare` of the same text takes them instead of parsing and planning again, as long as the schema, `foreign_keys` setting and text encoding are unchanged (at most 32 texts per connection; virtual-table, DDL, `PRAGMA` and row-counting statements are not kept). `.Data` commands and the happy path get this without any change.
- A read transaction in WAL mode starts and ends without allocating and, while the wal-index snapshot is unchanged, without re-reading the database size and page 1. A cached point lookup (bind, step, reset) now allocates 0 B at engine level, down from 600 B.
- A query on one rowid table that an index can answer completely (a lookup, range or `IN` list whose columns are all in the index or the rowid) reads the index alone instead of following each entry to the table. Rows and their order are unchanged.

### Fixed

- A statement whose schema changed between preparing and running (`SELECT *` after another connection added a column) could throw `IndexOutOfRangeException` when reading a column added by the change; its result buffers now follow the new column count.
- In WAL mode an autocommit write that found a newer commit between reading and taking the write lock failed with `SQLITE_BUSY_SNAPSHOT`; it now restarts on the new snapshot.

## [0.3.0-preview.2]

### Fixed

- The happy path now works on a database opened with `Database.OpenReadOnlyAsync` / `OpenReadOnly`, over any storage backend including `HttpRangeVfs`: `QueryAsync`, `ScalarAsync`, `Table<T>().GetAsync/WhereAsync`, `SearchAsync` and their sync twins read as usual, and a write fails with `SQLITE_READONLY` ("attempt to write a readonly database"). The error for calling them on a `Database.Open` database now names the right methods. `OpenReadOnlyAsync` connects before it returns, so a backend that cannot open the file is reported there.
- `WHERE x IN (list)` and `WHERE x IN (SELECT ...)` on the rowid / `INTEGER PRIMARY KEY`, and on the first column of an index (a `WITHOUT ROWID` primary key included), now seek once for each distinct value instead of scanning the table, in ascending value order with duplicates and NULLs dropped, as SQLite does. Over `HttpRangeVfs` this fetches a few blocks instead of the whole table.
- `PRAGMA incremental_vacuum(N)` through `OneLiteDataReader` now returns its N column-less rows, as `Statement.Step` and the shell do, instead of an empty result; `ExecuteNonQuery` drains them.

## [0.3.0-preview.1]

### Added

- `PRAGMA incremental_vacuum[(N)]` now returns free pages to the file in an `auto_vacuum=INCREMENTAL` database, one empty row per page freed, as SQLite does; the page and free-page counts match it and the file passes `integrity_check` in both directions. Before, the pragma did nothing.
- `PRAGMA optimize[(MASK)]` now analyses the tables SQLite's documented rule picks (an index without statistics, or a queried or all-tables check with about a tenfold change in row count), including the debug mask that lists the `ANALYZE` commands. `ANALYZE <index>` now analyses only that index, and `ANALYZE main` the whole schema. `PRAGMA analysis_limit` is stored but `ANALYZE` still counts every entry.
- A database on a storage backend with only asynchronous calls (the browser's OPFS on the main thread, HTTP range reads) can now be opened, prepared, stepped and closed without blocking: `PrepareAsync`, `OpenReadOnlyAsync`, `ResetAsync` and `DisposeAsync`. `RecursiveAI.OneLite.Data` and the happy path use them. Cancelling a read that waits on storage releases its lock.
- `HttpRangeVfs`, a read-only backend over HTTP range requests, with a block cache; a file that changes on the server (ETag or Last-Modified) is reported as an I/O error, and journals and write-ahead logs are refused.
- An I/O error from the pager keeps the backend's exception as its inner exception.

### Fixed

- Several connections on one file now behave more like SQLite: a write statement refused with `SQLITE_BUSY` counts as running until it is reset and runs again when stepped again; a `ROLLBACK` that undid writes no longer aborts pending read queries; a connection keeps the schema its own DDL produced (no read lock for the next prepare); a stale-schema `CREATE ... IF NOT EXISTS` no-op takes the locks SQLite takes; `PRAGMA journal_mode` among rollback modes, `wal_checkpoint` outside WAL and settings-only pragmas no longer take file locks SQLite does not; `PRAGMA journal_mode=off` is accepted. The remaining differences are listed in docs/engine.md.
- Informational pragmas and `integrity_check` now notice a schema change made by another connection instead of reporting false errors.
- A PERSIST-mode journal reserve resumed in the wrong state and could stop with an internal error.
- FTS5 `snippet()` now picks the same window as SQLite. The window is chosen by scoring candidate windows (distinct phrases first, then instances), with a bonus for a window that starts at a sentence start and a larger one for the start of the text; a sentence start at the match itself, phrases that begin inside a window but end past it, and the column choice of `snippet(t, -1, ...)` follow the observed rules, which are written down in `docs/fts5.md`. In a 25-minute random differential run against the reference shell, 17 of 647 cases used to differ in the window; none does now. Highlight and `bm25` follow the reference where a `NOT` has an empty left side, and a `trigram` sentence start is found the way the reference finds it.

## [0.2.0-preview.2]

### Fixed

- **Data loss: a write that could not get the EXCLUSIVE lock at commit reported success.** In a rollback-journal mode, an `INSERT`, `UPDATE` or `DELETE` in autocommit mode returned with no error and 0 changes while another connection (a second `Connection`, a second `Database`, an open `DbDataReader`, or another process such as `sqlite3`) held a read, and nothing was stored. It now fails with `SQLITE_BUSY` ("database is locked") after the busy timeout, in the engine, `RecursiveAI.OneLite.Data` and the happy path. An explicit `COMMIT` keeps its transaction open and can be retried. 0.2.0-preview.1 is affected.
- Locking and transaction state after a refused write now follow SQLite: a refused write gives back the read lock it took for itself; `BEGIN IMMEDIATE`/`EXCLUSIVE` take the lock before entering the transaction and a refused one leaves the connection in autocommit mode; a write transaction that changed nothing still needs EXCLUSIVE to commit; `BEGIN` and `SAVEPOINT` keep the read transaction of a statement that is still running; a refused `RELEASE` of the outermost savepoint keeps the transaction; rolling back a transaction that only read no longer aborts pending queries; the loaded schema is kept after a refused write; a statement that names a table another connection has since created reloads the schema; `wal_checkpoint(TRUNCATE|RESTART|FULL)` still copies frames when another connection holds the write lock; `BEGIN IMMEDIATE` also locks attached databases.
- A new differential test runs random and named schedules of several connections against the native library step by step (result codes, messages, rows, final content), in every journal mode.
- **`PRAGMA rekey` / `PRAGMA hexrekey` read through `ExecuteScalar`, `ExecuteReader` (one row or none), `Statement.Step` once, or the happy-path scalar and query methods answered `ok` but did not change the key.** The new key took effect only when the statement ran to completion. The statement now commits the rekey before it returns its row, so every way of running it changes the key or fails.
- `PRAGMA application_id=N` and `PRAGMA default_cache_size=N` on a database with no pages yet were ignored; they now create the header like `user_version` does.

## [0.2.0-preview.1]

### Known issues

Fixed in 0.2.0-preview.2.

- **Data loss: a write outside an explicit transaction can be silently dropped in rollback-journal mode.** It happens when all of these hold: the database is in a rollback-journal mode (`journal_mode` DELETE, TRUNCATE or PERSIST), which is the default for `Database.Open` and for `RecursiveAI.OneLite.Data`'s `OneLiteConnection`; another connection holds a read (a `SELECT` that has stepped but not finished or been reset, an open `DbDataReader`, or an open read transaction), in the same process or in another process such as `sqlite3`; and an `INSERT`, `UPDATE` or `DELETE` runs in autocommit mode (no `BEGIN`/`BeginTransaction`) on a different connection. The statement then completes without an error, reports 0 changes (`ExecuteNonQuery` returns 0), and nothing is stored; SQLite returns `SQLITE_BUSY`. Inside an explicit transaction the write is not lost: `COMMIT` fails with "database is locked" and can be retried, as in SQLite. WAL mode is not affected. **Workaround:** use WAL (`PRAGMA journal_mode=WAL` once on the file; the default of `Database.OpenAsync` and `Database.OpenDefault`), or wrap writes in an explicit transaction and handle "database is locked", or make sure no other connection holds a read while you write; check that a write reports the expected number of changes. A fix is coming in 0.2.0-preview.2.
- **A key change could be silently lost: `PRAGMA rekey` or `PRAGMA hexrekey` run through a call that reads one row and stops (`ExecuteScalar`, a reader closed early, `Statement.Step` once, the happy-path scalar and query methods) answered `ok` but kept the old key.** `ExecuteNonQuery` and running the statement to completion were not affected. Upgrade to 0.2.0-preview.2, or after a rekey in preview.1 reopen the file with the new key to confirm it.

The SQL engine: reads and writes through SQL, ADO.NET, the happy-path API and the first extensions. Measured compatibility is in [docs/compatibility.md](docs/compatibility.md).

### Added

- SQL writes: `INSERT`, `UPDATE`, `DELETE`, upsert, `RETURNING`, transactions and savepoints, on the rollback journal and WAL.
- The SQL surface: joins, subqueries, CTEs (recursive too), compound queries, aggregates, window functions, views, triggers, generated columns, `STRICT` and `WITHOUT ROWID` tables, `ALTER TABLE`, `ATTACH`, pragmas, JSON and JSONB, math functions, `generate_series`, `json_each` and `json_tree`.
- Clearer errors: exceptions carry the position in the SQL with a caret, the offending name and suggestions; codes and messages are unchanged. Readable plans: a plan tree with estimated and optional actual row counts.
- `RecursiveAI.OneLite.Data`: an ADO.NET provider (`DbConnection`, `DbDataReader`, `DbDataSource`, batching) with real async.
- The happy path: `Database.OpenAsync`, interpolated-SQL queries that bind parameters, `WriteAsync` transactions with retry, `Table<T>`, source-generated mapping and `MigrateAsync`.
- Virtual tables: the module interface, R*Tree, `dbstat`, FTS5, FTS3 and FTS4 (with `fts4aux`) on the documented shadow-table layouts, and `vec0` for exact k-nearest-neighbour search over float32, int8 and bit vectors.
- `SearchAsync` and `Search` on the happy path: full-text (FTS5, bm25) and vector (`vec0`, exact k-NN) results fused by reciprocal rank, with an optional filter.
- The backup API, `VACUUM INTO` and incremental blob I/O.
- `:memory:` databases.

### Changed

- The encryption path (SQLCipher-4-compatible) has passed the project's own review (not an external audit) against the published SQLCipher design and test vectors. Encrypted databases sort in memory only, so no plaintext reaches temporary files.

### Notes

- The `RecursiveAI.OneLite.SQLitePCLRaw` and `.Cli` packages are still placeholders.
- Known differences from SQLite 3.53.4 are listed in docs/compatibility.md.

## [0.1.0-preview.1]

First preview: the storage layer and a read-only SQL engine. Files are the standard SQLite-compatible format; anything not listed here is not implemented yet.

### Added

- Storage layer: the database file format (all page types, overflow chains, freelist, pointer maps and auto-vacuum, UTF-8 and UTF-16, page sizes 512 to 65536, `WITHOUT ROWID`), records, the B-tree with balancing, the pager and page cache, the rollback journal (DELETE, TRUNCATE, PERSIST, MEMORY) with hot-journal recovery, and WAL with the shared `-shm` index, file locking that coexists with other processes, recovery and every checkpoint mode.
- A resumable core: every I/O is a suspend point, so the same code runs under the sync driver (`Statement.Step`) and the async driver (`Statement.StepAsync`) with no allocation on cached reads.
- A pluggable VFS: local files and memory, plus browser OPFS (main thread and worker), Web Locks and database import and export; fault injection for durability tests.
- Engine layer, read-only: `Database.OpenReadOnly`, `Connection.Prepare`, `Statement.Step`/`StepAsync`, typed column readers and `OneLiteException` with result and extended codes. `SELECT` with joins, subqueries, CTEs, compound selects, grouping and aggregates is coming in the next preview; this preview runs single-table queries with expressions, affinity, collation and the core, math and date functions.
- SQLCipher-4-compatible encryption at the storage layer: encrypted database, journal and WAL, passphrase and raw keys, and crash-safe online rekey.
- Forensic reader (`ForensicDatabase`): read-only snapshots as of any WAL commit, free-space reports and record carving; it takes no locks and never writes.

### Notes

- The `RecursiveAI.OneLite.Data`, `.SQLitePCLRaw` and `.Cli` packages are placeholders in this preview.
- The encryption code has not had its review yet; don't rely on it for protecting data.
