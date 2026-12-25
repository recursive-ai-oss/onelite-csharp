using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;
using PagerClass = RecursiveAI.OneLite.Storage.Pager.Pager;

namespace RecursiveAI.OneLite.Tests.Pager;

/// <summary>
/// A spill must not write the database file before the journal that protects it is durable, and a page read again after being evicted still
/// counts as protected only by what is durable.
/// </summary>
public sealed class SpillBeforeSyncTests
{
    // Frees two pages (the first becomes the trunk, the second a leaf that stays clean), evicts the leaf by reading others, takes it again and
    // dirties enough pages to spill it. With earlierSync the journal is already hot when the pages are freed.
    private static void ReuseAFreedPageAndSpill(PagerClass p, bool earlierSync)
    {
        if (earlierSync)
        {
            Kit.Rewrite(p, Kit.Range(40, 15), 1);
        }

        p.FreeSync(10);
        p.FreeSync(20);
        foreach (uint n in Kit.Range(22, 15))
        {
            p.Release(p.GetSync(n));
        }

        PageFrame reused = p.AllocateSync();
        Assert.Equal(20u, reused.PageNumber);
        Kit.Fill(reused, 9);
        p.Release(reused);
        Kit.Rewrite(p, Kit.Range(2, 8), 9);
    }

    [Theory]
    [InlineData(false, JournalMode.Delete)]
    [InlineData(true, JournalMode.Delete)]
    [InlineData(false, JournalMode.Persist)]
    [InlineData(true, JournalMode.Truncate)]
    public void RollbackRestoresAFreedPageThatWasReusedAndSpilled(bool earlierSync, JournalMode journal)
    {
        MemoryVfs vfs = Kit.Prepare(60);
        byte[] before = Kit.ReadFile(vfs, Kit.Db);
        using PagerClass p = PagerClass.Open(vfs, Kit.Db, Kit.Opts(cache: 5, jm: journal));
        p.BeginReadSync();
        p.BeginWriteSync();
        ReuseAFreedPageAndSpill(p, earlierSync);
        p.RollbackSync();
        p.EndReadSync();
        byte[] after = Kit.ReadFile(vfs, Kit.Db);
        Assert.True(before.AsSpan().SequenceEqual(after), Kit.Describe(before, after));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProcessKilledAfterThatSpillRecoversTheFreedPage(bool earlierSync)
    {
        MemoryVfs vfs = Kit.Prepare(60);
        byte[] before = Kit.ReadFile(vfs, Kit.Db);
        using PagerClass p = PagerClass.Open(vfs, Kit.Db, Kit.Opts(cache: 5));
        p.BeginReadSync();
        p.BeginWriteSync();
        ReuseAFreedPageAndSpill(p, earlierSync);

        // the files as a killed process leaves them
        var killed = new MemoryVfs();
        killed.Import(Kit.Db, vfs.Export(Kit.Db)!);
        killed.Import(Kit.Db + "-journal", vfs.Export(Kit.Db + "-journal") ?? []);
        using (PagerClass next = PagerClass.Open(killed, Kit.Db, Kit.Opts()))
        {
            next.BeginReadSync();
            next.EndReadSync();
        }

        byte[] after = Kit.ReadFile(killed, Kit.Db);
        Assert.True(before.AsSpan().SequenceEqual(after), Kit.Describe(before, after));
    }

    [Theory]
    [InlineData(JournalMode.Delete)]
    [InlineData(JournalMode.Persist)]
    [InlineData(JournalMode.Truncate)]
    public void ATransactionThatOnlyAppendedAndSpilledRollsBack(JournalMode journal)
    {
        MemoryVfs vfs = Kit.Prepare(6);
        byte[] before = Kit.ReadFile(vfs, Kit.Db);
        using PagerClass p = PagerClass.Open(vfs, Kit.Db, Kit.Opts(cache: 3, jm: journal));
        p.BeginReadSync();
        p.BeginWriteSync();
        for (int i = 0; i < 20; i++)
        {
            p.Release(p.AllocateSync());
        }

        Assert.True(Kit.ReadFile(vfs, Kit.Db).Length > before.Length, "nothing spilled");
        p.RollbackSync();
        p.EndReadSync();
        byte[] after = Kit.ReadFile(vfs, Kit.Db);
        Assert.True(before.AsSpan().SequenceEqual(after), Kit.Describe(before, after));
    }
}
