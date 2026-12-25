using System.Security.Cryptography;

namespace RecursiveAI.OneLite.Storage.Pager;

// Giving memory back (docs/pager.md, "Giving memory back"). The cache may grow past cache_size while a transaction needs it; this returns it.
public sealed partial class Pager
{
    // Frames kept beyond cache_size so that the next transaction does not allocate the frames its reserve calls set aside: 512 KiB, at
    // least 4 pages, and never more than the cache itself.
    private const int SpareBytes = 512 * 1024;

    /// <summary>The page buffers the cache holds, used or free.</summary>
    internal int FrameCount => _frames.Count;

    /// <summary><c>cache_size</c> in pages.</summary>
    internal int FrameLimit => CacheLimitPages;

    /// <summary>The spare page buffers that may stay beyond <see cref="FrameLimit"/>.</summary>
    internal int FrameSlack => Math.Min(CacheLimitPages, Math.Max(4, SpareBytes / _pageSize));

    /// <summary>
    /// The largest buffer worth keeping for the next transaction or statement: the size of the cache, or 1 MiB if that is more. A larger
    /// cache_size therefore also keeps the buffers of repeated large transactions.
    /// </summary>
    internal long KeptBytes => Math.Max(1024L * 1024, (long)CacheLimitPages * _pageSize);

    /// <summary><c>PRAGMA shrink_memory</c>: gives back every page buffer that is not in use.</summary>
    internal void ShrinkMemory()
    {
        if (_disposed || !Idle)
        {
            return;
        }

        DropFrames(keepCached: 0, keepTotal: 0);
        if (_state != TxState.Write)
        {
            ReleaseWriteBuffers(keepBytes: 0);
        }
    }

    // After a transaction or a read has ended, and after cache_size changed: nothing happens while the cache is within its limit and the slack.
    private void TrimCache()
    {
        if (!Idle)
        {
            return;
        }

        if (_state != TxState.Write)
        {
            ReleaseWriteBuffers(KeptBytes);
        }

        int limit = CacheLimitPages;
        long total = (long)limit + FrameSlack;
        if (_frames.Count > total)
        {
            DropFrames(limit, (int)total);
        }
    }

    // No multi-call operation is half way through, so no unpinned page is being counted on.
    private bool Idle => !_pending && !_hasComp && _getFrame == null && _spStep == 0 && _wsStep == 0 && !_reserving && !_avActive;

    // Evicts clean, unpinned pages down to keepCached (those not used lately first), then lets go of the free frames beyond keepTotal. A pinned or
    // dirty page stays, and inside a write transaction so do the free frames its reserve calls set aside.
    private void DropFrames(int keepCached, int keepTotal)
    {
        int cached = 0;
        foreach (PageFrame f in _frames)
        {
            if (f.PageNumber != 0)
            {
                cached++;
            }
        }

        for (int pass = 0; pass < 2 && cached > keepCached; pass++)
        {
            foreach (PageFrame f in _frames)
            {
                if (cached > keepCached && f.PageNumber != 0 && f.Pins == 0 && !f.Dirty && (pass != 0 || !f.Referenced))
                {
                    _cache.Remove(f.PageNumber);
                    f.PageNumber = 0;
                    cached--;
                }
            }
        }

        int free = Math.Max(_state == TxState.Write ? _rsvFrames : 0, keepTotal - cached);
        _freeFrames.Clear();
        int kept = 0;
        for (int i = 0; i < _frames.Count; i++)
        {
            PageFrame f = _frames[i];
            if (f.PageNumber == 0)
            {
                if (free <= 0)
                {
                    Discard(f);
                    continue;
                }

                free--;
                _freeFrames.Push(f);
            }

            _frames[kept++] = f;
        }

        _frames.RemoveRange(kept, _frames.Count - kept);
        _hand = 0;
        if (_frames.Capacity > (2 * kept) + 1024)
        {
            _frames.TrimExcess();
            _freeFrames.TrimExcess();
            _cache.TrimExcess();
            _dirty.TrimExcess();
        }
    }

    private void Discard(PageFrame f)
    {
        // A decrypted page does not outlive its place in the cache.
        if (_cipher != null)
        {
            CryptographicOperations.ZeroMemory(f.Data);
        }

#if CHECKED
        Array.Fill(f.Data, (byte)0xDB);
#endif
    }

    // What only a write transaction needs: the journal buffer, the page copies of savepoints and of journal_mode=MEMORY, the WAL append list.
    private void ReleaseWriteBuffers(long keepBytes)
    {
        _jMem.Clear();
        _spEntries.Clear();
        _sps.Clear();
        _spLevel = 0;
        _spCur = 0;
        long keepPages = keepBytes / _pageSize;
        while (_spPool.Count > keepPages)
        {
            _spPool.Pop();
        }

        if (_jbuf.Length > keepBytes)
        {
            _jbuf = [];
            _jbufLen = 0;
        }

        if (_wBatch.Length > keepPages)
        {
            _wBatch = [];
            _wBatchCount = 0;
        }
    }

    // Dispose: whoever still holds this pager holds none of its pages or large buffers. Runs after the cipher has wiped them.
    private void ReleaseAll()
    {
        bool large = _frames.Capacity > 1024;
        _cache.Clear();
        _frames.Clear();
        _freeFrames.Clear();
        _dirty.Clear();
        ReleaseWriteBuffers(keepBytes: 0);
        if (large)
        {
            // The empty containers of a large cache are themselves large.
            _cache.TrimExcess();
            _frames.TrimExcess();
            _freeFrames.TrimExcess();
            _dirty.TrimExcess();
            _spPool.TrimExcess();
            _spEntries.TrimExcess();
            _jMem.TrimExcess();
        }

        _jBits.Clear();
        _getFrame = _spFrame = _cmFrame = _alP1 = _alTrunk = _alOut = _fpFrame = _pmFrame = _rkFrame = _avFromFrame = _avToFrame = _wSpillFrame = null;
        _wFrameBuf = _ckPage = _pbRec = _guard = _plain1 = _cbuf = _ebuf = null;
        _runBufs = [];
        _hotFile = _pbFile = null;
        _avSurv = _avFree = null;
        _wal = null;
        _wOp = null;
        _req = default;
        _comp = default;
        _source = null;
        _relocator = null;
        Trace = null;
        ConcurrentReplay = null;
    }
}
