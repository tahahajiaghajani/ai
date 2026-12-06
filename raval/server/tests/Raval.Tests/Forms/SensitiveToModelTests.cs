using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Forms;
using Raval.Core.Jobs;
using Raval.Tests.Bpm;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>"Never send fields marked sensitive to a model" across form versions: IFormRecords.SensitiveKeys and the process
/// features that send case data to a model (case summaries, AI tasks). A case's data may have been captured under any
/// version of its forms — the case record keeps its own — so a field sensitive in the current version or in an older one
/// never goes; and a newer version applies to the next call at once (nothing is kept from an earlier one).</summary>
public class SensitiveToModelTests(TestApp app) : IClassFixture<TestApp>
{
    private const string Account = "0101234567895678";

    private static string Schema(bool accountSensitive) => $$"""
        {"components":[
          {"type":"text","key":"customer","label":"مشتری","required":true},
          {"type":"text","key":"account","label":"حساب","sensitive":{{(accountSensitive ? "true" : "false")}},"mask":"last4"}
        ]}
        """;

    private static async Task Publish(HttpClient admin, Guid form, string schema)
    {
        var rev = (await admin.GetJson($"/api/forms/{form}"))["draftRev"]!.GetValue<int>();
        await admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(schema), rev });
        await admin.PostJson($"/api/forms/{form}/publish", new { note = "نسخهٔ تازه" });
    }

    /// <summary>A form and a process over it (start with the form, then <paramref name="body"/> between start and end).</summary>
    private async Task<(HttpClient Admin, Guid Form, Guid Process, Guid AdminId)> Setup(string tag, bool accountSensitive, Func<Guid, string, string> body, string[] chain)
    {
        await app.CreateUser(tag + "_admin", admin: true);
        var admin = await app.Login(tag + "_admin");
        var adminId = await app.Database.Db.Scalar<Guid>("select id from iam.users where username = @u", new { u = tag + "_admin" });
        var ws = await FormsKit.Workspace(admin, tag);
        var formKey = tag + "-case";
        var form = await FormsKit.Form(admin, ws, formKey, Schema(accountSensitive));
        var key = tag + Guid.NewGuid().ToString("N")[..6];
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key, name = "پرونده" }))["id"]!.GetValue<Guid>();
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = formKey } })}}
            {{body(adminId, formKey)}}
            {{B.End()}}{{B.Flows(["start", .. chain, "end"])}}
            """);
        await admin.PutJson($"/api/processes/{processId}/draft", new { xml });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        return (admin, form, processId, adminId);
    }

    private Task<(HttpClient Admin, Guid Form, Guid Process, Guid AdminId)> SummarySetup(string tag, bool accountSensitive) =>
        Setup(tag, accountSensitive, (adminId, formKey) => B.User("review", new { assignment = B.ToUser(adminId), form = new { key = formKey } }, "بررسی"), ["review"]);

    private async Task<Guid> StartCase(HttpClient admin, Guid processId) =>
        (await admin.PostJson($"/api/processes/{processId}/start", new { data = new { customer = "پرونده", account = Account } }))["instanceId"]!.GetValue<Guid>();

    private string Sent()
    {
        lock (app.Ai.Requests) return string.Join("\n", app.Ai.Requests.SelectMany(x => x.Messages).Select(m => m.Content));
    }

    private void ClearSent()
    {
        app.Ai.Available = true;
        lock (app.Ai.Requests) app.Ai.Requests.Clear();
    }

    private async Task<string> SummaryPrompt(HttpClient admin, Guid instanceId)
    {
        ClearSent();
        var sum = await admin.PostJson($"/api/instances/{instanceId}/ai/summary", new { });
        Assert.True(sum["ai"]!.GetValue<bool>());
        return Sent();
    }

    [DbFact]
    public async Task TheSensitiveKeysOfAFormAreThoseOfEveryVersion()
    {
        await app.CreateUser("stm_admin", admin: true);
        var admin = await app.Login("stm_admin");
        var ws = await FormsKit.Workspace(admin, "stm");
        var form = await FormsKit.Form(admin, ws, "stm-form", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری"},
              {"type":"text","key":"account","label":"حساب","sensitive":true},
              {"type":"text","key":"legacy","label":"شمارهٔ قدیمی","sensitive":true},
              {"type":"grid","key":"cards","label":"کارت‌ها","components":[
                {"type":"text","key":"bank","label":"بانک"},{"type":"text","key":"pin","label":"رمز","sensitive":true}]}
            ]}
            """);
        var records = app.Services.GetRequiredService<IFormRecords>();
        Assert.Equal(["account", "cards", "legacy"], (await records.SensitiveKeys("stm-form")).Order());
        // version 2 lifts the account and the grid's cell and drops «legacy»; the data of version 1 keeps its rules
        await Publish(admin, form, """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری"},
              {"type":"text","key":"account","label":"حساب"},
              {"type":"currency","key":"salary","label":"حقوق","sensitive":true},
              {"type":"grid","key":"cards","label":"کارت‌ها","components":[{"type":"text","key":"bank","label":"بانک"},{"type":"text","key":"pin","label":"رمز"}]}
            ]}
            """);
        Assert.Equal(["account", "cards", "legacy", "salary"], (await records.SensitiveKeys("stm-form")).Order());
        // version 3 marks the customer: it applies to the next call at once
        await Publish(admin, form, """{"components":[{"type":"text","key":"customer","label":"مشتری","sensitive":true}]}""");
        Assert.Equal(["account", "cards", "customer", "legacy", "salary"], (await records.SensitiveKeys("stm-form")).Order());
        Assert.Empty(await records.SensitiveKeys("no-such-form"));
    }

    /// <summary>A newer version marks the account sensitive after a summary of the process was made: later summaries leave
    /// it out (the record page masks it on every record now).</summary>
    [DbFact]
    public async Task ASummaryAfterANewerVersionMadeAFieldSensitiveDoesNotSendIt()
    {
        var (admin, form, processId, _) = await SummarySetup("stm1", accountSensitive: false);
        var instanceId = await StartCase(admin, processId);
        Assert.Contains(Account, await SummaryPrompt(admin, instanceId)); // not sensitive yet: allowed
        await Publish(admin, form, Schema(accountSensitive: true));
        var prompt = await SummaryPrompt(admin, instanceId);
        Assert.False(prompt.Contains(Account), "the current version marks «حساب» sensitive, yet the summary sent it to the model:\n" + prompt);
        Assert.Contains("customer: پرونده", prompt);
    }

    /// <summary>The case's data was captured under a version that marks the account sensitive (its record masks it); a newer
    /// version lifts that for its own records: the summary still leaves it out.</summary>
    [DbFact]
    public async Task ASummaryDoesNotSendWhatTheCasesOwnVersionMarksSensitive()
    {
        var (admin, form, processId, _) = await SummarySetup("stm2", accountSensitive: true);
        var instanceId = await StartCase(admin, processId);
        await Publish(admin, form, Schema(accountSensitive: false));
        var prompt = await SummaryPrompt(admin, instanceId);
        Assert.False(prompt.Contains(Account), "the case's version marks «حساب» sensitive, yet the summary sent it to the model:\n" + prompt);
    }

    /// <summary>An AI task's prompt names the case's fields: a field sensitive in the version the case's data was captured
    /// under, or made sensitive by a newer version after an earlier AI task of the process ran, reaches the model only as
    /// «[محرمانه]».</summary>
    [DbFact]
    public async Task AnAiTaskDoesNotSendWhatAnyVersionMarksSensitive()
    {
        const string prompt = "حساب {{account}} از {{customer}}";
        var ask = B.Service("ask", new { connector = new { type = "ai", prompt, resultVariable = "aiAnswer", retries = 1 } });
        var (admin, form, processId, _) = await Setup("stm3", accountSensitive: false, (adminId, formKey) =>
            B.User("prepare", new { assignment = B.ToUser(adminId), form = new { key = formKey } }, "آماده‌سازی") + ask
            + B.User("review", new { assignment = B.ToUser(adminId), form = new { key = formKey } }, "بررسی"), ["prepare", "ask", "review"]);
        app.Ai.Responder = _ => "بررسی شد.";
        try
        {
            async Task<string> RunAsk(Guid instanceId)
            {
                ClearSent();
                var prepare = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @instanceId and node_id = 'prepare'", new { instanceId });
                await admin.PostJson($"/api/tasks/{prepare}/complete", new { data = new { customer = "پرونده" } });
                await WaitForTask(instanceId, "review");
                return Sent();
            }
            // not sensitive: the first AI task of the process sends it
            var first = await StartCase(admin, processId);
            Assert.Contains(Account, await RunAsk(first));
            // a case captured under version 2 (account sensitive), and one captured before it under version 1
            var older = await StartCase(admin, processId);
            await Publish(admin, form, Schema(accountSensitive: true));
            var newer = await StartCase(admin, processId);
            foreach (var instanceId in new[] { older, newer })
            {
                var sent = await RunAsk(instanceId);
                Assert.False(sent.Contains(Account), "a newer version marks «حساب» sensitive, yet the AI task sent it to the model:\n" + sent);
                Assert.Contains("[محرمانه]", sent);
            }
            // version 3 lifts it again for its own records; the case captured under version 2 keeps version 2's rule
            var lifted = await StartCase(admin, processId);
            await Publish(admin, form, Schema(accountSensitive: false));
            var kept = await RunAsk(lifted);
            Assert.False(kept.Contains(Account), "the case's version marks «حساب» sensitive, yet the AI task sent it to the model:\n" + kept);
        }
        finally { app.Ai.Responder = null; }
    }

    /// <summary>The case's form is deleted while the case goes on: its AI task still sends the field the form marks sensitive
    /// only as «[محرمانه]» (the data the form captured keeps its rules).</summary>
    [DbFact]
    public async Task AnAiTaskKeepsTheRulesOfADeletedForm()
    {
        const string prompt = "حساب {{account}} از {{customer}}";
        var ask = B.Service("ask", new { connector = new { type = "ai", prompt, resultVariable = "aiAnswer", retries = 1 } });
        var (admin, form, processId, _) = await Setup("stm4", accountSensitive: true, (adminId, _) =>
            B.User("prepare", new { assignment = B.ToUser(adminId) }, "آماده‌سازی") + ask
            + B.User("review", new { assignment = B.ToUser(adminId) }, "بررسی"), ["prepare", "ask", "review"]);
        app.Ai.Responder = _ => "بررسی شد.";
        try
        {
            var instanceId = await StartCase(admin, processId);
            (await admin.DeleteAsync($"/api/forms/{form}")).EnsureSuccessStatusCode();
            Assert.Contains("account", await app.Services.GetRequiredService<IFormRecords>().SensitiveKeys("stm4-case"));
            ClearSent();
            var prepare = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @instanceId and node_id = 'prepare'", new { instanceId });
            await admin.PostJson($"/api/tasks/{prepare}/complete", new { });
            await WaitForTask(instanceId, "review");
            var sent = Sent();
            Assert.Contains("پرونده", sent);
            Assert.False(sent.Contains(Account), "the deleted form marks «حساب» sensitive, yet the AI task sent it to the model:\n" + sent);
            Assert.Contains("[محرمانه]", sent);
        }
        finally { app.Ai.Responder = null; }
    }

    /// <summary>Waits until the case reaches the user task (the service task runs in a job of its own, whichever lane).</summary>
    private async Task WaitForTask(Guid instanceId, string nodeId)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < until)
        {
            await using var c = await app.Database.Db.OpenAsync();
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from bpm.tasks where instance_id = @instanceId and node_id = @nodeId)", new { instanceId, nodeId })) return;
            var failed = await c.ExecuteScalarAsync<string?>("""
                select last_error from core.jobs where kind like 'bpm.service%' and status in ('failed', 'dead') and payload->>'instanceId' = @id limit 1
                """, new { id = instanceId.ToString() });
            if (failed is not null) throw new InvalidOperationException("the AI task failed: " + failed);
            foreach (var lane in Lanes.All) app.Services.GetRequiredService<JobWorker>().Wake(lane);
            await Task.Delay(100);
        }
        throw new TimeoutException($"the case did not reach «{nodeId}»");
    }
}
