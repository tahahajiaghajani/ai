using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The administration home counts what the reports it links to list.</summary>
public class AdminOverviewTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task EveryoneGrantsCountWhatTheOversharingReportLists()
    {
        await app.User("ov_admin", admin: true);
        var admin = await app.Login("ov_admin");
        async Task<(long Home, int Report)> Counts() => (
            (await admin.GetJson("/api/admin/overview"))["everyoneGrants"]!.GetValue<long>(),
            (await admin.GetJson("/api/admin/access/oversharing"))["summary"]!["everyone"]!.GetValue<int>());

        // the reported way: a fresh install, whose public workspace lets everyone submit and start (no data exposed)
        Assert.Equal((0L, 0), await Counts());

        // a workspace everyone may read is overshared in both places
        var ws = (await admin.PostJson("/api/workspaces", new { key = "ov-open", name = "باز برای همه" })).Str("id");
        var securable = await app.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws::uuid", new { ws });
        await admin.PostJson($"/api/securables/{securable}/permissions", new { principalType = "everyone", permissionLevelId = BuiltinLevels.ReadLevel.Id });
        Assert.Equal((1L, 1), await Counts());
    }
}
