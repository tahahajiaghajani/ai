using System.Text;
using System.Text.Json.Nodes;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The users export as the Users page asks for it, and its way back through the importer.</summary>
public class UserExportTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task AnEmptyFilterExportsEveryone()
    {
        await app.User("ux_admin", admin: true);
        var admin = await app.Login("ux_admin");
        await app.User("ux_one");
        await app.User("ux_two");
        // the reported way: the page always sent status= (and q=) even with no filter
        var csv = await admin.GetStringAsync("/api/admin/users/export?format=csv&q=&status=");
        Assert.Contains("ux_one", csv);
        Assert.Contains("ux_two", csv);
        var listed = await admin.GetJson("/api/admin/users?q=&status=&source=");
        Assert.Contains(listed["items"]!.AsArray(), u => u!.Str("username") == "ux_one");
    }
}
