using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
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
using Raval.Core.Data;
using Raval.Core.Security;
using Raval.Tests.Bpm;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// A transaction holds a pooled connection (and often row locks: numbering counters, the case being advanced). Code it
/// calls must not wait for a second connection from the same pool: once the other connections are held by
/// transactions waiting for the same lock, the holder never gets one and everything stalls until the pool timeout.
/// </summary>
public class DbNestingTests(TestDb db) : IClassFixture<TestDb>
{
    /// <summary>A pool of one connection with a short timeout: a nested connection cannot be had at all.</summary>
    private Db Tiny() => new(new NpgsqlConnectionStringBuilder(db.ConnectionString) { MaxPoolSize = 1, Timeout = 3 }.ConnectionString);

    [DbFact]
    public async Task StatementsInsideATransactionRunOnItsConnection()
    {
        await using var tiny = Tiny();
        var watch = Stopwatch.StartNew();
        var seen = await tiny.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("create temp table nest_probe (v int) on commit drop; insert into nest_probe values (42)"));
            // the helpers see the transaction's own (uncommitted, session-local) row: they run on its connection
            var scalar = await tiny.Scalar<int>("select v from nest_probe");
            var one = await tiny.One<int>("select v from nest_probe where v = @v", new { v = 42 });
            var many = (await tiny.Query<int>("select v from nest_probe")).Single();
            var row = (await tiny.Row("select v from nest_probe"))!["v"]!.GetValue<int>();
            await tiny.Exec("insert into nest_probe values (43)");
            var used = await tiny.Use(async conn => await conn.ExecuteScalarAsync<long>("select count(*) from nest_probe"));
            return (scalar, one, many, row, used);
        });
        Assert.Equal((42, 42, 42, 42, 2L), seen);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }

    [DbFact]
    public async Task ASecondConnectionInsideATransactionIsRefusedAtOnce()
    {
        await using var tiny = Tiny();
        var watch = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => tiny.Tx(async (_, _) =>
        {
            await using var second = await tiny.OpenAsync();
            return true;
        }));
        Assert.Contains("transaction", e.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
        // outside a transaction a connection is lent as usual, and the one the transaction held is back in the pool
        await using (var c = await tiny.OpenAsync()) Assert.Equal(1, await c.ExecuteScalarAsync<int>("select 1"));
    }

    [DbFact]
    public async Task WorkAfterCommitRunsOnlyForCommittedTransactions()
    {
        await using var tiny = Tiny();
        var log = new List<string>();
        tiny.AfterCommit(() => log.Add("outside"));
        await tiny.Tx(async (_, _) =>
        {
            tiny.AfterCommit(() => log.Add("committed"));
            Assert.DoesNotContain("committed", log);
            await Task.Yield();
        });
        await Assert.ThrowsAsync<ApplicationException>(() => tiny.Tx(async (_, _) =>
        {
            tiny.AfterCommit(() => log.Add("rolled back"));
            await Task.Yield();
            throw new ApplicationException("rollback");
        }));
        Assert.Equal(["outside", "committed"], log);
    }
}

/// <summary>The permission caches keep only what was committed: a read inside a transaction that rolls back is not kept.</summary>
public class AccessCacheTransactionTests(TestApp app) : IClassFixture<TestApp>
{
    [DbFact]
    public async Task AccessReadsInsideATransactionAreCachedOnlyAfterItCommits()
    {
        var db = app.Services.GetRequiredService<Db>();
        var access = app.Services.GetRequiredService<AccessService>();
        var admin = await app.Login((await CreateAdmin()).Name);
        var ws = await FormsKit.Workspace(admin, "cachews");
        var sid = await app.Database.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
        access.InvalidateSecurables();
        await Assert.ThrowsAsync<ApplicationException>(() => db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("update iam.securables set title = 'نام موقت' where id = @sid", new { sid }));
            // inside the transaction the change is visible (same connection) …
            Assert.Equal("نام موقت", (await access.Securable(sid))!.Title);
            throw new ApplicationException("rollback");
        }));
        // … and after the rollback the cache does not hold it
        Assert.NotEqual("نام موقت", (await access.Securable(sid))!.Title);
    }

    private async Task<(Guid Id, string Name)> CreateAdmin()
    {
        var name = "cache_admin_" + Guid.NewGuid().ToString("N")[..6];
        return (await app.CreateUser(name, admin: true), name);
    }
}

/// <summary>The whole server with the real forms module on a database pool of four connections.</summary>
public sealed class SmallPoolApp : IAsyncLifetime
{
    public TestDb Database { get; } = new();
    public WebApplication App { get; private set; } = null!;
    public IServiceProvider Services => App.Services;
    public RavalOptions Options { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-pool-" + Database.Name);
        Directory.CreateDirectory(dataDir);
        Options = new RavalOptions
        {
            DataDir = dataDir,
            ConfigFile = Path.Combine(dataDir, "raval.json"),
            Db = { Host = cs.Host!, Port = cs.Port, Database = cs.Database!, Username = cs.Username!, Password = cs.Password, MaxPoolSize = 4 },
            Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
            Server = { HttpPort = 0, HttpsPort = 0 },
            Ai = { Runtime = "off" },
        };
        App = ServerHost.Build([], Options, s =>
        {
            s.RemoveAll<IAiGateway>();
            s.AddSingleton<IAiGateway>(new FakeAiGateway());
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

    public async Task<HttpClient> Admin()
    {
        var id = Guid.CreateVersion7();
        var name = "pool_admin_" + id.ToString("N")[^6..];
        await using (var c = await Database.Db.OpenAsync())
        {
            await c.ExecuteAsync("""
                insert into iam.users (id, username, display_name, password_hash, is_system_admin, status) values (@id, @name, @name, @h, true, 'active')
                """, new { id, name, h = PasswordHasher.Hash("Test-Pass-12345") });
            await c.ExecuteAsync("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)",
                new { root = WellKnown.SystemSecurable, id, lvl = BuiltinLevels.SystemAdmin.Id });
        }
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        var client = new HttpClient(App.GetTestServer().CreateHandler()) { BaseAddress = new Uri("http://localhost") };
        client.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        var r = await client.PostAsJsonAsync("/api/auth/login", new { username = name, password = "Test-Pass-12345" });
        r.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", r.Headers.GetValues("Set-Cookie").Select(s => s.Split(';')[0])));
        return client;
    }
}

/// <summary>
/// Document search runs its legs in a transaction it opens by hand; nothing it asks while holding that connection may
/// wait for a second one (the load test's burst: twenty searches at once found the vector settings not yet cached,
/// each held its connection and waited for another, and all of them failed after the 15-second pool timeout).
/// </summary>
public class PoolSearchTests(SmallPoolApp app) : IClassFixture<SmallPoolApp>
{
    [DbFact]
    public async Task ConcurrentDocumentSearchesDoNotExhaustTheConnectionPool()
    {
        var admin = await app.Admin();
        var ws = await Raval.Tests.Documents.DocsApi.Workspace(admin, "poolsearch");
        // its AI on: only such a library is embedded and searched semantically
        var lib = await Raval.Tests.Documents.DocsApi.Library(admin, ws, "regs", new { aiEnabled = true });
        foreach (var (name, text) in new[]
        {
            ("loan.md", "شرایط وام مسکن: سقف وام مسکن برای خرید آپارتمان و ضمانت‌نامهٔ بانکی و نرخ سود تسهیلات."),
            ("deposit.md", "سپرده کوتاه مدت عادی: سود روزشمار و شرایط افتتاح حساب سپرده برای اشخاص حقیقی."),
            ("hours.md", "ساعت کاری شعبه‌ها از شنبه تا چهارشنبه است و پنجشنبه‌ها شعبه‌های کشیک باز هستند."),
        })
            await Raval.Tests.Documents.DocsApi.UploadId(admin, lib, name, text);
        for (var i = 0; i < 600; i++)
        {
            if (await app.Database.Db.Scalar<long>("select count(*) from core.jobs where kind like 'docs.%' and status in ('queued','running') and priority >= 0") == 0) break;
            await Task.Delay(100);
        }
        var watch = Stopwatch.StartNew();
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            admin.GetAsync($"/api/rag/search?q={Uri.EscapeDataString(i % 2 == 0 ? "شرایط وام مسکن" : "سود سپرده کوتاه مدت")}")));
        watch.Stop();
        var failed = new List<string>();
        foreach (var r in answers)
            if (!r.IsSuccessStatusCode) failed.Add($"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        Assert.True(failed.Count == 0, string.Join("\n", failed));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"searches took {watch.Elapsed}");
        // the semantic leg ran (it is the one that needed the vector settings)
        Assert.Contains(answers, r => JsonNode.Parse(r.Content.ReadAsStringAsync().Result)!["vector"]!.GetValue<bool>());
    }
}

/// <summary>
/// The sign-in burst of the load test: case starts of a process whose start form and approval task use the same
/// numbered form, next to new records of that form, on a pool of four connections. Each start holds the form's
/// numbering counter row from its save to its commit; nothing it does in between may wait for another connection.
/// </summary>
public class PoolBurstTests(SmallPoolApp app) : IClassFixture<SmallPoolApp>
{
    private const string Schema = """
        {"components":[
          {"type":"text","key":"customer","label":"مشتری","required":true},
          {"type":"number","key":"amount","label":"مبلغ"}
        ]}
        """;

    [DbFact]
    public async Task CaseStartsAndRecordsOfOneNumberedFormDoNotExhaustTheConnectionPool()
    {
        var admin = await app.Admin();
        var ws = await FormsKit.Workspace(admin, "poolws");
        var formKey = "poolloan_" + Guid.NewGuid().ToString("N")[..6];
        var formId = await FormsKit.Form(admin, ws, formKey, Schema);
        var adminId = await app.Database.Db.Scalar<Guid>("select id from iam.users where username like 'pool_admin_%' order by created_at desc limit 1");
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key = "poolproc_" + Guid.NewGuid().ToString("N")[..6], name = "تأیید وام" }))["id"]!.GetValue<Guid>();
        await admin.PostJson($"/api/processes/{processId}/publish", new
        {
            xml = B.Doc($$"""
                {{B.Start("start", new { form = new { key = formKey } })}}
                {{B.User("review", new { assignment = B.ToUser(adminId), form = new { key = formKey }, approval = false }, "بررسی")}}
                {{B.End()}}{{B.Flows("start", "review", "end")}}
                """),
        });

        var watch = Stopwatch.StartNew();
        var starts = Enumerable.Range(0, 20).Select(i =>
            admin.PostAsJsonAsync($"/api/processes/{processId}/start", new { data = new { customer = "مشتری " + i, amount = 1000 + i } }));
        var records = Enumerable.Range(0, 20).Select(i =>
            admin.PostAsJsonAsync($"/api/forms/{formId}/records", new { data = new { customer = "ثبت " + i, amount = i } }));
        var answers = await Task.WhenAll(starts.Concat(records));
        watch.Stop();
        var failed = new List<string>();
        foreach (var r in answers)
            if (!r.IsSuccessStatusCode) failed.Add($"{(int)r.StatusCode} {r.RequestMessage?.RequestUri?.AbsolutePath}: {await r.Content.ReadAsStringAsync()}");
        Assert.True(failed.Count == 0, string.Join("\n", failed));
        // far below Npgsql's 15-second pool timeout: nobody waited for a connection a lock holder could not get
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"burst took {watch.Elapsed}");
        Assert.Equal(40, await app.Database.Db.Scalar<long>("select count(distinct number) from forms.records where form_id = @formId", new { formId }));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/auth/me")).StatusCode);
    }
}
