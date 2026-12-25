using System.Linq;

namespace RecursiveAI.OneLite.Data;

/// <summary>Hands a reader its statements one at a time, prepared and with parameters bound.</summary>
internal abstract class StatementSource
{
    /// <summary>The next statement, or null when there is none.</summary>
    internal abstract Statement? Next();

    /// <summary>True once the transaction the statements belong to was rolled back or ended, so none of those left may run.</summary>
    internal abstract bool TransactionEnded { get; }

    /// <summary>As <see cref="Next"/>, awaiting the VFS for the I/O of loading the schema.</summary>
    internal abstract ValueTask<Statement?> NextAsync(CancellationToken ct);
}

/// <summary>The statements of one command's text.</summary>
internal sealed class CommandSource(OneLiteConnection connection, OneLiteTransaction? given, string text, OneLiteParameterCollection parameters) : StatementSource
{
    // The transaction that was open when the command was executed: its statements belong to it, also when the command names none.
    private readonly OneLiteTransaction? _transaction = connection.CurrentTransaction;
    private string _rest = text;

    internal override bool TransactionEnded => _transaction?.Ended ?? false;

    // Run outside the ended transaction, a statement would be saved on its own. The messages are those of Microsoft.Data.Sqlite.
    private void Guard()
    {
        if (TransactionEnded && Runner.HasStatement(_rest))
        {
            throw given is null
                ? new InvalidOperationException("Execute requires the command to have a transaction object when the connection assigned to the command is " +
                    "in a pending local transaction.  The Transaction property of the command has not been initialized.")
                : OneLiteTransaction.Over();
        }
    }

    internal override Statement? Next()
    {
        if (string.IsNullOrWhiteSpace(_rest))
        {
            return null;
        }

        Guard();
        return Bind(connection.Engine.Prepare(_rest));
    }

    internal override async ValueTask<Statement?> NextAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_rest))
        {
            return null;
        }

        Guard();
        return Bind(await connection.Engine.PrepareAsync(_rest, ct).ConfigureAwait(false));
    }

    private Statement Bind(Statement st)
    {
        _rest = st.Tail;
        try
        {
            var missing = new List<string>();
            parameters.BindTo(st, missing);
            if (missing.Count > 0)
            {
                throw new InvalidOperationException("Must add values for the following parameters: " + string.Join(", ", missing));
            }
        }
        catch
        {
            st.Dispose();
            throw;
        }

        return st;
    }
}

/// <summary>The statements of several commands, in order.</summary>
internal sealed class ChainSource(IReadOnlyList<StatementSource> parts) : StatementSource
{
    private int _at;

    internal override bool TransactionEnded => parts.Any(static p => p.TransactionEnded);

    internal override Statement? Next()
    {
        while (_at < parts.Count)
        {
            Statement? st = parts[_at].Next();
            if (st is not null)
            {
                return st;
            }

            _at++;
        }

        return null;
    }

    internal override async ValueTask<Statement?> NextAsync(CancellationToken ct)
    {
        while (_at < parts.Count)
        {
            Statement? st = await parts[_at].NextAsync(ct).ConfigureAwait(false);
            if (st is not null)
            {
                return st;
            }

            _at++;
        }

        return null;
    }
}
