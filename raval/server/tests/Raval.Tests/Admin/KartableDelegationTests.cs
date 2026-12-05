using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Http;
using Raval.Core.Seed;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The kartable's «جانشین من» records the same delegations as the account page (iam.delegations) and so keeps its rules:
/// one delegate per scope and time (the engine would otherwise pick one of two delegates by creation time), at most a
/// year, an end in the future, and processes that exist and that the person may see. The kartable names processes by
/// key and the account page by id (the engine follows both): they are one scope.
/// </summary>
public class KartableDelegationTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static object Body(Guid to, DateTime from, DateTime until, string[]? processes = null) =>
        new { toUserId = to, validFrom = from, validTo = until, reason = "مرخصی", processes };

    private Task<long> Live(Guid from) =>
        app.Db.Scalar<long>("select count(*) from iam.delegations where from_user = @from and revoked_at is null", new { from });

    [DbFact]
    public async Task TheKartableKeepsTheAccountPagesRules()
    {
        var bossId = await app.User("kd_boss", displayName: "رئیس");
        var boss = await app.Login("kd_boss");
        var deputyId = await app.User("kd_deputy");
        var otherId = await app.User("kd_other");
        var now = DateTime.UtcNow;

        // longer than a year, or over already
        Assert.Equal(422, await boss.Status(HttpMethod.Post, "/api/kartable/delegations", Body(deputyId, now.AddMinutes(-5), now.AddDays(400))));
        Assert.Equal(422, await boss.Status(HttpMethod.Post, "/api/kartable/delegations", Body(deputyId, now.AddDays(-3), now.AddDays(-1))));
        Assert.Equal(0, await Live(bossId));

        // one delegate for everything this week
        var first = await boss.Send(HttpMethod.Post, "/api/kartable/delegations", Body(deputyId, now.AddMinutes(-5), now.AddDays(7)));
        Assert.Equal(200, first.Status);
        // the reported way: a second delegate for part of that week, from the kartable (and from the account page)
        var clash = await boss.Send(HttpMethod.Post, "/api/kartable/delegations", Body(otherId, now.AddDays(1), now.AddDays(2)));
        Assert.Equal(409, clash.Status);
        Assert.Equal("overlap", clash.Body.Str("code"));
        Assert.Equal(409, await boss.Status(HttpMethod.Post, "/api/me/delegations", new { toUserId = otherId, validFrom = now.AddDays(1), validTo = now.AddDays(2) }));
        Assert.Equal(1, await Live(bossId));
        // the delegate hears of it, as from the account page
        Assert.True(await Notified(deputyId, "delegation.created"));
        // after that week another delegate is fine
        Assert.Equal(200, await boss.Status(HttpMethod.Post, "/api/kartable/delegations", Body(otherId, now.AddDays(8), now.AddDays(9))));

        // revoked from the kartable: only by the delegator, the delegate hears of it, and the week is free again
        var other = await app.Login("kd_other");
        Assert.Equal(403, await other.Status(HttpMethod.Delete, $"/api/kartable/delegations/{first.Body.Str("id")}"));
        Assert.Equal(200, await boss.Status(HttpMethod.Delete, $"/api/kartable/delegations/{first.Body.Str("id")}"));
        Assert.True(await Notified(deputyId, "delegation.revoked"));
        Assert.Equal(200, await boss.Status(HttpMethod.Post, "/api/kartable/delegations", Body(otherId, now.AddDays(1), now.AddDays(2))));
    }

    private Task<bool> Notified(Guid userId, string kind) =>
        app.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @userId and kind = @kind)", new { userId, kind });

    /// <summary>
    /// Two delegations of one person recorded at once (a double click, two tabs) are checked one after the other: the
    /// second sees the first. The first is held at the end of its transaction until the second waits for the
    /// delegations' lock (or is done).
    /// </summary>
    [DbFact]
    public async Task TwoDelegatesRecordedAtOnceAreCheckedOneAfterTheOther()
    {
        var bossId = await app.User("kc_boss");
        var deputyId = await app.User("kc_deputy");
        var otherId = await app.User("kc_other");
        var now = DateTime.UtcNow;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> Record(Guid to, bool hold) => Task.Run(async () =>
        {
            if (hold) DelegationService.BeforeCommit.Value = async () => { reached.TrySetResult(); await release.Task; };
            using var scope = app.Services.CreateScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<DelegationService>().Create(app.Ctx(bossId, "kc_boss"),
                    new DelegationInput(null, to, now.AddMinutes(-5), now.AddDays(7), null, "مرخصی"), admin: false, default);
                return 200;
            }
            catch (ApiException e) { return e.Status; }
        });

        var first = Record(deputyId, hold: true);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = Record(otherId, hold: false);
        Assert.True(await app.Eventually(async () => second.IsCompleted || await app.Db.Scalar<bool>("""
            select exists(select 1 from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'
                          and wait_event = 'advisory' and query like '%raval.delegations%')
            """)));
        release.TrySetResult();

        Assert.Equal(200, await first);
        Assert.Equal(409, await second);
        Assert.Equal(1, await Live(bossId));
    }

    [DbFact]
    public async Task ProcessesNamedByKeyOrByIdAreOneScope()
    {
        await app.User("kp_sys", admin: true);
        var sys = await app.Login("kp_sys");
        var loanKey = "kp-loan-" + Guid.NewGuid().ToString("N")[..6];
        var loan = (await sys.PostJson("/api/processes", new { workspaceId = Seeder.DefaultWorkspaceId, key = loanKey, name = "وام (جانشین)" })).Str("id");
        var leaveKey = "kp-leave-" + Guid.NewGuid().ToString("N")[..6];
        var leave = (await sys.PostJson("/api/processes", new { workspaceId = Seeder.DefaultWorkspaceId, key = leaveKey, name = "مرخصی (جانشین)" })).Str("id");
        var bossId = await app.User("kp_boss");
        var boss = await app.Login("kp_boss");
        var deputyId = await app.User("kp_deputy");
        var otherId = await app.User("kp_other");
        var now = DateTime.UtcNow;

        // a process that does not exist is refused
        Assert.Equal(400, await boss.Status(HttpMethod.Post, "/api/kartable/delegations", Body(deputyId, now.AddMinutes(-5), now.AddDays(7), ["no-such-process"])));
        // the loan process by key (as the kartable names it)
        Assert.Equal(200, await boss.Status(HttpMethod.Post, "/api/kartable/delegations", Body(deputyId, now.AddMinutes(-5), now.AddDays(7), [loanKey])));
        // the same process by id (as the account page names it), or by key again: the same scope
        Assert.Equal(409, await boss.Status(HttpMethod.Post, "/api/me/delegations",
            new { toUserId = otherId, validFrom = now.AddDays(1), validTo = now.AddDays(2), scope = new { processes = new[] { loan } } }));
        Assert.Equal(409, await boss.Status(HttpMethod.Post, "/api/kartable/delegations", Body(otherId, now.AddDays(1), now.AddDays(2), [loanKey])));
        // another process is another scope
        Assert.Equal(200, await boss.Status(HttpMethod.Post, "/api/kartable/delegations", Body(otherId, now.AddDays(1), now.AddDays(2), [leaveKey])));

        // the engine hands the loan process's work to the deputy
        var (to, from) = await app.Db.Tx(async (c, tx) =>
            await AssignmentResolver.Delegate(tx, bossId, new ProcessRow { Id = Guid.Parse(loan), Key = loanKey }, default));
        Assert.Equal((deputyId, (Guid?)bossId), (to, from));

        // a delegation the kartable recorded by key before (kept as it was) still clashes with the same process by id
        var oldBossId = await app.User("kp_old_boss");
        await app.Db.Exec("""
            insert into iam.delegations (id, from_user, to_user, scope, valid_from, valid_to, reason, created_by)
            values (gen_random_uuid(), @oldBossId, @deputyId, @scope::jsonb, now() - interval '1 hour', now() + interval '7 days', 'مرخصی', @oldBossId)
            """, new { oldBossId, deputyId, scope = new JsonObject { ["processes"] = new JsonArray(loanKey) }.ToJsonString() });
        var oldBoss = await app.Login("kp_old_boss");
        Assert.Equal(409, await oldBoss.Status(HttpMethod.Post, "/api/me/delegations",
            new { toUserId = otherId, validFrom = now.AddDays(1), validTo = now.AddDays(2), scope = new { processes = new[] { loan } } }));
        Assert.Equal(200, await oldBoss.Status(HttpMethod.Post, "/api/me/delegations",
            new { toUserId = otherId, validFrom = now.AddDays(1), validTo = now.AddDays(2), scope = new { processes = new[] { leave } } }));
    }

    /// <summary>
    /// Keys are chosen by people and can be guessed. A scope names only processes the person may see or start (what the
    /// pickers offer): the key or id of any other process is answered as one no process has, on both pages, so that a
    /// delegation does not tell which confidential processes exist.
    /// </summary>
    [DbFact]
    public async Task AScopeNamesOnlyProcessesThePersonMaySee()
    {
        await app.User("kh_sys", admin: true);
        var sys = await app.Login("kh_sys");
        var hiddenWs = Guid.Parse((await sys.PostJson("/api/workspaces", new { key = "kh-hidden", name = "بازرسی ویژه (جانشین)" })).Str("id"));
        var hiddenKey = "kh-fraud-" + Guid.NewGuid().ToString("N")[..6];
        var hiddenId = (await sys.PostJson("/api/processes", new { workspaceId = hiddenWs, key = hiddenKey, name = "بررسی تخلف مدیر (جانشین)" })).Str("id");
        var visibleKey = "kh-loan-" + Guid.NewGuid().ToString("N")[..6];
        await sys.PostJson("/api/processes", new { workspaceId = Seeder.DefaultWorkspaceId, key = visibleKey, name = "وام (جانشین پنهان)" });
        var bossId = await app.User("kh_boss");
        var boss = await app.Login("kh_boss");
        var deputyId = await app.User("kh_deputy");
        var hiddenSecurable = await app.Db.Scalar<Guid>("select securable_id from bpm.processes where key = @hiddenKey", new { hiddenKey });
        var bossRights = await app.Get<Raval.Core.Access.AccessService>().Effective(app.Ctx(bossId, "kh_boss"), hiddenSecurable);
        Assert.Equal(Raval.Core.Access.Perm.None, bossRights & (Raval.Core.Access.Perm.BrowseStructure | Raval.Core.Access.Perm.StartProcess));
        var now = DateTime.UtcNow;

        var answers = new List<(string Case, int Status, string Title)>();
        foreach (var (name, entry) in new[] { ("unknown key", "kh-no-such-process"), ("hidden key", hiddenKey), ("hidden id", hiddenId) })
        {
            var account = await boss.Send(HttpMethod.Post, "/api/me/delegations",
                new { toUserId = deputyId, validFrom = now, validTo = now.AddDays(2), scope = new { processes = new[] { entry } } });
            answers.Add(($"account page, {name}", account.Status, account.Body.Str("title")));
            var kartable = await boss.Send(HttpMethod.Post, "/api/kartable/delegations", Body(deputyId, now, now.AddDays(2), [entry]));
            answers.Add(($"kartable, {name}", kartable.Status, kartable.Body.Str("title")));
        }
        Assert.All(answers, a => Assert.True(a.Status == 400 && a.Title == answers[0].Title, $"{a.Case}: {a.Status} {a.Title}"));
        Assert.Equal(0, await Live(bossId));

        // a process they may start is named by its key as before
        Assert.Equal(200, await boss.Status(HttpMethod.Post, "/api/kartable/delegations", Body(deputyId, now, now.AddDays(2), [visibleKey])));
    }
}
