using System.Data.Common;
using System.Linq;
using System.Text;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;
using Xunit;

namespace RecursiveAI.OneLite.Data.Tests;

/// <summary>
/// A transaction the database has ended (cancelled write, storage error, <c>OR ROLLBACK</c>, <c>RAISE(ROLLBACK)</c>, a <c>ROLLBACK</c> or <c>COMMIT</c>
/// statement) must not go on statement by statement: each would be saved on its own.
/// </summary>
public sealed partial class EndedTransactionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [OneLiteRow]
    internal sealed partial class Item
    {
        public long Id { get; set; }

        public string K { get; set; } = string.Empty;
    }

    public enum Cause { Cancel, StorageError, OrRollback, Raise, Rollback, Commit, RollbackThenBegin, RollbackThenInsert }

    private static readonly string[] s_scripts =
    [
        "", "", "INSERT OR ROLLBACK INTO t VALUES(1,'dup')", "INSERT INTO g VALUES(1)", "ROLLBACK", "COMMIT",
        "ROLLBACK; BEGIN; INSERT INTO t(k) VALUES('inside')", "ROLLBACK; /* then */ INSERT INTO t(k) VALUES('inside')",
    ];

    private static void FailNextWrite(FaultVfs vfs) =>
        vfs.AddRule(new FaultRule { Call = FaultCall.Write, Nth = vfs.Ops.Count(o => o.Kind == FaultOpKind.Write) + 1, ExtendedCode = VfsCodes.IoErrWrite });

    // Holds the statement at its first page read that is not in the cache, then cancels it there.
    private static async Task CancelAtARead(SlowVfs slow, CancellationTokenSource cts, Func<Task> statement)
    {
        slow.Hold = new TaskCompletionSource();
        Task run = statement();
        await cts.CancelAsync();
        slow.Hold = null;
        await run;
    }

    private static async Task<MemoryVfs> Seeded(JournalMode mode = JournalMode.Wal)
    {
        var mem = new MemoryVfs();
        await using Database db = await Database.OpenAsync("e.db", Options(mem, mode), Ct);
        await db.ExecuteScriptAsync(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, k TEXT); CREATE INDEX tk ON t(k); CREATE TABLE g(x); " +
            "CREATE TRIGGER gr BEFORE INSERT ON g BEGIN SELECT RAISE(ROLLBACK, 'no'); END; " +
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<2000) INSERT INTO t SELECT i, printf('k%0200d', i) FROM n", Ct);
        return mem;
    }

    // JournalMode.Delete leaves the file in the mode it has.
    private static DatabaseOptions Options(IVfs vfs, JournalMode mode = JournalMode.Delete) => new() { Vfs = vfs, JournalMode = mode, CacheSize = 10 };

    /// <summary>Every row, read past the cache and the index.</summary>
    private static async Task<string> Rows(MemoryVfs mem)
    {
        await using Database db = await Database.OpenAsync("e.db", Options(mem), Ct);
        Assert.Equal("ok", await db.ScalarAsync<string>($"PRAGMA integrity_check", Ct));
        return await db.ScalarAsync<string>($"SELECT group_concat(id || ':' || k, ';' ORDER BY id) FROM t NOT INDEXED", Ct) ?? string.Empty;
    }

    // Only COMMIT saves what ran before it; after every other cause nothing of the transaction is left.
    private static string Expected(string before, Cause cause) => cause == Cause.Commit ? before + ";2001:zero" : before;

    private static void Gone(Exception? e)
    {
        var x = Assert.IsType<OneLiteException>(e);
        Assert.Equal(ResultCode.AbortRollback, x.ExtendedCode);
        Assert.Contains("start it again", x.Message, StringComparison.Ordinal);
    }

    private static async Task<Exception?> Catch(Func<Task> run)
    {
        try
        {
            await run();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    public static TheoryData<Cause, bool> AsyncCases()
    {
        var data = new TheoryData<Cause, bool>();
        foreach (Cause c in Enum.GetValues<Cause>())
        {
            data.Add(c, false);
            data.Add(c, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AsyncCases))]
    public async Task WriteAsyncStopsAtTheEndOfItsTransaction(Cause cause, bool swallow)
    {
        // In rollback mode a statement larger than the cache writes before it ends, so a failing write stops it in the middle.
        MemoryVfs mem = await Seeded(cause == Cause.StorageError ? JournalMode.Delete : JournalMode.Wal);
        string before = await Rows(mem);
        var slow = new SlowVfs(mem);
        var fault = new FaultVfs(mem);
        using var cts = new CancellationTokenSource();
        IVfs vfs = cause switch { Cause.Cancel => slow, Cause.StorageError => fault, _ => mem };
        await using Database db = await Database.OpenAsync("e.db", Options(vfs), Ct);
        Exception? first = null;
        Exception? second = null;
        int runs = 0;
        Exception? result = await Catch(() => db.WriteAsync(async tx =>
        {
            runs++;
            await tx.ExecuteAsync($"INSERT INTO t(k) VALUES({"zero"})", Ct);
            first = await Catch(async () =>
            {
                switch (cause)
                {
                    case Cause.Cancel:
                        await CancelAtARead(slow, cts, async () => await tx.ExecuteAsync($"UPDATE t SET k = {"upd"} || id", cts.Token));
                        break;
                    case Cause.StorageError:
                        // The next write of any file fails, while the statement spills its pages.
                        FailNextWrite(fault);

                        await tx.ExecuteAsync($"UPDATE t SET k = {"upd"} || id", Ct);
                        break;
                    default:
                        await tx.ExecuteScriptAsync(s_scripts[(int)cause], Ct);
                        break;
                }
            });
            second = await Catch(async () => await tx.ExecuteAsync($"INSERT INTO t(k) VALUES({"second"})", Ct));
            if (!swallow)
            {
                await tx.ScalarAsync<long>($"SELECT 1", Ct);
            }
        }, Ct));

        // The cause really happened.
        if (cause is not (Cause.Rollback or Cause.Commit))
        {
            Assert.NotNull(first);
        }

        Gone(second);
        Gone(result);
        Assert.Equal(1, runs);
        Assert.Equal(Expected(before, cause), await Rows(mem));
    }

    [Theory]
    [InlineData(Cause.OrRollback)]
    [InlineData(Cause.Raise)]
    [InlineData(Cause.Rollback)]
    [InlineData(Cause.Commit)]
    [InlineData(Cause.RollbackThenBegin)]
    [InlineData(Cause.RollbackThenInsert)]
    public async Task BlockingWriteStopsAtTheEndOfItsTransaction(Cause cause)
    {
        MemoryVfs mem = await Seeded();
        string before = await Rows(mem);
        using (Database db = Database.OpenDefault("e.db", Options(mem)))
        {
            Exception? second = null;
            var result = Record.Exception(() => db.Write(tx =>
            {
                tx.Execute($"INSERT INTO t(k) VALUES({"zero"})");
                _ = Record.Exception(() => tx.ExecuteScript(s_scripts[(int)cause]));
                second = Record.Exception(() => tx.Execute($"INSERT INTO t(k) VALUES({"second"})"));
            }));
            Assert.True(second is not null, "delegate: " + result);
            Gone(second);
            Gone(result);
        }

        Assert.Equal(Expected(before, cause), await Rows(mem));
    }

    [Fact]
    public async Task EveryCallOnAnEndedWriteTransactionThrows()
    {
        MemoryVfs mem = await Seeded();
        string before = await Rows(mem);
        await using (Database db = await Database.OpenAsync("e.db", Options(mem), Ct))
        {
            Exception? result = await Catch(() => db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync($"ROLLBACK", Ct);
                Table<Item> t = tx.Table<Item>();
                var item = new Item { Id = 900, K = "x" };
                Func<Task>[] calls =
                [
                    async () => await tx.QueryAsync<long>($"SELECT 1", Ct), () => { tx.Query<long>($"SELECT 1"); return Task.CompletedTask; },
                    async () => await tx.ExecuteAsync($"DELETE FROM t", Ct), () => { tx.Execute($"DELETE FROM t"); return Task.CompletedTask; },
                    async () => await tx.ScalarAsync<long>($"SELECT 1", Ct), () => { tx.Scalar<long>($"SELECT 1"); return Task.CompletedTask; },
                    async () => await tx.ExecuteScriptAsync("BEGIN; DELETE FROM t", Ct), () => { tx.ExecuteScript("DELETE FROM t"); return Task.CompletedTask; },
                    async () => await t.EnsureCreatedAsync(Ct), () => { t.EnsureCreated(); return Task.CompletedTask; },
                    async () => await t.InsertAsync(item, Ct), () => { t.Insert(item); return Task.CompletedTask; },
                    async () => await t.UpsertAsync(item, Ct), () => { t.Upsert(item); return Task.CompletedTask; },
                    async () => await t.GetAsync(1L, Ct), () => { t.Get(1L); return Task.CompletedTask; },
                    async () => await t.DeleteAsync(1L, Ct), async () => await t.WhereAsync($"id = {1}", Ct), () => { t.Where($"id = {1}"); return Task.CompletedTask; },
                    async () => await tx.SearchAsync<Item>("t", "x", default, ct: Ct), () => { tx.Search<Item>("t", "x", default); return Task.CompletedTask; },
                    async () => await tx.SearchAsync<Item>("t", "x", default, $"id > {0}", ct: Ct),
                ];
                foreach (Func<Task> call in calls)
                {
                    Gone(await Catch(call));
                }
            }, Ct));
            Gone(result);
        }

        Assert.Equal(before, await Rows(mem));
    }

    [Fact]
    public async Task AFailureThatLeavesTheTransactionOpenDoesNotEndIt()
    {
        MemoryVfs mem = await Seeded();
        string before = await Rows(mem);
        await using (Database db = await Database.OpenAsync("e.db", Options(mem), Ct))
        {
            await db.WriteAsync(async tx =>
            {
                Assert.NotNull(await Catch(async () => await tx.ExecuteAsync($"INSERT INTO t VALUES(1, 'dup')", Ct)));
                await tx.ExecuteScriptAsync("SAVEPOINT s; ROLLBACK TO s; RELEASE s; INSERT INTO t(k) VALUES('zero'); -- done", Ct);
            }, Ct);
        }

        Assert.Equal(before + ";2001:zero", await Rows(mem));
    }

    // ------------------------------------------------------------------ ADO.NET

    private const string Over = "This OneLiteTransaction has completed; it is no longer usable.";

    private static async Task<int> Run(OneLiteConnection c, string sql, OneLiteTransaction? tx, bool async, CancellationToken? ct = null)
    {
        using var cmd = new OneLiteCommand(sql, c) { Transaction = tx };
        return async ? await cmd.ExecuteNonQueryAsync(ct ?? Ct) : cmd.ExecuteNonQuery();
    }

    public static TheoryData<Cause, bool> AdoCases()
    {
        var data = new TheoryData<Cause, bool>();
        foreach (Cause c in Enum.GetValues<Cause>())
        {
            data.Add(c, true);
            if (c != Cause.Cancel)
            {
                data.Add(c, false);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AdoCases))]
    public async Task CommandsOfAnEndedAdoTransactionThrow(Cause cause, bool async)
    {
        // In rollback mode a statement larger than the cache writes before it ends, so a failing write stops it in the middle.
        MemoryVfs mem = await Seeded(cause == Cause.StorageError ? JournalMode.Delete : JournalMode.Wal);
        string before = await Rows(mem);
        var slow = new SlowVfs(mem);
        var fault = new FaultVfs(mem);
        using var cts = new CancellationTokenSource();
        string name = "ended-" + Guid.NewGuid().ToString("N");
        OneLiteConnection.RegisterVfs(name, cause switch { Cause.Cancel => slow, Cause.StorageError => fault, _ => mem });
        await using (var c = new OneLiteConnection($"Data Source=e.db;Vfs={name}"))
        {
            await c.OpenAsync(Ct);
            await Run(c, "PRAGMA cache_size=10", null, async);
            OneLiteTransaction tx = c.BeginTransaction();
            await Run(c, "INSERT INTO t(k) VALUES('zero')", tx, async);
            Exception? first = await Catch(async () =>
            {
                if (cause == Cause.Cancel)
                {
                    await CancelAtARead(slow, cts, () => Run(c, "UPDATE t SET k = 'upd' || id", tx, async, cts.Token));
                }
                else if (cause == Cause.StorageError)
                {
                    FailNextWrite(fault);

                    await Run(c, "UPDATE t SET k = 'upd' || id", tx, async);
                }
                else
                {
                    await Run(c, s_scripts[(int)cause], tx, async);
                }
            });
            if (cause is not (Cause.Rollback or Cause.Commit))
            {
                Assert.NotNull(first);
            }

            const string Insert = "INSERT INTO t(k) VALUES('second')";
            Assert.Equal(Over, (await Assert.ThrowsAsync<InvalidOperationException>(() => Run(c, Insert, tx, async))).Message);
            Assert.StartsWith("Execute requires the command to have a transaction object",
                (await Assert.ThrowsAsync<InvalidOperationException>(() => Run(c, Insert, null, async))).Message, StringComparison.Ordinal);
            using (var batch = new OneLiteBatch { Connection = c, Transaction = tx })
            {
                batch.BatchCommands.Add(new OneLiteBatchCommand(Insert));
                Assert.NotNull(await Catch(async () => _ = async ? await batch.ExecuteNonQueryAsync(Ct) : batch.ExecuteNonQuery()));
                Assert.NotNull(await Catch(async () =>
                {
                    using DbDataReader r = async ? await batch.ExecuteReaderAsync(Ct) : batch.ExecuteReader();
                }));
            }

            Assert.Equal(Over, (await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                if (async)
                {
                    await tx.CommitAsync(Ct);
                }
                else
                {
                    tx.Commit();
                }
            })).Message);
            if (async)
            {
                await tx.RollbackAsync(Ct);
                await tx.DisposeAsync();
            }
            else
            {
                tx.Rollback();
                tx.Dispose();
            }

            // The connection is as good as new.
            using OneLiteTransaction next = c.BeginTransaction();
            await Run(c, "UPDATE g SET x = 0", next, async);
            next.Commit();
        }

        Assert.Equal(Expected(before, cause), await Rows(mem));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AnOpenReaderRunsNothingAfterItsTransactionEnded(bool async, bool next)
    {
        MemoryVfs mem = await Seeded();
        string before = await Rows(mem);
        string name = "ended-" + Guid.NewGuid().ToString("N");
        OneLiteConnection.RegisterVfs(name, mem);
        await using (var c = new OneLiteConnection($"Data Source=e.db;Vfs={name}"))
        {
            await c.OpenAsync(Ct);
            using OneLiteTransaction tx = c.BeginTransaction();
            using var cmd = new OneLiteCommand("SELECT 1; INSERT INTO t(k) VALUES('later'); SELECT 2", c) { Transaction = tx };
            using DbDataReader r = cmd.ExecuteReader();
            await Assert.ThrowsAsync<OneLiteDataException>(() => Run(c, "INSERT OR ROLLBACK INTO t VALUES(1,'dup')", tx, async));
            if (next)
            {
                Assert.Equal(Over, (await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = async ? await r.NextResultAsync(Ct) : r.NextResult())).Message);
                Assert.True(r.IsClosed);
            }

            // Closing runs the rest of a command; here it must not, and the failure was already reported.
            if (async)
            {
                await r.DisposeAsync();
            }
            else
            {
                r.Dispose();
            }
        }

        Assert.Equal(before, await Rows(mem));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACommandThatEndsItsTransactionRunsNoFurtherStatement(bool async)
    {
        MemoryVfs mem = await Seeded();
        string before = await Rows(mem);
        string name = "ended-" + Guid.NewGuid().ToString("N");
        OneLiteConnection.RegisterVfs(name, mem);
        await using (var c = new OneLiteConnection($"Data Source=e.db;Vfs={name}"))
        {
            await c.OpenAsync(Ct);
            using (OneLiteTransaction tx = c.BeginTransaction())
            {
                // ExecuteScalar runs the rest of the text while closing its reader.
                using var cmd = new OneLiteCommand("SELECT 1; ROLLBACK; INSERT INTO t(k) VALUES('later')", c) { Transaction = tx };
                await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = async ? await cmd.ExecuteScalarAsync(Ct) : cmd.ExecuteScalar());
            }

            using (OneLiteTransaction tx = c.BeginTransaction())
            {
                await Run(c, "ROLLBACK; -- nothing left to run\n ; /* nor here */", tx, async);
            }

            // Without a transaction object the text is in charge, as with the plain engine.
            await Run(c, "BEGIN; ROLLBACK; INSERT INTO t(k) VALUES('zero')", null, async);
        }

        Assert.Equal(before + ";2001:zero", await Rows(mem));
    }

    [Theory]
    [InlineData("INSERT OR ROLLBACK INTO t VALUES(1)")]
    [InlineData("INSERT INTO g VALUES(1)")]
    [InlineData("ROLLBACK")]
    public void AfterARollbackTheProviderAnswersAsMicrosoftDataSqliteDoes(string cause)
    {
        foreach (string end in new[] { "commit", "rollback", "dispose" })
        {
            Parity.Same(open =>
            {
                using DbConnection c = open(false, "p.db");
                var log = new StringBuilder();
                void Try(Action a)
                {
                    try
                    {
                        a();
                        log.AppendLine("ok");
                    }
                    catch (Exception e)
                    {
                        log.AppendLine(Parity.Describe(e).Replace("SqliteTransaction", "OneLiteTransaction", StringComparison.Ordinal));
                    }
                }

                void X(string sql, DbTransaction? t)
                {
                    using DbCommand k = c.CreateCommand();
                    k.CommandText = sql;
                    k.Transaction = t;
                    k.ExecuteNonQuery();
                }

                X("CREATE TABLE t(a INTEGER PRIMARY KEY); CREATE TABLE g(x); CREATE TRIGGER gr BEFORE INSERT ON g BEGIN SELECT RAISE(ROLLBACK, 'no'); END; INSERT INTO t VALUES(1)", null);
                DbTransaction tx = c.BeginTransaction();
                X("INSERT INTO t VALUES(2)", tx);
                Try(() => X(cause, tx));
                Try(() => X("INSERT INTO t VALUES(3)", tx));
                Try(() => X("INSERT INTO t VALUES(4)", null));
                Try(() =>
                {
                    using DbCommand k = c.CreateCommand();
                    k.CommandText = "SELECT 1";
                    k.ExecuteScalar();
                });
                Try(() => c.BeginTransaction().Dispose());
                Try(end == "commit" ? tx.Commit : end == "rollback" ? tx.Rollback : tx.Dispose);
                if (end == "commit")
                {
                    Try(tx.Rollback); // after a COMMIT that was refused; a second Rollback differs only in the exception of a finished object
                }

                Try(tx.Dispose);
                Try(() => X("INSERT INTO t VALUES(5)", tx));
                Try(() => X("INSERT INTO t VALUES(6)", null));
                using DbCommand q = c.CreateCommand();
                q.CommandText = "SELECT group_concat(a) FROM t";
                log.AppendLine(Parity.Cell(q.ExecuteScalar()));
                return log.ToString();
            }, "completed");
        }
    }
}
