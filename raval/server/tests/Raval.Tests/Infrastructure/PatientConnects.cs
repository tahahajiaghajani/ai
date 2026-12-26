using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Npgsql;
using Raval.Core.Data;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// The connections a fixture opens to set itself up and to clean up after its class: the create of its database, the
/// migrations and the seed, its pools' first connections, the drop. A busy machine may take longer than Npgsql's fifteen
/// seconds for one of them — the first connection to a database just made builds the catalog cache PostgreSQL keeps for
/// it, a new pool loads the database's types on its first — and a fixture that fails fails every test of its class (on
/// CI the 32 tests of EngineTests failed so: the migrations' first connection ran out of its fifteen seconds). So they wait:
/// <see cref="Open"/> gives a try <see cref="TrySeconds"/>, and it and <see cref="Warm"/> try again while a try times out,
/// for up to <see cref="Window"/>. A server that does not answer still fails within bounds: once its tries have timed out
/// for a whole window with none answered, a setup tries once, in the connection string's own time (as fixtures did
/// before), until one is answered again. Any other error (refused, a wrong password) fails at once.
/// </summary>
public static class PatientConnects
{
    /// <summary>How long a setup tries again while its tries time out.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(3);

    /// <summary>How long one try of <see cref="Open"/>, or of a pool made of <see cref="Waiting"/>, may take to connect.</summary>
    public const int TrySeconds = 60;

    /// <summary>Per server (host and port): when the first of the tries that timed out since one was last answered began
    /// (a <see cref="Stopwatch"/> timestamp), 0 while the last try answered.</summary>
    private static readonly ConcurrentDictionary<string, StrongBox<long>> Silent = new();

    /// <summary>The connection string with <see cref="TrySeconds"/> to connect (or its own time, if that is longer): for a
    /// fixture's own setup only — the tests and the server under test keep theirs.</summary>
    public static string Waiting(string connectionString)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        b.Timeout = Math.Max(b.Timeout, TrySeconds);
        return b.ConnectionString;
    }

    /// <summary>A connection of <paramref name="connectionString"/>, each try given <see cref="TrySeconds"/>.</summary>
    public static Task<NpgsqlConnection> Open(string connectionString, TimeSpan? within = null) =>
        Patiently(SilenceOf(connectionString), within ?? Window, async patient =>
        {
            var c = new NpgsqlConnection(patient ? Waiting(connectionString) : connectionString);
            try
            {
                await c.OpenAsync();
                return c;
            }
            catch
            {
                await c.DisposeAsync();
                throw;
            }
        });

    /// <summary>Opens <paramref name="count"/> connections of <paramref name="db"/> together (one at a time would reuse the
    /// first), each try in the pool's own time to connect, and hands them back to the pool, which keeps them: the pool's
    /// first connections — and with the first, Npgsql's loading of the database's types — are made here, and what asks
    /// the pool next finds them open. The pool's size and its time to connect stay what its users see.</summary>
    public static async Task Warm(Db db, int count, TimeSpan? within = null)
    {
        var silent = SilenceOf(db.ConnectionString);
        var open = new List<NpgsqlConnection>();
        try
        {
            while (open.Count < count)
                open.Add(await Patiently(silent, within ?? Window, _ => db.Source.OpenConnectionAsync().AsTask()));
        }
        finally
        {
            foreach (var c in open) await c.DisposeAsync();
        }
    }

    private static StrongBox<long> SilenceOf(string connectionString)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        return Silent.GetOrAdd($"{b.Host}:{b.Port}", _ => new StrongBox<long>());
    }

    /// <summary>
    /// Runs <paramref name="connect"/> (one try; told whether it may take its time) until a try does not time out. After a
    /// timeout it tries again while <paramref name="within"/> has passed neither since it began nor since the server's tries
    /// began to time out with none answered; a try made after that silence is the last.
    /// </summary>
    private static async Task<T> Patiently<T>(StrongBox<long> silent, TimeSpan within, Func<bool, Task<T>> connect)
    {
        var began = Stopwatch.GetTimestamp();
        while (true)
        {
            var at = Stopwatch.GetTimestamp();
            var since = Volatile.Read(ref silent.Value);
            var patient = since == 0 || Stopwatch.GetElapsedTime(since) < within;
            try
            {
                var answered = await connect(patient);
                Volatile.Write(ref silent.Value, 0);
                return answered;
            }
            catch (NpgsqlException e) when (e.InnerException is TimeoutException)
            {
                Interlocked.CompareExchange(ref silent.Value, at, 0);
                since = Volatile.Read(ref silent.Value);
                if (!patient || Stopwatch.GetElapsedTime(began) >= within || since != 0 && Stopwatch.GetElapsedTime(since) >= within)
                    throw;
            }
        }
    }
}
