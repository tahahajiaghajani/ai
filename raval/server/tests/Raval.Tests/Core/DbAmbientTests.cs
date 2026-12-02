using System.Data;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// Work forked inside a transaction (Task.WhenAll of helpers, Task.Run, a call not awaited at once) inherits the
/// transaction of its flow. One connection runs one statement at a time: the helpers and Db.Use take turns on it, so
/// such work neither collides with a statement in progress nor asks the pool for a second connection.
/// </summary>
public class DbTurnTests(TestDb db) : IClassFixture<TestDb>
{
    private Db Pool(int size) => new(new NpgsqlConnectionStringBuilder(db.ConnectionString) { MaxPoolSize = size, Timeout = 3 }.ConnectionString);

    /// <summary>Between two statements of a Db.Use callback (AccessService.LoadPrincipals lends the connection to five)
    /// the connection is idle: a forked helper must wait until the callback returns, not run its statement in between.</summary>
    [DbFact]
    public async Task WorkForkedInsideATransactionDoesNotCollideWithTheTransactionsOwnStatements()
    {
        await using var pool = Pool(4);
        var between = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var e = await Record.ExceptionAsync(() => pool.Tx(async (_, _) =>
        {
            var lent = pool.Use(async conn =>
            {
                await conn.ExecuteAsync("select 1");
                between.SetResult();
                await go.Task;
                return await conn.ExecuteScalarAsync<int>("select 2");
            });
            var forked = Task.Run(async () =>
            {
                await between.Task;
                var running = pool.Scalar<int>("select 3 from pg_sleep(0.3)");
                go.SetResult();
                return await running;
            });
            var both = await Task.WhenAll(lent, forked);
            Assert.Equal(new[] { 2, 3 }, both);
        }));
        Assert.True(e is null, e?.ToString());
    }

    /// <summary>Helpers started together inside a transaction run one after the other on its connection (they see its
    /// writes), on a pool where a second connection could not be had at all.</summary>
    [DbFact]
    public async Task ParallelHelpersInsideATransactionRunOnItsConnection()
    {
        await using var pool = Pool(1);
        var seen = await pool.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("create temp table turn_probe (v int) on commit drop; insert into turn_probe values (7)"));
            return await Task.WhenAll(
                pool.Scalar<int>("select v from turn_probe, pg_sleep(0.1)"),
                pool.Scalar<int>("select v + 1 from turn_probe, pg_sleep(0.1)"),
                Task.Run(() => pool.Scalar<int>("select v + 2 from turn_probe")));
        });
        Assert.Equal(new[] { 7, 8, 9 }, seen);
    }

    /// <summary>The same inside a Db.Use callback: what the callback's flow starts takes turns within its lease.</summary>
    [DbFact]
    public async Task ParallelHelpersInsideAUseCallbackRunOnTheLentConnection()
    {
        await using var pool = Pool(1);
        var seen = await pool.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("create temp table lent_probe (v int) on commit drop; insert into lent_probe values (1)"));
            return await pool.Use(async conn =>
            {
                var both = await Task.WhenAll(pool.Scalar<int>("select v from lent_probe, pg_sleep(0.1)"), pool.Scalar<int>("select v * 10 from lent_probe"));
                // and the callback's own statement after them, a nested Use, and a helper in it
                var own = await conn.ExecuteScalarAsync<int>("select count(*)::int from lent_probe");
                var nested = await pool.Use(async inner => await inner.ExecuteScalarAsync<int>("select 100") + await pool.Scalar<int>("select 1000"));
                return both.Sum() + own + nested;
            });
        });
        Assert.Equal(1 + 10 + 1 + 1100, seen);
    }

    /// <summary>A statement forked off the transaction still runs when the transaction's own code returns: the commit
    /// waits for it (it is part of the transaction) instead of colliding with it.</summary>
    [DbFact]
    public async Task AForkedStatementStillRunningFinishesBeforeTheTransactionCommits()
    {
        await using var pool = Pool(2);
        await pool.Exec("create table if not exists turn_commit_probe (v int)");
        Task? forked = null;
        await pool.Tx(async (c, _) =>
        {
            forked = Task.Run(() => pool.Exec("select pg_sleep(0.3); insert into turn_commit_probe values (42)"));
            // the forked statement runs on the transaction's connection
            while ((c.FullState & ConnectionState.Executing) == 0) await Task.Delay(5);
        });
        await forked!;
        Assert.Equal(1L, await pool.Scalar<long>("select count(*) from turn_commit_probe where v = 42"));
        // work forked off it that starts after the end runs outside it, on a connection of its own
        Assert.Equal(1, await Task.Run(() => pool.Scalar<int>("select 1")));
    }

    /// <summary>Work forked inside a transaction that defers a cache store after the transaction already ended: kept
    /// when it committed, dropped when it rolled back (what it read there was never committed).</summary>
    [DbFact]
    public async Task WorkAfterCommitDeferredByForkedWorkFollowsTheTransactionsOutcome()
    {
        await using var pool = Pool(2);
        foreach (var commit in new[] { true, false })
        {
            var ran = 0;
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? forked = null;
            var e = await Record.ExceptionAsync(() => pool.Tx(async (_, _) =>
            {
                forked = Task.Run(async () =>
                {
                    await pool.Scalar<int>("select 1"); // read inside the transaction
                    read.SetResult();
                    await release.Task;                 // the transaction ends meanwhile
                    pool.AfterCommit(() => ran++);      // e.g. a cache keeps what it read
                });
                await read.Task;
                if (!commit) throw new ApplicationException("rollback");
            }));
            Assert.Equal(commit, e is null);
            release.SetResult();
            await forked!;
            Assert.Equal(commit ? 1 : 0, ran);
        }
    }
}
