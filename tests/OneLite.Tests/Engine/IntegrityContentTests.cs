using System.Collections.Generic;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary>PRAGMA integrity_check finds rows and index entries that do not match, in the reference's words.</summary>
public sealed class IntegrityContentTests
{
    private static string Run(Connection c, string sql)
    {
        using Statement s = c.Prepare(sql);
        var rows = new List<string>();
        while (s.Step())
        {
            rows.Add(s.ColumnCount == 0 ? "" : s.GetString(0) ?? "");
        }

        return string.Join(';', rows);
    }

    [Theory]
    [InlineData("DELETE FROM t WHERE a=20", "wrong # of entries in index tk", "wrong # of entries in index tk")]
    [InlineData("INSERT INTO t VALUES(30,5,1)", "wrong # of entries in index tk;row 3 missing from index tk", "wrong # of entries in index tk")]
    public void AnIndexThatDoesNotMatchItsTableIsReported(string whileHidden, string full, string quick)
    {
        var vfs = new RecursiveAI.OneLite.Storage.Vfs.MemoryVfs();
        using Database d = Database.Open("a.db", new DatabaseOptions { Vfs = vfs });
        using Connection c = d.Connect();
        Run(c, "CREATE TABLE t(a INTEGER PRIMARY KEY, k TEXT, n INT NOT NULL)");
        Run(c, "INSERT INTO t VALUES(10,'a',1),(20,'b',2)");
        Run(c, "CREATE INDEX tk ON t(k)");
        Run(c, "CREATE INDEX e ON t(lower(k)) WHERE n>100");
        Assert.Equal("ok", Run(c, "PRAGMA integrity_check"));
        Assert.Equal("ok", Run(c, "PRAGMA quick_check"));

        // hide one index from the schema while the table changes, then put it back
        Run(c, "PRAGMA writable_schema=ON");
        Run(c, "CREATE TABLE hidden(a,b,c,d,e)");
        Run(c, "INSERT INTO hidden SELECT * FROM sqlite_schema WHERE name='tk'");
        Run(c, "DELETE FROM sqlite_schema WHERE name='tk'");
        Run(c, "PRAGMA writable_schema=RESET");
        Run(c, whileHidden);
        Run(c, "PRAGMA writable_schema=ON");
        Run(c, "INSERT INTO sqlite_schema SELECT * FROM hidden");
        Run(c, "PRAGMA writable_schema=RESET");

        Assert.Equal(full, Run(c, "PRAGMA integrity_check"));
        Assert.Equal(quick, Run(c, "PRAGMA quick_check"));
    }
}
