# OneLite

[Website](https://recursiveai.org/onelite/) · [Docs](https://recursiveai.org/onelite/docs/) · [Cookbook](https://recursiveai.org/onelite/cookbook/)

**A SQLite-compatible embedded database in pure C#: it reads and writes
the same database, journal and WAL files and behaves like SQLite 3.53.4,
passing 5,939,878 of 5,939,879 sqllogictest records, with no native
library. On our 16-workload benchmark suite its geometric-mean time is
0.74× that of native SQLite through Microsoft.Data.Sqlite on x64 and
0.93× on arm64 ([benchmarks](docs/benchmarks.md), with how to reproduce),
and it goes where native SQLite can't: NativeAOT, trimmed apps and the
browser.** Opt-in extras keep files standard: concurrent writers,
SQLCipher-compatible encryption, real async and a vector table.

[![NuGet](https://img.shields.io/nuget/v/RecursiveAI.OneLite)](https://www.nuget.org/packages/RecursiveAI.OneLite)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#install)
[![License](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](#license)

> **Known issue in OneLite 1.0.0 and 1.0.1:** in the DELETE, TRUNCATE and PERSIST journal modes, data saved earlier can be damaged when a transaction larger than the page cache (about 2 MB by default) doesn't complete: because it is rolled back, the program is killed or crashes, or the power fails. The damage is lasting. `Database.Open` and the ADO.NET package use DELETE mode for new files. `Database.OpenAsync` uses WAL mode by default.
>
> What to do now: run `PRAGMA journal_mode=WAL` once for each database file. The file keeps the setting. In our tests, killing the process hundreds of times in WAL mode caused no damage and lost no commit. We haven't tested power loss.
>
> If you can't use WAL, set `PRAGMA cache_size` on every connection to more than the size of the database plus what a transaction adds.
>
> Separately, don't run `PRAGMA incremental_vacuum` in the same transaction as other changes, with or without a savepoint. Rolling back to the savepoint can damage the file in any journal mode, and so can a crash during `COMMIT` in the DELETE, TRUNCATE and PERSIST modes. Run it on its own, outside a transaction.
>
> In any journal mode, a write cancelled through a `CancellationToken` can damage data. Outside a transaction, a half-finished write can be saved, for example a row without its index entry. Inside a transaction, it can be saved if the transaction is committed, or if the same write is run again on the open database. Don't pass a token to statements that write; inside `WriteAsync`, check it between statements. Don't pass the token to `WriteAsync` itself either: in WAL mode it can report a cancellation although the changes were saved, so running it again would apply them twice. If a write inside a transaction was cancelled, roll the transaction back, then close the database and open it again before writing.
>
> In any journal mode, rolling back to a savepoint can leave rows or index entries behind. It happens when an earlier statement inside that savepoint failed, or an inner savepoint was rolled back, and the program then went on writing. In that case don't use `ROLLBACK TO` (`RollbackToSavepoint` in EF Core, `Rollback(name)` in ADO.NET); roll back the whole transaction instead. `integrity_check` can still answer `ok`, because a leftover row is not structural damage.
>
> If one of these may have happened, run `PRAGMA integrity_check` with the `sqlite3` tool: in 1.0.0 and 1.0.1, OneLite's own check can answer `ok` although index entries are missing. Any answer other than `ok` means the file is damaged. If missing index entries are the only problem, `REINDEX` repairs them. `ok` rules out structural damage, but not a changed value, so compare important data with a backup. Neither setting repairs a file that is already damaged.
>
> Version 1.0.2 will fix this.

```csharp
using RecursiveAI.OneLite;

await using var db = await Database.OpenAsync("app.db");     // a standard SQLite file; sqlite3 can open it too
await db.ExecuteAsync($"create table if not exists dogs(id integer primary key, name text not null, age int)");
await db.WriteAsync(async tx =>                                // one write transaction, committed on return
{
    await tx.ExecuteAsync($"insert into dogs(name, age) values ({"Cleo"}, {4})");
    await tx.ExecuteAsync($"insert into dogs(name, age) values ({"Rex"}, {11})");
});

int maxAge = 10;
var young = await db.QueryAsync<Dog>($"select * from dogs where age < {maxAge}");   // {maxAge} is bound, never pasted into the SQL
foreach (var d in young)
    Console.WriteLine($"{d.Id} {d.Name} {d.Age}");                                  // 1 Cleo 4

[OneLiteRow]                                   // mapped by a source generator in the package: no reflection
public record Dog(long Id, string Name, int Age);
```

Already on `Microsoft.Data.Sqlite` or EF Core? Keep your code and swap
the native library out with the adapter package:

```csharp
RecursiveAI.OneLite.SQLitePCLRaw.OneLiteBatteries.Init();   // instead of SQLitePCL.Batteries_V2.Init()
```

## Why OneLite

- **The same database, file for file.** Files written by `sqlite3` read
  back identically, and files OneLite writes pass `sqlite3`'s
  `integrity_check` with the same `.dump`. Both can work on one WAL
  database at the same time. FTS3/4/5, R*Tree and SQLCipher 4 files work
  in both directions ([compatibility](docs/compatibility.md)).
- **The same answers.** SQL results, type affinity, collation, result
  codes and error messages match SQLite 3.53.4: 5,939,878 of 5,939,879
  sqllogictest records pass (SQLite 3.53.4 fails the remaining one the
  same way), and differential runs against `sqlite3` find no unexplained
  difference. Every known difference is listed.
- **Fast.** Against native SQLite 3.53.4 on an x64 Ryzen 9 7950X3D, over
  16 workloads (geometric mean of time, below 1 is faster):
  `RecursiveAI.OneLite.Data` against `Microsoft.Data.Sqlite` 0.74, and
  the engine against raw `sqlite3_step` 0.73. Joins and `vec0` searches
  take about a third of the time; the first prepare of new SQL text
  (1.8×) and FTS5 top-10 queries (1.7×) are slower
  ([benchmarks](docs/benchmarks.md), [slower rows](docs/known-issues.md)).
- **Runs anywhere .NET runs.** No native binary to ship or match to a
  platform: NativeAOT, trimming, and the browser over the origin private
  file system ([platforms](docs/platforms.md), [browser](docs/browser.md)).
- **Improvements you opt into.** Row-level `BEGIN CONCURRENT` writers
  ([concurrency](docs/concurrency.md)), SQLCipher-4-compatible encryption
  ([encryption](docs/encryption.md)), real async over a pluggable file
  system layer, an exact-nearest-neighbour `vec0` table with hybrid
  full-text and vector search ([vec](docs/vec.md)), and read-only
  recovery of damaged files ([forensics](docs/forensics.md)).

## Install

```sh
dotnet add package RecursiveAI.OneLite
```

Target framework `net10.0`; the namespace is `RecursiveAI.OneLite`.

| Package | What it is |
|---|---|
| `RecursiveAI.OneLite` | The database and the API above. No third-party dependencies |
| `RecursiveAI.OneLite.Data` | ADO.NET provider with real async |
| `RecursiveAI.OneLite.SQLitePCLRaw` | Runs `Microsoft.Data.Sqlite` and EF Core on OneLite ([adapter](docs/adapter.md)) |
| `RecursiveAI.OneLite.Cli` | The `onelite` shell, used like `sqlite3`, with `.dump`, `.import` and `.recover` ([cli](docs/cli.md)) |

## Where to go

- **Using it:** [the API above in full](docs/happy-path.md) (queries,
  write transactions, typed tables, migrations, search), the
  [ADO.NET provider](docs/data.md), [errors](docs/errors.md).
- **Compatibility, with every known difference:** [docs/compatibility.md](docs/compatibility.md).
- **Evidence:** [benchmarks](docs/benchmarks.md), [sqllogictest](docs/sqllogictest.md),
  [durability](docs/durability.md), [known issues](docs/known-issues.md).
- **Building from source:** [docs/building.md](docs/building.md).
- **What changed:** [CHANGELOG.md](CHANGELOG.md).

## License

Licensed under either of [MIT](LICENSE-MIT) or
[Apache-2.0](LICENSE-APACHE) at your option.

Copyright (c) Recursive AI, LLC. OneLite is an independent project and
is not affiliated with, endorsed by, or sponsored by the SQLite
developers or Hipp, Wyrick & Company. SQLite is a registered trademark
of Hipp, Wyrick & Company.
