using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Seed;
using Microsoft.Extensions.Logging.Abstractions;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// A fresh, migrated and seeded database per test class (xUnit IClassFixture&lt;TestDb&gt;), dropped afterwards.
/// Server: RAVAL_TEST_PG (default "Host=127.0.0.1;Username=raval;Password=raval"). Without a reachable server,
/// tests that need the database are skipped through <see cref="DbFactAttribute"/>, unless RAVAL_TEST_PG_REQUIRED=1
/// (<see cref="Required"/>).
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

    /// <summary>
    /// RAVAL_TEST_PG_REQUIRED=1 (both CI test jobs): a test that needs PostgreSQL is never skipped. Without a reachable
    /// server it fails instead, so a broken database setup cannot pass as a green run that tested nothing.
    /// </summary>
    public static bool Required =>
        Environment.GetEnvironmentVariable("RAVAL_TEST_PG_REQUIRED") is { } v && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>Why the server does not answer (asked once per run), or null when it does.</summary>
    public static string? Unreachable => Probe.Value;

    /// <summary>Why a test that needs PostgreSQL is skipped, or null when it runs (the server answers, or it is required).</summary>
    public static string? SkipReason => !Required && Unreachable is { } why ? "PostgreSQL not reachable (set RAVAL_TEST_PG): " + why : null;

    /// <summary>
    /// The folder of the PostgreSQL programs (pg_dump, pg_restore) of the test server's version: RAVAL_TEST_PG_BIN (the
    /// Windows CI job sets it to the bundled PostgreSQL's bin), else Debian's folder of a local PostgreSQL 16, else null
    /// (the programs on the PATH).
    /// </summary>
    public static string? PgBin =>
        PgBinGiven ?? (Directory.Exists("/usr/lib/postgresql/16/bin") ? "/usr/lib/postgresql/16/bin" : null);

    /// <summary>RAVAL_TEST_PG_BIN when it is set: these programs fit the test server, so tests that need them never skip.</summary>
    public static string? PgBinGiven => Environment.GetEnvironmentVariable("RAVAL_TEST_PG_BIN") is { Length: > 0 } bin ? bin : null;

    /// <summary>Host, port and user of <see cref="ServerConnection"/> (no password), for messages.</summary>
    public static string Target
    {
        get
        {
            var b = new NpgsqlConnectionStringBuilder(ServerConnection);
            return $"{b.Username}@{b.Host}:{b.Port}";
        }
    }

    private static readonly Lazy<string?> Probe = new(() =>
    {
        try
        {
            using var c = new NpgsqlConnection(ServerConnection);
            c.Open();
            return null;
        }
        catch (Exception e) { return e.Message; }
    });
}

/// <summary>A fact that needs PostgreSQL; skipped when none is reachable, failing instead with RAVAL_TEST_PG_REQUIRED=1.</summary>
public sealed class DbFactAttribute : FactAttribute
{
    public DbFactAttribute() { if (TestDb.SkipReason is { } why) Skip = why; }
}

/// <summary>Names, once and plainly, why every database test fails when CI requires PostgreSQL and it does not answer.</summary>
public class TestDbRequiredTests
{
    [Fact]
    public void RequiredServerAnswers()
    {
        if (TestDb.Required)
            Assert.True(TestDb.Unreachable is null, $"RAVAL_TEST_PG_REQUIRED=1 but PostgreSQL does not answer at {TestDb.Target} (RAVAL_TEST_PG): {TestDb.Unreachable}");
    }
}
