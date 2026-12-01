using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Tests.Bpm;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Findings of the views review (docs/spec/WORK.md §A): a move never tells a sensitive value the form's rules lock, a
/// board request is bounded like a table page, a window day with a time that does not exist is a bad request, and a
/// move keeps what the open step of the record's case requires.
/// </summary>
public class ViewsReviewTests(TestApp app) : IClassFixture<TestApp>
{
    private static Task<HttpResponseMessage> Patch(HttpClient c, Guid form, Guid record, object set, int? expectedVersion) =>
        c.PatchAsJsonAsync($"/api/forms/{form}/records/{record}", new { set, expectedVersion });

    private static async Task<int> Version(HttpClient c, Guid form, Guid record) =>
        (await c.GetJson($"/api/forms/{form}/records/{record}"))["record"]!["version"]!.GetValue<int>();

    private static async Task<string> Text(HttpResponseMessage r) => $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}";

    private static async Task<Guid> NewRecord(HttpClient c, Guid form, object data) =>
        Guid.Parse((await FormsKit.Create(c, form, data))["id"]!.GetValue<string>());

    private async Task<JsonNode?> Stored(Guid record)
    {
        await using var c = await app.Database.Db.OpenAsync();
        var data = await c.ExecuteScalarAsync<string>("select data::text from forms.records where id = @record", new { record });
        return JsonNode.Parse(data!);
    }

    // ------------------------------------------------------------------------------------------ days and times that do not exist

    [DbFact]
    public async Task AWindowDayWithAnImpossibleTimeIsABadRequestNotAServerError()
    {
        await app.CreateUser("rw_admin", admin: true);
        var admin = await app.Login("rw_admin");
        var ws = await FormsKit.Workspace(admin, "rv-window");
        var form = await FormsKit.Form(admin, ws, "rv-dates", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"date","key":"start","label":"آغاز"},
              {"type":"datetime","key":"meeting","label":"جلسه"}
            ]}
            """);
        foreach (var day in new[] { "1404/09/10 25:00", "1404/09/10 23:99", "۱۴۰۴/۰۹/۱۰ ۲۴:۰۰" })
        {
            var r = await admin.PostAsJsonAsync($"/api/forms/{form}/records/query", new { window = new { field = "start", from = day, to = "1404/09/30" } });
            Assert.True((int)r.StatusCode == 400, $"{day}: {await Text(r)}");
        }
        // a date field given such a value is a validation error, not a server error
        var id = await NewRecord(admin, form, new { customer = "مشتری", start = "2025-12-01" });
        var patch = await Patch(admin, form, id, new { start = "1404/09/10 25:00" }, await Version(admin, form, id));
        Assert.True((int)patch.StatusCode == 422, await Text(patch));
        Assert.Equal("تاریخ درست نیست.", (await FormsKit.ErrorBody(patch))["errors"]!["start"]![0]!.GetValue<string>());

        // Tehran's midnight did not exist on ۲ فروردین in the years of daylight saving (clocks went from 00:00 to 01:00):
        // the day still starts, at 01:00 (20:30 UTC the evening before)
        var spring = await NewRecord(admin, form, new { customer = "بهار ۱۴۰۰", start = "1400/01/02", meeting = "2021-03-22" });
        var stored = (await Stored(spring))!;
        Assert.Equal("2021-03-22", stored["start"]!.GetValue<string>());
        Assert.Equal("2021-03-21T20:30:00.000Z", stored["meeting"]!.GetValue<string>());
        var window = await FormsKit.List(admin, form, new { window = new { field = "start", from = "1400/01/02", to = "1400/01/02" } });
        Assert.Equal(1, window["total"]!.GetValue<long>());
        Assert.Equal(1, (await FormsKit.List(admin, form, new { window = new { field = "meeting", from = "1400/01/02", to = "1400/01/02" } }))["total"]!.GetValue<long>());
    }
}
