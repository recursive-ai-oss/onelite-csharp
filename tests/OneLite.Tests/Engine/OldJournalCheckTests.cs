using System.Collections.Generic;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>A statement stopped while the journal left by an older transaction is being looked at: the next statement looks again.</summary>
public sealed class OldJournalCheckTests
{
    private const string Db = "a.db";
    private const string Rows = "SELECT group_concat(substr(v,1,3)) FROM t";

    private static string Run(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        var rows = new List<string>();
        while (s.Step())
        {
            rows.Add(s.ColumnCount == 0 ? "" : s.GetString(0) ?? "");
        }

        return string.Join(';', rows);
    }

    [Fact]
    public void AStaleSuperJournalNameIsStillRemovedAfterAStoppedStatement()
    {
        bool anyStopped = false;
        for (int at = 1; at <= 40; at++)
        {
            var disk = new MemoryVfs();
            var options = new DatabaseOptions { Vfs = disk, PageSize = 512 };
            using (Database d = Database.Open(Db, options))
            using (Connection c = d.Connect())
            {
                Run(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
                Run(c, "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<60) INSERT INTO t SELECT i, printf('old%0200d', i) FROM n");
                Run(c, "PRAGMA journal_mode=PERSIST");
                Run(c, "UPDATE t SET v='one'||substr(v,4)");
            }

            // the end a failed multi-file commit of an earlier version left: the name of a super-journal that is gone
            using (IVfsFile j = disk.Open(Db + "-journal", VfsOpenOptions.ReadWrite))
            {
                byte[] name = System.Text.Encoding.UTF8.GetBytes("a.db-mj00000001");
                var trailer = new byte[JournalFormat.TrailerSize(name.Length)];
                JournalFormat.WriteTrailer(trailer, 2097153, name);
                j.Write(j.FileSize(), trailer);
            }

            var fault = new FaultVfs(disk);
            using (Database d = Database.Open(Db, new DatabaseOptions { Vfs = fault, PageSize = 512 }))
            using (Connection c = d.Connect())
            {
                Run(c, "PRAGMA journal_mode=PERSIST");
                Run(c, "BEGIN");
                Run(c, "SELECT count(*) FROM t");
                using (Statement s = c.Prepare("UPDATE t SET v='two'||substr(v,4) WHERE id<5"))
                {
                    int requests = 0;
                    while (s.Advance() == StepStatus.Pending)
                    {
                        if (++requests == at)
                        {
                            anyStopped = true;
                            s.Abandon();
                            break;
                        }

                        c.Pager.ExecuteSync();
                    }
                }

                if (!c.AutoCommit)
                {
                    Run(c, "COMMIT");
                }
            }

            var next = new FaultVfs(disk.Export(Db) is { } image ? Restore(image, disk.Export(Db + "-journal")) : disk);
            string before, after;
            using (Database d = Database.Open(Db, new DatabaseOptions { Vfs = next, PageSize = 512 }))
            using (Connection c = d.Connect())
            {
                Run(c, "PRAGMA journal_mode=PERSIST");
                before = Run(c, Rows);
                Run(c, "UPDATE t SET v='six'||substr(v,4) WHERE id<10");
                after = Run(c, Rows);
            }

            for (long k = 0; k <= next.OpCount; k++)
            {
                using Database d = Database.Open(Db, new DatabaseOptions { Vfs = next.CrashImage(k, CrashPolicy.KeepAll).ToMemoryVfs() });
                using Connection c = d.Connect();
                Assert.Equal("ok", Run(c, "PRAGMA integrity_check"));
                string got = Run(c, Rows);
                Assert.True(got == before || got == after, $"stopped at request {at}, killed after {k}: neither before nor after");
            }
        }

        Assert.True(anyStopped);
    }

    private static MemoryVfs Restore(byte[] db, byte[]? journal)
    {
        var vfs = new MemoryVfs();
        vfs.Import(Db, db);
        if (journal is not null)
        {
            vfs.Import(Db + "-journal", journal);
        }

        return vfs;
    }
}
