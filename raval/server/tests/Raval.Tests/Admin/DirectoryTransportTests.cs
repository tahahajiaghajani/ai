using System.Text.Json.Nodes;
using Raval.Core.Settings;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// How Raval reaches Active Directory: LDAPS with the server's certificate checked unless an administrator chooses
/// otherwise, plain LDAP (every person's password readable on the wire) or an unchecked certificate only as the
/// acknowledged opt-out of a test lab, and several domain controllers asked in order — one that cannot be reached hands
/// over to the next and rests, while a refused password is never retried elsewhere.
/// </summary>
public class DirectoryTransportTests(AdminApp app) : IClassFixture<AdminApp>
{
    [Theory]
    [InlineData("dc1.bank.local", 636, "dc1.bank.local:636")]
    [InlineData("DC2.Bank.Local:3269", 636, "dc2.bank.local:3269")]
    [InlineData(" 10.0.0.5 ", 389, "10.0.0.5:389")]
    [InlineData("[2001:db8::5]:636", 389, "[2001:db8::5]:636")]
    [InlineData("2001:db8::5", 636, "[2001:db8::5]:636")]
    [InlineData("dc1.bank.local:۶۳۶", 389, "dc1.bank.local:636")]
    [InlineData("dc_old.bank.local", 389, "dc_old.bank.local:389")]
    [InlineData("ldaps://dc1.bank.local", 636, null)]
    [InlineData("dc1.bank.local dc2.bank.local", 636, null)]
    [InlineData("dc1.bank.local:70000", 636, null)]
    [InlineData("dc1.bank.local:", 636, null)]
    [InlineData("-dc1.bank.local", 636, null)]
    [InlineData("dc1..bank.local", 636, null)]
    [InlineData("10.0.5", 636, null)]
    [InlineData("[dc1.bank.local]:636", 636, null)]
    [InlineData("", 636, null)]
    public void AServerIsAHostAndAPort(string entry, int defaultPort, string? server) =>
        Assert.Equal(server, LdapServer.TryParse(entry, defaultPort, out var s) ? s.ToString() : null);

    [Fact]
    public void TheControllersAreTheHostThenTheFallbacksEachOnce()
    {
        var s = new DirectorySettings { Host = "dc1.bank.local", Port = 636, FallbackHosts = ["dc2.bank.local", "DC1.bank.local", "dc3.bank.local:3269"] };
        Assert.Equal(["dc1.bank.local:636", "dc2.bank.local:636", "dc3.bank.local:3269"], s.Servers().Select(x => x.ToString()));
        // a host stored before fallbacks existed, listing several as the Windows LDAP client read them
        Assert.Equal(["dc1.bank.local:389", "dc2.bank.local:389"], new DirectorySettings { Host = "dc1.bank.local dc2.bank.local", Port = 389 }.Servers().Select(x => x.ToString()));
    }

    private async Task<(int Status, JsonObject? Errors)> Save(HttpClient c, Action<JsonObject> change)
    {
        var form = (await c.GetJson("/api/admin/settings/directory")).AsObject();
        change(form);
        var (status, body) = await c.Send(HttpMethod.Put, "/api/admin/settings/directory", form);
        return (status, body?["errors"] as JsonObject);
    }

    private static string Errors(JsonObject? errors, string field) =>
        string.Join(" | ", errors?[field]?.AsArray().Select(e => e!.GetValue<string>()) ?? []);

    [DbFact]
    public async Task PlainLdapIsRefusedOnSaveUnlessAcknowledgedForATestLab()
    {
        await app.User("dt_saver", admin: true);
        var c = await app.Login("dt_saver");
        var form = await c.GetJson("/api/admin/settings/directory");
        Assert.Equal(("ldaps", 636, true, false), (form.Str("security"), form["port"]!.GetValue<int>(), form["validateCertificate"]!.GetValue<bool>(),
            form["allowInsecureConnection"]!.GetValue<bool>()));

        var plain = await Save(c, f => { f["security"] = "none"; f["port"] = 389; });
        Assert.Equal(422, plain.Status);
        Assert.Contains("بدون رمزنگاری، گذرواژهٔ هر کاربر", Errors(plain.Errors, "security"));
        var unchecked_ = await Save(c, f => f["validateCertificate"] = false);
        Assert.Equal(422, unchecked_.Status);
        Assert.Contains("بدون بررسی گواهی", Errors(unchecked_.Errors, "validateCertificate"));
        var fallbacks = await Save(c, f => f["fallbackHosts"] = new JsonArray("dc2.bank.local", "ldaps://dc3.bank.local"));
        Assert.Equal(422, fallbacks.Status);
        Assert.Contains("«ldaps://dc3.bank.local»", Errors(fallbacks.Errors, "fallbackHosts"));
        var two = await Save(c, f => f["host"] = "dc1.bank.local dc2.bank.local");
        Assert.Equal(422, two.Status);
        Assert.Contains("سرورهای جایگزین", Errors(two.Errors, "host"));
        Assert.False((await app.Get<SettingsService>().Get<DirectorySettings>()).IsInsecure());

        // acknowledged as a test lab's: stored, and the directory page says the connection is not protected
        var lab = await Save(c, f =>
        {
            f["host"] = "dc1.lab.local";
            f["fallbackHosts"] = new JsonArray("dc2.lab.local:3389");
            f["security"] = "none";
            f["port"] = 389;
            f["allowInsecureConnection"] = true;
        });
        Assert.Equal(200, lab.Status);
        var status = await c.GetJson("/api/admin/directory/status");
        Assert.True(status["insecure"]!.GetValue<bool>());
        Assert.True(status["insecureAcknowledged"]!.GetValue<bool>());
        Assert.Equal(["dc1.lab.local:389", "dc2.lab.local:3389"], status["servers"]!.AsArray().Select(x => x!.GetValue<string>()));

        // a plain connection stored before the rule (an upgraded server) keeps working, the page says so, and the next
        // save of the section has to choose
        var stored = await app.Get<SettingsService>().Get<DirectorySettings>();
        stored.AllowInsecureConnection = false;
        await app.Get<SettingsService>().Set(stored, null);
        status = await c.GetJson("/api/admin/directory/status");
        Assert.True(status["insecure"]!.GetValue<bool>());
        Assert.False(status["insecureAcknowledged"]!.GetValue<bool>());
        Assert.Equal(422, (await Save(c, _ => { })).Status);
        Assert.Equal(200, (await Save(c, f => { f["security"] = "starttls"; f["port"] = 389; })).Status);
        Assert.Equal(200, (await Save(c, f => { f["security"] = "ldaps"; f["port"] = 636; f["fallbackHosts"] = new JsonArray(); })).Status);
    }

    private async Task<int> SignIn(string username, string password) =>
        (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username, password })).Status;

    [DbFact]
    public async Task SignInFailsOverToTheNextDomainControllerAndADeadOneRests()
    {
        var connector = app.Get<LdapConnector>();
        await app.Get<SettingsService>().Set(new DirectorySettings
        {
            Enabled = true, Host = "dc1.bank.local", FallbackHosts = ["dc2.bank.local", "dc3.bank.local:3269"],
            BindDn = app.Ldap.ServiceDn, BindPassword = app.Ldap.ServicePassword, BaseDn = "DC=bank,DC=local", Domain = "BANK", UpnSuffix = "bank.local",
        }, null);
        app.Ldap.AddUser("dt.ali", "علی دامنه", "Domain-Pass-1");
        app.Ldap.DownHosts["dc1.bank.local"] = true;
        try
        {
            app.Ldap.Attempts.Clear();
            Assert.Equal(200, await SignIn("dt.ali", "Domain-Pass-1"));
            // dc1 was asked once; dc2 answered the service account and then checked the person's password
            Assert.Equal(["dc1.bank.local:636", "dc2.bank.local:636", "dc2.bank.local:636"], app.Ldap.Attempts.ToArray());

            // the next sign-in does not wait for dc1 again
            app.Ldap.Attempts.Clear();
            Assert.Equal(200, await SignIn("dt.ali", "Domain-Pass-1"));
            Assert.DoesNotContain("dc1.bank.local:636", app.Ldap.Attempts);

            // a wrong password is the directory's answer: no other controller is asked to count it again
            app.Ldap.Attempts.Clear();
            Assert.Equal(401, await SignIn("dt.ali", "Wrong-Pass-1"));
            Assert.Equal(["dc2.bank.local:636", "dc2.bank.local:636"], app.Ldap.Attempts.ToArray());

            // the directory page names the controller that rests
            await app.User("dt_watcher", admin: true);
            var watcher = await app.Login("dt_watcher");
            var failing = Assert.Single((await watcher.GetJson("/api/admin/directory/status"))["failing"]!.AsArray());
            Assert.Equal("dc1.bank.local:636", failing.Str("server"));

            // none can be reached: the directory is unavailable (503), and every controller was asked once
            app.Ldap.DownHosts["dc2.bank.local"] = true;
            app.Ldap.DownHosts["dc3.bank.local"] = true;
            app.Ldap.Attempts.Clear();
            Assert.Equal(503, await SignIn("dt.ali", "Domain-Pass-1"));
            Assert.Equal(["dc2.bank.local:636", "dc3.bank.local:3269", "dc1.bank.local:636"], app.Ldap.Attempts.ToArray());

            // once the rest is over the first controller is asked first again
            app.Ldap.DownHosts.Clear();
            connector.Rest = TimeSpan.Zero;
            app.Ldap.Attempts.Clear();
            Assert.Equal(200, await SignIn("dt.ali", "Domain-Pass-1"));
            Assert.Equal("dc1.bank.local:636", app.Ldap.Attempts.First());
            Assert.Empty(connector.Failing(await app.Get<SettingsService>().Get<DirectorySettings>()));
        }
        finally
        {
            connector.Rest = TimeSpan.FromMinutes(1);
            app.Ldap.DownHosts.Clear();
        }
    }

    [DbFact]
    public async Task TheConnectionTestNamesTheControllerThatAnsweredAndNeverTriesAnUnprotectedOne()
    {
        await app.User("dt_tester", admin: true);
        var c = await app.Login("dt_tester");
        app.Ldap.AddUser("dt.sara", "سارا دامنه", "Domain-Pass-2");
        var settings = new JsonObject
        {
            ["enabled"] = true, ["host"] = "dc1.bank.local", ["fallbackHosts"] = new JsonArray("dc2.bank.local"), ["port"] = 636, ["security"] = "ldaps",
            ["validateCertificate"] = true, ["bindDn"] = app.Ldap.ServiceDn, ["bindPassword"] = app.Ldap.ServicePassword, ["baseDn"] = "DC=bank,DC=local",
        };
        app.Ldap.DownHosts["dc1.bank.local"] = true;
        try
        {
            var answered = await c.PostJson("/api/admin/directory/test", new { settings, username = "dt.sara" });
            Assert.True(answered["ok"]!.GetValue<bool>(), answered.ToJsonString());
            Assert.StartsWith("dc2.bank.local:636 — ", answered["steps"]![0].Str("message"));
            Assert.Contains(answered["warnings"]!.AsArray(), w => w!.GetValue<string>().Contains("dc1.bank.local:636"));

            // plain LDAP that nobody acknowledged: the service account's password is not sent to try it
            settings["security"] = "none";
            settings["port"] = 389;
            app.Ldap.Attempts.Clear();
            var plain = await c.PostJson("/api/admin/directory/test", new { settings, username = (string?)null });
            Assert.False(plain["ok"]!.GetValue<bool>());
            Assert.Contains("آزموده نشد", plain["steps"]![0].Str("message"));
            Assert.Empty(app.Ldap.Attempts);

            // a test lab's, acknowledged: tried, with the warning
            settings["allowInsecureConnection"] = true;
            var lab = await c.PostJson("/api/admin/directory/test", new { settings, username = (string?)null });
            Assert.True(lab["ok"]!.GetValue<bool>(), lab.ToJsonString());
            Assert.Contains(lab["warnings"]!.AsArray(), w => w!.GetValue<string>().Contains("بدون رمزنگاری"));
        }
        finally { app.Ldap.DownHosts.Clear(); }
    }
}
