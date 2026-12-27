using System.Data;
using System.Diagnostics;
using System.Net.Sockets;
using Npgsql;
using Raval.Core.Data;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// The fixtures' setup connections (<see cref="PatientConnects"/>) through a proxy that holds new connections back:
/// a connect slower than the connection string's time waits, a pool's first connection that times out is tried again,
/// and a server that does not answer, or refuses, still fails within bounds.
/// </summary>
public class PatientConnectsTests
{
    // One try is one connect at the proxy only without Npgsql's fallbacks: with GSS and SSL «prefer» (its defaults, and
    // the CI's connection strings name neither) an open whose sign-in times out is tried again without GSS, then without
    // SSL, and that retry connects once more whenever the read's timer fires a few milliseconds before the deadline.
    private static string Through(SlowConnects slow, int timeoutSeconds, bool pooling = true) =>
        new NpgsqlConnectionStringBuilder(slow.ConnectionString)
        {
            Timeout = timeoutSeconds,
            Pooling = pooling,
            SslMode = SslMode.Disable,
            GssEncryptionMode = GssEncryptionMode.Disable,
        }.ConnectionString;

    [DbFact]
    public async Task AConnectSlowerThanTheConnectionStringsTimeWaitsForTheServer()
    {
        await using var slow = new SlowConnects(TestDb.ServerConnection) { Delay = TimeSpan.FromSeconds(3) };
        var cs = Through(slow, 1, pooling: false);
        await using (var plain = new NpgsqlConnection(cs))
        {
            var e = await Assert.ThrowsAsync<NpgsqlException>(() => plain.OpenAsync());
            Assert.IsType<TimeoutException>(e.InnerException);
        }

        await using var c = await PatientConnects.Open(cs);
        Assert.Equal(ConnectionState.Open, c.State);
        Assert.Equal(2, slow.Accepted); // one try, given its time
    }

    [DbFact]
    public async Task APoolsFirstConnectionThatTimesOutIsTriedAgainAndKept()
    {
        await using var slow = new SlowConnects(TestDb.ServerConnection) { Delay = TimeSpan.FromSeconds(3) };
        await using var db = new Db(new NpgsqlConnectionStringBuilder(Through(slow, 1)) { MaxPoolSize = 1 }.ConnectionString);
        var clock = Stopwatch.StartNew();
        var warming = PatientConnects.Warm(db, 1, TimeSpan.FromSeconds(60));
        var until = DateTime.UtcNow.AddSeconds(30);
        while (slow.Accepted < 2)
        {
            Assert.True(DateTime.UtcNow < until, "the pool did not try its first connection again");
            await Task.Delay(20);
        }
        slow.Delay = TimeSpan.Zero; // the tries from now on come through at once
        await warming;
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(2), $"two tries of a second each timed out, yet the pool opened in {clock.Elapsed}");
        Assert.True(slow.Accepted >= 3);

        // the pool keeps it: what asks next gets it without a connect of its own
        var accepted = slow.Accepted;
        await using (var c = await db.OpenAsync())
            Assert.Equal(ConnectionState.Open, c.State);
        Assert.Equal(accepted, slow.Accepted);
    }

    [DbFact]
    public async Task AServerThatDoesNotAnswerFailsWithinTheWindowAndThenAtTheFirstTry()
    {
        await using var slow = new SlowConnects(TestDb.ServerConnection) { Delay = TimeSpan.FromMinutes(10) };
        var cs = Through(slow, 1, pooling: false);
        await using var db = new Db(cs);
        var window = TimeSpan.FromSeconds(3);

        var clock = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<NpgsqlException>(() => PatientConnects.Warm(db, 1, window));
        Assert.IsType<TimeoutException>(e.InnerException);
        Assert.True(clock.Elapsed >= window, $"gave up after {clock.Elapsed}, within its window");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"tried for {clock.Elapsed}");
        var tried = slow.Accepted;
        Assert.True(tried >= 2, $"{tried} tries");

        // the server has not answered for a whole window: a setup now tries once, in the connection string's own time
        await Assert.ThrowsAsync<NpgsqlException>(() => PatientConnects.Warm(db, 1, window));
        Assert.Equal(tried + 1, slow.Accepted);
        clock.Restart();
        await Assert.ThrowsAsync<NpgsqlException>(() => PatientConnects.Open(cs, window));
        Assert.Equal(tried + 2, slow.Accepted);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(PatientConnects.TrySeconds), $"the last try took {clock.Elapsed}");
    }

    [DbFact]
    public async Task ARefusedConnectionFailsAtOnce()
    {
        // nobody listens there (Windows answers a refusal on the loopback after about two seconds)
        var nowhere = new NpgsqlConnectionStringBuilder(TestDb.ServerConnection) { Host = "127.0.0.1", Port = 1, Timeout = 20, Pooling = false }.ConnectionString;
        var clock = Stopwatch.StartNew();
        var e = await Assert.ThrowsAnyAsync<NpgsqlException>(() => PatientConnects.Open(nowhere, TimeSpan.FromMinutes(1)));
        Assert.IsType<SocketException>(e.InnerException);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"a refused connection was tried for {clock.Elapsed}");
    }
}
