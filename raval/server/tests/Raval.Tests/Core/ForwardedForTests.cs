using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Raval.App;

namespace Raval.Tests.Core;

/// <summary>
/// Which address the server takes as the client's (sign-in limit, IP allow list, sessions, audit) behind the reverse
/// proxies and load balancers of server.trustedProxies: X-Forwarded-For is read from the right while the hop it came
/// from is one of them, so the client is the first address that is not a trusted proxy, and whatever a client wrote
/// into the header itself is never believed.
/// </summary>
public class ForwardedForTests
{
    /// <summary>The address a request from <paramref name="peer"/> with <paramref name="forwardedFor"/> is seen from.</summary>
    private static async Task<string> ClientSeen(string[] trusted, string peer, string? forwardedFor)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseTestServer();
        await using var app = b.Build();
        app.UseForwardedHeaders(ServerHost.TrustedProxies(trusted)!);
        app.MapGet("/ip", (HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "none");
        await app.StartAsync();
        var ip = IPAddress.Parse(peer);
        using var c = new HttpClient(app.GetTestServer().CreateHandler(ctx => ctx.Connection.RemoteIpAddress = ip)) { BaseAddress = new Uri("http://localhost") };
        if (forwardedFor is not null) c.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        var seen = await c.GetStringAsync("/ip");
        await app.StopAsync();
        return seen;
    }

    private static readonly string[] LoadBalancerAndProxy = ["10.99.0.1", "10.98.0.5"];

    [Fact]
    public async Task BehindALoadBalancerAndAReverseProxyBothListedTheClientIsTheAddressBeforeThem()
    {
        // client 10.60.0.7 -> load balancer 10.98.0.5 (appends the client) -> reverse proxy 10.99.0.1 (appends the LB) -> Raval
        Assert.Equal("10.60.0.7", await ClientSeen(LoadBalancerAndProxy, "10.99.0.1", "10.60.0.7, 10.98.0.5"));
        // a range of load balancers works the same
        Assert.Equal("10.60.0.8", await ClientSeen(["10.99.0.1", "10.98.0.0/24"], "10.99.0.1", "10.60.0.8, 10.98.0.17"));
    }

    [Fact]
    public async Task WhatAClientWroteIntoTheHeaderItselfIsNeverBelieved()
    {
        // the client sent "X-Forwarded-For: 1.2.3.4, 127.0.0.1"; the proxies appended the client and the load balancer
        Assert.Equal("10.60.0.7", await ClientSeen(LoadBalancerAndProxy, "10.99.0.1", "1.2.3.4, 127.0.0.1, 10.60.0.7, 10.98.0.5"));
        Assert.Equal("10.60.0.9", await ClientSeen(["10.99.0.1"], "10.99.0.1", "127.0.0.1, 10.60.0.9"));
        // a hop that is not listed ends the walk: the address it reports is not taken on trust
        Assert.Equal("10.98.0.5", await ClientSeen(["10.99.0.1"], "10.99.0.1", "10.60.0.7, 10.98.0.5"));
        // a request that does not come from a listed proxy: the header is ignored
        Assert.Equal("10.41.0.1", await ClientSeen(LoadBalancerAndProxy, "10.41.0.1", "1.2.3.4"));
        Assert.Equal("10.41.0.1", await ClientSeen(LoadBalancerAndProxy, "10.41.0.1", "10.60.0.7, 10.98.0.5"));
    }

    [Fact]
    public async Task ADualStackListenerSeesTheProxyAsAnIPv4MappedAddress()
    {
        Assert.Equal("10.60.0.7", await ClientSeen(LoadBalancerAndProxy, "::ffff:10.99.0.1", "10.60.0.7, 10.98.0.5"));
        Assert.Equal("10.60.0.8", await ClientSeen(["10.98.0.0/16"], "::ffff:10.98.3.4", "10.60.0.8"));
    }

    [Fact]
    public void ASignInBudgetIsPerIPv4AddressAndPerIPv6Subnet()
    {
        static string Key(string ip) => ServerHost.ClientKey(IPAddress.Parse(ip));
        Assert.Equal("10.60.0.7", Key("10.60.0.7"));
        // a dual-stack listener reports IPv4 clients mapped: the same budget as the plain address
        Assert.Equal(Key("10.60.0.7"), Key("::ffff:10.60.0.7"));
        Assert.NotEqual(Key("10.60.0.7"), Key("10.60.0.8"));
        // one machine's addresses in its /64 share one budget; another /64 has its own
        Assert.Equal(Key("2001:db8:1:2::1"), Key("2001:db8:1:2:a1b2:c3d4:e5f6:1"));
        Assert.Equal("2001:db8:1:2::/64", Key("2001:db8:1:2::1"));
        Assert.NotEqual(Key("2001:db8:1:2::1"), Key("2001:db8:1:3::1"));
        Assert.Equal(Key("fe80::1"), Key("fe80::abcd:1234"));
        Assert.Equal("?", ServerHost.ClientKey(null));
    }

    [Fact]
    public void AnEntryThatIsNoAddressIsRefusedAtStart()
    {
        Assert.Null(ServerHost.TrustedProxies([]));
        Assert.Null(ServerHost.TrustedProxies([" ", ""]));
        Assert.Throws<InvalidOperationException>(() => ServerHost.TrustedProxies(["proxy.bank.local"]));
    }
}
