using System.Collections.Generic;
using RecursiveAI.OneLite.Storage.Pager;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// One transaction over two and three files that outgrows the cache, stopped after its storage calls under several kinds of loss: every file
/// holds the state before it, or every file holds the state after it.
/// </summary>
public sealed class SpillAttachedTests
{
    public enum Finish
    {
        Commit,
        Rollback,
        RefusedThenCommit,
        RefusedThenRollback,
    }

    public static IEnumerable<object[]> SampledCases() => CrashHarness.Sample(Cases(), 5);

    public static IEnumerable<object[]> Cases()
    {
        foreach ((JournalMode main, JournalMode other) in new[] { (JournalMode.Delete, JournalMode.Delete), (JournalMode.Persist, JournalMode.Persist), (JournalMode.Delete, JournalMode.Persist), (JournalMode.Persist, JournalMode.Delete) })
        {
            foreach (bool three in new[] { false, true })
            {
                foreach (Finish finish in Enum.GetValues<Finish>())
                {
                    yield return [main, other, three, finish];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(SampledCases))]
    public void EveryFileHoldsTheStateBeforeOrAfter(JournalMode main, JournalMode other, bool three, Finish finish)
    {
        bool refused = finish is Finish.RefusedThenCommit or Finish.RefusedThenRollback;
        var h = new CrashHarness { Attached = true, ThreeFiles = three, Journal = main, OtherJournal = other, PageSize = 1024, Stride = 9 };
        string[] names = h.Names;

        // A reader can only be let in on a file the transaction has not had to write yet, so that file gets one small change.
        h = new CrashHarness { Attached = true, ThreeFiles = three, Journal = main, OtherJournal = other, PageSize = 1024, Stride = 9, Spills = refused ? names[..^1] : names };
        string[] schemas = three ? ["main", "b", "c"] : ["main", "b"];
        h.Sweep(SpillShapes.Start(h), c =>
        {
            CrashHarness.Run(c, "BEGIN");
            for (int i = 0; i < schemas.Length; i++)
            {
                if (refused && i == schemas.Length - 1)
                {
                    CrashHarness.Run(c, $"UPDATE {schemas[i]}.t SET g = 5 WHERE id = 1");
                }
                else
                {
                    SpillShapes.Change(h, c, schemas[i]);
                }
            }
        }, finish: c =>
        {
            if (refused)
            {
                using Database other = Database.Open(names[^1], h.Options(h.Live!));
                using Connection reader = other.Connect();
                CrashHarness.Run(reader, "BEGIN");
                CrashHarness.Read(reader, "SELECT count(*) FROM t");
                var e = Assert.Throws<OneLiteException>(() => CrashHarness.Run(c, "COMMIT"));
                Assert.Equal("database is locked", e.Message);
                Assert.False(c.AutoCommit);
                CrashHarness.Run(reader, "ROLLBACK");
            }

            CrashHarness.Run(c, finish is Finish.Commit or Finish.RefusedThenCommit ? "COMMIT" : "ROLLBACK");
        });
    }
}
