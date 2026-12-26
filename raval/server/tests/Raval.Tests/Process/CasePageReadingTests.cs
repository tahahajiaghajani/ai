using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// The case page shows its monitors the case's variables as the forms the case's data went through let them read it, as
/// the task page and the record page do: without a field a form hides from them, a sensitive value masked without
/// «دیدن داده‌های حساس»; and a manager changes only the variables they read.
/// </summary>
public class CasePageReadingTests(TestApp app) : IClassFixture<TestApp>
{
    private const string Nid = "0012345678";
    private const string Note = "یادداشت-کمیته-P4Q";

    /// <summary>A loan case started with a form that marks the national code sensitive and hides the committee's note from
    /// <paramref name="hiddenFrom"/>.</summary>
    private async Task<(HttpClient Admin, Guid Process, Guid Case)> Case(string tag, params Guid[] hiddenFrom)
    {
        await app.CreateUser(tag + "_admin", admin: true);
        var admin = await app.Login(tag + "_admin");
        var officerId = await app.CreateUser(tag + "_officer");
        var ws = await FormsKit.Workspace(admin, tag);
        var formKey = tag + "-loan";
        var hidden = string.Join(",", hiddenFrom.Select(u => $$"""{"type":"user","id":"{{u}}","name":"u"}"""));
        await FormsKit.Form(admin, ws, formKey, $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"text","key":"nid","label":"کد ملی","sensitive":true},
              {"type":"textarea","key":"note","label":"یادداشت کمیته","access":{"hiddenFor":[{{{hidden}}}]}}
            ]}
            """);
        var key = tag + Guid.NewGuid().ToString("N")[..6];
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key, name = "پروندهٔ وام" }))["id"]!.GetValue<Guid>();
        await admin.PutJson($"/api/processes/{processId}/draft", new
        {
            xml = B.Doc($$"""
                {{B.Start("start", new { form = new { key = formKey } })}}{{B.User("review", new { assignment = B.ToUser(officerId), form = new { key = formKey } }, "بررسی")}}{{B.End()}}{{B.Flows("start", "review", "end")}}
                """),
        });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        var caseId = (await admin.PostJson($"/api/processes/{processId}/start", new { data = new { customer = "شرکت گاما", nid = Nid, note = Note } }))["instanceId"]!.GetValue<Guid>();
        return (admin, processId, caseId);
    }

    private Task<Guid> SecurableOf(Guid processId) =>
        app.Database.Db.Scalar<Guid>("select securable_id from bpm.processes where id = @processId", new { processId });

    [DbFact]
    public async Task AMonitorReadsTheVariablesAsTheFormsLetThem()
    {
        var watcherId = await app.CreateUser("cpr1_watcher");
        var (admin, processId, caseId) = await Case("cpr1", watcherId);
        await FormsKit.Grant(admin, await SecurableOf(processId), watcherId, BuiltinLevels.Monitor.Id);

        var watcher = await app.Login("cpr1_watcher");
        var page = await watcher.GetJson($"/api/instances/{caseId}");
        var variables = page["variables"]!.AsObject();
        Assert.Equal("شرکت گاما", variables["customer"]!.GetValue<string>());
        Assert.False(variables.ContainsKey("note"), "the case page gave the monitor the field the form hides from them: " + variables.ToJsonString());
        Assert.NotEqual(Nid, variables["nid"]!.GetValue<string>());
        Assert.DoesNotContain(Nid, variables.ToJsonString());
        Assert.Equal(["nid"], page["maskedVariables"]!.AsArray().Select(x => x!.GetValue<string>()));

        // whoever may read everything gets everything
        var all = await admin.GetJson($"/api/instances/{caseId}");
        Assert.Equal(Nid, all["variables"]!["nid"]!.GetValue<string>());
        Assert.Equal(Note, all["variables"]!["note"]!.GetValue<string>());
        Assert.Empty(all["maskedVariables"]!.AsArray());
    }

    [DbFact]
    public async Task AManagerChangesOnlyTheVariablesTheyRead()
    {
        var managerId = await app.CreateUser("cpr2_manager");
        var (admin, processId, caseId) = await Case("cpr2", managerId);
        // manages the process's cases, without «دیدن داده‌های حساس»
        var level = (await admin.PostJson("/api/permission-levels", new { code = "cpr2_manage", name = "مدیریت پرونده‌ها (آزمون)", permissions = new[] { "browse", "view", "monitor", "manage_instances" } }))["id"]!.GetValue<Guid>();
        await FormsKit.Grant(admin, await SecurableOf(processId), managerId, level);
        var manager = await app.Login("cpr2_manager");
        Assert.True((await manager.GetJson($"/api/instances/{caseId}"))["rights"]!["manage"]!.GetValue<bool>());

        async Task<HttpStatusCode> Put(HttpClient c, object body) => (await c.PutAsJsonAsync($"/api/instances/{caseId}/variables", body)).StatusCode;
        // the note the form hides from them, and the national code they read masked: neither set nor removed
        Assert.Equal(HttpStatusCode.Forbidden, await Put(manager, new { set = new { note = "یادداشت تازه" } }));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(manager, new { remove = new[] { "note" } }));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(manager, new { set = new { nid = "••••5678" } }));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(manager, new { remove = new[] { "nid" } }));
        var stored = JsonNode.Parse(await app.Database.Db.Scalar<string>("select variables::text from bpm.instances where id = @caseId", new { caseId }) ?? "{}")!;
        Assert.Equal(Nid, stored["nid"]!.GetValue<string>());
        Assert.Equal(Note, stored["note"]!.GetValue<string>());

        // what they read they change, a new variable too
        Assert.Equal(HttpStatusCode.OK, await Put(manager, new { set = new { customer = "شرکت دلتا", priority = "بالا" } }));
        var after = (await manager.GetJson($"/api/instances/{caseId}"))["variables"]!;
        Assert.Equal("شرکت دلتا", after["customer"]!.GetValue<string>());
        Assert.Equal("بالا", after["priority"]!.GetValue<string>());
        // whoever reads it may change it
        Assert.Equal(HttpStatusCode.OK, await Put(admin, new { set = new { nid = "0099999999" } }));
    }
}
