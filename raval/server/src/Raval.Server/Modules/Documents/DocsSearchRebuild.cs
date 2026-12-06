using Dapper;
using Raval.Core.Data;
using Raval.Core.Persian;

namespace Raval.Modules.Documents;

/// <summary>
/// The documents' stored search values after a change of the search normalisation (<see cref="SearchRebuildJob"/>): the
/// full-text vector of every chunk (docs.chunk_tsv of its heading and content) and the search vectors of every document
/// (the documents_search trigger: name, title, tags, metadata, summary) that hold a character whose search form changed.
/// Batches in id order; the cursor is «chunks:&lt;id&gt;» (a number) or «documents:&lt;id&gt;» (a uuid).
/// </summary>
public sealed class DocsSearchRebuild(Db db) : ISearchRebuild
{
    public string Name => "docs";
    private const int ChunkBatch = 1000, DocumentBatch = 500;

    public async Task<string?> Next(string? cursor, CancellationToken ct)
    {
        var at = cursor?.IndexOf(':') ?? -1;
        if (cursor is null || cursor.StartsWith("chunks:", StringComparison.Ordinal))
        {
            var after = at < 0 ? 0L : long.Parse(cursor![(at + 1)..]);
            var last = await db.Scalar<long?>("""
                with b as (select id, heading, content from docs.chunks where id > @after order by id limit @n),
                     u as (update docs.chunks c set tsv = docs.chunk_tsv(b.heading, b.content) from b
                           where c.id = b.id and (b.content ~ @changed or coalesce(b.heading, '') ~ @changed) returning 1)
                select max(id) from b
                """, new { after, n = ChunkBatch, changed = PersianText.ChangedCharacters }, ct);
            return last is { } id ? $"chunks:{id}" : "documents:" + Guid.Empty;
        }
        // an update of the summary (to itself) runs the trigger that computes search and search_base
        var afterDoc = Guid.Parse(cursor[(at + 1)..]);
        var lastDoc = await db.Scalar<Guid?>("""
            with b as (select id from docs.documents where id > @afterDoc order by id limit @n),
                 u as (update docs.documents d set summary = d.summary from b
                       where d.id = b.id and (d.name ~ @changed or coalesce(d.title, '') ~ @changed or array_to_string(d.tags, ' ') ~ @changed
                         or d.metadata::text ~ @changed or coalesce(d.summary, '') ~ @changed) returning 1)
            select id from b order by id desc limit 1
            """, new { afterDoc, n = DocumentBatch, changed = PersianText.ChangedCharacters }, ct);
        return lastDoc is { } doc ? $"documents:{doc}" : null;
    }
}
