using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// Every administration endpoint refuses a signed-in person without administrative permissions: the route table is
/// enumerated (so new endpoints are covered automatically) and each route is called with placeholder parameters.
/// </summary>
public class EndpointPermissionTests(AdminApp app) : IClassFixture<AdminApp>
{
    /// <summary>Administration routes that are deliberately open to every signed-in person.</summary>
    private static readonly HashSet<string> Open =
    [
        "GET /api/admin/settings",           // lists only the sections the person may manage
        "GET /api/admin/api-tokens/scopes",  // the static scope catalogue
    ];

    private static string Fill(string pattern) =>
        System.Text.RegularExpressions.Regex.Replace(pattern, @"\{(\w+)(:[^}]*)?\}", m => (m.Groups[1].Value, m.Groups[2].Value) switch
        {
            (_, ":guid") => Guid.NewGuid().ToString(),
            (_, ":int") => "1405",
            ("key", _) => "security",
            ("lane", _) => "system",
            ("action", _) => "pause",
            ("day", _) => "2026-03-21",
            _ => "x",
        });

    [DbFact]
    public async Task EveryAdminEndpointRefusesPeopleWithoutPermission()
    {
        await app.User("ep_plain");
        var plain = await app.Login("ep_plain");
        var routes = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is { } t && t.TrimStart('/').StartsWith("api/admin", StringComparison.OrdinalIgnoreCase))
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"]).Select(m => (Method: m, Pattern: "/" + e.RoutePattern.RawText!.TrimStart('/'))))
            .Distinct().OrderBy(r => r.Pattern).ToList();
        Assert.True(routes.Count > 80, $"only {routes.Count} admin routes found");

        var failures = new List<string>();
        var rejectedBodies = new List<string>();
        foreach (var (method, pattern) in routes)
        {
            var key = $"{method} {pattern.TrimEnd('/')}";
            // required query parameters, so the request reaches the handler's permission check
            var query = pattern.EndsWith("/access/principal") ? $"?type=user&id={Guid.NewGuid()}" : "";
            using var req = new HttpRequestMessage(new HttpMethod(method), Fill(pattern) + query);
            if (method is "POST" or "PUT" or "PATCH") req.Content = JsonContent.Create(new { });
            using var r = await plain.SendAsync(req);
            var status = (int)r.StatusCode;
            if (Open.Contains(key)) { if (status != 200) failures.Add($"{key} → {status} (expected 200)"); continue; }
            // refused before anything is read or changed; 400 = the body was rejected before the handler ran
            if (status is not (403 or 400)) failures.Add($"{key} → {status}");
            if (status == 400) rejectedBodies.Add(key);
        }
        // a body rejected before the handler proves nothing about permissions: keep that list tiny and known
        Assert.True(rejectedBodies.All(k => k.StartsWith("PUT /api/admin/settings/") || k.Contains("/holidays")), "400 instead of 403:\n" + string.Join("\n", rejectedBodies));
        Assert.True(failures.Count == 0, "endpoints without a permission check:\n" + string.Join("\n", failures));
    }
}
