using Raval.App;
using Raval.Core.Audit;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Security;

namespace Raval.App.Web;

/// <summary>Something a module writes off the request's path, a moment later, and that must be written before the process may
/// be paused: done at the end of every request and of every pass over the queue.</summary>
public interface IWebFlush
{
    Task Flush(CancellationToken ct);
}

/// <summary>What people's requests write for a regular round of a module to read (the rules' outbox). On a server that runs
/// all day the round comes every few seconds; here the request that wrote it says that a pass is worth asking for.</summary>
public interface IWebOutbox
{
    /// <summary>Whether something is there that no round has read yet. Asked after each request that may have written it,
    /// so it reads an index, not a table.</summary>
    Task<bool> Any(CancellationToken ct);
}

/// <summary>Regular upkeep a module does with a loop of its own on a server that runs all day.</summary>
public interface IWebUpkeep
{
    TimeSpan Every { get; }
    Task Run(CancellationToken ct);
}

/// <summary>
/// The queue's work in a process that only runs while a request is there (the web edition). A pass (<see cref="Run"/>) is
/// made by whoever asks for one: the timer, which the database calls every minute (<see cref="CronPath"/>: pg_cron; the
/// host's own timer once a day besides), and the browser of a person whose request queued something due
/// (<see cref="Header"/>, then <c>POST /api/work/tick</c>). One pass at a time in each process; several processes share the
/// queue as the lanes' loops of several servers do.
/// </summary>
public sealed class WebWork
{
    /// <summary>On an answer: the request queued work that is due now, so a pass is worth asking for.</summary>
    public const string Header = "X-Raval-Work";
    public const string CronPath = "/api/cron/tick";

    /// <summary>How long a pass takes up new jobs. What it started may go on until <see cref="WebEdition.WorkLimit"/>.</summary>
    private static readonly TimeSpan Claiming = TimeSpan.FromSeconds(25);

    private readonly Db _db;
    private readonly JobWorker _worker;
    private readonly AuditSealer _sealer;
    private readonly LiveFeed _feed;
    private readonly WebUploads _uploads;
    private readonly WebCaches _caches;
    private readonly RavalOptions _options;
    private readonly (IWebUpkeep Work, long[] At)[] _upkeep;
    private readonly IWebFlush[] _flushes;
    private readonly IWebOutbox[] _outboxes;
    private readonly ILogger<WebWork> _log;
    private readonly Lock _sync = new();
    private bool _running, _wanted;
    private long _asked;
    private long _prunedAt = Environment.TickCount64 - (long)PruneEvery.TotalMilliseconds, _cronAt = long.MinValue / 2;
    private static readonly TimeSpan PruneEvery = TimeSpan.FromMinutes(5);
    private static readonly AsyncLocal<bool[]?> Queued = new();

    public WebWork(Db db, JobWorker worker, JobQueue queue, AuditSealer sealer, LiveFeed feed, WebUploads uploads, WebCaches caches, RavalOptions options,
        IEnumerable<IWebUpkeep> upkeep, IEnumerable<IWebFlush> flushes, IEnumerable<IWebOutbox> outboxes, ILogger<WebWork> log)
    {
        (_db, _worker, _sealer, _feed, _uploads, _caches, _options, _log) = (db, worker, sealer, feed, uploads, caches, options, log);
        // the first round of each a minute after the start, as its loop would
        _upkeep = [.. upkeep.Select(u => (u, new[] { Environment.TickCount64 - (long)u.Every.TotalMilliseconds + 60_000 }))];
        (_flushes, _outboxes) = ([.. flushes], [.. outboxes]);
        queue.Due = () => { if (Queued.Value is { } flag) flag[0] = true; };
    }

    /// <param name="Ran">jobs this pass ran, the regular rounds not counted</param>
    /// <param name="More">work that is due is left, or another pass is at it: worth asking again after <paramref name="Wait"/></param>
    /// <param name="Wait">seconds until asking again is worth it; null: nothing but the regular rounds is due within the next
    /// minute, and the timer is there for them</param>
    public sealed record Passed(int Ran, bool More, int? Wait);

    /// <summary>One pass over the queue, or none when one is under way in this process (it looks once more before it ends).
    /// The work does not stop when whoever asked goes away: a pass is not the asker's alone.</summary>
    /// <param name="wanted">a person's browser asks, because of something their request wrote: the regular rounds take their
    /// turn now (<see cref="IWebOutbox"/>)</param>
    public async Task<Passed> Run(bool wanted = false)
    {
        // what the jobs queue is this pass's own: it says what is left, not the header of the request that asked for it
        Queued.Value = null;
        lock (_sync)
        {
            _asked++;
            _wanted |= wanted;
            if (_running) return new(0, true, 5);
            _running = true;
        }
        var ran = 0;
        JobWorker.Drained last;
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                long asked;
                bool now;
                lock (_sync) (asked, now, _wanted) = (_asked, _wanted, false);
                // the jobs decide by settings and permissions as a request does: not by what another process has changed since
                await _caches.Check(CancellationToken.None);
                var left = Claiming - clock.Elapsed;
                last = await _worker.Drain(left > TimeSpan.Zero ? left : TimeSpan.Zero, WebEdition.WorkLimit - clock.Elapsed, now, CancellationToken.None);
                ran += last.Ran;
                // someone asked while this pass was at its end: what they queued may have come after its last look
                lock (_sync) if (asked == _asked || clock.Elapsed >= Claiming) break;
            }
            await Upkeep();
        }
        finally { lock (_sync) _running = false; }
        if (last.More) return new(ran, true, 1);
        if (last.Next is { } next) return new(ran, false, Math.Max(1, (int)Math.Ceiling(next.TotalSeconds)));
        // a round may have to leave something to its next turn (the rules' reader waits for a change still being written)
        return new(ran, false, wanted && await Unread(CancellationToken.None) ? 3 : null);
    }

    /// <summary>Whether a regular round has something to read.</summary>
    private async Task<bool> Unread(CancellationToken ct)
    {
        try
        {
            foreach (var o in _outboxes)
                if (await o.Any(ct)) return true;
        }
        catch (Exception e)
        {
            // the timer's next pass reads it all the same
            if (!ct.IsCancellationRequested) _log.LogWarning(e, "could not see whether a regular round has something to read");
        }
        return false;
    }

    /// <summary>What loops of their own do elsewhere, at the end of a pass: the audit chain sealed, what was kept for the
    /// browsers and the uploads thrown away, the modules' own.</summary>
    private async Task Upkeep()
    {
        await Try("sealing the audit log", async () => await _sealer.SealOnce());
        foreach (var (work, at) in _upkeep)
        {
            // (a timer that calls once a minute is a moment early now and then, and would put it off to the next call)
            if (Environment.TickCount64 - at[0] < work.Every.TotalMilliseconds - 5_000) continue;
            at[0] = Environment.TickCount64;
            await Try(work.GetType().Name, () => work.Run(CancellationToken.None));
        }
        if (Environment.TickCount64 - _prunedAt >= PruneEvery.TotalMilliseconds)
        {
            _prunedAt = Environment.TickCount64;
            await Try("throwing old rows away", async () =>
            {
                await _feed.Prune(CancellationToken.None);
                await _uploads.Prune(CancellationToken.None);
                await _db.Exec("delete from core.change_events where at < now() - interval '30 minutes'");
            });
        }
        await Flush();
    }

    /// <summary>What the modules still hold in memory (<see cref="IWebFlush"/>).</summary>
    private async Task Flush()
    {
        foreach (var f in _flushes) await Try(f.GetType().Name, () => f.Flush(CancellationToken.None));
    }

    private async Task Try(string what, Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) { _log.LogWarning(e, "{What} failed; the next pass tries again", what); }
    }

    /// <summary>When the timer last called, or null: never yet. Read by the health page: without the timer, what nobody's
    /// request starts (deadlines, reminders, scheduled reports) waits for the next visit.</summary>
    public Task<DateTime?> TimerAt(CancellationToken ct) => _db.Scalar<DateTime?>("select at from core.web_state where key = 'timer'", ct: ct);

    /// <summary>The timer's calls, answered before anything of a person's request (no session, no rate limit): only with
    /// CRON_SECRET, compared in constant time.</summary>
    internal async Task Timer(HttpContext ctx, RequestDelegate next)
    {
        if (!ctx.Request.Path.Equals(CronPath, StringComparison.OrdinalIgnoreCase)) { await next(ctx); return; }
        ctx.Response.Headers.CacheControl = "no-store";
        var given = ctx.Request.Headers.Authorization.ToString();
        if (_options.Web.CronSecret is not { } secret || !given.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            || !Tokens.Same(secret, given[7..].Trim()))
            throw ApiException.Unauthorized("رمز زمان‌بند درست نیست: همان مقدار CRON_SECRET که در Vercel گذاشته‌اید لازم است.");
        // once a minute is often enough to be known
        if (Environment.TickCount64 - Interlocked.Read(ref _cronAt) > 50_000)
        {
            Interlocked.Exchange(ref _cronAt, Environment.TickCount64);
            await _db.Exec("insert into core.web_state (key, at) values ('timer', now()) on conflict (key) do update set at = now()");
        }
        var p = await Run();
        await ctx.Response.WriteAsJsonAsync(new { ok = true, ran = p.Ran, more = p.More });
    }

    /// <summary>Whether the request may have written something a regular round reads (not a pass itself, a part of an upload
    /// or a sign-in).</summary>
    private static bool Wrote(HttpContext ctx) =>
        !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && ctx.Response.StatusCode < 300
        && !Quiet.Any(p => ctx.Request.Path.StartsWithSegments(p));

    private static readonly PathString[] Quiet = ["/api/work", "/api/uploads", "/api/auth"];

    /// <summary>Tells the browser when its request queued work that is due or left something for a regular round
    /// (<see cref="Header"/>), and writes what the modules hold before the request ends.</summary>
    internal async Task Middleware(HttpContext ctx, RequestDelegate next)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api")) { await next(ctx); return; }
        var flag = new bool[1];
        Queued.Value = flag;
        ctx.Response.OnStarting(async () =>
        {
            if (flag[0] || (Wrote(ctx) && await Unread(ctx.RequestAborted))) ctx.Response.Headers[Header] = "1";
        });
        try { await next(ctx); }
        finally { await Flush(); }
    }
}
