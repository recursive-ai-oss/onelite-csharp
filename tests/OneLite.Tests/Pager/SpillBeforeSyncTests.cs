using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;
using PagerClass = RecursiveAI.OneLite.Storage.Pager.Pager;

namespace RecursiveAI.OneLite.Tests.Pager;

/// <summary>
/// atomiccommit §3.7: no page the database had when the transaction began is overwritten before its original content is durable in the
/// journal, including a page that was freed, pushed out of the cache and then reused.
/// </summary>
public sealed class SpillBeforeSyncTests
{
    // Frees two pages (the first becomes the trunk, the second a leaf that is journaled but stays clean), evicts the leaf by reading others,
    // takes it again and dirties enough pages to spill it.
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

    private static void AssertKilledNowRecovers(MemoryVfs vfs, byte[] before)
    {
        var killed = new MemoryVfs();
        killed.Import(Kit.Db, Kit.ReadFile(vfs, Kit.Db));
        if (Kit.Exists(vfs, Kit.Db + "-journal"))
        {
            killed.Import(Kit.Db + "-journal", Kit.ReadFile(vfs, Kit.Db + "-journal"));
        }

        using (PagerClass next = PagerClass.Open(killed, Kit.Db, Kit.Opts()))
        {
            next.BeginReadSync();
            next.EndReadSync();
        }

        byte[] after = Kit.ReadFile(killed, Kit.Db);
        Assert.True(before.AsSpan().SequenceEqual(after), Kit.Describe(before, after));
    }

    [Theory]
    [InlineData(false, JournalMode.Delete, SynchronousMode.Full)]
    [InlineData(true, JournalMode.Delete, SynchronousMode.Full)]
    [InlineData(false, JournalMode.Persist, SynchronousMode.Full)]
    [InlineData(true, JournalMode.Truncate, SynchronousMode.Normal)]
    [InlineData(true, JournalMode.Delete, SynchronousMode.Off)]
    [InlineData(false, JournalMode.Persist, SynchronousMode.Off)]
    public void AProcessKilledAfterSpillingAReusedPageRecoversIt(bool earlierSync, JournalMode journal, SynchronousMode sync)
    {
        MemoryVfs vfs = Kit.Prepare(60);
        byte[] before = Kit.ReadFile(vfs, Kit.Db);
        using PagerClass p = PagerClass.Open(vfs, Kit.Db, Kit.Opts(cache: 5, jm: journal, sm: sync));
        p.BeginReadSync();
        p.BeginWriteSync();
        ReuseAFreedPageAndSpill(p, earlierSync);
        AssertKilledNowRecovers(vfs, before);
        foreach (uint n in Kit.Range(30, 20))
        {
            Kit.Rewrite(p, [n], 3);
            AssertKilledNowRecovers(vfs, before);
        }

        p.RollbackSync();
        p.EndReadSync();
        byte[] after = Kit.ReadFile(vfs, Kit.Db);
        Assert.True(before.AsSpan().SequenceEqual(after), Kit.Describe(before, after));
    }

    // Nothing that existed is changed, so nothing would be journaled; the journal must still be there and durable before the file grows.
    [Theory]
    [InlineData(JournalMode.Delete)]
    [InlineData(JournalMode.Persist)]
    [InlineData(JournalMode.Truncate)]
    public void ATransactionThatOnlyAppendedAndSpilledCanBeUndone(JournalMode journal)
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
        AssertKilledNowRecovers(vfs, before);
        p.RollbackSync();
        p.EndReadSync();
        byte[] after = Kit.ReadFile(vfs, Kit.Db);
        Assert.True(before.AsSpan().SequenceEqual(after), Kit.Describe(before, after));
    }
}
