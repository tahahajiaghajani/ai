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
/// disabled, deleted or owing a password change, the address or the scopes no longer allowed. A connection is checked as it
/// opens (before it joins its person's group; one that cannot be checked then is ended), when its session or person
/// changes (in this process once the change commits, or announced by another through <see cref="SessionListener"/>), when
/// its token is revoked or rotated here, and every <see cref="Every"/> (what ends with time, and what other servers changed
/// in tokens or the policies). Changes are gathered for <see cref="Gather"/> and their connections checked together, one
/// check at a time and <see cref="Batch"/> credentials a query: a directory sync or an import that changes thousands of
/// people costs a few queries on one database connection, not one check each.
/// </summary>
public sealed class LiveConnections : BackgroundService
{
    /// <summary>How often every open connection is checked.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    /// <summary>How long changes are gathered before the connections they name are checked together.</summary>
    internal static readonly TimeSpan Gather = TimeSpan.FromMilliseconds(250);
    /// <summary>Credentials asked about in one query at most.</summary>
    internal const int Batch = 500;

    private sealed record Open(HubCallerContext Context, LiveCredential Credential);

    private readonly ConcurrentDictionary<string, Open> _open = new();
    /// <summary>Connections a change named, waiting for the next gathered check.</summary>
    private readonly ConcurrentDictionary<string, byte> _due = new();
    /// <summary>One check at a time (the gathered changes' and the timer's).</summary>
    private readonly SemaphoreSlim _checking = new(1, 1);
    /// <summary>1 while a gathered check is scheduled or running.</summary>
    private int _gathering;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<LiveConnections> _log;

    public LiveConnections(SessionStore sessions, IServiceScopeFactory scopes, ILogger<LiveConnections> log)
    {
        _scopes = scopes;
        _log = log;
        sessions.Changed += change => Due(change.SessionId is { } sid ? o => o.Credential.SessionId == sid
            : change.UserId is { } uid ? o => o.Credential.UserId == uid
            : _ => true);
    }

    /// <summary>Open connections (tests).</summary>
    internal int Count => _open.Count;

    /// <summary>Gathered checks run so far (tests).</summary>
    internal int GatheredChecks;

    /// <summary>A connection opened: kept, and checked at once. False — and the connection ended — when its credential no
    /// longer gets in or cannot be checked now: it is let in only once it is known to be allowed.</summary>
    public async Task<bool> Opened(HubCallerContext context, LiveCredential credential)
    {
        var open = new Open(context, credential);
        _open[context.ConnectionId] = open;
        bool valid;
        try
        {
            using var scope = _scopes.CreateScope();
            valid = (await scope.ServiceProvider.GetRequiredService<ILiveCredentialCheck>().StillValid([credential], context.ConnectionAborted))
                .Contains(credential);
        }
        catch (Exception e)
        {
            if (!context.ConnectionAborted.IsCancellationRequested) _log.LogWarning(e, "A live connection could not be checked as it opened");
            valid = false;
        }
        if (!valid) End(open);
        return valid;
    }

    public void Closed(string connectionId)
    {
        _open.TryRemove(connectionId, out _);
        _due.TryRemove(connectionId, out _);
    }

    /// <summary>The API token was revoked or replaced: its connections are checked with the next gathered check.</summary>
    public void TokenChanged(Guid tokenId)
    {
        var sid = "api:" + tokenId;
        Due(o => o.Credential.SessionId == sid);
    }

    /// <summary>Every open connection is checked now (what the timer does; tests).</summary>
    internal Task CheckAll(CancellationToken ct = default) => Check([.. _open.Values], ct);

    /// <summary>The connections <paramref name="which"/> picks are due for the next gathered check. Called by the change
    /// (it reads the open connections without locking them and never throws).</summary>
    private void Due(Func<Open, bool> which)
    {
        var any = false;
        foreach (var (id, o) in _open)
            if (which(o))
            {
                _due[id] = 0;
                any = true;
            }
        if (any && Interlocked.Exchange(ref _gathering, 1) == 0)
            // on a flow of its own: the check reads what is committed, on a connection of its own
            using (ExecutionContext.SuppressFlow()) _ = Task.Run(GatherAndCheck);
    }

    /// <summary>Waits <see cref="Gather"/>, checks the connections due then, and goes on while changes named more.</summary>
    private async Task GatherAndCheck()
    {
        while (true)
        {
            try
            {
                await Task.Delay(Gather);
                var open = new List<Open>();
                foreach (var (id, _) in _due)
                    if (_due.TryRemove(id, out _) && _open.TryGetValue(id, out var o)) open.Add(o);
                if (open.Count > 0)
                {
                    Interlocked.Increment(ref GatheredChecks);
                    await Check(open, CancellationToken.None);
                }
            }
            catch (Exception e) { _log.LogWarning(e, "Live connections could not be checked"); }
            Volatile.Write(ref _gathering, 0);
            // a change that named connections after this round took them: another round, unless one started meanwhile
            if (_due.IsEmpty || Interlocked.Exchange(ref _gathering, 1) == 1) return;
        }
    }

    /// <summary>The connections <paramref name="open"/> are checked, <see cref="Batch"/> credentials a query, and those whose
    /// credential no longer gets in are ended (the client hears the connection close; reconnecting is refused like any
    /// request). A batch that cannot be checked now ends none of its connections: they are checked again within a minute.</summary>
    private async Task Check(List<Open> open, CancellationToken ct)
    {
        if (open.Count == 0) return;
        await _checking.WaitAsync(ct);
        try
        {
            foreach (var batch in open.GroupBy(o => o.Credential).Chunk(Batch))
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    var valid = await scope.ServiceProvider.GetRequiredService<ILiveCredentialCheck>().StillValid([.. batch.Select(g => g.Key)], ct);
                    foreach (var o in batch.Where(g => !valid.Contains(g.Key)).SelectMany(g => g)) End(o);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) { _log.LogWarning(e, "Live connections could not be checked"); }
            }
        }
        finally { _checking.Release(); }
    }

    private void End(Open o)
    {
        _open.TryRemove(new KeyValuePair<string, Open>(o.Context.ConnectionId, o));
        _due.TryRemove(o.Context.ConnectionId, out _);
        o.Context.Abort();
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
