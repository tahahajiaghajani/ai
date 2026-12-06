using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Seed;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

public class UsersTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task CreateUpdateDisableAndCredentials()
    {
        await app.User("u_admin", admin: true);
        var admin = await app.Login("u_admin");

        // national code is validated, mobile normalised, temporary password returned once
        var bad = await admin.Send(HttpMethod.Post, "/api/admin/users", new { username = "u.bad", displayName = "نادرست", nationalCode = "1234567890" });
        Assert.Equal(422, bad.Status);
        Assert.Contains("nationalCode", bad.Body!["errors"]!.AsObject().Select(x => x.Key));

        var created = await admin.PostJson("/api/admin/users", new
        {
            username = "a.rezaei", displayName = "علي رضايي", email = "a.rezaei@bank.local", mobile = "+98 912 123 4567", nationalCode = "0012345679",
            employeeNo = "۱۲۳۴۵", title = "کارشناس اعتبارات", attributes = new { branch_code = "101", grade = 5 },
        });
        var id = created["id"]!.GetValue<string>();
        var temp = created["temporaryPassword"]!.GetValue<string>();
        Assert.True(temp.Length >= 12);

        var detail = await admin.GetJson($"/api/admin/users/{id}");
        Assert.Equal("09121234567", detail.Str("mobile"));
        Assert.Equal("علی رضایی", detail.Str("displayName")); // Arabic letters cleaned
        Assert.Equal("12345", detail.Str("employeeNo"));
        Assert.Equal("کارشناس اعتبارات", detail["attributes"]!["title"]!.GetValue<string>()); // mirrored for ABAC
        Assert.Equal("101", detail["attributes"]!["branch_code"]!.GetValue<string>());

        // duplicates are friendly conflicts
        var dup = await admin.Send(HttpMethod.Post, "/api/admin/users", new { username = "A.Rezaei", displayName = "x" });
        Assert.Equal(409, dup.Status);
        var dupNc = await admin.Send(HttpMethod.Post, "/api/admin/users", new { username = "other", displayName = "x", nationalCode = "0012345679" });
        Assert.Equal(409, dupNc.Status);

        // the temporary password works and forces a change
        var person = await app.Login("a.rezaei", temp);
        var gate = await person.Send(HttpMethod.Get, "/api/workspaces");
        Assert.Equal(403, gate.Status);
        Assert.Equal("password_change_required", gate.Body.Str("code"));
        // (core's /api/auth/change-password currently fails on its own audit call; an administrator sets a permanent password instead)
        await admin.PostJson($"/api/admin/users/{id}/reset-password", new { password = "New-Secret-2026", mustChange = false });
        person = await app.Login("a.rezaei", "New-Secret-2026");
        Assert.Equal(200, await person.Status(HttpMethod.Get, "/api/auth/me"));

        // update: manager cycle is refused
        var boss = (await admin.PostJson("/api/admin/users", new { username = "boss", displayName = "رئیس", password = "Chief-Pass-12345" }))["id"]!.GetValue<string>();
        await admin.PutJson($"/api/admin/users/{id}", new { username = "a.rezaei", displayName = "علی رضایی", managerId = boss });
        var cycle = await admin.Send(HttpMethod.Put, $"/api/admin/users/{boss}", new { username = "boss", displayName = "رئیس", managerId = id });
        Assert.Equal(400, cycle.Status);

        // disable ends the sessions and blocks sign-in
        await admin.PostJson($"/api/admin/users/{id}/disable", new { reason = "انتقال" });
        Assert.Equal(401, await person.Status(HttpMethod.Get, "/api/auth/me"));
        var login = await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "a.rezaei", password = "New-Secret-2026" });
        Assert.Equal(401, login.Status);
        await admin.PostJson($"/api/admin/users/{id}/enable", new { });

        // lockout and unlock
        for (var i = 0; i < 5; i++) await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "a.rezaei", password = "wrong-password" });
        var locked = await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "a.rezaei", password = "New-Secret-2026" });
        Assert.Equal(423, locked.Status);
        await admin.PostJson($"/api/admin/users/{id}/unlock", new { });
        await app.Login("a.rezaei", "New-Secret-2026");

        // admin reset: a new temporary password, a notification to the person, old password gone
        var reset = await admin.PostJson($"/api/admin/users/{id}/reset-password", new { });
        var temp2 = reset["temporaryPassword"]!.GetValue<string>();
        await app.Login("a.rezaei", temp2);
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @id::uuid and kind = 'security.password_reset')", new { id }));

        // MFA reset
        await app.Db.Exec("update iam.users set mfa_enabled = true, mfa_secret = 'v1:x' where id = @id::uuid", new { id });
        await admin.PostJson($"/api/admin/users/{id}/reset-mfa", new { });
        Assert.False(await app.Db.Scalar<bool>("select mfa_enabled from iam.users where id = @id::uuid", new { id }));

        // list and filters
        var list = await admin.GetJson("/api/admin/users?q=رضایی");
        Assert.Equal(1, list["total"]!.GetValue<int>());
        var byStatus = await admin.GetJson("/api/admin/users?status=disabled");
        Assert.Equal(0, byStatus["total"]!.GetValue<int>());

        // delete removes grants and memberships and frees the username
        await app.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id::uuid, @lvl)",
            new { root = WellKnown.SystemSecurable, id, lvl = BuiltinLevels.HelpDesk.Id });
        await admin.DeleteJson($"/api/admin/users/{id}");
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from iam.role_assignments where principal_id = @id::uuid", new { id }));
        Assert.Equal(404, await admin.Status(HttpMethod.Get, $"/api/admin/users/{id}"));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'user.deleted' and object_id = @id)", new { id }));
    }

    [DbFact]
    public async Task PermissionsAndPrivilegeContainment()
    {
        await app.User("pc_admin", admin: true);
        var plainId = await app.User("pc_plain");
        await app.User("pc_help", levels: [BuiltinLevels.HelpDesk]);
        var secId = await app.User("pc_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var plain = await app.Login("pc_plain");
        var help = await app.Login("pc_help");

        // a person without admin permissions sees none of the admin endpoints
        foreach (var url in new[] { "/api/admin/users", "/api/admin/groups", "/api/admin/org/units", "/api/admin/sessions", "/api/admin/api-tokens",
                     "/api/admin/access/oversharing", "/api/admin/access-reviews", "/api/admin/health", "/api/admin/backups", "/api/admin/directory/status",
                     "/api/admin/notifications/templates", "/api/admin/audit/search", "/api/admin/delegations", "/api/admin/sod/rules", "/api/admin/overview",
                     "/api/admin/holidays", "/api/admin/retention/status", "/api/admin/users/export" })
            Assert.Equal(403, await plain.Status(HttpMethod.Get, url));
        Assert.Equal(403, await plain.Status(HttpMethod.Post, "/api/admin/users", new { username = "x1", displayName = "x" }));
        Assert.Equal(403, await plain.Status(HttpMethod.Post, $"/api/admin/users/{secId}/reset-password", new { }));
        Assert.Equal(403, await plain.Status(HttpMethod.Post, "/api/admin/backups/run"));

        // help desk: reads users and resets an ordinary account, but not one with more global rights
        Assert.Equal(200, await help.Status(HttpMethod.Get, "/api/admin/users"));
        Assert.Equal(403, await help.Status(HttpMethod.Post, "/api/admin/users", new { username = "x2", displayName = "x" }));
        Assert.Equal(200, await help.Status(HttpMethod.Post, $"/api/admin/users/{plainId}/reset-password", new { }));
        Assert.Equal(403, await help.Status(HttpMethod.Post, $"/api/admin/users/{secId}/reset-password", new { }));
        Assert.Equal(403, await help.Status(HttpMethod.Post, $"/api/admin/users/{secId}/reset-mfa", new { }));

        // the system-administrator flag is only given by a system administrator
        var sec = await app.Login("pc_sec");
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/users/{plainId}", new { username = "pc_plain", displayName = "pc_plain", isSystemAdmin = true }));
    }

    [DbFact]
    public async Task ContainmentProtectsDisabledConditionalAndFutureAdministrators()
    {
        // M manages users and resets passwords, nothing more
        var desk = Guid.CreateVersion7();
        await app.Db.Exec("insert into iam.permission_levels (id, code, name, permissions, scope, sort) values (@desk, 'cc_users_desk', 'میز کاربران', @p, 'global', 900)",
            new { desk, p = (long)(Perm.ManageUsers | Perm.ResetPasswords | Perm.ViewDirectory) });
        var mId = await app.User("cc_manager");
        async Task Grant(Guid user, Guid level, string? condition = null, string? from = null) =>
            await app.Db.Exec($"""
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, condition, valid_from)
                values (gen_random_uuid(), @root, 'user', @user, @level, @condition::jsonb, {from ?? "null"})
                """, new { root = WellKnown.SystemSecurable, user, level, condition });
        await Grant(mId, desk);

        // security administrators: one on leave (disabled), one only from the security office's address, one from tomorrow
        var onLeave = await app.User("cc_sec_leave", levels: [BuiltinLevels.SecurityAdmin]);
        await app.Db.Exec("update iam.users set status = 'disabled' where id = @onLeave", new { onLeave });
        var officeOnly = await app.User("cc_sec_office");
        await Grant(officeOnly, BuiltinLevels.SecurityAdmin.Id, """{"field":"env.ip","op":"eq","value":"203.0.113.9"}""");
        var tomorrow = await app.User("cc_sec_later");
        await Grant(tomorrow, BuiltinLevels.SecurityAdmin.Id, from: "now() + interval '1 day'");
        var ordinary = await app.User("cc_plain_leave");
        await app.Db.Exec("update iam.users set status = 'disabled' where id = @ordinary", new { ordinary });
        app.Get<AccessService>().InvalidatePrincipals();
        app.Get<AccessService>().InvalidateSecurables();
        var m = await app.Login("cc_manager");

        foreach (var target in new[] { onLeave, officeOnly, tomorrow })
        {
            Assert.Equal(403, await m.Status(HttpMethod.Post, $"/api/admin/users/{target}/reset-password", new { password = "Known-Pass-12345", mustChange = false }));
            Assert.Equal(403, await m.Status(HttpMethod.Post, $"/api/admin/users/{target}/enable", new { }));
            Assert.Equal(403, await m.Status(HttpMethod.Post, $"/api/admin/users/{target}/disable", new { }));
            Assert.Equal(403, await m.Status(HttpMethod.Put, $"/api/admin/users/{target}/attributes", new { attributes = new { branch_code = "1" } }));
            Assert.Equal(403, await m.Status(HttpMethod.Delete, $"/api/admin/users/{target}"));
        }
        Assert.Equal("disabled", await app.Db.Scalar<string>("select status from iam.users where id = @onLeave", new { onLeave }));
        // an ordinary account on leave is still the manager's to handle
        Assert.Equal(200, await m.Status(HttpMethod.Post, $"/api/admin/users/{ordinary}/enable", new { }));
        Assert.Equal(200, await m.Status(HttpMethod.Post, $"/api/admin/users/{ordinary}/reset-password", new { }));
    }

    [DbFact]
    public async Task ImportFollowsTheRulesOfTheUserAndGroupPages()
    {
        await app.User("ir_sys", admin: true);
        var sys = await app.Login("ir_sys");
        var usersOnly = Guid.CreateVersion7();
        await app.Db.Exec("insert into iam.permission_levels (id, code, name, permissions, scope, sort) values (@usersOnly, 'ir_users_only', 'فقط کاربران', @p, 'global', 900)",
            new { usersOnly, p = (long)(Perm.ManageUsers | Perm.ViewDirectory) });
        var mId = await app.User("ir_manager");
        await app.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @mId, @usersOnly)",
            new { root = WellKnown.SystemSecurable, mId, usersOnly });
        var secId = await app.User("ir_sec", levels: [BuiltinLevels.SecurityAdmin]);
        await app.User("ir_plain");
        var admins = (await sys.PostJson("/api/admin/groups", new { name = "مدیران واردات" })).Str("id");
        await sys.PostJson($"/api/securables/{WellKnown.SystemSecurable}/permissions", new { principalType = "group", principalId = admins, permissionLevelId = BuiltinLevels.SystemAdmin.Id });
        await sys.PostJson("/api/admin/groups", new { name = "کارکنان واردات" });
        var aiUnit = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "واحد مدل‌ها", code = "IR-AI", kind = "department" })).Str("id");
        await sys.PostJson($"/api/securables/{WellKnown.SystemSecurable}/permissions", new { principalType = "org_unit", principalId = aiUnit, permissionLevelId = BuiltinLevels.AiAdmin.Id });
        app.Get<AccessService>().InvalidatePrincipals();
        var m = await app.Login("ir_manager");

        var csv = new StringBuilder();
        csv.AppendLine("نام کاربری,نام نمایشی,وضعیت,کد واحد,گروه‌ها");
        csv.AppendLine("ir_manager,,,,مدیران واردات");    // joins the administrators' group
        csv.AppendLine("ir_sec,,غیرفعال,,");               // disables a security administrator
        csv.AppendLine("ir_plain,,,,کارکنان واردات");     // a membership without "manage groups"
        csv.AppendLine("ir_new_ai,تازه,,IR-AI,");          // a unit granted rights on the root
        csv.AppendLine("ir_new,کاربر تازه,,,");            // nothing special
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv.ToString())), "file", "users.csv");
        var preview = await (await m.PostAsync("/api/admin/users/import/preview?mode=upsert", form)).Json();
        var actions = preview["rows"]!.AsArray().ToDictionary(r => r!["data"]!.Str("username"), r => r!.Str("action"));
        Assert.Equal("error", actions["ir_manager"]);
        Assert.Equal("error", actions["ir_sec"]);
        Assert.Equal("error", actions["ir_plain"]);
        Assert.Equal("error", actions["ir_new_ai"]);
        Assert.Equal("create", actions["ir_new"]);

        // committing the whole file anyway applies only the allowed row
        var rows = preview["rows"]!.AsArray().Select(r => r!["data"]).ToList();
        var result = await m.PostJson("/api/admin/users/import", new { rows, mode = "upsert", generatePasswords = false, source = "local" });
        Assert.Equal(1, result["created"]!.GetValue<int>());
        Assert.Equal(0, result["updated"]!.GetValue<int>());
        Assert.Equal(4, result["rejected"]!.AsArray().Count);
        Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_members where user_id in (@mId, (select id from iam.users where username = 'ir_plain')))", new { mId }));
        Assert.Equal("active", await app.Db.Scalar<string>("select status from iam.users where id = @secId", new { secId }));
        Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from iam.users where username = 'ir_new_ai')"));

        // a system administrator imports memberships; each one is audited like a membership added by hand
        csv.Clear();
        csv.AppendLine("نام کاربری,گروه‌ها");
        csv.AppendLine("ir_plain,کارکنان واردات");
        using var form2 = new MultipartFormDataContent();
        form2.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv.ToString())), "file", "users.csv");
        var ok = await (await sys.PostAsync("/api/admin/users/import/preview?mode=upsert", form2)).Json();
        var okRows = ok["rows"]!.AsArray().Select(r => r!["data"]).ToList();
        Assert.Equal(1, (await sys.PostJson("/api/admin/users/import", new { rows = okRows, mode = "upsert", source = "local" }))["updated"]!.GetValue<int>());
        var plainId = await app.Db.Scalar<Guid>("select id from iam.users where username = 'ir_plain'");
        Assert.True(await app.Db.Scalar<bool>("""
            select exists(select 1 from core.audit_log where action = 'group.members_added' and details->>'via' = 'import' and details->'users' ? @plain)
            """, new { plain = plainId.ToString() }));
    }

    /// <summary>A unit is named by its code or by a name only one unit has: a name several units share is refused, not
    /// guessed (the import used to put the user in whichever of them came first) — unless it names the unit an updated user
    /// is in already, as an export writes a unit without a code.</summary>
    [DbFact]
    public async Task AUnitNameSeveralUnitsShareIsRefusedNotGuessed()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        await app.User("impu_" + tag, admin: true);
        var admin = await app.Login("impu_" + tag);
        var name = "شعبه مرکزی " + tag;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        foreach (var id in new[] { first, second })
            await app.Db.Exec("insert into iam.org_units (id, parent_id, name, kind) values (@id, '00000000-0000-0000-0003-000000000001', @name, 'branch')", new { id, name });
        var inSecond = await app.User("impu_in_" + tag, orgUnitId: second);
        await app.User("impu_out_" + tag);

        async Task<JsonNode> Preview(string mode, params string[] lines)
        {
            var csv = new StringBuilder("نام کاربری,نام نمایشی,کد واحد\n");
            foreach (var line in lines) csv.Append(line).Append('\n');
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv.ToString())), "file", "users.csv");
            return await (await admin.PostAsync($"/api/admin/users/import/preview?mode={mode}", form)).Json();
        }
        static string[] Errors(JsonNode row) => row["errors"]!.AsArray().Select(e => e!.GetValue<string>()).ToArray();

        // a new user, or one in another unit: refused, with what to write instead
        var refused = await Preview("upsert", $"impu_new_{tag},کاربر تازه,{name}", $"impu_out_{tag},کاربر بیرون,{name}");
        foreach (var row in refused["rows"]!.AsArray())
        {
            Assert.Equal("error", row!.Str("action"));
            Assert.Contains(Errors(row!), e => e.Contains($"«{name}»") && e.Contains("کد واحد"));
        }
        // the user already in one of them keeps it
        var kept = await Preview("upsert", $"impu_in_{tag},کاربر درون,{name}");
        var keptRow = kept["rows"]![0]!;
        Assert.Equal("update", keptRow.Str("action"));
        await admin.PostJson("/api/admin/users/import", new { rows = new[] { keptRow["data"] }, mode = "upsert", source = "local" });
        Assert.Equal(second, await app.Db.Scalar<Guid?>("select org_unit_id from iam.users where id = @inSecond", new { inSecond }));
        Assert.Equal("کاربر درون", await app.Db.Scalar<string>("select display_name from iam.users where id = @inSecond", new { inSecond }));
        Assert.Null(await app.Db.Scalar<Guid?>("select id from iam.users where username = @u", new { u = "impu_new_" + tag }));
    }

    [DbFact]
    public async Task ImportPreviewCommitAndExport()
    {
        await app.User("imp_admin", admin: true);
        var admin = await app.Login("imp_admin");
        await app.Db.Exec("insert into iam.org_units (id, parent_id, name, code, kind) values (gen_random_uuid(), '00000000-0000-0000-0003-000000000001', 'شعبه مرکزی', 'B101', 'branch')");
        await admin.PostJson("/api/admin/groups", new { name = "کارشناسان اعتبارات", kind = "local" });

        var csv = new StringBuilder();
        csv.AppendLine("نام کاربری,نام نمایشی,کد ملی,موبایل,کد واحد,مدیر مستقیم,گروه‌ها,ویژگی:branch_code");
        csv.AppendLine("m.karimi,مریم کریمی,0084575948,09121112233,B101,,کارشناسان اعتبارات,101");
        csv.AppendLine("h.ahmadi,حسین احمدی,,9351234567,B101,m.karimi,,102");
        csv.AppendLine("bad.code,نادرست,1111111111,,B999,nobody,گروه ناموجود,");
        csv.AppendLine("m.karimi,تکراری,,,,,,");
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv.ToString())), "file", "users.csv");
        var preview = await (await admin.PostAsync("/api/admin/users/import/preview?mode=create", form)).Json();
        Assert.Equal(4, preview["summary"]!["total"]!.GetValue<int>());
        Assert.Equal(2, preview["summary"]!["create"]!.GetValue<int>());
        var badRow = preview["rows"]!.AsArray().First(r => r!["data"]!.Str("username") == "bad.code")!;
        var errors = badRow["errors"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Contains(errors, e => e.Contains("کد ملی"));
        Assert.Contains(errors, e => e.Contains("B999"));
        Assert.Contains(errors, e => e.Contains("nobody"));
        Assert.Contains(errors, e => e.Contains("گروه"));
        Assert.Equal("error", preview["rows"]![3]!.Str("action")); // duplicate username in the file

        var rows = preview["rows"]!.AsArray().Where(r => r!.Str("action") == "create").Select(r => r!["data"]).ToList();
        var result = await admin.PostJson("/api/admin/users/import", new { rows, mode = "create", generatePasswords = true, source = "local" });
        Assert.Equal(2, result["created"]!.GetValue<int>());
        Assert.Equal(2, result["passwords"]!.AsArray().Count);
        var karimi = await app.Db.Scalar<Guid>("select id from iam.users where username = 'm.karimi'");
        var ahmadi = await app.Db.One<(Guid? ManagerId, string Mobile, JsonObject Attributes)>("select manager_id, mobile, attributes from iam.users where username = 'h.ahmadi'");
        Assert.Equal(karimi, ahmadi.ManagerId);
        Assert.Equal("09351234567", ahmadi.Mobile);
        Assert.Equal("102", ahmadi.Attributes["branch_code"]!.GetValue<string>());
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_members gm join iam.groups g on g.id = gm.group_id where gm.user_id = @karimi and g.name = 'کارشناسان اعتبارات')", new { karimi }));
        var pw = result["passwords"]!.AsArray().First(p => p!.Str("username") == "m.karimi")!.Str("password");
        await app.Login("m.karimi", pw);

        // export → the same columns come back through the importer (upsert keeps unchanged values)
        var xlsx = await admin.GetByteArrayAsync("/api/admin/users/export?format=xlsx");
        using (var wb = new XLWorkbook(new MemoryStream(xlsx)))
        {
            var ws = wb.Worksheets.First();
            Assert.Equal("نام کاربری", ws.Cell(1, 1).GetString());
            Assert.Contains(ws.RowsUsed(), r => r.Cell(1).GetString() == "m.karimi" && r.Cell(5).GetString() == "0084575948");
        }
        using var form2 = new MultipartFormDataContent();
        form2.Add(new ByteArrayContent(xlsx), "file", "users.xlsx");
        var again = await (await admin.PostAsync("/api/admin/users/import/preview?mode=upsert", form2)).Json();
        Assert.Equal(0, again["summary"]!["errors"]!.GetValue<int>());
        Assert.True(again["summary"]!["update"]!.GetValue<int>() >= 3);
    }
}
