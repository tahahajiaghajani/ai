using System.Diagnostics;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Jobs;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Raval.Tests.Core;

/// <summary>
/// How the queue gives out a lane's workers (<see cref="FairClaim"/>): priority first, then the owners take turns. A
/// greedy owner's backlog never makes the others wait behind it, and a claim reads as much with a hundred thousand
/// jobs queued as with a handful. Each test has a lane of its own on a database no worker serves.
/// </summary>
public class FairClaimTests(TestDb db, ITestOutputHelper output) : IClassFixture<TestDb>
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly Guid A = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid B = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid C = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static string NewLane() => "t" + Guid.NewGuid().ToString("N")[..10];

    /// <summary>Queues <paramref name="count"/> due jobs of an owner: the first <paramref name="secondsAgo"/> seconds ago,
    /// the others a tenth of a millisecond apart after it.</summary>
    private Task Add(string lane, Guid? owner, int count, int priority = 0, double secondsAgo = 60) =>
        db.Db.Exec("""
            insert into core.jobs (id, lane, kind, owner_id, priority, run_at)
            select gen_random_uuid(), @lane, 'test.fair', @owner, @priority,
                   now() - make_interval(secs => @secondsAgo) + g * interval '100 microseconds'
            from generate_series(1, @count) g
            """, new { lane, owner, count, priority, secondsAgo });

    private async Task<List<FairClaim.Job>> Claim(FairClaim fair, string lane, int n, bool bulk = false)
    {
        await using var c = await db.Db.OpenAsync();
        return await fair.Claim(c, lane, n, bulk, "test:1", Lease, CancellationToken.None);
    }

    private static Guid Owner(FairClaim.Job j) => j.OwnerId ?? Guid.Empty;

    [DbFact]
    public async Task AGreedyOwnersBacklogDoesNotMakeTheOthersWait()
    {
        var lane = NewLane();
        // a minute ago one owner queued five thousand jobs; since then two others and the system three each
        await Add(lane, C, 5000, secondsAgo: 60);
        await Add(lane, A, 3, secondsAgo: 5);
        await Add(lane, B, 3, secondsAgo: 5);
        await Add(lane, null, 3, secondsAgo: 5);
        var fair = new FairClaim();

        var order = new List<Guid>();
        for (var i = 0; i < 12; i++) order.Add(Owner(Assert.Single(await Claim(fair, lane, 1))));
        // one job at a time, every owner has a turn in each round of four
        foreach (var round in order.Chunk(4)) Assert.Equal(4, round.Distinct().Count());
        Assert.Equal(3, order.Count(o => o == C));
        // the others are done: the greedy owner has the lane to itself
        Assert.All(await Claim(fair, lane, 8), j => Assert.Equal(C, j.OwnerId));
    }

    [DbFact]
    public async Task EveryOwnerHasATurnBeforeAnyHasASecondAndOldestJobsGoFirst()
    {
        var lane = NewLane();
        await Add(lane, A, 10, secondsAgo: 60);
        await Add(lane, B, 2, secondsAgo: 30);
        var fair = new FairClaim();

        var five = await Claim(fair, lane, 5);
        Assert.Equal(5, five.Count);
        Assert.Equal(3, five.Count(j => j.OwnerId == A));
        Assert.Equal(2, five.Count(j => j.OwnerId == B));
        var oldest = await db.Db.Query<Guid>("select id from core.jobs where lane = @lane and owner_id = @A order by run_at limit 3", new { lane, A });
        Assert.Equal(oldest.ToHashSet(), five.Where(j => j.OwnerId == A).Select(j => j.Id).ToHashSet());
        // what was claimed is running for this worker under a lease, as before
        var states = await db.Db.Query<(string Status, string LockedBy, int Attempts)>(
            "select status, locked_by, attempts from core.jobs where id = any(@ids)", new { ids = five.Select(j => j.Id).ToArray() });
        Assert.All(states, s => Assert.Equal(("running", "test:1", 1), s));
    }

    [DbFact]
    public async Task PriorityComesFirstAndATurnInAnotherPriorityCostsNoOwnerTheirs()
    {
        var lane = NewLane();
        await Add(lane, A, 3, secondsAgo: 60);
        await Add(lane, B, 3, secondsAgo: 30);
        // bulk work, older than everything: it waits for its hours
        await Add(lane, C, 3, priority: -10, secondsAgo: 90);
        var fair = new FairClaim();

        Assert.Equal(A, Owner(Assert.Single(await Claim(fair, lane, 1))));
        // someone waits for this one (a backup they started): it goes before the older work of priority 0
        await Add(lane, C, 1, priority: 10, secondsAgo: 1);
        var urgent = Assert.Single(await Claim(fair, lane, 1));
        Assert.Equal((C, 10), (Owner(urgent), urgent.Priority));
        // the turns of priority 0 go on where they stopped: B's turn, then A's
        Assert.Equal(B, Owner(Assert.Single(await Claim(fair, lane, 1))));
        Assert.Equal(A, Owner(Assert.Single(await Claim(fair, lane, 1))));

        var rest = await Claim(fair, lane, 10);
        Assert.Equal(3, rest.Count);
        Assert.All(rest, j => Assert.Equal(0, j.Priority));
        Assert.Empty(await Claim(fair, lane, 10));
        var bulk = await Claim(fair, lane, 10, bulk: true);
        Assert.Equal(3, bulk.Count);
        Assert.All(bulk, j => Assert.Equal((C, -10), (j.OwnerId!.Value, j.Priority)));
    }

    [DbFact]
    public async Task AJobCancelledOrClaimedMeanwhileIsNotTakenAgain()
    {
        var lane = NewLane();
        await Add(lane, A, 2, secondsAgo: 60);
        await Add(lane, B, 2, secondsAgo: 30);
        await db.Db.Exec("""
            update core.jobs set status = 'cancelled' where id = (select id from core.jobs where lane = @lane and owner_id = @A order by run_at limit 1);
            update core.jobs set status = 'running', locked_by = 'other:1' where id = (select id from core.jobs where lane = @lane and owner_id = @B order by run_at limit 1)
            """, new { lane, A, B });
        var all = await Claim(new FairClaim(), lane, 10);
        Assert.Equal(2, all.Count);
        Assert.Equal([A, B], all.Select(Owner).Order());
    }

    /// <summary>
    /// The benchmark: one owner has a hundred thousand jobs queued and fifty others a few each. Every claim of four workers
    /// still gives four owners a turn, and the claim reads about as many pages as with a short queue (the claim before
    /// this one ranked every due job of the lane on each call, and still served only the 200 oldest).
    /// </summary>
    [DbFact]
    public async Task AClaimReadsAsLittleWithAHundredThousandJobsQueued()
    {
        var lane = NewLane();
        await Add(lane, C, 100_000, secondsAgo: 30);
        for (var i = 0; i < 50; i++) await Add(lane, Guid.NewGuid(), 2, secondsAgo: 5);
        await Add(lane, null, 2, secondsAgo: 5);
        await db.Db.Exec("analyze core.jobs");
        var fair = new FairClaim();

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            var four = await Claim(fair, lane, 4);
            Assert.Equal(4, four.Select(Owner).Distinct().Count());
        }
        output.WriteLine($"20 claims of 4 jobs with 100 000 queued: {watch.Elapsed.TotalMilliseconds / 20:0.0} ms each");

        var many = await Pages(lane, 4);
        var smallLane = NewLane();
        await Add(smallLane, C, 100, secondsAgo: 30);
        for (var i = 0; i < 50; i++) await Add(smallLane, Guid.NewGuid(), 2, secondsAgo: 5);
        var few = await Pages(smallLane, 4);
        output.WriteLine($"pages read by a claim of 4: {many} with 100 000 queued, {few} with 200");
        Assert.True(many < 400, $"a claim read {many} pages with 100 000 jobs queued");
        Assert.True(many < few * 3 + 50, $"a claim read {many} pages with 100 000 jobs queued and {few} with 200");
    }

    /// <summary>
    /// Work that waits for later (a retry's back-off, a deferral, a timer) is not due and costs a claim nothing to pass:
    /// an owner whose hundred thousand jobs all wait for an hour is one index probe for the claim that passes their turn,
    /// not a read of the hundred thousand, and so is a priority whose jobs all wait for the priorities below it — on every
    /// claim of the lane, and every worker claims as often as it is free. Another lane's backlog, all due, is there too:
    /// the planner then expects most queued jobs to be due, as a busy server's statistics say.
    /// </summary>
    [DbFact]
    public async Task WorkThatWaitsForLaterCostsAClaimOneProbe()
    {
        await Add(NewLane(), B, 100_000, secondsAgo: 30);
        var lane = NewLane();
        // the first owner in the order of turns: every claim that starts from the beginning passes it
        var waiting = Guid.Parse("00000000-0000-0000-0000-000000000001");
        await Add(lane, waiting, 100_000, secondsAgo: -3600);
        // timers of the system an hour away, of a priority above everyone's work
        await Add(lane, null, 100_000, priority: 10, secondsAgo: -3600);
        for (var i = 0; i < 50; i++) await Add(lane, Guid.NewGuid(), 2, secondsAgo: 5);
        await db.Db.Exec("analyze core.jobs");

        var classes = await PagesOf(FairClaim.ClassesSql, new { lane, floor = 0 });
        var claim = await Pages(lane, 4);
        output.WriteLine($"pages read with 200 000 jobs waiting for later: {classes} finding the priorities with due work, {claim} by a claim of 4");
        Assert.True(classes < 50, $"finding the priorities with due work read {classes} pages");
        Assert.True(claim < 400, $"a claim read {claim} pages");

        var fair = new FairClaim();
        var four = await Claim(fair, lane, 4);
        Assert.Equal(4, four.Select(Owner).Distinct().Count());
        Assert.All(four, j => Assert.True(j.Priority == 0 && j.OwnerId != waiting));
        Assert.Equal(96, (await Claim(fair, lane, 200)).Count);
        Assert.Empty(await Claim(fair, lane, 4));
    }

    /// <summary>The pages (shared buffers) the claim statement of priority 0 reads, run and rolled back.</summary>
    private Task<long> Pages(string lane, int n) =>
        PagesOf(FairClaim.ClassSql, new { lane, priority = 0, n, cursor = Guid.Empty, worker = "test:1", lease = Lease });

    /// <summary>The pages (shared buffers) a statement reads, run and rolled back.</summary>
    private async Task<long> PagesOf(string sql, object args)
    {
        await using var c = await db.Db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var plan = await c.ExecuteScalarAsync<string>(new CommandDefinition("explain (analyze, buffers, format json) " + sql, args, tx));
        await tx.RollbackAsync();
        var top = JsonNode.Parse(plan!)![0]!["Plan"]!;
        return top["Shared Hit Blocks"]!.GetValue<long>() + top["Shared Read Blocks"]!.GetValue<long>();
    }
}
