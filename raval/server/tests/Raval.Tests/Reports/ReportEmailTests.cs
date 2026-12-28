using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Settings;
using Raval.Modules.Notifications;
using Raval.Modules.Reports;
using Raval.Tests.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

/// <summary>What the email of a scheduled delivery says, made from results by hand: the totals and the narrative of the
/// result, escaped; and whether its files go with it as the administrator's policy allows.</summary>
public class EmailSummaryTests
{
    private static QueryResult Result() => new()
    {
        Columns =
        [
            new ResultColumn { Key = "d0", Label = "شعبه", Role = "dimension", Type = "select", Field = "branch" },
            new ResultColumn { Key = "m0", Label = "تعداد درخواست", Role = "measure", Type = "number", Agg = "count", Format = "integer" },
            new ResultColumn { Key = "m1", Label = "مجموع مبلغ", Role = "measure", Type = "number", Agg = "sum", Format = "currency" },
            new ResultColumn { Key = "m2", Label = "مبلغ محرمانه", Role = "measure", Type = "number", Agg = "sum", Masked = true },
        ],
        Rows = [new JsonObject { ["d0"] = "thr", ["d0Label"] = "تهران", ["m0"] = 23L, ["m1"] = 2_500_000_000m }],
        Totals = new JsonObject { ["m0"] = 23L, ["m0Prev"] = 20L, ["m0Change"] = 0.15, ["m1"] = 2_500_000_000m, ["m2"] = 5m },
        Period = new PeriodInfo(new DateTime(2026, 11, 21, 20, 30, 0, DateTimeKind.Utc), new DateTime(2026, 12, 21, 20, 30, 0, DateTimeKind.Utc), "ماه جاری"),
        ComparePeriod = new PeriodInfo(new DateTime(2026, 10, 22, 20, 30, 0, DateTimeKind.Utc), new DateTime(2026, 11, 21, 20, 30, 0, DateTimeKind.Utc), "ماه قبل"),
    };

    [Fact]
    public void TheEmailSaysTheTotalsAndTheNarrativeOfTheResult()
    {
        var summary = Narrative.Summary([new ExportSheet("درخواست‌های وام", Result(), null, "بیشترین درخواست از <b>تهران</b> بود.")]);
        var sheet = Assert.Single(summary)!.AsObject();
        Assert.Equal("درخواست‌های وام", sheet["title"]!.ToString());
        Assert.Equal("ماه جاری (در مقایسه با ماه قبل)", sheet["period"]!.ToString());
        // every measure the person sees, with its change; a masked one not at all
        Assert.Equal(
            [("تعداد درخواست", "۲۳ (۱۵٪ افزایش)"), ("مجموع مبلغ", "۲٫۵ میلیارد ریال")],
            sheet["items"]!.AsArray().Select(i => (i!["label"]!.ToString(), i["value"]!.ToString())).ToArray());

        var (text, html) = TemplateText.Summary(summary);
        Assert.Contains("درخواست‌های وام · ماه جاری (در مقایسه با ماه قبل)", text);
        Assert.Contains("تعداد درخواست: ۲۳ (۱۵٪ افزایش)", text);
        Assert.Contains("بیشترین درخواست از <b>تهران</b> بود.", text);
        // (the page writes non-Latin text as character references)
        Assert.Contains(">۲٫۵ میلیارد ریال</td>", WebUtility.HtmlDecode(html));
        // the HTML escapes what it shows
        Assert.Contains("&lt;b&gt;", html);
        Assert.DoesNotContain("<b>", html);
        Assert.Equal(("", ""), TemplateText.Summary(null));

        // the whole page: the text, then the summary, then the button
        var page = WebUtility.HtmlDecode(TemplateText.Html("سلام", "https://raval.bank.local/reports/1", null, "بانک", html));
        Assert.True(page.IndexOf("سلام", StringComparison.Ordinal) < page.IndexOf("تعداد درخواست", StringComparison.Ordinal));
        Assert.True(page.IndexOf("تعداد درخواست", StringComparison.Ordinal) < page.IndexOf("مشاهده", StringComparison.Ordinal));
    }

    [Fact]
    public void TheNarrativeOfALongResultIsCut()
    {
        var summary = Narrative.Summary([new ExportSheet("گزارش", Result(), null, new string('ا', 1500))]);
        Assert.Equal(1001, summary[0]!["text"]!.ToString().Length);
        // a result without groupings: its one row is the total
        var single = new QueryResult
        {
            Columns = [new ResultColumn { Key = "m0", Label = "تعداد درخواست", Role = "measure", Type = "number", Agg = "count", Format = "integer" }],
            Rows = [new JsonObject { ["m0"] = 7 }],
        };
        Assert.Equal("۷", Narrative.Summary([new ExportSheet("گزارش", single, null, null)])[0]!["items"]![0]!["value"]!.ToString());
    }

    [Fact]
    public void FilesGoWithTheEmailOnlyAsThePolicyAllows()
    {
        (string, long)[] small = [("وام 1405-09-14.xlsx", 40_000)];
        var (attach, note) = EmailFiles.Decide(new NotificationDeliverySettings(), small);
        Assert.True(attach);
        Assert.Equal("پیوست: وام 1405-09-14.xlsx", note);

        (attach, note) = EmailFiles.Decide(new NotificationDeliverySettings { EmailAttachments = false }, small);
        Assert.False(attach);
        Assert.Equal("بنا بر سیاست سامانه، فایل پیوست ایمیل نمی‌شود؛ آن را از پیوند دریافت کنید.", note);

        // together over the cap: none goes
        (attach, note) = EmailFiles.Decide(new NotificationDeliverySettings { EmailAttachmentMaxMb = 1 }, [("الف.xlsx", 600_000), ("ب.xlsx", 600_000)]);
        Assert.False(attach);
        Assert.Equal("فایل از سقف پیوست ایمیل (۱ مگابایت) بزرگ‌تر است؛ آن را از پیوند دریافت کنید.", note);
        // the cap is kept within 1–50 MB
        Assert.Equal(50L * 1024 * 1024, EmailFiles.Cap(new NotificationDeliverySettings { EmailAttachmentMaxMb = 500 }));
        Assert.Equal(1L * 1024 * 1024, EmailFiles.Cap(new NotificationDeliverySettings { EmailAttachmentMaxMb = 0 }));
    }
}

/// <summary>Scheduled deliveries by email, through the real notification job and SMTP client to a fake server: each recipient's
/// email carries the totals and narrative of their own result and, when the schedule asks and the policy allows, their own
/// file — never anyone else's.</summary>
public class ReportEmailTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;
    private Db Db => fx.App.Database.Db;

    private async Task<JsonNode> RunSchedule(string sid)
    {
        using var scope = fx.App.Services.CreateScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<ScheduleRunJob>().Handle(new JobContext
        {
            Id = Guid.NewGuid(), Kind = ScheduleRunJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject { ["scheduleId"] = sid },
            Attempt = 1, MaxAttempts = 3, Services = scope.ServiceProvider,
        }, CancellationToken.None);
        return outcome.Result!;
    }

    /// <summary>The next emails the fake server receives, by recipient address.</summary>
    private static async Task<Dictionary<string, MimeMessage>> Mails(FakeSmtpServer smtp, int count)
    {
        var got = new Dictionary<string, MimeMessage>();
        for (var i = 0; i < 300 && got.Count < count; i++)
        {
            while (smtp.Messages.TryDequeue(out var mail))
                got[mail.To.Single()] = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(mail.Data)));
            if (got.Count < count) await Task.Delay(100);
        }
        Assert.Equal(count, got.Count);
        return got;
    }

    private static byte[] Content(MimeEntity attachment)
    {
        using var ms = new MemoryStream();
        ((MimePart)attachment).Content!.DecodeTo(ms);
        return ms.ToArray();
    }

    /// <summary>The «جمع کل» of the first sheet of a workbook.</summary>
    private static string Total(byte[] workbook)
    {
        using var wb = new XLWorkbook(new MemoryStream(workbook));
        return wb.Worksheets.First().RowsUsed().First(r => r.Cell(1).GetString() == "جمع کل").Cell(2).GetString();
    }

    [DbFact]
    public async Task EachRecipientGetsTheirOwnSummaryAndFileAsThePolicyAllows()
    {
        await using var smtp = new FakeSmtpServer();
        var settings = fx.App.Services.GetRequiredService<SettingsService>();
        await settings.Set(new GeneralSettings { OrgName = "بانک نمونه", PublicUrl = "https://raval.bank.local/" }, null);
        await settings.Set(new NotificationSettings
        {
            EmailEnabled = true, SmtpHost = "127.0.0.1", SmtpPort = smtp.Port, SmtpSsl = false, FromAddress = "raval@bank.local", FromName = "روال",
        }, null);
        await settings.Set(new NotificationDeliverySettings { EmailAttachments = true, EmailAttachmentMaxMb = 10 }, null);
        try
        {
            await Db.Exec("update iam.users set email = case id when @a then 'analyst@bank.local' else 'tehran@bank.local' end where id in (@a, @t)",
                new { a = S.Analyst, t = S.TehranReader });
            var analyst = await fx.Client("rpt_analyst");
            var id = (await analyst.PostJson("/api/reports", new
            {
                workspaceId = S.Workspace, title = "درخواست‌ها به تفکیک شعبه",
                spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } },
            }))["id"]!.ToString();
            object Input(bool attach) => new
            {
                schedule = new { every = "day", at = "07:00" }, attach,
                recipients = new object[] { new { type = "user", id = S.Analyst }, new { type = "user", id = S.TehranReader } },
            };
            var sid = (await analyst.PostJson($"/api/reports/{id}/schedules", Input(true)))["id"]!.ToString();
            Assert.True((await analyst.GetJson($"/api/reports/{id}/schedules"))[0]!["attach"]!.GetValue<bool>());

            // 1. attached: each recipient's own workbook, and the totals and narrative of their own result in the email
            Assert.Equal(2, (await RunSchedule(sid))["sent"]!.GetValue<int>());
            var mails = await Mails(smtp, 2);
            var tehranTotal = S.Records.Count(x => x.Branch == "tehran" && !x.Shared);
            var analystTotal = (await analyst.PostJson($"/api/reports/{id}/run", new { }))["result"]!["totals"]!["m0"]!.GetValue<decimal>();
            Assert.NotEqual(tehranTotal, analystTotal);
            foreach (var (address, user, total) in new[] { ("tehran@bank.local", S.TehranReader, (decimal)tehranTotal), ("analyst@bank.local", S.Analyst, analystTotal) })
            {
                var mail = mails[address];
                var note = await Db.Row("""
                    select n.data, b.sha256 from core.notifications n join core.blobs b on b.id = (n.data->>'blobId')::uuid
                    where n.user_id = @user and n.kind = 'report.scheduled' order by n.created_at desc limit 1
                    """, new { user });
                var file = Assert.Single(mail.Attachments);
                Assert.EndsWith(".xlsx", file.ContentDisposition!.FileName, StringComparison.Ordinal);
                Assert.StartsWith("درخواست‌ها به تفکیک شعبه", file.ContentDisposition.FileName, StringComparison.Ordinal);
                var bytes = Content(file);
                // the very file stored for this person, made as them
                Assert.Equal(note!["sha256"]!.ToString(), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
                Assert.Equal(total.ToString(System.Globalization.CultureInfo.InvariantCulture), Total(bytes));
                var summary = note["data"]!["summary"]![0]!;
                Assert.Equal(Fmt.Value((double)total, "integer", null), summary["items"]![0]!["value"]!.ToString());
                Assert.Contains($">{Fmt.Value((double)total, "integer", null)}</td>", WebUtility.HtmlDecode(mail.HtmlBody));
                Assert.Contains(summary["text"]!.ToString(), mail.TextBody);
                Assert.Contains("پیوست: درخواست‌ها به تفکیک شعبه", mail.TextBody);
                Assert.Contains($"https://raval.bank.local/reports/{id}?file=", mail.HtmlBody);
            }
            // the file left by email: audited as the person it went to
            var emailed = (await Db.Query<Guid>("select actor_id from core.audit_log where action = 'file.emailed'")).ToList();
            Assert.Equal(new[] { S.Analyst, S.TehranReader }.Order(), emailed.Order());

            // 2. the administrator's policy is «link only»: nothing is attached, the email says why
            await settings.Set(new NotificationDeliverySettings { EmailAttachments = false, EmailAttachmentMaxMb = 10 }, null);
            await RunSchedule(sid);
            foreach (var mail in (await Mails(smtp, 2)).Values)
            {
                Assert.Empty(mail.Attachments);
                Assert.Contains("بنا بر سیاست سامانه، فایل پیوست ایمیل نمی‌شود", mail.TextBody);
                Assert.Contains($"https://raval.bank.local/reports/{id}?file=", mail.HtmlBody);
                Assert.Contains("درخواست‌ها به تفکیک شعبه", WebUtility.HtmlDecode(mail.HtmlBody));
            }

            // 3. the schedule does not ask for it: the email links to the file and says nothing of attachments
            await settings.Set(new NotificationDeliverySettings { EmailAttachments = true, EmailAttachmentMaxMb = 10 }, null);
            Assert.True((await analyst.PutAsJsonAsync($"/api/reports/schedules/{sid}", Input(false))).IsSuccessStatusCode);
            Assert.False((await analyst.GetJson($"/api/reports/{id}/schedules"))[0]!["attach"]!.GetValue<bool>());
            await RunSchedule(sid);
            foreach (var mail in (await Mails(smtp, 2)).Values)
            {
                Assert.Empty(mail.Attachments);
                Assert.DoesNotContain("پیوست", mail.TextBody);
                Assert.Contains($"https://raval.bank.local/reports/{id}?file=", mail.HtmlBody);
            }
            Assert.Equal(2, await Db.Scalar<long>("select count(*) from core.audit_log where action = 'file.emailed'"));
        }
        finally
        {
            await settings.Set(new NotificationSettings(), null);
        }
    }

    [DbFact]
    public async Task AFileGoesOnlyToThePersonItWasMadeFor()
    {
        await using var smtp = new FakeSmtpServer();
        var settings = fx.App.Services.GetRequiredService<SettingsService>();
        await settings.Set(new NotificationSettings
        {
            EmailEnabled = true, SmtpHost = "127.0.0.1", SmtpPort = smtp.Port, SmtpSsl = false, FromAddress = "raval@bank.local",
        }, null);
        await settings.Set(new NotificationDeliverySettings(), null);
        try
        {
            await Db.Exec("update iam.users set email = 'outsider@bank.local' where id = @u", new { u = S.Outsider });
            // a notification that names a file stored for someone else (the analyst's workbook) is sent without it
            var blobs = fx.App.Services.GetRequiredService<Raval.Core.Storage.BlobStore>();
            var theirs = await blobs.Save(new MemoryStream(Encoding.UTF8.GetBytes("not yours")), "دیگری.xlsx", null, S.Analyst);
            var notifier = fx.App.Services.CreateScope().ServiceProvider.GetRequiredService<Raval.Core.Realtime.Notifier>();
            await notifier.Send(new Raval.Core.Realtime.NotificationInput(S.Outsider, "report.scheduled", "گزارش", "متن", "/reports",
                new { attachToEmail = true, attachments = new[] { new { blobId = theirs.Id, name = "دیگری.xlsx" } } }));
            var mail = (await Mails(smtp, 1))["outsider@bank.local"];
            Assert.Empty(mail.Attachments);
            Assert.DoesNotContain("پیوست", mail.TextBody);
            Assert.Equal(0, await Db.Scalar<long>("select count(*) from core.audit_log where action = 'file.emailed' and object_id = @id", new { id = theirs.Id.ToString() }));
        }
        finally
        {
            await settings.Set(new NotificationSettings(), null);
        }
    }
}
