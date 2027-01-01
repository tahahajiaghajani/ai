using System.Net.Sockets;
using System.Text.Json;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Seed;

namespace Raval.App.Web;

/// <summary>What a module reads before the first request is answered (<see cref="WebStart"/>), and again when another process
/// changed it (<see cref="WebCaches"/>).</summary>
public interface IWebCache
{
    /// <param name="kind">what changed (core.change_events), or null: everything, unknown</param>
    Task Refresh(string? kind, CancellationToken ct);
}

/// <summary>
/// The start of the web edition: the server listens at once, and the first requests wait for the database to be ready (a new
/// release's migrations, the start-up data). The process runs only while requests are there, so a start that failed or was
/// cut short is taken up again by the next request; what went wrong is told by its kind only (the log has the rest), in words
/// for whoever sets it up.
/// </summary>
public sealed class WebStart(Db db, AccessService access, JobWorker worker, WebCaches caches, ILogger<WebStart> log)
{
    /// <summary>How long a request waits for the start before it is told to come back.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(25);
    /// <summary>A start that failed is not tried again sooner than this.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);

    private readonly Lock _sync = new();
    private Task? _attempt;
    private DateTime _failedAt = DateTime.MinValue;
    private volatile Failure? _failure;
    private volatile bool _ready, _migrating;

    public bool Ready => _ready;

    /// <summary>Why requests are not answered yet.</summary>
    public sealed record Failure(string Code, string Title);

    private static readonly Failure Starting = new("starting", "سامانه در حال آماده‌شدن است؛ چند لحظهٔ دیگر دوباره تلاش کنید."),
        Migrating = new("migrating", "پایگاه داده برای این نسخه آماده می‌شود؛ این کار بار نخست ممکن است یکی دو دقیقه طول بکشد. صفحه را نبندید.");

    /// <summary>Waits until the server is ready; otherwise why it is not (after <see cref="Patience"/>, or at once when a try
    /// has just failed).</summary>
    public async Task<Failure?> Wait(CancellationToken ct)
    {
        if (_ready) return null;
        Task attempt;
        lock (_sync)
        {
            if (_attempt is null or { IsCompleted: true })
            {
                if (_ready) return null;
                if (_failure is { } failed && DateTime.UtcNow - _failedAt < Pause) return failed;
                _attempt = Task.Run(Attempt, CancellationToken.None);
            }
            attempt = _attempt;
        }
        await Task.WhenAny(attempt, Task.Delay(Patience, ct));
        ct.ThrowIfCancellationRequested();
        if (_ready) return null;
        return attempt.IsCompleted ? _failure ?? Starting : _migrating ? Migrating : Starting;
    }

    private async Task Attempt()
    {
        try
        {
            // a container that runs the release already in use finds nothing to do here but three short reads
            var pending = await Migrator.PendingAsync(db.Source);
            var seed = $"{AppInfo.Version} {Jalali.Parts(DateTime.UtcNow).Item1}";
            if (pending is not { Count: 0 })
            {
                _migrating = true;
                // on a session of its own: the lock of the migrator and its settings are the session's
                await Migrator.MigrateAsync(db.Sessions, m => log.LogInformation("{Message}", m), wait: TimeSpan.FromSeconds(20));
            }
            if (pending is not { Count: 0 } || await db.Scalar<string?>("select value from core.web_state where key = 'seed'") != seed)
            {
                // from here on the database notes the changes the processes' caches must hear of (migration 0620)
                await db.Exec("insert into core.web_state (key, value) values ('edition', 'web') on conflict (key) do nothing");
                await Seeder.Run(db, log);
                await db.Exec("""
                    insert into core.web_state (key, value) values ('seed', @seed) on conflict (key) do update set value = excluded.value, at = now()
                    """, new { seed });
            }
            access.InvalidateSecurables();
            access.InvalidatePrincipals();
            await caches.Start(CancellationToken.None);
            worker.Register();
            _failure = null;
            _ready = true;
        }
        catch (Exception e)
        {
            _failure = Told(e, _migrating);
            _failedAt = DateTime.UtcNow;
            log.LogError(e, "the start failed ({Code}); the next request tries again", _failure.Code);
        }
        finally { _migrating = false; }
    }

    /// <summary>A failed start by its kind, in words for whoever sets the edition up (never the server's own message, which
    /// may name its host or account).</summary>
    internal static Failure Told(Exception e, bool migrating)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
            switch (x)
            {
                case PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable or "25P03" }:
                    return Migrating;
                case PostgresException { SqlState: "28P01" or "28000" }:
                    return new("db_auth", "رمز پایگاه داده در متغیر DATABASE_URL درست نیست. در Supabase رمز را دوباره بسازید (Reset database password)، نشانی را با رمز تازه در Vercel بگذارید و دوباره منتشر کنید (Redeploy).");
                case PostgresException p when Says(p, "tenant or user not found") || Says(p, "tenant/user"):
                    return new("db_tenant", "پروژهٔ Supabase با این نشانی پیدا نشد. نشانی DATABASE_URL را دوباره کامل از دکمهٔ Connect کپی کنید (نام کاربری باید شبیه postgres.شناسهٔ‌پروژه باشد) و مطمئن شوید پروژه متوقف نشده است (Paused).");
                case PostgresException p when Says(p, "circuit breaker"):
                    return new("db_circuit", "Supabase به‌خاطر چند تلاش ناموفق ورود، اتصال را برای چند دقیقه بسته است. رمز داخل DATABASE_URL را درست کنید، پنج دقیقه صبر کنید و دوباره تلاش کنید.");
                case PostgresException p when p.SqlState == PostgresErrorCodes.TooManyConnections || Says(p, "max client") || Says(p, "maxclients"):
                    return new("db_busy", "همهٔ اتصال‌های پایگاه داده در حال استفاده است؛ چند لحظهٔ دیگر دوباره تلاش کنید.");
                case PostgresException { SqlState: PostgresErrorCodes.InvalidCatalogName }:
                    return new("db_name", "پایگاه داده‌ای که در آخر نشانی DATABASE_URL آمده وجود ندارد؛ در Supabase نام آن postgres است.");
                case PostgresException { SqlState: PostgresErrorCodes.ReadOnlySqlTransaction }:
                    return new("db_readonly", "پایگاه دادهٔ Supabase فقط‌خواندنی شده است؛ معمولاً یعنی حجم آن از سقف پلن گذشته است.");
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                    return new("db_host", "میزبان پایگاه داده پیدا نشد؛ نشانی DATABASE_URL را دوباره کامل از Supabase کپی کنید (روش Transaction pooler).");
                case SocketException or TimeoutException:
                    return new("db_unreachable", "پایگاه داده پاسخ نمی‌دهد. اگر پروژهٔ Supabase متوقف شده است (Paused)، آن را با Resume project بیدار کنید.");
            }
        return migrating
            ? new("migration_failed", "آماده‌سازی پایگاه داده برای این نسخه ناموفق بود؛ علت در گزارش‌های Vercel (Logs) آمده است.")
            : new("start_failed", "راه‌اندازی سامانه ناموفق بود؛ علت در گزارش‌های Vercel (Logs) آمده است.");

        static bool Says(PostgresException p, string text) => p.MessageText.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Requests of the API wait for the start; the pages themselves are served at once.</summary>
    internal async Task Gate(HttpContext ctx, RequestDelegate next)
    {
        if (!_ready && ctx.Request.Path.StartsWithSegments("/api") && await Wait(ctx.RequestAborted) is { } failure)
        {
            await Refuse(ctx, failure.Code, failure.Title);
            return;
        }
        await next(ctx);
    }

    internal static async Task Refuse(HttpContext ctx, string code, string title, object? extra = null)
    {
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        ctx.Response.Headers.RetryAfter = "5";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentType = "application/problem+json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { ok = false, status = 503, code, title, extra }, Json.Options));
    }
}
