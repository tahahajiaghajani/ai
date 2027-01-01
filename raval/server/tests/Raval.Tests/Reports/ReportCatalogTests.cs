using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Raval.App;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Modules.Reports;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

/// <summary>The report catalogue (<see cref="Catalog"/>) keeps the published forms' datasets for half a minute; a form
/// published after it was read is a dataset at once all the same, on this server and on every other one.</summary>
public sealed class ReportCatalogTests(TestApp app) : IClassFixture<TestApp>
{
    /// <summary>A second server on the test's database (a data folder of its own), as a second node behind a load
    /// balancer; stopped and removed by <paramref name="use"/>'s end.</summary>
    private async Task OnAnotherServer(Func<WebApplication, Task> use)
    {
        var o = app.Options;
        var server = new Npgsql.NpgsqlConnectionStringBuilder(TestDb.ServerConnection); // directly: it listens (RAVAL_TEST_POOLER)
        var options = new RavalOptions
        {
            DataDir = o.DataDir + "-other",
            ConfigFile = Path.Combine(o.DataDir + "-other", "raval.json"),
            Db = { Host = server.Host!, Port = server.Port, Database = o.Db.Database, Username = server.Username!, Password = server.Password },
            Security = { MasterKey = o.Security.MasterKey, WindowsAuth = false },
            Server = { HttpPort = 0, HttpsPort = 0 },
            Ai = { Runtime = "off" },
        };
        Directory.CreateDirectory(options.DataDir);
        var other = ServerHost.Build([], options, s =>
        {
            s.RemoveAll<IAiGateway>();
            s.AddSingleton<IAiGateway>(new FakeAiGateway());
        }, b => b.WebHost.UseTestServer());
        await other.StartPatiently();
        try { await use(other); }
        finally
        {
            await other.StopAsync();
            await other.DisposeAsync();
            try { Directory.Delete(options.DataDir, true); } catch { }
        }
    }

    /// <summary>
    /// Two servers on one database: a form published, renamed or deleted on one is known as it is now to the catalogue of
    /// the other, which had read the forms before, at once — the database announces the change (migration 0192) and the
    /// other server's listener makes its catalogue forget what it read —, not once its half minute is over. A draft saved
    /// is not announced.
    /// </summary>
    [DbFact]
    public async Task AFormChangedOnOneServerIsKnownAsItIsNowToTheOthersAtOnce()
    {
        await app.CreateUser("cat_nodes_admin", admin: true);
        var admin = await app.Login("cat_nodes_admin");
        var ws = await FormsKit.Workspace(admin, "cat_nodes_ws");
        await OnAnotherServer(async other =>
        {
            var catalog = other.Services.GetRequiredService<Catalog>();
            var listener = other.Services.GetRequiredService<SessionListener>();
            await listener.Settled();
            var heard = new List<string>();
            listener.Heard += p => { lock (heard) heard.Add(p); };
            async Task<DatasetDef?> Known() => (await catalog.All()).SingleOrDefault(d => d.Key == "form:cat_nodes");
            Assert.Null(await Known()); // read, and kept, before the form exists

            var id = await FormsKit.Form(admin, ws, "cat_nodes", """{"components": [{"type": "number", "key": "amount", "label": "مبلغ"}]}""");
            await listener.Settled();
            Assert.Equal("فرم cat_nodes", (await Known())?.Label);
            Assert.Contains($"f:{id}", heard);

            // renamed: its dataset is called by the form's title
            await admin.PutJson($"/api/forms/{id}", new { title = "وام‌های شعبه‌ها" });
            await listener.Settled();
            Assert.Equal("وام‌های شعبه‌ها", (await Known())?.Label);

            // a draft saved changes nothing of the dataset: nothing is announced
            var rev = (await admin.GetJson($"/api/forms/{id}"))["draftRev"]!.GetValue<int>();
            lock (heard) heard.Clear();
            await admin.PutJson($"/api/forms/{id}", new { schema = new { components = Array.Empty<object>() }, rev });
            await listener.Settled();
            lock (heard) Assert.DoesNotContain(heard, p => p.StartsWith("f:", StringComparison.Ordinal));

            // deleted: gone
            Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/api/forms/{id}")).StatusCode);
            await listener.Settled();
            Assert.Null(await Known());
        });
    }

    [DbFact]
    public async Task AReportOnAFormPublishedAfterTheCatalogueWasReadIsMadeAtOnce()
    {
        await app.CreateUser("cat_admin", admin: true);
        var admin = await app.Login("cat_admin");
        var ws = await FormsKit.Workspace(admin, "cat_ws");
        // read before the form exists, as the daily insights do when the server starts (and the demo's seeder then made
        // its reports on forms the catalogue did not know: «منبع دادهٔ گزارش پیدا نشد»)
        var catalog = app.Services.GetRequiredService<Catalog>();
        Assert.DoesNotContain(await catalog.All(), d => d.Key == "form:cat_loans");
        await FormsKit.Form(admin, ws, "cat_loans", """{"components": [{"type": "number", "key": "amount", "label": "مبلغ"}]}""");

        var made = await admin.PostAsJsonAsync("/api/reports", new
        {
            workspaceId = ws, title = "وام‌ها", spec = new { dataset = "form:cat_loans", measures = new[] { new { agg = "count" } } },
        });
        Assert.True(made.IsSuccessStatusCode, $"{made.StatusCode}: {await made.Content.ReadAsStringAsync()}");
        Assert.NotNull(await catalog.Get("form:cat_loans"));
        Assert.Contains(await catalog.All(), d => d.Key == "form:cat_loans");
        // an unknown form stays unknown, and so does one not published
        Assert.Null(await catalog.Get("form:cat_nothing"));
        await FormsKit.Form(admin, ws, "cat_draft", """{"components": [{"type": "number", "key": "amount", "label": "مبلغ"}]}""", publish: false);
        Assert.Null(await catalog.Get("form:cat_draft"));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/reports", new
        {
            workspaceId = ws, title = "هیچ", spec = new { dataset = "form:cat_nothing", measures = new[] { new { agg = "count" } } },
        })).StatusCode);
    }
}
