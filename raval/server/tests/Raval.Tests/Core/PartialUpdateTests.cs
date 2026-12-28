using System.Net;
using System.Net.Http.Json;
using Raval.Core.Seed;
using Raval.Tests.Documents;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>Updates that leave a JSON field out keep it (Dapper refuses a null Jsonb parameter; new Jsonb(null) is SQL NULL).</summary>
public class PartialUpdateTests(TestApp app) : IClassFixture<TestApp>
{
    [DbFact]
    public async Task UpdatesWithoutAJsonFieldKeepIt()
    {
        await app.CreateUser("pu_admin", admin: true);
        var admin = await app.Login("pu_admin");
        var manager = await app.CreateUser("pu_manager");

        // the org chart's unit editor sends no attributes
        var unit = (await admin.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "شعبهٔ مرکزی", code = "PU-1", kind = "branch", attributes = new { region = "north" } }))["id"]!.GetValue<Guid>();
        var r1 = await admin.PutAsJsonAsync($"/api/admin/org/units/{unit}", new { name = "شعبهٔ مرکزی", code = "PU-1", kind = "branch", managerId = manager });
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        var saved = await app.Database.Db.One<(Guid? Manager, string? Region)>("select manager_id, attributes->>'region' from iam.org_units where id = @unit", new { unit });
        Assert.Equal(manager, saved.Manager);
        Assert.Equal("north", saved.Region);

        // the form designer's «ذخیرهٔ مشخصات» sends title, description and kind without a schema
        var ws = await DocsApi.Workspace(admin, "pu_ws");
        var form = (await admin.PostJson("/api/forms", new { workspaceId = ws, key = "pu_form", title = "فرم", kind = "list" }))["id"]!.GetValue<Guid>();
        var r2 = await admin.PutAsJsonAsync($"/api/forms/{form}", new { title = "درخواست مرخصی", description = "مرخصی کارکنان", kind = "list" });
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        Assert.Equal("درخواست مرخصی", (await admin.GetJson($"/api/forms/{form}"))["form"]!["title"]!.GetValue<string>());

        // a document renamed without touching its metadata
        var library = await DocsApi.Library(admin, ws, "pu_lib");
        var doc = await DocsApi.UploadId(admin, library, "circular.txt", "بخشنامهٔ آزمایشی");
        var r3 = await admin.PutAsJsonAsync($"/api/documents/{doc}", new { name = "بخشنامه", tags = new[] { "ارزی" } });
        Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
    }
}
