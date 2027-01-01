using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Settings;

namespace Raval.App.Web;

/// <summary>
/// The caches of several processes on one database (the web edition), kept true without a listening connection: the database
/// notes each change of what they hold in core.change_events, in the changing transaction (migration 0620), and a process
/// that has not looked for <see cref="Every"/> reads the recent notes before it serves the next request. So a right taken
/// back, a person disabled or a setting saved through one process holds in every other within that time. Notes are matched
/// by their ids, not by the highest one: a transaction that began earlier may commit later.
/// </summary>
public sealed class WebCaches(Db db, SettingsService settings, SessionStore sessions, AccessService access, DbLimitsRefresher limits,
    IEnumerable<IFormChanges> forms, IEnumerable<IWebCache> modules, ILogger<WebCaches> log)
{
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(2);
    /// <summary>How far back the notes are read: the longest time between two looks (<see cref="Lost"/>) and the longest a
    /// transaction may be open after it noted a change.</summary>
    private const string Window = "10 minutes";
    /// <summary>After this long without a look (a paused process), a change may have been missed: everything is forgotten.</summary>
    private static readonly TimeSpan Lost = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly HashSet<long> _seen = [];
    private DateTime _at = DateTime.MinValue;

    private sealed class Note
    {
        public long Id { get; set; }
        public string Kind { get; set; } = "";
    }

    /// <summary>The first look: what the modules read before the first request.</summary>
    internal Task Start(CancellationToken ct) => Look(ct);

    /// <summary>Looks when the last look is older than <see cref="Every"/>; whoever comes meanwhile waits for it.</summary>
    public Task Check(CancellationToken ct) => Check(Every, ct);

    /// <summary>Looks now, however short ago the last look was: what is claimed from the queue may have been queued with the
    /// very change it is about, through another process.</summary>
    public Task Now(CancellationToken ct) => Check(TimeSpan.Zero, ct);

    private async Task Check(TimeSpan every, CancellationToken ct)
    {
        var asked = DateTime.UtcNow;
        bool Recent() => asked - _at < every;
        if (Recent()) return;
        await _one.WaitAsync(ct);
        try
        {
            // (a look that began since this was asked is as good)
            if (!Recent() && _at < asked) await Look(ct);
        }
        catch (Exception e) when (DbErrors.Transient(e))
        {
            // the request meets the same database next: it says so itself
            log.LogWarning("the changes of other processes were not read: {Message}", e.Message);
        }
        finally { _one.Release(); }
    }

    private async Task Look(CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var notes = (await db.Query<Note>($"select id, kind from core.change_events where at > now() - interval '{Window}'", ct: ct)).ToList();
        var missed = started - _at > Lost;
        var kinds = notes.Where(n => !_seen.Contains(n.Id)).Select(n => n.Kind).ToHashSet(StringComparer.Ordinal);
        if (missed) await Forget(null, ct);
        else foreach (var kind in kinds) await Forget(kind, ct);
        // what was read is known from now on; a failure above leaves it for the next look
        _seen.Clear();
        foreach (var n in notes) _seen.Add(n.Id);
        _at = started;
    }

    private async Task Forget(string? kind, CancellationToken ct)
    {
        if (kind is null or "settings")
        {
            settings.Invalidate();
            await limits.Refresh(ct);
        }
        if (kind is null or "sessions" or "people") sessions.ForgetAll();
        if (kind is null or "people" or "principals") access.InvalidatePrincipals();
        if (kind is null or "acl") access.InvalidateAcl();
        if (kind is null or "securables") access.InvalidateSecurables();
        if (kind is null or "forms") foreach (var f in forms) f.Changed(Guid.Empty);
        foreach (var m in modules) await m.Refresh(kind, ct);
    }

    /// <summary>Every request of the API looks first (the session it signs in with is read from a cache too).</summary>
    internal async Task Middleware(HttpContext ctx, RequestDelegate next)
    {
        if (ctx.Request.Path.StartsWithSegments("/api")) await Check(ctx.RequestAborted);
        await next(ctx);
    }
}
