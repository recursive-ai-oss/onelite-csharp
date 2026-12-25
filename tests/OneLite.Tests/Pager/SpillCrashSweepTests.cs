using System.Collections.Generic;
using System.Linq;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;
using RecursiveAI.OneLite.Tests.Engine;
using PagerClass = RecursiveAI.OneLite.Storage.Pager.Pager;

namespace RecursiveAI.OneLite.Tests.Pager;

/// <summary>
/// Seeded transactions many times larger than a cache of five pages, which free pages, push them out, take them again and use savepoints.
/// Each is stopped after every write, sync and truncate, under several kinds of loss, and recovered: the file must be byte for byte the one
/// before the transaction or the one after it (free-list leaf pages aside, whose content means nothing).
/// </summary>
public sealed class SpillCrashSweepTests
{
    [Theory]
    [InlineData(JournalMode.Delete, SynchronousMode.Full, 512, false, false)]
    [InlineData(JournalMode.Delete, SynchronousMode.Normal, 512, false, false)]
    [InlineData(JournalMode.Truncate, SynchronousMode.Full, 512, false, false)]
    [InlineData(JournalMode.Truncate, SynchronousMode.Normal, 512, false, false)]
    [InlineData(JournalMode.Persist, SynchronousMode.Full, 512, false, false)]
    [InlineData(JournalMode.Persist, SynchronousMode.Normal, 512, false, false)]
    [InlineData(JournalMode.Delete, SynchronousMode.Full, 512, false, true)]
    [InlineData(JournalMode.Persist, SynchronousMode.Normal, 512, false, true)]
    [InlineData(JournalMode.Delete, SynchronousMode.Full, 4096, false, false)]
    [InlineData(JournalMode.Delete, SynchronousMode.Full, 65536, false, false)]
    [InlineData(JournalMode.Delete, SynchronousMode.Full, 4096, true, false)]
    [InlineData(JournalMode.Persist, SynchronousMode.Normal, 4096, true, false)]
    [InlineData(JournalMode.Truncate, SynchronousMode.Full, 4096, true, true)]
    public void CrashAtEveryCallLeavesTheStateBeforeOrAfter(JournalMode journal, SynchronousMode sync, int pageSize, bool encrypted, bool rollback)
    {
        var h = new CrashHarness { Journal = journal, Sync = sync, PageSize = pageSize, CacheSize = 5, Encrypted = encrypted };
        for (int seed = pageSize == 65536 ? 2 : 1; seed <= (pageSize == 65536 ? 2 : 3); seed++)
        {
            Sweep(h, seed, rollback);
        }
    }

    private static void Sweep(CrashHarness h, int seed, bool rollback)
    {
        var start = new MemoryVfs();
        var live = new List<uint>();
        using (PagerClass p = PagerClass.Open(start, Kit.Db, h.PagerOptions(1)))
        {
            p.BeginReadSync();
            p.BeginWriteSync();
            PageFrame one = p.GetSync(1);
            p.MakeWritableSync(one);
            Kit.Fill(one, 0);
            p.Release(one);
            for (int i = 2; i <= 40; i++)
            {
                PageFrame f = p.AllocateSync();
                Kit.Fill(f, 0);
                live.Add(f.PageNumber);
                p.Release(f);
            }

            foreach (uint n in new uint[] { 5, 9, 17, 23 })
            {
                p.FreeSync(n);
                live.Remove(n);
            }

            p.CommitSync();
            p.EndReadSync();
        }

        (byte[] Bytes, HashSet<uint> Leaves) State(IVfs vfs)
        {
            HashSet<uint> leaves = h.FreeLeaves(vfs, Kit.Db, 1);
            return (h.Masked(vfs, Kit.Db, leaves, 1), leaves);
        }

        var before = State(start);
        var disk = new MemoryVfs();
        disk.Import(Kit.Db, Kit.ReadFile(start, Kit.Db));
        var fault = new FaultVfs(disk, new FaultOptions { SectorSize = 512 });
        using (PagerClass p = PagerClass.Open(fault, Kit.Db, h.PagerOptions(1)))
        {
            p.BeginReadSync();
            p.BeginWriteSync();
            try
            {
                Work(p, new Random(seed), live);
            }
            catch (OneLiteException e)
            {
                Assert.Fail($"seed {seed}: {e.Message} | {e.Detail}");
            }

            Assert.Contains(fault.Ops, o => o.Kind == FaultOpKind.Write && o.Path == Kit.Db);
            if (rollback)
            {
                p.RollbackSync();
            }
            else
            {
                p.CommitSync();
            }

            p.EndReadSync();
        }

        var after = State(disk);
        if (rollback)
        {
            Assert.True(after.Bytes.AsSpan().SequenceEqual(before.Bytes), $"seed {seed}: ROLLBACK did not restore the file: {Kit.Describe(after.Bytes, before.Bytes)}");
        }

        long points = fault.OpCount;
        for (long k = 0; k <= points; k++)
        {
            foreach (CrashPolicy policy in h.Policies((ulong)k + 1))
            {
                MemoryVfs m = fault.CrashImage(k, policy).ToMemoryVfs();
                using (PagerClass q = PagerClass.Open(m, Kit.Db, h.PagerOptions(1)))
                {
                    q.BeginReadSync();
                    q.EndReadSync();
                }

                byte[] oldSide = h.Masked(m, Kit.Db, before.Leaves, 1);
                bool ok = oldSide.AsSpan().SequenceEqual(before.Bytes) || h.Masked(m, Kit.Db, after.Leaves, 1).AsSpan().SequenceEqual(after.Bytes);
                Assert.True(ok, $"seed {seed}, crash after {k} of {points} calls, {policy.Mode}/reorder {policy.Reorder}/tear {policy.TearSectors}: neither the file before nor after ({Kit.Describe(oldSide, before.Bytes)})");
            }
        }
    }

    private static void Work(PagerClass p, Random r, List<uint> live)
    {
        var saved = new List<uint>();
        int level = 0;
        for (int op = 0; op < 70; op++)
        {
            switch (r.Next(12))
            {
                case 0 or 1 or 2 when live.Count > 12:
                    int at = r.Next(live.Count);
                    p.FreeSync(live[at]);
                    live.RemoveAt(at);
                    break;
                case 3 or 4:
                    for (int i = 0; i < 6; i++)
                    {
                        p.Release(p.GetSync(live[r.Next(live.Count)]));
                    }

                    break;
                case 5 or 6 or 7:
                    PageFrame f = p.AllocateSync();
                    Kit.Fill(f, op + 1);
                    live.Add(f.PageNumber);
                    p.Release(f);
                    break;
                case 10 when level == 0:
                    saved = [.. live];
                    level = p.OpenSavepoint();
                    break;
                case 11 when level != 0:
                    if (r.Next(2) == 0)
                    {
                        p.RollbackSavepointSync(level);
                        live.Clear();
                        live.AddRange(saved);
                    }

                    p.ReleaseSavepoint(level);
                    level = 0;
                    break;
                default:
                    Kit.Rewrite(p, [live[r.Next(live.Count)]], op + 1);
                    break;
            }
        }

        if (level != 0)
        {
            p.ReleaseSavepoint(level);
        }
    }
}
