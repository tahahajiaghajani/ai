using Raval.App;
using Raval.Core.Persian;
using Raval.Core.Resources;

namespace Raval.Core.Jobs;

/// <summary>
/// How long one run of a job may take. The limit of a kind is, in this order: the queue settings' minutes for the kind,
/// the handler's own <see cref="IJobHandler.TimeLimit"/> (a backup takes hours), the settings' minutes for its lane,
/// the lane's default below. At the limit the handler's token is cancelled and the run counts as a failed attempt
/// (retried after the backoff, dead after the last); a handler that does not stop within the grace is given up: its
/// worker takes the next job and the run is recorded the same way (<see cref="JobWorker"/>).
/// </summary>
public static class JobLimits
{
    public static readonly IReadOnlyDictionary<string, TimeSpan> LaneDefaults = new Dictionary<string, TimeSpan>
    {
        [Lanes.Engine] = TimeSpan.FromMinutes(10),
        [Lanes.Ai] = TimeSpan.FromMinutes(60),
        [Lanes.Ingest] = TimeSpan.FromMinutes(60),
        [Lanes.Notify] = TimeSpan.FromMinutes(10),
        [Lanes.Reports] = TimeSpan.FromMinutes(60),
        [Lanes.System] = TimeSpan.FromMinutes(120),
    };

    /// <summary>A lane that is none of <see cref="Lanes.All"/>.</summary>
    public static readonly TimeSpan OtherLanes = TimeSpan.FromMinutes(60);

    /// <summary>The largest limit the settings take: a week.</summary>
    public const int MaxMinutes = 7 * 24 * 60;

    public static TimeSpan LaneDefault(string lane) => LaneDefaults.TryGetValue(lane, out var t) ? t : OtherLanes;

    /// <summary>The limit of a run and where it comes from: "kind" or "lane" (the settings), "handler", "default", or
    /// "edition" where <paramref name="longest"/> is what decides.</summary>
    /// <param name="longest">the longest run there is whatever the others say: the web edition's, whose work runs inside
    /// requests (<see cref="Longest"/>); null on a server of one's own</param>
    public static (TimeSpan Limit, string Source) For(string kind, string lane, TimeSpan? handler, QueueSettings q, TimeSpan? longest = null)
    {
        var own = Own(kind, lane, handler, q);
        return longest is { } most && own.Limit > most ? (most, "edition") : own;
    }

    private static (TimeSpan Limit, string Source) Own(string kind, string lane, TimeSpan? handler, QueueSettings q)
    {
        if (q.TimeLimitMinutes.TryGetValue(kind, out var k) && k > 0) return (TimeSpan.FromMinutes(k), "kind");
        if (handler is { } h && h > TimeSpan.Zero) return (h, "handler");
        if (q.TimeLimitMinutes.TryGetValue(lane, out var l) && l > 0) return (TimeSpan.FromMinutes(l), "lane");
        return (LaneDefault(lane), "default");
    }

    /// <summary>The longest run of a job on this server (null: no more than its own limits say).</summary>
    public static TimeSpan? Longest(RavalOptions options) => options.Web.Enabled ? Raval.App.Web.WebEdition.RunLimit : null;

    /// <summary>How long after its cancellation a run is waited for before it is given up: a tenth of the limit,
    /// between 2 seconds and a minute.</summary>
    public static TimeSpan Grace(TimeSpan limit) =>
        TimeSpan.FromTicks(Math.Clamp(limit.Ticks / 10, TimeSpan.FromSeconds(2).Ticks, TimeSpan.FromMinutes(1).Ticks));

    /// <summary>The limit in Persian words ("۱۰ دقیقه", "۲ ساعت", "۵ ثانیه").</summary>
    public static string Describe(TimeSpan t)
    {
        string N(double n) => PersianText.FormatNumber((decimal)Math.Round(n, 1), n % 1 == 0 ? 0 : 1);
        return t.TotalMinutes < 1 ? $"{N(t.TotalSeconds)} ثانیه"
            : t.TotalHours < 1 || t.TotalMinutes % 60 != 0 ? $"{N(t.TotalMinutes)} دقیقه"
            : $"{N(t.TotalHours)} ساعت";
    }

    /// <summary>The error a run that reached its limit records.</summary>
    public static string TimedOut(TimeSpan limit) => $"مهلت اجرای کار ({Describe(limit)}) به پایان رسید و کار متوقف شد.";

    /// <summary>The error a run that did not stop after its limit records.</summary>
    public static string GivenUp(TimeSpan limit) =>
        $"مهلت اجرای کار ({Describe(limit)}) به پایان رسید و کار به درخواست توقف پاسخ نداد؛ کارگر آن آزاد شد.";
}
