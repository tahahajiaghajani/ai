using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Security;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>The whole server behind a reverse proxy (10.99.0.1) with a load balancer in front of it (10.98.0.5), both
/// configured as trusted proxies, and 30 sign-ins per address and minute.</summary>
public sealed class ProxiedApp : IAsyncLifetime
{
    public const string Password = "Test-Pass-12345";
    public TestDb Database { get; } = new();
    public WebApplication App { get; private set; } = null!;
    public RavalOptions Options { get; private set; } = null!;
    public IServiceProvider Services => App.Services;
    public List<string> Users { get; } = [];

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-proxy-" + Database.Name);
        Directory.CreateDirectory(dataDir);
        Options = new RavalOptions
        {
            DataDir = dataDir,
            ConfigFile = Path.Combine(dataDir, "raval.json"),
            Db = { Host = cs.Host!, Port = cs.Port, Database = cs.Database!, Username = cs.Username!, Password = cs.Password },
            Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
            Server = { HttpPort = 0, HttpsPort = 0, TrustedProxies = ["10.99.0.1", "10.98.0.5"], LoginsPerAddressPerMinute = 30 },
            Ai = { Runtime = "off" },
        };
        App = ServerHost.Build([], Options, s =>
        {
            s.RemoveAll<IAiGateway>();
            s.AddSingleton<IAiGateway>(new FakeAiGateway());
        }, b => b.WebHost.UseTestServer());
        await App.StartAsync();
        // a branch's staff: one hash for all of them keeps the setup fast
        var hash = PasswordHasher.Hash(Password);
        await using var c = await Database.Db.OpenAsync();
        for (var i = 0; i < 70; i++)
        {
            var name = $"branch{i:D2}";
            await c.ExecuteAsync("insert into iam.users (id, username, display_name, password_hash, status) values (@id, @name, @name, @hash, 'active')",
                new { id = Guid.CreateVersion7(), name, hash });
            Users.Add(name);
        }
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
    }

    public async Task DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        await Database.DisposeAsync();
        try { Directory.Delete(Options.DataDir, true); } catch { }
    }

    /// <summary>A client whose TCP peer is <paramref name="peer"/> (a person's machine, a NAT router or the reverse proxy).</summary>
    public HttpClient From(string peer, string? forwardedFor = null)
    {
        var ip = IPAddress.Parse(peer);
        var c = new HttpClient(App.GetTestServer().CreateHandler(ctx => ctx.Connection.RemoteIpAddress = ip)) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        if (forwardedFor is not null) c.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        return c;
    }
}

/// <summary>
/// Checking a password costs about 130 ms of CPU (PBKDF2-SHA512, 210 000 iterations), on purpose. A hundred people
/// signing in at the same second from their own machines must not stall everyone else's requests behind their hashes.
/// Timed, so alone (<see cref="Timed"/>).
/// </summary>
[Collection(Timed.Name)]
public class SignInStormTests(ProxiedApp app, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<ProxiedApp>
{
    [DbFact]
    public async Task OtherRequestsAreAnsweredWhileManyPeopleSignInAtOnce()
    {
        using var probe = app.From("10.43.0.1");
        Assert.Equal(HttpStatusCode.OK, (await probe.GetAsync("/api/health")).StatusCode);
        var storm = Enumerable.Range(0, 100).Select(i =>
        {
            var c = app.From($"10.44.{i / 200}.{i % 200 + 1}");
            return c.PostAsJsonAsync("/api/auth/login", new { username = app.Users[i % 60], password = ProxiedApp.Password });
        }).ToList();
        var all = Task.WhenAll(storm);
        var slowest = TimeSpan.Zero;
        var probes = 0;
        while (!all.IsCompleted)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(HttpStatusCode.OK, (await probe.GetAsync("/api/health")).StatusCode);
            if (watch.Elapsed > slowest) slowest = watch.Elapsed;
            probes++;
            await Task.Delay(50);
        }
        Assert.All(await all, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        output.WriteLine($"{probes} probes during the storm, slowest {slowest.TotalMilliseconds:0} ms");
        Assert.True(probes >= 3, $"only {probes} probes");
        // requests stalled behind the hashes would wait seconds (a hundred of them, 130 ms each, over the machine's cores);
        // alone on a shared CI machine a probe is answered in a few milliseconds, the slowest of them now and then in 200
        Assert.True(slowest < TimeSpan.FromMilliseconds(500), $"/api/health took up to {slowest.TotalMilliseconds:0} ms during the storm");
    }

    [Fact]
    public async Task PasswordChecksRunAFewAtATimeOffTheRequestThreads()
    {
        var stored = PasswordHasher.Hash("Test-Pass-12345");
        var checks = Enumerable.Range(0, 3 * Environment.ProcessorCount).Select(i => PasswordHasher.VerifyAsync(i % 2 == 0 ? "Test-Pass-12345" : "wrong", stored)).ToList();
        var results = await Task.WhenAll(checks);
        Assert.Equal(checks.Count / 2 + checks.Count % 2, results.Count(r => r));
        Assert.InRange(PasswordHasher.MostAtOnce, 1, Math.Max(1, Environment.ProcessorCount / 2));
    }
}

/// <summary>
/// The sign-in limit is per client address. A bank's branch behind one NAT address, or every branch behind one reverse
/// proxy, signs in at 8 o'clock through it: the limit must leave room for that, a configured proxy's X-Forwarded-For
/// names the real client, and a refusal says in Persian how long to wait.
/// </summary>
public class SignInLimitTests(ProxiedApp app) : IClassFixture<ProxiedApp>
{
    private static Task<HttpResponseMessage> SignIn(HttpClient c, string user, string password = ProxiedApp.Password) =>
        c.PostAsJsonAsync("/api/auth/login", new { username = user, password });

    [DbFact]
    public async Task ABranchBehindOneAddressSignsInAndTheRefusalIsPersianWithRetryAfter()
    {
        using var nat = app.From("10.40.0.1");
        var answers = await Task.WhenAll(app.Users.Take(30).Select(u => SignIn(nat, u)));
        Assert.All(answers, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        // over the address's budget: problem+json with a Persian title and Retry-After, as every other 429 of the API
        var refused = await SignIn(nat, app.Users[30]);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType?.MediaType);
        var seconds = refused.Headers.RetryAfter?.Delta?.TotalSeconds;
        Assert.True(seconds is > 0 and <= 60, $"Retry-After {refused.Headers.RetryAfter}");
        var body = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!;
        Assert.Equal(429, body["status"]!.GetValue<int>());
        Assert.Equal("too_many", body["code"]!.GetValue<string>());
        Assert.Contains("ورود", body["title"]!.GetValue<string>());
        Assert.Equal((int)seconds!.Value, body["extra"]!["retryAfter"]!.GetValue<int>());
    }

    [DbFact]
    public async Task AConfiguredProxysForwardedForNamesTheClientAndNobodyElseCanSetIt()
    {
        // every branch reaches Raval through the bank's reverse proxy: each client keeps its own budget
        var viaProxy = app.Users.Skip(31).Take(35).Select((u, i) =>
        {
            var c = app.From("10.99.0.1", $"10.60.{i}.7");
            return SignIn(c, u);
        });
        Assert.All(await Task.WhenAll(viaProxy), r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        // from any other address the header is ignored: rotating it does not get around the limit
        using var spoofer = app.From("10.41.0.1");
        var statuses = await Task.WhenAll(Enumerable.Range(0, 31).Select(async i =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { username = "nobody" + i, password = "x" }) };
            req.Headers.Add("X-Forwarded-For", $"10.61.{i}.9");
            return (await spoofer.SendAsync(req)).StatusCode;
        }));
        Assert.Equal(30, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
    }

    [DbFact]
    public async Task BehindALoadBalancerAndAReverseProxyEveryPersonKeepsTheirOwnAddress()
    {
        // client -> load balancer 10.98.0.5 (appends the client) -> reverse proxy 10.99.0.1 (appends the LB) -> Raval:
        // more people than one address may sign in a minute, each with their own budget and their own address on record
        var people = app.Users.Take(31).ToList();
        var answers = await Task.WhenAll(people.Select((u, i) => SignIn(app.From("10.99.0.1", $"10.62.{i}.7, 10.98.0.5"), u)));
        Assert.All(answers, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var ips = (await app.Database.Db.Query<string>("""
            select s.ip from iam.sessions s join iam.users u on u.id = s.user_id where u.username = any(@people) and s.ip like '10.6%'
            """, new { people = people.ToArray() })).ToHashSet();
        Assert.Equal(Enumerable.Range(0, 31).Select(i => $"10.62.{i}.7").ToHashSet(), ips);
        // a client's own X-Forwarded-For entries in front of them change nothing: the budget stays the address's
        var spoofed = await Task.WhenAll(Enumerable.Range(0, 31).Select(async i =>
        {
            using var c = app.From("10.99.0.1", $"10.63.{i}.1, 10.62.200.9, 10.98.0.5");
            return (await SignIn(c, "nobody" + i, "x")).StatusCode;
        }));
        Assert.Equal(30, spoofed.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(1, spoofed.Count(s => s == HttpStatusCode.TooManyRequests));
    }

    [DbFact]
    public async Task OneIPv6MachineSprayingFromAddressesOfItsOwnSubnetHasOneBudget()
    {
        // one machine owns its /64: it can pick any number of addresses there (privacy addresses, or fe80:: ones on the
        // server's segment); each must not bring a fresh budget
        var statuses = await Task.WhenAll(Enumerable.Range(1, 31).Select(async i =>
        {
            using var c = app.From($"2001:db8:1:2::{i:x}");
            return (await SignIn(c, "spray" + i, "Winter-2026")).StatusCode;
        }));
        Assert.Equal(30, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
        // another /64 (another machine or network) has its own
        using var other = app.From("2001:db8:1:3::1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn(other, "spray0", "Winter-2026")).StatusCode);
    }

    [DbFact]
    public async Task TwoStepCodesHaveTheirOwnBudget()
    {
        using var nat = app.From("10.42.0.1");
        var me = app.Users[66];
        var r = await SignIn(nat, me);
        r.EnsureSuccessStatusCode();
        var cookie = string.Join("; ", r.Headers.GetValues("Set-Cookie").Select(s => s.Split(';')[0]));
        // a person typing two-step codes does not use up the sign-ins of the others behind the same address
        for (var i = 0; i < 30; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/mfa/verify") { Content = JsonContent.Create(new { code = "000000" }) };
            req.Headers.Add("Cookie", cookie);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await nat.SendAsync(req)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await SignIn(nat, app.Users[67])).StatusCode);
    }
}
