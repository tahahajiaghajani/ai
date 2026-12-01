using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Forms;
using Raval.Tests.Bpm;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Automation.Rules;

namespace Raval.Tests.Automation;

/// <summary>Defects found by the review round of automation rules (each test states the expected behaviour).</summary>
public class AutomationReviewTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    private Task<AutomationWorld> World() => AutomationWorld.Of(app);

    private static string Str(JsonNode? n) => n?.GetValue<string>() ?? "";

    // ------------------------------------------------------------------------------------------ outbox gaps

    /// <summary>
    /// U writes first (gets the older xid) but takes its last history id late; T (newer xid) takes a smaller history id
    /// and is still open when the dispatcher reads. T's xid is ≥ the snapshot's xmax, so the snapshot does not list it:
    /// the gap must still be waited for, or T's event is lost for good when it commits.
    /// </summary>
    [DbFact]
    public async Task AnEventCommittedLaterWithASmallerIdIsNotSkippedForever()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "گپ",
            trigger = new { type = "record.updated" },
            actions = new object[] { new { type = "comment", body = "دیده شد" } },
        });
        var records = app.Services.GetRequiredService<IFormRecords>();
        var clerk = AutomationWorld.Ctx(w.ClerkId, "a_clerk");
        var lost = new List<string>();
        // the race needs that no newer transaction of the cluster commits in between; a few tries make it near certain
        for (var attempt = 0; attempt < 5 && lost.Count == 0; attempt++)
        {
            var r1 = await AutomationWorld.Record(w.Clerk, form, new { customer = "یک" });
            var r2 = await AutomationWorld.Record(w.Clerk, form, new { customer = "دو" });
            var r3 = await AutomationWorld.Record(w.Clerk, form, new { customer = "سه" });
            await app.Automate();
            var version = await app.Database.Db.Scalar<int>("select form_version from forms.records where id = @r1", new { r1 });

            await using var cu = await app.Database.Db.OpenAsync();
            await using var cT = await app.Database.Db.OpenAsync();
            await using var txU = await cu.BeginTransactionAsync();
            // U: a transaction that saves two records (an automation run, a task completion …): its xid is taken by the first write
            await records.Save(txU, clerk, form, version, r3, new JsonObject { ["note"] = "U اول" }, new RecordSaveOptions());
            await using var txT = await cT.BeginTransactionAsync();
            // T: a newer transaction takes the next history id and stays open a little
            await records.Save(txT, clerk, form, version, r1, new JsonObject { ["note"] = "T" }, new RecordSaveOptions());
            var tHistory = await cT.ExecuteScalarAsync<long>("select max(id) from forms.record_history where record_id = @r1", new { r1 }, txT);
            // U takes a bigger history id and commits first
            await records.Save(txU, clerk, form, version, r2, new JsonObject { ["note"] = "U دوم" }, new RecordSaveOptions());
            await txU.CommitAsync();
            var tXid = await cT.ExecuteScalarAsync<string>("select pg_current_xact_id()::text", transaction: txT);
            var snap = await app.Database.Db.Scalar<string>("select pg_current_snapshot()::text");
            var d = await app.Dispatch(); // T is still open
            var cursor = await app.Database.Db.Scalar<long>("select history_id from auto.cursor");
            await txT.CommitAsync();
            await app.Automate();

            var runs = await app.Runs(rule);
            if (!runs.Any(r => r.EventKey == "h:" + tHistory))
                lost.Add($"attempt {attempt + 1}: T's event h:{tHistory} was never dispatched — the cursor moved to {cursor} while T (xid {tXid}) was open; " +
                         $"snapshot just before the dispatch {snap} (xmin:xmax:xip); dispatch {d}; events with runs: {string.Join(", ", runs.Select(r => r.EventKey))}");
        }
        Assert.True(lost.Count == 0, string.Join("\n", lost));
    }
}
