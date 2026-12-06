using ClosedXML.Excel;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// The forms import reads an xlsx as a stream of cell values (XlsxSheetReader), not through ClosedXML's object model:
/// what the cells hold — text, numbers, dates, times, yes/no — still arrives as the form's values.
/// </summary>
public class ExcelImportValuesTests(TestApp app) : IClassFixture<TestApp>
{
    [DbFact]
    public async Task AWorkbooksCellsImportAsTheirValues()
    {
        await app.CreateUser("xi_admin", admin: true);
        var admin = await app.Login("xi_admin");
        var ws = await FormsKit.Workspace(admin, "xlsx-values");
        var formId = await FormsKit.Form(admin, ws, "values", """
            {"components":[
              {"type":"text","key":"name","label":"نام","required":true},
              {"type":"number","key":"amount","label":"مبلغ"},
              {"type":"date","key":"since","label":"از تاریخ"},
              {"type":"time","key":"at","label":"ساعت"},
              {"type":"checkbox","key":"vip","label":"ویژه"}
            ]}
            """);
        byte[] bytes;
        using (var wb = new XLWorkbook())
        {
            var s = wb.Worksheets.Add("مشتریان");
            string[] headers = ["نام", "مبلغ", "از تاریخ", "ساعت", "ویژه"];
            for (var i = 0; i < headers.Length; i++) s.Cell(1, i + 1).Value = headers[i];
            s.Cell("A2").Value = "علی";
            s.Cell("B2").Value = 1_250_000;
            s.Cell("C2").Value = new DateTime(2026, 4, 4);
            s.Cell("D2").Value = new TimeSpan(8, 30, 0);
            s.Cell("E2").Value = true;
            s.Cell("A4").Value = "رضا"; // an empty row between is skipped
            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            bytes = ms.ToArray();
        }
        var blob = await FormsKit.Upload(admin, "values.xlsx", bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        var preview = await admin.PostJson($"/api/forms/{formId}/import/preview", new { blobId = blob });
        Assert.Equal(2, preview["rowCount"]!.GetValue<int>());
        var done = await admin.PostJson($"/api/forms/{formId}/import", new { blobId = blob, commit = true, skipInvalid = true });
        Assert.Equal(2, done["imported"]!.GetValue<int>());
        var items = (await FormsKit.List(admin, formId, new { sort = "name:desc" }))["items"]!.AsArray();
        var ali = items.Single(i => i!["data"]!["name"]!.GetValue<string>() == "علی")!["data"]!;
        Assert.Equal(1_250_000m, ali["amount"]!.GetValue<decimal>());
        Assert.Equal("2026-04-04", ali["since"]!.GetValue<string>());
        Assert.Equal("08:30", ali["at"]!.GetValue<string>());
        Assert.True(ali["vip"]!.GetValue<bool>());
    }
}
