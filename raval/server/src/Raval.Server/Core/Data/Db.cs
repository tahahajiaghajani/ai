using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.Core.Resources;

namespace Raval.Core.Data;

/// <summary>
/// The database: one pooled NpgsqlDataSource for the process. Use <see cref="Tx{T}"/> for writes that must be
/// atomic and Dapper extension methods on the opened connection for queries (snake_case columns map to
/// PascalCase properties; jsonb maps to JsonNode, see DapperConfig).
/// <para>
/// A transaction holds one pooled connection, and often row locks (a numbering counter, the case being advanced),
/// until it commits. Code it calls must never wait for a second connection from the same pool: once the other
/// connections are held by transactions waiting for the same lock, the holder never gets one and every request
/// stalls until the pool timeout fails it (hold-and-wait). So while <see cref="Tx{T}"/> runs, the single-statement
/// helpers (<see cref="Query{T}"/>, <see cref="One{T}"/>, <see cref="Scalar{T}"/>, <see cref="Exec"/>,
/// <see cref="Rows"/>) called on the same async flow run on the transaction's connection — they also see what it
/// wrote — and <see cref="Use{T}"/> lends that connection to code with several statements. <see cref="OpenAsync"/>
/// hands out a connection of its own: inside a transaction it is refused under <see cref="StrictNesting"/> (Debug
/// builds, tests) and logged with its stack otherwise. Caches store what they read through <see cref="AfterCommit"/>,
/// so a value read from a transaction's own uncommitted writes is never kept when the transaction rolls back.
/// </para>
/// </summary>
public sealed class Db : IAsyncDisposable
{
    public NpgsqlDataSource Source { get; }
    public string ConnectionString { get; }
    private readonly ILogger? _log;

    /// <summary>A connection asked from the pool while a transaction of the same flow holds one throws instead of
    /// being logged (Debug builds and tests).</summary>
#if DEBUG
    public static bool StrictNesting { get; set; } = true;
#else
    public static bool StrictNesting { get; set; }
#endif

    /// <summary>The transaction <see cref="Tx{T}"/> keeps open on an async flow.</summary>
    private sealed class Ambient(Db owner, NpgsqlTransaction tx, Ambient? outer)
    {
        public Db Owner { get; } = owner;
        public NpgsqlTransaction Tx { get; } = tx;
        public NpgsqlConnection Connection { get; } = tx.Connection!;
        public Ambient? Outer { get; } = outer;
        public volatile bool Open = true;
        public List<Action>? OnCommit;
    }

    private static readonly AsyncLocal<Ambient?> Current = new();
    private static readonly ConcurrentDictionary<string, byte> Reported = new();

    public Db(RavalOptions options, HardwareProfile profile, ILogger<Db>? log = null)
    {
        DapperConfig.EnsureConfigured();
        ConnectionString = BuildConnectionString(options, profile.DbPoolSize);
        var b = new NpgsqlDataSourceBuilder(ConnectionString);
        b.EnableDynamicJson();
        Source = b.Build();
        _log = log;
    }

    /// <summary>For tests and tools that have a connection string already.</summary>
    public Db(string connectionString)
    {
        DapperConfig.EnsureConfigured();
        ConnectionString = connectionString;
        var b = new NpgsqlDataSourceBuilder(connectionString);
        b.EnableDynamicJson();
        Source = b.Build();
    }

    public static string BuildConnectionString(RavalOptions o, int poolSize)
    {
        var cs = new NpgsqlConnectionStringBuilder
        {
            Host = o.Db.Host,
            Port = o.Db.Port,
            Database = o.Db.Database,
            Username = o.Db.Username,
            Password = o.Db.Password,
            MaxPoolSize = o.Db.MaxPoolSize > 0 ? o.Db.MaxPoolSize : Math.Max(poolSize, 10),
            MinPoolSize = 2,
            Timeout = 15,
            CommandTimeout = 60,
            ApplicationName = "raval",
            Multiplexing = false,
            KeepAlive = 30,
            ConnectionIdleLifetime = 120,
            NoResetOnClose = false,
        };
        return cs.ConnectionString;
    }

    /// <summary>The transaction of this database open on the current async flow, when its connection is free for one more statement.</summary>
    private Ambient? Joined()
    {
        for (var a = Current.Value; a is not null; a = a.Outer)
        {
            if (!a.Open || !ReferenceEquals(a.Owner, this)) continue;
            // work forked off the transaction's flow while one of its statements still runs takes a connection of its own
            return (a.Connection.FullState & (ConnectionState.Executing | ConnectionState.Fetching)) == 0 ? a : null;
        }
        return null;
    }

    private bool HoldsConnection()
    {
        for (var a = Current.Value; a is not null; a = a.Outer)
            if (a.Open && ReferenceEquals(a.Owner, this)) return true;
        return false;
    }

    /// <summary>Whether a transaction of this database is open on the current async flow.</summary>
    public bool InTransaction => Joined() is not null;

    /// <summary>A connection of its own from the pool (the caller disposes it). Inside a transaction of the same flow
    /// that is a hold-and-wait: refused under <see cref="StrictNesting"/>, logged once per call site otherwise — use the
    /// helpers or <see cref="Use{T}"/>, which run on the transaction's connection.</summary>
    public async Task<NpgsqlConnection> OpenAsync(CancellationToken ct = default)
    {
        if (HoldsConnection()) Nested();
        return await Source.OpenConnectionAsync(ct);
    }

    private void Nested()
    {
        const string message = "a second pooled connection was asked for while a transaction of the same flow holds one (hold-and-wait on the pool)";
        if (StrictNesting) throw new InvalidOperationException(message + "; run the statement on the transaction (Db helpers, Db.Use or its NpgsqlTransaction).");
        var stack = new System.Diagnostics.StackTrace(2, false).ToString();
        if (Reported.Count < 256 && Reported.TryAdd(stack, 0)) _log?.LogWarning("{Message}:\n{Stack}", message, stack);
    }

    /// <summary>Runs <paramref name="work"/> on the transaction's connection when one is open on this flow, else on a
    /// connection of its own from the pool (its statements then commit one by one).</summary>
    public async Task<T> Use<T>(Func<NpgsqlConnection, Task<T>> work, CancellationToken ct = default)
    {
        if (Joined() is { } a) return await work(a.Connection);
        await using var c = await OpenAsync(ct);
        return await work(c);
    }

    /// <summary>Runs <paramref name="action"/> once what the current flow read is committed: at once outside a
    /// transaction, after the commit of the open one — never after a rollback.</summary>
    public void AfterCommit(Action action)
    {
        if (Joined() is { } a)
            lock (a) (a.OnCommit ??= []).Add(action);
        else action();
    }

    /// <summary>Runs <paramref name="work"/> in a READ COMMITTED transaction and commits it.</summary>
    public async Task<T> Tx<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken ct = default,
        IsolationLevel isolation = IsolationLevel.ReadCommitted)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(isolation, ct);
        var scope = new Ambient(this, tx, Current.Value);
        Current.Value = scope;
        T result;
        try
        {
            result = await work(c, tx);
            await tx.CommitAsync(ct);
        }
        finally
        {
            scope.Open = false;
            Current.Value = scope.Outer;
        }
        List<Action>? committed;
        lock (scope) committed = scope.OnCommit;
        if (committed is not null) foreach (var action in committed) action();
        return result;
    }

    public Task Tx(Func<NpgsqlConnection, NpgsqlTransaction, Task> work, CancellationToken ct = default) =>
        Tx<bool>(async (c, t) => { await work(c, t); return true; }, ct);

    /// <summary>Runs <paramref name="work"/> with a transaction opened by hand (a read-only search, a dry run that rolls
    /// back) as this flow's transaction: what it calls runs its statements on that connection instead of waiting for a
    /// second one from the pool. Caches keep nothing read inside it (its caller decides whether it commits).</summary>
    public async Task<T> Within<T>(NpgsqlTransaction tx, Func<Task<T>> work)
    {
        var scope = new Ambient(this, tx, Current.Value);
        Current.Value = scope;
        try { return await work(); }
        finally
        {
            scope.Open = false;
            Current.Value = scope.Outer;
        }
    }

    public async Task<IEnumerable<T>> Query<T>(string sql, object? args = null, CancellationToken ct = default)
    {
        if (Joined() is { } a) return await a.Connection.QueryAsync<T>(a.Tx.Cmd(sql, args, ct));
        await using var c = await OpenAsync(ct);
        return await c.QueryAsync<T>(new CommandDefinition(sql, args, cancellationToken: ct));
    }

    public async Task<T?> One<T>(string sql, object? args = null, CancellationToken ct = default)
    {
        if (Joined() is { } a) return await a.Connection.QueryFirstOrDefaultAsync<T>(a.Tx.Cmd(sql, args, ct));
        await using var c = await OpenAsync(ct);
        return await c.QueryFirstOrDefaultAsync<T>(new CommandDefinition(sql, args, cancellationToken: ct));
    }

    public async Task<T?> Scalar<T>(string sql, object? args = null, CancellationToken ct = default)
    {
        if (Joined() is { } a) return await a.Connection.ExecuteScalarAsync<T>(a.Tx.Cmd(sql, args, ct));
        await using var c = await OpenAsync(ct);
        return await c.ExecuteScalarAsync<T>(new CommandDefinition(sql, args, cancellationToken: ct));
    }

    public async Task<int> Exec(string sql, object? args = null, CancellationToken ct = default)
    {
        if (Joined() is { } a) return await a.Connection.ExecuteAsync(a.Tx.Cmd(sql, args, ct));
        await using var c = await OpenAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition(sql, args, cancellationToken: ct));
    }

    /// <summary>Rows as JSON objects with camelCase keys; jsonb columns are parsed (for API responses of ad-hoc queries).</summary>
    public async Task<List<JsonObject>> Rows(string sql, object? args = null, CancellationToken ct = default)
    {
        if (Joined() is { } a) return await ReadRows(a.Connection, a.Tx, sql, args, ct);
        await using var c = await OpenAsync(ct);
        return await ReadRows(c, null, sql, args, ct);
    }

    private static async Task<List<JsonObject>> ReadRows(NpgsqlConnection c, NpgsqlTransaction? tx, string sql, object? args, CancellationToken ct)
    {
        await using var r = (System.Data.Common.DbDataReader)await c.ExecuteReaderAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
        var list = new List<JsonObject>();
        var names = Enumerable.Range(0, r.FieldCount).Select(i => Http.SnakeToCamel.Instance.ConvertName(r.GetName(i))).ToArray();
        var types = Enumerable.Range(0, r.FieldCount).Select(i => r.GetDataTypeName(i)).ToArray();
        while (await r.ReadAsync(ct))
        {
            var o = new JsonObject();
            for (var i = 0; i < r.FieldCount; i++)
            {
                if (await r.IsDBNullAsync(i, ct)) { o[names[i]] = null; continue; }
                o[names[i]] = types[i] is "jsonb" or "json"
                    ? JsonNode.Parse(r.GetString(i))
                    : JsonSerializer.SerializeToNode(r.GetValue(i), Http.Json.Options);
            }
            list.Add(o);
        }
        return list;
    }

    public async Task<JsonObject?> Row(string sql, object? args = null, CancellationToken ct = default) =>
        (await Rows(sql, args, ct)).FirstOrDefault();

    public ValueTask DisposeAsync() => Source.DisposeAsync();
}

public static class DbExtensions
{
    /// <summary>Dapper CommandDefinition bound to a transaction.</summary>
    public static CommandDefinition Cmd(this NpgsqlTransaction tx, string sql, object? args = null, CancellationToken ct = default) =>
        new(sql, args, tx, cancellationToken: ct);
}
