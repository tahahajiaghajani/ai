using System.Collections.Concurrent;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;

namespace Raval.Modules.Reports;

/// <summary>
/// The semantic layer's catalogue: built-in datasets plus one per published form (refreshed every 30 seconds or
/// on <see cref="Invalidate"/>, and at once for a form published since, <see cref="Get"/>). <see cref="Visible"/> trims it
/// to what a person may read.
/// </summary>
public sealed class Catalog(Db db, IServiceScopeFactory scopes, ILogger<Catalog> log)
{
    private static readonly TimeSpan FormsTtl = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private FormsRead? _forms;

    /// <summary>The published forms' datasets as read at <see cref="At"/>, and the keys of published forms read again for
    /// and still left out (their dataset could not be built: <see cref="Get"/> does not read again for them).</summary>
    private sealed class FormsRead(DateTime at, List<DatasetDef> items)
    {
        public DateTime At { get; } = at;
        public List<DatasetDef> Items { get; } = items;
        public ConcurrentDictionary<string, bool> Unbuilt { get; } = new(StringComparer.Ordinal);
    }

    public void Invalidate() => _forms = null;

    public async Task<IReadOnlyList<DatasetDef>> All(CancellationToken ct = default) => [.. SystemDatasets.All, .. (await Forms(null, ct)).Items];

    /// <summary>A dataset by its key. A form published since the catalogue was read is one at once — a report made on it
    /// right after its publication (the daily insights or an alert may have read the catalogue a moment before): the
    /// catalogue is read again for a form key it does not know when that form is published.</summary>
    public async Task<DatasetDef?> Get(string key, CancellationToken ct = default)
    {
        if (SystemDatasets.All.FirstOrDefault(d => d.Key == key) is { } system) return system;
        var forms = await Forms(null, ct);
        var found = forms.Items.FirstOrDefault(d => d.Key == key);
        if (found is not null || !key.StartsWith(FormDatasets.Prefix, StringComparison.Ordinal) || forms.Unbuilt.ContainsKey(key)) return found;
        var published = await db.Scalar<bool>("""
            select exists(select 1 from forms.forms
                          where key = @formKey and deleted_at is null and status in ('published', 'archived') and current_version is not null)
            """, new { formKey = key[FormDatasets.Prefix.Length..] }, ct);
        if (!published) return null;
        var again = await Forms(forms, ct);
        found = again.Items.FirstOrDefault(d => d.Key == key);
        if (found is null) again.Unbuilt[key] = true;
        return found;
    }

    /// <summary>The forms' datasets, read again when older than <see cref="FormsTtl"/> or when they are <paramref name="stale"/>
    /// (a form published since: unless another caller has read them again meanwhile).</summary>
    private async Task<FormsRead> Forms(FormsRead? stale, CancellationToken ct)
    {
        if (_forms is { } hit && !ReferenceEquals(hit, stale) && DateTime.UtcNow - hit.At < FormsTtl) return hit;
        await _lock.WaitAsync(ct);
        try
        {
            if (_forms is { } again && !ReferenceEquals(again, stale) && DateTime.UtcNow - again.At < FormsTtl) return again;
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
            var read = new FormsRead(at, list);
            _forms = read;
            return read;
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
