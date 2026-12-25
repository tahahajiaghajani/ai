using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Security;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// The whole server in memory (TestServer) on a fresh database, with a fake AI. Helpers create users and
/// signed-in HTTP clients. Use as IClassFixture&lt;TestApp&gt; for API tests.
/// </summary>
public sealed class TestApp : IAsyncLifetime
{
    public TestDb Database { get; } = new();
    public WebApplication App { get; private set; } = null!;
    public FakeAiGateway Ai { get; } = new();
    public IServiceProvider Services => App.Services;
    public RavalOptions Options { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-test-" + Database.Name);
        Directory.CreateDirectory(dataDir);
        Options = new RavalOptions
        {
            DataDir = dataDir,
            ConfigFile = Path.Combine(dataDir, "raval.json"),
            Db = { Host = cs.Host!, Port = cs.Port, Database = cs.Database!, Username = cs.Username!, Password = cs.Password },
            Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
            Server = { HttpPort = 0, HttpsPort = 0 },
            Ai = { Runtime = "off" },
            // the tests' SMTP, SMS and service fakes listen on this machine's loopback, which only raval.json opens
            Outbound = { AllowLocal = ["127.0.0.1", "::1"] },
        };
        App = ServerHost.Build([], Options, s =>
        {
            s.RemoveAll<IAiGateway>();
            s.AddSingleton<IAiGateway>(Ai);
        }, b => b.WebHost.UseTestServer());
        await App.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        await Database.DisposeAsync();
        try { Directory.Delete(Options.DataDir, true); } catch { }
    }

    public HttpClient Client()
    {
        var c = App.GetTestClient();
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        return c;
    }

    /// <summary>Creates an active local user; with <paramref name="admin"/> a system administrator.</summary>
    public async Task<Guid> CreateUser(string username, string password = "Test-Pass-12345", bool admin = false, Guid? orgUnitId = null, string? displayName = null)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Database.Db.OpenAsync();
        await c.ExecuteAsync("""
            insert into iam.users (id, username, display_name, password_hash, is_system_admin, org_unit_id, status)
            values (@id, @username, @dn, @h, @admin, @orgUnitId, 'active')
            """, new { id, username, dn = displayName ?? username, h = PasswordHasher.Hash(password), admin, orgUnitId });
        if (admin)
            await c.ExecuteAsync("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)",
                new { root = WellKnown.SystemSecurable, id, lvl = BuiltinLevels.SystemAdmin.Id });
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        return id;
    }

    /// <summary>An HTTP client signed in as the user (session cookie).</summary>
    public async Task<HttpClient> Login(string username, string password = "Test-Pass-12345")
    {
        var handler = App.GetTestServer().CreateHandler();
        var cookies = new CookieHandler { InnerHandler = handler };
        var c = new HttpClient(cookies) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        var r = await c.PostAsJsonAsync("/api/auth/login", new { username, password });
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"login failed {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return c;
    }

    private sealed class CookieHandler : DelegatingHandler
    {
        private readonly System.Net.CookieContainer _jar = new();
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
/// The work a test server does on its own while the tests run, besides what they ask of it: at its first start the
/// sealer starts the keyed audit chain, and the scheduled jobs every server runs then — the weekly chain check, the
/// night's retention and backup once the time of day has passed theirs — audit what they did, as the system, whenever
/// they get to it, and alert people when they fail. A test that proves a call audits or notifies nothing counts every
/// other event or notification, whoever wrote it and for whatever (<see cref="AuditEventsButTheServersOwn"/>,
/// <see cref="NotificationKinds"/>), not only those of its own people.
/// </summary>
public static class ServerOwnWork
{
    /// <summary>The audit events of the server's own work (written as the system, no person's id).</summary>
    public static readonly string[] AuditActions = ["audit.keyed", "audit.verified", "retention.completed", "backup.completed", "backup.failed"];

    /// <summary>The notifications of the server's own work, each with its <c>notify.deliver</c> job: a scheduled backup
    /// that failed (on a machine whose pg_dump cannot dump the test database, once the test has made accounts) alerts
    /// those who manage backups, a chain check that found the chain broken alerts the auditors.</summary>
    public static readonly string[] NotificationKinds = ["backup.failed", "audit.chain_broken"];

    /// <summary>Every audit event but those of the server's own work (<see cref="AuditActions"/> written as the system).</summary>
    public static Task<long> AuditEventsButTheServersOwn(this Raval.Core.Data.Db db) =>
        db.Scalar<long>("select count(*) from core.audit_log where not (actor_id is null and action = any(@own))", new { own = AuditActions });
}

public static class HttpJson
{
    public static async Task<JsonNode> Json(this HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"{(int)r.StatusCode} {r.RequestMessage?.RequestUri}: {text}");
        return JsonNode.Parse(text)!;
    }

    public static async Task<JsonNode> GetJson(this HttpClient c, string url) => await (await c.GetAsync(url)).Json();
    public static async Task<JsonNode> PostJson(this HttpClient c, string url, object body) => await (await c.PostAsJsonAsync(url, body)).Json();
    public static async Task<JsonNode> PutJson(this HttpClient c, string url, object body) => await (await c.PutAsJsonAsync(url, body)).Json();
}
