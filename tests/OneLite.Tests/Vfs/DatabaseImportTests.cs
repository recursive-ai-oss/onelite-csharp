using System.IO;
using System.Threading.Tasks;
using RecursiveAI.OneLite.Storage.Vfs;
using RecursiveAI.OneLite.Storage.Vfs.Browser;

namespace RecursiveAI.OneLite.Tests.Vfs;

/// <summary>DatabaseTransfer.ImportAsync never reports success for, or leaves behind, part of a database.</summary>
public sealed class DatabaseImportTests
{
    private static void Exec(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        while (s.Step())
        {
        }
    }

    private static byte[] Image(int rows, bool wal = false)
    {
        var mem = new MemoryVfs();
        using (Database d = Database.Open("s.db", new DatabaseOptions { Vfs = mem }))
        using (Connection c = d.Connect())
        {
            if (wal)
            {
                Exec(c, "PRAGMA journal_mode=wal");
            }

            Exec(c, "CREATE TABLE t(a, b)");
            Exec(c, $"INSERT INTO t SELECT value, zeroblob(3000) FROM generate_series(1, {rows})");
        }

        return mem.Export("s.db")!;
    }

    private static long Count(MemoryVfs vfs)
    {
        using Database d = Database.Open("d.db", new DatabaseOptions { Vfs = vfs });
        using Connection c = d.Connect();
        using (Statement check = c.Prepare("PRAGMA integrity_check"))
        {
            Assert.True(check.Step());
            Assert.Equal("ok", check.GetString(0));
        }

        using Statement s = c.Prepare("SELECT count(*) FROM t");
        Assert.True(s.Step());
        return s.GetInt64(0);
    }

    private static MemoryVfs Old()
    {
        var mem = new MemoryVfs();
        mem.Import("d.db", Image(3));
        return mem;
    }

    private static async Task Import(IVfs vfs, byte[] image, bool stream)
    {
        if (stream)
        {
            await DatabaseTransfer.ImportAsync(vfs, "d.db", new MemoryStream(image), TestContext.Current.CancellationToken);
        }
        else
        {
            await DatabaseTransfer.ImportAsync(vfs, "d.db", image, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(false, 4096)]
    [InlineData(true, 4096)]
    [InlineData(false, 100)]
    [InlineData(true, 100)]
    public async Task AnImageCutShortIsRejected(bool stream, int cut)
    {
        MemoryVfs target = Old();
        byte[] image = Image(40)[..^cut];
        OneLiteException e = await Assert.ThrowsAsync<OneLiteException>(() => Import(target, image, stream));
        Assert.Equal(ResultCode.NotADb, e.Code);
        if (stream)
        {
            // the old content was gone before the end of the stream showed the cut
            Assert.Empty(target.Export("d.db")!);
        }
        else
        {
            Assert.Equal(3, Count(target));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImagesThatAreWholeStillImport(bool stream)
    {
        byte[] whole = Image(40);
        byte[] longer = [.. whole, .. new byte[4096]];
        foreach (byte[] image in new[] { whole, longer, Image(40, wal: true) })
        {
            MemoryVfs target = Old();
            await Import(target, image, stream);
            Assert.Equal(40, Count(target));
        }

        // fileformat2: the header's page count means nothing when version-valid-for differs from the change counter
        byte[] stale = whole[..^4096];
        stale[95] ^= 1;
        MemoryVfs other = Old();
        await Import(other, stale, stream);
        Assert.Equal(stale.Length, other.Export("d.db")!.Length);
    }

    [Theory]
    [InlineData(false, FaultCall.Write)]
    [InlineData(true, FaultCall.Write)]
    [InlineData(false, FaultCall.Sync)]
    [InlineData(true, FaultCall.Sync)]
    public async Task AnImportThatFailsLeavesNoPartOfADatabase(bool stream, FaultCall call)
    {
        MemoryVfs target = Old();
        var fault = new FaultVfs(target);
        fault.AddRule(new FaultRule { Call = call, Nth = call == FaultCall.Write ? 2 : 1 });
        await Assert.ThrowsAnyAsync<Exception>(() => Import(fault, Image(60), stream));
        Assert.Empty(target.Export("d.db")!);
    }
}
