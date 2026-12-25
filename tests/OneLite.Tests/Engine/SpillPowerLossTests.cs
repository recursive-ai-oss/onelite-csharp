using System.Collections.Generic;
using RecursiveAI.OneLite.Storage.Pager;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// The ways a transaction that outgrew the cache can end, stopped after its storage calls at the other synchronous levels: with unsynced
/// writes dropped, reordered and torn at NORMAL and EXTRA (FULL is in the sibling tests), and by the death of the process alone at OFF.
/// </summary>
public sealed class SpillPowerLossTests
{
    public static IEnumerable<object[]> SampledCases() => CrashHarness.Sample(Cases(), 7);

    public static IEnumerable<object[]> Cases()
    {
        foreach (string shape in new[] { "attached", "vacuum-nested", "vacuum-full", "rollback", "rollback-to", "failed-statement" })
        {
            foreach (JournalMode journal in new[] { JournalMode.Delete, JournalMode.Truncate, JournalMode.Persist })
            {
                foreach (SynchronousMode sync in new[] { SynchronousMode.Off, SynchronousMode.Normal, SynchronousMode.Full, SynchronousMode.Extra })
                {
                    // attached and vacuum shapes at FULL are in the sibling tests; at OFF the reference uses no super-journal, so files are not atomic together
                    if ((sync == SynchronousMode.Full && (shape == "attached" || shape.StartsWith("vacuum", StringComparison.Ordinal)))
                        || (sync == SynchronousMode.Off && shape == "attached"))
                    {
                        continue;
                    }

                    yield return [shape, journal, sync];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(SampledCases))]
    public void TheFilesHoldTheStateBeforeOrAfter(string shape, JournalMode journal, SynchronousMode sync)
    {
        bool attached = shape == "attached";
        var h = new CrashHarness
        {
            Attached = attached,
            AutoVacuum = shape == "vacuum-nested" ? 2 : shape == "vacuum-full" ? 1 : 0,
            Journal = journal,
            Sync = sync,
            PageSize = 1024,
            Stride = 11,
            Spills = attached ? [CrashHarness.Main, CrashHarness.Other] : [CrashHarness.Main],
        };
        h.Sweep(SpillShapes.Start(h), c =>
        {
            CrashHarness.Run(c, "BEGIN");
            switch (shape)
            {
                case "attached":
                    SpillShapes.Change(h, c, "main");
                    SpillShapes.Change(h, c, "b");
                    break;
                case "vacuum-nested":
                    SpillShapes.Vacuum(h, c, "nested");
                    break;
                case "vacuum-full":
                    SpillShapes.Vacuum(h, c, "plain");
                    break;
                case "rollback-to":
                    CrashHarness.Run(c, "UPDATE t SET g = 3 WHERE id < 3");
                    CrashHarness.Run(c, "SAVEPOINT s");
                    SpillShapes.Change(h, c, "main");
                    CrashHarness.Run(c, "ROLLBACK TO s");
                    CrashHarness.Run(c, "DELETE FROM t WHERE id > 20");
                    break;
                case "failed-statement":
                    CrashHarness.Run(c, "DELETE FROM t WHERE id < 12");
                    SpillShapes.Dirty(c, "main", 9);
                    Assert.Throws<OneLiteException>(() => CrashHarness.Run(c, "UPDATE r SET x = x'01' || substr(x, 2), n = CASE WHEN id = 40 THEN 5000 ELSE 1 END"));
                    Assert.False(c.AutoCommit);
                    break;
                default:
                    SpillShapes.Change(h, c, "main");
                    break;
            }
        }, finish: c => CrashHarness.Run(c, shape == "rollback" ? "ROLLBACK" : "COMMIT"));
    }
}
