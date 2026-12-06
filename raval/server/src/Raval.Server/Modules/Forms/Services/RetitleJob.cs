using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Services;

/// <summary>
/// After a publish that made fields sensitive or hidden from some people, the stored title and search text of records
/// saved under older versions are recomputed with the current version's restrictions — they still held those values in
/// clear, and lists, exports and search return or match them. Batches of records by id (the job continues itself);
/// lane system. Records saved later take the current version's restrictions at save time. With «changed» (a pattern of characters,
/// <see cref="RecordSearchRebuild"/>), the records of every version whose search text holds one of them are recomputed
/// instead — their search text was stored with an earlier search normalisation: those whose values, number or title hold
/// one, and those of a version whose option labels hold one (a select's label is searched, and comes from the schema).
/// </summary>
public sealed class RetitleJob(Db db, FormStore forms) : IJobHandler
{
    public const string KindName = "forms.retitle";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    private const int Batch = 500;

    /// <summary>The versions of a form with an option label (of a field or a grid's column) that matches <paramref name="changed"/>:
    /// the search text of their records holds it whenever that option is chosen.</summary>
    private async Task<int[]> LabelledVersions(Guid formId, Regex changed, CancellationToken ct)
    {
        static bool Holds(IEnumerable<FieldDef> fields, Regex changed) =>
            fields.Any(f => (f.Options ?? []).Any(o => changed.IsMatch(o.Label ?? "")) || Holds(f.Components ?? [], changed));
        var list = new List<int>();
        foreach (var v in await db.Query<int>("select version from forms.form_versions where form_id = @formId order by version", new { formId }, ct))
            if (await forms.Version(formId, v, ct) is { } s && Holds(s.Parsed.Fields, changed)) list.Add(v);
        return [.. list];
    }

    /// <summary>What titles and search may not hold in a version: its sensitive fields, fields hidden from someone and
    /// sensitive grid columns ("grid.column").</summary>
    public static HashSet<string> Restricted(ParsedSchema s)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in s.Fields)
        {
            if (f.Sensitive || f.Access?.HiddenFor.Count > 0) set.Add(f.Key);
            foreach (var c in f.Components ?? []) if (c.Sensitive) set.Add(f.Key + "." + c.Key);
        }
        return set;
    }

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var formId = job.Get<Guid>("formId");
        var after = Guid.TryParse(job.Get<string?>("after", null), out var a) ? a : Guid.Empty;
        var changed = job.Get<string?>("changed", null);
        var form = await forms.Get(formId, ct);
        if (form?.CurrentVersion is not { } version || await forms.Version(formId, version, ct) is not { } current) return JobOutcome.Done();
        var pattern = changed is null ? null : new Regex(changed, RegexOptions.CultureInvariant);
        var labelled = pattern is null ? [] : await LabelledVersions(formId, pattern, ct);
        var rows = (await db.Query<(Guid Id, int FormVersion, string? Number, JsonObject Data)>("""
            select id, form_version, number, data from forms.records
            where form_id = @formId and id > @after
              and (case when @changed::text is null then form_version < @version
                        else data::text ~ @changed or coalesce(number, '') ~ @changed or coalesce(title, '') ~ @changed
                          or form_version = any(@labelled) end)
            order by id limit @batch
            """, new { formId, version, after, changed, labelled, batch = Batch }, ct)).ToList();
        var ids = new List<Guid>();
        var titles = new List<string?>();
        var searches = new List<string>();
        foreach (var r in rows)
        {
            if (await forms.Version(formId, r.FormVersion, ct) is not { } own) continue;
            var title = ValueText.Title(own.Parsed.Settings.TitleTemplate, own.Parsed, r.Data, r.Number, current.Parsed);
            var search = ValueText.Search(own.Parsed, r.Data, r.Number, title, current.Parsed);
            // a search text without a changed character normalises as before: nothing to rewrite
            if (pattern is not null && !pattern.IsMatch(search)) continue;
            ids.Add(r.Id);
            titles.Add(title);
            searches.Add(search);
        }
        if (ids.Count > 0)
            await db.Exec("""
                update forms.records r set title = t.title, search = core.fa_tsv(t.search)
                from unnest(@ids::uuid[], @titles::text[], @searches::text[]) as t(id, title, search) where r.id = t.id
                """, new { ids = ids.ToArray(), titles = titles.ToArray(), searches = searches.ToArray() }, ct);
        if (rows.Count < Batch) return JobOutcome.Done(new JsonObject { ["records"] = ids.Count });
        return JobOutcome.Continue(TimeSpan.Zero, new JsonObject { ["formId"] = formId.ToString(), ["after"] = rows[^1].Id.ToString(), ["changed"] = changed });
    }
}

/// <summary>
/// The search text of form records after a change of the search normalisation (<see cref="SearchRebuildJob"/>): one
/// <see cref="RetitleJob"/> per form with records, recomputing (as a save does) the records whose search text holds a
/// character whose search form changed — in their values, number or title, or in the label of an option they chose.
/// </summary>
public sealed class RecordSearchRebuild(Db db, JobQueue queue) : ISearchRebuild
{
    public string Name => "forms";

    public async Task<string?> Next(string? cursor, CancellationToken ct)
    {
        foreach (var formId in await db.Query<Guid>("select f.id from forms.forms f where exists (select 1 from forms.records r where r.form_id = f.id) order by f.id", null, ct))
            await queue.Enqueue(Lanes.System, RetitleJob.KindName, new { formId, changed = PersianText.ChangedCharacters },
                new EnqueueOptions(DedupeKey: "forms.retitle:normalize:" + formId), ct: ct);
        return null;
    }
}
