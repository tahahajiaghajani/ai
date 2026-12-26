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
/// The backlog caps of work people ask for (<see cref="EnqueueOptions.Admit"/>: uploads, reindexing, document summaries;
/// automation runs and the feeding of a library's reindex wait instead): at most <see cref="QueueSettings.MaxQueuedPerOwner"/>
/// queued jobs of one owner in a lane and <see cref="QueueSettings.MaxQueuedPerLane"/> queued jobs in a lane (0 = the
/// hardware profile's). Over them a person is told in Persian when to try again; the system's own work (process
/// continuations, timers, notifications, the steps that follow a job) is never refused, so a full lane slows people down
/// and loses nothing already accepted.
/// <para>
/// What is counted is the work waiting for a worker now: jobs due (a timer a month away, a job deferred, waits for no one
/// and fills no lane), and in two classes that each have the caps — bulk work (negative priority, which runs off-peak or on
/// an idle machine) apart from everything else. A library's reindex queued during the day never fills the lane that
/// people's uploads need, nor does a day's worth of uploads keep a reindex out.
/// </para>
/// <para>Every count reads at most the cap's worth of index entries: the priorities of the class with queued work are found
/// by a skip scan (one probe each), and each priority's due jobs — of the lane on <c>jobs_due_idx</c>, of an owner on
/// <c>jobs_fair_idx</c> — are read up to the cap. The lane's count is read at most every few seconds per lane and class
/// and counted up between reads (the caps are soft by a burst).</para>
/// </summary>
public sealed class Backlog(SettingsService settings, HardwareProfile profile)
{
    private static readonly TimeSpan LaneCountAge = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<(string Lane, bool Bulk), (DateTime At, long Count)> _lanes = new();
    private readonly ConcurrentDictionary<string, (DateTime At, int Seconds)> _retry = new();

    /// <summary>The caps in force: the queue settings', else the hardware profile's.</summary>
    public async Task<(int PerOwner, int PerLane)> Caps(CancellationToken ct = default)
    {
        var q = await settings.Get<QueueSettings>(ct);
        return (q.MaxQueuedPerOwner > 0 ? q.MaxQueuedPerOwner : profile.BacklogPerOwner,
                q.MaxQueuedPerLane > 0 ? q.MaxQueuedPerLane : profile.BacklogPerLane);
    }

    /// <summary>Refuses one more job of <paramref name="owner"/> in the lane when it does not fit (see <see cref="Room(NpgsqlConnection, NpgsqlTransaction?, string, Guid, long, bool, CancellationToken)"/>;
    /// a negative <paramref name="priority"/> is bulk work, counted with bulk work).</summary>
    public async Task Admit(NpgsqlConnection c, NpgsqlTransaction? tx, string lane, Guid owner, int priority, CancellationToken ct)
    {
        var bulk = priority < 0;
        if (await Room(c, tx, lane, owner, 1, bulk, ct) is { Full: { } full }) throw new QueueFullException(full);
        Queued(lane, bulk, 1);
    }

    /// <summary>Jobs a producer queued after asking <see cref="Room(NpgsqlConnection, NpgsqlTransaction?, string, Guid, long, bool, CancellationToken)"/>:
    /// counted up until the next read of the lane, so a burst between two reads is not let through whole.</summary>
    public void Queued(string lane, bool bulk, long added)
    {
        if (added > 0) _lanes.AddOrUpdate((lane, bulk), _ => (DateTime.MinValue, added), (_, x) => (x.At, x.Count + added));
    }

    /// <summary>How many more jobs of <paramref name="owner"/> (not bulk work) fit in the lane: see the overload.</summary>
    public Task<(long Fits, BacklogFull? Full)> Room(NpgsqlConnection c, NpgsqlTransaction? tx, string lane, Guid owner, long wanted, CancellationToken ct) =>
        Room(c, tx, lane, owner, wanted, bulk: false, ct);

    /// <summary>
    /// How many more jobs of <paramref name="owner"/> (<see cref="Guid.Empty"/>: the system's, jobs without an owner) fit in
    /// the lane, up to <paramref name="wanted"/>, and why no more do when that is fewer: counted among bulk work with
    /// <paramref name="bulk"/>, else among the rest; read on the caller's connection, inside its transaction when it has one.
    /// </summary>
    public async Task<(long Fits, BacklogFull? Full)> Room(NpgsqlConnection c, NpgsqlTransaction? tx, string lane, Guid owner, long wanted, bool bulk, CancellationToken ct)
    {
        var (perOwner, perLane) = await Caps(ct);
        var (lo, hi) = Class(bulk);
        var mine = await c.ExecuteScalarAsync<long>(Cmd(tx, OwnerCount, new { lane, owner, lo, hi, cap = perOwner }, ct));
        var all = await LaneCount(c, tx, lane, bulk, perLane, ct);
        var fits = Math.Max(0, Math.Min(Math.Min(perOwner - mine, perLane - all), wanted));
        if (fits >= wanted) return (fits, null);
        var retry = await RetryAfter(c, tx, lane, ct);
        var wait = Wait(retry);
        var name = Lanes.Persian(lane);
        var full = perOwner - mine <= perLane - all
            ? new BacklogFull(lane, "owner", perOwner, retry, bulk
                ? $"{Fa(perOwner)} کار انبوه شما در صف «{name}» در انتظار است و بیش از این پذیرفته نمی‌شود؛ {wait} دوباره تلاش کنید."
                : $"{Fa(perOwner)} کار شما در صف «{name}» در انتظار است و بیش از این پذیرفته نمی‌شود؛ {wait} دوباره تلاش کنید.")
            : new BacklogFull(lane, "lane", perLane, retry, bulk
                ? $"کارهای انبوه صف «{name}» به سقف خود رسیده‌اند ({Fa(all)} کار در انتظار)؛ {wait} دوباره تلاش کنید."
                : $"صف «{name}» پر است ({Fa(all)} کار در انتظار)؛ {wait} دوباره تلاش کنید.");
        return (fits, full);
    }

    /// <summary>The priorities of a class: bulk work below 0, everything else from 0 up.</summary>
    private static (int Lo, int Hi) Class(bool bulk) => bulk ? (int.MinValue, -1) : (0, int.MaxValue);

    /// <summary>The priorities between @lo and @hi with queued jobs in the lane, due or not: one probe of
    /// <c>jobs_due_idx</c> each (a lane has a handful), whatever the backlog.</summary>
    private const string Priorities = """
        with recursive c (p) as (
          (select priority from core.jobs
            where lane = @lane and status = 'queued' and priority between @lo and @hi
            order by priority desc limit 1)
          union all
          select (select priority from core.jobs
                   where lane = @lane and status = 'queued' and priority >= @lo and priority < c.p
                   order by priority desc limit 1)
          from c where c.p is not null
        )
        """;

    /// <summary>The owner's due jobs of the class, up to @cap: per priority on <c>jobs_fair_idx</c> (lane, priority, owner, run_at, id).</summary>
    private static readonly string OwnerCount = Priorities + $"""
        select count(*) from (
          select 1 from c cross join lateral (
            select 1 from core.jobs
             where lane = @lane and status = 'queued' and priority = c.p and {FairClaim.OwnerKey} = @owner and run_at <= now()
             limit @cap) x
          limit @cap) s
        """;

    /// <summary>The lane's due jobs of the class, up to @cap: per priority on <c>jobs_due_idx</c> (lane, priority, run_at).</summary>
    private const string LaneDue = Priorities + """
        select count(*) from (
          select 1 from c cross join lateral (
            select 1 from core.jobs
             where lane = @lane and status = 'queued' and priority = c.p and run_at <= now()
             limit @cap) x
          limit @cap) s
        """;

    /// <summary>The due jobs of a lane's class, up to <paramref name="cap"/>: read again when the last reading is a few seconds old.</summary>
    private async Task<long> LaneCount(NpgsqlConnection c, NpgsqlTransaction? tx, string lane, bool bulk, int cap, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_lanes.TryGetValue((lane, bulk), out var x) && now - x.At < LaneCountAge) return x.Count;
        var (lo, hi) = Class(bulk);
        var n = await c.ExecuteScalarAsync<long>(Cmd(tx, LaneDue, new { lane, lo, hi, cap }, ct));
        _lanes[(lane, bulk)] = (now, n);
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
