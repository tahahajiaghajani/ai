using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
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
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;
using Raval.Tests.Bpm;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Composer.Pipeline;

/// <summary>
/// The whole server on a fresh database for the composer's orchestration: the real store, job, agents, service and
/// commit (forms and processes are the real modules), with the parts other workstreams own replaced by fakes —
/// the catalog, the directory, the compiler (a small real composition: one form per planned form, BPMN from
/// <see cref="BpmnWriter"/> referring to them) — and the AI by <see cref="ComposerAi"/>, which records each call with its
/// caller. The ai lane is paused in the real worker: <see cref="Step"/> runs a composition's job one run at a time, as
/// the worker would.
/// </summary>
public class ComposerTestApp : IAsyncLifetime
{
    public TestDb Database { get; } = new();
    public WebApplication App { get; private set; } = null!;
    public ComposerAi Ai { get; } = new();
    public FakeCatalog Catalog { get; } = new();
    public FakeDirectory Directory { get; } = new();
    public FakeCompiler Compiler { get; } = new();
    public IServiceProvider Services => App.Services;
    public Db Db => Database.Db;
    public RavalOptions Options { get; private set; } = null!;
    /// <summary>Live pushes sent to people (the real SignalR hub, recorded).</summary>
    public RecordingHubLifetimeManager Live => Services.GetRequiredService<RecordingHubLifetimeManager>();

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-ctest-" + Database.Name);
        System.IO.Directory.CreateDirectory(dataDir);
        Options = new RavalOptions
        {
            DataDir = dataDir,
            ConfigFile = Path.Combine(dataDir, "raval.json"),
            Db = { Host = cs.Host!, Port = cs.Port, Database = cs.Database!, Username = cs.Username!, Password = cs.Password },
            Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
            Server = { HttpPort = 0, HttpsPort = 0 },
            Ai = { Runtime = "off" },
            // (a live run's model server is on this machine)
            Outbound = { AllowLocal = ["127.0.0.1", "::1"] },
        };
        TestDb.ThroughPooler(Options);
        App = ServerHost.Build([], Options, s =>
        {
            if (!RealAi)
            {
                s.RemoveAll<IAiGateway>();
                s.AddSingleton<IAiGateway>(Ai);
            }
            if (!Real)
            {
                s.RemoveAll<IComposerCatalog>();
                s.AddSingleton<IComposerCatalog>(Catalog);
                s.RemoveAll<IComposerDirectory>();
                s.AddSingleton<IComposerDirectory>(Directory);
                s.RemoveAll<IPlanCompiler>();
                s.AddSingleton<IPlanCompiler>(Compiler);
            }
            s.RemoveAll<IComposerReader>();
            s.AddScoped<ComposerReader>();
            s.AddScoped<IComposerReader>(sp => new SwitchedReader(sp.GetRequiredService<ComposerReader>(), this));
            s.AddSingleton<RecordingHubLifetimeManager>();
            s.AddSingleton<Microsoft.AspNetCore.SignalR.HubLifetimeManager<Raval.Core.Realtime.LiveHub>>(sp => sp.GetRequiredService<RecordingHubLifetimeManager>());
        }, b => b.WebHost.UseTestServer());
        await App.StartPatiently();
        // only the tests run the composer's jobs, one run at a time
        var settings = Services.GetRequiredService<SettingsService>();
        var q = await settings.Get<QueueSettings>();
        q.PausedLanes = ["ai"];
        await settings.Set(q, null);
        await Seed();
    }

    /// <summary>Off: every description is one the rules cannot read, so the agents make the plan (a test of them). A model's plan is
    /// held to the text either way.</summary>
    public bool Rules { get; set; } = true;

    /// <summary>The limit of each reading of the rules and of each plan they hold, instead of theirs (<c>ReadingTime</c>): one already past
    /// is a reading that runs out of time. The fake directory answers at once, so the reading runs inside it.</summary>
    public TimeSpan? ReadingLimit { get; set; }

    /// <summary>The real catalog, directory and compiler instead of the fakes (the evaluation and the knowledge tests).</summary>
    protected virtual bool Real => false;

    /// <summary>The server's own AI gateway instead of <see cref="Ai"/> (the live evaluation: a real model behind a provider).</summary>
    protected virtual bool RealAi => false;

    /// <summary>What a derived fixture puts in the database once the server runs.</summary>
    protected virtual Task Seed() => Task.CompletedTask;

    public Task DisposeAsync() => FixtureServer.End(App, Database, Options);

    /// <summary>The fakes as a test starts: a model that answers every agent well, a catalog, a compiler without issues.</summary>
    public void Reset()
    {
        Rules = true;
        ReadingLimit = null;
        Ai.Reset();
        Catalog.Reset();
        Directory.Reset();
        Compiler.Reset();
    }

    // ------------------------------------------------------------------------------------------ people and workspaces

    public static string Name(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..8];

    public async Task<Guid> CreateUser(string username, bool admin = false)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Db.OpenAsync();
        await c.ExecuteAsync("""
            insert into iam.users (id, username, display_name, password_hash, is_system_admin, status)
            values (@id, @username, @username, @h, @admin, 'active')
            """, new { id, username, h = PasswordHasher.Hash("Test-Pass-12345"), admin });
        if (admin)
            await c.ExecuteAsync("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)",
                new { root = WellKnown.SystemSecurable, id, lvl = BuiltinLevels.SystemAdmin.Id });
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        return id;
    }

    private int _clients;

    public async Task<HttpClient> Login(string username)
    {
        // every signed-in person gets their own address: the login rate limit is per address
        var n = Interlocked.Increment(ref _clients);
        var ip = new IPAddress([10, 88, (byte)(n / 250 % 250), (byte)(n % 250 + 1)]);
        var handler = App.GetTestServer().CreateHandler(ctx => ctx.Connection.RemoteIpAddress = ip);
        var c = new HttpClient(new CookieHandler { InnerHandler = handler }) { BaseAddress = new Uri("http://localhost") };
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

    /// <summary>A client with an API token of the processes scope (bearer), the token of <paramref name="userId"/>.</summary>
    public async Task<HttpClient> TokenClient(Guid userId)
    {
        var token = "rv_" + Tokens.New();
        await Db.Exec("""
            insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at, created_by)
            values (@id, @userId, 'composer', @hash, '{processes}', now() + interval '1 day', @userId)
            """, new { id = Guid.CreateVersion7(), userId, hash = Tokens.Sha256(token) });
        var c = App.GetTestClient();
        c.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private HttpClient? _admin;

    /// <summary>The system administrator's id (once <see cref="Admin"/> made them).</summary>
    public Guid AdminId { get; private set; }

    /// <summary>A system administrator's client (makes workspaces).</summary>
    public async Task<HttpClient> Admin()
    {
        if (_admin is not null) return _admin;
        var name = Name("admin");
        AdminId = await CreateUser(name, admin: true);
        return _admin = await Login(name);
    }

    /// <summary>The system administrator acting through the services (after <see cref="Admin"/>).</summary>
    public async Task<UserContext> AdminCtx()
    {
        await Admin();
        return Ctx(AdminId, "admin");
    }

    /// <summary>A new workspace and a person who designs in it (the Design level: processes and forms).</summary>
    public async Task<(Guid Workspace, Guid User, HttpClient Client, string Username)> Designer(Guid? workspace = null)
    {
        var ws = workspace ?? await Workspace();
        var username = Name("designer");
        var user = await CreateUser(username);
        await Grant(ws, user, BuiltinLevels.Design.Id);
        return (ws, user, await Login(username), username);
    }

    public async Task<Guid> Workspace()
    {
        var admin = await Admin();
        var key = "w" + Guid.NewGuid().ToString("N")[..10];
        return Guid.Parse((await admin.PostJson("/api/workspaces", new { key, name = "فضای " + key }))["id"]!.GetValue<string>());
    }

    public Task<Guid> SecurableOf(Guid workspace) =>
        Db.Scalar<Guid>("select securable_id from core.workspaces where id = @workspace", new { workspace });

    /// <summary>Gives a permission level on a workspace (bypassing the API, for test setup).</summary>
    public async Task Grant(Guid workspace, Guid user, Guid levelId)
    {
        var securableId = await SecurableOf(workspace);
        await using var c = await Db.OpenAsync();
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
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
            values (gen_random_uuid(), @securableId, 'user', @user, @levelId)
            """, new { securableId, user, levelId });
        Services.GetRequiredService<AccessService>().InvalidateSecurables();
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
    }

    /// <summary>Takes every right a person was given on a workspace away again.</summary>
    public async Task Revoke(Guid workspace, Guid user)
    {
        var securableId = await SecurableOf(workspace);
        await Db.Exec("delete from iam.role_assignments where securable_id = @securableId and principal_type = 'user' and principal_id = @user", new { securableId, user });
        Services.GetRequiredService<AccessService>().InvalidateSecurables();
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
    }

    public Task Archive(Guid workspace) => Db.Exec("update core.workspaces set archived_at = now() where id = @workspace", new { workspace });

    public static UserContext Ctx(Guid userId, string name) =>
        UserContext.For(new SessionUser(userId, name, name, null, false, true, false, "test"));

    public async Task<T> WithScope<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public async Task SetComposer(bool on)
    {
        var settings = Services.GetRequiredService<SettingsService>();
        var s = await settings.Get<Raval.Modules.Bpm.Engine.ProcessSettings>();
        s.AiComposer = on;
        await settings.Set(s, null);
    }

    // ------------------------------------------------------------------------------------------ the job, one run at a time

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

    /// <summary>
    /// One run of the composition's job when it is queued (whatever its run_at: a busy wait is not waited out), applied
    /// as the worker applies it: Continue queues it again with its attempts started over, Retry counts an attempt and
    /// dies on the last, an exception is a Retry. Null when the job is not queued.
    /// </summary>
    public async Task<JobOutcome?> Step(Guid compositionId)
    {
        var jobId = await Db.Scalar<Guid?>("select job_id from bpm.compositions where id = @compositionId", new { compositionId });
        if (jobId is null) return null;
        var job = await Db.One<Claimed>("""
            update core.jobs set status = 'running', attempts = attempts + 1, started_at = coalesce(started_at, now()), locked_by = 'test',
                   locked_until = now() + interval '5 minutes'
            where id = @jobId and status = 'queued'
            returning id, lane, kind, payload, attempts, max_attempts, owner_id
            """, new { jobId });
        if (job is null) return null;
        var registry = Services.GetRequiredService<JobRegistry>();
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
            catch (Exception e) { outcome = JobOutcome.Retry(e.Message); }
        }
        var status = outcome.Kind switch
        {
            JobOutcomeKind.Done => "done",
            JobOutcomeKind.Fail => "failed",
            JobOutcomeKind.Retry when job.Attempts >= job.MaxAttempts => "dead",
            _ => "queued",
        };
        // as JobWorker.Finish: a step done starts the attempts again and may carry the next payload; a retry keeps them
        await Db.Exec("""
            update core.jobs set status = @status, last_error = case when @cont then last_error else @error end, locked_by = null, locked_until = null,
              run_at = case when @status = 'queued' then now() + @delay else run_at end, finished_at = case when @status <> 'queued' then now() end,
              attempts = case when @cont then 0 else attempts end, payload = case when @cont then coalesce(@payload, payload) else payload end,
              result = case when @status = 'done' then @result else result end
            where id = @id and status = 'running'
            """, new
        {
            id = job.Id, status, error = outcome.Error, delay = outcome.Delay ?? TimeSpan.FromSeconds(10), cont = outcome.Kind == JobOutcomeKind.Continue,
            payload = new Jsonb(outcome.Payload), result = new Jsonb(outcome.Result),
        });
        return outcome;
    }

    /// <summary>Runs the composition's job until it is no longer queued (at most <paramref name="max"/> runs).</summary>
    public async Task<int> Drive(Guid compositionId, int max = 40)
    {
        var n = 0;
        while (n < max && await Step(compositionId) is not null) n++;
        Assert.True(n < max, $"the composition's job was still queued after {max} runs");
        return n;
    }

    public Task<string?> JobStatus(Guid compositionId) =>
        Db.Scalar<string?>("select j.status from core.jobs j join bpm.compositions c on c.job_id = j.id where c.id = @compositionId", new { compositionId });

    public async Task<(string Status, string? Stage)> Row(Guid compositionId) =>
        await Db.One<(string Status, string? Stage)>("select status, stage from bpm.compositions where id = @compositionId", new { compositionId });

    public async Task<List<(string Action, JsonNode? Details)>> Audit(Guid compositionId) =>
        (await Db.Query<(string, string?)>("""
            select action, details::text from core.audit_log where object_type = 'composition' and object_id = @id order by id
            """, new { id = compositionId.ToString() })).Select(r => (r.Item1, r.Item2 is null ? null : JsonNode.Parse(r.Item2))).ToList();
}

/// <summary>The composer's API as the tests call it.</summary>
public static class ComposerHttp
{
    public const string Base = "/api/processes/composer";

    /// <summary>Any call, its status and its body (problem+json on a refusal); a POST without a body sends <c>{}</c>.</summary>
    public static async Task<(int Status, JsonNode? Body)> Call(this HttpClient c, HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        else if (method == HttpMethod.Post) req.Content = JsonContent.Create(new { });
        using var r = await c.SendAsync(req);
        var text = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text));
    }

    /// <summary>The <c>code</c> of a refusal.</summary>
    public static string? Code(this JsonNode? body) => body?["code"]?.GetValue<string>();

    public static string? S(this JsonNode? node, string key) => node?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Starts a composition in the workspace; its id.</summary>
    public static async Task<Guid> Compose(this HttpClient c, Guid workspace, string? description = null, string? name = null)
    {
        var (status, body) = await c.Call(HttpMethod.Post, Base, new { workspaceId = workspace, description = description ?? Answers.Description, name });
        Assert.True(status == 200, $"start answered {status}: {body?.ToJsonString()}");
        return Guid.Parse(body.S("id")!);
    }

    public static Task<(int Status, JsonNode? Body)> Answer(this HttpClient c, Guid id, object body) => c.Call(HttpMethod.Post, $"{Base}/{id}/answers", body);
    public static Task<(int Status, JsonNode? Body)> Retry(this HttpClient c, Guid id) => c.Call(HttpMethod.Post, $"{Base}/{id}/retry");
    public static Task<(int Status, JsonNode? Body)> Cancel(this HttpClient c, Guid id) => c.Call(HttpMethod.Post, $"{Base}/{id}/cancel");
    public static Task<(int Status, JsonNode? Body)> Commit(this HttpClient c, Guid id, object? body = null) => c.Call(HttpMethod.Post, $"{Base}/{id}/commit", body);
    public static Task<(int Status, JsonNode? Body)> View(this HttpClient c, Guid id) => c.Call(HttpMethod.Get, $"{Base}/{id}");

    /// <summary>The composition as its page reads it (asserting it is found).</summary>
    public static async Task<JsonNode> Read(this HttpClient c, Guid id)
    {
        var (status, body) = await c.View(id);
        Assert.True(status == 200, $"view answered {status}: {body?.ToJsonString()}");
        return body!;
    }

    /// <summary>The state of each listed stage on the page (gather → done …).</summary>
    public static Dictionary<string, string> Stages(this JsonNode view) =>
        view["stages"]!.AsArray().ToDictionary(s => s.S("key")!, s => s.S("state")!);

    public static List<string> Notes(this JsonNode view) => view["notes"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
}

// ================================================================================================== fakes

/// <summary>An AI that records each call with its caller and answers through <see cref="Responder"/>; by default each
/// agent answers well (<see cref="Answers"/>).</summary>
public sealed class ComposerAi : IAiGateway
{
    public bool Available { get; set; } = true;
    public Func<ChatRequest, AiCaller, string>? Responder { get; set; }
    /// <summary>What a call waits for before it is answered (a model that takes its time); null: answered at once.</summary>
    public Func<AiCaller, CancellationToken, Task>? Delay { get; set; }
    private readonly List<(ChatRequest Request, AiCaller Caller)> _calls = [];

    public List<(ChatRequest Request, AiCaller Caller)> Calls
    {
        get { lock (_calls) return [.. _calls]; }
    }

    public List<string> Features => Calls.Select(c => c.Caller.Feature).ToList();

    public void Reset()
    {
        Available = true;
        Responder = Answers.Default;
        Delay = null;
        lock (_calls) _calls.Clear();
    }

    public bool IsAvailable(AiCapability capability) => Available && capability == AiCapability.Chat;
    public AiStatus Status() => new(Available, [], 0, 0, "normal");

    public async Task<ChatResult> Chat(ChatRequest request, AiCaller caller, CancellationToken ct = default)
    {
        lock (_calls) _calls.Add((request, caller));
        if (!Available) throw new AiUnavailableException();
        if (Delay is { } delay) await delay(caller, ct);
        var text = (Responder ?? Answers.Default)(request, caller);
        return new ChatResult(text, 10, text.Length / 4, "fake", "fake", TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
    }

    public async IAsyncEnumerable<AiDelta> ChatStream(ChatRequest request, AiCaller caller, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var r = await Chat(request, caller, ct);
        yield return new AiDelta(Final: r);
    }

    public Task<float[][]> Embed(IReadOnlyList<string> texts, AiCaller caller, CancellationToken ct = default) => throw new AiUnavailableException();
    public Task<double[]> Rerank(string query, IReadOnlyList<string> documents, AiCaller caller, CancellationToken ct = default) => throw new AiUnavailableException();
    public string? EmbeddingModel => null;
    public int EmbeddingDimensions => 0;
}

/// <summary>What the agents answer in the tests: a leave request of two steps, its case form, no review issue.</summary>
public static class Answers
{
    public const string Structure = """
        {"name":"درخواست مرخصی","summary":"مرخصی کارکنان با تأیید مدیر","steps":[
          {"id":"s1","name":"تأیید مدیر مستقیم","kind":"approval","actor":{"text":"مدیر مستقیم","kind":"initiatorManager"},"due":"P2D","onReject":"end"},
          {"id":"s2","name":"ثبت در سامانهٔ کارگزینی","kind":"task","actor":{"text":"کارشناس منابع انسانی","kind":"role","name":"کارشناس منابع انسانی"},"fills":["شمارهٔ ثبت"]}
        ]}
        """;

    public const string Forms = """
        {"forms":[{"ref":"case","title":"فرم درخواست مرخصی","role":"case","sections":[{"title":"اطلاعات درخواست","fields":[
          {"label":"تاریخ شروع","type":"date","required":true,"step":"start"},
          {"label":"تعداد روز","type":"number","required":true,"step":"start"},
          {"label":"شمارهٔ ثبت","type":"text","step":"s2"}
        ]}]}]}
        """;

    public const string NoIssues = """{"issues":[]}""";

    public const string Description = "کارمند درخواست مرخصی را با تاریخ شروع و تعداد روز ثبت می‌کند. مدیر مستقیم او درخواست را تأیید یا رد می‌کند. " +
                                      "پس از تأیید، کارشناس منابع انسانی آن را در سامانهٔ کارگزینی ثبت می‌کند و شمارهٔ ثبت را وارد می‌کند.";

    public static bool IsStructure(ChatRequest r) => ReferenceEquals(r.JsonSchema, ComposerAgents.StructureSchema);
    public static bool IsForms(ChatRequest r) => ReferenceEquals(r.JsonSchema, ComposerAgents.FormsSchema);
    public static string UserText(ChatRequest r) => string.Join("\n", r.Messages.Where(m => m.Role == "user").Select(m => m.Content));

    public static string Default(ChatRequest r, AiCaller caller) => caller.Feature switch
    {
        "process.compose.review" => NoIssues,
        _ when IsForms(r) => Forms,
        _ => Structure,
    };
}

/// <summary>The server's own reader, whose reading a test of the agents switches off (<see cref="ComposerTestApp.Rules"/>).</summary>
public sealed class SwitchedReader(ComposerReader inner, ComposerTestApp app) : IComposerReader
{
    public Task<ReadPlan?> Read(UserContext who, string description, IReadOnlyList<string> instructions, string? name, IReadOnlyDictionary<string, string>? ids,
        CatalogSnapshot catalog, IReadOnlyList<PlanField>? proposed = null, CancellationToken ct = default)
    {
        if (!app.Rules) return Task.FromResult<ReadPlan?>(null);
        using (Limit()) return inner.Read(who, description, instructions, name, ids, catalog, proposed, ct);
    }

    public Task<HeldPlan> Hold(UserContext who, ComposerPlan plan, string description, IReadOnlyList<string> instructions, CancellationToken ct = default)
    {
        using (Limit()) return inner.Hold(who, plan, description, instructions, ct);
    }

    private IDisposable? Limit() => app.ReadingLimit is { } limit ? ReadingTime.Start(limit) : null;
}

public sealed class FakeCatalog : IComposerCatalog
{
    private int _loads;
    public int Loads => _loads;
    /// <summary>Thrown by every load while set (a right lost, the catalog failing).</summary>
    public Exception? Throw { get; set; }

    public void Reset()
    {
        _loads = 0;
        Throw = null;
    }

    public Task<CatalogSnapshot> Load(UserContext who, Guid workspaceId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _loads);
        if (Throw is { } e) throw e;
        return Task.FromResult(new CatalogSnapshot
        {
            WorkspaceId = workspaceId,
            WorkspaceName = "فضای آزمون",
            CanViewDirectory = true,
            Roles = [new CatalogRole(new Guid("00000000-0000-0000-0000-00000000a001"), "hr_expert", "کارشناس منابع انسانی", 2, 1)],
            UnitKinds = ["شعبه", "اداره"],
        });
    }
}

public sealed class FakeDirectory : IComposerDirectory
{
    private int _hints;
    public int HintCalls => _hints;
    /// <summary>The names the rules read a description by: roles, groups, units, skills and people (kind, name).</summary>
    public List<(string Kind, string Name)> Named { get; } = [];

    public void Reset()
    {
        _hints = 0;
        Named.Clear();
    }

    public Task<IReadOnlyList<DirectoryHint>> Names(UserContext who, string text, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DirectoryHint>>([.. Named.Select(n => new DirectoryHint(n.Kind, n.Name))]);

    public Task<ActorResolution> Resolve(UserContext who, PlanActor actor, ResolveContext context, CancellationToken ct = default) =>
        Task.FromResult(new ActorResolution { Display = actor.Text, Rule = new JsonObject { ["rule"] = "initiator" } });

    public Task<IReadOnlyList<DirectoryHint>> Hints(UserContext who, string text, int max, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _hints);
        return Task.FromResult<IReadOnlyList<DirectoryHint>>([new DirectoryHint("role", "کارشناس منابع انسانی")]);
    }
}

/// <summary>
/// A compiler of the tests: a small real composition from the plan — each planned form a form with a valid schema
/// (text, number, date and long-text fields), the process as BPMN whose start event and user tasks show the case form
/// by key — with keys from <see cref="KeyBase"/>, never one the options say is taken (suffixed -2, -3 …), plus the
/// issues and questions a test asks for.
/// </summary>
public sealed class FakeCompiler : IPlanCompiler
{
    public string KeyBase { get; set; } = "t";
    /// <summary>Issues every compile reports (the plan → its issues).</summary>
    public Func<ComposerPlan, List<ComposerIssue>>? Issues { get; set; }
    /// <summary>Questions every compile asks (the plan and the answers → the questions, answered where an answer is given).</summary>
    public Func<ComposerPlan, IReadOnlyList<ComposerAnswer>, List<ComposerQuestion>>? Questions { get; set; }
    /// <summary>Thrown by every compile while set.</summary>
    public Exception? Throw { get; set; }
    /// <summary>The process key every composition proposes, whatever is asked or taken (an invalid key makes the process fail).</summary>
    public string? ForcedProcessKey { get; set; }
    private readonly List<(ComposerPlan Plan, CompileOptions Options, int Answers)> _calls = [];

    public List<(ComposerPlan Plan, CompileOptions Options, int Answers)> Calls
    {
        get { lock (_calls) return [.. _calls]; }
    }

    public void Reset()
    {
        KeyBase = "t" + Guid.NewGuid().ToString("N")[..8];
        Issues = null;
        Questions = null;
        Throw = null;
        ForcedProcessKey = null;
        lock (_calls) _calls.Clear();
    }

    public DraftedForm Form(UserContext who, ComposerPlan plan, CatalogSnapshot catalog) => throw new NotSupportedException();

    public Task<Composition> Compile(UserContext who, ComposerPlan plan, CatalogSnapshot catalog, IReadOnlyList<ComposerAnswer> answers,
        CompileOptions options, CancellationToken ct = default)
    {
        lock (_calls) _calls.Add((ComposerJson.FromNode<ComposerPlan>(ComposerJson.ToNode(plan))!, options, answers.Count));
        if (Throw is { } e) throw e;
        var name = options.ProcessName ?? (string.IsNullOrWhiteSpace(plan.Name) ? "فرایند" : plan.Name);
        var processKey = ForcedProcessKey ?? Free(options.ProcessKey ?? KeyBase, options.TakenProcessKeys);
        var c = new Composition { Name = name, Summary = plan.Summary, Category = plan.Category, ProcessKey = processKey };
        var n = 0;
        foreach (var f in plan.Forms)
        {
            var fields = f.Sections.SelectMany(s => s.Fields).Select(x => new ComposedField
            {
                Key = "f" + ++n, Label = x.Label, Type = x.Type is "number" or "date" or "textarea" ? x.Type : "text", TypeLabel = x.Type,
                Required = x.Required, Options = x.Options, Step = x.Step,
            }).ToList();
            var key = Free(KeyBase + "_" + Slug(f.Ref), options.TakenFormKeys);
            c.Forms.Add(new ComposedForm
            {
                Ref = f.Ref, Title = string.IsNullOrWhiteSpace(f.Title) ? "فرم" : f.Title, Role = f.Role, Status = "new", Key = key,
                Schema = new JsonObject
                {
                    ["components"] = new JsonArray(fields.Select(x => (JsonNode)new JsonObject
                    {
                        ["type"] = x.Type, ["key"] = x.Key, ["label"] = x.Label, ["required"] = x.Required,
                    }).ToArray()),
                },
                Fields = fields,
            });
        }
        var caseForm = c.Forms.FirstOrDefault(f => f.Role == FormRoles.Case);
        JsonObject? Shows(string? mode) => caseForm is null ? null
            : new JsonObject { ["form"] = mode is null ? new JsonObject { ["key"] = caseForm.Key } : new JsonObject { ["key"] = caseForm.Key, ["mode"] = mode } };
        var model = new SimpleModel { Key = processKey, Name = name };
        model.Nodes.Add(new SimpleNode { Id = "StartEvent_1", Type = "start", Name = "شروع", Config = Shows(null) });
        var previous = "StartEvent_1";
        foreach (var s in PlanParser.Flatten(plan.Steps))
        {
            var id = "Task_" + s.Id;
            model.Nodes.Add(new SimpleNode { Id = id, Type = "userTask", Name = s.Name, Config = Shows("case") });
            model.Flows.Add(new SimpleFlow { From = previous, To = id });
            previous = id;
            c.Steps.Add(new ComposedStep
            {
                Id = s.Id, NodeId = id, Name = s.Name, Kind = s.Kind, KindLabel = ComposerAgents.KindLabel(s.Kind), Actor = s.Actor?.Text,
                ActorResolved = s.Actor is not null, FormRef = caseForm?.Ref, FormMode = "case",
            });
        }
        model.Nodes.Add(new SimpleNode { Id = "EndEvent_1", Type = "end", Name = "پایان" });
        model.Flows.Add(new SimpleFlow { From = previous, To = "EndEvent_1" });
        c.Xml = BpmnWriter.Write(model);
        if (Issues?.Invoke(plan) is { } issues) c.Issues.AddRange(issues);
        if (Questions?.Invoke(plan, answers) is { } questions) c.Questions.AddRange(questions);
        c.Reuse = new ReuseCounts { NewForms = c.Forms.Count, NewFields = c.Forms.Sum(f => f.Fields.Count) };
        return Task.FromResult(c);
    }

    private static string Free(string key, IReadOnlySet<string> taken)
    {
        if (!taken.Contains(key)) return key;
        for (var i = 2; ; i++)
            if (!taken.Contains($"{key}-{i}")) return $"{key}-{i}";
    }

    private static string Slug(string reference)
    {
        var s = new string(reference.ToLowerInvariant().Where(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9').ToArray());
        return s.Length == 0 ? "form" : s;
    }
}
