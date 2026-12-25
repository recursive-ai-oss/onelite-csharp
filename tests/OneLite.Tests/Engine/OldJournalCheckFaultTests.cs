using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;
using PagerClass = RecursiveAI.OneLite.Storage.Pager.Pager;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// A transaction that finds a journal file left by an earlier one looks at it (size, last bytes, truncate) before it writes its own. Each of
/// those calls fails, or is cancelled on the async driver, and the work is tried again on the same connection: what is left out then would
/// let recovery read the old journal's content.
/// </summary>
public sealed class OldJournalCheckFaultTests
{
    public enum Old
    {
        /// <summary>What a large committed PERSIST transaction leaves: a zeroed header and old segments after it.</summary>
        Segments,

        /// <summary>A super-journal's name at the very end.</summary>
        SuperName,
    }

    public static IEnumerable<object[]> SampledCases() => CrashHarness.Sample(Cases(), 5);

    public static IEnumerable<object[]> Cases()
    {
        foreach (JournalMode journal in new[] { JournalMode.Delete, JournalMode.Truncate, JournalMode.Persist })
        {
            foreach (Old old in Enum.GetValues<Old>())
            {
                foreach (FaultCall call in new[] { FaultCall.FileSize, FaultCall.Read, FaultCall.Truncate })
                {
                    // only PERSIST reads the old file, and it truncates it at once only when a name is at its end
                    if ((call == FaultCall.Read && journal != JournalMode.Persist)
                        || (call == FaultCall.Truncate && journal == JournalMode.Persist && old == Old.Segments))
                    {
                        continue;
                    }

                    foreach (bool cancel in new[] { false, true })
                    {
                        foreach (bool explicitTransaction in new[] { true, false })
                        {
                            yield return [journal, old, call, cancel, explicitTransaction];
                        }
                    }
                }
            }
        }
    }

    private static void LeaveOldJournal(MemoryVfs start, Old old, int pageSize)
    {
        var persist = new CrashHarness { Journal = JournalMode.Persist, PageSize = pageSize };
        using (Database d = Database.Open(CrashHarness.Main, persist.Options(start)))
        using (Connection c = persist.Connect(d))
        {
            CrashHarness.Run(c, "BEGIN");
            SpillShapes.Change(persist, c, "main");
            CrashHarness.Run(c, "COMMIT");
        }

        if (old == Old.SuperName)
        {
            byte[] name = System.Text.Encoding.UTF8.GetBytes("gone-mj0123456789");
            var journal = new byte[200_000];
            int size = JournalFormat.TrailerSize(name.Length);
            JournalFormat.WriteTrailer(journal.AsSpan(journal.Length - size), (uint)(0x40000000L / pageSize) + 1, name);
            start.Import(CrashHarness.Main + "-journal", journal);
        }
    }

    // Other work than what left the old journal: it frees pages, fills them again and spills.
    private static void Again(Connection c)
    {
        CrashHarness.Run(c, "UPDATE t SET g = 9 WHERE id = 1");
        SpillShapes.Dirty(c, "main", 7);
        CrashHarness.Run(c, "DELETE FROM t WHERE id BETWEEN 1 AND 30");
        for (int i = 200; i < 212; i++)
        {
            CrashHarness.Run(c, $"INSERT INTO t VALUES({i},1,?1)", CrashHarness.Bytes(i, 900));
        }

        SpillShapes.Dirty(c, "main", 8);
    }

    [Theory]
    [MemberData(nameof(SampledCases))]
    public async Task TheCheckIsNotSkippedWhenTheWorkIsTriedAgain(JournalMode journal, Old old, FaultCall call, bool cancel, bool explicitTransaction)
    {
        var h = new CrashHarness { Journal = journal, PageSize = 1024, Stride = 5 };
        MemoryVfs start = SpillShapes.Start(h);
        LeaveOldJournal(start, old, h.PageSize);

        CrashHarness.State before = h.Capture(start);
        MemoryVfs disk = CrashHarness.Clone(start);
        var fault = new FaultVfs(disk, new FaultOptions { SectorSize = 512 });
        var hook = new HookVfs(fault);
        long committed, alone = 0;
        CrashHarness.State? between = null;
        using (Database d = Database.Open(CrashHarness.Main, h.Options(hook)))
        using (Connection c = h.Connect(d))
        {
            if (explicitTransaction)
            {
                CrashHarness.Run(c, "BEGIN IMMEDIATE");
            }

            const string first = "UPDATE t SET g = 9 WHERE id = 1";

            // prepared before the fault is armed: preparing reads the schema on the blocking driver, where there is nothing to cancel
            using Statement prepared = c.Prepare(first);
            using var cts = new CancellationTokenSource();
            int fired = 0;
            hook.Before = k =>
            {
                if (k != call || fired++ != 0)
                {
                    return;
                }

                if (!cancel)
                {
                    throw new VfsException(call == FaultCall.Read ? VfsCodes.IoErrRead : call == FaultCall.Truncate ? VfsCodes.IoErrTruncate : VfsCodes.IoErrFstat, "injected");
                }

                cts.Cancel();
                if (call != FaultCall.Truncate)
                {
                    cts.Token.ThrowIfCancellationRequested();
                }
            };

            Exception? error = null;
            try
            {
                if (cancel)
                {
                    while (await prepared.StepAsync(cts.Token))
                    {
                    }
                }
                else
                {
                    while (prepared.Step())
                    {
                    }
                }
            }
            catch (Exception e) when (e is OneLiteException or OperationCanceledException)
            {
                error = e;
            }

            Assert.True(fired > 0, "the fault was not reached");

            // a truncate is not a point where a statement can be cancelled
            Assert.True(error is not null || (cancel && call == FaultCall.Truncate), "the statement did not fail");
            if (!explicitTransaction && c.AutoCommit)
            {
                // the first statement was a transaction of its own: committed, or rolled back with nothing of it kept (the header's change
                // counter may still have moved)
                alone = fault.OpCount;
                between = h.Capture(disk);
                if (error is not null)
                {
                    Assert.True(between.Rows == before.Rows, "the statement failed and its change is in the file");
                }
            }

            if (c.AutoCommit)
            {
                CrashHarness.Run(c, "BEGIN");
            }

            Again(c);
            CrashHarness.Run(c, "COMMIT");
            committed = fault.OpCount;
        }

        CrashHarness.State after = h.Capture(disk);
        if (between is not null)
        {
            h.CheckAll(fault, before, between, alone, 0, alone);
        }

        h.CheckAll(fault, between ?? before, after, committed, alone);
    }

    // The storage layer's own caller, who calls again after the error without ending the transaction.
    [Theory]
    [InlineData(Old.Segments, FaultCall.FileSize)]
    [InlineData(Old.Segments, FaultCall.Read)]
    [InlineData(Old.SuperName, FaultCall.FileSize)]
    [InlineData(Old.SuperName, FaultCall.Read)]
    [InlineData(Old.SuperName, FaultCall.Truncate)]
    public void ThePagerDoesNotSkipTheCheckWhenACallIsRepeated(Old old, FaultCall call)
    {
        var h = new CrashHarness { Journal = JournalMode.Persist, PageSize = 1024 };
        MemoryVfs start = SpillShapes.Start(h);
        LeaveOldJournal(start, old, h.PageSize);
        byte[] before = Pager.Kit.ReadFile(start, CrashHarness.Main);
        MemoryVfs disk = CrashHarness.Clone(start);
        var fault = new FaultVfs(disk, new FaultOptions { SectorSize = 512 });
        var hook = new HookVfs(fault);
        using (PagerClass p = PagerClass.Open(hook, CrashHarness.Main, h.PagerOptions(1)))
        {
            p.BeginReadSync();
            p.BeginWriteSync();
            int fired = 0;
            hook.Before = k =>
            {
                if (k == call && fired++ == 0)
                {
                    throw new VfsException(VfsCodes.IoErr, "injected");
                }
            };
            PageFrame two = p.GetSync(2);
            Assert.Throws<OneLiteException>(() => p.MakeWritableSync(two));
            p.Release(two);
            var pages = new List<uint>();
            for (uint n = 2; n <= Math.Min(p.PageCount, 40u); n++)
            {
                pages.Add(n);
            }

            Pager.Kit.Rewrite(p, pages, 3);
            p.CommitSync();
            p.EndReadSync();
        }

        byte[] after = Pager.Kit.ReadFile(disk, CrashHarness.Main);
        for (long k = 0; k <= fault.OpCount; k++)
        {
            foreach (CrashPolicy policy in h.Policies((ulong)k + 1))
            {
                MemoryVfs m = fault.CrashImage(k, policy).ToMemoryVfs();
                using (PagerClass q = PagerClass.Open(m, CrashHarness.Main, h.PagerOptions(1)))
                {
                    q.BeginReadSync();
                    q.EndReadSync();
                }

                byte[] got = Pager.Kit.ReadFile(m, CrashHarness.Main);
                Assert.True(got.AsSpan().SequenceEqual(before) || got.AsSpan().SequenceEqual(after),
                    $"crash after {k} of {fault.OpCount} calls, {policy.Mode}: neither the file before nor after ({Pager.Kit.Describe(got, before)})");
            }
        }
    }
}
