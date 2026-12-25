using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;

namespace Raval.Modules.Reports;

/// <summary>
/// The semantic layer's catalogue: built-in datasets plus one per published form (refreshed every 30 seconds or
/// on <see cref="Invalidate"/>, and read again for a form it does not know, <see cref="Get"/>). <see cref="Visible"/> trims
/// it to what a person may read.
/// </summary>
public sealed class Catalog(Db db, IServiceScopeFactory scopes, ILogger<Catalog> log)
{
    private static readonly TimeSpan FormsTtl = TimeSpan.FromSeconds(30);
    /// <summary>How old the catalogue must be before <see cref="Get"/> reads it again for a form it does not know: a run of
    /// unknown keys reads it at most once a second.</summary>
    private static readonly TimeSpan MissTtl = TimeSpan.FromSeconds(1);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private (DateTime At, List<DatasetDef> Items)? _forms;

    public void Invalidate() => _forms = null;

    public async Task<IReadOnlyList<DatasetDef>> All(CancellationToken ct = default) => [.. SystemDatasets.All, .. await Forms(FormsTtl, ct)];

    /// <summary>A dataset by its key. A form published since the catalogue was read is one at once (a report made on it
    /// right after its publication: the daily insights may have read the catalogue a moment before).</summary>
    public async Task<DatasetDef?> Get(string key, CancellationToken ct = default)
    {
        var found = (await All(ct)).FirstOrDefault(d => d.Key == key);
        if (found is not null || !key.StartsWith(FormDatasets.Prefix, StringComparison.Ordinal)) return found;
        return (await Forms(MissTtl, ct)).FirstOrDefault(d => d.Key == key);
    }

    private async Task<List<DatasetDef>> Forms(TimeSpan ttl, CancellationToken ct)
    {
        if (_forms is { } hit && DateTime.UtcNow - hit.At < ttl) return hit.Items;
        await _lock.WaitAsync(ct);
        try
        {
            if (_forms is { } again && DateTime.UtcNow - again.At < ttl) return again.Items;
            // as old as what it read: a form published while it is built is not taken for known
            var at = DateTime.UtcNow;
            var rows = await FormDatasets.Load(db, ct);
            using var scope = scopes.CreateScope();
            IFormRecords? records = null;
            try { records = scope.ServiceProvider.GetService<IFormRecords>(); } catch (Exception e) { log.LogDebug(e, "IFormRecords not available"); }
            var list = new List<DatasetDef>();
            foreach (var r in rows)
            {
                try { list.Add(FormDatasets.Build(r, records)); }
                catch (Exception e) { log.LogWarning(e, "form {Form} could not be added to the report catalogue", r.Key); }
            }
            _forms = (at, list);
            return list;
        }
        finally { _lock.Release(); }
    }

    /// <summary>Datasets the person may read (as they see them: without the fields hidden for them, <see cref="DatasetDef.For"/>),
    /// with their row scopes.</summary>
    public async Task<List<(DatasetDef Dataset, Scope Scope)>> Visible(ScopeContext sc, CancellationToken ct = default)
    {
        var result = new List<(DatasetDef, Scope)>();
        foreach (var ds in await All(ct))
        {
            var scope = await sc.ScopeFor(ds, ct);
            if (scope.Visible) result.Add((ds.For(scope), scope));
        }
        return result;
    }

    /// <summary>A dataset as the person sees it and its scope, or 404 when it does not exist or the person may not read it
    /// (no existence leak).</summary>
    public async Task<(DatasetDef Dataset, Scope Scope)> Resolve(ScopeContext sc, string? key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key)) throw ApiException.BadRequest("منبع دادهٔ گزارش مشخص نیست.", "no_dataset");
        var ds = await Get(key, ct) ?? throw ApiException.NotFound("منبع دادهٔ گزارش پیدا نشد.");
        var scope = await sc.ScopeFor(ds, ct);
        if (!scope.Visible) throw ApiException.NotFound("منبع دادهٔ گزارش پیدا نشد.");
        return (ds.For(scope), scope);
    }

    // ------------------------------------------------------------------------------------------ client description
    public static string TypeName(FieldType t) => t switch
    {
        FieldType.Text => "text", FieldType.Number => "number", FieldType.Date => "date", FieldType.Bool => "bool", FieldType.Select => "select",
        FieldType.Multi => "multi", FieldType.User => "user", FieldType.Unit => "unit", FieldType.Group => "group", FieldType.Process => "process",
        FieldType.Library => "library", FieldType.Workspace => "workspace", _ => "text",
    };

    public static object Describe(DatasetDef ds, Scope scope) => new
    {
        ds.Key, ds.Label, ds.Noun, ds.Group, ds.Description, ds.DefaultTime, ds.MeField, ds.UnitField, ds.DefaultMeasureField, ds.WorkspaceId,
        canExport = scope.CanExport, listFields = ListFields(ds),
        fields = ds.Fields.Select(f => DescribeField(f, scope)),
    };

    /// <summary>The columns a list of the dataset starts with: its own (<see cref="DatasetDef.ListFields"/>) that exist for the person,
    /// else its first fields that name or tell rows apart, and its date.</summary>
    public static List<string> ListFields(DatasetDef ds)
    {
        var keys = ds.ListFields.Where(k => ds.Field(k) is not null).ToList();
        if (keys.Count > 0) return keys;
        keys = [.. ds.Fields.Where(f => f.Dimension && !f.IsTime && !f.Key.StartsWith('_')).Take(5).Select(f => f.Key)];
        if (ds.DefaultTime is { } t && ds.Field(t) is not null && !keys.Contains(t)) keys.Add(t);
        return keys;
    }

    public static object DescribeField(FieldDef f, Scope scope)
    {
        var masked = QueryCompiler.Masked(f, scope);
        return new
        {
            f.Key, f.Label, type = TypeName(f.Type), elementType = f.Type == FieldType.Multi ? TypeName(f.ElementType) : null,
            dimension = f.Dimension || f.IsTime, measure = f.Measure && !masked, filterable = f.Filterable && !masked,
            aggs = Aggregations.For(f, masked), buckets = f.IsTime && !masked ? Buckets.All : [],
            options = f.Options?.Select(o => new { o.Value, o.Label }), f.Format, f.Unit, f.Sensitive, masked, f.HighCardinality, f.Description,
        };
    }
}
