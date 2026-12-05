using System.Text.Json.Nodes;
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
/// <see cref="RecordSearchRebuild"/>), the records of every version whose values hold one of them are recomputed
/// instead: their search text was stored with an earlier search normalisation.
/// </summary>
public sealed class RetitleJob(Db db, FormStore forms) : IJobHandler
{
    public const string KindName = "forms.retitle";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    private const int Batch = 500;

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
        var rows = (await db.Query<(Guid Id, int FormVersion, string? Number, JsonObject Data)>("""
            select id, form_version, number, data from forms.records
            where form_id = @formId and id > @after
              and (case when @changed::text is null then form_version < @version
                        else data::text ~ @changed or coalesce(number, '') ~ @changed or coalesce(title, '') ~ @changed end)
            order by id limit @batch
            """, new { formId, version, after, changed, batch = Batch }, ct)).ToList();
        var ids = new List<Guid>();
        var titles = new List<string?>();
        var searches = new List<string>();
        foreach (var r in rows)
        {
            if (await forms.Version(formId, r.FormVersion, ct) is not { } own) continue;
            var title = ValueText.Title(own.Parsed.Settings.TitleTemplate, own.Parsed, r.Data, r.Number, current.Parsed);
            ids.Add(r.Id);
            titles.Add(title);
            searches.Add(ValueText.Search(own.Parsed, r.Data, r.Number, title, current.Parsed));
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
/// <see cref="RetitleJob"/> per form with records, recomputing (as a save does) the records whose values hold a character
/// whose search form changed.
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
