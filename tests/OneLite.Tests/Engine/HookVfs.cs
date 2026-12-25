using System.Threading;
using System.Threading.Tasks;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>Passes every call to <paramref name="inner"/>, after telling <see cref="Before"/> about calls on a journal file; that may throw.</summary>
internal sealed class HookVfs(IVfs inner) : VfsBase
{
    public Action<FaultCall>? Before { get; set; }

    /// <summary>Also tells about the calls on files that are not journals.</summary>
    public bool Database { get; set; }

    public override string Name => "hook(" + inner.Name + ")";

    public override VfsCaps Caps => inner.Caps;

    public override string FullPathname(string path) => inner.FullPathname(path);

    public override IVfsFile Open(string path, VfsOpenOptions flags) => new File(this, inner.Open(path, flags), path.EndsWith("-journal", StringComparison.Ordinal));

    public override async ValueTask<IVfsFile> OpenAsync(string path, VfsOpenOptions flags, CancellationToken ct = default) =>
        new File(this, await inner.OpenAsync(path, flags, ct), path.EndsWith("-journal", StringComparison.Ordinal));

    public override bool Access(string path, AccessMode mode) => inner.Access(path, mode);

    public override void Delete(string path, bool syncDirectory)
    {
        if (path.EndsWith("-journal", StringComparison.Ordinal) != Database)
        {
            Before?.Invoke(FaultCall.Delete);
        }

        inner.Delete(path, syncDirectory);
    }

    private sealed class File(HookVfs vfs, IVfsFile file, bool journal) : VfsFileBase
    {
        private void Tell(FaultCall call)
        {
            if (journal != vfs.Database)
            {
                vfs.Before?.Invoke(call);
            }
        }

        public override VfsCaps Caps => file.Caps;

        public override int SectorSize => file.SectorSize;

        public override DeviceCharacteristics Device => file.Device;

        public override IVfsShm? Shm => file.Shm;

        public override int Read(long offset, Span<byte> dst)
        {
            Tell(FaultCall.Read);
            return file.Read(offset, dst);
        }

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> dst, CancellationToken ct = default)
        {
            Tell(FaultCall.Read);
            return file.ReadAsync(offset, dst, ct);
        }

        public override void Write(long offset, ReadOnlySpan<byte> src)
        {
            Tell(FaultCall.Write);
            file.Write(offset, src);
        }

        public override void Sync(SyncMode mode)
        {
            Tell(FaultCall.Sync);
            file.Sync(mode);
        }

        public override void SyncDirectory() => file.SyncDirectory();

        public override void Truncate(long size)
        {
            Tell(FaultCall.Truncate);
            file.Truncate(size);
        }

        public override ValueTask TruncateAsync(long size, CancellationToken ct = default)
        {
            Tell(FaultCall.Truncate);
            return file.TruncateAsync(size, ct);
        }

        public override long FileSize()
        {
            Tell(FaultCall.FileSize);
            return file.FileSize();
        }

        public override ValueTask<long> FileSizeAsync(CancellationToken ct = default)
        {
            Tell(FaultCall.FileSize);
            return file.FileSizeAsync(ct);
        }

        public override bool Lock(LockLevel level) => file.Lock(level);

        public override void Unlock(LockLevel level) => file.Unlock(level);

        public override bool CheckReservedLock() => file.CheckReservedLock();

        public override void Dispose() => file.Dispose();
    }
}
