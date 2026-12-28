using System.Globalization;
using Dapper;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Settings;

namespace Raval.Modules.Documents;

/// <summary>Where to search: a workspace, some libraries, a folder subtree, one document («پرسش از همین سند»), tags.</summary>
public sealed record SearchScope(Guid? WorkspaceId = null, Guid[]? LibraryIds = null, Guid? FolderId = null, Guid? DocumentId = null, string[]? Tags = null);

public sealed class Passage
{
    public long ChunkId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid VersionId { get; set; }
    public Guid LibraryId { get; set; }
    public string LibraryName { get; set; } = "";
    public string DocumentName { get; set; } = "";
    public string? Title { get; set; }
    public string? VersionLabel { get; set; }
    public string? Heading { get; set; }
    public int? Page { get; set; }
    public int? PageEnd { get; set; }
    public string Content { get; set; } = "";
    public double? Vsim { get; set; }
    public string Snippet { get; set; } = "";
    public double Fused { get; set; }
    public double Coverage { get; set; }
    public double? Rerank { get; set; }
    public double Relevance { get; set; }
    public double Score { get; set; }
    public Dictionary<string, int> Ranks { get; set; } = [];

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? DocumentName : Title!;
}

public sealed record SearchResult(List<Passage> Passages, IReadOnlyList<QueryTerm> Terms, bool Found, bool VectorUsed, bool Reranked, double Best)
{
    public static readonly SearchResult None = new([], [], false, false, false, 0);
}

/// <summary>
/// Hybrid retrieval over docs.chunks: full-text (OR of the question's terms, ts_rank_cd), trigram word similarity
/// on normalised text, and vector search (cosine on the per-model HNSW expression index, iterative scan when the
/// installed pgvector has it) — each leg with the person's read scope inside its WHERE clause, so security trimming
/// happens before ranking, never after a top-k. Legs are fused with reciprocal-rank fusion (k = 60), optionally
/// re-ranked by the reranker model, and every candidate gets a relevance (term coverage, vector similarity or the
/// reranker's score) that decides «پاسخ در اسناد پیدا نشد». A library whose AI is not open to the person — its switch
/// off (a new library), confidential or secret, or off for them (<see cref="DocAccess.AiRefusal"/>) — is searched by full
/// text and trigrams only: no vectors (only libraries whose AI is on are embedded; vectors kept from before it was
/// turned off or classified are not used) and never the reranker; answers never retrieve it.
/// </summary>
public sealed class Retriever(Db db, DocAccess docAccess, IAiGateway ai, VectorIndexes vectors, SettingsService settings, ILogger<Retriever> log)
{
    private const int Rrf = 60;

    public async Task<SearchResult> Search(UserContext who, string query, SearchScope scope, int limit, bool forAi, AiPriority priority = AiPriority.Interactive,
        CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) return SearchResult.None;
        limit = Math.Clamp(limit, 1, 50);
        var s = await settings.Get<DocumentSettings>(ct);
        var terms = QueryText.Terms(query);
        if (terms.Count == 0) return SearchResult.None; // only stop words («آیا چیست؟»): nothing to look for

        // a question of every library leaves archived workspaces out; one that names a workspace, library, folder or document
        // reads it there still
        var libs = scope.DocumentId is { } docId
            ? await docAccess.Libraries(ids: (await db.Query<Guid>("select library_id from docs.documents where id = @docId", new { docId }, ct)).ToList(), ct: ct)
            : await docAccess.Libraries(scope.WorkspaceId, scope.LibraryIds,
                skipArchived: scope is { WorkspaceId: null, LibraryIds: null, FolderId: null }, ct: ct);
        if (libs.Count == 0) return SearchResult.None;
        var read = await docAccess.Scope(who, libs, forAi, ct);
        if (read.Empty) return new SearchResult([], terms, false, false, false, 0);
        // libraries whose AI is not open to the person (off, confidential or secret, off for them): no vectors, no reranker
        var closedList = new List<Guid>();
        foreach (var l in libs)
            if (await docAccess.AiRefusal(who, l, ct) is not null) closedList.Add(l.Id);
        var closed = closedList.ToArray();

        // the question's embedding (search without it when the model is busy or missing, or no library has vectors to use)
        float[]? qv = null;
        var model = ai.EmbeddingModel;
        var dims = ai.EmbeddingDimensions;
        if (closed.Length < libs.Count && ai.IsAvailable(AiCapability.Embed) && model is { Length: > 0 } && dims > 0 && await vectors.Exists(model, dims, ct))
        {
            try
            {
                var v = (await ai.Embed([query], new AiCaller(who.User?.Id, "docs.search", priority), ct))[0];
                if (v.Length == dims) qv = v;
            }
            catch (AiUnavailableException) { }
            catch (AiBusyException) { }
        }

        var where = read.Where + " and c.version_id = vis.vid";
        var extra = new Dictionary<string, object?>();
        if (scope.DocumentId is { } d0) { where += " and d.id = @s_doc"; extra["s_doc"] = d0; }
        if (scope.LibraryIds is { Length: > 0 } ids) { where += " and d.library_id = any(@s_libs)"; extra["s_libs"] = ids; }
        else if (scope.WorkspaceId is { } ws) { where += " and l.workspace_id = @s_ws"; extra["s_ws"] = ws; }
        if (scope.FolderId is { } f0) { where += " and d.folder_id in (select f.id from docs.folders f where @s_folder = any(f.path))"; extra["s_folder"] = f0; }
        if (scope.Tags is { Length: > 0 } tags) { where += " and d.tags && @s_tags::text[]"; extra["s_tags"] = tags; }
        var from = $"from docs.chunks c join docs.documents d on d.id = c.document_id {read.Joins}";
        var n = Math.Max(limit * 4, 40);
        var lit = model is null ? "''" : VectorIndexes.Literal(model);
        var expr = VectorIndexes.Expr("c", Math.Max(dims, 1));
        var qcast = $"(@qv::real[]::vector({dims.ToString(CultureInfo.InvariantCulture)}))";

        DynamicParameters Args(object? more = null)
        {
            var p = read.Args(more);
            foreach (var (k, v) in extra) p.Add(k, v);
            return p;
        }

        var legs = new Dictionary<string, List<long>>();
        // looked up before the connection is taken: nothing may wait for a second pooled connection while one is held
        var iterative = qv is not null && await vectors.IterativeScan(ct);
        await using var c = await db.OpenAsync(ct);
        await using (var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct))
        {
            if (QueryText.TsQuery(terms) is { } tsq)
                legs["fts"] = (await c.QueryAsync<long>(new CommandDefinition($"""
                    select c.id {from} cross join to_tsquery('simple', @tsq) q
                    where c.tsv @@ q and {where}
                    order by ts_rank_cd(c.tsv, q, 1) desc, c.id
                    limit @n
                    """, Args(new { tsq, n }), tx, cancellationToken: ct))).ToList();

            var trg = terms.Where(t => t.Stem.Length >= 3 && !t.Stem.All(char.IsDigit)).OrderByDescending(t => t.Stem.Length).Take(5).ToList();
            if (trg.Count > 0)
            {
                await c.ExecuteAsync(new CommandDefinition("select set_config('pg_trgm.word_similarity_threshold', '0.5', true)", transaction: tx, cancellationToken: ct));
                var tp = new Dictionary<string, object?>();
                for (var i = 0; i < trg.Count; i++) tp["t" + i] = trg[i].Word;
                var match = string.Join(" or ", trg.Select((_, i) => $"@t{i} <% docs.index_text(c.content)"));
                var score = string.Join(" + ", trg.Select((_, i) => $"word_similarity(@t{i}, x.norm)"));
                var p = Args(new { n });
                foreach (var (k, v) in tp) p.Add(k, v);
                legs["trgm"] = (await c.QueryAsync<long>(new CommandDefinition($"""
                    select c.id {from} cross join lateral (select docs.index_text(c.content) as norm) x
                    where ({match}) and {where}
                    order by ({score}) desc, c.id
                    limit @n
                    """, p, tx, cancellationToken: ct))).ToList();
            }

            if (qv is not null)
            {
                await c.ExecuteAsync(new CommandDefinition("select set_config('hnsw.ef_search', @ef, true)",
                    new { ef = (iterative ? 100 : 400).ToString(CultureInfo.InvariantCulture) }, tx, cancellationToken: ct));
                if (iterative)
                    await c.ExecuteAsync(new CommandDefinition("select set_config('hnsw.iterative_scan', 'relaxed_order', true)", transaction: tx, cancellationToken: ct));
                legs["vector"] = (await c.QueryAsync<long>(new CommandDefinition($"""
                    select c.id {from}
                    where c.embed_model = {lit} and {where} and not (d.library_id = any(@s_closed))
                    order by {expr} <=> {qcast}
                    limit @n
                    """, Args(new { qv, n, s_closed = closed }), tx, cancellationToken: ct))).ToList();
            }
            await tx.CommitAsync(ct);
        }

        // reciprocal-rank fusion
        var fused = new Dictionary<long, (double Score, Dictionary<string, int> Ranks)>();
        foreach (var (leg, list) in legs)
            for (var i = 0; i < list.Count; i++)
            {
                if (!fused.TryGetValue(list[i], out var e)) e = (0, []);
                e.Ranks[leg] = i + 1;
                fused[list[i]] = (e.Score + 1.0 / (Rrf + i + 1), e.Ranks);
            }
        if (fused.Count == 0) return new SearchResult([], terms, false, qv is not null, false, 0);
        var candidates = fused.OrderByDescending(x => x.Value.Score).Take(Math.Min(60, Math.Max(limit * 3, 20))).Select(x => x.Key).ToArray();

        // details (the read scope applies again)
        var vsim = qv is null ? "null::float8" : $"case when c.embed_model = {lit} and not (d.library_id = any(@s_closed)) then 1 - ({expr} <=> {qcast}) end";
        var rows = (await c.QueryAsync<Passage>(new CommandDefinition($"""
            select c.id as chunk_id, c.document_id, c.version_id, d.library_id, l.name as library_name, d.name as document_name, d.title,
                   vv.label as version_label, c.heading, c.page, c.page_end, c.content, {vsim} as vsim
            {from} left join docs.document_versions vv on vv.id = c.version_id
            where c.id = any(@ids) and {where}
            """, Args(new { ids = candidates, qv, s_closed = closed }), cancellationToken: ct))).ToList();
        // the connection goes back to the pool before the reranker is asked (it may wait in the AI queue)
        await c.DisposeAsync();

        var maxFused = fused.Values.Max(v => v.Score);
        foreach (var p in rows)
        {
            var f = fused[p.ChunkId];
            p.Fused = f.Score;
            p.Ranks = f.Ranks;
            p.Coverage = QueryText.Coverage(terms, DocText.IndexNormalize((p.Heading ?? "") + " " + p.Content));
            p.Snippet = QueryText.Snippet(p.Content, terms);
        }

        var reranked = false;
        // only passages a model may read for the person go to the reranker
        var modelMayRead = libs.Where(l => !closed.Contains(l.Id)).Select(l => l.Id).ToHashSet();
        var open = rows.Where(r => modelMayRead.Contains(r.LibraryId)).ToList();
        if (open.Count > 1 && ai.IsAvailable(AiCapability.Rerank))
        {
            try
            {
                var top = open.OrderByDescending(r => r.Fused).Take(20).ToList();
                var scores = await ai.Rerank(query, top.Select(r => Chunker.EmbeddingInput(r.Heading, r.Content.Length > 1500 ? r.Content[..1500] : r.Content)).ToList(),
                    new AiCaller(who.User?.Id, "docs.rerank", priority), ct);
                if (scores.Length == top.Count)
                {
                    var squash = scores.Any(x => x is < 0 or > 1);
                    for (var i = 0; i < top.Count; i++) top[i].Rerank = squash ? 1 / (1 + Math.Exp(-scores[i])) : scores[i];
                    rows = [.. top, .. rows.Where(r => !modelMayRead.Contains(r.LibraryId)).OrderByDescending(r => r.Fused).Take(20)];
                    reranked = true;
                }
            }
            catch (AiUnavailableException) { }
            catch (AiBusyException) { }
            catch (Exception e) { log.LogWarning(e, "rerank failed; using fused ranking"); }
        }

        var minVec = Math.Clamp(s.MinVectorSimilarity, 0.05, 0.95);
        foreach (var p in rows)
        {
            double vecRel = 0;
            if (p.Vsim is { } v) vecRel = v >= minVec ? 0.5 + 0.5 * (v - minVec) / (1 - minVec) : 0.5 * Math.Max(0, v) / minVec;
            p.Relevance = p.Rerank ?? Math.Max(p.Coverage, vecRel);
            p.Score = reranked ? p.Relevance : 0.6 * p.Relevance + 0.4 * (p.Fused / maxFused);
        }
        // the same text more than once (one file uploaded to several libraries, a copy in another folder): keep the best
        var seen = new HashSet<string>();
        var ordered = rows.OrderByDescending(r => r.Score).ThenByDescending(r => r.Fused)
            .Where(r => seen.Add(DocText.IndexNormalize(r.Content).Replace(" ", "")))
            .Take(limit).ToList();
        var best = ordered.Count == 0 ? 0 : ordered.Max(r => r.Relevance);
        return new SearchResult(ordered, terms, best >= s.MinRelevance, qv is not null, reranked, best);
    }
}
