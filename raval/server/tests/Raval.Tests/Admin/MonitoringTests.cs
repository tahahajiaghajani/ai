using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Realtime;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Modules.Admin;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>When a problem is told, again, and resolved (pure: no database).</summary>
public class AlertPolicyTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private static AlertState Step(AlertState? state, string severity, DateTime at, out AlertNotice notice, TimeSpan delay = default, DateTime? latest = null)
    {
        (var next, notice) = AlertPolicy.Decide(state, severity, delay, at, repeatHours: 12, latest);
        return next;
    }

    /// <summary>
    /// A problem that counts events (jobs that died) is told again when more of them happened since its last notice:
    /// news, not the same problem going on — at most once per half hour, so a trickle is not a notice a minute.
    /// </summary>
    [Fact]
    public void MoreOfAProblemSinceItsLastNoticeIsToldAgainAtMostEveryHalfHour()
    {
        var s = Step(null, "warning", T0, out var n, latest: T0.AddMinutes(-1));
        Assert.Equal(AlertNotice.Fire, n);
        // nothing new: the same problem going on
        s = Step(s, "warning", T0.AddHours(2), out n, latest: T0.AddMinutes(-1));
        Assert.Equal(AlertNotice.None, n);
        // more since the notice, which is more than half an hour old: told at once
        s = Step(s, "warning", T0.AddHours(2).AddMinutes(1), out n, latest: T0.AddHours(2));
        Assert.Equal(AlertNotice.Update, n);
        Assert.Equal((T0, T0.AddHours(2).AddMinutes(1), "warning"), (s.Since, s.NotifiedAt!.Value, s.NotifiedSeverity));
        // more a few minutes later: told half an hour after that notice, not before
        s = Step(s, "warning", T0.AddHours(2).AddMinutes(10), out n, latest: T0.AddHours(2).AddMinutes(9));
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "warning", T0.AddHours(2).AddMinutes(31), out n, latest: T0.AddHours(2).AddMinutes(9));
        Assert.Equal(AlertNotice.Update, n);
        Step(s, "warning", T0.AddHours(2).AddMinutes(32), out n, latest: T0.AddHours(2).AddMinutes(9));
        Assert.Equal(AlertNotice.None, n);
        // a worsening is still told at once
        Step(s, "critical", T0.AddHours(2).AddMinutes(33), out n, latest: T0.AddHours(2).AddMinutes(33));
        Assert.Equal(AlertNotice.Escalate, n);
    }

    [Fact]
    public void AProblemIsToldOnceAndAgainAfterTheRepeatHours()
    {
        var s = Step(null, "warning", T0, out var n);
        Assert.Equal(AlertNotice.Fire, n);
        s = Step(s, "warning", T0.AddMinutes(1), out n);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "warning", T0.AddHours(11.9), out n);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "warning", T0.AddHours(12), out n);
        Assert.Equal(AlertNotice.Repeat, n);
        Assert.Equal(T0, s.Since);
        Step(s, "warning", T0.AddHours(12).AddMinutes(1), out n);
        Assert.Equal(AlertNotice.None, n);
    }

    [Fact]
    public void AWorseningIsToldAtOnceAndTheResolutionAfterTenQuietMinutes()
    {
        var s = Step(null, "warning", T0, out var n);
        Assert.Equal(AlertNotice.Fire, n);
        s = Step(s, "critical", T0.AddMinutes(2), out n);
        Assert.Equal(AlertNotice.Escalate, n);
        Assert.Equal("critical", s.NotifiedSeverity);
        s = Step(s, "warning", T0.AddMinutes(3), out n);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "ok", T0.AddMinutes(4), out n);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "ok", T0.AddMinutes(13), out n);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "ok", T0.AddMinutes(14), out n);
        Assert.Equal(AlertNotice.Resolve, n);
        Assert.Equal("ok", s.NotifiedSeverity);
        Step(s, "ok", T0.AddMinutes(40), out n);
        Assert.Equal(AlertNotice.None, n);
    }

    [Fact]
    public void AFlappingCheckIsToldAtMostEveryHalfHour()
    {
        var s = Step(null, "warning", T0, out var n);
        Assert.Equal(AlertNotice.Fire, n);
        s = Step(s, "ok", T0.AddMinutes(1), out _);
        s = Step(s, "ok", T0.AddMinutes(11), out n);
        Assert.Equal(AlertNotice.Resolve, n);
        s = Step(s, "warning", T0.AddMinutes(12), out n);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "warning", T0.AddMinutes(40), out n);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "warning", T0.AddMinutes(41), out n);
        Assert.Equal(AlertNotice.Fire, n);
        // fine for less than ten minutes: the same problem, not a new one
        s = Step(s, "ok", T0.AddMinutes(42), out _);
        Step(s, "warning", T0.AddMinutes(45), out n);
        Assert.Equal(AlertNotice.None, n);
    }

    [Fact]
    public void ARuleWithADelayIsToldOnlyWhenTheProblemLasts()
    {
        var delay = TimeSpan.FromMinutes(10);
        var s = Step(null, "warning", T0, out var n, delay);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "warning", T0.AddMinutes(9), out n, delay);
        Assert.Equal(AlertNotice.None, n);
        // gone before it was told: nothing to resolve, and it starts over
        s = Step(s, "ok", T0.AddMinutes(9.5), out n, delay);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "warning", T0.AddMinutes(10), out n, delay);
        Assert.Equal(AlertNotice.None, n);
        s = Step(s, "critical", T0.AddMinutes(20), out n, delay);
        Assert.Equal(AlertNotice.Fire, n);
        Assert.Equal("critical", s.NotifiedSeverity);
    }
}

/// <summary>The thresholds the health page, the probe and the alerts share, and what each rule calls a problem.</summary>
public class HealthRuleTests
{
    private const long Gb = 1L << 30;

    [Theory]
    [InlineData(1.5, 100, "critical")]   // under 2 GB
    [InlineData(4, 100, "critical")]     // under half the warning share
    [InlineData(8, 60, "warning")]       // under 10 GB
    [InlineData(30, 400, "warning")]     // under 10 %
    [InlineData(50, 100, "ok")]
    public void DiskSpace(double freeGb, double totalGb, string expected) =>
        Assert.Equal(expected, HealthRules.Disk((long)(freeGb * Gb), (long)(totalGb * Gb), new MonitoringSettings()));

    [Theory]
    [InlineData(399, HealthRules.Ok)]
    [InlineData(450, HealthRules.Warning)]
    [InlineData(560, HealthRules.Warning)] // past it: the organisation has some days left
    [InlineData(2100, HealthRules.Ok)]
    public void TheSizeOfAFreeProjectsDatabase(long megabytes, string expected) => Assert.Equal(expected, HealthRules.FreePlan(megabytes * 1048576));

    [Fact]
    public void TheThresholdsFollowTheSettings()
    {
        var s = new MonitoringSettings { DiskWarnPercent = 20, QueueStuckMinutes = 10, CertificateWarnDays = 60 };
        Assert.Equal("warning", HealthRules.Disk(15 * Gb, 100 * Gb, s));
        Assert.Equal("critical", HealthRules.Disk(9 * Gb, 100 * Gb, s));
        Assert.Equal("ok", HealthRules.QueueWait(9 * 60, s));
        Assert.Equal("warning", HealthRules.QueueWait(10 * 60, s));
        Assert.Equal("critical", HealthRules.QueueWait(20 * 60, s));
        Assert.Equal("warning", HealthRules.Certificate(59, s));
    }

    [Fact]
    public void QueueAndCertificateDefaults()
    {
        var s = new MonitoringSettings();
        Assert.Equal("ok", HealthRules.QueueWait(29 * 60, s));
        Assert.Equal("warning", HealthRules.QueueWait(30 * 60, s));
        Assert.Equal("critical", HealthRules.QueueWait(60 * 60, s));
        Assert.Equal("ok", HealthRules.Certificate(40, s));
        Assert.Equal("warning", HealthRules.Certificate(29, s));
        Assert.Equal("critical", HealthRules.Certificate(6, s));
        Assert.Equal("critical", HealthRules.Certificate(-1, s));
    }

    [Fact]
    public void AiIsAnAlertOnlyWhenSwitchedOnAndNotServing()
    {
        var s = new MonitoringSettings();
        AiCapabilityStatus Cap(AiCapability c, bool up) => new(c, up, "m", "local", up ? "ready" : "failed", up ? null : "exited");
        Assert.Equal("ok", AlertRules.Ai(new AiStatus(false, [Cap(AiCapability.Chat, false)], 0, 0, "normal"), s, "M").Severity);
        Assert.Equal("critical", AlertRules.Ai(new AiStatus(true, [Cap(AiCapability.Chat, false), Cap(AiCapability.Embed, false)], 0, 0, "normal"), s, "M").Severity);
        var chatDown = AlertRules.Ai(new AiStatus(true, [Cap(AiCapability.Chat, false), Cap(AiCapability.Embed, true)], 0, 0, "normal"), s, "M");
        Assert.Equal("warning", chatDown.Severity);
        Assert.Contains("chat", chatDown.Message);
        Assert.Equal(TimeSpan.FromMinutes(s.AiDownMinutes), chatDown.Delay);
        Assert.Equal("ai@M", chatDown.Key);
        Assert.Equal("ok", AlertRules.Ai(new AiStatus(true, [Cap(AiCapability.Chat, true)], 0, 0, "normal"), s, "M").Severity);

        // the web edition brings no model along (no machine): one nobody has connected yet is no fault, one that is and does
        // not answer is
        AiCapabilityStatus Off(AiCapability c) => new(c, false, null, null, "off", null);
        var none = new AiStatus(true, [Off(AiCapability.Chat), Off(AiCapability.Embed)], 0, 0, "normal");
        var web = AlertRules.Ai(none, s, null);
        Assert.Equal(("ai", "ok"), (web.Key, web.Severity));
        Assert.Equal("critical", AlertRules.Ai(none, s, "M").Severity);
        Assert.Equal("critical", AlertRules.Ai(new AiStatus(true, [Cap(AiCapability.Chat, false), Off(AiCapability.Embed)], 0, 0, "normal"), s, null).Severity);
    }

    [Fact]
    public void MemoryPressureAndTheCertificate()
    {
        var s = new MonitoringSettings { MemoryPressureMinutes = 15 };
        var high = new ResourceSnapshot(DateTime.UtcNow, 20, 16000, 900, 94.4, 800, 200, Pressure.High, false, 3);
        var m = AlertRules.Memory(high, s, "M");
        Assert.Equal(("warning", TimeSpan.FromMinutes(15), "memory@M"), (m.Severity, m.Delay, m.Key));
        Assert.Equal("critical", AlertRules.Memory(high with { Pressure = Pressure.Critical }, s, "M").Severity);
        Assert.Equal("ok", AlertRules.Memory(high with { Pressure = Pressure.Normal }, s, "M").Severity);

        var now = DateTime.UtcNow;
        Assert.Equal("ok", AlertRules.Certificate(null, now, s, "M").Severity);
        Assert.Equal("warning", AlertRules.Certificate(now.AddDays(20), now, s, "M").Severity);
        Assert.Equal("critical", AlertRules.Certificate(now.AddDays(-2), now, s, "M").Severity);
        Assert.Equal("critical", AlertRules.Queue("ingest", 3 * 3600, paused: true, s).Severity);
        Assert.Contains("متوقف", AlertRules.Queue("ingest", 3 * 3600, paused: true, s).Message);
        Assert.Equal("ok", AlertRules.Queue("ingest", null, paused: false, s).Severity);
    }

    [Fact]
    public void AJobGivenUpAfterItsTimeLimitIsToldToTheQueueOperators()
    {
        Assert.Equal("ok", AlertRules.Abandoned([], "M").Severity);
        var now = DateTime.UtcNow;
        var a = AlertRules.Abandoned([new Raval.Core.Jobs.AbandonedRun(Guid.NewGuid(), "connector.sync", "system", now.AddHours(-3), now.AddMinutes(-50), "M")], "M");
        Assert.Equal(("warning", "jobs:abandoned@M", Perm.ManageQueue), (a.Severity, a.Key, a.Audience));
        Assert.Contains("connector.sync", a.Message);
        Assert.Contains("دوباره راه‌اندازی", a.Message);
    }

    [Fact]
    public void JobsThatRanOutOfAttemptsAreToldToTheQueueOperatorsWithTheDeadLetterView()
    {
        var none = AlertRules.DeadJobs([]);
        Assert.Equal(("ok", "jobs:dead"), (none.Severity, none.Key));
        var some = AlertRules.DeadJobs([("notify.deliver", 3, 1), ("docs.ingest", 1, 0)]);
        Assert.Equal(("warning", Perm.ManageQueue, "/admin/queue?tab=dead"), (some.Severity, some.Audience, some.Link));
        Assert.Contains("۴ کار", some.Message);
        Assert.Contains("notify.deliver: ۳", some.Message);
        Assert.Contains("کارهای ناموفق", some.Message);
        // many in an hour: something they all need is down
        Assert.Equal("critical", AlertRules.DeadJobs([("notify.deliver", 40, AlertRules.DeadBurst)]).Severity);
        Assert.Equal("warning", AlertRules.DeadJobs([("notify.deliver", 40, AlertRules.DeadBurst - 1)]).Severity);
        // the other rules' notices open the health tab
        Assert.Null(AlertRules.Abandoned([], "M").Link);
    }

    /// <summary>One job died and was told, and waits in the dead-letter view; two hours later a connector's jobs die,
    /// nineteen within the hour (short of a burst): they are told, not taken for the first one going on.</summary>
    [Fact]
    public void JobsThatDieWhileAnotherWaitsInTheDeadLetterViewAreNews()
    {
        var t0 = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var first = AlertRules.DeadJobs([("notify.deliver", 1, 1)], latest: t0.AddSeconds(-20));
        var (state, notice) = AlertPolicy.Decide(null, first.Severity, first.Delay, t0, 12, first.Latest);
        Assert.Equal(AlertNotice.Fire, notice);
        var later = AlertRules.DeadJobs([("connector.sync", 19, 19), ("notify.deliver", 1, 0)], latest: t0.AddHours(2));
        Assert.Equal(("warning", t0.AddHours(2)), (later.Severity, later.Latest));
        Assert.Contains("connector.sync: ۱۹", later.Message);
        (_, notice) = AlertPolicy.Decide(state, later.Severity, later.Delay, t0.AddHours(2).AddMinutes(1), 12, later.Latest);
        Assert.Equal(AlertNotice.Update, notice);
        // none left: nothing to be news of
        Assert.Null(AlertRules.DeadJobs([], latest: t0).Latest);
    }
}

/// <summary>Alerts reach the people who can act on them, once, in the app and by email, and are listed for operators.</summary>
public class HealthAlertTests(TestApp app) : IClassFixture<TestApp>
{
    private Db Db => app.Database.Db;
    private HealthAlertService Alerts => app.Services.GetRequiredService<HealthAlertService>();

    /// <summary>The background round stays out of the way: the tests run the rounds themselves, at times they choose.</summary>
    private async Task Quiet() =>
        await app.Services.GetRequiredService<SettingsService>().Set(new MonitoringSettings { AlertsEnabled = false }, null);

    private async Task<Guid> Operator(string username)
    {
        var id = await app.CreateUser(username);
        await Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @level)",
            new { root = WellKnown.SystemSecurable, id, level = BuiltinLevels.Operator.Id });
        var access = app.Services.GetRequiredService<AccessService>();
        access.InvalidateAcl();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        return id;
    }

    private Task<IEnumerable<(Guid Id, Guid UserId, string Title, string? Body, string? Link)>> Notices(string key) =>
        Db.Query<(Guid, Guid, string, string?, string?)>("""
            select id, user_id, title, body, link from core.notifications where kind = 'system.alert' and data->>'key' = @key order by created_at, id
            """, new { key });

    /// <summary>The signal of the test's lane (the other tests' keys are left alone).</summary>
    private async Task<List<AlertSignal>> Archive(MonitoringSettings s, DateTime now) =>
        (await Alerts.Signals(s, now, default)).Where(x => x.Key == "queue:archive").ToList();

    [DbFact]
    public async Task AStuckLaneIsToldToTheQueueOperatorsOnceThenWorseThenResolved()
    {
        await Quiet();
        var admin = await app.CreateUser("alert_admin", admin: true);
        var op = await Operator("alert_operator");
        var bystander = await app.CreateUser("alert_bystander");
        // a lane no worker serves: nothing takes the job, it only waits
        var job = Guid.CreateVersion7();
        await Db.Exec("insert into core.jobs (id, lane, kind, payload, run_at) values (@job, 'archive', 'test.stuck', '{}', now() - interval '45 minutes')", new { job });
        var s = new MonitoringSettings();
        var now = DateTime.UtcNow;

        var all = await Alerts.Signals(s, now, default);
        Assert.Equal("ok", all.Single(x => x.Key == "queue:engine").Severity);
        var signals = all.Where(x => x.Key == "queue:archive").ToList();
        Assert.Equal("warning", Assert.Single(signals).Severity);
        Assert.Equal(1, await Alerts.Apply(signals, s, now, default));
        // the operators and the system administrators (the other tests' administrators among them), nobody else
        var told = (await Notices("queue:archive")).ToList();
        var people = told.Count;
        Assert.Contains(told, n => n.UserId == admin);
        Assert.Contains(told, n => n.UserId == op);
        Assert.DoesNotContain(told, n => n.UserId == bystander);
        Assert.All(told, n =>
        {
            Assert.StartsWith("هشدار: ", n.Title);
            Assert.Contains("archive", n.Title);
            Assert.Equal("/admin/ops?tab=health", n.Link);
        });
        // and by email: a delivery job per notice (sent as the template «system.alert» and the person's choices allow)
        var ids = told.Select(n => n.Id).ToArray();
        Assert.Equal(ids.Length, await Db.Scalar<long>("select count(*) from core.jobs where kind = 'notify.deliver' and (payload->>'notificationId')::uuid = any(@ids)", new { ids }));

        // the next rounds: the same problem is not told again
        Assert.Equal(0, await Alerts.Apply(await Archive(s, now.AddMinutes(1)), s, now.AddMinutes(1), default));
        Assert.Equal(people, (await Notices("queue:archive")).Count());
        // twice the threshold: worse, told at once
        await Db.Exec("update core.jobs set run_at = now() - interval '2 hours' where id = @job", new { job });
        Assert.Equal(1, await Alerts.Apply(await Archive(s, now.AddMinutes(2)), s, now.AddMinutes(2), default));
        var worse = (await Notices("queue:archive")).Skip(people).ToList();
        Assert.Equal(people, worse.Count);
        Assert.All(worse, n => Assert.StartsWith("بحرانی: ", n.Title));
        // the job is gone: resolved after ten quiet minutes, then the lane is no longer watched
        await Db.Exec("update core.jobs set status = 'cancelled', finished_at = now() where id = @job", new { job });
        Assert.Equal(0, await Alerts.Apply(await Archive(s, now.AddMinutes(3)), s, now.AddMinutes(3), default));
        Assert.Equal(1, await Alerts.Apply(await Archive(s, now.AddMinutes(14)), s, now.AddMinutes(14), default));
        var resolved = (await Notices("queue:archive")).Skip(2 * people).ToList();
        Assert.Equal(people, resolved.Count);
        Assert.All(resolved, n => Assert.StartsWith("رفع شد: ", n.Title));
        Assert.Empty(await Archive(s, now.AddMinutes(15)));

        // the operators' list shows it resolved; people without «سلامت سامانه» do not see it
        var opClient = await app.Login("alert_operator");
        var row = (await opClient.GetJson("/api/admin/alerts"))["items"]!.AsArray().Single(x => x!["key"]!.GetValue<string>() == "queue:archive")!;
        Assert.Equal("ok", row["severity"]!.GetValue<string>());
        Assert.Equal("ok", row["notifiedSeverity"]!.GetValue<string>());
        Assert.Equal(3, row["notices"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.Forbidden, (await (await app.Login("alert_bystander")).GetAsync("/api/admin/alerts")).StatusCode);
    }

    [DbFact]
    public async Task AJobThatRanOutOfAttemptsIsToldOnceAndResolvedWhenDealtWith()
    {
        await Quiet();
        var op = await Operator("dead_operator");
        var job = Guid.CreateVersion7();
        await Db.Exec("""
            insert into core.jobs (id, lane, kind, status, attempts, last_error, finished_at)
            values (@job, 'archive', 'test.dies', 'dead', 5, 'SMTP server down', now())
            """, new { job });
        var s = new MonitoringSettings();
        var now = DateTime.UtcNow;
        async Task<List<AlertSignal>> Dead(DateTime at) => (await Alerts.Signals(s, at, default)).Where(x => x.Key == "jobs:dead").ToList();

        var signal = Assert.Single(await Dead(now));
        Assert.Equal("warning", signal.Severity);
        Assert.Contains("test.dies", signal.Message);
        Assert.Equal(1, await Alerts.Apply([signal], s, now, default));
        var told = (await Notices("jobs:dead")).ToList();
        Assert.Contains(told, n => n.UserId == op);
        Assert.All(told, n => Assert.Equal("/admin/queue?tab=dead", n.Link));
        Assert.Equal(0, await Alerts.Apply(await Dead(now.AddMinutes(1)), s, now.AddMinutes(1), default));

        // run again (or discarded): resolved once it has stayed so
        await Db.Exec("update core.jobs set status = 'queued', attempts = 0, finished_at = null where id = @job", new { job });
        Assert.Equal(0, await Alerts.Apply(await Dead(now.AddMinutes(2)), s, now.AddMinutes(2), default));
        Assert.Equal(1, await Alerts.Apply(await Dead(now.AddMinutes(13)), s, now.AddMinutes(13), default));
        var resolved = (await Notices("jobs:dead")).Skip(told.Count).ToList();
        Assert.Equal(told.Count, resolved.Count);
        Assert.All(resolved, n => Assert.StartsWith("رفع شد: ", n.Title));
        await Db.Exec("update core.jobs set status = 'cancelled', finished_at = now() where id = @job", new { job });
    }

    /// <summary>
    /// The dead-letter alert was told for a job nobody has dealt with yet; then a connector's jobs die, three of them (no
    /// burst): that is news, told — at most once per half hour after the last notice — not "the same problem going on"
    /// until the repeat hours have passed, and the notice names them.
    /// </summary>
    [DbFact]
    public async Task JobsThatDieWhileAnotherWaitsInTheDeadLetterViewAreToldToo()
    {
        await Quiet();
        var op = await Operator("dead_news_operator");
        // the key's state of the other tests is not this test's
        await Db.Exec("delete from core.health_alerts where key = 'jobs:dead'");
        await Db.Exec("""
            insert into core.jobs (id, lane, kind, status, attempts, last_error, finished_at)
            values (gen_random_uuid(), 'archive', 'test.mail', 'dead', 5, 'SMTP server down', now() - interval '1 minute')
            """);
        var s = new MonitoringSettings();
        var now = DateTime.UtcNow;
        async Task<List<AlertSignal>> Dead(DateTime at) => (await Alerts.Signals(s, at, default)).Where(x => x.Key == "jobs:dead").ToList();
        try
        {
            Assert.Equal(1, await Alerts.Apply(await Dead(now), s, now, default));
            var told = (await Notices("jobs:dead")).Count();
            Assert.Equal(0, await Alerts.Apply(await Dead(now.AddMinutes(1)), s, now.AddMinutes(1), default));

            await Db.Exec("""
                insert into core.jobs (id, lane, kind, status, attempts, last_error, finished_at)
                select gen_random_uuid(), 'archive', 'test.core_banking', 'dead', 5, 'connection refused', now() from generate_series(1, 3)
                """);
            var signal = Assert.Single(await Dead(now.AddMinutes(2)));
            Assert.Equal("warning", signal.Severity);
            // half an hour after the last notice at most: a trickle of deaths is not a notice a minute
            Assert.Equal(0, await Alerts.Apply([signal], s, now.AddMinutes(2), default));
            Assert.Equal(1, await Alerts.Apply(await Dead(now.AddMinutes(30)), s, now.AddMinutes(30), default));
            var news = (await Notices("jobs:dead")).Skip(told).ToList();
            Assert.Contains(news, n => n.UserId == op);
            Assert.All(news, n =>
            {
                Assert.StartsWith("هشدار: ", n.Title);
                Assert.Contains("test.core_banking: ۳", n.Body);
            });
            // told: nothing new since
            Assert.Equal(0, await Alerts.Apply(await Dead(now.AddMinutes(61)), s, now.AddMinutes(61), default));
        }
        finally
        {
            await Db.Exec("update core.jobs set status = 'cancelled', finished_at = now() where kind in ('test.mail', 'test.core_banking') and status = 'dead'");
            await Db.Exec("delete from core.health_alerts where key = 'jobs:dead'");
        }
    }

    /// <summary>
    /// An email whose host the outbound guard refuses (a relay on this server that raval.json's outbound.allowLocal does
    /// not name, as after an upgrade) fails for good and its job ends without a retry: the health page's «notifications»
    /// check and the alert notify:email tell it to the system's administrators, quoting the refusal and the entry the host
    /// needs; one delivery that goes resolves it, and the alert's own failing email does not keep re-telling it.
    /// </summary>
    [DbFact]
    public async Task EmailsTheOutboundGuardRefusesAreToldWithTheEntryTheirHostNeeds()
    {
        await Quiet();
        var settings = app.Services.GetRequiredService<SettingsService>();
        var before = await settings.Get<NotificationSettings>();
        var person = await app.CreateUser("notify_refused");
        await app.CreateUser("notify_admin", admin: true);
        var admin = await app.Login("notify_admin");
        await Db.Exec("update iam.users set email = 'notify_refused@bank.local' where id = @person", new { person });
        try
        {
            await settings.Set(new NotificationSettings { EmailEnabled = true, SmtpHost = "169.254.0.25", SmtpPort = 25, FromAddress = "raval@bank.local" }, null);
            var s = new MonitoringSettings();
            var now = DateTime.UtcNow;
            Assert.Equal("ok", (await Alerts.Signals(s, now, default)).Single(x => x.Key == "notify:email").Severity);

            // a notification as every other: delivered through the queue, refused by the guard, its job done (no retry)
            await app.Services.GetRequiredService<Notifier>().Send(Notice.Of(person, "system.test", "اعلان آزمایشی", "متن", "/me"));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (await Db.Scalar<string?>("""
                       select d.status from core.notification_deliveries d join core.notifications n on n.id = d.notification_id
                       where n.user_id = @person and d.channel = 'email'
                       """, new { person }) is null)
            {
                Assert.True(watch.Elapsed < TimeSpan.FromMinutes(1), "the email was not tried within a minute");
                await Task.Delay(200);
            }
            Assert.Equal("failed", await Db.Scalar<string>("""
                select d.status from core.notification_deliveries d join core.notifications n on n.id = d.notification_id where n.user_id = @person
                """, new { person }));

            var signal = (await Alerts.Signals(s, now, default)).Single(x => x.Key == "notify:email");
            Assert.Equal("warning", signal.Severity);
            Assert.Contains("outbound.allowLocal", signal.Message);
            Assert.Contains("«169.254.0.25:25»", signal.Message);
            Assert.Equal("ok", (await Alerts.Signals(s, now, default)).Single(x => x.Key == "notify:sms").Severity);
            var check = (await admin.GetJson("/api/admin/health"))["checks"]!.AsArray().Single(c => c!.Str("key") == "notifications")!;
            Assert.Equal("warning", check.Str("status"));
            Assert.Contains("«169.254.0.25:25»", check.Str("message"));

            // told after its delay, to the system's administrators, opening the delivery log
            Assert.Equal(0, await Alerts.Apply([signal], s, now, default));
            Assert.Equal(1, await Alerts.Apply([signal], s, now.AddMinutes(16), default));
            var told = (await Notices("notify:email")).ToList();
            Assert.NotEmpty(told);
            Assert.All(told, n =>
            {
                Assert.Equal("هشدار: ارسال ایمیل ناموفق است", n.Title);
                Assert.Contains("«169.254.0.25:25»", n.Body);
                Assert.Equal("/admin/notifications?tab=log", n.Link);
            });
            // the alert's own emails fail too: the problem is the same, not news
            await Db.Exec("update core.notification_deliveries set updated_at = now() where status = 'failed'");
            Assert.Equal(0, await Alerts.Apply((await Alerts.Signals(s, now, default)).Where(x => x.Key == "notify:email").ToList(), s, now.AddMinutes(50), default));

            // one email that goes: resolved after ten quiet minutes
            var went = Guid.NewGuid();
            await Db.Exec("""
                insert into core.notifications (id, user_id, kind, title) values (@went, @person, 'system.test', 'رفت');
                insert into core.notification_deliveries (notification_id, channel, status, target, attempts, sent_at, updated_at)
                values (@went, 'email', 'sent', 'notify_refused@bank.local', 1, now(), now() + interval '1 second');
                """, new { went, person });
            var fine = (await Alerts.Signals(s, now, default)).Where(x => x.Key == "notify:email").ToList();
            Assert.Equal("ok", Assert.Single(fine).Severity);
            Assert.Equal(0, await Alerts.Apply(fine, s, now.AddMinutes(70), default));
            Assert.Equal(1, await Alerts.Apply(fine, s, now.AddMinutes(81), default));
            Assert.StartsWith("رفع شد: ", (await Notices("notify:email")).Last().Title);
        }
        finally
        {
            await settings.Set(before, null);
            await Db.Exec("delete from core.health_alerts where key like 'notify:%'");
        }
    }

    /// <summary>The SMS deliveries of a person, newest last.</summary>
    private Task<IEnumerable<string>> SmsOf(Guid person, string kind) =>
        Db.Query<string>("""
            select d.status from core.notification_deliveries d join core.notifications n on n.id = d.notification_id
            where n.user_id = @person and n.kind = @kind and d.channel = 'sms' order by d.updated_at, d.notification_id
            """, new { person, kind });

    /// <summary>Waits (a minute at most) until the person has <paramref name="count"/> SMS deliveries of the kind, and
    /// returns the newest one's status.</summary>
    private async Task<string> SmsTried(Guid person, string kind, int count)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while ((await SmsOf(person, kind)).Count() < count)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromMinutes(1), $"the SMS ({kind}) was not tried within a minute");
            await Task.Delay(200);
        }
        return (await SmsOf(person, kind)).Last();
    }

    /// <summary>
    /// The step the health check, the alert and the installation guide give for a channel repaired — «ارسال اعلان
    /// آزمایشی» — resolves it: the test goes on every channel that is on, whatever the template (the default one sends no
    /// SMS) and the presser's preferences (none) say, and past the quiet hours; the answer says which channel cannot reach
    /// the presser (no email address). So does a direct test send that goes, and a save of the delivery settings (the
    /// success text, the body …) starts the count again, as one of the gateway's settings does.
    /// </summary>
    [DbFact]
    public async Task AnSmsChannelRepairedIsResolvedByTheTestNotificationADirectTestOrASaveOfItsSettings()
    {
        await Quiet();
        var settings = app.Services.GetRequiredService<SettingsService>();
        var before = await settings.Get<NotificationSettings>();
        var beforeDelivery = await settings.Get<Raval.Modules.Notifications.NotificationDeliverySettings>();
        await using var gateway = new FakeSmsGateway { StatusCode = 400 };
        var person = await app.CreateUser("sms_person");
        var presser = await app.CreateUser("sms_presser", admin: true);
        var admin = await app.Login("sms_presser");
        await Db.Exec("""
            update iam.users set mobile = '09120000001' where id = @person;
            update iam.users set mobile = '09120000002', email = null where id = @presser;
            insert into core.notification_prefs (user_id, kind, email, sms) values (@presser, '*', true, false) on conflict (user_id, kind) do update set sms = false;
            insert into core.notification_templates (kind, name, email, sms, mandatory) values ('test.sms_kind', 'پیامک آزمون', false, true, true)
            on conflict (kind) do update set email = false, sms = true, mandatory = true;
            """, new { person, presser });
        var notifier = app.Services.GetRequiredService<Notifier>();
        var s = new MonitoringSettings();
        async Task<AlertSignal> Sms() => (await Alerts.Signals(s, DateTime.UtcNow, default)).Single(x => x.Key == "notify:sms");
        async Task Fails(int count)
        {
            gateway.StatusCode = 400;
            await notifier.Send(Notice.Of(person, "test.sms_kind", "پیامک آزمون", "متن", "/me"));
            Assert.Equal("failed", await SmsTried(person, "test.sms_kind", count));
            Assert.Equal("warning", (await Sms()).Severity);
            gateway.StatusCode = 200;
        }
        try
        {
            // the quiet hours are now: an SMS that is not mandatory waits
            var tehran = Raval.Core.Persian.Jalali.ToTehran(DateTime.UtcNow);
            await settings.Set(new Raval.Modules.Notifications.NotificationDeliverySettings
            {
                SmsQuietStart = tehran.AddHours(-1).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                SmsQuietEnd = tehran.AddHours(2).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            }, null);
            await settings.Set(new NotificationSettings
            {
                EmailEnabled = true, SmtpHost = "127.0.0.1", SmtpPort = 25, FromAddress = "raval@bank.local",
                SmsEnabled = true, SmsUrlTemplate = $"http://127.0.0.1:{gateway.Port}/send?to={{mobile}}&text={{text}}", SmsMethod = "GET",
            }, null);

            // the gateway refuses (a 4xx fails for good): told, with the step that resolves it
            await Fails(1);
            var told = (await Sms()).Message;
            Assert.Contains("«ارسال اعلان آزمایشی»", told);
            Assert.Contains("«ارسال مستقیم به یک نشانی»", told);
            Assert.Contains("نخستین پیامکی که برود این هشدار را برطرف می‌کند", told);

            // repaired (no setting saved), and the step taken: the test goes by SMS, and says why no email goes
            var answer = await admin.PostJson("/api/admin/notifications/test-me", new { });
            Assert.False(answer["complete"]!.GetValue<bool>());
            Assert.Contains("پیامک آن به «09120000002» می‌رود", answer.Str("message"));
            Assert.Contains("نشانی ایمیلی در نمایهٔ شما نیست", answer.Str("message"));
            Assert.Equal("sent", await SmsTried(presser, "system.test", 1));
            Assert.Contains(gateway.Requests, r => r.RequestLine.Contains("09120000002"));
            Assert.Equal("ok", (await Sms()).Severity);

            // failing again: a direct test that goes resolves it too
            await Fails(2);
            var direct = await admin.PostJson("/api/admin/notifications/test", new { channel = "sms", to = "09120000003" });
            Assert.True(direct["ok"]!.GetValue<bool>());
            Assert.Equal("ok", (await Sms()).Severity);

            // and a save of the delivery settings starts the count again
            await Fails(3);
            await settings.Update<Raval.Modules.Notifications.NotificationDeliverySettings>(d => d.SmsSuccessText = "OK", null);
            Assert.Equal("ok", (await Sms()).Severity);
        }
        finally
        {
            await settings.Set(before, null);
            await settings.Set(beforeDelivery, null);
            await Db.Exec("delete from core.notification_templates where kind = 'test.sms_kind'; delete from core.health_alerts where key like 'notify:%'");
        }
    }

    /// <summary>
    /// A save of the notification settings starts a channel's count again only when it changed one of that channel's own
    /// settings: a save that changes nothing, or only the other channel's (the email footer, the SMTP port) or the quiet
    /// hours, leaves the SMS channel's failures told — no SMS went and the cause is still there, so it is not resolved —,
    /// and an SMS setting changed in either section starts it again.
    /// </summary>
    [DbFact]
    public async Task OnlyASaveOfAChannelsOwnSettingsStartsItsCountAgain()
    {
        await Quiet();
        var settings = app.Services.GetRequiredService<SettingsService>();
        var before = await settings.Get<NotificationSettings>();
        var beforeDelivery = await settings.Get<Raval.Modules.Notifications.NotificationDeliverySettings>();
        var person = await app.CreateUser("sms_saves");
        var s = new MonitoringSettings();
        async Task<AlertSignal> Sms() => (await Alerts.Signals(s, DateTime.UtcNow, default)).Single(x => x.Key == "notify:sms");
        async Task Fails() => await Db.Exec("""
            with n as (insert into core.notifications (id, user_id, kind, title) values (gen_random_uuid(), @person, 'test.sms_saves', 'نرفت') returning id)
            insert into core.notification_deliveries (notification_id, channel, status, target, attempts, last_error, updated_at)
            select id, 'sms', 'failed', '0912', 1, 'درگاه پیامک کلید را نپذیرفت (401).', clock_timestamp() from n
            """, new { person });
        async Task StillTold(string after)
        {
            var sms = await Sms();
            Assert.True(sms.Severity == "warning", $"after {after}: {sms.Severity} — {sms.Message}");
        }
        try
        {
            await settings.Set(new NotificationSettings
            {
                EmailEnabled = true, SmtpHost = "127.0.0.1", SmtpPort = 25, FromAddress = "raval@bank.local",
                SmsEnabled = true, SmsUrlTemplate = $"http://127.0.0.1:9/send?to={{mobile}}&text={{text}}&k={Guid.NewGuid():N}", SmsMethod = "GET",
            }, null);
            await Fails();
            await StillTold("the failure");

            // nothing of the SMS channel changed: still told
            await settings.Update<Raval.Modules.Notifications.NotificationDeliverySettings>(d => d.EmailFooter = "بانک نمونه " + Guid.NewGuid().ToString("N")[..6], null);
            await StillTold("a save of the email footer");
            await settings.Update<NotificationSettings>(_ => { }, null);
            await StillTold("a save that changes nothing");
            await settings.Update<NotificationSettings>(n => n.SmtpPort = 587, null);
            await StillTold("a save of the SMTP port");
            await settings.Update<Raval.Modules.Notifications.NotificationDeliverySettings>(d => d.SmsQuietStart = "23:30", null);
            await StillTold("a save of the quiet hours");

            // an SMS setting changed, in either section, starts the count again
            await settings.Update<Raval.Modules.Notifications.NotificationDeliverySettings>(d => d.SmsSuccessText = "OK", null);
            Assert.Equal("ok", (await Sms()).Severity);
            await Fails();
            await StillTold("the next failure");
            await settings.Update<NotificationSettings>(n => n.SmsApiKey = "کلید تازه", null);
            Assert.Equal("ok", (await Sms()).Severity);
        }
        finally
        {
            await settings.Set(before, null);
            await settings.Set(beforeDelivery, null);
            await Db.Exec("delete from core.notifications where user_id = @person; delete from core.health_alerts where key like 'notify:%'", new { person });
        }
    }

    /// <summary>
    /// A day of failures at a bank's volume is not read whole on every round of every server: the count stops past
    /// <see cref="DeliveryHealth.CountCap"/> («بیش از ۱۰۰۰»), the newest error (the latest, and of two at one moment the
    /// one written last) is read apart, and each read is a short range of the channel's entries of its index.
    /// </summary>
    [DbFact]
    public async Task ADayOfFailuresIsCountedUpToItsCapAndReadFromItsIndex()
    {
        await Quiet();
        var settings = app.Services.GetRequiredService<SettingsService>();
        var before = await settings.Get<NotificationSettings>();
        var person = await app.CreateUser("sms_load");
        try
        {
            await settings.Set(new NotificationSettings { SmsEnabled = true, SmsUrlTemplate = "http://127.0.0.1:9/send?to={mobile}&text={text}" }, null);
            // a busy day: deliveries that went by email, then 1 200 SMS that failed, each at its own moment
            await Db.Exec("""
                insert into core.notifications (id, user_id, kind, title) select gen_random_uuid(), @person, 'test.load', 'رفت' from generate_series(1, 20000);
                insert into core.notification_deliveries (notification_id, channel, status, target, attempts, sent_at, updated_at)
                select id, 'email', 'sent', 'a@bank.local', 1, now() - interval '2 hours', now() - interval '2 hours' from core.notifications where user_id = @person;
                insert into core.notifications (id, user_id, kind, title) select gen_random_uuid(), @person, 'test.load_sms', 'نرفت' from generate_series(1, 1200);
                """, new { person });
            await Db.Exec("""
                insert into core.notification_deliveries (notification_id, channel, status, target, attempts, last_error, updated_at)
                select id, 'sms', 'failed', '0912', 1, 'خطای پیشین', clock_timestamp() from core.notifications where user_id = @person and kind = 'test.load_sms'
                """, new { person });
            Guid smaller = Guid.Parse("00000000-0000-0000-0000-00000000000a"), larger = Guid.Parse("ffffffff-ffff-ffff-ffff-fffffffffff0");
            await Db.Exec("""
                insert into core.notifications (id, user_id, kind, title) values (@smaller, @person, 'test.load_sms', 'نرفت'), (@larger, @person, 'test.load_sms', 'نرفت');
                insert into core.notification_deliveries (notification_id, channel, status, target, attempts, last_error, updated_at)
                values (@smaller, 'sms', 'failed', '0912', 1, 'خطای هم‌زمان', now()), (@larger, 'sms', 'failed', '0912', 1, 'خطای تازه‌ترین', now());
                analyze core.notification_deliveries;
                """, new { person, smaller, larger });

            // counted up to one past the cap, not every failure of the day
            var health = (await DeliveryHealth.Of(Db, await settings.Get<NotificationSettings>(), null, default)).Single(c => c.Channel == "sms");
            Assert.Equal(DeliveryHealth.CountCap + 1, health.Failed);
            var sms = (await Alerts.Signals(new MonitoringSettings(), DateTime.UtcNow, default)).Single(x => x.Key == "notify:sms");
            Assert.Equal("warning", sms.Severity);
            Assert.Contains("بیش از ۱۰۰۰ پیامک فرستاده نشد", sms.Message);
            Assert.Contains("آخرین خطا: خطای تازه‌ترین", sms.Message);

            // each read of the channel's deliveries walks its index in order (no bitmap of the whole range, no sort)
            var plan = JsonNode.Parse(await Db.Scalar<string>("explain (format json) " + DeliveryHealth.FailingSql, DeliveryHealth.Args("sms")) ?? "[]")!;
            var nodes = new List<JsonObject>();
            void Walk(JsonNode? n)
            {
                if (n is not JsonObject o) return;
                nodes.Add(o);
                foreach (var child in o["Plans"]?.AsArray() ?? []) Walk(child);
            }
            Walk(plan[0]!["Plan"]);
            var deliveries = nodes.Where(n => n["Relation Name"]?.GetValue<string>() == "notification_deliveries").ToList();
            Assert.NotEmpty(deliveries);
            Assert.All(deliveries, n => Assert.Equal("notification_deliveries_channel_idx", n["Index Name"]?.GetValue<string>()));
        }
        finally
        {
            await settings.Set(before, null);
            await Db.Exec("delete from core.notifications where user_id = @person; delete from core.health_alerts where key like 'notify:%'", new { person });
        }
    }

    [DbFact]
    public async Task ServersCheckingTheSameProblemAtOnceSendOneNotice()
    {
        await Quiet();
        await app.CreateUser("race_admin", admin: true);
        var signal = new AlertSignal("queue:race", "queue", "critical", "صف کارهای race پیش نمی‌رود", "آزمایش", Perm.ManageQueue);
        var s = new MonitoringSettings();
        var now = DateTime.UtcNow;
        var sent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Alerts.Apply([signal], s, now, default))));
        Assert.Equal(1, sent.Sum());
        Assert.Equal(1, await Db.Scalar<int>("select notices from core.health_alerts where key = 'queue:race'"));
    }

    [DbFact]
    public async Task WithEmailOffAlertsStayInTheApp()
    {
        await Quiet();
        await app.CreateUser("inapp_admin", admin: true);
        var s = new MonitoringSettings { AlertEmail = false };
        var signal = new AlertSignal("disk:data@TEST", "disk", "warning", "فضای دیسک داده‌ها رو به پایان است", "آزمایش", Perm.ManageSystem);
        Assert.Equal(1, await Alerts.Apply([signal], s, DateTime.UtcNow, default));
        var ids = (await Notices("disk:data@TEST")).Select(n => n.Id).ToArray();
        Assert.NotEmpty(ids);
        Assert.Equal(0, await Db.Scalar<long>("select count(*) from core.jobs where kind = 'notify.deliver' and (payload->>'notificationId')::uuid = any(@ids)", new { ids }));
    }

    [DbFact]
    public async Task TheMonitoringSettingsAreValidated()
    {
        await app.CreateUser("mon_admin", admin: true);
        var admin = await app.Login("mon_admin");
        var current = (await admin.GetJson("/api/admin/settings/monitoring")).AsObject();
        Assert.Equal(12, current["repeatHours"]!.GetValue<int>());
        current["repeatHours"] = 0;
        current["diskWarnPercent"] = 80;
        var refused = await admin.PutAsJsonAsync("/api/admin/settings/monitoring", current);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var errors = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["errors"]!;
        Assert.NotNull(errors["repeatHours"]);
        Assert.NotNull(errors["diskWarnPercent"]);
        current["repeatHours"] = 24;
        current["diskWarnPercent"] = 15;
        current["alertsEnabled"] = false;
        Assert.Equal(24, (await admin.PutJson("/api/admin/settings/monitoring", current))["repeatHours"]!.GetValue<int>());
    }
}

/// <summary>Metrics for monitoring tools: signed in with «سلامت سامانه» (an API token of a service account in practice).</summary>
public class MetricsTests(TestApp app) : IClassFixture<TestApp>
{
    private static readonly Regex Sample = new(@"^[a-zA-Z_:][a-zA-Z0-9_:]*(\{([a-zA-Z_][a-zA-Z0-9_]*=""([^""\\]|\\.)*"",?)*\})? (-?[0-9.]+([eE][+-]?[0-9]+)?|NaN|[+-]Inf)$");

    [DbFact]
    public async Task MetricsAreForSystemHealthInThePrometheusFormat()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client().GetAsync("/api/admin/metrics")).StatusCode);
        await app.CreateUser("metrics_plain");
        Assert.Equal(HttpStatusCode.Forbidden, (await (await app.Login("metrics_plain")).GetAsync("/api/admin/metrics")).StatusCode);

        await app.CreateUser("metrics_admin", admin: true);
        var admin = await app.Login("metrics_admin");
        var r = await admin.GetAsync("/api/admin/metrics");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("text/plain", r.Content.Headers.ContentType!.MediaType);
        Assert.Contains(r.Content.Headers.ContentType.Parameters, p => p.Name == "version" && p.Value == "0.0.4");
        var text = await r.Content.ReadAsStringAsync();
        Assert.Contains("# TYPE raval_database_up gauge\n", text);
        Assert.Contains("\nraval_database_up 1\n", text);
        Assert.Contains("raval_jobs{lane=\"engine\",status=\"queued\"} ", text);
        Assert.Contains("raval_jobs_oldest_due_seconds{lane=\"ingest\"} ", text);
        Assert.Contains("raval_disk_free_bytes{folder=\"data\"} ", text);
        Assert.Contains("# TYPE raval_jobs_finished_total counter\n", text);
        Assert.Contains("raval_alerts_open{severity=\"critical\"} 0\n", text);
        Assert.Matches("raval_info\\{version=\"[^\"]+\",machine=\"[^\"]+\",tier=\"[a-z]+\"\\} 1\n", text);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith('#')))
            Assert.Matches(Sample, line);
        // every family in one group, its HELP and TYPE first (the format says so; OpenMetrics readers refuse it otherwise)
        var family = "";
        var families = new List<string>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("# TYPE "))
            {
                family = line.Split(' ')[2];
                Assert.DoesNotContain(family, families);
                families.Add(family);
            }
            else if (!line.StartsWith('#'))
                Assert.Equal(family, line[..line.IndexOfAny(['{', ' '])]);
        }
        Assert.Contains("raval_jobs_due", families);

        // a monitoring tool reads them with a service account's API token (read-only, administration area): the account holds
        // «سلامت سامانه» and nothing else, and no administrator holds a token of their own
        var svc = await admin.PostJson("/api/admin/users", new { username = "svc.prometheus", displayName = "پایش", isService = true });
        var svcId = Guid.Parse(svc["id"]!.GetValue<string>());
        var level = Guid.CreateVersion7();
        await app.Database.Db.Exec("insert into iam.permission_levels (id, code, name, permissions, scope, sort) values (@level, 'metrics_reader', 'خوانندهٔ سنجه‌ها', @p, 'global', 910)",
            new { level, p = (long)Perm.ViewSystemHealth });
        await app.Database.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @svcId, @level)",
            new { root = WellKnown.SystemSecurable, svcId, level });
        app.App.Services.GetRequiredService<AccessService>().InvalidateSecurables();
        var created = await admin.PostJson("/api/admin/api-tokens", new { name = "Prometheus", userId = svcId, scopes = new[] { "read", "admin" } });
        var tool = app.App.GetTestClient();
        tool.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created["token"]!.GetValue<string>());
        var scraped = await tool.GetAsync("/api/admin/metrics");
        Assert.Equal(HttpStatusCode.OK, scraped.StatusCode);
        Assert.Contains("raval_database_up 1", await scraped.Content.ReadAsStringAsync());
    }

    [Fact]
    public void LabelValuesAndNumbersAreWrittenAsTheFormatSays()
    {
        var w = new PrometheusWriter()
            .Gauge("x_value", "Help with \\ and\nline.", 1.5, ("a", "q\"uo\\te\nnl"))
            .Gauge("x_value", "ignored second help", double.NaN, ("a", "b"))
            .Counter("x_total", "c", 3);
        Assert.Equal("# HELP x_value Help with \\\\ and\\nline.\n# TYPE x_value gauge\nx_value{a=\"q\\\"uo\\\\te\\nnl\"} 1.5\nx_value{a=\"b\"} NaN\n"
            + "# HELP x_total c\n# TYPE x_total counter\nx_total 3\n", w.ToString());
        Assert.Throws<ArgumentException>(() => new PrometheusWriter().Gauge("bad-name", "h", 1));
        Assert.Equal("+Inf", PrometheusWriter.Number(double.PositiveInfinity));
        Assert.Equal("1E-07", PrometheusWriter.Number(1e-7));
    }

    /// <summary>Samples written lane by lane (each lane's metrics in turn) still come out family by family: all lines of
    /// a metric in one group after its HELP and TYPE, the families in the order they first came.</summary>
    [Fact]
    public void EachFamilyIsWrittenInOneGroupWhateverTheOrderOfItsSamples()
    {
        var w = new PrometheusWriter();
        foreach (var lane in new[] { "engine", "ai" })
        {
            w.Gauge("x_jobs", "Jobs.", 1, ("lane", lane));
            w.Gauge("x_due", "Due.", 2, ("lane", lane));
            w.Counter("x_done_total", "Done.", 3, ("lane", lane));
        }
        w.Gauge("x_jobs", "Jobs.", 4, ("lane", "notify"));
        Assert.Equal("# HELP x_jobs Jobs.\n# TYPE x_jobs gauge\nx_jobs{lane=\"engine\"} 1\nx_jobs{lane=\"ai\"} 1\nx_jobs{lane=\"notify\"} 4\n"
            + "# HELP x_due Due.\n# TYPE x_due gauge\nx_due{lane=\"engine\"} 2\nx_due{lane=\"ai\"} 2\n"
            + "# HELP x_done_total Done.\n# TYPE x_done_total counter\nx_done_total{lane=\"engine\"} 3\nx_done_total{lane=\"ai\"} 3\n", w.ToString());
        // one family has one type
        Assert.Throws<ArgumentException>(() => w.Counter("x_jobs", "Jobs.", 5));
    }
}
