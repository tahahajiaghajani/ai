using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>A refused request because of the rate limit answers like every other error: Persian problem+json, and when
/// to try again. (Its own fixture: it uses up the sign-in limit of the test server's one address.)</summary>
public class RateLimitTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task TooManySignInsAreToldInPersianAndWhenToRetry()
    {
        var c = app.Client();
        HttpResponseMessage? last = null;
        // one more than the sign-ins this address may make in a minute (server.loginsPerAddressPerMinute)
        for (var i = 0; i <= app.Options.Server.LoginsPerAddressPerMinute; i++)
        {
            last?.Dispose();
            last = await c.PostAsJsonAsync("/api/auth/login", new { username = "", password = "" });
        }
        Assert.Equal(429, (int)last!.StatusCode);
        Assert.Equal("application/problem+json", last.Content.Headers.ContentType?.MediaType);
        var body = JsonNode.Parse(await last.Content.ReadAsStringAsync())!;
        Assert.Equal("too_many", body.Str("code"));
        Assert.Contains("بیش از حد", body.Str("title"));
        Assert.DoesNotMatch("[0-9]", body.Str("title"));
        Assert.True(last.Headers.RetryAfter?.Delta is { } wait && wait > TimeSpan.Zero);
        last.Dispose();
    }
}
