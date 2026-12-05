using System.Text.Json.Nodes;
using Raval.Core.Conditions;

namespace Raval.Modules.Reports;

/// <summary>
/// RQL (Core/Conditions/Rql.cs) over a dataset of the semantic layer: the dataset's fields as RQL sees them, and a query
/// spec narrowed by an RQL text (AND-ed with its filters, inside the dataset's row scope like every filter; ORDER BY
/// becomes the spec's sort).
/// </summary>
public static class RqlFilter
{
    private static string TypeOf(FieldDef f) => f.Type switch
    {
        FieldType.Number => "number",
        // dataset dates are instants (form dates read as Tehran midnight), so a day means the whole Tehran day
        FieldType.Date => "datetime",
        FieldType.Bool => "checkbox",
        FieldType.Select => "select",
        FieldType.Multi => f.ElementType == FieldType.User ? "users" : "multiselect",
        FieldType.User => "user",
        FieldType.Unit => "orgUnit",
        FieldType.Group => "group",
        _ => "text",
    };

    /// <summary>The dataset's fields as RQL names them: a form's record columns under their records-list names
    /// (<c>$createdBy</c>, <c>$number</c> …, <see cref="DatasetDef.RqlNames"/>), so that a label shared with a form field means
    /// the form field, as in the records list.</summary>
    public static List<RqlField> Fields(DatasetDef ds, Scope scope) => ds.Fields.Select(f => new RqlField(ds.RqlNames.GetValueOrDefault(f.Key, f.Key), f.Label, TypeOf(f),
        f.Options is { Count: > 0 } o ? o.Select(x => new RqlOption(x.Value, x.Label)).ToList() : null,
        f.Filterable && !QueryCompiler.Masked(f, scope), f.Sensitive)).ToList();

    /// <summary>The spec with the RQL condition AND-ed to its filters (400 with Persian messages when the text is wrong).</summary>
    public static async Task<QuerySpec> Apply(QuerySpec spec, DatasetDef ds, Scope scope, string rql, ScopeContext sc, CancellationToken ct = default)
    {
        var parsed = await Rql.ParseResolved(sc.Db, sc.Access, sc.Who, rql, Fields(ds, scope), sc.NowUtc, ct);
        if (!parsed.Ok) throw Rql.Problem(parsed);
        var keys = ds.RqlNames.ToDictionary(x => x.Value, x => x.Key, StringComparer.Ordinal);
        var result = spec.Clone();
        if (parsed.Condition is { } condition)
        {
            condition = ToDatasetKeys(condition.DeepClone(), keys);
            result.Filters = result.Filters is null || Condition.IsEmpty(result.Filters)
                ? condition
                : new JsonObject { ["all"] = new JsonArray(result.Filters.DeepClone(), condition) };
        }
        if (parsed.Sort.Count > 0) result.Sort = parsed.Sort.Select(s => new SortSpec { By = keys.GetValueOrDefault(s.Field, s.Field), Dir = s.Dir }).ToList();
        return result;
    }

    /// <summary>A parsed condition with RQL names ($createdBy) back to the dataset's field keys.</summary>
    private static JsonNode ToDatasetKeys(JsonNode node, IReadOnlyDictionary<string, string> keys)
    {
        if (keys.Count == 0) return node;
        switch (node)
        {
            case JsonArray a:
                foreach (var x in a) if (x is not null) ToDatasetKeys(x, keys);
                break;
            case JsonObject o:
                if (o["field"] is JsonValue v && v.TryGetValue<string>(out var f) && keys.TryGetValue(f, out var key)) o["field"] = key;
                foreach (var name in new[] { "all", "any", "not" })
                    if (o[name] is { } child) ToDatasetKeys(child, keys);
                break;
        }
        return node;
    }
}
