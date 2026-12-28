using System.Text.Json.Nodes;
using Dapper;
using Raval.App;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Modules;

namespace Raval.Core.Persian;

/// <summary>
/// Search values a module stored with the search normalisation (<see cref="PersianText.Normalize"/>, SQL core.fa_normalize):
/// when the normalisation changes, <see cref="SearchRebuildJob"/> has each module recompute those holding a character whose
/// search form changed (<see cref="PersianText.ChangedCharacters"/>). Register with
/// <c>services.AddScoped&lt;ISearchRebuild, …&gt;()</c>.
/// </summary>
public interface ISearchRebuild
{
    /// <summary>A stable name (the order the parts run in, and the job's cursor names it).</summary>
    string Name { get; }

    /// <summary>Recomputes the next batch after <paramref name="cursor"/> (null: from the start) and returns the cursor of
    /// the batch after it, or null when nothing is left. A batch stays well inside a job step's time.</summary>
    Task<string?> Next(string? cursor, CancellationToken ct);
}

/// <summary>
/// Rebuilds what was stored or indexed with an earlier search normalisation, in the background (lane system), queued
/// by the migration that changed core.fa_normalize so that start-up does not wait for it on a large database. First
/// every expression index built on the normalisation (core.fa_normalize, docs.index_text, core.fa_tsv,
/// docs.chunk_tsv: people search, process instances, chunks' trigram index, forms' indexed fields), one per step with
/// REINDEX CONCURRENTLY, which leaves reads and writes going; then each module's stored values in batches
/// (<see cref="ISearchRebuild"/>). Until it is done, a value holding a changed character may be missed by a search,
/// never wrongly found.
/// </summary>
public sealed class SearchRebuildJob(Db db, IEnumerable<ISearchRebuild> parts, ILogger<SearchRebuildJob> log) : IJobHandler
{
    public const string KindName = "core.search_rebuild";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var p = (JsonObject)job.Payload.DeepClone();
        if (p["indexes"] is not JsonArray indexes)
        {
            indexes = new JsonArray((await Indexes(ct)).Select(n => (JsonNode?)n).ToArray());
            p["indexes"] = indexes;
        }
        if (indexes.Count > 0)
        {
            var name = indexes[0]!.GetValue<string>();
            await Reindex(name, ct);
            indexes.RemoveAt(0);
            p["reindexed"] = (p["reindexed"]?.GetValue<int>() ?? 0) + 1;
            await job.Progress(new { step = "indexes", index = name, left = indexes.Count });
            return JobOutcome.Continue(TimeSpan.Zero, p);
        }
        var ordered = parts.OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
        var at = p["part"]?.GetValue<int>() ?? 0;
        if (at >= ordered.Count) return JobOutcome.Done(new JsonObject { ["reindexed"] = p["reindexed"]?.GetValue<int>() ?? 0, ["parts"] = ordered.Count });
        var part = ordered[at];
        var next = await part.Next(p["cursor"]?.GetValue<string>(), ct);
        if (next is null)
        {
            p["part"] = at + 1;
            p.Remove("cursor");
        }
        else p["cursor"] = next;
        await job.Progress(new { step = part.Name, cursor = next });
        return JobOutcome.Continue(TimeSpan.Zero, p);
    }

    /// <summary>Valid indexes whose definition uses the normalisation, as schema-qualified quoted names.</summary>
    private async Task<List<string>> Indexes(CancellationToken ct) =>
        (await db.Query<string>("""
            select quote_ident(n.nspname) || '.' || quote_ident(c.relname)
            from pg_index i join pg_class c on c.oid = i.indexrelid join pg_namespace n on n.oid = c.relnamespace
            where i.indisvalid and n.nspname not in ('pg_catalog', 'information_schema')
              and pg_get_indexdef(i.indexrelid) ~ '(fa_normalize|index_text|fa_tsv|chunk_tsv)\('
            order by 1
            """, null, ct)).ToList();

    /// <summary>REINDEX CONCURRENTLY (outside a transaction; no time limit), after dropping what an interrupted one left
    /// behind (its invalid «_ccnew» copy).</summary>
    private async Task Reindex(string name, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        if (await c.ExecuteScalarAsync<string?>(new CommandDefinition("select to_regclass(@name)::text", new { name }, cancellationToken: ct)) is null) return;
        var leftovers = await c.QueryAsync<string>(new CommandDefinition("""
            select quote_ident(n.nspname) || '.' || quote_ident(x.relname)
            from pg_index i join pg_class x on x.oid = i.indexrelid join pg_namespace n on n.oid = x.relnamespace
            where not i.indisvalid and i.indrelid = (select indrelid from pg_index where indexrelid = to_regclass(@name))
              and x.relname like (select relname from pg_class where oid = to_regclass(@name)) || '\_ccnew%'
            """, new { name }, cancellationToken: ct));
        foreach (var l in leftovers)
            await c.ExecuteAsync(new CommandDefinition($"drop index concurrently if exists {l}", commandTimeout: 0, cancellationToken: ct));
        await c.ExecuteAsync(new CommandDefinition($"reindex index concurrently {name}", commandTimeout: 0, cancellationToken: ct));
        log.LogInformation("search normalisation: rebuilt index {Index}", name);
    }
}

/// <summary>Registers the rebuild job (the module system discovers this class; core services stay where they are).</summary>
public sealed class SearchRebuildModule : IModule
{
    public int Order => 1;
    public string Name => "search-rebuild";
    public void ConfigureServices(IServiceCollection services, RavalOptions options) => services.AddJobHandler<SearchRebuildJob>();
}
