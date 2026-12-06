using System.Collections.Concurrent;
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

    private readonly ConcurrentDictionary<(Guid Form, int Version), string[]> _responsible = new();

    /// <summary>
    /// The keys of «مسئول» user fields (<c>responsible</c>, type user or users) of every version of the given forms, from
    /// the stored schemas without parsing them — every one, nested ones too, so a few more than
    /// <see cref="Collaboration.ResponsibleFields"/> may count: a superset, for finding the records a person is named in.
    /// The flag and the key are read as the parsed schema reads them (<see cref="J.Bool"/>: true or "true"; <see cref="J.Str"/>:
    /// a key written as a number or a yes/no is its text), so no field the records page counts as «مسئول» is missed.
    /// Versions not read before are read in one query.
    /// </summary>
    public async Task<Dictionary<(Guid Form, int Version), string[]>> ResponsibleKeys(IEnumerable<FormRow> forms, CancellationToken ct)
    {
        var result = new Dictionary<(Guid, int), string[]>();
        var missing = new List<(Guid Form, int Version)>();
        foreach (var f in forms)
            for (var v = 1; v <= (f.CurrentVersion ?? 0); v++)
                if (_responsible.TryGetValue((f.Id, v), out var keys)) result[(f.Id, v)] = keys;
                else missing.Add((f.Id, v));
        if (missing.Count == 0) return result;
        var rows = await db.Query<(Guid FormId, int Version, string[] Keys)>("""
            select v.form_id, v.version,
                   array(select distinct x->>'key'
                         from jsonb_path_query(v.schema, 'lax $.** ? ((@.responsible == true || @.responsible == "true") && (@.type == "user" || @.type == "users"))') x
                         where jsonb_typeof(x->'key') in ('string', 'number', 'boolean') order by 1) as keys
            from forms.form_versions v
            join unnest(@forms::uuid[], @versions::int[]) as m(form_id, version) on m.form_id = v.form_id and m.version = v.version
            """, new { forms = missing.Select(m => m.Form).ToArray(), versions = missing.Select(m => m.Version).ToArray() }, ct);
        foreach (var r in rows)
        {
            // read inside a transaction they are kept once that committed, as the parsed versions are
            db.AfterCommit(() => _responsible[(r.FormId, r.Version)] = r.Keys);
            result[(r.FormId, r.Version)] = r.Keys;
        }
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
