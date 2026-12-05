using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Raval.App;
using Raval.Core.Ai;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Identity.Directory;

namespace Raval.Modules.Admin;

public sealed record HealthCheck(string Key, string Name, string Status, string Message, object? Data = null);

/// <summary>
/// Health of the installation for administrators: database latency and size, free disk on the data and backup
/// folders, queue backlog and failures, AI availability, resource pressure, backup age, audit chain, directory
/// sync, the HTTPS certificate's expiry and, when there is something to say, how clients reach the server (a reverse proxy
/// on it that the network policy cannot tell from the console: <see cref="ProxyWatch"/>). Each check is ok / warning /
/// critical with a Persian message.
/// </summary>
public sealed class HealthService(Db db, RavalOptions options, SettingsService settings, IAiGateway ai, ResourceGovernor governor, IServiceProvider services)
{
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
            checks.Add(new("db", "پایگاه داده", ms > 500 ? "warning" : "ok", $"پاسخ در {Fa(ms, 1)} میلی‌ثانیه، حجم {Fa(size / 1048576.0)} مگابایت",
                new { latencyMs = Math.Round(ms, 1), sizeBytes = size, connections = conns, version }));
        }
        catch (Exception e)
        {
            checks.Add(new("db", "پایگاه داده", "critical", "پایگاه داده در دسترس نیست: " + e.Message));
            return new { status = "critical", checks, version = AppInfo.Version, uptimeSeconds = (long)(DateTime.UtcNow - Started).TotalSeconds };
        }

        // disks
        void Disk(string key, string name, string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var d = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!);
                var freeGb = d.AvailableFreeSpace / 1073741824.0;
                var pct = d.TotalSize > 0 ? 100.0 * d.AvailableFreeSpace / d.TotalSize : 100;
                var status = freeGb < 2 || pct < 5 ? "critical" : freeGb < 10 || pct < 10 ? "warning" : "ok";
                checks.Add(new(key, name, status, $"{Fa(freeGb, 1)} گیگابایت آزاد ({Fa(pct)}٪)", new { folder, freeBytes = d.AvailableFreeSpace, totalBytes = d.TotalSize }));
            }
            catch (Exception e) { checks.Add(new(key, name, "warning", "فضای دیسک خوانده نشد: " + e.Message, new { folder })); }
        }
        Disk("disk_data", "دیسک داده‌ها", options.DataDir);
        var backup = await settings.Get<BackupSettings>(ct);
        Disk("disk_backup", "دیسک پشتیبان", string.IsNullOrWhiteSpace(backup.Path) ? options.BackupsDir : backup.Path!);

        // queue
        var queue = await db.Query<(string Lane, int Due, double? OldestSeconds, int Failed)>("""
            select lane,
                   count(*) filter (where status = 'queued' and run_at <= now())::int,
                   extract(epoch from now() - min(run_at) filter (where status = 'queued' and run_at <= now()))::float8,
                   count(*) filter (where status in ('failed', 'dead') and finished_at > now() - interval '1 day')::int
            from core.jobs where status in ('queued', 'failed', 'dead') group by lane
            """, ct: ct);
        var q = queue.ToList();
        var oldest = q.Max(x => x.OldestSeconds) ?? 0;
        var failed = q.Sum(x => x.Failed);
        var due = q.Sum(x => x.Due);
        checks.Add(new("queue", "صف کارها", oldest > 3600 ? "critical" : oldest > 600 || failed > 20 ? "warning" : "ok",
            $"{Fa(due)} کار در انتظار، قدیمی‌ترین {Fa(oldest / 60)} دقیقه؛ {Fa(failed)} کار ناموفق در ۲۴ ساعت",
            new { due, oldestSeconds = Math.Round(oldest), failedLastDay = failed, lanes = q.Select(x => new { x.Lane, x.Due, x.OldestSeconds, x.Failed }) }));

        // resources
        var snap = governor.Current;
        checks.Add(new("resources", "منابع سرور", snap.Pressure switch { Pressure.Critical => "critical", Pressure.High => "warning", _ => "ok" },
            $"پردازنده {Fa(snap.CpuPercent)}٪، حافظه {Fa(snap.MemoryLoadPercent)}٪ ({Fa(snap.AvailableRamMb)} مگابایت آزاد)",
            new { snap.CpuPercent, snap.MemoryLoadPercent, snap.AvailableRamMb, pressure = snap.Pressure.ToString().ToLowerInvariant() }));

        // AI
        var st = ai.Status();
        var available = st.Capabilities.Count(c => c.Available);
        checks.Add(new("ai", "هوش مصنوعی", !st.Enabled ? "warning" : available == 0 ? "warning" : "ok",
            !st.Enabled ? "هوش مصنوعی فعال نیست؛ قابلیت‌ها بدون آن کار می‌کنند." : $"{Fa(available)} قابلیت در دسترس، {Fa(st.Queued)} درخواست در صف",
            new { st.Enabled, st.Queued, st.Running, capabilities = st.Capabilities.Select(c => new { capability = c.Capability.ToString().ToLowerInvariant(), c.Available, c.Model, c.State }) }));

        // backup age
        var last = await db.One<(DateTime? At, string? Status)>("select finished_at, status from core.backups where status = 'ok' order by started_at desc limit 1", ct: ct);
        var lastFailed = await db.Scalar<DateTime?>("select max(started_at) from core.backups where status = 'failed'", ct: ct);
        if (!backup.Enabled) checks.Add(new("backup", "پشتیبان‌گیری", "warning", "پشتیبان‌گیری خودکار خاموش است."));
        else if (last.At is null) checks.Add(new("backup", "پشتیبان‌گیری", "warning", "هنوز پشتیبانی گرفته نشده است."));
        else
        {
            var hours = (DateTime.UtcNow - last.At.Value).TotalHours;
            checks.Add(new("backup", "پشتیبان‌گیری", hours > 72 ? "critical" : hours > 30 || lastFailed > last.At ? "warning" : "ok",
                $"آخرین پشتیبان موفق {Fa(hours)} ساعت پیش" + (lastFailed > last.At ? "؛ پشتیبان بعدی ناموفق بود" : ""),
                new { lastAt = last.At, ageHours = Math.Round(hours, 1), lastFailedAt = lastFailed }));
        }

        // audit chain
        var v = await db.One<(DateTime? At, bool Ok, string? Message)>("select at, ok, message from core.audit_verifications order by at desc limit 1", ct: ct);
        var unsealed = await db.Scalar<long>("select count(*) from core.audit_log where seq is null and at < now() - interval '5 minutes'", ct: ct);
        checks.Add(new("audit", "زنجیرهٔ رویدادنگار",
            unsealed > 0 || (v.At is not null && !v.Ok) ? "critical" : v.At is null || v.At < DateTime.UtcNow.AddDays(-8) ? "warning" : "ok",
            unsealed > 0 ? $"{Fa(unsealed)} رویداد مهروموم نشده است." : v.At is null ? "هنوز بررسی نشده است." : v.Ok ? $"سالم (بررسی {Jalali.Format(v.At.Value, true, true)})" : "زنجیره شکسته است: " + v.Message,
            new { lastVerifiedAt = v.At, ok = v.At is null ? (bool?)null : v.Ok, unsealed }));

        // directory
        var dir = await settings.Get<DirectorySettings>(ct);
        if (dir.Enabled && dir.SyncEnabled)
        {
            var run = await db.One<(DateTime? At, string? Status, string? Error)>("select started_at, status, error from iam.directory_sync_runs order by started_at desc limit 1", ct: ct);
            var hours = run.At is null ? (double?)null : (DateTime.UtcNow - run.At.Value).TotalHours;
            checks.Add(new("directory", "همگام‌سازی Active Directory",
                run.Status == "failed" ? "warning" : hours is null || hours > Math.Max(24, dir.SyncIntervalMinutes / 60.0 * 3) ? "warning" : "ok",
                run.At is null ? "هنوز همگام‌سازی نشده است." : run.Status == "failed" ? "آخرین همگام‌سازی ناموفق بود: " + run.Error : $"آخرین همگام‌سازی {Fa(hours ?? 0)} ساعت پیش",
                new { lastAt = run.At, run.Status }));
        }

        // HTTPS certificate
        checks.Add(Certificate());

        // how clients reach the server: a reverse proxy on it that the network policy cannot tell from the console
        if (services.GetService<ProxyWatch>()?.Problems() is { Count: > 0 } proxy)
            checks.Add(new("clients", "نشانی کاربران", "warning", string.Join(" ", proxy)));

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

    private HealthCheck Certificate()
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
            var status = days < 7 ? "critical" : days < 30 ? "warning" : "ok";
            var message = days < 0 ? "گواهی منقضی شده است." : $"اعتبار تا {Jalali.Format(cert.NotAfter.ToUniversalTime(), false, true)} ({PersianText.ToPersianDigits(((int)days).ToString())} روز دیگر)";
            return new("tls", "گواهی HTTPS", status, message, new { notAfter = cert.NotAfter.ToUniversalTime(), subject = cert.Subject, issuer = cert.Issuer, daysLeft = (int)days, selfSigned = cert.Subject == cert.Issuer });
        }
        catch (Exception e) { return new("tls", "گواهی HTTPS", "warning", "گواهی خوانده نشد: " + e.Message); }
    }
}
