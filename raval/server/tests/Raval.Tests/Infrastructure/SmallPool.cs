using Npgsql;
using Raval.Core.Data;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// A <see cref="Db"/> of a small pool whose wait for a connection is short, so that code asking it for a connection
/// more than it holds fails within seconds instead of Npgsql's fifteen. Npgsql gives that same short time to opening a
/// real connection, which a busy machine may take longer for (the suite's classes start together, and PostgreSQL on
/// Windows starts a process for each connection): so the pool's connections are opened once beforehand, each open tried
/// again while it times out, and handed back to the pool, which keeps them. Only the wait for a connection beyond the
/// pool's size is then left to fail.
/// </summary>
public static class SmallPool
{
    /// <summary>A pool of <paramref name="size"/> connections of <paramref name="connectionString"/>'s database that waits
    /// <paramref name="timeoutSeconds"/> for one, its connections already open.</summary>
    public static async Task<Db> Of(string connectionString, int size, int timeoutSeconds)
    {
        var db = new Db(new NpgsqlConnectionStringBuilder(connectionString) { MaxPoolSize = size, Timeout = timeoutSeconds }.ConnectionString);
        try
        {
            await Warm(db, size, TimeSpan.FromMinutes(1));
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    /// <summary>Opens <paramref name="size"/> connections of <paramref name="db"/> together (one at a time would reuse the
    /// first), each tried again while a try times out until <paramref name="within"/> has passed, then hands them back.</summary>
    private static async Task Warm(Db db, int size, TimeSpan within)
    {
        var until = DateTime.UtcNow + within;
        var open = new List<NpgsqlConnection>();
        try
        {
            while (open.Count < size)
            {
                try { open.Add(await db.OpenAsync()); }
                catch (NpgsqlException e) when (e.InnerException is TimeoutException && DateTime.UtcNow < until) { }
            }
        }
        finally
        {
            foreach (var c in open) await c.DisposeAsync();
        }
    }
}
