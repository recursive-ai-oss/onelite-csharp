using System.Collections.Generic;
using System.Linq;
using System.Text;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// A journal is retired or reused without a super-journal's name of an older transaction at its end: recovery would take the name for the
/// current one's, find no such file and discard the journal without playing it back.
/// </summary>
public sealed class SuperJournalNameTests
{
    private static string Scalar(Connection c, string sql) => CrashHarness.Read(c, sql);

    private static string All(Connection c, string schema) => Scalar(c, $"SELECT count(*), group_concat(id || ':' || v) FROM (SELECT id, v FROM {schema}.t ORDER BY id)");

    private static DatabaseOptions Options(IVfs vfs) => new() { Vfs = vfs, PageSize = 512 };

    private static void Create(Connection c, string journal)
    {
        Scalar(c, "ATTACH 'b.db' AS b");
        Scalar(c, "PRAGMA main.journal_mode=" + journal);
        Scalar(c, "PRAGMA b.journal_mode=" + journal);
        foreach (string s in new[] { "main", "b" })
        {
            Scalar(c, $"CREATE TABLE {s}.t(id INTEGER PRIMARY KEY, v TEXT)");
            Scalar(c, $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<300) INSERT INTO {s}.t SELECT i, printf('old%0300d', i) FROM n");
        }
    }

    private static (string Main, string Other) Rows(MemoryVfs vfs)
    {
        using Database d = Database.Open("a.db", Options(vfs));
        using Connection c = d.Connect();
        Scalar(c, "ATTACH 'b.db' AS b");
        Assert.Equal("ok", Scalar(c, "PRAGMA main.integrity_check"));
        Assert.Equal("ok", Scalar(c, "PRAGMA b.integrity_check"));
        return (All(c, "main"), All(c, "b"));
    }

    // Stops after every storage call, nothing written being lost; each image holds the rows from before the work or from after it.
    private static void KillEverywhere(MemoryVfs disk, Action<IVfs> work, string what)
    {
        (string, string) before = Rows(CrashHarness.Clone(disk));
        var fault = new FaultVfs(disk);
        work(fault);
        (string, string) after = Rows(CrashHarness.Clone(disk));
        Assert.NotEqual(before, after);
        for (long k = 0; k <= fault.OpCount; k++)
        {
            MemoryVfs image = fault.CrashImage(k, CrashPolicy.KeepAll).ToMemoryVfs();

            // a crash image holds only the files the work opened
            foreach (string name in new[] { "a.db", "b.db" })
            {
                if (!image.Access(name, AccessMode.Exists))
                {
                    image.Import(name, Pager.Kit.ReadFile(disk, name));
                }
            }

            (string, string) got = Rows(image);
            Assert.True(got == before || got == after, $"{what}: killed after call {k} ({(k > 0 ? fault.Ops[(int)k - 1].ToString() : "none")}), neither old nor new rows");
        }
    }

    private static void SmallUpdate(IVfs vfs, string journal)
    {
        using Database d = Database.Open("a.db", Options(vfs));
        using Connection c = d.Connect();
        Scalar(c, "PRAGMA journal_mode=" + journal);
        Scalar(c, "UPDATE t SET v='new'||substr(v,4) WHERE id%10=0 AND id<=150");
    }

    public enum Cause
    {
        Reader,
        KilledInCommit,
    }

    [Theory]
    [InlineData(Cause.Reader, "PERSIST", "PERSIST")]
    [InlineData(Cause.KilledInCommit, "PERSIST", "PERSIST")]
    [InlineData(Cause.KilledInCommit, "PERSIST", "DELETE")]
    [InlineData(Cause.KilledInCommit, "PERSIST", "TRUNCATE")]
    public void AnUnfinishedCommitAcrossFilesLeavesNothingThatFoolsTheNextRecovery(Cause cause, string journal, string later)
    {
        var disk = new MemoryVfs();
        var fault = new FaultVfs(disk);
        using (Database d = Database.Open("a.db", Options(fault)))
        using (Connection c = d.Connect())
        {
            Create(c, journal);
            Scalar(c, "BEGIN");
            Scalar(c, "UPDATE main.t SET v='xxx'||substr(v,4)");
            Scalar(c, "UPDATE b.t SET v='xxx'||substr(v,4)");
            if (cause == Cause.Reader)
            {
                using Database other = Database.Open("b.db", Options(fault));
                using Connection reader = other.Connect();
                Scalar(reader, "BEGIN");
                Scalar(reader, "SELECT count(*) FROM t");
                Assert.Throws<OneLiteException>(() => Scalar(c, "COMMIT"));
                Scalar(c, "ROLLBACK");
                Scalar(reader, "ROLLBACK");
            }
            else
            {
                long start = fault.OpCount;
                Scalar(c, "COMMIT");

                // go back to the moment the attached file was being written, and let the next connection recover
                long at = fault.Ops.Skip((int)start).First(o => o.Kind == FaultOpKind.Write && o.Path == "b.db").Index + 1;
                MemoryVfs killed = fault.CrashImage(at, CrashPolicy.KeepAll).ToMemoryVfs();
                Rows(killed);
                disk = killed;
            }
        }

        KillEverywhere(disk, vfs => SmallUpdate(vfs, later), $"{cause}");
    }

    // Each sync of the COMMIT fails in turn: whatever the error leaves behind, the next transaction must still recover.
    [Theory]
    [InlineData("PERSIST")]
    [InlineData("DELETE")]
    public void AnIoErrorInACommitAcrossFilesLeavesNothingThatFoolsTheNextRecovery(string later)
    {
        int failed = 0;
        for (int nth = 1; nth <= 16; nth++)
        {
            var disk = new MemoryVfs();
            var fault = new FaultVfs(disk);
            bool threw = false;
            using (Database d = Database.Open("a.db", Options(fault)))
            using (Connection c = d.Connect())
            {
                Create(c, "PERSIST");
                Scalar(c, "BEGIN");
                Scalar(c, "UPDATE main.t SET v='xxx'||substr(v,4)");
                Scalar(c, "UPDATE b.t SET v='xxx'||substr(v,4)");
                int syncs = fault.Ops.Count(o => o.Kind == FaultOpKind.Sync);
                fault.AddRule(new FaultRule { Call = FaultCall.Sync, Nth = syncs + nth, ExtendedCode = VfsCodes.IoErr });
                try
                {
                    Scalar(c, "COMMIT");
                }
                catch (Exception failure) when (failure is OneLiteException or VfsException)
                {
                    threw = true;
                    if (!c.AutoCommit)
                    {
                        try
                        {
                            Scalar(c, "ROLLBACK");
                        }
                        catch (OneLiteException e)
                        {
                            Assert.Fail($"sync {nth}: ROLLBACK {e.Message} | {e.Detail} | {string.Join(" / ", fault.Ops.Skip(fault.Ops.Count - 20))}");
                        }
                    }
                }
            }

            failed += threw ? 1 : 0;

            // one transaction over both files: both changed or neither
            (string main, string other) = Rows(CrashHarness.Clone(disk));
            Assert.True(main == other, "sync " + nth + " of the commit failed: one file committed and the other did not");
            try
            {
                KillEverywhere(disk, vfs => SmallUpdate(vfs, later), "sync " + nth + " of the commit failed");
            }
            catch (OneLiteException e)
            {
                string ops = string.Join(" / ", fault.Ops.Skip(fault.Ops.Count - 14));
                Assert.Fail($"sync {nth}: {e.Message} | {e.Detail} | {ops}");
            }
        }

        Assert.True(failed >= 4, $"only {failed} commits failed");
    }

    // Version 1.0.1 left PERSIST journals with a zeroed header and the old name at the end.
    [Theory]
    [InlineData("PERSIST")]
    [InlineData("DELETE")]
    [InlineData("TRUNCATE")]
    public void AJournalAnOlderVersionLeftWithANameAtItsEndIsNotBelieved(string later)
    {
        var disk = new MemoryVfs();
        using (Database d = Database.Open("a.db", Options(disk)))
        using (Connection c = d.Connect())
        {
            Create(c, "DELETE");
        }

        byte[] name = Encoding.UTF8.GetBytes("a.db-mj00000000");
        var old = new byte[60000];
        JournalFormat.WriteTrailer(old.AsSpan(old.Length - JournalFormat.TrailerSize(name.Length)), 0x40000000 / 512 + 1, name);
        disk.Import("a.db-journal", old);
        KillEverywhere(disk, vfs => SmallUpdate(vfs, later), "old journal");
    }

    // A COMMIT that found a reader is tried again: the journals must name the super-journal of the attempt that runs.
    [Theory]
    [InlineData("DELETE")]
    [InlineData("PERSIST")]
    [InlineData("TRUNCATE")]
    public void ARetriedCommitAcrossFilesIsAtomic(string journal)
    {
        var disk = new MemoryVfs();
        using (Database d = Database.Open("a.db", Options(disk)))
        using (Connection c = d.Connect())
        {
            Create(c, journal);
        }

        KillEverywhere(
            disk,
            vfs =>
            {
                using Database d = Database.Open("a.db", Options(vfs));
                using Connection c = d.Connect();
                Scalar(c, "ATTACH 'b.db' AS b");
                Scalar(c, "PRAGMA main.journal_mode=" + journal);
                Scalar(c, "PRAGMA b.journal_mode=" + journal);
                Scalar(c, "BEGIN");
                Scalar(c, "UPDATE main.t SET v='xxx'||substr(v,4)");
                Scalar(c, "UPDATE b.t SET v='xxx'||substr(v,4)");
                using Database other = Database.Open("b.db", Options(vfs));
                using Connection reader = other.Connect();
                Scalar(reader, "BEGIN");
                Scalar(reader, "SELECT count(*) FROM t");
                Assert.Throws<OneLiteException>(() => Scalar(c, "COMMIT"));
                Scalar(reader, "ROLLBACK");
                Scalar(c, "COMMIT");
            },
            "retried commit");
    }
}
