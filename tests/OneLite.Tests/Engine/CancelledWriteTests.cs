using System.Threading;
using System.Threading.Tasks;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>A cancelled asynchronous write reports what happened: cancelled means nothing changed, success means committed.</summary>
public sealed class CancelledWriteTests
{
    // Cancels the token on the n-th asynchronous call that was given one that can be cancelled.
    private sealed class Cancel : IDisposable
    {
        public CancellationTokenSource Source = new();
        public int At = -1;
        public int Calls;
        public bool Fired;

        public void Dispose() => Source.Dispose();

        public void Point(CancellationToken ct)
        {
            if (ct.CanBeCanceled && ++Calls == At)
            {
                Fired = true;
                Source.Cancel();
            }

            ct.ThrowIfCancellationRequested();
        }
    }

    private sealed class CancellingVfs(MemoryVfs inner, Cancel cancel) : VfsBase
    {
        public override string Name => "cancelling";

        public override VfsCaps Caps => inner.Caps;

        public override string FullPathname(string path) => inner.FullPathname(path);

        public override IVfsFile Open(string path, VfsOpenOptions flags) => new File_(inner.Open(path, flags), cancel);

        public override bool Access(string path, AccessMode mode) => inner.Access(path, mode);

        public override void Delete(string path, bool syncDirectory) => inner.Delete(path, syncDirectory);
    }

    private sealed class File_(IVfsFile inner, Cancel cancel) : VfsFileBase
    {
        public override VfsCaps Caps => inner.Caps;

        public override int SectorSize => inner.SectorSize;

        public override DeviceCharacteristics Device => inner.Device;

        public override IVfsShm? Shm => inner.Shm;

        public override int Read(long offset, Span<byte> dst) => inner.Read(offset, dst);

        public override void Write(long offset, ReadOnlySpan<byte> src) => inner.Write(offset, src);

        public override void Sync(SyncMode mode) => inner.Sync(mode);

        public override void SyncDirectory() => inner.SyncDirectory();

        public override void Truncate(long size) => inner.Truncate(size);

        public override long FileSize() => inner.FileSize();

        public override bool Lock(LockLevel level) => inner.Lock(level);

        public override void Unlock(LockLevel level) => inner.Unlock(level);

        public override bool CheckReservedLock() => inner.CheckReservedLock();

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> dst, CancellationToken ct = default)
        {
            cancel.Point(ct);
            return inner.ReadAsync(offset, dst, ct);
        }

        public override ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> src, CancellationToken ct = default)
        {
            cancel.Point(ct);
            return inner.WriteAsync(offset, src, ct);
        }

        public override ValueTask<bool> LockAsync(LockLevel level, CancellationToken ct = default)
        {
            cancel.Point(ct);
            return inner.LockAsync(level, ct);
        }

        public override void Dispose() => inner.Dispose();
    }

    private static async Task Run(Connection c, string sql, CancellationToken? token = null)
    {
        CancellationToken ct = token ?? TestContext.Current.CancellationToken;
        await using Statement s = c.Prepare(sql);
        while (await s.StepAsync(ct))
        {
        }
    }

    private static long Number(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        Assert.True(s.Step());
        return s.GetInt64(0);
    }

    [Theory]
    [InlineData("delete", false, false)]
    [InlineData("delete", true, false)]
    [InlineData("delete", true, true)]
    [InlineData("wal", false, false)]
    [InlineData("wal", true, false)]
    [InlineData("wal", true, true)]
    public async Task CancellingAtEveryPointLeavesWhatTheCallerWasTold(string journal, bool explicitTransaction, bool cancelTheCommit)
    {
        // Rewrites every row of a table much larger than the cache, so pages are read and the journal is flushed while the statement runs.
        const string Write = "update t set b = zeroblob(901)";
        const string Changed = "select count(*) from t where length(b) = 901";
        bool sawCancel = false;
        for (int at = 1; at < 2000; at++)
        {
            using var cancel = new Cancel();
            var mem = new MemoryVfs();
            var options = new DatabaseOptions { Vfs = new CancellingVfs(mem, cancel), CacheSize = 8, WalAutoCheckpoint = 4 };
            using (Database setup = Database.Open("a.db", options))
            using (Connection s0 = setup.Connect())
            {
                await Run(s0, "pragma journal_mode=" + journal);
                await Run(s0, "create table t(a integer primary key, b blob)");
                await Run(s0, "insert into t select value, zeroblob(900) from generate_series(1, 300)");
            }

            // opened again, so that the statement starts with an empty page cache
            using Database d = Database.Open("a.db", options);
            using Connection c = d.Connect();
            if (explicitTransaction)
            {
                await Run(c, "begin");
                await Run(c, "insert into t values(500, 'before')");
            }

            if (cancelTheCommit)
            {
                await Run(c, Write);
            }

            cancel.At = cancel.Calls + at;
            bool cancelled = false;
            try
            {
                await Run(c, cancelTheCommit ? "commit" : Write, cancel.Source.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            string where = $"cancel at call {at}, cancelled={cancelled}, autocommit={c.AutoCommit}";
            sawCancel |= cancelled;
            cancel.At = -1;
            // Either the whole statement is there or none of it, and "cancelled" means none. The earlier row of the transaction stays unless
            // the cancel rolled the transaction back, as interrupting a write does.
            long changed = Number(c, Changed);
            long before = Number(c, "select count(*) from t where a = 500");
            long whole = explicitTransaction ? 301 : 300;
            if (!c.AutoCommit)
            {
                Assert.True(cancelTheCommit ? cancelled && changed == whole : changed == (cancelled ? 0 : whole), where + ": " + changed);
                Assert.Equal(1, before);
                await Run(c, "commit");
                Assert.Equal(changed, Number(c, Changed));
            }
            else
            {
                Assert.True(changed == (cancelled ? 0 : whole), where + ": " + changed);
                Assert.True(before == (explicitTransaction && !cancelled ? 1 : 0), where + ": row of the transaction " + before);
            }

            Assert.Equal(300 + before, Number(c, "select count(*) from t"));

            using (Statement check = c.Prepare("pragma integrity_check"))
            {
                Assert.True(check.Step());
                Assert.True(check.GetString(0) == "ok", where);
            }

            if (!cancel.Fired)
            {
                // a WAL commit of an open transaction has no call that can be abandoned
                Assert.True(sawCancel || (cancelTheCommit && journal == "wal"), "nothing was ever cancelled");
                return;
            }
        }

        Assert.Fail("the statement never ran past the last cancellation point");
    }
}
