using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RecursiveAI.OneLite.Data;
using RecursiveAI.OneLite.Oracle;
using RecursiveAI.OneLite.Storage.Crypto;
using RecursiveAI.OneLite.Storage.Vfs;
using RecursiveAI.OneLite.Tests.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>Files named in SQL (ATTACH, VACUUM INTO) must reach the local file system from every in-memory connection.</summary>
public sealed class NamedFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onelite-named-" + Guid.NewGuid().ToString("N"));

    public NamedFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private string P(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    private static string Q(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static async Task Exec(Connection c, string sql, bool async = false)
    {
        using Statement s = c.Prepare(sql);
        while (async ? await s.StepAsync(TestContext.Current.CancellationToken) : s.Step())
        {
        }
    }

    private static string Read(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        var rows = new List<string>();
        while (s.Step())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, s.ColumnCount).Select(i => s.GetString(i))));
        }

        return string.Join(';', rows);
    }

    private static DatabaseOptions Keyed(bool encrypted) => new() { Key = encrypted ? CipherKey.FromPassphrase("secret") : null };

    /// <summary>The file is a whole database on disk holding these rows: a fresh connection says so, and the reference shell too where there is one.</summary>
    private static void AssertDatabase(string path, string query, string expected, bool encrypted = false)
    {
        Assert.True(File.Exists(path), path + " was not written");
        using (Database d = Database.OpenReadOnly(path, Keyed(encrypted)))
        using (Connection c = d.Connect())
        {
            Assert.Equal("ok", Read(c, "PRAGMA integrity_check"));
            Assert.Equal(expected, Read(c, query));
        }

        if (encrypted)
        {
            Assert.ThrowsAny<OneLiteException>(() =>
            {
                using Database d = Database.OpenReadOnly(path);
                using Connection c = d.Connect();
                Read(c, query);
            });
        }
        else if (SqliteOracle.Path != null)
        {
            (int exit, string output) = SqliteOracle.Run(path, "PRAGMA integrity_check; " + query + ";");
            Assert.True(exit == 0, output);
            Assert.Equal("ok\n" + expected.Replace(';', '\n'), output.Replace("\r", "", StringComparison.Ordinal).TrimEnd('\n'));
        }
    }

    private void Seed(string name, bool encrypted)
    {
        using Database d = Database.Open(P(name), Keyed(encrypted));
        using Connection c = d.Connect();
        Exec(c, "CREATE TABLE s(x)").GetAwaiter().GetResult();
        Exec(c, "INSERT INTO s VALUES(10),(11)").GetAwaiter().GetResult();
    }

    public static IEnumerable<TheoryDataRow<string, bool, bool>> Kinds()
    {
        foreach (string name in new[] { ":memory:", "", "file::memory:", "file:m1?mode=memory", "file:m2?mode=memory&cache=shared", "file:/named" })
        {
            foreach (bool encrypted in new[] { false, true })
            {
                yield return new(name, encrypted, false);
                yield return new(name, encrypted, true);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task VacuumIntoAndAttachReachTheDisk(string name, bool encrypted, bool async)
    {
        Seed("existing.db", encrypted);
        // "file:/named" stands for an ordinary database file.
        string main = name == "file:/named" ? P("main.db") : name;
        using (Database d = Database.Open(main, Keyed(encrypted)))
        using (Connection c = d.Connect())
        {
            await Exec(c, "CREATE TABLE t(a)", async);
            await Exec(c, "INSERT INTO t VALUES(1),(2)", async);
            await Exec(c, $"VACUUM INTO {Q(P("copy.db"))}", async);
            await Exec(c, $"VACUUM INTO {Q("file:" + P("uri.db"))}", async);

            await Exec(c, $"ATTACH {Q(P("existing.db"))} AS e", async);
            Assert.Equal("10;11", Read(c, "SELECT x FROM e.s ORDER BY x"));
            await Exec(c, "INSERT INTO e.s VALUES(12)", async);
            await Exec(c, $"ATTACH {Q("file:" + P("created.db"))} AS n", async);
            await Exec(c, "CREATE TABLE n.u(y)", async);
            await Exec(c, "INSERT INTO n.u VALUES(7)", async);
            await Exec(c, $"VACUUM e INTO {Q(P("fromattached.db"))}", async);
            await Exec(c, "DETACH e", async);
            await Exec(c, "DETACH n", async);
        }

        AssertDatabase(P("copy.db"), "SELECT a FROM t ORDER BY a", "1;2", encrypted);
        AssertDatabase(P("uri.db"), "SELECT a FROM t ORDER BY a", "1;2", encrypted);
        AssertDatabase(P("existing.db"), "SELECT x FROM s ORDER BY x", "10;11;12", encrypted);
        AssertDatabase(P("created.db"), "SELECT y FROM u", "7", encrypted);
        AssertDatabase(P("fromattached.db"), "SELECT x FROM s ORDER BY x", "10;11;12", encrypted);
    }

    [Fact]
    public async Task TheHappyPathReachesTheDisk()
    {
        await using Database db = await Database.OpenAsync(":memory:", ct: TestContext.Current.CancellationToken);
        await db.ExecuteScriptAsync($"CREATE TABLE t(a); INSERT INTO t VALUES(3); VACUUM INTO {Q(P("h.db"))}; ATTACH {Q(P("h2.db"))} AS x; CREATE TABLE x.u(a); INSERT INTO x.u SELECT a FROM t;",
            TestContext.Current.CancellationToken);
        AssertDatabase(P("h.db"), "SELECT a FROM t", "3");
        AssertDatabase(P("h2.db"), "SELECT a FROM u", "3");
    }

    public static IEnumerable<TheoryDataRow<string, bool>> DataStrings()
    {
        foreach (string s in new[]
        {
            "Data Source=:memory:", "Data Source=shared1;Mode=Memory;Cache=Shared", "Data Source=own;Mode=Memory", "Data Source=:memory:;Cache=Shared",
            "Data Source=file::memory:", "Data Source=file:shared2?mode=memory&cache=shared", "Data Source=:memory:;Password=secret", "file",
        })
        {
            yield return new(s, false);
            yield return new(s, true);
        }
    }

    [Theory]
    [MemberData(nameof(DataStrings))]
    public async Task AdoNetReachesTheDisk(string connectionString, bool async)
    {
        bool encrypted = connectionString.Contains("Password", StringComparison.Ordinal);
        Seed("existing.db", encrypted);
        if (connectionString == "file")
        {
            connectionString = "Data Source=" + P("main.db");
        }

        using (var c = new OneLiteConnection(connectionString))
        {
            c.Open();
            async Task<object?> Run(string sql)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                return async ? await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken) : cmd.ExecuteScalar();
            }

            await Run("DROP TABLE IF EXISTS t; CREATE TABLE t(a); INSERT INTO t VALUES(1),(2)");
            await Run($"VACUUM INTO {Q(P("copy.db"))}");
            await Run($"ATTACH {Q(P("existing.db"))} AS e");
            Assert.Equal(2L, await Run("SELECT count(*) FROM e.s"));
            await Run("INSERT INTO e.s VALUES(12)");
            await Run($"ATTACH {Q(P("created.db"))} AS n; CREATE TABLE n.u(y); INSERT INTO n.u VALUES(7)");
        }

        AssertDatabase(P("copy.db"), "SELECT a FROM t ORDER BY a", "1;2", encrypted);
        AssertDatabase(P("existing.db"), "SELECT x FROM s ORDER BY x", "10;11;12", encrypted);
        AssertDatabase(P("created.db"), "SELECT y FROM u", "7", encrypted);
    }

    [Fact]
    public async Task AStorageBackendTheCallerSuppliedKeepsTheNamedFiles()
    {
        var vfs = new MemoryVfs();
        using Database d = Database.Open(":memory:", new DatabaseOptions { Vfs = vfs });
        using Connection c = d.Connect();
        await Exec(c, "CREATE TABLE t(a)");
        await Exec(c, $"VACUUM INTO {Q(P("v.db"))}");
        await Exec(c, $"ATTACH {Q(P("a.db"))} AS x");
        await Exec(c, "CREATE TABLE x.u(y)");
        Assert.NotNull(vfs.Export(P("v.db")));
        Assert.NotNull(vfs.Export(P("a.db")));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData("")]
    [InlineData("PRAGMA page_size=8192;")]
    [InlineData("PRAGMA auto_vacuum=1;")]
    [InlineData("PRAGMA encoding='UTF-16le';")]
    public async Task VacuumIntoFromAnEmptyDatabaseWritesAnEmptyDatabase(string setup)
    {
        using Database d = Database.Open(":memory:");
        using Connection c = d.Connect();
        if (setup.Length > 0)
        {
            await Exec(c, setup);
        }

        await Exec(c, $"VACUUM INTO {Q(P("e.db"))}");
        Assert.Equal(setup.Contains("8192", StringComparison.Ordinal) ? 8192 : 4096, new FileInfo(P("e.db")).Length);
        AssertDatabase(P("e.db"), "SELECT count(*) FROM sqlite_schema", "0");

        // the first statement of a connection to a file that was never written
        File.WriteAllBytes(P("zero.db"), []);
        using Database z = Database.OpenReadOnly(P("zero.db"));
        using Connection zc = z.Connect();
        await Exec(zc, $"VACUUM INTO {Q(P("e2.db"))}");
        AssertDatabase(P("e2.db"), "SELECT count(*) FROM sqlite_schema", "0");
    }

    [Fact]
    public async Task VacuumIntoTargetsThatWriteNothingOrFail()
    {
        Seed("src.db", false);
        using Database d = Database.Open(P("src.db"));
        using Connection c = d.Connect();

        // As the reference shell: success and no file (an unused temp database, a private target).
        foreach (string sql in new[] { $"VACUUM temp INTO {Q(P("t.db"))}", $"VACUUM INTO {Q("file:" + P("m.db") + "?mode=memory")}", "VACUUM INTO ':memory:'", "VACUUM INTO ''" })
        {
            await Exec(c, sql);
        }

        Assert.Equal([P("src.db")], Directory.GetFiles(_dir).Select(f => f.Replace('\\', '/')));

        async Task Fails(string target, int code, string message)
        {
            OneLiteException e = await Assert.ThrowsAsync<OneLiteException>(() => Exec(c, $"VACUUM INTO {Q(target)}"));
            Assert.Equal(code, e.Code & 0xFF);
            Assert.Equal(message, e.Message);
        }

        await Fails("file:" + P("no.db") + "?mode=rw", ResultCode.CantOpen, "unable to open database: file:" + P("no.db") + "?mode=rw");
        await Fails("file:" + P("no.db") + "?mode=ro", ResultCode.CantOpen, "unable to open database: file:" + P("no.db") + "?mode=ro");
        await Fails("file:" + P("no.db") + "?mode=bogus", ResultCode.Error, "no such access mode: bogus");
        await Fails(P("missing/no.db"), ResultCode.CantOpen, "unable to open database: " + P("missing/no.db"));
        await Fails(_dir.Replace('\\', '/'), ResultCode.CantOpen, "unable to open database: " + _dir.Replace('\\', '/'));
        await Fails(P("src.db"), ResultCode.Error, "output file already exists");
        Assert.False(File.Exists(P("no.db")));

        File.WriteAllBytes(P("empty.db"), []);
        await Exec(c, $"VACUUM INTO {Q("file:" + P("empty.db") + "?mode=rw")}");
        AssertDatabase(P("empty.db"), "SELECT x FROM s ORDER BY x", "10;11");

        // ATTACH takes the same modes.
        foreach (string mode in new[] { "rw", "ro" })
        {
            await Assert.ThrowsAsync<OneLiteException>(() => Exec(c, $"ATTACH {Q("file:" + P("no.db") + "?mode=" + mode)} AS q"));
        }

        await Assert.ThrowsAsync<OneLiteException>(() => Exec(c, $"ATTACH {Q("file:" + P("no.db") + "?mode=bogus")} AS q"));
        Assert.False(File.Exists(P("no.db")));
    }

    [Fact]
    public async Task VacuumIntoItsOwnEmptyFileIsBusyAndKeepsTheFile()
    {
        File.WriteAllBytes(P("own.db"), []);
        using Database d = Database.Open(P("own.db"));
        using Connection c = d.Connect();
        OneLiteException e = await Assert.ThrowsAsync<OneLiteException>(() => Exec(c, $"VACUUM INTO {Q(P("own.db"))}"));
        Assert.Equal(ResultCode.Busy, e.Code & 0xFF);
        Assert.True(File.Exists(P("own.db")));
    }

    [Fact]
    public async Task AReadOnlyEmptyTargetFails()
    {
        File.WriteAllBytes(P("ro.db"), []);
        File.SetAttributes(P("ro.db"), FileAttributes.ReadOnly);
        try
        {
            using Database d = Database.Open(":memory:");
            using Connection c = d.Connect();
            await Exec(c, "CREATE TABLE t(a)");
            await Assert.ThrowsAsync<OneLiteException>(() => Exec(c, $"VACUUM INTO {Q(P("ro.db"))}"));
            Assert.Equal(0, new FileInfo(P("ro.db")).Length);
        }
        finally
        {
            File.SetAttributes(P("ro.db"), FileAttributes.Normal);
        }
    }

    // ---- several files, one of them in memory ----

    private static async Task<Connection> MemoryMainWithTwoFiles(Database d, IVfs? files)
    {
        Connection c = d.Connect();
        c.NamedFileVfsOverride = files;
        await Exec(c, "CREATE TABLE m(x)");
        await Exec(c, "ATTACH 'a.db' AS a");
        await Exec(c, "ATTACH 'b.db' AS b");
        return c;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACrashInACommitWithAPrivateDatabaseAmongTheFilesLeavesEachFileWhole(bool memoryMain)
    {
        // memoryMain: main is ":memory:". Otherwise main is a file that does not change, and ATTACH '' (private, in memory) comes before the files.
        var files = new FaultVfs(new MemoryVfs());
        using Database d = memoryMain ? Database.Open(":memory:") : Database.Open("main.db", new DatabaseOptions { Vfs = files });
        using Connection c = d.Connect();
        if (memoryMain)
        {
            c.NamedFileVfsOverride = files;
            await Exec(c, "CREATE TABLE m(x)");
        }
        else
        {
            await Exec(c, "CREATE TABLE keep(x)");
            await Exec(c, "ATTACH '' AS m");
            await Exec(c, "CREATE TABLE m.m(x)");
        }

        foreach (string s in new[] { "a", "b" })
        {
            await Exec(c, $"ATTACH '{s}.db' AS {s}");
            await Exec(c, $"CREATE TABLE {s}.t(v INTEGER, pad)");
            await Exec(c, $"INSERT INTO {s}.t SELECT 1, zeroblob(900) FROM generate_series(1, 60)");
        }

        long from = files.OpCount;
        await Exec(c, "BEGIN");
        await Exec(c, "INSERT INTO m VALUES(1)");
        await Exec(c, "UPDATE a.t SET v = 2");
        await Exec(c, "UPDATE b.t SET v = 2");
        await Exec(c, "COMMIT");
        long to = files.OpCount;
        Assert.Equal(!memoryMain, files.Ops.Skip((int)from).Any(o => o.Path.Contains("-mj", StringComparison.Ordinal)));

        for (long at = from; at <= to; at++)
        {
            foreach (CrashPolicy policy in new[] { CrashPolicy.DropUnsynced, CrashPolicy.KeepAll, new CrashPolicy { Seed = 3 }, new CrashPolicy { Seed = 11 } })
            {
                MemoryVfs after = files.CrashImage(at, policy).ToMemoryVfs();
                var states = new List<string>();
                foreach (string name in new[] { "a.db", "b.db" })
                {
                    using Database r = Database.Open(name, new DatabaseOptions { Vfs = after });
                    using Connection rc = r.Connect();
                    string where = $"{name}, crash after call {at}";
                    Assert.True(Read(rc, "PRAGMA integrity_check") == "ok", where);
                    string state = Read(rc, "SELECT count(*), sum(v) FROM t");
                    Assert.True(state is "60|60" or "60|120", where + ": " + state);
                    states.Add(state);
                }

                // with a main database on disk the two files commit together
                Assert.True(memoryMain || states[0] == states[1], $"crash after call {at}: {states[0]} and {states[1]}");
            }
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("PRAGMA main.journal_mode=MEMORY", true)]
    [InlineData("ATTACH ':memory:' AS k; CREATE TABLE k.z(x)", true)]
    public async Task AMainOnDiskStillTiesTheFilesTogether(string extra, bool superJournal)
    {
        var files = new FaultVfs(new MemoryVfs());
        using Database d = Database.Open("main.db", new DatabaseOptions { Vfs = files });
        using Connection c = await MemoryMainWithTwoFiles(d, null);
        await Exec(c, "CREATE TABLE a.t(v)");
        await Exec(c, "CREATE TABLE b.t(v)");
        foreach (string sql in extra.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            await Exec(c, sql);
        }

        long from = files.OpCount;
        await Exec(c, "BEGIN");
        await Exec(c, "INSERT INTO a.t VALUES(1)");
        await Exec(c, "INSERT INTO b.t VALUES(1)");
        if (extra.StartsWith("ATTACH", StringComparison.Ordinal))
        {
            await Exec(c, "INSERT INTO k.z VALUES(1)");
        }

        await Exec(c, "COMMIT");
        Assert.Equal(superJournal, files.Ops.Skip((int)from).Any(o => o.Path.Contains("main.db-mj", StringComparison.Ordinal)));
        Assert.Equal("1|1", Read(c, "SELECT (SELECT count(*) FROM a.t), (SELECT count(*) FROM b.t)"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABusyAttachedFileLeavesAnInMemoryMainUncommitted(bool retry)
    {
        using Database d = Database.Open(":memory:");
        using Connection c = d.Connect();
        await Exec(c, "CREATE TABLE m(x)");
        await Exec(c, $"ATTACH {Q(P("a.db"))} AS a");
        await Exec(c, $"ATTACH {Q(P("b.db"))} AS b");
        await Exec(c, "CREATE TABLE a.t(x)");
        await Exec(c, "CREATE TABLE b.t(x)");
        await Exec(c, "BEGIN");
        await Exec(c, "INSERT INTO m VALUES(1)");
        await Exec(c, "INSERT INTO a.t VALUES(1)");
        await Exec(c, "INSERT INTO b.t VALUES(1)");

        const string Counts = "SELECT (SELECT count(*) FROM m), (SELECT count(*) FROM a.t), (SELECT count(*) FROM b.t)";
        using (Database other = Database.Open(P("b.db")))
        using (Connection o = other.Connect())
        {
            await Exec(o, "BEGIN");
            Read(o, "SELECT count(*) FROM t");
            OneLiteException e = await Assert.ThrowsAsync<OneLiteException>(() => Exec(c, "COMMIT"));
            Assert.Equal(ResultCode.Busy, e.Code & 0xFF);
            Assert.False(c.AutoCommit);
            Assert.Equal("0", Read(o, "SELECT count(*) FROM t"));
            await Exec(o, "COMMIT");
        }

        await Exec(c, retry ? "COMMIT" : "ROLLBACK");
        Assert.Equal(retry ? "1|1|1" : "0|0|0", Read(c, Counts));
        AssertDatabase(P("a.db"), "SELECT count(*) FROM t", retry ? "1" : "0");
        AssertDatabase(P("b.db"), "SELECT count(*) FROM t", retry ? "1" : "0");
    }

    [Fact]
    public async Task SavepointsRollbackAndDetachWithAnInMemoryMain()
    {
        using Database d = Database.Open(":memory:");
        using Connection c = d.Connect();
        await Exec(c, "CREATE TABLE m(x)");
        await Exec(c, $"ATTACH {Q(P("a.db"))} AS a");
        await Exec(c, "CREATE TABLE a.t(x)");
        foreach (string sql in new[]
        {
            "BEGIN", "INSERT INTO a.t VALUES(1)", "ROLLBACK",
            "SAVEPOINT one", "INSERT INTO m VALUES(2)", "INSERT INTO a.t VALUES(2)", "SAVEPOINT two", "INSERT INTO a.t VALUES(3)", "ROLLBACK TO two", "RELEASE one",
        })
        {
            await Exec(c, sql);
        }

        Assert.Equal("2", Read(c, "SELECT x FROM a.t"));
        await Exec(c, "DETACH a");
        AssertDatabase(P("a.db"), "SELECT x FROM t", "2");
    }

    // ---- failing I/O ----

    private static MemoryVfs SourceImage(int rows = 40)
    {
        var mem = new MemoryVfs();
        using Database d = Database.Open("src.db", new DatabaseOptions { Vfs = mem });
        using Connection c = d.Connect();
        Exec(c, "CREATE TABLE t(a, b)").GetAwaiter().GetResult();
        Exec(c, $"INSERT INTO t SELECT value, zeroblob(3000) FROM generate_series(1, {rows})").GetAwaiter().GetResult();
        return mem;
    }

    private static string CountIn(IVfs vfs, string path)
    {
        using Database d = Database.Open(path, new DatabaseOptions { Vfs = vfs });
        using Connection c = d.Connect();
        Assert.Equal("ok", Read(c, "PRAGMA integrity_check"));
        return Read(c, "SELECT count(*) FROM t");
    }

    [Theory]
    [InlineData(FaultCall.Write, false)]
    [InlineData(FaultCall.Write, true)]
    [InlineData(FaultCall.Truncate, false)]
    [InlineData(FaultCall.Sync, false)]
    [InlineData(FaultCall.Open, false)]
    public async Task VacuumIntoReportsEveryIoFailureAndLeavesNoPartialCopy(FaultCall call, bool diskFull)
    {
        await CheckVacuumFailures(call, diskFull, emptyTarget: false);
        await CheckVacuumFailures(call, diskFull, emptyTarget: true);
    }

    private static async Task CheckVacuumFailures(FaultCall call, bool diskFull, bool emptyTarget)
    {
        int failures = 0;
        for (int nth = 1; nth < 200; nth++)
        {
            MemoryVfs mem = SourceImage();
            if (emptyTarget)
            {
                mem.Import("copy.db", []);
            }

            var fault = new FaultVfs(mem);
            using (Database d = Database.Open("src.db", new DatabaseOptions { Vfs = fault }))
            using (Connection c = d.Connect())
            {
                Read(c, "SELECT count(*) FROM t");
                fault.AddRule(new FaultRule { Call = call, Nth = nth, Persistent = diskFull, ExtendedCode = diskFull ? VfsCodes.Full : VfsCodes.IoErr });
                bool failed = false;
                try
                {
                    await Exec(c, "VACUUM INTO 'copy.db'");
                }
                catch (OneLiteException)
                {
                    failed = true;
                }

                if (failed)
                {
                    failures++;
                    Assert.True((mem.Export("copy.db")?.Length ?? 0) == 0, $"{call} {nth}: a partial copy was left");
                }
                else
                {
                    Assert.Equal("40", CountIn(mem, "copy.db"));
                }
            }

            Assert.Equal("40", CountIn(mem, "src.db"));
        }

        Assert.True(failures > 0 || call == FaultCall.Truncate, "no call failed");
    }

    [Theory]
    [InlineData(FaultCall.Write)]
    [InlineData(FaultCall.Truncate)]
    [InlineData(FaultCall.Sync)]
    public async Task BackupReportsEveryIoFailureAndKeepsTheOldDestination(FaultCall call)
    {
        int failures = 0;
        for (int nth = 1; nth < 200; nth++)
        {
            var mem = new MemoryVfs();
            using (Database seed = Database.Open("dst.db", new DatabaseOptions { Vfs = mem }))
            using (Connection s = seed.Connect())
            {
                await Exec(s, "CREATE TABLE t(a, b)");
                await Exec(s, "INSERT INTO t SELECT value, zeroblob(3000) FROM generate_series(1, 90)");
            }

            using Database src = Database.Open(":memory:");
            using Connection sc = src.Connect();
            await Exec(sc, "CREATE TABLE t(a, b)");
            await Exec(sc, "INSERT INTO t SELECT value, zeroblob(3000) FROM generate_series(1, 40)");
            var fault = new FaultVfs(mem);
            bool failed = false;
            using (Database dst = Database.Open("dst.db", new DatabaseOptions { Vfs = fault }))
            using (Connection dc = dst.Connect())
            {
                Read(dc, "SELECT count(*) FROM t");
                fault.AddRule(new FaultRule { Call = call, Nth = nth });
                try
                {
                    using Backup b = Backup.Create(dc, "main", sc, "main");
                    Assert.Equal(BackupStatus.Done, b.Step(-1));
                }
                catch (OneLiteException)
                {
                    failed = true;
                    failures++;
                }
            }

            // After a failure the next opener may find a journal to play back; the content is one or the other, never a mix.
            string count = CountIn(mem, "dst.db");
            Assert.True(failed ? count is "90" or "40" : count == "40", $"{call} {nth}: {count} rows, failed={failed}");
            Assert.Equal("40", Read(sc, "SELECT count(*) FROM t"));
        }

        Assert.True(failures > 0, "no call failed");
    }

    // ---- backup ----

    [Theory]
    [InlineData("")]
    [InlineData("PRAGMA page_size=8192;")]
    [InlineData("PRAGMA journal_mode=wal;")]
    [InlineData("PRAGMA auto_vacuum=1;")]
    [InlineData("PRAGMA encoding='UTF-16le';")]
    public async Task BackupFromAnEmptyDatabaseEmptiesTheDestination(string setup)
    {
        using Database src = Database.Open(":memory:");
        using Connection sc = src.Connect();
        using (Database dst = Database.Open(P("dst.db")))
        using (Connection dc = dst.Connect())
        {
            if (setup.Length > 0)
            {
                await Exec(dc, setup);
            }

            await Exec(dc, "CREATE TABLE old(a)");
            await Exec(dc, "INSERT INTO old SELECT zeroblob(3000) FROM generate_series(1, 20)");
            using (Backup b = Backup.Create(dc, "main", sc, "main"))
            {
                Assert.Equal(BackupStatus.Done, b.Step(1));
                Assert.Equal(0, b.PageCount);
            }

            Assert.Equal("0", Read(dc, "SELECT count(*) FROM sqlite_schema"));
        }

        AssertDatabase(P("dst.db"), "SELECT count(*) FROM sqlite_schema", "0");
        AssertDatabase(P("dst.db"), "PRAGMA page_count", "1");

        // and a destination that did not exist becomes a database, not an empty file
        using (Database dst = Database.Open(P("new.db")))
        using (Connection dc = dst.Connect())
        {
            using Backup b = Backup.Create(dc, "main", sc, "main");
            Assert.Equal(BackupStatus.Done, b.Step(-1));
        }

        Assert.Equal(4096, new FileInfo(P("new.db")).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupBetweenMemoryAndFile(bool async)
    {
        using Database mem = Database.Open(":memory:");
        using Connection m = mem.Connect();
        await Exec(m, "CREATE TABLE t(a)");
        await Exec(m, "INSERT INTO t SELECT value FROM generate_series(1, 3000)");
        using (Database file = Database.Open(P("f.db")))
        using (Connection f = file.Connect())
        {
            using (Backup unfinished = Backup.Create(f, "main", m, "main"))
            {
                Assert.Equal(BackupStatus.More, unfinished.Step(1));
            }

            Assert.Equal("0", Read(f, "SELECT count(*) FROM sqlite_schema"));
            using Backup b = Backup.Create(f, "main", m, "main");
            Assert.Equal(BackupStatus.Done, async ? await b.StepAsync(-1, TestContext.Current.CancellationToken) : b.Step(-1));
        }

        AssertDatabase(P("f.db"), "SELECT count(*) FROM t", "3000");

        using Database back = Database.Open(":memory:");
        using Connection k = back.Connect();
        using Database again = Database.Open(P("f.db"));
        using Connection a = again.Connect();
        using (Backup b = Backup.Create(k, "main", a, "main"))
        {
            Assert.Equal(BackupStatus.Done, b.Step(-1));
        }

        Assert.Equal("3000", Read(k, "SELECT count(*) FROM t"));
    }

    // ---- browser ----

    [Fact]
    public async Task InABrowserAFileNamedFromMemoryIsRefused()
    {
        Seed("plain.db", false);
        Connection.SimulateBrowser.Value = true;
        try
        {
            using Database d = Database.Open(":memory:");
            using Connection c = d.Connect();
            await Exec(c, "CREATE TABLE t(a)");
            foreach (string sql in new[] { $"VACUUM INTO {Q(P("b.db"))}", $"ATTACH {Q(P("b.db"))} AS x" })
            {
                OneLiteException e = await Assert.ThrowsAsync<OneLiteException>(() => Exec(c, sql));
                Assert.Equal(ResultCode.CantOpen, e.Code & 0xFF);
                Assert.Equal("unable to open database: " + P("b.db"), e.Message);
                Assert.Contains("lasting file system", e.Detail, StringComparison.Ordinal);
            }

            await Exec(c, "ATTACH ':memory:' AS m");
            await Exec(c, "VACUUM INTO ':memory:'");
            Assert.False(File.Exists(P("b.db")));

            // a database opened from a path works as before, its named files included
            using Database p = Database.Open(P("plain.db"));
            using Connection pc = p.Connect();
            await Exec(pc, $"ATTACH {Q(P("b.db"))} AS x");
            await Exec(pc, $"VACUUM INTO {Q(P("c.db"))}");
            Assert.True(File.Exists(P("c.db")));
        }
        finally
        {
            Connection.SimulateBrowser.Value = false;
        }
    }

    // ---- table_info ----

    [Fact]
    public async Task TableInfoShowsADefaultWithoutItsOuterParentheses()
    {
        using Database d = Database.Open(":memory:");
        using Connection c = d.Connect();
        await Exec(c, "CREATE TABLE t(a DEFAULT (1), b DEFAULT ( 1+2 ), c DEFAULT ((3)), d DEFAULT 'x')");
        Assert.Equal("1;1+2;(3);'x'", Read(c, "SELECT dflt_value FROM pragma_table_info('t')"));
        await Exec(c, "INSERT INTO t DEFAULT VALUES");
        Assert.Equal("1|3|3|x", Read(c, "SELECT * FROM t"));
    }
}
