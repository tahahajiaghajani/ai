using Raval.Core.Access;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// A call activity hands its case's variables to the called case and takes the called case's back when it ends (by
/// default all of them): the rules of the forms the data went through travel with it. The summary of any case of a call
/// tree keeps from the model what a form of any case of the tree marks sensitive, and from the person what such a form
/// hides from them.
/// </summary>
public class CallTreeReadingTests(TestApp app) : IClassFixture<TestApp>
{
    // values that must not reach a model (Latin marks are easy to find in Persian text)
    private const string Nid = "0012345678";
    private const string Note = "یادداشت-کمیته-P4Q";
    private const string Grade = "امتیاز-G7W";
    private const string Memo = "یادداشت-ارزیاب-K2V";

    private string Sent()
    {
        lock (app.Ai.Requests) return string.Join("\n", app.Ai.Requests.SelectMany(x => x.Messages).Select(m => m.Content));
    }

    private async Task<string> Prompt(HttpClient c, Guid instanceId)
    {
        app.Ai.Available = true;
        lock (app.Ai.Requests) app.Ai.Requests.Clear();
        var r = await c.PostJson($"/api/instances/{instanceId}/ai/summary", new { });
        Assert.True(r["ai"]!.GetValue<bool>());
        return Sent();
    }

    private async Task<Guid> Publish(HttpClient admin, Guid ws, string name, string body)
    {
        var key = "ctr" + Guid.NewGuid().ToString("N")[..8];
        var id = (await admin.PostJson("/api/processes", new { workspaceId = ws, key, name }))["id"]!.GetValue<Guid>();
        await admin.PutJson($"/api/processes/{id}/draft", new { xml = B.Doc(body) });
        await admin.PostJson($"/api/processes/{id}/publish", new { note = "نسخهٔ نخست" });
        return id;
    }

    private async Task<string> KeyOf(Guid processId) =>
        (await app.Database.Db.Scalar<string>("select key from bpm.processes where id = @processId", new { processId }))!;

    private Task<Guid> SecurableOf(Guid processId) =>
        app.Database.Db.Scalar<Guid>("select securable_id from bpm.processes where id = @processId", new { processId });

    [DbFact]
    public async Task AChildCaseIsReadThroughTheFormsOfItsParent()
    {
        await app.CreateUser("ctr1_admin", admin: true);
        var admin = await app.Login("ctr1_admin");
        var monitorId = await app.CreateUser("ctr1_monitor");
        var officerId = await app.CreateUser("ctr1_officer");
        var ws = await FormsKit.Workspace(admin, "ctr1");
        const string formKey = "ctr1-loan";
        await FormsKit.Form(admin, ws, formKey, $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"text","key":"nid","label":"کد ملی","sensitive":true},
              {"type":"textarea","key":"note","label":"یادداشت کمیته","access":{"hiddenFor":[{"type":"user","id":"{{{monitorId}}}","name":"m"}]}}
            ]}
            """);
        // the child: one step of an officer, no form of its own; the parent: the loan form at the start, then the child
        // (default inputs: every variable)
        var child = await Publish(admin, ws, "بررسی تکمیلی",
            $"""{B.Start()}{B.User("check", new { assignment = B.ToUser(officerId) }, "بررسی تکمیلی")}{B.End()}{B.Flows("start", "check", "end")}""");
        var childKey = await KeyOf(child);
        var parent = await Publish(admin, ws, "پروندهٔ وام",
            $"""{B.Start("start", new { form = new { key = formKey } })}{B.Call("call", childKey)}{B.End()}{B.Flows("start", "call", "end")}""");
        await FormsKit.Grant(admin, await SecurableOf(child), monitorId, BuiltinLevels.Monitor.Id);

        var parentCase = (await admin.PostJson($"/api/processes/{parent}/start", new { data = new { customer = "شرکت بتا", nid = Nid, note = Note } }))["instanceId"]!.GetValue<Guid>();
        var childCase = await app.Database.Db.Scalar<Guid>("select id from bpm.instances where parent_instance_id = @parentCase", new { parentCase });
        Assert.Contains(Nid, await app.Database.Db.Scalar<string>("select variables::text from bpm.instances where id = @childCase", new { childCase }));

        // the child's summary for a monitor of the child process and for the administrator: the parent's form's rules hold
        var monitor = await app.Login("ctr1_monitor");
        var monitorPrompt = await Prompt(monitor, childCase);
        Assert.Contains("شرکت بتا", monitorPrompt);
        Assert.DoesNotContain(Nid, monitorPrompt);
        Assert.DoesNotContain(Note, monitorPrompt);
        var adminPrompt = await Prompt(admin, childCase);
        Assert.Contains(Note, adminPrompt);
        Assert.DoesNotContain(Nid, adminPrompt);
        // and the child's case page shows the monitor the variables as the parent's form lets them read them
        var variables = (await monitor.GetJson($"/api/instances/{childCase}"))["variables"]!.AsObject();
        Assert.Equal("شرکت بتا", variables["customer"]!.GetValue<string>());
        Assert.NotEqual(Nid, variables["nid"]!.GetValue<string>());
        Assert.False(variables.ContainsKey("note"));
    }

    [DbFact]
    public async Task AParentCaseIsReadThroughTheFormsOfTheCaseItCalled()
    {
        await app.CreateUser("ctr2_admin", admin: true);
        var admin = await app.Login("ctr2_admin");
        var monitorId = await app.CreateUser("ctr2_monitor");
        var officerId = await app.CreateUser("ctr2_officer");
        var ws = await FormsKit.Workspace(admin, "ctr2");
        // the called case's step captures a sensitive grade and a memo hidden from the parent's monitor
        const string formKey = "ctr2-grade";
        await FormsKit.Form(admin, ws, formKey, $$$"""
            {"components":[
              {"type":"text","key":"verdict","label":"نتیجه"},
              {"type":"text","key":"grade","label":"امتیاز","sensitive":true},
              {"type":"textarea","key":"memo","label":"یادداشت ارزیاب","access":{"hiddenFor":[{"type":"user","id":"{{{monitorId}}}","name":"m"}]}}
            ]}
            """);
        var child = await Publish(admin, ws, "ارزیابی",
            $"""{B.Start()}{B.User("grade", new { assignment = B.ToUser(officerId), form = new { key = formKey } }, "ارزیابی")}{B.End()}{B.Flows("start", "grade", "end")}""");
        var childKey = await KeyOf(child);
        var parent = await Publish(admin, ws, "پروندهٔ وام",
            $"""{B.Start()}{B.Call("call", childKey)}{B.User("close", new { assignment = B.ToUser(officerId) }, "بستن")}{B.End()}{B.Flows("start", "call", "close", "end")}""");
        await FormsKit.Grant(admin, await SecurableOf(parent), monitorId, BuiltinLevels.Monitor.Id);

        var parentCase = (await admin.PostJson($"/api/processes/{parent}/start", new { data = new { customer = "شرکت اپسیلون" } }))["instanceId"]!.GetValue<Guid>();
        var childCase = await app.Database.Db.Scalar<Guid>("select id from bpm.instances where parent_instance_id = @parentCase", new { parentCase });
        var step = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @childCase and node_id = 'grade'", new { childCase });
        var officer = await app.Login("ctr2_officer");
        await officer.PostJson($"/api/tasks/{step}/complete", new { data = new { verdict = "پذیرفته", grade = Grade, memo = Memo } });
        // the called case ended and handed its variables back (default outputs)
        var parentVars = await app.Database.Db.Scalar<string>("select variables::text from bpm.instances where id = @parentCase", new { parentCase });
        Assert.Contains(Grade, parentVars);
        Assert.Contains(Memo, parentVars);

        var monitor = await app.Login("ctr2_monitor");
        var monitorPrompt = await Prompt(monitor, parentCase);
        Assert.Contains("پذیرفته", monitorPrompt);
        Assert.DoesNotContain(Grade, monitorPrompt);
        Assert.DoesNotContain(Memo, monitorPrompt);
        var adminPrompt = await Prompt(admin, parentCase);
        Assert.Contains(Memo, adminPrompt);
        Assert.DoesNotContain(Grade, adminPrompt);
    }
}
