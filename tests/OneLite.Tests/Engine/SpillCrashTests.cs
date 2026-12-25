using System.Collections.Generic;
using System.Linq;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// SQL transactions on a small cache that free, read and reuse pages, stopped after every storage call, over the file settings.
/// </summary>
public sealed class SpillCrashTests
{
    private static int Size(int i, int pageSize) => (pageSize * (1 + (i % 3)) / 2) + (i * 7);

    private static void Setup(CrashHarness h, Connection c, string schema)
    {
        CrashHarness.Run(c, $"CREATE TABLE {schema}.t(id INTEGER PRIMARY KEY, g INT, b BLOB)");
        CrashHarness.Run(c, $"CREATE TABLE {schema}.r(x BLOB)");
        CrashHarness.Run(c, "BEGIN");
        for (int i = 1; i <= 30; i++)
        {
            CrashHarness.Run(c, $"INSERT INTO {schema}.t VALUES(?1,0,?2)", i, CrashHarness.Bytes(i, Size(i, h.PageSize)));
        }

        for (int i = 1; i <= 90; i++)
        {
            CrashHarness.Run(c, $"INSERT INTO {schema}.r VALUES(?1)", CrashHarness.Bytes(100 + i, h.PageSize * 3 / 4));
        }

        CrashHarness.Run(c, "COMMIT");
        CrashHarness.Run(c, $"DELETE FROM {schema}.t WHERE id % 9 = 0");
    }

    private static void Change(CrashHarness h, Connection c, string s, bool incremental)
    {
        void Insert(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                CrashHarness.Run(c, $"INSERT INTO {s}.t VALUES(?1,1,?2)", i, CrashHarness.Bytes(i, Size(i, h.PageSize)));
            }
        }

        void Evict()
        {
            CrashHarness.Read(c, $"SELECT sum(length(x)) FROM {s}.r");
        }

        // rewriting a table much larger than the cache dirties every frame, so changed pages have to be written to the file
        void Fill(int round)
        {
            CrashHarness.Run(c, $"UPDATE {s}.r SET x = ?1 || substr(x, 2)", new byte[] { (byte)round });
        }

        CrashHarness.Run(c, $"DELETE FROM {s}.t WHERE id BETWEEN 3 AND 10");
        Evict();
        Insert(40, 8);
        Fill(1);
        CrashHarness.Run(c, $"DELETE FROM {s}.t WHERE id BETWEEN 12 AND 16");
        Evict();
        CrashHarness.Run(c, $"UPDATE {s}.t SET g = 2, b = ?1 WHERE id IN (20, 21)", CrashHarness.Bytes(7, h.PageSize * 2));
        CrashHarness.Run(c, "SAVEPOINT s");
        CrashHarness.Run(c, $"DELETE FROM {s}.t WHERE id BETWEEN 22 AND 26");
        Evict();
        Insert(60, 5);
        CrashHarness.Run(c, "ROLLBACK TO s");
        Insert(70, 4);
        CrashHarness.Run(c, "RELEASE s");
        if (incremental)
        {
            CrashHarness.Run(c, $"DELETE FROM {s}.t WHERE id BETWEEN 40 AND 45");
            CrashHarness.Run(c, $"PRAGMA {s}.incremental_vacuum");
        }

        Evict();
        Insert(80, 6);
        Fill(2);
        CrashHarness.Run(c, $"DELETE FROM {s}.t WHERE id BETWEEN 40 AND 50");
        Evict();
        Insert(90, 6);
        Fill(3);
    }

    private static void Sweep(CrashHarness h, bool rollback)
    {
        MemoryVfs start = h.Create(c =>
        {
            Setup(h, c, "main");
            if (h.Attached)
            {
                Setup(h, c, "b");
            }
        });
        h.Sweep(start, c =>
        {
            CrashHarness.Run(c, "BEGIN");
            Change(h, c, "main", h.AutoVacuum == 2);
            if (h.Attached)
            {
                Change(h, c, "b", h.AutoVacuum == 2);
            }

        }, finish: c => CrashHarness.Run(c, rollback ? "ROLLBACK" : "COMMIT"));
    }

    [Theory]
    [InlineData(JournalMode.Delete, SynchronousMode.Full)]
    [InlineData(JournalMode.Delete, SynchronousMode.Normal)]
    [InlineData(JournalMode.Truncate, SynchronousMode.Full)]
    [InlineData(JournalMode.Truncate, SynchronousMode.Normal)]
    [InlineData(JournalMode.Persist, SynchronousMode.Full)]
    [InlineData(JournalMode.Persist, SynchronousMode.Normal)]
    [InlineData(JournalMode.Wal, SynchronousMode.Full)]
    [InlineData(JournalMode.Wal, SynchronousMode.Normal)]
    public void CrashDuringASpillingTransaction(JournalMode journal, SynchronousMode sync) =>
        Sweep(new CrashHarness { Journal = journal, Sync = sync }, rollback: false);

    [Theory]
    [InlineData(JournalMode.Delete)]
    [InlineData(JournalMode.Persist)]
    public void CrashDuringARollbackOfASpillingTransaction(JournalMode journal) =>
        Sweep(new CrashHarness { Journal = journal }, rollback: true);

    [Theory]
    [InlineData(512)]
    [InlineData(65536)]
    public void CrashDuringASpillingTransactionAtOtherPageSizes(int pageSize) =>
        Sweep(new CrashHarness { PageSize = pageSize }, rollback: false);

    [Theory]
    [InlineData(1, JournalMode.Delete)]
    [InlineData(1, JournalMode.Persist)]
    [InlineData(2, JournalMode.Delete)]
    [InlineData(2, JournalMode.Truncate)]
    public void CrashDuringASpillingTransactionWithAutoVacuum(int autoVacuum, JournalMode journal) =>
        Sweep(new CrashHarness { AutoVacuum = autoVacuum, Journal = journal }, rollback: false);

    [Theory]
    [InlineData(JournalMode.Delete, SynchronousMode.Full)]
    [InlineData(JournalMode.Persist, SynchronousMode.Normal)]
    public void CrashDuringASpillingTransactionOnAnEncryptedDatabase(JournalMode journal, SynchronousMode sync) =>
        Sweep(new CrashHarness { Encrypted = true, Journal = journal, Sync = sync }, rollback: false);

    [Theory]
    [InlineData(JournalMode.Delete, SynchronousMode.Full)]
    [InlineData(JournalMode.Truncate, SynchronousMode.Full)]
    [InlineData(JournalMode.Persist, SynchronousMode.Normal)]
    public void CrashDuringASpillingTransactionAcrossAttachedFiles(JournalMode journal, SynchronousMode sync) =>
        Sweep(new CrashHarness { Attached = true, Journal = journal, Sync = sync }, rollback: false);

    [Theory]
    [InlineData(0, JournalMode.Delete)]
    [InlineData(1, JournalMode.Delete)]
    [InlineData(0, JournalMode.Persist)]
    public void CrashDuringVacuum(int autoVacuum, JournalMode journal)
    {
        var h = new CrashHarness { AutoVacuum = autoVacuum, Journal = journal };
        MemoryVfs start = h.Create(c =>
        {
            Setup(h, c, "main");
            CrashHarness.Run(c, "DELETE FROM t WHERE id % 2 = 0");
        });
        h.Sweep(start, c => CrashHarness.Run(c, "VACUUM"));
    }

    [Theory]
    [InlineData(JournalMode.Delete)]
    [InlineData(JournalMode.Persist)]
    public void CrashDuringARekey(JournalMode journal)
    {
        var h = new CrashHarness { Encrypted = true, Journal = journal };
        MemoryVfs start = h.Create(c => Setup(h, c, "main"));
        h.Sweep(start, c => CrashHarness.Run(c, $"PRAGMA rekey = \"x'{Convert.ToHexString(CrashHarness.Key(2))}'\""), keyAfter: 2);
    }

    [Theory]
    [InlineData(JournalMode.Delete)]
    [InlineData(JournalMode.Truncate)]
    public void CrashDuringABackupIntoAFile(JournalMode journal)
    {
        var h = new CrashHarness { Journal = journal };
        MemoryVfs start = h.Create(c => Setup(h, c, "main"));
        MemoryVfs other = h.Create(c =>
        {
            CrashHarness.Run(c, "CREATE TABLE u(a, b)");
            for (int i = 1; i <= 20; i++)
            {
                CrashHarness.Run(c, "INSERT INTO u VALUES(?1,?2)", i, CrashHarness.Bytes(i, 3000 + (i * 100)));
            }
        });
        h.Sweep(start, c =>
        {
            using Database source = Database.Open(CrashHarness.Main, h.Options(other));
            using Connection from = source.Connect();
            using Backup backup = Backup.Create(c, "main", from, "main");
            while (backup.Step(5) == BackupStatus.More)
            {
            }
        });
    }
}
