using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Forms;
using Raval.Core.Jobs;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// A person an open step of a case is about (a manager rule with skipSubject found them) does not manage that case while
/// the step is open, whatever they hold on its process and its form: not its permissions or its record's (they would give
/// a colleague of their choosing the case to manage), not its record outside the steps, not the messages and signals it
/// waits for. The pages say why; once the step is done they manage the case again. End to end, through the browser's paths.
/// </summary>
public class StepSubjectTests(TestApp app) : IClassFixture<TestApp>
{
    private const string Schema = """
        {"components":[
          {"type":"text","key":"title","label":"عنوان","required":true},
          {"type":"user","key":"employee","label":"کارمند","required":true}
        ]}
        """;

    private sealed record World(string Tag, HttpClient Admin, HttpClient Staff, Guid StaffId, Guid BossId, Guid ColleagueId, Guid Form, Guid Process,
        string Message, string Signal);

    private sealed record Case(Guid Id, Guid Record, Guid Handover, string Key);

    /// <summary>The person the steps are about (staff) holds full control of the process and «ویرایش» on its case form (the
    /// list's design, edits and shares, not its permissions); the step «تحویل کار و اموال» goes to their manager (boss).
    /// Beside it each case waits for a message (by its title) and a signal.</summary>
    private async Task<World> Make(string tag)
    {
        await app.CreateUser(tag + "_admin", admin: true);
        var admin = await app.Login(tag + "_admin");
        var boss = await app.CreateUser(tag + "_boss");
        var staff = await app.CreateUser(tag + "_staff", displayName: "کارمند مورد بررسی");
        var colleague = await app.CreateUser(tag + "_colleague");
        await app.Database.Db.Exec("update iam.users set manager_id = @boss where id = any(@ids)", new { boss, ids = new[] { staff, colleague } });
        var ws = await FormsKit.Workspace(admin, tag);
        var form = await FormsKit.Form(admin, ws, tag + "-case", Schema);
        var process = (await admin.PostJson("/api/processes", new { workspaceId = ws, key = tag + "proc", name = "تسویه‌حساب " + tag }))["id"]!.GetValue<Guid>();
        var (message, signal) = (tag + "-docs", tag + "-audit");
        var rule = new { rule = "personManager", variable = "employee", skipSubject = true, subjectVariable = "employee" };
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = tag + "-case" } })}}
            {{B.And("fork")}}
            {{B.User("handover", new { assignment = rule }, "تحویل کار و اموال")}}
            <bpmn:intermediateCatchEvent id="docs">{{B.Ext(new { correlationKey = "title" })}}<bpmn:messageEventDefinition messageRef="m_docs"/></bpmn:intermediateCatchEvent>
            {{B.SignalCatch("audit", "s_audit")}}
            {{B.And("join")}}{{B.End()}}
            {{B.Flows("start", "fork")}}{{B.Flows("fork", "handover", "join")}}{{B.Flows("fork", "docs", "join")}}{{B.Flows("fork", "audit", "join")}}{{B.Flows("join", "end")}}
            """, defs: B.Message("m_docs", message) + B.Signal("s_audit", signal));
        await Ok(admin.PutAsJsonAsync($"/api/processes/{process}/draft", new { xml }));
        await Ok(admin.PostAsJsonAsync($"/api/processes/{process}/publish", new { note = "نسخهٔ نخست" }));
        var processSecurable = (await admin.GetJson($"/api/processes/{process}"))["securableId"]!.GetValue<Guid>();
        await Grant(admin, processSecurable, staff, BuiltinLevels.FullControl.Id);
        await Grant(admin, await FormsKit.SecurableOf(admin, form), staff, BuiltinLevels.Edit.Id);
        return new World(tag, admin, await app.Login(tag + "_staff"), staff, boss, colleague, form, process, message, signal);
    }

    /// <summary>A case started by the administrator about <paramref name="employee"/>: its step goes to the employee's manager.</summary>
    private async Task<Case> Start(World w, Guid employee, string key)
    {
        var started = await w.Admin.PostJson($"/api/processes/{w.Process}/start", new { data = new { title = key, employee = employee.ToString() } });
        var id = started["instanceId"]!.GetValue<Guid>();
        var record = await app.Database.Db.Scalar<Guid>("select record_id from bpm.instances where id = @id", new { id });
        var task = await app.Database.Db.One<(Guid Id, Guid? AssigneeId, Guid[] Subjects)>(
            "select id, assignee_id, subjects from bpm.tasks where instance_id = @id and node_id = 'handover' and status = 'open'", new { id });
        Assert.Equal(w.BossId, task.AssigneeId);
        Assert.Equal([employee], task.Subjects);
        return new Case(id, record, task.Id, key);
    }

    private static async Task Grant(HttpClient admin, Guid securable, Guid user, Guid level) =>
        await Ok(admin.PostAsJsonAsync($"/api/securables/{securable}/permissions",
            new { principalType = "user", principalId = user, permissionLevelId = level, effect = "allow", breakInheritance = true }));

    private static async Task<JsonNode> Ok(Task<HttpResponseMessage> call)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{r.RequestMessage?.Method} {r.RequestMessage?.RequestUri}: {(int)r.StatusCode} {text}");
        return string.IsNullOrEmpty(text) ? new JsonObject() : JsonNode.Parse(text)!;
    }

    /// <summary>Refused as the person a step of the case is about (403 step_subject), with why.</summary>
    private static async Task Refused(Task<HttpResponseMessage> call, string what)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.Forbidden, $"{what}: {(int)r.StatusCode} {text}");
        Assert.Contains(StepSubject.Code, text);
        Assert.Contains(StepSubject.ManagedByOthers, text);
    }

    private async Task CompleteHandover(World w, Case c)
    {
        using var boss = await app.Login(w.Tag + "_boss");
        await Ok(boss.PostAsJsonAsync($"/api/tasks/{c.Handover}/complete", new { }));
    }

    /// <summary>A bulk operation once the worker has run it (at most 30 seconds).</summary>
    private async Task<JsonNode> Finished(HttpClient c, Guid form, Guid bulk)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var summary = await c.GetJson($"/api/forms/{form}/records/bulk/{bulk}");
            if (summary["status"]!.GetValue<string>() is not ("queued" or "running") || DateTime.UtcNow > until) return summary;
            app.Services.GetRequiredService<JobWorker>().Wake(Lanes.Engine);
            await Task.Delay(100);
        }
    }

    private Task<long> Assignments(Guid securable, Guid user) => app.Database.Db.Scalar<long>(
        "select count(*) from iam.role_assignments where securable_id = @securable and principal_type = 'user' and principal_id = @user", new { securable, user });

    [DbFact]
    public async Task ThePersonAStepIsAboutChangesNoPermissionsOfTheCaseOrItsRecordWhileItIsOpen()
    {
        var w = await Make("ssacl");
        var c = await Start(w, w.StaffId, "ssacl-1");

        // the case page: they see the case, manage neither it nor its permissions, and are told why
        var rights = (await w.Staff.GetJson($"/api/instances/{c.Id}"))["rights"]!;
        Assert.True(rights["monitor"]!.GetValue<bool>());
        Assert.False(rights["manage"]!.GetValue<bool>());
        Assert.False(rights["managePermissions"]!.GetValue<bool>());
        Assert.True(rights["subject"]!.GetValue<bool>());
        Assert.Equal(StepSubject.ManagedByOthers, (await w.Staff.GetJson($"/api/tasks/{c.Handover}"))["managedByOthers"]!.GetValue<string>());

        // they do not give the case permissions of its own …
        await Refused(w.Staff.PostAsync($"/api/instances/{c.Id}/securable", null), "the case's own permissions");
        Assert.Null(await app.Database.Db.Scalar<Guid?>("select securable_id from bpm.instances where id = @id", new { id = c.Id }));
        // … nor, once another manager has, grant on them, break or restore their inheritance, take a grant back or classify the case
        var sid = (await Ok(w.Admin.PostAsync($"/api/instances/{c.Id}/securable", null)))["securableId"]!.GetValue<Guid>();
        await Refused(w.Staff.PostAsJsonAsync($"/api/securables/{sid}/permissions",
            new { principalType = "user", principalId = w.ColleagueId, permissionLevelId = BuiltinLevels.FullControl.Id, effect = "allow", breakInheritance = true }), "a grant");
        await Refused(w.Staff.PostAsJsonAsync($"/api/securables/{sid}/inheritance", new { action = "break", copy = true }), "inheritance broken");
        Assert.True(await app.Database.Db.Scalar<bool>("select inherits from iam.securables where id = @sid", new { sid }));
        await Grant(w.Admin, sid, w.ColleagueId, BuiltinLevels.ReadLevel.Id);
        var granted = await app.Database.Db.Scalar<Guid>(
            "select id from iam.role_assignments where securable_id = @sid and principal_id = @u", new { sid, u = w.ColleagueId });
        await Refused(w.Staff.DeleteAsync($"/api/securables/{sid}/permissions/{granted}"), "a grant taken back");
        await Refused(w.Staff.PostAsJsonAsync($"/api/securables/{sid}/inheritance", new { action = "restore" }), "inheritance restored");
        await Refused(w.Staff.PutAsJsonAsync($"/api/securables/{sid}/sensitivity", new { sensitivity = "public" }), "a classification");
        Assert.Equal(1, await Assignments(sid, w.ColleagueId));
        Assert.False(await app.Database.Db.Scalar<bool>("select inherits from iam.securables where id = @sid", new { sid }));
        Assert.Equal("internal", await app.Database.Db.Scalar<string>("select sensitivity from iam.securables where id = @sid", new { sid }));
        // the permissions page offers them nothing to change, and says why
        var panel = await w.Staff.GetJson($"/api/securables/{sid}/permissions");
        Assert.False(panel["canManage"]!.GetValue<bool>());
        Assert.False(panel["canShare"]!.GetValue<bool>());
        Assert.Equal(StepSubject.ManagedByOthers, panel["shareRefusal"]!.GetValue<string>());
        Assert.Empty(panel["assignments"]!.AsArray());

        // the case's record: they share it with nobody (they hold «share» on the form, not its permissions)
        var rsid = (await Ok(w.Admin.PostAsync($"/api/forms/{w.Form}/records/{c.Record}/securable", null)))["securableId"]!.GetValue<Guid>();
        var share = new { principalType = "user", principalId = w.ColleagueId, permissionLevelId = BuiltinLevels.ReadLevel.Id, effect = "allow", breakInheritance = true };
        await Refused(w.Staff.PostAsJsonAsync($"/api/securables/{rsid}/permissions", share), "a share of the case's record");
        Assert.Equal(0, await Assignments(rsid, w.ColleagueId));
        var view = await w.Staff.GetJson($"/api/forms/{w.Form}/records/{c.Record}");
        Assert.False(view["permissions"]!["share"]!.GetValue<bool>());
        Assert.Equal(StepSubject.ManagedByOthers, view["managedByOthers"]!.GetValue<string>());

        // a case of the same process that is not about them is theirs to manage
        var other = await Start(w, w.ColleagueId, "ssacl-2");
        var otherSid = (await Ok(w.Staff.PostAsync($"/api/instances/{other.Id}/securable", null)))["securableId"]!.GetValue<Guid>();
        await Grant(w.Staff, otherSid, w.BossId, BuiltinLevels.ReadLevel.Id);

        // once the step is done they manage the case's permissions and share its record again
        await CompleteHandover(w, c);
        Assert.True((await w.Staff.GetJson($"/api/instances/{c.Id}"))["rights"]!["managePermissions"]!.GetValue<bool>());
        await Ok(w.Staff.DeleteAsync($"/api/securables/{sid}/permissions/{granted}"));
        await Ok(w.Staff.PostAsJsonAsync($"/api/securables/{rsid}/permissions", share));
        Assert.Equal(1, await Assignments(rsid, w.ColleagueId));
        Assert.True((await w.Staff.GetJson($"/api/securables/{sid}/permissions"))["canManage"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task ThePersonAStepIsAboutChangesTheCasesRecordOutsideItsStepsNoMoreThanTheyManageTheCase()
    {
        var w = await Make("ssrec");
        var c = await Start(w, w.StaffId, "ssrec-1");
        var url = $"/api/forms/{w.Form}/records/{c.Record}";
        async Task<int> Version() => await app.Database.Db.Scalar<int>("select version from forms.records where id = @id", new { id = c.Record });
        var before = await Version();

        // the record page offers them no edit, delete or permissions, and says why
        var view = await w.Staff.GetJson(url);
        Assert.False(view["permissions"]!["edit"]!.GetValue<bool>());
        Assert.False(view["permissions"]!["delete"]!.GetValue<bool>());
        Assert.False(view["permissions"]!["managePermissions"]!.GetValue<bool>());
        Assert.Equal(StepSubject.ManagedByOthers, view["managedByOthers"]!.GetValue<string>());
        // a board does not offer the record to them as theirs to move
        var board = await FormsKit.List(w.Staff, w.Form, new { group = new { field = "employee" } });
        var card = board["groups"]!.AsArray().SelectMany(g => g!["records"]!.AsArray()).Single(x => x!["id"]!.GetValue<Guid>() == c.Record)!;
        Assert.False(card["editable"]!.GetValue<bool>());

        // a full edit, a board's patch, a new owner, a delete — each refused, with why
        await Refused(w.Staff.PutAsJsonAsync(url, new { data = new { title = "ssrec-1", employee = w.ColleagueId.ToString() } }), "an edit");
        await Refused(w.Staff.PatchAsJsonAsync(url, new { set = new { title = "عوض‌شده" }, expectedVersion = before }), "a patch");
        await Refused(w.Staff.PatchAsJsonAsync(url, new { set = new JsonObject { ["$owner"] = w.StaffId.ToString() }, expectedVersion = before }), "a new owner");
        await Refused(w.Staff.DeleteAsync(url), "a delete");
        // a bulk change takes each record through the same paths: this one fails, with why
        foreach (var action in new object[]
        {
            new { action = "set", records = new[] { new { id = c.Record, version = before } }, set = new { title = "گروهی" } },
            new { action = "delete", records = new[] { new { id = c.Record, version = before } } },
        })
        {
            var bulk = (await Ok(w.Staff.PostAsJsonAsync($"/api/forms/{w.Form}/records/bulk", action)))["id"]!.GetValue<Guid>();
            var summary = await Finished(w.Staff, w.Form, bulk);
            Assert.Equal("done", summary["status"]!.GetValue<string>());
            Assert.Equal(1, summary["failed"]!.GetValue<int>());
            var item = (await w.Staff.GetJson($"/api/forms/{w.Form}/records/bulk/{bulk}/items?status=failed"))["items"]!.AsArray().Single()!;
            Assert.Equal(StepSubject.ManagedByOthers, item["message"]!.GetValue<string>());
        }
        Assert.Equal(before, await Version());
        Assert.Equal("ssrec-1", await app.Database.Db.Scalar<string>("select data->>'title' from forms.records where id = @id", new { id = c.Record }));
        Assert.Null(await app.Database.Db.Scalar<DateTime?>("select deleted_at from forms.records where id = @id", new { id = c.Record }));

        // the case's other managers change it; a record of a case not about them is theirs to change
        await Ok(w.Admin.PatchAsJsonAsync(url, new { set = new { title = "ssrec-1 (اصلاح)" }, expectedVersion = before }));
        var other = await Start(w, w.ColleagueId, "ssrec-2");
        var otherVersion = await app.Database.Db.Scalar<int>("select version from forms.records where id = @id", new { id = other.Record });
        await Ok(w.Staff.PatchAsJsonAsync($"/api/forms/{w.Form}/records/{other.Record}", new { set = new { title = "ssrec-2 (اصلاح)" }, expectedVersion = otherVersion }));

        // once the step is done the record is theirs to change again
        await CompleteHandover(w, c);
        Assert.True((await w.Staff.GetJson(url))["permissions"]!["edit"]!.GetValue<bool>());
        await Ok(w.Staff.PatchAsJsonAsync(url, new { set = new { title = "ssrec-1 (پایانی)" }, expectedVersion = await Version() }));
    }

    /// <summary>
    /// What the case's managers write on its record stays while a step about the person is open: holding list design on the
    /// form they take no one else's comment away (nor the files it carries). Their own comment is theirs to take back, and
    /// the comments of a case not about them are theirs to moderate.
    /// </summary>
    [DbFact]
    public async Task ThePersonAStepIsAboutTakesNoOneElsesCommentOffTheCasesRecord()
    {
        var w = await Make("sscom");
        var c = await Start(w, w.StaffId, "sscom-1");
        var other = await Start(w, w.ColleagueId, "sscom-2");
        var url = $"/api/forms/{w.Form}/records/{c.Record}";
        var finding = (await Ok(w.Admin.PostAsJsonAsync(url + "/comments", new { body = "یافته‌های بازرسی" })))["id"]!.GetValue<Guid>();
        var own = (await Ok(w.Staff.PostAsJsonAsync(url + "/comments", new { body = "توضیح من" })))["id"]!.GetValue<Guid>();
        Task<DateTime?> Deleted(Guid id) => app.Database.Db.Scalar<DateTime?>("select deleted_at from forms.record_comments where id = @id", new { id });

        await Refused(w.Staff.DeleteAsync($"{url}/comments/{finding}"), "someone else's comment taken away");
        Assert.Null(await Deleted(finding));
        await Ok(w.Staff.DeleteAsync($"{url}/comments/{own}"));
        Assert.NotNull(await Deleted(own));
        var otherUrl = $"/api/forms/{w.Form}/records/{other.Record}";
        var note = (await Ok(w.Admin.PostAsJsonAsync(otherUrl + "/comments", new { body = "یادداشت" })))["id"]!.GetValue<Guid>();
        await Ok(w.Staff.DeleteAsync($"{otherUrl}/comments/{note}"));

        // once the step is done they moderate their case's comments again
        await CompleteHandover(w, c);
        await Ok(w.Staff.DeleteAsync($"{url}/comments/{finding}"));
        Assert.NotNull(await Deleted(finding));
    }

    /// <summary>
    /// The person an open step of a case is about neither links its record nor takes a link of it away — the links tab
    /// offers it as the record page offers an edit (on a case's record list design as well, never to that person), and
    /// refuses with why. A link touches both its records, so neither from another record they edit: before, the request
    /// was asked of the record it was sent to alone, and from a colleague's case they took the managers' link off their own
    /// case's record and linked it as they chose. A case not about them they link; once the step is done, theirs too.
    /// </summary>
    [DbFact]
    public async Task ThePersonAStepIsAboutNeitherLinksTheCasesRecordNorTakesItsLinksAway()
    {
        var w = await Make("sslnk");
        var c = await Start(w, w.StaffId, "sslnk-1");
        var other = await Start(w, w.ColleagueId, "sslnk-2");
        var url = $"/api/forms/{w.Form}/records/{c.Record}";
        var link = (await Ok(w.Admin.PostAsJsonAsync(url + "/links", new { kind = "relates", targetId = other.Record })))["id"]!.GetValue<Guid>();
        Task<long> Links() => app.Database.Db.Scalar<long>(
            "select count(*) from forms.record_links where (from_id = @r or to_id = @r) and removed_at is null", new { r = c.Record });

        Assert.False((await w.Staff.GetJson(url + "/links"))["canEdit"]!.GetValue<bool>());
        await Refused(w.Staff.DeleteAsync($"{url}/links/{link}"), "a link taken away");
        await Refused(w.Staff.PostAsJsonAsync(url + "/links", new { kind = "blocks", targetId = other.Record }), "a link added");
        Assert.Equal(1, await Links());
        var otherUrl = $"/api/forms/{w.Form}/records/{other.Record}";
        var fromOther = await w.Staff.GetJson(otherUrl + "/links");
        Assert.True(fromOther["canEdit"]!.GetValue<bool>());
        var third = await Start(w, w.ColleagueId, "sslnk-3");
        var theirs = (await Ok(w.Staff.PostAsJsonAsync(otherUrl + "/links", new { kind = "duplicates", targetId = third.Record })))["id"]!.GetValue<Guid>();
        // the other end of the managers' link is a record they edit: the tab there offers no removal of it, and neither the
        // removal nor a link to their case's record made from there goes through
        bool CanRemove(JsonNode links, Guid id) => links["items"]!.AsArray().Single(i => i!["id"]!.GetValue<Guid>() == id)!["canRemove"]!.GetValue<bool>();
        Assert.False(CanRemove(fromOther, link));
        Assert.True(CanRemove(await w.Staff.GetJson(otherUrl + "/links"), theirs));
        await Refused(w.Staff.DeleteAsync($"{otherUrl}/links/{link}"), "a link taken away from the other end");
        await Refused(w.Staff.PostAsJsonAsync(otherUrl + "/links", new { kind = "blocks", targetId = c.Record }), "a link added from the other end");
        await Refused(w.Staff.PostAsJsonAsync(otherUrl + "/links", new { kind = "parent", targetId = c.Record }), "a parent given from the other end");
        Assert.Equal(1, await Links());
        Assert.Null(await app.Database.Db.Scalar<DateTime?>("select removed_at from forms.record_links where id = @link", new { link }));
        // the managers' own links stay theirs to make and take away, from either end
        var managers = (await Ok(w.Admin.PostAsJsonAsync(otherUrl + "/links", new { kind = "blocks", targetId = c.Record })))["id"]!.GetValue<Guid>();
        await Ok(w.Admin.DeleteAsync($"{otherUrl}/links/{managers}"));
        Assert.Equal(1, await Links());

        await CompleteHandover(w, c);
        Assert.True((await w.Staff.GetJson(url + "/links"))["canEdit"]!.GetValue<bool>());
        Assert.True(CanRemove(await w.Staff.GetJson(otherUrl + "/links"), link));
        await Ok(w.Staff.DeleteAsync($"{otherUrl}/links/{link}"));
        await Ok(w.Staff.PostAsJsonAsync(url + "/links", new { kind = "blocks", targetId = third.Record }));
        await Ok(w.Staff.PostAsJsonAsync(otherUrl + "/links", new { kind = "parent", targetId = c.Record }));
        Assert.Equal(2, await Links());
    }

    /// <summary>
    /// A link whose other end the person cannot read is answered alike whatever that record is: before, the other end was
    /// asked whether it is the record of a case about them even when they could not read it, so of two confidential links
    /// on a record they edit — one to a hidden case about them (a disciplinary review they hold no rights on), one to a
    /// colleague's — only the first offered no removal and refused it with step_subject, and the person learnt that a case
    /// about them exists and is open. Neither is now theirs to take away (they read neither end), both refused with the
    /// same words; a link whose other end they read they take away as before.
    /// </summary>
    [DbFact]
    public async Task ALinkToAHiddenCaseAboutThePersonIsAnsweredAsAnyConfidentialLink()
    {
        var w = await Make("sscnf");
        // the person the case is about holds no rights on its form or its process, only «ویرایش» on a form of their own
        var personId = await app.CreateUser("sscnf_person", displayName: "کارمند بی‌خبر");
        await app.Database.Db.Exec("update iam.users set manager_id = @boss where id = @personId", new { boss = w.BossId, personId });
        using var person = await app.Login("sscnf_person");
        var mine = await Start(w, personId, "sscnf-1");
        var colleagues = await Start(w, w.ColleagueId, "sscnf-2");
        var space = await FormsKit.Workspace(w.Admin, "sscnfown");
        var own = await FormsKit.Form(w.Admin, space, "sscnf-own", """{"components":[{"type":"text","key":"title","label":"عنوان"}]}""");
        await Grant(w.Admin, await FormsKit.SecurableOf(w.Admin, own), personId, BuiltinLevels.Edit.Id);
        var request = (await FormsKit.Create(w.Admin, own, new { title = "درخواست وام" }))["id"]!.GetValue<Guid>();
        var readable = (await FormsKit.Create(w.Admin, own, new { title = "ضامن" }))["id"]!.GetValue<Guid>();
        var url = $"/api/forms/{own}/records/{request}";
        async Task<Guid> Link(Guid target) => (await Ok(w.Admin.PostAsJsonAsync(url + "/links", new { kind = "relates", targetId = target })))["id"]!.GetValue<Guid>();
        var aboutThem = await Link(mine.Record);
        var colleague = await Link(colleagues.Record);
        var plain = await Link(readable);
        Assert.Equal(HttpStatusCode.NotFound, (await person.GetAsync($"/api/forms/{w.Form}/records/{mine.Record}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await person.GetAsync($"/api/forms/{w.Form}/records/{colleagues.Record}")).StatusCode);

        // the tab shows both as «رکورد محرمانه», neither removable: the same for both
        var links = await person.GetJson(url + "/links");
        Assert.True(links["canEdit"]!.GetValue<bool>());
        JsonNode Item(Guid id) => links["items"]!.AsArray().Single(i => i!["id"]!.GetValue<Guid>() == id)!;
        foreach (var id in new[] { aboutThem, colleague })
        {
            Assert.True(Item(id)["confidential"]!.GetValue<bool>());
            Assert.False(Item(id)["canRemove"]!.GetValue<bool>(), "a link whose other end the person cannot read was offered for removal");
        }
        Assert.True(Item(plain)["canRemove"]!.GetValue<bool>());

        // and taking either away is refused with the same answer, which is not step_subject
        async Task<(HttpStatusCode Status, string Code, string Title)> Remove(Guid link)
        {
            var r = await person.DeleteAsync($"{url}/links/{link}");
            var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
            return (r.StatusCode, body["code"]!.GetValue<string>(), body["title"]!.GetValue<string>());
        }
        var hiddenCase = await Remove(aboutThem);
        Assert.Equal((HttpStatusCode.Forbidden, "forbidden", Raval.Modules.Forms.Services.Collaboration.UnreadEndRefusal), hiddenCase);
        Assert.Equal(hiddenCase, await Remove(colleague));
        Assert.Equal(0, await app.Database.Db.Scalar<long>(
            "select count(*) from forms.record_links where id = any(@ids) and removed_at is not null", new { ids = new[] { aboutThem, colleague } }));
        await Ok(person.DeleteAsync($"{url}/links/{plain}"));
    }

    [DbFact]
    public async Task ThePersonAStepIsAboutDeliversNoMessageOrSignalToTheirCase()
    {
        var w = await Make("ssmsg");
        var mine = await Start(w, w.StaffId, "ssmsg-1");
        var theirs = await Start(w, w.ColleagueId, "ssmsg-2");
        Task<long> Waiting(Case c, string kind) => app.Database.Db.Scalar<long>(
            "select count(*) from bpm.subscriptions where instance_id = @id and kind = @kind", new { id = c.Id, kind });

        // the message their case waits for: refused, with why, and no process starts with it in its place
        await Refused(w.Staff.PostAsJsonAsync("/api/processes/messages", new { name = w.Message, correlationKey = mine.Key }), "a message to their case");
        Assert.Equal(1, await Waiting(mine, "message"));
        // to a case of the process that is not about them it goes
        var delivered = await Ok(w.Staff.PostAsJsonAsync("/api/processes/messages", new { name = w.Message, correlationKey = theirs.Key }));
        Assert.Equal("delivered", delivered["status"]!.GetValue<string>());
        Assert.Equal(0, await Waiting(theirs, "message"));

        // a signal reaches the cases they manage and passes theirs over; when theirs is all it would reach, it is refused
        Assert.Equal(1, (await Ok(w.Staff.PostAsJsonAsync("/api/processes/signals", new { name = w.Signal })))["delivered"]!.GetValue<int>());
        Assert.Equal(0, await Waiting(theirs, "signal"));
        Assert.Equal(1, await Waiting(mine, "signal"));
        await Refused(w.Staff.PostAsJsonAsync("/api/processes/signals", new { name = w.Signal }), "a signal to their case alone");
        Assert.Equal(1, await Waiting(mine, "signal"));

        // another manager delivers both; once the step is done, so may they
        await Ok(w.Admin.PostAsJsonAsync("/api/processes/messages", new { name = w.Message, correlationKey = mine.Key }));
        Assert.Equal(0, await Waiting(mine, "message"));
        await CompleteHandover(w, mine);
        Assert.Equal(1, (await Ok(w.Staff.PostAsJsonAsync("/api/processes/signals", new { name = w.Signal })))["delivered"]!.GetValue<int>());
        Assert.Equal("completed", await app.Database.Db.Scalar<string>("select status from bpm.instances where id = @id", new { id = mine.Id }));
    }

    /// <summary>
    /// Whether an open step of a case is about a person is asked at every view, save and change of a case's record and of the
    /// case, its permissions and its incidents: it is read from an index of the open steps' subjects — the person's own few —
    /// never from every open step of the bank. With many open steps about no one the answers are the same, and the plan
    /// reads the steps through that index alone.
    /// </summary>
    [DbFact]
    public async Task WhetherAStepIsAboutAPersonIsReadFromAnIndexNotFromEveryOpenStep()
    {
        var w = await Make("ssidx");
        var mine = await Start(w, w.StaffId, "ssidx-1");
        var theirs = await Start(w, w.ColleagueId, "ssidx-2");
        // a busy bank: thousands of open steps about no one (copies of the other case's step). Each copy is made once, through
        // lateral, and names its number (a key that is no column) so that it is made again for every number: «(f(t)).*» in
        // a select list calls f once for every column of the row, which made this one statement outlast the client's 30
        // seconds on the Windows runner while the other tests ran.
        await app.Database.Db.Exec("""
            insert into bpm.tasks
            select copy.* from bpm.tasks t cross join generate_series(1, 30000) n
              cross join lateral jsonb_populate_record(t, jsonb_build_object('id', gen_random_uuid(), 'subjects', '[]'::jsonb, 'copy', n)) copy
            where t.id = @task;
            analyze bpm.tasks;
            """, new { task = theirs.Handover });

        Assert.True(await app.Database.Db.Scalar<bool>(ProcessEngine.AboutCaseSql, new { root = mine.Id, me = w.StaffId }));
        Assert.False(await app.Database.Db.Scalar<bool>(ProcessEngine.AboutCaseSql, new { root = theirs.Id, me = w.StaffId }));
        var cases = new { me = w.StaffId, ids = new[] { mine.Id, theirs.Id } };
        Assert.Equal([mine.Id], await app.Database.Db.Query<Guid>(ProcessEngine.AboutCasesSql, cases));
        Assert.Equal(StepSubject.ManagedByOthers, (await w.Staff.GetJson($"/api/forms/{w.Form}/records/{mine.Record}"))["managedByOthers"]!.GetValue<string>());
        Assert.Null((await w.Staff.GetJson($"/api/forms/{w.Form}/records/{theirs.Record}"))["managedByOthers"]);

        foreach (var (sql, args) in new (string, object)[] { (ProcessEngine.AboutCasesSql, cases), (ProcessEngine.AboutCaseSql, new { root = mine.Id, me = w.StaffId }) })
        {
            var plan = JsonNode.Parse(await app.Database.Db.Scalar<string>("explain (format json) " + sql, args) ?? "[]")!;
            var nodes = new List<JsonObject>();
            void Walk(JsonNode? n)
            {
                if (n is not JsonObject o) return;
                nodes.Add(o);
                foreach (var child in o["Plans"]?.AsArray() ?? []) Walk(child);
            }
            Walk(plan[0]!["Plan"]);
            // the steps are read through the subjects' index or, from one case, through its own steps — never scanned
            var reads = nodes.Where(n => n["Relation Name"]?.GetValue<string>() == "tasks" || n["Index Name"]?.GetValue<string>()?.StartsWith("tasks_") == true)
                .Select(n => n["Index Name"]?.GetValue<string>() ?? n["Node Type"]!.GetValue<string>()).ToList();
            Assert.True(reads.Count > 0 && reads.All(r => r is "tasks_subjects_idx" or "tasks_instance_idx" or "Bitmap Heap Scan")
                        && (sql != ProcessEngine.AboutCasesSql || reads.Contains("tasks_subjects_idx")),
                $"the steps are read by {string.Join(", ", reads)}: {plan.ToJsonString()}");
        }
    }

    [DbFact]
    public async Task TheIncidentsOfACaseAStepIsAboutAreNotOfferedToThatPersonToManage()
    {
        var w = await Make("ssinc");
        var mine = await Start(w, w.StaffId, "ssinc-1");
        var theirs = await Start(w, w.ColleagueId, "ssinc-2");
        foreach (var c in new[] { mine, theirs })
            await app.Database.Db.Exec("""
                insert into bpm.incidents (id, instance_id, token_id, node_id, error, details, kind) values (gen_random_uuid(), @id, null, null, 'خطای آزمایشی', '{}'::jsonb, 'sla')
                """, new { id = c.Id });

        JsonNode Of(JsonNode list, Case c) => list["items"]!.AsArray().Single(x => x!["instanceId"]!.GetValue<Guid>() == c.Id)!;
        var listed = await w.Staff.GetJson($"/api/incidents?processId={w.Process}");
        Assert.False(Of(listed, mine)["canManage"]!.GetValue<bool>());
        Assert.True(Of(listed, mine)["subject"]!.GetValue<bool>());
        Assert.True(Of(listed, theirs)["canManage"]!.GetValue<bool>());
        Assert.False(Of(listed, theirs)["subject"]!.GetValue<bool>());
        // another manager manages both
        var admins = await w.Admin.GetJson($"/api/incidents?processId={w.Process}");
        Assert.True(Of(admins, mine)["canManage"]!.GetValue<bool>());
        Assert.False(Of(admins, mine)["subject"]!.GetValue<bool>());

        await CompleteHandover(w, mine);
        Assert.True(Of(await w.Staff.GetJson($"/api/incidents?processId={w.Process}"), mine)["canManage"]!.GetValue<bool>());
    }
}
