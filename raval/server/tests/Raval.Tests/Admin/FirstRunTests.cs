using System.Net.Http.Json;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The first-run page on an empty database: exactly one first administrator, whatever arrives at once.</summary>
public class FirstRunTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task ConcurrentSubmissionsCreateOneFirstAdministrator()
    {
        Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from iam.users)"));
        app.Options.Security.SetupToken = "first-run-token";
        // missing fields are a validation error (and leave the first run open)
        Assert.Equal(422, await app.Client().Status(HttpMethod.Post, "/api/setup/first-admin", new { token = "first-run-token" }));

        // the reported way: five submissions at the same moment with different user names
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(async i =>
        {
            using var r = await app.Client().PostAsJsonAsync("/api/setup/first-admin",
                new { token = "first-run-token", username = $"racer{i}", displayName = $"مدیر {i}", password = "First-Admin-Pass-1", orgName = $"بانک {i}" });
            return (int)r.StatusCode;
        }));
        Assert.Equal(1, answers.Count(s => s == 200));
        Assert.All(answers.Where(s => s != 200), s => Assert.True(s is 409 or 403, $"status {s}"));
        Assert.Equal(1, await app.Db.Scalar<int>("select count(*) from iam.users"));
        Assert.Equal(1, await app.Db.Scalar<int>("select count(*) from iam.role_assignments where reason = 'first administrator'"));
    }
}
