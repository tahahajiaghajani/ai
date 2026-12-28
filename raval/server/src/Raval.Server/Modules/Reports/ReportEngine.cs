using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;
using Raval.Modules.Documents;
using RecordSecurity = Raval.Modules.Forms.Services.RecordSecurity;

namespace Raval.Modules.Reports;

public sealed record PeriodInfo(DateTime From, DateTime To, string Label)
{
    public static PeriodInfo? Of(Period? p) => p is null ? null : new(p.From, p.To, p.Label);
}

/// <summary>Rows of one executed query, as read (cached briefly).</summary>
public sealed record RawRows(List<object?[]> Rows, long ElapsedMs, bool Cached);

/// <summary>A report result: columns, rows (d0, d0Label, m0, m0Prev, m0Change …), grand totals and the period.</summary>
public sealed class QueryResult
{
    public string Dataset { get; init; } = "";
    public string DatasetLabel { get; init; } = "";
    public string Noun { get; init; } = "";
    public List<ResultColumn> Columns { get; init; } = [];
    public List<JsonObject> Rows { get; set; } = [];
    public JsonObject? Totals { get; set; }
    public PeriodInfo? Period { get; init; }
    public PeriodInfo? ComparePeriod { get; set; }
    public bool Truncated { get; init; }
    public bool Cached { get; init; }
    public long ElapsedMs { get; init; }
    /// <summary>The moment the result describes ("today" for partial periods).</summary>
    public DateTime AsOf { get; init; } = DateTime.UtcNow;
    public List<string> Warnings { get; init; } = [];
    /// <summary>A single grouping's values in the order of their stages, when its field has stages (a select's options, process
    /// steps by when they come in their cases): a funnel draws them so, whatever order the rows are listed in.</summary>
    public List<string>? Stages { get; set; }
    /// <summary>The subtotals of a result with two or three groupings and measures drawn as a pivot (<see cref="PivotTotals"/>);
    /// null for any other.</summary>
    public PivotTotals? Pivot { get; set; }
    /// <summary>A list's rows in all, of every page (no more than its limit): counted by the database when the rows read are not
    /// all of them. Null for a result that is not a list.</summary>
    public long? Total { get; set; }
    /// <summary>The page of a list read a page at a time (<see cref="ListPage"/>): its first row (0-based) and its size.</summary>
    public int? Offset { get; init; }
    public int? PageSize { get; init; }
    /// <summary>Of a result by categories compared with another period and read whole: the groups that period had and this one
    /// has not. They are no rows of the report (it lists the groups it has), but a data alert on each row reads them: each with
    /// its measures as of no records (<see cref="ReportEngine.Nothing"/>: 0 for a count or a sum, else none), its previous values
    /// and changes (a count's or a sum's fall of 100%). Not sent with the result.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<JsonObject> Gone { get; set; } = [];

    public IEnumerable<ResultColumn> Dimensions => Columns.Where(c => c.Role == "dimension");
    public IEnumerable<ResultColumn> Measures => Columns.Where(c => c.Role == "measure");
}

/// <summary>
/// The subtotals of a pivot: the last grouping across, the others down (outer first). Each total holds the groupings it is
/// by (<c>by</c>: their keys, with their values and labels) and every measure, computed by the database over all the rows
/// the result reads — never added up from the rows listed — so it is exact for every aggregate (an average's, a median's)
/// and for a cut result. They are by the leading row groupings (none, the first, … all), each with and without the column
/// grouping; by every grouping are the rows themselves, by none the grand total (<see cref="QueryResult.Totals"/>). A cut
/// result has those of the groups it lists only.
/// </summary>
public sealed class PivotTotals
{
    /// <summary>The groupings down the side (their keys), outer first.</summary>
    public List<string> Rows { get; init; } = [];
    /// <summary>The grouping across the top.</summary>
    public string Column { get; init; } = "";
    public List<JsonObject> Totals { get; init; } = [];
    /// <summary>False when there are more subtotals than a query returns: none are given (<see cref="Totals"/> is empty).</summary>
    public bool Complete { get; init; } = true;
}

/// <summary>Short-lived result cache keyed by compiled SQL + parameters (i.e. by spec and the person's access).</summary>
public sealed class ReportCache
{
    private readonly ConcurrentDictionary<string, (DateTime Expires, RawRows Rows)> _items = new();
    private const int MaxEntries = 400;

    public bool TryGet(string key, out RawRows rows)
    {
        if (_items.TryGetValue(key, out var e) && e.Expires > DateTime.UtcNow) { rows = e.Rows; return true; }
        rows = null!;
        return false;
    }

    public void Set(string key, RawRows rows, TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero) return;
        if (_items.Count >= MaxEntries)
        {
            var now = DateTime.UtcNow;
            foreach (var k in _items.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToList()) _items.TryRemove(k, out _);
            if (_items.Count >= MaxEntries)
                foreach (var k in _items.OrderBy(x => x.Value.Expires).Take(MaxEntries / 4).Select(x => x.Key).ToList()) _items.TryRemove(k, out _);
        }
        _items[key] = (DateTime.UtcNow + ttl, rows);
    }

    public void Clear() => _items.Clear();
}

/// <summary>
/// Runs report specs: validation, compilation with the dataset's row scope, execution in a read-only
/// transaction with a statement timeout, then labels (options, people, units, Jalali buckets), zero-filled time
/// gaps, a «سایر» row, grand totals and the comparison with the previous period.
/// </summary>
public sealed class ReportEngine(Db db, Catalog catalog, AccessService access, SettingsService settings, ReportCache cache, DocAccess documents,
    RecordSecurity records, ILogger<ReportEngine> log)
{
    public const string Empty = "(خالی)";

    /// <param name="containerOnly">see <see cref="ScopeContext.ContainerOnly"/></param>
    public ScopeContext Context(UserContext who, bool containerOnly = false) =>
        new(who, access, db) { ContainerOnly = containerOnly, Documents = documents, Records = records };

    /// <summary>The same person, time and container rule as <paramref name="sc"/>, for rows that go to a model
    /// (<see cref="ScopeContext.ForAi"/>).</summary>
    public ScopeContext AiContext(ScopeContext sc) =>
        new(sc.Who, access, db) { ContainerOnly = sc.ContainerOnly, Documents = documents, Records = records, NowUtc = sc.NowUtc, ForAi = true };

    public Task<(DatasetDef Dataset, Scope Scope)> Resolve(ScopeContext sc, string? key, CancellationToken ct = default) => catalog.Resolve(sc, key, ct);

    /// <summary>The spec as it runs for this person: its RQL text (if any) parsed with their fields and names and AND-ed to
    /// the filters (400 with the parser's Persian messages when it is wrong for them).</summary>
    public static async Task<QuerySpec> WithRql(ScopeContext sc, QuerySpec spec, DatasetDef ds, Scope scope, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(spec.Rql)) return spec;
        var applied = await RqlFilter.Apply(spec, ds, scope, spec.Rql, sc, ct);
        applied.Rql = null;
        return applied;
    }

    /// <param name="chart">The chart the result is drawn as, when its caller has one (a saved report's, a dashboard widget's, the
    /// one on screen, an Excel sheet's): it if it fits the result, else the spec's or the advisor's (<see cref="ChartAdvisor.Drawn"/>).
    /// Only a result of two or three groupings drawn as a pivot gets its subtotals (<see cref="QueryResult.Pivot"/>); any other
    /// has its grand total alone.</param>
    /// <param name="page">The page of a list to read (<see cref="QuerySpec.IsList"/>; ignored for any other result): its rows and the
    /// list's <see cref="QueryResult.Total"/>. Without one a list has its first rows, as many as its limit or the most a query
    /// returns (an Excel file, a delivery).</param>
    public async Task<QueryResult> Run(ScopeContext sc, QuerySpec spec, CancellationToken ct = default, string? chart = null, ListPage? page = null)
    {
        var s = await settings.Get<ReportSettings>(ct);
        var (ds, scope) = await catalog.Resolve(sc, spec.Dataset, ct);
        spec = await WithRql(sc, spec, ds, scope, ct);
        QueryCompiler.Validate(ds, spec, scope, s.MaxRows);
        var ctx = await sc.Condition(ct);
        var period = Periods.Resolve(spec.TimeRange, sc.NowUtc);
        if (spec.IsList) return await List(ds, spec, scope, ctx, period, s, sc.NowUtc, page, ct);
        var q = QueryCompiler.Compile(ds, spec, scope, ctx, period, s.MaxRows);
        var raw = await Execute(q, s, ct);
        var truncated = raw.Rows.Count > q.Limit;
        var rows = ToRows(q, raw.Rows.Take(q.Limit));
        var stages = Stages(q, raw.Rows.Take(q.Limit).ToList(), rows);

        JsonObject? totals = null;
        // two or three groupings: their totals wait for the rows, which tell how the result is drawn
        var groupings = spec.Measures.Count > 0 && spec.Dimensions.Count > 1;
        if (spec.Measures.Count > 0 && spec.Dimensions.Count == 1) totals = await GrandTotal(ds, spec, scope, ctx, period, s, ct);
        else if (spec.Measures.Count > 0 && spec.Dimensions.Count == 0) totals = rows.FirstOrDefault()?.DeepClone() as JsonObject;

        var result = new QueryResult
        {
            Dataset = ds.Key, DatasetLabel = ds.Label, Noun = ds.Noun, Columns = q.Columns, Rows = rows, Totals = totals,
            Period = PeriodInfo.Of(period), Truncated = truncated, Cached = raw.Cached, ElapsedMs = raw.ElapsedMs, AsOf = sc.NowUtc,
            Stages = stages,
        };
        await Label(result.Columns, result.Rows, ct);
        if (!truncated) GapFill(result, spec, period, sc.NowUtc);
        if (spec.Others && truncated) AddOthers(result, spec);
        if (groupings)
        {
            // a pivot's subtotals (of the groups a cut result lists) only for a result drawn as one; else the grand total alone
            if (ChartAdvisor.Drawn(chart, spec, result) == "pivot")
            {
                (result.Totals, result.Pivot) = await Pivot(ds, spec, scope, ctx, period, s, q.Columns, truncated ? result.Rows : null, ct);
                if (!truncated && result.Pivot.Complete) GapTotals(result, result.Pivot, spec);
            }
            else result.Totals = await GrandTotal(ds, spec, scope, ctx, period, s, ct);
        }

        if (spec.Compare is { } mode && period is not null && spec.Measures.Count > 0)
        {
            var prevPeriod = Periods.Previous(period, mode);
            if (period.From < sc.NowUtc && period.To > sc.NowUtc)
            {
                // the current period is not over: compare with the same elapsed part of the previous one
                var cut = prevPeriod.From + (sc.NowUtc - period.From);
                if (cut < prevPeriod.To) prevPeriod = new Period(prevPeriod.From, cut, prevPeriod.Label + " تا روز مشابه");
            }
            // the previous values of the groups listed, whether or not they met the condition on the measures then
            var prevSpec = spec;
            if (!Raval.Core.Conditions.Condition.IsEmpty(spec.Having)) { prevSpec = spec.Clone(); prevSpec.Having = null; }
            var pq = QueryCompiler.Compile(ds, prevSpec, scope, ctx, prevPeriod, s.MaxRows);
            var prevRows = ToRows(pq, (await Execute(pq, s, ct)).Rows.Take(pq.Limit));
            var prev = new QueryResult { Columns = pq.Columns, Rows = prevRows };
            GapFill(prev, prevSpec, prevPeriod, sc.NowUtc);
            var gone = MergePrevious(result, prev, spec, period, prevPeriod);
            // groups the compared period had and this one has not (of a result read whole, by categories, without a condition on
            // its measures — a group that fails one now still has records): for its data alerts
            if (!truncated && Raval.Core.Conditions.Condition.IsEmpty(spec.Having) && gone.Count > 0 && result.Dimensions.Any()
                && !result.Dimensions.Any(d => Buckets.IsContinuous(d.Bucket)))
            {
                var goneMeasures = result.Measures.ToList();
                var goneFormulas = QueryCompiler.Formulas(spec);
                foreach (var p in gone)
                {
                    var row = new JsonObject();
                    foreach (var d in result.Dimensions) row[d.Key] = p[d.Key]?.DeepClone();
                    Unrecorded(row, goneMeasures, goneFormulas, null);
                    Change(row, p, result.Measures);
                    result.Gone.Add(row);
                }
                await Label(result.Columns, result.Gone, ct);
            }
            if (spec.Dimensions.Count > 0)
            {
                var ptq = QueryCompiler.Compile(ds, prevSpec, scope, ctx, prevPeriod, s.MaxRows, grandTotal: true);
                var ptot = ToRows(ptq, (await Execute(ptq, s, ct)).Rows).FirstOrDefault();
                if (ptot is not null && result.Totals is not null) Change(result.Totals, ptot, result.Measures);
            }
            else if (result.Totals is not null && result.Rows.FirstOrDefault() is { } r0)
                foreach (var m in result.Measures) { result.Totals[m.Key + "Prev"] = r0[m.Key + "Prev"]?.DeepClone(); result.Totals[m.Key + "Change"] = r0[m.Key + "Change"]?.DeepClone(); }
            result.ComparePeriod = PeriodInfo.Of(prevPeriod);
        }
        return result;
    }

    // ------------------------------------------------------------------------------------------ lists
    /// <summary>A list's page (or its first rows): the rows the dataset reads under the person's scope, labelled, and how many it
    /// has in all — counted by the database only when the rows read are not all of them — never more than its limit.</summary>
    private async Task<QueryResult> List(DatasetDef ds, QuerySpec spec, Scope scope, Raval.Core.Conditions.ConditionContext ctx, Period? period,
        ReportSettings s, DateTime nowUtc, ListPage? page, CancellationToken ct)
    {
        var offset = page?.Offset ?? 0;
        // a page reads no row past the list's limit (none at all when it starts beyond it)
        var size = page is null ? (int?)null : spec.Limit is int cap ? Math.Min(page.Size, cap - offset) : page.Size;
        var q = QueryCompiler.Compile(ds, spec, scope, ctx, period, s.MaxRows, page: page is null ? null : new ListPage(offset, Math.Max(1, size!.Value)));
        var raw = size is <= 0 ? new RawRows([], 0, false) : await Execute(q, s, ct);
        var truncated = raw.Rows.Count > q.Limit;
        var rows = ToRows(q, raw.Rows.Take(q.Limit));
        long total;
        if (!truncated && (rows.Count > 0 || offset == 0)) total = offset + rows.Count;
        else
        {
            var counted = (await Execute(QueryCompiler.CompileCount(ds, spec, scope, ctx, period), s, ct)).Rows;
            total = counted.Count > 0 && counted[0][0] is { } n ? Convert.ToInt64(n, CultureInfo.InvariantCulture) : 0;
        }
        if (spec.Limit is int limit) total = Math.Min(total, limit);
        var result = new QueryResult
        {
            Dataset = ds.Key, DatasetLabel = ds.Label, Noun = ds.Noun, Columns = q.Columns, Rows = rows, Period = PeriodInfo.Of(period), Truncated = truncated,
            Cached = raw.Cached, ElapsedMs = raw.ElapsedMs, AsOf = nowUtc, Total = total, Offset = page is null ? null : offset, PageSize = page?.Size,
        };
        await Label(result.Columns, result.Rows, ct);
        return result;
    }

    // ------------------------------------------------------------------------------------------ pivot totals
    /// <summary>The grouping sets of a pivot of <paramref name="n"/> groupings (the last across, see <see cref="PivotTotals"/>):
    /// by the leading row groupings — none, the first, … all — with and without the column grouping, but for the rows.</summary>
    public static List<int[]> PivotSets(int n)
    {
        var sets = new List<int[]>();
        for (var p = 0; p < n; p++)
        {
            int[] down = [.. Enumerable.Range(0, p)];
            sets.Add(down);
            if (p < n - 1) sets.Add([.. down, n - 1]);
        }
        return sets;
    }

    /// <summary>The totals of the rows the spec reads, over every grouping.</summary>
    private async Task<JsonObject?> GrandTotal(DatasetDef ds, QuerySpec spec, Scope scope, Raval.Core.Conditions.ConditionContext ctx, Period? period,
        ReportSettings s, CancellationToken ct)
    {
        var tq = QueryCompiler.Compile(ds, spec, scope, ctx, period, s.MaxRows, grandTotal: true);
        return ToRows(tq, (await Execute(tq, s, ct)).Rows).FirstOrDefault();
    }

    /// <summary>The grand total and a pivot's subtotals over the rows the spec reads: one query by grouping sets, or — when a
    /// grouping is a list, whose values multiply the rows the totals over it must not count — one query per set. Of a cut result
    /// (<paramref name="listed"/>: its rows), the subtotals of the groups it lists only; none (not complete) when they are more
    /// than a query returns.</summary>
    private async Task<(JsonObject? Totals, PivotTotals Pivot)> Pivot(DatasetDef ds, QuerySpec spec, Scope scope, Raval.Core.Conditions.ConditionContext ctx, Period? period,
        ReportSettings s, List<ResultColumn> columns, List<JsonObject>? listed, CancellationToken ct)
    {
        var n = spec.Dimensions.Count;
        var sets = PivotSets(n);
        var found = new List<(int[] Set, JsonObject Row)>();
        var complete = true;
        if (spec.Dimensions.Any(d => ds.Field(d.Field)?.Type == FieldType.Multi))
            foreach (var set in sets)
            {
                var q = QueryCompiler.Compile(ds, spec, scope, ctx, period, s.MaxRows, sets: [set]);
                var raw = await Execute(q, s, ct);
                complete &= raw.Rows.Count <= q.Limit;
                found.AddRange(ToRows(q, raw.Rows.Take(q.Limit)).Select(r => (set, r)));
            }
        else
        {
            var q = QueryCompiler.Compile(ds, spec, scope, ctx, period, s.MaxRows, sets: sets);
            var raw = await Execute(q, s, ct);
            complete = raw.Rows.Count <= q.Limit;
            var taken = raw.Rows.Take(q.Limit).ToList();
            var rows = ToRows(q, taken);
            for (var k = 0; k < taken.Count; k++)
            {
                // grouping(…): a bit per grouping, the first the highest, set where the row totals over it
                var g = Convert.ToInt32(taken[k][q.GroupingIndex!.Value], CultureInfo.InvariantCulture);
                found.Add(([.. Enumerable.Range(0, n).Where(i => (g & (1 << (n - 1 - i))) == 0)], rows[k]));
            }
        }
        var total = found.FirstOrDefault(x => x.Set.Length == 0).Row;
        List<string> down = [.. Enumerable.Range(0, n - 1).Select(i => $"d{i}")];
        var subtotals = found.Where(x => x.Set.Length > 0).ToList();
        if (!complete) subtotals = [];
        else if (listed is not null)
        {
            // a cut result's: the groups it lists, by their values as its rows hold them
            static string Key(JsonObject row, int[] set) => string.Join("\u001f", set.Select(i => row[$"d{i}"]?.ToJsonString() ?? "\u0000"));
            var shown = new Dictionary<string, HashSet<string>>();
            bool Listed(int[] set, JsonObject row)
            {
                var by = string.Join(",", set);
                if (!shown.TryGetValue(by, out var keys)) shown[by] = keys = [.. listed.Select(r => Key(r, set))];
                return keys.Contains(Key(row, set));
            }
            subtotals = [.. subtotals.Where(x => Listed(x.Set, x.Row))];
        }
        // a total has the groupings it is by and no others (theirs are not empty values: they are not there)
        foreach (var (set, row) in subtotals)
            for (var i = 0; i < n; i++)
                if (!set.Contains(i)) row.Remove($"d{i}");
        for (var i = 0; i < n; i++) total?.Remove($"d{i}");
        if (!complete) return (total, new PivotTotals { Rows = down, Column = $"d{n - 1}", Complete = false });
        foreach (var group in subtotals.GroupBy(x => string.Join(",", x.Set)))
        {
            var keys = group.First().Set.Select(i => $"d{i}").ToHashSet();
            await Label([.. columns.Where(c => c.Role == "dimension" && keys.Contains(c.Key))], [.. group.Select(x => x.Row)], ct);
        }
        foreach (var (set, row) in subtotals) row["by"] = new JsonArray([.. set.Select(i => (JsonNode)$"d{i}")]);
        return (total, new PivotTotals { Rows = down, Column = $"d{n - 1}", Totals = [.. subtotals.Select(x => x.Row)] });
    }

    // ------------------------------------------------------------------------------------------ execution
    public async Task<RawRows> Execute(CompiledQuery q, ReportSettings s, CancellationToken ct)
    {
        var key = q.CacheKey;
        if (cache.TryGet(key, out var hit)) return hit with { Cached = true };
        var sw = Stopwatch.StartNew();
        var rows = new List<object?[]>();
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var timeout = Math.Clamp(s.QueryTimeoutSeconds, 1, 600) * 1000;
        await c.ExecuteAsync(new CommandDefinition($"set transaction read only; set local statement_timeout = {timeout}; set local lock_timeout = 3000",
            transaction: tx, cancellationToken: ct));
        try
        {
            // the client waits past the report's own limit, so the server's limit is the one that stops it (a report may
            // take longer than the connection's default command timeout)
            await using var reader = (DbDataReader)await c.ExecuteReaderAsync(new CommandDefinition(q.Sql, q.Params.ToDapper(), tx,
                commandTimeout: Math.Max(timeout / 1000 + 15, Db.DefaultCommandTimeout), cancellationToken: ct));
            while (await reader.ReadAsync(ct))
            {
                var values = new object?[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                    values[i] = await reader.IsDBNullAsync(i, ct) ? null : Plain(reader.GetValue(i));
                rows.Add(values);
            }
        }
        catch (PostgresException e) when (e.SqlState == "57014")
        {
            throw new ApiException(503, "report_timeout", "اجرای گزارش بیش از حد طول کشید؛ بازهٔ زمانی را کوتاه‌تر یا فیلترها را دقیق‌تر کنید.");
        }
        catch (PostgresException e) when (e.SqlState is "22P02" or "22003" or "22008" or "22007")
        {
            log.LogWarning(e, "report query failed on a value cast");
            throw ApiException.BadRequest("مقدار یکی از فیلترها با نوع فیلد سازگار نیست.", "bad_value");
        }
        catch (OverflowException e)
        {
            // a value past what a decimal holds (a formula multiplying large sums): no figure to show rather than a wrong one
            log.LogWarning(e, "report query returned a value too large to read");
            throw ApiException.Validation(new Dictionary<string, string[]> { ["spec"] = ["مقدار یکی از سنجه‌ها بزرگ‌تر از آن است که نشان داده شود؛ فرمول یا سنجه را بازبینی کنید."] },
                "تعریف گزارش کامل یا درست نیست.");
        }
        catch (PostgresException e) when (e.SqlState is "42883" or "42804")
        {
            // an operator or comparison that does not fit a field's type (validation should have refused it): the
            // definition is wrong, not the database — 422, so a question falls back to the rule-based reading
            log.LogWarning(e, "report query compared unlike types");
            throw ApiException.Validation(new Dictionary<string, string[]> { ["spec"] = ["یکی از فیلترها با نوع فیلد خود سازگار نیست."] },
                "تعریف گزارش کامل یا درست نیست.");
        }
        await tx.RollbackAsync(ct);
        var result = new RawRows(rows, sw.ElapsedMilliseconds, false);
        cache.Set(key, result, TimeSpan.FromSeconds(s.CacheSeconds));
        return result;
    }

    private static object? Plain(object v) => v switch
    {
        Guid g => g.ToString(),
        DateTime d => DateTime.SpecifyKind(d, DateTimeKind.Utc),
        DateTimeOffset o => o.UtcDateTime,
        double x when double.IsNaN(x) || double.IsInfinity(x) => null,
        float x => (double)x,
        short x => (long)x,
        _ => v,
    };

    private static JsonNode? Json(object? v) => v switch
    {
        null => null,
        string s => JsonValue.Create(s),
        decimal d => JsonValue.Create(d),
        double x => JsonValue.Create(Math.Round(x, 6)),
        long l => JsonValue.Create(l),
        int i => JsonValue.Create(i),
        bool b => JsonValue.Create(b),
        DateTime t => JsonValue.Create(t.ToString("O", CultureInfo.InvariantCulture)),
        // a list's cell of a list field: its values
        Array a => new JsonArray([.. a.Cast<object?>().Select(x => Json(x is null ? null : Plain(x)))]),
        _ => JsonValue.Create(Convert.ToString(v, CultureInfo.InvariantCulture)),
    };

    /// <summary>Rows of a query's result: each column's value, and on the rows that do not show a dimension's value its mask in
    /// its place (<see cref="CompiledQuery.Masks"/>).</summary>
    private static List<JsonObject> ToRows(CompiledQuery q, IEnumerable<object?[]> raw) =>
        raw.Select(values =>
        {
            var o = new JsonObject();
            var cols = q.Columns;
            for (var i = 0; i < cols.Count && i < values.Length; i++)
            {
                var v = values[i];
                if (cols[i].Role == "measure" && v is decimal d && (cols[i].Agg is "avg" or "median" or "p90" or Aggregations.Formula || cols[i].Window == "percent_of_total"))
                    v = Math.Round(d, 6);
                o[cols[i].Key] = Json(v);
            }
            foreach (var (index, key) in q.Masks)
                if (index < values.Length && values[index] is string mask) o[key] = mask;
            return o;
        }).ToList();

    /// <summary>The values of a single grouping in stage order: by the stage its query selected (process steps), else by its
    /// select options' order; values without one (and empty groups) are left out. Null when the grouping has no stages.</summary>
    private static List<string>? Stages(CompiledQuery q, List<object?[]> raw, List<JsonObject> rows)
    {
        var dims = q.Columns.Where(c => c.Role == "dimension").ToList();
        if (dims.Count != 1 || dims[0].Bucket is not null || dims[0].Masked || q.Columns.All(c => c.Role != "measure")) return null;
        var values = rows.Select(r => r[dims[0].Key] is JsonNode n ? ConditionStr(n) : null).ToList();
        IEnumerable<(string? Value, double Rank, int Index)> ranked;
        if (q.StageIndex is int si)
            ranked = values.Select((v, i) => (v, raw[i].Length > si && raw[i][si] is { } x ? Convert.ToDouble(x, CultureInfo.InvariantCulture) : double.MaxValue, i));
        else if (dims[0].Def?.Options is { Count: > 0 } options)
        {
            var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < options.Count; i++) order.TryAdd(options[i].Value, i);
            ranked = values.Select((v, i) => (v, v is not null && order.TryGetValue(v, out var o) ? o : double.MaxValue, i));
        }
        else return null;
        return ranked.Where(x => x.Value is not null && x.Rank < double.MaxValue).OrderBy(x => x.Rank).ThenBy(x => x.Index).Select(x => x.Value!).ToList();
    }

    // ------------------------------------------------------------------------------------------ labels
    /// <summary>A value of a masked column that is the mask (rpt.mask: no real value starts with its dots).</summary>
    public static bool IsMask(string s) => s.StartsWith("••••", StringComparison.Ordinal);

    /// <summary>Adds dN + "Label" to every row: option labels, people/unit/process names, Jalali bucket names and dates, «بله/خیر»; a
    /// list's cell of a list field, its values' labels together. A masked column keeps the mask; the values it shows on rows the
    /// person reads them on are labelled as anywhere else.</summary>
    public async Task Label(List<ResultColumn> cols, List<JsonObject> rows, CancellationToken ct)
    {
        static IEnumerable<string> Values(JsonNode? n) => n switch
        {
            JsonArray a => a.OfType<JsonValue>().Select(ConditionStr),
            JsonValue v => [ConditionStr(v)],
            _ => [],
        };
        foreach (var c in cols.Where(c => c.Role == "dimension"))
        {
            var f = c.Def;
            var type = f is null ? FieldType.Text : f.Type == FieldType.Multi ? f.ElementType : f.Type;
            // a column masked on some rows: those rows show the mask as it is
            var masks = c.Masked || c.Withheld;
            Dictionary<string, string>? names = null;
            if (c.Bucket is null && type is FieldType.User or FieldType.Unit or FieldType.Group or FieldType.Process or FieldType.Library or FieldType.Workspace)
                names = await Names(type, rows.SelectMany(r => Values(r[c.Key])).Where(x => !(masks && IsMask(x))), ct);
            string One(string s) =>
                type == FieldType.Bool ? (s == "true" ? "بله" : s == "false" ? "خیر" : s)
                : names is not null ? names.GetValueOrDefault(s.ToLowerInvariant()) ?? s
                : type == FieldType.Date && Periods.TryParseInstant(s, out var at, out _) ? DateLabel(at)
                : f?.OptionLabel(s) ?? OptionLabelLoose(f, s) ?? (type == FieldType.Number ? Raval.Core.Persian.PersianText.ToPersianDigits(s) : s);
            foreach (var r in rows)
            {
                var v = r[c.Key];
                string label;
                if (v is null) label = Empty;
                else if (v is JsonArray values) label = values.Count == 0 ? Empty : string.Join("، ", values.Select(x => x is null ? Empty : One(ConditionStr(x))));
                else if (c.Bucket is { } b) label = masks && v is JsonValue mv && IsMask(ConditionStr(mv)) ? ConditionStr(mv) : Buckets.KeyLabel(b, ScalarOf(v));
                else
                {
                    var s = ConditionStr(v);
                    label = masks && (IsMask(s) || s.Length == 0) ? s : One(s);
                }
                r[c.Key + "Label"] = label;
            }
        }
    }

    /// <summary>A date as people read it: its Jalali day (Tehran), with the time when it has one («۱۴۰۴/۰۱/۱۵ ۱۰:۳۰»).</summary>
    public static string DateLabel(DateTime utc) =>
        Raval.Core.Persian.Jalali.Format(utc, withTime: Raval.Core.Persian.Jalali.ToTehran(utc).TimeOfDay != TimeSpan.Zero, persianDigits: true);

    private static string? OptionLabelLoose(FieldDef? f, string s) =>
        f?.Options?.FirstOrDefault(o => string.Equals(o.Value, s, StringComparison.OrdinalIgnoreCase))?.Label;

    private static object? ScalarOf(JsonNode v) => v is JsonValue jv
        ? (jv.TryGetValue<string>(out var s) ? s : jv.TryGetValue<long>(out var l) ? l : jv.TryGetValue<int>(out var i) ? i : jv.ToJsonString())
        : v.ToJsonString();

    private static string ConditionStr(JsonNode v) => Raval.Core.Conditions.ConditionEvaluator.Str(v);

    /// <summary>Display names of people, units, groups, processes, libraries or workspaces by id (lower-case keys).</summary>
    public async Task<Dictionary<string, string>> Names(FieldType type, IEnumerable<string> ids, CancellationToken ct)
    {
        var guids = ids.Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).Distinct().ToArray();
        if (guids.Length == 0) return [];
        var sql = type switch
        {
            FieldType.User => "select id::text as id, display_name as name from iam.users where id = any(@ids)",
            FieldType.Unit => "select id::text as id, name from iam.org_units where id = any(@ids)",
            FieldType.Group => "select id::text as id, name from iam.groups where id = any(@ids)",
            FieldType.Process => "select id::text as id, name from bpm.processes where id = any(@ids)",
            FieldType.Library => "select id::text as id, name from docs.libraries where id = any(@ids)",
            FieldType.Workspace => "select id::text as id, name from core.workspaces where id = any(@ids)",
            _ => null,
        };
        if (sql is null) return [];
        return (await db.Query<(string Id, string Name)>(sql, new { ids = guids }, ct)).ToDictionary(x => x.Id.ToLowerInvariant(), x => x.Name);
    }

    // ------------------------------------------------------------------------------------------ post-processing
    private static string RowKey(JsonObject r, IEnumerable<ResultColumn> dims, Func<int, string, string>? translate = null) =>
        string.Join("\u001f", dims.Select((c, i) =>
        {
            var v = r[c.Key] is JsonNode n ? ConditionStr(n) : "\u0000";
            return translate is null ? v : translate(i, v);
        }));

    /// <summary>Zero rows for time buckets without data (one continuous time dimension, optionally with one more dimension): no
    /// records counted or summed, a running total where the bucket before left it, formulas over those. Not of a report with a
    /// condition on its measures (<see cref="QuerySpec.Having"/>): a bucket it does not list may be one whose records missed it.</summary>
    public static void GapFill(QueryResult res, QuerySpec spec, Period? period, DateTime nowUtc)
    {
        if (spec.Measures.Count == 0 || !Raval.Core.Conditions.Condition.IsEmpty(spec.Having)) return;
        var dims = res.Dimensions.ToList();
        var ti = dims.FindIndex(c => Buckets.IsContinuous(c.Bucket));
        if (ti < 0 || dims.Count > 2) return;
        if (spec.Sort.Count > 0 && QueryCompiler.SortPosition(spec, spec.Sort[0].By) != ti + 1) return;
        var bucket = dims[ti].Bucket!;
        var tkey = dims[ti].Key;
        DateTime from, to;
        var nowEnd = Buckets.Next(bucket, Buckets.StartOf(bucket, Buckets.KeyOf(bucket, nowUtc))!.Value);
        if (period is not null)
        {
            from = period.From;
            to = period.To < nowEnd ? period.To : nowEnd;
        }
        else
        {
            var keys = res.Rows.Select(r => r[tkey] is JsonNode n ? ConditionStr(n) : null).Where(k => k is not null).OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (keys.Count == 0) return;
            var a = Buckets.StartOf(bucket, keys[0]);
            var b = Buckets.StartOf(bucket, keys[^1]);
            if (a is null || b is null) return;
            from = a.Value;
            to = Buckets.Next(bucket, b.Value);
        }
        var seq = Buckets.Sequence(bucket, from, to);
        if (seq.Count == 0 || seq.Count > 4000) return;
        var other = dims.Where((_, i) => i != ti).ToList();
        var combos = res.Rows
            .GroupBy(r => RowKey(r, other))
            .Select(g => g.First())
            .ToList();
        if (other.Count == 0) combos = [new JsonObject()];
        if (combos.Count == 0 || combos.Count > 50 || combos.Count * seq.Count > 20000) return;
        var existing = new Dictionary<string, JsonObject>();
        foreach (var r in res.Rows) existing.TryAdd(RowKey(r, dims), r);
        var filled = new List<JsonObject>();
        var measures = res.Measures.ToList();
        var formulas = QueryCompiler.Formulas(spec);
        foreach (var combo in combos)
        {
            // the running totals of the combination so far (its buckets come in order)
            var running = new Dictionary<string, JsonNode?>();
            foreach (var key in seq)
            {
                var row = new JsonObject();
                foreach (var c in dims)
                {
                    if (c.Key == tkey) { row[c.Key] = key; row[c.Key + "Label"] = Buckets.KeyLabel(bucket, key); }
                    else { row[c.Key] = combo[c.Key]?.DeepClone(); row[c.Key + "Label"] = combo[c.Key + "Label"]?.DeepClone(); }
                }
                var k = RowKey(row, dims);
                if (existing.TryGetValue(k, out var hit))
                {
                    foreach (var m in measures.Where(m => m.Window == "cumulative")) running[m.Key] = hit[m.Key]?.DeepClone();
                    filled.Add(hit);
                    continue;
                }
                Unrecorded(row, measures, formulas, running);
                filled.Add(row);
            }
        }
        // rows outside the period (should not exist) and null time keys are kept at the end
        var seen = filled.ToHashSet();
        filled.AddRange(res.Rows.Where(r => !seen.Contains(r)));
        res.Rows = filled;
    }

    /// <summary>A measure of no records: zero for a count or a sum (and its share of the total), else none.</summary>
    public static JsonNode? Nothing(ResultColumn m) => m.Agg is "count" or "count_distinct" or "sum" ? JsonValue.Create(0) : null;

    /// <summary>The measures of a group without records: <see cref="Nothing"/>, a running total where the group before it left it
    /// (<paramref name="running"/>, by measure key; zero before the first), formulas over those as the database computes them.</summary>
    private static void Unrecorded(JsonObject row, List<ResultColumn> measures, IReadOnlyDictionary<int, FormulaNode> formulas, IReadOnlyDictionary<string, JsonNode?>? running)
    {
        foreach (var m in measures)
            row[m.Key] = m.Window == "cumulative" ? running?.GetValueOrDefault(m.Key)?.DeepClone() ?? JsonValue.Create(0) : Nothing(m);
        Formulas(row, formulas);
    }

    /// <summary>A row's formula measures (<see cref="QueryCompiler.Formulas"/>) over its other measures' values.</summary>
    private static void Formulas(JsonObject row, IReadOnlyDictionary<int, FormulaNode> formulas)
    {
        if (formulas.Count == 0) return;
        var known = new Dictionary<int, decimal?>();
        decimal? Value(int i)
        {
            if (known.TryGetValue(i, out var v)) return v;
            known[i] = null; // a formula reaching itself (validation refuses one) reads nothing
            return known[i] = formulas.TryGetValue(i, out var node) ? Formula.Eval(node, Value) : Num(row[$"m{i}"]);
        }
        foreach (var j in formulas.Keys)
            row[$"m{j}"] = Value(j) is { } v ? JsonValue.Create(Math.Round(v, 6)) : null;
    }

    /// <summary>The subtotals of the time buckets a pivot's rows were filled with (<see cref="GapFill"/>: buckets without records,
    /// which no total of the database's is by): what their zero cells add up to, as the buckets with records have theirs.</summary>
    private static void GapTotals(QueryResult res, PivotTotals pivot, QuerySpec spec)
    {
        var dims = res.Dimensions.ToList();
        var time = dims.FirstOrDefault(c => Buckets.IsContinuous(c.Bucket));
        if (time is null || dims.Count != 2) return;
        var key = time.Key;
        var byTime = pivot.Totals.Where(t => t["by"] is JsonArray { Count: 1 } by && by[0]?.ToString() == key && t[key] is not null).ToList();
        var have = byTime.Select(t => ConditionStr(t[key]!)).ToHashSet();
        var measures = res.Measures.ToList();
        var formulas = QueryCompiler.Formulas(spec);
        foreach (var row in res.Rows)
        {
            if (row[key] is not JsonNode value || !have.Add(ConditionStr(value))) continue;
            var total = new JsonObject { [key] = value.DeepClone(), [key + "Label"] = row[key + "Label"]?.DeepClone() };
            // a running total where the last bucket with records left it (bucket keys sort as their time does)
            var at = ConditionStr(value);
            var before = byTime.Where(t => string.CompareOrdinal(ConditionStr(t[key]!), at) < 0).MaxBy(t => ConditionStr(t[key]!), StringComparer.Ordinal);
            Unrecorded(total, measures, formulas, before is null ? null : measures.Where(m => m.Window == "cumulative").ToDictionary(m => m.Key, m => before[m.Key]));
            total["by"] = new JsonArray((JsonNode)key);
            pivot.Totals.Add(total);
        }
    }

    /// <summary>«سایر»: the grand total minus the listed groups (count and sum only).</summary>
    private static void AddOthers(QueryResult res, QuerySpec spec)
    {
        var dims = res.Dimensions.ToList();
        if (dims.Count != 1 || dims[0].Bucket is not null || res.Totals is null) return;
        // the rest of each total: counts, sums and shares of the total (the whole's share is 1); not a running total or a formula
        if (!res.Measures.All(Aggregations.Additive)) return;
        var row = new JsonObject { [dims[0].Key] = null, [dims[0].Key + "Label"] = "سایر", ["isOther"] = true };
        var any = false;
        foreach (var m in res.Measures)
        {
            var total = Num(res.Totals[m.Key]) ?? 0;
            var shown = res.Rows.Sum(r => Num(r[m.Key]) ?? 0);
            var rest = total - shown;
            if (rest > 0) any = true;
            row[m.Key] = JsonValue.Create(Math.Max(0, rest));
        }
        if (any) res.Rows.Add(row);
    }

    public static decimal? Num(JsonNode? n) => n is JsonValue v
        ? (v.TryGetValue<decimal>(out var d) ? d : v.TryGetValue<long>(out var l) ? l : v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var x) ? (decimal)x : null)
        : null;

    private static void Change(JsonObject cur, JsonObject prev, IEnumerable<ResultColumn> measures)
    {
        foreach (var m in measures)
        {
            var a = Num(cur[m.Key]);
            var b = Num(prev[m.Key]);
            cur[m.Key + "Prev"] = b is null ? null : JsonValue.Create(b.Value);
            cur[m.Key + "Change"] = a is null || b is null || b == 0 ? null : JsonValue.Create(Math.Round((double)((a.Value - b.Value) / Math.Abs(b.Value)), 4));
        }
    }

    /// <summary>Previous-period values next to current ones (m0Prev, m0Change); time buckets are aligned by position. Returns the
    /// previous period's rows no current row matched.</summary>
    private static List<JsonObject> MergePrevious(QueryResult cur, QueryResult prev, QuerySpec spec, Period period, Period prevPeriod)
    {
        var dims = cur.Dimensions.ToList();
        var ti = dims.FindIndex(c => Buckets.IsContinuous(c.Bucket));
        Func<int, string, string>? translate = null;
        if (ti >= 0)
        {
            var bucket = dims[ti].Bucket!;
            var a = Buckets.Sequence(bucket, period.From, period.To);
            var b = Buckets.Sequence(bucket, prevPeriod.From, prevPeriod.To);
            var map = new Dictionary<string, string>();
            for (var i = 0; i < Math.Min(a.Count, b.Count); i++) map[b[i]] = a[i];
            translate = (i, v) => i == ti ? map.GetValueOrDefault(v, "\u0001" + v) : v;
        }
        var byKey = new Dictionary<string, JsonObject>();
        foreach (var r in prev.Rows) byKey.TryAdd(RowKey(r, dims, translate), r);
        var matched = new HashSet<string>();
        foreach (var r in cur.Rows)
        {
            if (r["isOther"] is not null) continue;
            var key = RowKey(r, dims);
            if (byKey.TryGetValue(key, out var p)) { Change(r, p, cur.Measures); matched.Add(key); }
            else foreach (var m in cur.Measures) { r[m.Key + "Prev"] = null; r[m.Key + "Change"] = null; }
        }
        return [.. byKey.Where(x => !matched.Contains(x.Key)).Select(x => x.Value)];
    }
}
