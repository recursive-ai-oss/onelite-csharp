using System.Collections.Generic;
using System.Linq;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>Faults that appeared when a transaction outgrew the page cache, replayed from fixed constructions.</summary>
public sealed class SpillRegressionTests
{
    private static void Run(Connection c, string sql, params object[] args)
    {
        using Statement s = c.Prepare(sql);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is byte[] b)
            {
                s.Bind(i + 1, b);
            }
            else
            {
                s.Bind(i + 1, Convert.ToInt64(args[i], System.Globalization.CultureInfo.InvariantCulture));
            }
        }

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

    // With the default cache: a fresh connection reads just enough one-row pages to fill it, then deletes a row with one overflow page.
    // Reading that page used to push out the page the reservation had just cached, and the delete failed as "malformed".
    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void DeletingARowWithAnOverflowPageWorksWhenTheDefaultCacheIsJustFull(string journal)
    {
        var vfs = new MemoryVfs();
        using (Database d = Database.Open("a.db", new DatabaseOptions { Vfs = vfs }))
        using (Connection c = d.Connect())
        {
            Run(c, "pragma journal_mode=" + journal);
            Run(c, "create table big(k integer primary key, v blob)");
            Run(c, "create table other(x)");
            Run(c, "insert into other select zeroblob(3500) from generate_series(1, 600)");
            Run(c, "insert into big values(1, 'a')");
            Run(c, "insert into big values(2, zeroblob(5000))");
            Run(c, "insert into big values(3, zeroblob(5000))");
        }

        byte[] image = vfs.Export("a.db")!;
        byte[]? log = vfs.Export("a.db-wal");
        for (int pages = 460; pages <= 510; pages++)
        {
            var copy = new MemoryVfs();
            copy.Import("a.db", image);
            if (log is not null)
            {
                copy.Import("a.db-wal", log);
            }

            using Database d = Database.Open("a.db", new DatabaseOptions { Vfs = copy });
            using Connection c = d.Connect();
            Read(c, $"select count(*) from other where rowid <= {pages} and length(x) > 0");
            Run(c, "delete from big where k = 2");
            Assert.Equal("1;3", Read(c, "select k from big order by k"));
        }
    }

    // A run of a random workload (seed and sizes fixed) whose ROLLBACK failed with "bad parameter or other API misuse": the transaction had
    // spilled before its journal was ever synced.
    [Theory]
    [InlineData(10, 1, 100, 6, 23)]
    [InlineData(25, 10, 200, 10, 27)]
    public void ARandomTransactionThatSpillsCommitsAndRollsBack(int cache, int lo, int hi, int seed, int run)
    {
        static byte[] Fill(byte[] b)
        {
            new System.Random(b.Length).NextBytes(b);
            return b;
        }

        var vfs = new MemoryVfs();
        var options = new DatabaseOptions { Vfs = vfs, CacheSize = cache, PageSize = 1024 };
        var r = new System.Random((seed * 100003) + run);
        var model = new Dictionary<long, int>();
        long id = 0;
        Database d = Database.Open("f.db", options);
        Connection c = d.Connect();
        try
        {
            Run(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, n INT, b BLOB)");
            Run(c, "CREATE TABLE u(id INTEGER PRIMARY KEY, b BLOB)");
            int ops = r.Next(6, 16);
            bool tx = false;
            Dictionary<long, int> saved = [];
            for (int o = 0; o < ops; o++)
            {
                if (!tx && r.Next(3) == 0)
                {
                    c.Dispose();
                    d.Dispose();
                    d = Database.Open("f.db", options);
                    c = d.Connect();
                }

                if (!tx && r.Next(3) == 0)
                {
                    Run(c, "BEGIN");
                    tx = true;
                    saved = new(model);
                }

                int kind = r.Next(10);
                if (kind < 4 || model.Count == 0)
                {
                    int n = (r.Next(lo, hi + 1) * 1024) + r.Next(1024);
                    id++;
                    var b = new byte[n];
                    b[n / 2] = (byte)id;
                    Fill(b);
                    model[id] = n;
                    Run(c, "INSERT INTO t VALUES(?1,?2,?3)", id, (long)n, b);
                }
                else if (kind < 7)
                {
                    long k = model.Keys.ElementAt(r.Next(model.Count));
                    model.Remove(k);
                    Run(c, "DELETE FROM t WHERE id=?1", k);
                }
                else if (kind < 8)
                {
                    long k = model.Keys.ElementAt(r.Next(model.Count));
                    int n = r.Next(1, hi + 1) * 1024;
                    model[k] = n;
                    Run(c, "UPDATE t SET n=?2,b=?3 WHERE id=?1", k, (long)n, Fill(new byte[n]));
                }
                else if (kind < 9)
                {
                    Run(c, "DROP TABLE u");
                    Run(c, "CREATE TABLE u(id INTEGER PRIMARY KEY, b BLOB)");
                    Run(c, "INSERT INTO u VALUES(1,?1)", new byte[r.Next(lo, hi + 1) * 1024]);
                }
                else
                {
                    model.Clear();
                    Run(c, "DELETE FROM t WHERE id>0");
                }

                if (tx && r.Next(3) == 0)
                {
                    if (r.Next(4) == 0)
                    {
                        Run(c, "ROLLBACK");
                        model = saved;
                    }
                    else
                    {
                        Run(c, "COMMIT");
                    }

                    tx = false;
                }
            }

            if (tx)
            {
                Run(c, "COMMIT");
            }

            Assert.Equal("ok", Read(c, "PRAGMA integrity_check"));
            using Statement check = c.Prepare("SELECT id, n, b FROM t");
            int rows = 0;
            while (check.Step())
            {
                rows++;
                int n = model[check.GetInt64(0)];
                Assert.Equal(n, check.GetInt64(1));
                Assert.True(check.GetBlob(2).SequenceEqual(Fill(new byte[n])), "row " + check.GetInt64(0));
            }

            Assert.Equal(model.Count, rows);
        }
        finally
        {
            c.Dispose();
            d.Dispose();
        }
    }

    // Deleting a long overflow chain reads more pages than the cache holds; the free-list pages reserved for the frees must survive that.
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
}
