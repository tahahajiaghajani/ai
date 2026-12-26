using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Seed;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

public class ApiTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string Uniq(string p) => p + "_" + Guid.NewGuid().ToString("N")[..6];

    private static async Task<(HttpStatusCode Status, JsonNode? Body)> Send(Task<HttpResponseMessage> call)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        return (r.StatusCode, string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text));
    }

    [DbFact]
    public async Task DesignPublishStartWorkAndViewThroughTheApi()
    {
        var designerName = Uniq("designer");
        await app.CreateUser(designerName, admin: true);
        var clerkName = Uniq("clerk");
        var clerk = await app.CreateUser(clerkName);
        var reviewerName = Uniq("reviewer");
        var reviewer = await app.CreateUser(reviewerName);
        var outsiderName = Uniq("outsider");
        await app.CreateUser(outsiderName);
        var formKey = Uniq("loanform");
        app.Forms.AddForm(formKey, ("amount", "مبلغ", "number", true, false), ("nationalCode", "کد ملی", "nationalCode", true, true), ("note", "یادداشت کارشناس", "text", false, false));

        var designer = await app.Login(designerName);
        var key = Uniq("loanapi");
        var id = (await designer.PostJson("/api/processes", new { workspaceId = Seeder.DefaultWorkspaceId, key, name = "درخواست وام", description = "آزمون" }))["id"]!.GetValue<Guid>();
        var detail = await designer.GetJson($"/api/processes/{id}");
        Assert.Contains("bpmn:definitions", detail["draftXml"]!.GetValue<string>());
        Assert.Contains("design_process", detail["permissions"]!.AsArray().Select(x => x!.GetValue<string>()));

        // a draft with mistakes: saved with its issues, not publishable
        var bad = B.Doc($$"""{{B.Start()}}<bpmn:userTask id="review"/>{{B.End()}}{{B.Flows("start", "review", "end")}}""");
        var saved = await designer.PutJson($"/api/processes/{id}/draft", new { xml = bad });
        Assert.False(saved["canPublish"]!.GetValue<bool>());
        Assert.Contains(saved["issues"]!.AsArray(), i => i!["code"]!.GetValue<string>() == "no_assignment");
        var (status, body) = await Send(designer.PostAsJsonAsync($"/api/processes/{id}/publish", new { xml = bad }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Equal("lint", body!["code"]!.GetValue<string>());
        Assert.NotEmpty(body["extra"]!["issues"]!.AsArray());

        var good = B.Doc($$"""
            {{B.Start("start", new { form = new { key = formKey } })}}
            {{B.User("review", new
            {
                assignment = B.ToUser(reviewer), form = new { key = formKey }, fieldStates = new { amount = "readonly", note = "required" },
                due = new { duration = "P2D" }, approval = true,
            }, "بررسی کارشناس")}}
            {{B.End()}}{{B.Flows("start", "review", "end")}}
            """);
        await designer.PutJson($"/api/processes/{id}/draft", new { xml = good });
        var published = await designer.PostJson($"/api/processes/{id}/publish", new { note = "نسخهٔ نخست" });
        Assert.Equal(1, published["version"]!.GetValue<int>());

        // the clerk starts a case from the start form
        var clerkC = await app.Login(clerkName);
        var startInfo = await clerkC.GetJson($"/api/processes/{id}/start");
        Assert.Equal(formKey, startInfo["form"]!["formKey"]!.GetValue<string>());
        Assert.NotNull(startInfo["form"]!["schema"]);
        var (missing, missingBody) = await Send(clerkC.PostAsJsonAsync($"/api/processes/{id}/start", new { data = new { amount = 1000 } }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing);
        Assert.NotNull(missingBody!["errors"]!["nationalCode"]);
        var started = await clerkC.PostJson($"/api/processes/{id}/start", new { data = new { amount = 25_000_000, nationalCode = "0012345679" } });
        var instanceId = started["instanceId"]!.GetValue<Guid>();
        Assert.Contains(Raval.Core.Persian.Jalali.Parts(DateTime.UtcNow).Year.ToString(), started["number"]!.GetValue<string>());
        var startable = await clerkC.GetJson("/api/processes/startable");
        Assert.Contains(startable.AsArray(), p => p!["id"]!.GetValue<Guid>() == id);

        // the reviewer's kartable
        var reviewerC = await app.Login(reviewerName);
        var counts = await reviewerC.GetJson("/api/kartable/counts");
        Assert.Equal(1, counts["counts"]!["current"]!.GetValue<long>());
        var list = await reviewerC.GetJson("/api/kartable?folder=current");
        var item = list["items"]!.AsArray().Single()!;
        var taskId = item["id"]!.GetValue<Guid>();
        Assert.Equal("درخواست وام", item["processName"]!.GetValue<string>());
        var task = await reviewerC.GetJson($"/api/tasks/{taskId}");
        Assert.Equal("readonly", task["form"]!["fieldStates"]!["amount"]!.GetValue<string>());
        Assert.Equal(25_000_000, task["form"]!["data"]!["amount"]!.GetValue<long>());
        Assert.NotNull(task["form"]!["schema"]);
        Assert.True(task["actions"]!["complete"]!.GetValue<bool>());
        Assert.False(task["actions"]!["returnPrevious"]!.GetValue<bool>());
        Assert.True(task["actions"]!["returnInitiator"]!.GetValue<bool>());
        Assert.Equal(2, task["task"]!["outcomes"]!.AsArray().Count);
        // a required field of this step is enforced; the read-only amount cannot be changed
        var (invalid, _) = await Send(reviewerC.PostAsJsonAsync($"/api/tasks/{taskId}/complete", new { outcome = "approve", data = new { amount = 1 } }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid);
        var completed = await reviewerC.PostJson($"/api/tasks/{taskId}/complete", new { outcome = "approve", data = new { amount = 1, note = "مدارک کامل است" }, comment = "تأیید شد" });
        Assert.Equal(instanceId, completed["instanceId"]!.GetValue<Guid>());
        var save = app.Forms.Saves.Last();
        Assert.Equal(25_000_000, save.Data["amount"]!.GetValue<long>());
        Assert.Equal("مدارک کامل است", save.Data["note"]!.GetValue<string>());

        // the initiator sees the finished case; an outsider does not
        var inst = await clerkC.GetJson($"/api/instances/{instanceId}");
        Assert.Equal("completed", inst["instance"]!["status"]!.GetValue<string>());
        Assert.Contains(inst["completedNodes"]!.AsArray(), n => n!.GetValue<string>() == "review");
        Assert.Contains("bpmn:process", inst["xml"]!.GetValue<string>());
        Assert.Contains(inst["timeline"]!.AsArray(), e => e!["type"]!.GetValue<string>() == "comment");
        Assert.Null(inst["variables"]); // the initiator is not a monitor
        var outsider = await app.Login(outsiderName);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/instances/{instanceId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/tasks/{taskId}")).StatusCode);
        var done = await reviewerC.GetJson("/api/kartable?folder=done");
        Assert.Single(done["items"]!.AsArray());
    }

    [DbFact]
    public async Task OnlyDesignersReadTheExecutionSettingsOfAPublishedModel()
    {
        var clerkName = Uniq("xml_clerk");
        var clerk = await app.CreateUser(clerkName);
        var designerName = Uniq("xml_designer");
        await app.CreateUser(designerName, admin: true);
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.Service("lookup", new { connector = new { type = "http", url = "https://esb.bank/customers",
                headers = new Dictionary<string, string> { ["X-Channel"] = "branch-portal-7731" } } }, "استعلام مشتری")}}
            {{B.Script("calc", "vars.apiKey = 'K-9f8e7d';")}}
            {{B.Xor("gw", "f_gw_small")}}{{B.User("big", B.UserTask(clerk))}}{{B.User("small", B.UserTask(clerk))}}{{B.End()}}
            {{B.Flows("start", "lookup", "calc", "gw")}}{{B.Flow("gw", "big", "amount > 987654321")}}{{B.Flow("gw", "small", id: "f_gw_small")}}
            {{B.Flows("big", "end")}}{{B.Flows("small", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, clerk, new { amount = 5 });
        string[] secrets = ["branch-portal-7731", "esb.bank", "K-9f8e7d", "987654321"];

        // the initiator's case page and a starter's version view: the diagram without its settings
        var clerkC = await app.Login(clerkName);
        var caseXml = (await clerkC.GetJson($"/api/instances/{r.InstanceId}"))["xml"]!.GetValue<string>();
        var versionXml = (await clerkC.GetJson($"/api/processes/{p.Id}/versions/1"))["xml"]!.GetValue<string>();
        foreach (var x in new[] { caseXml, versionXml })
        {
            foreach (var s in secrets) Assert.DoesNotContain(s, x);
            Assert.Contains("id=\"lookup\"", x);
            Assert.Contains("استعلام مشتری", x);
            Assert.Contains("f_gw_small", x);
        }
        // designers get the model as published
        var designer = await app.Login(designerName);
        var full = (await designer.GetJson($"/api/processes/{p.Id}/versions/1"))["xml"]!.GetValue<string>();
        foreach (var s in secrets) Assert.Contains(s, full);
        Assert.Contains("branch-portal-7731", (await designer.GetJson($"/api/instances/{r.InstanceId}"))["xml"]!.GetValue<string>());
    }

    [DbFact]
    public async Task CaseListsAreSecurityTrimmed()
    {
        var aName = Uniq("trim_a");
        var a = await app.CreateUser(aName);
        var bName = Uniq("trim_b");
        var b = await app.CreateUser(bName);
        var monName = Uniq("trim_mon");
        var mon = await app.CreateUser(monName);
        var rowName = Uniq("trim_row");
        var row = await app.CreateUser(rowName);
        var worker = await app.CreateUser(Uniq("trim_w"));
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s", B.UserTask(worker))}}{{B.End()}}{{B.Flows("start", "s", "end")}}"""));
        var ta = await app.Start(p, a, new { branch = "tehran" });
        var tb = await app.Start(p, b, new { branch = "shiraz" });
        await app.Grant(p.SecurableId, "user", mon, BuiltinLevels.Monitor.Id);
        await app.Grant(p.SecurableId, "user", row, BuiltinLevels.Monitor.Id, JsonNode.Parse("""{"field":"branch","op":"eq","value":"tehran"}"""));

        async Task<List<Guid>> Visible(string user) =>
            (await (await app.Login(user)).GetJson($"/api/instances?processId={p.Id}"))["items"]!.AsArray().Select(x => x!["id"]!.GetValue<Guid>()).ToList();

        Assert.Equal([ta.InstanceId], await Visible(aName));
        Assert.Equal([tb.InstanceId], await Visible(bName));
        Assert.Equal(new[] { ta.InstanceId, tb.InstanceId }.OrderBy(x => x), (await Visible(monName)).OrderBy(x => x));
        Assert.Equal([ta.InstanceId], await Visible(rowName));
        // the row-filtered monitor may open the Tehran case but not the Shiraz one
        var rowC = await app.Login(rowName);
        Assert.Equal(HttpStatusCode.OK, (await rowC.GetAsync($"/api/instances/{ta.InstanceId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await rowC.GetAsync($"/api/instances/{tb.InstanceId}")).StatusCode);
        var monView = await (await app.Login(monName)).GetJson($"/api/instances/{tb.InstanceId}");
        Assert.Equal("shiraz", monView["variables"]!["branch"]!.GetValue<string>());

        // unique permissions on one case: the monitor of the process no longer sees it
        var adminName = Uniq("trim_admin");
        var admin = await app.CreateUser(adminName, admin: true);
        var adminC = await app.Login(adminName);
        var sid = (await adminC.PostJson($"/api/instances/{tb.InstanceId}/securable", new { }))["securableId"]!.GetValue<Guid>();
        Assert.Contains(tb.InstanceId, await Visible(monName)); // still inherits
        await app.WithScope(async sp =>
        {
            await sp.GetRequiredService<Securables>().BreakInheritance(ProcessTestApp.Ctx(admin), sid, copy: false);
            return true;
        });
        Assert.DoesNotContain(tb.InstanceId, await Visible(monName));
        Assert.Contains(tb.InstanceId, await Visible(bName)); // participants still see their case
        await app.Grant(sid, "user", mon, BuiltinLevels.Monitor.Id);
        Assert.Contains(tb.InstanceId, await Visible(monName));
    }

    /// <summary>
    /// The days of the case list (CasesPage sends the picked days as yyyy-mm-dd) and of the audit list are Tehran's days,
    /// whatever the zone of the database session: a date or time without a zone is Tehran's wall clock (TehranClock.Instant).
    /// 00:30 in Tehran on 2026-03-21 (1 Farvardin 1405) is 2026-03-20T21:00Z; 23:30 on the day before is 20:00Z.
    /// </summary>
    [DbFact]
    public async Task ListDaysWithoutAZoneAreTehranDays()
    {
        var userName = Uniq("days_u");
        var u = await app.CreateUser(userName);
        var adminName = Uniq("days_admin");
        await app.CreateUser(adminName, admin: true);
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "s", "end")}}"""));
        var early = (await app.Start(p, u)).InstanceId;
        var late = (await app.Start(p, u)).InstanceId;
        await app.Database.Db.Exec("""
            update bpm.instances set started_at = case when id = @early then timestamptz '2026-03-20T21:00:00Z' else timestamptz '2026-03-20T20:00:00Z' end
            where id = any(@ids)
            """, new { early, ids = new[] { early, late } });
        var c = await app.Login(userName);
        async Task<List<Guid>> Cases(string days) =>
            (await c.GetJson($"/api/instances?processId={p.Id}&{days}"))["items"]!.AsArray().Select(x => x!["id"]!.GetValue<Guid>()).ToList();
        Assert.Equal([early], await Cases("from=2026-03-21&to=2026-03-22"));
        Assert.Equal([late], await Cases("from=2026-03-20&to=2026-03-21"));
        Assert.Equal([early], await Cases("from=2026-03-21T00:00"));
        Assert.Equal([late], await Cases("to=2026-03-20T23:59:59"));
        // a time with a zone is that instant
        Assert.Equal([early], await Cases("from=2026-03-20T20:30:00Z"));
        Assert.Equal([early], await Cases("from=2026-03-21T00:00:00%2B03:30"));

        // the audit list reads its days the same way
        var objectId = Guid.NewGuid().ToString();
        await app.Database.Db.Exec("""
            insert into core.audit_log (at, action, object_type, object_id)
            values (timestamptz '2026-03-20T21:00:00Z', 'days.early', 'days', @objectId), (timestamptz '2026-03-20T20:00:00Z', 'days.late', 'days', @objectId)
            """, new { objectId });
        var admin = await app.Login(adminName);
        async Task<List<string>> Audited(string days) =>
            (await admin.GetJson($"/api/admin/audit?objectType=days&objectId={objectId}&{days}"))["items"]!.AsArray().Select(x => x!["action"]!.GetValue<string>()).ToList();
        Assert.Equal(["days.early"], await Audited("from=2026-03-21&to=2026-03-22"));
        Assert.Equal(["days.late"], await Audited("from=2026-03-20&to=2026-03-21"));
        Assert.Equal(["days.early"], await Audited("from=2026-03-20T20:30:00Z"));
    }

    [DbFact]
    public async Task AdminActionsNeedManageInstances()
    {
        var uName = Uniq("adm_u");
        var u = await app.CreateUser(uName);
        var adminName = Uniq("adm_admin");
        await app.CreateUser(adminName, admin: true);
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "s", "end")}}"""));
        var r = await app.Start(p, u);
        var uc = await app.Login(uName);
        Assert.Equal(HttpStatusCode.Forbidden, (await uc.PostAsJsonAsync($"/api/instances/{r.InstanceId}/cancel", new { reason = "x" })).StatusCode);
        var admin = await app.Login(adminName);
        await admin.PostJson($"/api/instances/{r.InstanceId}/suspend", new { reason = "بررسی" });
        await admin.PostJson($"/api/instances/{r.InstanceId}/resume", new { });
        await admin.PostJson($"/api/instances/{r.InstanceId}/cancel", new { reason = "تکراری" });
        Assert.Equal("cancelled", (await app.Instance(r.InstanceId)).Status);
        var (status, _) = await Send(admin.PostAsJsonAsync("/api/processes/messages", new { name = "nobody-waits" }));
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [DbFact]
    public async Task DecisionTablesThroughTheApi()
    {
        var name = Uniq("dmn_admin");
        await app.CreateUser(name, admin: true);
        var c = await app.Login(name);
        var key = Uniq("authority");
        var def = System.Text.Json.JsonSerializer.SerializeToNode(DmnTests.AuthorityMatrix(), Raval.Modules.Bpm.Model.ProcessModel.JsonOptions);
        var test = await c.PostJson("/api/decisions/test", new { definition = def, inputs = new { amount = 9_000_000_000, product = "مسکن" } });
        Assert.Equal("committee", test["result"]!.GetValue<string>());
        Assert.Equal([3], test["matchedRules"]!.AsArray().Select(x => x!.GetValue<int>()).ToList()); // FIRST: the first matching rule
        var id = (await c.PostJson("/api/decisions", new { workspaceId = Seeder.DefaultWorkspaceId, key, name = "ماتریس سقف اختیارات", definition = def }))["id"]!.GetValue<Guid>();
        var saved = await c.GetJson($"/api/decisions/{id}");
        Assert.Equal("FIRST", saved["definition"]!["hitPolicy"]!.GetValue<string>());
        Assert.Equal("region", (await c.PostJson($"/api/decisions/{id}/test", new { inputs = new { amount = 1_000_000_000, product = "x" } }))["result"]!.GetValue<string>());
        var (invalid, invalidBody) = await Send(c.PutAsJsonAsync($"/api/decisions/{id}", new { key, name = "x", definition = new { hitPolicy = "NOPE", inputs = Array.Empty<object>(), outputs = Array.Empty<object>() } }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid);
        Assert.NotEmpty(invalidBody!["errors"]!["definition"]!.AsArray());
        // a save is the table's draft (the published rules again are none); publishing the draft makes version 2
        Assert.False((await c.PutJson($"/api/decisions/{id}", new { key, name = "ماتریس ۲", definition = def }))["draft"]!.GetValue<bool>());
        def!["rules"]![0]!["outputs"]![0] = "\"region\"";
        var draft = await c.PutJson($"/api/decisions/{id}", new { key, name = "ماتریس ۲", definition = def, note = "بازبینی" });
        Assert.Equal(1, draft["version"]!.GetValue<int>());
        Assert.True(draft["draft"]!.GetValue<bool>());
        Assert.Single((await c.GetJson($"/api/decisions/{id}/versions")).AsArray());
        Assert.Equal(2, (await c.PostJson($"/api/decisions/{id}/publish", new { }))["version"]!.GetValue<int>());
        Assert.Equal(2, (await c.GetJson($"/api/decisions/{id}/versions")).AsArray().Count);
        // in use by a published process → cannot be deleted
        var u = await app.CreateUser(Uniq("dmn_u"));
        await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.Rule("r", new { decisionKey = key })}}{{B.User("s", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "r", "s", "end")}}"""));
        var (inUse, _) = await Send(c.DeleteAsync($"/api/decisions/{id}"));
        Assert.Equal(HttpStatusCode.Conflict, inUse);
    }

    [DbFact]
    public async Task DecisionTablesAreTrimmedAndFormFieldsComeFromTheFormsContract()
    {
        var ownerName = Uniq("dmn_owner");
        await app.CreateUser(ownerName, admin: true);
        var owner = await app.Login(ownerName);
        var ws = (await owner.PostJson("/api/workspaces", new { name = "فضای اعتبارات", key = Uniq("credit") }))["id"]!.GetValue<Guid>();
        var def = System.Text.Json.JsonSerializer.SerializeToNode(DmnTests.AuthorityMatrix(), Raval.Modules.Bpm.Model.ProcessModel.JsonOptions);
        var id = (await owner.PostJson("/api/decisions", new { workspaceId = ws, key = Uniq("private_matrix"), name = "ماتریس محرمانه", definition = def }))["id"]!.GetValue<Guid>();
        Assert.Single((await owner.GetJson($"/api/decisions/{id}/versions")).AsArray());

        // someone without rights on that workspace: the table does not exist for them
        var readerName = Uniq("dmn_reader");
        await app.CreateUser(readerName);
        var reader = await app.Login(readerName);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/api/decisions/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/api/decisions/{id}/versions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.PostAsJsonAsync($"/api/decisions/{id}/test", new { inputs = new { amount = 1 } })).StatusCode);
        Assert.DoesNotContain((await reader.GetJson("/api/decisions")).AsArray(), d => d!["id"]!.GetValue<Guid>() == id);

        // fields of a form for the field-state matrix and condition builders
        var formKey = Uniq("fieldsform");
        app.Forms.AddForm(formKey, ("amount", "مبلغ", "number", true, false), ("nationalCode", "کد ملی", "nationalCode", true, true));
        var fields = await owner.GetJson($"/api/processes/forms/{formKey}/fields");
        Assert.True(fields["available"]!.GetValue<bool>());
        var list = fields["fields"]!.AsArray();
        Assert.Equal(["amount", "nationalCode"], list.Select(f => f!["key"]!.GetValue<string>()).ToList());
        Assert.True(list[1]!["sensitive"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/processes/forms/{Uniq("missing")}/fields")).StatusCode);

        // the designer's helpers are trimmed like the lists: a form, a decision table and a process of a workspace the reader cannot browse
        var wsSecurable = await app.Database.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
        var secretForm = Uniq("salaryreview");
        app.Forms.AddFormIn(ws, wsSecurable, secretForm, ("baseSalary", "حقوق پایهٔ مدیرعامل", "number", false, false));
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"/api/processes/forms/{secretForm}/fields")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/api/processes/forms/{secretForm}/fields")).StatusCode);
        var secretKey = Uniq("layoffplan");
        var processId = (await owner.PostJson("/api/processes", new { workspaceId = ws, key = secretKey, name = "طرح تعدیل نیروی شعب" }))["id"]!.GetValue<Guid>();
        var u = await app.CreateUser(Uniq("dmn_u2"));
        await owner.PostJson($"/api/processes/{processId}/publish", new { xml = B.Doc($$"""{{B.Start()}}{{B.User("s", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "s", "end")}}""") });
        var mine = await owner.GetJson("/api/processes/reference");
        Assert.Contains(mine["decisions"]!.AsArray(), d => d!["id"]!.GetValue<Guid>() == id);
        Assert.Contains(mine["processes"]!.AsArray(), p => p!["id"]!.GetValue<Guid>() == processId);
        var theirs = await reader.GetJson("/api/processes/reference");
        Assert.DoesNotContain(theirs["decisions"]!.AsArray(), d => d!["id"]!.GetValue<Guid>() == id);
        Assert.DoesNotContain(theirs["processes"]!.AsArray(), p => p!["id"]!.GetValue<Guid>() == processId);
    }

    [DbFact]
    public async Task AiProcessGenerationAndCaseSummaryDegrade()
    {
        var name = Uniq("ai_user");
        var u = await app.CreateUser(name, admin: true);
        var c = await app.Login(name);
        app.Ai.Available = true;
        app.Ai.Responder = req => req.JsonSchema is not null
            ? """
              {"name":"درخواست تسهیلات","steps":[
                {"id":"s1","name":"بررسی و تأیید مدیر","kind":"approval","actor":{"text":"مدیر مستقیم متقاضی","kind":"initiatorManager"},"onReject":"end"}]}
              """
            : "پرونده در مرحلهٔ بررسی است.";
        // a description the rules are not sure of goes to the model …
        var gen = await c.PostJson("/api/processes/ai/generate", new { description = "تسهیلات از دست مدیر مستقیم متقاضی رد می‌شود و هرچه او گفت همان است.", workspaceId = Seeder.DefaultWorkspaceId });
        Assert.Contains("bpmn:userTask", gen["xml"]!.GetValue<string>());
        Assert.DoesNotContain(gen["issues"]!.AsArray(), i => i!["severity"]!.GetValue<string>() == "error");
        // the prompt never carries data beyond the description
        Assert.Contains(app.Ai.Requests, r => r.JsonSchema is not null);
        // … and one they read whole does not
        app.Ai.Requests.Clear();
        var read = await c.PostJson("/api/processes/ai/generate", new { description = "کارمند درخواست تسهیلات را با مبلغ ثبت می‌کند. مدیر مستقیم او تأیید یا رد می‌کند.", workspaceId = Seeder.DefaultWorkspaceId });
        Assert.False(read["ai"]!.GetValue<bool>());
        Assert.Contains("initiatorManager", read["xml"]!.GetValue<string>());
        Assert.DoesNotContain(app.Ai.Requests, r => r.JsonSchema is not null);

        app.Ai.Available = false;
        var fallback = await c.PostJson("/api/processes/ai/generate", new { description = "ابتدا کارشناس شعبه بررسی می‌کند. سپس مدیر تأیید می‌کند. در نهایت بایگانی می‌شود.", workspaceId = Seeder.DefaultWorkspaceId });
        Assert.False(fallback["ai"]!.GetValue<bool>());
        Assert.NotEmpty(fallback["notes"]!.AsArray());
        Assert.Contains("bpmn:userTask", fallback["xml"]!.GetValue<string>());

        // case summary: AI when available, otherwise facts from the database; sensitive fields never reach the model
        var formKey = Uniq("sumform");
        app.Forms.AddForm(formKey, ("nationalCode", "کد ملی", "text", false, true), ("amount", "مبلغ", "number", false, false));
        var p = await app.Deploy(B.Doc($$"""{{B.Start("start", new { form = new { key = formKey } })}}{{B.User("s", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "s", "end")}}"""));
        var r = await app.Start(p, u, new { nationalCode = "0012345679", amount = 500 });
        app.Ai.Available = true;
        app.Ai.Requests.Clear();
        var sum = await c.PostJson($"/api/instances/{r.InstanceId}/ai/summary", new { });
        Assert.True(sum["ai"]!.GetValue<bool>());
        var prompt = string.Join("\n", app.Ai.Requests.SelectMany(x => x.Messages).Select(m => m.Content));
        Assert.DoesNotContain("0012345679", prompt);
        Assert.DoesNotContain('\r', prompt); // the same lines from the Windows service
        Assert.Contains("amount", prompt);
        app.Ai.Available = false;
        var plain = await c.PostJson($"/api/instances/{r.InstanceId}/ai/summary", new { });
        Assert.False(plain["ai"]!.GetValue<bool>());
        Assert.Contains(r.Number!, plain["summary"]!.GetValue<string>());
        app.Ai.Available = true;
    }

    [DbFact]
    public async Task SimpleDesignerDraftsAndDelegationsEndpoints()
    {
        var name = Uniq("simple");
        var me = await app.CreateUser(name, admin: true);
        var deputy = await app.CreateUser(Uniq("simple_dep"));
        var c = await app.Login(name);
        var xml = (await c.PostJson("/api/processes/simple", new
        {
            name = "مرخصی",
            steps = new object[]
            {
                new { name = "تأیید مدیر", assignment = B.ToUser(me), due = "P1D" },
                new { name = "تأیید منابع انسانی", assignment = B.ToUser(deputy), condition = "days > 3", onReject = "initiator" },
            },
        }))["xml"]!.GetValue<string>();
        var key = Uniq("leave");
        var id = (await c.PostJson("/api/processes", new { workspaceId = Seeder.DefaultWorkspaceId, key, name = "مرخصی" }))["id"]!.GetValue<Guid>();
        await c.PostJson($"/api/processes/{id}/publish", new { xml });
        // a start-form draft, then a start that consumes it
        var draft = (await c.PostJson("/api/kartable/drafts", new { processId = id, title = "مرخصی اسفند", data = new { days = 5 } }))["id"]!.GetValue<Guid>();
        Assert.Equal(1, (await c.GetJson("/api/kartable/counts"))["counts"]!["drafts"]!.GetValue<long>());
        var started = await c.PostJson($"/api/processes/{id}/start", new { data = new { days = 5 }, draftId = draft });
        Assert.Equal(0, (await c.GetJson("/api/kartable/counts"))["counts"]!["drafts"]!.GetValue<long>());
        // personal delegation: my next tasks go to the deputy
        await c.PostJson("/api/kartable/delegations", new { toUserId = deputy, validFrom = DateTime.UtcNow.AddMinutes(-5), validTo = DateTime.UtcNow.AddDays(3), reason = "مرخصی" });
        var mine = await c.GetJson("/api/kartable/delegations");
        Assert.Single(mine.AsArray());
        var again = await c.PostJson($"/api/processes/{id}/start", new { data = new { days = 1 } });
        var t = await app.OneTask(again["instanceId"]!.GetValue<Guid>());
        Assert.Equal(deputy, t.AssigneeId);
        Assert.Equal(me, t.DelegatedFrom);
        var first = await app.OneTask(started["instanceId"]!.GetValue<Guid>());
        Assert.Equal(me, first.AssigneeId); // created before the delegation
        await c.DeleteAsync($"/api/kartable/delegations/{mine[0]!["id"]!.GetValue<Guid>()}");
        Assert.False((await c.GetJson("/api/kartable/delegations"))[0]!["active"]!.GetValue<bool>());
    }
}
