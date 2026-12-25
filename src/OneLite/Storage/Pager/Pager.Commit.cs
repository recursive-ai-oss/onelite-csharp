using System.Buffers.Binary;
using RecursiveAI.OneLite.Storage.Vfs;

namespace RecursiveAI.OneLite.Storage.Pager;

public sealed partial class Pager
{
    /// <summary>Commits that have passed their commit point. A stopped statement uses it to tell whether it is too late to undo.</summary>
    internal long CommitCount { get; private set; }

    /// <summary>
    /// True while the outstanding request belongs to a rollback or to the step that ends a commit: whoever stops the statement finishes it
    /// first, since neither can be left half done.
    /// </summary>
    internal bool MustFinish => _pending && (_rbStep != 0 || _req.Phase is ResumeState.FinalizeDelete or ResumeState.FinalizeTruncate
        or ResumeState.FinalizeZeroHeader or ResumeState.FinalizeSync or ResumeState.CommitUnlock);

    private int _cmStep;
    private int _cmPhase;
    private int _cmWrite;
    private int _cmFinish;
    private int _cmRetired;
    private int _wIdx;
    private bool _cmNothing;
    private uint _cmNewCounter;
    private PageFrame? _cmFrame;
    private static readonly Comparison<PageFrame> ByPage = static (a, b) => a.PageNumber.CompareTo(b.PageNumber);

    /// <summary>True if the write transaction has anything to commit (a modified page or a database file already written to).</summary>
    public bool HasChanges => _dirty.Count != 0 || _dbModified || _jfile != null;

    /// <summary>True if the write transaction has changed a page (a PERSIST journal that is merely open from an earlier transaction does not count).</summary>
    public bool HasPageChanges => _dirty.Count != 0 || _dbModified;

    /// <summary>
    /// Commits the write transaction (atomiccommit §3). Order, as observed on the reference (docs/durability.md): stamp page 1; make the
    /// journal durable; take EXCLUSIVE; write the dirty pages ascending; truncate if the file shrank; sync the database; retire the journal
    /// (the commit point); drop to SHARED. Afterwards the pager is in a read transaction.
    /// </summary>
    /// <returns>The status. On <see cref="PagerStatus.Error"/> nothing is committed and <see cref="Rollback"/> restores the old state.</returns>
    public PagerStatus Commit()
    {
        Guard();
        if (_rollbackFailed)
        {
            return RefuseAfterFailedRollback();
        }

        if (_state != TxState.Write && _ccStep == 0)
        {
            return PagerStatus.Ok;
        }

        if (_rollbackOnly)
        {
            return RefuseCommit();
        }

        if (_wal != null)
        {
            return _concurrent || _ccStep != 0 ? CommitConcurrent() : CommitWal();
        }

        if (_cmPhase == 0)
        {
            PagerStatus s = CommitPrepare(null);
            if (s != PagerStatus.Ok)
            {
                return s;
            }

            _cmPhase = 1;
        }

        if (_cmPhase == 1)
        {
            PagerStatus s = CommitWrite();
            if (s != PagerStatus.Ok)
            {
                return s;
            }

            _cmPhase = 2;
        }

        PagerStatus f = CommitFinish();
        if (f != PagerStatus.Ok)
        {
            return f;
        }

        _cmPhase = 0;
        return PagerStatus.Ok;
    }

    /// <summary>
    /// First half of a multi-file commit (atomiccommit §5.3): stamps page 1 and makes the journal durable, with the super-journal's name
    /// recorded in it. Followed by <see cref="WriteDatabase"/> and, once the super-journal is deleted, <see cref="FinishCommit"/>.
    /// </summary>
    /// <param name="superJournal">The full path of the super-journal, or null for an ordinary commit.</param>
    /// <returns>The status.</returns>
    public PagerStatus PrepareCommit(string? superJournal)
    {
        Guard();
        if (_rollbackFailed)
        {
            return RefuseAfterFailedRollback();
        }

        if (_wal != null)
        {
            // A WAL commit is one append of frames; the commit point is the wal-index update inside it (wal), so the other phases are empty.
            return _state == TxState.Write ? CommitWal() : PagerStatus.Ok;
        }

        return _state == TxState.Write ? CommitPrepare(superJournal) : PagerStatus.Ok;
    }

    /// <summary>Second step of a multi-file commit: takes EXCLUSIVE, writes and syncs the database.</summary>
    /// <returns>The status.</returns>
    public PagerStatus WriteDatabase()
    {
        Guard();
        if (_rollbackFailed)
        {
            return RefuseAfterFailedRollback();
        }

        return _state == TxState.Write && _wal == null ? CommitWrite() : PagerStatus.Ok;
    }

    // set while FinishCommit runs for a file whose journal names a super-journal that has been deleted: the transaction is committed
    private bool _pastCommitPoint;

    /// <summary>
    /// Last step of a multi-file commit: retires the journal and drops to SHARED. The transaction is committed once the super-journal is
    /// gone, so a journal that cannot be retired is left behind (it names a missing super-journal and is discarded) and is not an error.
    /// </summary>
    /// <returns>The status.</returns>
    public PagerStatus FinishCommit()
    {
        Guard();
        if (_rollbackFailed)
        {
            return RefuseAfterFailedRollback();
        }

        if (_state != TxState.Write || _wal != null)
        {
            return PagerStatus.Ok;
        }

        _pastCommitPoint |= _jTrailerDone;
        return CommitFinish();
    }

    /// <summary>The full path of this pager's journal (the name a super-journal lists).</summary>
    public string JournalFullPath => _vfs.FullPathname(_journalPath);

    /// <summary>The full path of the database file.</summary>
    public string FullPath => _vfs.FullPathname(_path);

    internal IVfs Vfs => _vfs;

    /// <summary>True for a database held in the engine's own memory: nothing of it survives a crash.</summary>
    internal bool IsEphemeral => _vfs is MemoryVfs { IsEphemeral: true };

    /// <summary>Fills <paramref name="page"/> with page 1 of an empty database in this database's geometry, text encoding and auto-vacuum mode.</summary>
    internal void WriteEmptyImage(byte[] page)
    {
        Array.Clear(page);
        DatabaseHeader.WriteNew(page, _pageSize, _reserved, _encoding, _autoVacuum, _incremental);
    }

    /// <summary>Takes the EXCLUSIVE lock a rollback-mode commit needs, without writing anything. A WAL database has its write lock already.</summary>
    internal PagerStatus LockForCommit() => _state == TxState.Write && _wal == null ? TakeLock(LockLevel.Exclusive) : PagerStatus.Ok;

    private string? _identity;

    /// <summary>
    /// Names this database file for in-process hints that must not outlive the file. For the file backend it is the OS file identity of the open handle
    /// (device and inode, or volume serial number and file index) plus the creation time, so a file deleted and created again, replaced by a copy or
    /// renamed over is a different file even if the system reuses the inode, and the creation time that Windows keeps for a quickly recreated name does
    /// not matter because the file index differs. Other backends (memory, OPFS, HTTP range, wrappers) have no OS handle: they use the VFS instance, the
    /// path and, where the path is a real file, its creation time. Worked out once per pager: a file cannot be replaced under an open handle.
    /// </summary>
    internal string Identity
    {
        get
        {
            if (_identity is null)
            {
                string path = FullPath;
                string os = (_dbFile as FileVfsFile)?.OsIdentity ?? "";
                long born = 0;
                try
                {
                    if (_vfs is not MemoryVfs && File.Exists(path))
                    {
                        born = File.GetCreationTimeUtc(path).Ticks;
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }

                _identity = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_vfs).ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + os + "|" + born.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + path;
            }

            return _identity;
        }
    }

    private PagerStatus CommitPrepare(string? superName)
    {
        for (; ; )
        {
            switch (_cmStep)
            {
                case 0:
                    _cmNothing = _dirty.Count == 0 && !_dbModified && _jfile == null;
                    if (_cmNothing)
                    {
                        return PagerStatus.Ok;
                    }

                    _cmStep = 10;
                    break;
                case 10:
                {
                    // Commit.AutoVacuumRelocate: in a full auto-vacuum database the free pages are moved to the end and cut off.
                    PagerStatus s = AutoVacuumCommit();
                    if (s != PagerStatus.Ok)
                    {
                        return s;
                    }

                    _cmStep = 1;
                    break;
                }
                case 1:
                {
                    PagerStatus s = GetCore(1, GetOptions.None, out PageFrame? f);
                    if (s != PagerStatus.Ok)
                    {
                        return s;
                    }

                    _cmFrame = f;
                    _cmStep = 2;
                    break;
                }

                case 2:
                {
                    PagerStatus s = MakeWritable(_cmFrame!);
                    if (s != PagerStatus.Ok)
                    {
                        return s;
                    }

                    // fileformat2 §1.3: bump the change counter, record the size, and set version-valid-for to the new counter.
                    Span<byte> p1 = _cmFrame!.Data;
                    _cmNewCounter = unchecked(DatabaseHeader.GetUInt32(p1, DatabaseHeader.ChangeCounterOffset) + 1);
                    DatabaseHeader.SetUInt32(p1, DatabaseHeader.ChangeCounterOffset, _cmNewCounter);
                    DatabaseHeader.SetUInt32(p1, DatabaseHeader.DatabaseSizeOffset, _dbSize);
                    DatabaseHeader.SetUInt32(p1, DatabaseHeader.VersionValidForOffset, _cmNewCounter);
                    _cmFrame.Pins--;
                    _cmFrame = null;
                    _cmStep = 3;
                    break;
                }

                default:
                {
                    PagerStatus s = SyncJournal(superName);
                    if (s != PagerStatus.Ok)
                    {
                        return s;
                    }

                    _cmStep = 0;
                    return PagerStatus.Ok;
                }
            }
        }
    }

    private PagerStatus CommitWrite()
    {
        if (_cmNothing)
        {
            // Observed on the reference: a write transaction that changed nothing still needs the EXCLUSIVE lock to commit, so it is BUSY
            // while another connection is reading (lockingv3: the lock is taken before the commit looks at what changed).
            return TakeLock(LockLevel.Exclusive);
        }

        for (; ; )
        {
            switch (_cmWrite)
            {
                case 0:
                {
                    PagerStatus s = TakeLock(LockLevel.Exclusive);
                    if (s != PagerStatus.Ok)
                    {
                        return s;
                    }

                    _dirty.Sort(ByPage);
                    while (_dirty.Count > 0 && _dirty[^1].PageNumber > _dbSize)
                    {
                        PageFrame gone = _dirty[^1];
                        _dirty.RemoveAt(_dirty.Count - 1);
                        gone.Dirty = false;
                    }

                    _wIdx = 0;
                    _cmWrite = 1;
                    break;
                }

                case 1:
                {
                    if (_wIdx >= _dirty.Count)
                    {
                        _cmWrite = 2;
                        break;
                    }

                    // Consecutive page numbers go out as one gather write.
                    int end = _wIdx + 1;
                    while (end < _dirty.Count && end - _wIdx < 64 && _dirty[end].PageNumber == _dirty[end - 1].PageNumber + 1)
                    {
                        end++;
                    }

                    int n = end - _wIdx;
                    if (_runBuffer.Length < n)
                    {
                        _runBuffer = new ReadOnlyMemory<byte>[64];
                    }

                    for (int i = 0; i < n; i++)
                    {
                        if (_cipher is null)
                        {
                            _runBuffer[i] = _dirty[_wIdx + i].Data;
                        }
                        else
                        {
                            byte[] enc = RunBuffer(i);
                            if (!Resuming(ResumeState.CommitWriteDb))
                            {
                                EncodeForWrite(_dirty[_wIdx + i].PageNumber, _dirty[_wIdx + i].Data, enc);
                            }

                            _runBuffer[i] = enc;
                        }
                    }

                    for (int i = 0; i < n; i++)
                    {
                        AssertMayOverwrite(_dirty[_wIdx + i].PageNumber);
                    }

                    _dbModified = true;
                    if (!Io(ResumeState.CommitWriteDb, new IoRequest { Kind = IoKind.WriteRun, File = _dbFile, Offset = (long)(_dirty[_wIdx].PageNumber - 1) * _pageSize, Run = _runBuffer, RunCount = n }))
                    {
                        return PagerStatus.Pending;
                    }

                    if (_comp.Status != 0)
                    {
                        return FailIo(_comp.Status, "writing database pages failed");
                    }

                    _fileBytes = Math.Max(_fileBytes, (long)_dirty[end - 1].PageNumber * _pageSize);
                    _wIdx = end;
                    break;
                }

                case 2:
                    if (_fileBytes > (long)_dbSize * _pageSize)
                    {
                        AssertMayTruncate(_dbSize);
                        _dbModified = true;
                        if (!Io(ResumeState.CommitTruncateDb, new IoRequest { Kind = IoKind.Truncate, File = _dbFile, Offset = (long)_dbSize * _pageSize }))
                        {
                            return PagerStatus.Pending;
                        }

                        if (_comp.Status != 0)
                        {
                            return FailIo(_comp.Status, "truncating the database failed");
                        }

                        _fileBytes = (long)_dbSize * _pageSize;
                    }

                    _cmWrite = 3;
                    break;
                default:
                    if (_sync != SynchronousMode.Off)
                    {
                        if (!Io(ResumeState.CommitSyncDb, new IoRequest { Kind = IoKind.Sync, File = _dbFile, Arg = (int)SyncKind() }))
                        {
                            return PagerStatus.Pending;
                        }

                        if (_comp.Status != 0)
                        {
                            return FailIo(_comp.Status, "syncing the database failed");
                        }
                    }

                    _cmWrite = 0;
                    return PagerStatus.Ok;
            }
        }
    }

    private PagerStatus CommitFinish()
    {
        for (; ; )
        {
            switch (_cmFinish)
            {
                case 0:
                    if (!_cmNothing && (_jfile != null || _fjStep != 0))
                    {
                        // The commit point: the journal stops being valid (atomiccommit §3.11).
                        PagerStatus s = FinalizeJournal(ref _jfile, _jTrailerDone);
                        if (s == PagerStatus.Error && _pastCommitPoint)
                        {
                            _jfile?.Dispose();
                            _jfile = null;
                            _error = null;
                        }
                        else if (s != PagerStatus.Ok)
                        {
                            // whether the journal still stands is unknown: the next reader looks
                            _rollbackFailed = s == PagerStatus.Error;
                            return s;
                        }
                    }

                    _cmRetired = _pastCommitPoint ? 0 : _retireFailure;
                    if (!_cmNothing)
                    {
                        foreach (PageFrame f in _dirty)
                        {
                            f.Dirty = false;
                        }

                        _changeCounter = _cmNewCounter;
                        _hasHeader = true;
                        _origSize = _dbSize;
                        CommitCount++;
                        EndRekey(committed: true);
                    }

                    ResetWriteState();
                    _cmNothing = false;
                    _cmFinish = 1;
                    break;
                default:
                    if (_lock > LockLevel.Shared)
                    {
                        if (!Io(ResumeState.CommitUnlock, new IoRequest { Kind = IoKind.Unlock, File = _dbFile, Arg = (int)LockLevel.Shared }))
                        {
                            return PagerStatus.Pending;
                        }

                        _lock = LockLevel.Shared;
                    }

                    _cmFinish = 0;
                    _state = TxState.Read;
                    if (_cmRetired != 0)
                    {
                        // As the reference, COMMIT reports the I/O error although the changes are in the file and stay there.
                        PagerStatus failed = Fail(_cmRetired, "the transaction is committed: " + _fjFailure + ", so the journal was deleted instead");
                        _cmRetired = 0;
                        _error!.Committed = true;
                        return failed;
                    }

                    return PagerStatus.Ok;
            }
        }
    }

    internal static byte[] SuperJournalContent(IEnumerable<string> journalPaths)
    {
        var ms = new MemoryStream();
        foreach (string p in journalPaths)
        {
            byte[] b = System.Text.Encoding.UTF8.GetBytes(p);
            ms.Write(b, 0, b.Length);
            ms.WriteByte(0);
        }

        return ms.ToArray();
    }

    internal static string NewSuperJournalName(string mainFullPath)
    {
        uint r = unchecked((uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue));
        return mainFullPath + "-mj" + r.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
    }
}
