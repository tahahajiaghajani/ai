using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Storage;
using Raval.Core.Security;
using Raval.Modules.Admin;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>Records the stop a restore asks for instead of stopping the test server.</summary>
public sealed class RecordedRestart(IHostApplicationLifetime lifetime, IServiceProvider services, ILogger<ServerRestart> log)
    : ServerRestart(lifetime, services, log)
{
    public ConcurrentQueue<string> Stops { get; } = new();
    public override bool Automatic => true;
    public override void Stop(string reason) => Stops.Enqueue(reason);
}

/// <summary>
/// The whole server on a database of its own that is stopped and started again on the same data folder and database —
/// what a restore from a file does: its start applies the restore waiting (<see cref="StagedRestore"/>). Its accounts
/// are an installation's (<c>raval setup</c>): the application's own role owns the database and is no superuser, and the
/// test server's superuser is raval.json's <c>db.adminUsername</c>; the server's start migrates and seeds as the role.
/// The connections the tests open themselves — to make and drop the role and the databases, to look into the database as
/// the superuser — and each start's first connections wait for a busy machine (<see cref="PatientConnects"/>): what the
/// tests check is the server's restore, and the server keeps its own time to connect.
/// </summary>
public sealed class PackageServer : IAsyncDisposable
{
    public const string Password = "Test-Pass-12345";
    /// <summary>The live database (a restore swaps another one in under this name).</summary>
    public string Name { get; } = "raval_t_" + Guid.NewGuid().ToString("N")[..12];
    /// <summary>The application's account (db.username).</summary>
    public string Role => Name + "_app";
    public RavalOptions Options { get; private set; } = null!;
    public WebApplication App { get; private set; } = null!;
    private readonly FakeAiGateway _ai = new();
    private readonly FakeLdap _ldap = new();

    public static async Task<PackageServer> Start(string? masterKey = null)
    {
        var s = new PackageServer();
        var su = new NpgsqlConnectionStringBuilder(TestDb.ServerConnection);
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-package-test-" + s.Name);
        Directory.CreateDirectory(dataDir);
        s.Options = new RavalOptions
        {
            DataDir = dataDir,
            ConfigFile = Path.Combine(dataDir, "raval.json"),
            Db =
            {
                Host = su.Host!, Port = su.Port, Database = s.Name, Username = s.Role, Password = "app-" + Guid.NewGuid().ToString("N"),
                AdminUsername = su.Username, AdminPassword = su.Password, PgBinDir = TestDb.PgBin,
            },
            Security = { MasterKey = masterKey ?? SecretProtector.NewKey(), WindowsAuth = false },
            Server = { HttpPort = 0, HttpsPort = 0 },
            Ai = { Runtime = "off" },
        };
        try
        {
            // as setup makes them: the role, its database, the extensions only a superuser may create
            await using (var c = await PatientConnects.Open(TestDb.ServerConnection))
            {
                await c.ExecuteAsync($"create role \"{s.Role}\" login password '{s.Options.Db.Password}'");
                await c.ExecuteAsync($"create database \"{s.Name}\" owner \"{s.Role}\" encoding 'UTF8' template template0");
            }
            await using (var c = await s.Open())
                foreach (var ext in new[] { "vector", "pg_trgm", "citext", "pgcrypto" })
                    await c.ExecuteAsync($"create extension if not exists {ext}");
            s.App = s.Build();
            await s.App.StartPatiently();
            return s;
        }
        catch
        {
            await s.DisposeAsync();
            throw;
        }
    }

    private WebApplication Build() => ServerHost.Build([], Options, s =>
    {
        s.RemoveAll<IAiGateway>();
        s.AddSingleton<IAiGateway>(_ai);
        s.RemoveAll<ILdapGateway>();
        s.AddSingleton<ILdapGateway>(_ldap);
        s.RemoveAll<ServerRestart>();
        s.AddSingleton<ServerRestart, RecordedRestart>();
    }, b => b.WebHost.UseTestServer());

    /// <summary>Stops the server and starts it again on the same options (a restore waiting is applied first).</summary>
    public async Task Restart()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        App = Build();
        await App.StartPatiently();
    }

    /// <summary>Stops the server, runs <paramref name="meanwhile"/> (a command of the installation that needs the service
    /// stopped, as `raval restore`) and starts it again on the same options.</summary>
    public async Task WhileStopped(Func<Task> meanwhile)
    {
        await App.StopAsync();
        await App.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await meanwhile();
        App = Build();
        await App.StartPatiently();
    }

    public RecordedRestart Restarts => (RecordedRestart)App.Services.GetRequiredService<ServerRestart>();
    public T Get<T>() where T : notnull => App.Services.GetRequiredService<T>();

    /// <summary>A connection of its own (no pool) as the test server's superuser: the database behind the name changes
    /// with a restore.</summary>
    public Task<NpgsqlConnection> Open(string? database = null) =>
        PatientConnects.Open(new NpgsqlConnectionStringBuilder(TestDb.ServerConnection) { Database = database ?? Name, Pooling = false }.ConnectionString);

    public async Task<T> Scalar<T>(string sql, object? args = null)
    {
        await using var c = await Open();
        return (await c.ExecuteScalarAsync<T>(sql, args))!;
    }

    public async Task<Guid> User(string username, bool admin = false, params BuiltinLevels.Level[] levels)
    {
        var id = Uuid7.New();
        await using (var c = await Open())
        {
            await c.ExecuteAsync("""
                insert into iam.users (id, username, display_name, password_hash, is_system_admin, status)
                values (@id, @username, @username, @h, @admin, 'active')
                """, new { id, username, h = PasswordHasher.Hash(Password), admin });
            foreach (var l in admin ? [BuiltinLevels.SystemAdmin, .. levels] : levels)
                await c.ExecuteAsync("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)",
                    new { root = WellKnown.SystemSecurable, id, lvl = l.Id });
        }
        Get<AccessService>().InvalidatePrincipals();
        Get<AccessService>().InvalidateSecurables();
        return id;
    }

    public async Task<HttpClient> Login(string username)
    {
        var c = CookieClient();
        var r = await c.PostAsJsonAsync("/api/auth/login", new { username, password = Password });
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"login failed {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return c;
    }

    private readonly ConditionalWeakTable<HttpClient, CookieContainer> _jars = new();

    public HttpClient CookieClient(CookieContainer? cookies = null)
    {
        cookies ??= new CookieContainer();
        var c = new HttpClient(new Jar(cookies) { InnerHandler = App.GetTestServer().CreateHandler() }) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        _jars.AddOrUpdate(c, cookies);
        return c;
    }

    /// <summary>A client of the server as it runs now with the cookies of <paramref name="old"/> (a client of the server
    /// before a restart).</summary>
    public HttpClient Again(HttpClient old) => CookieClient(_jars.TryGetValue(old, out var jar) ? jar : null);

    /// <summary>Uploads a package as the page does (the raw file, its name in the address).</summary>
    public static async Task<(int Status, JsonNode? Body)> Upload(HttpClient c, string file, string? name = null)
    {
        await using var s = File.OpenRead(file);
        var content = new StreamContent(s);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var r = await c.PostAsync("/api/admin/backups/import?fileName=" + Uri.EscapeDataString(name ?? Path.GetFileName(file)), content);
        var text = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    /// <summary>Waits until the sealer has chained every audit row.</summary>
    public async Task Sealed()
    {
        for (var i = 0; i < 300; i++)
        {
            if (await Scalar<long>("select count(*) from core.audit_log where seq is null") == 0) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("audit rows were not sealed: " + Get<AuditSealer>().Blocked);
    }

    /// <summary>Stops the server, then drops its databases and its role and deletes its data folder, whatever failed before.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (App is not null)
                try
                {
                    await App.StopAsync();
                    await App.DisposeAsync();
                }
                catch (ObjectDisposedException) { }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using (var c = await PatientConnects.Open(TestDb.ServerConnection))
            {
                foreach (var name in await c.QueryAsync<string>("select datname from pg_database where datname = @n or starts_with(datname, @p)", new { n = Name, p = Name + "__" }))
                    await c.ExecuteAsync($"drop database if exists \"{name}\" with (force)");
                await c.ExecuteAsync($"drop role if exists \"{Role}\"");
            }
            try { Directory.Delete(Options.DataDir, true); } catch { }
        }
    }

    private sealed class Jar(CookieContainer jar) : DelegatingHandler
    {
        private readonly CookieContainer _jar = jar;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var header = _jar.GetCookieHeader(request.RequestUri!);
            if (!string.IsNullOrEmpty(header)) request.Headers.Add("Cookie", header);
            var response = await base.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var s in set) _jar.SetCookies(request.RequestUri!, s);
            return response;
        }
    }
}

/// <summary>
/// «خروجی کامل» and «بازگردانی از فایل» end to end (docs/spec/DEMO.md §2): the export job and its download, the upload and
/// what it is told about the package, the restore asked with the confirmation word and the password and applied when the
/// server starts again; a package of another master key (its audit rows set aside, or dropped for a demo, and a new chain
/// that verifies) or with that key's escrow (adopted); and packages with what Raval never makes, refused before anything
/// is swapped.
/// </summary>
public class PackageRestoreTests
{
    private static string Temp(string name) => Path.Combine(Path.GetTempPath(), $"raval-pkg-{Guid.NewGuid():N}-{name}");

    /// <summary>
    /// A data folder given relative (<c>dev-init --data-dir ./data</c>, the way CLAUDE.md starts a server from the sources)
    /// has the export job write into the backups folder read from the server's working folder: the download serves that
    /// export as any other (the folder is the server's, in full), while the row's name and size still keep it to an export
    /// of that folder.
    /// </summary>
    [Fact]
    public void An_export_in_a_folder_written_relative_to_the_working_folder_is_served()
    {
        var data = $"raval-relative-{Guid.NewGuid():N}";
        var options = new RavalOptions { DataDir = data };
        var folder = BackupService.FolderOf(options);
        Assert.False(Path.IsPathFullyQualified(options.BackupsDir));
        Assert.Equal(Path.GetFullPath(Path.Combine(data, "backups")), folder);
        Directory.CreateDirectory(folder);
        try
        {
            var name = ExportService.FileName(DateTime.UtcNow);
            File.WriteAllText(Path.Combine(folder, name), "package");
            var full = Path.GetFullPath(Path.Combine(folder, name));
            Assert.Equal(full, ExportService.Served(folder, name, 7));
            // another size, another file of the data folder, a name that climbs out or names a folder: nothing served
            File.WriteAllText(Path.Combine(data, "raval.json"), "package");
            Assert.Null(ExportService.Served(folder, name, 8));
            Assert.Null(ExportService.Served(folder, name, null));
            Assert.Null(ExportService.Served(folder, "../raval.json", 7));
            Assert.Null(ExportService.Served(folder, "raval.json", 7));
            Assert.Null(ExportService.Served(folder, "../backups/" + name, 7));
            Assert.Null(ExportService.Served(folder, Path.Combine(folder, name), 7));
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [DbFact]
    public async Task Export_download_upload_and_restore_at_the_next_start()
    {
        await using var s = await PackageServer.Start();
        var adminId = await s.User("pkg_admin", admin: true);
        var admin = await s.Login("pkg_admin");
        var blob = await s.Get<BlobStore>().Save(new MemoryStream(Encoding.UTF8.GetBytes("پیوست پیش از خروجی")), "doc.txt", "text/plain", null);
        await using (var c = await s.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('before_export', '{}'::jsonb)");

        // «خروجی کامل»: a job of the person who asked, a row of kind export, the file in the backups folder
        var queued = await admin.PostJson("/api/admin/backups/export", new { });
        var job = await WaitJob(s, Guid.Parse(queued.Str("jobId")));
        Assert.True(job == "done", job);
        var list = await admin.GetJson("/api/admin/backups");
        var row = list["items"]!.AsArray().Single(b => b!.Str("kind") == "export")!;
        Assert.Equal("ok", row.Str("status"));
        Assert.Matches(@"^raval-export-\d{8}-\d{6}\.ravbak$", row.Str("fileName"));
        Assert.Equal(1, await s.Scalar<long>("select count(*) from core.notifications where kind = 'backup.export' and user_id = @adminId", new { adminId }));
        Assert.Equal(1, await s.Scalar<long>("select count(*) from core.audit_log where action = 'backup.export_requested' and actor_id = @adminId", new { adminId }));
        Assert.Equal(1, await s.Scalar<long>("select count(*) from core.audit_log where action = 'backup.exported'"));

        // «دریافت»: audited by what each response sends — the whole file, or a part of it from its first byte, always; a
        // part after it only as the rest of a download of the same person from the same address
        var id = row.Str("id");
        var size = new FileInfo(Path.Combine(row.Str("directory"), row.Str("fileName"))).Length;
        async Task<(HttpStatusCode Status, int Bytes, long Audited)> Get(Action<HttpRequestHeaders> headers)
        {
            using var m = new HttpRequestMessage(HttpMethod.Get, $"/api/admin/backups/{id}/download");
            headers(m.Headers);
            using var r = await admin.SendAsync(m);
            var bytes = (await r.Content.ReadAsByteArrayAsync()).Length;
            return (r.StatusCode, bytes, await s.Scalar<long>("select count(*) from core.audit_log where action = 'backup.downloaded' and actor_id = @adminId", new { adminId }));
        }
        // all but the first four bytes (a zip's are always the same) before any download of it: audited
        Assert.Equal((HttpStatusCode.PartialContent, (int)size - 4, 1L), await Get(h => h.Range = new RangeHeaderValue(4, null)));
        Assert.Equal($"bytes 4-{size - 1}/{size}",
            await s.Scalar<string>("select details->>'range' from core.audit_log where action = 'backup.downloaded' and actor_id = @adminId", new { adminId }));
        // the rest of it resumed: the same download
        Assert.Equal((HttpStatusCode.PartialContent, (int)size - 100, 1L), await Get(h => h.Range = new RangeHeaderValue(100, null)));
        // from the first byte, the whole file as a suffix, several ranges (sent whole), an If-Range that does not hold (sent
        // whole): each audited
        Assert.Equal((HttpStatusCode.PartialContent, 100, 2L), await Get(h => h.Range = new RangeHeaderValue(0, 99)));
        Assert.Equal((HttpStatusCode.PartialContent, (int)size, 3L), await Get(h => h.Range = new RangeHeaderValue(null, size)));
        Assert.Equal((HttpStatusCode.OK, (int)size, 4L), await Get(h => h.Add("Range", "bytes=1-2,4-5")));
        Assert.Equal((HttpStatusCode.OK, (int)size, 5L), await Get(h =>
        {
            h.Range = new RangeHeaderValue(100, null);
            h.IfRange = new RangeConditionHeaderValue(DateTimeOffset.UtcNow.AddYears(-1));
        }));
        // a range past the end sends nothing
        Assert.Equal((HttpStatusCode.RequestedRangeNotSatisfiable, 0, 5L), await Get(h => h.Range = new RangeHeaderValue(size + 10, null)));
        var package = Temp("export.ravbak");
        await File.WriteAllBytesAsync(package, await admin.GetByteArrayAsync($"/api/admin/backups/{id}/download"));
        try
        {
            Assert.Equal(6, await s.Scalar<long>("select count(*) from core.audit_log where action = 'backup.downloaded' and actor_id = @adminId", new { adminId }));
            var manifest = BackupPackage.Inspect(package);
            Assert.Equal("export", manifest.Kind);
            Assert.Equal(AppInfo.Version, manifest.Version);
            Assert.Equal(MasterKeyEscrow.KeyIdOf(s.Options.Security.MasterKey), manifest.KeyId);
            Assert.True(manifest.Counts.Users >= 1);
            Assert.True(manifest.Blobs.Count >= 1);
            var sha = await BackupPackage.Sha256(package, CancellationToken.None);

            // written after the export: gone after the restore; the attachment removed from the store comes back
            await using (var c = await s.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('after_export', '{}'::jsonb)");
            var later = await s.User("after_export_user");
            File.Delete(Path.Combine(s.Options.BlobsDir, blob.StoragePath));

            // the upload says what the package is
            var (status, info) = await PackageServer.Upload(admin, package, "از سرور اصلی.ravbak");
            Assert.True(status == 200, info?.ToJsonString());
            Assert.Equal("sameKey", info!["key"]!.Str("situation"));
            Assert.True(info["version"]!["ok"]!.GetValue<bool>());
            Assert.Equal("password", info.Str("reauth"));
            Assert.Equal("بازگردانی", info.Str("confirmWord"));
            Assert.Equal(sha, info.Str("sha256"));
            Assert.Equal(manifest.Counts.Users, info["manifest"]!["counts"]!["users"]!.GetValue<long>());
            var importId = info.Str("id");

            // the confirmation word, then the password
            var noWord = await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{importId}/restore", new { confirm = "بله", password = PackageServer.Password });
            Assert.Equal((400, "confirm_required"), (noWord.Status, noWord.Body.Str("code")));
            var badPassword = await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{importId}/restore", new { confirm = "بازگردانی", password = "wrong" });
            Assert.Equal(400, badPassword.Status);
            Assert.False(StagedRestore.HasPending(s.Options));
            var asked = await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{importId}/restore", new { confirm = "بازگردانی", password = PackageServer.Password });
            Assert.True(asked.Status == 202, asked.Body?.ToJsonString());
            Assert.True(asked.Body!["restarting"]!.GetValue<bool>());
            Assert.True(StagedRestore.HasPending(s.Options));
            Assert.True(await Eventually(() => Task.FromResult(!s.Restarts.Stops.IsEmpty)));
            Assert.Equal(1, await s.Scalar<long>("select count(*) from core.audit_log where action = 'backup.restore_requested' and actor_id = @adminId", new { adminId }));
            var waiting = await admin.GetJson("/api/admin/backups/restore/last");
            Assert.Equal("از سرور اصلی.ravbak", waiting["pending"]!.Str("fileName"));

            // the next start applies it before anything else
            await s.Restart();
            var last = StagedRestore.Last(s.Options)!;
            Assert.True(last["ok"]!.GetValue<bool>(), last.ToJsonString());
            Assert.Equal("same", last.Str("keyPlan"));
            Assert.False(StagedRestore.HasPending(s.Options));
            Assert.Equal(1, await s.Scalar<long>("select count(*) from core.settings where key = 'before_export'"));
            Assert.Equal(0, await s.Scalar<long>("select count(*) from core.settings where key = 'after_export'"));
            Assert.Equal(0, await s.Scalar<long>("select count(*) from iam.users where id = @later", new { later }));
            Assert.True(File.Exists(Path.Combine(s.Options.BlobsDir, blob.StoragePath)));
            Assert.Equal(0, await s.Scalar<long>("select count(*) from iam.sessions where user_id = @adminId", new { adminId }));
            Assert.Equal(1, await s.Scalar<long>("""
                select count(*) from core.audit_log where action = 'system.restored' and actor_id = @adminId and details->>'sha256' = @sha
                """, new { adminId, sha }));
            // the database before the restore is kept beside it, the one restored into is gone
            Assert.Equal(1, await s.Scalar<long>("select count(*) from pg_database where starts_with(datname, @p)", new { p = s.Name + "__before_restore_" }));
            Assert.Equal(0, await s.Scalar<long>("select count(*) from pg_database where datname = @d", new { d = s.Name + "__restore" }));
            // public, where the extensions are, is the superuser's: neither the package's code nor the application puts anything there
            Assert.Equal(s.Options.Db.AdminUsername, await s.Scalar<string>("select pg_get_userbyid(nspowner) from pg_namespace where nspname = 'public'"));
            Assert.False(await s.Scalar<bool>("select has_schema_privilege(@role::name, 'public', 'CREATE')", new { role = s.Role }));
            // the export the package was written during does not run again here
            Assert.Equal(0, await s.Scalar<long>("select count(*) from core.jobs where kind = 'admin.export' and status in ('queued', 'running')"));

            // the sessions of the package are gone: everyone signs in again
            Assert.Equal(HttpStatusCode.Unauthorized, (await s.Again(admin).GetAsync("/api/auth/me")).StatusCode);
            var again = await s.Login("pkg_admin");
            var shown = await again.GetJson("/api/admin/backups/restore/last");
            Assert.True(shown["last"]!["ok"]!.GetValue<bool>());
            Assert.Null(shown["pending"]);

            // the chain of the same key goes on and verifies
            await s.Sealed();
            var verified = await s.Get<AuditService>().Verify();
            Assert.True(verified.Ok, verified.Message);
            Assert.True(verified.Keyed);
        }
        finally { File.Delete(package); }
    }

    [DbFact]
    public async Task A_package_of_another_master_key_starts_a_new_chain_or_adopts_its_escrowed_key()
    {
        var sourceKey = SecretProtector.NewKey();
        var sourceKeyId = MasterKeyEscrow.KeyIdOf(sourceKey)!;
        var export = Temp("other.ravbak");
        var demo = Temp("demo.ravbak");
        await using (var a = await PackageServer.Start(sourceKey))
        {
            await a.User("src_admin", admin: true);
            await a.Login("src_admin");
            await using (var c = await a.Open())
                await c.ExecuteAsync("insert into core.settings (key, value) values ('pkg_secret', jsonb_build_object('password', @p::text))",
                    new { p = new SecretProtector(a.Options).Protect("smtp-1403") });
            await a.Sealed();
            Assert.True((await a.Get<AuditService>().Verify()).Keyed);
            await BackupPackage.Write(a.Options, a.Options.Db.Database, a.Options.BlobsDir, export, "export", CancellationToken.None);
            await BackupPackage.Write(a.Options, a.Options.Db.Database, a.Options.BlobsDir, demo, "demo", CancellationToken.None);
        }
        try
        {
            await using var b = await PackageServer.Start();
            Assert.NotEqual(sourceKey, b.Options.Security.MasterKey);
            await b.User("dst_admin", admin: true);
            await b.Sealed();

            // without the key's escrow: the package's audit rows are kept apart and a new keyed chain starts
            var admin = await b.Login("dst_admin");
            var (status, info) = await PackageServer.Upload(admin, export);
            Assert.True(status == 200, info?.ToJsonString());
            Assert.Equal("otherKey", info!["key"]!.Str("situation"));
            Assert.Equal(sourceKeyId, info["key"]!.Str("packageKeyId"));
            Assert.Equal(202, (await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{info.Str("id")}/restore",
                new { confirm = "بازگردانی", password = PackageServer.Password })).Status);
            await b.Restart();
            var last = StagedRestore.Last(b.Options)!;
            Assert.True(last["ok"]!.GetValue<bool>(), last.ToJsonString());
            Assert.Equal("foreign", last.Str("keyPlan"));
            Assert.True(last["unreadableSecrets"]!.GetValue<bool>()); // the package's stored secret does not open with this server's key
            Assert.True(await b.Scalar<long>("select count(*) from core.audit_log_foreign where kind = 'event' and source_key_id = @sourceKeyId", new { sourceKeyId }) > 0);
            Assert.Equal(1, await b.Scalar<long>("select count(*) from core.audit_log_foreign where kind = 'anchor' and row->>'kind' = 'switch'"));
            Assert.Equal(0, await b.Scalar<long>("select count(*) from core.audit_log where action = 'auth.login' and actor_name = 'src_admin'"));
            Assert.Equal(0, await b.Scalar<long>("select count(*) from iam.users where username = 'dst_admin'"));
            await b.Sealed();
            var verified = await b.Get<AuditService>().Verify();
            Assert.True(verified.Ok, verified.Message);
            Assert.True(verified.Keyed);
            // the rows kept apart cannot be changed either
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var c = await b.Open();
                await c.ExecuteAsync("delete from core.audit_log_foreign");
            });

            // a demo package's rows are dropped
            admin = await b.Login("src_admin");
            (status, info) = await PackageServer.Upload(admin, demo);
            Assert.True(status == 200, info?.ToJsonString());
            Assert.Equal("demo", info!["manifest"]!.Str("kind"));
            Assert.Equal(202, (await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{info.Str("id")}/restore",
                new { confirm = "بازگردانی", password = PackageServer.Password })).Status);
            await b.Restart();
            Assert.True(StagedRestore.Last(b.Options)!["ok"]!.GetValue<bool>());
            Assert.Equal(0, await b.Scalar<long>("select count(*) from core.audit_log_foreign"));
            await b.Sealed();
            Assert.True((await b.Get<AuditService>().Verify()).Ok);

            // with the escrow of the package's key: the key is adopted, the package's own chain and secrets read again
            var escrow = MasterKeyEscrow.ToText(MasterKeyEscrow.Create(sourceKey, "a long passphrase 1403", Guid.NewGuid(), "web", "گاوصندوق", "test", DateTime.UtcNow));
            admin = await b.Login("src_admin");
            (status, info) = await PackageServer.Upload(admin, export);
            Assert.True(status == 200, info?.ToJsonString());
            var wrong = await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{info!.Str("id")}/restore",
                new { confirm = "بازگردانی", password = PackageServer.Password, escrow, passphrase = "another passphrase 1404" });
            Assert.Equal(400, wrong.Status);
            Assert.StartsWith("escrow_", wrong.Body.Str("code"));
            Assert.Equal(202, (await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{info.Str("id")}/restore",
                new { confirm = "بازگردانی", password = PackageServer.Password, escrow, passphrase = "a long passphrase 1403" })).Status);
            var pending = StagedRestore.Pending(b.Options)!;
            Assert.Equal("adopt", pending.Plan);
            Assert.DoesNotContain(sourceKey, File.ReadAllText(StagedRestore.PendingFile(b.Options))); // kept encrypted
            await b.Restart();
            last = StagedRestore.Last(b.Options)!;
            Assert.True(last["ok"]!.GetValue<bool>(), last.ToJsonString());
            Assert.Equal("adopt", last.Str("keyPlan"));
            Assert.False(last["unreadableSecrets"]!.GetValue<bool>());
            Assert.Equal(sourceKey, b.Options.Security.MasterKey);
            Assert.Equal(0, await b.Scalar<long>("select count(*) from core.audit_log_foreign"));
            var secret = await b.Scalar<string>("select value->>'password' from core.settings where key = 'pkg_secret'");
            Assert.Equal("smtp-1403", new SecretProtector(b.Options).Unprotect(secret));
            Assert.True(await b.Scalar<long>("select count(*) from core.key_escrows where key_id = @sourceKeyId and verified_at is not null", new { sourceKeyId }) >= 1);
            await b.Sealed();
            verified = await b.Get<AuditService>().Verify();
            Assert.True(verified.Ok, verified.Message);
            Assert.True(verified.Keyed);
        }
        finally
        {
            File.Delete(export);
            File.Delete(demo);
        }
    }

    /// <summary>
    /// A package is another server's database, written as its author liked: nothing in it chooses a program this server
    /// runs, nor a file of this server it serves. The antivirus command an upload runs is raval.json's (machine
    /// configuration); one the package's storage settings name — as an earlier version kept it — is not run. A file row
    /// that names a path outside the attachment store is pointed back at its content (and told of), one written «after»
    /// the restore gives no day of access from now on, and nothing outside the store is served for them; an export row
    /// serves only an export file of the size it recorded, never another file of the server.
    /// </summary>
    [DbFact]
    public async Task A_package_chooses_no_program_the_server_runs_and_no_file_it_serves()
    {
        var export = Temp("crafted.ravbak");
        var marker = Temp("antivirus-ran");
        var command = OperatingSystem.IsWindows()
            ? $"cmd.exe /c echo ran > \"{marker}\" & rem {{file}}"
            : $"/bin/sh -c \"touch '{marker}'\" {{file}}";
        await using var b = await PackageServer.Start();
        // what the package's rows name on this server: a file of its data folder, and an export of it written before the
        // restore (whose name a package could guess, not its size)
        var secret = Path.Combine(b.Options.DataDir, "secret.txt");
        File.WriteAllText(secret, "TOP-SECRET");
        var earlier = Path.Combine(b.Options.DataDir, "raval-export-14040101-120000.ravbak");
        File.WriteAllText(earlier, "TOP-SECRET export of this server");
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("x"u8));
        Guid rooted = Uuid7.New(), climbing = Uuid7.New(), secretExport = Uuid7.New(), guessedExport = Uuid7.New();
        await using (var a = await PackageServer.Start())
        {
            var authorId = await a.User("pkg_author", admin: true);
            await using (var c = await a.Open())
                await c.ExecuteAsync("""
                    insert into core.settings (key, value) values ('storage', jsonb_build_object('antivirusCommand', @command::text))
                    on conflict (key) do update set value = excluded.value;
                    insert into core.blobs (id, sha256, size, content_type, file_name, storage_path, scan_status, created_by, created_at) values
                      (@rooted, @sha, 10, 'text/plain', 'a.txt', @secret, 'clean', @authorId, now()),
                      (@climbing, @sha, 10, 'text/plain', 'b.txt', '../secret.txt', 'clean', @authorId, now() + interval '10 years');
                    insert into core.backups (id, kind, status, file_name, directory, size_bytes) values
                      (@secretExport, 'export', 'ok', 'secret.txt', @dir, @secretSize),
                      (@guessedExport, 'export', 'ok', 'raval-export-14040101-120000.ravbak', @dir, 1234);
                    """, new
                {
                    command, rooted, climbing, sha, secret, authorId, secretExport, guessedExport, dir = b.Options.DataDir,
                    secretSize = new FileInfo(secret).Length,
                });
            await BackupPackage.Write(a.Options, a.Options.Db.Database, a.Options.BlobsDir, export, "export", CancellationToken.None);
        }
        try
        {
            await b.User("dst_admin", admin: true);
            var admin = await b.Login("dst_admin");
            var (status, info) = await PackageServer.Upload(admin, export);
            Assert.True(status == 200, info?.ToJsonString());
            Assert.Equal(202, (await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{info!.Str("id")}/restore",
                new { confirm = "بازگردانی", password = PackageServer.Password })).Status);
            await b.Restart();
            var last = StagedRestore.Last(b.Options)!;
            Assert.True(last["ok"]!.GetValue<bool>(), last.ToJsonString());

            // the package's own account uploads a file: the command its settings name is not run
            var author = await b.Login("pkg_author");
            using var content = new MultipartFormDataContent();
            content.Add(new ByteArrayContent("hello"u8.ToArray()), "file", "note.txt");
            using var r = await author.PostAsync("/api/files", content);
            var uploaded = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
            Assert.True(r.IsSuccessStatusCode, uploaded.ToJsonString());
            Assert.Equal("skipped", await b.Scalar<string>("select scan_status from core.blobs where id = @id", new { id = Guid.Parse(uploaded[0]!.Str("id")) }));
            Assert.False(File.Exists(marker), "the package's antivirus command ran");
            // the administrators (the package's, now) are told it is there and not run
            var shown = await author.GetJson("/api/admin/antivirus");
            Assert.Equal(command, shown.Str("earlier"));

            // the file rows name their content again, the one «written after» the restore no longer counts as just uploaded,
            // and the person who restored is told
            var store = $"{sha[..2]}/{sha[2..4]}/{sha}";
            Assert.Equal(store, await b.Scalar<string>("select storage_path from core.blobs where id = @rooted", new { rooted }));
            Assert.Equal(store, await b.Scalar<string>("select storage_path from core.blobs where id = @climbing", new { climbing }));
            Assert.True(await b.Scalar<bool>("select created_at < now() - interval '23 hours' from core.blobs where id = @climbing", new { climbing }));
            var warnings = last["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).ToList();
            Assert.Contains(warnings, w => w.StartsWith("۲ ردیف فایل") && w.Contains("مسیری بیرون از مخزن"));
            Assert.Contains(warnings, w => w.StartsWith("۱ ردیف فایل") && w.Contains("زمانی پس از اکنون"));
            // what the database's account could write after the restore serves nothing outside the store either
            await b.Scalar<int>("update core.blobs set storage_path = @secret where id = @rooted returning 1", new { secret, rooted });
            // (the rooted row is still its uploader's to read; the other is no longer «just uploaded»)
            foreach (var (id, expected) in new[] { (rooted, HttpStatusCode.NotFound), (climbing, HttpStatusCode.Forbidden) })
            {
                using var got = await author.GetAsync($"/api/files/{id}");
                var body = await got.Content.ReadAsStringAsync();
                Assert.True(got.StatusCode == expected, $"{(int)got.StatusCode} {body}");
                Assert.DoesNotContain("TOP-SECRET", body);
            }
            // an export row serves only an export file of the size it recorded
            foreach (var id in new[] { secretExport, guessedExport })
            {
                using var got = await author.GetAsync($"/api/admin/backups/{id}/download");
                var body = await got.Content.ReadAsStringAsync();
                Assert.True(got.StatusCode == HttpStatusCode.NotFound, $"{(int)got.StatusCode} {body}");
                Assert.DoesNotContain("TOP-SECRET", body);
            }
            Assert.True(File.Exists(secret) && File.Exists(earlier));
        }
        finally
        {
            File.Delete(export);
            File.Delete(marker);
        }
    }

    [DbFact]
    public async Task A_package_that_holds_no_stored_secrets_asks_for_none_under_another_master_key()
    {
        // as a demo package: nothing a key opens, so the notice of the restore does not ask for the secrets again
        var demo = Temp("demo.ravbak");
        await using (var a = await PackageServer.Start(SecretProtector.NewKey()))
        {
            await a.User("src_admin", admin: true);
            await using (var c = await a.Open())
                Assert.Equal(0, (await Backups.ProbeSecrets(c, a.Options.Security.MasterKey))!.Value.Samples);
            await BackupPackage.Write(a.Options, a.Options.Db.Database, a.Options.BlobsDir, demo, "demo", CancellationToken.None);
        }
        try
        {
            await using var b = await PackageServer.Start();
            await b.User("dst_admin", admin: true);
            var admin = await b.Login("dst_admin");
            var (status, info) = await PackageServer.Upload(admin, demo);
            Assert.True(status == 200, info?.ToJsonString());
            Assert.Equal("otherKey", info!["key"]!.Str("situation"));
            Assert.Equal(202, (await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{info.Str("id")}/restore",
                new { confirm = "بازگردانی", password = PackageServer.Password })).Status);
            await b.Restart();
            var last = StagedRestore.Last(b.Options)!;
            Assert.True(last["ok"]!.GetValue<bool>(), last.ToJsonString());
            Assert.Equal("foreign", last.Str("keyPlan"));
            Assert.False(last["unreadableSecrets"]!.GetValue<bool>());
            Assert.Empty(last["warnings"]!.AsArray());
            Assert.Equal("false", await b.Scalar<string>("select details->>'unreadableSecrets' from core.audit_log where action = 'system.restored'"));
            // as the Operations page reads it
            var shown = await (await b.Login("src_admin")).GetJson("/api/admin/backups/restore/last");
            Assert.False(shown["last"]!["unreadableSecrets"]!.GetValue<bool>());
        }
        finally { File.Delete(demo); }
    }

    [DbFact]
    public async Task A_package_with_an_event_trigger_a_foreign_server_or_an_untrusted_function_is_refused_before_anything_is_swapped()
    {
        var key = SecretProtector.NewKey();
        var packages = new List<(string File, string Expected)>();
        await using (var a = await PackageServer.Start(key))
        {
            async Task Package(string setup, string teardown, string expected)
            {
                var file = Temp(packages.Count + ".ravbak");
                await using (var c = await a.Open()) await c.ExecuteAsync(setup);
                await BackupPackage.Write(a.Options, a.Options.Db.Database, a.Options.BlobsDir, file, "export", CancellationToken.None);
                await using (var c = await a.Open()) await c.ExecuteAsync(teardown);
                packages.Add((file, expected));
            }
            await Package("""
                create function core.t_ddl() returns event_trigger language plpgsql as $$ begin end $$;
                create event trigger t_grab on ddl_command_start execute function core.t_ddl();
                """, "drop event trigger t_grab; drop function core.t_ddl();", "تریگر رویداد");
            await Package("""
                create extension if not exists postgres_fdw;
                create server t_elsewhere foreign data wrapper postgres_fdw options (host '127.0.0.1', dbname 'postgres');
                """, "drop server t_elsewhere; drop extension postgres_fdw;", "سرور خارجی");
            await Package("create function core.t_inc(integer) returns integer language internal immutable strict as 'int4inc';",
                "drop function core.t_inc(integer);", "internal");
        }
        await using var b = await PackageServer.Start(key);
        var adminId = await b.User("dst_admin", admin: true);
        await using (var c = await b.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('live_marker', '{}'::jsonb)");
        try
        {
            foreach (var (file, expected) in packages)
            {
                // staged as the page stages it (the package among the uploads, the request for the next start)
                Directory.CreateDirectory(StagedRestore.IncomingFolder(b.Options));
                var id = Guid.NewGuid();
                var staged = Path.Combine(StagedRestore.IncomingFolder(b.Options), $"{id:N}.ravbak");
                File.Copy(file, staged);
                var sha = await BackupPackage.Sha256(staged, CancellationToken.None);
                var keyId = MasterKeyEscrow.KeyIdOf(key);
                StagedRestore.Request(b.Options, new RestoreRequest(id, staged, Path.GetFileName(file), sha, DateTime.UtcNow,
                    new RestorePerson(adminId, "dst_admin", "dst_admin"), "same", keyId, keyId, "the same key"));

                var outcome = (await StagedRestore.ApplyPending(b.Options))!;
                Assert.False(outcome["ok"]!.GetValue<bool>(), outcome.ToJsonString());
                Assert.Contains(expected, outcome.Str("error"));
                Assert.Contains("چیزی جایگزین نشد", outcome.Str("error"));
                Assert.False(StagedRestore.HasPending(b.Options));
                // the live database is the one from before, nothing was made beside it
                Assert.Equal(1, await b.Scalar<long>("select count(*) from core.settings where key = 'live_marker'"));
                Assert.Equal(0, await b.Scalar<long>("select count(*) from pg_database where starts_with(datname, @p)", new { p = b.Name + "__" }));
                Assert.Equal(0, await b.Scalar<long>("select count(*) from pg_event_trigger"));
                Assert.Equal(outcome.Str("error"), StagedRestore.Last(b.Options)!.Str("error"));
                Assert.True(await b.Scalar<long>("select count(*) from core.audit_log where action = 'system.restore_failed' and details->>'sha256' = @sha", new { sha }) == 1);
            }
            // the page shows the last refusal
            var admin = await b.Login("dst_admin");
            var shown = await admin.GetJson("/api/admin/backups/restore/last");
            Assert.False(shown["last"]!["ok"]!.GetValue<bool>());
            Assert.Contains("internal", shown["last"]!.Str("error"));
        }
        finally
        {
            foreach (var (file, _) in packages) File.Delete(file);
        }
    }

    [DbFact]
    public async Task A_package_is_never_restored_as_an_account_that_reaches_past_its_database()
    {
        var key = SecretProtector.NewKey();
        var package = Temp("program.ravbak");
        var marker = Temp("ran.txt");
        await using (var a = await PackageServer.Start(key))
        {
            // the package's code, made by the application's account as anyone who can write a package can make it: a
            // materialized view whose function runs a program of the server's machine once it runs in the database a
            // restore restores into, where pg_restore refreshes the view as the account it runs as
            await using var c = await a.Open();
            await c.ExecuteAsync($$"""
                set role "{{a.Role}}";
                create function core.t_probe() returns integer language plpgsql as $f$
                begin
                  if right(current_database(), 9) = '__restore' then
                    execute format('copy (select 1 where false) to program %L', 'echo ran > "{{marker}}"');
                  end if;
                  return 1;
                end $f$;
                create materialized view core.t_mv as select core.t_probe() as v;
                reset role;
                """);
            await BackupPackage.Write(a.Options, a.Options.Db.Database, a.Options.BlobsDir, package, "export", CancellationToken.None);
        }
        await using var b = await PackageServer.Start(key);
        var adminId = await b.User("acct_admin", admin: true);
        await using (var c = await b.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('live_marker', '{}'::jsonb)");
        async Task Role(string sql)
        {
            await using var c = await b.Open("postgres");
            await c.ExecuteAsync(sql);
        }
        // staged as the page stages it, applied as the next start applies it
        async Task<JsonNode> Apply(RavalOptions options)
        {
            Directory.CreateDirectory(StagedRestore.IncomingFolder(b.Options));
            var id = Guid.NewGuid();
            var staged = Path.Combine(StagedRestore.IncomingFolder(b.Options), $"{id:N}.ravbak");
            File.Copy(package, staged);
            var keyId = MasterKeyEscrow.KeyIdOf(key);
            StagedRestore.Request(b.Options, new RestoreRequest(id, staged, "program.ravbak", await BackupPackage.Sha256(staged, CancellationToken.None),
                DateTime.UtcNow, new RestorePerson(adminId, "acct_admin", "acct_admin"), "same", keyId, keyId, "the same key"));
            return (await StagedRestore.ApplyPending(options))!;
        }
        async Task Kept(JsonNode outcome, string? refusedFor)
        {
            Assert.False(outcome["ok"]!.GetValue<bool>(), outcome.ToJsonString());
            if (refusedFor is not null) Assert.Equal(StagedRestore.AccountRefusal(refusedFor), outcome.Str("error"));
            else Assert.Contains("pg_restore", outcome.Str("error"));
            Assert.False(File.Exists(marker), "the package's code ran a program of the server's machine");
            Assert.False(StagedRestore.HasPending(b.Options));
            Assert.Equal(1, await b.Scalar<long>("select count(*) from core.settings where key = 'live_marker'"));
            Assert.Equal(0, await b.Scalar<long>("select count(*) from pg_database where starts_with(datname, @p)", new { p = b.Name + "__" }));
        }
        try
        {
            // a superuser as the application's account and no db.adminUsername (a development setup on the superuser)
            var su = new NpgsqlConnectionStringBuilder(TestDb.ServerConnection);
            var onSuperuser = new RavalOptions
            {
                DataDir = b.Options.DataDir,
                ConfigFile = b.Options.ConfigFile,
                Db = { Host = su.Host!, Port = su.Port, Database = b.Name, Username = su.Username!, Password = su.Password, PgBinDir = TestDb.PgBin },
                Security = { MasterKey = key, WindowsAuth = false },
            };
            await Kept(await Apply(onSuperuser), su.Username!);

            // the application's account made a superuser after setup
            await Role($"alter role \"{b.Role}\" superuser");
            await Kept(await Apply(b.Options), b.Role);
            await Role($"alter role \"{b.Role}\" nosuperuser");

            // given the server's programs: refused at the confirmation already (the server does not stop), and at the start
            await Role($"grant pg_execute_server_program to \"{b.Role}\"");
            var admin = await b.Login("acct_admin");
            var (status, info) = await PackageServer.Upload(admin, package);
            Assert.True(status == 200, info?.ToJsonString());
            var asked = await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{info!.Str("id")}/restore",
                new { confirm = "بازگردانی", password = PackageServer.Password });
            Assert.Equal((409, "restore_account"), (asked.Status, asked.Body.Str("code")));
            Assert.Equal(StagedRestore.AccountRefusal(b.Role), asked.Body.Str("title"));
            Assert.False(StagedRestore.HasPending(b.Options));
            Assert.True(b.Restarts.Stops.IsEmpty);
            await Kept(await Apply(b.Options), b.Role);
            await Role($"revoke pg_execute_server_program from \"{b.Role}\"");

            // the account setup makes: the package's code runs without the server's programs and pg_restore stops at it
            await Kept(await Apply(b.Options), null);
        }
        finally
        {
            await Role($"alter role \"{b.Role}\" nosuperuser; revoke pg_execute_server_program from \"{b.Role}\"");
            File.Delete(package);
            File.Delete(marker);
        }
    }

    [DbFact]
    public async Task A_package_whose_code_puts_an_operator_where_sessions_look_runs_nothing_as_the_superuser_and_is_refused()
    {
        var key = SecretProtector.NewKey();
        var marker = Temp("su-ran.txt");
        var packages = new List<(string File, string[] Expected)>();
        await using (var a = await PackageServer.Start(key))
        {
            var superuser = a.Options.Db.AdminUsername!;
            // the package's code, as the application's account, in the database a restore restores into: an operator
            // ||(name, name) in the schema given, whose function runs a program of the server's machine when a superuser
            // calls it — a session searching that schema takes it for «'text' || name» before pg_catalog's ||(text, text)
            string Plant(string schema) => $$"""
                execute $x$create function {{schema}}.t_cat(name, name) returns text language plpgsql as $b$
                  begin
                    if (select rolsuper from pg_catalog.pg_roles where rolname = current_user) then
                      execute pg_catalog.format('copy (select 1 where false) to program %L', 'echo ran as superuser > "{{marker}}"');
                    end if;
                    return $1::text operator(pg_catalog.||) $2::text;
                  end $b$$x$;
                execute 'create operator {{schema}}.|| (leftarg = name, rightarg = name, function = {{schema}}.t_cat)';
                """;
            async Task Package(string code, string teardown, params string[] expected)
            {
                var file = Temp(packages.Count + ".ravbak");
                await using (var c = await a.Open()) await c.ExecuteAsync($"set role \"{a.Role}\";\n{code}\nreset role;");
                await BackupPackage.Write(a.Options, a.Options.Db.Database, a.Options.BlobsDir, file, "export", CancellationToken.None);
                await using (var c = await a.Open()) await c.ExecuteAsync(teardown);
                packages.Add((file, expected));
            }
            // run while pg_restore refreshes a materialized view
            string Refreshed(string body) => $$"""
                create function core.t_plant() returns integer language plpgsql as $f$
                begin
                  if right(current_database(), 9) = '__restore' then
                    {{body}}
                  end if;
                  return 1;
                end $f$;
                create materialized view core.t_mv as select core.t_plant() as v;
                """;
            const string dropRefreshed = "drop materialized view core.t_mv; drop function core.t_plant();";
            // public, which the database's owner holds by default: closed to the application's account before pg_restore,
            // which stops at the code that tries
            await Package(Refreshed(Plant("public")), dropRefreshed, "pg_restore", "core.t_plant()");
            // the schema named after the superuser, first on its default search path: the restore's own check reads the
            // catalog as the application's account and searches pg_catalog alone — and refuses the schema
            await Package(Refreshed($"execute 'create schema \"{superuser}\"';\n" + Plant($"\"{superuser}\"")), dropRefreshed, $"schema {superuser}");
            // one of Raval's schemas: no session searches it, yet Raval makes no operator
            await Package(Refreshed(Plant("core")), dropRefreshed, "operator core.||");
            // made by a trigger of the package once the migrations and the clean-up write its tables: checked again then
            await Package($$"""
                create function core.t_after() returns trigger language plpgsql as $f$
                begin
                  if right(current_database(), 9) = '__restore' then
                    {{Plant("core")}}
                  end if;
                  return null;
                end $f$;
                create trigger t_after after delete on iam.sessions for each statement execute function core.t_after();
                """, "drop trigger t_after on iam.sessions; drop function core.t_after();", "operator core.||");
        }
        await using var b = await PackageServer.Start(key);
        var adminId = await b.User("op_admin", admin: true);
        await using (var c = await b.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('live_marker', '{}'::jsonb)");
        try
        {
            // the application's account reaches nothing past its database: the restore runs the package's code as it
            await using (var c = await b.Open("postgres"))
                Assert.Empty(await RestoreToc.Powers(c, b.Role, CancellationToken.None));
            foreach (var (file, expected) in packages)
            {
                Directory.CreateDirectory(StagedRestore.IncomingFolder(b.Options));
                var id = Guid.NewGuid();
                var staged = Path.Combine(StagedRestore.IncomingFolder(b.Options), $"{id:N}.ravbak");
                File.Copy(file, staged);
                var keyId = MasterKeyEscrow.KeyIdOf(key);
                StagedRestore.Request(b.Options, new RestoreRequest(id, staged, Path.GetFileName(file), await BackupPackage.Sha256(staged, CancellationToken.None),
                    DateTime.UtcNow, new RestorePerson(adminId, "op_admin", "op_admin"), "same", keyId, keyId, "the same key"));
                var outcome = (await StagedRestore.ApplyPending(b.Options))!;
                Assert.False(File.Exists(marker),
                    $"the package's code ran a program of the server's machine as the superuser ({(File.Exists(marker) ? File.ReadAllText(marker).Trim() : "")}); outcome: {outcome.ToJsonString()}");
                Assert.False(outcome["ok"]!.GetValue<bool>(), outcome.ToJsonString());
                foreach (var e in expected) Assert.True(outcome.Str("error").Contains(e, StringComparison.Ordinal), $"«{e}» not in {outcome.ToJsonString()}");
                Assert.False(StagedRestore.HasPending(b.Options));
                Assert.Equal(1, await b.Scalar<long>("select count(*) from core.settings where key = 'live_marker'"));
                Assert.Equal(0, await b.Scalar<long>("select count(*) from pg_database where starts_with(datname, @p)", new { p = b.Name + "__" }));
                Assert.Equal(0, await b.Scalar<long>("select count(*) from pg_operator where oprname = '||' and oprleft = 'pg_catalog.name'::regtype and oprright = 'pg_catalog.name'::regtype"));
            }
        }
        finally
        {
            foreach (var (file, _) in packages) File.Delete(file);
            File.Delete(marker);
        }
    }

    [DbFact]
    public async Task The_restored_catalog_is_read_through_pg_catalog_alone_and_what_raval_never_makes_is_named()
    {
        var name = "raval_t_" + Guid.NewGuid().ToString("N")[..12];
        var role = name + "_app";
        var password = "app-" + Guid.NewGuid().ToString("N");
        await using (var c = await PatientConnects.Open(TestDb.ServerConnection))
        {
            await c.ExecuteAsync($"create role \"{role}\" login password '{password}'");
            await c.ExecuteAsync($"create database \"{name}\" owner \"{role}\" encoding 'UTF8' template template0");
        }
        try
        {
            // as a restore makes it: the extensions by the superuser, the rest by the application's account
            await using (var c = await PatientConnects.Open(new NpgsqlConnectionStringBuilder(TestDb.ServerConnection) { Database = name, Pooling = false }.ConnectionString))
                foreach (var ext in new[] { "vector", "pg_trgm", "citext", "pgcrypto" })
                    await c.ExecuteAsync($"create extension if not exists {ext}");
            var schemas = new HashSet<string>(StringComparer.Ordinal) { "core" };
            var extensions = new[] { "citext", "pg_trgm", "pgcrypto", "vector" };
            // the account's own connection, its search path as it comes ("$user", public)
            await using var app = await PatientConnects.Open(new NpgsqlConnectionStringBuilder(TestDb.ServerConnection)
            {
                Database = name, Username = role, Password = password, Pooling = false,
            }.ConnectionString);
            await app.ExecuteAsync("create schema core; create table core.t (a integer, b integer); create table core.t_calls (n integer)");
            Assert.Empty(await RestoreToc.CatalogProblems(app, schemas, extensions, CancellationToken.None));

            // in the account's own schema, first on its path, an operator ||(name, name) that counts its calls; and the kinds
            // Raval never makes, wherever they are, and what is in public but not an extension's
            await app.ExecuteAsync("select pg_catalog.set_config('search_path', '\"$user\", public', false)");
            await app.ExecuteAsync($$"""
                create schema "{{role}}";
                create function "{{role}}".t_cat(name, name) returns text language plpgsql as $$
                  begin insert into core.t_calls values (1); return $1::text operator(pg_catalog.||) $2::text; end $$;
                create operator "{{role}}".|| (leftarg = name, rightarg = name, function = "{{role}}".t_cat);
                create function core.t_add(integer, integer) returns integer language sql as 'select $1 + $2';
                create aggregate core.t_sum(integer) (sfunc = core.t_add, stype = integer);
                create type core.t_box as (v integer);
                create function core.t_box_int(core.t_box) returns integer language sql as 'select $1.v';
                create cast (core.t_box as integer) with function core.t_box_int(core.t_box);
                create collation core.t_coll (provider = libc, locale = 'C');
                create text search configuration core.t_cfg (copy = pg_catalog.simple);
                create text search dictionary core.t_dict (template = pg_catalog.simple);
                create function public.t_f() returns integer language sql as 'select 1';
                create table public.t_tab (a integer);
                create type public.t_mood as enum ('a', 'b');
                create statistics public.t_st on a, b from core.t;
                """);
            var found = await RestoreToc.CatalogProblems(app, schemas, extensions, CancellationToken.None);
            Assert.Equal(0L, await app.ExecuteScalarAsync<long>("select count(*) from core.t_calls"));
            foreach (var expected in new[]
                     {
                         $"schema {role}", $"operator {role}.||", "function core.t_sum (internal)", "cast core.t_box as integer", "collation core.t_coll",
                         "text search configuration core.t_cfg", "text search dictionary core.t_dict", "function public.t_f", "object public.t_tab",
                         "type public.t_mood", "statistics public.t_st",
                     })
                Assert.Contains(expected, found);
        }
        finally
        {
            await using var c = await PatientConnects.Open(TestDb.ServerConnection);
            await c.ExecuteAsync($"drop database if exists \"{name}\" with (force)");
            await c.ExecuteAsync($"drop role if exists \"{role}\"");
        }
    }

    [DbFact]
    public async Task A_restore_cut_off_while_the_databases_are_renamed_is_finished_or_given_up_at_the_next_start()
    {
        await using var s = await PackageServer.Start();
        var adminId = await s.User("swap_admin", admin: true);
        await using (var c = await s.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('in_package', '{}'::jsonb)");
        var file = Temp("swap.ravbak");
        await BackupPackage.Write(s.Options, s.Options.Db.Database, s.Options.BlobsDir, file, "export", CancellationToken.None);
        await using (var c = await s.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('after_package', '{}'::jsonb)");
        try
        {
            Directory.CreateDirectory(StagedRestore.IncomingFolder(s.Options));
            var id = Guid.NewGuid();
            var staged = Path.Combine(StagedRestore.IncomingFolder(s.Options), $"{id:N}.ravbak");
            File.Copy(file, staged);
            var sha = await BackupPackage.Sha256(staged, CancellationToken.None);
            var keyId = MasterKeyEscrow.KeyIdOf(s.Options.Security.MasterKey);
            var request = new RestoreRequest(id, staged, "swap.ravbak", sha, DateTime.UtcNow, new RestorePerson(adminId, "swap_admin", "swap_admin"),
                "same", keyId, keyId, "the same key");
            StagedRestore.Request(s.Options, request);
            await s.Restart();
            var first = StagedRestore.Last(s.Options)!;
            Assert.True(first["ok"]!.GetValue<bool>(), first.ToJsonString());
            var before = first.Str("before");
            async Task<long> Restored() =>
                await s.Scalar<long>("select count(*) from core.audit_log where action = 'system.restored' and details->>'sha256' = @sha", new { sha });
            Assert.Equal(1, await Restored());

            // what a run leaves when the server stops while it renames the databases: the package still among the uploads,
            // applying.json recording the renames and the name the database before goes under
            void CutOff(string beforeName)
            {
                var done = Path.Combine(StagedRestore.DoneFolder(s.Options), Path.GetFileName(staged));
                if (File.Exists(done)) File.Move(done, staged);
                var state = JsonSerializer.SerializeToNode(request, StagedRestore.FileJson)!.AsObject();
                state["phase"] = "swapping";
                state["stamp"] = "14031001-000000";
                state["before"] = beforeName;
                File.WriteAllText(Path.Combine(StagedRestore.Folder(s.Options), "applying.json"), state.ToJsonString());
            }

            // stopped once the renames had committed (the database before is under its new name): finished at the next start
            CutOff(before);
            await s.Restart();
            var resumed = StagedRestore.Last(s.Options)!;
            Assert.True(resumed["ok"]!.GetValue<bool>(), resumed.ToJsonString());
            Assert.Equal(before, resumed.Str("before"));
            Assert.False(resumed["unreadableSecrets"]!.GetValue<bool>()); // asked of the restored database, though this run prepared nothing
            Assert.Equal(2, await Restored());
            Assert.False(StagedRestore.HasPending(s.Options));
            Assert.True(File.Exists(Path.Combine(StagedRestore.DoneFolder(s.Options), Path.GetFileName(staged))));
            Assert.Equal(1, await s.Scalar<long>("select count(*) from core.settings where key = 'in_package'"));
            Assert.Equal(0, await s.Scalar<long>("select count(*) from core.settings where key = 'after_package'"));

            // stopped before they committed (the restored copy still under its own name): given up, the database in use kept
            await using (var c = await s.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('live_marker', '{}'::jsonb)");
            await using (var c = await s.Open("postgres")) await c.ExecuteAsync($"create database \"{s.Name}__restore\" owner \"{s.Role}\"");
            CutOff(s.Name + "__before_restore_20990101000000");
            await s.Restart();
            var given = StagedRestore.Last(s.Options)!;
            Assert.False(given["ok"]!.GetValue<bool>(), given.ToJsonString());
            Assert.Contains("پایگاه دادهٔ پیشین سر جای خود است", given.Str("error"));
            Assert.False(StagedRestore.HasPending(s.Options));
            Assert.Equal(1, await s.Scalar<long>("select count(*) from core.settings where key = 'live_marker'"));
            Assert.Equal(0, await s.Scalar<long>("select count(*) from pg_database where datname = @d", new { d = s.Name + "__restore" }));
            Assert.Equal(1, await s.Scalar<long>("select count(*) from pg_database where datname = @d", new { d = before }));
        }
        finally { File.Delete(file); }
    }

    [DbFact]
    public async Task A_restore_finished_at_the_next_start_still_tells_of_stored_secrets_the_key_does_not_open()
    {
        await using var s = await PackageServer.Start();
        var adminId = await s.User("keys_admin", admin: true);
        // a package of this server's key whose database holds a secret stored under another key (one changed by hand)
        var stale = new SecretProtector(Convert.FromBase64String(SecretProtector.NewKey())).Protect("mail-password");
        await using (var c = await s.Open())
            await c.ExecuteAsync("insert into core.settings (key, value) values ('t_mail', jsonb_build_object('password', @stale))", new { stale });
        var file = Temp("stale.ravbak");
        await BackupPackage.Write(s.Options, s.Options.Db.Database, s.Options.BlobsDir, file, "export", CancellationToken.None);
        try
        {
            Directory.CreateDirectory(StagedRestore.IncomingFolder(s.Options));
            var id = Guid.NewGuid();
            var staged = Path.Combine(StagedRestore.IncomingFolder(s.Options), $"{id:N}.ravbak");
            File.Copy(file, staged);
            var keyId = MasterKeyEscrow.KeyIdOf(s.Options.Security.MasterKey)!;
            var request = new RestoreRequest(id, staged, "stale.ravbak", await BackupPackage.Sha256(staged, CancellationToken.None), DateTime.UtcNow,
                new RestorePerson(adminId, "keys_admin", "keys_admin"), "same", keyId, keyId, "the same key");
            // the server stopped once the databases were renamed: the run that prepared the restore (and said what it found
            // of the secrets) is gone, the database before is under its new name, the next start finishes the restore
            var before = s.Name + "__before_restore_14031001-000000";
            await using (var c = await s.Open("postgres")) await c.ExecuteAsync($"create database \"{before}\" owner \"{s.Role}\"");
            var state = JsonSerializer.SerializeToNode(request, StagedRestore.FileJson)!.AsObject();
            state["phase"] = "swapping";
            state["stamp"] = "14031001-000000";
            state["before"] = before;
            Directory.CreateDirectory(StagedRestore.Folder(s.Options));
            File.WriteAllText(Path.Combine(StagedRestore.Folder(s.Options), "applying.json"), state.ToJsonString());
            await s.Restart();

            var resumed = StagedRestore.Last(s.Options)!;
            Assert.True(resumed["ok"]!.GetValue<bool>(), resumed.ToJsonString());
            Assert.Equal("same", resumed.Str("keyPlan"));
            Assert.True(resumed["unreadableSecrets"]!.GetValue<bool>());
            // the log of the run says it, as a run that prepared the restore says it
            Assert.Contains($"stored secrets do not open with the master key {keyId}", File.ReadAllText(resumed.Str("log")));
            // and the page is told (its notice reads unreadableSecrets, whatever the key plan)
            var admin = await s.Login("keys_admin");
            var shown = await admin.GetJson("/api/admin/backups/restore/last");
            Assert.True(shown["last"]!["unreadableSecrets"]!.GetValue<bool>());
        }
        finally { File.Delete(file); }
    }

    [DbFact]
    public async Task The_powers_a_restore_refuses_are_found_through_memberships()
    {
        var p = "raval_t_pw_" + Guid.NewGuid().ToString("N")[..8];
        await using var c = await PatientConnects.Open(TestDb.ServerConnection);
        try
        {
            await c.ExecuteAsync($"""
                create role {p}_plain login;
                create role {p}_su superuser nologin;
                create role {p}_mid nologin;
                grant pg_read_server_files to {p}_mid;
                create role {p}_nested login in role {p}_mid;
                create role {p}_noinherit login noinherit in role {p}_mid;
                create role {p}_sumember login in role {p}_su;
                create role {p}_writer login in role pg_write_server_files;
                """);
            Assert.Empty(await RestoreToc.Powers(c, p + "_plain", CancellationToken.None));
            Assert.Empty(await RestoreToc.Powers(c, p + "_unknown", CancellationToken.None));
            Assert.Equal(new[] { "pg_read_server_files" }, await RestoreToc.Powers(c, p + "_nested", CancellationToken.None));
            Assert.Equal(new[] { "pg_read_server_files" }, await RestoreToc.Powers(c, p + "_noinherit", CancellationToken.None));
            Assert.Equal(new[] { $"member of the superuser {p}_su" }, await RestoreToc.Powers(c, p + "_sumember", CancellationToken.None));
            Assert.Equal(new[] { "pg_write_server_files" }, await RestoreToc.Powers(c, p + "_writer", CancellationToken.None));
            Assert.Equal(new[] { "superuser" }, await RestoreToc.Powers(c, new NpgsqlConnectionStringBuilder(TestDb.ServerConnection).Username!, CancellationToken.None));
        }
        finally
        {
            await c.ExecuteAsync($"drop role if exists {p}_plain, {p}_nested, {p}_noinherit, {p}_sumember, {p}_writer, {p}_mid, {p}_su");
        }
    }

    /// <summary>
    /// A package written by a newer PostgreSQL than this server's (the demo package of a release built on PostgreSQL 17,
    /// uploaded to a server on 16) is refused when it is uploaded, in Persian and naming both versions — not after the
    /// server has stopped for its restore, where pg_restore would fail on its archive's header — and nothing of it is kept.
    /// </summary>
    [DbFact]
    public async Task A_package_of_a_newer_PostgreSQL_is_refused_at_the_upload()
    {
        await using var s = await PackageServer.Start();
        await s.User("pgv_admin", admin: true);
        var admin = await s.Login("pgv_admin");
        var package = Temp("pg.ravbak");
        var newer = Temp("pg-newer.ravbak");
        try
        {
            await BackupPackage.Write(s.Options, s.Options.Db.Database, s.Options.BlobsDir, package, "export", CancellationToken.None);
            Assert.Equal(await PgVersions.Server(s.Options, CancellationToken.None), PgVersions.Major(BackupPackage.Inspect(package).PgVersion));
            await WithManifest(package, newer, m => m["pgVersion"] = "99.1 (Debian 99.1-1.pgdg120+1)");
            var server = (await PgVersions.Server(s.Options, CancellationToken.None))!.Value;
            var (status, body) = await PackageServer.Upload(admin, newer);
            Assert.Equal((400, "newer_postgres"), (status, body.Str("code")));
            Assert.Contains("PostgreSQL ۹۹", body.Str("title"));
            Assert.Contains($"PostgreSQL {Raval.Core.Persian.PersianText.ToPersianDigits(server.ToString())}", body.Str("title"));
            Assert.Empty(Directory.EnumerateFiles(StagedRestore.IncomingFolder(s.Options)));
            // the package of this server's own PostgreSQL is taken
            Assert.Equal(200, (await PackageServer.Upload(admin, package)).Status);
        }
        finally
        {
            BackupPackage.TryDelete(package);
            BackupPackage.TryDelete(newer);
        }
    }

    /// <summary>A copy of a package whose manifest is changed by <paramref name="change"/>.</summary>
    internal static async Task WithManifest(string package, string to, Action<JsonObject> change)
    {
        using var from = System.IO.Compression.ZipFile.OpenRead(package);
        using var into = System.IO.Compression.ZipFile.Open(to, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var e in from.Entries)
        {
            var n = into.CreateEntry(e.FullName, System.IO.Compression.CompressionLevel.NoCompression);
            await using var w = n.Open();
            await using var r = e.Open();
            if (e.FullName == "manifest.json")
            {
                var m = JsonNode.Parse(r)!.AsObject();
                change(m);
                await w.WriteAsync(Encoding.UTF8.GetBytes(m.ToJsonString()));
            }
            else await r.CopyToAsync(w);
        }
    }

    /// <summary>A dump whose archive format is newer than this server's pg_restore reads (a backup names no PostgreSQL):
    /// pg_restore's refusal of its header is said in Persian, with the version of the pg_restore that refused it.</summary>
    [DbFact]
    public async Task A_dump_of_a_newer_PostgreSQL_is_refused_in_Persian()
    {
        // pg_restore of the test server's version (RAVAL_TEST_PG_BIN on CI's Windows job, where none is on the PATH)
        var o = new RavalOptions { DataDir = Path.Combine(Path.GetTempPath(), $"raval-pgv-{Guid.NewGuid():N}"), Db = { PgBinDir = TestDb.PgBin } };
        Directory.CreateDirectory(o.LogsDir);
        var dump = Temp("newer.dump");
        // a custom-format archive's header, of a format version no pg_restore of today reads
        File.WriteAllBytes(dump, [.. "PGDMP"u8, 1, 99, 0, 4, 8, 8, 1, .. new byte[64]]);
        try
        {
            using var log = new RestoreLog(o, "test", (ILogger?)null);
            var refused = await Assert.ThrowsAsync<RestoreRefusedException>(() =>
                RestoreToc.Plan(o, dump, Temp("restore.list"), new HashSet<string> { "core" }, log, CancellationToken.None));
            Assert.Contains("pg_restore", refused.Message);
            Assert.Contains("تازه‌تری", refused.Message);
            var tools = (await PgVersions.Restore(o, CancellationToken.None))!.Value;
            Assert.Contains($"PostgreSQL {Raval.Core.Persian.PersianText.ToPersianDigits(tools.ToString())}", refused.Message);
        }
        finally
        {
            BackupPackage.TryDelete(dump);
            Directory.Delete(o.DataDir, true);
        }
    }

    [DbFact]
    public async Task A_package_of_a_newer_version_is_refused_at_the_upload()
    {
        await using var s = await PackageServer.Start();
        await s.User("ver_admin", admin: true);
        var admin = await s.Login("ver_admin");
        var package = Temp("newer.ravbak");
        var newer = Temp("newer2.ravbak");
        try
        {
            await BackupPackage.Write(s.Options, s.Options.Db.Database, s.Options.BlobsDir, package, "export", CancellationToken.None);
            // the same package, its manifest naming a version this server does not have yet
            using (var from = System.IO.Compression.ZipFile.OpenRead(package))
            using (var to = System.IO.Compression.ZipFile.Open(newer, System.IO.Compression.ZipArchiveMode.Create))
            {
                foreach (var e in from.Entries)
                {
                    var n = to.CreateEntry(e.FullName, System.IO.Compression.CompressionLevel.NoCompression);
                    await using var w = n.Open();
                    await using var r = e.Open();
                    if (e.FullName == "manifest.json")
                    {
                        var m = JsonNode.Parse(r)!.AsObject();
                        m["version"] = "99.0.0";
                        await w.WriteAsync(Encoding.UTF8.GetBytes(m.ToJsonString()));
                    }
                    else await r.CopyToAsync(w);
                }
            }
            var (status, body) = await PackageServer.Upload(admin, newer);
            Assert.Equal((400, "newer_version"), (status, body.Str("code")));
            Assert.Contains("99.0.0", body.Str("title"));
            // nothing of it is kept
            Assert.Empty(Directory.EnumerateFiles(StagedRestore.IncomingFolder(s.Options)));

            // what is not a package is refused, and an upload past the setting's size too
            File.WriteAllText(package + ".txt", "not a package");
            Assert.Equal(400, (await PackageServer.Upload(admin, package + ".txt", "x.ravbak")).Status);
            Assert.Equal(400, (await PackageServer.Upload(admin, package, "x.zip")).Status);
            Assert.Empty(Directory.EnumerateFiles(StagedRestore.IncomingFolder(s.Options)));
        }
        finally
        {
            File.Delete(package);
            File.Delete(package + ".txt");
            File.Delete(newer);
        }
    }

    private static async Task<string> WaitJob(PackageServer s, Guid id)
    {
        for (var i = 0; i < 1200; i++)
        {
            await using (var c = await s.Open())
            {
                var job = await c.QueryFirstOrDefaultAsync<(string Status, string? Error)>("select status, last_error from core.jobs where id = @id", new { id });
                if (job.Status is "done") return job.Status;
                if (job.Status is "failed" or "dead" or "cancelled") return $"{job.Status}: {job.Error}";
            }
            await Task.Delay(100);
        }
        return "timeout";
    }

    private static async Task<bool> Eventually(Func<Task<bool>> check, int seconds = 10)
    {
        for (var i = 0; i < seconds * 10; i++)
        {
            if (await check()) return true;
            await Task.Delay(100);
        }
        return false;
    }
}
