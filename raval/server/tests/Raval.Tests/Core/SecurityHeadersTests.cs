using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Raval.Core.Http;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>Every answer carries the security headers: the problem+json of a failed request as well as a page.</summary>
public class SecurityHeadersTests(TestApp app) : IClassFixture<TestApp>
{
    private static readonly string[] Names = ["X-Content-Type-Options", "X-Frame-Options", "Referrer-Policy", "Permissions-Policy", "Content-Security-Policy"];

    private static void AssertSecured(HttpResponseMessage r, HttpStatusCode status)
    {
        Assert.Equal(status, r.StatusCode);
        foreach (var name in Names)
            Assert.True(r.Headers.Contains(name), $"{(int)r.StatusCode} {r.RequestMessage?.Method} {r.RequestMessage?.RequestUri}: no {name}");
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
    }

    [DbFact]
    public async Task ErrorAnswersKeepTheSecurityHeaders()
    {
        await app.CreateUser("hdr_admin", admin: true);
        await app.CreateUser("hdr_user");
        var admin = await app.Login("hdr_admin");
        var user = await app.Login("hdr_user");

        // a successful answer, for comparison
        using (var ok = await user.GetAsync("/api/auth/me")) AssertSecured(ok, HttpStatusCode.OK);

        // 401: wrong password
        using (var r = await app.Client().PostAsJsonAsync("/api/auth/login", new { username = "hdr_user", password = "not-the-password-1" }))
            AssertSecured(r, HttpStatusCode.Unauthorized);
        // 403: an administration list for a person without the right
        using (var r = await user.GetAsync("/api/admin/users")) AssertSecured(r, HttpStatusCode.Forbidden);
        // 404: a workspace that does not exist
        using (var r = await user.GetAsync($"/api/workspaces/{Guid.NewGuid()}")) AssertSecured(r, HttpStatusCode.NotFound);
        // 400: a wrong current password
        using (var r = await user.PostAsJsonAsync("/api/auth/change-password", new { current = "wrong-current-1", @new = "Another-Pass-98765" }))
            AssertSecured(r, HttpStatusCode.BadRequest);
        // 422: settings the server refuses
        using (var r = await admin.PutAsJsonAsync("/api/admin/settings/security", new { ipAllowList = new[] { "not-a-network" } }))
            AssertSecured(r, HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task AnUnexpectedFailureKeepsTheSecurityHeadersAndDropsWhatTheEndpointSet()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var web = builder.Build();
        web.UseRavalErrors();
        web.Use(SecurityHeaders.Middleware);
        web.MapGet("/boom", (HttpContext ctx) =>
        {
            // what an endpoint set for its own answer (a download, a relaxed frame policy) does not outlive its failure
            ctx.Response.Headers.ContentDisposition = "attachment; filename=x.bin";
            ctx.Response.Headers.XFrameOptions = "SAMEORIGIN";
            throw new InvalidOperationException("boom");
        });
        await web.StartAsync();
        using var r = await web.GetTestClient().GetAsync("/boom");
        AssertSecured(r, HttpStatusCode.InternalServerError);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        Assert.Null(r.Content.Headers.ContentDisposition);
        await web.StopAsync();
    }

    [Fact]
    public async Task HstsSetForTheRequestStaysOnItsErrorAnswer()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var web = builder.Build();
        web.UseRavalErrors();
        web.Use(SecurityHeaders.Middleware);
        web.Use(async (ctx, next) =>
        {
            ctx.Response.Headers.StrictTransportSecurity = "max-age=31536000";
            await next();
        });
        web.MapGet("/missing", () => { throw ApiException.NotFound(); });
        await web.StartAsync();
        using var r = await web.GetTestClient().GetAsync("/missing");
        AssertSecured(r, HttpStatusCode.NotFound);
        Assert.Equal("max-age=31536000", r.Headers.GetValues("Strict-Transport-Security").Single());
        await web.StopAsync();
    }
}
