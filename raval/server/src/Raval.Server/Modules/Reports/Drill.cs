using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Reports;

/// <summary>
/// Where the rows behind a report — a drilled group's — are listed: <c>records</c> (a form's records list) or <c>cases</c> (the cases
/// list) at <see cref="Path"/> with <see cref="Rql"/>, the report's rows said in that list's own RQL, so that the list shows them under
/// its own row security; or <c>list</c>, the report's own list of the rows («فهرست», the dataset's row security) where no module
/// list can say them (another dataset, a field that list does not know, an org unit opened).
/// </summary>
public sealed record DrillTarget(string Target, string? Path, string? Rql);

public sealed class DrillService(ReportEngine engine, FormStore forms, RecordQuery records)
{
    public const string Records = "records";
    public const string Cases = "cases";
    public const string List = "list";

    /// <summary>The list that shows a spec's rows (its filters, RQL and period — a drill's group among them) to <paramref name="who"/>.</summary>
    public async Task<DrillTarget> Through(UserContext who, QuerySpec spec, CancellationToken ct = default)
    {
        var sc = engine.Context(who);
        var (ds, scope) = await engine.Resolve(sc, spec.Dataset, ct);
        var rows = await ReportEngine.WithRql(sc, spec, ds, scope, ct);
        // checked as any report of theirs: unknown, masked and hidden fields are refused here too
        QueryCompiler.Validate(ds, rows, scope, int.MaxValue);
        // an org unit opened is no condition either list reads
        if (rows.Dimensions.Any(d => d.Under is not null)) return new DrillTarget(List, null, null);
        var condition = Condition(ds, rows, sc.NowUtc);
        if (ds.FormId is { } formId)
        {
            var form = await forms.Require(formId, ct);
            var fields = await records.RqlFields(who, form, ct);
            var named = condition is null ? null : Named(condition.DeepClone(), ds.RqlNames);
            if (named is null || Fields(named).All(k => fields.Any(f => f.Key == k && f.Filterable)))
                return new DrillTarget(Records, $"/forms/{formId}/records", Rql.Format(named, null, fields, new RqlFormatOptions { UseKeys = true }));
            return new DrillTarget(List, null, null);
        }
        if (ds.Key == "instances")
        {
            var fields = RqlFilter.Fields(ds, scope);
            if (condition is null || Fields(condition).All(k => fields.Any(f => f.Key == k && f.Filterable)))
                return new DrillTarget(Cases, "/cases", Rql.Format(condition, null, fields, new RqlFormatOptions { UseKeys = true }));
        }
        return new DrillTarget(List, null, null);
    }

    /// <summary>The rows of a spec as one condition on its dataset's fields: its filters, the rows its measures count
    /// (<see cref="MeasureRows"/>) and its period on its time field (from the first instant, before the last — written back as
    /// Tehran days where they start one).</summary>
    public static JsonNode? Condition(DatasetDef ds, QuerySpec spec, DateTime nowUtc)
    {
        var parts = new JsonArray();
        if (!Raval.Core.Conditions.Condition.IsEmpty(spec.Filters)) parts.Add(spec.Filters!.DeepClone());
        if (MeasureRows(spec) is { } counted) parts.Add(counted);
        if (Periods.Resolve(spec.TimeRange, nowUtc) is { } period && (spec.TimeRange?.Field ?? ds.DefaultTime) is { } time)
        {
            parts.Add(new JsonObject { ["field"] = time, ["op"] = "gte", ["value"] = Instant(period.From) });
            parts.Add(new JsonObject { ["field"] = time, ["op"] = "lt", ["value"] = Instant(period.To) });
        }
        return parts.Count switch { 0 => null, 1 => parts[0]!.DeepClone(), _ => new JsonObject { ["all"] = parts } };
    }

    /// <summary>
    /// The rows a spec's measures count beyond its filters, as a condition: a measure's own (<see cref="MeasureSpec.Filter"/>) — the
    /// one every measure shares, else any of theirs (a row one of them counts) —, or null when a measure counts every row (one
    /// without a condition; a formula works out its measures'). web <c>drill.ts</c> (<c>measureRows</c>) says them alike.
    /// </summary>
    public static JsonNode? MeasureRows(QuerySpec spec)
    {
        var own = new List<JsonNode>();
        foreach (var m in spec.Measures)
        {
            if (m.IsFormula) continue;
            if (Raval.Core.Conditions.Condition.IsEmpty(m.Filter)) return null;
            if (!own.Any(c => JsonNode.DeepEquals(c, m.Filter))) own.Add(m.Filter!.DeepClone());
        }
        return own.Count switch { 0 => null, 1 => own[0], _ => new JsonObject { ["any"] = new JsonArray([.. own]) } };
    }

    private static string Instant(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The fields a condition names.</summary>
    private static IEnumerable<string> Fields(JsonNode? c) => QueryCompiler.FilterFields(c);

    /// <summary>A condition on the dataset's keys with the names its module's list gives them ($createdAt …).</summary>
    private static JsonNode Named(JsonNode node, IReadOnlyDictionary<string, string> names)
    {
        switch (node)
        {
            case JsonArray a:
                foreach (var x in a) if (x is not null) Named(x, names);
                break;
            case JsonObject o:
                if (o["field"] is JsonValue v && v.TryGetValue<string>(out var f) && names.TryGetValue(f, out var name)) o["field"] = name;
                foreach (var group in new[] { "all", "any", "not" })
                    if (o[group] is { } child) Named(child, names);
                break;
        }
        return node;
    }

    /// <summary>
    /// An RQL text on a dataset's fields as an SQL condition on the dataset's own table aliases, for <paramref name="who"/>: the cases
    /// list reads the cases dataset's fields so («پرونده‌های فرایند»: its fields read the case row <c>i</c> only), and a drill from a
    /// report into its cases arrives as such a text. Unknown, masked and unfilterable fields are refused (400, with positions).
    /// </summary>
    public static async Task<string> RqlCondition(ReportEngine engine, UserContext who, string datasetKey, string rql, DynamicParameters args, string prefix,
        CancellationToken ct = default)
    {
        var sc = engine.Context(who);
        var (ds, scope) = await engine.Resolve(sc, datasetKey, ct);
        var parsed = await Rql.ParseResolved(sc.Db, sc.Access, who, rql, RqlFilter.Fields(ds, scope), sc.NowUtc, ct);
        if (!parsed.Ok) throw Rql.Problem(parsed);
        if (Raval.Core.Conditions.Condition.IsEmpty(parsed.Condition)) return "true";
        var keys = ds.RqlNames.ToDictionary(x => x.Value, x => x.Key, StringComparer.Ordinal);
        var condition = RqlFilter.ToDatasetKeys(parsed.Condition!.DeepClone(), keys);
        var compiler = new ConditionSql(name => ds.Field(name) is { } f && f.Filterable && !QueryCompiler.Masked(f, scope) ? (f.Sql, f.Kind) : null,
            await sc.Condition(ct), args, prefix);
        return "(" + compiler.Compile(condition) + ")";
    }
}
