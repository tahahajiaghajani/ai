using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Demo;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Demo;

/// <summary>
/// The demo seeded once on a fresh <see cref="TestApp"/> (docs/spec/DEMO.md §4.8): a test class of a demo workspace takes it
/// as <c>IClassFixture&lt;DemoFixture&gt;</c> and drives the processes through <see cref="Scenario"/>. The seeder runs every
/// workspace of the assembly, so each class sees the whole demo.
/// </summary>
public sealed class DemoFixture : IAsyncLifetime
{
    public TestApp App { get; } = new();
    public DemoSeedResult Result { get; private set; } = null!;
    /// <summary>How long <see cref="DemoSeeder.Run"/> took.</summary>
    public TimeSpan SeedTime { get; private set; }
    public DemoScenario Scenario { get; private set; } = null!;
    /// <summary>What a package of the demo counts of it (the manifest's counts of BackupPackage, and the attachment files the
    /// database names), read as the seeding ends — before the class's tests add cases, records or files of their own.</summary>
    public DemoCounts Counts { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        var watch = Stopwatch.StartNew();
        Result = await DemoSeeder.Run(App.Services, new DemoSeedOptions(), CancellationToken.None);
        SeedTime = watch.Elapsed;
        Scenario = new DemoScenario(App);
        var c = await App.Database.Db.One<(long Users, long Workspaces, long Forms, long Processes, long Cases, long Records, long Documents, long Files)>("""
            select (select count(*) from iam.users where deleted_at is null),
                   (select count(*) from core.workspaces where archived_at is null),
                   (select count(*) from forms.forms where deleted_at is null),
                   (select count(*) from bpm.processes where deleted_at is null),
                   (select count(*) from bpm.instances),
                   (select count(*) from forms.records where deleted_at is null),
                   (select count(*) from docs.documents where deleted_at is null),
                   (select count(distinct storage_path) from core.blobs where storage_path is not null)
            """);
        Counts = new DemoCounts(c.Users, c.Workspaces, c.Forms, c.Processes, c.Cases, c.Records, c.Documents, c.Files);
    }

    public Task DisposeAsync() => App.DisposeAsync();
}

/// <summary>The demo as a package of it counts it (<see cref="DemoFixture.Counts"/>).</summary>
public sealed record DemoCounts(long Users, long Workspaces, long Forms, long Processes, long Cases, long Records, long Documents, long Files);

/// <summary>A case a scenario started: its id and number (the kartable searches by the number).</summary>
public sealed record ScenarioCase(Guid Id, string Number, string ProcessKey, string Initiator);

/// <summary>
/// Drives the demo's processes over HTTP as its people, the way a presentation does (§4.8): each demo account signs in
/// with the demo password (one session each, kept for the class), starts a process by key, finds the expected task in
/// the kartable — of exactly the expected person among all the demo accounts — completes it with an outcome and the
/// step's data, and checks where the case ends. Every helper fails with what it found instead.
/// <code>
/// var c = await S.Start("pm.hosseini", DemoHr.LeaveKey, new { leaveType = "annual", fromDate = DemoScenario.Day(3), toDate = DemoScenario.Day(4) });
/// await S.Step(c, DemoHr.Leave.ManagerApproval, "pmo.head", "approve");
/// await S.Step(c, DemoHr.Leave.Registration, "hr.expert", data: new { attendanceRegistered = true, remainingBalance = 16 });
/// await S.ExpectEnd(c, DemoHr.Leave.Done);
/// </code>
/// </summary>
public sealed class DemoScenario(TestApp app)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<HttpClient>>> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Guid> _processes = new(StringComparer.Ordinal);

    public TestApp App => app;

    /// <summary>Every demo account (the former employees are not: they cannot sign in).</summary>
    public static IReadOnlyList<string> Accounts { get; } = [.. DemoDirectory.Accounts.Select(p => p.Username)];

    /// <summary>A date <paramref name="days"/> from today in Tehran, as a form's date value.</summary>
    public static string Day(int days) =>
        DateOnly.FromDateTime(Jalali.ToTehran(DateTime.UtcNow)).AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A client signed in as the demo person with the demo password (one session per person, reused).</summary>
    public Task<HttpClient> As(string username) =>
        _clients.GetOrAdd(username, u => new Lazy<Task<HttpClient>>(() => app.Login(u, DemoSeeder.DefaultPassword))).Value;

    /// <summary>A person's id.</summary>
    public Task<Guid> UserId(string username) =>
        app.Database.Db.Scalar<Guid>("select id from iam.users where username = @username and deleted_at is null", new { username });

    /// <summary>The id of the process with this key.</summary>
    public async Task<Guid> ProcessId(string key)
    {
        if (_processes.TryGetValue(key, out var id)) return id;
        id = await app.Database.Db.Scalar<Guid?>("select id from bpm.processes where key = @key and deleted_at is null", new { key })
             ?? throw new Xunit.Sdk.XunitException($"no process «{key}»");
        return _processes[key] = id;
    }

    /// <summary>A person's value for a user field: <c>{type: "user", id}</c> (the server fills the name).</summary>
    public async Task<JsonObject> UserValue(string username) => new() { ["type"] = "user", ["id"] = (await UserId(username)).ToString() };

    /// <summary>A unit's value for an orgUnit field by its key (its code; "root" for the organisation).</summary>
    public async Task<JsonObject> UnitValue(string key)
    {
        var id = key == DemoDirectory.RootKey
            ? Raval.Core.Seed.Seeder.RootOrgUnit
            : await app.Database.Db.Scalar<Guid>("select id from iam.org_units where code = @key and deleted_at is null", new { key });
        return new JsonObject { ["type"] = "org_unit", ["id"] = id.ToString() };
    }

    // ------------------------------------------------------------------------------------------ starting
    /// <summary>Starts a process as <paramref name="username"/> (POST /api/processes/{id}/start) with the start form's data.</summary>
    public async Task<ScenarioCase> Start(string username, string processKey, object data)
    {
        var client = await As(username);
        var r = await client.PostAsJsonAsync($"/api/processes/{await ProcessId(processKey)}/start", new { data });
        var body = await r.Content.ReadAsStringAsync();
        if (!r.IsSuccessStatusCode) throw new Xunit.Sdk.XunitException($"{username} could not start «{processKey}»: {(int)r.StatusCode} {body}");
        var json = JsonNode.Parse(body)!;
        return new ScenarioCase(json["instanceId"]!.GetValue<Guid>(), json["number"]?.GetValue<string>() ?? "", processKey, username);
    }

    /// <summary>Tries to start a process and returns the answer's status (for refusals: 403, 404, 422 …).</summary>
    public async Task<HttpStatusCode> TryStart(string username, string processKey, object data)
    {
        var client = await As(username);
        var r = await client.PostAsJsonAsync($"/api/processes/{await ProcessId(processKey)}/start", new { data });
        return r.StatusCode;
    }

    /// <summary>The keys of the processes a person may start (GET /api/processes/startable).</summary>
    public async Task<IReadOnlyList<string>> Startable(string username)
    {
        var json = await (await As(username)).GetJson("/api/processes/startable");
        var list = json as JsonArray ?? json["items"] as JsonArray ?? [];
        return [.. list.Select(p => p!["key"]!.GetValue<string>())];
    }

    // ------------------------------------------------------------------------------------------ kartables
    /// <summary>Who has the case's open task named <paramref name="taskName"/> in their current kartable, among all the demo
    /// accounts, with its id.</summary>
    public async Task<IReadOnlyDictionary<string, Guid>> Holders(ScenarioCase c, string taskName)
    {
        var found = await Task.WhenAll(Accounts.Select(async u =>
        {
            var page = await (await As(u)).GetJson($"/api/kartable?folder=current&pageSize=100&q={Uri.EscapeDataString(c.Number)}");
            var item = page["items"]!.AsArray().FirstOrDefault(x =>
                x!["instanceId"]!.GetValue<Guid>() == c.Id && x["name"]!.GetValue<string>() == taskName && x["status"]!.GetValue<string>() == "open");
            return (User: u, Task: item?["id"]!.GetValue<Guid>());
        }));
        return found.Where(x => x.Task is not null).ToDictionary(x => x.User, x => x.Task!.Value, StringComparer.Ordinal);
    }

    /// <summary>The case's open task named so is in <paramref name="username"/>'s kartable and in no other demo account's;
    /// returns its id.</summary>
    public async Task<Guid> ExpectTask(ScenarioCase c, string taskName, string username)
    {
        var holders = await Holders(c, taskName);
        if (holders.Count != 1 || !holders.TryGetValue(username, out var id))
            throw new Xunit.Sdk.XunitException($"«{taskName}» of case {c.Number} should be in {username}'s kartable alone, but it is in: "
                + (holders.Count == 0 ? "nobody's" : string.Join(", ", holders.Keys)) + $" (open: {await OpenTasks(c)})");
        return id;
    }

    /// <summary>The case's open task named so is a queue in the kartables of exactly <paramref name="usernames"/> (a group's
    /// members, a role's holders …: any of them completes it); returns its id.</summary>
    public async Task<Guid> ExpectQueue(ScenarioCase c, string taskName, params string[] usernames)
    {
        var holders = await Holders(c, taskName);
        var expected = usernames.Order(StringComparer.Ordinal).ToList();
        var found = holders.Keys.Order(StringComparer.Ordinal).ToList();
        if (!expected.SequenceEqual(found) || holders.Values.Distinct().Count() != 1)
            throw new Xunit.Sdk.XunitException($"«{taskName}» of case {c.Number} should be in the kartables of {string.Join(", ", expected)}, but it is in: "
                + (found.Count == 0 ? "nobody's" : string.Join(", ", found)) + $" (open: {await OpenTasks(c)})");
        return holders.Values.First();
    }

    /// <summary>No demo account has an open task named so in this case.</summary>
    public async Task ExpectNoTask(ScenarioCase c, string taskName)
    {
        var holders = await Holders(c, taskName);
        if (holders.Count > 0) throw new Xunit.Sdk.XunitException($"«{taskName}» of case {c.Number} is already open for {string.Join(", ", holders.Keys)}");
    }

    private async Task<string> OpenTasks(ScenarioCase c)
    {
        var open = await app.Database.Db.Query<(string Name, string? Assignee)>("""
            select t.name, u.username::text from bpm.tasks t left join iam.users u on u.id = t.assignee_id
            where t.instance_id = @id and t.status = 'open' order by t.created_at, t.id
            """, new { id = c.Id });
        var list = open.Select(t => $"«{t.Name}» → {t.Assignee ?? "queue"}").ToList();
        return list.Count == 0 ? "none" : string.Join("، ", list);
    }

    /// <summary>A task's page as <paramref name="username"/> sees it (GET /api/tasks/{id}: the task, its form with the step's
    /// field states, the case's data as that person reads it).</summary>
    public async Task<JsonNode> TaskPage(string username, Guid taskId) => await (await As(username)).GetJson($"/api/tasks/{taskId}");

    // ------------------------------------------------------------------------------------------ completing
    /// <summary>Completes a task as <paramref name="username"/> (POST /api/tasks/{id}/complete).</summary>
    public async Task Complete(string username, Guid taskId, string? outcome = null, object? data = null, string? comment = null)
    {
        var r = await TryComplete(username, taskId, outcome, data, comment);
        if (!r.IsSuccessStatusCode)
            throw new Xunit.Sdk.XunitException($"{username} could not complete task {taskId}: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
    }

    /// <summary>Tries to complete a task and returns the answer (for refusals).</summary>
    public async Task<HttpResponseMessage> TryComplete(string username, Guid taskId, string? outcome = null, object? data = null, string? comment = null) =>
        await (await As(username)).PostAsJsonAsync($"/api/tasks/{taskId}/complete", new { outcome, data, comment });

    /// <summary>One step of a presentation: the task is in exactly <paramref name="username"/>'s kartable, and they complete it.</summary>
    public async Task Step(ScenarioCase c, string taskName, string username, string? outcome = null, object? data = null, string? comment = null) =>
        await Complete(username, await ExpectTask(c, taskName, username), outcome, data, comment);

    // ------------------------------------------------------------------------------------------ ends
    /// <summary>The case page (GET /api/instances/{id}) as the demo administrator.</summary>
    public async Task<JsonNode> CasePage(ScenarioCase c) => await (await As(DemoSeeder.AdminUsername)).GetJson($"/api/instances/{c.Id}");

    /// <summary>The case has ended at the end event named <paramref name="endName"/>.</summary>
    public async Task ExpectEnd(ScenarioCase c, string endName)
    {
        var instance = (await CasePage(c))["instance"]!;
        var status = instance["status"]!.GetValue<string>();
        var end = instance["endReason"]?.GetValue<string>();
        if (status != "completed" || end != endName)
            throw new Xunit.Sdk.XunitException($"case {c.Number} should have ended at «{endName}» but is {status} ({end ?? "-"}); open: {await OpenTasks(c)}");
    }

    /// <summary>The process notifications (a «notification» step) a person got about the case, newest first: their titles
    /// (GET /api/notifications).</summary>
    public async Task<IReadOnlyList<string>> Notifications(string username, ScenarioCase c)
    {
        var page = await (await As(username)).GetJson("/api/notifications?limit=200");
        return [.. page["items"]!.AsArray()
            .Where(n => n!["kind"]?.GetValue<string>() == "process.notification" && n["link"]?.GetValue<string>() == $"/instances/{c.Id}")
            .Select(n => n!["title"]!.GetValue<string>())];
    }

    /// <summary>The person got a process notification about the case (whose title contains <paramref name="titlePart"/>).</summary>
    public async Task ExpectNotified(string username, ScenarioCase c, string? titlePart = null)
    {
        var titles = await Notifications(username, c);
        if (!titles.Any(t => titlePart is null || t.Contains(titlePart, StringComparison.Ordinal)))
            throw new Xunit.Sdk.XunitException($"{username} got no notification about case {c.Number}{(titlePart is null ? "" : $" saying «{titlePart}»")}: "
                + (titles.Count == 0 ? "none" : string.Join(" | ", titles)));
    }

    /// <summary>The case's variables as the administrator reads them.</summary>
    public async Task<JsonObject> Variables(ScenarioCase c) => (await CasePage(c))["variables"]!.AsObject();
}
