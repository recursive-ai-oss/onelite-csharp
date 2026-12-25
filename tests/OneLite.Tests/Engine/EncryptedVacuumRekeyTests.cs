using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// An encrypted auto-vacuum database, stopped while a transaction that cuts the file short commits, recovered and then given a new key.
/// Free pages that were cut off are not journaled, so recovery brings their places back as zeros, which no key can authenticate. The rekey
/// leaves those as they are.
/// </summary>
public sealed class EncryptedVacuumRekeyTests
{
    [Theory]
    [InlineData(1, JournalMode.Delete)]
    [InlineData(1, JournalMode.Truncate)]
    [InlineData(1, JournalMode.Persist)]
    [InlineData(2, JournalMode.Delete)]
    [InlineData(2, JournalMode.Truncate)]
    [InlineData(2, JournalMode.Persist)]
    public void ARecoveredDatabaseTakesANewKey(int autoVacuum, JournalMode journal)
    {
        var h = new CrashHarness { AutoVacuum = autoVacuum, Journal = journal, Encrypted = true, PageSize = 1024 };
        MemoryVfs start = SpillShapes.Start(h);
        if (autoVacuum == 2)
        {
            // pages that are free leaves before the transaction begins have no journal record
            using Database d = Database.Open(CrashHarness.Main, h.Options(start));
            using Connection c = h.Connect(d);
            CrashHarness.Run(c, "DELETE FROM r WHERE id > 12");
            Assert.NotEqual("0", CrashHarness.Read(c, "PRAGMA freelist_count"));
        }

        CrashHarness.State before = h.Capture(start);
        MemoryVfs disk = CrashHarness.Clone(start);
        var fault = new FaultVfs(disk, new FaultOptions { SectorSize = 512 });
        using (Database d = Database.Open(CrashHarness.Main, h.Options(fault)))
        using (Connection c = h.Connect(d))
        {
            CrashHarness.Run(c, "BEGIN");
            SpillShapes.Dirty(c, "main", 1);
            CrashHarness.Run(c, "DELETE FROM r WHERE id BETWEEN 3 AND 8");
            CrashHarness.Run(c, "DELETE FROM t WHERE id > 5");
            if (autoVacuum == 2)
            {
                CrashHarness.Run(c, "PRAGMA incremental_vacuum");
            }

            Assert.Contains(fault.Ops, o => o.Kind == FaultOpKind.Write && o.Path == CrashHarness.Main);
            CrashHarness.Run(c, "COMMIT");
        }

        CrashHarness.State after = h.Capture(disk);
        int failed = 0, tried = 0;
        string first = string.Empty;
        for (long k = 0; k <= fault.OpCount; k++)
        {
            foreach (CrashPolicy policy in new[] { CrashPolicy.KeepAll, CrashPolicy.DropUnsynced })
            {
                MemoryVfs m = fault.CrashImage(k, policy).ToMemoryVfs();
                string what = $"crash after {k} of {fault.OpCount} calls, {policy.Mode}";
                CrashHarness.State got = h.Check(() => m, before, after, what);
                tried++;
                try
                {
                    using (Database d = Database.Open(CrashHarness.Main, h.Options(m)))
                    using (Connection c = d.Connect())
                    {
                        CrashHarness.Run(c, $"PRAGMA rekey = \"x'{Convert.ToHexString(CrashHarness.Key(2))}'\"");
                    }

                    Assert.Equal(got.Rows, h.Rows(m, 2));
                }
                catch (OneLiteException e)
                {
                    failed++;

                    // the rows must still all be there under the old key
                    Assert.Equal(got.Rows, h.Rows(m, 1));
                    if (first.Length == 0)
                    {
                        first = $"{what}: {e.Message} ({e.Detail})";
                    }
                }
            }
        }

        Assert.True(failed == 0, $"rekey failed on {failed} of {tried} recovered files, every row still readable under the old key; first: {first}");
    }
}
