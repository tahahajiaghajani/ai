using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Storage;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

public sealed record ImportPreviewInput(Guid BlobId);
public sealed record ImportInput(Guid BlobId, Dictionary<string, string?>? Mapping, bool Commit, bool SkipInvalid);

/// <summary>
/// Excel (ClosedXML) and CSV: export of the records a person may read (masked as on screen, audited, ExportData),
/// an import template, and import with a column-mapping step — every row goes through the same save pipeline as the
/// form (validation, unique checks, numbering) inside one transaction with a savepoint per row, so a dry run reports
/// per-row errors and a commit imports all rows or only the valid ones.
/// </summary>
public sealed class ExcelIo(Db db, FormStore forms, RecordQuery query, RecordStore records, RecordSecurity security, AccessService access,
    AuditService audit, BlobStore blobs)
{
    public const int MaxExport = 100_000;
    public const int MaxImport = 5_000;
    /// <summary>Columns an import file may have (a form has far fewer fields).</summary>
    public const int MaxImportColumns = 500;
    /// <summary>Size of an import file: 5,000 rows fit easily; larger files are refused before they are read.</summary>
    public const int MaxImportMb = 30;
    /// <summary>Unpacked size of an xlsx (its XML parts): a few-KB zip can otherwise unpack to gigabytes.</summary>
    private const long MaxXlsxUnpacked = 200L * 1024 * 1024;

    // ================================================================== export

    public async Task<(byte[] Bytes, string FileName, string ContentType)> Export(UserContext who, FormRow form, ListQuery q, string? format, CancellationToken ct = default)
    {
        var perms = await access.Effective(who, form.SecurableId, ct);
        if (!perms.Has(Perm.ExportData)) throw ApiException.Forbidden("اجازهٔ خروجی گرفتن از این فرم را ندارید.");
        var b = await query.Build(who, form, q, ct);
        b.Args.Add("cap", MaxExport + 1);
        var rows = (await db.Query<RecordRow>($"""
            select {RecordStore.NamedCols} from forms.records r {RecordStore.NamedJoins}
            where {b.Where} order by {b.OrderBy} limit @cap
            """, b.Args, ct)).ToList();
        if (rows.Count > MaxExport) throw ApiException.BadRequest("بیش از ۱۰۰٬۰۰۰ رکورد؛ با فیلتر محدودتری خروجی بگیرید.");
        var items = await query.Present(who, form, b, rows, ct);
        var units = await UnitNames(rows, ct);

        var schema = b.Schema;
        var chosen = (b.Definition?["columns"] as JsonArray ?? []).Select(J.Text).Where(x => x is not null).Cast<string>().ToList();
        var columns = chosen.Count > 0
            ? chosen.Where(c => SystemFields.ByKey.ContainsKey(c) || schema.Field(c) is { Type: not "grid" }).ToList()
            : ["$number", "$status", "$createdAt", "$createdBy", .. schema.Fields.Where(f => f.Type is not ("grid" or "hidden")).Select(f => f.Key)];
        var grids = schema.Fields.Where(f => f.Type == "grid" && (chosen.Count == 0 || chosen.Contains(f.Key))).ToList();

        object? Cell(int index, string col)
        {
            var row = rows[index];
            var item = items[index];
            switch (col)
            {
                case "$number": return row.Number;
                case "$title": return row.Title;
                case "$status": return SystemFields.StatusLabels.GetValueOrDefault(row.Status, row.Status);
                case "$createdAt": return Jalali.Format(row.CreatedAt, withTime: true);
                case "$updatedAt": return Jalali.Format(row.UpdatedAt, withTime: true);
                case "$createdBy": return row.CreatedByName;
                case "$updatedBy": return row.UpdatedByName;
                case "$owner": return row.OwnerName;
                case "$orgUnit": return row.OrgUnitId is { } u ? units.GetValueOrDefault(u) : null;
            }
            var f = schema.Field(col)!;
            var v = (item["data"] as JsonObject)?[col];
            var masked = (item["masked"] as JsonArray)?.Any(m => J.Text(m) == col) == true;
            if (masked) return J.Text(v);
            if (FieldTypes.Numeric.Contains(f.Type) && J.Num(v) is { } n) return n;
            return ValueText.Display(f, v);
        }
        string Header(string col) => SystemFields.ByKey.TryGetValue(col, out var s) ? s.Label : schema.Field(col)?.Label ?? col;

        byte[] bytes;
        string name;
        string type;
        if (format == "csv")
        {
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(",", columns.Select(c => Csv(Header(c)))));
            for (var r = 0; r < items.Count; r++) sb.AppendLine(string.Join(",", columns.Select(c => CsvCell(Cell(r, c)))));
            bytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
            name = form.Key + ".csv";
            type = "text/csv; charset=utf-8";
        }
        else
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add(SheetName(form.Title));
            ws.RightToLeft = true;
            for (var c = 0; c < columns.Count; c++) ws.Cell(1, c + 1).Value = Header(columns[c]);
            for (var r = 0; r < items.Count; r++)
                for (var c = 0; c < columns.Count; c++)
                    SetCell(ws.Cell(r + 2, c + 1), Cell(r, columns[c]));
            Style(ws, columns.Count, items.Count);
            foreach (var g in grids)
            {
                var gs = wb.Worksheets.Add(SheetName(g.Label, wb));
                gs.RightToLeft = true;
                var cols = g.Components ?? [];
                gs.Cell(1, 1).Value = "شمارهٔ رکورد";
                for (var c = 0; c < cols.Count; c++) gs.Cell(1, c + 2).Value = cols[c].Label;
                var line = 2;
                for (var r = 0; r < items.Count; r++)
                {
                    if ((items[r]["data"] as JsonObject)?[g.Key] is not JsonArray gridRows) continue;
                    foreach (var gr in gridRows.OfType<JsonObject>())
                    {
                        gs.Cell(line, 1).Value = rows[r].Number ?? rows[r].Id.ToString();
                        for (var c = 0; c < cols.Count; c++)
                        {
                            var v = gr[cols[c].Key];
                            SetCell(gs.Cell(line, c + 2), FieldTypes.Numeric.Contains(cols[c].Type) && J.Num(v) is { } n ? n : v is JsonValue jv && J.Text(jv)?.StartsWith("••") == true ? J.Text(v) : ValueText.Display(cols[c], v));
                        }
                        line++;
                    }
                }
                Style(gs, cols.Count + 1, line - 2);
            }
            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            bytes = ms.ToArray();
            name = form.Key + ".xlsx";
            type = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
        }
        await audit.Write(who, "forms.exported", "form", form.Id.ToString(),
            new { form = form.Key, format = format == "csv" ? "csv" : "xlsx", count = items.Count, filter = q.Filter?.ToJsonString(), q.Q, view = q.ViewId }, form.WorkspaceId, ct: ct);
        return (bytes, name, type);
    }

    private async Task<Dictionary<Guid, string>> UnitNames(List<RecordRow> rows, CancellationToken ct)
    {
        var ids = rows.Where(r => r.OrgUnitId is not null).Select(r => r.OrgUnitId!.Value).Distinct().ToArray();
        if (ids.Length == 0) return [];
        return (await db.Query<(Guid Id, string Name)>("select id, name from iam.org_units where id = any(@ids)", new { ids }, ct)).ToDictionary(x => x.Id, x => x.Name);
    }

    /// <summary>Most characters an Excel cell holds; longer values are cut (with «…») instead of failing the export.</summary>
    public const int MaxCellText = 32_767;

    private static string Fit(string s)
    {
        if (s.Length <= MaxCellText) return s;
        var cut = MaxCellText - 1;
        if (char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut] + "…";
    }

    private static void SetCell(IXLCell cell, object? v)
    {
        switch (v)
        {
            case null: break;
            case double d: cell.Value = d; break;
            case string s: cell.Value = Fit(s); break;
            default: cell.Value = Fit(Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""); break;
        }
    }

    private static void Style(IXLWorksheet ws, int columns, int rows)
    {
        var header = ws.Range(1, 1, 1, Math.Max(columns, 1));
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#E8EEF7");
        ws.SheetView.FreezeRows(1);
        if (rows > 0 && columns > 0) ws.Range(1, 1, rows + 1, columns).SetAutoFilter();
        ws.Columns(1, Math.Max(columns, 1)).AdjustToContents(1, Math.Min(rows + 1, 500));
        foreach (var col in ws.Columns(1, Math.Max(columns, 1))) if (col.Width > 60) col.Width = 60;
    }

    private static string SheetName(string title, XLWorkbook? wb = null)
    {
        var s = new string(title.Where(ch => ch is not (':' or '\\' or '/' or '?' or '*' or '[' or ']')).ToArray()).Trim();
        if (s.Length == 0) s = "Sheet";
        if (s.Length > 28) s = s[..28];
        if (wb is null) return s;
        var name = s;
        for (var i = 2; wb.Worksheets.Any(w => w.Name == name); i++) name = s + " " + i;
        return name;
    }

    /// <summary>A CSV cell: numbers as they are, text through <see cref="Csv"/>.</summary>
    private static string CsvCell(object? v) => v is double d ? d.ToString(CultureInfo.InvariantCulture) : Csv(Convert.ToString(v, CultureInfo.InvariantCulture));

    /// <summary>
    /// Quoted when needed. Text a spreadsheet would run as a formula (starting with = + - @, a tab or a line break:
    /// =HYPERLINK(…), DDE) gets a leading apostrophe so it opens as text — the values come from whoever filled the form.
    /// </summary>
    private static string Csv(string? s)
    {
        s ??= "";
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n') s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    // ================================================================== import

    /// <summary>Fields an import can fill (files, grids, calculated and hidden fields cannot).</summary>
    public static List<FieldDef> Importable(ParsedSchema schema) =>
        schema.Fields.Where(f => !FieldTypes.Computed.Contains(f.Type) && f.Type is not ("grid" or "hidden") && !FieldTypes.Files.Contains(f.Type)).ToList();

    public async Task<(byte[] Bytes, string FileName, string ContentType)> Template(UserContext who, FormRow form, CancellationToken ct = default)
    {
        await access.Demand(who, form.SecurableId, Perm.AddItems, ct);
        if (form.CurrentVersion is not { } v || await forms.Version(form.Id, v, ct) is not { } s) throw ApiException.BadRequest("این فرم هنوز منتشر نشده است.");
        var fields = Importable(s.Parsed);
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(SheetName(form.Title));
        ws.RightToLeft = true;
        for (var c = 0; c < fields.Count; c++) ws.Cell(1, c + 1).Value = fields[c].Label;
        Style(ws, fields.Count, 0);
        var help = wb.Worksheets.Add("راهنما");
        help.RightToLeft = true;
        string[] heads = ["ستون", "کلید", "نوع", "الزامی", "گزینه‌ها / قالب"];
        for (var c = 0; c < heads.Length; c++) help.Cell(1, c + 1).Value = heads[c];
        for (var i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            help.Cell(i + 2, 1).Value = f.Label;
            help.Cell(i + 2, 2).Value = f.Key;
            help.Cell(i + 2, 3).Value = FieldTypes.Labels.GetValueOrDefault(f.Type, f.Type);
            help.Cell(i + 2, 4).Value = f.Required ? "بله" : "";
            help.Cell(i + 2, 5).Value = Fit(f.Type switch
            {
                "date" => "۱۴۰۵/۰۹/۱۰",
                "datetime" => "۱۴۰۵/۰۹/۱۰ ۱۴:۳۰",
                "checkbox" or "switch" => "بله / خیر",
                "user" or "users" => "نام کاربری یا نام کامل (چند مورد با ، جدا شود)",
                "multiselect" or "checkboxes" => string.Join("، ", f.Options?.Select(o => o.Label) ?? []) + " (چند مورد با ، جدا شود)",
                _ => string.Join("، ", f.Options?.Select(o => o.Label) ?? []),
            });
        }
        Style(help, heads.Length, fields.Count);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return (ms.ToArray(), form.Key + "-template.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
    }

    public async Task<JsonObject> Preview(UserContext who, FormRow form, ImportPreviewInput input, CancellationToken ct = default)
    {
        await security.DemandCreate(who, form, ct);
        var schema = await Published(form, ct);
        var (headers, rows) = await Load(who, input.BlobId, ct);
        var mapping = SuggestMapping(headers, schema);
        return new JsonObject
        {
            ["headers"] = new JsonArray(headers.Select(h => (JsonNode?)h).ToArray()),
            ["sample"] = new JsonArray(rows.Take(5).Select(r => (JsonNode?)new JsonArray(r.Select(c => c is null ? null : JsonValue.Create(CellText(c))).ToArray())).ToArray()),
            ["rowCount"] = rows.Count,
            ["mapping"] = MappingJson(mapping),
            ["fields"] = new JsonArray(Importable(schema).Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["type"] = f.Type, ["required"] = f.Required }).ToArray()),
        };
    }

    private static JsonObject MappingJson(Dictionary<string, string?> m)
    {
        var o = new JsonObject();
        foreach (var (k, v) in m) o[k] = v;
        return o;
    }

    public async Task<JsonObject> Import(UserContext who, FormRow form, ImportInput input, CancellationToken ct = default)
    {
        await security.DemandCreate(who, form, ct);
        var version = form.CurrentVersion ?? throw ApiException.BadRequest("این فرم هنوز منتشر نشده است.");
        var schema = await Published(form, ct);
        var (headers, rows) = await Load(who, input.BlobId, ct);
        var mapping = input.Mapping ?? SuggestMapping(headers, schema);
        var importable = Importable(schema).ToDictionary(f => f.Key);
        var columns = new List<(int Index, FieldDef Field)>();
        foreach (var (header, key) in mapping)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var index = headers.IndexOf(header);
            if (index < 0) throw ApiException.BadRequest($"ستون «{header}» در فایل نیست.");
            if (!importable.TryGetValue(key, out var f)) throw ApiException.BadRequest($"فیلد «{key}» از فایل پر نمی‌شود.");
            if (columns.Any(c => c.Field.Key == key)) throw ApiException.BadRequest($"فیلد «{f.Label}» به دو ستون وصل شده است.");
            columns.Add((index, f));
        }
        if (columns.Count == 0) throw ApiException.BadRequest("هیچ ستونی به فیلدهای فرم وصل نشده است.");
        var refs = await ReferenceMaps(columns.Select(c => c.Field).ToList(), ct);

        var errors = new JsonArray();
        var valid = 0;
        // what the saved rows defer to the commit (caches of what they read): run once the import committed
        var afterCommit = new AfterCommitWork();
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        for (var i = 0; i < rows.Count; i++)
        {
            var data = new JsonObject();
            foreach (var (index, f) in columns)
                if (index < rows[i].Count && rows[i][index] is { } cell) data[f.Key] = ImportValue(f, cell, refs);
            await tx.SaveAsync("row", ct);
            try
            {
                // a dry run takes no numbers: the form's numbering counter is not locked while it runs (submissions go on);
                // what the save reads (permissions, settings) runs on this transaction's connection, not a second pooled one
                await db.Within(tx, () => records.SaveCore(tx, who, form.Id, version, null, data, new RecordSaveOptions(Status: "submitted"),
                    input.Commit ? RecordStore.SaveMode.Write : RecordStore.SaveMode.DryRun, ct), afterCommit);
                await tx.ReleaseAsync("row", ct);
                valid++;
            }
            catch (Exception e) when (e is ApiException or PostgresException)
            {
                await tx.RollbackAsync("row", ct);
                var rowErrors = new JsonObject();
                if (e is ApiException { Errors: { } errs })
                    foreach (var (k, msgs) in errs) rowErrors[k] = string.Join(" ", msgs);
                else rowErrors["_"] = e is ApiException a ? a.Message : "خطای پایگاه داده.";
                if (errors.Count < 500) errors.Add(new JsonObject { ["row"] = i + 2, ["errors"] = rowErrors });
            }
        }
        var failed = rows.Count - valid;
        var commit = input.Commit && valid > 0 && (failed == 0 || input.SkipInvalid);
        if (commit)
        {
            await audit.Write(who, "forms.imported", "form", form.Id.ToString(), new { form = form.Key, rows = rows.Count, imported = valid, failed, blob = input.BlobId }, form.WorkspaceId, tx, ct);
            await tx.CommitAsync(ct);
            afterCommit.Run();
        }
        else
        {
            await tx.RollbackAsync(ct);
            afterCommit.Drop();
        }
        return new JsonObject
        {
            ["total"] = rows.Count,
            ["valid"] = valid,
            ["failed"] = failed,
            ["imported"] = commit ? valid : 0,
            ["committed"] = commit,
            ["errors"] = errors,
        };
    }

    private async Task<ParsedSchema> Published(FormRow form, CancellationToken ct) =>
        form.CurrentVersion is { } v && await forms.Version(form.Id, v, ct) is { } s ? s.Parsed : throw ApiException.BadRequest("این فرم هنوز منتشر نشده است.");

    private async Task<(List<string> Headers, List<List<JsonNode?>> Rows)> Load(UserContext who, Guid blobId, CancellationToken ct)
    {
        var blob = await blobs.Get(blobId, ct) ?? throw ApiException.NotFound("فایل پیدا نشد.");
        if (blob.CreatedBy != who.User?.Id) throw ApiException.Forbidden("فقط فایلی را که خودتان بارگذاری کرده‌اید می‌توان وارد کرد.");
        if (blob.Size > MaxImportMb * 1024L * 1024L) throw ApiException.BadRequest($"حجم فایل ورود حداکثر {FormValidator.FaNum(MaxImportMb)} مگابایت است.");
        var bytes = await blobs.ReadAll(blobId, ct);
        var ext = Path.GetExtension(blob.FileName).ToLowerInvariant();
        var (headers, rows) = ext switch
        {
            ".xlsx" or ".xlsm" => ReadXlsx(bytes, ct),
            ".csv" or ".txt" => ReadCsv(bytes, ct),
            _ => throw ApiException.BadRequest("فقط فایل اکسل (xlsx) یا CSV پذیرفته می‌شود."),
        };
        if (headers.Count == 0) throw ApiException.BadRequest("ردیف عنوان ستون‌ها در فایل پیدا نشد.");
        if (rows.Count > MaxImport) throw ApiException.BadRequest($"حداکثر {FormValidator.FaNum(MaxImport)} ردیف در هر بار ورود پذیرفته می‌شود.");
        return (headers, rows);
    }

    private static ApiException TooManyColumns() =>
        ApiException.BadRequest($"فایل بیش از {FormValidator.FaNum(MaxImportColumns)} ستون دارد؛ فقط ستون‌های لازم را نگه دارید.");

    /// <summary>
    /// The first sheet: its first used row as headers, then the used rows (empty rows skipped) up to one past the row
    /// limit. Only cells that exist are read, so a sparse sheet (a cell in the last row or column) costs no more than
    /// its cells; the unpacked size and the number of columns are checked first.
    /// </summary>
    private static (List<string>, List<List<JsonNode?>>) ReadXlsx(byte[] bytes, CancellationToken ct)
    {
        try
        {
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes), System.IO.Compression.ZipArchiveMode.Read);
            long unpacked = 0;
            foreach (var e in zip.Entries)
                if ((unpacked += e.Length) > MaxXlsxUnpacked) throw ApiException.BadRequest("فایل اکسل برای ورود بیش از حد بزرگ است.");
        }
        catch (InvalidDataException) { throw ApiException.BadRequest("فایل اکسل خوانده نشد."); }
        using var ms = new MemoryStream(bytes);
        XLWorkbook wb;
        try { wb = new XLWorkbook(ms); }
        catch (Exception) { throw ApiException.BadRequest("فایل اکسل خوانده نشد."); }
        using (wb)
        {
            var ws = wb.Worksheets.First();
            List<string>? headers = null;
            var rows = new List<List<JsonNode?>>();
            foreach (var r in ws.RowsUsed(XLCellsUsedOptions.AllContents))
            {
                ct.ThrowIfCancellationRequested();
                var cells = r.CellsUsed(XLCellsUsedOptions.AllContents).ToList();
                if (headers is null)
                {
                    var last = cells.Count == 0 ? 0 : cells.Max(c => c.Address.ColumnNumber);
                    if (last > MaxImportColumns * 4) throw TooManyColumns();
                    var names = new string[last];
                    foreach (var c in cells) names[c.Address.ColumnNumber - 1] = c.GetFormattedString().Trim();
                    headers = names.Select(n => n ?? "").ToList();
                    while (headers.Count > 0 && headers[^1].Length == 0) headers.RemoveAt(headers.Count - 1);
                    if (headers.Count > MaxImportColumns) throw TooManyColumns();
                    continue;
                }
                var row = new JsonNode?[headers.Count];
                foreach (var c in cells)
                    if (c.Address.ColumnNumber <= headers.Count) row[c.Address.ColumnNumber - 1] = CellNode(c);
                if (row.All(x => x is null)) continue;
                rows.Add([.. row]);
                if (rows.Count > MaxImport) break;
            }
            return (headers ?? [], rows);
        }
    }

    private static JsonNode? CellNode(IXLCell cell)
    {
        var v = cell.Value;
        switch (v.Type)
        {
            case XLDataType.Blank: return null;
            case XLDataType.Boolean: return JsonValue.Create(v.GetBoolean());
            case XLDataType.Number: return ValueNormalizer.Number(v.GetNumber());
            case XLDataType.DateTime:
                var dt = v.GetDateTime();
                return JsonValue.Create(dt.TimeOfDay == TimeSpan.Zero ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : Jalali.FromTehran(dt).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            case XLDataType.TimeSpan: return JsonValue.Create(v.GetTimeSpan().ToString(@"hh\:mm", CultureInfo.InvariantCulture));
            case XLDataType.Text:
                var s = v.GetText().Trim();
                return s.Length == 0 ? null : JsonValue.Create(s);
            default: return null;
        }
    }

    /// <summary>
    /// CSV (comma, semicolon or tab, as the first line suggests; quoted fields may hold delimiters and line breaks), read
    /// as a stream and only up to one past the row limit, so a large file is not decoded and split whole.
    /// </summary>
    private static (List<string>, List<List<JsonNode?>>) ReadCsv(byte[] bytes, CancellationToken ct)
    {
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var newline = Array.IndexOf(bytes, (byte)'\n', start);
        var firstLine = Encoding.UTF8.GetString(bytes, start, (newline < 0 ? bytes.Length : newline) - start);
        var delimiter = new[] { ',', ';', '\t' }.OrderByDescending(d => firstLine.Count(ch => ch == d)).First();

        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        List<string>? headers = null;
        var rows = new List<List<JsonNode?>>();
        var field = new StringBuilder();
        var record = new List<string>();
        var quoted = false;
        var records = 0;
        // ends the current record; false once the row limit is passed (nothing more is read)
        bool Take()
        {
            record.Add(field.ToString().TrimEnd('\r'));
            field.Clear();
            if (headers is null)
            {
                headers = record.Select(h => h.Trim()).ToList();
                while (headers.Count > 0 && headers[^1].Length == 0) headers.RemoveAt(headers.Count - 1);
                if (headers.Count > MaxImportColumns) throw TooManyColumns();
            }
            else
            {
                var row = Enumerable.Range(0, headers.Count)
                    .Select(i => i < record.Count && record[i].Trim().Length > 0 ? (JsonNode?)JsonValue.Create(record[i].Trim()) : null).ToList();
                if (row.Any(x => x is not null)) rows.Add(row);
            }
            record = [];
            if (++records % 1024 == 0) ct.ThrowIfCancellationRequested();
            return rows.Count <= MaxImport;
        }
        int ch;
        while ((ch = reader.Read()) >= 0)
        {
            var c = (char)ch;
            if (quoted)
            {
                if (c == '"' && reader.Peek() == '"') { field.Append('"'); reader.Read(); }
                else if (c == '"') quoted = false;
                else field.Append(c);
                continue;
            }
            if (c == '"' && field.Length == 0) quoted = true;
            else if (c == delimiter)
            {
                // fields past any sensible header row are never mapped: they are dropped as they are read
                if (record.Count <= MaxImportColumns) record.Add(field.ToString());
                field.Clear();
            }
            else if (c == '\n') { if (!Take()) break; }
            else field.Append(c);
        }
        if (field.Length > 0 || record.Count > 0) Take();
        return (headers ?? [], rows);
    }

    private static string CellText(JsonNode n) => J.Text(n) ?? n.ToJsonString();

    /// <summary>Header → field by label or key (Persian-normalised).</summary>
    public static Dictionary<string, string?> SuggestMapping(List<string> headers, ParsedSchema schema)
    {
        var fields = Importable(schema);
        var used = new HashSet<string>();
        var map = new Dictionary<string, string?>();
        foreach (var h in headers.Where(h => h.Length > 0).Distinct())
        {
            var n = PersianText.Normalize(h).Trim();
            var f = fields.FirstOrDefault(x => !used.Contains(x.Key) && (PersianText.Normalize(x.Label).Trim() == n || x.Key.Equals(h.Trim(), StringComparison.OrdinalIgnoreCase)));
            map[h] = f?.Key;
            if (f is not null) used.Add(f.Key);
        }
        return map;
    }

    private sealed record RefMaps(Dictionary<string, Guid> Users, Dictionary<string, Guid> Groups, Dictionary<string, Guid> Units);

    private async Task<RefMaps> ReferenceMaps(List<FieldDef> fields, CancellationToken ct)
    {
        var users = new Dictionary<string, Guid>();
        var groups = new Dictionary<string, Guid>();
        var units = new Dictionary<string, Guid>();
        if (fields.Any(f => f.Type is "user" or "users"))
            foreach (var (id, username, name) in await db.Query<(Guid, string, string)>("select id, username::text, display_name from iam.users where deleted_at is null", ct: ct))
            {
                users.TryAdd(PersianText.Normalize(username), id);
                users.TryAdd(PersianText.Normalize(name), id);
            }
        if (fields.Any(f => f.Type == "group"))
            foreach (var (id, name) in await db.Query<(Guid, string)>("select id, name from iam.groups where deleted_at is null", ct: ct)) groups.TryAdd(PersianText.Normalize(name), id);
        if (fields.Any(f => f.Type == "orgUnit"))
            foreach (var (id, name, code) in await db.Query<(Guid, string, string?)>("select id, name, code from iam.org_units where deleted_at is null", ct: ct))
            {
                units.TryAdd(PersianText.Normalize(name), id);
                if (code is not null) units.TryAdd(PersianText.Normalize(code), id);
            }
        return new RefMaps(users, groups, units);
    }

    private static readonly char[] ListSeparators = ['،', ',', ';', '؛', '\n'];

    /// <summary>A cell as the field's value: option labels → values, «بله/خیر», people by user name or name.</summary>
    private static JsonNode? ImportValue(FieldDef f, JsonNode cell, RefMaps refs)
    {
        var text = J.Text(cell) ?? "";
        string Option(string s)
        {
            var n = PersianText.Normalize(s.Trim());
            return f.Options?.FirstOrDefault(o => o.Value == s.Trim() || PersianText.Normalize(o.Label) == n)?.Value ?? s.Trim();
        }
        JsonNode? Principal(string s, string type, Dictionary<string, Guid> map) =>
            map.TryGetValue(PersianText.Normalize(s.Trim()), out var id) ? new JsonObject { ["type"] = type, ["id"] = id.ToString() }
            : Guid.TryParse(s.Trim(), out var g) ? new JsonObject { ["type"] = type, ["id"] = g.ToString() } : JsonValue.Create(s);
        return f.Type switch
        {
            "select" or "radio" => JsonValue.Create(Option(text)),
            "multiselect" or "checkboxes" => new JsonArray(text.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => (JsonNode?)JsonValue.Create(Option(s))).ToArray()),
            "user" => Principal(text, "user", refs.Users),
            "users" => new JsonArray(text.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => Principal(s, "user", refs.Users)).ToArray()),
            "group" => Principal(text, "group", refs.Groups),
            "orgUnit" => Principal(text, "org_unit", refs.Units),
            _ => cell.DeepClone(),
        };
    }
}
