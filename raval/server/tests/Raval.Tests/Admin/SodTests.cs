using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Jobs;
using Raval.Core.Seed;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// Static separation of duties on every path that gives a person something a rule names: dynamic groups (a profile
/// change, a rule change, a move in the org chart), rules on permission levels held on one securable, edits of rules,
/// documented exceptions with an expiry, and a watch that reports what was made where nobody checks (directory sync).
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

    [DbFact]
    public async Task TheWatchReportsWhatNobodyChecked()
    {
        await app.User("sw_admin", admin: true);
        var admin = await app.Login("sw_admin");
        var officerId = await app.User("sw_officer", levels: [BuiltinLevels.SecurityAdmin]);
        var clerkId = await app.User("sw_clerk", displayName: "کارمند شعبه");
        var enter = (await admin.PostJson("/api/admin/groups", new { name = "ثبت (دایرکتوری)" })).Str("id");
        var approve = (await admin.PostJson("/api/admin/groups", new { name = "تأیید (دایرکتوری)" })).Str("id");
        var rule = (await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید (دایرکتوری)", leftType = "group", leftId = enter, rightType = "group", rightId = approve })).Str("id");
        await admin.PostJson($"/api/admin/groups/{enter}/members", new { userIds = new[] { clerkId } });

        // what the directory brings is not refused: reported in its own transaction
        await app.Get<SodService>().Reporting(app.Ctx(Guid.Empty, "directory"), "directory.sync", async (c, tx, check) =>
        {
            await check.Before([clerkId], default);
            await c.ExecuteAsync("insert into iam.group_members (group_id, user_id, source) values (@approve::uuid, @clerkId, 'ldap')", new { approve, clerkId }, tx);
        }, default);
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'sod.violation_found' and object_id = @id and details->>'change' = 'directory.sync')",
            new { id = clerkId.ToString() }));

        // the watch records it and tells the security officers once, and again when an exception for it ends
        var before = await Notices(officerId);
        await Watch();
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.sod_findings where rule_id = @rule::uuid and user_id = @clerkId and resolved_at is null)", new { rule, clerkId }));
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
    }
}
