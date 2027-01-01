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
/// <para>
/// The server's database (<c>limited</c>) runs every statement under server-side limits of its path (<see cref="DbLimits"/>,
/// <see cref="DatabaseSettings"/>): its connections start with a request's, and a flow on another path (an export, a
/// job, an index build) sets its own on each connection it opens.
/// </para>
/// <para>
/// Behind a transaction pooler (<see cref="Pooled"/>: the web edition, Supabase's port 6543) a connection is a session of
/// the database's for one transaction only: what is set on it would stay with whoever gets that session next, and a
/// statement sent while an earlier one is unanswered is lost. So nothing is set outside a transaction — the limits of a
/// path are the first statement of each transaction (<see cref="Begin"/>), and the client's own timeout is the limit of a
/// statement alone —, the connection is not reset when it returns to the pool (Npgsql sends the reset together with the
/// next statement), and what needs a session of its own (migrations, index builds) gets one from <see cref="Sessions"/>.
/// A process that was paused finds its connections closed by the other side: they are dropped after <see cref="IdleAfter"/>
/// without use, and what had not started yet is begun again on a new one.
/// </para>
/// </summary>
public sealed partial class Db : IAsyncDisposable
{
    public NpgsqlDataSource Source { get; }
    public string ConnectionString { get; }
    private readonly ILogger? _log;

    /// <summary>Connections that keep what is set on them (the pooler's session mode), one at a time and closed after use,
    /// behind a transaction pooler; <see cref="Source"/> itself on a database of one's own.</summary>
    public NpgsqlDataSource Sessions { get; }

    /// <summary>The connections are a transaction pooler's (<see cref="DbOptions.Pooled"/>).</summary>
    public bool Pooled { get; }

    /// <summary>How long the pool may lie unused before its connections are taken for dead (a paused process).</summary>
    internal static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(60);
    private long _usedTicks = Environment.TickCount64;
    private DateTime _usedAt = DateTime.UtcNow;
    private readonly Lock _used = new();

    /// <summary>The client's own timeout of a statement (seconds): a backstop behind the server-side limits.</summary>
    public const int DefaultCommandTimeout = 60;

    /// <summary>The limits the server's connections start with (their startup options): a request's, as the settings
    /// have them by default. A path with other limits sets its own on each connection it opens (<see cref="OpenAsync"/>).</summary>
    public static readonly DbBudget Startup = new DatabaseSettings().For(DbPath.Request);

    private readonly bool _limited;
    private volatile DatabaseSettings _limits = new();

    /// <summary>
    /// The server's statement limits by path (<see cref="DbLimitsRefresher"/> keeps them as the settings say). Only the
    /// server's database has them (<c>limited</c>); the command line's tools and tests' own connections run without.
    /// </summary>
    public DatabaseSettings Limits
    {
        get => _limits;
        set => _limits = value;
    }

    /// <summary>Whether statements run under <see cref="Limits"/>.</summary>
    public bool Limited => _limited;

    /// <summary>The limits of this flow's statements (<see cref="DbLimits.Path"/>); none without <see cref="Limited"/>.</summary>
    public DbBudget Budget => _limited ? Capped(_limits.For(DbLimits.Path)) : DbBudget.None;

    /// <summary>The longest statement behind a transaction pooler, whatever the settings allow: what runs there runs inside a
    /// request, and a request ends (<see cref="Raval.App.Web.WebEdition.RequestLimit"/>).</summary>
    private DbBudget Capped(DbBudget b) =>
        Pooled && b.Statement > Raval.App.Web.WebEdition.WorkLimit ? b with { Statement = Raval.App.Web.WebEdition.WorkLimit } : b;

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

    /// <param name="limited">The server's database: every statement runs under the server-side limits of its path
    /// (<see cref="Limits"/>); the command line's tools leave it off.</param>
    public Db(RavalOptions options, HardwareProfile profile, ILogger<Db>? log = null, bool limited = false)
    {
        DapperConfig.EnsureConfigured();
        Pooled = options.Db.Pooled;
        ConnectionString = Pooled ? BuildPooledConnectionString(options) : BuildConnectionString(options, profile.DbPoolSize, limited ? Startup : null);
        var b = new NpgsqlDataSourceBuilder(ConnectionString);
        b.EnableDynamicJson();
        Source = Sessions = b.Build();
        if (Pooled)
        {
            var (host, port) = options.Db.SessionAddress();
            var session = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(ConnectionString) { Host = host, Port = port, Pooling = false }.ConnectionString);
            session.EnableDynamicJson();
            Sessions = session.Build();
        }
        _log = log;
        _limited = limited;
    }

    /// <summary>For tests and tools that have a connection string already.</summary>
    public Db(string connectionString)
    {
        DapperConfig.EnsureConfigured();
        ConnectionString = connectionString;
        var b = new NpgsqlDataSourceBuilder(connectionString);
        b.EnableDynamicJson();
        Source = Sessions = b.Build();
    }

    /// <param name="startup">Limits every connection starts with (PostgreSQL startup options); a connection back in the
    /// pool returns to them (its session is reset: <c>NoResetOnClose = false</c>).</param>
    public static string BuildConnectionString(RavalOptions o, int poolSize, DbBudget? startup = null)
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
            CommandTimeout = DefaultCommandTimeout,
            ApplicationName = "raval",
            Multiplexing = false,
            KeepAlive = 30,
            ConnectionIdleLifetime = 120,
            NoResetOnClose = false,
        };
        if (startup is { } b)
            cs.Options = $"-c statement_timeout={DbLimits.Milliseconds(b.Statement)} -c lock_timeout={DbLimits.Milliseconds(b.Lock)}";
        if (o.Db.SslMode is { } ssl) cs.SslMode = SslModeOf(ssl);
        return cs.ConnectionString;
    }

    /// <summary>The connections of a transaction pooler: no startup options (the pooler drops them), no reset on return and no
    /// keep-alive (each is a statement of its own beside the next one's), none kept while nothing runs, and a new one every
    /// few minutes, since the process is paused for as long as no request is there.</summary>
    internal static string BuildPooledConnectionString(RavalOptions o) => new NpgsqlConnectionStringBuilder
    {
        Host = o.Db.Host, Port = o.Db.Port, Database = o.Db.Database, Username = o.Db.Username, Password = o.Db.Password,
        // no Kerberos there: asking for it first is a library the image does not have, at every start
        SslMode = SslModeOf(o.Db.SslMode ?? "require"), GssEncryptionMode = GssEncryptionMode.Disable,
        MaxPoolSize = o.Db.MaxPoolSize > 0 ? o.Db.MaxPoolSize : 10, MinPoolSize = 0,
        ConnectionIdleLifetime = (int)IdleAfter.TotalSeconds, ConnectionPruningInterval = 10, ConnectionLifetime = 300,
        Timeout = 15, CommandTimeout = DefaultCommandTimeout, ApplicationName = "raval",
        Multiplexing = false, KeepAlive = 0, NoResetOnClose = true, MaxAutoPrepare = 0,
    }.ConnectionString;

    /// <summary>An sslmode as libpq names it; anything unknown is <c>require</c>, never less.</summary>
    private static SslMode SslModeOf(string name) => name switch
    {
        "disable" => SslMode.Disable,
        "allow" => SslMode.Allow,
        "prefer" => SslMode.Prefer,
        "verify-ca" => SslMode.VerifyCA,
        "verify-full" => SslMode.VerifyFull,
        _ => SslMode.Require,
    };

    /// <summary>
    /// The client's own timeout of a statement of this flow (seconds), when the connection's
    /// (<see cref="DefaultCommandTimeout"/>) would stop it before the server-side limit of its path: that limit and 15
    /// seconds, or none (0) on a path without a limit; null otherwise. Statements outside the helpers, <see cref="Tx{T}"/>
    /// and <see cref="DbExtensions.Cmd"/> keep the connection's timeout (the server-side limit still applies to them).
    /// </summary>
    public int? CommandTimeout()
    {
        if (!_limited) return null;
        var statement = Budget.Statement;
        if (statement <= TimeSpan.Zero) return 0;
        // behind a transaction pooler a statement alone has no limit on the server's side: this is its limit
        if (Pooled && !InTransaction) return (int)Math.Ceiling(statement.TotalSeconds);
        var seconds = (int)Math.Ceiling(statement.TotalSeconds) + 15;
        return seconds <= DefaultCommandTimeout ? null : seconds;
    }

    /// <summary>The client timeout of a statement on <paramref name="tx"/>: its database's, when it is the transaction of
    /// <see cref="Tx{T}"/> or <see cref="Within{T}"/> on this flow; the connection's otherwise.</summary>
    internal static int? CommandTimeoutOf(NpgsqlTransaction? tx)
    {
        if (tx is null) return null;
        for (var a = Current.Value; a is not null; a = a.Outer)
            if (ReferenceEquals(a.Tx, tx)) return a.Owner.CommandTimeout();
        return null;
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
    private async Task<T> Run<T>(string sql, Func<NpgsqlConnection, NpgsqlTransaction?, Task<T>> statement, CancellationToken ct)
    {
        if (Joined() is { } a && await Turn(a, ct) is { } gate)
        {
            try
            {
                if (!Busy(a.Connection)) return await statement(a.Connection, a.Tx);
            }
            finally { gate.Release(); }
        }
        await using (var c = await OpenAsync(ct))
        {
            try { return await statement(c, null); }
            catch (Exception e) when (Pooled && Dead(e))
            {
                Source.Clear();
                // whether a write ran before the connection broke is not known: its caller is told to try again
                if (!Reads(sql)) throw;
            }
        }
        // a pooled connection that did not survive a pause: the read once more, on a new one
        await using var fresh = await OpenAsync(ct);
        return await statement(fresh, null);
    }

    /// <summary>A statement that only reads, as its first word says (one that writes inside a <c>with</c> is none).</summary>
    private static bool Reads(string sql)
    {
        var s = sql.AsSpan().TrimStart();
        return s.StartsWith("select", StringComparison.OrdinalIgnoreCase)
            || (s.StartsWith("with", StringComparison.OrdinalIgnoreCase) && !Writes().IsMatch(sql));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(insert\s+into|update|delete\s+from|merge\s+into)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Writes();

    /// <summary>A connection of its own from the pool (the caller disposes it). Inside a transaction of the same flow
    /// that is a hold-and-wait: refused under <see cref="StrictNesting"/>, logged once per call site otherwise — use the
    /// helpers or <see cref="Use{T}"/>, which run on the transaction's connection.</summary>
    public async Task<NpgsqlConnection> OpenAsync(CancellationToken ct = default)
    {
        if (Joined() is not null) Nested();
        // behind a transaction pooler nothing is set on a connection; only an index build gets a session of its own, which
        // starts without limits and takes them below
        var session = Pooled && _limited && DbLimits.Path == DbPath.Maintenance;
        if (Pooled && !session)
        {
            DropIdle();
            return await Source.OpenConnectionAsync(ct);
        }
        var c = await (session ? Sessions : Source).OpenConnectionAsync(ct);
        // a path whose limits are not the ones the connection started with sets its own, for as long as it holds the
        // connection (the pool resets the session when it is returned)
        if (Budget is var b && _limited && b != Startup)
        {
            try
            {
                await c.ExecuteAsync(new CommandDefinition("select set_config('statement_timeout', @s, false), set_config('lock_timeout', @l, false)",
                    new { s = DbLimits.Milliseconds(b.Statement), l = DbLimits.Milliseconds(b.Lock) }, cancellationToken: ct));
            }
            catch
            {
                await c.DisposeAsync();
                throw;
            }
        }
        return c;
    }

    /// <summary>Closes the pool's connections when none was used for <see cref="IdleAfter"/>, by either clock (a machine
    /// that was paused may find one of them behind).</summary>
    private void DropIdle()
    {
        var (ticks, now) = (Environment.TickCount64, DateTime.UtcNow);
        bool idle;
        lock (_used)
        {
            idle = ticks - _usedTicks > IdleAfter.TotalMilliseconds || now - _usedAt > IdleAfter;
            (_usedTicks, _usedAt) = (ticks, now);
        }
        if (idle) Source.Clear();
    }

    /// <summary>The connection was closed by the other side (one that did not survive a pause, or that the pooler ended and
    /// said so), which the next statement on it finds.</summary>
    private static bool Dead(Exception e) => e switch
    {
        PostgresException p => p.SqlState is PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.IdleSessionTimeout or PostgresErrorCodes.ConnectionFailure,
        NpgsqlException n => n.InnerException is IOException or System.Net.Sockets.SocketException or ObjectDisposedException,
        _ => false,
    };

    /// <summary>A connection with a transaction begun on it (<see cref="BeginAsync"/>); on a pooled connection found dead it
    /// begins again on a new one, once: nothing of the caller's has run.</summary>
    private async Task<(NpgsqlConnection, NpgsqlTransaction)> Begin(IsolationLevel isolation, CancellationToken ct)
    {
        for (var again = false; ; again = true)
        {
            var c = await OpenAsync(ct);
            try { return (c, await BeginAsync(c, isolation, ct)); }
            catch (Exception e)
            {
                await c.DisposeAsync();
                if (!Pooled || again || !Dead(e)) throw;
                Source.Clear();
            }
        }
    }

    /// <summary>A transaction begun by hand on a connection of <see cref="OpenAsync"/>. Behind a transaction pooler its
    /// first statement sets the limits of this flow's path, for the transaction only, and how long it may stay open doing
    /// nothing: a process paused in the middle would otherwise hold its locks until it runs again.</summary>
    public async Task<NpgsqlTransaction> BeginAsync(NpgsqlConnection c, IsolationLevel isolation = IsolationLevel.ReadCommitted, CancellationToken ct = default)
    {
        var tx = await c.BeginTransactionAsync(isolation, ct);
        if (!Pooled) return tx;
        try
        {
            var b = Budget;
            await c.ExecuteAsync(new CommandDefinition("""
                select set_config('statement_timeout', @s, true), set_config('lock_timeout', @l, true),
                       set_config('idle_in_transaction_session_timeout', '60000', true)
                """, new { s = DbLimits.Milliseconds(b.Statement), l = DbLimits.Milliseconds(b.Lock) }, tx, 15, cancellationToken: ct));
            return tx;
        }
        catch
        {
            try { await tx.DisposeAsync(); } catch { /* the connection is gone with it */ }
            throw;
        }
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
        var (opened, begun) = await Begin(isolation, ct);
        await using var c = opened;
        await using var tx = begun;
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
        Run(sql, (c, tx) => c.QueryAsync<T>(new CommandDefinition(sql, args, tx, CommandTimeout(), cancellationToken: ct)), ct);

    public Task<T?> One<T>(string sql, object? args = null, CancellationToken ct = default) =>
        Run(sql, (c, tx) => c.QueryFirstOrDefaultAsync<T>(new CommandDefinition(sql, args, tx, CommandTimeout(), cancellationToken: ct)), ct);

    public Task<T?> Scalar<T>(string sql, object? args = null, CancellationToken ct = default) =>
        Run(sql, (c, tx) => c.ExecuteScalarAsync<T>(new CommandDefinition(sql, args, tx, CommandTimeout(), cancellationToken: ct)), ct);

    public Task<int> Exec(string sql, object? args = null, CancellationToken ct = default) =>
        Run(sql, (c, tx) => c.ExecuteAsync(new CommandDefinition(sql, args, tx, CommandTimeout(), cancellationToken: ct)), ct);

    /// <summary>Rows as JSON objects with camelCase keys; jsonb columns are parsed (for API responses of ad-hoc queries).</summary>
    public Task<List<JsonObject>> Rows(string sql, object? args = null, CancellationToken ct = default) =>
        Run(sql, (c, tx) => ReadRows(c, tx, sql, args, CommandTimeout(), ct), ct);

    private static async Task<List<JsonObject>> ReadRows(NpgsqlConnection c, NpgsqlTransaction? tx, string sql, object? args, int? timeout, CancellationToken ct)
    {
        await using var r = (System.Data.Common.DbDataReader)await c.ExecuteReaderAsync(new CommandDefinition(sql, args, tx, timeout, cancellationToken: ct));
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

    public async ValueTask DisposeAsync()
    {
        await Source.DisposeAsync();
        if (!ReferenceEquals(Sessions, Source)) await Sessions.DisposeAsync();
    }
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
    /// <summary>Dapper CommandDefinition bound to a transaction (with the client timeout the flow's path needs,
    /// <see cref="Db.CommandTimeout"/>).</summary>
    public static CommandDefinition Cmd(this NpgsqlTransaction tx, string sql, object? args = null, CancellationToken ct = default) =>
        new(sql, args, tx, Db.CommandTimeoutOf(tx), cancellationToken: ct);
}
