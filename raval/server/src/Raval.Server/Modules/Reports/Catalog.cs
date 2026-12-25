using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;

namespace Raval.Modules.Reports;

/// <summary>
/// The semantic layer's catalogue: built-in datasets plus one per published form (refreshed every 30 seconds, and at
/// once on <see cref="Invalidate"/>: a form published here, <see cref="IFormPublished"/>). <see cref="Visible"/> trims it
/// to what a person may read.
/// </summary>
public sealed class Catalog(Db db, IServiceScopeFactory scopes, ILogger<Catalog> log) : IFormPublished
{
    private static readonly TimeSpan FormsTtl = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile FormsRead? _forms;
    private long _generation;

    /// <summary>The forms' datasets as read at <paramref name="At"/>, when the forms were of <paramref name="Generation"/>.</summary>
    private sealed record FormsRead(DateTime At, long Generation, List<DatasetDef> Items);

    /// <summary>Forgets the forms' datasets: the next reader reads them again, and a list being read meanwhile — maybe
    /// without the form just published — is not kept.</summary>
    public void Invalidate() => Interlocked.Increment(ref _generation);

    void IFormPublished.Published(Guid formId) => Invalidate();

    private List<DatasetDef>? Kept() =>
        _forms is { } f && f.Generation == Interlocked.Read(ref _generation) && DateTime.UtcNow - f.At < FormsTtl ? f.Items : null;

    public async Task<IReadOnlyList<DatasetDef>> All(CancellationToken ct = default) => [.. SystemDatasets.All, .. await Forms(ct)];

    public async Task<DatasetDef?> Get(string key, CancellationToken ct = default) => (await All(ct)).FirstOrDefault(d => d.Key == key);

    private async Task<List<DatasetDef>> Forms(CancellationToken ct)
    {
        if (Kept() is { } hit) return hit;
        await _lock.WaitAsync(ct);
        try
        {
            if (Kept() is { } again) return again;
            // the generation before the read: a form published while it runs makes the list stale at once
            var generation = Interlocked.Read(ref _generation);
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
            _forms = new FormsRead(DateTime.UtcNow, generation, list);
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
