using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Modules.Analytics;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

/// <summary>The long jobs of the reports go on from where a run of theirs stopped: a run has a limit (three minutes in the
/// web edition), a server may end in the middle of one, and a model may be busy.</summary>
public class JobStepsTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;
    private Db Db => fx.App.Database.Db;

    /// <summary>People who read the loans and may take them away, in the order of their ids.</summary>
    private async Task<Guid[]> Readers(string name, int count)
    {
        var people = new Guid[count];
        for (var i = 0; i < count; i++) people[i] = await fx.App.CreateUser($"rpt_{name}{i}", orgUnitId: S.UnitTehran);
        await Db.Exec("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
            select gen_random_uuid(), s, 'user', p, @read from unnest(@people) p, unnest(@on) s
            """, new { people, on = new[] { S.WorkspaceSec, S.FormSec }, read = BuiltinLevels.ReadLevel.Id });
        var access = fx.App.Services.GetRequiredService<AccessService>();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        return people;
    }

    /// <summary>A report sent to them every day, its time a minute ago and no job of it in the queue.</summary>
    private async Task<(Guid Id, DateTime At)> DueSchedule(string title, IEnumerable<Guid> people)
    {
        var analyst = await fx.Client("rpt_analyst");
        var report = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title,
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } },
        }))["id"]!.ToString();
        var id = (await analyst.PostJson($"/api/reports/{report}/schedules", new
        {
            schedule = new { every = "day", at = "07:00" }, recipients = people.Select(p => new { type = "user", id = p }).ToArray(),
        }))["id"]!.GetValue<Guid>();
        await Db.Exec("delete from core.jobs where kind = @kind and payload->>'scheduleId' = @id", new { kind = ScheduleRunJob.KindName, id = id.ToString() });
        return (id, await Db.Scalar<DateTime>("update rpt.schedules set next_run_at = date_trunc('second', now()) - interval '1 minute' where id = @id returning next_run_at", new { id }));
    }

    /// <summary>One run of the delivery. What it keeps with each person it serves goes to <paramref name="keep"/>, which may
    /// refuse it as a broken connection would.</summary>
    private async Task<JobOutcome> Run(JsonObject payload, Action<JsonObject>? keep = null, int attempt = 1, TimeSpan? turn = null, bool outOfTime = false, CancellationToken ct = default)
    {
        using var scope = fx.App.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<ScheduleRunJob>();
        if (turn is { } t) job.Turn = t;
        return await job.Handle(new JobContext
        {
            Id = Guid.NewGuid(), Kind = ScheduleRunJob.KindName, Lane = Lanes.Reports, Payload = payload, Attempt = attempt, MaxAttempts = 3, Services = scope.ServiceProvider,
            StateWriter = (_, state) =>
            {
                if (state["after"] is not null) keep?.Invoke((JsonObject)state.DeepClone());
                return Task.CompletedTask;
            },
            TimeUp = () => outOfTime,
        }, ct);
    }

    private static JsonObject Payload((Guid Id, DateTime At) schedule) => new() { ["scheduleId"] = schedule.Id, ["runAt"] = schedule.At };

    /// <summary>A payload as the database gives it back.</summary>
    private static JsonObject Read(JsonObject? payload) => JsonNode.Parse(payload!.ToJsonString())!.AsObject();

    /// <summary>How often each of them was sent the report: the notifications, and the exports the audit log lists.</summary>
    private async Task<(List<long> Sent, List<long> Audited)> Deliveries(Guid schedule, Guid[] people)
    {
        var sent = await Db.Query<long>("""
            select count(n.id) from unnest(@people) with ordinality p(id, i) left join core.notifications n on n.user_id = p.id and n.kind = 'report.scheduled'
            group by p.i order by p.i
            """, new { people });
        var audited = await Db.Query<long>("""
            select count(a.id) from unnest(@people) with ordinality p(id, i) left join core.audit_log a on a.actor_id = p.id and a.action = 'report.exported' and a.details->>'schedule' = @schedule
            group by p.i order by p.i
            """, new { people, schedule = schedule.ToString() });
        return (sent.ToList(), audited.ToList());
    }

    private sealed record State(string? Status, string? Error, DateTime Next, long Queued);

    private async Task<State> After(Guid schedule) =>
        (await Db.One<State>("""
            select last_status as status, last_error as error, next_run_at as next,
              (select count(*) from core.jobs j where j.kind = @kind and j.status = 'queued' and j.payload->>'scheduleId' = s.id::text and j.run_at = s.next_run_at) as queued
            from rpt.schedules s where id = @schedule
            """, new { kind = ScheduleRunJob.KindName, schedule }))!;

    [DbFact]
    public async Task ADeliveryCutInTheMiddleReachesEveryoneOnce()
    {
        var people = await Readers("cut", 3);
        var schedule = await DueSchedule("وام‌ها برای سه نفر", people);
        JsonObject? kept = null;
        // the connection breaks in the transaction of the second person's delivery
        await Assert.ThrowsAsync<IOException>(() => Run(Payload(schedule), state => kept = kept is null ? state : throw new IOException("the connection is gone")));
        var half = await Deliveries(schedule.Id, people);
        Assert.Equal([1, 0, 0], half.Sent);
        Assert.Equal([1, 0, 0], half.Audited);
        Assert.Equal(schedule.At, (await After(schedule.Id)).Next); // (the job will try again: the schedule is as it was)

        // the next attempt goes on with the second, and says what both did
        var outcome = await Run(kept!, attempt: 2);
        Assert.Equal((JobOutcomeKind.Done, 3, 0), (outcome.Kind, outcome.Result!["sent"]!.GetValue<int>(), outcome.Result["skipped"]!.GetValue<int>()));
        var all = await Deliveries(schedule.Id, people);
        Assert.Equal([1, 1, 1], all.Sent);
        Assert.Equal([1, 1, 1], all.Audited);
        var after = await After(schedule.Id);
        Assert.Equal(("ok", null, 1), (after.Status, after.Error, after.Queued));
        Assert.True(after.Next > DateTime.UtcNow);
    }

    [DbFact]
    public async Task ManyRecipientsAreServedOverAsManyRunsAsItTakes()
    {
        var people = await Readers("many", 4);
        var schedule = await DueSchedule("وام‌ها برای چند نفر", people.Append(S.Nobody)); // (one of them may not see it)
        var (runs, payload, outcome) = (0, Payload(schedule), JobOutcome.Done());
        for (; runs < 10; runs++)
        {
            outcome = await Run(payload, turn: TimeSpan.Zero);
            if (outcome.Kind != JobOutcomeKind.Continue) break;
            payload = Read(outcome.Payload);
        }
        // each run serves one at least, however long it took
        Assert.Equal(4, runs);
        Assert.Equal((4, 1), (outcome.Result!["sent"]!.GetValue<int>(), outcome.Result["skipped"]!.GetValue<int>()));
        Assert.Equal([1, 1, 1, 1], (await Deliveries(schedule.Id, people)).Sent);
        var after = await After(schedule.Id);
        Assert.Equal(("ok", 1), (after.Status, after.Queued));
        Assert.Contains("۱ گیرنده", after.Error);
    }

    [DbFact]
    public async Task AScheduleWhoseDeliveryKeepsFailingSaysSoAndGoesOnToItsNextTime()
    {
        var people = await Readers("fail", 1);
        var schedule = await DueSchedule("وام‌ها، ناتمام", people);
        static void Broken(JsonObject _) => throw new IOException("the connection is gone");
        // a first failure is not the last word, nor is the server's end during the last attempt (the job runs again)
        await Assert.ThrowsAsync<IOException>(() => Run(Payload(schedule), Broken));
        Assert.Equal(new State(null, null, schedule.At, 0), await After(schedule.Id));
        using var stop = new CancellationTokenSource();
        void Cut(JsonObject _)
        {
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
        }
        await Assert.ThrowsAsync<OperationCanceledException>(() => Run(Payload(schedule), Cut, attempt: 3, ct: stop.Token));
        Assert.Equal(new State(null, null, schedule.At, 0), await After(schedule.Id));

        // the last attempt fails: left due, it would be queued anew every quarter of an hour
        await Assert.ThrowsAsync<IOException>(() => Run(Payload(schedule), Broken, attempt: 3));
        async Task GaveUp()
        {
            var after = await After(schedule.Id);
            Assert.Equal(("failed", 1), (after.Status, after.Queued));
            Assert.Contains("«صف کارها»", after.Error);
            Assert.True(after.Next > DateTime.UtcNow);
        }
        await GaveUp();
        Assert.Equal([0], (await Deliveries(schedule.Id, people)).Sent);

        // or it is cut by its time limit
        var slow = await DueSchedule("وام‌ها، کند", people);
        schedule = slow;
        using var limit = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => Run(Payload(slow), _ =>
        {
            limit.Cancel();
            limit.Token.ThrowIfCancellationRequested();
        }, attempt: 3, outOfTime: true, ct: limit.Token));
        await GaveUp();
    }

    [DbFact]
    public async Task ADeliveryUnderWayGoesOnThoughItsScheduleIsSavedMeanwhile()
    {
        var people = await Readers("edit", 3);
        var schedule = await DueSchedule("وام‌ها، ویرایش‌شده", people);
        var first = await Run(Payload(schedule), turn: TimeSpan.Zero);
        Assert.Equal(JobOutcomeKind.Continue, first.Kind);
        await (await fx.Client("rpt_analyst")).PutJson($"/api/reports/schedules/{schedule.Id}", new
        {
            title = "عنوان تازه", schedule = new { every = "day", at = "08:00" }, recipients = people.Select(p => new { type = "user", id = p }).ToArray(),
        });
        var saved = await After(schedule.Id);
        Assert.Equal(1, saved.Queued);
        // the others still get it, and the schedule keeps the time it was given, with the one run of it
        Assert.Equal(3, (await Run(Read(first.Payload))).Result!["sent"]!.GetValue<int>());
        Assert.Equal([1, 1, 1], (await Deliveries(schedule.Id, people)).Sent);
        Assert.Equal(saved with { Status = "ok" }, await After(schedule.Id));

        // switched off, it stops; and a run of a time it no longer has never begins
        var off = await DueSchedule("وام‌ها، خاموش‌شده", people);
        first = await Run(Payload(off), turn: TimeSpan.Zero);
        await Db.Exec("update rpt.schedules set enabled = false where id = @id", new { off.Id });
        Assert.Equal("stale", (await Run(Read(first.Payload))).Result!["skipped"]!.GetValue<string>());
        Assert.Equal("stale", (await Run(Payload(schedule))).Result!["skipped"]!.GetValue<string>());
        Assert.Equal([2, 1, 1], (await Deliveries(schedule.Id, people)).Sent);
    }

    [DbFact]
    public async Task TheRetryOfADeliveryGivenUpServesWhoeverIsLeft()
    {
        var people = await Readers("retry", 3);
        var schedule = await DueSchedule("وام‌ها، تلاش دوباره", people);
        JsonObject? kept = null;
        await Assert.ThrowsAsync<IOException>(() => Run(Payload(schedule), state => kept = kept is null ? state : throw new IOException("the connection is gone"), attempt: 3));
        var gaveUp = await After(schedule.Id);
        Assert.Equal(("failed", 1), (gaveUp.Status, gaveUp.Queued));
        // «تلاش دوباره» in the queue runs the job with what it had kept; the schedule is at its next time already, and stays there
        Assert.Equal(JobOutcomeKind.Done, (await Run(kept!)).Kind);
        Assert.Equal([1, 1, 1], (await Deliveries(schedule.Id, people)).Sent);
        Assert.Equal(gaveUp with { Status = "ok", Error = null }, await After(schedule.Id));
    }

    /// <summary>The round that looks after schedules without a run in the queue.</summary>
    private async Task Look()
    {
        using var scope = fx.App.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ScheduleTickJob>().Handle(new JobContext
        {
            Id = Guid.NewGuid(), Kind = ScheduleTickJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject(), Attempt = 1, MaxAttempts = 3, Services = scope.ServiceProvider,
        }, CancellationToken.None);
    }

    private static object Daily(DateTime at) => new { every = "day", at = Jalali.ToTehran(at).ToString("HH:mm", CultureInfo.InvariantCulture) };
    private static object Monthly => new { every = "month", at = "09:00", jalaliDay = Jalali.Parts(DateTime.UtcNow.AddDays(20)).Day };

    /// <summary>A report sent to them as they chose, its first run waiting in the queue.</summary>
    private async Task<Guid> Scheduled(string title, object schedule, Guid[] people)
    {
        var analyst = await fx.Client("rpt_analyst");
        var report = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title,
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } },
        }))["id"]!.ToString();
        return (await analyst.PostJson($"/api/reports/{report}/schedules", new { schedule, recipients = people.Select(p => new { type = "user", id = p }).ToArray() }))["id"]!.GetValue<Guid>();
    }

    /// <summary>Cancels the run of the schedule's next time, in the queue.</summary>
    private async Task<(Guid Job, DateTime At)> CancelRun(Guid schedule)
    {
        var before = await After(schedule);
        Assert.Equal(1, before.Queued);
        var job = await Db.Scalar<Guid>("select id from core.jobs where kind = @kind and payload->>'scheduleId' = @id and run_at = @at",
            new { kind = ScheduleRunJob.KindName, id = schedule.ToString(), at = before.Next });
        Assert.Equal(1, await fx.App.Services.GetRequiredService<JobQueue>().Cancel(job));
        return (job, before.Next);
    }

    [DbFact]
    public async Task ARunCancelledBeforeItsTimeIsNotQueuedAgainForIt()
    {
        var people = await Readers("early", 1);
        // in half an hour, and in weeks: by then the clean-up has deleted what was cancelled, and the round could not tell it from a
        // run that was lost
        foreach (var (title, schedule, days) in new[] { ("وام‌ها، لغوشده پیش از وقت", Daily(DateTime.UtcNow.AddMinutes(30)), 1), ("وام‌ها، لغوشده هفته‌ها پیش از وقت", Monthly, 29) })
        {
            var id = await Scheduled(title, schedule, people);
            var (job, at) = await CancelRun(id);
            await Look();
            var after = await After(id);
            Assert.Equal(("skipped", 1), (after.Status, after.Queued));
            Assert.InRange((after.Next - at).TotalDays, days, days == 1 ? 1 : 31);
            Assert.Equal("cancelled", await Db.Scalar<string>("select status from core.jobs where id = @job", new { job }));
        }
        Assert.Equal([0], (await Deliveries(Guid.Empty, people)).Sent);
    }

    [DbFact]
    public async Task ARunLeftOfAnEarlierTimeDoesNotStandForTheOneThatWasCancelled()
    {
        var people = await Readers("moved", 1);
        var soon = DateTime.UtcNow.AddMinutes(30);
        foreach (var (title, first, then) in new[] { ("وام‌ها، ماهانه و بعد روزانه", Monthly, Daily(soon)), ("وام‌ها، یک دقیقه دیرتر", Daily(soon), Daily(soon.AddMinutes(1))) })
        {
            var id = await Scheduled(title, first, people);
            var earlier = (await After(id)).Next;
            await (await fx.Client("rpt_analyst")).PutJson($"/api/reports/schedules/{id}", new { schedule = then, recipients = people.Select(p => new { type = "user", id = p }).ToArray() });
            // the run of the earlier time stays in the queue, and delivers nothing when it comes
            Assert.Equal("stale", (await Run(Payload((id, earlier)))).Result!["skipped"]!.ToString());
            var (_, at) = await CancelRun(id);
            await Look();
            var after = await After(id);
            Assert.Equal(("skipped", at.AddDays(1), 1), (after.Status, after.Next, after.Queued));
            // and where nothing is missing the round changes nothing
            await Look();
            Assert.Equal(after, await After(id));
        }
        Assert.Equal([0], (await Deliveries(Guid.Empty, people)).Sent);
    }

    [DbFact]
    public async Task ARunCancelledOrDeadWithItsServerIsNotBegunAnewAndItsRetryServesWhoeverIsLeft()
    {
        foreach (var (status, says, served) in new[] { ("cancelled", "skipped", 1), ("dead", "failed", 1), ("dead", "failed", 0) })
        {
            var people = await Readers($"{status}{served}", 2);
            var schedule = await DueSchedule($"وام‌ها، {status} {served}", people);
            var payload = Payload(schedule);
            if (served > 0) payload = Read((await Run(payload, turn: TimeSpan.Zero)).Payload);
            var job = await Db.Scalar<Guid>("""
                insert into core.jobs (id, lane, kind, payload, run_at, dedupe_key, max_attempts, attempts, status, finished_at)
                values (gen_random_uuid(), @lane, @kind, @payload, @at, @key, 3, 3, @status, now()) returning id
                """, new { lane = Lanes.Reports, kind = ScheduleRunJob.KindName, payload = new Jsonb(payload), at = schedule.At, key = $"rpt-schedule:{schedule.Id}:{schedule.At.Ticks}", status });
            // the round that queues lost runs again does not queue this one: the schedule goes on to its next time
            await Look();
            await Look();
            var after = await After(schedule.Id);
            Assert.Equal((says, 1), (after.Status, after.Queued));
            Assert.Contains("«صف کارها»", after.Error);
            Assert.True(after.Next > DateTime.UtcNow);
            Assert.Equal([served, 0], (await Deliveries(schedule.Id, people)).Sent);

            Assert.Equal(1, await fx.App.Services.GetRequiredService<JobQueue>().Retry(job));
            for (var i = 0; i < 300 && await Db.Scalar<string>("select status from core.jobs where id = @job", new { job }) is not "done"; i++) await Task.Delay(100);
            Assert.Equal([1, 1], (await Deliveries(schedule.Id, people)).Sent);
            Assert.Equal(after with { Status = "ok", Error = null }, await After(schedule.Id));
        }
    }

    [DbFact]
    public async Task TheInsightsAreThereThoughNoModelAnswersAndTheAdviceComesInStepsOfItsOwn()
    {
        async Task<JobOutcome> Insights(JsonObject payload, TimeSpan? turn = null)
        {
            using var scope = fx.App.Services.CreateScope();
            var job = scope.ServiceProvider.GetRequiredService<InsightsJob>();
            if (turn is { } t) job.Turn = t;
            return await job.Handle(new JobContext
            {
                Id = Guid.NewGuid(), Kind = InsightsJob.KindName, Lane = Lanes.Reports, Payload = payload, Attempt = 1, MaxAttempts = 3, Services = scope.ServiceProvider,
            }, CancellationToken.None);
        }
        async Task<List<string>> Kinds() => (await Db.Query<string>("select distinct kind from rpt.insights order by kind")).ToList();
        int Asked() => fx.App.Ai.Requests.ToArray().Count(r => r.JsonSchema?.ToJsonString().Contains("recommendations") == true);
        try
        {
            fx.App.Ai.Responder = _ => throw new AiBusyException(30);
            var busy = await Insights(new JsonObject());
            Assert.Equal(JobOutcomeKind.Done, busy.Kind);
            var found = busy.Result!["insights"]!.GetValue<int>();
            Assert.True(found > 0);
            Assert.Contains("sla_risk", await Kinds());
            Assert.DoesNotContain("recommendation", await Kinds());

            // the numbers took the whole turn: the advice is another run's, which makes nothing anew
            fx.App.Ai.Responder = _ => """{"recommendations":[{"title":"بازتقسیم کارهای باز","body":"کارهای از موعد گذشته را بین همکاران پخش کنید."}]}""";
            var asked = Asked();
            var first = await Insights(new JsonObject(), TimeSpan.Zero);
            Assert.Equal((JobOutcomeKind.Continue, asked), (first.Kind, Asked()));
            var payload = JsonNode.Parse(first.Payload!.ToJsonString())!.AsObject();
            var processes = payload["advise"]!.AsArray().Count;
            Assert.True(processes > 0);
            await Db.Exec("delete from rpt.insights");
            JobOutcome next;
            for (var i = 0; (next = await Insights(payload, TimeSpan.Zero)).Kind == JobOutcomeKind.Continue; i++)
            {
                Assert.True(i < processes);
                payload = JsonNode.Parse(next.Payload!.ToJsonString())!.AsObject();
            }
            Assert.Equal((JobOutcomeKind.Done, found + processes, asked + processes), (next.Kind, next.Result!["insights"]!.GetValue<int>(), Asked()));
            Assert.Equal(["recommendation"], await Kinds());
        }
        finally { fx.App.Ai.Responder = null; }
    }
}
