using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;

namespace Raval.Core.Realtime;

/// <summary>One SignalR hub: each signed-in person joins the group "u:{id}"; the server pushes {type, data}.</summary>
[Authorize]
public sealed class LiveHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        var id = Context.User?.FindFirst("sub")?.Value;
        if (id is not null) await Groups.AddToGroupAsync(Context.ConnectionId, "u:" + id);
        await base.OnConnectedAsync();
    }
}

public sealed class LiveEvents(IHubContext<LiveHub> hub)
{
    public Task ToUser(Guid userId, string type, object? data = null) =>
        hub.Clients.Group("u:" + userId).SendAsync("event", new { type, data });

    public Task ToUsers(IEnumerable<Guid> userIds, string type, object? data = null) =>
        hub.Clients.Groups(userIds.Distinct().Select(u => "u:" + u).ToList()).SendAsync("event", new { type, data });

    public Task ToAll(string type, object? data = null) => hub.Clients.All.SendAsync("event", new { type, data });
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
        var id = Guid.CreateVersion7();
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
