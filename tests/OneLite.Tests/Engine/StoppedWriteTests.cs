using System.Collections.Generic;
using System.Linq;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// A statement stopped while it waits for I/O (Abandon, Reset, Dispose), at every request it makes: it has either done nothing or everything, and
/// whatever the transaction keeps survives COMMIT and a crash.
/// </summary>
public sealed class StoppedWriteTests
{
    private const string Db = "a.db";

    private static string Run(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        var rows = new List<string>();
        while (s.Step())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, s.ColumnCount).Select(i => s.GetString(i))));
        }

        return string.Join(';', rows);
    }

    private static DatabaseOptions Options(IVfs vfs) =>
        new() { Vfs = vfs, PageSize = 512, CacheSize = 6, AutoVacuum = true, IncrementalVacuum = true, YieldEvery = 1 };

    private static string State(Connection c) => Run(c,
        "SELECT (SELECT count(*)||','||total(length(v))||','||total(id) FROM t), (SELECT group_concat(name) FROM (SELECT name FROM sqlite_schema ORDER BY name))")
        + "/" + Run(c, "PRAGMA freelist_count") + "/" + Run(c, "PRAGMA page_count");

    public static TheoryData<string, string, string> Cases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (string mode in new[] { "DELETE", "PERSIST", "TRUNCATE", "WAL" })
        {
            foreach (string shape in new[] { "auto", "begin", "savepoint", "commit", "rollback" })
            {
                foreach (string sql in new[]
                {
                    "UPDATE t SET v=x'00'", "DELETE FROM t WHERE id%2=0", "INSERT INTO t(v) SELECT v FROM t", "DROP TABLE u",
                    "CREATE INDEX i ON t(v)", "PRAGMA incremental_vacuum",
                })
                {
                    if (shape is "commit" or "rollback" && !(sql.StartsWith("INSERT") || sql.StartsWith("PRAGMA")))
                    {
                        continue;
                    }

                    data.Add(mode, shape, sql);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void AStoppedStatementIsAllOrNothing(string mode, string shape, string sql)
    {
        var start = new MemoryVfs();
        using (Database d = Database.Open(Db, Options(start)))
        using (Connection c = d.Connect())
        {
            Run(c, "PRAGMA journal_mode=" + mode);
            Run(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v BLOB)");
            Run(c, "CREATE TABLE u(id INTEGER PRIMARY KEY, v BLOB)");
            Run(c, "CREATE TABLE k(id INTEGER PRIMARY KEY, v BLOB)");
            Run(c, "WITH RECURSIVE q(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM q WHERE i<40) INSERT INTO u SELECT i, randomblob(300) FROM q");
            Run(c, "INSERT INTO t SELECT * FROM u");
            Run(c, "DELETE FROM u WHERE id%3<>0");
            Run(c, "DELETE FROM t WHERE id<15");
        }

        int stops = 0;
        for (int at = 1; at < 4000; at++)
        {
            var disk = new MemoryVfs();
            Copy(start, disk, Db);
            Copy(start, disk, Db + "-journal");
            Copy(start, disk, Db + "-wal");
            var fault = new FaultVfs(disk);
            bool stopped = false;
            string stoppedIn = "";
            string before, after, kept;
            using (Database d = Database.Open(Db, Options(fault)))
            using (Connection c = d.Connect())
            {
                Run(c, "PRAGMA journal_mode=" + mode);
                before = State(c);
                if (shape != "auto")
                {
                    Run(c, "BEGIN");
                    Run(c, "INSERT INTO k VALUES(1000, 'earlier')");
                    if (shape == "savepoint")
                    {
                        Run(c, "SAVEPOINT s");
                    }

                    if (shape is "commit" or "rollback")
                    {
                        Run(c, sql);
                    }
                }

                using (Statement s = c.Prepare(shape == "commit" ? "COMMIT" : shape == "rollback" ? "ROLLBACK" : sql))
                {
                    int requests = 0;
                    StepStatus status;
                    while ((status = s.Advance()) is StepStatus.Pending or StepStatus.Row)
                    {
                        if (status == StepStatus.Row)
                        {
                            continue;
                        }

                        if (++requests == at)
                        {
                            stoppedIn = s.PendingIo.Phase + " " + s.PendingIo.Kind;
                            stopped = true;
                            stops++;
                            if (at % 3 == 0)
                            {
                                s.Abandon();
                            }
                            else if (at % 3 == 1)
                            {
                                s.Reset();
                            }

                            break;
                        }

                        c.Pager.ExecuteSync();
                    }

                    Assert.True(stopped || status == StepStatus.Done, $"at {at}: {status} {s.Error?.Message} {s.Error?.Detail}");
                }

                if (!c.AutoCommit)
                {
                    Run(c, "COMMIT");
                }

                Assert.Equal("ok", Run(c, "PRAGMA integrity_check"));
                after = State(c);
                kept = Run(c, "SELECT count(*) FROM k WHERE id=1000");
                // the next transaction works from what is on the disk
                Run(c, "INSERT INTO k VALUES(2000, 'later')");
                Run(c, "DELETE FROM k WHERE id=2000");
                Assert.Equal("ok", Run(c, "PRAGMA integrity_check"));

                // the same text again, on the same connection: nothing of the stopped run may carry over into it
                if (stopped && after == before && shape is not ("commit" or "rollback"))
                {
                    string ic;
                    try
                    {
                        Run(c, sql);
                        ic = Run(c, "PRAGMA integrity_check");
                    }
                    catch (OneLiteException e)
                    {
                        ic = e.Message + " " + e.Detail;
                    }

                    Assert.True(ic == "ok", $"run again after a stop at request {at} ({stoppedIn}): {ic}");
                    string again = State(c);
                    Assert.True(again == Whole(start, mode, sql), $"run again after a stop at request {at}: {again}");
                }
            }

            using (Database d = Database.Open(Db, Options(disk)))
            using (Connection c = d.Connect())
            {
                Assert.Equal("ok", Run(c, "PRAGMA integrity_check"));
                Assert.Equal(kept, Run(c, "SELECT count(*) FROM k WHERE id=1000"));
            }

            // In a transaction a stopped write takes all of it; a commit or rollback that was stopped may have run to its end.
            if (shape is "begin" or "savepoint" && stopped && kept == "0")
            {
                Assert.Equal(before, after);
            }
            else if (shape == "auto" && stopped && after != before)
            {
                string whole = Whole(start, mode, sql);
                Assert.True(after == whole, $"stopped at request {at}: {after}, neither {before} nor {whole}");
            }

            if (!stopped)
            {
                Assert.True(stops > 0, "nothing was ever stopped");
                return;
            }
        }

        Assert.Fail("the statement never ran past its last request");
    }

    private static string Whole(MemoryVfs start, string mode, string sql)
    {
        var disk = new MemoryVfs();
        Copy(start, disk, Db);
        Copy(start, disk, Db + "-journal");
        Copy(start, disk, Db + "-wal");
        using Database d = Database.Open(Db, Options(disk));
        using Connection c = d.Connect();
        Run(c, "PRAGMA journal_mode=" + mode);
        Run(c, sql);
        return State(c);
    }

    private static void Copy(MemoryVfs from, MemoryVfs to, string name)
    {
        if (!from.Access(name, AccessMode.Exists))
        {
            return;
        }

        using IVfsFile source = from.Open(name, VfsOpenOptions.ReadWrite);
        using IVfsFile target = to.Open(name, VfsOpenOptions.ReadWrite | VfsOpenOptions.Create);
        var bytes = new byte[source.FileSize()];
        source.Read(0, bytes);
        target.Write(0, bytes);
    }
}
