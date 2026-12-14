using System.Data.Common;
using Xunit;

namespace RecursiveAI.OneLite.Data.Tests;

/// <summary>A NULL result of <c>Scalar</c>/<c>ScalarAsync</c> is a null for every reference and nullable type; a non-nullable value type still throws.</summary>
public sealed class ScalarNullTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NullComesBackAsNullForEveryNullableType()
    {
        await using Database db = await Database.OpenAsync(":memory:", null, Ct);
        Assert.Null(await db.ScalarAsync<string>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<byte[]>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<long?>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<int?>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<double?>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<bool?>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<decimal?>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<DateTime?>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<DateTimeOffset?>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<Guid?>($"select null", Ct));
        Assert.Null(await db.ScalarAsync<Kind?>($"select null", Ct));

        Assert.Null(db.Scalar<string>($"select null"));
        Assert.Null(db.Scalar<byte[]>($"select null"));
        Assert.Null(db.Scalar<long?>($"select null"));
        Assert.Null(db.Scalar<int?>($"select null"));
        Assert.Null(db.Scalar<double?>($"select null"));
        Assert.Null(db.Scalar<bool?>($"select null"));
        Assert.Null(db.Scalar<decimal?>($"select null"));
        Assert.Null(db.Scalar<DateTime?>($"select null"));
        Assert.Null(db.Scalar<Guid?>($"select null"));
        Assert.Null(db.Scalar<Kind?>($"select null"));
    }

    [Fact]
    public async Task NonNullValuesAndEmptyResultsAreUnchanged()
    {
        await using Database db = await Database.OpenAsync(":memory:", null, Ct);
        Assert.Equal("a", await db.ScalarAsync<string>($"select 'a'", Ct));
        Assert.Equal([1, 2], await db.ScalarAsync<byte[]>($"select x'0102'", Ct));
        Assert.Equal(5L, await db.ScalarAsync<long?>($"select 5", Ct));
        Assert.Equal(Kind.Fancy, await db.ScalarAsync<Kind?>($"select 2", Ct));
        Assert.True(await db.ScalarAsync<bool?>($"select 1", Ct));

        // no row: default
        Assert.Null(await db.ScalarAsync<string>($"select 1 where 0", Ct));
        Assert.Null(await db.ScalarAsync<long?>($"select 1 where 0", Ct));
        Assert.Equal(0L, await db.ScalarAsync<long>($"select 1 where 0", Ct));
        Assert.Null(db.Scalar<string>($"select 1 where 0"));
    }

    [Fact]
    public async Task NullIntoANonNullableValueTypeStillThrows()
    {
        await using Database db = await Database.OpenAsync(":memory:", null, Ct);
        await Assert.ThrowsAsync<InvalidCastException>(async () => await db.ScalarAsync<long>($"select null", Ct));
        Assert.Throws<InvalidCastException>(() => db.Scalar<bool>($"select null"));
    }

    [Fact]
    public async Task WriteTransactionScalarAcceptsNull()
    {
        await using Database db = await Database.OpenAsync(":memory:", null, Ct);
        await db.WriteAsync(async tx =>
        {
            Assert.Null(await tx.ScalarAsync<string>($"select null", Ct));
            Assert.Null(await tx.ScalarAsync<long?>($"select null", Ct));
        }, Ct);
    }

    [Fact]
    public async Task AdoExecuteScalarReturnsDbNullForNull()
    {
        await using var c = new OneLiteConnection("Data Source=:memory:");
        await c.OpenAsync(Ct);
        await using DbCommand cmd = c.CreateCommand();
        cmd.CommandText = "select null";
        Assert.Equal(DBNull.Value, await cmd.ExecuteScalarAsync(Ct));
        Assert.Equal(DBNull.Value, cmd.ExecuteScalar());
        cmd.CommandText = "select 1 where 0";
        Assert.Null(await cmd.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task QueryOfASingleValueMapsNullToNull()
    {
        await using Database db = await Database.OpenAsync(":memory:", null, Ct);
        await db.ExecuteScriptAsync("create table v(i integer primary key, s text, b blob, n integer); insert into v values (1, 'a', x'01', 5), (2, null, null, null)", Ct);

        Assert.Equal(["a", null], await db.QueryAsync<string?>($"select s from v order by i", Ct));
        Assert.Equal(["a", null], db.Query<string?>($"select s from v order by i"));
        List<byte[]?> blobs = await db.QueryAsync<byte[]?>($"select b from v order by i", Ct);
        Assert.Equal([1], blobs[0]);
        Assert.Null(blobs[1]);
        Assert.Null(db.Query<byte[]?>($"select b from v order by i")[1]);
        Assert.Equal([5L, null], await db.QueryAsync<long?>($"select n from v order by i", Ct));
        Assert.Equal([5L, null], db.Query<long?>($"select n from v order by i"));

        // a value type that cannot hold NULL still fails
        await Assert.ThrowsAsync<InvalidCastException>(async () => await db.QueryAsync<long>($"select n from v order by i", Ct));
        await db.WriteAsync(async tx => Assert.Equal(["a", null], await tx.QueryAsync<string?>($"select s from v order by i", Ct)), Ct);
    }
}
