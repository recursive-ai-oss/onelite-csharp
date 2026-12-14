using Xunit;

namespace RecursiveAI.OneLite.Tests.Engine;

/// <summary><c>ClearBindings</c> is a no-op on a statement without parameters (c3ref clear_bindings) and sets every parameter to NULL otherwise.</summary>
public sealed class ClearBindingsTests
{
    [Fact]
    public void NoParametersIsANoOp()
    {
        using Database db = Database.Open(":memory:");
        using Connection c = db.Connect();
        using Statement s = c.Prepare("select 1");
        Assert.Equal(0, s.ParameterCount);
        s.ClearBindings();
        Assert.True(s.Step());
        Assert.Equal(1L, s.GetInt64(0));
        s.Reset();
        s.ClearBindings();
        Assert.True(s.Step());
    }

    [Fact]
    public void ParametersBecomeNull()
    {
        using Database db = Database.Open(":memory:");
        using Connection c = db.Connect();
        using Statement s = c.Prepare("select ?1, ?2");
        s.Bind(1, 5L);
        s.Bind(2, 6L);
        s.ClearBindings();
        Assert.True(s.Step());
        Assert.True(s.IsNull(0));
        Assert.True(s.IsNull(1));
    }
}
