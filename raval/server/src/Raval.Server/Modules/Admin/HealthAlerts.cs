using System.Numerics;
using System.Security.Cryptography.X509Certificates;
using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

/// <summary>
/// What one rule found about one subject: its key (<c>rule:subject</c>, with <c>@machine</c> for what each server has
/// of its own: disks, memory, the AI runtime, the certificate it serves), ok / warning / critical, the people who can
/// act on it (holders of any of the <paramref name="Audience"/> permissions), how long a problem must last before
/// it is told and the page its notice opens (<paramref name="Link"/>; the health tab when null). A rule that counts
/// events (jobs that died) gives when the newest of them happened (<paramref name="Latest"/>): one newer than the last
/// notice is news, told again (<see cref="AlertNotice.Update"/>).
/// </summary>
public sealed record AlertSignal(string Key, string Rule, string Severity, string Title, string Message, Perm Audience, TimeSpan Delay = default,
    string? Link = null, DateTime? Latest = null);

/// <summary>The stored state of a key: the current severity since when, and the last notice (its severity; ok = resolved).</summary>
public sealed record AlertState(string Severity, DateTime Since, DateTime? NotifiedAt, string? NotifiedSeverity);

/// <summary>What a round tells about a key: nothing, a problem, a worsening, more of it since the last notice (news of a
/// problem that counts events), the same problem going on (after the repeat hours), its resolution.</summary>
public enum AlertNotice { None, Fire, Escalate, Repeat, Resolve, Update }

/// <summary>
/// When a problem is told: once it has lasted the rule's delay; again at once when it gets worse, when more of it
/// happened since its last notice (<see cref="AlertSignal.Latest"/>: other jobs died) and that notice is half an hour
/// old, and after the settings' repeat hours while it lasts; «resolved» once it has been fine for 10 minutes. A
/// problem that comes back within 30 minutes of its resolution notice is told only after those 30 minutes (a flapping
/// check — or a trickle of events — sends one notice per half hour at most).
/// </summary>
public static class AlertPolicy
{
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ResolveAfter = TimeSpan.FromMinutes(10);

    /// <param name="latest">When the newest of what the problem counts happened (<see cref="AlertSignal.Latest"/>).</param>
    public static (AlertState Next, AlertNotice Notice) Decide(AlertState? previous, string severity, TimeSpan delay, DateTime now, int repeatHours,
        DateTime? latest = null)
    {
        var prev = previous ?? new AlertState(HealthRules.Ok, now, null, null);
        var problem = severity != HealthRules.Ok;
        var since = previous is not null && problem == (prev.Severity != HealthRules.Ok) ? prev.Since : now;
        var told = prev.NotifiedSeverity is HealthRules.Warning or HealthRules.Critical;
        var notice = AlertNotice.None;
        if (problem && !told)
        {
            if (now - since >= delay && (prev.NotifiedAt is not { } at || now - at >= Quiet)) notice = AlertNotice.Fire;
        }
        else if (problem)
        {
            var last = prev.NotifiedAt!.Value;
            if (HealthRules.Rank(severity) > HealthRules.Rank(prev.NotifiedSeverity!)) notice = AlertNotice.Escalate;
            else if (latest > last && now - last >= Quiet) notice = AlertNotice.Update;
            else if (now - last >= TimeSpan.FromHours(repeatHours)) notice = AlertNotice.Repeat;
        }
        else if (told && now - since >= ResolveAfter) notice = AlertNotice.Resolve;
        return notice == AlertNotice.None
            ? (prev with { Severity = severity, Since = since }, notice)
            : (new AlertState(severity, since, now, notice == AlertNotice.Resolve ? HealthRules.Ok : severity), notice);
    }
}

/// <summary>The rules: what each watched condition means, with the thresholds the health page shares (<see cref="HealthRules"/>).</summary>
public static class AlertRules
{
    private static string Fa(double n, int d = 0) => PersianText.FormatNumber((decimal)Math.Round(n, d), d);

    /// <summary>Free space of the volume a folder is on.</summary>
    public static AlertSignal Disk(string key, string name, string folder, (long Free, long Total)? volume, Perm audience, MonitoringSettings s, string machine)
    {
        if (volume is not { } v)
            return new($"{key}@{machine}", "disk", HealthRules.Warning, $"فضای {name} خوانده نشد", $"پوشهٔ {folder} روی {machine} در دسترس نیست.", audience);
        var status = HealthRules.Disk(v.Free, v.Total, s);
        var pct = v.Total > 0 ? 100.0 * v.Free / v.Total : 100;
        return new($"{key}@{machine}", "disk", status, $"فضای {name} رو به پایان است",
            $"{Fa(v.Free / 1073741824.0, 1)} گیگابایت آزاد ({Fa(pct)}٪) برای پوشهٔ {folder} روی {machine}.", audience);
    }

    /// <summary>A lane whose oldest due job (bulk work waiting for off-peak hours aside) has waited too long.</summary>
    public static AlertSignal Queue(string lane, double? oldestSeconds, bool paused, MonitoringSettings s)
    {
        var status = oldestSeconds is { } o ? HealthRules.QueueWait(o, s) : HealthRules.Ok;
        var minutes = PersianText.ToPersianDigits(((int)((oldestSeconds ?? 0) / 60)).ToString());
        return new($"queue:{lane}", "queue", status, $"صف کارهای {lane} پیش نمی‌رود",
            $"قدیمی‌ترین کار آماده در این خط {minutes} دقیقه است که منتظر است" + (paused ? "؛ این خط به دست مدیر متوقف شده است." : "."),
            Perm.ManageQueue);
    }

    /// <summary>Memory pressure (background lanes paused) that lasts.</summary>
    public static AlertSignal Memory(ResourceSnapshot r, MonitoringSettings s, string machine) =>
        new($"memory@{machine}", "memory", r.Pressure switch { Pressure.Critical => HealthRules.Critical, Pressure.High => HealthRules.Warning, _ => HealthRules.Ok },
            $"کمبود حافظه روی {machine}",
            $"حافظهٔ در استفاده {Fa(r.MemoryLoadPercent)}٪ ({Fa(r.AvailableRamMb)} مگابایت آزاد)؛ کارهای پس‌زمینه تا رفع آن کند یا متوقف‌اند.",
            Perm.ManageSystem, TimeSpan.FromMinutes(s.MemoryPressureMinutes));

    /// <summary>AI switched on but serving nothing (or not chat) for a while; switched off on purpose is no alert, nor is one
    /// not connected yet in the web edition (no <paramref name="machine"/>), which brings no model along.</summary>
    public static AlertSignal Ai(AiStatus st, MonitoringSettings s, string? machine)
    {
        var available = st.Capabilities.Where(c => c.Available).Select(c => c.Capability).ToHashSet();
        var status = !st.Enabled || st.Capabilities.Count == 0 || machine is null && NotConnected(st) ? HealthRules.Ok
            : available.Count == 0 ? HealthRules.Critical
            : !available.Contains(AiCapability.Chat) ? HealthRules.Warning : HealthRules.Ok;
        var down = st.Capabilities.Where(c => !c.Available).Select(c => c.Capability.ToString().ToLowerInvariant() + (c.Message is { Length: > 0 } m ? $" ({m})" : ""));
        return new(machine is null ? "ai" : $"ai@{machine}", "ai", status, machine is null ? "هوش مصنوعی در دسترس نیست" : $"هوش مصنوعی روی {machine} در دسترس نیست",
            status == HealthRules.Ok ? "مدل‌ها پاسخ می‌دهند." : "قابلیت‌های بدون مدل: " + string.Join("، ", down) + "؛ قابلیت‌ها بدون هوش مصنوعی ادامه می‌دهند.",
            Perm.ManageAi, TimeSpan.FromMinutes(s.AiDownMinutes));
    }

    /// <summary>No model is named for anything.</summary>
    public static bool NotConnected(AiStatus st) => st.Capabilities.All(c => c.State == "off");

    /// <summary>The HTTPS certificate this server serves (no alert when HTTPS is off).</summary>
    public static AlertSignal Certificate(DateTime? notAfterUtc, DateTime now, MonitoringSettings s, string machine)
    {
        if (notAfterUtc is not { } end)
            return new($"tls@{machine}", "tls", HealthRules.Ok, $"گواهی HTTPS روی {machine} رو به انقضاست", "HTTPS روی این سرور روشن نیست.", Perm.ManageSystem);
        var days = (end - now).TotalDays;
        return new($"tls@{machine}", "tls", HealthRules.Certificate(days, s), $"گواهی HTTPS روی {machine} رو به انقضاست",
            days < 0 ? "گواهی منقضی شده است؛ مرورگرها به سامانه وصل نمی‌شوند."
                : $"اعتبار تا {Jalali.Format(end, false, true)} ({PersianText.ToPersianDigits(((int)days).ToString())} روز دیگر)؛ گواهی تازه را جایگزین کنید.",
            Perm.ManageSystem);
    }

    /// <summary>Jobs that died in the last hour beyond which the dead-letter alert is critical (something they all need is down).</summary>
    public const int DeadBurst = 20;

    /// <summary>
    /// Jobs that ran out of attempts and wait in the dead-letter view until they are run again or discarded (by kind,
    /// most first, with how many died in the last hour; <paramref name="latest"/>: when the last of them died): told when
    /// the first one dies, again at once when <see cref="DeadBurst"/> or more die within an hour, again when others died
    /// since the last notice (half an hour after it at the soonest: <see cref="AlertPolicy"/>) — a job left in the view
    /// never hides the ones that die after it — and resolved when none is left. The notice opens the view.
    /// </summary>
    public static AlertSignal DeadJobs(IReadOnlyList<(string Kind, int Count, int LastHour)> kinds, DateTime? latest = null)
    {
        var total = kinds.Sum(k => k.Count);
        var lastHour = kinds.Sum(k => k.LastHour);
        var status = total == 0 ? HealthRules.Ok : lastHour >= DeadBurst ? HealthRules.Critical : HealthRules.Warning;
        return new("jobs:dead", "jobs", status, "کارهایی پس از همهٔ تلاش‌هایشان متوقف شدند",
            total == 0 ? "کار متوقف‌شده‌ای در صف نمانده است."
                : $"{Fa(total)} کار پس از همهٔ تلاش‌هایش متوقف شده است" + (lastHour > 0 ? $"، {Fa(lastHour)} کار در یک ساعت گذشته" : "") + " ("
                  + string.Join("، ", kinds.Take(5).Select(k => $"{k.Kind}: {Fa(k.Count)}")) + (kinds.Count > 5 ? "، …" : "")
                  + ")؛ در «صف کارها ← کارهای ناموفق» علت را ببینید و آن‌ها را دوباره اجرا کنید یا کنار بگذارید.",
            Perm.ManageQueue, Link: "/admin/queue?tab=dead", Latest: total == 0 ? null : latest);
    }

    /// <summary>How long deliveries on a channel must have failed, with none going, before it is told (a failure retried
    /// in the meantime goes and is never told).</summary>
    public static readonly TimeSpan DeliveryDelay = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Email or SMS whose deliveries failed with none going since (<see cref="DeliveryHealth"/>: a refused host, a gateway
    /// that answers 4xx …, which end their jobs without a retry and would be told nowhere else): told after
    /// <see cref="DeliveryDelay"/>, with the newest error and the outbound.allowLocal entries a refused host needs; again
    /// after the repeat hours; resolved once a delivery goes — a notification's, «ارسال اعلان آزمایشی» (on every channel
    /// that is on) or a direct test send —, the notification settings are saved or the channel is switched off. Not told again for each
    /// failure (no <see cref="AlertSignal.Latest"/>): the alert's own email fails on a broken channel too. The notice
    /// opens the delivery log.
    /// </summary>
    public static AlertSignal Delivery(ChannelHealth c) =>
        new($"notify:{c.Channel}", "notify", c.Failing ? HealthRules.Warning : HealthRules.Ok, $"ارسال {c.Name} ناموفق است", c.Message,
            Perm.ManageSystem, DeliveryDelay, Link: "/admin/notifications?tab=log");

    /// <summary>Handlers of this server given up after their time limit that still run (<see cref="JobWorker.Abandoned"/>).</summary>
    public static AlertSignal Abandoned(IReadOnlyList<AbandonedRun> runs, string machine) =>
        new($"jobs:abandoned@{machine}", "jobs", runs.Count > 0 ? HealthRules.Warning : HealthRules.Ok, $"کارهای بی‌پاسخ روی {machine}",
            runs.Count == 0 ? "همهٔ کارها در مهلت خود تمام یا متوقف شدند."
                : $"{PersianText.ToPersianDigits(runs.Count.ToString())} کار پس از مهلت اجرای خود به توقف پاسخ نداد و هنوز اجرا می‌شود ("
                  + string.Join("، ", runs.Take(5).Select(r => r.Kind)) + ")؛ برای پایان دادن به آن، سرویس روال را دوباره راه‌اندازی کنید.",
            Perm.ManageQueue);
}

/// <summary>
/// Health alerts: every server checks its rules every minute (disks, memory, its AI runtime and the certificate it
/// serves, its job handlers that did not stop, the queue the servers share: lanes that do not move, jobs that ran
/// out of attempts, and email and SMS that fail) and tells the people who can act on
/// a problem — in the app and, as the notification template «system.alert» and their preferences allow, by email —
/// once, again when it gets worse or after the repeat hours, and when it is resolved (<see cref="AlertPolicy"/>). It
/// runs beside the queue, not in it: a stuck queue must not silence the alert about it. The state of each key is one
/// row of core.health_alerts, updated under a row lock, so servers checking the same key at once send one notice.
/// </summary>
public sealed class HealthAlertService(
    Db db,
    RavalOptions options,
    SettingsService settings,
    IAiGateway ai,
    ResourceGovernor governor,
    JobWorker worker,
    PrincipalDirectory directory,
    IServiceScopeFactory scopes,
    IServiceProvider services,
    ILogger<HealthAlertService> log) : BackgroundService, Raval.App.Web.IWebUpkeep
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    private readonly string _machine = Environment.MachineName;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // the first round after a minute: models load, lanes catch up after a start
        try { await Task.Delay(Every, stop); } catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(Every);
        do
        {
            try
            {
                if ((await settings.Get<MonitoringSettings>(stop)).AlertsEnabled) await Evaluate(DateTime.UtcNow, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning(e, "health alerts: evaluation failed"); }
        }
        while (await WaitNext(timer, stop));
    }

    // the web edition has no loops: a round every few minutes, after a pass over the queue
    TimeSpan Raval.App.Web.IWebUpkeep.Every => TimeSpan.FromMinutes(5);
    async Task Raval.App.Web.IWebUpkeep.Run(CancellationToken ct)
    {
        if ((await settings.Get<MonitoringSettings>(ct)).AlertsEnabled) await Evaluate(DateTime.UtcNow, ct);
    }

    private static async Task<bool> WaitNext(PeriodicTimer timer, CancellationToken stop)
    {
        try { return await timer.WaitForNextTickAsync(stop); } catch (OperationCanceledException) { return false; }
    }

    /// <summary>One round: the rules' signals, then the notices they call for. Returns the notices sent (to anyone).</summary>
    public async Task<int> Evaluate(DateTime now, CancellationToken ct)
    {
        var s = await settings.Get<MonitoringSettings>(ct);
        return await Apply(await Signals(s, now, ct), s, now, ct);
    }

    public async Task<List<AlertSignal>> Signals(MonitoringSettings s, DateTime now, CancellationToken ct)
    {
        var list = new List<AlertSignal>();
        if (!options.Web.Enabled) Disks(list, s);
        var queue = await settings.Get<QueueSettings>(ct);
        var due = (await db.Query<(string Lane, double Oldest)>("""
            select lane, extract(epoch from now() - min(run_at))::float8
            from core.jobs where status = 'queued' and run_at <= now() and priority >= 0 group by lane
            """, ct: ct)).ToDictionary(x => x.Lane, x => x.Oldest);
        // a lane no worker serves (not one of Lanes.All) keeps its row until it is told resolved
        var open = await db.Query<string>("""
            select substr(key, 7) from core.health_alerts
            where rule = 'queue' and (severity <> 'ok' or notified_severity in ('warning', 'critical'))
            """, ct: ct);
        foreach (var lane in Lanes.All.Concat(due.Keys).Concat(open).Distinct())
            list.Add(AlertRules.Queue(lane, due.TryGetValue(lane, out var oldest) ? oldest : null, queue.PausedLanes.Contains(lane), s));
        var dead = (await db.Query<(string Kind, int Count, int LastHour, DateTime? Latest)>("""
            select kind, count(*)::int, (count(*) filter (where finished_at > now() - interval '1 hour'))::int, max(finished_at)
            from core.jobs where status = 'dead' group by kind order by 2 desc, 1
            """, ct: ct)).ToList();
        list.Add(AlertRules.DeadJobs(dead.Select(d => (d.Kind, d.Count, d.LastHour)).ToList(), dead.Max(d => d.Latest)));

        var notifications = await settings.Get<NotificationSettings>(ct);
        foreach (var channel in await DeliveryHealth.Of(db, notifications, services.GetService<Raval.Core.Security.OutboundGuard>(), ct))
            list.Add(AlertRules.Delivery(channel));

        // (the web edition's containers come and go with names of their own: an alert naming one would outlive it)
        list.Add(AlertRules.Ai(ai.Status(), s, options.Web.Enabled ? null : _machine));
        // the machine's own: in the web edition it is the host's, which replaces it
        if (options.Web.Enabled) return list;
        list.Add(AlertRules.Memory(governor.Current, s, _machine));
        list.Add(AlertRules.Certificate(ServedCertificateExpiry(), now, s, _machine));
        list.Add(AlertRules.Abandoned(worker.Abandoned(), _machine));
        return list;
    }

    private void Disks(List<AlertSignal> list, MonitoringSettings s)
    {
        var backupFolder = BackupService.FolderOf(options);
        // the folders' own volumes (a backups folder may be a mounted disk, a junction or a link under the data folder's)
        var sameVolume = Volumes.Same(options.DataDir, backupFolder);
        // one notice for one disk: the backups on the data disk are told with it, to both audiences
        list.Add(AlertRules.Disk("disk:data", "دیسک داده‌ها", options.DataDir, HealthRules.Volume(options.DataDir),
            sameVolume ? Perm.ManageSystem | Perm.ManageBackups : Perm.ManageSystem, s, _machine));
        list.Add(sameVolume
            ? new($"disk:backup@{_machine}", "disk", HealthRules.Ok, "فضای دیسک پشتیبان رو به پایان است", "پشتیبان‌ها روی دیسک داده‌ها هستند.", Perm.ManageBackups)
            : AlertRules.Disk("disk:backup", "دیسک پشتیبان", backupFolder, HealthRules.Volume(backupFolder), Perm.ManageBackups, s, _machine));
    }

    /// <summary>When the certificate this server serves expires (null with HTTPS off).</summary>
    private DateTime? ServedCertificateExpiry()
    {
        if (options.Server.HttpsPort <= 0) return null;
        try { return services.GetKeyedService<X509Certificate2>(ServerHost.CertificateKey)?.NotAfter.ToUniversalTime(); }
        catch (Exception e) { log.LogWarning(e, "health alerts: the HTTPS certificate could not be read"); return null; }
    }

    /// <summary>Records the signals and sends the notices they call for (see <see cref="AlertPolicy"/>).</summary>
    public async Task<int> Apply(IReadOnlyList<AlertSignal> signals, MonitoringSettings s, DateTime now, CancellationToken ct)
    {
        if (signals.Count == 0) return 0;
        var keys = signals.Select(x => x.Key).ToArray();
        var stored = (await db.Query<(string Key, string Severity, DateTime Since, DateTime? NotifiedAt, string? NotifiedSeverity)>("""
            select key, severity, since, notified_at, notified_severity from core.health_alerts where key = any(@keys)
            """, new { keys }, ct)).ToDictionary(x => x.Key);
        // the people of every rule that may send a notice this round, looked up before any row is locked
        var people = new Dictionary<Perm, List<Guid>>();
        foreach (var signal in signals)
        {
            var row = stored.TryGetValue(signal.Key, out var r) ? new AlertState(r.Severity, r.Since, r.NotifiedAt, r.NotifiedSeverity) : null;
            if (AlertPolicy.Decide(row, signal.Severity, signal.Delay, now, s.RepeatHours, signal.Latest).Notice != AlertNotice.None && !people.ContainsKey(signal.Audience))
                people[signal.Audience] = await Holders(signal.Audience, ct);
        }

        var sent = 0;
        using var scope = scopes.CreateScope();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        foreach (var signal in signals)
        {
            var told = await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("""
                    insert into core.health_alerts (key, rule, severity, title, message, since, checked_at, checked_by)
                    values (@Key, @Rule, 'ok', @Title, @Message, @now, @now, @machine) on conflict (key) do nothing
                    """, new { signal.Key, signal.Rule, signal.Title, signal.Message, now, machine = _machine }, ct));
                var r = await c.QuerySingleAsync<(string Severity, DateTime Since, DateTime? NotifiedAt, string? NotifiedSeverity)>(tx.Cmd("""
                    select severity, since, notified_at, notified_severity from core.health_alerts where key = @Key for update
                    """, new { signal.Key }, ct));
                var (next, notice) = AlertPolicy.Decide(new AlertState(r.Severity, r.Since, r.NotifiedAt, r.NotifiedSeverity), signal.Severity, signal.Delay, now,
                    s.RepeatHours, signal.Latest);
                // another server changed the row since the people were looked up: the notice waits for the next round
                if (notice != AlertNotice.None && !people.ContainsKey(signal.Audience))
                    (next, notice) = (new AlertState(signal.Severity, next.Since, r.NotifiedAt, r.NotifiedSeverity), AlertNotice.None);
                await c.ExecuteAsync(tx.Cmd("""
                    update core.health_alerts set rule = @Rule, severity = @Severity, title = @Title, message = @Message, since = @Since,
                           checked_at = @now, checked_by = @machine, notified_at = @NotifiedAt, notified_severity = @NotifiedSeverity,
                           notices = notices + @count
                    where key = @Key
                    """, new
                {
                    signal.Key, signal.Rule, next.Severity, signal.Title, signal.Message, next.Since, now, machine = _machine,
                    next.NotifiedAt, next.NotifiedSeverity, count = notice == AlertNotice.None ? 0 : 1,
                }, ct));
                if (notice == AlertNotice.None) return 0;
                var (title, body) = Wording(signal, notice, next.Since);
                foreach (var u in people[signal.Audience])
                    await notifier.Add(tx, new NotificationInput(u, "system.alert", title, body, signal.Link ?? "/admin/ops?tab=health",
                        new { key = signal.Key, rule = signal.Rule, severity = signal.Severity, notice = notice.ToString().ToLowerInvariant() }, s.AlertEmail), ct);
                return 1;
            }, ct);
            if (told > 0)
                log.LogWarning("health alert {Key}: {Severity} ({Message})", signal.Key, signal.Severity, signal.Message);
            sent += told;
        }
        try { await notifier.Flush(); } catch { /* live push is best effort */ }
        return sent;
    }

    private static (string Title, string Body) Wording(AlertSignal signal, AlertNotice notice, DateTime since)
    {
        if (notice == AlertNotice.Resolve) return ("رفع شد: " + signal.Title, signal.Message);
        var prefix = signal.Severity == HealthRules.Critical ? "بحرانی: " : "هشدار: ";
        var body = notice == AlertNotice.Repeat ? $"{signal.Message} (از {Jalali.Format(since, true, true)} ادامه دارد)" : signal.Message;
        return (prefix + signal.Title, body);
    }

    /// <summary>Holders of any of the permissions (each falls back to the system administrators).</summary>
    private async Task<List<Guid>> Holders(Perm audience, CancellationToken ct)
    {
        var all = new List<Guid>();
        for (var bits = (ulong)audience; bits != 0; bits &= bits - 1)
        {
            var perm = (Perm)(long)(1UL << BitOperations.TrailingZeroCount(bits));
            foreach (var u in await directory.GlobalHolders(perm, 50, ct))
                if (!all.Contains(u)) all.Add(u);
        }
        return all;
    }

    /// <summary>The alerts to show: open ones first, then those resolved or told in the last week.</summary>
    public Task<List<System.Text.Json.Nodes.JsonObject>> List(CancellationToken ct) => db.Rows("""
        select key, rule, severity, title, message, since, checked_at, checked_by, notified_at, notified_severity, notices
        from core.health_alerts
        where severity <> 'ok' or notified_at > now() - interval '7 days'
        order by case severity when 'critical' then 0 when 'warning' then 1 else 2 end, since desc
        limit 200
        """, ct: ct);

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin", "admin");
        g.MapGet("/alerts", async (UserContext who, AccessService access, HealthAlertService alerts, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewSystemHealth, ct);
            return Results.Ok(new { items = await alerts.List(ct) });
        });
    }
}
