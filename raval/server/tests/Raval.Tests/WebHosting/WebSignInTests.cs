using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Tests.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.WebHosting;

/// <summary>The sign-in page of the web edition, which the whole Internet reaches: strangers lock nobody out, learn no names and
/// do not fill the database; and a database that takes no writes any more still shows people what they have.</summary>
public class WebSignInTests(WebApp web) : IClassFixture<WebApp>
{
    private static int _last;
    private static string Name(string of) => of + Guid.NewGuid().ToString("N")[..8];
    /// <summary>An address nobody in these tests has used (TEST-NET-3).</summary>
    private static string Address() => $"203.0.113.{Interlocked.Increment(ref _last)}";

    /// <summary>A sign-in from an address, as the host's proxy forwards it: the status, the code and the message.</summary>
    private async Task<(int Status, string? Code, string? Title)> Try(string ip, string username, string password = "not-the-password", Container? at = null)
    {
        var c = (at ?? web.One).Client();
        c.DefaultRequestHeaders.Add("X-Vercel-Forwarded-For", ip);
        using var r = await c.PostAsJsonAsync("/api/auth/login", new { username, password });
        var body = await r.Content.ReadFromJsonAsync<JsonNode>();
        return ((int)r.StatusCode, body.Str("code"), body.Str("title"));
    }

    private async Task<int> SignIn(string ip, string username) => (await Try(ip, username, WebApp.Password)).Status;

    private Task<int> Audited(string action, string ip) =>
        web.Db.Scalar<int>("select count(*)::int from core.audit_log where action = @action and details->>'ip' = @ip", new { action, ip });

    [DbFact]
    public async Task WrongPasswordsLockANameOnlyWhereTheyComeFrom()
    {
        var (person, nobody, stranger, owner) = (Name("Person"), Name("nobody"), Address(), Address());
        var id = await web.Person(person);
        // (through both processes: they count together)
        async Task<List<(int Status, string? Code, string? Title)>> Guess(string name)
        {
            var got = new List<(int, string?, string?)>();
            for (var i = 0; i < 6; i++) got.Add(await Try(stranger, name.ToUpperInvariant(), at: i % 2 == 0 ? web.One : web.Two));
            return got;
        }
        var guesses = await Task.WhenAll(Guess(person), Guess(nobody));
        // a name nobody has is answered like one that exists
        Assert.Equal(guesses[0], guesses[1]);
        Assert.Equal([401, 401, 401, 401, 401, 423], guesses[0].Select(g => g.Status));
        Assert.Equal("locked", guesses[0][5].Code);
        // the right password does not open it there, and does everywhere else
        Assert.Equal(423, await SignIn(stranger, person));
        Assert.Null(await web.Db.Scalar<DateTime?>("select locked_until from iam.users where id = @id", new { id }));
        Assert.Equal(1, await Audited("auth.locked", stranger)); // (of the account; a name without one has nothing to lock)
        var admin = await Admin();
        Assert.True(await Locked(admin, id));
        Assert.Equal(200, await SignIn(owner, person.ToUpperInvariant())); // (a name is the same in any case: phones write its first letter large)
        // that the owner was there is nothing the stranger sees: for them it stays shut, as a name nobody has does
        Assert.True(await Locked(admin, id));
        Assert.Equal(423, (await Try(stranger, person)).Status);
    }

    private Task<int?> Failures(string username, string network) => web.Db.Scalar<int?>(
        "select failures from iam.sign_in_failures where username = @username and network = @network::cidr and counts_until > now()", new { username, network });

    /// <summary>So many tries at the name from there, so far.</summary>
    private Task Tried(string username, string network, int failures) => web.Db.Exec("""
        insert into iam.sign_in_failures (username, network, failures, counts_until) values (@username, @network::cidr, @failures, now() + interval '5 minutes')
        """, new { username, network, failures });

    [DbFact]
    public async Task OfManyTriesAtOnceNoMoreAreLookedAtThanOfTriesOneAfterTheOther()
    {
        var (person, stranger) = (Name("person"), Address());
        await web.Person(person);
        // (a check takes a tenth of a second: counted only afterwards, all of them would be let through, and lock the name for all)
        var tries = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Try(stranger, person, at: i % 2 == 0 ? web.One : web.Two)));
        Assert.Equal((5, 35), (tries.Count(t => t.Status == 401), tries.Count(t => t.Status == 423)));
        Assert.Equal(5, await Failures(person, "0.0.0.0/0"));
        Assert.Equal(200, await SignIn(Address(), person));
    }

    [DbFact]
    public async Task TheRightPasswordGivesItsNetworkTheTriesBack()
    {
        var (person, careful, ip) = (Name("person"), Name("careful"), Address());
        await web.Person(person);
        var id = await web.Person(careful);
        await web.Db.Exec("update iam.users set mfa_enabled = true, mfa_secret = @secret where id = @id",
            new { id, secret = web.One.Get<SecretProtector>().Protect(Totp.NewSecret()) });
        foreach (var name in new[] { person, careful })
        {
            await Tried(name, ip, 4);
            await Tried(name, "0.0.0.0/0", 4);
            Assert.Equal(200, await SignIn(ip, name)); // (the last one; with two-step sign-in it asks for the code)
            Assert.Null(await Failures(name, ip));
            Assert.Equal(4, await Failures(name, "0.0.0.0/0")); // what came from everywhere goes on counting
        }
    }

    [DbFact]
    public async Task ANameWithoutAPasswordToLookAtTakesAsLongAndATryNotLookedAtIsGivenBack()
    {
        var (disabled, person, ip) = (Name("disabled"), Name("person"), Address());
        await web.Person(disabled);
        await web.Person(person);
        await web.Db.Exec("update iam.users set status = 'disabled' where username = @disabled::citext", new { disabled });
        // the line of the password checks is long: who is answered before it has moved on has looked at no password
        var workers = Math.Max(1, Environment.ProcessorCount / 2);
        var line = Enumerable.Range(0, 20 * workers).Select(_ => PasswordHasher.VerifyAsync("x", PasswordHasher.Nobody)).ToList();
        async Task Waits(string name)
        {
            Assert.Equal(401, (await Try(Address(), name)).Status);
            Assert.InRange(line.Count(c => c.IsCompleted), line.Count - workers, line.Count);
        }
        async Task Leaves()
        {
            using var left = new CancellationTokenSource();
            var c = web.One.Client();
            c.DefaultRequestHeaders.Add("X-Vercel-Forwarded-For", ip);
            var asked = c.PostAsJsonAsync("/api/auth/login", new { username = person, password = WebApp.Password }, left.Token);
            await WebApp.Soon(async () => await Failures(person, ip) == 1, "the try is taken before its password is looked at");
            await left.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
            await WebApp.Soon(async () => await Failures(person, ip) == 0, "the try is given back");
        }
        await Task.WhenAll(Waits(Name("nobody")), Waits(disabled), Leaves());
        Assert.DoesNotContain(true, await Task.WhenAll(line)); // (and it is nobody's password)
    }

    private async Task<HttpClient> Admin()
    {
        var name = Name("admin");
        await web.Person(name, admin: true);
        return await web.One.Login(name);
    }

    private static async Task<bool> Locked(HttpClient admin, Guid id)
    {
        var one = (await admin.GetJson($"/api/admin/users/{id}"))["locked"]!.GetValue<bool>();
        var listed = (await admin.GetJson("/api/admin/users?status=locked&pageSize=100"))["items"]!.AsArray().Any(u => u!["id"]!.GetValue<Guid>() == id);
        Assert.Equal(one, listed);
        return one;
    }

    [DbFact]
    public async Task ALockIsLiftedByAnAdministratorAndFromTheDatabase()
    {
        var (person, chief, stranger) = (Name("person"), Name("chief"), Address());
        var (id, chiefId) = (await web.Person(person), await web.Person(chief, admin: true));
        Task Lock(string name) => web.Db.Exec("""
            insert into iam.sign_in_failures (username, network, failures, counts_until, locked_until)
            select lower(@name), net::cidr, 9, now() + interval '5 minutes', now() + interval '10 minutes' from unnest(array['0.0.0.0/0', @stranger]) net
            on conflict (username, network) do update set locked_until = excluded.locked_until
            """, new { name, stranger });
        var admin = await Admin();
        await Lock(person);
        Assert.Equal(423, await SignIn(Address(), person)); // (for all networks)
        Assert.True(await Locked(admin, id));
        await admin.PostJson($"/api/admin/users/{id}/unlock", new { });
        Assert.False(await Locked(admin, id));
        Assert.Equal(200, await SignIn(stranger, person));

        await Lock(chief);
        var temporary = await web.Db.Scalar<string>("select iam.reset_admin(@chief)", new { chief });
        Assert.Equal(200, (await Try(stranger, chief, temporary!)).Status);
        Assert.False(await Locked(admin, chiefId));
    }

    [DbFact]
    public async Task AnAddressOfVersionSixIsCountedByItsNetwork()
    {
        var (a, b) = (Name("six"), $"2001:db8:{++_last:x}");
        await web.Person(a);
        for (var i = 1; i <= 5; i++) Assert.Equal(401, (await Try($"{b}:1::{i:x}", a)).Status);
        Assert.Equal(423, await SignIn($"{b}:1:ffff::9", a));
        Assert.Equal(200, await SignIn($"{b}:2::1", a));
    }

    [DbFact]
    public async Task GuessesFromManyNetworksTogetherLockANameForAllButAnEmergencyAccount()
    {
        var (person, emergency) = (Name("person"), Name("glass"));
        await web.Person(person);
        var glass = await web.Person(emergency);
        await web.Db.Exec("update iam.users set emergency = true where id = @glass", new { glass });
        // ninety-eight guesses so far, one or two from each of many addresses
        await web.Db.Exec("""
            insert into iam.sign_in_failures (username, network, failures, counts_until) select name, '0.0.0.0/0', 98, now() + interval '5 minutes' from unnest(@names) name
            """, new { names = new[] { person, emergency } });
        foreach (var name in new[] { person, emergency })
        {
            string ip;
            Assert.Equal(401, (await Try(Address(), name)).Status);
            Assert.Equal(401, (await Try(ip = Address(), name)).Status);
            Assert.Equal(1, await Audited("auth.locked", ip));
        }
        Assert.Equal(423, await SignIn(Address(), person));
        // a wrong password of it is answered as that of any other name, so that nobody learns which one it is
        Assert.Equal(await Try(Address(), person), await Try(Address(), emergency));
        Assert.Equal(200, await SignIn(Address(), emergency));
        Assert.Equal(423, (await Try(Address(), emergency)).Status); // (nor by its sign-in)
    }

    [DbFact]
    public async Task GuessesAtAnEmergencyAccountFromOutsideAreToldHoweverManyTriesTheirNetworkHasMade()
    {
        var (emergency, ip) = (Name("glass"), Address());
        var (glass, officer) = (await web.Person(emergency), await web.Person(Name("officer"), levels: BuiltinLevels.SecurityAdmin));
        await web.Db.Exec("update iam.users set emergency = true where id = @glass", new { glass });
        Task<int> Told() => web.Db.Scalar<int>("select count(*)::int from core.notifications where user_id = @officer and kind = @kind and title like '%' || @emergency || '%'",
            new { officer, kind = SecurityAlert.Kind, emergency });
        await web.One.Get<SettingsService>().Update<SecuritySettings>(s => s.IpAllowList = ["10.20.0.0/16"], null);
        try
        {
            await Tried("", ip, SignInLock.Listed + 10); // the log lists no more of them
            var other = await Try(ip, Name("nobody"));
            Assert.Equal((403, "network_not_allowed"), (other.Status, other.Code));
            for (var i = 1; i <= 6; i++)
            {
                Assert.Equal(other, await Try(ip, emergency));
                Assert.Equal(i < 5 ? 0 : 1, await Told());
            }
            Assert.Equal(0, await Audited("auth.login_failed", ip));
            Assert.Equal(200, await SignIn(ip, emergency)); // and they have locked nothing
        }
        finally { await web.One.Get<SettingsService>().Update<SecuritySettings>(s => s.IpAllowList = [], null); }
        await WebApp.Soon(async () => (await Try(Address(), Name("nobody"), at: web.Two)).Status == 401, "the other process knows that the list is empty again");
    }

    [DbFact]
    public async Task OfAnAddressTheLogListsOnlyTheFirstTries()
    {
        var ip = Address();
        Assert.Equal(401, (await Try(ip, Name("a"))).Status);
        Assert.Equal((1, 0), (await Audited("auth.login_failed", ip), await Audited("auth.login_flood", ip)));
        await web.Db.Exec("update iam.sign_in_failures set failures = @n where username = '' and network = @ip::cidr", new { n = SignInLock.Listed - 2, ip });
        for (var i = 0; i < 4; i++) Assert.Equal(401, (await Try(ip, Name("b"))).Status);
        Assert.Equal((2, 1), (await Audited("auth.login_failed", ip), await Audited("auth.login_flood", ip)));
        // the next count starts anew, and what no longer counts is thrown away
        await web.Db.Exec("update iam.sign_in_failures set counts_until = now() - interval '1 second' where network = @ip::cidr", new { ip });
        Assert.Equal(401, (await Try(ip, Name("c"))).Status);
        Assert.Equal(3, await Audited("auth.login_failed", ip));
        var locked = Name("locked");
        await web.Db.Exec("insert into iam.sign_in_failures (username, network, counts_until, locked_until) values (@locked, @ip::cidr, now() - interval '1 minute', now() + interval '1 minute')", new { locked, ip });
        await SignInLock.Prune(web.Db, default);
        var left = (await web.Db.Query<string>("select username from iam.sign_in_failures where network = @ip::cidr", new { ip })).ToList();
        Assert.Equal(3, left.Count); // this network's own count, the last name tried and the one still locked
        Assert.Contains(locked, left);
    }

    [DbFact]
    public async Task WhoIsNotSignedInSendsLittleAndNothingOfAnEndlessNameIsKept()
    {
        var (ip, name) = (Address(), new string('x', 300));
        Assert.Equal((400, "name_too_long"), ((await Try(ip, name)) is var (status, code, _) ? (status, code) : default));
        Assert.Equal(0, await Audited("auth.login_failed", ip));
        Assert.Equal(0, await web.Db.Scalar<int>("select count(*)::int from iam.sign_in_failures where network = @ip::cidr", new { ip }));

        // (the test server takes bodies of any size: the limit is the endpoint's, applied by Kestrel)
        var limits = web.One.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .ToLookup(e => "/" + e.RoutePattern.RawText!.Trim('/'), e => e.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);
        foreach (var path in new[] { "/api/auth/login", "/api/auth/demo/signin", "/api/setup/first-admin" })
            Assert.Equal(64 * 1024, Assert.Single(limits[path]));
    }

    [DbFact]
    public async Task ADatabaseThatTakesNoWritesStillShowsPeopleWhatTheyHave()
    {
        var (jar, name, careful) = (new CookieContainer(), Name("admin"), Name("careful"));
        await web.Person(name, admin: true);
        var two = await web.Person(careful);
        await web.Db.Exec("update iam.users set mfa_enabled = true, mfa_secret = @secret where id = @two",
            new { two, secret = web.One.Get<SecretProtector>().Protect(Totp.NewSecret()) });
        var c = await web.One.Login(name, jar);
        var elsewhere = web.Two.Client(jar);
        async Task Switch(string sql)
        {
            await using var own = await web.Db.OpenAsync();
            await using (var cmd = new NpgsqlCommand($"alter database \"{own.Database}\" {sql}", own)) await cmd.ExecuteNonQueryAsync();
            // connections keep the mode they began with
            foreach (var db in new[] { web.One.Get<Db>(), web.Two.Get<Db>() }) db.Source.Clear();
        }
        await Switch("set default_transaction_read_only = on");
        try
        {
            // (a process that has never seen the session writes when it was last seen: that is given up, not the request)
            Assert.Equal(200, await elsewhere.Status(HttpMethod.Get, "/api/auth/me"));
            Assert.Equal(200, await c.Status(HttpMethod.Get, "/api/admin/users"));
            foreach (var (status, body) in new[]
                     {
                         await c.Send(HttpMethod.Post, "/api/workspaces", new { key = Name("ws"), name = "فضا" }),
                         await web.One.Client().Send(HttpMethod.Post, "/api/auth/login", new { username = name, password = WebApp.Password }),
                     })
            {
                Assert.Equal((503, "db_readonly"), (status, body.Str("code")));
                Assert.Equal(DbErrors.ReadOnly, body.Str("title"));
            }
            // nothing is counted now, so a right password is not told from a wrong one (by asking for the code)
            foreach (var password in new[] { WebApp.Password, "not-the-password" })
                Assert.Equal((503, "db_readonly"), ((await Try(Address(), careful, password)) is var (status, code, _) ? (status, code) : default));
        }
        finally { await Switch("reset default_transaction_read_only"); }
        Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/workspaces", new { key = Name("ws"), name = "فضا" }));
    }
}
