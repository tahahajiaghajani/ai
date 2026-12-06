using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Seed;
using Raval.Modules.Identity;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// Static separation of duties on every path that gives a person something a rule names: dynamic groups (a profile
/// change, a rule change, a move in the org chart), rules on permission levels held on one securable (documents and
/// folders moved under it too), edits of rules, documented exceptions with an expiry, what the directory's sync reports
/// and a watch that tells it and finds what was made where nobody checks.
/// </summary>
public class SodTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static JsonNode Rule(string json) => JsonNode.Parse(json)!;

    private Task<bool> Audited(string action, Guid user) =>
        app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = @action and object_id = @id)", new { action, id = user.ToString() });

    private async Task<Guid> Workspace(Guid owner, string title)
    {
        var securables = app.Get<Securables>();
        var id = Guid.Empty;
        await app.Db.Tx(async (c, tx) => id = await securables.Create(tx, "workspace", null, title, owner, null));
        await app.Db.Exec("update iam.securables set inherits = false, acl_id = id where id = @id", new { id });
        app.Get<AccessService>().InvalidateSecurables();
        return id;
    }

    private static object Grant(string type, object id, Guid level, string effect = "allow") =>
        new { principalType = type, principalId = id, permissionLevelId = level, effect };

    private static JsonObject? Violation(JsonNode violations, string rule, Guid user) =>
        violations.AsArray().FirstOrDefault(v => v!["rule"].Str("name") == rule)?["users"]!.AsArray().FirstOrDefault(u => u.Str("id") == user.ToString())?.AsObject();

    private async Task<JsonObject> LastAudit(string action, string objectId) => JsonNode.Parse((await app.Db.Scalar<string>(
        "select details::text from core.audit_log where action = @action and object_id = @objectId order by id desc limit 1", new { action, objectId }))!)!.AsObject();

    private async Task Watch()
    {
        var job = await app.Get<JobQueue>().Enqueue(Lanes.System, SodWatchJob.KindName, new { });
        Assert.Equal("done", (await app.WaitJob(job)).Status);
    }

    private Task<int> Notices(Guid user) =>
        app.Db.Scalar<int>("select count(*)::int from core.notifications where user_id = @user and kind = 'sod.violation'", new { user });

    [DbFact]
    public async Task DynamicMembershipsAreHeldToTheRules()
    {
        await app.User("sx_admin", admin: true);
        var admin = await app.Login("sx_admin");
        var aliId = await app.User("sx_ali");
        var entry = (await admin.PostJson("/api/admin/org/roles", new { code = "sx_entry", name = "ثبت پرداخت (پویا)" })).Str("id");
        var desk = (await admin.PostJson("/api/admin/groups", new { name = "میز تأیید (پویا)", kind = "dynamic", rule = Rule("""{"field":"user.attributes.desk","op":"eq","value":"approve"}""") })).Str("id");
        await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید (پویا)", leftType = "role", leftId = entry, rightType = "group", rightId = desk, enforcement = "block" });
        await admin.PostJson("/api/admin/org/holders", new { userId = aliId, roleId = entry });

        // a profile change that puts Ali in the dynamic group is refused, and the refusal is audited
        var refused = await admin.Send(HttpMethod.Put, $"/api/admin/users/{aliId}/attributes", new { attributes = new { desk = "approve" } });
        Assert.Equal(409, refused.Status);
        Assert.Equal("sod_conflict", refused.Body.Str("code"));
        Assert.Null(await app.Db.Scalar<string>("select attributes->>'desk' from iam.users where id = @aliId", new { aliId }));
        Assert.True(await Audited("sod.blocked", aliId));
        // an attribute the rule does not read goes through
        Assert.Equal(200, await admin.Status(HttpMethod.Put, $"/api/admin/users/{aliId}/attributes", new { attributes = new { desk = "entry" } }));

        // so is a change of the group's rule that takes Ali in
        var before = """{"field":"user.attributes.desk","op":"eq","value":"approve"}""";
        var changed = await admin.Send(HttpMethod.Put, $"/api/admin/groups/{desk}", new { name = "میز تأیید (پویا)", rule = Rule("""{"field":"user.username","op":"eq","value":"sx_ali"}""") });
        Assert.Equal(409, changed.Status);
        Assert.True(JsonNode.DeepEquals(Rule(before), Rule((await app.Db.Scalar<string>("select rule::text from iam.groups where id = @desk::uuid", new { desk }))!)));

        // and a move to the unit a rule names
        var unit = (await admin.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "ادارهٔ تأیید پرداخت", kind = "department" })).Str("id");
        var byUnit = (await admin.PostJson("/api/admin/groups", new { name = "کارکنان ادارهٔ تأیید", kind = "dynamic", rule = Rule($$"""{"field":"user.orgUnitId","op":"eq","value":"{{unit}}"}""") })).Str("id");
        await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و ادارهٔ تأیید", leftType = "role", leftId = entry, rightType = "group", rightId = byUnit, enforcement = "block" });
        Assert.Equal(409, await admin.Status(HttpMethod.Put, $"/api/admin/users/{aliId}", new { username = "sx_ali", displayName = "sx_ali", orgUnitId = unit }));
        Assert.Null(await app.Db.Scalar<Guid?>("select org_unit_id from iam.users where id = @aliId", new { aliId }));
        // someone new the group takes in holds nothing else: created
        Assert.Equal(200, await admin.Status(HttpMethod.Post, "/api/admin/users", new { username = "sx_new", displayName = "تازه", orgUnitId = unit }));

        // a unit moved under the unit a rule names takes its people along
        var team = (await admin.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "میز پرداخت", kind = "team" })).Str("id");
        Assert.Equal(200, await admin.Status(HttpMethod.Put, $"/api/admin/users/{aliId}", new { username = "sx_ali", displayName = "sx_ali", orgUnitId = team }));
        var under = (await admin.PostJson("/api/admin/groups", new { name = "زیر ادارهٔ تأیید", kind = "dynamic", rule = Rule($$"""{"field":"user.orgUnitPath","op":"contains","value":"{{unit}}"}""") })).Str("id");
        await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و زیرمجموعهٔ تأیید", leftType = "role", leftId = entry, rightType = "group", rightId = under, enforcement = "block" });
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/org/units/{team}/move", new { parentId = unit }));
        Assert.Equal(Seeder.RootOrgUnit, await app.Db.Scalar<Guid>("select parent_id from iam.org_units where id = @team::uuid", new { team }));
    }

    [DbFact]
    public async Task RulesOnLevelsHeldOnOneSecurable()
    {
        var adminId = await app.User("sl_admin", admin: true);
        var admin = await app.Login("sl_admin");
        var clerkId = await app.User("sl_clerk", displayName: "کارمند پرداخت");
        var bossId = await app.User("sl_boss", displayName: "رئیس خزانه");
        var ws = await Workspace(adminId, "فهرست پرداخت‌ها");
        // a level that only approves: the built-in «تأیید» includes every right of «مشارکت»
        var approveOnly = Guid.Parse((await admin.PostJson("/api/permission-levels", new { code = "sl_approve_only", name = "فقط تأیید", scope = "object", permissions = new[] { "browse", "view", "approve" } })).Str("id"));
        var contribute = BuiltinLevels.ContributeLevel.Id;

        // a rule on levels names two levels and the securable; on an item only object levels count
        Assert.Equal(422, await admin.Status(HttpMethod.Post, "/api/admin/sod/rules", new { name = "ناقص", leftType = "level", leftId = contribute, rightType = "level", rightId = approveOnly }));
        Assert.Equal(422, await admin.Status(HttpMethod.Post, "/api/admin/sod/rules", new { name = "ناهمگون", leftType = "level", leftId = contribute, rightType = "role", rightId = approveOnly, securableId = ws }));
        Assert.Equal(400, await admin.Status(HttpMethod.Post, "/api/admin/sod/rules", new { name = "سامانه‌ای", leftType = "level", leftId = contribute, rightType = "level", rightId = BuiltinLevels.Auditor.Id, securableId = ws }));
        var rule = (await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید روی فهرست پرداخت", leftType = "level", leftId = contribute, rightType = "level", rightId = approveOnly, securableId = ws, enforcement = "block" })).Str("id");
        var view = (await admin.GetJson("/api/admin/sod/rules")).AsArray().Single(r => r.Str("id") == rule)!;
        Assert.Equal("مشارکت", view.Str("leftName"));
        Assert.Equal("فقط تأیید", view.Str("rightName"));
        Assert.Equal("فهرست پرداخت‌ها", view.Str("securableTitle"));

        // one level is fine; the other one too is refused (and audited), on the permissions page and through a group
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("user", clerkId, contribute)));
        var refused = await admin.Send(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("user", clerkId, approveOnly));
        Assert.Equal(409, refused.Status);
        Assert.Equal("sod_conflict", refused.Body.Str("code"));
        Assert.Contains("کارمند پرداخت", refused.Body.Str("title"));
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from iam.role_assignments where securable_id = @ws and permission_level_id = @approveOnly", new { ws, approveOnly }));
        Assert.True(await Audited("sod.blocked", clerkId));
        var approvers = (await admin.PostJson("/api/admin/groups", new { name = "تأییدکنندگان فهرست" })).Str("id");
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("group", approvers, approveOnly)));
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{approvers}/members", new { userIds = new[] { clerkId } }));

        // a deny that always applies withholds the level; taking the deny back gives it
        var deny = (await admin.PostJson($"/api/securables/{ws}/permissions", Grant("user", clerkId, approveOnly, "deny"))).Str("id");
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{approvers}/members", new { userIds = new[] { clerkId } }));
        Assert.Equal(409, await admin.Status(HttpMethod.Delete, $"/api/securables/{ws}/permissions/{deny}"));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.role_assignments where id = @deny::uuid)", new { deny }));

        // rights given where nobody checks (here: straight into the table) show as a violation: full control holds both,
        // a system administrator's bypass of the ACL is not a grant
        await app.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @ws, 'user', @bossId, @level)",
            new { ws, bossId, level = BuiltinLevels.FullControl.Id });
        app.Get<AccessService>().InvalidateSecurables();
        var violations = await admin.GetJson("/api/admin/sod/violations");
        Assert.NotNull(Violation(violations, "ثبت و تأیید روی فهرست پرداخت", bossId));
        Assert.Null(Violation(violations, "ثبت و تأیید روی فهرست پرداخت", clerkId));
        Assert.Null(Violation(violations, "ثبت و تأیید روی فهرست پرداخت", adminId));

        // a level a rule names goes with the rule when it is deleted
        var spare = (await admin.PostJson("/api/permission-levels", new { code = "sl_spare", name = "یدکی", scope = "object", permissions = new[] { "view" } })).Str("id");
        var spareRule = (await admin.PostJson("/api/admin/sod/rules", new { name = "یدکی و مشارکت", leftType = "level", leftId = spare, rightType = "level", rightId = contribute, securableId = ws })).Str("id");
        await admin.DeleteJson($"/api/permission-levels/{spare}");
        Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from iam.sod_rules where id = @spareRule::uuid)", new { spareRule }));
    }

    /// <summary>
    /// An exception runs to the end of the day chosen, and the form offers days up to a year (leap day included) ahead in
    /// Tehran: the last of them is accepted whatever the hour, the day after it is not.
    /// </summary>
    [DbFact]
    public async Task AnExceptionRunsToTheLastDayTheFormOffers()
    {
        await app.User("sy_admin", admin: true);
        var admin = await app.Login("sy_admin");
        var clerkId = await app.User("sy_clerk", displayName: "کارمند سال");
        var left = (await admin.PostJson("/api/admin/groups", new { name = "ثبت سال" })).Str("id");
        var right = (await admin.PostJson("/api/admin/groups", new { name = "تأیید سال" })).Str("id");
        var rule = (await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید سال", leftType = "group", leftId = left, rightType = "group", rightId = right })).Str("id");
        var today = Jalali.ToTehran(DateTime.UtcNow).Date;
        object Accept(int days) => new { ruleId = rule, userId = clerkId, reason = "شعبهٔ تک‌نفره", expiresAt = today.AddDays(days).ToString("yyyy-MM-dd") };
        Assert.Equal(422, await admin.Status(HttpMethod.Post, "/api/admin/sod/exceptions", Accept(SodService.MaxExceptionDays + 1)));
        var (status, body) = await admin.Send(HttpMethod.Post, "/api/admin/sod/exceptions", Accept(SodService.MaxExceptionDays));
        Assert.True(status == 200, $"{status} {body?.ToJsonString()}");
        var ends = await app.Db.Scalar<DateTime>("select expires_at from iam.sod_exceptions where id = @id", new { id = Guid.Parse(body.Str("id")) });
        Assert.Equal(today.AddDays(SodService.MaxExceptionDays + 1), Jalali.ToTehran(ends.AddSeconds(1)).Date);

        // the limit is the end of a Tehran day, whatever the hour the exception is accepted at
        foreach (var hour in new[] { 0, 10, 20, 21, 23 })
        {
            var at = new DateTime(2027, 3, 1, hour, 30, 0, DateTimeKind.Utc);
            var day = Jalali.ToTehran(at).Date.AddDays(SodService.MaxExceptionDays);
            var latest = SodService.LatestExceptionEnd(at);
            Assert.Equal(day, Jalali.ToTehran(latest).Date);
            Assert.Equal(day.AddDays(1), Jalali.ToTehran(latest.AddSeconds(1)).Date);
        }
    }

    [DbFact]
    public async Task ALevelRuleOnAListHoldsOnItsItems()
    {
        var adminId = await app.User("si_admin", admin: true);
        var admin = await app.Login("si_admin");
        var clerkId = await app.User("si_clerk", displayName: "کارمند پرداخت i");
        var bossId = await app.User("si_boss", displayName: "رئیس خزانه i");
        var designerId = await app.User("si_designer", displayName: "طراح i");
        var designer = await app.Login("si_designer");
        var access = app.Get<AccessService>();
        var securables = app.Get<Securables>();
        Guid ws = default, list = default, payment = default, other = default;
        await app.Db.Tx(async (c, tx) =>
        {
            ws = await securables.Create(tx, "workspace", null, "si-ws", adminId, null);
            list = await securables.Create(tx, "form", ws, "فهرست پرداخت i", adminId, ws);
            payment = await securables.Create(tx, "record", list, "پرداخت ۹۹", adminId, ws);
            other = await securables.Create(tx, "record", list, "پرداخت ۱۰۰", adminId, ws);
        });
        access.InvalidateSecurables();
        var approveOnly = Guid.Parse((await admin.PostJson("/api/permission-levels", new { code = "si_approve_only", name = "فقط تأیید (فهرست)", scope = "object", permissions = new[] { "browse", "view", "approve" } })).Str("id"));
        var contribute = BuiltinLevels.ContributeLevel.Id;
        // the payments list has permissions of its own: the clerk contributes, a designer designs (and may share)
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{list}/permissions", Grant("user", clerkId, contribute)));
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{list}/permissions", Grant("user", designerId, BuiltinLevels.Design.Id)));
        const string name = "ثبت و تأیید پرداخت (فهرست)";
        await admin.PostJson("/api/admin/sod/rules", new { name, leftType = "level", leftId = contribute, rightType = "level", rightId = approveOnly, securableId = list, enforcement = "block" });
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/securables/{list}/permissions", Grant("user", clerkId, approveOnly)));

        // a payment of the list given permissions of its own is held to the list's rule: shared or granted, refused
        var shared = await designer.Send(HttpMethod.Post, $"/api/securables/{payment}/permissions",
            new { principalType = "user", principalId = clerkId, permissionLevelId = approveOnly, breakInheritance = true });
        Assert.True(shared.Status == 409, $"{shared.Status} {shared.Body?.ToJsonString()}");
        Assert.Equal("sod_conflict", shared.Body.Str("code"));
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/securables/{payment}/permissions", Grant("user", clerkId, approveOnly)));
        access.InvalidateSecurables();
        Assert.False((await access.EffectiveFor(clerkId, payment, null)).Has(Perm.ApproveItems));
        // someone who contributes nowhere on it may approve a payment
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{payment}/permissions", Grant("user", bossId, approveOnly)));

        // and a group that approves on another payment, when the clerk joins it
        var approvers = (await admin.PostJson("/api/admin/groups", new { name = "تأییدکنندگان پرداخت ۱۰۰" })).Str("id");
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{other}/permissions", Grant("group", approvers, approveOnly)));
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{approvers}/members", new { userIds = new[] { clerkId } }));

        // what nobody checked (written straight into a payment's permissions) shows as a violation of the list's rule
        Assert.Null(Violation(await admin.GetJson("/api/admin/sod/violations"), name, clerkId));
        await app.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @other, 'user', @clerkId, @approveOnly)",
            new { other, clerkId, approveOnly });
        access.InvalidateSecurables();
        Assert.NotNull(Violation(await admin.GetJson("/api/admin/sod/violations"), name, clerkId));
        Assert.Null(Violation(await admin.GetJson("/api/admin/sod/violations"), name, bossId));
    }

    [DbFact]
    public async Task TakingADenyBackAnyWayIsHeldToTheRules()
    {
        var adminId = await app.User("sd_admin", admin: true);
        var admin = await app.Login("sd_admin");
        var ownerId = await app.User("sd_owner", displayName: "رئیس شعبه");
        var owner = await app.Login("sd_owner");
        var approveOnly = Guid.Parse((await admin.PostJson("/api/permission-levels", new { code = "sd_approve_only", name = "فقط تأیید (منع)", scope = "object", permissions = new[] { "browse", "view", "approve" } })).Str("id"));
        var contribute = BuiltinLevels.ContributeLevel.Id;
        var access = app.Get<AccessService>();
        var past = DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd");

        // a clerk who contributes to a list under a rule against also approving on it, kept from approving by a deny
        // (<paramref name="deny"/>) while in a group that approves on it
        async Task<(Guid Ws, Guid Clerk, string Rule, string Approvers)> Clerk(string tag, Func<Guid, Guid, Task> deny)
        {
            var clerk = await app.User($"sd_{tag}", displayName: $"کارمند {tag}");
            var ws = await Workspace(adminId, $"فهرست {tag}");
            var rule = $"ثبت و تأیید {tag}";
            await admin.PostJson("/api/admin/sod/rules", new { name = rule, leftType = "level", leftId = contribute, rightType = "level", rightId = approveOnly, securableId = ws, enforcement = "block" });
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("user", clerk, contribute)));
            await deny(ws, clerk);
            var approvers = (await admin.PostJson("/api/admin/groups", new { name = $"تأییدکنندگان {tag}" })).Str("id");
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("group", approvers, approveOnly)));
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{approvers}/members", new { userIds = new[] { clerk } }));
            return (ws, clerk, rule, approvers);
        }
        // nothing taken: the clerk still cannot approve and holds both levels nowhere
        async Task Unchanged((Guid Ws, Guid Clerk, string Rule, string Approvers) c)
        {
            access.InvalidatePrincipals();
            access.InvalidateSecurables();
            Assert.False((await access.EffectiveFor(c.Clerk, c.Ws, null)).Has(Perm.ApproveItems));
            Assert.Null(Violation(await admin.GetJson("/api/admin/sod/violations"), c.Rule, c.Clerk));
        }
        async Task Refused((int Status, JsonNode? Body) r, (Guid Ws, Guid Clerk, string Rule, string Approvers) c)
        {
            Assert.True(r.Status == 409, $"{r.Status} {r.Body?.ToJsonString()}");
            Assert.Equal("sod_conflict", r.Body.Str("code"));
            await Unchanged(c);
        }
        async Task<string> Line(string review, Func<JsonNode, bool> which) =>
            (await admin.GetJson($"/api/access-reviews/{review}"))["lines"]!.AsArray().First(l => which(l!))!.Str("id");

        // the deny is on a group: leaving it, by its owner (no administration rights) or an administrator, ending the
        // membership, deleting the group, or an access review of its members that removes the clerk
        var trainees = "";
        var a = await Clerk("a", async (ws, clerk) =>
        {
            trainees = (await admin.PostJson("/api/admin/groups", new { name = "کارآموزان a", owners = new[] { ownerId } })).Str("id");
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{trainees}/members", new { userIds = new[] { clerk } }));
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("group", trainees, approveOnly, "deny")));
        });
        await Refused(await owner.Send(HttpMethod.Delete, $"/api/admin/groups/{trainees}/members/{a.Clerk}"), a);
        await Refused(await admin.Send(HttpMethod.Delete, $"/api/admin/groups/{trainees}/members/{a.Clerk}"), a);
        await Refused(await admin.Send(HttpMethod.Put, $"/api/admin/groups/{trainees}/members/{a.Clerk}", new { expiresAt = past }), a);
        await Refused(await admin.Send(HttpMethod.Delete, $"/api/admin/groups/{trainees}"), a);
        Assert.True(await Audited("sod.blocked", a.Clerk));
        var members = (await admin.PostJson("/api/admin/access-reviews", new { kind = "group", groupId = trainees, reviewerId = adminId, defaultDecision = "keep" })).Str("id");
        await admin.PutJson($"/api/access-reviews/{members}/items/{await Line(members, l => l.Str("principalId") == a.Clerk.ToString())}", new { decision = "remove" });
        await Refused(await admin.Send(HttpMethod.Post, $"/api/access-reviews/{members}/complete", new { }), a);
        Assert.Equal("open", await app.Db.Scalar<string>("select status from iam.access_reviews where id = @members::uuid", new { members }));

        // the deny is on a group above the clerk's: taking the clerk's group out of it
        string cohort = "", parent = "";
        var e = await Clerk("e", async (ws, clerk) =>
        {
            parent = (await admin.PostJson("/api/admin/groups", new { name = "کارآموزان e" })).Str("id");
            cohort = (await admin.PostJson("/api/admin/groups", new { name = "دورهٔ e" })).Str("id");
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{cohort}/members", new { userIds = new[] { clerk } }));
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{parent}/children", new { groupId = cohort }));
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("group", parent, approveOnly, "deny")));
        });
        await Refused(await admin.Send(HttpMethod.Delete, $"/api/admin/groups/{parent}/children/{cohort}"), e);

        // the deny is on a business role: giving it up, ending the holding, deleting the role
        string role = "", holding = "";
        var c = await Clerk("c", async (ws, clerk) =>
        {
            role = (await admin.PostJson("/api/admin/org/roles", new { code = "sd_trainee", name = "کارآموز c" })).Str("id");
            holding = (await admin.PostJson("/api/admin/org/holders", new { userId = clerk, roleId = role })).Str("id");
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("role", role, approveOnly, "deny")));
        });
        await Refused(await admin.Send(HttpMethod.Delete, $"/api/admin/org/holders/{holding}"), c);
        await Refused(await admin.Send(HttpMethod.Put, $"/api/admin/org/holders/{holding}", new { validTo = past }), c);
        await Refused(await admin.Send(HttpMethod.Delete, $"/api/admin/org/roles/{role}"), c);

        // the deny is the clerk's own, the one the permissions page refuses to take back: an access review that removes it
        // is refused as well; one that applies itself leaves that line, noted, and applies the rest
        var deny = "";
        var f = await Clerk("f", async (ws, clerk) => deny = (await admin.PostJson($"/api/securables/{ws}/permissions", Grant("user", clerk, approveOnly, "deny"))).Str("id"));
        Assert.Equal(409, await admin.Status(HttpMethod.Delete, $"/api/securables/{f.Ws}/permissions/{deny}"));
        var review = (await admin.PostJson("/api/admin/access-reviews", new { kind = "securable", securableId = f.Ws, reviewerId = adminId, defaultDecision = "keep" })).Str("id");
        await admin.PutJson($"/api/access-reviews/{review}/items/{await Line(review, l => l.Str("assignmentId") == deny)}", new { decision = "remove" });
        await Refused(await admin.Send(HttpMethod.Post, $"/api/access-reviews/{review}/complete", new { }), f);
        var otherId = await app.User("sd_other");
        var other = (await admin.PostJson($"/api/securables/{f.Ws}/permissions", Grant("user", otherId, BuiltinLevels.ReadLevel.Id))).Str("id");
        var auto = (await admin.PostJson("/api/admin/access-reviews", new { kind = "securable", securableId = f.Ws, reviewerId = adminId, defaultDecision = "keep", autoApply = true })).Str("id");
        var denyLine = await Line(auto, l => l.Str("assignmentId") == deny);
        await admin.PutJson($"/api/access-reviews/{auto}/items/{denyLine}", new { decision = "remove" });
        await admin.PutJson($"/api/access-reviews/{auto}/items/{await Line(auto, l => l.Str("assignmentId") == other)}", new { decision = "remove" });
        await app.Db.Exec("update iam.access_reviews set due_at = now() - interval '1 hour' where id = @auto::uuid", new { auto });
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AccessReviewService>().Housekeeping(default);
        Assert.Equal("completed", await app.Db.Scalar<string>("select status from iam.access_reviews where id = @auto::uuid", new { auto }));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.role_assignments where id = @deny::uuid)", new { deny }));
        Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from iam.role_assignments where id = @other::uuid)", new { other }));
        Assert.Contains("تفکیک وظایف", await app.Db.Scalar<string>("select note from iam.access_review_items where id = @denyLine::uuid", new { denyLine }));
        await Unchanged(f);

        // once nothing it gives breaks a rule (the clerk left the approvers), the same removal goes through
        Assert.Equal(200, await admin.Status(HttpMethod.Delete, $"/api/admin/groups/{a.Approvers}/members/{a.Clerk}"));
        Assert.Equal(200, await owner.Status(HttpMethod.Delete, $"/api/admin/groups/{trainees}/members/{a.Clerk}"));

        // a deny that reaches the clerk only for a while (a membership or a holding with an end) lapses with nobody
        // checking: it withholds nothing, so joining the approvers is refused; for good, it withholds the level
        var gClerk = await app.User("sd_g", displayName: "کارمند g");
        var gWs = await Workspace(adminId, "فهرست g");
        await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید g", leftType = "level", leftId = contribute, rightType = "level", rightId = approveOnly, securableId = gWs, enforcement = "block" });
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{gWs}/permissions", Grant("user", gClerk, contribute)));
        var interim = (await admin.PostJson("/api/admin/groups", new { name = "کارآموزان موقت g" })).Str("id");
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{interim}/members", new { userIds = new[] { gClerk }, expiresAt = DateTime.UtcNow.AddDays(7).ToString("yyyy-MM-dd") }));
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{gWs}/permissions", Grant("group", interim, approveOnly, "deny")));
        var gApprovers = (await admin.PostJson("/api/admin/groups", new { name = "تأییدکنندگان g" })).Str("id");
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{gWs}/permissions", Grant("group", gApprovers, approveOnly)));
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{gApprovers}/members", new { userIds = new[] { gClerk } }));
        Assert.Equal(200, await admin.Status(HttpMethod.Put, $"/api/admin/groups/{interim}/members/{gClerk}", new { expiresAt = (DateTime?)null }));
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{gApprovers}/members", new { userIds = new[] { gClerk } }));
        // the same through a dynamic group: one whose rule lets the clerk go at some hours withholds nothing, one that
        // keeps them at every moment does
        var hClerk = await app.User("sd_h", displayName: "کارمند h");
        var steadyClerk = await app.User("sd_h2", displayName: "کارمند h2");
        foreach (var clerk in new[] { hClerk, steadyClerk })
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{gWs}/permissions", Grant("user", clerk, contribute)));
        var dayShift = (await admin.PostJson("/api/admin/groups", new { name = "نوبت روز h", kind = "dynamic", rule = Rule("""{"all":[{"field":"user.username","op":"eq","value":"sd_h"},{"field":"env.hour","op":"lt","value":18}]}""") })).Str("id");
        var steady = (await admin.PostJson("/api/admin/groups", new { name = "کارآموزان ثابت h2", kind = "dynamic", rule = Rule("""{"field":"user.username","op":"eq","value":"sd_h2"}""") })).Str("id");
        foreach (var group in new[] { dayShift, steady })
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{gWs}/permissions", Grant("group", group, approveOnly, "deny")));
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{gApprovers}/members", new { userIds = new[] { hClerk } }));
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{gApprovers}/members", new { userIds = new[] { steadyClerk } }));
    }

    [DbFact]
    public async Task RulesAreEditedAndViolationsAcceptedUntilADate()
    {
        var adminId = await app.User("se_admin", admin: true, displayName: "مدیر امنیت شعبه");
        var admin = await app.Login("se_admin");
        var aliId = await app.User("se_ali", displayName: "علی پرداخت");
        await app.User("se_auditor", levels: [BuiltinLevels.Auditor]);
        var auditor = await app.Login("se_auditor");
        var pay = (await admin.PostJson("/api/admin/org/roles", new { code = "se_pay", name = "ثبت‌کنندهٔ پرداخت" })).Str("id");
        var check = (await admin.PostJson("/api/admin/groups", new { name = "تأییدکنندگان پرداخت (ویرایش)" })).Str("id");
        var other = (await admin.PostJson("/api/admin/groups", new { name = "بازبینان پرداخت" })).Str("id");
        var rule = (await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید", leftType = "role", leftId = pay, rightType = "group", rightId = check, enforcement = "block" })).Str("id");
        await admin.PostJson("/api/admin/org/holders", new { userId = aliId, roleId = pay });

        // edited in place by whoever manages security, audited with what changed
        Assert.Equal(403, await auditor.Status(HttpMethod.Put, $"/api/admin/sod/rules/{rule}", new { name = "x", leftType = "role", leftId = pay, rightType = "group", rightId = check }));
        Assert.Equal(404, await admin.Status(HttpMethod.Put, $"/api/admin/sod/rules/{Guid.NewGuid()}", new { name = "x", leftType = "role", leftId = pay, rightType = "group", rightId = check }));
        await admin.PutJson($"/api/admin/sod/rules/{rule}", new { name = "ثبت و تأیید پرداخت", leftType = "role", leftId = pay, rightType = "group", rightId = check, enforcement = "warn", description = "دستورالعمل ۱۲" });
        var edited = (await auditor.GetJson("/api/admin/sod/rules")).AsArray().Single(r => r.Str("id") == rule)!;
        Assert.Equal("warn", edited.Str("enforcement"));
        Assert.NotNull(edited["updatedAt"]);
        var changes = (await LastAudit("sod.rule_changed", rule))["changes"]!.AsArray();
        Assert.Contains(changes, c => c.Str("field") == "name" && c.Str("before") == "ثبت و تأیید" && c.Str("after") == "ثبت و تأیید پرداخت");
        Assert.Contains(changes, c => c.Str("field") == "enforcement" && c.Str("after") == "warn");
        Assert.DoesNotContain(changes, c => c.Str("field") == "left");

        // a warning rule lets the change through, audited
        await admin.PostJson($"/api/admin/groups/{check}/members", new { userIds = new[] { aliId } });
        Assert.True(await Audited("sod.warning", aliId));
        await admin.PutJson($"/api/admin/sod/rules/{rule}", new { name = "ثبت و تأیید پرداخت", leftType = "role", leftId = pay, rightType = "group", rightId = check, enforcement = "block" });
        await admin.DeleteJson($"/api/admin/groups/{check}/members/{aliId}");
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{check}/members", new { userIds = new[] { aliId } }));

        // a documented exception until a date: a reason, a date to come within a year, not for oneself, one at a time
        var until = DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd");
        Assert.Equal(422, await admin.Status(HttpMethod.Post, "/api/admin/sod/exceptions", new { ruleId = rule, userId = aliId, reason = " ", expiresAt = until }));
        Assert.Equal(422, await admin.Status(HttpMethod.Post, "/api/admin/sod/exceptions", new { ruleId = rule, userId = aliId, reason = "شعبهٔ کوچک", expiresAt = DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd") }));
        Assert.Equal(422, await admin.Status(HttpMethod.Post, "/api/admin/sod/exceptions", new { ruleId = rule, userId = aliId, reason = "شعبهٔ کوچک", expiresAt = DateTime.UtcNow.AddDays(400).ToString("yyyy-MM-dd") }));
        Assert.Equal(403, await admin.Status(HttpMethod.Post, "/api/admin/sod/exceptions", new { ruleId = rule, userId = adminId, reason = "خودم", expiresAt = until }));
        Assert.Equal(403, await auditor.Status(HttpMethod.Post, "/api/admin/sod/exceptions", new { ruleId = rule, userId = aliId, reason = "شعبهٔ کوچک", expiresAt = until }));
        var exception = (await admin.PostJson("/api/admin/sod/exceptions", new { ruleId = rule, userId = aliId, reason = "شعبهٔ کوچک با یک کارمند", expiresAt = until })).Str("id");
        Assert.Equal(409, await admin.Status(HttpMethod.Post, "/api/admin/sod/exceptions", new { ruleId = rule, userId = aliId, reason = "دوباره", expiresAt = until }));
        Assert.True(await Audited("sod.exception_created", aliId));

        // in force, it lets the change through (audited) and the violation shows as accepted
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{check}/members", new { userIds = new[] { aliId } }));
        Assert.True(await Audited("sod.excepted", aliId));
        var accepted = Violation(await auditor.GetJson("/api/admin/sod/violations"), "ثبت و تأیید پرداخت", aliId)!;
        Assert.Equal("شعبهٔ کوچک با یک کارمند", accepted["exception"].Str("reason"));
        Assert.Equal("مدیر امنیت شعبه", accepted["exception"].Str("createdByName"));
        Assert.Single((await auditor.GetJson("/api/admin/sod/exceptions")).AsArray(), e => e.Str("id") == exception);
        Assert.Equal(1, (await auditor.GetJson("/api/admin/sod/rules")).AsArray().Single(r => r.Str("id") == rule)!["exceptions"]!.GetValue<int>());

        // revoked, the violation stands again; an exception that ended lets nothing through
        await admin.DeleteJson($"/api/admin/sod/exceptions/{exception}");
        Assert.Equal(404, await admin.Status(HttpMethod.Delete, $"/api/admin/sod/exceptions/{exception}"));
        Assert.Null(Violation(await auditor.GetJson("/api/admin/sod/violations"), "ثبت و تأیید پرداخت", aliId)!["exception"]);
        Assert.Contains((await auditor.GetJson("/api/admin/sod/exceptions?active=false")).AsArray(), e => e.Str("id") == exception && e!["revokedAt"] is not null);
        var ended = (await admin.PostJson("/api/admin/sod/exceptions", new { ruleId = rule, userId = aliId, reason = "تا پایان ماه", expiresAt = until })).Str("id");
        await app.Db.Exec("update iam.sod_exceptions set expires_at = now() - interval '1 minute' where id = @ended::uuid", new { ended });
        await app.Db.Exec("update iam.group_members set expires_at = now() - interval '1 minute' where group_id = @check::uuid and user_id = @aliId", new { check, aliId });
        app.Get<AccessService>().InvalidatePrincipals(aliId);
        Assert.Equal(409, await admin.Status(HttpMethod.Put, $"/api/admin/groups/{check}/members/{aliId}", new { expiresAt = (DateTime?)null }));

        // a rule that pairs other sides is another rule: its exceptions end (the same pair swapped is the same rule)
        var kept = (await admin.PostJson("/api/admin/sod/exceptions", new { ruleId = rule, userId = aliId, reason = "تا جابه‌جایی", expiresAt = until })).Str("id");
        await admin.PutJson($"/api/admin/sod/rules/{rule}", new { name = "ثبت و تأیید پرداخت", leftType = "group", leftId = check, rightType = "role", rightId = pay, enforcement = "block" });
        Assert.False(await app.Db.Scalar<bool>("select revoked_at is not null from iam.sod_exceptions where id = @kept::uuid", new { kept }));
        await admin.PutJson($"/api/admin/sod/rules/{rule}", new { name = "ثبت و بازبینی پرداخت", leftType = "role", leftId = pay, rightType = "group", rightId = other, enforcement = "block" });
        Assert.True(await app.Db.Scalar<bool>("select revoked_at is not null from iam.sod_exceptions where id = @kept::uuid", new { kept }));
        Assert.Equal(1, (await LastAudit("sod.rule_changed", rule))["exceptionsRevoked"]!.GetValue<int>());
    }

    /// <summary>
    /// <see cref="SodService.Reporting"/>, for a change that must not be refused (a sync from a system of record): let
    /// through, with each rule it breaks audited «sod.violation_found» in its transaction, naming the change, and recorded
    /// as the watch's finding (<see cref="TheDirectorysSyncReportsWhatItBreaksAndTheWatchTellsIt"/>).
    /// </summary>
    [DbFact]
    public async Task AChangeThatMustNotBeRefusedReportsWhatItBreaks()
    {
        await app.User("sr_admin", admin: true);
        var admin = await app.Login("sr_admin");
        var clerkId = await app.User("sr_clerk", displayName: "کارمند همگام‌سازی");
        var enter = (await admin.PostJson("/api/admin/groups", new { name = "ثبت (همگام‌سازی)" })).Str("id");
        var approve = (await admin.PostJson("/api/admin/groups", new { name = "تأیید (همگام‌سازی)" })).Str("id");
        await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید (همگام‌سازی)", leftType = "group", leftId = enter, rightType = "group", rightId = approve });
        await admin.PostJson($"/api/admin/groups/{enter}/members", new { userIds = new[] { clerkId } });
        await app.Get<SodService>().Reporting(app.Ctx(Guid.Empty, "sync"), "hr.sync", async (c, tx, check) =>
        {
            await check.Before([clerkId], default);
            await c.ExecuteAsync("insert into iam.group_members (group_id, user_id) values (@approve::uuid, @clerkId)", new { approve, clerkId }, tx);
        }, default);
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_members where group_id = @approve::uuid and user_id = @clerkId)", new { approve, clerkId }));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'sod.violation_found' and object_id = @id and details->>'change' = 'hr.sync')",
            new { id = clerkId.ToString() }));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.sod_findings where user_id = @clerkId and resolved_at is null and notified_at is null)", new { clerkId }));
    }

    private Task<int> Found(Guid user) =>
        app.Db.Scalar<int>("select count(*)::int from core.audit_log where action = 'sod.violation_found' and object_id = @id", new { id = user.ToString() });

    [DbFact]
    public async Task TheDirectorysSyncReportsWhatItBreaksAndTheWatchTellsIt()
    {
        await app.User("sw_admin", admin: true);
        var admin = await app.Login("sw_admin");
        var officerId = await app.User("sw_officer", levels: [BuiltinLevels.SecurityAdmin]);
        var clerkId = await app.User("sw_clerk", displayName: "کارمند شعبه");
        var enter = (await admin.PostJson("/api/admin/groups", new { name = "ثبت (دایرکتوری)" })).Str("id");
        var approve = (await admin.PostJson("/api/admin/groups", new { name = "تأیید (دایرکتوری)" })).Str("id");
        var rule = (await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید (دایرکتوری)", leftType = "group", leftId = enter, rightType = "group", rightId = approve })).Str("id");
        await admin.PostJson($"/api/admin/groups/{enter}/members", new { userIds = new[] { clerkId } });

        // the directory's sync is never refused: the clerk's directory group, mapped to the approvers' group, makes them a
        // member as at sign-in and in the scheduled sync, and the rule it breaks is reported in its transaction
        const string approvers = "CN=Payment Approvers,OU=Groups,DC=bank,DC=local";
        var directory = new DirectorySettings { GroupMappings = [new DirectoryGroupMapping { DirectoryGroup = approvers, GroupId = Guid.Parse(approve) }] };
        await app.Get<DirectoryService>().SyncUserGroups(clerkId, [approvers], directory, default);
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_members where group_id = @approve::uuid and user_id = @clerkId and source = 'ldap')",
            new { approve, clerkId }));
        Assert.Equal("directory.memberships_synced", (await LastAudit("sod.violation_found", clerkId.ToString())).Str("change"));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.sod_findings where rule_id = @rule::uuid and user_id = @clerkId and resolved_at is null and notified_at is null)",
            new { rule, clerkId }));

        // the watch tells the security officers once, without finding it again, and again when an exception for it ends
        var before = await Notices(officerId);
        await Watch();
        Assert.Equal(1, await Found(clerkId));
        Assert.Equal(before + 1, await Notices(officerId));
        Assert.Equal("/admin/access?tab=sod", await app.Db.Scalar<string>("select link from core.notifications where user_id = @officerId and kind = 'sod.violation' order by created_at desc limit 1", new { officerId }));
        Assert.NotNull(Violation(await admin.GetJson("/api/admin/sod/violations"), "ثبت و تأیید (دایرکتوری)", clerkId)!["foundAt"]);
        await Watch();
        Assert.Equal(before + 1, await Notices(officerId));
        var exception = (await admin.PostJson("/api/admin/sod/exceptions", new { ruleId = rule, userId = clerkId, reason = "تا پایان همگام‌سازی", expiresAt = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd") })).Str("id");
        await Watch();
        Assert.Equal(before + 1, await Notices(officerId));
        await app.Db.Exec("update iam.sod_exceptions set expires_at = now() - interval '1 minute' where id = @exception::uuid", new { exception });
        await Watch();
        Assert.Equal(before + 2, await Notices(officerId));

        // gone, it is resolved
        await app.Db.Exec("delete from iam.group_members where group_id = @approve::uuid and user_id = @clerkId", new { approve, clerkId });
        await Watch();
        Assert.True(await app.Db.Scalar<bool>("select resolved_at is not null from iam.sod_findings where rule_id = @rule::uuid and user_id = @clerkId", new { rule, clerkId }));
        Assert.True(await Audited("sod.violation_resolved", clerkId));
        Assert.Null(Violation(await admin.GetJson("/api/admin/sod/violations"), "ثبت و تأیید (دایرکتوری)", clerkId));

        // what nobody checked (a membership written straight into the table) the watch finds itself: recorded, audited and told
        var tellerId = await app.User("sw_teller", displayName: "تحویلدار شعبه");
        await app.Db.Exec("insert into iam.group_members (group_id, user_id) values (@enter::uuid, @tellerId), (@approve::uuid, @tellerId)", new { enter, approve, tellerId });
        var told = await Notices(officerId);
        await Watch();
        Assert.Equal("watch", (await LastAudit("sod.violation_found", tellerId.ToString())).Str("change"));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.sod_findings where rule_id = @rule::uuid and user_id = @tellerId and resolved_at is null)", new { rule, tellerId }));
        Assert.Equal(told + 1, await Notices(officerId));
    }

    /// <summary>
    /// A change about many people (a directory group of thousands) takes everyone's lock instead of one per person: a
    /// transaction's locks take room in the server's shared lock table, which one lock per person would fill.
    /// </summary>
    [DbFact]
    public async Task AChangeAboutManyPeopleTakesEveryonesLockInsteadOfOneEach()
    {
        await app.User("sk_admin", admin: true);
        var admin = await app.Login("sk_admin");
        var a = (await admin.PostJson("/api/admin/groups", new { name = "الف (قفل‌ها)" })).Str("id");
        var b = (await admin.PostJson("/api/admin/groups", new { name = "ب (قفل‌ها)" })).Str("id");
        await admin.PostJson("/api/admin/sod/rules", new { name = "الف و ب (قفل‌ها)", leftType = "group", leftId = a, rightType = "group", rightId = b });
        async Task<long> Locks(int people)
        {
            long held = 0;
            await app.Get<SodService>().Reporting(app.Ctx(Guid.Empty, "sync"), "test.locks", async (c, tx, check) =>
            {
                await check.Before([.. Enumerable.Range(0, people).Select(_ => Guid.NewGuid())], default);
                held = await c.ExecuteScalarAsync<long>("""
                    select count(*) from pg_locks where locktype = 'advisory' and pid = pg_backend_pid() and classid in (1309, 1310) and objsubid = 2
                    """, transaction: tx);
            }, default);
            return held;
        }
        // everyone's shared and one for each person
        Assert.Equal(11, await Locks(10));
        Assert.Equal(SodCheck.MostPersonLocks + 1, await Locks(SodCheck.MostPersonLocks));
        // past the limit, everyone's alone
        Assert.Equal(1, await Locks(SodCheck.MostPersonLocks + 1));
    }

    /// <summary>
    /// A document or folder with permissions of its own moved under another folder takes them along: what they give is
    /// then held there, so a level rule on the folder it goes under refuses the move (audited after the rollback). An item
    /// without permissions of its own only takes the folder's and moves.
    /// </summary>
    [DbFact]
    public async Task MovingADocumentOrFolderUnderALevelRuleIsHeldToIt()
    {
        await app.User("sm_admin", admin: true);
        var admin = await app.Login("sm_admin");
        var clerkId = await app.User("sm_clerk", displayName: "کارمند بایگانی پرداخت");
        var ws = await Raval.Tests.Documents.DocsApi.Workspace(admin, "sm-ws");
        var lib = await Raval.Tests.Documents.DocsApi.Library(admin, ws, "sm-payments");
        var approved = Guid.Parse((await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "پرداخت‌های تأییدشده" })).Str("id"));
        var drafts = Guid.Parse((await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "پیش‌نویس‌های پرداخت" })).Str("id"));
        var approveOnly = Guid.Parse((await admin.PostJson("/api/permission-levels", new { code = "sm_approve_only", name = "فقط تأیید (بایگانی)", scope = "object", permissions = new[] { "browse", "view", "approve" } })).Str("id"));
        var contribute = BuiltinLevels.ContributeLevel.Id;
        // the clerk approves in the approved folder (permissions of its own) and contributes to a draft of their own
        var approvedSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{approved}/securable", new { }))!["securableId"]!.GetValue<Guid>();
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{approvedSec}/permissions", Grant("user", clerkId, approveOnly)));
        var draft = await Raval.Tests.Documents.DocsApi.UploadId(admin, lib, "پیش‌نویس پرداخت ۱۲.txt", "پرداخت ۱۲ به حساب تأمین‌کننده", drafts);
        var draftSec = (await admin.PostJson($"/api/documents/{draft}/securable", new { }))!["securableId"]!.GetValue<Guid>();
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/securables/{draftSec}/permissions", Grant("user", clerkId, contribute)));
        await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید در بایگانی پرداخت", leftType = "level", leftId = contribute, rightType = "level", rightId = approveOnly, securableId = approvedSec, enforcement = "block" });
        var parentBefore = await app.Db.Scalar<Guid>("select parent_id from iam.securables where id = @draftSec", new { draftSec });

        // the draft moved into the approved folder would make the clerk contribute there: refused, nothing moved
        var moved = await admin.Send(HttpMethod.Post, $"/api/documents/{draft}/move", new { folderId = approved });
        Assert.True(moved.Status == 409, $"{moved.Status} {moved.Body?.ToJsonString()}");
        Assert.Equal("sod_conflict", moved.Body.Str("code"));
        Assert.Equal(drafts, await app.Db.Scalar<Guid>("select folder_id from docs.documents where id = @draft", new { draft }));
        Assert.Equal(parentBefore, await app.Db.Scalar<Guid>("select parent_id from iam.securables where id = @draftSec", new { draftSec }));
        Assert.Equal("documents.moved", (await LastAudit("sod.blocked", clerkId.ToString())).Str("change"));

        // so is the drafts folder, the draft in it, moved under the approved folder
        Assert.Equal(409, await admin.Status(HttpMethod.Put, $"/api/libraries/{lib}/folders/{drafts}", new { parentId = approved }));
        Assert.Null(await app.Db.Scalar<Guid?>("select parent_id from docs.folders where id = @drafts", new { drafts }));
        Assert.Equal("documents.folder_moved", (await LastAudit("sod.blocked", clerkId.ToString())).Str("change"));

        // a document without permissions of its own takes the folder's and moves
        var plain = await Raval.Tests.Documents.DocsApi.UploadId(admin, lib, "یادداشت پرداخت.txt", "یادداشت", drafts);
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/documents/{plain}/move", new { folderId = approved }));
        Assert.Equal(approved, await app.Db.Scalar<Guid>("select folder_id from docs.documents where id = @plain", new { plain }));
    }
}
