using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;
using SlaRiskAlertJob = Raval.Modules.Analytics.SlaRiskAlertJob;

namespace Raval.Tests.Bpm;

/// <summary>
/// The SLA-breach risk where the work is done: the tag on each open task of the kartable and on the task page, the
/// high-risk filter and the sort by risk, the notice to the holder and their manager the first time a task turns
/// high-risk, and the analytics risk list with the case and its holder.
/// </summary>
public class KartableRiskTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string Uniq(string p) => p + "_" + Guid.NewGuid().ToString("N")[..6];
    private static UserContext Ctx(Guid id) => ProcessTestApp.Ctx(id);
    private Task<T> Q<T>(Func<ProcessQueries, Task<T>> f) => app.WithScope(sp => f(sp.GetRequiredService<ProcessQueries>()));

    // a Saturday, in office hours (07:30–15:30): with no history the risk reads by how much of the working budget is left
    private void Freeze() => app.FreezeAt(new DateTime(2026, 12, 5, 10, 0, 0));

    private async Task<(ProcessRow Process, Func<TimeSpan?, int, Task<(Guid Task, Guid Instance)>> Open)> Setup(Guid holder, Guid initiator)
    {
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s", B.UserTask(holder), "بررسی اعتبار")}}{{B.End()}}{{B.Flows("start", "s", "end")}}"""));
        async Task<(Guid, Guid)> Open(TimeSpan? due, int priority)
        {
            var r = await app.Start(p, initiator);
            var t = await app.OneTask(r.InstanceId, "s");
            await app.Database.Db.Exec("update bpm.tasks set due_at = @due, priority = priority + @priority where id = @id",
                new { id = t.Id, due = due is { } d ? app.Clock.UtcNow + d : (DateTime?)null, priority });
            return (t.Id, r.InstanceId);
        }
        return (p, Open);
    }

    private async Task<List<JsonObject>> Folder(Guid user, string? risk = null, string? sort = null, string folder = "current") =>
        [.. ((Paged<JsonObject>)await Q(q => q.Kartable(Ctx(user), new KartableQuery(folder, null, null, null, null, null, Risk: risk, Sort: sort), default))).Items];

    [DbFact]
    public async Task TheKartableAndTheTaskPageShowTheRiskAndFilterAndSortByIt()
    {
        Freeze();
        var clerk = await app.CreateUser(Uniq("rk_clerk"));
        var init = await app.CreateUser(Uniq("rk_init"));
        var (_, open) = await Setup(clerk, init);
        var far = (await open(TimeSpan.FromDays(10), 10)).Task;    // first in the folder's own order (priority), low risk
        var soon = (await open(TimeSpan.FromMinutes(5), 0)).Task;   // high: hardly any of the working budget is left
        var near = (await open(TimeSpan.FromMinutes(15), 0)).Task;  // medium
        var late = (await open(TimeSpan.FromMinutes(-30), 0)).Task; // past its due time
        var none = (await open(null, 0)).Task;                      // no due time

        var rows = await Folder(clerk);
        Assert.Equal(far, rows[0]["id"]!.GetValue<Guid>());
        string Level(List<JsonObject> list, Guid id) => list.Single(x => x["id"]!.GetValue<Guid>() == id)["risk"]!["level"]!.GetValue<string>();
        Assert.Equal("low", Level(rows, far));
        Assert.Equal("high", Level(rows, soon));
        Assert.Equal("medium", Level(rows, near));
        Assert.Equal("breached", Level(rows, late));
        Assert.Equal("none", Level(rows, none));
        var tag = rows.Single(x => x["id"]!.GetValue<Guid>() == soon)["risk"]!;
        Assert.Equal("ریسک زیاد", tag["levelLabel"]!.GetValue<string>());
        Assert.Equal("heuristic", tag["basis"]!.GetValue<string>());
        Assert.InRange(tag["risk"]!.GetValue<double>(), 0.6, 1);
        Assert.Equal(app.Clock.UtcNow.AddMinutes(5), tag["dueAt"]!.GetValue<DateTime>(), TimeSpan.FromSeconds(1));
        Assert.Null(tag["samples"]); // the history's size is for monitors

        // the high-risk filter keeps the tasks predicted to miss their due time (or past it), in the folder's order
        var high = (Paged<JsonObject>)await Q(q => q.Kartable(Ctx(clerk), new KartableQuery("current", null, null, null, null, null, Risk: "high"), default));
        Assert.Equal(2, high.Total);
        Assert.Equal([late, soon], high.Items.Select(x => x["id"]!.GetValue<Guid>()));
        Assert.All(high.Items, x => Assert.NotNull(x["risk"]));
        // the sort by risk: past due first, then the likeliest; a task without a due time last
        Assert.Equal([late, soon, near, far, none], (await Folder(clerk, sort: "risk")).Select(x => x["id"]!.GetValue<Guid>()));
        // paged after the sort
        var second = (Paged<JsonObject>)await Q(q => q.Kartable(Ctx(clerk), new KartableQuery("current", null, null, null, null, null, Page: 2, PageSize: 2, Sort: "risk"), default));
        Assert.Equal(5, second.Total);
        Assert.Equal([near, far], second.Items.Select(x => x["id"]!.GetValue<Guid>()));

        // the task page carries the same tag
        var page = KartableTests.J(await Q(q => q.TaskDetail(Ctx(clerk), soon, default)));
        Assert.Equal("high", page["risk"]!["level"]!.GetValue<string>());
        Assert.Equal("heuristic", page["risk"]!["basis"]!.GetValue<string>());
        // a done task has none; nor has the done folder
        await app.Complete(clerk, far);
        Assert.Null(KartableTests.J(await Q(q => q.TaskDetail(Ctx(clerk), far, default)))["risk"]);
        Assert.All(await Folder(clerk, folder: "done"), x => Assert.Null(x["risk"]));
        Assert.DoesNotContain(far, (await Folder(clerk, risk: "high")).Select(x => x["id"]!.GetValue<Guid>()));
    }

    [DbFact]
    public async Task TheRiskIsUnderThePersonsScope()
    {
        Freeze();
        var clerk = await app.CreateUser(Uniq("rk_scope"));
        var init = await app.CreateUser(Uniq("rk_scope_init"));
        var stranger = await app.CreateUser(Uniq("rk_stranger"));
        var (_, open) = await Setup(clerk, init);
        var soon = (await open(TimeSpan.FromMinutes(5), 0)).Task;
        // someone who may not see the task gets no answer for it, even when asking by its id
        var risks = await app.WithScope(sp => sp.GetRequiredService<ITaskRisks>().Of(Ctx(stranger), [soon], default));
        Assert.Empty(risks);
        Assert.Equal("high", (await app.WithScope(sp => sp.GetRequiredService<ITaskRisks>().Of(Ctx(clerk), [soon], default)))[soon].Level);
        // the stranger's kartable filtered by risk is empty, not an error
        Assert.Empty(await Folder(stranger, risk: "high"));
    }

    private async Task<JsonObject> RunAlerts() => (JsonObject)(await app.WithScope(async sp =>
    {
        var outcome = await sp.GetRequiredService<SlaRiskAlertJob>().Handle(new JobContext
        {
            Id = Guid.CreateVersion7(), Kind = SlaRiskAlertJob.KindName, Lane = Lanes.Reports, Payload = [], Attempt = 1, MaxAttempts = 3, Services = sp,
        }, default);
        Assert.Equal(JobOutcomeKind.Done, outcome.Kind);
        return outcome.Result!;
    }));

    private async Task<List<(string Title, string? Body, string? Link, Guid TaskId)>> Notices(Guid user) =>
        (await app.Database.Db.Query<(string, string?, string?, Guid)>("""
            select title, body, link, (data->>'taskId')::uuid from core.notifications where user_id = @user and kind = 'task.sla_risk' order by created_at, id
            """, new { user })).ToList();

    [DbFact]
    public async Task TheHolderAndTheirManagerAreToldOnceWhenATaskTurnsHighRisk()
    {
        Freeze();
        var bossName = Uniq("rk_boss");
        var boss = await app.CreateUser(bossName);
        var clerk = await app.CreateUser(Uniq("rk_holder"), managerId: boss, displayName: "کارمند شعبه");
        var init = await app.CreateUser(Uniq("rk_hinit"));
        var (p, open) = await Setup(clerk, init);
        var (first, firstCase) = await open(TimeSpan.FromMinutes(5), 0);
        var calm = (await open(TimeSpan.FromDays(10), 0)).Task;
        var late = (await open(TimeSpan.FromMinutes(-30), 0)).Task;

        await RunAlerts();
        var told = await Notices(clerk);
        var notice = Assert.Single(told); // not the calm task, nor the one already past its due time (the SLA warnings tell of that)
        Assert.Equal(first, notice.TaskId);
        Assert.Equal($"/tasks/{first}", notice.Link);
        Assert.Equal("احتمال گذشتن از مهلت: بررسی اعتبار", notice.Title);
        var number = (await app.Instance(firstCase)).Number;
        Assert.Contains(ProcessText.Case(number), notice.Body);
        Assert.Contains("احتمال گذشتن از مهلت ", notice.Body);
        Assert.Contains("٪", notice.Body);
        // the manager may not read the case: no notice reveals it to them
        Assert.Empty(await Notices(boss));
        var alert = await app.Database.Db.One<(Guid Holder, Guid? Manager)>("select holder_id, manager_id from bpm.task_risk_alerts where task_id = @first", new { first });
        Assert.Equal(clerk, alert.Holder);
        Assert.Null(alert.Manager);

        // once the manager monitors the process, the next task that turns high-risk is told to them as well
        await app.Grant(p.SecurableId, "user", boss, BuiltinLevels.Monitor.Id);
        var (second, secondCase) = await open(TimeSpan.FromMinutes(5), 0);
        await RunAlerts();
        Assert.Equal([first, second], (await Notices(clerk)).Select(x => x.TaskId));
        var bossNotice = Assert.Single(await Notices(boss));
        Assert.Equal(second, bossNotice.TaskId);
        Assert.Equal("کار کارمند شعبه احتمالاً از مهلت می‌گذرد: بررسی اعتبار", bossNotice.Title);

        // deduplicated: another run tells no one again
        var again = await RunAlerts();
        Assert.Equal(0, again["alerted"]!.GetValue<int>());
        Assert.Equal(2, (await Notices(clerk)).Count);
        Assert.Single(await Notices(boss));
        Assert.Equal(0L, await app.Database.Db.Scalar<long>("select count(*) from bpm.task_risk_alerts where task_id = any(@ids)", new { ids = new[] { calm, late } }));

        // the analytics risk list names the case and the holder, so a monitor can open the task
        var c = await app.Login(bossName);
        var list = (await c.GetJson($"/api/analytics/sla-risk/open?processId={p.Id}")).AsArray();
        var row = list.Single(x => x!["taskId"]!.GetValue<Guid>() == second)!;
        Assert.Equal((await app.Instance(secondCase)).Number, row["number"]!.GetValue<string>());
        Assert.Equal(secondCase, row["instanceId"]!.GetValue<Guid>());
        Assert.Equal("کارمند شعبه", row["holderName"]!.GetValue<string>());
        Assert.Equal("high", row["level"]!.GetValue<string>());
    }

    [DbFact]
    public async Task ThePersonAStepIsAboutIsNotToldAsTheHoldersManagerTheManagerAboveThemIs()
    {
        Freeze();
        var top = await app.CreateUser(Uniq("rk_top"));
        var staff = await app.CreateUser(Uniq("rk_staff"), managerId: top, displayName: "کارمند مورد بررسی");
        var report = await app.CreateUser(Uniq("rk_report"), managerId: staff, displayName: "همکار زیردست");
        // a step about the initiator (no person variable): to the manager of the initiator, who forwards it to someone who
        // reports to the initiator — the holder's manager is then the person the step is about, who reads the case as its initiator
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("s", new { assignment = new { rule = "initiatorManager", skipSubject = true } }, "بررسی اعتبار")}}{{B.End()}}{{B.Flows("start", "s", "end")}}
            """));
        var r = await app.Start(p, staff);
        var t = await app.OneTask(r.InstanceId, "s");
        Assert.Equal(top, t.AssigneeId);
        Assert.Equal([staff], t.Subjects);
        await app.Engine(e => e.Forward(Ctx(top), t.Id, new ForwardInput(report, "user", null), default));
        await app.Database.Db.Exec("update bpm.tasks set due_at = @due where id = @id", new { id = t.Id, due = app.Clock.UtcNow.AddMinutes(5) });

        await RunAlerts();
        Assert.Equal(t.Id, Assert.Single(await Notices(report)).TaskId);
        Assert.Empty(await Notices(staff));
        // the manager above them is told in their place (they hold the case's step before: they read it)
        var above = Assert.Single(await Notices(top));
        Assert.Equal(t.Id, above.TaskId);
        Assert.Equal("کار همکار زیردست احتمالاً از مهلت می‌گذرد: بررسی اعتبار", above.Title);
        var alert = await app.Database.Db.One<(Guid Holder, Guid? Manager)>("select holder_id, manager_id from bpm.task_risk_alerts where task_id = @id", new { id = t.Id });
        Assert.Equal(report, alert.Holder);
        Assert.Equal(top, alert.Manager);
    }

    [DbFact]
    public async Task ATaskWaitingInAQueueIsToldToWhoeverTakesIt()
    {
        Freeze();
        var a = await app.CreateUser(Uniq("rk_qa"));
        var b = await app.CreateUser(Uniq("rk_qb"));
        var init = await app.CreateUser(Uniq("rk_qinit"));
        var team = await app.CreateGroup(Uniq("rk_team"), a, b);
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s", new { assignment = B.ToGroup(team) }, "تأیید")}}{{B.End()}}{{B.Flows("start", "s", "end")}}"""));
        var r = await app.Start(p, init);
        var t = await app.OneTask(r.InstanceId, "s");
        Assert.Null(t.AssigneeId);
        await app.Database.Db.Exec("update bpm.tasks set due_at = @due where id = @id", new { id = t.Id, due = app.Clock.UtcNow.AddMinutes(5) });

        // the group folder shows the tag to everyone who may take it; nobody is told while no one holds it
        var group = (Paged<JsonObject>)await Q(q => q.Kartable(Ctx(a), new KartableQuery("group", null, null, null, null, null), default));
        Assert.Equal("high", group.Items.Single(x => x["id"]!.GetValue<Guid>() == t.Id)["risk"]!["level"]!.GetValue<string>());
        await RunAlerts();
        Assert.Empty(await Notices(a));
        Assert.Empty(await Notices(b));

        await app.Engine(e => e.Claim(Ctx(b), t.Id, default));
        await RunAlerts();
        Assert.Empty(await Notices(a));
        Assert.Equal(t.Id, Assert.Single(await Notices(b)).TaskId);
    }
}
