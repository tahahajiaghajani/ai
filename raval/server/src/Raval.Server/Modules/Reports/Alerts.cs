using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Reports;

public class AlertRow
{
    public Guid Id { get; set; }
    public Guid ReportId { get; set; }
    public string? Title { get; set; }
    public JsonObject Condition { get; set; } = new();
    public JsonArray Recipients { get; set; } = [];
    public int EveryMinutes { get; set; }
    public int CooldownMinutes { get; set; }
    public bool Enabled { get; set; }
    public DateTime? NextCheckAt { get; set; }
    public DateTime? LastCheckedAt { get; set; }
    public string? LastStatus { get; set; }
    public string? LastError { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A data alert as entered.</summary>
/// <param name="Measure">the report's measure column (m0 …)</param>
/// <param name="Op">gt, gte, lt, lte (the value against <paramref name="Value"/>) or rise, fall (its change against the previous
/// period, at least <paramref name="Value"/>)</param>
/// <param name="Value">in the measure's own unit (a percentage as its ratio: 0.95); for rise and fall the change as a ratio
/// (0.3 = ۳۰٪)</param>
/// <param name="On">total (the measure's total: the value of a report without groupings) or any (each row of the result)</param>
/// <param name="Recipients">users, groups and units; none = the person themself</param>
public sealed record AlertInput(string? Title, string? Measure, string? Op, double? Value, string? On, JsonNode? Recipients,
    int? EveryMinutes, int? CooldownMinutes, bool? Enabled);

/// <summary>The total, or one row, an alert holds for: its label (null for the total), its value, the previous period's and the
/// change (a ratio).</summary>
public sealed record AlertMatch(string? Label, double Value, double? Previous, double? Change);

/// <summary>An alert on one result: whether it holds, what it holds for, the measure's total (kept as what the person last saw)
/// and what keeps it from being checked. <paramref name="Blank"/>: the measure had no value to weigh (an average of no records:
/// the total, or every row, without one), so nothing could hold.</summary>
public sealed record AlertOutcome(bool Holds, IReadOnlyList<AlertMatch> Matches, double? Value, string? Problem = null, bool Blank = false);

/// <summary>
/// The rule of a data alert (pure: shared by the store, the check and the tests): a measure of a saved report crossing a value
/// (above or below) or changing by at least a share against the previous period (up or down) — on its total, or on any row of
/// a report grouped by categories. Values are the report's own, computed by the database; the texts say them with the
/// measure's unit.
/// </summary>
public static partial class AlertRule
{
    public static readonly string[] Ops = ["gt", "gte", "lt", "lte", "rise", "fall"];
    /// <summary>How often an alert may be checked, in minutes: every quarter hour (the reports tick), hour, four hours or day.</summary>
    public static readonly int[] Frequencies = [15, 60, 240, 1440];
    public const int MinCooldown = 15;
    public const int MaxCooldown = 30 * 1440;
    /// <summary>The alerts one person keeps on one report, on or off: a person's alerts take only their own room.</summary>
    public const int MaxPerPerson = 20;
    /// <summary>The alerts on (checked) of one person, on every report together: what one person's alerts may cost the reports lane.</summary>
    public const int MaxOnPerPerson = 100;
    /// <summary>The alerts on (checked) of one report, everyone's together: what one report's alerts may cost the reports lane.</summary>
    public const int MaxOnPerReport = 1000;
    /// <summary>The largest change an alert waits for (ten thousand percent).</summary>
    public const double MaxChange = 100;
    private const int Listed = 5;

    [GeneratedRegex("^m[0-7]$")] private static partial Regex MeasureKey();

    public static bool IsChange(string? op) => op is "rise" or "fall";

    private static double? Num(JsonNode? n) => ReportEngine.Num(n) is decimal d ? (double)d : null;

    /// <summary>The measure column's index in the spec (m2 → 2), or -1.</summary>
    public static int Index(JsonObject condition) =>
        condition.Str("measure") is { } key && MeasureKey().IsMatch(key) ? int.Parse(key.AsSpan(1), CultureInfo.InvariantCulture) : -1;

    /// <summary>What keeps a condition from being checked on a spec, with the input field it is about (null when it can be): its
    /// measure not in the report, a change on a report without a time range, «each row» of a report without categories.</summary>
    public static (string Field, string Message)? Problem(QuerySpec spec, JsonObject condition, DateTime nowUtc)
    {
        var i = Index(condition);
        if (i < 0 || i >= spec.Measures.Count) return ("measure", "سنجهٔ این هشدار در گزارش نیست.");
        if (IsChange(condition.Str("op")) && Periods.Resolve(spec.TimeRange, nowUtc) is null)
            return ("op", "برای هشدار تغییر، گزارش باید بازهٔ زمانی داشته باشد (مثلاً «این ماه»).");
        if (condition.Str("on") == "any" && (spec.Dimensions.Count == 0 || spec.Dimensions.Any(d => Buckets.IsContinuous(d.Bucket))))
            return ("on", "هشدار «هر ردیف» برای گزارشی است که بر اساس دسته‌ها (نه زمان) گروه‌بندی شده است.");
        return null;
    }

    /// <summary>The condition, frequency and cooldown of an input for a report (400 with each field's problem otherwise).</summary>
    public static (JsonObject Condition, int Every, int Cooldown) Check(QuerySpec spec, AlertInput input, DateTime nowUtc)
    {
        var errors = new Dictionary<string, string[]>();
        var op = input.Op ?? "";
        if (!Ops.Contains(op)) errors["op"] = ["شرط هشدار را انتخاب کنید."];
        double? value = input.Value is { } v && double.IsFinite(v) ? v : null;
        if (value is null) errors["value"] = ["مقدار شرط را وارد کنید."];
        else if (IsChange(op) && value is <= 0 or > MaxChange) errors["value"] = ["درصد تغییر باید بیشتر از صفر باشد."];
        var on = input.On ?? "total";
        if (on is not ("total" or "any")) errors["on"] = ["هشدار روی جمع کل یا روی هر ردیف گزارش است."];
        var every = input.EveryMinutes ?? 60;
        if (!Frequencies.Contains(every)) errors["everyMinutes"] = ["بررسی هر ۱۵ دقیقه، هر ساعت، هر ۴ ساعت یا روزی یک بار است."];
        var cooldown = input.CooldownMinutes ?? 1440;
        if (cooldown is < MinCooldown or > MaxCooldown) errors["cooldownMinutes"] = ["فاصلهٔ دو هشدار به یک نفر باید بین ۱۵ دقیقه و ۳۰ روز باشد."];
        var condition = new JsonObject { ["measure"] = input.Measure ?? "m0", ["op"] = op, ["value"] = value, ["on"] = on };
        if (!errors.ContainsKey("op") && !errors.ContainsKey("on") && Problem(spec, condition, nowUtc) is { } problem) errors[problem.Field] = [problem.Message];
        if (errors.Count > 0) throw ApiException.Validation(errors, "هشدار درست تعریف نشده است.");
        return (condition, every, cooldown);
    }

    /// <summary>The spec an alert runs: the report's, compared with the previous period for a change (unless the report compares
    /// with the previous year).</summary>
    public static QuerySpec SpecFor(QuerySpec spec, JsonObject condition)
    {
        if (!IsChange(condition.Str("op")) || spec.Compare is not null) return spec;
        var s = spec.Clone();
        s.Compare = "previous_period";
        return s;
    }

    public static bool Holds(string? op, double threshold, double? x) => x is { } v && op switch
    {
        "gt" => v > threshold,
        "gte" => v >= threshold,
        "lt" => v < threshold,
        "lte" => v <= threshold,
        "rise" => v >= threshold,
        "fall" => v <= -threshold,
        _ => false,
    };

    /// <summary>The alert on a result as one person sees it: the measure's total (or the one row of a report without
    /// groupings), or each row but «سایر» with its groups' labels — and the groups the compared period had and this one has not
    /// (<see cref="QueryResult.Gone"/>); a change is the result's own against its comparison period. A count or a sum of no
    /// records is 0 (the database's sum of nothing is no number), so falling to nothing is a fall of 100%; an average, a
    /// minimum or a maximum of nothing is no number, and nothing holds for it.</summary>
    public static AlertOutcome Evaluate(JsonObject condition, QueryResult result)
    {
        var key = condition.Str("measure") ?? "";
        var op = condition.Str("op");
        var m = result.Measures.FirstOrDefault(c => c.Key == key);
        if (m is null) return new(false, [], null, "سنجهٔ این هشدار در نتیجهٔ گزارش نیست.");
        if (m.Type == "date") return new(false, [], null, "سنجهٔ تاریخ برای هشدار مناسب نیست.");
        if (Num(condition["value"]) is not { } threshold) return new(false, [], null, "مقدار شرط هشدار درست نیست.");
        var nothing = Num(ReportEngine.Nothing(m));
        double? Value(JsonObject? row) => row is null ? null : Num(row[key]) ?? nothing;
        var weighed = false;
        AlertMatch? Match(JsonObject? row, string? label)
        {
            if (Value(row) is not { } v) return null;
            weighed = true;
            var previous = Num(row![key + "Prev"]);
            var change = Num(row[key + "Change"]);
            // a sum of no records against one of some: the engine has no change of a value it read as none
            if (change is null && Num(row[key]) is null && previous is { } b && b != 0) change = Math.Round((v - b) / Math.Abs(b), 4);
            return Holds(op, threshold, IsChange(op) ? change : v) ? new AlertMatch(label, v, previous, change) : null;
        }
        var total = result.Totals ?? (result.Dimensions.Any() ? null : result.Rows.FirstOrDefault());
        if (condition.Str("on") == "any")
        {
            var dims = result.Dimensions.ToList();
            var matches = result.Rows.Where(r => r["isOther"] is null).Concat(result.Gone)
                .Select(r => Match(r, string.Join(" · ", dims.Select(d => (r[d.Key + "Label"] ?? r[d.Key])?.ToString() ?? ReportEngine.Empty))))
                .OfType<AlertMatch>().ToList();
            return new(matches.Count > 0, matches, Value(total), Blank: !weighed);
        }
        var hit = Match(total, null);
        return new(hit is not null, hit is null ? [] : [hit], Value(total), Blank: !weighed);
    }

    /// <summary>The condition as people read it: «تعداد درخواست بیشتر از ۲۰», «مجموع مبلغ دست‌کم ۳۰٪ کاهش نسبت به دورهٔ قبل».</summary>
    public static string Describe(JsonObject condition, ResultColumn? measure, string? compare = null)
    {
        var label = measure?.Label ?? "سنجه";
        var v = Num(condition["value"]) ?? 0;
        var value = Fmt.Value(v, measure?.Format, measure?.Unit);
        var against = compare == "previous_year" ? "سال قبل" : "دورهٔ قبل";
        var text = condition.Str("op") switch
        {
            "gt" => $"{label} بیشتر از {value}",
            "gte" => $"{label} {value} یا بیشتر",
            "lt" => $"{label} کمتر از {value}",
            "lte" => $"{label} {value} یا کمتر",
            "rise" => $"{label} دست‌کم {Fmt.Percent(v)} افزایش نسبت به {against}",
            "fall" => $"{label} دست‌کم {Fmt.Percent(v)} کاهش نسبت به {against}",
            _ => label,
        };
        return condition.Str("on") == "any" ? $"{text} (در هر ردیف)" : text;
    }

    /// <summary>What an alert tells: the value (and its change) of the total or of the first rows it holds for, and the period.</summary>
    public static string Message(JsonObject condition, QueryResult result, AlertOutcome outcome)
    {
        var m = result.Measures.First(c => c.Key == condition.Str("measure"));
        string One(AlertMatch x) =>
            Fmt.Value(x.Value, m.Format, m.Unit) + (IsChange(condition.Str("op")) && x.Change is { } c ? $" ({Fmt.Change(c)})" : "");
        var compare = IsChange(condition.Str("op")) && result.ComparePeriod?.Label is { } cp ? $" در مقایسه با {cp}" : "";
        var period = result.Period?.Label is { } p ? $" · {p}" : "";
        if (condition.Str("on") != "any") return $"{m.Label}: {One(outcome.Matches[0])}{compare}{period}";
        var shown = string.Join("، ", outcome.Matches.Take(Listed).Select(x => $"{x.Label}: {One(x)}"));
        var more = outcome.Matches.Count > Listed ? $" و {Periods.Fa(outcome.Matches.Count - Listed)} ردیف دیگر" : "";
        return $"{m.Label} — {shown}{more}{compare}{period}";
    }

    /// <summary>What an alert tells someone who may not take the report's data off the screen (no «خروجی و چاپ» on the report or
    /// its data): that its condition holds — neither its numbers nor the rows it holds for; they read those in the report.</summary>
    public static string Plain(JsonObject condition, ResultColumn? measure, string? compare = null) =>
        $"شرط «{Describe(condition, measure, compare)}» برقرار شد؛ {(condition.Str("on") == "any" ? "عددها" : "عدد")} را در گزارش ببینید.";

    /// <summary>How often it is checked, as people read it.</summary>
    public static string Every(int minutes) => minutes switch
    {
        15 => "هر ۱۵ دقیقه",
        60 => "هر ساعت",
        1440 => "روزی یک بار",
        _ => $"هر {Periods.Fa(minutes / 60)} ساعت",
    };
}

/// <summary>
/// Data alerts of saved reports. Whoever may open a report may set one for themself; one sent to others (people, groups, units)
/// needs «مدیریت گزارش» on the report, as its schedules do. An alert is changed by its creator or by whoever manages the report;
/// the others who open the report do not see it. A check runs the report as each recipient (<see cref="AlertCheckJob"/>), so
/// nobody is told a number they could not see. Nobody's alerts take another's room (<see cref="Room"/>). Changes are audited
/// and refused in an archived workspace.
/// </summary>
public sealed class AlertStore(Db db, ReportStore reports, ReportEngine engine, AuditService audit, JobQueue queue)
{
    private const string Cols = "a.id, a.report_id, a.title, a.condition, a.recipients, a.every_minutes, a.cooldown_minutes, a.enabled, a.next_check_at, " +
        "a.last_checked_at, a.last_status, a.last_error, a.created_by, a.created_at, a.updated_at";

    public Task<AlertRow?> Alert(Guid id, CancellationToken ct) =>
        db.One<AlertRow>($"select {Cols} from rpt.alerts a where a.id = @id", new { id }, ct);

    /// <summary>The alerts of a report the person may see: all of them for whoever manages it, else their own; with what the last
    /// check found for the person.</summary>
    public async Task<List<object>> List(UserContext who, Guid reportId, CancellationToken ct)
    {
        var (_, p) = await reports.ReportFor(who, reportId, Perm.ViewReports, ct);
        var manage = p.Has(Perm.ManageReports);
        var me = who.Require().Id;
        var rows = await db.Query<AlertListRow>($"""
            select {Cols}, u.display_name as created_by_name, s.firing, s.last_value, s.last_fired_at
            from rpt.alerts a left join iam.users u on u.id = a.created_by left join rpt.alert_states s on s.alert_id = a.id and s.user_id = @me
            where a.report_id = @reportId and (@manage or a.created_by = @me)
            order by a.created_at, a.id
            """, new { reportId, me, manage }, ct);
        return rows.Select(a => (object)new
        {
            a.Id, a.ReportId, a.Title, a.Condition, a.Recipients, a.EveryMinutes, a.CooldownMinutes, a.Enabled, a.NextCheckAt, a.LastCheckedAt,
            a.LastStatus, a.LastError, a.CreatedBy, a.CreatedByName, mine = a.CreatedBy == me, every = AlertRule.Every(a.EveryMinutes),
            a.Firing, a.LastValue, a.LastFiredAt,
        }).ToList();
    }

    private sealed class AlertListRow : AlertRow
    {
        public string? CreatedByName { get; set; }
        public bool? Firing { get; set; }
        public double? LastValue { get; set; }
        public DateTime? LastFiredAt { get; set; }
    }

    /// <summary>An alert the person may change: its creator's or one on a report they manage (404 otherwise).</summary>
    public async Task<(AlertRow Alert, ReportRow Report, Perm Perm)> For(UserContext who, Guid id, CancellationToken ct)
    {
        var a = await Alert(id, ct) ?? throw ApiException.NotFound("هشدار پیدا نشد.");
        var (r, p) = await reports.ReportFor(who, a.ReportId, Perm.ViewReports, ct);
        if (a.CreatedBy != who.Require().Id && !p.Has(Perm.ManageReports)) throw ApiException.NotFound("هشدار پیدا نشد.");
        return (a, r, p);
    }

    private static string? Title(string? t)
    {
        var title = PersianText.Clean(t);
        if (title.Length > 200) throw ApiException.Validation(new Dictionary<string, string[]> { ["title"] = ["عنوان حداکثر ۲۰۰ نویسه است."] });
        return title.Length == 0 ? null : title;
    }

    /// <summary>The input checked for the report (as its person sees its data: a measure of dates is no number to watch).</summary>
    private async Task<(JsonObject Condition, int Every, int Cooldown)> Check(UserContext who, ReportRow r, AlertInput input, CancellationToken ct)
    {
        var spec = r.Query;
        var (condition, every, cooldown) = AlertRule.Check(spec, input, DateTime.UtcNow);
        var (ds, _) = await engine.Resolve(engine.Context(who), spec.Dataset, ct);
        var m = spec.Measures[AlertRule.Index(condition)];
        if (m.Agg is not ("count" or "count_distinct") && ds.Field(m.Field)?.IsTime == true)
            throw ApiException.Validation(new Dictionary<string, string[]> { ["measure"] = ["سنجهٔ تاریخ برای هشدار مناسب نیست."] }, "هشدار درست تعریف نشده است.");
        return (condition, every, cooldown);
    }

    /// <summary>
    /// Who an alert goes to: the person themself when nobody is named; anyone else needs «مدیریت گزارش» on the report — except
    /// whom an alert being changed already goes to (<paramref name="stored"/>, perhaps added by a manager): whoever may not name
    /// others keeps them, as they were named, or leaves them out, but adds nobody. (A change that names nobody at all keeps
    /// whom the alert goes to: <see cref="Update"/>.)
    /// </summary>
    private static JsonArray Recipients(UserContext who, ReportRow r, Perm p, JsonNode? input, JsonArray? stored = null)
    {
        var me = who.Require();
        var list = ReportRecipients.Check(input);
        if (list.Count == 0) list.Add(new JsonObject { ["type"] = "user", ["id"] = me.Id.ToString(), ["name"] = me.DisplayName });
        if (p.Has(Perm.ManageReports)) return list;
        static string Key(JsonObject x) => $"{x.Str("type")}:{x.Str("id")}";
        var kept = new Dictionary<string, JsonObject>();
        foreach (var x in (stored ?? []).OfType<JsonObject>()) kept.TryAdd(Key(x), x);
        var mine = new JsonArray();
        foreach (var x in list.OfType<JsonObject>())
        {
            if (x.Str("type") == "user" && x.Str("id") == me.Id.ToString()) mine.Add(x.DeepClone());
            else if (kept.TryGetValue(Key(x), out var was)) mine.Add(was.DeepClone());
            else throw AccessService.Refusal(r.SecurableId, "برای فرستادن هشدار به دیگران دسترسی «مدیریت گزارش» لازم است؛ هشدار برای خودتان بدون آن هم ممکن است.");
        }
        return mine;
    }

    /// <summary>
    /// Room for an alert, inside the transaction that sets it or turns it on, so that nobody's alerts take another's: a person
    /// keeps at most <see cref="AlertRule.MaxPerPerson"/> alerts on a report, on or off (counted when one is set). An alert on is
    /// checked, so it also counts against what one person may have checked on every report together
    /// (<see cref="AlertRule.MaxOnPerPerson"/>, as its creator's, whoever turns it on) and one report, everyone's together
    /// (<see cref="AlertRule.MaxOnPerReport"/>); one that is off takes no room in those. The report's lock and then the
    /// creator's keep two saves at once from both taking the last place. Each refusal names the limit it hit.
    /// </summary>
    /// <param name="creator">whose the alert is (null: someone who has left)</param>
    /// <param name="set">a new alert, which takes a place among its creator's on the report</param>
    /// <param name="on">it is checked once saved</param>
    private static async Task Room(NpgsqlConnection c, NpgsqlTransaction tx, UserContext who, Guid reportId, Guid? creator, bool set, bool on, CancellationToken ct)
    {
        Task Lock(string key) => c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@key, 0))", new { key }, ct));
        await Lock($"rpt.alerts.report:{reportId}");
        if (creator is { } person) await Lock($"rpt.alerts.person:{person}");
        if (set && creator is { } mine)
        {
            var kept = await c.ExecuteScalarAsync<int>(tx.Cmd(
                "select count(*)::int from rpt.alerts where report_id = @reportId and created_by = @mine", new { reportId, mine }, ct));
            if (kept >= AlertRule.MaxPerPerson)
                throw ApiException.Conflict($"هر نفر روی هر گزارش حداکثر {Periods.Fa(AlertRule.MaxPerPerson)} هشدار (فعال یا خاموش) دارد؛ " +
                    "یکی از هشدارهای خود را حذف کنید.", "too_many_alerts");
        }
        if (!on) return;
        var onReport = await c.ExecuteScalarAsync<int>(tx.Cmd(
            "select count(*)::int from rpt.alerts where report_id = @reportId and enabled", new { reportId }, ct));
        if (onReport >= AlertRule.MaxOnPerReport)
            throw ApiException.Conflict($"هر گزارش حداکثر {Periods.Fa(AlertRule.MaxOnPerReport)} هشدار فعال دارد و این گزارش به این حد رسیده است؛ " +
                "هشدار را خاموش ذخیره کنید یا مدیر گزارش هشدارهای بی‌استفاده را حذف کند.", "report_alerts_full");
        if (creator is not { } owner) return;
        var onOwner = await c.ExecuteScalarAsync<int>(tx.Cmd(
            "select count(*)::int from rpt.alerts where created_by = @owner and enabled", new { owner }, ct));
        if (onOwner >= AlertRule.MaxOnPerPerson)
            throw ApiException.Conflict(owner == who.Id
                ? $"هر نفر روی همهٔ گزارش‌ها روی‌هم حداکثر {Periods.Fa(AlertRule.MaxOnPerPerson)} هشدار فعال دارد؛ یکی از هشدارهای فعال خود را خاموش یا حذف کنید."
                : $"سازندهٔ این هشدار {Periods.Fa(AlertRule.MaxOnPerPerson)} هشدار فعال دارد، حداکثر هر نفر روی همهٔ گزارش‌ها؛ این هشدار را خاموش ذخیره کنید.",
                "too_many_enabled_alerts");
    }

    public async Task<Guid> Create(UserContext who, Guid reportId, AlertInput input, CancellationToken ct)
    {
        var (r, p) = await reports.ReportFor(who, reportId, Perm.ViewReports, ct);
        var (condition, every, cooldown) = await Check(who, r, input, ct);
        var recipients = Recipients(who, r, p, input.Recipients);
        var title = Title(input.Title);
        var enabled = input.Enabled ?? true;
        var id = Uuid7.New();
        // the first check right away: a value already past the line is told now
        var next = enabled ? DateTime.UtcNow : (DateTime?)null;
        await db.Tx(async (c, tx) =>
        {
            if (r.WorkspaceId is { } ws) await WorkspaceGuard.RequireWritable(tx, ws, ct);
            await Room(c, tx, who, reportId, who.Require().Id, set: true, on: enabled, ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into rpt.alerts (id, report_id, title, condition, recipients, every_minutes, cooldown_minutes, enabled, next_check_at, created_by)
                values (@id, @reportId, @title, @condition, @recipients, @every, @cooldown, @enabled, @next, @by)
                """, new { id, reportId, title, condition = new Jsonb(condition), recipients = new Jsonb(recipients), every, cooldown, enabled, next, by = who.Id }, ct));
            if (next is { } at) await Enqueue(id, at, tx, ct);
            await audit.Write(who, "report.alert_created", "report", reportId.ToString(),
                new { alert = id, title, condition, recipients = recipients.Count, every, cooldown, enabled }, r.WorkspaceId, tx, ct);
        }, ct);
        return id;
    }

    public async Task Update(UserContext who, Guid id, AlertInput input, CancellationToken ct)
    {
        var (a, r, p) = await For(who, id, ct);
        var (condition, every, cooldown) = await Check(who, r, input, ct);
        // naming nobody (the page of someone who may not name others shows no recipients) keeps whom it goes to
        var recipients = input.Recipients is null ? a.Recipients : Recipients(who, r, p, input.Recipients, a.Recipients);
        var title = Title(input.Title);
        var enabled = input.Enabled ?? true;
        var next = enabled ? DateTime.UtcNow : (DateTime?)null;
        await db.Tx(async (c, tx) =>
        {
            if (r.WorkspaceId is { } ws) await WorkspaceGuard.RequireWritable(tx, ws, ct);
            // turned on, it is checked again: room as for a new one (one that stays on keeps its own)
            if (enabled && !a.Enabled) await Room(c, tx, who, r.Id, a.CreatedBy, set: false, on: true, ct);
            await c.ExecuteAsync(tx.Cmd("""
                update rpt.alerts set title = @title, condition = @condition, recipients = @recipients, every_minutes = @every, cooldown_minutes = @cooldown,
                  enabled = @enabled, next_check_at = @next, updated_at = now()
                where id = @id
                """, new { id, title, condition = new Jsonb(condition), recipients = new Jsonb(recipients), every, cooldown, enabled, next }, ct));
            // another condition is another alert: who was told under the old one is told under it as soon as it holds
            if (!JsonNode.DeepEquals(condition, a.Condition))
                await c.ExecuteAsync(tx.Cmd("delete from rpt.alert_states where alert_id = @id", new { id }, ct));
            if (next is { } at) await Enqueue(id, at, tx, ct);
            await audit.Write(who, "report.alert_updated", "report", r.Id.ToString(),
                new { alert = id, title, condition, recipients = recipients.Count, every, cooldown, enabled }, r.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task Delete(UserContext who, Guid id, CancellationToken ct)
    {
        var (a, r, _) = await For(who, id, ct);
        await db.Tx(async (c, tx) =>
        {
            if (r.WorkspaceId is { } ws) await WorkspaceGuard.RequireWritable(tx, ws, ct);
            await c.ExecuteAsync(tx.Cmd("delete from rpt.alerts where id = @id", new { id }, ct));
            await audit.Write(who, "report.alert_deleted", "report", r.Id.ToString(), new { alert = id, a.Title, a.Condition }, r.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>A check now, outside the alert's own times (which stay as they are).</summary>
    public async Task CheckNow(UserContext who, Guid id, CancellationToken ct)
    {
        var (a, r, _) = await For(who, id, ct);
        if (!a.Enabled) throw ApiException.BadRequest("این هشدار غیرفعال است؛ برای بررسی، آن را فعال کنید.", "alert_disabled");
        await Enqueue(id, null, null, ct, who.User?.Id);
        await audit.Write(who, "report.alert_checked", "report", r.Id.ToString(), new { alert = id }, r.WorkspaceId, ct: ct);
    }

    /// <param name="dueAt">the alert's next check (its <c>next_check_at</c>); null for a check now</param>
    /// <param name="person">who asked for a check now: it is let in only while the queue has room for it (429 queue_full);
    /// an alert's own checks are not</param>
    public Task Enqueue(Guid alertId, DateTime? dueAt, NpgsqlTransaction? tx, CancellationToken ct, Guid? person = null) =>
        queue.Enqueue(Lanes.Reports, AlertCheckJob.KindName, new { alertId, dueAt },
            new EnqueueOptions(RunAt: dueAt, OwnerId: person, MaxAttempts: 3, Admit: person is not null,
                DedupeKey: $"rpt-alert:{alertId}:{(dueAt is { } d ? d.Ticks.ToString(CultureInfo.InvariantCulture) : "now")}"), tx, ct);

    /// <summary>
    /// A report's alerts after its spec changed (inside the report's update): each follows its measure to the column that
    /// measure has now (<see cref="Visuals.Moves"/>); one whose measure went, or that the new spec cannot check (a change
    /// without a time range, «each row» of a trend), is turned off with the reason.
    /// </summary>
    public static async Task Realign(NpgsqlConnection c, NpgsqlTransaction tx, Guid reportId, QuerySpec from, QuerySpec to, CancellationToken ct)
    {
        var moves = Visuals.Moves(from, to);
        var rows = await c.QueryAsync<(Guid Id, string Condition)>(tx.Cmd(
            "select id, condition::text from rpt.alerts where report_id = @reportId order by id for update", new { reportId }, ct));
        foreach (var (id, text) in rows)
        {
            if (JsonNode.Parse(text) is not JsonObject condition) continue;
            var key = condition.Str("measure");
            string? problem;
            if (key is null || !moves.TryGetValue(key, out var moved)) problem = "سنجهٔ این هشدار از گزارش برداشته شد.";
            else
            {
                condition["measure"] = moved;
                problem = AlertRule.Problem(to, condition, DateTime.UtcNow)?.Message;
                if (problem is null && moved == key) continue;
            }
            await c.ExecuteAsync(tx.Cmd("""
                update rpt.alerts set condition = @condition, updated_at = now(),
                  enabled = enabled and @ok, next_check_at = case when @ok then next_check_at end,
                  last_status = case when @ok then last_status else 'skipped' end, last_error = case when @ok then last_error else @problem end
                where id = @id
                """, new { id, condition = new Jsonb(condition), ok = problem is null, problem }, ct));
        }
    }
}

/// <summary>
/// Checks one data alert (lane reports): the report runs as each recipient — their own row security and masks — and whoever it
/// holds for is told by a «report.alert» notification (by email or SMS too, as their preferences say) unless they were told
/// within the alert's cooldown; someone who may not open the report is not checked at all. The notification says the numbers
/// only to whoever may take the report's data off the screen («خروجی و چاپ» on the report and its data, as its Excel file);
/// the others are told that the condition holds (<see cref="AlertRule.Plain"/>). Every alert sent is audited, as the
/// recipient's. A scheduled check queues the next; nothing is checked in an archived workspace.
/// </summary>
public sealed class AlertCheckJob(Db db, ReportStore reports, AlertStore alerts, ReportEngine engine, AccessService access, Notifier notifier,
    AuditService audit, ILogger<AlertCheckJob> log) : IJobHandler
{
    public const string KindName = "reports.alert.check";
    public const string NotificationKind = "report.alert";
    public string Kind => KindName;
    public string Lane => Lanes.Reports;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var id = job.Get<Guid>("alertId");
        var dueAt = job.Get<DateTime?>("dueAt");
        var a = await alerts.Alert(id, ct);
        if (a is null) return JobOutcome.Done(new JsonObject { ["skipped"] = "deleted" });
        var scheduled = dueAt is not null;
        if (!a.Enabled) return JobOutcome.Done(new JsonObject { ["skipped"] = "disabled" });
        if (scheduled && (a.NextCheckAt is null || Math.Abs((a.NextCheckAt.Value - dueAt!.Value).TotalSeconds) > 60))
            return JobOutcome.Done(new JsonObject { ["skipped"] = "stale" });

        var report = await reports.Report(a.ReportId, ct);
        if (report is null) return await Finish(a, "skipped", "گزارش حذف شده است.", scheduled, ct);
        if (report.WorkspaceId is { } ws && await WorkspaceGuard.ArchivedName(db, ws, ct) is { } archived)
            return await Finish(a, "skipped", $"فضای کاری «{archived}» بایگانی شده است؛ تا بازگردانی آن، هشدار بررسی نمی‌شود.", scheduled, ct);
        if (AlertRule.Problem(report.Query, a.Condition, DateTime.UtcNow) is { } problem) return await Finish(a, "failed", problem.Message, scheduled, ct);
        var spec = AlertRule.SpecFor(report.Query, a.Condition);
        var title = a.Title ?? report.Title;

        var users = await ReportRecipients.Expand(db, a.Recipients, ct);
        int told = 0, holding = 0, refused = 0, failed = 0, plain = 0, blank = 0;
        string? lastProblem = null;
        var changed = false;
        foreach (var u in users)
        {
            var who = UserContext.For(new SessionUser(u.Id, u.Username, u.DisplayName, u.OrgUnitId, u.IsSystemAdmin, true, false, "alert"));
            try
            {
                var p = await access.Effective(who, report.SecurableId, ct);
                if (!p.Has(Perm.ViewReports) && !p.Has(Perm.ManageReports)) { refused++; continue; }
                var sc = engine.Context(who);
                // a notification leaves the screen (by email or SMS too): its numbers go only to whoever may take the report's data
                // away — «خروجی و چاپ» on the report and on its data, the rule of its Excel file and of a scheduled delivery; the
                // others are told that it holds, and read the numbers in the report
                var (_, scope) = await engine.Resolve(sc, spec.Dataset, ct);
                var numbers = ReportStore.MayExport(p, scope);
                var result = await engine.Run(sc, spec, ct, chart: "table");
                var outcome = AlertRule.Evaluate(a.Condition, result);
                if (outcome.Problem is not null) { failed++; lastProblem = outcome.Problem; continue; }
                if (outcome.Holds) holding++;
                if (outcome.Blank) blank++;
                if (!numbers) plain++;
                var sent = await db.Tx(async (c, tx) =>
                {
                    // the alert as it is now, kept until this recipient is told: one edited since the check read it (another
                    // condition is another alert, whose states the edit wiped), changed with its report, turned off or deleted
                    // is not this check's to tell — it stops, and the alert's next check tells
                    if (!await Unchanged(c, tx, a, ct)) return (bool?)null;
                    if (!await Claim(c, tx, a, u.Id, outcome, ct)) return false;
                    var m = result.Measures.First(x => x.Key == a.Condition.Str("measure"));
                    var link = $"/reports/{report.Id}";
                    await notifier.Add(tx, numbers
                        ? new NotificationInput(u.Id, NotificationKind, $"هشدار گزارش: {title}",
                            $"{AlertRule.Message(a.Condition, result, outcome)}. شرط: {AlertRule.Describe(a.Condition, m, spec.Compare)}", link,
                            new { reportId = report.Id, alertId = a.Id, measure = m.Key, value = outcome.Value, matches = outcome.Matches.Count, numbers })
                        // its data, too, are template variables of the email and the SMS: nothing of the numbers
                        : new NotificationInput(u.Id, NotificationKind, $"هشدار گزارش: {title}", AlertRule.Plain(a.Condition, m, spec.Compare), link,
                            new { reportId = report.Id, alertId = a.Id, measure = m.Key, numbers }), ct);
                    // the recipient was told the report's numbers (or that it holds): audited as theirs, like a delivered file
                    await audit.Write(who, "report.alert_sent", "report", report.Id.ToString(),
                        new { alert = a.Id, title, value = outcome.Value, matches = outcome.Matches.Count, numbers }, report.WorkspaceId, tx, ct);
                    return true;
                }, ct);
                if (sent is null)
                {
                    changed = true;
                    break;
                }
                if (sent == true) told++;
            }
            catch (ApiException e)
            {
                refused++;
                log.LogInformation("report alert {Alert} skipped for {User}: {Message}", a.Id, u.Id, e.Message);
            }
        }
        await notifier.Flush();

        var counts = new JsonObject
        {
            ["told"] = told, ["holding"] = holding, ["refused"] = refused, ["failed"] = failed, ["plain"] = plain, ["blank"] = blank,
        };
        // its outcome is not the alert's: Finish keeps nothing of it (and queues no next check the change did not)
        if (changed)
        {
            counts["skipped"] = "changed";
            return await Finish(a, "skipped", null, scheduled, ct, counts);
        }
        var notes = string.Join(" ", new[]
        {
            refused > 0 ? $"{Periods.Fa(refused)} گیرنده دسترسی دیدن این گزارش را نداشت." : null,
            plain > 0 ? $"{Periods.Fa(plain)} گیرنده دسترسی «خروجی و چاپ» ندارد و هشدار را بدون عدد می‌گیرد." : null,
            // an average (a minimum, a maximum) of no records: nothing to weigh, which is no «ok»
            blank > 0 ? $"سنجه برای {Periods.Fa(blank)} گیرنده در این دوره مقداری نداشت و شرط سنجیده نشد." : null,
        }.OfType<string>());
        var (status, error) = users.Count == 0 ? ("failed", "این هشدار گیرندهٔ فعالی ندارد.")
            : refused == users.Count ? ("failed", "هیچ گیرنده‌ای دسترسی دیدن این گزارش را نداشت.")
            : failed > 0 && told + holding == 0 ? ("failed", lastProblem)
            : (told > 0 ? "fired" : "ok", notes.Length > 0 ? notes : null);
        return await Finish(a, status, error, scheduled, ct, counts);
    }

    /// <summary>Whether the alert is still the one the check read (on, and not changed since: every change of an alert stamps
    /// updated_at); its row is kept so (<c>for share</c>) until the recipient's claim and notice are written — an edit waits
    /// for them, a check waits for an edit and then stops.</summary>
    private static async Task<bool> Unchanged(NpgsqlConnection c, NpgsqlTransaction tx, AlertRow a, CancellationToken ct)
    {
        // no row (deleted) reads as off
        var now = await c.QuerySingleOrDefaultAsync<(bool Enabled, DateTime UpdatedAt)>(tx.Cmd(
            "select enabled, updated_at from rpt.alerts where id = @id for share", new { id = a.Id }, ct));
        return now.Enabled && now.UpdatedAt == a.UpdatedAt;
    }

    /// <summary>Records one recipient's check; true when they are to be told now — it holds and they were not told within the
    /// cooldown. One statement: two checks at once tell them once.</summary>
    private static async Task<bool> Claim(NpgsqlConnection c, NpgsqlTransaction tx, AlertRow a, Guid userId, AlertOutcome outcome, CancellationToken ct) =>
        await c.ExecuteScalarAsync<bool?>(tx.Cmd("""
            insert into rpt.alert_states as s (alert_id, user_id, firing, last_value, last_checked_at, last_fired_at)
            values (@alert, @user, @firing, @value, now(), case when @firing then now() end)
            on conflict (alert_id, user_id) do update set firing = excluded.firing, last_value = excluded.last_value, last_checked_at = now(),
              last_fired_at = case when excluded.firing and (s.last_fired_at is null or s.last_fired_at <= now() - make_interval(mins => @cooldown))
                                   then now() else s.last_fired_at end
            returning s.firing and s.last_fired_at = now()
            """, new { alert = a.Id, user = userId, firing = outcome.Holds, value = outcome.Value, cooldown = a.CooldownMinutes }, ct)) == true;

    /// <summary>Keeps the check's outcome — only while the alert is the one it checked: one changed while it ran (edited, its
    /// measure moved or gone with the report's change, turned off) keeps what its change wrote (<see cref="AlertStore.Realign"/>
    /// turns one off with the reason), and its next check tells. A scheduled check queues the next one — unless the alert was
    /// turned off or given another time while it ran: its change queued its own.</summary>
    private async Task<JobOutcome> Finish(AlertRow a, string status, string? error, bool scheduled, CancellationToken ct, JsonObject? result = null)
    {
        var next = scheduled || a.NextCheckAt is null ? DateTime.UtcNow.AddMinutes(a.EveryMinutes) : a.NextCheckAt.Value;
        await db.Tx(async (c, tx) =>
        {
            var now = await c.QuerySingleOrDefaultAsync<(bool Enabled, DateTime? NextCheckAt, DateTime UpdatedAt)>(tx.Cmd(
                "select enabled, next_check_at, updated_at from rpt.alerts where id = @id for update", new { id = a.Id }, ct));
            // every change of an alert stamps updated_at (a report's deletion only turns its alerts off)
            var checkedIt = now.Enabled && now.UpdatedAt == a.UpdatedAt;
            var same = now.Enabled && (now.NextCheckAt is null ? a.NextCheckAt is null
                : a.NextCheckAt is { } was && Math.Abs((now.NextCheckAt.Value - was).TotalSeconds) < 1);
            await c.ExecuteAsync(tx.Cmd("""
                update rpt.alerts set last_checked_at = case when @checkedIt then now() else last_checked_at end,
                  last_status = case when @checkedIt then @status else last_status end,
                  last_error = case when @checkedIt then @error else last_error end,
                  next_check_at = case when @same then @next else next_check_at end
                where id = @id
                """, new { id = a.Id, status, error, checkedIt, same, next }, ct));
            if (scheduled && same) await alerts.Enqueue(a.Id, next, tx, ct);
        }, ct);
        return JobOutcome.Done(result ?? new JsonObject { ["status"] = status });
    }
}
