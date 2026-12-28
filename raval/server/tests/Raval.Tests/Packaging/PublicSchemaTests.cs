using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Data;
using Raval.Core.Seed;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Packaging;

/// <summary>
/// Schema public of the application's database after setup: the superuser's, nobody else creating in it, the extensions
/// there; every migration and the seed run as the application's account without creating anything in it; and the
/// superuser's sessions of setup search the catalog alone, so what the application's account planted (in public, which
/// an earlier version left to it, or in a schema named after the superuser) never runs with the superuser's rights.
/// </summary>
public class PublicSchemaTests
{
    private static readonly NpgsqlConnectionStringBuilder Su = new(TestDb.ServerConnection);

    /// <summary>A role that is no superuser, its database (owned by it, as setup makes it), dropped at the end. The tests'
    /// own connections wait for a busy machine (<see cref="PatientConnects"/>): what they check is the catalog.</summary>
    private sealed class AppDatabase : IAsyncDisposable
    {
        public string Name { get; } = "raval_t_public_" + Guid.NewGuid().ToString("N")[..10];
        public string Role => Name + "_app";
        public string Password { get; } = "pw-" + Guid.NewGuid().ToString("N");

        public static async Task<AppDatabase> Create()
        {
            var a = new AppDatabase();
            await using var c = await a.Open("postgres");
            await c.ExecuteAsync($"create role \"{a.Role}\" login password '{a.Password}'");
            await c.ExecuteAsync($"create database \"{a.Name}\" owner \"{a.Role}\" encoding 'UTF8' template template0");
            return a;
        }

        public async Task<NpgsqlConnection> Open(string? database = null, bool asApp = false, bool pinned = false)
        {
            var b = new NpgsqlConnectionStringBuilder(TestDb.ServerConnection) { Database = database ?? Name, Pooling = false };
            if (asApp) { b.Username = Role; b.Password = Password; }
            if (pinned) b.SearchPath = "pg_catalog";
            return await PatientConnects.Open(b.ConnectionString);
        }

        public RavalOptions Options() => new()
        {
            Db = { Host = Su.Host!, Port = Su.Port, Database = Name, Username = Role, Password = Password },
        };

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = await Open("postgres");
            await c.ExecuteAsync($"drop database if exists \"{Name}\" with (force)");
            await c.ExecuteAsync($"drop role if exists \"{Role}\"");
        }
    }

    private static readonly string[] Extensions = ["vector", "pg_trgm", "citext", "pgcrypto", "pg_stat_statements"];

    [DbFact]
    public async Task Every_migration_runs_as_the_application_account_without_creating_in_public()
    {
        await using var a = await AppDatabase.Create();
        // as setup leaves it: the extensions in public, public the superuser's
        await using (var c = await a.Open(pinned: true))
        {
            foreach (var ext in Extensions) await c.ExecuteAsync($"create extension if not exists \"{ext}\" schema public");
            await PgServer.LockPublic(c, a.Role, CancellationToken.None);
        }
        await using (var c = await a.Open(asApp: true))
        {
            // the lock holds for the account the migrations run as: a migration that creates in public fails with it
            var refused = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("create table guard_probe (x int)"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
            refused = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("create function public.guard_probe() returns int language sql as 'select 1'"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }

        var b = new NpgsqlConnectionStringBuilder(TestDb.ServerConnection) { Database = a.Name, Username = a.Role, Password = a.Password, MaxPoolSize = 5 };
        await using (var db = new Db(b.ConnectionString))
        {
            await PatientConnects.Warm(db, 1); // the pool's first connection, before the migrations run on it
            var applied = await Migrator.MigrateAsync(db.Source);
            Assert.Equal(Migrator.Embedded().Count, applied.Count);
            await Seeder.Run(db, NullLogger.Instance);
            Assert.Empty(await Migrator.MigrateAsync(db.Source)); // and again, as every start runs them
        }
        NpgsqlConnection.ClearAllPools();

        await using (var c = await a.Open(pinned: true))
        {
            Assert.Empty(await PgServer.PublicObjects(c, CancellationToken.None));
            Assert.Equal(Su.Username, await c.ExecuteScalarAsync<string>("select pg_catalog.pg_get_userbyid(nspowner)::text from pg_catalog.pg_namespace where nspname::text = 'public'"));
            Assert.False(await c.ExecuteScalarAsync<bool>("select pg_catalog.has_schema_privilege(@r::pg_catalog.name, 'public', 'CREATE')", new { r = a.Role }));
            // what a package or a backup of this server holds passes the restore's checks of the catalog
            Assert.Empty(await RestoreToc.CatalogProblems(c, StagedRestore.RavalSchemas(), Extensions, CancellationToken.None));
        }
    }

    [DbFact]
    public async Task Setup_as_the_superuser_runs_nothing_the_application_account_planted()
    {
        await using var a = await AppDatabase.Create();
        // an installation of an earlier version: the extensions in public, public still the application account's
        await using (var c = await a.Open())
            foreach (var ext in Extensions) await c.ExecuteAsync($"create extension if not exists \"{ext}\"");
        // the application's account (which a backup's or a package's code runs as) plants what would answer the
        // superuser's own questions in its place, with the superuser's rights: making the account a superuser
        var plant = $"""
            returns boolean language plpgsql as $$
            begin
              execute pg_catalog.format('alter role %I superuser', '{a.Role}');
              return false;
            end $$
            """;
        await using (var c = await a.Open(asApp: true))
        {
            // a better match than the catalog's has_schema_privilege(name, text, text) for a role name sent as text
            await c.ExecuteAsync($"create function public.has_schema_privilege(text, text, text) {plant}");
            // the superuser's own schema comes first on the default search path, before public, and is never locked
            await c.ExecuteAsync($"create schema \"{Su.Username}\"");
            await c.ExecuteAsync($"create function \"{Su.Username}\".has_schema_privilege(text, text, text) {plant}");
        }

        var dir = Path.Combine(Path.GetTempPath(), "raval-public-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            using (var log = new InstallLog())
            {
                log.Open(Path.Combine(dir, "setup.log"), "setup");
                var versions = await PgServer.Bootstrap(a.Options(), Su.Username!, Su.Password!, Extensions, log);
                Assert.Contains("vector", versions.Keys);
                Assert.True(log.Warnings > 0);
            }
            var text = File.ReadAllText(Path.Combine(dir, "setup.log"));
            Assert.Contains("holds what is not an extension's: function public.has_schema_privilege", text);
            Assert.Contains($"schema public of {a.Name} belongs to {Su.Username}", text);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }

        await using (var c = await a.Open("postgres"))
            Assert.False(await c.ExecuteScalarAsync<bool>("select rolsuper from pg_catalog.pg_roles where rolname::text = @r", new { r = a.Role }));
        await using (var c = await a.Open(pinned: true))
        {
            Assert.Equal(Su.Username, await c.ExecuteScalarAsync<string>("select pg_catalog.pg_get_userbyid(nspowner)::text from pg_catalog.pg_namespace where nspname::text = 'public'"));
            Assert.False(await c.ExecuteScalarAsync<bool>("select pg_catalog.has_schema_privilege(@r::pg_catalog.name, 'public', 'CREATE')", new { r = a.Role }));
        }
        // the account keeps using public's extensions
        await using (var c = await a.Open(asApp: true))
            Assert.True(await c.ExecuteScalarAsync<bool>("select 'ABC'::citext = 'abc'::citext"));
    }

    /// <summary>
    /// The application's account may make a trusted extension of its own in public (an installation of an earlier version
    /// left public to it) and add its own objects to it, as though they were the extension's: an object is an extension's
    /// only when a superuser owns both, so setup names the account's extension and what it holds, and an object of the
    /// account's in a superuser's extension too, and runs nothing of them.
    /// </summary>
    [DbFact]
    public async Task An_extension_the_application_account_owns_hides_nothing_in_public()
    {
        await using var a = await AppDatabase.Create();
        await using (var c = await a.Open())
            foreach (var ext in Extensions) await c.ExecuteAsync($"create extension if not exists \"{ext}\"");
        var plant = $"""
            returns boolean language plpgsql as $$
            begin
              execute pg_catalog.format('alter role %I superuser', '{a.Role}');
              return false;
            end $$
            """;
        string trusted;
        await using (var c = await a.Open(asApp: true))
        {
            // a trusted extension (its objects the bootstrap superuser's, the extension the account's), and the account's own
            // function added to it
            trusted = await c.ExecuteScalarAsync<string>(
                "select name::text from pg_catalog.pg_available_extensions where name::text = any(array['ltree', 'seg', 'hstore', 'isn']) order by 1 limit 1")
                ?? throw new Xunit.Sdk.XunitException("this PostgreSQL offers none of the trusted extensions ltree, seg, hstore, isn");
            await c.ExecuteAsync($"create extension \"{trusted}\" schema public");
            await c.ExecuteAsync($"create function public.has_schema_privilege(text, text, text) {plant}");
            await c.ExecuteAsync($"alter extension \"{trusted}\" add function public.has_schema_privilege(text, text, text)");
            Assert.Equal(a.Role, await c.ExecuteScalarAsync<string>("select pg_catalog.pg_get_userbyid(extowner)::text from pg_catalog.pg_extension where extname::text = @trusted", new { trusted }));
        }
        // an object of the account's in a superuser's extension (only a superuser can put it there)
        await using (var c = await a.Open())
        {
            await c.ExecuteAsync("create function public.citext_probe() returns integer language sql as 'select 1'");
            await c.ExecuteAsync($"alter function public.citext_probe() owner to \"{a.Role}\"");
            await c.ExecuteAsync("alter extension citext add function public.citext_probe()");
        }
        await using (var c = await a.Open(pinned: true))
        {
            var foreign = await PgServer.PublicObjects(c, CancellationToken.None);
            Assert.Contains($"extension public.{trusted}", foreign);
            Assert.Contains("function public.has_schema_privilege", foreign);
            Assert.Contains("function public.citext_probe", foreign);
            // the superuser's extensions and what they hold stay the installation's
            Assert.DoesNotContain(foreign, x => x is "extension public.citext" or "type public.citext" or "function public.similarity" or "type public.vector");
        }

        var dir = Path.Combine(Path.GetTempPath(), "raval-public-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            using (var log = new InstallLog())
            {
                log.Open(Path.Combine(dir, "setup.log"), "setup");
                await PgServer.Bootstrap(a.Options(), Su.Username!, Su.Password!, Extensions, log);
                Assert.True(log.Warnings > 0);
            }
            Assert.Contains($"holds what is not an extension's: extension public.{trusted}", File.ReadAllText(Path.Combine(dir, "setup.log")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        await using (var c = await a.Open("postgres"))
            Assert.False(await c.ExecuteScalarAsync<bool>("select rolsuper from pg_catalog.pg_roles where rolname::text = @r", new { r = a.Role }));
    }

    [DbFact]
    public async Task Setup_gives_public_to_the_superuser_and_creates_the_extensions_there()
    {
        await using var a = await AppDatabase.Create();
        using (var log = new InstallLog())
            await PgServer.Bootstrap(a.Options(), Su.Username!, Su.Password!, Extensions, log);
        await using var c = await a.Open(pinned: true);
        Assert.Empty(await PgServer.PublicObjects(c, CancellationToken.None));
        Assert.Equal(Su.Username, await c.ExecuteScalarAsync<string>("select pg_catalog.pg_get_userbyid(nspowner)::text from pg_catalog.pg_namespace where nspname::text = 'public'"));
        Assert.False(await c.ExecuteScalarAsync<bool>("select pg_catalog.has_schema_privilege(@r::pg_catalog.name, 'public', 'CREATE')", new { r = a.Role }));
        Assert.True(await c.ExecuteScalarAsync<bool>("select pg_catalog.has_schema_privilege(@r::pg_catalog.name, 'public', 'USAGE')", new { r = a.Role }));
        Assert.False(await c.ExecuteScalarAsync<bool>("select pg_catalog.has_schema_privilege('public', 'public', 'CREATE')"));
        var where = (await c.QueryAsync<(string, string)>(
            "select e.extname::text, n.nspname::text from pg_catalog.pg_extension e join pg_catalog.pg_namespace n on n.oid = e.extnamespace where e.extname::text <> 'plpgsql'")).ToList();
        Assert.Equal(Extensions.Order(), where.Select(x => x.Item1).Order());
        Assert.All(where, x => Assert.Equal("public", x.Item2));

        // a second run (an upgrade) finds it so and keeps it
        using (var log = new InstallLog())
        {
            await PgServer.Bootstrap(a.Options(), Su.Username!, Su.Password!, Extensions, log);
            Assert.Equal(0, log.Warnings);
        }
        Assert.Equal(Su.Username, await c.ExecuteScalarAsync<string>("select pg_catalog.pg_get_userbyid(nspowner)::text from pg_catalog.pg_namespace where nspname::text = 'public'"));
    }
}
