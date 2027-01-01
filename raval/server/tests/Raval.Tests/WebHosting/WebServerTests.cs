using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.App.Web;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Realtime;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Identity;
using Raval.Tests.Admin;
using Raval.Tests.Automation;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.WebHosting;

/// <summary>Two processes of the web edition on one database: what one changes the other knows, and what a server of one's
/// own does in the background is done inside requests.</summary>
public class WebServerTests(WebApp web) : IClassFixture<WebApp>
{
    private static string Name(string of) => of + Guid.NewGuid().ToString("N")[..8];

    private async Task<HttpClient> Admin(Container at, CookieContainer? jar = null)
    {
        var name = Name("admin");
        await web.Person(name, admin: true);
        return await at.Login(name, jar);
    }

    // ------------------------------------------------------------------------------ one database, several processes

    [DbFact]
    public async Task ASessionHoldsInEveryProcessUntilItsPersonIsSwitchedOffInOne()
    {
        var (name, jar) = (Name("person"), new CookieContainer());
        var id = await web.Person(name);
        await web.One.Login(name, jar);
        var elsewhere = web.Two.Client(jar);
        Assert.Equal(name, (await elsewhere.GetJson("/api/auth/me"))["user"]!["username"]!.GetValue<string>());

        var admin = await Admin(web.One);
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/users/{id}/disable", new { reason = "آزمون" }));
        // (Two holds the session in its cache; it reads what has changed before it answers from a cache again)
        await WebApp.Soon(async () => await elsewhere.Status(HttpMethod.Get, "/api/auth/me") == 401, "the session ends in the other process");
    }

    [DbFact]
    public async Task ASettingAndARightGivenInOneProcessHoldInTheOther()
    {
        var (name, org) = (Name("officer"), Name("بانک "));
        var id = await web.Person(name);
        var person = await web.Two.Login(name);
        Assert.Equal(403, await person.Status(HttpMethod.Get, "/api/admin/settings/general"));
        Assert.NotEqual(org, (await web.Two.Client().GetJson("/api/meta"))["org"]!["name"]!.GetValue<string>());

        await web.One.Get<SettingsService>().Update<GeneralSettings>(g => g.OrgName = org, id);
        await WebApp.Soon(async () => (await web.Two.Client().GetJson("/api/meta"))["org"]!["name"]!.GetValue<string>() == org, "the setting is read in the other process");

        await web.Db.Exec("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @level)
            """, new { root = WellKnown.SystemSecurable, id, level = BuiltinLevels.SystemAdmin.Id });
        await WebApp.Soon(async () => await person.Status(HttpMethod.Get, "/api/admin/settings/general") == 200, "the right holds in the other process");
        await web.Db.Exec("delete from iam.role_assignments where principal_id = @id", new { id });
        await WebApp.Soon(async () => await person.Status(HttpMethod.Get, "/api/admin/settings/general") == 403, "and goes with its assignment");
    }

    [DbFact]
    public async Task AFileOfOneProcessIsReadInAnother()
    {
        var jar = new CookieContainer();
        var here = await Admin(web.One, jar);
        var content = RandomNumberGenerator.GetBytes(1_300_000); // more than one piece
        var id = await Upload(here, content, "گزارش.pdf");
        Assert.Equal(2, await web.Db.Scalar<long>("select count(*) from core.blob_chunks where sha256 = @s", new { s = Convert.ToHexStringLower(SHA256.HashData(content)) }));
        Assert.Equal(content, await web.Two.Client(jar).GetByteArrayAsync($"/api/files/{id}"));

        // the disk is a cache: a file gone from it is fetched again, one that is not whole in the database is never handed out
        var store = web.Two.Get<BlobStore>();
        var blob = (await store.Get(id))!;
        File.Delete(store.PathOf(blob));
        Assert.Equal(content, await web.Two.Client(jar).GetByteArrayAsync($"/api/files/{id}"));
        File.Delete(store.PathOf(blob));
        await web.Db.Exec("update core.blob_chunks set data = @d where sha256 = @Sha256 and n = 1", new { d = new byte[] { 1, 2, 3 }, blob.Sha256 });
        await Assert.ThrowsAsync<BlobFileMissingException>(() => store.ReadAll(id));
        Assert.False(File.Exists(store.PathOf(blob)));

        // and its content goes with the last row that names it
        await web.Db.Exec("update core.blobs set created_at = now() - interval '2 days' where id = @id", new { id });
        await web.One.Get<BlobStore>().Collect([id]);
        Assert.Equal(0, await web.Db.Scalar<long>("select count(*) from core.blob_chunks where sha256 = @Sha256", new { blob.Sha256 }));
    }

    private static MultipartFormDataContent Form(byte[] content, string name)
    {
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new("application/pdf");
        return new MultipartFormDataContent { { file, "file", name } };
    }

    private static async Task<Guid> Upload(HttpClient c, byte[] content, string name) =>
        (await (await c.PostAsync("/api/files", Form(content, name))).Json())[0]!["id"]!.GetValue<Guid>();

    // ------------------------------------------------------------------------------ live news

    private sealed record News(long Last, bool Missed, List<JsonObject> Events)
    {
        public IEnumerable<string?> Kinds => Events.Select(e => e["type"]?.GetValue<string>());
    }

    private static async Task<News> Ask(HttpClient c, long? after)
    {
        var n = await c.GetJson("/api/live" + (after is { } a ? $"?after={a}" : ""));
        return new(n["last"]!.GetValue<long>(), n["missed"]!.GetValue<bool>(), [.. n["events"]!.AsArray().Select(e => e!.AsObject())]);
    }

    [DbFact]
    public async Task NewsReachesWhomItIsForThroughAnyProcess()
    {
        var (one, two) = (Name("reader"), Name("reader"));
        var (a, b) = (await web.Person(one), await web.Person(two));
        var (first, second) = (await web.Two.Login(one), await web.Two.Login(two));
        var (from, other) = (await Ask(first, null), await Ask(second, null));
        Assert.Equal((false, 0), (from.Missed, from.Events.Count)); // a page that just opened has read everything

        var live = web.One.Get<LiveEvents>();
        await live.ToUser(a, "test.mine", new { number = 7 });
        await live.ToUsers([a, b, a], "test.ours");
        await live.ToAll("test.everyone");
        var mine = await Ask(first, from.Last);
        Assert.Equal(["test.mine", "test.ours", "test.everyone"], mine.Kinds.Where(k => k!.StartsWith("test.")));
        Assert.Equal(7, mine.Events.First(e => e["type"]!.GetValue<string>() == "test.mine")["data"]!["number"]!.GetValue<int>());
        Assert.Equal(["test.ours", "test.everyone"], (await Ask(second, other.Last)).Kinds.Where(k => k!.StartsWith("test.")));

        // those of the last seconds are sent again (one committed late may have a lower id than one already sent); the
        // browser skips them by their ids
        var again = await Ask(first, mine.Last);
        Assert.Equal(mine.Last, again.Last);
        Assert.Contains("test.mine", again.Kinds);
        await web.Db.Exec("update core.live_events set created_at = created_at - interval '10 seconds'");
        Assert.Empty((await Ask(first, mine.Last)).Events);
        // nobody reads another's
        Assert.Equal(401, await web.Two.Client().Status(HttpMethod.Get, "/api/live"));
    }

    [DbFact]
    public async Task ABrowserThatMissedMoreThanIsSentReadsItsPagesAnew()
    {
        var name = Name("away");
        var id = await web.Person(name);
        var c = await web.Two.Login(name);
        var from = await Ask(c, null);
        await web.Db.Exec("insert into core.live_events (user_id, type) select @id, 'test.many' from generate_series(1, 250)", new { id });
        var news = await Ask(c, from.Last);
        Assert.Equal((true, 200), (news.Missed, news.Events.Count));
        Assert.Equal(await web.Db.Scalar<long>("select max(id) from core.live_events where user_id = @id", new { id }), news.Last);
        await web.Db.Exec("delete from core.live_events where user_id = @id", new { id });
    }

    // ------------------------------------------------------------------------------ work

    private static async Task<(int Ran, bool More, int? Wait)> Pass(HttpClient c)
    {
        var p = await c.PostJson("/api/work/tick", new { });
        return (p["ran"]!.GetValue<int>(), p["more"]!.GetValue<bool>(), p["wait"]?.GetValue<int>());
    }

    private Task<Guid> Queue(Container at, string name, DateTime? runAt = null, int priority = 0) =>
        at.Get<JobQueue>().Enqueue(Lanes.Notify, ProbeJob.KindName, new { name }, new EnqueueOptions(priority, runAt));

    /// <summary>The same in another lane, whose workers are its own.</summary>
    private Task<Guid> QueueBeside(Container at, string name) => at.Get<JobQueue>().Enqueue(Lanes.Engine, EngineProbeJob.KindName, new { name });

    /// <summary>Until nothing anyone queued is left or due within the minute.</summary>
    private static Task Quiet(HttpClient c) => WebApp.Soon(async () => await Pass(c) == (0, false, null), "nobody's work is left");

    private Task<string?> Status(Guid job) => web.Db.Scalar<string?>("select status from core.jobs where id = @job", new { job });

    [DbFact]
    public async Task ARequestThatQueuesWorkSaysSoAndAPassOfAnyProcessDoesIt()
    {
        var jar = new CookieContainer();
        var admin = await Admin(web.One, jar);
        using (var quiet = await admin.GetAsync("/api/auth/me")) Assert.False(quiet.Headers.Contains(WebWork.Header));
        using var asked = await admin.PostAsJsonAsync("/api/admin/retention/run", new { });
        Assert.Equal(["1"], asked.Headers.GetValues(WebWork.Header));
        var job = (await asked.Json())["jobId"]!.GetValue<Guid>();
        Assert.Equal("queued", await Status(job)); // no loop of the process took it
        var elsewhere = web.Two.Client(jar);
        await WebApp.Soon(async () => { await Pass(elsewhere); return await Status(job) == "done"; }, "the job is done by a pass");
    }

    [DbFact]
    public async Task APassLeavesPausedLanesAndSaysWhenToAskAgain()
    {
        var admin = await Admin(web.One);
        await Quiet(admin);
        var (paused, later, far, bulk) = (Name("paused"), Name("later"), Name("far"), Name("bulk"));
        await admin.PostJson($"/api/admin/queue/lanes/{Lanes.Notify}/pause", new { });
        var held = await Queue(web.One, paused);
        // work nobody may take up is not worth asking for
        Assert.Equal((0, false, null), await Pass(admin));
        Assert.Equal("queued", await Status(held));
        await admin.PostJson($"/api/admin/queue/lanes/{Lanes.Notify}/resume", new { });

        await Queue(web.One, later, DateTime.UtcNow.AddSeconds(40));
        await Queue(web.One, far, DateTime.UtcNow.AddHours(2));
        // bulk work waits for the night on a server of one's own; here the process is there only while it has work
        await Queue(web.One, bulk, priority: -10);
        var (ran, more, wait) = await Pass(admin);
        Assert.True(ran >= 2, $"ran {ran}");
        Assert.Contains(paused, ProbeJob.Ran);
        Assert.Contains(bulk, ProbeJob.Ran);
        Assert.False(more);
        Assert.InRange(wait ?? -1, 1, 40);
        Assert.DoesNotContain(later, ProbeJob.Ran);
        await web.Db.Exec("delete from core.jobs where status = 'queued' and kind = @k", new { k = ProbeJob.KindName });
    }

    [DbFact]
    public async Task TheRegularRoundsAreTheTimersAndNoReasonForAnOpenPageToAskOnAndOn()
    {
        var admin = await Admin(web.One);
        await Quiet(admin);
        // (those that keep themselves going are there all the same, due in seconds, and run in every pass)
        Assert.NotEqual(0, await web.Db.Scalar<long>("select count(*) from core.jobs where status = 'queued' and dedupe_key like 'recurring:%' and run_at between now() and now() + interval '1 minute'"));
        Assert.Equal((0, false, null), await Pass(admin));

        async Task<bool> Asked(int late)
        {
            await web.Db.Exec("update core.jobs set run_at = now() - make_interval(secs => @late) where status = 'queued' and dedupe_key like 'recurring:%'", new { late });
            return (await admin.GetJson("/api/live"))["work"]!.GetValue<bool>();
        }
        Assert.False(await Asked(50)); // the timer is on its way
        Assert.True(await Asked(120)); // there is none: whoever has a page open keeps the rounds going
        await Pass(admin);
        Assert.False((await admin.GetJson("/api/live"))["work"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task ARuleActsOnAChangeAsSoonAsItIsSaved()
    {
        var admin = await Admin(web.One);
        var ws = await FormsKit.Workspace(admin, Name("ws"));
        var form = await FormsKit.Form(admin, ws, Name("form"), AutomationWorld.LogSchema);
        async Task<(bool Asks, Guid Record)> Save(string title)
        {
            using var r = await admin.PostAsJsonAsync($"/api/forms/{form}/records", new { data = new { title } });
            return (r.Headers.Contains(WebWork.Header), (await r.Json())["id"]!.GetValue<Guid>());
        }
        await Quiet(admin);
        Assert.False((await Save("یک")).Asks); // no rule reads it
        await admin.PostJson("/api/automation/rules", new
        {
            workspaceId = ws, formId = form, name = "ثبت", trigger = new { type = "record.created" }, actions = new object[] { new { type = "comment", body = "دیده شد" } },
        });
        await Quiet(admin);
        var (asks, record) = await Save("دو");
        Assert.True(asks);
        // the reader of changes had its turn a moment ago, and takes the next one in the pass the browser asks for
        await WebApp.Soon(async () =>
        {
            await Pass(admin);
            return await web.Db.Scalar<long>("select count(*) from forms.record_comments where record_id = @record", new { record }) == 1;
        }, "the rule has acted", 3);
        await Quiet(admin);
        using var read = await admin.GetAsync($"/api/forms/{form}/records/{record}");
        Assert.False(read.Headers.Contains(WebWork.Header));
    }

    [DbFact]
    public async Task APassUnderWayDoesWhatIsQueuedMeanwhileAlsoWhileItWaitsForALongRun()
    {
        var admin = await Admin(web.One);
        await Quiet(admin);
        var name = Name("slow");
        var gate = ProbeJob.Held[name] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await Queue(web.One, name);
        var first = Pass(admin);
        try
        {
            await WebApp.Soon(async () => await Status(job) == "running", "the pass has taken the job");
            var second = await QueueBeside(web.One, name + "-2");
            // who asks is told to come back: the pass under way looks at the queue again at once
            Assert.Equal((0, true, 5), await Pass(admin));
            await WebApp.Soon(async () => await Status(second) == "done", "the second job is done", 10);
            Assert.Equal("running", await Status(job));
            Assert.False(first.IsCompleted);
        }
        finally { gate.TrySetResult(); }
        Assert.True((await first).Ran >= 2);
        Assert.Equal("done", await Status(job));
    }

    [DbFact]
    public async Task APassThatOnlyWaitsForItsRunsKeepsNobodyFromMakingAnother()
    {
        await Quiet(await Admin(web.One));
        var worker = web.One.Get<JobWorker>();
        Task<JobWorker.Drained> Drain(JobWorker.Intake intake) => worker.Drain(intake, TimeSpan.FromMinutes(1), null, default);
        var name = Name("long");
        var gate = ProbeJob.Held[name] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await Queue(web.One, name);
        var short_ = new JobWorker.Intake(TimeSpan.FromMilliseconds(500), false);
        var first = Drain(short_);
        try
        {
            await WebApp.Soon(async () => await Status(job) == "running", "the pass has taken the job");
            await WebApp.Soon(() => Task.FromResult(!short_.Ask(false)), "it takes up nothing any more");
            var second = await QueueBeside(web.One, name + "-2");
            Assert.True((await Drain(new(TimeSpan.FromSeconds(25), false))).Ran >= 1);
            Assert.Equal("done", await Status(second));
            Assert.False(first.IsCompleted);
        }
        finally { gate.TrySetResult(); }
        Assert.Equal(1, (await first).Ran);
        Assert.Equal("done", await Status(job));
    }

    [DbFact]
    public async Task PassesThatOverlapTakeNoMoreJobsTogetherThanALaneHasWorkers()
    {
        var admin = await Admin(web.One);
        await Quiet(admin);
        var worker = web.One.Get<JobWorker>();
        LaneState Lane() => worker.States().Single(s => s.Lane == Lanes.Notify);
        TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var (name, gate, taken, read) = (Name("places"), Signal(), Signal(), Signal());
        for (var i = 0; i < 3 * Lane().Concurrency; i++)
        {
            ProbeJob.Held[$"{name}-{i}"] = gate;
            await Queue(web.One, $"{name}-{i}");
        }
        // the first has taken its jobs and still reads what other processes changed when its time is over and the second begins
        var intake = new JobWorker.Intake(TimeSpan.FromMilliseconds(300), false);
        var first = worker.Drain(intake, TimeSpan.FromMinutes(1), () =>
        {
            taken.TrySetResult();
            return read.Task;
        }, default);
        await taken.Task;
        await WebApp.Soon(() => Task.FromResult(!intake.Ask(false)), "it takes up nothing any more");
        var second = worker.Drain(new(TimeSpan.FromSeconds(1), false), TimeSpan.FromMinutes(1), null, default);
        try
        {
            await Task.Delay(300);
            read.TrySetResult();
            await WebApp.Soon(() => Task.FromResult(Lane().Running > 0), "the first one's jobs run");
            await Task.Delay(300);
            Assert.Equal(Lane().Concurrency, Lane().Running);
        }
        finally
        {
            read.TrySetResult();
            gate.TrySetResult();
        }
        await Task.WhenAll(first, second);
        await Quiet(admin);
    }

    [DbFact]
    public async Task AJobRunsWithWhatItWasQueuedWithInAnotherProcess()
    {
        var (admin, name, org) = (await Admin(web.One), Name("informed"), Name("بانک "));
        await Quiet(admin);
        // this process has just looked at the changes of others, and holds the settings of before
        await web.One.Get<WebCaches>().Now(default);
        Assert.NotEqual(org, (await web.One.Get<SettingsService>().Get<GeneralSettings>()).OrgName);
        await web.Two.Get<SettingsService>().Update<GeneralSettings>(g => g.OrgName = org, null);
        var job = await Queue(web.Two, name);
        await Pass(admin);
        Assert.Equal("done", await Status(job));
        Assert.Equal(org, ProbeJob.Knew[name]);
    }

    [DbFact]
    public async Task ARunThatNeverFitsIntoAPassIsAFailedAttemptAndNotBegunAgainForEver()
    {
        var admin = await Admin(web.One);
        // (its limit is a second; the edition's own is where the limits come from: JobLimitsTests)
        var job = await web.One.Get<JobQueue>().Enqueue(Lanes.System, "test.hang", new { }, new EnqueueOptions(MaxAttempts: 2));
        async Task<(string Status, int Attempts, string? Error)> State() =>
            await web.Db.One<(string, int, string?)>("select status, attempts, last_error from core.jobs where id = @job", new { job });
        await WebApp.Soon(async () => { await Pass(admin); return (await State()).Attempts == 1; }, "a pass has tried it");
        var (status, _, error) = await State();
        Assert.Equal("queued", status);
        Assert.Contains("مهلت اجرا", error);
        await web.Db.Exec("update core.jobs set run_at = now() where id = @job", new { job });
        await WebApp.Soon(async () => { await Pass(admin); return (await State()).Status == "dead"; }, "its attempts have run out");

        // the queue page shows what decides here
        var limits = await admin.GetJson("/api/admin/queue/limits");
        Assert.Equal(WebEdition.RunLimit.TotalMinutes, limits["longestMinutes"]!.GetValue<double>());
        var kinds = limits["kinds"]!.AsArray();
        Assert.All(kinds, k => Assert.InRange(k!["minutes"]!.GetValue<double>(), 0, WebEdition.RunLimit.TotalMinutes));
        Assert.Contains(kinds, k => k!["source"]!.GetValue<string>() == "edition");
    }

    [DbFact]
    public async Task ABrowserIsToldOfWorkNobodyHasTakenUp()
    {
        var name = Name("watcher");
        await web.Person(name);
        var c = await web.Two.Login(name);
        var job = await Queue(web.Two, Name("waiting"));
        await web.Db.Exec("update core.jobs set run_at = now() - interval '30 seconds' where id = @job", new { job });
        Assert.True((await c.GetJson("/api/live"))["work"]!.GetValue<bool>());
        await WebApp.Soon(async () => { await Pass(c); return await Status(job) == "done"; }, "the pass its browser asked for");
    }

    [DbFact]
    public async Task TheTimerCallsWithItsSecretAndWithoutASession()
    {
        async Task<(int Status, JsonNode? Body)> Call(string? authorization)
        {
            var c = web.One.Client();
            c.DefaultRequestHeaders.Remove("X-Raval-Request"); // (pg_net sends none)
            using var q = new HttpRequestMessage(HttpMethod.Get, WebWork.CronPath);
            if (authorization is not null) q.Headers.TryAddWithoutValidation("Authorization", authorization);
            using var r = await c.SendAsync(q);
            return ((int)r.StatusCode, JsonNode.Parse(await r.Content.ReadAsStringAsync()));
        }
        foreach (var wrong in new[] { null, WebApp.CronSecret, "Bearer ", "Bearer " + WebApp.CronSecret + "x", "Basic " + WebApp.CronSecret })
            Assert.Equal(401, (await Call(wrong)).Status);
        var admin = await Admin(web.One);
        async Task<JsonNode> Timer() => (await admin.GetJson("/api/admin/health"))["checks"]!.AsArray().Single(x => x!["key"]!.GetValue<string>() == "timer")!;
        await web.Db.Exec("delete from core.web_state where key = 'timer'");
        Assert.Equal("warning", (await Timer())["status"]!.GetValue<string>());

        var name = Name("timed");
        var job = await Queue(web.Two, name);
        await WebApp.Soon(async () =>
        {
            var (status, body) = await Call("Bearer " + WebApp.CronSecret);
            Assert.Equal((200, true), (status, body!["ok"]!.GetValue<bool>()));
            return await Status(job) == "done";
        }, "the timer's pass does the work");
        Assert.NotNull(await web.One.Get<WebWork>().TimerAt(default));
        Assert.Equal("ok", (await Timer())["status"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------------------ uploads in parts

    [DbFact]
    public async Task ALargeUploadArrivesInPartsThroughAnyProcess()
    {
        var jar = new CookieContainer();
        HttpClient[] at = [await Admin(web.One, jar), web.Two.Client(jar)];
        var content = RandomNumberGenerator.GetBytes(9_000_000);
        using var form = Form(content, "بزرگ.pdf");
        var body = await form.ReadAsByteArrayAsync();
        var (upload, count) = (Guid.NewGuid(), 0);
        foreach (var part in body.Chunk(4_000_000))
        {
            using var r = await at[count % 2].PutAsync($"/api/uploads/{upload}/{count}", new ByteArrayContent(part));
            Assert.Equal(200, (int)r.StatusCode);
            count++;
        }
        HttpRequestMessage Whole(int parts)
        {
            var q = new HttpRequestMessage(HttpMethod.Post, "/api/files");
            q.Headers.Add(WebUploads.Header, $"{upload}/{parts}");
            q.Headers.TryAddWithoutValidation(WebUploads.TypeHeader, form.Headers.ContentType!.ToString());
            return q;
        }
        using (var early = await at[1].SendAsync(Whole(count + 1))) Assert.Equal(400, (int)early.StatusCode); // one is missing
        using var done = await at[1].SendAsync(Whole(count));
        var id = (await done.Json())[0]!["id"]!.GetValue<Guid>();
        Assert.Equal(0, await web.Db.Scalar<long>("select count(*) from core.upload_parts where upload_id = @upload", new { upload }));

        // the answer is over what the host sends whole: without its length it goes as a stream
        using var back = await at[0].GetAsync($"/api/files/{id}", HttpCompletionOption.ResponseHeadersRead);
        Assert.Null(back.Content.Headers.ContentLength);
        Assert.Equal(content, await back.Content.ReadAsByteArrayAsync());
    }

    [DbFact]
    public async Task UploadsHaveTheirOwnersAndTheirLimits()
    {
        var (admin, name) = (await Admin(web.One), Name("other"));
        await web.Person(name);
        var other = await web.One.Login(name);
        static async Task<(int, string?)> Put(HttpClient c, Guid upload, int n, int size)
        {
            using var r = await c.PutAsync($"/api/uploads/{upload}/{n}", new ByteArrayContent(new byte[size]));
            return ((int)r.StatusCode, r.IsSuccessStatusCode ? null : (await r.Content.ReadFromJsonAsync<JsonNode>())!["code"]?.GetValue<string>());
        }
        static async Task<(int, string?)> Use(HttpClient c, string named)
        {
            using var q = new HttpRequestMessage(HttpMethod.Post, "/api/files");
            q.Headers.Add(WebUploads.Header, named);
            using var r = await c.SendAsync(q);
            return ((int)r.StatusCode, r.IsSuccessStatusCode ? null : (await r.Content.ReadFromJsonAsync<JsonNode>())!["code"]?.GetValue<string>());
        }
        var mine = Guid.NewGuid();
        Assert.Equal((200, null), await Put(admin, mine, 0, 10));
        Assert.Equal(403, (await Put(other, mine, 0, 10)).Item1);
        Assert.Equal((400, "upload_incomplete"), await Use(other, mine + "/1"));
        foreach (var nonsense in new[] { "x/1", mine + "/0", mine + "/101", mine.ToString() })
            Assert.Equal(400, (await Use(admin, nonsense)).Item1);
        Assert.Equal(401, (await Put(web.One.Client(), mine, 0, 10)).Item1);
        Assert.Equal(400, (await Put(admin, mine, 100, 10)).Item1);
        Assert.Equal((400, "too_large"), await Put(admin, mine, 1, WebUploads.MaxPart + 1));

        // one upload holds a file of the largest size, a person two of them at once
        var settings = web.One.Get<SettingsService>();
        await settings.Update<StorageSettings>(s => s.MaxUploadMb = 2, null);
        try
        {
            const int part = 2_000_000; // (2 + 2) MB: two parts, not three
            var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            Assert.Equal((200, null), await Put(other, a, 0, part));
            Assert.Equal((200, null), await Put(other, a, 1, part));
            Assert.Equal((400, "too_large"), await Put(other, a, 2, part));
            Assert.Equal((200, null), await Put(other, a, 1, part)); // a part sent again is not counted twice
            Assert.Equal((200, null), await Put(other, b, 0, part));
            Assert.Equal((200, null), await Put(other, b, 1, part));
            Assert.Equal((429, "upload_busy"), await Put(other, c, 0, part));
            async Task<List<Guid>> Left()
            {
                await web.One.Get<WebUploads>().Prune(default);
                return [.. await web.Db.Query<Guid>("select distinct upload_id from core.upload_parts where upload_id = any(@all)", new { all = new[] { a, b, c } })];
            }
            // a slow upload keeps its first parts as long as others arrive, and they count
            await web.Db.Exec("update core.upload_parts set created_at = now() - interval '2 hours' where upload_id = any(@old) and n = 0", new { old = new[] { a, b } });
            Assert.Equal((429, "upload_busy"), await Put(other, c, 0, part));
            Assert.Equal(new[] { a, b }.Order(), (await Left()).Order());
            // one nobody sends a part of any more is given up: it stops counting, and is thrown away
            await web.Db.Exec("update core.upload_parts set created_at = now() - interval '11 minutes' where upload_id = @a", new { a });
            Assert.Equal((200, null), await Put(other, c, 0, part));
            Assert.Equal(new[] { b, c }.Order(), (await Left()).Order());
        }
        finally { await settings.Update<StorageSettings>(s => s.MaxUploadMb = 100, null); }
    }

    // ------------------------------------------------------------------------------ what differs from a server of one's own

    [DbFact]
    public async Task WhatBelongsToAMachineOfOnesOwnIsNotHere()
    {
        var admin = await Admin(web.One);
        foreach (var path in new[] { "/api/admin/backups", "/api/admin/hardware", "/api/admin/key-escrow", "/api/admin/antivirus", "/api/admin/directory", "/api/ai/admin/runtime", "/api/ai/admin/models" })
        {
            var (status, body) = await admin.Send(HttpMethod.Get, path);
            Assert.Equal((path, 409, "not_in_web_edition"), (path, status, body.Str("code")));
        }
        Assert.Equal(404, await admin.Status(HttpMethod.Post, "/hubs/live/negotiate?negotiateVersion=1"));
        var checks = (await admin.GetJson("/api/admin/health"))["checks"]!.AsArray().Select(c => c!["key"]!.GetValue<string>()).ToList();
        Assert.Contains("db", checks);
        Assert.DoesNotContain(checks, k => k.StartsWith("disk") || k is "backup" or "key_escrow" or "tls" or "clients");
        Assert.True(await web.One.Get<ResourceGovernor>().BulkMayRun());
    }

    [DbFact]
    public async Task TheAuditLogIsKeptForEver()
    {
        var admin = await Admin(web.One);
        // (every event three years old and the chain sealed anew, as OperationsTests.RewindAuditLog: what a server of one's own
        // would put into an archive file and delete)
        await web.Db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(@k)", new { k = AuditSealer.LockKey }));
            await c.ExecuteAsync(tx.Cmd("""
                alter table core.audit_log disable trigger audit_log_guard;
                alter table core.audit_anchors disable trigger audit_anchors_append_only;
                update core.audit_log set at = now() - interval '3 years', seq = null, prev_hash = null, hash = null;
                delete from core.audit_anchors where kind = 'head';
                alter table core.audit_anchors enable trigger audit_anchors_append_only;
                alter table core.audit_log enable trigger audit_log_guard;
                """));
        });
        await web.One.Get<AuditSealer>().SealOnce();
        var before = await web.Db.Scalar<long>("select count(*) from core.audit_log");
        var settings = web.One.Get<SettingsService>();
        await settings.Update<RetentionSettings>(s => s.AuditYears = 1, null);
        try
        {
            var job = (await admin.PostJson("/api/admin/retention/run", new { }))["jobId"]!.GetValue<Guid>();
            await WebApp.Soon(async () => { await Pass(admin); return await Status(job) == "done"; }, "the cleanup is done");
            Assert.Equal("""{"skipped": "not in the web edition"}""", await web.Db.Scalar<string>("select result->>'audit' from core.jobs where id = @job", new { job }));
            Assert.True(await web.Db.Scalar<long>("select count(*) from core.audit_log") >= before);
        }
        finally { await settings.Update<RetentionSettings>(s => s.AuditYears = 0, null); }
    }

    [DbFact]
    public async Task AnAdministratorShutOutIsLetInAgainFromTheDatabaseAndTheOthersHearOfIt()
    {
        var (name, officer, jar) = (Name("locked"), Name("officer"), new CookieContainer());
        var id = await web.Person(name, admin: true);
        var watching = await web.Person(officer, admin: true);
        await web.One.Login(name, jar);
        await web.Db.Exec("update iam.users set failed_logins = 9, locked_until = now() + interval '1 hour' where id = @id", new { id });
        Assert.NotEqual(200, await web.One.Client().Status(HttpMethod.Post, "/api/auth/login", new { username = name, password = WebApp.Password }));

        var temporary = await web.Db.Scalar<string>("select iam.reset_admin(@name)", new { name = " " + name.ToUpperInvariant() + " " });
        Assert.NotEqual(200, await web.One.Client().Status(HttpMethod.Post, "/api/auth/login", new { username = name, password = WebApp.Password }));
        var c = await web.One.Login(name, password: temporary!);
        // nothing opens before the temporary password is changed
        Assert.Equal("password_change_required", (await c.Send(HttpMethod.Get, "/api/admin/settings/general")).Body.Str("code"));
        await c.PostJson("/api/auth/change-password", new { current = temporary, @new = "Another-Pass-98765" });
        Assert.Equal(200, await c.Status(HttpMethod.Get, "/api/admin/settings/general"));
        await WebApp.Soon(async () => await web.Two.Client(jar).Status(HttpMethod.Get, "/api/auth/me") == 401, "the sessions of before are over");

        await web.One.Get<SettingsService>().Update<SecuritySettings>(s => s.PasswordMinLength = 20, id);
        await web.Db.Scalar<string>("select iam.reset_security()");
        await WebApp.Soon(async () => (await web.Two.Get<SettingsService>().Get<SecuritySettings>()).PasswordMinLength == new SecuritySettings().PasswordMinLength
            || await web.Two.Client().Status(HttpMethod.Get, "/api/meta") != 200, "the security policy is the default's again");

        // the upkeep of a pass tells whoever answers for security, once. (A pass looks at what was changed before it works; the
        // upkeep run by itself knows what the last request's look knew, and the officer may be newer than that.)
        await WebApp.Soon(async () => await web.One.Client().Status(HttpMethod.Get, "/api/meta") == 200
            && (await web.One.Get<PrincipalDirectory>().GlobalHolders(Perm.ManageSecurity)).Contains(watching), "the officer is known to answer for security");
        var upkeep = web.One.App.Services.GetServices<IWebUpkeep>().OfType<BreakGlassUpkeep>().Single();
        await upkeep.Run(default);
        await upkeep.Run(default);
        Assert.Equal(2, await web.Db.Scalar<long>("select count(*) from core.notifications where user_id = @watching and title like 'بازنشانی اضطراری%'", new { watching }));
        Assert.Equal(1, await web.Db.Scalar<long>("select count(*) from core.audit_log where action = 'auth.password_reset_cli' and object_id = @id", new { id = id.ToString() }));
        Assert.Equal(1, await web.Db.Scalar<long>("select count(*) from core.audit_log where action = 'settings.reset_cli' and details->'before'->>'passwordMinLength' = '20'"));

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => web.Db.Scalar<string>("select iam.reset_admin('nobody of this name')"));
    }

    [DbFact]
    public async Task ChangesAreNotedOnlyForTheWebEdition()
    {
        // (in one transaction that is rolled back: the fixture's own processes never see the edition gone)
        await using var c = await web.Db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        async Task<long> Noted(string sql)
        {
            await using var cmd = new Npgsql.NpgsqlCommand("select count(*) from core.change_events where id > coalesce((select value::bigint from core.web_state where key = 'test.from'), 0)", c, tx);
            await using (var from = new Npgsql.NpgsqlCommand("insert into core.web_state (key, value) select 'test.from', coalesce(max(id), 0)::text from core.change_events on conflict (key) do update set value = excluded.value", c, tx)) await from.ExecuteNonQueryAsync();
            await using (var change = new Npgsql.NpgsqlCommand(sql, c, tx)) await change.ExecuteNonQueryAsync();
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
        const string change = "insert into core.settings (key, value) values ('test.note', '{}') on conflict (key) do update set updated_at = now()";
        Assert.NotEqual(0, await Noted(change));
        Assert.Equal(0, await Noted("update iam.users set last_login_at = now()")); // a sign-in changes nothing that is cached
        await using (var off = new Npgsql.NpgsqlCommand("delete from core.web_state where key = 'edition'", c, tx)) await off.ExecuteNonQueryAsync();
        Assert.Equal(0, await Noted(change)); // a server of one's own writes no notes
        await tx.RollbackAsync();
    }
}
