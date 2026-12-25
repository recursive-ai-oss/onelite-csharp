using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>Short statements that damaged a database: a freelist rebuilt by a vacuum, and a rollback to a savepoint after the file shrank.</summary>
public sealed class VacuumFreelistRecoveryTests
{
    private const string Db = "a.db";

    private static DatabaseOptions Options(IVfs vfs) => new() { Vfs = vfs, PageSize = 512, AutoVacuum = true, IncrementalVacuum = true };

    private static string Run(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        var rows = new List<string>();
        while (s.Step())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, s.ColumnCount).Select(i => s.GetString(i))));
        }

        return string.Join(';', rows);
    }

    private static string Fill(string table, int rows, int bytes) =>
        $"WITH RECURSIVE q(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM q WHERE i<{rows}) INSERT INTO {table}(v) SELECT randomblob({bytes}) FROM q";

    [Theory]
    [InlineData(1, 200)]
    [InlineData(19, 60)]
    public void AKillAfterAnIncrementalVacuumAndAnInsertLeavesASoundDatabase(int pages, int rows)
    {
        var disk = new MemoryVfs();
        using (Database d = Database.Open(Db, Options(disk)))
        using (Connection c = d.Connect())
        {
            Run(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v BLOB)");
            Run(c, "CREATE TABLE keep(id INTEGER PRIMARY KEY, v BLOB)");
            Run(c, Fill("t", rows, 400));
            Run(c, "DELETE FROM t");
        }

        var fault = new FaultVfs(disk);
        using (Database d = Database.Open(Db, Options(fault)))
        using (Connection c = d.Connect())
        {
            Run(c, "BEGIN");
            Run(c, $"PRAGMA incremental_vacuum({pages})");
            Run(c, Fill("keep", rows, 400));
            Run(c, "COMMIT");
        }

        for (long k = 0; k <= fault.OpCount; k++)
        {
            using Database d = Database.Open(Db, Options(fault.CrashImage(k, CrashPolicy.KeepAll).ToMemoryVfs()));
            using Connection c = d.Connect();
            Assert.Equal("ok", Run(c, "PRAGMA integrity_check"));
        }
    }

    [Theory]
    [InlineData("DELETE")]
    [InlineData("WAL")]
    public void RollbackToRestoresATableDroppedAndVacuumedAfterTheFileGrew(string mode)
    {
        using Database d = Database.Open(Db, Options(new MemoryVfs()));
        using Connection c = d.Connect();
        Run(c, "PRAGMA journal_mode=" + mode);
        Run(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v BLOB)");
        Run(c, "BEGIN");
        Run(c, "SAVEPOINT s");
        Run(c, Fill("t", 6, 200));
        Run(c, "DROP TABLE t");
        Run(c, "PRAGMA incremental_vacuum");
        Run(c, "ROLLBACK TO s");

        Assert.Equal("ok", Run(c, "PRAGMA integrity_check"));
        Assert.Equal("0", Run(c, "SELECT count(*) FROM t"));
    }

    [Theory]
    [InlineData("DELETE")]
    [InlineData("WAL")]
    public async Task ACancelledUpdateIsAllOrNothingAfterCommit(string mode)
    {
        for (int at = 1; at <= 80; at++)
        {
            var disk = new MemoryVfs();
            using (Database d = Database.Open(Db, new DatabaseOptions { Vfs = disk, PageSize = 512 }))
            using (Connection c = d.Connect())
            {
                Run(c, "PRAGMA journal_mode=" + mode);
                Run(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v BLOB)");
                Run(c, Fill("t", 60, 300));
            }

            using var cts = new CancellationTokenSource();
            var vfs = new CancelAfter(disk);
            using (Database d = Database.Open(Db, new DatabaseOptions { Vfs = vfs, PageSize = 512, CacheSize = 5 }))
            using (Connection c = d.Connect())
            {
                Run(c, "BEGIN");
                try
                {
                    using Statement s = c.Prepare("UPDATE t SET v=x'00'");
                    vfs.Arm(cts, at);
                    while (await s.StepAsync(cts.Token))
                    {
                    }
                }
                catch (System.OperationCanceledException)
                {
                }

                vfs.Arm(null, 0);
                if (!c.AutoCommit)
                {
                    Run(c, "COMMIT");
                }
            }

            using Database check = Database.Open(Db, new DatabaseOptions { Vfs = disk });
            using Connection q = check.Connect();
            Assert.Equal("ok", Run(q, "PRAGMA integrity_check"));
            string changed = Run(q, "SELECT count(*) FROM t WHERE length(v)=1");
            Assert.True(changed is "0" or "60", $"cancelled at storage call {at}: {changed} of 60 rows were updated");
        }
    }

    // Cancels the token after a number of reads, writes and size queries.
    private sealed class CancelAfter(IVfs inner) : VfsBase
    {
        private CancellationTokenSource? _cts;
        private int _left;

        public override string Name => "cancel";

        public override VfsCaps Caps => inner.Caps;

        public void Arm(CancellationTokenSource? cts, int calls) => (_cts, _left) = (cts, calls);

        public override string FullPathname(string path) => inner.FullPathname(path);

        public override IVfsFile Open(string path, VfsOpenOptions flags) => new CancelFile(this, inner.Open(path, flags));

        public override bool Access(string path, AccessMode mode) => inner.Access(path, mode);

        public override void Delete(string path, bool syncDirectory) => inner.Delete(path, syncDirectory);

        private void Tick()
        {
            if (_cts != null && --_left == 0)
            {
                _cts.Cancel();
            }
        }

        private sealed class CancelFile(CancelAfter owner, IVfsFile file) : VfsFileBase
        {
            public override VfsCaps Caps => file.Caps;

            public override int SectorSize => file.SectorSize;

            public override DeviceCharacteristics Device => file.Device;

            public override IVfsShm? Shm => file.Shm;

            public override int Read(long offset, System.Span<byte> dst)
            {
                owner.Tick();
                return file.Read(offset, dst);
            }

            public override void Write(long offset, System.ReadOnlySpan<byte> src)
            {
                owner.Tick();
                file.Write(offset, src);
            }

            public override long FileSize()
            {
                owner.Tick();
                return file.FileSize();
            }

            public override void Sync(SyncMode mode) => file.Sync(mode);

            public override void SyncDirectory() => file.SyncDirectory();

            public override void Truncate(long size) => file.Truncate(size);

            public override bool Lock(LockLevel level) => file.Lock(level);

            public override void Unlock(LockLevel level) => file.Unlock(level);

            public override bool CheckReservedLock() => file.CheckReservedLock();

            public override void Dispose() => file.Dispose();
        }
    }
}
