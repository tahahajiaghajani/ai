using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// Session validations are cached for 20 seconds. A revocation (signing out, an administrator ending a session or every
/// session of an account, a password reset) and a change of what a session carries (two-step sign-in passed, the
/// administrator flag) must win over a validation that read the session before the change and would keep what it read
/// after it: otherwise a revoked session keeps working, or a demoted administrator keeps acting as one, until the entry
/// expires. Each race is held at the point between the validation's read and its store (<see cref="SessionStore.AfterRead"/>).
/// Changes written outside the server (the command line, a statement run by hand) reach the cache once the database
/// announces them (<see cref="SessionListener"/>): those tests wait until the listener has heard the change.
/// </summary>
public class SessionCacheTests(TestApp app) : IClassFixture<TestApp>
{
    private SessionStore Sessions => app.Services.GetRequiredService<SessionStore>();
    private SessionListener Listener => app.Services.GetRequiredService<SessionListener>();

    /// <summary>Makes <paramref name="change"/> and waits until the session listener has heard <paramref name="payload"/>.</summary>
    private async Task HeardAfter(string payload, Func<Task> change)
    {
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnHeard(string p)
        {
            if (p == payload) heard.TrySetResult();
        }
        Listener.Heard += OnHeard;
        try
        {
            await change();
            await heard.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { Listener.Heard -= OnHeard; }
    }

    /// <summary>A validation of <paramref name="token"/> in a flow of its own (outside any transaction of the caller) that
    /// stops once it has read the session, until the returned release is called.</summary>
    private async Task<(Task<SessionUser?> Validation, Action Release)> HeldValidation(string token)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SessionUser?> validation;
        using (ExecutionContext.SuppressFlow())
            validation = Task.Run(async () =>
            {
                SessionStore.AfterRead.Value = async () =>
                {
                    reached.TrySetResult();
                    await release.Task;
                };
                return await Sessions.Validate(token);
            });
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return (validation, () => release.TrySetResult());
    }

    /// <summary>The status of a request that presents <paramref name="token"/> as its session cookie.</summary>
    private async Task<int> StatusWithCookie(string token, string url = "/api/auth/me")
    {
        var c = app.Client();
        c.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={token}");
        return (int)(await c.GetAsync(url)).StatusCode;
    }

    [DbFact]
    public async Task ASessionRevokedWhileAValidationHeldItsRowIsNotKeptAfterwards()
    {
        var userId = await app.CreateUser("sc_revoke");
        var token = await Sessions.Create(userId, true, null, null);

        // a request validates the session and has read its row when the person signs out (or an administrator ends it)
        var (validation, release) = await HeldValidation(token);
        await Sessions.Revoke(Tokens.Sha256(token));
        release();

        // that request answers what it read; the next one sees the revocation
        Assert.NotNull(await validation);
        Assert.Null(await Sessions.Validate(token));
        Assert.Equal(401, await StatusWithCookie(token));
    }

    [DbFact]
    public async Task EverySessionOfAnAccountRevokedWhileAValidationHeldOneIsNotKeptAfterwards()
    {
        var userId = await app.CreateUser("sc_revoke_all");
        var token = await Sessions.Create(userId, true, null, null);
        var other = await Sessions.Create(userId, true, null, null);
        Assert.NotNull(await Sessions.Validate(other)); // cached before the revocation

        // an administrator resets the password (or disables the account) while a request of the person validates
        var (validation, release) = await HeldValidation(token);
        await Sessions.RevokeAll(userId);
        release();

        Assert.NotNull(await validation);
        Assert.Null(await Sessions.Validate(token));
        Assert.Null(await Sessions.Validate(other));
        Assert.Equal(401, await StatusWithCookie(token));
    }

    [DbFact]
    public async Task ADemotionForgottenWhileAValidationHeldTheSessionIsSeenAfterwards()
    {
        var userId = await app.CreateUser("sc_demoted", admin: true);
        var token = await Sessions.Create(userId, true, null, null);

        // the request read the account while it was a system administrator; the demotion commits and forgets its sessions
        var (validation, release) = await HeldValidation(token);
        await app.Database.Db.Exec("update iam.users set is_system_admin = false where id = @userId", new { userId });
        Sessions.Forget(userId);
        release();

        Assert.True((await validation)!.IsSystemAdmin);
        Assert.False((await Sessions.Validate(token))!.IsSystemAdmin);
    }

    [DbFact]
    public async Task TwoStepSignInPassedWhileAValidationHeldTheSessionIsSeenAfterwards()
    {
        var userId = await app.CreateUser("sc_mfa");
        var token = await Sessions.Create(userId, false, null, null);

        var (validation, release) = await HeldValidation(token);
        await Sessions.MarkMfaPassed(Tokens.Sha256(token));
        release();

        Assert.False((await validation)!.MfaPassed);
        Assert.True((await Sessions.Validate(token))!.MfaPassed);
    }

    /// <summary>
    /// A revocation written inside a transaction takes effect when the transaction commits: a validation that reads the
    /// session in between (it sees the row as committed before, not revoked) must not keep it past that commit.
    /// </summary>
    [DbFact]
    public async Task ARevocationInsideATransactionWinsOverAReadBeforeItsCommit()
    {
        var userId = await app.CreateUser("sc_revoke_tx");
        var token = await Sessions.Create(userId, true, null, null);
        var allToken = await Sessions.Create(await app.CreateUser("sc_revoke_all_tx"), true, null, null);
        var allUser = (await Sessions.Validate(allToken))!.Id;
        var db = app.Services.GetRequiredService<Db>();

        // both revocations are written, not yet committed, when two validations read the sessions
        var held = await db.Tx(async (_, _) =>
        {
            await Sessions.Revoke(Tokens.Sha256(token));
            await Sessions.RevokeAll(allUser);
            return new[] { await HeldValidation(token), await HeldValidation(allToken) };
        });
        foreach (var (_, release) in held) release();

        foreach (var (validation, _) in held) Assert.NotNull(await validation);
        Assert.Null(await Sessions.Validate(token));
        Assert.Null(await Sessions.Validate(allToken));
    }

    /// <summary>A sign-in beyond the policy's number of sessions ends the oldest one: it stops working at once, cached or not.</summary>
    [DbFact]
    public async Task TheOldestSessionEndedByANewSignInStopsAtOnce()
    {
        var settings = app.Services.GetRequiredService<SettingsService>();
        var before = await settings.Get<SecuritySettings>();
        await settings.Update<SecuritySettings>(s => s.MaxSessionsPerUser = 1, null);
        try
        {
            var userId = await app.CreateUser("sc_oldest");
            var oldest = await Sessions.Create(userId, true, null, null);
            Assert.NotNull(await Sessions.Validate(oldest)); // cached
            var newest = await Sessions.Create(userId, true, null, null);

            Assert.Null(await Sessions.Validate(oldest));
            Assert.Equal(401, await StatusWithCookie(oldest));
            Assert.NotNull(await Sessions.Validate(newest));
        }
        finally
        {
            await settings.Update<SecuritySettings>(s => s.MaxSessionsPerUser = before.MaxSessionsPerUser, null);
        }
    }

    /// <summary>
    /// «raval reset-admin» runs in a process of its own: it revokes the account's sessions with a statement of its own,
    /// and the server, which cached a validation of one of them, hears of it from the database.
    /// </summary>
    [DbFact]
    public async Task ARevocationByTheCommandLineReachesTheRunningServer()
    {
        var userId = await app.CreateUser("sc_cli", admin: true);
        var token = await Sessions.Create(userId, true, null, null);
        Assert.Equal(200, await StatusWithCookie(token)); // validated, and cached
        RavalConfig.Save(app.Options);

        await HeardAfter("s:" + Tokens.Sha256(token), async () => Assert.Equal(0, await Cli.ResetAdmin(["sc_cli", "--data-dir", app.Options.DataDir])));
        Assert.Equal(401, await StatusWithCookie(token));
        Assert.Null(await Sessions.Validate(token));
    }

    /// <summary>An account changed outside the server (demoted by a statement run by hand): the next validation sees it.</summary>
    [DbFact]
    public async Task AnAccountChangedOutsideTheServerIsSeenOnceAnnounced()
    {
        var userId = await app.CreateUser("sc_outside_demoted", admin: true);
        var token = await Sessions.Create(userId, true, null, null);
        Assert.True((await Sessions.Validate(token))!.IsSystemAdmin); // cached

        await HeardAfter("u:" + userId, () => app.Database.Db.Exec("update iam.users set is_system_admin = false where id = @userId", new { userId }));
        Assert.False((await Sessions.Validate(token))!.IsSystemAdmin);
    }

    /// <summary>A revocation written outside the server while a validation of the server held the session's row.</summary>
    [DbFact]
    public async Task ARevocationWrittenOutsideWhileAValidationHeldItsRowIsNotKeptAfterwards()
    {
        var userId = await app.CreateUser("sc_outside_held");
        var token = await Sessions.Create(userId, true, null, null);

        var (validation, release) = await HeldValidation(token);
        await HeardAfter("s:" + Tokens.Sha256(token),
            () => app.Database.Db.Exec("update iam.sessions set revoked_at = now() where id = @id", new { id = Tokens.Sha256(token) }));
        release();

        Assert.NotNull(await validation);
        Assert.Null(await Sessions.Validate(token));
    }

    /// <summary>
    /// A change announced while the listener had no connection (the database restarted, the connection was cut) is never
    /// heard: once the listener listens again, nothing cached before is served.
    /// </summary>
    [DbFact]
    public async Task AChangeMissedWhileTheListenerWasAwayIsNotServedOnceItListensAgain()
    {
        await Listener.Settled();
        var userId = await app.CreateUser("sc_away");
        var token = await Sessions.Create(userId, true, null, null);
        Assert.NotNull(await Sessions.Validate(token)); // cached
        var listened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnListened() => listened.TrySetResult();
        Listener.Listened += OnListened;
        try
        {
            // the listener's connection is cut, and the revocation is announced once it is gone
            const string listener = "select pid from pg_stat_activity where datname = current_database() and application_name = @name";
            await app.Database.Db.Exec($"select pg_terminate_backend(pid) from ({listener}) l", new { name = SessionListener.ApplicationName });
            Assert.True(await Eventually(async () => !(await app.Database.Db.Query<int>(listener, new { name = SessionListener.ApplicationName })).Any()));
            await app.Database.Db.Exec("update iam.sessions set revoked_at = now() where id = @id", new { id = Tokens.Sha256(token) });

            await listened.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally { Listener.Listened -= OnListened; }
        Assert.Null(await Sessions.Validate(token));
    }

    private static async Task<bool> Eventually(Func<Task<bool>> check, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (await check()) return true;
            await Task.Delay(50);
        }
        return await check();
    }

    /// <summary>Control: what nothing changed stays cached (the same instance is served).</summary>
    [DbFact]
    public async Task AValidationNothingOvertookIsCached()
    {
        // what earlier tests changed has been heard (hearing it later would count as a change in between)
        await Listener.Settled();
        var userId = await app.CreateUser("sc_kept");
        var token = await Sessions.Create(userId, true, null, null);
        var (validation, release) = await HeldValidation(token);
        // another person's sign-out in between changes nothing for this session
        var otherToken = await Sessions.Create(await app.CreateUser("sc_kept_other"), true, null, null);
        await Sessions.Revoke(Tokens.Sha256(otherToken));
        release();
        var read = await validation;
        Assert.NotNull(read);
        Assert.Same(read, await Sessions.Validate(token));
    }
}
