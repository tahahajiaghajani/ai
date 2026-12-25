using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Raval.Modules.Reports;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

/// <summary>The report catalogue (<see cref="Catalog"/>) keeps the published forms' datasets for half a minute; a form
/// published after it was read is a dataset at once all the same.</summary>
public sealed class ReportCatalogTests(TestApp app) : IClassFixture<TestApp>
{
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
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        var made = await admin.PostAsJsonAsync("/api/reports", new
        {
            workspaceId = ws, title = "وام‌ها", spec = new { dataset = "form:cat_loans", measures = new[] { new { agg = "count" } } },
        });
        Assert.True(made.IsSuccessStatusCode, $"{made.StatusCode}: {await made.Content.ReadAsStringAsync()}");
        Assert.NotNull(await catalog.Get("form:cat_loans"));
        // an unknown form stays unknown
        Assert.Null(await catalog.Get("form:cat_nothing"));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/reports", new
        {
            workspaceId = ws, title = "هیچ", spec = new { dataset = "form:cat_nothing", measures = new[] { new { agg = "count" } } },
        })).StatusCode);
    }
}
