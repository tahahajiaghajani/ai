using System.Collections.Concurrent;
using System.Data;
using System.Runtime.ExceptionServices;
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
/// <para>
/// A connection runs one statement at a time, and work forked inside a transaction (Task.WhenAll of helpers, Task.Run,
/// a call not awaited at once) inherits the transaction. The helpers and <see cref="Use{T}"/> therefore take turns on
/// its connection: forked work waits for its turn instead of colliding with a statement in progress or asking the pool
/// for a second connection. A Use callback has the connection to itself until it returns (what it starts takes turns
/// within it), so it must not wait for work forked outside it that needs the connection. Statements the transaction's
/// code runs directly on its connection (the <c>c</c>/<c>tx</c> of Tx, the connection a Use callback gets) take no
/// turn: that code must not run them while work it forked may run its own. The transaction waits for the turn in
/// progress before it commits or rolls back; forked work that asks later runs outside it, on a connection of its own.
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

    /// <summary>The transaction <see cref="Tx{T}"/> or <see cref="Within{T}"/> keeps open on an async flow.</summary>
    private sealed class Ambient(Db owner, NpgsqlTransaction tx, Ambient? outer)
    {
        public Db Owner { get; } = owner;
        public NpgsqlTransaction Tx { get; } = tx;
        public NpgsqlConnection Connection { get; } = tx.Connection!;
        public Ambient? Outer { get; } = outer;
        /// <summary>Statements run on its connection (until the transaction's own work returned).</summary>
        public volatile bool Open = true;
        /// <summary>What <see cref="AfterCommit"/> deferred to its commit.</summary>
        public AfterCommitWork Work { get; } = new();
        /// <summary>Turns on the connection: one helper statement or one Use callback at a time.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    /// <summary>The transaction's connection lent to a <see cref="Use{T}"/> callback: what the callback's flow (and work
    /// forked off it) runs there takes turns at this gate.</summary>
    private sealed class Lease(Ambient ambient, Lease? outer)
    {
        public Ambient Ambient { get; } = ambient;
        public Lease? Outer { get; } = outer;
        public volatile bool Active = true;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private static readonly AsyncLocal<Ambient?> Current = new();
    private static readonly AsyncLocal<Lease?> Lent = new();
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

    /// <summary>The transaction of this database open on the current async flow.</summary>
    private Ambient? Joined()
    {
        for (var a = Current.Value; a is not null; a = a.Outer)
            if (a.Open && ReferenceEquals(a.Owner, this)) return a;
        return null;
    }

    /// <summary>Whether a transaction of this database is open on the current async flow.</summary>
    public bool InTransaction => Joined() is not null;

    /// <summary>Waits for this flow's turn on the transaction's connection: within the innermost Use callback of this flow
    /// that lent it, else at the transaction's own gate. Null when the transaction ended while this waited.</summary>
    private static async Task<SemaphoreSlim?> Turn(Ambient a, CancellationToken ct)
    {
        while (true)
        {
            Lease? lease = null;
            for (var l = Lent.Value; l is not null; l = l.Outer)
                if (l.Active && ReferenceEquals(l.Ambient, a)) { lease = l; break; }
            var gate = lease?.Gate ?? a.Gate;
            await gate.WaitAsync(ct);
            if (!a.Open) { gate.Release(); return null; }
            if (lease is null || lease.Active) return gate;
            gate.Release(); // the callback that lent the connection returned meanwhile: the next turn is outside it
        }
    }

    /// <summary>A statement the transaction's own code runs directly is still on the connection (a reader it reads):
    /// no turn makes it free.</summary>
    private static bool Busy(NpgsqlConnection c) => (c.FullState & (ConnectionState.Executing | ConnectionState.Fetching)) != 0;

    /// <summary>Ends the transaction's turns: the turn in progress (work forked off it) finishes first, later ones run
    /// outside it.</summary>
    private static async Task Close(Ambient a)
    {
        if (!a.Open) return;
        await a.Gate.WaitAsync(CancellationToken.None);
        a.Open = false;
        a.Gate.Release();
    }

    /// <summary>One statement: on the transaction's connection in this flow's turn, else (no transaction, it ended while
    /// this waited, or its own code still reads on the connection) on a connection of its own.</summary>
    private async Task<T> Run<T>(Func<NpgsqlConnection, NpgsqlTransaction?, Task<T>> statement, CancellationToken ct)
    {
        if (Joined() is { } a && await Turn(a, ct) is { } gate)
        {
            try
            {
                if (!Busy(a.Connection)) return await statement(a.Connection, a.Tx);
            }
            finally { gate.Release(); }
        }
        await using var c = await OpenAsync(ct);
        return await statement(c, null);
    }

    /// <summary>A connection of its own from the pool (the caller disposes it). Inside a transaction of the same flow
    /// that is a hold-and-wait: refused under <see cref="StrictNesting"/>, logged once per call site otherwise — use the
    /// helpers or <see cref="Use{T}"/>, which run on the transaction's connection.</summary>
    public async Task<NpgsqlConnection> OpenAsync(CancellationToken ct = default)
    {
        if (Joined() is not null) Nested();
        return await Source.OpenConnectionAsync(ct);
    }

    private void Nested()
    {
        const string message = "a second pooled connection was asked for while a transaction of the same flow holds one (hold-and-wait on the pool)";
        if (StrictNesting) throw new InvalidOperationException(message + "; run the statement on the transaction (Db helpers, Db.Use or its NpgsqlTransaction).");
        var stack = new System.Diagnostics.StackTrace(2, false).ToString();
        if (Reported.Count < 256 && Reported.TryAdd(stack, 0)) _log?.LogWarning("{Message}:\n{Stack}", message, stack);
    }

    /// <summary>Runs <paramref name="work"/> on the transaction's connection when one is open on this flow (in this flow's
    /// turn: until it returns, statements of other flows wait), else on a connection of its own from the pool (its
    /// statements then commit one by one).</summary>
    public async Task<T> Use<T>(Func<NpgsqlConnection, Task<T>> work, CancellationToken ct = default)
    {
        if (Joined() is { } a && await Turn(a, ct) is { } gate)
        {
            if (!Busy(a.Connection))
            {
                var lease = new Lease(a, Lent.Value);
                Lent.Value = lease;
                try { return await work(a.Connection); }
                finally
                {
                    // statements forked off the callback finish before the connection is handed on
                    await lease.Gate.WaitAsync(CancellationToken.None);
                    lease.Active = false;
                    lease.Gate.Release();
                    Lent.Value = lease.Outer;
                    gate.Release();
                }
            }
            gate.Release();
        }
        await using var c = await OpenAsync(ct);
        return await work(c);
    }

    /// <summary>Runs <paramref name="action"/> once what the current flow read is committed: at once outside a
    /// transaction, after the commit of the open one — never after a rollback. Inside <see cref="Within{T}"/> it runs
    /// when the caller runs the <see cref="AfterCommitWork"/> it passed there, after its commit (never without one).</summary>
    public void AfterCommit(Action action)
    {
        // the innermost transaction of this flow, also one whose own work already returned: its outcome decides
        for (var a = Current.Value; a is not null; a = a.Outer)
            if (ReferenceEquals(a.Owner, this)) { a.Work.Add(action); return; }
        action();
    }

    /// <summary>Runs <paramref name="work"/> in a READ COMMITTED transaction and commits it.</summary>
    public async Task<T> Tx<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken ct = default,
        IsolationLevel isolation = IsolationLevel.ReadCommitted)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(isolation, ct);
        var scope = new Ambient(this, tx, Current.Value);
        Current.Value = scope;
        var committed = false;
        T result;
        try
        {
            result = await work(c, tx);
            await Close(scope);
            await tx.CommitAsync(ct);
            committed = true;
        }
        finally
        {
            await Close(scope);
            Current.Value = scope.Outer;
            if (!committed) scope.Work.Drop();
        }
        scope.Work.Run();
        return result;
    }

    public Task Tx(Func<NpgsqlConnection, NpgsqlTransaction, Task> work, CancellationToken ct = default) =>
        Tx<bool>(async (c, t) => { await work(c, t); return true; }, ct);

    /// <summary>
    /// Runs <paramref name="work"/> with a transaction opened by hand (a read-only search, a dry run that rolls back, an
    /// import that commits) as this flow's transaction: what it calls runs its statements on that connection, taking
    /// turns, instead of waiting for a second one from the pool. What <see cref="AfterCommit"/> defers inside it goes to
    /// <paramref name="afterCommit"/> when the work returns, for the caller to run once its transaction committed
    /// (<see cref="AfterCommitWork.Run"/>, or <see cref="AfterCommitWork.Drop"/> on a rollback); without one (a
    /// transaction that never commits), or when the work throws (the caller rolls it back, perhaps to a savepoint), it
    /// is dropped. On the transaction the flow already has, it only runs the work.
    /// </summary>
    public async Task<T> Within<T>(NpgsqlTransaction tx, Func<Task<T>> work, AfterCommitWork? afterCommit = null)
    {
        for (var a = Current.Value; a is not null; a = a.Outer)
            if (a.Open && ReferenceEquals(a.Tx, tx)) return await work();
        var scope = new Ambient(this, tx, Current.Value);
        Current.Value = scope;
        var done = false;
        try
        {
            var result = await work();
            done = true;
            return result;
        }
        finally
        {
            await Close(scope);
            Current.Value = scope.Outer;
            if (done && afterCommit is not null) scope.Work.HandTo(afterCommit);
            else scope.Work.Drop();
        }
    }

    public Task<IEnumerable<T>> Query<T>(string sql, object? args = null, CancellationToken ct = default) =>
        Run((c, tx) => c.QueryAsync<T>(new CommandDefinition(sql, args, tx, cancellationToken: ct)), ct);

    public Task<T?> One<T>(string sql, object? args = null, CancellationToken ct = default) =>
        Run((c, tx) => c.QueryFirstOrDefaultAsync<T>(new CommandDefinition(sql, args, tx, cancellationToken: ct)), ct);

    public Task<T?> Scalar<T>(string sql, object? args = null, CancellationToken ct = default) =>
        Run((c, tx) => c.ExecuteScalarAsync<T>(new CommandDefinition(sql, args, tx, cancellationToken: ct)), ct);

    public Task<int> Exec(string sql, object? args = null, CancellationToken ct = default) =>
        Run((c, tx) => c.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct)), ct);

    /// <summary>Rows as JSON objects with camelCase keys; jsonb columns are parsed (for API responses of ad-hoc queries).</summary>
    public Task<List<JsonObject>> Rows(string sql, object? args = null, CancellationToken ct = default) =>
        Run((c, tx) => ReadRows(c, tx, sql, args, ct), ct);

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

/// <summary>
/// Work deferred to the commit of a transaction (<see cref="Db.AfterCommit"/>): run once it committed, dropped when it
/// rolled back. <see cref="Db.Within{T}"/> hands what its work deferred to the caller in one of these; the caller runs
/// it after committing its transaction (<see cref="Run"/>) or drops it with a rollback (<see cref="Drop"/>).
/// </summary>
public sealed class AfterCommitWork
{
    private readonly Lock _sync = new();
    private List<Action>? _pending = [];
    private AfterCommitWork? _next;
    private bool _committed;

    /// <summary>Defers <paramref name="action"/>; after <see cref="Run"/> it runs at once, after <see cref="Drop"/> never.</summary>
    internal void Add(Action action)
    {
        AfterCommitWork? next;
        lock (_sync)
        {
            if (_pending is not null) { _pending.Add(action); return; }
            next = _next;
            if (next is null && !_committed) return;
        }
        if (next is not null) next.Add(action);
        else action();
    }

    /// <summary>Hands what is deferred, and what is deferred later, to <paramref name="next"/>.</summary>
    internal void HandTo(AfterCommitWork next)
    {
        List<Action>? moved;
        lock (_sync)
        {
            moved = _pending;
            _pending = null;
            _next = next;
        }
        foreach (var action in moved ?? []) next.Add(action);
    }

    /// <summary>The transaction committed: runs the deferred work (each action, also when one before it threw; the first
    /// failure is thrown afterwards). Work deferred later runs at once.</summary>
    public void Run()
    {
        List<Action>? run;
        lock (_sync)
        {
            run = _pending;
            _pending = null;
            _committed = true;
        }
        ExceptionDispatchInfo? failed = null;
        foreach (var action in run ?? [])
            try { action(); }
            catch (Exception e) { failed ??= ExceptionDispatchInfo.Capture(e); }
        failed?.Throw();
    }

    /// <summary>The transaction rolled back: the deferred work is dropped, and so is work deferred later.</summary>
    public void Drop()
    {
        lock (_sync) _pending = null;
    }
}

public static class DbExtensions
{
    /// <summary>Dapper CommandDefinition bound to a transaction.</summary>
    public static CommandDefinition Cmd(this NpgsqlTransaction tx, string sql, object? args = null, CancellationToken ct = default) =>
        new(sql, args, tx, cancellationToken: ct);
}
