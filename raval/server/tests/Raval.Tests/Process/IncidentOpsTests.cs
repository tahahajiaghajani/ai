using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Jobs;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// Operating failures across cases: the incidents list trimmed to the cases a person monitors, with its filters; bulk retry
/// and cancel with a result per incident, each audited; the incident filter of the case list; and the notice to the
/// process's monitors when incidents are raised (at most once every half hour per process, each incident once).
/// </summary>
public class IncidentOpsTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string Uniq(string p) => p + "_" + Guid.NewGuid().ToString("N")[..6];

    /// <summary>A process whose script fails until the case's «ready» is set: a case started without it waits as an incident.</summary>
    private async Task<ProcessRow> FailingProcess(Guid worker) => await app.Deploy(B.Doc($$"""
        {{B.Start()}}{{B.Script("inquiry", "if (!vars.ready) throw new Error('سامانهٔ استعلام پاسخ نداد'); vars.done = true;")}}
        {{B.User("s", B.UserTask(worker))}}{{B.End()}}{{B.Flows("start", "inquiry", "s", "end")}}
        """));

    private async Task<Guid> IncidentOf(Guid instanceId) =>
        await app.Database.Db.Scalar<Guid>("select id from bpm.incidents where instance_id = @instanceId and resolved_at is null", new { instanceId });

    private static List<Guid> Ids(JsonNode list) => list["items"]!.AsArray().Select(x => x!["id"]!.GetValue<Guid>()).ToList();

    [DbFact]
    public async Task TheIncidentsListIsTrimmedToTheCasesAPersonMonitorsAndFilters()
    {
        var worker = await app.CreateUser(Uniq("inc_w"));
        var initName = Uniq("inc_init");
        var init = await app.CreateUser(initName);
        var monName = Uniq("inc_mon");
        var mon = await app.CreateUser(monName);
        var rowName = Uniq("inc_row");
        var row = await app.CreateUser(rowName);
        var mgrName = Uniq("inc_mgr");
        var mgr = await app.CreateUser(mgrName);
        var p = await FailingProcess(worker);
        var other = await FailingProcess(worker);
        await app.Grant(p.SecurableId, "user", mon, BuiltinLevels.Monitor.Id);
        await app.Grant(p.SecurableId, "user", row, BuiltinLevels.Monitor.Id, JsonNode.Parse("""{"field":"branch","op":"eq","value":"tehran"}"""));
        await app.Grant(p.SecurableId, "user", mgr, BuiltinLevels.FullControl.Id);
        var tehran = await app.Start(p, init, new { branch = "tehran" });
        var shiraz = await app.Start(p, init, new { branch = "shiraz" });
        var fine = await app.Start(p, init, new { branch = "tehran", ready = true });
        var elsewhere = await app.Start(other, init, new { branch = "tehran" });
        var (incT, incS, incO) = (await IncidentOf(tehran.InstanceId), await IncidentOf(shiraz.InstanceId), await IncidentOf(elsewhere.InstanceId));
        Assert.Empty(await app.Incidents(fine.InstanceId));

        var monC = await app.Login(monName);
        var list = await monC.GetJson("/api/incidents");
        Assert.Equal(new[] { incS, incT }.OrderBy(x => x), Ids(list).OrderBy(x => x)); // not the other process's
        var first = list["items"]!.AsArray().Single(x => x!["id"]!.GetValue<Guid>() == incT)!;
        Assert.Equal(tehran.Number, first["number"]!.GetValue<string>());
        Assert.Equal(p.Name, first["processName"]!.GetValue<string>());
        Assert.Equal("inquiry", first["nodeId"]!.GetValue<string>());
        Assert.Contains("سامانهٔ استعلام پاسخ نداد", first["error"]!.GetValue<string>());
        Assert.False(first["canManage"]!.GetValue<bool>());
        var kind = first["kind"]!.GetValue<string>();
        // the filters offer what the person's open incidents have
        var facets = list["facets"]!;
        Assert.Equal(2, facets["processes"]!.AsArray().Single(x => x!["id"]!.GetValue<Guid>() == p.Id)!["count"]!.GetValue<long>());
        Assert.DoesNotContain(facets["processes"]!.AsArray(), x => x!["id"]!.GetValue<Guid>() == other.Id);
        Assert.Empty(facets["nodes"]!.AsArray()); // the steps of a chosen process only
        Assert.Contains(facets["kinds"]!.AsArray(), x => x!["kind"]!.GetValue<string>() == kind);
        var ofProcess = await monC.GetJson($"/api/incidents?processId={p.Id}");
        Assert.Equal("inquiry", Assert.Single(ofProcess["facets"]!["nodes"]!.AsArray())!["nodeId"]!.GetValue<string>());

        // a row-filtered monitor sees the Tehran case's; a manager may act on them; taking part in a case is not monitoring it
        Assert.Equal([incT], Ids(await (await app.Login(rowName)).GetJson("/api/incidents")));
        var mgrList = await (await app.Login(mgrName)).GetJson($"/api/incidents?processId={p.Id}");
        Assert.All(mgrList["items"]!.AsArray(), x => Assert.True(x!["canManage"]!.GetValue<bool>()));
        Assert.Empty(Ids(await (await app.Login(initName)).GetJson("/api/incidents")));

        // filters: step, kind, age, search
        Assert.Equal(2, Ids(await monC.GetJson($"/api/incidents?processId={p.Id}&nodeId=inquiry&kind={kind}")).Count);
        Assert.Empty(Ids(await monC.GetJson($"/api/incidents?nodeId=nowhere")));
        Assert.Empty(Ids(await monC.GetJson($"/api/incidents?kind=decision")));
        await app.Database.Db.Exec("update bpm.incidents set created_at = now() - interval '3 days' where id = @incS", new { incS });
        Assert.Equal([incS], Ids(await monC.GetJson("/api/incidents?olderThanHours=24")));
        Assert.Equal([incT], Ids(await monC.GetJson($"/api/incidents?q={Uri.EscapeDataString(tehran.Number!)}")));
        Assert.Equal(HttpStatusCode.BadRequest, (await monC.GetAsync("/api/incidents?status=nope")).StatusCode);

        // the case list keeps the cases with an unresolved incident
        var cases = await monC.GetJson($"/api/instances?processId={p.Id}&incidents=true");
        Assert.Equal(new[] { tehran.InstanceId, shiraz.InstanceId }.OrderBy(x => x), Ids(cases).OrderBy(x => x));
        Assert.Equal(3, (await monC.GetJson($"/api/instances?processId={p.Id}"))["total"]!.GetValue<long>());

        // a resolved incident leaves the open list for the resolved one
        await app.Engine(e => e.SetVariables(ProcessTestApp.Ctx(mgr), tehran.InstanceId, new JsonObject { ["ready"] = true }, null, default));
        await app.Engine(e => e.RetryIncidents(ProcessTestApp.Ctx(mgr), tehran.InstanceId, incT, default));
        Assert.Equal([incS], Ids(await monC.GetJson($"/api/incidents?processId={p.Id}")));
        var resolved = await monC.GetJson($"/api/incidents?processId={p.Id}&status=resolved");
        Assert.Equal([incT], Ids(resolved));
        Assert.NotNull(resolved["items"]![0]!["resolvedAt"]);
        Assert.Equal([shiraz.InstanceId], Ids(await monC.GetJson($"/api/instances?processId={p.Id}&incidents=true")));
        // the other process's incident is its monitors' (here a system administrator's) alone
        Assert.DoesNotContain(incO, Ids(await monC.GetJson("/api/incidents?status=all")));

        // the filters keep offering a chosen process's step with nothing under the status filter, and the other processes
        var third = await FailingProcess(worker);
        await app.Grant(third.SecurableId, "user", mon, BuiltinLevels.Monitor.Id);
        await app.Start(third, init, new { branch = "tehran" });
        var offered = (await monC.GetJson($"/api/incidents?processId={p.Id}&nodeId=inquiry&status=resolved"))["facets"]!;
        long Count(JsonNode facet, string key, string value) =>
            facet.AsArray().Single(x => x![key]!.ToString() == value)!["count"]!.GetValue<long>();
        Assert.Equal(1, Count(offered["processes"]!, "id", p.Id.ToString()));
        Assert.Equal(0, Count(offered["processes"]!, "id", third.Id.ToString()));
        Assert.Equal(1, Count(offered["nodes"]!, "nodeId", "inquiry"));
        Assert.DoesNotContain(offered["processes"]!.AsArray(), x => x!["id"]!.GetValue<Guid>() == other.Id);
        await app.Engine(e => e.SetVariables(ProcessTestApp.Ctx(mgr), shiraz.InstanceId, new JsonObject { ["ready"] = true }, null, default));
        await app.Engine(e => e.RetryIncidents(ProcessTestApp.Ctx(mgr), shiraz.InstanceId, incS, default));
        var none = await monC.GetJson($"/api/incidents?processId={p.Id}&nodeId=inquiry");
        Assert.Empty(Ids(none));
        Assert.Equal(0, Count(none["facets"]!["processes"]!, "id", p.Id.ToString()));
        Assert.Equal(1, Count(none["facets"]!["processes"]!, "id", third.Id.ToString()));
        Assert.Equal(0, Count(none["facets"]!["nodes"]!, "nodeId", "inquiry"));
    }

    [DbFact]
    public async Task BulkRetryAndCancelActOnEachIncidentWithAResultAndAnAudit()
    {
        var worker = await app.CreateUser(Uniq("bulk_w"));
        var init = await app.CreateUser(Uniq("bulk_init"));
        var monName = Uniq("bulk_mon");
        var mon = await app.CreateUser(monName);
        var mgrName = Uniq("bulk_mgr");
        var mgr = await app.CreateUser(mgrName);
        var p = await FailingProcess(worker);
        await app.Grant(p.SecurableId, "user", mon, BuiltinLevels.Monitor.Id);
        await app.Grant(p.SecurableId, "user", mgr, BuiltinLevels.FullControl.Id);
        var a = await app.Start(p, init);
        var b = await app.Start(p, init);
        var (incA, incB) = (await IncidentOf(a.InstanceId), await IncidentOf(b.InstanceId));

        // a monitor may look but not act: a result per incident, nothing changes
        var monC = await app.Login(monName);
        var refused = await monC.PostJson("/api/incidents/retry", new { ids = new[] { incA, Guid.NewGuid() } });
        Assert.Equal(0, refused["done"]!.GetValue<int>());
        Assert.Equal("forbidden", refused["results"]![0]!["code"]!.GetValue<string>());
        Assert.Equal("مدیریت پرونده‌های این فرایند در اختیار شما نیست.", refused["results"]![0]!["error"]!.GetValue<string>());
        Assert.Equal("not_found", refused["results"]![1]!["code"]!.GetValue<string>());
        Assert.Equal(2, (await app.Incidents(a.InstanceId)).Count + (await app.Incidents(b.InstanceId)).Count);

        // the manager retries both: the case whose data was fixed goes on, the other fails again (a new incident)
        await app.Engine(e => e.SetVariables(ProcessTestApp.Ctx(mgr), a.InstanceId, new JsonObject { ["ready"] = true }, null, default));
        var mgrC = await app.Login(mgrName);
        var retried = await mgrC.PostJson("/api/incidents/retry", new { ids = new[] { incA, incB } });
        Assert.Equal(2, retried["done"]!.GetValue<int>());
        Assert.NotNull(await app.OneTask(a.InstanceId, "s"));
        var again = await IncidentOf(b.InstanceId);
        Assert.NotEqual(incB, again);
        // an incident already resolved is said so
        var stale = await mgrC.PostJson("/api/incidents/retry", new { ids = new[] { incA } });
        Assert.False(stale["results"]![0]!["ok"]!.GetValue<bool>());
        Assert.Equal("رخداد پیدا نشد یا پیش‌تر برطرف شده است.", stale["results"]![0]!["error"]!.GetValue<string>());

        // cancel: the case of each incident, once per case
        var c = await app.Start(p, init);
        var incC = await IncidentOf(c.InstanceId);
        var cancelled = await mgrC.PostJson("/api/incidents/cancel", new { ids = new[] { again, incC }, reason = "سامانهٔ استعلام از کار افتاده است" });
        Assert.Equal(2, cancelled["done"]!.GetValue<int>());
        Assert.Equal("cancelled", (await app.Instance(b.InstanceId)).Status);
        Assert.Equal("cancelled", (await app.Instance(c.InstanceId)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await mgrC.PostAsJsonAsync("/api/incidents/cancel", new { ids = Array.Empty<Guid>() })).StatusCode);
        // cases are not cancelled in bulk without a reason
        var d = await app.Start(p, init);
        var noReason = await mgrC.PostAsJsonAsync("/api/incidents/cancel", new { ids = new[] { await IncidentOf(d.InstanceId) }, reason = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        Assert.NotEqual("cancelled", (await app.Instance(d.InstanceId)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await mgrC.PostAsJsonAsync("/api/incidents/retry", new { ids = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()) })).StatusCode);

        // audited: each retry and cancel by the engine, and each bulk action as a whole
        Task<long> Count(string action, Guid user) =>
            app.Database.Db.Scalar<long>("select count(*) from core.audit_log where action = @action and actor_id = @user", new { action, user });
        Assert.Equal(3, await Count("process.incidents_bulk", mgr)); // two retries and a cancel (the refused requests are 400s)
        Assert.Equal(1, await Count("process.incidents_bulk", mon));
        Assert.Equal(2, await Count("process.incident_retried", mgr)); // incA and incB; the stale one found nothing to retry
        Assert.Equal(0, await Count("process.incident_retried", mon));
        Assert.Equal(2, await Count("process.instance_cancelled", mgr));
        var bulk = await app.Database.Db.Scalar<string>("""
            select details::text from core.audit_log where action = 'process.incidents_bulk' and actor_id = @mgr and details->>'action' = 'cancel'
            """, new { mgr });
        var details = JsonNode.Parse(bulk!)!;
        Assert.Equal(2, details["done"]!.GetValue<int>());
        Assert.Equal("سامانهٔ استعلام از کار افتاده است", details["reason"]!.GetValue<string>());
    }

    /// <summary>
    /// A bulk cancel acts for incidents still unresolved, as the retry does: a selection gone stale — another operator fixed
    /// the case and retried it, the case went on — never cancels the case, and an incident of a case that failed again is
    /// acted on though the case's earlier one, selected with it, is refused.
    /// </summary>
    [DbFact]
    public async Task ABulkCancelNeverCancelsACaseWhoseSelectedIncidentWasResolved()
    {
        var worker = await app.CreateUser(Uniq("stl_w"));
        var init = await app.CreateUser(Uniq("stl_init"));
        var mgrName = Uniq("stl_mgr");
        var mgr = await app.CreateUser(mgrName);
        var op = await app.CreateUser(Uniq("stl_op"));
        var p = await FailingProcess(worker);
        await app.Grant(p.SecurableId, "user", mgr, BuiltinLevels.FullControl.Id);
        await app.Grant(p.SecurableId, "user", op, BuiltinLevels.FullControl.Id);
        var mgrC = await app.Login(mgrName);
        const string reason = "سامانهٔ استعلام از کار افتاده است";

        // the manager's list shows the incident; meanwhile another operator fixes the case's data and retries it: it goes on
        var a = await app.Start(p, init);
        var incA = await IncidentOf(a.InstanceId);
        Assert.Contains(incA, Ids(await mgrC.GetJson("/api/incidents")));
        await app.Engine(e => e.SetVariables(ProcessTestApp.Ctx(op), a.InstanceId, new JsonObject { ["ready"] = true }, null, default));
        await app.Engine(e => e.RetryIncidents(ProcessTestApp.Ctx(op), a.InstanceId, incA, default));
        var stale = await mgrC.PostJson("/api/incidents/cancel", new { ids = new[] { incA }, reason });
        Assert.Equal(0, stale["done"]!.GetValue<int>());
        Assert.Equal("not_found", stale["results"]![0]!["code"]!.GetValue<string>());
        Assert.Equal("رخداد پیدا نشد یا پیش‌تر برطرف شده است.", stale["results"]![0]!["error"]!.GetValue<string>());
        Assert.Equal("active", (await app.Instance(a.InstanceId)).Status);
        Assert.NotNull(await app.OneTask(a.InstanceId, "s"));

        // retried without a fix, a case failed again: its earlier incident is refused, the new one cancels the case
        var b = await app.Start(p, init);
        var first = await IncidentOf(b.InstanceId);
        await app.Engine(e => e.RetryIncidents(ProcessTestApp.Ctx(op), b.InstanceId, first, default));
        var again = await IncidentOf(b.InstanceId);
        Assert.NotEqual(first, again);
        var both = await mgrC.PostJson("/api/incidents/cancel", new { ids = new[] { first, again }, reason });
        Assert.Equal(1, both["done"]!.GetValue<int>());
        Assert.False(both["results"]![0]!["ok"]!.GetValue<bool>());
        Assert.True(both["results"]![1]!["ok"]!.GetValue<bool>());
        Assert.Equal("cancelled", (await app.Instance(b.InstanceId)).Status);
    }

    [DbFact]
    public async Task MonitorsAreToldOfNewIncidentsAtMostOnceEveryHalfHourPerProcess()
    {
        var worker = await app.CreateUser(Uniq("ntc_w"));
        var init = await app.CreateUser(Uniq("ntc_init"));
        var mon = await app.CreateUser(Uniq("ntc_mon"));
        var row = await app.CreateUser(Uniq("ntc_row"));
        var stranger = await app.CreateUser(Uniq("ntc_x"));
        var p = await FailingProcess(worker);
        await app.Grant(p.SecurableId, "user", mon, BuiltinLevels.Monitor.Id);
        await app.Grant(p.SecurableId, "user", row, BuiltinLevels.Monitor.Id, JsonNode.Parse("""{"field":"branch","op":"eq","value":"tehran"}"""));
        async Task<List<(string Title, string Body, string Link)>> Notices(Guid user) =>
            (await app.Database.Db.Query<(string, string, string)>("select title, body, link from core.notifications where user_id = @user and kind = 'process.incident' order by created_at, id",
                new { user })).ToList();

        var tehran = await app.Start(p, init, new { branch = "tehran" });
        await app.RunJobs();
        var told = Assert.Single(await Notices(mon));
        Assert.Equal($"خطا در فرایند {p.Name}", told.Title);
        Assert.Equal($"/cases/incidents?process={p.Id}", told.Link);
        Assert.Contains(ProcessText.Case(tehran.Number), told.Body);
        Assert.DoesNotContain("سامانهٔ استعلام", told.Body); // no error text in a notice (it may go out by email or SMS)
        Assert.Single(await Notices(row));
        Assert.Empty(await Notices(stranger));

        // a second incident within the half hour waits for it; then only who may see that case hears of it
        var shiraz = await app.Start(p, init, new { branch = "shiraz" });
        await app.RunJobs();
        Assert.Single(await Notices(mon));
        await app.RunJobs(TimeSpan.FromMinutes(31));
        var notices = await Notices(mon);
        Assert.Equal(2, notices.Count);
        Assert.Contains(ProcessText.Case(shiraz.Number), notices[1].Body);
        Assert.StartsWith("۱ خطای تازه", notices[1].Body);
        Assert.Single(await Notices(row));
        // each incident is told once
        Assert.Equal(0L, await app.Database.Db.Scalar<long>("""
            select count(*) from bpm.incidents x join bpm.instances i on i.id = x.instance_id where i.process_id = @pid and x.noticed_at is null
            """, new { pid = p.Id }));
        await app.RunJobs(TimeSpan.FromMinutes(31));
        Assert.Equal(2, (await Notices(mon)).Count);
    }

    /// <summary>
    /// The usual bank set-up: each branch's monitor is granted Monitor on the process for their own branch's cases, the head
    /// office's team for every case. The notice is limited to <see cref="IncidentNoticeJob.MaxRecipients"/> people after
    /// weighing who monitors the failed case, not before: the case's branch monitor is told however many other branches'
    /// monitors there are, and before the head office's team when more than that many monitor it.
    /// </summary>
    [DbFact]
    public async Task TheBranchMonitorOfTheCaseIsToldHoweverManyOtherMonitorsTheProcessHas()
    {
        var worker = await app.CreateUser(Uniq("n50_w"));
        var init = await app.CreateUser(Uniq("n50_init"));
        var p = await FailingProcess(worker);
        // people who never sign in here: no password to hash
        async Task<Guid> Person(string name)
        {
            var id = Guid.CreateVersion7();
            var username = Uniq(name);
            await app.Database.Db.Exec("insert into iam.users (id, username, display_name, status, email) values (@id, @username, @username, 'active', @email)",
                new { id, username, email = username + "@bank.test" });
            return id;
        }
        var others = new List<Guid>();
        for (var i = 0; i < 55; i++)
        {
            var other = await Person($"n50_b{i}");
            others.Add(other);
            await app.Grant(p.SecurableId, "user", other, BuiltinLevels.Monitor.Id, JsonNode.Parse($$"""{"field":"branch","op":"eq","value":"b{{i}}"}"""));
        }
        var tehran = await Person("n50_teh");
        await app.Grant(p.SecurableId, "user", tehran, BuiltinLevels.Monitor.Id, JsonNode.Parse("""{"field":"branch","op":"eq","value":"tehran"}"""));
        Task<long> Told(Guid user) => app.Database.Db.Scalar<long>("select count(*) from core.notifications where user_id = @user and kind = 'process.incident'", new { user });
        Task<long> Notices() => app.Database.Db.Scalar<long>("select count(*) from core.notifications where kind = 'process.incident' and data->>'processId' = @pid", new { pid = p.Id.ToString() });

        await app.Start(p, init, new { branch = "tehran" });
        await app.RunJobs();
        Assert.Equal(1L, await Told(tehran));
        Assert.Equal(1L, await Notices());

        // the head office's team monitors every case: with the branch's monitor, more than one notice may go to
        var hq = new List<Guid>();
        for (var i = 0; i < IncidentNoticeJob.MaxRecipients; i++) hq.Add(await Person($"n50_hq{i}"));
        await app.Grant(p.SecurableId, "group", await app.CreateGroup(Uniq("n50_hq"), [.. hq]), BuiltinLevels.Monitor.Id);
        await app.Start(p, init, new { branch = "tehran" });
        await app.RunJobs(TimeSpan.FromMinutes(31));
        Assert.Equal(2L, await Told(tehran));
        Assert.Equal(1L + IncidentNoticeJob.MaxRecipients, await Notices());
        foreach (var other in others) Assert.Equal(0L, await Told(other));
    }

    [DbFact]
    public async Task AnIncidentWhoseNoticeWasNotQueuedIsToldByTheSweep()
    {
        var worker = await app.CreateUser(Uniq("swp_w"));
        var init = await app.CreateUser(Uniq("swp_init"));
        var mon = await app.CreateUser(Uniq("swp_mon"));
        var p = await FailingProcess(worker);
        await app.Grant(p.SecurableId, "user", mon, BuiltinLevels.Monitor.Id);
        Task<long> Told() => app.Database.Db.Scalar<long>("select count(*) from core.notifications where user_id = @mon and kind = 'process.incident'", new { mon });
        Task<long> Queued() => app.Database.Db.Scalar<long>("""
            select count(*) from core.jobs where kind = @kind and status = 'queued' and payload->>'processId' = @pid
            """, new { kind = EngineRun.IncidentNoticeKind, pid = p.Id.ToString() });
        async Task Sweep()
        {
            await using var scope = app.Services.CreateAsyncScope();
            var sweep = scope.ServiceProvider.GetRequiredService<IncidentNoticeSweepJob>();
            await sweep.Handle(new JobContext
            {
                Id = Guid.CreateVersion7(), Kind = sweep.Kind, Lane = sweep.Lane, Payload = [], Attempt = 1, MaxAttempts = 1, Services = scope.ServiceProvider,
            }, default);
        }

        await app.Start(p, init, new { });
        // as if the incident was raised while its process's notice job was finishing: no notice job is queued for it
        Assert.Equal(1L, await Queued());
        await app.Database.Db.Exec("""
            update core.jobs set status = 'cancelled', finished_at = now() where kind = @kind and status = 'queued' and payload->>'processId' = @pid
            """, new { kind = EngineRun.IncidentNoticeKind, pid = p.Id.ToString() });
        await app.RunJobs();
        Assert.Equal(0L, await Told());

        await Sweep();
        Assert.Equal(1L, await Queued());
        await Sweep(); // the queued one is reused
        Assert.Equal(1L, await Queued());
        await app.RunJobs();
        Assert.Equal(1L, await Told());
        // a told incident is not queued again
        await Sweep();
        Assert.Equal(0L, await Queued());
    }
}
