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

    /// <summary>
    /// The lock ends the account's sessions, but an API token is no session: an unscoped integration token could keep
    /// checking guesses of the current password through the lock, and the right one changed the password while the
    /// account was locked. Locked, change-password checks nothing (423), as sign-in and the two-step endpoints.
    /// </summary>
    [DbFact]
    public async Task AnApiTokenCannotKeepCheckingTheCurrentPasswordWhileTheAccountIsLocked()
    {
        var id = await app.User("cc_token_guess", password: "Guess-Pass-123");
        var token = "rv_" + Raval.Core.Security.Tokens.New();
        await app.Db.Exec("insert into iam.api_tokens (id, user_id, name, token_hash) values (gen_random_uuid(), @id, 'integration', @hash)",
            new { id, hash = Raval.Core.Security.Tokens.Sha256(token) });
        var api = app.TokenClient(token);

        for (var i = 0; i < 4; i++)
            Assert.Equal(400, await api.Status(HttpMethod.Post, "/api/auth/change-password", new { current = $"wrong-pass-{i}", @new = "Taken-Over-789" }));
        Assert.Equal(423, await api.Status(HttpMethod.Post, "/api/auth/change-password", new { current = "wrong-pass-5", @new = "Taken-Over-789" }));

        // locked: a further guess is not checked (nor counted), and the right one changes nothing
        var guess = await api.Status(HttpMethod.Post, "/api/auth/change-password", new { current = "wrong-pass-6", @new = "Taken-Over-789" });
        var hit = await api.Status(HttpMethod.Post, "/api/auth/change-password", new { current = "Guess-Pass-123", @new = "Taken-Over-789" });
        var hash = await app.Db.Scalar<string>("select password_hash from iam.users where id = @id", new { id });
        var changed = Raval.Core.Security.PasswordHasher.Verify("Taken-Over-789", hash);
        Assert.True(guess == 423 && hit == 423 && !changed, $"while locked: wrong guess answered {guess}, right guess answered {hit}, password changed: {changed}");
        Assert.Equal(0, await app.Db.Scalar<int>("select failed_logins from iam.users where id = @id", new { id }));

        // once the lock is over the right password works again
        await app.Db.Exec("update iam.users set locked_until = now() - interval '1 second' where id = @id", new { id });
        Assert.Equal(200, await api.Status(HttpMethod.Post, "/api/auth/change-password", new { current = "Guess-Pass-123", @new = "Taken-Over-789" }));
    }
}
