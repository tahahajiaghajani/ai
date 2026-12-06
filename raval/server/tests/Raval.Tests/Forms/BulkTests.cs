using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Jobs;
using Raval.Core.Realtime;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Modules.Forms.Services;
using Raval.Tests.Automation;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Bulk changes to records (docs/spec/WORK.md §F, <see cref="BulkOps"/>), end to end: every record goes through the path of
/// a single change (permissions per record, validation, locks, versions, history, audit, automation once per record), the
/// report gives a Persian reason per record and never names a record the person cannot read, a run changes at most a
/// batch, a cancellation stops before the next record, and watchers hear of the operation once. The engine lane is paused
/// (<see cref="AutomationTestApp"/>): the tests run the job themselves, a run at a time.
/// </summary>
public class BulkTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    private Task<AutomationWorld> World() => AutomationWorld.Of(app);

    private static async Task<(Guid Id, string? Number)> Rec(HttpClient c, Guid form, object data, string? status = null)
    {
        var r = await FormsKit.Create(c, form, data, status);
        return (Guid.Parse(r["id"]!.GetValue<string>()), r["number"]?.GetValue<string>());
    }

    private static Task<HttpResponseMessage> TryStart(HttpClient c, Guid form, object body) => c.PostAsJsonAsync($"/api/forms/{form}/records/bulk", body);

    private static async Task<JsonNode> Start(HttpClient c, Guid form, object body) => await (await TryStart(c, form, body)).Json();

    private static async Task<JsonNode> Summary(HttpClient c, Guid form, Guid bulk) => await c.GetJson($"/api/forms/{form}/records/bulk/{bulk}");

    private static async Task<List<JsonNode>> Items(HttpClient c, Guid form, Guid bulk, string? status = null) =>
        (await c.GetJson($"/api/forms/{form}/records/bulk/{bulk}/items?pageSize=200" + (status is null ? "" : "&status=" + status)))["items"]!.AsArray()
        .Select(x => x!).ToList();

    private static Guid Id(JsonNode n) => Guid.Parse(n["id"]!.GetValue<string>());
    private static string? Str(JsonNode? n) => n?.GetValue<string>();
    private static int Int(JsonNode? n) => n!.GetValue<int>();

    private static Dictionary<string, object?> Set(params (string Key, object? Value)[] values) => values.ToDictionary(v => v.Key, v => v.Value);

    private async Task<JsonObject> Data(Guid record) => await app.Record(record);

    private sealed class Claimed
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = "";
        public JsonObject? Payload { get; set; }
        public int Attempts { get; set; }
        public int MaxAttempts { get; set; }
        public Guid? OwnerId { get; set; }
    }

    /// <summary>Runs queued forms.bulk jobs as the worker would — one run (a batch of records) at a time, at most
    /// <paramref name="runs"/> — and returns how many ran.</summary>
    private async Task<int> RunBulk(int runs = 200)
    {
        var registry = app.Services.GetRequiredService<JobRegistry>();
        var n = 0;
        for (; n < runs; n++)
        {
            var job = await app.Database.Db.One<Claimed>("""
                update core.jobs set status = 'running', attempts = attempts + 1, started_at = coalesce(started_at, now()), locked_by = 'test', locked_until = now() + interval '5 minutes'
                where id = (select id from core.jobs where kind = 'forms.bulk' and status = 'queued' and run_at <= now() order by run_at, id limit 1 for update skip locked)
                returning id, kind, payload, attempts, max_attempts, owner_id
                """);
            if (job is null) break;
            Assert.True(registry.TryGet(job.Kind, out var h));
            await using var scope = app.Services.CreateAsyncScope();
            var handler = (IJobHandler)scope.ServiceProvider.GetRequiredService(h.Type);
            var outcome = await handler.Handle(new JobContext
            {
                Id = job.Id, Kind = job.Kind, Lane = Lanes.Engine, Payload = job.Payload ?? [], Attempt = job.Attempts, MaxAttempts = job.MaxAttempts,
                OwnerId = job.OwnerId, Services = scope.ServiceProvider,
            }, default);
            var status = outcome.Kind switch { JobOutcomeKind.Done => "done", JobOutcomeKind.Fail => "failed", _ => "queued" };
            await app.Database.Db.Exec("update core.jobs set status = @status, last_error = @error, locked_by = null, finished_at = case when @status <> 'queued' then now() end where id = @id",
                new { id = job.Id, status, error = outcome.Error });
            if (outcome.Kind is JobOutcomeKind.Fail or JobOutcomeKind.Retry) throw new InvalidOperationException($"forms.bulk {outcome.Kind}: {outcome.Error}");
        }
        return n;
    }

    private async Task<int> Version(Guid record) => await app.Database.Db.Scalar<int>("select version from forms.records where id = @record", new { record });

    private async Task<Guid> JobOf(Guid bulk) => await app.Database.Db.Scalar<Guid>("select job_id from forms.bulk_ops where id = @bulk", new { bulk });

    /// <summary>What forms.bulk.sweep does every minute: operations whose job ended without finishing them are finished.</summary>
    private Task<int> Sweep() => app.WithScope(sp => sp.GetRequiredService<BulkOps>().FinishStopped(sp.GetRequiredService<Notifier>()));

    /// <summary>The watchers' debounced notifications as forms.watch.digest sends them, once everything is quiet.</summary>
    private Task<DigestResult> Digest() =>
        app.WithScope(sp => sp.GetRequiredService<Collaboration>().SendDue(sp.GetRequiredService<Notifier>(), DateTime.UtcNow.AddHours(1)));

    private async Task<List<(string Title, string? Body)>> WatchNotes(Guid user, Guid form) => (await app.Database.Db.Query<(string, string?)>(
        "select title, body from core.notifications where user_id = @user and kind = 'forms.watch' and data->>'formId' = @form order by created_at, id",
        new { user, form = form.ToString() })).ToList();

    private async Task<List<(string Title, string Body)>> BulkNotes(Guid user, Guid bulk) => (await app.Database.Db.Query<(string, string)>(
        "select title, body from core.notifications where user_id = @user and kind = 'forms.bulk' and link like @link order by created_at, id",
        new { user, link = $"%bulk={bulk}" })).ToList();

    private Task<long> Audited(string action, Guid bulk) =>
        app.Count("select count(*) from core.audit_log where action = @action and details->>'bulk' = @bulk", new { action, bulk = bulk.ToString() });

    /// <summary><paramref name="first"/> chosen first, then records that do not exist (each fails at once): more than a run's batch.</summary>
    private static List<object> FirstThenMissing(Guid first, int missing = BulkOps.Batch + 10)
    {
        var list = new List<object> { new { id = first, version = 1 } };
        list.AddRange(Enumerable.Range(0, missing).Select(_ => (object)new { id = Guid.NewGuid() }));
        return list;
    }

    /// <summary>A person with <paramref name="level"/> on the form only (row filter optional).</summary>
    private async Task<(Guid Id, HttpClient Client)> Person(string username, Guid form, AutomationWorld w, Guid level, string? rowFilter = null)
    {
        var id = await app.CreateUser(username, displayName: "کاربر " + username);
        await app.Grant(await FormsKit.SecurableOf(w.Admin, form), id, level, rowFilter);
        return (id, await app.Login(username));
    }

    // ------------------------------------------------------------------------------------------ set

    [DbFact]
    public async Task SetGoesThroughTheEditOfEachRecordAndReportsEveryOne()
    {
        var w = await World();
        var form = await w.Loan("bulkset");
        var r1 = await Rec(w.Clerk, form, new { customer = "یکم", amount = 100, branch = "A" });
        var r2 = await Rec(w.Clerk, form, new { customer = "دوم", amount = 200, branch = "A" });
        var r3 = await Rec(w.Clerk, form, new { customer = "سوم", amount = 300, branch = "B" });
        // someone changes r2 after the clerk chose it (the clerk saw version 1)
        await AutomationWorld.Update(w.Admin, form, r2.Id, new { customer = "دوم", amount = 250, branch = "A" });

        var started = await Start(w.Clerk, form, new
        {
            action = "set",
            records = new[] { new { id = r1.Id, version = 1 }, new { id = r2.Id, version = 1 }, new { id = r3.Id, version = 1 } },
            set = Set(("branch", "B")),
        });
        Assert.Equal("queued", Str(started["status"]));
        Assert.Equal(3, Int(started["total"]));
        Assert.Equal("شعبه", Str(started["changes"]![0]!["label"]));
        Assert.Equal("ب", Str(started["changes"]![0]!["value"]));
        var bulk = Id(started);
        Assert.Equal(1, await RunBulk());

        var done = await Summary(w.Clerk, form, bulk);
        Assert.Equal("done", Str(done["status"]));
        Assert.Equal((3, 1, 1, 1, 0), (Int(done["processed"]), Int(done["succeeded"]), Int(done["unchanged"]), Int(done["failed"]), Int(done["skipped"])));
        Assert.Equal("B", Str((await Data(r1.Id))["branch"]));
        Assert.Equal("A", Str((await Data(r2.Id))["branch"]));          // changed since it was chosen: left alone
        Assert.Equal(1, await Version(r3.Id));                          // already B: no new version
        // r1 went through the save of an edit: a new version, its history and audit as the clerk
        Assert.Equal(2, await Version(r1.Id));
        var history = await app.Database.Db.Query<(string Action, Guid? By, JsonObject Changes)>(
            "select action, changed_by, changes from forms.record_history where record_id = @id order by id", new { id = r1.Id });
        Assert.Equal("update", history.Last().Action);
        Assert.Equal(w.ClerkId, history.Last().By);
        Assert.True(history.Last().Changes.ContainsKey("branch"));
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'record.updated' and object_id = @id", new { id = r1.Id.ToString() }));

        var items = await Items(w.Clerk, form, bulk);
        Assert.Equal(new[] { "done", "failed", "unchanged" }, items.Select(i => Str(i["status"])).ToArray());
        Assert.Equal(BulkOps.Changed, Str(items[1]["message"]));
        Assert.All(items, i => Assert.True(i["readable"]!.GetValue<bool>()));
        Assert.Equal(r1.Number, Str(items[0]["number"]));
        var failed = Assert.Single(await Items(w.Clerk, form, bulk, "failed"));
        Assert.Equal(r2.Id.ToString(), Str(failed["recordId"]));

        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'records.bulk_started' and object_id = @form", new { form = form.ToString() }));
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'records.bulk_finished' and object_id = @form", new { form = form.ToString() }));
        // the operation is the clerk's: nobody else sees or stops it
        Assert.Equal(HttpStatusCode.NotFound, (await w.Designer.GetAsync($"/api/forms/{form}/records/bulk/{bulk}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Designer.PostAsync($"/api/forms/{form}/records/bulk/{bulk}/cancel", null)).StatusCode);
        Assert.Contains((await w.Clerk.GetJson($"/api/forms/{form}/records/bulk")).AsArray(), b => Str(b!["id"]) == bulk.ToString());
    }

    [DbFact]
    public async Task RecordsThePersonMayNotReadOrChangeAreNeitherChangedNorNamed()
    {
        var w = await World();
        var form = await w.Loan("bulksec");
        var a1 = await Rec(w.Admin, form, new { customer = "الف۱", amount = 100, branch = "A" });
        var a2 = await Rec(w.Admin, form, new { customer = "الف۲", amount = 60, branch = "A" });
        var b1 = await Rec(w.Admin, form, new { customer = "ب۱", amount = 100, branch = "B" });
        var inCase = await Rec(w.Admin, form, new { customer = "پرونده", amount = 100, branch = "A" });
        // a record of a process case changes from the kartable (not from the records page) unless one designs the list
        await app.Database.Db.Exec("update forms.records set process_instance_id = gen_random_uuid() where id = @id", new { id = inCase.Id });
        var (_, teller) = await Person("b_teller", form, w, BuiltinLevels.ContributeLevel.Id, """{"field":"branch","op":"eq","value":"A"}""");

        var bulk = Id(await Start(teller, form, new
        {
            action = "set",
            records = new object[] { new { id = a1.Id }, new { id = b1.Id }, new { id = inCase.Id }, new { id = Guid.NewGuid() } },
            set = Set(("amount", 999)),
        }));
        await RunBulk();
        var items = await Items(teller, form, bulk);
        Assert.Equal(new[] { "done", "failed", "failed", "failed" }, items.Select(i => Str(i["status"])).ToArray());
        // one reason for a record they cannot read and one that does not exist: nothing tells them apart
        Assert.Equal(BulkOps.NotReadable, Str(items[1]["message"]));
        Assert.Equal(BulkOps.NotReadable, Str(items[3]["message"]));
        Assert.Contains("پرونده", Str(items[2]["message"]));
        Assert.False(items[1]["readable"]!.GetValue<bool>());
        Assert.Null(items[1]["number"]);
        Assert.Null(items[1]["title"]);
        Assert.Equal(a1.Number, Str(items[0]["number"]));
        Assert.Equal(999, (await Data(a1.Id))["amount"]!.GetValue<double>());
        Assert.Equal(100, (await Data(b1.Id))["amount"]!.GetValue<double>());
        Assert.Equal(100, (await Data(inCase.Id))["amount"]!.GetValue<double>());
        Assert.Equal(1, await Version(b1.Id));

        // all matching a query: only what the list shows them (their rows), RQL included
        var all = await Start(teller, form, new { action = "watch", query = new { } });
        Assert.Equal(3, Int(all["total"]));
        var big = await Start(teller, form, new { action = "watch", query = new { rql = "amount > 80" } });
        Assert.Equal(2, Int(big["total"]));                              // a1 (999) and the case record (100); a2 (60) and b1 are not theirs
        await RunBulk();
        var watched = (await app.Database.Db.Query<Guid>("""
            select record_id from forms.record_watchers w join iam.users u on u.id = w.user_id where u.username = 'b_teller' and w.watching
            """)).ToHashSet();
        Assert.Equal(new HashSet<Guid> { a1.Id, a2.Id, inCase.Id }, watched);
        // the export of chosen records holds only those they can read
        var csv = await (await teller.PostAsJsonAsync($"/api/forms/{form}/records/export", new { format = "csv", ids = new[] { a1.Id, b1.Id } })).Content.ReadAsStringAsync();
        Assert.Contains(a1.Number!, csv);
        Assert.DoesNotContain(b1.Number!, csv);
        Assert.DoesNotContain(a2.Number!, csv);
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'forms.exported' and object_id = @form and (details->>'selected')::int = 2",
            new { form = form.ToString() }));
    }

    [DbFact]
    public async Task FailuresAreReportedPerRecordInPersian()
    {
        var w = await World();
        var form = await w.Loan("bulkstatus");
        var empty = await Rec(w.Clerk, form, new { amount = 10 }, "draft");                 // «مشتری» is required to submit
        var ready = await Rec(w.Clerk, form, new { customer = "آماده", amount = 20 }, "draft");
        var submitted = await Rec(w.Clerk, form, new { customer = "ثبت‌شده", amount = 30 });

        var bulk = Id(await Start(w.Clerk, form, new
        {
            action = "set",
            records = new[] { new { id = empty.Id, version = 1 }, new { id = ready.Id, version = 1 }, new { id = submitted.Id, version = 1 } },
            set = Set(("$status", "submitted")),
        }));
        await RunBulk();
        var items = await Items(w.Clerk, form, bulk);
        Assert.Equal(new[] { "failed", "done", "unchanged" }, items.Select(i => Str(i["status"])).ToArray());
        Assert.Equal("«مشتری» لازم است.", Str(items[0]["message"]));
        Assert.Equal("draft", (await app.RecordMeta(empty.Id)).Status);
        Assert.Equal("submitted", (await app.RecordMeta(ready.Id)).Status);
        Assert.NotNull(await app.Database.Db.Scalar<string?>("select number from forms.records where id = @id", new { id = ready.Id }));
        var summary = await Summary(w.Clerk, form, bulk);
        Assert.Equal("وضعیت", Str(summary["changes"]![0]!["label"]));
        Assert.Equal("ثبت‌شده", Str(summary["changes"]![0]!["value"]));

        // the person who started it hears once, with the way to the report
        var notes = await app.Database.Db.Query<(string Title, string? Body, string? Link)>(
            "select title, body, link from core.notifications where user_id = @me and kind = 'forms.bulk' and link like @link",
            new { me = w.ClerkId, link = $"%bulk={bulk}" });
        var note = Assert.Single(notes);
        Assert.Contains("۱ رکورد انجام شد", note.Body);
        Assert.Contains("۱ بدون تغییر", note.Body);
        Assert.Contains("۱ ناموفق", note.Body);
    }

    [DbFact]
    public async Task AFieldLockedInARecordsStateIsNotChangedInThatRecord()
    {
        var w = await World();
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"bulklock_{Guid.NewGuid().ToString("N")[..6]}", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"stage","label":"مرحله","options":[{"value":"new","label":"تازه"},{"value":"approved","label":"تأییدشده"}]},
              {"type":"textarea","key":"note","label":"یادداشت","readOnlyIf":"stage == 'approved'"}
            ]}
            """);
        var open = await Rec(w.Clerk, form, new { customer = "باز", stage = "new", note = "قبلی" });
        var closed = await Rec(w.Clerk, form, new { customer = "بسته", stage = "new", note = "قبلی" });
        var approve = await w.Clerk.PatchAsJsonAsync($"/api/forms/{form}/records/{closed.Id}", new { set = new { stage = "approved" }, expectedVersion = 1 });
        approve.EnsureSuccessStatusCode();                                                    // the note is locked in this record from now on

        // the field is not locked for the form (the check before the operation lets it through): each record decides
        var bulk = Id(await Start(w.Clerk, form, new { action = "set", query = new { }, set = Set(("note", "بازبینی شد")) }));
        await RunBulk();
        var items = (await Items(w.Clerk, form, bulk)).ToDictionary(i => Str(i["recordId"])!);
        Assert.Equal("done", Str(items[open.Id.ToString()]["status"]));
        Assert.Equal("failed", Str(items[closed.Id.ToString()]["status"]));
        Assert.Equal("«یادداشت» در این وضعیت رکورد قابل ویرایش نیست.", Str(items[closed.Id.ToString()]["message"]));
        Assert.Equal("بازبینی شد", Str((await Data(open.Id))["note"]));
        Assert.Equal("قبلی", Str((await Data(closed.Id))["note"]));
        Assert.Equal(2, await Version(closed.Id));                                            // no new version, no history
        Assert.Equal(0, await app.Count("select count(*) from forms.record_history where record_id = @id and version > 2", new { id = closed.Id }));
    }

    [DbFact]
    public async Task WhatHoldsForEveryRecordIsCheckedBeforeAnyIsTouched()
    {
        var w = await World();
        var form = await w.Loan("bulkcheck");
        var r = await Rec(w.Clerk, form, new { customer = "یک", amount = 1 });
        var one = new[] { new { id = r.Id, version = 1 } };
        async Task<(HttpStatusCode Status, string Title)> Refused(object body)
        {
            var response = await TryStart(w.Clerk, form, body);
            return (response.StatusCode, Str((await FormsKit.ErrorBody(response))["title"]) ?? "");
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Refused(new { action = "rename", records = one })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Refused(new { action = "watch" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Refused(new { action = "watch", records = one, query = new { } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Refused(new { action = "set", records = one, set = Set(("nope", 1)) })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Refused(new { action = "set", records = one, set = Set(("$createdBy", "x")) })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Refused(new { action = "set", records = one, set = Set(("$owner", w.ManagerId.ToString()), ("note", "x")) })).Status);
        var notANumber = await Refused(new { action = "set", records = one, set = Set(("amount", "زیاد")) });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "«مبلغ»: عدد درست نیست."), notANumber);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Refused(new { action = "set", records = one, set = Set(("$owner", Guid.NewGuid().ToString())) })).Status);
        var mention = await Refused(new { action = "comment", records = one, comment = "@a_admin لطفاً ببینید" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mention.Status);
        Assert.Contains("@", mention.Title);
        // the selection is capped, never cut short
        var tooMany = await Refused(new { action = "watch", records = Enumerable.Range(0, BulkOps.MaxRecords + 1).Select(_ => new { id = Guid.NewGuid() }).ToArray() });
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.Status);
        Assert.Contains("۵٬۰۰۰", tooMany.Title);
        Assert.Equal(0, await app.Count("select count(*) from forms.bulk_ops where form_id = @form", new { form }));
        Assert.Equal(1, await Version(r.Id));

        // a few operations at a time per person
        var (_, busy) = await Person("b_busy", form, w, BuiltinLevels.ContributeLevel.Id);
        var open = new List<Guid>();
        for (var i = 0; i < BulkOps.MaxOpen; i++) open.Add(Id(await Start(busy, form, new { action = "watch", records = one })));
        var fourth = await TryStart(busy, form, new { action = "watch", records = one });
        Assert.Equal(HttpStatusCode.TooManyRequests, fourth.StatusCode);
        // cancelled while still waiting in the queue: finished at once, nothing done
        foreach (var b in open)
        {
            var cancelled = await (await busy.PostAsync($"/api/forms/{form}/records/bulk/{b}/cancel", null)).Json();
            Assert.Equal("cancelled", Str(cancelled["status"]));
            Assert.Equal(1, Int(cancelled["skipped"]));
        }
        Assert.Equal(0, await RunBulk());
        Assert.Equal(HttpStatusCode.OK, (await TryStart(busy, form, new { action = "watch", records = one })).StatusCode);
        await RunBulk();
    }

    [DbFact]
    public async Task AStartIsRefusedWhileThePersonsQueueIsFullAndNothingIsKept()
    {
        var w = await World();
        var form = await w.Loan("bulkfull");
        var (who, client) = await Person("b_full", form, w, BuiltinLevels.ContributeLevel.Id);
        var r = await Rec(client, form, new { customer = "یک", amount = 1 });
        var watch = new { action = "watch", records = new[] { new { id = r.Id, version = 1 } } };
        var settings = app.Services.GetRequiredService<SettingsService>();
        // the person's own work already waiting in the engine lane (paused in these tests: no worker takes it)
        await app.Database.Db.Exec("""
            insert into core.jobs (id, lane, kind, owner_id, run_at)
            select gen_random_uuid(), 'engine', 'test.backlog', @who, now() from generate_series(1, 10)
            """, new { who });
        await settings.Update<QueueSettings>(q => q.MaxQueuedPerOwner = 10, null);
        try
        {
            var refused = await TryStart(client, form, watch);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.Equal("queue_full", Str((await FormsKit.ErrorBody(refused))["code"]));
            Assert.NotNull(refused.Headers.RetryAfter);
            // refused whole: no operation, no items and no audit row are left behind
            Assert.Equal(0, await app.Count("select count(*) from forms.bulk_ops where created_by = @who", new { who }));
            Assert.Equal(0, await app.Count("select count(*) from core.audit_log where action = 'records.bulk_started' and object_id = @form", new { form = form.ToString() }));
        }
        finally
        {
            await settings.Update<QueueSettings>(q => q.MaxQueuedPerOwner = 0, null);
            await app.Database.Db.Exec("delete from core.jobs where kind = 'test.backlog'");
        }
        // with room again the same start goes through
        Assert.Equal(HttpStatusCode.OK, (await TryStart(client, form, watch)).StatusCode);
        await RunBulk();
    }

    [DbFact]
    public async Task AtMostThreeOperationsAreUnderWayPerPersonAlsoWhenStartedTogether()
    {
        var w = await World();
        var form = await w.Loan("bulktogether");
        var (who, client) = await Person("b_together", form, w, BuiltinLevels.ContributeLevel.Id);
        var r = await Rec(client, form, new { customer = "یک", amount = 1 });
        // a double click or a script: starts sent together are counted one after another, never all against the same count
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            TryStart(client, form, new { action = "watch", records = new[] { new { id = r.Id, version = 1 } } })));
        Assert.Equal(BulkOps.MaxOpen, answers.Count(a => a.StatusCode == HttpStatusCode.OK));
        foreach (var refused in answers.Where(a => a.StatusCode != HttpStatusCode.OK))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.Contains("در جریان است", Str((await FormsKit.ErrorBody(refused))["title"]));
        }
        Assert.Equal(BulkOps.MaxOpen, await app.Count("select count(*) from forms.bulk_ops where created_by = @who and status in ('queued', 'running')", new { who }));
        await RunBulk();
    }

    // ------------------------------------------------------------------------------------------ batches and cancel

    [DbFact]
    public async Task ARunChangesAtMostABatchAndCancelStopsBeforeTheNextRecord()
    {
        var w = await World();
        var form = await w.Loan("bulkbatch");
        var ids = new List<Guid>();
        for (var i = 0; i < BulkOps.Batch + 10; i++) ids.Add((await Rec(w.Clerk, form, new { customer = "م" + i, amount = i })).Id);
        var started = await Start(w.Clerk, form, new { action = "set", query = new { sort = "amount:asc" }, set = Set(("note", "گروهی")) });
        Assert.Equal(BulkOps.Batch + 10, Int(started["total"]));
        var bulk = Id(started);

        Assert.Equal(1, await RunBulk(runs: 1));
        var progress = await Summary(w.Clerk, form, bulk);
        Assert.Equal("running", Str(progress["status"]));
        var processed = Int(progress["processed"]);
        Assert.InRange(processed, 1, BulkOps.Batch);
        Assert.Equal(processed, Int(progress["succeeded"]));

        var cancelled = await (await w.Clerk.PostAsync($"/api/forms/{form}/records/bulk/{bulk}/cancel", null)).Json();
        Assert.Equal("cancelled", Str(cancelled["status"]));
        Assert.Equal(BulkOps.Batch + 10 - processed, Int(cancelled["skipped"]));
        Assert.Equal(BulkOps.Batch + 10, Int(cancelled["processed"]));
        Assert.Equal(0, await RunBulk());
        var noted = await app.Database.Db.Query<Guid>("select id from forms.records where form_id = @form and data->>'note' = 'گروهی'", new { form });
        Assert.Equal(processed, noted.Count());
        var skipped = await Items(w.Clerk, form, bulk, "skipped");
        Assert.Equal(BulkOps.Batch + 10 - processed, skipped.Count);
        Assert.All(skipped, s => Assert.Equal(BulkOps.CancelledItem, Str(s["message"])));
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'records.bulk_cancelled' and object_id = @form", new { form = form.ToString() }));

        // cancelling a running operation: the job sees it before its next record
        var second = Id(await Start(w.Clerk, form, new { action = "unwatch", query = new { } }));
        await app.Database.Db.Exec("update core.jobs set status = 'running' where kind = 'forms.bulk' and status = 'queued'");
        var asked = await (await w.Clerk.PostAsync($"/api/forms/{form}/records/bulk/{second}/cancel", null)).Json();
        Assert.True(asked["cancelRequested"]!.GetValue<bool>());
        Assert.Equal("queued", Str(asked["status"]));
        await app.Database.Db.Exec("update core.jobs set status = 'queued' where kind = 'forms.bulk' and status = 'running'");
        await RunBulk();
        var after = await Summary(w.Clerk, form, second);
        Assert.Equal("cancelled", Str(after["status"]));
        Assert.Equal(0, Int(after["succeeded"]));
    }

    // ------------------------------------------------------------------------------------------ operations that stop

    [DbFact]
    public async Task AnOperationWhoseJobStopsIsFinishedAsStopped()
    {
        var w = await World();
        var form = await w.Loan("bulkstop");
        var r1 = await Rec(w.Clerk, form, new { customer = "یکم", amount = 100, branch = "A" });
        (await w.Manager.PostAsync($"/api/forms/{form}/records/{r1.Id}/watch", null)).EnsureSuccessStatusCode();
        await app.Database.Db.Exec("delete from forms.watch_events where record_id = @id", new { id = r1.Id });
        var bulk = Id(await Start(w.Clerk, form, new { action = "set", records = FirstThenMissing(r1.Id), set = Set(("note", "گروهی")) }));
        Assert.Equal(1, await RunBulk(runs: 1));
        Assert.Equal("گروهی", Str((await Data(r1.Id))["note"]));                         // r1 changed in the first run

        // the queue's operator cancels the job between two runs (Admin → صف → لغو): it never runs again
        (await w.Admin.PostAsync($"/api/admin/queue/jobs/{await JobOf(bulk)}/cancel", null)).EnsureSuccessStatusCode();
        Assert.Equal(0, await RunBulk());
        Assert.Equal(1, await Sweep());
        Assert.Equal(0, await Sweep());                                                  // once

        var summary = await Summary(w.Clerk, form, bulk);
        Assert.Equal("failed", Str(summary["status"]));
        Assert.Equal(BulkOps.Stalled, Str(summary["error"]));
        Assert.NotNull(summary["finishedAt"]);
        Assert.Equal(Int(summary["total"]), Int(summary["processed"]));
        Assert.Equal((1, BulkOps.Batch + 10 - Int(summary["failed"])), (Int(summary["succeeded"]), Int(summary["skipped"])));
        // the rest are reported as not done, none left «در انتظار»
        Assert.Empty(await Items(w.Clerk, form, bulk, "pending"));
        var skipped = await Items(w.Clerk, form, bulk, "skipped");
        Assert.Equal(Int(summary["skipped"]), skipped.Count);
        Assert.All(skipped, s => Assert.Equal(BulkOps.StalledItem, Str(s["message"])));
        // the stop is audited, the person who started it is told, the watcher of r1 hears of its change once
        Assert.Equal(1, await Audited("records.bulk_failed", bulk));
        var told = Assert.Single(await BulkNotes(w.ClerkId, bulk));
        Assert.Contains("متوقف شد", told.Title);
        Assert.Contains(BulkOps.Stalled, told.Body);
        await Digest();
        var note = Assert.Single(await WatchNotes(w.ManagerId, form));
        Assert.Contains("«یادداشت»", note.Body);
        // kept as long as every finished operation, then removed with its report
        await app.Database.Db.Exec("update forms.bulk_ops set finished_at = now() - interval '31 days' where id = @bulk", new { bulk });
        await app.WithScope(sp => sp.GetRequiredService<BulkCleanupJob>().Handle(new JobContext
        {
            Id = Guid.NewGuid(), Kind = BulkCleanupJob.KindName, Lane = Lanes.System, Payload = [], Attempt = 1, MaxAttempts = 1, Services = sp,
        }, default));
        Assert.Equal(0, await app.Count("select count(*) from forms.bulk_items where bulk_id = @bulk", new { bulk }));

        // a job whose attempts ran out (dead): the same; a cancellation the person asked for stays theirs, without a notice
        var r2 = await Rec(w.Clerk, form, new { customer = "دوم", amount = 200, branch = "A" });
        var dead = Id(await Start(w.Clerk, form, new { action = "set", records = FirstThenMissing(r2.Id), set = Set(("note", "دوباره")) }));
        await RunBulk(runs: 1);
        await app.Database.Db.Exec("update core.jobs set status = 'dead', finished_at = now(), last_error = 'boom' where id = @job", new { job = await JobOf(dead) });
        var asked = Id(await Start(w.Clerk, form, new { action = "unwatch", records = FirstThenMissing(r2.Id) }));
        await app.Database.Db.Exec("update forms.bulk_ops set cancel_requested = true where id = @asked", new { asked });
        await app.Database.Db.Exec("update core.jobs set status = 'failed', finished_at = now(), last_error = 'لغو شد.' where id = @job", new { job = await JobOf(asked) });
        Assert.Equal(2, await Sweep());
        var stopped = await Summary(w.Clerk, form, dead);
        Assert.Equal(("failed", BulkOps.Stalled), (Str(stopped["status"]), Str(stopped["error"])));
        Assert.Single(await BulkNotes(w.ClerkId, dead));
        var cancelled = await Summary(w.Clerk, form, asked);
        Assert.Equal("cancelled", Str(cancelled["status"]));
        Assert.All(await Items(w.Clerk, form, asked, "skipped"), s => Assert.Equal(BulkOps.CancelledItem, Str(s["message"])));
        Assert.Equal(1, await Audited("records.bulk_cancelled", asked));
        Assert.Empty(await BulkNotes(w.ClerkId, asked));
    }

    [DbFact]
    public async Task AnOperationShownAsStoppedNeverChangesRecordsAfterwards()
    {
        var w = await World();
        var form = await w.Loan("bulkresume");
        var (_, person) = await Person("b_resume", form, w, BuiltinLevels.ContributeLevel.Id);
        var r1 = await Rec(person, form, new { customer = "یکم", amount = 100, branch = "A" });
        var r2 = await Rec(person, form, new { customer = "دوم", amount = 200, branch = "A" });
        var records = FirstThenMissing(r1.Id, BulkOps.Batch + 5);
        records.Add(new { id = r2.Id, version = 1 });
        var bulk = Id(await Start(person, form, new { action = "set", records, set = Set(("note", "گروهی")) }));
        Assert.Equal(1, await RunBulk(runs: 1));
        var job = await JobOf(bulk);
        (await w.Admin.PostAsync($"/api/admin/queue/jobs/{job}/cancel", null)).EnsureSuccessStatusCode();

        // not finished yet, so shown as under way — never as stopped while its job may still be given back — and counted so
        Assert.Equal("running", Str((await Summary(person, form, bulk))["status"]));
        var watchOne = new { action = "watch", records = new[] { new { id = r1.Id, version = 1 } } };
        for (var i = 1; i < BulkOps.MaxOpen; i++) await Start(person, form, watchOne);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await TryStart(person, form, watchOne)).StatusCode);
        Assert.Equal(BulkOps.MaxOpen - 1, await RunBulk());

        // finished as stopped: what the person is shown from now on holds — the queue's operator retrying the job later
        // changes nothing
        Assert.Equal(1, await Sweep());
        var stopped = await Summary(person, form, bulk);
        Assert.Equal(("failed", BulkOps.Stalled), (Str(stopped["status"]), Str(stopped["error"])));
        (await w.Admin.PostAsync($"/api/admin/queue/jobs/{job}/retry", null)).EnsureSuccessStatusCode();
        Assert.Equal(1, await RunBulk());
        Assert.Null((await Data(r2.Id))["note"]);
        var after = await Summary(person, form, bulk);
        Assert.Equal(("failed", Int(stopped["succeeded"]), Int(stopped["skipped"])), (Str(after["status"]), Int(after["succeeded"]), Int(after["skipped"])));
        Assert.Equal(BulkOps.StalledItem, Str((await Items(person, form, bulk, "skipped")).Last()["message"]));

        // given back before it was finished: the operation carries on to its end
        var again = Id(await Start(person, form, new { action = "set", records, set = Set(("note", "دوباره")) }));
        Assert.Equal(1, await RunBulk(runs: 1));
        var job2 = await JobOf(again);
        (await w.Admin.PostAsync($"/api/admin/queue/jobs/{job2}/cancel", null)).EnsureSuccessStatusCode();
        (await w.Admin.PostAsync($"/api/admin/queue/jobs/{job2}/retry", null)).EnsureSuccessStatusCode();
        Assert.Equal(0, await Sweep());
        await RunBulk();
        Assert.Equal("done", Str((await Summary(person, form, again))["status"]));
        Assert.Equal("دوباره", Str((await Data(r2.Id))["note"]));
    }

    [DbFact]
    public async Task WhenThePersonIsDisabledMidwayTheWatchersOfTheChangedRecordsAreStillTold()
    {
        var w = await World();
        var form = await w.Loan("bulkgone");
        var (leaverId, leaver) = await Person("b_leaver", form, w, BuiltinLevels.ContributeLevel.Id);
        var r1 = await Rec(leaver, form, new { customer = "یکم", amount = 100, branch = "A" });
        (await w.Manager.PostAsync($"/api/forms/{form}/records/{r1.Id}/watch", null)).EnsureSuccessStatusCode();
        await app.Database.Db.Exec("delete from forms.watch_events where record_id = @id", new { id = r1.Id });
        var bulk = Id(await Start(leaver, form, new { action = "set", records = FirstThenMissing(r1.Id), set = Set(("note", "گروهی")) }));
        Assert.Equal(1, await RunBulk(runs: 1));
        Assert.Equal("گروهی", Str((await Data(r1.Id))["note"]));                         // r1 changed in the first run

        // the directory's sync (or an administrator) disables the person: the job stops before its next record
        await app.Database.Db.Exec("update iam.users set status = 'disabled' where id = @leaverId", new { leaverId });
        await RunBulk();
        var op = await app.Database.Db.One<(string Status, string Error)>("select status, error from forms.bulk_ops where id = @bulk", new { bulk });
        Assert.Equal(("failed", BulkOps.PersonGone), op);
        Assert.Equal(1, await Audited("records.bulk_failed", bulk));
        // the change made before it stopped was theirs: the watcher of r1 hears of it (by their name), once
        await Digest();
        var note = Assert.Single(await WatchNotes(w.ManagerId, form));
        Assert.Contains("«یادداشت»", note.Body);
        Assert.Contains("کاربر b_leaver", note.Body);
        Assert.Contains(r1.Number!, note.Body);
        // an account that is no longer active is not told how it ended
        Assert.Empty(await BulkNotes(leaverId, bulk));
    }

    // ------------------------------------------------------------------------------------------ automation and watchers

    [DbFact]
    public async Task AutomationRunsOncePerRecordAndWatchersHearOnce()
    {
        var w = await World();
        var form = await w.Loan("bulkwatch");
        var rule = await Rules.Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "یادداشت تازه",
            trigger = new { type = "record.updated", fields = new[] { "note" } },
            actions = new object[] { new { type = "setField", field = "counter", mode = "value", value = 1 } },
        });
        var r1 = await Rec(w.Clerk, form, new { customer = "یک", amount = 1, branch = "A" });
        var r2 = await Rec(w.Clerk, form, new { customer = "دو", amount = 2, branch = "A" });
        var r3 = await Rec(w.Clerk, form, new { customer = "سه", amount = 3, branch = "B" });
        var all = new[] { r1.Id, r2.Id, r3.Id };
        await app.Automate();
        // the manager watches all three; a reader of branch A was set to watch all three too (b3 is not theirs to read)
        foreach (var r in all) await w.Manager.PostAsync($"/api/forms/{form}/records/{r}/watch", null);
        var (readerId, _) = await Person("b_reader", form, w, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"A"}""");
        await app.Database.Db.Exec("""
            insert into forms.record_watchers (record_id, user_id, watching, reason) select unnest(@all::uuid[]), @readerId, true, 'manual'
            """, new { all, readerId });
        // what happened before (the records' creation) is not what this test is about
        await app.Database.Db.Exec("delete from forms.watch_events where record_id = any(@all)", new { all });

        var bulk = Id(await Start(w.Clerk, form, new { action = "set", records = all.Select(id => new { id, version = 1 }).ToArray(), set = Set(("note", "گروهی")) }));
        await RunBulk();
        Assert.Equal(3, Int((await Summary(w.Clerk, form, bulk))["succeeded"]));
        // each change's own event is taken out of the debounced per-record notifications
        Assert.Equal(0, await app.Count("""
            select count(*) from forms.watch_events e join forms.record_history h on h.id = e.history_id where h.record_id = any(@all) and h.changed_by = @clerk
            """, new { all, clerk = w.ClerkId }));
        // the operation's notification waits until its records are quiet: what a rule does in reaction is told with it
        await app.WithScope(sp => sp.GetRequiredService<Collaboration>().SendDue(sp.GetRequiredService<Notifier>()));
        Assert.Equal(0, await app.Count("select count(*) from core.notifications where kind = 'forms.watch' and data->>'formId' = @form",
            new { form = form.ToString() }));

        // automation: once per record
        await app.Automate();
        var runs = await app.Runs(rule);
        Assert.Equal(3, runs.Count);
        Assert.Equal(all.ToHashSet(), runs.Select(r => r.RecordId).ToHashSet());
        Assert.All(runs, r => Assert.Equal("ok", r.Status));
        foreach (var id in all) Assert.Equal(1, (await Data(id))["counter"]!.GetValue<double>());

        // one notification per watcher for the operation and what followed it, about the records they can read — the rule's
        // change of each record is not told again record by record
        await Digest();
        var manager = Assert.Single(await WatchNotes(w.ManagerId, form));
        Assert.StartsWith("۳ رکورد", manager.Title);
        Assert.Contains("«یادداشت»", manager.Body);
        Assert.Contains("«شمارنده»", manager.Body);                        // the rule's reaction, told with the change
        Assert.Contains("کارمند شعبه", manager.Body);                      // the manager reads the history (Read level): who changed it
        Assert.Contains(r3.Number!, manager.Body);
        var reader = Assert.Single(await WatchNotes(readerId, form));
        Assert.StartsWith("۲ رکورد", reader.Title);
        Assert.Contains("«شمارنده»", reader.Body);
        Assert.DoesNotContain(r3.Number!, reader.Body);
        // their own change is not news to them; what the rule did after it is, once
        var clerk = Assert.Single(await WatchNotes(w.ClerkId, form));
        Assert.DoesNotContain("«یادداشت»", clerk.Body);
        Assert.Contains("«شمارنده»", clerk.Body);
        await Digest();
        Assert.Single(await WatchNotes(w.ManagerId, form));
        Assert.Single(await WatchNotes(readerId, form));
        Assert.Single(await WatchNotes(w.ClerkId, form));

        // a later change, after the notification: told on its own, as any single change
        await AutomationWorld.Update(w.Admin, form, r1.Id, new { customer = "یک", amount = 10, branch = "A", note = "گروهی", counter = 1 });
        await Digest();
        var notes = await WatchNotes(w.ManagerId, form);
        Assert.Equal(2, notes.Count);
        Assert.Contains("«مبلغ»", notes[1].Body);
    }

    [DbFact]
    public async Task WatchersHearOfAChangeWhoseOneNotificationCouldNotBeKept()
    {
        var w = await World();
        var form = await w.Loan("bulkkept");
        var r1 = await Rec(w.Clerk, form, new { customer = "یکم", amount = 100, branch = "A" });
        var r2 = await Rec(w.Clerk, form, new { customer = "دوم", amount = 200, branch = "A" });
        foreach (var r in new[] { r1.Id, r2.Id }) (await w.Manager.PostAsync($"/api/forms/{form}/records/{r}/watch", null)).EnsureSuccessStatusCode();
        await app.Database.Db.Exec("delete from forms.watch_events where record_id = any(@ids)", new { ids = new[] { r1.Id, r2.Id } });
        // storing the watchers of r1's change fails (a lost connection, a full disk): its change must not be lost to them
        await app.Database.Db.Exec($"""
            create or replace function forms.test_refuse_bulk_watchers() returns trigger language plpgsql as $$ begin raise exception 'refused'; end $$;
            drop trigger if exists test_refuse_bulk_watchers on forms.bulk_items;
            create trigger test_refuse_bulk_watchers before update of watchers on forms.bulk_items for each row
              when (new.record_id = '{r1.Id}' and new.watchers is not null) execute function forms.test_refuse_bulk_watchers();
            """);
        try
        {
            var bulk = Id(await Start(w.Clerk, form, new { action = "set", records = new[] { new { id = r1.Id, version = 1 }, new { id = r2.Id, version = 1 } },
                set = Set(("note", "گروهی")) }));
            await RunBulk();
            var done = await Summary(w.Clerk, form, bulk);
            Assert.Equal(("done", 2), (Str(done["status"]), Int(done["succeeded"])));
        }
        finally
        {
            await app.Database.Db.Exec("""
                drop trigger if exists test_refuse_bulk_watchers on forms.bulk_items;
                drop function if exists forms.test_refuse_bulk_watchers();
                """);
        }
        // r2 in the operation's notification, r1 in its own debounced one: each change told once
        await Digest();
        var notes = await WatchNotes(w.ManagerId, form);
        Assert.Equal(2, notes.Count);
        Assert.Single(notes, n => (n.Title + n.Body).Contains(r1.Number!) && n.Body!.Contains("«یادداشت»"));
        Assert.Single(notes, n => (n.Title + n.Body).Contains(r2.Number!) && n.Body!.Contains("«یادداشت»"));
    }

    [DbFact]
    public async Task AWatcherOfManyChangedRecordsGetsOneNotificationAlsoWhenARuleReacts()
    {
        var w = await World();
        var form = await w.Loan("bulkreact");
        await Rules.Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "یادداشت تازه",
            trigger = new { type = "record.updated", fields = new[] { "note" } },
            actions = new object[] { new { type = "setField", field = "counter", mode = "value", value = 1 } },
        });
        var all = new List<Guid>();
        for (var i = 0; i < 5; i++) all.Add((await Rec(w.Clerk, form, new { customer = "م" + i, amount = i, branch = "A" })).Id);
        await app.Automate();
        foreach (var r in all) (await w.Manager.PostAsync($"/api/forms/{form}/records/{r}/watch", null)).EnsureSuccessStatusCode();
        await app.Database.Db.Exec("delete from forms.watch_events where record_id = any(@all)", new { all = all.ToArray() });

        var bulk = Id(await Start(w.Clerk, form, new { action = "set", records = all.Select(id => new { id, version = 1 }).ToArray(), set = Set(("note", "گروهی")) }));
        await RunBulk();
        Assert.Equal(5, Int((await Summary(w.Clerk, form, bulk))["succeeded"]));
        await app.Automate();
        await Digest();
        var notes = await WatchNotes(w.ManagerId, form);
        Assert.True(notes.Count == 1, $"{notes.Count} notifications: " + string.Join(" || ", notes.Select(n => n.Title + " :: " + n.Body)));
        Assert.StartsWith("۵ رکورد", notes[0].Title);
        Assert.Contains("«یادداشت»", notes[0].Body);
        Assert.Contains("«شمارنده»", notes[0].Body);
    }

    [DbFact]
    public async Task ARecordBroughtBackAndChangedAfterABulkDeletionIsToldOnItsOwn()
    {
        var w = await World();
        var form = await w.Loan("bulkbin");
        var r1 = await Rec(w.Clerk, form, new { customer = "یک", amount = 1 });
        var r2 = await Rec(w.Clerk, form, new { customer = "دو", amount = 2 });
        foreach (var r in new[] { r1.Id, r2.Id }) (await w.Designer.PostAsync($"/api/forms/{form}/records/{r}/watch", null)).EnsureSuccessStatusCode();
        await app.Database.Db.Exec("delete from forms.watch_events where record_id = any(@ids)", new { ids = new[] { r1.Id, r2.Id } });

        var bulk = Id(await Start(w.Clerk, form, new { action = "delete", records = new[] { new { id = r1.Id, version = 1 }, new { id = r2.Id, version = 1 } } }));
        await RunBulk();
        Assert.Equal(2, Int((await Summary(w.Clerk, form, bulk))["succeeded"]));
        // one is brought back and changed before the deletion's notification is sent, which names the records it deleted as
        // they are now (in the recycle bin): the change is told on its own, with the record's return
        (await w.Admin.PostAsJsonAsync($"/api/forms/{form}/records/{r1.Id}/restore", new { })).EnsureSuccessStatusCode();
        await AutomationWorld.Update(w.Admin, form, r1.Id, new { customer = "یک", amount = 10 });
        await Digest();
        var notes = await WatchNotes(w.DesignerId, form);
        var all = string.Join(" || ", notes.Select(n => n.Title + " :: " + n.Body));
        Assert.True(notes.Count == 2, $"{notes.Count} notifications: {all}");
        var deleted = Assert.Single(notes, n => n.Title.EndsWith("حذف شد"));
        Assert.Contains(r2.Number!, deleted.Title + deleted.Body);
        Assert.DoesNotContain(r1.Number!, deleted.Title + deleted.Body);
        var back = Assert.Single(notes, n => (n.Title + n.Body).Contains(r1.Number!));
        Assert.Contains("«مبلغ»", back.Body);
    }

    // ------------------------------------------------------------------------------------------ a board's column

    [DbFact]
    public async Task ABoardColumnMovesAsOneAndPeopleAreNamedByTheDirectory()
    {
        var w = await World();
        var form = await w.Loan("bulkboard");
        var r1 = await Rec(w.Clerk, form, new { customer = "یک", status = "registered", branch = "A" });
        var r2 = await Rec(w.Clerk, form, new { customer = "دو", status = "registered", branch = "B" });
        var r3 = await Rec(w.Clerk, form, new { customer = "سه", status = "approved", branch = "A" });
        var r4 = await Rec(w.Clerk, form, new { customer = "چهار", branch = "A" });

        // the column «ثبت‌شده» (every lane) to «نیاز به تأیید»: the board's own query picks its records
        var column = await Start(w.Clerk, form, new
        {
            action = "set", query = new { group = new { field = "status", values = new[] { "registered" } } }, set = Set(("status", "needs_approval")),
        });
        Assert.Equal(2, Int(column["total"]));
        Assert.Equal("query", Str(column["selection"]));
        await RunBulk();
        Assert.Equal(2, Int((await Summary(w.Clerk, form, Id(column)))["succeeded"]));
        var statuses = new List<string?>();
        foreach (var r in new[] { r1, r2, r3 }) statuses.Add(Str((await Data(r.Id))["status"]));
        Assert.Equal(new string?[] { "needs_approval", "needs_approval", "approved" }, statuses);

        // one cell (column and lane), and «بدون مقدار» as a column: a person given by id, named as the directory names them
        var cell = await Start(w.Clerk, form, new
        {
            action = "set",
            query = new { group = new { field = "status", lane = "branch", values = new string?[] { "needs_approval", null }, lanes = new[] { "A" } } },
            set = Set(("reviewer", w.ClerkId.ToString())),
        });
        Assert.Equal(2, Int(cell["total"]));                               // r1 (needs approval, A) and r4 (no status, A)
        Assert.Equal("کارشناس", Str(cell["changes"]![0]!["label"]));
        Assert.Equal("کارمند شعبه", Str(cell["changes"]![0]!["value"]));
        await RunBulk();
        Assert.Equal(2, Int((await Summary(w.Clerk, form, Id(cell)))["succeeded"]));
        Assert.Equal(w.ClerkId.ToString(), Str((await Data(r4.Id))["reviewer"]!["id"]));
        Assert.Equal("کارمند شعبه", Str((await Data(r1.Id))["reviewer"]!["name"]));
        Assert.Null((await Data(r2.Id))["reviewer"]);

        // nobody by that id: refused before any record is touched
        var nobody = await TryStart(w.Clerk, form, new { action = "set", records = new[] { new { id = r3.Id, version = 1 } }, set = Set(("reviewer", Guid.NewGuid().ToString())) });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, nobody.StatusCode);
        Assert.Equal("مورد انتخاب‌شده در «کارشناس» پیدا نشد.", Str((await FormsKit.ErrorBody(nobody))["title"]));
    }

    // ------------------------------------------------------------------------------------------ the current version

    [DbFact]
    public async Task UpgradeMovesEachRecordToTheCurrentVersionWithTheMappingAndValuesGiven()
    {
        var w = await World();
        var form = await w.Loan("bulkupg");
        var r1 = await Rec(w.Clerk, form, new { customer = "یکم", amount = 100, note = "یادداشت یکم" });
        var r2 = await Rec(w.Clerk, form, new { customer = "دوم", amount = 200 });
        // version 2: «یادداشت» is now «شرح» and a channel is required
        var v2 = AutomationWorld.LoanSchema
            .Replace("""{"type":"textarea","key":"note","label":"یادداشت"},""", """{"type":"textarea","key":"description","label":"شرح"},""", StringComparison.Ordinal)
            .Replace("""{"type":"number","key":"counter","label":"شمارنده"}""", """
                {"type":"number","key":"counter","label":"شمارنده"},
                {"type":"select","key":"channel","label":"کانال","required":true,"options":[{"value":"branch","label":"حضوری"},{"value":"web","label":"اینترنتی"}]}
                """, StringComparison.Ordinal);
        var rev = Int((await w.Admin.GetJson($"/api/forms/{form}"))["draftRev"]);
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(v2), rev });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { });
        var r3 = await Rec(w.Clerk, form, new { customer = "سوم", channel = "web" });
        foreach (var r in new[] { r1.Id, r2.Id }) (await w.Designer.PostAsync($"/api/forms/{form}/records/{r}/watch", null)).EnsureSuccessStatusCode();
        await app.Database.Db.Exec("delete from forms.watch_events where record_id = any(@ids)", new { ids = new[] { r1.Id, r2.Id, r3.Id } });
        var all = new[] { new { id = r1.Id, version = 1 }, new { id = r2.Id, version = 1 }, new { id = r3.Id, version = 1 } };
        var mapping = new[] { new { from = "note", to = "description" } };

        // a mapping that does not hold for the form is refused before any record is touched
        var kept = await TryStart(w.Clerk, form, new { action = "upgrade", records = all, mapping = new[] { new { from = "customer", to = "description" } } });
        Assert.Equal(HttpStatusCode.BadRequest, kept.StatusCode);
        Assert.Contains("«مشتری»", Str((await FormsKit.ErrorBody(kept))["title"]));

        // without a channel the records of version 1 do not hold under version 2: each is reported, none moves
        var missing = Id(await Start(w.Clerk, form, new { action = "upgrade", records = all, mapping }));
        await RunBulk();
        var report = await Items(w.Clerk, form, missing);
        Assert.Equal(new[] { "failed", "failed", "unchanged" }, report.Select(i => Str(i["status"])).ToArray());
        Assert.Contains("کانال", Str(report[0]["message"]));
        Assert.Equal(1, await app.Database.Db.Scalar<int>("select form_version from forms.records where id = @id", new { id = r1.Id }));

        var started = await Start(w.Clerk, form, new { action = "upgrade", records = all, mapping, values = Set(("channel", "branch")) });
        Assert.Equal("upgrade", Str(started["action"]));
        var changes = started["changes"]!.AsArray();
        Assert.Equal(("نسخهٔ فرم", "۲"), (Str(changes[0]!["label"]), Str(changes[0]!["value"])));
        Assert.Equal(("شرح", "از «یادداشت»"), (Str(changes[1]!["label"]), Str(changes[1]!["value"])));
        Assert.Equal(("کانال", "حضوری"), (Str(changes[2]!["label"]), Str(changes[2]!["value"])));
        var bulk = Id(started);
        await RunBulk();

        var done = await Summary(w.Clerk, form, bulk);
        Assert.Equal((3, 2, 1, 0), (Int(done["processed"]), Int(done["succeeded"]), Int(done["unchanged"]), Int(done["failed"])));
        var moved = await Data(r1.Id);
        Assert.Equal(("یادداشت یکم", "branch", "یکم"), (Str(moved["description"]), Str(moved["channel"]), Str(moved["customer"])));
        Assert.False(moved.ContainsKey("note"));
        Assert.Equal(new[] { 2, 2, 2 }, (await app.Database.Db.Query<int>("select form_version from forms.records where id = any(@ids) order by id",
            new { ids = new[] { r1.Id, r2.Id, r3.Id } })).ToArray());
        Assert.Equal("web", Str((await Data(r3.Id))["channel"]));       // already on version 2: as it was
        // each move as the clerk: its history keeps the note and names the versions, audited once per record
        var history = await app.Database.Db.Query<(string Action, Guid? By, JsonObject Changes)>(
            "select action, changed_by, changes from forms.record_history where record_id = @id order by id", new { id = r1.Id });
        Assert.Equal(("upgrade", (Guid?)w.ClerkId), (history.Last().Action, history.Last().By));
        Assert.Equal("یادداشت یکم", Str(history.Last().Changes["note"]!["from"]));
        Assert.Equal((1, 2), (Int(history.Last().Changes["$formVersion"]!["from"]), Int(history.Last().Changes["$formVersion"]!["to"])));
        Assert.Equal(2, await app.Count("select count(*) from core.audit_log where action = 'record.upgraded' and object_id = any(@ids)",
            new { ids = new[] { r1.Id.ToString(), r2.Id.ToString() } }));
        var items = await Items(w.Clerk, form, bulk);
        Assert.Equal(new[] { "done", "done", "unchanged" }, items.Select(i => Str(i["status"])).ToArray());

        // the watchers hear of it once, as a move: not as the values it changed
        await Digest();
        var note = Assert.Single(await WatchNotes(w.DesignerId, form));
        Assert.Contains("به نسخهٔ تازهٔ فرم منتقل", note.Title);
    }

    // ------------------------------------------------------------------------------------------ the other actions

    [DbFact]
    public async Task CommentOwnerWatchAndDeleteGoThroughTheirOwnPaths()
    {
        var w = await World();
        var form = await w.Loan("bulkmore");
        var r1 = await Rec(w.Clerk, form, new { customer = "یک", amount = 1 });
        var r2 = await Rec(w.Clerk, form, new { customer = "دو", amount = 2 });
        var both = new[] { new { id = r1.Id, version = 1 }, new { id = r2.Id, version = 1 } };

        // comment: as on the record page (Read gives Comment); the writer watches from now on
        Assert.Equal("comment", Str((await Start(w.Manager, form, new { action = "comment", records = both, comment = "بررسی شد" }))["action"]));
        await RunBulk();
        Assert.Equal(2, await app.Count("select count(*) from forms.record_comments where record_id = any(@ids) and author_id = @me and body = 'بررسی شد'",
            new { ids = new[] { r1.Id, r2.Id }, me = w.ManagerId }));
        Assert.Equal(2, await app.Count("select count(*) from forms.record_watchers where record_id = any(@ids) and user_id = @me and reason = 'commenter'",
            new { ids = new[] { r1.Id, r2.Id }, me = w.ManagerId }));

        // unwatch, then watch again
        await Start(w.Manager, form, new { action = "unwatch", records = both });
        await RunBulk();
        Assert.Equal(2, await app.Count("select count(*) from forms.record_watchers where record_id = any(@ids) and user_id = @me and not watching",
            new { ids = new[] { r1.Id, r2.Id }, me = w.ManagerId }));
        await Start(w.Manager, form, new { action = "watch", records = both });
        await RunBulk();
        Assert.Equal(2, await app.Count("select count(*) from forms.record_watchers where record_id = any(@ids) and user_id = @me and watching",
            new { ids = new[] { r1.Id, r2.Id }, me = w.ManagerId }));

        // owner: list design rights on each record
        var clerkOwner = Id(await Start(w.Clerk, form, new { action = "set", records = both, set = Set(("$owner", w.ManagerId.ToString())) }));
        await RunBulk();
        var refused = await Items(w.Clerk, form, clerkOwner);
        Assert.All(refused, i => Assert.Equal("تغییر مالک رکورد دسترسی طراحی فهرست می‌خواهد.", Str(i["message"])));
        var designerOwner = await Start(w.Designer, form, new { action = "set", records = both, set = Set(("$owner", w.ManagerId.ToString())) });
        Assert.Equal("مالک", Str(designerOwner["changes"]![0]!["label"]));
        Assert.Equal("مدیر شعبه", Str(designerOwner["changes"]![0]!["value"]));
        await RunBulk();
        Assert.Equal(w.ManagerId, (await app.RecordMeta(r1.Id)).Owner);
        Assert.Equal(w.ManagerId, (await app.RecordMeta(r2.Id)).Owner);

        // delete: Read may not; the clerk may, on the version they saw (r2 changed since: left alone)
        var managerDelete = Id(await Start(w.Manager, form, new { action = "delete", records = new[] { new { id = r1.Id, version = 2 } } }));
        await RunBulk();
        Assert.Equal("اجازهٔ حذف این رکورد را ندارید.", Str((await Items(w.Manager, form, managerDelete)).Single()["message"]));
        var delete = Id(await Start(w.Clerk, form, new { action = "delete", records = new[] { new { id = r1.Id, version = 2 }, new { id = r2.Id, version = 1 } } }));
        await RunBulk();
        var deleted = await Items(w.Clerk, form, delete);
        Assert.Equal(new[] { "done", "failed" }, deleted.Select(i => Str(i["status"])).ToArray());
        Assert.True(deleted[0]["deleted"]!.GetValue<bool>());
        Assert.Equal(BulkOps.Changed, Str(deleted[1]["message"]));
        Assert.NotNull(await app.Database.Db.Scalar<DateTime?>("select deleted_at from forms.records where id = @id", new { id = r1.Id }));
        Assert.Null(await app.Database.Db.Scalar<DateTime?>("select deleted_at from forms.records where id = @id", new { id = r2.Id }));
        Assert.Equal("delete", await app.Database.Db.Scalar<string>("select action from forms.record_history where record_id = @id order by id desc limit 1", new { id = r1.Id }));
    }
}
