using System.Collections.Generic;
using System.Linq;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// With the default 2 MiB cache: a transaction that changes a few rows, deletes a range, inserts into the freed pages and deletes a range
/// that is not cached. It is then ended in each way there is, or the process is "killed" (a copy of its files), and every saved row must be
/// exactly as it was.
/// </summary>
public sealed class SpillSavedRowsTests
{
    private const int Rows = 1500;
    private const int MaxBlob = 12000;

    public enum Ending
    {
        Rollback,
        RollbackAfterFailedStatement,
        Close,
    }

    [Theory]
    [InlineData(JournalMode.Delete, 2, Ending.Rollback, false, false)]
    [InlineData(JournalMode.Delete, 2, Ending.RollbackAfterFailedStatement, false, false)]
    [InlineData(JournalMode.Delete, 4, Ending.Close, false, false)]
    [InlineData(JournalMode.Truncate, 4, Ending.Rollback, false, false)]
    [InlineData(JournalMode.Persist, 4, Ending.Close, false, false)]
    [InlineData(JournalMode.Delete, 24, Ending.Close, true, false)]
    [InlineData(JournalMode.Delete, 2, Ending.Rollback, false, true)]
    [InlineData(JournalMode.Delete, 4, Ending.Close, false, true)]
    [InlineData(JournalMode.Wal, 7, Ending.Rollback, false, false)]
    public void SavedRowsSurviveAnUnfinishedLargeTransaction(JournalMode journal, int seed, Ending end, bool encrypted, bool noSharedMemory)
    {
        var h = new CrashHarness { CacheSize = -2000, Journal = journal, Encrypted = encrypted, NoSharedMemory = noSharedMemory };
        var r = new Random(seed);
        MemoryVfs vfs = h.Create(c =>
        {
            CrashHarness.Run(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, g INT, b BLOB)");
            CrashHarness.Run(c, "BEGIN");
            for (int i = 1; i <= Rows; i++)
            {
                CrashHarness.Run(c, "INSERT INTO t VALUES(?1,0,?2)", i, CrashHarness.Bytes(i, r.Next(MaxBlob)));
            }

            CrashHarness.Run(c, "COMMIT");
        });
        CrashHarness.State before = h.Capture(vfs);

        // the files as a process killed now leaves them: everything it has written
        void Killed(string when) => h.Check(() => CrashHarness.Clone(vfs), before, before, "killed " + when);

        Database d = Database.Open(CrashHarness.Main, h.Options(vfs));
        Connection c = h.Connect(d);
        try
        {
            int next = Rows + 1;
            void Cut(int from, int count) => CrashHarness.Run(c, "DELETE FROM t WHERE id BETWEEN ?1 AND ?2", from, from + count);
            CrashHarness.Run(c, "BEGIN");
            int first = r.Next(Rows * 9 / 10, Rows);
            for (int i = first; i < Math.Min(Rows, first + r.Next(1, 60)); i++)
            {
                CrashHarness.Run(c, "UPDATE t SET g = 50, b = ?2 WHERE id = ?1", i, CrashHarness.Bytes(i + 7, r.Next(MaxBlob)));
            }

            Cut(r.Next(Rows / 20, Rows / 5), r.Next(Rows / 6, Rows / 3));
            for (int i = r.Next(300, 600); i > 0; i--, next++)
            {
                CrashHarness.Run(c, "INSERT INTO t VALUES(?1,1,?2)", next, CrashHarness.Bytes(next, r.Next(MaxBlob)));
            }

            Killed("after the inserts");
            Cut(r.Next(Rows * 6 / 10, Rows * 7 / 10), r.Next(Rows / 5, Rows / 3));
            Killed("after the second delete");
            CrashHarness.Read(c, $"SELECT sum(length(b)) FROM t WHERE id > {Rows * 8 / 10}");
            Killed("after the scan");

            if (end == Ending.RollbackAfterFailedStatement)
            {
                // fails part way: the first rows go in, then a key that exists
                Assert.Throws<OneLiteException>(() => CrashHarness.Run(c, $"INSERT INTO t SELECT id + {next}, g, b FROM t WHERE id <= 40 UNION ALL SELECT 1, 0, x'00'"));
                Killed("after the failed statement");
            }

            if (end != Ending.Close)
            {
                CrashHarness.Run(c, "ROLLBACK");
                h.Check(() => CrashHarness.Clone(vfs), before, before, "after ROLLBACK");
            }
        }
        finally
        {
            c.Dispose();
            d.Dispose();
        }

        h.Check(() => CrashHarness.Clone(vfs), before, before, "after closing");
    }
}
