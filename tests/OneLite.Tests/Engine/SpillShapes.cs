using System.Collections.Generic;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// Transactions that are several times the size of a ten-page cache: they free pages, take them again and rewrite a whole table, so changed
/// pages have to reach the database file before the transaction ends.
/// </summary>
internal static class SpillShapes
{
    private static void Run(Connection c, string sql, params object[] args) => CrashHarness.Run(c, sql, args);

    public static void Setup(CrashHarness h, Connection c, string s)
    {
        Run(c, $"CREATE TABLE {s}.t(id INTEGER PRIMARY KEY, g INT, b BLOB)");
        Run(c, $"CREATE TABLE {s}.r(id INTEGER PRIMARY KEY, n INT CHECK(n < 1000), x BLOB)");
        Run(c, $"CREATE TABLE {s}.q(x BLOB)");
        Run(c, "BEGIN");
        for (int i = 1; i <= 24; i++)
        {
            Run(c, $"INSERT INTO {s}.t VALUES(?1,0,?2)", i, CrashHarness.Bytes(i, (h.PageSize * (1 + (i % 3)) / 2) + (i * 7)));
        }

        for (int i = 1; i <= 40; i++)
        {
            Run(c, $"INSERT INTO {s}.r VALUES(?1,0,?2)", i, CrashHarness.Bytes(100 + i, h.PageSize * 3 / 4));
        }

        for (int i = 1; i <= 40; i++)
        {
            Run(c, $"INSERT INTO {s}.q VALUES(?1)", CrashHarness.Bytes(200 + i, h.PageSize * 3 / 4));
        }

        Run(c, "COMMIT");
        Run(c, $"DELETE FROM {s}.t WHERE id % 7 = 0");
    }

    public static MemoryVfs Start(CrashHarness h) => h.Create(c =>
    {
        for (int i = 0; i < h.Names.Length; i++)
        {
            Setup(h, c, i == 0 ? "main" : i == 1 ? "b" : "c");
        }
    });

    /// <summary>Rewrites every row of the large table, then pushes changed pages out.</summary>
    public static void Dirty(Connection c, string s, int round)
    {
        Run(c, $"UPDATE {s}.r SET x = ?1 || substr(x, 2)", new byte[] { (byte)round });
        Evict(c, s);
    }

    /// <summary>
    /// Holds forty cursors open on a table the transaction leaves alone, each pinning another page. The engine grows its cache rather than
    /// write a page while it makes room for a change, and reading alone reuses the few clean frames that leaves (in an auto-vacuum database
    /// nothing at all would reach the file before COMMIT), so it takes more pinned pages than that.
    /// </summary>
    public static void Evict(Connection c, string s, int hold = 40)
    {
        var open = new List<Statement>();
        try
        {
            for (int i = 1; i <= hold; i++)
            {
                Statement q = c.Prepare($"SELECT x FROM {s}.q WHERE rowid = {i}");
                open.Add(q);
                Assert.True(q.Step());
            }
        }
        finally
        {
            open.ForEach(q => q.Dispose());
        }
    }

    private static void Insert(CrashHarness h, Connection c, string s, int from, int count)
    {
        for (int i = from; i < from + count; i++)
        {
            Run(c, $"INSERT INTO {s}.t VALUES(?1,1,?2)", i, CrashHarness.Bytes(i, (h.PageSize * (1 + (i % 3)) / 2) + (i * 7)));
        }
    }

    /// <summary>Frees pages, takes them again and spills, twice over.</summary>
    public static void Change(CrashHarness h, Connection c, string s)
    {
        Run(c, $"DELETE FROM {s}.t WHERE id BETWEEN 3 AND 10");
        Dirty(c, s, 1);
        Insert(h, c, s, 40, 8);
        Run(c, $"DELETE FROM {s}.t WHERE id BETWEEN 12 AND 16");
        Run(c, $"DELETE FROM {s}.r WHERE id BETWEEN 5 AND 14");
        Dirty(c, s, 2);
        Insert(h, c, s, 60, 8);
        Run(c, $"DELETE FROM {s}.t WHERE id BETWEEN 40 AND 45");
        Dirty(c, s, 3);
    }

    /// <summary>An auto-vacuum transaction with <c>incremental_vacuum</c> inside it and, by <paramref name="shape"/>, savepoints around that.</summary>
    public static void Vacuum(CrashHarness h, Connection c, string shape)
    {
        void Free(int from, int to)
        {
            Run(c, $"DELETE FROM r WHERE id BETWEEN {from} AND {to}");
            Run(c, $"DELETE FROM t WHERE id BETWEEN {from / 2} AND {to / 2}");
        }

        Dirty(c, "main", 1);
        switch (shape)
        {
            case "plain":
                Free(5, 20);
                Run(c, "PRAGMA incremental_vacuum");
                Insert(h, c, "main", 60, 6);
                break;
            case "released":
                Run(c, "SAVEPOINT s");
                Free(5, 20);
                Run(c, "PRAGMA incremental_vacuum");
                Run(c, "RELEASE s");
                break;
            case "rolledback":
                Run(c, "SAVEPOINT s");
                Free(5, 20);
                Run(c, "PRAGMA incremental_vacuum");
                Insert(h, c, "main", 60, 6);
                Dirty(c, "main", 2);
                Run(c, "ROLLBACK TO s");
                Run(c, "RELEASE s");
                break;
            default:
                Free(1, 6);
                Run(c, "SAVEPOINT a");
                Free(10, 18);
                Run(c, "SAVEPOINT b");
                Run(c, "PRAGMA incremental_vacuum(5)");
                Insert(h, c, "main", 60, 6);
                Dirty(c, "main", 2);
                Run(c, "ROLLBACK TO b");
                Run(c, "PRAGMA incremental_vacuum");
                Dirty(c, "main", 3);
                Run(c, "ROLLBACK TO a");
                Run(c, "PRAGMA incremental_vacuum(3)");
                break;
        }

        Dirty(c, "main", 4);
    }
}
