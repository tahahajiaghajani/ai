using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Dapper;
using Raval.Core.Conditions;
using Raval.Core.Http;
using RecordSecurity = Raval.Modules.Forms.Services.RecordSecurity;

namespace Raval.Modules.Reports;

// ------------------------------------------------------------------------------------------------ query spec
/// <summary>
/// A report question as data (never SQL): dataset, dimensions (with Jalali buckets), measures, filters in the
/// shared condition language, time range, sort, limit and an optional comparison with the previous period. A spec without
/// measures is a list («فهرست», <see cref="IsList"/>): its dimensions are the columns of every row it reads.
/// </summary>
public sealed class QuerySpec
{
    public string Dataset { get; set; } = "";
    public List<DimensionSpec> Dimensions { get; set; } = [];
    public List<MeasureSpec> Measures { get; set; } = [];
    public JsonNode? Filters { get; set; }
    public TimeRangeSpec? TimeRange { get; set; }
    public List<SortSpec> Sort { get; set; } = [];
    public int? Limit { get; set; }
    /// <summary>previous_period | previous_year</summary>
    public string? Compare { get; set; }
    /// <summary>When the limit cuts categories off, add a «سایر» row with the rest (count and sum only).</summary>
    public bool Others { get; set; }
    /// <summary>Preferred chart type (the advisor's choice otherwise).</summary>
    public string? Chart { get; set; }
    /// <summary>RQL text kept with the spec (the report builder's «جستجوی پیشرفته»): every run parses it for the person who
    /// runs it and ANDs it to the filters (its ORDER BY becomes the sort), inside the dataset's row scope.</summary>
    public string? Rql { get; set; }

    /// <summary>A list («فهرست»): no measures, a row per record or case the dataset reads under the same row scope, masks and
    /// hidden fields as any report, its dimensions the columns (up to <see cref="QueryCompiler.MaxColumns"/>, a list field's values
    /// in one cell), ordered by <see cref="Sort"/>; at most <see cref="Limit"/> rows (or the most a query returns), read a page at
    /// a time on screen (<see cref="ListPage"/>).</summary>
    [JsonIgnore] public bool IsList => Measures.Count == 0;

    public QuerySpec Clone() => JsonSerializer.Deserialize<QuerySpec>(JsonSerializer.Serialize(this, Json.Options), Json.Options)!;
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, Json.Options)!;
    public static QuerySpec? From(JsonNode? n) => n is null ? null : n.Deserialize<QuerySpec>(Json.Options);
}

/// <summary>A page of a list: its rows from <paramref name="Offset"/> (0-based), at most <paramref name="Size"/> of them.</summary>
public sealed record ListPage(int Offset, int Size)
{
    public const int DefaultSize = 50;
    public const int MaxSize = 500;

    /// <summary>The page a screen asks for (the first, of <see cref="DefaultSize"/> rows, when it names none).</summary>
    public static ListPage Of(int? offset, int? size) => new(Math.Max(0, offset ?? 0), Math.Clamp(size ?? DefaultSize, 1, MaxSize));
}

public sealed class DimensionSpec
{
    public string Field { get; set; } = "";
    public string? Bucket { get; set; }
    public string? Label { get; set; }
}

public sealed class MeasureSpec
{
    public string? Field { get; set; }
    public string Agg { get; set; } = "count";
    public string? Label { get; set; }
}

public sealed class TimeRangeSpec
{
    /// <summary>Date field (default: the dataset's default time field).</summary>
    public string? Field { get; set; }
    public string? Preset { get; set; }
    public int? Last { get; set; }
    /// <summary>day | week | month | year (with <see cref="Last"/>)</summary>
    public string? Unit { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public int? JalaliYear { get; set; }
    public int? JalaliMonth { get; set; }
    public int? JalaliQuarter { get; set; }
}

public sealed class SortSpec
{
    /// <summary>d0, m1, a field key, or "count"</summary>
    public string By { get; set; } = "";
    public string Dir { get; set; } = "desc";
}

// ------------------------------------------------------------------------------------------------ aggregations
public static class Aggregations
{
    public static readonly string[] All = ["count", "count_distinct", "sum", "avg", "min", "max", "median", "p90"];

    public static string Name(string agg) => agg switch
    {
        "count" => "تعداد", "count_distinct" => "تعداد یکتا", "sum" => "مجموع", "avg" => "میانگین", "min" => "کمینه",
        "max" => "بیشینه", "median" => "میانه", "p90" => "صدک ۹۰", _ => agg,
    };

    /// <summary>Aggregations a field allows (masked sensitive fields: count only, so no value is revealed).</summary>
    public static string[] For(FieldDef? f, bool masked)
    {
        if (f is null) return ["count"];
        if (masked) return ["count"];
        return f.Type switch
        {
            FieldType.Number => All,
            FieldType.Date => ["count", "count_distinct", "min", "max"],
            FieldType.Bool => ["count", "sum", "avg"],
            FieldType.Multi => ["count"],
            _ => ["count", "count_distinct"],
        };
    }

    /// <summary>Values of groups add up to the total (zero-filled gaps, «سایر» rows).</summary>
    public static bool Additive(string agg) => agg is "count" or "sum";
}

// ------------------------------------------------------------------------------------------------ result columns
public sealed class ResultColumn
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    /// <summary>dimension | measure</summary>
    public string Role { get; init; } = "dimension";
    public string Type { get; init; } = "text";
    public string? Field { get; init; }
    public string? Bucket { get; init; }
    public string? Agg { get; init; }
    public string? Format { get; init; }
    public string? Unit { get; init; }
    public bool Masked { get; init; }
    /// <summary>A list's column of a list field: each row's values in one cell (an array, labelled together).</summary>
    public bool Multi { get; init; }
    [JsonIgnore] public FieldDef? Def { get; init; }
}

public sealed class CompiledQuery
{
    public required string Sql { get; init; }
    public required SqlParams Params { get; init; }
    public required List<ResultColumn> Columns { get; init; }
    /// <summary>Rows wanted; the SQL fetches one more to know whether the result was cut.</summary>
    public required int Limit { get; init; }
    /// <summary>Selected after the columns: the mask of a dimension on the rows that do not show its value (index in the
    /// selected values → the dimension's key), null on the rows that do. The row's value takes it (ReportEngine).</summary>
    public IReadOnlyList<(int Index, string Key)> Masks { get; init; } = [];
    /// <summary>Selected last: the stage of a single grouping's row (<see cref="FieldDef.StageSql"/>), null when it has none.</summary>
    public int? StageIndex { get; init; }
    /// <summary>The spec's dimensions the query selects (their indexes, so their columns keep their keys d0, d1 …).</summary>
    public IReadOnlyList<int> Dimensions { get; init; } = [];
    /// <summary>Of a query by several grouping sets, selected last: <c>grouping(…)</c> of <see cref="Dimensions"/> — a bit per
    /// dimension, the first the highest, set on the rows that total over it.</summary>
    public int? GroupingIndex { get; init; }

    /// <summary>SQL text + parameter values: identical keys return identical rows, so people with the same access share entries.</summary>
    public string CacheKey
    {
        get
        {
            var sb = new StringBuilder(Sql).Append('\n');
            foreach (var (k, v) in Params.Values.OrderBy(x => x.Key, StringComparer.Ordinal))
                sb.Append(k).Append('=').Append(JsonSerializer.Serialize(v, Json.Options)).Append('\n');
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        }
    }
}

/// <summary>
/// Compiles a <see cref="QuerySpec"/> to parameterised SQL. Identifiers (expressions) come only from the
/// dataset's field definitions; every value — filters, periods, scope ids — is a parameter. The dataset's row
/// scope is always ANDed in.
/// </summary>
public static class QueryCompiler
{
    public const int MaxDimensions = 3;
    public const int MaxMeasures = 8;
    /// <summary>Columns of a list (<see cref="QuerySpec.IsList"/>).</summary>
    public const int MaxColumns = 20;
    public static readonly string[] CompareModes = ["previous_period", "previous_year"];

    public static bool Masked(FieldDef f, Scope s) => f.Sensitive && !s.ViewSensitive;

    /// <summary>
    /// Whether values of a field sensitive on some rows (<see cref="Scope.Secret"/>) decide a spec's result — which rows
    /// match (a filter, the time range), their groups (a dimension of an aggregated report, a time bucket), their order (a
    /// sort, and with a limit which rows are listed) or a figure (an aggregate other than counting where it is filled) — as
    /// the records list's rule reads it ("when sensitive values decide a filter, sort or group, only records whose sensitive
    /// values the person may read take part"). Values a listing only shows are masked row by row instead.
    /// </summary>
    public static bool BySensitive(DatasetDef ds, QuerySpec spec, Scope scope, FieldDef? timeField)
    {
        bool Secret(string? key) => ds.Field(key) is { } f && scope.Secret(f);
        var raw = spec.Measures.Count == 0;
        return spec.Dimensions.Any(d => Secret(d.Field) && (!raw || d.Bucket is not null))
            || spec.Measures.Any(m => ds.Field(m.Field) is { } f && scope.Secret(f) && !(m.Agg == "count" && f.Type != FieldType.Bool))
            || FilterFields(spec.Filters).Any(Secret)
            || timeField is not null && scope.Secret(timeField)
            || spec.Sort.Any(s => SortPosition(spec, s.By) is int p && p <= spec.Dimensions.Count && Secret(spec.Dimensions[p - 1].Field));
    }

    /// <summary>
    /// The rows a dimension shows its values on — SQL over the dataset's rows, "false" when it shows none — or null when it
    /// shows them on every row; the other rows show the mask. A field masked for the person shows the values of the rows
    /// whose sensitive values they read all the same (a record's own ACL granting «دیدن داده‌های حساس»,
    /// <see cref="Scope.SensitiveRows"/>); a field sensitive on some rows, listed by someone who has that right on the
    /// container, is masked on the rows whose own ACL withholds it — unless the query keeps to the rows they read it on
    /// (<paramref name="readableOnly"/>, <see cref="BySensitive"/>).
    /// </summary>
    private static string? Shown(FieldDef f, Scope scope, bool readableOnly) =>
        Masked(f, scope) ? scope.SensitiveRows ?? "false"
        : scope.ViewSensitive && !readableOnly && scope.SensitiveRows is { } readable && scope.Secret(f) ? readable
        : null;

    /// <summary>Checks a spec against the dataset; throws 422 with Persian messages.</summary>
    public static void Validate(DatasetDef ds, QuerySpec spec, Scope scope, int maxRows)
    {
        var errors = Errors(ds, spec, scope, maxRows);
        if (errors.Count > 0)
            throw ApiException.Validation(new Dictionary<string, string[]> { ["spec"] = [.. errors] }, "تعریف گزارش کامل یا درست نیست.");
    }

    public static List<string> Errors(DatasetDef ds, QuerySpec spec, Scope scope, int maxRows)
    {
        var e = new List<string>();
        var raw = spec.IsList;
        if (raw && spec.Dimensions.Count > MaxColumns) e.Add($"فهرست حداکثر {Periods.Fa(MaxColumns)} ستون دارد.");
        if (!raw && spec.Dimensions.Count > MaxDimensions) e.Add($"حداکثر {Periods.Fa(MaxDimensions)} بُعد مجاز است.");
        if (spec.Measures.Count > MaxMeasures) e.Add($"حداکثر {Periods.Fa(MaxMeasures)} سنجه مجاز است.");
        if (spec.Dimensions.Count == 0 && spec.Measures.Count == 0) e.Add("دست‌کم یک سنجه یا یک ستون لازم است.");
        var multi = 0;
        foreach (var d in spec.Dimensions)
        {
            var f = ds.Field(d.Field);
            if (f is null) { e.Add($"فیلد «{d.Field}» در «{ds.Label}» وجود ندارد."); continue; }
            if (f.Type == FieldType.Multi) multi++;
            if (d.Bucket is not null)
            {
                if (!f.IsTime) e.Add($"تفکیک زمانی فقط برای فیلدهای تاریخ است («{f.Label}»).");
                // a day, month or year of a masked date is (part of) its value
                else if (Masked(f, scope)) e.Add($"«{f.Label}» محرمانه است؛ تفکیک زمانی آن ممکن نیست.");
                else if (!Buckets.All.Contains(d.Bucket)) e.Add($"تفکیک زمانی «{d.Bucket}» شناخته نیست.");
            }
            else if (!raw && !f.Dimension && !f.IsTime) e.Add($"«{f.Label}» برای گروه‌بندی مناسب نیست؛ آن را سنجه کنید.");
        }
        // a list's row holds a list field's values in one cell; a group is one value of it
        if (!raw && multi > 1) e.Add("فقط یک فیلد چندمقداری را می‌توان بُعد کرد.");
        foreach (var m in spec.Measures)
        {
            if (!Aggregations.All.Contains(m.Agg)) { e.Add($"تجمیع «{m.Agg}» شناخته نیست."); continue; }
            if (string.IsNullOrEmpty(m.Field))
            {
                if (m.Agg != "count") e.Add($"«{Aggregations.Name(m.Agg)}» به یک فیلد نیاز دارد.");
                continue;
            }
            var f = ds.Field(m.Field);
            if (f is null) { e.Add($"فیلد «{m.Field}» در «{ds.Label}» وجود ندارد."); continue; }
            if (!Aggregations.For(f, Masked(f, scope)).Contains(m.Agg))
                e.Add(Masked(f, scope)
                    ? $"«{f.Label}» محرمانه است؛ فقط شمارش آن ممکن است."
                    : $"«{Aggregations.Name(m.Agg)}» برای «{f.Label}» معنا ندارد.");
        }
        if (spec.Filters is not null && !Condition.IsEmpty(spec.Filters))
        {
            foreach (var msg in Condition.Validate(spec.Filters, name =>
                     name.StartsWith("user.", StringComparison.Ordinal) || name.StartsWith("env.", StringComparison.Ordinal) || ds.Field(name) is not null))
                e.Add(msg);
            foreach (var name in FilterFields(spec.Filters))
                if (ds.Field(name) is { } f && (Masked(f, scope) || !f.Filterable))
                    e.Add(Masked(f, scope) ? $"فیلتر روی فیلد محرمانهٔ «{f.Label}» مجاز نیست." : $"«{f.Label}» قابل فیلتر نیست.");
            foreach (var leaf in FilterLeaves(spec.Filters))
                if (ds.Field(leaf.Str("field")) is { } f && OperatorError(f, leaf.Str("op") ?? "eq") is { } msg && !e.Contains(msg))
                    e.Add(msg);
        }
        if (spec.TimeRange is { } tr)
        {
            var key = tr.Field ?? ds.DefaultTime;
            var f = ds.Field(key);
            if (f is null || !f.IsTime) e.Add("فیلد بازهٔ زمانی باید یک فیلد تاریخ باشد.");
            // a range on a masked date narrows its value down (bisecting it record by record)
            else if (Masked(f, scope)) e.Add($"«{f.Label}» محرمانه است؛ بازهٔ زمانی بر اساس آن ممکن نیست.");
            if (tr.Preset is not null && !Periods.Presets.Contains(tr.Preset)) e.Add($"بازهٔ زمانی «{tr.Preset}» شناخته نیست.");
            if (tr.Unit is not null && tr.Unit is not ("day" or "week" or "month" or "year")) e.Add($"واحد زمانی «{tr.Unit}» شناخته نیست.");
        }
        if (spec.Compare is not null)
        {
            if (!CompareModes.Contains(spec.Compare)) e.Add($"مقایسهٔ «{spec.Compare}» شناخته نیست.");
            else if (raw) e.Add("مقایسه با دورهٔ قبل فقط برای سنجه‌ها ممکن است.");
            else if (spec.TimeRange is null || Periods.Resolve(spec.TimeRange, DateTime.UtcNow) is null) e.Add("برای مقایسه با دورهٔ قبل، بازهٔ زمانی لازم است.");
        }
        if (spec.Limit is < 1) e.Add("تعداد ردیف‌ها باید مثبت باشد.");
        if (spec.Limit > maxRows) e.Add($"حداکثر {Periods.Fa(maxRows)} ردیف مجاز است.");
        foreach (var s in spec.Sort)
        {
            if (s.Dir is not ("asc" or "desc")) e.Add("جهت مرتب‌سازی باید صعودی یا نزولی باشد.");
            if (SortPosition(spec, s.By) is null) e.Add($"مرتب‌سازی بر اساس «{s.By}» ممکن نیست.");
        }
        return e;
    }

    /// <summary>Every field name a condition refers to.</summary>
    public static IEnumerable<string> FilterFields(JsonNode? c) => FilterLeaves(c).Select(l => l.Str("field")!);

    /// <summary>Every rule of a condition that names a row field (not user.* or env.*).</summary>
    public static IEnumerable<JsonObject> FilterLeaves(JsonNode? c)
    {
        if (c is not JsonObject o) yield break;
        foreach (var key in new[] { "all", "any" })
            if (o[key] is JsonArray a)
                foreach (var x in a)
                    foreach (var l in FilterLeaves(x)) yield return l;
        if (o["not"] is JsonNode n)
            foreach (var l in FilterLeaves(n)) yield return l;
        if (o.Str("field") is { } name && !name.StartsWith("user.", StringComparison.Ordinal) && !name.StartsWith("env.", StringComparison.Ordinal))
            yield return o;
    }

    /// <summary>Operators of multi-valued fields (lists): the others compare a list with one value.</summary>
    public static readonly string[] MultiOperators = ["contains", "ncontains", "empty", "notEmpty"];

    /// <summary>Why an operator cannot apply to a field (the SQL would compare unlike types), or null.</summary>
    public static string? OperatorError(FieldDef f, string op)
    {
        if (f.Type == FieldType.Multi && !MultiOperators.Contains(op))
            return $"«{f.Label}» چندمقداری است؛ برای آن «شامل»، «شامل نباشد»، «خالی» یا «خالی نباشد» را به کار ببرید.";
        if (op is "withinLastDays" or "olderThanDays" && !f.IsTime)
            return $"«{f.Label}» تاریخ نیست؛ «در n روز اخیر» و «قدیمی‌تر از n روز» فقط برای تاریخ‌هاست.";
        return null;
    }

    /// <summary>
    /// A rule written as people (and models) say it, fitted to the field: on a list, «برابر X» means «شامل X», «یکی از»
    /// means «شامل یکی از» (and the negations alike). Null when the operator cannot apply to the field.
    /// </summary>
    public static JsonNode? FitToField(FieldDef f, JsonObject leaf)
    {
        var op = leaf.Str("op") ?? "eq";
        if (f.Type == FieldType.Multi)
        {
            JsonObject Rule(string o, JsonNode? v) => new() { ["field"] = f.Key, ["op"] = o, ["value"] = v?.DeepClone() };
            switch (op)
            {
                case "eq" or "ne" when leaf["ref"] is JsonValue r:
                    return new JsonObject { ["field"] = f.Key, ["op"] = op == "eq" ? "contains" : "ncontains", ["ref"] = r.DeepClone() };
                case "eq" or "ne" when ConditionEvaluator.IsBlank(leaf["value"]):
                    return Rule(op == "eq" ? "empty" : "notEmpty", null);
                case "eq" or "ne":
                    return Rule(op == "eq" ? "contains" : "ncontains", leaf["value"]);
                case "in" or "nin":
                    var values = (leaf["value"] as JsonArray ?? [leaf["value"]?.DeepClone()]).Where(v => !ConditionEvaluator.IsBlank(v)).ToList();
                    if (values.Count == 0) return null;
                    return new JsonObject { [op == "in" ? "any" : "all"] = new JsonArray(values.Select(v => (JsonNode?)Rule(op == "in" ? "contains" : "ncontains", v)).ToArray()) };
            }
        }
        return OperatorError(f, op) is null ? leaf.DeepClone() : null;
    }

    /// <summary>1-based SELECT position a sort key refers to.</summary>
    public static int? SortPosition(QuerySpec spec, string by)
    {
        var nd = spec.Dimensions.Count;
        if (by.Length > 1 && (by[0] == 'd' || by[0] == 'm') && int.TryParse(by[1..], out var k))
        {
            if (by[0] == 'd' && k >= 0 && k < nd) return k + 1;
            if (by[0] == 'm' && k >= 0 && k < spec.Measures.Count) return nd + k + 1;
            return null;
        }
        var di = spec.Dimensions.FindIndex(d => d.Field == by);
        if (di >= 0) return di + 1;
        var mi = by == "count" ? spec.Measures.FindIndex(m => m.Agg == "count") : spec.Measures.FindIndex(m => m.Field == by);
        return mi >= 0 ? nd + mi + 1 : null;
    }

    public static string DimensionLabel(FieldDef f, DimensionSpec d) =>
        d.Label ?? (d.Bucket is null ? f.Label : $"{f.Label} ({Buckets.Name(d.Bucket)})");

    public static string MeasureLabel(DatasetDef ds, FieldDef? f, MeasureSpec m, bool masked = false)
    {
        if (!string.IsNullOrWhiteSpace(m.Label)) return m.Label!;
        if (f is null) return $"تعداد {ds.Noun}";
        return m.Agg switch
        {
            // a masked yes/no or multi-valued field is counted where it has a value, not where it says «yes»
            "count" when masked && f.Type is FieldType.Bool or FieldType.Multi => $"تعداد مقدارهای ثبت‌شدهٔ {f.Label}",
            "count" => f.Type == FieldType.Bool ? $"تعداد «{f.Label}»" : $"تعداد {f.Label}",
            "count_distinct" => $"تعداد یکتای {f.Label}",
            "sum" => f.Type == FieldType.Bool ? $"تعداد «{f.Label}»" : $"مجموع {f.Label}",
            "avg" => f.Type == FieldType.Bool ? $"درصد «{f.Label}»" : $"میانگین {f.Label}",
            "min" => $"کمینهٔ {f.Label}",
            "max" => $"بیشینهٔ {f.Label}",
            "median" => $"میانهٔ {f.Label}",
            "p90" => $"صدک ۹۰ {f.Label}",
            _ => f.Label,
        };
    }

    private static string MeasureFormat(FieldDef? f, string agg) => (f, agg) switch
    {
        (null, _) or (_, "count" or "count_distinct") => "integer",
        ({ Type: FieldType.Bool }, "avg") => "percent",
        ({ Type: FieldType.Bool }, _) => "integer",
        ({ Type: FieldType.Date }, _) => "date",
        ({ Format: "integer" }, "avg" or "median" or "p90") => "decimal",
        _ => f.Format ?? "decimal",
    };

    private static string MeasureSql(FieldDef? f, string agg, bool masked)
    {
        if (f is null) return "count(*)";
        var x = f.Type == FieldType.Bool && agg is "sum" or "avg" ? $"({f.Sql})::int" : f.Sql;
        return agg switch
        {
            // counting a masked flag where it is «yes» would be its value, record by record: count where it is filled
            "count" when f.Type == FieldType.Bool && masked => $"count({f.Sql})",
            "count" when f.Type == FieldType.Bool => $"count(*) filter (where {f.Sql})",
            "count" when f.Type == FieldType.Multi => $"count(*) filter (where cardinality({f.Sql}) > 0)",
            "count" => $"count({x})",
            "count_distinct" => $"count(distinct {x})",
            "sum" => $"sum({x})",
            "avg" => $"avg({x})",
            "min" => $"min({x})",
            "max" => $"max({x})",
            "median" => $"percentile_cont(0.5) within group (order by ({x})::double precision)",
            "p90" => $"percentile_cont(0.9) within group (order by ({x})::double precision)",
            _ => throw new ArgumentException(agg),
        };
    }

    /// <summary>
    /// SQL of a validated spec. <paramref name="grandTotal"/> drops the dimensions (one row of totals over the same
    /// rows). <paramref name="sets"/> totals the same rows by some of the dimensions instead (their indexes; which rows take
    /// part stays the spec's, its sensitive-value rule included): one set groups by its dimensions alone, several make one
    /// query by those grouping sets over every dimension, each row telling its set by <see cref="CompiledQuery.GroupingIndex"/>
    /// — a list's (multi-valued) dimension, whose values multiply the rows, must then be in every set. The totals come
    /// widest first. <paramref name="period"/> is the resolved time range (or the previous period when comparing).
    /// <paramref name="page"/> is the page of a list (<see cref="QuerySpec.IsList"/>) to read; without one a list reads its
    /// first rows, as many as its limit or the most a query returns.
    /// </summary>
    public static CompiledQuery Compile(DatasetDef ds, QuerySpec spec, Scope scope, ConditionContext ctx, Period? period, int maxRows, bool grandTotal = false,
        IReadOnlyList<int[]>? sets = null, ListPage? page = null)
    {
        var ps = new SqlParams("q");
        ps.Merge(scope.Args);
        var select = new List<string>();
        var joins = new List<string>();
        var cols = new List<ResultColumn>();
        var masks = new List<(string Sql, string Key, int Dim)>();
        var exprs = new List<string>();
        var raw = spec.IsList;
        if (grandTotal) sets = [[]];
        if (sets is not null && (raw || sets.Count == 0)) throw new ArgumentException("totals need measures and a set", nameof(sets));
        if (page is not null && !raw) throw new ArgumentException("only a list is read a page at a time", nameof(page));
        // the dimensions selected (by their index in the spec): every one, or a single set's
        List<int> ids = sets is { Count: 1 } ? [.. sets[0].Distinct().Order()] : [.. Enumerable.Range(0, spec.Dimensions.Count)];
        var bySets = sets is { Count: > 1 };
        var (where, timeField, readableOnly) = Where(ds, spec, scope, ctx, period, ps);

        foreach (var i in ids)
        {
            var d = spec.Dimensions[i];
            var f = ds.Field(d.Field)!;
            var shown = Shown(f, scope, readableOnly);
            // a list's row is its record: a list field's values are one cell of it (labelled together), not a row each
            var cell = raw && f.Type == FieldType.Multi;
            string expr, mask;
            if (f.Type == FieldType.Multi && !cell)
            {
                // a row per value shown; a masked list is one mask, however many values it holds (the records list masks a list
                // whole, RecordSecurity.Mask): only the lists of the rows that show them are unnested
                if (shown is null)
                    joins.Add(f.ArrayIsJsonb ? $"left join lateral {f.ArraySql} mv{i} on true" : $"left join lateral unnest({f.ArraySql}) as mv{i}(v) on true");
                else if (shown != "false")
                    joins.Add($"left join lateral (select x.v from {(f.ArrayIsJsonb ? $"{f.ArraySql} x" : $"unnest({f.ArraySql}) as x(v)")} where {shown}) mv{i} on true");
                expr = $"mv{i}.v";
                mask = $"(case when cardinality({f.Sql}) > 0 then '{RecordSecurity.MaskAll}' end)";
            }
            else if (cell)
            {
                expr = f.Sql;
                mask = $"(case when cardinality({f.Sql}) > 0 then '{RecordSecurity.MaskAll}' end)";
            }
            else
            {
                expr = f.Sql;
                mask = $"rpt.mask(({expr})::text, {scope.MaskStyle(f)})";
            }
            // masking wins over a time bucket: a bucket of a masked date would be its value
            var bucket = shown is null ? d.Bucket : null;
            if (shown == "false") expr = mask;
            else if (shown is not null)
            {
                // the rows that show the value keep it as it is (its type, order and labels); the others show the mask, selected
                // apart and put in its place (ReportEngine) — a masked list has no value joined to it
                masks.Add(($"(case when {shown} then null else {mask} end)", $"d{i}", i));
                if (f.Type != FieldType.Multi || cell) expr = $"(case when {shown} then {expr} end)";
            }
            else if (bucket is { } b) expr = Buckets.Sql(b, expr);
            exprs.Add(expr);
            select.Add($"{expr} as d{i}");
            var type = bucket is not null ? "bucket" : Catalog.TypeName(f.Type == FieldType.Multi ? f.ElementType : f.Type);
            cols.Add(new ResultColumn
            {
                Key = $"d{i}", Label = DimensionLabel(f, d), Role = "dimension", Type = shown == "false" ? "text" : type, Field = f.Key, Bucket = bucket,
                Format = bucket is null && f.Type == FieldType.Number ? f.Format : null, Unit = bucket is null ? f.Unit : null, Masked = shown is not null, Def = f,
                Multi = cell,
            });
        }
        for (var j = 0; j < spec.Measures.Count; j++)
        {
            var m = spec.Measures[j];
            var f = ds.Field(m.Field);
            var masked = f is not null && Masked(f, scope);
            select.Add($"{MeasureSql(f, m.Agg, masked)} as m{j}");
            var format = MeasureFormat(f, m.Agg);
            cols.Add(new ResultColumn
            {
                Key = $"m{j}", Label = MeasureLabel(ds, f, m, masked), Role = "measure", Type = format == "date" ? "date" : "number", Field = f?.Key, Agg = m.Agg,
                Format = format, Unit = m.Agg is "count" or "count_distinct" || f?.Type == FieldType.Bool ? null : f?.Unit, Def = f,
            });
        }

        // the masks of the rows that do not show a dimension's value, after the columns (grouped and ordered with them)
        var firstMask = ids.Count + spec.Measures.Count + 1;
        var maskPositions = Enumerable.Range(firstMask, masks.Count).ToList();
        for (var k = 0; k < masks.Count; k++) select.Add($"{masks[k].Sql} as x{k}");
        // a single grouping's stages (process steps: how long after its case starts each comes, on average), for its funnel
        int? stageIndex = null;
        if (sets is null && !raw && ids.Count == 1 && cols[0] is { Bucket: null, Masked: false } && ds.Field(spec.Dimensions[0].Field)?.StageSql is { } stage)
        {
            stageIndex = select.Count;
            select.Add($"avg(({stage})::double precision) as st");
        }
        // which set a row of a query by grouping sets totals: a bit per dimension it totals over
        int? groupingIndex = null;
        if (bySets)
        {
            groupingIndex = select.Count;
            select.Add($"grouping({string.Join(", ", exprs)}) as g");
        }

        var sql = new StringBuilder("select ").Append(string.Join(", ", select))
            .Append(" from ").Append(ds.From);
        if (!string.IsNullOrEmpty(scope.Joins)) sql.Append(' ').Append(scope.Joins);
        foreach (var j in joins) sql.Append(' ').Append(j);
        sql.Append(" where ").Append(string.Join(" and ", where));
        if (!raw && ids.Count > 0)
        {
            // a dimension's mask is grouped with it (a set totalling over the dimension totals over its masks too)
            List<int> Positions(IEnumerable<int> dims) =>
                [.. dims.Select(i => ids.IndexOf(i) + 1).Concat(masks.Select((m, k) => (m.Dim, Pos: firstMask + k)).Where(x => dims.Contains(x.Dim)).Select(x => x.Pos)).Order()];
            sql.Append(" group by ").Append(bySets
                ? "grouping sets (" + string.Join(", ", sets!.Select(set => "(" + string.Join(", ", Positions(set)) + ")")) + ")"
                : string.Join(", ", Positions(ids)));
        }

        var limit = sets is not null ? (ids.Count == 0 ? 1 : maxRows)
            : raw ? Math.Clamp(page?.Size ?? spec.Limit ?? maxRows, 1, maxRows)
            : Math.Clamp(spec.Limit ?? (ids.Count == 0 ? 1 : 1000), 1, maxRows);
        if (sets is not null && ids.Count > 0)
        {
            // totals: the widest first (the grand total heads a query by grouping sets), then by the groupings
            var order = new List<string>();
            if (groupingIndex is int gi) order.Add($"{gi + 1} desc");
            order.AddRange(Enumerable.Range(1, ids.Count).Concat(maskPositions).Select(p => $"{p} asc nulls last"));
            sql.Append(" order by ").Append(string.Join(", ", order));
        }
        else if (sets is null && ids.Count > 0)
        {
            var dims = spec.Dimensions;
            var order = new List<string>();
            var used = new HashSet<int>();
            foreach (var s in spec.Sort)
                if (SortPosition(spec, s.By) is int pos && used.Add(pos)) order.Add($"{pos} {(s.Dir == "asc" ? "asc" : "desc")} nulls last");
            if (order.Count == 0)
            {
                var timeDims = dims.Select((d, i) => (d, i)).Where(x => x.d.Bucket is not null).Select(x => x.i).ToList();
                if (!raw && timeDims.Count == 0 && spec.Measures.Count > 0) { order.Add($"{dims.Count + 1} desc nulls last"); used.Add(dims.Count + 1); }
                if (raw && timeDims.Count == 0 && dims.FindIndex(d => ds.Field(d.Field)?.IsTime == true) is var ti and >= 0) { order.Add($"{ti + 1} desc nulls last"); used.Add(ti + 1); }
                foreach (var i in timeDims) if (used.Add(i + 1)) order.Add($"{i + 1} asc nulls last");
            }
            for (var i = 0; i < dims.Count; i++) if (used.Add(i + 1)) order.Add($"{i + 1} asc nulls last");
            order.AddRange(maskPositions.Select(p => $"{p} asc nulls last"));
            sql.Append(" order by ").Append(string.Join(", ", order));
        }
        sql.Append(" limit ").Append(limit + 1);
        // a page further down a list: its order is every column's, so the pages neither repeat nor skip a row that differs
        if (page is { Offset: > 0 } p) sql.Append(" offset ").Append(p.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new CompiledQuery
        {
            Sql = sql.ToString(), Params = ps, Columns = cols, Limit = limit, Masks = masks.Select((m, k) => (firstMask - 1 + k, m.Key)).ToList(),
            StageIndex = stageIndex, Dimensions = ids, GroupingIndex = groupingIndex,
        };
    }

    /// <summary>The number of rows a list reads (of every page), under the same scope, filters, period and sensitive-value rule
    /// as <see cref="Compile"/>: one row, one column.</summary>
    public static CompiledQuery CompileCount(DatasetDef ds, QuerySpec spec, Scope scope, ConditionContext ctx, Period? period)
    {
        if (!spec.IsList) throw new ArgumentException("only a list is counted", nameof(spec));
        var ps = new SqlParams("q");
        ps.Merge(scope.Args);
        var (where, _, _) = Where(ds, spec, scope, ctx, period, ps);
        var sql = new StringBuilder("select count(*) as n from ").Append(ds.From);
        if (!string.IsNullOrEmpty(scope.Joins)) sql.Append(' ').Append(scope.Joins);
        sql.Append(" where ").Append(string.Join(" and ", where));
        return new CompiledQuery
        {
            Sql = sql.ToString(), Params = ps, Limit = 1,
            Columns = [new ResultColumn { Key = "n", Label = $"تعداد {ds.Noun}", Role = "measure", Type = "number", Agg = "count", Format = "integer" }],
        };
    }

    /// <summary>The rows a spec reads, as SQL conditions: the dataset's row scope, the filters (no masked or unfilterable field),
    /// the period on the time field and — where sensitive values decide the result (<see cref="BySensitive"/>) — only the rows
    /// whose sensitive values the person reads.</summary>
    private static (List<string> Where, FieldDef? TimeField, bool ReadableOnly) Where(DatasetDef ds, QuerySpec spec, Scope scope, ConditionContext ctx,
        Period? period, SqlParams ps)
    {
        FieldDef? timeField = null;
        if (period is not null)
        {
            timeField = ds.Field(spec.TimeRange?.Field ?? ds.DefaultTime) ?? throw ApiException.BadRequest("فیلد بازهٔ زمانی پیدا نشد.");
            if (Masked(timeField, scope)) throw ApiException.BadRequest($"«{timeField.Label}» محرمانه است؛ بازهٔ زمانی بر اساس آن ممکن نیست.");
        }
        // rows whose sensitive values the person may not read take no part where sensitive values decide the result
        var readableOnly = scope.ViewSensitive && scope.SensitiveRows is not null && BySensitive(ds, spec, scope, timeField);
        var where = new List<string> { "(" + scope.Predicate + ")" };
        if (spec.Filters is not null && !Condition.IsEmpty(spec.Filters))
        {
            var dp = new DynamicParameters();
            var compiler = new ConditionSql(name => ds.Field(name) is { } f && f.Filterable && !Masked(f, scope) ? (f.Sql, f.Kind) : null, ctx, dp, "qf");
            where.Add(compiler.Compile(spec.Filters));
            ps.Merge(dp);
        }
        if (period is not null && timeField is not null)
            where.Add($"({timeField.Sql}) >= {ps.Add(period.From)} and ({timeField.Sql}) < {ps.Add(period.To)}");
        if (readableOnly) where.Add($"({scope.SensitiveRows})");
        return (where, timeField, readableOnly);
    }
}
