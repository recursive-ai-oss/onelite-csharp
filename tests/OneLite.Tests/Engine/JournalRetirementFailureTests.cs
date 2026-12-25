using System.Collections.Generic;
using System.Linq;
using System.Text;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// A call on the journal fails while COMMIT or ROLLBACK ends a transaction, the retirement of a TRUNCATE or PERSIST journal included. The file
/// then holds the state before or after, the next transaction works, and a crash at any later call leaves one of the two states around it.
/// </summary>
public sealed class JournalRetirementFailureTests
{
    public static IEnumerable<object[]> SampledCases() => CrashHarness.Sample(Cases(), 5);

    public static IEnumerable<object[]> Cases()
    {
        foreach (JournalMode journal in new[] { JournalMode.Delete, JournalMode.Truncate, JournalMode.Persist })
        {
            foreach (SynchronousMode sync in new[] { SynchronousMode.Normal, SynchronousMode.Full, SynchronousMode.Extra })
            {
                foreach (string end in new[] { "COMMIT", "ROLLBACK" })
                {
                    yield return [journal, sync, end];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(SampledCases))]
    public void TheFileStaysSoundWhenACallOnTheJournalFails(JournalMode journal, SynchronousMode sync, string end)
    {
        var h = new CrashHarness { Journal = journal, Sync = sync, PageSize = 1024, Stride = 11 };
        MemoryVfs start = SpillShapes.Start(h);
        CrashHarness.State before = h.Capture(start);
        var report = new StringBuilder();
        foreach (FaultCall call in new[] { FaultCall.Sync, FaultCall.Truncate, FaultCall.Write })
        {
            for (int nth = 1; ; nth++)
            {
                if (!One(h, start, before, end, call, nth, report))
                {
                    break;
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ONELITE_CRASH_LOG") is { Length: > 0 } log)
        {
            lock (Cases())
            {
                System.IO.File.AppendAllText($"{log}-{journal}-{sync}-{end}", report.ToString());
            }
        }
    }

    private static bool One(CrashHarness h, MemoryVfs start, CrashHarness.State before, string end, FaultCall call, int nth, StringBuilder report)
    {
        MemoryVfs disk = CrashHarness.Clone(start);
        var fault = new FaultVfs(disk, new FaultOptions { SectorSize = 512 });
        var hook = new HookVfs(fault);
        string what = $"{h.Journal} {h.Sync} {end}, {call} #{nth}";
        string said = "ok";
        int seen = 0;
        long failedAt = -1, mid, done;
        CrashHarness.State first;
        using (Database d = Database.Open(CrashHarness.Main, h.Options(hook)))
        using (Connection c = h.Connect(d))
        {
            CrashHarness.Run(c, "BEGIN");
            SpillShapes.Change(h, c, "main");
            Assert.Contains(fault.Ops, o => o.Kind == FaultOpKind.Write && o.Path == CrashHarness.Main);
            hook.Before = k =>
            {
                if (k == call && ++seen == nth)
                {
                    failedAt = fault.OpCount;
                    throw new VfsException(call == FaultCall.Sync ? VfsCodes.IoErrFsync : call == FaultCall.Write ? VfsCodes.IoErrWrite : VfsCodes.IoErrTruncate, "injected");
                }
            };
            try
            {
                CrashHarness.Run(c, end);
            }
            catch (OneLiteException e)
            {
                said = $"{e.Message} ({e.ExtendedCode})";
            }

            hook.Before = null;
            if (failedAt < 0)
            {
                return false;
            }

            report.Append(what).Append(": says ").Append(said).Append(c.AutoCommit ? ", transaction over" : ", transaction open");
            if (!c.AutoCommit)
            {
                try
                {
                    CrashHarness.Run(c, "ROLLBACK");
                    report.Append(", ROLLBACK ok");
                }
                catch (OneLiteException e)
                {
                    report.Append(", ROLLBACK says ").Append(e.Message);
                }
            }

            mid = fault.OpCount;
            first = h.Capture(disk);
            report.Append(", then the file holds the state ").Append(first.Rows == before.Rows ? "before" : "after");
            if (end == "ROLLBACK" || first.Rows == before.Rows)
            {
                Assert.True(first.Rows == before.Rows, what + ": a rolled back transaction is in the file");
            }

            if (said == "ok" && end == "COMMIT")
            {
                Assert.True(first.Rows != before.Rows, what + ": COMMIT succeeded and the file holds the old rows");
                string lost = h.Rows(fault.CrashImage(mid, CrashPolicy.DropUnsynced).ToMemoryVfs(), 1);
                report.Append(", after a power cut ").Append(lost == first.Rows ? "the commit holds" : "THE OLD STATE is back");
            }

            // the same connection goes on
            CrashHarness.Run(c, "BEGIN");
            CrashHarness.Run(c, "UPDATE r SET x = x'7f' || substr(x, 2)");
            CrashHarness.Run(c, "DELETE FROM t WHERE id < 9");
            CrashHarness.Run(c, "COMMIT");
            done = fault.OpCount;
        }

        CrashHarness.State second = h.Capture(disk);
        report.AppendLine();
        string where = $"{report.ToString().TrimEnd().Split('\n')[^1]}; failed at call {failedAt}, end of that transaction {mid}, of the next {done}: "
            + string.Join(", ", fault.Ops.Skip((int)Math.Max(0, failedAt - 6)).Take(14).Select(o => o.ToString()));
        try
        {
            h.CheckAll(fault, before, first.Rows == before.Rows ? Other(h, start, end) ?? before : first, long.MaxValue, 0, mid);
            h.CheckAll(fault, first, second, done, mid);
        }
        catch (Exception e)
        {
            Assert.Fail(where + " ==> " + e.Message);
        }

        return true;
    }

    // A COMMIT that reported an error may leave a crash image of the committed state even though the live file is back to the old one.
    private static CrashHarness.State? Other(CrashHarness h, MemoryVfs start, string end)
    {
        if (end != "COMMIT")
        {
            return null;
        }

        MemoryVfs disk = CrashHarness.Clone(start);
        using (Database d = Database.Open(CrashHarness.Main, h.Options(disk)))
        using (Connection c = h.Connect(d))
        {
            CrashHarness.Run(c, "BEGIN");
            SpillShapes.Change(h, c, "main");
            CrashHarness.Run(c, "COMMIT");
        }

        return h.Capture(disk);
    }
}
