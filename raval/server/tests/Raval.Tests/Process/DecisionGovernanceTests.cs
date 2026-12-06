using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Seed;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Dmn;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// Decision tables under governance: an edit is a draft until the table is published, a process version decides with the
/// table versions it was published with (a running case keeps its rules however the table is edited), every decision
/// records the table version and the rules that matched, a table the current version of a process decides with is not
/// deleted (one only older versions decide with is kept for them), and a model's table keys are those of its own
/// workspace.
/// </summary>
public class DecisionGovernanceTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string Uniq(string p) => p + "-" + Guid.NewGuid().ToString("N")[..6];

    /// <summary>The bank's authority matrix (FIRST): 2,000,000,000 for a car loan matches rule 2, «region».</summary>
    private static JsonNode Matrix(Action<DecisionDefinition>? change = null)
    {
        var d = DmnTests.AuthorityMatrix();
        change?.Invoke(d);
        return d.ToJson();
    }

    private static readonly object Loan = new { amount = 2_000_000_000, product = "خودرو" };

    private async Task<HttpClient> Admin()
    {
        var name = "dg_" + Guid.NewGuid().ToString("N")[..6];
        await app.CreateUser(name, admin: true);
        return await app.Login(name);
    }

    private static async Task<Guid> CreateTable(HttpClient c, Guid workspaceId, string key, JsonNode definition) =>
        (await c.PostJson("/api/decisions", new { workspaceId, key, name = "ماتریس اختیارات " + key, definition }))["id"]!.GetValue<Guid>();

    /// <summary>Edits a table and publishes the edit: the table's next version, which processes take from their next publish on.</summary>
    private static async Task Edit(HttpClient c, Guid id, string key, JsonNode definition, string? note = null)
    {
        Assert.True((await c.PutJson($"/api/decisions/{id}", new { key, name = "ماتریس اختیارات", definition, note }))["draft"]!.GetValue<bool>());
        await c.PostJson($"/api/decisions/{id}/publish", new { });
    }

    /// <summary>start → «first» (a person) → the business rule → a DMN service task → «check» → end: a case started
    /// now decides only when «first» is done.</summary>
    private static string RuleAfterAPerson(Guid u, string key) => B.Doc($$"""
        {{B.Start()}}{{B.User("first", B.UserTask(u))}}{{B.Rule("authority", new { decisionKey = key, resultVariable = "level" })}}
        {{B.Service("again", new { connector = new { type = "dmn", decisionKey = key, resultVariable = "level2" } })}}
        {{B.User("check", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "first", "authority", "again", "check", "end")}}
        """);

    private static string WithoutRule(Guid u) => B.Doc($$"""{{B.Start()}}{{B.User("first", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "first", "end")}}""");

    private async Task Publish(Guid processId, string xml) => await app.WithScope(async sp =>
    {
        await sp.GetRequiredService<ProcessDefinitions>().Publish(ProcessTestApp.Ctx(await app.AdminId()), processId, new PublishInput(xml, null), default);
        return true;
    });

    private Task<ProcessRow> Current(Guid processId) => app.WithScope(sp => sp.GetRequiredService<ProcessDefinitions>().Get(processId, default));

    /// <summary>Starts a case and lets it decide (completes «first»).</summary>
    private async Task<Guid> Decided(ProcessRow p, Guid u)
    {
        var r = await app.Start(p, u, Loan);
        await app.Complete(u, (await app.OneTask(r.InstanceId, "first")).Id);
        Assert.Empty(await app.Incidents(r.InstanceId));
        return r.InstanceId;
    }

    private async Task<string> Level(Guid instanceId) => (await app.Instance(instanceId)).Variables["level"]!.GetValue<string>();

    /// <summary>What the step recorded about its decision (bpm.activity_log.data.decision).</summary>
    private async Task<JsonObject> Record(Guid instanceId, string node = "authority")
    {
        var text = await app.Database.Db.Scalar<string?>(
            "select data::text from bpm.activity_log where instance_id = @instanceId and node_id = @node order by id desc limit 1", new { instanceId, node });
        return Assert.IsType<JsonObject>(JsonNode.Parse(text ?? "{}")!["decision"]);
    }

    private static List<int> Rules(JsonObject record) => record["matchedRules"]!.AsArray().Select(x => x!.GetValue<int>()).ToList();

    [DbFact]
    public async Task ARunningCaseDecidesWithTheTableVersionItsProcessVersionWasPublishedWith()
    {
        var c = await Admin();
        var u = await app.CreateUser(Uniq("dg_u"));
        var key = Uniq("authority");
        var id = await CreateTable(c, Seeder.DefaultWorkspaceId, key, Matrix());
        var p = await app.Deploy(RuleAfterAPerson(u, key));
        var running = await app.Start(p, u, Loan);

        // the table is edited after the version was published: 2,000,000,000 now goes to the board
        await Edit(c, id, key, Matrix(d => d.Rules[1].Outputs = ["\"board\""]), "سقف منطقه برداشته شد");
        await app.Complete(u, (await app.OneTask(running.InstanceId, "first")).Id);
        Assert.Empty(await app.Incidents(running.InstanceId));
        Assert.Equal("region", await Level(running.InstanceId));
        Assert.Equal("region", (await app.Instance(running.InstanceId)).Variables["level2"]!.GetValue<string>());
        // a case started later on the same process version too: the version decides with what it was published with
        Assert.Equal("region", await Level(await Decided(p, u)));

        // the step records the table, the version it decided with and the rule that matched (numbered from 1)
        foreach (var node in new[] { "authority", "again" })
        {
            var record = await Record(running.InstanceId, node);
            Assert.Equal(key, record["key"]!.GetValue<string>());
            Assert.Equal(id, record["id"]!.GetValue<Guid>());
            Assert.Equal(1, record["version"]!.GetValue<int>());
            Assert.Equal("FIRST", record["hitPolicy"]!.GetValue<string>());
            Assert.Equal([2], Rules(record));
        }
        // and the case history shows it
        var detail = await c.GetJson($"/api/instances/{running.InstanceId}");
        var step = detail["timeline"]!.AsArray().Single(e => e!["nodeId"]?.GetValue<string>() == "authority")!;
        Assert.Equal(1, step["decision"]!["version"]!.GetValue<int>());
        Assert.Equal([2], step["decision"]!["matchedRules"]!.AsArray().Select(x => x!.GetValue<int>()));

        // publishing again takes the table as it is now; the earlier version keeps its own
        await Publish(p.Id, RuleAfterAPerson(u, key));
        var next = await Decided(await Current(p.Id), u);
        Assert.Equal("board", await Level(next));
        Assert.Equal(2, (await Record(next))["version"]!.GetValue<int>());
        Assert.Equal("region", await Level(await Decided(p, u)));
        var audit = await app.Database.Db.Scalar<string>("""
            select details::text from core.audit_log where action = 'process.published' and object_id = @id order by id desc limit 1
            """, new { id = p.Id.ToString() });
        var pinned = JsonNode.Parse(audit!)!["decisions"]!.AsArray().Single()!;
        Assert.Equal(key, pinned["key"]!.GetValue<string>());
        Assert.Equal(2, pinned["version"]!.GetValue<int>());

        // the table says which process versions decide with which of its versions
        var usedBy = (await c.GetJson($"/api/decisions/{id}"))["usedBy"]!.AsArray().Select(x => (
            Process: x!["processId"]!.GetValue<Guid>(), ProcessVersion: x["processVersion"]!.GetValue<int>(), Table: x["decisionVersion"]!.GetValue<int>(),
            Current: x["current"]!.GetValue<bool>())).OrderBy(x => x.ProcessVersion).ToList();
        Assert.Equal([(p.Id, 1, 1, false), (p.Id, 2, 2, true)], usedBy);
    }

    [DbFact]
    public async Task TableKeysAreThoseOfTheModelsWorkspace()
    {
        var c = await Admin();
        var u = await app.CreateUser(Uniq("dg_ws"));
        var key = Uniq("authority");
        var credit = (await c.PostJson("/api/workspaces", new { name = "فضای اعتبارات " + key, key = Uniq("credit") }))["id"]!.GetValue<Guid>();
        var here = await CreateTable(c, Seeder.DefaultWorkspaceId, key, Matrix());
        // the same key in another workspace is another table; twice in one workspace it is refused
        var there = await CreateTable(c, credit, key, Matrix(d => d.Rules[1].Outputs = ["\"committee\""]));
        var twice = await c.PostAsJsonAsync("/api/decisions", new { workspaceId = credit, key, name = "تکراری", definition = Matrix() });
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);

        // each model decides with the table of its own workspace
        var p = await app.Deploy(RuleAfterAPerson(u, key));
        var creditProcess = (await c.PostJson("/api/processes", new { workspaceId = credit, key = Uniq("loan"), name = "تسهیلات " + key }))["id"]!.GetValue<Guid>();
        await c.PostJson($"/api/processes/{creditProcess}/publish", new { xml = RuleAfterAPerson(u, key) });
        var mine = await Decided(p, u);
        var theirs = await Decided(await Current(creditProcess), u);
        Assert.Equal("region", await Level(mine));
        Assert.Equal(here, (await Record(mine))["id"]!.GetValue<Guid>());
        Assert.Equal("committee", await Level(theirs));
        Assert.Equal(there, (await Record(theirs))["id"]!.GetValue<Guid>());

        // the designer's picker offers the tables of the model's workspace
        var offered = (await c.GetJson($"/api/processes/reference?workspaceId={credit}"))["decisions"]!.AsArray().Select(d => d!["id"]!.GetValue<Guid>()).ToList();
        Assert.Contains(there, offered);
        Assert.DoesNotContain(here, offered);

        // a workspace without the table: its model does not find another workspace's
        var empty = (await c.PostJson("/api/workspaces", new { name = "فضای بی‌جدول " + key, key = Uniq("plain") }))["id"]!.GetValue<Guid>();
        var orphan = (await c.PostJson("/api/processes", new { workspaceId = empty, key = Uniq("orphan"), name = "بی‌جدول " + key }))["id"]!.GetValue<Guid>();
        var lint = await c.PostJson($"/api/processes/{orphan}/lint", new { xml = RuleAfterAPerson(u, key) });
        Assert.Contains(lint["issues"]!.AsArray(), i => i!["code"]!.GetValue<string>() == "unknown_decision" && i["elementId"]!.GetValue<string>() == "authority");
        var refused = await c.PostAsJsonAsync($"/api/processes/{orphan}/publish", new { xml = RuleAfterAPerson(u, key) });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
    }

    [DbFact]
    public async Task ATableInUseIsNotDeletedAndOneOlderVersionsDecideWithIsKeptForThem()
    {
        var c = await Admin();
        var u = await app.CreateUser(Uniq("dg_del"));
        var key = Uniq("authority");
        var id = await CreateTable(c, Seeder.DefaultWorkspaceId, key, Matrix());
        var p = await app.Deploy(RuleAfterAPerson(u, key));
        var running = await app.Start(p, u, Loan);

        // the current version of the process decides with it
        var refused = await c.DeleteAsync($"/api/decisions/{id}");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains(p.Name, JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["title"]!.GetValue<string>());

        // the process moves on without it: the table goes, kept for the version the running case is on
        await Publish(p.Id, WithoutRule(u));
        var deleted = await c.DeleteAsync($"/api/decisions/{id}");
        Assert.Equal(1, (await deleted.Json())["keptFor"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/decisions/{id}")).StatusCode);
        Assert.DoesNotContain((await c.GetJson("/api/decisions")).AsArray(), d => d!["id"]!.GetValue<Guid>() == id);
        Assert.DoesNotContain((await c.GetJson("/api/processes/reference")).AsObject()["decisions"]!.AsArray(), d => d!["id"]!.GetValue<Guid>() == id);
        var lint = await c.PostJson($"/api/processes/{p.Id}/lint", new { xml = RuleAfterAPerson(u, key) });
        Assert.Contains(lint["issues"]!.AsArray(), i => i!["code"]!.GetValue<string>() == "unknown_decision");
        Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(*) from core.audit_log where action = 'decision.deleted' and object_id = @id", new { id = id.ToString() }));

        await app.Complete(u, (await app.OneTask(running.InstanceId, "first")).Id);
        Assert.Empty(await app.Incidents(running.InstanceId));
        Assert.Equal("region", await Level(running.InstanceId));
        Assert.Equal(1, (await Record(running.InstanceId))["version"]!.GetValue<int>());

        // what decided stays: the database refuses to drop a table version a process version decides with
        var drop = await Assert.ThrowsAsync<PostgresException>(() => app.Database.Db.Exec("delete from bpm.decisions where id = @id", new { id }));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, drop.SqlState);
        // and the key is free again in the workspace
        Assert.NotEqual(id, await CreateTable(c, Seeder.DefaultWorkspaceId, key, Matrix()));
    }

    /// <summary>The refusal names the processes as the table's «usedBy» does — those the designer may see — and only
    /// counts the others.</summary>
    [DbFact]
    public async Task TheDeleteRefusalNamesOnlyTheProcessesTheDesignerMaySee()
    {
        var c = await Admin();
        var u = await app.CreateUser(Uniq("dg_hid"));
        var designerName = Uniq("dg_des");
        var designer = await app.CreateUser(designerName);
        var key = Uniq("authority");
        var ws = (await c.PostJson("/api/workspaces", new { name = "فضای " + key, key = Uniq("hidden") }))["id"]!.GetValue<Guid>();
        await app.Grant((await c.GetJson($"/api/workspaces/{ws}"))["securableId"]!.GetValue<Guid>(), "user", designer, BuiltinLevels.Design.Id);
        var id = await CreateTable(c, ws, key, Matrix());
        async Task<ProcessRow> Deciding(string name)
        {
            var pid = (await c.PostJson("/api/processes", new { workspaceId = ws, key = Uniq("dgp"), name }))["id"]!.GetValue<Guid>();
            await c.PostJson($"/api/processes/{pid}/publish", new { xml = RuleAfterAPerson(u, key) });
            return await Current(pid);
        }
        var seen = await Deciding("فرایند دیدنی " + key);
        var hidden = await Deciding("فرایند محرمانهٔ " + key);
        await c.PostJson($"/api/securables/{hidden.SecurableId}/inheritance", new { action = "break", copy = false });
        var d = await app.Login(designerName);
        Assert.Equal([seen.Id], (await d.GetJson($"/api/decisions/{id}"))["usedBy"]!.AsArray().Select(x => x!["processId"]!.GetValue<Guid>()));

        async Task<string> Refusal()
        {
            var r = await d.DeleteAsync($"/api/decisions/{id}");
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            return JsonNode.Parse(await r.Content.ReadAsStringAsync())!["title"]!.GetValue<string>();
        }
        var both = await Refusal();
        Assert.Contains($"«{seen.Name}»", both);
        Assert.Contains("۱ فرایند دیگر", both);
        Assert.DoesNotContain(hidden.Name, both);
        // only the hidden one left: counted, never named
        await Publish(seen.Id, WithoutRule(u));
        var one = await Refusal();
        Assert.Contains("۱ فرایند", one);
        Assert.DoesNotContain(hidden.Name, one);
        Assert.DoesNotContain(seen.Name, one);
        // the administrator sees both
        Assert.Contains(hidden.Name, JsonNode.Parse(await (await c.DeleteAsync($"/api/decisions/{id}")).Content.ReadAsStringAsync())!["title"]!.GetValue<string>());
    }

    /// <summary>A version published before the upgrade whose table was gone then got no pin (0251 pins only tables it
    /// finds): once the table is back, the version is pinned to it as it is when the version first decides again — as the
    /// upgrade pinned the others — and keeps that table version.</summary>
    [DbFact]
    public async Task AVersionTheUpgradeCouldNotPinDecidesAgainOnceItsTableIsBack()
    {
        var c = await Admin();
        var u = await app.CreateUser(Uniq("dg_back"));
        var key = Uniq("authority");
        var id = await CreateTable(c, Seeder.DefaultWorkspaceId, key, Matrix());
        var p = await app.Deploy(RuleAfterAPerson(u, key));
        var running = await app.Start(p, u, Loan);
        // the state before the upgrade: the table had been deleted (a hard delete then), so the upgrade finds none to pin
        var versionId = await app.Database.Db.Scalar<Guid>("select id from bpm.process_versions where process_id = @id", new { id = p.Id });
        await app.Database.Db.Exec("delete from bpm.process_decisions where version_id = @versionId", new { versionId });
        await app.Database.Db.Exec("update bpm.decisions set deleted_at = now() where id = @id", new { id });
        await app.Database.Db.Exec(Migrator.Embedded().Single(m => m.Name == "0251_decision_governance.sql").Sql);
        Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from bpm.process_decisions where version_id = @versionId", new { versionId }));

        // without a table the case stops at the rule
        await app.Complete(u, (await app.OneTask(running.InstanceId, "first")).Id);
        Assert.Contains(await app.Incidents(running.InstanceId), i => i.Node == "authority");

        // the table is put back (now sending 2,000,000,000 to the board) and the step retried: it decides with it
        var back = await CreateTable(c, Seeder.DefaultWorkspaceId, key, Matrix(d => d.Rules[1].Outputs = ["\"board\""]));
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        await app.Engine(e => e.RetryIncidents(admin, running.InstanceId, null, default));
        await app.RunJobs();
        Assert.Empty(await app.Incidents(running.InstanceId));
        Assert.Equal("board", await Level(running.InstanceId));
        Assert.Equal("board", (await app.Instance(running.InstanceId)).Variables["level2"]!.GetValue<string>());
        Assert.Equal((back, 1), await app.Database.Db.One<(Guid, int)>(
            "select decision_id, decision_version from bpm.process_decisions where version_id = @versionId and decision_key = @key", new { versionId, key }));
        Assert.Equal(1, (await Record(running.InstanceId))["version"]!.GetValue<int>());

        // from then on the version keeps that table version, however the table is edited
        await Edit(c, back, key, Matrix());
        Assert.Equal("board", await Level(await Decided(p, u)));
    }

    [DbFact]
    public async Task VersionsPublishedBeforeTheUpgradeKeepDecidingWithTheTableTheyUsedThen()
    {
        var c = await Admin();
        var u = await app.CreateUser(Uniq("dg_old"));
        var key = Uniq("authority");
        var id = await CreateTable(c, Seeder.DefaultWorkspaceId, key, Matrix());
        var p = await app.Deploy(RuleAfterAPerson(u, key));
        await Edit(c, id, key, Matrix(d => d.Rules[1].Outputs = ["\"board\""]));
        // a version published before tables were pinned: until the upgrade its cases decided with the latest table
        var versionId = await app.Database.Db.Scalar<Guid>("select id from bpm.process_versions where process_id = @id", new { id = p.Id });
        await app.Database.Db.Exec("delete from bpm.process_decisions where version_id = @versionId", new { versionId });

        // the upgrade pins it to the table as it is then, so its cases go on deciding as they did; running it again changes nothing
        var upgrade = Migrator.Embedded().Single(m => m.Name == "0251_decision_governance.sql").Sql;
        await app.Database.Db.Exec(upgrade);
        await app.Database.Db.Exec(upgrade);
        Assert.Equal(2, await app.Database.Db.Scalar<int>(
            "select decision_version from bpm.process_decisions where version_id = @versionId and decision_key = @key", new { versionId, key }));
        Assert.Equal("board", await Level(await Decided(p, u)));
    }

    private static IEnumerable<string> Codes(JsonNode? issues) => issues!.AsArray().Select(i => i!["code"]!.GetValue<string>());

    /// <summary>
    /// An edit of a table is a draft until the table is published: saving reaches no process — not a running case, not
    /// the next publish of any process, which pins the table's published version and warns that a draft is left out.
    /// Publishing the table makes the draft its next, immutable version (with the note); a process takes it when it is
    /// published again, and its lint (before) and its publish (after) name the change: never silently.
    /// </summary>
    [DbFact]
    public async Task ATableEditIsADraftThatNoProcessTakesUntilTheTableIsPublished()
    {
        var c = await Admin();
        var u = await app.CreateUser(Uniq("dg_draft"));
        var key = Uniq("authority");
        var id = await CreateTable(c, Seeder.DefaultWorkspaceId, key, Matrix());
        var p = await app.Deploy(RuleAfterAPerson(u, key));
        var xml = RuleAfterAPerson(u, key);

        // saved: a draft; the table's version (what processes take) stays 1 and its history has only that one
        var saved = await c.PutJson($"/api/decisions/{id}", new { key, name = "ماتریس اختیارات", definition = Matrix(d => d.Rules[1].Outputs = ["\"board\""]), note = "سقف منطقه برداشته شد" });
        Assert.Equal(1, saved["version"]!.GetValue<int>());
        Assert.True(saved["draft"]!.GetValue<bool>());
        var table = await c.GetJson($"/api/decisions/{id}");
        Assert.Equal(1, table["version"]!.GetValue<int>());
        Assert.Equal("\"region\"", table["definition"]!["rules"]![1]!["outputs"]![0]!.GetValue<string>());
        Assert.Equal("\"board\"", table["draft"]!["rules"]![1]!["outputs"]![0]!.GetValue<string>());
        Assert.Equal("سقف منطقه برداشته شد", table["draftNote"]!.GetValue<string>());
        Assert.Single((await c.GetJson($"/api/decisions/{id}/versions")).AsArray());
        Assert.True((await c.GetJson("/api/decisions")).AsArray().Single(x => x!["id"]!.GetValue<Guid>() == id)!["hasDraft"]!.GetValue<bool>());
        Assert.Equal("region", (await c.PostJson($"/api/decisions/{id}/test", new { inputs = Loan }))["result"]!.GetValue<string>());

        // the next publish of the process takes the published version, and says a draft is left out (its lint said so before)
        Assert.Contains("decision_draft", Codes((await c.PostJson($"/api/processes/{p.Id}/lint", new { xml }))["issues"]));
        var published = await c.PostJson($"/api/processes/{p.Id}/publish", new { xml });
        Assert.Contains("decision_draft", Codes(published["warnings"]));
        Assert.DoesNotContain("decision_changed", Codes(published["warnings"]));
        Assert.Equal("region", await Level(await Decided(await Current(p.Id), u)));

        // published, the draft is the table's version 2 (with its note); nothing is left to publish
        Assert.Equal(2, (await c.PostJson($"/api/decisions/{id}/publish", new { }))["version"]!.GetValue<int>());
        table = await c.GetJson($"/api/decisions/{id}");
        Assert.Equal(2, table["version"]!.GetValue<int>());
        Assert.Null(table["draft"]);
        Assert.Equal("\"board\"", table["definition"]!["rules"]![1]!["outputs"]![0]!.GetValue<string>());
        var versions = (await c.GetJson($"/api/decisions/{id}/versions")).AsArray();
        Assert.Equal([2, 1], versions.Select(v => v!["version"]!.GetValue<int>()));
        Assert.Equal("سقف منطقه برداشته شد", versions[0]!["note"]!.GetValue<string>());
        var nothing = await c.PostAsJsonAsync($"/api/decisions/{id}/publish", new { });
        Assert.Equal(HttpStatusCode.Conflict, nothing.StatusCode);
        Assert.Equal(1, await app.Database.Db.Scalar<long>(
            "select count(*) from core.audit_log where action = 'decision.published' and object_id = @id", new { id = id.ToString() }));
        // … and still no process decides with it until one is published again
        Assert.Equal("region", await Level(await Decided(await Current(p.Id), u)));

        // the process's lint names the change before it is published, its publish warns of it, and then it decides with version 2
        var change = (await c.PostJson($"/api/processes/{p.Id}/lint", new { xml }))["issues"]!.AsArray().Single(i => i!["code"]!.GetValue<string>() == "decision_changed")!;
        Assert.Contains("نسخهٔ ۱ به نسخهٔ ۲", change["message"]!.GetValue<string>());
        Assert.Equal("authority", change["elementId"]!.GetValue<string>());
        published = await c.PostJson($"/api/processes/{p.Id}/publish", new { xml });
        Assert.Contains("decision_changed", Codes(published["warnings"]));
        Assert.DoesNotContain("decision_draft", Codes(published["warnings"]));
        Assert.Equal("board", await Level(await Decided(await Current(p.Id), u)));
        Assert.DoesNotContain(Codes((await c.PostJson($"/api/processes/{p.Id}/lint", new { xml }))["issues"]), x => x.StartsWith("decision_", StringComparison.Ordinal));

        // a draft is dropped on request (a save equal to the published table leaves none)
        await c.PutJson($"/api/decisions/{id}", new { key, name = "ماتریس اختیارات", definition = Matrix() });
        Assert.NotNull((await c.GetJson($"/api/decisions/{id}"))["draft"]);
        (await c.DeleteAsync($"/api/decisions/{id}/draft")).EnsureSuccessStatusCode();
        Assert.Null((await c.GetJson($"/api/decisions/{id}"))["draft"]);
        Assert.False((await c.PutJson($"/api/decisions/{id}", new { key, name = "ماتریس اختیارات", definition = Matrix(d => d.Rules[1].Outputs = ["\"board\""]) }))["draft"]!.GetValue<bool>());
        Assert.Null((await c.GetJson($"/api/decisions/{id}"))["draft"]);
        Assert.Equal(2, (await c.GetJson($"/api/decisions/{id}"))["version"]!.GetValue<int>());
    }

    /// <summary>
    /// A due time from a table (a step's or the case's): the table of the model's own workspace, at the version the process
    /// version was published with, as a business rule task's — another workspace's table of the same key never sets it, and
    /// an edit of the table reaches the next publish, not the cases of a version published before it.
    /// </summary>
    [DbFact]
    public async Task DueTablesAreThoseOfTheModelsWorkspaceAtTheVersionItWasPublishedWith()
    {
        var c = await Admin();
        var u = await app.CreateUser(Uniq("dg_due"));
        var key = Uniq("sla");
        static JsonNode Sla(string deadline) => new DecisionDefinition
        {
            HitPolicy = "FIRST",
            Inputs = [new() { Id = "product", Expression = "product", Type = "string" }],
            Outputs = [new() { Id = "deadline", Name = "deadline" }],
            Rules = [new() { Inputs = ["-"], Outputs = [$"\"{deadline}\""] }],
        }.ToJson();
        // the same key in another workspace, made first: a table found by its key alone would be this one
        var credit = (await c.PostJson("/api/workspaces", new { name = "فضای مهلت " + key, key = Uniq("due") }))["id"]!.GetValue<Guid>();
        await CreateTable(c, credit, key, Sla("P30D"));
        var id = await CreateTable(c, Seeder.DefaultWorkspaceId, key, Sla("PT4H"));
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.User("s1", B.UserTask(u, new { due = new { decisionKey = key, businessTime = false } }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
            """);
        app.FreezeAt(new DateTime(2026, 11, 4, 10, 0, 0));
        try
        {
            static DateTime T(int hour) => Raval.Core.Persian.Jalali.FromTehran(new DateTime(2026, 11, 4, hour, 0, 0));
            async Task<DateTime?> Due(ProcessRow process) => (await app.OneTask((await app.Start(process, u, new { product = "خودرو" })).InstanceId)).DueAt;
            var p = await app.Deploy(xml);
            Assert.Equal(T(14), await Due(p));
            // publishing pinned the table like a business rule task's
            var usedBy = (await c.GetJson($"/api/decisions/{id}"))["usedBy"]!.AsArray();
            Assert.Contains(usedBy, x => x!["processId"]!.GetValue<Guid>() == p.Id && x["decisionVersion"]!.GetValue<int>() == 1);

            // the table is edited and published: the version published before keeps its deadline, the next publish takes the edit
            await Edit(c, id, key, Sla("PT6H"));
            Assert.Equal(T(14), await Due(p));
            await Publish(p.Id, xml);
            Assert.Equal(T(16), await Due(await Current(p.Id)));

            // the case's deadline in the process settings: a table of another workspace is refused
            var elsewhere = Uniq("sla");
            await CreateTable(c, credit, elsewhere, Sla("P1D"));
            var refused = await c.PutAsJsonAsync($"/api/processes/{p.Id}", new { key = p.Key, name = p.Name, settings = new { due = new { decisionKey = elsewhere } } });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        }
        finally { app.Clock.Reset(); }
    }
}
