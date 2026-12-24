using Microsoft.Data.Sqlite;
using RecursiveAI.OneLite.SQLitePCLRaw;

namespace RecursiveAI.OneLite.SQLitePCLRaw.Tests;

// Files named in SQL from an in-memory connection through the adapter must be on disk.
[Collection("provider")]
public sealed class NamedFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onelite-named-" + Guid.NewGuid().ToString("N"));

    public NamedFileTests()
    {
        Directory.CreateDirectory(_dir);
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(SqliteConnection).TypeHandle);
        OneLiteBatteries.Init();
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private string P(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    private static object? Run(SqliteConnection c, string sql)
    {
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=named;Mode=Memory;Cache=Shared")]
    [InlineData("Data Source=file::memory:")]
    public void VacuumIntoAndAttachReachTheDisk(string connectionString)
    {
        using (var c = new SqliteConnection(connectionString))
        {
            c.Open();
            Run(c, "DROP TABLE IF EXISTS t; CREATE TABLE t(a); INSERT INTO t VALUES(1),(2)");
            Run(c, $"VACUUM INTO '{P("copy.db")}'");
            Run(c, $"ATTACH '{P("new.db")}' AS n; CREATE TABLE n.u(y); INSERT INTO n.u VALUES(7); DETACH n");
        }

        foreach ((string file, string query, long expected) in new[] { ("copy.db", "SELECT count(*) FROM t", 2L), ("new.db", "SELECT y FROM u", 7L) })
        {
            Assert.True(File.Exists(P(file)), file + " was not written");
            using var r = new SqliteConnection($"Data Source={P(file)};Pooling=False");
            r.Open();
            Assert.Equal("ok", Run(r, "PRAGMA integrity_check"));
            Assert.Equal(expected, Run(r, query));
        }
    }
}
