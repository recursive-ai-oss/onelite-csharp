using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RecursiveAI.OneLite.Storage.Crypto;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// Random writes with a very small page cache while <c>cache_size</c> and <c>shrink_memory</c> take pages away, checked against a plain
/// model. Seeds are fixed. Set <c>ONELITE_STRESS_SEEDS</c> to run that many seeds per case instead.
/// </summary>
public sealed class CacheStressTests
{
    private static readonly string RawKey = "x'" + string.Concat(Enumerable.Repeat("5a", 32)) + "'";

    private static int Seeds => int.TryParse(Environment.GetEnvironmentVariable("ONELITE_STRESS_SEEDS"), out int n) && n > 0 ? n : 2;

    private static void Run(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        while (s.Step())
        {
        }
    }

    private static string Read(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        var rows = new List<string>();
        while (s.Step())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, s.ColumnCount).Select(i => s.GetString(i))));
        }

        return string.Join(';', rows);
    }

    private const string All = "select k, length(v) from t order by k";

    private static string Text(SortedDictionary<long, int> model)
        => string.Join(';', model.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Key}|{p.Value}")));

    [Theory]
    [InlineData("delete", 0, false, false, 0)]
    [InlineData("delete", 1, false, false, 0)]
    [InlineData("delete", 2, false, false, 3)]
    [InlineData("delete", 0, true, false, 0)]
    [InlineData("truncate", 0, false, false, 0)]
    [InlineData("persist", 0, false, false, 3)]
    [InlineData("memory", 1, false, false, 0)]
    [InlineData("wal", 0, false, false, 0)]
    [InlineData("wal", 1, false, false, 3)]
    [InlineData("wal", 0, true, false, 0)]
    [InlineData("wal", 0, false, true, 0)]
    [InlineData("wal", 0, false, true, 3)]
    public void TheDatabaseMatchesAModel(string journal, int autoVacuum, bool encrypted, bool concurrent, int yieldEvery)
    {
        for (int seed = 0; seed < Seeds; seed++)
        {
            One(journal, autoVacuum, encrypted, concurrent, yieldEvery, seed);
        }
    }

    // Deleting a long overflow chain reads more pages than the cache holds; the freelist pages reserved for the frees must survive that.
    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void DeletingLongValuesWithATinyCacheWorks(string journal)
    {
        for (int cache = 1; cache <= 12; cache++)
        {
            var o = new DatabaseOptions { Vfs = new MemoryVfs(), CacheSize = cache, PageSize = 1024 };
            using Database d = Database.Open("d.db", o);
            using Connection c = d.Connect();
            Run(c, "pragma journal_mode=" + journal);
            Run(c, "create table t(k integer primary key, v blob)");
            for (int k = 1; k <= 30; k++)
            {
                Run(c, $"insert into t values({k}, zeroblob({(k % 3 == 0 ? 40000 : 300)}))");
            }

            for (int k = 1; k <= 30; k += 2)
            {
                Run(c, $"delete from t where k = {k}");
            }

            Run(c, "begin");
            Run(c, "delete from t where k <= 20");
            Run(c, "update t set v = zeroblob(10)");
            Run(c, "commit");
            Assert.Equal("ok", Read(c, "pragma integrity_check"));
            Assert.Equal("5|50", Read(c, "select count(*), sum(length(v)) from t"));
            Run(c, "drop table t");
            Assert.Equal("ok", Read(c, "pragma integrity_check"));
        }
    }

    private static void One(string journal, int autoVacuum, bool encrypted, bool concurrent, int yieldEvery, int seed)
    {
        var rng = new System.Random(seed);
        var options = new DatabaseOptions
        {
            Vfs = new MemoryVfs(),
            CacheSize = 10,
            PageSize = 1024,
            YieldEvery = yieldEvery,
            ConcurrentWrites = concurrent,
            Key = encrypted ? CipherKey.Parse(RawKey) : null,
        };
        using Database d = Database.Open("r.db", options);
        using Connection c = d.Connect();
        using Connection other = d.Connect();
        Run(c, "pragma auto_vacuum=" + autoVacuum);
        Run(c, "pragma journal_mode=" + journal);
        Run(c, "create table t(k integer primary key, v blob, w text)");
        Run(c, "create index tw on t(w)");

        var model = new SortedDictionary<long, int>();
        var marks = new Stack<SortedDictionary<long, int>>();
        SortedDictionary<long, int>? before = null;
        Statement? reader = null; // a statement of the writing connection that stays on a row while the rest runs
        string? snapshot = null; // what the second connection saw when its read transaction began
        var log = new List<string>();
        for (int step = 0; step < 300; step++)
        {
            long k = rng.Next(60);
            string sql = "";
            try
            {
                switch (rng.Next(18))
                {
                    case 0 or 1 or 2:
                        int n = rng.Next(12) == 0 ? 40000 : rng.Next(3000);
                        sql = $"insert or replace into t values({k}, zeroblob({n}), 'w{n}')";
                        Run(c, sql);
                        model[k] = n;
                        break;
                    case 3:
                        long hi = k + rng.Next(20);
                        sql = $"delete from t where k between {k} and {hi}";
                        Run(c, sql);
                        foreach (long key in model.Keys.Where(x => x >= k && x <= hi).ToArray())
                        {
                            model.Remove(key);
                        }

                        break;
                    case 4 when before is null:
                        Run(c, sql = concurrent && rng.Next(2) == 0 ? "begin concurrent" : "begin");
                        before = new(model);
                        break;
                    case 5 when before is not null:
                        Run(c, sql = "commit");
                        before = null;
                        marks.Clear();
                        break;
                    case 6 when before is not null:
                        reader?.Dispose();
                        reader = null;
                        Run(c, sql = "rollback");
                        model = before;
                        before = null;
                        marks.Clear();
                        break;
                    case 7 when before is not null:
                        Run(c, sql = "savepoint s");
                        marks.Push(new(model));
                        break;
                    case 8 when marks.Count > 0:
                        reader?.Dispose();
                        reader = null;
                        Run(c, sql = "rollback to s");
                        model = new(marks.Peek());
                        break;
                    case 9 when marks.Count > 0:
                        Run(c, sql = "release s");
                        marks.Pop();
                        break;
                    case 10:
                        Run(c, sql = "pragma shrink_memory");
                        break;
                    case 11:
                        Run(c, sql = "pragma cache_size=" + rng.Next(1, 40));
                        break;
                    case 12:
                        sql = "scan with shrink";
                        using (Statement s = c.Prepare(All))
                        {
                            var seen = new SortedDictionary<long, int>();
                            while (s.Step())
                            {
                                seen[s.GetInt64(0)] = (int)s.GetInt64(1);
                                Run(c, "pragma shrink_memory");
                            }

                            Assert.Equal(Text(model), Text(seen));
                        }

                        break;
                    case 13:
                        sql = "open or close a reading statement";
                        if (reader is null)
                        {
                            reader = c.Prepare("select k, v from t order by w");
                            if (!reader.Step())
                            {
                                reader.Dispose();
                                reader = null;
                            }
                        }
                        else
                        {
                            while (reader.Step())
                            {
                            }

                            reader.Dispose();
                            reader = null;
                        }

                        break;
                    case 14 when journal == "wal":
                        sql = "second connection";
                        if (snapshot is null)
                        {
                            Run(other, "begin");
                            snapshot = Read(other, All);
                        }
                        else
                        {
                            Assert.Equal(snapshot, Read(other, All));
                            Run(other, "commit");
                            snapshot = null;
                        }

                        break;
                    case 15 when journal != "wal" && before is null && reader is null:
                        sql = "second connection";
                        Assert.Equal(Text(model), Read(other, All));
                        break;
                    default:
                        sql = "check";
                        Assert.Equal(Text(model), Read(c, All));
                        break;
                }
            }
            catch (OneLiteException e) when (concurrent && (e.Code & 0xFF) == ResultCode.Busy && before is not null)
            {
                // The second connection's reads or a stale snapshot can refuse a concurrent commit; the work is then given up.
                reader?.Dispose();
                reader = null;
                if (!c.AutoCommit)
                {
                    Run(c, "rollback");
                }

                model = before;
                before = null;
                marks.Clear();
            }
            catch (Exception e)
            {
                Assert.Fail($"seed {seed} step {step} '{sql}': {(e as OneLiteException)?.Detail} {e}\nbefore it: {string.Join(" / ", log.TakeLast(15))}");
            }

            log.Add(sql);
        }

        reader?.Dispose();
        if (snapshot is not null)
        {
            Run(other, "commit");
        }

        if (before is not null)
        {
            Run(c, "commit");
        }

        Assert.Equal("ok", Read(c, "pragma integrity_check"));
        Assert.Equal(Text(model), Read(c, All));
        Assert.Equal(Text(model), Read(other, All));
    }
}
