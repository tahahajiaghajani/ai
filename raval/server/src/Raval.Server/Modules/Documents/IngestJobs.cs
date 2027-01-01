using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Documents.Extraction;

namespace Raval.Modules.Documents;

/// <summary>
/// docs.ingest (lane ingest, one job per document version): text extraction → structure-aware chunks with
/// <c>tsv = core.fa_tsv(…)</c> → embeddings queued. A version whose file was indexed before (restore, same file
/// uploaded again) reuses those chunks. Images and scanned PDFs are "skipped"; unreadable files "failed" with a
/// Persian reason on the document. Full-text search works as soon as the chunks are stored.
/// </summary>
public sealed class IngestJob(Db db, BlobStore blobs, IAiGateway ai, JobQueue queue, SettingsService settings, LiveEvents live, ILogger<IngestJob> log) : IJobHandler
{
    public const string KindName = "docs.ingest";
    public string Kind => KindName;
    public string Lane => Lanes.Ingest;

    private sealed class Target
    {
        public Guid Id { get; set; }
        public Guid DocumentId { get; set; }
        public Guid BlobId { get; set; }
        public string? FileName { get; set; }
        public string Sha256 { get; set; } = "";
        public Guid LibraryId { get; set; }
        public Guid? CurrentVersionId { get; set; }
        public Guid? PublishedVersionId { get; set; }
        public DateTime? DeletedAt { get; set; }
        public string DocName { get; set; } = "";
        public JsonObject? LibrarySettings { get; set; }
    }

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        try { return await Index(job, ct); }
        catch (Exception e) when (job.LastAttempt && (e is not OperationCanceledException || job.OutOfTime))
        {
            // the last attempt failed (database, disk, the run's time limit): the version is marked failed instead of staying
            // «indexing» for ever (a summary job would wait for it); the job itself is recorded as dead with the error
            log.LogWarning(e, "indexing of version {Version} failed for good", job.Get<Guid>("versionId"));
            await MarkFailed(job.Get<Guid>("versionId"), "نمایه‌سازی این نسخه پس از چند بار تلاش انجام نشد؛ «نمایه‌سازی دوباره» را بزنید.");
            throw;
        }
    }

    private async Task MarkFailed(Guid versionId, string error)
    {
        await db.Exec("update docs.document_versions set index_status = 'failed', index_error = @error, indexed_at = now() where id = @versionId and index_status in ('pending','indexing')",
            new { versionId, error }, CancellationToken.None);
        await db.Exec("update docs.documents set index_status = 'failed', index_error = @error where current_version_id = @versionId and index_status in ('pending','indexing')",
            new { versionId, error }, CancellationToken.None);
    }

    private async Task<JobOutcome> Index(JobContext job, CancellationToken ct)
    {
        var versionId = job.Get<Guid>("versionId");
        var bulk = job.Get("bulk", false);
        var t = await db.One<Target>("""
            select v.id, v.document_id, v.blob_id, v.file_name, b.sha256, d.library_id, d.current_version_id, d.published_version_id, d.deleted_at,
                   d.name as doc_name, l.settings as library_settings
            from docs.document_versions v join docs.documents d on d.id = v.document_id join core.blobs b on b.id = v.blob_id
            join docs.libraries l on l.id = d.library_id
            where v.id = @versionId
            """, new { versionId }, ct);
        if (t is null) return JobOutcome.Done(new JsonObject { ["skipped"] = "version not found" });
        if (t.Id != t.CurrentVersionId && t.Id != t.PublishedVersionId) return JobOutcome.Done(new JsonObject { ["skipped"] = "not a visible version" });
        var s = await settings.Get<DocumentSettings>(ct);
        await SetStatus(t, "indexing", null, ct);

        int count;
        var donor = await db.Scalar<Guid?>("""
            select v.id from docs.document_versions v join core.blobs b on b.id = v.blob_id
            where b.sha256 = @sha and v.id <> @versionId and v.index_status = 'indexed' and exists (select 1 from docs.chunks c where c.version_id = v.id)
            limit 1
            """, new { sha = t.Sha256, versionId }, ct);
        if (donor is { } from)
        {
            count = await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("delete from docs.chunks where version_id = @versionId", new { versionId }, ct));
                var n = await c.ExecuteAsync(tx.Cmd("""
                    insert into docs.chunks (document_id, version_id, ord, heading, page, page_end, content, tokens, kind, tsv, embedding, embed_model)
                    select @doc, @versionId, ord, heading, page, page_end, content, tokens, kind, tsv, embedding, embed_model
                    from docs.chunks where version_id = @from
                    """, new { doc = t.DocumentId, versionId, from }, ct));
                await c.ExecuteAsync(tx.Cmd("""
                    update docs.document_versions v set index_status = 'indexed', index_error = o.index_error, pages = o.pages, chars = o.chars, indexed_at = now()
                    from docs.document_versions o where o.id = @from and v.id = @versionId
                    """, new { from, versionId }, ct));
                await c.ExecuteAsync(tx.Cmd("update docs.documents set index_status = 'indexed', index_error = null where id = @doc and current_version_id = @versionId",
                    new { doc = t.DocumentId, versionId }, ct));
                return n;
            }, ct);
        }
        else
        {
            var blob = await blobs.Get(t.BlobId, ct);
            ExtractedText x;
            try
            {
                if (blob is null) throw new ExtractionException("فایل این نسخه در مخزن پیدا نشد.");
                await blobs.Here(blob, ct);
                x = await Task.Run(() =>
                {
                    using var stream = blobs.Open(blob);
                    return TextExtractor.Extract(stream, t.FileName ?? blob.FileName, Math.Max(10_000, s.MaxExtractChars), ct);
                }, ct);
            }
            catch (ExtractionException e)
            {
                log.LogInformation(e.InnerException, "document version {Version} could not be read: {Message}", versionId, e.Message);
                await Clear(versionId, ct);
                await SetStatus(t, "failed", e.Message, ct);
                await Changed(job, t, "failed");
                return JobOutcome.Done(new JsonObject { ["failed"] = e.Message });
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // the stored file (or its folder) is gone: no retry brings it back
                await Clear(versionId, ct);
                await SetStatus(t, "failed", "فایل این نسخه در مخزن پیدا نشد.", ct);
                await Changed(job, t, "failed");
                return JobOutcome.Done(new JsonObject { ["failed"] = "blob file missing" });
            }
            if (x.SkipReason is not null)
            {
                await Clear(versionId, ct);
                await SetStatus(t, "skipped", x.SkipReason, ct, x.Pages);
                await Changed(job, t, "skipped");
                return JobOutcome.Done(new JsonObject { ["skipped"] = x.SkipReason });
            }
            var chunks = Chunker.Split(x.Blocks, ChunkOptions.From(s));
            var warning = x.Truncated ? "فایل بیش از حد بزرگ بود؛ فقط بخش نخست آن نمایه شد." : null;
            count = chunks.Count;
            await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("delete from docs.chunks where version_id = @versionId", new { versionId }, ct));
                foreach (var part in chunks.Chunk(500))
                    await c.ExecuteAsync(tx.Cmd("""
                        insert into docs.chunks (document_id, version_id, ord, heading, page, page_end, content, tokens, kind, tsv)
                        select @doc, @versionId, x.ord, x.heading, x.page, x.page_end, x.content, x.tokens, x.kind, docs.chunk_tsv(x.heading, x.content)
                        from unnest(@ords::int[], @headings::text[], @pages::int[], @pageEnds::int[], @contents::text[], @tokens::int[], @kinds::text[])
                             as x(ord, heading, page, page_end, content, tokens, kind)
                        """, new
                    {
                        doc = t.DocumentId, versionId,
                        ords = part.Select(p => p.Ord).ToArray(), headings = part.Select(p => p.Heading).ToArray(),
                        pages = part.Select(p => p.Page).ToArray(), pageEnds = part.Select(p => p.PageEnd).ToArray(),
                        contents = part.Select(p => p.Content).ToArray(), tokens = part.Select(p => p.Tokens).ToArray(), kinds = part.Select(p => p.Kind).ToArray(),
                    }, ct));
                await c.ExecuteAsync(tx.Cmd("""
                    update docs.document_versions set index_status = 'indexed', index_error = @warning, pages = @pages, chars = @chars, indexed_at = now() where id = @versionId
                    """, new { versionId, warning, pages = x.Pages, chars = x.Chars }, ct));
                await c.ExecuteAsync(tx.Cmd("update docs.documents set index_status = 'indexed', index_error = @warning where id = @doc and current_version_id = @versionId",
                    new { doc = t.DocumentId, versionId, warning }, ct));
            }, ct);
        }

        // chunks of versions nobody sees any more
        await db.Exec("""
            delete from docs.chunks c using docs.documents d
            where d.id = @doc and c.document_id = d.id and c.version_id <> d.current_version_id and c.version_id is distinct from d.published_version_id
            """, new { doc = t.DocumentId }, ct);
        // only a library whose AI is on (and neither confidential nor secret) reaches a model: embeddings, summaries;
        // the others are searched by full text and trigrams (the sweep embeds what is there when its AI is turned on)
        var library = Raval.Modules.Documents.LibrarySettings.From(t.LibrarySettings);
        if (count > 0 && library.AiOpen && ai.IsAvailable(AiCapability.Embed) && ai.EmbeddingModel is not null)
            await queue.Enqueue(Lanes.Ingest, EmbedJob.KindName, new { versionId, bulk },
                new EnqueueOptions(bulk ? -10 : 0, OwnerId: job.OwnerId, DedupeKey: "docs.embed:" + versionId), ct: ct);
        if (count > 0 && library.AutoSummary && library.AiOpen && ai.IsAvailable(AiCapability.Chat))
            await queue.Enqueue(Lanes.Ai, SummaryJob.KindName, new { documentId = t.DocumentId },
                new EnqueueOptions(0, OwnerId: job.OwnerId, DedupeKey: "docs.summarize:" + t.DocumentId), ct: ct);
        await Changed(job, t, "indexed");
        return JobOutcome.Done(new JsonObject { ["chunks"] = count, ["reused"] = donor is not null });
    }

    private Task Clear(Guid versionId, CancellationToken ct) => db.Exec("delete from docs.chunks where version_id = @versionId", new { versionId }, ct);

    private async Task SetStatus(Target t, string status, string? error, CancellationToken ct, int? pages = null)
    {
        await db.Exec("update docs.document_versions set index_status = @status, index_error = @error, pages = coalesce(@pages, pages), indexed_at = case when @status = 'indexing' then indexed_at else now() end where id = @id",
            new { status, error, id = t.Id, pages }, ct);
        await db.Exec("update docs.documents set index_status = @status, index_error = @error where id = @doc and current_version_id = @id",
            new { status, error, doc = t.DocumentId, id = t.Id }, ct);
    }

    private async Task Changed(JobContext job, Target t, string status)
    {
        if (job.OwnerId is not { } owner) return;
        try { await live.ToUser(owner, "documents.changed", new { documentId = t.DocumentId, status }); } catch { /* best effort */ }
    }
}

/// <summary>docs.embed (lane ingest): embeddings of a version's chunks in batches through the AI gateway
/// (Background, or Bulk for re-indexing). Without an embedding model the chunks stay full-text only, as do those of a
/// library whose AI is off, confidential and secret ones included (never given to a model).</summary>
public sealed class EmbedJob(Db db, IAiGateway ai, VectorIndexes vectors, SettingsService settings) : IJobHandler
{
    public const string KindName = "docs.embed";
    public string Kind => KindName;
    public string Lane => Lanes.Ingest;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var versionId = job.Get<Guid>("versionId");
        var bulk = job.Get("bulk", false);
        if (!ai.IsAvailable(AiCapability.Embed) || ai.EmbeddingModel is not { Length: > 0 } model || ai.EmbeddingDimensions <= 0)
            return JobOutcome.Done(new JsonObject { ["skipped"] = "no embedding model" });
        var dims = ai.EmbeddingDimensions;
        // read when it runs: the library's AI may have been turned off (or the library classified) since it was queued
        if (!await db.Scalar<bool>($"""
            select exists(select 1 from docs.document_versions v join docs.documents d on d.id = v.document_id join docs.libraries l on l.id = d.library_id
                          where v.id = @versionId and {LibrarySettings.AiOpenSql("l")})
            """, new { versionId }, ct))
            return JobOutcome.Done(new JsonObject { ["skipped"] = "the library's AI is off" });
        await vectors.Ensure(model, dims, ct);
        var size = Math.Clamp((await settings.Get<DocumentSettings>(ct)).EmbedBatch, 1, 256);
        var rows = (await db.Query<(long Id, string? Heading, string Content)>("""
            select id, heading, content from docs.chunks
            where version_id = @versionId and (embedding is null or embed_model is distinct from @model)
            order by ord limit @size
            """, new { versionId, model, size }, ct)).ToList();
        if (rows.Count == 0) return JobOutcome.Done();
        float[][] vectorsOut;
        try
        {
            vectorsOut = await ai.Embed(rows.Select(r => Chunker.EmbeddingInput(r.Heading, r.Content)).ToList(),
                new AiCaller(job.OwnerId, "docs.embed", bulk ? AiPriority.Bulk : AiPriority.Background), ct);
        }
        catch (AiUnavailableException)
        {
            return JobOutcome.Done(new JsonObject { ["skipped"] = "embedding model unavailable" }); // the sweep tries again later
        }
        // the model worked on it until the deadline: a failed attempt, not "busy" (asked again for ever otherwise)
        catch (AiBusyException e) when (e.ModelTimedOut)
        {
            return JobOutcome.Retry(e.Message, TimeSpan.FromSeconds(Math.Clamp(e.RetryAfterSeconds, 5, 600)));
        }
        // busy: not now — the run gives back its own attempt only (Continue would start the count again)
        catch (AiBusyException e)
        {
            return JobOutcome.Defer(TimeSpan.FromSeconds(Math.Clamp(e.RetryAfterSeconds, 5, 600)));
        }
        if (vectorsOut.Length != rows.Count || vectorsOut.Any(v => v.Length != dims))
            return JobOutcome.Fail($"embedding model returned {vectorsOut.Length} vectors / wrong dimension (expected {dims})");
        await db.Exec("""
            update docs.chunks c set embedding = x.v::vector, embed_model = @model
            from unnest(@ids::bigint[], @vecs::text[]) as x(id, v) where c.id = x.id
            """, new { model, ids = rows.Select(r => r.Id).ToArray(), vecs = vectorsOut.Select(VectorIndexes.ToText).ToArray() }, ct);
        return rows.Count == size ? JobOutcome.Continue(TimeSpan.Zero) : JobOutcome.Done(new JsonObject { ["embedded"] = rows.Count });
    }
}

/// <summary>docs.embed-sweep (recurring, and queued when a library's AI is turned on): makes sure the active model has
/// its vector index, queues chunks that were never embedded (model was down, the library's AI was off) and re-embeds
/// chunks of an older model (Bulk), then drops unused indexes. Chunks of libraries whose AI is off are not embedded; their
/// vectors of an older model are dropped (those of the active model are kept, unused, for when it is turned on again).</summary>
public sealed class EmbedSweepJob(Db db, IAiGateway ai, JobQueue queue, VectorIndexes vectors) : IJobHandler
{
    public const string KindName = "docs.embed-sweep";
    public string Kind => KindName;
    public string Lane => Lanes.Ingest;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct) => JobOutcome.Done(await Sweep(ct));

    public async Task<JsonObject> Sweep(CancellationToken ct = default)
    {
        if (!ai.IsAvailable(AiCapability.Embed) || ai.EmbeddingModel is not { Length: > 0 } model || ai.EmbeddingDimensions <= 0)
            return new JsonObject { ["skipped"] = "no embedding model" };
        await vectors.Ensure(model, ai.EmbeddingDimensions, ct);
        var old = (await db.Query<string>("select distinct model from docs.vector_indexes where model <> @model", new { model }, ct)).ToArray();
        var open = LibrarySettings.AiOpenSql("l");
        // vectors of an older model in a library whose AI is off are never used nor made again (its AI turned on, the
        // missing ones are made with the active model): dropped, so the older model's index can go
        var dropped = old.Length == 0 ? 0 : await db.Exec($"""
            update docs.chunks set embedding = null, embed_model = null
            where id in (select c.id from docs.chunks c join docs.documents d on d.id = c.document_id join docs.libraries l on l.id = d.library_id
                         where c.embed_model = any(@old) and not {open} limit 5000)
            """, new { old }, ct);
        var stale = old.Length == 0 ? [] : (await db.Query<Guid>($"""
            select distinct c.version_id from docs.chunks c join docs.documents d on d.id = c.document_id and d.deleted_at is null
            join docs.libraries l on l.id = d.library_id
            where c.embed_model = any(@old) and {open} limit 500
            """, new { old }, ct)).ToList();
        var missing = (await db.Query<Guid>($"""
            select distinct c.version_id from docs.chunks c join docs.documents d on d.id = c.document_id and d.deleted_at is null
            join docs.libraries l on l.id = d.library_id
            where c.embedding is null and {open} limit 500
            """, ct: ct)).ToList();
        foreach (var v in missing.Except(stale))
            await queue.Enqueue(Lanes.Ingest, EmbedJob.KindName, new { versionId = v, bulk = false }, new EnqueueOptions(0, DedupeKey: "docs.embed:" + v), ct: ct);
        foreach (var v in stale)
            await queue.Enqueue(Lanes.Ingest, EmbedJob.KindName, new { versionId = v, bulk = true }, new EnqueueOptions(-10, DedupeKey: "docs.embed:" + v), ct: ct);
        await vectors.DropUnused(model, ct);
        return new JsonObject { ["missing"] = missing.Count, ["stale"] = stale.Count, ["dropped"] = dropped };
    }
}

/// <summary>docs.purge (daily, lane system): recycle-bin items older than the retention period are deleted for good,
/// in either stage, with the files nothing else uses; deleted libraries that old are handed to their purge job.</summary>
public sealed class RecyclePurgeJob(Db db, SettingsService settings, AuditService audit, BlobStore blobs, JobQueue queue, AccessService access) : IJobHandler
{
    public const string KindName = "docs.purge";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var days = (await settings.Get<DocumentSettings>(ct)).RecycleBinDays;
        if (days <= 0) return JobOutcome.Done(new JsonObject { ["skipped"] = "kept forever" });
        var cutoff = DateTime.UtcNow.AddDays(-days);
        // deleted libraries: their documents go with them, a batch at a time (LibraryPurgeJob)
        var libraries = (await db.Query<Guid>("select id from docs.libraries where deleted_at < @cutoff and purge_requested_at is null", new { cutoff }, ct)).ToList();
        foreach (var l in libraries)
            await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("update docs.libraries set purge_requested_at = now() where id = @l", new { l }, ct));
                await LibraryService.QueueLibraryPurge(queue, tx, l, null, ct);
            }, ct);
        var batches = (await db.Query<Guid>("""
            select distinct f.delete_batch from docs.folders f join docs.libraries l on l.id = f.library_id
            where f.deleted_at < @cutoff and f.delete_batch is not null and l.deleted_at is null
            """, new { cutoff }, ct)).ToList();
        var kept = new List<Guid>();
        var files = new List<Guid>();
        foreach (var b in batches)
        {
            // a deleted tree that still holds something live is left for a person to sort out (PurgeBatch says what)
            try { files.AddRange(await db.Tx(async (_, tx) => await LibraryService.PurgeBatch(tx, b, ct), ct)); }
            catch (ApiException e) when (e.Status == 409) { kept.Add(b); }
        }
        var docs = (await db.Query<Guid>("""
            select d.id from docs.documents d join docs.libraries l on l.id = d.library_id where d.deleted_at < @cutoff and l.deleted_at is null
            """, new { cutoff }, ct)).ToArray();
        foreach (var part in docs.Chunk(200)) files.AddRange(await db.Tx(async (_, tx) => await LibraryService.PurgeDocuments(tx, part, ct), ct));
        var removed = await blobs.Collect(files, ct);
        access.InvalidateSecurables();
        var purged = batches.Count - kept.Count;
        if (purged + docs.Length + libraries.Count > 0 || kept.Count > 0)
            await audit.Write(UserContext.System(), "documents.recycle_purged", "library", null,
                new { folders = purged, documents = docs.Length, libraries = libraries.Count, files = removed, days, kept }, ct: ct);
        return JobOutcome.Done(new JsonObject { ["folders"] = purged, ["documents"] = docs.Length, ["libraries"] = libraries.Count, ["files"] = removed, ["kept"] = kept.Count });
    }
}

/// <summary>
/// docs.library_purge (lane system): deletes a deleted library for good — a batch of documents per step (their
/// versions, chunks, unique securables and the files nothing else uses), so a large library never holds one long
/// transaction — then its folders, its securables and itself. Queued by the workspace's recycle bin or the daily
/// docs.purge; the library is marked purge_requested_at and no longer restored.
/// </summary>
public sealed class LibraryPurgeJob(Db db, BlobStore blobs, AuditService audit, AccessService access) : IJobHandler
{
    public const string KindName = "docs.library_purge";
    public string Kind => KindName;
    public string Lane => Lanes.System;
    private const int BatchSize = 200;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var libraryId = job.Get<Guid>("libraryId");
        var lib = await db.One<LibraryRow>("select * from docs.libraries where id = @libraryId", new { libraryId }, ct);
        if (lib is null) return JobOutcome.Done(new JsonObject { ["skipped"] = "gone" });
        if (lib.DeletedAt is null || lib.PurgeRequestedAt is null) return JobOutcome.Done(new JsonObject { ["skipped"] = "not deleted" });
        var ids = (await db.Query<Guid>("select id from docs.documents where library_id = @libraryId limit @n", new { libraryId, n = BatchSize }, ct)).ToArray();
        if (ids.Length > 0)
        {
            var files = await db.Tx(async (_, tx) => await LibraryService.PurgeDocuments(tx, ids, ct, anyState: true), ct);
            await blobs.Collect(files, ct);
            access.InvalidateSecurables();
            return JobOutcome.Continue(TimeSpan.Zero, job.Payload);
        }
        await db.Tx(async (c, tx) =>
        {
            var secs = (await c.QueryAsync<Guid>(tx.Cmd("select securable_id from docs.folders where library_id = @libraryId and securable_id is not null",
                new { libraryId }, ct))).Append(lib.SecurableId).ToArray();
            // the folders go with the library (on delete cascade), then its securables (with their grants)
            await c.ExecuteAsync(tx.Cmd("delete from docs.libraries where id = @libraryId", new { libraryId }, ct));
            await c.ExecuteAsync(tx.Cmd("delete from iam.securables where id = any(@secs)", new { secs }, ct));
            await audit.Write(UserContext.System(), "documents.library_purged", "library", libraryId.ToString(),
                new { lib.Key, lib.Name, requestedBy = job.OwnerId, lib.DeletedAt, lib.DeletedBy }, lib.WorkspaceId, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return JobOutcome.Done(new JsonObject { ["purged"] = libraryId.ToString() });
    }
}
