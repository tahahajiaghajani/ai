using System.Collections.Concurrent;
using System.Globalization;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Settings;

namespace Raval.Core.Jobs;

/// <summary>Work a person asked for is refused because its lane's backlog is full: 429 with Retry-After.</summary>
public sealed class QueueFullException : ApiException
{
    public int RetryAfterSeconds { get; }

    public QueueFullException(BacklogFull full) : base(429, "queue_full", full.Message)
    {
        RetryAfterSeconds = full.RetryAfterSeconds;
        // the error middleware turns extra.retryAfter into the Retry-After header
        Extra = new { retryAfter = RetryAfterSeconds, lane = full.Lane, cap = full.Cap };
    }
}

/// <summary>Why one more job of an owner does not fit in a lane now: their own backlog ("owner") or the lane's ("lane").</summary>
public sealed record BacklogFull(string Lane, string Reason, long Cap, int RetryAfterSeconds, string Message);

/// <summary>
/// The backlog caps of work people ask for (<see cref="EnqueueOptions.Admit"/>: uploads, reindexing, document summaries; automation runs wait instead): at
/// most <see cref="QueueSettings.MaxQueuedPerOwner"/> queued jobs of one owner in a lane and
/// <see cref="QueueSettings.MaxQueuedPerLane"/> queued jobs in a lane (0 = the hardware profile's). Over them a person is
/// told in Persian when to try again; the system's own work (process continuations, timers, notifications, the steps that
/// follow a job) is never refused, so a full lane slows people down and loses nothing already accepted.
/// <para>The owner's count reads at most the cap's worth of <c>jobs_owner_queued_idx</c> (migration 0022); the lane's is
/// read at most every few seconds per lane and counted up between reads (the caps are soft by a burst).</para>
/// </summary>
public sealed class Backlog(SettingsService settings, HardwareProfile profile)
{
    private static readonly TimeSpan LaneCountAge = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<string, (DateTime At, long Count)> _lanes = new();
    private readonly ConcurrentDictionary<string, (DateTime At, int Seconds)> _retry = new();

    /// <summary>The caps in force: the queue settings', else the hardware profile's.</summary>
    public async Task<(int PerOwner, int PerLane)> Caps(CancellationToken ct = default)
    {
        var q = await settings.Get<QueueSettings>(ct);
        return (q.MaxQueuedPerOwner > 0 ? q.MaxQueuedPerOwner : profile.BacklogPerOwner,
                q.MaxQueuedPerLane > 0 ? q.MaxQueuedPerLane : profile.BacklogPerLane);
    }

    /// <summary>Refuses one more job of <paramref name="owner"/> in the lane when it does not fit (see <see cref="Room"/>).</summary>
    public async Task Admit(NpgsqlConnection c, NpgsqlTransaction? tx, string lane, Guid owner, CancellationToken ct)
    {
        if (await Room(c, tx, lane, owner, 1, ct) is { Full: { } full }) throw new QueueFullException(full);
        // counted up until the next read of the lane, so a burst between two reads is not let through whole
        _lanes.AddOrUpdate(lane, _ => (DateTime.MinValue, 1), (_, x) => (x.At, x.Count + 1));
    }

    /// <summary>
    /// How many more jobs of <paramref name="owner"/> fit in the lane (up to <paramref name="wanted"/>), and why no more do
    /// when that is fewer: read on the caller's connection, inside its transaction when it has one.
    /// </summary>
    public async Task<(long Fits, BacklogFull? Full)> Room(NpgsqlConnection c, NpgsqlTransaction? tx, string lane, Guid owner, long wanted, CancellationToken ct)
    {
        var (perOwner, perLane) = await Caps(ct);
        var mine = await c.ExecuteScalarAsync<long>(Cmd(tx, """
            select count(*) from (select 1 from core.jobs where lane = @lane and owner_id = @owner and status = 'queued' limit @perOwner) s
            """, new { lane, owner, perOwner }, ct));
        var all = await LaneCount(c, tx, lane, perLane, ct);
        var fits = Math.Max(0, Math.Min(Math.Min(perOwner - mine, perLane - all), wanted));
        if (fits >= wanted) return (fits, null);
        var retry = await RetryAfter(c, tx, lane, ct);
        var wait = Wait(retry);
        var name = Lanes.Persian(lane);
        var full = perOwner - mine <= perLane - all
            ? new BacklogFull(lane, "owner", perOwner, retry,
                $"{Fa(perOwner)} کار شما در صف «{name}» در انتظار است و بیش از این پذیرفته نمی‌شود؛ {wait} دوباره تلاش کنید.")
            : new BacklogFull(lane, "lane", perLane, retry,
                $"صف «{name}» پر است ({Fa(all)} کار در انتظار)؛ {wait} دوباره تلاش کنید.");
        return (fits, full);
    }

    /// <summary>The queued jobs of a lane, up to <paramref name="cap"/>: read again when the last reading is a few seconds old.</summary>
    private async Task<long> LaneCount(NpgsqlConnection c, NpgsqlTransaction? tx, string lane, int cap, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_lanes.TryGetValue(lane, out var x) && now - x.At < LaneCountAge) return x.Count;
        var n = await c.ExecuteScalarAsync<long>(Cmd(tx, """
            select count(*) from (select 1 from core.jobs where lane = @lane and status = 'queued' limit @cap) s
            """, new { lane, cap }, ct));
        _lanes[lane] = (now, n);
        return n;
    }

    /// <summary>When to try again: the time the lane took for ten jobs over the last ten minutes (15 seconds to 10 minutes;
    /// 10 minutes when it finished none, paused or stuck). Read on <c>jobs_finished_idx</c>, at most every few seconds per
    /// lane, so a storm of refused requests does not count the same jobs again and again.</summary>
    private async Task<int> RetryAfter(NpgsqlConnection c, NpgsqlTransaction? tx, string lane, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_retry.TryGetValue(lane, out var x) && now - x.At < LaneCountAge) return x.Seconds;
        var done = await c.ExecuteScalarAsync<long>(Cmd(tx, """
            select count(*) from core.jobs
            where finished_at > now() - interval '10 minutes' and status in ('done','cancelled','dead','failed') and lane = @lane
            """, new { lane }, ct));
        var seconds = done == 0 ? 600 : (int)Math.Clamp(Math.Ceiling(600.0 / done * 10), 15, 600);
        _retry[lane] = (now, seconds);
        return seconds;
    }

    /// <summary>A wait in words: «۴۵ ثانیهٔ دیگر», «۳ دقیقهٔ دیگر».</summary>
    public static string Wait(int seconds) =>
        seconds < 120 ? $"{Fa(seconds)} ثانیهٔ دیگر" : $"{Fa((long)Math.Ceiling(seconds / 60.0))} دقیقهٔ دیگر";

    private static CommandDefinition Cmd(NpgsqlTransaction? tx, string sql, object args, CancellationToken ct) =>
        tx is null ? new CommandDefinition(sql, args, cancellationToken: ct) : tx.Cmd(sql, args, ct);

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));
}
