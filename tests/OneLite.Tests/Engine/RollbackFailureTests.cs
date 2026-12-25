using System.Collections.Generic;
using System.Linq;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// The storage fails while a spilling transaction is rolled back or committed, on the database or the journal, once or for as long as the
/// statement runs, so that the rollback that follows a failed COMMIT fails too. The connection then goes on: what it writes next must rest on
/// a whole state, never on one half restored, and a crash at any call must leave a whole state.
/// </summary>
public sealed class RollbackFailureTests
{
    public static IEnumerable<object[]> SampledCases() => CrashHarness.Sample(Cases(), 5);

    public static IEnumerable<object[]> Cases()
    {
        foreach (JournalMode journal in new[] { JournalMode.Delete, JournalMode.Truncate, JournalMode.Persist })
        {
            foreach (string end in new[] { "ROLLBACK", "COMMIT" })
            {
                foreach (bool database in new[] { true, false })
                {
                    foreach (bool lasting in new[] { false, true })
                    {
                        yield return [journal, end, database, lasting];
                    }
                }
            }
        }
    }

    private const string Next = "UPDATE r SET n = 7";

    [Theory]
    [MemberData(nameof(SampledCases))]
    public void NothingIsBuiltOnAHalfRestoredFile(JournalMode journal, string end, bool database, bool lasting)
    {
        var h = new CrashHarness { Journal = journal, PageSize = 1024 };
        MemoryVfs start = SpillShapes.Start(h);
        HashSet<string> whole = WholeStates(h, start);
        foreach (FaultCall call in new[] { FaultCall.Read, FaultCall.Write, FaultCall.Sync, FaultCall.Truncate, FaultCall.Delete })
        {
            // the first calls of each kind, then a sample: a playback makes hundreds of alike writes
            for (int nth = 1; ; nth = nth < 4 || CrashHarness.Full ? nth + 1 : nth * 4)
            {
                if (!One(h, start, whole, end, database, lasting, call, nth))
                {
                    break;
                }
            }
        }
    }

    // The next transaction fails to reach the file the same way while it recovers it: the statement after that must try again.
    [Theory]
    [InlineData(JournalMode.Delete)]
    [InlineData(JournalMode.Truncate)]
    [InlineData(JournalMode.Persist)]
    public void ARecoveryThatFailsIsTriedAgain(JournalMode journal)
    {
        var h = new CrashHarness { Journal = journal, PageSize = 1024 };
        MemoryVfs start = SpillShapes.Start(h);
        HashSet<string> whole = WholeStates(h, start);
        foreach (FaultCall call in new[] { FaultCall.Read, FaultCall.Write, FaultCall.Sync, FaultCall.Truncate, FaultCall.Delete })
        {
            foreach (bool database in new[] { true, false })
            {
                MemoryVfs disk = CrashHarness.Clone(start);
                var hook = new HookVfs(disk) { Database = database };
                using (Database d = Database.Open(CrashHarness.Main, h.Options(hook)))
                using (Connection c = h.Connect(d))
                {
                    CrashHarness.Run(c, "BEGIN");
                    SpillShapes.Change(h, c, "main");
                    hook.Database = true;
                    Fail(hook, FaultCall.Write, 3, lasting: true);
                    Attempt(c, "ROLLBACK");
                    hook.Database = database;
                    Fail(hook, call, 1, lasting: true);
                    Attempt(c, "SELECT count(*) FROM r");
                    Attempt(c, Next);
                    hook.Before = null;
                    CrashHarness.Run(c, Next);
                }

                Assert.True(whole.Contains(h.Capture(disk).Rows), $"{call} {database}");
            }
        }
    }

    // journal_mode=MEMORY keeps the originals in the connection only: what a failed rollback leaves must not be read or built on by it.
    [Fact]
    public void WithoutAJournalOnDiskTheDatabaseIsRefusedUntilItIsClosed()
    {
        var h = new CrashHarness { Journal = JournalMode.Memory, PageSize = 1024 };
        MemoryVfs disk = SpillShapes.Start(h);
        var hook = new HookVfs(disk) { Database = true };
        using Database d = Database.Open(CrashHarness.Main, h.Options(hook));
        using Connection c = h.Connect(d);
        CrashHarness.Run(c, "BEGIN");
        SpillShapes.Change(h, c, "main");
        Fail(hook, FaultCall.Write, 3, lasting: false);
        Attempt(c, "ROLLBACK");
        hook.Before = null;
        foreach (string sql in new[] { "SELECT count(*) FROM r", Next, "BEGIN IMMEDIATE", "SELECT count(*) FROM t" })
        {
            Assert.Equal("disk I/O error", Attempt(c, sql));
            if (!c.AutoCommit)
            {
                Attempt(c, "ROLLBACK");
            }
        }
    }

    private static HashSet<string> WholeStates(CrashHarness h, MemoryVfs start)
    {
        var whole = new HashSet<string>();
        foreach (bool changed in new[] { false, true })
        {
            MemoryVfs disk = CrashHarness.Clone(start);
            using (Database d = Database.Open(CrashHarness.Main, h.Options(disk)))
            using (Connection c = h.Connect(d))
            {
                if (changed)
                {
                    CrashHarness.Run(c, "BEGIN");
                    SpillShapes.Change(h, c, "main");
                    CrashHarness.Run(c, "COMMIT");
                }
            }

            whole.Add(h.Capture(disk).Rows);
            using (Database d = Database.Open(CrashHarness.Main, h.Options(disk)))
            using (Connection c = h.Connect(d))
            {
                CrashHarness.Run(c, Next);
            }

            whole.Add(h.Capture(disk).Rows);
        }

        return whole;
    }

    private static void Fail(HookVfs hook, FaultCall call, int nth, bool lasting)
    {
        int seen = 0;
        hook.Before = k =>
        {
            if (k == call && (++seen == nth || (lasting && seen > nth)))
            {
                throw new VfsException(VfsCodes.IoErrWrite, "injected");
            }
        };
    }

    private static string Attempt(Connection c, string sql)
    {
        try
        {
            CrashHarness.Run(c, sql);
            return "ok";
        }
        catch (OneLiteException e)
        {
            // never a complaint about how the engine was called
            Assert.True((e.ExtendedCode & 0xFF) != ResultCode.Misuse, $"{sql}: {e.Message} {e.Detail}");
            return e.Message;
        }
    }

    private static bool One(CrashHarness h, MemoryVfs start, HashSet<string> whole, string end, bool database, bool lasting, FaultCall call, int nth)
    {
        MemoryVfs disk = CrashHarness.Clone(start);
        var fault = new FaultVfs(disk, new FaultOptions { SectorSize = 512 });
        var hook = new HookVfs(fault) { Database = database };
        string what = $"{h.Journal} {end}, {(database ? "database" : "journal")} {call} #{nth}{(lasting ? " and on" : "")}";
        bool fired = false;
        long from;
        using (Database d = Database.Open(CrashHarness.Main, h.Options(hook)))
        using (Connection c = h.Connect(d))
        {
            CrashHarness.Run(c, "BEGIN");
            SpillShapes.Change(h, c, "main");
            from = fault.OpCount;
            int seen = 0;
            hook.Before = k =>
            {
                if (k == call && (++seen == nth || (lasting && seen > nth)))
                {
                    fired = true;
                    throw new VfsException(VfsCodes.IoErrWrite, "injected");
                }
            };
            Attempt(c, end);
            hook.Before = null;
            if (!fired)
            {
                return false;
            }

            if (!c.AutoCommit)
            {
                Attempt(c, "ROLLBACK");
            }

            // the same connection goes on, and the storage works again
            CrashHarness.Run(c, "BEGIN");
            CrashHarness.Run(c, Next);
            CrashHarness.Run(c, "COMMIT");
        }

        Assert.True(whole.Contains(h.Capture(disk).Rows), what + ": the file holds a mix of states");
        long points = fault.OpCount;
        for (long k = from; k <= points; k = CrashHarness.Full || k >= points - 8 ? k + 1 : Math.Min(k + 13, points - 8))
        {
            foreach (CrashPolicy policy in h.Policies((ulong)k + 1))
            {
                string rows;
                try
                {
                    rows = h.Rows(fault.CrashImage(k, policy).ToMemoryVfs(), 1);
                }
                catch (Exception e)
                {
                    throw new InvalidOperationException($"{what}, crash after {k} of {points}: {e.Message}", e);
                }

                Assert.True(whole.Contains(rows), $"{what}, crash after {k} of {points}: a mix of states");
            }
        }

        return true;
    }
}
