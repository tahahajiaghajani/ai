using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// Every save of a settings section is audited with what it changed — the values before and after, a secret only as
/// changed — and kept as a version the settings page compares with the section as it is now and restores.
/// </summary>
public class SettingsHistoryTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly Guid Root = WellKnown.SystemSecurable;

    private static async Task<JsonObject> Form(HttpClient c, string section) => (await c.GetJson($"/api/admin/settings/{section}")).AsObject();

    private static async Task<JsonArray> History(HttpClient c, string section) => (await c.GetJson($"/api/admin/settings/{section}/history")).AsArray();

    private async Task<JsonObject> LastAudit(string action, string objectId) => JsonNode.Parse((await app.Db.Scalar<string>(
        "select details::text from core.audit_log where action = @action and object_id = @objectId order by id desc limit 1", new { action, objectId }))!)!.AsObject();

    private static JsonObject? Change(JsonObject details, string field) =>
        details["changes"]!.AsArray().FirstOrDefault(c => c!["field"]!.GetValue<string>() == field)?.AsObject();

    private static JsonObject Field(JsonNode compare, string field) =>
        compare["fields"]!.AsArray().Single(f => f!["field"]!.GetValue<string>() == field)!.AsObject();

    [DbFact]
    public async Task ASaveIsAuditedFieldByFieldAndKeptAsAVersion()
    {
        await app.User("sh_sys", admin: true, displayName: "مدیر تنظیمات");
        var sys = await app.Login("sh_sys");
        var form = await Form(sys, "security");
        var min = form["passwordMinLength"]!.GetValue<int>();
        var lockout = form["lockoutMinutes"]!.GetValue<int>();
        var known = (await History(sys, "security")).Count;
        form["passwordMinLength"] = min + 2;
        form["lockoutMinutes"] = lockout + 5;
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/security", form));

        // the audit event says what changed, from what to what, and names the version
        var details = await LastAudit("settings.changed", "security");
        Assert.Equal(min, Change(details, "passwordMinLength")!["before"]!.GetValue<int>());
        Assert.Equal(min + 2, Change(details, "passwordMinLength")!["after"]!.GetValue<int>());
        Assert.Equal(lockout + 5, Change(details, "lockoutMinutes")!["after"]!.GetValue<int>());
        Assert.Null(Change(details, "sessionIdleMinutes"));
        var version = details.Str("version");

        // the history: the section as it was before its first recorded change, then each version, newest first
        var versions = await History(sys, "security");
        Assert.Equal(known + (known == 0 ? 2 : 1), versions.Count);
        Assert.Equal(version, versions[0].Str("id"));
        Assert.Equal("مدیر تنظیمات", versions[0].Str("changedByName"));
        Assert.Contains(versions[0]!["changes"]!.AsArray(), c => c.Str("field") == "passwordMinLength");
        Assert.True(versions[^1]!["baseline"]!.GetValue<bool>());

        // a save that changes nothing is audited as such and records no version
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/security", await Form(sys, "security")));
        details = await LastAudit("settings.changed", "security");
        Assert.Empty(details["changes"]!.AsArray());
        Assert.Null(details["version"]);
        Assert.Equal(versions.Count, (await History(sys, "security")).Count);

        // the queue section also changes when a lane is paused: the same changes go into that event
        Assert.Equal(200, await sys.Status(HttpMethod.Post, "/api/admin/queue/lanes/reports/pause"));
        details = await LastAudit("queue.pause", "reports");
        Assert.Equal("queue", details.Str("section"));
        Assert.Contains("reports", Change(details, "pausedLanes")!["after"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(details.Str("version"), (await History(sys, "queue"))[0].Str("id"));
        Assert.Equal(200, await sys.Status(HttpMethod.Post, "/api/admin/queue/lanes/reports/resume"));
    }

    [DbFact]
    public async Task SecretsAreRecordedOnlyAsChanged()
    {
        await app.User("sh_secret", admin: true);
        var sys = await app.Login("sh_secret");
        var form = await Form(sys, "notifications");
        form["smtpHost"] = "mail.bank.local";
        form["smtpPassword"] = "Smtp-Secret-1";
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/notifications", form));
        var details = await LastAudit("settings.changed", "notifications");
        var secret = Change(details, "smtpPassword")!;
        Assert.True(secret["secret"]!.GetValue<bool>());
        Assert.Null(secret["before"]);
        Assert.Null(secret["after"]);
        var first = details.Str("version");

        // the form sends the mask back: the stored password stays and is not listed
        form = await Form(sys, "notifications");
        Assert.Equal(SettingsService.Mask, form.Str("smtpPassword"));
        form["fromAddress"] = "raval@bank.local";
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/notifications", form));
        details = await LastAudit("settings.changed", "notifications");
        Assert.Null(Change(details, "smtpPassword"));
        Assert.Equal("raval@bank.local", Change(details, "fromAddress")!["after"]!.GetValue<string>());

        form["smtpPassword"] = "Smtp-Secret-2";
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/notifications", form));
        Assert.True(Change(await LastAudit("settings.changed", "notifications"), "smtpPassword")!["secret"]!.GetValue<bool>());

        // neither the audit nor the history holds a secret, in plain text or encrypted
        Assert.Equal(0, await app.Db.Scalar<long>("""
            select (select count(*) from core.audit_log where object_id = 'notifications' and (details::text like '%Smtp-Secret%' or details::text like '%v1:%'))
                 + (select count(*) from core.settings_history where key = 'notifications'
                      and (value::text like '%Smtp-Secret%' or value::text like '%v1:%' or coalesce(changes::text, '') like '%Smtp-Secret%'))
            """));

        // the first version beside the section now: of the password only that it changed since
        var compare = await sys.GetJson($"/api/admin/settings/notifications/history/{first}");
        var password = Field(compare, "smtpPassword");
        Assert.True(password["secret"]!.GetValue<bool>());
        Assert.False(password["same"]!.GetValue<bool>());
        Assert.False(password.ContainsKey("version"));
        Assert.False(password.ContainsKey("current"));
        Assert.True(Field(compare, "smtpHost")["same"]!.GetValue<bool>());
        Assert.Equal("mail.bank.local", Field(compare, "smtpHost")["version"]!.GetValue<string>());
        var from = Field(compare, "fromAddress");
        Assert.False(from["same"]!.GetValue<bool>());
        Assert.Equal("raval@bank.local", from["current"]!.GetValue<string>());
    }

    [DbFact]
    public async Task AVersionIsRestoredAndTheSecretsStayAsTheyAreNow()
    {
        await app.User("sh_restore", admin: true);
        var sys = await app.Login("sh_restore");
        var form = await Form(sys, "notifications");
        form["smtpHost"] = "old.bank.local";
        form["smtpPort"] = 25;
        form["smtpPassword"] = "Restore-Secret-A";
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/notifications", form));
        var v1 = (await LastAudit("settings.changed", "notifications")).Str("version");
        form = await Form(sys, "notifications");
        form["smtpHost"] = "new.bank.local";
        form["smtpPort"] = 587;
        form["smtpPassword"] = "Restore-Secret-B";
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/notifications", form));

        var compare = await sys.GetJson($"/api/admin/settings/notifications/history/{v1}");
        Assert.Equal("old.bank.local", Field(compare, "smtpHost")["version"]!.GetValue<string>());
        Assert.Equal("new.bank.local", Field(compare, "smtpHost")["current"]!.GetValue<string>());

        var restored = await sys.PostJson($"/api/admin/settings/notifications/history/{v1}/restore", new { });
        Assert.Equal("old.bank.local", restored.Str("smtpHost"));
        Assert.Equal(25, restored["smtpPort"]!.GetValue<int>());
        Assert.Equal(SettingsService.Mask, restored.Str("smtpPassword"));
        // the history keeps no secrets: a restore leaves them as they are now
        Assert.Equal("Restore-Secret-B", (await app.Get<SettingsService>().Get<NotificationSettings>()).SmtpPassword);

        var details = await LastAudit("settings.restored", "notifications");
        Assert.Equal(v1, details.Str("restoredFrom"));
        Assert.Equal("new.bank.local", Change(details, "smtpHost")!["before"]!.GetValue<string>());
        Assert.Equal("old.bank.local", Change(details, "smtpHost")!["after"]!.GetValue<string>());
        Assert.Null(Change(details, "smtpPassword"));
        var newest = (await History(sys, "notifications"))[0]!;
        Assert.Equal(details.Str("version"), newest.Str("id"));
        Assert.Equal(v1, newest.Str("restoredFrom"));

        // a version of another section, or none at all, is not found
        Assert.Equal(404, await sys.Status(HttpMethod.Get, $"/api/admin/settings/security/history/{v1}"));
        Assert.Equal(404, await sys.Status(HttpMethod.Post, $"/api/admin/settings/security/history/{v1}/restore", new { }));
        Assert.Equal(404, await sys.Status(HttpMethod.Get, $"/api/admin/settings/notifications/history/{Guid.NewGuid()}"));
    }

    [DbFact]
    public async Task TheHistoryBelongsToThoseWhoManageTheSection()
    {
        await app.User("sh_admin", admin: true);
        await app.User("sh_sec", levels: [BuiltinLevels.SecurityAdmin]);
        await app.User("sh_desk", levels: [BuiltinLevels.HelpDesk]);
        var sys = await app.Login("sh_admin");
        var sec = await app.Login("sh_sec");
        var desk = await app.Login("sh_desk");

        var general = await Form(sys, "general");
        general["supportContact"] = "داخلی ۱۲۳۴";
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/general", general));
        var g = (await LastAudit("settings.changed", "general")).Str("version");
        var security = await Form(sys, "security");
        security["sessionIdleMinutes"] = security["sessionIdleMinutes"]!.GetValue<int>() + 1;
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/security", security));
        var s = (await LastAudit("settings.changed", "security")).Str("version");

        Assert.Equal(200, await sec.Status(HttpMethod.Get, "/api/admin/settings/security/history"));
        Assert.Equal(200, await sec.Status(HttpMethod.Get, $"/api/admin/settings/security/history/{s}"));
        Assert.Equal(403, await sec.Status(HttpMethod.Get, "/api/admin/settings/general/history"));
        Assert.Equal(403, await sec.Status(HttpMethod.Get, $"/api/admin/settings/general/history/{g}"));
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/settings/general/history/{g}/restore", new { }));
        Assert.Equal(403, await desk.Status(HttpMethod.Get, "/api/admin/settings/security/history"));
        Assert.Equal(403, await desk.Status(HttpMethod.Post, $"/api/admin/settings/security/history/{s}/restore", new { }));
    }

    [DbFact]
    public async Task ARestoreIsCheckedLikeASave()
    {
        await app.Db.Exec("update iam.groups set deleted_at = now() where kind = 'ldap'");
        await app.User("sh_dsys", admin: true);
        await app.User("sh_dsec", levels: [BuiltinLevels.SecurityAdmin]);
        var sys = await app.Login("sh_dsys");
        var sec = await app.Login("sh_dsec");
        // a group holding system administration, mapped from the directory in one version and unmapped in the next
        var seniors = (await sys.PostJson("/api/admin/groups", new { name = "مدیران ارشد (تاریخچه)" })).Str("id");
        await sys.PostJson($"/api/securables/{Root}/permissions", new { principalType = "group", principalId = seniors, permissionLevelId = BuiltinLevels.SystemAdmin.Id });
        var form = await Form(sys, "directory");
        form["groupMappings"] = new JsonArray { new JsonObject { ["directoryGroup"] = "Raval Admins", ["groupId"] = seniors } };
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        var mapped = (await LastAudit("settings.changed", "directory")).Str("version");
        form = await Form(sys, "directory");
        form["groupMappings"] = new JsonArray();
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // the security administrator could not map that group by saving: restoring the version that maps it is refused too
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/settings/directory/history/{mapped}/restore", new { }));
        Assert.Empty((await Form(sys, "directory"))["groupMappings"]!.AsArray());
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/admin/settings/directory/history/{mapped}/restore", new { }));
        Assert.Single((await Form(sys, "directory"))["groupMappings"]!.AsArray());
    }
}
