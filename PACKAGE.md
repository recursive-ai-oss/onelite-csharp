# OneLite

**A SQLite-compatible embedded database in pure C#: it reads and writes the same database, journal and WAL files and behaves like SQLite 3.53.4, passing 5,939,878 of 5,939,879 sqllogictest records, with no native library. On geometric mean it runs faster than native SQLite through Microsoft.Data.Sqlite, and it goes where native SQLite can't: NativeAOT, trimmed apps and the browser.**

```sh
dotnet add package RecursiveAI.OneLite
```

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

Opt-in extras keep files standard: concurrent writers, SQLCipher-compatible encryption, real async, a vector table. `RecursiveAI.OneLite.Data` is an ADO.NET provider; `RecursiveAI.OneLite.SQLitePCLRaw` runs `Microsoft.Data.Sqlite` and EF Core on OneLite.

- README, benchmarks and compatibility (with every known difference): https://github.com/recursive-ai-oss/onelite-csharp
- Changelog: https://github.com/recursive-ai-oss/onelite-csharp/blob/main/CHANGELOG.md
- License: MIT OR Apache-2.0

OneLite is an independent project and is not affiliated with, endorsed by, or sponsored by the SQLite developers or Hipp, Wyrick & Company. SQLite is a registered trademark of Hipp, Wyrick & Company.
