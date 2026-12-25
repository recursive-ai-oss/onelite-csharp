using System.Collections.Generic;
using System.IO;
using System.Linq;
using RecursiveAI.OneLite.Storage.Crypto;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>A failed or rolled-back first write to a database that had no pages.</summary>
public sealed class NewDatabaseFailureTests
{
    private static void Exec(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        while (s.Step())
        {
        }
    }

    private static long Scalar(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        Assert.True(s.Step());
        return s.GetInt64(0);
    }

    private static int Length(MemoryVfs mem, string path = "n.db") => mem.Export(path)?.Length ?? 0;

    // As in the reference, a COMMIT that fails only while it retires its journal reports the error although the changes are saved; the detail says so.
    private static bool Saved(OneLiteException e) => e.Detail.Contains("the transaction is committed", StringComparison.Ordinal);

    [Theory]
    [InlineData(FaultCall.Write, VfsCodes.IoErr, false)]
    [InlineData(FaultCall.Write, VfsCodes.Full, false)]
    [InlineData(FaultCall.Write, VfsCodes.Full, true)]
    [InlineData(FaultCall.Sync, VfsCodes.IoErr, false)]
    [InlineData(FaultCall.Truncate, VfsCodes.IoErr, false)]
    [InlineData(FaultCall.Open, VfsCodes.IoErr, false)]
    public void AFailedFirstCommitReportsTheErrorAndLeavesAnEmptyFile(FaultCall call, int code, bool persistent)
    {
        foreach ((string journal, int cache) in new[] { ("delete", 2000), ("delete", 10), ("truncate", 2000), ("persist", 2000) })
        {
            if (persistent && journal == "persist")
            {
                continue; // the rollback itself has to write the journal header: see WhenTheRollbackCannotWriteTheNextOpenerFindsTheOldState
            }

            int failures = 0;
            for (int nth = 1; nth < 100; nth++)
            {
                var mem = new MemoryVfs();
                var fault = new FaultVfs(mem);
                using Database d = Database.Open("n.db", new DatabaseOptions { Vfs = fault, CacheSize = cache });
                using Connection c = d.Connect();
                Exec(c, "PRAGMA journal_mode=" + journal);
                var rule = new FaultRule { Call = call, Nth = nth, ExtendedCode = code, Persistent = persistent };
                fault.AddRule(rule);
                try
                {
                    Exec(c, "BEGIN");
                    Exec(c, "CREATE TABLE t(b)");
                    Exec(c, "INSERT INTO t SELECT zeroblob(3000) FROM generate_series(1, 40)");
                    Exec(c, "COMMIT");
                    Assert.Equal(40, Scalar(c, "SELECT count(*) FROM t"));
                    continue;
                }
                catch (OneLiteException e)
                {
                    failures++;
                    Assert.Equal(code, e.Code & 0xFF);
                    if (Saved(e))
                    {
                        Assert.True(c.AutoCommit);
                        Assert.Equal(40, Scalar(c, "SELECT count(*) FROM t"));
                        continue;
                    }
                }

                if (!c.AutoCommit)
                {
                    Exec(c, "ROLLBACK");
                }

                Assert.Equal(0, Length(mem));
                Assert.Equal(0, Scalar(c, "SELECT count(*) FROM sqlite_schema"));
                if (!persistent)
                {
                    Exec(c, "CREATE TABLE u(a)");
                    Assert.Equal(1, Scalar(c, "SELECT count(*) FROM sqlite_schema"));
                }
            }

            Assert.True(failures > 0 || call == FaultCall.Truncate, "no call failed");
        }
    }

    /// <summary>With every write failing, a rollback that must write cannot finish and the connection is unusable. The files must still hold the state before the transaction.</summary>
    [Theory]
    [InlineData("persist", false)]
    [InlineData("persist", true)]
    [InlineData("delete", true)]
    public void WhenTheRollbackCannotWriteTheNextOpenerFindsTheOldState(string journal, bool existing)
    {
        int stuck = 0;
        for (int nth = 1; nth < 40; nth++)
        {
            var mem = new MemoryVfs();
            if (existing)
            {
                using Database d0 = Database.Open("n.db", new DatabaseOptions { Vfs = mem });
                using Connection c0 = d0.Connect();
                Exec(c0, "CREATE TABLE t(b)");
                Exec(c0, "INSERT INTO t SELECT zeroblob(3000) FROM generate_series(1, 5)");
            }

            var fault = new FaultVfs(mem);
            bool failed = false;
            bool saved = false;
            using (Database d = Database.Open("n.db", new DatabaseOptions { Vfs = fault }))
            using (Connection c = d.Connect())
            {
                Exec(c, "PRAGMA journal_mode=" + journal);
                fault.AddRule(new FaultRule { Call = FaultCall.Write, Nth = nth, ExtendedCode = VfsCodes.Full, Persistent = true });
                try
                {
                    Exec(c, "BEGIN");
                    Exec(c, existing ? "UPDATE t SET b = 1" : "CREATE TABLE t(b)");
                    Exec(c, "INSERT INTO t SELECT zeroblob(3000) FROM generate_series(1, 40)");
                    Exec(c, "COMMIT");
                }
                catch (OneLiteException e)
                {
                    failed = true;
                    saved = Saved(e);
                    Assert.Equal(VfsCodes.Full, e.Code & 0xFF);
                }

                try
                {
                    if (failed && !c.AutoCommit)
                    {
                        Exec(c, "ROLLBACK");
                    }
                }
                catch (OneLiteException)
                {
                    stuck++;
                }
            }

            if (!failed)
            {
                continue;
            }

            // the disk works again
            using Database r = Database.Open("n.db", new DatabaseOptions { Vfs = mem });
            using Connection rc = r.Connect();
            Assert.Equal(existing || saved ? 1 : 0, Scalar(rc, "SELECT count(*) FROM sqlite_schema"));
            if (saved)
            {
                Assert.Equal(existing ? 120005 : 120000, Scalar(rc, "SELECT sum(length(b)) FROM t"));
            }
            else if (existing)
            {
                Assert.Equal(15000, Scalar(rc, "SELECT sum(length(b)) FROM t"));
            }

            Exec(rc, "CREATE TABLE u(a)");
            Exec(rc, "INSERT INTO u VALUES(1)");
            Assert.Equal(1, Scalar(rc, "SELECT count(*) FROM u"));
        }

        // a new database has nothing to write back, and a PERSIST journal that cannot be cleared is deleted instead
        Assert.True(stuck > 0 || !existing, "no rollback failed");
    }

    [Theory]
    [InlineData(FaultCall.Write)]
    [InlineData(FaultCall.Sync)]
    public void ABackupIntoANewFileThatFailsLeavesItEmpty(FaultCall call)
    {
        using Database src = Database.Open(":memory:");
        using Connection sc = src.Connect();
        Exec(sc, "CREATE TABLE t(b)");
        Exec(sc, "INSERT INTO t SELECT zeroblob(3000) FROM generate_series(1, 40)");
        int failures = 0;
        for (int nth = 1; nth < 100; nth++)
        {
            var mem = new MemoryVfs();
            var fault = new FaultVfs(mem);
            using Database dst = Database.Open("n.db", new DatabaseOptions { Vfs = fault });
            using Connection dc = dst.Connect();
            fault.AddRule(new FaultRule { Call = call, Nth = nth });
            try
            {
                using Backup b = Backup.Create(dc, "main", sc, "main");
                Assert.Equal(BackupStatus.Done, b.Step(-1));
                continue;
            }
            catch (OneLiteException e)
            {
                failures++;
                Assert.Equal(ResultCode.IoErr, e.Code & 0xFF);
            }

            Assert.Equal(0, Length(mem));
            Assert.Equal(0, Scalar(dc, "SELECT count(*) FROM sqlite_schema"));
        }

        Assert.True(failures > 0, "no call failed");
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("truncate")]
    [InlineData("persist")]
    [InlineData("memory")]
    public void AbandoningABackupThatSpilledIntoANewFileLeavesItEmpty(string journal)
    {
        using Database src = Database.Open(":memory:");
        using Connection sc = src.Connect();
        Exec(sc, "CREATE TABLE t(b)");
        Exec(sc, "INSERT INTO t SELECT zeroblob(3000) FROM generate_series(1, 200)");
        var mem = new MemoryVfs();
        using Database d = Database.Open("n.db", new DatabaseOptions { Vfs = mem, CacheSize = 10 });
        using Connection c = d.Connect();
        Exec(c, "PRAGMA journal_mode=" + journal);
        using (Backup b = Backup.Create(c, "main", sc, "main"))
        {
            Assert.Equal(BackupStatus.More, b.Step(150));
            Assert.True(Length(mem) > 0, "nothing spilled");
        }

        Assert.Equal(0, Length(mem));
        Assert.Equal(0, Scalar(c, "SELECT count(*) FROM sqlite_schema"));
        Exec(c, "CREATE TABLE u(a)");
        Assert.Equal(1, Scalar(c, "SELECT count(*) FROM sqlite_schema"));
    }

    // ---- a file that has content is never cut to nothing ----

    [Theory]
    [InlineData(5)]
    [InlineData(300)]
    [InlineData(9000)]
    public void AFileThatIsNoDatabaseIsLeftAlone(int length)
    {
        var mem = new MemoryVfs();
        byte[] junk = Enumerable.Range(0, length).Select(i => (byte)(i % 251 + 1)).ToArray();
        mem.Import("n.db", junk);
        Assert.Throws<OneLiteException>(() =>
        {
            using Database d = Database.Open("n.db", new DatabaseOptions { Vfs = mem });
            using Connection c = d.Connect();
            Exec(c, "BEGIN EXCLUSIVE");
            Exec(c, "CREATE TABLE t(a)");
            Exec(c, "COMMIT");
        });
        Assert.Equal(junk, mem.Export("n.db"));
    }

    [Fact]
    public void AWrongKeyLeavesTheFileAlone()
    {
        var mem = new MemoryVfs();
        using (Database d = Database.Open("n.db", new DatabaseOptions { Vfs = mem, Key = CipherKey.FromPassphrase("right") }))
        using (Connection c = d.Connect())
        {
            Exec(c, "CREATE TABLE t(a)");
        }

        byte[] before = mem.Export("n.db")!;
        Assert.Throws<OneLiteException>(() =>
        {
            using Database d = Database.Open("n.db", new DatabaseOptions { Vfs = mem, Key = CipherKey.FromPassphrase("wrong") });
            using Connection c = d.Connect();
            Exec(c, "BEGIN EXCLUSIVE");
            Exec(c, "CREATE TABLE u(a)");
        });
        Assert.Equal(before, mem.Export("n.db"));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    [InlineData("memory")]
    public void ADatabaseAnotherConnectionCreatedKeepsItsContent(string journal)
    {
        var mem = new MemoryVfs();
        var fault = new FaultVfs(mem);
        using Database mine = Database.Open("n.db", new DatabaseOptions { Vfs = fault });
        using Connection c = mine.Connect();
        Assert.Equal(0, Scalar(c, "SELECT count(*) FROM sqlite_schema"));
        using Database other = Database.Open("n.db", new DatabaseOptions { Vfs = fault });
        using Connection o = other.Connect();
        Exec(o, "PRAGMA journal_mode=" + journal);
        Exec(o, "CREATE TABLE t(a)");
        Exec(o, "INSERT INTO t VALUES(1)");

        // a rolled-back and then a failed write by the connection that saw the file empty
        Exec(c, "BEGIN EXCLUSIVE");
        Exec(c, "CREATE TABLE u(a)");
        Exec(c, "ROLLBACK");
        fault.AddRule(new FaultRule { Call = FaultCall.Sync, Persistent = true });
        Assert.Throws<OneLiteException>(() => Exec(c, "CREATE TABLE v(a)"));
        Assert.True(Length(mem) > 0);
        Assert.Equal(1, Scalar(o, "SELECT count(*) FROM t"));
    }
}
