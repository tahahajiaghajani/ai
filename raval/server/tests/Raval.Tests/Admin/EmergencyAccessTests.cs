using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// Break-glass access. The command line's «raval reset-admin» keeps a domain account a domain account (turning it into a
/// local one only when asked to), and what it and «raval reset-security» did is told to the security officers and
/// auditors — at once when the server runs, else when it next starts. An emergency account, designated and sealed by a
/// system administrator, signs in where the network policy or closed local sign-in shut everyone else out; its sign-in
/// is audited and alerted, its session is short and exempt from the network policy, it has no API tokens, and any other
/// way of setting its password breaks the seal.
/// </summary>
public class EmergencyAccessTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly IPAddress Office = IPAddress.Parse("10.20.0.5"), Outside = IPAddress.Parse("10.99.0.9");

    private Task<int> Alerts(Guid userId, string about) => app.Db.Scalar<int>("""
        select count(*)::int from core.notifications where user_id = @userId and kind = @kind and title like '%' || @about || '%'
        """, new { userId, kind = SecurityAlert.Kind, about });

    [DbFact]
    public async Task ResetAdminKeepsADomainAccountsSourceAndTellsTheSecurityOfficers()
    {
        var officer = await app.User("eg_officer", levels: [BuiltinLevels.SecurityAdmin]);
        var auditor = await app.User("eg_auditor", levels: [BuiltinLevels.Auditor]);
        var domain = await SignInKit.DirectoryUser(app, "eg_domain", admin: true);
        RavalConfig.Save(app.Options);

        // a domain account's password is the directory's: the command refuses, and changes nothing
        Assert.Equal(1, await Cli.ResetAdmin(["eg_domain", "--data-dir", app.Options.DataDir]));
        Assert.Equal(("ldap", (string?)null), await app.Db.One<(string, string?)>("select source, password_hash from iam.users where id = @domain", new { domain }));

        // asked for in so many words, it becomes a local account, and the audit log says so
        Assert.Equal(0, await Cli.ResetAdmin(["eg_domain", "--make-local", "--data-dir", app.Options.DataDir]));
        Assert.Equal("local", await app.Db.Scalar<string>("select source from iam.users where id = @domain", new { domain }));
        var audited = JsonNode.Parse((await app.Db.Scalar<string>("""
            select details::text from core.audit_log where action = 'auth.password_reset_cli' and object_id = @id order by id desc limit 1
            """, new { id = domain.ToString() }))!)!;
        Assert.Equal(("ldap", true, "eg_domain"), (audited.Str("sourceBefore"), audited["madeLocal"]!.GetValue<bool>(), audited.Str("username")));

        // a local account: unlocked, two-step sign-in off, a temporary password to change; the source stays
        var local = await app.User("eg_local", admin: true);
        await app.Db.Exec("update iam.users set locked_until = now() + interval '1 hour', mfa_enabled = true, mfa_secret = 'x' where id = @local", new { local });
        Assert.Equal(0, await Cli.ResetAdmin(["eg_local", "--data-dir", app.Options.DataDir]));
        var row = await app.Db.One<(string Source, bool Mfa, DateTime? Locked, bool MustChange)>(
            "select source, mfa_enabled, locked_until, must_change_password from iam.users where id = @local", new { local });
        Assert.Equal(("local", false, (DateTime?)null, true), (row.Source, row.Mfa, row.Locked, row.MustChange));

        // the running server heard of both and told the security officer and the auditor, once each
        Assert.True(await app.Eventually(async () => await Alerts(officer, "eg_domain") == 1 && await Alerts(auditor, "eg_local") == 1));
        Assert.Equal(0, await app.Get<BreakGlassAnnouncer>().Announce());
        Assert.Equal((1, 1, 1), (await Alerts(officer, "eg_domain"), await Alerts(officer, "eg_local"), await Alerts(auditor, "eg_domain")));
        Assert.Contains("به حساب محلی تبدیل شد", await app.Db.Scalar<string>(
            "select body from core.notifications where user_id = @officer and title like '%eg_domain%'", new { officer }));
    }

    /// <summary>A command run while the server was stopped (or its listener away) is told when the server listens again.</summary>
    [DbFact]
    public async Task ACommandRunWhileTheServerWasStoppedIsToldWhenItListensAgain()
    {
        var officer = await app.User("eg_officer2", levels: [BuiltinLevels.SecurityAdmin]);
        var listener = app.Get<SessionListener>();
        await listener.Settled();
        // what «raval reset-security» writes; the announcement on the channel never reached this server
        await app.Db.Exec("""
            insert into iam.break_glass_events (kind, machine, os_user, details) values ('reset_security', 'RAVAL-SRV', 'operator', '{"changed": ["ipAllowList"]}')
            """);
        var listened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnListened() => listened.TrySetResult();
        listener.Listened += OnListened;
        try
        {
            const string connection = "select pid from pg_stat_activity where datname = current_database() and application_name = @name";
            await app.Db.Exec($"select pg_terminate_backend(pid) from ({connection}) l", new { name = SessionListener.ApplicationName });
            await listened.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally { listener.Listened -= OnListened; }
        Assert.True(await app.Eventually(async () => await Alerts(officer, "سیاست امنیتی به پیش‌فرض برگشت") == 1));
        Assert.Contains("RAVAL-SRV", await app.Db.Scalar<string>(
            "select body from core.notifications where user_id = @officer and kind = @kind and title like '%سیاست امنیتی%'", new { officer, kind = SecurityAlert.Kind }));
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from iam.break_glass_events where announced_at is null"));
    }

    [Fact]
    public void ASealedPasswordPassesTheStrictestPolicy()
    {
        var s = new SecuritySettings { PasswordMinLength = 64, PasswordRequireUpper = true, PasswordRequireLower = true, PasswordRequireDigit = true, PasswordRequireSymbol = true };
        var password = EmergencyAccess.NewPassword(s, "eg_glass");
        Assert.True(password.Length >= 64, password);
        Assert.Empty(PasswordPolicy.Check(password, s, "eg_glass"));
        Assert.True(EmergencyAccess.NewPassword(new SecuritySettings()).Length >= 29);
        Assert.NotEqual(EmergencyAccess.NewPassword(new SecuritySettings()), EmergencyAccess.NewPassword(new SecuritySettings()));
    }

    /// <summary>The server log's line (what a log collector forwards to the SIEM) is written first, and a delivery that
    /// fails never fails the sign-in or command that raised the alert.</summary>
    [Fact]
    public async Task AnAlertIsALogLineForTheSiemEvenWhenThePeopleCannotBeTold()
    {
        var logs = new CapturedLogs();
        await using var sp = new ServiceCollection().AddLogging(b => b.AddProvider(logs)).AddSingleton<ISecurityAlerts, BrokenAlerts>().BuildServiceProvider();
        Assert.False(await EmergencyAccess.Alert(sp, new SecurityAlert("ورود با حساب اضطراری «x»", "از نشانی 10.99.0.9")));
        var line = Assert.Single(logs.Lines, l => l.Category == "Raval.Security" && l.Level == LogLevel.Warning);
        Assert.Equal(EmergencyAccess.AlertEvent.Id, line.EventId.Id);
        Assert.Equal("SECURITY ALERT 7100 security.emergency_access: ورود با حساب اضطراری «x» — از نشانی 10.99.0.9", line.Message);
        Assert.Contains(logs.Lines, l => l.Level == LogLevel.Error && l.Message.Contains("could not be delivered"));
    }

    private sealed class BrokenAlerts : ISecurityAlerts
    {
        public Task Raise(SecurityAlert alert, CancellationToken ct = default) => throw new InvalidOperationException("the database is away");
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, EventId EventId, string Message)> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(CapturedLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Lines.Enqueue((category, logLevel, eventId, formatter(state, exception)));
        }
    }

    private async Task<(int Status, JsonNode? Body, HttpClient Client)> SignIn(string username, string password, IPAddress from)
    {
        var c = app.CookieClient(from);
        var (status, body) = await c.Send(HttpMethod.Post, "/api/auth/login", new { username, password });
        return (status, body, c);
    }

    private async Task<JsonNode> Listed(HttpClient c, string username) =>
        (await c.GetJson("/api/admin/emergency"))["items"]!.AsArray().Single(i => i.Str("username") == username)!;

    [DbFact]
    public async Task TheEmergencyAccountSignsInWhereThePolicyShutsEveryoneOutAndEveryoneHearsOfIt()
    {
        await app.User("eg_sys", admin: true, displayName: "مدیر سامانه");
        var sec = await app.User("eg_sec", levels: [BuiltinLevels.SecurityAdmin]);
        // a security officer's account (not a system administrator's): local sign-in, when closed, would shut it out too
        var glass = await app.User("eg_glass", levels: [BuiltinLevels.SecurityAdmin]);
        var domain = await SignInKit.DirectoryUser(app, "eg_glass_domain");
        var sys = await app.Login("eg_sys", from: Office);
        var secClient = await app.Login("eg_sec", from: Office);

        // a system administrator's decision, of a local account
        Assert.Equal(403, await secClient.Status(HttpMethod.Post, "/api/admin/emergency", new { userId = glass }));
        var notLocal = await sys.Send(HttpMethod.Post, "/api/admin/emergency", new { userId = domain });
        Assert.Equal((400, "not_local"), (notLocal.Status, notLocal.Body.Str("code")));
        Assert.Equal(200, await sys.Status(HttpMethod.Post, "/api/admin/emergency", new { userId = glass }));
        Assert.Equal(1, await Alerts(sec, "حساب اضطراری تازه: «eg_glass»"));

        var password = (await sys.PostJson($"/api/admin/emergency/{glass}/seal", new { })).Str("password");
        Assert.True(password.Length >= 29);
        var listed = await Listed(secClient, "eg_glass");
        Assert.NotNull(listed["sealedAt"]);
        Assert.Equal("مدیر سامانه", listed.Str("sealedByName"));
        Assert.Null(listed["usedAt"]);
        Assert.False(listed["usedSinceSealed"]!.GetValue<bool>());
        // nobody else sets its password, not even through a system administrator's reset
        var reset = await sys.Send(HttpMethod.Post, $"/api/admin/users/{glass}/reset-password", new { });
        Assert.Equal((400, "emergency_account"), (reset.Status, reset.Body.Str("code")));

        var before = await app.Get<SettingsService>().Get<SecuritySettings>();
        try
        {
            // the policy now shuts everyone out from outside: a rule keeps the administrators in the secure room, then the
            // allow list leaves the outside out, and local sign-in is closed
            await SignInKit.Security(app, s =>
            {
                s.IpAllowList = ["10.20.0.0/16", "10.99.0.0/16"];
                s.NetworkRules = [new NetworkRule { Name = "مدیران از اتاق امن", PrincipalType = "admins", Networks = ["10.20.0.0/16"] }];
                s.AllowLocalLogin = false;
                s.EmergencySessionMinutes = 30;
            });
            Assert.Equal(403, (await SignIn("eg_sys", "Test-Pass-12345", Outside)).Status);
            await SignInKit.Security(app, s => s.IpAllowList = ["10.20.0.0/16"]);

            var (status, body, glassClient) = await SignIn("eg_glass", password, Outside);
            Assert.True(status == 200, body?.ToJsonString());
            Assert.Equal(200, await glassClient.Status(HttpMethod.Get, "/api/auth/me"));
            Assert.Equal(200, await glassClient.Status(HttpMethod.Get, "/api/admin/emergency"));
            // a short session, audited and told to the security officers (not to the emergency account itself)
            var minutes = await app.Db.Scalar<double>("""
                select extract(epoch from expires_at - now()) / 60 from iam.sessions where user_id = @glass and revoked_at is null order by created_at desc limit 1
                """, new { glass });
            Assert.InRange(minutes, 28, 31);
            Assert.Equal(1, await app.Db.Scalar<int>("select count(*)::int from core.audit_log where action = 'auth.emergency_login' and object_id = @id", new { id = glass.ToString() }));
            Assert.Equal(1, await Alerts(sec, "ورود با حساب اضطراری «eg_glass»"));
            Assert.Equal(0, await Alerts(glass, "ورود با حساب اضطراری"));
            listed = await Listed(secClient, "eg_glass");
            Assert.NotNull(listed["usedAt"]);
            Assert.True(listed["usedSinceSealed"]!.GetValue<bool>());

            // a password set any other way breaks the seal
            Assert.Equal(200, await glassClient.Status(HttpMethod.Post, "/api/auth/change-password", new { current = password, @new = "Known-To-Me-2026" }));
            Assert.Null((await Listed(secClient, "eg_glass"))["sealedAt"]);

            // released: the exemption ends, with its sessions
            var (_, _, again) = await SignIn("eg_glass", "Known-To-Me-2026", Outside);
            Assert.Equal(200, await again.Status(HttpMethod.Get, "/api/auth/me"));
            Assert.Equal(200, await sys.Status(HttpMethod.Delete, $"/api/admin/emergency/{glass}"));
            Assert.Equal(401, await again.Status(HttpMethod.Get, "/api/auth/me"));
            var refused = await SignIn("eg_glass", "Known-To-Me-2026", Outside);
            Assert.Equal((403, "network_not_allowed"), (refused.Status, refused.Body.Str("code")));
            Assert.Equal(1, await Alerts(sec, "«eg_glass» دیگر حساب اضطراری نیست"));
            Assert.DoesNotContain((await secClient.GetJson("/api/admin/emergency"))["items"]!.AsArray(), i => i.Str("username") == "eg_glass");
        }
        finally { await app.Get<SettingsService>().Set(before, null); }
    }

    [DbFact]
    public async Task AnEmergencyAccountHasOnlyItsShortSessionsAndTheyAreExemptFromTheNetworkPolicyOnEveryRequest()
    {
        await app.User("eg_sys3", admin: true);
        var glass = await app.User("eg_glass3", admin: true);
        var sys = await app.Login("eg_sys3", from: Office);
        // an API token, even a service account's with every global right and every scope, never designates
        var svc = await app.User("eg.svc3", admin: true);
        await app.Db.Exec("update iam.users set is_service = true, password_hash = null where id = @svc", new { svc });
        var adminToken = (await sys.PostJson("/api/admin/api-tokens", new { name = "eg-admin", userId = svc, scopes = new[] { "admin" } })).Str("token");
        Assert.Equal(403, await app.TokenClient(adminToken, Office).Status(HttpMethod.Post, "/api/admin/emergency", new { userId = glass }));

        // the session and the personal token (made before they ended) it had before end when it becomes an emergency account
        var earlier = await app.Login("eg_glass3", from: Office);
        var token = "rv_" + Raval.Core.Security.Tokens.New();
        await app.Db.Exec("""
            insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at, created_by)
            values (gen_random_uuid(), @glass, 'eg', @hash, array['read'], now() + interval '30 days', @glass)
            """, new { glass, hash = Raval.Core.Security.Tokens.Sha256(token) });
        Assert.Equal(200, await app.TokenClient(token, Office).Status(HttpMethod.Get, "/api/auth/me"));
        Assert.Equal(200, await sys.Status(HttpMethod.Post, "/api/admin/emergency", new { userId = glass }));
        Assert.Equal(401, await earlier.Status(HttpMethod.Get, "/api/auth/me"));
        Assert.Equal(401, await app.TokenClient(token, Office).Status(HttpMethod.Get, "/api/auth/me"));
        // a token put back by hand signs nobody in either
        await app.Db.Exec("update iam.api_tokens set revoked_at = null where user_id = @glass", new { glass });
        Assert.Equal(401, await app.TokenClient(token, Office).Status(HttpMethod.Get, "/api/auth/me"));

        var password = (await sys.PostJson($"/api/admin/emergency/{glass}/seal", new { })).Str("password");
        var (status, _, glassClient) = await SignIn("eg_glass3", password, Outside);
        Assert.Equal(200, status);
        // and it makes none
        var noToken = await glassClient.Send(HttpMethod.Post, "/api/me/api-tokens", new { name = "x", scopes = new[] { "read" } });
        Assert.Equal((400, "emergency_account"), (noToken.Status, noToken.Body.Str("code")));

        var before = await app.Get<SettingsService>().Get<SecuritySettings>();
        try
        {
            // the allow list changes while both are signed in: the emergency session goes on, another one is refused
            await SignInKit.Security(app, s => s.IpAllowList = ["10.20.0.0/16"]);
            Assert.Equal(200, await glassClient.Status(HttpMethod.Get, "/api/auth/me"));
            var other = app.CookieClient(Outside);
            other.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={await app.Get<SessionStore>().Create(await app.User("eg_other3"), true, null, null)}");
            var refused = await other.Send(HttpMethod.Get, "/api/auth/me");
            Assert.Equal((403, "network_not_allowed"), (refused.Status, refused.Body.Str("code")));
        }
        finally { await app.Get<SettingsService>().Set(before, null); }
    }

    /// <summary>From where the policy lets people in, the lockout holds for the account that signs in from anywhere as for
    /// any other, and its lock is told at once.</summary>
    [DbFact]
    public async Task GuessingTheEmergencyAccountWhereThePolicyLetsPeopleInLocksItAndSaysSo()
    {
        await app.User("eg_sys5", admin: true);
        var sec = await app.User("eg_sec5", levels: [BuiltinLevels.SecurityAdmin]);
        var glass = await app.User("eg_glass5", admin: true);
        var sys = await app.Login("eg_sys5", from: Office);
        Assert.Equal(200, await sys.Status(HttpMethod.Post, "/api/admin/emergency", new { userId = glass }));
        var s = await app.Get<SettingsService>().Get<SecuritySettings>();
        Assert.Empty(s.IpAllowList);
        for (var i = 0; i < s.LockoutThreshold; i++)
            Assert.Equal(401, (await SignIn("eg_glass5", "Wrong-Guess-" + i, Outside)).Status);
        Assert.Equal(423, (await SignIn("eg_glass5", "Wrong-Guess-x", Outside)).Status);
        Assert.Equal(1, await Alerts(sec, "حساب اضطراری «eg_glass5» قفل شد"));
        Assert.Contains("10.99.0.9", await app.Db.Scalar<string>(
            "select body from core.notifications where user_id = @sec and title like '%eg_glass5» قفل شد%'", new { sec }));
    }

    /// <summary>
    /// From where the policy refuses everyone else (the allow list, or a rule that names the account), the emergency
    /// account gets in with its password only: a wrong or missing one is answered exactly as for any other name — 403
    /// network_not_allowed, as for a person, an administrator the rule names, a name nobody has — and counts nothing, so an
    /// outsider can neither pick the break-glass account out of all the names nor keep it locked. The security officers
    /// hear that it is being guessed, once the guesses reach the lockout threshold; the sealed password still works.
    /// </summary>
    [DbFact]
    public async Task FromWhereThePolicyRefusesItTheEmergencyAccountIsNeitherFoundNorLocked()
    {
        await app.User("eg_sys6", admin: true);
        var sec = await app.User("eg_sec6", levels: [BuiltinLevels.SecurityAdmin]);
        var glass = await app.User("eg_glass6", admin: true);
        await app.User("eg_plain6");
        await app.User("eg_admin6", admin: true);
        var sys = await app.Login("eg_sys6", from: Office);
        Assert.Equal(200, await sys.Status(HttpMethod.Post, "/api/admin/emergency", new { userId = glass }));
        var password = (await sys.PostJson($"/api/admin/emergency/{glass}/seal", new { })).Str("password");
        var before = await app.Get<SettingsService>().Get<SecuritySettings>();
        var threshold = before.LockoutThreshold;
        async Task<string> Answer(string username, string? guess)
        {
            var (status, body, _) = await SignIn(username, guess!, Outside);
            return $"{status} {body.Str("code")} {body.Str("title")}";
        }
        try
        {
            // the allow list leaves the outside out; then a rule keeps every administrator in the office instead
            foreach (var policy in new Action<SecuritySettings>[]
            {
                s => s.IpAllowList = ["10.20.0.0/16"],
                s => { s.IpAllowList = []; s.NetworkRules = [new NetworkRule { Name = "مدیران از دفتر", PrincipalType = "admins", Networks = ["10.20.0.0/16"] }]; },
            })
            {
                await SignInKit.Security(app, policy);
                var refused = await Answer("eg_admin6", "Wrong-Guess-0");
                Assert.StartsWith("403 network_not_allowed ", refused);
                for (var i = 0; i <= threshold; i++)
                    Assert.Equal(refused, await Answer("eg_glass6", "Wrong-Guess-" + i));
                Assert.Equal(await Answer("eg_admin6", ""), await Answer("eg_glass6", ""));
                Assert.Equal((0, (DateTime?)null), await app.Db.One<(int, DateTime?)>("select failed_logins, locked_until from iam.users where id = @glass", new { glass }));
            }
            await SignInKit.Security(app, s => s.IpAllowList = ["10.20.0.0/16"]);
            Assert.StartsWith("403 network_not_allowed ", await Answer("eg_plain6", "Wrong-Guess-0"));
            Assert.Equal(await Answer("eg_nobody6", "Wrong-Guess-0"), await Answer("eg_glass6", "Wrong-Guess-x"));

            // audited as guesses of it, and told to the security officers once (not at every guess)
            Assert.True(await app.Db.Scalar<int>("""
                select count(*)::int from core.audit_log
                where action = 'auth.login_failed' and object_id = @id and details->>'reason' = 'bad_password' and details->>'outside' = 'true'
                """, new { id = glass.ToString() }) >= 2 * threshold);
            Assert.Equal(1, await Alerts(sec, "حساب اضطراری «eg_glass6» از بیرون شبکه‌های مجاز حدس زده می‌شود"));
            Assert.Contains("10.99.0.9", await app.Db.Scalar<string>(
                "select body from core.notifications where user_id = @sec and title like '%eg_glass6» از بیرون%'", new { sec }));

            // the day it is needed, its sealed password signs it in, from there and from the office
            var (status, body, glassClient) = await SignIn("eg_glass6", password, Outside);
            Assert.True(status == 200, body?.ToJsonString());
            Assert.Equal(200, await glassClient.Status(HttpMethod.Get, "/api/auth/me"));
            Assert.Equal(200, (await SignIn("eg_glass6", password, Office)).Status);
        }
        finally { await app.Get<SettingsService>().Set(before, null); }
    }

    /// <summary>What break-glass is for: from where the policy shuts everyone out, the emergency session puts it right. That
    /// session is exempt from the network policy on every request, so a policy that leaves its own address out shuts out
    /// nobody who saves it: it is not made to add where it is (which would open the policy to that address for everyone).
    /// Other sessions are still kept from shutting themselves out.</summary>
    [DbFact]
    public async Task TheEmergencySessionPutsThePolicyRightFromWhereItShutsEveryoneOut()
    {
        await app.User("eg_sys7", admin: true);
        var glass = await app.User("eg_glass7", admin: true);
        var sys = await app.Login("eg_sys7", from: Office);
        Assert.Equal(200, await sys.Status(HttpMethod.Post, "/api/admin/emergency", new { userId = glass }));
        var password = (await sys.PostJson($"/api/admin/emergency/{glass}/seal", new { })).Str("password");
        var before = await app.Get<SettingsService>().Get<SecuritySettings>();
        try
        {
            // a wrong office range in the allow list, and local sign-in closed: nobody else gets in
            await SignInKit.Security(app, s => { s.IpAllowList = ["10.30.0.0/16"]; s.AllowLocalLogin = false; });
            Assert.Equal(403, await sys.Status(HttpMethod.Get, "/api/auth/me"));
            var (status, body, glassClient) = await SignIn("eg_glass7", password, Outside);
            Assert.True(status == 200, body?.ToJsonString());

            // from outside every network it names: the right range, local sign-in open again, the administrators kept in the office
            var settings = await glassClient.GetJson("/api/admin/settings/security");
            settings["ipAllowList"] = new JsonArray("10.20.0.0/16");
            settings["allowLocalLogin"] = true;
            settings["networkRules"] = new JsonArray(new JsonObject
            {
                ["name"] = "مدیران از دفتر", ["principalType"] = "admins", ["networks"] = new JsonArray("10.20.0.0/16"),
            });
            var (saved, refusal) = await glassClient.Send(HttpMethod.Put, "/api/admin/settings/security", settings);
            Assert.True(saved == 200, refusal?.ToJsonString());
            var stored = await app.Get<SettingsService>().Get<SecuritySettings>();
            Assert.Equal(new[] { "10.20.0.0/16" }, stored.IpAllowList);
            Assert.True(stored.AllowLocalLogin);
            Assert.Equal("مدیران از دفتر", Assert.Single(stored.NetworkRules).Name);
            Assert.Equal(200, await glassClient.Status(HttpMethod.Get, "/api/auth/me"));

            // the administrators are back in, and an ordinary session is still kept from shutting itself out
            Assert.Equal(200, await sys.Status(HttpMethod.Get, "/api/auth/me"));
            var theirs = await sys.GetJson("/api/admin/settings/security");
            theirs["ipAllowList"] = new JsonArray("10.30.0.0/16");
            var (kept, errors) = await sys.Send(HttpMethod.Put, "/api/admin/settings/security", theirs);
            Assert.True(kept == 422, errors?.ToJsonString());
            Assert.NotNull(errors!["errors"]!["ipAllowList"]);
        }
        finally { await app.Get<SettingsService>().Set(before, null); }
    }

    [DbFact]
    public async Task TheEmergencySessionLengthIsKeptWithinItsLimits()
    {
        await app.User("eg_sys4", admin: true);
        var sys = await app.Login("eg_sys4");
        var settings = await sys.GetJson("/api/admin/settings/security");
        foreach (var minutes in new[] { 4, 241 })
        {
            settings["emergencySessionMinutes"] = minutes;
            var (status, body) = await sys.Send(HttpMethod.Put, "/api/admin/settings/security", settings);
            Assert.True(status == 422, body?.ToJsonString());
            Assert.NotNull(body!["errors"]!["emergencySessionMinutes"]);
        }
    }
}
