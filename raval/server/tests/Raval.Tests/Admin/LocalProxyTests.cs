using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Raval.App;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The server's log kept in memory, in place of its files and console.</summary>
public sealed class CapturedLog : ILoggerProvider
{
    public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Lines { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
    public void Dispose() { }

    /// <summary>The warnings (and worse) that say <paramref name="text"/>.</summary>
    public List<string> Warnings(string text) =>
        [.. Lines.Where(l => l.Level >= LogLevel.Warning && l.Message.Contains(text, StringComparison.Ordinal)).Select(l => l.Message)];

    /// <summary>Makes this the server's only log.</summary>
    public void Into(IServiceCollection services)
    {
        services.RemoveAll<ILoggerFactory>();
        services.AddSingleton<ILoggerFactory>(new LoggerFactory([this]));
    }

    private sealed class Logger(CapturedLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue((category, logLevel, formatter(state, exception)));
    }
}

/// <summary>The server behind a reverse proxy on the same machine, named as the install guide says (server.trustedProxies
/// 127.0.0.1 and ::1), with its log kept.</summary>
public sealed class LocalProxyApp : AdminApp
{
    public CapturedLog Log { get; } = new();
    protected override void Configure(RavalOptions options) => options.Server.TrustedProxies = ["127.0.0.1", "::1"];
    protected override void ConfigureServices(IServiceCollection services) => Log.Into(services);
}

/// <summary>A server that listens on this machine's loopback only and names no proxy on it, with its log kept: whoever
/// reaches it does so from the server itself.</summary>
public sealed class LoopbackOnlyApp : AdminApp
{
    public CapturedLog Log { get; } = new();
    protected override void Configure(RavalOptions options) => options.Server.ListenAnyIp = false;
    protected override void ConfigureServices(IServiceCollection services) => Log.Into(services);
}

/// <summary>A request over loopback, the console's or a proxy's, as the network policy reads it.</summary>
internal static class LoopbackKit
{
    public const string Password = "Test-Pass-12345";

    /// <summary>A client whose requests reach the server from <paramref name="peer"/> (none: the in-process host), with the
    /// X-Forwarded-For a proxy would add and the session cookie.</summary>
    public static HttpClient From(AdminApp app, string? peer, string? forwardedFor = null, string? session = null)
    {
        var ip = peer is null ? null : IPAddress.Parse(peer);
        var c = new HttpClient(app.App.GetTestServer().CreateHandler(ctx => ctx.Connection.RemoteIpAddress = ip)) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        if (forwardedFor is not null) c.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        if (session is not null) c.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={session}");
        return c;
    }

    /// <summary>A password sign-in: the status, the error code and the session it opened.</summary>
    public static async Task<(int Status, string Code, string? Session)> SignIn(HttpClient c, string username)
    {
        using var r = await c.PostAsJsonAsync("/api/auth/login", new { username, password = Password });
        var prefix = AppInfo.SessionCookie + "=";
        var session = r.Headers.TryGetValues("Set-Cookie", out var set)
            ? set.Select(s => s.Split(';')[0]).Where(s => s.StartsWith(prefix, StringComparison.Ordinal)).Select(s => s[prefix.Length..]).FirstOrDefault()
            : null;
        var text = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, r.IsSuccessStatusCode || text.Length == 0 ? "" : JsonNode.Parse(text).Str("code"), session);
    }

    /// <summary>A password sign-in's status and error code.</summary>
    public static async Task<(int Status, string Code)> Answer(HttpClient c, string username)
    {
        var (status, code, _) = await SignIn(c, username);
        return (status, code);
    }

    public static async Task<(int Status, string Code)> Workspaces(HttpClient c)
    {
        var (status, body) = await c.Send(HttpMethod.Get, "/api/workspaces");
        return (status, status == 200 ? "" : body.Str("code"));
    }

    /// <summary>The health page's check of how clients reach the server (null: nothing to say).</summary>
    public static async Task<JsonNode?> ClientsCheck(HttpClient admin) =>
        (await admin.GetJson("/api/admin/health"))["checks"]!.AsArray().FirstOrDefault(c => c!.Str("key") == "clients");
}

/// <summary>
/// A reverse proxy on the server itself is not the console. While server.trustedProxies names one (a loopback address),
/// a request over loopback is the proxy's even without X-Forwarded-For (nginx's proxy_pass without proxy_set_header, a TLS
/// or port forwarder): the network policy checks the loopback address, so a proxy that leaves the header out shuts people
/// out instead of letting everyone in, and the log, the health page and a refused save say what to put right.
/// </summary>
public class LocalProxyTests(LocalProxyApp app) : IClassFixture<LocalProxyApp>
{
    [DbFact]
    public async Task ARequestOverLoopbackIsTheProxysWhileOneIsNamedHere()
    {
        await app.User("lp_teller");
        await app.User("lp_admin", admin: true);
        await SignInKit.Security(app, s => s.IpAllowList = ["10.60.0.0/16"]);
        try
        {
            // through the proxy with the client's address: that address is what is checked
            using (var outside = LoopbackKit.From(app, "127.0.0.1", "198.51.100.7"))
                Assert.Equal((403, "network_not_allowed"), await LoopbackKit.Answer(outside, "lp_teller"));
            using var office = LoopbackKit.From(app, "127.0.0.1", "10.60.1.2");
            var (status, _, session) = await LoopbackKit.SignIn(office, "lp_teller");
            Assert.Equal(200, status);

            // the proxy without the header: its own address, which the list leaves out — not the console's exemption
            foreach (var peer in new[] { "127.0.0.1", "::1", "::ffff:127.0.0.1" })
            {
                using var bare = LoopbackKit.From(app, peer);
                Assert.Equal((403, "network_not_allowed"), await LoopbackKit.Answer(bare, "lp_teller"));
            }
            using (var bare = LoopbackKit.From(app, "127.0.0.1", session: session))
                Assert.Equal((403, "network_not_allowed"), await LoopbackKit.Workspaces(bare));
            using (var carried = LoopbackKit.From(app, "127.0.0.1", "10.60.1.2", session))
                Assert.Equal((200, ""), await LoopbackKit.Workspaces(carried));
            // a request the proxy forwarded for someone at the server itself is not the console either
            using (var self = LoopbackKit.From(app, "127.0.0.1", "127.0.0.1"))
                Assert.Equal((403, "network_not_allowed"), await LoopbackKit.Answer(self, "lp_teller"));
            // the in-process host (no address at all) still is
            using (var host = LoopbackKit.From(app, null))
                Assert.Equal(200, (await LoopbackKit.SignIn(host, "lp_teller")).Status);

            // the log says it once an hour (not once a request: this class's other test may have said it first), and the
            // health page shows it to the administrators
            var warning = Assert.Single(app.Log.Warnings("without X-Forwarded-For"));
            Assert.Contains("server.trustedProxies", warning);
            using var admin = LoopbackKit.From(app, "127.0.0.1", "10.60.1.3");
            var (adminStatus, _, adminSession) = await LoopbackKit.SignIn(admin, "lp_admin");
            Assert.Equal(200, adminStatus);
            admin.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={adminSession}");
            var check = await LoopbackKit.ClientsCheck(admin);
            Assert.Equal("warning", check?.Str("status"));
            Assert.Contains("X-Forwarded-For", check?.Str("message"));
        }
        finally { await SignInKit.Security(app, s => s.IpAllowList = []); }
    }

    /// <summary>An allow list saved through the proxy that sends no client address would shut out its author (and
    /// everyone): refused, with what to put right.</summary>
    [DbFact]
    public async Task ASaveThroughTheProxyWithoutTheHeaderSaysWhatToPutRight()
    {
        await app.User("lp_saver", admin: true);
        using var bare = LoopbackKit.From(app, "127.0.0.1");
        var (status, _, session) = await LoopbackKit.SignIn(bare, "lp_saver");
        Assert.Equal(200, status);
        bare.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={session}");
        var current = await bare.GetJson("/api/admin/settings/security");
        current["ipAllowList"] = new JsonArray("10.60.0.0/16");
        var (saved, body) = await bare.Send(HttpMethod.Put, "/api/admin/settings/security", current);
        Assert.Equal(422, saved);
        var error = string.Join(" | ", body?["errors"]?["ipAllowList"]?.AsArray().Select(e => e!.GetValue<string>()) ?? []);
        Assert.Contains("127.0.0.1", error);
        Assert.Contains("X-Forwarded-For", error);
    }
}

/// <summary>
/// What cannot be told from the console is warned of: a server that listens on loopback only and names no proxy on it
/// (at start), and more people working "from the console" in a day than sit at a server — both what a reverse proxy here,
/// unnamed and sending no client address, looks like. Their requests still count as the console's.
/// </summary>
public class LoopbackOnlyTests(LoopbackOnlyApp app) : IClassFixture<LoopbackOnlyApp>
{
    [DbFact]
    public async Task ALoopbackOnlyServerAndACrowdedConsoleAreWarnedOf()
    {
        var started = Assert.Single(app.Log.Warnings("listens on this server's loopback only"));
        Assert.Contains("server.trustedProxies", started);

        await SignInKit.Security(app, s => s.IpAllowList = ["10.60.0.0/16"]);
        try
        {
            async Task Work(string username)
            {
                await app.User(username, admin: username == "lo_p1");
                using var console = LoopbackKit.From(app, "127.0.0.1");
                var (status, _, session) = await LoopbackKit.SignIn(console, username);
                Assert.Equal(200, status); // the console, as far as anyone can tell
                using var working = LoopbackKit.From(app, "127.0.0.1", session: session);
                Assert.Equal((200, ""), await LoopbackKit.Workspaces(working));
                Assert.Equal((200, ""), await LoopbackKit.Workspaces(working));
            }
            for (var i = 1; i <= 4; i++) await Work($"lo_p{i}");
            Assert.Empty(app.Log.Warnings("people have worked from this server's console"));
            // the in-process host is nobody at the console
            await app.User("lo_host");
            using (var host = LoopbackKit.From(app, null))
            {
                var (status, _, session) = await LoopbackKit.SignIn(host, "lo_host");
                Assert.Equal(200, status);
                using var working = LoopbackKit.From(app, null, session: session);
                Assert.Equal((200, ""), await LoopbackKit.Workspaces(working));
            }
            Assert.Empty(app.Log.Warnings("people have worked from this server's console"));
            await Work("lo_p5");
            await Work("lo_p6");
            var crowded = Assert.Single(app.Log.Warnings("people have worked from this server's console"));
            Assert.Contains("server.trustedProxies", crowded);

            using var admin = LoopbackKit.From(app, "127.0.0.1");
            var (_, _, adminSession) = await LoopbackKit.SignIn(admin, "lo_p1");
            admin.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={adminSession}");
            var check = await LoopbackKit.ClientsCheck(admin);
            Assert.Equal("warning", check?.Str("status"));
            Assert.Contains("server.trustedProxies", check?.Str("message"));
        }
        finally { await SignInKit.Security(app, s => s.IpAllowList = []); }
    }
}
