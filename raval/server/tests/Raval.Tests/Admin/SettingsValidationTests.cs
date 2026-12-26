using System.Net;
using System.Text.Json.Nodes;
using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Settings;
using Raval.Modules.Identity;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// What an administrator saves as the security, identity, directory, backup and retention settings is checked by the
/// server, not only by the page: one call (or a script with a token) must not be able to end every session as it starts,
/// shut everybody out, or switch a protection off by writing a value the code reads as «off». A refused save stores
/// nothing. «raval reset-security» undoes a policy that shut the administrators out, and a running server takes it.
/// </summary>
public class SettingsValidationTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly IPAddress Office = IPAddress.Parse("10.20.0.5");

    private SettingsService Settings => app.Get<SettingsService>();

    /// <summary>Saves <paramref name="section"/> as read with <paramref name="change"/> applied: the status and the field
    /// errors of a refusal.</summary>
    private static async Task<(int Status, JsonObject? Errors)> Save(HttpClient c, string section, Action<JsonObject> change)
    {
        var form = (await c.GetJson($"/api/admin/settings/{section}")).AsObject();
        change(form);
        var (status, body) = await c.Send(HttpMethod.Put, $"/api/admin/settings/{section}", form);
        return (status, body?["errors"] as JsonObject);
    }

    private static async Task Refused(HttpClient c, string section, string field, JsonNode? value)
    {
        var (status, errors) = await Save(c, section, f => f[field] = value?.DeepClone());
        Assert.True(status == 422, $"{section}.{field} = {value?.ToJsonString() ?? "null"}: {status}");
        Assert.True(errors?.ContainsKey(field) == true, $"{section}.{field}: no error under the field ({errors?.ToJsonString()})");
    }

    [DbFact]
    public async Task SecurityValuesSignInCannotUseAreRefused()
    {
        await app.User("sv_sec", admin: true);
        var admin = await app.Login("sv_sec");
        var before = await Settings.Get<SecuritySettings>();

        // a session that may idle no minute, or live no hour, ends as it starts
        await Refused(admin, "security", "sessionIdleMinutes", 0);
        await Refused(admin, "security", "sessionMaxHours", 0);
        await Refused(admin, "security", "sessionMaxHours", -5);
        await Refused(admin, "security", "maxSessionsPerUser", 0);
        // a password of no characters, an age below zero
        await Refused(admin, "security", "passwordMinLength", 0);
        await Refused(admin, "security", "passwordMinLength", 65);
        await Refused(admin, "security", "passwordMaxAgeDays", -1);
        // a lockout that never comes, or lasts no minute
        await Refused(admin, "security", "lockoutThreshold", 0);
        await Refused(admin, "security", "lockoutMinutes", 0);
        // a two-step requirement in no known spelling was read as «none»
        await Refused(admin, "security", "mfaRequired", "Admins");
        await Refused(admin, "security", "mfaRequired", "everyone");
        await Refused(admin, "security", "mfaRequired", null);

        var stored = await Settings.Get<SecuritySettings>();
        Assert.Equal(before.SessionIdleMinutes, stored.SessionIdleMinutes);
        Assert.Equal(before.SessionMaxHours, stored.SessionMaxHours);
        Assert.Equal(before.PasswordMinLength, stored.PasswordMinLength);
        Assert.Equal(before.MfaRequired, stored.MfaRequired);

        // every refusal of one save comes back together, under its field
        var (status, errors) = await Save(admin, "security", f =>
        {
            f["sessionIdleMinutes"] = 0;
            f["passwordMinLength"] = 3;
            f["ipAllowList"] = new JsonArray("branch subnet");
        });
        Assert.Equal(422, status);
        Assert.Equal(["ipAllowList", "passwordMinLength", "sessionIdleMinutes"], errors!.Select(e => e.Key).Order());
        Assert.Contains("۸", errors!["passwordMinLength"]![0]!.GetValue<string>()); // the limits in Persian digits

        // what the page offers saves
        var (ok, _) = await Save(admin, "security", f =>
        {
            f["sessionIdleMinutes"] = 30;
            f["mfaRequired"] = "admins";
            f["lockoutThreshold"] = 3;
        });
        Assert.Equal(200, ok);
        stored = await Settings.Get<SecuritySettings>();
        Assert.Equal((30, "admins", 3), (stored.SessionIdleMinutes, stored.MfaRequired, stored.LockoutThreshold));
        await Settings.Set(before, null);
    }

    [DbFact]
    public async Task IdentityDirectoryBackupAndRetentionValuesAreChecked()
    {
        await app.User("sv_all", admin: true);
        var admin = await app.Login("sv_all");

        // API tokens: no day of life, or a default beyond the longest allowed
        await Refused(admin, "identity", "apiTokenDefaultDays", 0);
        await Refused(admin, "identity", "apiTokenMaxDays", -1);
        var (status, errors) = await Save(admin, "identity", f => { f["apiTokenDefaultDays"] = 400; f["apiTokenMaxDays"] = 365; });
        Assert.Equal(422, status);
        Assert.True(errors!.ContainsKey("apiTokenDefaultDays"));
        Assert.Equal(200, (await Save(admin, "identity", f => { f["apiTokenDefaultDays"] = 30; f["apiTokenMaxDays"] = 90; })).Status);
        Assert.Equal(30, (await Settings.Get<IdentitySettings>()).ApiTokenDefaultDays);

        // the directory: a connection security in no known spelling was used as no encryption at all, and a directory
        // switched on without a server stayed off without a word
        await Refused(admin, "directory", "security", "tls");
        await Refused(admin, "directory", "security", "LDAPS");
        await Refused(admin, "directory", "port", 0);
        await Refused(admin, "directory", "port", 70000);
        await Refused(admin, "directory", "timeoutSeconds", 0);
        await Refused(admin, "directory", "syncIntervalMinutes", 1);
        await Refused(admin, "directory", "userFilter", " ");
        (status, errors) = await Save(admin, "directory", f => { f["enabled"] = true; f["host"] = ""; });
        Assert.Equal(422, status);
        Assert.True(errors!.ContainsKey("host"));
        Assert.False((await Settings.Get<DirectorySettings>()).Enabled);
        Assert.Equal(200, (await Save(admin, "directory", f => f["timeoutSeconds"] = 20)).Status);

        // backups: a time the scheduler cannot read skipped every nightly backup without a word
        await Refused(admin, "backup", "at", "25:99");
        await Refused(admin, "backup", "at", "2am");
        await Refused(admin, "backup", "keepDays", 0);
        Assert.Equal("02:00", (await Settings.Get<BackupSettings>()).At);
        // the backups folder is raval.json's (paths.backups): a folder the browser sends is no field of the section and is
        // not kept
        Assert.Equal(200, (await Save(admin, "backup", f => { f["at"] = "01:30"; f["path"] = @"\\attacker\share"; })).Status);
        Assert.Equal("01:30", (await Settings.Get<BackupSettings>()).At);
        Assert.Null(await Raval.Modules.Admin.BackupFolderConfig.Earlier(app.Database.Db, CancellationToken.None));

        // retention: a negative age fails the nightly clean-up
        await Refused(admin, "retention", "jobsDoneDays", -1);
        await Refused(admin, "retention", "notificationsDays", 5000);
        await Refused(admin, "retention", "auditYears", 51);
        Assert.Equal(200, (await Save(admin, "retention", f => f["aiUsageDays"] = 0)).Status);
        Assert.Equal(0, (await Settings.Get<RetentionSettings>()).AiUsageDays);
    }

    /// <summary>
    /// The two mistakes that shut people out at once: an address allow list without the address of the administrator who
    /// saves it, and local sign-in closed while no directory is connected (every account is then local) — or the
    /// directory disconnected while local sign-in is closed.
    /// </summary>
    [DbFact]
    public async Task ASaveThatWouldShutPeopleOutIsRefused()
    {
        await app.User("sv_guard", admin: true);
        var admin = await app.Login("sv_guard", from: Office);
        try
        {
            var (status, errors) = await Save(admin, "security", f => f["ipAllowList"] = new JsonArray("10.30.0.0/16"));
            Assert.Equal(422, status);
            Assert.Contains("10.20.0.5", errors!["ipAllowList"]![0]!.GetValue<string>());
            Assert.Empty((await Settings.Get<SecuritySettings>()).IpAllowList);
            Assert.Equal(200, (await Save(admin, "security", f => f["ipAllowList"] = new JsonArray("10.30.0.0/16", "10.20.0.0/24"))).Status);
            Assert.Equal(200, (await Save(admin, "security", f => f["ipAllowList"] = new JsonArray())).Status);

            // no directory: closing local sign-in leaves only the system administrators
            await Settings.Set(new DirectorySettings(), null);
            (status, errors) = await Save(admin, "security", f => f["allowLocalLogin"] = false);
            Assert.Equal(422, status);
            Assert.True(errors!.ContainsKey("allowLocalLogin"));
            Assert.True((await Settings.Get<SecuritySettings>()).AllowLocalLogin);

            // with a directory connected it saves; the directory then cannot be disconnected while local sign-in is closed
            await SignInKit.Directory(app);
            Assert.Equal(200, (await Save(admin, "security", f => f["allowLocalLogin"] = false)).Status);
            (status, errors) = await Save(admin, "directory", f => f["enabled"] = false);
            Assert.Equal(422, status);
            Assert.True(errors!.ContainsKey("enabled"));
            Assert.True((await Settings.Get<DirectorySettings>()).Enabled);
            Assert.Equal(200, (await Save(admin, "security", f => f["allowLocalLogin"] = true)).Status);
            Assert.Equal(200, (await Save(admin, "directory", f => f["enabled"] = false)).Status);
        }
        finally
        {
            await SignInKit.Security(app, s => { s.IpAllowList = []; s.AllowLocalLogin = true; });
            await Settings.Set(new DirectorySettings(), null);
        }
    }

    /// <summary>
    /// A policy written past the checks (a statement run by hand, an older version) that shuts the administrators out:
    /// «raval reset-security», run on the server in a process of its own, puts the defaults back, records what it
    /// replaced, and the running server — which cached the bad policy — takes the defaults once the database announces
    /// the change.
    /// </summary>
    [DbFact]
    public async Task ResetSecurityPutsTheDefaultsBackAndTheRunningServerTakesThem()
    {
        await app.User("sv_reset", admin: true);
        var listener = app.Get<SessionListener>();
        await listener.Settled();
        await app.Db.Exec("""
            update core.settings set value = value || '{"ipAllowList": ["10.99.0.0/16"], "sessionIdleMinutes": 0, "mfaRequired": "Admins"}'::jsonb
            where key = 'security'
            """);
        await app.Db.Exec("""
            insert into core.settings (key, value) values ('security', '{"ipAllowList": ["10.99.0.0/16"], "sessionIdleMinutes": 0, "mfaRequired": "Admins"}')
            on conflict (key) do nothing
            """);
        await listener.Settled();
        Assert.Equal(["10.99.0.0/16"], (await Settings.Get<SecuritySettings>()).IpAllowList); // cached by the server
        Assert.Equal(403, (await app.CookieClient(Office).Send(HttpMethod.Post, "/api/auth/login", new { username = "sv_reset", password = "Test-Pass-12345" })).Status);

        RavalConfig.Save(app.Options);
        Assert.Equal(0, await Cli.Run("reset-security", ["--data-dir", app.Options.DataDir]));
        await listener.Settled();

        var now = await Settings.Get<SecuritySettings>();
        Assert.Empty(now.IpAllowList);
        Assert.Equal((new SecuritySettings().SessionIdleMinutes, "none"), (now.SessionIdleMinutes, now.MfaRequired));
        var admin = await app.Login("sv_reset", from: Office);
        Assert.Equal(200, await admin.Status(HttpMethod.Get, "/api/auth/me"));

        var audit = await app.Db.Scalar<string>("select details::text from core.audit_log where action = 'settings.reset_cli' and object_id = 'security' order by id desc limit 1");
        var details = JsonNode.Parse(audit!)!;
        Assert.Equal(0, details["before"]!["sessionIdleMinutes"]!.GetValue<int>());
        Assert.Contains("ipAllowList", details["changed"]!.AsArray().Select(n => n!.GetValue<string>()));

        // run again: nothing left to replace
        Assert.Equal(0, await Cli.Run("reset-security", ["--data-dir", app.Options.DataDir]));
        audit = await app.Db.Scalar<string>("select details::text from core.audit_log where action = 'settings.reset_cli' order by id desc limit 1");
        Assert.Empty(JsonNode.Parse(audit!)!["changed"]!.AsArray());
    }

    /// <summary>
    /// The instance <see cref="SettingsService.Get{T}"/> hands out is the cache's, shared by every request: a change is made
    /// on a copy (<see cref="SettingsService.Update{T}"/>, which the tests' <see cref="SignInKit.Security"/> uses), so the
    /// section read before a change is still the one to save back — a test that restores it in its finally restores it,
    /// and leaves no policy of its own to the tests that run after it.
    /// </summary>
    [DbFact]
    public async Task TheSectionReadBeforeAChangeStillRestoresIt()
    {
        var before = await Settings.Get<SecuritySettings>();
        var (minutes, allowList) = (before.EmergencySessionMinutes, before.IpAllowList.ToArray());
        try
        {
            await SignInKit.Security(app, s => { s.EmergencySessionMinutes = minutes + 7; s.IpAllowList = ["10.77.0.0/16"]; });
            var changed = await Settings.Get<SecuritySettings>();
            Assert.Equal(minutes + 7, changed.EmergencySessionMinutes);
            Assert.Equal(["10.77.0.0/16"], changed.IpAllowList);
            Assert.Equal(minutes, before.EmergencySessionMinutes);
            Assert.Equal(allowList, before.IpAllowList);
        }
        finally { await Settings.Set(before, null); }
        var restored = await Settings.Get<SecuritySettings>();
        Assert.Equal(minutes, restored.EmergencySessionMinutes);
        Assert.Equal(allowList, restored.IpAllowList);
    }
}
