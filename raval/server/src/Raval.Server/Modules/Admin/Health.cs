using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Raval.App;
using Raval.Core.Ai;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Identity;
using Raval.Modules.Identity.Directory;

namespace Raval.Modules.Admin;

public sealed record HealthCheck(string Key, string Name, string Status, string Message, object? Data = null);

/// <summary>
/// Health of the installation for administrators: database latency and size, free disk on the data and backup
/// folders, queue backlog and failures, AI availability, resource pressure, backup age, the master key's escrow, audit
/// chain, directory sync, the HTTPS certificate's expiry and, when there is something to say, how clients reach the server
/// (a reverse proxy on it that the network policy cannot tell from the console: <see cref="ProxyWatch"/>) and demo mode
/// (<see cref="DemoMode"/>: a warning while it is on). Each check is
/// ok / warning / critical with a Persian message; disks, the queue's wait and the certificate use the thresholds of the
/// monitoring settings (<see cref="HealthRules"/>), which the alerts share. The web edition (docs/spec/WEB.md) has no disk,
/// backup, escrow or certificate of its own to check; it has a timer that must call every minute
/// (<see cref="Raval.App.Web.WebWork"/>) and a database whose plan has a size.
/// </summary>
public sealed class HealthService(
    Db db, RavalOptions options, SettingsService settings, IAiGateway ai, ResourceGovernor governor, JobWorker worker, JobRegistry registry,
    KeyEscrowService escrows, IServiceProvider services)
{
    /// <summary>
    /// Runs past their time limit (<see cref="JobLimits"/>): those the database still shows running beyond the limit and
    /// its grace (whichever server runs them: a worker that cannot finish them), and this server's handlers that were
    /// given up but have not returned (they hold what they hold until the service restarts).
    /// </summary>
    public async Task<HealthCheck> JobLimitsCheck(CancellationToken ct)
    {
        var q = await settings.Get<QueueSettings>(ct);
        var own = registry.Limits.ToDictionary(x => x.Kind, x => x.TimeLimit);
        var running = await db.Query<(Guid Id, string Kind, string Lane, DateTime Started, string? LockedBy)>("""
            select id, kind, lane, coalesce(run_started_at, started_at, now()), locked_by from core.jobs where status = 'running'
            """, ct: ct);
        var now = DateTime.UtcNow;
        var over = running
            .Select(r => (Run: r, Limit: JobLimits.For(r.Kind, r.Lane, own.GetValueOrDefault(r.Kind), q).Limit))
            .Where(x => now - x.Run.Started > x.Limit + JobLimits.Grace(x.Limit))
            .OrderBy(x => x.Run.Started).ToList();
        var abandoned = worker.Abandoned();
        if (over.Count == 0 && abandoned.Count == 0)
            return new("job_limits", "مهلت اجرای کارها", HealthRules.Ok, "هیچ کاری از مهلت اجرای خود نگذشته است.");
        string Fa(int n) => PersianText.ToPersianDigits(n.ToString());
        string Minutes(DateTime from) => Fa((int)(now - from).TotalMinutes);
        var parts = new List<string>();
        if (over.Count > 0)
            parts.Add($"{Fa(over.Count)} کار بیش از مهلت خود در حال اجراست: "
                + string.Join("، ", over.Take(5).Select(x => $"{x.Run.Kind} ({Minutes(x.Run.Started)} دقیقه، مهلت {JobLimits.Describe(x.Limit)})")));
        if (abandoned.Count > 0)
            parts.Add($"{Fa(abandoned.Count)} کار روی {Environment.MachineName} پس از مهلت خود به توقف پاسخ نداد و هنوز اجرا می‌شود ("
                + string.Join("، ", abandoned.Take(5).Select(a => a.Kind)) + ")؛ برای پایان دادن به آن، سرویس را دوباره راه‌اندازی کنید.");
        return new("job_limits", "مهلت اجرای کارها", HealthRules.Warning, string.Join(" ", parts), new
        {
            overrun = over.Select(x => new { x.Run.Id, x.Run.Kind, x.Run.Lane, startedAt = x.Run.Started, x.Run.LockedBy, limitMinutes = x.Limit.TotalMinutes }),
            abandoned,
        });
    }

    private static readonly DateTime Started = DateTime.UtcNow;

    public async Task<object> Check(CancellationToken ct)
    {
        var checks = new List<HealthCheck>();
        string Fa(double n, int d = 0) => PersianText.FormatNumber((decimal)Math.Round(n, d), d);

        // database
        try
        {
            var sw = Stopwatch.StartNew();
            await db.Scalar<int>("select 1", ct: ct);
            var ms = sw.Elapsed.TotalMilliseconds;
            var size = await db.Scalar<long>("select pg_database_size(current_database())", ct: ct);
            var conns = await db.Scalar<int>("select count(*)::int from pg_stat_activity where datname = current_database()", ct: ct);
            var version = await db.Scalar<string>("select current_setting('server_version')", ct: ct);
            // near the size of Supabase's free plan (500 MB, attachments included), past which the database turns read-only; one
            // well beyond it is on a paid plan
            var full = options.Web.Enabled && size is > 400L * 1048576 and < 520L * 1048576;
            checks.Add(new("db", "پایگاه داده", ms > 500 || full ? "warning" : "ok", $"پاسخ در {Fa(ms, 1)} میلی‌ثانیه، حجم {Fa(size / 1048576.0)} مگابایت"
                + (full ? "؛ سقف پلن رایگان Supabase پانصد مگابایت است و پس از آن پایگاه داده فقط‌خواندنی می‌شود." : ""),
                new { latencyMs = Math.Round(ms, 1), sizeBytes = size, connections = conns, version }));
        }
        catch (Exception e)
        {
            checks.Add(new("db", "پایگاه داده", "critical", "پایگاه داده در دسترس نیست: " + e.Message));
            return new { status = "critical", checks, version = AppInfo.Version, uptimeSeconds = (long)(DateTime.UtcNow - Started).TotalSeconds };
        }

        var monitoring = await settings.Get<MonitoringSettings>(ct);

        // disks
        void Disk(string key, string name, string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var (free, total) = Volumes.Measure(folder);
                var freeGb = free / 1073741824.0;
                var pct = total > 0 ? 100.0 * free / total : 100;
                var status = HealthRules.Disk(free, total, monitoring);
                checks.Add(new(key, name, status, $"{Fa(freeGb, 1)} گیگابایت آزاد ({Fa(pct)}٪)", new { folder, freeBytes = free, totalBytes = total }));
            }
            catch (Exception e) { checks.Add(new(key, name, "warning", "فضای دیسک خوانده نشد: " + e.Message, new { folder })); }
        }
        var web = options.Web.Enabled;
        var backup = await settings.Get<BackupSettings>(ct);
        if (!web)
        {
            Disk("disk_data", "دیسک داده‌ها", options.DataDir);
            Disk("disk_backup", "دیسک پشتیبان", BackupService.FolderOf(options));
        }
        else if (services.GetService<Raval.App.Web.WebWork>() is { } work)
        {
            var at = await work.TimerAt(ct);
            var minutes = at is { } t ? (DateTime.UtcNow - t).TotalMinutes : (double?)null;
            checks.Add(new("timer", "زمان‌بند", minutes is < 10 ? HealthRules.Ok : HealthRules.Warning,
                minutes is null ? "زمان‌بند هنوز صدا نزده است؛ مهلت‌ها، یادآوری‌ها و گزارش‌های زمان‌دار فقط وقتی کسی برنامه را باز کند پیش می‌روند. بخش «زمان‌بند» راهنمای راه‌اندازی را انجام دهید."
                : minutes < 2 ? "زمان‌بند کار می‌کند؛ آخرین اجرا کمتر از دو دقیقه پیش بود."
                : minutes < 10 ? $"زمان‌بند کار می‌کند؛ آخرین اجرا {Fa(minutes.Value)} دقیقه پیش بود."
                : $"زمان‌بند {(minutes < 120 ? Fa(minutes.Value) + " دقیقه" : Fa(minutes.Value / 60) + " ساعت")} است که صدا نزده است؛ کار pg_cron را در Supabase بررسی کنید (Integrations ← Cron ← History).",
                new { lastAt = at }));
        }

        // queue (the wait of bulk work, which waits for off-peak hours on purpose, aside)
        var queue = await db.Query<(string Lane, int Due, double? OldestSeconds, int Failed)>("""
            select lane,
                   count(*) filter (where status = 'queued' and run_at <= now())::int,
                   extract(epoch from now() - min(run_at) filter (where status = 'queued' and run_at <= now() and priority >= 0))::float8,
                   count(*) filter (where status in ('failed', 'dead') and finished_at > now() - interval '1 day')::int
            from core.jobs where status in ('queued', 'failed', 'dead') group by lane
            """, ct: ct);
        var q = queue.ToList();
        var oldest = q.Max(x => x.OldestSeconds) ?? 0;
        var failed = q.Sum(x => x.Failed);
        var due = q.Sum(x => x.Due);
        checks.Add(new("queue", "صف کارها", HealthRules.Worst([HealthRules.QueueWait(oldest, monitoring), failed > 20 ? HealthRules.Warning : HealthRules.Ok]),
            $"{Fa(due)} کار در انتظار، قدیمی‌ترین {Fa(oldest / 60)} دقیقه؛ {Fa(failed)} کار ناموفق در ۲۴ ساعت",
            new { due, oldestSeconds = Math.Round(oldest), failedLastDay = failed, lanes = q.Select(x => new { x.Lane, x.Due, x.OldestSeconds, x.Failed }) }));

        checks.Add(await JobLimitsCheck(ct));

        // resources
        var snap = governor.Current;
        checks.Add(new("resources", "منابع سرور", snap.Pressure switch { Pressure.Critical => "critical", Pressure.High => "warning", _ => "ok" },
            $"پردازنده {Fa(snap.CpuPercent)}٪، حافظه {Fa(snap.MemoryLoadPercent)}٪ ({Fa(snap.AvailableRamMb)} مگابایت آزاد)",
            new { snap.CpuPercent, snap.MemoryLoadPercent, snap.AvailableRamMb, pressure = snap.Pressure.ToString().ToLowerInvariant() }));

        // AI
        var st = ai.Status();
        var available = st.Capabilities.Count(c => c.Available);
        checks.Add(new("ai", "هوش مصنوعی", !st.Enabled ? "warning" : available == 0 ? "warning" : "ok",
            !st.Enabled ? "هوش مصنوعی فعال نیست؛ قابلیت‌ها بدون آن کار می‌کنند."
            : web && AlertRules.NotConnected(st) ? "هنوز وصل نشده است؛ کلید را در «هوش مصنوعی ← Google AI Studio» بگذارید."
            : $"{Fa(available)} قابلیت در دسترس، {Fa(st.Queued)} درخواست در صف",
            new { st.Enabled, st.Queued, st.Running, capabilities = st.Capabilities.Select(c => new { capability = c.Capability.ToString().ToLowerInvariant(), c.Available, c.Model, c.State }) }));

        // backup age
        var last = await db.One<(DateTime? At, string? Status)>("select finished_at, status from core.backups where status = 'ok' order by started_at desc, id desc limit 1", ct: ct);
        var lastFailed = await db.Scalar<DateTime?>("select max(started_at) from core.backups where status = 'failed'", ct: ct);
        if (web) { /* the database is Supabase's: its backups are set up there (the setup guide says how) */ }
        else if (!backup.Enabled) checks.Add(new("backup", "پشتیبان‌گیری", "warning", "پشتیبان‌گیری خودکار خاموش است."));
        else if (last.At is null) checks.Add(new("backup", "پشتیبان‌گیری", "warning", "هنوز پشتیبانی گرفته نشده است."));
        else
        {
            var hours = (DateTime.UtcNow - last.At.Value).TotalHours;
            checks.Add(new("backup", "پشتیبان‌گیری", hours > 72 ? "critical" : hours > 30 || lastFailed > last.At ? "warning" : "ok",
                $"آخرین پشتیبان موفق {Fa(hours)} ساعت پیش" + (lastFailed > last.At ? "؛ پشتیبان بعدی ناموفق بود" : ""),
                new { lastAt = last.At, ageHours = Math.Round(hours, 1), lastFailedAt = lastFailed }));
        }

        // the master key's escrow: without it a backup restored on other hardware does not open its stored secrets
        if (!web) checks.Add(await escrows.Check(ct));

        // audit chain
        var v = await db.One<(DateTime? At, bool Ok, string? Message)>("select at, ok, message from core.audit_verifications order by at desc, id desc limit 1", ct: ct);
        var unsealed = await db.Scalar<long>("select count(*) from core.audit_log where seq is null and at < now() - interval '5 minutes'", ct: ct);
        checks.Add(new("audit", "زنجیرهٔ رویدادنگار",
            unsealed > 0 || (v.At is not null && !v.Ok) ? "critical" : v.At is null || v.At < DateTime.UtcNow.AddDays(-8) ? "warning" : "ok",
            unsealed > 0 ? $"{Fa(unsealed)} رویداد مهروموم نشده است." : v.At is null ? "هنوز بررسی نشده است." : v.Ok ? $"سالم (بررسی {Jalali.Format(v.At.Value, true, true)})" : "زنجیره شکسته است: " + v.Message,
            new { lastVerifiedAt = v.At, ok = v.At is null ? (bool?)null : v.Ok, unsealed }));

        // directory
        var dir = await settings.Get<DirectorySettings>(ct);
        if (dir.Enabled && dir.SyncEnabled)
        {
            var run = await db.One<(DateTime? At, string? Status, string? Error)>("select started_at, status, error from iam.directory_sync_runs order by started_at desc, id desc limit 1", ct: ct);
            var hours = run.At is null ? (double?)null : (DateTime.UtcNow - run.At.Value).TotalHours;
            checks.Add(new("directory", "همگام‌سازی Active Directory",
                run.Status == "failed" ? "warning" : hours is null || hours > Math.Max(24, dir.SyncIntervalMinutes / 60.0 * 3) ? "warning" : "ok",
                run.At is null ? "هنوز همگام‌سازی نشده است." : run.Status == "failed" ? "آخرین همگام‌سازی ناموفق بود: " + run.Error : $"آخرین همگام‌سازی {Fa(hours ?? 0)} ساعت پیش",
                new { lastAt = run.At, run.Status }));
        }

        // email and SMS: deliveries that failed for good with none going since (a host the outbound guard refuses …)
        var channels = await DeliveryHealth.Of(db, await settings.Get<NotificationSettings>(ct), services.GetService<OutboundGuard>(), ct);
        if (channels.Any(c => c.On))
            checks.Add(new("notifications", "اعلان‌ها (ایمیل و پیامک)", channels.Any(c => c.Failing) ? HealthRules.Warning : HealthRules.Ok,
                string.Join(" ", channels.Where(c => c.On).Select(c => c.Message)),
                channels.Select(c => new { c.Channel, c.On, c.Failed, since = c.Since, error = c.Error, entries = c.Entries })));

        // HTTPS certificate
        if (!web) checks.Add(Certificate(monitoring));

        // an antivirus command an earlier version kept in the database: no longer run (raval.json's is)
        if (!web && await AntivirusConfig.Check(db, options, ct) is { } antivirus) checks.Add(antivirus);
        // a backup folder an earlier version kept in the database: no longer used (raval.json's is)
        if (!web && await BackupFolderConfig.Check(db, options, ct) is { } backupFolder) checks.Add(backupFolder);

        // how clients reach the server: a reverse proxy on it that the network policy cannot tell from the console
        if (services.GetService<ProxyWatch>()?.Problems() is { Count: > 0 } proxy)
            checks.Add(new("clients", "نشانی کاربران", "warning", string.Join(" ", proxy)));

        // demo mode: the demo accounts are signed into without their password (DemoMode), so a real installation turns it off
        if ((await settings.Get<DemoSettings>(ct)).Enabled)
        {
            var accounts = await db.Scalar<long>($"select count(*) from iam.users u where {DemoMode.Demo} and u.status = 'active'", ct: ct);
            checks.Add(new("demo", "حالت نمایشی", HealthRules.Warning,
                $"حالت نمایشی روشن است: {Fa(accounts)} حساب نمایشی بی‌گذرواژه وارد می‌شوند. پیش از به‌کارگیری واقعی، آن را در «امنیت و ورود» خاموش کنید.",
                new { accounts }));
        }

        var worst = checks.Any(c => c.Status == "critical") ? "critical" : checks.Any(c => c.Status == "warning") ? "warning" : "ok";
        return new
        {
            status = worst,
            checks,
            version = AppInfo.Version,
            machine = Environment.MachineName,
            uptimeSeconds = (long)(DateTime.UtcNow - Started).TotalSeconds,
            checkedAt = DateTime.UtcNow,
        };
    }

    private HealthCheck Certificate(MonitoringSettings monitoring)
    {
        var path = options.Server.CertificatePath ?? Path.Combine(options.DataDir, "tls", "raval.pfx");
        if (options.Server.HttpsPort <= 0 && !File.Exists(path))
            return new("tls", "گواهی HTTPS", "warning", "HTTPS فعال نیست؛ گذرواژه‌ها و داده‌ها بدون رمزنگاری جابه‌جا می‌شوند.");
        if (!File.Exists(path)) return new("tls", "گواهی HTTPS", "critical", $"فایل گواهی پیدا نشد: {path}");
        try
        {
            var password = options.Server.CertificatePassword;
            if (password is not null && password.StartsWith("v1:", StringComparison.Ordinal) && services.GetService<SecretProtector>() is { } p) password = p.Unprotect(password);
            using var cert = X509CertificateLoader.LoadPkcs12FromFile(path, password);
            var days = (cert.NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays;
            var status = HealthRules.Certificate(days, monitoring);
            var message = days < 0 ? "گواهی منقضی شده است." : $"اعتبار تا {Jalali.Format(cert.NotAfter.ToUniversalTime(), false, true)} ({PersianText.ToPersianDigits(((int)days).ToString())} روز دیگر)";
            return new("tls", "گواهی HTTPS", status, message, new { notAfter = cert.NotAfter.ToUniversalTime(), subject = cert.Subject, issuer = cert.Issuer, daysLeft = (int)days, selfSigned = cert.Subject == cert.Issuer });
        }
        catch (Exception e) { return new("tls", "گواهی HTTPS", "warning", "گواهی خوانده نشد: " + e.Message); }
    }
}
