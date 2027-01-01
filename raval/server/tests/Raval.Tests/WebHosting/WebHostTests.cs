using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.App.Web;
using Raval.Core.Security;

namespace Raval.Tests.WebHosting;

/// <summary>How the server is built for the web edition: which of its loops run, and whom a request is from.</summary>
public class WebHostTests
{
    /// <summary>The server's own hosted services, as they are registered once every module had its turn (nothing is started,
    /// no database is opened).</summary>
    private static async Task<List<Type>> Loops(RavalOptions o)
    {
        List<Type>? found = null;
        await using var app = ServerHost.Build([], o,
            s => found = [.. s.Select(WebHost.HostedType).OfType<Type>().Where(t => t.Assembly == typeof(ServerHost).Assembly)],
            b => b.WebHost.UseTestServer());
        try { Directory.Delete(o.DataDir, true); } catch (IOException) { }
        return found!;
    }

    [Fact]
    public async Task EveryLoopOfAServerEitherRunsInTheWebEditionOrHasWhatDoesItsWorkThere()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-web-test-" + Guid.NewGuid().ToString("N")[..12]);
        var own = await Loops(new RavalOptions
        {
            DataDir = dir, ConfigFile = Path.Combine(dir, "raval.json"), Server = { HttpPort = 0, HttpsPort = 0 }, Ai = { Runtime = "off" },
            Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
        });
        // a new loop is put into one of the two lists (WebHost.On, WebHost.Off) by whoever writes it: a process that is
        // paused between requests stops it in the middle of its turn
        Assert.Empty(own.Where(t => !WebHost.On.ContainsKey(t) && !WebHost.Off.ContainsKey(t)).Select(t => t.FullName));
        Assert.Empty(WebHost.On.Keys.Intersect(WebHost.Off.Keys));
        Assert.Empty(WebHost.On.Keys.Concat(WebHost.Off.Keys).Except(own).Select(t => t.FullName));

        var web = await Loops(Container.Configured(WebApp.Variables("Host=db.test;Username=raval;Password=raval;Database=raval")));
        Assert.Equal(WebHost.On.Keys.Select(t => t.Name).Order(), web.Select(t => t.Name).Order());
    }

    private static async Task<HttpContext> Of(IPAddress? from, params (string Name, string Value)[] headers)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = from;
        foreach (var (name, value) in headers) ctx.Request.Headers[name] = value;
        await WebHost.Client(ctx, _ => Task.CompletedTask);
        return ctx;
    }

    [Fact]
    public async Task TheClientIsWhomTheHostsProxyNames()
    {
        var proxy = IPAddress.Parse("10.0.0.9");
        async Task<string?> Ip(IPAddress? from, params (string, string)[] headers) => (await Of(from, headers)).Connection.RemoteIpAddress?.ToString();
        Assert.Equal("5.160.1.2", await Ip(proxy, ("X-Vercel-Forwarded-For", "5.160.1.2"), ("X-Real-IP", "9.9.9.9"), ("X-Forwarded-For", "8.8.8.8")));
        Assert.Equal("9.9.9.9", await Ip(proxy, ("X-Real-IP", "9.9.9.9"), ("X-Forwarded-For", "8.8.8.8")));
        Assert.Equal("8.8.8.8", await Ip(proxy, ("X-Forwarded-For", "8.8.8.8, 10.0.0.1")));
        Assert.Equal("2a01:5ec0::1", await Ip(proxy, ("X-Forwarded-For", "2a01:5ec0::1")));
        Assert.Equal("10.0.0.9", await Ip(proxy));
        Assert.Equal("10.0.0.9", await Ip(proxy, ("X-Forwarded-For", "nonsense")));
        // nothing makes a request one of the server's own console, which is let past the network policy and the first-run code
        foreach (var from in new[] { null, IPAddress.Loopback, IPAddress.IPv6Loopback })
            Assert.Equal(IPAddress.Any.ToString(), await Ip(from));
        Assert.Equal(IPAddress.Any.ToString(), await Ip(proxy, ("X-Vercel-Forwarded-For", "127.0.0.1")));
    }

    [Fact]
    public async Task TheSchemeIsTheBrowsers()
    {
        Assert.Equal("https", (await Of(null, ("X-Forwarded-Proto", "https"))).Request.Scheme);
        Assert.NotEqual("https", (await Of(null, ("X-Forwarded-Proto", "http"))).Request.Scheme);
        Assert.NotEqual("https", (await Of(null)).Request.Scheme);
    }
}
