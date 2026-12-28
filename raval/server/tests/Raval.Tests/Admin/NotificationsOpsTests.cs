using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Notifications;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

public class NotificationTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task EmailAndSmsDeliveryWithPreferencesAndTemplates()
    {
        await using var smtp = new FakeSmtpServer();
        await using var sms = new FakeSmsGateway();
        await app.User("n_admin", admin: true);
        var admin = await app.Login("n_admin");
        var userId = await app.User("n_user", displayName: "زهرا نوری");
        await app.Db.Exec("update iam.users set email = 'zahra@bank.local', mobile = '09121234567' where id = @userId", new { userId });

        // saved through the settings service (core's PUT /api/admin/settings/{key} currently fails on its audit call)
        var settings = app.Get<SettingsService>();
        await settings.Set(new GeneralSettings { OrgName = "بانک نمونه", PublicUrl = "https://raval.bank.local/" }, null);
        await settings.Set(new NotificationSettings
        {
            EmailEnabled = true, SmtpHost = "127.0.0.1", SmtpPort = smtp.Port, SmtpSsl = false, SmtpUser = "relay", SmtpPassword = "relay-pass",
            FromAddress = "raval@bank.local", FromName = "روال", SmsEnabled = true,
            SmsUrlTemplate = $"http://127.0.0.1:{sms.Port}/send?to={{mobile}}&msg={{text}}&key={{apikey}}", SmsMethod = "GET", SmsApiKey = "sms-secret",
        }, null);
        await settings.Set(new NotificationDeliverySettings { SmsQuietStart = "", SmsQuietEnd = "", SmsMaxLength = 300, EmailFooter = "واحد فناوری" }, null);
        var masked = await admin.GetJson("/api/admin/settings/notifications");
        Assert.Equal(SettingsService.Mask, masked.Str("smtpPassword"));
        // tasks: email by default, SMS too
        await admin.PutJson("/api/admin/notifications/templates/task.assigned", new
        {
            name = "کار تازه", email = true, sms = true, mandatory = false, emailSubject = "کارتابل: {{title}}", emailBody = "{{name}} عزیز،\n{{body}}\n{{link}}", smsText = "{{title}} — {{data.number}}",
        });

        var notifier = app.Services.CreateScope().ServiceProvider.GetRequiredService<Notifier>();
        await notifier.Send(new NotificationInput(userId, "task.assigned", "درخواست وام ۱۲", "لطفاً بررسی کنید.", "/tasks/12", new { number = "1405-12" }));
        Assert.True(await app.Eventually(() => Task.FromResult(!smtp.Messages.IsEmpty && !sms.Requests.IsEmpty)), "email and SMS should arrive");
        smtp.Messages.TryDequeue(out var mail);
        var message = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(mail.Data)));
        Assert.Equal("کارتابل: درخواست وام ۱۲", message.Subject);
        Assert.Contains("zahra@bank.local", mail.To);
        Assert.Contains("زهرا نوری عزیز", message.TextBody);
        Assert.Contains("https://raval.bank.local/tasks/12", message.HtmlBody);
        Assert.Contains("dir=\"rtl\"", message.HtmlBody);
        sms.Requests.TryDequeue(out var request);
        Assert.Contains("to=09121234567", request.RequestLine);
        Assert.Contains("key=sms-secret", request.RequestLine);
        Assert.Contains(Uri.EscapeDataString("درخواست وام ۱۲ — 1405-12"), request.RequestLine);
        var notificationId = await app.Db.Scalar<Guid>("select id from core.notifications where user_id = @userId order by created_at desc limit 1", new { userId });
        Assert.True(await app.Eventually(async () => await app.Db.Scalar<int>("select count(*)::int from core.notification_deliveries where notification_id = @notificationId and status = 'sent'", new { notificationId }) == 2));

        // the person switches email off for this kind: only the SMS goes
        var person = await app.Login("n_user");
        var prefs = await person.GetJson("/api/me/notification-preferences");
        Assert.True(prefs["channels"]!["email"]!.GetValue<bool>());
        await person.PutJson("/api/me/notification-preferences", new { items = new[] { new { kind = "task.assigned", email = false, sms = true } } });
        await notifier.Send(new NotificationInput(userId, "task.assigned", "دومی", null, null, new { number = "2" }));
        Assert.True(await app.Eventually(() => Task.FromResult(!sms.Requests.IsEmpty)));
        await Task.Delay(500);
        Assert.True(smtp.Messages.IsEmpty);

        // mandatory kinds cannot be switched off
        await admin.PutJson("/api/admin/notifications/templates/security.password_reset", new { name = "امنیتی", email = true, sms = false, mandatory = true });
        await person.PutJson("/api/me/notification-preferences", new { items = new[] { new { kind = "*", email = false, sms = false }, new { kind = "security.password_reset", email = false, sms = false } } });
        await notifier.Send(new NotificationInput(userId, "security.password_reset", "گذرواژه بازنشانی شد", Data: new { }));
        Assert.True(await app.Eventually(() => Task.FromResult(!smtp.Messages.IsEmpty)));
        var after = await person.GetJson("/api/me/notification-preferences");
        Assert.True(after["kinds"]!.AsArray().First(k => k!.Str("kind") == "security.password_reset")!["mandatoryEmail"]!.GetValue<bool>());

        // a rejected address is a permanent failure (no retry); test send reports errors without throwing
        var ok = await admin.PostJson("/api/admin/notifications/test", new { channel = "email", to = "ops@bank.local" });
        Assert.True(ok["ok"]!.GetValue<bool>());
        var rejected = await admin.PostJson("/api/admin/notifications/test", new { channel = "email", to = "reject@bank.local" });
        Assert.False(rejected["ok"]!.GetValue<bool>());
        sms.StatusCode = 400;
        var smsFail = await admin.PostJson("/api/admin/notifications/test", new { channel = "sms", to = "09120000000" });
        Assert.False(smsFail["ok"]!.GetValue<bool>());
        var deliveries = await admin.GetJson("/api/admin/notifications/deliveries");
        Assert.True(deliveries["page"]!["total"]!.GetValue<int>() >= 3);

        // disabled people get nothing
        await app.Db.Exec("update iam.users set status = 'disabled' where id = @userId", new { userId });
        smtp.Messages.Clear();
        await notifier.Send(new NotificationInput(userId, "security.password_reset", "x", Data: new { }));
        await Task.Delay(1500);
        Assert.True(smtp.Messages.IsEmpty);
    }

    [DbFact]
    public void TemplatesAndQuietHours()
    {
        var vars = TemplateText.Variables("عنوان", "متن", "/tasks/1", "https://raval.local", "علی", "ali", "بانک", "روال", "task.assigned", JsonNode.Parse("""{"amount": 1200}"""));
        Assert.Equal("علی: عنوان (1200) https://raval.local/tasks/1 []", TemplateText.Render("{{name}}: {{title}} ({{data.amount}}) {{link}} [{{unknown}}]", vars));
        // 23:00 Tehran is inside 22:00–07:00 and the window ends at 07:00 the next morning
        var at = Jalali.FromTehran(new DateTime(2026, 12, 1, 23, 0, 0));
        var until = TemplateText.QuietUntil("22:00", "07:00", at);
        Assert.Equal(new DateTime(2026, 12, 2, 7, 0, 0), Jalali.ToTehran(until!.Value));
        Assert.Null(TemplateText.QuietUntil("22:00", "07:00", Jalali.FromTehran(new DateTime(2026, 12, 1, 12, 0, 0))));
        Assert.Null(TemplateText.QuietUntil("", "", at));
    }
}

public class OperationsTests(AdminApp app) : IClassFixture<AdminApp>
{
    /// <summary>Changes audit rows as only the table's owner (a DBA) can: with its guard switched off for the transaction.</summary>
    private Task AsOwner(string sql, object? args = null) => app.Db.Tx(async (c, tx) =>
    {
        await c.ExecuteAsync(tx.Cmd("alter table core.audit_log disable trigger audit_log_guard"));
        await c.ExecuteAsync(tx.Cmd(sql, args));
        await c.ExecuteAsync(tx.Cmd("alter table core.audit_log enable trigger audit_log_guard"));
    });

    /// <summary>Dates every audit event three years back and unseals it, to be sealed again from the start — as a DBA
    /// rewriting history would have to, the chain heads given out so far go too (they would show the rewrite), and the
    /// sealer is kept out meanwhile (its lock): the server's sealer runs every second, and one that read the chain's end
    /// before the rewrite would seal the newest events after a chain that is no longer there.</summary>
    private async Task RewindAuditLog()
    {
        for (var i = 0; i < 100 && await app.Db.Scalar<bool>("select exists(select 1 from core.jobs where kind = 'admin.audit_head' and status in ('queued', 'running'))"); i++)
            await Task.Delay(100);
        await app.Db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(@k)", new { k = AuditSealer.LockKey }));
            await c.ExecuteAsync(tx.Cmd("alter table core.audit_log disable trigger audit_log_guard"));
            await c.ExecuteAsync(tx.Cmd("alter table core.audit_anchors disable trigger audit_anchors_append_only"));
            await c.ExecuteAsync(tx.Cmd("update core.audit_log set at = now() - interval '3 years', seq = null, prev_hash = null, hash = null"));
            await c.ExecuteAsync(tx.Cmd("delete from core.audit_anchors where kind = 'head'"));
            await c.ExecuteAsync(tx.Cmd("alter table core.audit_anchors enable trigger audit_anchors_append_only"));
            await c.ExecuteAsync(tx.Cmd("alter table core.audit_log enable trigger audit_log_guard"));
        });
        var heads = AuditService.HeadsFolderOf(app.Options.DataDir);
        if (Directory.Exists(heads)) Directory.Delete(heads, true);
    }

    [DbFact]
    public async Task BackupProducesDumpAndBlobMirror()
    {
        app.Options.Db.PgBinDir = TestDb.PgBin;
        await app.User("op_admin", admin: true);
        var admin = await app.Login("op_admin");
        var blob = await app.Get<BlobStore>().Save(new MemoryStream(Encoding.UTF8.GetBytes("سند آزمایشی")), "doc.txt", "text/plain", null);
        var run = await admin.PostJson("/api/admin/backups/run", new { });
        var job = await app.WaitJob(Guid.Parse(run.Str("jobId")), 120);
        Assert.True(job.Status == "done", job.LastError);
        var list = await admin.GetJson("/api/admin/backups");
        var ok = list["items"]!.AsArray().First(b => b!.Str("status") == "ok")!;
        var file = Path.Combine(ok.Str("directory"), ok.Str("fileName"));
        Assert.True(File.Exists(file));
        Assert.True(new FileInfo(file).Length > 1000);
        Assert.Equal("PGDMP", Encoding.ASCII.GetString(File.ReadAllBytes(file)[..5])); // custom-format dump
        Assert.True(File.Exists(Path.ChangeExtension(file, ".json")));
        Assert.True(File.Exists(Path.Combine(ok.Str("directory"), "blobs", blob.StoragePath)));
        Assert.True(ok["exists"]!.GetValue<bool>());

        // a failing dump is recorded and the operators are told
        app.Options.Db.PgBinDir = "/nonexistent";
        var bad = await admin.PostJson("/api/admin/backups/run", new { });
        Assert.Equal("failed", (await app.WaitJob(Guid.Parse(bad.Str("jobId")), 60)).Status);
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.backups where status = 'failed')"));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.notifications where kind = 'backup.failed')"));
        app.Options.Db.PgBinDir = TestDb.PgBin;

        var health = await admin.GetJson("/api/admin/health");
        var checks = health["checks"]!.AsArray().Select(c => c!.Str("key")).ToList();
        foreach (var k in new[] { "db", "disk_data", "disk_backup", "queue", "resources", "ai", "backup", "audit", "tls" }) Assert.Contains(k, checks);
        Assert.Equal("ok", health["checks"]!.AsArray().First(c => c!.Str("key") == "db")!.Str("status"));
        var overview = await admin.GetJson("/api/admin/overview");
        Assert.True(overview["users"]!["active"]!.GetValue<int>() >= 1);
    }

    [DbFact]
    public async Task RetentionKeepsAuditAndArchivesWithCheckpoint()
    {
        await app.User("ret_admin", admin: true);
        var admin = await app.Login("ret_admin");
        var userId = await app.User("ret_user");
        await app.Db.Exec("""
            insert into core.jobs (id, lane, kind, status, finished_at, created_at) values
              (gen_random_uuid(), 'system', 'old.done', 'done', now() - interval '30 days', now() - interval '30 days'),
              (gen_random_uuid(), 'system', 'new.done', 'done', now(), now()),
              (gen_random_uuid(), 'system', 'old.failed', 'failed', now() - interval '90 days', now() - interval '90 days');
            insert into core.notifications (id, user_id, kind, title, created_at) values
              (gen_random_uuid(), @userId, 'x', 'قدیمی', now() - interval '400 days'), (gen_random_uuid(), @userId, 'x', 'تازه', now());
            insert into ai.usage (at, feature, status) values (now() - interval '800 days', 'chat', 'ok'), (now(), 'chat', 'ok');
            """, new { userId });
        // an old chain: every row so far is dated three years back and sealed again from the start
        var audit = app.Get<AuditService>();
        for (var i = 0; i < 5; i++) await audit.Write(app.Ctx(userId), "test.old", "x", i.ToString(), new { i });
        await RewindAuditLog();
        await app.Get<AuditSealer>().SealOnce();
        Assert.True((await admin.PostJson("/api/admin/audit/chain", new { }))["ok"]!.GetValue<bool>());
        var before = await app.Db.Scalar<long>("select count(*) from core.audit_log");

        var r = await admin.PostJson("/api/admin/retention/run", new { });
        Assert.Equal("done", (await app.WaitJob(Guid.Parse(r.Str("jobId")))).Status);
        var kinds = (await app.Db.Query<string>("select kind from core.jobs where kind like '%.done' or kind like '%.failed'")).ToList();
        Assert.DoesNotContain("old.done", kinds);
        Assert.DoesNotContain("old.failed", kinds);
        Assert.Contains("new.done", kinds);
        Assert.Equal(["تازه"], (await app.Db.Query<string>("select title from core.notifications where kind = 'x'")).ToList());
        Assert.Equal(1, await app.Db.Scalar<int>("select count(*)::int from ai.usage where feature = 'chat'"));
        Assert.True(await app.Db.Scalar<long>("select count(*) from core.audit_log") >= before); // never pruned by default

        // with a retention period the old part of the chain is archived and a checkpoint keeps it verifiable
        var retention = await app.Get<SettingsService>().Get<RetentionSettings>();
        retention.AuditYears = 1;
        await app.Get<SettingsService>().Set(retention, null);
        await app.Get<AuditSealer>().SealOnce();
        var r2 = await admin.PostJson("/api/admin/retention/run", new { });
        Assert.Equal("done", (await app.WaitJob(Guid.Parse(r2.Str("jobId")))).Status);
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from core.audit_log where action = 'test.old'"));
        var cp = await app.Db.One<(long Seq, string ArchiveFile, string KeyId)>("select seq, archive_file, key_id from core.audit_checkpoints order by seq desc limit 1");
        Assert.True(cp.Seq > 0);
        Assert.True(File.Exists(cp.ArchiveFile));
        Assert.Equal(app.Get<AuditService>().Key!.Id, cp.KeyId); // signed under the chain key
        await app.Get<AuditSealer>().SealOnce();
        var verify = await admin.PostJson("/api/admin/audit/chain", new { });
        Assert.True(verify["ok"]!.GetValue<bool>(), verify.ToJsonString());
        Assert.Equal(cp.Seq, verify["fromSeq"]!.GetValue<long>());
    }

    [DbFact]
    public async Task AuditChainCoversWhoWhereAndFromWhichBrowser()
    {
        await app.User("ac_admin", admin: true);
        var admin = await app.Login("ac_admin");
        var actorId = await app.User("ac_actor");
        var ctx = new Raval.Core.Auth.UserContext
        {
            Ip = "10.20.30.40", UserAgent = "Mozilla/5.0 (Windows NT 10.0) test",
            User = new Raval.Core.Auth.SessionUser(actorId, "ac_actor", "کاربر آزمون", null, false, true, false, "s"),
        };
        await app.Get<AuditService>().Write(ctx, "permissions.granted", "workspace", "ac-1", new { level = "read" }, Guid.NewGuid());
        await app.Get<AuditSealer>().SealOnce();
        async Task<bool> ChainOk() => (await admin.PostJson("/api/admin/audit/chain", new { }))["ok"]!.GetValue<bool>() && (await app.Get<AuditService>().Verify()).Ok;
        Assert.True(await ChainOk());

        var id = await app.Db.Scalar<long>("select id from core.audit_log where object_id = 'ac-1'");
        var original = await app.Db.One<(string Ip, string UserAgent, string ActorName, Guid WorkspaceId)>(
            "select ip, user_agent, actor_name, workspace_id from core.audit_log where id = @id", new { id });
        foreach (var tamper in new[] { "ip = '10.0.0.5'", "user_agent = null", "actor_name = 'سامانه'", "workspace_id = gen_random_uuid()" })
        {
            await AsOwner($"update core.audit_log set {tamper} where id = @id", new { id });
            Assert.False(await ChainOk(), tamper);
            await AsOwner("update core.audit_log set ip = @Ip, user_agent = @UserAgent, actor_name = @ActorName, workspace_id = @WorkspaceId where id = @id",
                new { id, original.Ip, original.UserAgent, original.ActorName, original.WorkspaceId });
        }
        Assert.True(await ChainOk());
    }

    [Fact]
    public void RowsSealedBeforeVersionTwoKeepTheirHash()
    {
        var at = new DateTime(2026, 5, 1, 8, 30, 0, DateTimeKind.Utc);
        var actor = Guid.NewGuid();
        var prev = new byte[] { 1, 2, 3 };
        var legacy = new AuditService.AuditRow { At = at, ActorId = actor, Action = "a.b", ObjectType = "x", ObjectId = "1", Details = "{\"k\": 1}", Ip = "1.2.3.4", HashVersion = null };
        var expected = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"7|{at:O}|{actor}|a.b|x|1|{{\"k\": 1}}|{Convert.ToHexString(prev)}"));
        Assert.Equal(expected, AuditService.ComputeHash(legacy, 7, prev));
        // version two hashes every column, so the address is no longer free to change
        var v2 = new AuditService.AuditRow { At = at, ActorId = actor, Action = "a.b", ObjectType = "x", ObjectId = "1", Details = "{\"k\": 1}", Ip = "1.2.3.4", HashVersion = 2 };
        var moved = new AuditService.AuditRow { At = at, ActorId = actor, Action = "a.b", ObjectType = "x", ObjectId = "1", Details = "{\"k\": 1}", Ip = "1.2.3.5", HashVersion = 2 };
        Assert.NotEqual(AuditService.ComputeHash(v2, 7, prev), AuditService.ComputeHash(moved, 7, prev));
        // and fields cannot trade text across the separator
        var a = new AuditService.AuditRow { At = at, Action = "x", ActorName = "a|b", ObjectType = "c", HashVersion = 2 };
        var b = new AuditService.AuditRow { At = at, Action = "x", ActorName = "a", ObjectType = "b|c", HashVersion = 2 };
        Assert.NotEqual(AuditService.ComputeHash(a, 1, null), AuditService.ComputeHash(b, 1, null));
    }

    [DbFact]
    public async Task AuditChainTamperingAlertsAuditors()
    {
        await app.User("au_admin", admin: true);
        var auditorId = await app.User("au_auditor", levels: [Raval.Core.Access.BuiltinLevels.Auditor]);
        var admin = await app.Login("au_admin");
        await app.Get<AuditService>().Write(app.Ctx(auditorId), "test.tamper", "x", "1", new { amount = 100 });
        await app.Get<AuditSealer>().SealOnce();
        Assert.True((await admin.PostJson("/api/admin/audit/chain", new { }))["ok"]!.GetValue<bool>());

        var id = await app.Db.Scalar<long>("select id from core.audit_log where action = 'test.tamper'");
        var original = await app.Db.Scalar<string>("select details::text from core.audit_log where id = @id", new { id });
        // sealed before it is changed: SealOnce waits for a run of the server's sealer at work instead of leaving the event to it
        Assert.NotNull(await app.Db.Scalar<long?>("select seq from core.audit_log where id = @id", new { id }));
        await AsOwner("update core.audit_log set details = '{\"amount\": 1}'::jsonb where id = @id", new { id });
        try
        {
            Raval.Core.Jobs.JobOutcome outcome;
            using (var scope = app.Services.CreateScope())
            {
                var job = scope.ServiceProvider.GetRequiredService<Raval.Modules.Admin.AuditVerifyJob>();
                outcome = await job.Handle(new Raval.Core.Jobs.JobContext
                {
                    Id = Guid.NewGuid(), Kind = "admin.audit_verify", Lane = "system", Payload = new JsonObject(), Attempt = 1, MaxAttempts = 1, Services = scope.ServiceProvider,
                }, default);
            }
            // the job's own check, read by its id: the server's checks (the weekly one also runs at its first start) record beside it
            var check = outcome.Result!["id"]!.GetValue<long>();
            var result = await app.Db.One<(bool Ok, string Message)>("select ok, message from core.audit_verifications where id = @check", new { check });
            Assert.False(result.Ok);
            Assert.Contains("تغییر", result.Message);
            Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @auditorId and kind = 'audit.chain_broken')", new { auditorId }));
            // and it is the newest check: it began after the change, whichever check recorded last
            var history = await admin.GetJson("/api/admin/audit/chain/history");
            Assert.False(history["verifications"]![0]!["ok"]!.GetValue<bool>());
        }
        finally
        {
            await AsOwner("update core.audit_log set details = @original::jsonb where id = @id", new { id, original });
        }
        Assert.True((await admin.PostJson("/api/admin/audit/chain", new { }))["ok"]!.GetValue<bool>());

        // search and export for inspectors
        var found = await admin.GetJson("/api/admin/audit/search?q=tamper");
        Assert.True(found["total"]!.GetValue<int>() >= 1);
        var csv = await admin.GetStringAsync("/api/admin/audit/export?format=csv&action=test.");
        Assert.Contains("test.tamper", csv);
        // RFC 4180 line ends whichever system the server runs on
        Assert.EndsWith("\r\n", csv);
        Assert.DoesNotMatch("(?<!\r)\n", csv);
    }

    /// <summary>
    /// Kept heads that are none, where a check stops when it comes to them — it has taken its snapshot of the database
    /// and its date, it has not read the events yet — until <see cref="Go"/>: a check held up halfway, as a long one is.
    /// </summary>
    private sealed class HeldUp : IReadOnlyList<AuditService.KeptHead>
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim go = new();

        /// <summary>The check has come to the heads and waits.</summary>
        public Task Reached => reached.Task;

        public void Go() => go.Set();

        private void Stop()
        {
            reached.TrySetResult();
            go.Wait();
        }

        public int Count { get { Stop(); return 0; } }

        public AuditService.KeptHead this[int index] { get { Stop(); throw new ArgumentOutOfRangeException(nameof(index)); } }

        public IEnumerator<AuditService.KeptHead> GetEnumerator()
        {
            Stop();
            yield break;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// Checks overlap — the weekly one, an auditor's, <c>raval audit-verify</c> — and the newest is the one that began last,
    /// whichever recorded last: a check that began first, read the chain before it was changed (in one snapshot, however
    /// long it took) and ends after a check that began after the change and found it never shows the chain intact above
    /// that one, in the history, on the health page or in the overview.
    /// </summary>
    [DbFact]
    public async Task OverlappingChecksKeepTheOrderTheyBeganIn()
    {
        await app.User("ov_admin", admin: true);
        var admin = await app.Login("ov_admin");
        var chain = app.Get<Raval.Modules.Admin.AuditChainService>();
        var system = Raval.Core.Auth.UserContext.System();
        await app.Get<AuditService>().Write(system, "test.overlap", "x", "1", new { amount = 100 });
        await app.Get<AuditSealer>().SealOnce();
        var id = await app.Db.Scalar<long>("select id from core.audit_log where action = 'test.overlap'");
        var original = await app.Db.Scalar<string>("select details::text from core.audit_log where id = @id", new { id });
        async Task<string> HealthOfTheChain() =>
            (await admin.GetJson("/api/admin/health"))["checks"]!.AsArray().First(c => c!.Str("key") == "audit")!.Str("status");

        // the weekly check begins and is held up halfway: its snapshot and its date taken, the events not read yet ...
        var held = new HeldUp();
        var weekly = Task.Run(() => chain.VerifyAndRecord(system, "scheduled", default, held));
        try
        {
            await held.Reached.WaitAsync(TimeSpan.FromMinutes(2)); // (the time limit only keeps a broken build from hanging)
            await AsOwner("update core.audit_log set details = '{\"amount\": 1}'::jsonb where id = @id", new { id });
            try
            {
                var changed = await app.Db.Scalar<DateTime>("select clock_timestamp()");
                var after = await chain.VerifyAndRecord(system, "manual", default); // ... an auditor's check, begun after the change, finds it ...
                Assert.False(after.Ok);
                held.Go();
                var early = await weekly; // ... and the weekly one ends after it, with the chain as it read it: intact
                Assert.True(early.Ok, early.Message);
                Assert.True(early.Id > after.Id);
                Assert.True(early.At < after.At);
                Assert.True(early.At < changed && changed < after.At, $"{early.At:O} < {changed:O} < {after.At:O}");

                var history = (await admin.GetJson("/api/admin/audit/chain/history"))["verifications"]!.AsArray();
                var ids = history.Select(v => v!["id"]!.GetValue<long>()).ToList();
                Assert.Contains(after.Id!.Value, ids);
                Assert.Contains(early.Id!.Value, ids);
                Assert.True(ids.IndexOf(after.Id!.Value) < ids.IndexOf(early.Id!.Value), string.Join(", ", ids));
                Assert.False(history[0]!["ok"]!.GetValue<bool>());
                Assert.Equal("critical", await HealthOfTheChain());
                Assert.False((await admin.GetJson("/api/admin/overview"))["lastAuditCheck"]!["ok"]!.GetValue<bool>());
            }
            finally
            {
                await AsOwner("update core.audit_log set details = @original::jsonb where id = @id", new { id, original });
            }
        }
        finally
        {
            held.Go();
        }
        Assert.True((await chain.VerifyAndRecord(system, "manual", default)).Ok);
        Assert.NotEqual("critical", await HealthOfTheChain());
    }

    [DbFact]
    public async Task HolidaysCalendar()
    {
        await app.User("h_admin", levels: [Raval.Core.Access.BuiltinLevels.SystemAdmin]);
        var admin = await app.Login("h_admin");
        var import = await admin.PostJson("/api/admin/holidays/import", new
        {
            text = "۱۴۰۶/۰۱/۰۱ نوروز\n1406/01/02 نوروز\n1406-03-14 رحلت امام خمینی\n# توضیح\nنادرست سطر\n1406/12/30 روز بی‌سال",
            replace = false,
        });
        Assert.Equal(3, import["saved"]!.GetValue<int>());
        Assert.Equal(2, import["errors"]!.AsArray().Count);
        var year = await admin.GetJson("/api/admin/holidays?year=1406");
        var items = year["items"]!.AsArray();
        Assert.Contains(items, i => i!.Str("jalali") == "1406/01/01" && i!.Str("title") == "نوروز");
        var day = items.First(i => i!.Str("jalali") == "1406/03/14")!.Str("day");
        await admin.DeleteJson($"/api/admin/holidays/{day}");
        await admin.PostJson("/api/admin/holidays", new { jalali = "1406/07/01", title = "تعطیلی سازمانی", kind = "organizational" });
        var fixedYear = await admin.PostJson("/api/admin/holidays/fixed/1407", new { });
        Assert.True(fixedYear["added"]!.GetValue<int>() >= 8);
        var after = (await admin.GetJson("/api/admin/holidays?year=1406"))["items"]!.AsArray();
        Assert.DoesNotContain(after, i => i!.Str("jalali") == "1406/03/14");
        Assert.Contains(after, i => i!.Str("jalali") == "1406/07/01" && i!.Str("kind") == "organizational");
    }
}

public class SmsGatewayTests
{
    private sealed class DirectHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new HttpClientHandler { UseProxy = false });
    }

    [Fact]
    public async Task PlaceholdersInsideTheMessageStayText()
    {
        await using var gateway = new FakeSmsGateway();
        var sender = new HttpSmsSender(new DirectHttp());
        var s = new NotificationSettings { SmsUrlTemplate = $"http://127.0.0.1:{gateway.Port}/send?k={{apikey}}&note={{text}}", SmsMethod = "POST", SmsApiKey = "gw-secret" };
        var d = new NotificationDeliverySettings
        {
            SmsContentType = "application/json",
            SmsBodyTemplate = """{"user":"raval","pass":"{apikey}","to":"{mobile}","msg":"{text}"}""",
        };
        // a title typed by a user, e.g. a report schedule called "{apikey}"
        await sender.Send(s, d, "09120000000", "روال: گزارش {apikey} برای {mobile}", default);
        Assert.True(gateway.Requests.TryDequeue(out var request));
        var body = JsonNode.Parse(request.Body)!;
        Assert.Equal("gw-secret", body["pass"]!.GetValue<string>());
        Assert.Equal("09120000000", body["to"]!.GetValue<string>());
        Assert.Equal("روال: گزارش {apikey} برای {mobile}", body["msg"]!.GetValue<string>());
        Assert.Single(request.Body.Split("gw-secret").Skip(1));
        Assert.Contains("k=gw-secret", request.RequestLine);
        Assert.DoesNotContain("gw-secret", request.RequestLine.Split("note=")[1]);
    }
}
