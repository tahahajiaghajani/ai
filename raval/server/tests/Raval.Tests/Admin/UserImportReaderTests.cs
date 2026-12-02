using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Http;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The user import reads files within bounds (like the forms import): only the used rows and cells of a sheet, at most
/// 500 columns, xlsx files that unpack to 200 MB at most, files of 30 MB at most, and CSV as a stream that stops one
/// row past the row limit. Row numbers in the preview are the file's own.
/// </summary>
public class UserImportReaderTests
{
    private static byte[] Xlsx(Action<IXLWorksheet> fill)
    {
        using var wb = new XLWorkbook();
        fill(wb.Worksheets.Add("کاربران"));
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static List<ImportRowInput> Parse(byte[] bytes, string name) => UserImportService.Parse(new MemoryStream(bytes), name);

    [Fact]
    public void ASparseSheetIsReadByItsCells()
    {
        var watch = Stopwatch.StartNew();
        var rows = Parse(Xlsx(s =>
        {
            s.Cell("A1").Value = "نام کاربری";
            s.Cell("B1").Value = "کد ملی";
            s.Cell("A3").Value = "a.rezaei";
            s.Cell("B3").Value = 12345679; // a number keeps its digits
            s.Cell("A1048576").Value = "z.last";
        }), "users.xlsx");
        Assert.Equal(["a.rezaei", "z.last"], rows.Select(r => r.Username));
        Assert.Equal("12345679", rows[0].NationalCode);
        // the preview names the sheet's own rows, blank rows included
        Assert.Equal([3, 1048576], rows.Select(r => r.Row));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());
    }

    [Fact]
    public void ACellInTheLastColumnIsRefusedUpFront()
    {
        // it would make every one of the rows 16,384 cells wide
        var bytes = Xlsx(s =>
        {
            s.Cell("A1").Value = "نام کاربری";
            s.Cell("XFD1").Value = "x";
            for (var r = 2; r <= 300; r++) s.Cell(r, 1).Value = "user" + r;
        });
        var e = Assert.Throws<ApiException>(() => Parse(bytes, "wide.xlsx"));
        Assert.Contains("ستون", e.Message);
        Assert.Contains("۵۰۰", e.Message);
    }

    [Fact]
    public void AFormulaGivesTheValueSavedWithItAndIsNeverCalculated()
    {
        var bytes = Xlsx(s =>
        {
            s.Cell("A1").Value = "نام کاربری";
            s.Cell("B1").Value = "سمت";
            s.Cell("A2").Value = "ali";
            s.Cell("B2").FormulaA1 = "COUNTBLANK(C1:XFD1048576)";
            s.Cell("A3").Value = "reza";
            s.Cell("B3").FormulaA1 = "\"x\"&\"y\"";
        });
        // Excel saves each formula's last value next to it; give B3 one
        using var ms = new MemoryStream();
        ms.Write(bytes);
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
        {
            var sheet = zip.Entries.First(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal) && e.FullName.EndsWith(".xml", StringComparison.Ordinal));
            string xml;
            using (var r = new StreamReader(sheet.Open())) xml = r.ReadToEnd();
            var cell = new System.Text.RegularExpressions.Regex("<(?<p>(\\w+:)?)c r=\"B3\"[^>]*>.*?</\\k<p>c>");
            Assert.Matches(cell, xml);
            xml = cell.Replace(xml, "<${p}c r=\"B3\" t=\"str\"><${p}f>\"x\"&amp;\"y\"</${p}f><${p}v>کارشناس</${p}v></${p}c>");
            sheet.Delete();
            using var w = new StreamWriter(zip.CreateEntry(sheet.FullName).Open());
            w.Write(xml);
        }
        var rows = Parse(ms.ToArray(), "formulas.xlsx");
        Assert.Equal(["ali", "reza"], rows.Select(r => r.Username));
        Assert.Null(rows[0].Title);
        Assert.Equal("کارشناس", rows[1].Title);
    }

    [Fact]
    public void AnXlsxThatUnpacksPastTheLimitIsNotOpened()
    {
        // a valid workbook plus a part of 201 MB of zeros (a few hundred KB packed)
        var plain = Xlsx(s => { s.Cell("A1").Value = "نام کاربری"; s.Cell("A2").Value = "a.rezaei"; });
        using var packed = new MemoryStream();
        using (var source = new ZipArchive(new MemoryStream(plain), ZipArchiveMode.Read))
        using (var target = new ZipArchive(packed, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                using var from = entry.Open();
                using var to = target.CreateEntry(entry.FullName).Open();
                from.CopyTo(to);
            }
            using var big = target.CreateEntry("xl/media/zeros.bin", CompressionLevel.Fastest).Open();
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i < 201; i++) big.Write(chunk);
        }
        var e = Assert.Throws<ApiException>(() => Parse(packed.ToArray(), "bomb.xlsx"));
        Assert.Contains("بزرگ", e.Message);
    }

    [Fact]
    public void AFileOverThirtyMegabytesIsRefusedBeforeItIsRead()
    {
        var bytes = new byte[31 * 1024 * 1024];
        Encoding.ASCII.GetBytes("username\n").CopyTo(bytes, 0);
        Array.Fill(bytes, (byte)'a', 9, bytes.Length - 9);
        var e = Assert.Throws<ApiException>(() => Parse(bytes, "users.csv"));
        Assert.Contains("مگابایت", e.Message);
        Assert.Contains("۳۰", e.Message);
    }

    [Fact]
    public void CsvIsReadUpToOneRowPastTheLimit()
    {
        var csv = new StringBuilder("username,displayName\n");
        for (var i = 0; i <= UserImportService.MaxRows; i++) csv.Append("user").Append(i).Append(",نام ").Append(i).Append('\n');
        var e = Assert.Throws<ApiException>(() => Parse(Encoding.UTF8.GetBytes(csv.ToString()), "users.csv"));
        Assert.Contains("۲۰٬۰۰۰", e.Message);

        // exactly at the limit is fine, blank lines do not count
        csv.Clear().Append("username\n");
        for (var i = 0; i < UserImportService.MaxRows; i++) csv.Append("user").Append(i).Append("\n\n");
        Assert.Equal(UserImportService.MaxRows, Parse(Encoding.UTF8.GetBytes(csv.ToString()), "users.csv").Count);
    }

    [Fact]
    public void CsvWithTooManyColumnsIsRefused()
    {
        var header = "username," + string.Join(",", Enumerable.Range(1, 600).Select(i => "attr:a" + i));
        var e = Assert.Throws<ApiException>(() => Parse(Encoding.UTF8.GetBytes(header + "\nx\n"), "users.csv"));
        Assert.Contains("ستون", e.Message);
        // empty fields past the header are not columns (and never kept)
        var rows = Parse(Encoding.UTF8.GetBytes("username,displayName" + new string(',', 100_000) + "\nali,علی" + new string(',', 100_000) + "\n"), "users.csv");
        Assert.Equal("علی", Assert.Single(rows).DisplayName);
    }

    [Fact]
    public void CsvKeepsQuotesDelimitersLineBreaksAndEncodings()
    {
        // UTF-8 with a byte order mark, semicolons, quoted delimiters and line breaks, CRLF and a lone CR
        var text = "﻿username;displayName;title\r\n\"m.karimi\";\"کریمی; مریم\";\"کارشناس \"\"ارشد\"\"\nاعتبارات\"\r\nh.ahmadi;حسین;\rr.rad;رضا;مدیر";
        var rows = Parse(Encoding.UTF8.GetBytes(text), "users.csv");
        Assert.Equal(["m.karimi", "h.ahmadi", "r.rad"], rows.Select(r => r.Username));
        Assert.Equal("کریمی; مریم", rows[0].DisplayName);
        Assert.Equal("کارشناس \"ارشد\"\nاعتبارات", rows[0].Title);
        Assert.Null(rows[1].Title);
        Assert.Equal("مدیر", rows[2].Title);
        Assert.Equal([2, 3, 4], rows.Select(r => r.Row));

        // Excel's «Unicode text»: UTF-16 with tabs
        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("username\tdisplayName\r\nali\tعلی\r\n")).ToArray();
        var u = Assert.Single(Parse(utf16, "users.csv"));
        Assert.Equal(("ali", "علی"), (u.Username, u.DisplayName));
    }
}

/// <summary>The import endpoints refuse oversized files and bodies (a server of its own: the sign-in rate limit is per server).</summary>
public class UserImportEndpointTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task ImportFilesAndBodiesAreBounded()
    {
        await app.User("ib_admin", admin: true);
        var admin = await app.Login("ib_admin");

        // a file over the limit is refused before it is copied or read
        var big = new byte[31 * 1024 * 1024];
        Encoding.ASCII.GetBytes("username\n").CopyTo(big, 0);
        Array.Fill(big, (byte)'a', 9, big.Length - 9);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(big), "file", "users.csv");
        var r = await admin.PostAsync("/api/admin/users/import/preview?mode=create", form);
        Assert.Equal(400, (int)r.StatusCode);
        Assert.Contains("مگابایت", await r.Content.ReadAsStringAsync());

        // and the server stops reading such requests early (Kestrel enforces it; the test server does not)
        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        long? Limit(string path) => endpoints
            .Single(e => "/" + e.RoutePattern.RawText?.Trim('/') == path && e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains("POST") == true)
            .Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize;
        Assert.InRange(Limit("/api/admin/users/import/preview") ?? long.MaxValue, 30L * 1024 * 1024, 31L * 1024 * 1024);
        Assert.Equal(UserImportService.MaxCommitBytes, Limit("/api/admin/users/import"));
    }
}
