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
    /// <summary>A condition on the measures' values (the shared condition language, its fields the measure keys m0, m1 …): the
    /// groups the report lists («شعبه‌هایی با بیش از ۱۰ درخواست»). It chooses rows as a limit does — grand totals, subtotals,
    /// shares and running totals stay those of every group the spec reads.</summary>
    public JsonNode? Having { get; set; }
    /// <summary>The fields a click on a group drills into, in order («مسیر جزئیات»: شعبه ← نوع وام ← نتیجه): the next one after the
    /// clicked grouping's field becomes the grouping, the clicked value a filter (a time grouping drills into its finer bucket first,
    /// an org unit into the units under it). Checked like dimensions; it changes no result.</summary>
    public List<string>? Drill { get; set; }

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
    /// <summary>Of an org-unit field: the unit (its id) whose tree the grouping opens — each row grouped by the unit directly under
    /// it that its own unit is in (the unit itself for its own rows), rows outside its tree left out (a drill into a unit). A list's
    /// column keeps each row's own unit: its rows are those of the unit's tree.</summary>
    public string? Under { get; set; }
}

/// <summary>
/// A measure: an aggregation of a field (or of the rows), optionally of the rows that meet its own <see cref="Filter"/> («تعداد
/// وام‌های تأییدشده»), shown as it is or as its share of every group's total or its running total (<see cref="Window"/>); or a
/// <see cref="Formula"/> over the report's other measures (<see cref="Agg"/> «formula»).
/// </summary>
public sealed class MeasureSpec
{
    public string? Field { get; set; }
    public string Agg { get; set; } = "count";
    public string? Label { get; set; }
    /// <summary>A condition (the shared condition language) the rows this measure aggregates meet, besides the report's filters:
    /// <c>agg(…) filter (where …)</c>, under the same rules as filters (no masked or unfilterable field).</summary>
    public JsonNode? Filter { get; set; }
    /// <summary>Of a formula measure: arithmetic over the other measures (m0, m1 …), numbers, + - * / and parentheses
    /// (<see cref="Reports.Formula"/>).</summary>
    public string? Formula { get; set; }
    /// <summary>percent_of_total (the group's share of the total of every group) | cumulative (the running total along the
    /// report's time grouping); of a count or a sum.</summary>
    public string? Window { get; set; }
    /// <summary>How a formula's value reads: integer | decimal | percent (a ratio, 0..1) | currency.</summary>
    public string? Format { get; set; }

    [JsonIgnore] public bool IsFormula => Agg == Aggregations.Formula;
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
    /// <summary>A formula measure's «aggregation» (<see cref="MeasureSpec.Formula"/>).</summary>
    public const string Formula = "formula";
    public static readonly string[] Windows = ["percent_of_total", "cumulative"];
    /// <summary>How a formula's value may read.</summary>
    public static readonly string[] FormulaFormats = ["integer", "decimal", "percent", "currency"];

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

    /// <summary>A measure column's values of groups add up to its total: a count or a sum as it is, or the shares of the total (they
    /// add up to the whole); not a running total or a formula.</summary>
    public static bool Additive(ResultColumn m) => m.Window is null ? Additive(m.Agg ?? "") : m.Window == "percent_of_total";

    public static string WindowName(string window) => window switch { "percent_of_total" => "سهم از کل", "cumulative" => "تجمعی", _ => window };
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
    /// <summary>A column whose field the person reads on some rows only (<see cref="Scope.Withheld"/>: a form's case columns where the
    /// case is not theirs to see): those rows show its mask, the others its values, which filter and drill like any other.</summary>
    public bool Withheld { get; init; }
    /// <summary>A list's column of a list field: each row's values in one cell (an array, labelled together).</summary>
    public bool Multi { get; init; }
    /// <summary>A measure shown as its share of the total or its running total (<see cref="MeasureSpec.Window"/>).</summary>
    public string? Window { get; init; }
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
    /// <summary>The most fields a drill order («مسیر جزئیات») has.</summary>
    public const int MaxDrill = 8;
    public const int MaxColumns = 20;
    public static readonly string[] CompareModes = ["previous_period", "previous_year"];

    /// <summary>Whether a field is masked for the person on every row — sensitive without «دیدن داده‌های حساس», or withheld from every
    /// row (<see cref="Scope.Withheld"/>: a form's case columns for someone who may see no case) —, so counted only: never filtered,
    /// bucketed, summed or a time range.</summary>
    public static bool Masked(FieldDef f, Scope s) => f.Sensitive && !s.ViewSensitive || s.Withheld.TryGetValue(f.Key, out var w) && w.Rows == "false";

    /// <summary>
    /// Whether values of a field sensitive on some rows (<see cref="Scope.Secret"/>) decide a spec's result — which rows
    /// match (a filter, the time range, an org unit opened: the rows of its tree), their groups (a dimension of an aggregated
    /// report, a time bucket), their order (a sort, and with a limit which rows are listed) or a figure (an aggregate other than
    /// counting where it is filled) — as the records list's rule reads it ("when sensitive values decide a filter, sort or
    /// group, only records whose sensitive values the person may read take part"). Values a listing only shows are masked row
    /// by row instead.
    /// </summary>
    public static bool BySensitive(DatasetDef ds, QuerySpec spec, Scope scope, FieldDef? timeField)
    {
        bool Secret(string? key) => ds.Field(key) is { } f && scope.Secret(f);
        var raw = spec.Measures.Count == 0;
        // a list's column only shows its values, unless they are bucketed or its unit is opened (a list keeps to the unit's tree)
        return spec.Dimensions.Any(d => Secret(d.Field) && (!raw || d.Bucket is not null || d.Under is not null))
            || spec.Measures.Any(m => ds.Field(m.Field) is { } f && scope.Secret(f) && !(m.Agg == "count" && f.Type != FieldType.Bool))
            || ConditionFields(spec).Any(Secret)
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
            if (d.Under is not null)
            {
                // the units under one are (part of) the value of a masked unit; a list keeps each row's own unit in its column, its
                // rows those of the unit's tree
                if (f.Type != FieldType.Unit) e.Add($"زیرواحدها فقط برای گروه‌بندی بر اساس واحد سازمانی است («{f.Label}»).");
                else if (Masked(f, scope)) e.Add($"«{f.Label}» محرمانه است؛ زیرواحدهای آن را نمی‌توان گشود.");
                else if (!Guid.TryParse(d.Under, out _)) e.Add("واحد سازمانی برای گشودن زیرواحدها درست نیست.");
            }
        }
        foreach (var key in spec.Drill ?? [])
            if (ds.Field(key) is not { } f) e.Add($"فیلد «{key}» در مسیر جزئیات در «{ds.Label}» وجود ندارد.");
            else if (!f.Dimension && !f.IsTime) e.Add($"«{f.Label}» برای گروه‌بندی مناسب نیست و در مسیر جزئیات نمی‌آید.");
            else if (Masked(f, scope)) e.Add($"«{f.Label}» محرمانه است و در مسیر جزئیات نمی‌آید.");
        if (spec.Drill is { Count: > MaxDrill }) e.Add($"مسیر جزئیات حداکثر {Periods.Fa(MaxDrill)} فیلد دارد.");
        // a list's row holds a list field's values in one cell; a group is one value of it
        if (!raw && multi > 1) e.Add("فقط یک فیلد چندمقداری را می‌توان بُعد کرد.");
        var formulas = new Dictionary<int, FormulaNode>();
        for (var j = 0; j < spec.Measures.Count; j++)
        {
            var m = spec.Measures[j];
            var key = $"m{j}";
            if (m.IsFormula)
            {
                // a formula reads other measures: a field, a condition or a share of its own would be theirs
                if (!string.IsNullOrEmpty(m.Field) || !Condition.IsEmpty(m.Filter) || m.Window is not null)
                    e.Add($"سنجهٔ فرمولی ({key}) فیلد، شرط یا نمایش سهم و تجمعی ندارد؛ آن‌ها را روی سنجه‌هایی بگذارید که فرمول به کار می‌برد.");
                if (m.Format is not null && !Aggregations.FormulaFormats.Contains(m.Format)) e.Add($"قالب «{m.Format}» برای فرمول ({key}) شناخته نیست.");
                try { formulas[j] = Formula.Parse(m.Formula); }
                catch (FormulaException x) { e.Add($"فرمول {key}: {x.Message}"); }
                continue;
            }
            if (!string.IsNullOrEmpty(m.Formula)) e.Add($"فرمول فقط برای سنجهٔ فرمولی است ({key}).");
            if (!Aggregations.All.Contains(m.Agg)) { e.Add($"تجمیع «{m.Agg}» شناخته نیست."); continue; }
            if (m.Window is { } w)
            {
                if (!Aggregations.Windows.Contains(w)) e.Add($"نمایش «{w}» شناخته نیست.");
                else if (m.Agg is not ("count" or "sum")) e.Add($"«{Aggregations.WindowName(w)}» فقط برای تعداد و مجموع است ({key}).");
                else if (raw || spec.Dimensions.Count == 0) e.Add($"«{Aggregations.WindowName(w)}» به تفکیک نیاز دارد ({key}).");
                else if (w == "cumulative" && !spec.Dimensions.Any(d => Buckets.IsContinuous(d.Bucket)))
                    e.Add($"جمع تجمعی ({key}) به یک تفکیک زمانی پیوسته (روز، هفته، ماه، فصل یا سال) نیاز دارد.");
            }
            if (!Condition.IsEmpty(m.Filter))
                foreach (var msg in ConditionErrors(ds, m.Filter, scope)) e.Add($"شرط سنجهٔ {key}: {msg}");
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
        foreach (var (j, node) in formulas)
            foreach (var i in Formula.Refs(node))
            {
                if (i == j) e.Add($"فرمول m{j} نمی‌تواند خودش را به کار ببرد.");
                else if (i >= spec.Measures.Count) e.Add($"فرمول m{j} سنجهٔ m{i} را به کار برده که در گزارش نیست.");
                else if (spec.Measures[i].Window is not null) e.Add($"فرمول m{j} نمی‌تواند سنجهٔ سهم از کل یا تجمعی (m{i}) را به کار ببرد.");
                else if (!spec.Measures[i].IsFormula && MeasureFormat(ds.Field(spec.Measures[i].Field), spec.Measures[i].Agg) == "date")
                    e.Add($"فرمول m{j} فقط سنجه‌های عددی را می‌پذیرد؛ m{i} یک تاریخ است.");
            }
        if (formulas.Count > 0 && FormulaCycle(spec, formulas) is int c) e.Add($"فرمول m{c} از راه فرمول‌های دیگر به خودش می‌رسد.");
        if (!Condition.IsEmpty(spec.Filters)) e.AddRange(ConditionErrors(ds, spec.Filters, scope).Where(msg => !e.Contains(msg)));
        if (!Condition.IsEmpty(spec.Having))
        {
            if (raw || spec.Dimensions.Count == 0) e.Add("شرط روی سنجه‌ها گروه‌های گزارشی با تفکیک را برمی‌گزیند؛ این گزارش تفکیکی ندارد.");
            else
            {
                e.AddRange(Condition.Validate(spec.Having, name => name.StartsWith("user.", StringComparison.Ordinal) || name.StartsWith("env.", StringComparison.Ordinal)
                    || MeasureIndex(spec, name) is not null));
                foreach (var leaf in FilterLeaves(spec.Having))
                    if (leaf.Str("op") is { } op && !HavingOperators.Contains(op))
                        e.Add($"در شرط سنجه‌ها «{op}» به کار نمی‌رود؛ مقایسه (برابر، بیشتر، کمتر، بین) یا خالی بودن را به کار ببرید.");
            }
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

    /// <summary>What is wrong with a condition on the dataset's rows (the report's filters, a measure's own): an unknown field, a
    /// masked or unfilterable one, an operator that cannot apply.</summary>
    private static List<string> ConditionErrors(DatasetDef ds, JsonNode? cond, Scope scope)
    {
        var e = new List<string>();
        foreach (var msg in Condition.Validate(cond, name =>
                 name.StartsWith("user.", StringComparison.Ordinal) || name.StartsWith("env.", StringComparison.Ordinal) || ds.Field(name) is not null))
            e.Add(msg);
        foreach (var name in FilterFields(cond))
            if (ds.Field(name) is { } f && (Masked(f, scope) || !f.Filterable))
                e.Add(Masked(f, scope) ? $"فیلتر روی فیلد محرمانهٔ «{f.Label}» مجاز نیست." : $"«{f.Label}» قابل فیلتر نیست.");
        foreach (var leaf in FilterLeaves(cond))
            if (ds.Field(leaf.Str("field")) is { } f && OperatorError(f, leaf.Str("op") ?? "eq") is { } msg && !e.Contains(msg))
                e.Add(msg);
        return e;
    }

    /// <summary>Operators of a condition on measures' values (<see cref="QuerySpec.Having"/>).</summary>
    public static readonly string[] HavingOperators = ["eq", "ne", "gt", "gte", "lt", "lte", "between", "empty", "notEmpty"];

    /// <summary>The index of a measure key («m1» → 1) of the spec, or null.</summary>
    public static int? MeasureIndex(QuerySpec spec, string? key) =>
        key is { Length: >= 2 } && key[0] == 'm' && int.TryParse(key.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var i)
        && i < spec.Measures.Count && key == $"m{i}" ? i : null;

    /// <summary>A formula measure that reaches itself through other formulas, or null.</summary>
    private static int? FormulaCycle(QuerySpec spec, IReadOnlyDictionary<int, FormulaNode> formulas)
    {
        var state = new Dictionary<int, int>(); // 1 visiting, 2 done
        int? Visit(int j)
        {
            if (state.TryGetValue(j, out var st)) return st == 1 ? j : null;
            state[j] = 1;
            foreach (var i in Formula.Refs(formulas[j]))
                if (i != j && formulas.ContainsKey(i) && Visit(i) is int c) return c;
            state[j] = 2;
            return null;
        }
        foreach (var j in formulas.Keys)
            if (Visit(j) is int c) return c;
        return null;
    }

    /// <summary>The formulas of a spec's formula measures (a validated spec's), by measure index.</summary>
    public static Dictionary<int, FormulaNode> Formulas(QuerySpec spec)
    {
        var d = new Dictionary<int, FormulaNode>();
        for (var j = 0; j < spec.Measures.Count; j++)
            if (spec.Measures[j].IsFormula)
                try { d[j] = Formula.Parse(spec.Measures[j].Formula); }
                catch (FormulaException) { }
        return d;
    }

    /// <summary>Every field name a condition refers to.</summary>
    public static IEnumerable<string> FilterFields(JsonNode? c) => FilterLeaves(c).Select(l => l.Str("field")!);

    /// <summary>Every field name the conditions choosing a spec's rows refer to: its filters' (its RQL's too, once merged into them)
    /// and each measure's own condition's (which rows that measure aggregates).</summary>
    public static IEnumerable<string> ConditionFields(QuerySpec spec) =>
        FilterFields(spec.Filters).Concat(spec.Measures.SelectMany(m => FilterFields(m.Filter)));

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

    /// <summary>A measure's label: its own, else what it aggregates («مجموع مبلغ وام»), of the rows its condition keeps («… (نتیجه
    /// بررسی: تأیید شده)») and how it is shown («… (سهم از کل)»); a formula's, its measures' labels with its arithmetic (of
    /// <paramref name="spec"/>'s measures).</summary>
    public static string MeasureLabel(DatasetDef ds, FieldDef? f, MeasureSpec m, bool masked = false, QuerySpec? spec = null)
    {
        if (!string.IsNullOrWhiteSpace(m.Label)) return m.Label!;
        if (m.IsFormula)
        {
            FormulaNode node;
            try { node = Formula.Parse(m.Formula); }
            catch (FormulaException) { return "فرمول"; }
            // each measure it reads by its own label (a formula it reads by its key: no label is built from another formula)
            string Name(int i) => spec is not null && i < spec.Measures.Count && spec.Measures[i] is { IsFormula: false } x
                ? $"«{MeasureLabel(ds, ds.Field(x.Field), x)}»"
                : spec?.Measures.ElementAtOrDefault(i)?.Label is { Length: > 0 } own ? $"«{own}»" : $"m{i}";
            return Formula.Text(node, Name, pretty: true);
        }
        var label = f is null ? $"تعداد {ds.Noun}" : m.Agg switch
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
        if (!Condition.IsEmpty(m.Filter) && NlService.ConditionText(ds, m.Filter) is { Length: > 0 } cond)
            label += $" ({(cond.Length > 80 ? cond[..80] + "…" : cond)})";
        if (m.Window is { } w && Aggregations.Windows.Contains(w)) label += $" ({Aggregations.WindowName(w)})";
        return label;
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

    /// <summary>An aggregate of a field (or of the rows), of the rows that meet <paramref name="filter"/> too when given (a measure's own
    /// condition, compiled SQL).</summary>
    private static string MeasureSql(FieldDef? f, string agg, bool masked, string? filter = null)
    {
        string Of(string? own) => own is null && filter is null ? ""
            : $" filter (where {string.Join(" and ", new[] { own, filter is null ? null : $"({filter})" }.OfType<string>())})";
        if (f is null) return $"count(*){Of(null)}";
        var x = f.Type == FieldType.Bool && agg is "sum" or "avg" ? $"({f.Sql})::int" : f.Sql;
        return agg switch
        {
            // counting a masked flag where it is «yes» would be its value, record by record: count where it is filled
            "count" when f.Type == FieldType.Bool && masked => $"count({f.Sql}){Of(null)}",
            "count" when f.Type == FieldType.Bool => $"count(*){Of($"({f.Sql})")}",
            "count" when f.Type == FieldType.Multi => $"count(*){Of($"(cardinality({f.Sql}) > 0)")}",
            "count" => $"count({x}){Of(null)}",
            "count_distinct" => $"count(distinct {x}){Of(null)}",
            "sum" => $"sum({x}){Of(null)}",
            "avg" => $"avg({x}){Of(null)}",
            "min" => $"min({x}){Of(null)}",
            "max" => $"max({x}){Of(null)}",
            "median" => $"percentile_cont(0.5) within group (order by ({x})::double precision){Of(null)}",
            "p90" => $"percentile_cont(0.9) within group (order by ({x})::double precision){Of(null)}",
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
        // the dimensions grouped by a continuous time bucket (a running total runs along them)
        var alongTime = new List<int>();

        foreach (var i in ids)
        {
            var d = spec.Dimensions[i];
            var f = ds.Field(d.Field)!;
            // a field withheld from some rows (a form's case columns, Scope.Withheld) reads as empty on them already (Scope.Read): its
            // value needs no guard of its own (nor loses its bucket), only its mask is selected apart
            var withheld = scope.Withheld.GetValueOrDefault(f.Key);
            var shown = withheld?.Rows ?? Shown(f, scope, readableOnly);
            var guarded = withheld is null || shown == "false" ? shown : null;
            // a list's row is its record: a list field's values are one cell of it (labelled together), not a row each
            var cell = raw && f.Type == FieldType.Multi;
            string expr, mask;
            if (f.Type == FieldType.Multi && !cell)
            {
                // a row per value shown; a masked list is one mask, however many values it holds (the records list masks a list
                // whole, RecordSecurity.Mask): only the lists of the rows that show them are unnested
                if (guarded is null)
                    joins.Add(f.ArrayIsJsonb ? $"left join lateral {f.ArraySql} mv{i} on true" : $"left join lateral unnest({f.ArraySql}) as mv{i}(v) on true");
                else if (guarded != "false")
                    joins.Add($"left join lateral (select x.v from {(f.ArrayIsJsonb ? $"{f.ArraySql} x" : $"unnest({f.ArraySql}) as x(v)")} where {guarded}) mv{i} on true");
                expr = $"mv{i}.v";
                mask = withheld?.Mask ?? $"(case when cardinality({f.Sql}) > 0 then '{RecordSecurity.MaskAll}' end)";
            }
            else if (cell)
            {
                expr = f.Sql;
                mask = withheld?.Mask ?? $"(case when cardinality({f.Sql}) > 0 then '{RecordSecurity.MaskAll}' end)";
            }
            else
            {
                expr = f.Sql;
                mask = withheld?.Mask ?? $"rpt.mask(({expr})::text, {scope.MaskStyle(f)})";
                // the unit directly under the one opened (the unit itself for its own rows), along the unit's path from the root (a
                // list shows each row's own)
                if (!raw && d.Under is not null && Guid.TryParse(d.Under, out var under) && f.Type == FieldType.Unit && guarded is null)
                {
                    var u = ps.Add(under);
                    expr = $"(select coalesce(ou.path[array_position(ou.path, {u}::uuid) + 1], {u}::uuid) from iam.org_units ou where ou.id::text = ({f.Sql})::text)";
                }
            }
            // masking wins over a time bucket: a bucket of a masked date would be its value
            var bucket = guarded is null ? d.Bucket : null;
            if (Buckets.IsContinuous(bucket)) alongTime.Add(i);
            if (bucket is { } b) expr = Buckets.Sql(b, expr);
            if (shown == "false") expr = mask;
            else if (shown is not null)
            {
                // the rows that show the value keep it as it is (its type, order and labels); the others show the mask, selected
                // apart and put in its place (ReportEngine) — a masked list has no value joined to it
                masks.Add(($"(case when {shown} then null else {mask} end)", $"d{i}", i));
                if (guarded is not null && (f.Type != FieldType.Multi || cell)) expr = $"(case when {shown} then {expr} end)";
            }
            exprs.Add(expr);
            select.Add($"{expr} as d{i}");
            var type = bucket is not null ? "bucket" : Catalog.TypeName(f.Type == FieldType.Multi ? f.ElementType : f.Type);
            cols.Add(new ResultColumn
            {
                Key = $"d{i}", Label = DimensionLabel(f, d), Role = "dimension", Type = shown == "false" ? "text" : type, Field = f.Key, Bucket = bucket,
                Format = bucket is null && f.Type == FieldType.Number ? f.Format : null, Unit = bucket is null ? f.Unit : null, Masked = guarded is not null, Def = f,
                Withheld = withheld is not null && shown != "false", Multi = cell,
            });
        }
        // each measure's aggregate — of the rows its own condition keeps (a filtered aggregate) —, a formula's over theirs
        var formulas = Formulas(spec);
        var aggregates = new string?[spec.Measures.Count];
        string Aggregate(int j)
        {
            if (aggregates[j] is { } done) return done;
            var m = spec.Measures[j];
            if (formulas.TryGetValue(j, out var node)) return aggregates[j] = Formula.Sql(node, Aggregate, ps);
            var f = ds.Field(m.Field);
            string? own = null;
            if (!Condition.IsEmpty(m.Filter))
            {
                var dp = new DynamicParameters();
                // the same fields as the report's filters: never a masked or unfilterable one (validation refuses them; here they hold for no row)
                var compiler = new ConditionSql(name => ds.Field(name) is { } x && x.Filterable && !Masked(x, scope) ? (x.Sql, x.Kind) : null, ctx, dp, $"qm{j}_");
                own = compiler.Compile(m.Filter);
                ps.Merge(dp);
            }
            return aggregates[j] = MeasureSql(f, m.Agg, f is not null && Masked(f, scope), own);
        }
        // a share or a running total is over the groups of one set (a query by grouping sets has several): a running total along
        // the time groupings, apart for each value of the others (and their masks)
        string Over(bool running)
        {
            var partition = new List<string>();
            if (bySets) partition.Add($"grouping({string.Join(", ", exprs)})");
            var order = new List<string>();
            if (running)
                foreach (var i in ids)
                {
                    var k = ids.IndexOf(i);
                    if (alongTime.Contains(i)) { order.Add($"{exprs[k]} asc"); continue; }
                    partition.Add(exprs[k]);
                    partition.AddRange(masks.Where(x => x.Dim == i).Select(x => x.Sql));
                }
            var parts = new List<string>();
            if (partition.Count > 0) parts.Add("partition by " + string.Join(", ", partition));
            if (order.Count > 0) parts.Add("order by " + string.Join(", ", order));
            return string.Join(" ", parts);
        }
        for (var j = 0; j < spec.Measures.Count; j++)
        {
            var m = spec.Measures[j];
            var f = m.IsFormula ? null : ds.Field(m.Field);
            var masked = f is not null && Masked(f, scope);
            // a ratio's digits stop at ten places (a decimal reads at most 28: a small share of a large total has more)
            var expr = m.Window switch
            {
                // the group's part of every group's total (none when the total is zero)
                "percent_of_total" => $"round(({Aggregate(j)})::numeric / nullif(sum(({Aggregate(j)})::numeric) over ({Over(false)}), 0), 10)",
                "cumulative" => $"sum(({Aggregate(j)})::numeric) over ({Over(true)})",
                _ when m.IsFormula => $"round({Aggregate(j)}, 10)",
                _ => Aggregate(j),
            };
            select.Add($"{expr} as m{j}");
            var format = m.IsFormula ? m.Format ?? "decimal" : m.Window == "percent_of_total" ? "percent" : MeasureFormat(f, m.Agg);
            // an amount a formula works out is in the currency of the amounts it reads
            var unit = m.IsFormula
                ? format == "currency" && formulas.TryGetValue(j, out var node)
                    ? Formula.Refs(node).Where(i => i < spec.Measures.Count && !spec.Measures[i].IsFormula).Select(i => ds.Field(spec.Measures[i].Field))
                        .FirstOrDefault(x => x?.Format == "currency")?.Unit
                    : null
                : m.Window == "percent_of_total" || m.Agg is "count" or "count_distinct" || f?.Type == FieldType.Bool ? null : f?.Unit;
            cols.Add(new ResultColumn
            {
                Key = $"m{j}", Label = MeasureLabel(ds, f, m, masked, spec), Role = "measure", Type = format == "date" ? "date" : "number", Field = f?.Key, Agg = m.Agg,
                Format = format, Unit = unit, Def = f, Window = m.Window,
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
        if (!raw && sets is null && !Condition.IsEmpty(spec.Having))
        {
            // the groups the report lists: those whose measures meet the condition, chosen after every group's shares and running
            // totals are known (the query's own columns, m0 …, by name)
            var dp = new DynamicParameters();
            var having = new ConditionSql(name => MeasureIndex(spec, name) is int j ? ($"h.m{j}", cols[ids.Count + j].Type == "date" ? FieldKind.Date : FieldKind.Number) : null,
                ctx, dp, "qh").Compile(spec.Having);
            ps.Merge(dp);
            sql.Insert(0, "select * from (").Append(") h where ").Append(having);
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
        // an org unit opened (DimensionSpec.Under): the rows of its tree only
        foreach (var d in spec.Dimensions)
            if (d.Under is not null && Guid.TryParse(d.Under, out var root) && ds.Field(d.Field) is { Type: FieldType.Unit } uf && !Masked(uf, scope))
                where.Add($"exists (select 1 from iam.org_units ou where ou.id::text = ({uf.Sql})::text and {ps.Add(root)}::uuid = any(ou.path))");
        if (readableOnly) where.Add($"({scope.SensitiveRows})");
        return (where, timeField, readableOnly);
    }
}
