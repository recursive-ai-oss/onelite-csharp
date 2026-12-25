using System.Collections.Generic;
using System.Linq;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// Undoing a transaction that outgrew the cache without any crash: ROLLBACK, ROLLBACK TO, a statement that fails, and closing the connection.
/// The rows, then and after reopening, are those of the same work without the undone part. The work is seeded: deletes, inserts into the
/// freed pages and updates, in an order that differs from seed to seed.
/// </summary>
public sealed class SpillUndoTests
{
    public enum Undo
    {
        Rollback,
        RollbackTo,
        FailedStatement,
        Close,
    }

    // seed 10 is one where ROLLBACK did not restore the rows before the journal was synced ahead of every overwrite
    private static readonly int[] Seeds = CrashHarness.Full ? [.. Enumerable.Range(1, 40)] : [1, 2, 10];

    public static IEnumerable<object[]> SampledCases() => CrashHarness.Sample(Cases(), 5);

    public static IEnumerable<object[]> Cases()
    {
        foreach (Undo undo in Enum.GetValues<Undo>())
        {
            foreach (JournalMode journal in new[] { JournalMode.Delete, JournalMode.Truncate, JournalMode.Persist, JournalMode.Wal })
            {
                foreach (int cache in new[] { 5, 10, 25 })
                {
                    yield return [undo, journal, cache];
                }
            }
        }
    }

    private sealed record Op(string Sql, object[] Args);

    // Each list of operations frees pages, fills them again and always rewrites enough to outgrow the cache.
    private static List<Op> Ops(Random r, ref int next)
    {
        var ops = new List<Op>();
        int count = r.Next(4, 12);
        int rewrite = r.Next(count);
        for (int i = 0; i < count; i++)
        {
            int from = r.Next(1, Math.Max(2, next - 10));
            if (i == rewrite)
            {
                ops.Add(new Op("UPDATE t SET g = g + 1", []));
                ops.Add(new Op(string.Empty, []));
            }

            switch (r.Next(6))
            {
                case 0 or 1:
                    ops.Add(new Op($"DELETE FROM t WHERE id BETWEEN {from} AND {from + r.Next(5, 60)}", []));
                    break;
                case 2 or 3:
                    for (int n = r.Next(5, 40); n > 0; n--)
                    {
                        ops.Add(new Op($"INSERT INTO t VALUES({next},0,?1)", [CrashHarness.Bytes(next, r.Next(900))]));
                        next++;
                    }

                    break;
                case 4:
                    ops.Add(new Op(string.Empty, []));
                    break;
                default:
                    ops.Add(new Op($"UPDATE t SET b = ?1 WHERE id BETWEEN {from} AND {from + r.Next(1, 30)}", [CrashHarness.Bytes(from, r.Next(900))]));
                    break;
            }
        }

        return ops;
    }

    private static void Apply(Connection c, List<Op> ops)
    {
        foreach (Op op in ops)
        {
            if (op.Sql.Length == 0)
            {
                SpillShapes.Evict(c, "main", 150);
            }
            else
            {
                CrashHarness.Run(c, op.Sql, op.Args);
            }
        }
    }

    [Theory]
    [MemberData(nameof(SampledCases))]
    public void TheRowsAreThoseOfTheWorkThatWasKept(Undo undo, JournalMode journal, int cache)
    {
        foreach (int seed in Seeds)
        {
            for (int autoVacuum = 0; autoVacuum <= 2; autoVacuum++)
            {
                try
                {
                    Case(undo, journal, cache, seed, autoVacuum);
                }
                catch (Exception e) when (e is not Xunit.Sdk.XunitException)
                {
                    Assert.Fail($"seed {seed}, auto_vacuum {autoVacuum}: {e.Message} {(e as OneLiteException)?.Detail}");
                }
            }
        }
    }

    private static void Case(Undo undo, JournalMode journal, int cache, int seed, int autoVacuum)
    {
        string what = $"seed {seed}, auto_vacuum {autoVacuum}";
        var h = new CrashHarness { Journal = journal, PageSize = 512, CacheSize = cache, AutoVacuum = autoVacuum };
        var roomy = new CrashHarness { Journal = journal, PageSize = 512, CacheSize = 100_000, AutoVacuum = autoVacuum };
        var r = new Random(seed);
        int next = 1;
        MemoryVfs start = h.Create(c =>
        {
            CrashHarness.Run(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, g INT CHECK(g < 1000), b BLOB)");
            CrashHarness.Run(c, "BEGIN");
            for (; next <= 150; next++)
            {
                CrashHarness.Run(c, $"INSERT INTO t VALUES({next},0,?1)", CrashHarness.Bytes(next, r.Next(900)));
            }

            CrashHarness.Run(c, "CREATE TABLE q(x BLOB)");
            for (int i = 0; i < 160; i++)
            {
                CrashHarness.Run(c, "INSERT INTO q VALUES(?1)", CrashHarness.Bytes(1000 + i, 400));
            }

            CrashHarness.Run(c, "COMMIT");
            CrashHarness.Run(c, "DELETE FROM t WHERE id BETWEEN 20 AND 45");
        });
        List<Op> kept = Ops(r, ref next), undone = Ops(r, ref next), later = Ops(r, ref next);

        // the same work without the undone part, on a cache that holds everything
        MemoryVfs twin = CrashHarness.Clone(start);
        if (undo is Undo.RollbackTo or Undo.FailedStatement)
        {
            using Database d = Database.Open(CrashHarness.Main, roomy.Options(twin));
            using Connection c = roomy.Connect(d);
            CrashHarness.Run(c, "BEGIN");
            Apply(c, kept);
            Apply(c, later);
            CrashHarness.Run(c, "COMMIT");
        }

        string want = h.Rows(CrashHarness.Clone(twin), 1);

        MemoryVfs disk = CrashHarness.Clone(start);
        var fault = new FaultVfs(disk, new FaultOptions { SectorSize = 512 });
        string file = journal == JournalMode.Wal ? CrashHarness.Main + "-wal" : CrashHarness.Main;
        bool Spilled(long since) => fault.Ops.Skip((int)since).Any(o => o.Kind == FaultOpKind.Write && o.Path == file);

        using (Database d = Database.Open(CrashHarness.Main, h.Options(fault)))
        using (Connection c = h.Connect(d))
        {
            CrashHarness.Run(c, "BEGIN");
            long mark = fault.OpCount;
            switch (undo)
            {
                case Undo.Rollback:
                    Apply(c, kept);
                    Apply(c, undone);
                    Assert.True(Spilled(mark), what + ": no spill");
                    CrashHarness.Run(c, "ROLLBACK");
                    break;
                case Undo.RollbackTo:
                    Apply(c, kept);
                    CrashHarness.Run(c, "SAVEPOINT s");
                    Apply(c, undone);
                    CrashHarness.Run(c, "UPDATE t SET g = g + 1");
                    SpillShapes.Evict(c, "main", 150);
                    Assert.True(Spilled(mark), what + ": no spill");
                    CrashHarness.Run(c, "ROLLBACK TO s");
                    Apply(c, later);
                    CrashHarness.Run(c, "COMMIT");
                    break;
                case Undo.FailedStatement:
                    Apply(c, kept);

                    // rewrites or adds every row and fails at the last one, after pages of the transaction have reached the file
                    string sql = seed % 2 == 0
                        ? "UPDATE t SET b = x'01' || b, g = CASE WHEN id = (SELECT max(id) FROM t) THEN 5000 ELSE g + 1 END"
                        : "INSERT INTO t SELECT id + 100000, g, b FROM t UNION ALL SELECT min(id), 0, NULL FROM t";
                    Assert.Throws<OneLiteException>(() => CrashHarness.Run(c, sql));
                    Assert.True(Spilled(mark), what + ": no spill");
                    Assert.False(c.AutoCommit, what);
                    Apply(c, later);
                    CrashHarness.Run(c, "COMMIT");
                    break;
                default:
                    Apply(c, kept);
                    Apply(c, undone);
                    Assert.True(Spilled(mark), what + ": no spill");
                    break;
            }

            if (undo != Undo.Close)
            {
                Assert.Equal("ok", CrashHarness.Read(c, "PRAGMA integrity_check"));
            }
        }

        // reopened as the close left it, and after a power cut there
        foreach (CrashPolicy policy in new[] { CrashPolicy.KeepAll, CrashPolicy.DropUnsynced })
        {
            if (policy.Mode == CrashMode.DropUnsynced && undo == Undo.Close)
            {
                continue;
            }

            string got = h.Rows(fault.CrashImage(fault.OpCount, policy).ToMemoryVfs(), 1);
            Assert.True(got == want, $"{what}, {policy.Mode}: rows {got}, expected {want}");
        }

        string reopened = h.Rows(CrashHarness.Clone(disk), 1);
        Assert.True(reopened == want, $"{what}, reopened: rows {reopened}, expected {want}");
    }
}
