using System.Collections.Generic;
using System.Linq;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;
using PagerClass = RecursiveAI.OneLite.Storage.Pager.Pager;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// An auto-vacuum moves pages and cuts pages off the file. Rolling back to a savepoint opened before that must bring every one back.
/// </summary>
public sealed class SavepointVacuumTests
{
    private const string All = "SELECT count(*), group_concat(id || ':' || v) FROM (SELECT id, v FROM t ORDER BY id)";

    private static string Scalar(Connection c, string sql) => CrashHarness.Read(c, sql);

    private static DatabaseOptions Options(IVfs vfs, bool incremental, int cache) => new()
    {
        Vfs = vfs,
        PageSize = 512,
        AutoVacuum = true,
        IncrementalVacuum = incremental,
        CacheSize = cache,
    };

    private static void Fill(Connection c, string mode)
    {
        Scalar(c, "PRAGMA journal_mode=" + mode);
        Scalar(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
        Scalar(c, "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<60) INSERT INTO t SELECT i, printf('old%0300d', i) FROM n");
        Scalar(c, "DELETE FROM t WHERE id BETWEEN 5 AND 25");
    }

    private static void AssertReopens(IVfs vfs, DatabaseOptions o, string want)
    {
        using Database d = Database.Open("a.db", o with { Vfs = vfs });
        using Connection c = d.Connect();
        Assert.Equal("ok", Scalar(c, "PRAGMA integrity_check"));
        Assert.Equal(want, Scalar(c, All));
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (string mode in new[] { "delete", "persist", "wal" })
        {
            foreach (int cache in new[] { -2000, 3 })
            {
                yield return [mode, cache, "UPDATE t SET v='new'||substr(v,4) WHERE id>30", "PRAGMA incremental_vacuum"];
                yield return [mode, cache, "DELETE FROM t WHERE id<=20", "PRAGMA incremental_vacuum"];
                yield return [mode, cache, "", "PRAGMA incremental_vacuum"];
                yield return [mode, cache, "", "PRAGMA incremental_vacuum(3)"];
                yield return [mode, cache, "", "PRAGMA incremental_vacuum; INSERT INTO t SELECT id+1000, v FROM t"];
                yield return [mode, cache, "DELETE FROM t WHERE id>50", "SAVEPOINT inner; PRAGMA incremental_vacuum; RELEASE inner"];
            }
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void RollbackToAfterAnIncrementalVacuumRestoresEveryPage(string mode, int cache, string before, string inside)
    {
        var vfs = new MemoryVfs();
        DatabaseOptions o = Options(vfs, incremental: true, cache);
        string want;
        using (Database d = Database.Open("a.db", o))
        using (Connection c = d.Connect())
        {
            Fill(c, mode);
            Scalar(c, "BEGIN");
            if (before.Length != 0)
            {
                Scalar(c, before);
            }

            want = Scalar(c, All);
            Scalar(c, "SAVEPOINT s");
            foreach (string sql in inside.Split(';'))
            {
                Scalar(c, sql);
            }

            Scalar(c, "ROLLBACK TO s");
            Assert.Equal("ok", Scalar(c, "PRAGMA integrity_check"));
            Assert.Equal(want, Scalar(c, All));

            // a statement that fails part way undoes only itself, after a vacuum too
            Scalar(c, "PRAGMA incremental_vacuum(2)");
            Assert.Throws<OneLiteException>(() => Scalar(c, "INSERT INTO t SELECT id+2000, v FROM t UNION ALL SELECT (SELECT max(id) FROM t WHERE id<2000), 'x'"));
            Scalar(c, "COMMIT");
        }

        AssertReopens(vfs, o, want);
    }

    // Full auto-vacuum moves pages inside COMMIT. When that COMMIT is refused because a reader is there, the savepoints are still open.
    [Theory]
    [InlineData(-2000)]
    [InlineData(3)]
    public void RollbackToAfterARefusedCommitOfAFullAutoVacuumDatabase(int cache)
    {
        var vfs = new MemoryVfs();
        DatabaseOptions o = Options(vfs, incremental: false, cache);
        string want;
        using (Database d = Database.Open("a.db", o))
        using (Connection c = d.Connect())
        using (Connection reader = d.Connect())
        {
            Fill(c, "delete");
            Scalar(c, "BEGIN");
            Scalar(c, "UPDATE t SET v='new'||substr(v,4) WHERE id>30");
            want = Scalar(c, All);
            Scalar(c, "SAVEPOINT s");
            Scalar(c, "DELETE FROM t WHERE id<40");
            Scalar(reader, "BEGIN");
            Scalar(reader, "SELECT count(*) FROM t");
            OneLiteException busy = Assert.Throws<OneLiteException>(() => Scalar(c, "COMMIT"));
            Assert.Equal(5, busy.Code & 0xFF);
            Scalar(reader, "ROLLBACK");
            Scalar(c, "ROLLBACK TO s");
            Assert.Equal("ok", Scalar(c, "PRAGMA integrity_check"));
            Assert.Equal(want, Scalar(c, All));
            Scalar(c, "COMMIT");
        }

        AssertReopens(vfs, o, want);
    }

    private static void Drive(PagerClass p, Func<PagerStatus> op)
    {
        PagerStatus s;
        while ((s = op()) == PagerStatus.Pending)
        {
            p.ExecuteSync();
        }

        Assert.Equal(PagerStatus.Ok, s);
    }

    // The pager keeps two header fields of its own, for when page 1 is not cached.
    [Fact]
    public void RollbackToASavepointRestoresTheLargestRootPageAndTheIncrementalFlag()
    {
        var vfs = new MemoryVfs();
        var options = new PagerOptions { PageSize = 512, AutoVacuum = true, CacheSize = 3 };
        using PagerClass p = PagerClass.Open(vfs, "a.db", options);
        p.BeginReadSync();
        p.BeginWriteSync();
        for (int i = 0; i < 12; i++)
        {
            p.Release(p.AllocateSync());
        }

        p.CommitSync();
        p.BeginWriteSync();
        p.Release(p.GetSync(1));
        uint root = p.LargestRootPage;
        int level = p.OpenSavepoint();
        Drive(p, () => p.SetLargestRootPage(root + 4));
        Drive(p, () => p.SetIncrementalFlag(true));
        p.RollbackSavepointSync(level);
        p.CommitSync();
        for (uint n = 2; n <= p.PageCount; n++)
        {
            p.Release(p.GetSync(n));
        }

        Assert.Equal(root, p.LargestRootPage);
        Assert.False(p.IncrementalVacuum);
        p.EndReadSync();
    }
}
