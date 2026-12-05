using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// «Who has access to what» as Excel files internal audit keeps: a person's access, oversharing, items with their own
/// permissions, separation-of-duties violations and access review decisions — dated, naming who made them, audited.
/// </summary>
public class EntitlementExportTests(AdminApp app) : IClassFixture<AdminApp>
{
    private const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private async Task<Guid> Workspace(Guid owner, string title)
    {
        var securables = app.Get<Securables>();
        var id = Guid.Empty;
        await app.Db.Tx(async (c, tx) => id = await securables.Create(tx, "workspace", null, title, owner, null));
        await app.Db.Exec("update iam.securables set inherits = false, acl_id = id where id = @id", new { id });
        app.Get<AccessService>().InvalidateSecurables();
        return id;
    }

    /// <summary>The workbook a GET answers, with its file name.</summary>
    private static async Task<(XLWorkbook Book, string Name)> Download(HttpClient c, string url)
    {
        var r = await c.GetAsync(url);
        Assert.True(r.IsSuccessStatusCode, $"{url}: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        Assert.Equal(Xlsx, r.Content.Headers.ContentType?.MediaType);
        var name = r.Content.Headers.ContentDisposition?.FileNameStar ?? r.Content.Headers.ContentDisposition?.FileName ?? "";
        return (new XLWorkbook(new MemoryStream(await r.Content.ReadAsByteArrayAsync())), name.Trim('"'));
    }

    /// <summary>A sheet's rows below its header, each as its header → text.</summary>
    private static List<Dictionary<string, string>> Rows(XLWorkbook book, string sheet)
    {
        var ws = book.Worksheet(sheet);
        var headers = ws.Row(1).CellsUsed().ToDictionary(c => c.Address.ColumnNumber, c => c.GetString());
        return ws.RowsUsed().Skip(1).Select(r => headers.ToDictionary(h => h.Value, h => r.Cell(h.Key).GetFormattedString())).ToList();
    }

    private static Dictionary<string, string> About(XLWorkbook book) =>
        book.Worksheet("مشخصات").RowsUsed().ToDictionary(r => r.Cell(1).GetString(), r => r.Cell(2).GetFormattedString());

    /// <summary>The details of the auditor's latest event of <paramref name="action"/>.</summary>
    private async Task<JsonObject> Audited(string action) => JsonNode.Parse((await app.Db.Scalar<string>(
        "select details::text from core.audit_log where action = @action and actor_name = 'ممیز داخلی' order by id desc limit 1", new { action }))!)!.AsObject();

    [DbFact]
    public async Task AuditorsTakeAwayWhoHasAccessToWhat()
    {
        var adminId = await app.User("ex_admin", admin: true, displayName: "مدیر سامانه");
        await app.User("ex_auditor", displayName: "ممیز داخلی", levels: [BuiltinLevels.Auditor]);
        await app.User("ex_plain");
        var clerkId = await app.User("ex_clerk", displayName: "کارمند خزانه");
        var admin = await app.Login("ex_admin");
        var auditor = await app.Login("ex_auditor");
        var plain = await app.Login("ex_plain");

        var ws = await Workspace(adminId, "فضای خزانه");
        await admin.PostJson($"/api/securables/{ws}/permissions", new { principalType = "user", principalId = clerkId, permissionLevelId = BuiltinLevels.ContributeLevel.Id });
        await admin.PostJson($"/api/securables/{ws}/permissions", new { principalType = "everyone", permissionLevelId = BuiltinLevels.ReadLevel.Id });
        // the clerk enters and approves payments: a separation-of-duties violation
        var enter = (await admin.PostJson("/api/admin/groups", new { name = "ثبت پرداخت" })).Str("id");
        var approve = (await admin.PostJson("/api/admin/groups", new { name = "تأیید پرداخت" })).Str("id");
        await admin.PostJson($"/api/admin/groups/{enter}/members", new { userIds = new[] { clerkId } });
        await admin.PostJson($"/api/admin/groups/{approve}/members", new { userIds = new[] { clerkId } });
        await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید پرداخت", leftType = "group", leftId = enter, rightType = "group", rightId = approve, enforcement = "block" });
        // a review of the workspace in which the clerk's grant is to go
        var review = (await admin.PostJson("/api/admin/access-reviews", new { securableId = ws, reviewerId = adminId, dueAt = DateTime.UtcNow.AddDays(7) })).Str("id");
        var line = (await admin.GetJson($"/api/access-reviews/{review}"))["lines"]!.AsArray().First(l => l!["snapshot"]!["principal"]!.Str("name") == "کارمند خزانه")!.Str("id");
        await admin.PutJson($"/api/access-reviews/{review}/items/{line}", new { decision = "remove", note = "جابه‌جایی شغلی" });

        // everything the clerk can access, through every way it reaches them
        var (book, name) = await Download(auditor, $"/api/admin/access/principal/export?type=user&id={clerkId}");
        Assert.StartsWith("access-user-", name);
        var grants = Rows(book, "دسترسی‌ها").Where(r => r["مورد"] == "فضای خزانه").ToList();
        Assert.Contains(grants, r => r["سطح دسترسی"] == "مشارکت" && r["از راه"] == "کاربر" && r["گیرنده"] == "کارمند خزانه");
        Assert.Contains(grants, r => r["سطح دسترسی"] == "خواندن" && r["از راه"] == "همهٔ کاربران");
        Assert.Contains("ویرایش", grants.First(r => r["سطح دسترسی"] == "مشارکت")["دسترسی مؤثر شخص در این مورد"]);
        var about = About(book);
        Assert.Equal("ممیز داخلی (ex_auditor)", about["تهیه‌کننده"]);
        Assert.Matches(@"^1[34]\d\d/\d\d/\d\d \d\d:\d\d$", about["تهیه‌شده در"]);
        Assert.Contains("کارمند خزانه", about["گزارش"]);
        var exported = await Audited("access_report.exported");
        Assert.Equal("principal", exported.Str("report"));
        Assert.Equal(Rows(book, "دسترسی‌ها").Count, exported["rows"]!.GetValue<int>());

        // oversharing: the workspace open to everyone
        (book, _) = await Download(auditor, "/api/admin/access/oversharing/export?largeGroup=100&uniqueLimit=50");
        Assert.Contains(Rows(book, "باز برای همه"), r => r["مورد"] == "فضای خزانه" && r["گیرنده"] == "همهٔ کاربران");
        Assert.Contains(Rows(book, "دسترسی مستقیم کاربران"), r => r["گیرنده"] == "کارمند خزانه");
        Assert.Equal("100", About(book)["گروه بزرگ از (نفر)"]);
        Assert.Equal("oversharing", (await Audited("access_report.exported")).Str("report"));

        // items with permissions of their own
        (book, _) = await Download(auditor, "/api/admin/access/unique/export");
        var unique = Rows(book, "دسترسی اختصاصی").Single(r => r["مورد"] == "فضای خزانه");
        Assert.Equal("2", unique["دسترسی‌ها"]);
        Assert.Equal("1", unique["دسترسی مستقیم به کاربر"]);
        Assert.Equal("unique", (await Audited("access_report.exported")).Str("report"));

        // separation of duties
        (book, _) = await Download(auditor, "/api/admin/sod/violations/export");
        var violation = Rows(book, "نقض تفکیک وظایف").Single();
        Assert.Equal("ثبت و تأیید پرداخت", violation["قاعده"]);
        Assert.Equal("ex_clerk", violation["نام کاربری"]);
        Assert.Equal("جلوگیری", violation["اجرا"]);
        Assert.Equal(1, (await Audited("sod.exported"))["rows"]!.GetValue<int>());

        // the review: who decided what about which grant
        (book, _) = await Download(auditor, $"/api/admin/access-reviews/export?id={review}");
        Assert.Single(Rows(book, "بازبینی‌ها"));
        var decision = Rows(book, "تصمیم‌ها").Single(r => r["گیرنده"] == "کارمند خزانه");
        Assert.Equal("حذف", decision["تصمیم"]);
        Assert.Equal("جابه‌جایی شغلی", decision["یادداشت"]);
        Assert.Equal("مدیر سامانه", decision["تصمیم‌گیرنده"]);
        Assert.Equal("مشارکت", decision["سطح دسترسی"]);
        Assert.Equal(1, (await Audited("access_review.exported"))["reviews"]!.GetValue<int>());
        (book, _) = await Download(auditor, "/api/admin/access-reviews/export?status=open");
        Assert.Contains(Rows(book, "بازبینی‌ها"), r => r["وضعیت"] == "باز");

        // what the access pages need, the files need too
        foreach (var url in new[]
                 {
                     $"/api/admin/access/principal/export?type=user&id={clerkId}", "/api/admin/access/oversharing/export", "/api/admin/access/unique/export",
                     "/api/admin/sod/violations/export", $"/api/admin/access-reviews/export?id={review}",
                 })
            Assert.Equal(403, await plain.Status(HttpMethod.Get, url));
        Assert.Equal(404, await auditor.Status(HttpMethod.Get, $"/api/admin/access-reviews/export?id={Guid.NewGuid()}"));
    }
}
