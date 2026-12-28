using System.Text;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// The import maps people, groups and org units by name only when the name is unambiguous: banks have many people and
/// units with the same name («ادارهٔ اعتبارات» in every regional office), and row filters may read these fields. An
/// ambiguous or unknown name fails its row with a message on that field; a username, an employee number, a unit code, a
/// unit's path (its last segments or the whole path) or an id picks exactly one.
/// </summary>
public class ExcelImportPrincipalsTests(TestApp app) : IClassFixture<TestApp>
{
    private static async Task<Guid> Unit(TestApp app, string name, string? code, Guid? parent)
    {
        var id = Guid.CreateVersion7();
        await using var c = await app.Database.Db.OpenAsync();
        await c.ExecuteAsync("""
            insert into iam.org_units (id, parent_id, name, code, path)
            values (@id, @parent, @name, @code, coalesce((select path from iam.org_units where id = @parent), '{}') || @id)
            """, new { id, parent, name, code });
        return id;
    }

    [DbFact]
    public async Task NamesMapOnlyWhenTheyAreUnambiguous()
    {
        await app.CreateUser("ip_admin", admin: true);
        var admin = await app.Login("ip_admin");
        var bank = await Unit(app, "بانک نمونه", "BANK", null);
        var tehran = await Unit(app, "منطقهٔ تهران", "R1", bank);
        var isfahan = await Unit(app, "منطقهٔ اصفهان", "R2", bank);
        var credit1 = await Unit(app, "ادارهٔ اعتبارات", "R1-CR", tehran);
        var credit2 = await Unit(app, "ادارهٔ اعتبارات", "R2-CR", isfahan);
        var legal = await Unit(app, "ادارهٔ حقوقی", null, bank);
        var ali1 = await app.CreateUser("ali.r1", displayName: "علی رضایی");
        var ali2 = await app.CreateUser("ali.r2", displayName: "علي رضايي"); // the same name once normalised
        var maryam = await app.CreateUser("maryam", displayName: "مریم احمدی");
        var loans = Guid.CreateVersion7();
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await c.ExecuteAsync("update iam.users set employee_no = '1001' where id = @ali1", new { ali1 });
            await c.ExecuteAsync("insert into iam.groups (id, name) values (@loans, 'گروه وام')", new { loans });
        }
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();

        var ws = await FormsKit.Workspace(admin, "import-principals");
        var formId = await FormsKit.Form(admin, ws, "principals", """
            {"components":[
              {"type":"text","key":"title","label":"عنوان","required":true},
              {"type":"orgUnit","key":"unit","label":"واحد"},
              {"type":"user","key":"owner","label":"مسئول"},
              {"type":"users","key":"reviewers","label":"بازبین‌ها"},
              {"type":"group","key":"team","label":"گروه"}
            ]}
            """);
        string[] lines =
        [
            "عنوان,واحد,مسئول,بازبین‌ها,گروه",
            "r2,ادارهٔ اعتبارات,,,",                                       // two units: ambiguous
            "r3,R2-CR,,,",                                                 // a unit code
            "r4,منطقهٔ اصفهان/ادارهٔ اعتبارات,,,",                          // the last segments of a unit's path
            "r5,بانک نمونه › منطقهٔ تهران › ادارهٔ اعتبارات,,,",             // the whole path
            "r6,ادارهٔ حقوقی,,,",                                          // a unique name
            "r7,,علی رضایی,,",                                             // two people: ambiguous
            "r8,,ali.r2,,",                                                // a username
            "r9,,۱۰۰۱,,",                                                  // an employee number
            "r10,,,مریم احمدی، علی رضایی,",                                // one of the people is ambiguous
            $"r11,{tehran},ALI.R1,maryam،ali.r2,گروه وام",                 // an id; a username in any case; a list
            "r12,واحد ناموجود,کسی,,گروه ناموجود",                          // unknown names
        ];
        var blob = await FormsKit.Upload(admin, "people.csv", Encoding.UTF8.GetBytes(string.Join("\n", lines)), "text/csv");

        var dry = await admin.PostJson($"/api/forms/{formId}/import", new { blobId = blob, commit = false });
        Assert.Equal(11, dry["total"]!.GetValue<int>());
        Assert.Equal(7, dry["valid"]!.GetValue<int>());
        var errors = dry["errors"]!.AsArray().ToDictionary(e => e!["row"]!.GetValue<int>(), e => e!["errors"]!);
        Assert.Equal([2, 7, 10, 12], errors.Keys.Order().ToArray());
        Assert.Equal("«ادارهٔ اعتبارات» در «واحد» به ۲ واحد می‌خورد؛ کد واحد یا مسیر آن (مانند «منطقه/واحد») را بنویسید.", errors[2]["unit"]!.GetValue<string>());
        Assert.Equal("«علی رضایی» در «مسئول» به ۲ کاربر می‌خورد؛ نام کاربری یا شمارهٔ پرسنلی را بنویسید.", errors[7]["owner"]!.GetValue<string>());
        Assert.Equal("«علی رضایی» در «بازبین‌ها» به ۲ کاربر می‌خورد؛ نام کاربری یا شمارهٔ پرسنلی را بنویسید.", errors[10]["reviewers"]!.GetValue<string>());
        Assert.Equal("«واحد ناموجود» در «واحد» پیدا نشد.", errors[12]["unit"]!.GetValue<string>());
        Assert.Equal("«کسی» در «مسئول» پیدا نشد.", errors[12]["owner"]!.GetValue<string>());
        Assert.Equal("«گروه ناموجود» در «گروه» پیدا نشد.", errors[12]["team"]!.GetValue<string>());

        var done = await admin.PostJson($"/api/forms/{formId}/import", new { blobId = blob, commit = true, skipInvalid = true });
        Assert.Equal(7, done["imported"]!.GetValue<int>());
        var items = (await FormsKit.List(admin, formId, new { pageSize = 50 }))["items"]!.AsArray()
            .ToDictionary(i => i!["data"]!["title"]!.GetValue<string>(), i => i!["data"]!);
        Assert.Equal(["r11", "r3", "r4", "r5", "r6", "r8", "r9"], items.Keys.Order(StringComparer.Ordinal).ToArray());
        string Id(string title, string key) => items[title][key]!["id"]!.GetValue<string>();
        Assert.Equal(credit2.ToString(), Id("r3", "unit"));
        Assert.Equal(credit2.ToString(), Id("r4", "unit"));
        Assert.Equal(credit1.ToString(), Id("r5", "unit"));
        Assert.Equal(legal.ToString(), Id("r6", "unit"));
        Assert.Equal(ali2.ToString(), Id("r8", "owner"));
        Assert.Equal(ali1.ToString(), Id("r9", "owner"));
        Assert.Equal(tehran.ToString(), Id("r11", "unit"));
        Assert.Equal(ali1.ToString(), Id("r11", "owner"));
        Assert.Equal(loans.ToString(), Id("r11", "team"));
        Assert.Equal([maryam.ToString(), ali2.ToString()], items["r11"]["reviewers"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray());
    }

    /// <summary>A list of people holds people: a text among them (a name the import did not resolve, or one sent by hand)
    /// is refused, not stored as it is.</summary>
    [DbFact]
    public async Task AListOfPeopleHoldsOnlyPeople()
    {
        await app.CreateUser("ip_admin2", admin: true);
        var admin = await app.Login("ip_admin2");
        var someone = await app.CreateUser("ip_someone", displayName: "بازبین نمونه");
        var ws = await FormsKit.Workspace(admin, "people-list");
        var formId = await FormsKit.Form(admin, ws, "people", """{"components":[{"type":"users","key":"reviewers","label":"بازبین‌ها"}]}""");
        var bad = await FormsKit.TryCreate(admin, formId, new { reviewers = new object[] { new { type = "user", id = someone }, "علی رضایی" } });
        Assert.Equal(422, (int)bad.StatusCode);
        Assert.Equal("مقدار «بازبین‌ها» درست نیست.", (await FormsKit.ErrorBody(bad))["errors"]!["reviewers"]![0]!.GetValue<string>());
        var ok = await FormsKit.Create(admin, formId, new { reviewers = new object[] { new { type = "user", id = someone } } });
        Assert.NotNull(ok["id"]);
    }
}
