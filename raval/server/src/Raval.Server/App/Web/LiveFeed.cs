using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Data;
using Raval.Core.Http;

namespace Raval.App.Web;

/// <summary>
/// Live news without an open connection (the web edition: a connection held open would keep its process running, and paid
/// for, all day): what the hub would push is a row of core.live_events for a few minutes, and a browser asks for the rows
/// after the last one it has (<c>GET /api/live?after=</c>) — often while someone is at it, rarely while nobody is, never in
/// a tab out of sight (web: <c>app/news.ts</c>).
/// </summary>
public sealed class LiveFeed(Db db)
{
    /// <summary>News older than this is gone: a browser away for longer reads its pages anew when it comes back.</summary>
    internal const int KeepMinutes = 15;
    private const int Most = 200;

    /// <param name="users">whom it is for; null: everyone</param>
    public Task Add(IReadOnlyCollection<Guid>? users, string type, object? data)
    {
        var json = new Jsonb(data is null ? null : JsonSerializer.SerializeToNode(data, Json.Options));
        if (users is null) return db.Exec("insert into core.live_events (type, data) values (@type, @json)", new { type, json });
        return users.Count == 0 ? Task.CompletedTask
            : db.Exec("insert into core.live_events (user_id, type, data) select u, @type, @json from unnest(@users::uuid[]) u", new { users = users.Distinct().ToArray(), type, json });
    }

    /// <summary>News of one kind that says something else to each person.</summary>
    public Task Add(IReadOnlyList<(Guid User, object Data)> news, string type) =>
        news.Count == 0 ? Task.CompletedTask
        : db.Exec("insert into core.live_events (user_id, type, data) select u, @type, d::jsonb from unnest(@users::uuid[], @data::text[]) as x(u, d)",
            new { type, users = news.Select(n => n.User).ToArray(), data = news.Select(n => JsonSerializer.Serialize(n.Data, Json.Options)).ToArray() });

    public sealed record News(long Last, bool Missed, List<JsonObject> Events);

    /// <summary>
    /// The news of a person after <paramref name="after"/> (null: none yet, only where to go on from). Ids are given before
    /// their rows are committed, so a row may appear after one with a higher id: those of the last seconds are sent again,
    /// and the browser skips the ones it has had. <see cref="News.Missed"/>: more happened than is kept or sent, so the
    /// pages read everything anew.
    /// </summary>
    public async Task<News> Read(Guid user, long? after, CancellationToken ct)
    {
        if (after is not { } from)
            return new(await db.Scalar<long?>("select max(id) from core.live_events", ct: ct) ?? 0, false, []);
        var rows = await db.Rows($"""
            select id, type, data from core.live_events
            where (user_id = @user or user_id is null)
              and (id > @from or (id > @from - 1000 and created_at > now() - interval '5 seconds'))
            order by id limit {Most + 1}
            """, new { user, from }, ct);
        var missed = rows.Count > Most;
        if (missed) rows.RemoveRange(Most, rows.Count - Most);
        var last = Math.Max(from, missed ? await db.Scalar<long?>("select max(id) from core.live_events", ct: ct) ?? from
            : rows.Count > 0 ? rows[^1]["id"]!.GetValue<long>() : from);
        return new(last, missed, rows);
    }

    internal Task Prune(CancellationToken ct) =>
        db.Exec($"delete from core.live_events where created_at < now() - interval '{KeepMinutes} minutes'", ct: ct);
}
