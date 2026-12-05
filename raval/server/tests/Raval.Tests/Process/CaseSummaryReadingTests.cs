using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// A case summary is made for the person who asks and goes back to them: the model gets only the case data that person
/// may read — never a field one of the case's forms hides from them (field access «hiddenFor», what the task page leaves
/// out), and for people who are not monitors of the case (who see the variables on the case page) only the fields a
/// step of the case shows them on its task page.
/// </summary>
public class CaseSummaryReadingTests(TestApp app) : IClassFixture<TestApp>
{
    // values that must not reach a model or a summary for the wrong person (Latin marks are easy to find in Persian text)
    private const string Note = "یادداشت-کمیته-Q7X";
    private const string Memo = "یادداشت-آغازگر-M3K";
    private const string Risk = "ریسک-R9Z";

    private string Sent()
    {
        lock (app.Ai.Requests) return string.Join("\n", app.Ai.Requests.SelectMany(x => x.Messages).Select(m => m.Content));
    }

    /// <summary>The prompt the model got and the summary the person got back (the fake model echoes the prompt).</summary>
    private async Task<(string Prompt, string Summary)> Summary(HttpClient c, Guid instanceId)
    {
        app.Ai.Available = true;
        lock (app.Ai.Requests) app.Ai.Requests.Clear();
        var r = await c.PostJson($"/api/instances/{instanceId}/ai/summary", new { });
        Assert.True(r["ai"]!.GetValue<bool>());
        return (Sent(), r["summary"]!.GetValue<string>());
    }

    [DbFact]
    public async Task ASummaryHoldsOnlyWhatTheRequesterMayRead()
    {
        await app.CreateUser("csr_admin", admin: true);
        var admin = await app.Login("csr_admin");
        var reviewerId = await app.CreateUser("csr_reviewer");
        var watcherId = await app.CreateUser("csr_watcher");
        var auditorId = await app.CreateUser("csr_auditor");
        var ws = await FormsKit.Workspace(admin, "csr");
        const string formKey = "csr-case";
        // the committee's note is hidden from the reviewer and from one of the two monitors
        await FormsKit.Form(admin, ws, formKey, $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"textarea","key":"note","label":"یادداشت کمیته","access":{"hiddenFor":[
                {"type":"user","id":"{{{reviewerId}}}","name":"r"},{"type":"user","id":"{{{watcherId}}}","name":"w"}]}},
              {"type":"text","key":"memo","label":"یادداشت آغازگر"}
            ]}
            """);
        var key = "csr" + Guid.NewGuid().ToString("N")[..6];
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key, name = "پروندهٔ اعتباری" }))["id"]!.GetValue<Guid>();
        // the review step shows the case form without the initiator's memo; a script keeps a risk note in a variable of its own
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = formKey } })}}
            {{B.Script("risk", $"vars.riskNote = '{Risk}';")}}
            {{B.User("review", new { assignment = B.ToUser(reviewerId), form = new { key = formKey }, fieldStates = new { memo = "hidden" } }, "بررسی")}}
            {{B.End()}}{{B.Flows("start", "risk", "review", "end")}}
            """);
        await admin.PutJson($"/api/processes/{processId}/draft", new { xml });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        var processSecurable = await app.Database.Db.Scalar<Guid>("select securable_id from bpm.processes where id = @processId", new { processId });
        await FormsKit.Grant(admin, processSecurable, watcherId, BuiltinLevels.Monitor.Id);
        await FormsKit.Grant(admin, processSecurable, auditorId, BuiltinLevels.Monitor.Id);

        var instanceId = (await admin.PostJson($"/api/processes/{processId}/start", new { data = new { customer = "شرکت آلفا", note = Note, memo = Memo } }))["instanceId"]!.GetValue<Guid>();
        var review = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @instanceId and node_id = 'review'", new { instanceId });

        // the reviewer's task page: no note (hidden from them), no memo (hidden in this step)
        var reviewer = await app.Login("csr_reviewer");
        var shown = (await reviewer.GetJson($"/api/tasks/{review}"))["form"]!["data"]!.AsObject();
        Assert.Equal("شرکت آلفا", shown["customer"]!.GetValue<string>());
        Assert.False(shown.ContainsKey("note") || shown.ContainsKey("memo"), shown.ToJsonString());

        // so their summary has neither, nor the risk note (a variable only monitors see on the case page)
        var (prompt, summary) = await Summary(reviewer, instanceId);
        Assert.Contains("شرکت آلفا", prompt);
        foreach (var (name, value) in new[] { ("note", Note), ("memo", Memo), ("riskNote", Risk) })
        {
            Assert.False(prompt.Contains(value), $"«{name}» was sent to the model for the reviewer:\n{prompt}");
            Assert.False(summary.Contains(value), $"«{name}» came back in the reviewer's summary:\n{summary}");
        }

        // a monitor reads the variables, but not a field the form hides from them
        var (watcherPrompt, watcherSummary) = await Summary(await app.Login("csr_watcher"), instanceId);
        Assert.Contains(Memo, watcherPrompt);
        Assert.Contains(Risk, watcherPrompt);
        Assert.False(watcherPrompt.Contains(Note), "the note the form hides from the monitor was sent to the model:\n" + watcherPrompt);
        Assert.False(watcherSummary.Contains(Note), "the note the form hides from the monitor came back in the summary:\n" + watcherSummary);

        // whoever may read everything gets everything
        foreach (var c in new[] { await app.Login("csr_auditor"), admin })
        {
            var (all, _) = await Summary(c, instanceId);
            foreach (var value in new[] { Note, Memo, Risk, "شرکت آلفا" }) Assert.Contains(value, all);
        }
    }

    /// <summary>A form a process uses may be deleted while its cases go on: the data it captured keeps its rules — the
    /// sensitive field never goes to a model, the field it hides from someone stays out of their summary.</summary>
    [DbFact]
    public async Task AFormsRulesHoldAfterItIsDeleted()
    {
        const string nid = "0012345678";
        await app.CreateUser("csd_admin", admin: true);
        var admin = await app.Login("csd_admin");
        var watcherId = await app.CreateUser("csd_watcher");
        var officerId = await app.CreateUser("csd_officer");
        var ws = await FormsKit.Workspace(admin, "csd");
        const string formKey = "csd-loan";
        var formId = await FormsKit.Form(admin, ws, formKey, $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"text","key":"nid","label":"کد ملی","sensitive":true},
              {"type":"textarea","key":"note","label":"یادداشت کمیته","access":{"hiddenFor":[{"type":"user","id":"{{{watcherId}}}","name":"w"}]}}
            ]}
            """);
        var key = "csd" + Guid.NewGuid().ToString("N")[..6];
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key, name = "پروندهٔ وام" }))["id"]!.GetValue<Guid>();
        await admin.PutJson($"/api/processes/{processId}/draft", new
        {
            xml = B.Doc($$"""
                {{B.Start("start", new { form = new { key = formKey } })}}{{B.User("review", new { assignment = B.ToUser(officerId), form = new { key = formKey } }, "بررسی")}}{{B.End()}}{{B.Flows("start", "review", "end")}}
                """),
        });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        var processSecurable = await app.Database.Db.Scalar<Guid>("select securable_id from bpm.processes where id = @processId", new { processId });
        await FormsKit.Grant(admin, processSecurable, watcherId, BuiltinLevels.Monitor.Id);
        var instanceId = (await admin.PostJson($"/api/processes/{processId}/start", new { data = new { customer = "شرکت دلتا", nid, note = Note } }))["instanceId"]!.GetValue<Guid>();

        (await admin.DeleteAsync($"/api/forms/{formId}")).EnsureSuccessStatusCode();
        var watcher = await app.Login("csd_watcher");
        var (watcherPrompt, _) = await Summary(watcher, instanceId);
        Assert.Contains("شرکت دلتا", watcherPrompt);
        Assert.False(watcherPrompt.Contains(nid) || watcherPrompt.Contains(Note),
            "after the case's form was deleted, the monitor's summary sent its sensitive and hidden fields to the model:\n" + watcherPrompt);
        var (adminPrompt, _) = await Summary(admin, instanceId);
        Assert.Contains(Note, adminPrompt);
        Assert.False(adminPrompt.Contains(nid), "after the case's form was deleted, the sensitive field was sent to the model:\n" + adminPrompt);
    }
}
