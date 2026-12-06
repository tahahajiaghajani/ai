using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Raval.Core.Auth;
using Raval.Core.Security;

namespace Raval.Core.Realtime;

/// <summary>What opened a live connection: a session (its id) or an API token ("api:{id}", <see cref="SessionUser.SessionId"/>),
/// whose person, from which address.</summary>
public sealed record LiveCredential(string SessionId, Guid UserId, ClientAddress Client);

/// <summary>
/// Which credentials of open live connections would still get a request to the hub in (the identity module answers: it
/// knows sessions, tokens, their scopes and the policies the sign-in handler and the request guard apply).
/// </summary>
public interface ILiveCredentialCheck
{
    Task<IReadOnlySet<LiveCredential>> StillValid(IReadOnlyCollection<LiveCredential> credentials, CancellationToken ct);
}

/// <summary>
/// The live hub's open connections, each with the credential that opened it. A connection is let in once, when it opens,
/// and hears what its person's API would show for as long as it stays: so it ends once its credential would no longer get
/// in — the session signed out, revoked, expired or idle past the policy, the token revoked, rotated or expired, the person
/// disabled, deleted or owing a password change, the address or the scopes no longer allowed. Connections are checked when
/// their session or person changes (in this process, or announced by another through <see cref="SessionListener"/>),
/// when their token is revoked, as each opens (a change the check before it could not see), and every
/// <see cref="Every"/> (what ends with time, and what other servers changed in tokens or the policies).
/// </summary>
public sealed class LiveConnections : BackgroundService
{
    /// <summary>How often every open connection is checked.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    private sealed record Open(HubCallerContext Context, LiveCredential Credential);

    private readonly ConcurrentDictionary<string, Open> _open = new();
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<LiveConnections> _log;

    public LiveConnections(SessionStore sessions, IServiceScopeFactory scopes, ILogger<LiveConnections> log)
    {
        _scopes = scopes;
        _log = log;
        sessions.Changed += change => Soon(change.SessionId is { } sid ? o => o.Credential.SessionId == sid
            : change.UserId is { } uid ? o => o.Credential.UserId == uid
            : _ => true);
    }

    /// <summary>Open connections (tests).</summary>
    internal int Count => _open.Count;

    /// <summary>A connection opened: kept, and checked at once.</summary>
    public async Task Opened(HubCallerContext context, LiveCredential credential)
    {
        _open[context.ConnectionId] = new Open(context, credential);
        await Check(o => o.Context.ConnectionId == context.ConnectionId, context.ConnectionAborted);
    }

    public void Closed(string connectionId) => _open.TryRemove(connectionId, out _);

    /// <summary>The API token was revoked or replaced: its connections are checked now.</summary>
    public void TokenChanged(Guid tokenId)
    {
        var sid = "api:" + tokenId;
        Soon(o => o.Credential.SessionId == sid);
    }

    /// <summary>Every open connection is checked now (what the timer does; tests).</summary>
    internal Task CheckAll(CancellationToken ct = default) => Check(_ => true, ct);

    /// <summary>The connections <paramref name="which"/> picks are checked on a flow of their own: a change is announced
    /// inside the transaction that makes it (and again once it commits), and the check must read what is committed, on a
    /// connection of its own, not the transaction's.</summary>
    private void Soon(Func<Open, bool> which)
    {
        if (!_open.Values.Any(which)) return;
        using (ExecutionContext.SuppressFlow()) _ = Task.Run(() => Check(which, CancellationToken.None));
    }

    /// <summary>The connections <paramref name="which"/> picks are checked, and those whose credential no longer gets in are
    /// ended (the client hears the connection close; reconnecting is refused like any request).</summary>
    private async Task Check(Func<Open, bool> which, CancellationToken ct)
    {
        var open = _open.Values.Where(which).ToList();
        if (open.Count == 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var valid = await scope.ServiceProvider.GetRequiredService<ILiveCredentialCheck>()
                .StillValid([.. open.Select(o => o.Credential).Distinct()], ct);
            foreach (var o in open.Where(o => !valid.Contains(o.Credential)))
            {
                _open.TryRemove(o.Context.ConnectionId, out _);
                o.Context.Abort();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            // kept until the next check: a database that cannot be asked now ends nobody's connection
            _log.LogWarning(e, "Live connections could not be checked");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Every);
        try
        {
            while (await timer.WaitForNextTickAsync(stop)) await CheckAll(stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
