using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json.Nodes;
using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Identity;

namespace Raval.Modules.Notifications;

public sealed record TemplateInput(string? Name, bool Email, bool Sms, bool Mandatory, string? EmailSubject, string? EmailBody, string? SmsText);
public sealed record PreferenceItem(string Kind, bool Email, bool Sms);
public sealed record PreferencesInput(List<PreferenceItem>? Items);
public sealed record TestSendInput(string? Channel, string? To, string? Text);

/// <summary>
/// Delivery of notifications by email and SMS (the core "notify.deliver" job), per-person channel preferences per
/// kind, editable templates with {{variables}} and a test send for administrators.
/// </summary>
public sealed class NotificationsModule : IModule
{
    public int Order => 15;
    public string Name => "notifications";

    /// <summary>The test notification an administrator sends themselves («ارسال اعلان آزمایشی»): it goes on every channel
    /// that is on, to the addresses of their profile, whatever the template and their preferences say and past the quiet
    /// hours (<see cref="NotificationDeliverJob"/>) — the step that shows a repaired channel works.</summary>
    public const string TestKind = "system.test";

    /// <summary>The audit event of a direct test send; one that went (<c>ok</c>) on a channel shows it works, as a delivery
    /// that went does (<see cref="Raval.Modules.Admin.DeliveryHealth"/>).</summary>
    public const string TestSentAction = "notifications.test_sent";

    /// <summary>Kinds raised by the platform, with Persian names for the preferences page (modules may raise others).</summary>
    public static readonly IReadOnlyDictionary<string, string> KnownKinds = new Dictionary<string, string>
    {
        ["task.assigned"] = "کار تازه در کارتابل",
        ["task.reminder"] = "یادآوری و تشدید کارها",
        ["access.request"] = "درخواست‌های دسترسی برای تصمیم",
        ["access.request_decided"] = "نتیجهٔ درخواست دسترسی من",
        ["access.review"] = "بازبینی‌های دسترسی",
        ["sod.violation"] = "نقض تفکیک وظایف",
        ["delegation.created"] = "جانشینی",
        ["delegation.revoked"] = "لغو جانشینی",
        ["security.password_reset"] = "بازنشانی گذرواژهٔ من",
        ["security.mfa_reset"] = "بازنشانی ورود دومرحله‌ای من",
        ["security.two_step"] = "ورود دومرحله‌ای حساب من (کد بازیابی، برنامهٔ تازه)",
        ["security.password_expiry"] = "پایان نزدیک عمر گذرواژهٔ من",
        ["security.api_token_expiry"] = "پایان نزدیک عمر توکن API",
        ["security.emergency_access"] = "دسترسی اضطراری و فرمان‌های اضطراری سرور",
        ["audit.chain_broken"] = "هشدار زنجیرهٔ رویدادنگار",
        ["backup.failed"] = "خطای پشتیبان‌گیری",
        ["report.scheduled"] = "گزارش زمان‌بندی‌شده",
        ["report.alert"] = "هشدار دادهٔ گزارش",
        [TestKind] = "اعلان آزمایشی",
    };

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.TryAddSingleton(_ => new Raval.Core.Security.OutboundGuard(options));
        services.AddSingleton<IEmailSender, MailKitEmailSender>();
        services.AddSingleton<ISmsSender, HttpSmsSender>();
        // the gateway's redirects are followed, each hop only where OutboundGuard lets it
        services.AddHttpClient(HttpSmsSender.ClientName).ConfigurePrimaryHttpMessageHandler(sp =>
            sp.GetRequiredService<Raval.Core.Security.OutboundGuard>().Handler(allowRedirects: true));
        services.AddJobHandler<NotificationDeliverJob>();
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var me = api.Group("/me/notification-preferences", "notifications");
        me.MapGet("/", async (UserContext who, Db db, SettingsService settings, CancellationToken ct) => Results.Ok(await Preferences(who.Require().Id, db, settings, ct)));
        me.MapPut("/", async (PreferencesInput input, UserContext who, Db db, AuditService audit, CancellationToken ct) =>
        {
            var uid = who.Require().Id;
            var mandatory = (await db.Query<(string Kind, bool Email, bool Sms)>("select kind, email, sms from core.notification_templates where mandatory", ct: ct))
                .ToDictionary(x => x.Kind);
            await db.Tx(async (c, tx) =>
            {
                foreach (var item in input.Items ?? [])
                {
                    if (string.IsNullOrWhiteSpace(item.Kind) || item.Kind.Length > 100) continue;
                    var m = mandatory.TryGetValue(item.Kind, out var t) ? t : default;
                    await c.ExecuteAsync(tx.Cmd("""
                        insert into core.notification_prefs (user_id, kind, email, sms) values (@uid, @kind, @email, @sms)
                        on conflict (user_id, kind) do update set email = excluded.email, sms = excluded.sms
                        """, new { uid, kind = item.Kind, email = item.Email || m.Email, sms = item.Sms || m.Sms }, ct));
                }
            }, ct);
            await audit.Log(who, "notifications.preferences_changed", "user", uid.ToString(), input, ct: ct);
            return Results.Ok(new { ok = true });
        });

        var g = api.Group("/admin/notifications", "notifications");
        g.MapGet("/templates", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            var rows = await db.Rows("""
                select t.kind, t.name, t.email, t.sms, t.mandatory, t.email_subject, t.email_body, t.sms_text, t.updated_at, u.display_name as updated_by_name
                from core.notification_templates t left join iam.users u on u.id = t.updated_by order by (t.kind = '*') desc, t.kind
                """, ct: ct);
            var have = rows.Select(r => r["kind"]!.GetValue<string>()).ToHashSet();
            var seen = await db.Query<string>("select distinct kind from core.notifications where created_at > now() - interval '90 days'", ct: ct);
            var missing = KnownKinds.Keys.Concat(seen).Where(k => !have.Contains(k)).Distinct().OrderBy(k => k)
                .Select(k => new { kind = k, name = KnownKinds.GetValueOrDefault(k) });
            return Results.Ok(new { templates = rows, kinds = missing });
        });
        g.MapPut("/templates/{kind}", async (string kind, TemplateInput input, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            if (string.IsNullOrWhiteSpace(kind) || kind.Length > 100) throw ApiException.BadRequest("نوع اعلان درست نیست.");
            await db.Exec("""
                insert into core.notification_templates (kind, name, email, sms, mandatory, email_subject, email_body, sms_text, updated_at, updated_by)
                values (@kind, @Name, @Email, @Sms, @Mandatory, @EmailSubject, @EmailBody, @SmsText, now(), @by)
                on conflict (kind) do update set name = excluded.name, email = excluded.email, sms = excluded.sms, mandatory = excluded.mandatory,
                  email_subject = excluded.email_subject, email_body = excluded.email_body, sms_text = excluded.sms_text, updated_at = now(), updated_by = excluded.updated_by
                """, new { kind, input.Name, input.Email, input.Sms, input.Mandatory, input.EmailSubject, input.EmailBody, input.SmsText, by = who.Id }, ct);
            await audit.Log(who, "notifications.template_changed", "notification_template", kind, input, ct: ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/templates/{kind}", async (string kind, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            if (kind == "*") throw ApiException.BadRequest("قالب پیش‌فرض حذف نمی‌شود.");
            await db.Exec("delete from core.notification_templates where kind = @kind", new { kind }, ct);
            await audit.Log(who, "notifications.template_deleted", "notification_template", kind, ct: ct);
            return Results.Ok(new { ok = true });
        });
        // direct send (synchronous) to check the SMTP server or the SMS gateway
        g.MapPost("/test", async (TestSendInput input, UserContext who, AccessService access, SettingsService settings, IEmailSender email, ISmsSender sms,
            AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            var ns = await settings.Get<NotificationSettings>(ct);
            var ds = await settings.Get<NotificationDeliverySettings>(ct);
            var general = await settings.Get<GeneralSettings>(ct);
            var to = IdentityText.Trim(input.To) ?? throw ApiException.BadRequest("گیرنده را وارد کنید.");
            var text = IdentityText.Trim(input.Text) ?? $"پیام آزمایشی {AppInfo.Name} — {general.OrgName}";
            var channel = input.Channel == "sms" ? "sms" : "email";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (channel == "sms")
                {
                    var mobile = IdentityText.NormalizeMobile(to);
                    if (!Core.Persian.IranValidators.Mobile(mobile)) throw ApiException.BadRequest("شمارهٔ همراه درست نیست.");
                    await sms.Send(ns, ds, mobile!, text, ct);
                }
                else
                {
                    if (!IdentityText.EmailPattern().IsMatch(to)) throw ApiException.BadRequest("نشانی ایمیل درست نیست.");
                    await email.Send(ns, ds, new EmailMessage(to, null, $"آزمایش ایمیل {AppInfo.Name}", text, TemplateText.Html(text, null, ds.EmailFooter, general.OrgName)), ct);
                }
                // a send that went shows the channel works: the notifications' health check reads it (DeliveryHealth)
                await audit.Log(who, TestSentAction, null, null, new { channel, to, ok = true }, ct: ct);
                return Results.Ok(new { ok = true, ms = sw.ElapsedMilliseconds });
            }
            catch (DeliveryException e)
            {
                await audit.Log(who, TestSentAction, null, null, new { channel, to, ok = false, error = e.Message }, ct: ct);
                return Results.Ok(new { ok = false, error = e.Message, ms = sw.ElapsedMilliseconds });
            }
        });
        // a real notification to me, delivered through the queue like every other — on every channel that is on (TestKind);
        // the answer says where it goes and which channel cannot reach me
        g.MapPost("/test-me", async (UserContext who, AccessService access, SettingsService settings, Db db, Notifier notifier, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            var ns = await settings.Get<NotificationSettings>(ct);
            var (email, mobile) = await db.One<(string? Email, string? Mobile)>("select email::text, mobile from iam.users where id = @id", new { id = who.Id }, ct);
            await notifier.Send(Notice.Of(who.Id, TestKind, "اعلان آزمایشی", "اگر این پیام را در ایمیل یا پیامک هم دریافت کرده‌اید، ارسال اعلان‌ها درست کار می‌کند.", "/me"), ct);
            var (said, complete) = TestMeAnswer(DeliveryChannels.EmailOn(ns), IdentityText.Trim(email), DeliveryChannels.SmsOn(ns), IdentityText.Trim(mobile));
            return Results.Ok(new { ok = true, complete, message = said });
        });
        g.MapGet("/deliveries", async (string? status, string? channel, int? page, int? pageSize, UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            var p = new PageQuery(page ?? 1, pageSize ?? 50);
            const string where = "where (@status::text is null or d.status = @status) and (@channel::text is null or d.channel = @channel)";
            var args = new { status, channel, p.SafeSize, p.Offset };
            var items = await db.Rows($"""
                select d.notification_id, d.channel, d.status, d.target, d.attempts, d.last_error, d.sent_at, d.updated_at,
                       n.kind, n.title, n.created_at, u.display_name as user_name
                from core.notification_deliveries d join core.notifications n on n.id = d.notification_id left join iam.users u on u.id = n.user_id
                {where} order by d.updated_at desc, d.notification_id desc, d.channel limit @SafeSize offset @Offset
                """, args, ct);
            var total = await db.Scalar<long>($"select count(*) from core.notification_deliveries d {where}", args, ct);
            var stats = await db.Rows("""
                select channel, status, count(*)::int as count from core.notification_deliveries where updated_at > now() - interval '1 day' group by channel, status
                """, ct: ct);
            return Results.Ok(new { page = new Paged<JsonObject>(items, total, p.SafePage, p.SafeSize), lastDay = stats });
        });
    }

    /// <summary>What «ارسال اعلان آزمایشی» says: where the test goes (the addresses of the person's profile, on the channels
    /// that are on) and why a channel that is on does not reach them; <c>complete</c> when every channel that is on goes.</summary>
    internal static (string Message, bool Complete) TestMeAnswer(bool emailOn, string? email, bool smsOn, string? mobile)
    {
        var goes = new List<string>();
        var missing = new List<string>();
        if (emailOn)
        {
            if (email is null) missing.Add("ایمیلی نمی‌رود، چون نشانی ایمیلی در نمایهٔ شما نیست");
            else goes.Add($"ایمیل آن به «{email}»");
        }
        if (smsOn)
        {
            if (mobile is null) missing.Add("پیامکی نمی‌رود، چون شمارهٔ همراهی در نمایهٔ شما نیست");
            else goes.Add($"پیامک آن به «{mobile}»");
        }
        var text = "اعلان آزمایشی فرستاده شد";
        text += goes.Count > 0 ? $"؛ {string.Join(" و ", goes)} می‌رود." : !emailOn && !smsOn ? "؛ ارسال ایمیل و پیامک خاموش است." : ".";
        if (missing.Count > 0)
            text += $" {string.Join(" و ", missing)}؛ برای آزمودن {(missing.Count > 1 ? "آن‌ها" : "آن")}، «ارسال مستقیم به یک نشانی» را به کار ببرید.";
        return (text, missing.Count == 0);
    }

    public static async Task<object> Preferences(Guid userId, Db db, SettingsService settings, CancellationToken ct)
    {
        var ns = await settings.Get<NotificationSettings>(ct);
        var contact = await db.One<(string? Email, string? Mobile)>("select email::text, mobile from iam.users where id = @userId", new { userId }, ct);
        var templates = (await db.Query<(string Kind, string? Name, bool Email, bool Sms, bool Mandatory)>("select kind, name, email, sms, mandatory from core.notification_templates", ct: ct))
            .ToDictionary(x => x.Kind);
        var prefs = (await db.Query<(string Kind, bool Email, bool Sms)>("select kind, email, sms from core.notification_prefs where user_id = @userId", new { userId }, ct))
            .ToDictionary(x => x.Kind);
        var seen = await db.Query<string>("select distinct kind from core.notifications where user_id = @userId and created_at > now() - interval '90 days'", new { userId }, ct);
        var fallback = templates.TryGetValue("*", out var ft) ? ft : ("*", null, true, false, false);
        var hasDefault = prefs.TryGetValue("*", out var mine);
        var defaults = new { email = hasDefault ? mine.Email : fallback.Email, sms = hasDefault ? mine.Sms : fallback.Sms, custom = hasDefault };
        // same order as the delivery job: choice for the kind, the person's default, the kind's template, the default template
        var kinds = KnownKinds.Keys.Concat(templates.Keys).Concat(seen).Where(k => k != "*").Distinct().OrderBy(k => k).Select(k =>
        {
            var t = templates.TryGetValue(k, out var tt) ? tt : fallback;
            var has = prefs.TryGetValue(k, out var p);
            return new
            {
                kind = k,
                name = (templates.ContainsKey(k) ? t.Name : null) ?? KnownKinds.GetValueOrDefault(k) ?? k,
                email = (t.Mandatory && t.Email) || (has ? p.Email : hasDefault ? mine.Email : t.Email),
                sms = (t.Mandatory && t.Sms) || (has ? p.Sms : hasDefault ? mine.Sms : t.Sms),
                mandatoryEmail = t.Mandatory && t.Email,
                mandatorySms = t.Mandatory && t.Sms,
                custom = has,
            };
        });
        return new
        {
            channels = new
            {
                email = ns.EmailEnabled && !string.IsNullOrWhiteSpace(ns.SmtpHost),
                sms = ns.SmsEnabled && !string.IsNullOrWhiteSpace(ns.SmsUrlTemplate),
                emailAddress = contact.Email,
                mobile = contact.Mobile,
            },
            defaults,
            kinds,
        };
    }
}

/// <summary>
/// "notify.deliver": sends one notification by email and/or SMS according to the settings, the template of its kind
/// and the person's preferences. Each channel is recorded in core.notification_deliveries so a retry never sends a
/// channel twice; SMS waits for the end of the quiet hours (mandatory kinds excepted).
/// </summary>
public sealed class NotificationDeliverJob(Db db, SettingsService settings, IEmailSender email, ISmsSender sms, BlobStore blobs,
    IEnumerable<IBlobAccess> readers, AuditService audit, ILogger<NotificationDeliverJob> log) : IJobHandler
{
    public string Kind => "notify.deliver";
    public string Lane => Lanes.Notify;

    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string Kind { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Body { get; set; }
        public string? Link { get; set; }
        public JsonNode? Data { get; set; }
        public string? DisplayName { get; set; }
        public string? Username { get; set; }
        public string? Email { get; set; }
        public string? Mobile { get; set; }
        public string? Status { get; set; }
        public DateTime? DeletedAt { get; set; }
        public Guid? OrgUnitId { get; set; }
        public bool IsSystemAdmin { get; set; }
    }

    private sealed class TemplateRow
    {
        public string Kind { get; set; } = "";
        public bool Email { get; set; }
        public bool Sms { get; set; }
        public bool Mandatory { get; set; }
        public string? EmailSubject { get; set; }
        public string? EmailBody { get; set; }
        public string? SmsText { get; set; }
    }

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var id = job.Get<Guid>("notificationId");
        var n = await db.One<Row>("""
            select n.id, n.user_id, n.kind, n.title, n.body, n.link, n.data, u.display_name, u.username::text as username, u.email::text as email,
                   u.mobile, u.status, u.deleted_at, u.org_unit_id, coalesce(u.is_system_admin, false) as is_system_admin
            from core.notifications n left join iam.users u on u.id = n.user_id where n.id = @id
            """, new { id }, ct);
        if (n is null) return JobOutcome.Done(new JsonObject { ["skipped"] = "missing" });
        if (n.Status != "active" || n.DeletedAt is not null) return JobOutcome.Done(new JsonObject { ["skipped"] = "inactive" });
        var ns = await settings.Get<NotificationSettings>(ct);
        var ds = await settings.Get<NotificationDeliverySettings>(ct);
        var general = await settings.Get<GeneralSettings>(ct);
        var templates = (await db.Query<TemplateRow>("select kind, email, sms, mandatory, email_subject, email_body, sms_text from core.notification_templates where kind in (@kind, '*')",
            new { kind = n.Kind }, ct)).ToDictionary(x => x.Kind);
        var t = templates.GetValueOrDefault(n.Kind) ?? templates.GetValueOrDefault("*")
            ?? new TemplateRow { Kind = "*", Email = true, EmailSubject = "{{title}}", EmailBody = "{{name}} گرامی،\n\n{{body}}\n\n{{link}}", SmsText = "{{app}}: {{title}}" };
        // kind-specific wording falls back to the default template's wording
        var fallback = templates.GetValueOrDefault("*");
        var prefs = (await db.Query<(string Kind, bool Email, bool Sms)>("select kind, email, sms from core.notification_prefs where user_id = @u and kind in (@k, '*')",
            new { u = n.UserId, k = n.Kind }, ct)).ToDictionary(x => x.Kind);
        // the person's choice for this kind, else their default, else the template's default; mandatory channels always go,
        // and an administrator's test goes on every channel that is on, past the quiet hours too (TestKind)
        (bool Email, bool Sms)? pref = prefs.TryGetValue(n.Kind, out var pk) ? (pk.Email, pk.Sms) : prefs.TryGetValue("*", out var pd) ? (pd.Email, pd.Sms) : null;
        var test = n.Kind == NotificationsModule.TestKind;
        bool Wants(bool templateDefault, bool? personal) => test || (t.Mandatory && templateDefault) || (personal ?? templateDefault);
        var wantEmail = DeliveryChannels.EmailOn(ns) && !string.IsNullOrWhiteSpace(n.Email) && Wants(t.Email, pref?.Email);
        var wantSms = DeliveryChannels.SmsOn(ns) && !string.IsNullOrWhiteSpace(n.Mobile) && Wants(t.Sms, pref?.Sms);
        if (!wantEmail && !wantSms) return JobOutcome.Done(new JsonObject { ["email"] = "off", ["sms"] = "off" });

        var done = (await db.Query<(string Channel, string Status)>("select channel, status from core.notification_deliveries where notification_id = @id", new { id }, ct))
            .ToDictionary(x => x.Channel, x => x.Status);
        var vars = TemplateText.Variables(n.Title, n.Body, n.Link, general.PublicUrl, n.DisplayName, n.Username, general.OrgName, AppInfo.Name, n.Kind, n.Data);
        var result = new JsonObject();
        string? retryError = null;
        TimeSpan? wait = null;

        async Task Record(string channel, string status, string? target, string? error) => await db.Exec("""
            insert into core.notification_deliveries (notification_id, channel, status, target, attempts, last_error, sent_at, updated_at)
            values (@id, @channel, @status, @target, 1, @error, case when @status = 'sent' then now() end, now())
            on conflict (notification_id, channel) do update set status = excluded.status, target = excluded.target,
              attempts = core.notification_deliveries.attempts + 1, last_error = excluded.last_error, sent_at = excluded.sent_at, updated_at = now()
            """, new { id, channel, status, target, error }, ct);

        if (wantEmail && done.GetValueOrDefault("email") != "sent")
        {
            var subject = TemplateText.Render(t.EmailSubject ?? fallback?.EmailSubject ?? "{{title}}", vars);
            var text = TemplateText.Render(t.EmailBody ?? fallback?.EmailBody ?? "{{body}}", vars).Trim();
            if (string.IsNullOrWhiteSpace(subject)) subject = n.Title;
            // what the notification carries for this person: a summary (a scheduled report's totals and narrative, computed
            // as them) and the files it asks to send with the email, as far as the policy allows
            var (summaryText, summaryHtml) = TemplateText.Summary(n.Data?["summary"]);
            var (files, note) = await Attachments(n, ds, ct);
            if (note is not null) text += "\n\n" + note;
            try
            {
                await email.Send(ns, ds, new EmailMessage(n.Email!, n.DisplayName, subject, text + summaryText,
                    TemplateText.Html(text, vars["link"], ds.EmailFooter, general.OrgName, summaryHtml), files.Count == 0 ? null : [.. files.Select(f => f.File)]), ct);
                await Record("email", "sent", n.Email, null);
                result["email"] = "sent";
                if (files.Count > 0)
                {
                    result["attached"] = files.Count;
                    // the file left by email: audited as the person it went to, like their download
                    var who = Recipient(n);
                    foreach (var f in files)
                        await audit.Write(who, "file.emailed", "blob", f.BlobId.ToString(), new { f.File.Name, size = f.File.Content.Length, notification = n.Id }, ct: ct);
                }
            }
            catch (DeliveryException e)
            {
                await Record("email", "failed", n.Email, e.Message);
                result["email"] = "failed";
                if (!e.Permanent) retryError = e.Message;
                log.LogWarning("email to {User} failed: {Error}", n.UserId, e.Message);
            }
        }
        else if (wantEmail) result["email"] = "sent";

        if (wantSms && done.GetValueOrDefault("sms") != "sent")
        {
            var quiet = t.Mandatory || test ? null : TemplateText.QuietUntil(ds.SmsQuietStart, ds.SmsQuietEnd, DateTime.UtcNow);
            if (quiet is { } until)
            {
                wait = until - DateTime.UtcNow;
                result["sms"] = "waiting";
            }
            else
            {
                var text = TemplateText.Render(t.SmsText ?? fallback?.SmsText ?? "{{title}}", vars).Trim();
                if (text.Length == 0) text = n.Title;
                if (ds.SmsMaxLength > 0 && text.Length > ds.SmsMaxLength) text = text[..(ds.SmsMaxLength - 1)] + "…";
                try
                {
                    await sms.Send(ns, ds, IdentityText.NormalizeMobile(n.Mobile)!, text, ct);
                    await Record("sms", "sent", n.Mobile, null);
                    result["sms"] = "sent";
                }
                catch (DeliveryException e)
                {
                    await Record("sms", "failed", n.Mobile, e.Message);
                    result["sms"] = "failed";
                    if (!e.Permanent) retryError ??= e.Message;
                    log.LogWarning("sms to {User} failed: {Error}", n.UserId, e.Message);
                }
            }
        }
        else if (wantSms) result["sms"] = "sent";

        if (retryError is not null) return JobOutcome.Retry(retryError);
        if (wait is { } w) return JobOutcome.Continue(w < TimeSpan.Zero ? TimeSpan.Zero : w);
        return JobOutcome.Done(result);
    }

    /// <summary>The person a notification goes to, as the checks of their access see them.</summary>
    private static UserContext Recipient(Row n) =>
        UserContext.For(new SessionUser(n.UserId, n.Username ?? "", n.DisplayName ?? "", n.OrgUnitId, n.IsSystemAdmin, true, false, "email"));

    /// <summary>The files a notification asks to send with its email (<c>data.attachToEmail</c> and <c>data.attachments</c>:
    /// a scheduled report's file, which its schedule chose to attach) that go: each stored for this person and still theirs
    /// to read (the checks a download of it passes), all together within the policy (<see cref="EmailFiles.Decide"/>).
    /// None asked for: no line; else the line the email says of them (attached, or why not).</summary>
    private async Task<(List<(Guid BlobId, EmailAttachment File)> Files, string? Note)> Attachments(Row n, NotificationDeliverySettings ds, CancellationToken ct)
    {
        if (n.Data is not JsonObject data || data["attachToEmail"] is not JsonValue flag || !flag.TryGetValue<bool>(out var asked) || !asked) return ([], null);
        var listed = (data["attachments"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(a => a["blobId"] is JsonValue v && v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty).Distinct().Take(EmailFiles.MaxFiles).ToList();
        if (listed.Count == 0) return ([], null);
        var who = Recipient(n);
        var found = new List<BlobInfo>();
        foreach (var blobId in listed)
        {
            if (await blobs.Get(blobId, ct) is not { } b || b.CreatedBy != n.UserId) continue;
            foreach (var r in readers)
                if (await r.CanRead(who, blobId, ct)) { found.Add(b); break; }
        }
        if (found.Count == 0) return ([], null);
        var (attach, note) = EmailFiles.Decide(ds, [.. found.Select(b => (b.FileName, b.Size))]);
        if (!attach) return ([], note);
        var files = new List<(Guid BlobId, EmailAttachment File)>();
        foreach (var b in found)
        {
            byte[] content;
            try { content = await File.ReadAllBytesAsync(blobs.PathOf(await blobs.Here(b, ct)), ct); }
            catch (IOException e)
            {
                log.LogWarning(e, "file {Blob} of notification {Notification} could not be read for its email", b.Id, n.Id);
                return ([], "فایل خوانده نشد؛ آن را از پیوند دریافت کنید.");
            }
            files.Add((b.Id, new EmailAttachment(b.FileName, b.ContentType, content)));
        }
        return (files, note);
    }
}
