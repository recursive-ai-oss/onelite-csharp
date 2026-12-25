namespace RecursiveAI.OneLite;

/// <summary>Runs queries on one connection, for both the database's own connection and a write transaction. The caller holds whatever lock protects the connection.</summary>
internal static class Runner
{
    private static Statement Prepare(Connection c, in Query q) => Setup(c.Prepare(q.Sql), q);

    private static async ValueTask<Statement> PrepareAsync(Connection c, Query q, CancellationToken ct)
        => Setup(await c.PrepareAsync(q.Sql, ct).ConfigureAwait(false), q);

    private static Statement Setup(Statement st, in Query q)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(st.Tail.Replace(';', ' ')))
            {
                throw new ArgumentException("an interpolated query runs one statement; use ExecuteScript for several");
            }

            for (int i = 0; i < q.Args.Length; i++)
            {
                st.Bind(i + 1, q.Args[i]);
            }

            q.Binder?.Invoke(st);
            return st;
        }
        catch
        {
            st.Dispose();
            throw;
        }
    }

    internal static async ValueTask<List<T>> QueryAsync<T>(Connection c, Query q, CancellationToken ct)
    {
        await using Statement st = await PrepareAsync(c, q, ct).ConfigureAwait(false);
        var list = new List<T>();
        Func<Statement, T>? read = null;
        while (await st.StepAsync(ct).ConfigureAwait(false))
        {
            read ??= RowAccess.Reader<T>(st);
            list.Add(read(st));
            ct.ThrowIfCancellationRequested();
        }

        return list;
    }

    internal static List<T> Query<T>(Connection c, Query q)
    {
        using Statement st = Prepare(c, q);
        var list = new List<T>();
        Func<Statement, T>? read = null;
        while (st.Step())
        {
            read ??= RowAccess.Reader<T>(st);
            list.Add(read(st));
        }

        return list;
    }

    internal static async ValueTask<List<TRow>> QueryRowsAsync<TRow>(Connection c, Query q, Func<Statement, TRow> read, CancellationToken ct)
    {
        await using Statement st = await PrepareAsync(c, q, ct).ConfigureAwait(false);
        var list = new List<TRow>();
        while (await st.StepAsync(ct).ConfigureAwait(false))
        {
            list.Add(read(st));
        }

        return list;
    }

    internal static List<TRow> QueryRows<TRow>(Connection c, Query q, Func<Statement, TRow> read)
    {
        using Statement st = Prepare(c, q);
        var list = new List<TRow>();
        while (st.Step())
        {
            list.Add(read(st));
        }

        return list;
    }

    /// <summary>Reads rows whose first column is the rowid and whose other columns map to T, into a dictionary keyed by rowid.</summary>
    internal static async ValueTask FetchAsync<T>(Connection c, Query q, Dictionary<long, T> into, CancellationToken ct)
    {
        await using Statement st = await PrepareAsync(c, q, ct).ConfigureAwait(false);
        Func<Statement, T>? read = null;
        while (await st.StepAsync(ct).ConfigureAwait(false))
        {
            read ??= RowAccess.Reader<T>(st);
            into[st.GetFieldValue<long>(0)] = read(st);
        }
    }

    internal static void Fetch<T>(Connection c, Query q, Dictionary<long, T> into)
    {
        using Statement st = Prepare(c, q);
        Func<Statement, T>? read = null;
        while (st.Step())
        {
            read ??= RowAccess.Reader<T>(st);
            into[st.GetFieldValue<long>(0)] = read(st);
        }
    }

    internal static async ValueTask<(long Changes, long LastRowId)> ExecuteAsync(Connection c, Query q, CancellationToken ct)
    {
        await using Statement st = await PrepareAsync(c, q, ct).ConfigureAwait(false);
        while (await st.StepAsync(ct).ConfigureAwait(false))
        {
        }

        return (c.ChangesCount, c.LastInsertedRowid);
    }

    internal static (long Changes, long LastRowId) Execute(Connection c, Query q)
    {
        using Statement st = Prepare(c, q);
        while (st.Step())
        {
        }

        return (c.ChangesCount, c.LastInsertedRowid);
    }

    internal static async ValueTask<T?> ScalarAsync<T>(Connection c, Query q, CancellationToken ct)
    {
        await using Statement st = await PrepareAsync(c, q, ct).ConfigureAwait(false);
        return await st.StepAsync(ct).ConfigureAwait(false) ? ReadScalar<T>(st) : default;
    }

    internal static T? Scalar<T>(Connection c, Query q)
    {
        using Statement st = Prepare(c, q);
        return st.Step() ? ReadScalar<T>(st) : default;
    }

    // A NULL result is a null string, byte[] or Nullable (documented "or default"); GetFieldValue alone throws for string and byte[], as ADO.NET's does.
    // A non-nullable value type still throws InvalidCastException on NULL.
    internal static T? ReadScalar<T>(Statement st)
        => (typeof(T) == typeof(string) || typeof(T) == typeof(byte[])) && st.IsNull(0) ? default : st.GetFieldValue<T>(0);

    /// <summary>True if the text holds anything besides white space, semicolons and comments, that is, if there is another statement to run.</summary>
    internal static bool HasStatement(string sql)
    {
        for (int i = 0; i < sql.Length; i++)
        {
            if (char.IsWhiteSpace(sql[i]) || sql[i] == ';')
            {
                continue;
            }

            if (sql.AsSpan(i).StartsWith("--"))
            {
                i = sql.IndexOf('\n', i);
            }
            else if (sql.AsSpan(i).StartsWith("/*"))
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? -1 : end + 1;
            }
            else
            {
                return true;
            }

            if (i < 0)
            {
                break; // the comment runs to the end of the text
            }
        }

        return false;
    }

    // beforeEach runs before every statement; a write transaction uses it to stop a script whose transaction has ended part way.
    internal static async ValueTask ScriptAsync(Connection c, string sql, CancellationToken ct, Action? beforeEach = null)
    {
        string rest = sql;
        while (!string.IsNullOrWhiteSpace(rest))
        {
            if (beforeEach is not null && HasStatement(rest))
            {
                beforeEach();
            }

            await using Statement st = await c.PrepareAsync(rest, ct).ConfigureAwait(false);
            rest = st.Tail;
            while (await st.StepAsync(ct).ConfigureAwait(false))
            {
            }
        }
    }

    internal static void Script(Connection c, string sql, Action? beforeEach = null)
    {
        string rest = sql;
        while (!string.IsNullOrWhiteSpace(rest))
        {
            if (beforeEach is not null && HasStatement(rest))
            {
                beforeEach();
            }

            using Statement st = c.Prepare(rest);
            rest = st.Tail;
            while (st.Step())
            {
            }
        }
    }
}

/// <summary>Picks how a row becomes a <c>T</c>: the generated mapper, or the first column for a single-value type.</summary>
internal static class RowAccess
{
    internal static Func<Statement, T> Reader<T>(Statement st)
    {
        IRowMapper<T>? m = RowMappers.Find<T>();
        if (m is not null)
        {
            int[] ord = m.Resolve(st);
            return s => m.Read(s, ord);
        }

        if (typeof(T).IsValueType || typeof(T) == typeof(string) || typeof(T) == typeof(byte[]) || typeof(T) == typeof(object))
        {
            // a NULL is a null string or byte[] (as Scalar returns it); a value type that cannot hold NULL still throws
            return static s => Runner.ReadScalar<T>(s)!;
        }

        throw new InvalidOperationException($"{typeof(T)} has no row mapper: mark the type with [OneLiteRow] (the build then generates one)");
    }
}
