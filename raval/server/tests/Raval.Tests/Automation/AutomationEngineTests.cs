using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Forms;
using Raval.Modules.Automation.Model;
using Raval.Tests.Bpm;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Automation.Rules;

namespace Raval.Tests.Automation;

/// <summary>Triggers, actions, chains and the outbox of automation rules, end to end on a real database.</summary>
public class AutomationEngineTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    private Task<AutomationWorld> World() => AutomationWorld.Of(app);

    private static string Str(JsonNode? n) => n?.GetValue<string>() ?? "";

    // ------------------------------------------------------------------------------------------ acceptance

    [DbFact]
    public async Task LargeLoanNeedsApprovalAndTheUnitManagerIsNotified()
    {
        // «وقتی مبلغ بیش از ۵ میلیارد ریال ثبت شد، وضعیت = نیاز به تأیید و به مدیر واحد اطلاع بده»
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "وام‌های بزرگ",
            trigger = new { type = "record.created" },
            condition = J("""{"field":"amount","op":"gt","value":5000000000}"""),
            actions = new object[]
            {
                new { type = "setField", field = "status", mode = "value", value = "needs_approval" },
                new { type = "notify", special = new[] { "unitManager" }, title = "وام {{$number}} نیاز به تأیید دارد", body = "مبلغ {{amount}} ریال برای {{customer}} — وضعیت: {{status}}" },
            },
        });
        var big = await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت آلفا", amount = 6_000_000_000, status = "registered" });
        var small = await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت بتا", amount = 1_000_000_000, status = "registered" });
        await app.Automate();

        Assert.Equal("needs_approval", Str((await app.Record(big))["status"]));
        Assert.Equal("registered", Str((await app.Record(small))["status"]));
        var runs = await app.Runs(rule);
        Assert.Equal(2, runs.Count);
        Assert.Equal("ok", runs.Single(r => r.RecordId == big).Status);
        var skipped = runs.Single(r => r.RecordId == small);
        Assert.Equal("skipped", skipped.Status);
        Assert.Equal(SkipCodes.Condition, skipped.SkipCode);

        var number = await app.Database.Db.Scalar<string>("select number from forms.records where id = @big", new { big });
        var notes = await app.Notifications(w.ManagerId, form);
        var n = Assert.Single(notes);
        Assert.Contains(number!, n.Title);
        Assert.Contains("۶٬۰۰۰٬۰۰۰٬۰۰۰", n.Body);
        Assert.Contains("نیاز به تأیید", n.Body);
        Assert.Equal($"/forms/{form}/records/{big}", n.Link);
        // the change is in the record's history, made by the rule's author
        var history = await app.Database.Db.Query<(string Action, Guid? By)>("select action, changed_by from forms.record_history where record_id = @big order by id", new { big });
        Assert.Equal(("update", (Guid?)w.DesignerId), history.Last());
    }

    // ------------------------------------------------------------------------------------------ triggers

    [DbFact]
    public async Task RunsOverARulesHourlyCapWaitInsteadOfBeingLostAndItsOwnerIsTold()
    {
        // a busy form: more new records in an hour than the rule may run for (the cap stops loops, not work)
        var w = await World();
        await app.Automation(s => s.MaxRunsPerRulePerHour = 5);
        try
        {
            var form = await w.Loan("capped");
            var rule = await Create(w.Designer, new
            {
                workspaceId = w.Workspace, formId = form, name = "ثبت در دفتر",
                trigger = new { type = "record.created" },
                actions = new object[] { new { type = "comment", body = "در دفتر ثبت شد." } },
            });
            var records = new List<Guid>();
            for (var i = 0; i < 8; i++) records.Add(await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری " + i, amount = 1000 + i }));
            await app.Automate();
            var runs = await app.Runs(rule);
            // every record has its run: five ran, three wait for the hour to have room
            Assert.Equal(records.Order(), runs.Select(r => r.RecordId).Order());
            Assert.Equal(5, runs.Count(r => r.Status == "ok"));
            var waiting = runs.Where(r => r.Status == "queued").ToList();
            Assert.Equal(3, waiting.Count);
            Assert.All(waiting, r => Assert.False(string.IsNullOrEmpty(r.Error))); // the run log says why
            // they wait in the rule's line, without a job, until the trailing hour has room
            Assert.Equal(0, await app.Count("select count(*) from core.jobs where kind = 'automation.run' and payload->>'runId' = any(@ids)",
                new { ids = waiting.Select(r => r.Id.ToString()).ToArray() }));
            // the rule's author hears about it once
            Assert.Equal(1, await app.Count("select count(*) from core.notifications where user_id = @u and kind = 'automation.rule_limit'", new { u = w.DesignerId }));
            // an hour later they run
            await app.Database.Db.Exec("update auto.runs set created_at = created_at - interval '61 minutes', run_at = run_at - interval '61 minutes' where rule_id = @rule",
                new { rule });
            await app.Automate();
            Assert.All(await app.Runs(rule), r => Assert.Equal("ok", r.Status));
            Assert.All(await app.Runs(rule), r => Assert.Null(r.Error));
        }
        finally { await app.Automation(s => s.MaxRunsPerRulePerHour = 1000); }
    }

    [DbFact]
    public async Task UpdatedTriggerHonoursFieldsPreviousValuesAndChanges()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "تغییر مبلغ",
            trigger = new { type = "record.updated", fields = new[] { "amount" } },
            condition = J("""{"all":[{"field":"changed.amount","op":"eq","value":true},{"field":"previous.amount","op":"lt","value":1000}]}"""),
            actions = new object[] { new { type = "comment", body = "مبلغ از {{previous.amount}} به {{amount}} رسید ({{$changed}})" } },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ج", amount = 500 });
        await app.Automate();
        Assert.Empty(await app.Runs(rule)); // creation is not an update

        await AutomationWorld.Update(w.Clerk, form, rec, new { note = "فقط یادداشت" });
        await app.Automate();
        Assert.Empty(await app.Runs(rule)); // another field

        await AutomationWorld.Update(w.Clerk, form, rec, new { amount = 1500 });
        await app.Automate();
        var run = Assert.Single(await app.Runs(rule));
        Assert.Equal("ok", run.Status);
        var body = await app.Database.Db.Scalar<string>("select body from forms.record_comments where record_id = @rec", new { rec });
        Assert.Equal("مبلغ از ۵۰۰ به ۱٬۵۰۰ رسید (مبلغ)", body);

        await AutomationWorld.Update(w.Clerk, form, rec, new { amount = 3000 });
        await app.Automate();
        Assert.Equal(SkipCodes.Condition, (await app.Runs(rule)).Last().SkipCode); // previous 1500 is not < 1000
    }

    [DbFact]
    public async Task StatusTriggersMatchFromAndTo()
    {
        var w = await World();
        var form = await w.Loan();
        var approved = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "تأیید",
            trigger = new { type = "record.status", field = "status", from = new[] { "registered" }, to = new[] { "approved" } },
            actions = new object[] { new { type = "setField", field = "note", mode = "template", template = "تأیید شد: {{previous.status}} ← {{status}}" } },
        });
        var archived = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "بایگانی",
            trigger = new { type = "record.status", field = "$status", to = new[] { "archived" } },
            actions = new object[] { new { type = "comment", body = "رکورد {{$number}} بایگانی شد." } },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "د", status = "registered" });
        await AutomationWorld.Update(w.Clerk, form, rec, new { status = "rejected" });
        await app.Automate();
        Assert.Empty(await app.Runs(approved)); // registered → rejected

        await AutomationWorld.Update(w.Clerk, form, rec, new { status = "registered" });
        await AutomationWorld.Update(w.Clerk, form, rec, new { status = "approved" });
        await app.Automate();
        Assert.Equal("ok", Assert.Single(await app.Runs(approved)).Status);
        Assert.Equal("تأیید شد: ثبت‌شده ← تأییدشده", Str((await app.Record(rec))["note"]));

        Assert.Empty(await app.Runs(archived));
        await AutomationWorld.Update(w.Clerk, form, rec, new { }, status: "archived");
        await app.Automate();
        Assert.Equal("ok", Assert.Single(await app.Runs(archived)).Status);
        Assert.Equal(1, await app.Count("select count(*) from forms.record_comments where record_id = @rec", new { rec }));
    }

    [DbFact]
    public async Task AMoveToTheCurrentVersionIsAnUpdateOfTheFieldsItGivesValues()
    {
        var w = await World();
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"move_{Guid.NewGuid().ToString("N")[..8]}", """
            {"components":[{"type":"text","key":"customer","label":"مشتری"},{"type":"text","key":"phone","label":"تلفن"},
              {"type":"text","key":"memo","label":"یادداشت"}]}
            """);
        var mapped = await AutomationWorld.Record(w.Clerk, form, new { customer = "الف", phone = "02188776655" });
        var dropped = await AutomationWorld.Record(w.Clerk, form, new { customer = "ب", memo = "فقط در نسخهٔ ۱" });
        var given = await AutomationWorld.Record(w.Clerk, form, new { customer = "ج" });
        var secret = await AutomationWorld.Record(w.Clerk, form, new { customer = "د" });
        // version 2 renames the phone and drops the memo, and adds a stage and a risk the rules' author does not see
        var rev = (await w.Admin.GetJson($"/api/forms/{form}"))["draftRev"]!.GetValue<int>();
        await w.Admin.PutJson($"/api/forms/{form}", new
        {
            schema = J($$$"""
                {"components":[{"type":"text","key":"customer","label":"مشتری"},{"type":"text","key":"tel","label":"شمارهٔ تماس"},
                  {"type":"select","key":"stage","label":"مرحله","options":[{"value":"new","label":"تازه"},{"value":"done","label":"انجام‌شده"}]},
                  {"type":"text","key":"risk","label":"ریسک","access":{"hiddenFor":[{"type":"user","id":"{{{w.DesignerId}}}"}]}}]}
                """),
            rev,
        });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { });
        var any = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "هر تغییر", trigger = new { type = "record.updated" },
            actions = new object[] { new { type = "comment", body = "تغییر: {{$changed}}" } },
        });
        var onTel = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "شمارهٔ تازه", trigger = new { type = "record.updated", fields = new[] { "tel" } },
            actions = new object[] { new { type = "comment", body = "شماره: {{tel}}" } },
        });
        var onStage = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "مرحلهٔ تازه", trigger = new { type = "record.status", field = "stage", to = new[] { "new" } },
            actions = new object[] { new { type = "comment", body = "مرحله: {{stage}}" } },
        });
        await app.Automate();

        foreach (var (record, body) in new (Guid, object)[]
                 {
                     (mapped, new { mapping = new[] { new { from = "phone", to = "tel" } } }), (dropped, new { }), (given, new { values = new { stage = "new" } }),
                     (secret, new { values = new { risk = "زیاد" } }),
                 })
        {
            var moved = await w.Clerk.PostAsJsonAsync($"/api/forms/{form}/records/{record}/upgrade", body);
            Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync());
        }
        await app.Automate();

        // each move is told to the rules once, as a change of the fields it gave values (a value it only dropped is no field
        // of the current version: the record's history keeps it); one that changed only a field hidden from the author is,
        // as they may know the record, no change at all
        var runs = await app.Runs(any);
        Assert.Equal(new[] { mapped, given }.Order(), runs.Where(r => r.Status == "ok").Select(r => r.RecordId).Order());
        Assert.Equal(SkipCodes.NoAccess, Assert.Single(runs, r => r.Status != "ok").SkipCode);
        Assert.Equal(secret, Assert.Single(runs, r => r.Status != "ok").RecordId);
        Assert.Equal(mapped, Assert.Single(await app.Runs(onTel)).RecordId);
        Assert.Equal(given, Assert.Single(await app.Runs(onStage)).RecordId);
        Assert.Equal("تغییر: شمارهٔ تماس، نسخهٔ فرم", await app.Database.Db.Scalar<string>(
            "select body from forms.record_comments where record_id = @mapped and body like 'تغییر:%'", new { mapped }));
    }

    [DbFact]
    public async Task CommentTriggerReactsToPeopleNotToItsOwnComments()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "نظر فوری",
            trigger = new { type = "record.commented" },
            condition = J("""{"field":"$comment","op":"contains","value":"فوری"}"""),
            actions = new object[]
            {
                new { type = "notify", special = new[] { "owner" }, title = "نظر فوری روی {{$number}}", body = "{{$actor}}: {{$comment}}" },
                new { type = "comment", body = "پیگیری فوری ثبت شد ({{$comment}})" },
            },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ه" });
        await AutomationWorld.Comment(w.Manager, form, rec, "این مورد فوری است");
        await app.Automate();
        var run = Assert.Single(await app.Runs(rule)); // its own comment (with «فوری») did not start it again
        Assert.Equal("ok", run.Status);
        var n = Assert.Single(await app.Notifications(w.ClerkId, form));
        Assert.Equal("مدیر شعبه: این مورد فوری است", n.Body);
        Assert.Equal(2, await app.Count("select count(*) from forms.record_comments where record_id = @rec", new { rec }));

        await AutomationWorld.Comment(w.Manager, form, rec, "یادداشت عادی");
        await app.Automate();
        Assert.Equal(SkipCodes.Condition, (await app.Runs(rule)).Last().SkipCode);

        // an internal comment starts no rule: its actions (a notification to the owner, a public comment) would carry its
        // text to people who may not read it
        await w.Manager.PostJson($"/api/forms/{form}/records/{rec}/comments", new { body = "داخلی: فوری", visibility = "internal" });
        await app.Automate();
        Assert.Equal(2, (await app.Runs(rule)).Count);
        Assert.Single(await app.Notifications(w.ClerkId, form));
    }

    [DbFact]
    public async Task ScheduleRunsOverMatchingRecordsAndMovesToTheNextDay()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "سررسید گذشته",
            trigger = new { type = "schedule", schedule = new { frequency = "daily", time = "08:30" } },
            condition = J("""{"all":[{"field":"due","op":"lt","value":"1404/01/01"},{"field":"status","op":"ne","value":"rejected"}]}"""),
            actions = new object[]
            {
                new { type = "setField", field = "note", mode = "value", value = "سررسید گذشته است" },
                new { type = "setField", field = "$status", value = "archived" },
            },
        });
        var next = await app.Database.Db.Scalar<DateTime>("select next_run_at from auto.rules where id = @rule", new { rule });
        Assert.True(next > DateTime.UtcNow);
        var overdue = await AutomationWorld.Record(w.Clerk, form, new { customer = "و", due = "2020-03-01", status = "registered" });
        var future = await AutomationWorld.Record(w.Clerk, form, new { customer = "ز", due = "2099-03-01", status = "registered" });
        var closed = await AutomationWorld.Record(w.Clerk, form, new { customer = "ح", due = "2020-03-01", status = "rejected" });

        Assert.Equal(0, await app.Schedule()); // not yet time
        await app.Database.Db.Exec("update auto.rules set next_run_at = now() - interval '1 minute' where id = @rule", new { rule });
        Assert.Equal(1, await app.Schedule());
        Assert.Equal(0, await app.Schedule()); // the occurrence is done
        await app.RunJobs();
        Assert.Equal("سررسید گذشته است", Str((await app.Record(overdue))["note"]));
        Assert.Equal("archived", (await app.RecordMeta(overdue)).Status);
        Assert.Null((await app.Record(future))["note"]);
        Assert.Equal("submitted", (await app.RecordMeta(future)).Status);
        Assert.Null((await app.Record(closed))["note"]);
        var after = await app.Database.Db.Scalar<DateTime>("select next_run_at from auto.rules where id = @rule", new { rule });
        Assert.True(after > DateTime.UtcNow && after < DateTime.UtcNow.AddDays(1.01));
        Assert.Equal("ok", Assert.Single(await app.Runs(rule)).Status);
    }

    [Fact]
    public void ScheduleTimesAreTehranTimes()
    {
        var daily = new ScheduleDef("daily", new TimeOnly(8, 30), []);
        // 2026-12-01 04:00 UTC = 07:30 Tehran → today 08:30 Tehran = 05:00 UTC
        Assert.Equal(new DateTime(2026, 12, 1, 5, 0, 0, DateTimeKind.Utc), Raval.Modules.Automation.Services.ScheduleCalc.Next(daily, new DateTime(2026, 12, 1, 4, 0, 0, DateTimeKind.Utc)));
        // just after it: tomorrow
        Assert.Equal(new DateTime(2026, 12, 2, 5, 0, 0, DateTimeKind.Utc), Raval.Modules.Automation.Services.ScheduleCalc.Next(daily, new DateTime(2026, 12, 1, 5, 0, 0, DateTimeKind.Utc)));
        // weekly on Saturday (0): 2026-12-01 is a Tuesday → Saturday 2026-12-05
        var weekly = new ScheduleDef("weekly", new TimeOnly(9, 0), [0]);
        Assert.Equal(new DateTime(2026, 12, 5, 5, 30, 0, DateTimeKind.Utc), Raval.Modules.Automation.Services.ScheduleCalc.Next(weekly, new DateTime(2026, 12, 1, 4, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("شنبه ساعت ۰۹:۰۰", Raval.Modules.Automation.Services.ScheduleCalc.Describe(weekly));
    }

    [DbFact]
    public async Task ManualButtonRunsForPeopleWhoMayEditTheRecord()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ارجاع به خودم",
            trigger = new { type = "manual", label = "ارجاع به من" },
            actions = new object[] { new { type = "setField", field = "reviewer", mode = "field", source = "$actor" } },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ط" });
        var buttons = (await w.Clerk.GetJson($"/api/automation/records/{rec}/manual")).AsArray();
        Assert.Equal("ارجاع به من", Str(Assert.Single(buttons)!["label"]));
        Assert.Empty((await w.Manager.GetJson($"/api/automation/records/{rec}/manual")).AsArray()); // reads, may not edit
        Assert.Equal(404, await w.Outsider.GetAsync($"/api/automation/records/{rec}/manual").Status());
        Assert.Equal(403, await w.Manager.PostAsJsonAsync($"/api/automation/rules/{rule}/run", new { recordId = rec }).Status());
        Assert.Equal(404, await w.Outsider.PostAsJsonAsync($"/api/automation/rules/{rule}/run", new { recordId = rec }).Status());

        var started = await w.Clerk.PostJson($"/api/automation/rules/{rule}/run", new { recordId = rec });
        Assert.True(started["queued"]!.GetValue<bool>());
        await app.RunJobs();
        Assert.Equal(w.ClerkId.ToString(), Str((await app.Record(rec))["reviewer"]!["id"]));
        var run = Assert.Single(await app.Runs(rule));
        Assert.Equal("ok", run.Status);
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'automation.rule_triggered' and object_id = @id", new { id = rule.ToString() }));
    }

    [DbFact]
    public async Task DraftsAreCreatedWhenSubmitted()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ثبت",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "comment", body = "ثبت شد" } },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ی" }, status: "draft");
        await app.Automate();
        Assert.Empty(await app.Runs(rule));
        await AutomationWorld.Update(w.Clerk, form, rec, new { customer = "ی", amount = 10 }, status: "submitted");
        await app.Automate();
        Assert.Equal("ok", Assert.Single(await app.Runs(rule)).Status);
    }

    [DbFact]
    public async Task WorkspaceRulesCoverEveryFormOfTheWorkspace()
    {
        var w = await World();
        var f1 = await w.Loan();
        var f2 = await w.Log();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, name = "همهٔ فرم‌ها",
            trigger = new { type = "record.created" },
            condition = J("""{"field":"$createdBy","op":"isMe"}"""),
            actions = new object[] { new { type = "comment", body = "در «{{$form}}» ثبت شد" } },
        });
        var r1 = await AutomationWorld.Record(w.Designer, f1, new { customer = "ک" });
        var r2 = await AutomationWorld.Record(w.Designer, f2, new { title = "ل" });
        var r3 = await AutomationWorld.Record(w.Clerk, f2, new { title = "م" }); // not created by the author (user.* = the rule's identity)
        await app.Automate();
        var runs = await app.Runs(rule);
        Assert.Equal(new[] { "ok", "ok" }, runs.Where(r => r.RecordId != r3).Select(r => r.Status));
        Assert.Equal(SkipCodes.Condition, runs.Single(r => r.RecordId == r3).SkipCode);
        Assert.Contains("ثبت شد", await app.Database.Db.Scalar<string>("select body from forms.record_comments where record_id = @r2", new { r2 }));
        _ = r1;
    }

    // ------------------------------------------------------------------------------------------ actions

    [DbFact]
    public async Task ProcessRecordWebhookAndOwnerActions()
    {
        var w = await World();
        await app.AllowHosts("hooks.bank.local");
        var form = await w.Loan();
        var log = await w.Log();
        var processKey = "loanp" + Guid.NewGuid().ToString("N")[..6];
        await app.WithScope(async sp =>
        {
            var defs = sp.GetRequiredService<Raval.Modules.Bpm.Api.ProcessDefinitions>();
            var who = AutomationWorld.Ctx(w.AdminId, "a_admin", admin: true);
            var id = await defs.Create(who, new Raval.Modules.Bpm.Api.ProcessInput(w.Workspace, processKey, "بررسی وام", null, null, null, null), default);
            await defs.Publish(who, id, new Raval.Modules.Bpm.Api.PublishInput(
                B.Doc($$"""{{B.Start()}}{{B.User("review", B.UserTask(w.ManagerId))}}{{B.End()}}{{B.Flows("start", "review", "end")}}"""), "test"), default);
            return id;
        });
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "همه‌کاره",
            trigger = new { type = "record.created" },
            actions = new object[]
            {
                new { type = "startProcess", processKey, businessKey = "{{$number}}", mapping = new object[]
                {
                    new { target = "amount", mode = "field", source = "amount" },
                    new { target = "customer", mode = "field", source = "customer" },
                } },
                new { type = "createRecord", formId = log, mapping = new object[]
                {
                    new { target = "title", mode = "template", template = "وام {{customer}}" },
                    new { target = "amount", mode = "field", source = "amount" },
                    new { target = "source", mode = "value", value = "automation" },
                } },
                new { type = "webhook", url = "https://hooks.bank.local/loans", headers = new Dictionary<string, string> { ["X-Source"] = "raval" },
                    secretHeader = new { name = "Authorization", value = "Bearer s3cret" } },
                new { type = "setOwner", source = "user", user = new { id = w.ManagerId } },
            },
        });
        app.Webhooks.Clear();
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت آلفا", amount = 6_000_000_000, nationalCode = "0499370899" });
        await app.Automate();
        var run = Assert.Single(await app.Runs(rule));
        Assert.True(run.Status == "ok", run.Error + " " + run.Actions.ToJsonString());

        var number = await app.Database.Db.Scalar<string>("select number from forms.records where id = @rec", new { rec });
        var inst = (await app.Database.Db.Row(
            "select i.business_key, i.variables, i.initiator_id from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @processKey", new { processKey }))!;
        Assert.Equal(number, Str(inst["businessKey"]));
        Assert.Equal(6_000_000_000, inst["variables"]!["amount"]!.GetValue<long>());
        Assert.Equal(w.DesignerId.ToString(), Str(inst["initiatorId"]));

        var created = await app.Database.Db.One<JsonObject>("select data from forms.records where form_id = @log", new { log });
        Assert.Equal("وام شرکت آلفا", Str(created!["title"]));
        Assert.Equal("automation", Str(created["source"]));

        var hook = Assert.Single(app.Webhooks.Requests);
        Assert.Equal("https://hooks.bank.local/loans", hook.Url);
        Assert.Equal("Bearer s3cret", hook.Headers["Authorization"]);
        Assert.Equal("raval", hook.Headers["X-Source"]);
        Assert.Equal(run.Id.ToString(), hook.Headers["X-Raval-Delivery"]);
        var payload = JsonNode.Parse(hook.Body)!;
        Assert.Equal(6_000_000_000, payload["record"]!["data"]!["amount"]!.GetValue<long>());
        Assert.DoesNotContain("nationalCode", hook.Body);
        Assert.DoesNotContain("0499370899", hook.Body);

        Assert.Equal(w.ManagerId, (await app.RecordMeta(rec)).Owner);
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'record.owner_changed' and object_id = @id", new { id = rec.ToString() }));
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'automation.webhook_sent' and object_id = @id", new { id = rule.ToString() }));

        // the secret never leaves the server and is stored encrypted
        var detail = await w.Designer.GetJson($"/api/automation/rules/{rule}");
        Assert.Equal("••••••••", Str(detail["actions"]![2]!["secretHeader"]!["value"]));
        Assert.StartsWith("v1:", await app.Database.Db.Scalar<string>("select actions -> 2 -> 'secretHeader' ->> 'value' from auto.rules where id = @rule", new { rule }));
        // saving it back with the mask keeps the secret
        await w.Designer.PutJson($"/api/automation/rules/{rule}", new
        {
            name = "همه‌کاره", trigger = detail["trigger"], actions = detail["actions"], version = detail["version"]!.GetValue<int>(),
        });
        app.Webhooks.Clear();
        await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت بتا", amount = 10 });
        await app.Automate();
        Assert.Equal("Bearer s3cret", Assert.Single(app.Webhooks.Requests).Headers["Authorization"]);
    }

    [DbFact]
    public async Task ExpressionsAndTemplatesSeeTheRunsOwnChanges()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "محاسبه",
            trigger = new { type = "record.created" },
            actions = new object[]
            {
                new { type = "setField", field = "counter", mode = "expression", expression = "round(amount / 1000)" },
                new { type = "setField", field = "note", mode = "template", template = "شمارنده {{counter}} برای {{customer}}" },
                new { type = "comment", body = "کد ملی {{nationalCode}}" },
            },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ن", amount = 12_000, nationalCode = "0499370899" });
        await app.Automate();
        Assert.Equal("ok", Assert.Single(await app.Runs(rule)).Status);
        var data = await app.Record(rec);
        Assert.Equal(12, data["counter"]!.GetValue<long>());
        Assert.Equal("شمارنده ۱۲ برای ن", Str(data["note"]));
        // one save for both fields: one history row by the rule
        Assert.Equal(1, await app.Count("select count(*) from forms.record_history where record_id = @rec and action = 'update'", new { rec }));
        // sensitive values are masked in templates (isolated left-to-right in texts people read)
        Assert.Equal("کد ملی \u2066••••0899\u2069", await app.Database.Db.Scalar<string>("select body from forms.record_comments where record_id = @rec", new { rec }));
    }

    [DbFact]
    public async Task AFailingActionRollsBackTheRecordActionsAndSaysWhy()
    {
        var w = await World();
        var form = await w.Loan();
        var log = await w.Log();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ناقص",
            trigger = new { type = "record.created" },
            actions = new object[]
            {
                new { type = "setField", field = "note", mode = "value", value = "باید برگردد" },
                new { type = "comment", body = "باید برگردد" },
                new { type = "createRecord", formId = log, mapping = new object[] { new { target = "source", mode = "value", value = "x" } } }, // title is required
            },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "س" });
        await app.Automate();
        var run = Assert.Single(await app.Runs(rule));
        Assert.Equal("failed", run.Status);
        Assert.Contains("عنوان", run.Error);
        Assert.Equal(new[] { "rolledBack", "rolledBack", "failed" }, run.Actions.Select(a => Str(a!["status"])));
        Assert.Null((await app.Record(rec))["note"]);
        Assert.Equal(0, await app.Count("select count(*) from forms.record_comments where record_id = @rec", new { rec }));
        Assert.Equal(0, await app.Count("select count(*) from forms.records where form_id = @log", new { log }));
    }

    // ------------------------------------------------------------------------------------------ loops, limits, outbox

    [DbFact]
    public async Task ARuleThatSetsTheFieldItWatchesDoesNotLoop()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "شمارش",
            trigger = new { type = "record.updated", fields = new[] { "counter" } },
            actions = new object[] { new { type = "setField", field = "counter", mode = "expression", expression = "counter + 1" } },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ع", counter = 0 });
        await AutomationWorld.Update(w.Clerk, form, rec, new { counter = 1 });
        await app.Automate();
        Assert.Equal(2, (await app.Record(rec))["counter"]!.GetValue<long>());
        Assert.Single(await app.Runs(rule));
        Assert.Equal(1, await app.Count("select count(*) from auto.produced p join auto.runs r on r.id = p.run_id where r.rule_id = @rule", new { rule }));
    }

    [DbFact]
    public async Task ChainsOfRulesStopAtDepthThree()
    {
        var w = await World();
        var form = await w.Loan();
        var p = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "پ",
            trigger = new { type = "record.updated", fields = new[] { "note" } },
            actions = new object[] { new { type = "setField", field = "counter", mode = "expression", expression = "(counter || 0) + 1" } },
        });
        var q = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ق",
            trigger = new { type = "record.updated", fields = new[] { "counter" } },
            actions = new object[] { new { type = "setField", field = "note", mode = "template", template = "دور {{counter}}" } },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ف" });
        await AutomationWorld.Update(w.Clerk, form, rec, new { note = "شروع" });
        await app.Automate();
        var pr = await app.Runs(p);
        var qr = await app.Runs(q);
        Assert.Equal(new[] { (1, "ok"), (3, "ok") }, pr.Select(r => (r.Depth, r.Status)));
        Assert.Equal(new[] { (2, "ok"), (4, "skipped") }, qr.Select(r => (r.Depth, r.Status)));
        Assert.Equal(SkipCodes.Depth, qr[1].SkipCode);
        Assert.Contains("چرخه", qr[1].Error);
        Assert.Equal(2, (await app.Record(rec))["counter"]!.GetValue<long>());
    }

    [DbFact]
    public async Task RunsPerRecordPerHourAreLimited()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "سقف", rateLimit = 2,
            trigger = new { type = "record.updated" },
            actions = new object[] { new { type = "comment", body = "تغییر" } },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ص" });
        for (var i = 1; i <= 4; i++)
        {
            await AutomationWorld.Update(w.Clerk, form, rec, new { counter = i });
            await app.Automate();
        }
        var runs = await app.Runs(rule);
        Assert.Equal(new[] { "ok", "ok", "skipped" }, runs.Select(r => r.Status)); // the fourth event is passed over silently
        Assert.Equal(SkipCodes.RateLimit, runs[2].SkipCode);
    }

    [DbFact]
    public async Task AnEventRunsARuleOnceEvenIfTheOutboxIsReadTwice()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "یک بار",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "comment", body = "یک بار" } },
        });
        var cursor = await app.Database.Db.Scalar<long>("select history_id from auto.cursor");
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ق" });
        await app.Dispatch();
        Assert.Single(await app.Runs(rule));
        // the cursor goes back (a restored backup, a second server): the same events are read again
        await app.Database.Db.Exec("update auto.cursor set history_id = @cursor, gap_at = null, gap_xmax = null", new { cursor });
        await Task.WhenAll(app.Dispatch(), app.Dispatch());
        await app.Dispatch();
        Assert.Single(await app.Runs(rule));
        Assert.Equal(1, await app.Count("select count(*) from core.jobs where kind = 'automation.run' and payload ->> 'runId' = @id",
            new { id = (await app.Runs(rule))[0].Id.ToString() }));
        await app.RunJobs();
        Assert.Equal(1, await app.Count("select count(*) from forms.record_comments where record_id = @rec", new { rec }));
    }

    [DbFact]
    public async Task TheOutboxWaitsForOpenTransactionsAndSkipsRolledBackOnes()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ترتیب",
            trigger = new { type = "record.updated" },
            actions = new object[] { new { type = "comment", body = "دیده شد" } },
        });
        var r1 = await AutomationWorld.Record(w.Clerk, form, new { customer = "۱" });
        var r2 = await AutomationWorld.Record(w.Clerk, form, new { customer = "۲" });
        await app.Automate();
        var records = app.Services.GetRequiredService<IFormRecords>();
        var version = await app.Database.Db.Scalar<int>("select form_version from forms.records where id = @r1", new { r1 });
        var clerk = AutomationWorld.Ctx(w.ClerkId, "a_clerk");

        // a transaction takes a history id and stays open; a later one commits first
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await using var tx = await c.BeginTransactionAsync();
            await records.Save(tx, clerk, form, version, r1, new JsonObject { ["note"] = "دیر" }, new RecordSaveOptions());
            await AutomationWorld.Update(w.Clerk, form, r2, new { note = "زود" });
            for (var i = 0; i < 3; i++)
            {
                await app.Dispatch();
                await app.RunJobs();
            }
            Assert.Empty(await app.Runs(rule)); // r2's event waits behind the open one
            await tx.CommitAsync();
        }
        await app.Automate();
        Assert.Equal(new[] { r1, r2 }.Order(), (await app.Runs(rule)).Select(r => r.RecordId).Order());

        // a rolled-back transaction leaves a gap for good: it is skipped once every transaction of that moment has ended
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await using var tx = await c.BeginTransactionAsync();
            await records.Save(tx, clerk, form, version, r1, new JsonObject { ["note"] = "هرگز" }, new RecordSaveOptions());
            await tx.RollbackAsync();
        }
        await AutomationWorld.Update(w.Clerk, form, r2, new { note = "پس از گپ" });
        for (var i = 0; i < 50 && (await app.Runs(rule)).Count < 3; i++)
        {
            await app.Automate();
            await Task.Delay(100);
        }
        var runs = await app.Runs(rule);
        Assert.Equal(3, runs.Count);
        Assert.Equal(r2, runs[2].RecordId);
    }

    [DbFact]
    public async Task DisabledRulesAndDeletedRecordsAreSkipped()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "خاموش",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "comment", body = "x" } },
        });
        await w.Designer.PostJson($"/api/automation/rules/{rule}/enabled", new { enabled = false });
        await AutomationWorld.Record(w.Clerk, form, new { customer = "ر" });
        await app.Automate();
        Assert.Empty(await app.Runs(rule));

        await w.Designer.PostJson($"/api/automation/rules/{rule}/enabled", new { enabled = true });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ش" });
        await app.Dispatch(); // queued …
        var del = await w.Clerk.DeleteAsync($"/api/forms/{form}/records/{rec}");
        Assert.True(del.IsSuccessStatusCode, await del.Content.ReadAsStringAsync());
        await app.RunJobs(); // … and the record is gone when it runs
        var run = Assert.Single(await app.Runs(rule));
        Assert.Equal(SkipCodes.Deleted, run.SkipCode);

        // a rule switched off between queueing and running does nothing either
        var rec2 = await AutomationWorld.Record(w.Clerk, form, new { customer = "ت" });
        await app.Dispatch();
        await w.Designer.PostJson($"/api/automation/rules/{rule}/enabled", new { enabled = false });
        await app.RunJobs();
        Assert.Equal(SkipCodes.Disabled, (await app.Runs(rule)).Single(r => r.RecordId == rec2).SkipCode);
        Assert.Equal(0, await app.Count("select count(*) from forms.record_comments where record_id = @rec2", new { rec2 }));
    }
}
