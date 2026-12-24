using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RecursiveAI.OneLite.Storage.Crypto;
using RecursiveAI.OneLite.Tests.Vfs;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>A crash while a database that had no pages is first written must leave it empty or complete.</summary>
public sealed class FirstCommitCrashTests
{
    private static void Exec(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        while (s.Step())
        {
        }
    }

    private static string Recover(MemoryVfs vfs, bool encrypted)
    {
        try
        {
            using Database d = Database.Open("n.db", new DatabaseOptions { Vfs = vfs, Key = encrypted ? CipherKey.FromPassphrase("k") : null });
            using Connection c = d.Connect();
            using (Statement check = c.Prepare("PRAGMA integrity_check"))
            {
                check.Step();
                if (check.GetString(0) != "ok")
                {
                    return "integrity: " + check.GetString(0);
                }
            }

            using Statement s = c.Prepare("SELECT count(*) FROM sqlite_schema");
            s.Step();
            if (s.GetInt64(0) == 0)
            {
                return "empty";
            }

            using Statement n = c.Prepare("SELECT count(*) FROM t");
            n.Step();
            return n.GetInt64(0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (OneLiteException e)
        {
            return e.Message;
        }
    }

    private static readonly CrashPolicy[] Policies = [CrashPolicy.DropUnsynced, CrashPolicy.KeepAll, new CrashPolicy { Seed = 3 }, new CrashPolicy { Seed = 11 }];

    [Theory]
    [InlineData("delete", "full", false, 2000)]
    [InlineData("delete", "full", false, 10)]
    [InlineData("delete", "normal", false, 2000)]
    [InlineData("truncate", "full", false, 2000)]
    [InlineData("persist", "full", false, 2000)]
    [InlineData("delete", "full", true, 2000)]
    public void EveryCrashPointOfTheFirstAndSecondCommitLeavesAWholeState(string journal, string sync, bool encrypted, int cache)
    {
        DatabaseOptions With(IVfs v) => new() { Vfs = v, CacheSize = cache, Key = encrypted ? CipherKey.FromPassphrase("k") : null };
        var fault = new FaultVfs(new MemoryVfs());
        using Database d = Database.Open("n.db", With(fault));
        using Connection c = d.Connect();
        Exec(c, "PRAGMA journal_mode=" + journal);
        Exec(c, "PRAGMA synchronous=" + sync);
        Exec(c, "BEGIN");
        Exec(c, "CREATE TABLE t(b)");
        Exec(c, "INSERT INTO t SELECT zeroblob(3000) FROM generate_series(1, 20)");
        Exec(c, "COMMIT");
        long first = fault.OpCount;
        Exec(c, "INSERT INTO t SELECT zeroblob(3000) FROM generate_series(1, 10)");
        for (long at = 0; at <= fault.OpCount; at++)
        {
            foreach (CrashPolicy policy in Policies)
            {
                string got = Recover(fault.CrashImage(at, policy).ToMemoryVfs(), encrypted);
                // at NORMAL the deletion of a journal is not made durable, so the last commit may be undone whole, as in the reference
                bool ok = at < first ? got is "empty" or "20"
                    : sync == "normal" ? got is "empty" or "20" or "30"
                    : got is "20" or "30";
                Assert.True(ok, $"crash after call {at} of {first}+: {got}");
            }
        }
    }

    [Fact]
    public void TheJournalOfALiveWriterIsLeftAloneAndARecordlessLeftoverIsNotHot()
    {
        var mem = new MemoryVfs();
        mem.Import("n.db-journal", KilledJournal());
        using (Database d = Database.OpenReadOnly("n.db", new DatabaseOptions { Vfs = Empty(mem) }))
        using (Connection c = d.Connect())
        {
            using Statement s = c.Prepare("SELECT count(*) FROM sqlite_schema");
            Assert.True(s.Step());
        }

        // a writer in the middle of its first commit, with pages already in the file
        var live = new MemoryVfs();
        using Database w = Database.Open("n.db", new DatabaseOptions { Vfs = live, CacheSize = 10 });
        using Connection wc = w.Connect();
        Exec(wc, "BEGIN IMMEDIATE");
        Exec(wc, "CREATE TABLE t(b)");
        live.Import("n.db-journal", KilledJournal());
        using Database r = Database.Open("n.db", new DatabaseOptions { Vfs = live });
        using Connection rc = r.Connect();
        using (Statement s = rc.Prepare("SELECT count(*) FROM sqlite_schema"))
        {
            Assert.True(s.Step());
        }

        Assert.NotNull(live.Export("n.db-journal"));
        Exec(wc, "COMMIT");
    }

    private static MemoryVfs Empty(MemoryVfs mem)
    {
        mem.Import("n.db", []);
        return mem;
    }

    // fileformat2 journal header, as a sqlite3 shell killed in its first commit leaves it (observed): magic, no records, a nonce, original size 0,
    // sector size 512, page size 4096.
    private static byte[] KilledJournal()
    {
        byte[] j = new byte[512];
        new byte[] { 0xd9, 0xd5, 0x05, 0xf9, 0x20, 0xa1, 0x63, 0xd7 }.CopyTo(j, 0);
        BinaryPrimitives.WriteUInt32BigEndian(j.AsSpan(12), 0x4694da83);
        BinaryPrimitives.WriteUInt32BigEndian(j.AsSpan(20), 512);
        BinaryPrimitives.WriteUInt32BigEndian(j.AsSpan(24), 4096);
        return j;
    }

    [Fact]
    public void TheJournalAKilledShellLeavesEmptiesTheDatabase()
    {
        var mem = new MemoryVfs();
        mem.Import("n.db", Enumerable.Range(0, 8192).Select(i => (byte)(i % 251)).ToArray());
        mem.Import("n.db-journal", KilledJournal());
        Assert.Equal("empty", Recover(mem, false));
        Assert.Empty(mem.Export("n.db")!);
    }

    // The other direction: the pinned shell opens what we leave when stopped after writing part of the first commit, and finds it empty.
    [Fact]
    public void ANewAttachedFileCommitsWithTheOthersOrNotAtAll()
    {
        var fault = new FaultVfs(new MemoryVfs());
        using Database d = Database.Open("main.db", new DatabaseOptions { Vfs = fault });
        using Connection c = d.Connect();
        Exec(c, "CREATE TABLE m(x)");
        Exec(c, "ATTACH 'n.db' AS n");
        long from = fault.OpCount;
        Exec(c, "BEGIN");
        Exec(c, "INSERT INTO m VALUES(1)");
        Exec(c, "CREATE TABLE n.t(b)");
        Exec(c, "INSERT INTO n.t VALUES(1)");
        Exec(c, "COMMIT");
        for (long at = from; at <= fault.OpCount; at++)
        {
            foreach (CrashPolicy policy in Policies)
            {
                MemoryVfs after = fault.CrashImage(at, policy).ToMemoryVfs();
                long main;
                using (Database md = Database.Open("main.db", new DatabaseOptions { Vfs = after }))
                using (Connection mc = md.Connect())
                using (Statement s = mc.Prepare("SELECT count(*) FROM m"))
                {
                    Assert.True(s.Step());
                    main = s.GetInt64(0);
                }

                string got = Recover(after, false);
                Assert.True(got == (main == 1 ? "1" : "empty"), $"crash after call {at}: main {main}, attached {got}");
            }
        }
    }

    [Fact]
    public void TheShellRecoversOurFirstCommit()
    {
        string shell = SqliteOracle.Require();
        _ = shell;
        var fault = new FaultVfs(new MemoryVfs());
        using (Database d = Database.Open("n.db", new DatabaseOptions { Vfs = fault }))
        using (Connection c = d.Connect())
        {
            Exec(c, "CREATE TABLE t(b)");
        }

        List<FaultOp> ops = [.. fault.Ops];
        long written = ops.First(o => o.Path == "n.db" && o.Kind == FaultOpKind.Write).Index + 1;
        string dir = Directory.CreateTempSubdirectory("onelite-first-").FullName;
        try
        {
            foreach (KeyValuePair<string, byte[]> f in fault.CrashImage(written, CrashPolicy.KeepAll).Files)
            {
                File.WriteAllBytes(Path.Combine(dir, f.Key), f.Value);
            }

            Assert.True(new FileInfo(Path.Combine(dir, "n.db")).Length > 0);
            Assert.True(File.Exists(Path.Combine(dir, "n.db-journal")));
            (int exit, string output) = SqliteOracle.Run(Path.Combine(dir, "n.db"), "PRAGMA integrity_check; SELECT count(*) FROM sqlite_schema;");
            Assert.True(exit == 0, output);
            Assert.Equal("ok\n0", output.Replace("\r", "", StringComparison.Ordinal).Trim());
            Assert.Equal(0, new FileInfo(Path.Combine(dir, "n.db")).Length);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
