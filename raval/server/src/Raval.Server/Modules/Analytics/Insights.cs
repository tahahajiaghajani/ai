using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Reports;

namespace Raval.Modules.Analytics;

/// <summary>An insight before it is stored.</summary>
public sealed record InsightDraft(string Kind, string Fingerprint, JsonObject Scope, Guid? SecurableId, string Title, string Body, JsonNode? Data, string Severity, TimeSpan ValidFor);

/// <summary>
/// Insights («بینش‌ها»): computed daily from real data by <see cref="InsightsJob"/> over the items that follow their
/// container's permissions, and read with security trimming — insights about a process need the monitor permission
/// on all of its cases, about a form the reading of all of its records (not narrowed to one's own by «own items»),
/// others are for system administrators.
/// </summary>
public sealed class InsightStore(Db db, AccessService access)
{
    public async Task Save(IEnumerable<InsightDraft> drafts, CancellationToken ct)
    {
        await db.Tx(async (c, tx) =>
        {
            foreach (var d in drafts)
            {
                await c.ExecuteAsync(tx.Cmd("delete from rpt.insights where fingerprint = @fp and dismissed_at is null", new { fp = d.Fingerprint }, ct));
                await c.ExecuteAsync(tx.Cmd("""
                    insert into rpt.insights (id, kind, scope, securable_id, title, body, data, severity, valid_until, fingerprint)
                    values (@id, @kind, @scope, @sec, @title, @body, @data, @severity, now() + @valid, @fp)
                    """, new
                {
                    id = Uuid7.New(), kind = d.Kind, scope = new Jsonb(d.Scope), sec = d.SecurableId, title = d.Title, body = d.Body,
                    data = new Jsonb(d.Data), severity = d.Severity, valid = d.ValidFor, fp = d.Fingerprint,
                }, ct));
            }
        }, ct);
    }

    private async Task<bool> CanRead(UserContext who, Guid? securableId, CancellationToken ct)
    {
        if (who.IsSystem) return true;
        if (securableId is not { } sid) return (await access.Global(who, ct)).Has(Perm.ManageSystem) || who.User?.IsSystemAdmin == true;
        var s = await access.Securable(sid, ct);
        if (s is null) return false;
        return s.Type switch
        {
            "process" => (await access.Rows(who, sid, Perm.MonitorInstances, ct)).All,
            "form" => (await access.Rows(who, sid, Perm.ViewItems, ct)).All && !await OwnItemsOnly(who, sid, ct),
            _ => (await access.Effective(who, sid, ct)).Has(Perm.ViewReports),
        };
    }

    /// <summary>The form's «own items» reading setting narrows the person to their own records (designers excepted),
    /// as the forms module's record rule does.</summary>
    private async Task<bool> OwnItemsOnly(UserContext who, Guid formSecurable, CancellationToken ct)
    {
        var read = await db.Scalar<string?>("select settings->'itemLevel'->>'read' from forms.forms where securable_id = @formSecurable and deleted_at is null",
            new { formSecurable }, ct);
        return read == "own" && !(await access.Effective(who, formSecurable, ct)).Has(Perm.ManageLists);
    }

    public async Task<List<JsonObject>> Read(UserContext who, int limit, Guid? processId, string? kind, CancellationToken ct)
    {
        var rows = await db.Rows("""
            select id, kind, scope, securable_id, title, body, data, severity, created_at, valid_until from rpt.insights
            where dismissed_at is null and (valid_until is null or valid_until > now())
              and (@kind::text is null or kind = @kind) and (@pid::text is null or scope->>'processId' = @pid)
            order by case severity when 'critical' then 0 when 'warning' then 1 else 2 end, created_at desc, id desc limit 500
            """, new { kind, pid = processId?.ToString() }, ct);
        var cache = new Dictionary<Guid, bool>();
        var result = new List<JsonObject>();
        foreach (var r in rows)
        {
            Guid? sec = r["securableId"] is JsonValue v && Guid.TryParse(v.ToString(), out var g) ? g : null;
            var ok = sec is { } k && cache.TryGetValue(k, out var hit) ? hit : await CanRead(who, sec, ct);
            if (sec is { } k2) cache[k2] = ok;
            if (!ok) continue;
            r.Remove("securableId");
            result.Add(r);
            if (result.Count >= limit) break;
        }
        return result;
    }

    public async Task Dismiss(UserContext who, Guid id, CancellationToken ct)
    {
        var row = await db.One<(Guid Id, Guid? SecurableId)?>("select id, securable_id from rpt.insights where id = @id and dismissed_at is null", new { id }, ct)
                  ?? throw ApiException.NotFound("بینش پیدا نشد.");
        if (!await CanRead(who, row.SecurableId, ct)) throw ApiException.NotFound("بینش پیدا نشد.");
        if (row.SecurableId is { } sid && !who.IsSystem)
        {
            var p = await access.Effective(who, sid, ct);
            if (!(p.Has(Perm.ManageInstances) || p.Has(Perm.DesignProcess) || p.Has(Perm.ManageLists) || p.Has(Perm.ManageReports)))
                throw ApiException.Forbidden("کنار گذاشتن این بینش دسترسی مدیریت لازم دارد.");
        }
        await db.Exec("update rpt.insights set dismissed_at = now(), dismissed_by = @by where id = @id", new { id, by = who.User?.Id }, ct);
    }
}

/// <summary>
/// Daily insights (lane reports): per active process — unusual days, the main bottleneck, rework, open tasks at SLA
/// risk, next week's forecast and workload imbalance —, unusual record volumes per form, and optionally the AI's
/// recommendations from those numbers (background priority, numbers verified against the facts).
/// </summary>
public sealed class InsightsJob(Db db, AnalyticsService analytics, ReportEngine engine, Catalog catalog, InsightStore store, IAiGateway ai,
    SettingsService settings, ILogger<InsightsJob> log) : IJobHandler
{
    public const string KindName = "analytics.insights.daily";
    public string Kind => KindName;
    public string Lane => Lanes.Reports;

    /// <summary>How long a run begins further calls of the model: each may take minutes, and a run has a limit (three minutes
    /// in the web edition).</summary>
    internal TimeSpan Turn { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>The numbers first, stored at once; then the model's advice, process by process and each stored as it comes,
    /// over as many runs as it takes (what is left is in the payload): a slow model costs neither the insights nor the
    /// advice it gave before.</summary>
    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var s = await settings.Get<ReportSettings>(ct);
        if (!s.InsightsEnabled && !job.Get("force", false)) return JobOutcome.Done(new JsonObject { ["skipped"] = "disabled" });
        var state = job.Payload;
        var stepped = false; // every run comes a step further, however long it took
        if (state["advise"] is not JsonArray advise)
        {
            var drafts = await Generate(ct);
            await store.Save(drafts, ct);
            state["advise"] = advise = Advisable(drafts);
            state["insights"] = drafts.Count;
            stepped = true;
        }
        while (advise.Count > 0 && s.AiRecommendations && ai.IsAvailable(AiCapability.Chat))
        {
            if (stepped && clock.Elapsed > Turn) return JobOutcome.Continue(TimeSpan.Zero, state);
            stepped = true;
            if (await Recommend(advise[0]!.AsObject(), ct) is not { } advice) break;
            await store.Save(advice, ct);
            state["insights"] = job.Get("insights", 0) + advice.Count;
            advise.RemoveAt(0);
        }
        return JobOutcome.Done(new JsonObject { ["insights"] = job.Get("insights", 0) });
    }

    private static JsonObject ScopeOf(ProcessRow p) => new() { ["processId"] = p.Id.ToString(), ["processName"] = p.Name };

    /// <summary>
    /// An anomaly insight's fingerprint: what it is about and its day as the Gregorian yyyyMMdd of <c>data.day</c>, in any
    /// culture. Before raval.exe pinned the invariant culture a server whose account was set to Persian wrote the Persian
    /// calendar's day here (anomaly:…:14050912); migration 0404 rewrote those, so the first run after the upgrade replaces
    /// them instead of showing each anomaly twice.
    /// </summary>
    internal static string AnomalyFingerprint(string subject, DateTime day) =>
        "anomaly:" + subject + ":" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public async Task<List<InsightDraft>> Generate(CancellationToken ct)
    {
        // insights are read by everyone who reads all of the process or form (InsightStore.CanRead): count only what they all see
        var sc = engine.Context(UserContext.System(), containerOnly: true);
        var drafts = new List<InsightDraft>();
        var processes = await db.Query<ProcessRow>("""
            select p.id, p.key, p.name, p.securable_id, p.current_version from bpm.processes p
            where p.deleted_at is null and exists (select 1 from bpm.instances i where i.process_id = p.id and i.started_at > now() - interval '180 days')
            order by p.name limit 200
            """, ct: ct);
        var today = Periods.Utc(Periods.LocalToday(DateTime.UtcNow));
        // official holidays are no unusual days
        var calendar = await BusinessCalendar.Load(settings, db, DateTime.UtcNow, ct);
        foreach (var p in processes)
        {
            try { drafts.AddRange(await ForProcess(sc, p, today, calendar, ct)); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "insights for process {Process} failed", p.Id); }
        }
        foreach (var ds in (await catalog.All(ct)).Where(d => d.Group == "form" && d.SecurableId is not null))
        {
            try { drafts.AddRange(await ForForm(sc, ds, today, calendar, ct)); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "insights for form {Form} failed", ds.Key); }
        }
        return drafts;
    }

    private async Task<List<InsightDraft>> ForProcess(ScopeContext sc, ProcessRow p, DateTime today, BusinessCalendar calendar, CancellationToken ct)
    {
        var list = new List<InsightDraft>();
        var name = p.Name;
        // unusual days (yesterday and the day before)
        foreach (var a in (await analytics.Anomalies(sc, p.Id, 2, ct, calendar: calendar)).Take(3))
        {
            var label = AnalyticsService.Metrics[a.Metric];
            list.Add(new InsightDraft("anomaly", AnomalyFingerprint($"{p.Id}:{a.Metric}", a.Day), ScopeOf(p), p.SecurableId,
                $"{(a.Direction == "up" ? "افزایش" : "کاهش")} غیرعادی {label} در «{name}»",
                $"{label} در {Jalali.Format(a.Day, persianDigits: true)}: {Fmt.Number(a.Value, 0)} در برابر میانهٔ {Fmt.Number(a.Baseline, 1)} در روزهای مشابه.",
                JsonSerializer.SerializeToNode(a, Json.Options), a.Severity, TimeSpan.FromDays(7)));
        }
        // bottleneck and rework over the last 60 days
        var period = new Period(today.AddDays(-60), today.AddDays(1), "۶۰ روز اخیر");
        var (mining, _, _) = await analytics.Mine(sc, p.Id, period, ct);
        if (mining.Bottlenecks.FirstOrDefault() is { } b && mining.Summary.Cases >= 5 && (b.MeanWaitHours ?? 0) + (b.MeanProcessingHours ?? 0) >= 8)
        {
            var hours = (b.MeanWaitHours ?? 0) + (b.MeanProcessingHours ?? 0);
            list.Add(new InsightDraft("bottleneck", $"bottleneck:{p.Id}", ScopeOf(p), p.SecurableId,
                $"گلوگاه «{name}»: مرحلهٔ «{b.Name}»",
                $"{Fmt.Percent(b.TimeShare)} از زمان پرونده‌ها در ۶۰ روز اخیر صرف «{b.Name}» شده است (میانگین {Fmt.Value(hours, "hours", null)} برای هر بار). {b.Reason}",
                JsonSerializer.SerializeToNode(b, Json.Options), b.TimeShare >= 0.5 ? "warning" : "info", TimeSpan.FromDays(2)));
        }
        if (mining.Summary.Cases >= 10 && mining.Rework.Share >= 0.2)
        {
            var top = mining.Rework.Activities.FirstOrDefault();
            list.Add(new InsightDraft("rework", $"rework:{p.Id}", ScopeOf(p), p.SecurableId,
                $"دوباره‌کاری در {Fmt.Percent(mining.Rework.Share)} پرونده‌های «{name}»",
                top is null ? "پرونده‌ها برخی مراحل را چند بار طی کرده‌اند." : $"بیشترین تکرار در مرحلهٔ «{top.Name}» ({Periods.Fa(top.Cases)} پرونده).",
                JsonSerializer.SerializeToNode(mining.Rework, Json.Options), mining.Rework.Share >= 0.35 ? "warning" : "info", TimeSpan.FromDays(2)));
        }
        // SLA risk of open tasks: every open task counts (not a ranked top list)
        var (open, breached, high) = await analytics.RiskCounts(sc, p.Id, ct);
        if (breached + high > 0)
            list.Add(new InsightDraft("sla_risk", $"sla_risk:{p.Id}", ScopeOf(p), p.SecurableId,
                $"{Periods.Fa(breached + high)} کار «{name}» در خطر نقض موعد",
                $"{Periods.Fa(breached)} کار از موعد گذشته و {Periods.Fa(high)} کار با احتمال زیاد از موعد می‌گذرد.",
                new JsonObject { ["breached"] = breached, ["high"] = high, ["open"] = open }, breached > 0 ? "critical" : "warning", TimeSpan.FromDays(1)));
        // forecast of next week vs last week
        var fc = JsonSerializer.SerializeToNode(await analytics.Forecast(sc, "cases", "day", p.Id, 7, ct), Json.Options)!;
        var hist = (fc["history"] as JsonArray ?? []).TakeLast(7).Sum(x => x?["value"]?.GetValue<double>() ?? 0);
        var next = (fc["forecast"] as JsonArray ?? []).Sum(x => x?["value"]?.GetValue<double>() ?? 0);
        if (hist >= 5 && Math.Abs(next - hist) / hist >= 0.25)
            list.Add(new InsightDraft("forecast", $"forecast:{p.Id}", ScopeOf(p), p.SecurableId,
                $"پیش‌بینی {(next > hist ? "افزایش" : "کاهش")} {Fmt.Percent(Math.Abs(next - hist) / hist)} پرونده‌های «{name}» در هفتهٔ آینده",
                $"حدود {Fmt.Number(next, 0)} پرونده در ۷ روز آینده در برابر {Fmt.Number(hist, 0)} در ۷ روز گذشته ({fc["model"]}).",
                new JsonObject { ["next7"] = Math.Round(next, 1), ["last7"] = hist, ["model"] = fc["model"]?.DeepClone() }, next > hist * 1.5 ? "warning" : "info", TimeSpan.FromDays(2)));
        // workload balance
        var wl = JsonSerializer.SerializeToNode(await analytics.Workload(sc, p.Id, ct), Json.Options)!;
        if (wl["balance"]?["imbalanced"]?.GetValue<bool>() == true)
        {
            var max = wl["balance"]!["max"]!.GetValue<double>();
            var median = wl["balance"]!["median"]!.GetValue<double>();
            list.Add(new InsightDraft("workload", $"workload:{p.Id}", ScopeOf(p), p.SecurableId,
                $"توزیع نامتوازن کار در «{name}»",
                $"بیشترین کار باز یک نفر {Fmt.Number(max, 0)} است در حالی که میانه {Fmt.Number(median, 0)} است؛ بازتقسیم کار را بررسی کنید.",
                wl["balance"]!.DeepClone(), "warning", TimeSpan.FromDays(1)));
        }
        return list;
    }

    private async Task<List<InsightDraft>> ForForm(ScopeContext sc, DatasetDef ds, DateTime today, BusinessCalendar calendar, CancellationToken ct)
    {
        var spec = new QuerySpec
        {
            Dataset = ds.Key, Dimensions = [new DimensionSpec { Field = ds.DefaultTime!, Bucket = "day" }], Measures = [new MeasureSpec { Agg = "count" }],
            TimeRange = new TimeRangeSpec { Preset = "custom", From = Jalali.Format(today.AddDays(-70)), To = Jalali.Format(today.AddDays(-1)) },
        };
        var r = await engine.Run(sc, spec, ct);
        var series = r.Rows.Select(x => (Day: Buckets.StartOf("day", x["d0"]?.ToString()) ?? today, Value: (double)(ReportEngine.Num(x["m0"]) ?? 0))).ToList();
        var list = new List<InsightDraft>();
        foreach (var a in AnomalyDetector.Scan("records", series, 2, calendar).Take(1))
            list.Add(new InsightDraft("anomaly", AnomalyFingerprint(ds.Key, a.Day), new JsonObject { ["formId"] = ds.FormId?.ToString(), ["dataset"] = ds.Key, ["formName"] = ds.Label },
                ds.SecurableId, $"{(a.Direction == "up" ? "افزایش" : "کاهش")} غیرعادی ثبت «{ds.Label}»",
                $"{Fmt.Number(a.Value, 0)} مورد در {Jalali.Format(a.Day, persianDigits: true)} در برابر میانهٔ {Fmt.Number(a.Baseline, 1)} در روزهای مشابه.",
                JsonSerializer.SerializeToNode(a, Json.Options), a.Severity, TimeSpan.FromDays(7)));
        return list;
    }

    /// <summary>What the model is asked about: the processes with warning insights (twenty at most), each with its findings.</summary>
    private static JsonArray Advisable(List<InsightDraft> drafts) =>
        new([.. drafts.Where(d => d.Severity is "warning" or "critical" && d.Scope["processId"] is not null)
            .GroupBy(d => d.Scope["processId"]!.ToString()).Take(20)
            .Select(g => (JsonNode)new JsonObject
            {
                ["scope"] = g.First().Scope.DeepClone(),
                ["securableId"] = g.First().SecurableId?.ToString(),
                ["facts"] = new JsonArray([.. g.Select(d => (JsonNode)new JsonObject { ["kind"] = d.Kind, ["text"] = d.Title + ": " + d.Body })]),
            })]);

    /// <summary>Up to three recommendations for one process from its findings (<see cref="Advisable"/>); a recommendation is
    /// kept only when it keeps to them (<see cref="FactCheck"/>: their numbers, each with its process, step or day, and their
    /// directions). Null when the model cannot answer now.</summary>
    private async Task<List<InsightDraft>?> Recommend(JsonObject about, CancellationToken ct)
    {
        var scope = about["scope"]!.AsObject();
        Guid? securableId = Guid.TryParse(about.Str("securableId"), out var sid) ? sid : null;
        var facts = about["facts"]!.AsArray().Select(f => new Fact(f.Str("kind") ?? "", f.Str("text") ?? "")).ToList();
        var schema = JsonNode.Parse("""
            {"type":"object","properties":{"recommendations":{"type":"array","maxItems":3,"items":{"type":"object",
             "properties":{"title":{"type":"string"},"body":{"type":"string"}},"required":["title","body"]}}},"required":["recommendations"]}
            """)!;
        JsonNode answer;
        try
        {
            answer = await ai.ChatJson([
                ChatMessage.System("""
                    تو مشاور بهبود فرایندهای یک بانک هستی. از روی یافته‌ها حداکثر سه پیشنهاد عملی و کوتاه به فارسی بده.
                    هیچ عدد تازه‌ای ننویس؛ اگر عددی می‌آوری باید دقیقاً همان عدد یافته‌ها باشد، با رقم (نه با حروف) و کنار همان
                    فرایند، مرحله یا روزی که در یافته‌ها کنارش آمده؛ نسبت تازه مثل «دو برابر» یا «نیمی» نساز و افزایش و کاهشِ یافته‌ها
                    را وارونه نگو.
                    """),
                ChatMessage.User("یافته‌ها:\n" + string.Join("\n", facts.Select(f => "- " + f.Text))),
            ], schema, new AiCaller(null, "reports.insights", AiPriority.Background), 600, ct: ct);
        }
        catch (Exception e) when (e is AiUnavailableException or AiBusyException or ApiException)
        {
            log.LogDebug(e, "AI recommendations skipped");
            return null;
        }
        var result = new List<InsightDraft>();
        foreach (var rec in answer["recommendations"] as JsonArray ?? [])
        {
            var title = PersianText.Clean(rec.Str("title"));
            var body = PersianText.Clean(rec.Str("body"));
            if (title.Length == 0 || title.Length > 200 || body.Length > 1000) continue;
            if (FactCheck.Problem(title + "\n" + body, facts, advice: true) is { } problem)
            {
                log.LogDebug("AI recommendation «{Title}» dropped: {Problem}", title, problem);
                continue;
            }
            result.Add(new InsightDraft("recommendation", $"recommendation:{scope["processId"]}:{result.Count}", (JsonObject)scope.DeepClone(), securableId, title, body,
                new JsonObject { ["source"] = "ai" }, "info", TimeSpan.FromDays(2)));
        }
        return result;
    }
}
