using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// An application's own storage layer: synchronous, one process, no shared memory and no directory sync, as a host that keeps a database in
/// its own files with a rollback journal would write it.
/// </summary>
internal sealed class NoSharedMemoryVfs(IVfs inner) : VfsBase
{
    public override string Name => "noshm(" + inner.Name + ")";

    public override VfsCaps Caps => VfsCaps.Sync | VfsCaps.BlockingOk;

    public override string FullPathname(string path) => inner.FullPathname(path);

    public override IVfsFile Open(string path, VfsOpenOptions flags) => new File(inner.Open(path, flags));

    public override bool Access(string path, AccessMode mode) => inner.Access(path, mode);

    public override void Delete(string path, bool syncDirectory) => inner.Delete(path, false);

    private sealed class File(IVfsFile file) : VfsFileBase
    {
        public override VfsCaps Caps => VfsCaps.Sync | VfsCaps.BlockingOk;

        public override int SectorSize => 4096;

        public override DeviceCharacteristics Device => default;

        public override int Read(long offset, Span<byte> dst) => file.Read(offset, dst);

        public override void Write(long offset, ReadOnlySpan<byte> src) => file.Write(offset, src);

        public override void Sync(SyncMode mode) => file.Sync(mode);

        public override void SyncDirectory()
        {
        }

        public override void Truncate(long size) => file.Truncate(size);

        public override long FileSize() => file.FileSize();

        public override bool Lock(LockLevel level) => file.Lock(level);

        public override void Unlock(LockLevel level) => file.Unlock(level);

        public override bool CheckReservedLock() => file.CheckReservedLock();

        public override void Dispose() => file.Dispose();
    }
}
