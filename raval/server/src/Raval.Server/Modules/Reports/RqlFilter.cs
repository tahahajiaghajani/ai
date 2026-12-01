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

    public static List<RqlField> Fields(DatasetDef ds, Scope scope) => ds.Fields.Select(f => new RqlField(f.Key, f.Label, TypeOf(f),
        f.Options is { Count: > 0 } o ? o.Select(x => new RqlOption(x.Value, x.Label)).ToList() : null,
        f.Filterable && !QueryCompiler.Masked(f, scope), f.Sensitive)).ToList();

    /// <summary>The spec with the RQL condition AND-ed to its filters (400 with Persian messages when the text is wrong).</summary>
    public static async Task<QuerySpec> Apply(QuerySpec spec, DatasetDef ds, Scope scope, string rql, ScopeContext sc, CancellationToken ct = default)
    {
        var parsed = await Rql.ParseResolved(sc.Db, sc.Access, sc.Who, rql, Fields(ds, scope), sc.NowUtc, ct);
        if (!parsed.Ok) throw Rql.Problem(parsed);
        var result = spec.Clone();
        if (parsed.Condition is { } condition)
            result.Filters = result.Filters is null || Condition.IsEmpty(result.Filters)
                ? condition
                : new JsonObject { ["all"] = new JsonArray(result.Filters.DeepClone(), condition) };
        if (parsed.Sort.Count > 0) result.Sort = parsed.Sort.Select(s => new SortSpec { By = s.Field, Dir = s.Dir }).ToList();
        return result;
    }
}
