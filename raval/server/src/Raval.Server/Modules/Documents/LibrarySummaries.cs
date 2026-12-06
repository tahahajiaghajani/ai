using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Jobs;

namespace Raval.Modules.Documents;

/// <summary>
/// docs.summarize-library (lane ai, one job per library): the documents a library already holds without a summary when
/// its automatic summaries are switched on are summarised as bulk work (<see cref="SummaryJob"/>), fed into the AI lane no
/// faster than the bulk backlog of the person who switched them on — and of the lane — has room for (<see cref="Backlog"/>),
/// as a reindex is (<see cref="LibraryReindexJob"/>): a library of any size never queues past the caps, and people's own
/// requests never wait behind it. Each run queues the next documents after its cursor (document ids in order) and goes on,
/// or waits a minute for room; it stops once the summaries are switched off again, the library's AI is closed or the
/// library is deleted.
/// </summary>
public sealed class LibrarySummaryJob(Db db, Backlog backlog) : IJobHandler
{
    public const string KindName = "docs.summarize-library";
    /// <summary>Documents queued in one run at most.</summary>
    public const int Batch = 200;
    public string Kind => KindName;
    public string Lane => Lanes.Ai;
    /// <summary>Besides ids (the library, the cursor): how many were queued — the work, not its content.</summary>
    public IReadOnlyCollection<string> ShownFields => ["queued", "stopped"];

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var library = job.Get<Guid>("libraryId");
        var after = job.Get<Guid?>("after", null);
        var queued = job.Get("queued", 0L);
        var lib = await db.One<LibraryRow>("select * from docs.libraries where id = @library and deleted_at is null", new { library }, ct);
        if (lib is not { Parsed: { AutoSummary: true, AiOpen: true } })
            return JobOutcome.Done(new JsonObject { ["queued"] = queued, ["stopped"] = true });
        var (fits, picked, last, added) = await db.Tx(async (c, tx) =>
        {
            var (room, _) = await backlog.Room(c, tx, Lanes.Ai, job.OwnerId ?? Guid.Empty, Batch, bulk: true, ct);
            if (room <= 0) return (0, 0, (Guid?)null, 0);
            var r = await c.QuerySingleAsync<(int Picked, Guid? Last, int Added)>(tx.Cmd("""
                with batch as (
                  select d.id from docs.documents d
                  where d.library_id = @library and d.deleted_at is null and d.summary is null and (@after::uuid is null or d.id > @after)
                  order by d.id limit @room
                ), added as (
                  insert into core.jobs (id, lane, kind, payload, priority, owner_id, dedupe_key)
                  select gen_random_uuid(), 'ai', @summarize, jsonb_build_object('documentId', b.id), -5, @owner, @summarize || ':' || b.id
                  from batch b
                  on conflict (dedupe_key) where dedupe_key is not null and status in ('queued','running') do nothing
                  returning 1
                )
                select (select count(*)::int from batch), (select id from batch order by id desc limit 1), (select count(*)::int from added)
                """, new { library, after, room = (int)room, owner = job.OwnerId, summarize = SummaryJob.KindName }, ct));
            if (r.Added > 0) await c.ExecuteAsync(tx.Cmd("select pg_notify(@ch, 'ai')", new { ch = JobQueue.Channel }, ct));
            return ((int)room, r.Picked, r.Last, r.Added);
        }, ct);
        // the lane holds as much bulk work as it may: the next run sees whether some of it has run since
        if (fits == 0) return JobOutcome.Defer(TimeSpan.FromMinutes(1));
        backlog.Queued(Lanes.Ai, bulk: true, added);
        queued += added;
        // fewer than there was room for: that was the last of the library
        if (picked < fits || last is null) return JobOutcome.Done(new JsonObject { ["queued"] = queued });
        return JobOutcome.Continue(TimeSpan.Zero, new JsonObject { ["libraryId"] = library.ToString(), ["after"] = last.ToString(), ["queued"] = queued });
    }
}
