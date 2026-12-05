using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Seed;
using Microsoft.Extensions.Logging.Abstractions;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// A fresh, migrated and seeded database per test class (xUnit IClassFixture&lt;TestDb&gt;), dropped afterwards.
/// Server: RAVAL_TEST_PG (default "Host=127.0.0.1;Username=raval;Password=raval"). Without a reachable server,
/// tests that need the database are skipped through <see cref="DbFactAttribute"/>.
/// </summary>
public sealed class TestDb : IAsyncLifetime
{
    public static string ServerConnection =>
        Environment.GetEnvironmentVariable("RAVAL_TEST_PG") ?? "Host=127.0.0.1;Port=5432;Username=raval;Password=raval;Database=postgres";

    public string Name { get; } = "raval_t_" + Guid.NewGuid().ToString("N")[..12];
    public Db Db { get; private set; } = null!;
    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        await using (var c = new NpgsqlConnection(ServerConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync($"create database {Name}");
        }
        ConnectionString = new NpgsqlConnectionStringBuilder(ServerConnection) { Database = Name, MaxPoolSize = 20 }.ConnectionString;
        Db = new Db(ConnectionString);
        await Migrator.MigrateAsync(Db.Source);
        await Seeder.Run(Db, NullLogger.Instance);
    }

    public async Task DisposeAsync()
    {
        await Db.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var c = new NpgsqlConnection(ServerConnection);
        await c.OpenAsync();
        await c.ExecuteAsync($"drop database if exists {Name} with (force)");
    }

    public static bool Available()
    {
        try
        {
            using var c = new NpgsqlConnection(ServerConnection);
            c.Open();
            return true;
        }
        catch { return false; }
    }
}

/// <summary>A fact that needs PostgreSQL; skipped when none is reachable.</summary>
public sealed class DbFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Up = new(TestDb.Available);
    public DbFactAttribute() { if (!Up.Value) Skip = "PostgreSQL not reachable (set RAVAL_TEST_PG)"; }
}
