using System.Collections.Generic;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// A statement or an inner savepoint is rolled back inside a savepoint, the same pages change again, and the savepoint is rolled back: every
/// row, index entry and page must be as they were when it was opened.
/// </summary>
public sealed class SavepointAfterUndoTests
{
    public enum Inner
    {
        FailedStatement,
        RollbackToAndRelease,
        RollbackToAndKeep,
        FailedStatementInInnerSavepoint,
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (Inner inner in Enum.GetValues<Inner>())
        {
            foreach (JournalMode journal in new[] { JournalMode.Delete, JournalMode.Persist, JournalMode.Wal, JournalMode.Memory })
            {
                foreach (int autoVacuum in new[] { 0, 1 })
                {
                    foreach (bool begin in new[] { false, true })
                    {
                        yield return [inner, journal, autoVacuum, begin];
                    }
                }
            }
        }
    }

    private const string All = "SELECT a, length(v), hex(substr(v, 1, 4)) FROM t NOT INDEXED ORDER BY a";
    private const string Index = "SELECT group_concat(a) FROM (SELECT a FROM t WHERE a > -1 ORDER BY a)";

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheSavepointRollsBackToWhatItSaw(Inner inner, JournalMode journal, int autoVacuum, bool begin)
    {
        var h = new CrashHarness { Journal = journal, AutoVacuum = autoVacuum, CacheSize = 2000 };
        var vfs = new MemoryVfs();
        string rows, index;
        using (Database d = Database.Open(CrashHarness.Main, h.Options(vfs)))
        using (Connection c = h.Connect(d))
        {
            CrashHarness.Run(c, "CREATE TABLE t(a UNIQUE, v)");
            CrashHarness.Run(c, "INSERT INTO t VALUES(1, 0)");
            if (begin)
            {
                CrashHarness.Run(c, "BEGIN");
            }

            CrashHarness.Run(c, "SAVEPOINT s1");
            rows = CrashHarness.Read(c, All);
            index = CrashHarness.Read(c, Index);
            switch (inner)
            {
                case Inner.FailedStatement:
                    Fail(c);
                    break;
                case Inner.FailedStatementInInnerSavepoint:
                    CrashHarness.Run(c, "SAVEPOINT s2");
                    Fail(c);
                    CrashHarness.Run(c, "RELEASE s2");
                    break;
                default:
                    CrashHarness.Run(c, "SAVEPOINT s2");
                    CrashHarness.Run(c, "INSERT INTO t VALUES(2, zeroblob(9000))");
                    CrashHarness.Run(c, "ROLLBACK TO s2");
                    if (inner == Inner.RollbackToAndRelease)
                    {
                        CrashHarness.Run(c, "RELEASE s2");
                    }

                    break;
            }

            CrashHarness.Run(c, "INSERT INTO t VALUES(3, zeroblob(9000))");
            CrashHarness.Run(c, "UPDATE t SET v = 7 WHERE a = 1");
            CrashHarness.Run(c, "ROLLBACK TO s1");
            Assert.Equal("ok", CrashHarness.Read(c, "PRAGMA integrity_check"));
            Assert.Equal(rows, CrashHarness.Read(c, All));
            Assert.Equal(index, CrashHarness.Read(c, Index));
            CrashHarness.Run(c, "RELEASE s1");
            if (begin)
            {
                CrashHarness.Run(c, "COMMIT");
            }
        }

        using (Database d = Database.Open(CrashHarness.Main, h.Options(vfs)))
        using (Connection c = d.Connect())
        {
            Assert.Equal("ok", CrashHarness.Read(c, "PRAGMA integrity_check"));
            Assert.Equal(rows, CrashHarness.Read(c, All));
            Assert.Equal(index, CrashHarness.Read(c, Index));
        }
    }

    public enum Shape
    {
        MultiRowInsertThenSingleRows,
        MultiRowUpdateThenSingleRows,
        OneSmallRowAfterAFailure,
        InnerRollbackReleasedThenSingleRows,
        ShrunkByVacuumThenGrownInside,
        ShrunkByVacuumThenGrownAndReleased,
    }

    public static IEnumerable<object[]> ShapeCases()
    {
        foreach (Shape shape in Enum.GetValues<Shape>())
        {
            foreach (JournalMode journal in new[] { JournalMode.Delete, JournalMode.Truncate, JournalMode.Persist, JournalMode.Wal })
            {
                yield return [shape, journal];
            }
        }
    }

    [Theory]
    [MemberData(nameof(ShapeCases))]
    public void EveryRowAndIndexEntryComesBack(Shape shape, JournalMode journal)
    {
        bool vacuum = shape is Shape.ShrunkByVacuumThenGrownInside or Shape.ShrunkByVacuumThenGrownAndReleased;
        var h = new CrashHarness { Journal = journal, AutoVacuum = vacuum ? 2 : 0, CacheSize = 2000, PageSize = 1024 };
        var vfs = new MemoryVfs();
        const string Dump = "SELECT a, hex(v) FROM t NOT INDEXED ORDER BY a";
        const string Keys = "SELECT group_concat(a) FROM (SELECT a FROM t WHERE a > -1 ORDER BY a)";
        string rows, keys;
        using (Database d = Database.Open(CrashHarness.Main, h.Options(vfs)))
        using (Connection c = h.Connect(d))
        {
            CrashHarness.Run(c, "CREATE TABLE t(a UNIQUE, v)");
            for (int i = 1; i <= 60; i++)
            {
                CrashHarness.Run(c, $"INSERT INTO t VALUES({i}, ?1)", CrashHarness.Bytes(i, 500));
            }

            if (vacuum)
            {
                CrashHarness.Run(c, "DELETE FROM t WHERE a < 25");
            }

            CrashHarness.Run(c, "BEGIN");
            CrashHarness.Run(c, "SAVEPOINT o");
            rows = CrashHarness.Read(c, Dump);
            keys = CrashHarness.Read(c, Keys);
            switch (shape)
            {
                case Shape.MultiRowInsertThenSingleRows:
                    Refused(c, "INSERT INTO t SELECT 100, 0 UNION ALL SELECT 1, 0");
                    SingleRows(c);
                    break;
                case Shape.MultiRowUpdateThenSingleRows:
                    Refused(c, "UPDATE t SET a = 11 WHERE a > 10");
                    SingleRows(c);
                    break;
                case Shape.OneSmallRowAfterAFailure:
                    Refused(c, "INSERT INTO t SELECT 100, 0 UNION ALL SELECT 1, 0");
                    CrashHarness.Run(c, "INSERT INTO t VALUES(7000, 7)");
                    break;
                case Shape.InnerRollbackReleasedThenSingleRows:
                    CrashHarness.Run(c, "SAVEPOINT s");
                    CrashHarness.Run(c, "INSERT INTO t VALUES(3000, 3)");
                    CrashHarness.Run(c, "ROLLBACK TO s");
                    CrashHarness.Run(c, "RELEASE s");
                    SingleRows(c);
                    break;
                default:
                    CrashHarness.Run(c, "PRAGMA incremental_vacuum");
                    CrashHarness.Run(c, "SAVEPOINT s");
                    SingleRows(c);
                    for (int i = 0; i < 40; i++)
                    {
                        CrashHarness.Run(c, $"INSERT INTO t VALUES({4000 + i}, ?1)", CrashHarness.Bytes(4000 + i, 900));
                    }

                    if (shape == Shape.ShrunkByVacuumThenGrownAndReleased)
                    {
                        CrashHarness.Run(c, "RELEASE s");
                        SingleRows(c, 5000);
                    }

                    break;
            }

            CrashHarness.Run(c, "ROLLBACK TO o");
            Assert.Equal("ok", CrashHarness.Read(c, "PRAGMA integrity_check"));
            Assert.Equal(rows, CrashHarness.Read(c, Dump));
            Assert.Equal(keys, CrashHarness.Read(c, Keys));
            CrashHarness.Run(c, "COMMIT");
        }

        using (Database d = Database.Open(CrashHarness.Main, h.Options(vfs)))
        using (Connection c = d.Connect())
        {
            Assert.Equal("ok", CrashHarness.Read(c, "PRAGMA integrity_check"));
            Assert.Equal(rows, CrashHarness.Read(c, Dump));
            Assert.Equal(keys, CrashHarness.Read(c, Keys));
        }
    }

    private static void SingleRows(Connection c, int from = 2000)
    {
        for (int i = 0; i < 12; i++)
        {
            CrashHarness.Run(c, $"INSERT INTO t VALUES({from + i}, ?1)", CrashHarness.Bytes(from + i, i % 2 == 0 ? 5 : 900));
        }
    }

    private static void Refused(Connection c, string sql) => Assert.Throws<OneLiteException>(() => CrashHarness.Run(c, sql));

    private static void Fail(Connection c) =>
        Assert.Throws<OneLiteException>(() => CrashHarness.Run(c, "INSERT INTO t SELECT 2, 0 UNION ALL SELECT 1, 0"));
}
