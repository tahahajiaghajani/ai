using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Jobs;

namespace Raval.Modules.Documents;

/// <summary>
/// docs.reindex (lane ingest, one job per library): re-indexes every visible version of a library as bulk work (off-peak
/// or on an idle machine), fed into the ingest lane no faster than the bulk backlog of the person who asked — and of the
/// lane — has room for (<see cref="Backlog"/>): a library of any size never queues past the caps, and people's own uploads
/// never wait behind it. Each run queues the next versions after its cursor (version ids in order) and goes on, or waits a
/// minute for room.
/// </summary>
public sealed class LibraryReindexJob(Db db, Backlog backlog) : IJobHandler
{
    public const string KindName = "docs.reindex";
    /// <summary>Versions queued in one run at most.</summary>
    public const int Batch = 500;
    public string Kind => KindName;
    public string Lane => Lanes.Ingest;
    /// <summary>Besides ids (the library, the cursor): how many were queued — the work, not its content.</summary>
    public IReadOnlyCollection<string> ShownFields => ["queued"];

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var library = job.Get<Guid>("libraryId");
        var after = job.Get<Guid?>("after", null);
        var queued = job.Get("queued", 0L);
        var (fits, picked, last, added) = await db.Tx(async (c, tx) =>
        {
            var (room, _) = await backlog.Room(c, tx, Lanes.Ingest, job.OwnerId ?? Guid.Empty, Batch, bulk: true, ct);
            if (room <= 0) return (0, 0, (Guid?)null, 0);
            var r = await c.QuerySingleAsync<(int Picked, Guid? Last, int Added)>(tx.Cmd("""
                with batch as (
                  select v.id from docs.documents d
                  join docs.document_versions v on v.id in (d.current_version_id, d.published_version_id)
                  where d.library_id = @library and d.deleted_at is null and (@after::uuid is null or v.id > @after)
                  order by v.id limit @room
                ), added as (
                  insert into core.jobs (id, lane, kind, payload, priority, owner_id, dedupe_key, max_attempts)
                  select gen_random_uuid(), 'ingest', @ingest, jsonb_build_object('versionId', b.id, 'bulk', true), -10, @owner, @ingest || ':' || b.id, 3
                  from batch b
                  on conflict (dedupe_key) where dedupe_key is not null and status in ('queued','running') do nothing
                  returning 1
                )
                select (select count(*)::int from batch), (select id from batch order by id desc limit 1), (select count(*)::int from added)
                """, new { library, after, room = (int)room, owner = job.OwnerId, ingest = DocumentService.IngestKind }, ct));
            if (r.Added > 0) await c.ExecuteAsync(tx.Cmd("select pg_notify(@ch, 'ingest')", new { ch = JobQueue.Channel }, ct));
            return ((int)room, r.Picked, r.Last, r.Added);
        }, ct);
        // the lane holds as much bulk work as it may: the next run sees whether some of it has run since
        if (fits == 0) return JobOutcome.Defer(TimeSpan.FromMinutes(1));
        backlog.Queued(Lanes.Ingest, bulk: true, added);
        queued += added;
        // fewer than there was room for: that was the last of the library
        if (picked < fits || last is null) return JobOutcome.Done(new JsonObject { ["queued"] = queued });
        return JobOutcome.Continue(TimeSpan.Zero, new JsonObject { ["libraryId"] = library.ToString(), ["after"] = last.ToString(), ["queued"] = queued });
    }
}
