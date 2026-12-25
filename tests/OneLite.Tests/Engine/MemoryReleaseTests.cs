using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using RecursiveAI.OneLite.Data;
using RecursiveAI.OneLite.Storage.Crypto;
using RecursiveAI.OneLite.Vm;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>A closed connection is not kept alive by anything on the thread that used it.</summary>
public sealed class MemoryRetentionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onelite-release-" + Guid.NewGuid().ToString("N"));

    public MemoryRetentionTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private string File_(string name) => Path.Combine(_dir, name);

    private static void Run(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        while (s.Step())
        {
        }
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void AssertCollected(params WeakReference[] references)
    {
        Collect();
        foreach (WeakReference r in references)
        {
            Assert.False(r.IsAlive, "a closed connection or database is still reachable");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] UseAndClose(string path, Action<Connection> use)
    {
        using var db = Database.Open(path);
        using Connection c = db.Connect();
        use(c);
        return [new WeakReference(c), new WeakReference(db)];
    }

    [Fact]
    public void AClosedConnectionIsCollectedOnTheThreadThatCompiledAndRanIt() => AssertCollected(UseAndClose(File_("a.db"), static c =>
    {
        c.CreateCollation("back", static (a, b) => b.SequenceCompareTo(a));
        Run(c, "create table t(x text collate back)");
        Run(c, "create index i on t(x)");
        Run(c, "insert into t values('a'), ('b'), (json_set('{\"k\":1}', '$.k', 2))");
        Run(c, "select x from t order by x");
    }));

    [Fact]
    public void AClosedConnectionIsCollectedAfterAFailedCompile() => AssertCollected(UseAndClose(File_("a.db"), static c =>
    {
        Run(c, "create table t(x)");
        Assert.Throws<OneLiteException>(() => c.Prepare("select nothing from t"));
    }));

    [Fact]
    public void AClosedConnectionIsCollectedAfterAStepThrew() => AssertCollected(UseAndClose(File_("a.db"), static c =>
    {
        c.CreateFunction("boom", 0, static _ => throw new InvalidOperationException("boom"));
        Assert.ThrowsAny<Exception>(() => Run(c, "select boom()"));
        Run(c, "create table t(x unique)");
        Run(c, "insert into t values(1)");
        Assert.Throws<OneLiteException>(() => Run(c, "insert into t values(1)"));
    }));

    [Fact]
    public async Task AClosedConnectionIsCollectedAfterAsyncUse()
    {
        WeakReference[] weak = await UseAndCloseAsync(File_("a.db"));
        // The continuations of the awaits have to unwind before nothing on any stack refers to the connection.
        await Task.Yield();
        AssertCollected(weak);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference[]> UseAndCloseAsync(string path)
    {
        await using var db = Database.Open(path);
        await using Connection c = await db.ConnectAsync();
        await using (Statement s = c.Prepare("create table t(x)"))
        {
            await s.StepAsync();
        }

        await using (Statement s = c.Prepare("select count(*) from t"))
        {
            Assert.True(await s.StepAsync());
        }

        return [new WeakReference(c), new WeakReference(db)];
    }

    [Fact]
    public void AClosedDataConnectionIsCollected() => AssertCollected(UseData(File_("a.db")));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] UseData(string path)
    {
        using var c = new OneLiteConnection("Data Source=" + path);
        c.Open();
        using var command = c.CreateCommand();
        command.CommandText = "create table t(x); insert into t values(zeroblob(1000)); select x from t";
        using (var reader = command.ExecuteReader())
        {
            Assert.True(reader.Read());
        }

        object engine = typeof(OneLiteConnection).GetProperty("Engine", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(c)!;
        return [new WeakReference(engine), new WeakReference(c)];
    }

    [Fact]
    public void AStatementRunInsideAnotherLeavesTheOuterContextAndKeepsNeitherAlive()
    {
        using var outerDb = Database.Open(File_("outer.db"));
        using Connection outer = outerDb.Connect();
        outer.CreateCollation("back", static (a, b) => b.SequenceCompareTo(a));
        WeakReference[] inner = [];
        outer.CreateFunction("nested", 1, args =>
        {
            inner = UseAndClose(File_("inner.db"), static c =>
            {
                c.CreateCollation("back", static (a, b) => a.SequenceCompareTo(b));
                Run(c, "select 'a' < 'b' collate back");
            });
            return args[0];
        });

        Run(outer, "create table t(x text collate back)");
        Run(outer, "insert into t values('a'), ('c'), ('b')");

        // The comparison after the nested statement still uses the outer connection's collation.
        using (Statement s = outer.Prepare("select group_concat(v, '') from (select nested(x) as v from t order by nested(x) collate back)"))
        {
            Assert.True(s.Step());
            Assert.Equal("cba", s.GetString(0));
        }

        AssertCollected(inner);
    }

    [Fact]
    public void ADisposedStatementRefusesItsColumnsAndBindings()
    {
        using var db = Database.Open(":memory:");
        using Connection c = db.Connect();
        Statement s = c.Prepare("select ?1");
        s.Bind(1, 5);
        Assert.True(s.Step());
        s.Dispose();
        Assert.Equal(1, s.ParameterCount);
        Assert.Throws<ObjectDisposedException>(() => s.GetInt64(0));
        Assert.Throws<ObjectDisposedException>(() => s.Bind(1, 6));
    }
}

/// <summary>Pages given back: at the end of a transaction, on a lower cache_size, on shrink_memory and on dispose.</summary>
public sealed class PageCacheReleaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onelite-shrink-" + Guid.NewGuid().ToString("N"));

    public PageCacheReleaseTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private static void Run(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        while (s.Step())
        {
        }
    }

    private static long Number(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        Assert.True(s.Step());
        return s.GetInt64(0);
    }

    private static void AssertWithinLimit(Storage.Pager.Pager pager)
        => Assert.InRange(pager.FrameCount, 0, pager.FrameLimit + pager.FrameSlack);

    [Theory]
    [InlineData("delete", false)]
    [InlineData("wal", false)]
    [InlineData("delete", true)]
    [InlineData("wal", true)]
    [InlineData("memory", false)]
    public void TheCacheReturnsToItsSizeAfterLargeTransactionsAndReads(string journal, bool encrypted)
    {
        using var key = encrypted ? CipherKey.FromPassphrase("secret") : null;
        using var db = Database.Open(Path.Combine(_dir, "a.db"), new DatabaseOptions { CacheSize = 50, Key = key });
        using Connection c = db.Connect();
        Run(c, "pragma journal_mode=" + journal);
        Run(c, "create table t(id integer primary key, body blob)");
        Run(c, "insert into t values(1, zeroblob(2000000))");
        AssertWithinLimit(c.Pager);

        Run(c, "begin");
        for (int i = 0; i < 200; i++)
        {
            Run(c, "insert into t(body) values(zeroblob(9000))");
        }

        Run(c, "commit");
        AssertWithinLimit(c.Pager);

        Assert.Equal(2000000 + (200 * 9000), Number(c, "select total(length(body)) from t"));
        AssertWithinLimit(c.Pager);

        Run(c, "begin");
        Run(c, "update t set body = zeroblob(9001)");
        Run(c, "rollback");
        AssertWithinLimit(c.Pager);

        Run(c, "pragma cache_size=10");
        Assert.InRange(c.Pager.FrameCount, 0, 10);

        Run(c, "pragma shrink_memory");
        Assert.Equal(0, c.Pager.FrameCount);
        Assert.Equal(2000000 + (200 * 9000), Number(c, "select total(length(body)) from t"));
        Assert.Equal("ok", Text(c, "pragma integrity_check"));
    }

    [Fact]
    public void ShrinkMemoryUnderAnOpenReadLeavesTheRowsRight()
    {
        using var db = Database.Open(Path.Combine(_dir, "a.db"), new DatabaseOptions { CacheSize = 20 });
        using Connection c = db.Connect();
        Run(c, "create table t(id integer primary key, v text)");
        Run(c, "with recursive n(i) as (select 1 union all select i + 1 from n where i < 3000) insert into t select i, printf('%0200d', i) from n");
        using Statement s = c.Prepare("select id, v from t");
        int rows = 0;
        while (s.Step())
        {
            rows++;
            if (rows % 100 == 1)
            {
                Run(c, "pragma shrink_memory");
            }

            Assert.Equal(s.GetInt64(0).ToString("D200", System.Globalization.CultureInfo.InvariantCulture), s.GetString(1));
        }

        Assert.Equal(3000, rows);
    }

    private static string? Text(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        Assert.True(s.Step());
        return s.GetString(0);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void ShrinkMemoryInsideATransactionKeepsItsChanges(string journal)
    {
        using var db = Database.Open(Path.Combine(_dir, "a.db"), new DatabaseOptions { CacheSize = 20 });
        using Connection c = db.Connect();
        Run(c, "pragma journal_mode=" + journal);
        Run(c, "create table t(body blob)");
        Run(c, "insert into t values(zeroblob(500000))");
        Run(c, "begin");
        Run(c, "savepoint s");
        Run(c, "update t set body = zeroblob(400000)");
        Run(c, "pragma shrink_memory");
        Run(c, "insert into t values(zeroblob(100000))");
        Run(c, "rollback to s");
        Run(c, "pragma shrink_memory");
        Assert.Equal(500000, Number(c, "select total(length(body)) from t"));
        Run(c, "insert into t values(zeroblob(100000))");
        Run(c, "pragma shrink_memory");
        Run(c, "commit");
        AssertWithinLimit(c.Pager);
        Assert.Equal(600000, Number(c, "select total(length(body)) from t"));
        Assert.Equal("ok", Text(c, "pragma integrity_check"));
    }

    [Theory]
    [InlineData("delete", false)]
    [InlineData("wal", true)]
    public async Task EveryPagerOfADisposedConnectionHoldsNoPages(string journal, bool async)
    {
        using var key = CipherKey.FromPassphrase("secret");
        var db = Database.Open(Path.Combine(_dir, "a.db"), new DatabaseOptions { Key = journal == "wal" ? key : null });
        Connection c = db.Connect();
        Run(c, "pragma journal_mode=" + journal);
        Run(c, "attach ':memory:' as m");
        Run(c, "attach '" + Path.Combine(_dir, "b.db").Replace("'", "''", StringComparison.Ordinal) + "' as f");
        foreach (string table in new[] { "main.t", "temp.u", "m.v", "f.w" })
        {
            Run(c, "create table " + table + "(body blob)");
            Run(c, "insert into " + table + " values(zeroblob(300000))");
        }

        Storage.Pager.Pager[] pagers = [c.Pager, c.Temp!.Pager, c.Attached[0].Pager, c.Attached[1].Pager];
        if (async)
        {
            await c.DisposeAsync();
            await db.DisposeAsync();
        }
        else
        {
            c.Dispose();
            db.Dispose();
        }

        foreach (Storage.Pager.Pager pager in pagers)
        {
            Assert.Equal(0, pager.FrameCount);
        }
    }

    [Fact]
    public void AnInMemoryDatabaseIsGoneOnceItIsClosedThoughItsObjectsAreHeld()
    {
        var db = Database.Open(":memory:");
        Connection c = db.Connect();
        Run(c, "create table t(x)");
        var storage = (Storage.Vfs.MemoryVfs)c.SortVfs!;
        Assert.NotNull(storage.Export("memory.db"));
        c.Dispose();
        Assert.Null(storage.Export("memory.db"));
        db.Dispose();
    }

    [Fact]
    public void ASharedInMemoryDatabaseStaysUntilTheDatabaseAndItsLastConnectionAreClosed()
    {
        var db = Database.Open("file:shared-release?mode=memory&cache=shared");
        Connection a = db.Connect();
        Connection b = db.Connect();
        Run(a, "create table t(x)");
        var storage = (Storage.Vfs.MemoryVfs)a.SortVfs!;
        a.Dispose();
        db.Dispose();
        Assert.Equal(0, Number(b, "select count(*) from t"));
        Assert.NotNull(storage.Export("memory.db"));
        b.Dispose();
        Assert.Null(storage.Export("memory.db"));
    }
}

/// <summary>Measures the whole heap, so it runs with no other test beside it.</summary>
[CollectionDefinition(nameof(HeapMeasurement), DisableParallelization = true)]
public sealed class HeapMeasurement
{
}

[Collection(nameof(HeapMeasurement))]
public sealed class HeldHeapTests : IDisposable
{
    private const int Large = 16 << 20;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onelite-heap-" + Guid.NewGuid().ToString("N"));

    public HeldHeapTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private static void Run(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        while (s.Step())
        {
        }
    }

    // Writes and reads one large value and returns every object, disposed or not as asked, so that the caller holds them.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object[] WriteLarge(string path, bool close)
    {
        var db = Database.Open(path);
        Connection c = db.Connect();
        Run(c, "pragma journal_mode=wal");
        Run(c, "create table t(body blob)");
        Statement insert = c.Prepare("insert into t values(?1)");
        insert.Bind(1, new byte[Large]);
        insert.Step();
        insert.Dispose();
        Statement select = c.Prepare("select body from t");
        Assert.True(select.Step());
        Assert.Equal(Large, select.GetBlob(0).Length);
        select.Dispose();
        if (close)
        {
            c.Dispose();
            db.Dispose();
        }

        return [db, c, insert, select];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeBuffersAreGivenBackThoughTheObjectsAreHeld(bool close)
    {
        long before = GC.GetTotalMemory(forceFullCollection: true);
        object[] held = WriteLarge(Path.Combine(_dir, "a.db"), close);
        long after = GC.GetTotalMemory(forceFullCollection: true);
        GC.KeepAlive(held);
        // Open, the connection keeps its 2 MB cache; either way it must not keep the 16 MB value in any copy.
        Assert.InRange(after - before, long.MinValue, 8 << 20);
        if (!close)
        {
            ((Connection)held[1]).Dispose();
            ((Database)held[0]).Dispose();
        }
    }
}
