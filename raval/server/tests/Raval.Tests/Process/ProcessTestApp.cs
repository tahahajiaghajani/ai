using System.Net;
using System.Net.Http.Json;
using System.Text;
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
using Raval.Core.Auth;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Seed;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Connectors;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// The whole server on a fresh database (like <see cref="TestApp"/>) plus what process tests need: a fake forms
/// module, a fake HTTP endpoint for connectors, the engine lane paused in the real worker and a job runner on a
/// simulated clock (advance time, run the due engine jobs).
/// </summary>
public sealed class ProcessTestApp : IAsyncLifetime
{
    public TestDb Database { get; } = new();
    public WebApplication App { get; private set; } = null!;
    public FakeAiGateway Ai { get; } = new();
    public FakeFormRecords Forms { get; } = new();
    public FakeHttp Http { get; } = new();
    public IServiceProvider Services => App.Services;
    public RavalOptions Options { get; private set; } = null!;
    public ProcessClock Clock => Services.GetRequiredService<ProcessClock>();
    /// <summary>Live pushes sent to people (the real SignalR hub, recorded).</summary>
    public RecordingHubLifetimeManager Live => Services.GetRequiredService<RecordingHubLifetimeManager>();

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var dataDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "raval-ptest-" + Database.Name);
        Directory.CreateDirectory(dataDir);
        Options = new RavalOptions
        {
            DataDir = dataDir,
            ConfigFile = System.IO.Path.Combine(dataDir, "raval.json"),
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
            s.RemoveAll<IFormRecords>();
            s.AddSingleton<IFormRecords>(Forms);
            s.AddHttpClient(ExternalConnectors.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new FakeHttpHandler(Http));
            s.AddSingleton<RecordingHubLifetimeManager>();
            s.AddSingleton<Microsoft.AspNetCore.SignalR.HubLifetimeManager<Raval.Core.Realtime.LiveHub>>(sp => sp.GetRequiredService<RecordingHubLifetimeManager>());
        }, b => b.WebHost.UseTestServer());
        await App.StartAsync();
        // only this fixture runs engine jobs (deterministic timers)
        var settings = Services.GetRequiredService<SettingsService>();
        var q = await settings.Get<QueueSettings>();
        q.PausedLanes = ["engine", "ai"]; // process AI tasks run in the AI lane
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
            insert into iam.users (id, username, display_name, password_hash, is_system_admin, org_unit_id, manager_id, status, email)
            values (@id, @username, @dn, @h, @admin, @orgUnitId, @managerId, 'active', @email)
            """, new { id, username, dn = displayName ?? username, h = PasswordHasher.Hash("Test-Pass-12345"), admin, orgUnitId, managerId, email = username + "@bank.test" });
        if (admin)
            await c.ExecuteAsync("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)",
                new { root = WellKnown.SystemSecurable, id, lvl = BuiltinLevels.SystemAdmin.Id });
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        return id;
    }

    public async Task<Guid> CreateUnit(string name, Guid? parent = null, string kind = "department", Guid? manager = null)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Database.Db.OpenAsync();
        var parentPath = parent is { } p ? await c.ExecuteScalarAsync<Guid[]>("select path from iam.org_units where id = @p", new { p }) : [Seeder.RootOrgUnit];
        var parentId = parent ?? Seeder.RootOrgUnit;
        await c.ExecuteAsync("""
            insert into iam.org_units (id, parent_id, name, kind, manager_id, path) values (@id, @parentId, @name, @kind, @manager, @path)
            """, new { id, parentId, name, kind, manager, path = parentPath!.Append(id).ToArray() });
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

    public async Task<Guid> CreateRole(string code, string name)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Database.Db.OpenAsync();
        await c.ExecuteAsync("insert into iam.roles (id, code, name) values (@id, @code, @name)", new { id, code, name });
        return id;
    }

    public async Task GiveRole(Guid user, Guid role, Guid? unit)
    {
        await using var c = await Database.Db.OpenAsync();
        await c.ExecuteAsync("insert into iam.user_roles (id, user_id, role_id, org_unit_id) values (gen_random_uuid(), @user, @role, @unit)", new { user, role, unit });
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
    }

    public async Task Delegate(Guid from, Guid to, object? scope = null)
    {
        await using var c = await Database.Db.OpenAsync();
        await c.ExecuteAsync("""
            insert into iam.delegations (id, from_user, to_user, scope, valid_from, valid_to) values (gen_random_uuid(), @from, @to, @scope::jsonb, now() - interval '1 hour', now() + interval '10 days')
            """, new { from, to, scope = JsonSerializer.Serialize(scope ?? new { all = true }) });
    }

    /// <summary>Grants a permission level on a securable (bypassing the API, for test setup).</summary>
    public async Task Grant(Guid securableId, string principalType, Guid? principalId, Guid levelId, JsonNode? rowFilter = null)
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
            await c.ExecuteAsync("update iam.securables set inherits = false, acl_id = @securableId where id = @securableId", new { securableId });
        }
        await c.ExecuteAsync("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, row_filter)
            values (gen_random_uuid(), @securableId, @principalType, @principalId, @levelId, @rf::jsonb)
            """, new { securableId, principalType, principalId, levelId, rf = rowFilter?.ToJsonString() });
        Services.GetRequiredService<AccessService>().InvalidateSecurables();
    }

    public static UserContext Ctx(Guid userId, string? name = null) => UserContext.For(new SessionUser(userId, name ?? "u", name ?? "u", null, false, true, false, "test"));

    private int _clients;

    public async Task<HttpClient> Login(string username)
    {
        // every signed-in person gets their own address: the login rate limit is per IP (20 a minute), people are not one machine
        var n = Interlocked.Increment(ref _clients);
        var ip = new IPAddress([10, 77, (byte)(n / 250 % 250), (byte)(n % 250 + 1)]);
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

    // ------------------------------------------------------------------------------------------ engine helpers
    public async Task<T> WithScope<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public Task<T> Engine<T>(Func<ProcessEngine, Task<T>> work) => WithScope(sp => work(sp.GetRequiredService<ProcessEngine>()));

    public async Task Engine(Func<ProcessEngine, Task> work) => await WithScope(async sp => { await work(sp.GetRequiredService<ProcessEngine>()); return true; });

    /// <summary>Creates a process in the default workspace and publishes the XML (as a system administrator).</summary>
    public async Task<ProcessRow> Deploy(string xml, string? key = null, Guid? designer = null, object? settings = null)
    {
        key ??= "p" + Guid.NewGuid().ToString("N")[..10];
        designer ??= await AdminId();
        var who = Ctx(designer.Value, "designer");
        return await WithScope(async sp =>
        {
            var defs = sp.GetRequiredService<ProcessDefinitions>();
            var id = await defs.Create(who, new ProcessInput(Seeder.DefaultWorkspaceId, key, "فرایند " + key, null, null, null,
                settings is null ? null : JsonSerializer.SerializeToNode(settings, Raval.Modules.Bpm.Model.ProcessModel.JsonOptions) as JsonObject), default);
            await defs.Publish(who, id, new PublishInput(xml, "test"), default);
            return await defs.Get(id, default);
        });
    }

    private Guid? _admin;
    public async Task<Guid> AdminId() => _admin ??= await CreateUser("designer_" + Guid.NewGuid().ToString("N")[..6], admin: true);

    /// <summary>Creates a named connection of service tasks (as a system administrator) and returns its id.</summary>
    public async Task<Guid> CreateConnection(ConnectionInput input)
    {
        var who = Ctx(await AdminId(), "designer");
        return await WithScope(sp => sp.GetRequiredService<ConnectionStore>().Create(who, input, default));
    }

    public async Task<StartResult> Start(ProcessRow p, Guid starter, object? data = null, string? businessKey = null) =>
        await Engine(e => e.Start(Ctx(starter), p, new StartInput(data is null ? [] : JsonSerializer.SerializeToNode(data, Raval.Modules.Bpm.Model.ProcessModel.JsonOptions) as JsonObject, businessKey), default));

    public Task<CompleteResult> Complete(Guid user, Guid taskId, string? outcome = null, object? data = null, string? comment = null) =>
        Engine(e => e.Complete(Ctx(user), taskId, new CompleteInput(outcome, data is null ? null : JsonSerializer.SerializeToNode(data, Raval.Modules.Bpm.Model.ProcessModel.JsonOptions) as JsonObject, comment), default));

    public async Task<List<TaskRow>> OpenTasks(Guid instanceId) =>
        (await Database.Db.Query<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where instance_id in (select id from bpm.instances where root_instance_id = (select root_instance_id from bpm.instances where id = @instanceId)) and status in ('open', 'waiting') order by created_at, id",
            new { instanceId })).ToList();

    public async Task<TaskRow> OneTask(Guid instanceId, string? nodeId = null)
    {
        var tasks = (await OpenTasks(instanceId)).Where(t => nodeId is null || t.NodeId == nodeId).ToList();
        Assert.True(tasks.Count == 1, $"expected one open task{(nodeId is null ? "" : " at " + nodeId)}, found {tasks.Count}: {string.Join(", ", tasks.Select(t => t.NodeId))}");
        return tasks[0];
    }

    public async Task<InstanceRow> Instance(Guid id) =>
        (await Database.Db.One<InstanceRow>($"select {InstanceRow.Columns} from bpm.instances where id = @id", new { id }))!;

    public async Task<List<string>> Trail(Guid instanceId) =>
        (await Database.Db.Query<string>("select node_id from bpm.activity_log where instance_id = @instanceId order by id", new { instanceId })).ToList();

    public async Task<List<(string Node, string Error)>> Incidents(Guid instanceId) =>
        (await Database.Db.Query<(string, string)>("select node_id, error from bpm.incidents where instance_id = @instanceId and resolved_at is null", new { instanceId })).ToList();

    // ------------------------------------------------------------------------------------------ jobs on a simulated clock
    private sealed class Claimed
    {
        public Guid Id { get; set; }
        public string Lane { get; set; } = "";
        public string Kind { get; set; } = "";
        public JsonObject? Payload { get; set; }
        public int Attempts { get; set; }
        public int MaxAttempts { get; set; }
        public Guid? OwnerId { get; set; }
    }

    /// <summary>Freezes the engine clock at a Tehran local time (SLA arithmetic exact to the second, whatever the machine load).</summary>
    public void FreezeAt(DateTime tehranLocal) => Clock.Frozen = Raval.Core.Persian.Jalali.FromTehran(tehranLocal);

    /// <summary>Moves the engine clock forward and runs every engine job (and process AI task, AI lane) that is due by then (jobs they queue too).</summary>
    public async Task<int> RunJobs(TimeSpan? advance = null, int max = 500)
    {
        if (advance is { } a) Clock.Advance(a);
        var until = Clock.UtcNow;
        var registry = Services.GetRequiredService<JobRegistry>();
        var n = 0;
        for (; n < max; n++)
        {
            var job = await Database.Db.One<Claimed>("""
                update core.jobs set status = 'running', attempts = attempts + 1, started_at = coalesce(started_at, now()), locked_by = 'test', locked_until = now() + interval '5 minutes'
                where id = (select id from core.jobs where lane in ('engine', 'ai') and status = 'queued' and run_at <= @until order by run_at, id limit 1 for update skip locked)
                returning id, lane, kind, payload, attempts, max_attempts, owner_id
                """, new { until });
            if (job is null) break;
            JobOutcome outcome;
            if (!registry.TryGet(job.Kind, out var h)) outcome = JobOutcome.Fail("no handler " + job.Kind);
            else
            {
                await using var scope = Services.CreateAsyncScope();
                var handler = (IJobHandler)scope.ServiceProvider.GetRequiredService(h.Type);
                try
                {
                    outcome = await handler.Handle(new JobContext
                    {
                        Id = job.Id, Kind = job.Kind, Lane = job.Lane, Payload = job.Payload ?? [], Attempt = job.Attempts, MaxAttempts = job.MaxAttempts,
                        OwnerId = job.OwnerId, Services = scope.ServiceProvider,
                    }, default);
                }
                catch (Exception e) { outcome = JobOutcome.Retry(e.ToString()); }
            }
            var delay = outcome.Delay ?? TimeSpan.FromSeconds(10);
            var status = outcome.Kind switch
            {
                JobOutcomeKind.Done => "done",
                JobOutcomeKind.Fail => "failed",
                JobOutcomeKind.Retry when job.Attempts >= job.MaxAttempts => "dead",
                _ => "queued",
            };
            // as the real worker: a finished step (Continue) starts the attempts again, "not now" (Defer) gives back its own
            await Database.Db.Exec("""
                update core.jobs set status = @status, last_error = @error, locked_by = null, locked_until = null,
                  run_at = case when @status = 'queued' then @next else run_at end, finished_at = case when @status <> 'queued' then now() end,
                  attempts = case when @cont and @giveBack then greatest(attempts - 1, 0) when @cont then 0 else attempts end
                where id = @id
                """, new { id = job.Id, status, error = outcome.Error, next = until + delay, cont = outcome.Kind == JobOutcomeKind.Continue, giveBack = outcome.GivesBackAttempt });
            if (status is "failed" or "dead" && outcome.Error is { } err && !job.Kind.StartsWith("bpm.message"))
                throw new InvalidOperationException($"job {job.Kind} {status}: {err}");
        }
        return n;
    }

    /// <summary>
    /// Runs one job by its handler as a worker does, whatever is due before it: <paramref name="claim"/> takes it (running)
    /// first — without, it runs as already taken —, <paramref name="finish"/> marks it done after — without, it stays
    /// running, as a job does between its transaction's commit and its worker marking it done.
    /// </summary>
    public async Task RunJob(Guid id, bool claim = true, bool finish = true)
    {
        if (claim) await Claim(id);
        var job = await Database.Db.One<Claimed>("select id, lane, kind, payload, attempts, max_attempts, owner_id from core.jobs where id = @id", new { id })
            ?? throw new InvalidOperationException($"no job {id}");
        var registry = Services.GetRequiredService<JobRegistry>();
        if (!registry.TryGet(job.Kind, out var h)) throw new InvalidOperationException("no handler " + job.Kind);
        await using (var scope = Services.CreateAsyncScope())
        {
            var outcome = await ((IJobHandler)scope.ServiceProvider.GetRequiredService(h.Type)).Handle(new JobContext
            {
                Id = job.Id, Kind = job.Kind, Lane = job.Lane, Payload = job.Payload ?? [], Attempt = job.Attempts, MaxAttempts = job.MaxAttempts,
                OwnerId = job.OwnerId, Services = scope.ServiceProvider,
            }, default);
            if (outcome.Kind != JobOutcomeKind.Done) throw new InvalidOperationException($"job {job.Kind}: {outcome.Kind} {outcome.Error}");
        }
        if (finish)
            await Database.Db.Exec("update core.jobs set status = 'done', finished_at = now(), locked_by = null, locked_until = null where id = @id and status = 'running'", new { id });
    }

    /// <summary>Takes a queued job as a worker does (running), without running it.</summary>
    public Task Claim(Guid id) => Database.Db.Exec("""
        update core.jobs set status = 'running', attempts = attempts + 1, started_at = coalesce(started_at, now()), locked_by = 'test', locked_until = now() + interval '5 minutes'
        where id = @id and status = 'queued'
        """, new { id });

    public Task<long> QueuedEngineJobs(string kind) =>
        Database.Db.Scalar<long>("select count(*) from core.jobs where lane = 'engine' and kind = @kind and status = 'queued'", new { kind });
}

[CollectionDefinition("process-pure")]
public sealed class PureCollection;

/// <summary>An in-memory forms module for tests: forms by key, records, field-state validation like the real one.</summary>
public sealed class FakeFormRecords : IFormRecords
{
    private readonly Dictionary<string, FormDefinition> _forms = [];
    private readonly Dictionary<Guid, JsonObject> _records = [];
    public List<(Guid FormId, Guid? RecordId, JsonObject Data, IReadOnlyDictionary<string, string>? States)> Saves { get; } = [];
    private int _number;

    public FormDefinition AddForm(string key, params (string Key, string Label, string Type, bool Required, bool Sensitive)[] fields) =>
        AddFormIn(Seeder.DefaultWorkspaceId, Seeder.DefaultWorkspaceSecurable, key, fields);

    /// <summary>A form whose permissions come from another securable (a restricted workspace).</summary>
    public FormDefinition AddFormIn(Guid workspaceId, Guid securableId, string key, params (string Key, string Label, string Type, bool Required, bool Sensitive)[] fields)
    {
        var schema = new JsonObject
        {
            ["components"] = new JsonArray(fields.Select(f => (JsonNode?)new JsonObject
            {
                ["type"] = f.Type, ["key"] = f.Key, ["label"] = f.Label, ["required"] = f.Required, ["sensitive"] = f.Sensitive,
            }).ToArray()),
        };
        var def = new FormDefinition(Guid.CreateVersion7(), key, "فرم " + key, 1, schema, workspaceId, securableId, "form");
        lock (_forms) _forms[key] = def;
        return def;
    }

    public Task<FormDefinition?> GetForm(Guid formId, int? version = null, CancellationToken ct = default)
    {
        lock (_forms) return Task.FromResult(_forms.Values.FirstOrDefault(f => f.Id == formId));
    }

    public Task<FormDefinition?> GetFormByKey(string key, int? version = null, CancellationToken ct = default)
    {
        lock (_forms) return Task.FromResult(_forms.GetValueOrDefault(key));
    }

    public Task<RecordSaveResult> Save(NpgsqlTransaction tx, UserContext who, Guid formId, int version, Guid? recordId, JsonObject data, RecordSaveOptions options, CancellationToken ct = default)
    {
        FormDefinition def;
        lock (_forms) def = _forms.Values.First(f => f.Id == formId);
        var existing = recordId is { } rid && _records.TryGetValue(rid, out var r) ? (JsonObject)r.DeepClone() : new JsonObject();
        var merged = (JsonObject)existing.DeepClone();
        foreach (var (k, v) in data)
        {
            var state = options.FieldStates?.GetValueOrDefault(k);
            if (state is "readonly" or "hidden") continue;
            merged[k] = v?.DeepClone();
        }
        var errors = Validate(def.Schema, merged, options.FieldStates);
        if (errors.Count > 0) throw ApiException.Validation(errors.ToDictionary(e => e.Key, e => e.Value));
        var id = recordId ?? Guid.CreateVersion7();
        lock (_records) _records[id] = merged;
        Saves.Add((formId, recordId, (JsonObject)merged.DeepClone(), options.FieldStates));
        return Task.FromResult(new RecordSaveResult(id, recordId is null ? $"F-{Interlocked.Increment(ref _number)}" : null, 1, (JsonObject)merged.DeepClone()));
    }

    public Task<JsonObject?> GetRecordData(Guid recordId, CancellationToken ct = default)
    {
        lock (_records) return Task.FromResult(_records.TryGetValue(recordId, out var r) ? (JsonObject?)r.DeepClone() : null);
    }

    /// <summary>Who sees sensitive fields unmasked (the real module asks for ViewSensitive).</summary>
    public Func<UserContext, bool> ViewsSensitive { get; set; } = who => who.IsSystem;

    public Task<JsonObject> ForReader(UserContext who, Guid formId, int? version, Guid? recordId, JsonObject data, CancellationToken ct = default)
    {
        var o = (JsonObject)data.DeepClone();
        if (ViewsSensitive(who)) return Task.FromResult(o);
        FormDefinition def;
        lock (_forms) def = _forms.Values.First(f => f.Id == formId);
        foreach (var f in Fields(def.Schema).Where(f => f.Sensitive))
            if (o[f.Key] is { } v && Raval.Modules.Bpm.Connectors.Templates.Text(v) is { Length: > 0 } s)
                o[f.Key] = s.Length <= 4 ? "••••" : "••••" + s[^4..];
        return Task.FromResult(o);
    }

    /// <summary>One version per form here: the fields it marks sensitive.</summary>
    public Task<IReadOnlySet<string>> SensitiveKeys(string formKey, CancellationToken ct = default)
    {
        FormDefinition? def;
        lock (_forms) def = _forms.GetValueOrDefault(formKey);
        IReadOnlySet<string> keys = def is null ? new HashSet<string>() : Fields(def.Schema).Where(f => f.Sensitive).Select(f => f.Key).ToHashSet();
        return Task.FromResult(keys);
    }

    /// <summary>Every form read in turn, as <see cref="ForReader"/> reads one (no field access rules here).</summary>
    public Task<FormReading> ReadThrough(UserContext who, IReadOnlyCollection<FormRead> forms, JsonObject data, CancellationToken ct = default)
    {
        List<FormDefinition> defs;
        lock (_forms)
            defs = forms.Select(r => r.FormId is { } id ? _forms.Values.FirstOrDefault(f => f.Id == id) : r.FormKey is { } key ? _forms.GetValueOrDefault(key) : null)
                .OfType<FormDefinition>().DistinctBy(f => f.Id).ToList();
        var sensitive = defs.SelectMany(d => Fields(d.Schema)).Where(f => f.Sensitive).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var o = (JsonObject)data.DeepClone();
        var masked = new HashSet<string>(StringComparer.Ordinal);
        if (!ViewsSensitive(who))
            foreach (var k in sensitive)
                if (o[k] is { } v && Raval.Modules.Bpm.Connectors.Templates.Text(v) is { Length: > 0 } s)
                {
                    o[k] = s.Length <= 4 ? "••••" : "••••" + s[^4..];
                    masked.Add(k);
                }
        return Task.FromResult(new FormReading(o, masked, sensitive));
    }

    public IReadOnlyDictionary<string, string[]> Validate(JsonObject schema, JsonObject data, IReadOnlyDictionary<string, string>? fieldStates)
    {
        var errors = new Dictionary<string, string[]>();
        foreach (var f in Fields(schema))
        {
            var state = fieldStates?.GetValueOrDefault(f.Key);
            var required = state == "required" || state is null && schema["components"]!.AsArray().Any(c => c?["key"]?.GetValue<string>() == f.Key && c["required"]?.GetValue<bool>() == true);
            if (state is "readonly" or "hidden") required = false;
            if (required && Raval.Core.Conditions.ConditionEvaluator.IsBlank(data[f.Key])) errors[f.Key] = [$"«{f.Label}» لازم است."];
        }
        return errors;
    }

    public IReadOnlyList<FormField> Fields(JsonObject schema) =>
        (schema["components"] as JsonArray ?? []).Select(c => new FormField(c!["key"]!.GetValue<string>(), c["label"]?.GetValue<string>() ?? "", c["type"]?.GetValue<string>() ?? "text",
            c["sensitive"]?.GetValue<bool>() == true, false, [])).ToList();
}

/// <summary>SignalR's own lifetime manager that also records which person got which live event type.</summary>
public sealed class RecordingHubLifetimeManager(Microsoft.Extensions.Logging.ILogger<Microsoft.AspNetCore.SignalR.DefaultHubLifetimeManager<Raval.Core.Realtime.LiveHub>> log)
    : Microsoft.AspNetCore.SignalR.DefaultHubLifetimeManager<Raval.Core.Realtime.LiveHub>(log)
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Group, string Type, JsonNode? Data)> _sent = new();

    /// <summary>How many events of a type a person (group "u:{id}") got so far.</summary>
    public int Count(Guid user, string type) => _sent.Count(x => x.Group == "u:" + user && x.Type == type);

    /// <summary>The data of the events of a type a person got so far.</summary>
    public List<JsonNode?> Data(Guid user, string type) => _sent.Where(x => x.Group == "u:" + user && x.Type == type).Select(x => x.Data).ToList();

    public override Task SendGroupsAsync(IReadOnlyList<string> groupNames, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        foreach (var g in groupNames) _sent.Enqueue((g, TypeOf(args), DataOf(args)));
        return base.SendGroupsAsync(groupNames, methodName, args, cancellationToken);
    }

    public override Task SendGroupAsync(string groupName, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        _sent.Enqueue((groupName, TypeOf(args), DataOf(args)));
        return base.SendGroupAsync(groupName, methodName, args, cancellationToken);
    }

    private static string TypeOf(object?[] args) => args.FirstOrDefault() is { } a ? a.GetType().GetProperty("type")?.GetValue(a) as string ?? "" : "";

    private static JsonNode? DataOf(object?[] args) =>
        args.FirstOrDefault() is { } a && a.GetType().GetProperty("data")?.GetValue(a) is { } d ? JsonSerializer.SerializeToNode(d, Raval.Core.Http.Json.Options) : null;
}

/// <summary>Canned HTTP responses for connector tests.</summary>
public sealed class FakeHttp
{
    public Func<HttpRequestMessage, string?, HttpResponseMessage> Responder { get; set; } = (_, _) => Json(200, "{}");
    public List<(string Method, string Url, string? Body, Dictionary<string, string> Headers)> Requests { get; } = [];

    public static HttpResponseMessage Json(int status, string json) => new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    public static HttpResponseMessage Xml(int status, string xml) => new((HttpStatusCode)status) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") };
}

public sealed class FakeHttpHandler(FakeHttp fake) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        lock (fake.Requests)
            fake.Requests.Add((request.Method.Method, request.RequestUri!.ToString(), body, request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value))));
        return fake.Responder(request, body);
    }
}
