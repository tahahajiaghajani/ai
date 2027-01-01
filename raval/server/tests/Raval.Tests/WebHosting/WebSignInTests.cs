using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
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
    private async Task<(int Status, string? Code, string? Title)> Try(string ip, string username, string password = "not-the-password", Container? at = null, CancellationToken left = default)
    {
        var c = (at ?? web.One).Client();
        c.DefaultRequestHeaders.Add("X-Vercel-Forwarded-For", ip);
        using var r = await c.PostAsJsonAsync("/api/auth/login", new { username, password }, left);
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
    public async Task NorThanAllNetworksHaveTogether()
    {
        var (person, networks) = (Name("person"), Enumerable.Range(0, 8).Select(_ => Address()).ToArray());
        await web.Person(person);
        await Tried(person, "0.0.0.0/0", 97);
        var tries = await Task.WhenAll(networks.SelectMany(ip => new[] { Try(ip, person), Try(ip, person, at: web.Two) }));
        Assert.Equal((3, 13), (tries.Count(t => t.Status == 401), tries.Count(t => t.Status == 423)));
        Assert.Equal(100, await Failures(person, "0.0.0.0/0"));
        // (one of them was the last; who came after it has made no try)
        Assert.Equal((3, 1), ((await Task.WhenAll(networks.Select(ip => Failures(person, ip)))).Sum(), (await Task.WhenAll(networks.Select(ip => Audited("auth.locked", ip)))).Sum()));
    }

    [DbFact]
    public async Task AGuessIsListedThoughItsSenderHasLeft()
    {
        var (person, ip) = (Name("person"), Address());
        await web.Person(person);
        // someone else is writing to the count of this network's tries: the guess has been looked at and waits to be listed
        await using var other = await web.Db.OpenAsync();
        await using var tx = await other.BeginTransactionAsync();
        await other.ExecuteAsync("insert into iam.sign_in_failures (username, network, failures, counts_until) values ('', @ip::cidr, 0, now() + interval '5 minutes')", new { ip }, tx);
        using var left = new CancellationTokenSource();
        var asked = Try(ip, person, left: left.Token);
        await WebApp.Soon(() => web.Db.Scalar<bool>("""
            select exists (select 1 from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock' and query like '%sign_in_failures%')
            """), "the guess waits to be listed");
        await left.CancelAsync();
        await tx.CommitAsync();
        try { await asked; }
        catch (OperationCanceledException) { } // (the test server tells the sender once it is done with the request)
        Assert.Equal((1, 1, 1), (await Audited("auth.login_failed", ip), await Failures(person, ip), await Failures(person, "0.0.0.0/0")));
    }

    /// <summary>Whoever hangs up after each guess sees by the next one's answer that a right one was among them; so does the audit
    /// log, which says who signed in.</summary>
    [DbFact]
    public async Task TheSignInOfSomeoneWhoHasLeftIsFinished()
    {
        var (person, ip) = (Name("person"), Address());
        var id = await web.Person(person);
        await Tried(person, ip, 4);
        // someone else is writing to the account: the password was right, and there is no session yet
        await using var other = await web.Db.OpenAsync();
        await using var tx = await other.BeginTransactionAsync();
        await other.ExecuteAsync("select 1 from iam.users where id = @id for update", new { id }, tx);
        using var left = new CancellationTokenSource();
        var asked = Try(ip, person, WebApp.Password, left: left.Token);
        await WebApp.Soon(() => web.Db.Scalar<bool>("""
            select exists (select 1 from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock' and query like '%last_login_at%')
            """), "the sign-in waits for the account");
        await left.CancelAsync();
        await tx.RollbackAsync();
        try { await asked; }
        catch (OperationCanceledException) { } // (the test server tells the sender once it is done with the request)
        Assert.Null(await Failures(person, ip));
        Assert.Equal((1, 1), await web.Db.One<(int, int)>("""
            select (select count(*)::int from iam.sessions where user_id = @id), (select count(*)::int from core.audit_log where action = 'auth.login' and object_id = @id::text)
            """, new { id }));
    }

    [DbFact]
    public async Task ATryTheDatabaseIsTooBusyForIsGivenBack()
    {
        var (person, ip) = (Name("person"), Address());
        await web.Person(person);
        await web.Db.Exec("""
            create function iam.too_busy() returns trigger language plpgsql as $$ begin raise exception 'sorry, too many clients already' using errcode = '53300'; end $$
            """);
        // (it takes the network's try, and then not the one of all networks together)
        await web.Db.Exec("create trigger too_busy before insert on iam.sign_in_failures for each row when (new.network = '0.0.0.0/0') execute function iam.too_busy()");
        try
        {
            for (var i = 0; i < 6; i++) Assert.Equal(503, (await Try(ip, person, WebApp.Password)).Status);
        }
        finally { await web.Db.Exec("drop function iam.too_busy cascade"); }
        Assert.Equal(0, await Failures(person, ip));
        Assert.Equal(200, await SignIn(ip, person));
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
        // the last try of all networks together is given back too: it has locked the name for nobody
        var last = Name("last");
        await web.Person(last);
        await Tried(last, "0.0.0.0/0", 99);
        Assert.Equal(200, await SignIn(ip, last));
        Assert.Equal(99, await Failures(last, "0.0.0.0/0"));
        Assert.Equal(401, (await Try(Address(), last)).Status);
        Assert.Equal(423, await SignIn(ip, last));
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
    public async Task ALockForAllEndsAlikeForEveryName()
    {
        var (person, emergency, ip) = (Name("person"), Name("glass"), Address());
        await web.Person(person);
        var glass = await web.Person(emergency);
        await web.Db.Exec("update iam.users set emergency = true where id = @glass", new { glass });
        var names = new[] { person, Name("nobody"), emergency };
        await web.Db.Exec("""
            insert into iam.sign_in_failures (username, network, failures, counts_until, locked_until)
            select name, '0.0.0.0/0', 100, now() + interval '1 minute', now() + interval '5 minutes' from unnest(@names) name
            """, new { names });
        // one network guesses at each of them meanwhile: only the emergency account's guesses are looked at
        async Task<List<int>> Guess(string name)
        {
            var got = new List<int>();
            for (var i = 0; i < 5; i++) got.Add((await Try(ip, name)).Status);
            return got;
        }
        Assert.All(await Task.WhenAll(names.Select(Guess)), got => Assert.Equal([423, 423, 423, 423, 423], got));
        Assert.Equal(5, await Failures(emergency, ip));
        // the lock has run out: what was counted under it is over as well, or its answer would tell which name is the emergency account
        await web.Db.Exec("""
            update iam.sign_in_failures set counts_until = counts_until - interval '6 minutes', locked_until = locked_until - interval '6 minutes' where username = any(@names)
            """, new { names });
        Assert.Equal([401, 401, 401], (await Task.WhenAll(names.Select(n => Try(ip, n)))).Select(t => t.Status));
    }

    [DbFact]
    public async Task AnAccountLockedByWrongCodesIsAnsweredLikeANameLockedForAll()
    {
        var (person, other) = (Name("person"), Name("nobody"));
        var id = await web.Person(person);
        await web.Db.Exec("update iam.users set locked_until = now() + interval '5 minutes' where id = @id", new { id });
        await web.Db.Exec("""
            insert into iam.sign_in_failures (username, network, failures, counts_until, locked_until) values (@other, '0.0.0.0/0', 100, now() + interval '1 minute', now() + interval '5 minutes')
            """, new { other });
        foreach (var name in new[] { person, other })
        {
            var clock = Stopwatch.StartNew();
            var answer = await Try(Address(), name);
            Assert.Equal((423, "locked", SignInLock.Closed().Message), (answer.Status, answer.Code, answer.Title));
            // (300 ms at least, as the clocks count them: the time of the answer tells nobody which of the two exists)
            Assert.True(clock.ElapsedMilliseconds >= 250, $"{(name == person ? "the account" : "the name")}: answered after {clock.ElapsedMilliseconds} ms");
        }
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
