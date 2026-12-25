using RecursiveAI.OneLite.Oracle;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;
using Xunit;

namespace RecursiveAI.OneLite.Data.Tests;

/// <summary>
/// The token given to <c>WriteAsync</c> itself, with none on the statements: cancelled at every storage call from <c>BEGIN</c> to the end of
/// <c>COMMIT</c>. What the caller is told must be what the file holds. In 1.0.1 a <c>COMMIT</c> that also ran the automatic checkpoint could report
/// a cancellation although everything was saved.
/// </summary>
public sealed class WriteAsyncTokenTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onelite-token-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Theory]
    [InlineData(JournalMode.Wal, true, false, false)]
    [InlineData(JournalMode.Wal, true, true, false)]
    [InlineData(JournalMode.Wal, false, false, false)]
    [InlineData(JournalMode.Wal, true, false, true)]
    [InlineData(JournalMode.Wal, false, true, true)]
    [InlineData(JournalMode.Delete, false, false, false)]
    [InlineData(JournalMode.Delete, false, true, false)]
    public async Task CancelledAtEveryCallTheReportMatchesTheFile(JournalMode mode, bool checkpoint, bool large, bool concurrent)
    {
        var start = new MemoryVfs();
        await using (Database db = await Database.OpenAsync("w.db", Options(start, mode), Ct))
        {
            await db.ExecuteScriptAsync(
                "CREATE TABLE t(id INTEGER PRIMARY KEY, k TEXT, v TEXT); CREATE INDEX tk ON t(k); " +
                "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<400) INSERT INTO t SELECT i, printf('k%04d', i*7%400), printf('%0120d', i) FROM n", Ct);
        }

        // With BEGIN CONCURRENT another connection commits in the middle of the transaction, so that COMMIT has to replay it on the newer snapshot.
        string untouched = await Content(start);
        MemoryVfs begun = start;
        if (concurrent)
        {
            begun = Copy(start);
            await Other(begun, mode);
        }

        string unchanged = await Content(begun);
        MemoryVfs whole = Copy(begun);
        await using (Database db = await Database.OpenAsync("w.db", Options(whole, mode), Ct))
        {
            await db.WriteAsync(tx => Body(tx, large), Ct);
        }

        string saved = await Content(whole);
        await using (Database db = await Database.OpenAsync("w.db", Options(whole, mode), Ct))
        {
            await db.WriteAsync(Next, Ct);
        }

        string savedThenNext = await Content(whole);
        MemoryVfs only = Copy(begun);
        await using (Database db = await Database.OpenAsync("w.db", Options(only, mode), Ct))
        {
            await db.WriteAsync(Next, Ct);
        }

        string nextOnly = await Content(only);
        MemoryVfs early = Copy(start);
        await using (Database db = await Database.OpenAsync("w.db", Options(early, mode), Ct))
        {
            await db.WriteAsync(Next, Ct);
        }

        string nextOnUntouched = await Content(early);

        int cancelledInCommit = 0;
        int lateSuccess = 0;
        bool reached = true;
        for (int at = 1; reached; at++)
        {
            MemoryVfs mem = Copy(start);
            var vfs = new CancellingVfs(mem);
            using var cts = new CancellationTokenSource();
            await using Database db = await Database.OpenAsync("w.db", Options(vfs, mode, concurrent), Ct);
            await db.ScalarAsync<long>($"SELECT count(*) FROM sqlite_schema", Ct);
            if (checkpoint)
            {
                await db.ExecuteScriptAsync("PRAGMA wal_autocheckpoint=1", Ct);
            }

            bool committing = false;
            bool otherSaved = !concurrent;
            bool success = true;
            vfs.Arm(at, cts);
            try
            {
                await db.WriteAsync(
                    async tx =>
                    {
                        await Body(tx, large);
                        if (!otherSaved)
                        {
                            await Other(mem, mode);
                            otherSaved = true;
                        }

                        committing = !cts.IsCancellationRequested;
                    },
                    cts.Token);
            }
            catch (OperationCanceledException)
            {
                success = false;
            }

            reached = cts.IsCancellationRequested;
            vfs.Disarm();
            Assert.True(at < 5000, "the write never ends");
            string where = $"cancelled at call {at}, {(committing ? "in COMMIT" : "before COMMIT")}, reported as {(success ? "saved" : "cancelled")}";
            string now = await Content(mem);
            string before = otherSaved ? unchanged : untouched;
            Assert.True(now == (success ? saved : before), $"{where}: the file {(now == saved ? "has all of it" : now == before ? "is unchanged" : "has neither state: " + now[..Math.Min(200, now.Length)])}");
            if (reached && committing)
            {
                cancelledInCommit++;
                lateSuccess += success ? 1 : 0;
            }

            // The same database goes on as if nothing had happened.
            await db.WriteAsync(Next, Ct);
            Assert.True(await Content(mem) == (success ? savedThenNext : otherSaved ? nextOnly : nextOnUntouched), where + ": the next write is wrong");
        }

        Assert.True(cancelledInCommit > 0, "no cancel fell into COMMIT");
        if (checkpoint)
        {
            Assert.True(lateSuccess > 0, "no cancel fell into the checkpoint after the commit");
        }
    }

    private static async Task Body(WriteTransaction tx, bool large)
    {
        await tx.ExecuteAsync($"INSERT INTO t VALUES({500}, {"zz"}, {"hello"})", CancellationToken.None);
        await tx.ExecuteAsync($"UPDATE t SET k={"moved"} WHERE id={201}", CancellationToken.None);
        if (large)
        {
            // more pages than the cache holds
            await tx.ExecuteAsync($"UPDATE t SET k={"upd"}||id, v=v||{"x"} WHERE id%2=0", CancellationToken.None);
            await tx.ExecuteAsync($"DELETE FROM t WHERE id%5=0", CancellationToken.None);
        }
    }

    private static async Task Next(WriteTransaction tx) => await tx.ExecuteAsync($"INSERT INTO t VALUES({600}, {"next"}, {"write"})", CancellationToken.None);

    private static async Task Other(MemoryVfs mem, JournalMode mode)
    {
        await using Database db = await Database.OpenAsync("w.db", Options(mem, mode), Ct);
        await db.WriteAsync(async tx => await tx.ExecuteAsync($"INSERT INTO t VALUES({700}, {"other"}, {"connection"})", CancellationToken.None), Ct);
    }

    private static DatabaseOptions Options(IVfs vfs, JournalMode mode, bool concurrent = false) =>
        new() { Vfs = vfs, JournalMode = mode, CacheSize = 10, ConcurrentWrites = concurrent };

    private static MemoryVfs Copy(MemoryVfs from)
    {
        var to = new MemoryVfs();
        foreach (string f in from.List())
        {
            if (!f.EndsWith("-shm", StringComparison.Ordinal))
            {
                to.Import(f, from.Export(f)!);
            }
        }

        return to;
    }

    private const string Look =
        "PRAGMA integrity_check(3); SELECT quote(id), quote(k), quote(v) FROM t NOT INDEXED ORDER BY id; SELECT quote(k), quote(id) FROM t INDEXED BY tk ORDER BY k, id;";

    /// <summary>The check, every row and every index entry of a copy of the files: read by the reference where it is installed, else by OneLite.</summary>
    private async Task<string> Content(MemoryVfs mem)
    {
        string result;
        if (File.Exists(OraclePaths.Cli))
        {
            Directory.CreateDirectory(_dir);
            string path = Path.Combine(_dir, "w.db");
            PinnedSqlite.DeleteFileSet(path);
            foreach (string f in mem.List())
            {
                if (!f.EndsWith("-shm", StringComparison.Ordinal) && mem.Export(f) is { } bytes)
                {
                    await File.WriteAllBytesAsync(Path.Combine(_dir, f), bytes, Ct);
                }
            }

            Proc.Result r = Proc.Run(OraclePaths.Cli, [path], Look);
            result = r.Stdout + r.Stderr;
        }
        else
        {
            await using Database db = await Database.OpenAsync("w.db", Options(Copy(mem), JournalMode.Delete), Ct);
            result = await db.ScalarAsync<string>($"PRAGMA integrity_check(3)", Ct) + "\n"
                + await db.ScalarAsync<string>($"SELECT group_concat(id || '|' || k || '|' || v, ';' ORDER BY id) FROM t NOT INDEXED", Ct) + "\n"
                + await db.ScalarAsync<string>($"SELECT group_concat(k || '|' || id, ';' ORDER BY k, id) FROM t INDEXED BY tk", Ct);
        }

        return result.StartsWith("ok\n", StringComparison.Ordinal) ? result : "DAMAGED " + result;
    }

    /// <summary>Cancels a token at the Nth storage call after <see cref="Arm"/>.</summary>
    private sealed class CancellingVfs(MemoryVfs inner) : VfsBase
    {
        private CancellationTokenSource? _cts;
        private int _left;

        public void Arm(int at, CancellationTokenSource cts) => (_left, _cts) = (at, cts);

        public void Disarm() => _cts = null;

        private void Tick()
        {
            if (_cts != null && --_left == 0)
            {
                _cts.Cancel();
            }
        }

        public override string Name => "cancelling";

        public override VfsCaps Caps => inner.Caps;

        public override string FullPathname(string path) => inner.FullPathname(path);

        public override IVfsFile Open(string path, VfsOpenOptions flags)
        {
            Tick();
            return new CancellingFile(this, inner.Open(path, flags));
        }

        public override bool Access(string path, AccessMode mode)
        {
            Tick();
            return inner.Access(path, mode);
        }

        public override void Delete(string path, bool syncDirectory)
        {
            Tick();
            inner.Delete(path, syncDirectory);
        }

        private sealed class CancellingFile(CancellingVfs owner, IVfsFile file) : VfsFileBase
        {
            public override VfsCaps Caps => file.Caps;

            public override int SectorSize => file.SectorSize;

            public override DeviceCharacteristics Device => file.Device;

            public override IVfsShm? Shm => file.Shm;

            public override int Read(long offset, Span<byte> dst)
            {
                owner.Tick();
                return file.Read(offset, dst);
            }

            public override void Write(long offset, ReadOnlySpan<byte> src)
            {
                owner.Tick();
                file.Write(offset, src);
            }

            public override void WriteRun(long offset, ReadOnlySpan<ReadOnlyMemory<byte>> pages)
            {
                owner.Tick();
                file.WriteRun(offset, pages);
            }

            public override void Sync(SyncMode mode)
            {
                owner.Tick();
                file.Sync(mode);
            }

            public override void SyncDirectory()
            {
                owner.Tick();
                file.SyncDirectory();
            }

            public override void Truncate(long size)
            {
                owner.Tick();
                file.Truncate(size);
            }

            public override long FileSize()
            {
                owner.Tick();
                return file.FileSize();
            }

            public override bool Lock(LockLevel level)
            {
                owner.Tick();
                return file.Lock(level);
            }

            public override void Unlock(LockLevel level)
            {
                owner.Tick();
                file.Unlock(level);
            }

            public override bool CheckReservedLock()
            {
                owner.Tick();
                return file.CheckReservedLock();
            }

            public override void Dispose() => file.Dispose();
        }
    }
}
