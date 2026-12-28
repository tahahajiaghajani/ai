using System.Globalization;
using System.Text.Json;
using Raval.Core.Access;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Core.Data;

/// <summary>What database statements run for: each path has limits of its own (<see cref="DatabaseSettings"/>).</summary>
public enum DbPath
{
    /// <summary>A request, and whatever runs outside the paths below (start-up, background loops).</summary>
    Request,
    /// <summary>An export or an import: a request whose URL has an «export» or «import» segment (<see cref="DbPathMiddleware"/>).</summary>
    Export,
    /// <summary>A handler of the job queue (<see cref="Jobs.JobWorker"/> runs each one under it).</summary>
    Job,
    /// <summary>Migrations, index builds and the reads before a dump that take a lock of each table as the dump does (the
    /// room a backup or a full export takes): no limit.</summary>
    Maintenance,
}

/// <summary>The limits of one path: of one statement, and of one wait for a lock another transaction holds (zero: none).</summary>
public readonly record struct DbBudget(TimeSpan Statement, TimeSpan Lock)
{
    public static readonly DbBudget None = new(TimeSpan.Zero, TimeSpan.Zero);
}

/// <summary>
/// Server-side time limits of the database statements of the server, by path (the Operations page). PostgreSQL stops a
/// statement past its limit (57014) and a wait for a lock past its limit (55P03): a request then answers 503 with
/// Retry-After (<c>db_timeout</c>, <c>db_locked</c>), a job is retried. Changes reach every server within
/// <see cref="DbLimitsRefresher.Interval"/>.
/// </summary>
[SettingsSection("database", Perm.ManageSystem)]
public sealed class DatabaseSettings : IValidatedSettings
{
    /// <summary>One statement of a request (and of whatever is not an export, an import or a job).</summary>
    public int RequestSeconds { get; set; } = 30;
    /// <summary>A request's wait for a row or table another transaction holds.</summary>
    public int RequestLockSeconds { get; set; } = 5;
    /// <summary>One statement of an export or an import.</summary>
    public int ExportSeconds { get; set; } = 300;
    /// <summary>One statement of a background job.</summary>
    public int JobSeconds { get; set; } = 600;
    /// <summary>The wait for a lock of exports, imports and jobs.</summary>
    public int BackgroundLockSeconds { get; set; } = 30;

    public DbBudget For(DbPath path) => path switch
    {
        DbPath.Export => new(TimeSpan.FromSeconds(ExportSeconds), TimeSpan.FromSeconds(BackgroundLockSeconds)),
        DbPath.Job => new(TimeSpan.FromSeconds(JobSeconds), TimeSpan.FromSeconds(BackgroundLockSeconds)),
        DbPath.Maintenance => DbBudget.None,
        _ => new(TimeSpan.FromSeconds(RequestSeconds), TimeSpan.FromSeconds(RequestLockSeconds)),
    };

    public Dictionary<string, string[]> Validate()
    {
        var e = new Dictionary<string, string[]>();
        void Range(string key, int value, int min, int max)
        {
            if (value < min || value > max)
                e[key] = [$"باید بین {PersianText.ToPersianDigits(min.ToString())} و {PersianText.ToPersianDigits(max.ToString())} ثانیه باشد."];
        }
        Range("requestSeconds", RequestSeconds, 5, 600);
        Range("requestLockSeconds", RequestLockSeconds, 1, 60);
        Range("exportSeconds", ExportSeconds, 30, 3600);
        Range("jobSeconds", JobSeconds, 30, 7200);
        Range("backgroundLockSeconds", BackgroundLockSeconds, 1, 600);
        return e;
    }
}

/// <summary>
/// The path of the statements of an async flow. A request is <see cref="DbPath.Request"/> unless its URL is an export or
/// an import; code that needs another path (an index build) runs under <c>using var _ = DbLimits.For(DbPath.X)</c>, which
/// applies to the connections the flow opens from there (<see cref="Db.OpenAsync"/>, <see cref="Db.Tx{T}"/>, the helpers)
/// until it is disposed.
/// </summary>
public static class DbLimits
{
    private static readonly AsyncLocal<DbPath?> Flow = new();

    /// <summary>The path of this flow's statements.</summary>
    public static DbPath Path => Flow.Value ?? DbPath.Request;

    /// <summary>The statements this flow runs from here on (and work it starts) take the limits of <paramref name="path"/>
    /// until the scope is disposed. Call it in the method that opens the connections, not in one it awaits.</summary>
    public static IDisposable For(DbPath path)
    {
        var outer = Flow.Value;
        Flow.Value = path;
        return new Scope(outer);
    }

    private sealed class Scope(DbPath? outer) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            Flow.Value = outer;
        }
    }

    /// <summary>The path of a request: an export or an import when a segment of its URL says so
    /// (<c>/api/forms/{id}/export</c>, <c>/api/admin/users/import/file</c>) — a PDF or a record's print reads what its Excel
    /// file would (<c>/api/reports/{id}/pdf</c>, <c>/api/forms/{id}/records/{rid}/print</c>).</summary>
    public static DbPath PathOf(PathString path)
    {
        if (!path.StartsWithSegments("/api") || path.Value is not { } value) return DbPath.Request;
        foreach (var segment in value.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (segment.Equals("export", StringComparison.OrdinalIgnoreCase) || segment.Equals("import", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("pdf", StringComparison.OrdinalIgnoreCase) || segment.Equals("print", StringComparison.OrdinalIgnoreCase))
                return DbPath.Export;
        return DbPath.Request;
    }

    /// <summary>A limit as PostgreSQL's settings take it (milliseconds; 0 = none).</summary>
    public static string Milliseconds(TimeSpan t) => ((long)Math.Max(0, t.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);
}

/// <summary>Runs a request whose URL is an export or an import under the export path's limits.</summary>
public sealed class DbPathMiddleware(RequestDelegate next)
{
    public async Task Invoke(HttpContext ctx)
    {
        if (DbLimits.PathOf(ctx.Request.Path) is var path && path != DbPath.Request)
        {
            using var scope = DbLimits.For(path);
            await next(ctx);
        }
        else await next(ctx);
    }
}

/// <summary>
/// Keeps the server's limits (<see cref="Db.Limits"/>) as the settings section «database» says: read from the table every
/// <see cref="Interval"/>, not from this server's settings cache, so a change made on another server arrives as well.
/// </summary>
public sealed class DbLimitsRefresher(Db db, ILogger<DbLimitsRefresher> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private string? _applied;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await Refresh(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogDebug(e, "reading the database limits failed"); }
            await Task.Delay(Interval, stop).ContinueWith(_ => { });
        }
    }

    public async Task Refresh(CancellationToken ct = default)
    {
        var json = await db.Scalar<string>("select value::text from core.settings where key = 'database'", ct: ct);
        if (json == _applied) return;
        var s = json is null ? new DatabaseSettings() : JsonSerializer.Deserialize<DatabaseSettings>(json, Json.Options) ?? new DatabaseSettings();
        if (s.Validate() is { Count: > 0 } errors)
        {
            // saves are validated: only a hand-edited row gets here
            log.LogWarning("the database limits in core.settings are out of range and were not applied: {Errors}", string.Join("; ", errors.Keys));
            return;
        }
        db.Limits = s;
        _applied = json;
        log.LogInformation("database limits: requests {Request} s (locks {Lock} s), exports and imports {Export} s, jobs {Job} s (locks {BackgroundLock} s)",
            s.RequestSeconds, s.RequestLockSeconds, s.ExportSeconds, s.JobSeconds, s.BackgroundLockSeconds);
    }
}
