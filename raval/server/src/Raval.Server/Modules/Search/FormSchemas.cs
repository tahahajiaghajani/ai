using System.Text.Json.Nodes;
using Raval.Core.Data;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Search;

/// <summary>
/// Schemas of many forms at once, for the reads that cross every form a person may browse (the header search,
/// «کارهای من»): the versions the forms module's <see cref="SchemaCache"/> does not hold yet are read in one query, so
/// the statements of such a read do not grow with the number of forms. Versions never change.
/// </summary>
public sealed class FormSchemas(Db db, SchemaCache cache)
{
    /// <summary>The current published schema of each published form (unpublished ones are left out).</summary>
    public async Task<List<(FormRow Form, ParsedSchema Schema)>> Current(IEnumerable<FormRow> forms, CancellationToken ct)
    {
        var published = forms.Where(f => f.CurrentVersion is not null).ToList();
        var versions = await Versions(published.Select(f => (f.Id, f.CurrentVersion!.Value)), ct);
        var result = new List<(FormRow, ParsedSchema)>(published.Count);
        foreach (var f in published)
            if (versions.TryGetValue((f.Id, f.CurrentVersion!.Value), out var schema)) result.Add((f, schema));
        return result;
    }

    /// <summary>Parsed schemas of the given versions (those that exist).</summary>
    public async Task<Dictionary<(Guid Form, int Version), ParsedSchema>> Versions(IEnumerable<(Guid Form, int Version)> wanted, CancellationToken ct)
    {
        var result = new Dictionary<(Guid, int), ParsedSchema>();
        var missing = new List<(Guid Form, int Version)>();
        foreach (var key in wanted.Distinct())
        {
            if (cache.TryGet(key.Form, key.Version, out var hit)) result[key] = hit.Parsed;
            else missing.Add(key);
        }
        if (missing.Count == 0) return result;
        var rows = await db.Query<(Guid FormId, int Version, JsonObject Schema)>("""
            select v.form_id, v.version, v.schema from forms.form_versions v
            join unnest(@forms::uuid[], @versions::int[]) as m(form_id, version) on m.form_id = v.form_id and m.version = v.version
            """, new { forms = missing.Select(m => m.Form).ToArray(), versions = missing.Select(m => m.Version).ToArray() }, ct);
        foreach (var r in rows)
        {
            var entry = SchemaCache.Entry(r.Schema);
            // read inside a transaction it is kept once that committed, as FormStore.Version keeps it
            db.AfterCommit(() => cache.Store(r.FormId, r.Version, entry));
            result[(r.FormId, r.Version)] = entry.Parsed;
        }
        return result;
    }
}
