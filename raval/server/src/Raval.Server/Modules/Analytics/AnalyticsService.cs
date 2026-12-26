using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Reports;

namespace Raval.Modules.Analytics;

public sealed class ProcessRow
{
    public Guid Id { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid SecurableId { get; set; }
    public int? CurrentVersion { get; set; }
}

public sealed record SeriesPoint(DateTime Start, string Key, string Label, double Value);

/// <summary>The SLA-breach risk of one open task, with its case (number) and holder (null for a task waiting in a queue).</summary>
public sealed record TaskRisk(Guid TaskId, string Level, string LevelLabel, double? Risk, double ElapsedHours, double? BudgetHours, double? ExpectedRemainingHours,
    DateTime? ExpectedFinish, DateTime? DueAt, string Basis, int? Samples, string? ProcessName, string? Step, Guid? AssigneeId,
    Guid InstanceId, string? Number, string? HolderName);

/// <summary>
/// Analytics on the engine's real data, always under the person's process row security: event log and mining,
/// daily/monthly series and forecasts, SLA-breach risk of open tasks (empirical working-time distribution of the
/// same step), workload and assignment suggestions, robust anomalies of daily metrics. The SLA risk reads "now" from
/// the engine's clock (<see cref="ProcessClock"/>), as the engine decides breaches.
/// </summary>
public sealed class AnalyticsService(Db db, SettingsService settings, ProcessClock clock)
{
    public static Task<Scope> Scope(ScopeContext sc, CancellationToken ct) => sc.Memo("process-scope", () => SystemDatasets.ProcessScope(sc, ct));

    /// <summary>The process if the person may analyse all (or their row-filtered share of) its cases.</summary>
    public async Task<ProcessRow> ProcessFor(ScopeContext sc, Guid id, CancellationToken ct)
    {
        var p = await db.One<ProcessRow>("select id, key, name, securable_id, current_version from bpm.processes where id = @id and deleted_at is null", new { id }, ct)
                ?? throw ApiException.NotFound("فرایند پیدا نشد.");
        if (sc.IsSystem) return p;
        var rows = await sc.Rows(p.SecurableId, Perm.MonitorInstances, ct);
        if (!rows.Allowed)
        {
            var perm = await sc.Effective(p.SecurableId, ct);
            if (!perm.Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرایند پیدا نشد.");
            throw ApiException.Forbidden("برای تحلیل این فرایند دسترسی «نظارت بر پرونده‌ها» لازم است.");
        }
        return p;
    }

    /// <summary>Processes the person may analyse.</summary>
    public async Task<List<ProcessRow>> Processes(ScopeContext sc, CancellationToken ct)
    {
        var all = await db.Query<ProcessRow>("select id, key, name, securable_id, current_version from bpm.processes where deleted_at is null order by name", ct: ct);
        var list = new List<ProcessRow>();
        foreach (var p in all)
            if (sc.IsSystem || (await sc.Rows(p.SecurableId, Perm.MonitorInstances, ct)).Allowed) list.Add(p);
        return list;
    }

    // ------------------------------------------------------------------------------------------ event log & mining
    public async Task<(List<CaseInfo> Cases, List<LogEvent> Events, Dictionary<Guid, Guid> CaseVersions, bool Truncated)> EventLog(
        ScopeContext sc, Guid processId, Period period, int maxEvents, CancellationToken ct)
    {
        var scope = await Scope(sc, ct);
        var ps = new SqlParams("e");
        ps.Merge(scope.Args);
        var where = $"i.process_id = {ps.Add(processId)} and i.started_at >= {ps.Add(period.From)} and i.started_at < {ps.Add(period.To)} and ({scope.Predicate})";
        await using var c = await db.OpenAsync(ct);
        var cases = (await c.QueryAsync<(Guid Id, DateTime StartedAt, DateTime? EndedAt, string Status, Guid VersionId, string? Number)>(new CommandDefinition(
            $"select i.id, i.started_at, i.ended_at, i.status, i.version_id, i.number from bpm.instances i where {where} order by i.started_at, i.id limit 50000", ps.ToDapper(), cancellationToken: ct))).ToList();
        var events = (await c.QueryAsync<EventRow>(new CommandDefinition($"""
            select a.instance_id, a.node_id, a.node_type, coalesce(a.node_name, a.node_id) as name, a.started_at, a.ended_at, a.actor_id, u.org_unit_id as actor_unit, a.id
            from bpm.activity_log a join bpm.instances i on i.id = a.instance_id left join iam.users u on u.id = a.actor_id
            where a.process_id = {ps.Add(processId)} and {where}
            order by a.instance_id, a.started_at, a.id limit {maxEvents + 1}
            """, ps.ToDapper(), cancellationToken: ct))).ToList();
        var truncated = events.Count > maxEvents;
        return (cases.Select(x => new CaseInfo(x.Id, x.StartedAt, x.EndedAt, x.Status, x.Number)).ToList(),
            events.Take(maxEvents).Select(e => new LogEvent(e.InstanceId, e.NodeId, e.NodeType, e.Name, e.StartedAt, e.EndedAt, e.ActorId, e.ActorUnit, e.Id)).ToList(),
            cases.ToDictionary(x => x.Id, x => x.VersionId), truncated);
    }

    private sealed class EventRow
    {
        public Guid InstanceId { get; set; }
        public string NodeId { get; set; } = "";
        public string NodeType { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTime StartedAt { get; set; }
        public DateTime? EndedAt { get; set; }
        public Guid? ActorId { get; set; }
        public Guid? ActorUnit { get; set; }
        public long Id { get; set; }
    }

    /// <summary>Mining of one process over a period; conformance of each case against its own model version.</summary>
    public async Task<(MiningResult Result, bool Truncated, int Versions)> Mine(ScopeContext sc, Guid processId, Period period, CancellationToken ct)
    {
        var (cases, events, versions, truncated) = await EventLog(sc, processId, period, 200_000, ct);
        var models = new Dictionary<Guid, ProcessModelInfo>();
        foreach (var v in versions.Values.Distinct())
        {
            var model = await db.Scalar<string>("select model::text from bpm.process_versions where id = @v", new { v }, ct);
            models[v] = ProcessModelInfo.Parse(model is null ? null : JsonNode.Parse(model));
        }
        var result = ProcessMining.Mine(cases, events);
        if (models.Values.Any(m => m.HasFlows))
        {
            var traces = ProcessMining.Traces(events);
            var parts = cases.GroupBy(c => versions[c.Id]).Select(g => ProcessMining.Conform(g.ToList(), traces, models[g.Key])).Where(x => x.Available).ToList();
            var total = parts.Sum(p => p.Cases);
            var fitness = total == 0 ? 1 : parts.Sum(p => p.Fitness * p.Cases) / total;
            var deviations = parts.SelectMany(p => p.Deviations).GroupBy(d => (d.Source, d.Target))
                .Select(g => new Deviation(g.Key.Source, g.Key.Target, g.Sum(x => x.Count), g.Sum(x => x.Cases))).OrderByDescending(d => d.Count).Take(20).ToList();
            var conformance = new ConformanceResult(true, Math.Round(fitness, 4), parts.Sum(p => p.ConformingCases), total, deviations,
                parts.SelectMany(p => p.NotInModel).Distinct().ToList(), parts.Count == 0 ? [] : parts.Select(p => p.NeverExecuted).Aggregate((a, b) => a.Intersect(b).ToList()));
            result = new MiningResult
            {
                Summary = result.Summary, Nodes = result.Nodes, Edges = result.Edges, Variants = result.Variants, Rework = result.Rework,
                PeopleHandovers = result.PeopleHandovers, UnitHandovers = result.UnitHandovers, Bottlenecks = result.Bottlenecks, SlowUnits = result.SlowUnits,
                Conformance = conformance,
            };
        }
        return (result, truncated, models.Count);
    }

    // ------------------------------------------------------------------------------------------ series & forecast
    public static readonly Dictionary<string, string> Metrics = new()
    {
        ["cases"] = "پرونده‌های آغازشده", ["completed"] = "پرونده‌های پایان‌یافته", ["tasks"] = "کارهای ایجادشده",
        ["tasksCompleted"] = "کارهای انجام‌شده", ["overdue"] = "کارهای دارای تأخیر",
    };

    /// <summary>A daily ("day") or monthly ("jalali_month") count series, zero-filled, under the person's scope.</summary>
    public async Task<List<SeriesPoint>> Series(ScopeContext sc, string metric, string bucket, Guid? processId, DateTime from, DateTime to, CancellationToken ct)
    {
        if (!Metrics.ContainsKey(metric)) throw ApiException.BadRequest("سنجهٔ پیش‌بینی شناخته نیست.");
        var scope = await Scope(sc, ct);
        var ps = new SqlParams("s");
        ps.Merge(scope.Args);
        var pf = processId is null ? "" : $" and i.process_id = {ps.Add(processId.Value)}";
        var f = ps.Add(from);
        var t = ps.Add(to);
        string B(string expr) => Buckets.Sql(bucket, expr);
        var sql = metric switch
        {
            "cases" => $"select {B("i.started_at")} as k, count(*)::float8 as v from bpm.instances i where i.started_at >= {f} and i.started_at < {t}{pf} and ({scope.Predicate}) group by 1",
            "completed" => $"select {B("i.ended_at")} as k, count(*)::float8 as v from bpm.instances i where i.status = 'completed' and i.ended_at >= {f} and i.ended_at < {t}{pf} and ({scope.Predicate}) group by 1",
            "tasks" => $"select {B("t.created_at")} as k, count(*)::float8 as v from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.created_at >= {f} and t.created_at < {t}{pf} and ({scope.Predicate}) group by 1",
            "tasksCompleted" => $"select {B("t.completed_at")} as k, count(*)::float8 as v from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.status = 'completed' and t.completed_at >= {f} and t.completed_at < {t}{pf} and ({scope.Predicate}) group by 1",
            _ => $"select {B("t.due_at")} as k, count(*)::float8 as v from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.due_at >= {f} and t.due_at < {t} and t.due_at < now() and coalesce(t.completed_at, now()) > t.due_at{pf} and ({scope.Predicate}) group by 1",
        };
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<(string K, double V)>(new CommandDefinition(sql, ps.ToDapper(), cancellationToken: ct))).ToDictionary(x => x.K, x => x.V);
        return Buckets.Sequence(bucket, from, to)
            .Select(k => new SeriesPoint(Buckets.StartOf(bucket, k)!.Value, k, Buckets.KeyLabel(bucket, k), rows.GetValueOrDefault(k))).ToList();
    }

    public async Task<object> Forecast(ScopeContext sc, string metric, string grain, Guid? processId, int? horizon, CancellationToken ct)
    {
        var bucket = grain == "month" ? "jalali_month" : "day";
        var season = bucket == "day" ? 7 : 12;
        var nowStart = Buckets.StartOf(bucket, Buckets.KeyOf(bucket, sc.NowUtc))!.Value;
        var from = bucket == "day" ? nowStart.AddDays(-182) : Periods.ShiftMonths(nowStart, -36);
        var history = await Series(sc, metric, bucket, processId, from, nowStart, ct);
        // leading empty buckets (before the process existed) would teach the model zeros
        var firstData = history.FindIndex(p => p.Value > 0);
        if (firstData > 0) history = history.Skip(firstData).ToList();
        var h = Math.Clamp(horizon ?? (bucket == "day" ? 14 : 3), 1, bucket == "day" ? 90 : 24);
        var fit = Ets.Fit(history.Select(p => p.Value).ToList(), season);
        var values = Ets.Forecast(fit, history.Count, h, counts: true);
        var total = Ets.Total(fit, history.Count, h);
        var next = nowStart;
        var forecast = new List<object>();
        foreach (var v in values)
        {
            var key = Buckets.KeyOf(bucket, next);
            forecast.Add(new { key, label = Buckets.KeyLabel(bucket, key), value = Math.Round(v.Mean, 2), lower80 = Math.Round(v.Lower80, 2), upper80 = Math.Round(v.Upper80, 2),
                lower95 = Math.Round(v.Lower95, 2), upper95 = Math.Round(v.Upper95, 2) });
            next = Buckets.Next(bucket, next);
        }
        var unit = bucket == "day" ? "روز" : "ماه";
        return new
        {
            metric, metricLabel = Metrics[metric], grain = bucket, model = Ets.ModelName(fit), modelCode = fit.Model,
            parameters = new { alpha = Math.Round(fit.Alpha, 3), beta = Math.Round(fit.Beta, 3), gamma = Math.Round(fit.Gamma, 3), phi = fit.Phi, season = fit.Season },
            rmse = Math.Round(fit.Rmse, 3), mape = fit.Mape is null ? (double?)null : Math.Round(fit.Mape.Value, 4),
            history = history.Select((p, i) => new { p.Key, p.Label, p.Value, fitted = i < fit.Fitted.Length && !double.IsNaN(fit.Fitted[i]) ? Math.Round(fit.Fitted[i], 2) : (double?)null }),
            forecast,
            total = new { value = Math.Round(total.Mean, 2), lower80 = Math.Round(total.Lower80, 2), upper80 = Math.Round(total.Upper80, 2),
                lower95 = Math.Round(total.Lower95, 2), upper95 = Math.Round(total.Upper95, 2) },
            summary = history.Count < 3
                ? "دادهٔ کافی برای پیش‌بینی نیست."
                : $"پیش‌بینی {Periods.Fa(h)} {unit} آینده: حدود {Fmt.Number(total.Mean, 0)} ({Metrics[metric]})، بازهٔ ۸۰٪ از {Fmt.Number(Math.Floor(total.Lower80), 0)} تا {Fmt.Number(Math.Ceiling(total.Upper80), 0)}.",
        };
    }

    // ------------------------------------------------------------------------------------------ SLA risk
    private sealed class OpenTask
    {
        public Guid Id { get; set; }
        public Guid ProcessId { get; set; }
        public string NodeId { get; set; } = "";
        public string Name { get; set; } = "";
        public string? ProcessName { get; set; }
        public Guid ProcessSecurable { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? DueAt { get; set; }
        public Guid? AssigneeId { get; set; }
        public Guid InstanceId { get; set; }
        public string? Number { get; set; }
        public string? AssigneeName { get; set; }
    }

    public static string LevelLabel(string level) => level switch
    {
        "breached" => "نقض‌شده", "high" => "ریسک زیاد", "medium" => "ریسک متوسط", "low" => "ریسک کم", _ => "بدون موعد",
    };

    /// <summary>
    /// P(task ends after its due time | still open now) from how long the completed tasks of the same process step took
    /// (falling back to the whole process, then to elapsed/budget), and how long it will probably have taken when done.
    /// <para>
    /// Durations are working time, and the working clock stands still outside office hours, on the weekend and on
    /// holidays: a task opened then has had no working time yet, and a step done entirely then took none. So a duration is
    /// a <see cref="WorkSpan"/>, the working time and how long the clock had stood still when the step was done, and it
    /// reads the same way for the risk and for the finish. The steps the task is compared with are those that took at least
    /// as long as it has so far: more working time, or as much and done no sooner in the stretch the clock stands still in
    /// than now is (at zero working time, the ones done outside office hours that long or longer after being opened; one of
    /// the same working time done in office hours would be done by now). A step is late when it took longer than the task's
    /// budget (<see cref="BusinessCalendar.Budget"/>): more working time, or — due before office hours resume — as much, but
    /// done later in that stretch than the due time. Their late share is read with one pseudo-step late with probability
    /// one half (a symmetric prior), so a few steps read neither as surely late nor as surely in time, and the risk lies
    /// between their late share and one half: a share at a level's edge keeps its level or leans to "medium". When no step
    /// took as long as the task has, the history tells nothing of what is left and the elapsed/budget rule
    /// (<see cref="Heuristic"/>) decides, as with too little history. The answer depends on the time behind the task, not
    /// on the hour of the week it is asked at.
    /// </para>
    /// The expected span is the median of the compared steps' spans: <see cref="BusinessCalendar.At"/> turns it into the
    /// probable finish, which is after the due time only when the median step is late — when at least half the steps the
    /// task is compared with are late, so the risk is at least one half. A task whose span is longer than its budget is
    /// overdue.
    /// </summary>
    public static (double? Risk, WorkSpan? Expected, string Basis) EstimateRisk(IReadOnlyList<WorkSpan> history, WorkSpan elapsed, WorkSpan? budget, int minSamples = 8)
    {
        if (budget is { } limit && elapsed.CompareTo(limit) > 0) return (1, null, "overdue");
        if (history.Count >= minSamples)
        {
            var atRisk = history.Where(x => x.CompareTo(elapsed) >= 0).Order().ToList();
            var expected = Median(atRisk);
            if (budget is not { } b) return (null, expected, "history");
            if (atRisk.Count > 0) return ((atRisk.Count(x => x.CompareTo(b) > 0) + 0.5) / (atRisk.Count + 1.0), expected, "history");
        }
        if (budget is not { } rule) return (null, null, "none");
        return (Heuristic(elapsed.Hours, rule.Hours), null, "heuristic");
    }

    /// <summary>The estimate in working hours alone, as in office hours, where the clock never stands still; the expected
    /// remaining working hours instead of the expected span.</summary>
    public static (double? Risk, double? ExpectedRemaining, string Basis) EstimateRisk(IReadOnlyList<double> history, double elapsed, double? budget, int minSamples = 8)
    {
        var now = WorkSpan.FromHours(elapsed);
        var (risk, expected, basis) = EstimateRisk(history.Select(x => WorkSpan.FromHours(x)).ToList(), now, budget is { } b ? WorkSpan.FromHours(b) : null, minSamples);
        return (risk, expected is { } x ? (x.Working - now.Working).TotalHours : null, basis);
    }

    /// <summary>The middle of sorted spans; of an even count, the middle two's: halfway between their working times when they
    /// differ (the clock runs in between), halfway between the times they stood still when not.</summary>
    private static WorkSpan? Median(List<WorkSpan> sorted)
    {
        if (sorted.Count == 0) return null;
        var hi = sorted[sorted.Count / 2];
        if (sorted.Count % 2 == 1) return hi;
        var lo = sorted[sorted.Count / 2 - 1];
        static TimeSpan Mid(TimeSpan a, TimeSpan b) => a + TimeSpan.FromTicks((b.Ticks - a.Ticks) / 2);
        return lo.Working == hi.Working ? new WorkSpan(lo.Working, Mid(lo.Still, hi.Still)) : new WorkSpan(Mid(lo.Working, hi.Working), TimeSpan.Zero);
    }

    /// <summary>
    /// The elapsed/budget rule, for a task with no past steps to go by (too little history, or none that took as long as it
    /// has so far): low until about 80% of the working budget is spent.
    /// One working hour is added to both, so a short budget reads by how little working time is left of it, not only by its
    /// share: ten working minutes to the due time are high risk though none of them has passed, as no working time at all is
    /// (due before office hours resume), and the rule runs on from no budget to a long one without a step. A spent budget
    /// reads the same whatever its length; long budgets read by their share.
    /// </summary>
    public static double Heuristic(double elapsed, double budget) =>
        Math.Round(1 / (1 + Math.Exp(-8 * ((elapsed + 1) / (Math.Max(0, budget) + 1) - 0.8))), 4);

    public static string Level(double? risk, string basis) => basis == "overdue" ? "breached" : risk switch
    {
        null => "none", < 0.3 => "low", < 0.6 => "medium", _ => "high",
    };

    /// <param name="now">the engine's clock (<see cref="ProcessClock"/>), read once for the whole answer</param>
    private async Task<List<TaskRisk>> Risks(ScopeContext sc, List<OpenTask> tasks, DateTime now, CancellationToken ct)
    {
        var cal = await BusinessCalendar.Load(settings, db, now, ct);
        var since = now.AddDays(-365);
        var cache = new Dictionary<(Guid, string?), List<WorkSpan>>();
        async Task<List<WorkSpan>> History(Guid process, string? node)
        {
            if (cache.TryGetValue((process, node), out var h)) return h;
            var rows = await db.Query<(DateTime CreatedAt, DateTime CompletedAt)>("""
                select created_at, completed_at from bpm.tasks
                where process_id = @process and (@node::text is null or node_id = @node) and status = 'completed' and completed_at is not null
                  and completed_at > @since
                order by completed_at desc, id desc limit 500
                """, new { process, node, since }, ct);
            h = rows.Select(r => cal.Span(r.CreatedAt, r.CompletedAt)).ToList();
            cache[(process, node)] = h;
            return h;
        }
        var result = new List<TaskRisk>();
        foreach (var t in tasks)
        {
            var elapsed = cal.Span(t.CreatedAt, now);
            WorkSpan? budget = t.DueAt is { } due ? cal.Budget(t.CreatedAt, due) : null;
            // past its due time on the calendar: breached, though no working time may have passed since (due on Thursday)
            var pastDue = t.DueAt is { } d && now > d;
            var history = await History(t.ProcessId, t.NodeId);
            var basis = "step";
            if (history.Count < 8)
            {
                var all = await History(t.ProcessId, null);
                if (all.Count >= 8) { history = all; basis = "process"; }
            }
            var (risk, expected, how) = pastDue ? (1, null, "overdue") : EstimateRisk(history, elapsed, budget);
            if (how is not "history") basis = how;
            var level = Level(risk, how);
            var monitor = sc.IsSystem || (await sc.Rows(t.ProcessSecurable, Perm.MonitorInstances, ct)).Allowed;
            result.Add(new TaskRisk(t.Id, level, LevelLabel(level), risk is null ? null : Math.Round(risk.Value, 3), Math.Round(elapsed.Hours, 2),
                budget is null ? null : Math.Round(budget.Value.Hours, 2), expected is null ? null : Math.Round((expected.Value.Working - elapsed.Working).TotalHours, 2),
                expected is null ? null : cal.At(now, elapsed, expected.Value), t.DueAt, basis, monitor ? history.Count : null,
                t.ProcessName, t.Name, t.AssigneeId, t.InstanceId, t.Number, t.AssigneeName));
        }
        return result;
    }

    /// <param name="limit">most tasks read (the oldest first, or by <paramref name="orderBy"/>); null reads them all</param>
    private async Task<List<OpenTask>> VisibleTasks(ScopeContext sc, string extraWhere, object? extraArgs, int? limit, CancellationToken ct, string orderBy = "t.created_at, t.id")
    {
        var scope = await Scope(sc, ct);
        var ps = new SqlParams("t");
        ps.Merge(scope.Args);
        var dp = ps.ToDapper();
        if (extraArgs is not null) dp.AddDynamicParams(extraArgs);
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<OpenTask>(new CommandDefinition($"""
            select t.id, t.process_id, t.node_id, t.name, p.name as process_name, p.securable_id as process_securable, t.created_at, t.due_at, t.assignee_id,
                   t.instance_id, i.number, au.display_name as assignee_name
            from bpm.tasks t join bpm.instances i on i.id = t.instance_id join bpm.processes p on p.id = t.process_id
            left join iam.users au on au.id = t.assignee_id
            where t.status = 'open' and ({scope.Predicate}) and {extraWhere}
            order by {orderBy}{(limit is { } n ? $" limit {n}" : "")}
            """, dp, cancellationToken: ct))).ToList();
    }

    /// <summary>
    /// How many open tasks of a process (under the person's scope) there are, how many are past due and how many will
    /// probably miss their due time — over all of them, not a ranked top list (the daily SLA-risk insight).
    /// </summary>
    public async Task<(int Open, int Breached, int High)> RiskCounts(ScopeContext sc, Guid processId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var scope = await Scope(sc, ct);
        var ps = new SqlParams("rc");
        ps.Merge(scope.Args);
        var pid = ps.Add(processId);
        var at = ps.Add(now);
        // a statement of its own: no connection is held while the tasks and their risks are read below (each takes one)
        var (open, breached) = await db.One<(long Open, long Breached)>($"""
            select count(*), count(*) filter (where t.due_at < {at})
            from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where t.status = 'open' and t.process_id = {pid} and ({scope.Predicate})
            """, ps.ToDapper(), ct);
        // only tasks whose due time is still ahead can be at high risk (Level: past due is "breached", no due time "none")
        var ahead = await VisibleTasks(sc, "t.process_id = @rcProcess and t.due_at >= @rcNow", new { rcProcess = processId, rcNow = now }, null, ct);
        var high = (await Risks(sc, ahead, now, ct)).Count(r => r.Level == "high");
        return ((int)open, (int)breached, high);
    }

    /// <summary>Risk of the given open tasks (at most <paramref name="max"/> of them); tasks the person cannot see (or that are
    /// not open) are left out.</summary>
    public async Task<List<TaskRisk>> SlaRisk(ScopeContext sc, IReadOnlyList<Guid> taskIds, CancellationToken ct, int max = 500)
    {
        if (taskIds.Count == 0) return [];
        var tasks = await VisibleTasks(sc, "t.id = any(@ids)", new { ids = taskIds.Distinct().Take(max).ToArray() }, max, ct);
        var risks = await Risks(sc, tasks, clock.UtcNow, ct);
        var order = taskIds.Select((id, i) => (id, i)).GroupBy(x => x.id).ToDictionary(g => g.Key, g => g.First().i);
        return risks.OrderBy(r => order.GetValueOrDefault(r.TaskId, int.MaxValue)).ToList();
    }

    /// <summary>
    /// Open tasks with a holder that are at high risk of missing their due time (still ahead) and whose holder has not been
    /// told yet (<c>bpm.task_risk_alerts</c>), at most <paramref name="limit"/> read, the soonest due first.
    /// </summary>
    public async Task<List<TaskRisk>> NewHighRisks(ScopeContext sc, int limit, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var tasks = await VisibleTasks(sc, "t.assignee_id is not null and t.due_at > @hrNow and not exists (select 1 from bpm.task_risk_alerts ra where ra.task_id = t.id)",
            new { hrNow = now }, limit, ct, "t.due_at, t.id");
        return (await Risks(sc, tasks, now, ct)).Where(r => r.Level == "high").ToList();
    }

    /// <summary>Open tasks (optionally of one process) ordered by risk.</summary>
    public async Task<List<TaskRisk>> OpenRisks(ScopeContext sc, Guid? processId, int limit, CancellationToken ct)
    {
        var tasks = await VisibleTasks(sc, "(@pid::uuid is null or t.process_id = @pid)", new { pid = processId }, 2000, ct);
        var risks = await Risks(sc, tasks, clock.UtcNow, ct);
        return risks.OrderByDescending(r => r.Level == "breached").ThenByDescending(r => r.Risk ?? -1).Take(Math.Clamp(limit, 1, 500)).ToList();
    }

    // ------------------------------------------------------------------------------------------ workload
    public sealed class PersonLoad
    {
        public Guid AssigneeId { get; set; }
        public int Open { get; set; }
        public int Overdue { get; set; }
        public double? AvgAgeHours { get; set; }
        public int Completed30 { get; set; }
        public double? MedianHours30 { get; set; }
        public string? Name { get; set; }
        public Guid? UnitId { get; set; }
        public string? UnitName { get; set; }
    }

    public async Task<object> Workload(ScopeContext sc, Guid? processId, CancellationToken ct)
    {
        var scope = await Scope(sc, ct);
        var ps = new SqlParams("w");
        ps.Merge(scope.Args);
        var pf = processId is null ? "" : $" and t.process_id = {ps.Add(processId.Value)}";
        await using var c = await db.OpenAsync(ct);
        var people = (await c.QueryAsync<PersonLoad>(new CommandDefinition($"""
            select t.assignee_id,
                   count(*) filter (where t.status = 'open')::int as open,
                   count(*) filter (where t.status = 'open' and t.due_at < now())::int as overdue,
                   avg(extract(epoch from now() - t.created_at) / 3600.0) filter (where t.status = 'open')::float8 as avg_age_hours,
                   count(*) filter (where t.status = 'completed' and t.completed_at > now() - interval '30 days')::int as completed30,
                   (percentile_cont(0.5) within group (order by extract(epoch from t.completed_at - t.created_at) / 3600.0)
                       filter (where t.status = 'completed' and t.completed_at > now() - interval '30 days'))::float8 as median_hours30,
                   u.display_name as name, u.org_unit_id as unit_id, ou.name as unit_name
            from bpm.tasks t join bpm.instances i on i.id = t.instance_id
                 join iam.users u on u.id = t.assignee_id left join iam.org_units ou on ou.id = u.org_unit_id
            where t.assignee_id is not null and (t.status = 'open' or t.completed_at > now() - interval '30 days'){pf} and ({scope.Predicate})
            group by t.assignee_id, u.display_name, u.org_unit_id, ou.name
            order by 2 desc, 3 desc limit 500
            """, ps.ToDapper(), cancellationToken: ct))).ToList();
        var queues = (await c.QueryAsync<(string Kind, Guid Id, string? Name, int Open)>(new CommandDefinition($"""
            select 'group' as kind, g.id, g.name, count(*)::int as open
            from bpm.tasks t join bpm.instances i on i.id = t.instance_id cross join lateral unnest(t.candidate_groups) cg(gid) join iam.groups g on g.id = cg.gid
            where t.status = 'open' and t.assignee_id is null{pf} and ({scope.Predicate}) group by g.id, g.name
            union all
            select 'unit', ou.id, ou.name, count(*)::int
            from bpm.tasks t join bpm.instances i on i.id = t.instance_id cross join lateral unnest(t.candidate_units) cu(uid) join iam.org_units ou on ou.id = cu.uid
            where t.status = 'open' and t.assignee_id is null{pf} and ({scope.Predicate}) group by ou.id, ou.name
            order by 4 desc limit 100
            """, ps.ToDapper(), cancellationToken: ct))).ToList();
        var opens = people.Where(p => p.Open > 0).Select(p => (double)p.Open).ToList();
        var median = opens.Count == 0 ? 0 : Stats.Median(opens);
        var max = opens.Count == 0 ? 0 : opens.Max();
        var mean = opens.Count == 0 ? 0 : opens.Average();
        var cv = opens.Count < 2 || mean == 0 ? 0 : Math.Sqrt(opens.Sum(x => (x - mean) * (x - mean)) / (opens.Count - 1)) / mean;
        var units = people.Where(p => p.UnitId is not null).GroupBy(p => (p.UnitId, p.UnitName))
            .Select(g => new { unitId = g.Key.UnitId, name = g.Key.UnitName, open = g.Sum(x => x.Open), overdue = g.Sum(x => x.Overdue), people = g.Count(), completed30 = g.Sum(x => x.Completed30) })
            .OrderByDescending(u => u.open).ToList();
        return new
        {
            people, units, queues = queues.Select(q => new { q.Kind, q.Id, q.Name, q.Open }),
            balance = new
            {
                openTasks = people.Sum(p => p.Open), people = opens.Count, median, max, cv = Math.Round(cv, 3),
                imbalanced = opens.Count >= 3 && max >= 10 && max >= 3 * Math.Max(1, median),
            },
        };
    }

    /// <summary>Ranked assignees for an open task: candidates of the task (or people who did this step before), by current
    /// load, speed at this step and experience — counted over what the person may see.</summary>
    public async Task<object> Suggestions(ScopeContext sc, Guid taskId, CancellationToken ct)
    {
        var scope = await Scope(sc, ct);
        var ps = new SqlParams("g");
        ps.Merge(scope.Args);
        var tid = ps.Add(taskId);
        await using var c = await db.OpenAsync(ct);
        var task = await c.QueryFirstOrDefaultAsync<(Guid Id, Guid ProcessId, string NodeId, string Name, Guid[] CandidateUsers, Guid[] CandidateGroups, Guid[] CandidateUnits)?>(
            new CommandDefinition($"""
                select t.id, t.process_id, t.node_id, t.name, t.candidate_users, t.candidate_groups, t.candidate_units
                from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.id = {tid} and ({scope.Predicate})
                """, ps.ToDapper(), cancellationToken: ct)) ?? throw ApiException.NotFound("کار پیدا نشد.");
        var explicitIds = (await c.QueryAsync<Guid>(new CommandDefinition("""
            with recursive g(id) as (select unnest(@groups::uuid[]) union select gg.child_id from iam.group_groups gg join g on gg.parent_id = g.id)
            select u.id from iam.users u where u.deleted_at is null and u.status = 'active'
              and (u.id = any(@users) or u.org_unit_id = any(@units)
                   or u.id in (select gm.user_id from iam.group_members gm where gm.group_id in (select id from g) and (gm.expires_at is null or gm.expires_at > now())))
            limit 300
            """, new { users = task.CandidateUsers, groups = task.CandidateGroups, units = task.CandidateUnits }, cancellationToken: ct))).ToHashSet();
        var p2 = new SqlParams("h");
        p2.Merge(scope.Args);
        var proc = p2.Add(task.ProcessId);
        var node = p2.Add(task.NodeId);
        var stats = (await c.QueryAsync<(Guid UserId, int Open, int Done, double? MedianHours)>(new CommandDefinition($"""
            select t.assignee_id as user_id,
                   count(*) filter (where t.status = 'open')::int as open,
                   count(*) filter (where t.status = 'completed' and t.process_id = {proc} and t.node_id = {node} and t.completed_at > now() - interval '180 days')::int as done,
                   (percentile_cont(0.5) within group (order by extract(epoch from t.completed_at - t.created_at) / 3600.0)
                       filter (where t.status = 'completed' and t.process_id = {proc} and t.node_id = {node} and t.completed_at > now() - interval '180 days'))::float8 as median_hours
            from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where t.assignee_id is not null and ({scope.Predicate})
            group by t.assignee_id
            """, p2.ToDapper(), cancellationToken: ct))).ToDictionary(x => x.UserId);
        var pool = explicitIds.Count > 0 ? explicitIds : stats.Where(s => s.Value.Done > 0).Select(s => s.Key).ToHashSet();
        if (pool.Count == 0) return new { taskId, step = task.Name, basis = "none", suggestions = Array.Empty<object>() };
        var names = (await c.QueryAsync<(Guid Id, string Name, bool Active)>(new CommandDefinition(
            "select id, display_name, status = 'active' and deleted_at is null from iam.users where id = any(@ids)", new { ids = pool.ToArray() }, cancellationToken: ct)))
            .Where(x => x.Active).ToDictionary(x => x.Id, x => x.Name);
        var rows = names.Keys.Select(id => (Id: id, Open: stats.TryGetValue(id, out var s) ? s.Open : 0, Done: stats.TryGetValue(id, out var s2) ? s2.Done : 0,
            Median: stats.TryGetValue(id, out var s3) ? s3.MedianHours : null)).ToList();
        if (rows.Count == 0) return new { taskId, step = task.Name, basis = "none", suggestions = Array.Empty<object>() };
        var maxOpen = Math.Max(1, rows.Max(r => r.Open));
        var maxDone = Math.Max(1, rows.Max(r => r.Done));
        var fastest = rows.Where(r => r.Median is > 0).Select(r => r.Median!.Value).DefaultIfEmpty(0).Min();
        var minOpen = rows.Min(r => r.Open);
        var ranked = rows.Select(r =>
        {
            var speed = r.Median is > 0 && fastest > 0 ? fastest / r.Median.Value : 0.5;
            var score = 0.5 * (1 - (double)r.Open / maxOpen) + 0.35 * speed + 0.15 * r.Done / maxDone;
            var reasons = new List<string>();
            if (r.Open == minOpen) reasons.Add($"کمترین کار باز ({Periods.Fa(r.Open)})");
            else reasons.Add($"{Periods.Fa(r.Open)} کار باز");
            if (r.Median is > 0 && Math.Abs(r.Median.Value - fastest) < 1e-9) reasons.Add($"سریع‌ترین در این مرحله (میانهٔ {Fmt.Value(r.Median.Value, "hours", null)})");
            if (r.Done > 0 && r.Done == maxDone) reasons.Add($"بیشترین تجربه در این مرحله ({Periods.Fa(r.Done)} مورد)");
            return new { userId = r.Id, name = names[r.Id], open = r.Open, done = r.Done, medianHours = r.Median, score = Math.Round(score, 3), reasons };
        }).OrderByDescending(x => x.score).Take(5).ToList();
        return new { taskId, step = task.Name, basis = explicitIds.Count > 0 ? "candidates" : "history", suggestions = ranked };
    }

    // ------------------------------------------------------------------------------------------ anomalies
    /// <summary>Unusual days among the last <paramref name="days"/> (<see cref="AnomalyDetector"/>), by the business calendar —
    /// loaded unless the caller has it (<paramref name="calendar"/>): official holidays are no unusual days.</summary>
    public async Task<List<AnomalyPoint>> Anomalies(ScopeContext sc, Guid? processId, int days, CancellationToken ct, IEnumerable<string>? metrics = null,
        BusinessCalendar? calendar = null)
    {
        var today = Periods.Utc(Periods.LocalToday(sc.NowUtc));
        var from = today.AddDays(-(Math.Clamp(days, 1, 90) + 63));
        calendar ??= await BusinessCalendar.Load(settings, db, sc.NowUtc, ct);
        var list = new List<AnomalyPoint>();
        foreach (var m in metrics ?? ["cases", "completed", "tasks", "tasksCompleted", "overdue"])
        {
            var series = await Series(sc, m, "day", processId, from, today, ct);
            list.AddRange(AnomalyDetector.Scan(m, series.Select(p => (p.Start, p.Value)).ToList(), Math.Clamp(days, 1, 90), calendar));
        }
        return list.OrderByDescending(a => Math.Abs(a.Z)).ToList();
    }

    public static object Describe(AnomalyPoint a) => new
    {
        a.Metric, metricLabel = Metrics.GetValueOrDefault(a.Metric, a.Metric), a.Day, dayLabel = Jalali.Format(a.Day, persianDigits: true), a.Value, a.Baseline, a.Z, a.Direction, a.Severity,
        text = $"{Metrics.GetValueOrDefault(a.Metric, a.Metric)} در {Jalali.Format(a.Day, persianDigits: true)}: {Fmt.Number(a.Value, 0)} در برابر میانهٔ {Fmt.Number(a.Baseline, 1)} روزهای مشابه ({(a.Direction == "up" ? "افزایش" : "کاهش")} غیرعادی)",
    };

    public static string Hours(double h) => Fmt.Value(h, "hours", null);
    public static string Invariant(double v) => v.ToString(CultureInfo.InvariantCulture);
    public static string Fa(string s) => PersianText.ToPersianDigits(s);
}
