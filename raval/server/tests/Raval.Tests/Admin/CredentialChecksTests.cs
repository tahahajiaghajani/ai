using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>Password and code checks inside a session: answered with Persian validation errors, never server errors.</summary>
public class CredentialChecksTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task MissingFieldsAreValidationErrorsNotServerErrors()
    {
        await app.User("cc_fields", password: "Fields-Pass-123");
        var c = await app.Login("cc_fields", "Fields-Pass-123");
        var empty = await c.Send(HttpMethod.Post, "/api/auth/change-password", new { });
        Assert.Equal(422, empty.Status);
        Assert.NotNull(empty.Body!["errors"]!["current"]);
        Assert.Equal(422, await c.Status(HttpMethod.Post, "/api/auth/change-password", new { current = "Fields-Pass-123" }));
        Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { }));
        Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/enable", new { }));
        Assert.Equal(400, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { })).Status);
    }
}
