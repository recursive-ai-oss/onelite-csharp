using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using RecursiveAI.OneLite.Storage.Pager;
using RecursiveAI.OneLite.Storage.Vfs;
using PagerClass = RecursiveAI.OneLite.Storage.Pager.Pager;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>
/// Stops a transaction after storage calls on the fault-injecting VFS, recovers with a fresh connection and checks that the database is
/// exactly the image it had before or exactly the one it has after. The content of free-list leaf pages is not compared: the file format
/// does not journal it.
/// </summary>
internal sealed class CrashHarness
{
    public const string Main = "a.db";
    public const string Other = "b.db";

    public int PageSize { get; init; } = 4096;

    public int CacheSize { get; init; } = 10;

    public JournalMode Journal { get; init; } = JournalMode.Delete;

    public SynchronousMode Sync { get; init; } = SynchronousMode.Full;

    public int AutoVacuum { get; init; }

    public bool Encrypted { get; init; }

    public bool Attached { get; init; }

    /// <summary>Every connection goes through a storage layer without shared memory.</summary>
    public bool NoSharedMemory { get; init; }

    public static byte[] Key(int n) => SHA256.HashData(Encoding.ASCII.GetBytes("key " + n));

    public DatabaseOptions Options(IVfs vfs, int key = 1) => new()
    {
        Vfs = NoSharedMemory ? new NoSharedMemoryVfs(vfs) : vfs,
        PageSize = PageSize,
        CacheSize = CacheSize,
        Synchronous = Sync,
        AutoVacuum = AutoVacuum != 0,
        IncrementalVacuum = AutoVacuum == 2,
        Key = Encrypted ? Storage.Crypto.CipherKey.FromRawKey(Key(key)) : null,
    };

    public static void Run(Connection c, string sql, params object[] args)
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

    public static string Read(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        var rows = new List<string>();
        while (s.Step())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, s.ColumnCount).Select(i => s.GetString(i))));
        }

        return string.Join(';', rows);
    }

    public static byte[] Bytes(int seed, int length)
    {
        var b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    /// <summary>Opens the database (and the attached one) with the journal mode under test.</summary>
    public Connection Connect(Database d)
    {
        Connection c = d.Connect();
        if (Attached)
        {
            Run(c, $"ATTACH '{Other}' AS b");
            Run(c, "PRAGMA b.cache_size=" + CacheSize);
            Run(c, "PRAGMA b.journal_mode=" + Journal);
            Run(c, "PRAGMA b.synchronous=" + (int)Sync);
        }

        if (Journal != JournalMode.Delete)
        {
            Run(c, "PRAGMA main.journal_mode=" + Journal);
        }

        return c;
    }

    public MemoryVfs Create(Action<Connection> setup)
    {
        var vfs = new MemoryVfs();
        using Database d = Database.Open(Main, Options(vfs));
        using Connection c = Connect(d);
        setup(c);
        return vfs;
    }

    public static MemoryVfs Clone(IVfs from)
    {
        var to = new MemoryVfs();
        foreach (string name in new[] { Main, Main + "-journal", Main + "-wal", Other, Other + "-journal", Other + "-wal" })
        {
            if (from.Access(name, AccessMode.Exists))
            {
                to.Import(name, Pager.Kit.ReadFile(from, name));
            }
        }

        return to;
    }

    /// <summary>The database file with the content of its free-list leaf pages blanked.</summary>
    // An encrypted database is compared in plain text: its journal holds each original under a new random IV.
    internal byte[] Masked(IVfs vfs, string name, HashSet<uint> leaves, int key)
    {
        byte[] b = Encrypted ? Plain(vfs, name, leaves, key) : Pager.Kit.ReadFile(vfs, name);
        foreach (uint leaf in leaves)
        {
            long at = (long)(leaf - 1) * PageSize;
            if (at + PageSize <= b.Length)
            {
                Array.Clear(b, (int)at, PageSize);
            }
        }

        return b;
    }

    private static MemoryVfs Copy(IVfs from, string name)
    {
        var to = new MemoryVfs();
        foreach (string file in new[] { name, name + "-journal", name + "-wal" })
        {
            if (from.Access(file, AccessMode.Exists))
            {
                to.Import(file, Pager.Kit.ReadFile(from, file));
            }
        }

        return to;
    }

    private byte[] Plain(IVfs vfs, string name, HashSet<uint> leaves, int key)
    {
        var b = new byte[Pager.Kit.ReadFile(vfs, name).Length];
        using PagerClass p = PagerClass.Open(Copy(vfs, name), name, PagerOptions(key));
        p.BeginReadSync();
        for (uint n = 1; n <= b.Length / PageSize; n++)
        {
            if (n <= p.PageCount && !leaves.Contains(n))
            {
                using var page = new Lease(p, n);
                page.Data.CopyTo(b, (long)(n - 1) * PageSize);
            }
        }

        p.EndReadSync();
        return b;
    }

    internal PagerOptions PagerOptions(int key) => new()
    {
        PageSize = PageSize,
        CacheSize = CacheSize,
        JournalMode = Journal,
        Synchronous = Sync,
        Key = Encrypted ? Storage.Crypto.CipherKey.FromRawKey(Key(key)) : null,
    };

    internal HashSet<uint> FreeLeaves(IVfs vfs, string name, int key)
    {
        var leaves = new HashSet<uint>();
        using PagerClass p = PagerClass.Open(Copy(vfs, name), name, PagerOptions(key));
        p.BeginReadSync();
        uint trunk;
        using (var one = new Lease(p, 1))
        {
            trunk = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(one.Data.AsSpan(32));
        }

        while (trunk != 0)
        {
            using var t = new Lease(p, trunk);
            uint n = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(t.Data.AsSpan(4));
            for (int i = 0; i < n; i++)
            {
                leaves.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(t.Data.AsSpan(8 + (4 * i))));
            }

            trunk = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(t.Data);
        }

        p.EndReadSync();
        return leaves;
    }

    private readonly struct Lease(PagerClass pager, uint page) : IDisposable
    {
        private readonly PageFrame _frame = pager.GetSync(page);

        public byte[] Data => _frame.Data;

        public void Dispose() => pager.Release(_frame);
    }

    /// <summary>One database state: what the files must compare equal to.</summary>
    public sealed class State
    {
        public required List<(string Name, byte[] Bytes, HashSet<uint> Leaves)> Files { get; init; }

        public required string Rows { get; init; }

        public int Key { get; init; } = 1;
    }

    public State Capture(IVfs vfs, int key = 1)
    {
        var files = new List<(string, byte[], HashSet<uint>)>();
        foreach (string name in Attached ? new[] { Main, Other } : [Main])
        {
            HashSet<uint> leaves = FreeLeaves(vfs, name, key);
            // in WAL mode the database file is behind the log, so only the rows are compared
            if (Journal != JournalMode.Wal)
            {
                files.Add((name, Masked(vfs, name, leaves, key), leaves));
            }
        }

        return new State { Files = files, Rows = Rows(Clone(vfs), key), Key = key };
    }

    /// <summary>Recovers the files by opening them, checks integrity and returns every row (as a digest).</summary>
    public string Rows(MemoryVfs vfs, int key)
    {
        using Database d = Database.Open(Main, Options(vfs, key));
        using Connection c = d.Connect();
        if (Attached)
        {
            Run(c, $"ATTACH '{Other}' AS b");
        }

        var all = new StringBuilder();
        foreach (string schema in Attached ? new[] { "main", "b" } : ["main"])
        {
            Assert.Equal("ok", Read(c, $"PRAGMA {schema}.integrity_check"));
            foreach (string table in Read(c, $"SELECT name FROM {schema}.sqlite_schema WHERE type='table' ORDER BY name").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                using Statement s = c.Prepare($"SELECT rowid,* FROM {schema}.{table} ORDER BY rowid");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int rows = 0;
                while (s.Step())
                {
                    rows++;
                    for (int i = 0; i < s.ColumnCount; i++)
                    {
                        hash.AppendData(s.GetBlob(i).ToArray());
                        hash.AppendData([0]);
                    }
                }

                all.Append(schema).Append('.').Append(table).Append(':').Append(rows).Append(':').Append(Convert.ToHexString(hash.GetHashAndReset())[..16]).Append(';');
            }
        }

        return all.ToString();
    }

    /// <summary>Recovers one crash image and requires it to be one of the two states.</summary>
    public State Check(Func<MemoryVfs> files, State before, State after, string what)
    {
        State? matched = null;
        var why = new StringBuilder();
        foreach (State want in before.Key == after.Key ? new[] { before, after } : [before, after])
        {
            MemoryVfs m = files();
            string rows;
            try
            {
                rows = Rows(m, want.Key);
            }
            catch (OneLiteException e) when (before.Key != after.Key)
            {
                why.Append(e.Message).Append(". ");
                continue;
            }
            catch (Exception e)
            {
                Assert.Fail($"{what}: {e.Message} {(e as OneLiteException)?.Detail}");
                throw;
            }

            bool same = rows == want.Rows;
            foreach ((string name, byte[] bytes, HashSet<uint> leaves) in want.Files)
            {
                byte[] got = Masked(m, name, leaves, want.Key);
                if (!got.AsSpan().SequenceEqual(bytes))
                {
                    why.Append(name).Append(": ").Append(Pager.Kit.Describe(got, bytes)).Append(". ");
                    same = false;
                }
            }

            if (same)
            {
                matched = want;
                break;
            }
        }

        Assert.True(matched is not null, $"{what}: neither the state before nor the state after ({why})");
        return matched!;
    }

    // A torn sector of a database file in WAL mode keeps its old bytes where the write did not arrive (powersafe overwrite, which the pager
    // assumes as the reference does); a rollback journal must survive random bytes there.
    public IEnumerable<CrashPolicy> Policies(ulong seed)
    {
        yield return CrashPolicy.KeepAll;
        yield return CrashPolicy.DropUnsynced;
        yield return new CrashPolicy { Seed = seed, Reorder = true };
        yield return new CrashPolicy { Seed = seed + 1, Reorder = false, TearSectors = true, TornFill = Journal == JournalMode.Wal ? TornFill.Keep : TornFill.Random };
    }

    /// <summary>Runs <paramref name="work"/> over a copy of <paramref name="start"/> and stops it after every storage call.</summary>
    public void Sweep(MemoryVfs start, Action<Connection> work, int keyAfter = 1, Action<Connection>? finish = null)
    {
        State before = Capture(start);
        MemoryVfs disk = Clone(start);
        var fault = new FaultVfs(disk, new FaultOptions { SectorSize = 512 });
        long committed;
        using (Database d = Database.Open(Main, Options(fault)))
        using (Connection c = Connect(d))
        {
            work(c);
            if (finish is not null)
            {
                finish(c);
            }

            committed = fault.OpCount;
        }

        State after = Capture(disk, keyAfter);
        long points = fault.OpCount;
        for (long k = 0; k <= points; k++)
        {
            ulong n = 0;
            foreach (CrashPolicy policy in Policies((ulong)k + 1))
            {
                string what = $"crash after {k} of {points} calls ({(k > 0 && k <= fault.Ops.Count ? fault.Ops[(int)k - 1].ToString() : "none")}), policy {n++}";
                State got = Check(fault.CrashImage(k, policy).ToMemoryVfs, before, after, what);
                if (k >= committed && Sync == SynchronousMode.Full)
                {
                    Assert.True(got.Rows == after.Rows, what + ": an acknowledged commit is lost");
                }
            }
        }
    }
}
