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

    [DbFact]
    public async Task GuessingTheCurrentPasswordLocksTheAccountAndEndsTheSession()
    {
        var id = await app.User("cc_guess", password: "Guess-Pass-123");
        var c = await app.Login("cc_guess", "Guess-Pass-123");
        for (var i = 0; i < 4; i++)
            Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/change-password", new { current = $"wrong-pass-{i}", @new = "Other-Pass-456" }));
        Assert.Equal(4, await app.Db.Scalar<int>("select failed_logins from iam.users where id = @id", new { id }));
        Assert.Equal(4, await app.Db.Scalar<int>("select count(*) from core.audit_log where action = 'auth.check_failed' and object_id = @id", new { id = id.ToString() }));

        // the threshold locks the account and ends the session that was guessing
        Assert.Equal(423, await c.Status(HttpMethod.Post, "/api/auth/change-password", new { current = "wrong-pass-5", @new = "Other-Pass-456" }));
        Assert.Equal(401, await c.Status(HttpMethod.Get, "/api/auth/me"));
        Assert.True(await app.Db.Scalar<bool>("select locked_until > now() from iam.users where id = @id", new { id }));
        Assert.Equal(423, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "cc_guess", password = "Guess-Pass-123" })).Status);
    }
}
