using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Settings;

namespace Raval.Core.Auth;

/// <summary>
/// Changes of sessions, accounts, settings and published forms written outside this process (the command line's
/// reset-admin and reset-security, another server on the same database, a statement run by hand) reach the session and
/// settings caches and what keeps the published forms (<see cref="IFormChanges"/>: the report catalogue): the database
/// announces them on <see cref="Channel"/> at their commit (migrations 0504, 0030 and 0192) and the caches forget what
/// they hold of them. While nothing listens (start, a lost connection) announcements are lost, so each time it listens
/// (again) the caches forget everything. Changes this process makes itself are forgotten at once by the code that makes
/// them; hearing them again costs a spare reload. What the command line's emergency verbs did is announced to people
/// (<see cref="BreakGlassAnnouncer"/>) each time it listens and when a command says so.
/// </summary>
public sealed class SessionListener(Db db, SessionStore sessions, SettingsService settings, BreakGlassAnnouncer breakGlass,
    IEnumerable<IFormChanges> forms, ILogger<SessionListener> log) : BackgroundService
{
    public const string Channel = "raval_sessions";
    /// <summary>The listener's connection, as pg_stat_activity names it.</summary>
    public const string ApplicationName = "raval session listener";

    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the listener listens for the first time.</summary>
    internal Task Listening => _listening.Task;

    /// <summary>Tests: each announcement, once the cache has forgotten what it names.</summary>
    internal event Action<string>? Heard;

    /// <summary>Tests: each time the listener listens (again), once the cache has forgotten everything.</summary>
    internal event Action? Listened;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                // a connection of its own, outside the pool, for the life of the process (as the job listener's)
                await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.ConnectionString)
                {
                    Pooling = false, KeepAlive = 30, ApplicationName = ApplicationName,
                }.ConnectionString);
                await c.OpenAsync(stop);
                c.Notification += (_, e) => Hear(e.Payload);
                await c.ExecuteAsync($"listen {Channel}");
                // what changed while nothing listened is unknown
                sessions.ForgetAll();
                settings.Invalidate();
                FormsChanged(Guid.Empty);
                // and what the command line did meanwhile (the server stopped, or this connection lost) is told now
                _ = breakGlass.Announce(stop);
                _listening.TrySetResult();
                Listened?.Invoke();
                while (!stop.IsCancellationRequested) await c.WaitAsync(TimeSpan.FromSeconds(30), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception e)
            {
                log.LogWarning(e, "session listener reconnecting");
                await Task.Delay(TimeSpan.FromSeconds(5), stop).ContinueWith(_ => { });
            }
        }
    }

    private void Hear(string payload)
    {
        if (payload.StartsWith("s:", StringComparison.Ordinal)) sessions.ForgetSession(payload[2..]);
        else if (payload.StartsWith("u:", StringComparison.Ordinal) && Guid.TryParse(payload.AsSpan(2), out var userId)) sessions.Forget(userId);
        else if (payload.StartsWith("c:", StringComparison.Ordinal)) settings.Invalidate();
        else if (payload.StartsWith("f:", StringComparison.Ordinal) && Guid.TryParse(payload.AsSpan(2), out var formId)) FormsChanged(formId);
        else if (payload == BreakGlassAnnouncer.Payload) _ = breakGlass.Announce();
        Heard?.Invoke(payload);
    }

    /// <param name="formId">the form announced; <see cref="Guid.Empty"/> when which forms changed is not known</param>
    private void FormsChanged(Guid formId)
    {
        foreach (var listener in forms)
        {
            try { listener.Changed(formId); }
            catch (Exception e) { log.LogWarning(e, "form change {Form} not passed on to {Listener}", formId, listener.GetType().Name); }
        }
    }

    /// <summary>Tests: completes once everything announced before the call has been heard (a channel delivers in the
    /// order of the commits, so a marker announced now comes after all of it).</summary>
    internal async Task Settled(CancellationToken ct = default)
    {
        await Listening.WaitAsync(TimeSpan.FromSeconds(30), ct);
        var marker = "m:" + Guid.NewGuid().ToString("N");
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnHeard(string p)
        {
            if (p == marker) heard.TrySetResult();
        }
        Heard += OnHeard;
        try
        {
            await db.Exec("select pg_notify(@channel, @marker)", new { channel = Channel, marker }, ct);
            await heard.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally { Heard -= OnHeard; }
    }
}
