using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Http;
using Raval.Core.Security;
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

/// <summary>
/// An xlsx is read as a stream of cell values (<see cref="XlsxSheetReader"/>, the users and forms imports alike), never
/// through the workbook's object model: the ranges a file declares are not expanded — a 6 KB file with a hyperlink or
/// an array formula over the whole sheet once pinned a CPU or exhausted memory inside <c>new XLWorkbook()</c>, before
/// any bound was checked — and only the shared strings the kept cells show are held.
/// </summary>
public class XlsxSheetReaderTests
{
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private static XlsxSheetReader.Options Limits(int rows = 100, long text = 1 << 20) => new()
    {
        MaxRows = rows, MaxColumns = 50, MaxUnpackedBytes = 50L * 1024 * 1024, MaxTextChars = text,
        TooManyColumns = () => ApiException.BadRequest("ستون‌ها بیش از حد است."),
    };

    private static XlsxSheetReader.Sheet Read(byte[] bytes, XlsxSheetReader.Options? limits = null) =>
        XlsxSheetReader.Read(new MemoryStream(bytes), limits ?? Limits());

    /// <summary>A workbook saved by ClosedXML whose first sheet's XML gets <paramref name="fragment"/> before <paramref name="before"/>.</summary>
    private static byte[] Crafted(Action<IXLWorksheet> fill, string before, string fragment)
    {
        using var plain = new MemoryStream();
        using (var wb = new XLWorkbook())
        {
            fill(wb.Worksheets.Add("Sheet1"));
            wb.SaveAs(plain);
        }
        var crafted = new MemoryStream();
        using (var src = new ZipArchive(new MemoryStream(plain.ToArray()), ZipArchiveMode.Read))
        using (var dst = new ZipArchive(crafted, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var e in src.Entries)
            {
                using var from = e.Open();
                using var to = dst.CreateEntry(e.FullName).Open();
                if (e.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal))
                {
                    var xml = new StreamReader(from).ReadToEnd();
                    var at = xml.IndexOf(before, StringComparison.Ordinal);
                    Assert.True(at > 0, before);
                    to.Write(Encoding.UTF8.GetBytes(xml.Insert(at, fragment)));
                }
                else from.CopyTo(to);
            }
        return crafted.ToArray();
    }

    /// <summary>A package written by hand: one sheet (its sheetData), shared strings and styles when given.</summary>
    private static byte[] Package(string sheetData, string? sharedStrings = null, string? styles = null, bool date1904 = false)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Part(string name, string xml)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(xml);
            }
            Part("[Content_Types].xml", """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>""");
            Part("_rels/.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r1" Type="{Rel}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Part("xl/workbook.xml", $"""<workbook xmlns="{Main}" xmlns:r="{Rel}"><workbookPr{(date1904 ? " date1904=\"1\"" : "")}/><sheets><sheet name="S" sheetId="1" r:id="rS"/></sheets></workbook>""");
            Part("xl/_rels/workbook.xml.rels", $"""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rT" Type="{Rel}/sharedStrings" Target="sharedStrings.xml"/>
                  <Relationship Id="rY" Type="{Rel}/styles" Target="/xl/styles.xml"/>
                  <Relationship Id="rS" Type="{Rel}/worksheet" Target="worksheets/../worksheets/sheet1.xml"/>
                </Relationships>
                """);
            Part("xl/worksheets/sheet1.xml", $"""<worksheet xmlns="{Main}"><sheetData>{sheetData}</sheetData></worksheet>""");
            if (sharedStrings is not null) Part("xl/sharedStrings.xml", $"""<sst xmlns="{Main}">{sharedStrings}</sst>""");
            if (styles is not null) Part("xl/styles.xml", $"""<styleSheet xmlns="{Main}">{styles}</styleSheet>""");
        }
        return ms.ToArray();
    }

    [Fact]
    public void RangesTheFileDeclaresAreNeverExpanded()
    {
        void Users(IXLWorksheet s)
        {
            s.Cell("A1").Value = "نام کاربری";
            s.Cell("A2").Value = "ali";
        }
        // the reported files: 6 KB each, a hyperlink or an array formula over the whole sheet, and the other ranges a
        // sheet may declare over it (merged cells, validation, conditional formats, a shared formula)
        var files = new[]
        {
            Crafted(Users, "<x:printOptions", "<x:hyperlinks><x:hyperlink ref=\"C2:XFD1048576\" location=\"'Sheet1'!A1\" display=\"x\"/></x:hyperlinks>"),
            Crafted(Users, "</x:sheetData>", "<x:row r=\"5\"><x:c r=\"C5\"><x:f t=\"array\" ref=\"C5:XFD1048576\">1</x:f><x:v>1</x:v></x:c></x:row>"),
            Crafted(Users, "</x:sheetData>", "<x:row r=\"6\"><x:c r=\"B6\"><x:f t=\"shared\" ref=\"B6:XFD1048576\" si=\"0\">1</x:f><x:v>1</x:v></x:c></x:row>"),
            Crafted(Users, "<x:printOptions", "<x:mergeCells><x:mergeCell ref=\"C2:XFD1048576\"/></x:mergeCells>"),
            Crafted(Users, "<x:printOptions", "<x:conditionalFormatting sqref=\"A1:XFD1048576\"><x:cfRule type=\"expression\" priority=\"1\"><x:formula>1</x:formula></x:cfRule></x:conditionalFormatting>"),
        };
        foreach (var bytes in files)
        {
            Assert.True(bytes.Length < 10_000);
            var watch = Stopwatch.StartNew();
            var rows = UserImportService.Parse(new MemoryStream(bytes), "users.xlsx");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
            Assert.Equal("ali", Assert.Single(rows).Username);
        }
    }

    [Fact]
    public void ValuesComeOutAsTheSheetShowsThem()
    {
        var bytes = Xlsx(s =>
        {
            string[] heads = ["نام کاربری", "سمت", "ویژگی:n", "ویژگی:d", "ویژگی:dt", "ویژگی:t", "ویژگی:b", "ویژگی:e", "ویژگی:f"];
            for (var i = 0; i < heads.Length; i++) s.Cell(1, i + 1).Value = heads[i];
            s.Cell("A2").Value = "ali";
            s.Cell("B2").Value = "کارشناس";
            s.Cell("C2").Value = 1234.5;
            s.Cell("D2").Value = new DateTime(2024, 1, 2);
            s.Cell("E2").Value = new DateTime(2024, 1, 2, 10, 30, 0);
            s.Cell("F2").Value = new TimeSpan(1, 2, 3, 4); // a day, two hours, …
            s.Cell("G2").Value = true;
            s.Cell("H2").Value = XLError.NoValueAvailable;
            s.Cell("I2").Value = 45292;
            s.Cell("I2").Style.NumberFormat.Format = "yyyy-mm-dd";
        });
        var row = Assert.Single(UserImportService.Parse(new MemoryStream(bytes), "users.xlsx"));
        Assert.Equal(("ali", "کارشناس"), (row.Username, row.Title));
        string A(string k) => row.Attributes![k]!.GetValue<string>();
        Assert.Equal(["1234.5", "2024-01-02", "2024-01-02 10:30:00", "26:03:04", "TRUE", "#N/A", "2024-01-01"],
            [A("n"), A("d"), A("dt"), A("t"), A("b"), A("e"), A("f")]);

        // shared strings (rich text runs joined, phonetic runs left out), inline strings, formulas' saved values,
        // number formats of the file's own, the 1904 date system
        var sheet = Read(Package("""
            <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="inlineStr"><is><t>عنوان</t></is></c><c r="C1" t="s"><v>2</v></c><c r="D1" t="s"><v>2</v></c></row>
            <row r="3"><c r="A3" t="s"><v>1</v></c><c r="B3" t="str"><f>A3&amp;"!"</f><v>x!</v></c><c r="C3" s="1"><v>1</v></c><c r="D3" s="2"><f>NOW()</f><v>0.5</v></c></row>
            """, """
            <si><t>نام کاربری</t></si>
            <si><r><t>ع</t></r><r><rPr><b/></rPr><t xml:space="preserve">لی </t></r><rPh sb="0" eb="1"><t>phonetic</t></rPh></si>
            <si><t>مقدار</t></si>
            """, """
            <numFmts count="2"><numFmt numFmtId="164" formatCode="[$-fa-IR]yyyy/mm/dd;@"/><numFmt numFmtId="165" formatCode="[h]:mm"/></numFmts>
            <cellStyleXfs count="1"><xf numFmtId="49"/></cellStyleXfs><cellXfs count="3"><xf numFmtId="0"/><xf numFmtId="164"/><xf numFmtId="165"/></cellXfs>
            """,
            date1904: true));
        Assert.Equal(["نام کاربری", "عنوان", "مقدار", "مقدار"], sheet.Headers!.Select(h => h!.Value.Text));
        var (number, cells) = Assert.Single(sheet.Rows);
        Assert.Equal(3, number);
        Assert.Equal("علی ", cells[0].Cell.Text);
        Assert.Equal("x!", cells[1].Cell.Text);
        Assert.Equal((XlsxSheetReader.Kind.DateTime, new DateTime(1904, 1, 2)), (cells[2].Cell.Kind, cells[2].Cell.DateTime));
        Assert.Equal((XlsxSheetReader.Kind.TimeSpan, TimeSpan.FromHours(12)), (cells[3].Cell.Kind, cells[3].Cell.TimeSpan));
    }

    [Fact]
    public void OnlyTheSharedStringsTheKeptCellsShowAreHeldAndCounted()
    {
        // unused items between used ones (a workbook's other sheets) keep their places; a long one is never held
        var unused = $"<si><t>{new string('x', 30_000)}</t></si>";
        var strings = "<si><t>username</t></si>" + unused + "<si><t>ali</t></si>" + unused + "<si><t>  </t></si><si><t>reza</t></si>";
        var sheet = Read(Package("""
            <row r="1"><c r="A1" t="s"><v>0</v></c></row>
            <row r="2"><c r="A2" t="s"><v>2</v></c></row>
            <row r="3"><c r="A3" t="s"><v>4</v></c></row>
            <row r="4"><c r="A4" t="s"><v>5</v></c></row>
            """, strings), Limits(text: 1_000));
        Assert.Equal("username", sheet.Headers![0]!.Value.Text);
        // a row of spaces is no row: the file's own row numbers stay
        Assert.Equal([(2, "ali"), (4, "reza")], sheet.Rows.Select(r => (r.Row, r.Cells.Single().Cell.Text)));

        // every cell that shows a string counts: one long string in many cells is as much text as many long strings
        var many = string.Concat(Enumerable.Range(2, 40).Select(r => $"<row r=\"{r}\"><c r=\"A{r}\" t=\"s\"><v>1</v></c></row>"));
        var e = Assert.Throws<ApiException>(() => Read(Package("<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c></row>" + many,
            "<si><t>username</t></si><si><t>" + new string('y', 1_000) + "</t></si>"), Limits(text: 30_000)));
        Assert.Contains("بزرگ", e.Message);
        // and no cell holds more than Excel lets one hold
        e = Assert.Throws<ApiException>(() => Read(Package(
            $"<row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>{new string('z', XlsxSheetReader.MaxCellChars + 1)}</t></is></c></row>")));
        Assert.Contains("بزرگ", e.Message);
    }

    [Fact]
    public void RowsStopOnePastTheLimitAndColumnsAtTheHeader()
    {
        var rows = string.Concat(Enumerable.Range(2, 1_000).Select(r => $"<row r=\"{r}\"><c r=\"A{r}\"><v>{r}</v></c><c r=\"XFD{r}\"><v>1</v></c></row>"));
        var sheet = Read(Package("<row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>n</t></is></c></row>" + rows), Limits(rows: 10));
        Assert.Equal(11, sheet.Rows.Count);
        Assert.All(sheet.Rows, r => Assert.Equal(1, Assert.Single(r.Cells).Column));
        // a header cell past the column limit is refused before the rows are read
        Assert.Throws<ApiException>(() => Read(Package("<row r=\"1\"><c r=\"A1\"><v>1</v></c><c r=\"AZ1\"><v>2</v></c></row>")));
        // not a workbook, or a workbook without its sheet
        Assert.Contains("خوانده نشد", Assert.Throws<ApiException>(() => Read(Encoding.UTF8.GetBytes("username\nali\n"))).Message);
        Assert.Equal("ok", Read(Package("<row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>ok</t></is></c></row>")).Headers![0]!.Value.Text);
    }

    private static byte[] Xlsx(Action<IXLWorksheet> fill)
    {
        using var wb = new XLWorkbook();
        fill(wb.Worksheets.Add("کاربران"));
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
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

    [DbFact]
    public async Task WhatPreviewsCleanlyCommitsThroughItsFile()
    {
        await app.User("ic_admin", admin: true);
        var admin = await app.Login("ic_admin");
        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        long? Limit(string path) => endpoints
            .Single(e => "/" + e.RoutePattern.RawText?.Trim('/') == path && e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains("POST") == true)
            .Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize;

        // the reported file: 20,000 rows of 100 attributes under 37-character names is 4 MB, but its rows as the
        // preview's JSON (every name on every row) are some 92 MB, past the JSON commit's limit (a 413 under Kestrel)
        var names = Enumerable.Range(1, 100).Select(i => $"branch_attribute_name_long_enough_{i:000}").ToList();
        var csv = new StringBuilder("username,").Append(string.Join(",", names.Select(n => "attr:" + n))).Append('\n');
        var ones = string.Join(",", Enumerable.Repeat("1", 100));
        for (var r = 0; r < UserImportService.MaxRows; r++) csv.Append('u').Append(r).Append(',').Append(ones).Append('\n');
        Assert.True(Encoding.UTF8.GetByteCount(csv.ToString()) < UserImportService.MaxFileMb * 1024L * 1024L);
        var row = new ImportRowInput { Row = UserImportService.MaxRows + 1, Username = "u19999", Attributes = new JsonObject(names.Select(n => KeyValuePair.Create(n, (JsonNode?)"1"))) };
        Assert.True((long)UserImportService.MaxRows * JsonSerializer.SerializeToUtf8Bytes(row, Json.Options).Length > UserImportService.MaxCommitBytes);
        // so the page commits the file the preview read, within the preview's own limit
        Assert.Equal(Limit("/api/admin/users/import/preview"), Limit("/api/admin/users/import/file"));

        // and the file commits as it previewed: the rows without errors, the source and options as asked
        var file = Encoding.UTF8.GetBytes("username,displayName,manager,attr:branch_code\nfc.one,یک,,101\nfc.two,دو,,102\nfc.bad,بد,nobody,103\n");
        MultipartFormDataContent Form()
        {
            var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(file), "file", "users.csv");
            return form;
        }
        using (var form = Form())
            Assert.Equal(1, (await (await admin.PostAsync("/api/admin/users/import/preview?mode=create", form)).Json())["summary"]!["errors"]!.GetValue<int>());
        JsonNode result;
        using (var form = Form())
            result = await (await admin.PostAsync("/api/admin/users/import/file?mode=create&source=ldap&generatePasswords=false", form)).Json();
        Assert.Equal(2, result["created"]!.GetValue<int>());
        Assert.Equal("fc.bad", Assert.Single(result["rejected"]!.AsArray())!.Str("username"));
        Assert.Empty(result["passwords"]!.AsArray());
        var one = await app.Db.One<(string Source, JsonObject Attributes)>("select source, attributes from iam.users where username = 'fc.one'");
        Assert.Equal(("ldap", "101"), (one.Source, one.Attributes["branch_code"]!.GetValue<string>()));
    }
}

/// <summary>
/// The preview's messages stay proportionate to the file: the attribute columns are checked once, by their names in the
/// header; a row lists a few messages at most (the last says how many more), one each once many are listed; and a list
/// of groups is neither split nor checked name by name past what a row may name.
/// </summary>
public class UserImportPreviewTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static List<ImportRowInput> Parse(string csv) => UserImportService.Parse(new MemoryStream(Encoding.UTF8.GetBytes(csv)), "users.csv");

    [DbFact]
    public async Task APreviewIsNotManyTimesLargerThanItsFile()
    {
        var adminId = await app.User("pv_admin", admin: true);

        // the reported file: 2,000 rows under 499 attribute columns whose names are not attribute names (a million
        // messages and a 140 MB preview before): one message, for the header
        var header = "username," + string.Join(",", Enumerable.Range(1, 499).Select(i => "attr:" + i + "x"));
        var csv = new StringBuilder(header).Append('\n');
        var ones = string.Join(",", Enumerable.Repeat("1", 499));
        for (var r = 0; r < 2_000; r++) csv.Append('u').Append(r).Append(',').Append(ones).Append('\n');
        var e = Assert.Throws<ApiException>(() => Parse(csv.ToString()));
        Assert.Contains("«1x»، «2x»، «3x» و ۴۹۶ ستون دیگر", e.Message);
        // more attribute columns than a person may have attributes
        e = Assert.Throws<ApiException>(() => Parse("username," + string.Join(",", Enumerable.Range(1, 101).Select(i => "attr:a" + i)) + "\nali\n"));
        Assert.Contains("۱۰۰", e.Message);

        // valid columns, and rows with more problems than anyone reads: each lists five messages at most
        csv.Clear().Append("username,groups,manager,status,nationalCode,mobile,email,")
            .Append(string.Join(",", Enumerable.Range(1, 100).Select(i => "attr:a" + i))).Append('\n');
        var attrs = string.Join(",", Enumerable.Repeat("1", 100));
        var someGroups = string.Join("|", Enumerable.Range(1, 50).Select(i => "g" + i));
        var manyGroups = string.Join("|", Enumerable.Range(1, 1_000).Select(i => "g" + i));
        for (var r = 0; r < 2_000; r++)
            csv.Append('u').Append(r).Append(',').Append(r % 2 == 0 ? someGroups : manyGroups).Append(",nobody,?,123,123,x,").Append(attrs).Append('\n');
        var bytes = Encoding.UTF8.GetBytes(csv.ToString());
        var rows = UserImportService.Parse(new MemoryStream(bytes), "users.csv");
        using var scope = app.Services.CreateScope();
        var preview = await scope.ServiceProvider.GetRequiredService<UserImportService>().Preview(app.Ctx(adminId, "pv_admin", admin: true), rows, "create", default);
        var response = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(preview, Json.Options);
        var listed = System.Text.Json.Nodes.JsonNode.Parse(response)!["rows"]!.AsArray().Select(r => r!["errors"]!.AsArray().Select(x => x!.GetValue<string>()).ToList()).ToList();
        Assert.True(response.Length < 3L * bytes.Length, $"file {bytes.Length:N0} bytes, preview {response.Length:N0} bytes");
        Assert.All(listed, l => Assert.InRange(l.Count, 2, 5));
        Assert.Equal("و ۳ خطای دیگر.", listed[0][^1]);   // seven problems: no name, email, mobile, national code, manager, groups, status
        Assert.Equal(1_000 * 5 + 1_000 * 2, listed.Sum(l => l.Count)); // five a row until 5,000 are listed, then one (and how many more)

        // unknown groups are one message naming the first few; a list longer than a row may name is not checked name by name
        var groups = await scope.ServiceProvider.GetRequiredService<UserImportService>().Preview(app.Ctx(adminId, "pv_admin", admin: true),
            Parse($"username,displayName,groups\na1,الف,{someGroups}\na2,ب,{manyGroups}\n"), "create", default);
        var messages = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(groups, Json.Options))!["rows"]!.AsArray()
            .Select(r => Assert.Single(r!["errors"]!.AsArray())!.GetValue<string>()).ToList();
        Assert.Equal(["گروه‌های محلی «g1»، «g2»، «g3» و ۴۷ گروه دیگر پیدا نشدند.", "بیش از ۱۰۰ گروه در یک سطر آمده است."], messages);
    }
}
