using System.Collections.Generic;
using RecursiveAI.OneLite.Storage.Pager;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>Auto-vacuum transactions that outgrow the cache, with <c>incremental_vacuum</c> and savepoints inside, stopped after their storage calls.</summary>
public sealed class SpillAutoVacuumTests
{
    public static IEnumerable<object[]> SampledCases() => CrashHarness.Sample(Cases(), 5);

    public static IEnumerable<object[]> Cases()
    {
        foreach (JournalMode journal in new[] { JournalMode.Delete, JournalMode.Truncate, JournalMode.Persist, JournalMode.Wal })
        {
            foreach (string shape in new[] { "plain", "released", "rolledback", "nested" })
            {
                yield return [2, journal, shape, false];
                yield return [2, journal, shape, true];
            }

            // full auto-vacuum relocates and cuts pages at commit
            yield return [1, journal, "plain", false];
            yield return [1, journal, "rolledback", false];
            yield return [1, journal, "nested", true];
        }
    }

    [Theory]
    [MemberData(nameof(SampledCases))]
    public void TheFileHoldsTheStateBeforeOrAfter(int autoVacuum, JournalMode journal, string shape, bool rollback)
    {
        var h = new CrashHarness
        {
            AutoVacuum = autoVacuum,
            Journal = journal,
            PageSize = 1024,
            Stride = 7,
            Spills = [journal == JournalMode.Wal ? CrashHarness.Main + "-wal" : CrashHarness.Main],
        };
        h.Sweep(SpillShapes.Start(h), c =>
        {
            CrashHarness.Run(c, "BEGIN");
            SpillShapes.Vacuum(h, c, shape);
        }, finish: c => CrashHarness.Run(c, rollback ? "ROLLBACK" : "COMMIT"));
    }
}
