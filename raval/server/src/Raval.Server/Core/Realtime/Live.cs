using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Security;

namespace Raval.Core.Realtime;

/// <summary>
/// One SignalR hub: each signed-in person joins the group "u:{id}"; the server pushes {type, data}. A connection lasts only
/// as long as the session or API token that opened it would still get in (<see cref="LiveConnections"/>), and a token
/// reaches the hub only with the "live" scope (the API token scope middleware).
/// </summary>
[Authorize]
public sealed class LiveHub(LiveConnections connections, ProxyWatch proxies) : Hub
{
    public const string Path = "/hubs/live";

    public override async Task OnConnectedAsync()
    {
        if (Context.User?.FindFirst("sub")?.Value is not { } sub || !Guid.TryParse(sub, out var userId)
            || Context.User.FindFirst("sid")?.Value is not { Length: > 0 } sid || Context.GetHttpContext() is not { } http)
        {
            Context.Abort();
            return;
        }
        // checked before it hears anything: a credential that no longer gets in (or cannot be checked now) ends it
        if (!await connections.Opened(Context, new LiveCredential(sid, userId, ClientAddress.Of(http, proxies)))) return;
        await Groups.AddToGroupAsync(Context.ConnectionId, "u:" + userId);
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Closed(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}

/// <summary>What changed for one person in an engine transaction: the cases and tasks of theirs it touched.</summary>
public sealed class KartableChange
{
    public HashSet<Guid> Instances { get; } = [];
    public HashSet<Guid> Tasks { get; } = [];
}

/// <param name="feed">Where the news goes instead of the hub: rows the browsers ask for (the web edition, which holds no
/// connection open: <see cref="Raval.App.Web.LiveFeed"/>); null on a server of one's own.</param>
public sealed class LiveEvents(IHubContext<LiveHub> hub, Raval.App.Web.LiveFeed? feed = null)
{
    /// <summary>A person hears of kartable changes at most once per window (the first change at once).</summary>
    public static readonly TimeSpan KartableWindow = TimeSpan.FromSeconds(1.5);
    private const int MaxIdsPerPush = 100;

    private sealed class Pending
    {
        public DateTime NextAt;
        public bool Scheduled;
        public bool All;
        public readonly HashSet<Guid> Instances = [];
        public readonly HashSet<Guid> Tasks = [];
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Pending> _kartable = new();

    /// <summary>
    /// "kartable.changed" for the people affected by an engine transaction, coalesced per person: the first change in a
    /// window goes out at once, the later ones in one push at the end of the window, naming every case and task that
    /// changed for that person (or <c>all</c> when there were many). A busy group queue — every new, claimed or released
    /// task of it reaches all its members — so costs each member one push and one refresh per window, not one per task
    /// event. Each person hears only of their own cases and tasks: one transaction can span cases with different people
    /// (a call activity opens the child case in the parent's step), and a push never names a case a person cannot open.
    /// </summary>
    public Task KartableChanged(IReadOnlyDictionary<Guid, KartableChange> changes)
    {
        // browsers ask for rows every so often, so nothing is gathered over time: a push left for later might be lost with
        // the paused process
        if (feed is not null)
            return feed.Add([.. changes.Select(x => (x.Key, x.Value.Instances.Count + x.Value.Tasks.Count > MaxIdsPerPush
                ? Data([], [], all: true) : Data(x.Value.Instances, x.Value.Tasks, all: false)))], "kartable.changed");
        var now = DateTime.UtcNow;
        var atOnce = new List<(Guid User, object Data)>();
        foreach (var (u, change) in changes)
        {
            var p = _kartable.GetOrAdd(u, _ => new Pending());
            lock (p)
            {
                if (!p.Scheduled && now >= p.NextAt)
                {
                    p.NextAt = now + KartableWindow;
                    atOnce.Add((u, change.Instances.Count + change.Tasks.Count > MaxIdsPerPush
                        ? Data([], [], all: true) : Data(change.Instances.ToArray(), change.Tasks.ToArray(), all: false)));
                    continue;
                }
                Merge(p, change.Instances, change.Tasks);
                if (p.Scheduled) continue;
                p.Scheduled = true;
                var user = u;
                _ = Task.Delay(p.NextAt > now ? p.NextAt - now : TimeSpan.Zero).ContinueWith(_ => FlushKartable(user), TaskScheduler.Default);
            }
        }
        return atOnce.Count == 0 ? Task.CompletedTask
            : Task.WhenAll(atOnce.Select(x => hub.Clients.Group("u:" + x.User).SendAsync("event", new { type = "kartable.changed", data = x.Data })));
    }

    private static void Merge(Pending p, IReadOnlyCollection<Guid> instances, IReadOnlyCollection<Guid> tasks)
    {
        if (p.All) return;
        p.Instances.UnionWith(instances);
        p.Tasks.UnionWith(tasks);
        if (p.Instances.Count + p.Tasks.Count <= MaxIdsPerPush) return;
        p.All = true;
        p.Instances.Clear();
        p.Tasks.Clear();
    }

    private static object Data(IEnumerable<Guid> instances, IEnumerable<Guid> tasks, bool all) => new { instances, tasks, all };

    private async Task FlushKartable(Guid user)
    {
        if (!_kartable.TryGetValue(user, out var p)) return;
        object data;
        lock (p)
        {
            data = Data(p.Instances.ToArray(), p.Tasks.ToArray(), p.All);
            p.Instances.Clear();
            p.Tasks.Clear();
            p.All = false;
            p.Scheduled = false;
            p.NextAt = DateTime.UtcNow + KartableWindow;
        }
        try { await hub.Clients.Group("u:" + user).SendAsync("event", new { type = "kartable.changed", data }); }
        catch { /* live push is best effort */ }
    }

    public Task ToUser(Guid userId, string type, object? data = null) =>
        feed is not null ? feed.Add([userId], type, data) : hub.Clients.Group("u:" + userId).SendAsync("event", new { type, data });

    public Task ToUsers(IEnumerable<Guid> userIds, string type, object? data = null) =>
        feed is not null ? feed.Add([.. userIds], type, data) : hub.Clients.Groups(userIds.Distinct().Select(u => "u:" + u).ToList()).SendAsync("event", new { type, data });

    public Task ToAll(string type, object? data = null) => feed is not null ? feed.Add(null, type, data) : hub.Clients.All.SendAsync("event", new { type, data });
}

public sealed record NotificationInput(Guid UserId, string Kind, string Title, string? Body = null, string? Link = null, object? Data = null,
    // also deliver by email/SMS when the person's preferences and the settings allow
    bool Deliver = true);

/// <summary>
/// In-app notifications (core.notifications) with a live push, plus delivery by email/SMS through the
/// "notify.deliver" job (notify lane). Inside a transaction use <see cref="Add"/> and call <see cref="Flush"/>
/// after commit (the request pipeline and the job worker flush leftovers automatically).
/// </summary>
public sealed class Notifier(Db db, LiveEvents live, JobQueue queue)
{
    private readonly List<Guid> _pending = [];

    public async Task Add(NpgsqlTransaction tx, NotificationInput n, CancellationToken ct = default)
    {
        var id = Uuid7.New();
        await tx.Connection!.ExecuteAsync(tx.Cmd("""
            insert into core.notifications (id, user_id, kind, title, body, link, data) values (@id, @UserId, @Kind, @Title, @Body, @Link, @data)
            """, new { id, n.UserId, n.Kind, n.Title, n.Body, n.Link, data = new Jsonb(n.Data is null ? null : JsonSerializer.Serialize(n.Data, Json.Options)) }, ct));
        if (n.Deliver) await queue.Enqueue(Lanes.Notify, "notify.deliver", new { notificationId = id }, new EnqueueOptions(OwnerId: n.UserId, MaxAttempts: 4), tx, ct);
        lock (_pending) _pending.Add(n.UserId);
    }

    public async Task Send(NotificationInput n, CancellationToken ct = default)
    {
        await db.Tx(async (_, tx) => await Add(tx, n, ct), ct);
        await Flush();
    }

    public async Task Flush()
    {
        Guid[] users;
        lock (_pending) { users = [.. _pending.Distinct()]; _pending.Clear(); }
        if (users.Length > 0) await live.ToUsers(users, "notifications.changed");
    }
}

/// <summary>Pushes leftover notification events when a request ends.</summary>
public sealed class NotifierFlushMiddleware(RequestDelegate next)
{
    public async Task Invoke(HttpContext ctx, Notifier notifier)
    {
        await next(ctx);
        try { await notifier.Flush(); } catch { /* live push is best effort */ }
    }
}
