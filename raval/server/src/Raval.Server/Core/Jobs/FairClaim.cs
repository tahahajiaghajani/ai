using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;

namespace Raval.Core.Jobs;

/// <summary>
/// How a lane's free workers are given out. Priority comes first: the jobs of the highest priority with due work go
/// before any of a lower one (negative priorities are bulk work and are left out unless bulk may run). Inside one
/// priority the owners take turns: every owner with due jobs gets one job before any owner gets a second, the turns go
/// round in owner order from where the last claim of that lane and priority stopped, and each owner's oldest due job
/// goes first. Jobs without an owner (the system's) share one turn.
/// <para>
/// A claim costs the same whatever the backlog: the owners are found by a skip scan of <c>jobs_fair_idx</c> (lane,
/// priority, owner, run_at; migration 0021), one index probe per owner, and at most as many owners and jobs per owner
/// are read as the claim has workers to fill. The turns are kept by each server for itself; two servers serving one
/// lane each go round, so an owner may get a turn on each.
/// </para>
/// </summary>
internal sealed class FairClaim
{
    /// <summary>The owner a job's turn belongs to, exactly as <c>jobs_fair_idx</c> indexes it.</summary>
    internal const string OwnerKey = "coalesce(owner_id, '00000000-0000-0000-0000-000000000000'::uuid)";

    /// <summary>Where the turns of a lane and priority stopped: the owner who had the last one.</summary>
    private readonly ConcurrentDictionary<(string Lane, int Priority), Guid> _turns = new();

    internal sealed class Job
    {
        public Guid Id { get; set; }
        public string Lane { get; set; } = "";
        public string Kind { get; set; } = "";
        public JsonObject? Payload { get; set; }
        public int Attempts { get; set; }
        public int MaxAttempts { get; set; }
        public int Priority { get; set; }
        public Guid? OwnerId { get; set; }
        /// <summary>The round of its owner's turns this job was claimed in (1 = the owner's first job of the claim).</summary>
        public long Round { get; set; }
        /// <summary>Its owner's place in the order of turns of this claim.</summary>
        public int Turn { get; set; }
        /// <summary>When this claim started the run: the run's own mark on the job (<c>run_started_at</c>). The worker
        /// renews the lease and records the outcome only while the job still bears it, so a run of a job that was
        /// cancelled and then run again never writes over the run after it, even on the same server.</summary>
        public DateTime RunStartedAt { get; set; }
    }

    /// <summary>The priorities with due jobs in the lane, highest first: one index probe each, never a scan of the backlog
    /// (bulk work below 0 is not even looked at unless <paramref name="bulk"/>).</summary>
    internal const string ClassesSql = """
        with recursive c (p) as (
          (select priority from core.jobs
            where lane = @lane and status = 'queued' and run_at <= now() and priority >= @floor
            order by priority desc limit 1)
          union all
          select (select priority from core.jobs
                   where lane = @lane and status = 'queued' and run_at <= now() and priority >= @floor and priority < c.p
                   order by priority desc limit 1)
          from c where c.p is not null
        )
        select p from c where p is not null
        """;

    /// <summary>
    /// Claims up to @n due jobs of one priority: the owners after @cursor (up to @n of them, one index probe each), then
    /// from the first owner round to @cursor; each of their oldest @n jobs; picked by round, then by turn.
    /// </summary>
    internal const string ClassSql = $$"""
        with recursive
        after (k, depth) as (
          (select f.k, 1 from (
             select {{OwnerKey}} as k from core.jobs
              where lane = @lane and status = 'queued' and priority = @priority and run_at <= now() and {{OwnerKey}} > @cursor
              order by {{OwnerKey}} limit 1) f)
          union all
          select x.k, a.depth + 1 from after a cross join lateral (
             select {{OwnerKey}} as k from core.jobs
              where lane = @lane and status = 'queued' and priority = @priority and run_at <= now() and {{OwnerKey}} > a.k
              order by {{OwnerKey}} limit 1) x
          where a.depth < @n
        ),
        upto (k, depth) as (
          (select f.k, 1 from (
             select {{OwnerKey}} as k from core.jobs
              where lane = @lane and status = 'queued' and priority = @priority and run_at <= now() and {{OwnerKey}} <= @cursor
              order by {{OwnerKey}} limit 1) f
            where (select count(*) from after) < @n)
          union all
          select x.k, u.depth + 1 from upto u cross join lateral (
             select {{OwnerKey}} as k from core.jobs
              where lane = @lane and status = 'queued' and priority = @priority and run_at <= now()
                and {{OwnerKey}} > u.k and {{OwnerKey}} <= @cursor
              order by {{OwnerKey}} limit 1) x
          where u.depth < @n
        ),
        owners (k, turn) as (
          select k, depth from after
          union all
          select k, depth + @n from upto
        ),
        cand as (
          select x.id, o.turn, x.round from owners o cross join lateral (
             select id, row_number() over (order by run_at) as round from core.jobs
              where lane = @lane and status = 'queued' and priority = @priority and run_at <= now() and {{OwnerKey}} = o.k
              order by run_at limit @n) x
        ),
        pick as (
          -- the status is checked again here: under the row lock PostgreSQL re-evaluates only this query's own
          -- conditions on the newest row version, so a job cancelled (or claimed by another server) after the
          -- statement's snapshot is skipped instead of being set back to running
          select j.id, cand.turn, cand.round from core.jobs j join cand on cand.id = j.id
          where j.status = 'queued' and j.run_at <= now()
          order by cand.round, cand.turn
          limit @n
          for update of j skip locked
        )
        update core.jobs j
           set status = 'running', locked_by = @worker, locked_until = now() + @lease, attempts = j.attempts + 1,
               started_at = coalesce(j.started_at, now()), run_started_at = now()
          from pick where j.id = pick.id and j.status = 'queued'
        returning j.id, j.lane, j.kind, j.payload, j.attempts, j.max_attempts, j.priority, j.owner_id, pick.round, pick.turn, j.run_started_at
        """;

    /// <summary>Claims up to <paramref name="n"/> due jobs of the lane for <paramref name="worker"/> (see the class).</summary>
    internal async Task<List<Job>> Claim(NpgsqlConnection c, string lane, int n, bool bulk, string worker, TimeSpan lease, CancellationToken ct)
    {
        var jobs = new List<Job>();
        if (n <= 0) return jobs;
        var classes = await c.QueryAsync<int>(new CommandDefinition(ClassesSql, new { lane, floor = bulk ? int.MinValue : 0 }, cancellationToken: ct));
        foreach (var priority in classes)
        {
            var cursor = _turns.GetValueOrDefault((lane, priority));
            var got = (await c.QueryAsync<Job>(new CommandDefinition(ClassSql,
                new { lane, priority, n = n - jobs.Count, cursor, worker, lease }, cancellationToken: ct))).ToList();
            // the next claim of this priority starts after the owner who had the last turn of this one
            if (got.Count > 0) _turns[(lane, priority)] = got.MaxBy(j => (j.Round, j.Turn))!.OwnerId ?? Guid.Empty;
            jobs.AddRange(got);
            if (jobs.Count >= n) break;
        }
        return jobs;
    }
}
