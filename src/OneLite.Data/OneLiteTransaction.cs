using System.Data;
using System.Data.Common;

namespace RecursiveAI.OneLite.Data;

/// <summary>
/// A transaction on a <see cref="OneLiteConnection"/>. Disposing it without committing rolls it back.
/// <para>
/// The database can end the transaction by itself (a cancelled write, an I/O error, <c>INSERT OR ROLLBACK</c>, <c>RAISE(ROLLBACK)</c>), and so can a
/// <c>ROLLBACK</c> or <c>COMMIT</c> run as a command. After that, commands on the connection and <see cref="Commit"/> throw
/// <see cref="InvalidOperationException"/> until the transaction is rolled back or disposed; <see cref="Rollback"/> only closes the object.
/// </para>
/// </summary>
public sealed class OneLiteTransaction : DbTransaction
{
    private readonly OneLiteConnection _connection;
    private readonly IsolationLevel _level;
    private bool _completed;
    private bool _ended;

    internal OneLiteTransaction(OneLiteConnection connection, IsolationLevel level)
    {
        _connection = connection;
        _level = level;
    }

    /// <inheritdoc />
    protected override DbConnection? DbConnection => _completed ? null : _connection;

    /// <inheritdoc />
    public override IsolationLevel IsolationLevel => _level == IsolationLevel.Unspecified ? IsolationLevel.Serializable : _level;

    // True once the transaction is over without this object having committed it: the engine is back in autocommit mode (c3ref
    // sqlite3_get_autocommit), or the object was rolled back. Remembered, and checked before every statement, so no later BEGIN can pass for it.
    internal bool Ended => _ended || (!_completed && (_ended = _connection.Engine.AutoCommit));

    internal static InvalidOperationException Over() => new("This OneLiteTransaction has completed; it is no longer usable.");

    private void ThrowIfEnded()
    {
        if (Ended)
        {
            throw Over();
        }
    }

    internal void Begin(bool deferred)
    {
        try
        {
            Run(_connection.Engine, deferred ? "BEGIN DEFERRED" : "BEGIN IMMEDIATE");
        }
        catch (OneLiteException e)
        {
            throw new OneLiteDataException(e);
        }

        _connection.SetTransaction(this);
    }

    private static void Run(Connection c, string sql)
    {
        using Statement st = c.Prepare(sql);
        while (st.Step())
        {
        }
    }

    private static async Task RunAsync(Connection c, string sql, CancellationToken ct)
    {
        await using Statement st = await c.PrepareAsync(sql, ct).ConfigureAwait(false);
        while (await st.StepAsync(ct).ConfigureAwait(false))
        {
        }
    }

    private void CheckOpen() => ObjectDisposedException.ThrowIf(_completed, this);

    /// <inheritdoc />
    public override void Commit()
    {
        CheckOpen();
        ThrowIfEnded();
        try
        {
            Run(_connection.Engine, "COMMIT");
        }
        catch (OneLiteException e)
        {
            throw new OneLiteDataException(e);
        }

        Complete();
    }

    /// <inheritdoc />
    public override async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        CheckOpen();
        ThrowIfEnded();
        try
        {
            await RunAsync(_connection.Engine, "COMMIT", cancellationToken).ConfigureAwait(false);
        }
        catch (OneLiteException e)
        {
            throw new OneLiteDataException(e);
        }

        Complete();
    }

    /// <inheritdoc />
    public override void Rollback()
    {
        CheckOpen();
        if (!Ended)
        {
            try
            {
                Run(_connection.Engine, "ROLLBACK");
            }
            catch (OneLiteException e)
            {
                throw new OneLiteDataException(e);
            }
        }

        _ended = true;
        Complete();
    }

    /// <inheritdoc />
    public override async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        CheckOpen();
        if (!Ended)
        {
            try
            {
                await RunAsync(_connection.Engine, "ROLLBACK", cancellationToken).ConfigureAwait(false);
            }
            catch (OneLiteException e)
            {
                throw new OneLiteDataException(e);
            }
        }

        _ended = true;
        Complete();
    }

    private void Complete()
    {
        _completed = true;
        _connection.SetTransaction(null);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_completed)
        {
            if (_connection.State == ConnectionState.Open && !_connection.Engine.AutoCommit)
            {
                try
                {
                    Run(_connection.Engine, "ROLLBACK");
                }
                catch (OneLiteException)
                {
                    // Disposing must not throw; the connection drops its locks when it closes.
                }
            }

            _ended = true;
            Complete();
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (!_completed)
        {
            if (_connection.State == ConnectionState.Open && !_connection.Engine.AutoCommit)
            {
                try
                {
                    await RunAsync(_connection.Engine, "ROLLBACK", CancellationToken.None).ConfigureAwait(false);
                }
                catch (OneLiteException)
                {
                    // As in Dispose.
                }
            }

            _ended = true;
            Complete();
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
