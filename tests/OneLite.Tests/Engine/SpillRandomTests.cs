using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// Seeded random transactions larger than the cache. Every transaction is also stopped at random storage calls and recovered, and its rows are
/// compared with the last committed state. Set ONELITE_SPILL_SOAK to a number of seconds to run new seeds for that long
/// (ONELITE_SPILL_CACHE picks one cache size, ONELITE_SPILL_SEED the first seed).
/// </summary>
public sealed class SpillRandomTests
{
    private readonly ITestOutputHelper _out;

    public SpillRandomTests(ITestOutputHelper output) => _out = output;

    [Theory]
    [InlineData(10, JournalMode.Delete, 1)]
    [InlineData(10, JournalMode.Persist, 2)]
    [InlineData(25, JournalMode.Delete, 3)]
    [InlineData(25, JournalMode.Truncate, 4)]
    [InlineData(50, JournalMode.Delete, 5)]
    [InlineData(100, JournalMode.Delete, 6)]
    [InlineData(-64, JournalMode.Delete, 7)]
    [InlineData(10, JournalMode.Wal, 8)]
    public void RandomTransactionsSurviveBeingStopped(int cache, JournalMode journal, int seed) => Run(cache, journal, seed);

    [Fact]
    public void LongRandomRun()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("ONELITE_SPILL_SOAK"), CultureInfo.InvariantCulture, out int seconds))
        {
            Assert.Skip("set ONELITE_SPILL_SOAK to a number of seconds");
        }

        int[] caches = int.TryParse(Environment.GetEnvironmentVariable("ONELITE_SPILL_CACHE"), CultureInfo.InvariantCulture, out int only) ? [only] : [10, 25, 50, 100, -2000];
        int seed = int.TryParse(Environment.GetEnvironmentVariable("ONELITE_SPILL_SEED"), CultureInfo.InvariantCulture, out int first) ? first : 1000;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int runs = 0, images = 0;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            var r = new Random(seed);
            int cache = caches[seed % caches.Length];
            JournalMode journal = new[] { JournalMode.Delete, JournalMode.Delete, JournalMode.Truncate, JournalMode.Persist, JournalMode.Wal }[r.Next(5)];
            images += Run(cache, journal, seed);
            runs++;
            seed++;
        }

        _out.WriteLine($"{runs} runs, {images} recovered images, last seed {seed - 1}");
        Console.WriteLine($"spill soak: {runs} runs, {images} recovered images, last seed {seed - 1}, caches {string.Join(",", caches)}");
    }

    private static int Run(int cache, JournalMode journal, int seed)
    {
        var r = new Random(seed);
        var h = new CrashHarness
        {
            PageSize = cache is >= 0 and <= 25 && r.Next(3) == 0 ? 512 : 4096,
            CacheSize = cache,
            Journal = journal,
            Sync = r.Next(3) == 0 ? SynchronousMode.Normal : SynchronousMode.Full,
            AutoVacuum = r.Next(4) == 0 ? 1 + r.Next(2) : 0,
            Encrypted = r.Next(8) == 0,
        };
        bool large = cache is < 0 and < -500;
        int rows = large ? 300 : 40;
        int maxBlob = large ? 12000 : h.PageSize * 3;
        long next = 1;
        MemoryVfs vfs = h.Create(c =>
        {
            CrashHarness.Run(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, g INT, b BLOB)");
            CrashHarness.Run(c, "BEGIN");
            for (; next <= rows; next++)
            {
                CrashHarness.Run(c, "INSERT INTO t VALUES(?1,0,?2)", next, CrashHarness.Bytes((int)next, r.Next(maxBlob)));
            }

            CrashHarness.Run(c, "COMMIT");
        });

        int images = 0;
        for (int t = 0; t < 3; t++)
        {
            string what = string.Create(CultureInfo.InvariantCulture, $"seed {seed} cache {cache} {journal} {h.Sync} page {h.PageSize} autovacuum {h.AutoVacuum} encrypted {h.Encrypted} transaction {t}");
            try
            {
                CrashHarness.State before = h.Capture(vfs);
                MemoryVfs disk = CrashHarness.Clone(vfs);
                var fault = new FaultVfs(disk, new FaultOptions { SectorSize = 512 });
                bool rollback = r.Next(3) == 0;
                using (Database d = Database.Open(CrashHarness.Main, h.Options(fault)))
                using (Connection c = h.Connect(d))
                {
                    CrashHarness.Run(c, "BEGIN");
                    Operations(c, r, ref next, rows, maxBlob);
                    CrashHarness.Run(c, rollback ? "ROLLBACK" : "COMMIT");
                }

                CrashHarness.State after = h.Capture(disk);
                for (int i = 0; i < 24; i++)
                {
                    long k = r.NextInt64(fault.OpCount + 1);
                    CrashPolicy policy = h.Policies((ulong)(seed + i)).ElementAt(r.Next(4));
                    h.Check(fault.CrashImage(k, policy).ToMemoryVfs, before, after, $"{what}, stopped after {k} of {fault.OpCount} calls, policy {policy.Mode}");
                    images++;
                }

                vfs = disk;
            }
            catch (OneLiteException e)
            {
                Assert.Fail($"{what}: {e.Message} {e.Detail}");
            }
        }

        return images;
    }

    private static void Operations(Connection c, Random r, ref long next, int rows, int maxBlob)
    {
        bool savepoint = false;
        int ops = r.Next(3, 12);
        for (int o = 0; o < ops; o++)
        {
            long a = r.NextInt64(1, next);
            long z = a + r.Next(1, (int)Math.Max(2, next / 3));
            switch (r.Next(7))
            {
                case 0 or 1:
                    CrashHarness.Run(c, "DELETE FROM t WHERE id BETWEEN ?1 AND ?2", a, z);
                    break;
                case 2:
                    CrashHarness.Read(c, $"SELECT sum(length(b)) FROM t WHERE id BETWEEN {a} AND {z}");
                    break;
                case 3:
                    for (int i = r.Next(1, Math.Max(2, rows / 3)); i > 0; i--, next++)
                    {
                        CrashHarness.Run(c, "INSERT INTO t VALUES(?1,1,?2)", next, CrashHarness.Bytes((int)next, r.Next(maxBlob)));
                    }

                    break;
                case 4:
                    CrashHarness.Run(c, "UPDATE t SET g = g + 1, b = ?3 WHERE id BETWEEN ?1 AND ?2", a, a + r.Next(1, 12), CrashHarness.Bytes(o, r.Next(maxBlob)));
                    break;
                case 5:
                    if (savepoint)
                    {
                        CrashHarness.Run(c, r.Next(2) == 0 ? "ROLLBACK TO s" : "RELEASE s");
                        CrashHarness.Run(c, "SAVEPOINT s");
                    }
                    else
                    {
                        CrashHarness.Run(c, "SAVEPOINT s");
                        savepoint = true;
                    }

                    break;
                default:
                    CrashHarness.Run(c, "REPLACE INTO t VALUES(?1,3,?2)", a, CrashHarness.Bytes(o + 1, r.Next(maxBlob)));
                    break;
            }
        }
    }
}
