using System.Text.Json.Nodes;
using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

public sealed record HolidayInput(DateOnly? Day, string? Jalali, string? Title, string? Kind);
public sealed record HolidayImportInput(string? Text, bool Replace);

/// <summary>
/// Operations and system administration: health checks, health alerts, metrics for monitoring tools, backups, the full
/// export and the restore from a file (<see cref="BackupPackage"/>, <see cref="StagedRestore"/>), the master key's escrow, the hardware tier, data retention, audit-chain verification and export, the queue's dead-letter view, the holiday
/// calendar and the administration overview. Settings sections themselves are served by the core (/api/admin/settings/{key}), as are the
/// queue's lanes and jobs (/api/admin/queue/…).
/// </summary>
public sealed class AdminModule : IModule
{
    public int Order => 90;
    public string Name => "admin";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<HealthService>();
        services.AddSingleton<MetricsService>();
        services.AddSingleton<HealthAlertService>();
        services.AddHostedService(sp => sp.GetRequiredService<HealthAlertService>());
        services.AddSingleton<BackupService>();
        services.AddSingleton<ExportService>();
        services.AddSingleton<ImportService>();
        services.AddSingleton<ServerRestart>();
        services.AddSingleton<AuditChainService>();
        services.AddScoped<RetentionService>();
        services.AddSingleton<DeadLetterService>();
        services.AddSingleton<KeyEscrowService>();
        services.AddSingleton<HardwareTierService>();

        services.AddJobHandler<BackupJob>();
        services.AddJobHandler<ExportJob>();
        // the web edition's database is Supabase's (pg_dump is not in its container, and its disk does not last)
        if (!options.Web.Enabled) services.AddDailyJob(BackupJob.KindName, Lanes.System, async sp =>
        {
            var s = await sp.GetRequiredService<SettingsService>().Get<BackupSettings>();
            return s.Enabled ? s.At : null;
        });
        services.AddJobHandler<RetentionJob>();
        services.AddDailyJob(RetentionJob.KindName, Lanes.System, _ => Task.FromResult<string?>("03:30"));
        services.AddJobHandler<AuditVerifyJob>();
        services.AddRecurringJob(AuditVerifyJob.KindName, Lanes.System, TimeSpan.FromDays(7));
        services.AddJobHandler<AuditHeadJob>();
        if (!options.Web.Enabled) services.AddDailyJob(AuditHeadJob.KindName, Lanes.System, _ => Task.FromResult<string?>("00:20"));
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        BackupService.Map(api);
        ExportService.Map(api);
        ImportService.Map(api);
        RetentionService.Map(api);
        AuditChainService.Map(api);
        HealthAlertService.Map(api);
        MetricsService.Map(api);
        DeadLetterService.Map(api);
        KeyEscrowService.Map(api);
        HardwareTierService.Map(api);
        AntivirusConfig.Map(api);

        var g = api.Group("/admin", "admin");
        g.MapGet("/health", async (UserContext who, AccessService access, HealthService health, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewSystemHealth, ct);
            return Results.Ok(await health.Check(ct));
        });

        // the administration home page: counts that tell where attention is needed
        g.MapGet("/overview", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            var global = await access.Global(who, ct);
            if ((global & (Perm)Perms.GlobalMask & ~Perm.ViewDirectory & ~Perm.CreateWorkspaces) == Perm.None) throw ApiException.Forbidden();
            return Results.Ok(new
            {
                permissions = Perms.Codes(global),
                users = await db.Row($"""
                    select count(*) filter (where status = 'active')::int as active, count(*) filter (where status <> 'active')::int as disabled,
                           count(*) filter (where {SignInLock.Account})::int as locked, count(*) filter (where source = 'ldap')::int as directory,
                           count(*) filter (where is_service)::int as service, count(*) filter (where is_system_admin)::int as admins,
                           count(*) filter (where mfa_enabled)::int as mfa, count(*) filter (where last_login_at > now() - interval '30 days')::int as active_last_month
                    from iam.users u where deleted_at is null
                    """, ct: ct),
                groups = await db.Scalar<long>("select count(*) from iam.groups where deleted_at is null", ct: ct),
                units = await db.Scalar<long>("select count(*) from iam.org_units where deleted_at is null", ct: ct),
                roles = await db.Scalar<long>("select count(*) from iam.roles", ct: ct),
                sessions = await db.Scalar<long>("select count(*) from iam.sessions where revoked_at is null and expires_at > now() and last_seen_at > now() - interval '1 hour'", ct: ct),
                pendingRequests = await db.Scalar<long>("select count(*) from iam.access_requests where status = 'pending'", ct: ct),
                openReviews = await db.Scalar<long>("select count(*) from iam.access_reviews where status = 'open'", ct: ct),
                overdueReviews = await db.Scalar<long>("select count(*) from iam.access_reviews where status = 'open' and due_at < now()", ct: ct),
                activeDelegations = await db.Scalar<long>("select count(*) from iam.delegations where revoked_at is null and valid_from <= now() and valid_to > now()", ct: ct),
                apiTokens = await db.Scalar<long>("select count(*) from iam.api_tokens where revoked_at is null and (expires_at is null or expires_at > now())", ct: ct),
                uniqueAcls = await db.Scalar<long>("select count(*) from iam.securables where not inherits and type <> 'system'", ct: ct),
                // what the oversharing report lists: grants to everyone that expose data («ثبت و شروع» does not)
                everyoneGrants = await db.Scalar<long>("""
                    select count(*) from iam.role_assignments ra join iam.permission_levels pl on pl.id = ra.permission_level_id
                    where ra.principal_type = 'everyone' and ra.effect = 'allow' and ra.securable_id <> @root and (pl.permissions & @exposure) <> 0
                    """, new { root = WellKnown.SystemSecurable, exposure = (long)Identity.AccessReportService.Exposure }, ct),
                failedJobs = await db.Scalar<long>("select count(*) from core.jobs where status in ('failed', 'dead') and finished_at > now() - interval '1 day'", ct: ct),
                lastBackup = await db.Row("select started_at, finished_at, status from core.backups where status in ('ok', 'failed') order by started_at desc, id desc limit 1", ct: ct),
                lastAuditCheck = await db.Row("select at, ok, message from core.audit_verifications order by at desc, id desc limit 1", ct: ct),
            });
        });

        // ---- holidays (Jalali calendar)
        var h = api.Group("/admin/holidays", "admin");
        h.MapGet("/", async (int? year, UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSystem, Perm.ViewSystemHealth);
            var jy = year ?? Jalali.Parts(DateTime.UtcNow).Year;
            var from = DateOnly.FromDateTime(Jalali.ToTehran(Jalali.ToUtc(jy, 1, 1)).Date);
            var to = DateOnly.FromDateTime(Jalali.ToTehran(Jalali.ToUtc(jy + 1, 1, 1)).Date);
            var rows = await db.Query<(DateOnly Day, string Title, string Kind)>("select day, title, kind from core.holidays where day >= @from and day < @to order by day", new { from, to }, ct);
            return Results.Ok(new
            {
                year = jy,
                items = rows.Select(r => new { day = Iso(r.Day), jalali = JalaliOf(r.Day), r.Title, r.Kind, weekday = Jalali.WeekDayNames[(int)r.Day.DayOfWeek] }),
            });
        });
        h.MapPost("/", async (HolidayInput input, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            var day = ParseDay(input);
            var title = PersianText.Clean(input.Title);
            if (title.Length == 0) throw ApiException.Validation(new Dictionary<string, string[]> { ["title"] = ["عنوان تعطیلی لازم است."] });
            var kind = input.Kind is "official" or "religious" or "organizational" ? input.Kind : "official";
            await db.Exec("insert into core.holidays (day, title, kind) values (@day, @title, @kind) on conflict (day) do update set title = excluded.title, kind = excluded.kind",
                new { day, title, kind }, ct);
            await audit.Log(who, "calendar.holiday_saved", "holiday", Iso(day), new { title, kind }, ct: ct);
            return Results.Ok(new { ok = true, day = Iso(day) });
        });
        h.MapDelete("/{day}", async (string day, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            if (!DateOnly.TryParse(day, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)) throw ApiException.BadRequest("تاریخ درست نیست.");
            var n = await db.Exec("delete from core.holidays where day = @d", new { d }, ct);
            if (n == 0) throw ApiException.NotFound();
            await audit.Log(who, "calendar.holiday_deleted", "holiday", day, ct: ct);
            return Results.Ok(new { ok = true });
        });
        // paste a yearly list: one holiday per line, "1405/01/12 روز جمهوری اسلامی" (Jalali; Persian or Latin digits)
        h.MapPost("/import", async (HolidayImportInput input, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            var errors = new List<object>();
            var items = new List<(DateOnly Day, string Title, string Kind)>();
            var lineNo = 0;
            foreach (var raw in (input.Text ?? "").Replace("\r", "").Split('\n'))
            {
                lineNo++;
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var parts = line.Split([' ', '\t', ',', '،'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length < 2 || !Jalali.TryParse(parts[0], out var utc)) { errors.Add(new { line = lineNo, text = line, error = "تاریخ شمسی یا عنوان درست نیست." }); continue; }
                var kind = parts[1].Contains("مذهبی") || parts[1].Contains("قمری") ? "religious" : "official";
                items.Add((DateOnly.FromDateTime(Jalali.ToTehran(utc).Date), PersianText.Clean(parts[1]), kind));
            }
            if (items.Count == 0 && errors.Count > 0) return Results.Ok(new { saved = 0, errors });
            await db.Tx(async (c, tx) =>
            {
                if (input.Replace && items.Count > 0)
                {
                    var min = items.Min(x => x.Day);
                    var max = items.Max(x => x.Day);
                    await c.ExecuteAsync(tx.Cmd("delete from core.holidays where day between @min and @max", new { min, max }, ct));
                }
                foreach (var (day, title, kind) in items)
                    await c.ExecuteAsync(tx.Cmd("insert into core.holidays (day, title, kind) values (@day, @title, @kind) on conflict (day) do update set title = excluded.title, kind = excluded.kind",
                        new { day, title, kind }, ct));
                await audit.Log(who, "calendar.holidays_imported", "holiday", null, new { count = items.Count, errors = errors.Count, input.Replace }, tx: tx, ct: ct);
            }, ct);
            return Results.Ok(new { saved = items.Count, errors });
        });
        // the fixed solar holidays of a Jalali year
        h.MapPost("/fixed/{year:int}", async (int year, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            if (year is < 1390 or > 1500) throw ApiException.BadRequest("سال درست نیست.");
            var n = 0;
            foreach (var (m, d, title) in FixedHolidays)
            {
                if (d > Jalali.DaysInMonth(year, m)) continue;
                var day = DateOnly.FromDateTime(Jalali.ToTehran(Jalali.ToUtc(year, m, d)).Date);
                n += await db.Exec("insert into core.holidays (day, title, kind) values (@day, @title, 'official') on conflict (day) do nothing", new { day, title }, ct);
            }
            await audit.Log(who, "calendar.fixed_holidays_added", "holiday", year.ToString(), new { added = n }, ct: ct);
            return Results.Ok(new { added = n });
        });
    }

    private static readonly (int M, int D, string Title)[] FixedHolidays =
    [
        (1, 1, "نوروز"), (1, 2, "نوروز"), (1, 3, "نوروز"), (1, 4, "نوروز"),
        (1, 12, "روز جمهوری اسلامی"), (1, 13, "روز طبیعت"),
        (3, 14, "رحلت امام خمینی"), (3, 15, "قیام ۱۵ خرداد"),
        (11, 22, "پیروزی انقلاب اسلامی"), (12, 29, "ملی شدن صنعت نفت"),
    ];

    private static string JalaliOf(DateOnly day) => Jalali.Format(Jalali.FromTehran(day.ToDateTime(new TimeOnly(12, 0))));

    /// <summary>The Gregorian day as ISO (a fa-IR culture would write it with .NET's PersianCalendar).</summary>
    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static DateOnly ParseDay(HolidayInput input)
    {
        if (input.Day is { } d) return d;
        if (Jalali.TryParse(input.Jalali, out var utc)) return DateOnly.FromDateTime(Jalali.ToTehran(utc).Date);
        throw ApiException.Validation(new Dictionary<string, string[]> { ["day"] = ["تاریخ تعطیلی را وارد کنید."] });
    }
}
