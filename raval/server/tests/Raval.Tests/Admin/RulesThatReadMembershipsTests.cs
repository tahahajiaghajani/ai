using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Seed;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// What a group, business role or org unit carries is also what the rules that read it hand out: a dynamic group whose
/// rule names the group, role or unit (or a unit above it), and an assignment whose condition does — or names such a
/// dynamic group. An administrator who is not a system administrator hands none of that to anyone (global rights) or to
/// themselves (anything) beyond what they hold, whether through a directory mapping, a membership, a business role, a
/// profile change or a move of a unit.
/// </summary>
public class RulesThatReadMembershipsTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly Guid Root = WellKnown.SystemSecurable;

    private async Task<(HttpClient Sys, HttpClient Sec, Guid SecId)> Admins(string prefix)
    {
        await app.User(prefix + "_sys", admin: true);
        var secId = await app.User(prefix + "_sec", levels: [BuiltinLevels.SecurityAdmin]);
        return (await app.Login(prefix + "_sys"), await app.Login(prefix + "_sec"), secId);
    }

    private static async Task<string> Unit(HttpClient sys, object parentId, string name) =>
        (await sys.PostJson("/api/admin/org/units", new { parentId, name })).Str("id");

    private static async Task<string> Group(HttpClient sys, string name) => (await sys.PostJson("/api/admin/groups", new { name })).Str("id");

    /// <summary>A comparison of the condition language: <paramref name="value"/> is a string or a JSON array.</summary>
    private static JsonNode Rule(string field, string op, JsonNode value) => new JsonObject { ["field"] = field, ["op"] = op, ["value"] = value };

    /// <summary>A dynamic group with <paramref name="rule"/>, given <paramref name="rootLevel"/> on the system root.</summary>
    private static async Task<string> Dynamic(HttpClient sys, string name, JsonNode rule, Guid? rootLevel = null)
    {
        var id = (await sys.PostJson("/api/admin/groups", new { name, kind = "dynamic", rule })).Str("id");
        if (rootLevel is { } level) await Grant(sys, Root, "group", id, level);
        return id;
    }

    private static async Task Grant(HttpClient sys, Guid securable, string type, string id, Guid level, JsonNode? condition = null,
        string? scopeUnitId = null, bool includeDescendants = false) =>
        await sys.PostJson($"/api/securables/{securable}/permissions",
            new { principalType = type, principalId = id, permissionLevelId = level, condition, scopeUnitId, includeDescendants });

    private static async Task<int> MapDepartment(HttpClient c, string department, string unit)
    {
        var form = (await c.GetJson("/api/admin/settings/directory")).AsObject();
        form["unitMappings"]!.AsArray().Add(new JsonObject { ["department"] = department, ["orgUnitId"] = unit });
        return await c.Status(HttpMethod.Put, "/api/admin/settings/directory", form);
    }

    private static async Task<int> MapGroup(HttpClient c, string directoryGroup, string group)
    {
        var form = (await c.GetJson("/api/admin/settings/directory")).AsObject();
        form["groupMappings"]!.AsArray().Add(new JsonObject { ["directoryGroup"] = directoryGroup, ["groupId"] = group });
        return await c.Status(HttpMethod.Put, "/api/admin/settings/directory", form);
    }

    private async Task<Guid> Workspace(HttpClient sys, string key, string name)
    {
        var ws = Guid.Parse((await sys.PostJson("/api/workspaces", new { key, name })).Str("id"));
        return await app.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
    }

    [DbFact]
    public async Task ADirectoryMappingCountsTheRulesItsUnitOrGroupSatisfies()
    {
        var (sys, sec, _) = await Admins("rm");
        var ai = BuiltinLevels.AiAdmin.Id;

        // the reported way: a unit no grant names, whose people a dynamic group makes AI administrators — mapping a
        // department onto it does the same for that department's people at their next sign-in
        var credit = await Unit(sys, Seeder.RootOrgUnit, "اعتبارات (قاعده)");
        await Dynamic(sys, "کارکنان اعتبارات (قاعده)", Rule("user.orgUnitId", "eq", credit), ai);
        Assert.Equal(403, await MapDepartment(sec, "اعتبارات", credit));
        // a unit below one a rule names by its path
        var branches = await Unit(sys, Seeder.RootOrgUnit, "شعب (قاعده)");
        var north = await Unit(sys, branches, "شعبهٔ شمال (قاعده)");
        await Dynamic(sys, "کارکنان شعب (قاعده)", Rule("user.orgUnitPath", "contains", branches), ai);
        Assert.Equal(403, await MapDepartment(sec, "شمال", north));
        // a unit a grant's condition names
        var vault = await Unit(sys, Seeder.RootOrgUnit, "خزانه (قاعده)");
        var staff = await Group(sys, "همهٔ کارکنان (قاعده)");
        await Grant(sys, Root, "group", staff, ai, condition: Rule("user.orgUnitId", "in", new JsonArray(vault)));
        Assert.Equal(403, await MapDepartment(sec, "خزانه", vault));

        // a group a dynamic rule names
        var tellers = await Group(sys, "تحویلداران (قاعده)");
        await Dynamic(sys, "تحویلداران پویا (قاعده)", Rule("user.groups", "contains", tellers), ai);
        Assert.Equal(403, await MapGroup(sec, "Tellers", tellers));
        // a group a grant's condition reads through the dynamic group it fills
        var clerks = await Group(sys, "کارمندان (قاعده)");
        var clerksRule = await Dynamic(sys, "کارمندان پویا (قاعده)", Rule("user.groups", "contains", clerks));
        var everyone = await Group(sys, "همه (قاعده)");
        await Grant(sys, Root, "group", everyone, ai, condition: Rule("user.groups", "contains", clerksRule));
        Assert.Equal(403, await MapGroup(sec, "Clerks", clerks));
        Assert.Empty((await sec.GetJson("/api/admin/settings/directory"))["unitMappings"]!.AsArray());
        Assert.Empty((await sec.GetJson("/api/admin/settings/directory"))["groupMappings"]!.AsArray());

        // a rule that leaves a unit out takes from whoever is placed in it what it gives the others (as a deny would)
        var aside = await Unit(sys, Seeder.RootOrgUnit, "کنار (قاعده)");
        var outsideAside = new JsonObject { ["all"] = new JsonArray(Rule("user.orgUnitId", "ne", aside), Rule("user.attributes.post", "eq", "بازرس")) };
        await Dynamic(sys, "بازرسان بیرون از کنار (قاعده)", outsideAside, BuiltinLevels.Auditor.Id);
        Assert.Equal(403, await MapDepartment(sec, "کنار", aside));

        // a unit or group no rule names (rules that name other units only) is theirs to map
        var plainUnit = await Unit(sys, Seeder.RootOrgUnit, "عمومی (قاعده)");
        Assert.Equal(200, await MapDepartment(sec, "عمومی", plainUnit));
        Assert.Equal(200, await MapGroup(sec, "Staff", await Group(sys, "عمومی (قاعده)")));
    }

    [DbFact]
    public async Task AMembershipOrBusinessRoleCountsTheRulesThatReadIt()
    {
        var (sys, sec, secId) = await Admins("rb");
        var clerkId = await app.User("rb_clerk");
        var ai = BuiltinLevels.AiAdmin.Id;

        // the reported way: a group no grant names, whose members a dynamic rule makes AI administrators
        var loans = await Group(sys, "وام (عضویت)");
        await Dynamic(sys, "وام پویا (عضویت)", Rule("user.groups", "contains", loans), ai);
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{loans}/members", new { userIds = new[] { clerkId } }));
        // a business role the same way
        var head = (await sys.PostJson("/api/admin/org/roles", new { code = "rb_head", name = "رئیس (عضویت)" })).Str("id");
        await Dynamic(sys, "رئیسان پویا (عضویت)", Rule("user.roles", "contains", head), ai);
        Assert.Equal(403, await sec.Status(HttpMethod.Post, "/api/admin/org/holders", new { userId = clerkId, roleId = head }));

        // for themselves, on every securable: a dynamic rule on a group that has full control of a workspace
        var ws = await Workspace(sys, "rb-audit", "حسابرسی (عضویت)");
        var auditors = await Group(sys, "حسابرسان (عضویت)");
        await Grant(sys, ws, "group", await Dynamic(sys, "حسابرسان پویا (عضویت)", Rule("user.groups", "contains", auditors)), BuiltinLevels.FullControl.Id);
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{auditors}/members", new { userIds = new[] { secId } }));
        // and a condition on a grant of that workspace that names the group
        var reviewers = await Group(sys, "بازبینان (عضویت)");
        var everyone = await Group(sys, "همه (عضویت)");
        await sys.PostJson($"/api/admin/groups/{everyone}/members", new { userIds = new[] { secId } });
        await Grant(sys, ws, "group", everyone, BuiltinLevels.Design.Id, condition: Rule("user.groups", "contains", reviewers));
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{reviewers}/members", new { userIds = new[] { secId } }));
        Assert.False((await app.Get<AccessService>().Effective(app.Ctx(secId), ws)).Has(Perm.ViewItems));

        // other people's memberships carry only global rights for them, and a group no rule reads is theirs to join
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{auditors}/members", new { userIds = new[] { clerkId } }));
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{await Group(sys, "ساده (عضویت)")}/members", new { userIds = new[] { secId } }));
    }

    [DbFact]
    public async Task AProfileChangeCountsConditionsOnTheDynamicGroupsItFlips()
    {
        var (sys, sec, secId) = await Admins("rp");
        var ws = await Workspace(sys, "rp-vault", "خزانه (مشخصات)");
        // senior staff are a dynamic group by grade; the security team's grant on the workspace holds for its seniors
        var seniors = await Dynamic(sys, "ارشدها (مشخصات)", Rule("user.attributes.grade", "eq", "ارشد"));
        var team = await Group(sys, "تیم امنیت (مشخصات)");
        await sys.PostJson($"/api/admin/groups/{team}/members", new { userIds = new[] { secId } });
        await Grant(sys, ws, "group", team, BuiltinLevels.FullControl.Id, condition: Rule("user.groups", "contains", seniors));

        // the reported way: their own grade raised, which puts them in «seniors» and so gives them full control
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/users/{secId}/attributes", new { attributes = new { grade = "ارشد" } }));
        Assert.False((await app.Get<AccessService>().Effective(app.Ctx(secId), ws)).Has(Perm.ManagePermissions));
        // a grade that puts them in no such group is theirs to set
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/users/{secId}/attributes", new { attributes = new { grade = "پایه" } }));
    }

    [DbFact]
    public async Task MovingAUnitCountsTheRulesThatReadItsPath()
    {
        var (sys, sec, secId) = await Admins("rv");
        var ai = BuiltinLevels.AiAdmin.Id;
        var region = await Unit(sys, Seeder.RootOrgUnit, "منطقهٔ شمال (جابه‌جایی)");
        await Dynamic(sys, "کارکنان منطقهٔ شمال (جابه‌جایی)", Rule("user.orgUnitPath", "contains", region), ai);
        var branch = await Unit(sys, Seeder.RootOrgUnit, "شعبهٔ مرکزی (جابه‌جایی)");

        // the reported way: a branch moved under the region makes its people AI administrators, and out of it takes that away
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{branch}/move", new { parentId = region }));
        var inside = await Unit(sys, region, "شعبهٔ ساحلی (جابه‌جایی)");
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{inside}/move", new { parentId = Seeder.RootOrgUnit }));
        // so does a business role granted in the region "with sub-units" to whoever holds it in the branch
        var east = await Unit(sys, Seeder.RootOrgUnit, "منطقهٔ شرق (جابه‌جایی)");
        var head = (await sys.PostJson("/api/admin/org/roles", new { code = "rv_head", name = "رئیس شعبه (جابه‌جایی)" })).Str("id");
        await Grant(sys, Root, "role", head, ai, scopeUnitId: east, includeDescendants: true);
        await sys.PostJson("/api/admin/org/holders", new { userId = await app.User("rv_head"), roleId = head, orgUnitId = branch });
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{branch}/move", new { parentId = east }));
        // and for themselves, on every securable: a business role they hold in a unit, granted in a region "with sub-units"
        var west = await Unit(sys, Seeder.RootOrgUnit, "منطقهٔ غرب (جابه‌جایی)");
        var desk = await Unit(sys, Seeder.RootOrgUnit, "میز اعتبارات (جابه‌جایی)");
        var deputy = (await sys.PostJson("/api/admin/org/roles", new { code = "rv_deputy", name = "معاون (جابه‌جایی)" })).Str("id");
        await Grant(sys, await Workspace(sys, "rv-west", "غرب (جابه‌جایی)"), "role", deputy, BuiltinLevels.FullControl.Id, scopeUnitId: west, includeDescendants: true);
        await sys.PostJson("/api/admin/org/holders", new { userId = secId, roleId = deputy, orgUnitId = desk });
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{desk}/move", new { parentId = west }));

        // a region no rule or grant reads takes the branch and the desk in
        var south = await Unit(sys, Seeder.RootOrgUnit, "منطقهٔ جنوب (جابه‌جایی)");
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{branch}/move", new { parentId = south }));
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{desk}/move", new { parentId = south }));
    }
}
