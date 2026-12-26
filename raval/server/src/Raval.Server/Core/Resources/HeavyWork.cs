using System.Threading.RateLimiting;
using Raval.Core.Jobs;

namespace Raval.Core.Resources;

/// <summary>
/// Requests that hold the server's CPU and the database for long share server-wide lines sized by the hardware profile,
/// so a burst of them waits its turn instead of starving everyone else (the per-person request rate does not stop a
/// hundred people pressing «Excel» at nine o'clock). Endpoints join a line with <c>.RequireRateLimiting(policy)</c>:
/// <list type="bullet">
/// <item><see cref="Files"/>: whole files built or read in the request — Excel/CSV exports of forms, reports and the audit
/// log, Excel imports and their previews, user imports and exports. <see cref="HardwareProfile.HeavyRequests"/> at once,
/// four times as many waiting.</item>
/// <item><see cref="Reports"/>: report and dashboard runs and ad-hoc queries, the pages people look at. Up to a third of the
/// database pool at once, so the rest of the application always has connections; many may wait (a morning's dashboards
/// open a moment later rather than fail).</item>
/// <item><see cref="Drafts"/>: a form or a process drafted from a Persian description (the agents of docs/spec/COMPOSER.md §9): the rules
/// read the whole text on one processor, for seconds when it is long. As many at once as files, four times as many waiting. It is no
/// endpoint's policy: a draft may wait minutes for a model, which takes none of these processors, so the agents take the line in
/// their handlers (<see cref="DraftLine"/>: a share of each person's, and the place given back while a model answers).</item>
/// </list>
/// Waiting requests go oldest first and leave the line when their caller goes away; past the line they are refused with
/// 429, a Persian title and Retry-After (<see cref="Refusal"/>).
/// </summary>
public static class HeavyWork
{
    public const string Files = "heavy";
    public const string Reports = "reports";
    public const string Drafts = "drafts";

    /// <summary>The wait a refused request is told (the work in the line ahead of it takes about this long).</summary>
    public const int RetryAfterSeconds = 30;

    public static ConcurrencyLimiterOptions FilesLine(HardwareProfile profile) => new()
    {
        PermitLimit = profile.HeavyRequests,
        QueueLimit = profile.HeavyRequests * 4,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    };

    public static ConcurrencyLimiterOptions ReportsLine(HardwareProfile profile) => new()
    {
        PermitLimit = Math.Max(2, profile.DbPoolSize / 3),
        QueueLimit = 200,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    };

    public static ConcurrencyLimiterOptions DraftsLine(HardwareProfile profile) => new()
    {
        PermitLimit = profile.HeavyRequests,
        QueueLimit = profile.HeavyRequests * 4,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    };

    /// <summary>Whether an endpoint's policy is one of these lines (the drafts' is taken in the handlers, <see cref="DraftLine"/>).</summary>
    public static bool IsLine(string? policy) => policy is Files or Reports;

    /// <summary>The title of a refusal of a request of the line.</summary>
    public static string Refusal(string policy, int retryAfterSeconds) => policy switch
    {
        Reports => $"گزارش‌های زیادی هم‌زمان در حال اجراست؛ {Backlog.Wait(retryAfterSeconds)} دوباره تلاش کنید.",
        Drafts => $"سرور هم‌اکنون چند پیش‌نویس دیگر را از شرح فارسی می‌سازد؛ {Backlog.Wait(retryAfterSeconds)} دوباره تلاش کنید.",
        _ => $"سرور هم‌اکنون سرگرم چند کار سنگین دیگر (ساخت یا خواندن فایل) است؛ {Backlog.Wait(retryAfterSeconds)} دوباره تلاش کنید.",
    };
}
