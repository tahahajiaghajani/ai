using System.Net;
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
using Raval.Core.Jobs;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Seed;
using Raval.Core.Settings;
using Raval.Modules.Automation;
using Raval.Modules.Automation.Services;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Automation;

/// <summary>
/// The whole server on a fresh database (like <see cref="TestApp"/>) for automation tests: the engine lane is paused
/// in the real worker so the tests read the outbox and run rules themselves, deterministically
/// (<see cref="Automate"/>), and webhooks go to an in-memory receiver.
/// </summary>
public sealed class AutomationTestApp : IAsyncLifetime
{
    public TestDb Database { get; } = new();
    public WebApplication App { get; private set; } = null!;
    public FakeAiGateway Ai { get; } = new();
    public WebhookReceiver Webhooks { get; } = new();
    public IServiceProvider Services => App.Services;
    public RavalOptions Options { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-atest-" + Database.Name);
        Directory.CreateDirectory(dataDir);
        Options = new RavalOptions
        {
            DataDir = dataDir,
            ConfigFile = Path.Combine(dataDir, "raval.json"),
            Db = { Host = cs.Host!, Port = cs.Port, Database = cs.Database!, Username = cs.Username!, Password = cs.Password },
            Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
            Server = { HttpPort = 0, HttpsPort = 0 },
            Ai = { Runtime = "off" },
        };
        App = ServerHost.Build([], Options, s =>
        {
            s.RemoveAll<IAiGateway>();
            s.AddSingleton<IAiGateway>(Ai);
            s.AddHttpClient(AutomationModule.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new WebhookHandler(Webhooks));
        }, b => b.WebHost.UseTestServer());
        await App.StartAsync();
        var settings = Services.GetRequiredService<SettingsService>();
        var q = await settings.Get<QueueSettings>();
        q.PausedLanes = ["engine"];
        await settings.Set(q, null);
    }

    public async Task DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        await Database.DisposeAsync();
        try { Directory.Delete(Options.DataDir, true); } catch { }
    }

    // ------------------------------------------------------------------------------------------ people
    public async Task<Guid> CreateUser(string username, bool admin = false, Guid? orgUnitId = null, Guid? managerId = null, string? displayName = null)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Database.Db.OpenAsync();
        await c.ExecuteAsync("""
            insert into iam.users (id, username, display_name, password_hash, is_system_admin, org_unit_id, manager_id, status)
            values (@id, @username, @dn, @h, @admin, @orgUnitId, @managerId, 'active')
            """, new { id, username, dn = displayName ?? username, h = PasswordHasher.Hash("Test-Pass-12345"), admin, orgUnitId, managerId });
        if (admin)
            await c.ExecuteAsync("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)",
                new { root = WellKnown.SystemSecurable, id, lvl = BuiltinLevels.SystemAdmin.Id });
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        return id;
    }

    public async Task<Guid> CreateUnit(string name, Guid? manager = null)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Database.Db.OpenAsync();
        var parentPath = await c.ExecuteScalarAsync<Guid[]>("select path from iam.org_units where id = @p", new { p = Seeder.RootOrgUnit }) ?? [];
        await c.ExecuteAsync("insert into iam.org_units (id, parent_id, name, kind, manager_id, path) values (@id, @parent, @name, 'branch', @manager, @path)",
            new { id, parent = Seeder.RootOrgUnit, name, manager, path = parentPath.Append(id).ToArray() });
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        return id;
    }

    public async Task<Guid> CreateGroup(string name, params Guid[] members)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Database.Db.OpenAsync();
        await c.ExecuteAsync("insert into iam.groups (id, name) values (@id, @name)", new { id, name });
        foreach (var m in members) await c.ExecuteAsync("insert into iam.group_members (group_id, user_id) values (@id, @m)", new { id, m });
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        return id;
    }

    /// <summary>Grants a permission level on a securable (setup only, bypassing the API); breaks inheritance with a copy first.</summary>
    public async Task<Guid> Grant(Guid securableId, Guid userId, Guid levelId, string? rowFilter = null)
    {
        await using var c = await Database.Db.OpenAsync();
        var s = await c.QueryFirstAsync<(bool Inherits, Guid AclId)>("select inherits, acl_id from iam.securables where id = @securableId", new { securableId });
        if (s.Inherits)
        {
            await c.ExecuteAsync("""
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, scope_unit_id, include_descendants, permission_level_id, effect, condition, row_filter)
                select gen_random_uuid(), @securableId, principal_type, principal_id, scope_unit_id, include_descendants, permission_level_id, effect, condition, row_filter
                from iam.role_assignments where securable_id = @acl
                """, new { securableId, acl = s.AclId });
            await c.ExecuteAsync("""
                with recursive sub(id) as (select @securableId::uuid union all select x.id from iam.securables x join sub on x.parent_id = sub.id where x.inherits)
                update iam.securables set acl_id = @securableId where id in (select id from sub)
                """, new { securableId });
            await c.ExecuteAsync("update iam.securables set inherits = false where id = @securableId", new { securableId });
        }
        var id = Guid.CreateVersion7();
        await c.ExecuteAsync("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, row_filter)
            values (@id, @securableId, 'user', @userId, @levelId, @rf::jsonb)
            """, new { id, securableId, userId, levelId, rf = rowFilter });
        Services.GetRequiredService<AccessService>().InvalidateSecurables();
        return id;
    }

    public async Task Revoke(Guid assignmentId)
    {
        await Database.Db.Exec("delete from iam.role_assignments where id = @assignmentId", new { assignmentId });
        Services.GetRequiredService<AccessService>().InvalidateSecurables();
    }

    private int _clients;

    public async Task<HttpClient> Login(string username)
    {
        var n = Interlocked.Increment(ref _clients);
        var ip = new IPAddress([10, 88, (byte)(n / 250 % 250), (byte)(n % 250 + 1)]);
        var handler = App.GetTestServer().CreateHandler(ctx => ctx.Connection.RemoteIpAddress = ip);
        var cookies = new CookieHandler { InnerHandler = handler };
        var c = new HttpClient(cookies) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        var r = await c.PostAsJsonAsync("/api/auth/login", new { username, password = "Test-Pass-12345" });
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"login failed {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return c;
    }

    private sealed class CookieHandler : DelegatingHandler
    {
        private readonly CookieContainer _jar = new();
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

    // ------------------------------------------------------------------------------------------ settings
    public async Task AllowHosts(params string[] hosts)
    {
        var settings = Services.GetRequiredService<SettingsService>();
        var p = await settings.Get<ProcessSettings>();
        p.ConnectorAllowedHosts = [.. hosts];
        await settings.Set(p, null);
    }

    public async Task Automation(Action<AutomationSettings> change)
    {
        var settings = Services.GetRequiredService<SettingsService>();
        var s = await settings.Get<AutomationSettings>();
        change(s);
        await settings.Set(s, null);
    }

    // ------------------------------------------------------------------------------------------ the engine, by hand
    public async Task<T> WithScope<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public Task<DispatchResult> Dispatch() => WithScope(sp => sp.GetRequiredService<Dispatcher>().Run(default));

    public Task<int> Schedule() => WithScope(sp => sp.GetRequiredService<Scheduler>().RunDue(default));

    private sealed class Claimed
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = "";
        public JsonObject? Payload { get; set; }
        public int Attempts { get; set; }
        public int MaxAttempts { get; set; }
        public Guid? OwnerId { get; set; }
    }

    /// <summary>Runs the queued automation.run jobs (as the worker would) and returns how many ran.</summary>
    public async Task<int> RunJobs(int max = 500)
    {
        var registry = Services.GetRequiredService<JobRegistry>();
        var n = 0;
        for (; n < max; n++)
        {
            var job = await Database.Db.One<Claimed>("""
                update core.jobs set status = 'running', attempts = attempts + 1, started_at = coalesce(started_at, now()), locked_by = 'test', locked_until = now() + interval '5 minutes'
                where id = (select id from core.jobs where kind = 'automation.run' and status = 'queued' and run_at <= now() order by run_at, id limit 1 for update skip locked)
                returning id, kind, payload, attempts, max_attempts, owner_id
                """);
            if (job is null) break;
            if (!registry.TryGet(job.Kind, out var h)) throw new InvalidOperationException("no handler " + job.Kind);
            await using var scope = Services.CreateAsyncScope();
            var handler = (IJobHandler)scope.ServiceProvider.GetRequiredService(h.Type);
            var outcome = await handler.Handle(new JobContext
            {
                Id = job.Id, Kind = job.Kind, Lane = Lanes.Engine, Payload = job.Payload ?? [], Attempt = job.Attempts, MaxAttempts = job.MaxAttempts,
                OwnerId = job.OwnerId, Services = scope.ServiceProvider,
            }, default);
            var status = outcome.Kind switch { JobOutcomeKind.Done => "done", JobOutcomeKind.Fail => "failed", _ => "queued" };
            await Database.Db.Exec("update core.jobs set status = @status, last_error = @error, locked_by = null, finished_at = case when @status <> 'queued' then now() end where id = @id",
                new { id = job.Id, status, error = outcome.Error });
            if (outcome.Kind is JobOutcomeKind.Fail or JobOutcomeKind.Retry) throw new InvalidOperationException($"automation.run {outcome.Kind}: {outcome.Error}");
        }
        return n;
    }

    /// <summary>Reads the outbox and runs what it queued, again and again until nothing new happens (chains included)
    /// and the cursor has passed every visible history row (a rolled-back transaction's gap is passed a moment later).</summary>
    public async Task<int> Automate(int rounds = 40)
    {
        var total = 0;
        for (var i = 0; i < rounds; i++)
        {
            var queued = 0;
            DispatchResult d;
            do { d = await Dispatch(); queued += d.Runs; } while (d.More);
            var ran = await RunJobs();
            total += ran;
            if (queued > 0 || ran > 0) continue;
            if (await Database.Db.Scalar<bool>("select (select history_id from auto.cursor) >= coalesce((select max(id) from forms.record_history), 0)")) break;
            await Task.Delay(50);
        }
        return total;
    }

    // ------------------------------------------------------------------------------------------ reading back
    public sealed class RunView
    {
        public Guid Id { get; set; }
        public Guid RuleId { get; set; }
        public Guid RecordId { get; set; }
        public string EventKey { get; set; } = "";
        public string Trigger { get; set; } = "";
        public string Status { get; set; } = "";
        public string? SkipCode { get; set; }
        public string? Error { get; set; }
        public int Depth { get; set; }
        public JsonArray Actions { get; set; } = [];
    }

    public async Task<List<RunView>> Runs(Guid ruleId) =>
        (await Database.Db.Query<RunView>("select id, rule_id, record_id, event_key, trigger, status, skip_code, error, depth, actions from auto.runs where rule_id = @ruleId order by created_at, id",
            new { ruleId })).ToList();

    public async Task<JsonObject> Record(Guid recordId) =>
        (await Database.Db.One<JsonObject>("select data from forms.records where id = @recordId", new { recordId }))!;

    public async Task<(int Version, string Status, Guid? Owner)> RecordMeta(Guid recordId) =>
        await Database.Db.One<(int, string, Guid?)>("select version, status, owner_id from forms.records where id = @recordId", new { recordId });

    /// <summary>Automation notifications of a person about records of one form.</summary>
    public async Task<List<(string Title, string? Body, string? Link)>> Notifications(Guid userId, Guid formId) =>
        (await Database.Db.Query<(string, string?, string?)>("""
            select title, body, link from core.notifications where user_id = @userId and kind = 'automation' and link like @prefix order by created_at
            """, new { userId, prefix = $"/forms/{formId}/%" })).ToList();

    public async Task<long> Count(string sql, object? args = null) => await Database.Db.Scalar<long>(sql, args);
}

/// <summary>An in-memory webhook receiver: records every request; answers with <see cref="Status"/>.</summary>
public sealed class WebhookReceiver
{
    public sealed record Request(string Url, string Body, Dictionary<string, string> Headers);
    public List<Request> Requests { get; } = [];
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    /// <summary>When set, requests fail with it (a transport error: DNS, refused, TLS, proxy …) instead of an answer.</summary>
    public HttpRequestException? Fail { get; set; }
    public void Clear() { lock (Requests) Requests.Clear(); }
}

public sealed class WebhookHandler(WebhookReceiver receiver) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        lock (receiver.Requests) receiver.Requests.Add(new WebhookReceiver.Request(request.RequestUri!.ToString(), body, headers));
        if (receiver.Fail is { } fail) throw new HttpRequestException(fail.HttpRequestError, fail.Message);
        return new HttpResponseMessage(receiver.Status) { Content = new StringContent("{\"ok\":true}") };
    }
}

/// <summary>Builders of rule JSON for the tests.</summary>
public static class Rules
{
    public static async Task<Guid> Create(HttpClient c, object rule) =>
        Guid.Parse((await c.PostJson("/api/automation/rules", rule))["id"]!.GetValue<string>());

    public static async Task<HttpResponseMessage> TryCreate(HttpClient c, object rule) => await c.PostAsJsonAsync("/api/automation/rules", rule);

    public static JsonNode J(string json) => JsonNode.Parse(json)!;

    public static async Task<string> Text(this HttpResponseMessage r) => await r.Content.ReadAsStringAsync();
}
