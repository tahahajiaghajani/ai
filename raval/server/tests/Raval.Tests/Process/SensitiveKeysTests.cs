using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// "Never send fields marked sensitive to a model": what an AI service task masks is decided from the forms and the
/// process settings as they are when the task runs, not as they were when a case of that process version first ran one.
/// </summary>
public class SensitiveKeysTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private const string Prompt = "مشتری {{customer}} با کد ملی {{nid}}";

    private async Task<(Guid User, string FormKey, ProcessRow Process)> Deploy(string name, bool nidSensitive)
    {
        var u = await app.CreateUser(name + "_" + Guid.NewGuid().ToString("N")[..6]);
        var key = name + "form_" + Guid.NewGuid().ToString("N")[..6];
        app.Forms.AddForm(key, ("customer", "مشتری", "text", false, false), ("nid", "کد ملی", "text", false, nidSensitive));
        var p = await app.Deploy(B.Doc(B.Start()
            + B.Service("ask", new { connector = new { type = "ai", prompt = Prompt, resultVariable = "summary", retries = 1 } })
            + B.User("next", B.UserTask(u, new { form = new { key } })) + B.End() + B.Flows("start", "ask", "next", "end")));
        return (u, key, p);
    }

    private string LastPrompt()
    {
        lock (app.Ai.Requests) return app.Ai.Requests[^1].Messages.Last(m => m.Role == "user").Content;
    }

    [DbFact]
    public async Task AFieldMarkedSensitiveAfterwardsIsNotSentToTheModel()
    {
        var (u, key, p) = await Deploy("sens", nidSensitive: false);
        await app.Start(p, u, new { customer = "علی", nid = "0012345678" });
        await app.RunJobs();
        Assert.Contains("0012345678", LastPrompt()); // not sensitive yet: sent as it is

        // the form is published again with the national code marked sensitive; the process version stays the same
        app.Forms.AddForm(key, ("customer", "مشتری", "text", false, false), ("nid", "کد ملی", "text", false, true));
        await app.Start(p, u, new { customer = "رضا", nid = "0099999999" });
        await app.RunJobs();
        Assert.DoesNotContain("0099999999", LastPrompt());
        Assert.Contains("[محرمانه]", LastPrompt());
    }

    /// <summary>Control: a process version first used after the field became sensitive masks it.</summary>
    [DbFact]
    public async Task ControlAFreshProcessVersionMasksTheSensitiveField()
    {
        var (u, _, p) = await Deploy("sensc", nidSensitive: true);
        await app.Start(p, u, new { customer = "رضا", nid = "0099999999" });
        await app.RunJobs();
        Assert.DoesNotContain("0099999999", LastPrompt());
        Assert.Contains("[محرمانه]", LastPrompt());
    }

    /// <summary>The process settings' own list of sensitive variables counts as it is now, too.</summary>
    [DbFact]
    public async Task AVariableAddedToTheProcessSettingsAsSensitiveIsNotSentToTheModel()
    {
        var (u, _, p) = await Deploy("senss", nidSensitive: false);
        await app.Start(p, u, new { customer = "علی", nid = "0012345678" });
        await app.RunJobs();
        Assert.Contains("0012345678", LastPrompt());

        await app.Database.Db.Exec("""
            update bpm.processes set settings = jsonb_set(coalesce(settings, '{}'::jsonb), '{sensitiveVariables}', '["nid"]'::jsonb) where id = @id
            """, new { id = p.Id });
        await app.Start(p, u, new { customer = "رضا", nid = "0099999999" });
        await app.RunJobs();
        Assert.DoesNotContain("0099999999", LastPrompt());
    }
}
