using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Forms;
using Raval.Modules.Automation.Model;
using Raval.Modules.Automation.Services;
using Raval.Tests.Bpm;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Automation.Rules;

namespace Raval.Tests.Automation;

/// <summary>Who may manage and read rules, what a rule may see and touch, validation when saved, webhooks and dry runs.</summary>
public class AutomationSecurityTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    private Task<AutomationWorld> World() => AutomationWorld.Of(app);

    private static string Str(JsonNode? n) => n?.GetValue<string>() ?? "";

    private static object Simple(Guid ws, Guid form, string name = "قاعده") => new
    {
        workspaceId = ws, formId = form, name,
        trigger = new { type = "record.created" },
        actions = new object[] { new { type = "comment", body = "ثبت شد" } },
    };

    private static async Task<JsonObject> Errors(HttpResponseMessage r)
    {
        Assert.Equal(422, (int)r.StatusCode);
        return (JsonNode.Parse(await r.Content.ReadAsStringAsync())!["errors"] as JsonObject)!;
    }

    private static string All(JsonObject errors) => string.Join(" | ", errors.SelectMany(e => e.Value!.AsArray().Select(x => x!.GetValue<string>())));

    // ------------------------------------------------------------------------------------------ managing rules

    [DbFact]
    public async Task ManagingRulesNeedsDesignAndReadingThemViewItems()
    {
        var w = await World();
        var form = await w.Loan();
        Assert.Equal(403, await Rules.TryCreate(w.Clerk, Simple(w.Workspace, form)).Status());   // contributes, does not design
        Assert.Equal(404, await Rules.TryCreate(w.Outsider, Simple(w.Workspace, form)).Status()); // does not even see the form
        var rule = await Create(w.Designer, Simple(w.Workspace, form, "قاعدهٔ طراح"));

        var asClerk = (await w.Clerk.GetJson($"/api/automation/rules?workspaceId={w.Workspace}")).AsArray();
        var seen = Assert.Single(asClerk, r => Str(r!["id"]) == rule.ToString())!;
        Assert.False(seen["permissions"]!["manage"]!.GetValue<bool>());
        Assert.True(seen["permissions"]!["viewRuns"]!.GetValue<bool>());
        Assert.Empty((await w.Outsider.GetJson($"/api/automation/rules?workspaceId={w.Workspace}")).AsArray());
        Assert.Equal(404, await w.Outsider.GetAsync($"/api/automation/rules/{rule}").Status());
        Assert.Equal(403, await w.Clerk.PostAsJsonAsync($"/api/automation/rules/{rule}/enabled", new { enabled = false }).Status());
        Assert.Equal(403, await w.Clerk.DeleteAsync($"/api/automation/rules/{rule}").Status());
        Assert.Equal(403, await w.Clerk.PostAsJsonAsync("/api/automation/dry-run", new { ruleId = rule, recordId = Guid.NewGuid() }).Status());

        // optimistic concurrency on the rule itself
        var detail = await w.Designer.GetJson($"/api/automation/rules/{rule}");
        var body = new { name = "نام تازه", trigger = detail["trigger"], actions = detail["actions"], version = detail["version"]!.GetValue<int>() };
        await w.Designer.PutJson($"/api/automation/rules/{rule}", body);
        Assert.Equal(409, await w.Designer.PutAsJsonAsync($"/api/automation/rules/{rule}", body).Status());

        await w.Designer.PostJson($"/api/automation/rules/{rule}/enabled", new { enabled = false });
        await w.Designer.DeleteAsync($"/api/automation/rules/{rule}");
        Assert.Equal(404, await w.Designer.GetAsync($"/api/automation/rules/{rule}").Status());
        var actions = (await app.Database.Db.Query<string>("select action from core.audit_log where object_id = @id order by id", new { id = rule.ToString() })).ToList();
        Assert.Equal(new[] { "automation.rule_created", "automation.rule_updated", "automation.rule_disabled", "automation.rule_deleted" }, actions);
    }

    [DbFact]
    public async Task TheLastEditorBecomesTheAuthorTheRuleRunsAs()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Admin, Simple(w.Workspace, form, "نوشتهٔ مدیر"));
        Assert.Equal(w.AdminId, await app.Database.Db.Scalar<Guid>("select owner_id from auto.rules where id = @rule", new { rule }));
        var detail = await w.Designer.GetJson($"/api/automation/rules/{rule}");
        await w.Designer.PutJson($"/api/automation/rules/{rule}", new { name = "ویرایش طراح", trigger = detail["trigger"], actions = detail["actions"] });
        Assert.Equal(w.DesignerId, await app.Database.Db.Scalar<Guid>("select owner_id from auto.rules where id = @rule", new { rule }));
    }

    [DbFact]
    public async Task OnlySystemAdministratorsRunRulesAsTheSystem()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = new
        {
            workspaceId = w.Workspace, formId = form, name = "سامانه", runAs = "system",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "comment", body = "x" } },
        };
        Assert.Contains("مدیر سامانه", All(await Errors(await Rules.TryCreate(w.Designer, rule))));
        var id = await Create(w.Admin, rule);
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "الف" });
        await app.Automate();
        Assert.Equal("ok", Assert.Single(await app.Runs(id)).Status);
        // the author is no longer an administrator: the rule does nothing and says why
        await app.Database.Db.Exec("update iam.users set is_system_admin = false where id = @id; delete from iam.role_assignments where principal_id = @id and securable_id = @root",
            new { id = w.AdminId, root = WellKnown.SystemSecurable });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        try
        {
            await AutomationWorld.Record(w.Clerk, form, new { customer = "ب" });
            await app.Automate();
            var last = (await app.Runs(id)).Last();
            Assert.Equal(SkipCodes.Identity, last.SkipCode);
            Assert.Contains("مدیر سامانه", last.Error);
        }
        finally
        {
            await app.Database.Db.Exec("""
                update iam.users set is_system_admin = true where id = @id;
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)
                """, new { id = w.AdminId, root = WellKnown.SystemSecurable, lvl = BuiltinLevels.SystemAdmin.Id });
            app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        }
        _ = rec;
    }

    // ------------------------------------------------------------------------------------------ what a rule may see and touch

    [DbFact]
    public async Task ARuleNeverActsOnRecordsItsAuthorCannotRead()
    {
        var w = await World();
        var form = await w.Loan();
        var formSecurable = await FormsKit.SecurableOf(w.Admin, form);
        var username = "a_bd_" + Guid.NewGuid().ToString("N")[..6];
        var branchDesignerId = await app.CreateUser(username, displayName: "طراح شعبه");
        var grant = await app.Grant(formSecurable, branchDesignerId, BuiltinLevels.Design.Id, """{"field":"branch","op":"eq","value":"A"}""");
        var branchDesigner = await app.Login(username);
        var rule = await Create(branchDesigner, new
        {
            workspaceId = w.Workspace, formId = form, name = "شعبهٔ الف",
            trigger = new { type = "record.created" },
            actions = new object[]
            {
                new { type = "setField", field = "note", mode = "value", value = "دیده شد" },
                new { type = "notify", special = new[] { "owner" }, title = "رکورد {{$number}} دیده شد" },
            },
        });
        var a = await AutomationWorld.Record(w.Clerk, form, new { customer = "شعبهٔ الف", branch = "A" });
        var b = await AutomationWorld.Record(w.Clerk, form, new { customer = "شعبهٔ ب", branch = "B" });
        await app.Automate();
        var runs = await app.Runs(rule);
        Assert.Equal("ok", runs.Single(r => r.RecordId == a).Status);
        var denied = runs.Single(r => r.RecordId == b);
        Assert.Equal(SkipCodes.NoAccess, denied.SkipCode);
        Assert.Contains("دسترسی ندارد", denied.Error);
        Assert.Equal("دیده شد", Str((await app.Record(a))["note"]));
        Assert.Null((await app.Record(b))["note"]);
        Assert.Single(await app.Notifications(w.ClerkId, form)); // about A only

        // the author loses the form altogether: nothing happens, and the log says why
        await app.Revoke(grant);
        var c = await AutomationWorld.Record(w.Clerk, form, new { customer = "پس از لغو", branch = "A" });
        await app.Automate();
        var last = (await app.Runs(rule)).Single(r => r.RecordId == c);
        Assert.Equal(SkipCodes.Identity, last.SkipCode);
        Assert.Null((await app.Record(c))["note"]);
    }

    [DbFact]
    public async Task NotificationsReachOnlyPeopleWhoMayReadTheRecord()
    {
        var w = await World();
        var form = await w.Loan();
        var group = await app.CreateGroup("گروه اعلان " + Guid.NewGuid().ToString("N")[..4], w.ManagerId, w.OutsiderId);
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "اعلان",
            trigger = new { type = "record.created" },
            actions = new object[]
            {
                new { type = "notify", users = new[] { new { id = w.OutsiderId } }, groups = new[] { new { id = group } }, fields = new[] { "reviewer" },
                    title = "{{customer}} — {{nationalCode}}", body = "{{$link}}" },
            },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری", nationalCode = "0499370899", reviewer = new { type = "user", id = w.ClerkId } });
        await app.Automate();
        var run = Assert.Single(await app.Runs(rule));
        Assert.Equal("ok", run.Status);
        Assert.Contains("۱ نفر به رکورد دسترسی نداشتند", Str(run.Actions[0]!["message"])); // the outsider did not get it
        Assert.Empty(await app.Notifications(w.OutsiderId, form));
        var toManager = Assert.Single(await app.Notifications(w.ManagerId, form));
        Assert.Equal("مشتری — \u2066••••0899\u2069", toManager.Title); // sensitive values are masked in texts (isolated left-to-right)
        Assert.Equal($"/forms/{form}/records/{rec}", toManager.Body);
        Assert.Single(await app.Notifications(w.ClerkId, form)); // the reviewer field
    }

    [DbFact]
    public async Task TheRunLogIsTrimmedToRecordsThePersonMayRead()
    {
        var w = await World();
        var form = await w.Loan();
        var formSecurable = await FormsKit.SecurableOf(w.Admin, form);
        var username = "a_reader_" + Guid.NewGuid().ToString("N")[..6];
        var readerId = await app.CreateUser(username);
        await app.Grant(formSecurable, readerId, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"A"}""");
        var reader = await app.Login(username);
        var rule = await Create(w.Designer, Simple(w.Workspace, form, "گزارش"));
        var a = await AutomationWorld.Record(w.Clerk, form, new { customer = "الف", branch = "A" });
        var b = await AutomationWorld.Record(w.Clerk, form, new { customer = "ب", branch = "B" });
        await app.Automate();

        var all = await w.Designer.GetJson($"/api/automation/runs?ruleId={rule}");
        Assert.Equal(2, all["total"]!.GetValue<long>());
        var mine = await reader.GetJson($"/api/automation/runs?ruleId={rule}");
        Assert.Equal(1, mine["total"]!.GetValue<long>());
        Assert.Equal(a.ToString(), Str(mine["items"]![0]!["recordId"]));
        var runB = (await app.Runs(rule)).Single(r => r.RecordId == b).Id;
        Assert.Equal(404, await reader.GetAsync($"/api/automation/runs/{runB}").Status());
        Assert.Equal(404, await reader.GetAsync($"/api/automation/records/{b}/runs").Status());
        Assert.Single((await reader.GetJson($"/api/automation/records/{a}/runs")).AsArray());
        // counts in the rule list are trimmed too
        var listed = (await reader.GetJson($"/api/automation/rules?formId={form}")).AsArray().Single(r => Str(r!["id"]) == rule.ToString())!;
        Assert.Equal(0, listed["stats"]!["failures"]!.GetValue<long>());
        Assert.Equal(1, listed["stats"]!["runs24h"]!.GetValue<long>());
        Assert.Equal(404, await w.Outsider.GetAsync($"/api/automation/runs/{runB}").Status());
        Assert.Equal(0, (await w.Outsider.GetJson($"/api/automation/runs?workspaceId={w.Workspace}"))["total"]!.GetValue<long>());
    }

    // ------------------------------------------------------------------------------------------ webhooks

    [DbFact]
    public async Task WebhooksOnlyGoToAllowListedHosts()
    {
        var w = await World();
        var form = await w.Loan();
        object Hook(string url, string[]? fields = null) => new
        {
            workspaceId = w.Workspace, formId = form, name = "وب‌هوک",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "webhook", url, fields } },
        };
        await app.AllowHosts();
        Assert.Contains("هیچ میزبانی", All(await Errors(await Rules.TryCreate(w.Designer, Hook("https://hooks.bank.local/x")))));
        await app.AllowHosts("hooks.bank.local", "*.esb.bank.local");
        Assert.Contains("فهرست میزبان‌های مجاز", All(await Errors(await Rules.TryCreate(w.Designer, Hook("https://evil.example.com/x")))));
        Assert.Contains("معتبر نیست", All(await Errors(await Rules.TryCreate(w.Designer, Hook("ftp://hooks.bank.local/x")))));
        Assert.Contains("حساس", All(await Errors(await Rules.TryCreate(w.Designer, Hook("https://hooks.bank.local/x", ["customer", "nationalCode"])))));
        await Create(w.Designer, Hook("https://core.esb.bank.local/loans"));
        var rule = await Create(w.Designer, Hook("https://hooks.bank.local/loans", ["customer", "amount"]));

        // the allow-list changes after the rule was saved: checked again at run time, nothing is sent
        await app.AllowHosts("other.bank.local");
        app.Webhooks.Clear();
        await AutomationWorld.Record(w.Clerk, form, new { customer = "ق", amount = 5 });
        await app.Automate();
        var run = Assert.Single(await app.Runs(rule));
        Assert.Equal("failed", run.Status);
        Assert.Contains("فهرست میزبان‌های مجاز", run.Error);
        Assert.Empty(app.Webhooks.Requests);

        // a failing receiver is a failed run with its status
        await app.AllowHosts("hooks.bank.local");
        app.Webhooks.Status = System.Net.HttpStatusCode.BadGateway;
        await app.Automation(s => s.WebhookSigningSecret = "sign-me");
        try
        {
            await AutomationWorld.Record(w.Clerk, form, new { customer = "ک", amount = 6, nationalCode = "0499370899" });
            await app.Automate();
            var failed = (await app.Runs(rule)).Last();
            Assert.Equal("failed", failed.Status);
            Assert.Contains("502", failed.Error);
            var req = app.Webhooks.Requests.Last();
            Assert.Equal("sha256=" + WebhookSender.Signature("sign-me", req.Body), req.Headers["X-Raval-Signature"]);
            var data = JsonNode.Parse(req.Body)!["record"]!["data"]!.AsObject();
            Assert.Equal(new[] { "amount", "customer" }, data.Select(x => x.Key).Order());
        }
        finally
        {
            app.Webhooks.Status = System.Net.HttpStatusCode.OK;
            await app.Automation(s => s.WebhookSigningSecret = null);
        }
    }

    // ------------------------------------------------------------------------------------------ validation

    [DbFact]
    public async Task RulesAreValidatedWhenSavedInPersian()
    {
        var w = await World();
        var form = await w.Loan();
        var log = await w.Log();
        object Rule(object action, object? condition = null, object? trigger = null) => new
        {
            workspaceId = w.Workspace, formId = form, name = "نادرست",
            trigger = trigger ?? new { type = "record.created" },
            condition,
            actions = new[] { action },
        };
        async Task<string> Fail(object rule) => All(await Errors(await Rules.TryCreate(w.Designer, rule)));

        Assert.Contains("در فرم نیست", await Fail(Rule(new { type = "setField", field = "nope", value = 1 })));
        Assert.Contains("باید عدد باشد", await Fail(Rule(new { type = "setField", field = "amount", value = "سه" })));
        Assert.Contains("از گزینه‌های", await Fail(Rule(new { type = "setField", field = "status", value = "unknown" })));
        Assert.Contains("پیدا نشد", await Fail(Rule(new { type = "setField", field = "reviewer", value = new { type = "user", id = Guid.NewGuid() } })));
        Assert.Contains("خطای نگارشی", await Fail(Rule(new { type = "setField", field = "counter", mode = "expression", expression = "amount +* 2" })));
        Assert.Contains("{{nope}}", await Fail(Rule(new { type = "comment", body = "سلام {{nope}}" })));
        Assert.Contains("پیدا نشد", await Fail(Rule(new { type = "startProcess", processKey = "no-such-process" })));
        Assert.Contains("در فرم مقصد نیست", await Fail(Rule(new { type = "createRecord", formId = log, mapping = new[] { new { target = "nope", mode = "value", value = "x" } } })));
        Assert.Contains("گیرنده", await Fail(Rule(new { type = "notify", title = "بی‌گیرنده" })));
        Assert.Contains("حساس", await Fail(Rule(new { type = "comment", body = "x" }, J("""{"field":"nationalCode","op":"notEmpty"}"""))));
        Assert.Contains("شناخته نیست", await Fail(Rule(new { type = "comment", body = "x" }, J("""{"field":"amount","op":"bigger","value":1}"""))));
        Assert.Contains("شرط درست نیست", await Fail(Rule(new { type = "comment", body = "x" }, J("""{"field":5,"op":"eq","value":1}"""))));
        Assert.Contains("ساعت", await Fail(Rule(new { type = "comment", body = "x" }, trigger: new { type = "schedule", schedule = new { frequency = "daily", time = "25:99" } })));
        Assert.Contains("نظر تازه", await Fail(Rule(new { type = "comment", body = "{{$comment}}" })));
        Assert.Contains("اقدام", await Fail(new { workspaceId = w.Workspace, formId = form, name = "بی‌اقدام", trigger = new { type = "record.created" }, actions = Array.Empty<object>() }));

        // the builder's live check says the same without saving
        var check = await w.Designer.PostJson("/api/automation/rules/validate", new { rule = Rule(new { type = "setField", field = "nope", value = 1 }) });
        Assert.False(check["valid"]!.GetValue<bool>());
        Assert.Contains("در فرم نیست", Str(check["errors"]!["actions.0"]![0]));
    }

    // ------------------------------------------------------------------------------------------ the person a case is about

    private static async Task<JsonNode> Ok(Task<HttpResponseMessage> call)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{r.RequestMessage?.Method} {r.RequestMessage?.RequestUri}: {(int)r.StatusCode} {text}");
        return string.IsNullOrEmpty(text) ? new JsonObject() : JsonNode.Parse(text)!;
    }

    /// <summary>A workspace of its own whose loan form starts a case: the case's step «تحویل کار» goes to the manager of the
    /// person in «کارشناس» and is about that person (a manager rule with skipSubject: StepSubject).</summary>
    private async Task<(Guid Workspace, Guid Securable, Guid Form, Guid Process)> Clearance(AutomationWorld w, string tag)
    {
        var ws = await FormsKit.Workspace(w.Admin, tag);
        var securable = Guid.Parse(Str((await w.Admin.GetJson($"/api/workspaces/{ws}"))["securableId"]));
        var form = await FormsKit.Form(w.Admin, ws, tag + "-case", AutomationWorld.LoanSchema);
        var process = (await w.Admin.PostJson("/api/processes", new { workspaceId = ws, key = tag + "proc", name = "تسویه‌حساب " + tag }))["id"]!.GetValue<Guid>();
        var rule = new { rule = "personManager", variable = "reviewer", skipSubject = true, subjectVariable = "reviewer" };
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = tag + "-case" } })}}{{B.User("handover", new { assignment = rule }, "تحویل کار")}}{{B.End()}}
            {{B.Flows("start", "handover", "end")}}
            """);
        await Ok(w.Admin.PutAsJsonAsync($"/api/processes/{process}/draft", new { xml }));
        await Ok(w.Admin.PostAsJsonAsync($"/api/processes/{process}/publish", new { note = "نسخهٔ نخست" }));
        return (ws, securable, form, process);
    }

    /// <summary>A case about <paramref name="subject"/>, started by the administrator: its record and its open step (the
    /// branch manager's: the subject's manager).</summary>
    private async Task<(Guid Record, Guid Task)> CaseAbout(AutomationWorld w, Guid process, Guid subject)
    {
        var id = (await w.Admin.PostJson($"/api/processes/{process}/start", new { data = new { customer = "تسویه‌حساب", reviewer = subject.ToString() } }))["instanceId"]!.GetValue<Guid>();
        var record = await app.Database.Db.Scalar<Guid>("select record_id from bpm.instances where id = @id", new { id });
        var task = await app.Database.Db.One<(Guid Id, Guid? AssigneeId, Guid[] Subjects)>(
            "select id, assignee_id, subjects from bpm.tasks where instance_id = @id and status = 'open'", new { id });
        Assert.Equal(w.ManagerId, task.AssigneeId);
        Assert.Equal([subject], task.Subjects);
        return (record, task.Id);
    }

    /// <summary>
    /// The person an open step of a case is about gives the case's record no new owner through a rule of theirs, as the
    /// record's own PATCH refuses them (StepSubject): the rule runs as them, and the owner it would choose gets what an owner
    /// has of the record. Its run fails with why and changes nothing; once the step is done the rule gives the record its owner.
    /// </summary>
    [DbFact]
    public async Task ARuleOfThePersonACaseIsAboutGivesItsRecordNoNewOwner()
    {
        var w = await World();
        var (ws, securable, form, process) = await Clearance(w, "subjown");
        var subject = await app.CreateUser("subjown_staff", managerId: w.ManagerId, displayName: "کارمند مورد بررسی");
        await app.Grant(securable, subject, BuiltinLevels.Design.Id);
        using var staff = await app.Login("subjown_staff");
        var (rec, task) = await CaseAbout(w, process, subject);
        var before = await app.RecordMeta(rec);
        var patch = await staff.PatchAsJsonAsync($"/api/forms/{form}/records/{rec}",
            new { set = new JsonObject { ["$owner"] = w.OutsiderId.ToString() }, expectedVersion = before.Version });
        Assert.Equal(403, (int)patch.StatusCode);
        Assert.Contains(StepSubject.Code, await patch.Text());

        var rule = await Create(staff, new
        {
            workspaceId = ws, formId = form, name = "واگذاری", trigger = new { type = "manual", label = "واگذاری" },
            actions = new object[] { new { type = "setOwner", source = "user", user = new { id = w.OutsiderId } } },
        });
        await Ok(w.Admin.PostAsJsonAsync($"/api/automation/rules/{rule}/run", new { recordId = rec }));
        await app.RunJobs();
        var run = Assert.Single(await app.Runs(rule));
        Assert.True(run.Status == "failed" && run.Error == StepSubject.ManagedByOthers,
            $"the run: {run.Status} «{run.Error}»; the record's owner was {before.Owner}, is now {(await app.RecordMeta(rec)).Owner}");
        Assert.Equal(before, await app.RecordMeta(rec));
        // the rule's dry run says the same
        var dry = await staff.PostJson("/api/automation/dry-run", new
        {
            rule = new { workspaceId = ws, formId = form, name = "واگذاری", trigger = new { type = "manual", label = "واگذاری" },
                actions = new object[] { new { type = "setOwner", source = "user", user = new { id = w.OutsiderId } } } },
            recordId = rec,
        });
        Assert.Equal(StepSubject.ManagedByOthers, Str(dry["actions"]![0]!["message"]));

        // once the step is done the record is theirs to give again
        await Ok(w.Manager.PostAsJsonAsync($"/api/tasks/{task}/complete", new { }));
        await Ok(w.Admin.PostAsJsonAsync($"/api/automation/rules/{rule}/run", new { recordId = rec }));
        await app.RunJobs();
        Assert.Equal("ok", (await app.Runs(rule)).Last().Status);
        Assert.Equal(w.OutsiderId, (await app.RecordMeta(rec)).Owner);
    }

    /// <summary>
    /// A system administrator an open step of a case is about changes the case's record through a rule of theirs no more
    /// than by hand: a rule run as the system skips the record's permissions, not its author's being the person the case
    /// is about — its changes of the record's fields and owner fail with why while the step is open.
    /// </summary>
    [DbFact]
    public async Task ASystemRuleOfAnAdministratorACaseIsAboutChangesNotTheCasesRecord()
    {
        var w = await World();
        var (ws, _, form, process) = await Clearance(w, "subjsys");
        var subject = await app.CreateUser("subjsys_admin", admin: true, managerId: w.ManagerId, displayName: "مدیر فناوری");
        using var it = await app.Login("subjsys_admin");
        var (rec, task) = await CaseAbout(w, process, subject);
        var put = await it.PutAsJsonAsync($"/api/forms/{form}/records/{rec}", new { data = new { customer = "عوض‌شده", reviewer = subject.ToString() } });
        Assert.Equal(403, (int)put.StatusCode);
        Assert.Contains(StepSubject.Code, await put.Text());

        var fields = await Create(it, new
        {
            workspaceId = ws, formId = form, name = "یادداشت", runAs = "system", trigger = new { type = "manual", label = "یادداشت" },
            actions = new object[] { new { type = "setField", field = "note", mode = "value", value = "با قاعدهٔ سامانه" } },
        });
        var owner = await Create(it, new
        {
            workspaceId = ws, formId = form, name = "واگذاری", runAs = "system", trigger = new { type = "manual", label = "واگذاری" },
            actions = new object[] { new { type = "setOwner", source = "user", user = new { id = w.OutsiderId } } },
        });
        var before = await app.RecordMeta(rec);
        foreach (var rule in new[] { fields, owner }) await Ok(w.Admin.PostAsJsonAsync($"/api/automation/rules/{rule}/run", new { recordId = rec }));
        await app.RunJobs();
        foreach (var rule in new[] { fields, owner })
        {
            var run = Assert.Single(await app.Runs(rule));
            Assert.True(run.Status == "failed" && run.Error == StepSubject.ManagedByOthers,
                $"the run: {run.Status} «{run.Error}»; the record's note is now «{Str((await app.Record(rec))["note"])}», its owner {(await app.RecordMeta(rec)).Owner}");
        }
        Assert.Equal(before, await app.RecordMeta(rec));

        // once the step is done their rules change the record
        await Ok(w.Manager.PostAsJsonAsync($"/api/tasks/{task}/complete", new { }));
        foreach (var rule in new[] { fields, owner }) await Ok(w.Admin.PostAsJsonAsync($"/api/automation/rules/{rule}/run", new { recordId = rec }));
        await app.RunJobs();
        foreach (var rule in new[] { fields, owner }) Assert.Equal("ok", (await app.Runs(rule)).Last().Status);
        Assert.Equal("با قاعدهٔ سامانه", Str((await app.Record(rec))["note"]));
        Assert.Equal(w.OutsiderId, (await app.RecordMeta(rec)).Owner);
    }

    // ------------------------------------------------------------------------------------------ dry run

    [DbFact]
    public async Task ADryRunShowsWhatWouldHappenAndWritesNothing()
    {
        var w = await World();
        await app.AllowHosts("hooks.bank.local");
        var form = await w.Loan();
        var log = await w.Log();
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "آزمایش", amount = 7_000_000_000, nationalCode = "0499370899", status = "registered" });
        await app.Automate();
        var rule = new
        {
            workspaceId = w.Workspace, formId = form, name = "آزمایشی",
            trigger = new { type = "record.created" },
            condition = J("""{"field":"amount","op":"gt","value":5000000000}"""),
            actions = new object[]
            {
                new { type = "setField", field = "status", mode = "value", value = "needs_approval" },
                new { type = "comment", body = "مبلغ {{amount}}" },
                new { type = "notify", special = new[] { "unitManager" }, title = "تأیید {{$number}}" },
                new { type = "createRecord", formId = log, mapping = new object[] { new { target = "title", mode = "template", template = "{{customer}}" } } },
                new { type = "setOwner", source = "user", user = new { id = w.ManagerId } },
                new { type = "webhook", url = "https://hooks.bank.local/dry" },
            },
        };
        async Task<string> Snapshot() => string.Join("|",
            await app.Count("select count(*) from forms.record_history"),
            await app.Count("select count(*) from forms.record_comments"),
            await app.Count("select count(*) from forms.records"),
            // every notification and delivery but those of the server's own work meanwhile (ServerOwnWork: a scheduled
            // backup that fails alerts the administrators): the dry run notifies no one
            await app.Count("select count(*) from core.notifications where kind <> all(@own)", new { own = ServerOwnWork.NotificationKinds }),
            await app.Count("""
                select count(*) from core.jobs j where j.kind = 'automation.run' or (j.kind = 'notify.deliver'
                    and not exists(select 1 from core.notifications n where n.id = (j.payload->>'notificationId')::uuid and n.kind = any(@own)))
                """, new { own = ServerOwnWork.NotificationKinds }),
            await app.Count("select count(*) from core.audit_log where action like 'record.%' or action like 'automation.%'"),
            await app.Count("select count(*) from auto.runs"),
            await app.Count("select count(*) from auto.produced"),
            await app.Count("select count(*) from forms.records where id = @rec and version = 1", new { rec }));
        var before = await Snapshot();
        app.Webhooks.Clear();

        var result = await w.Designer.PostJson("/api/automation/dry-run", new { rule, recordId = rec });
        Assert.True(result["valid"]!.GetValue<bool>());
        Assert.True(result["conditionMet"]!.GetValue<bool>());
        Assert.True(result["triggerMatched"]!.GetValue<bool>());
        Assert.True(result["wouldRun"]!.GetValue<bool>());
        var actions = result["actions"]!.AsArray();
        Assert.All(actions, a => Assert.Equal("ok", Str(a!["status"])));
        Assert.Equal("نیاز به تأیید", Str(actions[0]!["preview"]!["after"]));
        Assert.Equal("ثبت‌شده", Str(actions[0]!["preview"]!["before"]));
        Assert.Equal("مبلغ ۷٬۰۰۰٬۰۰۰٬۰۰۰", Str(actions[1]!["preview"]!["body"]));
        Assert.Equal("مدیر شعبه", Str(actions[2]!["preview"]!["recipients"]![0]));
        Assert.Equal("مدیر شعبه", Str(actions[4]!["preview"]!["owner"]));
        var hook = Str(actions[5]!["preview"]!["body"]);
        Assert.Contains("آزمایش", hook);
        Assert.DoesNotContain("0499370899", hook);

        Assert.Equal(before, await Snapshot());
        Assert.Empty(app.Webhooks.Requests);
        Assert.Equal("registered", Str((await app.Record(rec))["status"]));

        // a record the person may not read is not found; an invalid rule only reports its errors
        Assert.Equal(404, await w.Designer.PostAsJsonAsync("/api/automation/dry-run", new { rule, recordId = Guid.NewGuid() }).Status());
        var invalid = await w.Designer.PostJson("/api/automation/dry-run", new
        {
            rule = new { workspaceId = w.Workspace, formId = form, name = "x", trigger = new { type = "record.created" }, actions = new[] { new { type = "setField", field = "nope", value = 1 } } },
            recordId = rec,
        });
        Assert.False(invalid["valid"]!.GetValue<bool>());
        Assert.Equal(before, await Snapshot());
    }
}
